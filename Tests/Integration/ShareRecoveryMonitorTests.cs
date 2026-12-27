using Microsoft.Data.Sqlite;
using SmartBase.Database;

namespace SmartBase.Tests.Integration;

public sealed class ShareRecoveryMonitorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sb-monitor-").FullName;
    private string Folder => Path.Combine(_root, "общая");
    private string Shared => Path.Combine(Folder, "таблица.db");
    private string Local => Path.Combine(_root, "local.db");
    private string App => Path.Combine(_root, "app.db");

    public ShareRecoveryMonitorTests()
    {
        Directory.CreateDirectory(Folder);
        NetworkPath.ForceNetwork(Shared);
        NetworkPath.ForceServerRoot(Shared, Folder);
    }

    [Fact]
    public async Task Folder_returns_before_window_detaches_then_original_returns_after_a_replacement()
    {
        using var registry = DatabaseRegistry.Open(Local, App);
        using var ws = Workspace.Attach(registry, DatabaseManager.Open(1, "главная", Local));
        using var queue = new MountQueue(ws);
        using var health = new DbHealthMonitor(ws, queue);
        var entry = registry.Add("общая", Shared);
        DatabaseManager.CreateSqliteFile(Shared);
        var db = Assert.IsType<DatabaseManager>(ws.Mount(entry));
        var number = db.Constructor.MountedBaseId;
        var cid = SampleData.AddCollection(db.Constructor).Id!.Value;
        var rid = SampleData.AddRecord(db.Constructor, cid, "подтверждено").Id!.Value;
        var fid = SampleData.AddField(db.Constructor, cid, "текст").Id!.Value;
        db.Constructor.SetFieldValue(rid, fid, "перед отключением");
        AppDbContext.ResetPool(Shared);

        var lost = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var restored = new TaskCompletionSource<DatabaseManager?>(TaskCreationOptions.RunContinuationsAsynchronously);
        health.DatabaseLost += (id, reason) => { if (id == entry.Id) lost.TrySetResult(reason); };
        queue.Completed += (id, manager) => { if (id == entry.Id) restored.TrySetResult(manager); };
        var absent = Path.Combine(_root, "отключена");
        // На Windows при открытии базы может еще идти служебная очистка.
        for (var i = 0; ; i++)
        {
            try { FileSystemQuirks.MoveFolder(Folder, absent); break; }
            catch (IOException) when (OperatingSystem.IsWindows() && i < 100) { await Task.Delay(50); }
        }
        // SQLite запрещает новую запись через дескриптор перемещенного файла.
        var moved = new SqliteException("database moved", 8, SQLitePCL.raw.SQLITE_READONLY_DBMOVED);
        Assert.True(DbHealthMonitor.IsUnavailableError(moved));
        Assert.False(DbHealthMonitor.IsUnavailableError(new SqliteException("read only", 8)));
        health.ReportFailure(entry.Id, moved);
        Assert.Equal("файл не найден", await lost.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(Directory.Exists(Folder));
        Assert.NotNull(SampleData.AddCollection(ws.Default.Constructor, "другая база").Id);

        // Сеть вернулась раньше, чем очередь сообщений окна дошла до DatabaseLost.
        // Пропуск Enqueue для еще смонтированной базы не должен выключить повторы.
        FileSystemQuirks.MoveFolder(absent, Folder);
        await health.RetryDueAsync(DateTime.UtcNow.AddMinutes(2));
        Assert.Same(db, ws.Get(entry.Id));
        ws.Unmount(entry.Id);
        queue.MarkFailed(entry.Id, entry.Name, "нет сети");
        FileSystemQuirks.MoveFolder(Folder, absent);
        await health.RetryDueAsync(DateTime.UtcNow.AddMinutes(2));
        Assert.False(Directory.Exists(Folder));
        Assert.Contains("файл не найден", queue.StatusOf(entry.Id)?.Text);

        // По тому же пути лежит полноценная, но чужая база. До очереди подключения
        // дело не должно дойти. Повтор остается за прежней базой.
        Directory.CreateDirectory(Folder);
        using (var other = DatabaseManager.Open(99, "другая", Shared))
            Assert.NotEqual(number, other.Constructor.MountedBaseId);
        var before = File.ReadAllBytes(Shared);
        await health.RetryDueAsync(DateTime.UtcNow.AddMinutes(2));
        Assert.Contains("по этому пути другая база", queue.StatusOf(entry.Id)?.Text);
        Assert.False(restored.Task.IsCompleted);
        Assert.Null(ws.Get(entry.Id));
        Assert.Equal(before, File.ReadAllBytes(Shared));
        FileSystemQuirks.MoveFolder(Folder, Path.Combine(_root, "замена"));
        FileSystemQuirks.MoveFolder(absent, Folder);
        await health.RetryDueAsync(DateTime.UtcNow.AddMinutes(2));
        var returned = Assert.IsType<DatabaseManager>(await restored.Task.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(number, returned.Constructor.MountedBaseId);
        Assert.Equal("подтверждено", returned.Constructor.GetRecord(rid)!.Title);
        Assert.Equal("перед отключением", returned.Constructor.GetFieldValues(rid)[fid]);
        returned.Constructor.SetFieldValue(rid, fid, "после возврата");
        ws.Unmount(entry.Id);
        Assert.Equal("после возврата", ws.Mount(entry)!.Constructor.GetFieldValues(rid)[fid]);
    }

    [Fact]
    public async Task Recovery_probe_allows_sqlite_to_roll_back_an_interrupted_write_on_mount()
    {
        var source = Path.Combine(_root, "источник.db");
        NetworkPath.ForceNetwork(source);
        int rid;
        using (var db = DatabaseManager.Open(9, "источник", source))
        {
            var cid = SampleData.AddCollection(db.Constructor).Id!.Value;
            rid = SampleData.AddRecord(db.Constructor, cid, "до обрыва").Id!.Value;
        }

        // Вытесняем измененные страницы на диск до COMMIT и снимаем неизменяемую
        // пару файл + журнал при остановленном писателе. Обычный Dispose откатил
        // бы транзакцию и удалил журнал, скрыв проблему пробы в режиме ReadOnly.
        using (var writer = SqliteGate.NewConnection($"Data Source={source};Pooling=False;Mode=ReadWrite"))
        {
            writer.Open();
            using var cmd = writer.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode=DELETE;
                PRAGMA synchronous=FULL;
                PRAGMA cache_size=5;
                PRAGMA cache_spill=ON;
                CREATE TABLE pressure (value BLOB);
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<64)
                    INSERT INTO pressure SELECT zeroblob(4096) FROM n;
                BEGIN IMMEDIATE;
                UPDATE db_records SET Title='прервано' WHERE Id=$id;
                UPDATE pressure SET value=randomblob(4096);
                """;
            cmd.Parameters.AddWithValue("$id", rid);
            cmd.ExecuteNonQuery();
            FileSystemQuirks.CopyLockedFile(source, Shared);
            FileSystemQuirks.CopyLockedFile(source + "-journal", Shared + "-journal");
            cmd.CommandText = "ROLLBACK";
            cmd.ExecuteNonQuery();
        }

        using (var check = SqliteGate.NewConnection($"Data Source={Shared};Pooling=False;Mode=ReadOnly"))
        {
            var ex = Assert.Throws<SqliteException>(() =>
            {
                check.Open();
                using var read = check.CreateCommand();
                read.CommandText = "SELECT count(*) FROM db_records";
                read.ExecuteScalar();
            });
            Assert.Equal(776, ex.SqliteExtendedErrorCode); // SQLITE_READONLY_ROLLBACK
        }
        using var registry = DatabaseRegistry.Open(Local, App);
        using var ws = Workspace.Attach(registry, DatabaseManager.Open(1, "главная", Local));
        using var queue = new MountQueue(ws);
        var entry = registry.Add("общая", Shared);
        var completed = new TaskCompletionSource<DatabaseManager?>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Completed += (_, db) => completed.TrySetResult(db);
        queue.Enqueue(entry);
        var mounted = Assert.IsType<DatabaseManager>(await completed.Task.WaitAsync(TimeSpan.FromSeconds(20)));
        // После отката штатная запись может оставить пустой журнал TRUNCATE.
        var journal = new FileInfo(Shared + "-journal");
        Assert.True(!journal.Exists || journal.Length == 0);
        Assert.Equal("до обрыва", mounted.Constructor.GetRecord(rid)!.Title);
        using var verify = SqliteGate.NewConnection($"Data Source={Shared};Pooling=False;Mode=ReadOnly");
        verify.Open();
        using var query = verify.CreateCommand();
        query.CommandText = "PRAGMA integrity_check";
        Assert.Equal("ok", query.ExecuteScalar());
        query.CommandText = "SELECT COUNT(*) FROM pressure WHERE value = zeroblob(4096)";
        Assert.Equal(64L, query.ExecuteScalar());
    }

    public void Dispose()
    {
        NetworkPath.Forget(Shared);
        NetworkPath.Forget(Path.Combine(_root, "источник.db"));
        SqliteGate.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }
}
