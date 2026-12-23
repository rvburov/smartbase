using SmartBase.Core.Models;
using SmartBase.Notifications;

namespace SmartBase.Tests.Unit;

/// <summary>
/// Запас событий календаря для уведомлений (<see cref="DueEventCache"/>): база без правок не
/// перечитывается, пока запрошенное лежит внутри прочитанного; правка, выход за прочитанное и
/// новое подключение — новое чтение.
/// </summary>
public sealed class DueEventCacheTests
{
    private static readonly DateTime T0 = new(2026, 12, 23, 10, 0, 0);

    private sealed class Source
    {
        public readonly List<(DateTime From, DateTime To)> Reads = [];
        public IReadOnlyList<CalendarRecord> Read(DateTime from, DateTime to)
        {
            Reads.Add((from, to));
            return [new CalendarRecord { Id = Reads.Count }];
        }
    }

    [Fact]
    public void Reads_ahead_and_serves_later_ticks_from_memory()
    {
        var cache = new DueEventCache();
        var db = new object();
        var source = new Source();

        var first = cache.Get(db, 0, T0, T0.AddMinutes(1), source.Read);
        var second = cache.Get(db, 0, T0.AddSeconds(30), T0.AddMinutes(1.5), source.Read);

        Assert.Same(first, second);
        Assert.Equal([(T0, T0.AddMinutes(1) + DueEventCache.ReadAhead)], source.Reads);
    }

    [Fact]
    public void An_edit_or_a_range_past_the_read_reads_again()
    {
        var cache = new DueEventCache();
        var db = new object();
        var source = new Source();

        cache.Get(db, 0, T0, T0.AddMinutes(1), source.Read);
        cache.Get(db, 1, T0, T0.AddMinutes(1), source.Read);   // правка в базе
        Assert.Equal(2, source.Reads.Count);

        var past = T0.AddMinutes(1) + DueEventCache.ReadAhead + TimeSpan.FromSeconds(1);
        cache.Get(db, 1, T0.AddMinutes(5), past, source.Read);  // запас кончился
        Assert.Equal(3, source.Reads.Count);

        cache.Get(db, 1, T0.AddMinutes(-1), T0.AddMinutes(6), source.Read);  // раньше прочитанного
        Assert.Equal(4, source.Reads.Count);
    }

    [Fact]
    public void Databases_are_kept_apart_and_a_new_connection_reads_again()
    {
        var cache = new DueEventCache();
        var a = new object();
        var b = new object();
        var source = new Source();

        cache.Get(a, 0, T0, T0.AddMinutes(1), source.Read);
        cache.Get(b, 0, T0, T0.AddMinutes(1), source.Read);
        cache.Get(a, 0, T0, T0.AddMinutes(1), source.Read);
        Assert.Equal(2, source.Reads.Count);

        cache.Keep([b]);
        cache.Get(a, 0, T0, T0.AddMinutes(1), source.Read);
        Assert.Equal(3, source.Reads.Count);
    }

    [Fact]
    public void A_failed_read_keeps_nothing_and_throws()
    {
        var cache = new DueEventCache();
        var db = new object();
        var source = new Source();
        cache.Get(db, 0, T0, T0.AddMinutes(1), source.Read);

        Assert.Throws<IOException>(() => cache.Get(db, 1, T0, T0.AddMinutes(1),
            (_, _) => throw new IOException("сеть")));
        cache.Get(db, 1, T0, T0.AddMinutes(1), source.Read);
        Assert.Equal(2, source.Reads.Count);
    }
}
