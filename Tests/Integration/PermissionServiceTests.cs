using Microsoft.EntityFrameworkCore;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Database.Entities;
using SmartBase.Utils;

namespace SmartBase.Tests.Integration;

/// <summary>
/// Права и допуск (docs/architecture/users-permissions.md): первый пользователь —
/// администратор; неодобренному все запрещено; маска коллекции переопределяет базовую;
/// пароль базы (PBKDF2) выдает допуск.
/// </summary>
public sealed class PermissionServiceTests
{
    [Fact]
    public async Task Isolated_admin_reads_a_consistent_table_and_changes_only_selected_bit()
    {
        using var db = new TempDatabase();
        var cid = SampleData.AddCollection(db.Constructor).Id!.Value;
        var user = new DbUserEntity { UserKey = "demo@localhost", DisplayName = "Пример", IsApproved = true };
        db.Context.DbUsers.Add(user);
        db.Context.SaveChanges();
        db.Permissions.SetMask(user.Id, null, (int)PermAction.ViewCollection);
        var old = await db.Permissions.RunIsolatedAsync(db.LinkId, p => p.ReadUserTable());
        Assert.Equal((int)PermAction.ViewCollection, old.Value.Mask(user.Id, cid));
        db.Permissions.SetMask(user.Id, null, (int)PermAction.CreateRecord);
        var changed = await db.Permissions.RunIsolatedAsync(db.LinkId, p =>
        {
            p.SetRight(user.Id, cid, PermAction.EditRecord, true);
            return p.ReadUserTable();
        }, write: true);
        Assert.True(changed.Apply(true));
        Assert.False(old.Apply(false));
        Assert.Equal((int)(PermAction.CreateRecord | PermAction.EditRecord), changed.Value.Mask(user.Id, cid));
        Assert.Equal((int)PermAction.CreateRecord, changed.Value.Mask(user.Id, null));
        Assert.Equal(changed.Value.Mask(user.Id, cid), db.Permissions.GetMask(user.Id, cid));
    }

    // ── «Вернуть права базы» ──────────────────────────────────────────────────

    private const int View = (int)PermAction.ViewCollection;
    private const int All  = (int)PermAction.All;

    // Сосед с отдельными правами в коллекции: в базе только просмотр, в коллекции все.
    private static (int User, int Collection) WithCollectionRights(TempDatabase db)
    {
        var cid = SampleData.AddCollection(db.Constructor, "Заказы").Id!.Value;
        var id = JoinUser(db.Path, "ivanov@pc2", "Иванов Иван", approved: true);
        db.Permissions.SetMask(id, null, View);
        db.Permissions.SetMask(id, cid, All);
        return (id, cid);
    }

    private static int? CollectionMask(TempDatabase db, int user, int collection)
    {
        using var check = new AppDbContext(db.Path);
        return check.DbPermissions.Where(p => p.UserId == user && p.CollectionId == collection)
                    .Select(p => (int?)p.ActionsMask).SingleOrDefault();
    }

    private static List<ChangeLogEntity> ResetEntries(TempDatabase db)
    {
        using var check = new AppDbContext(db.Path);
        return check.ChangeLog.Where(e => e.Action == "user.rights" && e.Detail != null).ToList();
    }

    [Fact]
    public async Task Returning_base_rights_removes_collection_mask_and_follows_base_later()
    {
        using var db = new TempDatabase();
        var (id, cid) = WithCollectionRights(db);

        var reset = await db.Permissions.RunIsolatedAsync(db.LinkId, p =>
        {
            p.ResetCollectionRights(id, cid, All, View);
            return p.ReadUserTable();
        }, write: true);

        Assert.True(reset.Apply(true));
        Assert.Null(CollectionMask(db, id, cid));
        Assert.Equal(View, reset.Value.Mask(id, cid));
        // Дальше коллекция следует за базой: новая галочка базы действует и в ней.
        db.Permissions.SetMask(id, null, View | (int)PermAction.EditRecord);
        Assert.Equal(View | (int)PermAction.EditRecord, db.Permissions.GetMask(id, cid));

        // Строка журнала будит поллер соседа и говорит, где и что вернули.
        var entry = Assert.Single(ResetEntries(db));
        Assert.Equal("user", entry.TargetType);
        Assert.Equal("Иванов Иван", entry.TargetName);
        Assert.Equal(CurrentUser.Key, entry.UserKey);
        Assert.Equal("Иванов Иван (Заказы: «Права коллекции» → «Права базы»)", entry.Detail);
    }

    /// <summary>
    /// Сброс подтверждали по снимку панели. Если за это время права изменились (сосед поправил
    /// галочку коллекции или базы), строки уже нет или права этого человека не правятся
    /// (свои, администратора, без допуска), служба отказывает, и сохраненные права остаются.
    /// </summary>
    [Fact]
    public async Task Returning_base_rights_refuses_stale_snapshot_and_locked_rows()
    {
        using var db = new TempDatabase();
        var (id, cid) = WithCollectionRights(db);
        var me = db.Permissions.CurrentUserId;
        var admin = JoinUser(db.Path, "petrov@pc3", "Петров Петр", approved: true);
        db.Permissions.SetAdmin(admin, true);
        var pending = JoinUser(db.Path, "sidorov@pc4", "Сидоров Сидор");
        var plain = JoinUser(db.Path, "orlov@pc5", "Орлов Олег", approved: true);
        foreach (var user in new[] { me, admin, pending })
            db.Permissions.SetMask(user, cid, View);

        Task Refused(int user, int collection, int expectedCollection, int expectedBase) =>
            Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => db.Permissions.RunIsolatedAsync(db.LinkId, p =>
            {
                p.ResetCollectionRights(user, collection, expectedCollection, expectedBase);
                return true;
            }, write: true));

        await Refused(id, cid, All & ~(int)PermAction.EditRecord, View);   // галочку коллекции поправили
        await Refused(id, cid, All, View | (int)PermAction.EditRecord);    // галочку базы поправили
        await Refused(id, cid + 1000, All, View);                          // коллекции нет
        await Refused(plain, cid, All, All);                               // своих прав в коллекции нет
        await Refused(me, cid, View, All);                                 // свои права не сбрасывают
        await Refused(admin, cid, View, All);                              // администратору можно все
        await Refused(pending, cid, View, All);                            // без допуска правок нет

        Assert.Equal(All, CollectionMask(db, id, cid));
        foreach (var user in new[] { me, admin, pending })
            Assert.Equal(View, CollectionMask(db, user, cid));
        Assert.Empty(ResetEntries(db));
    }

    [Fact]
    public void Non_admin_cannot_return_base_rights()
    {
        using var db = new TempDatabase();
        var (id, cid) = WithCollectionRights(db);
        Demote(db, admin: false, approved: true);

        Assert.Throws<InvalidOperationException>(() => db.Permissions.ResetCollectionRights(id, cid, All, View));
        Assert.Equal(All, CollectionMask(db, id, cid));
    }

    [Fact]
    public async Task Isolated_admin_rechecks_role_and_file_before_write()
    {
        using var db = new TempDatabase();
        var id = db.LinkId;
        await Assert.ThrowsAsync<IOException>(() => db.Permissions.RunIsolatedAsync(id ^ 1, p =>
            { p.SetChangeLogRetention(true, 2); return true; }, write: true));
        var me = db.Context.DbUsers.Single(u => u.UserKey == CurrentUser.Key);
        me.IsAdmin = false;
        db.Context.SaveChanges();
        Assert.True(db.Permissions.IsAdmin);
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.Permissions.RunIsolatedAsync(id, p =>
            { p.SetChangeLogRetention(true, 2); return true; }, write: true));
        db.Permissions.Reload(false);
        Assert.False(db.Permissions.RetentionEnabled);
    }

    [Fact]
    public async Task Delayed_remote_snapshot_cannot_restore_access_after_local_revocation()
    {
        using var db = new TempDatabase();
        var rights = db.Permissions;
        var id = db.LinkId;
        var changed = 0;
        rights.Changed += (_, _) => changed++;
        var old = await Task.Run(() => rights.ReadRemoteSqliteUpdate(id));
        Demote(db, admin: false, approved: false);
        old();
        Assert.False(rights.AccessGranted);
        Assert.Equal(0, changed);
        var denied = await Task.Run(() => rights.ReadRemoteSqliteUpdate(id));
        var me = db.Context.DbUsers.Single(u => u.UserKey == CurrentUser.Key);
        me.IsApproved = true;
        db.Context.SaveChanges();
        var grant = await Task.Run(() => rights.ReadRemoteSqliteUpdate(id));
        Assert.False(rights.AccessGranted);
        grant();
        denied();
        Assert.True(rights.AccessGranted);
        Assert.False(rights.IsAdmin);
        Assert.Equal(1, changed);
        Assert.Throws<IOException>(() => rights.ReadRemoteSqliteUpdate(id ^ 1));
    }

    // Понижает текущего пользователя до заданной роли и перечитывает снапшот прав.
    private static void Demote(TempDatabase db, bool admin, bool approved)
    {
        var me = db.Context.DbUsers.First(u => u.UserKey == CurrentUser.Key);
        me.IsAdmin    = admin;
        me.IsApproved = approved;
        db.Context.SaveChanges();
        db.Permissions.Reload(notify: false);
    }

    [Fact]
    public void First_user_is_admin_with_full_access()
    {
        using var db = new TempDatabase();
        Assert.True(db.Permissions.IsAdmin);
        Assert.True(db.Permissions.AccessGranted);
        Assert.True(db.Permissions.Can(PermAction.DeleteCollection));
        Assert.True(db.Permissions.Can(PermAction.EditRecord, collectionId: 123));
    }

    [Fact]
    public void Unapproved_non_admin_is_denied()
    {
        using var db = new TempDatabase();
        Demote(db, admin: false, approved: false);

        Assert.False(db.Permissions.AccessGranted);
        Assert.False(db.Permissions.Can(PermAction.ViewCollection));
        Assert.Throws<PermissionDeniedException>(() => db.Permissions.Demand(PermAction.EditRecord));
    }

    [Fact]
    public void Per_collection_mask_overrides_base_mask()
    {
        using var db = new TempDatabase();
        var repo = db.Constructor;
        var col = SampleData.AddCollection(repo);
        var userId = db.Permissions.CurrentUserId;

        // Пока администратор: пишем маски. База — только просмотр; коллекция — все.
        db.Permissions.SetMask(userId, null, (int)PermAction.ViewCollection);
        db.Permissions.SetMask(userId, col.Id!.Value, (int)PermAction.All);

        // Понижаем до одобренного не-админа: теперь маски действуют.
        Demote(db, admin: false, approved: true);

        Assert.True(db.Permissions.Can(PermAction.ViewCollection));                     // база
        Assert.False(db.Permissions.Can(PermAction.EditRecord));                        // база: запрещено
        Assert.True(db.Permissions.Can(PermAction.EditRecord, col.Id!.Value));          // коллекция: разрешено
    }

    [Fact]
    public void A_permission_reload_is_seen_whole_from_another_thread()
    {
        // Окно удаления, автосвязи и обратные ссылки проверяют права в фоне, пока панель
        // администратора их перечитывает: проверка не застает права без масок коллекций.
        using var db = new TempDatabase();
        var col = SampleData.AddCollection(db.Constructor).Id!.Value;
        var userId = db.Permissions.CurrentUserId;
        db.Permissions.SetMask(userId, null, (int)PermAction.All);
        db.Permissions.SetMask(userId, col, 0);
        var me = db.Context.DbUsers.First(u => u.Id == userId);
        me.IsAdmin = false;
        me.IsApproved = true;
        db.Context.SaveChanges();
        db.Permissions.Reload(notify: false);
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        var leaks = 0;
        var reader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
                if (db.Permissions.Can(PermAction.ViewCollection, col)) Interlocked.Increment(ref leaks);
        });
        while (!stop.IsCancellationRequested) db.Permissions.Reload(notify: false);
        reader.Wait();
        Assert.Equal(0, leaks);
    }

    [Fact]
    public void Password_unlock_flow()
    {
        using var db = new TempDatabase();
        Assert.False(db.Permissions.HasPassword);

        db.Permissions.SetPassword("секрет");
        Assert.True(db.Permissions.HasPassword);

        Assert.False(db.Permissions.TryUnlock("неверный"));
        Assert.True(db.Permissions.TryUnlock("секрет"));

        db.Permissions.RemovePassword();
        Assert.False(db.Permissions.HasPassword);
    }

    [Fact]
    public void Retention_policy_is_stored()
    {
        using var db = new TempDatabase();
        db.Permissions.SetChangeLogRetention(enabled: true, months: 6);
        Assert.True(db.Permissions.RetentionEnabled);
        Assert.Equal(6, db.Permissions.RetentionMonths);
    }

    // ── Роли и удаление пользователей (панель администратора) ────────────────

    // «Подселяет» соседа в базу — так выглядит машина второго сотрудника после
    // монтирования той же базы (см. DbAccessLifecycleTests.JoinUser).
    private static int JoinUser(string path, string key, string name, bool approved = false)
    {
        using var neighbour = new AppDbContext(path);
        var user = new DbUserEntity
        {
            UserKey     = key,
            DisplayName = name,
            IsApproved  = approved,
            CreatedAt   = DateTime.UtcNow.ToString("o"),
        };
        neighbour.DbUsers.Add(user);
        neighbour.SaveChanges();
        return user.Id;
    }

    private static DbUserEntity Read(TempDatabase db, int userId)
    {
        using var check = new AppDbContext(db.Path);
        return check.DbUsers.Single(u => u.Id == userId);
    }

    [Fact]
    public void Admin_can_promote_and_demote_another_user()
    {
        using var db = new TempDatabase();
        var id = JoinUser(db.Path, "ivanov@pc2", "Иванов Иван");

        db.Permissions.SetAdmin(id, true);
        var promoted = Read(db, id);
        Assert.True(promoted.IsAdmin);
        Assert.True(promoted.IsApproved);   // администратор допущен всегда

        db.Permissions.SetAdmin(id, false);
        Assert.False(Read(db, id).IsAdmin);
    }

    [Fact]
    public void Promotion_keeps_saved_rights()
    {
        using var db = new TempDatabase();
        var id = JoinUser(db.Path, "ivanov@pc2", "Иванов Иван", approved: true);
        db.Permissions.SetMask(id, null, (int)PermAction.ViewCollection);

        // Повышение и возврат в «Пользователя» не должны стирать настроенные права:
        // пока человек админ, Can() и так разрешает все.
        db.Permissions.SetAdmin(id, true);
        db.Permissions.SetAdmin(id, false);

        Assert.Equal((int)PermAction.ViewCollection, db.Permissions.GetMask(id, null));
    }

    [Fact]
    public void Own_role_approval_and_removal_are_no_ops()
    {
        using var db = new TempDatabase();
        var myId = db.Permissions.CurrentUserId;

        db.Permissions.SetAdmin(myId, false);     // разжаловать себя нельзя
        db.Permissions.RemoveUser(myId);          // и удалить себя тоже

        var me = Read(db, myId);
        Assert.True(me.IsAdmin);
        Assert.True(me.IsApproved);
    }

    [Fact]
    public void Database_never_loses_its_last_admin()
    {
        using var db = new TempDatabase();
        // Второй админ есть, но он же и единственный после того, как мою строку снес сосед.
        var id = JoinUser(db.Path, "ivanov@pc2", "Иванов Иван");
        db.Permissions.SetAdmin(id, true);

        using (var neighbour = new AppDbContext(db.Path))
        {
            neighbour.DbUsers.Remove(neighbour.DbUsers.Single(u => u.UserKey == CurrentUser.Key));
            neighbour.SaveChanges();
        }

        db.Permissions.SetAdmin(id, false);   // снимать роль с последнего админа нельзя
        Assert.True(Read(db, id).IsAdmin);
    }

    [Fact]
    public void Non_admin_cannot_change_roles_or_remove_users()
    {
        using var db = new TempDatabase();
        var id = JoinUser(db.Path, "ivanov@pc2", "Иванов Иван", approved: true);
        Demote(db, admin: false, approved: true);

        Assert.Throws<InvalidOperationException>(() => db.Permissions.SetAdmin(id, true));
        Assert.Throws<InvalidOperationException>(() => db.Permissions.RemoveUser(id));
    }

    [Fact]
    public void Removed_user_loses_rights_and_leaves_journal_entry()
    {
        using var db = new TempDatabase();
        var id = JoinUser(db.Path, "ivanov@pc2", "Иванов Иван", approved: true);
        db.Permissions.SetMask(id, null, (int)PermAction.ViewCollection);

        db.Permissions.RemoveUser(id);

        using var check = new AppDbContext(db.Path);
        Assert.DoesNotContain(check.DbUsers.ToList(), u => u.Id == id);
        Assert.DoesNotContain(check.DbPermissions.ToList(), p => p.UserId == id);

        // Событие в журнале — транспорт живого обновления: поллер соседа его увидит.
        var removed = Assert.Single(check.ChangeLog.Where(e => e.Action == "user.remove").ToList());
        Assert.Equal("user", removed.TargetType);
        Assert.Equal("Иванов Иван", removed.TargetName);
    }

    [Fact]
    public void Role_change_is_written_to_change_log_with_detail()
    {
        using var db = new TempDatabase();
        var id = JoinUser(db.Path, "ivanov@pc2", "Иванов Иван");

        db.Permissions.SetAdmin(id, true);

        using var check = new AppDbContext(db.Path);
        var role = Assert.Single(check.ChangeLog.Where(e => e.Action == "user.role").ToList());
        Assert.Equal("user", role.TargetType);
        Assert.Equal(CurrentUser.Key, role.UserKey);
        Assert.NotNull(role.Detail);
        Assert.Contains("Администратор", role.Detail);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Mounting_skips_a_locked_last_seen_quickly_and_restores_timeouts(bool atCommit)
    {
        using var db = new MultiUserTestDatabase("sqlite-shared");
        db.Manager.WaitMaintenance();
        using var ctx = db.OpenContext();
        var permissions = new Database.Repositories.PermissionService(ctx) { DbId = 1 };
        ctx.Database.OpenConnection();
        var connection = Assert.IsAssignableFrom<Microsoft.Data.Sqlite.SqliteConnection>(ctx.Database.GetDbConnection());
        using var check = connection.CreateCommand();
        check.CommandText = "PRAGMA busy_timeout;";
        int busy = Convert.ToInt32(check.ExecuteScalar());
        Assert.Equal(15000, busy);
        var timeout = connection.DefaultTimeout;
        string LastSeen() => ctx.DbUsers.AsNoTracking().Single(u => u.UserKey == CurrentUser.Key).LastSeenAt;
        var before = LastSeen();
        var logSize = ctx.ChangeLog.Count();
        using (var holder = SqliteGate.NewConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
               { DataSource = db.Path, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
        {
            holder.Open();
            // Чужой писатель блокирует BEGIN IMMEDIATE, читатель общего файла блокирует COMMIT.
            using var transaction = holder.BeginTransaction(deferred: atCommit);
            using var read = holder.CreateCommand();
            read.Transaction = transaction;
            read.CommandText = "SELECT COUNT(*) FROM db_users";
            Assert.True(Convert.ToInt32(read.ExecuteScalar()) > 0);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            permissions.EnsureCurrentUserRegistered();
            watch.Stop();
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(6), $"Ожидание отметки входа {watch.Elapsed}");
            Assert.True(permissions.AccessGranted);
            Assert.False(ctx.ChangeTracker.HasChanges());
            Assert.Equal(before, LastSeen());
            Assert.Equal(timeout, connection.DefaultTimeout);
            Assert.Equal(20, ctx.Database.GetCommandTimeout());
            Assert.Equal(busy, Convert.ToInt32(check.ExecuteScalar()));
        }
        permissions.EnsureCurrentUserRegistered();
        Assert.True(string.CompareOrdinal(LastSeen(), before) > 0);
        Assert.Equal(logSize, ctx.ChangeLog.Count());
        Assert.Equal(timeout, connection.DefaultTimeout);
        Assert.Equal(20, ctx.Database.GetCommandTimeout());
        Assert.Equal(busy, Convert.ToInt32(check.ExecuteScalar()));
    }

    [Fact]
    public void Mounting_marks_last_seen_without_journal_rows()
    {
        var path = TempDatabase.NewTempPath();
        try
        {
            string first;
            int logRows;
            using (var manager = DatabaseManager.Open(1, "test", path))
            {
                using var ctx = new AppDbContext(path);
                first   = ctx.DbUsers.Single(u => u.UserKey == CurrentUser.Key).LastSeenAt;
                logRows = ctx.ChangeLog.Count();
                Assert.NotEqual("", first);
            }

            using (var again = DatabaseManager.Open(1, "test", path))
            {
                using var ctx = new AppDbContext(path);
                var second = ctx.DbUsers.Single(u => u.UserKey == CurrentUser.Key).LastSeenAt;
                Assert.True(string.CompareOrdinal(second, first) >= 0);
                // Отметка активности журнал не засоряет — иначе каждый запуск программы
                // писал бы строку в «Историю изменений» и будил поллеры соседей.
                Assert.Equal(logRows, ctx.ChangeLog.Count());
            }
        }
        finally { TempDatabase.Cleanup(path); }
    }
}
