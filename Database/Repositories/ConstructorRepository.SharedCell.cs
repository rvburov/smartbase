using Microsoft.EntityFrameworkCore;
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
    internal sealed record CellReceipt(string Value, IReadOnlyList<(int FieldId, string Value)> Derived);

    internal CellReceipt SaveSharedCell(int recordId, int? fieldId, string expected, string value,
                                        int collection = 0, string? fieldType = null)
    {
        using var ctx = new AppDbContext(DbPath);
        var rights = Permissions is null ? null : new PermissionService(ctx);
        var writer = new ConstructorRepository(ctx) { Permissions = rights, FileAutoPermissions = Permissions };
        return writer.ExecuteAtomicWrite(() =>
        {
            // Проверка номера базы, прав, прежнего значения и запись идут в одной транзакции.
            if (MountedBaseId == 0 || ReadRelationBaseId(ctx) != MountedBaseId)
                throw new DbUpdateConcurrencyException("Номер общей базы не совпадает.");
            var record = ctx.DbRecords.AsNoTracking().Where(r => r.Id == recordId)
                .Select(r => new { r.CollectionId, r.Title }).SingleOrDefault()
                ?? throw new DbUpdateConcurrencyException("Запись удалена.");
            if (collection != 0 && record.CollectionId != collection)
                throw new DbUpdateConcurrencyException("Запись перемещена в другую коллекцию.");
            Permissions?.Demand(PermAction.EditRecord, record.CollectionId);
            rights?.Reload(notify: false);
            rights?.Demand(PermAction.EditRecord, record.CollectionId);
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
            var derived = fieldId is int fid
                ? writer.SetFieldValueCore(recordId, fid, value)
                : writer.SetRecordTitleCore(recordId, value);
            return new CellReceipt(value, derived);
        });
    }
}
