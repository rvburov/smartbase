using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using SmartBase.Utils;

namespace SmartBase.Tests.UiCatalog;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
#if !DEBUG
        // Release-инициализация AppSettings может перенести старую папку данных.
        // Каталог не должен даже запускать этот путь на машине пользователя.
        Console.Error.WriteLine("Экспорт интерфейса разрешен только с -c Debug. Рабочие данные не открыты.");
        return 1;
#else
        try
        {
            var root = FindRoot();
            var outputIndex = Array.IndexOf(args, "--out");
            var output = Path.GetFullPath(outputIndex >= 0 ? args[outputIndex + 1] : Path.Combine(root, "mockup", "native"));
            var lifetime = new ClassicDesktopStyleApplicationLifetime { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            AppBuilder.Configure<CatalogApp>().UseSkia().WithInterFont()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .SetupWithLifetime(lifetime);
            SQLitePCL.Batteries_V2.Init();
            var store = new MemoryStore();
            AppSettings.AttachStore(store);
            CurrentUser.AttachStore(store);
            store.Set("startupModule", "constructor");
            store.Set("autoUpdate", "False");
            store.Set("notificationsEnabled", "False");
            store.Set("backgroundEnabled", "False");
            store.Set("profile.firstName", "Александр");
            store.Set("profile.lastName", "Иванов");
            FontScale.Init();
            ConstructorSettings.Init();
            CalendarSettings.Init();
            TaskSettings.Init();
            ShortcutSettings.Init();
            Scaling.SetScale(1);
            AppTheme.Apply(args.Contains("--dark"));
            using var demo = new DemoWorkspace();
            var capture = new CatalogCapture(root, output);
            Screens.Capture(demo, capture);
            Dialogs.Capture(demo, capture);
            Components.Capture(capture);
            capture.SaveManifest();
            Console.WriteLine($"Настоящий интерфейс: {capture.Count} кадров. Результат: {output}");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
#endif
    }

    private static string FindRoot()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
                if (File.Exists(Path.Combine(directory.FullName, "SmartBase.csproj"))) return directory.FullName;
        throw new DirectoryNotFoundException("Не найден корень SmartBase.");
    }

    private sealed class CatalogApp : SmartBase.App
    {
        public override void OnFrameworkInitializationCompleted() { }
    }

    private sealed class MemoryStore : ISettingsDatabase
    {
        private readonly Dictionary<string, string> _values = [];
        public bool Has(string key) => _values.ContainsKey(key);
        public string? Get(string key) => _values.GetValueOrDefault(key);
        public void Set(string key, string value) => _values[key] = value;
        public void Remove(string key) => _values.Remove(key);
        public IReadOnlyList<string> KeysWithPrefix(string prefix) => _values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToList();
    }
}
