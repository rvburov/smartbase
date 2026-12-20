using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SmartBase.Controls.Components;
using SmartBase.Controls.Dialogs;
using SmartBase.ViewModels.ConstructorDb;
using SmartBase.Controls.Widgets;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Utils;
using SmartBase.Views;
using SmartBase.Views.ConstructorDb;

namespace SmartBase.Tests.Sections;

/// <summary>Настоящее главное окно на маленькой временной базе. Снятые разделы документов и
/// заметок не меняют колонки конструктора, записи, архивные настройки и файлы хранилища.</summary>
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
            var vault = Path.Combine(directory, "vault");
            var nested = Directory.CreateDirectory(Path.Combine(vault, "Папка")).FullName;
            Directory.CreateDirectory(Path.Combine(vault, "Пустая папка"));
            Directory.CreateDirectory(Path.Combine(vault, ".trash"));
            File.WriteAllBytes(Path.Combine(nested, "План.md"),
                new byte[] { 0xEF, 0xBB, 0xBF }.Concat(System.Text.Encoding.UTF8.GetBytes("# План\r\n\r\n**Текст** заметки\r\n")).ToArray());
            File.WriteAllText(Path.Combine(vault, "Вторая.md"), "Обычная заметка\n");
            File.WriteAllBytes(Path.Combine(vault, ".trash", "Старая.md"), [35, 32, 120, 10]);
            File.WriteAllBytes(Path.Combine(nested, "attachment.bin"), [0, 1, 2, 255]);
            var vaultFiles = Directory.GetFiles(vault, "*", SearchOption.AllDirectories)
                .ToDictionary(file => Path.GetRelativePath(vault, file), File.ReadAllBytes);
            var vaultFolders = Directory.GetDirectories(vault, "*", SearchOption.AllDirectories)
                .Select(folder => Path.GetRelativePath(vault, folder)).Order(StringComparer.Ordinal).ToArray();
            var noteSettings = new Dictionary<string, string>
            {
                ["notesVault"] = vault, ["notesLastFile"] = "Папка/План.md",
                ["notesViewMode"] = "source", ["notesSort"] = "desc",
                ["shortcut.notes.bold"] = "Ctrl+Alt+B", ["shortcut.notesTree.rename"] = "Ctrl+Alt+F2",
            };
            foreach (var (key, value) in noteSettings) settings.Set(key, value);
            ShortcutSettings.Init();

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
            var description = repo.AddField(new DbField
                { CollectionId = collection, Name = "Описание", FieldType = "text", IsDescription = true }).Id!.Value;
            const string markdown = "# Заголовок\n\n**Сохраненное** описание записи.";
            repo.SetFieldValue(record, description, markdown);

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
            var markdownEditor = panel.FindControl<TextBox>("MarkdownEditor")
                ?? throw new InvalidOperationException("Пропал общий редактор описания записи.");
            var footer = panel.FindControl<FooterPage>("FooterBar")
                ?? throw new InvalidOperationException("Пропал футер страницы записи.");
            footer.IsPreview = false;
            Pump(window);
            Expect(markdownEditor.Classes.Contains("notesEditor") && markdownEditor.IsEffectivelyVisible
                && markdownEditor.Text == markdown,
                "общий TextBox описания сохранил стиль и исходный Markdown");
            const string editedMarkdown = "# Измененное описание\n\n**Правка** общего редактора записи.";
            markdownEditor.Text = editedMarkdown;
            Pump(window);
            Expect(repo.GetFieldValues(record)[description] == editedMarkdown,
                "правка общего редактора сохраняет Markdown в запись");
            footer.IsPreview = true;
            Pump(window);
            var preview = panel.FindControl<AppMarkdown>("MarkdownPreview");
            Expect(preview is { IsEffectivelyVisible: true } && preview.Markdown == editedMarkdown
                && preview.Children.Count > 0,
                "переключение просмотра использует общий рендер Markdown");
            footer.IsPreview = false;
            Pump(window);
            markdownEditor.Text = markdown;
            Pump(window);
            Expect(repo.GetFieldValues(record)[description] == markdown,
                "возврат в редактор сохраняет возможность вернуть исходное описание");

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
            Expect(root.ColumnDefinitions[1].ActualWidth < 1 && panel.IsVisible,
                "скрытие боковой панели сохраняет открытую запись");
            activity.SetSidebarOpen(true);
            Pump(window);
            Expect(root.ColumnDefinitions[1].ActualWidth > 1 && panel.IsVisible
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
            Expect(repo.GetFieldValues(record)[description] == markdown,
                "Markdown-описание записи сохранено после переключения панелей");
            Expect(settings.Get("startupModule") == "library", "старое значение запуска библиотеки не перезаписано");
            window.Close();
            Dispatcher.UIThread.RunJobs();
            settings.Set("startupModule", "notes");
            window = new MainWindow(workspace) { Width = 1500, Height = 900 };
            window.Show();
            Pump(window);
            Expect((string?)Field(window, "_activeModule") == "constructor",
                "старый запуск заметок открывает конструктор");
            Expect(settings.Get("startupModule") == "notes", "старое значение запуска заметок не перезаписано");
            var secondActivity = Required<ActivityBar>(window, "ActivityBarControl");
            Expect(secondActivity.FindControl<Control>("NotesBtn") is null
                && window.FindControl<Control>("NotesSidebar") is null,
                "кнопка и боковая панель заметок отсутствуют");
            Call(window, "ShowModule", "settings");
            Pump(window);
            Expect(!window.GetVisualDescendants().OfType<Control>().Any(control =>
                control.Name is "NotesPanel" or "NotesVaultBox" or "NotesModule"),
                "в настройках нет панели и редактора хранилища заметок");
            foreach (var (key, value) in noteSettings)
                Expect(settings.Get(key) == value, $"архивная настройка {key} сохранена");
            var currentFiles = Directory.GetFiles(vault, "*", SearchOption.AllDirectories)
                .Select(file => Path.GetRelativePath(vault, file)).Order(StringComparer.Ordinal).ToArray();
            Expect(currentFiles.SequenceEqual(vaultFiles.Keys.Order(StringComparer.Ordinal)),
                "состав файлов хранилища не изменился");
            foreach (var (relative, bytes) in vaultFiles)
                Expect(bytes.SequenceEqual(File.ReadAllBytes(Path.Combine(vault, relative))),
                    $"файл хранилища {relative} не изменен");
            Expect(vaultFolders.SequenceEqual(Directory.GetDirectories(vault, "*", SearchOption.AllDirectories)
                .Select(folder => Path.GetRelativePath(vault, folder)).Order(StringComparer.Ordinal)),
                "папки хранилища, включая пустые, сохранены");
            Expect(repo.GetFieldValues(record)[description] == markdown,
                "Markdown-описание записи сохранено после повторного открытия окна");
            var setup = new SmartBase.Views.Settings.SettingsView();
            setup.Initialize(registry, _ => false);
            foreach (var close in new[] { false, true })
            {
                var path = Path.Combine(directory, close ? "closed.db" : "hidden.db");
                var owner = new Window();
                owner.Show();
                var creation = setup.CreateAndRegisterAsync(owner, path);
                if (close) owner.Close();
                else owner.Hide();
                var until = Environment.TickCount64 + 15_000;
                while (!creation.IsCompleted && Environment.TickCount64 < until)
                {
                    Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(10);
                }
                if (!creation.IsCompleted) throw new TimeoutException("Создание базы не завершилось.");
                creation.GetAwaiter().GetResult();
                var registered = registry.GetAll().Any(d => d.Path == path);
                Expect(File.Exists(path) && registered != close, close
                    ? "после закрытия окна фоновое создание не обращается к реестру"
                    : "скрытие окна в трей не мешает регистрации созданной базы");
                if (!close) owner.Close();
            }
            CheckLostShare(window, workspace, directory, Expect);
            Console.WriteLine($"Главное окно: проверок {assertions}, расхождений 0.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"ПРОВАЛ: главное окно после удаления разделов: {error}");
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

    private static void CheckLostShare(MainWindow window, Workspace workspace, string directory, Action<bool, string> expect)
    {
        var folder = Directory.CreateDirectory(Path.Combine(directory, "папка")).FullName;
        var away = Path.Combine(directory, "пропала");
        var path = Path.Combine(folder, "общая.db");
        NetworkPath.ForceNetwork(path);
        try
        {
            DatabaseManager.CreateSqliteFile(path);
            var entry = workspace.Registry.Add("прерывание", path);
            var db = workspace.Mount(entry) ?? throw new InvalidOperationException("База не подключилась");
            var repo = db.Constructor;
            var collection = repo.AddCollection(new DbCollection { Name = "Цель" }).Id!.Value;
            var id = repo.AddRecord(new DbRecord { CollectionId = collection, Title = "Запись" }).Id!.Value;
            var field = repo.AddField(new DbField
                { CollectionId = collection, Name = "Описание", FieldType = "text", IsDescription = true }).Id!.Value;
            repo.SetFieldValue(id, field, "до обрыва");
            Call(window, "ShowModule", "constructor");
            Call(window, "SyncMountedToUi", false);
            var panel = Required<RecordPageView>(window, "RecordPanel");
            Call(window, "OpenRecordPanel", repo.MountedBaseId, id);
            Wait(() => panel.Shows(repo), "межбазовая панель открыта");
            var editor = panel.FindControl<TextBox>("MarkdownEditor")!;
            expect(editor.Text == "до обрыва", "панель прочитала исходное значение");
            Directory.Move(folder, away);
            // Никакого RunJobs между последним символом и закрытием панели.
            editor.Text = "печатал при обрыве";
            Call(window, "OnDatabaseLost", entry.Id, "файл не найден");
            expect(!panel.Shows(repo) && Field(window, "_lastOpened") is null,
                "при потере цели закрылась панель без перехода к такой же записи основной базы");
            var button = Required<Button>(window, "SharedDraftsButton");
            Wait(() => button.IsVisible && !SharedCellEdits.Busy(repo), "кнопка черновиков видна до возврата папки");
            expect(!Directory.Exists(folder), "окно не создало замену папке");
            var saved = SharedCellEdits.Unconfirmed().Single(r => r.Path == path);
            expect(saved.Value == "печатал при обрыве" && saved.Expected == "до обрыва",
                "последний ввод сохранен до очистки панели");
            Directory.Move(away, folder);
            var returned = workspace.Mount(entry) ?? throw new InvalidOperationException("Не удалось вернуть базу");
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Pump(window);
            var dialog = window.OwnedWindows.OfType<SharedDraftsDialog>().Single();
            expect(Required<TextBox>(dialog, "ValueBox").Text == saved.Value, "диалог показывает полный черновик");
            Required<Button>(dialog, "RetryBtn").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Wait(() => !button.IsVisible && !SharedCellEdits.Busy(returned.Constructor), "явное сохранение подтверждено");
            expect(returned.Constructor.GetFieldValues(id)[field] == saved.Value,
                "после возврата значение прочитано в исходной базе");
        }
        finally
        {
            foreach (var draft in SharedCellEdits.Unconfirmed().Where(r => r.Path == path))
                SharedCellEdits.Discard(draft);
            NetworkPath.Forget(path);
        }

        void Wait(Func<bool> ready, string message)
        {
            var until = Environment.TickCount64 + 15_000;
            while (!ready() && Environment.TickCount64 < until)
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Thread.Sleep(10);
            }
            expect(ready(), message);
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
