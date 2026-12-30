using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using SmartBase.Core.Models;

namespace SmartBase.Database.Repositories;

/// <summary>Сохраненные данные. DbPath остается внутри процесса и не выводится пользователю.</summary>
public sealed record RelationDataChange(string DbPath, int DbId, int CollectionId,
    int? ChangedFieldId = null, int? RecordId = null)
{
    /// <summary>Чужая правка: журнал называет базу, но не свойства и не записи — подходит любая
    /// коллекция этой базы (пересчитываются правила, зависящие от нее, а не все правила).</summary>
    public const int AnyCollection = -1;

    // Не превращаем две точечные правки в пересчет всей коллекции.
    internal (int First, int Last)? Range { get; init; }
    private (int First, int Last)? Bounds => Range ?? (Rows is { Count: > 0 } rows
        ? (rows.Min(), rows.Max()) : RecordId is > 0 ? (RecordId.Value, RecordId.Value) : null);
    internal System.Collections.Immutable.ImmutableHashSet<int>? Rows { get; init; }
    internal IEnumerable<int>? AffectedRows => Rows is not null ? Rows : RecordId is > 0 ? [RecordId.Value] : null;

    internal RelationDataChange Merge(RelationDataChange other)
    {
        var same = RecordId is > 0 && RecordId == other.RecordId && Rows is null && other.Rows is null;
        System.Collections.Immutable.ImmutableHashSet<int>? rows = null;
        if (!same && AffectedRows is { } first && other.AffectedRows is { } second)
        {
            rows = (Rows ?? System.Collections.Immutable.ImmutableHashSet.CreateRange(first)).Union(second);
            if (rows.Count > ChangeScope.Limit) rows = null;
        }
        (int, int)? range = null;
        if (!same && rows is null && Bounds is { } a && other.Bounds is { } b)
            range = (Math.Min(a.First, b.First), Math.Max(a.Last, b.Last));
        return this with
        {
            Range = range,
            ChangedFieldId = ChangedFieldId == other.ChangedFieldId ? ChangedFieldId : null,
            RecordId = same ? RecordId : null, Rows = rows,
        };
    }
}

public partial class ConstructorRepository
{
    public static event Action<RelationDataChange>? RelationDataChanged;

    private sealed record PendingRelationChange(RelationDataChange Change, ConstructorRepository Owner);
    private sealed class RelationChangesPending
    {
        // Две правки разных свойств нельзя заменять сигналом без номера свойства.
        // Такой сигнал означал бы изменение всех ключей и условий этой коллекции.
        internal readonly Dictionary<(int Collection, int? Field), PendingRelationChange> Changes = new();
    }
    private static readonly ConditionalWeakTable<AppDbContext, RelationChangesPending> PendingRelationChanges = new();
    private static readonly ConditionalWeakTable<AppDbContext, ConstructorRepository> RelationChangeRepositories = new();

    /// <summary>После записи данных: UI сводит уведомления и считает в фоне, API без UI обновляет
    /// связи синхронно. Внутри внешней транзакции событие ждет ее успешного коммита.</summary>
    internal void NotifyRelationDataChanged(int collectionId, int? changedFieldId = null, int? recordId = null,
        IEnumerable<int>? affected = null)
    {
        if (collectionId <= 0 || _savingAutoRelation || _refreshingAutoRelations) return;
        RelationChangeRepositories.GetValue(db, _ => this);
        try
        {
            var scope = affected is null ? ChangeScope.For(collectionId, changedFieldId, recordId)
                : ChangeScope.Batch(collectionId, affected, changedFieldId);
            var change = scope.ToChange(DbPath, RelationDbResolver.DbIdFor(this));
            if (db.Database.CurrentTransaction is null)
            {
                PublishRelationChanges([new(change, this)]);
                return;
            }
            var pending = PendingRelationChanges.GetValue(db, _ => new()).Changes;
            var key = (collectionId, changedFieldId);
            if (pending.TryGetValue(key, out var previous)) change = previous.Change.Merge(change);
            pending[key] = new(change, this);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Ручная правка уже сохранена. Сбой подбора не должен превращать ее в отказ записи.
            Serilog.Log.Warning(ex, "Не удалось подготовить обновление автоматических связей");
        }
    }

    private Func<CancellationToken, IReadOnlyList<RelationAutoApplyResult>> CaptureRelationChangeWork(
        RelationDataChange[] changes)
    {
        var change = changes[0];
        var repositories = new List<ConstructorRepository> { this };

        // Без окна межбазовые тесты/API могут использовать scoped resolver. Не смешиваем
        // одинаковые реестровые id независимых рабочих пространств и временных тестовых баз.
        if (change.DbId <= 0 || RelationDbResolver.MountedRepoFor(change.DbId) is not { } changed
            || !string.Equals(changed.DbPath, change.DbPath, StringComparison.Ordinal))
            return CaptureAutoRefreshGraph(repositories, changes, captureScopedTargets: true);
        foreach (var pair in RelationChangeRepositories)
        {
            var repo = pair.Value;
            if (ReferenceEquals(repo, this) || repo.DbPath == DbPath) continue;
            var id = RelationDbResolver.DbIdFor(repo);
            if (id <= 0 || RelationDbResolver.MountedRepoFor(id)?.DbPath != repo.DbPath) continue;
            repositories.Add(repo);
        }
        return CaptureAutoRefreshGraph(repositories, changes, captureScopedTargets: true);
    }

    private static void PublishRelationChanges(PendingRelationChange[] entries)
    {
        if (RelationDataChanged is { } handler)
        {
            foreach (var entry in entries)
            {
                try { handler(entry.Change); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                { Serilog.Log.Warning(ex, "Не удалось передать изменение для автоматических связей"); }
            }
            return;
        }
        // В API без окна зафиксированные вместе изменения считаем за один проход.
        foreach (var group in entries.GroupBy(e => e.Owner))
        {
            try
            {
                var work = group.Key.CaptureRelationChangeWork(group.Select(e => e.Change).ToArray());
                work(CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { Serilog.Log.Warning(ex, "Не удалось обновить автоматические связи. Прежние цели сохранены"); }
        }
    }

    internal static void RelationTransactionStarted(AppDbContext context)
    {
        if (PendingRelationChanges.TryGetValue(context, out var pending)) pending.Changes.Clear();
    }

    internal static void RelationTransactionCommitted(AppDbContext context)
    {
        SqliteGate.ReleaseConnectionAdmission(context.Database.GetDbConnection());
        if (!PendingRelationChanges.TryGetValue(context, out var pending) || pending.Changes.Count == 0) return;
        var entries = pending.Changes.Values.ToArray();
        pending.Changes.Clear();
        PublishRelationChanges(entries);
    }

    internal static void RelationTransactionRolledBack(AppDbContext context) => RelationTransactionStarted(context);
}
