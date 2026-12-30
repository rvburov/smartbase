using SmartBase.Core;

namespace SmartBase.Tests.Unit;

public sealed class HeavyWorkQueueTests : IDisposable
{
    private readonly string _title = Guid.NewGuid().ToString("N");
    private BackgroundJob[] Jobs => BackgroundJobs.All.Where(j => j.Title == _title).ToArray();

    [Fact]
    public async Task Bulk_selection_waits_cancels_and_rechecks_the_database_on_its_turn()
    {
        var queue = new HeavyWorkQueue();
        using var first = await queue.EnterAsync(_title, "Коллекция", publish: false);
        Assert.NotNull(first);
        bool available = true;
        var count = 0;
        var cancelled = queue.RunBatchAsync(_title, "Выбор", () => true, _ => count++);
        var switched = queue.RunBatchAsync(_title, "Отключена", () => available, _ => count++);
        Assert.Equal(2, Jobs.Count(j => j.Waiting));
        var cancel = Jobs.Single(j => j.Detail.Contains("Выбор")).Stop;
        Assert.NotNull(cancel);
        cancel();
        Assert.False(await cancelled.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(switched.IsCompleted);
        available = false;
        first.Complete();
        first.Dispose();
        Assert.False(await switched.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, count);

        Assert.True(await queue.RunBatchAsync(_title, "Открыта", () => true, progress =>
        {
            progress.SetPhase("Копирование");
            progress.Report((2_000_000_000L, 4_000_000_000L));
            var current = Assert.Single(Jobs, j => !j.Finished);
            Assert.Equal(50, current.Done);
            Assert.Equal(100, current.Total);
            Assert.Null(current.Stop);
            progress.Report((4_000_000_000L, 4_000_000_000L));
            Assert.Equal(0, Assert.Single(Jobs, j => !j.Finished).Total);
            count++;
        }));
        Assert.Equal(1, count);
        Assert.All(Jobs, job => Assert.True(job.Finished));
    }

    [Fact]
    public async Task Failure_in_a_batch_does_not_release_its_position_until_the_writer_finishes()
    {
        var queue = new HeavyWorkQueue();
        using var release = new ManualResetEventSlim(false);
        var first = queue.RunBatchAsync(_title, "Пакет", () => true, _ =>
        {
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            throw new IOException();
        });
        var next = queue.RunBatchAsync(_title, "Следующая", () => true, _ => { });
        Assert.Contains(Jobs, job => job.Waiting && job.Detail.Contains("Следующая"));
        release.Set();
        await Assert.ThrowsAsync<IOException>(() => first);
        Assert.True(await next.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains(Jobs, job => job.Failed && job.Detail.Contains("Пакет"));
        Assert.Contains(Jobs, job => job.Finished && job.Detail.Contains("Следующая"));
    }

    [Fact]
    public void Background_work_distinguishes_open_and_completed_intervals()
    {
        var counter = new BackgroundMetrics.Counter("Чтение");
        var empty = counter.Read();
        Assert.Equal(0, empty.Started);
        Assert.Null(empty.AverageMs);
        Assert.Null(empty.MaxMs);
        using var one = counter.Measure();
        using var two = counter.Measure();
        Assert.Equal(2, counter.Read().Running);
        two.Dispose();
        two.Dispose();
        var snapshot = counter.Read();
        one.Dispose();
        Assert.Equal(2, snapshot.Started);
        Assert.Equal(1, snapshot.Running);
        Assert.Equal(snapshot.AverageMs, snapshot.MaxMs);
        Assert.Equal("—", snapshot.Columns(TimeSpan.FromMilliseconds(59_999))[3]);
        Assert.Equal(1d.ToString("N1"), snapshot.Columns(TimeSpan.FromSeconds(120))[3]);
        Assert.Equal(0, counter.Read().Running);
    }

    [Fact]
    public void Process_percentage_uses_only_interval_and_can_exceed_a_core()
    {
        var initial = new BackgroundMetrics.ProcessSample(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(8), 1024 * 1024);
        var again = initial with { At = TimeSpan.FromSeconds(70), Cpu = TimeSpan.FromSeconds(8.6) };
        Assert.Null(initial.PercentFrom(null));
        Assert.Null(initial.PercentFrom(initial));
        Assert.Null(initial.PercentFrom(again));
        Assert.Equal(1d, again.PercentFrom(initial)!.Value, 6);
        Assert.Equal(150d, (again with { Cpu = TimeSpan.FromSeconds(98) }).PercentFrom(initial)!.Value, 6);
        Assert.Equal(0d, (again with { Cpu = initial.Cpu }).PercentFrom(initial));
        Assert.Contains("между замерами", again.Describe(initial));
        Assert.Contains($"{1d / Environment.ProcessorCount:N2} %", again.Describe(initial));
        Assert.Contains("МиБ", initial.Describe(null));
        Assert.DoesNotContain("между замерами", initial.Describe(null));
    }

    [Fact]
    public async Task Bulk_commands_use_one_worker_and_isolate_the_callers_context_after_a_failure()
    {
        var owner = new AsyncLocal<string> { Value = "первый" };
        var worker = await BulkWorker.Run(() =>
        {
            Assert.Equal("первый", owner.Value);
            Assert.Same(TaskScheduler.Default, TaskScheduler.Current);
            Assert.True(Thread.CurrentThread.IsBackground);
            return Environment.CurrentManagedThreadId;
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => BulkWorker.Run(() =>
        {
            owner.Value = "прервано";
            throw new InvalidOperationException();
        }));
        Assert.Equal("первый", owner.Value);
        owner.Value = "второй";
        var next = await BulkWorker.Run(() => (id: Environment.CurrentManagedThreadId, owner.Value));
        Assert.Equal(worker, next.id);
        Assert.Equal("второй", next.Value);
    }

    public void Dispose()
    {
        foreach (var job in Jobs) BackgroundJobs.Finish(job.Id);
    }

    [Fact]
    public async Task Fifteen_requests_run_in_order_and_cancelled_requests_never_start()
    {
        var queue = new HeavyWorkQueue();
        var tasks = Enumerable.Range(0, 15).Select(i => queue.EnterAsync(_title, $"База {i}")).ToArray();
        Assert.Equal(14, Jobs.Count(j => j.Waiting));
        Assert.Single(Jobs, j => !j.Waiting && j.Stop is null);
        var staleCancel = Jobs.Single(j => j.Detail.EndsWith("База 1", StringComparison.Ordinal)).Stop!;
        Jobs.Single(j => j.Detail.EndsWith("База 8", StringComparison.Ordinal)).Stop!();
        Assert.Null(await tasks[8]);
        for (int i = 0; i < tasks.Length; i++)
        {
            if (i == 8) continue;
            using var current = await tasks[i].WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(current);
            if (i == 1) staleCancel();
            Assert.Single(Jobs, j => !j.Finished && !j.Waiting && !j.Failed);
            Assert.All(tasks.Skip(i + 1).Where(t => t != tasks[8]), t => Assert.False(t.IsCompleted));
            if (i != 2) current.Complete();
        }
        Assert.Single(Jobs, j => j.Failed);
        Assert.Equal(10, Jobs.Count(j => j.Finished));
        Assert.EndsWith("База 14", Jobs.First(j => j.Finished).Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_broken_observer_does_not_strand_the_queue()
    {
        static void Broken() => throw new ObjectDisposedException("panel");
        var queue = new HeavyWorkQueue();
        BackgroundJobs.Changed += Broken;
        try
        {
            using var current = await queue.EnterAsync(_title, "1");
            var pending = queue.EnterAsync(_title, "2");
            current!.Complete();
            current.Dispose();
            using var next = await pending.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.NotNull(next);
            next.Complete();
        }
        finally { BackgroundJobs.Changed -= Broken; }
    }

    [Fact]
    public async Task Cancellation_token_does_not_affect_an_active_writer_and_double_release_is_safe()
    {
        var queue = new HeavyWorkQueue();
        using var cancellation = new CancellationTokenSource();
        using var active = await queue.EnterAsync(_title, "1", ct: cancellation.Token);
        Assert.NotNull(active);
        var cancelled = queue.EnterAsync(_title, "2", ct: cancellation.Token);
        var third = queue.EnterAsync(_title, "3");
        cancellation.Cancel();
        Assert.Null(await cancelled);
        Assert.False(third.IsCompleted);
        active.Complete();
        active.Dispose();
        using var next = await third.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(next);
        var last = queue.EnterAsync(_title, "4");
        active.Dispose();
        Assert.False(last.IsCompleted);
        next.Complete();
        next.Dispose();
        using var end = await last;
        Assert.NotNull(end);
        end.Complete();
    }
}
