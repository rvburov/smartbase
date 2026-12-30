using SmartBase.Logging;

namespace SmartBase.Tests.Unit;

public sealed class AppLogTests
{
    [Theory]
    [InlineData("Sending batch of 1 logs", true)]
    [InlineData("Sending batch of 12 logs\r\n", true)]
    [InlineData("0 records deleted", true)]
    [InlineData("Deleting log entries older than 11/29/2026 04:22:12 +00:00", true)]
    [InlineData("Sending batch of 1 logs\nSQLite Error 5", false)]
    [InlineData("Sending batch of 1 logs failed", false)]
    [InlineData("Error writing events: Sending batch of 1 logs", false)]
    [InlineData("Deleting log entries older than 11/29/2026 04:22:12 +00:00 failed", false)]
    [InlineData("IOException: 0 records deleted", false)]
    [InlineData("10 records deleted. Cannot commit transaction", false)]
    [InlineData("SQLite Error 10: disk I/O error", false)]
    public void Only_normal_activity_of_the_log_sink_is_filtered(string text, bool routine)
    {
        Assert.Equal(routine, AppLog.IsSinkActivity("2026-12-29T04:22:12.5165348Z " + text));
        Assert.False(AppLog.IsSinkActivity(text));
    }
}
