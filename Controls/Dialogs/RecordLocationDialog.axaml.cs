using Avalonia.Controls;
using SmartBase.Core.Models;
using SmartBase.Database.Repositories;

namespace SmartBase.Controls.Dialogs;

// Результат окна «Расположение» записи: целевая БД, целевая коллекция и флаг переноса всех
// свойств (создавать в цели отсутствующие свойства). Аналог LocationDialogResult, но для записи
// цель — коллекция, а не группа.
public record RecordLocationResult(int DbId, int CollectionId, bool CreateMissingFields);

// Окно «Расположение» для записи — как «Расположение» коллекции в сайдбаре (LocationDialog), но
// второй список выбирает целевую КОЛЛЕКЦИЮ (а не группу). Плюс «Перенести все свойства»:
// при переносе в коллекцию с другим набором свойств решает, отбрасывать несовпадающие свойства
// или создавать их в цели. Только выбирает цель; сам перенос делает контроллер.
public partial class RecordLocationDialog : Window
{
    private readonly IReadOnlyList<DbOption> _dbs;
    private CancellationTokenSource? _reading;
    private List<(string Name, int Id)> _collections = [];

    private ConstructorRepository CurrentRepo => _dbs[Math.Max(0, DbCombo.SelectedIndex)].Repo;
    private int                   CurrentDbId => _dbs[Math.Max(0, DbCombo.SelectedIndex)].Id;

    public RecordLocationDialog(IReadOnlyList<DbOption> dbs, int currentDbId, int? currentCollectionId)
    {
        InitializeComponent();
        _dbs = dbs;

        DbCombo.ItemsSource   = _dbs.Select(d => d.Name).ToList();
        DbCombo.SelectedIndex = IndexOfDb(currentDbId);

        // Префилл — текущая коллекция, по которой кликнули; смена БД сбрасывает выбор (коллекции свои).
        Closed += (_, _) => { _reading?.Cancel(); _reading = null; };
        RebuildCollections(currentCollectionId);
        DbCombo.SelectionChanged += (_, _) => RebuildCollections(null);

        CancelBtn.Click  += (_, _) => Close(null);
        ConfirmBtn.Click += (_, _) =>
        {
            if (!ConfirmBtn.IsEnabled || CollectionCombo.SelectedIndex < 0) return;
            var col = _collections[Math.Max(0, CollectionCombo.SelectedIndex)];
            Close(new RecordLocationResult(CurrentDbId, col.Id, CopyAllCheck.IsChecked == true));
        };
    }

    private int IndexOfDb(int dbId)
    {
        for (var i = 0; i < _dbs.Count; i++)
            if (_dbs[i].Id == dbId) return i;
        return 0;
    }

    private async void RebuildCollections(int? selectCollectionId)
    {
        _reading?.Cancel();
        var request = _reading = new CancellationTokenSource();
        var source = CurrentRepo;
        _collections = [];
        ConfirmBtn.IsEnabled = CollectionCombo.IsEnabled = false;
        CollectionCombo.ItemsSource = null;
        CollectionCombo.PlaceholderText = "Загрузка коллекций…";
        try
        {
            var rows = await source.StructureReadAsync(repo => repo.GetAllCollections()
                .Where(c => c.Id is int id && repo.CanReadRelationCollection(id))
                .Select(c => (Name: TitleText.FirstLine(c.Name), Id: c.Id!.Value)).ToList(), request.Token);
            if (request != _reading) return;
            _collections = rows.Where(c => source.CanReadRelationCollection(c.Id)).ToList();
            CollectionCombo.ItemsSource = _collections.Select(c => c.Name).ToList();
            var index = _collections.FindIndex(c => c.Id == selectCollectionId);
            CollectionCombo.SelectedIndex = _collections.Count > 0 ? Math.Max(0, index) : -1;
            CollectionCombo.PlaceholderText = "Нет доступных коллекций";
            ConfirmBtn.IsEnabled = CollectionCombo.IsEnabled = _collections.Count > 0;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (request != _reading) return;
            Utils.DbErrors.HandleRead(ex, source.DbPath);
            CollectionCombo.PlaceholderText = "Не удалось загрузить коллекции";
        }
    }
}
