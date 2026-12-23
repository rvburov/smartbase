using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SmartBase.Controls.Components;
using SmartBase.Tests.ServiceGrids;
using SmartBase.Tests.UiCatalog;
using SmartBase.Utils;
using SmartBase.Views;
using SmartBase.Views.ConstructorDb;
using SmartBase.Views.ConstructorDb.DrawnGrid;
using Path = System.IO.Path;

namespace SmartBase.Tests.Sections;

/// <summary>
/// Полоса заголовка и поиск по данным в настоящем главном окне на собственной малой базе:
/// раскладка полосы для Windows и macOS, тема и масштаб с полосы, открытие поиска клавишей,
/// подсказки, разделы, пустой и ненайденный запрос, переход к записи, коллекции, свойству и
/// группе с подсветкой найденного, закрытие клавишей и щелчком мимо. Кадры — во временной
/// папке sb-titlebar (с --frames — все, без него — только при расхождении).
/// </summary>
internal static class TitleBarChecks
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
        settings.Set("startupModule", "calendar");
        settings.Set("autoUpdate", "False");
        settings.Set("notificationsEnabled", "False");
        AppTheme.Init();
        FontScale.Init();
        ConstructorSettings.Init();
        CalendarSettings.Init();
        TaskSettings.Init();
        ShortcutSettings.Init();
        Scaling.SetScale(1);

        var output = Path.Combine(Path.GetTempPath(), "sb-titlebar");
        Directory.CreateDirectory(output);
        var frames = Environment.GetCommandLineArgs().Contains("--frames");
        var checks = 0;
        var failures = 0;
        MainWindow? window = null;
        try
        {
            using var demo = new DemoWorkspace();
            var reference = demo.Repository.GetAllCollections().Single(c => c.Name == "Справочник материалов").Id!.Value;
            window = new MainWindow(demo.Workspace) { Width = 1500, Height = 900 };
            window.Show();
            Settle(window, 400);

            var bar      = Find<AppTitleBar>(window, "AppBar");
            var panel    = Find<DataSearchPanel>(window, "DataSearch");
            var trigger  = Find<Button>(bar, "SearchTrigger");
            var start    = Find<Control>(bar, "StartPart");
            var end      = Find<Control>(bar, "EndPart");
            var query    = Find<TextBox>(panel, "Query");
            var count    = Find<TextBlock>(panel, "Count");
            var scaleHost = Find<LayoutTransformControl>(window, "ScaleHost");

            // ── Полоса ──
            Check(Math.Abs(bar.Bounds.Height - 32) < 0.5, $"полоса высотой 32 (есть {bar.Bounds.Height})");
            Check(Math.Abs(scaleHost.Bounds.Top - 32) < 0.5, "рабочая область — под полосой");
            Check(!panel.IsVisible, "поиск при запуске закрыт");
            Check(bar.Chrome == TitleBarChrome.None && !start.IsVisible,
                  "без продленной клиентской области значок и название показывает система");
            Check(Math.Abs(Center(trigger, window) - window.Bounds.Width / 2) < 1, "поле поиска — по центру окна");
            Check(Math.Abs(trigger.Bounds.Width - 440) < 0.5, $"поле поиска шириной 440 (есть {trigger.Bounds.Width})");
            Check(Find<TextBlock>(bar, "SearchKeys").Text == "Ctrl+Shift+F", "у поля — клавиши поиска");
            Check(ToolTip.GetTip(trigger) as string == "Поиск по данным (Ctrl+Shift+F)", "подсказка поля поиска");

            window.ForcedTitleBarChrome = TitleBarChrome.Windows;
            Settle(window);
            Check(start.IsVisible && Find<Image>(bar, "AppIcon").Source is not null, "Windows: значок программы и название");
            Check(Math.Abs(end.Margin.Right - (8 + AppTitleBar.DefaultCaptionButtonsWidth)) < 0.5, "Windows: справа место под кнопки окна");
            Check(Math.Abs(Center(trigger, window) - window.Bounds.Width / 2) < 1, "Windows: поле поиска по центру окна");
            Save(window, "bar-windows-light", frames, output);

            window.ForcedTitleBarChrome = TitleBarChrome.Mac;
            Settle(window);
            Check(Math.Abs(start.Margin.Left - 80) < 0.5 && Math.Abs(end.Margin.Right - 8) < 0.5, "macOS: место под светофор слева");
            Save(window, "bar-mac-light", frames, output);
            window.ForcedTitleBarChrome = TitleBarChrome.Windows;
            Settle(window);

            // ── Тема ──
            var themeButton = Find<Button>(bar, "ThemeButton");
            Check(ToolTip.GetTip(themeButton) as string == "Включить темную тему", "подсказка кнопки темы в светлой теме");
            Click(themeButton);
            Settle(window, 250);
            Check(AppTheme.IsDark && settings.Get("theme") == "dark", "кнопка темы включает темную и сохраняет выбор");
            Check(ReferenceEquals(Find<Avalonia.Controls.Shapes.Path>(bar, "ThemeIcon").Data, Resource(window, "IconMoon")), "в темной теме на кнопке луна");
            Check(ToolTip.GetTip(themeButton) as string == "Включить светлую тему", "подсказка кнопки темы в темной теме");
            Save(window, "bar-windows-dark", frames, output);
            Click(themeButton);
            Settle(window, 250);
            Check(!AppTheme.IsDark && ReferenceEquals(Find<Avalonia.Controls.Shapes.Path>(bar, "ThemeIcon").Data, Resource(window, "IconSun")),
                  "повторное нажатие возвращает светлую и солнце");

            // ── Масштаб ──
            Click(Find<Button>(bar, "ZoomInButton"));
            Settle(window, 250);
            Check(Math.Abs(Scaling.Current - 1.1) < 0.001 && Find<TextBlock>(bar, "ZoomValue").Text == "110\u00a0%",
                  "«+» увеличивает масштаб, число показывает 110 %");
            Check(Math.Abs(bar.Bounds.Height - 32) < 0.5 && Math.Abs(trigger.Bounds.Width - 440) < 0.5, "полоса масштабу не подчиняется");
            Click(Find<Button>(bar, "ZoomValueButton"));
            Settle(window);
            Check(Math.Abs(Scaling.Current - 1) < 0.001, "щелчок по числу возвращает 100 %");
            Scaling.SetScale(AppSettings.ScaleMin);
            Settle(window);
            Check(!Find<Button>(bar, "ZoomOutButton").IsEnabled && Find<Button>(bar, "ZoomInButton").IsEnabled, "на 70 % «−» погашена");
            Scaling.SetScale(1);
            Settle(window, 250);

            // ── Поиск: открытие клавишей и пустой запрос ──
            window.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.Control | RawInputModifiers.Shift);
            Settle(window, 300);
            Check(panel.IsVisible && query.IsFocused, "Ctrl+Shift+F открывает поиск, фокус в поле");
            Check(trigger.Opacity == 0, "панель ложится на поле поиска");
            Check(Texts(panel).Contains("Поиск идет только по вашим данным") && Texts(panel).Contains("Как уточнить поиск"),
                  "пустой запрос: где ищет поиск и как уточнить");
            Check(count.Text == "Введите название или любое значение записи", "подвал пустого запроса");
            Save(window, "search-empty-light", frames, output);

            // ── Набор запроса и записи ──
            Type(window, query, "план");
            Wait(window, () => !Running(panel) && Equals(Field(panel, "_recordsFor"), "план"));
            Settle(window, 250);
            var found = Texts(panel);
            Check(found.Contains("План первого этапа"), "запись найдена по названию");
            Check(found.Contains("Записи"), "есть раздел «Записи»");
            Check(count.Text?.StartsWith("Найдено: ", StringComparison.Ordinal) == true, $"подвал говорит, сколько найдено ({count.Text})");
            Save(window, "search-results-light", frames, output);

            // Раздел «Записи»: только записи. Щелчок мышью, как это делает человек.
            Press(window, Chip(panel, "Записи"));
            Settle(window, 250);
            var results = Find<StackPanel>(panel, "Results");
            Check(!Texts(results).Contains("Коллекции") && Texts(results).Contains("План первого этапа"),
                  "раздел «Записи» показывает только записи");
            Check(query.IsFocused, "щелчок по разделу оставляет фокус в поле");
            Press(window, Chip(panel, "Все"));
            Settle(window, 200);

            // Подсказки.
            Type(window, query, "[Ст");
            Settle(window, 250);
            Check(Texts(panel).Contains("[Статус:"), "подсказка свойства «Статус»");
            Save(window, "search-suggest-light", frames, output);
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Settle(window, 250);
            Check(query.Text == "[Статус:" && query.IsFocused, $"Tab принимает подсказку ({query.Text})");
            Check(Texts(panel).Contains("[Статус:В работе]"), "после имени подсказаны значения свойства");

            // Ничего не найдено.
            Type(window, query, "несуществующее слово");
            Wait(window, () => !Running(panel) && Equals(Field(panel, "_recordsFor"), "несуществующее слово"));
            Settle(window, 200);
            Check(count.Text == "Ничего не найдено" && Texts(panel).Contains("Проверьте написание или уберите часть условий."),
                  "ненайденный запрос объясняет, что делать");
            Save(window, "search-nothing-light", frames, output);

            // ── Переход: запись и найденное свойство ──
            Type(window, query, "комплектность");
            Wait(window, () => !Running(panel) && Equals(Field(panel, "_recordsFor"), "комплектность"));
            Settle(window, 200);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            var record = Find<RecordPageView>(window, "RecordPanel");
            Wait(window, () => !panel.IsVisible && record.IsVisible && Field(record, "_vm") is { } shown
                               && Equals(Prop(shown, "RecordId"), demo.RecordId));
            Settle(window, 300);
            Check(!panel.IsVisible && trigger.Opacity == 1, "Enter открывает найденное и закрывает поиск");
            Check(record.IsVisible && Field(record, "_vm") is { } vm && Equals(Prop(vm, "RecordId"), demo.RecordId),
                  "открыта найденная запись");
            Check(Equals(Field(record, "_foundField"), demo.DescriptionFieldId), "подсвечено свойство, в котором совпало (описание)");
            Save(window, "reveal-record-light", frames, output);

            // ── Переход: коллекция ──
            OpenSearch(window);
            Type(window, query, "справочник");
            Wait(window, () => !Running(panel) && Equals(Field(panel, "_recordsFor"), "справочник"));
            Settle(window, 200);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Settle(window, 500);
            var sidebar = Find<SidebarTree>(window, "ConstructorSidebar");
            Check(Find<ConstructorControllerView>(window, "ConstructorModule").CurrentCollectionId == reference, "открыта найденная коллекция");
            Check(FoundRow(sidebar) == "Справочник материалов", "строка коллекции подсвечена в дереве");
            Save(window, "reveal-collection-light", frames, output);

            // ── Переход: свойство ──
            OpenSearch(window);
            Type(window, query, "количество");
            Wait(window, () => !Running(panel) && Equals(Field(panel, "_recordsFor"), "количество"));
            Settle(window, 200);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Wait(window, () => Equals(Field(Find<GridPanel>(window, "RecordsGrid"), "_foundColumn"), demo.CountFieldId.ToString()));
            Check(Find<ConstructorControllerView>(window, "ConstructorModule").CurrentCollectionId == demo.CollectionId,
                  "открыта коллекция найденного свойства");
            Save(window, "reveal-property-light", frames, output);

            // ── Переход: группа ──
            OpenSearch(window);
            Type(window, query, "рабочий проект");
            Wait(window, () => !Running(panel) && Equals(Field(panel, "_recordsFor"), "рабочий проект"));
            Settle(window, 200);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Settle(window, 300);
            Check(FoundRow(sidebar) == "Рабочий проект", "строка группы подсвечена в дереве");

            // ── Закрытие ──
            OpenSearch(window);
            Check(query.Text == "рабочий проект" && query.SelectionStart == 0 && query.SelectionEnd == query.Text.Length,
                  "повторное открытие: прежний запрос выделен");
            Check(Texts(panel).Contains("Недавние запросы") == false, "у непустого запроса недавних нет");
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Settle(window);
            Check(!panel.IsVisible, "Escape закрывает поиск");
            OpenSearch(window);
            Type(window, query, "");
            Settle(window, 200);
            Check(Texts(panel).Contains("Недавние запросы") && Texts(panel).Contains("комплектность"), "недавние запросы запомнены");
            window.MouseDown(new Point(200, 500), MouseButton.Left);
            window.MouseUp(new Point(200, 500), MouseButton.Left);
            Settle(window);
            Check(!panel.IsVisible, "щелчок мимо панели закрывает поиск");

            // ── Темная тема панели ──
            AppTheme.Set(true);
            Settle(window, 250);
            OpenSearch(window);
            Type(window, query, "план");
            Wait(window, () => !Running(panel) && Equals(Field(panel, "_recordsFor"), "план"));
            Settle(window, 250);
            Save(window, "search-results-dark", frames, output);
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            AppTheme.Set(false);
            Settle(window);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"ПРОВАЛ: полоса заголовка: {error}");
            return 1;
        }
        finally
        {
            window?.Close();
            Dispatcher.UIThread.RunJobs();
        }
        Console.WriteLine($"Полоса заголовка и поиск по данным: проверок {checks}, расхождений {failures}. Кадры: {output}");
        return failures == 0 ? 0 : 1;

        void Check(bool condition, string message)
        {
            checks++;
            if (!condition) failures++;
            Console.WriteLine((condition ? "  OK: " : "  ПРОВАЛ: ") + message);
        }
    }

    private static double Center(Control control, Visual root) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, 0), root)!.Value.X;

    private static bool Running(DataSearchPanel panel) => (bool)Field(panel, "_recordsRunning")!;

    private static void OpenSearch(MainWindow window)
    {
        window.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.Control | RawInputModifiers.Shift);
        Settle(window, 300);
    }

    private static void Type(Window window, TextBox box, string text)
    {
        box.Text = "";
        box.Focus();
        if (text.Length > 0) window.KeyTextInput(text);
        Settle(window, 150);
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Press(Window window, Control control)
    {
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
    }

    private static Button Chip(DataSearchPanel panel, string title) =>
        Find<WrapPanel>(panel, "Scopes").Children.OfType<Button>()
            .First(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == title));

    // Все надписи панели (вместе с отрезками подсвеченного текста) одной строкой.
    private static string Texts(Control root) => string.Join("\n", root.GetVisualDescendants().OfType<TextBlock>()
        .Where(t => t.IsEffectivelyVisible)
        .Select(t => t.Inlines is { Count: > 0 } inlines ? string.Concat(inlines.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text)) : t.Text));

    private static string? FoundRow(SidebarTree tree) =>
        Field(tree, "_rows") is System.Collections.IEnumerable rows
            ? rows.Cast<object>().Where(r => (bool)Prop(r, "Found")!).Select(r => Prop(r, "Name") as string).FirstOrDefault()
            : null;

    private static object? Resource(Window window, string key) => window.TryFindResource(key, out var value) ? value : null;

    private static void Save(Window window, string name, bool save, string output)
    {
        // Фокус не снимается: следующие шаги стенда продолжают набор в поле поиска.
        if (!save) return;
        Settle(window, 150);
        using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Кадр не снят.");
        frame.Save(Path.Combine(output, name + ".png"));
    }

    private static void Wait(Window window, Func<bool> ready)
    {
        var limit = DateTime.UtcNow.AddSeconds(15);
        while (!ready())
        {
            if (DateTime.UtcNow > limit) throw new TimeoutException("Поиск или переход не закончился.");
            Settle(window, 50);
        }
    }

    // Пауза поиска записей и снятие подсветки идут по таймерам, а таймеры работают только в
    // цикле сообщений: его и крутим короткими отрезками.
    private static void Settle(Window window, int milliseconds = 120)
    {
        var limit = DateTime.UtcNow.AddMilliseconds(milliseconds);
        do
        {
            using (var turn = new CancellationTokenSource(10)) Dispatcher.UIThread.MainLoop(turn.Token);
            Dispatcher.UIThread.RunJobs();
            if (window.IsVisible) window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        } while (DateTime.UtcNow < limit);
    }

    private static T Find<T>(Control root, string name) where T : Control => root.FindControl<T>(name)
        ?? root.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name)
        ?? throw new InvalidOperationException($"Не найден контрол {name}.");

    private static object? Field(object owner, string name)
    {
        for (var type = owner.GetType(); type is not null; type = type.BaseType)
            if (type.GetField(name, Private) is { } field) return field.GetValue(owner);
        throw new MissingFieldException(owner.GetType().Name, name);
    }

    private static object? Prop(object owner, string name) =>
        (owner.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
         ?? throw new MissingMemberException(owner.GetType().Name, name)).GetValue(owner);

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
