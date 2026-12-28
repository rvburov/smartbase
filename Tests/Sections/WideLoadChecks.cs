using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.EntityFrameworkCore;
using Serilog;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Logging;
using SmartBase.Utils;
using SmartBase.Views;

namespace SmartBase.Tests.Sections;

// Нагрузка программы на одной большой базе — 10 млн записей × 1000 свойств (Tests/DbGenerator
// --profile wide): SQLite-файл (--wide ПУТЬ) или база PostgreSQL (--pg ИМЯ на localhost:--pg-port,
// роль postgres, пароль в SMARTBASE_BENCH_PG). Настоящее главное окно без экрана, шаги как у
// человека: запуск и покой (фоновая проверка связей), открытие коллекции «Широкая», прокрутка,
// календарь, задачи, дубль коллекции и удаление копии. Раз в секунду — процессор процесса (доля
// одного ядра), рабочий набор, собственная память (RssAnon, без отображенного файла базы),
// управляемая куча, чтение и запись диска (/proc/self/io). По каждому
// шагу — время до результата, среднее и пик процессора, пик памяти, прочитано с диска, сообщения
// программы человеку и предупреждения журнала. Строки шагов начинаются с «wide_phase» и несут
// время UTC начала и конца — по ним внешний замер нагрузки сервера PostgreSQL делится на шаги.
//
//   --only wideload (--wide ПУТЬ | --pg ИМЯ [--pg-port 5455]) [--phases idle,open,scroll,calendar,tasks,taskcounts,dup]
//                   [--idle С] [--scan-cap С] [--dup-cap С]
//
// Реестр и настройки — во временной папке; рабочие данные программы не читаются и не пишутся.
// Дубль удваивает коллекцию на диске: шаг dup — только при запасе места.
internal static class WideLoadChecks
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;

    private sealed record Sample(double AtSec, double CpuMs, double RssMib, double AnonMib, double HeapMib, double ReadMib, double RcharMib, double WriteMib, double SqliteMib);

    public static int Run(string? widePath, string? pgName, int pgPort, string phases, int idleSec, int scanCapSec, int dupCapSec)
    {
        AppBuilder.Configure<SmartBase.App>().UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();
        SQLitePCL.Batteries_V2.Init();
        var clock = Stopwatch.StartNew();
        var logs = new MemorySink(clock, echoInfo: false);
        Log.Logger = new LoggerConfiguration().MinimumLevel.Information().WriteTo.Sink(logs).CreateLogger();
        var dir = Directory.CreateTempSubdirectory("sb-wide-");
        var faults = 0;
        try
        {
            var main = Path.Combine(dir.FullName, "main.db");
            using var registry = DatabaseRegistry.Open(main, Path.Combine(dir.FullName, "app.db"));
            AppSettings.AttachStore(registry);
            CurrentUser.AttachStore(registry);
            registry.Set("autoUpdate", "False");
            registry.Set("notificationsEnabled", "False");
            FontScale.Init();
            ConstructorSettings.Init();
            CalendarSettings.Init();
            TaskSettings.Init();
            ShortcutSettings.Init();
            Scaling.SetScale(1);
            var primary = registry.GetAll().Single();
            string name;
            if (pgName is not null)
            {
                var password = Environment.GetEnvironmentVariable("SMARTBASE_BENCH_PG")
                    ?? throw new InvalidOperationException("Для стенда нужен отдельный тестовый сервер (SMARTBASE_BENCH_PG).");
                registry.AddPostgres(pgName, new PgConnectionInfo("localhost", pgPort, pgName, "postgres", password, "Disable"));
                name = pgName;
            }
            else
            {
                if (widePath is null || !File.Exists(widePath)) throw new FileNotFoundException("Нужен --wide ПУТЬ к стенду", widePath);
                name = Path.GetFileNameWithoutExtension(widePath);
                registry.Add(name, widePath);
            }
            using var ws = Workspace.Attach(registry, DatabaseManager.Open(primary.Id, primary.Name, main));

            var notices = new List<(double AtSec, string Text)>();
            var shown = DbErrors.Notify;
            DbErrors.Notify = message =>
            {
                lock (notices) notices.Add((clock.Elapsed.TotalSeconds, message));
                Console.WriteLine($"    [сообщение {clock.Elapsed.TotalSeconds:0} с] {message}");
                shown?.Invoke(message);
            };
            // Каждая замеряемая операция программы (Diag.Measure) с длительностью — по шагам.
            var operations = new List<(double AtSec, string Name, double Ms)>();
            Diag.Observer = (op, elapsed, _) =>
            {
                lock (operations) operations.Add((clock.Elapsed.TotalSeconds, op, elapsed.TotalMilliseconds));
            };
            var dialogs = new List<string>();
            Window.WindowOpenedEvent.AddClassHandler<Window>((w, _) =>
            {
                if (w is MainWindow) return;
                lock (dialogs) dialogs.Add(w.GetType().Name);
                Dispatcher.UIThread.Post(() =>
                {
                    if (w is SmartBase.Controls.Dialogs.ConfirmDialog)
                        w.FindControl<Button>("ConfirmBtn")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                }, DispatcherPriority.Background);
            });

            // ── Замер раз в секунду на своем потоке ──
            using var process = Process.GetCurrentProcess();
            var samples = new List<Sample>();
            var sampling = true;
            var sampler = new Thread(() =>
            {
                while (Volatile.Read(ref sampling))
                {
                    process.Refresh();
                    var (read, rchar, write) = Io();
                    var s = new Sample(clock.Elapsed.TotalSeconds, process.TotalProcessorTime.TotalMilliseconds,
                        process.WorkingSet64 / 1048576.0, AnonMib(), GC.GetTotalMemory(false) / 1048576.0, read, rchar, write,
                        SQLitePCL.raw.sqlite3_memory_used() / 1048576.0);
                    lock (samples) samples.Add(s);
                    Thread.Sleep(1000);
                }
            }) { IsBackground = true, Name = "wide-sampler" };
            sampler.Start();

            SmartBase.Logging.GridTimings.Enabled = true;
            var window = new MainWindow(ws) { Width = 1600, Height = 900 };
            _shown = window;
            var phaseStart = 0.0;
            var phaseUtc = DateTime.UtcNow;
            var phaseNotices = 0;
            var phaseLogs = 0;
            string Phase(string label, string result)
            {
                var end = clock.Elapsed.TotalSeconds;
                List<Sample> span;
                lock (samples) span = samples.Where(s => s.AtSec >= phaseStart - 0.5).ToList();
                var cpuPct = span.Count < 2 ? 0 : (span[^1].CpuMs - span[0].CpuMs) / ((span[^1].AtSec - span[0].AtSec) * 1000) * 100;
                var cpuPeak = span.Zip(span.Skip(1), (a, b) => (b.CpuMs - a.CpuMs) / ((b.AtSec - a.AtSec) * 1000) * 100)
                                  .DefaultIfEmpty(0).Max();
                var cpuSec = span.Count < 2 ? 0 : (span[^1].CpuMs - span[0].CpuMs) / 1000;
                var rssMax = span.Select(s => s.RssMib).DefaultIfEmpty(0).Max();
                var rssEnd = span.Count > 0 ? span[^1].RssMib : 0;
                var anonMax = span.Select(s => s.AnonMib).DefaultIfEmpty(0).Max();
                var anonEnd = span.Count > 0 ? span[^1].AnonMib : 0;
                // Память самой SQLite (страничные кеши всех подключений, включая простаивающие в пуле).
                var sqliteMax = span.Select(s => s.SqliteMib).DefaultIfEmpty(0).Max();
                var sqliteEnd = span.Count > 0 ? span[^1].SqliteMib : 0;
                var heapMax = span.Select(s => s.HeapMib).DefaultIfEmpty(0).Max();
                var read = span.Count < 2 ? 0 : span[^1].ReadMib - span[0].ReadMib;
                var rchar = span.Count < 2 ? 0 : span[^1].RcharMib - span[0].RcharMib;
                var write = span.Count < 2 ? 0 : span[^1].WriteMib - span[0].WriteMib;
                List<string> said;
                lock (notices) said = notices.Skip(phaseNotices).Select(n => n.Text).Distinct().ToList();
                lock (notices) phaseNotices = notices.Count;
                List<string> warned;
                lock (logs.Entries)
                {
                    warned = logs.Entries.Skip(phaseLogs).Where(e => e.Level >= Serilog.Events.LogEventLevel.Warning)
                        .Select(e => e.Text.Length > 220 ? e.Text[..220] : e.Text).Distinct().ToList();
                    phaseLogs = logs.Entries.Count;
                }
                var line = string.Create(CultureInfo.InvariantCulture,
                    $"wide_phase phase={label} start_utc={phaseUtc:HH:mm:ss} end_utc={DateTime.UtcNow:HH:mm:ss} sec={end - phaseStart:F1} cpu_core_pct_avg={cpuPct:F1} cpu_core_pct_peak={cpuPeak:F0} cpu_sec={cpuSec:F1} rss_mib_max={rssMax:F0} rss_mib_end={rssEnd:F0} private_mib_max={anonMax:F0} private_mib_end={anonEnd:F0} heap_mib_max={heapMax:F0} sqlite_mib_max={sqliteMax:F0} sqlite_mib_end={sqliteEnd:F0} disk_read_mib={read:F0} read_calls_mib={rchar:F0} disk_write_mib={write:F0} | {result}");
                Console.WriteLine(line);
                List<(double AtSec, string Name, double Ms)> ops;
                lock (operations) ops = operations.Where(o => o.AtSec >= phaseStart - 0.5).ToList();
                foreach (var g in ops.GroupBy(o => o.Name).OrderByDescending(g => g.Max(o => o.Ms)).Take(12))
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"    операция: {g.Key} — {g.Count()} раз, худшая {g.Max(o => o.Ms):N0} мс, всего {g.Sum(o => o.Ms):N0} мс"));
                // Части страницы таблицы (подключение, записи, значения, оформление, связи) — счетчики сетки.
                foreach (var t in SmartBase.Logging.GridTimings.Report().Where(t => t.Name.StartsWith("страница", StringComparison.Ordinal)))
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"    сетка: {t.Name} — {t.Count} раз, среднее {t.TotalMs / Math.Max(1, t.Count):N0} мс, худшее {t.MaxMs:N0} мс"));
                SmartBase.Logging.GridTimings.Clear();
                foreach (var s in said) Console.WriteLine($"    сообщение: {s}");
                foreach (var w in warned) Console.WriteLine($"    журнал: {w}");
                phaseStart = clock.Elapsed.TotalSeconds;
                phaseUtc = DateTime.UtcNow;
                return line;
            }
            void Begin()
            {
                phaseStart = clock.Elapsed.TotalSeconds;
                phaseUtc = DateTime.UtcNow;
                lock (notices) phaseNotices = notices.Count;
                lock (logs.Entries) phaseLogs = logs.Entries.Count;
            }

            var wanted = phases.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();
            try
            {
                Begin();
                window.Show();
                var expected = registry.GetAll().Count;
                Pump(() => ws.Mounted.Count == expected, TimeSpan.FromMinutes(10));
                if (ws.Mounted.Count != expected) throw new TimeoutException($"Подключено {ws.Mounted.Count} из {expected} баз");
                var db = ws.Mounted.Single(m => m.Name == name);
                var repo = db.Constructor;
                var wide = repo.GetAllCollections().First(c => c.Name == "Широкая");
                var wideId = wide.Id!.Value;
                // Генератор ролей задач не размечает: без исполнителя раздел «Задачи» коллекцию не
                // показывает. Включаем исполнителем «Пользователь», как переключателем в свойстве
                // (один раз — флаг остается в стенде).
                var exec = repo.GetFields(wideId).FirstOrDefault(f => f.Name == "Пользователь" && f.FieldType == "user");
                var tasksOn = exec is not null && repo.TaskExecFieldId(wideId) is null
                              && wanted.Contains("tasks") && repo.SetUserFieldTaskExec(exec.Id!.Value, true);
                Phase("mount", $"mounted={ws.Mounted.Count} wide_id={wideId} исполнитель={repo.TaskExecFieldId(wideId)?.ToString() ?? "нет"}{(tasksOn ? " (включен сейчас)" : "")}");

                // ── Покой: фоновая проверка связей и прочие стартовые работы ──
                if (wanted.Contains("idle"))
                {
                    Begin();
                    var scanSeen = false;
                    var scanDone = double.NaN;
                    var until = clock.Elapsed.TotalSeconds + idleSec;
                    var scanUntil = clock.Elapsed.TotalSeconds + scanCapSec;
                    while (clock.Elapsed.TotalSeconds < Math.Max(until, double.IsNaN(scanDone) ? scanUntil : until))
                    {
                        Pump(() => false, TimeSpan.FromMilliseconds(500));
                        var running = (bool)(GetField(window, "_integrityRunning") ?? false);
                        var pending = (bool)(GetField(window, "_integrityPending") ?? false);
                        if (running) scanSeen = true;
                        if (scanSeen && !running && !pending && double.IsNaN(scanDone)) scanDone = clock.Elapsed.TotalSeconds - phaseStart;
                        if (!double.IsNaN(scanDone) && clock.Elapsed.TotalSeconds >= until) break;
                    }
                    var scan = double.IsNaN(scanDone) ? (scanSeen ? $"НЕ завершилась за {scanCapSec} с" : "не запускалась")
                                                      : $"{scanDone:F0} с";
                    Phase("idle", $"проверка связей при запуске: {scan}");
                }

                // ── Полная проверка связей (как «Проверить связи» в настройках, без бережного темпа) ──
                if (wanted.Contains("scan"))
                {
                    Begin();
                    var edges = 0L;
                    var progress = new Progress<RelationIntegrityProgress>(p => Interlocked.Exchange(ref edges, p.ScannedEdges));
                    using var cap = new CancellationTokenSource(TimeSpan.FromSeconds(scanCapSec));
                    var job = repo.ScanRelationIntegrityAsync(null, progress, cap.Token);
                    var started = clock.Elapsed.TotalSeconds;
                    var nextReport = started + 60;
                    while (!job.IsCompleted)
                    {
                        Pump(() => job.IsCompleted, TimeSpan.FromSeconds(5));
                        if (clock.Elapsed.TotalSeconds >= nextReport)
                        {
                            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                                $"    проверка связей: {Interlocked.Read(ref edges):N0} связей за {clock.Elapsed.TotalSeconds - started:F0} с"));
                            nextReport += 60;
                        }
                    }
                    var spent = clock.Elapsed.TotalSeconds - started;
                    var outcome = job.IsCompletedSuccessfully
                        ? $"{job.Result.Status}, связей {job.Result.ScannedEdges:N0}, проблем {job.Result.ConfirmedIssues:N0}, за {spent:F0} с"
                        : $"НЕ завершилась за {scanCapSec} с, связей {Interlocked.Read(ref edges):N0}";
                    Phase("scan", $"проверка связей: {outcome}");
                }

                var module = window.FindControl<Views.ConstructorDb.ConstructorControllerView>("ConstructorModule")!;
                var showModule = typeof(MainWindow).GetMethod("ShowModule", Private)!;
                var current = typeof(MainWindow).GetField("_currentConstructorDbId", Private)!;
                var visibility = typeof(MainWindow).GetMethod("ApplyConstructorContentVisibility", Private)!;
                var table = module.FindControl<Views.ConstructorDb.TableView>("TableViewCtrl")!;
                var grid = table.FindControl<Views.ConstructorDb.DrawnGrid.GridPanel>("RecordsGrid")!;
                var surface = grid.Surface;
                bool Ready() => surface.Rows is { Count: > 1 } rows && !rows[0].IsLoading && !rows[0].IsAddRow;
                bool Grid() => surface.Rows is { Count: > 1 };

                // ── Открытие коллекции ──
                if (wanted.Contains("open") || wanted.Contains("scroll"))
                {
                    showModule.Invoke(window, ["constructor"]);
                    Pump(() => false, TimeSpan.FromSeconds(2));
                    Begin();
                    var sw = Stopwatch.StartNew();
                    current.SetValue(window, db.DbId);
                    module.OpenFrom(repo, wideId, wide.Name);
                    visibility.Invoke(window, [true]);
                    var gridOk = Pump(Grid, TimeSpan.FromMinutes(3));
                    var gridMs = sw.Elapsed.TotalMilliseconds;
                    var dataOk = Pump(() => Ready() && surface.VisibleCellsLoaded(), TimeSpan.FromMinutes(3));
                    var dataMs = sw.Elapsed.TotalMilliseconds;
                    if (!dataOk) faults++;
                    Pump(() => false, TimeSpan.FromSeconds(5));
                    Phase("open", $"сетка {(gridOk ? $"{gridMs:N0} мс" : "НЕ появилась")}; данные {(dataOk ? $"{dataMs:N0} мс" : "НЕ пришли")}");
                }

                // ── Прокрутка: экраны вниз, полоса прокрутки по долям, в конец и в начало ──
                if (wanted.Contains("scroll"))
                {
                    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                    Begin();
                    var maxOffset = typeof(Views.ConstructorDb.DrawnGrid.GridPanel).GetProperty("MaxOffsetY", Private)!;
                    var steps = new List<(string Name, Action Act)>();
                    for (var i = 0; i < 5; i++) steps.Add(($"экран вниз {i + 1}", table.ScrollRowsPageForward));
                    foreach (var share in new[] { 0.1, 0.25, 0.5, 0.75, 0.9 })
                        steps.Add(($"полоса {share:P0}", () => surface.OffsetY = (double)maxOffset.GetValue(grid)! * share));
                    steps.Add(("в конец", table.ScrollRowsToEnd));
                    steps.Add(("в начало", table.ScrollRowsToStart));
                    var times = new List<double>();
                    var failed = 0;
                    foreach (var (label, act) in steps)
                    {
                        var sw = Stopwatch.StartNew();
                        act();
                        var ok = Pump(() => surface.VisibleCellsLoaded(), TimeSpan.FromSeconds(60));
                        times.Add(sw.Elapsed.TotalMilliseconds);
                        if (!ok) failed++;
                        Console.WriteLine($"    {label,-14} {sw.Elapsed.TotalMilliseconds,8:N0} мс{(ok ? "" : " — данные НЕ пришли")} {table.VisibleRowRange().Label}");
                    }
                    faults += failed;
                    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                    Pump(() => false, TimeSpan.FromSeconds(2));
                    Phase("scroll", string.Create(CultureInfo.InvariantCulture,
                        $"шагов {steps.Count}, без данных {failed}; среднее {times.Average():N0} мс, худший {times.Max():N0} мс; куча после сборки {GC.GetTotalMemory(true) / 1048576.0:N0} МиБ"));
                }

                // ── Календарь и задачи: раздел показывает данные этой базы или сообщает о сбое ──
                foreach (var section in new[] { "calendar", "tasks" }.Where(wanted.Contains))
                {
                    Begin();
                    var sw = Stopwatch.StartNew();
                    showModule.Invoke(window, [section]);
                    var quiet = Settle(window, 3, 300);
                    var ms = sw.Elapsed.TotalMilliseconds;
                    var view = section == "calendar" ? (Control?)window.FindControl<Control>("CalendarModule") : window.FindControl<Control>("TasksModule");
                    view ??= window.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => c.GetType().Name ==
                        (section == "calendar" ? "CalendarControllerView" : "TasksControllerView"));
                    var mentions = view?.GetVisualDescendants().OfType<TextBlock>().Count(t => t.Text?.Contains("Широкая") == true) ?? -1;
                    var loading = view?.GetVisualDescendants().OfType<TextBlock>().Count(t => t.IsEffectivelyVisible && t.Text == "Загрузка…") ?? -1;
                    var data = section == "calendar"
                        ? $"событий в сетке: {(view is null ? -1 : GetField(view, "_gridRecords") is System.Collections.ICollection c ? c.Count : -1)}"
                        : $"задач прочитано: {(view is null ? -1 : GetField(view, "_loaded") is System.Collections.ICollection t ? t.Count : -1)}";
                    var still = quiet ? "" : $"; еще идет: {Diag.ActiveOperations}";
                    Phase(section, $"затихло {(quiet ? $"за {ms:N0} мс" : "НЕ за 300 с")}; {data}; «Широкая» в разделе: {mentions}; «Загрузка…» видно: {loading}{still}");

                    // Счетчик каждой пилюли отдельно — тем же запросом, что фон раздела (крышка 1000).
                    if (section == "tasks" && view is not null && wanted.Contains("taskcounts"))
                    {
                        var stats = (System.Collections.IDictionary)Call(view, "StatsOfDb", db.DbId)!;
                        var typed = stats.Keys.Cast<int>().ToDictionary(k => k, k => (SmartBase.Database.Repositories.ConstructorRepository.TaskCollectionStats)stats[k]!);
                        var me = (IReadOnlyCollection<string>)Call(view, "MeVariants", db.DbId, CurrentUser.DisplayName)!;
                        var filters = (System.Collections.IEnumerable)view.GetType()
                            .GetProperty("Filters", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!;
                        var viewFor = view.GetType().GetMethod("ViewFor", BindingFlags.Static | BindingFlags.NonPublic)!;
                        var now = DateTime.Now;
                        foreach (var f in filters)
                        {
                            var tv = (SmartBase.Database.Repositories.ConstructorRepository.TaskView)viewFor.Invoke(null, [f, me, now])!;
                            Begin();
                            var cw = Stopwatch.StartNew();
                            var counted = repo.CountTaskViewsAsync(typed, [tv], 1000);
                            bool done;
                            try { done = counted.Wait(TimeSpan.FromSeconds(120)); }
                            catch (AggregateException e)
                            {
                                faults++;
                                Phase("taskcount", $"{tv.Key}: ОШИБКА за {cw.Elapsed.TotalMilliseconds:N0} мс — {e.GetBaseException().GetType().Name}: {e.GetBaseException().Message}");
                                continue;
                            }
                            Phase("taskcount", $"{tv.Key}: {(done ? $"{counted.Result.GetValueOrDefault(tv.Key):N0} за {cw.Elapsed.TotalMilliseconds:N0} мс" : "НЕ за 120 с")}");
                            if (!done) break;
                        }
                    }
                }

                // ── Дубль коллекции через боковую панель и удаление копии ──
                if (wanted.Contains("dup"))
                {
                    showModule.Invoke(window, ["constructor"]);
                    Pump(() => false, TimeSpan.FromSeconds(2));
                    var sidebar = window.GetVisualDescendants().OfType<SmartBase.Controls.Components.SidebarTree>().First();
                    var activeSet = typeof(SmartBase.Controls.Components.SidebarTree)
                        .GetField("ActiveNodeWork", PrivateStatic)!.GetValue(null)!;
                    var backgroundSet = typeof(SmartBase.Controls.Components.SidebarTree)
                        .GetField("BackgroundNodeWork", PrivateStatic)?.GetValue(null);
                    int Active() => CountOf(activeSet);
                    int Background() => backgroundSet is null ? 0 : CountOf(backgroundSet);
                    var srcCount = repo.CountRecords(wideId);
                    var srcValues = Values(repo, wideId);
                    Console.WriteLine($"    источник: записей {srcCount:N0}, значений {srcValues:N0}");
                    Begin();
                    var sw = Stopwatch.StartNew();
                    Call(sidebar, "DuplicateSelectionOrNode", Node(sidebar, db.DbId, wideId));
                    Pump(() => Active() > 0, TimeSpan.FromSeconds(30));
                    Pump(() => Active() == 0, TimeSpan.FromSeconds(dupCapSec));
                    var finished = Active() == 0;
                    var ms = sw.Elapsed.TotalMilliseconds;
                    // Что видно в меню фоновых работ над профилем в этот момент (ход дубля и сбой).
                    var jobs = SmartBase.Core.BackgroundJobs.All;
                    Console.WriteLine("    меню фоновых работ: " + (jobs.Count == 0 ? "пусто" : string.Join("; ",
                        jobs.Select(j => $"{j.Title} — {j.Done}/{j.Total}, {j.Detail}{(j.Failed ? " (сбой)" : "")}"))));
                    Pump(() => false, TimeSpan.FromSeconds(3));
                    var copy = repo.GetAllCollections().FirstOrDefault(c => c.Name == "Широкая (копия)");
                    var copyCount = copy is null ? 0 : repo.CountRecords(copy.Id!.Value);
                    var copyValues = copy is null ? 0 : Values(repo, copy.Id!.Value);
                    var ok = finished && copy is not null && copyCount == srcCount && copyValues == srcValues;
                    if (!ok) faults++;
                    Phase("dup", $"{(ok ? "готово" : finished ? "НЕ ВЫШЛО" : $"НЕ кончилось за {dupCapSec} с")} за {ms:N0} мс; копия: записей {copyCount:N0}, значений {copyValues:N0}");

                    // Остатки неудачного дубля и сама копия — удалением через панель; ждем конца фона.
                    var leftovers = repo.GetAllCollections().Where(c => c.Name.StartsWith("Широкая (копия)", StringComparison.Ordinal)).ToList();
                    foreach (var left in leftovers)
                    {
                        Call(sidebar, "Refresh");
                        Pump(() => false, TimeSpan.FromSeconds(2));
                        Begin();
                        var dw = Stopwatch.StartNew();
                        Call(sidebar, "DeleteSelectionOrNode", Node(sidebar, db.DbId, left.Id!.Value));
                        Pump(() => repo.GetAllCollections().All(c => c.Id != left.Id), TimeSpan.FromSeconds(120));
                        var hiddenMs = dw.Elapsed.TotalMilliseconds;
                        Pump(() => Active() == 0 && Background() == 0, TimeSpan.FromSeconds(dupCapSec));
                        var rest = repo.CountRecords(left.Id!.Value);
                        if (rest > 0) faults++;
                        Phase("delete", $"пропала из списка за {hiddenMs:N0} мс; удалено целиком за {dw.Elapsed.TotalMilliseconds:N0} мс; осталось записей {rest:N0}");
                    }
                }
            }
            finally
            {
                Volatile.Write(ref sampling, false);
                window.Close();
                Pump(() => false, TimeSpan.FromSeconds(1));
            }
            List<string> opened;
            lock (dialogs) opened = dialogs.Distinct().ToList();
            Console.WriteLine($"wide_done faults={faults} dialogs={string.Join(",", opened)}");
            return faults == 0 ? 0 : 1;
        }
        finally
        {
            try { dir.Delete(recursive: true); } catch (IOException) { }
        }
    }

    // Значений свойств у записей коллекции — сверка копии с источником.
    private static long Values(SmartBase.Database.Repositories.ConstructorRepository repo, int collectionId)
    {
        using var ctx = new AppDbContext(repo.DbPath);
        var conn = ctx.Database.GetDbConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 0;
        cmd.CommandText = "SELECT COUNT(*) FROM db_field_values v JOIN db_records r ON r.Id = v.RecordId WHERE r.CollectionId = " +
                          collectionId.ToString(CultureInfo.InvariantCulture);
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static SmartBase.Controls.Components.SidebarNode Node(object sidebar, int dbId, int id)
    {
        IEnumerable<SmartBase.Controls.Components.SidebarNode> Walk(IEnumerable<SmartBase.Controls.Components.SidebarNode> ns) =>
            ns.SelectMany(n => new[] { n }.Concat(Walk(n.Children)));
        return Walk(((System.Collections.IEnumerable)GetField(sidebar, "_roots")!).Cast<SmartBase.Controls.Components.SidebarNode>())
            .First(n => n.DbId == dbId && n.Id == id && !n.IsGroup && !n.IsDatabase);
    }

    // Ждать затишья: нет идущих замеров Diag quietSec подряд, не дольше capSec.
    private static bool Settle(Window window, double quietSec, double capSec)
    {
        var sw = Stopwatch.StartNew();
        var quietSince = TimeSpan.Zero;
        while (sw.Elapsed.TotalSeconds < capSec)
        {
            Pump(() => false, TimeSpan.FromMilliseconds(100));
            if (Diag.ActiveOperations.Length > 0) quietSince = sw.Elapsed;
            else if ((sw.Elapsed - quietSince).TotalSeconds >= quietSec) return true;
        }
        return false;
    }

    private static Window? _shown;

    // Шаг цикла как у программы (см. IdleLoadChecks.Pump): без своего цикла сообщений таймеры окна
    // (запуск проверки связей, пауза копилки) срабатывают, только когда в очередь что-то приходит, —
    // пустое задание дает им сработать вовремя. Кадр — по таймеру кадров, как в окне программы.
    private static void Step()
    {
        Dispatcher.UIThread.Post(static () => { }, DispatcherPriority.Background);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        _shown?.UpdateLayout();
    }

    private static bool Pump(Func<bool> done, TimeSpan cap)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < cap)
        {
            Step();
            if (done()) return true;
            Thread.Sleep(16);
        }
        Step();
        return done();
    }

    private static (double Read, double Rchar, double Write) Io()
    {
        try
        {
            double read = 0, rchar = 0, write = 0;
            foreach (var line in File.ReadLines("/proc/self/io"))
            {
                var parts = line.Split(':', 2);
                if (parts.Length != 2 || !long.TryParse(parts[1].Trim(), out var v)) continue;
                switch (parts[0])
                {
                    case "read_bytes": read = v / 1048576.0; break;
                    case "rchar": rchar = v / 1048576.0; break;
                    case "write_bytes": write = v / 1048576.0; break;
                }
            }
            return (read, rchar, write);
        }
        catch (IOException) { return (0, 0, 0); }
    }

    // Собственная память процесса без страниц файла базы, отображенных в память (mmap SQLite):
    // ближе всего к столбцу «Память» диспетчера задач Windows (частный рабочий набор).
    private static double AnonMib()
    {
        try
        {
            foreach (var line in File.ReadLines("/proc/self/status"))
                if (line.StartsWith("RssAnon:", StringComparison.Ordinal)
                    && long.TryParse(line[8..].Trim().Split(' ')[0], out var kib)) return kib / 1024.0;
        }
        catch (IOException) { }
        return 0;
    }

    private static int CountOf(object collection) => (int)collection.GetType().GetProperty("Count")!.GetValue(collection)!;

    private static object? GetField(object target, string name)
    {
        for (var t = target.GetType(); t is not null; t = t.BaseType)
            if (t.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public) is { } f)
                return f.GetValue(target);
        return null;
    }

    private static object? Call(object target, string name, params object[] a)
    {
        for (var t = target.GetType(); t is not null; t = t.BaseType)
            if (t.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                    .FirstOrDefault(m => m.Name == name && m.GetParameters().Length == a.Length) is { } m)
                return m.Invoke(target, a);
        throw new InvalidOperationException($"Нет метода {name}");
    }
}
