using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using SmartBase.Core.Models;
using SmartBase.Database.Repositories;

namespace SmartBase.Controls.Dialogs;

public record GroupDialogResult(string Name, int? ParentId, int DbId);

public partial class GroupDialog : Window
{
    private readonly IReadOnlyList<DbOption> _dbs;
    private readonly GroupLocationLoader _location;

    // Исходная БД группы и ее id — чтобы в пределах своей БД исключать собственную ветку
    // из «Расположения» (нельзя вложить группу в себя/потомка). При переносе в другую БД
    // такого ограничения нет.
    private readonly int  _originalDbId;
    private readonly int? _excludeSubtreeRootId;

    private ConstructorRepository CurrentRepo => _dbs[Math.Max(0, DbCombo.SelectedIndex)].Repo;
    private int                   CurrentDbId => _dbs[Math.Max(0, DbCombo.SelectedIndex)].Id;

    public GroupDialog(IReadOnlyList<DbOption> dbs, int currentDbId, DbGroup? editNode = null)
    {
        InitializeComponent();
        _location = new(this, LocationCombo, ready => ConfirmBtn.IsEnabled = ready, ShowError);
        _dbs                  = dbs;
        _originalDbId         = currentDbId;
        _excludeSubtreeRootId = editNode?.Id;

        DbCombo.ItemsSource   = _dbs.Select(d => d.Name).ToList();
        DbCombo.SelectedIndex = IndexOfDb(currentDbId);

        RebuildLocation(editNode?.ParentId);
        DbCombo.SelectionChanged += (_, _) => RebuildLocation(null);

        if (editNode is not null)
        {
            Title              = "Изменение группы";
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

    private void RebuildLocation(int? selectParentId)
    {
        // Ветку группы исключаем только в ее собственной БД; при переносе — все группы доступны.
        var exclude = CurrentDbId == _originalDbId && _excludeSubtreeRootId is int ex
            ? new HashSet<int> { ex } : null;
        _ = _location.LoadAsync(CurrentRepo, selectParentId, exclude);
    }

    private async void TryConfirm()
    {
        if (!ConfirmBtn.IsEnabled || !_location.Ready) return;
        var name = NameBox.Text?.Trim() ?? "";
        if (string.IsNullOrEmpty(name))
        {
            ShowError("Укажите название группы");
            NameBox.Focus();
            return;
        }
        var parentId = _location.SelectedId;

        // Уникальность имени на целевом уровне в выбранной БД (как при создании). В своей БД исключаем
        // саму группу (переименование/перемещение себя — не конфликт); при переносе в другую БД — без исключения.
        var excludeId = CurrentDbId == _originalDbId ? _excludeSubtreeRootId : null;
        var duplicate = await _location.ExistsAsync(CurrentRepo, r => r.GroupNameExists(name, parentId, excludeId));
        if (duplicate is not bool exists || NameBox.Text?.Trim() != name) return;
        if (exists)
        {
            ShowError("Группа с таким названием уже существует");
            NameBox.Focus();
            return;
        }

        Close(new GroupDialogResult(name, parentId, CurrentDbId));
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
