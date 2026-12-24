using System.Collections.Concurrent;
using SmartBase.Database;

namespace SmartBase.Tests.Integration;

public sealed class NetworkPollingTests
{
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
