using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SmartBase.Core.Search;
using SmartBase.Database;
using SmartBase.Utils;
using Path = Avalonia.Controls.Shapes.Path;

namespace SmartBase.Controls.Components;

/// <summary>
/// Список поиска по данным под полем поиска полосы заголовка (Ctrl+Shift+F). Запрос набирается в
/// самом поле полосы (<see cref="Attach"/>), панель показывает найденное и ведет выбор: стрелки,
/// Enter, Tab, Esc приходят из поля. Ищет группы, коллекции, свойства и
/// записи всех допущенных баз — и только их: настройки, команды и справка сюда не входят.
/// <para>Строение баз (группы, коллекции, свойства) читается в фоне при каждом открытии и
/// сравнивается в памяти на каждое нажатие. Записи ищет база (<see cref="DataSearchService"/>)
/// через 250 мс после последнего нажатия; ответ приходит частями и показывается сразу. Пока идет
/// новый поиск, прежние найденные записи сверяются с новым запросом заново: на экране только то,
/// что ему отвечает, просто еще не все. Записей показывается не больше
/// <see cref="DataSearchService.RecordLimit"/>, о большем говорит «100+».</para>
/// <para>Пока запрос пуст, панель показывает «Где искать» — плитки разделов с числом данных в
/// базах — и недавние запросы; справки по записи запроса в панели нет.</para>
/// <para>Язык запроса, разделы, подсказки и плитки — как в макете (mockup/js/search.js,
/// mockup/js/titlebar.js); подробно — docs/developer/features/data-search.md.</para>
/// </summary>
public partial class DataSearchPanel : UserControl
{
    // В разделе «Все» длинные разделы свернуты: записей видно больше — их ищут чаще.
    private const int RecordsInAll = 8;
    private const int OthersInAll  = 5;
    // В выбранном разделе и по «Показать еще» строки добавляются порциями: тысяча свойств
    // с «датой» в названии не должна строиться разом.
    private const int Page         = 100;
    private const int RecentLimit  = 5;
    private const int SnippetWidth = 80;
    private const double PlaceWidth = 220;
    private static readonly TimeSpan RecordDelay = TimeSpan.FromMilliseconds(250);

    // Недавние запросы — на время работы программы.
    private static readonly List<string> Recent = [];

    /// <summary>Выбрали найденное: Enter, щелчок по строке (раздел — по открытому) или по значку
    /// раздела у записи (раздел выбран явно).</summary>
    public event EventHandler<DataSearchReveal>? Revealed;

    /// <summary>Панель закрылась (полоса заголовка возвращает поле поиска).</summary>
    public event EventHandler? Closed;

    /// <summary>Базы, по которым идет поиск: допущенные смонтированные. Спрашиваются при каждом
    /// открытии.</summary>
    public Func<IReadOnlyList<DataSearchBase>>? Sources { get; set; }

    /// <summary>Где был фокус до поиска (окно помнит последний фокус вне поиска): туда он
    /// возвращается, когда поиск закрыли.</summary>
    public Func<IInputElement?>? FocusBefore { get; set; }

    // Поле запроса — на полосе заголовка. Закрытое поле пустое («Поиск по данным»), прежний
    // запрос возвращается при открытии выделенным.
    private TextBox Query = null!;
    private string _lastQuery = "";
    private bool _writing;

    private IReadOnlyList<DataSearchBase> _bases = [];
    private SearchCatalog? _catalog;
    private CancellationTokenSource? _catalogRead;

    private SearchKind? _scope;
    private readonly Dictionary<SearchKind, int> _shown = [];
    private readonly List<(SearchKind? Kind, Chip Chip)> _chips = [];
    private readonly List<(SearchKind? Kind, Tile Tile)> _tiles = [];
    private readonly List<RowAction> _actions = [];
    private readonly List<Border> _rows = [];
    private int _active = -1;
    private string _renderedText = "";
    private int _renderedCaret = -1;

    // Найденные записи: последний полный ответ базы или ответ, который сейчас приходит частями.
    private readonly List<SearchHit> _records = [];
    private readonly HashSet<string> _recordKeys = [];
    private bool _recordsMore;
    private bool _recordsRunning;
    private string? _recordsFor;
    private CancellationTokenSource? _recordsSearch;
    private readonly DispatcherTimer _recordTimer;
    private bool _renderQueued;
    private bool _chipPressed;
    private IInputElement? _focusBefore;

    private enum RowKind { Replace, Query, More, Open }
    private sealed record RowAction(RowKind Kind, SearchSuggestion? Hint = null, string? Text = null,
                                    SearchKind? Group = null, SearchHit? Hit = null)
    {
        // Одна и та же строка в соседних отрисовках: по ней выбор переживает новую порцию записей.
        public string Key => Kind switch
        {
            RowKind.Open    => "open " + Hit?.Item.Key,
            RowKind.Replace => $"hint {Hint?.Start} {Hint?.Insert}",
            RowKind.More    => "more " + Group,
            _               => "query " + Text,
        };
    }
    private sealed record Chip(Button Button, Path? Icon, TextBlock Count);
    private sealed record Tile(Button Button, Path Icon, TextBlock Count);

    public DataSearchPanel()
    {
        InitializeComponent();
        ZoomHost.Bind(LayoutTransformControl.LayoutTransformProperty, ZoomHost.GetResourceObservable("AppZoomTransform"));

        _recordTimer = new DispatcherTimer { Interval = RecordDelay };
        _recordTimer.Tick += (_, _) =>
        {
            _recordTimer.Stop();
            StartRecords();
        };

        BuildScopes();
        BuildTiles();
        BuildKeys();
        AddHandler(KeyDownEvent, OnPanelKeyDown, RoutingStrategies.Tunnel);
        SizeChanged += (_, _) => UpdateBoxSize();
    }

    /// <summary>Подключить поле запроса полосы заголовка: набор в нем ищет, стрелки, Enter, Tab и
    /// Esc ведут список.</summary>
    public void Attach(TextBox query)
    {
        Query = query;
        query.TextChanged += (_, _) =>
        {
            if (!IsVisible || _writing) return;
            _shown.Clear();
            QueueRecords();
            QueueRender();
        };
        // Курсор, перенесенный стрелками или щелчком, меняет условие, к которому нужна подсказка.
        query.PropertyChanged += (_, e) =>
        {
            if (IsVisible && e.Property == TextBox.CaretIndexProperty) QueueRender();
        };
        query.AddHandler(KeyDownEvent, OnPanelKeyDown, RoutingStrategies.Tunnel);
    }

    public bool IsOpen => IsVisible;

    /// <summary>Открыть список под полем (или вернуть фокус в поле, если он открыт): прежний запрос
    /// выделен, строение баз читается заново.</summary>
    public void Open()
    {
        if (!IsVisible)
        {
            _focusBefore = FocusBefore?.Invoke();
            _writing = true;
            Query.Text = _lastQuery;
            _writing = false;
            IsVisible = true;
            Scaling.ScaleChanged += OnScaleChanged;
            AppTheme.Changed     += QueueRender;
            UpdateBoxSize();
            ReadCatalog();
            Render(resetActive: true);
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsVisible) return;
            Query.Focus();
            Query.SelectAll();
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Закрыть список. Фокус возвращается туда, где он был до открытия, если поиск закрыли
    /// клавишей или щелчком по затемнению, а не уходом в другое место окна; курсор в закрытом поле
    /// не остается.</summary>
    public void Close(bool restoreFocus)
    {
        if (!IsVisible) return;
        var inside = Query.IsKeyboardFocusWithin || Box.IsKeyboardFocusWithin;
        IsVisible = false;
        _lastQuery = Query.Text ?? "";
        _writing = true;
        Query.Text = "";
        _writing = false;
        Scaling.ScaleChanged -= OnScaleChanged;
        AppTheme.Changed     -= QueueRender;
        _recordTimer.Stop();
        _recordsSearch?.Cancel();
        _recordsSearch = null;
        _recordsRunning = false;
        _recordsFor = null;
        _catalogRead?.Cancel();
        Closed?.Invoke(this, EventArgs.Empty);
        if (restoreFocus || inside)
        {
            if (_focusBefore is InputElement { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } before) before.Focus();
            else if (inside) TopLevel.GetTopLevel(this)?.Focus();
            // Поле на полосе видно и после закрытия: если фокус вернуть некуда, курсор из него
            // уходит, иначе набор в закрытое поле ничего бы не искал.
            if (Query.IsKeyboardFocusWithin) TopLevel.GetTopLevel(this)?.FocusManager?.ClearFocus();
        }
        _focusBefore = null;
    }

    /// <summary>Внутри ли поиска элемент — списка или поля на полосе (нажатие на нем поиск не
    /// закрывает).</summary>
    public bool Holds(Visual? visual) => visual is not null
        && (ReferenceEquals(visual, Box) || Box.IsVisualAncestorOf(visual)
            || ReferenceEquals(visual, Query) || Query.IsVisualAncestorOf(visual));

    // ── Данные ───────────────────────────────────────────────────────────────

    private void ReadCatalog()
    {
        _catalogRead?.Cancel();
        var read  = _catalogRead = new CancellationTokenSource();
        var bases = _bases = Sources?.Invoke() ?? [];
        _ = Task.Run(() => DataSearchService.ReadCatalog(bases, read.Token), read.Token).ContinueWith(task =>
            Dispatcher.UIThread.Post(() =>
            {
                if (task.IsFaulted) Serilog.Log.Warning(task.Exception, "Поиск по данным: строение баз не прочитано");
                if (!ReferenceEquals(read, _catalogRead) || !IsVisible) return;
                if (task.IsCompletedSuccessfully) _catalog = task.Result;
                // Строение новое: записи ищутся заново с ним.
                _recordsFor = null;
                QueueRecords(now: true);
                Render(resetActive: _actions.Count == 0);
            }), TaskScheduler.Default);
    }

    // Поиск записей ждет паузы в наборе; запрос без условий записей не ищет.
    private void QueueRecords(bool now = false)
    {
        var text = Query.Text ?? "";
        if (text == _recordsFor && !now) return;
        _recordTimer.Stop();
        _recordsSearch?.Cancel();
        _recordsSearch = null;
        if (_catalog is null || !SearchQuery.Parse(text).IsEffective)
        {
            ClearRecords();
            _recordsRunning = false;
            _recordsFor = _catalog is null ? null : text;
            return;
        }
        _recordsRunning = true;
        if (now) StartRecords();
        else _recordTimer.Start();
    }

    private void StartRecords()
    {
        if (_catalog is not { } catalog || !IsVisible) return;
        var text   = Query.Text ?? "";
        var query  = SearchQuery.Parse(text);
        var bases  = _bases;
        var search = _recordsSearch = new CancellationTokenSource();
        var found  = new List<SearchHit>();
        _recordsRunning = true;
        _ = Task.Run(() => DataSearchService.SearchRecords(bases, catalog, query, batch =>
            {
                lock (found) found.AddRange(batch);
                Dispatcher.UIThread.Post(() =>
                {
                    if (!ReferenceEquals(search, _recordsSearch)) return;
                    foreach (var hit in batch) AddRecord(hit);
                    QueueRender();
                });
            }, search.Token), search.Token)
            .ContinueWith(task => Dispatcher.UIThread.Post(() =>
            {
                if (task.IsFaulted) Serilog.Log.Warning(task.Exception, "Поиск по данным: записи не прочитаны");
                if (!ReferenceEquals(search, _recordsSearch)) return;
                _recordsSearch  = null;
                _recordsRunning = false;
                _recordsFor     = text;
                if (task.IsCompletedSuccessfully)
                {
                    // Полный ответ заменяет все прежнее: в нем ровно то, что нашла база.
                    ClearRecords();
                    lock (found) foreach (var hit in found) AddRecord(hit);
                    _recordsMore = task.Result;
                }
                QueueRender();
            }), TaskScheduler.Default);
    }

    private void ClearRecords()
    {
        _records.Clear();
        _recordKeys.Clear();
        _recordsMore = false;
    }

    private void AddRecord(SearchHit hit)
    {
        if (_recordKeys.Add(hit.Item.Key)) _records.Add(hit);
        else _records[_records.FindIndex(r => r.Item.Key == hit.Item.Key)] = hit;
    }

    // ── Показ ────────────────────────────────────────────────────────────────

    private void QueueRender()
    {
        if (_renderQueued) return;
        _renderQueued = true;
        Dispatcher.UIThread.Post(() => Render(resetActive: (Query.Text ?? "") != _renderedText || Query.CaretIndex != _renderedCaret),
                                 DispatcherPriority.Background);
    }

    private sealed class Found
    {
        public required SearchKindInfo Kind { get; init; }
        public List<SearchHit> Hits { get; } = [];
    }

    private void Render(bool resetActive)
    {
        _renderQueued = false;
        if (!IsVisible) return;
        var text      = Query.Text ?? "";
        var caret     = Math.Clamp(Query.CaretIndex, 0, text.Length);
        var query     = SearchQuery.Parse(text);
        var effective = query.IsEffective;
        var textChanged = text != _renderedText;
        _renderedText  = text;
        _renderedCaret = Query.CaretIndex;

        var found = SearchCatalog.Kinds.ToDictionary(k => k.Kind, k => new Found { Kind = k });
        if (effective && _catalog is { } catalog)
        {
            foreach (var item in catalog.StructureItems)
                if (SearchMatcher.Match(item, query) is { } hit) found[item.Kind].Hits.Add(hit);
            foreach (var record in _records)
                if (SearchMatcher.Match(record.Item, query) is { } hit) found[SearchKind.Record].Hits.Add(hit);
        }
        var order = Comparer<SearchHit>.Create(SearchMatcher.Compare);
        foreach (var section in found.Values)
        {
            var sorted = section.Hits.Order(order).ToList();
            section.Hits.Clear();
            section.Hits.AddRange(sorted);
        }

        var previous = _active >= 0 && _active < _actions.Count ? _actions[_active].Key : null;
        Results.Children.Clear();
        _actions.Clear();
        _rows.Clear();

        var hints = _catalog?.Vocabulary.Suggest(text, caret) ?? [];
        AddSection("Подсказки", hints.Select(hint => (Control)AddRow(SuggestionRow(hint), new RowAction(RowKind.Replace, Hint: hint))).ToList());

        // Пустой запрос: «Где искать» (плитки над списком) и недавние запросы. Кнопок разделов над
        // списком нет: их место заняли плитки.
        var blank = text.Trim().Length == 0;
        Where.IsVisible     = blank;
        ScopesBar.IsVisible = !blank;
        if (blank)
        {
            UpdateTiles();
            AddSection("Недавние запросы", Recent.Select(recent =>
                (Control)AddRow(RecentRow(recent), new RowAction(RowKind.Query, Text: recent))).ToList(),
                action: HeadingAction("Очистить", ClearRecent));
        }

        var counts = found.ToDictionary(pair => pair.Key, pair => pair.Value.Hits.Count);
        var total  = counts.Values.Sum();
        if (effective)
        {
            var shownSections = found.Values.Where(s => s.Hits.Count > 0 && (_scope is null || _scope == s.Kind.Kind)).ToList();
            foreach (var section in shownSections) AddFoundSection(section);
            // Ответ «нет» и ожидание базы стоят по центру списка: под найденным, пока база ищет
            // записи, или вместо него. Нижняя строка их не повторяет.
            var waiting = _recordsRunning && _scope is null or SearchKind.Record;
            if (shownSections.Count > 0) { if (waiting) Results.Children.Add(Pending()); }
            else Results.Children.Add(waiting ? Searching() : Empty(total));
        }

        UpdateChips(effective, counts);
        UpdateCount(text, effective, total, _scope is { } scope ? counts[scope] : total);

        // Выбран вариант, который откроет Enter: подсказка, иначе первое найденное. Новая порция
        // записей выбор не сбивает: выбранная строка остается выбранной и на новом месте, а если
        // выбора не было (записи еще искались), выбирается первое найденное.
        var kept = resetActive || previous is null ? -1 : _actions.FindIndex(a => a.Key == previous);
        if (kept >= 0) SetActive(kept, scroll: false);
        else
        {
            var first = _actions.FindIndex(a => a.Kind == RowKind.Replace);
            SetActive(first >= 0 ? first : effective ? _actions.FindIndex(a => a.Kind == RowKind.Open) : -1, scroll: false);
        }
        if (textChanged) ResultsScroll.Offset = default;
    }

    private void AddFoundSection(Found section)
    {
        var kind  = section.Kind.Kind;
        var limit = _shown.TryGetValue(kind, out var shown) ? shown
                  : _scope is null ? (kind == SearchKind.Record ? RecordsInAll : OthersInAll) : Page;
        var panel = new StackPanel();
        var heading = Heading(section.Kind.Title, bold: true, section.Kind.Icon);
        var count = new Border
        {
            Padding = new Thickness(6, 0), CornerRadius = Radius("RadiusPill"), Background = Brush("BrushSecondaryBg"),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = CountText(kind, section.Hits.Count), Foreground = Brush("BrushSecondaryText") },
        };
        DockPanel.SetDock(count, global::Avalonia.Controls.Dock.Right);
        heading.Children.Insert(0, count);
        panel.Children.Add(heading);
        foreach (var hit in section.Hits.Take(limit))
            panel.Children.Add(AddRow(ResultRow(hit, _actions.Count), new RowAction(RowKind.Open, Hit: hit), result: true));
        var rest = section.Hits.Count - limit;
        if (rest > 0)
            panel.Children.Add(AddRow(new TextBlock { Text = $"Показать еще {rest}", Foreground = Brush("BrushLink"), VerticalAlignment = VerticalAlignment.Center },
                                      new RowAction(RowKind.More, Group: kind)));
        Results.Children.Add(panel);
    }

    private string CountText(SearchKind kind, int count) =>
        kind == SearchKind.Record && _recordsMore ? $"{count}+" : count.ToString();

    private void AddSection(string title, IReadOnlyList<Control> rows, Control? action = null)
    {
        if (rows.Count == 0) return;
        var panel   = new StackPanel();
        var heading = Heading(title, bold: false, icon: null);
        if (action is not null)
        {
            DockPanel.SetDock(action, global::Avalonia.Controls.Dock.Right);
            heading.Children.Insert(0, action);
        }
        panel.Children.Add(heading);
        foreach (var row in rows) panel.Children.Add(row);
        Results.Children.Add(panel);
    }

    // Ссылка справа в заголовке раздела. Фокуса не берет: курсор остается в поле запроса.
    private static Button HeadingAction(string text, Action click)
    {
        var button = new Button { Classes = { "headingAction" }, Content = new TextBlock { Text = text } };
        button.Click += (_, _) => click();
        return button;
    }

    // «Очистить» у недавних запросов: раздел пропадает, курсор возвращается в поле.
    private void ClearRecent()
    {
        Recent.Clear();
        Render(resetActive: true);
        Query.Focus();
    }

    // Заголовок раздела списка: серый, у раздела найденного — значок вида и жирное название.
    private DockPanel Heading(string title, bool bold, string? icon)
    {
        var heading = new DockPanel { Margin = new Thickness(12, 9, 12, 4), LastChildFill = true };
        var start = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (icon is not null) start.Children.Add(Icon(icon, 14, Brush("BrushSecondaryText")));
        start.Children.Add(new TextBlock
        {
            Text = title, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Brush(bold ? "BrushHeading" : "BrushSecondaryText"),
            FontWeight = bold ? Resource("FontWeightBold", FontWeight.SemiBold) : FontWeight.Normal,
        });
        heading.Children.Add(start);
        return heading;
    }

    private Border AddRow(Control content, RowAction action, bool result = false)
    {
        var index = _actions.Count;
        _actions.Add(action);
        var row = new Border { Classes = { "searchRow" }, Child = content };
        if (result) row.Classes.Add("result");
        row.PointerEntered += (_, _) => { if (_active != index) SetActive(index, scroll: false); };
        // Нажатие на строке не уводит фокус из поля запроса.
        row.PointerPressed += (_, e) => e.Handled = true;
        row.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Left || !row.IsPointerOver) return;
            e.Handled = true;
            Activate(index);
        };
        _rows.Add(row);
        return row;
    }

    private Control SuggestionRow(SearchSuggestion hint)
    {
        var row = new DockPanel { LastChildFill = true };
        var icon = hint.FieldType is { } type ? FieldTypeIcons.KeyForType(type)
                 : hint.PlaceKey == SearchQuery.GroupKey ? "IconFolder"
                 : hint.PlaceKey == SearchQuery.CollectionKey ? "IconCollection" : null;
        if (icon is not null) DockLeft(row, Icon(icon, 14, Brush("BrushSecondaryText"), new Thickness(0, 0, 10, 0)));
        DockLeft(row, Token(hint.Label, new Thickness(0, 0, 10, 0)));
        row.Children.Add(Plain(hint.Hint, "BrushSecondaryText"));
        return row;
    }

    private Control RecentRow(string text)
    {
        var row = new DockPanel { LastChildFill = true };
        DockLeft(row, Icon("IconHistory", 14, Brush("BrushSecondaryText"), new Thickness(0, 0, 10, 0)));
        row.Children.Add(Plain(text, "BrushPrimaryText"));
        return row;
    }

    // Найденное: значок, название с подсветкой, вторая строка — где совпало, справа — путь в дереве,
    // у записи под ним — значки разделов, где она живет.
    private Control ResultRow(SearchHit hit, int index)
    {
        var item = hit.Item;
        var row  = new DockPanel { LastChildFill = true };
        DockLeft(row, Icon(ItemIcon(item), 16, Brush("BrushSecondaryText"), new Thickness(0, 0, 10, 0)));

        var place = string.Join(" \u203a ", item.Path(withBase: item.Kind == SearchKind.Group || _catalog?.ManyBases == true));
        var side = new StackPanel { Spacing = 2, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        if (place.Length > 0)
        {
            var path = Plain(place, "BrushSecondaryText");
            path.MaxWidth = PlaceWidth;
            path.HorizontalAlignment = HorizontalAlignment.Right;
            side.Children.Add(path);
        }
        if (item.Kind == SearchKind.Record) side.Children.Add(Marks(item, index));
        if (side.Children.Count > 0)
        {
            DockPanel.SetDock(side, global::Avalonia.Controls.Dock.Right);
            row.Children.Add(side);
        }

        var text = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(Marked(item.Title, hit.Terms, "BrushHeading"));
        if (Context(hit) is { } context) text.Children.Add(context);
        row.Children.Add(text);
        return row;
    }

    // Вторая строка: у записи — свойство, в котором совпало (или статус и дата, если совпало
    // только название), у свойства — его тип, у группы и коллекции — сколько в них.
    private Control? Context(SearchHit hit)
    {
        var item = hit.Item;
        if (item.Kind == SearchKind.Record)
        {
            var matched = hit.Evidence.Count > 0;
            var fields  = matched ? hit.Evidence.Take(1).ToList() : SearchCatalog.Recognition(item).ToList();
            if (fields.Count == 0) return null;
            // Последний отрезок занимает остаток строки и обрезается многоточием до места справа.
            var line = new DockPanel { LastChildFill = true };
            for (var i = 0; i < fields.Count; i++)
            {
                var field = fields[i];
                if (i > 0) DockLeft(line, Plain(" \u00b7 ", "BrushSecondaryText"));
                if (FieldTypeIcons.KeyForType(field.FieldType) is { } icon)
                    DockLeft(line, Icon(icon, 14, Brush("BrushSecondaryText"), new Thickness(0, 0, 4, 0)));
                var value = matched ? SearchText.Snippet(field.Text, hit.Terms, SnippetWidth) : field.Text;
                var block = Marked(value, matched ? hit.Terms : [], "BrushSecondaryText", prefix: field.Name + ": ");
                if (i < fields.Count - 1) DockLeft(line, block);
                else line.Children.Add(block);
            }
            return line;
        }
        if (item.Kind == SearchKind.Property)
            return Marked("Тип \u00ab" + item.Info + "\u00bb", hit.Terms, "BrushSecondaryText");
        return item.Info.Length > 0 ? Plain(item.Info, "BrushSecondaryText") : null;
    }

    // Значки разделов записи: «Календарь» — есть дата события (в подсказке день), «Задачи» — есть
    // исполнитель (фамилия и стадия), «Конструктор» — всегда. Щелчок открывает запись там.
    private Control Marks(SearchItem item, int index)
    {
        var marks = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, HorizontalAlignment = HorizontalAlignment.Right };
        void Mark(string section, string icon, string brush, string tip)
        {
            var mark = new Border
            {
                Classes = { "searchMark" }, Tag = section,
                Child = Icon(icon, 14, Brush(brush)),
            };
            ToolTip.SetTip(mark, tip);
            mark.PointerPressed += (_, e) => e.Handled = true;
            mark.PointerReleased += (_, e) =>
            {
                if (e.InitialPressMouseButton != MouseButton.Left || !mark.IsPointerOver) return;
                e.Handled = true;
                Activate(index, section);
            };
            marks.Children.Add(mark);
        }
        if (item.Calendar is { } calendar) Mark(DataSearchReveal.Calendar, "IconCalendarDate", "BrushOrange", "Календарь \u00b7 " + calendar.Text);
        if (item.Task is { } task) Mark(DataSearchReveal.Tasks, "IconSquareCheck", "BrushGreen", "Задача \u00b7 " + task.Text);
        Mark(DataSearchReveal.Constructor, "IconDatabaseCheck", "BrushLink", "Конструктор");
        return marks;
    }

    private static string ItemIcon(SearchItem item) => item.Kind switch
    {
        SearchKind.Group      => "IconFolder",
        SearchKind.Collection => "IconCollection",
        SearchKind.Property   => FieldTypeIcons.KeyForType(item.FieldType) ?? "IconFieldText",
        _                     => "IconFileText",
    };

    private Control Empty(int total)
    {
        var scope = _scope is { } kind ? SearchCatalog.Kind(kind) : null;
        var elsewhere = scope is null ? 0 : total;
        return EmptyBlock(scope is null ? "Таких данных нет" : $"В разделе \u00ab{scope.Title}\u00bb таких данных нет",
                          elsewhere > 0 ? $"В других разделах \u2014 {elsewhere}: выберите \u00abВсе\u00bb."
                                        : "Проверьте написание или уберите часть условий.");
    }

    private Control Searching() => EmptyBlock("Поиск\u2026", null);

    // Группы, коллекции и свойства уже найдены, записи еще ищутся — строка под найденным.
    private Control Pending() => new TextBlock
    {
        Text = "Поиск\u2026", Margin = new Thickness(16, 8, 16, 4), HorizontalAlignment = HorizontalAlignment.Center,
        Foreground = Brush("BrushSecondaryText"),
    };

    private Control EmptyBlock(string title, string? text)
    {
        var block = new StackPanel { Spacing = 4, Margin = new Thickness(16, 22), HorizontalAlignment = HorizontalAlignment.Center };
        block.Children.Add(new TextBlock
        {
            Text = title, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center,
            Foreground = Brush("BrushHeading"), FontWeight = Resource("FontWeightBold", FontWeight.SemiBold),
        });
        if (text is not null)
            block.Children.Add(new TextBlock
            {
                Text = text, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap, Foreground = Brush("BrushSecondaryText"),
            });
        return block;
    }

    // Подвал: только сколько найдено (в выбранном разделе — из скольких всего); «+» — записей больше
    // предела. «Поиск…» и «Таких данных нет» стоят по центру списка, здесь их нет.
    private void UpdateCount(string text, bool effective, int total, int shown)
    {
        if (!effective)
        {
            Count.Text = text.Trim().Length > 0 ? "Допишите условие или выберите подсказку" : "Введите название или любое значение записи";
            return;
        }
        if (shown == 0)
        {
            Count.Text = "";
            return;
        }
        // Пока база ищет записи, общее число еще не известно: «из» не пишется.
        var more = _recordsMore && !_recordsRunning;
        var totalText = total + (more ? "+" : "");
        var shownText = shown + (more && _scope is null or SearchKind.Record ? "+" : "");
        Count.Text = "Найдено: " + shownText + (shownText == totalText || _recordsRunning ? "" : " из " + totalText);
    }

    // ── Разделы ──────────────────────────────────────────────────────────────

    private void BuildScopes()
    {
        AddChip(null, "Все", null);
        foreach (var kind in SearchCatalog.Kinds) AddChip(kind.Kind, kind.Title, kind.Icon);
        // Щелчок по разделу оставляет фокус в поле запроса; клавиатурой фокус остается на разделе.
        Scopes.AddHandler(PointerPressedEvent, (_, _) => _chipPressed = true, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private void AddChip(SearchKind? kind, string title, string? icon)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        Path? path = null;
        if (icon is not null)
        {
            var box = Icon(icon, 14, Brush("BrushSecondaryText"));
            path = (Path)((Canvas)box.Child!).Children[0];
            content.Children.Add(box);
        }
        content.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center });
        var count = new TextBlock { VerticalAlignment = VerticalAlignment.Center, IsVisible = false };
        content.Children.Add(count);
        var button = new Button { Classes = { "scope" }, Content = content, Margin = new Thickness(0, 0, 6, 0) };
        button.Click += (_, _) =>
        {
            var byPointer = _chipPressed;
            _chipPressed = false;
            ChooseScope(kind, focusChip: !byPointer);
        };
        _chips.Add((kind, new Chip(button, path, count)));
        Scopes.Children.Add(button);
    }

    private void ChooseScope(SearchKind? kind, bool focusChip)
    {
        _scope = kind;
        _shown.Clear();
        Render(resetActive: true);
        if (focusChip) ScopeButton(kind).Focus(NavigationMethod.Directional);
        else Query.Focus();
    }

    // Раздел как кнопка выбора: пока запрос пуст — плитка «Где искать», иначе — кнопка над списком.
    private Button ScopeButton(SearchKind? kind) =>
        Where.IsVisible ? _tiles.First(t => t.Kind == kind).Tile.Button : _chips.First(c => c.Kind == kind).Chip.Button;

    // Внутри ли кнопок разделов: плиток или кнопок над списком.
    private bool InScopes(Visual source) => Scopes.IsVisualAncestorOf(source) || Where.IsVisualAncestorOf(source);

    private void UpdateChips(bool effective, IReadOnlyDictionary<SearchKind, int> counts)
    {
        var total = counts.Values.Sum();
        foreach (var (kind, chip) in _chips)
        {
            var current = kind == _scope;
            var count   = kind is { } k ? counts[k] : total;
            // Числа «Все» и «Записи» известны, когда база ответила.
            var known = effective && !(_recordsRunning && kind is null or SearchKind.Record);
            chip.Button.Classes.Set("checked", current);
            chip.Button.Classes.Set("empty", known && count == 0);
            // Как одна группа выбора: клавишей Tab попадают только на выбранный раздел.
            chip.Button.IsTabStop = current;
            chip.Count.IsVisible  = known;
            chip.Count.Text       = kind is null || kind == SearchKind.Record ? (_recordsMore ? $"{count}+" : count.ToString()) : count.ToString();
            chip.Count.Foreground = Brush(current ? "BrushAccent" : "BrushSecondaryText");
            if (chip.Icon is not null) chip.Icon.Stroke = Brush(current ? "BrushAccent" : "BrushSecondaryText");
        }
    }

    // ── Где искать ───────────────────────────────────────────────────────────

    // Плитки пустого запроса: «Все» и виды данных. Сверху значок и название, снизу — что ищется и
    // сколько этого в базах; полностью «где ищет» — в подсказке. Выбор плитки — тот же раздел,
    // что у кнопок над найденным.
    private void BuildTiles()
    {
        var heading = Heading("Где искать", bold: false, icon: null);
        var note = new TextBlock { Text = "щелчок \u2014 искать только там", Foreground = Brush("BrushSecondaryText"), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(note, global::Avalonia.Controls.Dock.Right);
        heading.Children.Insert(0, note);
        Where.Children.Add(heading);

        var grid = new Grid { Margin = new Thickness(8, 2, 8, 4) };
        KeyboardNavigation.SetTabNavigation(grid, KeyboardNavigationMode.Once);
        AddTile(grid, null, "Все", "IconDatabase", "везде сразу", "группы, коллекции, свойства и записи");
        foreach (var kind in SearchCatalog.Kinds) AddTile(grid, kind.Kind, kind.Title, kind.Icon, kind.Hint, kind.Where);
        Where.Children.Add(grid);
        Where.AddHandler(PointerPressedEvent, (_, _) => _chipPressed = true, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private void AddTile(Grid grid, SearchKind? kind, string title, string iconKey, string hint, string where)
    {
        grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        var icon = Icon(iconKey, 16, Brush("BrushSecondaryText"), new Thickness(0, 0, 7, 0));
        var top = new DockPanel { LastChildFill = true };
        DockLeft(top, icon);
        top.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        var count = new TextBlock
        {
            Classes = { "tileCount" }, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Bottom, LineHeight = 18,
            FontSize = Resource("FontSizeMedium", 16.0), FontWeight = Resource("FontWeightBold", FontWeight.SemiBold),
        };
        var low = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 3, 0, 0) };
        DockPanel.SetDock(count, global::Avalonia.Controls.Dock.Right);
        low.Children.Add(count);
        low.Children.Add(new TextBlock
        {
            Text = hint, Foreground = Brush("BrushSecondaryText"), FontSize = Resource("FontSizeSmall", 10.0),
            VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 2), TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var content = new StackPanel();
        content.Children.Add(top);
        content.Children.Add(low);
        var button = new Button { Classes = { "tile" }, Content = content };
        ToolTip.SetTip(button, $"{title}: {where}");
        button.Click += (_, _) =>
        {
            var byPointer = _chipPressed;
            _chipPressed = false;
            ChooseScope(kind, focusChip: !byPointer);
        };
        Grid.SetColumn(button, _tiles.Count);
        grid.Children.Add(button);
        _tiles.Add((kind, new Tile(button, (Path)((Canvas)icon.Child!).Children[0], count)));
    }

    // Выбранная плитка — синяя, у остальных значок серый. Числа — сколько в базах того, что видно:
    // групп, коллекций, свойств и записей; записей больше предела — «10 000+». Пока строение баз
    // читается, чисел нет.
    private void UpdateTiles()
    {
        var catalog = _catalog;
        var records = catalog?.RecordCount ?? 0;
        var more    = catalog?.RecordCountCapped == true;
        foreach (var (kind, tile) in _tiles)
        {
            var current = kind == _scope;
            tile.Button.Classes.Set("checked", current);
            tile.Button.IsTabStop = current;
            tile.Icon.Stroke = Brush(current ? "BrushAccent" : "BrushSecondaryText");
            if (catalog is null)
            {
                tile.Count.Text = "";
                continue;
            }
            var count = kind switch
            {
                null              => catalog.StructureItems.Count + records,
                SearchKind.Record => records,
                { } k             => catalog.StructureItems.Count(item => item.Kind == k),
            };
            tile.Count.Text = count.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)
                            + (more && kind is null or SearchKind.Record ? "+" : "");
        }
    }

    // ── Подвал ───────────────────────────────────────────────────────────────

    private void BuildKeys()
    {
        void Key(string key)
        {
            Keys.Children.Add(new Border { Classes = { "key" }, Child = new TextBlock { Text = key } });
        }
        // Стрелки — значки 12 в квадратных плашках 16 × 16, а не знаки шрифта.
        void Arrow(string icon, bool next)
        {
            var box = new Border { Classes = { "key", "arrow" }, Child = Icon(icon, 12, Brush("BrushPrimaryText")) };
            if (next) box.Classes.Add("next");
            Keys.Children.Add(box);
        }
        void Text(string text) => Keys.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        Arrow("IconArrowUp", next: false);
        Arrow("IconArrowDown", next: true);
        Text("выбрать");
        Key("Enter");
        Text("открыть");
        Key("Esc");
        Text("закрыть");
    }

    // ── Выбор и действия ─────────────────────────────────────────────────────

    private void SetActive(int index, bool scroll)
    {
        _active = index;
        for (var i = 0; i < _rows.Count; i++) _rows[i].Classes.Set("active", i == index);
        if (scroll && index >= 0 && index < _rows.Count) _rows[index].BringIntoView();
    }

    private void Move(int direction)
    {
        var count = _actions.Count;
        if (count == 0) return;
        SetActive(_active < 0 ? (direction > 0 ? 0 : count - 1) : (_active + direction + count) % count, scroll: true);
    }

    private void Activate(int index, string? section = null)
    {
        if (index < 0 || index >= _actions.Count) return;
        var action = _actions[index];
        var value  = Query.Text ?? "";
        switch (action.Kind)
        {
            case RowKind.Replace when action.Hint is { } hint:
                var start = Math.Clamp(hint.Start, 0, value.Length);
                var end   = Math.Clamp(hint.End, start, value.Length);
                Write(value[..start] + hint.Insert + value[end..], start + hint.Insert.Length);
                break;
            case RowKind.Query when action.Text is { } text:
                Write(text, text.Length);
                break;
            case RowKind.More when action.Group is { } kind:
                var limit = _shown.TryGetValue(kind, out var shown) ? shown
                          : _scope is null ? (kind == SearchKind.Record ? RecordsInAll : OthersInAll) : Page;
                _shown[kind] = limit + Page;
                Render(resetActive: false);
                SetActive(Math.Min(index, _actions.Count - 1), scroll: false);
                break;
            case RowKind.Open when action.Hit is { } hit:
                Remember(value.Trim());
                Close(restoreFocus: false);
                Revealed?.Invoke(this, new DataSearchReveal(hit, section));
                break;
        }
    }

    private void Write(string text, int caret)
    {
        Query.Text = text;
        Query.Focus();
        Query.CaretIndex = caret;
        Query.SelectionStart = Query.SelectionEnd = caret;
        Render(resetActive: true);
    }

    private static void Remember(string query)
    {
        if (query.Length == 0) return;
        Recent.Remove(query);
        Recent.Insert(0, query);
        if (Recent.Count > RecentLimit) Recent.RemoveRange(RecentLimit, Recent.Count - RecentLimit);
    }

    private void OnPanelKeyDown(object? sender, KeyEventArgs e)
    {
        if (!IsVisible) return;
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close(restoreFocus: true);
            return;
        }
        // Разделы — одна группа выбора: стрелки и Home/End переключают раздел (и плитки «Где искать»).
        if (e.Source is Visual source && InScopes(source)
            && e.Key is Key.Left or Key.Right or Key.Home or Key.End)
        {
            e.Handled = true;
            var order = _chips.Select(c => c.Kind).ToList();
            var at    = order.IndexOf(_scope);
            var next  = e.Key switch
            {
                Key.Home  => 0,
                Key.End   => order.Count - 1,
                Key.Right => (at + 1) % order.Count,
                _         => (at - 1 + order.Count) % order.Count,
            };
            ChooseScope(order[next], focusChip: true);
            return;
        }
        if (e.Key is Key.Down or Key.Up)
        {
            e.Handled = true;
            Move(e.Key == Key.Down ? 1 : -1);
            return;
        }
        var inQuery = ReferenceEquals(e.Source, Query) || e.Source is Visual v && Query.IsVisualAncestorOf(v);
        // Из разделов Tab возвращает в поле запроса: фокус не уходит из поиска.
        if (!inQuery)
        {
            if (e.Key == Key.Tab && e.Source is Visual chip && InScopes(chip))
            {
                e.Handled = true;
                Query.Focus(NavigationMethod.Tab);
            }
            return;
        }
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            Activate(_active);
            return;
        }
        if (e.Key == Key.Tab && e.KeyModifiers == KeyModifiers.None)
        {
            // Tab принимает подсказку: выбранную, иначе первую.
            var hint = _active >= 0 && _active < _actions.Count && _actions[_active].Kind == RowKind.Replace
                ? _active : _actions.FindIndex(a => a.Kind == RowKind.Replace);
            e.Handled = true;
            // Подсказок нет — Tab ведет к разделам списка (у пустого запроса — к плиткам).
            if (hint < 0) ScopeButton(_scope).Focus(NavigationMethod.Tab);
            else Activate(hint);
        }
    }

    // ── Размер ───────────────────────────────────────────────────────────────

    private void OnScaleChanged(double _) => UpdateBoxSize();

    // Ширина — до 640, но с полями 12 по краям окна; высота — до 580 и до края окна с полем 12.
    // Список под масштабом интерфейса, поэтому место окна считается в его единицах; верх — под
    // полем полосы, которая не масштабируется.
    private void UpdateBoxSize()
    {
        var zoom = Math.Max(0.1, Scaling.Current);
        var w = Bounds.Width / zoom;
        var h = (Bounds.Height - ZoomHost.Margin.Top) / zoom;
        if (w <= 0 || h <= 0) return;
        Box.Width     = Math.Max(240, Math.Min(640, w - 24));
        Box.MaxHeight = Math.Max(200, Math.Min(580, h - 12));
    }

    // ── Мелкие строители ─────────────────────────────────────────────────────

    private static void DockLeft(DockPanel panel, Control child)
    {
        DockPanel.SetDock(child, global::Avalonia.Controls.Dock.Left);
        panel.Children.Add(child);
    }

    private TextBlock Plain(string text, string brush) => new()
    {
        Text = text, Foreground = Brush(brush), VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    // Текст с подсветкой совпавших слов (желтая подложка, как в макете).
    private TextBlock Marked(string text, IReadOnlyList<string> terms, string brush, string prefix = "")
    {
        var block = new TextBlock
        {
            Foreground = Brush(brush), VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var inlines = block.Inlines!;
        if (prefix.Length > 0) inlines.Add(new Run(prefix) { Foreground = Brush("BrushPrimaryText") });
        var at = 0;
        foreach (var (start, end) in SearchText.Highlights(text, terms))
        {
            if (start > at) inlines.Add(new Run(text[at..start]));
            inlines.Add(new Run(text[start..end]) { Background = Brush("BrushHighlight") });
            at = end;
        }
        if (at < text.Length) inlines.Add(new Run(text[at..]));
        return block;
    }

    private Border Token(string text, Thickness margin) => new()
    {
        Classes = { "token" }, Margin = margin,
        Child = new TextBlock { Text = text },
    };

    private Viewbox Icon(string key, double size, IBrush stroke, Thickness margin = default,
                         VerticalAlignment align = VerticalAlignment.Center) => new()
    {
        Width = size, Height = size, Margin = margin, VerticalAlignment = align,
        Child = new Canvas
        {
            Width = 24, Height = 24,
            Children =
            {
                new Path
                {
                    Data = Lookup(key) as Geometry,
                    Stroke = stroke, StrokeThickness = Resource("IconStrokeSmall", 1.8),
                    StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
                },
            },
        },
    };

    // Кисти палитры общие на приложение и меняют цвет вместе с темой: держать их можно.
    private IBrush Brush(string key) => Lookup(key) as IBrush ?? Brushes.Transparent;

    private CornerRadius Radius(string key) => Resource(key, new CornerRadius(4));

    private T Resource<T>(string key, T fallback) => Lookup(key) is T typed ? typed : fallback;

    // Разделы строятся еще до того, как панель попала в окно: тогда ресурсы берутся у приложения.
    private object? Lookup(string key)
    {
        if (this.TryFindResource(key, out var value)) return value;
        return Application.Current is { } app && app.TryFindResource(key, out value) ? value : null;
    }
}

/// <summary>Выбранное найденное и раздел, в котором его открыть: null — по открытому разделу
/// (Enter, щелчок по строке).</summary>
public sealed record DataSearchReveal(SearchHit Hit, string? Section)
{
    public const string Calendar    = "calendar";
    public const string Tasks       = "tasks";
    public const string Constructor = "constructor";
}
