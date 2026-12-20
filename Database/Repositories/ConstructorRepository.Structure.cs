using Microsoft.EntityFrameworkCore;
using SmartBase.Core.Models;
using SmartBase.Utils;

namespace SmartBase.Database.Repositories;

public partial class ConstructorRepository
{
    // На одну базу одновременно допускаем одну команду записи и два чтения структуры.
    // Зависший вызов файловой системы удерживает свое место до реального завершения.
    private readonly SemaphoreSlim _structureWriter = new(1, 1);
    private readonly SemaphoreSlim _structureReaders = new(2, 2);

    internal async Task<T> StructureReadAsync<T>(Func<ConstructorRepository, T> read, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        var job = RunStructureAsync(read, false, timeout.Token);
        try { return await job.WaitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            _ = job.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("База не ответила при чтении структуры.");
        }
    }

    internal Task StructureWriteAsync(Action<ConstructorRepository> write, CancellationToken ct = default) =>
        StructureWriteAsync(r => { write(r); return true; }, ct);

    internal Task<T> StructureWriteAsync<T>(Func<ConstructorRepository, T> write, CancellationToken ct = default) =>
        RunStructureAsync(write, true, ct);

    private async Task<T> RunStructureAsync<T>(Func<ConstructorRepository, T> operation, bool write, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var user = CurrentUser.Key;
        // Привязка вложенных связей задается на вызывающем потоке. В окне берем
        // только уже смонтированные адреса без открытия файлов.
        var connections = CaptureAutoConnections(new DbField());
        var gate = write ? _structureWriter : _structureReaders;
        if (!await gate.WaitAsync(TimeSpan.FromSeconds(8), ct).ConfigureAwait(false))
            throw new TimeoutException("Предыдущее обращение к структуре базы еще не завершилось.");
        try
        {
            return await Task.Run(() => WithAutoConnections(connections, repo =>
            {
                var ctx = repo.AutoContext;
                ctx.Database.OpenConnection();
                T Run()
                {
                    CheckStructureAccess(ctx, repo.Permissions, write);
                    ct.ThrowIfCancellationRequested();
                    if (CurrentUser.Key != user) throw new InvalidOperationException("Текущий пользователь изменился.");
                    // Начатую запись не объявляем отмененной из-за закрытия окна. Ее исход определяет COMMIT.
                    return operation(repo);
                }
                return write ? repo.ExecuteAtomicWrite(Run) : Run();
            }, CreateStructureRepository), ct).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    internal int NextNodePosition(bool group) => 1000 + (group
        ? db.DbGroups.Max(g => (int?)g.Position) ?? 0
        : db.DbCollections.Max(c => (int?)c.Position) ?? 0);

    internal int NextExistingFieldPosition(int collectionId)
    {
        if (!db.DbCollections.Any(c => c.Id == collectionId))
            throw new InvalidOperationException("Коллекция больше недоступна.");
        return NextFieldPosition(collectionId);
    }

    private ConstructorRepository CreateStructureRepository(AppDbContext ctx) => new(ctx)
    {
        MountedBaseId = MountedBaseId,
        Permissions = Permissions is null ? null : new PermissionService(ctx) { DbId = Permissions.DbId },
        FileAutoPermissions = AutoFilePermissions,
        ReferenceViewer = Permissions,
    };

    private void CheckStructureAccess(AppDbContext ctx, PermissionService? rights, bool write)
    {
        if ((MountedBaseId > 0 && ReadRelationBaseId(ctx) != MountedBaseId)
            || (write && MountedBaseId == 0 && (Permissions is not null || UsesSharedCellQueue)))
            throw new DbUpdateConcurrencyException("Не удалось подтвердить номер базы. Подключите базу заново.");
        if (rights is null) return;
        rights.Reload(notify: false);
        if (!rights.AccessGranted || Permissions?.AccessGranted == false)
            throw new PermissionDeniedException(PermAction.ViewCollection);
    }

    // У массовых операций свои транзакции и контрольные точки. Держим одно подключение
    // от сверки файла и прав до завершения всех пакетов, не создавая внешнюю транзакцию.
    private ConstructorRepository OpenStructureOperation(AppDbContext ctx, bool write = true)
    {
        ctx.Database.OpenConnection();
        var repo = CreateStructureRepository(ctx);
        CheckStructureAccess(ctx, repo.Permissions, write);
        return repo;
    }
}
