using SmartBase.Views;

namespace SmartBase.Tests.Unit;

public sealed class RelationMountDelayTests
{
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
