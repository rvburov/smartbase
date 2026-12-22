using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using SmartBase.Controls.Behaviors;
using SmartBase.Controls.Components;
using SmartBase.Core.Models;
using SmartBase.Utils;

namespace SmartBase.Views.ConstructorDb;

/// <summary>
/// Окно «Свойства в списке» / «Свойства на карточке» у кнопки навбара: название отмечено всегда,
/// остальные свойства — галочками в порядке столбцов таблицы, не больше предела из настроек.
/// Правка видна сразу: вид перечитывает окно записей, а выбор пишется в базу следом. «Сбросить» —
/// стандарт, статус и дата. Свойств у широкой коллекции тысячи, поэтому строки списка создаются
/// только для видимой части.
/// </summary>
internal sealed class ViewPropertiesFlyout
{
    private readonly ConstructorListView _view;
    private readonly List<Option> _options = [];
    private TextBlock? _count;
    private TextBlock? _hint;

    public ViewPropertiesFlyout(ConstructorListView view) => _view = view;

    public void ShowAt(Control anchor)
    {
        if (_view.PickerState() is not { } state) return;
        var flyout = PopupPlate.Filter();
        flyout.Content = WindowZoom.WrapPopupContent(Build(anchor, state));
        TransientPopups.Track(flyout);
        flyout.ShowAt(anchor);
    }

    private sealed class Option(string key, string name, Geometry? icon, IBrush? iconBrush, Action<Option, bool> toggled)
        : ObservableObject
    {
        public string Key { get; } = key;
        public string Name { get; } = name;
        public Geometry? Icon { get; } = icon;
        public IBrush? IconBrush { get; } = iconBrush;

        private bool _isEnabled = true;
        public bool IsEnabled
        {
            get => _isEnabled;
            private set => SetProperty(ref _isEnabled, value);
        }

        private bool _isChecked;
        public bool IsChecked
        {
            get => _isChecked;
            set
            {
                if (_isChecked != value) toggled(this, value);
            }
        }

        // Состояние из вида, а не щелчок человека.
        public void Show(bool on, bool enabled)
        {
            IsEnabled = enabled;
            if (_isChecked == on) return;
            _isChecked = on;
            OnPropertyChanged(nameof(IsChecked));
        }

        // Вид не принял щелчок: галочка возвращается, но уже после текущего обработчика.
        public void Revert() => Avalonia.Threading.Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(IsChecked)));
    }

    private Control Build(Control host, (IReadOnlyList<DbField> Options, IReadOnlyList<string> Shown, int Limit, string Title, string TitleLabel) state)
    {
        var secondary = AppTheme.Brush("BrushSecondaryText");
        var fontBase = (double)(host.FindResource("FontSizeBase") ?? 12d);
        var fontSmall = (double)(host.FindResource("FontSizeSmall") ?? 10d);
        var radius = (CornerRadius)(host.FindResource("RadiusBase") ?? new CornerRadius(6));

        foreach (var field in state.Options)
        {
            var iconKey = FieldTypeIcons.KeyForType(field.FieldType);
            _options.Add(new Option(field.Id!.Value.ToString(), field.Name, FieldTypeIcons.ForType(field.FieldType),
                iconKey is null ? null : AppTheme.Brush(FieldTypeIcons.BrushKey(iconKey)), Toggled));
        }

        var panel = new StackPanel
        {
            Width   = (double)(host.FindResource("PopupContentWidth") ?? 240d),
            Margin  = new Thickness(12),
            Spacing = 8,
            Cursor  = new Cursor(StandardCursorType.Arrow),
        };

        _count = new TextBlock { Foreground = secondary, FontSize = fontBase, VerticalAlignment = VerticalAlignment.Center };
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        head.Children.Add(new TextBlock
        {
            Text = state.Title, FontWeight = FontWeight.Bold, FontSize = fontBase,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
        });
        Grid.SetColumn(_count, 1);
        head.Children.Add(_count);
        panel.Children.Add(head);

        // Название: показано всегда, снять нельзя.
        var title = new CheckBox { IsChecked = true, IsEnabled = false, FontSize = fontBase };
        title.Content = Row(FieldTypeIcons.ForType("text"), AppTheme.Brush(FieldTypeIcons.BrushKey("IconFieldText")),
            state.TitleLabel, "всегда", secondary, fontSmall);

        var list = new ItemsControl
        {
            ItemsSource = _options,
            ItemsPanel  = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
            ItemTemplate = new FuncDataTemplate<Option>((_, _) =>
            {
                var box = new CheckBox { FontSize = fontBase, Cursor = new Cursor(StandardCursorType.Hand) };
                box.Bind(ToggleButtonChecked, new Binding(nameof(Option.IsChecked)) { Mode = BindingMode.TwoWay });
                box.Bind(InputElement.IsEnabledProperty, new Binding(nameof(Option.IsEnabled)));
                box.DataContextChanged += (_, _) =>
                {
                    if (box.DataContext is Option option)
                        box.Content = Row(option.Icon, option.IconBrush, option.Name, null, secondary, fontSmall);
                };
                return box;
            }),
        };
        var scroll = new ScrollViewer { Content = list, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var card = new Border
        {
            Background   = AppTheme.Brush("BrushBg"),
            BorderBrush  = AppTheme.Brush("BrushSeparator"),
            CornerRadius = radius,
            Padding      = new Thickness(8, 6),
            ClipToBounds = true,
            Child        = new DockPanel { Children = { title, scroll } },
        };
        DockPanel.SetDock(title, Dock.Top);
        card.Bind(Border.BorderThicknessProperty, card.GetResourceObservable("BorderLine"));
        card.MaxHeight = (double)(host.FindResource("PopupListHeight") ?? 232d);
        panel.Children.Add(card);

        _hint = new TextBlock { Foreground = secondary, FontSize = fontBase, VerticalAlignment = VerticalAlignment.Center };
        var reset = new Button { Content = "Сбросить", Padding = new Thickness(10, 4), FontSize = fontBase };
        reset.Click += (_, _) =>
        {
            _view.ResetProperties();
            Refresh();
        };
        var foot = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        foot.Children.Add(_hint);
        Grid.SetColumn(reset, 1);
        foot.Children.Add(reset);
        panel.Children.Add(foot);

        Refresh();
        return panel;
    }

    private static readonly AvaloniaProperty ToggleButtonChecked = Avalonia.Controls.Primitives.ToggleButton.IsCheckedProperty;

    private static Control Row(Geometry? icon, IBrush? brush, string name, string? note, IBrush secondary, double small)
    {
        var row = new DockPanel { LastChildFill = true };
        if (icon is not null)
        {
            var view = MenuIcons.StrokeIcon(icon, brush ?? secondary);
            view.Width = view.Height = 16;
            view.Margin = new Thickness(0, 0, 8, 0);
            DockPanel.SetDock(view, Dock.Left);
            row.Children.Add(view);
        }
        if (note is not null)
        {
            var noteText = new TextBlock { Text = note, Foreground = secondary, FontSize = small, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
            DockPanel.SetDock(noteText, Dock.Right);
            row.Children.Add(noteText);
        }
        row.Children.Add(new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    private void Toggled(Option option, bool on)
    {
        if (!_view.ToggleProperty(option.Key, on)) option.Revert();
        Refresh();
    }

    // Галочки, доступность и счетчик — по тому, что вид показывает сейчас.
    private void Refresh()
    {
        if (_view.PickerState() is not { } state) return;
        var shown = state.Shown.ToHashSet();
        var full = shown.Count >= state.Limit;
        foreach (var option in _options)
        {
            var on = shown.Contains(option.Key);
            option.Show(on, on || !full);
        }
        if (_count is not null) _count.Text = $"{shown.Count} из {state.Limit}";
        if (_hint is not null) _hint.Text = $"Можно выбрать до {state.Limit}";
    }
}
