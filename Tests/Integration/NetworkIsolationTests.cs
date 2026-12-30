using Microsoft.EntityFrameworkCore;
using SmartBase.Database;
using SmartBase.Database.Entities;
using SmartBase.Views;
using SmartBase.Views.ConstructorDb;
using SmartBase.ViewModels.ConstructorDb;

namespace SmartBase.Tests.Integration;

public sealed class NetworkIsolationTests
{
    [Fact]
    public async Task Virtual_page_retries_transient_errors_releases_slots_and_respects_replacement()
    {
        using var gate = new SemaphoreSlim(1);
        int reads = 0, fails = 0;
        bool current = true;
        await SectionRead.FillPageAsync(gate, () => current, () =>
            ++reads < 2 ? throw new TimeoutException() : Task.CompletedTask, () => fails++);
        Assert.Equal(2, reads);
        Assert.Equal(0, fails);
        await SectionRead.FillPageAsync(gate, () => current,
            () => throw new InvalidOperationException(), () => fails++);
        Assert.Equal(1, fails);
        var obsolete = SectionRead.FillPageAsync(gate, () => current,
            () => { reads++; throw new TimeoutException(); }, () => fails++);
        Assert.Equal(1, gate.CurrentCount);
        current = false;
        await obsolete;
        Assert.Equal(3, reads);
        Assert.Equal(1, fails);
    }

    [Fact]
    public async Task Recovery_reuses_a_late_answer_without_rerunning_slow_or_successful_reads()
    {
        using var slow = new TempDatabase();
        using var healthy = new TempDatabase(2);
        var batch = new SectionRead.Batch(retries: 0);
        var finish = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0, healthyStarts = 0;
        Task<string?> Read() => batch.ReadAsync(slow.Constructor, "медленная", "день", () =>
        {
            starts++;
            return finish.Task;
        }, TimeSpan.FromMilliseconds(60));
        Task<string?> Other() => batch.ReadAsync(healthy.Constructor, "другая", "день", () =>
        {
            healthyStarts++;
            return Task.FromResult("первая");
        });
        DbHealthMonitor.ProbeOverride = path => path == slow.Path ? (false, true) : null;
        try
        {
            Assert.Equal("первая", await Other());
            Assert.Null(await Read());
            Assert.True(batch.Missed);
            Assert.Null(await Read());
            Assert.False(await batch.RetryAsync(() => false));
            var final = batch.RetryAsync(() => true);
            Assert.False(final.IsCompleted);
            finish.SetResult("вторая");
            Assert.True(await final.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal("вторая", await Read());
            Assert.Equal("первая", await Other());
            Assert.Equal(1, starts);
            Assert.Equal(1, healthyStarts);
        }
        finally { DbHealthMonitor.ProbeOverride = null; finish.TrySetResult("освободить"); }
    }

    [Fact]
    public async Task Record_panel_opens_off_thread_and_edits_after_snapshot_connection_closes()
    {
        var path = TempDatabase.NewTempPath();
        NetworkPath.ForceNetwork(path);
        try
        {
            using var db = DatabaseManager.Open(1, "общая", path);
            var repo = db.Constructor;
            var cid = SampleData.AddCollection(repo).Id!.Value;
            var fid = SampleData.AddField(repo, cid, "Текст", "text").Id!.Value;
            var id = SampleData.AddRecord(repo, cid, "строка").Id!.Value;
            repo.SetFieldValue(id, fid, "значение");
            using var blocker = SqliteGate.NewConnection($"Data Source={path};Pooling=False");
            blocker.Open();
            using var cmd = blocker.CreateCommand();
            cmd.CommandText = "BEGIN EXCLUSIVE";
            cmd.ExecuteNonQuery();
            var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var opening = Task.Run(() =>
            {
                var result = RecordPageView.ReadSharedAsync(repo, null, cid);
                returned.SetResult();
                return result;
            });
            try
            {
                await returned.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.False(opening.IsCompleted);
            }
            finally
            {
                cmd.CommandText = "ROLLBACK";
                cmd.ExecuteNonQuery();
            }
            var model = Assert.IsType<RecordPageViewModel>((await opening)?.Model);
            Assert.Equal(id, model.RecordId);
            var property = model.Properties.Single(p => p.Field.Id == fid);
            Assert.Equal("значение", property.Value);
            property.Value = "изменено";
            property.Persist();
            for (var i = 0; i < 500 && SharedCellEdits.Busy(repo); i++) await Task.Delay(20);
            Assert.Equal("изменено", repo.GetFieldValues(id)[fid]);
        }
        finally { NetworkPath.Forget(path); TempDatabase.Cleanup(path); }
    }

    [Fact]
    public async Task Slow_share_does_not_delay_local_mount_or_trigger_duplicate_probes()
    {
        var registryPath = TempDatabase.NewTempPath();
        var primary = TempDatabase.NewTempPath();
        var local = TempDatabase.NewTempPath();
        var shared = TempDatabase.NewTempPath();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probes = 0;
        try
        {
            using var registry = DatabaseRegistry.Open(primary, registryPath);
            using var ws = Workspace.Attach(registry, DatabaseManager.Open(1, "главная", primary));
            using var queue = new MountQueue(ws);
            using (DatabaseManager.Open(2, "локальная", local)) { }
            NetworkPath.ForceNetwork(shared);
            DbHealthMonitor.ProbeOverride = path =>
            {
                if (path != shared) return (true, true);
                Interlocked.Increment(ref probes);
                entered.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(30));
                return (false, false);
            };
            var slow = new DatabaseRefEntity { Id = 3, Path = shared, Name = "общая", Provider = "sqlite" };
            queue.Completed += (id, manager) =>
            {
                if (id == 2 && manager is not null) done.TrySetResult();
                if (id == 3 && manager is null) failed.TrySetResult();
            };
            queue.EnqueueStartupBatch([slow]);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            queue.EnqueueStartupBatch([slow, new() { Id = 2, Path = local, Name = "локальная", Provider = "sqlite" }]);
            await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(failed.Task.IsCompleted);
            release.Set();
            await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, probes);
            Assert.Equal("файл не найден", queue.StatusOf(3)?.Reason);
            Assert.False(File.Exists(shared));
        }
        finally
        {
            release.Set();
            DbHealthMonitor.ProbeOverride = null;
            NetworkPath.Forget(shared);
            foreach (var path in new[] { registryPath, primary, local, shared }) TempDatabase.Cleanup(path);
        }
    }

    [Fact]
    public async Task Blocked_section_reads_hold_their_slots_but_do_not_hide_another_database()
    {
        using var slow = new TempDatabase();
        using var healthy = new TempDatabase(2);
        var finish = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        Task<string?> Read() => SectionRead.RunAsync(slow.Constructor, "общая", () =>
        {
            Interlocked.Increment(ref starts);
            return finish.Task;
        }, TimeSpan.FromMilliseconds(100));
        // Папка не отвечает: ждать дальше нечего.
        DbHealthMonitor.ProbeOverride = path => path == slow.Path ? (false, true) : null;
        try
        {
            var jobs = Enumerable.Range(0, 8).Select(_ => Read()).ToList();
            jobs.Add(SectionRead.RunAsync(healthy.Constructor, "локальная", () => Task.FromResult("данные")));
            var results = await Task.WhenAll(jobs).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("данные", Assert.Single(results.OfType<string>()));
            Assert.Equal(3, starts);
        }
        finally { DbHealthMonitor.ProbeOverride = null; finish.TrySetResult("поздний ответ"); }
        Assert.Equal("поздний ответ", await Read());
    }

    // Медленный сетевой диск — не обрыв. Пока файл читается, раздел ждет его данных,
    // а не показывает список без записей этой базы.
    [Fact]
    public async Task Slow_but_readable_database_keeps_its_place_in_the_section()
    {
        using var slow = new TempDatabase();
        var finish = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = SectionRead.RunAsync(slow.Constructor, "медленная", () => finish.Task,
                                        TimeSpan.FromMilliseconds(50));
        await Task.Delay(400);
        Assert.False(read.IsCompleted);
        finish.SetResult("данные");
        Assert.Equal("данные", await read.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    // Открытие большой коллекции и окна «Отображение записей»: предел относится к молчащей базе,
    // а не ко времени чтения.
    [Fact]
    public async Task Slow_read_ends_only_when_the_file_stops_answering_or_the_reader_leaves()
    {
        using var db = new TempDatabase();
        var step = TimeSpan.FromMilliseconds(50);
        var answer = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var alive = SlowRead.WaitAsync(answer.Task, db.Path, step);
        using var leave = new CancellationTokenSource();
        var left = SlowRead.WaitAsync(answer.Task, db.Path, step, leave.Token);
        await Task.Delay(400);
        Assert.False(alive.IsCompleted);
        leave.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => left.WaitAsync(TimeSpan.FromSeconds(5)));

        DbHealthMonitor.ProbeOverride = path => path == db.Path ? (false, true) : null;
        try { await Assert.ThrowsAsync<TimeoutException>(() => alive.WaitAsync(TimeSpan.FromSeconds(5))); }
        finally { DbHealthMonitor.ProbeOverride = null; }
        answer.SetResult(7);
        Assert.Equal(7, await SlowRead.WaitAsync(answer.Task, db.Path, step));
    }

    [Fact]
    public async Task Missing_registered_file_stays_missing_until_the_original_returns()
    {
        var registryPath = TempDatabase.NewTempPath();
        var primary = TempDatabase.NewTempPath();
        var shared = TempDatabase.NewTempPath();
        var original = shared + ".moved";
        try
        {
            using var registry = DatabaseRegistry.Open(primary, registryPath);
            using var ws = Workspace.Attach(registry, DatabaseManager.Open(1, "главная", primary));
            using var queue = new MountQueue(ws);
            NetworkPath.ForceNetwork(shared);
            var entry = registry.Add("общая", shared);
            using (var source = DatabaseManager.Open(entry.Id, "общая", shared))
                SampleData.AddCollection(source.Constructor, "данные сохранены");
            File.Move(shared, original);
            var channel = System.Threading.Channels.Channel.CreateUnbounded<DatabaseManager?>();
            queue.Completed += (_, manager) => channel.Writer.TryWrite(manager);
            queue.EnqueueStartupBatch([entry]);
            Assert.Null(await channel.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal("файл не найден", queue.StatusOf(entry.Id)?.Reason);
            Assert.False(File.Exists(shared));
            File.Move(original, shared);
            queue.Enqueue(entry);
            var restored = await channel.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));
            Assert.NotNull(restored);
            Assert.Contains(restored.Constructor.GetAllCollections(), c => c.Name == "данные сохранены");
        }
        finally
        {
            NetworkPath.Forget(shared);
            foreach (var p in new[] { registryPath, primary, shared, original }) TempDatabase.Cleanup(p);
        }
    }

    [Fact]
    public async Task Invalid_file_in_a_working_folder_is_not_a_healthy_database()
    {
        var path = TempDatabase.NewTempPath();
        try
        {
            await File.WriteAllTextAsync(path, new string('x', 4096));
            Assert.Equal(DbHealthMonitor.ProbeOutcome.Unreadable,
                         await DbHealthMonitor.ProbeAsync(path, TimeSpan.FromSeconds(5)));
            Assert.Equal(new string('x', 4096), await File.ReadAllTextAsync(path));
        }
        finally { TempDatabase.Cleanup(path); }
    }

    [Fact]
    public void Background_context_cannot_recreate_a_missing_file()
    {
        var path = TempDatabase.NewTempPath();
        try
        {
            using var db = new AppDbContext(path);
            Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => db.Database.OpenConnection());
            Assert.False(File.Exists(path));
        }
        finally { TempDatabase.Cleanup(path); }
    }
}
