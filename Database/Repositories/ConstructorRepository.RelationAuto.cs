using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using SmartBase.Core.Models;
using SmartBase.Database.Entities;

namespace SmartBase.Database.Repositories;

public partial class ConstructorRepository
{
    private bool _savingAutoRelation;
    private bool _refreshingAutoRelations;
    internal bool IsApplyingAutoRelation => _savingAutoRelation;
    private AppDbContext AutoContext => db;

    /// <summary>Предварительный подбор не меняет ни настройку поля, ни существующие ребра.</summary>
    public RelationAutoPreview PreviewAutoRelation(int fieldId, string? configJson = null,
        CancellationToken ct = default)
        => ReadAutoPreview(fieldId, configJson, ct, immediate: false);

    private RelationAutoPreview ReadAutoPreview(int fieldId, string? configJson, CancellationToken ct, bool immediate)
    {
        var field = db.DbFields.AsNoTracking().FirstOrDefault(f => f.Id == fieldId);
        if (field is null) return AutoFailure(RelationAutoStatus.NoRule, null, "Свойство не найдено.");
        var proposed = ToDbField(field);
        if (configJson is not null) proposed.ConfigJson = configJson;
        return ReadAutoPreview(proposed, ct, detailed: false, immediate);
    }

    /// <param name="detailed">Для окна подтверждения: еще и сколько записей совпало только без учета
    /// регистра и пробелов (второй, точный индекс целей).</param>
    public RelationAutoPreview PreviewAutoRelation(DbField proposedField, CancellationToken ct = default, bool detailed = false)
        => ReadAutoPreview(proposedField, ct, detailed, immediate: false);

    private RelationAutoPreview ReadAutoPreview(DbField proposedField, CancellationToken ct, bool detailed, bool immediate,
        int[]? sourceIds = null)
    {
        try { return PreviewAutoRelationCore(CloneAutoField(proposedField), ct, detailed, immediate, sourceIds); }
        catch (OperationCanceledException) { return AutoFailure(RelationAutoStatus.Cancelled, proposedField, "Подбор отменен."); }
        catch (PermissionDeniedException) { return AutoFailure(RelationAutoStatus.NoAccess, proposedField, "Нет доступа к свойствам для подбора связей."); }
        catch (DbException) { return AutoFailure(RelationAutoStatus.Unavailable, proposedField, "База данных недоступна. Прежние связи сохранены."); }
        catch (IOException) { return AutoFailure(RelationAutoStatus.Unavailable, proposedField, "База данных недоступна. Прежние связи сохранены."); }
    }

    /// <summary>Фон использует собственные контексты всех читаемых баз. Общие репозитории окна
    /// и монтирование базы из фонового потока не используются.</summary>
    public Task<RelationAutoPreview> PreviewAutoRelationAsync(DbField proposedField, CancellationToken ct = default,
        bool detailed = false)
    {
        Demand(PermAction.ViewCollection, proposedField.CollectionId);
        if (db.Database.CurrentTransaction is not null)
            return Task.FromResult(AutoFailure(RelationAutoStatus.Conflict, proposedField,
                "Фоновый подбор недоступен внутри незавершенной транзакции. Используйте синхронный подбор или завершите операцию."));
        var field = CloneAutoField(proposedField);
        var connections = CaptureAutoConnections(field);
        return Task.Run(() => WithAutoConnections(connections, repo => repo.PreviewAutoRelation(field, ct, detailed)));
    }

    /// <summary>Сохранение настройки и результата — одна транзакция. Изменившийся после
    /// предварительного просмотра источник, цель или набор ребер требует нового просмотра.</summary>
    public int SaveAutoRelationField(DbField proposedField, RelationAutoPreview preview, CancellationToken ct = default)
    {
        DemandAutoSave(proposedField);
        var field = CloneAutoField(proposedField);
        // Внешняя составная операция должна откатывать настройку и ребра вместе со своими
        // остальными изменениями. Отдельное подключение здесь не видит ее незавершенные данные.
        var result = db.Database.CurrentTransaction is not null
            ? SaveAutoRelationFieldCore(field, preview, ct)
            : WithAutoConnections(CaptureAutoConnections(field), repo => repo.SaveAutoRelationFieldCore(field, preview, ct));
        proposedField.Id = result;
        DetachAutoRelationTracking(result);
        NotifyRelationDataChanged(proposedField.CollectionId, result);
        return result;
    }

    public async Task<int> SaveAutoRelationFieldAsync(DbField proposedField, RelationAutoPreview preview,
        CancellationToken ct = default)
    {
        DemandAutoSave(proposedField);
        if (db.Database.CurrentTransaction is not null)
            throw new RelationAutoApplyException(RelationAutoStatus.Conflict,
                "Фоновое сохранение недоступно внутри незавершенной транзакции. Используйте синхронное сохранение или завершите операцию.");
        var field = CloneAutoField(proposedField);
        var connections = CaptureAutoConnections(field);
        var result = await Task.Run(() => WithAutoConnections(connections,
            repo => repo.SaveAutoRelationFieldCore(field, preview, ct)));
        proposedField.Id = result;
        // После await снова вызывающий UI-контекст, его tracker не уходит в фон.
        DetachAutoRelationTracking(result);
        NotifyRelationDataChanged(proposedField.CollectionId, result);
        return result;
    }

    public RelationAutoApplyResult ApplyAutoRelation(int fieldId, string? configJson = null,
        CancellationToken ct = default) => ApplyAutoRelation(ReadAutoPreview(fieldId, configJson, ct, immediate: configJson is null), ct, freshPreview: true, allowMetadata: configJson is not null);

    /// <summary>Применить просмотр, сделанный раньше: снимок перепроверяется в транзакции, чужая
    /// правка после просмотра дает Conflict.</summary>
    public RelationAutoApplyResult ApplyAutoRelation(RelationAutoPreview preview, CancellationToken ct = default) =>
        ApplyAutoRelation(preview, ct, freshPreview: false);

    private RelationAutoApplyResult ApplyAutoRelation(RelationAutoPreview preview, CancellationToken ct, bool freshPreview,
        int[]? sourceIds = null, bool allowMetadata = true)
    {
        if (!preview.CanApply || preview.ProposedField is null)
            return new(preview.Status, 0, preview.Message);
        try
        {
            var proposed = CloneAutoField(preview.ProposedField);
            var current = proposed.Id is int fid ? db.DbFields.AsNoTracking().FirstOrDefault(f => f.Id == fid) : null;
            if (current is null || JsonSerializer.Serialize(ToDbField(current)) != JsonSerializer.Serialize(proposed))
            {
                if (!allowMetadata || sourceIds is not null || preview.Fingerprint.Length == 0)
                    return new(RelationAutoStatus.Conflict, 0, "Настройка изменилась во время подбора.");
                SaveAutoRelationField(proposed, preview, ct);
            }
            else
            {
                Demand(PermAction.EditRecord, proposed.CollectionId);
                // Настройка та же, просмотр только что сделан и менять нечего — без транзакции записи
                // и второго чтения: на сетевом диске это большинство фоновых пересчетов. Следующая
                // правка данных сама запустит новый пересчет. Просмотр, сделанный раньше, так не
                // пропускается: его снимок обязан перепроверяться.
                if (freshPreview && preview.Changes.Count == 0) return new(RelationAutoStatus.Applied, 0, "Автоматические связи обновлены.");
                if (db.Database.CurrentTransaction is not null)
                    SaveAutoRelationFieldCore(proposed, preview, ct, saveMetadata: false, sourceIds);
                else
                    WithAutoConnections(CaptureAutoConnections(proposed), repo =>
                        repo.SaveAutoRelationFieldCore(proposed, preview, ct, saveMetadata: false, sourceIds));
                DetachAutoRelationTracking(proposed.Id!.Value);
                if (preview.Changes.Count > 0)
                    NotifyRelationDataChanged(proposed.CollectionId, proposed.Id.Value,
                        affected: preview.Changes.Select(c => c.RecordId));
            }
            return new(RelationAutoStatus.Applied, preview.Changes.Count, "Автоматические связи обновлены.");
        }
        catch (OperationCanceledException) { return new(RelationAutoStatus.Cancelled, 0, "Обновление отменено. Прежние связи сохранены."); }
        catch (RelationAutoApplyException ex) { return new(ex.Status, 0, ex.Message); }
        catch (PermissionDeniedException) { return new(RelationAutoStatus.NoAccess, 0, "Нет прав на обновление связей."); }
        catch (DbException) { return new(RelationAutoStatus.Unavailable, 0, "База данных недоступна. Прежние связи сохранены."); }
        catch (IOException) { return new(RelationAutoStatus.Unavailable, 0, "База данных недоступна. Прежние связи сохранены."); }
    }

    /// <summary>После сохранения исходного/целевого значения обновляет только затронутые
    /// правила. fieldId=0 — «Название», null — изменение состава коллекции или всей схемы.</summary>
    public IReadOnlyList<RelationAutoApplyResult> RefreshAutoRelationsForChange(int collectionId,
        int? changedFieldId = null, int? recordId = null, CancellationToken ct = default)
    {
        if (_savingAutoRelation || _refreshingAutoRelations) return [];
        // Правило, которое не готово к подбору (потеряно, новее, повреждено), не пересчитывается:
        // его связи остаются как есть и не мешают зависимым правилам.
        var fields = db.DbFields.AsNoTracking().Where(f => f.FieldType == "relation").ToList()
            .Select(ToDbField).Where(f => RelationConfig.FromConfig(f.ConfigJson)?.Auto is { IsReady: true }
                && AutoDependsOnChange(f, DbPath, collectionId, changedFieldId))
            .ToList();
        return RefreshAutoRelationFields(fields, ct, new RelationDataChange(DbPath, RelationDbResolver.DbIdFor(this),
            collectionId, changedFieldId, recordId));
    }

    /// <summary>Поллер или редактор другой базы сообщает об изменении ее данных. Отсутствие
    /// базы при проверке не очищает прежде найденные цели.</summary>
    public IReadOnlyList<RelationAutoApplyResult> RefreshAutoRelationsForExternalChange(int targetDbId,
        int targetCollectionId, CancellationToken ct = default)
    {
        if (_savingAutoRelation || _refreshingAutoRelations || targetDbId <= 0) return [];
        var changed = RelationDbResolver.RepoFor(targetDbId);
        var fields = db.DbFields.AsNoTracking().Where(f => f.FieldType == "relation").ToList()
            .Select(ToDbField).Where(f => RelationConfig.FromConfig(f.ConfigJson) is { Auto.IsReady: true } cfg
                && (cfg.TargetDbId == targetDbId && cfg.TargetCollectionId == targetCollectionId
                    || changed is not null && AutoDependsOnChange(f, changed.DbPath, targetCollectionId, null))).ToList();
        return RefreshAutoRelationFields(fields, ct);
    }

    public Task<IReadOnlyList<RelationAutoApplyResult>> RefreshAutoRelationsForChangeAsync(int collectionId,
        int? changedFieldId = null, int? recordId = null, CancellationToken ct = default)
    {
        var work = CaptureAutoRefreshForChange(collectionId, changedFieldId, recordId);
        return Task.Run(() => work(ct));
    }

    public Task<IReadOnlyList<RelationAutoApplyResult>> RefreshAutoRelationsForExternalChangeAsync(int targetDbId,
        int targetCollectionId, CancellationToken ct = default)
    {
        var work = CaptureAutoRefreshForExternalChange(targetDbId, targetCollectionId);
        return Task.Run(() => work(ct));
    }

    /// <summary>Вызывается на владельце контекста до ухода в фон; сам подготовленный callback
    /// читает данные только через новые подключения и не зависит от завершенной внешней транзакции.</summary>
    public Func<CancellationToken, IReadOnlyList<RelationAutoApplyResult>> CaptureAutoRefreshForChange(
        int collectionId, int? changedFieldId = null, int? recordId = null)
    {
        var connections = CaptureAutoConnections(new DbField { CollectionId = collectionId });
        return ct => WithAutoConnections(connections,
            repo => repo.RefreshAutoRelationsForChange(collectionId, changedFieldId, recordId, ct));
    }

    public Func<CancellationToken, IReadOnlyList<RelationAutoApplyResult>> CaptureAutoRefreshForExternalChange(
        int targetDbId, int targetCollectionId)
    {
        var connections = CaptureAutoConnections(new DbField { CollectionId = targetCollectionId });
        return ct => WithAutoConnections(connections,
            repo => repo.RefreshAutoRelationsForExternalChange(targetDbId, targetCollectionId, ct));
    }

    private IReadOnlyList<RelationAutoApplyResult> RefreshAutoRelationFields(IReadOnlyList<DbField> fields,
        CancellationToken ct, RelationDataChange? change = null)
    {
        var results = new List<RelationAutoApplyResult>();
        _refreshingAutoRelations = true;
        try
        {
            var pending = fields.ToList();
            var failed = new List<DbField>();
            while (pending.Count > 0)
            {
                if (ct.IsCancellationRequested) break;
                var field = pending.FirstOrDefault(candidate => !pending.Any(other => other.Id != candidate.Id
                    && AutoDependsOnChange(candidate, DbPath, other.CollectionId, other.Id)));
                if (field is null)
                {
                    results.Add(new(RelationAutoStatus.InvalidRule, 0, "Правила образуют циклическую зависимость между свойствами."));
                    break;
                }
                pending.Remove(field);
                if (failed.Any(other => AutoDependsOnChange(field, DbPath, other.CollectionId, other.Id)))
                {
                    results.Add(new(RelationAutoStatus.Unavailable, 0, "Зависимое свойство не удалось обновить. Прежние связи сохранены."));
                    failed.Add(field);
                    continue;
                }
                var rows = change?.RecordId is > 0 ? ChangedAutoSources(field, [change], [], verified: false) : null;
                var result = ApplyAutoRows(field, rows, ct);
                results.Add(result);
                if (!result.Applied) failed.Add(field);
            }
        }
        finally { _refreshingAutoRelations = false; }
        return results;
    }

    /// <summary>Почему правило, которое не готово к подбору, не считается. Прежние связи остаются.</summary>
    internal static string NotReadyMessage(RelationAutoRule rule) => rule.State switch
    {
        RelationAutoState.Lost => "Пары свойств автоподбора потеряны в прежней версии программы. Задайте их заново в окне свойства. Прежние связи сохранены.",
        RelationAutoState.Newer => "Правило автоподбора создано более новой версией программы. Прежние связи сохранены.",
        _ => "Настройка автоподбора повреждена. Прежние связи сохранены.",
    };

    // Один дескриптор на сторону и порцию чтения. У общего файла каждое открытие
    // проверяет номер базы и применяет прагмы. Прежние подключения и транзакции
    // оставляем владельцу. Перед началом записи временный дескриптор уже закрыт.
    private readonly struct AutoRead : IDisposable
    {
        private readonly AppDbContext? _context;

        internal AutoRead(AppDbContext context)
        {
            if (context.Database.GetDbConnection().State == System.Data.ConnectionState.Open) return;
            context.Database.OpenConnection();
            _context = context;
        }

        public void Dispose() => _context?.Database.CloseConnection();
    }

    private RelationAutoPreview PreviewAutoRelationCore(DbField field, CancellationToken ct, bool detailed, bool immediate,
        int[]? sourceIds)
    {
        ct.ThrowIfCancellationRequested();
        Demand(PermAction.ViewCollection, field.CollectionId);
        if (field.FieldType != "relation" || RelationConfig.FromConfig(field.ConfigJson) is not { Auto: { } rule } cfg)
            return AutoFailure(RelationAutoStatus.NoRule, field, "Правило автоматической связи не задано.");
        if (!rule.IsReady) return AutoFailure(RelationAutoStatus.InvalidRule, field, NotReadyMessage(rule));
        var pairs = rule.Pairs;
        // У правила из одной пары тексты прежние; при нескольких — с номером пары.
        string Pair(int index, string text) => pairs.Count == 1 ? text : $"Пара {index + 1}: {char.ToLowerInvariant(text[0])}{text[1..]}";
        for (var i = 0; i < pairs.Count; i++)
            if (field.Id is int fid && (pairs[i].SourceField == fid.ToString()
                || cfg.TargetDbId == 0 && cfg.TargetCollectionId == field.CollectionId && pairs[i].TargetField == fid.ToString()))
                return AutoFailure(RelationAutoStatus.InvalidRule, field, Pair(i, "Свойство не может подбирать связи по самому себе."));
        var target = cfg.TargetDbId == 0 ? this : RelationDbResolver.RepoFor(cfg.TargetDbId);
        if (target is null) return AutoFailure(RelationAutoStatus.Unavailable, field, "Целевая база недоступна. Прежние связи сохранены.");
        target.Demand(PermAction.ViewCollection, cfg.TargetCollectionId);
        using var sourceRead = new AutoRead(db);
        using var targetRead = new AutoRead(target.AutoContext);
        if (!db.DbCollections.AsNoTracking().Any(c => c.Id == field.CollectionId)
            || !target.AutoContext.DbCollections.AsNoTracking().Any(c => c.Id == cfg.TargetCollectionId))
            return AutoFailure(RelationAutoStatus.InvalidRule, field, "Коллекция для подбора связей не найдена.");
        var (sourceOptions, targetOptions) = AutoKeyOptions(field.CollectionId, target, cfg, rule);
        var configDependencies = new AutoRelationConfigDependencies();
        configDependencies.Seed(this, field.CollectionId, sourceOptions);
        configDependencies.Seed(target, cfg.TargetCollectionId, targetOptions);
        var exactText = !rule.Fold;
        for (var i = 0; i < pairs.Count; i++)
        {
            var sourceOption = sourceOptions.FirstOrDefault(p => p.Key == pairs[i].SourceField);
            var targetOption = targetOptions.FirstOrDefault(p => p.Key == pairs[i].TargetField);
            if (sourceOption is null || targetOption is null)
                return AutoFailure(RelationAutoStatus.InvalidRule, field, Pair(i, "Свойство для сопоставления не найдено."));
            exactText &= PlainTextKey(targetOption.FieldType);
            var configProblem = configDependencies.Problem(this, field.CollectionId, pairs[i].SourceField)
                ?? configDependencies.Problem(target, cfg.TargetCollectionId, pairs[i].TargetField);
            if (configProblem is not null)
                return AutoFailure(RelationAutoStatus.InvalidRule, field, Pair(i, configProblem));
            if (!RelationAutoMatch.Compatible(sourceOption.FieldType, sourceOption.ConfigJson, targetOption.FieldType, targetOption.ConfigJson))
                return AutoFailure(RelationAutoStatus.InvalidRule, field, Pair(i, "Для сопоставления выбраны несовместимые типы свойств."));
        }
        foreach (var condition in cfg.Where ?? [])
            if (configDependencies.Problem(target, cfg.TargetCollectionId, condition.Field) is { } configProblem)
                return AutoFailure(RelationAutoStatus.InvalidRule, field, configProblem);
        if (HasAutoDependencyCycle(field))
            return AutoFailure(RelationAutoStatus.InvalidRule, field, "Правило образует циклическую зависимость между свойствами.");

        var sources = new List<IReadOnlyList<RelationPropertyValue>>();
        foreach (var pair in pairs)
        {
            sources.Add(ReadRelationPropertyValues(field.CollectionId, pair.SourceField, sourceIds));
            ct.ThrowIfCancellationRequested();
        }
        // Для сравнения обычного текста без преобразований достаточно целей с тем же первым
        // ключом. Любые преобразования (числа, даты, свертка текста) остаются в общем алгоритме.
        // Во второй и третьей парах пустые значения допустимы. Первая пара
        // обязательна, поэтому фильтр по ней сохраняет все возможные совпадения.
        // У lookup из одной цели тип известен только после чтения ее значения.
        var targetIds = sourceIds is null || !exactText || !sources[0].All(s => PlainTextKey(s.FieldType)) ? null
            : target.ExactTextCandidates(cfg.TargetCollectionId, pairs[0].TargetField, targetOptions, sources[0]);
        var targets = new List<IReadOnlyList<RelationPropertyValue>>();
        foreach (var pair in pairs)
        {
            targets.Add(target.ReadRelationPropertyValues(cfg.TargetCollectionId, pair.TargetField, targetIds));
            ct.ThrowIfCancellationRequested();
        }
        // Пары читаются по очереди: если между чтениями изменился состав записей, части ключа
        // разойдутся. Недостающая часть никогда не считается пустой.
        var sourceRows = AutoRows(sources);
        var targetRows = AutoRows(targets);
        if (sourceRows is null || targetRows is null)
            return AutoFailure(RelationAutoStatus.Conflict, field, "Данные изменились во время подбора. Повторите предварительный просмотр.");
        var targetDbId = cfg.TargetDbId;
        var sourceDbId = RelationDbResolver.DbIdFor(this);
        var absoluteTargetDbId = cfg.TargetDbId == 0 ? sourceDbId : cfg.TargetDbId;
        var buffer = new StringBuilder();
        var targetIndex = new Dictionary<string, List<RelationTarget>>(StringComparer.Ordinal);
        // Точные ключи целей — только для окна: сколько записей связано лишь благодаря свертке текста.
        var exactOf = detailed && rule.Fold ? new Dictionary<int, string?>() : null;
        var count = 0;
        foreach (var row in targetRows)
        {
            if (++count % 4096 == 0) ct.ThrowIfCancellationRequested();
            if (!RelationAutoMatch.TryRuleKey(row.Parts, rule.Fold, absoluteTargetDbId, buffer, out var key, out _))
                return AutoValueFailure(field, FailedAutoPart(row, rule.Fold, absoluteTargetDbId), "целевом");
            if (key is null) continue;
            if (!targetIndex.TryGetValue(key, out var list)) targetIndex[key] = list = [];
            list.Add(new(targetDbId, row.RecordId));
            if (exactOf is not null)
                exactOf[row.RecordId] = RelationAutoMatch.TryRuleKey(row.Parts, false, absoluteTargetDbId, buffer, out var exact, out _)
                    ? exact : null;
        }
        // Ключи источников — один раз: по ним же собираются совпавшие цели для условия выбора.
        var sourceKeys = new (string? Key, bool FirstEmpty)[sourceRows.Count];
        for (var i = 0; i < sourceRows.Count; i++)
        {
            if (i % 4096 == 4095) ct.ThrowIfCancellationRequested();
            if (!RelationAutoMatch.TryRuleKey(sourceRows[i].Parts, rule.Fold, sourceDbId, buffer, out var key, out var firstEmpty))
                return AutoValueFailure(field, FailedAutoPart(sourceRows[i], rule.Fold, sourceDbId), "исходном");
            sourceKeys[i] = (key, firstEmpty);
        }
        // Условие выбора: подбираются только подходящие записи цели; прежняя цель остается, пока
        // совпадает ключ. Решается только для совпавших по ключу целей, а не для всей коллекции.
        // Сломанное условие — отказ, прежние связи сохраняются.
        IReadOnlySet<int>? allowed = null;
        if (cfg.HasCondition)
        {
            var matched = new HashSet<int>();
            foreach (var (key, _) in sourceKeys)
                if (key is not null && targetIndex.TryGetValue(key, out var list))
                    foreach (var t in list) matched.Add(t.RecordId);
            var verdict = target.EvaluateRelationCondition(cfg.TargetCollectionId, cfg, matched, ct);
            if (verdict.Broken is { } broken) return AutoFailure(RelationAutoStatus.InvalidRule, field, broken + " Прежние связи сохранены.");
            allowed = verdict.Allowed;
        }
        var links = db.DbRecordLinks.AsNoTracking().Where(l => l.FieldId == field.Id);
        if (sourceIds is not null) links = links.Where(l => Enumerable.Contains(sourceIds, l.FromRecordId));
        var previous = field.Id is null ? [] :
            links.OrderBy(l => l.FromRecordId).ThenBy(l => l.Position).ThenBy(l => l.Id).ToList();
        var previousByRecord = previous.GroupBy(l => l.FromRecordId).ToDictionary(g => g.Key,
            g => g.Select(l => new RelationTarget(l.TargetDbId, l.ToRecordId)).ToArray());
        var changes = new List<RelationAutoChange>();
        var unmatched = 0;
        var unmatchedEmpty = 0;
        var ambiguous = 0;
        var outside = 0;
        var foldOnly = 0;
        var examples = new List<string>();
        for (var index = 0; index < sourceRows.Count; index++)
        {
            if (index % 4096 == 4095) ct.ThrowIfCancellationRequested();
            var source = sourceRows[index];
            var (key, firstEmpty) = sourceKeys[index];
            var old = previousByRecord.GetValueOrDefault(source.RecordId, []);
            var found = key is not null && targetIndex.TryGetValue(key, out var matches)
                ? matches.Where(t => t.DbId != 0 || t.RecordId != source.RecordId).Distinct().ToArray()
                : [];
            var wanted = found.Where(t => allowed is null || allowed.Contains(t.RecordId) || old.Contains(t))
                .OrderBy(t => t.DbId).ThenBy(t => t.RecordId).ToArray();
            if (wanted.Length < found.Length) outside++;
            if (wanted.Length == 0)
            {
                unmatched++;
                if (firstEmpty) unmatchedEmpty++;
            }
            // Связана лишь благодаря свертке: хоть у одной выбранной цели точный ключ другой.
            else if (exactOf is not null && (!RelationAutoMatch.TryRuleKey(source.Parts, false, sourceDbId, buffer, out var exact, out _)
                         || exact is null || wanted.Any(t => exactOf.GetValueOrDefault(t.RecordId) != exact)))
                foldOnly++;
            if (cfg.Single && wanted.Length > 1)
            {
                ambiguous++;
                if (examples.Count < 3) examples.Add($"«{TitleText.FirstLine(source.Title)}»");
                continue;
            }
            if (old.SequenceEqual(wanted)) continue;
            changes.Add(new(source.RecordId, source.Title, Array.AsReadOnly(old), Array.AsReadOnly(wanted)));
        }
        ct.ThrowIfCancellationRequested();
        // Только внутренний проход без записи может обойтись без сериализации всех строк.
        // Внешний просмотр и каждую запись по-прежнему проверяем целиком в транзакции.
        var fingerprint = immediate && changes.Count == 0 ? ""
            : AutoFingerprint(field, rule, target, sources, targets, previous, allowed);
        return new(ambiguous > 0 ? RelationAutoStatus.Ambiguous : RelationAutoStatus.Ready,
            field.Id ?? 0, field.CollectionId, field.ConfigJson,
            ambiguous > 0 ? AmbiguousMessage(ambiguous, examples, pairs.Count < RelationAutoRule.MaxPairs)
                : "Подбор готов к сохранению.", changes, unmatched, ambiguous, fingerprint, AutoDatabaseIdentity(), field, outside,
            unmatchedEmpty, foldOnly);
    }

    // У простого текстового сопоставления не бывает зависимостей от других свойств.
    // На каждой порции читаем заново только ключи, включая их тип и настройки. Если
    // хотя бы один ключ вычисляется или задано условие, нужны обе полные схемы.
    private (List<RelationPropertyOption> Source, List<RelationPropertyOption> Target) AutoKeyOptions(
        int collection, ConstructorRepository target, RelationConfig cfg, RelationAutoRule rule)
    {
        if (!cfg.HasCondition && TextKeys(collection, rule.SourceKeys) is { } from
            && target.TextKeys(cfg.TargetCollectionId, rule.TargetKeys) is { } to)
            return (from, to);
        return (GetRelationPropertyOptions(collection), target.GetRelationPropertyOptions(cfg.TargetCollectionId));
    }

    private List<RelationPropertyOption>? TextKeys(int collection, IEnumerable<string> keys)
    {
        if (!CanReadRelationCollection(collection)) return null;
        var result = new List<RelationPropertyOption>();
        var ids = new List<int>();
        foreach (var key in keys.Distinct(StringComparer.Ordinal))
        {
            if (key == RelationConfig.TitleField)
            {
                // Имя используется только в окне выбора свойств, его здесь не запрашиваем.
                result.Add(new(key, "", "text"));
                continue;
            }
            if (!int.TryParse(key, out var id) || key != id.ToString()) return null;
            ids.Add(id);
        }
        if (ids.Count == 0) return result;
        var fields = db.DbFields.AsNoTracking().Where(f => f.CollectionId == collection && ids.Contains(f.Id))
            .Select(f => new { f.Id, f.Name, f.FieldType, f.ConfigJson }).ToList();
        if (fields.Count != ids.Count || fields.Any(f => !PlainTextKey(f.FieldType))) return null;
        result.AddRange(fields.Select(f => new RelationPropertyOption(f.Id.ToString(), f.Name, f.FieldType, f.ConfigJson)));
        return result;
    }

    private static bool PlainTextKey(string? type) => type is "text" or "url" or "select" or "status" or "markdown";

    private int[]? ExactTextCandidates(int collection, string key, IReadOnlyList<RelationPropertyOption> options,
        IReadOnlyList<RelationPropertyValue> sources, int? limit = null)
    {
        if (!PlainTextKey(options.FirstOrDefault(p => p.Key == key)?.FieldType)) return null;
        var values = sources.Select(s => s.Raw).Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.Ordinal).ToList();
        if (values.Count == 0) return [];
        IQueryable<int> ids;
        if (key == RelationConfig.TitleField)
            ids = db.DbRecords.AsNoTracking().Where(r => r.CollectionId == collection && values.Contains(r.Title))
                .Select(r => r.Id);
        else if (int.TryParse(key, out var field))
            ids = db.DbFieldValues.AsNoTracking().Where(v => v.FieldId == field && values.Contains(v.Value))
                .Select(v => v.RecordId);
        else return null;
        // Для выбора размера обновления достаточно увидеть превышение лимита.
        // Полный список целей самого правила ограничивать нельзя.
        return (limit is int max ? ids.Take(max + 1) : ids).ToArray();
    }

    // «Для 4 записей найдено несколько целей, например «Заказ 15», «Заказ 16». …»
    private static string AmbiguousMessage(int count, IReadOnlyList<string> examples, bool canAddPair) =>
        $"Для {count} {(count % 10 == 1 && count % 100 != 11 ? "записи" : "записей")} найдено несколько целей, " +
        $"например {string.Join(", ", examples)}. " +
        (canAddPair ? "Добавьте пару свойств или выберите «Несколько»." : "Уточните значения или выберите «Несколько».");

    /// <summary>Строка подбора: запись и сырые значения всех пар по порядку.</summary>
    private sealed record AutoRow(int RecordId, string Title, (string? Raw, string FieldType)[] Parts,
        IReadOnlyList<RelationPropertyValue> Values);

    // Склеить значения пар по записи. null — состав записей между чтениями разошелся.
    private static List<AutoRow>? AutoRows(IReadOnlyList<IReadOnlyList<RelationPropertyValue>> columns)
    {
        var others = columns.Skip(1).Select(c => c.ToDictionary(v => v.RecordId)).ToList();
        if (others.Any(o => o.Count != columns[0].Count)) return null;
        var rows = new List<AutoRow>(columns[0].Count);
        foreach (var first in columns[0])
        {
            var values = new RelationPropertyValue[columns.Count];
            values[0] = first;
            for (var i = 1; i < columns.Count; i++)
            {
                if (!others[i - 1].TryGetValue(first.RecordId, out var other)) return null;
                values[i] = other;
            }
            rows.Add(new(first.RecordId, first.Title, values.Select(v => ((string?)v.Raw, v.FieldType)).ToArray(), values));
        }
        return rows;
    }

    // Часть ключа, на которой подбор отказал: по ней видно, нет доступа, база недоступна или значение повреждено.
    private static RelationPropertyValue FailedAutoPart(AutoRow row, bool fold, int localDbId)
    {
        for (var i = 0; i < row.Parts.Length; i++)
            if (!RelationAutoMatch.TryKey(row.Parts[i].Raw, row.Parts[i].FieldType, out _, localDbId, fold)) return row.Values[i];
        return row.Values[0];
    }

    private int SaveAutoRelationFieldCore(DbField field, RelationAutoPreview preview, CancellationToken ct,
        bool saveMetadata = true, int[]? sourceIds = null)
    {
        if (saveMetadata) DemandAutoSave(field);
        else Demand(PermAction.EditRecord, field.CollectionId);
        if (!preview.CanApply || preview.DatabaseIdentity != AutoDatabaseIdentity()
            || preview.CollectionId != field.CollectionId || preview.FieldId != (field.Id ?? 0)
            || preview.ConfigJson != field.ConfigJson)
            throw new RelationAutoApplyException(preview.CanApply ? RelationAutoStatus.Conflict : preview.Status,
                preview.CanApply ? "Настройка изменилась. Повторите предварительный просмотр." : preview.Message);
        ct.ThrowIfCancellationRequested();
        using var tx = new AutoWriteScope(db);
        RequireEditableCollection(field.CollectionId);
        LockAutoRelationParents(field, preview.Changes, ct);
        var fresh = ReadAutoPreview(field, ct, detailed: false, immediate: false, sourceIds);
        if (!fresh.CanApply) throw new RelationAutoApplyException(fresh.Status, fresh.Message);
        if (fresh.Fingerprint != preview.Fingerprint)
            throw new RelationAutoApplyException(RelationAutoStatus.Conflict, "Данные изменились. Повторите предварительный просмотр.");
        _savingAutoRelation = true;
        try
        {
            if (saveMetadata)
            {
                if (field.Id.HasValue) UpdateField(field);
                else AddField(field);
            }
            ct.ThrowIfCancellationRequested();
            var fieldId = field.Id!.Value;
            WriteAutoRelationChanges(fieldId, fresh.Changes, ct);
            if (fresh.Changes.Count > 0)
            {
                // Автоподбор без изменения настройки меняет только значения.
                // Соседнее окно не должно из-за него перестраивать три дерева.
                Log("update", saveMetadata ? "field" : "records", field.Name, CollectionNameOf(field.CollectionId), count: fresh.Changes.Count,
                    detail: "Обновление автоматических связей",
                    scope: ChangeScope.Batch(field.CollectionId, fresh.Changes.Select(c => c.RecordId), fieldId));
                db.SaveChanges();
            }
            ct.ThrowIfCancellationRequested();
            tx.Commit();
            return fieldId;
        }
        finally { _savingAutoRelation = false; }
    }

    // Для локальной цели нет FK на ToRecordId: межбазовые ребра имеют тот же формат.
    // Подбор и ручной SetLinks обязаны удерживать одинаковые parent locks до коммита,
    // иначе ReadCommitted-удаление цели может завершиться после просмотра и до INSERT.
    private void LockAutoRelationParents(DbField field, IReadOnlyList<RelationAutoChange> changes,
        CancellationToken ct)
    {
        if (changes.Count == 0) return;
        var localDatabases = RelationTargetsOfThisBase().ToHashSet();
        var sourceIds = changes.Select(change => change.RecordId).ToHashSet();
        var targetIds = changes.SelectMany(change => change.NewTargets)
            .Where(target => localDatabases.Contains(target.DbId)).Select(target => target.RecordId).ToHashSet();
        if (db.IsPostgres)
        {
            try
            {
                // Один запрос на пакет, а не сетевой round-trip на каждое ребро.
                foreach (var chunk in sourceIds.Concat(targetIds).Distinct().Order().Chunk(512))
                {
                    ct.ThrowIfCancellationRequested();
                    using var command = db.Database.GetDbConnection().CreateCommand();
                    command.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
                    command.CommandTimeout = db.Database.GetCommandTimeout() ?? 30;
                    command.CommandText = "SELECT id FROM db_records WHERE id = ANY(@ids) ORDER BY id FOR UPDATE";
                    AddAutoParameter(command, "@ids", chunk);
                    using var reader = command.ExecuteReader();
                    while (reader.Read()) ct.ThrowIfCancellationRequested();
                }
            }
            catch (Exception error) when (IsWriteConflict(error))
            {
                throw new RelationAutoApplyException(RelationAutoStatus.Conflict,
                    "Записи изменились во время подбора. Повторите предварительный просмотр.");
            }
        }
        ct.ThrowIfCancellationRequested();
        // FOR UPDATE пропускает уже исчезнувшую строку; внутри внешней ReadCommitted
        // транзакции это не обязано дать 40001. Проверяем живых родителей явно.
        var liveSources = db.DbRecords.AsNoTracking()
            .Where(record => record.CollectionId == field.CollectionId && sourceIds.Contains(record.Id))
            .Select(record => record.Id).ToHashSet();
        var cfg = RelationConfig.FromConfig(field.ConfigJson)!;
        HashSet<int> liveTargets = targetIds.Count == 0 ? [] : db.DbRecords.AsNoTracking()
            .Where(record => record.CollectionId == cfg.TargetCollectionId && targetIds.Contains(record.Id))
            .Select(record => record.Id).ToHashSet();
        if (!sourceIds.SetEquals(liveSources) || !targetIds.SetEquals(liveTargets))
            throw new RelationAutoApplyException(RelationAutoStatus.Conflict,
                "Записи изменились или удалены. Повторите предварительный просмотр.");
    }

    // Вложенный отказ не оставляет удаленные ребра или измененную настройку даже тогда,
    // когда вызывающий код перехватил ошибку и продолжил внешнюю транзакцию.
    private sealed class AutoWriteScope : IDisposable
    {
        private readonly AppDbContext _context;
        private readonly IDbContextTransaction _transaction;
        private readonly bool _own;
        private readonly string? _savepoint;
        private bool _committed;

        public AutoWriteScope(AppDbContext context)
        {
            _context = context;
            _own = context.Database.CurrentTransaction is null;
            _transaction = context.Database.CurrentTransaction
                ?? context.Database.BeginTransaction(IsolationLevel.Serializable);
            if (_own) return;
            if (!_transaction.SupportsSavepoints)
                throw new RelationAutoApplyException(RelationAutoStatus.Conflict,
                    "Текущая транзакция не поддерживает безопасное вложенное сохранение связей.");
            _savepoint = "auto_relation_" + Guid.NewGuid().ToString("N");
            _transaction.CreateSavepoint(_savepoint);
        }

        public void Commit()
        {
            if (_own) _transaction.Commit();
            else _transaction.ReleaseSavepoint(_savepoint!);
            _committed = true;
        }

        public void Dispose()
        {
            if (!_committed)
            {
                try
                {
                    if (_own) _transaction.Rollback();
                    else
                    {
                        _transaction.RollbackToSavepoint(_savepoint!);
                        _transaction.ReleaseSavepoint(_savepoint!);
                    }
                }
                catch { /* исходная ошибка важнее отказа отката */ }
                _context.ChangeTracker.Clear();
            }
            if (_own) _transaction.Dispose();
        }
    }

    private void WriteAutoRelationChanges(int fieldId, IReadOnlyList<RelationAutoChange> changes, CancellationToken ct)
    {
        if (changes.Count == 0) return;
        var conn = db.Database.GetDbConnection();
        var tx = db.Database.CurrentTransaction!.GetDbTransaction();
        // Пакет удаления и пакет вставки, без SELECT/SaveChanges на каждую запись.
        foreach (var chunk in changes.Chunk(500))
        {
            ct.ThrowIfCancellationRequested();
            using var delete = conn.CreateCommand();
            delete.Transaction = tx;
            delete.CommandText = $"DELETE FROM db_record_links WHERE FieldId = @field AND FromRecordId IN ({string.Join(',', chunk.Select(c => c.RecordId))})";
            AddAutoParameter(delete, "@field", fieldId);
            delete.ExecuteNonQuery();
        }
        var edges = changes.SelectMany(c => c.NewTargets.Select((target, index) =>
            (c.RecordId, Target: target, Position: checked((index + 1) * 1000))));
        foreach (var chunk in edges.Chunk(100))
        {
            ct.ThrowIfCancellationRequested();
            using var insert = conn.CreateCommand();
            insert.Transaction = tx;
            var rows = new List<string>();
            for (var i = 0; i < chunk.Length; i++)
            {
                rows.Add($"(@field,@r{i},@t{i},@d{i},@p{i})");
                AddAutoParameter(insert, $"@r{i}", chunk[i].RecordId);
                AddAutoParameter(insert, $"@t{i}", chunk[i].Target.RecordId);
                AddAutoParameter(insert, $"@d{i}", chunk[i].Target.DbId);
                AddAutoParameter(insert, $"@p{i}", chunk[i].Position);
            }
            AddAutoParameter(insert, "@field", fieldId);
            insert.CommandText = "INSERT INTO db_record_links (FieldId,FromRecordId,ToRecordId,TargetDbId,Position) VALUES " + string.Join(',', rows);
            insert.ExecuteNonQuery();
        }
    }

    private static void AddAutoParameter(DbCommand command, string name, object value)
    {
        var p = command.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        command.Parameters.Add(p);
    }

    private void DemandAutoSave(DbField field)
    {
        Demand(field.Id.HasValue ? PermAction.EditField : PermAction.CreateField, field.CollectionId);
        Demand(PermAction.EditRecord, field.CollectionId);
    }

    private void DetachAutoRelationTracking(int fieldId)
    {
        foreach (var entry in db.ChangeTracker.Entries().Where(e =>
                     e.Entity is DbFieldEntity field && field.Id == fieldId
                     || e.Entity is DbRecordLinkEntity link && link.FieldId == fieldId).ToList())
            entry.State = EntityState.Detached;
    }

    private string AutoFingerprint(DbField field, RelationAutoRule rule, ConstructorRepository target,
        IReadOnlyList<IReadOnlyList<RelationPropertyValue>> sources,
        IReadOnlyList<IReadOnlyList<RelationPropertyValue>> targets, IReadOnlyList<DbRecordLinkEntity> previous,
        IReadOnlySet<int>? allowed = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            hash.AppendData(BitConverter.GetBytes(bytes.Length));
            hash.AppendData(bytes);
        }
        Add(JsonSerializer.Serialize(field));
        var old = field.Id is int id ? db.DbFields.AsNoTracking().FirstOrDefault(f => f.Id == id) : null;
        Add(old is null ? "" : JsonSerializer.Serialize(ToDbField(old)));
        // Даже у пустой коллекции есть схема выбранного ключа. Ее изменение после
        // просмотра требует повторного подтверждения независимо от наличия строк.
        void AddProperty(ConstructorRepository owner, string key)
        {
            Add(key);
            if (!int.TryParse(key, out var propertyId)) return;
            var property = owner.AutoContext.DbFields.AsNoTracking().FirstOrDefault(f => f.Id == propertyId);
            Add(property is null ? "" : JsonSerializer.Serialize(ToDbField(property)));
        }
        foreach (var pair in rule.Pairs)
        {
            AddProperty(this, pair.SourceField);
            AddProperty(target, pair.TargetField);
        }
        foreach (var set in sources.Concat(targets))
        {
            Add(set.Count.ToString());
            foreach (var value in set.OrderBy(v => v.RecordId)) Add(JsonSerializer.Serialize(value));
        }
        foreach (var edge in previous) Add($"{edge.FromRecordId}:{edge.TargetDbId}:{edge.ToRecordId}:{edge.Position}");
        // Подошедшие под условие выбора: смена статуса цели после просмотра требует нового просмотра.
        if (allowed is not null) Add(string.Join(",", allowed.Order()));
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    // Зависимости вычисляемых ключей и других автосвязей проверяются по схеме, до чтения данных.
    private bool HasAutoDependencyCycle(DbField proposed)
    {
        var active = new HashSet<(string Database, int Field)>();
        var done = new HashSet<(string Database, int Field)>();
        var rootDatabase = AutoDatabaseIdentity();
        bool WalkProperty(ConstructorRepository owner, string key)
        {
            if (!int.TryParse(key, out var id) || id <= 0) return false;
            if (owner.AutoDatabaseIdentity() == rootDatabase && proposed.Id == id) return Walk(owner, proposed);
            var entity = owner.AutoContext.DbFields.AsNoTracking().FirstOrDefault(f => f.Id == id);
            return entity is not null && Walk(owner, ToDbField(entity));
        }
        bool Walk(ConstructorRepository owner, DbField field)
        {
            var identity = (owner.AutoDatabaseIdentity(), field.Id ?? 0);
            if (done.Contains(identity)) return false;
            if (active.Count >= 64 || !active.Add(identity)) return true;
            var cycle = false;
            if (field.FieldType == "relation" && RelationConfig.FromConfig(field.ConfigJson) is { Auto: { } rule } relation)
            {
                cycle = rule.SourceKeys.Any(key => WalkProperty(owner, key));
                var target = relation.TargetDbId == 0 ? owner : RelationDbResolver.RepoFor(relation.TargetDbId);
                if (!cycle && target is not null) cycle = rule.TargetKeys.Any(key => WalkProperty(target, key));
            }
            else if (field.FieldType is "lookup" or "rollup"
                     && RelationComputedConfig.FromConfig(field.ConfigJson) is { } computed)
            {
                cycle = WalkProperty(owner, computed.RelationFieldId.ToString());
                if (!cycle && computed.Aggregate != "count")
                {
                    var relationEntity = owner.AutoContext.DbFields.AsNoTracking().FirstOrDefault(f => f.Id == computed.RelationFieldId);
                    var cfg = RelationConfig.FromConfig(relationEntity?.ConfigJson);
                    var target = cfg?.TargetDbId == 0 ? owner : cfg is null ? null : RelationDbResolver.RepoFor(cfg.TargetDbId);
                    if (target is not null) cycle = WalkProperty(target, computed.TargetField);
                }
            }
            active.Remove(identity);
            done.Add(identity);
            return cycle;
        }
        return Walk(this, proposed);
    }

    // При изменении цели проверяем и прежние входящие ребра, и записи с новым ключом.
    // После неоднозначности у затронутой записи могло не остаться ребра.
    // Сужать область у одиночной связи можно только от проверенного состояния.
    private int[]? ChangedAutoSources(DbField field, IReadOnlyList<RelationDataChange> changes,
        Dictionary<(string Path, int Field), DbFieldEntity?> schema, bool verified, int limit = ChangeScope.Limit)
    {
        if (RelationConfig.FromConfig(field.ConfigJson) is not { Auto: { IsReady: true } rule } cfg) return null;
        var target = cfg.TargetDbId == 0 ? this : RelationDbResolver.RepoFor(cfg.TargetDbId);
        if (target is null || field.Id is not int fieldId || !CanReadRelationCollection(field.CollectionId)
            || !target.CanReadRelationCollection(cfg.TargetCollectionId)) return null;
        using var sourceRead = new AutoRead(db);
        bool Direct(ConstructorRepository repo, string key)
        {
            if (key == RelationConfig.TitleField) return true;
            if (!int.TryParse(key, out var id)) return false;
            var tag = (repo.DbPath, id);
            if (!schema.TryGetValue(tag, out var f))
                schema[tag] = f = repo.AutoContext.DbFields.AsNoTracking().FirstOrDefault(f => f.Id == id);
            return f is not null && f.FieldType is not ("relation" or "lookup" or "rollup");
        }
        // У свойства из связи и итога через одну ручную связь известны
        // и родительская строка, и индекс обратного направления. Для цепочки
        // из нескольких правил остается безопасная сверка всей зависимости.
        var dependencies = new HashSet<(string Path, int Collection, int Field)>();
        bool Source(string key)
        {
            if (Direct(this, key)) return true;
            if (!int.TryParse(key, out var id) || schema.GetValueOrDefault((DbPath, id)) is not { } f
                || f.CollectionId != field.CollectionId) return false;
            if (f.FieldType == "relation")
                return RelationConfig.FromConfig(f.ConfigJson) is { Auto: null };
            if (f.FieldType is not ("lookup" or "rollup") ||
                RelationComputedConfig.FromConfig(f.ConfigJson) is not { } computed) return false;
            var tag = (DbPath, computed.RelationFieldId);
            if (!schema.TryGetValue(tag, out var link))
                schema[tag] = link = db.DbFields.AsNoTracking().FirstOrDefault(x => x.Id == computed.RelationFieldId);
            if (link is not { FieldType: "relation" } || link.CollectionId != field.CollectionId ||
                RelationConfig.FromConfig(link.ConfigJson) is not { Auto: null } via) return false;
            var owner = via.TargetDbId == 0 ? this : RelationDbResolver.RepoFor(via.TargetDbId);
            if (owner is null || !owner.CanReadRelationCollection(via.TargetCollectionId)
                || computed.Aggregate != "count" && !Direct(owner, computed.TargetField)) return false;
            dependencies.Add((owner.DbPath, via.TargetCollectionId, link.Id));
            return true;
        }
        if (rule.SourceKeys.Any(k => !Source(k)) || rule.TargetKeys.Any(k => !Direct(target, k))
            || (cfg.Where ?? []).Any(c => !Direct(target, c.Field))) return null;
        var rows = new HashSet<int>();
        var targetRows = new HashSet<int>();
        foreach (var c in changes)
        {
            if (!AutoDependsOnChange(field, c.DbPath, c.CollectionId, c.ChangedFieldId, schema)) continue;
            if (c.AffectedRows is not { } ids) return null;
            var from = c.DbPath == DbPath && c.CollectionId == field.CollectionId;
            var to = c.DbPath == target.DbPath && c.CollectionId == cfg.TargetCollectionId;
            var upstream = dependencies.Where(d => d.Path == c.DbPath && d.Collection == c.CollectionId)
                .Select(d => d.Field).ToList();
            if (!from && !to && upstream.Count == 0) return null;
            if (from) rows.UnionWith(ids);
            if (to) targetRows.UnionWith(ids);
            if (upstream.Count == 0) continue;
            // При удалении цели входящие ребра могли исчезнуть в той же транзакции.
            // В этом случае по индексу уже нельзя найти все затронутые заказы.
            if (c.ChangedFieldId is null) return null;
            var affected = ids.ToList();
            rows.UnionWith(db.DbRecordLinks.AsNoTracking()
                .Where(l => affected.Contains(l.ToRecordId) && upstream.Contains(l.FieldId))
                .Select(l => l.FromRecordId).Distinct().Take(ChangeScope.Limit + 1));
            if (rows.Count > ChangeScope.Limit) return null;
        }
        if (targetRows.Count > 0)
        {
            if (cfg.Single && !verified || rule.Fold || targetRows.Count > ChangeScope.Limit)
                return null;
            using var targetRead = new AutoRead(target.AutoContext);
            var (sourceOptions, targetOptions) = AutoKeyOptions(field.CollectionId, target, cfg, rule);
            if (rule.Pairs.Any(p => !PlainTextKey(sourceOptions.FirstOrDefault(k => k.Key == p.SourceField)?.FieldType)
                || !PlainTextKey(targetOptions.FirstOrDefault(k => k.Key == p.TargetField)?.FieldType))) return null;
            var pair = rule.Pairs[0];
            var keys = target.ReadRelationPropertyValues(cfg.TargetCollectionId, pair.TargetField, targetRows);
            if (keys.Any(k => !PlainTextKey(k.FieldType)))
                return null;
            var candidates = ExactTextCandidates(field.CollectionId, pair.SourceField, sourceOptions, keys, limit);
            if (candidates is null) return null;
            rows.UnionWith(candidates);
            if (rows.Count > limit) return null;
            // Индекс начинается с ToRecordId. В старых файлах локальные ребра могли
            // хранить как ноль, так и собственный номер базы. Безопасно проверить оба.
            rows.UnionWith(db.DbRecordLinks.AsNoTracking()
                .Where(l => targetRows.Contains(l.ToRecordId) && l.FieldId == fieldId)
                .Select(l => l.FromRecordId).Distinct().Take(limit + 1));
        }
        return rows.Count <= limit ? [.. rows] : null;
    }

    private bool AutoDependsOnChange(DbField proposed, string changedPath, int changedCollection, int? changedField,
        Dictionary<(string Path, int Field), DbFieldEntity?>? schema = null, bool autoWrite = false)
    {
        DbFieldEntity? ReadField(ConstructorRepository owner, int id)
        {
            var key = (owner.DbPath, id);
            if (schema is not null && schema.TryGetValue(key, out var cached)) return cached;
            var value = owner.AutoContext.DbFields.AsNoTracking().FirstOrDefault(f => f.Id == id);
            if (schema is not null) schema[key] = value;
            return value;
        }

        var visited = new HashSet<(string Database, int Collection, string Key)>();
        var changedKey = changedField is int id ? id == 0 ? RelationConfig.TitleField : id.ToString() : null;
        bool Changed(ConstructorRepository owner, int collection) => owner.DbPath == changedPath
            && (changedCollection == RelationDataChange.AnyCollection || collection == changedCollection);
        bool Property(ConstructorRepository owner, int collection, string key)
        {
            if (Changed(owner, collection) && (changedKey is null || key == changedKey)) return true;
            if (!visited.Add((owner.DbPath, collection, key)) || visited.Count > 128
                || !int.TryParse(key, out var fid)) return false;
            var field = ReadField(owner, fid);
            if (field is null || field.CollectionId != collection) return false;
            // Любая ручная правка записи меняет ее аудит, даже если выбран другой столбец.
            // Запись автосвязи меняет ребра без изменения реквизитов автора и времени.
            // Иначе при упорядочивании правил здесь возникла бы зависимость от самого себя.
            if (!autoWrite && field.FieldType is ("updated_at" or "updated_by") && Changed(owner, collection)) return true;
            // При синхронной автоподстановке и источник, и файл сохраняются одной
            // правкой. При повторном чтении журнала известен только столбец источника.
            if (!autoWrite && field.FieldType == "file" && FileAutoRule.FromConfig(field.ConfigJson) is { } file)
                return Property(owner, collection, file.SourceIsTitle
                    ? RelationConfig.TitleField
                    : file.SourceFieldId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (field.FieldType == "date_period"
                && DatePeriodConfig.FromConfig(field.ConfigJson) is { Automatic: true } period)
                return Property(owner, collection, period.DateFieldId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (field.FieldType == "relation" && RelationConfig.FromConfig(field.ConfigJson) is { Auto: not null } relation)
                return Rule(owner, ToDbField(field), relation);
            if (field.FieldType is not ("lookup" or "rollup")
                || RelationComputedConfig.FromConfig(field.ConfigJson) is not { } computed) return false;
            if (Property(owner, collection, computed.RelationFieldId.ToString())) return true;
            var relationEntity = ReadField(owner, computed.RelationFieldId);
            var cfg = RelationConfig.FromConfig(relationEntity?.ConfigJson);
            if (cfg is null) return false;
            var target = cfg.TargetDbId == 0 ? owner : RelationDbResolver.RepoFor(cfg.TargetDbId);
            if (target is null) return false;
            // Количество зависит от существования целей, остальные агрегаты — еще от их свойства.
            return computed.Aggregate == "count"
                ? Changed(target, cfg.TargetCollectionId) && changedKey is null
                : Property(target, cfg.TargetCollectionId, computed.TargetField);
        }
        bool Rule(ConstructorRepository owner, DbField field, RelationConfig cfg)
        {
            // Правило, которое не готово к подбору, не пересчитывается — зависимостей у него нет.
            if (cfg.Auto is not { IsReady: true } auto) return false;
            if (auto.SourceKeys.Any(key => Property(owner, field.CollectionId, key))) return true;
            var target = cfg.TargetDbId == 0 ? owner : RelationDbResolver.RepoFor(cfg.TargetDbId);
            // Подбор зависит и от свойств условия выбора: запись цели могла начать или перестать подходить.
            return target is not null && (auto.TargetKeys.Any(key => Property(target, cfg.TargetCollectionId, key))
                || (cfg.Where ?? []).Any(c => Property(target, cfg.TargetCollectionId, c.Field)));
        }
        return RelationConfig.FromConfig(proposed.ConfigJson) is { } cfg && Rule(this, proposed, cfg);
    }

    private string AutoDatabaseIdentity() => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(db.DbPath)));
    private static DbField CloneAutoField(DbField field) => JsonSerializer.Deserialize<DbField>(JsonSerializer.Serialize(field))!;
    private RelationAutoPreview AutoFailure(RelationAutoStatus status, DbField? field, string message) =>
        new(status, field?.Id ?? 0, field?.CollectionId ?? 0, field?.ConfigJson ?? "", message,
            databaseIdentity: AutoDatabaseIdentity(), proposedField: field);

    private RelationAutoPreview AutoValueFailure(DbField field, RelationPropertyValue value, string location)
    {
        if (value.FieldType.Length == 0 && value.Display == RelationProperty.NoAccess)
            return AutoFailure(RelationAutoStatus.NoAccess, field, "Нет доступа к зависимому свойству. Прежние связи сохранены.");
        if (value.FieldType.Length == 0 && value.Display is RelationProperty.Unavailable or RelationProperty.UnknownBase or "(вычисление недоступно)")
            return AutoFailure(RelationAutoStatus.Unavailable, field, "Зависимую базу не удалось прочитать. Прежние связи сохранены.");
        return AutoFailure(RelationAutoStatus.InvalidRule, field, $"В {location} свойстве есть недоступное значение или значение другого типа.");
    }

    private sealed record AutoConnection(int DbId, string Path, PermissionService? Permissions);
    private sealed record AutoConnections(AutoConnection Source, IReadOnlyDictionary<int, AutoConnection> Targets);

    // Снимок адресов/прав снимается вызывающим UI до Task.Run. Неизвестные базы в фоне не монтируются.
    private AutoConnections CaptureAutoConnections(DbField field)
    {
        var ownId = RelationDbResolver.HasScopedResolver ? RelationDbResolver.DbIdFor(this) : MountedBaseId;
        // Scoped-окружение имеет собственное пространство id; одноименные записи глобального
        // Workspace не могут подменять его базу, даже если приложение ранее открывало другую.
        var connections = RelationDbResolver.HasScopedResolver
            ? new Dictionary<int, AutoConnection>()
            : RelationDbResolver.MountedReposExcept(ownId)
                .ToDictionary(p => p.DbId, p => new AutoConnection(p.DbId, p.Repo.DbPath, p.Repo.Permissions));
        var cfg = RelationConfig.FromConfig(field.ConfigJson);
        if (cfg is { TargetDbId: > 0 } && RelationDbResolver.MountedRepoFor(cfg.TargetDbId) is { } target)
            connections[cfg.TargetDbId] = new(cfg.TargetDbId, target.DbPath, target.Permissions);
        if (ownId > 0) connections[ownId] = new(ownId, DbPath, Permissions);
        // В окне все доступные адреса уже находятся в mounted descriptors. Перед каждым
        // поиском читаем только их: каталог сетевой базы нельзя открывать до Task.Run.
        if (!RelationDbResolver.HasScopedResolver)
            return new(new(ownId, DbPath, Permissions), connections);
        // Headless/scoped-резолвер не обязан иметь Workspace. Собираем также адреса целей из
        // конфигов, используя собственный каталог: общий контекст мог только что завершить tx.
        var queue = new Queue<AutoConnection>();
        queue.Enqueue(new(ownId, DbPath, Permissions));
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (queue.Count > 0 && visited.Count < 64)
        {
            var current = queue.Dequeue();
            if (!visited.Add(current.Path)) continue;
            try
            {
                using var catalog = new AppDbContext(current.Path) { ExpectedBaseId = current.Permissions?.ExpectedBaseId ?? 0 };
                var fields = catalog.DbFields.AsNoTracking().Where(f => f.FieldType == "relation")
                    .Select(f => new { f.CollectionId, f.ConfigJson }).ToList();
                foreach (var row in fields)
                {
                    if (current.Permissions?.Can(PermAction.ViewCollection, row.CollectionId) == false
                        || RelationConfig.FromConfig(row.ConfigJson) is not { TargetDbId: > 0 } relation) continue;
                    if (connections.TryGetValue(relation.TargetDbId, out var known))
                    {
                        queue.Enqueue(known);
                        continue;
                    }
                    var linked = RelationDbResolver.MountedRepoFor(relation.TargetDbId);
                    if (linked is null) continue;
                    var connection = new AutoConnection(relation.TargetDbId, linked.DbPath, linked.Permissions);
                    connections[relation.TargetDbId] = connection;
                    queue.Enqueue(connection);
                }
            }
            catch (DbException) { /* реальное чтение вернет Unavailable, прежние ребра сохранятся */ }
            catch (IOException) { /* недоступную вложенную базу в фоне не монтируем */ }
        }
        return new(new(ownId, DbPath, Permissions), connections);
    }

    private static T WithAutoConnections<T>(AutoConnections connections, Func<ConstructorRepository, T> action,
        Func<AppDbContext, ConstructorRepository>? createSource = null)
    {
        using var source = new AppDbContext(connections.Source.Path) { ExpectedBaseId = connections.Source.Permissions?.ExpectedBaseId ?? 0 };
        var repo = createSource?.Invoke(source) ?? new ConstructorRepository(source) { Permissions = connections.Source.Permissions };
        var contexts = new Dictionary<int, AppDbContext>();
        var repositories = new Dictionary<int, ConstructorRepository>();
        ConstructorRepository? Resolve(int dbId)
        {
            if (dbId == connections.Source.DbId) return repo;
            if (repositories.TryGetValue(dbId, out var ready)) return ready;
            if (!connections.Targets.TryGetValue(dbId, out var connection)) return null;
            if (connection.Path == connections.Source.Path) return repo;
            var context = new AppDbContext(connection.Path) { ExpectedBaseId = connection.Permissions?.ExpectedBaseId ?? 0 };
            contexts[dbId] = context;
            return repositories[dbId] = new ConstructorRepository(context) { Permissions = connection.Permissions };
        }
        using var resolver = RelationDbResolver.UseScopedResolver(Resolve, candidate => ReferenceEquals(candidate, repo)
            ? connections.Source.DbId
            : repositories.FirstOrDefault(p => ReferenceEquals(p.Value, candidate)).Key);
        try { return action(repo); }
        finally { foreach (var context in contexts.Values) context.Dispose(); }
    }
}
