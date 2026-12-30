using System.Globalization;
using System.Numerics;
using System.Text;

namespace SmartBase.Database.Repositories;

/// <summary>Номера записей одного свойства для копирования и удаления.
/// Значения и связи одного свойства могут относиться к одной и той же записи.
/// Порядок по первичному ключу нужен для последовательной записи страниц файла.</summary>
internal sealed class FieldRecordIds
{
    // У разреженного свойства не выделяем память на промежутки между ключами.
    // У плотного храним один бит на запись. Старшие биты и знак остаются в ключе.
    private readonly Dictionary<long, Page> _pages = [];

    public void Add(long id)
    {
        var key = id >> 16;
        if (!_pages.TryGetValue(key, out var page)) _pages.Add(key, page = new Page());
        page.Add(unchecked((ushort)id));
    }

    private sealed class Page
    {
        private List<ushort>? _small = [];
        private ulong[]? _bits;
        private bool _sorted;

        public void Add(ushort index)
        {
            if (_small is not null)
            {
                if (_small.Count < 2048)
                {
                    _sorted = false;
                    _small.Add(index);
                    return;
                }
                _bits = new ulong[1024];
                foreach (int id in _small) _bits[id >> 6] |= 1UL << (id & 63);
                _small = null;
            }
            _bits![index >> 6] |= 1UL << (index & 63);
        }

        private void Compact(List<ushort> values)
        {
            if (_sorted) return;
            values.Sort();
            var unique = 0;
            for (var i = 0; i < values.Count; i++)
                if (unique == 0 || values[unique - 1] != values[i])
                    values[unique++] = values[i];
            values.RemoveRange(unique, values.Count - unique);
            _sorted = true;
        }

        public int Count()
        {
            if (_small is null) return _bits!.Sum(word => BitOperations.PopCount(word));
            Compact(_small);
            return _small.Count;
        }

        public IEnumerable<long> Ordered(long prefix)
        {
            if (_small is not null)
            {
                Compact(_small);
                foreach (int id in _small) yield return prefix + id;
                yield break;
            }
            for (var word = 0; word < _bits!.Length; word++)
                for (var bits = _bits[word]; bits != 0; bits &= bits - 1)
                    yield return prefix + word * 64 + BitOperations.TrailingZeroCount(bits);
        }
    }

    // Число уникальных записей именно в этом снимке. Повторного COUNT в базе нет.
    public int Count => _pages.Values.Sum(page => page.Count());

    internal IEnumerable<long> Ordered()
    {
        foreach (var key in _pages.Keys.Order())
            foreach (var id in _pages[key].Ordered(key << 16))
                yield return id;
    }

    // SQL получает только целые номера из базы. Одна порция и ее общий номер
    // нужны для границы транзакции и отчета о ходе работы.
    public IEnumerable<(int Before, int Done, string Ids)> Batches(int size)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        var sql = new StringBuilder();
        int before = 0, done = 0;
        foreach (var id in Ordered())
        {
            if (done != before) sql.Append(',');
            sql.Append(CultureInfo.InvariantCulture, $"{id}");
            done = checked(done + 1);
            if (done - before < size) continue;
            yield return (before, done, sql.ToString());
            sql.Clear();
            before = done;
        }
        if (before < done) yield return (before, done, sql.ToString());
    }
}
