using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SmartBase.Database;
using SmartBase.Database.Repositories;

namespace SmartBase.Tests.Integration;

/// <summary>
/// Дубль коллекции пакетами (<see cref="ConstructorRepository.CopyCollectionData"/>): каждое
/// значение и строка проекции календаря попадают к записи того же ранга, что и в источнике, при
/// любой нарезке на пакеты; между пакетами база отпускается (общая база в сетевой папке не
/// заперта на всю копию); сбой посреди копии и выход из программы не оставляют недописанную копию.
/// </summary>
public sealed class DuplicateCollectionTests
{
    [Theory]
    [InlineData(19, false, false, 20_000)]
    [InlineData(19, true, true, 5_000)]
    [InlineData(995, false, false, 603)]
    [InlineData(995, true, false, 201)]
    [InlineData(995, false, true, 100)]
    [InlineData(int.MaxValue, false, true, 1)]
    public void First_write_batch_accounts_for_values_per_record(int density, bool shared, bool gentle, int expected)
    {
        var batch = new ConstructorRepository.BatchPacer(null, shared, gentle, density);
        Assert.Equal(expected, batch.Size);
        for (var i = 0; i < 10; i++) batch.Done(TimeSpan.FromMinutes(1));
        Assert.InRange(batch.Size, 1, expected);
        for (var i = 0; i < 20; i++) batch.Done(TimeSpan.Zero);
        var limit = shared || gentle ? 800_000 : 1_100_000;
        Assert.InRange(batch.Size, expected, density > 20 ? Math.Max(1, limit / density) : 250_000);
        var exact = new ConstructorRepository.BatchPacer(3, shared, gentle, density);
        exact.Done(TimeSpan.FromMinutes(1));
        Assert.Equal(3, exact.Size);
    }

    [Theory]
    [InlineData(false, 20_000)]
    [InlineData(true, 12_000)]
    public void Copy_allows_another_writer_to_retry_after_a_long_transaction(bool shared, int expected)
    {
        var batch = new ConstructorRepository.BatchPacer(null, shared);
        batch.Done(TimeSpan.FromSeconds(5), copying: true);
        Assert.Equal(expected, batch.Size);
        Assert.Null(batch.WriterPause(TimeSpan.FromMilliseconds(950), TimeSpan.Zero));
        Assert.Null(batch.WriterPause(TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(180)));
        Assert.Equal(TimeSpan.FromMilliseconds(60),
            batch.WriterPause(TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(120)));
        var fixedBatch = new ConstructorRepository.BatchPacer(42, shared);
        Assert.Null(fixedBatch.WriterPause(TimeSpan.FromSeconds(2), TimeSpan.Zero));
        fixedBatch.Done(TimeSpan.FromSeconds(15), copying: true);
        Assert.Equal(42, fixedBatch.Size);
    }

    [Theory]
    [InlineData(true, false, 800_000, 3)]
    [InlineData(false, false, 1_100_000, 5)]
    [InlineData(false, true, 200_000, 1)]
    public void Rows_with_more_values_than_the_sample_can_finish_a_transaction_early(
        bool shared, bool gentle, int values, int seconds)
    {
        var batch = new ConstructorRepository.BatchPacer(null, shared, gentle, density: 0);
        Assert.False(batch.EndBatch(values - 1, TimeSpan.Zero, copying: true));
        Assert.True(batch.EndBatch(values, TimeSpan.Zero, copying: true));
        Assert.True(batch.EndBatch(0, TimeSpan.FromSeconds(seconds), copying: true));
        Assert.True(batch.EndBatch(values, TimeSpan.Zero, copying: false));
        var exact = new ConstructorRepository.BatchPacer(10, shared, gentle);
        Assert.False(exact.EndBatch(values, TimeSpan.FromMinutes(1), copying: true));
        Assert.False(exact.EndBatch(values, TimeSpan.FromMinutes(1), copying: false));
    }

    [Fact]
    public void Restarting_the_wal_does_not_count_as_a_pause_for_the_next_writer()
    {
        var watch = TimeSpan.FromSeconds(5);
        var released = TimeSpan.FromSeconds(2);
        var retry = TimeSpan.FromMilliseconds(180);
        var copy = new ConstructorRepository.BatchPacer(null, shared: false);
        Assert.Null(copy.WriterPause(watch, released));
        Assert.Equal(retry, copy.WriterPause(watch, released, restarted: true));
        Assert.Equal(retry, copy.WriterPause(TimeSpan.FromMilliseconds(300), released, restarted: true));
        var delete = new ConstructorRepository.BatchPacer(null, shared: false, gentle: true);
        Assert.Null(delete.DeletePause(watch, released));
        Assert.Equal(retry, delete.DeletePause(watch, released, restarted: true));
        Assert.Equal(TimeSpan.FromSeconds(1), delete.DeletePause(watch, TimeSpan.FromSeconds(1), restarted: true));
    }

    [Fact]
    public void Gentle_delete_accounts_for_time_already_spent_outside_the_transaction()
    {
        var paced = new ConstructorRepository.BatchPacer(null, shared: false, gentle: true);
        var busy = TimeSpan.FromSeconds(1);
        Assert.Equal(TimeSpan.FromMilliseconds(200), paced.DeletePause(busy, TimeSpan.FromMilliseconds(800)));
        Assert.Null(paced.DeletePause(busy, TimeSpan.FromSeconds(1)));
        Assert.Null(paced.DeletePause(busy, TimeSpan.FromSeconds(5)));
        Assert.Equal(TimeSpan.FromSeconds(2), paced.DeletePause(TimeSpan.FromSeconds(7), TimeSpan.Zero));
        var fast = new ConstructorRepository.BatchPacer(null, shared: true);
        Assert.Null(fast.DeletePause(busy, TimeSpan.Zero));
    }

    [Fact]
    public void Skipped_delete_rolls_back_the_entire_page_instead_of_retrying_forever()
    {
        using var db = new TempDatabase();
        var (col, _, _) = Seed(db.Constructor, 12);
        using (var c = Open(db.Path))
            Exec(c, "CREATE TRIGGER skip_delete BEFORE DELETE ON db_records BEGIN SELECT RAISE(IGNORE); END");
        var progress = new SyncProgress(_ => throw new InvalidOperationException("Повтор пакета"));
        Assert.Throws<ConstructorRepository.CopyChangedException>(() =>
            db.Constructor.DeleteCollectionData(col, progress, batchSize: 5));
        Assert.Equal("12", Scalar(db.Path, $"SELECT COUNT(*) FROM db_records WHERE CollectionId = {col}"));
        Assert.Equal("24", Scalar(db.Path, "SELECT COUNT(*) FROM db_field_values"));
        Assert.Equal("12", Scalar(db.Path, $"SELECT COUNT(*) FROM calendar_index WHERE CollectionId = {col}"));
    }

    [Theory]
    [InlineData(0, 4096)]
    [InlineData(19, 4096)]
    [InlineData(80, 1000)]
    [InlineData(1000, 80)]
    [InlineData(int.MaxValue, 1)]
    public void Wide_fields_bound_the_temporary_insert_without_dropping_the_last_slice(int columns, int step)
    {
        const long offset = int.MaxValue - 3L;
        var last = offset + 2L * step + 1;
        var slices = ConstructorRepository.DuplicateSlices(offset, last, columns).ToArray();
        Assert.Equal(new[] { (offset, offset + step), (offset + step, last - 1), (last - 1, last) }, slices);
        Assert.Empty(ConstructorRepository.DuplicateSlices(last, last, columns));
    }

    /// <summary>Нарезка на пакеты не путает записи: порядок источника (Position, Id) отличается от
    /// порядка Id, пакет не кратен числу записей, а в копии у записи того же ранга те же название,
    /// значения и строки календаря.</summary>
    [Fact]
    public void Duplicate_in_batches_copies_every_value_to_the_matching_record()
    {
        using var db = new TempDatabase();
        var (colId, textId, dateId) = Seed(db.Constructor, records: 53);

        var newColId = Duplicate(db, colId, batchSize: 10);

        var src  = Ranked(db.Path, colId);
        var copy = Ranked(db.Path, newColId);
        Assert.Equal(53, copy.Count);
        var fields = db.Constructor.GetFields(newColId).ToDictionary(f => f.Name, f => f.Id!.Value);
        var srcValues  = db.Constructor.GetFieldValuesByCollection(colId);
        var copyValues = db.Constructor.GetFieldValuesByCollection(newColId);
        for (var i = 0; i < src.Count; i++)
        {
            Assert.Equal(src[i].Title, copy[i].Title);
            Assert.Equal(srcValues[src[i].Id][textId], copyValues[copy[i].Id][fields["Текст"]]);
            Assert.Equal(srcValues[src[i].Id][dateId], copyValues[copy[i].Id][fields["Дата"]]);
        }
        Assert.Equal(Scalar(db.Path, $"SELECT COUNT(*) FROM calendar_index WHERE CollectionId = {colId}"),
                     Scalar(db.Path, $"SELECT COUNT(*) FROM calendar_index WHERE CollectionId = {newColId}"));
        Assert.Equal("0", Scalar(db.Path, $"SELECT COUNT(*) FROM db_meta WHERE Key LIKE '{ConstructorRepository.PendingPrefix}%'"));
    }

    /// <summary>Записи копии вставляются своими пакетами в зарезервированный блок id: запись,
    /// которую другой писатель (интерфейс, сосед по общей базе) добавил посреди копии, получает id
    /// после блока, а копия — непрерывный блок в порядке ранга источника.</summary>
    [Fact]
    public void Records_added_during_the_copy_never_take_the_reserved_ids()
    {
        using var db = new TempDatabase();
        var (colId, _, _) = Seed(db.Constructor, records: 37);
        var otherCol = SampleData.AddCollection(db.Constructor, "Другая").Id!.Value;

        var foreign = new List<int>();
        var newColId = Duplicate(db, colId, batchSize: 10, progress: done =>
        {
            if (done == 0 || done >= 37) return;
            using var ctx = new AppDbContext(db.Path);
            foreign.Add(SampleData.AddRecord(new ConstructorRepository(ctx), otherCol, $"чужая {done}").Id!.Value);
        });

        var copy = Ranked(db.Path, newColId);
        Assert.Equal(37, copy.Count);
        var first = copy[0].Id;
        Assert.Equal(Enumerable.Range(first, 37), copy.Select(r => r.Id));   // блок подряд, в порядке ранга
        Assert.Equal(3, foreign.Count);
        Assert.All(foreign, id => Assert.True(id > first + 36, $"чужая запись {id} внутри блока копии"));
        Assert.Equal(Ranked(db.Path, colId).Select(r => r.Title), copy.Select(r => r.Title));
    }

    /// <summary>Уборка соседа сочла копию брошенной и забрала маркер (сравнить и записать): копия
    /// прерывается на следующем же пакете, источник цел, а копию и маркер владелец не трогает —
    /// их убирает забравший.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void Source_row_moved_or_deleted_between_batches_cannot_publish_a_mixed_copy(
        bool alreadyCopied, bool move)
    {
        using var db = new TempDatabase();
        var (colId, _, _) = Seed(db.Constructor, records: 22);
        var other = SampleData.AddCollection(db.Constructor, "Другая").Id!.Value;
        var collections = Scalar(db.Path, "SELECT COUNT(*) FROM db_collections");
        var changed = Ranked(db.Path, colId)[alreadyCopied ? 0 : 20].Id;
        var ex = Assert.ThrowsAny<InvalidOperationException>(() => Duplicate(db, colId, batchSize: 10, progress: done =>
        {
            if (done != 10) return;
            using var connection = Open(db.Path);
            Exec(connection, move
                ? $"UPDATE db_records SET CollectionId = {other} WHERE Id = {changed}"
                : $"DELETE FROM db_records WHERE Id = {changed}");
        }));
        Assert.Contains("состав исходной коллекции", ex.Message);
        Assert.Equal(21, db.Constructor.CountRecords(colId));
        Assert.Equal(move ? 1 : 0, db.Constructor.CountRecords(other));
        Assert.Equal(collections, Scalar(db.Path, "SELECT COUNT(*) FROM db_collections"));
        Assert.Equal("0", Scalar(db.Path, $"SELECT COUNT(*) FROM db_meta WHERE Key LIKE '{ConstructorRepository.PendingPrefix}%'"));
    }

    [Fact]
    public void Duplicate_stops_when_a_sweep_claimed_its_marker()
    {
        using var db = new TempDatabase();
        var (colId, _, _) = Seed(db.Constructor, records: 30);
        var collectionsBefore = db.Constructor.GetAllCollections().Count;

        var ex = Assert.Throws<ConstructorRepository.PendingLostException>(() =>
            DuplicateWithMarker(db, colId, batchSize: 10, progress: done =>
            {
                if (done != 10) return;
                using var c = Open(db.Path);
                Exec(c, $"UPDATE db_meta SET Value = Value || ' ' WHERE Key LIKE '{ConstructorRepository.PendingPrefix}%'");
            }));
        Assert.NotNull(ex);

        Assert.Equal(30, db.Constructor.CountRecords(colId));
        Assert.Equal("1", Scalar(db.Path, $"SELECT COUNT(*) FROM db_meta WHERE Key LIKE '{ConstructorRepository.PendingPrefix}%'"));
        // Копию удалит забравший маркер. Пока маркер есть, недописанной копии нет в списках — ее
        // нельзя открыть (аудит 28.12.2026), но в базе она лежит.
        Assert.Equal(collectionsBefore, db.Constructor.GetAllCollections().Count);
        Assert.Equal("1", Scalar(db.Path, "SELECT COUNT(*) FROM db_collections WHERE Name LIKE '%(копия)'"));
        // Остановилась на следующем же пакете: его транзакция откатилась вместе с отметкой.
        var copyId = int.Parse(Scalar(db.Path, "SELECT Id FROM db_collections WHERE Name LIKE '%(копия)'"));
        Assert.Equal(10, db.Constructor.CountRecords(copyId));
    }

    /// <summary>Между пакетами копия не держит базу: у общей базы в сетевой папке (журнал DELETE)
    /// долгая транзакция запирала ее для интерфейса и соседей до конца копии. Посреди дубля другое
    /// подключение успевает записать без ожидания.</summary>
    [Fact]
    public void Duplicate_releases_the_database_between_batches()
    {
        using var db = new TempDatabase();
        var (colId, _, _) = Seed(db.Constructor, records: 40);

        var probes = new List<bool>();
        Duplicate(db, colId, batchSize: 10, progress: done =>
        {
            if (done == 0 || done >= 40) return;
            using var c = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = db.Path, Pooling = false, DefaultTimeout = 1 }.ToString());
            c.Open();
            using var cmd = c.CreateCommand();
            // Настоящая запись: пока копия держит транзакцию, она ждет таймаут и падает «database is locked».
            cmd.CommandText = "INSERT INTO db_meta(Key, Value) VALUES ('test.probe', '1'); DELETE FROM db_meta WHERE Key = 'test.probe';";
            try { cmd.ExecuteNonQuery(); probes.Add(true); }
            catch (SqliteException) { probes.Add(false); }
        });

        Assert.NotEmpty(probes);
        Assert.All(probes, Assert.True);
    }

    /// <summary>Сбой посреди копии (здесь — на третьем пакете значений): копия убирается целиком,
    /// источник цел, маркера незавершенного дубля не остается.</summary>
    [Fact]
    public void Failed_duplicate_leaves_no_partial_copy()
    {
        using var db = new TempDatabase();
        var (colId, _, _) = Seed(db.Constructor, records: 40);
        var collectionsBefore = db.Constructor.GetAllCollections().Count;

        using (var c = Open(db.Path))
            Exec(c, $@"CREATE TRIGGER test_boom BEFORE INSERT ON db_field_values
                       WHEN NEW.RecordId > (SELECT MAX(Id) FROM db_records WHERE CollectionId = {colId}) + 25
                       BEGIN SELECT RAISE(ABORT, 'test boom'); END;");

        Assert.ThrowsAny<Exception>(() => Duplicate(db, colId, batchSize: 10));

        Assert.Equal(collectionsBefore, db.Constructor.GetAllCollections().Count);
        Assert.Equal(40, db.Constructor.CountRecords(colId));
        Assert.Equal("0", Scalar(db.Path, $"SELECT COUNT(*) FROM db_meta WHERE Key LIKE '{ConstructorRepository.PendingPrefix}%'"));
    }

    /// <summary>Маркер прежней сборки (один на базу, без владельца): следующее монтирование базы
    /// убирает недописанную копию и маркер.</summary>
    [Fact]
    public void Unfinished_duplicate_is_swept_on_mount()
    {
        var path = TempDatabase.NewTempPath();
        try
        {
            int colId, partialId;
            using (var m = DatabaseManager.Open(1, "sweep", path))
            {
                (colId, _, _) = Seed(m.Constructor, records: 12);
                partialId = SampleData.AddCollection(m.Constructor, "Коллекция (копия)").Id!.Value;
                SampleData.AddRecords(m.Constructor, partialId, count: 5);
                using var c = Open(path);
                Exec(c, $"INSERT INTO db_meta(Key, Value) VALUES ('{ConstructorRepository.PendingDuplicateKey}', '{partialId}');");
            }
            AppDbContext.ResetPool(path);

            using (var m = DatabaseManager.Open(1, "sweep", path))
            {
                Assert.DoesNotContain(m.Constructor.GetAllCollections(), c => c.Id == partialId);
                Assert.Equal(12, m.Constructor.CountRecords(colId));
            }
            Assert.Equal("0", Scalar(path, $"SELECT COUNT(*) FROM db_meta WHERE Key = '{ConstructorRepository.PendingDuplicateKey}'"));
        }
        finally { TempDatabase.Cleanup(path); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Conflict_in_second_slice_rolls_back_values_dates_and_previously_committed_batch(bool calendar)
    {
        using var db = new TempDatabase();
        var col = SampleData.AddCollection(db.Constructor).Id!.Value;
        var field = SampleData.AddCalendarDateField(db.Constructor, col).Id!.Value;
        const int batch = 4100; // одна полная порция, еще четыре строки до подтверждения
        using (var c = Open(db.Path))
        {
            Exec(c, $"""
                WITH RECURSIVE source(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM source WHERE n < {2 * batch})
                INSERT INTO db_records(CollectionId, CreatedAt, Position, Title, AllDay)
                SELECT {col}, '2026-12-01', n, 'Строка ' || n, 1 FROM source;
                INSERT INTO db_field_values(RecordId, FieldId, Value)
                SELECT Id, {field}, '2026-12-01' FROM db_records WHERE CollectionId={col};
                INSERT INTO calendar_index(RecordId, FieldId, CollectionId, StartIso, EndIso, AllDay)
                SELECT Id, {field}, {col}, '2026-12-01', '2026-12-02', 1 FROM db_records WHERE CollectionId={col};
                """);
            var last = long.Parse(Scalar(db.Path, "SELECT MAX(Id) FROM db_records"));
            var table = calendar ? "calendar_index" : "db_field_values";
            // Конфликт первичного ключа после первой порции второй транзакции.
            Exec(c, $"""
                CREATE TRIGGER duplicate_key AFTER INSERT ON {table}
                WHEN NEW.RecordId > {last + batch + 4096}
                BEGIN
                    INSERT INTO {table} SELECT * FROM {table}
                    WHERE RecordId=NEW.RecordId AND FieldId=NEW.FieldId;
                END;
                """);
        }
        var before = db.Constructor.GetAllCollections().Count;
        var progress = new List<int>();
        var error = Assert.Throws<SqliteException>(() => Duplicate(db, col, batch, progress.Add));
        Assert.Equal(19, error.SqliteErrorCode);
        Assert.Equal(batch, Assert.Single(progress));
        Assert.Equal(before, db.Constructor.GetAllCollections().Count);
        Assert.Equal("0", Scalar(db.Path, $"SELECT COUNT(*) FROM db_meta WHERE Key LIKE '{ConstructorRepository.PendingPrefix}%'"));
        Assert.Equal("0", Scalar(db.Path, "SELECT COUNT(*) FROM pragma_foreign_key_check"));

        using (var c = Open(db.Path)) Exec(c, "DROP TRIGGER duplicate_key");
        var copy = Duplicate(db, col, batch);
        foreach (var id in new[] { col, copy })
        {
            Assert.Equal(batch * 2, db.Constructor.CountRecords(id));
            Assert.Equal("8200", Scalar(db.Path, $"SELECT COUNT(*) FROM calendar_index WHERE CollectionId={id}"));
            Assert.Equal("8200", Scalar(db.Path, $"SELECT SUM(Events) FROM calendar_day_counts WHERE CollectionId={id}"));
            Assert.Equal("8200", Scalar(db.Path, $"""
                SELECT COUNT(*) FROM db_field_values v JOIN db_records r ON v.RecordId=r.Id
                WHERE r.CollectionId={id} AND v.Value='2026-12-01'
                """));
        }
    }

    // ── Стенд ─────────────────────────────────────────────────────────────────

    // Коллекция с текстом и датой (дата — источник календаря, у каждой записи строка проекции).
    // Позиции идут против порядка Id: ранг (Position, Id) у копии обязан совпасть с источником.
    private static (int ColId, int TextId, int DateId) Seed(ConstructorRepository repo, int records)
    {
        var col  = SampleData.AddCollection(repo);
        var text = SampleData.AddField(repo, col.Id!.Value, "Текст", position: 1000);
        var date = SampleData.AddCalendarDateField(repo, col.Id!.Value, position: 2000);
        for (var i = 0; i < records; i++)
        {
            var rec = SampleData.AddRecord(repo, col.Id!.Value, $"R{i:D3}", position: (records - i) * 10);
            repo.SetFieldValue(rec.Id!.Value, text.Id!.Value, $"значение {i}");
            repo.SetFieldValue(rec.Id!.Value, date.Id!.Value, new DateTime(2026, 1, 1).AddDays(i).ToString("yyyy-MM-dd"));
        }
        return (col.Id!.Value, text.Id!.Value, date.Id!.Value);
    }

    // Дубль так же, как его делает боковая панель: шелл и данные на отдельном подключении.
    private static int Duplicate(TempDatabase db, int colId, int batchSize, Action<int>? progress = null)
    {
        using var ctx = new AppDbContext(db.Path);
        var repo  = new ConstructorRepository(ctx);
        var shell = repo.CreateCollectionShell(colId);
        repo.CopyCollectionData(colId, shell.Collection.Id!.Value,
                                progress is null ? null : new SyncProgress(progress), batchSize);
        return shell.Collection.Id!.Value;
    }

    // Дубль с маркером, как у боковой панели (шелл и маркер одной транзакцией, затем данные).
    private static void DuplicateWithMarker(TempDatabase db, int colId, int batchSize, Action<int> progress)
    {
        using var ctx = new AppDbContext(db.Path);
        var repo  = new ConstructorRepository(ctx);
        var shell = repo.CreateCollectionShell(colId);
        ConstructorRepository.PendingCopy pending;
        using (var tx = ctx.Database.BeginTransaction())
        {
            pending = ConstructorRepository.BeginPending(ctx, ConstructorRepository.PendingKind.DuplicateCollection,
                                                         shell.Collection.Id!.Value);
            tx.Commit();
        }
        repo.CopyCollectionData(colId, shell.Collection.Id!.Value, new SyncProgress(progress), batchSize,
                                pending, finishPending: true);
    }

    private sealed class SyncProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    private static List<(int Id, string Title)> Ranked(string path, int colId)
    {
        using var c = Open(path);
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT Id, Title FROM db_records WHERE CollectionId = {colId} ORDER BY Position, Id";
        using var r = cmd.ExecuteReader();
        var list = new List<(int, string)>();
        while (r.Read()) list.Add((r.GetInt32(0), r.GetString(1)));
        return list;
    }

    private static SqliteConnection Open(string path)
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        c.Open();
        return c;
    }

    private static string Scalar(string path, string sql)
    {
        using var c = Open(path);
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar()?.ToString() ?? "";
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
