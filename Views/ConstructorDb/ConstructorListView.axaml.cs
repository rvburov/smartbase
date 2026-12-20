using Avalonia;
using SmartBase.Core.Models;
using SmartBase.Utils;
using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using SmartBase.Database.Repositories;
using System.Windows.Input;

namespace SmartBase.Views.ConstructorDb;

public partial class ConstructorListView : UserControl
{
    public event EventHandler<int>? RecordClicked;
    public event EventHandler<int>? RecordDeleteRequested;
    public event EventHandler?      RecordCreateRequested;

    private ConstructorRepository? _repository;
    private int _collectionId;

    private const double RowHeight = 38;
    private const int Buffer = 16;
    private int _start, _end, _total;
    private int? _status, _date;
    private CancellationTokenSource? _request;
    private object? _retry;   // назначенный повтор; снимается любым новым чтением
    private readonly Dictionary<int, (int Position, int Id)> _cursors = [];

    public ConstructorListView()
    {
        InitializeComponent();
        ListScroll.ScrollChanged += (_, _) => UpdateWindow();
    }

    public void Load(ConstructorRepository repository, int collectionId, CollectionOpenSnapshot? snapshot = null)
    {
        var keep = ReferenceEquals(repository, _repository) && collectionId == _collectionId;
        var offset = keep ? ListScroll.Offset : default;
        Clear();
        _repository = repository;
        _collectionId = collectionId;
        if (snapshot is { CountIsEstimate: false }) _total = snapshot.RecordCount;
        _ = ReadWindowAsync(0, WindowSize, snapshot?.Fields, offset);
    }

    public void Clear()
    {
        _request?.Cancel();
        _request = null;
        _retry = null;
        _repository = null;
        _collectionId = _start = _end = _total = 0;
        _status = _date = null;
        _cursors.Clear();
        RecordsList.ItemsSource = null;
        AboveRows.Height = BelowRows.Height = 0;
    }

    // Пустые области задают высоту прокрутки. Кнопки и меню существуют только у видимых
    // строк и небольшого запаса с обеих сторон. При быстрой прокрутке нужен последний диапазон.
    private int VisibleRows => Math.Max(1, (int)Math.Ceiling(ListScroll.Viewport.Height / RowHeight) + 1);
    private int WindowSize => Math.Max(64, VisibleRows + 2 * Buffer);

    private void UpdateWindow()
    {
        if (_repository is null || _total == 0 || _request is not null) return;
        var first = Math.Clamp((int)(ListScroll.Offset.Y / RowHeight), 0, _total - 1);
        if (first >= _start && (first + VisibleRows <= _end || _end == _total)) return;
        var start = Math.Clamp(first - Buffer, 0, Math.Max(0, _total - WindowSize));
        _ = ReadWindowAsync(start, WindowSize);
    }

    private async Task ReadWindowAsync(int start, int take, List<DbField>? fields = null, Vector? restore = null,
                                       int attempt = 0)
    {
        if (_repository is not { } source) return;
        _retry = null;
        var collection = _collectionId;
        using var request = new CancellationTokenSource();
        _request = request;
        var token = request.Token;
        var status = _status;
        var date = _date;
        var count = _total;
        var hasCursor = _cursors.TryGetValue(start, out var cursor);
        bool Current() => _request == request && !token.IsCancellationRequested &&
            ReferenceEquals(_repository, source) && collection == _collectionId && source.CanReadRelationCollection(collection);
        try
        {
            var page = await source.RelationWorkAsync(reader =>
            {
                reader.Permissions?.Demand(PermAction.ViewCollection, collection);
                if (restore.HasValue)
                {
                    fields ??= reader.GetFields(collection);
                    status = (fields.FirstOrDefault(f => f.FieldType == "status")
                        ?? fields.FirstOrDefault(f => f.FieldType == "select"))?.Id;
                    date = fields.FirstOrDefault(f => f.FieldType == "date")?.Id;
                }
                var rows = hasCursor
                    ? reader.GetRecordsPageAfter(collection, cursor.Position, cursor.Id, take)
                    : reader.GetRecordsPage(collection, start, take, total: count > 0 ? count : null);
                token.ThrowIfCancellationRequested();
                var keys = new[] { status, date }.OfType<int>().ToArray();
                var values = reader.GetFieldValuesBatch(rows.Select(r => r.Id!.Value).ToArray(), keys);
                return (Rows: rows, Values: values);
            }, token);
            if (!Current()) return;
            _status = status;
            _date = date;
            _start = start;
            _end = start + page.Rows.Count;
            if (page.Rows.Count < take || count == 0) _total = _end;
            if (_cursors.Count > 512) _cursors.Clear();
            var items = new List<ListRecordItem>(page.Rows.Count);
            foreach (var row in page.Rows)
            {
                var id = row.Id!.Value;
                var values = page.Values.GetValueOrDefault(id);
                items.Add(new ListRecordItem(id, row.DisplayTitle,
                    values?.GetValueOrDefault(status ?? 0) ?? "", values?.GetValueOrDefault(date ?? 0) ?? "",
                    rid => RecordClicked?.Invoke(this, rid), rid => RecordDeleteRequested?.Invoke(this, rid),
                    () => RecordCreateRequested?.Invoke(this, EventArgs.Empty)));
                _cursors[start + items.Count] = (row.Position, id);
            }
            AboveRows.Height = start * RowHeight;
            RecordsList.ItemsSource = items;
            BelowRows.Height = Math.Max(0, _total - _end) * RowHeight;
            // Первая порция видна до дорогого точного COUNT.
            if (count == 0 && page.Rows.Count == take)
            {
                var total = await source.RelationWorkAsync(r => r.CountRecords(collection), token);
                if (!Current()) return;
                _total = total;
                BelowRows.Height = Math.Max(0, total - _end) * RowHeight;
            }
            if (restore is { } saved)
            {
                ListScroll.UpdateLayout();
                ListScroll.Offset = saved;
            }
            _request = null;
            UpdateWindow();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!Current()) return;
            DbErrors.HandleRead(ex, source.DbPath);
            // Короткий отказ (база занята чужой записью) не должен оставить список пустым:
            // повторяем сами, как страницы таблицы, и только потом зовем человека.
            if (attempt < 3 && ex is not PermissionDeniedException)
            {
                var ticket = _retry = new object();
                DispatcherTimer.RunOnce(() =>
                {
                    if (ReferenceEquals(_retry, ticket)) _ = ReadWindowAsync(start, take, fields, restore, attempt + 1);
                }, TimeSpan.FromMilliseconds(500 << attempt));
            }
            else if (Logging.Diag.Throttle("list-retry:" + source.DbPath, TimeSpan.FromMinutes(1)))
                DbErrors.Notify?.Invoke("Не удалось прочитать список записей. Откройте коллекцию еще раз.");
        }
        finally { if (_request == request) _request = null; }
    }
}

public class ListRecordItem
{
    public int?     RecordId      { get; }
    public string   Name          { get; }
    public string   Status        { get; }
    public string   Date          { get; }
    public bool     HasStatus     { get; }
    public bool     HasDate       { get; }
    public ICommand ClickCommand  { get; }
    public ICommand OpenCommand   { get; }
    public ICommand CreateCommand { get; }
    public ICommand DeleteCommand { get; }

    public ListRecordItem(int? recordId, string name, string status, string date,
                          Action<int> onClick, Action<int> onDelete, Action onCreate)
    {
        RecordId     = recordId;
        Name         = name;
        Status       = status;
        Date         = date;
        HasStatus    = !string.IsNullOrEmpty(status);
        HasDate      = !string.IsNullOrEmpty(date);

        ClickCommand  = new RelayCommand(() => { if (recordId.HasValue) onClick(recordId.Value); });
        OpenCommand   = new RelayCommand(() => { if (recordId.HasValue) onClick(recordId.Value); });
        DeleteCommand = new RelayCommand(() => { if (recordId.HasValue) onDelete(recordId.Value); });
        CreateCommand = new RelayCommand(onCreate);
    }
}
