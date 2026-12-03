using System.Collections;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.VisualTree;
using SmartBase.Controls.Components;
using SmartBase.Views;
using SmartBase.Views.ConstructorDb;
using SmartBase.Views.ConstructorDb.Calendar;

namespace SmartBase.Tests.UiCatalog;

/// <summary>Кадры настоящего главного окна: только данные и штатные переходы между разделами.</summary>
internal static class Screens
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    public static void Capture(DemoWorkspace demo, CatalogCapture capture)
    {
        // Размер и разметка берутся из MainWindow.axaml, без новой оболочки или украшений.
        var window = new MainWindow(demo.Workspace);
        try
        {
            window.Show();
            capture.Settle(window, 350);
            ShowModule(window, "constructor");
            var constructor = Required<ConstructorControllerView>(window, "ConstructorModule");
            typeof(MainWindow).GetField("_currentConstructorDbId", Private)!.SetValue(window, demo.Manager.DbId);
            constructor.OpenFrom(demo.Repository, demo.CollectionId);
            Required<SidebarTree>(window, "ConstructorSidebar").SelectCollection(demo.Manager.DbId, demo.CollectionId);
            Call(window, "ApplyConstructorContentVisibility", true);
            Wait(capture, window, () => constructor.CurrentCollectionId == demo.CollectionId, "открытие коллекции");
            capture.Settle(window, 350);
            capture.Window(window, "constructor", "Конструктор: таблица", "Views/MainWindow.axaml", close: false,
                note: "Настоящий ConstructorControllerView и рисованная таблица. Все записи вымышлены.");

            // Ноль — текущая БД; положительное число здесь является номером межбазовой связи.
            Call(window, "OpenRecordPanel", 0, demo.RecordId);
            var record = Required<RecordPageView>(window, "RecordPanel");
            Wait(capture, window, () => record.IsEffectivelyVisible, "панель записи");
            capture.Settle(window, 250);
            capture.Window(window, "constructor-record", "Конструктор: открытая запись", "Views/ConstructorDb/RecordPageView.axaml",
                close: false, note: "Штатная правая панель записи рядом с коллекцией, без изменения размеров колонок.");
            var footer = Required<FooterPage>(record, "FooterBar");
            footer.IsPreview = true;
            capture.Settle(window, 150);
            capture.Window(window, "constructor-record-preview", "Запись: просмотр описания", "Views/ConstructorDb/RecordPageView.axaml",
                close: false, note: "Настоящий AppMarkdown, переключенный штатным FooterPage.IsPreview.");
            footer.IsPreview = false;
            Call(window, "CloseRecordPanel");

            ShowModule(window, "calendar");
            var calendar = Required<CalendarControllerView>(window, "CalendarModule");
            CaptureCalendar(4, "calendar", "Календарь: месяц");
            CaptureCalendar(3, "calendar-week", "Календарь: неделя");

            ShowModule(window, "tasks");
            var tasks = Required<Control>(window, "TasksModule");
            Wait(capture, window, () => Field(tasks, "_loaded") is IEnumerable loaded && loaded.Cast<object>().Any(),
                "задачи из временной базы");
            capture.Settle(window, 250);
            capture.Window(window, "tasks", "Задачи", "Views/Tasks/TasksControllerView.axaml", close: false,
                note: "Задачи созданы через ConstructorRepository.AddTaskRecord с настоящими ролями полей.");

            ShowModule(window, "settings");
            var settings = Required<SidebarList>(window, "SettingsSidebar");
            settings.Select("general");
            capture.Settle(window, 250);
            capture.Window(window, "settings", "Настройки: общее", "Views/Settings/SettingsView.axaml", close: false);
            settings.Select("appearance");
            capture.Settle(window, 250);
            capture.Window(window, "settings-appearance", "Настройки: оформление", "Views/Settings/SettingsView.axaml", close: false);

            ShowModule(window, "profile");
            var profile = Required<SidebarList>(window, "ProfileSidebar");
            profile.Select("general");
            capture.Settle(window, 250);
            capture.Window(window, "profile", "Профиль: общие данные", "Views/Profile/ProfileView.axaml", close: false,
                note: "ФИО, подразделение и должность вымышлены и сохранены только в хранилище стенда.");

            ShowModule(window, "extensions");
            capture.Settle(window, 350);
            capture.Window(window, "extensions", "Расширения", "Views/Extensions/ExtensionsView.axaml", close: false,
                note: "Штатный каталог встроенных расширений. Папка сторонних плагинов изолирована во временном каталоге.");

            void CaptureCalendar(int view, string id, string title)
            {
                Call(calendar, "SwitchView", view);
                Wait(capture, window, () => Equals(Field(calendar, "_gridViewApplied"), view)
                    && Equals(Field(calendar, "_gridGen"), Field(calendar, "_gridAppliedGen"))
                    && Field(calendar, "_gridRecords") is IEnumerable records && records.Cast<object>().Any(),
                    "загрузка календаря");
                capture.Settle(window, 200);
                capture.Window(window, id, title, "Views/ConstructorDb/Calendar/CalendarControllerView.axaml", close: false,
                    note: "Настоящий календарный вид и индекс дат временной базы; даты примера относятся к дню экспорта.");
            }
        }
        finally
        {
            foreach (var child in window.OwnedWindows.ToArray()) child.Close();
            window.Close();
            capture.Settle(window, 100);
        }
    }

    private static void ShowModule(MainWindow window, string key)
    {
        Required<ActivityBar>(window, "ActivityBarControl").SetModuleActive(key);
        Call(window, "ShowModule", key);
        if (!Equals(Field(window, "_activeModule"), key))
            throw new InvalidOperationException($"Не удалось открыть настоящий раздел {key}.");
    }

    private static void Wait(CatalogCapture capture, Window window, Func<bool> ready, string operation)
    {
        var limit = DateTime.UtcNow.AddSeconds(15);
        do
        {
            capture.Settle(window, 100);
            if (ready()) return;
        } while (DateTime.UtcNow < limit);
        throw new InvalidOperationException($"Не завершилось {operation}; пустой кадр не экспортирован.");
    }

    // Lazy-разделы добавляются в ModulesHost из C#, поэтому их Name не регистрируется
    // в XAML NameScope главного окна. Сам контрол уже находится в настоящем visual tree.
    private static T Required<T>(Control root, string name) where T : Control => root.FindControl<T>(name)
        ?? root.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name)
        ?? throw new InvalidOperationException($"Не найден настоящий контрол {typeof(T).Name} {name}.");

    private static object? Field(object target, string name) => target.GetType().GetField(name, Private)?.GetValue(target);

    private static void Call(object target, string name, params object[] arguments)
    {
        var method = target.GetType().GetMethods(Private).Single(method => method.Name == name
            && method.GetParameters().Length == arguments.Length);
        method.Invoke(target, arguments);
    }
}
