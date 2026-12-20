using System.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SmartBase.Core.Models;
using SmartBase.Database.Entities;
using SmartBase.Utils;

namespace SmartBase.Database.Repositories;

public sealed partial class PermissionService
{
    private readonly SemaphoreSlim _isolated = new(1, 1);
    internal sealed record Result<T>(T Value, Func<bool, bool> Apply);

    internal async Task<Result<T>> RunIsolatedAsync<T>(int expectedBaseId,
        Func<PermissionService, T> operation, bool write = false)
    {
        if (!await _isolated.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false))
            throw new TimeoutException("Предыдущее обращение к базе еще не завершено.");
        try { return await Task.Run(() => RunIsolated(expectedBaseId, operation, write)).ConfigureAwait(false); }
        finally { _isolated.Release(); }
    }

    // Поллер еще не сдвинул курсор. Если база занята, он повторит чтение.
    internal Action ReadRemoteUpdate(int expectedBaseId)
    {
        if (!_isolated.Wait(TimeSpan.FromSeconds(5)))
            throw new InvalidOperationException("Дождитесь завершения изменения прав.");
        try
        {
            var result = RunIsolated(expectedBaseId, _ => true, write: false);
            return () => result.Apply(true);
        }
        finally { _isolated.Release(); }
    }

    private Result<T> RunIsolated<T>(int expectedBaseId, Func<PermissionService, T> operation, bool write)
    {
        var version = Interlocked.Increment(ref _nextRefresh);
        var user = CurrentUser.Key;
        using var context = new AppDbContext(_db.DbPath);
        context.Database.OpenConnection();
        using var deferred = !write && !context.IsPostgres
            ? ((SqliteConnection)context.Database.GetDbConnection()).BeginTransaction(deferred: true) : null;
        using var bound = deferred is not null ? context.Database.UseTransaction(deferred)!
            : context.Database.BeginTransaction(write ? IsolationLevel.Serializable : IsolationLevel.RepeatableRead);
        if ((write && expectedBaseId <= 0) ||
            (expectedBaseId > 0 && ConstructorRepository.ReadRelationBaseId(context) != expectedBaseId))
            throw new IOException("Номер базы изменился.");
        var snapshot = new PermissionService(context) { DbId = DbId };
        snapshot.Reload(notify: false);
        if (CurrentUser.Key != user) throw new InvalidOperationException("Текущий пользователь изменился.");
        var value = operation(snapshot);
        bound.Commit();
        return new(value, notify =>
        {
            if (_appliedRefresh >= version || CurrentUser.Key != user) return false;
            _appliedRefresh = version;
            CurrentUserId = snapshot.CurrentUserId;
            HasPassword = snapshot.HasPassword;
            PasswordAccessEnabled = snapshot.PasswordAccessEnabled;
            LastPasswordUnlock = snapshot.LastPasswordUnlock;
            RetentionEnabled = snapshot.RetentionEnabled;
            RetentionMonths = snapshot.RetentionMonths;
            _grants = snapshot._grants;
            if (notify) Changed?.Invoke(this, EventArgs.Empty);
            return true;
        });
    }

    internal sealed record UserTable(List<DbUserEntity> Users, List<DbCollection> Collections,
                                     Dictionary<(int User, int? Collection), int> Masks)
    {
        internal int Mask(int id, int? collection) =>
            Masks.GetValueOrDefault((id, collection), Masks.GetValueOrDefault((id, null), (int)PermAction.All));
    }

    internal (int Total, int Pending) ReadUserCounts()
    {
        DemandAdmin();
        return (FreshUsers.Count(), FreshUsers.Count(u => !u.IsAdmin && !u.IsApproved && !u.AccessDecided));
    }

    internal UserTable ReadUserTable()
    {
        DemandAdmin();
        var collections = new ConstructorRepository(_db) { Permissions = this }.GetAllCollections();
        var masks = new Dictionary<(int, int?), int>();
        foreach (var row in FreshPerms.Select(p => new { p.UserId, p.CollectionId, p.ActionsMask }))
            masks.TryAdd((row.UserId, row.CollectionId), row.ActionsMask);
        return new(GetUsers(), collections, masks);
    }

    internal void SetRight(int id, int? collection, PermAction action, bool allowed)
    {
        DemandAdmin();
        if (!FreshUsers.Any(u => u.Id == id && u.UserKey != CurrentUser.Key && !u.IsAdmin && u.IsApproved)
            || (collection.HasValue && !_db.DbCollections.Any(c => c.Id == collection.Value)))
            throw new DbUpdateConcurrencyException("Пользователь или область прав изменились.");
        var mask = GetMask(id, collection);
        SetMask(id, collection, allowed ? mask | (int)action : mask & ~(int)action);
    }

    internal int PurgeHistory(DateTime? cutoff)
    {
        DemandAdmin();
        return new ConstructorRepository(_db) { Permissions = this }.PurgeChangeLog(cutoff);
    }
}
