using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SmartBase.Controls.Components;
using SmartBase.Controls.Dialogs;
using SmartBase.Core.Models;
using SmartBase.Database.Repositories;
using SmartBase.Utils;
using SmartBase.ViewModels.ConstructorDb;

namespace SmartBase.Views.ConstructorDb;

/// <summary>
/// Виды коллекции «Список» и «Карточки». Записи читаются окнами в фоне, как страницы таблицы:
/// название и только показанные свойства, уже готовым текстом. Высота строки и карточки одна на
/// весь вид и известна до чтения (<see cref="CollectionViewLayout"/>), поэтому полная высота
/// прокрутки задает арифметика, а созданы и разложены только видимые строки или ряды карточек.
/// Запись, которую еще не прочитали (быстрая прокрутка, открытие), стоит на своем месте строкой
/// «Загрузка…», как в таблице: пустого места на экране нет.
///
/// С записями вид работает так же, как столбец «№» таблицы: щелчок выделяет и открывает запись,
/// Ctrl или Shift — добавляют или убирают ее из выделения, Ctrl+Shift — диапазон от последней
/// выделенной; меню и сочетания клавиш те же (<see cref="ShortcutSettings"/>) и применяются ко
/// всему выделению. Какие свойства показать, человек выбирает окном у кнопки навбара
/// (<see cref="ShowPropertyPicker"/>); как показать — «Настройки → Конструктор базы данных».
/// </summary>
public partial class ConstructorListView : UserControl
{
    public event EventHandler<int>? RecordClicked;
    public event EventHandler<(bool Open, int? AfterId)>? RecordCreateRequested;
    public event EventHandler<IReadOnlyList<int>>? RecordsDeleteRequested;
    public event EventHandler<IReadOnlyList<int>>? RecordDuplicateRequested;
    public event EventHandler<IReadOnlyList<int>>? RecordRelocateRequested;
    public event EventHandler? RecordDisplayRequested;
    /// <summary>Видимые записи для нижней панели («41 – 60 из 600 000»), как у таблицы.</summary>
    public event EventHandler<TableViewportRange>? VisibleRangeChanged;

    private ConstructorRepository? _repository;
    private int _collectionId;
    private string _mode = CollectionViewLayout.List;

    // Что знает вид о коллекции (свойства, порядок столбцов, выбор, оформление) и что показывает.
    private ViewStructure? _structure;
    private ViewPlan? _plan;
    private IReadOnlyList<PreparedRow> _rows = [];

    private const int ListBufferLines = 16, CardBufferLines = 3;
    private int _start, _end, _total;
    private bool _counted;   // _total — точное число записей, а не оценка
    private int _columns = 1;   // карточек в ряду
    private CancellationTokenSource? _request;
    private bool _attached;
    private long? _lastJump;
    private IDisposable? _scrollWait;
    private readonly OpeningTimer _openingTimer = new();
    private object? _retry;   // назначенный повтор; снимается любым новым чтением
    private readonly Dictionary<int, (int Position, int Id)> _cursors = [];

    // Выделение — по id записи, как в таблице: после правок и прокрутки оно следует за записью.
    private readonly List<int> _selection = [];
    private readonly HashSet<int> _selected = [];
    private int _anchorIndex = -1;   // последняя выделенная щелчком: от нее Ctrl+Shift берет диапазон
    private int _focusIndex = -1;    // от нее ходят стрелки

    // Открытая на странице справа запись подсвечена, пока страница открыта.
    private int? _current;
    private bool _panelOpen;
    private TableViewportRange _range = TableViewportRange.Empty;

    public ConstructorListView()
    {
        InitializeComponent();
        ListScroll.ScrollChanged += (_, e) =>
        {
            if (e.ViewportDelta.X != 0 && _mode == CollectionViewLayout.Cards) Relayout();
            if (e.ViewportDelta.X != 0) UpdateRowScroll();
            ShowVisible();
            TrackJump(e.OffsetDelta.Y);
            UpdateWindow();
            RecordsPanel.InvalidateLines();
        };
        RowScrollBar.ValueChanged += (_, e) => ShiftRows(e.NewValue);
        // Колесо с Shift и горизонтальная прокрутка тачпада листают свойства «Списка».
        ListScroll.AddHandler(PointerWheelChangedEvent, OnRowWheel, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    // Статическое событие удерживало закрытое окно со всеми его строками.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        ConstructorSettings.Changed += QueueSettings;
        OnSettingsChanged();
        UpdateWindow();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ConstructorSettings.Changed -= QueueSettings;
        _attached = false;
        StopScrollWait();
        _lastJump = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void QueueSettings()
    {
        Dispatcher.UIThread.Post(OnSettingsChanged);
    }

    /// <summary>Показанный вид: <see cref="CollectionViewLayout.List"/> или <see cref="CollectionViewLayout.Cards"/>.</summary>
    public string Mode => _mode;

    internal event Action<ConstructorRepository, int>? RecordsWritten;

    // При открытии сразу списком таблица еще не строилась. Панели записи нужны все
    // свойства коллекции в порядке таблицы, включая не выбранные для показа в списке.
    internal IReadOnlyList<(string Key, string Name)> Columns => _structure?.Columns ?? [];
    internal RowStyle ColumnStyle(string key) => _structure?.ColumnStyles.GetValueOrDefault(key) ?? default;

    /// <summary>Вид прочитал коллекцию: окно выбора свойств можно открыть.</summary>
    public bool HasProperties => _structure is not null && _repository is not null;

    /// <summary>Выделенные записи в порядке выделения.</summary>
    public IReadOnlyList<int> SelectedRecordIds => _selection;

    /// <summary>Сколько записей знает вид (точно или по оценке): подсказка другому виду при смене.</summary>
    public int KnownCount => _repository is null ? 0 : _total;

    /// <summary>
    /// Открыть коллекцию в виде. Строки «Загрузка…» стоят на экране сразу, данные подставляются
    /// по мере чтения. Та же коллекция в том же виде перечитывается на месте (<see cref="Refresh"/>):
    /// прокрутка и выделение остаются, ничего не мелькает. <paramref name="countHint"/> — сколько
    /// записей ожидать, пока точное число не посчитано (оценка снимка или прежнего вида).
    /// </summary>
    public void Load(ConstructorRepository repository, int collectionId, CollectionOpenSnapshot? snapshot = null,
                     string? mode = null, int? countHint = null,
                     (bool Hidden, Task<int> Count)? tableCount = null)
    {
        mode = mode == CollectionViewLayout.Cards ? CollectionViewLayout.Cards
             : mode == CollectionViewLayout.List ? CollectionViewLayout.List : _mode;
        var sameCollection = ReferenceEquals(repository, _repository) && collectionId == _collectionId;
        if (sameCollection && mode == _mode && _plan is not null)
        {
            // Первое окно еще читается (коллекцию открыли, снимок пришел следом) — ждем его.
            if (!_plan.Provisional) Refresh();
            return;
        }
        // Та же коллекция в другом виде («Список» ↔ «Карточки»): число записей, свойства коллекции
        // и начатый подсчет уже есть — новый вид сразу строит свои строки или карточки, а не
        // заглушки, и не ждет второго подсчета.
        var selection = sameCollection ? _selection.ToList() : [];
        var (known, counted) = sameCollection ? (_total, _counted) : (0, false);
        var (structure, counting) = sameCollection ? (_structure, _counting) : (null, null);
        Clear();
        _mode = mode;
        _openingTimer.Start(Cards ? "Карточки" : "Список", records: true);
        _repository = repository;
        _collectionId = collectionId;
        // Первый кадр таблицы мог уже запустить тот же COUNT. Для другой коллекции
        // или другой видимости переиспользовать результат нельзя.
        _counting = tableCount is { } pending
            ? (repository, collectionId, pending.Hidden, pending.Count) : counting;
        Select(selection);
        _columns = ColumnsNow(CollectionViewLayout.Card(ConstructorSettings.CardSize));
        // Точное число прежнего вида лучше оценки снимка.
        if (known > 0 && counted) (_total, _counted) = (known, true);
        else if (snapshot is not null)
        {
            _total = snapshot.RecordCount;
            _counted = !snapshot.CountIsEstimate;
        }
        else if (known > 0) _total = known;
        else if (countHint is > 0) _total = countHint.Value;
        ListScroll.Offset = default;
        _structure = structure;
        _plan = structure is not null ? ViewPlan.For(structure, ViewOptions.Current(_mode))
                                      : ViewPlan.Placeholder(ViewOptions.Current(_mode));
        // Чтение и создание строк «Загрузка…» идут одновременно.
        _ = ReadWindowAsync(0, FirstTake(), fields: snapshot?.Fields, fresh: structure is null);
        if (_end == 0 && _request is not null) Render();
    }

    /// <summary>
    /// Перечитать открытое на месте: правка записи, создание, удаление, чужие правки. Старые строки
    /// остаются на экране, пока не пришли новые, прокрутка не сдвигается. <paramref name="countDelta"/>
    /// — на сколько изменилось число записей (своя операция его знает); null — посчитать заново.
    /// <paramref name="select"/> — выделить эти записи; <paramref name="reveal"/> — номер записи,
    /// которая должна остаться на экране (новая запись у плитки «Новая запись»).
    /// </summary>
    public void Refresh(int? countDelta = 0, IReadOnlyList<int>? select = null, int? reveal = null)
    {
        if (_repository is null) return;
        var total = countDelta is { } delta && _counted ? Math.Max(0, _total + delta) : (int?)null;
        if (select is not null) Select(select);
        var start = Math.Max(0, FirstVisibleLine - BufferLines) * PerLine;
        _ = ReadWindowAsync(start, WindowLines * PerLine, fresh: true, inPlace: true, total: total, reveal: reveal);
    }

    // При вводе в панели записи имена, порядок свойств и число записей прежние.
    // Повторно читаем значения окна, сохраняя в том числе еще не записанный выбор свойств.
    internal void RefreshValues()
    {
        if (_structure is null || !_counted) { Refresh(); return; }
        var start = Math.Max(0, FirstVisibleLine - BufferLines) * PerLine;
        _ = ReadWindowAsync(start, WindowLines * PerLine);
    }

    /// <summary>
    /// Создана запись: в конце она встает на место «Новой записи» (та сдвигается дальше), после
    /// записи из меню — под ней. Прокрутка остается, пока новая запись на экране; новая выделена.
    /// </summary>
    public void RecordAdded(int id, int? afterId)
    {
        int? index = afterId is { } after ? IndexOf(after) + 1 : _counted ? _total : null;
        Refresh(1, select: [id], reveal: index);
        _anchorIndex = _focusIndex = index ?? -1;
    }

    public void Clear()
    {
        _openingTimer.Cancel();
        StopScrollWait();
        _lastJump = null;
        _request?.Cancel();
        _request = null;
        _pendingShow = null;
        _retry = null;
        _repository = null;
        _collectionId = _start = _end = _total = 0;
        _counted = false;
        _structure = null;
        _plan = null;
        _counting = null;
        _rows = [];
        _cursors.Clear();
        _selection.Clear();
        _selected.Clear();
        _anchorIndex = _focusIndex = -1;
        // Строки и карточки остаются для следующего показа с тем же набором свойств.
        foreach (var view in _pool) view.Hide();
        if (_addTile is not null) _addTile.IsVisible = false;
        RecordsPanel.Set(RecordsPanel.Pitch, 1, 0);
        SetRange(TableViewportRange.Empty);
    }

    /// <summary>Запись открыта на странице справа (или страница закрыта): подсветить ее.</summary>
    public void SetCurrentRecord(int? recordId, bool panelOpen)
    {
        if (_current == recordId && _panelOpen == panelOpen) return;
        _current = recordId;
        _panelOpen = panelOpen;
        Restyle();
    }

    /// <summary>Для стендов: окно записей, высота ряда, карточек в ряду, показанные свойства, сколько
    /// элементов создано и видно, сколько из видимых — «Загрузка…», сколько мест на экране пусто.</summary>
    internal (int Start, int End, int Total, double Pitch, int Columns, IReadOnlyList<string> Shown, bool Busy, int Created,
              int Visible, int Loading, int Blank) Probe =>
        (_start, _end, _total, Pitch, PerLine, _plan is { Provisional: false } p ? p.Shown.Select(f => f.Field.Name).ToList() : [],
         _request is not null || _scrollWait is not null, _pool.Count, _pool.Count(v => v.Root.IsVisible), _pool.Count(v => v.Root.IsVisible && v.Id == 0),
         BlankOnScreen());

    // Места на экране, где не стоит ни запись, ни «Загрузка…».
    private int BlankOnScreen()
    {
        if (_plan is null || DisplayTotal == 0 || ListScroll.Viewport.Height <= 0) return 0;
        var per = PerLine;
        var top = ListScroll.Offset.Y - TopPad;
        var first = Math.Max(0, (int)Math.Floor(top / Pitch)) * per;
        var last = Math.Min(DisplayTotal, (int)Math.Ceiling((top + ListScroll.Viewport.Height) / Pitch) * per);
        var shown = _pool.Where(v => v.Root.IsVisible).Select(v => v.Index).ToHashSet();
        var blank = 0;
        for (var i = first; i < last; i++)
            if (!shown.Contains(i)) blank++;
        return blank;
    }

    // ── Раскладка ─────────────────────────────────────────────────────────────

    private bool Cards => _mode == CollectionViewLayout.Cards;
    private int PerLine => Cards ? Math.Max(1, _columns) : 1;
    private double Pitch => _plan?.Pitch ?? ConstructorSettings.ListRowHeight;
    // Поле вокруг сетки карточек: 10 у сетки и 6 у каждой карточки дают 16 до края и 12 между ними.
    private double TopPad => Cards ? 10 : 0;
    private int VisibleLines => Math.Max(1, (int)Math.Ceiling(ListScroll.Viewport.Height / Pitch) + 1);
    private int BufferLines => Cards ? CardBufferLines : ListBufferLines;
    private int WindowLines => Math.Max(Cards ? 4 : 64, VisibleLines + 2 * BufferLines);
    // Пока число записей неизвестно (первое окно еще читается), на экране — строки «Загрузка…».
    private int DisplayTotal => _counted || _total > 0 ? _total : VisibleLines * PerLine;
    // В конце строка или плитка «Новая запись»: она занимает место записи. Пока число записей не
    // известно точно, ее нет — иначе она стояла бы посреди строк «Загрузка…».
    private bool AddShown => _counted && _plan is { Provisional: false };
    private int TotalLines => (DisplayTotal + (AddShown ? 1 : 0) + PerLine - 1) / PerLine;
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
    // заново, и на месте остается запись, с которой работает человек (открытая или выделенная), а
    // если ее не видно — первая видимая.
    private void Relayout()
    {
        if (_plan is null || _repository is null) return;
        var columns = ColumnsNow(_plan.Options.Card);
        if (columns == _columns) return;
        var anchor = AnchorIndex();
        var shift = anchor / PerLine * Pitch - (ListScroll.Offset.Y - TopPad);
        _columns = columns;
        Reread(anchor, shift);
    }

    // Запись, которая должна остаться на месте при смене раскладки.
    private int AnchorIndex()
    {
        var first = FirstVisibleLine * PerLine;
        var last = Math.Min(DisplayTotal, first + VisibleLines * PerLine);
        foreach (var id in _current is { } open ? new[] { open }.Concat(_selection) : _selection)
            if (IndexOf(id) is { } index && index >= first && index < last) return index;
        return first;
    }

    private int? IndexOf(int id)
    {
        for (var i = 0; i < _rows.Count; i++)
            if (_rows[i].Id == id) return _start + i;
        return null;
    }

    // Окно записей [start, end) закрывает то, что видно на экране.
    private bool Covers(int start, int end)
    {
        var first = FirstVisibleLine;
        var firstRecord = first * PerLine;
        var endRecord = Math.Min(_total, (first + VisibleLines) * PerLine);
        return firstRecord >= start && (endRecord <= end || end >= _total);
    }

    // Одиночный переход и обычное колесо загружают окно сразу. При перемещении
    // ползунка на несколько экранов подряд не читаем уже пройденные страницы.
    private void TrackJump(double delta)
    {
        if (_plan is null || _total == 0 || ListScroll.Viewport.Height <= 0 ||
            Math.Abs(delta) < ListScroll.Viewport.Height) return;
        var now = Environment.TickCount64;
        var previous = _lastJump;
        _lastJump = now;
        StopScrollWait();
        if (previous is null || now - previous > 100 || Covers(_start, _end)) return;
        _scrollWait = DispatcherTimer.RunOnce(() =>
        {
            _scrollWait = null;
            UpdateWindow();
        }, TimeSpan.FromMilliseconds(50));
    }

    private void StopScrollWait()
    {
        _scrollWait?.Dispose();
        _scrollWait = null;
    }

    private void UpdateWindow()
    {
        if (_repository is null || _plan is null || _total == 0 || _request is not null || _scrollWait is not null) return;
        if (Covers(_start, _end)) return;
        var first = FirstVisibleLine;
        var startLine = Math.Clamp(first - BufferLines, 0, Math.Max(0, TotalLines - WindowLines));
        _ = ReadWindowAsync(Math.Min(startLine * PerLine, _total), WindowLines * PerLine);
    }

    // Перечитать окно вокруг записи с номером first и оставить ее на месте (shift — где она была
    // от верха экрана): смена настроек, выбора свойств или числа карточек в ряду.
    private void Reread(int first, double shift = 0)
    {
        if (_repository is null) return;
        var startLine = Math.Max(0, first / PerLine - BufferLines);
        if (_total > 0) startLine = Math.Min(startLine, Math.Max(0, TotalLines - WindowLines));
        _ = ReadWindowAsync(startLine * PerLine, WindowLines * PerLine, restoreRecord: (first, shift));
    }

    private void OnSettingsChanged()
    {
        if (!_attached || _repository is null || _structure is null || _plan is null) return;
        var options = ViewOptions.Current(_mode);
        if (options == _plan.Options) return;
        var first = FirstVisibleLine * PerLine;
        if (Cards) _columns = ColumnsNow(options.Card);
        Reread(first);
    }

    // ── Нижняя панель: диапазон и листание ────────────────────────────────────

    private void UpdateRange()
    {
        if (_plan is null || ListScroll.Viewport.Height <= 0) return;
        var per = PerLine;
        var top = ListScroll.Offset.Y - TopPad;
        var first = Math.Max(0, (int)Math.Floor(top / Pitch + 0.01)) * per;
        var last = Math.Min(_total, (int)Math.Floor((top + ListScroll.Viewport.Height) / Pitch - 0.01 + 1) * per);
        SetRange(TableViewportRange.Of(first + 1, last, _total) with { Pending = !_counted });
    }

    /// <summary>Видимые записи сейчас — для нижней панели при смене вида.</summary>
    public TableViewportRange Range => _range;

    private void SetRange(TableViewportRange range)
    {
        if (range == _range) return;
        _range = range;
        VisibleRangeChanged?.Invoke(this, range);
    }

    /// <summary>«‹‹» нижней панели: к первой записи.</summary>
    public void ScrollToStart() => ListScroll.Offset = default;

    /// <summary>«‹» нижней панели: на экран вверх.</summary>
    public void ScrollPageBack() =>
        ListScroll.Offset = new Vector(0, Math.Max(0, ListScroll.Offset.Y - PageStep()));

    /// <summary>«›» нижней панели: на экран вниз.</summary>
    public void ScrollPageForward() =>
        ListScroll.Offset = new Vector(0, Math.Min(MaxOffset(), ListScroll.Offset.Y + PageStep()));

    /// <summary>«››» нижней панели: к последней записи.</summary>
    public void ScrollToEnd() => ListScroll.Offset = new Vector(0, MaxOffset());

    // Экран целыми рядами: после листания верхний ряд стоит ровно у края.
    private double PageStep() => Math.Max(1, Math.Floor(ListScroll.Viewport.Height / Pitch)) * Pitch;
    private double MaxOffset() => Math.Max(0, ListScroll.Extent.Height - ListScroll.Viewport.Height);

    // Запись с номером index на экране: прокрутить к ней, если она за краем.
    private void Reveal(int index)
    {
        var top = index / PerLine * Pitch + TopPad;
        var bottom = top + Pitch + (Cards ? 0 : 0);
        var view = ListScroll.Offset.Y;
        if (top < view) ListScroll.Offset = new Vector(0, Math.Max(0, top - TopPad));
        else if (bottom > view + ListScroll.Viewport.Height)
            ListScroll.Offset = new Vector(0, bottom - ListScroll.Viewport.Height + (Cards ? TopPad : 0));
    }

    // ── Чтение окна ───────────────────────────────────────────────────────────

    private async Task ReadWindowAsync(int start, int take, List<DbField>? fields = null, (int Index, double Shift)? restoreRecord = null,
                                       bool fresh = false, bool inPlace = false, int? total = null, int? reveal = null,
                                       int attempt = 0)
    {
        if (_repository is not { } source) return;
        StopScrollWait();
        _retry = null;
        _request?.Cancel();
        var collection = _collectionId;
        using var request = new CancellationTokenSource();
        _request = request;
        var token = request.Token;
        // Не переносить старые поля в другой вид, пока читается измененная структура.
        if (fresh) _structure = null;
        var structure = _structure;
        var options = ViewOptions.Current(_mode);
        var count = total ?? (_counted ? _total : 0);
        var recount = inPlace && total is null;
        (int Position, int Id) cursor = default;
        var hasCursor = !fresh && _cursors.TryGetValue(start, out cursor);
        var rendered = false;
        bool Current() => _request == request && !token.IsCancellationRequested &&
            ReferenceEquals(_repository, source) && collection == _collectionId && source.CanReadRelationCollection(collection);
        try
        {
            if (source.UsesQueuedCellEdits)
                await SharedCellEdits.BeforeRead(source, collection).WaitAsync(token);
            var page = await source.RelationWorkAsync(reader =>
            {
                reader.Permissions?.Demand(PermAction.ViewCollection, collection);
                // Первая страница и заголовок читаются параллельно. Незавершенную копию
                // нельзя показывать и в том случае, если страница опередила заголовок.
                if (structure is null && reader.GetCollection(collection) is null)
                    throw new PermissionDeniedException(PermAction.ViewCollection);
                var known = structure ?? ViewStructure.Read(reader, collection, fields);
                var plan = ViewPlan.For(known, options);
                var rows = start == 0 || hasCursor
                    ? reader.GetRecordsPageAfter(collection, hasCursor ? cursor.Position : null,
                        hasCursor ? cursor.Id : null, take, known.AnyHidden)
                    : reader.GetRecordsPage(collection, start, take, known.AnyHidden, total: count > 0 ? count : null);
                token.ThrowIfCancellationRequested();
                // Цвета нужны только для прочитанного окна, даже при миллионах оформленных строк.
                var ids = rows.Select(r => r.Id!.Value).ToArray();
                known = known with { Styles = reader.GetRowStyles(collection, ids) };
                return (Structure: known, Plan: plan, Rows: rows, Prepared: PreparedRow.Read(reader, collection, rows, ids, plan, known));
            }, token);
            if (!Current()) return;
            if (fresh) _cursors.Clear();
            if (_cursors.Count > 512) _cursors.Clear();
            for (var i = 0; i < page.Rows.Count; i++)
                _cursors[start + i + 1] = (page.Rows[i].Position, page.Rows[i].Id!.Value);
            // Быстрая прокрутка: пока окно читалось, человек ушел дальше. Раскладывать его незачем —
            // сразу читаем то, что на экране сейчас; там стоят строки «Загрузка…».
            if (!fresh && restoreRecord is null && count > 0 && _plan is { Provisional: false }
                && page.Rows.Count == take && !Covers(start, start + take))
            {
                _request = null;
                UpdateWindow();
                return;
            }
            var firstRead = _plan is null or { Provisional: true };
            _structure = page.Structure;
            _plan = page.Plan;
            _start = start;
            _end = start + page.Rows.Count;
            if (page.Rows.Count < take)
            {
                _total = _end;
                _counted = true;
            }
            else if (count > 0)
            {
                _total = Math.Max(count, _end);
                _counted = total is not null || _counted;
            }
            else if (_total < _end) _total = _end;
            _rows = page.Prepared;
            Render();
            rendered = true;
            _openingTimer.AfterLayout(this);
            if (restoreRecord is { } anchor)
            {
                ListScroll.UpdateLayout();
                ListScroll.Offset = new Vector(ListScroll.Offset.X,
                    Math.Max(0, anchor.Index / PerLine * Pitch + TopPad - anchor.Shift - (anchor.Index > 0 || anchor.Shift != 0 ? 0 : TopPad)));
            }
            else if (reveal is { } shown)
            {
                ListScroll.UpdateLayout();
                Reveal(shown);
            }
            if (firstRead && _pendingShow is { } show) ShowRecord(show.Id, show.Hidden);
            // Первая порция и правки видны до дорогого точного COUNT.
            if ((!_counted && page.Rows.Count == take) || recount)
            {
                var exact = await CountAsync(source, collection, page.Structure.AnyHidden, again: recount).WaitAsync(token);
                if (!Current()) return;
                _total = exact;
                _counted = true;
                if (_end > _total) _end = _total;
                Render();
            }
            _request = null;
            if (firstRead) Restyle();
            UpdateWindow();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!Current()) return;
            DbErrors.HandleRead(ex, source.DbPath);
            // Доступ к коллекции закрыт: об этом скажет раздел, открывая ее, — список молчит.
            if (ex is PermissionDeniedException) return;
            // Короткий отказ (база занята чужой записью) не должен оставить список пустым:
            // повторяем сами, как страницы таблицы, и только потом зовем человека.
            if (attempt < 3)
            {
                var ticket = _retry = new object();
                DispatcherTimer.RunOnce(() =>
                {
                    if (ReferenceEquals(_retry, ticket))
                        _ = ReadWindowAsync(start, take, fields, restoreRecord, fresh, inPlace, total, reveal, attempt + 1);
                }, TimeSpan.FromMilliseconds(500 << attempt));
            }
            else if (Logging.Diag.Throttle("list-retry:" + source.DbPath, TimeSpan.FromMinutes(1)))
                DbErrors.Notify?.Invoke("Не удалось прочитать список записей. Откройте коллекцию еще раз.");
        }
        finally
        {
            if (_request == request)
            {
                _request = null;
                if (!rendered && _retry is null) _openingTimer.Cancel();
            }
        }
    }

    // Точное число записей — на своем подключении, как у таблицы (COUNT на 10 млн — около
    // секунды): окна записей не ждут его в очереди чтения. Начатый подсчет той же коллекции
    // переживает смену «Списка» и «Карточек»; again — после правок посчитать заново.
    private (ConstructorRepository Source, int Collection, bool Hidden, Task<int> Count)? _counting;

    private Task<int> CountAsync(ConstructorRepository source, int collection, bool hidden, bool again)
    {
        if (!again && _counting is { } running && ReferenceEquals(running.Source, source) && running.Collection == collection
            && running.Hidden == hidden && !running.Count.IsCompleted)
            return running.Count;
        var count = source.CountRecordsAsync(collection, hidden);
        _counting = (source, collection, hidden, count);
        return count;
    }

    // ── Построение строк и карточек ──────────────────────────────────────────
    //
    // Строки и карточки создаются один раз на раскладку (набор свойств и настройки), их столько,
    // сколько помещается на экране. Записи стоят на поле по номеру, а элемент для записи — по
    // номеру по кругу (номер % число элементов): прокрутка на ряд меняет текст только у ряда,
    // вышедшего за экран, остальные не перекладываются. Лишние элементы скрыты, а не удалены.

    private (ViewOptions Options, bool Provisional, string Fields)? _layoutKey;
    private IReadOnlyList<ViewLook> _looks = [];
    // «Список»: ширины свойств вида и общий сдвиг их столбцов по горизонтали.
    private double[] _rowWidths = [];
    private readonly ViewRowScroll _rowScroll = new();
    private readonly List<RecordView> _pool = [];
    private int _stamp;
    private ViewRecordBox? _addTile;

    private void Render()
    {
        if (_plan is not { } plan) return;
        var key = (plan.Options, plan.Provisional,
                   string.Join("|", plan.Shown.Select(f => $"{f.Key}:{f.Field.Name}:{f.Field.FieldType}:{f.Field.IsDescription}")));
        var sameRows = !Cards && _layoutKey?.Options == plan.Options;
        // Пока свойства новой коллекции неизвестны, ShowLoading очищает прежние значения.
        // Высота строки уже известна: сохраняем ее рамку, название и обработчики.
        if (!(sameRows && plan.Provisional) && _layoutKey != key)
        {
            _layoutKey = key;
            _looks = plan.Shown.Select(f => ViewLook.For(f, plan.Options.Names)).ToList();
            _rowWidths = _looks.Select(l => l.ListWidth).ToArray();
            if (sameRows)
            {
                foreach (RowView row in _pool) row.SetCells(_looks, _rowWidths);
            }
            else
            {
                _pool.Clear();
                RecordsPanel.ClearRecords();
                _addTile = null;
            }
        }
        ViewHost.Margin = Cards ? new Thickness(TopPad) : default;
        RecordsPanel.Outline = Cards ? Resource("RadiusMedium", new CornerRadius(8)) : null;
        RecordsPanel.Set(plan.Pitch, PerLine, TotalLines);
        if (_addTile is null)
        {
            _addTile = AddButton(Cards ? "viewCard" : "viewRow", Cards ? plan.CardHeight : plan.Pitch);
            RecordsPanel.Children.Add(_addTile);
        }
        ViewWindowPanel.SetIndex(_addTile, _total);
        _addTile.IsVisible = AddShown;
        ShowVisible();
        UpdateRowScroll();
    }

    // ── «Список»: свойства шире строки ───────────────────────────────────────
    // Название закреплено слева (ViewRowPanel), свойства своей ширины прокручиваются полосой под
    // списком. Полоса видна, только когда свойства не помещаются.

    private const double RowPadding = 12;   // Padding строки: стиль Border.viewRow, 12 с каждой стороны

    private void UpdateRowScroll()
    {
        var width = ListScroll.Viewport.Width > 0 ? ListScroll.Viewport.Width : Bounds.Width;
        var room = width - 2 * RowPadding;
        var max = Cards || _plan is null || _rowWidths.Length == 0 || room <= 0
            ? 0 : Math.Max(0, ViewRowPanel.ContentWidth(_rowWidths) - room);
        if (max < 0.5)
        {
            RowScrollBar.IsVisible = false;
            if (RowScrollBar.Value != 0) RowScrollBar.Value = 0;
            ShiftRows(0);
            return;
        }
        var visible = Math.Max(1, room - ViewRowPanel.TitleMin - ViewRowPanel.Gap);
        RowScrollBar.Maximum      = max;
        RowScrollBar.ViewportSize = visible;
        RowScrollBar.LargeChange  = visible;
        RowScrollBar.SmallChange  = 40;
        // Полоса — под строками, вертикальная полоса списка остается справа от нее.
        RowScrollBar.Margin       = new Thickness(0, 0, Math.Max(0, ListScroll.Bounds.Width - ListScroll.Viewport.Width), 0);
        RowScrollBar.IsVisible    = true;
        if (RowScrollBar.Value > max) RowScrollBar.Value = max;
        ShiftRows(RowScrollBar.Value);
    }

    private void ShiftRows(double offset)
    {
        if (_rowScroll.Offset == offset) return;
        _rowScroll.Offset = offset;
        foreach (var child in RecordsPanel.Children)
            if (child is ViewRecordBox { Child: ViewRowPanel row }) row.InvalidateCells();
    }

    private void OnRowWheel(object? sender, PointerWheelEventArgs e)
    {
        if (!RowScrollBar.IsVisible) return;
        var shift = (e.KeyModifiers & KeyModifiers.Shift) != 0;
        var delta = shift ? e.Delta.Y + e.Delta.X : e.Delta.X;
        if (delta == 0 || (!shift && Math.Abs(e.Delta.X) < Math.Abs(e.Delta.Y))) return;
        RowScrollBar.Value = Math.Clamp(RowScrollBar.Value - delta * 50, 0, RowScrollBar.Maximum);
        e.Handled = true;
    }

    // Показать записи, попавшие на экран (и ряд над и под ним): прочитанные — с данными,
    // остальные — строкой «Загрузка…» на своем месте.
    private void ShowVisible()
    {
        if (_plan is not { } plan) return;
        var per = PerLine;
        var total = DisplayTotal;
        var firstLine = Math.Max(0, FirstVisibleLine - 1);
        var from = Math.Min(total, firstLine * per);
        var to = Math.Min(total, (firstLine + VisibleLines + 2) * per);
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
        for (var i = from; i < to; i++)
        {
            var view = _pool[i % _pool.Count];
            if (i >= _start && i < _end && i - _start < _rows.Count) view.Show(_rows[i - _start], i, this);
            else view.ShowLoading(i, this);
            view.Stamp = stamp;
        }
        foreach (var view in _pool)
            if (view.Stamp != stamp) view.Hide();
        UpdateRange();
    }

    // Выделение, открытая запись или цвет записей поменялись: перекрасить видимые.
    private void Restyle()
    {
        foreach (var view in _pool)
            if (view.Root.IsVisible) view.Mark(this);
    }

    private bool IsSelected(int id) => _selected.Contains(id);
    private bool IsOpen(int id) => _panelOpen && _current == id;
    private RowStyle StyleOf(int id) => _structure?.Styles.GetValueOrDefault(id) ?? default;

    // Строка или карточка. Помнит, какую запись показывает: повторный показ той же ничего не меняет.
    private abstract class RecordView
    {
        public ViewRecordBox Root { get; protected init; } = null!;
        public int Stamp;
        public int Index = -1;
        public int Id;   // 0 — строка «Загрузка…»
        private PreparedRow? _row;
        private bool _loading;

        public void Show(PreparedRow row, int index, ConstructorListView owner)
        {
            // Цвет и выделение меняются через Restyle. У строк, оставшихся на
            // экране, прокрутка на один шаг не должна заново задавать все кисти.
            if (ReferenceEquals(row, _row) && index == Index) return;
            _loading = false;
            _row = row;
            Index = index;
            Id = row.Id;
            Root.Tag = row.Id;
            ViewWindowPanel.SetIndex(Root, index);
            Fill(row, index);
            Mark(owner);
            Root.IsVisible = true;
        }

        public void ShowLoading(int index, ConstructorListView owner)
        {
            if (_loading && index == Index) return;
            ViewWindowPanel.SetIndex(Root, index);
            // Когда ползунок перемещается через много экранов, у заполнителя
            // меняется лишь номер (и чередование цвета у строк списка).
            if (_loading && (owner.Cards || index % 2 == Index % 2))
            {
                Index = index;
                return;
            }
            _loading = true;
            _row = null;
            Index = index;
            Id = 0;
            Root.Tag = null;
            FillLoading(index);
            Mark(owner);
            Root.IsVisible = true;
        }

        // Выделение, открытая запись и цвет записи («Изменить цвет», общий с таблицей).
        public void Mark(ConstructorListView owner)
        {
            var selected = Id > 0 && owner.IsSelected(Id);
            var open = Id > 0 && owner.IsOpen(Id);
            Root.Classes.Set("selected", selected);
            Root.Classes.Set("current", open);
            var background = _row?.Background;
            // У выделенной записи заливку дает выделение, как у строки таблицы.
            if (!selected && !open && ColorTools.Fill(background) is { } fill) Root.Background = fill;
            else Root.ClearValue(ViewRecordBox.BackgroundProperty);
            Paint(_row, !selected && !open);
        }

        public void Hide()
        {
            _row = null;
            _loading = false;
            Index = -1;
            Id = 0;
            Root.Tag = null;
            Root.IsVisible = false;
        }

        protected abstract void Fill(PreparedRow row, int index);
        protected abstract void FillLoading(int index);
        protected abstract void Paint(PreparedRow? row, bool showBackground);

        protected static void PaintValues(PreparedRow? row, bool showBackground, ViewText title,
                                          CellView[] cells, string titleBrush, ViewText? description = null)
        {
            // Как в таблице: цвет записи заливает ее целиком (это рамка, Restyle), а значение с другим
            // итоговым цветом — ячейки, колонки или явным «По умолчанию» — только себя. Заливки
            // полупрозрачные, поэтому на залитой записи под таким значением лежит фон вида: его цвет
            // выглядит как у ячейки таблицы, а не смешивается с цветом записи.
            var record = showBackground ? row?.Background : null;
            (IBrush? Fill, bool Under) Own(string? bg) =>
                !showBackground || bg == record ? (null, false) : (ColorTools.Fill(bg), record is not null);
            (title.Background, title.Underlaid) = Own(row?.TitleStyle.Bg);
            title.Foreground = row is null ? AppTheme.Brush("BrushSecondaryText")
                : ColorTools.Text(row.TitleStyle.Fg) ?? AppTheme.Brush(titleBrush);
            if (description is not null)
            {
                (description.Background, description.Underlaid) = Own(row?.DescriptionStyle.Bg);
                description.Foreground = ColorTools.Text(row?.DescriptionStyle.Fg) ?? AppTheme.Brush("BrushSecondaryText");
            }
            for (var i = 0; i < cells.Length; i++)
            {
                var style = row?.Styles[i] ?? default;
                (cells[i].Root.Background, cells[i].Root.Underlaid) = Own(style.Bg);
                cells[i].Paint(ColorTools.Text(style.Fg));
            }
        }
    }

    private sealed class RowView : RecordView
    {
        private readonly ViewText _title;
        private readonly ViewText? _description;
        private CellView[] _cells;
        private readonly bool _stripes;

        public RowView(ConstructorListView owner, ViewPlan plan, IReadOnlyList<ViewLook> looks)
        {
            Root = owner.RecordBox("viewRow", plan.Pitch, this);
            _stripes = plan.Options.Stripes;
            _title = Text("");
            Control title = _title;
            if (plan.DescriptionUnder)
            {
                _description = new ViewText
                {
                    LineHeight        = CollectionViewLayout.ListDescriptionExtra,
                    Foreground        = AppTheme.Brush("BrushSecondaryText"),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                _description.Bind(ViewText.FontSizeProperty, _description.GetResourceObservable("FontSizeSmall"));
                title = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { _title, _description } };
            }
            _cells = looks.Select(l => new CellView(l, null)).ToArray();
            Root.Child = new ViewRowPanel(title, _cells.Select(c => c.Root), owner._rowWidths, owner._rowScroll);
        }

        public void SetCells(IReadOnlyList<ViewLook> looks, IReadOnlyList<double> widths)
        {
            // Новые ячейки нужно заполнить, даже если номер записи совпал.
            Hide();
            _cells = looks.Select(l => new CellView(l, null)).ToArray();
            ((ViewRowPanel)Root.Child!).SetCells(_cells.Select(c => c.Root), widths);
        }

        protected override void Fill(PreparedRow row, int index)
        {
            Root.Classes.Set("stripe", index % 2 == 1 && _stripes);
            _title.Text = row.Title;
            if (_description is not null) _description.Text = row.Description;
            for (var i = 0; i < _cells.Length; i++) _cells[i].Show(row.Values[i], "", null);
        }

        protected override void FillLoading(int index)
        {
            Root.Classes.Set("stripe", index % 2 == 1 && _stripes);
            _title.Text = LoadingText;
            if (_description is not null) _description.Text = "";
            foreach (var cell in _cells) cell.Show("", "", null);
        }

        protected override void Paint(PreparedRow? row, bool showBackground) =>
            PaintValues(row, showBackground, _title, _cells, "BrushPrimaryText", _description);
    }

    private sealed class CardView : RecordView
    {
        private readonly ViewText _title;
        private readonly ViewCardBody _body;
        private readonly CellView[] _cells;
        private readonly string _empty;

        public CardView(ConstructorListView owner, ViewPlan plan, IReadOnlyList<ViewLook> looks)
        {
            var card = plan.Options.Card;
            Root = owner.RecordBox("viewCard", plan.CardHeight, this);
            _empty = plan.Options.EmptyDash ? "—" : "";
            _title = new ViewText
            {
                FontWeight = FontWeight.SemiBold,   // FontWeightBold из Typography.axaml, как у заголовков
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
            Root.Child = _body;
        }

        protected override void Fill(PreparedRow row, int index)
        {
            _title.Text = row.Title;
            for (var i = 0; i < _cells.Length; i++) _cells[i].Show(row.Values[i], _empty, null);
        }

        protected override void FillLoading(int index)
        {
            _title.Text = LoadingText;
            foreach (var cell in _cells) cell.Show("", "", null);
        }

        protected override void Paint(PreparedRow? row, bool showBackground) =>
            PaintValues(row, showBackground, _title, _cells, "BrushHeading");
    }

    private const string LoadingText = "Загрузка…";

    // Значение свойства: подпись (значок или название) и текст; статус и список — плашкой. Пустое
    // значение без прочерка скрыто: в строке списка ячейка пуста, на карточке свойства ниже
    // поднимаются, а высота карточки не меняется.
    private sealed class CellView
    {
        public readonly ViewCell Root;
        private readonly bool _pill, _status;
        private bool _plain, _filled;
        private IBrush? _text;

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

        public void Show(string text, string empty, IBrush? color)
        {
            if (text.Length == 0 && empty.Length == 0)
            {
                Root.IsVisible = false;
                return;
            }
            Root.IsVisible = true;
            _filled = text.Length > 0;
            _plain = !(_pill && _filled);
            if (!_plain)
            {
                var (bg, fg) = StatusTone(_status ? text : "");
                Root.Pill = AppTheme.Brush(bg);
                Root.Foreground = AppTheme.Brush(fg);
            }
            else
            {
                Root.Pill = null;
                Paint(color ?? _text);
            }
            Root.Text = _filled ? text : empty;
        }

        // Цвет текста записи красит значение, но не плашку статуса и не прочерк.
        public void Paint(IBrush? text)
        {
            _text = text;
            if (_plain) Root.Foreground = _filled ? text ?? AppTheme.Brush("BrushPrimaryText") : AppTheme.Brush("BrushSecondaryText");
        }
    }

    private static ViewText Text(string text) => new()
    {
        Text              = text,
        Foreground        = AppTheme.Brush("BrushPrimaryText"),
        VerticalAlignment = VerticalAlignment.Center,
    };

    // Рамка записи: нажатие выделяет и открывает запись, правое — меню.
    private ViewRecordBox RecordBox(string kind, double height, RecordView view)
    {
        var box = new ViewRecordBox { Height = height, IsVisible = false };
        box.Classes.Add(kind);
        box.PointerPressed += (_, e) => OnRecordPressed(view, e);
        return box;
    }

    // «Новая запись»: в конце списка строкой, в сетке карточек — плиткой на месте следующей.
    private ViewRecordBox AddButton(string kind, double height)
    {
        var box = new ViewRecordBox { Height = height };
        box.Classes.Add(kind);
        box.Classes.Add("add");
        var label = new StackPanel
        {
            Orientation         = Orientation.Horizontal,
            Spacing             = 8,
            VerticalAlignment   = VerticalAlignment.Center,
            HorizontalAlignment = kind == "viewCard" ? HorizontalAlignment.Center : HorizontalAlignment.Left,
        };
        if (Application.Current?.TryFindResource("IconPlus", out var plus) == true && plus is Geometry geometry)
        {
            var icon = MenuIcons.StrokeIcon(geometry, Brushes.Transparent);
            icon.Width = icon.Height = 16;
            if (icon.Child is Canvas { Children: [Avalonia.Controls.Shapes.Path path] })
                path.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty, box.GetObservable(TextElement.ForegroundProperty));
            label.Children.Add(icon);
        }
        label.Children.Add(new TextBlock { Text = "Новая запись", VerticalAlignment = VerticalAlignment.Center });
        box.Child = label;
        box.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(box).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            Focus();
            PermissionNotice.Run(this, Can(PermAction.CreateRecord), PermAction.CreateRecord,
                () => RecordCreateRequested?.Invoke(this, (ConstructorSettings.OpenNewRecord, null)));
        };
        return box;
    }

    // Плашка статуса — тех же цветов, что стадия задачи.
    private static (string Bg, string Fg) StatusTone(string status) => status switch
    {
        ConstructorRepository.TaskStatusActive => ("BrushAccentLight", "BrushLink"),
        ConstructorRepository.TaskStatusDone   => ("BrushGreenLight", "BrushGreen"),
        _                                      => ("BrushSecondaryBg", "BrushSecondaryText"),
    };

    private static T Resource<T>(string key, T fallback) =>
        Application.Current?.TryFindResource(key, out var value) == true && value is T typed ? typed : fallback;

    // ── Выделение и щелчки ────────────────────────────────────────────────────
    //
    // Как у столбца «№» таблицы: обычный щелчок выделяет одну запись и открывает ее (при настройке
    // «двойным щелчком» — на втором), Ctrl или Shift добавляют или убирают запись, Ctrl+Shift —
    // все записи от последней выделенной щелчком, правый щелчок вне выделения выделяет одну, а
    // внутри — оставляет выделение, и меню работает по всему набору.

    private void OnRecordPressed(RecordView view, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(view.Root).Properties;
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        e.Handled = true;
        Focus();
        if (view.Id <= 0) return;   // «Загрузка…» — записи еще нет
        var (id, index) = (view.Id, view.Index);
        if (point.IsLeftButtonPressed)
        {
            if (shift && ctrl && _anchorIndex >= 0) { SelectRange(_anchorIndex, index); return; }
            if (shift || ctrl)
            {
                Toggle(id);
                if (_selected.Contains(id)) _anchorIndex = _focusIndex = index;
                return;
            }
            Select([id]);
            _anchorIndex = _focusIndex = index;
            if (!ConstructorSettings.OpenByDoubleClick || e.ClickCount >= 2) RecordClicked?.Invoke(this, id);
        }
        else if (point.IsRightButtonPressed)
        {
            if (!_selected.Contains(id))
            {
                Select([id]);
                _anchorIndex = _focusIndex = index;
            }
            LastMenu = RecordMenu(id, index);
            LastMenu.Open(view.Root);
        }
    }

    /// <summary>Выделить ровно эти записи.</summary>
    public void Select(IEnumerable<int> ids)
    {
        _selection.Clear();
        _selected.Clear();
        foreach (var id in ids)
            if (id > 0 && _selected.Add(id)) _selection.Add(id);
        Restyle();
    }

    public void ClearSelection() => Select([]);

    // Запись, найденная поиском по данным, пока первое окно коллекции еще читается.
    private (int Id, Action? Hidden)? _pendingShow;

    /// <summary>Запись, найденная поиском по данным: выделена, как щелчком, и по центру вида. Не в
    /// прочитанном окне — ее место в коллекции считается одним запросом по индексу в фоне, вид его
    /// не ждет. <paramref name="hidden"/> — записи в виде нет (скрыта в «Отображении»).</summary>
    public void ShowRecord(int id, Action? hidden = null)
    {
        Select([id]);
        if (_plan is null or { Provisional: true } || _structure is not { } structure)
        {
            _pendingShow = (id, hidden);
            return;
        }
        _pendingShow = null;
        if (IndexOf(id) is int index)
        {
            Center(index);
            return;
        }
        if (_repository is not { } source) return;
        var collection = _collectionId;
        _ = source.RankRecordsAsync(collection, [id], structure.AnyHidden, null, true).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully) return;
            var found = t.Result.TryGetValue(id, out var at);
            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_repository, source) || collection != _collectionId) return;
                if (found) Center(at);
                else hidden?.Invoke();
            });
        });
    }

    // Запись с номером index — по середине окна; с нее же пойдут стрелки и Shift-выделение.
    private void Center(int index)
    {
        _anchorIndex = _focusIndex = index;
        ListScroll.UpdateLayout();
        var top = index / PerLine * Pitch + TopPad;
        ListScroll.Offset = new Vector(ListScroll.Offset.X,
            Math.Clamp(top - Math.Max(0, (ListScroll.Viewport.Height - Pitch) / 2), 0, MaxOffset()));
    }

    private void Toggle(int id)
    {
        if (_selected.Remove(id)) _selection.Remove(id);
        else if (_selected.Add(id)) _selection.Add(id);
        Restyle();
    }

    // Ctrl+Shift: добавить записи между якорем и щелчком. Непрочитанные (прокрутили далеко)
    // дочитываются в фоне, как выделение диапазона в таблице.
    private async void SelectRange(int from, int to)
    {
        if (_repository is not { } source || _structure is not { } structure) return;
        var (first, last) = (Math.Min(from, to), Math.Max(from, to));
        var collection = _collectionId;
        List<int> ids;
        if (first >= _start && last < _end) ids = [.. _rows.Skip(first - _start).Take(last - first + 1).Select(r => r.Id)];
        else
        {
            try
            {
                ids = await source.RelationWorkAsync(r => r.GetRecordsPage(collection, first, last - first + 1, structure.AnyHidden)
                                                            .Select(x => x.Id!.Value).ToList());
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                DbErrors.HandleRead(ex, source.DbPath);
                return;
            }
            if (!ReferenceEquals(source, _repository) || collection != _collectionId) return;
        }
        // Список собирается до Select: тот сначала очищает выделение.
        Select([.. _selection, .. ids]);
        _focusIndex = to;
    }

    // Записи, к которым применяется команда: все выделение, если запись в нем, иначе только она.
    private List<int> Targets(int id) => _selected.Contains(id) && _selection.Count > 1 ? [.. _selection] : [id];

    // Записи для команды с клавиатуры: выделение, иначе запись, от которой ходят стрелки.
    private List<int> KeyTargets()
    {
        if (_selection.Count > 0) return [.. _selection];
        return _focusIndex >= _start && _focusIndex < _end ? [_rows[_focusIndex - _start].Id] : [];
    }

    private bool Can(PermAction action) => _repository?.Permissions?.Can(action, _collectionId) ?? true;

    // Запрещенное действие не гасим, а объясняем по клику, как в меню таблицы.
    private void Guarded(MenuItem item, PermAction action, Action run) =>
        item.Click += (_, _) => PermissionNotice.Run(this, Can(action), action, run);

    // ── Меню записи ───────────────────────────────────────────────────────────

    /// <summary>Для стендов: последнее открытое меню записи.</summary>
    internal ContextMenu? LastMenu { get; private set; }

    private ContextMenu RecordMenu(int id, int index)
    {
        var menu = new ContextMenu();

        var create = new MenuItem { Header = MenuIcons.CreateRecordHeader() }.WithGesture("table.createRecord", this);
        Guarded(create, PermAction.CreateRecord,
            () => RecordCreateRequested?.Invoke(this, (ConstructorSettings.OpenNewRecord, id)));
        menu.Items.Add(create);
        menu.Items.Add(new Separator());

        var edit = new MenuItem { Header = MenuIcons.EditHeader() }.WithGesture("table.openRecord", this);
        edit.Click += (_, _) => RecordClicked?.Invoke(this, id);
        menu.Items.Add(edit);

        var duplicate = new MenuItem { Header = MenuIcons.DuplicateHeader() }.WithGesture("table.duplicateRecord", this);
        Guarded(duplicate, PermAction.DuplicateRecord, () => RecordDuplicateRequested?.Invoke(this, Targets(id)));
        menu.Items.Add(duplicate);

        // Перенос = изъятие записи из коллекции: право как у удаления.
        var relocate = new MenuItem { Header = MenuIcons.LocationHeader() }.WithGesture("table.relocateRecords", this);
        Guarded(relocate, PermAction.DeleteRecord, () => RecordRelocateRequested?.Invoke(this, Targets(id)));
        menu.Items.Add(relocate);

        var display = new MenuItem { Header = MenuIcons.DisplayHeader() }.WithGesture("table.recordDisplay", this);
        display.Click += (_, _) => RecordDisplayRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(display);

        // Цвет записи — тот же, что у строки таблицы: задан в одном виде — виден во всех.
        var color = new MenuItem { Header = MenuIcons.ColorHeader(), IsEnabled = Can(PermAction.EditRecord) };
        MenuIcons.FixSubmenuGap(color);
        var style = StyleOf(id);
        var what = Cards ? "карточки" : "строки";
        color.Items.Add(ColorMenu.Build($"Фон {what}", style.Bg, hex => ApplyRowStyle(Targets(id), StyleAspect.Background, hex)));
        color.Items.Add(ColorMenu.Build($"Цвет текста {what}", style.Fg, hex => ApplyRowStyle(Targets(id), StyleAspect.Text, hex)));
        menu.Items.Add(new Separator());
        menu.Items.Add(color);

        var canUp = index > 0;
        var canDown = !_counted || index < _total - 1;
        if (canUp || canDown)
        {
            menu.Items.Add(new Separator());
            if (canUp)
            {
                var up = new MenuItem { Header = MenuIcons.MoveUpHeader() }.WithGesture("table.moveRecordUp", this);
                Guarded(up, PermAction.EditRecord, () => MoveRecord(id, up: true));
                menu.Items.Add(up);
            }
            if (canDown)
            {
                var down = new MenuItem { Header = MenuIcons.MoveDownHeader() }.WithGesture("table.moveRecordDown", this);
                Guarded(down, PermAction.EditRecord, () => MoveRecord(id, up: false));
                menu.Items.Add(down);
            }
        }

        menu.Items.Add(new Separator());
        var delete = new MenuItem { Header = MenuIcons.DeleteHeader() }.WithGesture("table.deleteRecords", this);
        Guarded(delete, PermAction.DeleteRecord, () => RecordsDeleteRequested?.Invoke(this, Targets(id)));
        menu.Items.Add(delete);
        return menu;
    }

    // Цвет записей пишется в базу в фоне; на экране — сразу после записи.
    private async void ApplyRowStyle(List<int> ids, StyleAspect aspect, string? hex)
    {
        if (_repository is not { } source || ids.Count == 0) return;
        var collection = _collectionId;
        try { await source.StructureWriteAsync(r => r.SetRowStyle(collection, ids, aspect, hex)); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DbErrors.HandleAction(ex, source.DbPath);
            return;
        }
        RecordsWritten?.Invoke(source, collection);
        if (!ReferenceEquals(source, _repository) || collection != _collectionId) return;
        // Сменившийся вид или прокрутка могли начать чтение до сохранения.
        // Перечитываем только текущее окно, отменяя устаревший запрос.
        RefreshValues();
    }

    // Сдвиг записи на место соседа: окно перечитывается на месте, выделение идет за записью.
    private async void MoveRecord(int id, bool up)
    {
        if (_repository is not { } source) return;
        var collection = _collectionId;
        try { await source.StructureWriteAsync(r => r.MoveRecord(collection, id, up)); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DbErrors.HandleAction(ex, source.DbPath);
            return;
        }
        RecordsWritten?.Invoke(source, collection);
        if (!ReferenceEquals(source, _repository) || collection != _collectionId) return;
        var index = IndexOf(id);
        Select([id]);
        if (index is { } at) _focusIndex = _anchorIndex = Math.Max(0, at + (up ? -1 : 1));
        Refresh(0, reveal: _focusIndex >= 0 ? _focusIndex : null);
    }

    // ── Клавиши ───────────────────────────────────────────────────────────────
    //
    // Те же сочетания, что у записей таблицы (настраиваются в «Сочетаниях клавиш»): цель — выделенные
    // записи. Стрелки двигают выделение, Enter открывает запись, Escape снимает выделение.

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (_repository is not null && HandleKey(e)) e.Handled = true;
        else base.OnKeyDown(e);
    }

    private bool HandleKey(KeyEventArgs e)
    {
        if (ShortcutSettings.Matches("table.createRecord", e))
        {
            var after = KeyTargets() is [var one] ? one : (int?)null;
            PermissionNotice.Run(this, Can(PermAction.CreateRecord), PermAction.CreateRecord,
                () => RecordCreateRequested?.Invoke(this, (ConstructorSettings.OpenNewRecord, after)));
            return true;
        }
        if (ShortcutSettings.Matches("table.openRecord", e) || e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
        {
            if (KeyTargets() is not [var id, ..]) return false;
            RecordClicked?.Invoke(this, id);
            return true;
        }
        if (ShortcutSettings.Matches("table.duplicateRecord", e)) return Command(PermAction.DuplicateRecord, RecordDuplicateRequested);
        if (ShortcutSettings.Matches("table.relocateRecords", e)) return Command(PermAction.DeleteRecord, RecordRelocateRequested);
        if (ShortcutSettings.Matches("table.deleteRecords", e)) return Command(PermAction.DeleteRecord, RecordsDeleteRequested);
        if (ShortcutSettings.Matches("table.recordDisplay", e))
        {
            RecordDisplayRequested?.Invoke(this, EventArgs.Empty);
            return true;
        }
        if (ShortcutSettings.Matches("table.moveRecordUp", e) || ShortcutSettings.Matches("table.moveRecordDown", e))
        {
            if (KeyTargets() is not [var id]) return false;
            var up = ShortcutSettings.Matches("table.moveRecordUp", e);
            PermissionNotice.Run(this, Can(PermAction.EditRecord), PermAction.EditRecord, () => MoveRecord(id, up));
            return true;
        }
        if (e.KeyModifiers != KeyModifiers.None) return false;
        switch (e.Key)
        {
            case Key.Escape when _selection.Count > 0:
                ClearSelection();
                return true;
            case Key.Up:    return Step(-PerLine);
            case Key.Down:  return Step(PerLine);
            case Key.Left when Cards:  return Step(-1);
            case Key.Right when Cards: return Step(1);
            case Key.PageUp:   ScrollPageBack();    return true;
            case Key.PageDown: ScrollPageForward(); return true;
            case Key.Home:     ScrollToStart();     return true;
            case Key.End:      ScrollToEnd();       return true;
        }
        return false;

        bool Command(PermAction action, EventHandler<IReadOnlyList<int>>? handler)
        {
            if (KeyTargets() is not { Count: > 0 } ids) return false;
            PermissionNotice.Run(this, Can(action), action, () => handler?.Invoke(this, ids));
            return true;
        }
    }

    // Стрелка: выделить соседнюю запись и показать ее.
    private bool Step(int delta)
    {
        var from = _focusIndex >= 0 ? _focusIndex : FirstVisibleLine * PerLine - delta;
        var to = Math.Clamp(from + delta, 0, Math.Max(0, _total - 1));
        if (_total == 0 || to == _focusIndex) return _total > 0;
        _focusIndex = _anchorIndex = to;
        Reveal(to);
        if (to >= _start && to < _end) Select([_rows[to - _start].Id]);
        return true;
    }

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
        if (_structure is not { } structure || _plan is not { Provisional: false } plan) return null;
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
                        Refresh();
                }
            }
        }
        finally { _saving = false; }
    }

    // ── Данные вида ───────────────────────────────────────────────────────────

    /// <summary>Свойства коллекции, их порядок как у столбцов таблицы, выбор видов, оформление записей
    /// (цвет, общий с таблицей) и есть ли скрытые окном «Отображение записей».</summary>
    private sealed record ViewStructure(
        IReadOnlyList<ViewField> Fields,
        IReadOnlyList<string> Defaults,
        ConstructorRepository.ViewPropertyMarks Marks,
        string TitleLabel,
        int? DescriptionId,
        IReadOnlyList<(string Key, string Name)> Columns,
        IReadOnlyDictionary<string, RowStyle> ColumnStyles,
        IReadOnlyDictionary<int, RowStyle> Styles,
        bool AnyHidden)
    {
        public static ViewStructure Read(ConstructorRepository reader, int collection, List<DbField>? fields)
        {
            fields ??= reader.GetFields(collection);
            var own = fields.Where(f => f.Id.HasValue && f.FieldType != "markdown").ToList();
            var (order, title, marks) = reader.GetListColumns(collection);
            var columns = ConstructorRepository.MovableColumns(own, order, title);
            var byKey = own.ToDictionary(f => f.Id!.Value.ToString());
            var ordered = columns.Where(c => c.Key != TableRowVm.TitleKey).Select(c => ViewField.Of(byKey[c.Key])).ToList();
            return new ViewStructure(ordered, CollectionViewProperties.Defaults(own), marks, title,
                own.FirstOrDefault(f => f.IsDescription)?.Id,
                columns, reader.GetColumnStyles(collection), new Dictionary<int, RowStyle>(), reader.HasHiddenRecords(collection));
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
                                      CardLayout Card, bool EmptyDash, bool Names)
    {
        public static ViewOptions Current(string mode)
        {
            var card = CollectionViewLayout.Card(ConstructorSettings.CardSize);
            var cards = mode == CollectionViewLayout.Cards;
            return new(mode, cards ? card.Limit : ConstructorSettings.ListProperties, ConstructorSettings.ListRowHeight,
                !cards && ConstructorSettings.ListDescription, ConstructorSettings.ListStripes, card,
                ConstructorSettings.CardEmptyDash, ConstructorSettings.PropertyNames);
        }
    }

    /// <summary>Что показано: свойства по выбору и пределу, высота строки или карточки.
    /// <see cref="Provisional"/> — свойства еще не прочитаны: на экране строки «Загрузка…» высотой
    /// карточки со статусом и датой.</summary>
    private sealed record ViewPlan(ViewOptions Options, IReadOnlyList<ViewField> Shown, double CardHeight, double Pitch,
                                   int? DescriptionUnderId, bool Provisional = false)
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
            return new(options, shown, cardHeight, pitch, options.DescriptionUnder ? structure.DescriptionId : null);
        }

        public static ViewPlan Placeholder(ViewOptions options)
        {
            var cards = options.Mode == CollectionViewLayout.Cards;
            var cardHeight = CollectionViewLayout.CardHeight(options.Card, [false, false]);
            var pitch = cards ? cardHeight + CollectionViewLayout.CardGap
                : CollectionViewLayout.ListRowHeight(options.ListHeight, options.DescriptionUnder);
            return new(options, [], cardHeight, pitch, null, Provisional: true);
        }
    }

    /// <summary>Запись окна готовым текстом: название, значения показанных свойств по порядку и
    /// описание под названием.</summary>
    private sealed record PreparedRow(int Id, string Title, IReadOnlyList<string> Values, string Description,
                                      string? Background, RowStyle TitleStyle, RowStyle DescriptionStyle, RowStyle[] Styles)
    {
        // Длинное описание размечать целиком незачем: видна одна-три строки.
        private const int DescriptionChars = 2000;

        public static IReadOnlyList<PreparedRow> Read(ConstructorRepository reader, int collection, List<DbRecord> rows,
                                                      int[] ids, ViewPlan plan, ViewStructure structure)
        {
            if (rows.Count == 0) return [];
            var valueIds = plan.Shown.Where(f => !FieldTypeInfo.IsRelation(f.Field.FieldType)
                                                 && !FieldTypeInfo.IsAuditComputed(f.Field.FieldType))
                .Select(f => f.Field.Id!.Value)
                .Concat(new[] { plan.DescriptionUnderId }.OfType<int>())
                .Distinct().ToList();
            var values = valueIds.Count > 0 ? reader.GetFieldValuesBatch(ids, valueIds) : [];
            var links = plan.Shown.Where(f => FieldTypeInfo.IsRelation(f.Field.FieldType))
                .ToDictionary(f => f.Field.Id!.Value, f => reader.GetRelationLinksBatch(f.Field.Id!.Value, ids));
            var keys = plan.Shown.Select(f => f.Key).Prepend(TableRowVm.TitleKey).ToList();
            var descriptionKey = plan.DescriptionUnderId?.ToString();
            if (descriptionKey is not null) keys.Add(descriptionKey);
            var cells = reader.GetViewCellColors(collection, ids, keys.ToArray());
            var result = new List<PreparedRow>(rows.Count);
            foreach (var row in rows)
            {
                var id = row.Id!.Value;
                var own = values.GetValueOrDefault(id);
                string Raw(int field) => own?.GetValueOrDefault(field) ?? "";
                var recordStyle = structure.Styles.GetValueOrDefault(id);
                RowStyle Resolve(string key) => RowStyle.Resolve(cells.GetValueOrDefault((id, key)), recordStyle,
                    structure.ColumnStyles.GetValueOrDefault(key));
                var title = Resolve(TableRowVm.TitleKey);
                var description = descriptionKey is null ? recordStyle : Resolve(descriptionKey);
                var styles = new RowStyle[plan.Shown.Count];
                var texts = new string[plan.Shown.Count];
                for (var i = 0; i < texts.Length; i++)
                {
                    var f = plan.Shown[i];
                    styles[i] = Resolve(f.Key);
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
                    plan.DescriptionUnderId is { } d ? Plain(Raw(d)) : "", recordStyle.Bg, title, description, styles));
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
            return new(f, icon, icon is null ? null : AppTheme.Brush(FieldTypeIcons.BrushKey(iconKey)), name, pill,
                CollectionViewLayout.ListColumnWidth(f.FieldType, f.IsDescription, person, names ? f.Name.Length : 0));
        }
    }
}
