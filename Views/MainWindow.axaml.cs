using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Serilog;
using SmartBase.Controls.Behaviors;
using SmartBase.Controls.Components;
using SmartBase.Controls.Dialogs;
using SmartBase.Database;
using SmartBase.Database.Backup;
using SmartBase.Database.Entities;
using SmartBase.Database.Repositories;
using SmartBase.Logging;
using SmartBase.Notifications;
using SmartBase.Settings;
using SmartBase.Utils;
using SmartBase.Core.Models;
using SmartBase.ViewModels;
using SmartBase.ViewModels.ConstructorDb;

namespace SmartBase.Views;

public partial class MainWindow : Window
{
    private readonly Workspace _workspace;
    // Фоновая очередь монтирования: старт открывает только дефолтную БД, остальные
    // догружаются здесь по одной; сайдбар показывает их заглушками со статусом.
    private readonly MountQueue _mountQueue;
    // Монитор доступности: общая база в сетевой папке может пропасть на ходу (сервер
    // выключили, файл удалили) — база размонтируется со статусом «недоступна» и
    // уведомлением, монитор сам ретраит и возвращает ее, когда файл снова доступен.
    private readonly DbHealthMonitor _health;
    // Фоновая проверка чужих правок (~3 с): другие пользователи общей базы (сетевая папка)
    // или другая копия приложения меняют данные — сайдбары/таблица/календарь обновляются сами.
    private readonly ChangePoller _changes;
    // БД, потерянные на ходу — чтобы при возврате показать «снова доступна».
    private readonly HashSet<int> _lostDbIds = [];
    // Служба уведомлений: пока окно открыто, показывает нативные баннеры о наступивших
    // событиях календаря и ведет значок-счетчик на иконке приложения.
    private readonly NotificationService _notifications;

    // Фоновый режим: значок в трее/меню-баре + скрытие окна вместо выхода. Значок виден, когда
    // фон включен; _explicitQuit — явный выход (трей «Выход» / ⌘Q), чтобы не скрывать окно.
    private TrayIcon? _tray;
    private bool _backgroundEnabled;
    private bool _explicitQuit;
    // Автопроверка обновления уже выполнялась в этой сессии (Opened приходит повторно при
    // возврате окна из трея — см. CheckUpdatesOnceAsync).
    private bool _updateChecked;
    private readonly CategoryRepository _categories;
    private readonly ConstructorRepository _constructor;
    private string _activeModule = "calendar";
    private readonly OpeningTimer _sectionTimer = new();

    // Какая БД сейчас открыта в модуле конструктора (для панели записи и первой записи).
    private int _currentConstructorDbId;

    // Репозиторий конструктора текущей открытой БД (откат на дефолт, если не найдена).
    private ConstructorRepository CurrentConstructorRepo =>
        _workspace.Get(_currentConstructorDbId)?.Constructor ?? _constructor;

    // Три независимых состояния панелей. Физические ширины колонок и видимость ручек
    // ресайза вычисляются из них в одном месте — ApplyColumns().
    private bool _sidebarOpen    = true;   // левый сайдбар (col 2)
    private bool _collectionOpen = true;   // центральный блок коллекции/контента (col 3)

    // Иконка пунктов сайдбара расширений (lucide blocks, ключ из Icons.axaml) — одна
    // на все расширения, т.к. в ExtensionRegistry своей иконки у расширений нет.
    private const string ExtensionsIcon = "IconBlocks";

    // Состав сайдбара расширений на текущий момент — чтобы не перерисовывать список,
    // когда галочки видимости не трогали (см. SyncExtensionsSidebar).
    private IReadOnlyList<string> _extensionKeys = [];

    // Ключи разделов профиля, показанных сайдбару: по ним видно, менялся ли состав (SyncProfileSidebar).
    private IReadOnlyList<string> _profileKeys = [];
    // _recordPanelLogicalOpen — правая панель записи (col 5), объявлено ниже.

    public MainWindow(Workspace workspace)
    {
        InitializeComponent();
        // Окно сузили — коллекция не уходит в ноль: сначала уступает страница записи, потом сайдбар.
        RootGrid.SizeChanged += (_, _) => FitColumns();

        _workspace   = workspace;
        _mountQueue  = new MountQueue(workspace);
        _health      = new DbHealthMonitor(workspace, _mountQueue);
        _changes     = new ChangePoller(workspace, _health);
        // Резервное копирование по расписанию (раздел «Настройки → Резервное копирование»).
        _backup      = new BackupService(workspace.Registry);
        // Резолвер чужих баз для межбазовых связей (тип «relation» с TargetDbId>0).
        RelationDbResolver.Configure(workspace, mountedOnly: true);
        ConfigureRelationChanges();
        ConfigureRelationBases();
        ConfigureFileAutoChanges();
        ConfigureRelationIntegrity();

        // Сообщения человеку — карточки в правом верхнем углу окна (стопкой, сами гаснут).
        Controls.Widgets.AppNotifications.Install(this);

        // Сторож UI-потока: зависания интерфейса попадают в журнал диагностики с длительностью
        // и списком операций, которые шли в этот момент (см. Logging/UiWatchdog).
        _watchdog = new UiWatchdog();

        // Ошибки записи на пользовательских действиях (правка ячейки, CRUD): «занята» —
        // карточка + сигнал монитору (на сетевой базе BUSY бывает признаком мертвых хендлов
        // после перезагрузки сервера), «недоступна» — карточка + сигнал монитору. См. Utils/DbErrors.
        SharedCellEdits.RecoveryChanged += RefreshDraftButton;
        SharedDraftsButton.Click += async (_, _) => await new SharedDraftsDialog(_workspace).ShowDialog(this);
        RefreshDraftButton();
        DbErrors.Notify        = Notify;
        DbErrors.ReportFailure = _health.ReportFailureByPath;
        DbErrors.ReportBusy    = _health.ReportBusyByPath;
        // Строки, которые мы правили, уже удалил другой пользователь общей базы: сохранение
        // прошло без них (AppDbContext.SaveReconcilingPhantomDeletes) — человек должен знать.
        AppDbContext.PhantomRowsDropped = _ => Notify(
            "Объект уже удален другим пользователем — часть изменений не применена. " +
            "Данные на экране обновятся через несколько секунд.");
        // Отказ по правам — окном с причиной (тост тут легко пропустить): так ведут себя
        // и запрещенные пункты меню, и замок у коллекции без права просмотра.
        DbErrors.NotifyDenied  = message => Controls.Dialogs.PermissionNotice.Show(this, message);
        // Дубль записи не скопировал связи на записи вне условия выбора — человек должен знать.
        Database.Repositories.ConstructorRepository.ConditionNotice = Controls.Widgets.AppNotifications.Info;
        // Календарь и панель записи пока работают с дефолтной БД (мульти-БД календаря — Этап 3.3).
        _categories  = workspace.Default.Categories;
        _constructor = workspace.Default.Constructor;
        _currentConstructorDbId = workspace.Default.DbId;

        // Служба уведомлений: события собираем по видимым БД (CollectDueEvents), баннеры и
        // значок — нативные (фабрика по ОС; хэндл окна нужен только Windows для overlay-иконки).
        var nativeNotifier = PlatformNotifications.CreateNotifier(Program.NotificationManager);
        _notifications = new NotificationService(
            nativeNotifier,
            PlatformNotifications.CreateBadge(() => TryGetPlatformHandle()?.Handle ?? nint.Zero),
            CollectDueEvents,
            AppSettings.SaveNotifyWatermark,
            taskSource: new TaskEventReader(GrantedDbs, DataVersion));
        // Клик по баннеру (может прийти из фонового потока библиотеки/делегата) → активировать
        // окно и показать запись с кнопкой «Принято». Маршалим в UI-поток.
        _notifications.RecordActivated += r => Dispatcher.UIThread.Post(() => OnNotificationClicked(r));
        // Клик по баннеру задачи → раздел «Задачи» и карточка этой задачи.
        _notifications.TaskActivated   += e => Dispatcher.UIThread.Post(() => OnTaskNotificationClicked(e));

        // Фоновый режим и значок в трее/меню-баре (по настройке «Фоновый режим»).
        InitBackgroundMode();

        // Живой статус очереди: процент/оценка времени — только текст заглушки в сайдбарах
        // (без перестройки дерева), смена состояния — еще и список БД в настройках.
        // События очереди приходят из фонового потока — маршалим в UI.
        _mountQueue.Changed += (dbId, stateChanged) => Dispatcher.UIThread.Post(() =>
        {
            if (_mountQueue.StatusOf(dbId) is { } st)
            {
                var failed = st.State == MountQueue.ItemState.Failed;
                foreach (var sidebar in DatabaseSidebars) sidebar.UpdatePendingStatus(dbId, st.Text, failed);
                // Список БД в настройках живет теми же процентами/временем, что и сайдбар.
                _settingsView?.UpdateQueueStatus(dbId, st.Text, failed);
            }
            if (stateChanged && _settingsView is not null) RequestSettingsRefresh();
        });
        _mountQueue.Completed += (dbId, manager) => Dispatcher.UIThread.Post(() =>
        {
            // Базу отключили в настройках, пока она монтировалась, — запись из реестра
            // уже удалена: тихо размонтируем, чтобы не осталось «призрака».
            if (_relationBaseClosed || manager is not null && _workspace.Get(dbId) != manager) return;
            var entry = _workspace.Registry.Find(dbId);
            if (manager is not null && entry is null)
            {
                ReleaseInBackground(dbId);
                return;
            }
            var returned = false;
            if (manager is null)
            {
                // Не смонтировалась (нет сети/файла) — отдаем монитору под фоновые ретраи:
                // сервер включится — база подключится сама, без действий пользователя.
                if (entry is not null)
                    _health.TrackFailed(entry, _mountQueue.StatusOf(dbId)?.Reason ?? "не удалось подключиться");
            }
            else
            {
                _health.Forget(dbId);   // база живая — ретраи и счетчики ей больше не нужны
                returned = _lostDbIds.Remove(dbId);
            }
            RequestMountRefresh();
            // Вернувшаяся база: вместо всплывашки — надпись «снова доступна» под именем базы
            // в сайдбарах и в «Управление базой данных» (там же, где висело «недоступна…»).
            if (returned) ShowReturnedDbStatus(dbId);
        });

        // Потеря БД на ходу: размонтировать (как при отключении, но без удаления из
        // реестра), показать заглушку «недоступна» и уведомление; ретраит монитор.
        _health.DatabaseLost += (dbId, reason) =>
            Dispatcher.UIThread.Post(() => OnDatabaseLost(dbId, reason));

        // Файл общей базы держит другой процесс (серия BUSY, которую сброс пула не лечит):
        // надпись «занята другим компьютером» под именем базы, снимается, когда занятость прошла.
        _health.DatabaseBusy += (dbId, text) =>
            Dispatcher.UIThread.Post(() => SetDbStatus(dbId, text));

        // Чужие правки из другой копии приложения → обновить затронутые части UI.
        _changes.RemoteChanges += (dbId, rows) =>
        {
            if (_workspace.Get(dbId) is not { } db) return;
            NoteDataChanged(db.Path);
            Action? update = null;
            if (rows.Any(c => c.TargetType == "user"))
                update = db.Permissions.ReadRemoteUpdate(db.Constructor.MountedBaseId);
            Dispatcher.UIThread.Post(() => OnRemoteChanges(db, rows, update));
        };
        // Свои коммиты из любого места процесса (разделы, панель записи, окна расширений,
        // фоновые операции) → обновить те части UI, что читали данные раньше (см. FlushLocalChanges).
        ChangeBus.Committed += OnLocalCommit;
        // Окно вернулось из трея или из свернутого — применить накопленное за это время.
        PropertyChanged += (_, e) =>
        {
            if (_flushOnShow && (e.Property == WindowStateProperty || e.Property == IsVisibleProperty) && !WindowAway)
                Dispatcher.UIThread.Post(FlushLocalChanges, DispatcherPriority.Background);
        };

        // Службы → раздел настроек (ход копирования, обход папки обмена, порт, сценарии): только
        // построенному разделу — строящийся читает состояние служб сам.
        _backup.BackupFinished += (dbId, ok, msg) =>
        {
            _settingsView?.OnBackupFinished(dbId);
            var name = _workspace.Registry.GetAll().FirstOrDefault(d => d.Id == dbId)?.Name ?? "База данных";
            _notifications.NotifyBackupResult(dbId, name, ok, msg,
                canceled: msg == BackupService.CanceledMessage);
        };
        _notifications.BackupActivated += _ => Dispatcher.UIThread.Post(() =>
        {
            ShowFromTray();
            _notifications.NotifyWindowActivated();
            ActivityBarControl.SetModuleActive("settings");
            ShowModule("settings");
            SettingsSidebar.Select("backup");
        });
        _mountQueue.MaintenanceFinished += (dbId, error) => Dispatcher.UIThread.Post(() =>
        {
            var name = _workspace.Registry.GetAll().FirstOrDefault(d => d.Id == dbId)?.Name ?? "";
            if (error is not null)
                Notify($"Сжать файл базы «{name}» не удалось: {error}");
            else if (_compactSizes.Remove(dbId, out var sizes))
                NotifyInfo($"Файл базы «{name}» сжат: {DatabaseRowSize(sizes.Before)} → {DatabaseRowSize(sizes.After)}.");
        });

        // Инициализируем модули через AXAML-конструкторы (остальные разделы — при первом показе,
        // MainWindow.Sections.cs).
        ConstructorModule.Initialize(_constructor);
        // Допущенные БД — для окна «Расположение» записи (перенос в другую коллекцию/БД).
        ConstructorModule.SetDatabases(GrantedDbs());

        CalendarSidebar.InitializeWorkspace(GrantedDbs(), Controls.Components.SidebarMode.Calendar);
        TasksSidebar.InitializeWorkspace(GrantedDbs(), Controls.Components.SidebarMode.Tasks);
        ConstructorSidebar.InitializeWorkspace(workspace.Mounted, Controls.Components.SidebarMode.Constructor);
        ConstructorSidebar.DatabaseUnlockRequested += async (_, dbId) => await RequestDatabaseUnlock(dbId);
        // Клик по коллекции с замком (просмотр запрещен правами) — пояснение вместо
        // молчаливого «ничего не происходит».
        ConstructorSidebar.CollectionAccessDenied += async (_, name) =>
            await ConfirmDialog.Info(
                    $"Нет доступа к коллекции «{name}». Просмотр запрещен администратором " +
                    "базы данных — обратитесь к нему, чтобы получить право.")
                .ShowDialog(this);

        // Клик по заглушке немонтированной базы — подсказка с текущим статусом.
        foreach (var sidebar in DatabaseSidebars)
            sidebar.PendingDatabaseTapped += async (_, dbId) => await ShowPendingDatabaseInfo(dbId);

        // Живой состав пользователей уже смонтированных баз (дальше — из SyncMountedToUi).
        HookPermissionEvents();

        // Начальное состояние: раздел при запуске берем из настроек (стандарт — конструктор).
        // Его могли скрыть в «Оформлении» уже после выбора — тогда открываем первый видимый,
        // иначе программа стартовала бы на разделе, кнопки которого в панели нет.
        var startupModule = AppSettings.LoadStartupModule();
        if (!ViewCatalog.IsVisible(ViewCatalog.ScopeNavigation, startupModule))
            startupModule = ViewCatalog.FirstVisible(ViewCatalog.ScopeNavigation)?.Key ?? startupModule;
        ActivityBarControl.SetModuleActive(startupModule);
        ActivityBarControl.SetSidebarOpen(true);
        ShowModule(startupModule);

        // Связываем ActivityBar
        ActivityBarControl.SidebarToggled += (_, isOpen) => { _sidebarOpen = isOpen; OnSidebarToggled(isOpen); };
        ActivityBarControl.ModuleChanged  += (_, module) => ShowModule(module);

        // Сайдбар настроек: пункты из SettingsRegistry; выбор раздела открывает его в основной области.
        SettingsSidebar.Title = "Настройки";
        SettingsSidebar.SetItems(SettingsRegistry.All.Select(c => new SidebarListItem(c.Key, c.Label, c.Icon)));
        SettingsSidebar.CategorySelected += (_, key) => _settingsView?.ShowCategory(key);

        // Сайдбар расширений: пункты из каталога — то есть из реестра расширений, но уже без
        // скрытых («Настройки → Расширения → Отображение раздела расширений»). Одна иконка на
        // все, выбор открывает блок; список пересобирается при заходе (SyncExtensionsSidebar).
        ExtensionsSidebar.Title = "Расширения";
        SyncExtensionsSidebar();
        ExtensionsSidebar.CategorySelected += (_, key) => _extensionsView?.ShowExtension(key);

        // Сайдбар профиля: пункты из ProfileRegistry; выбор раздела открывает его в основной области.
        ProfileSidebar.Title = "Профиль";
        SyncProfileSidebar();
        ProfileSidebar.CategorySelected += (_, key) => _profileView?.ShowCategory(key);

        // Sidebar коллекций передает активные id в CalendarModule
        CalendarSidebar.ActiveIdsChanged += (_, ids) =>
            _calendarView?.SetActiveIds(ids);

        // Смена цвета коллекции в сайдбаре → перерисовать календарь и дерево конструктора
        CalendarSidebar.CalendarsChanged += (_, _) =>
        {
            _calendarView?.SetActiveIds(CalendarSidebar.GetActiveIds());
            ConstructorSidebar.Refresh();
        };

        // Сайдбар задач: галочки решают, какие коллекции показывать (клик по строке —
        // та же галочка, как в календаре); тумблеры user-полей и смена цвета приходят
        // событием CalendarsChanged.
        TasksSidebar.ActiveIdsChanged += (_, ids) => _tasksView?.SetActiveIds(ids);
        TasksSidebar.CalendarsChanged += (_, _) =>
        {
            _tasksView?.SetActiveIds(TasksSidebar.GetActiveIds());
            ConstructorSidebar.Refresh();
        };
        // CRUD коллекций из сайдбара задач → обновить календарь и конструктор.
        TasksSidebar.RequestRefresh += (_, _) =>
        {
            CalendarSidebar.Refresh();
            _calendarView?.SetActiveIds(CalendarSidebar.GetActiveIds());
            ConstructorSidebar.Refresh();
            ConstructorModule.Refresh();
        };
        // Дерево конструктора: выбор коллекции открывает ее в ConstructorModule из ее БД.
        // Если центральный блок был скрыт (свернут из записи) — снова показываем его.
        ConstructorSidebar.CollectionSelected += (_, sel) =>
        {
            // Отложенный выбор исчезнувшей базы не должен открыть совпавший номер в основной.
            if (_workspace.Get(sel.DbId) is not { } db) return;
            _currentConstructorDbId = db.DbId;
            ConstructorModule.OpenFrom(db.Constructor, sel.Id, ConstructorSidebar.CollectionName(sel));
            if (!_collectionOpen)
                ApplyConstructorContentVisibility(true);
        };

        // CRUD в дереве конструктора (создание/переименование/удаление) →
        // обновить календарь и заголовок/данные открытой коллекции в конструкторе
        ConstructorSidebar.RequestRefresh += (_, _) =>
        {
            CalendarSidebar.Refresh();
            _calendarView?.SetActiveIds(CalendarSidebar.GetActiveIds());
            ConstructorModule.Refresh();
        };
        ConstructorSidebar.CollectionDeleted += (_, _) => ConstructorModule.Refresh();

        // При изменении коллекций из конструктора — обновить sidebar
        ConstructorModule.CollectionsChanged += (_, _) =>
        {
            CalendarSidebar.Refresh();
            _calendarView?.SetActiveIds(CalendarSidebar.GetActiveIds());
            ConstructorSidebar.Refresh();
        };

        // Правая панель «Страница записи»
        ConstructorModule.RecordPageRequested += (_, rid)        => OpenRecordPanel(rid);
        ConstructorModule.RecordPageClosed    += (_, _)          => CloseRecordPanel();
        RecordPanel.RecordChanged             += (_, rid)        => ConstructorModule.RefreshRecordRow(rid);
        // Клик по чипу связи в панели записи → открыть связанную запись (ее коллекция резолвится
        // в OpenRecordPanel по самой записи, поэтому переход между коллекциями работает).
        RecordPanel.RelatedRecordRequested    += (_, rid)        => OpenRecordPanel(rid);
        // Переход по чипу МЕЖБАЗОВОЙ связи (из таблицы и из панели записи): открыть запись из ее БД.
        ConstructorModule.CrossDbRecordPageRequested += (_, t)   => OpenRecordPanel(t.DbId, t.RecordId);
        RecordPanel.CrossDbRelatedRecordRequested    += (_, t)   => OpenRecordPanel(t.DbId, t.RecordId);
        // «Добавить свойство» из панели записи — тем же путем, что и «+» в таблице:
        // новое поле создается, колонка появляется в таблице, а FieldsChanged ниже
        // перестраивает список свойств панели (новое поле сразу видно и там, и там).
        RecordPanel.AddPropertyRequested      += (_, _)          => ConstructorModule.CreatePropertyFromPanel();
        // Контекстное меню карточек свойств и Delete по ним — те же обработчики, что у
        // заголовков колонок таблицы (см. ConstructorControllerView.AttachRecordPanel).
        ConstructorModule.AttachRecordPanel(RecordPanel, rid =>
            _recordPanelLogicalOpen && _lastOpened?.RecordId == rid && RecordPanel.Shows(CurrentConstructorRepo));
        // «Добавить описание» из крошки нижнего блока — тем же путем: поле с ролью «Описание»
        // заводит контроллер, FieldsChanged ниже перестраивает панель и открывает блок на нем.
        RecordPanel.AddDescriptionRequested   += (_, _)          => ConstructorModule.CreateDescriptionFieldFromPanel();
        // Обратная синхронизация: правка ячейки в таблице → обновить открытую панель записи,
        // если это та же запись (значения свойств, имя и описание перечитываются из БД).
        ConstructorModule.RecordValueEdited   += (_, rid) =>
        {
            // Только если панель показывает запись базы таблицы: правка в таблице к записи другой
            // базы отношения не имеет, а id в разных базах могут совпасть. База — по репозиторию
            // панели, а не по способу открытия: восстановленная при запуске панель открывает
            // активную базу по ее постоянному номеру.
            if (_recordPanelLogicalOpen && RecordPanel.Shows(CurrentConstructorRepo) && _lastOpened is { } l && rid == l.RecordId)
                RecordPanel.ReloadFromDb();
        };
        // Состав/имена свойств изменились в таблице (добавили/удалили/переименовали/дублировали поле) —
        // открытая панель записи перестраивает список свойств, чтобы новое поле сразу появилось.
        ConstructorModule.FieldsChanged       += (_, _) =>
        {
            if (_recordPanelLogicalOpen) RecordPanel.ReloadFromDb();
        };

        // Toggle правой панели записи из навбара коллекции.
        // Если запись ранее была открыта (_lastOpened есть) — переоткрываем ее;
        // иначе берем первую запись текущей коллекции (на первом запуске
        // _lastOpened еще null, но коллекция уже выбрана).
        ConstructorModule.RecordPanelToggled += (_, isOpen) =>
        {
            if (isOpen)
            {
                // Переоткрываем ИМЕННО ту запись и в ТОЙ базе, что была открыта (межбазовую — в ее
                // БД); если открывать нечего — первая запись текущей коллекции (DbId=0).
                if (_lastOpened is { } l) OpenRecordPanel(l.DbId, l.RecordId);
                else OpenRecordPanelCore(0, null);
            }
            else CloseRecordPanel();
        };

        RecordPanel.CollectionPanelToggled += (_, isOpen) => ApplyConstructorContentVisibility(isOpen);

        // Ширину панели записи восстанавливаем; сама панель при запуске закрыта
        // (_recordPanelLogicalOpen = false по умолчанию) — без выбранной записи
        // открытая панель показывала бы пустой белый блок.
        _recordPanelWidth = AppSettings.LoadRecordPanelWidth();

        // При потере фокуса окном закрываем открытые выпадашки/flyout — иначе на macOS
        // popup «зависает» поверх других приложений (Avalonia issue); контекстные меню
        // закрывает ContextMenuDismiss.
        // Заодно переводим синхронизацию чужих правок в экономный режим.
        Deactivated += (_, _) =>
        {
            CloseOpenPopups();
            _changes.SetForeground(false);
        };

        // Уровень масштабирования: применяем сохраненный и реагируем на изменения из настроек.
        ApplyScale(Scaling.Current);
        Scaling.ScaleChanged += ApplyScale;
        Closed += (_, _) => Scaling.ScaleChanged -= ApplyScale;

        // Автообновление: тихая проверка после открытия окна (уже показанное окно —
        // владелец модалки «Обновить/Отмена»). Проверка папки идет в фоне, UI не блокирует.
        // В фоне (окно неактивно) частота проверки чужих правок снижается.
        // Активация окна = пользователь «увидел» уведомления → гасим значок-счетчик.
        Activated += (_, _) =>
        {
            _changes.SetForeground(true);
            _notifications.NotifyWindowActivated();
        };

        // ВНИМАНИЕ: Opened приходит не только на старте. В фоновом режиме «крестик» скрывает
        // окно (Hide), а возврат из трея — это снова Window.Show(), который заново поднимает
        // Opened. Поэтому все здесь обязано быть идемпотентным: очередь монтирования сама
        // отсеивает уже смонтированные/ждущие БД (MountQueue.Enqueue), мониторы
        // и служба уведомлений выходят на повторном Start, а
        // автопроверка обновления держит флаг _updateChecked.
        Opened += async (_, _) =>
        {
            // Остальные БД реестра — в фоновую очередь. Окно уже показано,
            // пользователь работает с дефолтной базой, остальные оживают по мере готовности.
            // Затем — монитор доступности (пропажа сервера/файла) и синхронизация чужих правок.
            StartBackgroundMounts();
            _health.Start();
            _changes.Start();
            // Служба уведомлений: таймер + догон событий, наступивших при закрытом приложении.
            _notifications.Start();
            // Резервное копирование: таймер расписаний + догон пропущенной копии первым тиком.
            _backup.Start();
            // Календарь и «Задачи» — построить скрытыми в простое (MainWindow.Sections.cs).
            _ = PrebuildSectionsWhenIdleAsync();

            // Автообновление: проверяем сразу — окно показано (в том числе при старте из
            // автозапуска) и может быть владельцем модалки «Обновить/Отмена». Со скрытым
            // окном ShowDialog упал бы, поэтому StartUpdateAsync перед модалкой все равно
            // поднимает окно: его могли убрать в трей, пока шла проверка сетевой папки.
            if (AppSettings.LoadAutoUpdate() && !_updateChecked)
                await CheckUpdatesOnceAsync();
        };
        // Выход во время фонового обновления базы: прогресс перекладки сохраняется
        // (возобновляемая миграция — см. DatabaseManager.SchemaCompact), но честно
        // предупреждаем, что обновление продолжится при следующем запуске.
        Closing += async (_, e) =>
        {
            // Сохраняем открытую правку ячейки до ухода окна в фоновый режим или закрытия.
            ConstructorModule.CommitCellEdit();

            // Фоновый режим: нажатие на «крестик» окна не завершает приложение, а СКРЫВАЕТ его
            // (служба уведомлений и трей продолжают работать). Явный выход (трей «Выход», ⌘Q/OS
            // shutdown) идет с другим CloseReason и проходит дальше. Без созданного значка окно
            // не прячем — возвращать его будет нечем (см. BackgroundBehavior).
            if (e.CloseReason == WindowCloseReason.WindowClosing
                && BackgroundBehavior.ShouldHideOnClose(_backgroundEnabled, _explicitQuit, _tray is not null))
            {
                e.Cancel = true;
                Hide();
                return;
            }

            // Предупреждение про идущую перекладку базы — только когда окно закрывает ЧЕЛОВЕК.
            // На выходе по обновлению апдейтер уже запущен и отсчитывает 20 секунд до замены:
            // модалка, которую некому подтвердить, срывала бы обновление. Выключение компьютера
            // ждать ответа тем более не станет, а сама перекладка возобновляемая — при следующем
            // запуске продолжится с того же места.
            if (e.CloseReason != WindowCloseReason.WindowClosing) return;

            if (_closeConfirmed) return;
            if (_confirmingClose) { e.Cancel = true; return; }
            var busy = _mountQueue.Pending().FirstOrDefault(p => p.State == MountQueue.ItemState.Mounting);
            if (busy is null && !SmartBase.ViewModels.ConstructorDb.SharedCellEdits.HasDrafts) return;

            e.Cancel = true;
            if (!await ConfirmDraftsAsync()) return;
            var ok = busy is null || await new ConfirmDialog(
                $"База данных «{busy.Name}» сейчас обновляется ({busy.Text}). " +
                "Можно выйти: прогресс сохранен, обновление продолжится с этого места " +
                "при следующем запуске.", "Выйти")
                .ShowDialog<bool>(this);
            if (ok)
            {
                _closeConfirmed = true;
                Close();
            }
        };

        // Восстановление открытой записи — последним шагом и отложенно (фоновым приоритетом):
        // к этому моменту раздел уже показан и коллекция загружена, а до первого кадра лезть
        // в базу за записью незачем — окно должно появиться сразу.
        if (ConstructorSettings.RestoreRecord && AppSettings.LoadRecordPanelOpen())
            Avalonia.Threading.Dispatcher.UIThread.Post(RestoreLastRecordPanel,
                                                        Avalonia.Threading.DispatcherPriority.Background);

        Closed += (_, _) =>
        {
            SharedCellEdits.RecoveryChanged -= RefreshDraftButton;
            ChangeBus.Committed -= OnLocalCommit;   // событие статическое — не держать окно
            _localFlushTimer?.Stop();
            _retryTimer?.Stop();
            _changes.Dispose();
            _health.Dispose();
            _mountQueue.Dispose();
            _notifications.Dispose();
            (nativeNotifier as IDisposable)?.Dispose();
            _backup.Dispose();
            _sectionTimer.Cancel();
            _watchdog.Dispose();
        };
    }

    private readonly UiWatchdog _watchdog;
    private readonly BackupService _backup;

    // Человеческое имя раздела для записей о медленном открытии.
    private static string ModuleTitle(string module) => module switch
    {
        "calendar"    => "Календарь",
        "tasks"       => "Задачи",
        "constructor" => "Конструктор",
        "settings"    => "Настройки",
        "profile"     => "Профиль",
        "extensions"  => "Расширения",
        _             => module,
    };

    // Выход уже подтвержден диалогом «база обновляется» — повторно не спрашиваем.
    private bool _closeConfirmed;
    private bool _confirmingClose;

    private void RefreshDraftButton()
    {
        var count = SharedCellEdits.VisibleDrafts().Length;
        SharedDraftsButton.IsVisible = count > 0;
        SharedDraftsButton.Content = $"Несохраненные правки ({count})";
    }

    internal async Task<bool> ConfirmDraftsAsync()
    {
        if (_confirmingClose) return false;
        if (!SmartBase.ViewModels.ConstructorDb.SharedCellEdits.HasDrafts) return true;
        _confirmingClose = true;
        try
        {
            if (!IsVisible) ShowFromTray();
            return await SmartBase.ViewModels.ConstructorDb.SharedCellEdits.ConfirmExitAsync(this);
        }
        finally { _confirmingClose = false; }
    }

    // Масштаб всего интерфейса: LayoutTransform на корне — содержимое перекомпоновывается в
    // логических пикселях и заполняет окно. 100 % → без трансформации (быстрый общий путь).
    private void ApplyScale(double scale) =>
        ScaleHost.LayoutTransform = Math.Abs(scale - 1.0) < 0.001
            ? null
            : new Avalonia.Media.ScaleTransform(scale, scale);

    // Закрывает открытые выпадашки и flyout. Вызывается при потере фокуса окном —
    // иначе на macOS popup «зависает» поверх других окон (Avalonia issue). Контекстные
    // меню здесь не ищутся: их в любом окне закрывает ContextMenuDismiss.
    private void CloseOpenPopups()
    {
        // Выпадашки на голом Popup (списки даты и времени, «Мультисписок», «Связь», панель
        // фоновых работ) живут в логическом дереве, а не в визуальном: визуально их содержимое
        // уехало в отдельный popup-рут.
        foreach (var pop in this.GetLogicalDescendants().OfType<Popup>().ToList())
            if (pop.IsOpen) pop.IsOpen = false;

        // Панели-флайауты (фильтр колонки таблицы и журналов, пикер коллекций, «Тип документа»
        // библиотеки, меню списков) не ищутся ни в одном из деревьев — они сами отмечаются
        // в реестре при показе.
        TransientPopups.CloseAll();
    }

    // После показа окна дополнительные базы проверяются независимо, без обхода файлов.
    private void StartBackgroundMounts()
    {
        var rest = _workspace.Registry.GetAll()
            .Where(d => !d.IsDefault && _workspace.Get(d.Id) is null)
            .ToList();
        if (rest.Count == 0) return;
        _mountQueue.EnqueueStartupBatch(rest);
        SyncMountedToUi();
    }

    // Клик по заглушке немонтированной базы: короткая подсказка, что с ней происходит.
    private async Task ShowPendingDatabaseInfo(int dbId)
    {
        var st = _mountQueue.StatusOf(dbId);
        if (st is null) return;
        var path = _workspace.Registry.GetAll().FirstOrDefault(d => d.Id == dbId)?.Path;
        var text = st.State switch
        {
            MountQueue.ItemState.Queued =>
                $"База данных «{st.Name}» в очереди на подключение — она откроется автоматически, " +
                "работать с остальными базами можно уже сейчас.",
            MountQueue.ItemState.Mounting =>
                $"База данных «{st.Name}» подключается: {st.Text}. Она откроется автоматически, " +
                "работать с остальными базами можно уже сейчас.",
            MountQueue.ItemState.Maintenance =>
                $"Файл базы данных «{st.Name}» сжимается: {st.Text}. По завершении база " +
                "подключится сама; работать с остальными базами можно уже сейчас.",
            _ =>
                $"База данных «{st.Name}» {st.Text}." + (path is null ? "" : $"\n{path}\n") +
                "Приложение периодически пытается переподключиться — как только файл снова станет " +
                "доступен, база откроется сама. Можно также подключить ее заново вручную в настройках " +
                "(«Управление базой данных»).",
        };
        await ConfirmDialog.Info(text).ShowDialog(this);
    }

    // ── Обслуживание файла базы: «Сжать файл» ─────────────────────────────────────

    // Размер файла до/после сжатия — для карточки по завершении (пишет фоновая работа
    // очереди, читает обработчик MaintenanceFinished на UI-потоке уже после нее).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, (long Before, long After)> _compactSizes = new();

    private static string DatabaseRowSize(long bytes) => Utils.Sizes.Text(bytes);

    // Сжатие (VACUUM) переписывает файл целиком под эксклюзивным замком, поэтому базу на это
    // время отцепляем от рабочего пространства (как при потере) и ведем через очередь
    // монтирования: узел в сайдбаре и строка в настройках показывают «сжимаю файл · 45 % ·
    // ≈ 2 мин», по завершении база монтируется обратно. Общую базу при монтировании не
    // сжимаем никогда — это единственный путь вернуть ей место (см. DatabaseManager).
    private async Task CompactDatabaseAsync(int dbId)
    {
        var db    = _workspace.Get(dbId);
        var entry = _workspace.Registry.GetAll().FirstOrDefault(d => d.Id == dbId);
        if (db is null || entry is null || db.Provider != "sqlite" || !db.Permissions.IsAdmin) return;
        if (entry.IsDefault)
        {
            await RequestDefaultCompactAsync(db);
            return;
        }

        var stats = db.Storage;
        // Места на диске не хватит — сказать сразу, а не отключать базу ради отказа.
        if (stats is not null && DatabaseManager.CompactRoomProblem(entry.Path, stats.LiveBytes) is { } room)
        {
            Controls.Widgets.AppNotifications.Info($"Файл «{db.Name}» не сжать: {room}.");
            return;
        }
        var text  = $"Сжать файл базы данных «{db.Name}»?\n\n" +
                    (stats is null ? "" : $"Сейчас {Views.Settings.DatabaseRow.FormatStorage(stats)}.\n\n") +
                    "Файл будет переписан целиком, данные не меняются. На время сжатия база отключается" +
                    (db.IsShared
                        ? ", а другие пользователи не смогут сохранять изменения, пока оно не закончится — " +
                          "лучше делать это, когда с базой никто не работает. "
                        : ". ") +
                    "По завершении база подключится сама.";
        var ok = await new ConfirmDialog(text, confirmText: "Сжать").ShowDialog<bool>(this);
        if (!ok) return;
        await CompactConfirmedAsync(db, entry);
    }

    private async Task CompactConfirmedAsync(DatabaseManager db, DatabaseRefEntity entry)
    {
        // Во время ожидания база остается доступной. За это время могли
        // переподключить файл или отменить операцию из меню.
        using var job = await Core.HeavyWorkQueue.Shared.EnterAsync("Сжатие файла", db.Name);
        if (job is null) return;
        if (!db.Permissions.IsAdmin) { job.Complete("Отменено, изменились права"); return; }
        int dbId = db.DbId;
        var detached = _workspace.Detach(dbId, db);
        if (detached is null) { job.Complete("Отменено, подключение изменилось"); return; }
        using var measure = Core.BackgroundMetrics.Compact.Measure();
        if (_currentConstructorDbId == dbId)
        {
            _currentConstructorDbId = _workspace.Default.DbId;
            ConstructorModule.DetachDatabase(_workspace.Default.Constructor);
        }

        var name = db.Name;
        var path = db.Path;
        int expectedId = db.Constructor.MountedBaseId;
        var work = _mountQueue.RunMaintenance(entry, stage =>
        {
            // Закрыть контекст и пул подключений к файлу — иначе они мешают VACUUM. Здесь же,
            // в фоне: Dispose ждет фоновые чистки до 5 с.
            Workspace.Release(detached);
            var before = new FileInfo(path).Length;
            DatabaseManager.CompactFile(path, name, (text, fraction) =>
            {
                stage(text, fraction);
                if (fraction.HasValue) job.Report(text, (int)(Math.Clamp(fraction.Value, 0, 0.99) * 100), 100);
                else job.Report(text);
            }, expectedId);
            _compactSizes[dbId] = (before, new FileInfo(path).Length);
            return null;
        });
        if (work is null)
        {
            // База уже в очереди/монтируется (гонка с переподключением) — просто вернем ее.
            _ = Task.Run(() => Workspace.Release(detached));
            _mountQueue.Enqueue(entry);
        }
        SyncMountedToUi();   // узел базы становится заглушкой «сжимаю файл…»
        if (work is not null && await work.ConfigureAwait(false)) job.Complete();
    }

    // Основную базу не отцепить, пока программа работает (на ней держится окно), поэтому ее
    // сжатие — при следующем запуске, с ходом на заставке. Сам по себе запуск большой файл не
    // сжимает (DatabaseManager.AutoCompactMaxLiveBytes): ждать заставку человек выбирает здесь.
    private async Task RequestDefaultCompactAsync(DatabaseManager db)
    {
        var stats = db.Storage;
        if (stats is not null && DatabaseManager.CompactRoomProblem(db.Path, stats.LiveBytes) is { } room)
        {
            Controls.Widgets.AppNotifications.Info($"Файл «{db.Name}» не сжать: {room}.");
            return;
        }
        var text = $"Сжать файл основной базы «{db.Name}» при следующем запуске программы?\n\n" +
                   (stats is null ? "" : $"Сейчас {Views.Settings.DatabaseRow.FormatStorage(stats)}.\n\n") +
                   "Файл будет переписан целиком, данные не меняются. Пока идет сжатие, программа не " +
                   "откроется: на заставке будет виден ход и сколько осталось.";
        var ok = await new ConfirmDialog(text, confirmText: "Сжать при запуске").ShowDialog<bool>(this);
        if (!ok) return;
        try
        {
            db.RequestCompactOnNextStart();
            Controls.Widgets.AppNotifications.Info($"Файл «{db.Name}» сожмется при следующем запуске программы.");
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "База «{Name:l}»: сжатие при следующем запуске не заказано", db.Name);
            Notify($"Сжатие файла базы «{db.Name}» не заказано: {ex.Message}");
        }
    }

    // Резервная копия переехала в «Настройки → Резервное копирование»: копии снимает
    // BackupService (по расписанию и кнопкой «Копировать сейчас»), прежней модалки с
    // выбором файла больше нет — папку задает настройка раздела.

    // Потеря смонтированной БД на ходу (сервер выключился, файл удалили): зеркало
    // отключения из настроек, но запись реестра остается — монитор будет ретраить,
    // при возврате файла база оживет сама (очередь → Completed → SyncMountedToUi).
    // Сервер перезагружают целиком, и монитор объявляет базы одного сервера пачкой —
    // пересборка сайдбаров одна на всю пачку (RequestSyncMountedToUi) и уже без мертвых баз:
    // иначе сайдбар читал бы соседние базы на UI-потоке и ждал таймаут каждой из них.
    // Всплывашки нет: статус живет надписью под именем базы (сайдбар, «Управление базой данных»).
    private void OnDatabaseLost(int dbId, string reason)
    {
        var db = _workspace.Detach(dbId);
        if (db is null) return;   // уже размонтирована (гонка с отключением из настроек)
        var name = db.Name;

        // Панель могла открыться по ссылке из другой базы. Не оставляем в ней
        // редактор закрытого контекста и не переносим id записи на запасную базу.
        if (RecordPanel.Shows(db.Constructor)) CloseRecordPanel();
        if (_lastOpened is { } last && (last.DbId == 0 ? _currentConstructorDbId == dbId
                                                       : last.DbId == db.Constructor.MountedBaseId))
            _lastOpened = null;

        if (_currentConstructorDbId == dbId)
        {
            _currentConstructorDbId = _workspace.Default.DbId;
            ConstructorModule.DetachDatabase(_workspace.Default.Constructor);
        }
        // Закрытие — в фоне: Dispose ждет фоновые чистки (до 5 с), а на мертвой сетевой папке
        // это ожидание не должно замораживать окно. Пул подключений к файлу сбрасывается там же —
        // повторное монтирование возьмет свежие хендлы, а не мертвые.
        _ = Task.Run(() => Workspace.Release(db));
        _mountQueue.MarkFailed(dbId, name,
            DbHealthMonitor.LostStatus(reason, DateTime.Now, "переподключится сама"), reason);
        _lostDbIds.Add(dbId);
        RequestSyncMountedToUi();
    }

    // Отложенная пересборка сайдбаров: несколько запросов подряд (пачка потерянных баз одного
    // сервера) сливаются в одну — она выполняется, когда очередь UI-потока дойдет до фоновых
    // задач, то есть после всех уже отправленных OnDatabaseLost.
    private bool _syncRequested;
    private bool _mountRefreshPending;
    private bool _settingsRefreshPending;

    // Срок идет от первого ответа. Медленная база не отодвигает показ уже открытых.
    private void RequestMountRefresh()
    {
        if (_mountRefreshPending) return;
        _mountRefreshPending = true;
        DispatcherTimer.RunOnce(() =>
        {
            if (!_mountRefreshPending || _relationBaseClosed) return;
            SyncMountedToUi(mountsOnly: true);
        }, TimeSpan.FromMilliseconds(180));
    }

    private void RequestSettingsRefresh()
    {
        if (_settingsRefreshPending) return;
        _settingsRefreshPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_settingsRefreshPending || _relationBaseClosed) return;
            _settingsRefreshPending = false;
            _settingsView?.RefreshDatabases();
        }, DispatcherPriority.Background);
    }

    private void RequestSyncMountedToUi()
    {
        if (_syncRequested) return;
        _syncRequested = true;
        Dispatcher.UIThread.Post(() =>
        {
            _syncRequested = false;
            if (!_relationBaseClosed) SyncMountedToUi(mountsOnly: true);
        }, DispatcherPriority.Background);
    }

    // Надпись «снова доступна» под именем вернувшейся базы — во всех сайдбарах баз и в
    // «Управление базой данных», на несколько секунд; затем строка статуса убирается.
    private void ShowReturnedDbStatus(int dbId)
    {
        SetDbStatus(dbId, "снова доступна");
        DispatcherTimer.RunOnce(() => SetDbStatus(dbId, null), ReturnedStatusLifetime);
    }

    private static readonly TimeSpan ReturnedStatusLifetime = TimeSpan.FromSeconds(8);

    private void SetDbStatus(int dbId, string? text)
    {
        foreach (var sidebar in DatabaseSidebars) sidebar.SetDatabaseStatus(dbId, text);
        // Настройкам — если построены; построенные получат накопленные статусы (CreateSettingsModule).
        if (text is null) _dbStatuses.Remove(dbId); else _dbStatuses[dbId] = text;
        _settingsView?.SetDatabaseStatus(dbId, text);
    }

    // Чужие правки в БД (другой пользователь общей базы / другая копия приложения). Экран
    // обновляется тем же путем, что после своих коммитов (FlushLocalChanges → RefreshPlan):
    // правки копятся по базе и применяются одним обновлением на пачку — только к тому, что
    // показывает изменившуюся базу. Раньше каждая порция журнала сама перечитывала боковые
    // панели по всем базам и видимый раздел, а следом то же делал проход автосвязей: правка
    // коллеги в одной базе читала все подключенные базы по нескольку раз.
    private void OnRemoteChanges(DatabaseManager changedDb, IReadOnlyList<ChangePoller.RemoteChange> changes,
                                 Action? update)
    {
        var dbId = changedDb.DbId;
        if (_workspace.Get(dbId) != changedDb) return;
        // Номера не зависят от переименований и одинаковых названий в разных группах.
        // Для старых журналов и структурных правок оставляем безопасную область всей базы.
        var related = changes.Where(c => c.Action != "export" &&
            c.TargetType is "record" or "records" or "field" or "collection" or "group").ToArray();
        if (related.Length != 0)
        {
            var path = changedDb.Constructor.DbPath;
            var linkId = RelationDbResolver.DbIdFor(changedDb.Constructor);
            if (related.Any(c => c.Scope is null))
                QueueRelationChange(new RelationDataChange(path, linkId, RelationDataChange.AnyCollection));
            else foreach (var item in related)
                foreach (var change in item.Scope!.ToChanges(path, linkId)) QueueRelationChange(change);
        }

        // Скрытый раздел перечитает данные при показе, если читал их раньше этого момента
        // (ShowModule → «Задачи»); календарь и конструктор при показе перечитывают всегда.
        _lastChange[dbId] = ChangeBus.Now();

        // События пользователей (присоединение/допуск/права, targetType "user"):
        // перечитать свой снапшот прав и открытую панель администратора — у админа
        // новый пользователь появляется «в моменте», у ожидающего допуск снимает замок
        // без перезапуска. Правку ячеек эти события не трогают.
        if (changes.Any(c => c.TargetType == "user"))
        {
            var wasGranted = changedDb.Permissions.AccessGranted;
            update?.Invoke();
            if (changedDb.Permissions.AccessGranted != wasGranted)
            {
                SyncMountedToUi();   // замок в сайдбарах, наборы БД календаря/задач
                if (changedDb.Permissions.AccessGranted)
                    NotifyInfo($"Администратор подтвердил доступ к базе данных «{changedDb.Name}».");
                else
                    Notify($"Доступ к базе данных «{changedDb.Name}» отозван администратором.");
            }
            _profileView?.OnRemoteUserChanges(dbId);
        }

        // Данные и структура — в копилку. Ввод в ячейке и в панели записи правило бережет само
        // (RefreshPlan.Steps.Retry): перечитывание ждет, остальные части обновляются сразу.
        var data = changes.Where(c => c.TargetType != "user")
            .Select(c => new ChangeBus.Change(c.Action, c.TargetType, c.CollectionName) { Scope = c.Scope }).ToList();
        if (data.Count == 0) return;
        if (_localChanges.Add(changedDb.Path, data, ChangeBus.Now(), remote: true)) ScheduleLocalFlush();
    }

    // ── Свои изменения: единая шина ───────────────────────────────────────────
    //
    // Раздел обновляет себя после собственного действия сам, а другие разделы узнавали о нем
    // через точечные события (CollectionsChanged, RecordValueEdited, …) — и набор их был
    // неполным: правка ячейки в конструкторе не доходила до «Задач», перенос события в
    // календаре — до «Задач» и конструктора, запись из окна расширения — ни до кого, пока
    // человек не переключит раздел или галочку. Поллер чужих правок тут не помощник: свои
    // строки change_log он отбрасывает по UserKey. Поэтому любой коммит в базу из этого
    // процесса поднимает ChangeBus.Committed (см. AppDbContext.NoteSaved), а здесь все
    // сводится к одному правилу: часть экрана перечитывает данные, если читала их РАНЬШЕ
    // последнего коммита (ее DataStamp против момента коммита). Кто сам правил — уже
    // обновился после записи, его отметка новее, и лишней перезагрузки у него нет.
    //
    // На пачку правок приходится одна отправка в диспетчер. Ждем 300 мс тишины,
    // максимум 1,5 с от первого коммита. Редактируемые поля защищает RefreshPlan.
    private readonly ChangeBatch _localChanges = new();
    private DispatcherTimer? _localFlushTimer;
    // Пока человек печатает в ячейке таблицы или в панели записи, их перечитывание ждет.
    private static readonly TimeSpan LocalRetryDelay = TimeSpan.FromSeconds(2);
    // Момент последнего коммита по базе — своего (шина) или чужого (поллер). Раздел, читавший
    // данные раньше него, при показе перечитывает их (ShowModule → «Задачи»).
    private readonly Dictionary<int, long> _lastChange = [];

    private long LastChangeStamp() => _lastChange.Count == 0 ? 0 : _lastChange.Values.Max();

    // Окно свернуто или спрятано в трей: показывать некому, поэтому пачка копится и применяется
    // одним обновлением, когда окно вернется (а не на каждом опросе чужих правок).
    private bool WindowAway => !IsVisible || WindowState == WindowState.Minimized;
    private bool _flushOnShow;
    // Пересчет при сортировке/отборе нужен только для той же открытой таблицы.
    private (int DbId, int? Collection)? _remoteRowsDue;
    private (int DbId, int? Collection) CurrentTable => (_currentConstructorDbId, ConstructorModule.CurrentCollectionId);
    private long _remoteFullReloadAt;

    // С потока записи (UI или фонового), синхронно внутри SaveChanges/Commit: запомнить и
    // уйти — любая работа с базой отсюда была бы реентерабельным вызовом контекста.
    private void OnLocalCommit(string dbPath, IReadOnlyList<ChangeBus.Change> changes)
    {
        // Подсказка календаря о полях-датах — сразу, а не после паузы копилки: раздел, сменивший
        // поля, перечитывается сам, раньше, чем до него дойдет общее обновление.
        if (changes.Any(c => ChangeBus.IsStructural(c.TargetType))) _calendarView?.ForgetCalendarDates();
        NoteDataChanged(dbPath);
        if (_localChanges.Add(dbPath, changes, ChangeBus.Now()))
            Dispatcher.UIThread.Post(ScheduleLocalFlush, DispatcherPriority.Background);
    }

    private void ScheduleLocalFlush()
    {
        _localFlushTimer?.Stop();
        if (_relationChangesClosed || _localChanges.RefreshDelay(ChangeBus.Now()) is not { } delay) return;
        if (WindowAway) { _flushOnShow = true; return; }
        if (delay.TotalMilliseconds < 1) { FlushLocalChanges(); return; }
        if (_localFlushTimer is null)
            _localFlushTimer = new DispatcherTimer(delay, DispatcherPriority.Background, (_, _) => ScheduleLocalFlush());
        else _localFlushTimer.Interval = delay;
        _localFlushTimer.Start();
    }

    private void FlushLocalChanges()
    {
        _localFlushTimer?.Stop();
        if (WindowAway)
        {
            _flushOnShow = HasPendingEditors || !_localChanges.IsEmpty;
            return;
        }
        _flushOnShow = false;
        RetryEditors();
        var batch = _localChanges.Drain();
        if (batch.Any(e => e.Structural)) _calendarView?.ForgetCalendarDates();
        var mounted = _workspace.Mounted;
        var changed = mounted.Where(m => batch.Any(e => string.Equals(e.DbPath, m.Path, StringComparison.OrdinalIgnoreCase)))
                             .Select(m => m.DbId).ToHashSet();
        var round = new RefreshPlan.Round();
        foreach (var entry in batch)
        {
            // База еще монтируется (миграции, сиды) или уже отключена — ее покажет SyncMountedToUi,
            // когда она встанет в рабочее пространство.
            var db = mounted.FirstOrDefault(m =>
                string.Equals(m.Path, entry.DbPath, StringComparison.OrdinalIgnoreCase));
            if (db is null) continue;

            _lastChange[db.DbId] = Math.Max(_lastChange.GetValueOrDefault(db.DbId), entry.Stamp);
            ApplyLocalChanges(db.DbId, entry.Structural, entry.Stamp, remote: entry.Remote,
                hasRemote: entry.HasRemote, changed: changed, round: round);
        }
        var records = batch.Count == 1 && changed.Count == 1 ? batch[0].EditedRecords : null;
        var changedDb = 0;
        if (records is not null && !changed.Contains(_currentConstructorDbId))
        {
            // Здесь нужен постоянный номер базы для связей, а не номер в реестре.
            var origin = _workspace.Get(changed.Single());
            if (origin is null || (changedDb = RelationDbResolver.DbIdFor(origin.Constructor)) <= 0)
                records = null;
        }
        RunRefresh(round, changed, records, changedDb);
    }

    // Перечитать то, что читало данные раньше коммита stamp. Само правило — RefreshPlan (чистое,
    // под тестами), здесь только снимок экрана и выполнение шагов. Повторяемо: пока человек
    // печатает в ячейке таблицы или в панели записи, их перечитывание откладывается и заходит
    // снова — остальные части к тому времени уже свежие (их отметки новее) и не трогаются.
    /// <param name="links">Коммит мог поменять ребра связей: блоку ссылок панели есть что перечитать.
    /// Пересчет автосвязей без изменений (<see cref="FlushRelationChanges"/>) их не меняет.</param>
    /// <param name="remote">Только чужие правки: пересчет всего списка таблицы — с паузой.</param>
    /// <param name="round">Пачка по нескольким базам: здесь перечитываются только боковые панели этой
    /// базы, остальное вызывающий выполнит один раз (<see cref="RunRefresh"/>). Без пачки — сразу.</param>
    private void ApplyLocalChanges(int dbId, bool structural, long stamp, bool links = true, bool remote = false,
                                   bool hasRemote = false, IReadOnlySet<int>? changed = null,
                                   RefreshPlan.Round? round = null)
    {
        if (_workspace.Get(dbId) is not { } db) return;
        if (WindowAway)
        {
            // В том числе отложенный пересчет строк и результат фонового подбора связей.
            _localChanges.Add(db.Path, [new("update", structural ? "field" : "record", null)], stamp, remote);
            _flushOnShow = true;
            return;
        }

        // Своя запись ячейки передвигает DataStamp, хотя соседние строки и структура не прочитаны.
        // Поэтому при чужих правках отметки таблицы и панели не сравниваются, и устаревшими их
        // признает каждая такая база пачки: перечитываются они один раз, в RunRefresh.
        var screen = new RefreshPlan.Screen(
            CommitStamp:             stamp,
            Structural:              structural,
            ActiveModule:            _activeModule,
            CalendarSidebarStamp:    CalendarSidebar.DataStamp,
            TasksSidebarStamp:       TasksSidebar.DataStamp,
            ConstructorSidebarStamp: ConstructorSidebar.DataStamp,
            // Раздел еще не построен — читать ему нечего, он прочитает все при показе.
            CalendarStamp:           _calendarView?.DataStamp ?? long.MaxValue,
            TasksStamp:              _tasksView?.DataStamp ?? long.MaxValue,
            ConstructorShowsDb:      _currentConstructorDbId == dbId && ConstructorModule.IsVisible,
            ConstructorStamp:        hasRemote ? 0 : ConstructorModule.DataStamp,
            CellEditing:             ConstructorModule.IsCellEditing ||
                                     (hasRemote && SharedCellEdits.Busy(CurrentConstructorRepo)),
            RecordPanelShowsDb:      _recordPanelLogicalOpen && (RecordPanel.Shows(db.Constructor)
                                     || RecordPanel.Shown is { } panel && LinksTo(panel.Repo, panel.CollectionId, db)),
            RecordPanelStamp:        hasRemote ? 0 : RecordPanel.DataStamp,
            RecordPanelFocused:      RecordPanel.IsKeyboardFocusWithin ||
                                     SmartBase.ViewModels.ConstructorDb.SharedCellEdits.Busy(db.Constructor),
            RecordPanelBacklinkSource: links && _recordPanelLogicalOpen && RecordPanel.BacklinksWatch(db.Constructor),
            RecordPanelBacklinksStamp: RecordPanel.BacklinksStamp,
            ConstructorLinksDb:      ConstructorModule.IsVisible && _currentConstructorDbId != dbId
                                     && ConstructorModule.CurrentCollectionId is int shown
                                     && _workspace.Get(_currentConstructorDbId) is { } viewDb
                                     && LinksTo(viewDb.Constructor, shown, db));
        var steps = RefreshPlan.After(screen);

        // Сайдбары — раньше разделов: набор галочек читается уже с перестроенного дерева.
        // Перечитывается только эта база — остальные деревья строят из своих снимков.
        if (steps.Has(RefreshPlan.Steps.CalendarSidebar))    CalendarSidebar.Refresh(dbId);
        if (steps.Has(RefreshPlan.Steps.TasksSidebar))       TasksSidebar.Refresh(dbId);
        if (steps.Has(RefreshPlan.Steps.ConstructorSidebar)) ConstructorSidebar.Refresh(dbId);
        // Подсказка календаря «нет полей-дат» опрашивает базы только после правки структуры.
        if (structural && changed is null) _calendarView?.ForgetCalendarDates();

        // Запоминаем только заблокированные части. Общая отметка боковой панели при чтении
        // одной базы не меняется, поэтому повтор всего плана снова читал бы три дерева.
        var waiting = steps.Has(RefreshPlan.Steps.Retry)
            ? RefreshPlan.After(screen with { CellEditing = false, RecordPanelFocused = false })
            : RefreshPlan.Steps.None;
        if (round is not null)
        {
            round.Add(steps, waiting, remote);
            return;
        }
        var single = new RefreshPlan.Round();
        single.Add(steps, waiting, remote);
        RunRefresh(single, changed);
    }

    // Разделы, таблица и панель записи — один раз на пачку, после боковых панелей всех ее баз.
    private void RunRefresh(RefreshPlan.Round round, IReadOnlySet<int>? changed, IReadOnlySet<int>? records = null,
                            int changedDb = 0)
    {
        var steps = round.Run;
        if (steps.Has(RefreshPlan.Steps.Calendar)) _calendarView?.RefreshAfterCommit(CalendarSidebar.GetActiveIds());
        if (steps.Has(RefreshPlan.Steps.Tasks))    _tasksView?.SetActiveIds(TasksSidebar.GetActiveIds(), force: true, changed: changed);

        if (steps.Has(RefreshPlan.Steps.ConstructorFull))      ConstructorModule.Refresh();
        else if (steps.Has(RefreshPlan.Steps.ConstructorRows) &&
                 (records is null || !ConstructorModule.TryRefreshCells(records, changedDb)))
            RefreshConstructorRows(round.RowsRemote);

        if (steps.Has(RefreshPlan.Steps.RecordPanel)) RecordPanel.ReloadFromDb();
        if (steps.Has(RefreshPlan.Steps.RecordPanelBacklinks)) RecordPanel.RefreshBacklinks();

        var waiting = round.Waiting;
        if (steps.Has(RefreshPlan.Steps.Retry))
        {
            if (waiting.Has(RefreshPlan.Steps.ConstructorFull) || waiting.Has(RefreshPlan.Steps.ConstructorRows))
            {
                DeferTable(waiting.Has(RefreshPlan.Steps.ConstructorFull));
            }
            if (waiting.Has(RefreshPlan.Steps.RecordPanel)) _retryPanel = _lastOpened;
            ScheduleEditorRetry();
        }
    }

    private DispatcherTimer? _retryTimer;
    private (int DbId, int? Collection)? _retryTable;
    private (int DbId, int RecordId)? _retryPanel;
    private bool _retryStructure;
    private bool HasPendingEditors => _retryTable.HasValue || _retryPanel.HasValue;

    private void DeferTable(bool full)
    {
        _retryStructure = full || (_retryTable == CurrentTable && _retryStructure);
        _retryTable = CurrentTable;
    }

    private void ScheduleEditorRetry()
    {
        if (!HasPendingEditors || _relationChangesClosed) return;
        _retryTimer ??= new DispatcherTimer(LocalRetryDelay, DispatcherPriority.Background, (_, _) => RetryEditors());
        if (!_retryTimer.IsEnabled) _retryTimer.Start();
    }

    private void RetryEditors()
    {
        _retryTimer?.Stop();
        if (!HasPendingEditors || _relationChangesClosed) return;
        if (WindowAway) { _flushOnShow = true; return; }
        if (!ConstructorModule.IsVisible || _retryTable != CurrentTable) _retryTable = null;
        if (_retryTable.HasValue && !ConstructorModule.IsCellEditing && !SharedCellEdits.Busy(CurrentConstructorRepo))
        {
            _retryTable = null;
            if (_retryStructure) ConstructorModule.Refresh();
            else RefreshConstructorRows(remote: true);
        }
        if (!_recordPanelLogicalOpen || _retryPanel != _lastOpened) _retryPanel = null;
        if (_retryPanel.HasValue && !RecordPanel.IsKeyboardFocusWithin &&
            (RecordPanel.Shown is not { } panel || !SharedCellEdits.Busy(panel.Repo)))
        {
            _retryPanel = null;
            RecordPanel.ReloadFromDb();
        }
        ScheduleEditorRetry();
    }

    // Строки открытой таблицы. Чужая правка при отборе или сортировке пересчитывает весь список не
    // чаще RefreshPlan.RemoteFullReloadGapMs: правки, пришедшие в паузу, применяются одним
    // пересчетом в ее конце. Свое сохранение ячейки не отменяет этот пересчет.
    private void RefreshConstructorRows(bool remote)
    {
        if (remote && ConstructorModule.RowsReloadAll)
        {
            var now = Environment.TickCount64;
            var wait = RefreshPlan.RemoteFullReloadWait(_remoteFullReloadAt, now);
            if (wait > 0)
            {
                if (!_remoteRowsDue.HasValue)
                    DispatcherTimer.RunOnce(ApplyDueRemoteRows, TimeSpan.FromMilliseconds(wait));
                _remoteRowsDue = CurrentTable;
                return;
            }
            _remoteFullReloadAt = now;
        }
        ConstructorModule.RefreshRowsRemote();
    }

    private void ApplyDueRemoteRows()
    {
        var due = _remoteRowsDue;
        _remoteRowsDue = null;
        if (_relationChangesClosed || !ConstructorModule.IsVisible || due != CurrentTable) return;
        DeferTable(full: false);
        RetryEditors();
    }

    // Коллекция другой базы показывает данные этой через свойство «Связь» (названия целей,
    // подстановки, сводки). Ответ — по списку свойств-связей в памяти (проход автосвязей); пока
    // списка нет, считаем, что показывает: лишнее чтение лучше устаревших строк. Цепочки через
    // третью базу (подстановка подстановки) не учитываются.
    private static bool LinksTo(ConstructorRepository view, int collectionId, DatabaseManager changed)
    {
        if (ReferenceEquals(view, changed.Constructor)) return false;
        var link = RelationDbResolver.DbIdFor(changed.Constructor);
        return link > 0 && ConstructorRepository.LinksTo(view.DbPath, collectionId, link) != false;
    }

    // Сообщение человеку — карточка в правом верхнем углу окна (AppNotifications), стопкой с
    // остальными, сама гаснет. Тем же путем идут ошибки записи (DbErrors). Статус доступности
    // базы сюда НЕ идет — он живет надписью под именем базы в сайдбаре и в «Управление базой
    // данных» (MountQueue + DbHealthMonitor.LostStatus).
    private static void Notify(string message)     => Controls.Widgets.AppNotifications.Error(message);
    private static void NotifyInfo(string message) => Controls.Widgets.AppNotifications.Info(message);

    // Заглушки немонтированных БД для сайдбаров (очередь/обновление/недоступна).
    private List<Controls.Components.PendingDb> PendingDbs()
    {
        var postgresIds = _workspace.Registry.GetAll().Where(d => d.IsPostgres)
            .Select(d => d.Id).ToHashSet();
        return _mountQueue.Pending()
            .Select(s => new Controls.Components.PendingDb(
                s.DbId, s.Name, s.Text, s.State == MountQueue.ItemState.Failed,
                postgresIds.Contains(s.DbId)))
            .ToList();
    }

    // Допущенные БД: календарь, цели переноса и списки диалогов видят только их.
    // Недопущенные (замок) показывает лишь сайдбар конструктора.
    private List<DatabaseManager> GrantedDbs() =>
        _workspace.Mounted.Where(m => m.Permissions.AccessGranted).ToList();

    // Метку и доступ сверяем на каждом тике. По неизменным базам берем из кеша
    // только начала событий, без временных галок боковой панели календаря.
    private NotificationScheduler.Decision CollectDueEvents(DateTime from, DateTime now, int maxBanners)
    {
        // Сначала очередь, затем смонтированные базы. Завершившееся между этими
        // двумя снимками подключение будет обработано уже в этом проходе.
        var pending = _mountQueue.Pending().Select(m => m.DbId).ToArray();
        return _dueEvents.Decide(GrantedDbs(), DataVersion, from, now, maxBanners, pending);
    }

    // Счет правок базы — свои коммиты (шина) и чужие правки (поллер); с любого потока. По нему
    // служба уведомлений решает, перечитывать ли базу (DueEventCache, TaskEventReader).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _dataVersions =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly DueEventCache _dueEvents = new();
    private void NoteDataChanged(string dbPath) => _dataVersions.AddOrUpdate(dbPath, 1, (_, v) => v + 1);
    private long DataVersion(DatabaseManager db) => _dataVersions.GetValueOrDefault(db.Path);

    // Клик по уведомлению: вынести окно на передний план и показать запись с кнопкой «Принято».
    private void OnNotificationClicked(Core.Models.CalendarRecord record)
    {
        Show();   // покажет окно, если оно было скрыто фоновым режимом
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        // Значок гаснет: активация окна = «увидел» (Activated может не прийти при программном Activate).
        _notifications.NotifyWindowActivated();
        _ = new NotificationRecordDialog(record).ShowDialog(this);
    }

    // Клик по уведомлению задачи: окно на передний план, раздел «Задачи» и карточка этой
    // задачи — тот же диалог, что по двойному клику в списке (правка, перенос, удаление).
    private void OnTaskNotificationClicked(Core.Models.TaskEvent e)
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        _notifications.NotifyWindowActivated();

        // Переключаем раздел ТЕМ ЖЕ путем, что и кнопка панели активности, иначе подсветка
        // кнопки разъедется с показанным разделом.
        ActivityBarControl.SetModuleActive("tasks");
        ShowModule("tasks");
        _ = TasksModule.OpenTaskAsync(e.DbId, e.RecordId, e.CollectionId, e.ExecFieldId);
    }

    // ── Фоновый режим и значок в трее/меню-баре ──────────────────────────────────

    private void InitBackgroundMode()
    {
        _backgroundEnabled = AppSettings.LoadBackgroundEnabled();
        SetupTray();
        if (_tray is not null) _tray.IsVisible = _backgroundEnabled;
        // Состояние службы без окна — в журнал: вместе с записью о запуске это ответ на вопрос
        // «программа вообще работала в это время и должна ли была прятаться в трей».
        if (_backgroundEnabled)
            Log.Information(_tray is not null
                ? "Фоновый режим включен: значок в трее создан, закрытие окна прячет программу"
                : "Фоновый режим включен в настройках, но значок в трее недоступен — закрытие окна завершит программу");

        InitGlobalShortcuts();
        InitTitleBar();
        InitDataSearch();
    }

    /// <summary>
    /// Сочетания, действующие во всем окне: выход, масштаб интерфейса и создание коллекций и
    /// групп. Все — из реестра действий, поэтому переназначаются в «Настройки → Сочетания
    /// клавиш». Действия с модификаторами текст не печатают, но создание и дублирование все
    /// равно пропускаем мимо полей ввода: в поле пользователь работает с текстом.
    ///
    /// ⌘Q на macOS приходит штатным меню Avalonia (CloseReason=ApplicationShutdown) и завершает
    /// программу независимо от этой настройки.
    /// </summary>
    private void InitGlobalShortcuts()
    {
        KeyDown += (_, e) =>
        {
            if (e.Handled) return;

            if (ShortcutSettings.Matches("app.quit", e)) { QuitExplicit(); e.Handled = true; return; }

            if (ShortcutSettings.Matches("app.zoomIn", e))  { Scaling.ZoomIn();  e.Handled = true; return; }
            if (ShortcutSettings.Matches("app.zoomOut", e)) { Scaling.ZoomOut(); e.Handled = true; return; }
            if (ShortcutSettings.Matches("app.zoomReset", e))
            {
                Scaling.SetScale(AppSettings.ScaleDefault);
                e.Handled = true;
                return;
            }
            // Поиск по данным открывается отовсюду, в том числе из поля ввода; открытый — получает фокус.
            if (ShortcutSettings.Matches("app.dataSearch", e)) { OpenDataSearch(); e.Handled = true; return; }

            // Дальше — действия дерева коллекций: в том разделе, чье дерево сейчас на экране,
            // и не поверх поля ввода.
            if (ActiveSidebarTree() is not { } tree || IsTextInputFocused(e)) return;

            // Клавишу забираем пометкой: календарь и задачи слушают окно с handledEventsToo и
            // обработанное событие тоже видят.
            if (ShortcutSettings.Matches("sidebar.createCollection", e))
            {
                tree.CreateCollectionShortcut();
                KeyClaim.Claim(e);
            }
            else if (ShortcutSettings.Matches("sidebar.createGroup", e))
            {
                tree.CreateGroupShortcut();
                KeyClaim.Claim(e);
            }
            else if (ShortcutSettings.Matches("sidebar.duplicateCollection", e))
            {
                if (tree.DuplicateSelectionShortcut()) KeyClaim.Claim(e);
            }
        };
    }

    /// <summary>
    /// Дерево коллекций текущего раздела. Конструктор, календарь и задачи
    /// показывают одни и те же коллекции с одним и тем же
    /// меню, поэтому клавиши «Создать коллекцию»/«Создать группу»/«Дублировать» работают в
    /// каждом. В разделах со своим сайдбаром (настройки, профиль) коллекций нет —
    /// там null.
    /// </summary>
    private SidebarTree? ActiveSidebarTree() => _activeModule switch
    {
        "constructor" => ConstructorSidebar,
        "calendar"    => CalendarSidebar,
        "tasks"       => TasksSidebar,
        _             => null,
    };

    private static bool IsTextInputFocused(KeyEventArgs e) =>
        e.Source is TextBox or AutoCompleteBox
        || (e.Source is Visual v && v.FindAncestorOfType<TextBox>() is not null);

    // Значок в системной области с меню «Открыть»/«Выход». Иконка — та же, что у окна (icon.ico).
    private void SetupTray()
    {
        if (Application.Current is null) return;
        try
        {
            var open = new NativeMenuItem("Открыть SmartBase");
            open.Click += (_, _) => ShowFromTray();
            var quit = new NativeMenuItem("Выход");
            quit.Click += (_, _) => QuitExplicit();
            var menu = new NativeMenu();
            menu.Items.Add(open);
            menu.Items.Add(quit);

            _tray = new TrayIcon
            {
                Icon        = LoadAppIcon(),
                ToolTipText = AppSettings.DisplayName,
                IsVisible   = false,
                Menu        = menu,
            };
            _tray.Clicked += (_, _) => ShowFromTray();
            TrayIcon.SetIcons(Application.Current, new TrayIcons { _tray });
        }
        catch (Exception ex)
        {
            // Трей недоступен (напр. GNOME без расширения) — остаются запасные пути, но без
            // значка крестик закрывает программу, а не прячет, и напоминания при закрытом окне
            // не придут. Снаружи это ничем не видно — только по этой записи.
            Log.Warning(ex, "Значок в трее не создан — закрытие окна будет завершать программу, уведомления при закрытом окне приходить не будут");
        }
    }

    private static WindowIcon? LoadAppIcon()
    {
        try
        {
            using var s = AssetLoader.Open(new Uri("avares://SmartBase/Assets/Branding/icon.ico"));
            return new WindowIcon(s);
        }
        catch { return null; }
    }

    // Пункт трея «Открыть» / клик по значку: вернуть и активировать окно.
    private void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        _notifications.NotifyWindowActivated();
    }

    // Автопроверка обновления — ОДИН раз за сессию. Показ окна из трея — это повторный
    // Window.Show(), а он снова поднимает Opened, поэтому одного вызова из обработчика мало.
    private async Task CheckUpdatesOnceAsync()
    {
        if (_updateChecked) return;
        _updateChecked = true;   // ставим ДО await — второй вход не должен начать вторую проверку
        // Проверка идет без раздела настроек; он нужен, только если обновление нашлось (окно
        // «Обновить» и загрузка). Итог проверки раздел покажет, когда его откроют.
        if (await Views.Settings.SettingsView.CheckForUpdatesOnStartupAsync())   // не бросает
            await SettingsModule.StartFoundUpdateAsync();
    }

    private void ReleaseInBackground(int dbId)
    {
        if (_workspace.Detach(dbId) is { } db) _ = Task.Run(() => Workspace.Release(db));
    }

    // Явный выход (трей «Выход», Ctrl+Q): не скрывать окно, а завершить приложение.
    private async void QuitExplicit()
    {
        if (_confirmingClose) return;
        ConstructorModule.CommitCellEdit();
        if (!await ConfirmDraftsAsync()) return;
        _explicitQuit = true;
        Program.ExitReason = "выход из трея или Ctrl+Q";
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }

    // Тумблер «Фоновый режим»: показать/скрыть значок; при выключении вернуть окно, чтобы оно
    // не осталось скрытым без точки возврата.
    private void OnBackgroundChanged(bool on)
    {
        _backgroundEnabled = on;
        // Редкое действие, меняющее поведение всей программы после закрытия окна, — в журнал.
        Log.Information("Фоновый режим {State:l} в настройках{Tray:l}",
                        on ? "включен" : "выключен",
                        on && _tray is null ? " — значок в трее недоступен, режим не заработает" : "");
        if (_tray is not null) _tray.IsVisible = on;
        // Значок создать не удалось: прятать окно мы не станем (возвращать нечем), и человек
        // должен знать, что тумблер в его системе ничего не даст, — иначе он рассчитывает на
        // напоминания при закрытом окне, а их не будет.
        else if (on)
            _ = ConfirmDialog.Info(
                "Значок в системной области недоступен в этой системе, поэтому фоновый режим не заработает: " +
                "при закрытии окна программа завершится как обычно, и напоминания приходить не будут.")
                .ShowDialog(this);
        if (!on && !IsVisible) ShowFromTray();
    }

    // База переименована окном настроек базы — из «Настроек» или из менеджера паролей
    // (шестеренка у пароля сервера PostgreSQL). Реестр уже обновлен: меняем имя смонтированной
    // БД на месте и перечитываем сайдбары, без ремаунта. SyncMountedToUi заодно перечитывает
    // список баз в «Настройках» из реестра, так что новое имя видно и там. Один обработчик на
    // оба источника: копия разошлась бы с оригиналом при первой правке.
    private void OnDatabaseRenamed(object? sender, (int Id, string Name) e)
    {
        if (_workspace.Get(e.Id) is { } renamed) renamed.Name = e.Name;
        SyncMountedToUi();
    }

    // Боковые панели-деревья баз: состояние монтирования и чужие структурные изменения
    // обновляются одним обходом. Конструктор видит все смонтированные базы,
    // календарь и задачи — только базы с допуском.
    private Controls.Components.SidebarTree[] DatabaseSidebars =>
        [ConstructorSidebar, CalendarSidebar, TasksSidebar];

    // Пересобрать боковые панели и обновить набор БД календаря после монтирования/
    // размонтирования/получения допуска. Немонтированные БД очереди показываются
    // заглушками со статусом во всех сайдбарах баз.
    private void SyncMountedToUi(bool mountsOnly = false)
    {
        _mountRefreshPending = _settingsRefreshPending = false;
        HookPermissionEvents();
        QueueRelationBaseMigration();
        QueueAllRelationRefreshes(mountsOnly: true);
        QueueRelationIntegrityChecks();
        var pending = PendingDbs();
        var mounted = _workspace.Mounted;
        var granted = mounted.Where(m => m.Permissions.AccessGranted).ToList();
        ConstructorSidebar.InitializeWorkspace(mounted, Controls.Components.SidebarMode.Constructor, pending, mountsOnly);
        CalendarSidebar.InitializeWorkspace(granted, Controls.Components.SidebarMode.Calendar, pending, mountsOnly);
        TasksSidebar.InitializeWorkspace(granted, Controls.Components.SidebarMode.Tasks, pending, mountsOnly);
        _calendarView?.SetDatabases(granted, CalendarSidebar.GetActiveIds());
        _tasksView?.SetDatabases(granted, TasksSidebar.GetActiveIds());
        ConstructorModule.SetDatabases(granted);
        _settingsView?.RefreshDatabases();   // обновить статус «подключена/не подключена»
        _profileView?.OnDatabasesChanged();  // история — только базы с допуском, панель администратора — свои базы
        if (_recordPanelLogicalOpen) RecordPanel.RefreshBacklinks();   // ссылки из подключенной или отключенной базы
    }

    // ── Живой состав пользователей базы ───────────────────────────────────────
    //
    // Пользователи базы — источник опций типа свойства «пользователь» (исполнитель
    // задачи, «Назначил», любые user-поля коллекции). Состав меняется на ходу:
    // сосед присоединился к базе, администратор допустил/отозвал допуск, кто-то
    // сменил ФИО. PermissionService.Changed — единый сигнал обеих сторон: у админа
    // он приходит от его же действия в панели, у остальных — из поллера чужих правок
    // (OnRemoteChanges → Reload). По нему перечитываем открытые списки, чтобы
    // выпадающие не приходилось «оживлять» перезапуском.
    private readonly HashSet<DatabaseManager> _permHooked = [];

    private void HookPermissionEvents()
    {
        // База размонтирована (отключили/потеряли) — забываем: при повторном
        // монтировании будет новый DatabaseManager со своим сервисом прав.
        _permHooked.RemoveWhere(db => _workspace.Get(db.DbId) != db);

        foreach (var db in _workspace.Mounted)
        {
            if (!_permHooked.Add(db)) continue;
            var dbId = db.DbId;
            db.Permissions.Changed += (_, _) =>
                Dispatcher.UIThread.Post(() =>
                {
                    if (_relationBaseClosed || _workspace.Get(dbId) != db) return;
                    NoteDataChanged(db.Path);
                    OnDbUsersChanged(dbId);
                });
        }
    }

    // Состав пользователей/прав базы изменился: обновить то, что уже построено.
    // Таблица конструктора и панель записи перечитывают опции при построении
    // редактора сами (ConstructorRepository.GetUserOptions) — им нужен только
    // повод перерисоваться, а задачи держат список исполнителей быстрого добавления.
    private void OnDbUsersChanged(int dbId)
    {
        if (_workspace.Get(dbId) is not { } db) return;
        QueueRelationIntegrityChecks(force: true);

        // Право просмотра коллекции рисуется замком в сайдбаре конструктора: выдали или
        // отобрали — дерево этой базы должно перестроиться без перезапуска.
        ConstructorSidebar.Refresh(dbId);

        CalendarSidebar.Refresh(dbId);
        TasksSidebar.Refresh(dbId);
        _calendarView?.ForgetCalendarDates();
        _calendarView?.SetActiveIds(CalendarSidebar.GetActiveIds());
        _tasksView?.SetActiveIds(TasksSidebar.GetActiveIds(), force: true);
        DataSearch.RefreshSources();
        ConstructorModule.CheckAccess(db.Constructor);
        if (_recordPanelLogicalOpen && RecordPanel.Shown is { } panel && ReferenceEquals(panel.Repo, db.Constructor))
        {
            if (!panel.Repo.CanView(panel.CollectionId)) CloseRecordPanel();
            else RecordPanel.RefreshPermissions();
        }
        // Права любой базы решают, какие ссылки на запись видны: закрытая коллекция-источник
        // пропадает из блока ссылок без перезапуска.
        if (_recordPanelLogicalOpen && RecordPanel.Shows(_workspace.Get(dbId)?.Constructor)) RecordPanel.ReloadFromDb();
        else if (_recordPanelLogicalOpen) RecordPanel.RefreshBacklinks();
    }

    // Клик по запертой базе в сайдбаре — это и есть просьба о доступе. Включен доступ по
    // паролю — диалог ввода (верный пароль дает допуск сразу), выключен или пароля нет —
    // пояснение про подтверждение администратором.
    private readonly HashSet<DatabaseManager> _accessRequests = [];

    private async Task RequestDatabaseUnlock(int dbId)
    {
        var db = _workspace.Get(dbId);
        if (db is null || !_accessRequests.Add(db)) return;
        try { await RequestDatabaseUnlockAsync(db); }
        finally { _accessRequests.Remove(db); }
    }

    private async Task RequestDatabaseUnlockAsync(DatabaseManager db)
    {
        bool Current() => !_relationBaseClosed && _workspace.Get(db.DbId) == db;
        var number = db.Constructor.MountedBaseId;
        try
        {
            var access = await db.Permissions.RunIsolatedAsync(number, service =>
            {
                service.RequestAccess();
                return service.PasswordAccess;
            }, write: true);
            if (!Current() || !access.Apply(false)) return;
        }
        catch (Exception ex) when (DbErrors.Handle(ex, db.Constructor.DbPath)) { return; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Warning("Запрос доступа не выполнен ({ErrorType})", ex.GetType().Name);
            if (Current()) Notify("Не удалось проверить доступ к базе. Повторите попытку позже.");
            return;
        }

        if (db.Permissions.AccessGranted) { SyncMountedToUi(); return; }
        if (!IsVisible) return;

        if (db.Permissions.PasswordAccess)
        {
            await PasswordDialog
                .ForUnlockAsync(db.Name, async password =>
                {
                    const string changed = "Подключение или права изменились. Откройте базу заново.";
                    if (!Current()) return changed;
                    try
                    {
                        var result = await db.Permissions.RunIsolatedAsync(number, p => p.Unlock(password), write: true);
                        if (!Current() || !result.Apply(result.Value.Length == 0)) return changed;
                        if (result.Value.Length == 0) SyncMountedToUi();
                        return result.Value;
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        DbErrors.HandleRead(ex, db.Constructor.DbPath);
                        return "Не удалось проверить пароль. Проверьте доступность базы.";
                    }
                })
                .ShowDialog<bool>(this);
        }
        else
        {
            await ConfirmDialog.Info(
                $"База данных «{db.Name}» станет доступна после подтверждения администратором. " +
                "Запрос на доступ уже отправлен и виден администратору в панели администратора. " +
                "Как только доступ подтвердят, база откроется сама.")
                .ShowDialog(this);
        }
    }

    private void ShowModule(string module)
    {
        // Старый или удаленный раздел не должен открывать пустой экран.
        if (module is not ("settings" or "profile")
            && ViewCatalog.IndexOf(ViewCatalog.ScopeNavigation, module) < 0)
        {
            module = AppSettings.StartupModuleDefault;
            ActivityBarControl.SetModuleActive(module);
        }

        // Порог медленности: раздел, который открывался дольше Diag.UiOpen, попадает в журнал.
        _sectionTimer.Start(ModuleTitle(module));

        _activeModule = module;

        // Разделы, которые строит первый показ: видимым — построить, прочим — скрыть построенные.
        ShowSection(_calendarView,   () => CalendarModule,   module == "calendar");
        ShowSection(_settingsView,   () => SettingsModule,   module == "settings");
        ShowSection(_tasksView,      () => TasksModule,      module == "tasks");
        ShowSection(_extensionsView, () => ExtensionsModule, module == "extensions");
        ShowSection(_profileView,    () => ProfileModule,    module == "profile");
        // Видимость ConstructorModule зависит еще и от _collectionOpen — ее ставит ApplyColumns.

        if (module == "calendar")
        {
            CalendarSidebar.IsVisible    = _sidebarOpen;
            ConstructorSidebar.IsVisible = false;
            CalendarSidebar.Refresh();
            CalendarModule.SetActiveIds(CalendarSidebar.GetActiveIds());
        }
        else if (module == "tasks")
        {
            CalendarSidebar.IsVisible    = false;
            ConstructorSidebar.IsVisible = false;
            TasksSidebar.IsVisible       = _sidebarOpen;
            TasksSidebar.Refresh();
            // С прошлого чтения раздела в базах что-то коммитили (правка в конструкторе или
            // календаре, запись расширения, чужая правка) — перечитать, даже если галочки те же.
            TasksModule.SetActiveIds(TasksSidebar.GetActiveIds(),
                                     force: RefreshPlan.IsStale(TasksModule.DataStamp, LastChangeStamp()));
        }
        else if (module == "constructor")
        {
            CalendarSidebar.IsVisible    = false;
            ConstructorSidebar.IsVisible = _sidebarOpen;
            ConstructorSidebar.Refresh();
            ConstructorModule.Refresh();
            // Синхронизируем кнопки-тогглы с восстановленным состоянием.
            ConstructorModule.SetRecordPanelOpen(_recordPanelLogicalOpen);
            RecordPanel.SetCollectionPanelOpen(_collectionOpen);
        }
        else if (module == "settings") // собственный сайдбар со списком разделов, без панели записи
        {
            CalendarSidebar.IsVisible    = false;
            ConstructorSidebar.IsVisible = false;
            SettingsSidebar.IsVisible    = _sidebarOpen;
            SettingsModule.ShowCategory(SettingsSidebar.SelectedKey);
        }
        else if (module == "profile") // собственный сайдбар со списком разделов, без панели записи
        {
            CalendarSidebar.IsVisible    = false;
            ConstructorSidebar.IsVisible = false;
            ProfileSidebar.IsVisible     = _sidebarOpen;
            ProfileModule.ShowCategory(ProfileSidebar.SelectedKey);
        }
        else // extensions — собственный сайдбар со списком расширений, без панели записи
        {
            CalendarSidebar.IsVisible    = false;
            ConstructorSidebar.IsVisible = false;
            ExtensionsSidebar.IsVisible  = _sidebarOpen;
            SyncExtensionsSidebar();
            ExtensionsModule.ShowExtension(ExtensionsSidebar.SelectedKey);
        }

        // Сайдбары мета-разделов и задач видны только в своем режиме.
        if (module != "tasks")      TasksSidebar.IsVisible      = false;
        if (module != "settings")   SettingsSidebar.IsVisible   = false;
        if (module != "extensions") ExtensionsSidebar.IsVisible = false;
        if (module != "profile")    ProfileSidebar.IsVisible    = false;

        ApplyColumns();
        _sectionTimer.AfterLayout(this, () =>
        {
            if (module == "settings") _settingsView?.UpdateOpeningTimes();
        });
    }

    // Список расширений в сайдбаре = видимые пункты каталога. Зовется при старте и при каждом
    // заходе в раздел: галочки правятся в другом разделе («Настройки → Расширения»), а сайдбар
    // расширений в это время скрыт — значит перестроить его достаточно к моменту показа.
    //
    // Пересобираем ТОЛЬКО при смене состава: SetItems перерисовывает строки и сбрасывает выбор
    // на первый пункт, а заход в раздел — частое действие. Выбранное расширение переживает
    // перестройку, если осталось видимым.
    // Разделы профиля — тем же приемом, что и список расширений: набор не изменился — сайдбар не
    // трогаем, иначе выбор раздела прыгал бы под руками при каждом обновлении.
    private void SyncProfileSidebar()
    {
        var visible = ProfileRegistry.All;
        var keys    = visible.Select(c => c.Key).ToList();
        if (keys.SequenceEqual(_profileKeys, StringComparer.Ordinal)) return;

        var previous = ProfileSidebar.SelectedKey;
        _profileKeys = keys;
        ProfileSidebar.SetItems(visible.Select(c => new SidebarListItem(c.Key, c.Label, c.Icon)));

        // Возвращаем прежний раздел, если он остался в списке.
        if (keys.Contains(previous, StringComparer.Ordinal)) ProfileSidebar.Select(previous);
        else if (_profileView is { IsVisible: true } profile) profile.ShowCategory(ProfileSidebar.SelectedKey);
    }

    private void SyncExtensionsSidebar()
    {
        var visible = ViewCatalog.Visible(ViewCatalog.ScopeExtensions);
        var keys    = visible.Select(v => v.Key).ToList();
        if (keys.SequenceEqual(_extensionKeys, StringComparer.Ordinal)) return;

        var previous = ExtensionsSidebar.SelectedKey;
        _extensionKeys = keys;
        ExtensionsSidebar.SetItems(visible.Select(v => new SidebarListItem(v.Key, v.Label, ExtensionsIcon)));
        if (keys.Contains(previous, StringComparer.Ordinal)) ExtensionsSidebar.Select(previous);
    }

    private void OnSidebarToggled(bool isOpen)
    {
        _sidebarOpen = isOpen;

        if (_activeModule == "calendar")
            CalendarSidebar.IsVisible = isOpen;
        else if (_activeModule == "tasks")
            TasksSidebar.IsVisible = isOpen;
        else if (_activeModule == "constructor")
            ConstructorSidebar.IsVisible = isOpen;
        else if (_activeModule == "settings")
            SettingsSidebar.IsVisible = isOpen;
        else if (_activeModule == "profile")
            ProfileSidebar.IsVisible = isOpen;
        else // extensions
            ExtensionsSidebar.IsVisible = isOpen;

        ApplyColumns();
    }

    // Запоминаем последнюю ширину сайдбара, чтобы вернуть ее при повторном открытии
    private double _lastSidebarWidth = 252;

    private const double SidebarMin = 180;
    private const double SidebarMax = 500;
    // Наименьшая ширина коллекции между сайдбаром и страницей записи — та же, что у страницы
    // записи. Ручки сайдбара и записи дальше не тянутся, а узкое окно сначала сужает страницу
    // записи, потом сайдбар (до их наименьших ширин). Раньше коллекция сжималась в ноль, а
    // колонки правее уезжали за край окна вместе с содержимым записи.
    private const double ContentMin = AppSettings.RecordPanelWidthMin;

    // Колонки RootGrid (см. MainWindow.axaml).
    private const int ColRail    = 0;
    private const int ColSidebar = 1;
    private const int ColContent = 3;
    private const int ColGap     = 4;
    private const int ColRecord  = 5;

    private const double PaneGap = 6;    // поле окна и зазор между панелями
    private const double Rail    = 50;   // ширина ActivityBar

    // Единая точка раскладки панелей (сайдбар | контент | правая панель) и обеих ручек
    // ресайза. Вызывается при любом изменении состояния панелей. Колонки Grid сами
    // учитывают ширину открытого сайдбара: контент/правая панель растягиваются на остаток.
    //
    //   разделы  — поле, ActivityBar и линия до сайдбара; линии нет, когда сайдбар закрыт
    //   сайдбар  — пиксельная ширина при открытии, 0 при закрытии
    //   контент  — Star (растягивается), либо 0 когда коллекция скрыта
    //   зазор    — есть только когда контент и правая панель открыты одновременно
    //   запись   — пиксельная при открытом контенте; Star когда коллекция скрыта; 0 когда закрыта
    //
    // Правая колонка принадлежит странице записи конструктора.
    private void ApplyColumns()
    {
        var cols = RootGrid.ColumnDefinitions;
        var inConstructor = _activeModule == "constructor";
        var collection = !inConstructor || _collectionOpen;
        var record     = inConstructor && _recordPanelLogicalOpen;

        cols[ColRail].Width          = new GridLength(PaneGap + Rail + (_sidebarOpen ? 1 : 0));
        cols[ColSidebar].MinWidth    = _sidebarOpen ? SidebarMin : 0;
        cols[ColSidebar].MaxWidth    = _sidebarOpen ? SidebarMax : 0;
        cols[ColSidebar].Width       = new GridLength(_sidebarOpen ? _lastSidebarWidth : 0);

        var beside = collection && record;   // обе панели открыты
        cols[ColContent].Width  = collection ? GridLength.Star : new GridLength(0);
        cols[ColGap].Width      = new GridLength(beside ? PaneGap : 0);
        cols[ColRecord].MinWidth = beside ? AppSettings.RecordPanelWidthMin : 0;
        cols[ColRecord].MaxWidth = beside ? AppSettings.RecordPanelWidthMax : double.PositiveInfinity;
        cols[ColRecord].Width    = beside     ? new GridLength(_recordPanelWidth)
                                 : collection ? new GridLength(0)
                                              : GridLength.Star;

        // ── Видимость блоков ──
        SidebarSeparator.IsVisible  = _sidebarOpen;
        SidebarHost.IsVisible       = _sidebarOpen;
        ModulesShade.IsVisible      = collection;
        ModulesPane.IsVisible       = collection;
        ConstructorModule.IsVisible = inConstructor && collection;
        RecordShade.IsVisible       = record;
        RecordPane.IsVisible        = record;
        RecordPanel.IsVisible       = record;

        // ── Ручки ресайза ──
        ResizeGrip.IsVisible       = _sidebarOpen;
        // Правой панели — только когда контент и панель открыты одновременно (граница между ними).
        RecordResizeGrip.IsVisible = beside;
        FitColumns();
        ConstructorModule.RedrawOpenRecord();
    }

    // Коллекция открыта (колонка «*»): прочие колонки — в пикселях.
    private bool CollectionShown => _activeModule != "constructor" || _collectionOpen;
    private bool RecordBeside => CollectionShown && _activeModule == "constructor" && _recordPanelLogicalOpen;

    // Сумма пиксельных колонок, кроме сайдбара и записи: поля, ActivityBar, линия и зазоры.
    private double FixedColumnsWidth()
    {
        var cols = RootGrid.ColumnDefinitions;
        var sum = 0d;
        for (var i = 0; i < cols.Count; i++)
            if (i != ColSidebar && i != ColContent && i != ColRecord && cols[i].Width.IsAbsolute) sum += cols[i].Width.Value;
        return sum;
    }

    // Ширины сайдбара и страницы записи — запомненные (их задал человек), но так, чтобы коллекции
    // осталось не меньше ContentMin: сначала уступает страница записи, потом сайдбар. Запомненные
    // ширины не меняются: окно снова расширили — панели вернулись к своим.
    private void FitColumns()
    {
        var total = RootGrid.Bounds.Width;
        if (total <= 0 || !CollectionShown) return;
        var cols = RootGrid.ColumnDefinitions;
        var sidebar = _sidebarOpen ? _lastSidebarWidth : 0;
        double record = RecordBeside ? _recordPanelWidth : 0;
        var over = FixedColumnsWidth() + sidebar + record + ContentMin - total;
        if (over > 0 && RecordBeside)
        {
            var cut = Math.Min(over, record - AppSettings.RecordPanelWidthMin);
            if (cut > 0) { record -= cut; over -= cut; }
        }
        if (over > 0 && _sidebarOpen)
        {
            var cut = Math.Min(over, sidebar - SidebarMin);
            if (cut > 0) sidebar -= cut;
        }
        if (_sidebarOpen && cols[ColSidebar].Width.Value != sidebar) cols[ColSidebar].Width = new GridLength(sidebar);
        if (RecordBeside && cols[ColRecord].Width.Value != record) cols[ColRecord].Width = new GridLength(record);
    }

    // Сколько может занять сайдбар или страница записи при нынешней ширине другой панели, чтобы
    // коллекции осталось ContentMin.
    private double RoomFor(int column)
    {
        var cols = RootGrid.ColumnDefinitions;
        var other = column == ColSidebar
            ? (RecordBeside ? cols[ColRecord].Width.Value : 0)
            : (_sidebarOpen ? cols[ColSidebar].Width.Value : 0);
        return RootGrid.Bounds.Width - FixedColumnsWidth() - other - ContentMin;
    }

    // ── Перетаскивание ручки-блока для изменения ширины сайдбара ─────────────────

    private bool   _gripDragging;
    private double _gripStartX;
    private double _gripStartWidth;

    private void OnGripPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        var col = RootGrid.ColumnDefinitions[ColSidebar];
        _gripDragging   = true;
        _gripStartX     = e.GetPosition(RootGrid).X;
        _gripStartWidth = col.Width.IsAbsolute ? col.Width.Value : col.ActualWidth;
        e.Pointer.Capture((Avalonia.Input.IInputElement?)sender);
        e.Handled = true;
    }

    private void OnGripMoved(object? sender, Avalonia.Input.PointerEventArgs e)
    {
        if (!_gripDragging) return;

        var dx       = e.GetPosition(RootGrid).X - _gripStartX;
        var newWidth = Math.Clamp(_gripStartWidth + dx, SidebarMin, Math.Max(SidebarMin, Math.Min(SidebarMax, RoomFor(ColSidebar))));

        var col = RootGrid.ColumnDefinitions[ColSidebar];
        col.Width = new Avalonia.Controls.GridLength(newWidth, Avalonia.Controls.GridUnitType.Pixel);
        _lastSidebarWidth = newWidth;
    }

    private void OnGripReleased(object? sender, Avalonia.Input.PointerReleasedEventArgs e)
    {
        _gripDragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    // ── Правая панель «Страница записи» ─────────────────────────────────────────

    private int  _recordPanelWidth       = AppSettings.RecordPanelWidthDefault;
    // Логическое состояние панели — относится только к конструктору. В календаре панель
    // всегда физически скрыта, но при возврате в конструктор восстанавливаем это значение.
    private bool _recordPanelLogicalOpen;
    // Последняя открытая запись — нужна toggle-кнопке в навбаре коллекции,
    // чтобы повторно открыть ту же запись после закрытия панели.
    // Последняя открытая в панели запись — ВМЕСТЕ с ее базой (DbId=0 — текущая). База обязательна:
    // переоткрытие по toggle навбара иначе теряло бы ее и искало межбазовую запись в текущей БД.
    private (int DbId, int RecordId)? _lastOpened;
    private long _recordRequest;

    private int? FirstRecordIdOfCurrentCollection()
    {
        var cid = ConstructorModule.CurrentCollectionId;
        if (cid is null) return null;
        // Одна строка сиком по индексу (CollectionId, Position), а не вся коллекция ради первого
        // Id, как было: на больших коллекциях это секунды и память, а NULL в «Названии» старой
        // записи ронял приложение из EF-проекции (raw-читатель страниц терпит NULL).
        var repo = CurrentConstructorRepo;
        try
        {
            return repo.GetRecordsPageAfter(cid.Value, null, null, 1).FirstOrDefault()?.Id;
        }
        catch (Exception ex) when (DbHealthMonitor.IsBusyError(ex) || DbHealthMonitor.IsUnavailableError(ex))
        {
            DbErrors.HandleRead(ex, repo.DbPath);   // база занята/пропала — панель просто не откроется
            return null;
        }
    }

    // Вернуть панель на записи прошлого сеанса. Молча отступаем во всех сомнительных случаях:
    // запись удалили, ее базу отключили или сменили профиль (прав на нее может уже не быть),
    // пользователь успел сам открыть другую — открытая «не та» запись хуже закрытой панели.
    // Сообщений не показываем: человек не просил ничего открывать, он просто запустил программу.
    private void RestoreLastRecordPanel()
    {
        if (_recordPanelLogicalOpen) return;
        if (AppSettings.ParseConstructorLastRecord(AppSettings.LoadConstructorLastRecord()) is not { } last) return;

        // Идем строго по сохраненной базе (ноль разбор уже отсек): база могла не смонтироваться
        // к этому моменту или вовсе выпасть из реестра — тогда панель просто не откроется.
        // Сохранен номер реестра этого компьютера; панель открывается по номеру базы для связей.
        var repo = RelationDbResolver.RegistryRepoFor(last.DbId);
        if (repo is null) return;
        var linkId = repo.NeedsRelationSnapshot ? repo.MountedBaseId : RelationDbResolver.DbIdFor(repo);
        if (linkId <= 0 && repo != CurrentConstructorRepo) return;

        if (repo.NeedsRelationSnapshot)
        {
            OpenRecordPanelCore(linkId > 0 ? linkId : 0, last.RecordId, restore: true);
            return;
        }

        try
        {
            if (repo.GetRecord(last.RecordId) is null) return;
        }
        catch (Exception ex) when (DbHealthMonitor.IsBusyError(ex) || DbHealthMonitor.IsUnavailableError(ex))
        {
            return;   // база занята или пропала — панель просто не откроется
        }

        OpenRecordPanel(linkId > 0 ? linkId : 0, last.RecordId);
    }

    private void OpenRecordPanel(int recordId) => OpenRecordPanel(0, recordId);

    // dbId>0 — межбазовый переход (по чипу связи на запись в ДРУГОЙ .db, номер базы для связей —
    // см. RelationDbResolver): панель открывается из
    // репозитория ЦЕЛЕВОЙ БД (ее схема/правки), активную коллекцию НЕ переключаем — панель
    // самодостаточна. dbId=0 — обычный переход в текущей БД.
    private void OpenRecordPanel(int dbId, int recordId) => OpenRecordPanelCore(dbId, recordId);

    private async void OpenRecordPanelCore(int dbId, int? requestedId, bool restore = false)
    {
        var request = ++_recordRequest;
        var repo = dbId > 0 ? RelationDbResolver.RepoFor(dbId) : CurrentConstructorRepo;
        if (repo is null)
        {
            // Раньше — молчаливый return: клик по «→» выглядел как «кнопка не работает».
            Notify("База связанной записи недоступна — открыть ее нельзя.");
            return;
        }

        // Коллекцию берем У САМОЙ ЗАПИСИ (переход по чипу связи открывает запись ДРУГОЙ
        // коллекции — панель должна показать ее собственную схему полей).
        ViewModels.ConstructorDb.RecordPageViewModel? snapshot = null;
        if (repo.NeedsRelationSnapshot)
        {
            var firstIn = ConstructorModule.CurrentCollectionId;
            var page = await ConstructorDb.RecordPageView.ReadSharedAsync(repo, requestedId, firstIn);
            if (request != _recordRequest || !IsLoaded ||
                !ReferenceEquals(repo, dbId > 0 ? RelationDbResolver.RepoFor(dbId) : CurrentConstructorRepo)
                || requestedId is null && firstIn != ConstructorModule.CurrentCollectionId) return;
            if (page?.Model is null)
            {
                if (!restore && requestedId is not null && page is not null)
                    Notify(page.Denied ? "Нет доступа к коллекции связанной записи." : "Запись не найдена.");
                if (!_recordPanelLogicalOpen) ConstructorModule.SetRecordPanelOpen(false);
                return;
            }
            snapshot = page.Model;
        }
        if ((snapshot?.RecordId ?? requestedId ?? FirstRecordIdOfCurrentCollection()) is not int recordId)
        {
            ConstructorModule.SetRecordPanelOpen(false);
            return;
        }
        var ownCollectionId = snapshot?.CollectionId ?? repo.GetRecord(recordId)?.CollectionId;
        if (ownCollectionId is int protectedCollection &&
            !(repo.Permissions?.Can(PermAction.ViewCollection, protectedCollection) ?? true))
        {
            Notify("Нет доступа к коллекции связанной записи.");
            return;
        }

        // МЕЖБАЗОВЫЙ переход к несуществующей записи фолбэка иметь НЕ МОЖЕТ: id активной коллекции
        // относится к ДРУГОЙ базе, и панель открывалась бы с чужой схемой и пустыми полями — снаружи
        // это выглядит как «ничего не произошло». Внутри своей базы фолбэк оставляем прежним.
        if (ownCollectionId is null && dbId > 0)
        {
            Notify("Связанная запись не найдена в своей базе — возможно, она удалена.");
            return;
        }

        var collectionId = ownCollectionId ?? ConstructorModule.CurrentCollectionId;
        if (collectionId is null) return;

        // dbId прокидываем в панель: ее внутрибазовые связи должны резолвиться в базе ПОКАЗЫВАЕМОЙ
        // записи, а не в активной (панель могла быть открыта межбазовым переходом).
        RecordPanel.Show(repo, recordId, collectionId.Value, dbId, snapshot);
        _recordPanelLogicalOpen = true;
        // Запоминаем ВМЕСТЕ С БАЗОЙ: SetRecordPanelOpen ниже переключает кнопку навбара, та поднимает
        // RecordPanelToggled, и его обработчик переоткрывает запись по _lastOpened. Пока хранился
        // голый id, переоткрытие шло через перегрузку с dbId=0 — межбазовая запись искалась в ТЕКУЩЕЙ
        // базе, не находилась и панель перерисовывалась пустой поверх уже правильно открытой.
        _lastOpened             = (dbId, recordId);
        ConstructorModule.MarkOpenRecord(repo, recordId);
        ConstructorModule.SetRecordPanelOpen(true);
        AppSettings.SaveRecordPanelOpen(true);
        // Пишем всегда, а не только при включенном восстановлении: настройку могут включить
        // позже, и тогда программа должна знать, куда возвращаться. Ноль здесь означает «база
        // приложения», и внутри сеанса этого хватает, но значение переживает перезапуск —
        // записываем НАСТОЯЩИЙ id базы (как при открытии записи), иначе после старта с другой
        // активной базой мы открыли бы запись с тем же номером из чужой базы.
        AppSettings.SaveConstructorLastRecord(dbId > 0 ? RelationDbResolver.RegistryIdFor(repo) : _currentConstructorDbId, recordId);
        ApplyColumns();
    }

    private void CloseRecordPanel()
    {
        _recordRequest++;
        RecordPanel.Clear();
        _recordPanelLogicalOpen = false;
        ConstructorModule.MarkOpenRecord(null, null);
        // При закрытии записи коллекция всегда должна быть видна —
        // иначе можно остаться с пустым экраном (обе панели скрыты).
        _collectionOpen = true;
        ConstructorModule.SetRecordPanelOpen(false);
        RecordPanel.SetCollectionPanelOpen(true);
        AppSettings.SaveRecordPanelOpen(false);
        ApplyColumns();
    }

    // Скрытие/показ центрального блока коллекции — кнопка в навбаре записи.
    // Панель записи при этом остается открытой (кнопка живет внутри нее).
    private void ApplyConstructorContentVisibility(bool isOpen)
    {
        var reopened = isOpen && !_collectionOpen;
        _collectionOpen = isOpen;
        RecordPanel.SetCollectionPanelOpen(isOpen);
        ApplyColumns();

        // Пока блок коллекции был свернут, таблицу не перечитывали (скрытое не обновляется —
        // см. ApplyLocalChanges); если с ее последнего чтения в базе коммитили — перечитать сейчас.
        if (reopened && RefreshPlan.IsStale(ConstructorModule.DataStamp,
                                            _lastChange.GetValueOrDefault(_currentConstructorDbId)))
            ConstructorModule.Refresh();
    }

    // ── Перетаскивание ручки правой панели ─────────────────────────────────────

    private bool   _recordGripDragging;
    private double _recordGripStartX;
    private double _recordGripStartWidth;

    private void OnRecordGripPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        var col = RootGrid.ColumnDefinitions[ColRecord];
        _recordGripDragging   = true;
        _recordGripStartX     = e.GetPosition(RootGrid).X;
        _recordGripStartWidth = col.Width.IsAbsolute ? col.Width.Value : col.ActualWidth;
        // Текст описания на время перетаскивания не переверстывается: иначе каждое движение
        // мыши стоит 20–50 мс раскладки, и ручка идет рывками (см. FreezeContentWidth).
        RecordPanel.FreezeContentWidth(true);
        e.Pointer.Capture((Avalonia.Input.IInputElement?)sender);
        e.Handled = true;
    }

    private void OnRecordGripMoved(object? sender, Avalonia.Input.PointerEventArgs e)
    {
        if (!_recordGripDragging) return;

        // Тянем за левый край — движение мыши вправо уменьшает ширину панели.
        var dx       = e.GetPosition(RootGrid).X - _recordGripStartX;
        var newWidth = Math.Clamp(
            _recordGripStartWidth - dx,
            AppSettings.RecordPanelWidthMin,
            Math.Max(AppSettings.RecordPanelWidthMin, Math.Min(AppSettings.RecordPanelWidthMax, RoomFor(ColRecord))));

        var col = RootGrid.ColumnDefinitions[ColRecord];
        col.Width = new Avalonia.Controls.GridLength(newWidth, Avalonia.Controls.GridUnitType.Pixel);
        _recordPanelWidth = (int)newWidth;
    }

    private void OnRecordGripReleased(object? sender, Avalonia.Input.PointerReleasedEventArgs e)
    {
        if (_recordGripDragging)
            AppSettings.SaveRecordPanelWidth(_recordPanelWidth);
        _recordGripDragging = false;
        RecordPanel.FreezeContentWidth(false);   // текст встает по новой ширине за один проход
        e.Pointer.Capture(null);
        e.Handled = true;
    }

}
