using System.Text.Json;
using SmartBase.Database;

namespace SmartBase.Tests.Integration;

/// <summary>Открытие app.db прежней версии сохраняет реестр баз, настройки и архив обменов.</summary>
public sealed class RemovedExchangeCompatibilityTests
{
    private static readonly string[] LegacyTables =
    [
        "integration_connections", "integration_requests", "integration_scenarios",
        "integration_streams", "integration_tokens",
    ];

    [Fact]
    public void Opening_old_system_database_preserves_legacy_exchange_data_and_normal_settings()
    {
        using var folder = new TempDir();
        var appDb = folder.File("app.db");
        var dataDb = folder.File("database.db");
        var extraDb = folder.File("extra.db");
        var journal = folder.File("integrations.db");
        CreateLegacyDatabase(appDb, dataDb, extraDb);
        CreateLegacyJournal(journal);
        var tables = LegacyTables.ToDictionary(name => name, name => Snapshot(appDb, name));
        var journalBytes = File.ReadAllBytes(journal);

        try
        {
            using (var registry = DatabaseRegistry.Open(dataDb, appDb))
            {
                Assert.False(registry.IsFreshInstall);
                Assert.Equal("Основная", registry.GetAll().Single(db => db.Id == 41).Name);
                Assert.Equal(extraDb, registry.GetAll().Single(db => db.Id == 42).Path);
                var pg = registry.GetAll().Single(db => db.Id == 43);
                Assert.Equal("postgres", pg.Provider);
                Assert.Equal("pg.example.invalid", pg.PgHost);
                Assert.Equal("orders", pg.PgDatabase);
                Assert.Equal("keychain:v1:fixture-pg-secret", pg.PgPassword);
                Assert.Equal("dark", registry.Get("theme"));
                Assert.Equal("network", registry.Get("integrations.ingress.mode"));
                Assert.Equal("1", registry.Get("integrations.inbox.auto"));
                registry.Set("theme", "light");
                registry.Rename(42, "Переименованная база");
            }

            using (var reopened = DatabaseRegistry.Open(dataDb, appDb))
            {
                Assert.Equal("light", reopened.Get("theme"));
                Assert.Equal("Переименованная база", reopened.GetAll().Single(db => db.Id == 42).Name);
                Assert.Equal("network", reopened.Get("integrations.ingress.mode"));
                Assert.Equal("1", reopened.Get("integrations.inbox.auto"));
                Assert.Equal(3, reopened.GetAll().Count);
            }

            foreach (var table in LegacyTables)
                Assert.Equal(tables[table], Snapshot(appDb, table));
            Assert.Equal(journalBytes, File.ReadAllBytes(journal));
        }
        finally
        {
            TempDatabase.Cleanup(appDb);
            TempDatabase.Cleanup(journal);
        }
    }

    private static void CreateLegacyDatabase(string appDb, string dataDb, string extraDb)
    {
        using var connection = SqliteGate.NewConnection($"Data Source={appDb};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE databases (
                Id INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT NOT NULL, Path TEXT NOT NULL,
                Provider TEXT NOT NULL, IsDefault INTEGER NOT NULL, PgHost TEXT, PgPort INTEGER,
                PgDatabase TEXT, PgUser TEXT, PgPassword TEXT, PgSslMode TEXT);
            CREATE TABLE app_settings (Key TEXT PRIMARY KEY NOT NULL, Value TEXT NOT NULL);
            INSERT INTO databases (Id, Name, Path, Provider, IsDefault) VALUES
                (41, 'Основная', $data, 'sqlite', 1), (42, 'Дополнительная', $extra, 'sqlite', 0);
            INSERT INTO databases VALUES
                (43, 'Сервер', 'postgres://pg.example.invalid:5432/orders', 'postgres', 0,
                 'pg.example.invalid', 5432, 'orders', 'fixture-user', 'keychain:v1:fixture-pg-secret', 'Prefer');
            INSERT INTO app_settings VALUES ('theme', 'dark'),
                ('integrations.ingress.mode', 'network'), ('integrations.inbox.auto', '1');
            CREATE TABLE integration_connections (
                Id INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT NOT NULL, Address TEXT NOT NULL,
                Auth TEXT NOT NULL, AuthName TEXT, Secret TEXT, HeadersJson TEXT,
                TimeoutSeconds INTEGER NOT NULL, Retries INTEGER NOT NULL);
            INSERT INTO integration_connections VALUES
                (7, 'Архивное соединение', 'https://api.example.invalid', 'bearer', NULL,
                 'keychain:v1:fixture-exchange-secret', '[]', 30, 1);
            CREATE TABLE integration_requests (
                Id INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT NOT NULL, ConnectionId INTEGER NOT NULL,
                Method TEXT NOT NULL, Path TEXT NOT NULL, HeadersJson TEXT, Body TEXT,
                Paging TEXT NOT NULL, PagingField TEXT, ItemsPath TEXT, BindingJson TEXT,
                OutgoingJson TEXT, LastRunAt TEXT);
            INSERT INTO integration_requests VALUES
                (8, 'Архивный запрос', 7, 'get', '/rows', '[]', NULL, 'none', NULL, NULL,
                 '{"collectionId":11}', '{"collectionId":11}', '2026-11-01T12:00:00Z');
            CREATE TABLE integration_scenarios (
                Id INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT NOT NULL, Enabled INTEGER NOT NULL,
                Trigger TEXT NOT NULL, StepsJson TEXT, LastRunAt TEXT);
            INSERT INTO integration_scenarios VALUES
                (9, 'Архивный сценарий', 1, '{"kind":"startup"}',
                 '[{"kind":"action","extensionId":"automations"}]', '2026-11-01T12:00:00Z');
            CREATE TABLE integration_streams (
                Id INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT NOT NULL, ConnectionId INTEGER NOT NULL,
                Path TEXT NOT NULL, Protocol TEXT NOT NULL, TopicsJson TEXT, ItemsPath TEXT, KeyField TEXT);
            INSERT INTO integration_streams VALUES
                (10, 'Архивный поток', 7, '/events', 'plain', '[]', NULL, 'id');
            CREATE TABLE integration_tokens (
                Id INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT NOT NULL, DbId INTEGER NOT NULL,
                Hash TEXT NOT NULL, RobotKey TEXT NOT NULL, CreatedAt TEXT NOT NULL, UsedAt TEXT,
                Enabled INTEGER NOT NULL DEFAULT 1);
            INSERT INTO integration_tokens VALUES
                (12, 'Архивный робот', 41, 'fixture-not-a-real-hash', 'robot.12@fixture',
                 '2026-11-01T12:00:00Z', NULL, 1);
            """;
        command.Parameters.AddWithValue("$data", dataDb);
        command.Parameters.AddWithValue("$extra", extraDb);
        command.ExecuteNonQuery();
    }

    private static void CreateLegacyJournal(string path)
    {
        using var connection = SqliteGate.NewConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE runs (
                Id INTEGER PRIMARY KEY AUTOINCREMENT, At TEXT NOT NULL, Channel INTEGER NOT NULL,
                Name TEXT NOT NULL, Address TEXT NOT NULL, Ok INTEGER NOT NULL,
                Explanation TEXT NOT NULL, Rows INTEGER NOT NULL, Bytes INTEGER NOT NULL,
                Ms INTEGER NOT NULL, DbId INTEGER NOT NULL, Counts INTEGER NOT NULL,
                Direction INTEGER NOT NULL DEFAULT 0, SentBody TEXT NOT NULL DEFAULT '',
                GotBody TEXT NOT NULL DEFAULT '', Scenario TEXT NOT NULL DEFAULT '', Step TEXT NOT NULL DEFAULT '');
            INSERT INTO runs (At, Channel, Name, Address, Ok, Explanation, Rows, Bytes, Ms, DbId, Counts)
                VALUES ('2026-11-01T12:00:00Z', 0, 'Архивный обмен', 'fixture', 1, 'готово', 2, 10, 5, 41, 0);
            """;
        command.ExecuteNonQuery();
    }

    private static string Snapshot(string path, string table)
    {
        using var connection = SqliteGate.NewConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT * FROM {table} ORDER BY Id";
        using var reader = command.ExecuteReader();
        var rows = new List<object?[]>();
        while (reader.Read())
        {
            var row = new object?[reader.FieldCount];
            for (var index = 0; index < row.Length; index++)
                row[index] = reader.IsDBNull(index) ? null : reader.GetValue(index);
            rows.Add(row);
        }
        return JsonSerializer.Serialize(rows);
    }
}
