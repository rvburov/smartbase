using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Database.Repositories;
using SmartBase.Utils;
using SmartBase.Views;

namespace SmartBase.Tests.Sections;

// Замер клиентского процесса. Подготовка тестовых файлов и первоначальная миграция
// не входят в замер повторного подключения. Никаких путей к рабочим файлам.
internal static class DatabaseLoadChecks
{
    public static int Run(bool postgres)
    {
        AppBuilder.Configure<SmartBase.App>().UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();
        SQLitePCL.Batteries_V2.Init();
        var dir = Directory.CreateTempSubdirectory("sb-load-");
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
            using var ws = Workspace.Attach(registry, DatabaseManager.Open(primary.Id, primary.Name, main));
            for (int i = 0; i < 8; i++)
            {
                var path = Path.Combine(dir.FullName, $"data{i}.db");
                if (i % 2 == 1) NetworkPath.ForceNetwork(path);
                var entry = registry.Add($"База {i}", path);
                using var db = DatabaseManager.Open(entry.Id, entry.Name, path);
                Seed(db);
            }
            if (postgres)
            {
                var password = Environment.GetEnvironmentVariable("SMARTBASE_BENCH_PG")
                    ?? throw new InvalidOperationException("Для стенда нужен отдельный тестовый сервер.");
                foreach (var name in new[] { "sb_load_a", "sb_load_b" })
                {
                    var info = new PgConnectionInfo("localhost", 5455, name, "postgres", password, "Disable");
                    var entry = registry.AddPostgres(name, info);
                    using var db = DatabaseManager.Open(entry.Id, name, info.ToConnectionString(), "postgres");
                    Seed(db);
                }
            }
            var expected = registry.GetAll().Count;
            using var process = Process.GetCurrentProcess();
            using var counter = new CommandCounter();
            using var subscription = DiagnosticListener.AllListeners.Subscribe(counter);
            var clock = Stopwatch.StartNew();
            var cpu = process.TotalProcessorTime.TotalMilliseconds;
            var bytes = GC.GetTotalAllocatedBytes();
            double longest = 0;
            var window = new MainWindow(ws) { Width = 1280, Height = 800 };
            try
            {
                window.Show();
                while (ws.Mounted.Count != expected && clock.Elapsed.TotalSeconds < 90) Pump();
                if (ws.Mounted.Count != expected) throw new TimeoutException($"Открыто {ws.Mounted.Count} из {expected} баз");
                var mounted = clock.ElapsedMilliseconds;
                while (clock.ElapsedMilliseconds - mounted < 5000) Pump();
                Console.WriteLine($"mounted={expected} mounted_ms={mounted}");
                Report("startup");
                foreach (var phase in new[] { "idle", "steady" })
                {
                    var before = CpuByThread();
                    while (clock.ElapsedMilliseconds < 22000) Pump();
                    Report(phase);
                    foreach (var (id, t) in CpuByThread())
                    {
                        var used = t - before.GetValueOrDefault(id);
                        if (used >= 100) Console.WriteLine($"thread={id} cpu_ms={used}");
                    }
                }
                // Чужие правки: «другой пользователь» раз в 3 с пишет строку журнала в общие базы
                // (record — запись, field — структура), поллер видит ее как правку коллеги. Счет
                // команд по файлам показывает, какие базы программа читает в ответ.
                var sharedPaths = Enumerable.Range(0, 8).Where(i => i % 2 == 1)
                    .Select(i => Path.Combine(dir.FullName, $"data{i}.db")).ToArray();
                var showModule = typeof(MainWindow).GetMethod("ShowModule",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
                var faults = 0;
                foreach (var (phase, targets, module, type) in new (string, string[], string?, string)[]
                {
                    ("remote1_record", [sharedPaths[0]], null, "record"),
                    ("remote4_record", sharedPaths, null, "record"),
                    ("remote4_field", sharedPaths, null, "field"),
                    ("calendar_idle", [], "calendar", "record"),
                    ("calendar_remote4", sharedPaths, null, "record"),
                    ("tasks_idle", [], "tasks", "record"),
                    ("tasks_remote4", sharedPaths, null, "record"),
                })
                {
                    if (module is not null) showModule.Invoke(window, [module]);
                    var before = CpuByThread();
                    long next = 0;
                    var writes = 0;
                    while (clock.ElapsedMilliseconds < 22000)
                    {
                        if (targets.Length > 0 && clock.ElapsedMilliseconds >= next && clock.ElapsedMilliseconds < 19000)
                        {
                            foreach (var path in targets) RemoteWrite(path, type);
                            writes += targets.Length;
                            next += 3000;
                        }
                        Pump();
                    }
                    Console.WriteLine($"phase={phase} remote_writes={writes}");
                    var byDb = Report(phase);
                    // Чужая правка читает только свою базу: при разделе без данных этих баз (фазы без
                    // module) остальные базы почти не читаются — допускаем обновление списка свойств-
                    // связей по сроку (одна-две команды). До правки 23.12.2026 было 7–91 на базу.
                    if (phase.StartsWith("remote", StringComparison.Ordinal) || phase == "tasks_remote4")
                    {
                        var touched = targets.Select(Path.GetFileName).ToHashSet();
                        var extra = byDb.Where(p => p.Key != "app.db" && !touched.Contains(p.Key) && p.Value > 2)
                            .Select(p => $"{p.Key}={p.Value}").ToList();
                        if (extra.Count > 0) faults++;
                        Console.WriteLine(extra.Count == 0 ? $"{phase}_check ok"
                            : $"{phase}_check НЕ ПРОШЛО: читались другие базы {string.Join(" ", extra)}");
                    }
                    foreach (var (id, t) in CpuByThread())
                    {
                        var used = t - before.GetValueOrDefault(id);
                        if (used >= 100) Console.WriteLine($"thread={id} cpu_ms={used}");
                    }
                }
                // Одно изменение при уже открытых задачах. Помимо регулярной сверки правил
                // ожидаем чтение раздела только по измененной базе.
                RemoteWrite(sharedPaths[0], "record");
                ((ChangePoller)typeof(MainWindow).GetField("_changes",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                    .GetValue(window)!).PollNow();
                while (clock.ElapsedMilliseconds < 3500) Pump();
                var single = Report("tasks_remote1");
                var oneDb = Path.GetFileName(sharedPaths[0]);
                var oneOk = single.GetValueOrDefault(oneDb) >= 2 &&
                    single.All(p => p.Key == oneDb || p.Key == "app.db" || p.Value <= 1);
                Console.WriteLine(oneOk ? "tasks_remote1_check ok" : "tasks_remote1_check НЕ ПРОШЛО");
                if (!oneOk) faults++;
                faults += MinimizedPhase(sharedPaths);
                faults += EditorPhase(sharedPaths[0]);
                faults += LinkedPhase(sharedPaths);
                faults += RelationGapPhase(sharedPaths[0]);
                if (ws.Mounted.Count != expected) throw new InvalidOperationException("Потеряно подключение.");
                return faults;
            }
            finally { window.Close(); Dispatcher.UIThread.RunJobs(); }

            // Коллега переименовал коллекцию во время ввода. Повтор не должен снова
            // читать деревья и не должен потеряться из-за последующей своей записи.
            int EditorPhase(string path)
            {
                const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic |
                                                              System.Reflection.BindingFlags.Instance;
                void Wait(int ms)
                {
                    var until = clock.ElapsedMilliseconds + ms;
                    while (clock.ElapsedMilliseconds < until) Pump();
                }
                var db = ws.Mounted.Single(m => m.Path == path);
                var col = db.Constructor.GetAllCollections().First();
                var record = db.Constructor.AddRecord(new DbRecord { CollectionId = col.Id!.Value, Title = "Старая" });
                var module = window.FindControl<Views.ConstructorDb.ConstructorControllerView>("ConstructorModule")!;
                var table = module.FindControl<Views.ConstructorDb.TableView>("TableViewCtrl")!;
                var grid = table.FindControl<Views.ConstructorDb.DrawnGrid.GridPanel>("RecordsGrid")!;
                var title = module.FindControl<Controls.Components.NavbarConstructor>("NavbarConstructor")!
                                  .FindControl<TextBlock>("TitleDisplay")!;
                var tree = window.FindControl<Controls.Components.SidebarTree>("ConstructorSidebar")!;
                var poller = (ChangePoller)typeof(MainWindow).GetField("_changes", flags)!.GetValue(window)!;
                typeof(MainWindow).GetMethod("ShowModule", flags)!.Invoke(window, ["constructor"]);
                typeof(MainWindow).GetField("_currentConstructorDbId", flags)!.SetValue(window, db.DbId);
                module.OpenFrom(db.Constructor, col.Id.Value, col.Name);
                typeof(MainWindow).GetMethod("ApplyConstructorContentVisibility", flags)!.Invoke(window, [true]);
                Wait(2000);
                grid.Rows!.EnsureRange(0, 0);
                Wait(800);
                var row = grid.Rows![0];
                var editing = table.GetType().GetProperty("IsCellEditing")!;
                editing.SetValue(table, true);
                var before = tree.ReadStampOf(db.DbId);
                using (var conn = SqliteGate.NewConnection($"Data Source={path};Pooling=False"))
                {
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "UPDATE db_collections SET Name='Новое имя' WHERE Id=$id";
                    cmd.Parameters.AddWithValue("$id", col.Id.Value);
                    cmd.ExecuteNonQuery();
                }
                RemoteWrite(path, "collection");
                poller.PollNow();
                Wait(1300);
                var once = tree.ReadStampOf(db.DbId);
                Wait(2300);
                window.WindowState = WindowState.Minimized;
                Wait(2400);
                var stable = once > before && tree.ReadStampOf(db.DbId) == once;
                row["__title__"] = "Своё значение";
                editing.SetValue(table, false);
                Wait(1200);
                window.WindowState = WindowState.Normal;
                Wait(3500);
                var saved = db.Constructor.GetRecord(record.Id!.Value, true)?.Title == "Своё значение";
                var ok = stable && saved && title.Text == "Новое имя";
                Console.WriteLine(ok ? "editor_check ok" : $"editor_check НЕ ПРОШЛО: дерево={stable}, запись={saved}, заголовок={title.Text}");
                return ok ? 0 : 1;
            }

            // Пачка чужих правок в четырех базах, и любая из них может показывать данные в открытой
            // таблице: список свойств-связей забыт, поэтому таблица считает связанной каждую базу.
            // При чужих правках отметка таблицы не сравнивается, и до 25.12.2026 таблица
            // перечитывалась по разу на базу пачки. Теперь — один раз, как при правке одной базы.
            int LinkedPhase(string[] shared)
            {
                const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic |
                                                              System.Reflection.BindingFlags.Instance;
                void Wait(int ms)
                {
                    var until = clock.ElapsedMilliseconds + ms;
                    while (clock.ElapsedMilliseconds < until) Pump();
                }
                var db = ws.Mounted.Single(m => m.Path == shared[0]);
                var col = db.Constructor.GetAllCollections().First();
                var module = window.FindControl<Views.ConstructorDb.ConstructorControllerView>("ConstructorModule")!;
                typeof(MainWindow).GetMethod("ShowModule", flags)!.Invoke(window, ["constructor"]);
                typeof(MainWindow).GetField("_currentConstructorDbId", flags)!.SetValue(window, db.DbId);
                module.OpenFrom(db.Constructor, col.Id!.Value, col.Name);
                typeof(MainWindow).GetMethod("ApplyConstructorContentVisibility", flags)!.Invoke(window, [true]);
                var batch = (ChangeBatch)typeof(MainWindow).GetField("_localChanges", flags)!.GetValue(window)!;
                var flush = typeof(MainWindow).GetMethod("FlushLocalChanges", flags)!;
                var file = Path.GetFileName(shared[0]);
                int Reads(string phase, string[] paths)
                {
                    Wait(1500);
                    Report(phase + "_before");
                    ConstructorRepository.ForgetRelationCatalog();
                    var stamp = ChangeBus.Now();
                    foreach (var path in paths)
                        batch.Add(path, [new ChangeBus.Change("update", "record", null)], stamp, remote: true);
                    flush.Invoke(window, null);
                    Wait(1500);
                    return Report(phase).GetValueOrDefault(file);
                }
                var one = Reads("linked_remote1", [shared[0]]);
                var four = Reads("linked_remote4", shared);
                var ok = one > 0 && four <= one + 2;
                Console.WriteLine(ok ? $"linked_check ok: одна база={one}, четыре={four}"
                    : $"linked_check НЕ ПРОШЛО: чтений таблицы при одной базе={one}, при четырех={four}");
                return ok ? 0 : 1;
            }

            // Пауза широких пересчетов автосвязей по чужим правкам (5 с) не задерживает проход после
            // подключения базы: он начинается через 0,25 с, а не после остатка паузы.
            int RelationGapPhase(string path)
            {
                const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic |
                                                              System.Reflection.BindingFlags.Instance;
                void Wait(int ms)
                {
                    var until = clock.ElapsedMilliseconds + ms;
                    while (clock.ElapsedMilliseconds < until) Pump();
                }
                var type = typeof(MainWindow);
                var running = type.GetField("_relationChangesRunning", flags)!;
                var all = type.GetField("_relationRefreshAll", flags)!;
                var pending = (System.Collections.ICollection)type.GetField("_relationChanges", flags)!.GetValue(window)!;
                bool Idle() => running.GetValue(window) is false && all.GetValue(window) is false && pending.Count == 0;
                var deadline = clock.ElapsedMilliseconds + 10000;
                while (!Idle() && clock.ElapsedMilliseconds < deadline) Pump();
                var db = ws.Mounted.Single(m => m.Path == path);
                // Только что прошел широкий пересчет: следующий ждет паузу.
                type.GetField("_lastRemotePass", flags)!.SetValue(window, Environment.TickCount64);
                type.GetMethod("QueueRelationChange", flags)!.Invoke(window,
                    [new RelationDataChange(db.Constructor.DbPath, RelationDbResolver.DbIdFor(db.Constructor),
                                            RelationDataChange.AnyCollection)]);
                Wait(600);
                var held = pending.Count == 1 && running.GetValue(window) is false;
                type.GetMethod("QueueAllRelationRefreshes", flags)!.Invoke(window, [false]);
                Wait(700);
                var started = all.GetValue(window) is false;
                var ok = held && started;
                Console.WriteLine(ok ? "relation_gap_check ok"
                    : $"relation_gap_check НЕ ПРОШЛО: пауза шла={held}, проход начался={started}");
                return ok ? 0 : 1;
            }

            // Свернутое окно копит чужие правки и применяет их одним обновлением при возврате:
            // пока свернуто, боковые панели не перечитывают общие базы, после возврата — перечитывают.
            int MinimizedPhase(string[] shared)
            {
                var ids = shared.Select(p => ws.Mounted.Single(m => m.Path == p).DbId).ToArray();
                var trees = new[] { "CalendarSidebar", "TasksSidebar", "ConstructorSidebar" }
                    .Select(n => window.FindControl<SmartBase.Controls.Components.SidebarTree>(n)!).ToArray();
                long[] Stamps() => trees.SelectMany(t => ids.Select(t.ReadStampOf)).ToArray();
                window.WindowState = WindowState.Minimized;
                Pump();
                var before = Stamps();
                var phaseCpu = CpuByThread();
                long next = 0;
                var writes = 0;
                while (clock.ElapsedMilliseconds < 22000)
                {
                    if (clock.ElapsedMilliseconds >= next && clock.ElapsedMilliseconds < 19000)
                    {
                        foreach (var path in shared) RemoteWrite(path, "field");
                        writes += shared.Length;
                        next += 3000;
                    }
                    Pump();
                }
                var held = typeof(MainWindow).GetField("_flushOnShow",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(window) is true;
                var quiet = Stamps().SequenceEqual(before);
                Console.WriteLine($"phase=minimized_remote4_field remote_writes={writes}");
                Report("minimized_remote4_field");
                foreach (var (id, t) in CpuByThread())
                {
                    var used = t - phaseCpu.GetValueOrDefault(id);
                    if (used >= 100) Console.WriteLine($"thread={id} cpu_ms={used}");
                }
                window.WindowState = WindowState.Normal;
                while (clock.ElapsedMilliseconds < 3000) Pump();
                var caught = Stamps().Zip(before).All(p => p.First > p.Second);
                Report("restored");
                var ok = held && quiet && caught;
                Console.WriteLine(ok ? "minimized_check ok"
                    : $"minimized_check НЕ ПРОШЛО: накоплено={held} тихо={quiet} догнало={caught}");
                return ok ? 0 : 1;
            }

            void Pump()
            {
                var t = Stopwatch.GetTimestamp();
                // Без своего цикла сообщений таймеры окна (пауза копилки 300 мс, проход связей)
                // поднимаются, только когда в очередь что-то приходит, — и задание раньше таймера
                // успевает его перезапустить. Пустое задание на каждом шаге дает им сработать
                // вовремя, как в приложении.
                Dispatcher.UIThread.Post(static () => { }, DispatcherPriority.Background);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                longest = Math.Max(longest, Stopwatch.GetElapsedTime(t).TotalMilliseconds);
                Thread.Sleep(16);
            }

            // Отдает число команд по файлам за фазу.
            Dictionary<string, int> Report(string phase)
            {
                Dictionary<string, int> snapshot;
                process.Refresh();
                var elapsed = clock.Elapsed.TotalMilliseconds;
                var now = process.TotalProcessorTime.TotalMilliseconds;
                var allocated = GC.GetTotalAllocatedBytes();
                Console.WriteLine(FormattableString.Invariant(
                    $"{phase} wall_ms={elapsed:F0} cpu_ms={now - cpu:F0} cpu_core_pct={(now - cpu) * 100 / elapsed:F2} alloc_mib={(allocated - bytes) / 1048576.0:F1} rss_mib={process.WorkingSet64 / 1048576.0:F1} peak_mib={process.PeakWorkingSet64 / 1048576.0:F1} threads={process.Threads.Count} ef={Interlocked.Exchange(ref counter.Total, 0)} ui_ef={Interlocked.Exchange(ref counter.Ui, 0)} ef_opens={Interlocked.Exchange(ref counter.Opens, 0)} max_dispatch_ms={longest:F0}"));
                lock (counter.ByDb)
                {
                    Console.WriteLine("  per_db " + string.Join(" ", counter.ByDb.OrderBy(p => p.Key)
                        .Select(p => $"{p.Key}={p.Value.Commands}/{p.Value.Opens}")));
                    var commands = counter.ByDb.ToDictionary(p => p.Key, p => p.Value.Commands);
                    counter.ByDb.Clear();
                    snapshot = commands;
                }
                longest = 0;
                cpu = now;
                bytes = allocated;
                clock.Restart();
                return snapshot;
            }
        }
        finally
        {
            SqliteGate.ClearAllPools();
            try { dir.Delete(recursive: true); } catch (IOException) { }
        }
    }

    // Только диагностика самого стенда. На остальных ОС доступны замеры процесса выше.
    internal static Dictionary<string, long> CpuByThread()
    {
        var times = new Dictionary<string, long>();
        if (!OperatingSystem.IsLinux()) return times;
        using var process = Process.GetCurrentProcess();
        foreach (ProcessThread thread in process.Threads)
        {
            try
            {
                var name = File.ReadAllText($"/proc/self/task/{thread.Id}/comm").Trim();
                times[$"{name}-{thread.Id}"] = (long)thread.TotalProcessorTime.TotalMilliseconds;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Короткая фоновая работа уже завершилась.
            }
        }
        return times;
    }

    internal static void Seed(DatabaseManager db)
    {
        if (db.Constructor.GetAllCollections().Count > 0) return;
        for (var i = 0; i < 4; i++)
            db.Constructor.AddCollection(new DbCollection { Name = $"Коллекция {i}" });
    }

    // Чужая правка — строка журнала с другим UserKey, мимо EF и шины своих изменений.
    internal static void RemoteWrite(string path, string targetType, string collection = "Коллекция 0")
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout=5000; INSERT INTO \"change_log\" (\"Ts\", \"UserKey\", \"UserName\", \"Action\", \"TargetType\", \"TargetName\", \"CollectionName\") " +
                          "VALUES ($ts, 'bench-remote-user', 'Коллега', 'update', $type, 'Запись', $collection);";
        cmd.Parameters.AddWithValue("$ts", DateTime.UtcNow.ToString("o"));
        cmd.Parameters.AddWithValue("$type", targetType);
        cmd.Parameters.AddWithValue("$collection", collection);
        cmd.ExecuteNonQuery();
    }

    // Команды и открытия подключений EF по базам: SQLite — имя файла, PostgreSQL — «pg:» и имя
    // базы (адрес сервера у всех баз одного сервера общий).
    internal sealed class CommandCounter : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly List<IDisposable> _listeners = [];
        public int Total, Ui, Opens;
        public readonly Dictionary<string, (int Commands, int Opens)> ByDb = [];
        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "Microsoft.EntityFrameworkCore")
                _listeners.Add(value.Subscribe(this, name => name == RelationalEventId.CommandExecuting.Name
                                                          || name == RelationalEventId.ConnectionOpening.Name));
        }
        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Key == RelationalEventId.ConnectionOpening.Name)
            {
                Interlocked.Increment(ref Opens);
                if (value.Value is ConnectionEventData c) Note(c.Connection, open: true);
                return;
            }
            Interlocked.Increment(ref Total);
            if (Dispatcher.UIThread.CheckAccess()) Interlocked.Increment(ref Ui);
            if (value.Value is CommandEventData e) Note(e.Command.Connection, open: false);
        }
        private void Note(System.Data.Common.DbConnection? connection, bool open)
        {
            var key = connection is Npgsql.NpgsqlConnection pg ? "pg:" + pg.Database
                : string.IsNullOrEmpty(connection?.DataSource) ? "?" : Path.GetFileName(connection.DataSource);
            lock (ByDb)
            {
                var (commands, opens) = ByDb.GetValueOrDefault(key);
                ByDb[key] = open ? (commands, opens + 1) : (commands + 1, opens);
            }
        }
        public void OnError(Exception error) { }
        public void OnCompleted() { }
        public void Dispose() { foreach (var item in _listeners) item.Dispose(); }
    }
}
