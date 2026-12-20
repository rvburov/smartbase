using System.Diagnostics;
using Avalonia.Threading;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Utils;
using SmartBase.ViewModels.ConstructorDb;

// Исчезновение папки в паузе между загрузкой страницы и горизонтальной прокруткой.
// Диспетчер работает, но новых движений мыши после восстановления уже нет.
internal static class ShareRecoveryChecks
{
    public static int Run()
    {
        var root = Directory.CreateTempSubdirectory("smartbase-grid-").FullName;
        var folder = Directory.CreateDirectory(Path.Combine(root, "share")).FullName;
        var offline = Path.Combine(root, "offline");
        var path = Path.Combine(folder, "table.db");
        var report = DbErrors.ReportFailure;
        var failures = 0;
        NetworkPath.ForceNetwork(path);
        DbErrors.ReportFailure = (failed, _) =>
        {
            if (failed == path) Interlocked.Increment(ref failures);
        };

        static void Check(bool value, string label)
        {
            if (!value) throw new InvalidOperationException(label);
            Console.WriteLine("  ок " + label);
        }

        static bool Wait(Func<bool> ready, int milliseconds = 8000)
        {
            var time = Stopwatch.StartNew();
            do
            {
                Dispatcher.UIThread.RunJobs();
                if (ready()) return true;
                Thread.Sleep(10);
            }
            while (time.ElapsedMilliseconds < milliseconds);
            return false;
        }

        void Disconnect()
        {
            for (var i = 0; ; i++)
            {
                try { Directory.Move(folder, offline); return; }
                catch (IOException) when (OperatingSystem.IsWindows() && i < 100) { Thread.Sleep(50); }
            }
        }

        try
        {
            using var db = DatabaseManager.Open(9102, "общая", path);
            var repo = db.Constructor;
            var cid = repo.AddCollection(new DbCollection { Name = "Коллекция" }).Id!.Value;
            int AddField(string name, int pos) => repo.AddField(new DbField
                { CollectionId = cid, Position = pos, Name = name, FieldType = "text" }).Id!.Value;
            var first = AddField("А", 1000);
            var second = AddField("Б", 2000);
            var rid = repo.AddRecord(new DbRecord { CollectionId = cid, Title = "Строка" }).Id!.Value;
            repo.SetFieldValue(rid, first, "один");
            repo.SetFieldValue(rid, second, "два");
            var fields = repo.GetFields(cid);
            var rows = new VirtualRowList(repo, cid, fields, knownCount: 1);
            rows.SetFieldWindow([first]);
            rows.EnsureRange(0, 0);
            Check(Wait(() => rows.IsCellLoaded(0, first)) && rows[0].GetRaw(first) == "один", "первое окно прочитано");
            Disconnect();
            rows.SetFieldWindow([second]);
            rows.EnsureRange(0, 0);
            Check(Wait(() => Volatile.Read(ref failures) > 0) && !rows.IsCellLoaded(0, second),
                  "пропажа папки обнаружена при дочитке");
            Check(rows[0].GetRaw(first) == "один" && !Directory.Exists(folder), "загруженные данные остались на экране");
            for (var i = 0; i < 80; i++) rows.EnsureRange(0, 0);
            Check(!Wait(() => Volatile.Read(ref failures) > 1, 150), "при ожидании нет потока повторных запросов");
            Directory.Move(offline, folder);
            Check(Wait(() => rows.IsCellLoaded(0, second)) && rows[0].GetRaw(second) == "два",
                  "недостающая колонка пришла без повторной прокрутки");

            rows.Reset();
            Disconnect();
            var previous = Volatile.Read(ref failures);
            rows.EnsureRange(0, 0);
            Check(Wait(() => Volatile.Read(ref failures) > previous), "повторное отключение при чтении строк обнаружено");
            Directory.Move(offline, folder);
            Check(Wait(() => rows.IsCellLoaded(0, second)) && rows[0].RecordId == rid, "страница восстановилась без сброса");

            // Захватываем все места чтения. Прыжки по длинному списку не должны
            // держать в очереди вытесненные страницы и заполнять их после закрытия.
            using var blocker = SqliteGate.NewConnection($"Data Source={path};Pooling=False");
            blocker.Open();
            using var command = blocker.CreateCommand();
            command.CommandText = "BEGIN EXCLUSIVE";
            command.ExecuteNonQuery();
            var old = new VirtualRowList(repo, cid, fields, knownCount: 200000);
            try
            {
                for (var page = 0; page < 150; page++) old.EnsureRange(page * RowPaging.PageSize, page * RowPaging.PageSize);
                old.StopLoading();
                var ticked = false;
                Dispatcher.UIThread.Post(() => ticked = true);
                Check(Wait(() => ticked, 1000), "диспетчер работает при блокировке страницы");
            }
            finally
            {
                command.CommandText = "ROLLBACK";
                command.ExecuteNonQuery();
            }
            rows.Reset();
            rows.EnsureRange(0, 0);
            Check(Wait(() => rows.IsCellLoaded(0, second)) && old.PagesFilled == 0,
                  "новая таблица получила данные, закрытая не приняла запоздалый ответ");
            rows.StopLoading();
            Console.WriteLine("Все проверки прошли.");
            return 0;
        }
        finally
        {
            DbErrors.ReportFailure = report;
            NetworkPath.Forget(path);
            Directory.Delete(root, recursive: true);
        }
    }
}
