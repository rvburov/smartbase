using Microsoft.Data.Sqlite;
using SmartBase.Database;
using SmartBase.Database.Repositories;
using static SmartBase.Database.Repositories.ConstructorRepository;

namespace SmartBase.Tests.Integration;

/// <summary>
/// Удаление в фоне (ConstructorRepository.BackgroundDelete): отметка сразу скрывает коллекцию или
/// ветку группы из списков — в этом подключении, у соседа и после перезапуска, — данные удаляются
/// вторым шагом, а прерванное удаление доделывает уборка при монтировании. Перенос между базами
/// отдает отметку исходника вызывающему: исходник скрыт сразу, удаляется в фоне.
/// </summary>
public sealed class BackgroundDeleteTests
{
    [Fact]
    public void Marked_collection_vanishes_at_once_and_is_deleted_in_background()
    {
        using var db = new TempDatabase();
        var (col, _) = Seed(db.Constructor, "Удаляемая", records: 30);
        var (keep, _) = Seed(db.Constructor, "Остается", records: 3);

        var mark = db.Constructor.MarkCollectionForDelete(col);
        Assert.DoesNotContain(db.Constructor.GetAllCollections(), c => c.Id == col);
        Assert.DoesNotContain(db.Constructor.GetCollectionsByGroup(null), c => c.Id == col);
        using (var neighbour = DatabaseManager.Open(2, "сосед", db.Path))
            Assert.DoesNotContain(neighbour.Constructor.GetAllCollections(), c => c.Id == col);
        Assert.Equal("30", Scalar(db.Path, $"SELECT COUNT(*) FROM db_records WHERE CollectionId = {col}"));

        db.Constructor.DeleteMarked(mark);

        Assert.Equal("0", Scalar(db.Path, $"SELECT COUNT(*) FROM db_records WHERE CollectionId = {col}"));
        Assert.Equal("0", Scalar(db.Path, $"SELECT COUNT(*) FROM db_collections WHERE Id = {col}"));
        Assert.Equal("0", Scalar(db.Path, $"SELECT COUNT(*) FROM db_field_values v WHERE NOT EXISTS (SELECT 1 FROM db_records r WHERE r.Id = v.RecordId)"));
        Assert.Equal("0", Scalar(db.Path, $"SELECT COUNT(*) FROM db_meta WHERE Key LIKE '{PendingPrefix}%'"));
        Assert.Equal(3, db.Constructor.CountRecords(keep));
        Assert.Contains(db.Constructor.GetAllCollections(), c => c.Id == keep);
    }

    [Fact]
    public void Marked_group_hides_its_whole_branch()
    {
        using var db = new TempDatabase();
        var root  = db.Constructor.AddGroup(new() { Name = "Ветка" }).Id!.Value;
        var inner = db.Constructor.AddGroup(new() { Name = "Внутри", ParentId = root }).Id!.Value;
        var other = db.Constructor.AddGroup(new() { Name = "Соседняя" }).Id!.Value;
        var (inRoot, _)  = Seed(db.Constructor, "В ветке", records: 4, group: root);
        var (inInner, _) = Seed(db.Constructor, "Глубже", records: 4, group: inner);
        var (aside, _)   = Seed(db.Constructor, "Рядом", records: 4, group: other);

        var mark = db.Constructor.MarkGroupForDelete(root);
        var groups = db.Constructor.GetAllGroups().Select(g => g.Id!.Value).ToList();
        var cols   = db.Constructor.GetAllCollections().Select(c => c.Id!.Value).ToList();
        Assert.Equal([other], groups);
        Assert.Equal([aside], cols);
        Assert.Empty(db.Constructor.GetCollectionsByGroup(inner));

        db.Constructor.DeleteMarked(mark, gentle: false);
        Assert.Equal("0", Scalar(db.Path, $"SELECT COUNT(*) FROM db_groups WHERE Id IN ({root}, {inner})"));
        Assert.Equal("0", Scalar(db.Path, $"SELECT COUNT(*) FROM db_collections WHERE Id IN ({inRoot}, {inInner})"));
        Assert.Equal(4, db.Constructor.CountRecords(aside));
    }

    [Fact]
    public void Unmarked_collection_is_visible_again()
    {
        using var db = new TempDatabase();
        var (col, _) = Seed(db.Constructor, "Передумали", records: 2);
        var mark = db.Constructor.MarkCollectionForDelete(col);
        db.Constructor.UnmarkForDelete(mark);
        Assert.Contains(db.Constructor.GetAllCollections(), c => c.Id == col);
        Assert.Equal(2, db.Constructor.CountRecords(col));
    }

    // Удаление сорвалось на середине: отметка остается, коллекция скрыта (половину не показываем),
    // а следующее монтирование базы доудаляет остаток.
    [Fact]
    public void Interrupted_delete_stays_hidden_and_is_finished_on_mount()
    {
        var path = TempDatabase.NewTempPath();
        try
        {
            int col;
            using (var m = DatabaseManager.Open(1, "фон", path))
            {
                (col, _) = Seed(m.Constructor, "Большая", records: 12_000);
                using (var c = Open(path))
                    Exec(c, $@"CREATE TRIGGER test_boom BEFORE DELETE ON db_records
                               WHEN (SELECT COUNT(*) FROM db_records WHERE CollectionId = {col}) <= 6000
                               BEGIN SELECT RAISE(ABORT, 'test boom'); END;");
                var mark = m.Constructor.MarkCollectionForDelete(col);
                // Бережный темп начинает с пакета 5000: первый пакет проходит, второй срывается.
                var error = Assert.Throws<DeleteIncompleteException>(() => m.Constructor.DeleteMarked(mark, gentle: true));
                Assert.Contains("test boom", error.InnerException!.Message);
                Assert.DoesNotContain(m.Constructor.GetAllCollections(), c => c.Id == col);
                var left = long.Parse(Scalar(path, $"SELECT COUNT(*) FROM db_records WHERE CollectionId = {col}"));
                Assert.InRange(left, 1, 11_999);
                using (var c = Open(path)) Exec(c, "DROP TRIGGER test_boom;");
            }
            AppDbContext.ResetPool(path);

            using (var m = DatabaseManager.Open(1, "фон", path))
                Assert.DoesNotContain(m.Constructor.GetAllCollections(), c => c.Id == col);
            Assert.Equal("0", Scalar(path, $"SELECT COUNT(*) FROM db_records WHERE CollectionId = {col}"));
            Assert.Equal("0", Scalar(path, $"SELECT COUNT(*) FROM db_collections WHERE Id = {col}"));
            Assert.Equal("0", Scalar(path, $"SELECT COUNT(*) FROM db_meta WHERE Key LIKE '{PendingPrefix}%'"));
        }
        finally { TempDatabase.Cleanup(path); }
    }

    // Выход из программы посреди удаления: процесса владельца нет, отметка старше запаса —
    // уборка при монтировании доудаляет; до нее коллекция скрыта.
    [Fact]
    public void Delete_of_a_dead_process_is_finished_on_mount()
    {
        var path = TempDatabase.NewTempPath();
        try
        {
            int col;
            using (var m = DatabaseManager.Open(1, "фон", path))
            {
                (col, _) = Seed(m.Constructor, "Брошенная", records: 5);
                var beat = DateTime.UtcNow - PendingDeadOwnerGrace - TimeSpan.FromMinutes(1);
                var value = SerializePending(new PendingValue(1, PendingKind.MovedCollection, col, Environment.MachineName,
                    SmartBase.Utils.CurrentUser.OwnKey, DeadPid(), "2026-01-01T00:00:00.0000000Z",
                    beat.ToString("o"), beat.ToString("o"), 3));
                using var c = Open(path);
                using var cmd = c.CreateCommand();
                cmd.CommandText = "INSERT INTO db_meta(Key, Value) VALUES ($k, $v)";
                cmd.Parameters.AddWithValue("$k", $"{PendingPrefix}{PendingKind.MovedCollection}.{Guid.NewGuid():N}");
                cmd.Parameters.AddWithValue("$v", value);
                cmd.ExecuteNonQuery();
                Assert.DoesNotContain(m.Constructor.GetAllCollections(), x => x.Id == col);
            }
            AppDbContext.ResetPool(path);

            using (DatabaseManager.Open(1, "фон", path)) { }
            Assert.Equal("0", Scalar(path, $"SELECT COUNT(*) FROM db_collections WHERE Id = {col}"));
            Assert.Equal("0", Scalar(path, $"SELECT COUNT(*) FROM db_meta WHERE Key LIKE '{PendingPrefix}%'"));
        }
        finally { TempDatabase.Cleanup(path); }
    }

    // Удаление в фоне отмечает цель тем же видом маркера, что и исходник переноса: уборка прежних
    // версий незнакомый вид приняла бы за коллекцию, и маркер группы N удалил бы коллекцию N.
    [Fact]
    public void Background_delete_uses_marker_kind_known_to_older_versions()
    {
        using var db = new TempDatabase();
        var group = db.Constructor.AddGroup(new() { Name = "Ветка" }).Id!.Value;
        var (col, _) = Seed(db.Constructor, "Одна", records: 2);
        db.Constructor.MarkGroupForDelete(group);
        db.Constructor.MarkCollectionForDelete(col);
        var kinds = Column(db.Path, $"SELECT Value FROM db_meta WHERE Key LIKE '{PendingPrefix}%'")
            .Select(v => System.Text.Json.JsonDocument.Parse(v).RootElement.GetProperty("kind").GetString())
            .Order().ToList();
        Assert.Equal([PendingKind.MovedCollection, PendingKind.MovedGroup], kinds);
        Assert.Equal(2, Column(db.Path, $"SELECT Key FROM db_meta WHERE Key LIKE '{PendingPrefix}moved.%'").Count);
    }

    // Перенос отдает отметку исходника: после переноса исходник уже не виден, данные на месте до
    // DeleteMarked; копия в базе назначения полная.
    [Fact]
    public void Move_hands_over_source_deletion()
    {
        using var src = new TempDatabase(dbId: 1, name: "src");
        using var tgt = new TempDatabase(dbId: 2, name: "tgt");
        var (col, _) = Seed(src.Constructor, "Переезд", records: 25);

        DeleteMark? mark = null;
        var moved = tgt.Constructor.MoveCollectionIsolated(src.Path, col, targetGroupId: null,
            sourceDbId: 1, targetDbId: 2, deferSourceDelete: m => mark = m);

        Assert.NotNull(mark);
        Assert.Equal(25, tgt.Constructor.CountRecords(moved));
        Assert.DoesNotContain(src.Constructor.GetAllCollections(), c => c.Id == col);
        Assert.Equal("25", Scalar(src.Path, $"SELECT COUNT(*) FROM db_records WHERE CollectionId = {col}"));

        src.Constructor.DeleteMarked(mark!);
        Assert.Equal("0", Scalar(src.Path, $"SELECT COUNT(*) FROM db_collections WHERE Id = {col}"));
        Assert.Equal("0", Scalar(src.Path, $"SELECT COUNT(*) FROM db_meta WHERE Key LIKE '{PendingPrefix}%'"));
        Assert.Equal(25, tgt.Constructor.CountRecords(moved));
    }

    // Маркер забрала уборка другого подключения (сочла удаление брошенным): это удаление
    // останавливается на первом же пакете и не спорит с ней за те же строки.
    [Fact]
    public void Delete_stops_when_another_connection_took_over()
    {
        using var db = new TempDatabase();
        var (col, _) = Seed(db.Constructor, "Чужая", records: 20);
        var mark = db.Constructor.MarkCollectionForDelete(col);
        using (var c = Open(db.Path)) Exec(c, $"DELETE FROM db_meta WHERE Key LIKE '{PendingPrefix}%'");

        db.Constructor.DeleteMarked(mark, gentle: false);

        Assert.Equal("20", Scalar(db.Path, $"SELECT COUNT(*) FROM db_records WHERE CollectionId = {col}"));
        Assert.Equal("1", Scalar(db.Path, $"SELECT COUNT(*) FROM db_collections WHERE Id = {col}"));
    }

    // Бережный темп удаляет то же самое, только пакетами поменьше и с паузами.
    [Fact]
    public void Gentle_delete_removes_everything()
    {
        using var db = new TempDatabase();
        var (col, _) = Seed(db.Constructor, "Бережно", records: 20_000);
        var mark = db.Constructor.MarkCollectionForDelete(col);
        var reported = new List<int>();
        db.Constructor.DeleteMarked(mark, new SyncProgress(reported.Add), gentle: true);
        Assert.Equal("0", Scalar(db.Path, $"SELECT COUNT(*) FROM db_records WHERE CollectionId = {col}"));
        Assert.Equal("0", Scalar(db.Path, $"SELECT COUNT(*) FROM db_field_values"));
        Assert.Equal(20_000, reported[^1]);
        Assert.Equal(5_000, reported[0]);
        Assert.True(reported.Count >= 3, $"бережный темп удаляет пакетами: отчетов {reported.Count}");
    }

    private sealed class SyncProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    private static (int Col, int Field) Seed(ConstructorRepository repo, string name, int records, int? group = null)
    {
        var col   = SampleData.AddCollection(repo, name, group).Id!.Value;
        var field = SampleData.AddField(repo, col, "Текст").Id!.Value;
        repo.BulkAddRecords(col, [field],
            Enumerable.Range(0, records).Select(i => new BulkRecordRow($"Запись {i}", [$"значение {i}"])),
            records, default);
        return (col, field);
    }

    private static int DeadPid()
    {
        for (var pid = 999_999; ; pid--)
        {
            try { using var p = System.Diagnostics.Process.GetProcessById(pid); }
            catch (ArgumentException) { return pid; }
        }
    }

    private static SqliteConnection Open(string path)
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        c.Open();
        return c;
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static List<string> Column(string path, string sql)
    {
        using var c = Open(path);
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    private static string Scalar(string path, string sql)
    {
        using var c = Open(path);
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "";
    }
}
