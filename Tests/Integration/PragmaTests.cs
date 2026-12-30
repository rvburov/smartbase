using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using SmartBase.Database;

namespace SmartBase.Tests.Integration;

/// <summary>
/// Профиль прагм локальной SQLite-БД (перенос Tests/MultiUserHarness --check-pragmas):
/// журнал WAL (персистится в файле) и настроенные на подключение busy_timeout / synchronous /
/// mmap_size. Соединение держим открытым — иначе прагмы уровня подключения сбросятся.
/// </summary>
public sealed class PragmaTests
{
    [Fact]
    public void Isolated_bulk_caches_are_released_on_close_and_the_regular_pool_stays_enabled()
    {
        using var db = new TempDatabase();
        using var ctx = new AppDbContext(db.Path);
        ctx.ApplyBulkPerformancePragmas();
        var conn = ctx.Database.GetDbConnection();
        Assert.False(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(conn.ConnectionString).Pooling);
        ctx.Database.OpenConnection();
        Assert.Equal("1", Scalar(conn, "PRAGMA foreign_keys;"));
        using var normal = new AppDbContext(db.Path);
        normal.ApplyPerformancePragmas();
        Assert.True(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(normal.Database.GetDbConnection().ConnectionString).Pooling);
    }

    [Fact]
    public void Local_sqlite_uses_wal_and_tuned_connection_pragmas()
    {
        using var db = new TempDatabase();               // локальный temp-путь → WAL, локальный профиль
        using var ctx = new AppDbContext(db.Path);
        var conn = ctx.Database.GetDbConnection();
        conn.Open();                                     // держим открытым
        ctx.ApplyPerformancePragmas();

        Assert.Equal("wal", Scalar(conn, "PRAGMA journal_mode;"));
        Assert.Equal("10000", Scalar(conn, "PRAGMA busy_timeout;"));
        Assert.Equal("1", Scalar(conn, "PRAGMA synchronous;"));   // NORMAL
        Assert.True(long.Parse(Scalar(conn, "PRAGMA mmap_size;")) > 0);
        // Предел -wal после чекпоинта: без него журнал локальной базы после свода/импорта
        // оставался сотнями мегабайт (см. AppDbContext.WalSizeLimitBytes).
        Assert.Equal(AppDbContext.WalSizeLimitBytes.ToString(), Scalar(conn, "PRAGMA journal_size_limit;"));
    }

    [Fact]
    public void Shared_sqlite_has_no_wal_size_limit_and_full_sync()
    {
        var path = TempDatabase.NewTempPath();
        try
        {
            NetworkPath.ForceNetwork(path);
            using var m   = DatabaseManager.Open(2, "shared", path);
            using var ctx = new AppDbContext(path);
            var conn = ctx.Database.GetDbConnection();
            conn.Open();
            ctx.ApplyPerformancePragmas();

            Assert.Equal("delete", Scalar(conn, "PRAGMA journal_mode;"));
            Assert.Equal("15000",  Scalar(conn, "PRAGMA busy_timeout;"));
            Assert.Equal("2",      Scalar(conn, "PRAGMA synchronous;"));   // FULL
            Assert.Equal("-1",     Scalar(conn, "PRAGMA journal_size_limit;"));   // журнал DELETE — лимит не ставим
        }
        finally
        {
            TempDatabase.Cleanup(path);
        }
    }

    [Fact]
    public void Reusing_a_wal_tail_does_not_wait_for_another_writer_or_displace_a_reader()
    {
        var path = TempDatabase.NewTempPath();
        try
        {
            File.Create(path).Dispose();
            using var ctx = new AppDbContext(path);
            ctx.ApplyBulkPerformancePragmas();
            ctx.Database.OpenConnection();
            var conn = ctx.Database.GetDbConnection();
            Assert.Equal("wal", Scalar(conn, "PRAGMA journal_mode=WAL;"));
            ctx.Database.ExecuteSqlRaw("CREATE TABLE sample (id INTEGER PRIMARY KEY, value BLOB);");
            Assert.Equal("0", Scalar(conn, "PRAGMA wal_checkpoint(TRUNCATE);"));
            ctx.Database.ExecuteSqlRaw("INSERT INTO sample VALUES (1, 'one');");

            using var peer = new AppDbContext(path);
            peer.ApplyPerformancePragmas();
            peer.Database.OpenConnection();
            var other = peer.Database.GetDbConnection();
            using var read = other.CreateCommand();
            read.CommandText = "SELECT id FROM sample ORDER BY id;";
            using (var rows = read.ExecuteReader())
            {
                Assert.True(rows.Read());
                ctx.Database.ExecuteSqlRaw("INSERT INTO sample VALUES (2, 'two');");
                Assert.False(WalCheckpointer.TryRestartSmallTail(path));
                Assert.Equal(1, rows.GetInt32(0));
                Assert.False(rows.Read());
            }

            // Удерживаем независимую запись. Ее результат остается в руках клиента.
            using (var tx = peer.Database.BeginTransaction())
            {
                peer.Database.ExecuteSqlRaw("INSERT INTO sample VALUES (3, 'three');");
                Assert.False(WalCheckpointer.TryRestartSmallTail(path));
                tx.Commit();
            }
            Assert.True(WalCheckpointer.TryRestartSmallTail(path));
            Assert.Equal("10000", Scalar(conn, "PRAGMA busy_timeout;"));
            Assert.Equal("10000", Scalar(other, "PRAGMA busy_timeout;"));
            Assert.Equal("3", Scalar(conn, "SELECT COUNT(*) FROM sample;"));
            ctx.Database.ExecuteSqlRaw("INSERT INTO sample VALUES (4, 'four');");
            using (var query = conn.CreateCommand())
            {
                query.CommandText = "PRAGMA wal_checkpoint(NOOP);";
                using var state = query.ExecuteReader();
                Assert.True(state.Read());
                Assert.Equal(1L, state.GetInt64(1)); // запись началась с первой страницы
            }
            ctx.Database.ExecuteSqlRaw("INSERT INTO sample VALUES (5, zeroblob(2097152));");
            Assert.False(WalCheckpointer.TryRestartSmallTail(path));
            Assert.Equal("5", Scalar(other, "SELECT COUNT(*) FROM sample;"));
            Assert.Equal("ok", Scalar(conn, "PRAGMA integrity_check;"));
        }
        finally { TempDatabase.Cleanup(path); }
    }

    private static string Scalar(DbConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar()?.ToString() ?? "";
    }
}
