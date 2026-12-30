using Microsoft.EntityFrameworkCore;
using SmartBase.Database;
using SmartBase.ViewModels.ConstructorDb;

namespace SmartBase.Tests.Integration;

public sealed class SharedCellEditTests
{
    internal static async Task WaitForSave(TempDatabase db)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (SharedCellEdits.Busy(db.Constructor)) await Task.Delay(10, budget.Token);
        Assert.DoesNotContain(SharedCellEdits.Unconfirmed(), draft => draft.Path == db.Path);
    }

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
            row.SetSharedSchema(cid, new Dictionary<int, string> { [fid] = "text" });
            Task firstRead = Task.CompletedTask;
            using var connection = SqliteGate.NewConnection($"Data Source={path};Pooling=False");
            connection.Open();
            using var blocker = connection.BeginTransaction(deferred: false);
            var submitted = Task.Run(async () =>
            {
                row[fid.ToString()] = "первая";
                var confirmation = SharedCellEdits.ConfirmPendingAsync(repo);
                Assert.False(confirmation.IsCompleted);
                firstRead = SharedCellEdits.BeforeRead(repo, cid);
                Assert.False(firstRead.IsCompleted);
                Assert.True(SharedCellEdits.BeforeRead(repo, cid + 1).IsCompletedSuccessfully);
                row[fid.ToString()] = "последняя";
                Assert.True(confirmation.IsCompletedSuccessfully);
                Assert.False(await confirmation);
                row[TableRowVm.TitleKey] = "после";
            });
            try
            {
                await submitted.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.True(SharedCellEdits.Busy(repo));
                Assert.False(firstRead.IsCompleted);
                Assert.False(SharedCellEdits.BeforeRead(repo, cid).IsCompleted);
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
            Assert.True(firstRead.IsCompletedSuccessfully);
            Assert.True(SharedCellEdits.BeforeRead(repo, cid).IsCompletedSuccessfully);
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

    // Панель записи сохраняет ввод на каждую букву. Каждая запись в общую базу идет на своем
    // подключении, но в журнале остается одна строка: от исходного значения к последнему.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Letters_typed_in_a_shared_base_stay_one_change_log_row(bool title)
    {
        using var db = new TempDatabase();
        var repo = db.Constructor;
        var cid = SampleData.AddCollection(repo).Id!.Value;
        var rid = SampleData.AddRecord(repo, cid, "до").Id!.Value;
        int? field = title ? null : SampleData.AddField(repo, cid, "Текст", "text").Id!.Value;
        if (field is int fid) repo.SetFieldValue(rid, fid, "до");
        repo.ForgetEditMerges();
        List<string?> Details()
        {
            using var ctx = new AppDbContext(db.Path);
            return ctx.ChangeLog.AsNoTracking().OrderBy(c => c.Id).Select(c => c.Detail).ToList();
        }
        var before = Details();

        repo.SaveSharedCell(rid, field, "до", "п");
        repo.SaveSharedCell(rid, field, "п", "по");
        repo.SaveSharedCell(rid, field, "по", "после");
        var detail = Assert.Single(Details().Skip(before.Count))!;
        Assert.Contains("до", detail);
        Assert.Contains("после", detail);

        // Вернули исходное значение: события не было.
        repo.SaveSharedCell(rid, field, "после", "до");
        Assert.Equal(before, Details());

        // Строку журнала успели удалить (очистка журнала): правка пишет новую, а не падает.
        repo.SaveSharedCell(rid, field, "до", "раз");
        using (var ctx = new AppDbContext(db.Path)) ctx.ChangeLog.ExecuteDelete();
        repo.SaveSharedCell(rid, field, "раз", "два");
        var fresh = Assert.Single(Details())!;
        Assert.Contains("раз", fresh);
        Assert.Contains("два", fresh);
    }
}
