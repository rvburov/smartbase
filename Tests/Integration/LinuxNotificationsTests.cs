using SmartBase.Notifications.Platforms;
using Tmds.DBus;

namespace SmartBase.Tests.Integration;

/// <summary>
/// В CI тест идет под dbus-run-session. Имя тестовой службы уникально, баннеры
/// в графическую оболочку не отправляются. Ожидаем ответ и сигнал с настоящей шины.
/// </summary>
public sealed class LinuxNotificationsTests
{
    [SkippableFact]
    public async Task Notification_manager_binds_to_dbus()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Баннеры D-Bus используются в Linux");
        Skip.If(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")),
            "Нет шины сеанса D-Bus (запускать под dbus-run-session)");

        using var connection = new Connection(Address.Session);
        await connection.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var address = $"org.smartbase.Tests.Banners{Guid.NewGuid():N}";
        var service = new BannerService();
        await connection.RegisterObjectAsync(service);
        await connection.RegisterServiceAsync(address);
        using var notifier = new LinuxNotifier(address);
        var clicked = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        notifier.Activated += tag => clicked.TrySetResult(tag);

        await notifier.ShowAsync("Проверка", "Дело <А> & Б", "calendar-1");
        Assert.Equal("Дело &lt;А&gt; &amp; Б", service.Body);
        Assert.Equal(["default", "Открыть"], service.Actions);
        service.Close(1);
        await notifier.ShowAsync("Второй", "", "task-2");
        service.Click(1);
        service.Click(2);

        Assert.Equal("task-2", await clicked.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    public sealed class BannerService : IDesktopBanners
    {
        private Action<(uint Id, string Action)>? _click;
        private Action<(uint Id, uint Reason)>? _closed;
        private uint _next;

        public ObjectPath ObjectPath => "/org/freedesktop/Notifications";
        public string? Body { get; private set; }
        public string[] Actions { get; private set; } = [];

        public Task<string[]> GetCapabilitiesAsync() =>
            Task.FromResult<string[]>(["body", "body-markup", "actions"]);

        public Task<uint> NotifyAsync(string appName, uint replacesId, string icon, string title, string body,
            string[] actions, IDictionary<string, object> hints, int timeout)
        {
            Body = body;
            Actions = actions;
            return Task.FromResult(++_next);
        }

        public void Click(uint id) => _click?.Invoke((id, "default"));
        public void Close(uint id) => _closed?.Invoke((id, 2));

        public Task<IDisposable> WatchActionInvokedAsync(Action<(uint Id, string Action)> handler, Action<Exception> onError)
        {
            _click += handler;
            return Task.FromResult<IDisposable>(new Watch(() => _click -= handler));
        }

        public Task<IDisposable> WatchNotificationClosedAsync(Action<(uint Id, uint Reason)> handler, Action<Exception> onError)
        {
            _closed += handler;
            return Task.FromResult<IDisposable>(new Watch(() => _closed -= handler));
        }

        private sealed class Watch(Action remove) : IDisposable
        {
            public void Dispose() => remove();
        }
    }
}
