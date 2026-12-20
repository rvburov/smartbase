using SmartBase.Database;

namespace SmartBase.Tests.Unit;

public sealed class SqliteMemoryBudgetTests
{
    [Theory]
    [InlineData(2, 1, 16)]
    [InlineData(8, 2, 16)]
    [InlineData(8, 16, 8)]
    [InlineData(8, 128, 4)]
    [InlineData(32, 1, 64)]
    [InlineData(32, 16, 32)]
    [InlineData(128, 1, 64)]
    public void Normal_cache_limits_follow_machine_memory_and_mounted_file_count(int gib, int files, int mib) =>
        Assert.Equal(mib * 1024L, AppDbContext.CacheBudgetKib((long)gib << 30, files, bulk: false));

    [Theory]
    [InlineData(2, 64)]
    [InlineData(8, 128)]
    [InlineData(64, 512)]
    public void Bulk_operations_keep_their_index_cache(int gib, int mib) =>
        Assert.Equal(mib * 1024L, AppDbContext.CacheBudgetKib((long)gib << 30, 32, bulk: true));
}
