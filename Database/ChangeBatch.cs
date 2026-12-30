namespace SmartBase.Database;

/// <summary>
/// Копилка своих коммитов между двумя обновлениями экрана. Коммиты приходят пачками — одна
/// задача это запись плюс несколько значений, правка в панели записи сохраняется на каждую
/// букву, массовая операция коммитит порциями, — а обновлять разделы нужно один раз на
/// пачку. Здесь события складываются по базе: какие типы объектов затронуты и момент
/// последнего коммита; главное окно опустошает копилку по таймеру и обновляет то, что читало
/// данные раньше этого момента.
///
/// Потокобезопасна: <see cref="Add"/> зовется с потока записи (UI или фонового),
/// <see cref="Drain"/> — с UI-потока.
/// </summary>
public sealed class ChangeBatch
{
    /// <summary>Итог по одной базе: путь, затронутые типы, момент последнего коммита.</summary>
    /// <param name="Structural">Среди изменений есть группы/коллекции/поля — деревья сайдбаров и
    /// колонки таблицы перестраиваются; иначе достаточно обновить строки и события.</param>
    /// <param name="Remote">В пачке только чужие правки (поллер): своих среди них нет.</param>
    public sealed record Entry(string DbPath, IReadOnlySet<string> Types, long Stamp, bool Structural,
                               bool Remote = false, bool HasRemote = false)
    {
        internal IReadOnlySet<int>? EditedRecords { get; init; }
    }

    private sealed class Bucket
    {
        public readonly HashSet<string> Types = [];
        public HashSet<int>? EditedRecords = [];
        public long Stamp;
        public bool Local, HasRemote;
    }

    private readonly Dictionary<string, Bucket> _byDb = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private long _first, _last;

    // Один сигнал диспетчеру на пачку. По окончании паузы достаточно сравнить
    // две отметки. Непрерывный поток правок не откладывает чужие изменения навсегда.
    internal TimeSpan? RefreshDelay(long now)
    {
        lock (_gate)
        {
            if (_byDb.Count == 0) return null;
            var quiet = 300 - System.Diagnostics.Stopwatch.GetElapsedTime(_last, now).TotalMilliseconds;
            var limit = 1500 - System.Diagnostics.Stopwatch.GetElapsedTime(_first, now).TotalMilliseconds;
            return TimeSpan.FromMilliseconds(Math.Clamp(Math.Min(quiet, limit), 0, 300));
        }
    }

    /// <summary>Есть ли что выдать (без опустошения).</summary>
    public bool IsEmpty
    {
        get { lock (_gate) return _byDb.Count == 0; }
    }

    /// <summary>
    /// Сложить коммит. Отдает <c>true</c>, если до него копилка была пуста, — вызывающему пора
    /// заводить таймер обновления; последующие коммиты лишь пополняют пачку.
    /// </summary>
    /// <param name="remote">Чужая правка (поллер), а не коммит этого процесса.</param>
    public bool Add(string dbPath, IEnumerable<ChangeBus.Change> changes, long stamp, bool remote = false)
    {
        lock (_gate)
        {
            var wasEmpty = _byDb.Count == 0;
            _first = wasEmpty ? stamp : Math.Min(_first, stamp);
            _last = wasEmpty ? stamp : Math.Max(_last, stamp);
            if (!_byDb.TryGetValue(dbPath, out var bucket))
                _byDb[dbPath] = bucket = new Bucket();

            bucket.Local |= !remote;
            bucket.HasRemote |= remote;
            foreach (var c in changes)
            {
                bucket.Types.Add(c.TargetType);
                if (bucket.EditedRecords is not { } records) continue;
                // Отсутствие номера свойства может означать перемещение или изменение
                // состава коллекции. Узкий путь только для известных правок ячеек.
                if (!remote || c is not { Action: "update", TargetType: "record" or "records",
                        Scope: { Origin: null, Field: not null, Rows: { Length: > 0 } rows } })
                {
                    bucket.EditedRecords = null;
                    continue;
                }
                records.UnionWith(rows);
                if (records.Count > ChangeScope.Limit) bucket.EditedRecords = null;
            }
            if (stamp > bucket.Stamp) bucket.Stamp = stamp;
            return wasEmpty;
        }
    }

    /// <summary>Забрать накопленное и опустошить копилку.</summary>
    public List<Entry> Drain()
    {
        lock (_gate)
        {
            var list = new List<Entry>(_byDb.Count);
            foreach (var (path, b) in _byDb)
                list.Add(new Entry(path, b.Types, b.Stamp, b.Types.Any(ChangeBus.IsStructural), Remote: !b.Local, HasRemote: b.HasRemote)
                    { EditedRecords = b.EditedRecords is { Count: > 0 } ? b.EditedRecords : null });
            _byDb.Clear();
            return list;
        }
    }
}
