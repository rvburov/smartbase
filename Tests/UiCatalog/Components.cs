using System.Collections.ObjectModel;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using CommunityToolkit.Mvvm.Input;
using SmartBase.Controls.Components;
using SmartBase.Controls.Widgets;
using SmartBase.Utils;

namespace SmartBase.Tests.UiCatalog;

public static class Components
{
    public static void Capture(CatalogCapture capture)
    {
        const string styles = "Assets/Styles/Controls.axaml";
        // У AppButton команда участвует в IsEnabled. Пример получает доступную
        // команду без действия, как рабочий контрол получает ее из модели.
        capture.Control(new AppButton { Text = "Создать", Command = new RelayCommand(() => { }) }, "app-button", "AppButton", "Controls/Widgets/AppButton.axaml");
        capture.Control(new AppButton { Text = "Создать", IsAccent = true, Command = new RelayCommand(() => { }) }, "app-button-accent", "AppButton: акцент", "Controls/Widgets/AppButton.axaml");
        capture.Control(new AppButton { Text = "Удалить", IsDanger = true, Command = new RelayCommand(() => { }) }, "app-button-danger", "AppButton: удаление", "Controls/Widgets/AppButton.axaml");
        capture.Control(new Button { Content = "Сохранить", Classes = { "dialog", "auto" } }, "dialog-button", "Button.dialog.auto", styles);
        capture.Control(new TextBox { Text = "Название коллекции", Width = SettingRows.PickerWidth }, "text-box", "TextBox", styles);
        capture.Control(new ComboBox { ItemsSource = new[] { "Таблица", "Карточки" }, SelectedIndex = 0, Width = SettingRows.PickerWidth }, "combo-box", "ComboBox", styles);
        capture.Control(new CheckBox { Content = "Показывать в календаре", IsChecked = true }, "checkbox-on", "CheckBox: отмечен", "Controls/Widgets/AppCheckBox.axaml");
        capture.Control(new CheckBox { Content = "Показывать в календаре", IsChecked = false }, "checkbox-off", "CheckBox: снят", "Controls/Widgets/AppCheckBox.axaml");
        capture.Control(SettingRows.Toggle(true), "toggle-on", "Переключатель: включен", "Controls/Widgets/SettingRows.cs");
        capture.Control(SettingRows.Toggle(false), "toggle-off", "Переключатель: выключен", "Controls/Widgets/SettingRows.cs");
        capture.Control(new SearchInput { Text = "Корпус", Width = SettingRows.PickerWidth }, "search-input", "SearchInput", "Controls/Widgets/SearchInput.axaml");
        capture.Control(new DateField { Date = new DateTime(2026, 12, 3), Width = 180 }, "date-field", "DateField", "Controls/Widgets/DateField.axaml");
        capture.Control(new TimeField { Time = TimeSpan.FromHours(9), Width = 120 }, "time-field", "TimeField", "Controls/Widgets/TimeField.axaml");
        capture.Control(new Selector { Items = new ObservableCollection<SelectorItem> { new("Таблица"), new("Карточки") } }, "selector", "Selector", "Controls/Widgets/Selector.axaml");
        capture.Control(new NoticeBanner { Message = "Введите название коллекции.", Width = 480 }, "notice-error", "NoticeBanner: ошибка", "Controls/Widgets/NoticeBanner.axaml");
        capture.Control(new NoticeBanner { Kind = NoticeBanner.BannerKind.Info, Message = "Изменение применяется к выбранным записям.", Width = 480 }, "notice-info", "NoticeBanner: сведение", "Controls/Widgets/NoticeBanner.axaml");
        var progress = new ProgressIndicator { Width = 480 };
        progress.SetProgress(.42, "Обработка записей");
        capture.Control(progress, "progress-indicator", "ProgressIndicator", "Controls/Components/ProgressIndicator.axaml");
        capture.Control(new TextBox { Text = "Название коллекции", Width = SettingRows.PickerWidth }, "state-input-normal", "TextBox: обычное состояние", styles, "states");
        capture.Control(new TextBox { Text = "Название коллекции", Width = SettingRows.PickerWidth }, "state-input-focus", "TextBox: фокус", styles, "states", state: (_, control) => control.Focus());
        capture.Control(new TextBox { Text = "Название коллекции", Width = SettingRows.PickerWidth, IsEnabled = false }, "state-input-disabled", "TextBox: недоступен", styles, "states");
        capture.Control(new Button { Content = "Сохранить", Classes = { "dialog", "auto" } }, "state-button-hover", "Button.dialog: наведение", styles, "states", state: (window, control) => window.MouseMove(control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value));
        capture.Control(new Button { Content = "Сохранить", Classes = { "dialog", "auto" } }, "state-button-pressed", "Button.dialog: нажатие", styles, "states", state: (window, control) =>
        {
            var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
            window.MouseMove(point);
            window.MouseDown(point, MouseButton.Left);
        });
        capture.Control(new AppButton { Text = "Создать", IsAccent = true, IsEnabled = false }, "state-button-disabled", "AppButton: недоступен", "Controls/Widgets/AppButton.axaml", "states");
        Palette(capture);
        Typography(capture);
        Icons(capture);
    }

    private static void Palette(CatalogCapture capture)
    {
        var root = FindRoot();
        var document = XDocument.Load(Path.Combine(root, "Assets/Styles/Colors.axaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        // Цвета лежат в двух словарях: показываем тот, в чьей теме снимается каталог.
        var theme = document.Descendants().Single(element => element.Name.LocalName == "ResourceDictionary"
            && (string?)element.Attribute(x + "Key") == (AppTheme.IsDark ? "Dark" : "Default"));
        var colors = theme.Descendants().Where(element => element.Name.LocalName == "Color" && (string?)element.Attribute(x + "Key") is string name && name.StartsWith("Color", StringComparison.Ordinal)).ToList();
        var grid = new Grid { Width = 900, ColumnDefinitions = new ColumnDefinitions("*,*") };
        for (var index = 0; index < colors.Count; index++)
        {
            if (index % 2 == 0) grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var name = (string)colors[index].Attribute(x + "Key")!;
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 4, 16, 4) };
            line.Children.Add(new Border { Background = new SolidColorBrush(Color.Parse(colors[index].Value)), Width = 42, Height = 24 });
            line.Children.Add(new TextBlock { Text = name + "   " + colors[index].Value, VerticalAlignment = VerticalAlignment.Center });
            Grid.SetColumn(line, index % 2); Grid.SetRow(line, index / 2); grid.Children.Add(line);
        }
        capture.Control(grid, "resource-colors", "Цвета из ресурсов приложения", "Assets/Styles/Colors.axaml", note: "Образцы используют значения исходного словаря; сетка служит только каталогом ресурсов.");
    }

    private static void Typography(CatalogCapture capture)
    {
        const string source = "Assets/Styles/Typography.axaml";
        var document = XDocument.Load(Path.Combine(FindRoot(), source));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var items = document.Descendants().Where(element =>
            (string?)element.Attribute(x + "Key") is string key
            && (key.StartsWith("FontSize", StringComparison.Ordinal)
                || key.StartsWith("FontWeight", StringComparison.Ordinal)
                || key.StartsWith("FontFamily", StringComparison.Ordinal))).ToList();
        var grid = new Grid { Width = 900, ColumnDefinitions = new ColumnDefinitions("300,*") };
        var baseFamily = Resource<FontFamily>("FontFamilyBase");
        var baseSize = Resource<double>("FontSizeBase");
        var baseWeight = Resource<FontWeight>("FontWeightNormal");
        for (var index = 0; index < items.Count; index++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var key = (string)items[index].Attribute(x + "Key")!;
            var sample = new TextBlock
            {
                Text = "Аа Бб Вв · SmartBase · 0123456789",
                FontFamily = baseFamily,
                FontSize = baseSize,
                FontWeight = baseWeight,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 8),
            };
            string value;
            if (key.StartsWith("FontSize", StringComparison.Ordinal))
            {
                sample.FontSize = Resource<double>(key);
                value = sample.FontSize.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (key == "FontSizeMono") sample.FontFamily = Resource<FontFamily>("FontFamilyMono");
            }
            else if (key.StartsWith("FontWeight", StringComparison.Ordinal))
            {
                sample.FontWeight = Resource<FontWeight>(key);
                value = sample.FontWeight.ToString();
            }
            else
            {
                sample.FontFamily = Resource<FontFamily>(key);
                value = sample.FontFamily.ToString();
            }
            var label = new TextBlock
            {
                Text = key + " · " + value,
                TextWrapping = TextWrapping.Wrap,
                Foreground = Resource<IBrush>("BrushSecondaryText"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 8, 16, 8),
            };
            Grid.SetRow(label, index);
            Grid.SetRow(sample, index);
            Grid.SetColumn(sample, 1);
            grid.Children.Add(label);
            grid.Children.Add(sample);
        }
        capture.Control(grid, "resource-typography", "Типографика из ресурсов приложения", source,
            note: "Семейства, размеры и насыщенность взяты из загруженных ресурсов Typography.axaml. Строки образцов служат только каталогом ресурсов.");
    }

    private static void Icons(CatalogCapture capture)
    {
        const string source = "Assets/Styles/Icons.axaml";
        var document = XDocument.Load(Path.Combine(FindRoot(), source));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var keys = document.Descendants().Where(element => element.Name.LocalName.EndsWith("Geometry", StringComparison.Ordinal))
            .Select(element => (string?)element.Attribute(x + "Key")).OfType<string>().ToArray();
        var size = Resource<double>("IconSizeMedium");
        var stroke = Resource<double>("IconStrokeMedium");
        var brush = Resource<IBrush>("BrushPrimaryText");
        var page = 0;
        foreach (var group in keys.Chunk(60))
        {
            page++;
            var grid = new Grid { Width = 900, ColumnDefinitions = new ColumnDefinitions("*,*,*") };
            for (var index = 0; index < group.Length; index++)
            {
                if (index % 3 == 0) grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                var canvas = new Canvas { Width = 24, Height = 24 };
                canvas.Children.Add(new Avalonia.Controls.Shapes.Path
                {
                    Data = Resource<Geometry>(group[index]),
                    Stroke = brush,
                    StrokeThickness = stroke,
                    StrokeLineCap = PenLineCap.Round,
                    StrokeJoin = PenLineJoin.Round,
                });
                var line = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 10,
                    Margin = new Thickness(0, 7, 14, 7),
                };
                line.Children.Add(new Viewbox { Width = size, Height = size, Child = canvas });
                line.Children.Add(new TextBlock
                {
                    Text = group[index],
                    FontSize = Resource<double>("FontSizeSmall"),
                    VerticalAlignment = VerticalAlignment.Center,
                });
                Grid.SetColumn(line, index % 3);
                Grid.SetRow(line, index / 3);
                grid.Children.Add(line);
            }
            capture.Control(grid, "resource-icons-" + page, "Геометрии иконок · " + page, source,
                note: "Все Geometry получены из загруженного Icons.axaml. Для сравнения используется штатная сетка 24 × 24 с IconSizeMedium, IconStrokeMedium и BrushPrimaryText; сетка образцов служит только каталогом ресурсов.");
        }
    }

    private static T Resource<T>(string key) =>
        Application.Current!.TryFindResource(key, out var value) && value is T resource
            ? resource
            : throw new InvalidOperationException("Не найден исходный ресурс " + key + " типа " + typeof(T).Name + ".");

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(Directory.GetCurrentDirectory()); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "SmartBase.csproj"))) return directory.FullName;
        throw new DirectoryNotFoundException();
    }
}
