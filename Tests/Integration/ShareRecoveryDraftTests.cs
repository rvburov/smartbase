using Microsoft.EntityFrameworkCore;
using SmartBase.Database;
using SmartBase.Database.Repositories;
using SmartBase.ViewModels.ConstructorDb;

namespace SmartBase.Tests.Integration;

public sealed class ShareRecoveryDraftTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sb-drafts-").FullName;
    private string Folder => Path.Combine(_root, "общая");
    private string Away => Path.Combine(_root, "временно недоступна");
    private string FilePath => Path.Combine(Folder, "данные.db");

    public ShareRecoveryDraftTests()
    {
        Directory.CreateDirectory(Folder);
        NetworkPath.ForceNetwork(FilePath);
    }

    [Fact]
    public async Task Latest_input_survives_missing_folder_and_explicit_retry_after_remount()
    {
        int number, record, field;
        using (var db = DatabaseManager.Open(2, "общая", FilePath))
        {
            var repo = db.Constructor;
            number = repo.MountedBaseId;
            var collection = SampleData.AddCollection(repo).Id!.Value;
            field = SampleData.AddField(repo, collection, "заметка", "text").Id!.Value;
            record = SampleData.AddRecord(repo, collection, "до").Id!.Value;
            repo.SetFieldValue(record, field, "подтверждено");
            var row = new TableRowVm(repo, record, 1, new() { [field] = "подтверждено" }, "до");
            row.SetSharedSchema(collection, new Dictionary<int, string> { [field] = "text" });
            FileSystemQuirks.MoveFolder(Folder, Away);
            row[field.ToString()] = "ввод";
            await Drain(repo);
            var stale = Assert.Single(Pending());
            row[field.ToString()] = "ввод после обрыва\nвторая строка";
            row[TableRowVm.TitleKey] = "после";
            await Drain(repo);
            Assert.False(SharedCellEdits.Discard(stale));
            Assert.False(Directory.Exists(Folder));
            Assert.Equal(2, Pending().Length);
        }

        var note = Assert.Single(Pending(), d => d.Field == field);
        Assert.Equal("подтверждено", note.Expected);
        Assert.Equal("ввод после обрыва\nвторая строка", note.Value);
        Directory.CreateDirectory(Folder);
        using (var other = DatabaseManager.Open(2, "подмена", FilePath))
        {
            Assert.False(SharedCellEdits.Retry(other.Constructor, note));
            Assert.Equal(2, Pending().Length);
        }
        FileSystemQuirks.MoveFolder(Folder, Path.Combine(_root, "другая"));
        FileSystemQuirks.MoveFolder(Away, Folder);
        using (var db = DatabaseManager.OpenRegisteredSqlite(2, "вернулась", FilePath, number, null))
        {
            var repo = db.Constructor;
            Assert.Equal("подтверждено", repo.GetFieldValues(record)[field]);
            Assert.True(SharedCellEdits.Retry(repo, note));
            Assert.False(SharedCellEdits.Retry(repo, note));
            await Drain(repo);
            Assert.True(SharedCellEdits.Retry(repo, Assert.Single(Pending())));
            await Drain(repo);
            Assert.Empty(Pending());
        }
        using var reopened = DatabaseManager.OpenRegisteredSqlite(2, "контроль", FilePath, number, null);
        Assert.Equal("после", reopened.Constructor.GetRecord(record)!.Title);
        Assert.Equal(note.Value, reopened.Constructor.GetFieldValues(record)[field]);
    }

    [Theory]
    [InlineData("neighbor")]
    [InlineData("schema")]
    [InlineData("receipt")]
    [InlineData("rights")]
    public async Task Replay_preserves_conflicts_and_never_duplicates_a_commit(string mode)
    {
        using var db = DatabaseManager.Open(2, "общая", FilePath);
        var repo = db.Constructor;
        var col = SampleData.AddCollection(repo).Id!.Value;
        var field = SampleData.AddField(repo, col, "текст", "text");
        var id = field.Id!.Value;
        var rid = SampleData.AddRecord(repo, col, "запись").Id!.Value;
        var editor = new PropertyRowVm(repo, rid, field, "");
        FileSystemQuirks.MoveFolder(Folder, Away);
        editor.Value = "567";
        editor.Persist();
        await Drain(repo);
        var pending = Assert.Single(Pending());
        FileSystemQuirks.MoveFolder(Away, Folder);
        if (mode == "schema")
            db.Context.Database.ExecuteSqlInterpolated($"UPDATE db_fields SET FieldType='number' WHERE Id={id}");
        if (mode == "rights")
            db.Context.Database.ExecuteSqlRaw("UPDATE db_users SET IsApproved=0, IsAdmin=0");
        if (mode is "receipt" or "neighbor")
            repo.SetFieldValue(rid, id, mode == "receipt" ? "567" : "коллега");
        var count = db.Context.ChangeLog.Count();
        Assert.True(SharedCellEdits.Retry(repo, pending));
        await Drain(repo);
        Assert.Equal(count, db.Context.ChangeLog.Count());
        using var verify = new AppDbContext(FilePath);
        var stored = verify.DbFieldValues.AsNoTracking().SingleOrDefault(v => v.FieldId == id && v.RecordId == rid);
        Assert.Equal(mode switch { "receipt" => "567", "neighbor" => "коллега", _ => "" }, stored?.Value ?? "");
        if (mode == "receipt") Assert.Empty(Pending());
        else
        {
            var conflict = Assert.Single(Pending());
            Assert.Equal("567", conflict.Value);
            Assert.True(SharedCellEdits.Discard(conflict));
            Assert.False(SharedCellEdits.Discard(conflict));
        }
    }

    // Короткий сбой не рвет подключение, и таблица остается открытой. Новая правка той же ячейки
    // после паузы снова идет в базу, а не копится в черновике до нажатия «Сохранить».
    [Fact]
    public async Task New_input_after_a_short_failure_reaches_the_base_without_the_drafts_window()
    {
        using var db = DatabaseManager.Open(2, "общая", FilePath);
        var repo = db.Constructor;
        var collection = SampleData.AddCollection(repo).Id!.Value;
        var field = SampleData.AddField(repo, collection, "заметка", "text").Id!.Value;
        var record = SampleData.AddRecord(repo, collection, "запись").Id!.Value;
        var row = new TableRowVm(repo, record, 1, [], "запись");
        row.SetSharedSchema(collection, new Dictionary<int, string> { [field] = "text" });
        var pause = SharedCellEdits.RetryPause;
        try
        {
            FileSystemQuirks.MoveFolder(Folder, Away);
            row[field.ToString()] = "первая";
            var read = SharedCellEdits.BeforeRead(repo, collection);
            await Drain(repo);
            Assert.True(read.IsCompletedSuccessfully);
            Assert.Equal("первая", Assert.Single(Pending()).Value);
            FileSystemQuirks.MoveFolder(Away, Folder);

            // Сразу после отказа набор продолжает черновик и базу не трогает.
            row[field.ToString()] = "вторая";
            Assert.False(SharedCellEdits.Busy(repo));
            Assert.Equal("вторая", Assert.Single(Pending()).Value);

            SharedCellEdits.RetryPause = TimeSpan.Zero;
            row[field.ToString()] = "третья";
            await Drain(repo);
            Assert.Empty(Pending());
            using var verify = new AppDbContext(FilePath);
            Assert.Equal("третья", verify.DbFieldValues.AsNoTracking()
                .Single(v => v.FieldId == field && v.RecordId == record).Value);
        }
        finally { SharedCellEdits.RetryPause = pause; }
    }

    private SharedCellEdits.Recovery[] Pending() =>
        SharedCellEdits.Unconfirmed().Where(r => r.Path == FilePath).ToArray();

    private static async Task Drain(ConstructorRepository repo)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        while (SharedCellEdits.Busy(repo)) await Task.Delay(20, budget.Token);
    }

    public void Dispose()
    {
        foreach (var item in Pending()) SharedCellEdits.Discard(item);
        NetworkPath.Forget(FilePath);
        Directory.Delete(_root, recursive: true);
    }
}
