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
using SmartBase.Controls.Dialogs;
using SmartBase.Tests.ServiceGrids;
using SmartBase.Tests.UiCatalog;
using SmartBase.Utils;
using SmartBase.Views;
using SmartBase.Views.ConstructorDb;
using SmartBase.Views.ConstructorDb.Calendar;
using SmartBase.Views.ConstructorDb.DrawnGrid;
using Path = System.IO.Path;

namespace SmartBase.Tests.Sections;

/// <summary>
/// Полоса заголовка и поиск по данным в настоящем главном окне на собственной малой базе:
/// раскладка полосы 40 для Windows и macOS (поле поиска, кнопки 30, черты), тема и масштаб с
/// полосы, панели вплотную под полосой, открытие поиска клавишей и затемнение окна вместе с полосой
/// и местом кнопок окна (ярким остается только поле поиска, кнопки окна — над затемнением и
/// нажимаются первым щелчком), подсказки, разделы, пустой запрос (плитки «Где искать» с числами,
/// недавние запросы и «Очистить»), ненайденный запрос, значки разделов у записи, переход к записи в календаре, задачах и
/// конструкторе, к коллекции, свойству и группе с выделением найденного, закрытие клавишей и
/// щелчком по затемнению, место коллекции между широкими сайдбаром и страницей записи; полоса
/// заголовка остальных окон (WindowChrome): вид как у главного в обеих темах, место содержимого,
/// масштаб; ореол вокруг окон поверх главного и окна из окна (WindowHalo). Кадры — во временной папке sb-titlebar (с --frames — все, без него — только при
/// расхождении).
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
            var query    = Find<TextBox>(bar, "SearchBox");
            var keys     = Find<TextBlock>(bar, "SearchKeys");
            var start    = Find<Control>(bar, "StartPart");
            var end      = Find<Control>(bar, "EndPart");
            var count    = Find<TextBlock>(panel, "Count");
            var scaleHost = Find<LayoutTransformControl>(window, "ScaleHost");
            var scrim    = Find<Border>(window, "SearchScrim");
            var rule     = Find<Border>(bar, "CaptionRule");

            // ── Полоса ──
            Check(Math.Abs(bar.Bounds.Height - 40) < 0.5, $"полоса высотой 40 (есть {bar.Bounds.Height})");
            Check(Math.Abs(scaleHost.Bounds.Top - 40) < 0.5, "рабочая область — под полосой");
            var panes = window.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("pane") && b.IsEffectivelyVisible).ToList();
            Check(panes.Count >= 2 && panes.All(pane => Math.Abs(pane.TranslatePoint(default, window)!.Value.Y - 40) < 0.5
                                                       && Math.Abs(window.Bounds.Height - pane.TranslatePoint(new Point(0, pane.Bounds.Height), window)!.Value.Y - 6) < 0.5),
                  $"панели начинаются сразу под полосой, снизу зазор 6 ({string.Join(", ", panes.Select(pane => pane.TranslatePoint(default, window)!.Value.Y))})");
            Check(!panel.IsVisible && !scrim.IsVisible && !bar.Dimmed, "поиск при запуске закрыт, затемнения нет");
            Check(bar.Chrome == TitleBarChrome.None && !start.IsVisible,
                  "без продленной клиентской области значок и название показывает система");
            Check(Math.Abs(Center(query, window) - window.Bounds.Width / 2) < 1, "поле поиска — по центру окна");
            Check(Math.Abs(query.Bounds.Width - 440) < 0.5 && Math.Abs(query.Bounds.Height - 30) < 0.5,
                  $"поле поиска 440 × 30 (есть {query.Bounds.Width} × {query.Bounds.Height})");
            Check(query.Watermark == "Поиск по данным" && string.IsNullOrEmpty(query.Text), "в закрытом поле подпись «Поиск по данным»");
            Check(keys.Text == "Ctrl+Shift+F" && keys.IsVisible, "у поля — клавиши поиска");
            var themeButton = Find<Button>(bar, "ThemeButton");
            Check(Math.Abs(themeButton.Bounds.Width - 30) < 0.5 && Math.Abs(themeButton.Bounds.Height - 30) < 0.5,
                  $"кнопки полосы 30 × 30 (есть {themeButton.Bounds.Width} × {themeButton.Bounds.Height})");
            Check(!rule.IsVisible, "черты перед кнопками окна нет, пока их нет");

            window.ForcedTitleBarChrome = TitleBarChrome.Windows;
            Settle(window);
            Check(start.IsVisible && Find<Image>(bar, "AppIcon").Source is not null, "Windows: значок программы и название");
            Check(Math.Abs(end.Margin.Right - (8 + AppTitleBar.DefaultCaptionButtonsWidth)) < 0.5, "Windows: справа место под кнопки окна");
            Check(Math.Abs(Center(query, window) - window.Bounds.Width / 2) < 1, "Windows: поле поиска по центру окна");
            Check(rule.IsVisible && Math.Abs(rule.Bounds.Height - 18) < 0.5, "Windows: черта после «+» перед кнопками окна");
            Save(window, "bar-windows-light", frames, output);

            window.ForcedTitleBarChrome = TitleBarChrome.Mac;
            Settle(window);
            Check(Math.Abs(start.Margin.Left - 80) < 0.5 && Math.Abs(end.Margin.Right - 8) < 0.5, "macOS: место под светофор слева");
            Check(!rule.IsVisible, "macOS: черты после «+» нет");
            Save(window, "bar-mac-light", frames, output);
            window.ForcedTitleBarChrome = TitleBarChrome.Windows;
            Settle(window);

            // ── Тема ──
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
            Check(Math.Abs(bar.Bounds.Height - 40) < 0.5 && Math.Abs(query.Bounds.Width - 440) < 0.5, "полоса масштабу не подчиняется");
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
            Check(panel.IsVisible && query.IsFocused, "Ctrl+Shift+F открывает поиск, фокус в поле полосы");
            Check(scrim.IsVisible && bar.Dimmed && !keys.IsVisible, "окно и полоса затемнены, подсказки клавиш в поле нет");
            ScrimCovers(window, bar, query, scrim, start, Check);
            var box = Find<Border>(panel, "Box");
            Check(Math.Abs(box.TranslatePoint(default, window)!.Value.Y - 39) < 1, "список — под полем через 4");
            EmptyQuery(window, panel, query, count, Check);
            Save(window, "search-empty-light", frames, output);
            ChooseTiles(window, panel, query, Check);

            // ── Набор запроса и записи ──
            Type(window, query, "план");
            Wait(window, () => !Running(panel) && Equals(Field(panel, "_recordsFor"), "план"));
            Settle(window, 250);
            var found = Texts(panel);
            Check(found.Contains("План первого этапа"), "запись найдена по названию");
            Check(found.Contains("Записи"), "есть раздел «Записи»");
            Check(count.Text?.StartsWith("Найдено: ", StringComparison.Ordinal) == true && !count.Text.Contains("Ищу"),
                  $"подвал говорит, сколько найдено ({count.Text})");
            Check(Marks(panel).Count(m => Equals(m.Tag, "calendar")) > 0 && Marks(panel).Count(m => Equals(m.Tag, "tasks")) > 0
                  && Marks(panel).Count(m => Equals(m.Tag, "constructor")) > 0,
                  "у записей — значки «Календаря», «Задач» и «Конструктора»");
            FoundTiles(window, panel, Check);
            Save(window, "search-results-light", frames, output);

            // Плитка «Записи»: только записи. Щелчок мышью, как это делает человек.
            Press(window, Tile(panel, "Записи"));
            Settle(window, 250);
            var results = Find<StackPanel>(panel, "Results");
            Check(!Texts(results).Contains("Коллекции") && Texts(results).Contains("План первого этапа"),
                  "плитка «Записи» оставляет только записи");
            Check(query.IsFocused && Tile(panel, "Записи").Classes.Contains("checked"), "щелчок по плитке оставляет фокус в поле");
            Press(window, Tile(panel, "Все"));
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
            Check(count.Text == "" && Texts(panel).Contains("Таких данных нет")
                  && Texts(panel).Contains("Проверьте написание или уберите часть условий."),
                  "ненайденный запрос: «Таких данных нет» по центру, подвал пустой");
            Save(window, "search-nothing-light", frames, output);

            // ── Переход: запись — там, где человек (календарь), и значками разделов ──
            Type(window, query, "комплектность");
            Wait(window, () => !Running(panel) && Equals(Field(panel, "_recordsFor"), "комплектность"));
            Settle(window, 200);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Wait(window, () => window.GetVisualDescendants().OfType<MonthView>().Any(view => view.IsEffectivelyVisible && Selected(view, demo.RecordId)));
            Check(!panel.IsVisible && !scrim.IsVisible && string.IsNullOrEmpty(query.Text),
                  "Enter открывает найденное, закрывает поиск и очищает поле");
            Check(Equals(Field(window, "_activeModule"), "calendar"), "в календаре запись открыта событием календаря");
            Save(window, "reveal-calendar-light", frames, output);

            OpenSearch(window);
            Check(query.Text == "комплектность", "повторное открытие возвращает прежний запрос");
            Wait(window, () => !Running(panel) && Marks(panel).Any(m => Equals(m.Tag, "tasks")));
            Press(window, Marks(panel).First(m => Equals(m.Tag, "tasks")));
            Wait(window, () => Equals(Field(window, "_activeModule"), "tasks")
                               && window.GetVisualDescendants().OfType<SmartBase.Views.Tasks.TaskListView>()
                                   .Any(list => list.IsEffectivelyVisible && TaskSelected(list, demo.RecordId)));
            Check(!panel.IsVisible, "значок «Задачи» открывает запись карточкой задачи");
            Save(window, "reveal-task-light", frames, output);

            OpenSearch(window);
            Wait(window, () => !Running(panel) && Marks(panel).Any(m => Equals(m.Tag, "constructor")));
            Press(window, Marks(panel).First(m => Equals(m.Tag, "constructor")));
            var record = Find<RecordPageView>(window, "RecordPanel");
            Wait(window, () => !panel.IsVisible && record.IsVisible && Field(record, "_vm") is { } shown
                               && Equals(Prop(shown, "RecordId"), demo.RecordId));
            Settle(window, 300);
            Check(Equals(Field(window, "_activeModule"), "constructor"), "значок «Конструктор» открывает запись в конструкторе");
            Check(record.IsVisible && Field(record, "_vm") is { } vm && Equals(Prop(vm, "RecordId"), demo.RecordId),
                  "открыта страница найденной записи");
            var grid = Find<GridPanel>(window, "RecordsGrid");
            Wait(window, () => Prop(grid, "SelectedRecordIds") is IEnumerable<int> ids && ids.Contains(demo.RecordId));
            Check(Prop(grid, "SelectedRecordIds") is IEnumerable<int> selected && selected.SequenceEqual([demo.RecordId]),
                  "запись выделена в таблице, как щелчком");
            Check(Equals(Field(record, "_foundField"), demo.DescriptionFieldId), "подсвечено свойство, в котором совпало (описание)");
            Save(window, "reveal-record-light", frames, output);

            // ── Место коллекции: широкие сайдбар и страница записи ──
            var columns = Find<Grid>(window, "RootGrid").ColumnDefinitions;
            SetField(window, "_lastSidebarWidth", 500.0);
            SetField(window, "_recordPanelWidth", 800);
            window.Width = 1300;
            Settle(window, 200);
            Call(window, "ApplyColumns");
            Settle(window, 300);
            Check(columns[3].ActualWidth >= 319.5, $"коллекции остается не меньше 320 (есть {columns[3].ActualWidth:0})");
            Check(record.TranslatePoint(new Point(record.Bounds.Width, 0), window)!.Value.X <= window.Bounds.Width + 0.5,
                  "страница записи не уходит за правый край окна");
            window.Width = 1500;
            Settle(window, 300);

            // ── Переход: коллекция ──
            OpenSearch(window);
            Type(window, query, "справочник");
            Wait(window, () => !Running(panel) && Equals(Field(panel, "_recordsFor"), "справочник"));
            Settle(window, 200);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Settle(window, 500);
            var sidebar = Find<SidebarTree>(window, "ConstructorSidebar");
            Check(Find<ConstructorControllerView>(window, "ConstructorModule").CurrentCollectionId == reference, "открыта найденная коллекция");
            Check(SelectedRow(sidebar) == "Справочник материалов", "строка коллекции выделена в дереве, как щелчком");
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
            Check(SelectedRow(sidebar) == "Рабочий проект", "строка группы выделена в дереве, как щелчком");

            // ── Закрытие ──
            OpenSearch(window);
            Check(query.Text == "рабочий проект" && query.SelectionStart == 0 && query.SelectionEnd == query.Text.Length,
                  "повторное открытие: прежний запрос выделен");
            Check(Texts(panel).Contains("Недавние запросы") == false, "у непустого запроса недавних нет");
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Settle(window);
            Check(!panel.IsVisible && !scrim.IsVisible && !bar.Dimmed, "Escape закрывает поиск и затемнение");
            Check(string.IsNullOrEmpty(query.Text), $"после Escape поле пустое (есть «{query.Text}»)");
            Check(!query.IsFocused, $"после Escape фокус вернулся из поля ({FocusManager(window)})");
            OpenSearch(window);
            Type(window, query, "");
            Settle(window, 200);
            Check(Texts(panel).Contains("Недавние запросы") && Texts(panel).Contains("комплектность"), "недавние запросы запомнены");
            Save(window, "search-recent-light", frames, output);
            var clear = panel.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("headingAction") && b.IsEffectivelyVisible);
            Check(Texts(clear) == "Очистить" && SameColor(clear.GetVisualDescendants().OfType<TextBlock>().Single().Foreground, Resource(window, "BrushLink")),
                  "у недавних запросов — ссылка «Очистить»");
            Press(window, clear);
            Settle(window, 200);
            Check(!Texts(panel).Contains("Недавние запросы") && !Texts(panel).Contains("комплектность") && panel.IsVisible && query.IsFocused,
                  "«Очистить» убирает недавние запросы, курсор остается в поле");
            var before = Prop(grid, "SelectedRecordIds") is IEnumerable<int> was ? was.ToList() : [];
            // Нижний левый угол таблицы — под затемнением, но вне списка найденного.
            var under = grid.TranslatePoint(new Point(30, grid.Bounds.Height - 30), window)!.Value;
            Check(!new Rect(box.TranslatePoint(default, window)!.Value, box.Bounds.Size).Contains(under),
                  "точка щелчка — вне списка найденного");
            window.MouseDown(under, MouseButton.Left);
            window.MouseUp(under, MouseButton.Left);
            Settle(window);
            Check(!panel.IsVisible && !scrim.IsVisible && !bar.Dimmed, "щелчок по затемнению закрывает поиск");
            Check(Prop(grid, "SelectedRecordIds") is IEnumerable<int> after && after.SequenceEqual(before),
                  "щелчок по затемнению не доходит до таблицы под ним");

            // ── Темная тема панели ──
            AppTheme.Set(true);
            Settle(window, 250);
            OpenSearch(window);
            Type(window, query, "план");
            Wait(window, () => !Running(panel) && Equals(Field(panel, "_recordsFor"), "план"));
            Settle(window, 250);
            Save(window, "search-results-dark", frames, output);
            var darkFringe = CornerFringe(window, bar, query, scrim);
            Check(darkFringe <= 12, $"темная тема: у скругленных углов поля нет светлых точек (отличие от поля над затемненной полосой {darkFringe})");
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            AppTheme.Set(false);
            Settle(window);

            // ── Полоса заголовка остальных окон (WindowChrome) ──
            Check(window.GetVisualDescendants().OfType<WindowTitleBar>().FirstOrDefault() is null,
                  "у главного окна шаблон темы: своей полосы WindowTitleBar в нем нет");
            var plain = new ConfirmDialog("Удалить запись?");
            plain.Show();
            Settle(plain);
            var plainBar = Find<WindowTitleBar>(plain, "PART_WindowTitleBar");
            Check(!plainBar.IsVisible && WindowChromeAdded(plain) == 0,
                  "без продленной клиентской области у диалога заголовок системный, полосы нет");
            Check(Layers(plain) == Layers(window),
                  $"шаблон диалога — слои темы окна ({Layers(plain)} против {Layers(window)})");
            Check(plain.GetVisualDescendants().OfType<Avalonia.Controls.Chrome.TitleBar>().Any(),
                  "в шаблоне диалога есть слой кнопок окна (TitleBar), как в шаблоне темы");
            plain.Close();

            SmartBase.Controls.Behaviors.WindowChrome.Forced = TitleBarChrome.Windows;
            var confirm = new ConfirmDialog("Удалить запись?");
            confirm.Show();
            Settle(confirm, 250);
            var confirmBar = Find<WindowTitleBar>(confirm, "PART_WindowTitleBar");
            var confirmBody = Presenter(confirm);
            Check(confirmBar.IsVisible && Math.Abs(confirmBar.Bounds.Height - 40) < 0.5
                  && Math.Abs(confirmBar.TranslatePoint(default, confirm)!.Value.Y) < 0.5,
                  $"Windows: у диалога сверху полоса 40 (есть {confirmBar.Bounds.Height})");
            Check(Math.Abs(confirmBody.TranslatePoint(default, confirm)!.Value.Y - 40) < 0.5,
                  "содержимое диалога — под полосой");
            Check(Math.Abs(confirm.ClientSize.Height - confirmBody.Bounds.Height - 40) < 1,
                  $"высота по содержимому выросла на полосу ({confirm.ClientSize.Height} = {confirmBody.Bounds.Height} + 40)");
            Check(Find<TextBlock>(confirmBar, "TitleText").Text == confirm.Title && Find<Image>(confirmBar, "AppIcon").Source is not null,
                  "на полосе значок программы и название окна");
            Check(Math.Abs(Find<Control>(confirmBar, "StartPart").Margin.Right - (8 + AppTitleBar.DefaultCaptionButtonsWidth)) < 0.5
                  && Math.Abs(Find<Control>(confirmBar, "StartPart").Margin.Left - 12) < 0.5,
                  "Windows: справа место под кнопки окна");
            Check(SameColor(confirmBar.Background, bar.Background) && SameColor(confirmBar.Background, ThemeResource(window, "ColorPaneBed")),
                  "светлая тема: полоса диалога цвета полосы главного окна (ColorPaneBed)");
            confirm.Title = "Удаление записи";
            Settle(confirm);
            Check(Find<TextBlock>(confirmBar, "TitleText").Text == "Удаление записи", "новое название окна сразу на полосе");
            Save(confirm, "dialog-windows-light", frames, output);

            AppTheme.Set(true);
            Settle(confirm, 250);
            Settle(window, 100);
            Check(SameColor(confirmBar.Background, bar.Background) && SameColor(confirmBar.Background, ThemeResource(window, "ColorPaneBed")),
                  "темная тема: полоса диалога меняет цвет вместе с полосой главного окна");
            Check(SameColor(Find<TextBlock>(confirmBar, "TitleText").Foreground, ThemeResource(window, "ColorPrimaryText")),
                  "темная тема: название окна цветом текста темы");
            Save(confirm, "dialog-windows-dark", frames, output);
            AppTheme.Set(false);
            Settle(confirm, 250);

            SmartBase.Controls.Behaviors.WindowChrome.Forced = TitleBarChrome.Mac;
            Settle(confirm);
            Check(Math.Abs(Find<Control>(confirmBar, "StartPart").Margin.Left - 80) < 0.5
                  && Math.Abs(Find<Control>(confirmBar, "StartPart").Margin.Right - 8) < 0.5,
                  "macOS: у диалога место под светофор слева");
            Save(confirm, "dialog-mac-light", frames, output);
            SmartBase.Controls.Behaviors.WindowChrome.Forced = TitleBarChrome.Windows;
            confirm.Close();

            // Окно заданной высоты (собранное в коде, как окна расширений без разметки): полоса
            // встает на место системного заголовка, содержимому остается прежняя высота — и при
            // другом масштабе интерфейса.
            var drafts = new Window { Title = "Окно заданной высоты", Width = 520, Height = 420, MinHeight = 370, Content = new Border() };
            drafts.Show();
            Settle(drafts, 250);
            Check(Math.Abs(drafts.Height - 460) < 0.5 && Math.Abs(drafts.MinHeight - 410) < 0.5,
                  $"окно высоты 420 (наименьшая 370) с полосой — 460 и 410 (есть {drafts.Height} и {drafts.MinHeight})");
            Check(Math.Abs(Presenter(drafts).Bounds.Height - 420) < 1, $"содержимому окна остается 420 (есть {Presenter(drafts).Bounds.Height})");
            Scaling.SetScale(1.2);
            Settle(drafts, 250);
            Check(Math.Abs(drafts.Height - (420 * 1.2 + 40)) < 1 && Math.Abs(StripOf(drafts).Bounds.Height - 40) < 0.5,
                  $"масштаб 120 %: содержимое 504, полоса по-прежнему 40 (окно {drafts.Height})");
            Scaling.SetScale(1);
            Settle(drafts, 250);
            Check(Math.Abs(drafts.Height - 460) < 1, $"масштаб 100 %: окно снова 460 (есть {drafts.Height})");
            SmartBase.Controls.Behaviors.WindowChrome.Forced = null;
            Settle(drafts);
            Check(!StripOf(drafts).IsVisible
                  && Math.Abs(drafts.Height - 420) < 0.5 && Math.Abs(drafts.MinHeight - 370) < 0.5,
                  $"без полосы высоты окна прежние (есть {drafts.Height} и {drafts.MinHeight})");
            drafts.Close();
            Settle(window);

            // ── Ореол вокруг окон поверх главного (WindowHalo) ──
            HaloAround(window, Check, frames, output);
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

    private static string FocusManager(Window window) =>
        window.FocusManager?.GetFocusedElement() is { } focused ? focused.GetType().Name + (focused is Control { Name: { } name } ? " " + name : "") : "нет";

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

    // Плитки «Где искать».
    private static List<Button> Tiles(DataSearchPanel panel) =>
        panel.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("tile")).ToList();

    private static Button Tile(DataSearchPanel panel, string title) =>
        Tiles(panel).First(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == title));

    private static TextBlock TileTitle(Button tile) => tile.GetVisualDescendants().OfType<TextBlock>().First();

    // Число на плитке.
    private static TextBlock TileNumber(Button tile) =>
        tile.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("tileCount"));

    private static string? TileCount(Button tile) => TileNumber(tile).Text;

    private static TextBlock TileHint(Button tile) =>
        tile.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("tileHint"));

    // Число плитки — на своей строке между названием и подсказкой, во всю ширину плитки, и
    // помещается целиком.
    private static bool NumberFits(Button tile, Window window)
    {
        var number = TileNumber(tile);
        var title  = TileTitle(tile);
        var hint   = TileHint(tile);
        double Top(Control c) => c.TranslatePoint(default, window)!.Value.Y;
        return Top(title) + title.Bounds.Height <= Top(number) + 0.5 && Top(number) + number.Bounds.Height <= Top(hint) + 0.5
               && Math.Abs(number.Bounds.Width - hint.Bounds.Width) < 0.5
               && number.TextLayout.WidthIncludingTrailingWhitespace <= number.Bounds.Width + 0.5;
    }

    private static int Number(string? text) =>
        int.Parse((text ?? "").TrimEnd('+').Replace("\u00a0", "").Replace("\u202f", "").Replace(" ", ""));

    // Набран запрос «план»: плитки остаются над списком, число — сколько найдено в разделе, раздел
    // без найденного серый; пока база ищет записи, у «Все» и «Записи» вместо числа «…».
    private static void FoundTiles(MainWindow window, DataSearchPanel panel, Action<bool, string> check)
    {
        var tiles = Tiles(panel);
        check(tiles.Count == 5 && tiles.All(t => t.IsEffectivelyVisible) && Find<Border>(panel, "WhereBar").IsVisible,
              "у набранного запроса плитки «Где искать» остаются");
        static string N(int value) => value.ToString("N0", System.Globalization.CultureInfo.CurrentCulture);
        var records = ((System.Collections.ICollection)Field(panel, "_records")!).Count;
        var more = (bool)Field(panel, "_recordsMore")! ? "+" : "";
        check(records > 0 && TileCount(Tile(panel, "Записи")) == N(records) + more,
              $"на плитке «Записи» — сколько записей найдено ({TileCount(Tile(panel, "Записи"))}, найдено {records}{more})");
        var counts = new[] { "Группы", "Коллекции", "Свойства", "Записи" }.Select(t => Number(TileCount(Tile(panel, t)))).ToList();
        check(TileCount(Tile(panel, "Все")) == N(counts.Sum()) + more, $"на плитке «Все» — сколько найдено всего ({TileCount(Tile(panel, "Все"))})");
        var empty = tiles.Where(t => TileCount(t) == "0").ToList();
        var muted = Resource(window, "BrushSecondaryText");
        check(empty.Count > 0 && empty.All(t => t.Classes.Contains("empty") && SameColor(TileTitle(t).Foreground, muted) && SameColor(TileNumber(t).Foreground, muted))
              && tiles.Except(empty).All(t => !t.Classes.Contains("empty")),
              $"разделы без найденного серые ({string.Join(", ", empty.Select(t => TileTitle(t).Text))})");
        check(tiles.All(t => NumberFits(t, window)), "у набранного запроса числа плиток — на своей строке и целиком");

        // База еще ищет записи: у «Все» и «Записи» — «…», у остальных — число.
        var render = typeof(DataSearchPanel).GetMethod("Render", Private)!;
        SetField(panel, "_recordsRunning", true);
        render.Invoke(panel, [false]);
        check(TileCount(Tile(panel, "Все")) == "\u2026" && TileCount(Tile(panel, "Записи")) == "\u2026"
              && TileCount(Tile(panel, "Группы")) == N(counts[0]) && TileCount(Tile(panel, "Коллекции")) == N(counts[1]),
              "пока база ищет записи, у «Все» и «Записи» вместо числа «…»");
        SetField(panel, "_recordsRunning", false);
        render.Invoke(panel, [false]);
        Settle(window, 150);
        check(TileCount(Tile(panel, "Записи")) == N(records) + more, "записи найдены — снова число");
    }

    // Пустой запрос: «Где искать» — пять плиток с подсказкой и числом того, что есть в базе, кнопок
    // разделов над списком нет, справки по записи запроса нет.
    private static void EmptyQuery(MainWindow window, DataSearchPanel panel, TextBox query, TextBlock count, Action<bool, string> check)
    {
        Wait(window, () => Field(panel, "_catalog") is not null);
        Settle(window, 200);
        var texts = Texts(panel);
        check(texts.Contains("Где искать") && texts.Contains("щелчок \u2014 искать только там"), "пустой запрос: раздел «Где искать»");
        check(!texts.Contains("Поиск идет только по вашим данным") && !texts.Contains("Как уточнить поиск"),
              "справки «где ищет» и «как уточнить» больше нет");
        var where  = Find<Border>(panel, "WhereBar");
        var scroll = Find<ScrollViewer>(panel, "ResultsScroll");
        check(where.IsVisible && !scroll.IsVisualAncestorOf(where)
              && where.TranslatePoint(default, panel)!.Value.Y < scroll.TranslatePoint(default, panel)!.Value.Y
              && panel.GetVisualDescendants().OfType<Button>().All(b => !b.Classes.Contains("scope")),
              "«Где искать» — над списком и с ним не прокручивается, других кнопок разделов нет");
        var tiles = Tiles(panel);
        check(tiles.Count == 5 && tiles.All(t => t.IsEffectivelyVisible)
              && tiles.Select(t => t.GetVisualDescendants().OfType<TextBlock>().First().Text).SequenceEqual(["Все", "Группы", "Коллекции", "Свойства", "Записи"]),
              "пять плиток: «Все», «Группы», «Коллекции», «Свойства», «Записи»");
        check(Texts(Tile(panel, "Все")).Contains("везде сразу") && Texts(Tile(panel, "Свойства")).Contains("название и тип")
              && Texts(Tile(panel, "Записи")).Contains("все значения"), "на плитках — что в разделе ищется");
        check(Equals(ToolTip.GetTip(Tile(panel, "Записи")), "Записи: по названию и значениям всех свойств (текст, числа, даты, статусы, люди, файлы и описание)"),
              "в подсказке плитки — полностью, где ищет");
        var catalog = (SmartBase.Core.Search.SearchCatalog)Field(panel, "_catalog")!;
        int Of(SmartBase.Core.Search.SearchKind kind) => catalog.StructureItems.Count(item => item.Kind == kind);
        static string N(int value) => value.ToString("N0", System.Globalization.CultureInfo.CurrentCulture);
        var groups = Of(SmartBase.Core.Search.SearchKind.Group);
        var records = catalog.RecordCount;
        check(groups > 0 && records > 0 && TileCount(Tile(panel, "Группы")) == N(groups)
              && TileCount(Tile(panel, "Коллекции")) == N(Of(SmartBase.Core.Search.SearchKind.Collection))
              && TileCount(Tile(panel, "Свойства")) == N(Of(SmartBase.Core.Search.SearchKind.Property))
              && TileCount(Tile(panel, "Записи")) == N(records)
              && TileCount(Tile(panel, "Все")) == N(catalog.StructureItems.Count + records),
              $"на плитках — сколько этого в базе (записей {TileCount(Tile(panel, "Записи"))}, всего {TileCount(Tile(panel, "Все"))})");
        check(Tile(panel, "Все").Classes.Contains("checked") && tiles.Count(t => t.Classes.Contains("checked")) == 1, "выбрана плитка «Все»");
        var accent = Resource(window, "BrushAccent");
        check(SameColor(TileTitle(Tile(panel, "Все")).Foreground, accent) && SameColor(Tile(panel, "Все").GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("tileCount")).Foreground, accent)
              && SameColor(TileTitle(Tile(panel, "Группы")).Foreground, Resource(window, "BrushHeading")),
              "у выбранной плитки название и число синие, у остальных — цвета заголовка");
        var tops = tiles.Select(t => t.TranslatePoint(default, window)!.Value.Y).ToList();
        var widths = tiles.Select(t => t.Bounds.Width).ToList();
        check(tops.Max() - tops.Min() < 0.5 && widths.Max() - widths.Min() < 1.5,
              $"плитки — в один ряд одной ширины ({string.Join(", ", widths.Select(w => w.ToString("0.#")))})");
        check(tiles.All(t => NumberFits(t, window)), "число плитки — на своей строке между названием и подсказкой, целиком");
        // Большая база: «100 012+» и «10 000+» помещаются, подсказка остается целой строкой ниже.
        TileNumber(Tile(panel, "Все")).Text = 100_012.ToString("N0", System.Globalization.CultureInfo.CurrentCulture) + "+";
        TileNumber(Tile(panel, "Записи")).Text = 10_000.ToString("N0", System.Globalization.CultureInfo.CurrentCulture) + "+";
        Settle(window, 100);
        check(NumberFits(Tile(panel, "Все"), window) && NumberFits(Tile(panel, "Записи"), window)
              && TileHint(Tile(panel, "Все")).Text == "везде сразу",
              "большие числа («100 012+», «10 000+») помещаются в плитку");
        typeof(DataSearchPanel).GetMethod("Render", Private)!.Invoke(panel, [false]);
        Settle(window, 150);
        check(count.Text == "Введите название или любое значение записи", "подвал пустого запроса");
        check(string.IsNullOrEmpty(query.Text), "поле пустое");
    }

    // Плитка выбирает раздел, как кнопки над найденным: щелчком (фокус остается в поле) и
    // клавишами (Tab из поля — на выбранную плитку, стрелки переключают, Tab — обратно в поле).
    private static void ChooseTiles(MainWindow window, DataSearchPanel panel, TextBox query, Action<bool, string> check)
    {
        Press(window, Tile(panel, "Записи"));
        Settle(window, 200);
        check(Equals(Field(panel, "_scope"), SmartBase.Core.Search.SearchKind.Record) && Tile(panel, "Записи").Classes.Contains("checked")
              && !Tile(panel, "Все").Classes.Contains("checked") && query.IsFocused,
              "щелчок по плитке выбирает раздел, фокус остается в поле");
        Type(window, query, "план");
        Wait(window, () => !Running(panel) && Equals(Field(panel, "_recordsFor"), "план"));
        Settle(window, 200);
        check(Find<StackPanel>(panel, "Where").IsEffectivelyVisible && Tile(panel, "Записи").Classes.Contains("checked")
              && !Texts(Find<StackPanel>(panel, "Results")).Contains("Коллекции"),
              "набранный запрос ищет в разделе плитки, плитки остаются");
        Type(window, query, "");
        Settle(window, 200);
        check(Tile(panel, "Записи").Classes.Contains("checked") && Find<StackPanel>(panel, "Where").IsEffectivelyVisible,
              "запрос стерт — плитки те же, выбор прежний");

        window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        Settle(window, 150);
        check(Tile(panel, "Записи").IsFocused, "Tab из пустого поля — на выбранную плитку");
        window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        Settle(window, 150);
        check(Field(panel, "_scope") is null && Tile(panel, "Все").IsFocused && Tile(panel, "Все").Classes.Contains("checked"),
              "стрелка вправо с последней плитки — на «Все»");
        window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        Settle(window, 150);
        check(Equals(Field(panel, "_scope"), SmartBase.Core.Search.SearchKind.Group) && Tile(panel, "Группы").IsFocused,
              "стрелка вправо — следующая плитка");
        window.KeyPressQwerty(PhysicalKey.Home, RawInputModifiers.None);
        Settle(window, 150);
        check(Field(panel, "_scope") is null && Tile(panel, "Все").IsFocused, "Home — первая плитка");
        window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        Settle(window, 150);
        check(query.IsFocused && panel.IsVisible, "Tab с плитки возвращает в поле");
    }

    // Все надписи панели (вместе с отрезками подсвеченного текста) одной строкой.
    private static string Texts(Control root) => string.Join("\n", root.GetVisualDescendants().OfType<TextBlock>()
        .Where(t => t.IsEffectivelyVisible)
        .Select(t => t.Inlines is { Count: > 0 } inlines ? string.Concat(inlines.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text)) : t.Text));

    private static string? SelectedRow(SidebarTree tree) =>
        Field(tree, "_rows") is System.Collections.IEnumerable rows
            ? rows.Cast<object>().Where(r => (bool)Prop(r, "Selected")!).Select(r => Prop(r, "Name") as string).FirstOrDefault()
            : null;

    // Значки разделов у найденных записей (Tag — раздел).
    private static List<Border> Marks(DataSearchPanel panel) =>
        panel.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("searchMark") && b.IsEffectivelyVisible).ToList();

    // Выделено ли событие записи в «Месяце».
    private static bool Selected(MonthView view, int recordId) =>
        Field(view, "_selections") is System.Collections.IDictionary selections
        && selections.Keys.Cast<SmartBase.Core.Models.CalendarRecord>().Any(r => r.Id == recordId);

    // Выделена ли задача записи в списке задач.
    private static bool TaskSelected(SmartBase.Views.Tasks.TaskListView list, int recordId) =>
        Field(list, "_selection") is SmartBase.Views.Tasks.TaskSelection selection && selection.Keys.Any(k => k.RecId == recordId);

    private static void SetField(object owner, string name, object value)
    {
        for (var type = owner.GetType(); type is not null; type = type.BaseType)
            if (type.GetField(name, Private) is { } field) { field.SetValue(owner, value); return; }
        throw new MissingFieldException(owner.GetType().Name, name);
    }

    private static void Call(object owner, string name) =>
        (owner.GetType().GetMethod(name, Private) ?? throw new MissingMethodException(owner.GetType().Name, name)).Invoke(owner, null);

    private static object? Resource(Window window, string key) => window.TryFindResource(key, out var value) ? value : null;

    // Цвет темы, в которой окно сейчас (Resource без темы берет светлый словарь).
    private static object? ThemeResource(Window window, string key) =>
        window.TryFindResource(key, window.ActualThemeVariant, out var value) ? value : null;

    private static WindowTitleBar StripOf(Window window) =>
        window.GetVisualDescendants().OfType<WindowTitleBar>().First(bar => bar.Name == "PART_WindowTitleBar");

    private static double WindowChromeAdded(Window window) => SmartBase.Controls.Behaviors.WindowChrome.GetAddedHeight(window);

    // Верхние слои шаблона окна: типы и имена (сверка своего шаблона с шаблоном темы).
    private static string Layers(Window window) =>
        string.Join(", ", window.GetVisualChildren().OfType<Visual>().SelectMany(root => root.GetVisualChildren())
            .Select(layer => layer.GetType().Name + (layer is Control { Name: { Length: > 0 } name } ? "#" + name : "")));

    // Место содержимого окна в его шаблоне (у кнопок внутри — свои PART_ContentPresenter).
    private static Avalonia.Controls.Presenters.ContentPresenter Presenter(Window window) =>
        window.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>()
            .First(presenter => presenter.Name == "PART_ContentPresenter" && ReferenceEquals(presenter.TemplatedParent, window));

    private static bool SameColor(object? brush, object? other)
    {
        static Color? Of(object? value) => value switch
        {
            ISolidColorBrush solid => solid.Color,
            Color color => color,
            _ => null,
        };
        return Of(brush) is { } a && Of(other) is { } b && a == b;
    }

    // Затемнение открытого поиска накрывает все окно вместе с полосой заголовка и местом кнопок
    // окна; ярким остается только поле поиска (со своим скруглением). Проверяется и нажатием (что под
    // точкой), и кадром: тот же кадр без затемнения. Кнопки окна лежат в слое рамки окна над
    // содержимым (ChromeOverlayLayer): у окна стенда их нет, и вместо них в этот слой кладется кнопка
    // на их месте — она над затемнением, и первый щелчок по ней и закрывает поиск, и нажимает ее.
    private static void ScrimCovers(MainWindow window, AppTitleBar bar, TextBox query, Border scrim, Control start,
                                    Action<bool, string> check)
    {
        var field = new Rect(query.TranslatePoint(default, window)!.Value, query.Bounds.Size);
        check(scrim.TranslatePoint(default, window) == new Point(0, 40)
              && Math.Abs(scrim.Bounds.Width - window.Bounds.Width) < 0.5 && Math.Abs(scrim.Bounds.Height - (window.Bounds.Height - 40)) < 0.5,
              $"затемнение окна — на всю рабочую область под полосой ({scrim.Bounds})");
        check(bar.Scrim.TranslatePoint(default, window) == new Point(0, 0) && Math.Abs(bar.Scrim.Bounds.Width - window.Bounds.Width) < 0.5
              && Math.Abs(bar.Scrim.Bounds.Height - 40) < 0.5 && bar.Scrim.ZIndex < query.ZIndex
              && SameColor(((Border)bar.Scrim).Background, scrim.Background),
              $"полосу затемняет ее слой тем же цветом — на всю полосу, под полем поиска ({bar.Scrim.Bounds})");

        bool Scrim(Point point) => window.InputHitTest(point) is var hit && (ReferenceEquals(hit, scrim) || ReferenceEquals(hit, bar.Scrim));
        bool Inside(Point point, Visual target) => window.InputHitTest(point) is Visual hit
                                                     && (ReferenceEquals(hit, target) || hit.GetVisualAncestors().Contains(target));
        Point Middle(Control control) => control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        var theme  = Find<Button>(bar, "ThemeButton");
        var gap    = new Point(field.Left - 30, 20);
        var inside = new Point(field.Right - 40, field.Center.Y);
        var corner = new Point(field.Left + 1, field.Top + 1);
        var caption = new Point(window.Bounds.Width - 70, 20);
        var work   = new Point(300, window.Bounds.Height - 200);
        check(Scrim(Middle(theme)) && Scrim(Middle(start)) && Scrim(gap), "кнопка темы, название и пустое место полосы — под затемнением");
        check(Inside(inside, query) && Inside(new Point(field.Left + 0.5, field.Center.Y), query), "поле поиска — над затемнением: нажатие доходит до него");
        check(Scrim(caption), "место кнопок окна Windows — под затемнением");
        check(Scrim(work), "рабочая область — под затемнением");

        var dimmed = Pixels(window);
        var plain = Undimmed(window, bar, scrim);
        static int Sum(Color c) => c.R + c.G + c.B;
        check(Sum(dimmed(gap)) < Sum(plain(gap)) - 30 && Sum(dimmed(work)) < Sum(plain(work)) - 30,
              $"полоса и рабочая область на кадре темнее ({dimmed(gap)} против {plain(gap)})");
        // Слева от панелей под полосой — та же подложка, что у полосы: на стыке слоев нет черты.
        var seam = new[] { 38.5, 39.5, 40.5, 41.5 }.Select(y => (Dim: dimmed(new Point(2.5, y)), Plain: plain(new Point(2.5, y)))).ToArray();
        check(seam.All(pair => Diff(pair.Plain, seam[0].Plain) <= 3) && seam.All(pair => Diff(pair.Dim, seam[0].Dim) <= 3)
              && Sum(seam[0].Dim) < Sum(seam[0].Plain) - 30,
              $"на стыке полосы и рабочей области затемнение ровное ({string.Join(", ", seam.Select(pair => pair.Dim))})");
        check(Sum(dimmed(corner)) < Sum(plain(corner)) - 30, "за скругленным углом поля полоса тоже затемнена");
        check(Sum(dimmed(caption)) < Sum(plain(caption)) - 30, $"место кнопок окна на кадре темнее ({dimmed(caption)} против {plain(caption)})");
        check(Diff(dimmed(inside), plain(inside)) <= 3, $"поле поиска на кадре — как без затемнения ({dimmed(inside)})");
        var fringe = CornerFringe(window, bar, query, scrim);
        check(fringe <= 12, $"у скругленных углов поля нет светлых точек: край поля — как поле над затемненной полосой (отличие {fringe})");

        window.ForcedTitleBarChrome = TitleBarChrome.Mac;
        Settle(window);
        var lights = new Point(40, 20);
        var icon   = new Point(start.TranslatePoint(default, window)!.Value.X + 20, 20);
        check(Scrim(lights) && Scrim(icon), "macOS: место светофора, значок и название — под затемнением");
        dimmed = Pixels(window);
        plain = Undimmed(window, bar, scrim);
        check(Sum(dimmed(lights)) < Sum(plain(lights)) - 30 && Sum(dimmed(icon)) < Sum(plain(icon)) - 30,
              "macOS: на кадре место светофора и полоса после него темнее");
        window.ForcedTitleBarChrome = TitleBarChrome.Windows;
        Settle(window);

        // Кнопка на месте кнопок окна в слое рамки — над затемнением и нажимается первым щелчком.
        var layers = window.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.VisualLayerManager>().First();
        var chrome = layers.ChromeOverlayLayer;
        var clicks = 0;
        var stand = new Button
        {
            Width = AppTitleBar.DefaultCaptionButtonsWidth, Height = 40, Background = Brushes.Transparent,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
        };
        stand.Click += (_, _) => clicks++;
        chrome.Children.Add(stand);
        Settle(window);
        try
        {
            check(Inside(caption, stand), "кнопки окна — над затемнением: нажатие доходит до них");
            window.MouseMove(caption);
            window.MouseDown(caption, MouseButton.Left);
            window.MouseUp(caption, MouseButton.Left);
            Settle(window);
            check(clicks == 1 && !scrim.IsVisible && !bar.Dimmed, $"первый щелчок по кнопке окна и закрывает поиск, и нажимает ее (нажатий {clicks})");
        }
        finally
        {
            chrome.Children.Remove(stand);
            Settle(window);
        }
        OpenSearch(window);
        check(scrim.IsVisible && bar.Dimmed && query.IsFocused, "поиск открыт снова");
    }

    // Кадр окна без затемнения (оба слоя на время скрыты).
    private static Func<Point, Color> Undimmed(MainWindow window, AppTitleBar bar, Border scrim)
    {
        scrim.IsVisible = false;
        bar.Dimmed = false;
        var frame = Pixels(window);
        scrim.IsVisible = true;
        bar.Dimmed = true;
        Settle(window);
        return frame;
    }

    // Край поля у скругленных углов: пиксели, которые край поля закрывает частью, на кадре — какими
    // были бы у поля над затемненной полосой: доля рамки (по кадру без затемнения) поверх
    // затемненного фона полосы. Затемнение поверх поля с вырезом оставляло в них незатемненный фон —
    // светлые точки. Ответ — наибольшее отличие суммы каналов.
    private static int CornerFringe(MainWindow window, AppTitleBar bar, TextBox query, Border scrim)
    {
        var field  = new Rect(query.TranslatePoint(default, window)!.Value, query.Bounds.Size);
        var radius = query.CornerRadius.TopLeft;
        var dimmed = Pixels(window);
        var plain  = Undimmed(window, bar, scrim);
        var probe  = new Point(field.Left - 6, field.Center.Y);
        var bg     = plain(probe);
        var bgDim  = dimmed(probe);
        var edge   = plain(new Point(field.Left + 0.5, field.Center.Y));
        // Расстояние от точки до края поля (снаружи — больше нуля).
        double Outside(Point p)
        {
            var cx = Math.Clamp(p.X, field.Left + radius, field.Right - radius);
            var cy = Math.Clamp(p.Y, field.Top + radius, field.Bottom - radius);
            return Math.Sqrt((p.X - cx) * (p.X - cx) + (p.Y - cy) * (p.Y - cy)) - radius;
        }
        double[] Rgb(Color c) => [c.R, c.G, c.B];
        var worst = 0;
        foreach (var (x0, y0) in new[] { (field.Left, field.Top), (field.Right - radius, field.Top), (field.Left, field.Bottom - radius), (field.Right - radius, field.Bottom - radius) })
            for (var x = Math.Floor(x0) - 1; x < x0 + radius + 1; x++)
                for (var y = Math.Floor(y0) - 1; y < y0 + radius + 1; y++)
                {
                    var p = new Point(x + 0.5, y + 0.5);
                    var d = Outside(p);
                    if (d < 0 || d > 1.2) continue;
                    // Доля рамки в пикселе — по кадру без затемнения: пиксель = доля · рамка + остальное · фон.
                    var (pl, b, e) = (Rgb(plain(p)), Rgb(bg), Rgb(edge));
                    var num = 0.0; var den = 0.0;
                    for (var i = 0; i < 3; i++) { num += (pl[i] - b[i]) * (e[i] - b[i]); den += (e[i] - b[i]) * (e[i] - b[i]); }
                    var share = den > 0 ? Math.Clamp(num / den, 0, 1) : 0;
                    var ideal = Enumerable.Range(0, 3).Sum(i => share * e[i] + (1 - share) * Rgb(bgDim)[i]);
                    var got = dimmed(p);
                    worst = Math.Max(worst, (int)Math.Round(Math.Abs(got.R + got.G + got.B - ideal)));
                }
        return worst;
    }

    // Ореол: окно под окном мягко затемняет полосу вокруг его края — по месту и размеру окна, следом
    // за ним и только пока оно открыто; внутри окна и вдали от края окно под ним прежнее. Профиль
    // затемнения у края — как у box-shadow 0 0 36px 6px макета (гаусс с σ 18 от края, отодвинутого
    // на 6). Окно из окна (шаблон Window:not(.main)) рисует ореол так же. Пока окно открывается,
    // двигается или закрывается, ореола у него нет (иначе он отстает от окна и у края видны дыры);
    // окно постояло — ореол проявился. У остальных окон ореол при этом не мигает.
    private static void HaloAround(MainWindow window, Action<bool, string> check, bool frames, string output)
    {
        var halo = Find<WindowHalo>(window, "Halo");
        // В окнах без системы PointToScreen места окна не знает: начало окна — его Position.
        WindowHalo.ForcedOrigin = target => target.Position;
        var settle = WindowHalo.Settle;
        try { HaloChecks(window, halo, check, frames, output); }
        finally { WindowHalo.ForcedOrigin = null; WindowHalo.Settle = settle; }
    }

    private static void HaloChecks(MainWindow window, WindowHalo halo, Action<bool, string> check, bool frames, string output)
    {
        check(!halo.IsHitTestVisible && Math.Abs(halo.Bounds.Width - window.Bounds.Width) < 0.5
              && Math.Abs(halo.Bounds.Height - window.Bounds.Height) < 0.5,
              $"ореол главного окна — слой на все окно, нажатий не ловит ({halo.Bounds.Size})");

        // Окно поверх главного (как окно расширения, Show(owner)) — на заданном месте.
        var top = new Window { Title = "Окно поверх главного", Width = 760, Height = 520, Content = new Border() };
        top.Show(window);
        Settle(top, 60);
        check(WindowHalo.StrengthOf(top) == 0, $"окно открывается — ореола у него еще нет ({WindowHalo.StrengthOf(top):0.00})");
        Quiet(top);
        check(WindowHalo.StrengthOf(top) == 1, $"окно постояло — ореол проявился весь ({WindowHalo.StrengthOf(top):0.00})");
        // Покой на время дольше: кадры, пока окно «двигается», снимаются не спеша.
        var settle = WindowHalo.Settle;
        WindowHalo.Settle = TimeSpan.FromSeconds(5);
        var target = window.Position + new PixelPoint(300, 200);
        top.Position = target;
        Settle(top, 60);
        check(WindowHalo.StrengthOf(top) == 0, $"окно сдвинули — пока оно двигается, ореола нет ({WindowHalo.StrengthOf(top):0.00})");
        var place = halo.PlaceOf(top);
        check(place is { } p0 && Math.Abs(p0.Left - 300) < 1 && Math.Abs(p0.Top - 200) < 1
              && Math.Abs(p0.Width - top.ClientSize.Width) < 1 && Math.Abs(p0.Height - top.ClientSize.Height) < 1,
              $"ореол — по месту и размеру окна поверх главного ({place}, окно {top.ClientSize}, {top.Position} от {window.Position})");
        var light = ThemeResource(window, "ColorWindowHalo") is Color c1 ? c1 : default;
        var plainMain = WithoutHalo(window, halo);
        if (place is { } atMove)
        {
            var moving = Pixels(window);
            check(Math.Abs(Share(plainMain, moving, atMove, Side.Left, 2, light)) < 0.02 && WindowHalo.StrengthOf(top) == 0,
                  $"на кадре, пока окно двигается, ореола нет — отстать от окна нечему ({Share(plainMain, moving, atMove, Side.Left, 2, light):0.00})");
        }
        // Обычный покой; окно «отпустили» на том же месте.
        WindowHalo.Settle = settle;
        top.Position = target + new PixelPoint(1, 0);
        top.Position = target;
        Quiet(window);
        if (place is not { } rect) return;
        var litMain = Pixels(window);
        check(Math.Min(Share(plainMain, litMain, rect, Side.Left, 2, light), Share(plainMain, litMain, rect, Side.Top, 2, light)) > 0.45,
              $"у края окна главное окно затемнено, слева и сверху ({Share(plainMain, litMain, rect, Side.Left, 2, light):0.00}, "
              + $"{Share(plainMain, litMain, rect, Side.Top, 2, light):0.00})");
        check(Math.Abs(Share(plainMain, litMain, rect, Side.Left, 120, light)) < 0.02, "вдали от края главное окно прежнее");
        var inside = new[] { new Point(rect.Left + 10, rect.Center.Y), rect.Center, new Point(rect.Right - 10, rect.Top + 10) };
        check(inside.All(point => Diff(plainMain(point), litMain(point)) <= 3),
              "под самим окном главное окно не затемнено: ореол только снаружи, и пока окно появляется, тоже");

        // Окно из окна: его ореол рисует и окно под ним (шаблон Window:not(.main)); на ровной подложке —
        // профиль как в макете.
        var child = new Window { Title = "Окно из окна", Width = 320, Height = 220, Content = new Border() };
        child.Show(top);
        Settle(child, 60);
        var aroundTop = Pixels(window);
        check(WindowHalo.StrengthOf(top) == 1 && Math.Abs(Share(plainMain, aroundTop, rect, Side.Left, 2, light) - Share(plainMain, litMain, rect, Side.Left, 2, light)) < 0.02,
              $"окно из окна открывается — ореол окна под ним не мигает ({WindowHalo.StrengthOf(top):0.00})");
        child.Position = top.Position + new PixelPoint(220, 160);
        Quiet(child);
        var topHalo = top.GetVisualDescendants().OfType<WindowHalo>().First(layer => layer.Name == "PART_WindowHalo");
        var inner = topHalo.PlaceOf(child);
        check(inner is { } q && Math.Abs(q.Left - 220) < 1 && Math.Abs(q.Top - 160) < 1,
              $"окно из окна: ореол в окне под ним — по месту окна ({inner})");
        if (inner is not { } innerRect) return;
        var profile = new[] { 2.0, 12, 24, 40 };
        string Profile(double[] shares) => string.Join(", ", profile.Zip(shares).Select(pair => $"{pair.First}: {pair.Second:0.00} при {Expected(pair.First):0.00}"));
        bool LikeMockup(double[] shares) => profile.Zip(shares).All(pair => Math.Abs(pair.Second - Expected(pair.First)) < 0.06);
        var plainTop = WithoutHalo(top, topHalo);
        var litTop = Pixels(top);
        var shares = profile.Select(d => Share(plainTop, litTop, innerRect, Side.Left, d, light)).ToArray();
        check(LikeMockup(shares), $"светлая тема: затемнение от края гаснет, как в макете ({Profile(shares)})");
        Save(top, "halo-light", frames, output);
        Save(window, "halo-main-light", frames, output);

        AppTheme.Set(true);
        Quiet(top);
        Settle(window, 100);
        var dark = ThemeResource(window, "ColorWindowHalo") is Color c2 ? c2 : default;
        check(dark != light && dark.A > light.A && SameColor(topHalo.Color, dark) && SameColor(halo.Color, dark),
              $"темная тема: свой цвет ореола, плотнее ({dark} против {light}), у обоих окон");
        plainTop = WithoutHalo(top, topHalo);
        litTop = Pixels(top);
        shares = profile.Select(d => Share(plainTop, litTop, innerRect, Side.Left, d, dark)).ToArray();
        check(LikeMockup(shares), $"темная тема: затемнение от края, как в макете ({Profile(shares)})");
        Save(top, "halo-dark", frames, output);
        Save(window, "halo-main-dark", frames, output);
        AppTheme.Set(false);
        Quiet(top);
        Settle(window, 100);
        plainTop = WithoutHalo(top, topHalo);

        // Окно сдвинули — ореол следом; закрыли — ореола нет. Главное окно сдвинули — ореол окон поверх
        // него (его рисует главное) тоже ждет покоя.
        var positionEvents = 0;
        child.PositionChanged += (_, _) => positionEvents++;
        child.Position += new PixelPoint(60, 0);
        Settle(child, 60);
        check(WindowHalo.StrengthOf(child) == 0 && WindowHalo.StrengthOf(top) == 1,
              $"сдвинули окно из окна — ореола нет только у него ({WindowHalo.StrengthOf(child):0.00}, {WindowHalo.StrengthOf(top):0.00})");
        Quiet(child);
        var moved = topHalo.PlaceOf(child);
        check(moved is { } m && Math.Abs(m.Left - innerRect.Left - 60) < 1, $"окно сдвинули — ореол следом ({moved})");
        litTop = Pixels(top);
        var oldEdge = new Point(innerRect.Left - 2, innerRect.Center.Y);
        var newEdge = new Point(innerRect.Left + 58, innerRect.Center.Y);
        check(Diff(litTop(oldEdge), plainTop(oldEdge)) <= 3 && Diff(litTop(newEdge), plainTop(newEdge)) > 20,
              $"на кадре ореол у нового места окна, у прежнего края его нет ({Diff(litTop(oldEdge), plainTop(oldEdge))}, "
              + $"{Diff(litTop(newEdge), plainTop(newEdge))}, событий места {positionEvents})");
        window.Position += new PixelPoint(1, 0);
        Settle(window, 60);
        check(WindowHalo.StrengthOf(top) == 0 && WindowHalo.StrengthOf(child) == 0,
              $"сдвинули главное окно — ореол окон поверх него ждет покоя ({WindowHalo.StrengthOf(top):0.00}, {WindowHalo.StrengthOf(child):0.00})");
        window.Position -= new PixelPoint(1, 0);
        Quiet(window);
        child.Close();
        Settle(top, 150);
        var closed = Pixels(top);
        check(!top.OwnedWindows.Any() && Diff(closed(newEdge), plainTop(newEdge)) <= 3,
              $"окно закрыли — ореола у его края нет ({top.OwnedWindows.Count}, {Diff(closed(newEdge), plainTop(newEdge))})");
        top.Close();
        Settle(window, 150);
        var after = Pixels(window);
        var mainEdge = new Point(rect.Left - 2, rect.Center.Y);
        check(Diff(after(mainEdge), plainMain(mainEdge)) <= 3, "окно поверх главного закрыли — главное окно прежнее");
    }

    // Подождать, пока ореол окон проявится целиком: покой и проявление, с запасом.
    private static void Quiet(Window window) =>
        Settle(window, (int)(WindowHalo.Settle + WindowHalo.FadeIn).TotalMilliseconds + 200);

    private enum Side { Left, Top }

    // Доля цвета ореола на расстоянии distance от края окна place (0 — нет затемнения, 1 — весь цвет
    // ореола): медиана по девяти точкам вдоль середины края — под окном бывают текст и линии.
    private static double Share(Func<Point, Color> plain, Func<Point, Color> lit, Rect place, Side side, double distance, Color halo)
    {
        static int Sum(Color c) => c.R + c.G + c.B;
        var shares = Enumerable.Range(1, 9).Select(i => 0.2 + 0.6 * i / 10).Select(t => side == Side.Left
                ? new Point(place.Left - distance, place.Top + place.Height * t)
                : new Point(place.Left + place.Width * t, place.Top - distance))
            .Select(point => (Sum(plain(point)) - Sum(lit(point))) / (halo.A / 255.0 * (Sum(plain(point)) - (halo.R + halo.G + halo.B))))
            .OrderBy(share => share).ToArray();
        return shares[shares.Length / 2];
    }

    // Как в макете: доля у прямого края на расстоянии d — гаусс с σ 18 от края, отодвинутого на 6.
    private static double Expected(double distance) => Gauss((WindowHalo.Spread - distance) / 18);

    private static int Diff(Color a, Color b) => Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);

    // Кадр окна без ореола: слой на время выключен.
    private static Func<Point, Color> WithoutHalo(Window window, WindowHalo halo)
    {
        halo.IsVisible = false;
        var frame = Pixels(window);
        halo.IsVisible = true;
        Settle(window, 100);
        return frame;
    }

    // Функция распределения нормального закона (приближение Абрамовица — Стиган, ошибка < 1e-7).
    private static double Gauss(double x)
    {
        var t = 1 / (1 + 0.2316419 * Math.Abs(x));
        var d = 0.3989423 * Math.Exp(-x * x / 2);
        var p = d * t * (0.3193815 + t * (-0.3565638 + t * (1.781478 + t * (-1.821256 + t * 1.330274))));
        return x >= 0 ? 1 - p : p;
    }

    // Снятый кадр окна: цвет точки в координатах окна.
    private static Func<Point, Color> Pixels(Window window)
    {
        Settle(window, 100);
        using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Кадр не снят.");
        using var buffer = frame.Lock();
        var stride = buffer.RowBytes;
        var pixels = new byte[stride * buffer.Size.Height];
        System.Runtime.InteropServices.Marshal.Copy(buffer.Address, pixels, 0, pixels.Length);
        var scale = buffer.Size.Width / window.Bounds.Width;
        return point =>
        {
            var i = (int)(point.Y * scale) * stride + (int)(point.X * scale) * 4;
            return Color.FromRgb(pixels[i + 2], pixels[i + 1], pixels[i]);
        };
    }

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
