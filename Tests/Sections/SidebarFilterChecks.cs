using SmartBase.Views.ConstructorDb;
using SmartBase.Controls.Dialogs;
using System.Collections;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Microsoft.EntityFrameworkCore;
using SmartBase.Controls.Components;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Utils;

namespace SmartBase.Tests.Sections;

/// <summary>Самостоятельная проверка корней баз при отборе коллекций календаря и задач.</summary>
internal static class SidebarFilterChecks
{
    public static int Run()
    {
        AppBuilder.Configure<SmartBase.App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();
        SQLitePCL.Batteries_V2.Init();
        var settings = new MemorySettings();
        AppSettings.AttachStore(settings);
        CurrentUser.AttachStore(settings);
        AppTheme.Init();
        FontScale.Init();
        ConstructorSettings.Init();
        CalendarSettings.Init();
        TaskSettings.Init();

        var directory = Path.Combine(Path.GetTempPath(), "sb-sidebar-filter-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var databases = new List<DatabaseManager>();
        Window? window = null;
        var checks = 0;
        var failures = 0;
        try
        {
            var eligible = Open(7101, "Подключенная");
            var plain = Open(7102, "Без подходящих полей");
            var empty = Open(7103, "Только пустые группы");
            var locked = Open(7104, "Без допуска");
            var busy = Open(7105, "Временно не читается", shared: true);
            var outer = eligible.Constructor.AddGroup(new DbGroup { Name = "Группа" }).Id!.Value;
            var inner = eligible.Constructor.AddGroup(new DbGroup { Name = "Вложенная", ParentId = outer }).Id!.Value;
            var collection = eligible.Constructor.AddCollection(new DbCollection { Name = "Без записей", GroupId = inner }).Id!.Value;
            var date = eligible.Constructor.AddField(new DbField
            {
                CollectionId = collection, Name = "Дата", FieldType = "date", IsCalStart = true,
            }).Id!.Value;
            var executor = eligible.Constructor.AddField(new DbField
            {
                CollectionId = collection, Name = "Исполнитель", FieldType = "user",
            }).Id!.Value;
            eligible.Constructor.SetUserFieldTaskExec(executor, true);
            plain.Constructor.AddCollection(new DbCollection { Name = "Обычная коллекция" });
            empty.Constructor.AddGroup(new DbGroup { Name = "Пустая группа" });
            var user = locked.Context.DbUsers.Single(u => u.UserKey == CurrentUser.Key);
            user.IsAdmin = false;
            user.IsApproved = false;
            locked.Context.SaveChanges();
            locked.Permissions.Reload();
            busy.Context.Database.SetCommandTimeout(1);
            var pending = new[]
            {
                new PendingDb(7106, "Подключается", "В очереди", false),
                new PendingDb(7107, "Нет связи", "Недоступна", true, isPostgres: true),
            };

            var sidebar = new SidebarTree();
            window = new Window { Width = 340, Height = 650, Content = sidebar };
            window.Show();
            Pump();
            foreach (var mode in new[] { SidebarMode.Calendar, SidebarMode.Tasks })
            {
                Console.WriteLine($"Режим {mode}:");
                SetFilter(mode, false);
                sidebar.InitializeWorkspace(databases, mode, pending);
                WaitForTree();
                Expect(HasRoots(7101, 7102, 7103, 7104, 7105, 7106, 7107), "выключенный фильтр показывает все базы");
                var changes = 0;
                EventHandler<Dictionary<int, HashSet<int>>> changed = (_, _) => changes++;
                sidebar.ActiveIdsChanged += changed;
                SetFilter(mode, true);
                Pump();
                WaitForTree();
                Expect(changes == 1, "изменение настройки само перестраивает открытую панель и сообщает набор");
                sidebar.ActiveIdsChanged -= changed;
                Expect(HasRoots(7101, 7104, 7106, 7107), "пустые и неподходящие базы скрыты, служебные корни остались");
                Expect(Walk(Roots()).Any(n => n.DbId == eligible.DbId && n.Id == collection && !n.IsGroup && !n.IsDatabase),
                    "подходящая коллекция без записей во вложенной группе видна");
                Expect(Roots().Single(n => n.DbId == locked.DbId).IsLocked, "запертая база доступна для запроса допуска");
                Expect(Roots().Count(n => n.IsPending) == 2 && Roots().Any(n => n.IsPending && n.Failed),
                    "подключаемая и недоступная базы сохраняют статусы");

                var uncheckedIds = (HashSet<(int Db, int Id)>)Get(sidebar, "_uncheckedIds");
                uncheckedIds.Add((eligible.DbId, collection));
                sidebar.Refresh();
                WaitForTree();
                Expect(Roots().Any(n => n.DbId == eligible.DbId), "снятая галочка коллекции не прячет ее базу");
                Expect(sidebar.GetActiveIds()[eligible.DbId].Count == 0, "снятая галочка по-прежнему исключает коллекцию из раздела");
                uncheckedIds.Remove((eligible.DbId, collection));
                sidebar.Refresh();

                Roots().Single(n => n.DbId == eligible.DbId).IsExpanded = false;
                SetRole(mode, false);
                sidebar.Refresh();
                WaitForTree();
                Expect(!Roots().Any(n => n.DbId == eligible.DbId), "выключение последней роли скрывает корень базы");
                SetRole(mode, true);
                sidebar.Refresh();
                WaitForTree();
                Expect(Roots().Any(n => n.DbId == eligible.DbId), "включение роли возвращает базу");
                Expect(!Roots().Single(n => n.DbId == eligible.DbId).IsExpanded, "возвращенная база помнит свернутое состояние");

                var menu = new ContextMenu();
                menu.Items.Add(new MenuItem { Header = "Проверка закрепления" });
                Call(sidebar, "PinWhileMenuOpen", menu, (eligible.DbId, collection));
                menu.Open(sidebar);
                Pump();
                SetRole(mode, false);
                sidebar.Refresh();
                WaitForTree();
                Expect(Roots().Any(n => n.DbId == eligible.DbId), "открытое меню удерживает последнюю коллекцию вместе с базой");
                menu.Close();
                Pump();
                Expect(!Roots().Any(n => n.DbId == eligible.DbId), "закрытие меню снимает закрепление и скрывает пустую базу");
                SetRole(mode, true);
                sidebar.Refresh();

                WaitForTree();
                using (var writer = SqliteGate.NewConnection($"Data Source={busy.Path};Pooling=False;Default Timeout=1"))
                {
                    writer.Open();
                    using var command = writer.CreateCommand();
                    command.CommandText = "BEGIN EXCLUSIVE";
                    command.ExecuteNonQuery();
                    try
                    {
                        var elapsed = System.Diagnostics.Stopwatch.StartNew();
                        sidebar.Refresh();
                        Pump();
                        Expect(elapsed.Elapsed < TimeSpan.FromSeconds(2), "блокировка общего файла не задерживает панель");
                        WaitForTree();
                        Expect(Roots().Any(n => n.DbId == busy.DbId), "ошибка чтения не принимается за отсутствие подходящих коллекций");
                    }
                    finally
                    {
                        command.CommandText = "ROLLBACK";
                        command.ExecuteNonQuery();
                    }
                }
                sidebar.Refresh();
                WaitForTree();
                Expect(!Roots().Any(n => n.DbId == busy.DbId), "после успешного чтения фильтр снова скрывает неподходящую базу");
                SetFilter(mode, false);
                WaitForTree();
                Expect(HasRoots(7101, 7102, 7103, 7104, 7105, 7106, 7107), "выключение настройки возвращает все базы");
            }

            CalendarSettings.SetSidebarOnlyInSection(true);
            TaskSettings.SetSidebarOnlyInSection(true);
            sidebar.InitializeWorkspace(databases, SidebarMode.Constructor, pending);
            Expect(HasRoots(7101, 7102, 7103, 7104, 7105, 7106, 7107), "настройки календаря и задач не меняют конструктор");
            WaitForTree();
            var oldList = plain.Constructor.GetAllCollections();
            var added = plain.Constructor.AddCollection(new DbCollection { Name = "Изменение вне очереди" }).Id;
            int CountPlain() => Roots().Single(n => n.DbId == plain.DbId).Children.Count;
            sidebar.InitializeWorkspace(databases, SidebarMode.Constructor, pending, mountsOnly: true);
            Expect(CountPlain() == oldList.Count, "при подключении соседей дерево не перечитывает уже загруженную базу");
            sidebar.Refresh();
            WaitForTree();
            Expect(CountPlain() == oldList.Count + 1 && added.HasValue, "обычное обновление по-прежнему читает новую структуру");

            WaitForTree();
            using (var writer = SqliteGate.NewConnection($"Data Source={plain.Path};Pooling=False;Default Timeout=1"))
            {
                writer.Open();
                using var cmd = writer.CreateCommand();
                cmd.CommandText = "BEGIN EXCLUSIVE";
                cmd.ExecuteNonQuery();
                try
                {
                    var elapsed = System.Diagnostics.Stopwatch.StartNew();
                    sidebar.Refresh();
                    Pump();
                    Expect(elapsed.Elapsed < TimeSpan.FromSeconds(2) && CountPlain() == oldList.Count + 1,
                        "эксклюзивная блокировка локального файла не задерживает дерево и сохраняет прошлый снимок");
                }
                finally { cmd.CommandText = "ROLLBACK"; cmd.ExecuteNonQuery(); }
                WaitForTree();
            }
            var list = new ConstructorListView();
            window.Content = list;
            Pump();
            var listId = busy.Constructor.AddCollection(new DbCollection { Name = "Длинный список" }).Id!.Value;
            var ids = busy.Constructor.AddEmptyRecords(listId, 2000);
            var scroll = list.FindControl<ScrollViewer>("ListScroll")!;
            // Строки списка — элементы с номером записи в Tag; созданы и видны только строки экрана.
            // Shown — строки с прочитанной записью (не «Загрузка…» и не «Новая запись»).
            var panel = list.FindControl<Panel>("RecordsPanel")!;
            int Shown() => panel.Children.Count(c => c.IsVisible && c.Tag is int);
            bool Wait(Func<bool> ready)
            {
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                while (!ready() && elapsed.Elapsed < TimeSpan.FromSeconds(15)) { Pump(); Thread.Sleep(10); }
                Pump();
                return ready();
            }
            list.Load(busy.Constructor, listId);
            Expect(Wait(() => scroll.Extent.Height >= 2000 * AppSettings.ConstructorListRowHeightDefault && Shown() is > 0 and < 200 && panel.Children.Count < 200),
                "список из 2000 записей создает элементы только для окна");
            scroll.ScrollToEnd();
            Expect(Wait(() => panel.Children.Any(row => row.IsVisible && row.Tag is int last && last == ids[^1])),
                "переход к концу списка показывает последнюю запись");
            list.Load(busy.Constructor, listId);
            list.Clear();
            Pump();
            Expect(panel.Children.Count(c => c.IsVisible && c.Tag is int) == 0, "отложенный ответ не восстанавливает закрытый список");

            var moved = busy.Path + ".away";
            File.Move(busy.Path, moved);
            list.Load(busy.Constructor, listId);
            Wait(() => Field(list, "_retry") is not null);
            // Пока база не отвечает, на местах записей стоит «Загрузка…», а не пустой экран.
            Expect(Shown() == 0 && list.Probe is { Loading: > 0, Blank: 0 } && Field(list, "_retry") is not null,
                "отказ первого чтения списка назначает повтор, на экране «Загрузка…»");
            File.Move(moved, busy.Path);
            // Повтор идет по таймеру окна, а таймеры работают только в цикле сообщений.
            for (var turns = 0; turns < 400 && Shown() == 0; turns++)
            {
                using var turn = new CancellationTokenSource(20);
                Dispatcher.UIThread.MainLoop(turn.Token);
            }
            Expect(Shown() > 0, "список сам показывает записи после короткого отказа");

            // Окно расположения запускает чтение под блокировкой. До снятия блокировки
            // можно сменить базу. Поздний ответ не должен сменить выбор или вернуть старый список.
            var options = new[] { new DbOption(busy.DbId, "Сеть", busy.Constructor),
                                  new DbOption(eligible.DbId, "Локальная", eligible.Constructor) };
            using (var writer = SqliteGate.NewConnection($"Data Source={busy.Path};Pooling=False;Default Timeout=1"))
            {
                writer.Open();
                using var command = writer.CreateCommand();
                command.CommandText = "BEGIN EXCLUSIVE";
                command.ExecuteNonQuery();
                CreateItemDialog? create = null;
                try
                {
                    var elapsed = System.Diagnostics.Stopwatch.StartNew();
                    create = new CreateItemDialog(options, busy.DbId);
                    create.Show(window);
                    Pump();
                    var confirm = create.FindControl<Button>("ConfirmBtn")!;
                    var groups = create.FindControl<ComboBox>("LocationCombo")!;
                    Expect(elapsed.Elapsed < TimeSpan.FromSeconds(2) && !confirm.IsEnabled,
                        "окно создания не ждет заблокированную базу и не выбирает корень при ошибке");
                    create.FindControl<ComboBox>("DbCombo")!.SelectedIndex = 1;
                    Expect(Wait(() => groups.Items.Count == 3 && confirm.IsEnabled),
                        "можно выбрать доступную базу, пока другая заблокирована");
                    groups.SelectedIndex = 2;
                    var location = new LocationDialog(options, busy.DbId, null);
                    location.Show(window);
                    Pump();
                    location.Close();
                }
                finally
                {
                    command.CommandText = "ROLLBACK";
                    command.ExecuteNonQuery();
                }
                var drained = busy.Constructor.StructureReadAsync(r => r.GetAllGroups());
                Expect(Wait(() => drained.IsCompletedSuccessfully) &&
                    create.FindControl<ComboBox>("LocationCombo")!.SelectedIndex == 2,
                    "ответ прежней базы не меняет выбранную группу");
                create.Close();
            }
            foreach (var chooser in new Window[] { new GroupDialog(options, eligible.DbId),
                         new CollectionDialog(options, eligible.DbId), new LocationDialog(options, eligible.DbId, inner) })
            {
                chooser.Show(window);
                var groupPicker = chooser.FindControl<ComboBox>("LocationCombo")!;
                Expect(Wait(() => chooser.FindControl<Button>("ConfirmBtn")!.IsEnabled &&
                       groupPicker.Items.Count == 3 && groupPicker.SelectedIndex == (chooser is LocationDialog ? 2 : 0)),
                       $"окно {chooser.Title} показывает нужную группу после фонового чтения");
                chooser.Close();
            }

            var editor = PropertyEditorDialog.PrepareAsync(busy.Constructor, listId, null);
            Expect(Wait(() => editor.IsCompleted) && editor.GetAwaiter().GetResult() is not null,
                "настройки свойства сетевой базы загружаются на своем подключении");
            if (editor.IsCompletedSuccessfully && editor.Result is { } dialog)
            {
                dialog.Show(window);
                Pump();
                dialog.FindControl<TextBox>("NameBox")!.Text = "Проверка сетевой записи";
                using var writer = SqliteGate.NewConnection($"Data Source={busy.Path};Pooling=False;Default Timeout=1");
                writer.Open();
                using var cmd = writer.CreateCommand();
                cmd.CommandText = "BEGIN EXCLUSIVE";
                cmd.ExecuteNonQuery();
                try
                {
                    var elapsed = System.Diagnostics.Stopwatch.StartNew();
                    Call(dialog, "TrySave");
                    var tick = false;
                    Dispatcher.UIThread.Post(() => tick = true);
                    Pump();
                    Expect(tick && elapsed.Elapsed < TimeSpan.FromSeconds(2) && dialog.IsVisible &&
                           !dialog.FindControl<Button>("SaveBtn")!.IsEnabled,
                        "сохранение свойства не держит диспетчер и не допускает повторный запуск");
                    Call(dialog, "TrySave");
                }
                finally { cmd.CommandText = "ROLLBACK"; cmd.ExecuteNonQuery(); }
                Expect(Wait(() => !dialog.IsVisible) && busy.Constructor.GetFields(listId)
                    .Count(f => f.Name == "Проверка сетевой записи") == 1,
                    "после снятия блокировки записано ровно одно свойство");
                if (dialog.IsVisible) dialog.Close();
            }

            // Одинаковый числовой id в двух базах не должен смешивать их наборы колонок.
            var table = new TableView();
            window.Content = table;
            table.Load(busy.Constructor, listId);
            Pump();
            using (var writer = SqliteGate.NewConnection($"Data Source={busy.Path};Pooling=False;Default Timeout=1"))
            {
                writer.Open();
                using var cmd = writer.CreateCommand();
                cmd.CommandText = "BEGIN EXCLUSIVE";
                cmd.ExecuteNonQuery();
                Task<bool> pendingRead;
                try
                {
                    var elapsed = System.Diagnostics.Stopwatch.StartNew();
                    pendingRead = table.ReloadWrittenColumnsAsync(busy.Constructor, listId);
                    table.Load(eligible.Constructor, collection);
                    Pump();
                    Expect(!pendingRead.IsCompleted && elapsed.Elapsed < TimeSpan.FromSeconds(2),
                        "ожидание заголовков сетевой коллекции не блокирует открытие другой базы");
                }
                finally { cmd.CommandText = "ROLLBACK"; cmd.ExecuteNonQuery(); }
                Expect(Wait(() => pendingRead.IsCompleted) && !pendingRead.GetAwaiter().GetResult()
                    && table.MovableColumnsInOrder().Any(c => c.Name == "Дата"),
                    "запоздалые заголовки не затерли столбцы другой базы");
                table.Clear();
            }

            // Одну запись открываем как событие, задачу и страницу конструктора.
            var repo = eligible.Constructor;
            var ev = repo.AddCalendarRecord(new CalendarRecord
            {
                CollectionId = collection, Title = "План", Description = "Проверить",
                StartDt = DateTime.Today.AddHours(9), EndDt = DateTime.Today.AddHours(10),
            });
            var task = repo.GetTaskRecordsByIds(collection, [ev.Id!.Value]).Single();
            var me = eligible.Context.DbUsers.Single(u => u.UserKey == CurrentUser.Key);
            eligible.Permissions.SetMask(me.Id, collection, (int)(PermAction.All & ~PermAction.EditRecord));
            me.IsAdmin = false;
            eligible.Context.SaveChanges();
            eligible.Permissions.Reload();
            var choices = new[] { (eligible.DbId, eligible.Name, repo) };
            var calendarDialog = new RecordDialog(choices, eligible.DbId, editRecord: ev);
            var taskDialog = new TaskDialog(choices, eligible.DbId, editTask: task);
            foreach (var card in new Window[] { calendarDialog, taskDialog })
            {
                card.Show();
                Pump();
                Expect(card.FindControl<TextBox>("TitleBox")!.IsReadOnly &&
                       card.FindControl<TextBox>("DescBox")!.IsReadOnly &&
                       !card.FindControl<Button>("SaveBtn")!.IsEnabled &&
                       card.FindControl<Button>("DeleteBtn")!.IsEnabled,
                    $"{card.GetType().Name} закрывает правку и сохраняет отдельное право удаления");
            }
            var page = new RecordPageView();
            window.Content = page;
            Pump();
            page.Show(repo, ev.Id.Value, collection);
            Expect(page.FindControl<NavbarPage>("HeaderBar")!.FindControl<TextBox>("TitleBox")!.IsReadOnly &&
                   page.FindControl<TextBox>("MarkdownEditor")!.IsReadOnly,
                "название и описание той же записи в конструкторе доступны только для чтения");
            me.IsAdmin = true;
            eligible.Context.SaveChanges();
            eligible.Permissions.Reload();
            Pump();
            Expect(!calendarDialog.FindControl<TextBox>("DescBox")!.IsReadOnly &&
                   !taskDialog.FindControl<TextBox>("DescBox")!.IsReadOnly,
                "возврат права открывает правку в обоих окнах");
            eligible.Permissions.SetMask(me.Id, collection, (int)(PermAction.All & ~PermAction.CreateRecord));
            me.IsAdmin = false;
            eligible.Context.SaveChanges();
            eligible.Permissions.Reload();
            Pump();
            Expect(calendarDialog.FindControl<Button>("SaveBtn")!.IsEnabled &&
                   taskDialog.FindControl<Button>("SaveBtn")!.IsEnabled,
                "запрет создания не мешает сохранить существующую запись");
            var drafts = new Window[] { new RecordDialog(choices, eligible.DbId), new TaskDialog(choices, eligible.DbId) };
            foreach (var card in drafts)
            {
                card.Show();
                Pump();
                Expect(!card.FindControl<Button>("SaveBtn")!.IsEnabled &&
                       card.FindControl<ComboBox>("CollectionCombo")!.SelectedIndex < 0,
                    $"{card.GetType().Name} не предлагает запрещенную цель для новой записи");
            }
            me.IsAdmin = true;
            eligible.Context.SaveChanges();
            eligible.Permissions.Reload();
            Pump();
            foreach (var card in drafts)
            {
                Expect(card.FindControl<ComboBox>("CollectionCombo")!.SelectedIndex == 0 &&
                       card.FindControl<Button>("SaveBtn")!.IsEnabled,
                    $"{card.GetType().Name} возвращает доступную цель без повторного открытия");
                card.FindControl<TextBox>("TitleBox")!.Text = "Черновик";
            }
            eligible.Permissions.SetMask(me.Id, collection, (int)(PermAction.All & ~PermAction.ViewCollection));
            me.IsAdmin = false;
            eligible.Context.SaveChanges();
            eligible.Permissions.Reload();
            Pump();
            Expect(!calendarDialog.IsVisible && !taskDialog.IsVisible, "отзыв просмотра закрывает оба окна");
            foreach (var card in drafts)
            {
                Expect(card.FindControl<ComboBox>("CollectionCombo")!.Items.Count == 0 &&
                       !card.FindControl<Button>("SaveBtn")!.IsEnabled &&
                       card.FindControl<TextBox>("TitleBox")!.Text == "Черновик",
                    $"{card.GetType().Name} удаляет закрытую цель и сохраняет введенный текст");
                card.Close();
            }
            page.Clear();
            sidebar = new SidebarTree();
            window.Content = sidebar;
            Pump();
            foreach (var mode in new[] { SidebarMode.Calendar, SidebarMode.Tasks })
            {
                SetFilter(mode, false);
                sidebar.InitializeWorkspace([eligible], mode, []);
                WaitForTree();
                Expect(!sidebar.GetActiveIds().Values.Any(ids => ids.Contains(collection)),
                    $"{mode} не запрашивает закрытую коллекцию даже без фильтра");
            }

            List<SidebarNode> Roots() => ((IEnumerable)Get(sidebar, "_roots")).Cast<SidebarNode>().ToList();
            void WaitForTree()
            {
                var wait = System.Diagnostics.Stopwatch.StartNew();
                while (((IEnumerable)Get(sidebar, "_dbs")).Cast<object>()
                       .Any(d => (bool)d.GetType().GetProperty("Reading")!.GetValue(d)!))
                {
                    // Занятый чужой записью файл SQLite ждет 15 с и только потом сообщает об ошибке.
                    if (wait.Elapsed > TimeSpan.FromSeconds(40)) throw new TimeoutException("Чтение структуры базы");
                    Thread.Sleep(10);
                    Pump();
                }
            }
            bool HasRoots(params int[] ids) => Roots().Select(n => n.DbId).Order().SequenceEqual(ids.Order());
            void SetRole(SidebarMode mode, bool on)
            {
                if (mode == SidebarMode.Calendar) eligible.Constructor.SetDateFieldVisible(date, on);
                else if (mode == SidebarMode.Tasks) eligible.Constructor.SetUserFieldTaskExec(executor, on);
            }
        }
        catch (Exception error)
        {
            Expect(false, $"непредвиденная ошибка стенда: {error}");
        }
        finally
        {
            if (window is not null) { window.Content = null; window.Close(); }
            foreach (var db in databases) db.Dispose();
            try { Directory.Delete(directory, recursive: true); }
            catch (IOException) { /* Занятые временные файлы останутся в папке стенда. */ }
            catch (UnauthorizedAccessException) { /* Временная папка не влияет на исход проверки. */ }
        }
        Console.WriteLine($"Боковая панель: проверок {checks}, расхождений {failures}.");
        return failures == 0 ? 0 : 1;

        DatabaseManager Open(int id, string name, bool shared = false)
        {
            var path = Path.Combine(directory, id + ".db");
            if (shared) NetworkPath.ForceNetwork(path);
            var db = DatabaseManager.Open(id, name, path);
            databases.Add(db);
            return db;
        }
        void Expect(bool condition, string text)
        {
            checks++;
            if (!condition) failures++;
            Console.WriteLine($"  {(condition ? "OK" : "РАСХОЖДЕНИЕ")}: {text}");
        }
    }

    private static IEnumerable<SidebarNode> Walk(IEnumerable<SidebarNode> nodes) =>
        nodes.SelectMany(n => new[] { n }.Concat(Walk(n.Children)));
    private static object Get(object target, string name) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;
    private static void Call(object target, string name, params object[] args) =>
        target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
    private static object? Field(object target, string name) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);
    private static void Pump() => Dispatcher.UIThread.RunJobs();
    private static void SetFilter(SidebarMode mode, bool on)
    {
        if (mode == SidebarMode.Calendar) CalendarSettings.SetSidebarOnlyInSection(on);
        else if (mode == SidebarMode.Tasks) TaskSettings.SetSidebarOnlyInSection(on);
    }

    private sealed class MemorySettings : ISettingsDatabase
    {
        private readonly Dictionary<string, string> _values = [];
        public bool Has(string key) => _values.ContainsKey(key);
        public string? Get(string key) => _values.GetValueOrDefault(key);
        public void Set(string key, string value) => _values[key] = value;
        public void Remove(string key) => _values.Remove(key);
        public IReadOnlyList<string> KeysWithPrefix(string prefix) =>
            _values.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
    }
}
