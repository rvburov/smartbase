using Microsoft.EntityFrameworkCore;
using SmartBase.Core.Models;
using SmartBase.Database;

namespace SmartBase.Tests.Integration;

public sealed class RelationEditorTests
{
    [Fact]
    public async Task Picker_and_save_return_before_lock_is_released_then_preserve_neighbour_changes()
    {
        var path = TempDatabase.NewTempPath();
        NetworkPath.ForceNetwork(path);
        try
        {
            using var manager = DatabaseManager.Open(1, "сеть", path);
            var repo = manager.Constructor;
            int collection = SampleData.AddCollection(repo).Id!.Value;
            var config = new RelationConfig(collection, false);
            var field = SampleData.AddField(repo, collection, "Связь", "relation");
            field.ConfigJson = config.ToConfigJson();
            repo.UpdateField(field);
            int fid = field.Id!.Value;
            int source = SampleData.AddRecord(repo, collection, "заказ").Id!.Value;
            int target = SampleData.AddRecord(repo, collection, "цель").Id!.Value;
            int other = SampleData.AddRecord(repo, collection, "другой").Id!.Value;
            var first = new RelationTarget(0, target);
            var second = new RelationTarget(0, other);
            using var connection = SqliteGate.NewConnection($"Data Source={path};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "BEGIN EXCLUSIVE;";
            command.ExecuteNonQuery();
            var started = Task.Run(() => (Read: repo.ReadSelectionAsync(fid, source, false),
                Picker: repo.GetRelationPickerDataAsync(source, config, "", []),
                Admin: manager.Permissions.RunIsolatedAsync(repo.MountedBaseId, p => p.ReadUserCounts()),
                Write: repo.SaveSelectionAsync(fid, source, collection, config, [], [first])));
            try
            {
                var jobs = await started.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.False(jobs.Write.IsCompleted);
                Assert.False(jobs.Picker.IsCompleted);
                Assert.False(jobs.Admin.IsCompleted);
            }
            finally
            {
                command.CommandText = "ROLLBACK;";
                command.ExecuteNonQuery();
            }
            var pending = await started;
            await Task.WhenAll(pending.Read, pending.Picker, pending.Write, pending.Admin).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Contains((await pending.Picker).Candidates, r => r.RecordId == target);
            var original = await repo.ReadSelectionAsync(fid, source, false);
            Assert.Equal(first, Assert.Single(original.Links).Target);
            repo.SetLinkEdges(fid, source, [second]);
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
                repo.SaveSelectionAsync(fid, source, collection, config, [first], []));
            Assert.Equal(other, Assert.Single(repo.GetLinkEdges(fid, source)).ToRecordId);
            repo.MountedBaseId ^= 1;
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
                repo.SaveSelectionAsync(fid, source, collection, config, [second], []));
            Assert.Equal(other, Assert.Single(repo.GetLinkEdges(fid, source)).ToRecordId);
        }
        finally { NetworkPath.Forget(path); TempDatabase.Cleanup(path); }
    }

    [SkippableFact]
    public async Task Postgres_picker_uses_separate_context_and_rejects_stale_settings()
    {
        using var fixture = new MultiUserTestDatabase("postgres");
        var repo = fixture.Repo;
        var cid = SampleData.AddCollection(repo, "Связи PG").Id!.Value;
        var cfg = new RelationConfig(cid, false);
        var field = SampleData.AddField(repo, cid, "Связь", "relation");
        field.ConfigJson = cfg.ToConfigJson();
        repo.UpdateField(field);
        var fid = field.Id!.Value;
        var from = SampleData.AddRecord(repo, cid, "заказ").Id!.Value;
        var target = new RelationTarget(0, SampleData.AddRecord(repo, cid, "цель").Id!.Value);
        Assert.True(repo.NeedsRelationSnapshot);
        var admin = await fixture.Manager.Permissions.RunIsolatedAsync(repo.MountedBaseId,
            p => { p.SetChangeLogRetention(true, 2); return p.ReadUserCounts(); }, write: true);
        Assert.True(admin.Apply(true));
        Assert.Equal(2, fixture.Manager.Permissions.RetentionMonths);
        Assert.Contains((await repo.GetRelationPickerDataAsync(from, cfg, "цель", [])).Candidates,
            candidate => candidate.RecordId == target.RecordId);
        await repo.SaveSelectionAsync(fid, from, cid, cfg, [], [target]);
        Assert.Equal(target, Assert.Single((await repo.ReadSelectionAsync(fid, from, true)).Links).Target);
        field.ConfigJson = new RelationConfig(cid, true).ToConfigJson();
        repo.UpdateField(field);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => repo.SaveSelectionAsync(fid, from, cid, cfg, [target], []));
        Assert.Equal(target.RecordId, Assert.Single(repo.GetLinkEdges(fid, from)).ToRecordId);
    }

    [Fact]
    public async Task Blocked_relation_reads_are_bounded_and_do_not_stop_another_database()
    {
        using var slow = new TempDatabase();
        using var healthy = new TempDatabase(2);
        using var release = new ManualResetEventSlim();
        var count = 0;
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var jobs = Enumerable.Range(0, 3).Select(i => slow.Constructor.RelationWorkAsync(r =>
        {
            if (Interlocked.Increment(ref count) == 3) allStarted.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(20));
            return i;
        })).ToArray();
        try
        {
            await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var cancel = new CancellationTokenSource();
            var queued = slow.Constructor.RelationWorkAsync(_ => Interlocked.Increment(ref count), cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
            Assert.Equal(3, Volatile.Read(ref count));
            Assert.True(await healthy.Constructor.RelationWorkAsync(r => !ReferenceEquals(r, healthy.Constructor))
                .WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { release.Set(); await Task.WhenAll(jobs); }
    }
}
