namespace SmartBase.Core;

/// <summary>Общая очередь больших операций с базами. Выдача следующего места и
/// отмена ожидающего запроса принимают решение под одной блокировкой. После выдачи
/// места кнопка из старого кадра уже не может прервать транзакцию.</summary>
public sealed class HeavyWorkQueue
{
    public static HeavyWorkQueue Shared { get; } = new();
    private readonly LinkedList<TaskCompletionSource<bool>> _waiting = [];
    private bool _busy;

    // Набор записей или столбцов зафиксирован до ожидания. Проверка подключения
    // вызывается в контексте окна после выдачи места. Сам пакет работает в фоне.
    internal async Task<bool> RunBatchAsync(string title, string target, Func<bool> available,
        Action<BatchProgress> work)
    {
        using var job = await EnterAsync(title, target);
        if (job is null) return false;
        if (!available())
        {
            job.Complete("Отменено, подключение изменилось");
            return false;
        }
        using var measure = BackgroundMetrics.Bulk.Measure();
        await BulkWorker.Run(() => work(new BatchProgress(job)));
        job.Complete();
        return true;
    }

    // Синхронный получатель прогресса одного пакета. Не посылаем диспетчеру
    // уведомление на каждую запись и не показываем 100 % до фиксации транзакции.
    internal sealed class BatchProgress(Lease? job) : IProgress<(long Done, long Total)>
    {
        private string _phase = "Выполняется";
        private int _last = -1;

        public void SetPhase(string text)
        {
            _phase = text;
            _last = -1;
            job?.Report(text);
        }

        public void Report((long Done, long Total) value)
        {
            if (job is null || value.Total <= 0) return;
            var pct = (int)Math.Clamp(value.Done * 100.0 / value.Total, 0, 100);
            if (_last == pct) return;
            _last = pct;
            if (pct == 100) job.Report("Сохранение…");
            else job.Report(_phase, pct, 100);
        }
    }

    // Частые короткие сверки не мигают в меню. Долгое ожидание места и само выполнение
    // видны отдельно. Служебное восстановление нельзя снять как обычную команду пользователя.
    internal async Task<T> RunServiceAsync<T>(string title, string target, Func<T> work, CancellationToken ct)
    {
        var id = $"service:{Guid.NewGuid():N}";
        using var delay = new CancellationTokenSource();
        var show = Task.Delay(500, delay.Token);
        var visible = false;
        try
        {
            var entry = EnterAsync(title, target, ct: ct, retain: false, publish: false);
            if (!entry.IsCompleted && await Task.WhenAny(entry, show).ConfigureAwait(false) == show)
            {
                visible = true;
                BackgroundJobs.Report(id, title, $"В очереди · {target}", waiting: true);
            }
            using var lease = await entry.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var job = Task.Run(work, ct);
            if (visible || await Task.WhenAny(job, show).ConfigureAwait(false) == show)
            {
                visible = true;
                BackgroundJobs.Report(id, title, $"Выполняется · {target}");
            }
            return await job.ConfigureAwait(false);
        }
        finally
        {
            delay.Cancel();
            if (visible) BackgroundJobs.Finish(id);
        }
    }

    public async Task<Lease?> EnterAsync(string title, string target, string? icon = null,
        CancellationToken ct = default, bool retain = true, bool publish = true)
    {
        if (ct.IsCancellationRequested) return null;
        var id = $"heavy:{Guid.NewGuid():N}";
        LinkedListNode<TaskCompletionSource<bool>>? node = null;
        lock (_waiting)
        {
            if (_busy)
                node = _waiting.AddLast(new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
            else _busy = true;
        }
        if (node is not null)
        {
            void Cancel()
            {
                lock (_waiting)
                {
                    if (node.List is null) return;
                    _waiting.Remove(node);
                }
                node.Value.TrySetResult(false);
            }
            if (publish) BackgroundJobs.Report(id, title, $"В очереди · {target}", stop: Cancel, icon: icon, waiting: true);
            using var registration = ct.Register(Cancel);
            if (!await node.Value.Task.ConfigureAwait(false))
            {
                if (publish && retain) BackgroundJobs.Complete(id, title, $"Отменено · {target}", icon);
                else if (publish) BackgroundJobs.Finish(id);
                return null;
            }
        }
        var lease = new Lease(this, publish ? id : "", title, target, icon, retain);
        lease.Report("Выполняется");
        return lease;
    }

    private void Release()
    {
        TaskCompletionSource<bool> next;
        lock (_waiting)
        {
            if (_waiting.First is not { } first) { _busy = false; return; }
            next = first.Value;
            _waiting.RemoveFirst();
        }
        next.SetResult(true);
    }

    public sealed class Lease : IDisposable
    {
        private readonly HeavyWorkQueue _queue;
        private readonly object _gate = new();
        private readonly string _id, _title, _target;
        private readonly string? _icon;
        private readonly bool _retain;
        private bool _disposed;
        private string? _result;

        internal Lease(HeavyWorkQueue queue, string id, string title, string target, string? icon, bool retain)
        {
            (_queue, _id, _title, _target, _icon, _retain) = (queue, id, title, target, icon, retain);
        }

        public void Report(string status, int done = 0, int total = 0, Action? stop = null)
        {
            if (_id.Length == 0) return;
            lock (_gate)
            {
                if (_disposed) return;
                BackgroundJobs.Report(_id, _title, $"{status} · {_target}", done, total, stop, _icon);
            }
        }

        public void Complete(string result = "Завершено") => _result = result;

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
            }
            try
            {
                if (_id.Length == 0) return;
                if (_result is null) BackgroundJobs.Fail(_id, _title, $"Не выполнено · {_target}", _icon);
                else if (_retain) BackgroundJobs.Complete(_id, _title, $"{_result} · {_target}", _icon);
                else BackgroundJobs.Finish(_id);
            }
            finally { _queue.Release(); }
        }
    }
}
