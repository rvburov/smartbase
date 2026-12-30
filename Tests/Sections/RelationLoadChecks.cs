using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Database.Repositories;
using SmartBase.Utils;
using SmartBase.Views;

namespace SmartBase.Tests.Sections;

// Цена связи с другой базой против связи внутри одной базы. Данные и правки коллеги одни и те же,
// разница только в том, куда ведет свойство «Клиент» коллекции «Заказы»: --layout local — на
// «Клиенты» той же базы, cross — на «Клиенты» базы «Клиенты», none — свойства-связи нет вовсе
// (точка отсчета; фаз автосвязи у него нет). Коллекция «Клиенты» с теми же
// записями есть в обеих базах при любом варианте, поэтому объем баз одинаковый. Варианты
// сравнивать отдельными процессами: прогрев JIT и статические кеши общие на процесс.
// --test-pg — «Заказы» и «Клиенты» на PostgreSQL (sb_rel_orders и sb_rel_clients на
// localhost:5455, роль postgres, пароль в SMARTBASE_BENCH_PG; базы создать заранее пустыми на
// одноразовом сервере), без него — файлы SQLite в сетевом режиме. Еще шесть прочих баз SQLite
// (три в сетевом режиме) и основная, как у пользователя с многими базами. Число команд EF и
// открытий подключений — по каждой базе за фазу; у сетевой SQLite каждое открытие — это открытие
// файла по сети.
internal static class RelationLoadChecks
{
    private const int OrderCount = 20_000;
    private const int ClientCount = 2_000;
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

    private sealed record Side(int Collection, int Code, List<int> Ids);
    private sealed record Seeded(int Orders, int OrderCode, int Relation, Side LocalClients, Side RemoteClients,
                                 List<int> OrderIds, int ClientsLinkId);
    // Куда коллега пишет строку журнала: путь SQLite или строка подключения PostgreSQL.
    internal sealed record Target(string Address, bool Postgres, string Collection);

    public static int Run(string layout, bool postgres)
    {
        if (layout is not ("none" or "local" or "cross"))
            throw new ArgumentException("--layout: none, local или cross");
        var cross = layout == "cross";
        var linked = layout != "none";
        var engine = postgres ? "pg" : "sqlite";
        AppBuilder.Configure<SmartBase.App>().UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();
        SQLitePCL.Batteries_V2.Init();
        var dir = Directory.CreateTempSubdirectory("sb-rel-");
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

            var others = new List<string>();
            for (var i = 0; i < 6; i++)
            {
                var path = Path.Combine(dir.FullName, $"other{i}.db");
                if (i % 2 == 1) NetworkPath.ForceNetwork(path);
                var entry = registry.Add($"Прочая {i}", path);
                using var db = DatabaseManager.Open(entry.Id, entry.Name, path);
                DatabaseLoadChecks.Seed(db);
                others.Add(path);
            }

            var seedClock = Stopwatch.StartNew();
            string ordersAddress, clientsAddress, ordersKey, clientsKey;
            Seeded seeded;
            if (postgres)
            {
                var password = Environment.GetEnvironmentVariable("SMARTBASE_BENCH_PG")
                    ?? throw new InvalidOperationException("Для стенда нужен отдельный тестовый сервер.");
                PgConnectionInfo Info(string name) => new("localhost", 5455, name, "postgres", password, "Disable");
                var ordersInfo = Info("sb_rel_orders");
                var clientsInfo = Info("sb_rel_clients");
                ordersAddress = ordersInfo.ToConnectionString();
                clientsAddress = clientsInfo.ToConnectionString();
                DesktopChecks.RequireEmptyPostgres(ordersAddress);
                DesktopChecks.RequireEmptyPostgres(clientsAddress);
                var ordersEntry = registry.AddPostgres("Заказы", ordersInfo);
                var clientsEntry = registry.AddPostgres("Клиенты", clientsInfo);
                using var ordersDb = DatabaseManager.Open(ordersEntry.Id, "Заказы", ordersAddress, "postgres");
                using var clientsDb = DatabaseManager.Open(clientsEntry.Id, "Клиенты", clientsAddress, "postgres");
                seeded = Fill(ordersDb, clientsDb, cross, linked, ordersAddress, postgres: true);
                (ordersKey, clientsKey) = ("pg:sb_rel_orders", "pg:sb_rel_clients");
            }
            else
            {
                ordersAddress = Path.Combine(dir.FullName, "orders.db");
                clientsAddress = Path.Combine(dir.FullName, "clients.db");
                NetworkPath.ForceNetwork(ordersAddress);
                NetworkPath.ForceNetwork(clientsAddress);
                var ordersEntry = registry.Add("Заказы", ordersAddress);
                var clientsEntry = registry.Add("Клиенты", clientsAddress);
                using var ordersDb = DatabaseManager.Open(ordersEntry.Id, "Заказы", ordersAddress);
                using var clientsDb = DatabaseManager.Open(clientsEntry.Id, "Клиенты", clientsAddress);
                seeded = Fill(ordersDb, clientsDb, cross, linked, ordersAddress, postgres: false);
                (ordersKey, clientsKey) = ("orders.db", "clients.db");
            }
            Console.WriteLine($"engine={engine} layout={layout} orders={OrderCount} clients={ClientCount} seed_ms={seedClock.ElapsedMilliseconds}");

            var ordersTarget = new Target(ordersAddress, postgres, "Заказы");
            var clientsTarget = cross ? new Target(clientsAddress, postgres, "Клиенты") : new Target(ordersAddress, postgres, "Клиенты");
            var otherTargets = others.Take(4).Select(p => new Target(p, false, "Коллекция 0")).ToArray();

            var expected = registry.GetAll().Count;
            using var process = Process.GetCurrentProcess();
            using var counter = new DatabaseLoadChecks.CommandCounter();
            using var subscription = DiagnosticListener.AllListeners.Subscribe(counter);
            var clock = Stopwatch.StartNew();
            var cpu = process.TotalProcessorTime.TotalMilliseconds;
            var bytes = GC.GetTotalAllocatedBytes();
            double longest = 0;
            var faults = 0;
            var window = new MainWindow(ws) { Width = 1280, Height = 800 };
            try
            {
                window.Show();
                while (ws.Mounted.Count != expected && clock.Elapsed.TotalSeconds < 120) Pump();
                if (ws.Mounted.Count != expected) throw new TimeoutException($"Открыто {ws.Mounted.Count} из {expected} баз");
                Console.WriteLine($"mounted={expected} mounted_ms={clock.ElapsedMilliseconds}");
                Wait(8000);
                Report("startup");
                Phase("settle", 10000);

                var ordersDb = ws.Mounted.Single(m => m.Name == "Заказы");
                var clientsDb = ws.Mounted.Single(m => m.Name == "Клиенты");
                var module = window.FindControl<Views.ConstructorDb.ConstructorControllerView>("ConstructorModule")!;
                var showModule = typeof(MainWindow).GetMethod("ShowModule", Private)!;
                var current = typeof(MainWindow).GetField("_currentConstructorDbId", Private)!;
                var visibility = typeof(MainWindow).GetMethod("ApplyConstructorContentVisibility", Private)!;
                var openPanel = typeof(MainWindow).GetMethods(Private)
                    .Single(m => m.Name == "OpenRecordPanel" && m.GetParameters().Length == 2);
                var closePanel = typeof(MainWindow).GetMethods(Private)
                    .Single(m => m.Name == "CloseRecordPanel" && m.GetParameters().Length == 0);
                void OpenTable(DatabaseManager db, int collection, string name)
                {
                    current.SetValue(window, db.DbId);
                    module.OpenFrom(db.Constructor, collection, name);
                    visibility.Invoke(window, [true]);
                }

                // Первый показ раздела строит его боковую панель по всем базам — отдельной фазой,
                // чтобы открытия таблиц ниже мерили только таблицу.
                showModule.Invoke(window, ["constructor"]);
                Phase("constructor_show", 5000);

                // Таблица «Заказы» открыта: подписи связи читаются из базы цели.
                OpenTable(ordersDb, seeded.Orders, "Заказы");
                var open = Phase("orders_open", 6000);
                if (linked)
                {
                    var labels = cross ? open.GetValueOrDefault(clientsKey).Commands : open.GetValueOrDefault(ordersKey).Commands;
                    Check("labels_check", labels > 0, $"чтений базы цели при открытии таблицы {labels}");
                }
                Phase("orders_edit_clients", 16000, clientsTarget);
                Phase("orders_edit_orders", 16000, ordersTarget);
                var quiet = Phase("orders_edit_other4", 16000, otherTargets);
                Check("other_check", quiet.GetValueOrDefault(ordersKey).Commands <= 2 && quiet.GetValueOrDefault(clientsKey).Commands <= 2,
                    $"правки прочих баз читали «Заказы» {quiet.GetValueOrDefault(ordersKey).Commands}, «Клиенты» {quiet.GetValueOrDefault(clientsKey).Commands}");

                // Таблица «Клиенты» открыта (цель связи), коллега правит «Заказы».
                if (cross) OpenTable(clientsDb, seeded.RemoteClients.Collection, "Клиенты");
                else OpenTable(ordersDb, seeded.LocalClients.Collection, "Клиенты");
                Phase("clients_open", 6000);
                Phase("clients_edit_orders", 16000, ordersTarget);

                // Страница записи: заказ (чип связи) и клиент (блок «Ссылаются на эту запись»).
                OpenTable(ordersDb, seeded.Orders, "Заказы");
                Phase("orders_reopen", 6000);
                openPanel.Invoke(window, [0, seeded.OrderIds[0]]);
                Phase("page_order_open", 5000);
                Phase("page_order_edit_other4", 16000, otherTargets);
                if (cross) openPanel.Invoke(window, [seeded.ClientsLinkId, seeded.RemoteClients.Ids[0]]);
                else openPanel.Invoke(window, [0, seeded.LocalClients.Ids[0]]);
                Phase("page_client_open", 5000);
                Phase("page_client_edit_orders", 16000, ordersTarget);
                closePanel.Invoke(window, null);

                if (!linked)
                {
                    if (ws.Mounted.Count != expected) throw new InvalidOperationException("Потеряно подключение.");
                    return faults;
                }

                // Автосвязь «Код клиента» → «Код»: правка коллеги в базе правила пересчитывает подбор.
                var repo = ordersDb.Constructor;
                var field = repo.GetFields(seeded.Orders).Single(f => f.Id == seeded.Relation);
                var target = cross ? seeded.RemoteClients : seeded.LocalClients;
                field.ConfigJson = (RelationConfig.FromConfig(field.ConfigJson)! with
                {
                    Auto = new RelationAutoRule(seeded.OrderCode.ToString(CultureInfo.InvariantCulture),
                                                target.Code.ToString(CultureInfo.InvariantCulture)),
                }).ToConfigJson();
                var preview = repo.PreviewAutoRelation(field);
                Check("auto_check", preview.CanApply && preview.Added == 0 && preview.Removed == 0,
                    $"подбор: можно={preview.CanApply}, добавить={preview.Added}, убрать={preview.Removed}");
                if (preview.CanApply) repo.SaveAutoRelationField(field, preview);
                Phase("auto_enable", 10000);
                Phase("auto_edit_clients", 16000, clientsTarget);
                Phase("auto_edit_orders", 16000, ordersTarget);
                Phase("auto_edit_other4", 16000, otherTargets);
                // Теперь меняется само значение. Через независимое подключение,
                // без шины собственных изменений. Ждем результат в таблице ребер.
                var poller = (ChangePoller)typeof(MainWindow).GetField("_changes", Private)!.GetValue(window)!;
                void Edit(string phase, bool client, string before, string after, int match)
                {
                    if (client)
                        ChangeCode(clientsTarget, target.Collection, target.Code, target.Ids[0], before, after);
                    else
                        ChangeCode(ordersTarget, seeded.Orders, seeded.OrderCode, seeded.OrderIds[0], before, after);
                    poller.PollNow();
                    bool Matches(int order, int index)
                    {
                        var links = repo.GetLinkEdges(seeded.Relation, seeded.OrderIds[order]);
                        return index < 0 ? links.Count == 0 :
                            links.Count == 1 && links[0] == (target.Ids[index], cross ? seeded.ClientsLinkId : 0);
                    }
                    // Не опрашиваем базу в каждом кадре. В стоимость входят один
                    // вызов поллера и ожидание очереди, до 100 мс на обнаружение.
                    while (clock.Elapsed.TotalSeconds < 45 && !Matches(0, match)) Wait(100);
                    Report(phase);
                    // Одно независимое чтение после замера. Проверяем также,
                    // что правка не затронула ни один из остальных заказов.
                    using var verify = new AppDbContext(ordersTarget.Address);
                    var edges = verify.DbRecordLinks.AsNoTracking().Where(l => l.FieldId == seeded.Relation)
                        .Select(l => new { l.FromRecordId, l.ToRecordId, l.TargetDbId }).ToList()
                        .ToLookup(l => l.FromRecordId);
                    var incorrect = Enumerable.Range(0, OrderCount).Count(i =>
                    {
                        var index = i == 0 || client && i % ClientCount == 0 ? match : i % ClientCount;
                        var actual = edges[seeded.OrderIds[i]].ToList();
                        return index < 0 ? actual.Count != 0 : actual.Count != 1 ||
                            actual[0].ToRecordId != target.Ids[index] ||
                            actual[0].TargetDbId != (cross ? seeded.ClientsLinkId : 0);
                    });
                    var expectedEdges = OrderCount - (match < 0 ? OrderCount / ClientCount : 0);
                    Check(phase, incorrect == 0 && edges.Count == expectedEdges,
                        $"проверено {OrderCount} заказов, неверных {incorrect}, записей со связями {edges.Count}");
                    Report(phase + "_check");
                }
                Edit("order_changed", false, "K0000", "K0001", 1);
                Edit("order_restored", false, "K0001", "K0000", 0);
                Edit("client_changed", true, "K0000", "Временно", -1);
                Edit("client_restored", true, "Временно", "K0000", 0);
                if (ws.Mounted.Count != expected) throw new InvalidOperationException("Потеряно подключение.");
                return faults;
            }
            finally { window.Close(); Dispatcher.UIThread.RunJobs(); }

            void Check(string name, bool ok, string detail)
            {
                if (!ok) faults++;
                Console.WriteLine(ok ? $"{name} ok: {detail}" : $"{name} НЕ ПРОШЛО: {detail}");
            }

            void Wait(int ms)
            {
                var until = clock.ElapsedMilliseconds + ms;
                while (clock.ElapsedMilliseconds < until) Pump();
            }

            // Фаза от прошлого отчета: коллега раз в 3 с пишет по строке журнала в каждую цель,
            // последние 4 с — без правок, чтобы обновление успело пройти.
            Dictionary<string, (int Commands, int Opens)> Phase(string name, int ms, params Target[] writes)
            {
                long next = 0;
                var count = 0;
                while (clock.ElapsedMilliseconds < ms)
                {
                    if (writes.Length > 0 && clock.ElapsedMilliseconds >= next && clock.ElapsedMilliseconds < ms - 4000)
                    {
                        foreach (var write in writes) Colleague(write);
                        count += writes.Length;
                        next += 3000;
                    }
                    Pump();
                }
                Console.WriteLine($"phase={name} remote_writes={count}");
                return Report(name);
            }

            void Pump()
            {
                var t = Stopwatch.GetTimestamp();
                // Таймеры окна срабатывают вовремя (см. DatabaseLoadChecks.Pump), кадр — как у
                // программы: сетка дочитывает видимые строки, когда рисует их.
                Dispatcher.UIThread.Post(static () => { }, DispatcherPriority.Background);
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                longest = Math.Max(longest, Stopwatch.GetElapsedTime(t).TotalMilliseconds);
                Thread.Sleep(16);
            }

            Dictionary<string, (int Commands, int Opens)> Report(string phase)
            {
                process.Refresh();
                var elapsed = clock.Elapsed.TotalMilliseconds;
                var now = process.TotalProcessorTime.TotalMilliseconds;
                var allocated = GC.GetTotalAllocatedBytes();
                var ef = Interlocked.Exchange(ref counter.Total, 0);
                var ui = Interlocked.Exchange(ref counter.Ui, 0);
                var opens = Interlocked.Exchange(ref counter.Opens, 0);
                Dictionary<string, (int Commands, int Opens)> byDb;
                lock (counter.ByDb)
                {
                    byDb = new(counter.ByDb);
                    counter.ByDb.Clear();
                }
                string Sum(Func<string, bool> which)
                {
                    var picked = byDb.Where(p => which(p.Key)).ToList();
                    return $"{picked.Sum(p => p.Value.Commands)}/{picked.Sum(p => p.Value.Opens)}";
                }
                var pct = (now - cpu) * 100 / elapsed;
                var ordersSum = Sum(k => k == ordersKey);
                var clientsSum = Sum(k => k == clientsKey);
                var othersSum = Sum(k => k.StartsWith("other", StringComparison.Ordinal));
                var mainSum = Sum(k => k == "main.db");
                var appSum = Sum(k => k == "app.db");
                Console.WriteLine(FormattableString.Invariant(
                    $"{phase} wall_ms={elapsed:F0} cpu_ms={now - cpu:F0} cpu_core_pct={pct:F2} alloc_mib={(allocated - bytes) / 1048576.0:F1} rss_mib={process.WorkingSet64 / 1048576.0:F1} ef={ef} ui_ef={ui} ef_opens={opens} max_dispatch_ms={longest:F0}"));
                Console.WriteLine("  per_db " + string.Join(" ", byDb.OrderBy(p => p.Key, StringComparer.Ordinal)
                    .Select(p => $"{p.Key}={p.Value.Commands}/{p.Value.Opens}")));
                Console.WriteLine(FormattableString.Invariant(
                    $"summary engine={engine} layout={layout} phase={phase} cpu_pct={pct:F2} cpu_ms={now - cpu:F0} wall_ms={elapsed:F0} alloc_mib={(allocated - bytes) / 1048576.0:F1} ef={ef} opens={opens} orders={ordersSum} clients={clientsSum} others={othersSum} main={mainSum} app={appSum}"));
                longest = 0;
                cpu = now;
                bytes = allocated;
                clock.Restart();
                return byDb;
            }
        }
        finally
        {
            SqliteGate.ClearAllPools();
            NpgsqlConnection.ClearAllPools();
            try { dir.Delete(recursive: true); } catch (IOException) { }
        }
    }

    // «Клиенты» в обеих базах, «Заказы» со свойством «Клиент» — на «Клиенты» своей базы (local)
    // или базы «Клиенты» (cross), без него (none). Заказ i ссылается на клиента i % ClientCount, его
    // «Код клиента» совпадает с «Кодом» этого клиента — автосвязь потом ничего не меняет.
    private static Seeded Fill(DatabaseManager ordersDb, DatabaseManager clientsDb, bool cross, bool linked,
                               string ordersAddress, bool postgres)
    {
        var orders = ordersDb.Constructor;
        var clients = clientsDb.Constructor;
        Side AddClients(ConstructorRepository repo)
        {
            var collection = repo.AddCollection(new DbCollection { Name = "Клиенты" }).Id!.Value;
            var code = repo.AddField(new DbField { CollectionId = collection, Name = "Код", FieldType = "text", Position = 1000 }).Id!.Value;
            var ids = repo.BulkAddRecords(collection, [code],
                Enumerable.Range(0, ClientCount).Select(i => new BulkRecordRow(
                    string.Create(CultureInfo.InvariantCulture, $"Клиент {i:D4}"),
                    [string.Create(CultureInfo.InvariantCulture, $"K{i:D4}")])),
                ClientCount, CancellationToken.None);
            return new(collection, code, ids);
        }
        var local = AddClients(orders);
        var remote = AddClients(clients);
        var collection = orders.AddCollection(new DbCollection { Name = "Заказы" }).Id!.Value;
        var key = orders.AddField(new DbField { CollectionId = collection, Name = "Код клиента", FieldType = "text", Position = 1000 }).Id!.Value;
        var sum = orders.AddField(new DbField { CollectionId = collection, Name = "Сумма", FieldType = "number", Position = 2000 }).Id!.Value;
        var orderIds = orders.BulkAddRecords(collection, [key, sum],
            Enumerable.Range(0, OrderCount).Select(i => new BulkRecordRow(
                string.Create(CultureInfo.InvariantCulture, $"Заказ {i:D5}"),
                [string.Create(CultureInfo.InvariantCulture, $"K{i % ClientCount:D4}"),
                 (i % 997 * 10).ToString(CultureInfo.InvariantCulture)])),
            OrderCount, CancellationToken.None);
        if (!linked) return new(collection, key, 0, local, remote, orderIds, clients.RelationBaseId);

        var relation = orders.AddField(new DbField { CollectionId = collection, Name = "Клиент", FieldType = "relation", Position = 3000 });
        var target = cross ? remote : local;
        var targetDb = cross ? clients.RelationBaseId : 0;
        // Окна еще нет: цель связи в другой базе находит резолвер на время заливки.
        using (RelationDbResolver.UseScopedResolver(id => id == clients.RelationBaseId ? clients : id == orders.RelationBaseId ? orders : null))
        {
            relation.ConfigJson = new RelationConfig(target.Collection, true, "comma", targetDb).ToConfigJson();
            orders.UpdateField(relation);
        }
        // Ребра — одной транзакцией: SetLinks на каждый заказ — 20 000 транзакций.
        InsertLinks(ordersAddress, postgres, relation.Id!.Value, orderIds, i => target.Ids[i % ClientCount], targetDb);
        return new(collection, key, relation.Id.Value, local, remote, orderIds, clients.RelationBaseId);
    }

    internal static void InsertLinks(string address, bool postgres, int field, IReadOnlyList<int> from,
                                    Func<int, int> to, int targetDb)
    {
        using DbConnection connection = postgres
            ? new NpgsqlConnection(address)
            : SqliteGate.NewConnection($"Data Source={address};Pooling=False");
        connection.Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = postgres
            ? "INSERT INTO db_record_links (fieldid, fromrecordid, torecordid, targetdbid, position) VALUES (@f, @a, @b, @t, 1000)"
            : "INSERT INTO db_record_links (FieldId, FromRecordId, ToRecordId, TargetDbId, Position) VALUES (@f, @a, @b, @t, 1000)";
        DbParameter Add(string name, int value)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
            return parameter;
        }
        Add("@f", field);
        Add("@t", targetDb);
        var source = Add("@a", 0);
        var end = Add("@b", 0);
        for (var i = 0; i < from.Count; i++)
        {
            source.Value = from[i];
            end.Value = to(i);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private static void ChangeCode(Target target, int collection, int field, int row, string before, string after)
    {
        using var context = new AppDbContext(target.Address);
        var sql = context.Database;
        using var transaction = sql.BeginTransaction();
        if (sql.ExecuteSql($"""
            UPDATE db_field_values SET value = {after}
            WHERE recordid = {row} AND fieldid = {field} AND value = {before}
            """) != 1) throw new InvalidOperationException("Чужая правка не выполнена");
        // Тот же стенд запускается и с библиотекой 3.0.3. Там области в журнале нет.
        var scoped = context.Model.FindEntityType(typeof(SmartBase.Database.Entities.ChangeLogEntity))?.FindProperty("ScopeJson") is not null;
        var scope = System.Text.Json.JsonSerializer.Serialize(new
        {
            Collection = collection, Field = field, Rows = new[] { row }, Writer = 1L,
        });
        var now = DateTime.UtcNow.ToString("o");
        FormattableString log = scoped
            ? (FormattableString)$"""
                INSERT INTO change_log (ts,userkey,username,action,targettype,targetname,collectionname,scopejson)
                VALUES ({now},'bench-remote-user','Коллега','update','record','Запись',{target.Collection},{scope})
                """
            : $"""
                INSERT INTO change_log (ts,userkey,username,action,targettype,targetname,collectionname)
                VALUES ({now},'bench-remote-user','Коллега','update','record','Запись',{target.Collection})
                """;
        sql.ExecuteSql(log);
        transaction.Commit();
    }

    // Чужая правка — строка журнала с другим UserKey, мимо EF и шины своих изменений.
    internal static void Colleague(Target target)
    {
        if (!target.Postgres)
        {
            DatabaseLoadChecks.RemoteWrite(target.Address, "record", target.Collection);
            return;
        }
        using var connection = new NpgsqlConnection(target.Address);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO change_log (ts, userkey, username, action, targettype, targetname, collectionname) " +
                              "VALUES (@ts, 'bench-remote-user', 'Коллега', 'update', 'record', 'Запись', @collection)";
        command.Parameters.AddWithValue("@ts", DateTime.UtcNow.ToString("o"));
        command.Parameters.AddWithValue("@collection", target.Collection);
        command.ExecuteNonQuery();
    }
}
