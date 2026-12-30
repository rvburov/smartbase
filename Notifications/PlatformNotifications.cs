using DesktopNotifications;
using SmartBase.Notifications.Platforms;

namespace SmartBase.Notifications;

/// <summary>
/// Баннер и значок по ОС. Менеджер Windows создает Program.BuildAvaloniaApp.
/// Linux подключается к пользовательской шине только для показа баннера.
/// </summary>
public static class PlatformNotifications
{
    /// <param name="libManager">Менеджер Windows. При ошибке создания передается null.</param>
    public static INativeNotifier CreateNotifier(INotificationManager? libManager)
    {
        if (OperatingSystem.IsMacOS()) return new MacNotifier();
        if (OperatingSystem.IsLinux()) return new LinuxNotifier();
        if (OperatingSystem.IsWindows() && libManager is not null) return new LibraryNotifier(libManager);
        return new NullNotifier();
    }

    /// <param name="windowHandle">Нативный хэндл главного окна (нужен только Windows —
    /// ITaskbarList3.SetOverlayIcon); macOS/Linux его игнорируют.</param>
    public static IAppBadge CreateBadge(Func<nint>? windowHandle = null)
    {
        if (OperatingSystem.IsMacOS())   return new MacBadge();
        if (OperatingSystem.IsWindows()) return new WindowsBadge(windowHandle ?? (() => nint.Zero));
        if (OperatingSystem.IsLinux())   return new LinuxBadge();
        return new NullBadge();
    }

    private sealed class NullNotifier : INativeNotifier
    {
        public event Action<string>? Activated { add { } remove { } }
        public void Show(string title, string body, string tag) { }
    }

    private sealed class NullBadge : IAppBadge
    {
        public void SetCount(int count) { }
    }
}
