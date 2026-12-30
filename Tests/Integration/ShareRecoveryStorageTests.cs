using System.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SmartBase.Core.Importers;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Database.Repositories;

namespace SmartBase.Tests.Integration;

// Папка физически исчезает между операциями, пока менеджер и трекер остаются живы.
// Метка сети включает рабочий профиль SMB. Сбой самого драйвера здесь не моделируется.
public sealed class ShareRecoveryStorageTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("smartbase-share-").FullName;
    private string Share => Path.Combine(_root, "shared");
    private string Offline => Path.Combine(_root, "offline");
    private string FilePath => Path.Combine(Share, "data.db");

    public ShareRecoveryStorageTests()
    {
        Directory.CreateDirectory(Share);
        NetworkPath.ForceNetwork(FilePath);
    }

    [Fact]
    public void Lost_directory_refuses_reads_and_writes_then_the_same_context_recovers()
    {
        using var local = new TempDatabase();
        using var db = OpenWithRecord(1, FilePath, "сохранено");
        var connection = db.Context.Database.GetDbConnection();
        Assert.True(new SqliteConnectionStringBuilder(local.Context.Database.GetDbConnection().ConnectionString).Pooling);
        Assert.False(new SqliteConnectionStringBuilder(connection.ConnectionString).Pooling);
        Assert.Equal("сохранено", Title(db));
        Assert.Equal(ConnectionState.Closed, connection.State);
        TakeOffline();

        Assert.Throws<SqliteException>(() => Title(db));
        var failure = Assert.Throws<SqliteException>(() =>
            db.Context.Database.ExecuteSqlRaw("UPDATE db_records SET Title = 'нет связи'"));
        Assert.True(DbHealthMonitor.IsUnavailableError(failure));
        Assert.False(Directory.Exists(Share));
        Assert.NotNull(SampleData.AddCollection(local.Constructor, "работает").Id);

        // Возврат точки монтирования раньше файла не дает права создать новую базу.
        Directory.CreateDirectory(Share);
        Assert.Throws<SqliteException>(() => db.Context.Database.OpenConnection());
        Assert.Empty(Directory.EnumerateFileSystemEntries(Share));
        File.WriteAllBytes(FilePath, []);
        Assert.Throws<IOException>(() => db.Context.Database.ExecuteSqlRaw("CREATE TABLE unexpected (id INTEGER)"));
        Assert.Equal(0, new FileInfo(FilePath).Length);
        Assert.Equal(ConnectionState.Closed, connection.State);
        FileSystemQuirks.MoveFolder(Share, Path.Combine(_root, "empty"));

        FileSystemQuirks.MoveFolder(Offline, Share);
        Assert.Equal("сохранено", Title(db));
        Assert.Equal(1, db.Context.Database.ExecuteSqlRaw("UPDATE db_records SET Title = 'после возврата'"));
        AssertStored("после возврата");
    }

    // Четыре отдельных транзакции без пула. На третьей старая подготовленная
    // команда могла обратиться к предыдущему файлу и ждать собственную блокировку.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Shared_batches_reopen_for_each_insert_and_keep_values(bool import)
    {
        using var db = DatabaseManager.Open(1, "общая", FilePath);
        var repo = db.Constructor;
        var rows = Enumerable.Range(1, 4).Select(i => new ImportRow($"Запись {i}", [$"Текст {i}"])).ToList();
        int collection;
        if (import)
            collection = repo.ImportStreamedCollection("Импорт", null, new ImportSchema("Название", ["Текст"], 4, 0),
                rows, default, batchSize: 1);
        else
        {
            collection = SampleData.AddCollection(repo, "Загрузка").Id!.Value;
            var field = SampleData.AddField(repo, collection, "Текст", "text").Id!.Value;
            var ids = repo.BulkAddRecords(collection, [field], rows.Select(r => new BulkRecordRow(r.Title, r.FieldValues)),
                rows.Count, default, batchSize: 1);
            Assert.Equal(rows.Count, ids.Distinct().Count());
        }

        using var check = new AppDbContext(FilePath);
        var records = check.DbRecords.Where(r => r.CollectionId == collection).OrderBy(r => r.Position).ToList();
        Assert.Equal(rows.Select(r => r.Title), records.Select(r => r.Title));
        var values = check.DbFieldValues.ToDictionary(v => v.RecordId, v => v.Value);
        Assert.Equal(rows.Select(r => r.FieldValues[0]), records.Select(r => values[r.Id]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Shared_batches_reopen_for_each_style_update(bool cells)
    {
        using var db = DatabaseManager.Open(1, "общая", FilePath);
        var repo = db.Constructor;
        var collection = SampleData.AddCollection(repo, "Оформление").Id!.Value;
        var ids = Enumerable.Range(1, 4).Select(i => SampleData.AddRecord(repo, collection, $"Строка {i}").Id!.Value).ToList();
        const string color = "#FF3B30";
        if (cells)
            repo.BulkSetCellStyle(collection, ids.Select(id => (id, "__title__")).ToList(),
                StyleAspect.Background, color, default, batchSize: 1);
        else
            repo.BulkSetRowStyle(collection, ids, StyleAspect.Background, color, default, batchSize: 1);

        using var check = new AppDbContext(FilePath);
        var saved = cells
            ? check.CellStyles.Where(c => c.Key == "__title__" && c.Bg == color).Select(c => c.RecordId)
            : check.RecordDisplay.Where(r => r.Bg == color).Select(r => r.RecordId);
        Assert.Equal(ids, saved.OrderBy(id => id).ToList());
        if (!cells) Assert.Single(check.RecordDisplay.Select(r => r.BgAt).Distinct());
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lost_folder_between_update_and_commit_preserves_the_confirmed_value(bool useAsync)
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows не позволяет переместить папку с открытым SQLite-файлом");
        int number;
        using (var seed = OpenWithRecord(1, FilePath, "подтверждено"))
            number = seed.Constructor.MountedBaseId;

        Exception? commitError = null;
        var acknowledged = false;
        var cleanupError = await Record.ExceptionAsync(async () =>
        {
            using var db = new AppDbContext(FilePath) { ExpectedBaseId = number };
            await using var tx = await db.Database.BeginTransactionAsync();
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync("UPDATE db_records SET Title='в процессе'"));
            Assert.True(File.Exists(FilePath + "-journal"));
            TakeOffline();
            // Если COMMIT завершился с ошибкой, Dispose тоже может бросить при
            // откате уже снятой транзакции. Сохраняем исходную причину отдельно.
            commitError = await Record.ExceptionAsync(async () =>
            {
                if (useAsync) await tx.CommitAsync();
                else tx.Commit();
            });
            acknowledged = commitError is null;
        });

        // Включая освобождение транзакции и подключения, путь оставался недоступен.
        Assert.False(Directory.Exists(Share));
        if (commitError is not null)
            Assert.True(DbHealthMonitor.IsUnavailableError(commitError), commitError.ToString());
        else
        {
            Assert.Null(cleanupError);
            Assert.True(acknowledged);
        }
        FileSystemQuirks.MoveFolder(Offline, Share);
        AssertStored(acknowledged ? "в процессе" : "подтверждено");
        using var returned = DatabaseManager.OpenRegisteredSqlite(1, "общая", FilePath, number, null);
        Assert.Equal(1, returned.Context.Database.ExecuteSqlRaw("UPDATE db_records SET Title='снова доступно'"));
        AssertStored("снова доступно");
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Swapping_two_live_directories_preserves_the_other_journal_and_both_databases(bool commit)
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows не позволяет переместить папку с открытым SQLite-файлом");
        var other = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;
        var otherPath = Path.Combine(other, "data.db");
        NetworkPath.ForceNetwork(otherPath);
        try
        {
            int first, second;
            using (var a = OpenWithRecord(1, FilePath, "исходная")) first = a.Constructor.MountedBaseId;
            using (var b = OpenWithRecord(2, otherPath, "другая")) second = b.Constructor.MountedBaseId;

            using (var a = new AppDbContext(FilePath) { ExpectedBaseId = first })
            using (var b = new AppDbContext(otherPath) { ExpectedBaseId = second })
            using (var txA = a.Database.BeginTransaction())
            using (var txB = b.Database.BeginTransaction())
            {
                a.Database.ExecuteSqlRaw("UPDATE db_records SET Title='новая'");
                b.Database.ExecuteSqlRaw("UPDATE db_records SET Title='из другой базы'");
                var journal = File.ReadAllBytes(otherPath + "-journal");
                Assert.NotEmpty(journal);
                TakeOffline();
                FileSystemQuirks.MoveFolder(other, Share);
                try
                {
                    if (commit) txA.Commit();
                    else txA.Rollback();
                    Assert.True(File.Exists(FilePath + "-journal"));
                    Assert.Equal(journal, File.ReadAllBytes(FilePath + "-journal"));
                }
                finally
                {
                    FileSystemQuirks.MoveFolder(Share, other);
                    FileSystemQuirks.MoveFolder(Offline, Share);
                }
                txB.Commit();
            }
            AssertStored(commit ? "новая" : "исходная");
            AssertStored("из другой базы", otherPath);
        }
        finally { NetworkPath.Forget(otherPath); }
    }

    [Fact]
    public void Swapped_directory_rejects_each_open_before_the_monitor_runs()
    {
        using var db = OpenWithRecord(1, FilePath, "исходная");
        var other = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;
        var otherPath = Path.Combine(other, "data.db");
        NetworkPath.ForceNetwork(otherPath);
        try
        {
            using (var replacement = OpenWithRecord(2, otherPath, "чужая"))
                Assert.NotEqual(db.Constructor.MountedBaseId, replacement.Constructor.MountedBaseId);
            var before = File.ReadAllBytes(otherPath);
            TakeOffline();
            FileSystemQuirks.MoveFolder(other, Share);
            var conn = db.Context.Database.GetDbConnection();
            var error = Assert.Throws<IOException>(() => conn.Open());
            Assert.True(DbHealthMonitor.IsUnavailableError(error));
            Assert.Equal(ConnectionState.Closed, conn.State);
            Assert.Throws<IOException>(() => db.Context.Database.ExecuteSqlRaw("DELETE FROM db_records"));
            Assert.Equal(ConnectionState.Closed, conn.State);
            Assert.Equal(before, File.ReadAllBytes(FilePath));
            AssertStored("чужая");
            FileSystemQuirks.MoveFolder(Share, other);
            FileSystemQuirks.MoveFolder(Offline, Share);
            Assert.Equal("исходная", Title(db));
            AssertStored("исходная");
        }
        finally { NetworkPath.Forget(otherPath); }
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("delete")]
    [InlineData("from")]
    [InlineData("to")]
    public void Collection_job_rechecks_shared_file_before_a_queued_operation(string operation)
    {
        using var db = OpenWithRecord(1, FilePath, "исходная");
        using var local = new TempDatabase(3, "вторая");
        var remote = db.Constructor;
        var col = db.Context.DbRecords.Select(r => r.CollectionId).Single();
        var src = SampleData.AddCollection(local.Constructor).Id!.Value;
        SampleData.AddRecord(local.Constructor, src, "местная");
        var other = Directory.CreateDirectory(Path.Combine(_root, "replacement")).FullName;
        var otherPath = Path.Combine(other, "data.db");
        NetworkPath.ForceNetwork(otherPath);
        try
        {
            using (var next = OpenWithRecord(2, otherPath, "чужая"))
            {
                Assert.NotEqual(remote.MountedBaseId, next.Constructor.MountedBaseId);
                Assert.Equal(col, next.Context.DbRecords.Select(r => r.CollectionId).Single());
                next.WaitMaintenance();
            }
            db.WaitMaintenance();
            var before = File.ReadAllBytes(otherPath);
            TakeOffline();
            FileSystemQuirks.MoveFolder(other, Share);
            void Start()
            {
                switch (operation)
                {
                    case "duplicate": remote.DuplicateCollectionIsolated(col); break;
                    case "delete": remote.MarkCollectionForDelete(col); break;
                    case "from":
                        local.Constructor.MoveCollectionIsolated(FilePath, col, null,
                            sourceDbId: remote.MountedBaseId, targetDbId: local.Constructor.MountedBaseId);
                        break;
                    case "to":
                        remote.MoveCollectionIsolated(local.Path, src, null,
                            sourceDbId: local.Constructor.MountedBaseId, targetDbId: remote.MountedBaseId);
                        break;
                }
            }
            Assert.Throws<IOException>(Start);
            Assert.Equal(before, File.ReadAllBytes(FilePath));
            Assert.Equal("местная", Title(local.Manager));
            AssertStored("чужая");
            FileSystemQuirks.MoveFolder(Share, other);
            FileSystemQuirks.MoveFolder(Offline, Share);
            Assert.Equal("исходная", Title(db));
            Assert.True(remote.DuplicateCollectionIsolated(col) > 0);
            Assert.Equal(2, db.Context.DbRecords.Count());
        }
        finally { NetworkPath.Forget(otherPath); }
    }

    private static DatabaseManager OpenWithRecord(int id, string path, string title)
    {
        var db = DatabaseManager.Open(id, "общая", path);
        try
        {
            var collection = SampleData.AddCollection(db.Constructor, "коллекция").Id!.Value;
            SampleData.AddRecord(db.Constructor, collection, title);
            Assert.True(db.Constructor.MountedBaseId > 0);
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private static string Title(DatabaseManager db) =>
        db.Context.DbRecords.AsNoTracking().Select(r => r.Title).Single();

    private void TakeOffline()
    {
        // На Windows стартовая фоновая уборка может еще держать файл.
        for (var i = 0; ; i++)
        {
            try { FileSystemQuirks.MoveFolder(Share, Offline); return; }
            catch (IOException) when (OperatingSystem.IsWindows() && i < 100) { Thread.Sleep(50); }
        }
    }

    private void AssertStored(string title, string? path = null)
    {
        using var ctx = new AppDbContext(path ?? FilePath);
        ctx.Database.OpenConnection();
        Assert.Equal(title, ctx.DbRecords.AsNoTracking().Select(r => r.Title).Single());
        using var cmd = ctx.Database.GetDbConnection().CreateCommand();
        cmd.CommandText = "PRAGMA integrity_check";
        Assert.Equal("ok", cmd.ExecuteScalar());
        cmd.CommandText = "PRAGMA foreign_key_check";
        Assert.Null(cmd.ExecuteScalar());
    }

    public void Dispose()
    {
        NetworkPath.Forget(FilePath);
        Directory.Delete(_root, recursive: true);
    }
}
