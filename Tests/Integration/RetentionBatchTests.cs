using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using SmartBase.Core;
using SmartBase.Database.Entities;

namespace SmartBase.Tests.Integration;

public sealed class RetentionBatchTests
{
    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public async Task Retention_only_removes_expired_rows_and_rechecks_policy_after_waiting(string provider)
    {
        using var db = new MultiUserTestDatabase(provider);
        db.Manager.WaitMaintenance();
        var old = DateTime.UtcNow.AddYears(-2).ToString("o");
        var now = DateTime.UtcNow.ToString("o");
        using var ctx = db.OpenContext();
        ctx.TaskEvents.AddRange(Enumerable.Range(1, 1003).Select(_ => new TaskEventEntity { Ts = old }));
        ctx.TaskEvents.Add(new TaskEventEntity { Ts = now });
        ctx.ChangeLog.AddRange(new ChangeLogEntity { Ts = old }, new ChangeLogEntity { Ts = now });
        ctx.SaveChanges();
        db.Manager.Permissions.SetChangeLogRetention(true, 3);
        using (var lease = await HeavyWorkQueue.Shared.EnterAsync("Стенд", provider, publish: false))
        {
            Assert.NotNull(lease);
            var waiting = db.Repo.ApplyChangeLogRetention(true, 3, provider);
            db.Manager.Permissions.SetChangeLogRetention(true, 48);
            lease.Dispose();
            await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.True(ctx.ChangeLog.Any(c => c.Ts == old));
        db.Manager.Permissions.SetChangeLogRetention(true, 3);
        await db.Repo.ApplyChangeLogRetention(true, 3, provider);
        await db.Repo.ApplyTaskEventsRetention();
        Assert.False(ctx.ChangeLog.Any(c => c.Ts == old));
        Assert.True(ctx.ChangeLog.Any(c => c.Ts == now));
        Assert.Equal(now, ctx.TaskEvents.AsNoTracking().Single().Ts);
    }

    [Fact]
    public async Task Empty_retention_reads_the_timestamp_index_without_waiting_for_a_writer()
    {
        using var db = new MultiUserTestDatabase("sqlite");
        db.Manager.WaitMaintenance();
        using var ctx = db.OpenContext();
        using var writer = ctx.Database.BeginTransaction();
        using var cmd = ctx.Database.GetDbConnection().CreateCommand();
        cmd.Transaction = writer.GetDbTransaction();
        cmd.CommandText = "EXPLAIN QUERY PLAN SELECT Id FROM task_events WHERE Ts < '2026-01-01' LIMIT 1";
        using (var rows = cmd.ExecuteReader())
        {
            Assert.True(rows.Read());
            Assert.Contains("INDEX IX_task_events_Ts", rows.GetString(3), StringComparison.OrdinalIgnoreCase);
        }
        await db.Repo.ApplyTaskEventsRetention().WaitAsync(TimeSpan.FromSeconds(2));
        writer.Rollback();
    }
}
