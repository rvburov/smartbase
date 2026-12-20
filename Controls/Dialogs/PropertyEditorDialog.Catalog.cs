using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Database.Repositories;
using SmartBase.Utils;

namespace SmartBase.Controls.Dialogs;

public partial class PropertyEditorDialog
{
    private sealed record PropertyOptions(List<RelationPropertyOption> All,
        List<RelationPropertyOption> Auto, List<string> Users);
    private sealed record EditorCatalog(List<DbField> Fields, Dictionary<string, string> Names,
        int? Executor, bool Calendar)
    {
        internal readonly Dictionary<ConstructorRepository, List<DbCollection>> Collections = [];
        internal readonly Dictionary<(ConstructorRepository Repo, int Id), PropertyOptions> Options = [];
    }

    private readonly EditorCatalog? _catalog;
    private readonly CancellationTokenSource _catalogLifetime = new();
    private readonly HashSet<(ConstructorRepository Repo, int? Id)> _loading = [];
    private List<DbField> EditorFields => _catalog?.Fields ?? _repository.GetFields(_collectionId);
    private int? Executor => _catalog is null ? _repository.TaskExecFieldId(_collectionId) : _catalog.Executor;
    private bool CalendarEnabled => _catalog?.Calendar ?? _repository.HasCalendarDateField(_collectionId);

    private static PropertyOptions ReadOptions(ConstructorRepository repo, int id)
    {
        if (!repo.CanReadRelationCollection(id)) return new([], [], []);
        var all = repo.GetRelationPropertyOptions(id);
        return new(all, repo.GetAutoRelationPropertyOptions(id), all.Any(f => f.FieldType == "user") ? repo.GetUserOptions() : []);
    }

    internal static async Task<PropertyEditorDialog?> PrepareAsync(ConstructorRepository source, int id, int? edit)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var data = await source.StructureReadAsync(reader =>
            {
                reader.Permissions?.Demand(PermAction.ViewCollection, id);
                var catalog = new EditorCatalog(reader.GetFields(id), reader.GetSystemFieldNames(id),
                    reader.TaskExecFieldId(id), reader.HasCalendarDateField(id));
                catalog.Collections[source] = reader.GetAllCollections();
                catalog.Options[(source, id)] = ReadOptions(reader, id);
                return catalog;
            }, timeout.Token).WaitAsync(timeout.Token);
            if (!source.CanReadRelationCollection(id)) return null;
            var field = data.Fields.FirstOrDefault(f => f.Id == edit);
            if (field?.FieldType is "lookup" or "rollup" &&
                RelationComputedConfig.FromConfig(field.ConfigJson)?.RelationFieldId is int parent)
                field = data.Fields.FirstOrDefault(f => f.Id == parent);
            if (field?.FieldType == "relation" && RelationConfig.FromConfig(field.ConfigJson) is { } cfg)
            {
                var target = cfg.TargetDbId == 0 ? source : RelationDbResolver.MountedRepoFor(cfg.TargetDbId);
                if (target is not null && !data.Options.ContainsKey((target, cfg.TargetCollectionId)))
                {
                    var targetData = await target.StructureReadAsync(reader =>
                        (Collections: reader.GetAllCollections(), Options: ReadOptions(reader, cfg.TargetCollectionId)),
                        timeout.Token).WaitAsync(timeout.Token);
                    if (cfg.TargetDbId > 0 && !ReferenceEquals(target, RelationDbResolver.MountedRepoFor(cfg.TargetDbId))) return null;
                    data.Collections[target] = targetData.Collections;
                    data.Options[(target, cfg.TargetCollectionId)] = targetData.Options;
                }
            }
            return source.CanReadRelationCollection(id) ? new PropertyEditorDialog(source, id, edit, data) : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DbErrors.HandleRead(ex, source.DbPath);
            DbErrors.Notify?.Invoke("Не удалось загрузить настройки свойства. Проверьте доступность базы.");
            return null;
        }
    }

    private List<DbCollection> TargetCollections(ConstructorRepository repo)
    {
        if (_catalog is null) return repo.GetAllCollections();
        if (_catalog.Collections.TryGetValue(repo, out var items)) return items;
        _ = LoadCatalogAsync(repo, null);
        return [];
    }

    private List<RelationPropertyOption> TargetOptions(ConstructorRepository repo, int id, bool auto)
    {
        if (_catalog is null) return auto ? repo.GetAutoRelationPropertyOptions(id) : repo.GetRelationPropertyOptions(id);
        if (!repo.CanReadRelationCollection(id)) return [];
        if (_catalog.Options.TryGetValue((repo, id), out var items)) return auto ? items.Auto : items.All;
        _ = LoadCatalogAsync(repo, id);
        return [];
    }

    private List<string> TargetUsers(int dbId)
    {
        if (RepoForDb(dbId) is not { } repo) return [];
        if (_catalog is null) return repo.GetUserOptions();
        return RelationTargetCombo.SelectedItem is TargetCollectionItem target && repo.CanReadRelationCollection(target.Id)
            && _catalog.Options.TryGetValue((repo, target.Id), out var values) ? values.Users : [];
    }

    private async Task LoadCatalogAsync(ConstructorRepository repo, int? id)
    {
        var ct = _catalogLifetime.Token;
        if (_catalog is null || ct.IsCancellationRequested || !_loading.Add((repo, id))) return;
        try
        {
            var data = await repo.StructureReadAsync(r => id is int cid
                ? (Collections: (List<DbCollection>?)null, Options: (PropertyOptions?)ReadOptions(r, cid))
                : (Collections: r.GetAllCollections(), Options: (PropertyOptions?)null), ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
            if (ct.IsCancellationRequested) return;
            var selected = RelationDbCombo.SelectedItem is RelationDbItem db && ReferenceEquals(repo, RepoForDb(db.Id));
            if (data.Collections is { } collections)
            {
                if (!selected) return;
                _catalog.Collections[repo] = collections;
                PopulateRelationTargets();
            }
            else if (id is int collection && data.Options is { } properties && repo.CanReadRelationCollection(collection))
            {
                bool forTarget = selected && RelationTargetCombo.SelectedItem is TargetCollectionItem target && target.Id == collection;
                bool forComputed = ComputedRelationCombo.SelectedItem is RelationFieldItem field
                    && RelationConfig.FromConfig(field.ConfigJson) is { } config && config.TargetCollectionId == collection
                    && ReferenceEquals(repo, RepoForDb(config.TargetDbId));
                if (!forTarget && !forComputed) return;
                _catalog.Options[(repo, collection)] = properties;
                if (forTarget) PopulateRelationProperties();
                if (forComputed) PopulateComputedTargetProperties();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!ct.IsCancellationRequested)
            {
                DbErrors.HandleRead(ex, repo.DbPath);
                ShowError("Не удалось загрузить свойства. Выберите цель еще раз.");
            }
        }
        finally { _loading.Remove((repo, id)); }
    }

    private Task<T> WorkAsync<T>(Func<ConstructorRepository, T> action)
    {
        _catalogLifetime.Token.ThrowIfCancellationRequested();
        return _catalog is null ? Task.FromResult(action(_repository))
            : _repository.StructureReadAsync(action, _catalogLifetime.Token);
    }

    private Task<T> SaveStructureAsync<T>(Func<ConstructorRepository, T> action)
    {
        _catalogLifetime.Token.ThrowIfCancellationRequested();
        return _catalog is null ? Task.FromResult(action(_repository))
            : _repository.StructureWriteAsync(action, _catalogLifetime.Token);
    }
}
