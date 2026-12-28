using System.Collections;
using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.EntityFrameworkCore;
using SmartBase.Controls.Components;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Settings;
using SmartBase.Utils;
using SmartBase.ViewModels.ConstructorDb;
using SmartBase.Views;
using SmartBase.Views.ConstructorDb;
using SmartBase.Views.ConstructorDb.Calendar;
using SmartBase.Views.Tasks;

namespace SmartBase.Tests.Sections;

// --only firstpaint [--records 10000000] или --test-pg на одноразовом локальном стенде.
// Никаких путей к рабочим базам. Сначала проверяем состояние до первого ответа,
// затем тот же контрол после фоновой загрузки и смены источника.
internal static class FirstPaintChecks
{
    public static int Run(int records, bool postgres)
    {
        AppBuilder.Configure<SmartBase.App>().UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();
        SQLitePCL.Batteries_V2.Init();
        var store = new CollectionViewChecks.MemorySettings();
        AppSettings.AttachStore(store);
        CurrentUser.AttachStore(store);
        AppTheme.Init();
        FontScale.Init();
        ConstructorSettings.Init();
        CalendarSettings.Init();
        TaskSettings.Init();
        ShortcutSettings.Init();
        var dir = Directory.CreateTempSubdirectory("sb-firstpaint-");
        using var exit = new CancellationTokenSource();
        var result = 1;
        Dispatcher.UIThread.Post(async () =>
        {
            var host = new Window { Width = 1280, Height = 800 };
            try
            {
                using var db = postgres ? OpenPostgres() :
                    DatabaseManager.Open(1, "Стенд", Path.Combine(dir.FullName, "paint.db"));
                var repo = db.Constructor;
                if (repo.GetAllCollections().Count != 0) throw new InvalidOperationException("Нужна пустая тестовая база");
                var one = repo.AddCollection(new DbCollection { Name = "Первая" }).Id!.Value;
                var two = repo.AddCollection(new DbCollection { Name = "Вторая" }).Id!.Value;
                var record = repo.AddRecord(new DbRecord { CollectionId = one, Title = "Первая запись" }).Id!.Value;
                repo.AddRecord(new DbRecord { CollectionId = two, Title = "Вторая запись" });
                repo.SaveUiSettings(one, true, true, "table");
                AppSettings.SaveConstructorView("list");
                var section = new ConstructorControllerView();
                host.Content = section;
                host.Show();
                section.Initialize(repo);
                var navbar = section.FindControl<NavbarConstructor>("NavbarConstructor")!;
                var list = section.FindControl<ConstructorListView>("ListViewCtrl")!;
                bool Ready(int id, string mode) => section.CurrentCollectionId == id && list.IsVisible &&
                    navbar.CurrentViewMode == mode && list.Mode == mode && list.Probe is { Visible: > 0, Loading: 0 };
                section.OpenFrom(repo, one, "Первая");
                Check(navbar.CurrentViewMode == "list" && list.IsVisible, "вид из настроек в первом кадре");
                // До первого прохода разметки ScrollViewer еще может не присоединить
                // содержимое к визуальному дереву. Проверяем именно нулевую строку панели.
                var rows = list.FindControl<ViewWindowPanel>("RecordsPanel")!;
                ViewRecordBox FirstRow() => rows.Children.OfType<ViewRecordBox>()
                    .Single(b => b.IsVisible && !b.Classes.Contains("add") && ViewWindowPanel.GetIndex(b) == 0);
                var placeholder = FirstRow();
                await Until(() => Ready(one, "list"), "список при сохраненной таблице");
                Check(ReferenceEquals(placeholder, FirstRow()) && Equals(placeholder.Tag, record),
                    "строка загрузки заполнена без повторного создания");
                await Until(() => OpeningTimer.Summary().Contains("Список "), "первые данные списка в диагностике");
                navbar.FindControl<ComboBox>("ViewSelector")!.SelectedIndex =
                    ViewCatalog.Visible(ViewCatalog.ScopeConstructor).Select(v => v.Key).ToList().IndexOf("cards");
                await Until(() => Ready(one, "cards"), "ручной переход к карточкам");
                await Until(() => OpeningTimer.Summary().Contains("Карточки "), "первые данные карточек в диагностике");
                section.Refresh();
                await Until(() => Field(section, "_opening") is null && Ready(one, "cards"), "обновление сохраняет карточки");
                section.OpenFrom(repo, two, "Вторая");
                section.OpenFrom(repo, one, "Первая");
                await Until(() => Ready(one, "list"), "быстрый возврат к первой коллекции");
                Check(repo.GetUiSettings(one) == (true, true, "table"), "размеры и старая настройка не изменены");
                // Таблица: замер от выбора коллекции до первой заполненной страницы.
                AppSettings.SaveConstructorView("table");
                section.OpenFrom(repo, two, "Вторая");
                await Until(() => OpeningTimer.Summary().Contains("Таблица "), "первые данные таблицы в диагностике");
                AppSettings.SaveConstructorView("list");
                section.OpenFrom(repo, one, "Первая");
                await Until(() => Ready(one, "list"), "возврат к списку после таблицы");
                var date = repo.AddField(new DbField { CollectionId = one, Name = "Дата", FieldType = "date" }).Id!.Value;
                repo.SetDateFieldVisible(date, true);
                if (postgres)
                {
                    var begin = DateTime.Today.AddHours(10);
                    repo.SetFieldValue(record, date, new DateValue(begin, begin.AddHours(1), false).ToStorage());
                    await CheckDelayedMonth(host, db, one);
                }
                else
                {
                    var user = repo.AddField(new DbField { CollectionId = one, Name = "Исполнитель", FieldType = "user" }).Id!.Value;
                    repo.SetUserFieldTaskExec(user, true);
                    var events = Math.Min(250_000, records);
                    Seed(db, one, date, records, events);
                    await CheckCalendar(host, db, one, events);
                    await CheckTasks(host, db, one, records);
                    Check(repo.CountRecords(one) == records && repo.CountRecords(two) == 1, "число записей не изменилось");
                }
                result = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            finally { host.Close(); exit.Cancel(); }
        });
        Dispatcher.UIThread.MainLoop(exit.Token);
        SqliteGate.ClearAllPools();
        try { dir.Delete(true); } catch (IOException) { }
        return result;
    }

    private static DatabaseManager OpenPostgres()
    {
        var password = Environment.GetEnvironmentVariable("SMARTBASE_BENCH_PG")
            ?? throw new InvalidOperationException("Нужен отдельный локальный тестовый PostgreSQL");
        var info = new PgConnectionInfo("localhost", 5455, "sb_firstpaint", "postgres", password, "Disable");
        return DatabaseManager.Open(1, "Стенд", info.ToConnectionString(), "postgres");
    }

    // В пустой тестовой БД удерживаем только чтение проекции. Контекст окна
    // остается свободен, ожидает отдельное подключение фонового читателя.
    private static async Task CheckDelayedMonth(Window host, DatabaseManager db, int id)
    {
        var cal = new CalendarControllerView { IsVisible = false };
        host.Content = cal;
        cal.Initialize([db], db.Categories);
        var label = cal.FindControl<NavbarCalendar>("NavbarControl")!.FindControl<TextBlock>("LoadingLabel")!;
        using (var tx = db.Context.Database.BeginTransaction())
        {
            db.Context.Database.ExecuteSqlRaw("LOCK TABLE calendar_index IN ACCESS EXCLUSIVE MODE");
            cal.IsVisible = true;
            cal.SetActiveIds(new() { [db.DbId] = [id] });
            host.UpdateLayout();
            var month = cal.FindControl<Grid>("ViewsHost")!.Children.OfType<MonthView>().Single();
            Check(month.IsEffectivelyVisible && Field(month, "_dayUiMap") is IDictionary { Count: >= 28 },
                "PostgreSQL, сетка месяца видна при задержанном чтении");
            var wait = Stopwatch.StartNew();
            while (!label.IsVisible && wait.ElapsedMilliseconds < 4000) await Task.Delay(20);
            host.UpdateLayout();
            Check(Field(cal, "_gridRecords") is null, "запрос событий еще ждет снятия блокировки");
            Check(label.IsEffectivelyVisible && label.Bounds.Width > 0 && month.IsEffectivelyVisible,
                "индикатор загрузки виден рядом с периодом, сетка по-прежнему на экране");
            tx.Rollback();
        }
        await Until(() => !label.IsVisible && Field(cal, "_gridRecords") is IList { Count: 1 },
                    "событие и снятие индикатора после ответа PostgreSQL");
        await CheckDelayedMove(cal, db);
    }

    private static async Task CheckDelayedMove(CalendarControllerView cal, DatabaseManager db)
    {
        var repo = db.Constructor;
        var month = cal.FindControl<Grid>("ViewsHost")!.Children.OfType<MonthView>().Single();
        var move = (EventHandler<(CalendarRecord, DateTime, DateTime)>)Field(month, "RecordMoved")!;
        var item = ((List<CalendarRecord>)Field(cal, "_gridRecords")!).Single();
        var id = item.Id!.Value;
        var start = item.StartDt;
        var end = item.EndDt;
        void Drag(DateTime from, DateTime to)
        {
            item.StartDt = from.AddHours(1);
            item.EndDt = to.AddHours(1);
            move(month, (item, from, to));
        }

        using (var other = new AppDbContext(repo.DbPath))
        using (var tx = other.Database.BeginTransaction())
        {
            new SmartBase.Database.Repositories.ConstructorRepository(other).SetRecordTitle(id, "Новое название");
            Drag(start, end);
            await Dispatcher.UIThread.InvokeAsync(() =>
                Check(month.IsEffectivelyVisible && SharedCellEdits.HasDrafts,
                    "календарь обрабатывает следующее действие до освобождения записи"),
                DispatcherPriority.Background);
            tx.Commit();
        }
        await Until(() => !SharedCellEdits.HasDrafts || SharedCellEdits.Unconfirmed().Length > 0, "ответ на перенос");
        var after = repo.GetCalendarRecordsByRange(start.Date, start.Date.AddDays(1)).Single();
        Check(!SharedCellEdits.HasDrafts && after.Title == "Новое название"
              && after.StartDt == start.AddHours(1) && after.EndDt == end.AddHours(1),
            "перенос принят вместе с чужим переименованием");

        var theirs = new DateValue(start.AddHours(3), end.AddHours(3), false).ToStorage();
        repo.SetFieldValue(id, item.FieldId, theirs);
        Drag(after.StartDt, after.EndDt);
        await Until(() => SharedCellEdits.Unconfirmed().Any(d => d.Path == repo.DbPath && d.Record == id),
            "конфликт при втором переносе оставил черновик");
        var draft = SharedCellEdits.Unconfirmed().Single(d => d.Path == repo.DbPath && d.Record == id);
        Check(draft.Section == "Календарь" && draft.Value.Contains(item.StartDt.ToString("g"))
              && repo.GetFieldValues(id)[item.FieldId] == theirs,
            "не затерта чужая дата, в черновике доступен предложенный срок");
        SharedCellEdits.Discard(draft);
    }

    private static void Seed(DatabaseManager db, int id, int date, int records, int events)
    {
        if (records < 2) throw new ArgumentOutOfRangeException(nameof(records));
        var sql = db.Context.Database;
        var start = DateTime.Today.AddHours(10).ToString("o");
        var end = DateTime.Today.AddHours(11).ToString("o");
        sql.ExecuteSqlInterpolated($"""
            WITH RECURSIVE n(i) AS (SELECT 2 UNION ALL SELECT i+1 FROM n WHERE i < {records})
            INSERT INTO db_records (CollectionId, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy, Position, AllDay, Title)
            SELECT {id}, {start}, {start}, 'Стенд', 'Стенд', i*10, 0, 'Запись ' || i FROM n
            """);
        sql.ExecuteSqlInterpolated($"""
            INSERT INTO calendar_index (RecordId, FieldId, CollectionId, StartIso, EndIso, AllDay)
            SELECT Id, {date}, {id}, {start}, {end}, 0 FROM db_records WHERE CollectionId = {id} ORDER BY Id LIMIT {events}
            """);
        Console.WriteLine($"Записей {records}, событий сегодня {events}");
    }

    private static async Task CheckCalendar(Window host, DatabaseManager db, int id, int events)
    {
        var cal = new CalendarControllerView { IsVisible = false };
        host.Content = cal;
        cal.Initialize([db], db.Categories);
        cal.SetActiveIds(new() { [db.DbId] = [id] });
        cal.IsVisible = true;
        var method = typeof(CalendarControllerView).GetMethod("SwitchView", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var views = cal.FindControl<Grid>("ViewsHost")!;
        foreach (int index in new[] { 4, 0, 1, 2, 3, 5, 6 })
        {
            var time = Stopwatch.StartNew();
            method.Invoke(cal, [index]);
            var view = views.Children.Single(v => v.IsVisible);
            host.UpdateLayout();
            Check(view.Bounds.Width > 0 && view.Bounds.Height > 0, $"вид {index}, разметка за {time.ElapsedMilliseconds} мс");
            if (index < 2)
            {
                var items = view.FindControl<ItemsControl>(index == 0 ? "EventsList" : "RowsList")!;
                Check(items.ItemCount > 0, "строки до подсчета");
                await Until(() => Field(view, "_list") is not null && items.ItemCount == events + index,
                    $"вид {index}, точное число строк");
                await Until(() => items.Items[index] is EventListItem { IsEvent: true } or JournalRow { IsEvent: true },
                            "получено первое событие");
            }
            else
            {
                var rendered = index switch
                {
                    2 or 3 => Field(view, "_currentDays") is IList { Count: > 0 },
                    4 => Field(view, "_dayUiMap") is IDictionary { Count: >= 28 },
                    5 => view.FindControl<Panel>("MonthGrid")!.Children.Count == 12,
                    6 => Field(view, "_columns") is SmartBase.Core.Calendar.DiagramColumns { Count: > 0 },
                    _ => false
                };
                Check(rendered, "даты на экране до чтения данных");
                await Until(() => Equals(Field(cal, "_gridGen"), Field(cal, "_gridFinished")), $"вид {index}, чтение завершено");
                if (index is 4 or 5)
                    Check(Field(cal, "_gridTotals") is Dictionary<DateOnly, int> totals &&
                          totals.GetValueOrDefault(DateOnly.FromDateTime(DateTime.Today)) == events, "точный счетчик дня");
                if (index != 5) Check(Field(cal, "_gridRecords") is IList { Count: > 0 }, "события в сетке");
            }
        }
        method.Invoke(cal, [4]);
        cal.SetActiveIds(new() { [db.DbId] = [] });
        await Until(() => Equals(Field(cal, "_gridGen"), Field(cal, "_gridFinished")), "смена источника");
        await Task.Delay(200);
        Check(Field(cal, "_gridRecords") is IList { Count: 0 }, "устаревший ответ отброшен");
    }

    private static async Task CheckTasks(Window host, DatabaseManager db, int id, int expected)
    {
        var tasks = new TasksControllerView { IsVisible = false };
        host.Content = tasks;
        tasks.Initialize([db]);
        tasks.SetActiveIds(new() { [db.DbId] = [id] });
        var list = tasks.FindControl<TaskListView>("TaskList")!;
        var cards = list.FindControl<ItemsControl>("CardsHost")!;
        var clock = Stopwatch.StartNew();
        tasks.IsVisible = true;
        await Until(() => cards.ItemCount > 1 && cards.Items[1] is TaskCardVm { IsPlaceholder: false },
                    "первая карточка", clock);
        Check(!tasks.FindControl<Border>("LoadingOverlay")!.IsVisible && list.FindControl<TextBox>("QuickTitle")!.IsEffectivelyVisible,
              "поле ввода видно при загрузке");
        if (cards.Items[0] is TaskGroupHeaderVm { Loading: true } header)
            Check(header.ProgressText == "Загрузка…" && !cards.IsHitTestVisible, "счетчик и защита от ранней правки");
        var first = ((TaskCardVm)cards.Items[1]!).Task.Id;
        await Until(() => cards.ItemCount == expected + 1 && cards.Items[0] is TaskGroupHeaderVm { Loading: false } group &&
            group.TotalCount == expected && cards.Items[1] is TaskCardVm { IsPlaceholder: false }, "точное число задач", clock);
        Check(((TaskCardVm)cards.Items[1]!).Task.Id == first, "после подсчета первая карточка сохранилась");
    }

    private static object? Field(object instance, string name) =>
        instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance);

    private static async Task Until(Func<bool> ready, string label, Stopwatch? clock = null)
    {
        clock ??= Stopwatch.StartNew();
        while (!ready() && clock.Elapsed.TotalSeconds < 90) await Task.Delay(10);
        Check(ready(), $"{label}, {clock.ElapsedMilliseconds} мс");
    }

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception("Не прошло — " + label);
        Console.WriteLine("OK " + label);
    }
}
