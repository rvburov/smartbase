using Serilog;
using SmartBase.Database;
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

    /// <summary>События базы <paramref name="db"/> со стартом в (from, to] — и, возможно, лишние.
    /// <paramref name="version"/> снята до чтения: правка во время чтения даст новое чтение в
    /// следующий раз. Исключение чтения проходит наружу, прежнее прочитанное не меняется.</summary>
    public IReadOnlyList<CalendarRecord> Get(object db, long version, DateTime from, DateTime to,
                                             Func<DateTime, DateTime, IReadOnlyList<CalendarRecord>> read,
                                             int maxCached = int.MaxValue)
    {
        lock (_lock)
        {
            if (_byDb.TryGetValue(db, out var known) && known.Version == version
                && known.From <= from && to <= known.To)
                return known.Records;
        }
        var until = to + ReadAhead;
        var records = read(from, until);
        // Ограниченную выборку с лишней строкой нельзя выдавать за полное
        // окно. В этом случае вызывающий уточнит точное число по базе.
        lock (_lock)
            if (records.Count <= maxCached) _byDb[db] = new Entry(version, from, until, records);
            else _byDb.Remove(db);
        return records;
    }

    // Служба сериализует тики. При временном отказе одной базы помним ее метку
    // отдельно, иначе следующий успешный тик пропустит события за время ошибки.
    private readonly Dictionary<int, (int BaseId, DateTime From)> _missed = new();
    private DateTime? _through;

    internal NotificationScheduler.Decision Decide(IReadOnlyCollection<DatabaseManager> granted,
        Func<DatabaseManager, long> version, DateTime from, DateTime now, int maxBanners,
        IReadOnlyCollection<int>? pending = null)
    {
        Keep(granted);
        if (now <= from) return new([], 0, from);
        // После повторного включения настройка задает новую метку. Не догоняем
        // отключенный промежуток. Не сохраняем пути или строки подключения.
        if (_through.HasValue && _through != from) _missed.Clear();
        _through = now;
        // Первый тик часто успевает до подключения остальных баз. Даже при
        // успехе основной базы сохраним метку начала для тех, кто еще в очереди.
        if (pending is not null)
            foreach (var id in pending) _missed.TryAdd(id, (0, from));
        if (_missed.Count > 0)
            foreach (var id in _missed.Keys.Where(id => pending?.Contains(id) != true &&
                         !granted.Any(db => db.DbId == id)).ToArray())
                _missed.Remove(id);
        int limit = Math.Max(64, maxBanners);
        List<CalendarRecord> due = [];
        int summary = 0;
        DateTime oldest = from;
        foreach (var db in granted)
        {
            int key = db.DbId, identity = db.Constructor.MountedBaseId;
            var retry = _missed.TryGetValue(key, out var mark) && (mark.BaseId == 0 || mark.BaseId == identity);
            var start = retry ? mark.From : from;
            try
            {
                List<CalendarRecord> Read(DateTime f, DateTime t) =>
                    db.Constructor.ReadNotificationStartsIsolated(db.DbId, f, t, limit + 1);
                var batch = Get(db, version(db), start, now, Read, maxCached: limit);
                // Лишней могла быть будущая строка из пяти минут запаса.
                if (batch.Count > limit) batch = Read(start, now);
                if (batch.Count > limit)
                {
                    int count = db.Constructor.CountNotificationStartsIsolated(start, now);
                    // Между чтениями могли удалить события.
                    if (count > maxBanners) summary = checked(summary + count);
                    else
                    {
                        batch = Read(start, now);
                        if (batch.Count > limit)
                            throw new InvalidOperationException("Изменен состав событий. Повторим чтение.");
                    }
                }
                if (batch.Count <= limit)
                {
                    due.AddRange(batch.Where(r => r.StartDt > start && r.StartDt <= now
                        && r.CollectionId is int col && db.Constructor.CanView(col)));
                    if (start < oldest) oldest = start;
                }
                _missed.Remove(key);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _missed[key] = (identity, start);
                if (!retry || mark.BaseId == 0)
                    Log.Warning("Уведомления базы {DbId} отложены до повторного чтения ({Kind})",
                        db.DbId, ex.GetType().Name);
            }
        }
        var decision = NotificationScheduler.Decide(due, oldest, now, maxBanners);
        return summary == 0 ? decision
            : NotificationScheduler.Summary(checked(summary + decision.FiredCount), now);
    }

    /// <summary>Забыть отключенные базы.</summary>
    public void Keep(IReadOnlyCollection<object> mounted)
    {
        lock (_lock)
            foreach (var gone in _byDb.Keys.Where(k => !mounted.Contains(k, ReferenceEqualityComparer.Instance)).ToList())
                _byDb.Remove(gone);
    }
}
