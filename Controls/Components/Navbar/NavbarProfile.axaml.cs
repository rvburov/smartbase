using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace SmartBase.Controls.Components;

/// <summary>
/// База в списке навбара: имя и иконка рода хранения — цилиндр у базы-файла, сервер у базы на
/// сервере. Иконку кладет вызывающая сторона (она знает провайдер базы), навбар только рисует:
/// подпись списка стоит снаружи, и без иконки в самом списке было бы не видно, где какая база
/// лежит, — а имена у баз-копий часто совпадают.
/// </summary>
public sealed record NavbarDb(string Name, Geometry? Icon);

/// <summary>
/// Навбар раздела «Профиль»: заголовок выбранного раздела слева, действия раздела справа.
///
/// Выбор базы доступен в панели администратора и истории изменений, выгрузка — в истории.
/// Видимость действий задает метод
/// <see cref="ShowSection"/>, а не набор отдельных переключателей: подпись списка баз и кнопка
/// выгрузки общие у двух разделов, и два независимых переключателя гасили бы их по очереди.
///
/// Высота и отступы — как у остальных навбаров (56 / 16).
/// </summary>
public partial class NavbarProfile : UserControl
{
    /// <summary>Пользователь выбрал другую базу журнала (программное наполнение
    /// списка через <see cref="SetHistoryDbs"/> событие не поднимает).</summary>
    public event EventHandler? HistoryDbChanged;

    /// <summary>Пользователь выбрал другую базу в панели администратора.</summary>
    public event EventHandler? AdminDbChanged;

    /// <summary>Нажата кнопка выгрузки истории изменений в CSV.</summary>
    public event EventHandler? ExportRequested;

    private bool _syncingHistoryDbs;
    private bool _syncingAdminDbs;

    public NavbarProfile()
    {
        InitializeComponent();

        HistoryDbCombo.SelectionChanged += (_, _) =>
        {
            if (!_syncingHistoryDbs && HistoryDbCombo.SelectedIndex >= 0)
                HistoryDbChanged?.Invoke(this, EventArgs.Empty);
        };

        AdminDbCombo.SelectionChanged += (_, _) =>
        {
            if (!_syncingAdminDbs && AdminDbCombo.SelectedIndex >= 0)
                AdminDbChanged?.Invoke(this, EventArgs.Empty);
        };

    }

    /// <summary>Заголовок раздела профиля.</summary>
    public string Title { set => TitleText.Text = value; }

    /// <summary>
    /// Расставить действия под открытый раздел (ключ из <c>ProfileRegistry</c>).
    /// </summary>
    public void ShowSection(string key)
    {
        var history = key == "history";
        var admin   = key == "admin";

        DbLabel.IsVisible        = history || admin;
        HistoryDbCombo.IsVisible = history;
        AdminDbCombo.IsVisible   = admin;
        ExportBtn.IsVisible      = history;
    }

    private void OnExportClick(object? sender, RoutedEventArgs e) =>
        ExportRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Наполнить список баз журнала и выставить выбор без события
    /// <see cref="HistoryDbChanged"/>.</summary>
    public void SetHistoryDbs(IReadOnlyList<NavbarDb> names, int selectedIndex)
    {
        _syncingHistoryDbs = true;
        HistoryDbCombo.ItemsSource   = names;
        HistoryDbCombo.SelectedIndex = selectedIndex;
        _syncingHistoryDbs = false;
    }

    /// <summary>Индекс выбранной базы журнала (-1 — допущенных баз нет).</summary>
    public int HistoryDbIndex => HistoryDbCombo.SelectedIndex;

    /// <summary>Наполнить список баз панели администратора без события
    /// <see cref="AdminDbChanged"/>.</summary>
    public void SetAdminDbs(IReadOnlyList<NavbarDb> names, int selectedIndex)
    {
        _syncingAdminDbs = true;
        AdminDbCombo.ItemsSource   = names;
        AdminDbCombo.SelectedIndex = selectedIndex;
        _syncingAdminDbs = false;
    }

    /// <summary>
    /// Индекс выбранной базы панели администратора (-1 — администрировать нечего). Присваивание
    /// события <see cref="AdminDbChanged"/> не поднимает: базу меняют еще и списком в шапке
    /// таблицы пользователей, и навбар за ней просто следует — иначе смена базы в таблице
    /// вернула бы панель администратора на место таблицы.
    /// </summary>
    public int AdminDbIndex
    {
        get => AdminDbCombo.SelectedIndex;
        set
        {
            if (AdminDbCombo.SelectedIndex == value) return;
            _syncingAdminDbs = true;
            AdminDbCombo.SelectedIndex = value;
            _syncingAdminDbs = false;
        }
    }
}
