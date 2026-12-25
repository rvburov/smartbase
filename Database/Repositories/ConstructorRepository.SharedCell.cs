using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using SmartBase.Core.Models;

namespace SmartBase.Database.Repositories;

public partial class ConstructorRepository
{
    internal int MountedBaseId { get; set; }
    internal void ForgetSharedCell(int recordId, int? fieldId)
    {
        try { ForgetTracked([(recordId, fieldId)]); }
        catch (ObjectDisposedException) { /* база уже отключена */ }
    }
    // Черновик может пережить отключение, но не должен удерживать контекст базы и окно.
    internal object EditSession { get; } = new();
    internal bool UsesSharedCellQueue => !IsPostgres && NetworkPath.IsKnownNetwork(DbPath);
    // Сетевые чтения и выбор режима SQLite по-прежнему зависят только от типа пути.
    // Для редактирования важна сама подключенная база, включая локальную и серверную.
    internal bool UsesQueuedCellEdits => MountedBaseId != 0 || Permissions is not null || UsesSharedCellQueue;
    internal sealed record CellReceipt(string Value, IReadOnlyList<(int FieldId, string Value)> Derived);

    // Слияние побуквенных правок журнала (см. BeginEditMerge) для записи через отдельные
    // подключения: сам репозиторий записи живет одну правку, поэтому память о последней строке
    // журнала держит репозиторий открытой базы. Пишет поток очереди, чистит поток окна.
    private readonly ConcurrentDictionary<(string Kind, int RecordId, int SubId), EditMerge> _sharedMerges = new();

    // Строка журнала известна по номеру. Ее могли удалить очисткой — тогда сливать не с чем.
    private void AdoptEditMerge((string Kind, int RecordId, int SubId) key, EditMerge? merge)
    {
        if (merge is null || DateTime.UtcNow - merge.LastAt >= EditMergeWindow) return;
        if (db.ChangeLog.FirstOrDefault(c => c.Id == merge.Row.Id) is { } row)
            _editMerges[key] = merge with { Row = row };
    }

    private void KeepEditMerge((string Kind, int RecordId, int SubId) key, EditMerge? merge)
    {
        if (merge is null) _sharedMerges.TryRemove(key, out _);
        else _sharedMerges[key] = merge;
        if (_sharedMerges.Count <= 256) return;
        foreach (var (stale, old) in _sharedMerges)
            if (DateTime.UtcNow - old.LastAt >= EditMergeWindow) _sharedMerges.TryRemove(stale, out _);
    }

    // PostgreSQL проверяет условие до захвата строки. Заведомо устаревший ввод
    // не должен стоять за всеми писателями. Из совпадения НЕ следует разрешение
    // на запись: пока ждали FOR UPDATE, значение могло измениться. После блокировки
    // читаем его еще раз отдельной командой в ReadCommitted.
    private bool TryLockSharedCell(int recordId, int? fieldId, int collection, string? fieldType,
                                   string expected, string value)
    {
        if (!db.IsPostgres) return true; // SQLite уже удерживает блокировку писателя.
        if (collection <= 0 || fieldId.HasValue && fieldType != "text")
        {
            // В частности, число сначала надо нормализовать по текущим настройкам поля.
            LockRecordsForWrite([recordId]);
            return true;
        }
        using var cmd = db.Database.GetDbConnection().CreateCommand();
        cmd.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
        cmd.CommandTimeout = db.Database.GetCommandTimeout() ?? 30;
        // При повторе после потери ответа проверяем также уже записанное значение.
        cmd.CommandText = fieldId.HasValue
            ? """
              SELECT r.Id FROM db_records r
              LEFT JOIN db_field_values v ON v.RecordId = r.Id AND v.FieldId = @field
              WHERE r.Id = @id AND r.CollectionId = @collection
                AND COALESCE(v.Value, '') IN (@expected, @proposed)
              FOR UPDATE OF r
              """
            : """
              SELECT r.Id FROM db_records r
              WHERE r.Id = @id AND r.CollectionId = @collection
                AND COALESCE(r.Title, '') IN (@expected, @proposed)
              FOR UPDATE OF r
              """;
        AddParam(cmd, "@id").Value = recordId;
        AddParam(cmd, "@collection").Value = collection;
        if (fieldId is int field) AddParam(cmd, "@field").Value = field;
        AddParam(cmd, "@expected").Value = expected;
        AddParam(cmd, "@proposed").Value = value;
        return cmd.ExecuteScalar() is not null;
    }

    internal CellReceipt SaveSharedCell(int recordId, int? fieldId, string expected, string value,
                                        int collection = 0, string? fieldType = null)
    {
        using var ctx = new AppDbContext(DbPath);
        ctx.ApplyPerformancePragmas();
        var rights = Permissions is null ? null : new PermissionService(ctx);
        var writer = new ConstructorRepository(ctx) { Permissions = rights, FileAutoPermissions = Permissions };
        var key = fieldId is int f ? (Kind: "field", recordId, f) : (Kind: "title", recordId, 0);
        var written = false;
        var receipt = writer.ExecuteAtomicWrite(() =>
        {
            // Проверка номера базы, прав, прежнего значения и запись идут в одной транзакции.
            if (MountedBaseId == 0 || ReadRelationBaseId(ctx) != MountedBaseId)
                throw new DbUpdateConcurrencyException("Номер общей базы не совпадает.");
            void CheckAccess(int collectionId)
            {
                Permissions?.Demand(PermAction.EditRecord, collectionId);
                if (ctx.IsPostgres) rights?.ReloadCellGrants();
                else rights?.Reload(notify: false);
                rights?.Demand(PermAction.EditRecord, collectionId);
            }
            if (!writer.TryLockSharedCell(recordId, fieldId, collection, fieldType, expected, value))
            {
                CheckAccess(collection);
                throw new DbUpdateConcurrencyException("Запись или значение ячейки изменилось.");
            }
            var record = ctx.DbRecords.AsNoTracking().Where(r => r.Id == recordId)
                .Select(r => new { r.CollectionId, r.Title }).SingleOrDefault()
                ?? throw new DbUpdateConcurrencyException("Запись удалена.");
            if (collection != 0 && record.CollectionId != collection)
                throw new DbUpdateConcurrencyException("Запись перемещена в другую коллекцию.");
            CheckAccess(record.CollectionId);
            var current = record.Title ?? "";
            if (fieldId is int id)
            {
                var type = ctx.DbFields.Where(f => f.Id == id && f.CollectionId == record.CollectionId)
                    .Select(f => f.FieldType).SingleOrDefault();
                if (type is null || fieldType is not null && type != fieldType)
                    throw new DbUpdateConcurrencyException("Свойство удалено или изменился тип.");
                current = ctx.DbFieldValues.AsNoTracking().Where(v => v.RecordId == recordId && v.FieldId == id)
                    .Select(v => v.Value).SingleOrDefault() ?? "";
                value = writer.NormalizeNumberValueForField(id, value);
            }
            // После потери ответа на COMMIT повтор не создает вторую правку.
            if (current == value) return new CellReceipt(current, []);
            if (current != expected)
                throw new DbUpdateConcurrencyException("Значение ячейки изменилось.");
            writer.AdoptEditMerge(key, _sharedMerges.GetValueOrDefault(key));
            var derived = fieldId is int fid
                ? writer.SetFieldValueCore(recordId, fid, value)
                : writer.SetRecordTitleCore(recordId, value);
            written = true;
            return new CellReceipt(value, derived);
        });
        if (written) KeepEditMerge(key, writer._editMerges.GetValueOrDefault(key));
        return receipt;
    }
}
