using System.Collections;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SmartBase.Controls.Components;
using SmartBase.Tests.ServiceGrids;
using SmartBase.Tests.UiCatalog;
using SmartBase.Utils;
using SmartBase.Logging;
using Serilog;
using SmartBase.Views;
using SmartBase.Views.ConstructorDb;

namespace SmartBase.Tests.Sections;

/// <summary>
/// Смена темы на лету в настоящем главном окне. Эталон — окно, открытое уже в нужной теме: после
/// переключения кадр должен совпасть с ним, и на открытом экране, и на том, что был скрыт.
/// Несовпадение — это кисть, скопированная в момент построения: она осталась в прежней теме.
/// </summary>
internal static class ThemeSwitchChecks
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    // Запас на сглаживание. Красная линия текущего времени (неделя, день) на кадрах скрыта: см. Shot.
    private const int Allowed = 60, AllowedWeek = 700;

    private static readonly string[] Screens =
        ["constructor", "preview", "month", "week", "day", "year", "list", "journal", "diagram", "tasks", "appearance", "profile", "extensions"];

    public static int Run(bool timingsOnly = false)
    {
        AppBuilder.Configure<SmartBase.App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();
        SQLitePCL.Batteries_V2.Init();
        var settings = new MemoryStore();
        AppSettings.AttachStore(settings);
        CurrentUser.AttachStore(settings);
        settings.Set("startupModule", "constructor");
        settings.Set("autoUpdate", "False");
        settings.Set("notificationsEnabled", "False");
        AppTheme.Init();
        FontScale.Init();
        ConstructorSettings.Init();
        CalendarSettings.Init();
        TaskSettings.Init();
        ShortcutSettings.Init();
        Scaling.SetScale(1);

        var output = Path.Combine(Path.GetTempPath(), "sb-theme-switch");
        Directory.CreateDirectory(output);
        var checks = 0;
        var failures = 0;
        MainWindow? window = null;
        try
        {
            using var demo = new DemoWorkspace();
            if (timingsOnly)
            {
                AppSettings.SaveConstructorView("list");
                window = Open(demo);
                CheckTimings(window, Check);
                return failures == 0 ? 0 : 1;
            }
            // Свой цвет коллекции: краски его событий смешиваются с фоном темы в C# (EventPaint).
            var collection = demo.Repository.GetAllCollections().Single(c => c.Id == demo.CollectionId);
            collection.Color = "#30A46C";
            demo.Repository.UpdateCollection(collection);
            Check(!AppTheme.IsDark, "без сохраненной настройки тема светлая");

            // Смеси цвета коллекции с фоном живут в статических кешах: эталонное окно того же процесса
            // взяло бы из них ту же ошибку, поэтому сверяются сами значения.
            var lightMix = Mix(collection.Color);

            window = Open(demo);
            var light = Walk(window, demo);

            // Выбор пользователя: список «Тема» в «Настройки → Оформление».
            Show(window, demo, "appearance");
            var combo = window.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Name == "ThemeCombo");
            Check(combo.SelectedIndex == 0, "список «Тема» показывает светлую");
            combo.SelectedIndex = 1;
            Settle(window);
            Check(AppTheme.IsDark && settings.Get("theme") == "dark", "выбор «Темная» применен и сохранен");

            var darkMix = Mix(collection.Color);
            Check(darkMix.Event != lightMix.Event, "заливка события пересчитана под темный фон");
            Check(darkMix.Text != lightMix.Text, "цветной текст таблицы пересчитан под темный фон");

            // Все экраны, кроме «Оформления», в момент смены были скрыты.
            var hidden = Walk(window, demo);
            // А теперь смена прямо на открытом экране: туда и обратно.
            var live = new Dictionary<string, WriteableBitmap>();
            var back = new Dictionary<string, WriteableBitmap>();
            foreach (var screen in Screens)
            {
                Show(window, demo, screen);
                // Через список, как это делает человек: он же должен показывать действующую тему.
                combo.SelectedIndex = 0;
                back[screen] = Shot(window);
                combo.SelectedIndex = 1;
                live[screen] = Shot(window);
            }
            window.Close();
            Dispatcher.UIThread.RunJobs();

            AppTheme.Init();
            Check(AppTheme.IsDark, "сохраненная темная тема читается при запуске");
            window = Open(demo);
            var dark = Walk(window, demo);
            Show(window, demo, "appearance");
            combo = window.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Name == "ThemeCombo");
            Check(combo.SelectedIndex == 1, "список «Тема» после запуска показывает темную");

            // --frames: сохранить все экраны обеих тем для просмотра глазами.
            if (Environment.GetCommandLineArgs().Contains("--frames"))
                foreach (var screen in Screens)
                {
                    Frames.Save(light[screen], Path.Combine(output, screen + "-light.png"));
                    Frames.Save(dark[screen], Path.Combine(output, screen + "-dark.png"));
                }

            foreach (var screen in Screens)
            {
                var budget = screen is "week" or "day" ? AllowedWeek : Allowed;
                var total = dark[screen].PixelSize.Width * dark[screen].PixelSize.Height;
                Check(Frames.Compare(light[screen], dark[screen], 24, (_, _) => "").Loose > total / 2,
                    $"{screen}: темный кадр действительно другой");
                Same(dark[screen], hidden[screen], budget, $"{screen}-hidden", $"{screen}: скрытый при смене экран перекрашен");
                Same(dark[screen], live[screen], budget, $"{screen}-live", $"{screen}: открытый экран перекрашен в темную");
                Same(light[screen], back[screen], budget, $"{screen}-back", $"{screen}: открытый экран вернулся в светлую");
            }

            AppTheme.Set(false);
            Check(settings.Get("theme") is null, "светлая тема — стандарт, ключ настройки снят");
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"ПРОВАЛ: {(timingsOnly ? "диагностика" : "смена темы")}: {error}");
            return 1;
        }
        finally
        {
            window?.Close();
            Dispatcher.UIThread.RunJobs();
        }
        Console.WriteLine($"Смена темы: проверок {checks}, расхождений {failures}." + (failures > 0 ? $" Кадры: {output}" : ""));
        return failures == 0 ? 0 : 1;

        void Check(bool condition, string message)
        {
            checks++;
            if (!condition) failures++;
            Console.WriteLine((condition ? "  OK: " : "  ПРОВАЛ: ") + message);
        }

        void Same(WriteableBitmap expected, WriteableBitmap actual, int budget, string file, string message)
        {
            var (_, loose, diff, _) = Frames.Compare(expected, actual, 12, (_, _) => "");
            if (loose > budget)
            {
                Frames.Save(expected, Path.Combine(output, file + "-expected.png"));
                Frames.Save(actual, Path.Combine(output, file + "-actual.png"));
                Frames.Save(diff, Path.Combine(output, file + "-diff.png"));
            }
            Check(loose <= budget, $"{message} (отличий {loose})");
        }
    }

    // --only timings. Работаем с временной библиотекой DemoWorkspace и временным
    // журналом, не трогая лог установленной программы.
    private static void CheckTimings(MainWindow window, Action<bool, string> check)
    {
        void Switch(string module) => Call(window, "ShowModule", module);
        Wait(window, () => OpeningTimer.Summary().Contains("Список "));
        var snapshot = OpeningTimer.Summary();
        Switch("profile");
        Switch("tasks");
        Settle(window, 300);
        check(!OpeningTimer.Summary().Contains("Профиль "), "отмененный до разметки переход не записан");
        foreach (var module in new[] { "calendar", "profile", "extensions", "settings" })
        {
            Switch(module);
            Settle(window, 300);
        }
        Console.WriteLine("Первый проход");
        Console.WriteLine(OpeningTimer.Summary());
        var settings = Find<Control>(window, "SettingsModule");
        var logPath = Path.Combine(Path.GetTempPath(), $"sb-timings-{Guid.NewGuid():N}.db");
        var saved = Log.Logger;
        try
        {
            using var logger = new LoggerConfiguration()
                .WriteTo.SQLite(sqliteDbPath: logPath, tableName: "logs", batchSize: 1).CreateLogger();
            Log.Logger = logger;
            // Намеренно задерживаем разметку. Отмененный переход не должен попасть в журнал.
            Switch("profile");
            Thread.Sleep(330);
            Switch("settings");
            Thread.Sleep(330);
            Settle(window);
        }
        finally { Log.Logger = saved; }
        settings.GetType().GetField("_logReader", Private)!.SetValue(settings, new LogReader(logPath));
        Find<SidebarList>(window, "SettingsSidebar").Select("logs");
        Settle(window);
        Wait(window, () => Field(settings, "_logsLoading") is false);
        var rows = (List<LogReader.LogRow>)Field(settings, "_logsRows")!;
        check(rows.Count(r => r.Message.Contains("открытие раздела «Настройки»")) == 1 &&
              !rows.Any(r => r.Message.Contains("открытие раздела «Профиль»")),
            "журнал показывает одно медленное открытие и пропускает отмененное");
        var summary = Find<TextBlock>(settings, "OpeningTimesText");
        check(summary.IsEffectivelyVisible && summary.Text == OpeningTimer.Summary() && snapshot != summary.Text,
            "последние замеры видны в настройках");
        foreach (var name in new[] { "Конструктор", "Календарь", "Задачи", "Настройки", "Расширения", "Профиль", "Список" })
            check(System.Text.RegularExpressions.Regex.IsMatch(summary.Text ?? "", name + @" [\d\s]+ мс"), name + " в миллисекундах");
        var delayed = summary.Text;
        foreach (var module in new[] { "constructor", "calendar", "tasks", "profile", "extensions", "settings" })
        {
            Switch(module);
            Settle(window, 200);
        }
        Console.WriteLine("Повторный проход");
        Console.WriteLine(summary.Text);
        check(summary.Text != delayed && summary.Text == OpeningTimer.Summary(), "открытая диагностика обновлена после разметки");
        window.Width = 850;
        Settle(window);
        var grid = Find<Control>(settings, "LogsGrid");
        check(summary.Bounds.Bottom <= grid.Bounds.Top && grid.Bounds.Height > 0,
            "при узком окне замеры не перекрывают журнал");
        Wait(window, () => Field(settings, "_logsLoading") is false);
        File.Delete(logPath);
    }

    private static (Color Event, Color Text) Mix(string hex) =>
        (((ISolidColorBrush)EventPaint.For(hex).Fill).Color, ((ISolidColorBrush)ColorTools.Text(hex)!).Color);

    private static MainWindow Open(DemoWorkspace demo)
    {
        var window = new MainWindow(demo.Workspace) { Width = 1500, Height = 900 };
        window.Show();
        Settle(window, 350);
        Call(window, "ShowModule", "constructor");
        typeof(MainWindow).GetField("_currentConstructorDbId", Private)!.SetValue(window, demo.Manager.DbId);
        Find<ConstructorControllerView>(window, "ConstructorModule").OpenFrom(demo.Repository, demo.CollectionId);
        Find<SidebarTree>(window, "ConstructorSidebar").SelectCollection(demo.Manager.DbId, demo.CollectionId);
        Call(window, "ApplyConstructorContentVisibility", true);
        Settle(window, 350);
        Call(window, "OpenRecordPanel", 0, demo.RecordId);
        Settle(window, 350);
        return window;
    }

    private static Dictionary<string, WriteableBitmap> Walk(MainWindow window, DemoWorkspace demo)
    {
        var frames = new Dictionary<string, WriteableBitmap>();
        foreach (var screen in Screens)
        {
            Show(window, demo, screen);
            frames[screen] = Shot(window);
        }
        return frames;
    }

    private static void Show(MainWindow window, DemoWorkspace demo, string screen)
    {
        // Номера видов — те же, что в NavbarCalendar и CalendarControllerView.ViewAt.
        var view = screen switch
        {
            "list" => 0, "journal" => 1, "day" => 2, "week" => 3, "month" => 4, "year" => 5, "diagram" => 6, _ => -1,
        };
        var module = screen switch
        {
            "constructor" or "preview" => "constructor",
            "appearance" => "settings",
            "tasks" or "profile" or "extensions" => screen,
            _ => "calendar",
        };
        Find<ActivityBar>(window, "ActivityBarControl").SetModuleActive(module);
        Call(window, "ShowModule", module);
        Settle(window);
        if (module == "constructor")
            Find<FooterPage>(Find<RecordPageView>(window, "RecordPanel"), "FooterBar").IsPreview = screen == "preview";
        if (screen == "appearance") Find<SidebarList>(window, "SettingsSidebar").Select("appearance");
        if (screen == "profile") Find<SidebarList>(window, "ProfileSidebar").Select("general");
        if (view >= 0)
        {
            var calendar = Find<Control>(window, "CalendarModule");
            Call(calendar, "SwitchView", view);
            // «Список» и «Журнал» грузятся страницами, поколения загрузки сетки у них нет.
            if (view >= 2) Wait(window, () => Equals(Field(calendar, "_gridGen"), Field(calendar, "_gridAppliedGen")));
            else Settle(window, 600);
        }
        if (screen == "tasks")
        {
            var tasks = Find<Control>(window, "TasksModule");
            Wait(window, () => Field(tasks, "_loaded") is IEnumerable loaded && loaded.Cast<object>().Any());
        }
        Settle(window, 250);
    }

    private static WriteableBitmap Shot(Window window)
    {
        // Фокус и мигающая каретка к теме отношения не имеют.
        window.FocusManager?.ClearFocus();
        Settle(window, 250);
        // Красная линия текущего времени сдвигается на пиксель в минуту, а в дне она шириной во весь
        // день: кадры, снятые в разные минуты, разошлись бы по ней на тысячи точек без всякой связи с
        // темой. Она берет время у часов компьютера, поэтому на время кадра скрыта.
        var timeLines = window.GetVisualDescendants()
            .Where(v => v.GetType().Name is "DayView" or "WeekView")
            .Select(v => v.GetType().GetField("_todayTimeOverlay", Private)?.GetValue(v))
            .OfType<Canvas>().Where(c => c.IsVisible).ToList();
        foreach (var line in timeLines) line.IsVisible = false;
        window.UpdateLayout();
        var file = Path.GetTempFileName();
        try
        {
            using (var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Кадр не снят."))
                frame.Save(file);
            return Frames.Load(file);
        }
        finally
        {
            foreach (var line in timeLines) line.IsVisible = true;
            File.Delete(file);
        }
    }

    private static void Wait(Window window, Func<bool> ready)
    {
        var limit = DateTime.UtcNow.AddSeconds(15);
        while (!ready())
        {
            if (DateTime.UtcNow > limit) throw new TimeoutException("Экран не загрузил данные.");
            Settle(window, 50);
        }
    }

    private static void Settle(Window window, int milliseconds = 120)
    {
        var limit = DateTime.UtcNow.AddMilliseconds(milliseconds);
        do
        {
            Dispatcher.UIThread.RunJobs();
            if (window.IsVisible) window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(10);
        } while (DateTime.UtcNow < limit);
    }

    private static T Find<T>(Control root, string name) where T : Control => root.FindControl<T>(name)
        ?? root.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name)
        ?? throw new InvalidOperationException($"Не найден контрол {name}.");

    private static object? Field(object owner, string name) =>
        (owner.GetType().GetField(name, Private) ?? throw new MissingFieldException(owner.GetType().Name, name)).GetValue(owner);

    private static void Call(object owner, string name, params object[] arguments) =>
        owner.GetType().GetMethods(Private)
            .Single(m => m.Name == name && m.GetParameters().Length == arguments.Length).Invoke(owner, arguments);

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
