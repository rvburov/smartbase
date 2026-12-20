using Microsoft.EntityFrameworkCore;
using SmartBase.Database;
using SmartBase.ViewModels.ConstructorDb;

namespace SmartBase.Tests.Integration;

public sealed class SharedCellEditTests
{
    [Fact]
    public async Task Shared_edit_returns_while_locked_and_last_input_wins()
    {
        var path = TempDatabase.NewTempPath();
        NetworkPath.ForceNetwork(path);
        try
        {
            using var db = DatabaseManager.Open(1, "сеть", path);
            var repo = db.Constructor;
            var cid = SampleData.AddCollection(repo).Id!.Value;
            var fid = SampleData.AddField(repo, cid, "Текст", "text").Id!.Value;
            var rid = SampleData.AddRecord(repo, cid, "до").Id!.Value;
            var row = new TableRowVm(repo, rid, 1, [], "до");
            using var connection = SqliteGate.NewConnection($"Data Source={path};Pooling=False");
            connection.Open();
            using var blocker = connection.BeginTransaction(deferred: false);
            var submitted = Task.Run(() =>
            {
                row[fid.ToString()] = "первая";
                row[fid.ToString()] = "последняя";
                row[TableRowVm.TitleKey] = "после";
            });
            try
            {
                await submitted.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.True(SharedCellEdits.Busy(repo));
                Assert.True(SharedCellEdits.HasDrafts);
                for (var i = 0; i < 125 && !SharedCellEdits.VisibleDrafts().Any(r => r.Path == path); i++)
                    await Task.Delay(20);
                var slow = Assert.Single(SharedCellEdits.VisibleDrafts(), r => r.Path == path && r.Field == fid);
                Assert.Equal("последняя", slow.Value);
                Assert.False(SharedCellEdits.Retry(repo, slow));
                Assert.False(SharedCellEdits.Discard(slow));
                Assert.Equal("последняя", row[fid.ToString()]);
            }
            finally { blocker.Rollback(); }
            for (var i = 0; i < 500 && SharedCellEdits.Busy(repo); i++) await Task.Delay(20);
            Assert.False(SharedCellEdits.Busy(repo));
            Assert.Equal("последняя", repo.GetFieldValues(rid)[fid]);
            Assert.Equal("после", repo.GetRecord(rid, refresh: true)!.Title);
        }
        finally { NetworkPath.Forget(path); TempDatabase.Cleanup(path); }
    }

    [Fact]
    public void Isolated_edit_checks_identity_and_value_inside_transaction()
    {
        using var db = new TempDatabase();
        var repo = db.Constructor;
        var cid = SampleData.AddCollection(repo).Id!.Value;
        var rid = SampleData.AddRecord(repo, cid, "до").Id!.Value;
        repo.SaveSharedCell(rid, null, "до", "после");
        var logs = db.Context.ChangeLog.Count();
        repo.SaveSharedCell(rid, null, "до", "после");
        Assert.Equal(logs, db.Context.ChangeLog.Count());
        Assert.Throws<DbUpdateConcurrencyException>(() => repo.SaveSharedCell(rid, null, "до", "чужая"));
        repo.MountedBaseId ^= 1;
        Assert.Throws<DbUpdateConcurrencyException>(() => repo.SaveSharedCell(rid, null, "после", "другой файл"));
        Assert.Equal("после", repo.GetRecord(rid, refresh: true)!.Title);
    }
}
