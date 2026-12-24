using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Layout;
using Avalonia.Platform;
using Avalonia.VisualTree;
using SmartBase.Controls.Components;

namespace SmartBase.Controls.Behaviors;

/// <summary>
/// Своя полоса заголовка у всех окон, кроме главного: диалогов, окон расширений, установщика.
///
/// <b>Зачем.</b> Главное окно рисует полосу заголовка само (<see cref="AppTitleBar"/>, подложка
/// <c>BrushPaneBed</c>), а у остальных окон заголовок был системным: в темной теме он оставался
/// светлым (Windows 10) или системно-серым (Windows 11) и расходился с главным окном.
///
/// <b>Как.</b> Как у главного окна: клиентская область продлевается на место системного заголовка
/// (<c>ExtendClientAreaToDecorationsHint</c>, <c>PreferSystemChrome</c>, высота 40), а над
/// содержимым встает <see cref="WindowTitleBar"/> из шаблона окна (стиль <c>Window:not(.main)</c>
/// в Controls.axaml). В Windows кнопки окна рисует Avalonia поверх полосы справа (их вид — общие
/// стили <c>TitleBar</c> и <c>CaptionButtons</c> там же), в macOS светофор системный, слева. Где
/// продлить нельзя (Linux) или окно продлиться не смогло, полосы нет и заголовок системный.
///
/// Полоса занимает место системного заголовка, поэтому заданные высоты окна (Height, MinHeight,
/// MaxHeight) растут на ее высоту — содержимому остается прежнее место; <see cref="WindowZoom"/>
/// масштабирует их без этой добавки. Окна с высотой по содержимому растут сами.
///
/// Подключение — глобальным стилем Window в Controls.axaml (Enabled=True), как WindowZoom.
/// Главное окно (класс <c>main</c>) и окна без системной рамки (заставка) не трогаются. Все
/// вызовы — с UI-потока.
/// </summary>
public static class WindowChrome
{
    /// <summary>Высота полосы — как у полосы главного окна.</summary>
    public const double TitleBarHeight = 40;

    public static readonly AttachedProperty<bool> EnabledProperty =
        AvaloniaProperty.RegisterAttached<Window, bool>("Enabled", typeof(WindowChrome));

    /// <summary>Сколько высоты полосы уже добавлено к заданным высотам окна.</summary>
    public static readonly AttachedProperty<double> AddedHeightProperty =
        AvaloniaProperty.RegisterAttached<Window, double>("AddedHeight", typeof(WindowChrome));

    private static readonly AttachedProperty<bool> AttachedFlagProperty =
        AvaloniaProperty.RegisterAttached<Window, bool>("AttachedFlag", typeof(WindowChrome));

    private static readonly AttachedProperty<bool> ManagedProperty =
        AvaloniaProperty.RegisterAttached<Window, bool>("Managed", typeof(WindowChrome));

    private static readonly AttachedProperty<bool> ShownProperty =
        AvaloniaProperty.RegisterAttached<Window, bool>("Shown", typeof(WindowChrome));

    private static readonly AttachedProperty<WindowTitleBar?> BarProperty =
        AvaloniaProperty.RegisterAttached<Window, WindowTitleBar?>("Bar", typeof(WindowChrome));

    private static readonly AttachedProperty<CaptionButtons?> CaptionButtonsProperty =
        AvaloniaProperty.RegisterAttached<Window, CaptionButtons?>("CaptionButtons", typeof(WindowChrome));

    // Окна под правилом: смена вида для стенда раскладывает их заново. Ссылки слабые — окно,
    // которое так и не показали и не закрыли, не держится в памяти.
    private static readonly List<WeakReference<Window>> Windows = new();
    private static TitleBarChrome? _forced;
    private static bool _applying;

    public static bool GetEnabled(Window w)            => w.GetValue(EnabledProperty);
    public static void SetEnabled(Window w, bool v)    => w.SetValue(EnabledProperty, v);
    public static double GetAddedHeight(Window w)      => w.GetValue(AddedHeightProperty);

    /// <summary>Вид полосы для стенда: продлить клиентскую область без окна системы нельзя, а
    /// проверки и снимки нужны и для Windows, и для macOS. null — по системе.</summary>
    public static TitleBarChrome? Forced
    {
        get => _forced;
        set
        {
            _forced = value;
            Windows.RemoveAll(reference => !reference.TryGetTarget(out _));
            foreach (var reference in Windows.ToArray())
                if (reference.TryGetTarget(out var window)) Apply(window);
        }
    }

    static WindowChrome()
    {
        EnabledProperty.Changed.AddClassHandler<Window>((w, e) =>
        {
            if (e.NewValue is true) Attach(w);
        });
    }

    // Продлить клиентскую область Avalonia умеет в Windows и macOS.
    private static bool CanExtend => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    private static void Attach(Window w)
    {
        if (w.GetValue(AttachedFlagProperty)) return;
        w.SetValue(AttachedFlagProperty, true);
        // Класс main и SystemDecorations из XAML стоят к Initialized, а сеттер стиля бывает раньше.
        if (w.IsInitialized) Init(w);
        else w.Initialized += (_, _) => Init(w);
    }

    private static void Init(Window w)
    {
        // Главное окно рисует свою полосу (AppTitleBar), у заставки рамки нет вовсе.
        if (w.Classes.Contains("main") || w.SystemDecorations != SystemDecorations.Full) return;
        w.SetValue(ManagedProperty, true);
        Windows.Add(new WeakReference<Window>(w));

        // До показа: окно сразу раскладывается и встает по месту уже с полосой.
        if (CanExtend)
        {
            w.ExtendClientAreaChromeHints        = ExtendClientAreaChromeHints.PreferSystemChrome;
            w.ExtendClientAreaTitleBarHeightHint = TitleBarHeight;
            w.ExtendClientAreaToDecorationsHint  = true;
        }

        w.PropertyChanged += OnWindowPropertyChanged;
        w.TemplateApplied += (_, e) =>
        {
            w.SetValue(BarProperty, e.NameScope.Find<WindowTitleBar>("PART_WindowTitleBar"));
            Apply(w);
        };
        w.Opened += (_, _) =>
        {
            w.SetValue(ShownProperty, true);
            Apply(w);
        };
        w.Closed += (_, _) =>
        {
            Windows.RemoveAll(reference => !reference.TryGetTarget(out var target) || ReferenceEquals(target, w));
            w.PropertyChanged -= OnWindowPropertyChanged;
        };
        Apply(w);
    }

    private static void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (sender is Window w
            && (e.Property == Window.IsExtendedIntoWindowDecorationsProperty || e.Property == Window.WindowStateProperty
                || e.Property == Window.OffScreenMarginProperty || e.Property == Window.WindowDecorationMarginProperty
                || e.Property == Window.SystemDecorationsProperty))
            Apply(w);
    }

    private static void Apply(Window w)
    {
        if (_applying || !w.GetValue(ManagedProperty)) return;
        _applying = true;
        try
        {
            // До показа окно еще не продлено: полоса ставится заранее, если продлить можно, —
            // окно раскладывается и встает по месту уже с ней. После показа решает настоящее
            // состояние окна.
            var extended = w.IsExtendedIntoWindowDecorations
                           || !w.GetValue(ShownProperty) && CanExtend && w.ExtendClientAreaToDecorationsHint;
            var chrome = w.SystemDecorations != SystemDecorations.Full ? TitleBarChrome.None
                       : _forced ?? (!extended ? TitleBarChrome.None
                                    : OperatingSystem.IsMacOS() ? TitleBarChrome.Mac : TitleBarChrome.Windows);

            // Развернутое окно Windows заходит за край экрана на толщину рамки: содержимое с
            // полосой отступает на нее (шаблон окна, OffScreenMargin), а место под кнопки окна
            // растет на столько же — видимые полоса и кнопки остаются высотой 40.
            if (w.IsExtendedIntoWindowDecorations && OperatingSystem.IsWindows())
            {
                var hint = TitleBarHeight + (w.WindowState == WindowState.Maximized ? w.OffScreenMargin.Top : 0);
                if (Math.Abs(w.ExtendClientAreaTitleBarHeightHint - hint) > 0.5) w.ExtendClientAreaTitleBarHeightHint = hint;
            }

            SetAddedHeight(w, chrome == TitleBarChrome.None ? 0 : TitleBarHeight);

            // Полоса — в шаблоне окна, его еще может не быть: тогда ее разложит TemplateApplied.
            var bar = w.GetValue(BarProperty) ?? w.GetVisualDescendants().OfType<WindowTitleBar>().FirstOrDefault();
            if (bar is null) return;
            w.SetValue(BarProperty, bar);
            bar.Chrome = chrome;
            // Кнопки окна лежат в слое окна поверх полосы; полоса оставляет им их ширину.
            if (chrome == TitleBarChrome.Windows) FollowCaptionButtons(w, bar);
        }
        finally { _applying = false; }
    }

    private static void FollowCaptionButtons(Window w, WindowTitleBar bar)
    {
        var buttons = w.GetValue(CaptionButtonsProperty);
        if (buttons is null)
        {
            buttons = w.GetVisualDescendants().OfType<CaptionButtons>().FirstOrDefault();
            if (buttons is null) return;
            w.SetValue(CaptionButtonsProperty, buttons);
            var found = buttons;
            found.PropertyChanged += (_, e) =>
            {
                if (e.Property == Visual.BoundsProperty && found.Bounds.Width > 0) bar.CaptionButtonsWidth = found.Bounds.Width;
            };
        }
        if (buttons.Bounds.Width > 0) bar.CaptionButtonsWidth = buttons.Bounds.Width;
    }

    // Полоса встает на место системного заголовка внутри окна: заданные высоты растут на нее,
    // чтобы содержимому осталось прежнее место. Высоту по содержимому окно считает само.
    private static void SetAddedHeight(Window w, double added)
    {
        var delta = added - w.GetValue(AddedHeightProperty);
        if (Math.Abs(delta) < 0.5) return;
        Shift(w, Layoutable.MinHeightProperty, delta);
        Shift(w, Layoutable.MaxHeightProperty, delta);
        if (!w.SizeToContent.HasFlag(SizeToContent.Height)) Shift(w, Layoutable.HeightProperty, delta);
        w.SetValue(AddedHeightProperty, added);
    }

    // Только заданные конечным положительным числом: NaN — авторазмер, Infinity — без предела.
    private static void Shift(Window w, StyledProperty<double> property, double delta)
    {
        var value = w.GetValue(property);
        if (double.IsFinite(value) && value > 0) w.SetValue(property, value + delta);
    }
}
