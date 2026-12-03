using System.Globalization;
using System.Reflection;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Database.Repositories;
using SmartBase.Extensions;
using SmartBase.Utils;

namespace SmartBase.Tests.UiCatalog;

/// <summary>Только вымышленные данные в собственной временной базе. Экран строит само приложение.</summary>
public sealed class DemoWorkspace : IDisposable
{
    private const BindingFlags PrivateStatic = BindingFlags.Static | BindingFlags.NonPublic;
    private readonly string? _previousPluginsRoot;
    private bool _disposed;

    public string TempRoot { get; }
    public Workspace Workspace { get; private set; } = null!;
    public DatabaseRegistry Registry { get; private set; } = null!;
    public DatabaseManager Manager { get; private set; } = null!;
    public ConstructorRepository Repository => Manager.Constructor;
    public int CollectionId { get; private set; }
    public int RecordId => RecordIds[0];
    public IReadOnlyList<int> RecordIds { get; private set; } = [];
    public int CodeFieldId { get; private set; }
    public int CountFieldId { get; private set; }
    public int DescriptionFieldId { get; private set; }
    public int FileFieldId { get; private set; }

    public DemoWorkspace()
    {
        TempRoot = Directory.CreateTempSubdirectory("smartbase-ui-catalog-").FullName;
        _previousPluginsRoot = typeof(ExtensionPlugins).GetField("_rootOverride", PrivateStatic)?.GetValue(null) as string;
        // Initialize применяет отложенные установки/удаления: даже каталог не должен
        // обращаться к настоящей пользовательской папке расширений.
        SetPluginsRoot(Path.Combine(TempRoot, "plugins"));
        try
        {
            CurrentUser.LastName = "Иванов";
            CurrentUser.FirstName = "Алексей";
            CurrentUser.MiddleName = "Сергеевич";
            CurrentUser.Department = "Проектный отдел";
            CurrentUser.Position = "Ведущий специалист";

            var dataPath = Path.Combine(TempRoot, "catalog.db");
            Registry = DatabaseRegistry.Open(dataPath, Path.Combine(TempRoot, "app.db"));
            var entry = Registry.GetAll().Single(item => item.IsDefault);
            Registry.Rename(entry.Id, "Демонстрационная база");
            Manager = DatabaseManager.Open(entry.Id, "Демонстрационная база", dataPath);
            Workspace = SmartBase.Database.Workspace.Attach(Registry, Manager);
            RelationDbResolver.Configure(Workspace);
            Seed();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Seed()
    {
        var group = Repository.AddGroup(new DbGroup { Name = "Рабочий проект", Position = 1000 });
        CollectionId = Repository.AddCollection(new DbCollection
        {
            Name = "Рабочие материалы", GroupId = group.Id, Color = "#007AFF", Position = 1000,
        }).Id!.Value;
        CodeFieldId = AddField("Обозначение", "text", 1000);
        CountFieldId = AddField("Количество", "number", 2000);
        FileFieldId = AddField("Файлы", "file", 3000);

        // Обычный путь создания задачи создает и размечает настоящие поля исполнителя,
        // статуса, даты, назначившего и описания, а также календарный индекс.
        var titles = new[]
        {
            "План первого этапа", "Согласование исходных данных", "Комплект рабочих материалов",
            "Проверка спецификации", "Подготовка к совещанию", "Выпуск комплекта", "Отчет по этапу",
        };
        var offsets = new[] { 0, 1, 2, -1, 3, 5, 7 };
        var statuses = new[]
        {
            ConstructorRepository.TaskStatusActive, ConstructorRepository.TaskStatusPlanned,
            ConstructorRepository.TaskStatusPlanned, ConstructorRepository.TaskStatusActive,
            ConstructorRepository.TaskStatusPlanned, ConstructorRepository.TaskStatusDone,
            ConstructorRepository.TaskStatusPlanned,
        };
        var ids = new List<int>();
        for (var i = 0; i < titles.Length; i++)
        {
            var day = DateTime.Today.AddDays(offsets[i]);
            var start = day.AddHours(9 + i % 3);
            var due = i % 3 == 0
                ? new DateValue(day, day.AddDays(1).AddTicks(-1), true)
                : new DateValue(start, start.AddHours(1), false);
            var task = Repository.AddTaskRecord(CollectionId, titles[i], CurrentUser.DisplayName,
                CurrentUser.DisplayName, statuses[i], due);
            var id = task.Id!.Value;
            ids.Add(id);
            Repository.SetFieldValue(id, CodeFieldId, $"ПР-024.{i + 1:D2}");
            Repository.SetFieldValue(id, CountFieldId, (i % 3 + 1).ToString(CultureInfo.InvariantCulture));
        }
        RecordIds = ids;

        DescriptionFieldId = Repository.GetFields(CollectionId).Single(field => field.IsDescription).Id!.Value;
        Repository.SetFieldValue(RecordId, DescriptionFieldId,
            "# План первого этапа\n\nПодготовить исходные данные и согласовать состав работ.\n\n"
            + "- Проверить комплектность материалов\n- Уточнить сроки с исполнителями\n- Передать результат на согласование\n\n"
            + "**Ответственный:** проектный отдел. Все сведения в этом примере вымышлены.");

        var attachments = Directory.CreateDirectory(Path.Combine(TempRoot, "attachments")).FullName;
        var files = new[] { "План.txt", "Исходные данные.csv", "Перечень.txt", "Примечания.md" }
            .Select(name => Path.Combine(attachments, name)).ToArray();
        foreach (var file in files) File.WriteAllText(file, "Вымышленный файл стенда интерфейса.\n");
        Repository.SetFieldValue(RecordId, FileFieldId, FileValue.Serialize(files));

        // Не все коллекции обязаны участвовать в календаре и задачах: это обычный
        // справочник, который также показывает настоящее дерево конструктора.
        var reference = Repository.AddCollection(new DbCollection
        {
            Name = "Справочник материалов", GroupId = group.Id, Color = "#30A46C", Position = 2000,
        }).Id!.Value;
        var category = Repository.AddField(new DbField
        {
            CollectionId = reference, Name = "Категория", FieldType = "text", Position = 1000,
        }).Id!.Value;
        foreach (var name in new[] { "Исходные данные", "Рабочие материалы", "Отчетные материалы" })
        {
            var record = Repository.AddRecord(new DbRecord { CollectionId = reference, Title = name });
            Repository.SetFieldValue(record.Id!.Value, category, "Материалы проекта");
        }

        // Порядок — обычная пользовательская настройка схемы, без подмены контролов.
        var fields = Repository.GetFields(CollectionId);
        var preferred = new[] { CodeFieldId, fields.Single(field => field.IsTaskStatus).Id!.Value,
            CountFieldId, fields.First(field => field.IsCalStart).Id!.Value };
        var ordered = new List<string> { "__title__" };
        ordered.AddRange(preferred.Select(id => id.ToString(CultureInfo.InvariantCulture)));
        ordered.AddRange(fields.Where(field => !preferred.Contains(field.Id!.Value))
            .Select(field => field.Id!.Value.ToString(CultureInfo.InvariantCulture)));
        Repository.SaveColumnOrder(CollectionId, ordered);
    }

    private int AddField(string name, string type, int position) => Repository.AddField(new DbField
    {
        CollectionId = CollectionId, Name = name, FieldType = type, Position = position,
    }).Id!.Value;

    private static void SetPluginsRoot(string? path)
    {
        var method = typeof(ExtensionPlugins).GetMethod("UseRoot", PrivateStatic)
            ?? throw new MissingMethodException(typeof(ExtensionPlugins).FullName, "UseRoot");
        method.Invoke(null, [path]);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RelationDbResolver.Configure(null);
        try
        {
            Workspace?.Dispose();
            Registry?.Dispose();
            SqliteGate.ClearAllPools();
        }
        finally
        {
            SetPluginsRoot(_previousPluginsRoot);
            if (Directory.Exists(TempRoot)) Directory.Delete(TempRoot, recursive: true);
        }
    }
}
