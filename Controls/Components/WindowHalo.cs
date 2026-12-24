using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace SmartBase.Controls.Components;

/// <summary>
/// Ореол — мягкое затемнение вокруг окон поверх этого окна: диалогов, окон расширений.
///
/// <b>Зачем.</b> У окон поверх главного те же полоса заголовка и подложка, что у главного, и они
/// сливались с ним: тень рисует система, в темной теме ее почти не видно. За своим краем окно
/// рисовать не может, поэтому затемнение у края окна рисует окно под ним — по месту и размеру
/// того окна. Окно под ним целиком не затемняется; линия края — системная, как у главного окна.
///
/// <b>Как.</b> Слой лежит поверх содержимого окна (главное окно — MainWindow.axaml, остальные —
/// шаблон <c>Window:not(.main)</c> в Controls.axaml) и нажатий не ловит. Он рисует тень без
/// смещения (<see cref="BoxShadow"/>) вокруг каждого видимого окна, которым владеет его окно, и
/// окон, которыми владеют они: такие окна всегда выше владельца. Внутри окна тень не рисуется — там
/// само окно. Что ушло за край этого окна, обрезается: окно, унесенное за главное, остается с одной
/// тенью системы. Слой следит за своим окном (открылось, закрылось, сдвинулось, изменило размер,
/// свернуто) и тогда перерисовывает все слои ореола: окон немного, а владелец окна узнает о его
/// перемещении только так.
/// </summary>
public sealed class WindowHalo : Control
{
    /// <summary>Размытие: как в макете — box-shadow 0 0 36px 6px. Размытие CSS 36 — гауссово с
    /// σ 18, у Avalonia (Skia) σ = 0,2887 · Blur + 0,5, отсюда 61.</summary>
    public const double Blur = 61;

    /// <summary>На сколько тень шире окна до размытия.</summary>
    public const double Spread = 6;

    public static readonly StyledProperty<Color> ColorProperty =
        AvaloniaProperty.Register<WindowHalo, Color>(nameof(Color));

    // Слой каждого окна: при любом изменении окна перерисовываются все. Ключи слабые.
    private static readonly ConditionalWeakTable<Window, WindowHalo> Layers = new();

    private Window? _window;

    static WindowHalo()
    {
        AffectsRender<WindowHalo>(ColorProperty);
        IsHitTestVisibleProperty.OverrideDefaultValue<WindowHalo>(false);
    }

    /// <summary>Цвет у края окна; дальше от края он гаснет. Ресурс <c>ColorWindowHalo</c>.</summary>
    public Color Color
    {
        get => GetValue(ColorProperty);
        set => SetValue(ColorProperty, value);
    }

    /// <summary>Где на экране начало клиентской области окна — для стенда: в окнах без системы
    /// (headless) PointToScreen места окна не знает. null — спрашивать систему.</summary>
    public static Func<Window, PixelPoint>? ForcedOrigin { get; set; }

    /// <summary>Скругление углов окон системы: Windows 11 — 8, macOS — около 10. Ореол скруглен не
    /// меньше окна, иначе у угла между окном и ореолом осталась бы светлая щель.</summary>
    public static double CornerRadius =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ? 8 : OperatingSystem.IsMacOS() ? 12 : 0;

    /// <summary>Место окна <paramref name="window"/> в координатах слоя или null, если ореола у
    /// него нет: скрыто, свернуто, без рамки системы.</summary>
    public Rect? PlaceOf(Window window)
    {
        if (!window.IsVisible || window.WindowState == WindowState.Minimized
            || window.SystemDecorations != SystemDecorations.Full) return null;
        var size = window.ClientSize;
        if (size.Width <= 0 || size.Height <= 0) return null;
        // Без продленной клиентской области (Linux) над ней еще системный заголовок — тоже окно.
        var title = 0.0;
        if (!window.IsExtendedIntoWindowDecorations && window.FrameSize is { } frame)
            title = Math.Max(0, frame.Height - size.Height - Math.Max(0, (frame.Width - size.Width) / 2));
        return new Rect(ToLayer(window, new Point(0, -title)), ToLayer(window, new Point(size.Width, size.Height)));
    }

    // Точка окна window в координатах слоя: через экран, у окон могут быть разные масштабы.
    private Point ToLayer(Window window, Point point)
    {
        if (ForcedOrigin is not { } origin || _window is not { } owner)
            return this.PointToClient(window.PointToScreen(point));
        var screen  = origin(window) + PixelPoint.FromPoint(point, window.RenderScaling);
        var inOwner = new PixelPoint(screen.X - origin(owner).X, screen.Y - origin(owner).Y).ToPoint(owner.RenderScaling);
        return owner.TranslatePoint(inOwner, this) ?? inOwner;
    }

    public override void Render(DrawingContext context)
    {
        if (_window is not { } owner || Color.A == 0) return;
        var shadow = new BoxShadows(new BoxShadow { Blur = Blur, Spread = Spread, Color = Color });
        var reach  = new Rect(Bounds.Size).Inflate(Blur + Spread);
        foreach (var window in Above(owner))
            if (PlaceOf(window) is { } place && place.Intersects(reach))
                context.DrawRectangle(null, null, new RoundedRect(place, CornerRadius), shadow);
    }

    // Окна этого окна и их окна: все они выше него.
    private static IEnumerable<Window> Above(Window owner)
    {
        foreach (var child in owner.OwnedWindows)
        {
            yield return child;
            foreach (var deeper in Above(child)) yield return deeper;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (TopLevel.GetTopLevel(this) is not Window window) return;
        _window = window;
        Layers.AddOrUpdate(window, this);
        window.Opened          += OnWindowChanged;
        window.Closed          += OnWindowChanged;
        window.PositionChanged += OnWindowChanged;
        window.ScalingChanged  += OnWindowChanged;
        window.PropertyChanged += OnWindowPropertyChanged;
        RefreshAll();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_window is not { } window) return;
        window.Opened          -= OnWindowChanged;
        window.Closed          -= OnWindowChanged;
        window.PositionChanged -= OnWindowChanged;
        window.ScalingChanged  -= OnWindowChanged;
        window.PropertyChanged -= OnWindowPropertyChanged;
        if (Layers.TryGetValue(window, out var layer) && ReferenceEquals(layer, this)) Layers.Remove(window);
        _window = null;
        RefreshAll();
    }

    private static void OnWindowChanged(object? sender, EventArgs e) => RefreshAll();

    private static void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TopLevel.ClientSizeProperty || e.Property == Window.WindowStateProperty
            || e.Property == Visual.IsVisibleProperty || e.Property == Window.IsExtendedIntoWindowDecorationsProperty
            || e.Property == Window.SystemDecorationsProperty)
            RefreshAll();
    }

    /// <summary>Перерисовать ореол всех окон.</summary>
    public static void RefreshAll()
    {
        foreach (var (_, layer) in Layers) layer.InvalidateVisual();
    }
}
