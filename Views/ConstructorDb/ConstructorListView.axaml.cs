using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SmartBase.Controls.Components;
using SmartBase.Core.Models;
using SmartBase.Database.Repositories;
using SmartBase.Utils;
using SmartBase.ViewModels.ConstructorDb;

namespace SmartBase.Views.ConstructorDb;

/// <summary>
/// Виды коллекции «Список» и «Карточки». Записи читаются окнами в фоне, как страницы таблицы:
/// название и только показанные свойства, уже готовым текстом. Высота строки и карточки одна на
/// весь вид и известна до чтения (<see cref="CollectionViewLayout"/>), поэтому окно записей в памяти
/// с запасом, а созданы и разложены только видимые строки или ряды карточек; полную высоту
/// прокрутки задает арифметика. Какие свойства показать, человек выбирает окном у кнопки навбара
/// (<see cref="ShowPropertyPicker"/>); как показать — «Настройки → Конструктор базы данных».
/// </summary>
public partial class ConstructorListView : UserControl
{
    public event EventHandler<int>? RecordClicked;
    public event EventHandler<int>? RecordDeleteRequested;
    public event EventHandler?      RecordCreateRequested;

    private ConstructorRepository? _repository;
    private int _collectionId;
    private string _mode = CollectionViewLayout.List;

    // Что знает вид о коллекции (свойства, порядок столбцов, выбор) и что показывает сейчас.
    private ViewStructure? _structure;
    private ViewPlan? _plan;
    private IReadOnlyList<PreparedRow> _rows = [];

    private const int ListBufferLines = 16, CardBufferLines = 3;
    private int _start, _end, _total;
    private int _columns = 1;   // карточек в ряду
    private CancellationTokenSource? _request;
    private object? _retry;   // назначенный повтор; снимается любым новым чтением
    private readonly Dictionary<int, (int Position, int Id)> _cursors = [];

    // Открытая на странице справа запись подсвечена, пока страница открыта.
    private int? _current;
    private bool _panelOpen;

    public ConstructorListView()
    {
        InitializeComponent();
        ListScroll.ScrollChanged += (_, e) =>
        {
            if (e.ViewportDelta.X != 0 && _mode == CollectionViewLayout.Cards) Relayout();
            ShowVisible();
            UpdateWindow();
        };
        ConstructorSettings.Changed += () => Dispatcher.UIThread.Post(OnSettingsChanged);
    }

    /// <summary>Показанный вид: <see cref="CollectionViewLayout.List"/> или <see cref="CollectionViewLayout.Cards"/>.</summary>
    public string Mode => _mode;

    /// <summary>Вид прочитал коллекцию: окно выбора свойств можно открыть.</summary>
    public bool HasProperties => _structure is not null && _repository is not null;

    public void Load(ConstructorRepository repository, int collectionId, CollectionOpenSnapshot? snapshot = null,
                     string? mode = null)
    {
        mode = mode == CollectionViewLayout.Cards ? CollectionViewLayout.Cards
             : mode == CollectionViewLayout.List ? CollectionViewLayout.List : _mode;
        var keep = ReferenceEquals(repository, _repository) && collectionId == _collectionId && mode == _mode;
        var offset = keep ? ListScroll.Offset : default;
        Clear();
        _mode = mode;
        _repository = repository;
        _collectionId = collectionId;
        _columns = ColumnsNow(CollectionViewLayout.Card(ConstructorSettings.CardSize));
        if (snapshot is { CountIsEstimate: false }) _total = snapshot.RecordCount;
        _ = ReadWindowAsync(0, FirstTake(), fields: snapshot?.Fields, restoreOffset: offset, fresh: true);
    }

    public void Clear()
    {
        _request?.Cancel();
        _request = null;
        _retry = null;
        _repository = null;
        _collectionId = _start = _end = _total = 0;
        _structure = null;
        _plan = null;
        _rows = [];
        _cursors.Clear();
        // Строки и карточки остаются для следующего показа с тем же набором свойств.
        foreach (var view in _pool) view.Hide();
        if (_cardAdd is not null) _cardAdd.IsVisible = false;
        ListFooter.IsVisible = false;
        RecordsPanel.Set(RecordsPanel.Pitch, 1, 0);
    }

    /// <summary>Запись открыта на странице справа (или страница закрыта): подсветить ее строку.</summary>
    public void SetCurrentRecord(int? recordId, bool panelOpen)
    {
        if (_current == recordId && _panelOpen == panelOpen) return;
        _current = recordId;
        _panelOpen = panelOpen;
        foreach (var view in _pool) view.MarkCurrent(panelOpen ? recordId : null);
    }

    /// <summary>Для стендов: окно записей, высота строки или ряда, карточек в ряду, показанные свойства.</summary>
    internal (int Start, int End, int Total, double Pitch, int Columns, IReadOnlyList<string> Shown, bool Busy, int Created, int Visible) Probe =>
        (_start, _end, _total, Pitch, PerLine, _plan?.Shown.Select(f => f.Field.Name).ToList() ?? [], _request is not null,
         _pool.Count, _pool.Count(v => v.Root.IsVisible));

    // ── Раскладка ─────────────────────────────────────────────────────────────

    private bool Cards => _mode == CollectionViewLayout.Cards;
    private int PerLine => Cards ? Math.Max(1, _columns) : 1;
    private double Pitch => _plan?.Pitch ?? ConstructorSettings.ListRowHeight;
    // Поле вокруг сетки карточек: 10 у сетки и 6 у каждой карточки дают 16 до края и 12 между ними.
    private double TopPad => Cards ? 10 : 0;
    private int VisibleLines => Math.Max(1, (int)Math.Ceiling(ListScroll.Viewport.Height / Pitch) + 1);
    private int BufferLines => Cards ? CardBufferLines : ListBufferLines;
    private int WindowLines => Math.Max(Cards ? 4 : 64, VisibleLines + 2 * BufferLines);
    // У карточек в конце сетки плитка «Новая запись»: она занимает место карточки.
    private int TotalLines => Cards ? (_total + 1 + PerLine - 1) / PerLine : _total;
    private int FirstVisibleLine =>
        Math.Clamp((int)((ListScroll.Offset.Y - TopPad) / Pitch), 0, Math.Max(0, TotalLines - 1));

    // Первое чтение идет до того, как известны свойства и высота карточки: берем окно для карточек
    // со стандартными двумя свойствами. Выйдут ниже — недостающее дочитает первая же сверка окна.
    private int FirstTake()
    {
        if (!Cards) return WindowLines;
        var card = CollectionViewLayout.Card(ConstructorSettings.CardSize);
        var pitch = CollectionViewLayout.CardHeight(card, [false, false]) + CollectionViewLayout.CardGap;
        var lines = Math.Max(1, (int)Math.Ceiling(ListScroll.Viewport.Height / pitch) + 1) + 2 * CardBufferLines;
        return Math.Max(4, lines) * PerLine;
    }

    private int ColumnsNow(CardLayout card)
    {
        var width = ListScroll.Viewport.Width > 0 ? ListScroll.Viewport.Width : Bounds.Width;
        return width > 0 ? CollectionViewLayout.CardColumns(width, card.MinWidth) : 1;
    }

    // Ширина сетки поменялась (окно, страница записи): в ряду другое число карточек. Окно читается
    // заново от первой видимой записи, и она остается на месте.
    private void Relayout()
    {
        if (_plan is null || _repository is null) return;
        var columns = ColumnsNow(_plan.Options.Card);
        if (columns == _columns) return;
        var first = FirstVisibleLine * PerLine;
        _columns = columns;
        Reread(first);
    }


    // Окно записей [start, end) закрывает то, что видно на экране.
    private bool Covers(int start, int end)
    {
        var first = FirstVisibleLine;
        var firstRecord = first * PerLine;
        var endRecord = Math.Min(_total, (first + VisibleLines) * PerLine);
        return firstRecord >= start && (endRecord <= end || end >= _total);
    }

    private void UpdateWindow()
    {
        if (_repository is null || _plan is null || _total == 0 || _request is not null) return;
        if (Covers(_start, _end)) return;
        var first = FirstVisibleLine;
        var startLine = Math.Clamp(first - BufferLines, 0, Math.Max(0, TotalLines - WindowLines));
        _ = ReadWindowAsync(Math.Min(startLine * PerLine, _total), WindowLines * PerLine);
    }

    // Перечитать окно вокруг записи с номером first и оставить ее первой видимой: смена настроек,
    // выбора свойств или числа карточек в ряду. Остальные записи не читаются.
    private void Reread(int first)
    {
        if (_repository is null) return;
        var startLine = Math.Max(0, first / PerLine - BufferLines);
        if (_total > 0) startLine = Math.Min(startLine, Math.Max(0, TotalLines - WindowLines));
        _ = ReadWindowAsync(startLine * PerLine, WindowLines * PerLine, restoreRecord: first);
    }

    private void OnSettingsChanged()
    {
        if (_repository is null || _structure is null || _plan is null) return;
        var options = ViewOptions.Current(_mode);
        if (options == _plan.Options) return;
        var first = FirstVisibleLine * PerLine;
        if (Cards) _columns = ColumnsNow(options.Card);
        Reread(first);
    }

    // ── Чтение окна ───────────────────────────────────────────────────────────

    private async Task ReadWindowAsync(int start, int take, List<DbField>? fields = null, Vector? restoreOffset = null,
                                       int? restoreRecord = null, bool fresh = false, int attempt = 0)
    {
        if (_repository is not { } source) return;
        _retry = null;
        _request?.Cancel();
        var collection = _collectionId;
        using var request = new CancellationTokenSource();
        _request = request;
        var token = request.Token;
        var structure = fresh ? null : _structure;
        var options = ViewOptions.Current(_mode);
        var count = _total;
        var hasCursor = _cursors.TryGetValue(start, out var cursor);
        bool Current() => _request == request && !token.IsCancellationRequested &&
            ReferenceEquals(_repository, source) && collection == _collectionId && source.CanReadRelationCollection(collection);
        try
        {
            var page = await source.RelationWorkAsync(reader =>
            {
                reader.Permissions?.Demand(PermAction.ViewCollection, collection);
                var known = structure ?? ViewStructure.Read(reader, collection, fields);
                var plan = ViewPlan.For(known, options);
                var rows = hasCursor
                    ? reader.GetRecordsPageAfter(collection, cursor.Position, cursor.Id, take)
                    : reader.GetRecordsPage(collection, start, take, total: count > 0 ? count : null);
                token.ThrowIfCancellationRequested();
                return (Structure: known, Plan: plan, Rows: rows, Prepared: PreparedRow.Read(reader, rows, known, plan));
            }, token);
            if (!Current()) return;
            if (_cursors.Count > 512) _cursors.Clear();
            for (var i = 0; i < page.Rows.Count; i++)
                _cursors[start + i + 1] = (page.Rows[i].Position, page.Rows[i].Id!.Value);
            // Быстрая прокрутка: пока окно читалось, человек ушел дальше. Раскладывать его незачем —
            // сразу читаем то, что на экране сейчас; старые строки остаются на своем месте.
            if (!fresh && restoreOffset is null && restoreRecord is null && count > 0 && _plan is not null
                && page.Rows.Count == take && !Covers(start, start + take))
            {
                _request = null;
                UpdateWindow();
                return;
            }
            _structure = page.Structure;
            _plan = page.Plan;
            _start = start;
            _end = start + page.Rows.Count;
            if (page.Rows.Count < take || count == 0) _total = _end;
            _rows = page.Prepared;
            Render();
            // Первая порция видна до дорогого точного COUNT.
            if (count == 0 && page.Rows.Count == take)
            {
                var total = await source.RelationWorkAsync(r => r.CountRecords(collection), token);
                if (!Current()) return;
                _total = total;
                Render();
            }
            if (restoreOffset is { } saved)
            {
                ListScroll.UpdateLayout();
                ListScroll.Offset = saved;
            }
            else if (restoreRecord is { } first)
            {
                ListScroll.UpdateLayout();
                ListScroll.Offset = new Vector(ListScroll.Offset.X, first / PerLine * Pitch + (first > 0 ? TopPad : 0));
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
                    if (ReferenceEquals(_retry, ticket))
                        _ = ReadWindowAsync(start, take, fields, restoreOffset, restoreRecord, fresh, attempt + 1);
                }, TimeSpan.FromMilliseconds(500 << attempt));
            }
            else if (Logging.Diag.Throttle("list-retry:" + source.DbPath, TimeSpan.FromMinutes(1)))
                DbErrors.Notify?.Invoke("Не удалось прочитать список записей. Откройте коллекцию еще раз.");
        }
        finally { if (_request == request) _request = null; }
    }

    // ── Построение строк и карточек ──────────────────────────────────────────
    //
    // Строки и карточки создаются один раз на раскладку (набор свойств и настройки), их столько,
    // сколько помещается на экране. Записи стоят на поле по номеру, а элемент для записи — по
    // номеру по кругу (номер % число элементов): прокрутка на ряд меняет текст только у ряда,
    // вышедшего за экран, остальные не перекладываются. Лишние элементы скрыты, а не удалены.

    private object? _layoutKey;
    private IReadOnlyList<ViewLook> _looks = [];
    private readonly List<RecordView> _pool = [];
    private int _stamp;
    private Button? _listAdd, _cardAdd;

    private void Render()
    {
        if (_plan is not { } plan) return;
        var key = (plan.Options, string.Join("|", plan.Shown.Select(f => $"{f.Key}:{f.Field.Name}:{f.Field.FieldType}:{f.Field.IsDescription}")));
        if (!Equals(key, _layoutKey))
        {
            _layoutKey = key;
            _pool.Clear();
            RecordsPanel.Children.Clear();
            ListFooter.Children.Clear();
            _listAdd = _cardAdd = null;
            _looks = plan.Shown.Select(f => ViewLook.For(f, plan.Options.Names)).ToList();
        }
        ViewHost.Margin = Cards ? new Thickness(TopPad) : default;
        RecordsPanel.Set(plan.Pitch, PerLine, Cards ? TotalLines : _total);
        if (Cards)
        {
            ListFooter.IsVisible = false;
            if (_cardAdd is null)
            {
                _cardAdd = AddButton("viewCard", plan.CardHeight);
                RecordsPanel.Children.Add(_cardAdd);
            }
            ViewWindowPanel.SetIndex(_cardAdd, _total);
            _cardAdd.IsVisible = _end >= _total;
        }
        else
        {
            if (_listAdd is null)
            {
                _listAdd = AddButton("viewRow", plan.Pitch);
                ListFooter.Children.Add(_listAdd);
            }
            ListFooter.IsVisible = true;
        }
        ShowVisible();
    }

    // Показать записи окна, попавшие на экран (и ряд над и под ним).
    private void ShowVisible()
    {
        if (_plan is not { } plan || _rows.Count == 0 && _pool.Count == 0) return;
        var per = PerLine;
        var lines = VisibleLines + 2;
        var from = Math.Max(_start, Math.Max(0, FirstVisibleLine - 1) * per);
        var to = Math.Min(_end, from / per * per + lines * per);
        // Элементов не меньше, чем записей на экране: тогда номера по кругу не совпадают.
        var needed = to - from;
        if (_pool.Count < needed)
        {
            var added = new List<Control>();
            while (_pool.Count < needed)
            {
                RecordView view = Cards ? new CardView(this, plan, _looks) : new RowView(this, plan, _looks);
                _pool.Add(view);
                added.Add(view.Root);
            }
            RecordsPanel.Children.InsertRange(0, added);
        }
        var stamp = ++_stamp;
        var current = _panelOpen ? _current : null;
        for (var i = from; i < to; i++)
        {
            var view = _pool[i % _pool.Count];
            view.Show(_rows[i - _start], i, current);
            view.Stamp = stamp;
        }
        foreach (var view in _pool)
            if (view.Stamp != stamp) view.Hide();
    }

    // Кнопка записи: щелчок открывает, правый щелчок — меню. Номер записи меняется при прокрутке.
    private Button RecordButton(string kind, double height, Func<int> id)
    {
        var button = new Button { Height = height, IsVisible = false };
        button.Classes.Add(kind);
        button.Click += (_, _) => RecordClicked?.Invoke(this, id());
        button.ContextRequested += (_, e) =>
        {
            e.Handled = true;
            RecordMenu(id()).Open(button);
        };
        return button;
    }

    // Строка или карточка. Помнит, какую запись показывает: повторный показ той же ничего не меняет.
    private abstract class RecordView
    {
        public Button Root { get; protected init; } = null!;
        public int Stamp;
        protected int Id;
        private PreparedRow? _row;
        private int _index = -1;

        public void Show(PreparedRow row, int index, int? current)
        {
            if (!ReferenceEquals(row, _row) || index != _index)
            {
                _row = row;
                _index = index;
                Id = row.Id;
                Root.Tag = row.Id;
                ViewWindowPanel.SetIndex(Root, index);
                Fill(row, index);
            }
            MarkCurrent(current);
            Root.IsVisible = true;
        }

        public void MarkCurrent(int? current) => Root.Classes.Set("current", _row is not null && _row.Id == current);

        public void Hide()
        {
            _row = null;
            _index = -1;
            Root.Tag = null;
            Root.IsVisible = false;
        }

        protected abstract void Fill(PreparedRow row, int index);
    }

    private sealed class RowView : RecordView
    {
        private readonly ViewText _title;
        private readonly ViewText? _description;
        private readonly CellView[] _cells;
        private readonly bool _stripes;

        public RowView(ConstructorListView owner, ViewPlan plan, IReadOnlyList<ViewLook> looks)
        {
            Root = owner.RecordButton("viewRow", plan.Pitch, () => Id);
            _stripes = plan.Options.Stripes;
            var panel = new ViewRowPanel { Widths = looks.Select(l => l.ListWidth).ToArray() };
            _title = Text("");
            if (plan.DescriptionUnder)
            {
                _description = new ViewText
                {
                    LineHeight        = CollectionViewLayout.ListDescriptionExtra,
                    Foreground        = AppTheme.Brush("BrushSecondaryText"),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                _description.Bind(ViewText.FontSizeProperty, _description.GetResourceObservable("FontSizeSmall"));
                panel.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { _title, _description } });
            }
            else panel.Children.Add(_title);
            _cells = looks.Select(l => new CellView(l, null)).ToArray();
            foreach (var cell in _cells) panel.Children.Add(cell.Root);
            Root.Content = panel;
        }

        protected override void Fill(PreparedRow row, int index)
        {
            Root.Classes.Set("stripe", index % 2 == 1 && _stripes);
            _title.Text = row.Title;
            if (_description is not null) _description.Text = row.Description;
            for (var i = 0; i < _cells.Length; i++) _cells[i].Show(row.Values[i], "");
        }
    }

    private sealed class CardView : RecordView
    {
        private readonly ViewText _title;
        private readonly ViewCardBody _body;
        private readonly CellView[] _cells;
        private readonly string _empty;
        private readonly bool _stripe;

        public CardView(ConstructorListView owner, ViewPlan plan, IReadOnlyList<ViewLook> looks)
        {
            var card = plan.Options.Card;
            Root = owner.RecordButton("viewCard", plan.CardHeight, () => Id);
            _empty = plan.Options.EmptyDash ? "—" : "";
            _stripe = plan.Options.Stripe;
            _title = new ViewText
            {
                FontWeight = FontWeight.Bold,
                Foreground = AppTheme.Brush("BrushHeading"),
                LineHeight = CollectionViewLayout.CardTitleLine,
                MaxLines   = card.TitleLines,
                Height     = card.TitleLines * CollectionViewLayout.CardTitleLine,
                Wrap       = card.TitleLines > 1,
            };
            _title.Bind(ViewText.FontSizeProperty, _title.GetResourceObservable("FontSizeH3"));
            _body = new ViewCardBody { Children = { _title } };
            _cells = looks.Select(l => new CellView(l, card)).ToArray();
            foreach (var cell in _cells) _body.Children.Add(cell.Root);
            Root.Content = _body;
        }

        protected override void Fill(PreparedRow row, int index)
        {
            _title.Text = row.Title;
            _body.ShowStripe(_stripe && row.Status.Length > 0 ? AppTheme.Brush(StatusTone(row.Status).Stripe) : null);
            for (var i = 0; i < _cells.Length; i++) _cells[i].Show(row.Values[i], _empty);
        }
    }

    // Значение свойства: подпись (значок или название) и текст; статус и список — плашкой. Пустое
    // значение без прочерка скрыто: в строке списка ячейка пуста, на карточке свойства ниже
    // поднимаются, а высота карточки не меняется.
    private sealed class CellView
    {
        public readonly ViewCell Root;
        private readonly bool _pill, _status;

        public CellView(ViewLook look, CardLayout? card)
        {
            var onCardText = look.Field.IsDescription && card is not null;
            _pill = look.Pill;
            _status = look.Field.FieldType == "status";
            Root = new ViewCell
            {
                Lead       = look.Icon is not null ? ViewLead.Icon : look.Field.IsDescription ? ViewLead.BeforeText : ViewLead.Name,
                Icon       = look.Icon,
                IconBrush  = look.IconBrush,
                IconStroke = Resource("IconStrokeMedium", 1.6),
                Name       = look.Icon is null ? look.Name : null,
                NameBrush  = AppTheme.Brush("BrushSecondaryText"),
                Wrap       = onCardText,
                MaxLines   = onCardText ? card!.DescriptionLines : 1,
                LineHeight = onCardText ? CollectionViewLayout.CardTextLine : double.NaN,
                Height     = card is null ? double.NaN
                    : onCardText ? card.DescriptionLines * CollectionViewLayout.CardTextLine + CollectionViewLayout.CardTextExtra
                    : CollectionViewLayout.CardPropertyLine,
                Margin     = onCardText ? new Thickness(0, 2, 0, 0) : default,
                VerticalAlignment = card is null ? VerticalAlignment.Center : VerticalAlignment.Top,
            };
        }

        public void Show(string text, string empty)
        {
            if (text.Length == 0 && empty.Length == 0)
            {
                Root.IsVisible = false;
                return;
            }
            Root.IsVisible = true;
            if (_pill && text.Length > 0)
            {
                var (bg, fg) = StatusTone(_status ? text : "").Pill;
                Root.Pill = AppTheme.Brush(bg);
                Root.Foreground = AppTheme.Brush(fg);
            }
            else
            {
                Root.Pill = null;
                Root.Foreground = AppTheme.Brush(text.Length > 0 ? "BrushPrimaryText" : "BrushSecondaryText");
            }
            Root.Text = text.Length > 0 ? text : empty;
        }
    }

    private static ViewText Text(string text) => new()
    {
        Text              = text,
        Foreground        = AppTheme.Brush("BrushPrimaryText"),
        VerticalAlignment = VerticalAlignment.Center,
    };

    private Button AddButton(string kind, double height)
    {
        var button = new Button { Height = height };
        button.Classes.Add(kind);
        button.Classes.Add("add");
        var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        if (Application.Current?.TryFindResource("IconPlus", out var plus) == true && plus is Geometry geometry)
        {
            var icon = MenuIcons.StrokeIcon(geometry, Brushes.Transparent);
            icon.Width = icon.Height = 16;
            if (icon.Child is Canvas { Children: [Avalonia.Controls.Shapes.Path path] })
                path.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty, button.GetObservable(ForegroundProperty));
            label.Children.Add(icon);
        }
        label.Children.Add(new TextBlock { Text = "Новая запись", VerticalAlignment = VerticalAlignment.Center });
        button.Content = label;
        button.Click += (_, _) => RecordCreateRequested?.Invoke(this, EventArgs.Empty);
        return button;
    }

    private ContextMenu RecordMenu(int id)
    {
        var open = new MenuItem { Header = "Открыть" };
        open.Click += (_, _) => RecordClicked?.Invoke(this, id);
        var create = new MenuItem { Header = MenuIcons.CreateRecordHeader() };
        create.Click += (_, _) => RecordCreateRequested?.Invoke(this, EventArgs.Empty);
        var delete = new MenuItem { Header = MenuIcons.DeleteHeader() };
        delete.Click += (_, _) => RecordDeleteRequested?.Invoke(this, id);
        return new ContextMenu { Items = { open, create, new Separator(), delete } };
    }

    // Плашка статуса — тех же цветов, что стадия задачи; полоса карточки — цвета ее текста.
    private static ((string Bg, string Fg) Pill, string Stripe) StatusTone(string status) => status switch
    {
        ConstructorRepository.TaskStatusActive => (("BrushAccentLight", "BrushLink"), "BrushAccent"),
        ConstructorRepository.TaskStatusDone   => (("BrushGreenLight", "BrushGreen"), "BrushGreen"),
        _                                      => (("BrushSecondaryBg", "BrushSecondaryText"), "BrushLineStrong"),
    };

    private static T Resource<T>(string key, T fallback) =>
        Application.Current?.TryFindResource(key, out var value) == true && value is T typed ? typed : fallback;

    // ── Выбор свойств ─────────────────────────────────────────────────────────

    /// <summary>Окно «Свойства в списке / на карточке» у кнопки навбара.</summary>
    public void ShowPropertyPicker(Control anchor)
    {
        if (_structure is null || _plan is null || _repository is null) return;
        new ViewPropertiesFlyout(this).ShowAt(anchor);
    }

    // Состояние окна: все свойства в порядке столбцов, показанные и предел.
    internal (IReadOnlyList<DbField> Options, IReadOnlyList<string> Shown, int Limit, string Title, string TitleLabel)? PickerState()
    {
        if (_structure is not { } structure || _plan is not { } plan) return null;
        var options = ViewPlan.Available(structure, plan.Options).Select(f => f.Field).ToList();
        return (options, plan.Shown.Select(f => f.Field.Id!.Value.ToString()).ToList(), plan.Options.Limit,
                Cards ? "Свойства на карточке" : "Свойства в списке", structure.TitleLabel);
    }

    /// <summary>Отметить или снять свойство. false — больше предела отметить нельзя.</summary>
    internal bool ToggleProperty(string key, bool on)
    {
        if (PickerState() is not { } state) return false;
        var keys = state.Options.Select(f => f.Id!.Value.ToString()).ToList();
        if (CollectionViewProperties.Toggle(keys, state.Shown, key, on, state.Limit) is not { } next) return false;
        ApplyChoice(next.ToHashSet());
        return true;
    }

    /// <summary>«Сбросить»: выбора нет — снова статус и дата.</summary>
    internal void ResetProperties() => ApplyChoice(null);

    // Выбор виден сразу: окно перечитывается с новым набором, а запись в базу идет следом в фоне.
    private void ApplyChoice(IReadOnlySet<string>? chosen)
    {
        if (_structure is not { } structure || _repository is not { } source) return;
        var marks = Cards ? structure.Marks with { Cards = chosen } : structure.Marks with { List = chosen };
        _structure = structure with { Marks = marks };
        var first = FirstVisibleLine * PerLine;
        _plan = ViewPlan.For(_structure, ViewOptions.Current(_mode));
        Reread(first);
        Save(new PendingChoice(source, _collectionId, _mode, chosen?.ToList()));
    }

    private sealed record PendingChoice(ConstructorRepository Source, int Collection, string View, List<string>? Keys);
    private PendingChoice? _pending;
    private bool _saving;

    // Записи идут по одной и только последняя из накопленных: быстрые щелчки не выстраивают очередь.
    private async void Save(PendingChoice choice)
    {
        _pending = choice;
        if (_saving) return;
        _saving = true;
        try
        {
            while (_pending is { } next)
            {
                _pending = null;
                try
                {
                    await next.Source.StructureWriteAsync(r =>
                    {
                        if (next.Keys is null) r.ResetViewProperties(next.Collection, next.View);
                        else r.SaveViewProperties(next.Collection, next.View, next.Keys);
                    });
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    DbErrors.HandleAction(ex, next.Source.DbPath);
                    // Выбор не записан: показываем то, что в базе.
                    if (ReferenceEquals(next.Source, _repository) && next.Collection == _collectionId && next.View == _mode)
                        Load(next.Source, next.Collection, mode: _mode);
                }
            }
        }
        finally { _saving = false; }
    }

    // ── Данные вида ───────────────────────────────────────────────────────────

    /// <summary>Свойства коллекции, их порядок как у столбцов таблицы и выбор видов.</summary>
    private sealed record ViewStructure(
        IReadOnlyList<ViewField> Fields,
        IReadOnlyList<string> Defaults,
        ConstructorRepository.ViewPropertyMarks Marks,
        string TitleLabel,
        int? DescriptionId,
        int? StatusId)
    {
        public static ViewStructure Read(ConstructorRepository reader, int collection, List<DbField>? fields)
        {
            fields ??= reader.GetFields(collection);
            var own = fields.Where(f => f.Id.HasValue && f.FieldType != "markdown").ToList();
            var order = reader.GetColumnOrder(collection);
            // Порядок столбцов таблицы: позиция из column_meta, иначе стандарт (поле — 3000 + Position).
            var ordered = own.OrderBy(f => order.TryGetValue(f.Id!.Value.ToString(), out var p) ? p : 3000 + f.Position)
                             .Select(ViewField.Of).ToList();
            var names = reader.GetSystemFieldNames(collection);
            return new ViewStructure(ordered, CollectionViewProperties.Defaults(own), reader.GetViewProperties(collection),
                names.GetValueOrDefault(TableRowVm.TitleKey, "Название"),
                own.FirstOrDefault(f => f.IsDescription)?.Id,
                own.OrderBy(f => f.Position).ThenBy(f => f.Id).FirstOrDefault(f => f.FieldType == "status")?.Id);
        }
    }

    /// <summary>Свойство и то, что нужно для его текста, — разобрано один раз.</summary>
    private sealed record ViewField(DbField Field, string Key, NumberFormat Format, string Separator, string RelationSeparator)
    {
        public static ViewField Of(DbField f) => new(f, f.Id!.Value.ToString(), NumberFormatValue.FromConfig(f.ConfigJson),
            MultiSelectValue.SeparatorFromConfig(f.ConfigJson),
            f.FieldType == "relation" ? RelationConfig.FromConfig(f.ConfigJson)?.SeparatorString ?? ", " : ", ");
    }

    /// <summary>Настройки раздела, с которыми построен вид. Сравниваются целиком: изменилось хоть
    /// что-то — окно перечитывается.</summary>
    private sealed record ViewOptions(string Mode, int Limit, int ListHeight, bool DescriptionUnder, bool Stripes,
                                      CardLayout Card, bool EmptyDash, bool Stripe, bool Names)
    {
        public static ViewOptions Current(string mode)
        {
            var card = CollectionViewLayout.Card(ConstructorSettings.CardSize);
            var cards = mode == CollectionViewLayout.Cards;
            return new(mode, cards ? card.Limit : ConstructorSettings.ListProperties, ConstructorSettings.ListRowHeight,
                !cards && ConstructorSettings.ListDescription, ConstructorSettings.ListStripes, card,
                ConstructorSettings.CardEmptyDash, cards && ConstructorSettings.CardStatusStripe, ConstructorSettings.PropertyNames);
        }
    }

    /// <summary>Что показано: свойства по выбору и пределу, высота строки или карточки.</summary>
    private sealed record ViewPlan(ViewOptions Options, IReadOnlyList<ViewField> Shown, double CardHeight, double Pitch,
                                   int? DescriptionUnderId, int? StatusId)
    {
        public bool DescriptionUnder => Options.DescriptionUnder;

        // Описание под названием стоит на своем месте: отдельным столбцом его тогда не выбрать.
        public static IReadOnlyList<ViewField> Available(ViewStructure structure, ViewOptions options) =>
            structure.Fields.Where(f => !(options.DescriptionUnder && f.Field.IsDescription)).ToList();

        public static ViewPlan For(ViewStructure structure, ViewOptions options)
        {
            var available = Available(structure, options);
            var cards = options.Mode == CollectionViewLayout.Cards;
            var shownKeys = CollectionViewProperties.Shown(available.Select(f => f.Key).ToList(),
                cards ? structure.Marks.Cards : structure.Marks.List, structure.Defaults, options.Limit).ToHashSet();
            var shown = available.Where(f => shownKeys.Contains(f.Key)).ToList();
            var cardHeight = CollectionViewLayout.CardHeight(options.Card, shown.Select(f => f.Field.IsDescription).ToList());
            var pitch = cards ? cardHeight + CollectionViewLayout.CardGap
                : CollectionViewLayout.ListRowHeight(options.ListHeight, options.DescriptionUnder);
            return new(options, shown, cardHeight, pitch,
                options.DescriptionUnder ? structure.DescriptionId : null, options.Stripe ? structure.StatusId : null);
        }
    }

    /// <summary>Запись окна готовым текстом: название, значения показанных свойств по порядку,
    /// описание под названием и статус для полосы карточки.</summary>
    private sealed record PreparedRow(int Id, string Title, IReadOnlyList<string> Values, string Description, string Status)
    {
        // Длинное описание размечать целиком незачем: видна одна-три строки.
        private const int DescriptionChars = 2000;

        public static IReadOnlyList<PreparedRow> Read(ConstructorRepository reader, List<DbRecord> rows,
                                                      ViewStructure structure, ViewPlan plan)
        {
            if (rows.Count == 0) return [];
            var ids = rows.Select(r => r.Id!.Value).ToArray();
            var valueIds = plan.Shown.Where(f => !FieldTypeInfo.IsRelation(f.Field.FieldType)
                                                 && !FieldTypeInfo.IsAuditComputed(f.Field.FieldType))
                .Select(f => f.Field.Id!.Value)
                .Concat(new[] { plan.DescriptionUnderId, plan.StatusId }.OfType<int>())
                .Distinct().ToList();
            var values = valueIds.Count > 0 ? reader.GetFieldValuesBatch(ids, valueIds) : [];
            var links = plan.Shown.Where(f => FieldTypeInfo.IsRelation(f.Field.FieldType))
                .ToDictionary(f => f.Field.Id!.Value, f => reader.GetRelationLinksBatch(f.Field.Id!.Value, ids));
            var result = new List<PreparedRow>(rows.Count);
            foreach (var row in rows)
            {
                var id = row.Id!.Value;
                var own = values.GetValueOrDefault(id);
                string Raw(int field) => own?.GetValueOrDefault(field) ?? "";
                var texts = new string[plan.Shown.Count];
                for (var i = 0; i < texts.Length; i++)
                {
                    var f = plan.Shown[i];
                    var type = f.Field.FieldType;
                    texts[i] = FieldTypeInfo.IsRelation(type)
                        ? CollectionViewText.OneLine(string.Join(f.RelationSeparator,
                            links[f.Field.Id!.Value].GetValueOrDefault(id, []).Select(l => l.Display)))
                        : FieldTypeInfo.IsAuditComputed(type)
                        ? CollectionViewText.Value(type, FieldTypeInfo.ComputedValue(row, type), f.Format, f.Separator)
                        : f.Field.IsDescription ? Plain(Raw(f.Field.Id!.Value))
                        : CollectionViewText.Value(type, Raw(f.Field.Id!.Value), f.Format, f.Separator);
                }
                result.Add(new PreparedRow(id, row.DisplayTitle, texts,
                    plan.DescriptionUnderId is { } d ? Plain(Raw(d)) : "",
                    plan.StatusId is { } s ? Raw(s) : ""));
            }
            return result;
        }

        private static string Plain(string markdown) =>
            CollectionViewText.OneLine(MarkdownUtils.StripMarkdown(
                markdown.Length > DescriptionChars ? markdown[..DescriptionChars] : markdown));
    }

    /// <summary>Как выглядит свойство в строке и на карточке: подпись перед значением, плашка,
    /// ширина столбца списка. Значки и кисти берутся на UI-потоке.</summary>
    private sealed record ViewLook(DbField Field, Geometry? Icon, IBrush? IconBrush, string? Name, bool Pill, double ListWidth)
    {
        public static ViewLook For(ViewField view, bool names)
        {
            var f = view.Field;
            var person = f.FieldType is "user" or "created_by" or "updated_by";
            var pill = f.FieldType is "status" or "select";
            // У свойств-пользователей значок один на всех: различает их название, и при значках тоже.
            // Статус узнается по самой плашке, значок ему не нужен.
            var iconKey = names || person || pill ? null : FieldTypeIcons.KeyForType(f.FieldType);
            var icon = iconKey is null ? null : FieldTypeIcons.ForType(f.FieldType);
            var name = names ? f.Name + ":" : person ? f.Name : null;
            var width = (f.IsDescription ? 240 : f.FieldType switch
            {
                "status" or "select"         => 116,
                "number" or "rollup"         => 72,
                "date" or "created_at" or "updated_at" => 136,
                "file"                       => 88,
                "checkbox"                   => 56,
                "date_period"                => 120,
                _ when person                => 176,
                _                            => 160,
            }) + (names && !person ? f.Name.Length * 7 + 12 : 0);
            return new(f, icon, icon is null ? null : AppTheme.Brush(FieldTypeIcons.BrushKey(iconKey)), name, pill, width);
        }
    }
}
