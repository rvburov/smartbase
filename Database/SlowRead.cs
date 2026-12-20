namespace SmartBase.Database;

/// <summary>
/// Ожидание чтения, которое может не вернуться. Молчащую базу не ждем: раздел и окно
/// продолжают работу без нее. Но медленная сетевая папка или большая коллекция — не обрыв:
/// пока файл отвечает на пробу пути, чтение дожидаемся, иначе записи этой базы просто
/// пропали бы с экрана.
/// </summary>
internal static class SlowRead
{
    // Предел и для отвечающей базы: запрос на мертвом дескрипторе может не вернуться вовсе,
    // хотя свежая проба того же пути уже проходит.
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ProbeWait = TimeSpan.FromSeconds(3);

    /// <summary>Дождаться <paramref name="job"/>, проверяя базу каждые <paramref name="step"/>.
    /// База не отвечает — <see cref="TimeoutException"/>; само чтение при этом продолжается,
    /// его поздняя ошибка не всплывет необработанной.</summary>
    internal static async Task<T> WaitAsync<T>(Task<T> job, string dbPath, TimeSpan step, CancellationToken ct = default)
    {
        var started = Environment.TickCount64;
        try
        {
            while (true)
            {
                using var pause = CancellationTokenSource.CreateLinkedTokenSource(ct);
                if (await Task.WhenAny(job, Task.Delay(step, pause.Token)).ConfigureAwait(false) == job)
                {
                    pause.Cancel();
                    return await job.ConfigureAwait(false);
                }
                ct.ThrowIfCancellationRequested();
                if (Environment.TickCount64 - started >= Limit.TotalMilliseconds
                    || await DbHealthMonitor.ProbeAsync(dbPath, ProbeWait).ConfigureAwait(false) != DbHealthMonitor.ProbeOutcome.Ok)
                    throw new TimeoutException("База не ответила вовремя.");
            }
        }
        finally
        {
            if (!job.IsCompleted)
                _ = job.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
}
