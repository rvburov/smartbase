using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace SmartBase.Controls.Components;

/// <summary>
/// Полоса заголовка окон, кроме главного: диалогов, окон расширений, установщика. Вид — как у
/// полосы главного окна (<see cref="AppTitleBar"/>): высота 40, подложка <c>BrushPaneBed</c>,
/// значок программы и название окна слева. Полоса — часть шаблона окна (стиль
/// <c>Window:not(.main)</c> в Controls.axaml), показывает и раскладывает ее
/// <see cref="Behaviors.WindowChrome"/>. Пустое место двигает окно, двойной щелчок разворачивает
/// окно, которое можно растягивать.
/// </summary>
public partial class WindowTitleBar : UserControl
{
    // Отступы как у полосы главного окна: значок от края окна, в macOS — после светофора;
    // справа — место под кнопки окна Windows и зазор.
    private const double StartInset    = 12;
    private const double MacStartInset = 80;
    private const double EndInset      = 8;

    private TitleBarChrome _chrome;
    private double _captionButtonsWidth = AppTitleBar.DefaultCaptionButtonsWidth;
    private double _iconScaling;
    private Window? _window;
    private IDisposable? _title;

    public WindowTitleBar()
    {
        InitializeComponent();
        PointerPressed += OnBarPressed;
        ApplyChrome();
    }

    /// <summary>Чьи кнопки окна на полосе. None — полосы нет: заголовок рисует система.</summary>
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

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _window = TopLevel.GetTopLevel(this) as Window;
        if (_window is not null)
        {
            // Название окна меняется и после открытия (окно записи, прогресс).
            _title = TitleText.Bind(TextBlock.TextProperty, _window.GetObservable(Window.TitleProperty));
            _window.ScalingChanged += OnScalingChanged;
        }
        UpdateIcon();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_window is not null) _window.ScalingChanged -= OnScalingChanged;
        _title?.Dispose();
        _title = null;
        _window = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnScalingChanged(object? sender, EventArgs e) => UpdateIcon();

    private void ApplyChrome()
    {
        IsVisible = _chrome != TitleBarChrome.None;
        StartPart.Margin = new Thickness(_chrome == TitleBarChrome.Mac ? MacStartInset : StartInset, 0,
            EndInset + (_chrome == TitleBarChrome.Windows ? _captionButtonsWidth : 0), 0);
    }

    // Значок — кадр icon.ico по плотности экрана, как у полосы главного окна.
    private void UpdateIcon()
    {
        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        if (AppIcon.Source is not null && Math.Abs(scaling - _iconScaling) < 0.01) return;
        _iconScaling = scaling;
        AppIcon.Source = AppTitleBar.IconFrame((int)Math.Ceiling(16 * scaling));
    }

    // Пустое место полосы — как системный заголовок: тянут — окно едет, двойной щелчок —
    // развернуть или вернуть окно, которое можно растягивать.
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
