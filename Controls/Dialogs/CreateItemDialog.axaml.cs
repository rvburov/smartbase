using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using SmartBase.Database.Repositories;

namespace SmartBase.Controls.Dialogs;

// Type: "collection" | "group"
public record CreateItemResult(string Type, string Name, int? ParentId, int DbId);

public partial class CreateItemDialog : Window
{
    private readonly IReadOnlyList<DbOption> _dbs;
    private readonly GroupLocationLoader _location;

    private ConstructorRepository CurrentRepo => _dbs[Math.Max(0, DbCombo.SelectedIndex)].Repo;
    private int                   CurrentDbId => _dbs[Math.Max(0, DbCombo.SelectedIndex)].Id;

    public CreateItemDialog(IReadOnlyList<DbOption> dbs,
                            int currentDbId,
                            string presetType = "collection",
                            int? presetParentId = null)
    {
        InitializeComponent();
        _location = new(this, LocationCombo, ready => ConfirmBtn.IsEnabled = ready, ShowError);
        _dbs = dbs;

        TypeCombo.ItemsSource   = new[] { "Коллекция", "Группа" };
        TypeCombo.SelectedIndex = presetType == "group" ? 1 : 0;

        // Список баз; по умолчанию — та БД, из которой вызвано создание.
        DbCombo.ItemsSource   = _dbs.Select(d => d.Name).ToList();
        DbCombo.SelectedIndex = IndexOfDb(currentDbId);

        // «Расположение» строится под выбранную БД; смена БД — перестраивает его (в корень).
        RebuildLocation(presetParentId);
        DbCombo.SelectionChanged += (_, _) => RebuildLocation(null);

        CancelBtn.Click     += (_, _) => Close(null);
        ConfirmBtn.Click    += (_, _) => TryConfirm();
        NameBox.KeyDown     += (_, e) => { if (e.Key == Key.Enter) TryConfirm(); };
        NameBox.TextChanged += (_, _) => HideError();
    }

    private int IndexOfDb(int dbId)
    {
        for (var i = 0; i < _dbs.Count; i++)
            if (_dbs[i].Id == dbId) return i;
        return 0;
    }

    // Перестроить «Расположение» под выбранную БД; selectParentId — какую группу выделить.
    private void RebuildLocation(int? selectParentId)
    {
        _ = _location.LoadAsync(CurrentRepo, selectParentId);
    }

    private async void TryConfirm()
    {
        if (!ConfirmBtn.IsEnabled || !_location.Ready) return;
        var name = NameBox.Text?.Trim() ?? "";
        var type = TypeCombo.SelectedIndex == 1 ? "group" : "collection";

        if (string.IsNullOrEmpty(name))
        {
            ShowError(type == "group" ? "Укажите название группы" : "Укажите название коллекции");
            NameBox.Focus();
            return;
        }

        var parentId = _location.SelectedId;
        var duplicate = await _location.ExistsAsync(CurrentRepo, repo => type == "group"
            ? repo.GroupNameExists(name, parentId)
            : repo.CollectionNameExists(name, parentId));
        if (duplicate is not bool exists || NameBox.Text?.Trim() != name ||
            (TypeCombo.SelectedIndex == 1) != (type == "group")) return;
        if (exists)
        {
            ShowError(type == "group"
                ? "Группа с таким названием уже существует"
                : "Коллекция с таким названием уже существует");
            NameBox.Focus();
            return;
        }

        Close(new CreateItemResult(type, name, parentId, CurrentDbId));
    }

    private void ShowError(string message)
    {
        var pos = Position;
        NoticeBanner.Show(message);
        KeepWindowPosition(pos);
    }

    private void HideError()
    {
        if (!NoticeBanner.IsVisible) return;
        var pos = Position;
        NoticeBanner.Hide();
        KeepWindowPosition(pos);
    }

    private void KeepWindowPosition(PixelPoint pos) =>
        SmartBase.Controls.Behaviors.WindowPlacement.KeepPositionAfterLayout(this, pos);
}
