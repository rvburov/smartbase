using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.EntityFrameworkCore;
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
            void WaitForMarkdown()
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                do
                {
                    Pump(window);
                    if (!SharedCellEdits.Busy(repo)) break;
                    Thread.Sleep(5);
                } while (watch.Elapsed < TimeSpan.FromSeconds(5));
                Expect(!SharedCellEdits.Busy(repo) && !SharedCellEdits.Unconfirmed().Any(d => d.Path == repo.DbPath),
                    "описание сохранено без конфликтов");
            }

            const string editedMarkdown = "# Измененное описание\n\n**Правка** общего редактора записи.";
            markdownEditor.Text = editedMarkdown;
            WaitForMarkdown();
            Expect(repo.GetFieldValues(record)[description] == editedMarkdown,
                "правка общего редактора сохраняет Markdown в запись");
            Call(window, "CloseRecordPanel");
            Pump(window);
            Call(window, "OpenRecordPanel", 0, record);
            Pump(window);
            Expect(panel.IsVisible && markdownEditor.Text == editedMarkdown,
                "после повторного открытия записи виден сохраненный Markdown");
            footer.IsPreview = true;
            Pump(window);
            var preview = panel.FindControl<AppMarkdown>("MarkdownPreview");
            Expect(preview is { IsEffectivelyVisible: true } && preview.Markdown == editedMarkdown
                && preview.Children.Count > 0,
                "переключение просмотра использует общий рендер Markdown");
            footer.IsPreview = false;
            Pump(window);
            markdownEditor.Text = markdown;
            WaitForMarkdown();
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
            var holder = new Border { Child = setup };
            var shortcutWindow = new Window { Content = holder, Width = 1100, Height = 800 };
            try
            {
                shortcutWindow.Show();
                setup.ShowCategory("shortcuts");
                var rows = setup.FindControl<StackPanel>("ShortcutsList")!.Children;
                var initial = rows[0];
                holder.Child = null;
                var custom = ShortcutGesture.Parse("Ctrl+Shift+C")!.Value;
                ShortcutSettings.SetGesture("table.copy", custom);
                Expect(ReferenceEquals(initial, rows[0]), "отсоединенные настройки не перестраивают список сочетаний");
                holder.Child = setup;
                Expect(!ReferenceEquals(initial, rows[0]), "при возврате настройки подхватывают изменения сочетаний");
                var rebound = rows[0];
                ShortcutSettings.Reset("table.copy");
                Expect(!ReferenceEquals(rebound, rows[0]), "сброс сочетания обновил открытый список");
            }
            finally
            {
                holder.Child = null;
                shortcutWindow.Close();
                ShortcutSettings.Reset("table.copy");
            }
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
            CheckEditsDuringReads(window, workspace, directory, Expect);
            CheckFailedReload(window, workspace, directory, Expect);
            CheckRowsRetry(window, workspace, directory, Expect);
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

    // Правка, сделанная, пока фон перечитывает ту же строку или столбцы, не теряется. Рядом подключена
    // общая база, поэтому и основная читает записи в фоне.
    private static void CheckEditsDuringReads(MainWindow window, Workspace workspace, string directory, Action<bool, string> expect)
    {
        var path = Path.Combine(directory, "соседняя общая.db");
        NetworkPath.ForceNetwork(path);
        DatabaseManager.CreateSqliteFile(path);
        var entry = workspace.Registry.Add("соседняя общая", path);
        if (workspace.Mount(entry) is null) throw new InvalidOperationException("База не подключилась");
        var repo = workspace.Default.Constructor;
        var collection = repo.AddCollection(new DbCollection { Name = "Правки" }).Id!.Value;
        var text = repo.AddField(new DbField { CollectionId = collection, Name = "Текст", FieldType = "text" }).Id!.Value;
        var first = repo.AddRecord(new DbRecord { CollectionId = collection, Title = "Первая" }).Id!.Value;
        var last = repo.AddRecord(new DbRecord { CollectionId = collection, Title = "Последняя" }).Id!.Value;
        repo.SetFieldValue(first, text, "до правки");
        var key = text.ToString();
        var grows = ConstructorSettings.PasteGrowsTable;
        try
        {
            Call(window, "ShowModule", "constructor");
            Call(window, "SyncMountedToUi", false);
            expect(repo.NeedsRelationSnapshot && !repo.UsesSharedCellQueue, "основная база читает записи в фоне");
            var module = Required<ConstructorControllerView>(window, "ConstructorModule");
            var table = Required<TableView>(module, "TableViewCtrl");
            var grid = Required<SmartBase.Views.ConstructorDb.DrawnGrid.GridPanel>(table, "RecordsGrid");
            void Open()
            {
                module.OpenFrom(repo, collection);
                Wait(() => grid.Rows is { } rows && rows.FindCachedByRecordId(first) is not null);
            }
            Open();
            var row = grid.Rows!.FindCachedByRecordId(first)!;
            expect(row.GetRaw(text) == "до правки", "строка прочитана");

            // Чтение строки уже закончилось, но его ответ еще ждет окно.
            grid.Rows.RefreshRecord(first);
            Thread.Sleep(700);
            row[key] = "набрано в таблице";
            Settle();
            expect(row.GetRaw(text) == "набрано в таблице" && repo.GetFieldValues(first)[text] == "набрано в таблице",
                "запоздалое чтение строки не вернуло прежнее значение");

            var panel = Required<RecordPageView>(window, "RecordPanel");
            PropertyRowVm Card() => ((Dictionary<int, PropertyRowVm>)Field(panel, "_rowsByField")!)[text];
            typeof(MainWindow).GetField("_currentConstructorDbId", Private)!.SetValue(window, workspace.Default.DbId);
            Call(window, "OpenRecordPanel", 0, first);
            Wait(() => panel.IsVisible && panel.Shows(repo) && Card().Value == "набрано в таблице");
            Settle();   // кнопка панели открывает запись второй раз
            void Neighbour(string value, Action during, string message)
            {
                using (var context = new AppDbContext(repo.DbPath))
                    context.Database.ExecuteSqlRaw("UPDATE db_field_values SET Value = {0} WHERE RecordId = {1} AND FieldId = {2}", value, first, text);
                panel.ReloadFromDb();
                during();
                Wait(() => Card().Value == value);
                expect(Card().Value == value, message);
            }
            Neighbour("сосед 1", () => Call(panel, "NotifyRecordChanged"), "своя правка во время чтения не отменила показ чужой насовсем");
            var old = new RecordPageViewModel(repo, first, collection);
            Neighbour("сосед 2", () => panel.Show(repo, first, collection, 0, old), "повторное открытие записи не оставило в панели старый снимок");
            Call(window, "CloseRecordPanel");
            Settle();

            // Столбцы перечитаны, пока открыто окно фильтра: выбор в окне остается в силе.
            var columns = (List<TableColumnDef>)Field(table, "_colDefs")!;
            Call(table, "ShowFilterFlyout", table, columns.First(c => c.Key == key));
            var flyout = table.LastOpenedFilter!;
            T[] Parts<T>() where T : Control => ((Control)flyout.Content!).GetSelfAndLogicalDescendants().OfType<T>().ToArray();
            Wait(() => Parts<CheckBox>().Any(c => c.IsChecked is not null && c.IsEnabled));
            Settle();
            var reload = table.ReloadWrittenColumnsAsync(repo, collection);
            table.ReloadColumns();
            Wait(() => reload.IsCompleted);
            expect(reload.Result, "следующее перечитывание столбцов не превращает прежнее в отказ");
            Parts<TextBox>().First(t => t.Watermark == "Поиск значений...").Text = "набрано";
            Settle();
            Parts<Button>().First(b => b.Content as string == "Готово")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Settle();
            var filters = (Dictionary<string, HashSet<string>>)Field(table, "_filters")!;
            expect(filters.ContainsKey(key), "«Готово» применяет отбор и после перечитывания столбцов");
            filters.Clear();
            Open();

            // Запись удалена в фоне, и счет, взятый уже без нее, пришел раньше поправки.
            Wait(() => grid.Rows is { CountIsEstimate: false });
            var extra = repo.AddRecord(new DbRecord { CollectionId = collection, Title = "Лишняя" }).Id!.Value;
            Open();
            Wait(() => grid.Rows is { CountIsEstimate: false, DataCount: 3 });
            var counted = table.CountVersion;
            repo.DeleteRecordsIsolated([extra]);
            table.ReloadRowsStructural();
            Wait(() => table.CountVersion != counted);
            table.ReloadRowsStructural(-1, counted);
            Wait(() => grid.Rows is { CountIsEstimate: false });
            expect(grid.Rows!.DataCount == 2, $"поправка не вычла удаленную запись второй раз: строк {grid.Rows.DataCount} из 2");

            // Вставка завела строки, а выделение за это время ушло: значения ложатся на выбранное место.
            ConstructorSettings.SetPasteGrowsTable(true);
            if (!TopLevel.GetTopLevel(table)!.Clipboard!.SetTextAsync("1\n2\n3\n4").Wait(2000)) throw new TimeoutException("Буфер");
            int Records() => repo.GetRecords(collection).Count;
            void Paste(Action during)
            {
                var column = ((List<TableColumnDef>)Field(table, "_colDefs")!).FindIndex(c => c.Key == key);
                Call(table, "SetCellSelection", new CellRange(1, column, 1, column));
                EventHandler act = (_, _) => during();
                table.TableStructureChanged += act;
                try
                {
                    var paste = table.PasteCellsAsync();
                    Wait(() => paste.IsCompleted);
                    paste.GetAwaiter().GetResult();
                }
                finally { table.TableStructureChanged -= act; }
                Settle();
            }
            Paste(() => Call(table, "SetCellSelection", new CellRange(0, 0, 0, 0)));
            var pasted = repo.GetRecords(collection).Select(r => repo.GetFieldValues(r.Id!.Value).GetValueOrDefault(text)).ToArray();
            expect(pasted is [_, "1", "2", "3", "4"], $"вставка закончена на выбранном месте: {string.Join(", ", pasted)}");

            // Таблицу закрыли, пока вставка заводила строки: пустых строк за собой она не оставляет.
            Open();
            var before = Records();
            if (!TopLevel.GetTopLevel(table)!.Clipboard!.SetTextAsync(string.Join('\n', Enumerable.Range(1, 9))).Wait(2000)) throw new TimeoutException("Буфер");
            var most = 0;
            Paste(() => { most = Math.Max(most, Records()); table.Clear(); });
            expect(most > before && Records() == before, $"брошенная вставка убрала свои строки: было {before}, заводила до {most}, осталось {Records()}");
            expect(repo.GetFieldValues(last)[text] == "1", "значения прежних строк не тронуты");
        }
        finally { ConstructorSettings.SetPasteGrowsTable(grows); }

        // Отложенное перечитывание идет по таймеру окна, а таймеры работают только в цикле сообщений.
        void Turn(int milliseconds)
        {
            using var turn = new CancellationTokenSource(milliseconds);
            Dispatcher.UIThread.MainLoop(turn.Token);
            Pump(window);
        }
        void Settle() => Turn(400);
        void Wait(Func<bool> ready)
        {
            var until = Environment.TickCount64 + 15_000;
            do Turn(20); while (!ready() && Environment.TickCount64 < until);
        }
    }

    // Короткий отказ чтения при живой базе: открытая коллекция остается на экране.
    private static void CheckFailedReload(MainWindow window, Workspace workspace, string directory, Action<bool, string> expect)
    {
        var folder = Directory.CreateDirectory(Path.Combine(directory, "занятая")).FullName;
        var away = Path.Combine(directory, "занятая временно");
        var path = Path.Combine(folder, "общая.db");
        NetworkPath.ForceNetwork(path);
        var notify = DbErrors.Notify;
        var notes = new List<string>();
        try
        {
            DatabaseManager.CreateSqliteFile(path);
            var entry = workspace.Registry.Add("занятая", path);
            var repo = (workspace.Mount(entry) ?? throw new InvalidOperationException("База не подключилась")).Constructor;
            var collection = repo.AddCollection(new DbCollection { Name = "Открытая" }).Id!.Value;
            var other = repo.AddCollection(new DbCollection { Name = "Соседняя" }).Id!.Value;
            var record = repo.AddRecord(new DbRecord { CollectionId = collection, Title = "Запись" }).Id!.Value;
            Call(window, "ShowModule", "constructor");
            Call(window, "SyncMountedToUi", false);
            var module = window.FindControl<ConstructorControllerView>("ConstructorModule")!;
            bool Reading() => Field(module, "_opening") is not null;
            module.OpenFrom(repo, collection);
            Wait(() => module.CurrentCollectionId == collection && !Reading());
            expect(module.CurrentCollectionId == collection, "коллекция общей базы открыта");

            // Долгая загрузка окна «Отображение записей» видна. Без менеджера карточек сообщения копятся в списке.
            var manager = typeof(AppNotifications).GetField("_manager", BindingFlags.Static | BindingFlags.NonPublic)!;
            var pending = (List<(NoticeBanner.BannerKind Kind, string Text)>)typeof(AppNotifications)
                .GetField("_pending", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            var cards = manager.GetValue(null);
            manager.SetValue(null, null);
            using (var neighbour = SqliteGate.NewConnection($"Data Source={path};Pooling=False"))
            {
                neighbour.Open();
                using var command = neighbour.CreateCommand();
                command.CommandText = "BEGIN EXCLUSIVE";
                command.ExecuteNonQuery();
                Call(module, "OpenRecordDisplayDialog");
                Wait(() => pending.Any(p => p.Text.Contains("Отображение записей")));
                expect(pending.Any(p => p.Text.Contains("Отображение записей")), "о долгой загрузке окна сказано");
                command.CommandText = "ROLLBACK";
                command.ExecuteNonQuery();
            }
            manager.SetValue(null, cards);
            pending.Clear();
            Wait(() => window.OwnedWindows.OfType<RecordDisplayDialog>().Any());
            var display = window.OwnedWindows.OfType<RecordDisplayDialog>().SingleOrDefault();
            expect(display is not null, "окно «Отображение записей» открылось после ожидания");
            display!.Close();
            Pump(window);

            DbErrors.Notify = notes.Add;
            DbHealthMonitor.ProbeOverride = target => target == path ? (true, true) : null;
            Directory.Move(folder, away);
            module.Refresh();
            Wait(() => !Reading());
            expect(module.CurrentCollectionId == collection && Required<TableView>(module, "TableViewCtrl").IsVisible,
                "неудачное перечитывание не закрыло открытую коллекцию");
            expect(notes.Any(n => n.Contains("прежние данные")), "о прежних данных на экране сказано");

            // Выбранное действие не выполнено: человек обязан об этом узнать.
            void Refused(string text, string message, Action act)
            {
                notes.Clear();
                act();
                Wait(() => notes.Any(n => n.Contains(text)));
                expect(notes.Any(n => n.Contains(text)), message);
            }
            var table = Required<TableView>(module, "TableViewCtrl");
            Refused("действие не выполнено", "отказ открыть окно «Отображение записей» виден",
                () => Call(module, "OpenRecordDisplayDialog"));
            Refused("изменение не сохранено", "отказ вставки, которой нужны новые строки, виден",
                () => Call(table, "GrowForPasteAsync", new string[][] { ["1"], ["2"], ["3"] }, new CellRange(0, 1, 0, 1)));
            Refused("изменение не сохранено", "отказ сдвинуть запись виден", () => Call(table, "MoveRecord", record, true));
            Refused("Не удалось сохранить", "незнакомая ошибка записи видна",
                () => DbErrors.HandleAction(new InvalidOperationException("проверка"), path));

            module.OpenFrom(repo, other);
            Wait(() => !Reading());
            expect(module.CurrentCollectionId is null, "коллекция, которую не прочитали, не открыта");
            Directory.Move(away, folder);
            module.OpenFrom(repo, other);
            Wait(() => module.CurrentCollectionId == other && !Reading());
            expect(module.CurrentCollectionId == other, "после возврата чтения коллекция открывается");
        }
        finally
        {
            DbHealthMonitor.ProbeOverride = null;
            DbErrors.Notify = notify;
            NetworkPath.Forget(path);
        }

        void Wait(Func<bool> ready)
        {
            var until = Environment.TickCount64 + 15_000;
            do
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Thread.Sleep(10);
            }
            while (!ready() && Environment.TickCount64 < until);
            Pump(window);
        }
    }

    // Строки таблицы не перечитались при живой базе: повтор приходит сам, без нового обновления, и не
    // обрывает набор в ячейке.
    private static void CheckRowsRetry(MainWindow window, Workspace workspace, string directory, Action<bool, string> expect)
    {
        var folder = Directory.CreateDirectory(Path.Combine(directory, "повтор")).FullName;
        var away = Path.Combine(directory, "повтор временно");
        var path = Path.Combine(folder, "общая.db");
        NetworkPath.ForceNetwork(path);
        try
        {
            DatabaseManager.CreateSqliteFile(path);
            var entry = workspace.Registry.Add("повтор", path);
            var repo = (workspace.Mount(entry) ?? throw new InvalidOperationException("База не подключилась")).Constructor;
            var collection = repo.AddCollection(new DbCollection { Name = "Повтор" }).Id!.Value;
            var text = repo.AddField(new DbField { CollectionId = collection, Name = "Текст", FieldType = "text" }).Id!.Value;
            var ids = new[] { "Первая", "Вторая", "Третья" }.Select(title =>
                repo.AddRecord(new DbRecord { CollectionId = collection, Title = title }).Id!.Value).ToArray();
            foreach (var id in ids) repo.SetFieldValue(id, text, id == ids[0] ? "да" : "нет");
            Call(window, "ShowModule", "constructor");
            Call(window, "SyncMountedToUi", false);
            var module = Required<ConstructorControllerView>(window, "ConstructorModule");
            var table = Required<TableView>(module, "TableViewCtrl");
            var grid = Required<SmartBase.Views.ConstructorDb.DrawnGrid.GridPanel>(table, "RecordsGrid");
            module.OpenFrom(repo, collection);
            bool Loaded() => grid.Rows?.TryGetCached(0) is { IsLoading: false };
            Wait(() => module.CurrentCollectionId == collection && grid.DataRowCount == 3 && Loaded());
            Turn(1000);   // события о заведенных записях обновляют таблицу еще раз
            Wait(Loaded);
            expect(grid.DataRowCount == 3 && Loaded(), "коллекция для повтора открыта");

            // Сосед скрыл и раскрасил запись; события об этом нет, узнать можно только чтением.
            Neighbour($"INSERT INTO record_display (CollectionId, RecordId, Visible, Level) VALUES ({collection}, {ids[1]}, 0, 1)");
            DbHealthMonitor.ProbeOverride = target => target == path ? (true, true) : null;
            Directory.Move(folder, away);
            table.ReloadRows();
            Wait(() => Field(grid, "_rowsRetry") is not null);
            expect(grid.DataRowCount == 3, "после отказа чтения на экране прежние строки");
            Turn(1200);
            expect((int)Field(grid, "_rowsAttempt")! > 1 && grid.DataRowCount == 3, "повтор при том же отказе продолжается");

            var column = grid.Columns.ToList().FindIndex(c => c.Key == text.ToString());
            typeof(TableView).GetMethod("BeginEdit", Private)!.Invoke(table, [0, column, false]);
            expect(table.IsCellEditing, "правка ячейки открыта");
            Directory.Move(away, folder);
            Wait(() => Field(grid, "_hiddenRecords") is true);
            Turn(500);
            expect(table.IsCellEditing && grid.DataRowCount == 3, "повтор не оборвал набор в ячейке");
            Call(table, "CancelEdit", false);
            Wait(() => grid.DataRowCount == 2);
            expect(grid.DataRowCount == 2 && Field(grid, "_rowsRetry") is null && (int)Field(grid, "_rowsAttempt")! == 0,
                "строки обновились сами после возврата чтения");

            // Отбор выбран, а список под него не прочитан: воронка уже горит, строки догоняют ее сами.
            Directory.Move(folder, away);
            grid.SetQuery(new Dictionary<string, HashSet<string>> { [text.ToString()] = ["да"] }, null, true);
            Wait(() => Field(grid, "_rowsRetry") is not null);
            expect(grid.DataRowCount == 2, "при отказе отбора строки прежние");
            Directory.Move(away, folder);
            Wait(() => grid.DataRowCount == 1);
            expect(grid.DataRowCount == 1, "отбор применился сам после возврата чтения");

            // Закрытая таблица ничего не ждет.
            Directory.Move(folder, away);
            table.ReloadRows();
            Wait(() => Field(grid, "_rowsRetry") is not null);
            table.Clear();
            expect(Field(grid, "_rowsRetry") is null, "закрытие таблицы снимает повтор");
            Directory.Move(away, folder);
        }
        finally
        {
            DbHealthMonitor.ProbeOverride = null;
            NetworkPath.Forget(path);
        }

        void Neighbour(string sql)
        {
            using var connection = SqliteGate.NewConnection($"Data Source={path};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
        // Повтор идет по таймеру окна, а таймеры работают только в цикле сообщений.
        void Turn(int milliseconds)
        {
            using var turn = new CancellationTokenSource(milliseconds);
            Dispatcher.UIThread.MainLoop(turn.Token);
            Pump(window);
        }
        void Wait(Func<bool> ready)
        {
            var until = Environment.TickCount64 + 20_000;
            do Turn(20); while (!ready() && Environment.TickCount64 < until);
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

    private static T Required<T>(Control window, string name) where T : Control =>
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
