using Microsoft.EntityFrameworkCore;
using SmartBase.Core.Importers;
using SmartBase.Core.Models;
using SmartBase.Database.Repositories;

namespace SmartBase.Tests.Integration;

public sealed class ImportPublicationTests
{
    [SkippableTheory]
    [InlineData("sqlite", "rows")]
    [InlineData("postgres", "rows")]
    [InlineData("sqlite", "portable")]
    [InlineData("postgres", "portable")]
    [InlineData("sqlite", "snapshot")]
    [InlineData("postgres", "snapshot")]
    public void Import_dates_are_ready_before_reopening_or_enabling_the_column(string provider, string path)
    {
        using var db = new MultiUserTestDatabase(provider);
        var repo = db.Repo;
        var col = SampleData.AddCollection(repo, "Результат").Id!.Value;
        var hidden = SampleData.AddField(repo, col, "Расчет", "date").Id!.Value;
        var day = SampleData.AddCalendarDateField(repo, col, "Срок", 2000).Id!.Value;
        var text = SampleData.AddField(repo, col, "Комментарий", position: 3000).Id!.Value;
        var date = new DateTime(2026, 12, 28);
        var timed = new DateValue(date.AddHours(19), date.AddDays(1).AddMinutes(43), false);
        var whole = new DateValue(date, date.Add(DateValue.EndOfDay), true);
        var values = new[] { timed.ToStorage(), whole.ToStorage(), whole.ToStorage() };
        int n = 1;
        switch (path)
        {
            case "rows":
                // На PostgreSQL две команды для дат внутри первого пакета.
                n = 1003;
                repo.BulkAddRecords(col, [hidden, day, text],
                    Enumerable.Range(1, n).Select(i => new BulkRecordRow("Заказ " + i, values))
                        .Append(new BulkRecordRow("Нет данных", ["без даты", ""]))
                        .Append(new BulkRecordRow("Пусто", [])),
                    n + 2, CancellationToken.None, batchSize: 1002);
                break;
            case "portable":
                var schema = new ImportSchema("Название", ["Расчет", "Срок", "Комментарий"], 1, 0)
                {
                    PortableSchema = new RelationPortableSchema(1, col, repo.EnsureRelationBaseId(),
                        repo.RelationDatabaseIdentity, [],
                        [new(hidden, "Расчет", "date"), new(day, "Срок", "date"), new(text, "Комментарий", "text")]),
                };
                var row = new ImportRow("Заказ", values)
                {
                    PortableRow = new RelationPortableRow(7, "Заказ",
                        new() { [hidden] = values[0], [day] = values[1], [text] = values[2] }, []),
                };
                col = repo.ImportStreamedCollection("Переносимый JSON", null, schema, [row], CancellationToken.None);
                break;
            case "snapshot":
                var record = SampleData.AddRecord(repo, col, "Заказ").Id!.Value;
                repo.SetFieldValue(record, hidden, values[0]);
                repo.SetFieldValue(record, day, values[1]);
                repo.SetFieldValue(record, text, values[2]);
                var snapshot = repo.ExportCollection(col);
                snapshot.Collection.Name = "Снимок";
                col = repo.ImportCollection(snapshot, null).Id!.Value;
                break;
            default: throw new ArgumentOutOfRangeException(nameof(path));
        }
        using var read = db.OpenContext();
        var indexed = read.CalendarIndex.AsNoTracking().Where(e => e.CollectionId == col)
            .Select(e => new { e.RecordId, e.Record.Title, e.Field.Name, e.StartIso, e.EndIso, e.AllDay }).ToList();
        Assert.Equal(2 * n, indexed.Count);
        Assert.Equal(n, indexed.Select(e => e.RecordId).Distinct().Count());
        Assert.All(indexed, e =>
        {
            Assert.StartsWith("Заказ", e.Title);
            Assert.True(e.Name is "Срок" or "Расчет");
            var expected = e.Name == "Срок" ? whole : timed;
            Assert.Equal(expected.AllDay, e.AllDay);
            Assert.Equal(expected.ToRecordColumns(), (e.StartIso, e.EndIso));
        });
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public void Import_dates_if_the_projection_is_skipped_roll_back_the_batch(string provider)
    {
        using var db = new MultiUserTestDatabase(provider);
        var col = SampleData.AddCollection(db.Repo, "Копия").Id!.Value;
        var date = SampleData.AddField(db.Repo, col, "Расчет", "date").Id!.Value;
        using var check = db.OpenContext();
        var before = check.ChangeLog.Count();
        if (provider == "sqlite")
            check.Database.ExecuteSqlRaw("CREATE TRIGGER omit_date BEFORE INSERT ON calendar_index BEGIN SELECT RAISE(IGNORE); END");
        else
            check.Database.ExecuteSqlRaw("""
                CREATE FUNCTION skip_date() RETURNS TRIGGER AS $$
                BEGIN RETURN NULL; END;
                $$ LANGUAGE plpgsql;
                CREATE TRIGGER omit_date BEFORE INSERT ON calendar_index FOR EACH ROW EXECUTE FUNCTION skip_date();
                """);
        void Write() => db.Repo.BulkAddRecords(col, [date],
            [new("Заказ", ["2026-12-29"])], 1, CancellationToken.None);
        if (provider == "sqlite") Assert.Throws<ConstructorRepository.CopyChangedException>(Write);
        else Assert.Throws<InvalidDataException>(Write);
        Assert.Empty(check.DbRecords.Where(r => r.CollectionId == col));
        Assert.Empty(check.DbFieldValues.Where(v => v.FieldId == date));
        Assert.Equal(before, check.ChangeLog.Count());
    }

    [SkippableTheory]
    [InlineData("sqlite", false)]
    [InlineData("postgres", false)]
    [InlineData("sqlite", true)]
    [InlineData("postgres", true)]
    public void Import_stays_hidden_until_publication_and_cleans_up_on_cancel(string provider, bool cancel)
    {
        using var db = new MultiUserTestDatabase(provider);
        using var other = db.OpenContext();
        var reader = new ConstructorRepository(other);
        using var stop = new CancellationTokenSource();
        const string name = "Таблица из файла";
        var id = 0;
        IEnumerable<ImportRow> Rows()
        {
            yield return new ImportRow("А", ["1"]);
            id = other.DbCollections.AsNoTracking().Single(c => c.Name == name).Id;
            Assert.Single(other.DbRecords.AsNoTracking().Where(r => r.CollectionId == id));
            Assert.Null(reader.GetCollection(id));
            Assert.Null(reader.ReadOpenSnapshot(id).Collection);
            Assert.DoesNotContain(reader.GetAllCollections(), c => c.Id == id);
            if (cancel) stop.Cancel();
            yield return new ImportRow("Б", ["2"]);
        }

        int Import() => db.Repo.ImportStreamedCollection(name, null,
            new ImportSchema("Название", ["Номер"], 2, 0), Rows(), stop.Token, batchSize: 1);
        if (cancel)
        {
            Assert.ThrowsAny<OperationCanceledException>(() => Import());
            Assert.False(other.DbCollections.Any(c => c.Id == id));
            Assert.False(other.DbRecords.Any(r => r.CollectionId == id));
            Assert.False(other.ChangeLog.Any(c => c.Action == "import" && c.TargetName == name));
        }
        else
        {
            var result = Import();
            Assert.Equal(id, result);
            Assert.Equal(name, reader.GetCollection(id)?.Name);
            Assert.Equal(2, other.DbRecords.Count(r => r.CollectionId == id));
            Assert.NotNull(other.ChangeLog.Single(c => c.Action == "import" && c.TargetName == name).ScopeJson);
        }
        Assert.True(id > 0);
        Assert.False(other.DbMeta.Any(m => m.Key.StartsWith("pending.")));
    }

    [SkippableTheory]
    [InlineData("sqlite", true, true)]
    [InlineData("sqlite", true, false)]
    [InlineData("sqlite", false, true)]
    [InlineData("sqlite", false, false)]
    [InlineData("postgres", true, true)]
    [InlineData("postgres", true, false)]
    [InlineData("postgres", false, true)]
    [InlineData("postgres", false, false)]
    public void A_missing_insert_cannot_publish_an_import_or_commit_the_affected_batch(
        string provider, bool import, bool skipRecord)
    {
        using var db = new MultiUserTestDatabase(provider);
        var repo = db.Repo;
        using var check = db.OpenContext();
        var original = SampleData.AddCollection(repo, "Исходная").Id!.Value;
        var field = SampleData.AddField(repo, original, "Код").Id!.Value;
        var keep = SampleData.AddRecord(repo, original, "Сохранить").Id!.Value;
        repo.SetFieldValue(keep, field, "123");
        var before = check.ChangeLog.Count();
        if (provider == "sqlite")
        {
            check.Database.ExecuteSqlRaw(skipRecord
                ? "CREATE TRIGGER omit BEFORE INSERT ON db_records WHEN NEW.Title = 'Б' BEGIN SELECT RAISE(IGNORE); END"
                : "CREATE TRIGGER omit BEFORE INSERT ON db_field_values WHEN NEW.Value = '2' BEGIN SELECT RAISE(IGNORE); END");
        }
        else
        {
            check.Database.ExecuteSqlRaw("""
                CREATE FUNCTION test_omit() RETURNS TRIGGER AS $$
                BEGIN RETURN NULL; END;
                $$ LANGUAGE plpgsql;
                """);
            check.Database.ExecuteSqlRaw(skipRecord
                ? "CREATE TRIGGER omit BEFORE INSERT ON db_records FOR EACH ROW WHEN (NEW.title = 'Б') EXECUTE FUNCTION test_omit()"
                : "CREATE TRIGGER omit BEFORE INSERT ON db_field_values FOR EACH ROW WHEN (NEW.value = '2') EXECUTE FUNCTION test_omit()");
        }

        // В первой строке уже есть данные. У пропущенной записи нет ни одного
        // значения — ошибку нельзя заметить по внешнему ключу значения.
        ImportRow[] rows =
        [
            new("А", ["1"]), new("Б", [skipRecord ? "" : "2"]), new("В", ["3"])
        ];
        if (import)
            Assert.Throws<InvalidDataException>(() => repo.ImportStreamedCollection("Копия", null,
                new ImportSchema("Имя", ["Код"], 3, 0), rows, default, batchSize: 1));
        else
            Assert.Throws<InvalidDataException>(() => repo.BulkAddRecords(original, [field],
                rows.Select(r => new BulkRecordRow(r.Title, r.FieldValues)), 3, default));
        Assert.False(check.DbCollections.Any(c => c.Name == "Копия"));
        Assert.False(check.DbMeta.Any(m => m.Key.StartsWith("pending.")));
        Assert.Equal(before, check.ChangeLog.Count());
        Assert.Equal(keep, check.DbRecords.Single(r => r.CollectionId == original).Id);
        Assert.Equal("123", check.DbFieldValues.Single(v => v.FieldId == field).Value);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Postgres_record_batches_preserve_title_value_pairs_across_sequence_gaps(bool import)
    {
        using var db = new MultiUserTestDatabase("postgres");
        using var check = db.OpenContext();
        check.Database.ExecuteSqlRaw("""
            CREATE TABLE batch_counts (n int);
            CREATE FUNCTION test_count_batch() RETURNS TRIGGER AS $$
            BEGIN INSERT INTO batch_counts SELECT COUNT(*) FROM batch_rows; RETURN NULL; END;
            $$ LANGUAGE plpgsql;
            CREATE TRIGGER count_batch AFTER INSERT ON db_records
                REFERENCING NEW TABLE AS batch_rows FOR EACH STATEMENT EXECUTE FUNCTION test_count_batch();
            CREATE FUNCTION test_take_id() RETURNS TRIGGER AS $$
            BEGIN PERFORM nextval(pg_get_serial_sequence('db_records', 'id')); RETURN NEW; END;
            $$ LANGUAGE plpgsql;
            CREATE TRIGGER take_id BEFORE INSERT ON db_records FOR EACH ROW EXECUTE FUNCTION test_take_id();
            """);

        const int count = 2005;
        // Вторая транзакция и последняя порция обе неполные. Названия
        // специально повторяются. Идентификатор нельзя получить прибавлением.
        var rows = Enumerable.Range(1, count)
            .Select(i => new ImportRow($"Тест '№ {i % 7}'", [$"Значение {i}"])).ToArray();
        int collection;
        List<int>? ids = null;
        if (import)
            collection = db.Repo.ImportStreamedCollection("Импорт", null,
                new ImportSchema("Имя", ["Код"], count, 0), rows, default, batchSize: 2003);
        else
        {
            collection = SampleData.AddCollection(db.Repo, "Исходная").Id!.Value;
            var field = SampleData.AddField(db.Repo, collection, "Код").Id!.Value;
            ids = db.Repo.BulkAddRecords(collection, [field],
                rows.Select(r => new BulkRecordRow(r.Title, r.FieldValues)), count, default, batchSize: 2003);
        }

        var saved = (from r in check.DbRecords join v in check.DbFieldValues on r.Id equals v.RecordId
                     where r.CollectionId == collection orderby r.Position
                     select new { r.Id, r.Position, r.Title, v.Value }).ToArray();
        Assert.Equal(count, saved.Length);
        for (var i = 0; i < count; i++)
        {
            Assert.Equal(rows[i].Title, saved[i].Title);
            Assert.Equal(rows[i].FieldValues[0], saved[i].Value);
            Assert.Equal((i + 1) * 1000, saved[i].Position);
            if (i > 0) Assert.True(saved[i].Id > saved[i - 1].Id + 1);
            if (ids is not null) Assert.Equal(ids[i], saved[i].Id);
        }
        var chunks = check.Database.SqlQueryRaw<int>("SELECT n FROM batch_counts ORDER BY n").ToList();
        Assert.Equal([2, 3, 2000], chunks);
    }
}
