using System.Runtime.CompilerServices;
using SmartBase.Utils;

namespace SmartBase.Database;

/// <summary>
/// Новое имя пользователя — во все подключенные базы. Базу, которая в этот миг занята чужой
/// записью или не отвечает, не пропускаем: подключение уже состоялось, и другого повода записать
/// имя до следующего запуска не будет. Повторяем, пока база подключена и имя в ней прежнее.
/// </summary>
internal static class ProfileNameSync
{
    // На базу — один повтор: смена имени, пришедшая следом, снимает прежнее ожидание.
    private static readonly ConditionalWeakTable<DatabaseManager, object> Latest = new();

    private static readonly TimeSpan FirstPause = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan LongestPause = TimeSpan.FromSeconds(30);

    /// <summary>Завершается, когда с каждой базой все решено: имя записано, база отключена либо
    /// записать его нельзя и ожидание не поможет.</summary>
    internal static Task RunAsync(Workspace workspace) =>
        Task.WhenAll(workspace.Mounted.Select(db => SyncAsync(workspace, db)));

    private static async Task SyncAsync(Workspace workspace, DatabaseManager db)
    {
        var ticket = new object();
        Latest.AddOrUpdate(db, ticket);
        // Отключенной базе имя запишет подключение (EnsureCurrentUserRegistered).
        bool Current() => ReferenceEquals(workspace.Get(db.DbId), db)
            && Latest.TryGetValue(db, out var latest) && ReferenceEquals(latest, ticket);

        for (var pause = FirstPause; Current(); pause = Min(pause * 2, LongestPause))
        {
            try
            {
                // Имя берется в момент записи, а уже записанное не пишется второй раз, поэтому
                // повтор безопасен и после коммита, ответ на который потерялся.
                await db.Permissions.RunIsolatedAsync(db.Constructor.MountedBaseId,
                    p => { p.SyncDisplayName(); return true; }, write: true).ConfigureAwait(false);
                return;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (!Current()) return;
                DbErrors.HandleRead(error, db.Path);
                // Без номера базы запись отклоняется всегда, незнакомая ошибка сама не пройдет.
                if (db.Constructor.MountedBaseId <= 0
                    || !DbHealthMonitor.IsBusyError(error) && !DbHealthMonitor.IsUnavailableError(error)) return;
            }
            await Task.Delay(pause).ConfigureAwait(false);
        }
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
