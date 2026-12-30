using DesktopNotifications;
using SmartBase.Notifications.Platforms;

namespace SmartBase.Tests.Unit;

public sealed class LibraryNotifierTests
{
    [Theory]
    [InlineData("throw")]
    [InlineData("faulted")]
    [InlineData("canceled")]
    public void Failed_banner_does_not_route_a_click(string failure)
    {
        using var manager = new Manager();
        var notifier = new LibraryNotifier(manager);
        var seen = new List<string>();
        notifier.Activated += seen.Add;
        manager.Show = _ => failure switch
        {
            "throw" => throw new InvalidOperationException(),
            "faulted" => Task.FromException(new InvalidOperationException()),
            _ => Task.FromCanceled(new CancellationToken(canceled: true)),
        };

        notifier.Show("Событие", "", "lost");
        manager.Click(0);

        Assert.Empty(seen);
    }

    [Fact]
    public async Task Late_failure_removes_only_its_own_tag()
    {
        using var manager = new Manager();
        var notifier = new LibraryNotifier(manager);
        var seen = new List<string>();
        notifier.Activated += seen.Add;
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Show = _ => pending.Task;
        var slow = notifier.ShowAsync("Событие", "", "failed");
        Assert.False(slow.IsCompleted);
        manager.Show = _ => Task.CompletedTask;
        notifier.Show("Событие", "", "delivered");

        pending.SetException(new InvalidOperationException());
        await slow.WaitAsync(TimeSpan.FromSeconds(5));
        manager.Click(0);
        manager.Click(1);

        Assert.Equal(["delivered"], seen);
    }

    [Fact]
    public void Click_during_show_and_recent_tags_survive_rotation()
    {
        using var manager = new Manager();
        var notifier = new LibraryNotifier(manager);
        var seen = new List<string>();
        notifier.Activated += seen.Add;
        manager.Show = _ =>
        {
            manager.Click(0);
            return Task.CompletedTask;
        };
        notifier.Show("Событие", "", "first");
        manager.Show = _ => Task.CompletedTask;
        for (var i = 1; i <= 200; i++) notifier.Show("Событие", "", $"tag{i}");

        manager.Click(0);
        manager.Click(1);
        manager.Click(199);
        manager.Click(200);

        Assert.Equal(["first", "tag1", "tag199", "tag200"], seen);
    }

    private sealed class Manager : INotificationManager
    {
        private readonly List<Notification> _sent = [];
        public Func<Notification, Task> Show { get; set; } = _ => Task.CompletedTask;
        public string LaunchActionId => "default";
        public NotificationManagerCapabilities Capabilities => default;
        public event EventHandler<NotificationActivatedEventArgs>? NotificationActivated;
        public event EventHandler<NotificationDismissedEventArgs>? NotificationDismissed { add { } remove { } }
        public void Click(int index) => NotificationActivated?.Invoke(this, new(_sent[index], LaunchActionId));
        public Task ShowNotification(Notification notification, DateTimeOffset? expirationTime)
        {
            _sent.Add(notification);
            return Show(notification);
        }

        public Task Initialize() => Task.CompletedTask;
        public Task HideNotification(Notification notification) => throw new NotSupportedException();
        public Task ScheduleNotification(Notification notification, DateTimeOffset deliveryTime, DateTimeOffset? expirationTime) =>
            throw new NotSupportedException();
        public void Dispose() { }
    }
}
