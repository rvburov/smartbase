using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using SmartBase.Core;
using SmartBase.Settings;

namespace SmartBase.Controls.Components;

public partial class ActivityBar : UserControl
{
    public event EventHandler<bool>? SidebarToggled;
    public event EventHandler<string>? ModuleChanged;
    private Action? _backgroundJobsChanged;
    private int _backgroundAttachment;
    private double _arcPart = -1;

    public ActivityBar()
    {
        InitializeComponent();

        WorkBtn.Click += (_, _) => BackgroundJobsPanel.Show(this, WorkBtn);

        // Значок фоновых работ живет отдельно от разделов: он показывает не «где я», а «что
        // сейчас делает программа». Реестр отчитывается с любого потока — маршалим сами.
        UpdateWorkButton();

        SidebarBtn.IsCheckedChanged += (_, _) =>
        {
            UpdateSidebarIcon();
            SidebarToggled?.Invoke(this, SidebarBtn.IsChecked == true);
        };

        CalendarBtn.Click += (_, _) => SwitchModule("calendar");
        TasksBtn.Click += (_, _) => SwitchModule("tasks");
        ConstructorBtn.Click += (_, _) => SwitchModule("constructor");
        ExtensionsBtn.Click += (_, _) => SwitchModule("extensions");
        ProfileBtn.Click += (_, _) => SwitchModule("profile");
        SettingsBtn.Click += (_, _) => SwitchModule("settings");

        ApplyModuleVisibility();
    }

    // ── Значок фоновых работ ──────────────────────────────────────────────────

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        var attachment = ++_backgroundAttachment;
        var queued = 0;
        _backgroundJobsChanged = () =>
        {
            if (Interlocked.Exchange(ref queued, 1) != 0) return;
            Dispatcher.UIThread.Post(() =>
            {
                Interlocked.Exchange(ref queued, 0);
                if (attachment == _backgroundAttachment) UpdateWorkButton();
            }, DispatcherPriority.Background);
        };
        BackgroundJobs.Changed += _backgroundJobsChanged;
        UpdateWorkButton();
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        ++_backgroundAttachment;
        BackgroundJobs.Changed -= _backgroundJobsChanged;
        _backgroundJobsChanged = null;
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    /// Показать или спрятать значок и перерисовать кольцо. Дуга рисуется штриховкой круга:
    /// StrokeDashArray в Avalonia задается в ТОЛЩИНАХ обводки, поэтому длина окружности
    /// переводится в них делением на толщину. Отдельной фигуры-дуги нет намеренно —
    /// пересчитывать геометрию на каждый процент дороже, чем поменять два числа.
    /// </summary>
    private void UpdateWorkButton()
    {
        var any = BackgroundJobs.Any;
        WorkBtn.IsVisible = any;
        if (!any) { _arcPart = -1; BackgroundJobsPanel.Close(); return; }

        var failed = BackgroundJobs.AnyFailed;
        WorkFailedDot.IsVisible = failed;
        // TryFindResource с запасным значением, а не FindResource: метод зовется и из
        // конструктора, когда панель еще не в дереве, — там поиск вернул бы UnsetValue.
        WorkArc.Stroke = this.TryFindResource(failed ? "BrushRed" : "BrushAccent", out var brush)
                         && brush is IBrush b
            ? b
            : new SolidColorBrush(Color.Parse(failed ? "#FF3B30" : "#007AFF"));

        const double Radius    = 14.5;   // половина стороны 29 из разметки
        const double Thickness = 2;
        var units = 2 * Math.PI * Radius / Thickness;

        // Объем неизвестен — кольцо полное и приглушенное: врать долей нельзя, а показать,
        // что работа идет, надо.
        var part = BackgroundJobs.Progress() ?? 1.0;
        part = Math.Clamp(part, 0, 1);

        // Круг диаметром 29 точек. При закрытом меню изменение дуги на
        // долю точки может стоить целого кадра окна X11. Начало, уменьшение
        // и завершение показываем сразу. В самом меню процент всегда точный.
        if (part == _arcPart || _arcPart > 0 && part > _arcPart && part < 1 &&
            (part - _arcPart) * units * Thickness < 3) return;
        _arcPart = part;
        WorkArc.StrokeDashArray = [units * part, units * (1 - part)];
    }

    /// <summary>
    /// Разделы, скрытые в «Оформление → Отображение раздела навигации», убираем из панели.
    /// «Настройки» и «Профиль» здесь не участвуют: их нет в ViewCatalog.Navigation, скрыть
    /// настройки значило бы отрезать путь обратно.
    ///
    /// Зовется при создании панели и при каждой смене набора скрытых: панель видна и пока
    /// человек в настройках, и раздел обязан пропасть (или вернуться) сразу. Раньше набор
    /// читался один раз — скрытый раздел уходил с панели только после перезапуска.
    /// </summary>
    public void ApplyModuleVisibility()
    {
        var visible = ViewCatalog.Visible(ViewCatalog.ScopeNavigation)
                                 .Select(v => v.Key)
                                 .ToHashSet(StringComparer.Ordinal);

        CalendarBtn.IsVisible    = visible.Contains("calendar");
        TasksBtn.IsVisible       = visible.Contains("tasks");
        ConstructorBtn.IsVisible = visible.Contains("constructor");
        ExtensionsBtn.IsVisible  = visible.Contains("extensions");
    }

    public void SetSidebarOpen(bool isOpen)
    {
        SidebarBtn.IsChecked = isOpen;
        UpdateSidebarIcon();
    }

    // Открыт → panel-right-open (←, свернуть); закрыт → panel-left-open (→, развернуть)
    private void UpdateSidebarIcon()
    {
        var open = SidebarBtn.IsChecked == true;
        PanelOpenIcon.IsVisible  = !open;
        PanelCloseIcon.IsVisible = open;
        ToolTip.SetTip(SidebarBtn, open ? "Свернуть боковую панель" : "Развернуть боковую панель");
    }

    public void SetModuleActive(string module)
    {
        CalendarBtn.IsChecked = module == "calendar";
        TasksBtn.IsChecked = module == "tasks";
        ConstructorBtn.IsChecked = module == "constructor";
        ExtensionsBtn.IsChecked = module == "extensions";
        ProfileBtn.IsChecked = module == "profile";
        SettingsBtn.IsChecked = module == "settings";
    }

    private void SwitchModule(string module)
    {
        SetModuleActive(module);
        ModuleChanged?.Invoke(this, module);
    }
}
