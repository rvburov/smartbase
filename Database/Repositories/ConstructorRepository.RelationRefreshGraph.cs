using SmartBase.Database.Entities;
using Microsoft.EntityFrameworkCore;
using SmartBase.Core.Models;

namespace SmartBase.Database.Repositories;

public partial class ConstructorRepository
{
    /// <summary>Владелец UI снимает только адреса и права. Граф зависимостей и данные читаются
    /// подготовленной работой на своих подключениях; порядок общий для всех открытых баз.
    /// <paramref name="cachedRules"/> — списки свойств-связей баз из памяти окна
    /// (<see cref="ForgetRelationCatalog"/>), а не чтением каждой базы на каждый проход.</summary>
    public static Func<CancellationToken, IReadOnlyList<RelationAutoApplyResult>> CaptureAutoRefreshGraph(
        IReadOnlyList<ConstructorRepository> repositories, IReadOnlyList<RelationDataChange> changes,
        bool refreshAll = false, bool captureScopedTargets = false, bool mountedOnly = false, bool cachedRules = false)
    {
        var descriptors = repositories.GroupBy(r => r.DbPath, StringComparer.Ordinal)
            .Select(g => g.First()).Select(r => new AutoConnection(
                mountedOnly ? r.MountedBaseId : RelationDbResolver.DbIdFor(r), r.DbPath, r.Permissions))
            .ToList();
        // API без окна может задавать только scoped resolver, без Workspace.Mounted. Этот
        // синхронный путь захватывает его адреса до замены resolver на рабочие подключения.
        if (captureScopedTargets)
            foreach (var repo in repositories)
                descriptors.AddRange(repo.CaptureAutoConnections(new DbField()).Targets.Values);
        var connections = descriptors.GroupBy(c => c.Path, StringComparer.Ordinal).Select(g => g.First()).ToArray();
        var savedChanges = changes.ToArray();
        return ct => RefreshAutoRelationGraph(connections, savedChanges, refreshAll, cachedRules, ct);
    }

    private sealed record AutoRefreshNode(ConstructorRepository Owner, DbField Field);

    private RelationAutoApplyResult ApplyAutoRows(DbField field, int[]? rows, CancellationToken ct,
        Action? beforeWrite = null)
    {
        // В кеше графа только номер и настройка, без имени и прочих свойств. Перед
        // подбором читаем полную строку и убеждаемся, что область правки еще подходит.
        var current = db.DbFields.AsNoTracking().FirstOrDefault(f => f.Id == field.Id);
        if (current is null || current.FieldType != "relation" || current.CollectionId != field.CollectionId
            || current.ConfigJson != field.ConfigJson)
            return new(RelationAutoStatus.Conflict, 0, "Настройка изменилась во время подбора.");
        using var measure = rows is null ? Core.BackgroundMetrics.AutoFull.Measure() : null;
        var preview = ReadAutoPreview(ToDbField(current), ct, detailed: false, immediate: true, rows);
        if (preview.CanApply && preview.Changes.Count > 0) beforeWrite?.Invoke();
        return ApplyAutoRelation(preview, ct, freshPreview: true, rows, allowMetadata: false);
    }

    // У всех порций общий откат. Неоднозначность на последней не должна
    // опубликовать первые. При сверке без изменений не берем блокировку записи.
    // Одна правка в справочнике может затронуть тысячи строк. В памяти
    // оставляем максимум 64 порции номеров. Значения и ребра по-прежнему
    // загружаются по одной порции. При превышении лимита сверяем все правило.
    private const int MaxAutoCandidates = 64 * ChangeScope.Limit;

    private RelationAutoApplyResult? ApplyAutoPages(DbField field, IReadOnlyList<RelationDataChange> changes,
        Dictionary<(string Path, int Field), DbFieldEntity?> schema, bool refreshAll, CancellationToken ct,
        int[]? candidates = null)
    {
        if (RelationConfig.FromConfig(field.ConfigJson) is not { Auto: { IsReady: true, Fold: false } rule } cfg
            || cfg.HasCondition) return null;
        var target = cfg.TargetDbId == 0 ? this : RelationDbResolver.RepoFor(cfg.TargetDbId);
        if (target is null || target.DbPath == DbPath && cfg.TargetCollectionId == field.CollectionId
            || !CanReadRelationCollection(field.CollectionId) || !target.CanReadRelationCollection(cfg.TargetCollectionId))
            return null;
        var (sourceOptions, targetOptions) = AutoKeyOptions(field.CollectionId, target, cfg, rule);
        if (rule.Pairs.Any(p => !PlainTextKey(sourceOptions.FirstOrDefault(k => k.Key == p.SourceField)?.FieldType)
                || !PlainTextKey(targetOptions.FirstOrDefault(k => k.Key == p.TargetField)?.FieldType))) return null;
        var first = int.MaxValue;
        var last = 0;
        if (!refreshAll && candidates is null)
            foreach (var c in changes)
            {
                if (!AutoDependsOnChange(field, c.DbPath, c.CollectionId, c.ChangedFieldId, schema)) continue;
                if (c.DbPath != DbPath || c.CollectionId != field.CollectionId || c.Range is not { } range)
                {
                    refreshAll = true;
                    break;
                }
                first = Math.Min(first, range.First);
                last = Math.Max(last, range.Last);
            }
        var full = candidates is null && (refreshAll || first > last);
        // При малом числе источников тоже передаем явные номера. Иначе даже
        // единственный заказ приводил к загрузке всех клиентов, а для пустой
        // коллекции читался справочник целиком. У обычного ключа есть индекс
        // (FieldId, Value). По названию нельзя сканировать большой справочник
        // заново для каждой порции. Одиночную порцию можно сузить и в этом случае.
        if (rule.Pairs[0].TargetField == RelationConfig.TitleField &&
            (candidates is not null || (full ? db.DbRecords.AsNoTracking().Where(r => r.CollectionId == field.CollectionId)
                .OrderBy(r => r.Position).Skip(ChangeScope.Limit).Any() : (long)last - first >= ChangeScope.Limit)) &&
            target.AutoContext.DbRecords.AsNoTracking().Where(r => r.CollectionId == cfg.TargetCollectionId)
                .OrderBy(r => r.Position).Skip(TextPageCheck.Limit).Any())
            return null;

        // Порции составляют один подбор. Не включаем сюда ограниченную
        // обработку диапазона импорта и события по известным номерам.
        using var measure = full ? Core.BackgroundMetrics.AutoFull.Measure() : null;
        var changed = 0;
        AutoWriteScope? outer = null;
        try
        {
            var pages = candidates?.Chunk(ChangeScope.Limit) ?? (full
                ? AllAutoSourcePages(field.CollectionId, ct)
                : ImportedAutoSourcePages(field.CollectionId, first, last, ct));
            TextPageCheck? check = null;
            var firstPage = true;
            var prepareCheck = false;
            foreach (var ids in pages)
            {
                if (prepareCheck)
                {
                    check = TextPageCheck.Create(field, cfg, rule, target, ct);
                    prepareCheck = false;
                }
                if (check?.Unchanged(db, ids) == true) continue;
                var applied = ApplyAutoRows(field, ids, ct, () => outer ??= new AutoWriteScope(db));
                if (!applied.Applied) return applied;
                // После успешной первой порции можно проверить остальные по ключам
                // и существующим ребрам. Даже если первая порция восстановила связь,
                // она не меняет текстовые ключи. Справочник читается уже после записи.
                prepareCheck = firstPage && full;
                firstPage = false;
                changed += applied.Changed;
                // Контекст принадлежит только графу. Не накапливаем строки
                // журнала EF и их снимки от уже записанных порций.
                if (applied.Changed > 0) db.ChangeTracker.Clear();
            }
            ct.ThrowIfCancellationRequested();
            // Даже при отсутствии записей надо проверить права и настройку
            // правила, прежде чем подтверждать сохраненную границу журнала.
            if (firstPage && full) return ApplyAutoRows(field, [], ct);
            outer?.Commit();
            return new(RelationAutoStatus.Applied, changed, "Автоматические связи обновлены.");
        }
        finally { outer?.Dispose(); }
    }

    // Старые клиенты присылают событие без номера строки. Для простого правила
    // с небольшим справочником доказываем, что вся порция уже совпадает, по двум
    // узким проекциям. После первой порции, которую всегда проверяем обычным
    // алгоритмом, настройки и права повторно для каждой строки не разбираем.
    // Справочник живет только один проход. Никакой записи по этому снимку нет.
    private sealed class TextPageCheck(int source, int relation, int database, Dictionary<string, int> targets)
    {
        internal const int Limit = 4096;
        private sealed record KeyValue(int RecordId, string Value);

        internal static TextPageCheck? Create(DbField field, RelationConfig config,
            RelationAutoRule rule, ConstructorRepository target, CancellationToken ct)
        {
            if (field.Id is not int id || config.HasCondition || rule.Fold || rule.Pairs.Count != 1) return null;
            var pair = rule.Pairs[0];
            // Ноль обозначает системное название. Свойства имеют положительные номера.
            static int? Key(string name) => name == RelationConfig.TitleField ? 0
                : int.TryParse(name, out var key) && key > 0 ? key : null;
            if (Key(pair.SourceField) is not int source || Key(pair.TargetField) is not int key) return null;
            var values = new Dictionary<string, int>(StringComparer.Ordinal);
            var context = target.AutoContext;
            var records = context.DbRecords.AsNoTracking().Where(r => r.CollectionId == config.TargetCollectionId);
            if (records.OrderBy(r => r.Position).Skip(Limit).Any()) return null;
            var pairs = key == 0
                ? records.Select(r => new KeyValue(r.Id, r.Title))
                : from v in context.DbFieldValues.AsNoTracking()
                  join r in records on v.RecordId equals r.Id
                  where v.FieldId == key
                  select new KeyValue(v.RecordId, v.Value);
            var count = 0;
            foreach (var value in pairs.Take(Limit + 1))
            {
                ct.ThrowIfCancellationRequested();
                if (++count > Limit || value.Value.Length > 512) return null;
                if (string.IsNullOrWhiteSpace(value.Value)) continue;
                // Если цели повторяются, нужны обычная проверка неоднозначности
                // и сравнение полного упорядоченного набора ребер.
                if (!values.TryAdd(value.Value, value.RecordId)) return null;
            }
            return new(source, id, config.TargetDbId, values);
        }

        internal bool Unchanged(AppDbContext context, int[] ids)
        {
            // ApplyAutoPages допускает только простые текстовые ключи. Без
            // свертки сравнение точное, пустые ключи не подбираются.
            using var read = new AutoRead(context);
            var wanted = new Dictionary<int, int>();
            var keys = source == 0
                ? context.DbRecords.AsNoTracking().Where(r => Enumerable.Contains(ids, r.Id))
                    .Select(r => new KeyValue(r.Id, r.Title))
                : context.DbFieldValues.AsNoTracking()
                    .Where(v => v.FieldId == source && Enumerable.Contains(ids, v.RecordId))
                    .Select(v => new KeyValue(v.RecordId, v.Value));
            foreach (var value in keys)
                if (targets.TryGetValue(value.Value, out var match) && !wanted.TryAdd(value.RecordId, match)) return false;
            foreach (var edge in context.DbRecordLinks.AsNoTracking()
                .Where(e => e.FieldId == relation && Enumerable.Contains(ids, e.FromRecordId))
                .Select(e => new { e.FromRecordId, e.ToRecordId, e.TargetDbId }))
                if (edge.TargetDbId != database || !wanted.Remove(edge.FromRecordId, out var id) || id != edge.ToRecordId)
                    return false;
            return wanted.Count == 0;
        }
    }

    private sealed record AutoPageCursor(int Id, int Position);

    // Восстановление при отсутствии сохраненной границы. Вместо загрузки
    // всех значений и ребер в память идем по индексу коллекции без OFFSET.
    private IEnumerable<int[]> AllAutoSourcePages(int collection, CancellationToken ct)
    {
        var position = int.MinValue;
        var id = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var page = db.Database.SqlQuery<AutoPageCursor>($"""
                SELECT Id AS "Id", Position AS "Position" FROM db_records
                WHERE CollectionId = {collection} AND (Position, Id) > ({position}, {id})
                ORDER BY Position, Id LIMIT {ChangeScope.Limit}
                """).ToList();
            if (page.Count == 0) yield break;
            yield return page.Select(r => r.Id).ToArray();
            if (page.Count < ChangeScope.Limit) yield break;
            (id, position) = (page[^1].Id, page[^1].Position);
        }
    }

    private IEnumerable<int[]> ImportedAutoSourcePages(int collection, int first, int last, CancellationToken ct)
    {
        var after = first - 1;
        while (after < last)
        {
            ct.ThrowIfCancellationRequested();
            // Фильтрация коллекции после чтения по первичному ключу. Иначе SQLite
            // выбирает индекс по коллекции и сортирует всю таблицу для каждой страницы.
            var page = db.DbRecords.AsNoTracking().Where(r => r.Id > after && r.Id <= last)
                .OrderBy(r => r.Id).Select(r => new { r.Id, r.CollectionId }).Take(ChangeScope.Limit).ToList();
            if (page.Count == 0) yield break;
            after = page[^1].Id;
            var ids = page.Where(r => r.CollectionId == collection).Select(r => r.Id).ToArray();
            if (ids.Length > 0) yield return ids;
        }
    }

    private static IReadOnlyList<RelationAutoApplyResult> RefreshAutoRelationGraph(
        IReadOnlyList<AutoConnection> connections, IReadOnlyList<RelationDataChange> changes,
        bool refreshAll, bool cachedRules, CancellationToken ct, RelationRecovery? recovery = null,
        AutoRefreshSession? session = null)
    {
        // При исключении или отмене не оставляем признак успешной сверки.
        var verified = session?.Checked;
        if (session is not null) session.Checked = [];
        var owners = new Dictionary<string, ConstructorRepository>(StringComparer.Ordinal);
        ConstructorRepository Open(AutoConnection c)
        {
            if (owners.TryGetValue(c.Path, out var ready)) return ready;
            return owners[c.Path] = new ConstructorRepository(new AppDbContext(c.Path)
                { ExpectedBaseId = c.Permissions?.ExpectedBaseId ?? 0 })
                { Permissions = c.Permissions, _refreshingAutoRelations = true };
        }
        try
        {
            // Базы без правил не открываем вовсе (список связей — из памяти окна или коротким
            // чтением). Если такая база — цель, откроем ее при обращении.
            var found = new List<AutoRefreshNode>();
            foreach (var connection in connections)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var field in RelationFields(connection.Path, cachedRules, connection.Permissions?.ExpectedBaseId ?? 0))
                    if (RelationConfig.FromConfig(field.ConfigJson)?.Auto is { IsReady: true })
                        found.Add(new AutoRefreshNode(Open(connection), field));
            }
            if (found.Count == 0) return [];
            var byPath = connections.ToDictionary(c => c.Path, c => c.DbId, StringComparer.Ordinal);
            (int Database, int? Field, string? Config) Key(AutoRefreshNode node) =>
                (byPath[node.Owner.DbPath], node.Field.Id, node.Field.ConfigJson);
            verified?.IntersectWith(found.Select(Key));
            if (refreshAll && recovery is not null)
            {
                var replay = changes.ToList();
                if (CanReplayJournal(recovery, connections, found, Open, replay, ct))
                {
                    // Сохраненная граница относится к тому же составу баз и
                    // настройкам. Ее подтверждает только полностью успешный проход.
                    verified?.UnionWith(found.Select(Key));
                    if (replay.Count == 0)
                    {
                        if (session is not null) session.Checked = verified!;
                        return [];
                    }
                    changes = replay;
                    refreshAll = false;
                }
            }
            var nodes = found.OrderBy(n => n.Owner.DbPath, StringComparer.Ordinal).ThenBy(n => n.Field.Id).ToArray();
            var byId = connections.Where(c => c.DbId > 0).GroupBy(c => c.DbId).ToDictionary(g => g.Key, g => g.First());
            using var resolver = RelationDbResolver.UseScopedResolver(
                id => byId.TryGetValue(id, out var connection) ? Open(connection) : null,
                repo => byPath.GetValueOrDefault(repo.DbPath));
            var schema = new Dictionary<(string Path, int Field), DbFieldEntity?>();

            // Проверка всего графа происходит до первой записи. Включаем и собственное ребро:
            // lookup -> это же auto-поле также является циклом, хотя id полей различаются.
            var dependencies = new HashSet<int>[nodes.Length];
            var selected = new bool[nodes.Length];
            for (var i = 0; i < nodes.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var node = nodes[i];
                dependencies[i] = [];
                for (var other = 0; other < nodes.Length; other++)
                    if (node.Owner.AutoDependsOnChange(node.Field, nodes[other].Owner.DbPath,
                        nodes[other].Field.CollectionId, nodes[other].Field.Id, schema, autoWrite: true)) dependencies[i].Add(other);
                selected[i] = refreshAll || changes.Any(c => node.Owner.AutoDependsOnChange(node.Field,
                    c.DbPath, c.CollectionId, c.ChangedFieldId, schema));
            }
            var order = new List<int>(nodes.Length);
            var remaining = Enumerable.Range(0, nodes.Length).ToHashSet();
            while (remaining.Count > 0)
            {
                var ready = remaining.Where(i => !dependencies[i].Any(remaining.Contains)).Order().ToArray();
                if (ready.Length == 0)
                    return [new(RelationAutoStatus.InvalidRule, 0, "Автоматические связи образуют цикл между свойствами. Прежние связи сохранены.")];
                foreach (var index in ready) { order.Add(index); remaining.Remove(index); }
            }

            var results = new List<RelationAutoApplyResult>();
            var failed = new HashSet<int>();
            foreach (var index in order)
            {
                ct.ThrowIfCancellationRequested();
                if (!selected[index]) continue;
                if (dependencies[index].Any(failed.Contains))
                {
                    failed.Add(index);
                    verified?.Remove(Key(nodes[index]));
                    results.Add(new(RelationAutoStatus.Unavailable, 0, "Зависимое свойство не обновлено. Прежние связи сохранены."));
                    continue;
                }
                var node = nodes[index];
                var key = Key(node);
                var certain = key.Database > 0 && verified?.Contains(key) == true;
                // Если общая сверка оборвалась, номера пропущенных строк
                // неизвестны. При первом новом событии зависимого правила
                // восстанавливаем его целиком, в том числе для многих целей.
                var full = refreshAll || session is not null && !certain;
                var rows = full ? null : node.Owner.ChangedAutoSources(node.Field, changes, schema, certain, MaxAutoCandidates);
                RelationAutoApplyResult result;
                if (rows is { Length: <= ChangeScope.Limit })
                    result = node.Owner.ApplyAutoRows(node.Field, rows, ct);
                else
                    result = node.Owner.ApplyAutoPages(node.Field, changes, schema, full, ct, rows)
                        ?? node.Owner.ApplyAutoRows(node.Field, null, ct);
                results.Add(result);
                if (!result.Applied)
                {
                    failed.Add(index);
                    verified?.Remove(key);
                }
                else if (full && key.Database > 0) verified?.Add(key);
            }
            if (session is not null && !ct.IsCancellationRequested) session.Checked = verified!;
            return results;
        }
        catch (OperationCanceledException)
        {
            return [new(RelationAutoStatus.Cancelled, 0, "Обновление связей отменено.")];
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or IOException or PermissionDeniedException)
        {
            // Недоступный каталог не позволяет доказать порядок зависимостей. Не запускаем
            // подбор по неполному графу и не считаем недоступные значения пустыми.
            return [new(RelationAutoStatus.Unavailable, 0, "Не удалось прочитать зависимости связей. Прежние цели сохранены.")];
        }
        finally
        {
            foreach (var owner in owners.Values) owner.AutoContext.Dispose();
        }
    }
}
