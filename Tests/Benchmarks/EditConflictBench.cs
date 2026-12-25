using System.Diagnostics;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;
using Microsoft.EntityFrameworkCore;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Database.Repositories;
using SmartBase.Utils;
using SmartBase.ViewModels.ConstructorDb;

namespace SmartBase.Tests.Benchmarks;

/// <summary>Два редактора. Проверка отзывчивости и сохранности чужой правки без настоящего окна.</summary>
internal static class EditConflictBench
{
    private const string Initial = "Первое название";
    private const string Renamed = "Новое название";
    private const string Edited = "Новое описание";

    public static int Run(string[] args)
    {
        var holdMs = 1200;
        if (args.Length is not (1 or 3) || args[0] is not ("wal" or "shared" or "postgres")
            || args.Length == 3 && (args[1] != "--hold-ms" || !int.TryParse(args[2], out holdMs)
                || holdMs is < 500 or > 20000))
        {
            Console.Error.WriteLine("edit-conflict wal|shared|postgres [--hold-ms 500..20000]");
            return 2;
        }
        SQLitePCL.Batteries_V2.Init();
        AppBuilder.Configure<Application>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
        var provider = args[0] == "postgres" ? "postgres" : "sqlite";
        var profile = provider == "postgres" ? "server" : args[0];
        var options = MultiUserOptions.Parse(["--scenario", "hotcell", "--provider", provider,
            "--profile", profile, "--clients", "2"]);
        var fixture = MultiUserFixture.Create(options, Directory.CreateTempSubdirectory("sb_edit_").FullName);
        Console.WriteLine($"{provider}/{profile} {fixture.DatabaseName} {fixture.DataDirectory}");
        using var user = CurrentUser.ActAs(MultiUserFixture.UserKey(0), "Участник 0000");
        using var manager = DatabaseManager.Open(901, "Правки", fixture.Connection, provider: provider);
        var repo = manager.Constructor;
        var ok = EditCell(fixture, repo, holdMs);
        ok &= EditCards(fixture, repo);
        return ok ? 0 : 1;
    }

    private static bool Check(bool ok, string message)
    {
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {message}");
        return ok;
    }

    private static bool EditCell(MultiUserFixture f, ConstructorRepository repo, int holdMs)
    {
        const string other = "Чужая правка", mine = "Моя правка";
        var ui = Dispatcher.UIThread;
        var id = f.HotRecord;
        var key = f.SourceText.ToString();
        var vm = new TableRowVm(repo, id, 1, repo.GetFieldValues(id), "Общая ячейка");
        vm.SetSharedSchema(f.SourceCollection, new Dictionary<int, string> { [f.SourceText] = "text" });
        var confirmed = 0;
        vm.Edited += (_, _) => confirmed++;
        var releasing = 0;
        var watch = new Stopwatch();
        long lastAction = 0, longestGap = 0;
        void CheckAction()
        {
            if (Volatile.Read(ref releasing) != 0) return;
            var elapsed = watch.ElapsedMilliseconds;
            longestGap = Math.Max(longestGap, elapsed - lastAction);
            lastAction = elapsed;
        }
        void Drain(bool observe = false)
        {
            var timer = Stopwatch.StartNew();
            while (SharedCellEdits.Busy(repo) || observe && Volatile.Read(ref releasing) == 0)
            {
                if (timer.ElapsedMilliseconds > holdMs + 15000) throw new TimeoutException("Очередь записи не завершилась");
                if (observe) ui.Post(CheckAction);
                ui.RunJobs();
                Thread.Sleep(10);
            }
            ui.RunJobs();
        }
        vm[key] = "Прогрев";
        Drain();
        if (confirmed != 1) throw new InvalidOperationException("Нет подтверждения прогрева ячейки");

        using var locked = new ManualResetEventSlim();
        using var start = new ManualResetEventSlim();
        var writer = Task.Factory.StartNew(() =>
        {
            using var actor = CurrentUser.ActAs(MultiUserFixture.UserKey(1), "Участник 0001");
            using var db = new AppDbContext(f.Connection);
            db.ApplyPerformancePragmas();
            using var tx = db.Database.BeginTransaction();
            new ConstructorRepository(db).SetFieldValue(id, f.SourceText, other);
            locked.Set();
            if (!start.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Редактор не начал запись");
            Thread.Sleep(holdMs);
            Volatile.Write(ref releasing, 1);
            tx.Commit();
        }, TaskCreationOptions.LongRunning);
        if (!locked.Wait(TimeSpan.FromSeconds(15)))
        {
            if (writer.IsCompleted) writer.GetAwaiter().GetResult();
            throw new TimeoutException("Нет блокировки записи");
        }

        // Контрольное действие ставим за обработчиком ввода. Проверяем, выполнилось ли
        // оно до снятия блокировки, без сравнения с произвольным порогом времени UI.
        var responsive = false;
        long delay = -1;
        string? notice = null;
        DbErrors.Notify = text => notice = text;
        ui.Post(() =>
        {
            watch.Start();
            ui.Post(() =>
            {
                responsive = Volatile.Read(ref releasing) == 0;
                delay = watch.ElapsedMilliseconds;
            });
            start.Set();
            vm[key] = mine;
        });
        ui.RunJobs();
        Drain(observe: true);
        writer.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
        ui.RunJobs();
        DbErrors.Notify = null;
        using var check = new AppDbContext(f.Connection);
        check.ApplyPerformancePragmas();
        var stored = new ConstructorRepository(check).GetFieldValues(id)[f.SourceText];
        var draft = SharedCellEdits.Unconfirmed().Any(x => x.Record == id && x.Field == f.SourceText
            && x.Path == repo.DbPath && x.Value == mine);
        longestGap = Math.Max(longestGap, holdMs - lastAction);
        var ok = Check(responsive && lastAction >= holdMs / 2,
            $"При блокировке на {holdMs} мс следующее действие UI через {delay} мс, " +
            $"наибольший интервал между проверками {longestGap} мс");
        return Check(stored == other && confirmed == 1 && draft && notice != null,
            $"Таблица. В базе «{stored}», черновик {(draft ? "есть" : "отсутствует")}, " +
            $"уведомление «{notice ?? "нет"}»") && ok;
    }

    private static bool EditCards(MultiUserFixture f, ConstructorRepository repo)
    {
        // Редактор открыл карточку до переименования. В ней меняется только описание.
        bool Save(string section, int id, Action save, Func<ConstructorRepository, (string Title, string? Description)> read)
        {
            using (CurrentUser.ActAs(MultiUserFixture.UserKey(1), "Участник 0001"))
            using (var db = new AppDbContext(f.Connection))
            {
                db.ApplyPerformancePragmas();
                new ConstructorRepository(db).SetRecordTitle(id, Renamed);
            }
            using var check = new AppDbContext(f.Connection);
            check.ApplyPerformancePragmas();
            var verifier = new ConstructorRepository(check);
            var before = read(verifier);
            if (before.Title != Renamed) throw new InvalidOperationException("Не видно переименования");
            var conflict = false;
            try { save(); }
            catch (DbUpdateConcurrencyException) { conflict = true; }
            check.ChangeTracker.Clear();
            var after = read(verifier);
            return Check(after.Title == Renamed && after.Description == (conflict ? before.Description : Edited),
                $"{section}. После переименования в «{Renamed}» и правки описания " +
                $"название «{after.Title}», описание «{after.Description}», конфликт {(conflict ? "да" : "нет")}");
        }

        var tasks = f.TargetCollection;
        repo.EnsureTaskCollection(tasks);
        var taskId = repo.AddTaskRecord(tasks, Initial, "Участник 0000", "Участник 0000",
            ConstructorRepository.TaskStatusActive, null).Id!.Value;
        TaskRecord TaskCard(ConstructorRepository r) => r.GetTaskRecordsByIds(tasks, [taskId]).Single();
        var task = TaskCard(repo);
        task.Description = Edited;
        var ok = Save("Задачи", taskId, () => repo.UpdateTaskRecord(task), r =>
        {
            var t = TaskCard(r);
            return (t.Title, t.Description);
        });

        var day = new DateTime(2026, 11, 10);
        var eventId = repo.AddCalendarRecord(new CalendarRecord
        {
            CollectionId = f.SourceCollection, FieldId = f.SourceDate, Title = Initial,
            StartDt = day.AddHours(10), EndDt = day.AddHours(11),
        }).Id!.Value;
        CalendarRecord EventCard(ConstructorRepository r) =>
            r.GetCalendarRecordsByRange(day, day.AddDays(1)).Single(e => e.Id == eventId);
        var entry = EventCard(repo);
        entry.Description = Edited;
        return Save("Календарь", eventId, () => repo.UpdateCalendarRecord(entry), r =>
        {
            var e = EventCard(r);
            return (e.Title, e.Description);
        }) && ok;
    }
}
