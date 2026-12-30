using System.Globalization;
using Microsoft.EntityFrameworkCore;
using SmartBase.Database;
using SmartBase.Database.Repositories;

namespace SmartBase.Tests.Integration;

/// <summary>
/// Дубль и удаление столбца пакетами (<c>DuplicateFieldData</c>, <c>DeleteFieldData</c>): огромный
/// столбец коммитится порциями, чтобы журнал базы не держал страницы всей таблицы до конца
/// операции, — итог тот же, что у одной транзакции. Копия поля создается в транзакции своих значений.
/// </summary>
public sealed class FieldBulkOpsTests
{
    private static (int Col, int Field, List<int> Ids) Seed(ConstructorRepository repo, int count)
    {
        var col   = SampleData.AddCollection(repo, "Столбцы").Id!.Value;
        var field = SampleData.AddField(repo, col, "Код", position: 10).Id!.Value;
        var ids   = SampleData.AddRecords(repo, col, count).Select(r => r.Id!.Value).ToList();
        for (var i = 0; i < ids.Count; i++)
            if (i % 7 != 3) repo.SetFieldValue(ids[i], field, $"значение {i}");   // у части записей пусто
        return (col, field, ids);
    }

    private static Dictionary<int, string> ValuesOf(ConstructorRepository repo, List<int> ids, int field) =>
        repo.GetFieldValuesBatch(ids).Where(kv => kv.Value.ContainsKey(field))
            .ToDictionary(kv => kv.Key, kv => kv.Value[field]);

    [Fact]
    public void Id_buffer_preserves_sign_order_and_unique_rows_across_sparse_and_dense_pages()
    {
        var numbers = Enumerable.Range(0, 65536).Select(i => (long)i)
            .Concat([long.MinValue, long.MaxValue, -65537, -65536, -1, 0, 65535, 65536, 65536,
                int.MaxValue, int.MaxValue + 1L, 1L << 52, long.MaxValue])
            .Reverse().ToArray();
        var ids = new FieldRecordIds();
        foreach (var n in numbers) ids.Add(n);
        var expected = numbers.Distinct().Order().ToArray();
        Assert.Equal(expected.Length, ids.Count);
        Assert.Equal(expected, ids.Ordered());
        Assert.Equal(expected.Length, ids.Count);
        var actual = new List<long>();
        foreach (var (before, done, values) in ids.Batches(511))
        {
            Assert.Equal(actual.Count, before);
            actual.AddRange(values.Split(',').Select(s => long.Parse(s, CultureInfo.InvariantCulture)));
            Assert.Equal(Math.Min(before + 511, expected.Length), done);
            Assert.Equal(actual.Count, done);
        }
        Assert.Equal(expected, actual);
        Assert.Empty(new FieldRecordIds().Batches(5));
        Assert.Throws<ArgumentOutOfRangeException>(() => ids.Batches(0).ToArray());
    }

    private sealed class RowProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    [SkippableTheory]
    [InlineData("sqlite", true)]
    [InlineData("sqlite", false)]
    [InlineData("postgres", true)]
    [InlineData("postgres", false)]
    public void Interrupted_field_operation_exposes_only_committed_chunk_and_signals_other_readers(
        string profile, bool copy)
    {
        using var f = new MultiUserTestDatabase(profile);
        var (col, field, ids) = Seed(f.Repo, 55);
        var source = ValuesOf(f.Repo, ids, field);
        using var other = f.OpenContext();
        string? Stamp() => other.DbMeta.Where(m => m.Key == ChangeScope.UnloggedKey).Select(m => m.Value).SingleOrDefault();
        var before = Stamp();
        var progress = new RowProgress(done => { if (done > 10) throw new IOException("Прерывание"); });
        if (copy) Assert.Throws<IOException>(() => f.Repo.DuplicateFieldData(field, progress, 5, 10));
        else Assert.Throws<IOException>(() => f.Repo.DeleteFieldData(field, progress, 5, 10));

        Assert.NotNull(Stamp());
        Assert.NotEqual(before, Stamp());
        var target = copy ? other.DbFields.Single(d => d.CollectionId == col && d.Name == "Код (копия)").Id : field;
        var scope = ChangeScope.ReadFieldChunk(before, Stamp());
        Assert.Equal(col, scope?.Collection);
        Assert.Equal(target, scope?.Field);
        Assert.Null(ChangeScope.ReadFieldChunk(Stamp(), Stamp()));
        Assert.Null(ChangeScope.ReadFieldChunk(before, Stamp() + "x"));
        var rows = other.DbFieldValues.Where(v => v.FieldId == target).OrderBy(v => v.RecordId)
            .Select(v => new { v.RecordId, v.Value }).ToList();
        var ordered = source.Keys.Order();
        Assert.Equal(copy ? ordered.Take(10) : ordered.Skip(10), rows.Select(v => v.RecordId));
        Assert.All(rows, row => Assert.Equal(source[row.RecordId], row.Value));
        if (copy) Assert.Equal(source.Count, other.DbFieldValues.Count(v => v.FieldId == field));
    }

    [SkippableTheory]
    [InlineData("sqlite", true)]
    [InlineData("sqlite", false)]
    [InlineData("postgres", true)]
    [InlineData("postgres", false)]
    public void Field_changes_and_final_audit_are_atomic_on_failure(string profile, bool copy)
    {
        using var f = new MultiUserTestDatabase(profile);
        var (col, field, ids) = Seed(f.Repo, 8);
        var source = ValuesOf(f.Repo, ids, field);
        using var other = f.OpenContext();
        var fields = other.DbFields.Count(d => d.CollectionId == col);
        other.Database.ExecuteSqlRaw(other.IsPostgres
            ? "CREATE FUNCTION reject_audit() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'audit failure'; END; $$; CREATE TRIGGER reject_audit BEFORE INSERT ON change_log FOR EACH ROW EXECUTE FUNCTION reject_audit()"
            : "CREATE TRIGGER reject_audit BEFORE INSERT ON change_log BEGIN SELECT RAISE(ABORT, 'audit failure'); END");
        var error = Record.Exception(() =>
        {
            if (copy) f.Repo.DuplicateFieldData(field, batchSize: 2);
            else f.Repo.DeleteFieldData(field, batchSize: 2);
        });
        Assert.NotNull(error);
        Assert.Contains("audit failure", error.ToString());
        Assert.Equal(fields, other.DbFields.Count(d => d.CollectionId == col));
        Assert.Equal(source.OrderBy(k => k.Key), other.DbFieldValues.Where(v => v.FieldId == field)
            .ToDictionary(v => v.RecordId, v => v.Value).OrderBy(k => k.Key));
    }

    [SkippableTheory]
    [InlineData("sqlite", true)]
    [InlineData("sqlite", false)]
    [InlineData("postgres", true)]
    [InlineData("postgres", false)]
    public void Duplicate_date_is_ready_on_first_show_and_partial_deletion_keeps_matching_projection(
        string profile, bool chunks)
    {
        using var f = new MultiUserTestDatabase(profile);
        var repo = f.Repo;
        var col = SampleData.AddCollection(repo).Id!.Value;
        var field = SampleData.AddCalendarDateField(repo, col, position: 2000).Id!.Value;
        var day = new DateTime(2026, 12, 23);
        var rows = SampleData.AddRecords(repo, col, 9);
        foreach (var row in rows) repo.SetFieldValue(row.Id!.Value, field, "2026-12-23");
        var copy = (chunks ? repo.DuplicateFieldData(field, batchSize: 2, chunkValues: 4)
                           : repo.DuplicateField(field)).Id!.Value;
        using var other = f.OpenContext();
        var source = other.CalendarIndex.Where(v => v.FieldId == field)
            .Select(v => new { v.RecordId, v.CollectionId, v.StartIso, v.EndIso, v.AllDay });
        var duplicate = other.CalendarIndex.Where(v => v.FieldId == copy)
            .Select(v => new { v.RecordId, v.CollectionId, v.StartIso, v.EndIso, v.AllDay });
        Assert.Equal(9, source.Count());
        Assert.Equal(source.OrderBy(v => v.RecordId).ToList(), duplicate.OrderBy(v => v.RecordId).ToList());
        long Total() => repo.GetCalendarDayCountsByRange(day, day.AddDays(1), null).Sum(d => d.Count);
        Assert.Equal(9, Total());
        Assert.False(repo.SetDateFieldVisible(copy, true));
        Assert.Equal(18, Total());
        var progress = new RowProgress(done => { if (done > 4) throw new IOException("Прерывание"); });
        Assert.Throws<IOException>(() => repo.DeleteFieldData(copy, progress, 2, 4));
        Assert.Equal(5, duplicate.Count());
        Assert.Equal(other.DbFieldValues.Where(v => v.FieldId == copy).Select(v => v.RecordId).Order().ToArray(),
            duplicate.Select(v => v.RecordId).Order().ToArray());
        Assert.Equal(14, Total());
        repo.DeleteFieldData(copy);
        Assert.False(duplicate.Any());
        Assert.Equal(9, Total());
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public void Partial_field_publication_targets_one_field_unless_a_signal_was_missed(string profile)
    {
        using var db = new MultiUserTestDatabase(profile);
        var (col, field, _) = Seed(db.Repo, 55);
        var app = TempDatabase.NewTempPath();
        var local = TempDatabase.NewTempPath();
        try
        {
            using var registry = DatabaseRegistry.Open(local, app);
            using var ws = Workspace.Attach(registry, DatabaseManager.Open(1, "Наблюдатель", db.Path, profile));
            using var queue = new MountQueue(ws);
            using var monitor = new DbHealthMonitor(ws, queue);
            using var poller = new ChangePoller(ws, monitor);
            var events = new List<ChangePoller.RemoteChange>();
            poller.RemoteChanges += (_, rows) => events.AddRange(rows);
            poller.PollNow();
            events.Clear();

            var progress = new RowProgress(done =>
            {
                if (done == 15)
                {
                    poller.PollNow();
                    var item = Assert.Single(events);
                    Assert.Equal("field", item.TargetType);
                    Assert.Equal(col, item.Scope?.Collection);
                    Assert.Equal(field, item.Scope?.Field);
                    events.Clear();
                    poller.PollNow();
                    Assert.Empty(events);
                }
                if (done == 35) throw new IOException("Прерывание");
            });
            Assert.Throws<IOException>(() => db.Repo.DeleteFieldData(field, progress, 5, 10));
            poller.PollNow();
            Assert.Contains(events, e => e.TargetType == "collection" && e.Scope is null);
            events.Clear();
            poller.PollNow();
            Assert.Empty(events);
        }
        finally { TempDatabase.Cleanup(local); TempDatabase.Cleanup(app); }
    }

    [Theory]
    [InlineData(10, 20)]                 // порциями: коммит каждые 20 значений
    [InlineData(10000, 500_000)]         // одной транзакцией
    public void Duplicate_and_delete_give_same_result_by_chunks(int batchSize, int chunkValues)
    {
        using var db = new TempDatabase();
        var repo = db.Constructor;
        var (col, field, ids) = Seed(repo, 55);
        var source = ValuesOf(repo, ids, field);

        var copy = repo.DuplicateFieldData(field, batchSize: batchSize, chunkValues: chunkValues);
        Assert.Equal(source, ValuesOf(repo, ids, copy.Id!.Value));
        Assert.Contains(repo.GetFields(col), f => f.Id == copy.Id && f.Name == "Код (копия)");

        repo.DeleteFieldData(copy.Id!.Value, batchSize: batchSize, chunkValues: chunkValues);
        Assert.DoesNotContain(repo.GetFields(col), f => f.Id == copy.Id);
        Assert.Empty(ValuesOf(repo, ids, copy.Id!.Value));
        Assert.Equal(source, ValuesOf(repo, ids, field));   // исходник не тронут
    }
}
