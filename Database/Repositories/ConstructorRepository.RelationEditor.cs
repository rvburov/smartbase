using Microsoft.EntityFrameworkCore;
using SmartBase.Core.Models;

namespace SmartBase.Database.Repositories;

public partial class ConstructorRepository
{
    internal bool NeedsRelationSnapshot => IsPostgres || UsesSharedCellQueue ||
        RelationDbResolver.MountedReposExcept(MountedBaseId).Any(p => p.Repo.IsPostgres || p.Repo.UsesSharedCellQueue);

    private readonly SemaphoreSlim _relationSlots = new(3, 3);

    // После отправки драйверу место занимает сама операция, даже если окно уже закрыто.
    private async Task<T> RunRelationJobAsync<T>(AutoConnections connections,
        Func<ConstructorRepository, T> work, CancellationToken ct,
        Func<AppDbContext, ConstructorRepository>? createSource = null)
    {
        if (!await _relationSlots.WaitAsync(TimeSpan.FromSeconds(8), ct).ConfigureAwait(false))
            throw new TimeoutException("Не удалось дождаться подключения к базе связей.");
        try
        {
            return await Task.Run(() => WithAutoConnections(connections, work, createSource), ct).ConfigureAwait(false);
        }
        finally { _relationSlots.Release(); }
    }

    // На UI остаются только адреса и снимки прав. Каждый запрос получает свои контексты,
    // включая базы, к которым обращается вычисление подписи или условия выбора.
    internal Task<T> RelationWorkAsync<T>(Func<ConstructorRepository, T> work, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var connections = CaptureAutoConnections(new DbField());
        return RunRelationJobAsync(connections, repo =>
        {
            ct.ThrowIfCancellationRequested();
            var value = work(repo);
            ct.ThrowIfCancellationRequested();
            return value;
        }, ct);
    }

    internal Task<(int Collection, List<(RelationTarget Target, string Display)> Links,
        Dictionary<string, string>? Properties)> ReadSelectionAsync(int fieldId, int recordId,
        bool includeProperties, CancellationToken ct = default) => RelationWorkAsync(repo =>
    {
        var collection = repo.CollectionOfRecord(recordId) ?? throw new DbUpdateConcurrencyException("Запись удалена.");
        repo.Demand(PermAction.ViewCollection, collection);
        var links = repo.GetRelationLinks(fieldId, recordId);
        var properties = includeProperties ? repo.GetRelationPropertyOptions(collection).ToDictionary(o => o.Key, o => o.Name) : null;
        return (collection, links, properties);
    }, ct);

    internal Task SaveSelectionAsync(int fieldId, int recordId, int collection, RelationConfig config,
        IReadOnlyList<RelationTarget> expected, IReadOnlyList<RelationTarget> selected)
    {
        var before = expected.ToArray();
        var next = selected.ToArray();
        var settings = config.ToConfigJson();
        var mounted = MountedBaseId;
        var shared = UsesSharedCellQueue;
        return RelationWorkAsync(repo => repo.ExecuteAtomicWrite(() =>
        {
            var ctx = repo.AutoContext;
            if ((shared && mounted == 0) || (mounted != 0 && ReadRelationBaseId(ctx) != mounted))
                throw new DbUpdateConcurrencyException("Номер базы не совпадает.");
            if (repo.CollectionOfRecord(recordId) != collection)
                throw new DbUpdateConcurrencyException("Запись удалена или перенесена.");
            repo.Demand(PermAction.ViewCollection, collection);
            repo.Demand(PermAction.EditRecord, collection);
            if (repo.Permissions is not null)
            {
                var rights = new PermissionService(ctx);
                rights.Reload(notify: false);
                rights.Demand(PermAction.ViewCollection, collection);
                rights.Demand(PermAction.EditRecord, collection);
            }
            repo.ApplyLinkEdges(fieldId, recordId, next, false, before, settings);
            return 0;
        }));
    }
}
