using Microsoft.EntityFrameworkCore;
using SmartBase.Database;

namespace SmartBase.Tests.Integration;

public sealed class RegisteredSqliteTests : IDisposable
{
    private readonly string _app = TempDatabase.NewTempPath();
    private readonly string _primary = TempDatabase.NewTempPath();
    private readonly string _path = TempDatabase.NewTempPath();
    private readonly string _other = TempDatabase.NewTempPath();

    private Workspace Open(DatabaseRegistry registry) =>
        Workspace.Attach(registry, DatabaseManager.Open(registry.GetAll().Single(d => d.IsDefault).Id, "главная", _primary));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void File_lost_after_successful_probe_is_not_created_again(bool network)
    {
        if (network) NetworkPath.ForceNetwork(_path);
        using var registry = DatabaseRegistry.Open(_primary, _app);
        using var ws = Open(registry);
        var entry = registry.Add("рабочая", _path);
        using (DatabaseManager.Open(entry.Id, entry.Name, _path)) { }
        Assert.Equal(DbHealthMonitor.ProbeOutcome.Ok, DbHealthMonitor.Probe(_path, TimeSpan.FromSeconds(5)));
        File.Move(_path, _other);
        Assert.Null(ws.Mount(entry));
        Assert.False(File.Exists(_path));
        Assert.Equal("файл не найден", ws.TakeMountFailReason(entry.Id));
        File.Move(_other, _path);
        Assert.NotNull(ws.Mount(entry));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Empty_or_unrelated_file_is_never_initialized_on_connect(bool existingSchema)
    {
        using var registry = DatabaseRegistry.Open(_primary, _app);
        using var ws = Open(registry);
        var entry = registry.Add("чужая", _path);
        using (File.OpenHandle(_path, FileMode.CreateNew, FileAccess.Write)) { }
        if (existingSchema)
        {
            using (var unrelated = new AppDbContext(_path))
                unrelated.Database.ExecuteSqlRaw("CREATE TABLE application_data (item TEXT)");
            // Подключение теста осталось бы в пуле, и Windows не дала бы прочитать файл ниже.
            AppDbContext.ResetPool(_path);
        }
        var before = File.ReadAllBytes(_path);
        Assert.Null(ws.Mount(entry));
        // Отказ не держит файл: на Windows его иначе нельзя прочитать с запретом записи,
        // удалить или переименовать; на Linux оставленный дескриптор виден в /proc.
        Assert.Equal(0, FileSystemQuirks.OpenDescriptors(_path));
        Assert.Equal(before, File.ReadAllBytes(_path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Replacement_is_rejected_before_writing_and_original_can_return(bool restart)
    {
        NetworkPath.ForceNetwork(_path);
        using var registry = DatabaseRegistry.Open(_primary, _app);
        var entry = registry.Add("общая", _path);
        using (DatabaseManager.Open(entry.Id, entry.Name, _path)) { }
        using (DatabaseManager.Open(99, "другая", _other)) { }
        var workspace = Open(registry);
        try
        {
            var expected = workspace.Mount(entry)!.Constructor.MountedBaseId;
            Assert.True(RelationDbResolver.IsLinkId(expected));
            if (restart)
            {
                RelationDbResolver.Configure(workspace, mountedOnly: true);
                try { RelationDbResolver.SaveKnownBases(); }
                finally { RelationDbResolver.Configure(null); }
                workspace.Dispose();
                workspace = Open(registry);
            }
            else workspace.Unmount(entry.Id);

            var original = _path + ".original";
            File.Move(_path, original);
            File.Move(_other, _path);
            var before = File.ReadAllBytes(_path);
            Assert.Null(workspace.Mount(entry));
            Assert.Null(workspace.Get(entry.Id));
            Assert.Equal("по этому пути другая база", workspace.TakeMountFailReason(entry.Id));
            Assert.Equal(before, File.ReadAllBytes(_path));
            File.Move(_path, _other);
            File.Move(original, _path);
            Assert.Equal(expected, workspace.Mount(entry)!.Constructor.MountedBaseId);
        }
        finally { workspace.Dispose(); }
    }

    [Fact]
    public async Task Explicit_creation_refuses_overwrite_and_probe_detects_another_number()
    {
        using var registry = DatabaseRegistry.Open(_primary, _app);
        using var ws = Open(registry);
        NetworkPath.ForceNetwork(_path);
        var entry = registry.Add("новая", _path);
        DatabaseManager.CreateSqliteFile(_path);
        var manager = Assert.IsType<DatabaseManager>(ws.Mount(entry));
        var id = manager.Constructor.MountedBaseId;
        Assert.True(RelationDbResolver.IsLinkId(id));
        Assert.Equal("delete", manager.JournalMode);
        var collection = SampleData.AddCollection(manager.Constructor, "важные данные");
        Assert.Throws<IOException>(() => DatabaseManager.CreateSqliteFile(_path));
        Assert.Contains(manager.Constructor.GetAllCollections(), c => c.Id == collection.Id);
        var wait = TimeSpan.FromSeconds(5);
        Assert.Equal(DbHealthMonitor.ProbeOutcome.Ok, await DbHealthMonitor.ProbeAsync(_path, wait, id));
        Assert.Equal(DbHealthMonitor.ProbeOutcome.Replaced, await DbHealthMonitor.ProbeAsync(_path, wait, id ^ 1));
        using var queue = new MountQueue(ws);
        using var health = new DbHealthMonitor(ws, queue);
        var lost = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        health.DatabaseLost += (dbId, reason) => { if (dbId == entry.Id) lost.TrySetResult(reason); };
        manager.Context.Database.ExecuteSqlRaw("DELETE FROM db_meta WHERE Key='relation.base'");
        health.ReportBusy(entry.Id);
        Assert.Equal("по этому пути другая база", await lost.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        ws.Unmount(entry.Id);
        Assert.Null(ws.Mount(entry));
        Assert.Equal("номер прежней базы не найден", ws.TakeMountFailReason(entry.Id));
    }

    [Fact]
    public void Both_registered_copies_retain_their_expected_number_after_restart()
    {
        using var registry = DatabaseRegistry.Open(_primary, _app);
        var first = registry.Add("исходная", _path);
        var copy = registry.Add("копия", _other);
        using (DatabaseManager.Open(first.Id, first.Name, _path)) { }
        File.Copy(_path, _other);
        using (var ws = Open(registry))
        {
            var a = ws.Mount(first)!;
            var b = ws.Mount(copy)!;
            Assert.Equal(a.Constructor.MountedBaseId, b.Constructor.MountedBaseId);
            RelationDbResolver.Configure(ws, mountedOnly: true);
            try
            {
                RelationDbResolver.SaveKnownBases();
                Assert.Same(a.Constructor, RelationDbResolver.RepoFor(a.Constructor.MountedBaseId));
            }
            finally { RelationDbResolver.Configure(null); }
        }
        File.Move(_other, _path + ".original");
        using (DatabaseManager.Open(copy.Id, "другой файл", _other)) { }
        using var reopened = Open(registry);
        Assert.NotNull(reopened.Mount(first));
        Assert.Null(reopened.Mount(copy));
        Assert.Equal("по этому пути другая база", reopened.TakeMountFailReason(copy.Id));
    }

    // Прежние версии могли записать одной базе реестра два номера: файл по пути заменяли другим.
    [Fact]
    public void Two_old_numbers_of_one_entry_accept_the_file_and_then_pin_its_number()
    {
        using var registry = DatabaseRegistry.Open(_primary, _app);
        var entry = registry.Add("общая", _path);
        int own;
        using (var created = DatabaseManager.Open(entry.Id, entry.Name, _path)) own = created.Constructor.MountedBaseId;
        registry.Set(RelationDbResolver.KnownBasesKey, FormattableString.Invariant($"{entry.Id}:{own ^ 1};{entry.Id}:{own}"));
        using (var ws = Open(registry))
        {
            Assert.Equal(own, Assert.IsType<DatabaseManager>(ws.Mount(entry)).Constructor.MountedBaseId);
            RelationDbResolver.Configure(ws, mountedOnly: true);
            try { RelationDbResolver.SaveKnownBases(); }
            finally { RelationDbResolver.Configure(null); }
        }
        File.Move(_path, _path + ".original");
        using (DatabaseManager.Open(99, "другая", _path)) { }
        using var reopened = Open(registry);
        Assert.Null(reopened.Mount(entry));
        Assert.Equal("по этому пути другая база", reopened.TakeMountFailReason(entry.Id));
    }

    [Fact]
    public void Failed_creation_frees_the_name_for_the_next_attempt()
    {
        // Папка на месте журнала: SQLite открывает файл, но первая же запись схемы невозможна.
        var journal = Directory.CreateDirectory(_path + "-journal");
        Assert.ThrowsAny<Exception>(() => DatabaseManager.CreateSqliteFile(_path));
        Assert.False(File.Exists(_path));
        journal.Delete();
        DatabaseManager.CreateSqliteFile(_path);
        using var created = DatabaseManager.Open(7, "новая", _path);
        Assert.True(RelationDbResolver.IsLinkId(created.Constructor.MountedBaseId));
    }

    // Сосед занял файл между отметкой пользователя и записью номера. Подключенная без номера общая
    // база отклоняла бы каждую правку до перезапуска — вместо этого подключение повторяется.
    [Fact]
    public void Shared_file_busy_while_its_number_is_saved_is_connected_again()
    {
        NetworkPath.ForceNetwork(_path);
        using var registry = DatabaseRegistry.Open(_primary, _app);
        using var ws = Open(registry);
        var entry = registry.Add("общая", _path);
        using (var created = DatabaseManager.Open(entry.Id, entry.Name, _path))
            created.Context.Database.ExecuteSqlRaw(
                "DELETE FROM db_meta WHERE Key='relation.base'; UPDATE db_users SET DisplayName='прежнее имя'");
        using (var neighbour = SqliteGate.NewConnection($"Data Source={_path};Pooling=False"))
        {
            neighbour.Open();
            using var command = neighbour.CreateCommand();
            command.CommandText = "BEGIN IMMEDIATE";
            var taken = false;
            // Смена имени идет в журнал, и ее коммит виден отсюда: самое время занять файл.
            void Take(string path, IReadOnlyList<ChangeBus.Change> _)
            {
                if (taken || path != _path) return;
                taken = true;
                command.ExecuteNonQuery();
            }
            ChangeBus.Committed += Take;
            try
            {
                var refused = Assert.ThrowsAny<Exception>(() =>
                    DatabaseManager.OpenRegisteredSqlite(entry.Id, entry.Name, _path, 0, null).Dispose());
                Assert.True(taken && DbHealthMonitor.IsBusyError(refused), refused.ToString());
            }
            finally { ChangeBus.Committed -= Take; }
        }
        var manager = Assert.IsType<DatabaseManager>(ws.Mount(entry));
        Assert.True(RelationDbResolver.IsLinkId(manager.Constructor.MountedBaseId));
    }

    [Fact]
    public void Closed_workspace_will_not_remount_a_database()
    {
        using var registry = DatabaseRegistry.Open(_primary, _app);
        using var ws = Open(registry);
        DatabaseManager.CreateSqliteFile(_path);
        var entry = registry.Add("повтор", _path);
        ws.CloseAll(TimeSpan.FromSeconds(10));
        Assert.Null(ws.Mount(entry));
        Assert.Empty(ws.Mounted);
    }

    public void Dispose()
    {
        NetworkPath.Forget(_path);
        foreach (var path in new[] { _app, _primary, _path, _other, _path + ".original" })
            TempDatabase.Cleanup(path);
    }
}
