using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.EntityFrameworkCore;
using SmartBase.Controls.Widgets;
using SmartBase.Core;
using SmartBase.Core.Models;
using SmartBase.Controls.Components;
using SmartBase.Database;
using SmartBase.Logging;
using SmartBase.Settings;
using SmartBase.Utils;
using SmartBase.ViewModels.ConstructorDb;
using SmartBase.Views;
using SmartBase.Views.ConstructorDb;
using SmartBase.Views.Tasks;

namespace SmartBase.Tests.Sections;

// Настоящий платформенный цикл событий, в том числе X11. У приложения собственный временный
// реестр, подготовленный desktopseed. Не открываем пользовательский профиль и не используем
// другие подключения. Для повторного запуска нужны тот же каталог, параметры и локальный стенд.
internal static partial class DesktopChecks
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    // В 3.0.3 завершенные работы удалялись из меню. Читаем признак по имени,
    // чтобы одна сборка стенда измеряла и эту версию, и текущую.
    private static readonly PropertyInfo? Finished = typeof(BackgroundJob).GetProperty("Finished");

    internal static bool StartupWork()
    {
        if (BackgroundJobs.AnyFailed)
            throw new InvalidOperationException("На старте есть неуспешная фоновая работа");
        return WalCheckpointer.Busy || BackgroundJobs.All.Any(j => Finished?.GetValue(j) is not true);
    }
    private static object? Field(object item, string name) => item.GetType().GetField(name, Private)?.GetValue(item);

    // Верхнеуровневая программа стенда не помечена [STAThread]. В Windows
    // оконному потоку нужен STA, на macOS оставляем главный поток процесса.
    internal static int OnWindowThread(Func<int> run)
    {
        if (!OperatingSystem.IsWindows() || Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            return run();
        int result = 1;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? error = null;
        var thread = new Thread(() =>
        {
            try { result = run(); }
            catch (Exception ex) { error = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        error?.Throw();
        return result;
    }

    public static int Run(string dir, bool seed, int rows, int idle, bool postgres, bool profile, bool exercise,
        int cycles, bool inspect, bool large, bool memoryCheck, int rankCount, bool snapshots, bool views, int viewIdle, string? serverStat, string? peer = null, bool autoLinks = false)
    {
        if (serverStat is not null && (!postgres || !OperatingSystem.IsLinux() || Path.GetFileName(serverStat) != "cpu.stat"))
            throw new ArgumentException("--pg-cpu-stat требует --test-pg и файл cpu.stat на Linux");
        if (cycles is < 1 or > 20) throw new ArgumentOutOfRangeException(nameof(cycles));
        if (rankCount is < 0 or > 1_000_000) throw new ArgumentOutOfRangeException(nameof(rankCount));
        if ((large || cycles > 1) && !exercise) throw new ArgumentException("Нужен параметр --exercise");
        if (viewIdle < 0 || viewIdle > 0 && !views)
            throw new ArgumentException("--view-idle задает секунды ожидания после переключения с --views");
        if (idle < 1) throw new ArgumentOutOfRangeException(nameof(idle));
        if (autoLinks && (peer is not null || inspect || exercise))
            throw new ArgumentException("Для ручного изменения связей и запуска второго процесса нужен обычный набор стенда.");
        var header = $"{(autoLinks ? "desktop-auto-v1" : "desktop-v2")} {postgres} {rows} ";
        var token = "";
        if (seed)
        {
            if (Directory.Exists(dir)) throw new InvalidOperationException("Нужен новый каталог");
            Directory.CreateDirectory(dir);
        }
        else
        {
            var marker = File.ReadAllText(Path.Combine(dir, Marker));
            if (!marker.StartsWith(header, StringComparison.Ordinal)
                || !Guid.TryParseExact(marker[header.Length..], "N", out _))
                throw new InvalidOperationException("Запустите desktopseed с теми же параметрами");
            token = marker[header.Length..];
        }
        SQLitePCL.Batteries_V2.Init();
        var path = Path.Combine(dir, "database.db");
        var prefix = Path.Combine(dir, $"desktop-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Environment.ProcessId}");
        var trace = prefix + ".nettrace";
        MainWindow? shown = null;
        if (snapshots && !seed) Directory.CreateDirectory(prefix);
        var spans = new List<Sampler.Span>();
        var sampler = profile ? new Sampler(trace, bufferMb: 96) : null;
        using var process = Process.GetCurrentProcess();
        var activity = Activity.Capture(serverStat, postgres);
        var clock = Stopwatch.StartNew();
        var cpu = process.TotalProcessorTime;
        var start = DateTime.UtcNow;
        // Пик с начала процесса позволяет заметить краткий рост памяти даже
        // между фазами. На платформе без этого счетчика оставляем графу пустой.
        string PeakMemory()
        {
            try
            {
                var peak = process.PeakWorkingSet64;
                return peak > 0 ? FormattableString.Invariant($" peak_rss_mib={peak / 1048576.0:F1}") : "";
            }
            catch (Exception error) when (error is NotSupportedException or InvalidOperationException
                                                or System.ComponentModel.Win32Exception)
            {
                return "";
            }
        }
        void Phase(string name)
        {
            process.Refresh();
            var now = DateTime.UtcNow;
            var used = process.TotalProcessorTime;
            var ms = clock.Elapsed.TotalMilliseconds;
            var cpuMs = (used - cpu).TotalMilliseconds;
            var counters = Activity.Capture(serverStat, postgres).Since(activity);
            spans.Add(new(start, now, name, AnyThread: true));
            if (snapshots && shown is not null)
            {
                // Для сравнения разметки на разных ОС. Рамка системного окна и всплывающие
                // слои композитора в эти кадры не входят. Скорость меряем без этого ключа.
                var visual = shown.OwnedWindows.LastOrDefault(w => w.IsVisible) ?? shown;
                using var image = new Avalonia.Media.Imaging.RenderTargetBitmap(
                    PixelSize.FromSize(visual.Bounds.Size, visual.RenderScaling),
                    new Vector(96 * visual.RenderScaling, 96 * visual.RenderScaling));
                image.Render(visual);
                image.Save(Path.Combine(prefix, name + ".png"));
            }
            Console.WriteLine(FormattableString.Invariant(
                $"desktop phase={name} end={now:O} ms={ms:F1} cpu_ms={cpuMs:F1} cpu_pct={100 * cpuMs / ms:F2} rss_mib={process.WorkingSet64 / 1048576.0:F1} managed_mib={GC.GetTotalMemory(false)/1048576.0:F1} sqlite_mib={SQLitePCL.raw.sqlite3_memory_used()/1048576.0:F1} gc_committed_mib={GC.GetGCMemoryInfo().TotalCommittedBytes/1048576.0:F1} allocated_mib={GC.GetTotalAllocatedBytes(false)/1048576.0:F1}{counters}{PeakMemory()}"));
            activity = Activity.Capture(serverStat, postgres);
            start = DateTime.UtcNow;
            // Рендер снимка и запись файла не входят в следующую фазу.
            cpu = process.TotalProcessorTime;
            clock.Restart();
        }
        if (!seed && peer is null) SmartBase.Program.BuildAvaloniaApp().SetupWithoutStarting();
        using var registry = DatabaseRegistry.Open(path, Path.Combine(dir, "app.db"));
        AppSettings.AttachStore(registry);
        CurrentUser.AttachStore(registry);
        if (seed)
        {
            registry.Set("autoUpdate", "False");
            registry.Set("notificationsEnabled", "True");
            AppSettings.SaveConstructorView("table");
            Seed(dir, registry, rows, postgres, autoLinks, header);
            return 0;
        }
        var entries = registry.GetAll();
        if (entries.Count != 9 || entries.Any(e => e.IsPostgres
            ? !postgres || e.PgHost != "127.0.0.1" || e.PgPort != 5455 || !PgNames.Contains(e.PgDatabase)
            : Path.GetDirectoryName(Path.GetFullPath(e.Path)) != dir || !File.Exists(e.Path)))
            throw new InvalidOperationException("Нужен исходный набор баз стенда");
        if (entries.Count(e => e.IsPostgres) != (postgres ? 2 : 0)
            || entries.Single(e => e.IsDefault).Path != path)
            throw new InvalidOperationException("Изменился состав баз стенда");
        foreach (var entry in entries) RequireDesktopFixture(entry, token);
        if (peer is not null) return WriteAsPeer(entries, peer);
        AppTheme.Init();
        FontScale.Init();
        ConstructorSettings.Init();
        CalendarSettings.Init();
        TaskSettings.Init();
        ShortcutSettings.Init();
        Scaling.SetScale(1);
        using var ws = Workspace.Attach(registry, DatabaseManager.Open(entries.Single(e => e.IsDefault).Id, "Основная", path));
        using var exit = new CancellationTokenSource();
        int result = 1;
        Dispatcher.UIThread.Post(async () =>
        {
            var window = new MainWindow(ws) { Width = 1320, Height = 820 };
            try
            {
                window.Show();
                shown = window;
                await Until(() => ws.Mounted.Count == 9, "Подключение девяти баз");
                Phase("mount");
                // Ждем именно окончания работы, а не истечения фиксированного времени.
                await Task.Delay(3000);
                var quiet = Stopwatch.StartNew();
                await Until(() =>
                {
                    if (Field(window, "_integrityRunning") is true ||
                        Field(window, "_integrityPending") is true ||
                        Field(window, "_relationChangesRunning") is true ||
                        Field(window, "_relationRefreshAll") is true || Diag.Busy || StartupWork())
                        quiet.Restart();
                    return quiet.Elapsed >= TimeSpan.FromSeconds(5);
                }, "Окончание запуска", 1800, 250);
                Phase("startup");
                // В 3.0.3 счетчиков еще нет. Эту же сборку стенда запускаем
                // с исходной программой для сопоставления потребления ЦП.
                var hasCounters = typeof(MainWindow).Assembly.GetType("SmartBase.Core.BackgroundMetrics") is not null;
                var settled = hasCounters ? ServiceCounts("startup") : default;
                await Task.Delay(TimeSpan.FromSeconds(idle));
                Phase("idle");
                if (hasCounters && ServiceCounts("idle") != settled)
                    throw new Exception("Повтор работы со связями в отсутствие правок");
                if (inspect) await CheckNotification(window, Phase);
                var module = window.FindControl<ConstructorControllerView>("ConstructorModule")!;
                var table = module.FindControl<TableView>("TableViewCtrl")!;
                var surface = table.DrawnPanel.Surface;
                void Show(string section) => typeof(MainWindow).GetMethod("ShowModule", Private)!.Invoke(window, [section]);
                async Task Open(DatabaseManager db, string label)
                {
                    var repo = db.Constructor;
                    var col = repo.GetAllCollections().Single(c => c.Name == Orders).Id!.Value;
                    typeof(MainWindow).GetField("_currentConstructorDbId", Private)!.SetValue(window, db.DbId);
                    var sw = Stopwatch.StartNew();
                    module.OpenFrom(repo, col, Orders);
                    var sync = sw.Elapsed.TotalMilliseconds;
                    typeof(MainWindow).GetMethod("ApplyConstructorContentVisibility", Private)!.Invoke(window, [true]);
                    if (inspect)
                    {
                        var preview = module.FindControl<Control>("TablePreview");
                        Console.WriteLine(FormattableString.Invariant(
                            $"request {label} ms={sync:F1} preview={preview?.IsEffectivelyVisible == true}"));
                        if (preview?.IsEffectivelyVisible != true)
                            throw new Exception($"Нет разметки в начале открытия {label}");
                        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                        Phase(label + "_request");
                    }
                    // При переходе с уже открытой таблицы ее старые строки не засчитываем.
                    bool HasRows() => surface.Rows is { Count: > 1 } rows &&
                        ReferenceEquals(Field(rows, "_repo"), repo) && Equals(Field(rows, "_collectionId"), col);
                    await Until(HasRows, "Сетка");
                    Phase(label + "_grid");
                    await Until(() => HasRows() && surface.Rows is { } r && !r[0].IsLoading && !r[0].IsAddRow &&
                                      surface.VisibleCellsLoaded(), "Первая страница");
                    Phase(label + "_data");
                    await Task.Delay(1000);
                    void CheckLinkText()
                    {
                        if (!inspect) return;
                        var def = table.DrawnPanel.Columns.Single(c => c.Relation is not null);
                        var (begin, last) = surface.VisibleRows();
                        var shown = 0;
                        var draw = surface.GetType().GetMethod("RelationText", Private)!;
                        for (var i = Math.Max(0, begin); i <= last && i < surface.RowCount; i++)
                        {
                            var row = surface.Rows![i];
                            if (row.IsAddRow) continue;
                            if (row.IsLoading) throw new InvalidOperationException("Нет видимой записи");
                            var caption = draw.Invoke(surface, [row, def]) as string;
                            var expected = $"Клиент {1 + row.RecordId % 100}";
                            if (caption != expected)
                                throw new InvalidOperationException($"Подпись связи {label}, строка {i + 1}, ожидали {expected}, показано «{caption}»");
                            shown++;
                        }
                        if (shown == 0) throw new InvalidOperationException("Не проверено ни одной подписи связи");
                        Console.WriteLine($"captions {label} first={begin} checked={shown}");
                    }
                    CheckLinkText();
                    Phase(label + "_paint");
                    foreach (var step in new Action[] { table.ScrollRowsPageForward, table.ScrollRowsPageForward,
                                 table.ScrollRowsPageForward, table.ScrollRowsToEnd, table.ScrollRowsToStart })
                    {
                        step();
                        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                        await Until(() => HasRows() && surface.VisibleCellsLoaded(), "Прокрутка");
                        CheckLinkText();
                    }
                    Phase(label + "_scroll");
                    if (inspect && label != "return" && rows > 10000)
                    {
                        surface.OffsetX = 1_000_000;
                        await Until(() => surface.OffsetX > 0 && surface.VisibleCellsLoaded(), "Последние колонки");
                        Phase(label + "_horizontal");
                        surface.OffsetX = 0;
                        await Until(() => surface.VisibleCellsLoaded(), "Возврат к названию");
                        CheckLinkText();
                        await CheckColumnCache(db, col, rows);
                        Phase(label + "_cache");
                    }
                    if (inspect && label != "return")
                    {
                        var link = table.DrawnPanel.Columns.Single(c => c.Relation is not null);
                        var draw = surface.GetType().GetMethod("RelationText", Private)!;
                        await CheckPeer(dir, label, rows, postgres, surface, (ChangePoller)Field(window, "_changes")!, () =>
                            surface.Rows is { Count: > 1 } list && !list[0].IsLoading
                                ? draw.Invoke(surface, [list[0], link]) as string : null);
                        CheckLinkText();
                        Phase(label + "_remote");
                    }
                    if (rankCount > 0 && label != "return")
                    {
                        var changed = repo.GetRowHeights(col).Keys.Order().ToArray();
                        if (changed.Length < rankCount) throw new ArgumentException("Не хватает заданных высот строк");
                        var sample = Enumerable.Range(0, rankCount).Select(i =>
                            changed[(int)((long)i * changed.Length / rankCount)]).ToArray();
                        var min = db.Context.DbRecords.Where(r => r.CollectionId == col).Min(r => r.Id);
                        var timer = Stopwatch.StartNew();
                        var ranks = await repo.RankRecordsAsync(col, sample, false, null, true);
                        timer.Stop();
                        if (sample.Any(id => ranks.GetValueOrDefault(id, -1) != id - min))
                            throw new Exception("Неверная позиция строки измененной высоты");
                        Console.WriteLine(FormattableString.Invariant(
                            $"ranks {label} count={ranks.Count} ms={timer.Elapsed.TotalMilliseconds:F1}"));
                        Phase(label + "_ranks");
                    }
                }
                Show("constructor");
                await Open(ws.Default, "sqlite");
                if (postgres) await Open(ws.Mounted.Single(m => m.Name == PgNames[0]), "pg");
                Show("calendar");
                await Until(() => Field(Field(window, "_calendarView")!, "_gridRecords") is
                    List<CalendarRecord> events && events.Any(e => e.DbId == ws.Default.DbId), "Событие основной базы");
                Phase("calendar");
                await Task.Delay(TimeSpan.FromSeconds(idle));
                Phase("calendar_idle");
                Show("tasks");
                await Until(() => (Field(window, "_tasksView") as TasksControllerView)?.FindControl<TaskListView>("TaskList")
                        ?.FindControl<ItemsControl>("CardsHost") is { ItemCount: > 1 } cards &&
                        cards.Items[1] is TaskCardVm { IsPlaceholder: false }, "Первая задача");
                Phase("tasks");
                await Task.Delay(TimeSpan.FromSeconds(idle));
                Phase("tasks_idle");
                if (views)
                {
                    Show("constructor");
                    var saved = AppSettings.LoadConstructorView();
                    try
                    {
                        AppSettings.SaveConstructorView("list");
                        await CheckViews(window, module, ws.Default, "sqlite", Phase, viewIdle);
                        if (postgres)
                            await CheckViews(window, module, ws.Mounted.Single(m => m.Name == PgNames[0]), "pg", Phase, viewIdle);
                    }
                    finally { AppSettings.SaveConstructorView(saved); }
                }
                if (exercise)
                {
                    Show("constructor");
                    await Open(ws.Default, "return");
                    for (var cycle = 1; cycle <= cycles; cycle++)
                    {
                        await Exercise(window, ws, s => Phase(cycles == 1 ? s : $"{s}_{cycle}"), inspect, large);
                        if (memoryCheck) MemoryReport($"rest_{cycle}");
                    }
                    await Task.Delay(TimeSpan.FromSeconds(idle));
                    Phase("post_idle");
                    if (hasCounters) ServiceCounts("post_idle");
                }
                if (inspect)
                {
                    Show("settings");
                    await CheckDiagnostics(window, Phase);
                    if (exercise) await CheckCompactQueue(window, ws, Phase);
                }
                if (autoLinks)
                {
                    var targets = ws.Mounted.Select(m => (m.DbId, m.Constructor.DbPath, m == ws.Default)).ToArray();
                    var root = ws.Default.Constructor.MountedBaseId;
                    await Task.Run(() => VerifyAutomatic(targets, root, rows));
                    Phase("verify_auto");
                }
                if (memoryCheck)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    await Task.Delay(2000);
                    MemoryReport("after_gc", trim: true);
                    Phase("after_gc");
                    await Task.Delay(2000);
                    MemoryReport("after_trim");
                    Phase("after_trim");
                }
                result = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            finally
            {
                window.Close();
                exit.Cancel();
            }
        });
        Dispatcher.UIThread.MainLoop(exit.Token);
        if (inspect && result == 0 &&
            new[] { "_host", "_manager" }.Any(name =>
                typeof(AppNotifications).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null) is not null))
        {
            Console.Error.WriteLine("Слой уведомлений удерживает закрытое окно");
            result = 1;
        }
        if (sampler is not null)
        {
            sampler.Stop();
            // Выборка может приходиться на ожидание базы. Для сопоставления
            // с процессорным временем ОС сохраняем также момент и номер потока.
            using var samples = new StreamWriter(prefix + ".samples.tsv");
            samples.WriteLine("unix_ms\tthread\tphase\tmethod");
            // Для длительного прогона храним только счетчики. Стеки доступны в исходном файле.
            var hits = new Dictionary<Sampler.Span, Dictionary<string, int>>();
            Sampler.Collect(trace, -1, spans, (at, tid, span, frames) =>
            {
                var method = Sampler.Short(frames.First(Sampler.IsApp));
                samples.WriteLine($"{new DateTimeOffset(at).ToUnixTimeMilliseconds()}\t{tid}\t{span.Label}\t{method}");
                if (!hits.TryGetValue(span, out var counts)) hits[span] = counts = [];
                counts[method] = counts.GetValueOrDefault(method) + 1;
            }, streamOnly: true);
            if (hits.Count == 0) throw new InvalidDataException("В профиле нет выборок SmartBase.");
            foreach (var span in spans)
                if (hits.TryGetValue(span, out var counts))
                    foreach (var (method, count) in counts.OrderByDescending(p => p.Value).Take(12))
                        Console.WriteLine($"profile {span.Label} {method} samples={count}");
        }
        return result;
    }

    private static async Task Until(Func<bool> condition, string stage, int seconds = 180, int delay = 15)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed.TotalSeconds > seconds) throw new TimeoutException(stage + " " + Diag.ActiveOperations);
            await Task.Delay(delay);
        }
    }

    private static async Task CheckColumnCache(DatabaseManager manager, int collection, int count)
    {
        var repo = manager.Constructor;
        var fields = repo.GetFields(collection);
        var date = fields.Single(f => f.Name == "Дата").Id!.Value;
        var columns = fields.Select(f => f.Id!.Value).Where(id => id != date).Prepend(date).Take(200).ToArray();
        var list = new VirtualRowList(repo, collection, fields, knownCount: count, relLinks: new RelationLinksCache());
        var first = columns[..100];
        var second = columns[100..];
        async Task Load(int row, int[] window)
        {
            list.SetFieldWindow(window);
            list.EnsureRange(row, row + 20);
            await Until(() => list.IsCellLoaded(row, window[^1]), "Часть колонок страницы", 30);
        }
        try
        {
            await Load(0, first);
            var original = Enumerable.Range(0, RowPaging.PageSize).First(i => list[i].GetRaw(date).Length > 0);
            var value = list[original].GetRaw(date);
            // По ширине одного окна все 13 страниц поместились бы. Вместе с
            // дочитанными колонками они превысили бы лимит в 400 тысяч ячеек.
            for (var page = 0; page < 13; page++)
            {
                await Load(page * RowPaging.PageSize, first);
                await Load(page * RowPaging.PageSize, second);
            }
            if (list.CachedCells > RowPaging.CellBudget || list.TryGetCached(original) is not null)
                throw new Exception("Не освобождены просмотренные колонки");
            Console.WriteLine($"columns cache={list.CachedCells} limit={RowPaging.CellBudget}");
            await Load(0, first);
            if (list[original].GetRaw(date) != value) throw new Exception("Не восстановилось значение даты");
            int distant = 12 * RowPaging.PageSize;
            var away = list.TryGetCached(distant) ?? throw new Exception("Нет дальней страницы перед обновлением");
            await Until(() => list.TryRefreshCells(new HashSet<int> { away.RecordId }), "Обновление по чужой правке", 30);
            if (list.TryGetCached(distant) is not null) throw new Exception("Обновление за пределами окна");
            await Load(distant, first);
            if (list.TryGetCached(distant) is null) throw new Exception("Страница не вернулась при прокрутке");
        }
        finally { list.StopLoading(); }
    }

    private static (long Catalog, long Auto, long Rules) ServiceCounts(string phase)
    {
        var catalog = BackgroundMetrics.Catalog.Started;
        var auto = BackgroundMetrics.Auto.Started;
        var full = BackgroundMetrics.Check.Started;
        var rules = BackgroundMetrics.AutoFull.Started;
        Console.WriteLine($"services phase={phase} catalog={catalog} auto={auto} full={full} auto_full={rules} poll={BackgroundMetrics.Poll.Started} health={BackgroundMetrics.Health.Started} notices={BackgroundMetrics.Notices.Started} warm={BackgroundMetrics.Warm.Started} files={BackgroundMetrics.Files.Started} bulk={BackgroundMetrics.Bulk.Started}");
        if (catalog < 9 || auto == 0) throw new Exception("Не дождались обработки подключенных баз");
        var (elapsed, rows) = BackgroundMetrics.Read();
        foreach (var row in rows)
            Console.WriteLine(FormattableString.Invariant(
                $"service_time\t{phase}\t{elapsed.TotalMilliseconds:F1}\t{row.Started}\t{row.Running}\t{row.AverageMs:F2}\t{row.MaxMs:F2}\t{row.Name}"));
        if (full != 0) throw new Exception("Полный обход связей без команды пользователя");
        return (catalog, auto, rules);
    }

    private static async Task CheckViews(MainWindow window, ConstructorControllerView module, DatabaseManager db,
        string label, Action<string> phase, int viewIdle)
    {
        async Task Idle(string mode)
        {
            if (viewIdle == 0) return;
            await Task.Delay(TimeSpan.FromSeconds(viewIdle));
            phase(label + "_" + mode + "_idle");
        }
        var repo = db.Constructor;
        var col = repo.GetAllCollections().Single(c => c.Name == Orders).Id!.Value;
        var navbar = module.FindControl<NavbarConstructor>("NavbarConstructor")!;
        var selector = navbar.FindControl<ComboBox>("ViewSelector")!;
        var modes = ViewCatalog.Visible(ViewCatalog.ScopeConstructor).Select(v => v.Key).ToList();
        var list = module.FindControl<ConstructorListView>("ListViewCtrl")!;
        var table = module.FindControl<TableView>("TableViewCtrl")!;
        bool Ready(string mode) => list.IsEffectivelyVisible && ReferenceEquals(Field(list, "_repository"), repo)
            && module.CurrentCollectionId == col && list.Mode == mode && navbar.CurrentViewMode == mode &&
            list.Probe is { Visible: > 0, Loading: 0 };
        typeof(MainWindow).GetField("_currentConstructorDbId", Private)!.SetValue(window, db.DbId);
        phase(label + "_views_start");
        module.OpenFrom(repo, col, Orders);
        typeof(MainWindow).GetMethod("ApplyConstructorContentVisibility", Private)!.Invoke(window, [true]);
        if (!list.IsVisible || navbar.CurrentViewMode != "list") throw new Exception("Ожидался вид из настроек");
        await Until(() => Ready("list"), "Открытие списка");
        phase(label + "_list_open");
        foreach (var mode in new[] { "cards", "list" })
        {
            selector.SelectedIndex = modes.IndexOf(mode);
            await Until(() => Ready(mode), "Переключение " + mode);
            phase(label + "_" + mode);
            await Idle(mode);
        }
        selector.SelectedIndex = modes.IndexOf("table");
        var surface = table.DrawnPanel.Surface;
        await Until(() => table.IsEffectivelyVisible && surface.Rows is { Count: > 1 } rows &&
            ReferenceEquals(Field(rows, "_repo"), repo) && Equals(Field(rows, "_collectionId"), col)
            && !rows[0].IsLoading && surface.VisibleCellsLoaded(), "Возврат к таблице");
        phase(label + "_table_back");
        await Idle("table");
    }

    private static async Task CheckDiagnostics(MainWindow window, Action<string> phase)
    {
        var settings = (SmartBase.Views.Settings.SettingsView)Field(window, "_settingsView")!;
        settings.ShowCategory("logs");
        var times = settings.FindControl<TextBlock>("OpeningTimesText")!;
        await Until(() => times.IsEffectivelyVisible && times.Text is { } text &&
            new[] { "Открытие разделов", "Календарь", "Задачи", "Первые данные", "Таблица", "мс" }
                .All(k => text.Contains(k, StringComparison.Ordinal)), "Замеры в диагностике", 10);
        Console.WriteLine("diagnostics " + times.Text!.ReplaceLineEndings(" "));
        await Task.Delay(500);
        phase("diagnostics");
        await Task.Delay(500);
        var button = settings.GetVisualDescendants().OfType<Button>().Single(b =>
            b.Content is "Фоновые работы" && b.IsEffectivelyVisible);
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Window? dialog = null;
        await Until(() =>
        {
            dialog = window.OwnedWindows.FirstOrDefault(d => d.IsVisible && d.Title == "Фоновые работы");
            var labels = dialog?.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToHashSet();
            return labels is not null && labels.Contains("Опрос изменений одной базы") &&
                labels.Contains("Полный обход связей") && labels.Contains("Среднее, мс");
        }, "Счетчики фоновой работы", 5);
        if (dialog is null || !window.IsEnabled || !dialog.GetVisualDescendants().OfType<Button>().Any(b =>
                b.IsEffectivelyVisible && b.Content is "Скопировать"))
            throw new InvalidOperationException("Окно диагностики блокирует работу или не дает скопировать показатели");
        await Task.Delay(500);
        phase("background");
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        if (window.OwnedWindows.Count(w => w.IsVisible && w.Title == "Фоновые работы") != 1)
            throw new InvalidOperationException("Повторный запрос создал второе окно");
        await Task.Delay(1100);
        var refresh = dialog.GetVisualDescendants().OfType<Button>().Single(b =>
            b.Content is "Обновить" && b.IsEffectivelyVisible);
        refresh.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await Until(() => dialog.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible &&
                t.Text?.Contains("% одного ядра", StringComparison.Ordinal) == true &&
                t.Text.Contains("логическим ядрам", StringComparison.Ordinal) &&
                t.Text.Contains("МиБ", StringComparison.Ordinal)), "Замер процесса по запросу", 5);
        await Task.Delay(600);
        phase("process");
        await Task.Delay(600);
        dialog.Close();
    }

    private static async Task CheckNotification(MainWindow window, Action<string> phase)
    {
        const string message = "Не удалось прочитать базу «wide10m». Данные раздела могут быть неполными.";
        NoticeBanner? Banner() => window.GetVisualDescendants().OfType<NoticeBanner>()
            .FirstOrDefault(n => n.Message == message && n.IsVisible);
        var saved = Scaling.Current;
        var issues = new List<string>();
        try
        {
            foreach (var scale in new[] { 1.0, 0.9, 1.3, 0.7 })
            {
                var suffix = scale == 1.0 ? "" : "_" + (int)Math.Round(scale * 100);
                Scaling.SetScale(scale);
                await Task.Delay(500);
                phase("before_notice" + suffix);
                await Task.Delay(500);
                AppNotifications.Error(message);
                await Until(() => Banner()?.Bounds.Height > 0, "Появление уведомления", 3);
                await Task.Delay(500);
                var card = Banner()!;
                var origin = card.TranslatePoint(new Point(0, 0), window);
                var top = origin?.Y;
                var right = card.TranslatePoint(new Point(card.Bounds.Width, 0), window)?.X;
                // Заголовок окна (40) вне масштаба, общая полоса раздела (56) внутри.
                var pixelWidth = right - origin?.X;
                var targetWidth = card.Bounds.Width * scale;
                if (top is null || top < 40 + 56 * scale || right is null || right > window.Bounds.Width)
                    issues.Add($"Уведомление выходит за пределы рабочей области, Y={top}, X={right}");
                if (pixelWidth is null || Math.Abs(pixelWidth.Value - targetWidth) > 2)
                    issues.Add($"Уведомление не учитывает масштаб {scale}, ширина {pixelWidth} вместо {targetWidth}");
                if (card.FindAncestorOfType<Avalonia.Controls.Notifications.NotificationCard>()?.ClipToBounds != true ||
                    card.FindAncestorOfType<Avalonia.Controls.Notifications.WindowNotificationManager>()
                        is not { ClipToBounds: true, Parent: Control { ClipToBounds: true } })
                    throw new Exception("Карточка может рисовать за пределами слоя сообщений");
                Console.WriteLine($"notification y={top:F1} right={right:F1} width={pixelWidth:F1} expected={targetWidth:F1} scale={scale}");
                phase("notice" + suffix);
                await Until(() => Banner() is null, "Исчезновение уведомления", 10);
                await Task.Delay(500);
                phase("after_notice" + suffix);
                await Task.Delay(500);
            }
            if (issues.Count > 0) throw new Exception(string.Join(Environment.NewLine, issues));
        }
        finally { Scaling.SetScale(saved); }
    }

    private static async Task Exercise(MainWindow window, Workspace ws, Action<string> phase, bool inspect, bool large)
    {
        var editor = ws.Mounted.Single(m => m.Name == "База 1");
        var source = large ? ws.Default : editor;
        var target = ws.Mounted.Single(m => m.Name == "База 2");
        var second = ws.Mounted.Single(m => large
            ? m.Name is "База 7" or "sb_desktop_a" : m.Name is "База 8" or "sb_desktop_b");
        var sidebar = window.FindControl<SidebarTree>("ConstructorSidebar")!;
        var type = typeof(SidebarTree);
        object? Call(string method, params object?[] args) => type.GetMethod(method, Private)!.Invoke(sidebar, args);
        bool Working()
        {
            int Count(string field)
            {
                var set = type.GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
                return (int)set.GetType().GetProperty("Count")!.GetValue(set)!;
            }
            if (BackgroundJobs.All.FirstOrDefault(j => j.Failed) is { } error)
                throw new InvalidOperationException($"Сбой фоновой работы {error.Title}, {error.Detail}");
            return Count("ActiveNodeWork") + Count("BackgroundNodeWork") > 0 ||
                SmartBase.Core.BackgroundJobs.All.Any(j => j.Id.StartsWith("heavy:", StringComparison.Ordinal)
                    && j.GetType().GetProperty("Finished")?.GetValue(j) is not true);
        }
        static int Id(DatabaseManager manager) =>
            manager.Constructor.GetAllCollections().Single(c => c.Name == Orders).Id!.Value;
        var edit = editor.Constructor;
        var field = edit.GetFields(Id(editor)).Single(f => f.Name == Link).Id!.Value;
        RelationTarget ReadTarget()
        {
            var edge = edit.GetLinkEdges(field, 1).Single();
            return new(edge.TargetDbId, edge.ToRecordId);
        }
        var old = ReadTarget();
        if (old.DbId != ws.Default.Constructor.RelationBaseId) throw new Exception("Другая целевая база");
        var replacement = new RelationTarget(old.DbId, old.RecordId == 1 ? 2 : 1);
        try
        {
            edit.SetLinkEdges(field, 1, [replacement]);
            if (ReadTarget() != replacement) throw new Exception("Связь не изменилась");
        }
        finally { edit.SetLinkEdges(field, 1, [old]); }
        if (ReadTarget() != old) throw new Exception("Связь не восстановлена");
        phase("edit");
        static HashSet<int> Before(DatabaseManager m) =>
            m.Constructor.GetAllCollections().Select(c => c.Id!.Value).ToHashSet();
        var before = Before(source);
        var before2 = Before(second);
        var atTarget = Before(target);
        var expected = await CountCopyRows(source, Id(source));
        Call("DuplicateSelectionOrNode", WideLoadChecks.Node(sidebar, source.DbId, Id(source)));
        Call("DuplicateSelectionOrNode", WideLoadChecks.Node(sidebar, second.DbId, Id(second)));
        if (inspect)
        {
            var same = WideLoadChecks.Node(sidebar, source.DbId, Id(source));
            await CheckQueue(window, phase, () => Call("DuplicateSelectionOrNode", same));
        }
        else await Task.Delay(600);
        Console.WriteLine($"jobs during={SmartBase.Core.BackgroundJobs.All.Count}");
        phase("queue");
        await Until(() => !Working(), "Два дубля", large ? 1800 : 180);
        if (inspect && BackgroundJobs.All.Count(j => j.Title == "Дублирование" &&
            j.GetType().GetProperty("Finished")?.GetValue(j) is true) < 2)
            throw new Exception("Нет результатов дублирования в меню");
        var first = Before(source).Except(before).Single();
        var next = Before(second).Except(before2).Single();
        phase("duplicates");
        if (await CountCopyRows(source, first) != expected || await CountCopyRows(second, next) != expected)
            throw new Exception("Не совпало число строк копии");
        if (inspect || large)
        {
            await VerifyCopyAsync(source, Id(source), source, first);
            await VerifyCopyAsync(second, Id(second), second, next);
            phase("verify_duplicates");
        }
        // Переносим только созданную здесь копию. Начальные коллекции не перемещаем и не удаляем.
        var moveType = type.GetNestedType("CrossMove", BindingFlags.NonPublic)!;
        async Task<int> Move(DatabaseManager origin, DatabaseManager from, int copyId, DatabaseManager to,
            HashSet<int> existing, string step)
        {
            var moves = Array.CreateInstance(moveType, 1);
            moves.SetValue(Activator.CreateInstance(moveType, from.DbId, from.Constructor, false, copyId), 0);
            await (Task)Call("MoveNodesCrossDb", to.Constructor, to.DbId, null, moves, "Перемещение")!;
            await Until(() => !Working(), "Перенос и очистка источника", large ? 1800 : 180);
            phase(step);
            var result = Before(to).Except(existing).Single();
            if (await CountCopyRows(to, result) != expected || await CountCopyRows(from, copyId) != 0)
                throw new Exception("Неполный перенос");
            if (inspect || large)
            {
                await VerifyCopyAsync(origin, Id(origin), to, result);
                phase("verify_" + step);
            }
            return result;
        }
        var moved = await Move(source, source, first, target, atTarget, "move");
        var remaining = new[] { (target, moved), (second, next) };
        var third = ws.Mounted.Single(m => m.Name == "База 3");
        var before3 = Before(third);
        if ((inspect || large) && second.Provider == "postgres")
        {
            var onDisk = await Move(second, second, next, third, before3, "pg_to_sqlite");
            var onServer = await Move(source, target, moved, second, before2, "sqlite_to_pg");
            remaining = [(third, onDisk), (second, onServer)];
        }
        if (inspect && expected > 100)
            await CheckQueuedSelections(window, remaining[0].Item1, remaining[0].Item2, phase);
        foreach (var (db, id) in remaining)
        {
            sidebar.Refresh();
            SidebarNode? node = null;
            await Until(() =>
            {
                try { node = WideLoadChecks.Node(sidebar, db.DbId, id); return true; }
                catch (InvalidOperationException) { return false; }
            }, "Обновление дерева", 30, 150);
            sidebar.SelectCollection(db.DbId, id);
            var delete = (Task)Call("DeleteSelectionOrNode", node)!;
            await Until(() => delete.IsCompleted || window.OwnedWindows.OfType<SmartBase.Controls.Dialogs.ConfirmDialog>()
                .Any(w => w.IsVisible), "Подтверждение удаления копии", 30);
            if (!delete.IsCompleted)
            {
                var dialog = window.OwnedWindows.OfType<SmartBase.Controls.Dialogs.ConfirmDialog>().Single(w => w.IsVisible);
                if (dialog.FindControl<TextBlock>("MessageLabel")?.Text?.StartsWith("Вы удаляете 1 коллекцию.", StringComparison.Ordinal) != true)
                    throw new Exception("Неожиданное подтверждение");
                dialog.FindControl<Button>("ConfirmBtn")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            }
            await delete.WaitAsync(TimeSpan.FromSeconds(60));
            await Until(() => !Working(), "Удаление копии", large ? 1800 : 180);
            if (await CountCopyRows(db, id) != 0) throw new Exception("Копия осталась в базе");
        }
        if (!before.SetEquals(Before(source)) || !before2.SetEquals(Before(second)) ||
            !atTarget.SetEquals(Before(target)) || !before3.SetEquals(Before(third)))
            throw new Exception("Изменился состав исходных коллекций");
        phase("delete");
        await Task.Delay(5000);
        phase("rest");
    }

    // Сверка может занимать секунды. Окно и его контекст не участвуют в чтении
    // полного набора, а значения в кеше редактора не могут скрыть ошибку записи.
    private sealed class CopyReader : IDisposable
    {
        internal string Name { get; }
        internal AppDbContext Context { get; }
        internal SmartBase.Database.Repositories.ConstructorRepository Constructor { get; }

        internal CopyReader(string path, string name)
        {
            Name = name;
            Context = new AppDbContext(path);
            Context.Database.SetCommandTimeout(1800);
            Constructor = new(Context);
        }

        public void Dispose() => Context.Dispose();
    }

    private static Task<int> CountCopyRows(DatabaseManager db, int collection)
    {
        var path = db.Path;
        return Task.Run(() =>
        {
            using var reader = new CopyReader(path, "");
            return reader.Context.DbRecords.Count(r => r.CollectionId == collection);
        });
    }

    private static Task VerifyCopyAsync(DatabaseManager source, int from, DatabaseManager target, int copy)
    {
        var original = (source.Path, source.Name);
        var result = (target.Path, target.Name);
        return Task.Run(() =>
        {
            using var origin = new CopyReader(original.Path, original.Name);
            using var destination = new CopyReader(result.Path, result.Name);
            VerifyCopy(origin, from, destination, copy);
        });
    }

    private static void VerifyCopy(CopyReader origin, int from, CopyReader destination, int copy)
    {
        static (long Links, long Values, long Calendar) Stats(CopyReader db, int col)
        {
            var link = db.Constructor.GetFields(col).Single(f => f.Name == Link).Id!.Value;
            var records = db.Context.DbRecords.Where(r => r.CollectionId == col).Select(r => r.Id);
            return (db.Context.DbRecordLinks.LongCount(e => e.FieldId == link),
                db.Context.DbFieldValues.LongCount(v => records.Contains(v.RecordId)),
                db.Context.CalendarIndex.LongCount(c => c.CollectionId == col));
        }
        var expected = Stats(origin, from);
        var actual = Stats(destination, copy);
        if (actual != expected || expected.Links == 0 || expected.Calendar == 0 || expected.Values == 0)
            throw new Exception($"Связи, значения или даты не совпали. Источник {expected}, копия {actual}");
        var fields = origin.Constructor.GetFields(from);
        var date = fields.Single(f => f.Name == "Дата").Id!.Value;
        var value = origin.Context.DbFieldValues.Where(v => v.FieldId == date).Select(v => v.Value).First();
        var calendar = origin.Context.CalendarIndex.AsNoTracking().First(c => c.CollectionId == from && c.FieldId == date);
        var linkConfig = RelationConfig.FromConfig(fields.Single(f => f.Name == Link).ConfigJson)!;
        var clients = linkConfig.TargetDbId == 0 ? origin.Constructor.RelationBaseId : linkConfig.TargetDbId;
        void Match(CopyReader db, int col)
        {
            var columns = db.Constructor.GetFields(col);
            var link = columns.Single(f => f.Name == Link);
            var cfg = RelationConfig.FromConfig(link.ConfigJson);
            if (cfg is null || cfg.TargetCollectionId != linkConfig.TargetCollectionId ||
                (cfg.TargetDbId == 0 ? db.Constructor.RelationBaseId : cfg.TargetDbId) != clients)
                throw new Exception("Копия смотрит на другую коллекцию клиентов");
            // Одного количества недостаточно, если удвоена одна строка и потеряна другая.
            var positions = db.Context.DbRecords.AsNoTracking().Where(r => r.CollectionId == col);
            if (positions.LongCount() != expected.Links ||
                positions.Select(r => r.Position).Distinct().LongCount() != expected.Links ||
                positions.Min(r => r.Position) != 10 || positions.Max(r => r.Position) != expected.Links * 10)
                throw new Exception($"Неверная последовательность заказов в базе {db.Name}");
            var dateId = columns.Single(f => f.Name == "Дата").Id!.Value;
            // Генератор использует номер заказа для заголовка, позиции, номера клиента
            // и наличия даты. Проверка всех строк в базе, без выгрузки таблицы в окно.
            var mismatch = db.Context.Database.SqlQuery<int>($"""
                SELECT r.Id AS "Value" FROM db_records r
                LEFT JOIN db_record_links l ON l.FieldId = {link.Id!.Value} AND l.FromRecordId = r.Id
                LEFT JOIN db_field_values v ON v.FieldId = {dateId} AND v.RecordId = r.Id
                LEFT JOIN calendar_index c ON c.FieldId = {dateId} AND c.RecordId = r.Id
                WHERE r.CollectionId = {col} AND (
                    r.Position % 10 <> 0 OR r.Title <> ('Заказ ' || (r.Position / 10))
                    OR l.FromRecordId IS NULL OR l.TargetDbId <> {cfg.TargetDbId}
                    OR l.ToRecordId <> 1 + ((r.Position / 10) % 100)
                    OR (r.Position % 200 <> 0 AND (v.RecordId IS NOT NULL OR c.RecordId IS NOT NULL))
                    OR (r.Position % 200 = 0 AND (v.RecordId IS NULL OR v.Value <> {value}
                        OR c.RecordId IS NULL OR c.CollectionId <> {col} OR c.StartIso <> {calendar.StartIso}
                        OR c.EndIso <> {calendar.EndIso} OR c.AllDay <> {(calendar.AllDay ? 1 : 0)})))
                LIMIT 1
                """).ToList();
            if (mismatch.Count > 0)
                throw new Exception($"В базе {db.Name}, коллекция {col}, неверные данные заказа {mismatch[0]}");
        }
        Match(origin, from);
        Match(destination, copy);
        Console.WriteLine($"verified {destination.Name} links={actual.Links} values={actual.Values} calendar={actual.Calendar}");
    }

    private static async Task CheckQueue(MainWindow window, Action<string> phase, Action enqueue)
    {
        static List<BackgroundJob> Pending() => BackgroundJobs.All.Where(j =>
            j.Id.StartsWith("heavy:", StringComparison.Ordinal) && j.Title == "Дублирование" && !j.Finished).ToList();
        var jobs = Pending();
        if (jobs.Count(j => j.Waiting && j.Stop is not null) != 1 || jobs.Count(j => !j.Waiting && j.Stop is null) != 1)
            throw new Exception("Меню должно показывать одну активную и одну ожидающую работу.");
        // Все команды поставлены за один оборот UI. Вызов запоздалого действия в панели
        // проверен отдельно в HeavyWorkQueueTests. Здесь проверяем реальную команду дерева.
        var keep = jobs.Select(j => j.Id).ToHashSet();
        for (int i = 2; i < 15; i++) enqueue();
        var burst = Pending();
        if (burst.Count != 15 || burst.Count(j => j.Waiting && j.Stop is not null) != 14)
            throw new Exception("Из 15 команд в очереди должны ждать 14.");
        foreach (var extra in burst.Where(j => !keep.Contains(j.Id))) extra.Stop!();
        await Until(() => Pending().All(j => keep.Contains(j.Id)), "Отмена ожидающих команд", 5);
        Console.WriteLine("queue submitted=15 active=1 waiting=14 cancelled=13");
        var button = window.FindControl<ActivityBar>("ActivityBarControl")!.FindControl<Button>("WorkBtn")!;
        await Until(() => button.IsVisible, "Значок фоновых работ", 3);
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(200);
        var popup = typeof(BackgroundJobsPanel).GetField("_popup", BindingFlags.Static | BindingFlags.NonPublic)!
            .GetValue(null) as Avalonia.Controls.Primitives.Popup;
        if (popup?.IsOpen != true) throw new Exception("Меню фоновых работ не открылось");
        phase("menu");
        await Task.Delay(500);
        BackgroundJobsPanel.Close();
    }
}
