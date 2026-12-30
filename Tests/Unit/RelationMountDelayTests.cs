using SmartBase.Views;
using SmartBase.Core.Models;

namespace SmartBase.Tests.Unit;

public sealed class RelationMountDelayTests
{
    [Fact]
    public void Unavailable_and_conflict_have_bounded_retries_until_success_or_a_new_mount()
    {
        var retry = new RelationRetry();
        var unavailable = new RelationAutoApplyResult(RelationAutoStatus.Unavailable, 0, "");
        Assert.True(RelationRetry.Transient([unavailable]));
        var ambiguous = unavailable with { Status = RelationAutoStatus.Ambiguous };
        Assert.False(RelationRetry.Transient([ambiguous]));
        Assert.True(RelationRetry.KeepBatch([ambiguous]));
        Assert.True(RelationRetry.KeepBatch([unavailable]));
        Assert.False(RelationRetry.KeepBatch([unavailable with { Status = RelationAutoStatus.Applied }]));
        Assert.True(RelationRetry.Transient([unavailable with { Status = RelationAutoStatus.Conflict }]));
        Assert.False(RelationRetry.Transient([unavailable with { Status = RelationAutoStatus.Cancelled }]));
        foreach (var status in new[] { RelationAutoStatus.InvalidRule, RelationAutoStatus.Ambiguous, RelationAutoStatus.NoAccess })
            Assert.False(RelationRetry.Transient([unavailable with { Status = status }, unavailable]));
        Assert.Equal([2000, 8000, 30000, 0, 0], Enumerable.Range(0, 5).Select(_ => retry.Next(true)));
        Assert.Equal(0, retry.Next(false));
        Assert.Equal(2000, retry.Next(true));
        retry.Reset();
        Assert.Equal(2000, retry.Next(true));
    }

    [Fact]
    public void Delay_ends_at_queue_drain_or_deadline_and_resets_between_batches()
    {
        var delay = new RelationMountDelay();
        Assert.True(delay.Wait(true, 1000));
        Assert.True(delay.Wait(true, 5999));
        Assert.False(delay.Wait(true, 6000));
        Assert.True(delay.Wait(true, 6010));
        Assert.False(delay.Wait(false, 6020));
        Assert.True(delay.Wait(true, 12000));
        Assert.False(delay.Wait(false, 12001));
    }
}
