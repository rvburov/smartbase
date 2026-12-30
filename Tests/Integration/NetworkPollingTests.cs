using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using SmartBase.Database;

namespace SmartBase.Tests.Integration;

public sealed class NetworkPollingTests
{
    [Fact]
    public void A_relation_preview_verifies_the_identity_of_the_network_file()
    {
        using var test = new TempDatabase();
        var col = SampleData.AddCollection(test.Constructor, "Проверка").Id!.Value;
        var id = SampleData.AddRecord(test.Constructor, col, "Строка").Id!.Value;
        var expected = test.LinkId;
        Assert.True(expected > 0);
        NetworkPath.ForceNetwork(test.Path);
        try
        {
            var file = new RelationBaseRef(expected, test.Path, null, "Общая");
            using (var correct = file.Open())
                Assert.Equal([id], correct.Repo.RecordIdsInCollections([id], [col]));
            using var other = (file with { LinkId = expected == 1 ? 2 : 1 }).Open();
            Assert.Throws<IOException>(() => other.Repo.RecordIdsInCollections([id], [col]));
        }
        finally { NetworkPath.Forget(test.Path); }
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Late_scoped_commits_are_published_once_without_waiting_for_unrelated_transactions(bool rollback)
    {
        using var db = new MultiUserTestDatabase("postgres");
        var app = TempDatabase.NewTempPath();
        var local = TempDatabase.NewTempPath();
        try
        {
            using var registry = DatabaseRegistry.Open(local, app);
            using var ws = Workspace.Attach(registry, DatabaseManager.Open(1, "Наблюдатель", db.Path, "postgres"));
            using var queue = new MountQueue(ws);
            using var monitor = new DbHealthMonitor(ws, queue);
            using var poller = new ChangePoller(ws, monitor);
            var events = new List<ChangePoller.RemoteChange>();
            poller.RemoteChanges += (_, rows) => events.AddRange(rows);
            poller.PollNow();
            events.Clear();
            using var unrelated = db.OpenContext();
            using var hold = unrelated.Database.BeginTransaction();
            unrelated.Database.ExecuteSqlRaw("SELECT txid_current()");
            using var a = db.OpenContext();
            using var b = db.OpenContext();
            using var c = db.OpenContext();
            using var early = a.Database.BeginTransaction();
            using var middle = b.Database.BeginTransaction();
            static void Write(AppDbContext writer, int row)
            {
                var change = ChangeScope.For(75, 17, row).Encode();
                writer.Database.ExecuteSqlInterpolated($"""
                    INSERT INTO change_log (Ts,UserKey,UserName,Action,TargetType,TargetName,ScopeJson)
                    VALUES ('2026-12-29','peer','Коллега','update','record','Заказ',{change})
                    """);
            }
            void Tick(params int[] expected)
            {
                poller.PollNow();
                Assert.Equal(expected, events.Select(e => e.Scope is { Collection: 75, Field: 17, Rows: [var id] } ? id : -1));
                events.Clear();
            }
            Write(a, 1);
            Write(b, 2);
            Write(a, 3);
            Write(c, 4);
            Tick(4);
            Tick();
            middle.Commit();
            // Оба соседа этой записи еще не видны. Видимую часть получаем
            // сейчас, а левую и правую границы проверяем на следующем тике.
            Tick(2);
            Tick();
            if (rollback) early.Rollback();
            else early.Commit();
            if (rollback) Tick();
            else Tick(1, 3);
            hold.Rollback();
            Tick();
        }
        finally { TempDatabase.Cleanup(local); TempDatabase.Cleanup(app); }
    }

    [SkippableFact]
    public void Resetting_the_journal_does_not_forget_an_uncommitted_gap()
    {
        using var db = new MultiUserTestDatabase("postgres");
        var local = TempDatabase.NewTempPath();
        var app = TempDatabase.NewTempPath();
        try
        {
            using var registry = DatabaseRegistry.Open(local, app);
            using var ws = Workspace.Attach(registry, DatabaseManager.Open(1, "Наблюдатель", db.Path, "postgres"));
            using var queue = new MountQueue(ws);
            using var monitor = new DbHealthMonitor(ws, queue);
            using var poller = new ChangePoller(ws, monitor);
            var events = new List<ChangePoller.RemoteChange>();
            poller.RemoteChanges += (_, rows) => events.AddRange(rows);
            poller.PollNow();
            const string write = "INSERT INTO change_log (Ts,UserKey,UserName,Action,TargetType,TargetName) " +
                                 "VALUES ('2026-12-29','peer','Коллега','update','record','Заказ')";
            using var lower = db.OpenContext();
            using var tx = lower.Database.BeginTransaction();
            lower.Database.ExecuteSqlRaw(write);
            using var newer = db.OpenContext();
            newer.Database.ExecuteSqlRaw(write);
            poller.PollNow();
            newer.ChangeLog.ExecuteDelete();
            newer.Database.ExecuteSqlRaw(write);
            events.Clear();
            poller.PollNow();
            Assert.Contains(events, e => e.TargetType == "collection");
            events.Clear();
            tx.Commit();
            poller.PollNow();
            Assert.Contains(events, e => e.TargetType == "collection");
            events.Clear();
            poller.PollNow();
            Assert.Empty(events);
        }
        finally { TempDatabase.Cleanup(local); TempDatabase.Cleanup(app); }
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public void Replaced_or_purged_cursor_dispatches_recovery_once_then_resumes_at_the_new_head(string provider)
    {
        using var db = new MultiUserTestDatabase(provider);
        var app = TempDatabase.NewTempPath();
        var local = TempDatabase.NewTempPath();
        try
        {
            using var registry = DatabaseRegistry.Open(local, app);
            using var ws = Workspace.Attach(registry, DatabaseManager.Open(1, "Чтение", db.Path, provider));
            using var queue = new MountQueue(ws);
            using var monitor = new DbHealthMonitor(ws, queue);
            using var poller = new ChangePoller(ws, monitor);
            var events = new List<ChangePoller.RemoteChange>();
            poller.RemoteChanges += (_, rows) => events.AddRange(rows);
            using var writer = db.OpenContext();
            const string write = "INSERT INTO change_log (Ts,UserKey,UserName,Action,TargetType,TargetName) " +
                "VALUES ('2026-12-28','other','Коллега','update','record','Тест')";
            void Once()
            {
                poller.PollNow();
                Assert.Single(events, e => e.TargetType == "collection");
                Assert.Single(events, e => e.TargetType == "user");
                events.Clear();
                poller.PollNow();
                Assert.Empty(events);
                writer.Database.ExecuteSqlRaw(write);
                poller.PollNow();
                Assert.Equal("record", Assert.Single(events).TargetType);
                events.Clear();
            }

            writer.Database.ExecuteSqlRaw(write);
            poller.PollNow();
            events.Clear();
            // Восстановление с тем же номером последней строки, но другой меткой.
            writer.ChangeLog.ExecuteUpdate(u => u.SetProperty(c => c.Ts, "2026-12-29"));
            Once();
            // За паузу появилась правка. Очистка уже стерла и ее, и известную
            // поллеру границу. Нельзя показать только последнюю новую запись.
            writer.Database.ExecuteSqlRaw(write);
            writer.ChangeLog.ExecuteDelete();
            writer.Database.ExecuteSqlRaw(write);
            Once();
            // Перезаписанный курсор и еще одна новая правка в одном интервале.
            writer.ChangeLog.ExecuteUpdate(u => u.SetProperty(c => c.Ts, "2026-12-30"));
            writer.Database.ExecuteSqlRaw(write);
            Once();
        }
        finally { TempDatabase.Cleanup(local); TempDatabase.Cleanup(app); }
    }

    [SkippableTheory]
    [InlineData("sqlite", false)]
    [InlineData("sqlite", true)]
    [InlineData("postgres", false)]
    [InlineData("postgres", true)]
    public void Replacing_and_undoing_the_last_edit_keeps_a_single_row_scope(string provider, bool field)
    {
        using var db = new MultiUserTestDatabase(provider);
        var repo = db.Repo;
        var col = SampleData.AddCollection(repo, "Правки").Id!.Value;
        var fid = field ? SampleData.AddField(repo, col, "Текст").Id!.Value : 0;
        var id = SampleData.AddRecord(repo, col, "Было").Id!.Value;
        var local = TempDatabase.NewTempPath();
        var app = TempDatabase.NewTempPath();
        var ctx = db.Manager.Context;
        try
        {
            using var registry = DatabaseRegistry.Open(local, app);
            using var ws = Workspace.Attach(registry, DatabaseManager.Open(1, "Наблюдатель", db.Path, provider));
            using var queue = new MountQueue(ws);
            using var monitor = new DbHealthMonitor(ws, queue);
            using var poller = new ChangePoller(ws, monitor);
            var events = new List<ChangePoller.RemoteChange>();
            poller.RemoteChanges += (_, rows) => events.AddRange(rows);
            poller.PollNow();
            events.Clear();
            var count = ctx.ChangeLog.Count();
            void Save(string value)
            {
                if (field) repo.SetFieldValue(id, fid, value);
                else repo.SetRecordTitle(id, value);
            }
            void ReadOne()
            {
                poller.PollNow();
                var item = Assert.Single(events);
                Assert.Equal("record", item.TargetType);
                var scope = Assert.IsType<ChangeScope>(item.Scope);
                Assert.Equal(col, scope.Collection);
                Assert.Equal(fid, scope.Field);
                Assert.Equal([id], Assert.IsType<int[]>(scope.Rows));
                events.Clear();
            }
            var original = field ? "" : "Было";
            // В последнем цикле нет промежуточного опроса после ввода.
            // PostgreSQL уже выдал номера удаленных строк предыдущих циклов.
            foreach (var edits in new[] { new[] { "Ввод", "Ввод 2" }, new[] { "Ввод", "Ввод 2" }, new[] { "Ввод" } })
            {
                foreach (var text in edits)
                {
                    Save(text);
                    Assert.Equal(count + 1, ctx.ChangeLog.Count());
                    // Имя второго пользователя меняем только в журнале тестовой базы.
                    var last = ctx.ChangeLog.Max(e => e.Id);
                    ctx.ChangeLog.Where(e => e.Id == last).ExecuteUpdate(p => p.SetProperty(e => e.UserKey, "peer"));
                    ReadOne();
                }
                Save(original);
                Assert.Equal(count, ctx.ChangeLog.Count());
                ReadOne();
                poller.PollNow();
                Assert.Empty(events);
                Assert.DoesNotContain("Ввод", ctx.DbMeta.AsNoTracking().Single(m => m.Key == ChangeScope.UnloggedKey).Value);
            }

            // Не отдавать последнюю область как исчерпывающую при двух отменах
            // между тиками, даже если последняя правка была видна этому окну.
            Save("Опять");
            poller.PollNow();
            events.Clear();
            Save(original);
            Save("Снова");
            Save(original);
            poller.PollNow();
            Assert.Contains(events, e => e.TargetType == "collection" && e.Scope is null);
            Assert.Contains(events, e => e.TargetType == "user");
            events.Clear();
            poller.PollNow();
            Assert.Empty(events);
        }
        finally { TempDatabase.Cleanup(local); TempDatabase.Cleanup(app); }
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public void Reverting_a_typed_value_is_visible_after_an_unrelated_later_write(string provider)
    {
        using var db = new MultiUserTestDatabase(provider);
        var repo = db.Repo;
        var collection = SampleData.AddCollection(repo, "Правки").Id!.Value;
        var id = SampleData.AddRecord(repo, collection, "Было").Id!.Value;
        var app = TempDatabase.NewTempPath();
        var local = TempDatabase.NewTempPath();
        try
        {
            using var registry = DatabaseRegistry.Open(local, app);
            using var ws = Workspace.Attach(registry, DatabaseManager.Open(1, "Наблюдатель", db.Path, provider));
            using var queue = new MountQueue(ws);
            using var monitor = new DbHealthMonitor(ws, queue);
            using var poller = new ChangePoller(ws, monitor);
            var events = new List<ChangePoller.RemoteChange>();
            poller.RemoteChanges += (_, rows) => events.AddRange(rows);
            repo.SetRecordTitle(id, "Промежуточное");
            SampleData.AddRecord(repo, collection, "Соседняя запись");
            poller.PollNow();
            events.Clear();
            var last = db.Manager.Context.ChangeLog.Max(c => c.Id);
            repo.SetRecordTitle(id, "Было");
            Assert.Equal(last, db.Manager.Context.ChangeLog.Max(c => c.Id));
            poller.PollNow();
            var reverted = Assert.Single(events);
            Assert.Equal("record", reverted.TargetType);
            Assert.Equal([id], Assert.IsType<int[]>(reverted.Scope?.Rows));
            events.Clear();
            poller.PollNow();
            Assert.Empty(events);
        }
        finally { TempDatabase.Cleanup(local); TempDatabase.Cleanup(app); }
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_transaction_that_was_already_in_flight_at_mount_does_not_lose_its_update(bool reverse)
    {
        using var db = new MultiUserTestDatabase("postgres");
        var app = TempDatabase.NewTempPath();
        var local = TempDatabase.NewTempPath();
        try
        {
            const string write = "INSERT INTO change_log (Ts,UserKey,UserName,Action,TargetType,TargetName) " +
                "VALUES ('2026-12-28','other','Сосед','update','record','R')";
            using var lower = db.OpenContext();
            using var upper = db.Manager.Context.Database.BeginTransaction();
            // Номер транзакции мог появиться и до первой записи в change_log.
            // Тогда последняя транзакция еще за верхней границей снимка.
            if (reverse) db.Manager.Context.Database.ExecuteSqlRaw("SELECT txid_current()");
            using var tx = lower.Database.BeginTransaction();
            lower.Database.ExecuteSqlRaw(write);
            db.Manager.Context.Database.ExecuteSqlRaw(write);
            upper.Commit();
            using (var observe = new NpgsqlConnection(db.Path))
            {
                observe.Open();
                Assert.True(ChangePoller.ReadPosition(observe, true).Fence > 0);
            }
            using var registry = DatabaseRegistry.Open(local, app);
            using var ws = Workspace.Attach(registry, DatabaseManager.Open(1, "Наблюдатель", db.Path, "postgres"));
            using var queue = new MountQueue(ws);
            using var monitor = new DbHealthMonitor(ws, queue);
            using var poller = new ChangePoller(ws, monitor);
            var events = new List<ChangePoller.RemoteChange>();
            poller.RemoteChanges += (_, changes) => events.AddRange(changes);
            poller.PollNow();
            events.Clear();
            tx.Commit();
            poller.PollNow();
            Assert.Contains(events, r => r.TargetType == "collection");
            events.Clear();
            poller.PollNow();
            Assert.Empty(events);
        }
        finally { TempDatabase.Cleanup(local); TempDatabase.Cleanup(app); }
    }

    [Fact]
    public void Poller_keeps_row_identity_from_mount_and_invalidates_a_reset_journal()
    {
        var app = TempDatabase.NewTempPath();
        var path = TempDatabase.NewTempPath();
        try
        {
            using var registry = DatabaseRegistry.Open(path, app);
            using var ws = Workspace.Attach(registry, DatabaseManager.Open(1, "Стенд", path));
            using var queue = new MountQueue(ws);
            using var monitor = new DbHealthMonitor(ws, queue);
            using var poller = new ChangePoller(ws, monitor);
            var events = new List<ChangePoller.RemoteChange>();
            poller.RemoteChanges += (_, rows) => events.AddRange(rows);
            // Между подключением и первой проверкой, через то же имя профиля в другом процессе.
            var encoded = (ChangeScope.For(42, 7, 9) with { Writer = ChangeScope.Session ^ 1L }).Encode();
            using var writer = new AppDbContext(path);
            writer.Database.ExecuteSqlInterpolated($"""
                INSERT INTO change_log (Ts,UserKey,UserName,Action,TargetType,TargetName,ScopeJson)
                VALUES ('2026-12-28',{Utils.CurrentUser.Key},'Сосед','update','record','R',{encoded})
                """);
            poller.PollNow();
            var scope = Assert.Single(events).Scope!;
            Assert.Equal(42, scope.Collection);
            Assert.Equal(7, scope.Field);
            Assert.Equal(9, Assert.Single(scope.Rows!));
            events.Clear();
            var other = System.Text.Json.JsonSerializer.Serialize(new { Writer = ChangeScope.Session + 1 });
            writer.Database.ExecuteSqlInterpolated($"""
                INSERT INTO change_log (Ts,UserKey,UserName,Action,TargetType,TargetName,ScopeJson)
                VALUES ('2026-12-28',{Utils.CurrentUser.Key},'Старое окно','create','field','B',NULL),
                       ('2026-12-28',{Utils.CurrentUser.Key},'Свое окно','create','group','C',{ChangeScope.Unscoped}),
                       ('2026-12-28',{Utils.CurrentUser.Key},'Сосед','create','collection','D',{other})
                """);
            poller.PollNow();
            Assert.Equal(["field", "collection"], events.Select(e => e.TargetType));
            events.Clear();
            writer.ChangeLog.ExecuteDelete();
            poller.PollNow();
            Assert.Contains(events, r => r.TargetType == "collection");
            Assert.Contains(events, r => r.TargetType == "user");
            events.Clear();
            poller.PollNow();
            Assert.Empty(events);
        }
        finally { TempDatabase.Cleanup(path); TempDatabase.Cleanup(app); }
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Late_pg_commit_below_the_cursor_requests_one_recovery_without_new_edits(bool reverse)
    {
        Skip.IfNot(PgTestServer.IsAvailable, "Нужен тестовый PostgreSQL");
        var path = PgTestServer.ConnectionString(PgTestServer.Database1);
        var app = TempDatabase.NewTempPath();
        var local = TempDatabase.NewTempPath();
        try
        {
            using var first = new NpgsqlConnection(path);
            first.Open();
            using (var clear = new NpgsqlCommand("DROP SCHEMA IF EXISTS public CASCADE; CREATE SCHEMA public;", first))
                clear.ExecuteNonQuery();
            using var registry = DatabaseRegistry.Open(local, app);
            using var ws = Workspace.Attach(registry, DatabaseManager.Open(1, "Стенд", path, provider: "postgres"));
            using var queue = new MountQueue(ws);
            using var monitor = new DbHealthMonitor(ws, queue);
            using var poller = new ChangePoller(ws, monitor);
            var events = new List<ChangePoller.RemoteChange>();
            poller.RemoteChanges += (_, rows) => events.AddRange(rows);
            poller.PollNow();
            events.Clear();
            const string write = "INSERT INTO change_log (Ts,UserKey,UserName,Action,TargetType,TargetName) " +
                "VALUES ('2026-12-28','other','Сосед','update','record','R')";
            using var upper = ws.Default.Context.Database.BeginTransaction();
            if (reverse) ws.Default.Context.Database.ExecuteSqlRaw("SELECT txid_current()");
            using var tx = first.BeginTransaction();
            using (var lower = new NpgsqlCommand(write, first, tx)) lower.ExecuteNonQuery();
            ws.Default.Context.Database.ExecuteSqlRaw(write);
            upper.Commit();
            poller.PollNow();
            Assert.Equal("record", Assert.Single(events).TargetType);
            events.Clear();
            poller.PollNow();
            Assert.Empty(events);
            tx.Commit();
            poller.PollNow();
            Assert.Contains(events, r => r.TargetType == "collection");
            events.Clear();
            poller.PollNow();
            Assert.Empty(events);
        }
        finally { TempDatabase.Cleanup(local); TempDatabase.Cleanup(app); }
    }

    [Fact]
    public async Task Only_a_fresh_verified_file_can_replace_one_scheduled_probe()
    {
        var app = TempDatabase.NewTempPath();
        var local = TempDatabase.NewTempPath();
        var path = TempDatabase.NewTempPath();
        var previous = DbHealthMonitor.ProbeOverride;
        try
        {
            using var registry = DatabaseRegistry.Open(local, app);
            using var ws = Workspace.Attach(registry, DatabaseManager.Open(1, "местная", local));
            NetworkPath.ForceNetwork(path);
            DatabaseManager.CreateSqliteFile(path);
            var db = Assert.IsType<DatabaseManager>(ws.Mount(registry.Add("общая", path)));
            // Обе фоновые чистки после монтирования сами открывают файл со сверкой номера.
            // Даем им завершиться, иначе между тиками может появиться вторая законная проверка.
            db.WaitMaintenance();
            using var queue = new MountQueue(ws);
            using var monitor = new DbHealthMonitor(ws, queue);
            var probed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            DbHealthMonitor.ProbeOverride = file =>
            {
                if (file == path) probed.TrySetResult();
                return (true, true);
            };
            db.Constructor.GetAllCollections();
            Assert.False(monitor.RequestProbe(db, urgent: false));
            Assert.True(monitor.RequestProbe(db, urgent: false));
            await probed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            DbHealthMonitor.ProbeOverride = previous;
            NetworkPath.Forget(path);
            foreach (var file in new[] { path, local, app }) TempDatabase.Cleanup(file);
        }
    }

    [Fact]
    public async Task A_burst_of_busy_reports_checks_only_the_affected_database_once()
    {
        var app = TempDatabase.NewTempPath();
        var main = TempDatabase.NewTempPath();
        var a = TempDatabase.NewTempPath();
        var b = TempDatabase.NewTempPath();
        var previous = DbHealthMonitor.ProbeOverride;
        var targets = new ConcurrentQueue<string>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        try
        {
            using var registry = DatabaseRegistry.Open(main, app);
            using var ws = Workspace.Attach(registry, DatabaseManager.Open(1, "главная", main));
            foreach (var path in new[] { a, b })
            {
                NetworkPath.ForceNetwork(path);
                DatabaseManager.CreateSqliteFile(path);
                Assert.NotNull(ws.Mount(registry.Add("общая", path)));
            }
            using var queue = new MountQueue(ws);
            using var health = new DbHealthMonitor(ws, queue);
            var id = ws.Mounted.Single(m => m.Path == a).DbId;
            DbHealthMonitor.ProbeOverride = path =>
            {
                targets.Enqueue(path);
                if (path == a) entered.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(10));
                return (true, true);
            };
            health.ReportBusy(id);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (var i = 0; i < 50; i++) health.ReportBusy(id);
            await Task.Delay(250);
            release.Set();
            await Task.Delay(350);
            Assert.Equal(new[] { a }, targets.ToArray());
        }
        finally
        {
            release.Set();
            DbHealthMonitor.ProbeOverride = previous;
            NetworkPath.Forget(a);
            NetworkPath.Forget(b);
            foreach (var path in new[] { a, b, main, app }) TempDatabase.Cleanup(path);
        }
    }

    [Fact]
    public async Task Timed_out_probes_share_one_thread_until_the_file_operation_returns()
    {
        var path = TempDatabase.NewTempPath();
        var alias = Path.Combine(Path.GetDirectoryName(path)!, ".", Path.GetFileName(path));
        var healthy = TempDatabase.NewTempPath();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        NetworkPath.ForceServerRoot(path, "offline");
        NetworkPath.ForceServerRoot(healthy, "online");
        var previous = DbHealthMonitor.ProbeOverride;
        DbHealthMonitor.ProbeOverride = target =>
        {
            if (target == healthy) return (true, true);
            Interlocked.Increment(ref count);
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(20));
            return (true, true);
        };
        try
        {
            var pending = DbHealthMonitor.ProbeAsync(path, TimeSpan.FromSeconds(10));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (var i = 0; i < 5; i++)
                Assert.Equal(DbHealthMonitor.ProbeOutcome.Timeout,
                    await DbHealthMonitor.ProbeAsync(i % 2 == 0 ? path : alias, TimeSpan.FromMilliseconds(30)));
            Assert.Equal(DbHealthMonitor.ProbeOutcome.Ok, await DbHealthMonitor.ProbeAsync(healthy, TimeSpan.FromSeconds(3)));
            Assert.Equal(1, Volatile.Read(ref count));
            release.Set();
            Assert.Equal(DbHealthMonitor.ProbeOutcome.Ok, await pending);
            Assert.Equal(DbHealthMonitor.ProbeOutcome.Ok, DbHealthMonitor.Probe(path, TimeSpan.FromSeconds(3)));
            Assert.Equal(2, Volatile.Read(ref count));
        }
        finally
        {
            release.Set();
            DbHealthMonitor.ProbeOverride = previous;
            NetworkPath.Forget(path);
            NetworkPath.Forget(healthy);
        }
    }

    [Theory]
    [InlineData(501)]
    [InlineData(1501)]
    [InlineData(2501)]
    public void Poller_finishes_a_long_tail_without_a_new_commit(int count)
    {
        var app = TempDatabase.NewTempPath();
        var local = TempDatabase.NewTempPath();
        try
        {
            using var registry = DatabaseRegistry.Open(local, app);
            using var ws = Workspace.Attach(registry, DatabaseManager.Open(1, "local", local));
            using var queue = new MountQueue(ws);
            using var monitor = new DbHealthMonitor(ws, queue);
            using var poller = new ChangePoller(ws, monitor);
            var received = new ConcurrentQueue<ChangePoller.RemoteChange>();
            poller.RemoteChanges += (_, rows) => { foreach (var row in rows) received.Enqueue(row); };
            poller.PollNow();
            Commit(local, count);
            for (var i = 0; i < 3; i++) poller.PollNow();
            Assert.Equal(count, received.Count);
            Assert.Equal("field", received.Last().TargetType);
            Assert.Single(received, row => row.TargetType == "field");
        }
        finally { TempDatabase.Cleanup(local); TempDatabase.Cleanup(app); }
    }

    [Fact]
    public async Task Rapid_focus_changes_cannot_postpone_a_colleagues_edit_forever()
    {
        var app = TempDatabase.NewTempPath();
        var local = TempDatabase.NewTempPath();
        try
        {
            using var registry = DatabaseRegistry.Open(local, app);
            using var ws = Workspace.Attach(registry, DatabaseManager.Open(1, "local", local));
            using var queue = new MountQueue(ws);
            using var monitor = new DbHealthMonitor(ws, queue);
            using var poller = new ChangePoller(ws, monitor);
            var visible = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            poller.RemoteChanges += (_, rows) =>
            {
                if (rows.Any(r => r.TargetType == "field")) visible.TrySetResult();
            };
            poller.PollNow();
            Commit(local, 1);
            poller.Start();
            // Быстрее любого штатного периода. Повторное открытие из трея
            // повторяет Start и тоже не должно обнулять срок.
            var deadline = TimeSpan.FromSeconds(2 * SmartBase.Utils.ConstructorSettings.PollSeconds + 2);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (!visible.Task.IsCompleted && watch.Elapsed < deadline)
            {
                poller.SetForeground(false);
                await Task.Delay(100);
                poller.SetForeground(true);
                poller.Start();
                await Task.WhenAny(visible.Task, Task.Delay(250));
            }
            Assert.True(visible.Task.IsCompletedSuccessfully, "Переключения отложили опрос журнала");
        }
        finally { TempDatabase.Cleanup(local); TempDatabase.Cleanup(app); }
    }

    [Fact]
    public async Task A_stalled_observer_does_not_block_next_tick_for_another_database()
    {
        var app = TempDatabase.NewTempPath();
        var local = TempDatabase.NewTempPath();
        var shared = TempDatabase.NewTempPath();
        using var release = new ManualResetEventSlim();
        try
        {
            using var registry = DatabaseRegistry.Open(local, app);
            using var ws = Workspace.Attach(registry, DatabaseManager.Open(1, "местная", local));
            NetworkPath.ForceNetwork(shared);
            var entry = registry.Add("общая", shared);
            using (DatabaseManager.Open(entry.Id, "общая", shared)) { }
            Assert.NotNull(ws.Mount(entry));
            using var queue = new MountQueue(ws);
            using var monitor = new DbHealthMonitor(ws, queue);
            using var poller = new ChangePoller(ws, monitor);
            poller.PollNow();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int seenShared = 0, seenLocal = 0;
            poller.RemoteChanges += (id, changes) =>
            {
                if (id == entry.Id)
                {
                    Interlocked.Add(ref seenShared, changes.Count);
                    entered.TrySetResult();
                    release.Wait(TimeSpan.FromSeconds(20));
                }
                else Interlocked.Add(ref seenLocal, changes.Count);
            };
            Commit(shared, 501);
            var first = Task.Run(poller.PollNow);
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Commit(local, 1);
                for (var i = 0; i < 30 && Volatile.Read(ref seenLocal) == 0; i++)
                {
                    await Task.Run(poller.PollNow).WaitAsync(TimeSpan.FromSeconds(3));
                    await Task.Delay(20);
                }
                Assert.Equal(1, Volatile.Read(ref seenLocal));
                poller.Dispose();
            }
            finally
            {
                release.Set();
                await first.WaitAsync(TimeSpan.FromSeconds(5));
            }
            Assert.Equal(500, Volatile.Read(ref seenShared));
        }
        finally
        {
            NetworkPath.Forget(shared);
            foreach (var p in new[] { local, shared, app }) TempDatabase.Cleanup(p);
        }
    }

    private static void Commit(string path, int count)
    {
        using var writer = SqliteGate.NewConnection($"Data Source={path};Pooling=False;Mode=ReadWrite");
        writer.Open();
        using var cmd = writer.CreateCommand();
        cmd.CommandText = """
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i < @count)
            INSERT INTO change_log (Ts, UserKey, UserName, Action, TargetType, TargetName, CollectionName)
            SELECT '2026-01-01T00:00:00Z', 'neighbour@stand', 'Сосед', 'update',
                   CASE WHEN i = @count THEN 'field' ELSE 'record' END, 'R', 'Стенд' FROM n;
            """;
        cmd.Parameters.AddWithValue("@count", count);
        cmd.ExecuteNonQuery();
    }
}
