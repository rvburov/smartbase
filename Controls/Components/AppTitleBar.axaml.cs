using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SmartBase.Utils;

namespace SmartBase.Controls.Components;

/// <summary>Чьи кнопки окна стоят на полосе заголовка.</summary>
public enum TitleBarChrome
{
    /// <summary>Клиентская область не продлена (Linux, стенды): заголовок рисует система, у
    /// полосы нет ни значка с названием, ни места под кнопки, окно ею не двигают.</summary>
    None,
    /// <summary>Windows: три кнопки окна справа, их рисует Avalonia поверх полосы.</summary>
    Windows,
    /// <summary>macOS: светофор слева, его рисует система.</summary>
    Mac,
}

/// <summary>
/// Полоса заголовка главного окна (вместо системного заголовка, ExtendClientAreaToDecorationsHint):
/// значок и название программы, поле поиска по данным по центру окна, справа тема и масштаб
/// интерфейса. Пустое место полосы двигает окно, двойной щелчок разворачивает его. Полоса не
/// масштабируется вместе с интерфейсом, как и системный заголовок. Вид — в макете
/// (mockup/js/titlebar.js), подробно — docs/developer/features/data-search.md.
/// </summary>
public partial class AppTitleBar : UserControl
{
    // Место под кнопки окна Windows, пока их ширина не измерена: 3 × 46 и зазор 2.
    public const double DefaultCaptionButtonsWidth = 140;
    // Отступ значка от края окна; в macOS — после светофора.
    private const double StartInset    = 12;
    private const double MacStartInset = 80;
    private const double EndInset      = 8;

    private TitleBarChrome _chrome;
    private double _captionButtonsWidth = DefaultCaptionButtonsWidth;
    private double _iconScaling;

    /// <summary>Поле поиска получило фокус или его нажали: под ним раскрывается список найденного.</summary>
    public event EventHandler? SearchRequested;

    /// <summary>Поле поиска или место кнопок окна сдвинулось: вырезы затемнения (<see cref="Uncovered"/>) — другие.</summary>
    public event EventHandler? UncoveredChanged;

    public AppTitleBar()
    {
        InitializeComponent();
        PointerPressed += OnBarPressed;
        // Курсор в поле (щелчок, Tab, Ctrl+Shift+F) открывает список; щелчок по полю, в котором
        // курсор уже стоит, а список закрыт, — тоже.
        SearchBox.GotFocus += (_, _) => { UpdateSearchKeys(); SearchRequested?.Invoke(this, EventArgs.Empty); };
        SearchBox.LostFocus += (_, _) => UpdateSearchKeys();
        SearchBox.AddHandler(PointerPressedEvent, (_, _) =>
        {
            if (SearchBox.IsFocused) SearchRequested?.Invoke(this, EventArgs.Empty);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        SearchBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == BoundsProperty) UncoveredChanged?.Invoke(this, EventArgs.Empty);
        };
        ApplyChrome();
    }

    /// <summary>Поле поиска: в нем набирают запрос, список найденного — под ним (DataSearchPanel).</summary>
    public TextBox Search => SearchBox;

    /// <summary>Чьи кнопки окна на полосе: от этого место под них, значок с названием и
    /// перетаскивание окна.</summary>
    public TitleBarChrome Chrome
    {
        get => _chrome;
        set
        {
            if (_chrome == value) return;
            _chrome = value;
            ApplyChrome();
        }
    }

    /// <summary>Ширина кнопок окна Windows (измеряется на открытом окне).</summary>
    public double CaptionButtonsWidth
    {
        get => _captionButtonsWidth;
        set
        {
            if (Math.Abs(_captionButtonsWidth - value) < 0.5 || value <= 0) return;
            _captionButtonsWidth = value;
            ApplyChrome();
        }
    }

    /// <summary>
    /// Что на полосе остается ярким, пока открыт поиск и окно затемнено (MainWindow, SearchScrim):
    /// поле поиска со своим скруглением и место кнопок окна — в Windows справа, в macOS светофор
    /// слева. Кнопки окна рисует система поверх полосы, затемнение их не накрывает и нажатия к ним
    /// пропускает. Прямоугольники — в координатах <paramref name="relativeTo"/>.
    /// </summary>
    public IReadOnlyList<ScrimCutout> Uncovered(Visual relativeTo)
    {
        var cutouts = new List<ScrimCutout>(2);
        if (SearchBox.IsEffectivelyVisible && SearchBox.TransformToVisual(relativeTo) is { } field)
            cutouts.Add(new(new Rect(SearchBox.Bounds.Size).TransformToAABB(field), SearchBox.CornerRadius.TopLeft));
        var caption = _chrome switch
        {
            TitleBarChrome.Windows => new Rect(Math.Max(0, Bounds.Width - _captionButtonsWidth), 0, Math.Min(_captionButtonsWidth, Bounds.Width), Bounds.Height),
            TitleBarChrome.Mac     => new Rect(0, 0, MacStartInset, Bounds.Height),
            _                      => default,
        };
        if (caption.Width > 0 && this.TransformToVisual(relativeTo) is { } bar)
            cutouts.Add(new(caption.TransformToAABB(bar), 0));
        return cutouts;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty) UncoveredChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AppTheme.Changed         += UpdateLabels;
        Scaling.ScaleChanged     += OnScaleChanged;
        ShortcutSettings.Changed += UpdateLabels;
        if (TopLevel.GetTopLevel(this) is { } top) top.ScalingChanged += OnScalingChanged;
        UpdateIcon();
        UpdateLabels();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        AppTheme.Changed         -= UpdateLabels;
        Scaling.ScaleChanged     -= OnScaleChanged;
        ShortcutSettings.Changed -= UpdateLabels;
        if (TopLevel.GetTopLevel(this) is { } top) top.ScalingChanged -= OnScalingChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnScaleChanged(double _) => UpdateLabels();
    private void OnScalingChanged(object? sender, EventArgs e) => UpdateIcon();

    private void ApplyChrome()
    {
        // Значок и название — только когда системного заголовка нет: иначе их показывает система.
        StartPart.IsVisible = _chrome != TitleBarChrome.None;
        StartPart.Margin = new Thickness(_chrome == TitleBarChrome.Mac ? MacStartInset : StartInset, 0, 0, 0);
        EndPart.Margin = new Thickness(0, 0, EndInset + (_chrome == TitleBarChrome.Windows ? _captionButtonsWidth : 0), 0);
        // Черта после «+» отделяет масштаб от кнопок окна — они справа только в Windows.
        CaptionRule.IsVisible = _chrome == TitleBarChrome.Windows;
        UncoveredChanged?.Invoke(this, EventArgs.Empty);
    }

    // Подписи и состояние кнопок: тема, масштаб, клавиши (их можно переназначить в настройках).
    private void UpdateLabels()
    {
        static string Keys(string id) => ShortcutSettings.PrimaryGesture(id)?.Display() is { Length: > 0 } keys ? $" ({keys})" : "";

        SearchKeys.Text = ShortcutSettings.PrimaryGesture("app.dataSearch")?.Display() ?? "";
        UpdateSearchKeys();

        var dark = AppTheme.IsDark;
        if (this.TryFindResource(dark ? "IconMoon" : "IconSun", out var icon) && icon is Geometry geometry) ThemeIcon.Data = geometry;
        ToolTip.SetTip(ThemeButton, dark ? "Включить светлую тему" : "Включить темную тему");

        var scale = Scaling.Current;
        ZoomValue.Text = $"{Math.Round(scale * 100)}\u00a0%";
        ZoomOutButton.IsEnabled = scale > AppSettings.ScaleMin + 0.001;
        ZoomInButton.IsEnabled  = scale < AppSettings.ScaleMax - 0.001;
        ToolTip.SetTip(ZoomOutButton,   "Уменьшить масштаб" + Keys("app.zoomOut"));
        ToolTip.SetTip(ZoomInButton,    "Увеличить масштаб" + Keys("app.zoomIn"));
        ToolTip.SetTip(ZoomValueButton, "Вернуть 100\u00a0%" + Keys("app.zoomReset"));
    }

    // Подсказка клавиш в поле — только пока в нем нет курсора: дальше там набирают запрос.
    private void UpdateSearchKeys() => SearchKeys.IsVisible = !SearchBox.IsFocused && SearchKeys.Text is { Length: > 0 };

    // Значок программы — кадр Assets/Branding/icon.ico по плотности экрана: 16 точек на обычном,
    // 32 — на плотном, как у системного заголовка. Кадры в файле — PNG.
    private void UpdateIcon()
    {
        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        if (AppIcon.Source is not null && Math.Abs(scaling - _iconScaling) < 0.01) return;
        _iconScaling = scaling;
        AppIcon.Source = IconFrame((int)Math.Ceiling(16 * scaling));
    }

    // Им же берет значок полоса заголовка остальных окон (WindowTitleBar).
    internal static Bitmap? IconFrame(int size)
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://SmartBase/Assets/Branding/icon.ico"));
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            var data  = memory.ToArray();
            var count = BitConverter.ToUInt16(data, 4);
            (int Size, int Offset, int Length)? best = null;
            for (var i = 0; i < count; i++)
            {
                var entry  = 6 + 16 * i;
                var width  = data[entry] == 0 ? 256 : data[entry];
                var length = BitConverter.ToInt32(data, entry + 8);
                var offset = BitConverter.ToInt32(data, entry + 12);
                // Нужный кадр — наименьший не меньше нужного, иначе самый крупный.
                if (best is not { } b || width >= size && (b.Size < size || width < b.Size) || b.Size < size && width > b.Size)
                    best = (width, offset, length);
            }
            if (best is not { } frame) return null;
            using var image = new MemoryStream(data, frame.Offset, frame.Length);
            return new Bitmap(image);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    // ── Действия ─────────────────────────────────────────────────────────────

    private void OnThemeClick(object? sender, RoutedEventArgs e)  => AppTheme.Set(!AppTheme.IsDark);
    private void OnZoomOutClick(object? sender, RoutedEventArgs e) => Scaling.ZoomOut();
    private void OnZoomInClick(object? sender, RoutedEventArgs e)  => Scaling.ZoomIn();
    private void OnZoomResetClick(object? sender, RoutedEventArgs e) => Scaling.SetScale(AppSettings.ScaleDefault);

    // Пустое место полосы — как системный заголовок: тянут — окно едет, двойной щелчок —
    // развернуть или вернуть. Кнопки нажатие забирают себе и сюда его не пускают.
    private void OnBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_chrome == TitleBarChrome.None || TopLevel.GetTopLevel(this) is not Window window) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        if (e.ClickCount == 2)
        {
            if (window.CanResize)
                window.WindowState = window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            return;
        }
        window.BeginMoveDrag(e);
    }
}

/// <summary>
/// Раскладка полосы заголовка в три части: середина (поле поиска) всегда по центру окна, края
/// одной ширины — по более широкому из них. Ширина середины — от <see cref="MinCenterWidth"/> до
/// <see cref="MaxCenterWidth"/>; если окно так узко, что середина по центру не помещается, она
/// встает в свободное место между краями.
/// </summary>
public sealed class TitleBarLayout : Panel
{
    public static readonly StyledProperty<double> MinCenterWidthProperty =
        AvaloniaProperty.Register<TitleBarLayout, double>(nameof(MinCenterWidth), 160);

    public static readonly StyledProperty<double> MaxCenterWidthProperty =
        AvaloniaProperty.Register<TitleBarLayout, double>(nameof(MaxCenterWidth), 440);

    static TitleBarLayout() => AffectsMeasure<TitleBarLayout>(MinCenterWidthProperty, MaxCenterWidthProperty);

    public double MinCenterWidth
    {
        get => GetValue(MinCenterWidthProperty);
        set => SetValue(MinCenterWidthProperty, value);
    }

    public double MaxCenterWidth
    {
        get => GetValue(MaxCenterWidthProperty);
        set => SetValue(MaxCenterWidthProperty, value);
    }

    private (Control? Start, Control? Center, Control? End) Parts() =>
        (Children.Count > 0 ? Children[0] : null, Children.Count > 1 ? Children[1] : null, Children.Count > 2 ? Children[2] : null);

    protected override Size MeasureOverride(Size availableSize)
    {
        var (start, center, end) = Parts();
        var free = new Size(double.PositiveInfinity, availableSize.Height);
        start?.Measure(free);
        end?.Measure(free);
        var startW = start is { IsVisible: true } ? start.DesiredSize.Width : 0;
        var endW   = end   is { IsVisible: true } ? end.DesiredSize.Width   : 0;
        var width  = double.IsInfinity(availableSize.Width) ? startW + endW + MaxCenterWidth : availableSize.Width;
        var (_, centerW) = CenterSlot(width, startW, endW);
        center?.Measure(new Size(centerW, availableSize.Height));
        var height = Math.Max(Math.Max(start?.DesiredSize.Height ?? 0, end?.DesiredSize.Height ?? 0), center?.DesiredSize.Height ?? 0);
        return new Size(width, double.IsInfinity(availableSize.Height) ? height : availableSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (start, center, end) = Parts();
        var startW = start is { IsVisible: true } ? start.DesiredSize.Width : 0;
        var endW   = end   is { IsVisible: true } ? end.DesiredSize.Width   : 0;
        var (x, centerW) = CenterSlot(finalSize.Width, startW, endW);
        var h = finalSize.Height;
        start?.Arrange(new Rect(0, 0, Math.Max(0, Math.Min(startW, x)), h));
        center?.Arrange(new Rect(x, 0, centerW, h));
        end?.Arrange(new Rect(Math.Max(0, finalSize.Width - endW), 0, endW, h));
        return finalSize;
    }

    private (double X, double Width) CenterSlot(double width, double startW, double endW)
    {
        var side = Math.Max(startW, endW);
        var symmetric = Math.Min(MaxCenterWidth, width - 2 * side);
        if (symmetric >= MinCenterWidth) return ((width - symmetric) / 2, symmetric);
        var free = Math.Max(0, width - startW - endW);
        var w = Math.Min(MaxCenterWidth, free);
        return (startW + (free - w) / 2, w);
    }
}
