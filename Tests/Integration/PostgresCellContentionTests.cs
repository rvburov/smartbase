using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using SmartBase.Core.Models;
using SmartBase.Database.Entities;
using SmartBase.Database.Repositories;
using SmartBase.Utils;

namespace SmartBase.Tests.Integration;

public sealed class PostgresCellContentionTests
{
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stale_input_returns_while_locked_but_matching_input_is_rechecked_after_wait(bool title)
    {
        using var f = new MultiUserTestDatabase("postgres");
        var repo = f.Repo;
        var collection = SampleData.AddCollection(repo).Id!.Value;
        var record = SampleData.AddRecord(repo, collection, "Начало").Id!.Value;
        int? field = title ? null : SampleData.AddField(repo, collection, "Текст", "text").Id;
        string Read() => field is int id ? repo.GetFieldValues(record).GetValueOrDefault(id, "")
                                         : repo.GetRecord(record, refresh: true)!.Title;
        void Save(string expected, string value) =>
            repo.SaveSharedCell(record, field, expected, value, collection, title ? null : "text");

        if (!title) Save("", "Начало"); // В таблице значений еще нет строки свойства.
        Save("Начало", "Сохранено");
        var history = f.Manager.Context.ChangeLog.Count();
        Save("Начало", "Сохранено");
        Assert.Equal(history, f.Manager.Context.ChangeLog.Count());

        using var neighbor = f.OpenContext();
        using var observer = new NpgsqlConnection(f.Path);
        await observer.OpenAsync();
        using (var tx = neighbor.Database.BeginTransaction())
        {
            // Удерживаем строку внешней транзакцией, без очереди приложения.
            neighbor.Database.ExecuteSqlInterpolated($"SELECT id FROM db_records WHERE id = {record} FOR UPDATE");
            var rejected = Task.Run(() => Record.Exception(() => Save("Начало", "Мое значение")));
            var completed = await Task.WhenAny(rejected, Task.Delay(TimeSpan.FromSeconds(5)));
            tx.Rollback();
            Assert.IsType<DbUpdateConcurrencyException>(await rejected);
            Assert.Same(rejected, completed);
        }

        using (var tx = neighbor.Database.BeginTransaction())
        {
            var writer = new ConstructorRepository(neighbor);
            if (field is int id) writer.SetFieldValue(record, id, "Сосед");
            else writer.SetRecordTitle(record, "Сосед");

            // Пока чужая правка не подтверждена, исходное значение совпадает.
            // Дожидаемся настоящего ожидания блокировки, затем меняем видимую версию.
            using var blocked = new NpgsqlCommand("""
                SELECT EXISTS (SELECT 1 FROM pg_stat_activity
                    WHERE datname = current_database() AND $1 = ANY(pg_blocking_pids(pid)))
                """, observer);
            blocked.Parameters.AddWithValue(((NpgsqlConnection)neighbor.Database.GetDbConnection()).ProcessID);
            var pending = Task.Run(() => Record.Exception(() => Save("Сохранено", "Мое значение")));
            var clock = Stopwatch.StartNew();
            bool waiting = false;
            while (!pending.IsCompleted && clock.Elapsed < TimeSpan.FromSeconds(5))
            {
                if (await blocked.ExecuteScalarAsync() is true) { waiting = true; break; }
                await Task.Delay(10);
            }
            tx.Commit();
            Assert.IsType<DbUpdateConcurrencyException>(await pending);
            Assert.True(waiting, "Проверка должна попасть между предварительным чтением и блокировкой");
        }
        Assert.Equal("Сосед", Read());
        Save("Сосед", "После освобождения");
        Assert.Equal("После освобождения", Read());
    }

    [SkippableFact]
    public void Stale_rejection_and_matching_edit_both_check_revoked_access()
    {
        using var f = new MultiUserTestDatabase("postgres");
        var repo = f.Repo;
        var collection = SampleData.AddCollection(repo).Id!.Value;
        var record = SampleData.AddRecord(repo, collection, "Начало").Id!.Value;
        var user = new DbUserEntity { UserKey = "other@localhost", DisplayName = "Участник", IsApproved = true };
        f.Manager.Context.DbUsers.Add(user);
        f.Manager.Context.SaveChanges();
        using var context = f.OpenContext();
        var rights = new PermissionService(context);
        var editor = new ConstructorRepository(context) { MountedBaseId = repo.MountedBaseId, Permissions = rights };
        using (CurrentUser.ActAs(user.UserKey, user.DisplayName)) rights.Reload();
        Assert.True(rights.Can(PermAction.EditRecord, collection));
        f.Manager.Permissions.SetMask(user.Id, collection, (int)PermAction.ViewCollection);
        using (CurrentUser.ActAs(user.UserKey, user.DisplayName))
        {
            foreach (var original in new[] { "Устарело", "Начало" })
                Assert.Throws<PermissionDeniedException>(() =>
                    editor.SaveSharedCell(record, null, original, "Запрещено", collection));
        }
        Assert.Equal("Начало", repo.GetRecord(record, refresh: true)!.Title);
    }
}
