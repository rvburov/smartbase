using Microsoft.EntityFrameworkCore;
using SmartBase.Database;
using SmartBase.Utils;

namespace SmartBase.Tests.Integration;

/// <summary>Новое имя из профиля доходит до базы, которая в момент смены была занята или молчала.</summary>
public sealed class ProfileNameSyncTests : IDisposable
{
    private readonly string _app = TempDatabase.NewTempPath();
    private readonly string _primary = TempDatabase.NewTempPath();
    private readonly string _path = TempDatabase.NewTempPath();
    private readonly string _away = TempDatabase.NewTempPath();
    private readonly string _lastName = CurrentUser.LastName;
    private readonly DatabaseRegistry _registry;
    private readonly Workspace _workspace;
    private readonly DatabaseManager _second;

    public ProfileNameSyncTests()
    {
        CurrentUser.AttachStore(new FakeSettingsDatabase());
        _registry = DatabaseRegistry.Open(_primary, _app);
        _workspace = Workspace.Attach(_registry,
            DatabaseManager.Open(_registry.GetAll().Single(d => d.IsDefault).Id, "главная", _primary));
        DatabaseManager.CreateSqliteFile(_path);
        _second = _workspace.Mount(_registry.Add("вторая", _path))
            ?? throw new InvalidOperationException("База не подключилась");
    }

    [Fact]
    public async Task Name_reaches_a_busy_database_without_reconnecting()
    {
        using var neighbour = SqliteGate.NewConnection($"Data Source={_path};Pooling=False");
        neighbour.Open();
        Execute("BEGIN IMMEDIATE");
        var refused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var report = DbErrors.ReportBusy;
        DbErrors.ReportBusy = path => { if (path == _path) refused.TrySetResult(); };
        try
        {
            CurrentUser.LastName = "Первая";
            var sync = ProfileNameSync.RunAsync(_workspace);
            await refused.Task.WaitAsync(TimeSpan.FromSeconds(40));
            Assert.Equal("Первая", NameIn(_primary));   // занятая соседка остальным не мешает
            Assert.NotEqual("Первая", NameIn(_path));
            Assert.False(sync.IsCompleted);
            Execute("ROLLBACK");
            await sync.WaitAsync(TimeSpan.FromSeconds(40));
        }
        finally { DbErrors.ReportBusy = report; }

        Assert.Equal("Первая", NameIn(_path));
        Assert.Equal(1, RenamesIn(_path));

        void Execute(string sql)
        {
            using var command = neighbour.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
    }

    [Fact]
    public async Task Name_reaches_a_database_whose_file_came_back()
    {
        SqliteGate.ClearAllPools();
        File.Move(_path, _away);
        CurrentUser.LastName = "Новая";
        var sync = ProfileNameSync.RunAsync(_workspace);
        await Task.Delay(500);
        Assert.False(sync.IsCompleted);
        Assert.False(File.Exists(_path));
        File.Move(_away, _path);
        await sync.WaitAsync(TimeSpan.FromSeconds(40));
        Assert.Equal("Новая", NameIn(_path));
    }

    // Отключенной базе имя запишет следующее подключение — ждать ее незачем.
    [Fact]
    public async Task Waiting_ends_when_the_database_is_disconnected()
    {
        SqliteGate.ClearAllPools();
        File.Move(_path, _away);
        CurrentUser.LastName = "Новая";
        var sync = ProfileNameSync.RunAsync(_workspace);
        await Task.Delay(500);
        Assert.False(sync.IsCompleted);
        Workspace.Release(_workspace.Detach(_second.DbId)!);
        File.Move(_away, _path);
        await sync.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.NotEqual("Новая", NameIn(_path));
    }

    // Ошибка, которую ожидание не исправит, не повторяется до конца работы программы.
    [Fact]
    public async Task Unknown_failure_is_not_repeated()
    {
        using (var context = new AppDbContext(_path))
        {
            context.Database.OpenConnection();
            using var command = context.Database.GetDbConnection().CreateCommand();
            command.CommandText = "ALTER TABLE db_users RENAME TO db_users_gone";
            command.ExecuteNonQuery();
        }
        CurrentUser.LastName = "Новая";
        await ProfileNameSync.RunAsync(_workspace).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("Новая", NameIn(_primary));
    }

    private static string NameIn(string path)
    {
        using var context = new AppDbContext(path);
        return context.DbUsers.Single(u => u.UserKey == CurrentUser.Key).DisplayName;
    }

    private static int RenamesIn(string path)
    {
        using var context = new AppDbContext(path);
        return context.ChangeLog.Count(e => e.Action == "user.rename");
    }

    public void Dispose()
    {
        CurrentUser.LastName = _lastName;
        _workspace.Dispose();
        _registry.Dispose();
        foreach (var path in new[] { _app, _primary, _path, _away }) TempDatabase.Cleanup(path);
    }
}
