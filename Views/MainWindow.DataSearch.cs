using Avalonia;
using Avalonia.Interactivity;
using SmartBase.Core.Search;
using SmartBase.Database;

namespace SmartBase.Views;

// Поиск по данным с полосы заголовка (Ctrl+Shift+F): панель DataSearch ищет по допущенным базам,
// окно открывает найденное там, где оно живет. Запись — на странице записи с подсвеченным
// свойством, в котором совпало; коллекция и группа — строкой дерева конструктора; свойство —
// заголовком колонки в таблице своей коллекции. Подробно — docs/developer/features/data-search.md.
public partial class MainWindow
{
    private void InitDataSearch()
    {
        DataSearch.Sources  = () => GrantedDbs().Select(db => new DataSearchBase(db.DbId, db.Name, db.Constructor)).ToList();
        DataSearch.Revealed += (_, hit) => RevealFound(hit);
        DataSearch.Closed   += (_, _) => AppBar.SetSearchOpen(false);

        // Нажатие мимо панели закрывает поиск, а само нажатие идет туда, куда нажали.
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (DataSearch.IsOpen && !DataSearch.Holds(e.Source as Visual)) DataSearch.Close(restoreFocus: false);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        // Фокус ушел из панели (Tab за ее край, переход клавишей) — тоже.
        AddHandler(GotFocusEvent, (_, e) =>
        {
            if (DataSearch.IsOpen && !DataSearch.Holds(e.Source as Visual)) DataSearch.Close(restoreFocus: false);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private void ToggleDataSearch()
    {
        if (DataSearch.IsOpen) DataSearch.Close(restoreFocus: true);
        else OpenDataSearch();
    }

    private void OpenDataSearch()
    {
        AppBar.SetSearchOpen(true);
        DataSearch.Open();
    }

    private void RevealFound(SearchHit hit)
    {
        var item = hit.Item;
        if (_workspace.Get(item.DbId) is not { } db)
        {
            Notify("База найденного больше не подключена.");
            return;
        }
        // Найденное живет в конструкторе: переходим туда тем же путем, что и кнопка раздела.
        if (_activeModule != "constructor")
        {
            ActivityBarControl.SetModuleActive("constructor");
            ShowModule("constructor");
        }
        if (_activeModule != "constructor")
        {
            NotifyInfo("Раздел «Конструктор» скрыт в настройках, перейти к найденному нельзя.");
            return;
        }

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
            case SearchKind.Record:
                OpenFoundCollection(db, item.CollectionId, item.Collection);
                OpenRecordPanel(0, item.Id);
                if (hit.Evidence.FirstOrDefault(f => f.FieldId is not null)?.FieldId is int fieldId)
                    RecordPanel.FlashField(item.Id, fieldId);
                break;
        }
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
