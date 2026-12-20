using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Database.Entities;
using SmartBase.Utils;

namespace SmartBase.Tests.Integration;

public sealed class StructureOperationTests
{
    [Fact]
    public async Task Locked_share_does_not_block_submission_or_another_database()
    {
        using var share = new MultiUserTestDatabase("sqlite-shared");
        using var local = new TempDatabase();
        using var blocker = SqliteGate.NewConnection($"Data Source={share.Path};Pooling=False");
        blocker.Open();
        using var cmd = blocker.CreateCommand();
        cmd.CommandText = "BEGIN EXCLUSIVE";
        cmd.ExecuteNonQuery();
        using var cancel = new CancellationTokenSource();
        var pending = Task.Run(() => (
            Read: share.Repo.StructureReadAsync(r => r.GetAllGroups(), cancel.Token),
            Write: share.Repo.StructureWriteAsync(r => r.AddGroup(new DbGroup { Name = "А" }))));
        try
        {
            var pair = await pending.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(pair.Write.IsCompleted);
            Assert.False(pair.Read.IsCompleted);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pair.Read.WaitAsync(TimeSpan.FromSeconds(2)));
            var created = await local.Constructor.StructureWriteAsync(r => SampleData.AddCollection(r, "Локальная"))
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(created.Id);
        }
        finally
        {
            cmd.CommandText = "ROLLBACK";
            cmd.ExecuteNonQuery();
        }
        await (await pending).Write.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal("А", Assert.Single(await share.Repo.StructureReadAsync(r => r.GetAllGroups())).Name);
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("sqlite-shared")]
    [InlineData("postgres")]
    public async Task Create_and_reorder_use_one_connection_without_nested_transactions(string profile)
    {
        AppSettings.AttachStore(new FakeSettingsDatabase());
        using var db = new MultiUserTestDatabase(profile);
        var repo = db.Repo;
        var collection = await repo.StructureWriteAsync(r =>
        {
            var folder = r.AddGroup(new DbGroup { Name = "Папка", Position = r.NextNodePosition(true) });
            var id = r.AddCollection(new DbCollection { Name = "Новая", GroupId = folder.Id,
                Position = r.NextNodePosition(false) }).Id!.Value;
            r.AddRecord(new DbRecord { CollectionId = id, Title = "Начало" });
            return id;
        });
        var fid = await repo.StructureWriteAsync(r => r.EnsureDescriptionField(collection));
        await repo.StructureWriteAsync(r =>
        {
            r.MoveColumn(collection, fid.ToString(), true, ["__title__", fid.ToString()]);
            r.SaveColumnDisplay(collection, [(fid.ToString(), false, 2)]);
        });
        var snapshot = await repo.ReadOpenSnapshotAsync(collection);
        Assert.Equal(1, snapshot.RecordCount);
        Assert.Equal(1000, snapshot.Collection!.Position);
        Assert.True(snapshot.ColumnOrder[fid.ToString()] < snapshot.ColumnOrder["__title__"]);
        Assert.Equal((false, 2), snapshot.ColumnDisplay[fid.ToString()]);
        var record = Assert.Single(await repo.StructureReadAsync(r => r.ReadRecordOrder(collection)));
        await repo.StructureWriteAsync(r =>
        {
            r.SaveRowHeight(collection, record, 40);
            r.SaveRowHeight(collection, record, 65);
            r.SaveRowHeight(collection, record + 1, 90);
        });
        Assert.Equal(65, Assert.Single(repo.GetRowHeights(collection)).Value);
        await repo.StructureWriteAsync(r => r.ClearRowHeights(collection));
        Assert.Empty(repo.GetRowHeights(collection));
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("sqlite-shared")]
    [InlineData("postgres")]
    public async Task Structure_workers_check_identity_and_rights_before_writing(string profile)
    {
        using var db = new MultiUserTestDatabase(profile);
        var repo = db.Repo;
        var cid = SampleData.AddCollection(repo).Id!.Value;
        var field = SampleData.AddField(repo, cid, "Первое").Id!.Value;
        var original = repo.MountedBaseId;
        repo.MountedBaseId = 0;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => repo.StructureWriteAsync(r => r.DeleteField(field)));
        repo.MountedBaseId = original;
        repo.MountedBaseId ^= 1;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => repo.StructureWriteAsync(r => r.DeleteField(field)));
        Assert.Throws<DbUpdateConcurrencyException>(() => repo.DeleteFieldIsolated(field));
        repo.MountedBaseId = original;
        using var ctx = db.OpenContext();
        var user = ctx.DbUsers.Single(u => u.UserKey == CurrentUser.Key);
        user.IsAdmin = false;
        user.IsApproved = false;
        ctx.SaveChanges();
        Assert.True(repo.Permissions!.IsAdmin);
        await Assert.ThrowsAsync<PermissionDeniedException>(() => repo.StructureWriteAsync(r => r.DeleteField(field)));
        Assert.Throws<PermissionDeniedException>(() => repo.DeleteFieldIsolated(field));
        Assert.Equal(field, Assert.Single(repo.GetFields(cid)).Id);
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("sqlite-shared")]
    [InlineData("postgres")]
    public async Task Type_change_converts_across_page_boundaries_and_rolls_back_on_failure(string profile)
    {
        using var db = new MultiUserTestDatabase(profile);
        var repo = db.Repo;
        var cid = SampleData.AddCollection(repo).Id!.Value;
        var field = SampleData.AddField(repo, cid, "Когда", "text").Id!.Value;
        using var ctx = db.OpenContext();
        // Повторяющиеся позиции пересекают границу порции. Неразбираемый текст должен сохраниться.
        var rows = Enumerable.Range(1, 2051).Select(i => new DbRecordEntity
            { CollectionId = cid, Title = $"Р{i}", Position = 1000 }).ToArray();
        ctx.DbRecords.AddRange(rows);
        ctx.SaveChanges();
        ctx.DbFieldValues.AddRange(rows.Select((r, i) => new DbFieldValueEntity
            { FieldId = field, RecordId = r.Id, Value = i == 2048 ? "текст" : "05.04.2026" }));
        ctx.SaveChanges();
        Task Change(bool fail) => repo.StructureWriteAsync(r =>
        {
            var item = r.GetFields(cid).Single();
            item.FieldType = "date";
            r.UpdateField(item);
            if (fail) throw new InvalidOperationException("Откат");
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Change(true));
        Assert.Equal("text", repo.GetFields(cid).Single().FieldType);
        Assert.Equal(2050, ctx.DbFieldValues.Count(v => v.FieldId == field && v.Value == "05.04.2026"));
        await Change(false);
        Assert.Equal(2050, ctx.DbFieldValues.Count(v => v.FieldId == field && v.Value == "2026-04-05"));
        Assert.Equal("текст", repo.GetFieldValues(rows[2048].Id)[field]);
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public async Task Separator_change_reuses_the_structure_transaction(string profile)
    {
        using var db = new MultiUserTestDatabase(profile);
        var repo = db.Repo;
        var cid = SampleData.AddCollection(repo).Id!.Value;
        static string Config(DecimalMark mark) => JsonSerializer.Serialize(NumberFormatValue.ToConfigObject(
            NumberFormat.Default with { DecimalSeparator = mark }));
        var field = repo.AddField(new DbField { CollectionId = cid, Name = "Сумма", FieldType = "number", ConfigJson = Config(DecimalMark.Dot) });
        var id = SampleData.AddRecord(repo, cid).Id!.Value;
        repo.SetFieldValue(id, field.Id!.Value, "12.5");
        await repo.StructureWriteAsync(r =>
        {
            var current = r.GetFields(cid).Single();
            current.ConfigJson = Config(DecimalMark.Comma);
            r.UpdateField(current);
        });
        Assert.Equal("12,5", repo.GetFieldValues(id)[field.Id.Value]);
    }
}
