using SmartBase.Core.Models;
using SmartBase.Database;

namespace SmartBase.Tests.Integration;

/// <summary>Снятый раздел документов не меняет старую разметку, правила файлов и вложения.</summary>
public sealed class RemovedLibraryCompatibilityTests
{
    [Fact]
    public void Opening_saving_and_copying_old_document_fields_keeps_their_metadata_and_values()
    {
        using var directory = new TempDir();
        var path = directory.File("legacy-documents.db");
        var rule = new FileAutoRule(FileAutoRule.TitleSource, directory.File("unopened-folder"), "pdf",
            Recursive: true, PartialMatch: true, Enabled: false);
        var config = rule.ToConfigJson();
        var files = FileValue.Serialize([directory.File("drawing.pdf"), directory.File("appendix.xlsx")]);
        const string kinds = "{\"options\":[\"Чертеж\"]}";
        int collection, file, type, record;
        try
        {
            using (var before = DatabaseManager.Open(7531, "Старая база", path))
            {
                var repo = before.Constructor;
                collection = SampleData.AddCollection(repo, "Архив документов").Id!.Value;
                file = repo.AddField(new DbField
                {
                    CollectionId = collection, Name = "Скан", FieldType = "file", ConfigJson = config,
                }).Id!.Value;
                type = repo.AddField(new DbField
                {
                    CollectionId = collection, Name = "Тип документа", FieldType = "select", ConfigJson = kinds,
                }).Id!.Value;
                record = SampleData.AddRecord(repo, collection, "Чертеж узла").Id!.Value;
                repo.SetFieldValue(record, file, files);
                repo.SetFieldValue(record, type, "Чертеж");

                // Разметка прежней версии. Двойной флаг на файле намеренный: снятый
                // раздел больше не должен чинить его и создавать дополнительные поля.
                before.Context.DbFields.Single(f => f.Id == file).IsDocFile = true;
                before.Context.DbFields.Single(f => f.Id == file).IsDocType = true;
                before.Context.DbFields.Single(f => f.Id == type).IsDocType = true;
                before.Context.SaveChanges();
            }

            using var after = DatabaseManager.Open(7531, "Старая база", path);
            var repository = after.Constructor;
            Assert.Equal(2, repository.GetFields(collection).Count);
            var field = repository.GetFields(collection).Single(f => f.Id == file);
            Assert.True(field.IsDocFile);
            Assert.True(field.IsDocType);
            Assert.Equal(config, field.ConfigJson);
            Assert.Equal(kinds, repository.GetFields(collection).Single(f => f.Id == type).ConfigJson);
            Assert.True(repository.GetFields(collection).Single(f => f.Id == type).IsDocType);
            Assert.Equal(files, repository.GetFieldValues(record)[file]);
            Assert.Equal("Чертеж", repository.GetFieldValues(record)[type]);

            field.Name = "Скан после переименования";
            repository.UpdateField(field);
            var saved = repository.GetFields(collection).Single(f => f.Id == file);
            Assert.True(saved.IsDocFile);
            Assert.True(saved.IsDocType);
            Assert.Equal(config, saved.ConfigJson);
            Assert.Equal(files, repository.GetFieldValues(record)[file]);

            var copy = repository.DuplicateCollection(collection);
            var copyFields = repository.GetFields(copy.Id!.Value).ToDictionary(f => f.Name);
            var copyFile = copyFields[saved.Name];
            var copyType = copyFields["Тип документа"];
            var copyRecord = Assert.Single(repository.GetRecords(copy.Id.Value));
            Assert.True(copyFile.IsDocFile);
            Assert.True(copyFile.IsDocType);
            Assert.True(copyType.IsDocType);
            Assert.Equal(config, copyFile.ConfigJson);
            Assert.Equal(kinds, copyType.ConfigJson);
            Assert.Equal(files, repository.GetFieldValues(copyRecord.Id!.Value)[copyFile.Id!.Value]);
            Assert.Equal("Чертеж", repository.GetFieldValues(copyRecord.Id.Value)[copyType.Id!.Value]);
            Assert.False(File.Exists(directory.File("drawing.pdf")));
            Assert.False(File.Exists(directory.File("appendix.xlsx")));
        }
        finally
        {
            TempDatabase.Cleanup(path);
        }
    }
}
