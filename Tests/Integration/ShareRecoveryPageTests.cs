using SmartBase.Database;
using SmartBase.Database.Repositories;

namespace SmartBase.Tests.Integration;

public sealed class ShareRecoveryPageTests
{
    [Fact]
    public async Task Shared_pages_and_batch_edits_reject_a_substitute_until_the_original_folder_returns()
    {
        var root = Directory.CreateTempSubdirectory("smartbase-page-").FullName;
        var folder = Directory.CreateDirectory(Path.Combine(root, "share")).FullName;
        var offline = Path.Combine(root, "offline");
        var other = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
        var path = Path.Combine(folder, "table.db");
        var otherPath = Path.Combine(other, "table.db");
        NetworkPath.ForceNetwork(path);
        NetworkPath.ForceNetwork(otherPath);
        try
        {
            static (int Collection, int Field, int Record) Populate(ConstructorRepository target, string value)
            {
                var collection = SampleData.AddCollection(target).Id!.Value;
                var field = SampleData.AddField(target, collection, "Текст").Id!.Value;
                var record = SampleData.AddRecord(target, collection, "Запись").Id!.Value;
                target.SetFieldValue(record, field, value);
                return (collection, field, record);
            }

            using var db = DatabaseManager.Open(1, "исходная", path);
            var source = db.Constructor;
            var (cid, fid, rid) = Populate(source, "исходное значение");
            using (var replacement = DatabaseManager.Open(2, "другая", otherPath))
            {
                Assert.NotEqual(source.MountedBaseId, replacement.Constructor.MountedBaseId);
                Assert.Equal((cid, fid, rid), Populate(replacement.Constructor, "не трогать"));
            }
            var before = File.ReadAllBytes(otherPath);

            ConstructorRepository.RecordPage Query(ConstructorRepository r) => new(r.GetRecordsPage(cid, 0, 1));
            Task<ConstructorRepository.PageData> Page() => source.LoadPageAsync(cid, Query, [fid]);
            Task<ConstructorRepository.CellBulkResult> Write() =>
                source.SetCellsBulkIsolatedAsync(cid, [new(rid, fid, "изменено")], null, "Вставка");
            Assert.Equal("исходное значение", (await Page()).Values[rid][fid]);
            for (var i = 0; ; i++)
            {
                try { FileSystemQuirks.MoveFolder(folder, offline); break; }
                catch (IOException) when (OperatingSystem.IsWindows() && i < 100) { await Task.Delay(50); }
            }
            var missing = await Record.ExceptionAsync(() => Page());
            Assert.NotNull(missing);
            Assert.True(DbHealthMonitor.IsUnavailableError(missing));
            Assert.False(Directory.Exists(folder));

            FileSystemQuirks.MoveFolder(other, folder);
            await Assert.ThrowsAsync<IOException>(() => Page());
            await Assert.ThrowsAsync<IOException>(() => source.LoadValuesAsync([rid], [fid]));
            await Assert.ThrowsAsync<IOException>(() => source.ReadCellRowsAsync(cid, Query, [fid], CancellationToken.None));
            await Assert.ThrowsAsync<IOException>(() => source.GetFilteredRecordIdsAsync(cid, new Dictionary<string, HashSet<string>>(),
                false, fid.ToString(), true, "text", CancellationToken.None));
            Assert.Equal(ConstructorRepository.FileAutoResolveResult.Unavailable, await source.ResolveAutoFileFieldAsync(fid));
            var queued = new FileAutoWork(path, fid, rid, db.Permissions);
            Assert.Equal(ConstructorRepository.FileAutoResolveResult.Unavailable,
                ConstructorRepository.ExecuteFileAutoWork(queued));
            await Assert.ThrowsAsync<IOException>(() => Write());
            await Assert.ThrowsAsync<IOException>(() => source.GridBatchWorkAsync(r => r.AddEmptyRecords(cid, 1)));
            Assert.Equal(before, File.ReadAllBytes(path));

            FileSystemQuirks.MoveFolder(folder, other);
            FileSystemQuirks.MoveFolder(offline, folder);
            Assert.Equal("исходное значение", (await source.LoadValuesAsync([rid], [fid])).Values[rid][fid]);
            Assert.Equal(1, (await Write()).Changed);
            Assert.Equal("изменено", (await Page()).Values[rid][fid]);
            Assert.Equal(before, File.ReadAllBytes(otherPath));
        }
        finally
        {
            NetworkPath.Forget(path);
            NetworkPath.Forget(otherPath);
            Directory.Delete(root, recursive: true);
        }
    }
}
