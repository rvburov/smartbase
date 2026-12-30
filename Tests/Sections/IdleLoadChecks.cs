using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Logging;
using Avalonia.Threading;
using Npgsql;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Database.Repositories;
using SmartBase.Utils;
using SmartBase.Views;

namespace SmartBase.Tests.Sections;

// Покой и обычная работа при девяти подключенных базах с данными — как у пользователя, у
// которого без всякой работы процессор занят на 20–35 % (4 ядра). Семь баз SQLite: основная и
// шесть, из них --network N (по умолчанию все шесть) в сетевом режиме; две PostgreSQL с
// --test-pg (sb_idle_a и sb_idle_b на localhost:5455, роль postgres, пароль в
// SMARTBASE_BENCH_PG; базы создать заранее пустыми на одноразовом сервере), без флага — еще две
// SQLite в сетевом режиме. В каждой базе «Клиенты» (2 000 записей), «Заказы» (5 000: сумма, дата
// в календаре, связь на «Клиентов» своей базы) и «Задачи» (200 задач текущего пользователя со
// сроками ±30 дней). Уведомления включены, как у пользователя (--no-notifications — выключить).
//
// Фазы по --minutes минут (по умолчанию 3): таблица «Заказы», календарь, задачи, страница
// записи, неактивное окно (пользователь в другой программе), свернутое окно, свои правки и правки
// коллег раз в 3 с, снова покой. Отчет раз в минуту: доля одного ядра всего процесса и UI-потока;
// время UI-потока на задачи диспетчера, кадры и разметку; проходы разметки, в которых было что
// мерить; таймеры (.NET и окна), работы пула потоков, выделения, куча, память процесса, потоки,
// дескрипторы, сборки мусора; команды и открытия EF по базам, все команды PostgreSQL по тексту;
// самые занятые потоки. Рост от минуты к минуте и после работы — признак утечки. Строка growth
// сравнивает покой до и после работы (без первой минуты фазы), ui_timers — таймеры окна по
// обработчикам в начале и в конце, poll_check — частоту опроса журнала PostgreSQL в активном окне
// и без активности (с --test-pg, от двух минут на фазу).
internal static class IdleLoadChecks
{
    private const int ClientCount = 2_000;
    private const int OrderCount = 5_000;
    private const int TaskCount = 200;
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

    private sealed record Filled(int Clients, int Orders, int Sum, List<int> OrderIds);
    private sealed record PhaseResult(string Phase, List<double> Cpu, List<double> UiCpu, List<double> Polls,
                                      List<double> FileOpens, double HeapMib, double RssMib, int Threads, int Fds,
                                      long Timers, int UiTimers);
    // Опрос журнала PostgreSQL (ChangePoller): последний номер change_log.
    private static readonly string[] PgNames = ["sb_idle_a", "sb_idle_b"];
    private const string PollLabel = " | poll " + ChangePoller.PollSql;

    public static int Run(int minutes, int network, bool postgres, bool notifications)
    {
        if (minutes < 1) throw new ArgumentException("--minutes: не меньше 1");
        AppBuilder.Configure<SmartBase.App>().UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();
        SQLitePCL.Batteries_V2.Init();
        var layouts = new LayoutCounter(Logger.Sink);
        Logger.Sink = layouts;
        var dir = Directory.CreateTempSubdirectory("sb-idle-");
        try
        {
            var main = Path.Combine(dir.FullName, "main.db");
            using var registry = DatabaseRegistry.Open(main, Path.Combine(dir.FullName, "app.db"));
            AppSettings.AttachStore(registry);
            CurrentUser.AttachStore(registry);
            registry.Set("autoUpdate", "False");
            registry.Set("notificationsEnabled", notifications ? "True" : "False");
            FontScale.Init();
            ConstructorSettings.Init();
            CalendarSettings.Init();
            TaskSettings.Init();
            ShortcutSettings.Init();
            Scaling.SetScale(1);
            var primary = registry.GetAll().Single();
            var seedClock = Stopwatch.StartNew();
            var filled = new Dictionary<string, Filled>();
            using (var mainDb = DatabaseManager.Open(primary.Id, primary.Name, main))
                filled[primary.Name] = Fill(mainDb, main, postgres: false);
            using var ws = Workspace.Attach(registry, DatabaseManager.Open(primary.Id, primary.Name, main));

            // Куда коллега пишет строку журнала: две общие SQLite и обе PostgreSQL (или четыре SQLite).
            var targets = new List<RelationLoadChecks.Target>();
            var sqliteCount = postgres ? 6 : 8;
            for (var i = 0; i < sqliteCount; i++)
            {
                var path = Path.Combine(dir.FullName, $"data{i}.db");
                var shared = i < network || i >= 6;
                if (shared) NetworkPath.ForceNetwork(path);
                var entry = registry.Add($"База {i}", path);
                using var db = DatabaseManager.Open(entry.Id, entry.Name, path);
                filled[entry.Name] = Fill(db, path, postgres: false);
                if (shared && targets.Count(t => !t.Postgres) < (postgres ? 2 : 4))
                    targets.Add(new RelationLoadChecks.Target(path, false, "Заказы"));
            }
            if (postgres)
            {
                var password = Environment.GetEnvironmentVariable("SMARTBASE_BENCH_PG")
                    ?? throw new InvalidOperationException("Для стенда нужен отдельный тестовый сервер.");
                foreach (var name in PgNames)
                {
                    var info = new PgConnectionInfo("localhost", 5455, name, "postgres", password, "Disable");
                    var address = info.ToConnectionString();
                    DesktopChecks.RequireEmptyPostgres(address);
                    var entry = registry.AddPostgres(name, info);
                    using var db = DatabaseManager.Open(entry.Id, name, address, "postgres");
                    filled[name] = Fill(db, address, postgres: true);
                    targets.Add(new RelationLoadChecks.Target(address, true, "Заказы"));
                }
            }
            Console.WriteLine(FormattableString.Invariant(
                $"dbidle bases={registry.GetAll().Count} sqlite={sqliteCount + 1} network={Math.Min(network, 6) + (postgres ? 0 : 2)} postgres={(postgres ? 2 : 0)} notifications={notifications} minutes={minutes} seed_ms={seedClock.ElapsedMilliseconds}"));

            var expected = registry.GetAll().Count;
            using var process = Process.GetCurrentProcess();
            using var counter = new DatabaseLoadChecks.CommandCounter();
            using var subscription = DiagnosticListener.AllListeners.Subscribe(counter);
            // Все команды PostgreSQL — и мимо EF (опрос журнала, проба доступности): база и текст.
            var pgCommands = new Dictionary<string, int>(StringComparer.Ordinal);
            var rates = new Dictionary<(string Phase, string Db), List<double>>();
            using var pgListener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == "Npgsql",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = a =>
                {
                    // Statement сокращает запрос и меняет пробелы. Отличаем настоящий опрос от
                    // похожего запроса при подключении до форматирования текста для отчета.
                    var db = a.GetTagItem("db.name") as string ?? "?";
                    var sql = a.GetTagItem("db.statement") as string;
                    var key = db + (sql == ChangePoller.PollSql ? PollLabel : " | " + Statement(sql));
                    lock (pgCommands) pgCommands[key] = pgCommands.GetValueOrDefault(key) + 1;
                },
            };
            ActivitySource.AddActivityListener(pgListener);
            var timersField = typeof(Dispatcher).GetField("_timers", Private);
            using var files = new FileOpenCounter(dir.FullName);
            var clock = Stopwatch.StartNew();
            var cpu = process.TotalProcessorTime.TotalMilliseconds;
            var bytes = GC.GetTotalAllocatedBytes();
            var gcs = Collections();
            var poolItems = ThreadPool.CompletedWorkItemCount;
            var contention = Monitor.LockContentionCount;
            var threadCpu = DatabaseLoadChecks.CpuByThread();
            var uiThread = "-" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
            double longest = 0, jobsMs = 0, renderMs = 0, layoutMs = 0;
            var faults = 0;
            var phases = new List<PhaseResult>();
            var window = new MainWindow(ws) { Width = 1280, Height = 800 };
            try
            {
                window.Show();
                while (ws.Mounted.Count != expected && clock.Elapsed.TotalSeconds < 180) Pump();
                if (ws.Mounted.Count != expected) throw new TimeoutException($"Открыто {ws.Mounted.Count} из {expected} баз");
                Console.WriteLine($"mounted={expected} mounted_ms={clock.ElapsedMilliseconds}");
                Wait(15000);
                Sample("startup", 0);
                var timersBefore = UiTimers();
                Console.WriteLine("ui_timers phase=startup " + string.Join(" ", timersBefore));

                var module = window.FindControl<Views.ConstructorDb.ConstructorControllerView>("ConstructorModule")!;
                var showModule = typeof(MainWindow).GetMethod("ShowModule", Private)!;
                var current = typeof(MainWindow).GetField("_currentConstructorDbId", Private)!;
                var visibility = typeof(MainWindow).GetMethod("ApplyConstructorContentVisibility", Private)!;
                var openPanel = typeof(MainWindow).GetMethods(Private)
                    .Single(m => m.Name == "OpenRecordPanel" && m.GetParameters().Length == 2);
                var closePanel = typeof(MainWindow).GetMethods(Private)
                    .Single(m => m.Name == "CloseRecordPanel" && m.GetParameters().Length == 0);
                // Таблица «Заказы» общей базы — то, что чаще всего открыто у пользователя.
                var shown = ws.Mounted.Single(m => m.Name == "База 0");
                var orders = filled[shown.Name];
                void OpenOrders()
                {
                    showModule.Invoke(window, ["constructor"]);
                    current.SetValue(window, shown.DbId);
                    module.OpenFrom(shown.Constructor, orders.Orders, "Заказы");
                    visibility.Invoke(window, [true]);
                }

                OpenOrders();
                Phase("idle_table");
                showModule.Invoke(window, ["calendar"]);
                Phase("idle_calendar");
                showModule.Invoke(window, ["tasks"]);
                Phase("idle_tasks");
                OpenOrders();
                openPanel.Invoke(window, [0, orders.OrderIds[0]]);
                Phase("idle_record");
                closePanel.Invoke(window, null);
                // Окно открыто, но пользователь в другой программе: Windows снимает с окна
                // активность — опрос чужих правок реже (ConstructorSettings.BackgroundPollSeconds).
                SetActive(false);
                Phase("idle_inactive");
                window.WindowState = WindowState.Minimized;
                Phase("idle_minimized");
                window.WindowState = WindowState.Normal;
                SetActive(true);
                OpenOrders();
                // Свои правки: раз в 3 с сумма заказа в открытой таблице, как при вводе в ячейку.
                var edit = 0;
                Phase("work_own", () =>
                {
                    var id = orders.OrderIds[edit % orders.OrderIds.Count];
                    shown.Constructor.SetFieldValue(id, orders.Sum, (edit * 7 % 1000).ToString(CultureInfo.InvariantCulture));
                    edit++;
                    return 1;
                });
                Phase("work_colleague", () =>
                {
                    foreach (var target in targets) RelationLoadChecks.Colleague(target);
                    return targets.Count;
                });
                Phase("idle_after");
                var timersAfter = UiTimers();
                Console.WriteLine("ui_timers phase=idle_after " + string.Join(" ", timersAfter));

                // Покой до и после работы: память, потоки, дескрипторы и таймеры не должны расти.
                var before = phases.Single(p => p.Phase == "idle_table");
                var after = phases.Single(p => p.Phase == "idle_after");
                Console.WriteLine(FormattableString.Invariant(
                    $"growth cpu_pct={Settled(before.Cpu):F2}->{Settled(after.Cpu):F2} ui_pct={Settled(before.UiCpu):F2}->{Settled(after.UiCpu):F2} heap_mib={before.HeapMib:F1}->{after.HeapMib:F1} rss_mib={before.RssMib:F1}->{after.RssMib:F1} threads={before.Threads}->{after.Threads} fds={before.Fds}->{after.Fds} timers={before.Timers}->{after.Timers} ui_timers={before.UiTimers}->{after.UiTimers}"));
                // Первая минута фазы — еще переход (открытие вида, загрузка), покой — остальные.
                foreach (var p in phases)
                    Console.WriteLine(FormattableString.Invariant(
                        $"phase_summary phase={p.Phase} cpu_pct_avg={p.Cpu.Average():F2} cpu_pct_settled={Settled(p.Cpu):F2} cpu_pct_min={p.Cpu.Min():F2} cpu_pct_max={p.Cpu.Max():F2} ui_pct_avg={p.UiCpu.Average():F2} polls_per_min={Settled(p.Polls):F1} file_opens_per_min={Settled(p.FileOpens):F0} heap_mib={p.HeapMib:F1} rss_mib={p.RssMib:F1} threads={p.Threads} fds={p.Fds} timers={p.Timers} ui_timers={p.UiTimers}"));
                // Опрос журнала: в активном окне раз в PollSeconds, без активности — раз в
                // BackgroundPollSeconds (по базе PostgreSQL за минуту, полные минуты фазы).
                if (postgres)
                    foreach (var (phase, seconds) in new[] { ("idle_table", ConstructorSettings.PollSeconds),
                                 ("idle_inactive", ConstructorSettings.BackgroundPollSeconds),
                                 ("idle_minimized", ConstructorSettings.BackgroundPollSeconds) })
                    foreach (var db in PgNames)
                    {
                        var rate = Settled(rates[(phase, db)]);
                        var want = 60.0 / seconds;
                        var ok = minutes < 2 || Math.Abs(rate - want) <= Math.Max(1.5, want * 0.25);
                        Console.WriteLine(FormattableString.Invariant(
                            $"poll_check phase={phase} db={db} per_min={rate:F1} expected={want:F1} {(ok ? "ok" : "НЕ ПРОШЛО")}"));
                        if (!ok) faults++;
                    }
                if (ws.Mounted.Count != expected)
                {
                    Console.WriteLine($"mount_check НЕ ПРОШЛО: подключено {ws.Mounted.Count} из {expected}");
                    faults++;
                }
                return faults;
            }
            finally { window.Close(); Dispatcher.UIThread.RunJobs(); }

            void Wait(int ms)
            {
                var until = clock.ElapsedMilliseconds + ms;
                while (clock.ElapsedMilliseconds < until) Pump();
            }

            // Безголовое окно само активность не теряет — событие платформы, как от Windows при
            // переключении в другую программу и при сворачивании.
            void SetActive(bool active)
            {
                var impl = window.PlatformImpl!;
                var callback = impl.GetType().GetProperty(active ? "Activated" : "Deactivated")?.GetValue(impl) as Action
                    ?? throw new InvalidOperationException("У окна платформы нет события активности — обнови стенд");
                callback();
                Pump();
            }

            // Фаза: --minutes минут с отчетом раз в минуту; work — действие раз в 3 с (число правок).
            void Phase(string name, Func<int>? work = null)
            {
                var cpus = new List<double>();
                var uis = new List<double>();
                var polls = new List<double>();
                var fileOpens = new List<double>();
                var writes = 0;
                for (var minute = 1; minute <= minutes; minute++)
                {
                    long next = 0;
                    while (clock.ElapsedMilliseconds < 60_000)
                    {
                        if (work is not null && clock.ElapsedMilliseconds >= next)
                        {
                            writes += work();
                            next += 3000;
                        }
                        Pump();
                    }
                    var (all, ui, poll, opened) = Sample(name, minute, writes);
                    cpus.Add(all);
                    uis.Add(ui);
                    polls.Add(poll);
                    fileOpens.Add(opened);
                    writes = 0;
                }
                process.Refresh();
                phases.Add(new(name, cpus, uis, polls, fileOpens, GC.GetGCMemoryInfo().HeapSizeBytes / 1048576.0, process.WorkingSet64 / 1048576.0,
                               process.Threads.Count, Descriptors(), Timer.ActiveCount, UiTimers().Count));
            }

            void Pump()
            {
                // Таймеры окна срабатывают вовремя (см. DatabaseLoadChecks.Pump), кадр — как у
                // программы: свое окно рисуется по таймеру кадров.
                var t0 = Stopwatch.GetTimestamp();
                Dispatcher.UIThread.Post(static () => { }, DispatcherPriority.Background);
                Dispatcher.UIThread.RunJobs();
                var t1 = Stopwatch.GetTimestamp();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                var t2 = Stopwatch.GetTimestamp();
                Dispatcher.UIThread.RunJobs();
                var t3 = Stopwatch.GetTimestamp();
                window.UpdateLayout();
                var t4 = Stopwatch.GetTimestamp();
                jobsMs += Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds + Stopwatch.GetElapsedTime(t2, t3).TotalMilliseconds;
                renderMs += Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds;
                layoutMs += Stopwatch.GetElapsedTime(t3, t4).TotalMilliseconds;
                longest = Math.Max(longest, Stopwatch.GetElapsedTime(t0, t4).TotalMilliseconds);
                Thread.Sleep(16);
            }

            // Таймеры окна (DispatcherTimer) по обработчикам: «интервал обработчик×число».
            List<string> UiTimers()
            {
                if (timersField?.GetValue(Dispatcher.UIThread) is not System.Collections.IEnumerable timers) return ["?"];
                return timers.Cast<DispatcherTimer>()
                    .Select(t => FormattableString.Invariant($"{t.Interval.TotalMilliseconds:F0}ms:{Handler(t)}"))
                    .GroupBy(s => s, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => g.Count() > 1 ? $"{g.Key}×{g.Count()}" : g.Key).ToList();
            }

            // Доля ядра процесса и UI-потока, опросов журнала на базу PostgreSQL и открытий файлов
            // SQLite за минуту.
            (double All, double Ui, double Polls, double FileOpens) Sample(string phase, int minute, int writes = 0)
            {
                process.Refresh();
                var elapsed = clock.Elapsed.TotalMilliseconds;
                var now = process.TotalProcessorTime.TotalMilliseconds;
                var allocated = GC.GetTotalAllocatedBytes();
                var collections = Collections();
                var items = ThreadPool.CompletedWorkItemCount;
                var locks = Monitor.LockContentionCount;
                var ef = Interlocked.Exchange(ref counter.Total, 0);
                var ui = Interlocked.Exchange(ref counter.Ui, 0);
                var opens = Interlocked.Exchange(ref counter.Opens, 0);
                Dictionary<string, (int Commands, int Opens)> byDb;
                lock (counter.ByDb)
                {
                    byDb = new(counter.ByDb);
                    counter.ByDb.Clear();
                }
                List<KeyValuePair<string, int>> pg;
                lock (pgCommands)
                {
                    pg = [.. pgCommands];
                    pgCommands.Clear();
                }
                var (passes, measured) = layouts.Take();
                var warnings = layouts.TakeWarnings();
                var opened = files.Take();
                var threads = DatabaseLoadChecks.CpuByThread();
                var deltas = threads.Select(p => (p.Key, Ms: p.Value - threadCpu.GetValueOrDefault(p.Key))).ToList();
                var uiMs = deltas.Where(p => p.Key.EndsWith(uiThread, StringComparison.Ordinal)).Sum(p => p.Ms);
                var pct = (now - cpu) * 100 / elapsed;
                var uiPct = uiMs * 100 / elapsed;
                double polls = 0;
                if (postgres)
                    foreach (var db in PgNames)
                    {
                        var count = pg.FirstOrDefault(p => p.Key == db + PollLabel).Value;
                        var rate = count * 60_000.0 / elapsed;
                        if (!rates.TryGetValue((phase, db), out var series))
                            rates[(phase, db)] = series = [];
                        series.Add(rate);
                        polls += rate / PgNames.Length;
                    }
                var heap = GC.GetGCMemoryInfo().HeapSizeBytes / 1048576.0;
                Console.WriteLine(FormattableString.Invariant(
                    $"sample phase={phase} minute={minute} cpu_pct={pct:F2} ui_pct={uiPct:F2} cpu_ms={now - cpu:F0} wall_ms={elapsed:F0} jobs_ms={jobsMs:F0} render_ms={renderMs:F0} layout_ms={layoutMs:F0} layout_passes={passes} layout_items={measured} max_dispatch_ms={longest:F0} writes={writes}"));
                Console.WriteLine(FormattableString.Invariant(
                    $"  memory alloc_mib={(allocated - bytes) / 1048576.0:F1} heap_mib={heap:F1} rss_mib={process.WorkingSet64 / 1048576.0:F1} gc={collections[0] - gcs[0]}/{collections[1] - gcs[1]}/{collections[2] - gcs[2]} threads={process.Threads.Count} fds={Descriptors()} timers={Timer.ActiveCount} ui_timers={UiTimers().Count} pool_items={items - poolItems} pool_threads={ThreadPool.ThreadCount} lock_waits={locks - contention}"));
                Console.WriteLine(FormattableString.Invariant($"  ef commands={ef} ui={ui} opens={opens} ") + string.Join(" ",
                    byDb.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value.Commands}/{p.Value.Opens}")));
                if (pg.Count > 0)
                    Console.WriteLine($"  pg commands={pg.Sum(p => p.Value)} " + string.Join(" ; ",
                        pg.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).Take(8).Select(p => $"{p.Value}× {p.Key}")));
                if (files.Works)
                    Console.WriteLine($"  file_opens total={opened.Sum(p => p.Value)} " + string.Join(" ",
                        opened.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}")));
                if (warnings.Count > 0)
                    Console.WriteLine($"  avalonia_warnings count={warnings.Sum(p => p.Value)} " + string.Join(" ; ",
                        warnings.OrderByDescending(p => p.Value).Take(5).Select(p => $"{p.Value}× {p.Key}")));
                var busy = deltas.Where(p => p.Ms >= 50).OrderByDescending(p => p.Ms).Take(6).ToList();
                if (busy.Count > 0)
                    Console.WriteLine("  busy_threads " + string.Join(" ", busy.Select(p => $"{p.Key}={p.Ms}")));
                threadCpu = threads;
                longest = jobsMs = renderMs = layoutMs = 0;
                cpu = now;
                bytes = allocated;
                gcs = collections;
                poolItems = items;
                contention = locks;
                clock.Restart();
                return (pct, uiPct, polls, files.Works ? opened.Sum(p => p.Value) * 60_000.0 / elapsed : double.NaN);
            }
        }
        finally
        {
            Logger.Sink = layouts.Previous;
            SqliteGate.ClearAllPools();
            NpgsqlConnection.ClearAllPools();
            try { dir.Delete(recursive: true); } catch (IOException) { }
        }
    }

    // Минуты фазы после первой (в первой — еще переход: открытие вида, загрузка); одна минута — она сама.
    private static double Settled(List<double> minutes) => minutes.Skip(1).DefaultIfEmpty(minutes[0]).Average();

    private static int[] Collections() => [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];

    // Открытые дескрипторы процесса (файлы, сокеты): на Linux — /proc/self/fd, иначе -1.
    private static int Descriptors() =>
        OperatingSystem.IsLinux() ? Directory.GetFiles("/proc/self/fd").Length : -1;

    // Текст команды PostgreSQL одной строкой: начало и условие WHERE — у чтений календаря общее
    // начало, различаются они условием.
    private static string Statement(string? sql)
    {
        if (sql is null) return "?";
        var line = string.Join(' ', sql.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        static string Cut(string text, int length) => text.Length <= length ? text : text[..length] + "…";
        var where = line.IndexOf(" WHERE ", StringComparison.Ordinal);
        return where < 0 ? Cut(line, 120) : Cut(line[..where], 60) + " … " + Cut(line[(where + 1)..], 90);
    }

    // Обработчик таймера окна: метод программы; у таймеров Avalonia (DispatcherTimer.Run) — метод,
    // который они вызывают.
    private static string Handler(DispatcherTimer timer)
    {
        var tick = typeof(DispatcherTimer).GetField("Tick", Private)?.GetValue(timer) as Delegate;
        if (tick is null) return "?";
        return string.Join("+", tick.GetInvocationList().Select(d =>
        {
            var inner = d.Method.DeclaringType?.Namespace?.StartsWith("Avalonia", StringComparison.Ordinal) == true
                ? d.Target?.GetType().GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    .Select(f => f.GetValue(d.Target)).OfType<Delegate>().FirstOrDefault()
                : null;
            var m = (inner ?? d).Method;
            var type = m.DeclaringType;
            while (type?.IsNested == true && type.Name.StartsWith('<')) type = type.DeclaringType;
            return $"{type?.Name}.{m.Name}";
        }));
    }

    // Проходы разметки, в которых было что мерить или раскладывать: в покое их почти нет, а
    // элемент, который каждый кадр снова себя меряет, дает проход на каждый кадр. Счет — по
    // сообщению LayoutManager о начале прохода (уровень Information области Layout). Еще —
    // предупреждения Avalonia (ошибки привязок и т.п.): программа пишет их в Trace (LogToTrace),
    // и повторяющееся в покое предупреждение — тоже работа. Остальное уходит в прежний приемник.
    private sealed class LayoutCounter(ILogSink? previous) : ILogSink
    {
        private int _passes, _items;
        private readonly Dictionary<string, int> _warnings = new(StringComparer.Ordinal);
        public ILogSink? Previous { get; } = previous;

        public (int Passes, int Items) Take() => (Interlocked.Exchange(ref _passes, 0), Interlocked.Exchange(ref _items, 0));

        // Предупреждения за минуту: «область: шаблон» и число.
        public List<KeyValuePair<string, int>> TakeWarnings()
        {
            lock (_warnings)
            {
                var all = _warnings.ToList();
                _warnings.Clear();
                return all;
            }
        }

        public bool IsEnabled(LogEventLevel level, string area) =>
            level >= LogEventLevel.Warning || area == LogArea.Layout && level == LogEventLevel.Information
            || Previous?.IsEnabled(level, area) == true;

        public void Log(LogEventLevel level, string area, object? source, string messageTemplate)
        {
            Note(level, area, messageTemplate);
            if (Previous?.IsEnabled(level, area) == true) Previous.Log(level, area, source, messageTemplate);
        }

        public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues)
        {
            if (area == LogArea.Layout && propertyValues is [int measure, int arrange] && measure + arrange > 0)
            {
                Interlocked.Increment(ref _passes);
                Interlocked.Add(ref _items, measure + arrange);
            }
            Note(level, area, messageTemplate);
            if (Previous?.IsEnabled(level, area) == true) Previous.Log(level, area, source, messageTemplate, propertyValues);
        }

        private void Note(LogEventLevel level, string area, string template)
        {
            if (level < LogEventLevel.Warning) return;
            var key = area + ": " + (template.Length <= 80 ? template : template[..80] + "…");
            lock (_warnings) _warnings[key] = _warnings.GetValueOrDefault(key) + 1;
        }
    }

    // Открытия файлов баз SQLite (сама база, журнал, -wal, -shm) любым кодом процесса, и мимо
    // EF: на Linux — inotify на папке стенда, на других ОС счета нет. На Windows открытие файла
    // в сетевой папке — обращения к серверу и проверка антивирусом; в покое их должно быть мало.
    private sealed class FileOpenCounter : IDisposable
    {
        private const uint InOpen = 0x20;
        private const int InNonBlock = 0x800;
        private int _fd = -1;
        private readonly Timer? _drain;
        private readonly byte[] _buffer = new byte[64 * 1024];
        private readonly Dictionary<string, int> _opens = new(StringComparer.Ordinal);

        public FileOpenCounter(string dir)
        {
            if (!OperatingSystem.IsLinux()) return;
            var fd = inotify_init1(InNonBlock);
            if (fd < 0) return;
            if (inotify_add_watch(fd, dir, InOpen) < 0)
            {
                close(fd);
                return;
            }
            _fd = fd;
            // Очередь inotify ограничена (обычно 16 384 события): разбираем ее часто.
            _drain = new Timer(_ => Drain(), null, 250, 250);
        }

        public bool Works => _fd >= 0;

        public List<KeyValuePair<string, int>> Take()
        {
            Drain();
            lock (_opens)
            {
                var all = _opens.ToList();
                _opens.Clear();
                return all;
            }
        }

        // Событие: wd, mask, cookie, len (по 4 байта), затем имя файла длиной len с нулями.
        private void Drain()
        {
            lock (_opens)
            {
                if (_fd < 0) return;
                while (true)
                {
                    var n = (int)read(_fd, _buffer, _buffer.Length);
                    if (n <= 0) return;
                    for (var i = 0; i + 16 <= n;)
                    {
                        var mask = BitConverter.ToUInt32(_buffer, i + 4);
                        var length = BitConverter.ToInt32(_buffer, i + 12);
                        var name = Encoding.UTF8.GetString(_buffer, i + 16, length).TrimEnd('\0');
                        if ((mask & InOpen) != 0 && name.Length > 0) _opens[name] = _opens.GetValueOrDefault(name) + 1;
                        i += 16 + length;
                    }
                }
            }
        }

        public void Dispose()
        {
            _drain?.Dispose();
            // Под замком: запоздавший вызов таймера не прочтет чужой дескриптор с тем же номером.
            lock (_opens)
            {
                if (_fd >= 0) close(_fd);
                _fd = -1;
            }
        }

        [DllImport("libc", SetLastError = true)]
        private static extern int inotify_init1(int flags);

        [DllImport("libc", SetLastError = true)]
        private static extern int inotify_add_watch(int fd, string path, uint mask);

        [DllImport("libc", SetLastError = true)]
        private static extern nint read(int fd, byte[] buffer, nint count);

        [DllImport("libc", SetLastError = true)]
        private static extern int close(int fd);
    }

    // «Клиенты», «Заказы» со связью на «Клиентов» своей базы и датой в календаре, «Задачи».
    private static Filled Fill(DatabaseManager db, string address, bool postgres)
    {
        var repo = db.Constructor;
        var clients = repo.AddCollection(new DbCollection { Name = "Клиенты" }).Id!.Value;
        var phone = repo.AddField(new DbField { CollectionId = clients, Name = "Телефон", FieldType = "text", Position = 1000 }).Id!.Value;
        var balance = repo.AddField(new DbField { CollectionId = clients, Name = "Баланс", FieldType = "number", Position = 2000 }).Id!.Value;
        var clientIds = repo.BulkAddRecords(clients, [phone, balance],
            Enumerable.Range(0, ClientCount).Select(i => new BulkRecordRow(
                string.Create(CultureInfo.InvariantCulture, $"Клиент {i:D4}"),
                [string.Create(CultureInfo.InvariantCulture, $"+7 900 {i:D7}"),
                 (i % 501 * 100).ToString(CultureInfo.InvariantCulture)])),
            ClientCount, CancellationToken.None);

        var orders = repo.AddCollection(new DbCollection { Name = "Заказы" }).Id!.Value;
        var sum = repo.AddField(new DbField { CollectionId = orders, Name = "Сумма", FieldType = "number", Position = 1000 }).Id!.Value;
        var date = repo.AddField(new DbField { CollectionId = orders, Name = "Дата", FieldType = "date", Position = 2000, IsCalStart = true }).Id!.Value;
        var today = DateTime.Today;
        var orderIds = repo.BulkAddRecords(orders, [sum, date],
            Enumerable.Range(0, OrderCount).Select(i =>
            {
                var day = today.AddDays(i % 121 - 60);
                return new BulkRecordRow(string.Create(CultureInfo.InvariantCulture, $"Заказ {i:D5}"),
                    [(i % 997 * 10).ToString(CultureInfo.InvariantCulture),
                     new DateValue(day, day + DateValue.EndOfDay, true).ToStorage()]);
            }),
            OrderCount, CancellationToken.None);
        var relation = repo.AddField(new DbField { CollectionId = orders, Name = "Клиент", FieldType = "relation", Position = 3000 });
        relation.ConfigJson = new RelationConfig(clients, true, "comma", 0).ToConfigJson();
        repo.UpdateField(relation);
        RelationLoadChecks.InsertLinks(address, postgres, relation.Id!.Value, orderIds, i => clientIds[i % ClientCount], 0);

        var tasks = repo.AddCollection(new DbCollection { Name = "Задачи" }).Id!.Value;
        for (var i = 0; i < TaskCount; i++)
        {
            var day = today.AddDays(i % 61 - 30);
            repo.AddTaskRecord(tasks, string.Create(CultureInfo.InvariantCulture, $"Задача {i:D3}"),
                CurrentUser.DisplayName, CurrentUser.DisplayName,
                ConstructorRepository.TaskStatusOptions[i % 3], new DateValue(day, day + DateValue.EndOfDay, true));
        }
        return new(clients, orders, sum, orderIds);
    }
}
