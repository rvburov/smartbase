using System.Runtime.CompilerServices;
using Avalonia.Threading;
using SmartBase.Database;
using SmartBase.Database.Repositories;
using SmartBase.Logging;
using SmartBase.Utils;

namespace SmartBase.Views;

/// <summary>Сводные разделы могут показать ответ одних баз, пока другая недоступна.
/// У таймаута нет права освободить место за реально продолжающееся чтение.</summary>
internal static class SectionRead
{
    internal static bool SameActiveIds(IReadOnlyDictionary<int, HashSet<int>>? current,
                                       IReadOnlyDictionary<int, HashSet<int>> next)
    {
        if (current is null || current.Count != next.Count) return false;
        foreach (var (dbId, ids) in next)
            if (!current.TryGetValue(dbId, out var mine) || !mine.SetEquals(ids)) return false;
        return true;
    }

    private static readonly ConditionalWeakTable<ConstructorRepository, SemaphoreSlim> Readers = new();

    // Через столько проверяем, отвечает ли база. Медленную ждем дальше (см. SlowRead).
    private static readonly TimeSpan CheckAfter = TimeSpan.FromSeconds(8);

    internal static Task<T> Isolated<T>(ConstructorRepository source, Func<ConstructorRepository, T> read) =>
        Task.Run(() =>
        {
            using var context = new AppDbContext(source.DbPath)
            {
                ExpectedBaseId = source.UsesSharedCellQueue ? source.MountedBaseId : 0,
            };
            context.ApplyPerformancePragmas();
            return read(new ConstructorRepository(context) { Permissions = source.Permissions });
        });

    internal static async Task<T?> RunAsync<T>(ConstructorRepository repo, string name,
        Func<Task<T>> read, TimeSpan? budget = null) where T : class
    {
        try
        {
            if (!repo.IsPostgres && !NetworkPath.IsKnownNetwork(repo.DbPath) && budget is null)
                return await read();

            var slots = Readers.GetValue(repo, _ => new SemaphoreSlim(3));
            using var waiting = new CancellationTokenSource();
            async Task<T> Run()
            {
                await slots.WaitAsync(waiting.Token).ConfigureAwait(false);
                try { return await read().ConfigureAwait(false); }
                finally { slots.Release(); }
            }
            // Кто не дождался места, в очереди не остается: начатые чтения держат свои места сами.
            try { return await SlowRead.WaitAsync(Run(), repo.DbPath, budget ?? CheckAfter).ConfigureAwait(false); }
            finally { waiting.Cancel(); }
        }
        catch (Exception ex)
        {
            // Таймаут ожидания (SlowRead) в журнал пишется один раз — ниже, с именем базы.
            // Через HandleRead он давал вторую запись «БД недоступна» о том же чтении. Монитору
            // о нем сообщаем как прежде: если база молчит, он это проверит сам.
            if (ex is TimeoutException) DbErrors.ReportFailure?.Invoke(repo.DbPath, ex);
            else DbErrors.HandleRead(ex, repo.DbPath);
            if (Diag.Throttle("section-read:" + repo.DbPath, TimeSpan.FromMinutes(1)))
            {
                Serilog.Log.Warning(ex, "Не удалось получить часть данных раздела из базы «{Name:l}»", name);
                Dispatcher.UIThread.Post(() => DbErrors.Notify?.Invoke(
                    $"Не удалось прочитать базу «{name}». Данные раздела могут быть неполными."));
            }
            return null;
        }
    }
}
