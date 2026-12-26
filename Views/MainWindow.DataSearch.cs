using Avalonia;
using Avalonia.Input;
using Avalonia.Interactivity;
using SmartBase.Controls.Components;
using SmartBase.Core.Search;
using SmartBase.Database;

namespace SmartBase.Views;

// Поиск по данным с полосы заголовка (Ctrl+Shift+F): панель DataSearch ищет по допущенным базам,
// окно открывает найденное там, где оно живет. Запись — на странице записи с подсвеченным
// свойством, в котором совпало; коллекция и группа — строкой дерева конструктора; свойство —
// заголовком колонки в таблице своей коллекции. Подробно — docs/developer/features/data-search.md.
public partial class MainWindow
{
    // Последний фокус вне поиска: туда он возвращается, когда поиск закрыли.
    private IInputElement? _focusOutsideSearch;

    private void InitDataSearch()
    {
        DataSearch.Attach(AppBar.Search);
        DataSearch.Sources     = () => GrantedDbs().Select(db => new DataSearchBase(db.DbId, db.Name, db.Constructor)).ToList();
        DataSearch.FocusBefore = () => _focusOutsideSearch;
        DataSearch.Revealed   += (_, hit) => RevealFound(hit);
        DataSearch.Closed     += (_, _) => Dim(false);

        // Нажатие мимо списка и поля закрывает поиск, а само нажатие идет туда, куда нажали;
        // нажатие на затемнение только закрывает поиск и возвращает фокус — под ним ничего не нажимается.
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!DataSearch.IsOpen || DataSearch.Holds(e.Source as Visual)) return;
            if (ReferenceEquals(e.Source, SearchScrim) || ReferenceEquals(e.Source, AppBar.Scrim))
            {
                DataSearch.Close(restoreFocus: true);
                e.Handled = true;
                return;
            }
            DataSearch.Close(restoreFocus: false);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        // Фокус ушел из поиска (Tab за его край, переход клавишей) — тоже. Заодно окно помнит, где
        // фокус был вне поиска.
        AddHandler(GotFocusEvent, (_, e) =>
        {
            if (DataSearch.Holds(e.Source as Visual)) return;
            _focusOutsideSearch = e.Source as IInputElement;
            if (DataSearch.IsOpen) DataSearch.Close(restoreFocus: false);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    // Курсор в поле поиска (щелчок, Tab, Ctrl+Shift+F): под полем раскрывается список, окно
    // затемняется вместе с полосой — кроме поля.
    private void OpenDataSearch()
    {
        Dim(true);
        DataSearch.Open();
    }

    // Затемнение окна под поиском: рабочая область — свой слой окна, полоса — свой, под полем поиска.
    private void Dim(bool on)
    {
        SearchScrim.IsVisible = on;
        AppBar.Dimmed         = on;
    }

    // Найденное открывается там, где живет, и выделено так же, как щелчком по нему: группа и
    // коллекция — строкой дерева, запись — строкой таблицы, списка или карточкой своей коллекции и
    // страницей записи справа, свойство — заголовком столбца. Запись открывается там, где человек:
    // в «Календаре» — событием на его дате, в «Задачах» — карточкой задачи; иначе, и если она там
    // скрыта, — в конструкторе. Значок раздела в строке выбирает место явно.
    private void RevealFound(DataSearchReveal reveal)
    {
        var hit  = reveal.Hit;
        var item = hit.Item;
        if (_workspace.Get(item.DbId) is not { } db)
        {
            Notify("База найденного больше не подключена.");
            return;
        }
        if (!db.Permissions.AccessGranted || item.CollectionId is > 0 && !db.Constructor.CanView(item.CollectionId))
        {
            Notify("Доступ к найденным данным закрыт.");
            return;
        }
        if (item.Kind == SearchKind.Record)
        {
            var section = reveal.Section
                ?? (_activeModule == "calendar" && item.Calendar is not null ? DataSearchReveal.Calendar
                  : _activeModule == "tasks" && item.Task is not null ? DataSearchReveal.Tasks
                  : DataSearchReveal.Constructor);
            if (section == DataSearchReveal.Calendar && item.Calendar is { } calendar && OpenModule("calendar"))
            {
                if (CalendarModule.RevealEvent(item.DbId, item.Id, calendar.FieldId, calendar.Start, item.CollectionId) is not { } why)
                    return;
                RevealRecord(db, hit, why);
                return;
            }
            if (section == DataSearchReveal.Tasks && item.Task is { } task && OpenModule("tasks"))
            {
                TasksModule.RevealTask(item.DbId, item.Id, task.ExecFieldId, item.CollectionId, why => RevealRecord(db, hit, why));
                return;
            }
            RevealRecord(db, hit, null);
            return;
        }

        if (!OpenModule("constructor")) return;
        switch (item.Kind)
        {
            case SearchKind.Group:
                ConstructorSidebar.Reveal(item.DbId, "group", item.Id);
                break;
            case SearchKind.Collection:
                OpenFoundCollection(db, item.Id, item.Title);
                ConstructorSidebar.Reveal(item.DbId, "collection", item.Id);
                break;
            case SearchKind.Property:
                ConstructorModule.RevealField(db.Constructor, item.CollectionId, item.Id);
                OpenFoundCollection(db, item.CollectionId, item.Collection);
                break;
        }
    }

    // Запись в конструкторе: выделена в виде своей коллекции (ее место в большой коллекции
    // считается в фоне), страница записи открыта сразу, свойство, в котором совпало, подсвечено.
    // why — почему не там, где искали: запись скрыта в «Календаре» или «Задачах».
    private void RevealRecord(DatabaseManager db, SearchHit hit, string? why)
    {
        var item = hit.Item;
        if (!OpenModule("constructor")) return;
        if (why is not null) NotifyInfo(why);
        ConstructorModule.RevealRecord(db.Constructor, item.CollectionId, item.Id, () =>
            NotifyInfo("Запись скрыта в виде коллекции отбором или «Отображением»: она открыта на странице записи, отбор не изменен."));
        OpenFoundCollection(db, item.CollectionId, item.Collection);
        OpenRecordPanel(0, item.Id);
        if (hit.Evidence.FirstOrDefault(f => f.FieldId is not null)?.FieldId is int fieldId)
            RecordPanel.FlashField(item.Id, fieldId);
    }

    // Раздел тем же путем, что и кнопка панели разделов. false — раздел скрыт в настройках.
    private bool OpenModule(string module)
    {
        if (_activeModule != module)
        {
            ActivityBarControl.SetModuleActive(module);
            ShowModule(module);
        }
        if (_activeModule == module) return true;
        NotifyInfo(module switch
        {
            "calendar" => "Раздел «Календарь» скрыт в настройках, перейти к найденному нельзя.",
            "tasks"    => "Раздел «Задачи» скрыт в настройках, перейти к найденному нельзя.",
            _          => "Раздел «Конструктор» скрыт в настройках, перейти к найденному нельзя.",
        });
        return false;
    }

    // Коллекция найденного открывается так же, как щелчком по ее строке в дереве.
    private void OpenFoundCollection(DatabaseManager db, int collectionId, string name)
    {
        ConstructorSidebar.SelectCollection(db.DbId, collectionId);
        _currentConstructorDbId = db.DbId;
        ConstructorModule.OpenFrom(db.Constructor, collectionId, name);
        if (!_collectionOpen) ApplyConstructorContentVisibility(true);
    }
}
