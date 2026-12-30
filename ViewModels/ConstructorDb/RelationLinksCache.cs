using SmartBase.Core.Models;

namespace SmartBase.ViewModels.ConstructorDb;

/// <summary>
/// Владелец кеша — список видимых страниц. Храним и пустые наборы, чтобы
/// не отличать отсутствие связи повторным запросом к базе. Только поток окна.
/// </summary>
public sealed class RelationLinksCache
{
    // Номер записи уникален лишь внутри базы. Сохраняем все цели в порядке поля.
    // Граница памяти задается страницами VirtualRowList. Нельзя очищать словарь
    // посреди загрузки страницы, иначе сетка потеряет подписи уже видимых ячеек.
    private readonly Dictionary<int, Dictionary<int, List<(RelationTarget Target, string Display)>?>> _rows = [];

    public bool TryGetTargets(int fieldId, int recordId, out List<(RelationTarget Target, string Display)> links)
    {
        if (_rows.TryGetValue(recordId, out var row) && row.TryGetValue(fieldId, out var batch))
        {
            links = batch ?? [];
            return true;
        }
        links = null!;
        return false;
    }

    // Рисование и поиск по загруженным целям не выделяют список на каждую пустую ячейку.
    internal List<(RelationTarget Target, string Display)>? Targets(int fieldId, int recordId) =>
        _rows.TryGetValue(recordId, out var row) ? row.GetValueOrDefault(fieldId) : null;

    private void Set(int fieldId, int id, List<(RelationTarget Target, string Display)>? links)
    {
        if (!_rows.TryGetValue(id, out var row)) _rows[id] = row = [];
        row[fieldId] = links;
    }

    public void PrimeTargets(int fieldId, IReadOnlyList<int> recordIds,
        IReadOnlyDictionary<int, List<(RelationTarget Target, string Display)>> batch)
    {
        foreach (var rid in recordIds) Set(fieldId, rid, batch.GetValueOrDefault(rid));
    }

    // Совместимость для операций в одной базе без второй постоянной копии подписей.
    public bool TryGet(int fieldId, int recordId, out List<(int Id, string Title)> links)
    {
        links = null!;
        if (!_rows.TryGetValue(recordId, out var row) || !row.TryGetValue(fieldId, out var batch)) return false;
        links = [];
        if (batch is not null)
            foreach (var (target, title) in batch)
                if (target.DbId == 0) links.Add((target.RecordId, title));
        return true;
    }

    public void Prime(int fieldId, IReadOnlyList<int> recordIds,
                      IReadOnlyDictionary<int, List<(int Id, string Title)>> batch)
    {
        foreach (var rid in recordIds)
            Set(fieldId, rid, batch.GetValueOrDefault(rid)?.ConvertAll(l => (new RelationTarget(0, l.Id), l.Title)));
    }

    public void Invalidate(int fieldId, int recordId)
    {
        if (_rows.TryGetValue(recordId, out var row) && row.Remove(fieldId) && row.Count == 0)
            _rows.Remove(recordId);
    }

    // Связи уже загруженных колонок, включая ранее видимые. Номера записей
    // разных баз могут совпадать. Для текущей базы старые файлы иногда
    // содержат ее постоянный номер вместо нуля.
    internal bool References(int recordId, int targetDb, IReadOnlySet<int> ids, int ownDb = 0)
    {
        if (!_rows.TryGetValue(recordId, out var fields)) return false;
        foreach (var links in fields.Values)
        {
            if (links is null) continue;
            foreach (var (target, _) in links)
                if ((target.DbId == targetDb || targetDb == 0 && ownDb > 0 && target.DbId == ownDb)
                    && ids.Contains(target.RecordId)) return true;
        }
        return false;
    }

    internal int[]? LoadedFields(int recordId) =>
        _rows.TryGetValue(recordId, out var row) ? row.Keys.ToArray() : null;

    internal void ForgetRecord(int recordId) => _rows.Remove(recordId);

    internal void ForgetField(int fieldId)
    {
        foreach (var (id, row) in _rows)
            if (row.Remove(fieldId) && row.Count == 0) _rows.Remove(id);
    }

    public void Clear() => _rows.Clear();
}
