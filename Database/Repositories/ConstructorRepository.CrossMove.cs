using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using SmartBase.Database.Entities;

namespace SmartBase.Database.Repositories;

// ── Generic-перенос коллекции/группы между БД РАЗНЫХ провайдеров (SQLite ↔ PG, PG ↔ PG) ──
//
// ATTACH существует только у SQLite, поэтому для пар с PostgreSQL перенос идет на ДВУХ
// независимых подключениях: источник читается keyset-страницами в консистентном снимке
// (одна read-транзакция на все чтение), приемник пишется пакетами — записи prepared-вставкой
// с RETURNING Id (точная карта id без допущения непрерывности), значения/проекция/строчные
// UI-таблицы — multi-row INSERT'ами по карте. Контракт тот же, что у ATTACH-переноса
// (см. MoveCollectionIsolated): копируется все, включая UI-настройки; копия и удаление
// источника раздельны, с компенсацией при сбое удаления.
//
// Копия коммитится ПО ПАКЕТАМ, поэтому выход из программы посреди нее оставил бы частичную копию
// в приемнике. Против этого — маркер операции в db_meta приемника (ConstructorRepository.Pending):
// ставится вместе с шеллом, владелец отмечается в каждом пакете, снимается вместе с уникализацией
// имени; уборка при монтировании (SweepUnfinishedCrossMove) удаляет брошенную копию. Источник не
// трогается до полного завершения копии — после сбоя копии он всегда цел. Удаление источника —
// под своим маркером в источнике (DeleteMovedSource).
public partial class ConstructorRepository
{
    // Прежние маркеры (один на базу, без владельца). Новые сборки их не пишут, а оставленные
    // старой сборкой уборка убирает, как раньше.
    private const string PendingCollectionKey = "crossmove.pending.collection";
    private const string PendingGroupKey      = "crossmove.pending.group";

    // Записей на страницу чтения источника и пакет приемника generic-копии.
    private const int GenericBatch = 10_000;

    // У широких коллекций число значений в одной порции может быть в тысячу
    // раз больше числа записей. В PostgreSQL значения идут потоком в COPY,
    // но размер таблиц перехода для триггеров по-прежнему зависит от порции.
    // Для SQLite держим меньшую порцию до захвата блокировки приемника.
    internal static int MovePageSize(int requested, int fields, bool toPostgres)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requested);
        var cells = toPostgres ? 1_000_000 : 200_000;
        return Math.Min(requested, Math.Clamp(cells / Math.Max(1, fields), 1, GenericBatch));
    }

    // Перенос коллекции между провайдерами: копия в приемник (this) под маркером → уникализация
    // имени и снятие маркера одной транзакцией → удаление из источника на отдельном подключении
    // (DeleteMovedSource: откат копии — только пока исходник не тронут).
    private int MoveCollectionGeneric(string sourceDbPath, int srcCollectionId, int? targetGroupId,
                                      IProgress<int>? progress, int? batchSize, int sourceDbId, int targetDbId,
                                      Action<DeleteMark>? deferSourceDelete, string? requestedName)
    {
        using var targetCtx = db.Fork();
        targetCtx.ApplyBulkPerformancePragmas();
        var target = new ConstructorRepository(targetCtx);

        using var guard = new MoveSourceGuard(sourceDbPath, sourceDbId, srcCollectionId, group: false);
        // В PostgreSQL снимок начинаем после захвата замков: правка, успевшая до
        // захвата, попадет в копию. У SQLite резерв записи уже держит нужный снимок.
        using var snapshot = guard.Context.IsPostgres ? new AppDbContext(sourceDbPath) : null;
        using var sourceSnapshot = snapshot?.Database.BeginTransaction(IsolationLevel.RepeatableRead);
        var srcCtx = snapshot ?? guard.Context;
        var source = new ConstructorRepository(srcCtx);
        using var relationCopy = target.BeginRelationCopy(sourceDbId, targetDbId, crossDatabase: true);

        var (newColId, recCount, pending) = CopyCollectionGeneric(srcCtx, targetCtx, target,
            srcCollectionId, targetGroupId, progress, 0, batchSize ?? GenericBatch, relationCopy);
        if (newColId == 0) return 0;

        // Копия полная: имя на месте и маркер снят одной транзакцией — дальше копия постоянная, и
        // только теперь трогаем источник. Маркер забрала уборка соседа (сочла копию брошенной) —
        // PendingLostException, копию удаляет она, источник цел.
        try
        {
            PrepareMoveFile(targetCtx);
            using var tx = targetCtx.Database.BeginTransaction();
            RequireMoveCommit(targetCtx);
            target.CompleteRelationCopy(relationCopy, source);
            target.SetMovedCollectionName(newColId, targetGroupId, requestedName);
            FinishPending(targetCtx, pending!);
            target.WatchPublishedCopy(deferSourceDelete is null);
            tx.Commit();
            sourceSnapshot?.Commit();
        }
        catch (Exception ex) when (ex is not PendingLostException)
        {
            DiscardFailedCopy(targetCtx, pending, () => target.DeleteCollectionData(newColId, log: false, enforceRestrict: false));
            throw;
        }

        target.RefreshStatsPg(recCount);
        DeleteMovedSource(target, guard, srcCollectionId, group: false, newColId, progress, recCount, batchSize,
                          deferSourceDelete);
        LogMoved(target, "collection", target.CollectionNameOf(newColId) ?? "", recCount);
        return newColId;
    }

    // Перенос группы со всей веткой между провайдерами: структура групп клонируется через EF
    // (строк мало), коллекции — поколлекционно generic-копией с накоплением прогресса. Один
    // маркер на корневую группу покрывает всю ветку (уборка удалит ее целиком).
    private int MoveGroupGeneric(string sourceDbPath, int srcGroupId, int? targetParentId,
                                 IProgress<int>? progress, int? batchSize, int sourceDbId, int targetDbId,
                                 Action<DeleteMark>? deferSourceDelete, IReadOnlyCollection<int> checkedIds,
                                 string? requestedName)
    {
        using var targetCtx = db.Fork();
        targetCtx.ApplyBulkPerformancePragmas();
        var target = new ConstructorRepository(targetCtx);

        using var guard = new MoveSourceGuard(sourceDbPath, sourceDbId, srcGroupId, group: true, expected: checkedIds);
        // В PostgreSQL снимок начинаем после захвата замков: правка, успевшая до
        // захвата, попадет в копию. У SQLite резерв записи уже держит нужный снимок.
        using var snapshot = guard.Context.IsPostgres ? new AppDbContext(sourceDbPath) : null;
        using var sourceSnapshot = snapshot?.Database.BeginTransaction(IsolationLevel.RepeatableRead);
        var srcCtx = snapshot ?? guard.Context;
        var source = new ConstructorRepository(srcCtx);
        using var relationCopy = target.BeginRelationCopy(sourceDbId, targetDbId, crossDatabase: true);

        int newRootId;
        long total = 0;
        var map = new Dictionary<int, int>();   // старый id группы → новый
        PendingCopy pending;

        // Корень + маркер — одной транзакцией приемника: сбой между ними невозможен.
        using (var tx = targetCtx.Database.BeginTransaction())
        {
            newRootId = CloneOneGroup(srcCtx, targetCtx, srcGroupId, targetParentId, map);
            pending   = BeginPending(targetCtx, PendingKind.MoveGroup, newRootId);
            tx.Commit();
        }

        try
        {
            // Остальная структура ветки (EF, строк мало).
            CloneGroupChildren(srcCtx, targetCtx, srcGroupId, newRootId, map);

            // Коллекции ветки — по очереди, с общим % (как CopyGroupFromAttached).
            var srcGroupIds = map.Keys.ToList();
            var cols = srcCtx.DbCollections.AsNoTracking()
                .Where(c => c.GroupId != null && srcGroupIds.Contains(c.GroupId.Value))
                .OrderBy(c => c.GroupId).ThenBy(c => c.Position)
                .Select(c => new { c.Id, GroupId = c.GroupId!.Value })
                .ToList();
            foreach (var col in cols)
            {
                var (_, rc, _) = CopyCollectionGeneric(srcCtx, targetCtx, target,
                    col.Id, map[col.GroupId], progress, total, batchSize ?? GenericBatch, relationCopy, pending);
                total += rc;
            }

            // Ветка полная: имя корня и снятие маркера — одной транзакцией (см. MoveCollectionGeneric).
            PrepareMoveFile(targetCtx);
            using var tx = targetCtx.Database.BeginTransaction();
            RequireMoveCommit(targetCtx);
            target.CompleteRelationCopy(relationCopy, source);
            target.SetMovedGroupName(newRootId, targetParentId, requestedName);
            FinishPending(targetCtx, pending);
            target.WatchPublishedCopy(deferSourceDelete is null);
            tx.Commit();
            sourceSnapshot?.Commit();
        }
        catch (Exception ex) when (ex is not PendingLostException)
        {
            // Сбой на фазе копии: убираем частичную ветку из приемника (не вышло — доудалит уборка).
            DiscardFailedCopy(targetCtx, pending, () => target.DeleteGroupData(newRootId, log: false, enforceRestrict: false));
            throw;
        }

        target.RefreshStatsPg(total);
        DeleteMovedSource(target, guard, srcGroupId, group: true, newRootId, progress, total, batchSize,
                          deferSourceDelete);
        var movedName = targetCtx.DbGroups.Where(g => g.Id == newRootId)
                                          .Select(g => g.Name).FirstOrDefault() ?? "";
        LogMoved(target, "group", movedName, total);
        return newRootId;
    }

    // ── Удаление исходника после полной копии (оба пути переноса) ───────────────

    /// <summary>Перенос не закончен: копия в приемнике полная, а исходник удален не до конца.</summary>
    internal sealed class MoveIncompleteException(Exception inner, bool confirmed = true)
        : InvalidOperationException(confirmed
            ? "Копия готова. Очистка исходной базы продолжится при следующем подключении."
            : "Копия готова. Удаление исходника не подтверждено. Проверьте обе базы перед повтором переноса.", inner);

    // Удалить перенесенное из источника. Копия в приемнике к этому моменту постоянная (ее маркер снят).
    // В источнике на время удаления — свой маркер «доудалить» (PendingKind.Moved*): выход из программы
    // посреди удаления оставил бы часть исходных записей рядом с полной копией, их доудалит уборка при
    // монтировании источника. Сбой удаления:
    //  • в источнике и в копии все на месте — возможна компенсация. Сначала снимается маркер
    //    источника, и только если снят: иначе уборка удалила бы исходник при уже удаленной копии;
    //  • исходника уже нет — перенос состоялся, сбой был после удаления;
    //  • удален частично (или источник не прочитать) — копия остается: удалить ее после того, как
    //    исходник начали удалять, значит потерять данные в обеих базах. Остаток доудалит уборка.
    // progressBase — сдвиг прогресса (удаление идет второй половиной полосы); batchSize — постоянный
    // размер пакета удаления (тесты, стенды), без него — по времени.
    //
    // defer — удаление исходника в фоне (ConstructorRepository.BackgroundDelete): здесь только
    // проверка запрета и маркер, который сразу скрывает исходник из списков, а отметку получает
    // вызывающий и удаляет ее DeleteMarked. Сбой при передаче в очередь или во время
    // фонового удаления копию не трогает — исходник скрыт, остаток доудалит уборка.
    private static void DeleteMovedSource(ConstructorRepository target, MoveSourceGuard guard, int srcId,
                                          bool group, int copyId, IProgress<int>? progress, long progressBase,
                                          int? batchSize, Action<DeleteMark>? defer = null)
    {
        var sourceDbPath = guard.Path;
        var srcCtx = guard.Context;
        var src    = new ConstructorRepository(srcCtx);
        var before = src.MovedSourceState(srcId, group);
        PendingCopy? mark = null;
        try
        {
            src.EnsureDeleteAllowedForCollections(group ? src.CollectionIdsInGroup(srcId) : [srcId], null, move: true);
            mark = BeginPending(srcCtx, group ? PendingKind.MovedGroup : PendingKind.MovedCollection, srcId);
            guard.Commit();
            if (defer is not null)
            {
                defer(new DeleteMark(sourceDbPath, group, srcId, mark));
                return;
            }
            if (group) src.DeleteGroupData(srcId, new BaseProgress(progress, progressBase), batchSize);
            else       src.DeleteCollectionData(srcId, new BaseProgress(progress, progressBase), batchSize);
            DropPending(srcCtx, mark);
        }
        catch (Exception ex)
        {
            // Маркер больше не «идущий»: повторное монтирование источника в этом же процессе уберет остаток.
            if (mark is not null) ActivePending.TryRemove(mark.Key, out _);
            // После неизвестного исхода COMMIT нельзя компенсировать удалением готовой
            // копии: на сервере вполне мог сохраниться маркер на удаление источника.
            // Когда программа передает удаление в фон, копия уже доступна другим
            // пользователям. Ошибка диспетчера не должна откатить их новые правки.
            if (defer is not null || guard.AttemptedCommit && !guard.Confirmed)
                throw new MoveIncompleteException(ex, guard.Confirmed);
            (bool Exists, long Records, int Collections)? after;
            try { after = src.MovedSourceState(srcId, group); }
            catch { after = null; }

            if (after == before && before.Exists)
            {
                if (mark is null || RemovePendingStrict(srcCtx, mark))
                {
                    if (!target.UndoUnchangedCopy(copyId, group))
                        throw new MoveIncompleteException(ex, confirmed: false);
                    throw;
                }
            }
            if (after is { Exists: false })
            {
                DropPending(srcCtx, mark);
                Serilog.Log.Warning(ex, "Перенос: исходник в {Db:l} удален, сбой после удаления", srcCtx.DisplayPath);
                return;
            }
            throw new MoveIncompleteException(ex);
        }
        finally { target.ReleasePublishedCopy(); }
    }

    // Что осталось от переносимого в источнике: есть ли сама коллекция (корень ветки), сколько
    // записей и коллекций. По нему DeleteMovedSource отличает «ничего не удалено» от частичного удаления.
    private (bool Exists, long Records, int Collections) MovedSourceState(int id, bool group)
    {
        if (!group)
        {
            var exists = db.DbCollections.Any(c => c.Id == id);
            return (exists, db.DbRecords.LongCount(r => r.CollectionId == id), exists ? 1 : 0);
        }
        if (!db.DbGroups.Any(g => g.Id == id)) return (false, 0, 0);
        var (collections, records) = CountGroupSubtree(id);
        return (true, records, collections);
    }

    // Снять маркер строго: true — маркера больше нет, false — не вышло или его забрала уборка.
    private static bool RemovePendingStrict(AppDbContext ctx, PendingCopy p)
    {
        try
        {
            // После удаления копии откат этого изменения при отключении
            // питания оставил бы в источнике подтверждение будущего удаления.
            if (ctx.Database.CurrentTransaction is not null) return false;
            PrepareMoveFile(ctx);
            using var tx = ctx.Database.BeginTransaction();
            RequireMoveCommit(ctx);
            var old = p.Value;
            if (ctx.DbMeta.Where(m => m.Key == p.Key && m.Value == old).ExecuteDelete() != 1) return false;
            tx.Commit();
            return true;
        }
        catch { return false; }
    }

    // Журнал «перенес» в приемнике — после того, как перенос состоялся: сбой записи журнала не
    // должен выглядеть сбоем переноса (и тем более запускать откат).
    private static void LogMoved(ConstructorRepository target, string targetType, string name, long count)
    {
        try { target.LogNow("move", targetType, name, count: count); }
        catch (Exception ex) { Serilog.Log.Warning(ex, "Перенос состоялся, но запись в журнал не удалась"); }
    }

    // ── Движок generic-копии одной коллекции ────────────────────────────────────

    // Копия одной коллекции src → tgt. Возвращает (id новой коллекции, число записей, маркер).
    // pending — маркер ветки при переносе группы (ее целиком покрывает групповой маркер); без него
    // копия ставит свой (PendingKind.MoveCollection) и возвращает его НЕснятым: снимает вызывающий
    // вместе с уникализацией имени, перед удалением источника. Владелец отмечается в каждом пакете.
    private (int NewColId, long RecCount, PendingCopy? Pending) CopyCollectionGeneric(AppDbContext srcCtx, AppDbContext tgtCtx,
        ConstructorRepository target, int srcCollectionId, int? targetGroupId,
        IProgress<int>? progress, long progressBase, int batchSize, RelationCopyMap relationCopy,
        PendingCopy? pending = null)
    {
        var ownPending = pending is null;
        // Снимок открыт вызывающим на всю коллекцию или ветку: поздняя коллекция может быть
        // целью ребра первой. Повторная транзакция здесь разорвала бы общий снимок ветки.
        var srcConn = srcCtx.Database.GetDbConnection();
        var srcDbTx = srcCtx.Database.CurrentTransaction?.GetDbTransaction()
            ?? throw new InvalidOperationException("Копирование коллекции требует общего снимка источника.");

        var srcCol = srcCtx.DbCollections.AsNoTracking().FirstOrDefault(c => c.Id == srcCollectionId);
        if (srcCol is null) return (0, 0, pending);

        var srcFields = srcCtx.DbFields.AsNoTracking()
            .Where(f => f.CollectionId == srcCollectionId).OrderBy(f => f.Id).ToList();
        var recCount = srcCtx.DbRecords.LongCount(r => r.CollectionId == srcCollectionId);

        // 1) Шелл в приемнике: коллекция + поля + маркер — одной транзакцией (маркер
        //    гарантированно переживает любой сбой заливки).
        int newColId;
        var fieldMap = new Dictionary<int, int>(srcFields.Count);
        using (var tx = tgtCtx.Database.BeginTransaction())
        {
            var maxPos = tgtCtx.DbCollections.Select(c => (int?)c.Position).Max() ?? 0;
            var copy = new DbCollectionEntity
            {
                Name = srcCol.Name, GroupId = targetGroupId,
                Position = maxPos + 1000, Icon = srcCol.Icon, Color = srcCol.Color,
            };
            tgtCtx.DbCollections.Add(copy);
            tgtCtx.SaveChanges();
            newColId = copy.Id;

            var copies = new List<DbFieldEntity>(srcFields.Count);
            foreach (var f in srcFields)
            {
                var nf = new DbFieldEntity
                {
                    CollectionId = newColId, Name = f.Name, FieldType = f.FieldType,
                    ConfigJson = f.ConfigJson, Position = f.Position,
                    IsCalStart = f.IsCalStart, IsCalEnd = f.IsCalEnd,
                    IsSystem = f.IsSystem, IsRequired = f.IsRequired,
                    IsTaskExec = f.IsTaskExec, IsTaskAssigner = f.IsTaskAssigner,
                    IsTaskStatus = f.IsTaskStatus, IsDescription = f.IsDescription,
                    IsDocFile = f.IsDocFile, IsDocType = f.IsDocType,
                };
                copies.Add(nf);
            }
            // Один вызов SaveChanges на все столбцы. По номеру в списке берем
            // именно тот объект, которому провайдер присвоил новый ключ.
            tgtCtx.DbFields.AddRange(copies);
            tgtCtx.SaveChanges();
            for (var i = 0; i < copies.Count; i++) fieldMap.Add(srcFields[i].Id, copies[i].Id);
            relationCopy.AddCollection(srcCollectionId, newColId, fieldMap, recCount);
            pending ??= BeginPending(tgtCtx, PendingKind.MoveCollection, newColId);
            tx.Commit();
        }

        try
        {
            // 2) Пакетный цикл: keyset-страница записей из источника (row-value сик по индексу
            //    (CollectionId, Position) — портативен и на SQLite ≥3.15, и на PG), на пакет —
            //    одна транзакция приемника: записи prepared-вставкой с RETURNING Id, затем
            //    значения/проекция/строчные UI-таблицы multi-row INSERT'ами через карту id.
            var take = MovePageSize(batchSize, fieldMap.Count, tgtCtx.IsPostgres);
            // Источник и приемник на разных подключениях. Для PostgreSQL читаем
            // строки непосредственно в COPY. Перед записью в SQLite сначала
            // дочитываем порцию, чтобы не ждать сеть под блокировкой файла.
            IEnumerable<T> Read<T>(IEnumerable<T> data) => tgtCtx.IsPostgres ? data : data.ToList();
            long processed = 0;
            int prevPos = int.MinValue, prevId = 0;
            while (processed < recCount)
            {
                var page = ReadRecordsPage(srcConn, srcDbTx, srcCollectionId, prevPos, prevId, take);
                if (page.Count == 0) break;

                var oldIds = page.Select(r => r.OldId).ToList();
                var values   = Read(ReadValuesFor(srcConn, srcDbTx, oldIds));
                var calRows  = Read(ReadCalendarFor(srcConn, srcDbTx, oldIds));
                var heights  = ReadRowHeightsFor(srcConn, srcDbTx, srcCollectionId, oldIds);
                var displays = ReadRecordDisplayFor(srcConn, srcDbTx, srcCollectionId, oldIds);
                var cells    = Read(ReadCellStylesFor(srcConn, srcDbTx, srcCollectionId, oldIds));

                using (Core.BackgroundMetrics.CopyBatch.Measure())
                using (var tx = tgtCtx.Database.BeginTransaction())
                {
                    var recMap = InsertRecordsBatch(tgtCtx, newColId, page);
                    relationCopy.AddRecords(recMap);

                    var valueCount = InsertRows(tgtCtx, "db_field_values", "RecordId, FieldId, Value",
                        values.Select(v => new object[] { recMap[v.RecordId], fieldMap[v.FieldId], v.Value }));

                    var eventCount = InsertRows(tgtCtx,
                        "calendar_index", "RecordId, FieldId, CollectionId, StartIso, EndIso, AllDay",
                        calRows.Select(ci => new object[]
                            { recMap[ci.RecordId], fieldMap[ci.FieldId], newColId, ci.StartIso, ci.EndIso, ci.AllDay }));

                    InsertRows(tgtCtx, "ui_row_heights", "CollectionId, RecordId, Height",
                        heights.Select(h => new object[] { newColId, recMap[h.RecordId], h.Height }));

                    InsertRows(tgtCtx, "record_display",
                        "CollectionId, RecordId, Visible, Level, Bg, Fg, HAlign, VAlign, BgAt, FgAt, HAlignAt, VAlignAt",
                        displays.Select(d => new object?[]
                            { newColId, recMap[d.RecordId], d.Visible, d.Level, d.Bg, d.Fg, d.HAlign, d.VAlign,
                              d.BgAt, d.FgAt, d.HAlignAt, d.VAlignAt }));

                    // Key ремапится на новый id поля — как у column_meta ниже; «__title__» едет как есть.
                    InsertRows(tgtCtx, "cell_style", "CollectionId, RecordId, Key, Bg, Fg, HAlign, VAlign",
                        cells.Select(c => new object?[]
                            { newColId, recMap[c.RecordId], RemapColumnKey(c.Key, fieldMap), c.Bg, c.Fg, c.HAlign, c.VAlign }));

                    relationCopy.NoteMoveData(valueCount, eventCount);
                    BeatPending(tgtCtx, pending);
                    tx.Commit();
                }

                processed += page.Count;
                prevPos = page[^1].Position;
                prevId  = (int)page[^1].OldId;
                progress?.Report((int)(progressBase + Math.Min(processed, recCount)));
            }
            if (processed != recCount)
                throw new CopyChangedException("Не все записи прочитаны при переносе. Исходная коллекция сохранена.");
            if (recCount == 0) progress?.Report((int)progressBase);

            // 3) UI-настройки уровня коллекции (строк мало — EF): режим просмотра,
            //    порядок/видимость/подписи/цвет/ширина колонок (числовые ключи — новый id
            //    поля). Ширины едут аспектом column_meta.Width; копирование легаси-таблицы
            //    ui_col_widths оставлено ради старых баз.
            using (var tx = tgtCtx.Database.BeginTransaction())
            {
                foreach (var w in srcCtx.UiColWidths.AsNoTracking().Where(w => w.CollectionId == srcCollectionId).ToList())
                    if (fieldMap.TryGetValue(w.FieldId, out var nfid))
                        tgtCtx.UiColWidths.Add(new UiColWidthEntity
                            { CollectionId = newColId, FieldId = nfid, Width = w.Width });

                foreach (var s in srcCtx.UiCollectionSettings.AsNoTracking().Where(s => s.CollectionId == srcCollectionId).ToList())
                    tgtCtx.UiCollectionSettings.Add(new UiCollectionSettingEntity
                        { CollectionId = newColId, ColResize = s.ColResize, RowResize = s.RowResize, ViewMode = s.ViewMode });

                foreach (var cm in srcCtx.ColumnMeta.AsNoTracking().Where(m => m.CollectionId == srcCollectionId).ToList())
                    tgtCtx.ColumnMeta.Add(new ColumnMetaEntity
                    {
                        CollectionId = newColId, Key = RemapColumnKey(cm.Key, fieldMap), Position = cm.Position,
                        Visible = cm.Visible, Level = cm.Level, DisplayName = cm.DisplayName,
                        Bg = cm.Bg, Fg = cm.Fg, Width = cm.Width, HAlign = cm.HAlign, VAlign = cm.VAlign,
                        BgAt = cm.BgAt, FgAt = cm.FgAt, HAlignAt = cm.HAlignAt, VAlignAt = cm.VAlignAt,
                        InList = cm.InList, OnCard = cm.OnCard,
                    });
                tgtCtx.SaveChanges();
                BeatPending(tgtCtx, pending);
                tx.Commit();
            }
        }
        catch (Exception ex) when (ex is not PendingLostException)
        {
            // Сбой заливки: убираем частичную копию сразу (не вышло — доудалит уборка по маркеру).
            // Маркер забрала уборка соседа — копию удаляет она.
            DiscardFailedCopy(tgtCtx, pending, () => target.DeleteCollectionData(newColId, log: false, enforceRestrict: false),
                              dropMarker: ownPending);
            throw;
        }

        return (newColId, recCount, pending);
    }

    /// <summary>
    /// Уборка незавершенных массовых копий при монтировании: выход из программы посреди пакетной
    /// заливки (дубль, перенос между базами) оставляет частичную копию под маркером операции
    /// (ConstructorRepository.Pending) — брошенную удаляем (источник не тронут, его данные целы), а
    /// прерванное удаление исходника после полной копии — доудаляем. Затем маркеры прежних сборок
    /// (crossmove.pending.*, duplicate.pending.collection). Сбой уборки не валит монтирование:
    /// маркер остается, доудалим в следующий раз.
    /// </summary>
    public bool SweepUnfinishedCrossMove()
    {
        var clean = true;
        try { SweepPendingCopies(); }
        catch (Exception ex)
        {
            clean = false;
            Serilog.Log.Warning(ex, "Уборка незавершенных копий в {Db:l} не удалась — повтор при следующем монтировании", db.DisplayPath);
        }
        try
        {
            if (int.TryParse(GetMeta(db, PendingCollectionKey), out var colId))
            {
                Serilog.Log.Warning("Незавершенный перенос в {Db:l}: найден маркер {Key:l} — частичная копия коллекции {Id} удаляется",
                                    db.DisplayPath, PendingCollectionKey, colId);
                DeleteCollectionData(colId, log: false, enforceRestrict: false);
                RemoveMeta(db, PendingCollectionKey);
                Serilog.Log.Information("Незавершенный перенос в {Db:l}: частичная копия коллекции {Id} удалена", db.DisplayPath, colId);
            }
            if (int.TryParse(GetMeta(db, PendingDuplicateKey), out var dupId))
            {
                Serilog.Log.Warning("Незавершенный дубль в {Db:l}: найден маркер {Key:l} — частичная копия коллекции {Id} удаляется",
                                    db.DisplayPath, PendingDuplicateKey, dupId);
                DeleteCollectionData(dupId, log: false, enforceRestrict: false);
                RemoveMeta(db, PendingDuplicateKey);
                Serilog.Log.Information("Незавершенный дубль в {Db:l}: частичная копия коллекции {Id} удалена", db.DisplayPath, dupId);
            }
            if (int.TryParse(GetMeta(db, PendingGroupKey), out var grpId))
            {
                Serilog.Log.Warning("Незавершенный перенос в {Db:l}: найден маркер {Key:l} — частичная копия группы {Id} удаляется",
                                    db.DisplayPath, PendingGroupKey, grpId);
                DeleteGroupData(grpId, log: false, enforceRestrict: false);
                RemoveMeta(db, PendingGroupKey);
                Serilog.Log.Information("Незавершенный перенос в {Db:l}: частичная копия группы {Id} удалена", db.DisplayPath, grpId);
            }
        }
        catch (Exception ex)
        {
            // Маркер остается — доудалим при следующем монтировании; след в журнале нужен,
            // иначе частичная копия живет в базе молча.
            Serilog.Log.Warning(ex, "Очистка незавершенного переноса в {Db:l} не удалась, повтор при следующем подключении", db.DisplayPath);
            return false;
        }
        return clean;
    }

    // ── Клонирование структуры групп (EF, строк мало) ───────────────────────────

    private static int CloneOneGroup(AppDbContext src, AppDbContext tgt, int srcGroupId,
                                     int? targetParentId, Dictionary<int, int> map)
    {
        var g = src.DbGroups.AsNoTracking().First(x => x.Id == srcGroupId);
        var maxPos = tgt.DbGroups.Where(x => x.ParentId == targetParentId)
                        .Select(x => (int?)x.Position).Max() ?? 0;
        var copy = new DbGroupEntity { Name = g.Name, ParentId = targetParentId, Position = maxPos + 1000 };
        tgt.DbGroups.Add(copy);
        tgt.SaveChanges();
        map[srcGroupId] = copy.Id;
        return copy.Id;
    }

    private static void CloneGroupChildren(AppDbContext src, AppDbContext tgt, int srcGroupId,
                                           int newParentId, Dictionary<int, int> map)
    {
        var children = src.DbGroups.AsNoTracking()
            .Where(x => x.ParentId == srcGroupId).OrderBy(x => x.Position)
            .Select(x => x.Id).ToList();
        foreach (var childId in children)
        {
            var newId = CloneOneGroup(src, tgt, childId, newParentId, map);
            CloneGroupChildren(src, tgt, childId, newId, map);
        }
    }

    // ── Чтение источника (raw, в снимке srcTx) ──────────────────────────────────

    private sealed record RecPage(long OldId, string CreatedAt, int Position,
                                  string? StartDt, string? EndDt, int AllDay,
                                  string Title,
                                  string UpdatedAt, string CreatedBy, string UpdatedBy,
                                  string? Color);

    private static List<RecPage> ReadRecordsPage(System.Data.Common.DbConnection conn,
        System.Data.Common.DbTransaction tx, int collectionId, int afterPos, int afterId, int take)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        // Числа в SQL — int, которые мы формируем сами, поэтому интерполяция безопасна.
        cmd.CommandText = $@"
            SELECT Id, CreatedAt, Position, StartDt, EndDt, AllDay, Title,
                   UpdatedAt, CreatedBy, UpdatedBy, Color
            FROM db_records
            WHERE CollectionId = {collectionId} AND (Position, Id) > ({afterPos}, {afterId})
            ORDER BY Position, Id LIMIT {take}";
        using var r = cmd.ExecuteReader();
        var list = new List<RecPage>(take);
        // Id через Convert: у SQLite INTEGER читается как long, у PG integer — как int.
        while (r.Read())
            list.Add(new RecPage(
                Convert.ToInt64(r.GetValue(0)), r.GetString(1), r.GetInt32(2),
                r.IsDBNull(3) ? null : r.GetString(3),
                r.IsDBNull(4) ? null : r.GetString(4),
                r.GetInt32(5), r.GetString(6),
                r.IsDBNull(7) ? "" : r.GetString(7),
                r.IsDBNull(8) ? "" : r.GetString(8),
                r.IsDBNull(9) ? "" : r.GetString(9),
                r.IsDBNull(10) ? null : r.GetString(10)));
        return list;
    }

    private readonly record struct ValueRow(long RecordId, int FieldId, string Value);
    private readonly record struct CalRow(long RecordId, int FieldId, string StartIso, string EndIso, int AllDay);
    private sealed record HeightRow(long RecordId, int Height);
    private sealed record DisplayRow(long RecordId, int Visible, int Level, string? Bg, string? Fg, string? HAlign, string? VAlign,
                                     long? BgAt, long? FgAt, long? HAlignAt, long? VAlignAt);
    private readonly record struct CellStyleRow(long RecordId, string Key, string? Bg, string? Fg, string? HAlign, string? VAlign);

    // Ключ колонки (column_meta / cell_style) в терминах приемника: числовой ключ — это id
    // поля, его переводим по карте; «__title__» и незнакомые ключи едут как есть.
    private static string RemapColumnKey(string key, Dictionary<int, int> fieldMap) =>
        int.TryParse(key, out var oldFid) && fieldMap.TryGetValue(oldFid, out var nfid)
            ? nfid.ToString()
            : key;

    private static IEnumerable<ValueRow> ReadValuesFor(System.Data.Common.DbConnection conn,
        System.Data.Common.DbTransaction tx, List<long> recordIds)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT RecordId, FieldId, Value FROM db_field_values " +
                          $"WHERE RecordId IN ({string.Join(",", recordIds)})";
        using var r = cmd.ExecuteReader();
        while (r.Read()) yield return new ValueRow(Convert.ToInt64(r.GetValue(0)), r.GetInt32(1), r.GetString(2));
    }

    private static IEnumerable<CalRow> ReadCalendarFor(System.Data.Common.DbConnection conn,
        System.Data.Common.DbTransaction tx, List<long> recordIds)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT RecordId, FieldId, StartIso, EndIso, AllDay FROM calendar_index " +
                          $"WHERE RecordId IN ({string.Join(",", recordIds)})";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            yield return new CalRow(Convert.ToInt64(r.GetValue(0)), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetInt32(4));
    }

    private static List<HeightRow> ReadRowHeightsFor(System.Data.Common.DbConnection conn,
        System.Data.Common.DbTransaction tx, int collectionId, List<long> recordIds)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT RecordId, Height FROM ui_row_heights " +
                          $"WHERE CollectionId = {collectionId} AND RecordId IN ({string.Join(",", recordIds)})";
        using var r = cmd.ExecuteReader();
        var list = new List<HeightRow>();
        while (r.Read()) list.Add(new HeightRow(Convert.ToInt64(r.GetValue(0)), r.GetInt32(1)));
        return list;
    }

    private static List<DisplayRow> ReadRecordDisplayFor(System.Data.Common.DbConnection conn,
        System.Data.Common.DbTransaction tx, int collectionId, List<long> recordIds)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT RecordId, Visible, Level, Bg, Fg, HAlign, VAlign, BgAt, FgAt, HAlignAt, VAlignAt FROM record_display " +
                          $"WHERE CollectionId = {collectionId} AND RecordId IN ({string.Join(",", recordIds)})";
        using var r = cmd.ExecuteReader();
        var list = new List<DisplayRow>();
        while (r.Read())
            list.Add(new DisplayRow(Convert.ToInt64(r.GetValue(0)), r.GetInt32(1), r.GetInt32(2),
                                    TextOrNull(r, 3), TextOrNull(r, 4), TextOrNull(r, 5), TextOrNull(r, 6),
                                    LongOrNull(r, 7), LongOrNull(r, 8), LongOrNull(r, 9), LongOrNull(r, 10)));
        return list;
    }

    // Оформление ячеек страницы записей. Key — строковый («__title__» либо id поля),
    // поэтому ремап на новые id полей делает вызывающий (как у column_meta).
    private static IEnumerable<CellStyleRow> ReadCellStylesFor(System.Data.Common.DbConnection conn,
        System.Data.Common.DbTransaction tx, int collectionId, List<long> recordIds)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT RecordId, Key, Bg, Fg, HAlign, VAlign FROM cell_style " +
                          $"WHERE CollectionId = {collectionId} AND RecordId IN ({string.Join(",", recordIds)})";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            yield return new CellStyleRow(Convert.ToInt64(r.GetValue(0)), r.GetString(1),
                TextOrNull(r, 2), TextOrNull(r, 3), TextOrNull(r, 4), TextOrNull(r, 5));
    }

    private static string? TextOrNull(System.Data.Common.DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    private static long? LongOrNull(System.Data.Common.DbDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToInt64(r.GetValue(i));

    // ── Запись в приемник ───────────────────────────────────────────────────────

    // Записи пакета: точная карта старый id → новый, без допущения непрерывности (на PG
    // identity-последовательность делят все клиенты).
    //  • SQLite — prepared-вставка с RETURNING Id.
    //  • PG — id берутся из самой последовательности одним запросом (nextval выданное никому больше
    //    не отдаст; identity BY DEFAULT принимает явные id — так же делает дубль на PG,
    //    CopyCollectionDataPg), записи уходят потоком COPY. По команде на запись перенос платил
    //    сетевой ход и разбор запроса сервером за каждую запись: на стенде 300 тыс. записей в PG
    //    одни записи шли 31 с, на сервере в сети — задержка сети на каждую.
    private static Dictionary<long, long> InsertRecordsBatch(AppDbContext tgt, int newColId, List<RecPage> page)
    {
        var conn = tgt.Database.GetDbConnection();
        var dbTx = tgt.Database.CurrentTransaction!.GetDbTransaction();
        var map  = new Dictionary<long, long>(page.Count);

        if (conn is Npgsql.NpgsqlConnection pg)
        {
            using (var ids = conn.CreateCommand())
            {
                ids.Transaction = dbTx;
                ids.CommandText = $"SELECT {NextRecordIdPg} FROM generate_series(1, {page.Count})";
                using var r = ids.ExecuteReader();
                var at = 0;
                while (r.Read()) map[page[at++].OldId] = r.GetInt64(0);
            }
            CopyRows(pg, "db_records",
                "Id, CollectionId, CreatedAt, Position, StartDt, EndDt, AllDay, Title, UpdatedAt, CreatedBy, UpdatedBy, Color",
                page.Select(rec => new object?[]
                {
                    map[rec.OldId], newColId, rec.CreatedAt, rec.Position, rec.StartDt, rec.EndDt, rec.AllDay,
                    rec.Title, rec.UpdatedAt, rec.CreatedBy, rec.UpdatedBy, rec.Color,
                }));
            return map;
        }

        using var ins = conn.CreateCommand();
        ins.Transaction = dbTx;
        ins.CommandText =
            "INSERT INTO db_records (CollectionId, CreatedAt, Position, StartDt, EndDt, AllDay, Title, UpdatedAt, CreatedBy, UpdatedBy, Color) " +
            "VALUES (@cid, @created, @pos, @s, @e, @a, @t, @ua, @cb, @ub, @clr) RETURNING Id";
        var pCid     = AddParam(ins, "@cid",     DbType.Int32);
        var pCreated = AddParam(ins, "@created", DbType.String);
        var pPos     = AddParam(ins, "@pos",     DbType.Int32);
        var pS       = AddParam(ins, "@s",       DbType.String);
        var pE       = AddParam(ins, "@e",       DbType.String);
        var pA       = AddParam(ins, "@a",       DbType.Int32);
        var pT       = AddParam(ins, "@t",       DbType.String);
        var pUa      = AddParam(ins, "@ua",      DbType.String);   // перенос сохраняет аудит-метаданные
        var pCb      = AddParam(ins, "@cb",      DbType.String);
        var pUb      = AddParam(ins, "@ub",      DbType.String);
        var pClr     = AddParam(ins, "@clr",     DbType.String);   // сквозной цвет записи едет с ней
        ins.Prepare();

        pCid.Value = newColId;
        foreach (var rec in page)
        {
            pCreated.Value = rec.CreatedAt;
            pPos.Value     = rec.Position;
            pS.Value       = (object?)rec.StartDt ?? DBNull.Value;
            pE.Value       = (object?)rec.EndDt ?? DBNull.Value;
            pA.Value       = rec.AllDay;
            pT.Value       = rec.Title;
            pUa.Value      = rec.UpdatedAt;
            pCb.Value      = rec.CreatedBy;
            pUb.Value      = rec.UpdatedBy;
            pClr.Value     = (object?)rec.Color ?? DBNull.Value;
            if (ins.ExecuteScalar() is not long id)
                throw new CopyChangedException("Не удалось подтвердить вставку записи при переносе.");
            map[rec.OldId] = id;
        }
        return map;
    }

    // Строки в приемник: на SQLite — одной prepared-командой на строку, на PG — потоком COPY.
    // Прежде шли multi-row INSERT по 500 строк с параметрами @p0…@p1499: каждый кусок
    // разбирался заново, а привязка параметра по имени ищет его среди всех параметров команды —
    // цена куска росла как квадрат его размера, и на 300 тыс. записей значения и проекция
    // переносились больше двух минут в обе стороны.
    private static long InsertRows(AppDbContext tgt, string table, string columns, IEnumerable<object?[]> rows)
    {
        var conn = tgt.Database.GetDbConnection();
        if (conn is Npgsql.NpgsqlConnection pg) return CopyRows(pg, table, columns, rows);
        long sent = 0;

        var width = columns.Split(',').Length;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tgt.Database.CurrentTransaction!.GetDbTransaction();
        cmd.CommandText = $"INSERT INTO {table} ({columns}) VALUES ({string.Join(", ", Enumerable.Range(0, width).Select(i => $"@p{i}"))})";
        var ps = Enumerable.Range(0, width).Select(i => AddParam(cmd, $"@p{i}")).ToArray();
        var prepared = false;
        foreach (var row in rows)
        {
            for (var i = 0; i < width; i++) ps[i].Value = row[i] ?? DBNull.Value;
            if (!prepared) { cmd.Prepare(); prepared = true; }
            if (cmd.ExecuteNonQuery() != 1)
                throw new CopyChangedException("Не удалось подтвердить вставку данных.");
            sent++;
        }
        return sent;
    }

    // Поток COPY в текстовом формате: тип каждого столбца разбирает сервер, как у INSERT, —
    // значения пишутся строками, null — \N. Идет в открытой транзакции подключения.
    // Число отправленных строк. Перед публикацией отдельно сверяем с приемником.
    private static long CopyRows(Npgsql.NpgsqlConnection pg, string table, string columns, IEnumerable<object?[]> rows)
    {
        using var w = pg.BeginTextImport($"COPY {table} ({columns}) FROM STDIN");
        var line = new System.Text.StringBuilder();
        long sent = 0;
        foreach (var row in rows)
        {
            line.Clear();
            for (var i = 0; i < row.Length; i++)
            {
                if (i > 0) line.Append('\t');
                AppendCopyValue(line, row[i]);
            }
            line.Append('\n');
            w.Write(line);
            sent++;
        }
        return sent;
    }

    // Значение для текстового COPY: обратная косая, табуляция и переводы строк экранируются
    // (иначе строка значения порвала бы строку потока), null — \N.
    internal static void AppendCopyValue(System.Text.StringBuilder sb, object? value)
    {
        switch (value)
        {
            case null or DBNull:
                sb.Append(@"\N");
                return;
            case string s:
                foreach (var ch in s)
                    switch (ch)
                    {
                        case '\\': sb.Append(@"\\"); break;
                        case '\t':  sb.Append(@"\t");  break;
                        case '\n':  sb.Append(@"\n");  break;
                        case '\r':  sb.Append(@"\r");  break;
                        default:    sb.Append(ch);     break;
                    }
                return;
            case IFormattable f:
                sb.Append(f.ToString(null, System.Globalization.CultureInfo.InvariantCulture));
                return;
            default:
                sb.Append(value);
                return;
        }
    }

    // ── db_meta: маркер незавершенного переноса ─────────────────────────────────

    private static string? GetMeta(AppDbContext ctx, string key) =>
        ctx.DbMeta.AsNoTracking().FirstOrDefault(m => m.Key == key)?.Value;

    private static void SetMeta(AppDbContext ctx, string key, string value)
    {
        var row = ctx.DbMeta.FirstOrDefault(m => m.Key == key);
        if (row is null) ctx.DbMeta.Add(new DbMetaEntity { Key = key, Value = value });
        else             row.Value = value;
        ctx.SaveChanges();
    }

    private static void RemoveMeta(AppDbContext ctx, string key)
    {
        var row = ctx.DbMeta.FirstOrDefault(m => m.Key == key);
        if (row is null) return;
        ctx.DbMeta.Remove(row);
        ctx.SaveChanges();
    }
}
