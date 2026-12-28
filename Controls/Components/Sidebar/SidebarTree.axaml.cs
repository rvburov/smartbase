using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.ComponentModel;
using SmartBase.Controls.Dialogs;
using SmartBase.Core.Exporters;
using SmartBase.Core.Importers;
using SmartBase.Core.Importers.TableSources;
using SmartBase.Core.Models;
using Serilog;
using SmartBase.Database;
using SmartBase.Database.Repositories;
using SmartBase.Utils;
using SmartBase.Controls.Behaviors;

namespace SmartBase.Controls.Components;

public enum SidebarMode { Calendar, Constructor, Tasks }

public static class SidebarModes
{
    // Разделы-агрегаты (календарь, задачи, библиотека) собирают записи из ОТМЕЧЕННЫХ коллекций:
    // у строки коллекции есть галочка, клик по строке ее переключает, галочки помнятся между
    // запусками. Конструктор устроен иначе — там коллекцию открывают, галочек нет.
    //
    // Правило живет ОДНОЙ функцией, потому что от него зависят три разных места: видимость
    // галочки, отступ под нее и поведение клика. Пока перечисление режимов было переписано в
    // каждом из них, библиотека приехала с галочками в логике и без них на экране: ChecksMode
    // про нее знал, строка дерева — нет. Новый раздел добавляется здесь, и он получает
    // сайдбар целиком.
    public static bool HasChecks(this SidebarMode mode) =>
        mode is SidebarMode.Calendar or SidebarMode.Tasks;
}

public partial class SidebarTree : UserControl
{
    // Календарь: активные id — по БД (DbId → набор id коллекций), т.к. id не уникальны между БД.
    public event EventHandler<Dictionary<int, HashSet<int>>>? ActiveIdsChanged;
    public event EventHandler?                                CalendarsChanged;

    // Конструктор: выбор несет (DbId, CollectionId) — при мульти-маунте id не уникален между БД.
    public event EventHandler<EntityRef>? CollectionSelected;
    public event EventHandler<int>?       CollectionDeleted;
    public event EventHandler?            RequestRefresh;
    // Клик по запертой базе (без допуска) — MainWindow предлагает ввести пароль.
    public event EventHandler<int>?       DatabaseUnlockRequested;
    // Клик по еще не смонтированной базе (в очереди/обновляется/недоступна) —
    // MainWindow показывает подсказку с текущим статусом.
    public event EventHandler<int>?       PendingDatabaseTapped;
    // Клик по коллекции, просмотр которой запрещен правами (замок) — MainWindow
    // поясняет, что доступ закрыт администратором. Аргумент — имя коллекции.
    public event EventHandler<string>?    CollectionAccessDenied;

    /// <summary>
    /// Из меню коллекции попросили прочитать ее документы (библиотека документов). Само чтение
    /// делает раздел: сайдбар не знает ни про кеш текста, ни про очередь.
    /// </summary>

    // Смонтированные БД сайдбара. В режиме календаря — одна (дефолт). В конструкторе —
    // все из рабочего пространства, и каждая показывается корневым узлом (_showRoots).
    // Locked — база смонтирована, но текущий пользователь не допущен (нет IsApproved и
    // не админ): корень показывается с замком, дети не строятся, клик — запрос доступа.
    // Снимок структуры базы (группы/коллекции) читается ОДИН раз за Refresh — в BuildDbChildren —
    // и дальше служит галочкам, набору активных коллекций и чистке ключей. Раньше каждая из этих
    // операций ходила в базу заново: при потере сетевой папки сайдбар на UI-потоке ждал таймаут
    // каждой мертвой базы по несколько раз, а чтение без catch (ключи для галочек) роняло
    // приложение. Readable=false — последнее чтение не удалось: снимок остается прежним, а
    // галочки такой базы не чистятся (см. PersistChecks).
    private sealed class MountedDb(int dbId, string name, ConstructorRepository repo, bool locked = false, bool isPostgres = false)
    {
        public int                   DbId        { get; } = dbId;
        public string                Name        { get; } = name;
        public ConstructorRepository Repo        { get; } = repo;
        public bool                  Locked      { get; } = locked;
        public bool                  IsPostgres  { get; } = isPostgres;
        public List<DbGroup>         Groups      { get; set; } = [];
        public List<DbCollection>    Collections { get; set; } = [];
        // Коллекции, подключенные к разделу (поле-дата календаря / исполнитель задач). null —
        // список не ограничен: настройка раздела выключена или это конструктор.
        public HashSet<int>?         InSection   { get; set; }
        public bool                  Readable    { get; set; }
        // Повтор чтения после BUSY уже назначен: один на серию, снимается удачным чтением.
        public bool                  BusyRetried { get; set; }
        public bool                  Reading     { get; set; }
        public bool                  ReadAgain   { get; set; }
        // Начало последнего чтения структуры (ChangeBus.Now) — стенды проверяют, какие базы
        // дерево перечитало в ответ на правку.
        public long                  ReadStamp   { get; set; }
    }
    private readonly List<MountedDb> _dbs = [];

    // Надпись под именем СМОНТИРОВАННОЙ базы («снова доступна» после возврата — ставит
    // MainWindow на несколько секунд). Дерево пересобирается часто, поэтому текст хранится
    // и применяется при каждой сборке строк, пока его не снимут (null).
    private readonly Dictionary<int, string> _dbStatus = [];

    public void SetDatabaseStatus(int dbId, string? text)
    {
        if (text is null) _dbStatus.Remove(dbId);
        else              _dbStatus[dbId] = text;
        foreach (var row in _rows)
            if (row.Node.IsDatabase && !row.Node.IsPending && row.Node.DbId == dbId)
                row.SetStatus(text ?? "", false);
    }
    private bool _showRoots;

    // Еще не смонтированные БД (фоновая очередь): узел-заглушка с именем и статусной
    // строкой («в очереди…» / «Обновление · 45% · ≈ 2 мин» / «недоступна…»). Содержимое
    // не строится — до готовности ни один модуль в базу не лезет. Статус обновляется
    // живьем через UpdatePendingStatus без перестройки дерева.
    private readonly List<PendingDb> _pending = [];

    private SidebarMode _mode = SidebarMode.Calendar;
    private SortState _sortState = SortState.None;
    private bool _expandedAll;

    // Режимы с чекбоксами видимости коллекций (календарь, задачи и библиотека ведут себя одинаково).
    private bool ChecksMode => _mode.HasChecks();

    // Настройка раздела «только подключенные коллекции»: календарь прячет коллекции без
    // включенного поля-даты, задачи — без исполнителя, библиотека — без файлового свойства.
    // Такие коллекции в раздел ничего не дают, и их галочки ни на что не влияют. Конструктор
    // показывает все всегда.
    private bool OnlyInSection => _mode switch
    {
        SidebarMode.Calendar => CalendarSettings.SidebarOnlyInSection,
        SidebarMode.Tasks    => TaskSettings.SidebarOnlyInSection,
        _                    => false,
    };

    // Значение настройки, с которым построено дерево, — перестроить, когда его поменяли.
    private bool _renderedOnlyInSection;

    // Коллекция, для которой открыто контекстное меню. Снятый в меню последний тумблер поля
    // отключает ее от раздела, а дерево перестраивается по коммиту, не дожидаясь закрытия
    // меню, — строка исчезла бы прямо под ним. Пока меню открыто, фильтр ее не прячет;
    // закрылось — дерево строится заново уже без нее.
    private (int Db, int Id)? _menuPinned;

    // Активны все коллекции, кроме явно отключенных пользователем.
    // Ключ — (DbId, CollectionId): id коллекций не уникальны между БД.
    // Набор переживает перезапуск: снятые галочки лежат в app.db (см. RestoreChecks).
    private readonly HashSet<(int Db, int Id)> _uncheckedIds = [];
    private bool _checksRestored;
    // Свернутые корни-БД (по DbId) — чтобы состояние раскрытия переживало Refresh.
    private readonly HashSet<int> _collapsedDbRoots = [];

    private List<SidebarNode> _roots = [];
    private readonly ObservableCollection<SidebarRow> _rows = [];

    private ConstructorRepository? RepoFor(int dbId) => _dbs.FirstOrDefault(d => d.DbId == dbId)?.Repo;
    private ConstructorRepository? RepoOf(SidebarNode node) => RepoFor(node.DbId);
    private int DefaultDbId => _dbs.Count > 0 ? _dbs[0].DbId : 0;

    // Описатели смонтированных БД для диалогов (выбор целевой БД + перенос).
    // Запертые базы (без допуска) целями не предлагаются.
    private List<DbOption> DbOptions() =>
        _dbs.Where(d => !d.Locked)
            .Select(d => new DbOption(
            d.DbId,
            string.IsNullOrWhiteSpace(d.Name) ? "База данных" : d.Name,
            d.Repo)).ToList();

    // Выделение: подсветка + цель удаления. Обычный клик — одна запись; Shift/Ctrl/Cmd-клик
    // — точечный toggle (группы и коллекции вместе) для пакетного удаления; Ctrl+Shift-клик —
    // все видимые строки той же базы от якоря до кликнутой (как в задачах и таблице).
    private readonly HashSet<SidebarNode> _selectedNodes = [];
    // Якорь диапазона — последний узел, выделенный кликом (обычным или добавлением).
    private SidebarNode? _rangeAnchor;
    // Открытая в основном окне коллекция — для подсветки и восстановления после Refresh.
    private EntityRef? _open;
    private EntityRef? _expandAfterRead;
    // Был ли последний клик мышью внутри сайдбара. Delete удаляет выделение сайдбара
    // только в этом случае — иначе пользователь работает в таблице/поле справа, и
    // клавиша не должна трогать выделение (в т.ч. пассивно подсвеченную коллекцию).
    private bool _lastPressInSidebar;

    public SidebarTree()
    {
        InitializeComponent();
        RowsHost.ItemsSource = _rows;

        CreateBtn.Click            += (_, _) => _ = CreateItem("collection", DefaultDbId, parentId: null);
        ExpandBtn.IsCheckedChanged += (_, _) => ToggleExpandAll(ExpandBtn.IsChecked == true);
        SortBtn.Click              += (_, _) => CycleSort();
        ToggleAllBtn.Click         += (_, _) => ToggleAllChecked();
        ImportExportBtn.Click      += (_, _) => _ = OpenImportExport();
    }

    // Календарь: одна БД, без корневых узлов (вид как прежде). DbId не важен — узлы
    // получают DbId = 0, RepoFor(0) указывает на единственный репозиторий.
    public void Initialize(ConstructorRepository repository, SidebarMode mode)
    {
        _dbs.Clear();
        _dbs.Add(new MountedDb(0, "", repository));
        _showRoots = false;
        _mode = mode;
        ToggleAllBtn.IsVisible = ChecksMode;
        RestoreChecks();
        Refresh();
    }

    // Конструктор: несколько БД из рабочего пространства, каждая — корневой узел.
    // База без допуска (Permissions.AccessGranted=false) отображается замком без содержимого.
    // pending — еще не смонтированные БД фоновой очереди: узлы-заглушки со статусом.
    public void InitializeWorkspace(IReadOnlyList<DatabaseManager> databases, SidebarMode mode,
                                    IReadOnlyList<PendingDb>? pending = null, bool mountsOnly = false)
    {
        var keepChecks = mountsOnly && _showRoots && mode == _mode;
        var previous = _dbs.ToDictionary(d => d.DbId);
        _dbs.Clear();
        foreach (var d in databases)
        {
            var locked = !d.Permissions.AccessGranted;
            _dbs.Add(mode == _mode && previous.TryGetValue(d.DbId, out var existing)
                     && existing.Repo == d.Constructor && existing.Name == d.Name && existing.Locked == locked
                ? existing : new MountedDb(d.DbId, d.Name, d.Constructor, locked, d.Provider == "postgres"));
        }
        _pending.Clear();
        if (pending is not null) _pending.AddRange(pending);
        _showRoots = true;
        _mode = mode;
        ToggleAllBtn.IsVisible = ChecksMode;
        if (!keepChecks) RestoreChecks();
        if (mountsOnly && OnlyInSection == _renderedOnlyInSection)
            RenderTree(read: true, reuse: true);
        else Refresh();
    }

    // Живое обновление статуса заглушки (каждые полсекунды во время миграции): меняем только
    // текст строки, без перестройки дерева — иначе сайдбар мигал бы и терял раскрытие/выделение.
    public void UpdatePendingStatus(int dbId, string status, bool failed)
    {
        var p = _pending.FirstOrDefault(p => p.DbId == dbId);
        if (p is null) return;
        p.Status = status;
        p.Failed = failed;

        foreach (var row in _rows)
            if (row.Node.IsPending && row.Node.DbId == dbId)
                row.SetStatus(status, failed);
    }

    /// <summary>Момент последней перестройки дерева (<see cref="ChangeBus.Now"/>): главное окно
    /// перестраивает дерево по своим структурным коммитам, только если они новее.</summary>
    public long DataStamp { get; private set; }

    public void Refresh()
    {
        DataStamp = ChangeBus.Now();
        RenderTree(read: true);
    }

    /// <summary>Перечитать одну базу (структурная правка в ней — своя из другого раздела или чужая):
    /// остальные базы дерево строит из своих снимков, а не читает заново. Отметку
    /// <see cref="DataStamp"/> не двигает: она обещает свежесть всех баз дерева.</summary>
    public void Refresh(int dbId)
    {
        if (!_dbs.Any(d => d.DbId == dbId)) return;   // базы в дереве нет: нет допуска или не подключена
        _readOnly = dbId;
        try { RenderTree(read: true); }
        finally { _readOnly = null; }
    }

    // Пока идет Refresh(dbId) — какую базу читать; null — все.
    private int? _readOnly;

    private bool ReadsDb(MountedDb db) => _readOnly is not { } only || db.DbId == only;

    private void RenderTree(bool read, bool reuse = false)
    {
        _renderedLook = AppTheme.Stamp;   // дерево отрисовано с текущим размером
        _renderedOnlyInSection = OnlyInSection;

        var expandedIds = GetExpandedGroupIds();
        CaptureDbRootStates();

        _roots = BuildTree(read, reuse);
        RestoreExpanded(_roots, expandedIds);
        if (_expandAfterRead is { } pending)
        {
            if (FindNode(_roots, "group", pending.DbId, pending.Id) is { } group)
            {
                ExpandAncestors(_roots, group);
                group.IsExpanded = true;
                _expandAfterRead = null;
            }
            else if (!_dbs.Any(d => d.DbId == pending.DbId && d.Reading)) _expandAfterRead = null;
        }

        // Мультивыделение не переживает перестройку дерева; восстанавливаем только
        // подсветку открытой коллекции по (DbId, Id) (режим конструктора — в календаре и
        // задачах открытой коллекции нет, там все решают галочки).
        _selectedNodes.Clear();
        if (_mode is SidebarMode.Constructor && _open is { } open)
        {
            var node = FindNode(_roots, "collection", open.DbId, open.Id);
            if (node is not null) { _selectedNodes.Add(node); ExpandAncestors(_roots, node); }
            else if (!_dbs.Any(d => d.DbId == open.DbId && d.Reading)) _open = null;
        }

        RebuildRows();
        UpdateToggleAllIcon();
    }

    // Запоминаем, какие корни-БД свернуты, чтобы состояние пережило перестройку дерева.
    // Заглушки очереди не считаются: они всегда «свернуты», но после монтирования база
    // должна открыться раскрытой.
    private void CaptureDbRootStates()
    {
        foreach (var n in _roots.Where(n => n.IsDatabase && !n.IsPending))
        {
            if (n.IsExpanded) _collapsedDbRoots.Remove(n.DbId);
            else              _collapsedDbRoots.Add(n.DbId);
        }
    }

    // Активные коллекции по каждой смонтированной БД (для фильтра событий в календаре).
    // Только показанные в дереве: спрятанная настройкой коллекция в раздел и так ничего не дает,
    // а без нее цель по умолчанию и подсказка «отметьте коллекции» совпадают с тем, что видно.
    public Dictionary<int, HashSet<int>> GetActiveIds()
    {
        var result = new Dictionary<int, HashSet<int>>();
        foreach (var db in _dbs)
        {
            // Запертая база событий не дает (календарь получает только допущенные, но страхуемся).
            if (db.Locked) { result[db.DbId] = []; continue; }
            var ids = ShownCollections(db)
                .Select(c => c.Id!.Value)
                .Where(id => !_uncheckedIds.Contains((db.DbId, id)))
                .ToHashSet();
            result[db.DbId] = ids;
        }
        return result;
    }

    // Коллекции базы, показанные в дереве (из снимка, без базы). При выключенной настройке
    // раздела — все.
    private IEnumerable<DbCollection> ShownCollections(MountedDb db) =>
        db.Collections.Where(c => c.Id.HasValue && Shows(db, c));

    private bool Shows(MountedDb db, DbCollection c) =>
        c.Id is int id && (_mode == SidebarMode.Constructor || db.Repo.CanView(id)) &&
        (db.InSection is null || db.InSection.Contains(id) || _menuPinned is { } p && p == (db.DbId, id));

    public void SelectCollection(int dbId, int collectionId)
    {
        if (_mode != SidebarMode.Constructor) return;
        var target = FindNode(_roots, "collection", dbId, collectionId);
        if (target is null)
        {
            // Вновь созданная коллекция появится при получении снимка.
            if (_dbs.Any(d => d.DbId == dbId && d.Reading)) _open = new EntityRef(dbId, collectionId);
            return;
        }
        ExpandAncestors(_roots, target);
        _selectedNodes.Clear();
        _selectedNodes.Add(target);
        _open = new EntityRef(dbId, collectionId);
        RebuildRows();
    }

    // ── Найденное поиском по данным ──────────────────────────────────────────────

    /// <summary>
    /// Показать группу или коллекцию, найденную поиском по данным: раскрыть ее родителей (у
    /// группы — и ее саму), выделить строку, как щелчком по ней, и прокрутить к ней. Коллекцию
    /// это не открывает — открывает вызывающий, как щелчок по строке. Скрытая в разделе коллекция
    /// в дереве не показана — тогда false.
    /// </summary>
    public bool Reveal(int dbId, string nodeType, int id)
    {
        var target = FindNode(_roots, nodeType, dbId, id);
        if (target is null) return false;
        ExpandAncestors(_roots, target);
        if (target.IsGroup) target.IsExpanded = true;
        _selectedNodes.Clear();
        _selectedNodes.Add(target);
        RebuildRows();
        var index = -1;
        for (var i = 0; i < _rows.Count; i++)
            if (ReferenceEquals(_rows[i].Node, target)) { index = i; break; }
        if (index >= 0) Dispatcher.UIThread.Post(() => RowsHost.ScrollIntoView(index), DispatcherPriority.Background);
        return true;
    }

    // ── Плоский список видимых строк ─────────────────────────────────────────────

    private void RebuildRows()
    {
        var fresh = new List<SidebarRow>();
        Flatten(_roots, 0, fresh);
        // Строки переносятся на новые узлы на месте (Rebind), а не заменяются: новая строка в
        // контейнере списка заново строит шаблон и входит в дерево со стилями — 4–5 мс на строку,
        // и перестройка дерева при каждом переходе в раздел стоила 55–100 мс UI-потока, хотя
        // строки почти всегда те же. Добавляется и убирается только хвост.
        // Первая строка стоит на месте шапки колонок таблицы (высота ячейки), остальные — на месте
        // строк данных (высота ячейки + линия сетки). См. SidebarRow.RowHeight.
        var i = 0;
        HashSet<SidebarRow>? relayout = null;
        for (; i < fresh.Count && i < _rows.Count; i++)
            if (_rows[i].Rebind(fresh[i], isFirstRow: i == 0)) (relayout ??= []).Add(_rows[i]);
        while (_rows.Count > fresh.Count) _rows.RemoveAt(_rows.Count - 1);
        for (; i < fresh.Count; i++)
        {
            fresh[i].IsFirstRow = i == 0;
            _rows.Add(fresh[i]);
        }
        if (relayout is not null) RelayoutRows(relayout);
        MeasureRowWidth();
    }

    // Строки, у которых при переносе поменялась разметка, раскладываются заново целиком. Одной
    // привязки мало: у базы, сменившей заглушку «в очереди…», меняется только ширина слота стрелки,
    // и сетка строки свою колонку не пересчитывала — стрелка и значок рисовались на месте нулевого
    // слота, съехав влево.
    private void RelayoutRows(HashSet<SidebarRow> rows)
    {
        foreach (var container in RowsHost.GetRealizedContainers())
            if (container.DataContext is SidebarRow row && rows.Contains(row))
                InvalidateMeasureDeep(container);

        static void InvalidateMeasureDeep(Visual v)
        {
            if (v is Avalonia.Layout.Layoutable l) l.InvalidateMeasure();
            foreach (var child in v.GetVisualChildren()) InvalidateMeasureDeep(child);
        }
    }

    // Мерить каждую строку нельзя — узлов бывают тысячи. Сначала отбираем кандидатов дешево
    // (отступ + число символов), потом честно меряем только их: шрифт пропорциональный, и
    // самое длинное имя не обязательно самое широкое.
    private const int    WidthCandidates = 16;
    private const double WidthSlack      = 4;    // промах даже на пиксель вернул бы дрожание экстента

    /// <summary>
    /// Общая ширина строк — по самой широкой из них. Ставится КАЖДОЙ строке, поэтому экстент
    /// горизонтальной прокрутки не зависит от того, какие строки сейчас реализованы
    /// (виртуализация), и полоса внизу не дергается при вертикальной прокрутке.
    /// </summary>
    private void MeasureRowWidth()
    {
        if (_rows.Count == 0) return;

        var fontSize  = Metric("FontSizeBase",   14);
        var smallSize = Metric("FontSizeSmall",  12);
        var iconSize  = Metric("IconSizeMedium", 20);
        var family    = this.TryFindResource("FontFamilyBase", out var f) ? f as FontFamily : null;

        // Все, что стоит СЛЕВА от текста, по шаблону строки: Padding строки (10), отступ
        // вложенности, слоты стрелки и чекбокса, иконка с ее отступом (2) и поля текста (6 и 8).
        double Lead(SidebarRow r) =>
            10 + r.IndentMargin.Left + r.ChevronSlot + r.CheckboxSlot + 2 + iconSize + 6 + 8;

        var max = 0.0;
        foreach (var r in _rows
                     .OrderByDescending(r => Lead(r) + Math.Max(r.Name.Length, r.Status?.Length ?? 0))
                     .Take(WidthCandidates))
        {
            max = Math.Max(max, Lead(r) + Probe(r.Name, fontSize, family));
            // У заглушек очереди под именем есть статусная строка мелким шрифтом — она бывает длиннее.
            if (r.HasStatus) max = Math.Max(max, Lead(r) + Probe(r.Status!, smallSize, family));
        }

        var width = Math.Ceiling(max) + WidthSlack;
        foreach (var r in _rows) r.MinRowWidth = width;
    }

    private double Metric(string key, double fallback) =>
        this.TryFindResource(key, out var v) && v is double d ? d : fallback;

    private static double Probe(string text, double fontSize, FontFamily? family)
    {
        var probe = new TextBlock { Text = text, FontSize = fontSize };
        if (family is not null) probe.FontFamily = family;
        probe.Measure(Size.Infinity);
        return probe.DesiredSize.Width;
    }

    private void Flatten(IEnumerable<SidebarNode> nodes, int depth, List<SidebarRow> into)
    {
        foreach (var n in nodes)
        {
            var row = new SidebarRow(n, depth, _mode, IsChecked(n), _selectedNodes.Contains(n));
            if (n.IsDatabase && !n.IsPending && _dbStatus.TryGetValue(n.DbId, out var status))
                row.SetStatus(status, false);
            into.Add(row);
            if ((n.IsGroup || n.IsDatabase) && n.IsExpanded)
                Flatten(n.Children, depth + 1, into);
        }
    }

    private bool IsChecked(SidebarNode n) =>
        !n.IsGroup && !n.IsDatabase && n.Id.HasValue && !_uncheckedIds.Contains((n.DbId, n.Id.Value));

    // ── Построение дерева ──────────────────────────────────────────────────────

    private List<SidebarNode> BuildTree(bool read, bool reuse)
    {
        if (_dbs.Count == 0 && _pending.Count == 0) return [];

        // Конструктор: каждая БД — корневой узел, под ним ее дерево.
        if (_showRoots)
        {
            var roots = new List<SidebarNode>();
            foreach (var db in _dbs)
            {
                var rootNode = new SidebarNode
                {
                    NodeType   = "database",
                    DbId       = db.DbId,
                    Id         = db.DbId,
                    Name       = db.Name,
                    IsPostgres = db.IsPostgres,
                    IsLocked   = db.Locked,
                    IsExpanded = !db.Locked && !_collapsedDbRoots.Contains(db.DbId),
                };
                // Содержимое запертой базы не строится — данные недоступны до допуска.
                if (!db.Locked)
                    foreach (var child in BuildDbChildren(db, read && ReadsDb(db) && !(reuse && (db.Readable || db.Reading))))
                        rootNode.Children.Add(child);
                // При отборе коллекций раздела корень без подходящих коллекций тоже лишний.
                // Пустые группы не доказывают, что коллекции есть; ошибку чтения и отсутствие
                // допуска, напротив, нельзя принимать за пустую базу и скрывать ее статус.
                if (OnlyInSection && !db.Locked && db.Readable && !ShownCollections(db).Any()) continue;
                roots.Add(rootNode);
            }

            // Немонтированные БД — узлы-заглушки: имя приглушено, под ним статусная строка,
            // содержимого нет (модули не видят базу до готовности). Клик — подсказка о статусе.
            foreach (var p in _pending)
                roots.Add(new SidebarNode
                {
                    NodeType  = "database",
                    DbId      = p.DbId,
                    Id        = p.DbId,
                    Name      = p.Name,
                    IsPostgres = p.IsPostgres,
                    IsPending = true,
                    Status    = p.Status,
                    Failed    = p.Failed,
                });

            // Порядок реестра (дефолтная первой, дальше по Id), а не порядок завершения
            // монтирования: базы не прыгают по списку, когда очередь их догружает.
            var defaultDbId = _dbs.Count > 0 ? _dbs[0].DbId : -1;
            return roots.OrderBy(r => r.DbId == defaultDbId ? -1 : r.DbId).ToList();
        }

        // Календарь: одна БД без корня.
        return _dbs.Count > 0 ? BuildDbChildren(_dbs[0], read && ReadsDb(_dbs[0])) : [];
    }

    private static readonly TimeSpan BusyRetryDelay = TimeSpan.FromSeconds(4);

    private sealed record Structure(List<DbGroup> Groups, List<DbCollection> Collections, HashSet<int>? InSection);

    private bool _renderPending;
    private Dictionary<int, HashSet<int>>? _beforeResponses;

    private void ScheduleStructureRender()
    {
        if (_renderPending) return;
        _renderPending = true;
        _beforeResponses = ChecksMode ? GetActiveIds() : null;
        Dispatcher.UIThread.Post(() =>
        {
            _renderPending = false;
            var before = _beforeResponses;
            _beforeResponses = null;
            RenderTree(read: false);
            if (ChecksMode && before is not null && GetActiveIds() is var after && !SameActiveIds(before, after))
                ActiveIdsChanged?.Invoke(this, after);
        }, DispatcherPriority.Background);
    }

    // Следующий Refresh во время чтения означает один дополнительный проход.
    // Ответ отключенной базы и снимок с уже измененными настройками не показываем.
    private static readonly SemaphoreSlim LocalTreeReads = new(3, 3);

    /// <summary>Начало последнего чтения структуры базы (0 — не читалась или ее нет в дереве).</summary>
    internal long ReadStampOf(int dbId) => _dbs.FirstOrDefault(d => d.DbId == dbId)?.ReadStamp ?? 0;

    private async Task ReadStructureAsync(MountedDb db)
    {
        db.ReadStamp = ChangeBus.Now();
        db.Reading = true;
        db.ReadAgain = false;
        var mode = _mode;
        var filter = OnlyInSection;
        var local = !db.IsPostgres && !db.Repo.UsesSharedCellQueue;
        var result = await Views.SectionRead.RunAsync(db.Repo, db.Name, async () =>
        {
            if (local) await LocalTreeReads.WaitAsync().ConfigureAwait(false);
            try
            {
                return await Views.SectionRead.Isolated(db.Repo, reader => new Structure(reader.GetAllGroups(),
                    reader.GetAllCollections(), !filter ? null : mode == SidebarMode.Calendar
                        ? reader.GetCalendarCollectionIds() : reader.GetTaskCollectionIds())).ConfigureAwait(false);
            }
            finally { if (local) LocalTreeReads.Release(); }
        }, TimeSpan.FromSeconds(8)).ConfigureAwait(false);

        Dispatcher.UIThread.Post(() =>
        {
            db.Reading = false;
            if (!_dbs.Contains(db) || db.Locked) return;
            // Один проход раскладки и одно уведомление раздела на пачку ответов.
            ScheduleStructureRender();
            if (result is not null && mode == _mode && filter == OnlyInSection)
            {
                db.Groups = result.Groups;
                db.Collections = result.Collections;
                db.InSection = result.InSection;
                db.Readable = true;
                db.BusyRetried = false;
            }
            else if (result is null)
            {
                db.Readable = false;
                if (!db.BusyRetried)
                {
                    db.BusyRetried = true;
                    DispatcherTimer.RunOnce(() =>
                    {
                        if (_dbs.Contains(db) && !db.Readable && !db.Reading) _ = ReadStructureAsync(db);
                    }, BusyRetryDelay);
                }
            }
            if (db.ReadAgain && _dbs.Contains(db) && !db.Reading) _ = ReadStructureAsync(db);
        });
    }

    private List<SidebarNode> BuildDbChildren(MountedDb db, bool read)
    {
        // Локальный файл тоже может быть занят другим процессом. До ответа оставляем
        // прошлый снимок, в том числе при обновлении соседней базы.
        if (read)
        {
            if (db.Reading) db.ReadAgain = true;
            else _ = ReadStructureAsync(db);
        }
        return ChildrenFromSnapshot(db);
    }

    private List<SidebarNode> ChildrenFromSnapshot(MountedDb db)
    {
        // Репозиторий уже упорядочил оба списка по Position. Индексируем их один
        // раз, чтобы вложенная группа не просматривала все коллекции заново.
        var groups = db.Groups.ToLookup(g => g.ParentId);
        var collections = db.Collections.ToLookup(c => c.GroupId);
        var root = new List<SidebarNode>();

        foreach (var g in groups[null])
            if (BuildGroupNode(db, g, groups, collections) is { } node) root.Add(node);
        foreach (var c in collections[null].Where(c => Shows(db, c)))
            root.Add(MakeCollectionNode(db, c));

        return SortNodes(root);
    }

    // null — группу прячет настройка «только подключенные коллекции»: все коллекции в ней (в том
    // числе во вложенных группах) спрятаны, и раскрывать в ней нечего. Пустая группа остается:
    // ее только что создали или держат под будущие коллекции, и спрятать ее значило бы
    // потерять из виду.
    private SidebarNode? BuildGroupNode(MountedDb db, DbGroup group, ILookup<int?, DbGroup> allGroups, ILookup<int?, DbCollection> allCollections)
    {
        var node = new SidebarNode { NodeType = "group", DbId = db.DbId, Id = group.Id, Name = group.Name };

        var children = new List<SidebarNode>();
        var hidden   = false;   // в поддереве есть коллекции, спрятанные настройкой
        foreach (var child in allGroups[group.Id])
        {
            if (BuildGroupNode(db, child, allGroups, allCollections) is { } sub) children.Add(sub);
            else hidden = true;
        }
        foreach (var col in allCollections[group.Id])
        {
            if (Shows(db, col)) children.Add(MakeCollectionNode(db, col));
            else hidden = true;
        }
        if (hidden && children.Count == 0) return null;

        foreach (var c in SortNodes(children))
            node.Children.Add(c);

        return node;
    }

    // Коллекция без права просмотра выглядит как база без допуска: замок вместо иконки,
    // содержимое не открывается, контекстного меню нет (Locked гасит его на общих
    // основаниях). Замок ставим только в конструкторе: там клик по строке ОТКРЫВАЕТ
    // коллекцию, а в календаре и задачах строка — это переключатель набора.
    private SidebarNode MakeCollectionNode(MountedDb db, DbCollection c) =>
        new()
        {
            NodeType = "collection",
            DbId     = db.DbId,
            Id       = c.Id,
            Name     = c.Name,
            Color    = c.Color,
            IsLocked = _mode == SidebarMode.Constructor && c.Id is int cid &&
                       !(db.Repo.Permissions?.Can(PermAction.ViewCollection, cid) ?? true),
        };

    private List<SidebarNode> SortNodes(List<SidebarNode> nodes)
    {
        var groups = nodes.Where(n => n.IsGroup).ToList();
        var colls  = nodes.Where(n => !n.IsGroup).ToList();

        if (_sortState != SortState.None)
        {
            var desc = _sortState == SortState.Desc;
            groups = ApplyOrder(groups, desc);
            colls  = ApplyOrder(colls, desc);
        }
        return [.. groups, .. colls];
    }

    private static List<SidebarNode> ApplyOrder(List<SidebarNode> nodes, bool desc) =>
        desc ? nodes.OrderByDescending(n => NameKey(n.Name)).ToList()
             : nodes.OrderBy(n => NameKey(n.Name)).ToList();

    private static (int, string) NameKey(string name)
    {
        var s = name.TrimStart();
        return s.Length > 0 && char.IsDigit(s[0]) ? (0, s.ToLowerInvariant()) : (1, s.ToLowerInvariant());
    }

    // ── Раскрытие/сворачивание ──────────────────────────────────────────────────

    private void ToggleExpandAll(bool expand)
    {
        _expandedAll = expand;
        ToolTip.SetTip(ExpandBtn, expand ? "Свернуть все" : "Развернуть все");
        ExpandIcon.IsVisible   = !expand;
        CollapseIcon.IsVisible = expand;

        SetExpandedRecursive(_roots, expand);
        RebuildRows();
    }

    private static void SetExpandedRecursive(IEnumerable<SidebarNode> nodes, bool expand)
    {
        foreach (var n in nodes)
        {
            if (n.IsGroup || n.IsDatabase) n.IsExpanded = expand;
            SetExpandedRecursive(n.Children, expand);
        }
    }

    // Ключ раскрытия — (DbId, GroupId): id групп не уникальны между БД.
    private HashSet<(int Db, int Id)> GetExpandedGroupIds()
    {
        var ids = new HashSet<(int, int)>();
        Collect(_roots);
        return ids;

        void Collect(IEnumerable<SidebarNode> ns)
        {
            foreach (var n in ns)
            {
                if (n.IsGroup && n.IsExpanded && n.Id.HasValue) ids.Add((n.DbId, n.Id.Value));
                Collect(n.Children);
            }
        }
    }

    private void RestoreExpanded(IEnumerable<SidebarNode> nodes, HashSet<(int Db, int Id)> ids)
    {
        foreach (var n in nodes)
        {
            if (n.IsGroup && n.Id.HasValue)
                n.IsExpanded = _expandedAll || ids.Contains((n.DbId, n.Id.Value));
            RestoreExpanded(n.Children, ids);
        }
    }

    private static bool ExpandAncestors(IEnumerable<SidebarNode> nodes, SidebarNode target)
    {
        foreach (var n in nodes)
        {
            if (n == target) return true;
            if (ExpandAncestors(n.Children, target))
            {
                n.IsExpanded = true;
                return true;
            }
        }
        return false;
    }

    /// <summary>Название коллекции из уже построенного дерева, без чтения базы: раздел ставит его в
    /// заголовок сразу при выборе, пока коллекция читается в фоне.</summary>
    public string? CollectionName(EntityRef collection) =>
        FindNode(_roots, "collection", collection.DbId, collection.Id)?.Name;

    private static SidebarNode? FindNode(IEnumerable<SidebarNode> nodes, string type, int dbId, int id)
    {
        foreach (var node in nodes)
        {
            if (node.NodeType == type && node.DbId == dbId && node.Id == id) return node;
            var found = FindNode(node.Children, type, dbId, id);
            if (found is not null) return found;
        }
        return null;
    }

    // ── Сортировка ───────────────────────────────────────────────────────────────

    private void CycleSort()
    {
        _sortState = _sortState switch
        {
            SortState.None => SortState.Asc,
            SortState.Asc  => SortState.Desc,
            _              => SortState.None,
        };
        ToolTip.SetTip(SortBtn, _sortState switch
        {
            SortState.Asc  => "А → Я",
            SortState.Desc => "Я → А",
            _              => "Сортировка по имени",
        });
        Refresh();
    }

    // ── Чекбоксы видимости (только календарь) ────────────────────────────────────

    private void ToggleCollection(SidebarNode node)
    {
        if (!node.Id.HasValue) return;
        var key = (node.DbId, node.Id.Value);

        if (!_uncheckedIds.Remove(key)) _uncheckedIds.Add(key);

        RebuildRows();
        UpdateToggleAllIcon();
        PersistChecks();
        ActiveIdsChanged?.Invoke(this, GetActiveIds());
    }

    // ── Галочки между запусками (app.db) ─────────────────────────────────────
    //
    // У каждого раздела набор СВОЙ: в задачах человек держит отмеченными одни коллекции, в
    // календаре и библиотеке — другие, и общий набор превратил бы каждое переключение раздела
    // в переделку галочек.
    private string ChecksScope => _mode switch
    {
        SidebarMode.Tasks   => "tasks",
        _                   => "calendar",
    };

    /// <summary>
    /// Поднять снятые галочки из настроек. Один раз за жизнь панели: сайдбар
    /// переинициализируется на каждое монтирование базы, и повторное чтение затирало бы
    /// то, что человек нащелкал в этой сессии.
    /// </summary>
    private void RestoreChecks()
    {
        if (!ChecksMode || _checksRestored) return;
        _checksRestored = true;
        foreach (var key in AppSettings.LoadHiddenCollections(ChecksScope)) _uncheckedIds.Add(key);
    }

    private void PersistChecks()
    {
        if (!ChecksMode) return;

        // Ключи удаленных коллекций иначе копились бы все время жизни установки. Чистим
        // только по базам, которые сейчас смонтированы и прочитаны: у запертой (нет допуска)
        // список коллекций пуст, и ее галочки стерлись бы за компанию; у непрочитанной
        // (занята/пропала) — тоже. Ключи баз, которых сейчас нет вовсе (отключена,
        // недоступна), не трогаем — база вернется с ними.
        var readable = _dbs.Where(d => !d.Locked && d.Readable).ToList();
        var known    = readable.Select(d => d.DbId).ToHashSet();
        var alive    = readable
            .SelectMany(db => db.Collections
                                .Where(c => c.Id.HasValue)
                                .Select(c => (Db: db.DbId, Id: c.Id!.Value)))
            .ToHashSet();
        _uncheckedIds.RemoveWhere(k => known.Contains(k.Db) && !alive.Contains(k));

        AppSettings.SaveHiddenCollections(ChecksScope, _uncheckedIds);
    }

    // Ключи (DbId, CollectionId) показанных коллекций всех смонтированных БД — из снимка, без базы.
    // Кнопка «Включить/Выключить все» действует на то, что видно: коллекции, спрятанные
    // настройкой раздела, сохраняют свои галочки до ее выключения.
    private IEnumerable<(int Db, int Id)> ShownCollectionKeys() =>
        _dbs.SelectMany(db => ShownCollections(db).Select(c => (db.DbId, c.Id!.Value)));

    private bool AllChecked()
    {
        if (_dbs.Count == 0) return false;
        return ShownCollectionKeys().All(k => !_uncheckedIds.Contains(k));
    }

    private void ToggleAllChecked()
    {
        if (_dbs.Count == 0) return;

        if (AllChecked())
            foreach (var k in ShownCollectionKeys()) _uncheckedIds.Add(k);
        else if (OnlyInSection)
            foreach (var k in ShownCollectionKeys()) _uncheckedIds.Remove(k);
        else
            _uncheckedIds.Clear();

        RebuildRows();
        UpdateToggleAllIcon();
        PersistChecks();
        ActiveIdsChanged?.Invoke(this, GetActiveIds());
    }

    private void UpdateToggleAllIcon()
    {
        if (!ChecksMode) return;
        var on = AllChecked();
        ToolTip.SetTip(ToggleAllBtn, on ? "Выключить все" : "Включить все");
    }

    // ── Взаимодействие со строками ───────────────────────────────────────────────

    /// <summary>Ctrl+Shift+клик: добавить к выделению видимые строки от якоря до <paramref name="node"/>
    /// — группы и коллекции, только той же базы: пакетные действия работают в одной базе, а корни
    /// баз в выделение не входят. false — якоря нет, он из другой базы или его строка свернута:
    /// клик работает как Ctrl+клик.</summary>
    private bool SelectRange(SidebarNode node)
    {
        if (_rangeAnchor is not { } anchor || anchor.DbId != node.DbId) return false;
        var from = -1;
        var to   = -1;
        for (var i = 0; i < _rows.Count; i++)
        {
            if (ReferenceEquals(_rows[i].Node, anchor)) from = i;
            if (ReferenceEquals(_rows[i].Node, node))   to   = i;
        }
        if (from < 0 || to < 0) return false;

        for (var i = Math.Min(from, to); i <= Math.Max(from, to); i++)
            if (_rows[i].Node is { Id: not null, IsDatabase: false } n && n.DbId == node.DbId)
                _selectedNodes.Add(n);
        return true;
    }

    private void OnRowTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control { DataContext: SidebarRow row }) return;
        var node = row.Node;

        // Shift/Ctrl/Cmd + клик — точечный toggle узла в мультивыделение (группы и
        // коллекции вместе), без раскрытия/открытия. Так набираются элементы для
        // пакетного удаления через контекстное меню.
        var shift    = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var ctrl     = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        var additive = shift || ctrl;
        // Корень-БД в мультивыделение не добавляем (БД удаляются только из настроек).
        if (additive && node.Id.HasValue && !node.IsDatabase)
        {
            if (shift && ctrl && SelectRange(node)) { RebuildRows(); return; }
            if (!_selectedNodes.Remove(node)) { _selectedNodes.Add(node); _rangeAnchor = node; }
            RebuildRows();
            return;
        }
        _rangeAnchor = node.Id.HasValue && !node.IsDatabase ? node : null;

        // Немонтированная база (очередь/обновление/недоступна): вместо раскрытия —
        // подсказка с текущим статусом (раскрывать нечего, содержимое еще не готово).
        if (node.IsPending)
        {
            PendingDatabaseTapped?.Invoke(this, node.DbId);
            return;
        }

        // Запертая база: вместо раскрытия — запрос доступа (пароль/ожидание допуска).
        if (node.IsDatabase && node.IsLocked)
        {
            DatabaseUnlockRequested?.Invoke(this, node.DbId);
            return;
        }

        // Коллекция без права просмотра: не открываем — поясняем, что доступ закрыт
        // администратором (иначе замок молчит и выглядит поломкой).
        if (node.IsLocked && !node.IsDatabase)
        {
            CollectionAccessDenied?.Invoke(this, node.Name);
            return;
        }

        // Обычный клик по раскрываемому узлу (группа или корень-БД) — раскрыть/свернуть.
        if (node.IsGroup || node.IsDatabase)
        {
            node.IsExpanded = !node.IsExpanded;
            if (node.IsDatabase)
            {
                if (node.IsExpanded) _collapsedDbRoots.Remove(node.DbId);
                else                 _collapsedDbRoots.Add(node.DbId);
            }
            ResetSelectionToOpen();   // открытая коллекция остается подсвеченной
            RebuildRows();
            return;
        }

        // Календарь, задачи и библиотека — списки-агрегаты по ОТМЕЧЕННЫМ коллекциям: клик по
        // строке переключает ее галочку. Раньше задачи вместо этого «открывали» коллекцию —
        // список сужался до одной, и галочки остальных ни на что не влияли.
        if (ChecksMode)
        {
            // Галочка решает, что показывать, а подсветка — с чем работают клавиши: в
            // конструкторе цель действий задает открытая коллекция, а здесь открытой нет, и без
            // выделения «Переименовать», «Расположение», «Дублировать» и «Удалить» с клавиатуры
            // не знали бы, к какому узлу относятся.
            _selectedNodes.Clear();
            _selectedNodes.Add(node);
            ToggleCollection(node);   // RebuildRows внутри
        }
        else
        {
            _selectedNodes.Clear();
            _selectedNodes.Add(node);
            if (node.Id.HasValue)
            {
                _open = new EntityRef(node.DbId, node.Id.Value);
                RebuildRows();
                CollectionSelected?.Invoke(this, _open.Value);
            }
            else RebuildRows();
        }
    }

    // Сброс выделения к одной открытой коллекции (она остается подсвеченной при
    // обычном клике по группе), как было до мультивыделения.
    private void ResetSelectionToOpen()
    {
        _selectedNodes.Clear();
        if (_mode is SidebarMode.Constructor && _open is { } open)
        {
            var node = FindNode(_roots, "collection", open.DbId, open.Id);
            if (node is not null) _selectedNodes.Add(node);
        }
    }

    // Окно, на котором висит обработчик Delete (см. OnTopLevelKeyDown). Как в таблице:
    // ловим клавишу на уровне окна — фокус UserControl ненадежен, и собственный OnKeyDown
    // часто не получает клавишу.
    private TopLevel? _keyHookTopLevel;

    // Дельта последнего рендера дерева — чтобы перерисовать при возврате, если размер
    // меняли, пока сайдбар был не виден.
    private (int, bool) _renderedLook = AppTheme.Stamp;
    private void OnFontScaleChanged() => Refresh();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _keyHookTopLevel = TopLevel.GetTopLevel(this);
        // Клавиши и клики ловим на уровне окна (туннель): фокус UserControl ненадежен.
        _keyHookTopLevel?.AddHandler(KeyDownEvent,        OnTopLevelKeyDown,        RoutingStrategies.Tunnel);
        _keyHookTopLevel?.AddHandler(PointerPressedEvent, OnTopLevelPointerPressed, RoutingStrategies.Tunnel);

        FontScale.Changed += OnFontScaleChanged;

        AppTheme.Changed  += OnFontScaleChanged;
        if (_dbs.Count > 0 && _renderedLook != AppTheme.Stamp) Refresh();

        // Плотность строк таблицы двигает и строки дерева (они выровнены построчно):
        // высота сидит в уже построенных строках, поэтому дерево пересобираем.
        Utils.ConstructorSettings.Changed += OnConstructorSettingsChanged;
        if (_dbs.Count > 0 && _renderedRowHeight != Utils.ConstructorSettings.RowHeight)
            OnConstructorSettingsChanged();

        CalendarSettings.Changed += OnSectionSettingsChanged;
        TaskSettings.Changed     += OnSectionSettingsChanged;
        OnSectionSettingsChanged();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _keyHookTopLevel?.RemoveHandler(KeyDownEvent,        OnTopLevelKeyDown);
        _keyHookTopLevel?.RemoveHandler(PointerPressedEvent, OnTopLevelPointerPressed);
        _keyHookTopLevel = null;
        FontScale.Changed -= OnFontScaleChanged;
        AppTheme.Changed  -= OnFontScaleChanged;
        Utils.ConstructorSettings.Changed -= OnConstructorSettingsChanged;
        CalendarSettings.Changed -= OnSectionSettingsChanged;
        TaskSettings.Changed     -= OnSectionSettingsChanged;
        base.OnDetachedFromVisualTree(e);
    }

    // Настройку «только подключенные коллекции» поменяли — дерево строится заново, и раздел
    // получает новый набор отмеченных (спрятанные в него не входят). Остальные настройки
    // календаря и задач дерева не касаются.
    private void OnSectionSettingsChanged()
    {
        if (_dbs.Count == 0 || _renderedOnlyInSection == OnlyInSection) return;
        // ScheduleStructureRender сообщит фактическое изменение набора после ответа базы.
        Refresh();
    }

    // Высота строки последнего рендера — чтобы догнать смену плотности, случившуюся, пока
    // сайдбар был не виден (как _renderedLook у размера шрифта).
    private int _renderedRowHeight = Utils.ConstructorSettings.RowHeight;

    private void OnConstructorSettingsChanged()
    {
        if (_renderedRowHeight == Utils.ConstructorSettings.RowHeight) return;
        _renderedRowHeight = Utils.ConstructorSettings.RowHeight;
        Refresh();
    }

    // Запоминаем, был ли клик внутри сайдбара — это и есть «пользователь работает здесь».
    private void OnTopLevelPointerPressed(object? sender, PointerPressedEventArgs e) =>
        _lastPressInSidebar = e.Source is Visual v && (ReferenceEquals(v, this) || this.IsVisualAncestorOf(v));

    // Клавиша удаления сносит выделенные узлы (как пункт «Удалить» в меню), с тем же диалогом и
    // подсчетом. Срабатывает, только если последний клик был в сайдбаре (иначе клавиша
    // принадлежит таблице/полю справа).
    private void OnTopLevelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        if (_selectedNodes.Count == 0) return;
        if (IsTextInputFocused(e)) return;       // печатают в поле — клавиша правит текст
        if (!_lastPressInSidebar) return;        // пользователь работает не в сайдбаре

        if (ShortcutSettings.Matches("sidebar.delete", e))
        {
            _ = DeleteNodes(_selectedNodes.ToList());
            // Забираем клавишу себе: календарь и задачи слушают окно с handledEventsToo и без
            // пометки удалили бы заодно выделенные события или задачи.
            KeyClaim.Claim(e);
            return;
        }

        // Пункты меню узла с клавиатуры — по выделению, тем же путем и с теми же правами.
        var node = _selectedNodes.First();
        if (node.Id is not { } id) return;

        if (ShortcutSettings.Matches("sidebar.rename", e) && _selectedNodes.Count == 1)
        {
            if (node.IsDatabase) return;         // имя базы меняют в настройках
            var can = RepoOf(node)?.Permissions?.Can(PermAction.EditCollection, node.IsGroup ? null : id) ?? true;
            PermissionNotice.Run(this, can, PermAction.EditCollection,
                () => _ = node.IsGroup ? EditGroup(node.DbId, id) : EditCollection(node.DbId, id));
            KeyClaim.Claim(e);
            return;
        }

        if (ShortcutSettings.Matches("sidebar.relocate", e))
        {
            if (node.IsDatabase) return;
            // Перенос = изъятие из текущего места: право как у удаления (так же в меню).
            var can = RepoOf(node)?.Permissions?.Can(PermAction.DeleteCollection, node.IsGroup ? null : id) ?? true;
            PermissionNotice.Run(this, can, PermAction.DeleteCollection,
                () => RelocateSelectionOrNode(node));
            KeyClaim.Claim(e);
        }
    }

    private static bool IsTextInputFocused(KeyEventArgs e) =>
        e.Source is TextBox || (e.Source is Visual v && v.FindAncestorOfType<TextBox>() is not null);

    // ── Действия по сочетаниям клавиш ─────────────────────────────────────────
    //
    // Входы для глобальных сочетаний («Настройки → Сочетания клавиш»): тот же путь и та же
    // проверка прав, что у пунктов контекстного меню, — клавиша не должна обходить запрет
    // администратора. Целевая БД — та же, что у кнопки «+»: первая доступная (DefaultDbId).

    /// <summary>Создать коллекцию в первой доступной базе — как кнопка «+» тулбара.</summary>
    public void CreateCollectionShortcut() => CreateFromShortcut("collection");

    /// <summary>Создать группу в первой доступной базе.</summary>
    public void CreateGroupShortcut() => CreateFromShortcut("group");

    private void CreateFromShortcut(string presetType)
    {
        var can = RepoFor(DefaultDbId)?.Permissions?.Can(PermAction.CreateCollection) ?? true;
        PermissionNotice.Run(this, can, PermAction.CreateCollection,
            () => _ = CreateItem(presetType, DefaultDbId, parentId: null));
    }

    /// <summary>Дублировать выделенные коллекции и группы. false — выделять нечего
    /// (сочетание тогда достается другому владельцу клавиши).</summary>
    public bool DuplicateSelectionShortcut()
    {
        var node = _selectedNodes.FirstOrDefault(n => n.Id.HasValue && !n.IsDatabase);
        if (node is null) return false;

        var can = RepoOf(node)?.Permissions?.Can(PermAction.DuplicateCollection, node.IsGroup ? null : node.Id) ?? true;
        PermissionNotice.Run(this, can, PermAction.DuplicateCollection,
            () => DuplicateSelectionOrNode(node));
        return true;
    }

    private void OnChevronTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control { DataContext: SidebarRow row }) return;
        var node = row.Node;
        if (!node.IsGroup && !node.IsDatabase) return;
        if (node.IsPending) return;   // у заглушки раскрывать нечего
        node.IsExpanded = !node.IsExpanded;
        if (node.IsDatabase)
        {
            if (node.IsExpanded) _collapsedDbRoots.Remove(node.DbId);
            else                 _collapsedDbRoots.Add(node.DbId);
        }
        RebuildRows();
        e.Handled = true;
    }

    private void OnCheckboxTapped(object? sender, TappedEventArgs e)
    {
        if (!ChecksMode) return;
        if (sender is not Control { DataContext: SidebarRow row } || row.Node.IsGroup) return;
        ToggleCollection(row.Node);
        e.Handled = true;
    }

    private void OnRowEnter(object? sender, PointerEventArgs e)
    {
        if (sender is Control { DataContext: SidebarRow row }) row.SetHovered(true);
    }

    private void OnRowExit(object? sender, PointerEventArgs e)
    {
        if (sender is Control { DataContext: SidebarRow row }) row.SetHovered(false);
    }

    // ── Контекстное меню ────────────────────────────────────────────────────────

    private void OnRowContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control { DataContext: SidebarRow row } anchor) return;
        if (!row.Node.Id.HasValue) return;
        // У запертой базы меню нет — содержимое недоступно до допуска. У коллекции без
        // права просмотра (тоже замок) — тем более: она закрыта целиком.
        // У немонтированной (очередь/обновление/недоступна) — тоже: база еще не готова.
        if (row.Node.IsLocked || row.Node.IsPending) { e.Handled = true; return; }

        var menu = new ContextMenu();
        var node = row.Node;
        var db   = node.DbId;
        var id   = node.Id.Value;

        if (ChecksMode && !node.IsGroup && !node.IsDatabase) PinWhileMenuOpen(menu, (db, id));

        // Мультивыделение (клик по узлу из выделенного набора > 1): «Расположение»/«Дублировать»/
        // «Удалить» применяются ко ВСЕМУ набору, а «Изменить» — лишь к одному узлу, поэтому при
        // множественном выборе его скрываем (иначе пункт некорректен — правил бы только этот узел).
        var multi = _selectedNodes.Contains(node) && _selectedNodes.Count > 1;

        // Права текущего пользователя в БД узла: запрещенные пункты видны, но недоступны
        // (пользователь понимает, что действие существует, но закрыто администратором).
        var perms = RepoOf(node)?.Permissions;
        bool Can(PermAction a, int? cid = null) => perms?.Can(a, cid) ?? true;
        // Запрещенный пункт остается кликабельным и объясняет причину окном — как замок
        // у коллекции без права просмотра. Серый пункт молчал: непонятно, кто запретил.
        Action Guard(PermAction a, int? cid, Action run) =>
            () => PermissionNotice.Run(this, Can(a, cid), a, run);

        if (node.IsDatabase)
        {
            // Корень-БД: создание группы/коллекции в этой БД. Сама БД управляется в настройках.
            menu.Items.Add(MenuItemCreateGroup(Guard(PermAction.CreateCollection, null,
                () => _ = CreateItem("group", db, parentId: null))));
            menu.Items.Add(MenuItemCreateCollection(Guard(PermAction.CreateCollection, null,
                () => _ = CreateItem("collection", db, parentId: null))));
        }
        else if (node.IsGroup)
        {
            menu.Items.Add(MenuItemCreateGroup(Guard(PermAction.CreateCollection, null,
                () => _ = CreateItem("group", db, parentId: id))));
            menu.Items.Add(MenuItemCreateCollection(Guard(PermAction.CreateCollection, null,
                () => _ = CreateItem("collection", db, parentId: id))));
            menu.Items.Add(new Separator());
            if (!multi) menu.Items.Add(MenuItemEdit(Guard(PermAction.EditCollection, null,
                () => _ = EditGroup(db, id))));
            // Перенос = изъятие из текущего места: право как у удаления.
            menu.Items.Add(MenuItemLocation(Guard(PermAction.DeleteCollection, null,
                () => RelocateSelectionOrNode(node))));
            menu.Items.Add(MenuItemDuplicate(Guard(PermAction.DuplicateCollection, null,
                () => DuplicateSelectionOrNode(node))));
            menu.Items.Add(MenuItemDelete(Guard(PermAction.DeleteCollection, null,
                () => _ = DeleteSelectionOrNode(node))));
        }
        else
        {
            if (ChecksMode)
            {
                // Подменю (цвет, поля) — по клику по пункту меню не запускается действие,
                // поэтому запрет здесь честнее показать недоступностью самого подменю.
                var color = BuildColorMenu(db, id, node.Color);
                color.IsEnabled = Can(PermAction.EditCollection, id);
                menu.Items.Add(color);
                var fields = _mode switch
                {
                    SidebarMode.Calendar => BuildDateFieldsMenu(db, id),
                    _                    => BuildUserFieldsMenu(db, id),
                };
                fields.IsEnabled = Can(PermAction.EditField, id);
                menu.Items.Add(fields);

                // Чтение документов ОДНОЙ коллекции. Кнопка в подвале раздела читает все
                // отмеченные разом, а здесь — охват поуже: работать обычно приходится с одной
                // папкой, и незачем разбирать двадцать тысяч файлов ради нее.
                menu.Items.Add(new Separator());
            }
            if (!multi) menu.Items.Add(MenuItemEdit(Guard(PermAction.EditCollection, id,
                () => _ = EditCollection(db, id))));
            menu.Items.Add(MenuItemLocation(Guard(PermAction.DeleteCollection, id,
                () => RelocateSelectionOrNode(node))));
            menu.Items.Add(MenuItemDuplicate(Guard(PermAction.DuplicateCollection, id,
                () => DuplicateSelectionOrNode(node))));

            // Действия обмена над ВСЕЙ коллекцией. Место выбрано по охвату: здесь коллекция
            // целиком (и потому тут же ручные сценарии), в меню строки таблицы — выделенные
            // записи, в шапке открытой записи — она одна. Отсюда коллекцию можно отправить, даже
            // не открывая ее.
            if (!multi) AddActionItems(menu, db, id);

            menu.Items.Add(MenuItemDelete(Guard(PermAction.DeleteCollection, id,
                () => _ = DeleteSelectionOrNode(node))));
        }

        menu.Open(anchor);
        e.Handled = true;
    }

    // Держать коллекцию в дереве, пока открыто ее меню (см. _menuPinned). После закрытия дерево
    // строится заново, и если коллекция отключилась от раздела, раздел получает новый набор.
    private void PinWhileMenuOpen(ContextMenu menu, (int Db, int Id) key)
    {
        _menuPinned = key;
        menu.Closed += (_, _) =>
        {
            // Меню другой строки уже открыто и держит свою коллекцию.
            if (_menuPinned is not { } p || p != key) return;
            if (!OnlyInSection) { _menuPinned = null; return; }

            var before = GetActiveIds();
            _menuPinned = null;
            Refresh();
            var after = GetActiveIds();
            if (!SameActiveIds(before, after)) ActiveIdsChanged?.Invoke(this, after);
        };
    }

    private static bool SameActiveIds(Dictionary<int, HashSet<int>> a, Dictionary<int, HashSet<int>> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var s) && s.SetEquals(kv.Value));

    private void OnEmptyContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control anchor) return;

        // Создание из пустой области идет в БД по умолчанию.
        var canCreate = RepoFor(DefaultDbId)?.Permissions?.Can(PermAction.CreateCollection) ?? true;
        var menu = new ContextMenu();
        menu.Items.Add(MenuItemCreateGroup(() => PermissionNotice.Run(
            this, canCreate, PermAction.CreateCollection,
            () => _ = CreateItem("group", DefaultDbId, parentId: null))));
        menu.Items.Add(MenuItemCreateCollection(() => PermissionNotice.Run(
            this, canCreate, PermAction.CreateCollection,
            () => _ = CreateItem("collection", DefaultDbId, parentId: null))));
        menu.Open(anchor);
        e.Handled = true;
    }

    // Сдвиг попапа сабменю — общий для всех подменю сайдбара (цвет, поля-даты, исполнители).
    private static void FixSubmenuGap(MenuItem item) => MenuIcons.FixSubmenuGap(item);

    /// <summary>Дополнительные действия над коллекцией. Аргументы — база и коллекция узла;
    /// без обработчика пункт меню не показывается.</summary>
    public Func<int, int, IReadOnlyList<DataAction>>? DataActions { get; set; }

    // Пункт «Действия» собирается при открытии меню и скрыт, если список пуст.
    private void AddActionItems(ContextMenu menu, int dbId, int collectionId)
    {
        var actions = DataActions?.Invoke(dbId, collectionId) ?? [];
        if (actions.Count == 0) return;

        var host = new MenuItem { Header = MenuIcons.ActionsHeader() };
        FixSubmenuGap(host);

        var items = new List<MenuItem>();

        foreach (var action in actions)
        {
            var item = new MenuItem { Header = MenuIcons.ActionHeader(action.Title) };
            var run  = action.Run;

            // Пустой список записей означает «вся коллекция»: собирает их сама отправка,
            // страницами, а не интерфейс.
            item.Click += (_, _) => _ = run([]);
            items.Add(item);
        }

        host.ItemsSource = items;
        menu.Items.Add(host);
    }

    // Палитра и разметка пунктов — общие (ColorMenu). У коллекции «без цвета» хранится
    // не как NULL, а дефолтным синим (EventColors.Default) — это ее исторический контракт.
    private MenuItem BuildColorMenu(int dbId, int collectionId, string? current) =>
        ColorMenu.Build(
            MenuIcons.ColorHeader(),
            current == EventColors.Default ? null : current,
            hex => ChangeColor(dbId, collectionId, hex ?? EventColors.Default));

    // Пункт «Создать группу» с иконкой папки с плюсом.
    private MenuItem MenuItemCreateGroup(Action onClick)
    {
        var item = new MenuItem { Header = MenuIcons.CreateGroupHeader() }
            .WithGesture("sidebar.createGroup", this);
        item.Click += (_, _) => onClick();
        return item;
    }

    // Пункт «Создать коллекцию» с иконкой таблицы с плюсом.
    private MenuItem MenuItemCreateCollection(Action onClick)
    {
        var item = new MenuItem { Header = MenuIcons.CreateCollectionHeader() }
            .WithGesture("sidebar.createCollection", this);
        item.Click += (_, _) => onClick();
        return item;
    }

    // Пункт «Изменить» с иконкой карандаша.
    private MenuItem MenuItemEdit(Action onClick)
    {
        var item = new MenuItem { Header = MenuIcons.EditHeader() }
            .WithGesture("sidebar.rename", this);
        item.Click += (_, _) => onClick();
        return item;
    }

    // Пункт «Расположение» с иконкой дерева папок.
    private MenuItem MenuItemLocation(Action onClick)
    {
        var item = new MenuItem { Header = MenuIcons.LocationHeader() }
            .WithGesture("sidebar.relocate", this);
        item.Click += (_, _) => onClick();
        return item;
    }

    // Пункт «Дублировать» с иконкой копирования.
    private MenuItem MenuItemDuplicate(Action onClick)
    {
        var item = new MenuItem { Header = MenuIcons.DuplicateHeader() }
            .WithGesture("sidebar.duplicateCollection", this);
        item.Click += (_, _) => onClick();
        return item;
    }

    // Красный пункт «Удалить» с иконкой корзины.
    private MenuItem MenuItemDelete(Action onClick)
    {
        var item = new MenuItem { Header = MenuIcons.DeleteHeader() }
            .WithGesture("sidebar.delete", this);
        item.Click += (_, _) => onClick();
        return item;
    }

    private bool Current(int dbId, ConstructorRepository source) =>
        OwnerWindow is not null && _dbs.Any(d => d.DbId == dbId && !d.Locked && ReferenceEquals(source, d.Repo));

    private ConstructorRepository? Destination(List<DbOption> options, int dbId) =>
        options.FirstOrDefault(d => d.Id == dbId)?.Repo is { } repo && Current(dbId, repo) ? repo : null;

    private sealed class StructureConflict(string message) : InvalidOperationException(message);

    private static void ReportStructure(ConstructorRepository? source, Exception ex)
    {
        if (ex is StructureConflict) { DbErrors.Notify?.Invoke(ex.Message); return; }
        if (DbErrors.Handle(ex, source?.DbPath)) return;
        Log.Warning(ex, "Не удалось изменить структуру базы");
        DbErrors.Notify?.Invoke("Не удалось выполнить операцию. Проверьте доступ к базе и обновите список.");
    }

    private async void ChangeColor(int dbId, int collectionId, string hex)
    {
        if (RepoFor(dbId) is not { } repo || !Current(dbId, repo)) return;
        try
        {
            await repo.StructureWriteAsync(r =>
            {
                var col = r.GetCollection(collectionId);
                if (col is null) return;
                col.Color = hex;
                r.UpdateCollection(col);
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { ReportStructure(repo, ex); return; }
        if (!Current(dbId, repo)) return;
        Refresh();
        CalendarsChanged?.Invoke(this, EventArgs.Empty);
    }

    // ── «Отображение свойств даты» ────────────────────────────────────────────────

    // Подменю (как «Изменить цвет»): открывается справа от контекстного меню, со стрелкой
    // и тем же стилем, контекстное меню остается открытым. Внутри — панель выбора, какие
    // поля-даты коллекции показывать в календаре (вкл/выкл IsCalStart): поиск + чеклист
    // с «Выделить все», как у фильтра колонок таблицы. Применяется сразу по клику чекбокса.
    private async Task LoadFieldMenu(MenuItem host, int dbId, int collectionId, bool dates)
    {
        if (RepoFor(dbId) is not { } repo || !Current(dbId, repo)) return;
        try
        {
            var fields = await repo.StructureReadAsync(r => r.GetFields(collectionId)
                .Where(f => f.FieldType == (dates ? "date" : "user")).ToList());
            if (!Current(dbId, repo) || !repo.CanReadRelationCollection(collectionId)) return;
            host.Header = dates ? BuildDateFieldsPanel(repo, fields) : BuildUserFieldsPanel(repo, fields);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            host.Header = "Нет доступа к полям";
            DbErrors.HandleRead(ex, repo.DbPath);
        }
    }

    private MenuItem BuildDateFieldsMenu(int dbId, int collectionId)
    {
        var dateItem = new MenuItem { Header = MenuIcons.DateFieldsHeader() };
        FixSubmenuGap(dateItem);

        // Контент в дочернем пункте со StaysOpenOnClick — клики по чекбоксам не закрывают меню.
        // Класс dateFieldsHost убирает chrome пункта меню (паддинг/подсветку наведения),
        // чтобы внутри была чистая панель фильтра, а не подсвеченная строка меню.
        var host = new MenuItem { StaysOpenOnClick = true, Classes = { "dateFieldsHost" } };
        host.Header = "Загрузка…";
        _ = LoadFieldMenu(host, dbId, collectionId, dates: true);
        dateItem.Items.Add(host);
        return dateItem;
    }

    // Разовая фоновая заливка проекции включенного поля-даты (наследие старого поведения,
    // когда выключение удаляло строки calendar_index): изолированное подключение, окно
    // прогресса при >400 мс — как массовые операции; по завершении календарь обновляется.
    private async Task FillDateFieldProjectionAsync(ConstructorRepository repo, int fieldId)
    {
        var total = 0;
        try { total = await repo.CountFieldValuesAsync(fieldId); } catch { }

        ProgressDialog? dlg = null;
        var lastPct = -1;
        IProgress<int> p = new IntProgress(done =>
        {
            if (dlg is null || total == 0) return;
            var pct = (int)Math.Min(100, done * 100L / total);
            if (pct == lastPct) return;
            lastPct = pct;
            Dispatcher.UIThread.Post(() => dlg.SetProgress(pct / 100.0, "Заполнение календаря…"));
        });

        var bg = repo.FillCalendarIndexForFieldAsync(fieldId, p);
        Task? dlgClosed = null;
        if (!repo.IsPostgres && !repo.UsesSharedCellQueue && await Task.WhenAny(bg, Task.Delay(400)) != bg && OwnerWindow is not null)
        {
            dlg = new ProgressDialog { Title = "Отображение свойств даты" };
            dlg.SetInfo($"Количество значений: {total}");
            dlg.SetProgress(0, "Заполнение календаря…");
            dlgClosed = dlg.ShowDialog(OwnerWindow);
        }
        try { await bg; } catch { /* фон: недоступная БД не валит UI, состояние покажет refresh */ }
        if (dlg is not null) { dlg.Done(); if (dlgClosed is not null) await dlgClosed; }

        CalendarsChanged?.Invoke(this, EventArgs.Empty);
    }

    private Control BuildDateFieldsPanel(ConstructorRepository repo, List<DbField> dateFields)
    {
        var secondary = (IBrush)this.FindResource("BrushSecondaryText")!;
        var fontBase  = (double)this.FindResource("FontSizeBase")!;
        var radius    = (CornerRadius)this.FindResource("RadiusBase")!;

        var panel = new StackPanel
        {
            // Общий стандарт всплывающих списков (Controls.axaml).
            Width = (double)this.FindResource("PopupContentWidth")!,
            Margin = new Thickness(10, 8), Spacing = 6,
            Cursor = new Cursor(StandardCursorType.Arrow),
        };

        var search = new TextBox
        {
            Watermark = "Поиск свойств...",
            Height = 30, CornerRadius = radius,
            Background = AppTheme.Brush("BrushBg"),
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        panel.Children.Add(search);

        if (dateFields.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "Нет свойств с датой", Foreground = secondary, FontSize = fontBase,
                Margin = new Thickness(2, 2, 0, 0),
            });
            return panel;
        }

        var syncing   = false;
        var selectAll = new CheckBox
        {
            Content = "(Выделить все)", FontSize = fontBase,
            Cursor = new Cursor(StandardCursorType.Hand),
        };

        var list = new StackPanel { Spacing = 4 };
        var rows = new List<(DbField Field, CheckBox Box)>();

        bool Matches(DbField f) =>
            string.IsNullOrWhiteSpace(search.Text) ||
            f.Name.Contains(search.Text!.Trim(), StringComparison.OrdinalIgnoreCase);

        void SyncSelectAll()
        {
            syncing = true;
            var vis = rows.Where(r => Matches(r.Field)).ToList();
            selectAll.IsChecked = vis.Count > 0 && vis.All(r => r.Box.IsChecked == true);
            syncing = false;
        }

        async Task SaveDates(List<(DbField Field, CheckBox Box)> changes, bool on)
        {
            if (changes.Count == 0 || !panel.IsEnabled) return;
            panel.IsEnabled = false;
            var ids = changes.Select(row => row.Field.Id!.Value).ToArray();
            try
            {
                var fill = await repo.StructureWriteAsync(r =>
                    ids.Where(id => r.SetDateFieldVisible(id, on)).ToArray());
                foreach (var row in changes) row.Field.IsCalStart = on;
                CalendarsChanged?.Invoke(this, EventArgs.Empty);
                foreach (var id in fill) await FillDateFieldProjectionAsync(repo, id);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { ReportStructure(repo, ex); }
            finally
            {
                syncing = true;
                foreach (var row in changes) row.Box.IsChecked = row.Field.IsCalStart;
                SyncSelectAll();
                panel.IsEnabled = true;
            }
        }

        foreach (var f in dateFields)
        {
            var cb = new CheckBox
            {
                Content = f.Name, FontSize = fontBase, IsChecked = f.IsCalStart,
                Cursor = new Cursor(StandardCursorType.Hand),
            };
            cb.IsCheckedChanged += (_, _) =>
            {
                if (syncing) return;
                // Мгновенно: видимость поля — фильтр чтения, проекция не пересобирается.
                // true — включили поле, чью проекцию удалила старая версия: разовая
                // фоновая заливка с окном прогресса, calendar обновится по завершении.
                _ = SaveDates([(f, cb)], cb.IsChecked == true);
            };
            rows.Add((f, cb));
            list.Children.Add(cb);
        }

        // «Выделить все» действует на видимое (после поиска) подмножество.
        selectAll.IsCheckedChanged += (_, _) =>
        {
            if (syncing) return;
            var on = selectAll.IsChecked == true;
            _ = SaveDates(rows.Where(row => Matches(row.Field) && row.Field.IsCalStart != on).ToList(), on);
        };

        search.TextChanged += (_, _) =>
        {
            foreach (var (f, box) in rows) box.IsVisible = Matches(f);
            SyncSelectAll();
        };

        SyncSelectAll();

        var listBox = new Border
        {
            Background       = AppTheme.Brush("BrushBg"),
            BorderBrush     = (IBrush)this.FindResource("BrushSeparator")!,
            CornerRadius    = radius,
            // Padding НУЛЕВОЙ: полоса прокрутки прилегает ко всем краям карточки без белого
            // зазора, воздух вокруг содержимого задает HeaderedList.
            // ClipToBounds — квадратные углы полосы срезаются скруглением карточки.
            Padding         = new Thickness(0),
            ClipToBounds    = true,
            // Высота — по числу пунктов, но не выше общего стандарта (дальше прокрутка).
            MaxHeight = (double)this.FindResource("PopupListHeight")!,
            // «Выделить все» — закрепленная шапка; полоса стоит на ее уровне.
            Child = ScrollBarLink.HeaderedList(selectAll, new ScrollViewer { Content = list }),
        };
        // Карточка живет в попапе сабменю — попап наследует зум (InheritsTransform
        // ставит стиль MenuItem в Controls.axaml), токен обычный.
        listBox.Bind(Border.BorderThicknessProperty, listBox.GetResourceObservable("BorderLine"));
        panel.Children.Add(listBox);

        return panel;
    }

    // ── «Отображение свойств исполнителя» (режим задач) ──────────────────────────

    // Зеркало BuildDateFieldsMenu для раздела задач: какие user-поля коллекции дают
    // задачи (вкл/выкл IsTaskExec). Первое включение авто-создает «Назначил»/«Статус» —
    // тогда обновляем и другие сайдбары/таблицу (RequestRefresh).
    private MenuItem BuildUserFieldsMenu(int dbId, int collectionId)
    {
        var userItem = new MenuItem { Header = MenuIcons.UserFieldsHeader() };
        FixSubmenuGap(userItem);

        var host = new MenuItem { StaysOpenOnClick = true, Classes = { "dateFieldsHost" } };
        host.Header = "Загрузка…";
        _ = LoadFieldMenu(host, dbId, collectionId, dates: false);
        userItem.Items.Add(host);
        return userItem;
    }

    private Control BuildUserFieldsPanel(ConstructorRepository repo, List<DbField> userFields)
    {
        var secondary = (IBrush)this.FindResource("BrushSecondaryText")!;
        var fontBase  = (double)this.FindResource("FontSizeBase")!;
        var radius    = (CornerRadius)this.FindResource("RadiusBase")!;

        var panel = new StackPanel
        {
            // Общий стандарт всплывающих списков (Controls.axaml).
            Width = (double)this.FindResource("PopupContentWidth")!,
            Margin = new Thickness(10, 8), Spacing = 6,
            Cursor = new Cursor(StandardCursorType.Arrow),
        };

        var search = new TextBox
        {
            Watermark = "Поиск свойств...",
            Height = 30, CornerRadius = radius,
            Background = AppTheme.Brush("BrushBg"),
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        panel.Children.Add(search);

        if (userFields.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "Нет свойств типа «Пользователь»", Foreground = secondary, FontSize = fontBase,
                Margin = new Thickness(2, 2, 0, 0),
            });
            return panel;
        }

        var syncing = false;
        var list    = new StackPanel { Spacing = 4 };
        var rows    = new List<(DbField Field, CheckBox Box)>();

        bool Matches(DbField f) =>
            string.IsNullOrWhiteSpace(search.Text) ||
            f.Name.Contains(search.Text!.Trim(), StringComparison.OrdinalIgnoreCase);

        // Исполнитель у коллекции ОДИН, поэтому «(Выделить все)» здесь нет, а остальные пункты
        // гаснут, пока занят один: список читается как выбор одного носителя, а не как набор
        // фильтров (в отличие от полей-дат календаря, которых может быть сколько угодно).
        void SyncEnabled()
        {
            var taken = rows.Any(r => r.Box.IsChecked == true);
            foreach (var (_, box) in rows)
            {
                var self = box.IsChecked == true;
                box.IsEnabled = self || !taken;
                ToolTip.SetTip(box, taken && !self
                    ? "Исполнитель может быть только один — снимите переключатель с текущего свойства"
                    : null);
            }
        }

        foreach (var f in userFields)
        {
            var fid = f.Id!.Value;
            var cb = new CheckBox
            {
                Content = f.Name, FontSize = fontBase, IsChecked = f.IsTaskExec,
                Cursor = new Cursor(StandardCursorType.Hand),
            };
            cb.IsCheckedChanged += async (_, _) =>
            {
                if (syncing || !panel.IsEnabled) return;
                var on = cb.IsChecked == true;
                panel.IsEnabled = false;
                try
                {
                    var created = await repo.StructureWriteAsync(r => r.SetUserFieldTaskExec(fid, on));
                    f.IsTaskExec = on;
                    CalendarsChanged?.Invoke(this, EventArgs.Empty);
                    if (created) RequestRefresh?.Invoke(this, EventArgs.Empty);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException) { ReportStructure(repo, ex); }
                finally
                {
                    syncing = true;
                    cb.IsChecked = f.IsTaskExec;
                    syncing = false;
                    panel.IsEnabled = true;
                    SyncEnabled();
                }
            };
            rows.Add((f, cb));
            list.Children.Add(cb);
        }

        search.TextChanged += (_, _) =>
        {
            foreach (var (f, box) in rows) box.IsVisible = Matches(f);
        };

        SyncEnabled();

        var listBox = new Border
        {
            Background       = AppTheme.Brush("BrushBg"),
            BorderBrush     = (IBrush)this.FindResource("BrushSeparator")!,
            CornerRadius    = radius,
            // Padding НУЛЕВОЙ: полоса прокрутки прилегает ко всем краям карточки без белого
            // зазора, воздух вокруг содержимого задает HeaderedList.
            // ClipToBounds — квадратные углы полосы срезаются скруглением карточки.
            Padding         = new Thickness(0),
            ClipToBounds    = true,
            // Высота — по числу пунктов, но не выше общего стандарта (дальше прокрутка).
            MaxHeight       = (double)this.FindResource("PopupListHeight")!,
            // Без шапки «(Выделить все)» — исполнитель один. Все остальное как у соседей:
            // воздух внутри полос и вынесенная полоса по краю карточки.
            Child           = ScrollBarLink.HeadlessList(new ScrollViewer { Content = list }),
        };
        listBox.Bind(Border.BorderThicknessProperty, listBox.GetResourceObservable("BorderLine"));
        panel.Children.Add(listBox);

        return panel;
    }

    // ── CRUD ────────────────────────────────────────────────────────────────────

    private Window? OwnerWindow => VisualRoot as Window;

    private async Task CreateItem(string presetType, int dbId, int? parentId)
    {
        if (OwnerWindow is null || RepoFor(dbId) is null) return;

        // Тултип «Создать» кнопки «+» не должен висеть и мерцать поверх модального
        // окна: закрываем его и отключаем сервис тултипа на кнопке на время диалога
        // (при открытой модалке окно-владелец «полуактивно», и тултип переоткрывается
        // от событий курсора над диалогом — отсюда мигание).
        ToolTip.SetIsOpen(CreateBtn, false);
        ToolTip.SetServiceEnabled(CreateBtn, false);
        var options = DbOptions();
        var mode = _mode;
        var opened = _open;
        var connect = OnlyInSection;
        CreateItemResult? res;
        try
        {
            var dlg = new CreateItemDialog(options, dbId, presetType, parentId);
            res = await dlg.ShowDialog<CreateItemResult?>(OwnerWindow);
        }
        finally
        {
            ToolTip.SetServiceEnabled(CreateBtn, true);
        }
        if (res is null || Destination(options, res.DbId) is not { } repo) return;
        var color = Utils.ConstructorSettings.NewCollectionColor;
        var group = res.Type == "group";
        int newId;
        try
        {
            newId = await repo.StructureWriteAsync(r =>
            {
                if (res.ParentId.HasValue) CheckParent(r.GetAllGroups(), res.ParentId);
                if (group)
                {
                    if (r.GroupNameExists(res.Name, res.ParentId)) throw new StructureConflict("Название группы занято.");
                    return r.AddGroup(new DbGroup { Name = res.Name, ParentId = res.ParentId,
                        Position = r.NextNodePosition(true) }).Id!.Value;
                }
                if (r.CollectionNameExists(res.Name, res.ParentId)) throw new StructureConflict("Название коллекции занято.");
                var id = r.AddCollection(new DbCollection { Name = res.Name, GroupId = res.ParentId,
                    Position = r.NextNodePosition(false), Color = color }).Id!.Value;
                r.AddRecord(new DbRecord { CollectionId = id, Title = "Без названия" });
                return id;
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { ReportStructure(repo, ex); return; }
        if (!Current(res.DbId, repo)) return;
        if (!group && connect)
        {
            try
            {
                await repo.StructureWriteAsync(r =>
                {
                    if (mode == SidebarMode.Calendar) r.EnsureCalendarCollection(newId);
                    else r.EnsureTaskCollection(newId);
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { ReportStructure(repo, ex); }
        }
        if (!Current(res.DbId, repo)) return;
        var reveal = mode == _mode && opened == _open;
        ReloadAndNotify();
        if (!reveal) return;
        if (group) ExpandGroup(res.DbId, newId);
        else if (_mode == SidebarMode.Constructor) OpenCollection(res.DbId, newId);
    }

    private static void CheckParent(List<DbGroup> groups, int? parent, int? moving = null)
    {
        if (!parent.HasValue) return;
        var byId = groups.ToDictionary(g => g.Id!.Value);
        var seen = new HashSet<int>();
        while (parent is int id)
        {
            if (id == moving || !seen.Add(id) || !byId.TryGetValue(id, out var group))
                throw new StructureConflict("Расположение группы изменилось. Выберите папку заново.");
            parent = group.ParentId;
        }
    }

    // Импорт/экспорт таблиц. Окно собирает заявку (ImportRequest или ExportRequest), здесь —
    // общий retry-цикл: показываем окно, выполняем заявку с окном загрузки (проценты + отмена),
    // при ошибке открываем окно заново с теми же значениями и текстом ошибки, при отмене — выходим.
    private async Task OpenImportExport()
    {
        if (OwnerWindow is null || RepoFor(DefaultDbId) is null) return;

        ImportDraft? prefill       = null;
        ExportDraft? exportPrefill = null;
        string?      error         = null;

        while (true)
        {
            // Тултип кнопки не должен мерцать поверх модального окна (как в CreateItem).
            ToolTip.SetIsOpen(ImportExportBtn, false);
            ToolTip.SetServiceEnabled(ImportExportBtn, false);
            object? req;
            try
            {
                var dlg = new ImportExportDialog(DbOptions(), DefaultDbId, prefill, error, exportPrefill);
                req = await dlg.ShowDialog<object?>(OwnerWindow);
            }
            finally
            {
                ToolTip.SetServiceEnabled(ImportExportBtn, true);
            }

            switch (req)
            {
                case ImportRequest ir:
                    (prefill, error) = await RunImport(ir);
                    if (error is null) return;
                    exportPrefill = null;
                    break;
                case ExportRequest er:
                    (exportPrefill, error) = await RunExport(er);
                    if (error is null) return;
                    prefill = null;
                    break;
                default:
                    return;   // отмена
            }
        }
    }

    // Импорт таблиц в новые коллекции. Планировщик разворачивает заявку в юниты «одна
    // коллекция — один источник» (файл/лист/файлы папки), юниты выполняются по очереди в фоне
    // (проход-анализ 0–30 % юнита, потоковая запись 30–100 %). Ошибка → (черновик, текст) для
    // переоткрытия окна (готовые коллекции остаются, сбойная удалена репозиторием);
    // успех или отмена пользователем → (null, null).
    private async Task<(ImportDraft? Prefill, string? Error)> RunImport(ImportRequest req)
    {
        var repo = RepoFor(req.DbId);
        if (repo is null) return (null, null);

        // OwnerWindow — вычисляемое свойство (VisualRoot as Window), каждое обращение читает
        // визуальное дерево заново. Берем значение один раз: и владелец гарантированно тот же,
        // и ShowDialog ниже не получит null, если панель успели отцепить от окна.
        var owner = OwnerWindow;
        if (owner is null) return (null, null);

        // Окно загрузки: показываем модально. Задачу ShowDialog запоминаем и дожидаемся
        // ее завершения после закрытия — иначе повторный показ окна импорта (при ошибке)
        // стартует поверх еще не закрытого модального окна и падает.
        var progress = new ProgressDialog();
        using var cts = new CancellationTokenSource();
        progress.EnableCancel(() => cts.Cancel());
        IProgress<(double F, string Phase, string Info)> ui =
            new Progress<(double F, string Phase, string Info)>(t =>
            {
                progress.SetProgress(t.F, t.Phase);
                progress.SetInfo(t.Info);
            });
        progress.SetProgress(0, "Анализ файла…");   // фаза до показа — окно не меняет высоту
        var progressClosed = progress.ShowDialog(owner);

        var created = new List<int>();
        try
        {
            await Task.Run(() =>
            {
                var units = ImportPlanner.Plan(req.Spec);
                for (var u = 0; u < units.Count; u++)
                {
                    var unit = units[u];
                    var info = units.Count > 1
                        ? $"Файл {u + 1} из {units.Count}: {unit.CollectionName}" : "";
                    var baseF = (double)u / units.Count;
                    var slice = 1.0 / units.Count;

                    try
                    {
                        var unitWatch = System.Diagnostics.Stopwatch.StartNew();
                        var src = unit.OpenSource();
                        var schema = src.Analyze(
                            new Progress<double>(p =>
                                ui.Report((baseF + slice * p * 0.3, "Анализ файла…", info))),
                            cts.Token);

                        var rows = SourceHelpers.WithTitles(src.ReadRows(cts.Token), schema.EmptyTitleCount);

                        // Импорт на ОТДЕЛЬНОМ контексте: с фонового потока нельзя трогать общий
                        // Context (его параллельно использует UI) — иначе EF «second operation».
                        var colId = repo.ImportStreamedCollectionIsolated(
                            unit.CollectionName, req.ParentId, schema, rows, cts.Token,
                            new Progress<long>(n => ui.Report((
                                baseF + slice * (0.3 + 0.7 * Math.Min(1.0,
                                    schema.RowCount == 0 ? 1.0 : n / (double)schema.RowCount)),
                                "Импорт записей…", info))));
                        created.Add(colId);
                        // Итог массовой операции — в журнал: объем, файл, время.
                        Log.Information("Импорт «{Collection:l}»: {Rows:N0} строк из {File:l} за {Ms:N0} мс ({Db:l})",
                                        unit.CollectionName, schema.RowCount, unit.FilePath,
                                        unitWatch.Elapsed.TotalMilliseconds, DbErrors.Display(repo.DbPath));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Дружелюбный текст + в мульти-режиме имя файла и сколько успели.
                        var friendly = ImportErrors.Map(ex, unit.FilePath);
                        throw units.Count > 1
                            ? new ImportException(
                                $"{System.IO.Path.GetFileName(unit.FilePath)}: {friendly.Message} " +
                                $"Импортировано коллекций до ошибки: {created.Count}.")
                            : friendly;
                    }
                }
            });

            progress.Done();
            await progressClosed;
            ReloadAndNotify();
            if (created.Count == 1 && _mode == SidebarMode.Constructor)
                OpenCollection(req.DbId, created[0]);
            else if (created.Count > 1 && req.ParentId is int gid)
                ExpandGroup(req.DbId, gid);
            return (null, null);
        }
        catch (OperationCanceledException)
        {
            // Отмена пользователем: сбойный юнит уже удален репозиторием, готовые остаются.
            progress.Done();
            await progressClosed;
            if (created.Count > 0) ReloadAndNotify();
            return (null, null);
        }
        catch (ImportException ex)
        {
            progress.Done();
            await progressClosed;
            if (created.Count > 0) ReloadAndNotify();
            return (req.Draft, ex.Message);
        }
        catch (Exception ex)
        {
            progress.Done();
            await progressClosed;
            if (created.Count > 0) ReloadAndNotify();
            return (req.Draft, ImportErrors.Map(ex, req.Spec.Path).Message);
        }
    }

    // Экспорт коллекций в файлы. Планировщик разворачивает заявку в юниты «один файл»
    // (обычно коллекция на файл; «в один файл» — книга с листом на коллекцию). Чтение —
    // keyset-страницами на отдельных подключениях, запись — потоковыми писателями
    // (Core/Exporters); подсчет записей — первые 5 % слайса таблицы, строки — остальные 95 %.
    // Ошибка/отмена: недописанный файл удаляется, готовые остаются. Успех — открываем папку
    // выгрузки в проводнике; БД не менялась, сайдбар не перечитываем.
    private async Task<(ExportDraft? Prefill, string? Error)> RunExport(ExportRequest req)
    {
        // См. комментарий в RunImport: OwnerWindow вычисляется при каждом обращении.
        var owner = OwnerWindow;
        if (owner is null) return (null, null);

        var progress = new ProgressDialog();
        using var cts = new CancellationTokenSource();
        progress.EnableCancel(() => cts.Cancel());
        IProgress<(double F, string Phase, string Info)> ui =
            new Progress<(double F, string Phase, string Info)>(t =>
            {
                progress.SetProgress(t.F, t.Phase);
                progress.SetInfo(t.Info);
            });
        progress.SetProgress(0, "Подготовка…");   // фаза до показа — окно не меняет высоту
        var progressClosed = progress.ShowDialog(owner);

        var completed = 0;
        try
        {
            await Task.Run(() =>
            {
                var units = ExportPlanner.Plan(req.Spec);   // уникализация путей — здесь (трогает диск)
                var excl  = ExportPlanner.ParseColumnExclusions(req.Spec.ExcludeColumns);
                for (var u = 0; u < units.Count; u++)
                {
                    var unit = units[u];
                    var info = units.Count > 1
                        ? $"Файл {u + 1} из {units.Count}: {System.IO.Path.GetFileName(unit.FilePath)}" : "";
                    var baseF = (double)u / units.Count;
                    var slice = 1.0 / units.Count;

                    try
                    {
                        var fileCreated = false;
                        try
                        {
                            // Создание файла — первым: права/диск падают до чтения данных.
                            using var writer = unit.OpenWriter();
                            fileCreated = true;
                            for (var i = 0; i < unit.Tables.Count; i++)
                            {
                                var tbl    = unit.Tables[i];
                                var tBase  = baseF + slice * i / unit.Tables.Count;
                                var tSlice = slice / unit.Tables.Count;

                                // Юниты могут охватывать РАЗНЫЕ базы — репозиторий по коллекции.
                                var repo = RepoFor(tbl.Collection.DbId)
                                    ?? throw new ExportException(
                                        $"База данных коллекции «{tbl.Collection.CollectionName}» недоступна.");
                                // Страховка к фильтру пикера: права могли отозвать после открытия окна.
                                if (!(repo.Permissions?.Can(PermAction.ViewCollection, tbl.Collection.CollectionId) ?? true))
                                    throw new ExportException(
                                        $"Недостаточно прав: просмотр коллекции «{tbl.Collection.CollectionName}» " +
                                        "запрещен администратором базы данных.");

                                ui.Report((tBase, "Подготовка…", info));
                                var cols = repo.GetExportColumnsIsolated(
                                        tbl.Collection.CollectionId, req.Spec.IncludeHidden)
                                    .Where(c => !excl.Contains(c.Header)).ToList();
                                if (cols.Count == 0)
                                    throw new ExportException(
                                        $"Все столбцы коллекции «{tbl.Collection.CollectionName}» исключены — " +
                                        "нет данных для экспорта.");
                                var portableRelations = req.Spec.Format == ExportFormat.Json
                                    && cols.Any(c => c.FieldType is "relation" or "lookup" or "rollup");
                                if (portableRelations)
                                    cols = repo.PreparePortableExportColumnsIsolated(tbl.Collection.CollectionId, cols,
                                        excludeHidden: !req.Spec.IncludeHidden);
                                var total = repo.CountRecordsIsolated(
                                    tbl.Collection.CollectionId, excludeHidden: !req.Spec.IncludeHidden);

                                writer.BeginTable(tbl.TableName, cols, !req.Spec.NoHeaderRow);
                                foreach (var row in repo.ReadExportRowsIsolated(
                                             tbl.Collection.CollectionId, cols, !req.Spec.IncludeHidden, cts.Token,
                                             new Progress<long>(n => ui.Report((
                                                 tBase + tSlice * (0.05 + 0.95 * Math.Min(1.0,
                                                     total == 0 ? 1.0 : n / (double)total)),
                                                 "Экспорт записей…", info))), portableRelations: portableRelations))
                                    writer.WriteRow(row);
                                writer.EndTable();
                                repo.LogExportIsolated(tbl.Collection.CollectionName, total);
                                Log.Information("Экспорт «{Collection:l}»: {Rows:N0} строк → {File:l}",
                                                tbl.Collection.CollectionName, total, unit.FilePath);
                            }
                            writer.Finish();
                        }
                        catch
                        {
                            // Писатель уже закрыт (using) — недописанный файл удаляем; готовые
                            // остаются. Удаляем ТОЛЬКО свой файл: если упало само создание
                            // (файл появился извне между Plan и CreateNew), чужое не трогаем.
                            if (fileCreated)
                                try { File.Delete(unit.FilePath); } catch { /* best-effort */ }
                            throw;
                        }

                        completed++;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Дружелюбный текст + в мульти-режиме имя файла и сколько успели.
                        var friendly = ExportErrors.Map(ex, unit.FilePath);
                        throw units.Count > 1
                            ? new ExportException(
                                $"{System.IO.Path.GetFileName(unit.FilePath)}: {friendly.Message} " +
                                $"Экспортировано файлов до ошибки: {completed}.")
                            : friendly;
                    }
                }
            });

            progress.Done();
            await progressClosed;
            OpenExportFolder(req.Spec.Folder);
            return (null, null);
        }
        catch (OperationCanceledException)
        {
            // Отмена пользователем: недописанный файл удален в фоне, готовые остаются.
            progress.Done();
            await progressClosed;
            return (null, null);
        }
        catch (ExportException ex)
        {
            progress.Done();
            await progressClosed;
            return (req.Draft, ex.Message);
        }
        catch (Exception ex)
        {
            progress.Done();
            await progressClosed;
            return (req.Draft, ExportErrors.Map(ex, req.Spec.Folder).Message);
        }
    }

    // Показ результата экспорта: открываем папку в проводнике (как SettingsView открывает
    // папку данных приложения). Сбой открытия не критичен — файлы уже на диске.
    private static void OpenExportFolder(string folder)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName        = folder,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            // Best-effort: файлы уже на диске, но «папка не открылась» — след в журнале.
            Log.Warning(ex, "Не удалось открыть папку экспорта в проводнике: {Folder:l}", folder);
        }
    }

    private void ExpandGroup(int dbId, int groupId)
    {
        var node = FindNode(_roots, "group", dbId, groupId);
        if (node is null)
        {
            if (_dbs.Any(d => d.DbId == dbId && d.Reading)) _expandAfterRead = new EntityRef(dbId, groupId);
            return;
        }
        ExpandAncestors(_roots, node);
        node.IsExpanded = true;
        RebuildRows();
    }

    private void OpenCollection(int dbId, int collectionId)
    {
        SelectCollection(dbId, collectionId);
        CollectionSelected?.Invoke(this, new EntityRef(dbId, collectionId));
    }

    private Task EditGroup(int dbId, int groupId) => EditNode(dbId, groupId, group: true);

    private Task EditCollection(int dbId, int collectionId) => EditNode(dbId, collectionId, group: false);

    private async Task EditNode(int dbId, int id, bool group)
    {
        var options = DbOptions();
        if (OwnerWindow is not { } owner || Destination(options, dbId) is not { } source) return;
        var opened = _open;
        var active = source;
        try
        {
            int destination;
            int? parent, originalParent;
            string name, originalName;
            if (group)
            {
                var row = await source.StructureReadAsync(r => r.GetAllGroups().FirstOrDefault(g => g.Id == id));
                if (row is null || !Current(dbId, source) || OwnerWindow != owner) return;
                (originalName, originalParent) = (row.Name, row.ParentId);
                var result = await new GroupDialog(options, dbId, editNode: row).ShowDialog<GroupDialogResult?>(owner);
                if (result is null) return;
                (destination, parent, name) = (result.DbId, result.ParentId, result.Name);
            }
            else
            {
                var row = await source.StructureReadAsync(r => r.GetCollection(id));
                if (row is null || !Current(dbId, source) || OwnerWindow != owner) return;
                (originalName, originalParent) = (row.Name, row.GroupId);
                var result = await new CollectionDialog(options, dbId, editNode: row).ShowDialog<CollectionDialogResult?>(owner);
                if (result is null) return;
                (destination, parent, name) = (result.DbId, result.GroupId, result.Name);
            }
            if (!Current(dbId, source) || Destination(options, destination) is not { } target) return;
            active = target;
            bool transfer = destination != dbId;
            if (transfer)
            {
                var move = new CrossMove(dbId, source, group, id);
                if (!await ConfirmCrossDbLinkBreak(target, [move]) || !Current(dbId, source)
                    || !Current(destination, target)) return;
                var moved = await MoveNodesCrossDb(target, destination, parent, [move], "Перемещение");
                if (!Current(destination, target)) return;
                if (moved is not { } m)
                {
                    ReloadAndNotify();
                    DbErrors.Notify?.Invoke("Перенос не завершен. Проверьте исходную и целевую базы.");
                    return;
                }
                id = m.Id;
            }

            // После межбазового переноса имя могло получить суффикс для уникальности.
            // Не затираем существующего соседа и изменения, сделанные за время диалога.
            await target.StructureWriteAsync(r =>
            {
                const string stale = "Данные изменились. Откройте окно редактирования заново.";
                if (group)
                {
                    var groups = r.GetAllGroups();
                    var row = groups.FirstOrDefault(g => g.Id == id) ?? throw new StructureConflict(stale);
                    if (!transfer && (row.Name != originalName || row.ParentId != originalParent)) throw new StructureConflict(stale);
                    CheckParent(groups, parent, id);
                    if (r.GroupNameExists(name, parent, id))
                    {
                        if (transfer) return;
                        throw new StructureConflict("Название группы занято.");
                    }
                    if (row.Name == name && row.ParentId == parent) return;
                    row.Name = name;
                    row.ParentId = parent;
                    r.UpdateGroup(row);
                }
                else
                {
                    var row = r.GetCollection(id) ?? throw new StructureConflict(stale);
                    if (!transfer && (row.Name != originalName || row.GroupId != originalParent)) throw new StructureConflict(stale);
                    if (parent.HasValue) CheckParent(r.GetAllGroups(), parent);
                    if (r.CollectionNameExists(name, parent, id))
                    {
                        if (transfer) return;
                        throw new StructureConflict("Название коллекции занято.");
                    }
                    if (row.Name == name && row.GroupId == parent) return;
                    row.Name = name;
                    row.GroupId = parent;
                    r.UpdateCollection(row);
                }
            });
            if (!Current(destination, target)) return;
            var reveal = transfer && opened == _open;
            ReloadAndNotify();
            if (!reveal) return;
            if (group) ExpandGroup(destination, id);
            else if (_mode == SidebarMode.Constructor) OpenCollection(destination, id);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ReportStructure(active, ex);
            if (OwnerWindow == owner) ReloadAndNotify();
        }
    }

    // Дублирование, удаление и перенос узлов — ВСЕГДА в фоне, на отдельных подключениях
    // (Duplicate*/Delete*/Move*Isolated), при любом объеме: поток интерфейса не ждет базу ни на
    // подсчете, ни на самой работе. Окно прогресса появляется, только если работа не уложилась в
    // ProgressDelay, — короткая операция не мелькает окном (тот же прием у заливки проекции даты).
    //
    // Раньше малый объем (до 2000 записей) шел синхронно на UI-потоке: на быстром SSD это
    // мгновенно, а на сетевом диске пользователя — секунды «зависшего» окна без индикатора, да
    // и перед окном прогресса большого объема поток ждал счетчики узлов по очереди.
    private static readonly TimeSpan ProgressDelay = TimeSpan.FromMilliseconds(400);

    // Фоновая часть (удаление в фоне) сообщает о себе, только если идет заметно долго: узел уже
    // пропал из списка, и пара сообщений «продолжается… завершено» на удалении пустой коллекции —
    // лишний шум. О долгом удалении человеку важно знать: например, чтобы не закрыть программу.
    private static readonly TimeSpan BackgroundNoticeDelay = TimeSpan.FromSeconds(2);

    // Объем, начиная с которого итог операции пишется в журнал (малые операции его не засоряют).
    private const long BulkLogRecords = 2000;

    // Записей в узле и сколько коллекций он несет: коллекция — ее записи и 1; группа — сумма по всей
    // ветке (подгруппы + коллекции) и число коллекций в ветке. Для % и текста индикатора. На
    // ОТДЕЛЬНОМ подключении (COUNT по коллекции в 10 млн — сотни мс); репозиторий передается
    // готовым, потому что зовется и из фона, где общий список баз трогать нельзя.
    private static async Task<(long Records, int Collections)> CountNodeAsync(ConstructorRepository r, bool isGroup, int id)
    {
        if (isGroup) { var (c, rec) = await r.CountGroupSubtreeAsync(id); return (rec, c); }
        return (await r.CountRecordsAsync(id), 1);
    }

    // Текст индикатора: для операций с группами — «Коллекций: X · Записей: Y»; иначе только записи.
    private static string BulkInfo(int collections, long records, bool withCollections) =>
        withCollections ? $"Коллекций: {collections} · Записей: {records}" : $"Количество записей: {records}";

    // Фаза индикатора: «Дублирование… (2/3)» при нескольких целях, иначе «Дублирование группы…».
    private static string PhaseText(string title, int count, int index, bool isGroup) =>
        count > 1 ? $"{title}… ({index + 1}/{count})"
                  : isGroup ? $"{title} группы…" : $"{title} коллекции…";

    // Ход фоновой работы узлов. Report/Info зовутся с фонового потока и сами переносят показ на
    // UI-поток; окно может появиться позже первых сообщений — тогда оно сразу получает последнее.
    private sealed class NodeWorkProgress(string phase)
    {
        private readonly object _lock = new();
        private (double Frac, string Phase) _last = (0, phase);
        private string _info = "";
        private int _lastPct = -1;
        private ProgressDialog? _dlg;   // только UI-поток

        // Работа в общем меню фоновых работ (значок над профилем) — у PostgreSQL и общих баз, где окна
        // прогресса нет: прежде о долгом дубле там было только сообщение в начале, и ни хода, ни
        // исхода человек не видел.
        private (string Id, string Title, string Icon)? _job;

        public void Report(double fraction, string phase)
        {
            var pct = (int)(Math.Clamp(fraction, 0, 1) * 100);
            lock (_lock)
            {
                if (pct == _lastPct && phase == _last.Phase) return;   // фаза могла смениться при том же %
                _lastPct = pct;
                _last    = (pct / 100.0, phase);
                PublishJob();
            }
            Dispatcher.UIThread.Post(() => _dlg?.SetProgress(pct / 100.0, phase));
        }

        public void Info(string text)
        {
            lock (_lock)
            {
                _info = text;
                PublishJob();
            }
            Dispatcher.UIThread.Post(() => _dlg?.SetInfo(text));
        }

        /// <summary>Показывать ход в меню фоновых работ до <see cref="EndJob"/>.</summary>
        public void Track(string title, string icon)
        {
            lock (_lock)
            {
                _job = ($"sidebar:{Guid.NewGuid():N}", title, icon);
                PublishJob();
            }
        }

        /// <summary>Убрать работу из меню; сбой остается в нем красной строкой, пока ее не уберут.</summary>
        public void EndJob(bool failed)
        {
            (string Id, string Title, string Icon)? job;
            lock (_lock) { job = _job; _job = null; }
            if (job is not { } j) return;
            if (failed) SmartBase.Core.BackgroundJobs.Fail(j.Id, j.Title, "Не выполнено — причина в сообщении программы.", j.Icon);
            else SmartBase.Core.BackgroundJobs.Finish(j.Id);
        }

        // Под _lock. Реестр сам уводит обновление в UI-поток.
        private void PublishJob()
        {
            if (_job is not { } j) return;
            var detail = string.IsNullOrEmpty(_info) ? _last.Phase : $"{_last.Phase} · {_info}";
            SmartBase.Core.BackgroundJobs.Report(j.Id, j.Title, detail, done: Math.Max(0, _lastPct), total: 100, icon: j.Icon);
        }

        // Фаза и сводка — ДО показа: окно с SizeToContent не меняет высоту с первым процентом
        // (иначе выглядело «вторым окном»).
        public void Attach(ProgressDialog dlg)
        {
            lock (_lock)
            {
                dlg.SetInfo(_info);
                dlg.SetProgress(_last.Frac, _last.Phase);
            }
            _dlg = dlg;
        }
    }

    // Все обращения к этим наборам выполняются на UI-потоке. Базы независимы.
    // ActiveNodeWork — базы, где идет основная часть операции (то, чего человек ждет).
    // BackgroundNodeWork — базы, где идет фоновая часть (удаление в фоне), со счетчиком: дубль и
    // перенос в такой базе ждут ее конца, а следующее удаление — нет (удалять несколько коллекций
    // подряд — обычное дело, два удаления в фоне спокойно делят запись пакетами).
    private static readonly HashSet<ConstructorRepository> ActiveNodeWork = [];
    private static readonly Dictionary<ConstructorRepository, int> BackgroundNodeWork = [];

    private static async Task<(long Records, int Collections)[]> CountNodesAsync(
        IEnumerable<(ConstructorRepository Repo, bool IsGroup, int Id)> nodes)
    {
        var items = nodes.ToArray();
        var counts = new (long Records, int Collections)[items.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, items.Length),
            new ParallelOptions { MaxDegreeOfParallelism = 3 }, async (i, _) =>
            {
                var t = items[i];
                counts[i] = await CountNodeAsync(t.Repo, t.IsGroup, t.Id);
            });
        return counts;
    }

    // then — удаление в фоне после основной части (ConstructorRepository.BackgroundDelete): узлы уже
    // скрыты, человек не ждет. RunNodeWork возвращается сразу после основной части, а базы
    // then.Holds (по умолчанию все) остаются занятыми для дубля и переноса, пока фон не кончится:
    // они не делят запись с удалением той же базы. alongsideBackground — операции можно идти рядом
    // с фоновой частью (удаление рядом с удалением). Фон запускается и после сбоя основной части:
    // он доделывает то, что она успела передать (исходник первой перенесенной коллекции, когда
    // перенос второй не удался).
    private async Task RunNodeWork(string title, NodeWorkProgress progress,
        IEnumerable<ConstructorRepository> sources, Func<Task> work,
        BackgroundPart? then = null, bool alongsideBackground = false, string jobIcon = "IconCopy")
    {
        var repos = sources.Distinct().ToArray();
        if (repos.Any(ActiveNodeWork.Contains) || !alongsideBackground && repos.Any(BackgroundNodeWork.ContainsKey))
            throw new StructureConflict("Предыдущая операция с базой еще не завершилась.");
        foreach (var repo in repos) ActiveNodeWork.Add(repo);
        try
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
            try { await ShowWhileRunning(title, progress, repos, work, then?.FrontIsFinal ?? true, jobIcon); }
            catch (Exception ex) when (then is not null) { failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex); }
            if (then is not null)
            {
                var background = then.Holds is { } holds ? repos.Where(holds.Contains).ToArray() : repos;
                foreach (var repo in background)
                    BackgroundNodeWork[repo] = BackgroundNodeWork.GetValueOrDefault(repo) + 1;
                _ = RunInBackground(background, then);
            }
            failure?.Throw();
        }
        finally { foreach (var repo in repos) ActiveNodeWork.Remove(repo); }
    }

    // final — основная часть и есть вся операция для человека: о ее конце можно сказать
    // «завершено». У удаления основная часть — только отметка, конец сообщает фоновая часть.
    private async Task ShowWhileRunning(string title, NodeWorkProgress progress,
        ConstructorRepository[] repos, Func<Task> work, bool final, string jobIcon)
    {
        var owner = OwnerWindow;
        var bg = work();
        if (await Task.WhenAny(bg, Task.Delay(ProgressDelay)) == bg || owner is null || OwnerWindow != owner)
        {
            await bg;
            return;
        }
        if (repos.Any(r => r.IsPostgres || r.UsesSharedCellQueue))
        {
            DbErrors.Notify?.Invoke($"{title} продолжается в фоне. Можно работать с другими базами.");
            progress.Track(title, jobIcon);
            try { await bg; }
            catch
            {
                progress.EndJob(failed: true);
                throw;
            }
            progress.EndJob(failed: false);
            if (final && OwnerWindow == owner) DbErrors.Notify?.Invoke($"{title} завершено.");
            return;
        }
        var dlg = new ProgressDialog { Title = title };
        progress.Attach(dlg);
        var closed = dlg.ShowDialog(owner);
        try { await bg; }
        finally { dlg.Done(); await closed; }
    }

    /// <summary>Фоновая часть операции: работа, базы, которые она держит, тексты уведомлений
    /// (если работа дольше BackgroundNoticeDelay) и закончена ли операция для человека вместе с основной
    /// частью (<see cref="ShowWhileRunning"/>).</summary>
    private sealed record BackgroundPart(Func<Task> Work, string Running, string Done,
                                         IReadOnlyCollection<ConstructorRepository>? Holds = null,
                                         bool FrontIsFinal = true,
                                         string JobTitle = "Удаление в фоне", string JobIcon = "IconTrash");

    // Удалить все отмеченное по очереди. Сбой одной цели не останавливает остальные: иначе они
    // остались бы скрытыми до перезапуска (их маркеры числятся идущими у этого процесса). Первая
    // ошибка — после всех. done — сколько записей удалено у цели.
    private static async Task DeleteAllMarked(
        IEnumerable<(ConstructorRepository Repo, ConstructorRepository.DeleteMark Mark, Action<int> Done)> marks)
    {
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? first = null;
        foreach (var (repo, mark, done) in marks.ToList())
        {
            var deleted = 0;
            try { await Task.Run(() => repo.DeleteMarked(mark, new IntProgress(n => deleted = n))); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { first ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex); }
            done(deleted);
        }
        first?.Throw();
    }

    private async Task RunInBackground(ConstructorRepository[] repos, BackgroundPart part)
    {
        // Долгая фоновая часть видна и в меню фоновых работ (объем заранее неизвестен — без полосы).
        string? job = null;
        try
        {
            var bg = part.Work();
            if (await Task.WhenAny(bg, Task.Delay(BackgroundNoticeDelay)) != bg)
            {
                DbErrors.Notify?.Invoke(part.Running);
                job = $"sidebar-bg:{Guid.NewGuid():N}";
                SmartBase.Core.BackgroundJobs.Report(job, part.JobTitle, part.Running, icon: part.JobIcon);
                await bg;
                SmartBase.Core.BackgroundJobs.Finish(job);
                job = null;
                DbErrors.Notify?.Invoke(part.Done);
            }
            else await bg;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Удаление прервано: цели остаются скрытыми, остаток доудалит уборка при следующем
            // подключении базы (DeleteIncompleteException — свой текст в DbErrors).
            if (job is not null)
                SmartBase.Core.BackgroundJobs.Fail(job, part.JobTitle, "Прервано — остаток удалится при следующем подключении базы.", part.JobIcon);
            ReportStructure(repos.FirstOrDefault(), ex);
        }
        finally
        {
            foreach (var repo in repos)
                if (BackgroundNodeWork.GetValueOrDefault(repo) <= 1) BackgroundNodeWork.Remove(repo);
                else BackgroundNodeWork[repo]--;
        }
        if (OwnerWindow is not null) ReloadAndNotify();
    }

    private async void DuplicateSelectionOrNode(SidebarNode node)
    {
        // Репозитории резолвим здесь, на UI-потоке (общий список _dbs не трогаем из Task.Run).
        var sel     = _selectedNodes.Contains(node) ? _selectedNodes.ToList() : [node];
        var targets = new List<(int DbId, ConstructorRepository Repo, bool IsGroup, int Id)>();
        foreach (var n in sel.Where(n => n.Id.HasValue && !n.IsDatabase))
            if (RepoFor(n.DbId) is { } r) targets.Add((n.DbId, r, n.IsGroup, n.Id!.Value));
        if (targets.Count == 0) return;
        var opened = _open;
        var single   = targets.Count == 1;
        var anyGroup = targets.Any(t => t.IsGroup);

        var progress = new NodeWorkProgress(PhaseText("Дублирование", targets.Count, 0, targets[0].IsGroup));
        (int DbId, int Id, bool IsGroup)? made = null;
        long total = 0;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await RunNodeWork("Дублирование", progress, targets.Select(t => t.Repo), async () =>
            {
                var counts = await CountNodesAsync(targets.Select(t => (t.Repo, t.IsGroup, t.Id)));
                total = counts.Sum(c => c.Records);
                progress.Info(BulkInfo(counts.Sum(c => c.Collections), total, anyGroup));

                long basis = 0;
                for (var i = 0; i < targets.Count; i++)
                {
                    var t    = targets[i];
                    var b    = basis;
                    var text = PhaseText("Дублирование", targets.Count, i, t.IsGroup);
                    progress.Report(total == 0 ? 0 : b / (double)total, text);
                    IProgress<int> p = new IntProgress(copied =>
                        progress.Report(total == 0 ? 1 : (b + copied) / (double)total, text));
                    if (!Current(t.DbId, t.Repo)) return;
                    var nid = await Task.Run(() => t.IsGroup ? t.Repo.DuplicateGroupIsolated(t.Id, p)
                                                            : t.Repo.DuplicateCollectionIsolated(t.Id, p));
                    if (nid != 0) made = (t.DbId, nid, t.IsGroup);
                    basis += counts[i].Records;
                }
            });
        }
        catch (Exception ex)
        {
            // Ошибку фона проглатываем: узел либо скопирован, либо нет — UI не валим. Известные
            // ошибки БД и прерванная копия дают тост внутри Handle, остальное — только в журнал.
            ReportStructure(targets[0].Repo, ex);
        }
        if (total > BulkLogRecords)
            Log.Information("Дублирование в фоне: целей {Targets}, записей {Records:N0} за {Ms:N0} мс",
                            targets.Count, total, watch.Elapsed.TotalMilliseconds);

        if (!targets.All(t => Current(t.DbId, t.Repo))) return;
        var reveal = opened == _open;
        ReloadAndNotify();
        if (reveal) RevealDuplicate(single, made);
    }

    // Показать результат единичного дубля: коллекцию открыть, группу — раскрыть (в конструкторе).
    private void RevealDuplicate(bool single, (int DbId, int Id, bool IsGroup)? made)
    {
        if (_mode != SidebarMode.Constructor || !single || made is not { } m) return;
        if (m.IsGroup) ExpandGroup(m.DbId, m.Id); else OpenCollection(m.DbId, m.Id);
    }

    // Адаптер IProgress<int> для сырого прогресса копии (вызывается с фонового потока, сам
    // маршалит на UI через Dispatcher) — Progress<T> здесь не годится (создается в Task.Run,
    // захватил бы фоновый контекст синхронизации).
    private sealed class IntProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    // Одна цель кросс-БД переноса: репозиторий-ИСТОЧНИК, что переносим (группа/коллекция) и его id.
    // Счетчики (для % и текста индикатора) переноса считает сам, в фоне.
    private sealed record CrossMove(int SrcDbId, ConstructorRepository SrcRepo, bool IsGroup, int Id);

    // Межбазовый перенос = новые id у записей → ВХОДЯЩИЕ связи на переносимое обрываются (за объектом
    // не следуют). Для КОЛЛЕКЦИИ теряются лишь ВНЕШНИЕ входящие (само-связи внутри переписываются);
    // для ГРУППЫ (v1) отбрасываются ВСЕ связи ветки. Внутрибазовый перенос id не меняет — потерь нет,
    // туда не зовем. Возвращает false, если пользователь отказался (переносить нельзя).
    //
    // ВАЖНО: звать перед КАЖДЫМ вызовом MoveNodesCrossDb и ДО любых изменений. Точек входа в
    // межбазовый перенос три — «Расположение» (RelocateSelectionOrNode), «Изменение» коллекции
    // (EditCollection) и «Изменение» группы (EditGroup); раньше проверка стояла только в первой, и
    // смена базы через «Изменение» рвала связи молча.
    private async Task<bool> ConfirmCrossDbLinkBreak(ConstructorRepository targetRepo, IReadOnlyList<CrossMove> crossDb)
    {
        if (crossDb.Count == 0) return true;
        if (OwnerWindow is null) return false;
        var pending = new List<(ConstructorRepository, IReadOnlyCollection<int>)>();
        targetRepo.Permissions?.Demand(PermAction.CreateCollection);
        foreach (var t in crossDb)
        {
            if (!Current(t.SrcDbId, t.SrcRepo)) return false;
            var ids = await t.SrcRepo.StructureReadAsync(r =>
            {
                r.Permissions?.Demand(PermAction.DeleteCollection, t.IsGroup ? null : t.Id);
                IReadOnlyCollection<int> collections = t.IsGroup ? r.CollectionIdsInGroup(t.Id) : [t.Id];
                foreach (var id in collections) r.Permissions?.Demand(PermAction.DeleteCollection, id);
                return collections;
            });
            pending.Add((t.SrcRepo, ids));
        }
        var check = await RelationDeleteImpact.CheckCollectionsAsync(pending, move: true);
        if (OwnerWindow is null || !crossDb.All(t => Current(t.SrcDbId, t.SrcRepo))) return false;
        if (check.Blocked is { } blocked) { await ConfirmDialog.Info(blocked).ShowDialog(OwnerWindow); return false; }
        if (check.References.Length == 0) return true;

        var warn = new ConfirmDialog(
            $"Межбазовый перенос оборвет внешние ссылки на переносимые записи: {check.References}. Внутренние и исходящие связи сохранятся. Продолжить?",
            confirmText: "Перенести");
        return await warn.ShowDialog<bool>(OwnerWindow) == true;
    }

    // Перенести набор узлов в ДРУГУЮ БД быстрым путем (Move*Isolated: ATTACH + bulk INSERT…SELECT на
    // отдельных подключениях, не трогая общий Context). targetLocation — расположение в целевой БД:
    // для коллекции это ее группа, для группы — родитель. Перенос по очереди в фоне с общим %
    // (окно прогресса — если дольше ProgressDelay, см. RunNodeWork). Ошибки переноса не валят UI
    // (как дубль/удаление). Возвращает (целевая БД, новый id, IsGroup) последнего успешно
    // перенесенного узла (для reveal) либо null, если ничего не перенеслось/была ошибка.
    private async Task<(int DbId, int Id, bool IsGroup)?> MoveNodesCrossDb(
        ConstructorRepository targetRepo, int targetDbId, int? targetLocation,
        IReadOnlyList<CrossMove> crossDb, string title)
    {
        if (crossDb.Count == 0) return null;

        var anyGroup = crossDb.Any(t => t.IsGroup);

        // Исходник удаляется в фоне (ConstructorRepository.BackgroundDelete): перенос отмечает его —
        // он сразу пропадает из списков — и отдает отметку сюда; удаление идет после всех копий,
        // бережным темпом, и держит занятыми только исходные базы.
        var marks = new System.Collections.Concurrent.ConcurrentQueue<(ConstructorRepository Repo, ConstructorRepository.DeleteMark Mark)>();
        int MoveOne(CrossMove t, IProgress<int>? p) => t.IsGroup
            ? targetRepo.MoveGroupIsolated(t.SrcRepo.DbPath, t.Id, targetLocation, p, sourceDbId: t.SrcRepo.MountedBaseId, targetDbId: targetRepo.MountedBaseId,
                                           deferSourceDelete: m => marks.Enqueue((t.SrcRepo, m)))
            : targetRepo.MoveCollectionIsolated(t.SrcRepo.DbPath, t.Id, targetLocation, p, sourceDbId: t.SrcRepo.MountedBaseId, targetDbId: targetRepo.MountedBaseId,
                                                deferSourceDelete: m => marks.Enqueue((t.SrcRepo, m)));

        (int DbId, int Id, bool IsGroup)? reveal = null;
        var progress = new NodeWorkProgress(PhaseText(title, crossDb.Count, 0, crossDb[0].IsGroup));
        long total = 0;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await RunNodeWork(title, progress, crossDb.Select(t => t.SrcRepo).Append(targetRepo), async () =>
            {
                var counts = await CountNodesAsync(crossDb.Select(t => (t.SrcRepo, t.IsGroup, t.Id)));
                total = counts.Sum(c => c.Records);
                progress.Info(BulkInfo(counts.Sum(c => c.Collections), total, anyGroup));

                long basis = 0;
                for (var i = 0; i < crossDb.Count; i++)
                {
                    var t       = crossDb[i];
                    var b       = basis;
                    var moving  = PhaseText(title, crossDb.Count, i, t.IsGroup);
                    progress.Report(total == 0 ? 0 : b / (double)total, moving);
                    IProgress<int> p = new IntProgress(done =>
                        progress.Report(total == 0 ? 1 : Math.Min(1, (b + done) / (double)total), moving));
                    if (!Current(t.SrcDbId, t.SrcRepo) || !Current(targetDbId, targetRepo)) return;
                    var nid = await Task.Run(() => MoveOne(t, p));
                    if (nid != 0) reveal = (targetDbId, nid, t.IsGroup);
                    basis += counts[i].Records;
                }
            }, new BackgroundPart(async () =>
            {
                await DeleteAllMarked(marks.Select(m => (m.Repo, m.Mark, (Action<int>)(_ => { }))));
                if (total > BulkLogRecords)
                    Log.Information("Перенос между базами: исходник удален в фоне, записей {Records:N0}, с начала переноса {Ms:N0} мс",
                                    total, watch.Elapsed.TotalMilliseconds);
            }, "Удаление из исходной базы продолжается в фоне.", "Удаление из исходной базы завершено.",
               crossDb.Select(t => t.SrcRepo).ToHashSet(), JobTitle: "Удаление из исходной базы"),
               jobIcon: "IconMoveHorizontal");
        }
        catch (Exception ex)
        {
            // Ошибку фона проглатываем: узел либо перенесен, либо нет — UI не валим. Известные
            // ошибки БД и прерванный перенос дают тост внутри Handle, остальное — только в журнал.
            ReportStructure(targetRepo, ex);
        }
        if (total > BulkLogRecords)
            Log.Information("Перенос между базами в фоне: целей {Targets}, записей {Records:N0} за {Ms:N0} мс",
                            crossDb.Count, total, watch.Elapsed.TotalMilliseconds);
        return reveal;
    }

    // «Расположение» через контекстное меню: если клик по узлу из мультивыделения — перемещаем ВЕСЬ
    // набор (коллекции И группы со всей веткой); иначе только этот узел. Окно (как «Изменение», но без
    // названия) выбирает целевую БД и расположение (для коллекции — ее группа, для группы — родитель).
    // В той же БД — мгновенно (смена GroupId/ParentId, данные на месте); в другую БД — bulk-перенос
    // в фоне (как дубль, Move*Isolated).
    private async void RelocateSelectionOrNode(SidebarNode node)
    {
        try { await RelocateCore(node); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { ReportStructure(RepoFor(node.DbId), ex); }
    }

    private async Task RelocateCore(SidebarNode node)
    {
        if (OwnerWindow is null) return;

        var sel    = _selectedNodes.Contains(node) ? _selectedNodes.ToList() : [node];
        var picked = sel.Where(n => n.Id.HasValue && !n.IsDatabase).ToList();
        if (picked.Count == 0) return;

        // Префилл: для группы — ее родитель, для коллекции — ее группа (узел, по которому кликнули).
        var options = DbOptions();
        var opened = _open;
        if (Destination(options, node.DbId) is not { } source || node.Id is not int nodeId) return;
        var isFolder = node.IsGroup;
        var prefill = await source.StructureReadAsync(r => isFolder
            ? r.GetAllGroups().FirstOrDefault(g => g.Id == nodeId)?.ParentId
            : r.GetCollection(nodeId)?.GroupId);
        if (!Current(node.DbId, source) || OwnerWindow is null || opened != _open) return;
        var exclude = picked.Where(n => n.IsGroup).Select(n => n.Id!.Value).ToHashSet();

        var dlg = new LocationDialog(options, node.DbId, prefill, exclude.Count > 0 ? exclude : null);
        var res = await dlg.ShowDialog<LocationDialogResult?>(OwnerWindow);
        if (res is null) return;

        var targetRepo = Destination(options, res.DbId);
        if (targetRepo is null) return;

        // Разделяем: та же БД (мгновенно: метаданные) vs перенос в другую БД (bulk + прогресс).
        var sameDb  = new List<(ConstructorRepository Repo, bool IsGroup, int Id)>();
        var crossDb = new List<CrossMove>();
        foreach (var n in picked)
        {
            if (Destination(options, n.DbId) is not { } r) return;
            if (n.DbId == res.DbId) sameDb.Add((r, n.IsGroup, n.Id!.Value));
            else                    crossDb.Add(new CrossMove(n.DbId, r, n.IsGroup, n.Id!.Value));
        }

        // Спрашиваем ДО переносов внутри той же БД ниже: отказ должен оставить все как было.
        if (!await ConfirmCrossDbLinkBreak(targetRepo, crossDb)) return;

        // Та же БД — только метаданные: группа меняет ParentId, коллекция — GroupId (ветка/записи на
        // месте). Если в целевой группе/уровне уже есть одноименный узел — даем «(копия)» (как дубль).
        if (!Current(res.DbId, targetRepo)) return;
        if (sameDb.Count > 0)
        {
            await targetRepo.StructureWriteAsync(r =>
            {
                var groups = r.GetAllGroups();
                foreach (var (_, isGroup, id) in sameDb)
                {
                    CheckParent(groups, res.GroupId, isGroup ? id : null);
                    if (isGroup)
                    {
                        var g = groups.FirstOrDefault(x => x.Id == id);
                        if (g is null) continue;
                        g.ParentId = res.GroupId;
                        g.Name = r.UniqueGroupName(g.Name, res.GroupId, excludeId: id);
                        r.UpdateGroup(g);
                    }
                    else
                    {
                        var col = r.GetCollection(id);
                        if (col is null) continue;
                        col.GroupId = res.GroupId;
                        col.Name = r.UniqueCollectionName(col.Name, res.GroupId, excludeId: id);
                        r.UpdateCollection(col);
                    }
                }
            });
        }
        if (!Current(res.DbId, targetRepo)) return;
        var single = picked.Count == 1;
        // Что показать после: единственный перемещенный узел (коллекцию открыть, группу раскрыть).
        (int DbId, int Id, bool IsGroup)? reveal =
            single && sameDb.Count == 1 ? (res.DbId, sameDb[0].Id, sameDb[0].IsGroup) : null;

        if (crossDb.Count > 0)
        {
            var moved = await MoveNodesCrossDb(targetRepo, res.DbId, res.GroupId, crossDb, "Перемещение");
            if (single && moved is { } m) reveal = m;
        }

        if (!Current(res.DbId, targetRepo)) return;
        var show = opened == _open;
        ReloadAndNotify();
        if (show && _mode == SidebarMode.Constructor && reveal is { } rv)
        {
            if (rv.IsGroup) ExpandGroup(rv.DbId, rv.Id); else OpenCollection(rv.DbId, rv.Id);
        }
    }

    // Удаление через контекстное меню: если клик по узлу из мультивыделения — удаляем
    // весь набор; иначе только этот узел.
    private Task DeleteSelectionOrNode(SidebarNode node)
    {
        List<SidebarNode> targets = _selectedNodes.Contains(node) ? _selectedNodes.ToList() : [node];
        return DeleteNodes(targets);
    }

    private async Task DeleteNodes(IReadOnlyCollection<SidebarNode> nodes)
    {
        try { await DeleteNodesCore(nodes); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ReportStructure(nodes.FirstOrDefault() is { } n ? RepoOf(n) : null, ex);
        }
    }

    private async Task DeleteNodesCore(IReadOnlyCollection<SidebarNode> nodes)
    {
        if (OwnerWindow is null) return;

        // Корни-БД не удаляются отсюда (управление БД — в настройках).
        var groups = nodes.Where(n => n.IsGroup  && n.Id.HasValue).ToList();
        var colls  = nodes.Where(n => !n.IsGroup && !n.IsDatabase && n.Id.HasValue).ToList();
        if (groups.Count == 0 && colls.Count == 0) return;

        // Есть ли входящие связи, которые оборвет удаление (best-effort: внутрибазовые + межбазовые из
        // ОТКРЫТЫХ баз; из закрытых — не проверяем, вычистятся лениво). Разворачиваем группы в их ветки
        // и объединяем с одиночными коллекциями по базе (одну коллекцию не проверяем дважды), обрываемся
        // на первой найденной связи.
        // Узлы удаляются по одному, а ссылки между ними запрету не мешают — поэтому права на ВСЕ
        // узлы проверяются до первого удаления: отказ на втором узле оставил бы его записи со
        // ссылками на уже удаленные.
        foreach (var n in groups.Concat(colls))
            if (RepoOf(n)?.Permissions is { } perms
                && !perms.Can(PermAction.DeleteCollection, n.IsGroup ? null : n.Id))
            {
                PermissionNotice.Show(OwnerWindow, PermAction.DeleteCollection);
                return;
            }

        // Коллекции всей операции по базам: ссылки между удаляемыми запрету не мешают ни в окне,
        // ни в репозитории (DeleteGroupIsolated/DeleteCollectionIsolated получают весь набор базы).
        var opened = _open;
        var options = DbOptions();
        var targets = new List<(int DbId, ConstructorRepository Repo, bool IsGroup, int Id)>();
        foreach (var n in groups.Concat(colls))
        {
            if (Destination(options, n.DbId) is not { } repo) return;
            targets.Add((n.DbId, repo, n.IsGroup, n.Id!.Value));
        }
        bool CurrentTargets() => targets.All(t => Current(t.DbId, t.Repo));
        var together = new Dictionary<ConstructorRepository, IReadOnlyCollection<int>>();
        foreach (var batch in targets.GroupBy(t => t.Repo))
        {
            together[batch.Key] = await batch.Key.StructureReadAsync(r =>
            {
                var cols = new HashSet<int>();
                foreach (var item in batch)
                    if (item.IsGroup) cols.UnionWith(r.CollectionIdsInGroup(item.Id));
                    else cols.Add(item.Id);
                foreach (var id in cols) r.Permissions?.Demand(PermAction.DeleteCollection, id);
                return cols;
            });
            if (!CurrentTargets()) return;
        }
        var check = await RelationDeleteImpact.CheckCollectionsAsync(together.Select(p => (p.Key, p.Value)));
        if (!CurrentTargets() || OwnerWindow is null || opened != _open) return;
        if (check.Blocked is { } blocked) { await ConfirmDialog.Info(blocked).ShowDialog(OwnerWindow); return; }

        var confirm = new ConfirmDialog(BuildDeleteMessage(groups.Count, colls.Count, check.Warning("записи")));
        if (await confirm.ShowDialog<bool>(OwnerWindow) != true) return;

        // Цели: группа (удаляем ВСЮ ветку) или коллекция. Репозитории резолвим здесь, на UI-потоке
        // (общий список не трогаем из Task.Run). Удаление в два шага (ConstructorRepository.
        // BackgroundDelete): сначала все цели отмечаются — доли секунды, после этого их не показывает
        // ни это дерево, ни соседи по общей базе; затем данные удаляются в фоне бережным темпом, а
        // человек продолжает работать. Отметить не вышло — уже отмеченные снова видны, ничего не удалено.
        if (!CurrentTargets()) return;
        if (targets.Count > 0)
        {
            var progress = new NodeWorkProgress(PhaseText("Удаление", targets.Count, 0, targets[0].IsGroup));
            var marks    = new List<(ConstructorRepository Repo, ConstructorRepository.DeleteMark Mark)>();
            long total   = 0;
            var watch    = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await RunNodeWork("Удаление", progress, targets.Select(t => t.Repo), async () =>
                {
                    try
                    {
                        foreach (var t in targets)
                        {
                            var alongside = together.GetValueOrDefault(t.Repo);
                            if (!Current(t.DbId, t.Repo)) break;
                            marks.Add((t.Repo, await Task.Run(() => t.IsGroup
                                ? t.Repo.MarkGroupForDelete(t.Id, alongside)
                                : t.Repo.MarkCollectionForDelete(t.Id, alongside))));
                        }
                    }
                    catch
                    {
                        foreach (var (repo, mark) in marks)
                            try { await Task.Run(() => repo.UnmarkForDelete(mark)); }
                            catch (Exception ex) when (ex is not OutOfMemoryException)
                            { Log.Warning(ex, "Отметка удаления не снята — цель доудалит уборка при подключении"); }
                        marks.Clear();
                        throw;
                    }
                }, new BackgroundPart(async () =>
                {
                    await DeleteAllMarked(marks.Select(m => (m.Repo, m.Mark, (Action<int>)(n => total += n))));
                    if (total > BulkLogRecords)
                        Log.Information("Удаление в фоне: целей {Targets}, записей {Records:N0} за {Ms:N0} мс",
                                        marks.Count, total, watch.Elapsed.TotalMilliseconds);
                }, "Удаление продолжается в фоне.", "Удаление завершено.", FrontIsFinal: false),
                alongsideBackground: true, jobIcon: "IconTrash");
            }
            catch (Exception ex)
            {
                // Ошибку проглатываем: отметка либо стоит, либо снята — UI не валим.
                // Известные ошибки БД (занята/пропала) дают тост, сигнал монитору и лог внутри
                // Handle; непредвиденное (Handle вернет false) логируем здесь, иначе — тишина.
                ReportStructure(targets[0].Repo, ex);
                if (CurrentTargets()) ReloadAndNotify();
                return;
            }
        }

        if (!CurrentTargets()) return;
        var sameView = opened == _open;
        ReloadAndNotify();   // RequestRefresh обновит и конструктор, и календарь
        var firstColl = colls.FirstOrDefault();
        if (sameView && firstColl is not null) CollectionDeleted?.Invoke(this, firstColl.Id!.Value);
    }

    // Текст подтверждения с подсчетом: только группы / только коллекции / и то и другое.
    private static string BuildDeleteMessage(int groups, int colls, string linkWarn)
    {
        var parts = new List<string>();
        if (groups > 0) parts.Add($"{groups} {GroupsPlural(groups)}");
        if (colls  > 0) parts.Add($"{colls} {CollectionsPlural(colls)}");
        var warn = groups > 0
            ? "Вложенные группы и коллекции также будут удалены без возможности восстановления."
            : "Данные будут удалены без возможности восстановления.";
        return $"Вы удаляете {string.Join(" и ", parts)}. {warn}{linkWarn} Подтвердить?";
    }

    // Винительный падеж: 1 группу, 2–4 группы, 5+ групп (11–14 → групп).
    private static string GroupsPlural(int n)
    {
        var m100 = n % 100; var m10 = n % 10;
        if (m100 is >= 11 and <= 14) return "групп";
        return m10 switch { 1 => "группу", >= 2 and <= 4 => "группы", _ => "групп" };
    }

    // 1 коллекцию, 2–4 коллекции, 5+ коллекций (11–14 → коллекций).
    private static string CollectionsPlural(int n)
    {
        var m100 = n % 100; var m10 = n % 10;
        if (m100 is >= 11 and <= 14) return "коллекций";
        return m10 switch { 1 => "коллекцию", >= 2 and <= 4 => "коллекции", _ => "коллекций" };
    }

    private void ReloadAndNotify()
    {
        Refresh();
        RequestRefresh?.Invoke(this, EventArgs.Empty);
        if (ChecksMode)
        {
            CalendarsChanged?.Invoke(this, EventArgs.Empty);
            ActiveIdsChanged?.Invoke(this, GetActiveIds());
        }
    }

    private enum SortState { None, Asc, Desc }
}

// ── Немонтированная БД фоновой очереди (для узла-заглушки) ────────────────────
public sealed class PendingDb(int dbId, string name, string status, bool failed, bool isPostgres = false)
{
    public int    DbId   { get; } = dbId;
    public string Name   { get; } = name;
    public bool IsPostgres { get; } = isPostgres;
    public string Status { get; set; } = status;
    public bool   Failed { get; set; } = failed;
}

// ── Узел дерева ────────────────────────────────────────────────────────────────
public class SidebarNode
{
    public string NodeType { get; init; } = "";  // "database" | "group" | "collection"
    public int     DbId     { get; init; }        // владелец-БД (для мульти-маунта)
    public int?    Id       { get; init; }
    public string  Name     { get; init; } = "";
    public string  Color    { get; init; } = "#007AFF";
    public bool    IsLocked { get; init; }        // база без допуска: замок, без содержимого
    public bool    IsPending { get; init; }       // база еще не смонтирована (очередь/ошибка)
    public string? Status    { get; init; }       // статусная строка заглушки
    public bool    Failed    { get; init; }       // статус — ошибка (красный)
    public bool    IsExpanded { get; set; }
    public bool    IsGroup    => NodeType == "group";
    public bool    IsDatabase => NodeType == "database";
    public bool    IsPostgres { get; init; }

    public ObservableCollection<SidebarNode> Children { get; } = [];
}

// ── Плоская строка для отрисовки ──────────────────────────────────────────────
public partial class SidebarRow : ObservableObject
{
    // Шаг уровня; место шеврона (и галочки) чуть шире. У коллекции шеврона нет, но место под
    // него в отступе остается — значок каждого уровня стоит правее значка родителя.
    private const double IndentStep = 18;
    private const double SlotWidth  = 22;

    // Кисти из общей палитры Colors.axaml (запасной hex — на случай отсутствия ресурса).
    private static readonly IBrush SelectedText = Brush("BrushSelectedText", "#000000");
    private static readonly IBrush DatabaseIcon = Brush("BrushViolet",       "#8244A8");
    private static readonly IBrush GroupIcon    = Brush("BrushOrange",       "#895503");
    private static readonly IBrush CollIcon     = Brush("BrushLink",         "#005FB8");
    private static readonly IBrush AccentLight = Brush("BrushAccentLight",   "#E5F0FF");
    private static readonly IBrush Hover       = Brush("BrushHover",         "#F2F2F2");
    private static readonly IBrush Secondary   = Brush("BrushSecondaryText", "#8E8E93");
    private static readonly IBrush Primary     = Brush("BrushPrimaryText",   "#1C1C1E");
    private static readonly IBrush Red         = Brush("BrushRed",           "#FF3B30");

    // Геометрия иконки из общего словаря Assets/Styles/Icons.axaml по ключу x:Key.
    private static Geometry? Icon(string key) =>
        Application.Current!.TryFindResource(key, out var res) && res is Geometry g ? g : null;

    // Кисть из общей палитры Colors.axaml по ключу x:Key.
    private static IBrush Brush(string key, string fallbackHex) =>
        Application.Current!.TryFindResource(key, out var res) && res is IBrush b
            ? b
            : new SolidColorBrush(Color.Parse(fallbackHex));

    public SidebarNode Node { get; private set; }
    public int         Depth { get; private set; }
    public SidebarMode Mode { get; private set; }
    // Строка дерева — одна строка: показываем первую строку имени (TitleText). Полное имя
    // живет в Node.Name — по нему идут поиск, сортировка и переименование.
    public string      Name => TitleText.FirstLine(Node.Name);

    [ObservableProperty] private bool _hovered;
    [ObservableProperty] private bool _checked;
    [ObservableProperty] private bool _selected;

    // Ширина, ОДИНАКОВАЯ у всех строк списка (ее считает SidebarTree.MeasureRowWidth).
    // Нужна из-за виртуализации: экстент горизонтальной прокрутки панель считает по
    // РЕАЛИЗОВАННЫМ строкам, и без общей ширины полоса дергалась бы при вертикальной
    // прокрутке — как было в списке значений фильтра (см. FilterValueMetrics).
    // Заодно подсветка строки идет во всю ширину содержимого, а не до края видимой части.
    [ObservableProperty] private double _minRowWidth;

    // Статусная строка заглушки очереди («в очереди…» / «Обновление · 45% · ≈ 2 мин»):
    // обновляется живьем (раз в полсекунды при миграции) без перестройки дерева.
    [ObservableProperty] private string? _status;
    [ObservableProperty] private bool    _statusFailed;

    public SidebarRow(SidebarNode node, int depth, SidebarMode mode, bool isChecked, bool selected)
    {
        Node     = node;
        Depth    = depth;
        Mode     = mode;
        _checked = isChecked;
        _selected = selected;
        _status       = node.Status;
        _statusFailed = node.Failed;
    }

    public void SetHovered(bool v) => Hovered = v;

    /// <summary>Перенести строку на узел новой сборки дерева (см. SidebarTree.RebuildRows):
    /// строка остается в своем контейнере, и шаблон не строится заново — меняются только
    /// значения привязок. Наведение остается: указатель стоит над той же строкой списка.
    /// true — поменялась разметка строки (уровень, слоты стрелки и галочки, строка статуса):
    /// ее надо разложить заново (см. SidebarTree.RelayoutRows).</summary>
    public bool Rebind(SidebarRow fresh, bool isFirstRow)
    {
        var layoutChanged = Depth != fresh.Depth || Expandable != fresh.Expandable
                            || Checkable != fresh.Checkable || HasStatus != fresh.HasStatus
                            || _isFirstRow != isFirstRow;
        Node          = fresh.Node;
        Depth         = fresh.Depth;
        Mode          = fresh.Mode;
        Checked       = fresh.Checked;
        Selected      = fresh.Selected;
        Status        = fresh.Status;
        StatusFailed  = fresh.StatusFailed;
        _isFirstRow   = isFirstRow;
        OnPropertyChanged(string.Empty);   // все свойства разом — привязки строки перечитываются
        return layoutChanged;
    }

    public void SetStatus(string status, bool failed)
    {
        Status       = status;
        StatusFailed = failed;
    }

    public bool   HasStatus   => !string.IsNullOrEmpty(Status);
    public IBrush StatusBrush => StatusFailed ? Red : Secondary;

    // Строка повторяет СТРУКТУРУ строки таблицы: контент = высота ячейки (токен RowHeightTable —
    // 28 стандартно, 36 или 44 по настройке «Плотность строк таблицы»), а линия-разделитель
    // ДОБАВЛЯЕТСЯ снизу отдельным элементом толщиной SeparatorThickness (тот же
    // зум-компенсированный токен, что у линий сетки таблицы = ровно 1 физ. пиксель). Итог: шаг строки
    // данных = высота ячейки + линия, ровно как у таблицы (высота строки задает только ячейки, линия
    // сетки — сверх них), поэтому белые линии сайдбара садятся на линии сетки
    // при ЛЮБОМ зуме и любой плотности. ПЕРВАЯ строка сайдбара стоит на месте ШАПКИ колонок
    // (высота ровно как у ячейки, линия НЕ добавляется).
    private bool _isFirstRow;
    public bool IsFirstRow
    {
        get => _isFirstRow;
        set { if (_isFirstRow == value) return; _isFirstRow = value;
              OnPropertyChanged(nameof(LineGridRow)); OnPropertyChanged(nameof(LineRowHeight)); }
    }
    // Контент строки = высота ячейки таблицы (токен RowHeightTable). Заглушки очереди со статусом
    // растут: NaN → работает MinHeight.
    public double RowContentHeight => HasStatus ? double.NaN : CellHeight;
    // Линия-разделитель (толщина = компенсированный SeparatorThickness = 1 физ. пиксель, как линия сетки
    // таблицы). У строк ДАННЫХ она в своей Auto-строке (Row 1) → ДОБАВЛЯЕТСЯ к высоте: 36 + линия, ровно
    // как строка данных таблицы. У ПЕРВОЙ строки (стоит на месте ШАПКИ колонок) строка линии схлопнута в 0,
    // а линия лежит ПОВЕРХ контента (Row 0, снизу) → высота ровно 36 (как шапка), но линия видна.
    public int       LineGridRow  => IsFirstRow ? 0 : 1;
    public GridLength LineRowHeight => IsFirstRow ? new GridLength(0) : GridLength.Auto;

    // Токен именно таблицы (RowHeightTable): дерево коллекций стоит вплотную к ней и выровнено
    // построчно, поэтому «Плотность строк таблицы» обязана двигать обе стороны разом.
    private static double CellHeight =>
        Application.Current!.TryFindResource(Utils.ConstructorSettings.RowHeightResourceKey, out var v)
        && v is double d ? d : Utils.ConstructorSettings.RowHeight;

    // Раскрываемые узлы — группы и корни-БД (запертая и немонтированная не раскрываются).
    private bool Expandable => Node.IsGroup || (Node.IsDatabase && !Node.IsLocked && !Node.IsPending);

    public Thickness IndentMargin => new(Depth * IndentStep + (Expandable ? 0 : SlotWidth), 0, 0, 0);
    public double    ChevronSlot  => Expandable ? SlotWidth : 0;

    // Чекбокс есть только в разделах-агрегатах (SidebarModes.HasChecks) и только у коллекций:
    // ни у группы, ни у корня-БД его нет — они не «показываются», а раскрываются.
    private bool Checkable => Mode.HasChecks() && !Node.IsGroup && !Node.IsDatabase;

    public double CheckboxSlot => Checkable ? SlotWidth : 0;
    public bool   ShowCheckbox => Checkable;

    public bool      ShowChevron     => Expandable;
    public Geometry? ChevronGeometry => Node.IsExpanded ? Icon("IconChevronDown") : Icon("IconChevronRight");
    public Geometry? IconGeometry    => Node.IsLocked ? Icon("IconLock") : Node.IsDatabase ? Icon(Node.IsPostgres ? "IconServer" : "IconDatabase") : Node.IsGroup ? Icon("IconFolder") : Icon("IconCollection");

    // Цвет коллекции — тот же, что у полоски ее событий (EventPaint), краски кешируются
    // (свойство читается на каждой перерисовке строки дерева).
    private IBrush ColorBrush => EventPaint.For(Node.Color).Line;

    public IBrush CheckFill   => Checked ? ColorBrush : Brushes.Transparent;
    public IBrush CheckBorder => ColorBrush;
    public IBrush CheckMark   => EventPaint.For(Node.Color).OnLine;

    // Уровни дерева различаются цветом значка; у немонтированной базы он приглушен, как и имя.
    public IBrush IconBrush => Node.IsPending ? Secondary : Node.IsDatabase ? DatabaseIcon : Node.IsGroup ? GroupIcon : CollIcon;
    // Имя немонтированной базы приглушено — узел «неживой», пока очередь ее не догрузит.
    public IBrush NameBrush => Node.IsPending ? Secondary : Selected ? SelectedText : Primary;

    public IBrush RowBackground =>
        Selected ? AccentLight :
        Hovered  ? Hover       : Brushes.Transparent;

    partial void OnHoveredChanged(bool value)  => OnPropertyChanged(nameof(RowBackground));
    partial void OnStatusChanged(string? value)
    {
        OnPropertyChanged(nameof(HasStatus));
        OnPropertyChanged(nameof(RowContentHeight));   // появился/исчез статус → контент растет/зажимается
    }
    partial void OnStatusFailedChanged(bool value)  => OnPropertyChanged(nameof(StatusBrush));
    partial void OnCheckedChanged(bool value)
    {
        OnPropertyChanged(nameof(CheckFill));
        OnPropertyChanged(nameof(CheckBorder));
    }
    partial void OnSelectedChanged(bool value)
    {
        OnPropertyChanged(nameof(RowBackground));
        OnPropertyChanged(nameof(IconBrush));
        OnPropertyChanged(nameof(NameBrush));
    }
}
