using Npgsql;
using SmartBase.Database;
using SmartBase.Database.Repositories;

namespace SmartBase.Tests.Integration;

/// <summary>
/// Ссылки данных записи на PostgreSQL проверяются триггерами на целый запрос
/// (миграция StatementForeignKeysPg) вместо построчных внешних ключей. Тесты держат правила ключа:
/// строка без записи или свойства не пишется (ошибка 23503), удаление записи, свойства и коллекции
/// уносит все ссылающиеся строки, гонка «сосед дописывает значение — мы удаляем запись» не оставляет
/// сирот ни в каком порядке, а каскад в транзакции со старым снимком отказывает явно. Там же —
/// защита дубля от плана на устаревшей статистике (временная карта с индексом, RefreshStatsPg).
/// Без стенда PostgreSQL (порт 5455) тесты помечаются Skipped.
/// </summary>
public sealed class PgStatementForeignKeysTests
{
    private const int DbId = 131;

    private sealed class Stand : IDisposable
    {
        public readonly string Cs = PgTestServer.ConnectionString(PgTestServer.Database1);
        public readonly DatabaseManager Pg;
        public ConstructorRepository Repo => Pg.Constructor;

        public Stand()
        {
            Exec(Cs, "DROP SCHEMA IF EXISTS public CASCADE; CREATE SCHEMA public;");
            Pg = DatabaseManager.Open(DbId, "pg-statement-fk", Cs, provider: "postgres");
        }

        public void Dispose() => Pg.Dispose();
    }

    private static (int Col, int Field, int Date, int Record) Seed(ConstructorRepository repo)
    {
        var col    = SampleData.AddCollection(repo, "Ссылки").Id!.Value;
        var field  = SampleData.AddField(repo, col, "Текст").Id!.Value;
        var date   = SampleData.AddCalendarDateField(repo, col, "Срок").Id!.Value;
        var record = SampleData.AddRecord(repo, col, "Запись").Id!.Value;
        repo.SetFieldValue(record, field, "значение");
        repo.SetFieldValue(record, date, "2026-12-27");
        return (col, field, date, record);
    }

    [SkippableFact]
    public void Rows_need_existing_record_and_property()
    {
        Skip.IfNot(PgTestServer.IsAvailable, "Стенд PostgreSQL sb-pg (порт 5455) не поднят");
        using var s = new Stand();
        var (col, field, _, record) = Seed(s.Repo);
        const int missing = 987_654;

        ForeignKeyError(s.Cs, $"INSERT INTO db_field_values (recordid, fieldid, value) VALUES ({missing}, {field}, 'x')");
        ForeignKeyError(s.Cs, $"INSERT INTO db_field_values (recordid, fieldid, value) VALUES ({record}, {missing}, 'x')");
        ForeignKeyError(s.Cs, $"UPDATE db_field_values SET recordid = {missing} WHERE recordid = {record} AND fieldid = {field}");
        ForeignKeyError(s.Cs, $"UPDATE db_field_values SET fieldid = {missing} WHERE recordid = {record} AND fieldid = {field}");
        ForeignKeyError(s.Cs, $@"INSERT INTO calendar_index (recordid, fieldid, collectionid, startiso, endiso, allday)
                                 VALUES ({missing}, {field}, {col}, '2026-12-27', '2026-12-27', 1)");
        ForeignKeyError(s.Cs, $@"INSERT INTO calendar_index (recordid, fieldid, collectionid, startiso, endiso, allday)
                                 VALUES ({record}, {missing}, {col}, '2026-12-27', '2026-12-27', 1)");
        ForeignKeyError(s.Cs, $@"INSERT INTO db_record_links (fieldid, fromrecordid, torecordid, targetdbid, position)
                                 VALUES ({field}, {missing}, {record}, 0, 1)");
        ForeignKeyError(s.Cs, $@"INSERT INTO db_record_links (fieldid, fromrecordid, torecordid, targetdbid, position)
                                 VALUES ({missing}, {record}, {record}, 0, 1)");
        ForeignKeyError(s.Cs, $"INSERT INTO cell_style (collectionid, recordid, key) VALUES ({col}, {missing}, 'row')");

        // Пакет, где хоть одна строка без родителя, не пишется целиком.
        ForeignKeyError(s.Cs, $@"INSERT INTO db_field_values (recordid, fieldid, value)
                                 SELECT r, {field}, 'x' FROM unnest(ARRAY[{record}, {missing}]) r
                                 ON CONFLICT (recordid, fieldid) DO NOTHING");
        Assert.Equal("значение", s.Repo.GetFieldValues(record)[field]);

        // Обычная правка значения столбцов ссылки не трогает и проходит; путь программы тоже.
        Exec(s.Cs, $"UPDATE db_field_values SET value = 'правка' WHERE recordid = {record} AND fieldid = {field}");
        s.Repo.SetFieldValue(record, field, "снова");
        Assert.Equal("снова", s.Repo.GetFieldValues(record)[field]);
        Exec(s.Cs, $"INSERT INTO cell_style (collectionid, recordid, key, bg) VALUES ({col}, {record}, 'row', '#fff')");
        Assert.Equal(1, Scalar(s.Cs, $"SELECT COUNT(*) FROM cell_style WHERE recordid = {record}"));
    }

    [SkippableFact]
    public void Deleting_record_property_or_collection_removes_referencing_rows()
    {
        Skip.IfNot(PgTestServer.IsAvailable, "Стенд PostgreSQL sb-pg (порт 5455) не поднят");
        using var s = new Stand();
        var (col, field, date, record) = Seed(s.Repo);
        var other = SampleData.AddRecord(s.Repo, col, "Другая").Id!.Value;
        s.Repo.SetFieldValue(other, field, "другое");
        s.Repo.SetFieldValue(other, date, "2026-12-28");
        Exec(s.Cs, $@"INSERT INTO db_record_links (fieldid, fromrecordid, torecordid, targetdbid, position)
                      VALUES ({field}, {record}, {other}, 0, 1), ({field}, {other}, {record}, 0, 1);
                      INSERT INTO cell_style (collectionid, recordid, key, bg)
                      VALUES ({col}, {record}, 'row', '#fff'), ({col}, {other}, 'row', '#000');");

        long Rows(string table, string column, int id) => Scalar(s.Cs, $"SELECT COUNT(*) FROM {table} WHERE {column} = {id}");

        Exec(s.Cs, $"DELETE FROM db_records WHERE id = {record}");
        Assert.Equal(0, Rows("db_field_values", "recordid", record));
        Assert.Equal(0, Rows("calendar_index", "recordid", record));
        Assert.Equal(0, Rows("db_record_links", "fromrecordid", record));
        Assert.Equal(0, Rows("cell_style", "recordid", record));
        Assert.Equal(2, Rows("db_field_values", "recordid", other));
        Assert.Equal(1, Rows("calendar_index", "recordid", other));
        Assert.Equal(1, Rows("db_record_links", "fromrecordid", other));   // цель связи ключа не имеет
        Assert.Equal(1, Rows("cell_style", "recordid", other));

        Exec(s.Cs, $"DELETE FROM db_fields WHERE id = {date}");
        Assert.Equal(0, Rows("db_field_values", "fieldid", date));
        Assert.Equal(0, Rows("calendar_index", "fieldid", date));
        Assert.Equal(1, Rows("db_field_values", "fieldid", field));
        Exec(s.Cs, $"DELETE FROM db_fields WHERE id = {field}");
        Assert.Equal(0, Rows("db_field_values", "fieldid", field));
        Assert.Equal(0, Rows("db_record_links", "fieldid", field));

        // Коллекция: записи и свойства уходят каскадом ключа коллекции, их строки — триггерами.
        var (col2, field2, date2, record2) = Seed(s.Repo);
        Exec(s.Cs, $"INSERT INTO cell_style (collectionid, recordid, key) VALUES ({col2}, {record2}, 'row')");
        Exec(s.Cs, $"DELETE FROM db_collections WHERE id = {col2}");
        Assert.Equal(0, Rows("db_field_values", "recordid", record2));
        Assert.Equal(0, Rows("calendar_index", "recordid", record2));
        Assert.Equal(0, Rows("cell_style", "recordid", record2));
        Assert.Equal(0, Rows("db_field_values", "fieldid", field2) + Rows("calendar_index", "fieldid", date2));

        // Путь программы: удаление записи и коллекции.
        var (col3, field3, _, record3) = Seed(s.Repo);
        s.Repo.DeleteRecord(record3);
        Assert.Equal(0, Rows("db_field_values", "recordid", record3));
        var keep = SampleData.AddRecord(s.Repo, col3, "Остается").Id!.Value;
        s.Repo.SetFieldValue(keep, field3, "x");
        s.Repo.DeleteCollection(col3);
        Assert.Equal(0, Rows("db_field_values", "recordid", keep));
        Assert.Equal(0, Scalar(s.Cs, "SELECT COUNT(*) FROM db_field_values v WHERE NOT EXISTS (SELECT 1 FROM db_records r WHERE r.id = v.recordid)"));
    }

    // Сосед дописал значение и держит транзакцию; мы удаляем запись. Удаление ждет его замок и после
    // его подтверждения уносит и новое значение — каскад видит строку свежим снимком.
    [SkippableFact]
    public async Task Delete_waiting_for_neighbour_insert_takes_its_row_too()
    {
        Skip.IfNot(PgTestServer.IsAvailable, "Стенд PostgreSQL sb-pg (порт 5455) не поднят");
        using var s = new Stand();
        var (col, _, _, record) = Seed(s.Repo);
        var fresh = SampleData.AddField(s.Repo, col, "Новое").Id!.Value;

        await using var neighbour = Open(s.Cs);
        await using var tx = await neighbour.BeginTransactionAsync();
        await using (var insert = new NpgsqlCommand(
            $"INSERT INTO db_field_values (recordid, fieldid, value) VALUES ({record}, {fresh}, 'сосед')", neighbour, tx))
            await insert.ExecuteNonQueryAsync();

        var delete = Task.Run(() => Exec(s.Cs, $"DELETE FROM db_records WHERE id = {record}"));
        await Task.Delay(700);
        Assert.False(delete.IsCompleted, "удаление должно ждать замок соседа на записи");
        await tx.CommitAsync();
        await delete.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(0, Scalar(s.Cs, $"SELECT COUNT(*) FROM db_field_values WHERE recordid = {record}"));
        Assert.Equal(0, Scalar(s.Cs, $"SELECT COUNT(*) FROM db_records WHERE id = {record}"));
    }

    // Обратный порядок: мы удалили запись и не подтвердили; сосед пишет ей значение. Его запись
    // ждет нашего подтверждения и получает отказ ключа.
    [SkippableFact]
    public async Task Insert_waiting_for_neighbour_delete_is_refused()
    {
        Skip.IfNot(PgTestServer.IsAvailable, "Стенд PostgreSQL sb-pg (порт 5455) не поднят");
        using var s = new Stand();
        var (col, _, _, record) = Seed(s.Repo);
        var fresh = SampleData.AddField(s.Repo, col, "Новое").Id!.Value;

        await using var deleter = Open(s.Cs);
        await using var tx = await deleter.BeginTransactionAsync();
        await using (var delete = new NpgsqlCommand($"DELETE FROM db_records WHERE id = {record}", deleter, tx))
            await delete.ExecuteNonQueryAsync();

        var insert = Task.Run(() => Exec(s.Cs,
            $"INSERT INTO db_field_values (recordid, fieldid, value) VALUES ({record}, {fresh}, 'сосед')"));
        await Task.Delay(700);
        Assert.False(insert.IsCompleted, "запись значения должна ждать удаление соседа");
        await tx.CommitAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() => insert.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, error.SqlState);
        Assert.Equal(0, Scalar(s.Cs, $"SELECT COUNT(*) FROM db_field_values WHERE recordid = {record}"));
    }

    // Старый снимок не видит строку, которую сосед подтвердил после его начала: каскад оставил бы
    // ее без записи. Поэтому в REPEATABLE READ и SERIALIZABLE удаление записи и свойства отказывает.
    [SkippableFact]
    public void Cascade_refuses_snapshot_isolation()
    {
        Skip.IfNot(PgTestServer.IsAvailable, "Стенд PostgreSQL sb-pg (порт 5455) не поднят");
        using var s = new Stand();
        var (_, field, _, record) = Seed(s.Repo);

        foreach (var (sql, level) in new[]
                 {
                     ($"DELETE FROM db_records WHERE id = {record}", "REPEATABLE READ"),
                     ($"DELETE FROM db_fields WHERE id = {field}", "SERIALIZABLE"),
                 })
        {
            var error = Assert.Throws<PostgresException>(() =>
                Exec(s.Cs, $"BEGIN ISOLATION LEVEL {level}; {sql}; COMMIT;"));
            Assert.Equal(PostgresErrorCodes.ObjectNotInPrerequisiteState, error.SqlState);
        }
        Assert.Equal(1, Scalar(s.Cs, $"SELECT COUNT(*) FROM db_records WHERE id = {record}"));

        // Удаление, которое ничего не нашло, каскада не требует и проходит в любом снимке.
        Exec(s.Cs, "BEGIN ISOLATION LEVEL REPEATABLE READ; DELETE FROM db_records WHERE id = -1; COMMIT;");
    }

    // Таблицу очистили и залили заново: очистка записала статистику «0 строк», и планировщик считает
    // таблицу значений пустой. Без индекса временной карты каждый пакет дубля соединял все значения
    // со всей картой (10^10 сравнений на пакет, минуты); с индексом — поиск. Пересчет статистики
    // перед копией выключен порогом: так бывает у пользователя без прав владельца таблиц, которому
    // сервер ANALYZE не дает, — тогда остается только индекс карты.
    [SkippableFact]
    public void Duplicate_on_stale_statistics_does_not_stall()
    {
        Skip.IfNot(PgTestServer.IsAvailable, "Стенд PostgreSQL sb-pg (порт 5455) не поднят");
        using var s = new Stand();
        const int records = 50_000, fields = 20;
        var (col, _) = WideCollection(s.Repo, fields);
        FillSql(s.Cs, col, records);
        MakeStatisticsStale(s.Cs, col);
        FillSql(s.Cs, col, records);
        Assert.Equal(0, Scalar(s.Cs, "SELECT reltuples::bigint FROM pg_class WHERE relname = 'db_field_values'"));

        var threshold = ConstructorRepository.AnalyzeAfterRecords;
        ConstructorRepository.AnalyzeAfterRecords = long.MaxValue;
        try
        {
            // Предел на запрос: сломанный план падает ошибкой, а не вешает прогон тестов. Пакет
            // дубля с индексом карты идет 1–2 с, без него — десятки секунд.
            using var guarded = DatabaseManager.Open(DbId + 1, "pg-statement-fk-guard",
                s.Cs + ";Options=-c statement_timeout=15000", provider: "postgres");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var copy = guarded.Constructor.DuplicateCollectionIsolated(col);
            Console.WriteLine($"Дубль на устаревшей статистике: {watch.Elapsed.TotalSeconds:0.0} с");
            Assert.Equal(records, guarded.Constructor.CountRecords(copy));
            // Подсчет тоже идет от записей к значениям: соединение на устаревшей статистике медленное.
            long Values(int c) => Scalar(s.Cs, $@"SELECT COALESCE(SUM(x.n), 0) FROM db_records r
                CROSS JOIN LATERAL (SELECT COUNT(*) AS n FROM db_field_values v WHERE v.recordid = r.id) x
                WHERE r.collectionid = {c}");
            Assert.InRange(Values(col), (long)records * fields, long.MaxValue);
            Assert.Equal(Values(col), Values(copy));
            Assert.Equal(0, Scalar(s.Cs, "SELECT reltuples::bigint FROM pg_class WHERE relname = 'db_field_values'"));
        }
        finally { ConstructorRepository.AnalyzeAfterRecords = threshold; }
    }

    // Большая заливка (дубль от AnalyzeAfterRecords записей, перенос в PostgreSQL) пересчитывает
    // статистику сама, не дожидаясь автоочистки (она здесь выключена).
    [SkippableFact]
    public void Large_duplicate_and_move_refresh_statistics()
    {
        Skip.IfNot(PgTestServer.IsAvailable, "Стенд PostgreSQL sb-pg (порт 5455) не поднят");
        using var s = new Stand();
        var records = (int)ConstructorRepository.AnalyzeAfterRecords;
        var (col, fieldIds) = WideCollection(s.Repo, 2);
        Fill(s.Repo, col, fieldIds, records);
        MakeStatisticsStale(s.Cs, col);
        Fill(s.Repo, col, fieldIds, records);
        long Tuples() => Scalar(s.Cs, "SELECT reltuples::bigint FROM pg_class WHERE relname = 'db_field_values'");
        Assert.Equal(0, Tuples());

        // До копии статистика пересчитывается по источнику (2 значения на запись), после — по
        // источнику и копии вместе (4): порог между ними отличает пересчет после копии.
        s.Repo.DuplicateCollectionIsolated(col);
        Assert.InRange(Tuples(), 3L * records, long.MaxValue);

        MakeStatisticsStale(s.Cs, null);
        Assert.Equal(0, Tuples());
        using var lite = new TempDatabase(dbId: 1, name: "lite");
        var (liteCol, liteFields) = WideCollection(lite.Constructor, 2);
        Fill(lite.Constructor, liteCol, liteFields, records);
        var moved = s.Repo.MoveCollectionIsolated(lite.Path, liteCol, targetGroupId: null, sourceDbId: 1, targetDbId: DbId);
        Assert.Equal(records, s.Repo.CountRecords(moved));
        Assert.InRange(Tuples(), records, long.MaxValue);
    }

    private static (int Col, List<int> Fields) WideCollection(ConstructorRepository repo, int fields)
    {
        var col = SampleData.AddCollection(repo, "Широкая").Id!.Value;
        var ids = Enumerable.Range(1, fields)
            .Select(i => SampleData.AddField(repo, col, $"Поле {i}", position: i * 1000).Id!.Value).ToList();
        return (col, ids);
    }

    private static void Fill(ConstructorRepository repo, int col, List<int> fields, int records) =>
        repo.BulkAddRecords(col, fields,
            Enumerable.Range(0, records).Select(i =>
                new BulkRecordRow($"Запись {i}", fields.Select(f => (string?)$"{f}-{i}").ToList())),
            records, default);

    // Записи и значения одним запросом каждые: путь программы пишет значение отдельной командой, и
    // миллион значений заливался бы минуты.
    private static void FillSql(string cs, int col, int records) =>
        Exec(cs, $@"INSERT INTO db_records (collectionid, createdat, updatedat, createdby, updatedby, position, title, allday)
                    SELECT {col}, '2026-12-27', '2026-12-27', 'тест', 'тест', g * 1000, 'Запись ' || g, 0
                    FROM generate_series(1, {records}) g;
                    INSERT INTO db_field_values (recordid, fieldid, value)
                    SELECT r.id, f.id, f.id || '-' || r.id FROM db_records r JOIN db_fields f ON f.collectionid = r.collectionid
                    WHERE r.collectionid = {col};");

    // Записи коллекции удалены, очистка записала статистику пустых таблиц, страницы остались
    // (TRUNCATE false): так выглядит база после удаления большой коллекции. Автоочистка выключена,
    // чтобы статистику пересчитывал только код программы.
    private static void MakeStatisticsStale(string cs, int? col)
    {
        const string tables = "db_records, db_field_values, calendar_index, db_record_links";
        foreach (var t in tables.Split(", "))
            Exec(cs, $"ALTER TABLE {t} SET (autovacuum_enabled = false)");
        Exec(cs, col is int c ? $"DELETE FROM db_records WHERE collectionid = {c}"
                              : "DELETE FROM db_field_values; DELETE FROM db_records;");
        Exec(cs, $"VACUUM (TRUNCATE false, ANALYZE) {tables}");
    }

    private static void ForeignKeyError(string cs, string sql)
    {
        var error = Assert.Throws<PostgresException>(() => Exec(cs, sql));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, error.SqlState);
    }

    private static NpgsqlConnection Open(string cs)
    {
        var conn = new NpgsqlConnection(cs);
        conn.Open();
        return conn;
    }

    private static void Exec(string cs, string sql)
    {
        using var conn = Open(cs);
        using var cmd  = new NpgsqlCommand(sql, conn) { CommandTimeout = 120 };
        cmd.ExecuteNonQuery();
    }

    private static long Scalar(string cs, string sql)
    {
        using var conn = Open(cs);
        using var cmd  = new NpgsqlCommand(sql, conn);
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }
}
