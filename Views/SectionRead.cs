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
    private static readonly ConditionalWeakTable<ConstructorRepository, SemaphoreSlim> Readers = new();

    internal static Task<T> Isolated<T>(ConstructorRepository source, Func<ConstructorRepository, T> read) =>
        Task.Run(() =>
        {
            using var context = new AppDbContext(source.DbPath);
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
            using var timeout = new CancellationTokenSource(budget ?? TimeSpan.FromSeconds(8));
            await slots.WaitAsync(timeout.Token).ConfigureAwait(false);
            async Task<T> Run()
            {
                try { return await read().ConfigureAwait(false); }
                finally { slots.Release(); }
            }
            var job = Run();
            _ = job.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted |
                TaskContinuationOptions.ExecuteSynchronously);
            return await job.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DbErrors.HandleRead(ex, repo.DbPath);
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
