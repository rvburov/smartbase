using Avalonia.Controls;
using Avalonia.Threading;
using SmartBase.Controls.Components;
using SmartBase.Controls.Dialogs;
using SmartBase.Controls.DrawnGrid;
using SmartBase.Controls.Widgets;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Database.Repositories;
using SmartBase.Utils;
using SmartBase.ViewModels.ConstructorDb;

namespace SmartBase.Views.ConstructorDb;

public partial class ConstructorControllerView : UserControl
{
    private ConstructorRepository? _repository;
    private int? _currentCollectionId;

    // Все смонтированные БД — для окна «Расположение» записи (выбор целевой БД/коллекции,
    // в т.ч. перенос между БД). Заполняется из MainWindow (SetDatabases).
    private readonly List<DbOption> _dbs = [];

    public event EventHandler?      CollectionsChanged;

    /// <summary>Запрос открыть запись в правой панели (RecordPageView в MainWindow).</summary>
    public event EventHandler<int>? RecordPageRequested;

    /// <summary>Запрос открыть запись в ДРУГОЙ БД (чип межбазовой связи): (DbId цели, Id записи).</summary>
    public event EventHandler<(int DbId, int RecordId)>? CrossDbRecordPageRequested;

    /// <summary>Запрос закрыть правую панель (например, при удалении открытой записи).</summary>
    public event EventHandler?      RecordPageClosed;

    /// <summary>Запрос переключить видимость правой панели записи из навбара коллекции.</summary>
    public event EventHandler<bool>? RecordPanelToggled;

    /// <summary>Значение записи отредактировано прямо в таблице — для живой синхронизации открытой
    /// панели «Страница записи» (MainWindow обновит ее, если это та же запись).</summary>
    public event EventHandler<int>? RecordValueEdited;

    /// <summary>Состав/имена полей коллекции изменились (добавление/правка/дубль/удаление свойства) —
    /// открытая панель «Страница записи» должна перестроить список свойств.</summary>
    public event EventHandler? FieldsChanged;

    private void NotifyFieldsChanged() { Touch(); FieldsChanged?.Invoke(this, EventArgs.Empty); }

    /// <summary>
    /// Момент, на который показанное соответствует базе (<see cref="ChangeBus.Now"/>). Ставится
    /// при каждом чтении коллекции и после каждой своей правки, уже отраженной на месте. Главное
    /// окно по своим коммитам (панель записи, календарь, задачи, расширения) перечитывает
    /// таблицу, только если коммит новее этой отметки, — своя правка лишней перезагрузки не дает.
    /// </summary>
    public long DataStamp { get; private set; }

    private void Touch() => DataStamp = ChangeBus.Now();

    /// <summary>Текущая открытая коллекция (для MainWindow при открытии PageView).</summary>
    public int? CurrentCollectionId => _currentCollectionId;

    /// <summary>Синхронизирует визуальное состояние toggle-кнопки записи в навбаре.</summary>
    public void SetRecordPanelOpen(bool isOpen)
    {
        NavbarConstructor.SetRecordPanelOpen(isOpen);
        ListViewCtrl.SetCurrentRecord(_openRecord, isOpen);
    }

    // Запись на странице справа: «Список» и «Карточки» подсвечивают ее, пока страница открыта.
    private int? _openRecord;

    /// <summary>На странице справа открыта запись этой базы (null — чужой базы или никакая).</summary>
    public void MarkOpenRecord(ConstructorRepository? repository, int? recordId)
    {
        _openRecord = ReferenceEquals(repository, _repository) ? recordId : null;
        ListViewCtrl.SetCurrentRecord(_openRecord, recordId is not null);
    }

    public ConstructorControllerView() { InitializeComponent(); }

    public ConstructorControllerView(ConstructorRepository repository)
    {
        InitializeComponent();
        Initialize(repository);
    }

    public void Initialize(ConstructorRepository repository)
    {
        _repository = repository;

        // Переключатель вида остается в верхнем навбаре.
        NavbarConstructor.ViewChanged += (_, mode) => SwitchView(mode);
        NavbarConstructor.ViewPropertiesRequested += (_, anchor) => ListViewCtrl.ShowPropertyPicker(anchor);

        // Переименование коллекции прямо из заголовка навбара.
        NavbarConstructor.TitleEdited += (_, newName) => RenameCurrentCollection(newName);

        // Toggle правой панели записи в навбаре — пробрасываем в MainWindow.
        NavbarConstructor.RecordPanelToggled += (_, isOpen) => RecordPanelToggled?.Invoke(this, isOpen);

        // Высота строк и ширина столбцов переключаются из контекстных меню таблицы
        // (записи и заголовка колонки соответственно).

        // CRUD для записей — через контекстные меню в TableView/ListView.
        TableViewCtrl.RecordClicked             += (_, rid)  => OpenPage(rid);
        TableViewCtrl.CrossDbRecordRequested    += (_, t)    => CrossDbRecordPageRequested?.Invoke(this, t);
        TableViewCtrl.RecordValueEdited += (_, rid) =>
        {
            Touch();
            if (RecordsShown) ListViewCtrl.RefreshValues();
            RecordValueEdited?.Invoke(this, rid);
        };
        TableViewCtrl.ViewDataWritten += (source, collection) =>
        {
            if (!StillOn(source, collection)) return;
            ++_viewRevision;
            if (RecordsShown) ListViewCtrl.Refresh();
        };
        TableViewCtrl.ColumnOrderChanged += NotifyFieldsChanged;
        TableViewCtrl.AutoFileRefreshRequested += RefreshAutoFileFromMenu;
        ListViewCtrl.RecordsWritten += (source, collection) =>
        {
            if (!StillOn(source, collection)) return;
            ++_viewRevision;
            if (TableViewCtrl.IsVisible) TableViewCtrl.ReloadRows();
        };
        TableViewCtrl.RecordCreateRequested     += (_, e)    => _ = CreateAndOpen(e.Open, e.AfterId);
        TableViewCtrl.RecordsDeleteRequested    += (_, ids)  => _ = DeleteRecordsWithConfirm(ids);
        TableViewCtrl.RecordDuplicateRequested  += (_, ids)  => _ = DuplicateRecords(ids);
        TableViewCtrl.RecordRelocateRequested   += (_, ids)  => _ = RelocateRecords(ids);
        TableViewCtrl.TableStructureChanged     += (_, _)    =>
        {
            ++_viewRevision;
            if (RecordsShown) ListViewCtrl.Refresh(null);
            NotifyFieldsChanged();
            CollectionsChanged?.Invoke(this, EventArgs.Empty);
        };

        // «Список» и «Карточки» работают с записями так же, как таблица: те же команды и окна.
        ListViewCtrl.RecordClicked              += (_, rid) => OpenPage(rid);
        ListViewCtrl.RecordCreateRequested      += (_, e)   => _ = CreateAndOpen(e.Open, e.AfterId);
        ListViewCtrl.RecordsDeleteRequested     += (_, ids) => _ = DeleteRecordsWithConfirm(ids);
        ListViewCtrl.RecordDuplicateRequested   += (_, ids) => _ = DuplicateRecords(ids);
        ListViewCtrl.RecordRelocateRequested    += (_, ids) => _ = RelocateRecords(ids);
        ListViewCtrl.RecordDisplayRequested     += (_, _)   => _ = OpenRecordDisplayDialog();

        // CRUD для свойств — через контекстное меню заголовков колонок.
        TableViewCtrl.PropertyCreateRequested    += (_, _)   => _ = OpenPropertyDialog(null);
        TableViewCtrl.PropertyCreateAfterRequested += (_, key) => _ = CreatePropertyAfter(key);
        TableViewCtrl.PropertyEditRequested      += (_, fid) => _ = OpenPropertyDialog(fid);
        TableViewCtrl.PropertyDuplicateRequested += (_, fids) => _ = DuplicateProperties(fids);
        TableViewCtrl.PropertiesDeleteRequested  += (_, ids) => _ = DeletePropertiesWithConfirm(ids);
        TableViewCtrl.SystemFieldRenameRequested += (_, key) => _ = RenameSystemField(key);
        TableViewCtrl.ColumnDisplayRequested     += (_, _)   => _ = OpenDisplayDialog();
        TableViewCtrl.RecordDisplayRequested     += (_, _)   => _ = OpenRecordDisplayDialog();

        // Навигация по записям из нижней панели — у показанного вида. Таблица, список и карточки
        // прокручиваются непрерывно, поэтому «‹›» двигают окно ровно на экран, а «‹‹››» ставят его
        // к краю; индикатор («10 – 50 из 125 437») вид отдает сам, когда окно съехало.
        FooterConstructor.FirstRowClicked += (_, _) => { if (RecordsShown) ListViewCtrl.ScrollToStart();     else TableViewCtrl.ScrollRowsToStart(); };
        FooterConstructor.PrevPageClicked += (_, _) => { if (RecordsShown) ListViewCtrl.ScrollPageBack();    else TableViewCtrl.ScrollRowsPageBack(); };
        FooterConstructor.NextPageClicked += (_, _) => { if (RecordsShown) ListViewCtrl.ScrollPageForward(); else TableViewCtrl.ScrollRowsPageForward(); };
        FooterConstructor.LastRowClicked  += (_, _) => { if (RecordsShown) ListViewCtrl.ScrollToEnd();       else TableViewCtrl.ScrollRowsToEnd(); };
        TableViewCtrl.VisibleRangeChanged += (_, range) => { if (!RecordsShown) FooterConstructor.SetRange(range); };
        ListViewCtrl.VisibleRangeChanged  += (_, range) => { if (RecordsShown) FooterConstructor.SetRange(range); };
        TableViewCtrl.CellSelectionChanged += (_, label) => { if (!RecordsShown) FooterConstructor.SetSelection(label); };

        TableViewCtrl.DatabaseId  = () => CurrentDbId;

        // Стартовое состояние: коллекция не выбрана — заголовок-плейсхолдер и подсказка.
        NavbarConstructor.SetTitle("");
        SetEmptyState(true);
    }

    // Пустое состояние (коллекция не выбрана): подсказка по центру, скрыты контролы
    // навбара (вид/запись) и нижняя панель — показывать навигацию по несуществующей
    // таблице не над чем.
    private void SetEmptyState(bool empty)
    {
        EmptyStateHint.IsVisible    = empty;
        FooterConstructor.IsVisible = !empty;
        NavbarConstructor.ShowCollectionControls(!empty);

        // Скрываем таблицу/список, чтобы пустая шапка таблицы не висела серой полосой
        // под навбаром. При выборе коллекции SwitchView вернет нужную видимость.
        if (empty)
        {
            TableViewCtrl.IsVisible = false;
            ListViewCtrl.IsVisible  = false;
        }
        else NavbarConstructor.ShowViewProperties(NavbarConstructor.CurrentViewMode);
    }

    // Набор смонтированных БД для окна «Расположение» записи (выбор целевой БД/коллекции и
    // перенос между БД). Вызывается из MainWindow при старте и после монтирования/размонтирования.
    public void SetDatabases(IReadOnlyList<DatabaseManager> databases)
    {
        _dbs.Clear();
        foreach (var d in databases)
            _dbs.Add(new DbOption(d.DbId, string.IsNullOrWhiteSpace(d.Name) ? "База данных" : d.Name, d.Constructor));
    }

    private ConstructorRepository? RepoFor(int dbId) => _dbs.FirstOrDefault(d => d.Id == dbId)?.Repo;

    // На экране «Список» или «Карточки», а не таблица.
    private bool RecordsShown => ListViewCtrl.IsVisible;

    // БД текущей открытой коллекции — по ссылке на активный репозиторий (его экземпляр стабилен).
    private int CurrentDbId =>
        _dbs.FirstOrDefault(d => ReferenceEquals(d.Repo, _repository))?.Id ?? (_dbs.Count > 0 ? _dbs[0].Id : 0);

    // Открыть коллекцию из конкретной БД: перенацеливаем модуль на ее репозиторий.
    // В основной области одновременно открыта одна коллекция, поэтому достаточно
    // держать активным один репозиторий (мульти-маунт живет в сайдбаре).
    /// <param name="name">Название коллекции, если его уже знает вызывающий (дерево сайдбара):
    /// тогда заголовок стоит сразу, пока коллекция читается в фоне.</param>
    public void OpenFrom(ConstructorRepository repository, int collectionId, string? name = null) =>
        _ = OpenAsync(repository, collectionId, name, opening: true);

    // Открытие по клику в сайдбаре: данные коллекции читаются в фоне одним снимком, UI-поток
    // только строит таблицу. На медленной сетевой папке прежний синхронный путь замораживал окно
    // на секунды («Интерфейс не отвечал 6,7 с — выполнялось: открытие коллекции»). Пока снимок
    // читается, человек может кликнуть другую коллекцию — устаревший результат отбрасывается по
    // счетчику поколений. Сетевой сбой не повторяем синхронным запросом с UI.
    private int _openGeneration;
    private CancellationTokenSource? _opening;

    private async Task OpenAsync(ConstructorRepository repository, int collectionId, string? name = null, bool opening = false)
    {
        // Перечитывание открытой коллекции: на экране уже есть ее строки и название.
        var reload = !opening && StillOn(repository, collectionId);
        ++_switchGeneration;
        if (!reload) NavbarConstructor.SetViewMode(AppSettings.LoadConstructorView());
        // Старые строки нельзя редактировать через уже переключенный репозиторий: их убираем, но
        // раздел не гаснет до подсказки «Выберите коллекцию» — сразу стоит новая коллекция.
        if (!reload) ShowOpening(repository, collectionId, name);
        if (!reload && !RecordsShown)
            OpeningTimer.StartTable($"{SmartBase.Utils.DbErrors.Display(repository.DbPath)}, коллекция {collectionId}");
        var gen = ++_openGeneration;
        _opening?.Cancel();
        using var request = _opening = new CancellationTokenSource();
        _repository = repository;

        // Список и карточки сами читают первую страницу. Им не нужны ширины, высоты,
        // оформление таблицы и оценка числа строк. Проверка доступа и существования остается.
        var openingRecords = !reload && RecordsShown;
        var revision = _viewRevision;
        var external = _externalRevision;
        DbCollection? header = null;
        CollectionOpenSnapshot? snapshot = null;
        var denied = false;
        using (SmartBase.Logging.Diag.Measure("чтение коллекции", SmartBase.Logging.Diag.UiOpen,
                                              $"{SmartBase.Utils.DbErrors.Display(repository.DbPath)}, коллекция {collectionId}"))
        {
            // Таблица не ждет COUNT: число записей сетка уточнит в фоне после первого кадра
            // (drawn-grid.md, этап 1).
            try
            {
                if (openingRecords)
                    header = await repository.StructureReadAsync(reader =>
                    {
                        reader.Permissions?.Demand(PermAction.ViewCollection, collectionId);
                        return reader.GetCollection(collectionId);
                    }, request.Token);
                else snapshot = await repository.ReadOpenSnapshotAsync(collectionId, deferCount: true, request.Token);
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                denied = ex is PermissionDeniedException;
                if (gen == _openGeneration && ReferenceEquals(_repository, repository))
                {
                    DbErrors.HandleRead(ex, repository.DbPath);
                    if (!denied && Logging.Diag.Throttle("collection-open:" + repository.DbPath, TimeSpan.FromSeconds(10)))
                        DbErrors.Notify?.Invoke(reload
                            ? "База занята или недоступна. Показаны прежние данные коллекции."
                            : "Не удалось открыть коллекцию: база занята или недоступна. Откройте ее еще раз.");
                }
            }
            finally { if (ReferenceEquals(request, _opening)) _opening = null; }
        }

        if (gen != _openGeneration || !ReferenceEquals(_repository, repository)) return;
        if (!repository.CanView(collectionId)) { OpeningTimer.CancelTable(); ClearView(); return; }
        if (openingRecords && header is not null)
        {
            Touch();
            _currentCollectionId = collectionId;
            NavbarConstructor.SetTitle(header.Name);
            // Другой вид прочитает свое сам, уже после обновлений. Первую страницу списка ShowOpening
            // начал читать до заголовка: ее догоняет обновление, пришедшее за это время.
            if (NavbarConstructor.CurrentViewMode != ListViewCtrl.Mode)
                SwitchView(NavbarConstructor.CurrentViewMode);
            else
            {
                TryRevealFoundRecord();
                CatchUpRows(external);
            }
            return;
        }
        if (snapshot is null)
        {
            OpeningTimer.CancelTable();
            // Занятая база — не повод закрывать открытую коллекцию. Пропавшую закроет
            // отключение базы (DetachDatabase), отозванный доступ убирает строки сразу.
            if (!reload || denied) ClearView();
            return;
        }
        if (revision != _viewRevision && reload)
        {
            Refresh();
            return;
        }
        SelectCollection(collectionId, snapshot, reload);
        CatchUpRows(external);
    }

    /// <summary>Показать в таблице свойство, найденное поиском по данным: заголовок его колонки
    /// подсвечивается, когда коллекция откроется. В «Списке» и «Карточках» колонок нет.</summary>
    public void RevealField(ConstructorRepository repository, int collectionId, int fieldId) =>
        TableViewCtrl.FlashColumnWhenOpen(repository, collectionId, fieldId);

    public void SelectCollection(int collectionId)
    {
        if (_repository is { } source) _ = OpenAsync(source, collectionId);
    }

    // Запись, найденная поиском по данным: выделяется в виде коллекции, когда та откроется.
    private (ConstructorRepository Repository, int CollectionId, int RecordId, Action? Hidden, DateTime Until)? _foundRecord;

    /// <summary>Показать запись, найденную поиском по данным, в виде ее коллекции: выделена, как
    /// щелчком, и на экране. Заказывается до открытия коллекции (<see cref="OpenFrom"/>): вид
    /// выделит запись, когда покажет коллекцию. <paramref name="hidden"/> — записи в виде не
    /// видно: ее скрывает отбор таблицы или «Отображение».</summary>
    public void RevealRecord(ConstructorRepository repository, int collectionId, int recordId, Action? hidden = null) =>
        _foundRecord = (repository, collectionId, recordId, hidden, DateTime.UtcNow.AddSeconds(10));

    private void TryRevealFoundRecord()
    {
        if (_foundRecord is not { } found) return;
        if (DateTime.UtcNow > found.Until) { _foundRecord = null; return; }
        if (!ReferenceEquals(found.Repository, _repository) || found.CollectionId != _currentCollectionId) return;
        _foundRecord = null;
        if (RecordsShown) ListViewCtrl.ShowRecord(found.RecordId, found.Hidden);
        else TableViewCtrl.ShowRecord(found.RecordId, found.Hidden);
    }

    // Новая коллекция открывается сразу: название (из дерева) в заголовке, вид на месте, а пока
    // коллекция читается в фоне, в его строках, рядах или карточках стоит «Загрузка…». Таблица
    // строит столбцы по снимку коллекции — до него она пуста, а «Список» и «Карточки» читают
    // коллекцию сами и показывают строки «Загрузка…» с первого кадра.
    private void ShowOpening(ConstructorRepository repository, int collectionId, string? name)
    {
        if (_currentCollectionId.HasValue) ClearRecords();
        else ListViewCtrl.Clear();   // предыдущая коллекция еще могла открываться
        NavbarConstructor.SetTitle(name ?? "");
        SetEmptyState(false);
        var mode = NavbarConstructor.CurrentViewMode;
        var records = mode is CollectionViewLayout.List or CollectionViewLayout.Cards;
        TableViewCtrl.IsVisible = !records;
        ListViewCtrl.IsVisible  = records;
        NavbarConstructor.ShowViewProperties(mode);
        FooterConstructor.SetRange(TableViewportRange.Empty);
        FooterConstructor.SetSelection(null);
        if (records) ListViewCtrl.Load(repository, collectionId, mode: mode);
    }

    private void SelectCollection(int collectionId, CollectionOpenSnapshot snapshot, bool reload = false)
    {
        var col = snapshot.Collection;
        if (col is null)
        {
            // Коллекция отсутствует (например, удалена) — очищаем view.
            ClearView();
            return;
        }

        Touch();
        _currentCollectionId = collectionId;
        NavbarConstructor.SetTitle(col.Name);
        SetEmptyState(false);

        // При входе вид уже выбран из настроек. Не переопределяем его старой настройкой
        // размеров коллекции или запоздалым снимком после ручного переключения.
        // Нижняя панель: диапазон видимых записей приедет от вида, когда он разложится
        // (VisibleRangeChanged) — до тех пор кнопки погашены. Своего счетчика записей у
        // панели нет, поэтому и CountRecords при открытии коллекции больше не считаем:
        // на большой коллекции это был заметный запрос на UI-потоке.
        if (!reload) FooterConstructor.SetRange(TableViewportRange.Empty);
        SwitchView(NavbarConstructor.CurrentViewMode, snapshot);
    }

    // БД текущей коллекции размонтирована (удалена в настройках): переключаемся на
    // запасной репозиторий и очищаем вид, чтобы не держать ссылку на закрытый контекст.
    public void DetachDatabase(ConstructorRepository fallback)
    {
        _repository = fallback;
        ClearView();
    }

    public void Refresh()
    {
        if (_currentCollectionId.HasValue)
            SelectCollection(_currentCollectionId.Value);
    }

    /// <summary>Пользователь сейчас редактирует ячейку таблицы — фоновая синхронизация
    /// чужих правок (ChangePoller) откладывает обновление, чтобы не затирать ввод.</summary>
    public bool IsCellEditing => TableViewCtrl.IsVisible && TableViewCtrl.IsCellEditing;

    /// <summary>Закрыть открытую правку ячейки с записью значения (закрытие окна, уход в фон).</summary>
    public void CommitCellEdit() => TableViewCtrl.CommitCellEdit();

    /// <summary>Чужие правки записей из другой копии приложения (мультипользовательская
    /// синхронизация): обновить строки открытой коллекции на месте — без пересборки
    /// колонок и мелькания (число записей могло измениться → структурный путь).</summary>
    public void RefreshRowsRemote() => RefreshRows(structural: true, external: true);

    /// <summary>Показана таблица, и обновление строк пересчитает весь ее список (отбор, сортировка).</summary>
    public bool RowsReloadAll => _currentCollectionId is not null && TableViewCtrl.IsVisible && TableViewCtrl.ReloadsAllRows;

    // Легкое обновление при изменении ТОЛЬКО строк (создание/удаление/дубль/сдвиг записей,
    // видимость записей): в таблице пересобираем только строки (ReloadRows) — набор колонок
    // не трогаем, поэтому при 1000 свойств нет «моргания» и тяжелой пересборки. Для режима
    // «Список» (без множества колонок) — пока полный путь Refresh.
    // structural=true — изменилось ЧИСЛО записей (создание/удаление/дубль): строки обновляем на месте
    // без пересоздания списка и мелькания «Загрузка…» (ReloadRowsStructural). false — изменилась
    // ВИДИМОСТЬ записей (окно «Отображение»): набор фильтра по скрытым другой → нужен полный ReloadRows.
    // countDelta — на сколько изменилось число записей (своя операция его знает); null — неизвестно.
    // counted — TableViewCtrl.CountVersion до записи: пока она шла в фоне, мог прийти новый счет.
    // external — обновление по команде снаружи (RefreshRowsRemote): чужие правки, другие разделы,
    // проход автосвязей. Оно отмечается и пока коллекция только открывается: показанный снимок его
    // догонит (CatchUpRows).
    private void RefreshRows(bool structural = false, int? countDelta = null, int? counted = null,
                             bool external = false)
    {
        if (external) ++_externalRevision;
        if (_currentCollectionId is null || _repository is null) return;
        Touch();

        if (!external) ++_viewRevision;
        // Число записей нижней панели больше не нужно (счетчика нет) — его пересчет
        // отсюда убран; индикатор диапазона вид обновит сам, когда разложит записи.
        if (TableViewCtrl.IsVisible)
        {
            if (structural) TableViewCtrl.ReloadRowsStructural(countDelta, counted);
            else            TableViewCtrl.ReloadRows();
        }
        // «Список» и «Карточки» перечитывают окно на месте: прокрутка и выделение остаются,
        // ничего не мелькает. Сменилась видимость записей — число записей считается заново.
        else if (RecordsShown) ListViewCtrl.Refresh(structural ? countDelta : null);
    }

    // Выделение записей — у показанного вида.
    private void SelectRecords(IReadOnlyList<int> ids)
    {
        if (TableViewCtrl.IsVisible) TableViewCtrl.SelectRecords(ids);
        else if (RecordsShown) ListViewCtrl.Select(ids);
    }

    private void ClearRecordSelection()
    {
        TableViewCtrl.ClearRecordSelection();
        ListViewCtrl.ClearSelection();
    }

    // Точечное обновление ОДНОЙ строки после правки записи в правой панели (имя/описание/значения):
    // перечитываем только ее данные и заполняем строку на месте. Прежде правка дергала полный
    // Refresh (пересборка всей таблицы) — на больших коллекциях с множеством колонок это «вешало» UI.
    // Число записей не меняется. Список и карточки перечитывают значения видимого окна.
    public void RefreshRecordRow(int recordId)
    {
        if (_currentCollectionId is null || _repository is null) return;
        Touch();
        if (TableViewCtrl.IsVisible) TableViewCtrl.RefreshRecordRow(recordId);
        else if (RecordsShown)       ListViewCtrl.RefreshValues();
    }

    internal void CheckAccess(ConstructorRepository repo)
    {
        if (!ReferenceEquals(repo, _repository) || _currentCollectionId is not int id) return;
        if (!repo.CanView(id)) ClearView();
        else if (repo.Permissions?.Can(PermAction.EditRecord, id) == false) TableViewCtrl.CancelRevokedEdit();
    }

    private void ClearView()
    {
        ++_openGeneration;
        _opening?.Cancel();
        NavbarConstructor.SetTitle("");
        ClearRecords();
        SetEmptyState(true);
    }

    // Убрать записи прежней коллекции: строки, страницу записи справа и диапазон нижней панели.
    private void ClearRecords()
    {
        _currentCollectionId = null;
        TableViewCtrl.Clear();
        ListViewCtrl.Clear();
        FooterConstructor.SetRange(TableViewportRange.Empty);
        RecordPageClosed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// «Отображаемые виды» конструктора сменились: переключатель пересобирается сразу. Скрыли
    /// открытый вид — коллекция переходит на вид по умолчанию (навбар поднимает ViewChanged).
    /// </summary>
    public void ApplyViewVisibility() => NavbarConstructor.ApplyViewVisibility();

    // Смена вида — сразу: вид на экране в том же кадре, данные подставляются по мере чтения.
    // «Список» и «Карточки» читают коллекцию сами в фоне (строки «Загрузка…» стоят на местах с
    // первого кадра); число записей и выделение берут у прежнего вида. Таблице нужен снимок
    // коллекции для столбцов: пока он читается, на экране ее прежние строки этой коллекции, если
    // она уже была открыта, и снимок их перечитывает на месте.
    private async void SwitchView(string mode, CollectionOpenSnapshot? snapshot = null)
    {
        // Коллекция не открыта — показывать нечего: таблицу и список прячет пустое состояние
        // (SetEmptyState), а вид поставит открытие коллекции. Сюда так попадает скрытие вида,
        // открытого у прошлой коллекции.
        if (_currentCollectionId is not int collection || _repository is not { } source) return;

        var records = mode is CollectionViewLayout.List or CollectionViewLayout.Cards;
        var generation = ++_switchGeneration;
        var wasRecords = RecordsShown;
        if (records && !wasRecords) TableViewCtrl.CommitCellEdit();
        var selection = wasRecords ? ListViewCtrl.SelectedRecordIds.ToList() : TableViewCtrl.SelectedRecordIds();
        var known = wasRecords ? ListViewCtrl.KnownCount : TableViewCtrl.VisibleRowRange().Total;
        TableViewCtrl.IsVisible = !records;
        ListViewCtrl.IsVisible  = records;
        NavbarConstructor.ShowViewProperties(mode);
        if (records != wasRecords)
        {
            // Диапазон прежнего вида врал бы про видимые записи: ставим диапазон нового вида, а
            // свежий он отдаст сам первым же проходом разметки. Выделение ячеек — у таблицы, в
            // «Списке» и «Карточках» его нет.
            FooterConstructor.SetRange(records ? ListViewCtrl.Range : TableViewCtrl.VisibleRowRange());
            FooterConstructor.SetSelection(null);
        }

        if (records)
        {
            var grid = TableViewCtrl.RecordsGrid;
            var counting = !wasRecords && snapshot is null ? grid.PendingCount(source, collection) : null;
            ListViewCtrl.Load(source, collection, snapshot, mode, countHint: known > 0 ? known : null,
                              tableCount: counting is null ? null : (grid.HasHiddenRecords, counting));
            if (!wasRecords && selection.Count > 0) ListViewCtrl.Select(selection);
            TryRevealFoundRecord();
            return;
        }

        // Снимок читается здесь — обновления снаружи за время чтения он может не застать.
        long? external = snapshot is null ? _externalRevision : null;
        if (snapshot is null)
        {
            try
            {
                // Запись цвета или сдвиг могли завершиться между чтением снимка и его
                // показом. Не подменяем обновленные строки более старым снимком.
                long revision;
                do
                {
                    revision = _viewRevision;
                    snapshot = await source.ReadOpenSnapshotAsync(collection, deferCount: true);
                }
                while (revision != _viewRevision && generation == _switchGeneration && StillOn(source, collection));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (generation == _switchGeneration && StillOn(source, collection)) DbErrors.HandleRead(ex, source.DbPath);
                return;
            }
            // Пока снимок читался, человек мог сменить вид или коллекцию.
            if (generation != _switchGeneration || !StillOn(source, collection) || !TableViewCtrl.IsVisible
                || snapshot.Collection is null) return;
        }
        ListViewCtrl.Clear();
        TableViewCtrl.Load(source, collection, snapshot);
        if (external is { } before) CatchUpRows(before);
        if (wasRecords && selection.Count > 0) TableViewCtrl.SelectRecords(selection);
        TryRevealFoundRecord();
    }

    private int _switchGeneration;
    // Свои записи вида (цвет, сдвиг, колонки, записи): снимок, прочитанный до такой записи, читается
    // заново, иначе он вернул бы на экран прежние строки (OpenAsync, SwitchView).
    private long _viewRevision;
    // Обновления строк снаружи (RefreshRowsRemote). Чтение снимка они не перезапускают: правки
    // коллег приходят с каждым опросом базы, и если снимок читается дольше (сетевая папка, большая
    // коллекция), он перечитывался бы без конца, а таблица стояла бы в «Загрузке…». Показанный
    // снимок их догоняет одним обновлением строк (CatchUpRows).
    private long _externalRevision;

    private void CatchUpRows(long external)
    {
        if (external != _externalRevision) RefreshRows(structural: true, external: true);
    }

    // ── Записи ────────────────────────────────────────────────────────────────

    private void OpenPage(int recordId) =>
        RecordPageRequested?.Invoke(this, recordId);

    // open=false — создать запись, не открывая правую панель (нажатие «+» в таблице).
    // open=true  — создать и открыть деталь (контекстное «Создать запись»).
    // afterRecordId != null — создать сразу после этой записи (меню строки); иначе в конце.
    private async Task CreateAndOpen(bool open = true, int? afterRecordId = null)
    {
        if (_currentCollectionId is null || _repository is null) return;

        // Создание в середине (меню строки) — сохраняем вертикальную позицию, чтобы
        // таблицу не откидывало вниз. Снимаем offset ДО пересборки.
        var keepVertical = afterRecordId is not null && TableViewCtrl.IsVisible
            ? TableViewCtrl.CurrentVerticalOffset()
            : (double?)null;

        var newRecord = new DbRecord
        {
            CollectionId = _currentCollectionId.Value,
            Title        = "Без названия",
        };

        // Вставку делаем в ФОНЕ (изолированное подключение) — синхронная вставка-плюс-RefreshStructural
        // в одном кадре UI заставляла грид моргать при добавлении одной строки. Фоновый путь + await
        // (как у удаления/дубля нескольких) дает гриду чистый кадр → без мерцания.
        var source = _repository;
        var counted = TableViewCtrl.CountVersion;
        DbRecord rec;
        try { rec = await Task.Run(() => source.AddRecordIsolated(newRecord, afterRecordId)); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { ReportCommand(source, ex); return; }
        if (!StillOn(source, newRecord.CollectionId)) return;

        // «Список» и «Карточки»: новая запись встает на место «Новой записи» без перечитывания всего
        // вида — ничего не мелькает и не прыгает.
        if (RecordsShown && rec.Id is { } added)
        {
            Touch();
            ListViewCtrl.RecordAdded(added, afterRecordId);
        }
        else RefreshRows(structural: true, countDelta: rec.Id.HasValue ? 1 : 0, counted: counted);
        // CollectionsChanged НЕ зовем: новая пустая запись не меняет ни список коллекций/групп в
        // сайдбарах, ни события календаря (даты еще нет). Прежний кросс-БД рефреш на каждое создание
        // давал заметную задержку (~1 с) на мультибазе. Появится дата — ее правка обновит календарь сама.

        if (rec.Id.HasValue)
        {
            if (keepVertical is { } off)
            {
                // Создание в середине — остаемся на месте (новая запись появляется
                // прямо под строкой-инициатором, в зоне видимости).
                if (TableViewCtrl.IsVisible)
                    TableViewCtrl.RestoreVerticalOffset(off);
            }
            else if (TableViewCtrl.IsVisible)
            {
                // Создание в конце — прокручиваем к новой записи, чтобы кнопка «+»
                // (add-row) осталась в видимой зоне при серии создания.
                TableViewCtrl.ScrollToRecord(rec.Id.Value);
            }

            // Выделяем голубым ТОЛЬКО созданную запись (после Reset грид иначе оставляет
            // съехавшее/лишнее выделение по старым индексам).
            if (TableViewCtrl.IsVisible)
                TableViewCtrl.SelectRecords([rec.Id.Value]);

            if (open)
                RecordPageRequested?.Invoke(this, rec.Id.Value);
        }
    }

    // Удаление и перенос записей ждут фоновую проверку ссылок и вопрос. За это время человек мог
    // открыть другую коллекцию или нажать Delete еще раз: действие относится к той коллекции, где
    // выделены записи, в чужую не уходит и не запускается дважды.
    private bool _recordOpInFlight;

    private bool StillOn(ConstructorRepository repo, int? collectionId) =>
        ReferenceEquals(repo, _repository) && collectionId == _currentCollectionId;

    // Пакетное удаление записей (мультивыделение в таблице) с подтверждением — аналог
    // DeletePropertiesWithConfirm для свойств. Сохраняем вертикальную позицию, чтобы при
    // тысячах записей таблицу не откидывало в начало.
    private async Task DeleteRecordsWithConfirm(IReadOnlyList<int> recordIds)
    {
        if (_repository is not { } repo || _recordOpInFlight) return;
        _recordOpInFlight = true;
        try { await DeleteRecordsCore(repo, _currentCollectionId, recordIds); }
        finally { _recordOpInFlight = false; }
    }

    private async Task DeleteRecordsCore(ConstructorRepository repo, int? collectionId, IReadOnlyList<int> recordIds)
    {
        if (VisualRoot is not Avalonia.Controls.Window win) return;

        var ids = recordIds.Distinct().ToList();
        if (ids.Count == 0) return;

        // Предупреждаем, что удаление оборвет ВХОДЯЩИЕ связи на эти записи (внутрибазовые + межбазовые
        // из открытых баз), и называем их. Связь с запретом удаления не дает удалить вовсе.
        // Best-effort: связи из закрытых баз чистятся лениво.
        var check = await RelationDeleteImpact.CheckRecordsAsync(repo, ids);
        if (!StillOn(repo, collectionId)) return;
        if (check.Blocked is { } blocked) { await ConfirmDialog.Info(blocked).ShowDialog(win); return; }
        var linkWarn = check.Warning(ids.Count == 1 ? "нее" : "них");
        // Рутинный вопрос снимает настройка «Спрашивать подтверждение при удалении», а вот
        // предупреждение об обрыве связей она НЕ снимает: это про потерю чужих данных, о
        // которой из самого действия не догадаться.
        if (ConstructorSettings.ConfirmDelete || linkWarn.Length > 0)
        {
            var dlg = new ConfirmDialog($"Вы удаляете {ids.Count} {RecordsPlural(ids.Count)}.{linkWarn} Подтвердить?");
            if (await dlg.ShowDialog<bool>(win) != true || !StillOn(repo, collectionId)) return;
        }

        var keepVertical = TableViewCtrl.IsVisible ? TableViewCtrl.CurrentVerticalOffset() : (double?)null;

        // Bulk-удаление мимо EF (один каскадный DELETE пакетами) в фоне на изолированном подключении —
        // прежний цикл DeleteRecord с SaveChanges на каждую запись вешал UI на 1000+ строк. Индикатор
        // (RunBulkOp) появляется отложенно: мелкое удаление проходит без окна.
        var many = ids.Count > 1;
        var counted = TableViewCtrl.CountVersion;
        var deleted = await RunBulkOp(many ? "Удаление записей" : "Удаление записи",
            (p, setPhase) =>
            {
                setPhase(many ? "Удаление записей" : "Удаление записи");
                repo.DeleteRecordsIsolated(ids, new IntProgress(done => p.Report((done, ids.Count))));
                p.Report((ids.Count, ids.Count));   // финал → «Сохранение…»
            });
        // Отказ (связь с запретом, поставленная, пока шел вопрос, занятость базы) — записи на месте:
        // счетчик не уменьшаем и выделение не снимаем.
        if (!StillOn(repo, collectionId)) return;
        if (!deleted) { RefreshRows(structural: true); return; }

        RefreshRows(structural: true, countDelta: -ids.Count, counted: counted);
        ClearRecordSelection();   // удаленные строки не должны оставаться «подсвеченными»
        CollectionsChanged?.Invoke(this, EventArgs.Empty);
        RecordPageClosed?.Invoke(this, EventArgs.Empty);

        if (keepVertical is { } off && TableViewCtrl.IsVisible)
            TableViewCtrl.RestoreVerticalOffset(off);
    }

    // Дубль выбранных записей. Одна запись (меню строки) — копия сразу после исходной (как было),
    // мгновенно. Несколько — bulk-SQL в фоне с индикатором (как удаление), копии встают сразу после
    // нижней выделенной записи; иначе по-записный DuplicateRecord с SaveChanges на каждую вешал бы UI.
    private async Task DuplicateRecords(IReadOnlyList<int> recordIds)
    {
        if (_repository is null || _currentCollectionId is null) return;
        var ids = recordIds.Distinct().ToList();
        if (ids.Count == 0) return;

        var keepVertical = TableViewCtrl.IsVisible ? TableViewCtrl.CurrentVerticalOffset() : (double?)null;

        var source = _repository;
        var colId = _currentCollectionId.Value;
        var newIds = new List<int>();
        var counted = TableViewCtrl.CountVersion;
        if (!await RunBulkOp("Дублирование записей", (p, _) =>
        {
            if (ids.Count == 1)
            {
                if (source.DuplicateRecordIsolated(ids[0]).Id is { } cid) newIds.Add(cid);
            }
            else newIds = source.DuplicateRecordsIsolated(colId, ids,
                new IntProgress(done => p.Report((done, ids.Count))));
        }) || !StillOn(source, colId)) return;

        RefreshRows(structural: true, countDelta: newIds.Count, counted: counted);
        CollectionsChanged?.Invoke(this, EventArgs.Empty);

        if (keepVertical is { } off && TableViewCtrl.IsVisible)
            TableViewCtrl.RestoreVerticalOffset(off);

        // Выделяем голубым КОПИИ (а не исходники, которые оставались выделены раньше).
        SelectRecords(newIds);
    }

    // «Расположение»: перенос выбранных записей в другую коллекцию/БД. Окно (как у коллекций в
    // сайдбаре) выбирает целевую БД и коллекцию + «Перенести все свойства». Значения переносятся
    // грамотно (по имени поля, с приведением типов; см. ConstructorRepository.MoveRecordsToCollectionIsolated).
    // Перенос идет на изолированных подключениях в фоне (мелкий объем — без окна прогресса), как
    // дубль/удаление. Запись исчезает из исходной коллекции (move = copy + delete).
    private async Task RelocateRecords(IReadOnlyList<int> recordIds)
    {
        if (_repository is not { } repo || _currentCollectionId is not int sourceCollectionId
            || _dbs.Count == 0 || _recordOpInFlight) return;
        _recordOpInFlight = true;
        try { await RelocateRecordsCore(repo, sourceCollectionId, recordIds); }
        finally { _recordOpInFlight = false; }
    }

    private async Task RelocateRecordsCore(ConstructorRepository repo, int sourceCollectionId, IReadOnlyList<int> recordIds)
    {
        if (VisualRoot is not Avalonia.Controls.Window win) return;

        var ids = recordIds.Distinct().ToList();
        if (ids.Count == 0) return;
        var sourceDbId = CurrentDbId;

        var dlg = new RecordLocationDialog(_dbs, sourceDbId, sourceCollectionId);
        var res = await dlg.ShowDialog<RecordLocationResult?>(win);
        if (res is null || RepoFor(res.DbId) is not { } targetRepo || !StillOn(repo, sourceCollectionId)) return;

        // Та же коллекция — переносить некуда (no-op).
        if (res.DbId == sourceDbId && res.CollectionId == sourceCollectionId) return;

        // Все потери — в ОДНО окно: два-три подтверждения подряд просто «прокликивают».
        var warnings = new List<string>();

        // Свойства без пары в целевой коллекции значения не переносят, а несовместимое одноименное
        // поле-связь теряет связи — раньше и то и другое происходило МОЛЧА. Считается по схеме
        // (два списка полей), поэтому дешево независимо от числа переносимых записей.
        var sourceLinkId = repo.MountedBaseId;
        var targetLinkId = targetRepo.MountedBaseId;
        List<string> dropped, linksDropped;
        try
        {
            (dropped, linksDropped) = await repo.StructureReadAsync(r =>
            {
                var target = ReferenceEquals(repo, targetRepo) ? r : RelationDbResolver.RepoFor(targetLinkId);
                if (target is null) throw new InvalidOperationException("Целевая база недоступна.");
                return target.FieldsLostOnMove(r, sourceCollectionId, res.CollectionId,
                    res.CreateMissingFields, sourceLinkId, targetLinkId);
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { DbErrors.HandleAction(ex, repo.DbPath, reading: true); return; }
        if (!StillOn(repo, sourceCollectionId) || !ReferenceEquals(targetRepo, RepoFor(res.DbId))) return;
        if (dropped.Count > 0)
            warnings.Add($"• не перенесутся свойства: {NameList(dropped)}");
        if (linksDropped.Count > 0)
            warnings.Add($"• потеряются связи в полях: {NameList(linksDropped)}");

        // Перенос = копия + удаление (у записи новый id), поэтому ВХОДЯЩИЕ связи на нее обрываются
        // (за записью не следуют) — в том числе ссылки между самими переносимыми записями, а связь
        // с запретом удаления держит и перенос.
        var moveCheck = await RelationDeleteImpact.CheckRecordsAsync(repo, ids, move: true);
        if (!StillOn(repo, sourceCollectionId)) return;
        if (moveCheck.Blocked is { } blocked) { await ConfirmDialog.Info(blocked).ShowDialog(win); return; }
        if (moveCheck.References.Length > 0)
            warnings.Add($"• оборвутся ссылки на переносимые записи: {moveCheck.References}");

        if (warnings.Count > 0)
        {
            var warnDlg = new ConfirmDialog(
                "При переносе:\n" + string.Join("\n", warnings) + "\n\nПродолжить?",
                confirmText: "Перенести");
            if (await warnDlg.ShowDialog<bool>(win) != true || !StillOn(repo, sourceCollectionId)) return;
        }

        var keepVertical = TableViewCtrl.IsVisible ? TableViewCtrl.CurrentVerticalOffset() : (double?)null;

        var sourcePath = repo.DbPath;
        if (!ReferenceEquals(targetRepo, RepoFor(res.DbId))) return;
        var many = ids.Count > 1;
        var moved = await RunBulkOp(many ? "Перемещение записей" : "Перемещение записи",
            (p, setPhase) =>
            {
                setPhase(many ? "Перемещение записей" : "Перемещение записи");
                targetRepo.MoveRecordsToCollectionIsolated(sourcePath, sourceCollectionId, ids, res.CollectionId,
                    res.CreateMissingFields, sourceLinkId, targetLinkId, new IntProgress(done => p.Report((done, ids.Count))));
                p.Report((ids.Count, ids.Count));   // финал → «Сохранение…»
            });

        if (!StillOn(repo, sourceCollectionId)) return;
        RefreshRows(structural: true);
        if (!moved) return;   // отказ показан окном; записи на месте — выделение оставляем
        TableViewCtrl.ClearRecordSelection();   // перенесенные строки исчезли — снимаем подсветку
        CollectionsChanged?.Invoke(this, EventArgs.Empty);
        RecordPageClosed?.Invoke(this, EventArgs.Empty);

        if (keepVertical is { } off && TableViewCtrl.IsVisible)
            TableViewCtrl.RestoreVerticalOffset(off);
    }

    // Имена свойств для окна: первые 8 + «и еще N». Ограничение чисто визуальное (при коллекции на
    // сотню полей окно растянулось бы на экран) — на стоимость проверки не влияет.
    private static string NameList(IReadOnlyList<string> names) =>
        names.Count <= 8
            ? string.Join(", ", names)
            : string.Join(", ", names.Take(8)) + $" и еще {names.Count - 8}";

    // Русское склонение: 1 запись, 2–4 записи, 5+ записей (с учетом 11–14).
    private static string RecordsPlural(int n)
    {
        var mod100 = n % 100;
        var mod10  = n % 10;
        if (mod100 is >= 11 and <= 14) return "записей";
        return mod10 switch
        {
            1 => "запись",
            >= 2 and <= 4 => "записи",
            _ => "записей",
        };
    }

    private async void DuplicateRecord(int recordId)
    {
        if (_repository is null) return;

        // Копия встает сразу после исходной (как создание после строки) — сохраняем
        // вертикальную позицию, чтобы таблицу не откидывало.
        var keepVertical = TableViewCtrl.IsVisible ? TableViewCtrl.CurrentVerticalOffset() : (double?)null;

        var source = _repository;
        var collection = _currentCollectionId;
        var counted = TableViewCtrl.CountVersion;
        try { await Task.Run(() => source.DuplicateRecordIsolated(recordId)); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { ReportCommand(source, ex); return; }
        if (!StillOn(source, collection)) return;
        RefreshRows(structural: true, countDelta: 1, counted: counted);
        CollectionsChanged?.Invoke(this, EventArgs.Empty);

        if (keepVertical is { } off && TableViewCtrl.IsVisible)
            TableViewCtrl.RestoreVerticalOffset(off);
    }

    // ── Свойства (поля) ───────────────────────────────────────────────────────

    /// <summary>
    /// Создать новое свойство из панели записи («Добавить свойство»). Идет тем же путем,
    /// что и «+» в таблице: открывает редактор свойства, добавляет колонку в таблицу и
    /// поднимает FieldsChanged — открытая панель записи перечитывает поля и сразу показывает новое.
    /// </summary>
    public void CreatePropertyFromPanel() => _ = OpenPropertyDialog(null);

    /// <summary>Панель записи открылась, закрылась или сменила запись — перерисовать отметку строки.</summary>
    public void RedrawOpenRecord() => TableViewCtrl.RecordsGrid.Surface.InvalidateVisual();

    // «Обновить привязку» файла: пересканировать папку, пересобрать значения и перечитать строки.
    // Окно прогресса — только если долго (маленькая коллекция обновляется без мелькания).
    private async void RefreshAutoFileFromMenu(int fieldId)
    {
        if (_repository is not { } source || _currentCollectionId is not int collection) return;
        var win = VisualRoot as Window;
        bool Current() => StillOn(source, collection);
        using var cts = new CancellationTokenSource();
        ProgressDialog? dlg = null;
        var progress = new Progress<double>(f =>
        {
            if (double.IsNaN(f)) dlg?.SetSaving("Индексирование каталога…");
            else dlg?.SetProgress(f, "Поиск файлов…");
        });
        ConstructorRepository.FileAutoResolveResult result;
        try
        {
            var bg = source.ResolveAutoFileFieldAsync(fieldId, progress, cts.Token);
            if (win is not null && await Task.WhenAny(bg, Task.Delay(400)) != bg && Current())
            {
                dlg = new ProgressDialog { Title = "Привязка файлов" };
                dlg.SetSaving("Индексирование каталога…");
                // Драйвер может задержать возврат. После отмены освобождаем окно,
                // а фактический исход записи по-прежнему получаем от фоновой задачи.
                dlg.EnableCancel(() => { cts.Cancel(); dlg?.Done(); });
                var closed = dlg.ShowDialog(win);
                try { result = await bg; }
                finally
                {
                    if (!closed.IsCompleted) dlg.Done();
                    dlg = null;
                    await closed;
                }
            }
            else result = await bg;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (Current() && !DbErrors.Handle(ex, source.DbPath)) AppNotifications.Error("Не удалось обновить привязку файлов.");
            return;
        }
        if (result == ConstructorRepository.FileAutoResolveResult.Ok) FileProbe.ForgetAll();
        if (!Current()) return;
        RefreshRows();
        NotifyFieldsChanged();
        var message = ConstructorRepository.FileAutoFailureMessage(result);
        if (message.Length > 0 && win is not null)
            await ConfirmDialog.Info(message).ShowDialog(win);
    }

    private IReadOnlyList<(string Key, string Name)> CurrentColumns() =>
        RecordsShown ? ListViewCtrl.Columns : TableViewCtrl.MovableColumnsInOrder();

    // Страница записи может открыться до первого показа таблицы. Команды свойств
    // работают с данными текущей коллекции независимо от выбранного вида.
    public void AttachRecordPanel(RecordPageView panel, Func<int, bool> isOpen)
    {
        bool Current() => panel.Shown is { } shown && StillOn(shown.Repo, shown.CollectionId);

        bool CanMove(string key, bool up)
        {
            if (!Current()) return false;
            if (!RecordsShown) return TableViewCtrl.CanMoveColumn(key, up);
            var columns = ListViewCtrl.Columns;
            for (var i = 0; i < columns.Count; i++)
                if (columns[i].Key == key) return up ? i > 0 : i + 1 < columns.Count;
            return false;
        }

        async void Move(string key, bool up)
        {
            if (!CanMove(key, up) || panel.Shown is not { } shown) return;
            if (!RecordsShown)
            {
                await TableViewCtrl.MoveColumn(key, up);
                return;
            }
            // Порядок — из базы внутри записи, а не из списка: второй сдвиг, сделанный, пока список
            // перечитывает колонки после первого, иначе записал бы прежний порядок и отменил первый.
            var collection = shown.CollectionId;
            try { await shown.Repo.StructureWriteAsync(r => r.MoveColumn(collection, key, up, r.MovableColumnKeys(collection))); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { ReportCommand(shown.Repo, ex); return; }
            if (await RefreshColumnsAsync(shown.Repo, shown.CollectionId)) NotifyFieldsChanged();
        }

        async void Color(IReadOnlyList<string> keys, StyleAspect aspect, string? hex)
        {
            if (!Current() || panel.Shown is not { } shown) return;
            if (!RecordsShown)
            {
                TableViewCtrl.ApplyColumnColor(keys, aspect, hex);
                return;
            }
            try { await shown.Repo.StructureWriteAsync(r => r.SetColumnStyle(shown.CollectionId, keys, aspect, hex)); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { ReportCommand(shown.Repo, ex); return; }
            await RefreshColumnsAsync(shown.Repo, shown.CollectionId);
        }

        TableViewCtrl.RecordsGrid.Surface.IsRecordOpen = isOpen;
        panel.PropertyEditRequested        += (_, fid)  => _ = OpenPropertyDialog(fid);
        panel.PropertyDuplicateRequested   += (_, fids) => _ = DuplicateProperties(fids);
        panel.PropertiesDeleteRequested    += (_, fids) => _ = DeletePropertiesWithConfirm(fids);
        panel.PropertyCreateAfterRequested += (_, key)  => _ = CreatePropertyAfter(key);
        panel.PropertyDisplayRequested     += (_, _)    => _ = OpenDisplayDialog();

        panel.PropertyMoveRequested += (_, m) => Move(m.FieldId.ToString(), m.Up);
        panel.PropertyColorRequested += (_, c) => Color(c.FieldIds.Select(id => id.ToString()).ToList(), c.Aspect, c.Hex);
        panel.PropertyAutoFileRefreshRequested += (_, fid) =>
        {
            if (Current()) RefreshAutoFileFromMenu(fid);
        };

        RowStyle Style(string key) => !Current() ? default :
            RecordsShown ? ListViewCtrl.ColumnStyle(key) : TableViewCtrl.ColumnStyleOf(key);
        panel.PropertyStyleProvider = fid => Style(fid.ToString());
        panel.CanMovePropertyProvider = (fid, up) => CanMove(fid.ToString(), up);
        panel.TitleRenameRequested += (_, _) => _ = RenameSystemField(TableRowVm.TitleKey);
        panel.TitleMoveRequested += (_, up) => Move(TableRowVm.TitleKey, up);
        panel.TitleColorRequested += (_, c) => Color([TableRowVm.TitleKey], c.Aspect, c.Hex);
        panel.TitleStyleProvider = () => Style(TableRowVm.TitleKey);
        panel.CanMoveTitleProvider = up => CanMove(TableRowVm.TitleKey, up);
    }

    /// <summary>
    /// «Добавить описание» из панели записи: заводит коллекции поле с ролью «Описание» (тип
    /// «Текст») без диалога — имя и тип у него предопределены, настраивать нечего. Дальше — тот
    /// же путь, что у обычного создания свойства: одна новая колонка в таблице и FieldsChanged,
    /// по которому панель перечитывается и открывает нижний блок уже на описании.
    /// </summary>
    public async void CreateDescriptionFieldFromPanel()
    {
        if (_currentCollectionId is null || _repository is null) return;

        var colId  = _currentCollectionId.Value;
        var source = _repository;
        var generation = _openGeneration;
        try { await source.StructureWriteAsync(r => r.EnsureDescriptionField(colId)); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { ReportCommand(source, ex); return; }
        if (generation != _openGeneration || !StillOn(source, colId)
            || !await RefreshColumnsAsync(source, colId)) return;
        NotifyFieldsChanged();
        CollectionsChanged?.Invoke(this, EventArgs.Empty);
    }

    private Task<bool> RefreshColumnsAsync(ConstructorRepository source, int collection)
    {
        if (!StillOn(source, collection)) return Task.FromResult(false);
        ++_viewRevision;
        if (TableViewCtrl.IsVisible) return TableViewCtrl.ReloadWrittenColumnsAsync(source, collection);
        ListViewCtrl.Refresh();
        return Task.FromResult(true);
    }

    private async Task OpenPropertyDialog(int? fieldId)
    {
        if (_currentCollectionId is null || _repository is null) return;
        if (VisualRoot is not Avalonia.Controls.Window win) return;

        var source = _repository;
        var collection = _currentCollectionId.Value;
        var generation = _openGeneration;
        bool Current() => generation == _openGeneration && ReferenceEquals(source, _repository) && _currentCollectionId == collection;
        var dlg = await PropertyEditorDialog.PrepareAsync(source, collection, fieldId);
        if (dlg is null || !Current() || !ReferenceEquals(win, VisualRoot)) return;
        if (await dlg.ShowDialog<bool?>(win) != true || !Current()) return;
        if (!await RefreshColumnsAsync(source, collection) || !Current()) return;
        if (TableViewCtrl.IsVisible && fieldId is null) TableViewCtrl.ScrollToAddPropertyColumn();
        NotifyFieldsChanged();
        CollectionsChanged?.Invoke(this, EventArgs.Empty);
    }

    // Окно «Отображение» — менеджер видимости/уровней колонок. Список свойств берем
    // из текущего вида, включая скрытые. Новый порядок виден и в панели записи.
    private async Task OpenDisplayDialog()
    {
        if (_currentCollectionId is null || _repository is null) return;
        if (VisualRoot is not Avalonia.Controls.Window win) return;

        var source = _repository;
        var collection = _currentCollectionId.Value;
        var generation = _openGeneration;
        try
        {
            var saved = await source.StructureReadAsync(r => r.GetColumnDisplay(collection));
            if (generation != _openGeneration || !StillOn(source, collection) || VisualRoot != win) return;
            var dlg = new DisplayDialog(source, collection, CurrentColumns(), saved);
            if (await dlg.ShowDialog<bool?>(win) != true || !StillOn(source, collection)) return;
            if (await RefreshColumnsAsync(source, collection)) NotifyFieldsChanged();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { DbErrors.HandleAction(ex, source.DbPath, reading: true); }
    }

    // Окно «Отображение записей» — менеджер видимости/уровней/порядка строк. Список
    // записей берем из БД (полный, включая скрытые — их там можно вернуть), в порядке
    // позиций. По «Сохранить» — обновляем таблицу.
    private async Task OpenRecordDisplayDialog()
    {
        if (_currentCollectionId is null || _repository is null) return;
        if (VisualRoot is not Avalonia.Controls.Window win) return;

        // Id записей в порядке позиций (на больших коллекциях — миллионы; названия окно подгружает
        // само для видимых строк) грузим в ФОНЕ на отдельном подключении, чтобы открытие окна не
        // подвешивало UI. Если загрузка дольше короткого мгновения — говорим об этом: рабочая область
        // остается живой, и без подсказки выбор пункта меню выглядел бы несработавшим.
        var colId = _currentCollectionId.Value;
        var source = _repository;
        var generation = _openGeneration;
        try
        {
            var load = source.StructureReadAsync(r => (r.ReadRecordOrder(colId), r.GetRecordDisplay(colId)));
            if (await Task.WhenAny(load, Task.Delay(FieldOpDialogDelayMs)) != load)
                AppNotifications.Info("Загружаю список для окна «Отображение записей»…");
            var (records, saved) = await load;
            if (generation != _openGeneration || !StillOn(source, colId) || VisualRoot != win) return;
            var dlg = new RecordDisplayDialog(source, colId, records, saved);
            if (await dlg.ShowDialog<bool?>(win) == true && StillOn(source, colId)) RefreshRows();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { DbErrors.HandleAction(ex, source.DbPath, reading: true); }

    }

    // Создать новое свойство и поставить его сразу справа от колонки afterKey
    // (колонка, на заголовке которой вызвали меню). afterKey — ключ колонки:
    // id поля как строка либо системный «__title__».
    private async Task CreatePropertyAfter(string afterKey)
    {
        if (_currentCollectionId is null || _repository is null) return;
        if (VisualRoot is not Avalonia.Controls.Window win) return;

        var source = _repository;
        var collection = _currentCollectionId.Value;
        var generation = _openGeneration;
        bool Current() => generation == _openGeneration && ReferenceEquals(source, _repository) && _currentCollectionId == collection;
        var orderBefore = CurrentColumns().Select(c => c.Key).ToList();
        var dlg = await PropertyEditorDialog.PrepareAsync(source, collection, null);
        if (dlg is null || !Current() || !ReferenceEquals(win, VisualRoot)) return;
        if (await dlg.ShowDialog<bool?>(win) != true || !Current()) return;
        var newIds = dlg.SavedFieldId is int saved
            ? new List<int> { saved }.Concat(dlg.SavedDataFieldIds).ToList() : [];
        if (newIds.Count > 0 && source.Permissions?.Can(PermAction.EditField, collection) != false)
        {
            var keys  = newIds.Select(id => id.ToString()).ToList();
            var order = orderBefore.Where(k => !keys.Contains(k)).ToList();
            var at    = order.IndexOf(afterKey);
            order.InsertRange(at < 0 ? order.Count : at + 1, keys);
            try
            {
                await source.StructureWriteAsync(r => r.SaveColumnOrder(collection, order));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { DbErrors.HandleAction(ex, source.DbPath); }
            if (!Current()) return;
        }

        if (!await RefreshColumnsAsync(source, collection) || !Current()) return;
        NotifyFieldsChanged();
        CollectionsChanged?.Invoke(this, EventArgs.Empty);
    }

    // Переименование системной колонки «Название»: меняем только подпись (DisplayName
    // в метаданных). Физическую колонку Title не трогаем.
    private async Task RenameSystemField(string key)
    {
        if (_currentCollectionId is null || _repository is null) return;
        if (VisualRoot is not Avalonia.Controls.Window win) return;

        var source = _repository;
        var collection = _currentCollectionId.Value;
        var generation = _openGeneration;
        var current = CurrentColumns().FirstOrDefault(c => c.Key == key).Name ?? TableViewCtrl.GetSystemDefaultName(key);
        var dlg     = new PropertyEditorDialog(current);
        var ok      = await dlg.ShowDialog<bool?>(win);
        if (ok != true || dlg.ResultName is null) return;   // отмена

        if (generation != _openGeneration || !StillOn(source, collection)) return;
        var defaultName = TableViewCtrl.GetSystemDefaultName(key);
        var name = dlg.ResultName;
        try { await source.StructureWriteAsync(r => r.SetSystemFieldName(collection, key, name, defaultName)); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { ReportCommand(source, ex); return; }
        if (generation != _openGeneration || !StillOn(source, collection)
            || !await RefreshColumnsAsync(source, collection)) return;
        NotifyFieldsChanged();              // подпись карточки «Название» в панели записи
        CollectionsChanged?.Invoke(this, EventArgs.Empty);
    }

    // ── Переименование коллекции ──────────────────────────────────────────────

    private async void RenameCurrentCollection(string newName)
    {
        if (_repository is not { } source || _currentCollectionId is not int collection) return;
        var generation = _openGeneration;
        bool Current() => generation == _openGeneration && StillOn(source, collection);
        try
        {
            var conflict = await source.StructureWriteAsync(r =>
            {
                var col = r.GetCollection(collection) ?? throw new InvalidOperationException("Коллекция удалена.");
                if (col.Name == newName) return null;
                if (r.CollectionNameExists(newName, col.GroupId, excludeId: col.Id)) return col.Name;
                col.Name = newName;
                r.UpdateCollection(col);
                return (string?)null;
            });
            if (!Current()) return;
            if (conflict is not null)
            {
                NavbarConstructor.SetTitle(conflict);
                NavbarConstructor.ShowTitleError("Коллекция с таким названием уже существует");
                return;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ReportCommand(source, ex);
            if (Current()) Refresh();
            return;
        }
        CollectionsChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task DuplicateProperties(IReadOnlyList<int> fieldIds)
    {
        if (_repository is null || _currentCollectionId is null) return;
        var source = _repository;
        var collection = _currentCollectionId.Value;
        var generation = _openGeneration;
        bool Current() => generation == _openGeneration && StillOn(source, collection);
        var ids = fieldIds.Distinct().ToList();
        if (ids.Count == 0) return;

        // Порядок колонок ДО дублирования — чтобы каждую копию поставить сразу справа от ее
        // исходника (как одиночный дубль), даже если задан column_order.
        var orderBefore = CurrentColumns().Select(c => c.Key).ToList();

        var copies = new List<(int Src, int Copy)>();   // исходник → созданная копия
        var many   = ids.Count > 1;

        // Всю тяжелую работу (подсчет значений + копирование) делаем в фоне на изолированных
        // подключениях — на главном потоке ничего не считаем, поэтому UI не «висит» до окна.
        // Окно прогресса покажется само, если работа не уложится в короткий момент (RunFieldOp).
        await RunBulkOp(many ? "Дублирование столбцов" : "Дублирование столбца",
            (p, setPhase) =>
            {
                var counts = source.CountFieldValuesIsolated(ids);
                var total  = counts.Sum(c => (long)c);
                long basis = 0;
                for (var i = 0; i < ids.Count; i++)
                {
                    setPhase(many ? $"Дублирование {i + 1}/{ids.Count} столбцов" : "Дублирование столбца");
                    var b = basis;
                    var copy = source.DuplicateFieldIsolated(ids[i],
                        new IntProgress(done => p.Report((b + done, total))));
                    if (copy.Id is { } cid) copies.Add((ids[i], cid));
                    basis += counts[i];
                }
                p.Report((total, total));   // финал → «Сохранение…»
            });

        // Каждую копию — сразу за ее исходником, одним пересохранением порядка колонок.
        if (!Current()) return;
        if (copies.Count > 0 && source.Permissions?.Can(PermAction.EditField, collection) != false)
        {
            var copyBySrc  = copies.ToDictionary(c => c.Src.ToString(), c => c.Copy.ToString());
            var finalOrder = new List<string>();
            foreach (var key in orderBefore)
            {
                finalOrder.Add(key);
                if (copyBySrc.TryGetValue(key, out var copyKey)) finalOrder.Add(copyKey);
            }
            try { await source.StructureWriteAsync(r => r.SaveColumnOrder(collection, finalOrder)); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { ReportCommand(source, ex); }
            if (!Current()) return;
        }

        // У копий есть значения для СУЩЕСТВУЮЩИХ строк, а кэш строк их не знает (грузились до
        // создания копий) — обновляем и строки, иначе у уже отрисованных строк новые колонки
        // показывали бы ПУСТО. (У удаления/сдвига данные строк не меняются — там хватает ReloadColumns.)
        var keepV = TableViewCtrl.CurrentVerticalOffset();
        if (!await RefreshColumnsAsync(source, collection) || !Current()) return;
        if (TableViewCtrl.IsVisible)
        {
            TableViewCtrl.ReloadRows();
            TableViewCtrl.RestoreVerticalOffset(keepV);
        }
        NotifyFieldsChanged();
        // CollectionsChanged не нужен: копии не источники календаря, список коллекций не меняется.
    }

    // Столбцы с ролью удаляются как обычные — но молча уносят с собой раздел: без исполнителя
    // коллекция целиком выпадает из задач, без «Описания» пропадают все тексты. Называем
    // потерю в том же окне подтверждения (пустая строка — ролей среди удаляемых нет).
    private static string RoleLossWarning(IReadOnlyList<DbField> fields, IReadOnlyList<int> deletable,
                                          bool hasTasks, bool hasCalendar)
    {
        var lines = deletable
            .Select(id => fields.FirstOrDefault(f => f.Id == id))
            .OfType<DbField>()
            .Select(f => (Field: f, Impact: FieldRoleText.DeletionImpact(f, hasTasks, hasCalendar)))
            .Where(x => x.Impact is not null)
            .Select(x => $"«{x.Field.Name}» — {x.Impact}")
            .ToList();

        return lines.Count == 0 ? "" : "\n\n" + string.Join("\n", lines) + ".";
    }

    // Пакетное удаление выделенных свойств (клавиша Delete) с подтверждением —
    // аналог DeleteRecordsWithConfirm в календаре. Обязательные поля отфильтровываются.
    private async Task DeletePropertiesWithConfirm(IReadOnlyList<int> fieldIds)
    {
        if (_currentCollectionId is null || _repository is null) return;
        if (VisualRoot is not Avalonia.Controls.Window win) return;

        var source = _repository;
        var collection = _currentCollectionId.Value;
        var generation = _openGeneration;
        var requested = fieldIds.ToArray();
        bool Current() => generation == _openGeneration && ReferenceEquals(source, _repository) && _currentCollectionId == collection;
        (List<DbField> Fields, bool Tasks, bool Calendar) metadata;
        try
        {
            metadata = await source.StructureReadAsync(r =>
                (r.GetFields(collection), r.HasTaskExecField(collection), r.HasCalendarDateField(collection)));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { DbErrors.HandleAction(ex, source.DbPath, reading: true); return; }
        if (!Current() || !source.CanReadRelationCollection(collection)) return;
        var fields = metadata.Fields;
        var allowed = fields.Where(f => !f.IsRequired && f.Id.HasValue).Select(f => f.Id!.Value).ToHashSet();
        var deletable = requested
            .Distinct()
            .Where(allowed.Contains)
            .ToList();
        if (deletable.Count == 0) return;

        var roleWarn = RoleLossWarning(fields, deletable, metadata.Tasks, metadata.Calendar);
        var relations = fields.Where(f => f.FieldType == "relation" && f.Id is int id && deletable.Contains(id))
            .Select(f => f.Id!.Value).ToHashSet();
        var dependents = fields.Where(f => (f.FieldType is "lookup" or "rollup")
            && RelationComputedConfig.FromConfig(f.ConfigJson)?.RelationFieldId is int parent && relations.Contains(parent))
            .Where(d => d.Id is int did && !deletable.Contains(did))
            .Select(d => d.Name).Distinct().ToList();
        var dependentWarn = dependents.Count == 0 ? ""
            : $"\n\nВместе со связью удалятся столбцы данных из нее: {NameList(dependents)}.";

        // Как и у записей: рутину снимает настройка, а предупреждение о потере роли раздела
        // («коллекция выпадет из задач/календаря») остается — оно о последствии, а не о рутине.
        if (ConstructorSettings.ConfirmDelete || roleWarn.Length > 0 || dependentWarn.Length > 0)
        {
            var message = $"Вы удаляете {deletable.Count} {PropertiesPlural(deletable.Count)}. Подтвердить?" + roleWarn + dependentWarn;
            if (await new ConfirmDialog(message).ShowDialog<bool>(win) != true) return;
        }

        // Надежно (без осиротевших данных) и без фриза UI: подсчет значений и удаление идут
        // в фоне на изолированных подключениях, на главном потоке ничего не считаем. Окно
        // прогресса покажется само, если работа не уложится в короткий момент (RunFieldOp).
        if (!Current()) return;
        var manyCols = deletable.Count > 1;
        await RunBulkOp(manyCols ? "Удаление столбцов" : "Удаление столбца",
            (p, setPhase) =>
            {
                var counts = source.CountFieldValuesIsolated(deletable);
                var total  = counts.Sum(c => (long)c);
                // Поля удаляем по очереди (каждое — на своем подключении), показывая «N/M».
                long basis = 0;
                for (var i = 0; i < deletable.Count; i++)
                {
                    setPhase(manyCols ? $"Удаление {i + 1}/{deletable.Count} столбцов" : "Удаление столбца");
                    var b = basis;
                    source.DeleteFieldIsolated(deletable[i],
                        new IntProgress(done => p.Report((b + done, total))));
                    basis += counts[i];
                }
                p.Report((total, total));   // финал → «Сохранение…»
            });

        if (!Current()) return;
        if (!await RefreshColumnsAsync(source, collection) || !Current()) return;
        NotifyFieldsChanged();

        // Кросс-БД обновление (сайдбары + календарь по всем БД) после операции лишь тормозит и
        // НУЖНО только если удалили поле-источник календаря (IsCalStart): колонки не меняют ни
        // список коллекций, ни события календаря. Этот лишний рефреш и давал «зависон» после 100%.
        if (fields.Any(f => f.IsCalStart && f.Id is { } fid && deletable.Contains(fid)))
            CollectionsChanged?.Invoke(this, EventArgs.Empty);
    }

    // Сентинел для lastShown: фаза «Сохранение…» (коммит) показана. Не пересекается с 0..100.
    private const int SavingPhase = -2;

    // Через сколько мс работы показывать окно прогресса. Мелкие операции (пара значений/записей)
    // укладываются раньше — для них окно не появляется вовсе. На больших объемах окно всплывает
    // почти сразу, но UI при этом НЕ висит: вся работа уже в фоне.
    private const int FieldOpDialogDelayMs = 200;

    // Выполняет тяжелую bulk-операцию (удаление/дубль свойств ИЛИ записей) ПОЛНОСТЬЮ в фоне (подсчет +
    // сама работа — на изолированных подключениях; главный контекст из фонового потока не трогаем).
    // Окно прогресса показываем, только если работа не уложилась в FieldOpDialogDelayMs: раньше счет/
    // удаление шли СИНХРОННО на UI-потоке (на сотнях тысяч строк — фриз на несколько секунд, и лишь
    // потом индикатор). work репортит (готово, всего); пока всего неизвестно/0 — индикатор крутится
    // «Подсчет значений…». Окно МОДАЛЬНОЕ — вторую операцию нельзя начать, пока текущая не закрылась.
    /// <summary>Массовая операция в фоне с отложенным окном прогресса. false — операция упала: ошибку
    /// показывает DbErrors (занятость, недоступность, запрет удаления связью), остальное — в журнал.</summary>
    private async Task<bool> RunBulkOp(string windowTitle,
                                       Action<IProgress<(long Done, long Total)>, Action<string>> work)
    {
        // Порог медленности: массовая правка столбцов или записей дольше Diag.UiQuery — в журнал
        // (время самой правки: перенос журнала базы идет после нее, в фоне).
        if (_repository is not { } source) return false;
        if (!_bulkWork.Add(source))
        {
            DbErrors.Notify?.Invoke("Предыдущая операция с базой еще не завершилась.");
            return false;
        }
        try { return await RunBulkCore(source, windowTitle, work); }
        finally { _bulkWork.Remove(source); }
    }

    private readonly HashSet<ConstructorRepository> _bulkWork = [];

    private static void ReportCommand(ConstructorRepository source, Exception ex)
    {
        if (DbErrors.Handle(ex, source.DbPath)) return;
        Serilog.Log.Error(ex, "Не удалось сохранить изменения структуры или записей");
        DbErrors.Notify?.Invoke("Не удалось сохранить изменения. Проверьте доступ к базе.");
    }

    private async Task<bool> RunBulkCore(ConstructorRepository source, string windowTitle,
        Action<IProgress<(long Done, long Total)>, Action<string>> work)
    {
        using var slow = SmartBase.Logging.Diag.Measure(char.ToLowerInvariant(windowTitle[0]) + windowTitle[1..],
            SmartBase.Logging.Diag.UiQuery,
            $"{DbErrors.Display(_repository?.DbPath ?? "")}, коллекция {_currentCollectionId}");
        ProgressDialog? dlg = null;
        var lastShown = -1;          // -1 еще не показывали %, -2 «Сохранение…», 0..100 — проценты
        var phase     = windowTitle;

        // Обновление окна (на UI-потоке). dlg может быть еще/уже null — тогда отчет игнорируем.
        void Update(long done, long total)
        {
            if (dlg is null || total <= 0) return;
            if (done >= total)
            {
                if (lastShown == SavingPhase) return;
                lastShown = SavingPhase;
                dlg.SetSaving("Сохранение…");
                return;
            }
            var pct = (int)(done * 100L / total);
            if (pct == lastShown) return;
            lastShown = pct;
            dlg.SetProgress(pct / 100.0, phase);
        }

        // PairProgress сам маршалит на UI-поток через Dispatcher (Report вызывается из фона).
        IProgress<(long, long)> p = new PairProgress((done, total) =>
            Dispatcher.UIThread.Post(() => Update(done, total)));
        Action<string> setPhase = ph => phase = ph;

        // Ошибка фона не роняет UI: она запоминается и после окна уходит в DbErrors.
        Exception? failure = null;
        var bg = Task.Run(() => { try { work(p, setPhase); } catch (Exception ex) { failure = ex; } });

        // Успело быстро — окна не показываем вовсе.
        if (await Task.WhenAny(bg, Task.Delay(FieldOpDialogDelayMs)) == bg) { await bg; return Finish(); }

        if (VisualRoot is Avalonia.Controls.Window win)
        {
            dlg = new ProgressDialog { Title = windowTitle };
            dlg.SetSaving("Подсчет значений…");   // пока total неизвестен — бегущая полоса
            if (source.IsPostgres || source.UsesSharedCellQueue)
            {
                DbErrors.Notify?.Invoke($"{windowTitle} продолжается в фоне. Можно работать с другими базами.");
                dlg = null;
                await bg;
                if (failure is null) DbErrors.Notify?.Invoke($"{windowTitle} завершено.");
            }
            else
            {
                var dlgClosed = dlg.ShowDialog(win);
                await bg;
                dlg.Done();
                await dlgClosed;
            }
        }
        else
        {
            await bg;   // некуда показать окно — просто дожидаемся фон
        }
        return Finish();

        bool Finish()
        {
            if (failure is null) return true;
            ReportCommand(source, failure);
            return false;
        }
    }

    // Адаптер IProgress<int> для прогресса с фонового потока (передается в *Isolated-методы).
    private sealed class IntProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    // Прогресс (готово, всего) с фонового потока; report сам маршалит обновление окна на UI.
    private sealed class PairProgress(Action<long, long> report) : IProgress<(long Done, long Total)>
    {
        public void Report((long Done, long Total) v) => report(v.Done, v.Total);
    }

    // Русское склонение: 1 свойство, 2–4 свойства, 5+ свойств (с учетом 11–14).
    private static string PropertiesPlural(int n)
    {
        var mod100 = n % 100;
        var mod10  = n % 10;
        if (mod100 is >= 11 and <= 14) return "свойств";
        return mod10 switch
        {
            1 => "свойство",
            >= 2 and <= 4 => "свойства",
            _ => "свойств",
        };
    }
}
