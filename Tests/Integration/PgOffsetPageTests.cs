using Microsoft.EntityFrameworkCore;
using Npgsql;
using SmartBase.Database;

namespace SmartBase.Tests.Integration;

/// <summary>
/// Прыжок скроллбаром на PostgreSQL глубже 10 тысяч строк делит смещение: позиция на глубине и
/// число строк до нее — только индексом (CollectionId, Position), порядок по Id — внутри страницы
/// (аудит 28.12.2026: прежний OFFSET читал каждую пропускаемую строку из таблицы). Ответ обязан
/// совпасть с OFFSET по (Position, Id) — и при равных Position на границе страницы, и со скрытыми
/// записями, и с ближнего края при известном числе, и за концом выборки.
/// Без стенда PostgreSQL (порт 5455) тест помечается Skipped.
/// </summary>
public sealed class PgOffsetPageTests
{
    private const int DbId = 134;

    [SkippableFact]
    public void First_and_last_page_let_the_planner_see_a_zero_offset()
    {
        using var fixture = new MultiUserTestDatabase("postgres");
        var repo = fixture.Repo;
        var collection = SampleData.AddCollection(repo, "Границы").Id!.Value;
        SampleData.AddRecords(repo, collection, 3);

        // Проверяем запрос, полученный PostgreSQL. Стоимость и время JIT
        // на маленьком стенде не соответствуют базе с миллионами записей.
        var database = fixture.Manager.Context.Database;
        database.OpenConnection();
        try
        {
            var reader = (NpgsqlConnection)database.GetDbConnection();
            using var observer = new NpgsqlConnection(fixture.Path);
            observer.Open();
            using var last = new NpgsqlCommand("SELECT query FROM pg_stat_activity WHERE pid = @reader", observer);
            last.Parameters.AddWithValue("reader", reader.ProcessID);
            string Page(int skip, int? total = null)
            {
                var rows = repo.GetRecordsPage(collection, skip, 1, total: total);
                Assert.Equal(skip < 3 ? 1 : 0, rows.Count);
                var sql = Assert.IsType<string>(last.ExecuteScalar()).ToLowerInvariant();
                Assert.Contains("db_records", sql);
                Assert.Contains("offset", sql);
                return sql;
            }

            const string hiddenOffset = @"offset\s*\(\s*select\b";
            Assert.DoesNotMatch(hiddenOffset, Page(0));
            Assert.DoesNotMatch(hiddenOffset, Page(2, 3));
            Assert.Matches(hiddenOffset, Page(1_200));
        }
        finally { database.CloseConnection(); }
    }

    [SkippableFact]
    public void Deep_offset_pages_match_the_full_order_with_ties_and_hidden_records()
    {
        Skip.IfNot(PgTestServer.IsAvailable, "Стенд PostgreSQL sb-pg (порт 5455) не поднят");
        var cs = PgTestServer.ConnectionString(PgTestServer.Database1);
        Exec(cs, "DROP SCHEMA IF EXISTS public CASCADE; CREATE SCHEMA public;");
        using var pg = DatabaseManager.Open(DbId, "pg-offset-page", cs, provider: "postgres");
        var repo = pg.Constructor;
        var col = SampleData.AddCollection(repo, "Глубокая").Id!.Value;
        var other = SampleData.AddCollection(repo, "Соседняя").Id!.Value;

        // 30 тысяч записей: позиции по три одинаковые (Id внутри тройки идут не по порядку вставки),
        // каждая седьмая скрыта; соседняя коллекция вперемешку с теми же позициями.
        Exec(cs, $@"INSERT INTO db_records (collectionid, createdat, updatedat, createdby, updatedby, position, title, allday)
                    SELECT CASE WHEN g % 11 = 0 THEN {other} ELSE {col} END, '2026-12-28', '2026-12-28', 'стенд', 'стенд',
                           (30000 - g) / 3, 'Запись ' || g, 0
                    FROM generate_series(1, 30000) AS g;
                    INSERT INTO record_display (collectionid, recordid, visible, level)
                    SELECT collectionid, id, 0, 0 FROM db_records WHERE collectionid = {col} AND id % 7 = 0;
                    ANALYZE db_records; ANALYZE record_display;");

        foreach (var hidden in new[] { false, true })
        {
            var all = Ids(cs, $@"SELECT r.id FROM db_records r WHERE r.collectionid = {col}
                                 {(hidden ? "AND NOT EXISTS (SELECT 1 FROM record_display d WHERE d.collectionid = r.collectionid AND d.recordid = r.id AND d.visible = 0)" : "")}
                                 ORDER BY r.position, r.id");
            Assert.True(all.Count > 20_000);
            var skips = new[] { 0, 1, 200, 1_200, 2_400, 9_600, 9_999, 10_000, 10_001, 10_002,
                                all.Count / 2, all.Count / 2 + 1, all.Count - 10_001, all.Count - 2_425,
                                all.Count - 26, all.Count - 25, all.Count - 1, all.Count, all.Count + 5 };
            foreach (var total in new int?[] { null, all.Count })
                foreach (var skip in skips)
                {
                    var expected = all.Skip(skip).Take(25).ToList();
                    var page = repo.GetRecordsPage(col, skip, 25, hidden, total).Select(r => r.Id!.Value).ToList();
                    Assert.True(expected.SequenceEqual(page),
                        $"skip {skip}, скрытые {hidden}, число {total?.ToString() ?? "нет"}: " +
                        $"ждали {string.Join(",", expected.Take(5))}…, пришло {string.Join(",", page.Take(5))}… ({page.Count})");
                }
        }
        // Между позициями зазоры, нули и отрицательные значения. При разных
        // позициях на границе второй проход индекса не требуется. В конце
        // у пары остается только одна строка — она уже за пределами запроса.
        Exec(cs, $"UPDATE db_records SET Position = (15000 - Id) * 10 WHERE CollectionId = {col}");
        var distinct = Ids(cs, $"SELECT Id FROM db_records WHERE CollectionId = {col} ORDER BY Position, Id");
        foreach (var skip in new[] { 10_000, distinct.Count / 2, distinct.Count - 10_001,
                   distinct.Count - 1, distinct.Count, distinct.Count + 1 })
        {
            var expected = distinct.Skip(skip).Take(1).ToArray();
            Assert.Equal(expected, repo.GetRecordsPage(col, skip, 1).Select(r => r.Id!.Value));
            Assert.Equal(expected, repo.GetRecordsPage(col, skip, 1, total: distinct.Count).Select(r => r.Id!.Value));
        }
    }

    private static void Exec(string cs, string sql)
    {
        using var conn = new NpgsqlConnection(cs);
        conn.Open();
        using var cmd = new NpgsqlCommand(sql, conn) { CommandTimeout = 120 };
        cmd.ExecuteNonQuery();
    }

    private static List<int> Ids(string cs, string sql)
    {
        using var conn = new NpgsqlConnection(cs);
        conn.Open();
        using var cmd = new NpgsqlCommand(sql, conn);
        using var rdr = cmd.ExecuteReader();
        var ids = new List<int>();
        while (rdr.Read()) ids.Add(rdr.GetInt32(0));
        return ids;
    }
}
