using Microsoft.EntityFrameworkCore;
using Npgsql;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Database.Entities;
using SmartBase.Database.Repositories;
using SmartBase.Utils;

namespace SmartBase.Tests.Sections;

// Набор создается один раз вне замера. Два запуска читают те же файлы и серверные базы.
internal static partial class DesktopChecks
{
    private const string Orders = "Заказы";
    private const string Link = "Заказчик";
    private const string Marker = "sb-desktop.fixture";
    private static readonly string[] PgNames = ["sb_desktop_a", "sb_desktop_b"];

    // Даже локальное имя базы и путь могут указывать на другой файл после
    // восстановления. До монтирования проверяем каждую базу только на чтение.
    private static void RequireDesktopFixture(DatabaseRefEntity entry, string token)
    {
        using System.Data.Common.DbConnection connection = entry.IsPostgres
            ? new NpgsqlConnection(entry.ToPgInfo()!.ToConnectionString())
            : SqliteGate.NewConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                {
                    DataSource = entry.Path, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly,
                    Pooling = false,
                }.ToString());
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Value FROM db_meta WHERE Key='test.desktop.disposable'";
        if (cmd.ExecuteScalar() as string != $"{token}:{entry.Id}")
            throw new InvalidOperationException($"База {entry.Id} не принадлежит этому набору стенда");
    }

    internal static void RequireEmptyPostgres(string address)
    {
        using var conn = new NpgsqlConnection(address);
        conn.Open();
        using var check = new NpgsqlCommand("SELECT COUNT(*) FROM pg_tables WHERE schemaname NOT IN ('pg_catalog','information_schema')", conn);
        if (Convert.ToInt64(check.ExecuteScalar()) != 0) throw new InvalidOperationException("Нужна пустая база стенда");
    }

    private static void VerifyAutomatic((int Id, string Path, bool Local)[] databases, int rootId, int rows)
    {
        if (rootId <= 0 || databases.Length != 9) throw new InvalidDataException("Не подключены базы стенда");
        using var root = new AppDbContext(databases.Single(d => d.Local).Path);
        var clients = root.DbCollections.Single(c => c.Name == "Клиенты").Id;
        var first = root.DbRecords.Where(r => r.CollectionId == clients).Min(r => r.Id);
        long total = 0;
        foreach (var (id, path, local) in databases)
        {
            using var db = new AppDbContext(path);
            var field = db.DbFields.AsNoTracking().Single(f => f.Name == Link);
            var expectedDb = local ? 0 : rootId;
            var count = db.DbRecords.Count(r => r.CollectionId == field.CollectionId);
            var edges = db.DbRecordLinks.AsNoTracking().Where(e => e.FieldId == field.Id);
            // Уникальный индекс ребра исключает две одинаковые пары.
            var valid = edges.Where(e => e.TargetDbId == expectedDb && e.ToRecordId == first + e.FromRecordId % 100)
                .Join(db.DbRecords.Where(r => r.CollectionId == field.CollectionId),
                      e => e.FromRecordId, r => r.Id, (e, r) => e.Id).Count();
            if (count != rows && count != Math.Min(rows, 10000) || valid != count || edges.Count() != count)
                throw new InvalidDataException($"База {id}, совпало {valid} из {count} автоматических связей");
            total += count;
            Console.WriteLine($"auto_verified db={id} records={count} links={valid} local={local}");
        }
        if (total != 2L * rows + 7L * Math.Min(rows, 10000))
            throw new InvalidDataException($"Число проверенных заказов изменилось, получено {total}");
    }

    private static void Seed(string dir, DatabaseRegistry registry, int rows, bool postgres, bool autoLinks, string header)
    {
        if (rows is < 100 or > 10_000_000) throw new ArgumentOutOfRangeException(nameof(rows));
        var token = Guid.NewGuid().ToString("N");
        var primary = registry.GetAll().Single();
        using var root = DatabaseManager.Open(primary.Id, primary.Name, primary.Path);
        var dest = root.Constructor.AddCollection(new DbCollection { Name = "Клиенты" }).Id!.Value;
        var clients = root.Constructor.BulkAddRecords(dest, [], Enumerable.Range(1, 100)
            .Select(i => new BulkRecordRow($"Клиент {i}", [])), 100, CancellationToken.None);
        Fill(root, rows, null);
        for (var i = 1; i < 9; i++)
        {
            DatabaseRefEntity entry;
            string path;
            var pg = postgres && i >= 7;
            if (pg)
            {
                var password = Environment.GetEnvironmentVariable("SMARTBASE_BENCH_PG")
                    ?? throw new InvalidOperationException("Нужен локальный стенд PostgreSQL");
                var name = PgNames[i - 7];
                var info = new PgConnectionInfo("127.0.0.1", 5455, name, "postgres", password, "Disable");
                path = info.ToConnectionString();
                RequireEmptyPostgres(path);
                entry = registry.AddPostgres(name, info);
            }
            else
            {
                path = Path.Combine(dir, $"base{i}.db");
                entry = registry.Add($"База {i}", path);
            }
            using var mgr = DatabaseManager.Open(entry.Id, entry.Name, path, pg ? "postgres" : "sqlite");
            Fill(mgr, i == 7 ? rows : Math.Min(rows, 10000), root.Constructor);
        }
        File.WriteAllText(Path.Combine(dir, Marker), header + token);

        void Fill(DatabaseManager manager, int count, ConstructorRepository? other)
        {
            var repo = manager.Constructor;
            var target = other ?? repo;
            var id = repo.AddCollection(new DbCollection { Name = Orders }).Id!.Value;
            var field = repo.AddField(new DbField { CollectionId = id, Name = Link, FieldType = "relation" });
            var targetDb = other?.RelationBaseId ?? 0;
            using (RelationDbResolver.UseScopedResolver(key => key == targetDb ? target : null))
            {
                field.ConfigJson = new RelationConfig(dest, true, "comma", targetDb).ToConfigJson();
                repo.UpdateField(field);
            }
            var date = repo.AddField(new DbField { CollectionId = id, Name = "Дата", FieldType = "date", Position = 2000 }).Id!.Value;
            repo.SetDateFieldVisible(date, true);
            var user = repo.AddField(new DbField { CollectionId = id, Name = "Исполнитель", FieldType = "user", Position = 3000 }).Id!.Value;
            if (!repo.SetUserFieldTaskExec(user, true)) throw new InvalidOperationException("Не назначен исполнитель");
            var ctx = manager.Context;
            if (count > 10000)
            {
                ctx.DbFields.AddRange(Enumerable.Range(4, 997).Select(i => new DbFieldEntity
                {
                    CollectionId = id, Name = $"Свойство {i}", Position = 1000 * i, FieldType = "text",
                }));
                ctx.SaveChanges();
                ctx.ChangeTracker.Clear();
            }
            var code = 0;
            if (autoLinks)
                code = count > 10000
                    ? ctx.DbFields.AsNoTracking().Single(f => f.CollectionId == id && f.Name == "Свойство 4").Id
                    : repo.AddField(new DbField { CollectionId = id, Name = "Код", FieldType = "text", Position = 4000 }).Id!.Value;
            var sql = ctx.Database;
            sql.SetCommandTimeout(600);
            var start = DateTime.Today.AddHours(10);
            var end = start.AddHours(1);
            var value = new DateValue(start, end, false).ToStorage();
            var first = clients.First();
            if (clients.Last() - first != 99) throw new InvalidOperationException("Нарушен порядок клиентов");
            using var tx = sql.BeginTransaction();
            sql.ExecuteSqlInterpolated($"""
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i < {count})
                INSERT INTO db_records (CollectionId, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy, Position, AllDay, Title)
                SELECT {id}, {start.ToString("o")}, {start.ToString("o")}, 'Стенд', 'Стенд', i*10, 0, 'Заказ ' || i FROM n
                """);
            sql.ExecuteSqlInterpolated($"""
                INSERT INTO db_record_links (FieldId, FromRecordId, TargetDbId, ToRecordId, Position)
                SELECT {field.Id!.Value}, Id, {targetDb}, {first} + (Id % 100), 1000 FROM db_records WHERE CollectionId={id}
                """);
            sql.ExecuteSqlInterpolated($"""
                INSERT INTO db_field_values (RecordId, FieldId, Value)
                SELECT Id, {date}, {value} FROM db_records WHERE CollectionId={id} AND Id % 20 = 0
                """);
            sql.ExecuteSqlInterpolated($"""
                INSERT INTO calendar_index (RecordId, FieldId, CollectionId, StartIso, EndIso, AllDay)
                SELECT Id, {date}, {id}, {start.ToString("o")}, {end.ToString("o")}, 0 FROM db_records
                WHERE CollectionId={id} AND Id % 20 = 0
                """);
            sql.ExecuteSqlInterpolated($"""
                INSERT INTO record_display (CollectionId, RecordId, Visible, Level, Bg)
                SELECT {id}, Id, 1, 1, '#E3F2FD' FROM db_records WHERE CollectionId={id} AND Id % 3 = 0
                """);
            sql.ExecuteSqlInterpolated($"""
                INSERT INTO ui_row_heights (CollectionId, RecordId, Height)
                SELECT {id}, Id, 40 FROM db_records WHERE CollectionId={id} AND Id % 10 = 0
                """);
            if (autoLinks)
            {
                // Только в генераторе. При первой сверке в каждой из девяти баз
                // ровно у одного заказа отсутствует подходящая связь.
                var config = new RelationConfig(dest, true, "comma", targetDb,
                    Auto: new(code.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        RelationConfig.TitleField)).ToConfigJson();
                sql.ExecuteSqlInterpolated($"UPDATE db_fields SET ConfigJson={config} WHERE Id={field.Id!.Value}");
                sql.ExecuteSqlInterpolated($"""
                    INSERT INTO db_field_values (RecordId, FieldId, Value)
                    SELECT Id, {code}, 'Клиент ' || (1 + Id % 100) FROM db_records WHERE CollectionId={id}
                    """);
                if (sql.ExecuteSqlInterpolated($"""
                    DELETE FROM db_record_links WHERE FieldId={field.Id!.Value} AND FromRecordId =
                    (SELECT Id FROM db_records WHERE CollectionId={id} ORDER BY Position, Id LIMIT 1)
                    """) != 1) throw new InvalidDataException("Нет исходной связи");
            }
            var marker = $"{token}:{manager.DbId}";
            sql.ExecuteSqlInterpolated($"INSERT INTO db_meta (Key,Value) VALUES ('test.desktop.disposable',{marker})");
            tx.Commit();
            Console.WriteLine($"fixture db={manager.DbId} rows={count} links={count - (autoLinks ? 1 : 0)} cross={other != null} auto={autoLinks}");
        }
    }
}
