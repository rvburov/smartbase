using Microsoft.EntityFrameworkCore;
using SmartBase.Core.Models;

namespace SmartBase.Database.Repositories;

/// <summary>
/// Операции над большим выделением ячеек — на ОТДЕЛЬНОМ подключении, с фонового потока.
///
/// Общий контекст трогать с фонового потока нельзя: его параллельно использует интерфейс, и EF
/// отвечает на это «A second operation was started on this context instance». Поэтому чтение
/// строк выделения и пакетная запись идут через клон репозитория на своем подключении — тем же
/// путем, что фоновая подгрузка страниц таблицы (<see cref="LoadPageAsync"/>) и применение
/// привязки (<see cref="ApplyRowsIsolated"/>).
///
/// При записи сверяем права заново на подключении писателя. Отложенная
/// автоподстановка получает исходные права отдельно и повторно проверяет их перед записью.
///
/// После записи общий контекст не знает, что поменялось: отслеживаемые им значения и записи
/// затронутых ячеек снимаются с учета (<see cref="ForgetTracked"/>), и следующее чтение берет
/// свежие. Слияние побуквенных правок по этим ячейкам тоже забывается — по той же причине, что и
/// после записи в общем контексте.
/// </summary>
public sealed partial class ConstructorRepository
{
    /// <summary>Строка таблицы для операции над выделением: запись, ее название, аудит и
    /// значения ТОЛЬКО нужных столбцов — на ста тысячах строк все значения записи заняли бы память
    /// впустую.</summary>
    public sealed record CellRow(int RecordId, int Position, string Title,
                                 string CreatedAt, string UpdatedAt, string CreatedBy, string UpdatedBy,
                                 Dictionary<int, string> Values, string? SortValue = null);

    /// <summary>
    /// Порция строк выделения в порядке показа. Записи выбирает <paramref name="records"/> на
    /// изолированном репозитории — режим (keyset, смещение, срез списка id, сортировка по индексу)
    /// решает вызывающий, как у <see cref="LoadPageAsync"/>; значения читаются только по
    /// <paramref name="fieldIds"/>.
    /// </summary>
    public Task<List<CellRow>> ReadCellRowsAsync(int collectionId, Func<ConstructorRepository, RecordPage> records,
                                                 IReadOnlyList<int> fieldIds, CancellationToken ct)
    {
        Demand(PermAction.ViewCollection, collectionId);
        var path   = db.DbPath;
        var fields = fieldIds.ToList();
        var paths  = SnapshotGridPaths();

        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            using var ctx = new AppDbContext(path);
            PrepareGridRead(ctx);
            var repo = new ConstructorRepository(ctx) { Permissions = Permissions };
            using var scope = new ForeignPropertyReader(paths).OpenScope();

            var page   = records(repo);
            var ids    = page.Records.Select(r => r.Id!.Value).ToList();
            var values = fields.Count > 0 ? repo.GetFieldValuesBatch(ids, fields) : [];

            return page.Records.Select((r, i) => new CellRow(
                r.Id!.Value, r.Position, r.Title ?? "",
                r.CreatedAt ?? "", r.UpdatedAt ?? "", r.CreatedBy ?? "", r.UpdatedBy ?? "",
                values.TryGetValue(r.Id!.Value, out var v) ? v : [],
                page.SortValues?[i])).ToList();
        }, ct);
    }

    private int GridWriteBaseId()
    {
        if (!UsesSharedCellQueue) return 0;
        return MountedBaseId > 0 ? MountedBaseId
            : throw new DbUpdateConcurrencyException("Не удалось подтвердить номер общей базы.");
    }

    // У вставки, связей и отмены свои транзакции. Сохраняем одно подключение
    // с проверенным номером и для досоздания, и для удаления пустых строк.
    internal Task<T> GridBatchWorkAsync<T>(Func<ConstructorRepository, T> work) =>
        RunRelationJobAsync(CaptureAutoConnections(new DbField()), repo =>
        {
            if (UsesSharedCellQueue)
            {
                repo.AutoContext.ExpectedBaseId = GridWriteBaseId();
                repo.AutoContext.Database.OpenConnection();
            }
            CheckStructureAccess(repo.AutoContext, repo.Permissions, write: true);
            return work(repo);
        }, CancellationToken.None, CreateStructureRepository);

    /// <summary><see cref="SetCellsBulk"/> на отдельном подключении — для больших пакетов.</summary>
    public async Task<CellBulkResult> SetCellsBulkIsolatedAsync(int collectionId, IReadOnlyList<CellWrite> cells,
                                                                IReadOnlyList<TitleWrite>? titles, string operation)
    {
        Demand(PermAction.EditRecord, collectionId);
        var path = db.DbPath;

        var result = await Task.Run(() =>
        {
            using var ctx = new AppDbContext(path) { ExpectedBaseId = GridWriteBaseId() };
            // Столбец целиком — правка страницы каждой записи; перенос журнала в файл — в фоне,
            // после того как значения видны (WalCheckpointer).
            ctx.ApplyBulkPerformancePragmas();
            ctx.DeferCheckpoint();
            if (ctx.ExpectedBaseId > 0) ctx.Database.OpenConnection();
            var writer = CreateStructureRepository(ctx);
            CheckStructureAccess(ctx, writer.Permissions, write: true);
            return writer.SetCellsBulk(collectionId, cells, titles, operation);
        });

        // Итог без списка изменений (больше предела отмены) не говорит, какие ячейки тронуты, —
        // тогда берем все, что просили записать.
        try
        {
            ForgetTracked(result.ChangesTruncated
                ? cells.Select(c => (c.RecordId, (int?)c.FieldId)).Concat((titles ?? []).Select(t => (t.RecordId, (int?)null)))
                : result.Changes.Select(c => (c.RecordId, c.FieldId)));
        }
        catch (ObjectDisposedException) { /* запись завершилась после отключения базы, старого кеша уже нет */ }
        return result;
    }

    /// <summary><see cref="SetLinksBulk"/> на отдельном подключении — для больших пакетов.</summary>
    public async Task<LinkBulkResult> SetLinksBulkIsolatedAsync(int collectionId, IReadOnlyList<LinkWrite> writes, string operation)
    {
        Demand(PermAction.EditRecord, collectionId);
        var result = await GridBatchWorkAsync(repo =>
        {
            repo.AutoContext.ApplyBulkPerformancePragmas();
            repo.AutoContext.DeferCheckpoint();
            return repo.SetLinksBulk(collectionId, writes, operation);
        });

        var touched = (result.ChangesTruncated ? writes.Select(w => (w.RecordId, w.FieldId))
            : result.Changes.Select(c => (c.RecordId, c.FieldId))).ToHashSet();
        try
        {
            foreach (var link in db.DbRecordLinks.Local.Where(l => touched.Contains((l.FromRecordId, l.FieldId))).ToList())
                db.Entry(link).State = EntityState.Detached;
            ForgetTracked(touched.Select(c => (c.RecordId, (int?)null)));
        }
        catch (ObjectDisposedException) { /* связи сохранены, прежняя база уже отключена */ }
        return result;
    }

    /// <summary><see cref="ResolveRelationTitles"/> на отдельном подключении.</summary>
    public Task<Dictionary<string, TitleResolution>> ResolveRelationTitlesIsolatedAsync(int fieldId, IReadOnlyCollection<string> texts)
    {
        var list = texts.ToList();
        return RelationWorkAsync(repo =>
        {
            PrepareGridRead(repo.AutoContext);
            repo.Demand(PermAction.ViewCollection, repo.CollectionOfField(fieldId));
            return repo.ResolveRelationTitles(fieldId, list);
        });
    }

    // Снять с учета общего контекста значения и записи, которые изменила изолированная запись, и
    // забыть слияние побуквенных правок по ним. FieldId null — название записи.
    private void ForgetTracked(IEnumerable<(int RecordId, int? FieldId)> cells)
    {
        var values  = db.DbFieldValues.Local.ToDictionary(v => (v.RecordId, v.FieldId));
        var records = db.DbRecords.Local.ToDictionary(r => r.Id);

        var seenRecords = new HashSet<int>();
        foreach (var (recordId, fieldId) in cells)
        {
            if (fieldId is int fid)
            {
                if (values.Remove((recordId, fid), out var tracked)) db.Entry(tracked).State = EntityState.Detached;
                _editMerges.Remove(("field", recordId, fid));
            }
            else
            {
                _editMerges.Remove(("title", recordId, 0));
            }

            if (seenRecords.Add(recordId) && records.TryGetValue(recordId, out var record))
                db.Entry(record).State = EntityState.Detached;
        }
    }
}
