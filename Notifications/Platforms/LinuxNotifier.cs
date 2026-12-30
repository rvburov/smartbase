using DesktopNotifications.FreeDesktop;
using Serilog;
using SmartBase.Logging;
using Tmds.DBus;

namespace SmartBase.Notifications.Platforms;

// Интерфейс нужен генератору прокси Tmds.DBus. Обработчик ошибки обязателен
// для обоих сигналов. Разрыв соединения не должен бросать из потока приема.
[DBusInterface("org.freedesktop.Notifications")]
public interface IDesktopBanners : IDBusObject
{
    Task<string[]> GetCapabilitiesAsync();
    Task<uint> NotifyAsync(string appName, uint replacesId, string icon, string title, string body,
        string[] actions, IDictionary<string, object> hints, int timeout);
    Task<IDisposable> WatchActionInvokedAsync(Action<(uint Id, string Action)> handler, Action<Exception> onError);
    Task<IDisposable> WatchNotificationClosedAsync(Action<(uint Id, uint Reason)> handler, Action<Exception> onError);
}

/// <summary>
/// Linux. Открываем отдельное соединение с пользовательской шиной при первом баннере.
/// Номера действуют только в пределах этого подключения. После обрыва следующая
/// отправка создаст его заново, без таймера опроса или повторного показа старых событий.
/// </summary>
internal sealed class LinuxNotifier(string service = "org.freedesktop.Notifications") : INativeNotifier, IDisposable
{
    private readonly string _service = service;
    private readonly SemaphoreSlim _serial = new(1);
    private readonly OrderedDictionary<uint, string> _tags = new();
    private volatile bool _disposed;
    private Session? _current;

    public event Action<string>? Activated;

    public void Show(string title, string body, string tag) =>
        _ = ShowAsync(title, body, tag);

    internal async Task ShowAsync(string title, string body, string tag)
    {
        // Даже поиск адреса сеанса при первом обращении не должен задерживать окно.
        await _serial.WaitAsync().ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            if (_disposed) return;
            if (_current?.Broken == true) Reset();
            var session = _current ??= new Session(this);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var stop = timeout.Token.Register(session.Disconnect);
            var id = await session.SendAsync(title, body, tag.Length > 0).ConfigureAwait(false);
            if (session.Broken || _disposed) return;
            _tags.Remove(id);
            if (tag.Length == 0) return;
            if (_tags.Count >= 200) _tags.RemoveAt(0);
            _tags.Add(id, tag);
        }
        catch (Exception ex)
        {
            // Отказ отдельного баннера не лишает пользователя уже показанных.
            if (_current is not { Ready: true, Broken: false }) Reset();
            Warn(ex);
        }
        finally { _serial.Release(); }
    }

    // Если сигнал пришел до ответа Notify, дожидаемся регистрации номера.
    private async Task ReceivedAsync(Session session, uint id, bool clicked)
    {
        await _serial.WaitAsync().ConfigureAwait(false);
        string? tag;
        try
        {
            if (_disposed || session.Broken || _current != session || !_tags.Remove(id, out tag)) return;
        }
        finally { _serial.Release(); }
        if (!clicked) return;
        try { Activated?.Invoke(tag); }
        catch (Exception ex) { Warn(ex); }
    }

    private static void Warn(Exception ex)
    {
        if (Diag.Throttle("notify:linux", TimeSpan.FromMinutes(10)))
            Log.Warning("Ошибка службы баннеров Linux ({ErrorType:l})", ex.GetType().Name);
    }

    private void Reset()
    {
        var old = _current;
        _current = null;
        _tags.Clear();
        old?.Disconnect();
    }

    public void Dispose()
    {
        _disposed = true;
        _ = CloseAsync();
    }

    private async Task CloseAsync()
    {
        await _serial.WaitAsync().ConfigureAwait(false);
        try { Reset(); }
        finally { _serial.Release(); }
    }

    private sealed class Session(LinuxNotifier owner)
    {
        private readonly Connection _connection = new(Address.Session);
        private readonly FreeDesktopApplicationContext _context = FreeDesktopApplicationContext.FromCurrentProcess("smartbase");
        private IDesktopBanners? _proxy;
        private bool _markup;
        private bool _actions;
        public bool Ready => _proxy is not null;
        internal volatile bool Broken;

        public async Task OpenAsync()
        {
            await _connection.ConnectAsync().ConfigureAwait(false);
            var proxy = _connection.CreateProxy<IDesktopBanners>(
                owner._service, "/org/freedesktop/Notifications");
            var capabilities = await proxy.GetCapabilitiesAsync().ConfigureAwait(false);
            _markup = capabilities.Contains("body-markup");
            _actions = capabilities.Contains("actions");
            // Оба наблюдателя живут до закрытия этого выделенного соединения.
            if (_actions)
                await proxy.WatchActionInvokedAsync(e =>
                {
                    if (e.Action == "default") _ = owner.ReceivedAsync(this, e.Id, true);
                }, Failed).ConfigureAwait(false);
            await proxy.WatchNotificationClosedAsync(e =>
            {
                _ = owner.ReceivedAsync(this, e.Id, false);
            }, Failed).ConfigureAwait(false);
            _proxy = proxy;
        }

        internal async Task<uint> SendAsync(string title, string body, bool clickable)
        {
            if (_proxy is null) await OpenAsync().ConfigureAwait(false);
            return await _proxy!.NotifyAsync(_context.Name, 0, _context.AppIcon ?? "smartbase", title,
                _markup ? System.Security.SecurityElement.Escape(body) : body,
                _actions && clickable ? ["default", "Открыть"] : [],
                new Dictionary<string, object> { ["desktop-entry"] = "SmartBase" }, -1).ConfigureAwait(false);
        }

        private void Failed(Exception ex)
        {
            if (Broken) return;
            Broken = true;
            Warn(ex);
        }

        internal void Disconnect()
        {
            Broken = true;
            try { _connection.Dispose(); }
            catch (Exception ex) { Warn(ex); }
        }
    }
}
