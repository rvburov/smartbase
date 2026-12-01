using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SmartBase.Controls.Components;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Utils;
using SmartBase.Views;
using SmartBase.Views.ConstructorDb;

namespace SmartBase.Tests.Sections;

/// <summary>Настоящее главное окно на маленькой временной базе. Снятый раздел документов
/// не меняет колонки конструктора, страницу записи и переключение боковой панели.</summary>
internal static class RemovedLibraryMainWindowChecks
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    public static int Run()
    {
        AppBuilder.Configure<SmartBase.App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();
        SQLitePCL.Batteries_V2.Init();
        var settings = new MemoryStore();
        AppSettings.AttachStore(settings);
        CurrentUser.AttachStore(settings);
        settings.Set("startupModule", "library");
        settings.Set("autoUpdate", "False");
        settings.Set("notificationsEnabled", "False");
        FontScale.Init();
        ConstructorSettings.Init();
        CalendarSettings.Init();
        TaskSettings.Init();
        ShortcutSettings.Init();
        Scaling.SetScale(1);

        var directory = Path.Combine(Path.GetTempPath(), "sb-mainwindow-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var dataPath = Path.Combine(directory, "database.db");
        var appPath = Path.Combine(directory, "app.db");
        DatabaseRegistry? registry = null;
        Workspace? workspace = null;
        MainWindow? window = null;
        var assertions = 0;
        try
        {
            registry = DatabaseRegistry.Open(dataPath, appPath);
            var entry = registry.GetAll().Single(db => db.IsDefault);
            var manager = DatabaseManager.Open(entry.Id, entry.Name, dataPath);
            workspace = Workspace.Attach(registry, manager);
            var repo = manager.Constructor;
            var collection = repo.AddCollection(new DbCollection { Name = "Малая коллекция" }).Id!.Value;
            var text = repo.AddField(new DbField
                { CollectionId = collection, Name = "Текст", FieldType = "text" }).Id!.Value;
            var record = repo.AddRecord(new DbRecord
                { CollectionId = collection, Title = "Проверка страницы записи" }).Id!.Value;
            repo.SetFieldValue(record, text, "Сохраненное значение");

            window = new MainWindow(workspace) { Width = 1500, Height = 900 };
            window.Show();
            Pump(window);
            Expect((string?)Field(window, "_activeModule") == "constructor",
                "старый стартовый раздел открывает конструктор");
            var activity = Required<ActivityBar>(window, "ActivityBarControl");
            Expect(activity.FindControl<Control>("LibraryBtn") is null,
                "кнопка удаленного раздела отсутствует");
            Expect(window.FindControl<Control>("LibrarySidebar") is null
                && window.FindControl<Control>("LibraryReader") is null,
                "боковая панель и читатель удаленного раздела отсутствуют");

            var constructor = Required<ConstructorControllerView>(window, "ConstructorModule");
            var panel = Required<RecordPageView>(window, "RecordPanel");
            var root = Required<Grid>(window, "RootGrid");
            var host = Required<Grid>(window, "ModulesHost");
            typeof(MainWindow).GetField("_currentConstructorDbId", Private)!.SetValue(window, manager.DbId);
            constructor.OpenFrom(repo, collection);
            Call(window, "ApplyConstructorContentVisibility", true);
            Pump(window);
            Expect(constructor.IsVisible && root.ColumnDefinitions[3].ActualWidth > 1,
                "коллекция открывается в центральной колонке");

            Call(window, "OpenRecordPanel", 0, record);
            Pump(window);
            var recordWidth = root.ColumnDefinitions[5].ActualWidth;
            Expect(panel.IsVisible && recordWidth > 1 && constructor.IsVisible,
                "страница записи открывается рядом с коллекцией");
            Expect(root.ColumnDefinitions[3].ActualWidth > 1 && Grid.GetColumnSpan(host) == 1,
                "коллекция использует обычную колонку без перекрытия");
            var editor = panel.GetVisualDescendants().OfType<TextBox>()
                .FirstOrDefault(box => box.IsEffectivelyVisible && box.IsEnabled);
            if (editor is not null)
            {
                editor.Focus();
                Pump(window);
                Expect(panel.IsKeyboardFocusWithin, "доступный редактор записи принимает фокус");
            }

            Call(window, "ApplyConstructorContentVisibility", false);
            Pump(window);
            Expect(panel.IsVisible && !constructor.IsVisible && root.ColumnDefinitions[3].ActualWidth < 1,
                "скрытие коллекции раскрывает запись на рабочую область");
            Expect(root.ColumnDefinitions[5].ActualWidth > recordWidth,
                "раскрытая запись занимает освободившуюся ширину");
            Call(window, "ApplyConstructorContentVisibility", true);
            Pump(window);
            Expect(constructor.IsVisible && panel.IsVisible
                && Math.Abs(root.ColumnDefinitions[5].ActualWidth - recordWidth) < 1,
                "возврат коллекции сохраняет ширину страницы записи");

            activity.SetSidebarOpen(false);
            Pump(window);
            Expect(root.ColumnDefinitions[2].ActualWidth < 1 && panel.IsVisible,
                "скрытие боковой панели сохраняет открытую запись");
            activity.SetSidebarOpen(true);
            Pump(window);
            Expect(root.ColumnDefinitions[2].ActualWidth > 1 && panel.IsVisible
                && Math.Abs(root.ColumnDefinitions[5].ActualWidth - recordWidth) < 1,
                "возврат боковой панели сохраняет ширину страницы записи");

            Call(window, "ShowModule", "settings");
            Pump(window);
            Expect(!panel.IsVisible && root.ColumnDefinitions[5].ActualWidth < 1,
                "настройки скрывают правую колонку записи");
            Call(window, "ShowModule", "constructor");
            Pump(window);
            Expect(panel.IsVisible && constructor.IsVisible
                && Math.Abs(root.ColumnDefinitions[5].ActualWidth - recordWidth) < 1,
                "возврат в конструктор восстанавливает открытую запись");

            Call(window, "ApplyConstructorContentVisibility", false);
            Call(window, "CloseRecordPanel");
            Pump(window);
            Expect(!panel.IsVisible && constructor.IsVisible && root.ColumnDefinitions[5].ActualWidth < 1
                && root.ColumnDefinitions[3].ActualWidth > 1,
                "закрытие раскрытой записи возвращает коллекцию");
            Expect(repo.GetFieldValues(record)[text] == "Сохраненное значение",
                "переключение панелей не меняет данные записи");
            Console.WriteLine($"Главное окно: проверок {assertions}, расхождений 0.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"ПРОВАЛ: главное окно после удаления библиотеки: {error}");
            return 1;
        }
        finally
        {
            if (window is not null)
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
            workspace?.Dispose();
            registry?.Dispose();
            SqliteGate.ClearAllPools();
            try { Directory.Delete(directory, recursive: true); }
            catch (IOException) { /* Временные занятые файлы останутся для диагностики. */ }
            catch (UnauthorizedAccessException) { /* Настоящие данные не затрагиваются. */ }
        }

        void Expect(bool condition, string message)
        {
            assertions++;
            if (!condition) throw new InvalidOperationException(message);
            Console.WriteLine("  OK: " + message);
        }
    }

    private static object? Field(object owner, string name) =>
        owner.GetType().GetField(name, Private)!.GetValue(owner);

    private static void Call(object owner, string name, params object[] arguments)
    {
        var method = owner.GetType().GetMethods(Private)
            .Single(m => m.Name == name && m.GetParameters().Length == arguments.Length);
        method.Invoke(owner, arguments);
    }

    private static T Required<T>(Window window, string name) where T : Control =>
        window.FindControl<T>(name) ?? throw new InvalidOperationException($"Не найден контрол {name}.");

    private static void Pump(Window window)
    {
        for (var pass = 0; pass < 8; pass++)
        {
            Dispatcher.UIThread.RunJobs();
            if (window.IsVisible) window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    private sealed class MemoryStore : ISettingsDatabase
    {
        private readonly Dictionary<string, string> _values = [];
        public bool Has(string key) => _values.ContainsKey(key);
        public string? Get(string key) => _values.GetValueOrDefault(key);
        public void Set(string key, string value) => _values[key] = value;
        public void Remove(string key) => _values.Remove(key);
        public IReadOnlyList<string> KeysWithPrefix(string prefix) =>
            _values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToList();
    }
}
