using Microsoft.EntityFrameworkCore;
using SmartBase.Core.Models;

namespace SmartBase.Database.Repositories;

// ── Удаление в фоне ───────────────────────────────────────────────────────────
//
// Большая коллекция удаляется пакетами секунды и минуты (замер 27.12.2026, 100 тыс. записей и
// миллион значений: SQLite 6 с, PostgreSQL 4 с, docs/developer/architecture/performance/
// collection-ops.md). Ждать этого человеку незачем, поэтому удаление из боковой панели идет в два
// шага.
//  1. Отметка — доли секунды: права, запрет удаления связанными записями и маркер «удаляется»
//     (pending.moved.*, ConstructorRepository.Pending). С этого момента списки коллекций и групп
//     (GetAllCollections, GetAllGroups, GetCollectionsByGroup) цель не показывают — у всех, кто
//     открыл базу, и после перезапуска программы.
//     Маркер тот же, что у исходника переноса после полной копии: «цель подтверждена к удалению,
//     уборка доудаляет остаток». Своего вида у удаления нет намеренно. Уборка прежних версий
//     (3.0.1 и раньше) незнакомый вид считает коллекцией: маркер группы с номером N она удалила
//     бы как коллекцию N — чужую. Вид moved.* они доудаляют правильно.
//  2. Удаление — в фоне, бережным темпом (BatchPacer: пакет около секунды и пауза той же длины):
//     процессор и запись в базу заняты вполовину, правка человека в той же базе ждет не дольше
//     пакета. Маркер отмечается в каждом пакете и снимается в конце.
//
// Выход из программы посреди удаления оставляет маркер: цель остается скрытой, а уборка при
// монтировании (SweepPendingCopies) доудаляет остаток. Сбой второго шага маркер тоже не снимает:
// человек удаление подтвердил, часть данных уже удалена, и показать половину коллекции хуже, чем
// доудалить ее при следующем подключении базы.
public partial class ConstructorRepository
{
    /// <summary>Отмеченное к удалению (шаг 1): коллекция или ветка группы и ее маркер.</summary>
    public sealed class DeleteMark
    {
        internal DeleteMark(string dbPath, bool group, int id, PendingCopy pending)
        {
            DbPath = dbPath; Group = group; Id = id; Pending = pending;
        }

        internal string      DbPath  { get; }
        public   bool        Group   { get; }
        public   int         Id      { get; }
        internal PendingCopy Pending { get; }
    }

    /// <summary>Удаление в фоне прервано: цель скрыта, остаток удалит уборка при следующем подключении.</summary>
    public sealed class DeleteIncompleteException(Exception inner)
        : InvalidOperationException("Удаление прервано. Остаток удалится при следующем подключении базы.", inner);

    /// <summary>Шаг 1 для коллекции: проверки и маркер «удаляется» на отдельном подключении.
    /// <paramref name="collectionsTogether"/> — коллекции той же операции: ссылки из них запрету
    /// удаления не мешают.</summary>
    public DeleteMark MarkCollectionForDelete(int collectionId, IReadOnlyCollection<int>? collectionsTogether = null)
    {
        Demand(PermAction.DeleteCollection, collectionId);
        using var ctx = db.Fork();
        var repo = OpenStructureOperation(ctx);
        repo.Demand(PermAction.DeleteCollection, collectionId);
        repo.EnsureDeleteAllowedForCollections([collectionId], collectionsTogether);
        var pending = repo.BeginPendingInOwnTransaction(PendingKind.MovedCollection, collectionId);
        return new DeleteMark(db.DbPath, group: false, collectionId, pending);
    }

    /// <summary>Шаг 1 для группы со всей веткой (см. <see cref="MarkCollectionForDelete"/>).</summary>
    public DeleteMark MarkGroupForDelete(int groupId, IReadOnlyCollection<int>? collectionsTogether = null)
    {
        Demand(PermAction.DeleteCollection);
        using var guard = new MoveSourceGuard(db.DbPath, MountedBaseId, groupId, group: true);
        var ctx = guard.Context;
        var repo = CreateStructureRepository(ctx);
        CheckStructureAccess(ctx, repo.Permissions, write: true);
        var colIds = repo.CollectionIdsInGroup(groupId);
        if (collectionsTogether is not null && !colIds.ToHashSet().IsSubsetOf(collectionsTogether))
            throw new DbUpdateConcurrencyException("Состав группы изменился. Повторите удаление.");
        repo.Demand(PermAction.DeleteCollection);
        foreach (var id in colIds) repo.Demand(PermAction.DeleteCollection, id);
        repo.EnsureDeleteAllowedForCollections(colIds, collectionsTogether);
        var pending = BeginPending(ctx, PendingKind.MovedGroup, groupId);
        guard.Commit();
        return new DeleteMark(db.DbPath, group: true, groupId, pending);
    }

    /// <summary>
    /// Шаг 2: удалить отмеченное пакетами на отдельном подключении (безопасно из Task.Run).
    /// <paramref name="gentle"/> — бережный темп и пониженный приоритет потока; без него — полный
    /// темп, как у прежнего удаления. <paramref name="progress"/> — нарастающее число удаленных
    /// записей. Сбой — <see cref="DeleteIncompleteException"/>, маркер остается (см. шапку файла).
    /// </summary>
    public void DeleteMarked(DeleteMark mark, IProgress<int>? progress = null, bool gentle = true,
                             Action<long>? volume = null)
    {
        if (!string.Equals(mark.DbPath, db.DbPath, StringComparison.Ordinal))
            throw new InvalidOperationException("Отметка удаления относится к другой базе.");

        var thread   = Thread.CurrentThread;
        var priority = thread.Priority;
        if (gentle) thread.Priority = ThreadPriority.BelowNormal;
        try
        {
            using var ctx = db.Fork();
            ctx.ApplyBulkPerformancePragmas();
            var repo = OpenStructureOperation(ctx);
            // Права и запрет удаления проверены на шаге 1, и маркер с тех пор скрывает цель.
            if (mark.Group)
                repo.DeleteGroupData(mark.Id, progress, batchSize: null, log: true, collectionsTogether: null,
                                     enforceRestrict: false, gentle, mark.Pending, volume);
            else
                repo.DeleteCollectionData(mark.Id, progress, batchSize: null, log: true, collectionsTogether: null,
                                          enforceRestrict: false, gentle, mark.Pending, volume);
            DropPending(ctx, mark.Pending);
        }
        catch (PendingLostException)
        {
            // Маркер забрала уборка другого подключения (сочла удаление брошенным) — доудаляет она.
            Serilog.Log.Information("Удаление {Kind:l} {Id} в {Db:l} продолжает уборка другого подключения",
                                    mark.Pending.Key, mark.Id, db.DisplayPath);
        }
        catch (Exception ex)
        {
            // Маркер больше не «идущий»: повторное монтирование базы в этом же процессе доудалит остаток.
            ActivePending.TryRemove(mark.Pending.Key, out _);
            throw new DeleteIncompleteException(ex);
        }
        finally
        {
            if (gentle) thread.Priority = priority;
        }
    }

    /// <summary>Отказаться от отметки до удаления (шаг 2 не начинался): цель снова видна.</summary>
    public void UnmarkForDelete(DeleteMark mark)
    {
        using var ctx = db.Fork();
        DropPending(ctx, mark.Pending);
    }

    // Что скрыто от списков: цели всех маркеров — то, что удаляется (moved.*: удаление в фоне и
    // исходник переноса), и копии, которые еще заполняются (дубль, перенос в эту базу). Недописанную
    // копию прежде было видно: ее открывали пустой, могли в нее записать, а сбой дубля удалял ее
    // вместе с этими правками. Копия появляется, когда операция снимает маркер (последняя транзакция
    // копии), брошенную убирает уборка при подключении базы. Маркеров обычно нет, и запрос по ключу
    // db_meta стоит долю миллисекунды.
    private (HashSet<int> Collections, HashSet<int> Groups)? Vanishing()
    {
        var values = PendingMarkers().ToList();
        if (values.Count == 0) return null;
        var collections = new HashSet<int>();
        var groups      = new HashSet<int>();
        foreach (var row in values)
        {
            if (IsLegacyPending(row.Key) && int.TryParse(row.Value, out var old))
            {
                (row.Key == PendingGroupKey ? groups : collections).Add(old);
                continue;
            }
            PendingValue? v;
            try { v = System.Text.Json.JsonSerializer.Deserialize<PendingValue>(row.Value, PendingJson); }
            catch (System.Text.Json.JsonException) { continue; }
            if (v is null) continue;
            if (v.Kind is PendingKind.MovedGroup or PendingKind.DuplicateGroup or PendingKind.MoveGroup) groups.Add(v.Target);
            else if (v.Kind is PendingKind.MovedCollection or PendingKind.DuplicateCollection or PendingKind.MoveCollection)
                collections.Add(v.Target);
        }
        return (collections, groups);
    }

    // Открытая до начала переноса карточка может оставаться у другого пользователя.
    // Подтверждать изменения в уже перенесенной или недописанной копии нельзя.
    private void RequireEditableCollection(int id)
    {
        if (Vanishing() is not { } gone) return;
        if (gone.Collections.Contains(id) || gone.Groups.Count > 0 && GetCollection(id) is null)
            throw new Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException(
                "Коллекция переносится или удаляется. Обновите список коллекций.");
    }

    // Чтение разделов и уведомлений не всегда идет от дерева. Запрос по маркерам
    // нужен и для старого набора галочек, и для режима «все коллекции».
    private HashSet<int>? VanishingCollectionIds()
    {
        if (Vanishing() is not { } gone) return null;
        var ids = gone.Collections;
        if (gone.Groups.Count == 0) return ids;
        var groups = VanishingSubtrees(gone.Groups,
            db.DbGroups.AsNoTracking().Select(g => new { g.Id, g.ParentId })
                .AsEnumerable().Select(g => (g.Id, g.ParentId)));
        ids.UnionWith(db.DbCollections.AsNoTracking()
            .Where(c => c.GroupId.HasValue && groups.Contains(c.GroupId.Value)).Select(c => c.Id));
        return ids;
    }

    // Группы скрытых веток со всеми вложенными.
    private static HashSet<int> VanishingSubtrees(HashSet<int> roots, IEnumerable<(int Id, int? ParentId)> groups)
    {
        var hidden = new HashSet<int>(roots);
        if (hidden.Count == 0) return hidden;
        var children = groups.Where(g => g.ParentId is not null).ToLookup(g => g.ParentId!.Value, g => g.Id);
        var queue = new Queue<int>(hidden);
        while (queue.Count > 0)
            foreach (var child in children[queue.Dequeue()])
                if (hidden.Add(child)) queue.Enqueue(child);
        return hidden;
    }

    private List<DbGroup> WithoutVanishing(List<DbGroup> groups)
    {
        if (Vanishing() is not { } gone || gone.Groups.Count == 0) return groups;
        var hidden = VanishingSubtrees(gone.Groups, groups.Select(g => (g.Id!.Value, g.ParentId)));
        return groups.Where(g => !hidden.Contains(g.Id!.Value)).ToList();
    }

    private List<DbCollection> WithoutVanishing(List<DbCollection> collections)
    {
        if (Vanishing() is not { } gone) return collections;
        var hidden = gone.Groups.Count == 0 ? gone.Groups
            : VanishingSubtrees(gone.Groups, db.DbGroups.AsNoTracking().Select(g => new { g.Id, g.ParentId })
                                                .AsEnumerable().Select(g => (g.Id, g.ParentId)));
        return collections.Where(c => !gone.Collections.Contains(c.Id!.Value)
                                      && !(c.GroupId is int g && hidden.Contains(g))).ToList();
    }
}
