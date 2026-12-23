using SmartBase.Core.Models;

namespace SmartBase.Notifications;

/// <summary>
/// События календаря для уведомлений — по базе, с запасом вперед. Служба спрашивает события
/// каждые 30 с, и раньше каждый ее проход открывал каждую подключенную базу (у сетевой — файл по
/// сети, прагмы, запрос). Прочитанное годится, пока база не менялась — версия — счет своих и чужих
/// правок базы, его ведет окно, — и пока запрошенный промежуток лежит внутри прочитанного.
/// Чтение берет <see cref="ReadAhead"/> вперед: без правок база перечитывается раз в
/// <see cref="ReadAhead"/>, этим же сроком ограничена и правка мимо счета.
/// Лишние события допустимы: точную отсечку по началу делает <see cref="NotificationScheduler"/>.
/// Зовется из фона службы; состояние под замком.
/// </summary>
public sealed class DueEventCache
{
    public static readonly TimeSpan ReadAhead = TimeSpan.FromMinutes(5);

    private sealed record Entry(long Version, DateTime From, DateTime To, IReadOnlyList<CalendarRecord> Records);

    // Ключ — подключение: база, вернувшаяся после обрыва новым подключением, читается заново.
    private readonly Dictionary<object, Entry> _byDb = new(ReferenceEqualityComparer.Instance);
    private readonly Lock _lock = new();

    /// <summary>События базы <paramref name="db"/> со стартом в [from, to) — и, возможно, лишние.
    /// <paramref name="version"/> снята до чтения: правка во время чтения даст новое чтение в
    /// следующий раз. Исключение чтения проходит наружу, прежнее прочитанное не меняется.</summary>
    public IReadOnlyList<CalendarRecord> Get(object db, long version, DateTime from, DateTime to,
                                             Func<DateTime, DateTime, IReadOnlyList<CalendarRecord>> read)
    {
        lock (_lock)
        {
            if (_byDb.TryGetValue(db, out var known) && known.Version == version
                && known.From <= from && to <= known.To)
                return known.Records;
        }
        var until = to + ReadAhead;
        var records = read(from, until);
        lock (_lock) _byDb[db] = new Entry(version, from, until, records);
        return records;
    }

    /// <summary>Забыть отключенные базы.</summary>
    public void Keep(IReadOnlyCollection<object> mounted)
    {
        lock (_lock)
            foreach (var gone in _byDb.Keys.Where(k => !mounted.Contains(k, ReferenceEqualityComparer.Instance)).ToList())
                _byDb.Remove(gone);
    }
}
