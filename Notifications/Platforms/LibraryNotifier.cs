using DesktopNotifications;
using Serilog;
using SmartBase.Logging;

namespace SmartBase.Notifications.Platforms;

/// <summary>
/// Windows. Показываем баннер через библиотеку DesktopNotifications (ее <c>INotificationManager</c>
/// создается в Program.BuildAvaloniaApp). Она посылает уведомление от имени приложения (иконка
/// из ярлыка/AUMID) и отдает колбэк клика. Метку записи
/// связываем с объектом <see cref="Notification"/> и достаем в событии активации.
/// </summary>
internal sealed class LibraryNotifier : INativeNotifier
{
    private readonly INotificationManager _manager;
    // Метка (tag) по показанному уведомлению; ограничено, чтобы не расти в долгих сессиях.
    // Show идет с UI-потока, событие активации библиотека поднимает со своего — под локом.
    private readonly OrderedDictionary<Notification, string> _tags = new();
    private readonly Lock _lock = new();
    private const int Limit = 200;

    public event Action<string>? Activated;

    public LibraryNotifier(INotificationManager manager)
    {
        _manager = manager;
        _manager.NotificationActivated += OnActivated;
    }

    public void Show(string title, string body, string tag) =>
        _ = ShowAsync(title, body, tag);

    internal async Task ShowAsync(string title, string body, string tag)
    {
        Notification? notice = null;
        try
        {
            notice = new Notification { Title = title, Body = body };
            // Менеджер может сообщить о клике еще до завершения показа.
            Remember(notice, tag);
            await _manager.ShowNotification(notice).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Forget(notice);
            if (Diag.Throttle("notify:show", TimeSpan.FromMinutes(10)))
                Log.Warning("Служба ОС не показала баннер ({ErrorType:l})", ex.GetType().Name);
        }
    }

    private void Remember(Notification notice, string tag)
    {
        lock (_lock)
        {
            // При заполнении оставляем доступными остальные недавние баннеры.
            if (_tags.Count >= Limit) _tags.RemoveAt(0);
            _tags.Add(notice, tag);
        }
    }

    private void Forget(Notification? notice)
    {
        if (notice is null) return;
        lock (_lock) _tags.Remove(notice);
    }

    // Любая активация (клик по телу = ActionId "default") открывает запись.
    private void OnActivated(object? sender, NotificationActivatedEventArgs e)
    {
        string? tag;
        lock (_lock) tag = _tags.TryGetValue(e.Notification, out var t) ? t : null;
        if (!string.IsNullOrEmpty(tag)) Activated?.Invoke(tag);
    }
}
