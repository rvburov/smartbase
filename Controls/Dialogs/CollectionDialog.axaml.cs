using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using SmartBase.Core.Models;
using SmartBase.Database.Repositories;

namespace SmartBase.Controls.Dialogs;

public record CollectionDialogResult(string Name, int? GroupId, int DbId);

public partial class CollectionDialog : Window
{
    private readonly IReadOnlyList<DbOption> _dbs;
    private readonly GroupLocationLoader _location;

    // Исходная БД коллекции и ее id — чтобы при проверке уникальности имени исключать саму себя
    // (в пределах своей БД). При переносе в другую БД исключения нет.
    private readonly int  _originalDbId;
    private readonly int? _editCollectionId;

    private ConstructorRepository CurrentRepo => _dbs[Math.Max(0, DbCombo.SelectedIndex)].Repo;
    private int                   CurrentDbId => _dbs[Math.Max(0, DbCombo.SelectedIndex)].Id;

    public CollectionDialog(IReadOnlyList<DbOption> dbs, int currentDbId, DbCollection? editNode = null)
    {
        InitializeComponent();
        _location = new(this, LocationCombo, ready => ConfirmBtn.IsEnabled = ready, ShowError);
        _dbs              = dbs;
        _originalDbId     = currentDbId;
        _editCollectionId = editNode?.Id;

        DbCombo.ItemsSource   = _dbs.Select(d => d.Name).ToList();
        DbCombo.SelectedIndex = IndexOfDb(currentDbId);

        // «Расположение» под выбранную БД; при создании editNode=null → корень.
        RebuildLocation(editNode?.GroupId);
        DbCombo.SelectionChanged += (_, _) => RebuildLocation(null);

        if (editNode is not null)
        {
            Title              = "Изменение коллекции";
            NameBox.Text       = editNode.Name;
            ConfirmBtn.Content = "Сохранить";
        }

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

    private void RebuildLocation(int? selectGroupId)
    {
        _ = _location.LoadAsync(CurrentRepo, selectGroupId);
    }

    private async void TryConfirm()
    {
        if (!ConfirmBtn.IsEnabled || !_location.Ready) return;
        var name = NameBox.Text?.Trim() ?? "";
        if (string.IsNullOrEmpty(name))
        {
            ShowError("Укажите название коллекции");
            NameBox.Focus();
            return;
        }
        var groupId = _location.SelectedId;

        // Уникальность имени в целевой группе выбранной БД (как при создании). В своей БД исключаем
        // саму коллекцию (переименование/перемещение себя — не конфликт); при переносе в другую БД — без исключения.
        var excludeId = CurrentDbId == _originalDbId ? _editCollectionId : null;
        var duplicate = await _location.ExistsAsync(CurrentRepo, r => r.CollectionNameExists(name, groupId, excludeId));
        if (duplicate is not bool exists || NameBox.Text?.Trim() != name) return;
        if (exists)
        {
            ShowError("Коллекция с таким названием уже существует");
            NameBox.Focus();
            return;
        }

        Close(new CollectionDialogResult(name, groupId, CurrentDbId));
    }

    private void ShowError(string message)
    {
        var pos = Position;            // баннер увеличит высоту — держим позицию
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

    // Держим позицию окна при пересчете высоты (SizeToContent), чтобы оно не «прыгало».
    private void KeepWindowPosition(PixelPoint pos) =>
        SmartBase.Controls.Behaviors.WindowPlacement.KeepPositionAfterLayout(this, pos);
}
