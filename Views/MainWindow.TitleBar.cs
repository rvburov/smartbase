using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.VisualTree;
using SmartBase.Controls.Components;

namespace SmartBase.Views;

// Полоса заголовка главного окна. Клиентская область продлена на место системного заголовка
// (ExtendClientAreaToDecorationsHint в MainWindow.axaml): в Windows кнопки окна рисует Avalonia
// поверх полосы справа, в macOS — система слева. Где продлить нельзя (Linux), заголовок остается
// системным, а полоса — просто строкой с поиском, темой и масштабом.
public partial class MainWindow
{
    private const double TitleBarHeight = 40;
    // Наименьшая высота окна без полосы (стиль Window.main): полоса займет место системного
    // заголовка, и окно с ней не должно стать ниже прежнего.
    private const double ContentMinHeight = 760;

    private CaptionButtons? _captionButtons;
    private bool _chromeApplying;
    private TitleBarChrome? _forcedChrome;

    /// <summary>Вид полосы для стенда: продлить клиентскую область без окна системы нельзя, а снимки
    /// нужны и для Windows, и для macOS. null — по системе.</summary>
    public TitleBarChrome? ForcedTitleBarChrome
    {
        get => _forcedChrome;
        set
        {
            _forcedChrome = value;
            ApplyTitleBarChrome();
        }
    }

    private void InitTitleBar()
    {
        AppBar.SearchRequested += (_, _) => OpenDataSearch();
        Opened += (_, _) => ApplyTitleBarChrome();
        ApplyTitleBarChrome();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsExtendedIntoWindowDecorationsProperty || change.Property == WindowStateProperty
            || change.Property == OffScreenMarginProperty || change.Property == WindowDecorationMarginProperty)
            ApplyTitleBarChrome();
    }

    private void ApplyTitleBarChrome()
    {
        // Свойства окна меняются и до InitializeComponent — полосы тогда еще нет.
        if (_chromeApplying || AppBar is null) return;
        _chromeApplying = true;
        try
        {
            var extended = IsExtendedIntoWindowDecorations;
            var chrome = _forcedChrome ?? (!extended ? TitleBarChrome.None
                                         : OperatingSystem.IsMacOS() ? TitleBarChrome.Mac : TitleBarChrome.Windows);
            AppBar.Chrome = chrome;

            // Развернутое окно Windows заходит за край экрана на толщину рамки: содержимое
            // отступает на нее, а место под кнопки окна растет на столько же — видимая полоса и
            // кнопки остаются высотой 40, как у обычного окна.
            Padding = OffScreenMargin;
            if (extended && OperatingSystem.IsWindows())
            {
                var hint = TitleBarHeight + (WindowState == WindowState.Maximized ? OffScreenMargin.Top : 0);
                if (Math.Abs(ExtendClientAreaTitleBarHeightHint - hint) > 0.5) ExtendClientAreaTitleBarHeightHint = hint;
            }

            // Кнопки окна лежат в слое окна поверх содержимого; полоса оставляет им их ширину.
            if (chrome == TitleBarChrome.Windows && extended && _captionButtons is null)
            {
                _captionButtons = this.GetVisualDescendants().OfType<CaptionButtons>().FirstOrDefault();
                if (_captionButtons is { } found)
                    found.PropertyChanged += (_, e) =>
                    {
                        if (e.Property == BoundsProperty && found.Bounds.Width > 0) AppBar.CaptionButtonsWidth = found.Bounds.Width;
                    };
            }
            if (_captionButtons is { Bounds.Width: > 0 } buttons) AppBar.CaptionButtonsWidth = buttons.Bounds.Width;

            if (extended) MinHeight = ContentMinHeight + TitleBarHeight;
            else ClearValue(MinHeightProperty);

            // Карточки сообщений — под полосой и внутри видимой части развернутого окна.
            // Полоса есть и без продления клиентской области (Linux): там она обычная строка.
            Controls.Widgets.AppNotifications.SetWindowInset(
                new Thickness(0, OffScreenMargin.Top + TitleBarHeight, OffScreenMargin.Right, 0));
        }
        finally { _chromeApplying = false; }
    }
}
