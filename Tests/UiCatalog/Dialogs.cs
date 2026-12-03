using Avalonia.Controls;
using Avalonia.Interactivity;
using SmartBase.Controls.Dialogs;
using SmartBase.Core.Models;
using SmartBase.Utils;
using SmartBase.ViewModels.ConstructorDb;

namespace SmartBase.Tests.UiCatalog;

/// <summary>
/// Снимает настоящие окна приложения. Разметка, стили, тексты и размеры остаются
/// в исходных контролах; стенд передает им только данные временной базы.
/// </summary>
public static class Dialogs
{
    public static void Capture(DemoWorkspace demo, CatalogCapture capture)
    {
        var repository = demo.Repository;
        var databaseId = demo.Manager.DbId;
        var databaseName = demo.Manager.Name;
        var collection = repository.GetAllCollections().Single(item => item.Id == demo.CollectionId);
        var databases = new[] { new DbOption(databaseId, databaseName, repository) };
        var calendarDatabases = new[] { (databaseId, databaseName, repository) };

        void Save(Window window, string id, string source, string? note = null, bool close = true) =>
            capture.Window(window, id, window.Title ?? window.GetType().Name, source,
                group: "windows", note: note, close: close);

        var newCollection = new CollectionDialog(databases, databaseId);
        Save(newCollection, "collection-new", Source(nameof(CollectionDialog)), close: false);
        Click(newCollection, "ConfirmBtn");
        Save(newCollection, "collection-validation", Source(nameof(CollectionDialog)),
            "Проверка пустого названия штатным обработчиком окна.");
        Save(new CollectionDialog(databases, databaseId, collection), "collection-edit",
            Source(nameof(CollectionDialog)));

        Save(new GroupDialog(databases, databaseId), "group-new", Source(nameof(GroupDialog)));
        Save(new CreateItemDialog(databases, databaseId), "item-new", Source(nameof(CreateItemDialog)));
        Save(new CreateItemDialog(databases, databaseId, presetType: "group"), "item-new-group",
            Source(nameof(CreateItemDialog)), "Тип «Группа» выбран штатным параметром окна.");
        Save(new LocationDialog(databases, databaseId, collection.GroupId), "collection-location",
            Source(nameof(LocationDialog)));
        Save(new RecordLocationDialog(databases, databaseId, demo.CollectionId), "record-location",
            Source(nameof(RecordLocationDialog)));

        Save(new RecordDialog(repository, demo.CollectionId), "record-new", Source(nameof(RecordDialog)));
        Save(new RecordDialog(repository, demo.CollectionId, demo.RecordId), "record-edit",
            Source(nameof(RecordDialog)));
        Save(new RecordDialog(calendarDatabases, databaseId,
                presetDate: new DateTime(2026, 12, 3), presetTime: TimeSpan.FromHours(9)),
            "calendar-record-new", Source(nameof(RecordDialog)),
            "Календарный режим того же окна записи.");
        Save(new TaskDialog(calendarDatabases, databaseId, presetCollectionId: demo.CollectionId),
            "task-new", Source(nameof(TaskDialog)));
        var noDateTask = new TaskDialog(calendarDatabases, databaseId, presetCollectionId: demo.CollectionId);
        Required<CheckBox>(noDateTask, "NoDateCheck").IsChecked = true;
        Save(noDateTask, "task-without-date", Source(nameof(TaskDialog)),
            "Штатное состояние «Без срока».");

        Save(new PropertyEditorDialog(repository, demo.CollectionId), "property-new",
            Source(nameof(PropertyEditorDialog)));
        foreach (var type in new[] { "number", "date", "user", "select", "file", "relation" })
        {
            var property = new PropertyEditorDialog(repository, demo.CollectionId);
            var types = Required<ComboBox>(property, "TypeCombo");
            var item = types.Items.OfType<FieldTypeItem>().First(option => option.Type == type);
            types.SelectedItem = item;
            Save(property, "property-" + type, Source(nameof(PropertyEditorDialog)),
                "Тип «" + item.Label + "» выбран в настоящем списке типов.");
        }
        Save(new PropertyEditorDialog(repository, demo.CollectionId, demo.FileFieldId),
            "property-file-edit", Source(nameof(PropertyEditorDialog)));
        Save(new PropertyEditorDialog("Название"), "property-system-name",
            Source(nameof(PropertyEditorDialog)), "Штатный конструктор изменения системного названия.");

        Save(new ConfirmDialog("Удалить запись?"), "confirm-delete", Source(nameof(ConfirmDialog)));
        Save(new NotificationRecordDialog(new CalendarRecord
        {
            DbId = databaseId,
            Id = demo.RecordId,
            CollectionId = demo.CollectionId,
            CollectionName = collection.Name,
            Title = "Согласование комплекта",
            Description = "Проверить состав комплекта и передать на согласование.",
            StartDt = new DateTime(2026, 12, 3, 9, 0, 0),
            EndDt = new DateTime(2026, 12, 3, 10, 0, 0),
        }), "notification-record", Source(nameof(NotificationRecordDialog)));

        Save(new ImportExportDialog(databases, databaseId), "import-standard",
            Source(nameof(ImportExportDialog)));
        var importManual = new ImportExportDialog(databases, databaseId);
        Required<ComboBox>(importManual, "TypeCombo").SelectedIndex = 1;
        Save(importManual, "import-manual", Source(nameof(ImportExportDialog)),
            "Ручной режим выбран в настоящем окне импорта.");
        var exportStandard = new ImportExportDialog(databases, databaseId);
        Required<ComboBox>(exportStandard, "ModeCombo").SelectedIndex = 1;
        Save(exportStandard, "export-standard", Source(nameof(ImportExportDialog)));
        var exportManual = new ImportExportDialog(databases, databaseId);
        Required<ComboBox>(exportManual, "ModeCombo").SelectedIndex = 1;
        Required<ComboBox>(exportManual, "ExportTypeCombo").SelectedIndex = 1;
        Save(exportManual, "export-manual", Source(nameof(ImportExportDialog)),
            "Ручная выгрузка выбрана в настоящем окне экспорта.");

        Save(PasswordDialog.ForSet(databaseName, hasPassword: false), "password-set",
            Source(nameof(PasswordDialog)));
        Save(PasswordDialog.ForUnlock(databaseName, _ => "Неверный пароль"), "password-unlock",
            Source(nameof(PasswordDialog)));
        Save(new ShortcutCaptureDialog(ShortcutActions.All.First(action => action.Rebindable)),
            "shortcut-capture", Source(nameof(ShortcutCaptureDialog)));

        var progress = new ProgressDialog();
        try
        {
            progress.EnableCancel(() => { });
            progress.SetProgress(.42, "Чтение");
            progress.SetInfo("Количество записей: 24");
            Save(progress, "progress", Source(nameof(ProgressDialog)), close: false);
            progress.SetSaving("Запись");
            Save(progress, "progress-saving", Source(nameof(ProgressDialog)), close: false);
        }
        finally
        {
            progress.Done();
        }

        var entry = demo.Registry.GetAll().Single(item => item.Id == databaseId);
        Save(new DbSettingsDialog(entry, demo.Manager.Storage, canMaintain: true, canManage: true, onCompact: null),
            "database-settings-sqlite", Source(nameof(DbSettingsDialog)));
        Save(new CreateDatabaseDialog(demo.TempRoot), "database-create", Source(nameof(CreateDatabaseDialog)));
        Save(new PgConnectDialog(), "postgres-connect", Source(nameof(PgConnectDialog)));
        Save(new PgCreateDatabaseDialog(), "postgres-create", Source(nameof(PgCreateDatabaseDialog)));
        Save(new PgDetailsDialog("localhost", 5432, "smartbase", "user", "Prefer"),
            "postgres-details", Source(nameof(PgDetailsDialog)));
        // Нулевой порт отклоняет штатная валидация до любой TCP-пробы. Сервером не управляем.
        Save(new PgServerHelpDialog("localhost", 0), "postgres-help-validation",
            Source(nameof(PgServerHelpDialog)), "Реальная ошибка проверки порта; соединение с сервером не выполняется.");

        var columns = new List<(string Key, string Name)>
        {
            (TableRowVm.TitleKey, repository.GetSystemFieldNames(demo.CollectionId).GetValueOrDefault(TableRowVm.TitleKey, "Название")),
        };
        columns.AddRange(repository.GetFields(demo.CollectionId)
            .Select(field => (field.Id!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), field.Name)));
        Save(new DisplayDialog(repository, demo.CollectionId, columns), "display-properties",
            Source(nameof(DisplayDialog)));
        Save(new RecordDisplayDialog(repository, demo.CollectionId, demo.RecordIds.ToArray()),
            "display-records", Source(nameof(RecordDisplayDialog)));

        // Отчет получен настоящим сервисом из временной SQLite, без выдуманных строк.
        var report = repository.ScanRelationIntegrityAsync().GetAwaiter().GetResult();
        Save(new RelationIntegrityDialog(databaseName,
                (_, _) => Task.FromResult(report),
                (snapshot, selected, token) => repository.PreviewRelationIntegrityRepairAsync(snapshot, selected, token),
                (_, _, _) => throw new InvalidOperationException("Экспортер каталога не запускает исправление данных.")),
            "relation-integrity", Source(nameof(RelationIntegrityDialog)),
            "Настоящий отчет проверки временной базы; исправление данных не запускается.");

        // Отделяемое расширение необязательно: его удаление не ломает генератор ядра.
        var watermarkType = typeof(SmartBase.App).Assembly.GetType("SmartBase.Extensions.PdfWatermark.PdfWatermarkWindow");
        if (watermarkType is not null)
        {
            var watermark = (Window)Activator.CreateInstance(watermarkType)!;
            Save(watermark, "pdf-watermark-free", "Extensions/PdfWatermark/PdfWatermarkWindow.axaml", close: false);
            Required<ComboBox>(watermark, "ModeCombo").SelectedIndex = 1;
            Save(watermark, "pdf-watermark-registered", "Extensions/PdfWatermark/PdfWatermarkWindow.axaml", close: false);
            watermark.Close();
        }
    }

    private static string Source(string name) => "Controls/Dialogs/" + name + ".axaml";

    private static T Required<T>(Window window, string name) where T : Control =>
        window.FindControl<T>(name) ?? throw new InvalidOperationException(
            "Не найден " + name + " в " + window.GetType().Name + ".");

    private static void Click(Window window, string name) =>
        Required<Button>(window, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
}
