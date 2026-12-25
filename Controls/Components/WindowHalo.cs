using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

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
/// тенью системы. Слой следит за своим окном (открылось, закрывается, сдвинулось, изменило размер,
/// свернуто) и тогда перерисовывает все слои ореола: окон немного, а владелец окна узнает о его
/// перемещении только так.
///
/// <b>Только в покое.</b> Окно сдвигает система сразу, а окно под ним перерисовывается следом, на
/// кадр-другой позже; окно система еще и открывает с анимацией. Ореол, нарисованный по прежнему
/// месту, отставал бы от окна, и между краем окна и ореолом светились бы дыры. Поэтому, пока окно
/// открывается, двигается, меняет размер или закрывается, ореола у него нет — и у окон поверх него:
/// их ореол рисует оно. Когда окно простоит <see cref="Settle"/>, ореол проявляется за
/// <see cref="FadeIn"/>. Ореол остальных окон при этом не мигает.
/// </summary>
public sealed class WindowHalo : Control
{
    /// <summary>Размытие: как в макете — box-shadow 0 0 36px 6px. Размытие CSS 36 — гауссово с
    /// σ 18, у Avalonia (Skia) σ = 0,2887 · Blur + 0,5, отсюда 61.</summary>
    public const double Blur = 61;

    /// <summary>На сколько тень шире окна до размытия.</summary>
    public const double Spread = 6;

    /// <summary>Сколько окна должны простоять, чтобы ореол появился: дольше анимации открытия окна
    /// в системе (Windows 11 — около 0,2 с).</summary>
    public static TimeSpan Settle { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>За сколько ореол проявляется, когда окна успокоились.</summary>
    public static TimeSpan FadeIn { get; set; } = TimeSpan.FromMilliseconds(150);

    public static readonly StyledProperty<Color> ColorProperty =
        AvaloniaProperty.Register<WindowHalo, Color>(nameof(Color));

    // Слой каждого окна: при любом изменении окна перерисовываются все. Ключи слабые.
    private static readonly ConditionalWeakTable<Window, WindowHalo> Layers = new();

    // Покой окон: когда окно последний раз двигалось и когда после этого проявился его ореол
    // (Stopwatch; ShownAt null — ореола нет). Окна без записи не двигались — ореол весь.
    private sealed class Motion
    {
        public long  MovedAt;
        public long? ShownAt;
    }

    private static readonly ConditionalWeakTable<Window, Motion> Motions = new();
    private static DispatcherTimer? _quiet;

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

    /// <summary>Насколько проявился ореол окна <paramref name="window"/>: 0 — его нет (окно двигается
    /// или еще не простояло <see cref="Settle"/>), 1 — весь.</summary>
    public static double StrengthOf(Window window) =>
        !Motions.TryGetValue(window, out var motion) ? 1
        : motion.ShownAt is not { } shown ? 0
        : FadeIn <= TimeSpan.Zero ? 1
        : Math.Clamp(Stopwatch.GetElapsedTime(shown) / FadeIn, 0, 1);

    public override void Render(DrawingContext context)
    {
        if (_window is not { } owner || Color.A == 0) return;
        var reach  = new Rect(Bounds.Size).Inflate(Blur + Spread);
        var fading = false;
        foreach (var window in Above(owner))
        {
            var strength = StrengthOf(window);
            if (strength <= 0 || PlaceOf(window) is not { } place || !place.Intersects(reach)) continue;
            var color  = Color.FromArgb((byte)Math.Round(Color.A * strength), Color.R, Color.G, Color.B);
            var shadow = new BoxShadows(new BoxShadow { Blur = Blur, Spread = Spread, Color = color });
            context.DrawRectangle(null, null, new RoundedRect(place, CornerRadius), shadow);
            fading |= strength < 1;
        }
        // Ореол проявляется: следующий кадр — плотнее.
        if (fading) TopLevel.GetTopLevel(this)?.RequestAnimationFrame(_ => InvalidateVisual());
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
        window.Closing         += OnWindowClosing;
        window.Closed          += OnWindowChanged;
        window.PositionChanged += OnWindowChanged;
        window.ScalingChanged  += OnWindowChanged;
        window.PropertyChanged += OnWindowPropertyChanged;
        Moved(window);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_window is not { } window) return;
        window.Opened          -= OnWindowChanged;
        window.Closing         -= OnWindowClosing;
        window.Closed          -= OnWindowChanged;
        window.PositionChanged -= OnWindowChanged;
        window.ScalingChanged  -= OnWindowChanged;
        window.PropertyChanged -= OnWindowPropertyChanged;
        if (Layers.TryGetValue(window, out var layer) && ReferenceEquals(layer, this)) Layers.Remove(window);
        _window = null;
        RefreshAll();
    }

    private static void OnWindowChanged(object? sender, EventArgs e)
    {
        if (sender is Window window) Moved(window);
    }

    // Окно закрывается — ореол убирается сразу, до анимации закрытия; если закрытие отменят,
    // он вернется, как после сдвига.
    private static void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (sender is Window window) Moved(window);
    }

    private static void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if ((e.Property == TopLevel.ClientSizeProperty || e.Property == Window.WindowStateProperty
            || e.Property == Visual.IsVisibleProperty || e.Property == Window.IsExtendedIntoWindowDecorationsProperty
            || e.Property == Window.SystemDecorationsProperty)
            && sender is Window window)
            Moved(window);
    }

    /// <summary>Окно открылось, сдвинулось, изменилось или закрывается: убрать ореол его и окон поверх
    /// него (их ореол рисует оно) и вернуть, когда они простоят <see cref="Settle"/>.</summary>
    private static void Moved(Window window)
    {
        var now = Stopwatch.GetTimestamp();
        foreach (var moved in Above(window).Prepend(window))
        {
            var motion = Motions.GetOrCreateValue(moved);
            motion.MovedAt = now;
            motion.ShownAt = null;
        }
        RefreshAll();
        Wake(Settle);
    }

    private static void Wake(TimeSpan after)
    {
        if (_quiet is null)
        {
            _quiet = new DispatcherTimer();
            _quiet.Tick += (_, _) => Quiet();
        }
        _quiet.Stop();
        _quiet.Interval = after > TimeSpan.Zero ? after : TimeSpan.FromMilliseconds(1);
        _quiet.Start();
    }

    // Окна, простоявшие Settle, получают ореол; кто двигался позже — ждет своего срока.
    private static void Quiet()
    {
        _quiet?.Stop();
        var now  = Stopwatch.GetTimestamp();
        var next = TimeSpan.MaxValue;
        foreach (var (_, motion) in Motions)
        {
            if (motion.ShownAt is not null) continue;
            var left = Settle - Stopwatch.GetElapsedTime(motion.MovedAt, now);
            if (left <= TimeSpan.Zero) motion.ShownAt = now;
            else if (left < next) next = left;
        }
        RefreshAll();
        if (next != TimeSpan.MaxValue) Wake(next);
    }

    /// <summary>Перерисовать ореол всех окон.</summary>
    public static void RefreshAll()
    {
        foreach (var (_, layer) in Layers) layer.InvalidateVisual();
    }
}
