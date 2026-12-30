using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SmartBase.Database;
using SmartBase.Database.Repositories;
using SmartBase.Utils;
using static SmartBase.Database.Repositories.ConstructorRepository;

namespace SmartBase.Tests.Integration;

/// <summary>
/// Маркеры незавершенных массовых копий (ConstructorRepository.Pending): уборка при монтировании
/// удаляет только БРОШЕННУЮ копию. Копия соседа по общей базе, которая еще идет, переживает чужое
/// монтирование; брошенная (давно не отмечалась, процесс владельца умер) — удаляется; прерванное
/// удаление исходника после полной копии — доудаляется. Маркеры прежних сборок убираются, как раньше.
/// </summary>
public sealed class PendingCopyTests
{
    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public void A_lost_commit_reply_never_discards_an_already_published_copy(string profile)
    {
        using var db = new MultiUserTestDatabase(profile);
        var id = SampleData.AddCollection(db.Repo, "Готовая копия").Id!.Value;
        using var ctx = db.OpenContext();
        var p = BeginPending(ctx, PendingKind.MoveCollection, id);
        FinishPending(ctx, p);
        SampleData.AddRecord(db.Repo, id, "Уже изменена другим пользователем");
        var deleted = false;
        DiscardFailedCopy(ctx, p, () => deleted = true);
        Assert.False(deleted);
        Assert.Equal(1, db.Repo.CountRecords(id));
    }

    [Fact]
    public void An_unknown_kind_of_abandoned_work_cannot_delete_a_real_collection()
    {
        var (_, key) = Mounted(m => Marker(m, "OTHER-PC", 4242, TimeSpan.FromDays(3),
            kind: "next.version.group"), out var survived, out var markers);
        Assert.True(survived);
        Assert.Contains(key, markers);
    }

    [Fact]
    public async Task Recovery_on_a_free_queue_cannot_do_the_delete_on_the_mounting_thread()
    {
        var path = TempDatabase.NewTempPath();
        try
        {
            int id;
            using (var owner = DatabaseManager.Open(1, "Стенд", path))
                id = Marker(owner, "OTHER-PC", 4242, TimeSpan.FromDays(3)).CopyId;

            // Рабочий поток занят, но место в очереди свободно. Даже в этом
            // случае подключение не ждет очистки и не показывает остатки копии.
            using var allow = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blocker = Core.BulkWorker.Run(() =>
            {
                entered.SetResult();
                Assert.True(allow.Wait(TimeSpan.FromSeconds(20)));
            });
            DatabaseManager? next = null;
            try
            {
                try
                {
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    next = DatabaseManager.Open(1, "Стенд", path);
                    Assert.Null(next.Constructor.GetCollection(id));
                    Assert.Equal(5, next.Constructor.CountRecords(id));
                }
                finally
                {
                    allow.Set();
                    await blocker;
                }
                next.WaitMaintenance();
                Assert.Equal(0, next.Constructor.CountRecords(id));
                Assert.Empty(Column(path, $"SELECT Key FROM db_meta WHERE Key LIKE '{PendingPrefix}%'"));
            }
            finally { next?.Dispose(); }
        }
        finally { TempDatabase.Cleanup(path); }
    }

    [Fact]
    public async Task Recovery_waits_for_a_heavy_operation_without_exposing_the_partial_copy()
    {
        var path = TempDatabase.NewTempPath();
        try
        {
            int id;
            using (var owner = DatabaseManager.Open(1, "Стенд", path))
                id = Marker(owner, "OTHER-PC", 4242, TimeSpan.FromDays(3)).CopyId;
            using var current = await Core.HeavyWorkQueue.Shared.EnterAsync("Занято", "Стенд", publish: false);
            using var next = DatabaseManager.Open(1, "Стенд", path);
            Assert.Null(next.Constructor.GetCollection(id));
            Assert.Equal(5, next.Constructor.CountRecords(id));
            current!.Dispose();
            next.WaitMaintenance();
            Assert.Equal(0, next.Constructor.CountRecords(id));
            Assert.Empty(Column(path, $"SELECT Key FROM db_meta WHERE Key LIKE '{PendingPrefix}%'"));
        }
        finally { TempDatabase.Cleanup(path); }
    }

    /// <summary>Коллега открыл общую базу посреди чужого дубля: копия соседа (отметка свежая,
    /// другой компьютер) остается вместе с маркером. Прежде ее удаляли как брошенную.</summary>
    [Fact]
    public void Fresh_copy_of_another_computer_survives_mount()
    {
        var (copyId, key) = Mounted(m => Marker(m, "OTHER-PC", pid: 4242, beatAgo: TimeSpan.FromMinutes(1)),
                                    out var survived, out var markers);
        Assert.True(survived);
        Assert.Contains(key, markers);
        Assert.NotEqual(0, copyId);
    }

    /// <summary>Отметка чужого компьютера давно не обновлялась — копия брошена: удаляется вместе с маркером.</summary>
    [Fact]
    public void Stale_copy_of_another_computer_is_swept()
    {
        Mounted(m => Marker(m, "OTHER-PC", pid: 4242, beatAgo: PendingStaleAfter + TimeSpan.FromMinutes(1)),
                out var survived, out var markers);
        Assert.False(survived);
        Assert.Empty(markers);
    }

    /// <summary>Копия одной транзакцией (дубль на PostgreSQL) посреди работы не отмечается: ее маркер
    /// ждет дольше обычного срока.</summary>
    [Fact]
    public void Single_transaction_copy_waits_longer()
    {
        Mounted(m => Marker(m, "OTHER-PC", pid: 4242, beatAgo: PendingStaleAfter + TimeSpan.FromMinutes(1), single: true),
                out var survived, out _);
        Assert.True(survived);

        Mounted(m => Marker(m, "OTHER-PC", pid: 4242, beatAgo: PendingStaleAfterSingleTx + TimeSpan.FromMinutes(1), single: true),
                out survived, out _);
        Assert.False(survived);
    }

    [Fact]
    public async Task Immediate_restart_rechecks_only_unchanged_local_orphans_after_grace()
    {
        using var db = new TempDatabase();
        db.Manager.WaitMaintenance();
        var age = PendingDeadOwnerGrace - TimeSpan.FromSeconds(2);
        var lost = Marker(db.Manager, Environment.MachineName, DeadPid(), beatAgo: age);
        var changed = Marker(db.Manager, Environment.MachineName, DeadPid(), beatAgo: age);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var sweep = db.Constructor.ResumePendingAsync("restart", cancel.Token);
        Assert.False(sweep.IsCompleted);
        Assert.Equal("1", Scalar(db.Path, $"SELECT COUNT(*) FROM db_collections WHERE Id={lost.CopyId}"));
        Assert.Null(db.Constructor.GetCollection(lost.CopyId));
        using (var available = await Core.HeavyWorkQueue.Shared.EnterAsync("Другая работа", "", ct: cancel.Token, publish: false))
        {
            Assert.NotNull(available);
            // Обновление меняет содержимое, сохраняя прежнюю дату.
            db.Context.Database.ExecuteSql($"UPDATE db_meta SET Value=Value || ' ' WHERE Key={changed.Key}");
        }
        var later = Marker(db.Manager, Environment.MachineName, DeadPid(), beatAgo: PendingDeadOwnerGrace + age);
        await sweep.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("0", Scalar(db.Path, $"SELECT COUNT(*) FROM db_collections WHERE Id={lost.CopyId}"));
        Assert.Equal("2", Scalar(db.Path,
            $"SELECT COUNT(*) FROM db_collections WHERE Id IN ({changed.CopyId},{later.CopyId})"));
    }

    [Fact]
    public async Task Unmount_stops_the_grace_delay_without_claiming_any_marker()
    {
        using var db = new TempDatabase();
        db.Manager.WaitMaintenance();
        var lost = Marker(db.Manager, Environment.MachineName, DeadPid(), beatAgo: TimeSpan.FromSeconds(5));
        using var cancel = new CancellationTokenSource();
        var sweep = db.Constructor.ResumePendingAsync("closed", cancel.Token);
        Assert.False(sweep.IsCompleted);
        cancel.Cancel();
        await sweep.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("1", Scalar(db.Path, $"SELECT COUNT(*) FROM db_collections WHERE Id={lost.CopyId}"));
    }

    /// <summary>Свой компьютер, процесса владельца нет: копия брошена, но не моложе запаса на
    /// компьютер-тезку.</summary>
    [Fact]
    public void Copy_of_a_dead_process_on_this_computer_is_swept_after_grace()
    {
        Mounted(m => Marker(m, Environment.MachineName, DeadPid(), beatAgo: TimeSpan.FromSeconds(5)),
                out var survived, out _);
        Assert.True(survived);

        Mounted(m => Marker(m, Environment.MachineName, DeadPid(), beatAgo: PendingDeadOwnerGrace + TimeSpan.FromMinutes(1)),
                out survived, out var markers);
        Assert.False(survived);
        Assert.Empty(markers);
    }

    /// <summary>Повторное монтирование той же базы этим же процессом (монитор доступности после
    /// потери связи) не трогает копию, которая еще идет, даже с давней отметкой; та же копия,
    /// чья операция уже не идет, убирается сразу.</summary>
    [Fact]
    public void Running_copy_of_this_process_is_not_swept()
    {
        var path = TempDatabase.NewTempPath();
        try
        {
            int copyId, deadCopyId;
            PendingCopy running;
            using (var m = DatabaseManager.Open(1, "pending", path))
            {
                copyId     = SampleData.AddCollection(m.Constructor, "Идет").Id!.Value;
                deadCopyId = SampleData.AddCollection(m.Constructor, "Не идет").Id!.Value;
                SampleData.AddRecords(m.Constructor, copyId, count: 3);
                running = BeginPending(m.Context, PendingKind.DuplicateCollection, copyId);
                // Своя же операция, но не в реестре идущих (процесс тот же, ключ чужой).
                InsertMarker(path, $"{PendingPrefix}{PendingKind.DuplicateCollection}.dead",
                    Value(PendingKind.DuplicateCollection, deadCopyId, Environment.MachineName,
                          Environment.ProcessId, ProcessStart, DateTime.UtcNow));
            }
            AppDbContext.ResetPool(path);

            using (var m = DatabaseManager.Open(1, "pending", path))
            {
                m.WaitMaintenance();
                // Идущая копия цела, но в списках ее нет, пока маркер не снят.
                Assert.Equal("1", Scalar(path, $"SELECT COUNT(*) FROM db_collections WHERE Id = {copyId}"));
                Assert.Equal("0", Scalar(path, $"SELECT COUNT(*) FROM db_collections WHERE Id = {deadCopyId}"));
                Assert.DoesNotContain(m.Constructor.GetAllCollections(), c => c.Id == copyId);
                Assert.Equal(3, m.Constructor.CountRecords(copyId));
                FinishPending(m.Context, running);
                Assert.Contains(m.Constructor.GetAllCollections(), c => c.Id == copyId);
            }
            Assert.Equal("0", Scalar(path, $"SELECT COUNT(*) FROM db_meta WHERE Key LIKE '{PendingPrefix}%'"));
        }
        finally { TempDatabase.Cleanup(path); }
    }

    /// <summary>Прерванное удаление исходника после полной копии (маркер источника переноса):
    /// монтирование источника доудаляет перенесенную коллекцию — рядом с полной копией в базе
    /// назначения не остается ее половины.</summary>
    [Fact]
    public void Interrupted_source_deletion_is_finished_on_mount()
    {
        Mounted(m => Marker(m, "OTHER-PC", pid: 4242, beatAgo: PendingStaleAfter + TimeSpan.FromMinutes(1),
                            kind: PendingKind.MovedCollection),
                out var survived, out var markers);
        Assert.False(survived);
        Assert.Empty(markers);
    }

    /// <summary>Маркер ветки группы удаляет ветку целиком, с подгруппами и их коллекциями.</summary>
    [Fact]
    public void Abandoned_group_copy_is_swept_with_its_branch()
    {
        var path = TempDatabase.NewTempPath();
        try
        {
            int rootId, subId, colId, keepId;
            using (var m = DatabaseManager.Open(1, "pending", path))
            {
                rootId = m.Constructor.AddGroup(new SmartBase.Core.Models.DbGroup { Name = "Ветка (копия)" }).Id!.Value;
                subId  = m.Constructor.AddGroup(new SmartBase.Core.Models.DbGroup { Name = "Подгруппа", ParentId = rootId }).Id!.Value;
                colId  = SampleData.AddCollection(m.Constructor, "В ветке", groupId: subId).Id!.Value;
                keepId = SampleData.AddCollection(m.Constructor, "Вне ветки").Id!.Value;
                SampleData.AddRecords(m.Constructor, colId, count: 4);
                InsertMarker(path, $"{PendingPrefix}{PendingKind.DuplicateGroup}.x",
                    Value(PendingKind.DuplicateGroup, rootId, "OTHER-PC", 4242, "2026-01-01T00:00:00.0000000Z",
                          DateTime.UtcNow - PendingStaleAfter - TimeSpan.FromMinutes(1)));
            }
            AppDbContext.ResetPool(path);

            using (var m = DatabaseManager.Open(1, "pending", path))
            {
                Assert.Equal([keepId], m.Constructor.GetAllCollections().Select(c => c.Id!.Value).ToArray());
                Assert.DoesNotContain(m.Constructor.GetAllGroups(), g => g.Id == rootId || g.Id == subId);
            }
        }
        finally { TempDatabase.Cleanup(path); }
    }

    /// <summary>Копия, которая еще заполняется (дубль, перенос в эту базу), не видна ни в списках, ни в
    /// поиске по данным: ее нельзя открыть пустой и дописать в нее то, что сбой дубля удалил бы вместе
    /// с ней. Снят маркер — копия на месте. Ветка группы скрыта целиком.</summary>
    [Fact]
    public void Copy_in_progress_is_hidden_from_lists_and_search_until_its_marker_is_dropped()
    {
        using var db = new TempDatabase();
        var repo = db.Constructor;
        var group = repo.AddGroup(new SmartBase.Core.Models.DbGroup { Name = "Ветка (копия)" }).Id!.Value;
        var inGroup = SampleData.AddCollection(repo, "В ветке", groupId: group).Id!.Value;
        var copy = SampleData.AddCollection(repo, "Коллекция (копия)").Id!.Value;
        var keep = SampleData.AddCollection(repo, "Своя").Id!.Value;
        SampleData.AddRecords(repo, copy, count: 3);
        List<int> Listed() => repo.GetAllCollections().Select(c => c.Id!.Value).ToList();
        List<int> Searched() => repo.ReadSearchSourceIsolated(1, "test", CancellationToken.None)
            .Collections.Select(c => c.Id).ToList();

        var copying = BeginPending(db.Context, PendingKind.DuplicateCollection, copy);
        Assert.DoesNotContain(copy, Listed());
        Assert.DoesNotContain(repo.GetCollectionsByGroup(null), c => c.Id == copy);
        Assert.DoesNotContain(copy, Searched());
        Assert.Null(repo.GetCollection(copy));
        Assert.Null(repo.ReadOpenSnapshot(copy, deferCount: true).Collection);
        Assert.Contains(keep, Listed());
        DropPending(db.Context, copying);
        Assert.Equal(copy, repo.ReadOpenSnapshot(copy).Collection?.Id);
        Assert.Contains(copy, Listed());
        Assert.Contains(copy, Searched());

        var branch = BeginPending(db.Context, PendingKind.DuplicateGroup, group);
        Assert.DoesNotContain(repo.GetAllGroups(), g => g.Id == group);
        Assert.DoesNotContain(inGroup, Listed());
        Assert.DoesNotContain(inGroup, Searched());
        Assert.Null(repo.GetCollection(inGroup));
        Assert.Null(repo.ReadOpenSnapshot(inGroup).Collection);
        Assert.DoesNotContain(repo.GetCollectionsByGroup(group), c => c.Id == inGroup);
        FinishPending(db.Context, branch);
        Assert.Contains(repo.GetAllGroups(), g => g.Id == group);
        Assert.Contains(inGroup, Listed());
    }

    /// <summary>Сбой дубля, и убрать недописанную копию тоже не вышло: маркер остается, копия скрыта,
    /// операция больше не числится идущей — ближайшее подключение базы удаляет копию. Прежде маркер
    /// снимался и после неудачной уборки, и половина копии оставалась в базе под видом настоящей.</summary>
    [Fact]
    public void Failed_cleanup_keeps_the_marker_and_the_next_mount_removes_the_copy()
    {
        var path = TempDatabase.NewTempPath();
        try
        {
            int copyId, keepId;
            using (var m = DatabaseManager.Open(1, "pending", path))
            {
                copyId = SampleData.AddCollection(m.Constructor, "Коллекция (копия)").Id!.Value;
                keepId = SampleData.AddCollection(m.Constructor, "Своя").Id!.Value;
                SampleData.AddRecords(m.Constructor, copyId, count: 4);
                var p = BeginPending(m.Context, PendingKind.DuplicateCollection, copyId);
                DiscardFailedCopy(m.Context, p, () => throw new IOException("диск отвалился"));
                Assert.Equal("1", Scalar(path, $"SELECT COUNT(*) FROM db_meta WHERE Key = '{p.Key}'"));
                Assert.DoesNotContain(m.Constructor.GetAllCollections(), c => c.Id == copyId);

                // Уборка удалась — маркер снят вместе с копией.
                var other = SampleData.AddCollection(m.Constructor, "Вторая (копия)").Id!.Value;
                var q = BeginPending(m.Context, PendingKind.DuplicateCollection, other);
                DiscardFailedCopy(m.Context, q, () => m.Constructor.DeleteCollection(other));
                Assert.Equal("0", Scalar(path, $"SELECT COUNT(*) FROM db_meta WHERE Key = '{q.Key}'"));
            }
            AppDbContext.ResetPool(path);

            using (var m = DatabaseManager.Open(1, "pending", path))
                Assert.Equal([keepId], m.Constructor.GetAllCollections().Select(c => c.Id!.Value).ToArray());
            Assert.Equal("0", Scalar(path, $"SELECT COUNT(*) FROM db_collections WHERE Id = {copyId}"));
            Assert.Equal("0", Scalar(path, $"SELECT COUNT(*) FROM db_meta WHERE Key LIKE '{PendingPrefix}%'"));
        }
        finally { TempDatabase.Cleanup(path); }
    }

    /// <summary>Маркеры прежних сборок (один на базу, без владельца) убираются, как раньше.</summary>
    [Fact]
    public void Legacy_markers_are_still_swept()
    {
        var path = TempDatabase.NewTempPath();
        try
        {
            int colId, rootId, keepId;
            using (var m = DatabaseManager.Open(1, "pending", path))
            {
                colId  = SampleData.AddCollection(m.Constructor, "Перенос").Id!.Value;
                rootId = m.Constructor.AddGroup(new SmartBase.Core.Models.DbGroup { Name = "Ветка" }).Id!.Value;
                SampleData.AddCollection(m.Constructor, "В ветке", groupId: rootId);
                keepId = SampleData.AddCollection(m.Constructor, "Своя").Id!.Value;
                InsertMarker(path, "crossmove.pending.collection", colId.ToString());
                InsertMarker(path, "crossmove.pending.group", rootId.ToString());
            }
            AppDbContext.ResetPool(path);

            using (var m = DatabaseManager.Open(1, "pending", path))
                Assert.Equal([keepId], m.Constructor.GetAllCollections().Select(c => c.Id!.Value).ToArray());
            Assert.Equal("0", Scalar(path, "SELECT COUNT(*) FROM db_meta WHERE Key LIKE 'crossmove.pending.%'"));
        }
        finally { TempDatabase.Cleanup(path); }
    }

    // ── Стенд ─────────────────────────────────────────────────────────────────

    // База с «копией» (коллекция с записями) и маркером на нее; затем повторное монтирование.
    // survived — пережила ли копия монтирование, markers — ключи маркеров после него.
    private static (int CopyId, string Key) Mounted(Func<DatabaseManager, (int CopyId, string Key)> arrange,
                                                    out bool survived, out List<string> markers)
    {
        var path = TempDatabase.NewTempPath();
        try
        {
            (int CopyId, string Key) made;
            using (var m = DatabaseManager.Open(1, "pending", path))
                made = arrange(m);
            AppDbContext.ResetPool(path);

            // Уцелевшую копию под маркером в списках не видно (Vanishing) — смотрим саму таблицу.
            using (var m = DatabaseManager.Open(1, "pending", path))
            {
                m.WaitMaintenance();
                survived = Scalar(path, $"SELECT COUNT(*) FROM db_collections WHERE Id = {made.CopyId}") == "1";
            }
            markers = Column(path, $"SELECT Key FROM db_meta WHERE Key LIKE '{PendingPrefix}%'");
            return made;
        }
        finally { TempDatabase.Cleanup(path); }
    }

    private static (int CopyId, string Key) Marker(DatabaseManager m, string machine, int pid, TimeSpan beatAgo,
                                                   bool single = false, string kind = PendingKind.DuplicateCollection)
    {
        var copyId = SampleData.AddCollection(m.Constructor, "Коллекция (копия)").Id!.Value;
        SampleData.AddRecords(m.Constructor, copyId, count: 5);
        var key = $"{PendingPrefix}{kind}.{Guid.NewGuid():N}";
        InsertMarker(m.Context.DbPath, key,
            Value(kind, copyId, machine, pid, "2026-01-01T00:00:00.0000000Z", DateTime.UtcNow - beatAgo, single));
        return (copyId, key);
    }

    private static string Value(string kind, int target, string machine, int pid, string pstart, DateTime beatUtc,
                                bool single = false) =>
        SerializePending(new PendingValue(1, kind, target, machine, CurrentUser.OwnKey, pid, pstart,
            beatUtc.ToString("o"), beatUtc.ToString("o"), 0, single));

    // Номер процесса, которого нет на этой машине.
    private static int DeadPid()
    {
        for (var pid = 999_999; ; pid--)
        {
            try { using var p = System.Diagnostics.Process.GetProcessById(pid); }
            catch (ArgumentException) { return pid; }
        }
    }

    private static void InsertMarker(string path, string key, string value)
    {
        using var c = Open(path);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO db_meta(Key, Value) VALUES ($k, $v)";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    private static SqliteConnection Open(string path)
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        c.Open();
        return c;
    }

    private static string Scalar(string path, string sql)
    {
        using var c = Open(path);
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar()?.ToString() ?? "";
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
}
