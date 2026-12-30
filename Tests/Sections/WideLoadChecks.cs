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
using SmartBase.Views.Tasks;
using SmartBase.Core;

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
//   --only wideload (--wide ПУТЬ | --pg ИМЯ [--pg-port 5455]) [--phases idle,open,scroll,rapid,calendar,tasks,taskcounts,scan,dup,copy,verify]
//                   [--idle С] [--scan-cap С] [--dup-cap С]
//
// Реестр и настройки — во временной папке; рабочие данные программы не читаются и не пишутся.
// Дубль удваивает коллекцию на диске: шаг dup — только при запасе места.
internal static class WideLoadChecks
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;

    private sealed record Sample(double AtSec, double CpuMs, double RssMib, double? AnonMib, double HeapMib, double? ReadMib, double? RcharMib, double? WriteMib, double SqliteMib);

    // До монтирования: оно само может выполнить миграции. Имя коллекции или имя файла
    // не доказывают, что перед нами одноразовая база.
    private static void RequireFixture(System.Data.Common.DbConnection connection)
    {
        using (connection)
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT Value FROM db_meta WHERE Key='test.wide.disposable'";
            if (cmd.ExecuteScalar() as string != "v1")
                throw new InvalidOperationException("Нужен новый одноразовый стенд DbGenerator --profile wide --disposable");
        }
    }

    private static bool _native;

    // Один и тот же стенд запускается и с прежней сборкой без счетчиков.
    private static void ReportBatches(string phase)
    {
        if (typeof(MainWindow).Assembly.GetType("SmartBase.Core.BackgroundMetrics")?.GetField("CopyBatch") is null) return;
        WriteBatches(phase);
        if (phase == "dup" && typeof(MainWindow).Assembly.GetType("SmartBase.Core.BackgroundMetrics")?.GetField("LinkBatch") is not null)
            WriteLinkBatches();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void WriteLinkBatches()
    {
        var links = BackgroundMetrics.LinkBatch.Read();
        Console.WriteLine(FormattableString.Invariant(
            $"wide_batches phase=links count={links.Started} average_ms={links.AverageMs:F1} max_ms={links.MaxMs:F1}"));
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void WriteBatches(string phase)
    {
        var batches = (phase == "delete" ? BackgroundMetrics.DeleteBatch : BackgroundMetrics.CopyBatch).Read();
        Console.WriteLine(FormattableString.Invariant(
            $"wide_batches phase={phase} count={batches.Started} average_ms={batches.AverageMs:F1} max_ms={batches.MaxMs:F1}"));
    }

    public static int Run(string? widePath, string? pgName, int pgPort, string phases, int idleSec, int scanCapSec,
        int dupCapSec, bool native, int cycles, bool memoryCheck)
    {
        if (cycles is < 1 or > 20) throw new ArgumentOutOfRangeException(nameof(cycles));
        _native = native;
        if (native) SmartBase.Program.BuildAvaloniaApp().SetupWithoutStarting();
        else AppBuilder.Configure<SmartBase.App>().UseSkia()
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
                if (!pgName.StartsWith("sb_wide_", StringComparison.Ordinal) || pgPort == 5432)
                    throw new InvalidOperationException("Нужна локальная тестовая база sb_wide_* на отдельном порту");
                var pg = new PgConnectionInfo("127.0.0.1", pgPort, pgName, "postgres", password, "Disable");
                RequireFixture(new Npgsql.NpgsqlConnection(pg.ToConnectionString()));
                registry.AddPostgres(pgName, pg);
                name = pgName;
            }
            else
            {
                if (widePath is null || !File.Exists(widePath)) throw new FileNotFoundException("Нужен --wide ПУТЬ к стенду", widePath);
                RequireFixture(SqliteGate.NewConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                    { DataSource = Path.GetFullPath(widePath), Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly, Pooling = false }.ToString()));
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
            bool deletingOwnCopy = false;
            Window.WindowOpenedEvent.AddClassHandler<Window>((w, _) =>
            {
                if (w is MainWindow) return;
                lock (dialogs) dialogs.Add(w.GetType().Name);
                Dispatcher.UIThread.Post(() =>
                {
                    if (deletingOwnCopy && w is SmartBase.Controls.Dialogs.ConfirmDialog &&
                        w.FindControl<TextBlock>("MessageLabel")?.Text?.StartsWith("Вы удаляете 1 коллекцию.", StringComparison.Ordinal) == true)
                        w.FindControl<Button>("ConfirmBtn")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                }, DispatcherPriority.Background);
            });

            // ── Замер раз в секунду на своем потоке ──
            using var process = Process.GetCurrentProcess();
            var samples = new List<Sample>();
            Sample Capture()
            {
                lock (process)
                {
                    process.Refresh();
                    var io = ReadProcessIo();
                    return new Sample(clock.Elapsed.TotalSeconds, process.TotalProcessorTime.TotalMilliseconds,
                        process.WorkingSet64 / 1048576.0, AnonMib(), GC.GetTotalMemory(false) / 1048576.0, io?.Read, io?.Rchar, io?.Write,
                        SQLitePCL.raw.sqlite3_memory_used() / 1048576.0);
                }
            }
            var first = Capture();
            using var stop = new ManualResetEventSlim();
            var sampler = new Thread(() =>
            {
                while (!stop.Wait(1000))
                {
                    var s = Capture();
                    lock (samples) samples.Add(s);
                }
            }) { IsBackground = true, Name = "wide-sampler" };
            sampler.Start();

            SmartBase.Logging.GridTimings.Enabled = true;
            var window = new MainWindow(ws) { Width = native ? 1320 : 1600, Height = native ? 820 : 900 };
            _shown = window;
            var phaseStart = 0.0;
            var phaseUtc = DateTime.UtcNow;
            var phaseNotices = 0;
            var phaseLogs = 0;
            string Phase(string label, string result)
            {
                // Для быстрых этапов тоже нужны две реальные границы. Иначе при
                // открытии за 500 мс в отчет регулярно попадали нулевые ЦП и память.
                var last = Capture();
                var end = last.AtSec;
                var span = new List<Sample> { first };
                lock (samples) span.AddRange(samples.Where(s => s.AtSec > first.AtSec && s.AtSec < end));
                span.Add(last);
                var cpuSec = (last.CpuMs - first.CpuMs) / 1000;
                var cpuPct = 100 * cpuSec / Math.Max(end - first.AtSec, 1e-6);
                var cpuPeak = span.Zip(span.Skip(1))
                    .Where(p => p.Second.AtSec - p.First.AtSec >= 0.25)
                    .Select(p => (p.Second.CpuMs - p.First.CpuMs) / (10 * (p.Second.AtSec - p.First.AtSec)))
                    .Append(cpuPct).Max();
                var rssMax = span.Select(s => s.RssMib).DefaultIfEmpty(0).Max();
                var rssEnd = span.Count > 0 ? span[^1].RssMib : 0;
                var anonMax = span.Max(s => s.AnonMib);
                var anonEnd = last.AnonMib;
                // Память самой SQLite (страничные кеши всех подключений, включая простаивающие в пуле).
                var sqliteMax = span.Select(s => s.SqliteMib).DefaultIfEmpty(0).Max();
                var sqliteEnd = span.Count > 0 ? span[^1].SqliteMib : 0;
                var heapMax = span.Select(s => s.HeapMib).DefaultIfEmpty(0).Max();
                var read = last.ReadMib - first.ReadMib;
                var rchar = last.RcharMib - first.RcharMib;
                var write = last.WriteMib - first.WriteMib;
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
                first = Capture();
                phaseStart = first.AtSec;
                phaseUtc = DateTime.UtcNow;
                lock (notices) phaseNotices = notices.Count;
                lock (logs.Entries) phaseLogs = logs.Entries.Count;
            }

            var wanted = phases.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();
            var copyOnly = wanted.Remove("copy");
            if (copyOnly && (cycles != 1 || !wanted.Add("dup")))
                throw new ArgumentException("Для copy допустим один цикл без фазы dup", nameof(phases));
            var verify = wanted.Remove("verify");
            if (verify && !wanted.Contains("dup"))
                throw new ArgumentException("Для verify нужна фаза dup или copy", nameof(phases));
            if (wanted.Contains("taskcounts")) wanted.Add("tasks");
            if (wanted.Contains("rapid")) wanted.Add("open");
            if (wanted.Count == 0 || wanted.Except(["idle", "open", "scroll", "rapid", "calendar", "tasks", "taskcounts", "scan", "dup"]).Any())
                throw new ArgumentException("Неизвестная фаза проверки", nameof(phases));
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
                if (!db.Context.DbMeta.AsNoTracking().Any(m => m.Key == "test.wide.disposable" && m.Value == "v1"))
                    throw new InvalidOperationException("База стенда сменилась");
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
                    // Первые секунды и компиляцию .NET не смешиваем с простоем.
                    // Даже у быстрой проверки дожидаемся очереди подключения и догрузки.
                    var quiet = double.NaN;
                    bool StartupSettled()
                    {
                        var now = clock.Elapsed.TotalSeconds;
                        if (now - phaseStart < 3 || SmartBase.Logging.Diag.Busy || DesktopChecks.StartupWork()
                            || GetField(window, "_integrityRunning") is not false
                            || GetField(window, "_integrityPending") is not false
                            || GetField(window, "_relationChangesRunning") is not false
                            || GetField(window, "_relationRefreshAll") is not false)
                        {
                            quiet = double.NaN;
                            return false;
                        }
                        if (double.IsNaN(quiet)) quiet = now;
                        return now - quiet >= 5;
                    }
                    var done = Pump(StartupSettled, TimeSpan.FromSeconds(scanCapSec), intervalMs: 250);
                    Phase("startup", done ? "стартовые задачи завершены, включая 5 с ожидания"
                        : $"старт не завершился за {scanCapSec} с");
                    if (!done) throw new TimeoutException("Нельзя измерить простой до завершения запуска.");
                    Begin();
                    if (native)
                    {
                        // Во время простоя исключаем из замера периодический опрос стенда.
                        using var end = new CancellationTokenSource(TimeSpan.FromSeconds(idleSec));
                        Dispatcher.UIThread.MainLoop(end.Token);
                    }
                    else Pump(() => false, TimeSpan.FromSeconds(idleSec));
                    Phase("idle", "после завершения стартовых задач");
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
                    if (job.IsCompletedSuccessfully)
                        foreach (var entry in job.Result.Counts.Where(kv => kv.Value > 0))
                            Console.WriteLine($"    диагностика связей {entry.Key} {entry.Value}");
                    var outcome = job.IsCompletedSuccessfully
                        ? $"{job.Result.Status}, связей {job.Result.ScannedEdges:N0}, проблем {job.Result.ConfirmedIssues:N0}, за {spent:F0} с"
                        : $"НЕ завершилась за {scanCapSec} с, связей {Interlocked.Read(ref edges):N0}";
                    if (!job.IsCompletedSuccessfully || job.Result.Status != RelationIntegrityStatus.Completed ||
                        job.Result.ScannedEdges == 0 || job.Result.ConfirmedIssues > 0 ||
                        job.Result.UnverifiedIssues > 0) faults++;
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
                    var preview = module.FindControl<Control>("TablePreview");
                    var previewMs = preview?.IsEffectivelyVisible == true ? sw.ElapsedMilliseconds : -1;
                    var gridOk = Pump(Grid, TimeSpan.FromMinutes(3));
                    var gridMs = sw.Elapsed.TotalMilliseconds;
                    var dataOk = Pump(() => Ready() && surface.VisibleCellsLoaded(), TimeSpan.FromMinutes(3));
                    var dataMs = sw.Elapsed.TotalMilliseconds;
                    Console.WriteLine($"wide_seen section=constructor preview_ms={previewMs} grid_ms={(gridOk ? (long)gridMs : -1)} data_ms={(dataOk ? (long)dataMs : -1)}");
                    if (!gridOk || !dataOk) faults++;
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

                if (wanted.Contains("rapid"))
                {
                    // Быстрые перемещения без ожидания страниц между ними. При остановке
                    // сравниваем номера показанных записей с отдельным чтением из базы.
                    var max = typeof(Views.ConstructorDb.DrawnGrid.GridPanel).GetProperty("MaxOffsetY", Private)!;
                    foreach (var forward in new[] { true, false })
                    {
                        var extent = (double)max.GetValue(grid)!;
                        if (extent <= 0) throw new InvalidOperationException("Нет строк для прокрутки");
                        Begin();
                        var (firstRead, firstRetry) = PageCounters(surface);
                        const int steps = 24;
                        for (var i = 0; i < steps; i++)
                        {
                            surface.OffsetY = extent * (forward ? 0.32 + i * 0.008 : 0.68 - i * 0.009);
                            if (i < steps - 1) Pump(() => false, TimeSpan.FromMilliseconds(20), 10);
                        }
                        var watch = Stopwatch.StartNew();
                        var shownAll = Pump(surface.VisibleCellsLoaded, TimeSpan.FromSeconds(30));
                        var lag = watch.ElapsedMilliseconds;
                        // Даем опоздавшему ответу время перезаписать окно или вызвать ошибку.
                        Pump(() => false, TimeSpan.FromSeconds(1));
                        var (reads, retries) = PageCounters(surface);
                        var (firstRow, lastRow) = surface.VisibleRows();
                        int messages;
                        lock (notices) messages = notices.Count - phaseNotices;
                        var stable = shownAll && surface.VisibleCellsLoaded() && retries == firstRetry && messages == 0;
                        Phase(forward ? "dragdown" : "dragup",
                            $"шагов {steps}, дальних запросов {reads - firstRead}, ожидание после остановки {lag} мс, " +
                            $"повторов {retries - firstRetry}, сообщений {messages}, готовы все ячейки {stable}");
                        if (!stable || firstRow < 1 || lastRow < firstRow || surface.Rows is not { } visible)
                        {
                            faults++;
                            continue;
                        }
                        var screen = Enumerable.Range(firstRow, lastRow - firstRow + 1)
                            .Select(i => visible[i].RecordId).ToArray();
                        var expectedIds = repo.GetRecordsPage(wideId, firstRow, screen.Length)
                            .Select(r => r.Id!.Value);
                        if (!screen.SequenceEqual(expectedIds))
                            throw new InvalidOperationException("После прокрутки отображены записи другой страницы");
                        Console.WriteLine($"verified range={firstRow}..{lastRow} rows={screen.Length}");
                    }
                }

                // ── Календарь и задачи: раздел показывает данные этой базы или сообщает о сбое ──
                foreach (var section in new[] { "calendar", "tasks" }.Where(wanted.Contains))
                {
                    Begin();
                    var sw = Stopwatch.StartNew();
                    showModule.Invoke(window, [section]);
                    Control? View() => GetField(window, section == "calendar" ? "_calendarView" : "_tasksView") as Control;
                    var firstMs = -1L;
                    var readyMs = -1L;
                    int RealRows(bool interactive = true)
                    {
                        if (View() is not { } v) return 0;
                        if (section == "calendar")
                            return GetField(v, "_gridRecords") is IEnumerable<CalendarRecord> events
                                ? events.Count(e => e.Id > 0 && e.DbId == db.DbId && e.CollectionId == wideId) : 0;
                        var cards = v.FindControl<TaskListView>("TaskList")?.FindControl<ItemsControl>("CardsHost");
                        if (interactive && cards?.IsHitTestVisible != true) return 0;
                        if (cards?.ItemsSource is TaskVirtualList virtualList)
                            return virtualList.RealizedTasks().Count(t => t.Id > 0 && t.DbId == db.DbId && t.CollectionId == wideId);
                        return cards?.Items.OfType<TaskCardVm>().Count(t => !t.IsPlaceholder && t.Task.Id > 0 &&
                            t.Task.DbId == db.DbId && t.Task.CollectionId == wideId) ?? 0;
                    }
                    // Названия могут прийти, пока идет подсчет. Подтверждаем и
                    // первую порцию, и готовность списка после снятия заглушки.
                    var quiet = Settle(3, 300, () =>
                    {
                        if (firstMs < 0 && RealRows(interactive: false) > 0) firstMs = sw.ElapsedMilliseconds;
                        if (RealRows() == 0) return false;
                        if (readyMs < 0) readyMs = sw.ElapsedMilliseconds;
                        return true;
                    });
                    Console.WriteLine($"wide_seen section={section} first_ms={firstMs} ready_ms={readyMs}");
                    var ms = sw.Elapsed.TotalMilliseconds;
                    var view = View();
                    if (!quiet || RealRows() == 0) faults++;
                    var mentions = view?.GetVisualDescendants().OfType<TextBlock>().Count(t => t.Text?.Contains("Широкая") == true) ?? -1;
                    var loading = view?.GetVisualDescendants().OfType<TextBlock>().Count(t => t.IsEffectivelyVisible && t.Text == "Загрузка…") ?? -1;
                    var data = $"получено из нужной коллекции: {RealRows()}";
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
                            try
                            {
                                done = Pump(() => counted.IsCompleted, TimeSpan.FromSeconds(120));
                                if (done) counted.GetAwaiter().GetResult();
                            }
                            catch (Exception e)
                            {
                                faults++;
                                Phase("taskcount", $"{tv.Key}: ОШИБКА за {cw.Elapsed.TotalMilliseconds:N0} мс — {e.GetBaseException().GetType().Name}: {e.GetBaseException().Message}");
                                continue;
                            }
                            Phase("taskcount", $"{tv.Key}: {(done ? $"{counted.Result.GetValueOrDefault(tv.Key):N0} за {cw.Elapsed.TotalMilliseconds:N0} мс" : "НЕ за 120 с")}");
                            if (!done) { faults++; break; }
                        }
                    }
                }

                // ── Дубль коллекции через боковую панель и удаление копии ──
                if (memoryCheck) DesktopChecks.MemoryReport("before");
                for (var cycle = 1; cycle <= cycles && wanted.Contains("dup") && faults == 0; cycle++)
                {
                    Console.WriteLine($"cycle {cycle} of {cycles}");
                    showModule.Invoke(window, ["constructor"]);
                    Pump(() => false, TimeSpan.FromSeconds(2));
                    var sidebar = window.GetVisualDescendants().OfType<SmartBase.Controls.Components.SidebarTree>().First();
                    var activeSet = typeof(SmartBase.Controls.Components.SidebarTree)
                        .GetField("ActiveNodeWork", PrivateStatic)!.GetValue(null)!;
                    var backgroundSet = typeof(SmartBase.Controls.Components.SidebarTree)
                        .GetField("BackgroundNodeWork", PrivateStatic)?.GetValue(null);
                    int Active() => CountOf(activeSet);
                    int Background() => backgroundSet is null ? 0 : CountOf(backgroundSet);
                    var existing = repo.GetAllCollections().Select(c => c.Id!.Value).ToHashSet();
                    Begin();
                    var (srcCount, srcValues) = CheckVolume(repo.DbPath, wideId, dupCapSec);
                    Phase("source", $"источник: записей {srcCount:N0}, значений {srcValues:N0}");
                    // Стенд должен работать и с библиотекой 3.0.3 для парного замера.
                    bool Running() => BackgroundJobs.All.Any(j => !j.Failed &&
                        (j.Id.StartsWith("sidebar:", StringComparison.Ordinal) ||
                        j.Id.StartsWith("heavy:", StringComparison.Ordinal) &&
                        j.GetType().GetProperty("Waiting")?.GetValue(j) is not true &&
                        j.GetType().GetProperty("Finished")?.GetValue(j) is not true));
                    Begin();
                    var sw = Stopwatch.StartNew();
                    Call(sidebar, "DuplicateSelectionOrNode", Node(sidebar, db.DbId, wideId));
                    // Локальная SQLite в 3.0.3 показывала модальное окно. У архивной DLL
                    // нет Waiting. Для нее записываем эту разницу, сохраняя длительность
                    // и все циклы измерения. Текущая сборка обязана показать именно меню.
                    bool OldDialog() => typeof(BackgroundJob).GetProperty("Waiting") is null &&
                        window.OwnedWindows.OfType<SmartBase.Controls.Dialogs.ProgressDialog>().Any(w => w.IsVisible);
                    var seen = Pump(() => Active() > 0 && (Running() || OldDialog()), TimeSpan.FromSeconds(30));
                    if (seen && OldDialog()) Console.WriteLine("3.0.3 · модальное окно без фонового меню");
                    var finished = Pump(() => Active() == 0 && !Running(), TimeSpan.FromSeconds(dupCapSec));
                    if (!seen) { faults++; Console.WriteLine("Дубль не показан в меню во время работы"); }
                    var ms = sw.Elapsed.TotalMilliseconds;
                    Phase("dup", $"{(finished ? "операция завершена" : $"НЕ кончилось за {dupCapSec} с")} за {ms:N0} мс");
                    Begin();
                    // Что видно в меню фоновых работ над профилем в этот момент (ход дубля и сбой).
                    var jobs = SmartBase.Core.BackgroundJobs.All;
                    Console.WriteLine("    меню фоновых работ: " + (jobs.Count == 0 ? "пусто" : string.Join("; ",
                        jobs.Select(j => $"{j.Title} — {j.Done}/{j.Total}, {j.Detail}{(j.Failed ? " (сбой)" : "")}"))));
                    Pump(() => false, TimeSpan.FromSeconds(3));
                    var copies = repo.GetAllCollections().Where(c => !existing.Contains(c.Id!.Value)).ToArray();
                    var copy = copies.Length == 1 ? copies[0] : null;
                    var (copyCount, copyValues) = copy is null ? (0, 0L) : CheckVolume(repo.DbPath, copy.Id!.Value, dupCapSec);
                    var ok = finished && copy is not null && copyCount == srcCount && copyValues == srcValues;
                    if (!ok) faults++;
                    ReportBatches("dup");
                    Phase("verifydup", $"{(ok ? "проверено" : "НЕ ВЫШЛО")}, копия: записей {copyCount:N0}, значений {copyValues:N0}");

                    if (ok && verify)
                    {
                        Begin();
                        var check = Task.Run(() => WideCopyCheck.Compare(repo.DbPath, wideId, copy!.Id!.Value, dupCapSec));
                        if (!Pump(() => check.IsCompleted, TimeSpan.FromSeconds(dupCapSec), intervalMs: 40))
                            throw new TimeoutException("Стенд не успел сверить содержимое копии");
                        Phase("verifydata", check.GetAwaiter().GetResult());
                    }

                    // Удаляется только сверенная копия с новым номером. Старые одноименные
                    // коллекции и все остатки неоднозначной операции оставляем для диагностики.
                    if (ok && !copyOnly)
                    {
                        var copyId = copy!.Id!.Value;
                        sidebar.Refresh();
                        Pump(() => false, TimeSpan.FromSeconds(2));
                        sidebar.SelectCollection(db.DbId, copyId);
                        Begin();
                        var dw = Stopwatch.StartNew();
                        deletingOwnCopy = true;
                        var delete = (Task)Call(sidebar, "DeleteSelectionOrNode", Node(sidebar, db.DbId, copyId))!;
                        var hidden = Pump(() => delete.IsCompleted, TimeSpan.FromSeconds(120));
                        deletingOwnCopy = false;
                        var hiddenMs = dw.Elapsed.TotalMilliseconds;
                        if (hidden) delete.GetAwaiter().GetResult();
                        var done = Pump(() => Active() == 0 && Background() == 0 && !Running(), TimeSpan.FromSeconds(dupCapSec));
                        var rest = repo.CountRecords(copyId);
                        if (!hidden || !done || rest > 0 || !existing.SetEquals(repo.GetAllCollections().Select(c => c.Id!.Value))
                            || repo.CountRecords(wideId) != srcCount) faults++;
                        ReportBatches("delete");
                        Phase("delete", $"команда за {hiddenMs:N0} мс; удалено целиком за {dw.Elapsed.TotalMilliseconds:N0} мс; осталось записей {rest:N0}");
                    }
                    if (memoryCheck)
                    {
                        Pump(() => false, TimeSpan.FromSeconds(4));
                        DesktopChecks.MemoryReport($"rest_{cycle}");
                    }
                }
                if (memoryCheck)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    Pump(() => false, TimeSpan.FromSeconds(1));
                    DesktopChecks.MemoryReport("after_gc", trim: true);
                    Pump(() => false, TimeSpan.FromSeconds(2));
                    DesktopChecks.MemoryReport("after_trim");
                }
            }
            finally
            {
                stop.Set();
                sampler.Join();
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
    // Проверка на десятках миллионов значений может длиться дольше порога
    // сторожа интерфейса. Не блокируем диспетчер стенда и не приписываем
    // время контрольного чтения самой команде дублирования.
    private static (int Rows, long Values) CheckVolume(string path, int collectionId, int timeout)
    {
        var check = Task.Run(() =>
        {
            using var ctx = new AppDbContext(path);
            ctx.Database.SetCommandTimeout(timeout);
            var rows = ctx.DbRecords.Count(r => r.CollectionId == collectionId);
            ctx.Database.OpenConnection();
            using var cmd = ctx.Database.GetDbConnection().CreateCommand();
            cmd.CommandTimeout = timeout;
            cmd.CommandText = "SELECT COUNT(*) FROM db_field_values v JOIN db_records r ON r.Id = v.RecordId WHERE r.CollectionId = " +
                              collectionId.ToString(CultureInfo.InvariantCulture);
            return (rows, Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture));
        });
        if (!Pump(() => check.IsCompleted, TimeSpan.FromSeconds(timeout), intervalMs: 40))
            throw new TimeoutException("Стенд не успел проверить число записей и значений коллекции");
        return check.GetAwaiter().GetResult();
    }

    internal static SmartBase.Controls.Components.SidebarNode Node(object sidebar, int dbId, int id)
    {
        IEnumerable<SmartBase.Controls.Components.SidebarNode> Walk(IEnumerable<SmartBase.Controls.Components.SidebarNode> ns) =>
            ns.SelectMany(n => new[] { n }.Concat(Walk(n.Children)));
        return Walk(((System.Collections.IEnumerable)GetField(sidebar, "_roots")!).Cast<SmartBase.Controls.Components.SidebarNode>())
            .First(n => n.DbId == dbId && n.Id == id && !n.IsGroup && !n.IsDatabase);
    }

    // Ждать затишья: нет идущих замеров Diag quietSec подряд, не дольше capSec.
    private static bool Settle(double quietSec, double capSec, Func<bool> ready)
    {
        var sw = Stopwatch.StartNew();
        var quietSince = TimeSpan.Zero;
        while (sw.Elapsed.TotalSeconds < capSec)
        {
            Pump(() => false, TimeSpan.FromMilliseconds(100));
            if (!ready() || Diag.ActiveOperations.Length > 0) quietSince = sw.Elapsed;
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

    // Проверки прежних сборок без новых счетчиков запускают только обычную прокрутку.
    private static (int Reads, int Retries) PageCounters(SmartBase.Controls.DrawnGrid.GridSurface surface)
    {
        if (surface.Rows is not SmartBase.ViewModels.ConstructorDb.VirtualRowList rows)
            throw new InvalidOperationException("Проверка требует виртуального списка строк");
        return (rows.DeepPageReads, rows.PageRetries);
    }

    private static bool Pump(Func<bool> done, TimeSpan cap, int intervalMs = 16)
    {
        var sw = Stopwatch.StartNew();
        if (_native)
        {
            // Настоящий диспетчер окон. Принудительный кадр нужен только в Headless.
            using var exit = new CancellationTokenSource();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(intervalMs) };
            bool success = false;
            Exception? failure = null;
            timer.Tick += (_, _) =>
            {
                try { success = done(); }
                catch (Exception ex) { failure = ex; }
                if (success || failure is not null || sw.Elapsed >= cap) exit.Cancel();
            };
            timer.Start();
            try { Dispatcher.UIThread.MainLoop(exit.Token); }
            finally { timer.Stop(); }
            if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            return success;
        }
        while (sw.Elapsed < cap)
        {
            Step();
            if (done()) return true;
            Thread.Sleep(16);
        }
        Step();
        return done();
    }

    internal static (double Read, double Rchar, double Write)? ReadProcessIo()
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            double? read = null, rchar = null, write = null;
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
            return read.HasValue && rchar.HasValue && write.HasValue
                ? (read.Value, rchar.Value, write.Value) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    // Собственная память процесса без страниц файла базы, отображенных в память (mmap SQLite):
    // ближе всего к столбцу «Память» диспетчера задач Windows (частный рабочий набор).
    private static double? AnonMib()
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            foreach (var line in File.ReadLines("/proc/self/status"))
                if (line.StartsWith("RssAnon:", StringComparison.Ordinal)
                    && long.TryParse(line[8..].Trim().Split(' ')[0], out var kib)) return kib / 1024.0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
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
