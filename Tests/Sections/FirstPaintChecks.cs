using System.Collections;
using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.EntityFrameworkCore;
using SmartBase.Controls.Components;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Database.Repositories;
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
    public static int Run(int records, bool postgres, bool native, bool timeoutReads)
    {
        if (timeoutReads && !postgres) throw new ArgumentException("--timeout-reads требует --test-pg");
        if (native) SmartBase.Program.BuildAvaloniaApp().SetupWithoutStarting();
        else AppBuilder.Configure<SmartBase.App>().UseSkia()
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
                using var db = postgres ? OpenPostgres(timeoutReads) :
                    DatabaseManager.Open(1, "Стенд", Path.Combine(dir.FullName, "paint.db"));
                var repo = db.Constructor;
                if (repo.GetAllCollections().Count != 0) throw new InvalidOperationException("Нужна пустая тестовая база");
                var one = repo.AddCollection(new DbCollection { Name = "Первая" }).Id!.Value;
                var two = repo.AddCollection(new DbCollection { Name = "Вторая" }).Id!.Value;
                var record = repo.AddRecord(new DbRecord { CollectionId = one, Title = "Первая запись" }).Id!.Value;
                var other = repo.AddRecord(new DbRecord { CollectionId = two, Title = "Вторая запись" }).Id!.Value;
                // Заполняем до первого перехода, иначе замер на миллионах записей
                // фактически проверяет список и таблицу с одной строкой.
                var date = repo.AddField(new DbField { CollectionId = one, Name = "Дата", FieldType = "date" }).Id!.Value;
                repo.SetDateFieldVisible(date, true);
                var events = postgres ? 0 : Math.Min(250_000, records);
                Seed(db, one, date, records, events);
                Check(repo.CountRecords(one) == records, "все строки готовы до открытия списка");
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
                var preview = section.FindControl<OpeningTable>("TablePreview")!;
                Check(preview.IsVisible || section.CurrentCollectionId == two, "первый кадр таблицы");
                await Until(() => OpeningTimer.Summary().Contains("Таблица "), "первые данные таблицы в диагностике");
                Check(!preview.IsVisible, "сетка заменила начальный кадр");
                var empty = repo.AddCollection(new DbCollection { Name = "Пустая" }).Id!.Value;
                section.OpenFrom(repo, empty, "Пустая");
                await Until(() => section.CurrentCollectionId == empty &&
                    !SmartBase.Logging.Diag.ActiveOperations.Contains("первые данные таблицы"), "пустая таблица завершила замер");
                section.OpenFrom(repo, two, "Вторая");
                section.OpenFrom(repo, one, "Первая");
                await Until(() => section.CurrentCollectionId == one &&
                    !SmartBase.Logging.Diag.ActiveOperations.Contains("первые данные таблицы"), "смена таблицы завершила замер");
                AppSettings.SaveConstructorView("list");
                section.OpenFrom(repo, one, "Первая");
                await Until(() => Ready(one, "list"), "возврат к списку после таблицы");
                Console.WriteLine(OpeningTimer.Summary());
                if (records > RowPaging.PageSize)
                {
                    // Упреждающая страница может прийти раньше запрошенной.
                    // Заполнение буфера закрывает замер только при переходе к ней.
                    var pages = new VirtualRowList(repo, one, [], knownCount: records);
                    bool? finished = null;
                    pages.MeasureOpening(ok => finished = ok);
                    try
                    {
                        var early = pages[RowPaging.PageSize];
                        await Until(() => !early.IsLoading, "получение страницы в буфер");
                        Check(finished is null, "страница вне окна не завершила замер открытия");
                        pages.EnsureRange(RowPaging.PageSize, RowPaging.PageSize);
                        Check(finished is true, "переход к готовой странице завершил замер");
                    }
                    finally { pages.StopLoading(); }
                }
                if (records >= 100_000) await CheckDeepJump(repo, one, records);
                if (postgres)
                {
                    var begin = DateTime.Today.AddHours(10);
                    repo.SetFieldValue(record, date, new DateValue(begin, begin.AddHours(1), false).ToStorage());
                    await CheckDelayedMonth(host, db, one);
                    // Одна дата нужна до проверки конфликта перетаскивания. Теперь
                    // добавляем остальные события того же дня, не меняя первую запись.
                    host.Content = null;
                    events = Math.Min(250_000, records);
                    SeedEvents(db, one, date, events - 1, record);
                    Console.WriteLine($"После проверки переноса, событий сегодня {events}");
                }
                var user = repo.AddField(new DbField { CollectionId = one, Name = "Исполнитель", FieldType = "user" }).Id!.Value;
                repo.SetUserFieldTaskExec(user, true);
                await CheckCalendar(host, db, one, events, timeoutReads);
                await CheckTasks(host, db, one, records, timeoutReads);
                Check(repo.CountRecords(one) == records && repo.CountRecords(two) == 1, "число записей не изменилось");
                await CheckDerivedWindow(repo, two, other);
                await CheckRemoteRefresh(repo);
                await CheckCaptionRefresh(repo);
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

    private static async Task CheckCaptionRefresh(ConstructorRepository repo)
    {
        var clients = repo.AddCollection(new DbCollection { Name = "Сотрудники" }).Id!.Value;
        var client = repo.AddRecord(new DbRecord { CollectionId = clients, Title = "Автор" }).Id!.Value;
        var orders = repo.AddCollection(new DbCollection { Name = "Статьи" }).Id!.Value;
        var field = repo.AddField(new DbField
        {
            CollectionId = orders, Name = "Написал", FieldType = "relation",
            ConfigJson = new RelationConfig(clients, false).ToConfigJson(),
        }).Id!.Value;
        var article = repo.AddRecord(new DbRecord { CollectionId = orders, Title = "Статья" }).Id!.Value;
        repo.AddRecord(new DbRecord { CollectionId = orders, Title = "Новости" });
        repo.SetLinks(field, article, [client]);
        var cache = new RelationLinksCache();
        var list = new VirtualRowList(repo, orders, repo.GetFields(orders), relLinks: cache, knownCount: 2);
        try
        {
            bool Caption(string title) => cache.TryGetTargets(field, article, out var links)
                && links.Count == 1 && links[0].Display == title;
            list.EnsureRange(0, 1);
            await Until(() => Caption("Автор") && list.IsCellLoaded(1, field), "загрузка связанного заголовка");
            var adjacent = list[1];
            var before = adjacent.Revision;
            using var other = new AppDbContext(repo.DbPath);
            new ConstructorRepository(other).SetRecordTitle(client, "Редактор");
            Check(list.TryRefreshCells(new HashSet<int> { client }), "обновление по цели");
            await Until(() => Caption("Редактор"), "чужая правка цели");
            Check(ReferenceEquals(adjacent, list[1]) && adjacent.Revision == before,
                "правка имени клиента не должна перечитывать соседнюю строку");
        }
        finally { list.StopLoading(); }
    }

    private static async Task CheckRemoteRefresh(ConstructorRepository repo)
    {
        int id = repo.AddCollection(new DbCollection { Name = "Очередность" }).Id!.Value;
        int field = repo.AddField(new DbField { CollectionId = id, Name = "Код", FieldType = "text" }).Id!.Value;
        int a = repo.AddRecord(new DbRecord { CollectionId = id, Title = "Один" }).Id!.Value;
        int b = repo.AddRecord(new DbRecord { CollectionId = id, Title = "Два" }).Id!.Value;
        // Ограничиваем ожидание только для чтения этих двух строк одноразовой базы.
        using var fastTimeout = repo.IsPostgres ? new AppDbContext(
            new Npgsql.NpgsqlConnectionStringBuilder(repo.DbPath) { Options = "-c lock_timeout=100ms" }.ConnectionString) : null;
        var pageRepo = fastTimeout is null ? repo : new ConstructorRepository(fastTimeout)
            { MountedBaseId = repo.MountedBaseId, Permissions = repo.Permissions };
        var list = new VirtualRowList(pageRepo, id, repo.GetFields(id), knownCount: 2);
        try
        {
            list.EnsureRange(0, 1);
            await Until(() => list.IsCellLoaded(0, field) && list.IsCellLoaded(1, field), "начальное окно двух записей");
            var first = list[0];
            var second = list[1];
            Check(first.RecordId == a && second.RecordId == b, "исходный порядок");
            var version = second.Revision;
            // Правка и перестановка уже произошли, но пока пришло только
            // уведомление о ячейке. Перестановку учтет отдельный сброс.
            using var other = new AppDbContext(repo.DbPath);
            new ConstructorRepository(other).SetFieldValue(a, field, "Сосед");
            other.Database.ExecuteSqlInterpolated($"UPDATE db_records SET Position = -1000 WHERE Id = {b}");
            if (repo.IsPostgres)
            {
                using var gate = other.Database.BeginTransaction();
                other.Database.ExecuteSqlRaw("LOCK TABLE db_records IN ACCESS EXCLUSIVE MODE");
                var retries = list.PageRetries;
                Check(list.TryRefreshCells(new HashSet<int> { a }), "принята правка при блокировке");
                await Until(() => list.PageRetries > retries, "получен таймаут, назначен повтор чтения страницы");
                gate.Rollback();
            }
            else Check(list.TryRefreshCells(new HashSet<int> { a }), "принята правка первой записи");
            await Until(() => list.IsCellLoaded(0, field), "обновилась ячейка");
            Check(first.RecordId == a && first.GetRaw(field) == "Сосед" && second.RecordId == b
                && second.Revision == version, "обновлена именно затронутая запись без подмены соседней");
            Check(list.TryRefreshCells(new HashSet<int> { a }), "начато повторное чтение");
            first[TableRowVm.TitleKey] = "Наш ввод";
            await Until(() => list.IsCellLoaded(0, field) && !SharedCellEdits.Busy(pageRepo), "сохранена правка при чтении");
            // Список с коротким таймаутом работает через отдельный контекст.
            // Сверяем с сохраненными строками, минуя кеш создавшего их контекста.
            var stored = other.DbRecords.AsNoTracking().Where(r => r.CollectionId == id)
                .Select(r => new { r.Id, r.Title }).ToDictionary(r => r.Id, r => r.Title);
            Check(first[TableRowVm.TitleKey] == "Наш ввод" && stored[a] == "Наш ввод"
                && stored[b] == "Два", "правка сохранилась за исходным номером");
            list.Reset();
            list.EnsureRange(0, 1);
            await Until(() => list.IsCellLoaded(1, field), "пришла новая последовательность");
            Check(list[0].RecordId == b && list[1].RecordId == a && list[1].GetRaw(field) == "Сосед"
                && list[1][TableRowVm.TitleKey] == "Наш ввод" && list[0][TableRowVm.TitleKey] == "Два",
                "после перестановки оба значения на месте");
        }
        finally { list.StopLoading(); }
    }

    private static async Task CheckDerivedWindow(ConstructorRepository repo, int target, int other)
    {
        foreach (var type in new[] { "lookup", "rollup", "date_period" })
        {
            var id = repo.AddCollection(new DbCollection { Name = "Расчет " + type }).Id!.Value;
            var row = repo.AddRecord(new DbRecord { CollectionId = id, Title = "Одна" }).Id!.Value;
            var period = type == "date_period";
            var source = repo.AddField(new DbField
            {
                CollectionId = id, Name = "Основа", FieldType = period ? "date" : "relation",
                ConfigJson = period ? "{}" : new RelationConfig(target, false).ToConfigJson(),
            }).Id!.Value;
            if (period) repo.SetFieldValue(row, source, "2026-10-28T09:00/2026-10-28T11:00");
            else repo.SetLinks(source, row, [other]);
            var list = new VirtualRowList(repo, id, repo.GetFields(id), knownCount: 1);
            try
            {
                list.SetFieldWindow(null);
                list.EnsureRange(0, 0);
                await Until(() => !list[0].IsLoading, "строка до добавления расчета");
                var field = repo.AddField(new DbField
                {
                    CollectionId = id, Name = "Значение", FieldType = type, IsSystem = period,
                    ConfigJson = period ? new DatePeriodConfig(source, Automatic: true).ToConfigJson()
                        : new RelationComputedConfig(source, "__title__", type == "lookup" ? "lookup" : "count").ToConfigJson(),
                }).Id!.Value;
                list.SetFields(repo.GetFields(id));
                list.SetFieldWindow([field]);
                string expected = type switch { "lookup" => "Вторая запись", "rollup" => "1", _ => "7200" };
                foreach (var stage in new[] { "дочитка", "первая страница" })
                {
                    if (stage == "первая страница") list.Reset();
                    list.EnsureRange(0, 0);
                    await Until(() => list.IsCellLoaded(0, field), $"загружено поле {type}, {stage}");
                    Check(list[0].GetRaw(field) == expected, $"значение поля {type}, {stage}");
                }
            }
            finally { list.StopLoading(); }
        }
    }

    private static async Task CheckDeepJump(ConstructorRepository repo, int collection, int records)
    {
        var pages = new VirtualRowList(repo, collection, [], knownCount: records);
        try
        {
            const int size = RowPaging.PageSize;
            async Task CheckWindow(int boundary, bool down)
            {
                int first = boundary - (down ? size : 2 * size);
                int last = first + 3 * size - 1;
                var baseline = pages.DeepPageReads;
                pages.EnsureRange(boundary - 11, boundary + 11);
                await Until(() => !pages[boundary - 11].IsLoading && !pages[boundary + 11].IsLoading
                    && !pages[down ? last : first].IsLoading, "строки на границе страниц и соседний буфер");
                Check(pages.DeepPageReads == baseline + 1, "одно дальнее смещение для трех страниц");
                var expected = repo.GetRecordsPage(collection, first, 3 * size, total: records);
                Check(expected.Select(r => r.Id!.Value).SequenceEqual(
                    Enumerable.Range(first, 3 * size).Select(i => pages[i].RecordId)),
                    "нет пропусков и повторов при смене направления");
            }
            await CheckWindow(60_000, down: true);
            await CheckWindow(20_000, down: false);
            // Заменяем окно до ответа. Нельзя ждать сброшенную страницу
            // или заполнить ее старой версией при возврате в то же место.
            pages.EnsureRange(39_990, 40_010);
            pages.EnsureRange(79_990, 80_010);
            await CheckWindow(40_000, down: false);
            pages.EnsureRange(49_990, 50_010);
            pages.Reset();
            await CheckWindow(70_000, down: true);
            pages.Reset();
            var started = pages.DeepPageReads;
            // Серия смены диапазона за один оборот диспетчера. До остановки
            // ползунка нельзя открывать по подключению на каждое положение.
            var final = 0;
            for (var i = 0; i < 14; i++)
            {
                final = 16_000 + i * 4000;
                pages.EnsureRange(final + 2, final + 27);
            }
            await Until(() => !pages[final + 2].IsLoading, "остановка ползунка");
            Check(pages.DeepPageReads - started <= 2 && pages.PageRetries == 0,
                "быстрая прокрутка без запросов для отброшенных промежуточных страниц");
            var shown = pages[final + 2].RecordId;
            Check(repo.GetRecordsPage(collection, final + 2, 1).Single().Id == shown,
                "конечное положение ползунка показывает нужную строку");
        }
        finally { pages.StopLoading(); }
    }

    private static DatabaseManager OpenPostgres(bool timeoutReads)
    {
        var password = Environment.GetEnvironmentVariable("SMARTBASE_BENCH_PG")
            ?? throw new InvalidOperationException("Нужен отдельный локальный тестовый PostgreSQL");
        var info = new PgConnectionInfo("localhost", 5455, "sb_firstpaint", "postgres", password, "Disable");
        DesktopChecks.RequireEmptyPostgres(info.ToConnectionString());
        var cs = new Npgsql.NpgsqlConnectionStringBuilder(info.ToConnectionString());
        if (timeoutReads) cs.Options = "-c lock_timeout=1200ms";
        return DatabaseManager.Open(1, "Стенд", cs.ConnectionString, "postgres");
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
        sql.SetCommandTimeout(600);
        var start = DateTime.Today.AddHours(10).ToString("o");
        sql.ExecuteSqlInterpolated($"""
            WITH RECURSIVE n(i) AS (SELECT 2 UNION ALL SELECT i+1 FROM n WHERE i < {records})
            INSERT INTO db_records (CollectionId, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy, Position, AllDay, Title)
            SELECT {id}, {start}, {start}, 'Стенд', 'Стенд', 10000+i*10, 0, 'Запись ' || i FROM n
            """);
        if (events > 0) SeedEvents(db, id, date, events, 0);
        Console.WriteLine($"Записей {records}, событий сегодня {events}");
        sql.SetCommandTimeout((int?)null);
    }

    private static void SeedEvents(DatabaseManager db, int id, int date, int events, int except)
    {
        var sql = db.Context.Database;
        var start = DateTime.Today.AddHours(10).ToString("o");
        var end = DateTime.Today.AddHours(11).ToString("o");
        sql.SetCommandTimeout(600);
        sql.ExecuteSqlInterpolated($"""
            INSERT INTO calendar_index (RecordId, FieldId, CollectionId, StartIso, EndIso, AllDay)
            SELECT Id, {date}, {id}, {start}, {end}, 0 FROM db_records
            WHERE CollectionId = {id} AND Id <> {except} ORDER BY Id LIMIT {events}
            """);
        sql.SetCommandTimeout((int?)null);
    }

    // Только одноразовая sb_firstpaint. Ограничение ожидания действует на подключения
    // этого процесса, настройки сервера не меняются. Отпускаем блокировку после
    // реального отказа PostgreSQL 55P03 и ждем повторного чтения самим разделом.
    private sealed class ReadBlock : IDisposable
    {
        private readonly Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction _block;
        private readonly TaskCompletionSource _timeout = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ReadBlock(DatabaseManager db)
        {
            _block = db.Context.Database.BeginTransaction();
            try
            {
                db.Context.Database.ExecuteSqlRaw(
                    "LOCK TABLE db_records, calendar_index, calendar_day_counts IN ACCESS EXCLUSIVE MODE");
                AppDomain.CurrentDomain.FirstChanceException += OnError;
            }
            catch { _block.Dispose(); throw; }
        }

        private void OnError(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
        {
            if (e.Exception is Npgsql.PostgresException { SqlState: "55P03" }) _timeout.TrySetResult();
        }

        public async Task ReleaseAsync(Window host, string name)
        {
            // Сетка появляется немедленно. Статус долгого чтения появляется через
            // 400 мс, иначе при быстрых переходах он мигал бы в каждом кадре.
            await Task.Delay(550);
            host.UpdateLayout();
            Check(host.GetVisualDescendants().OfType<TextBlock>().Any(t =>
                    t.IsEffectivelyVisible && t.Bounds.Width > 0 && t.Bounds.Height > 0 &&
                    t.Text?.StartsWith("Загрузка", StringComparison.Ordinal) == true),
                $"{name}, видна загрузка");
            await _timeout.Task.WaitAsync(TimeSpan.FromSeconds(10));
            _block.Rollback();
            Console.WriteLine($"OK {name}, получен 55P03, блокировка снята");
        }

        public void Dispose()
        {
            AppDomain.CurrentDomain.FirstChanceException -= OnError;
            _block.Dispose();
        }
    }

    private static async Task CheckCalendar(Window host, DatabaseManager db, int id, int events, bool timeoutReads)
    {
        var cal = new CalendarControllerView { IsVisible = false };
        host.Content = cal;
        cal.Initialize([db], db.Categories);
        cal.SetActiveIds(new() { [db.DbId] = [id] });
        var method = typeof(CalendarControllerView).GetMethod("SwitchView", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var views = cal.FindControl<Grid>("ViewsHost")!;
        foreach (int index in new[] { 4, 0, 1, 2, 3, 5, 6 })
        {
            using var block = timeoutReads ? new ReadBlock(db) : null;
            var time = Stopwatch.StartNew();
            cal.IsVisible = true;
            method.Invoke(cal, [index]);
            var view = views.Children.Single(v => v.IsVisible);
            host.UpdateLayout();
            Check(view.Bounds.Width > 0 && view.Bounds.Height > 0, $"вид {index}, разметка за {time.ElapsedMilliseconds} мс");
            if (index < 2)
            {
                var items = view.FindControl<ItemsControl>(index == 0 ? "EventsList" : "RowsList")!;
                Check(items.ItemCount > 0, "строки до подсчета");
                if (block is not null) await block.ReleaseAsync(host, $"Вид {index}");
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
                if (block is not null) await block.ReleaseAsync(host, $"Вид {index}");
                await Until(() => Equals(Field(cal, "_gridGen"), Field(cal, "_gridFinished")) &&
                    (block is null || (index == 5
                        ? Field(cal, "_gridTotals") is Dictionary<DateOnly, int> counts &&
                          counts.GetValueOrDefault(DateOnly.FromDateTime(DateTime.Today)) == events
                        : Field(cal, "_gridRecords") is IList { Count: > 0 })), $"вид {index}, чтение завершено");
                if (index is 4 or 5)
                    Check(Field(cal, "_gridTotals") is Dictionary<DateOnly, int> totals &&
                          totals.GetValueOrDefault(DateOnly.FromDateTime(DateTime.Today)) == events, "точный счетчик дня");
                if (block is not null)
                    Check(!cal.FindControl<NavbarCalendar>("NavbarControl")!.FindControl<TextBlock>("LoadingLabel")!.IsVisible,
                        $"вид {index}, статус загрузки снят");
                if (index != 5) Check(Field(cal, "_gridRecords") is IList { Count: > 0 }, "события в сетке");
            }
            if (block is not null) await CheckFrame(host, $"вид {index}");
        }
        method.Invoke(cal, [4]);
        cal.SetActiveIds(new() { [db.DbId] = [] });
        await Until(() => Equals(Field(cal, "_gridGen"), Field(cal, "_gridFinished")), "смена источника");
        await Task.Delay(200);
        Check(Field(cal, "_gridRecords") is IList { Count: 0 }, "устаревший ответ отброшен");
    }

    // Дать X11 вывести готовый кадр для снимка до перехода к следующему виду.
    private static async Task CheckFrame(Window host, string name)
    {
        host.UpdateLayout();
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Console.WriteLine($"OK {name}, готовый кадр");
        await Task.Delay(450);
    }

    private static async Task CheckTasks(Window host, DatabaseManager db, int id, int expected, bool timeoutReads)
    {
        var tasks = new TasksControllerView { IsVisible = false };
        host.Content = tasks;
        tasks.Initialize([db]);
        tasks.SetActiveIds(new() { [db.DbId] = [id] });
        var list = tasks.FindControl<TaskListView>("TaskList")!;
        var cards = list.FindControl<ItemsControl>("CardsHost")!;
        using var block = timeoutReads ? new ReadBlock(db) : null;
        var clock = Stopwatch.StartNew();
        tasks.IsVisible = true;
        if (block is not null)
        {
            host.UpdateLayout();
            Check(list.IsEffectivelyVisible && list.Bounds.Width > 0 && list.Bounds.Height > 0,
                "задачи, разметка до чтения");
            await block.ReleaseAsync(host, "Задачи");
        }
        await Until(() => cards.ItemCount > 1 && cards.Items[1] is TaskCardVm { IsPlaceholder: false },
                    "первая карточка", clock);
        host.UpdateLayout();
        var input = list.FindControl<TextBox>("QuickTitle")!;
        var center = input.TranslatePoint(new Point(input.Bounds.Width / 2, input.Bounds.Height / 2), host);
        Check(input.IsEffectivelyVisible && center is { } p && host.InputHitTest(p) is Visual hit
              && (input == hit || hit.GetVisualAncestors().Contains(input)),
              "поле ввода видно и доступно для нажатия при загрузке");
        if (cards.Items[0] is TaskGroupHeaderVm { Loading: true } header)
            Check(header.ProgressText == "Загрузка…" && !cards.IsHitTestVisible, "счетчик и защита от ранней правки");
        var first = ((TaskCardVm)cards.Items[1]!).Task.Id;
        await Until(() => cards.ItemCount == expected + 1 && cards.Items[0] is TaskGroupHeaderVm { Loading: false } group &&
            group.TotalCount == expected && cards.Items[1] is TaskCardVm { IsPlaceholder: false }, "точное число задач", clock);
        Check(((TaskCardVm)cards.Items[1]!).Task.Id == first, "после подсчета первая карточка сохранилась");
        if (block is not null) await CheckFrame(host, "задачи");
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
