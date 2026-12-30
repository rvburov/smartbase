using System.Collections.Concurrent;

namespace SmartBase.Core;

/// <summary>
/// После получения места в очереди запускаем синхронные пакеты на одном фоновом
/// потоке. Нативная память SQLite используется повторно в том же потоке. Если каждый
/// пакет отдавать случайному потоку пула, у каждого могут остаться свои десятки
/// мегабайт свободных страниц. В ожидании поток спит, таймера нет.
/// </summary>
internal static class BulkWorker
{
    private static readonly TaskFactory Factory = new(CancellationToken.None,
        TaskCreationOptions.DenyChildAttach | TaskCreationOptions.HideScheduler |
        TaskCreationOptions.RunContinuationsAsynchronously, TaskContinuationOptions.None, new WorkerScheduler());

    internal static Task<T> Run<T>(Func<T> action) => Factory.StartNew(action);
    internal static Task Run(Action action) => Factory.StartNew(action);

    private sealed class WorkerScheduler : TaskScheduler
    {
        private readonly BlockingCollection<Task> _tasks = new();
        private readonly Thread _thread;

        public WorkerScheduler()
        {
            // Контекст первого вызова (пользователь, временные ссылки) не принадлежит
            // потоку. Каждая отдельная Task переносит и восстанавливает собственный.
            _thread = new Thread(Loop) { IsBackground = true, Name = "SmartBase.Bulk" };
            _thread.UnsafeStart();
        }

        private void Loop()
        {
            while (true) TryExecuteTask(_tasks.Take());
        }

        public override int MaximumConcurrencyLevel => 1;
        protected override IEnumerable<Task> GetScheduledTasks() => _tasks.ToArray();
        protected override void QueueTask(Task task) => _tasks.Add(task);
        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) =>
            !taskWasPreviouslyQueued && Thread.CurrentThread == _thread && TryExecuteTask(task);
    }
}
