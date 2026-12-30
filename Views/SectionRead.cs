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

    // Один набор на конкретное окно дат, фильтр или поколение раздела. Сохраняем
    // и успешно полученные части, и еще работающий запрос после таймаута. Повтор
    // не должен запускать второй такой же подсчет или перечитывать все соседние базы.
    internal sealed class Batch(int retries = 3)
    {
        private sealed record Count(int Value);
        internal async Task<int> CountAsync(ConstructorRepository repo, string name, Func<Task<int>> read) =>
            (await ReadAsync(repo, name, "число событий", async () => new Count(await read())))?.Value ?? 0;

        private readonly Dictionary<(ConstructorRepository Repo, string Part), Task> _reads = [];
        private readonly HashSet<Task> _late = [];
        private int _attempt;
        internal bool Missed { get; private set; }

        internal async Task<T?> ReadAsync<T>(ConstructorRepository repo, string name, string part,
            Func<Task<T>> read, TimeSpan? budget = null) where T : class
        {
            var key = (repo, part);
            Task<T>? prior;
            lock (_reads)
            {
                prior = _reads.GetValueOrDefault(key) as Task<T>;
                if (prior is { IsCompleted: false })
                {
                    // Не занимаем еще одно место. Работа продолжает держать исходное.
                    _late.Add(prior);
                    Missed = true;
                    return null;
                }
                if (prior is not null) _late.Remove(prior);
                if (prior is { IsCompletedSuccessfully: true }) return prior.Result;
            }
            var result = await RunAsync(repo, name, () =>
            {
                var job = read();
                lock (_reads) _reads[key] = job;
                return job;
            }, budget);
            if (result is null)
            {
                lock (_reads)
                {
                    Missed = true;
                    if (_reads.TryGetValue(key, out var late) && !late.IsFaulted && !late.IsCanceled)
                        _late.Add(late);
                }
            }
            return result;
        }

        internal async Task<bool> RetryAsync(Func<bool> current)
        {
            if (!Missed || !current()) return false;
            // Исчерпание повторов не отменяет уже идущий запрос. Дожидаемся его
            // без нового обращения к базе и без удержания закрытого раздела.
            Task[] late;
            lock (_reads) late = _late.ToArray();
            var retry = _attempt < retries;
            if (late.Length == 0 && !retry) return false;
            var delay = TimeSpan.FromSeconds(_attempt switch { 0 => 2, 1 => 8, _ => 30 });
            if (late.Length == 0) await Task.Delay(delay);
            else
            {
                var ready = Task.WhenAny(late);
                while (current())
                {
                    if (ready.IsCompleted) break;
                    try { await ready.WaitAsync(retry ? delay : TimeSpan.FromSeconds(5)); }
                    catch (TimeoutException) { if (retry) break; }
                }
                if (!current()) return false;
                if (!retry && late.All(t => t.IsFaulted || t.IsCanceled)) return false;
            }
            if (!current()) return false;
            lock (_reads) _late.RemoveWhere(t => t.IsCompleted);
            _attempt++;
            Missed = false;
            return true;
        }
    }

    // Страница принадлежит конкретному массиву заглушек. Уход со страницы или
    // повторное открытие того же номера не должны получить результат старого запроса.
    internal static async Task FillPageAsync(SemaphoreSlim slots, Func<bool> current, Func<Task> read, Action failed)
    {
        for (var attempt = 0; current(); attempt++)
        {
            await slots.WaitAsync();
            try
            {
                if (current()) await read();
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!current()) return;
                if (attempt >= 3 || DbHealthMonitor.IsCorruptionError(ex) ||
                    !(ex is TimeoutException or IOException || DbHealthMonitor.IsBusyError(ex) || DbHealthMonitor.IsUnavailableError(ex)))
                {
                    failed();
                    if (Diag.Throttle("section-page", TimeSpan.FromMinutes(1)))
                        Serilog.Log.Warning("Не удалось прочитать страницу календаря или задач. Ошибка {Type}", ex.GetType().Name);
                    return;
                }
            }
            finally { slots.Release(); }
            await Task.Delay(500 << attempt);
        }
    }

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
        catch (Exception ex) when (ex is not OutOfMemoryException)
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
