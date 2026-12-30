using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using SmartBase.Database;

namespace SmartBase.Tests.DbGenerator;

// Переносим только данные, которые создает WideProfile. Новая база получает собственные
// миграции, права и настройки. Маркер доступен тестам только после последнего COMMIT.
internal static class WideMirror
{
    private static readonly string[] Tables =
    [
        "db_collections", "db_fields", "db_records", "db_field_values", "db_record_links",
        "calendar_index", "calendar_day_counts", "calendar_spans"
    ];

    public static int Run(string? source, string? name)
    {
        if (!File.Exists(source) || name is not { Length: >= 9 and <= 48 } ||
            !name.StartsWith("sb_wide_", StringComparison.Ordinal) ||
            name.Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '_')))
            throw new ArgumentException("Нужны --mirror-wide ФАЙЛ и --pg sb_wide_ИМЯ новой тестовой базы.");
        var settings = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1", Port = 5455, Database = "postgres", Username = "postgres", Pooling = false,
            CommandTimeout = 7200, Password = Environment.GetEnvironmentVariable("SMARTBASE_BENCH_PG")
                ?? throw new ArgumentException("Не задан пароль локального стенда SMARTBASE_BENCH_PG.")
        };
        using var sqlite = SqliteGate.NewConnection(new SqliteConnectionStringBuilder
            { DataSource = source, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        sqlite.Open();
        using var read = sqlite.BeginTransaction(deferred: true);
        using var query = sqlite.CreateCommand();
        query.Transaction = read;
        query.CommandText = "SELECT Value FROM db_meta WHERE Key='test.wide.disposable'";
        if (query.ExecuteScalar() as string != "v1")
            throw new InvalidOperationException("Исходный файл должен быть создан с --profile wide --disposable.");

        // Если имя занято, CREATE DATABASE завершится ошибкой. Не открываем
        // и не очищаем существующие базы, в том числе после прерванной загрузки.
        using (var system = new NpgsqlConnection(settings.ConnectionString))
        {
            system.Open();
            Execute(system, $"CREATE DATABASE \"{name}\"");
        }
        settings.Database = name;
        using (var schema = new PgAppDbContext(settings.ConnectionString))
            schema.Database.Migrate();
        using var pg = new NpgsqlConnection(settings.ConnectionString);
        pg.Open();
        var indexes = new List<(string Name, string Ddl)>();
        using (var cmd = new NpgsqlCommand("""
            SELECT indexname, indexdef FROM pg_indexes i WHERE schemaname='public'
              AND tablename=ANY(@tables) AND NOT EXISTS (
                SELECT 1 FROM pg_constraint c WHERE c.conindid=to_regclass(quote_ident(i.indexname)))
            ORDER BY indexname
            """, pg))
        {
            cmd.Parameters.AddWithValue("tables", Tables);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) indexes.Add((reader.GetString(0), reader.GetString(1)));
        }
        using var tx = pg.BeginTransaction();
        // Статистику календаря переносим в готовом виде. Повторный подсчет триггерами
        // задвоил бы события. Действует только в этой транзакции новой базы стенда.
        Execute(pg, "SET LOCAL session_replication_role=replica; SET LOCAL max_parallel_maintenance_workers=0;");
        foreach (var index in indexes) Execute(pg, $"DROP INDEX \"{index.Name}\"");
        foreach (var table in Tables) Copy(query, pg, table);
        Execute(pg, "SET LOCAL session_replication_role=origin;");
        foreach (var table in new[] { "db_collections", "db_fields", "db_records", "db_record_links" })
            Execute(pg, $"SELECT setval(pg_get_serial_sequence('{table}', 'id'), MAX(id)) FROM {table}");
        foreach (var index in indexes)
        {
            var time = Stopwatch.StartNew();
            Execute(pg, index.Ddl);
            Console.WriteLine($"{index.Name} за {time.Elapsed}");
        }
        Execute(pg, "INSERT INTO db_meta (key,value) VALUES ('test.wide.disposable','v1')");
        tx.Commit();
        foreach (var table in Tables) Execute(pg, $"ANALYZE {table}");
        Console.WriteLine($"Готова одноразовая база {name}.");
        return 0;
    }

    private static void Copy(SqliteCommand source, NpgsqlConnection target, string table)
    {
        var columns = new List<(string Name, string Type)>();
        using (var meta = new NpgsqlCommand("""
            SELECT column_name, data_type FROM information_schema.columns
            WHERE table_schema='public' AND table_name=@name ORDER BY ordinal_position
            """, target))
        {
            meta.Parameters.AddWithValue("name", table);
            using var reader = meta.ExecuteReader();
            while (reader.Read()) columns.Add((reader.GetString(0), reader.GetString(1)));
        }
        // Порядок полей у двух провайдеров может различаться. Сортируем по первичному
        // ключу, чтобы его страницы не читались вразнобой после переполнения кеша.
        var names = string.Join(',', columns.Select(c => c.Name));
        var order = table switch
        {
            "db_field_values" or "calendar_index" => "recordid, fieldid",
            "calendar_day_counts" => "collectionid, startday, fieldid",
            "calendar_spans" => "collectionid, allday",
            _ => "id",
        };
        source.CommandText = $"SELECT {names} FROM {table} ORDER BY {order}";
        using var rows = source.ExecuteReader();
        var timer = Stopwatch.StartNew();
        ulong count = 0;
        using var writer = target.BeginBinaryImport($"COPY {table} ({names}) FROM STDIN (FORMAT BINARY)");
        while (rows.Read())
        {
            writer.StartRow();
            for (var i = 0; i < columns.Count; ++i)
            {
                if (rows.IsDBNull(i)) writer.WriteNull();
                else switch (columns[i].Type)
                {
                    case "integer": writer.Write(rows.GetInt32(i)); break;
                    case "bigint": writer.Write(rows.GetInt64(i)); break;
                    case "text": writer.Write(rows.GetString(i)); break;
                    default: throw new InvalidDataException($"Неизвестный тип {table}.{columns[i].Name}");
                }
            }
            if (++count % 10_000_000 == 0)
                Console.WriteLine($"{table} передано {count:N0} за {timer.Elapsed}");
        }
        if (writer.Complete() != count) throw new InvalidDataException($"Не совпало количество строк в {table}.");
        Console.WriteLine($"{table} принято {count:N0} за {timer.Elapsed}");
    }

    private static void Execute(NpgsqlConnection connection, string sql)
    {
        using var command = new NpgsqlCommand(sql, connection);
        command.ExecuteNonQuery();
    }
}
