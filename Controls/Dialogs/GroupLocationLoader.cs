using Avalonia.Controls;
using SmartBase.Database.Repositories;
using SmartBase.Utils;

namespace SmartBase.Controls.Dialogs;

// Смена базы и закрытие окна отменяют ожидание. Поздний ответ не может подменить
// выбранную группу, а ошибка чтения не превращается в выбор корня.
internal sealed class GroupLocationLoader
{
    private readonly ComboBox _combo;
    private readonly Action<bool> _ready;
    private readonly Action<string> _error;
    private CancellationTokenSource? _loading;
    private List<(string Label, int? Id)> _items = [];

    public GroupLocationLoader(Window owner, ComboBox combo, Action<bool> ready, Action<string> error)
    {
        _combo = combo;
        _ready = ready;
        _error = error;
        _combo.SelectionChanged += (_, _) => { if (_combo.IsEnabled) _ready(Ready); };
        owner.Closed += (_, _) =>
        {
            _loading?.Cancel();
            _loading = null;
        };
    }

    public bool Ready => _loading is not null && _combo.SelectedIndex >= 0 && _combo.SelectedIndex < _items.Count;
    public int? SelectedId => Ready ? _items[_combo.SelectedIndex].Id : null;

    public async Task LoadAsync(ConstructorRepository repo, int? selected, IReadOnlySet<int>? exclude = null)
    {
        _loading?.Cancel();
        var request = _loading = new CancellationTokenSource();
        _items = [];
        _ready(false);
        _combo.IsEnabled = false;
        _combo.ItemsSource = null;
        _combo.PlaceholderText = "Загрузка групп…";
        try
        {
            var items = await repo.StructureReadAsync(r => GroupLocationOptions.Build(r.GetAllGroups(), exclude), request.Token);
            if (request != _loading) return;
            _items = items;
            _combo.ItemsSource = items.Select(g => g.Label).ToList();
            var index = items.FindIndex(g => g.Id == selected);
            _combo.IsEnabled = true;
            _combo.SelectedIndex = index;
            _combo.PlaceholderText = "Выберите расположение";
            if (index < 0)
            {
                _error("Выбранная группа больше недоступна. Выберите расположение.");
                return;
            }
            _ready(true);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (request != _loading) return;
            DbErrors.HandleRead(ex, repo.DbPath);
            _combo.PlaceholderText = "Группы недоступны";
            _error("Не удалось загрузить группы. Проверьте подключение к базе.");
        }
    }

    public async Task<bool?> ExistsAsync(ConstructorRepository repo, Func<ConstructorRepository, bool> exists)
    {
        if (_loading is not { } request || !Ready) return null;
        _ready(false);
        _combo.IsEnabled = false;
        try
        {
            var result = await repo.StructureReadAsync(exists, request.Token);
            return request == _loading ? result : null;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (request == _loading)
            {
                DbErrors.HandleRead(ex, repo.DbPath);
                _error("Не удалось проверить название. Проверьте подключение к базе.");
            }
            return null;
        }
        finally { if (request == _loading) { _combo.IsEnabled = true; _ready(Ready); } }
    }
}
