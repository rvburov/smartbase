using Microsoft.EntityFrameworkCore;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Database.Entities;
using SmartBase.Database.Repositories;

namespace SmartBase.Tests.Integration;

public sealed class CalendarRecoveryTests
{
    private const int Count = 1100;
    private static readonly DateTime Day = new(2026, 10, 14);
    private static readonly DateValue Value = new(Day.AddHours(8), Day.AddHours(9), false);

    private static (int Field, List<int> Ids) Legacy(MultiUserTestDatabase database, bool active)
    {
        var repo = database.Repo;
        var collection = SampleData.AddCollection(repo).Id!.Value;
        var field = SampleData.AddCalendarDateField(repo, collection).Id!.Value;
        if (!active) repo.SetDateFieldVisible(field, false);
        var value = Value.ToStorage();
        var ids = repo.BulkAddRecords(collection, [field], Enumerable.Range(0, Count)
            .Select(i => new BulkRecordRow($"Запись {i}", [value])), Count, default);
        using var ctx = database.OpenContext();
        ctx.CalendarIndex.Where(row => row.FieldId == field).ExecuteDelete();
        ctx.DbRecords.Where(row => row.CollectionId == collection).ExecuteUpdate(s => s
            .SetProperty(row => row.StartDt, (string?)null).SetProperty(row => row.EndDt, (string?)null));
        return (field, ids);
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public void Interrupted_calendar_migration_resumes_without_overwriting_other_clients(string provider)
    {
        using var database = new MultiUserTestDatabase(provider);
        var (field, ids) = Legacy(database, true);
        using (var worker = database.OpenContext())
        {
            var first = new ConstructorRepository(worker);
            Assert.Throws<OperationCanceledException>(() => first.MigrateAndBackfillCalendarDates((done, total) =>
            {
                if (done > 0 && done < total) throw new OperationCanceledException();
            }));
            Assert.InRange(worker.CalendarIndex.Count(), 1, Count - 1);
            Assert.Empty(worker.ChangeTracker.Entries<DbRecordEntity>());
        }

        var next = new DateValue(Day.AddDays(2), Day.AddDays(3), true);
        database.Repo.SetFieldValue(ids[^1], field, next.ToStorage());
        database.Repo.DeleteRecord(ids[0]);
        using var ctx = database.OpenContext();
        var retry = new ConstructorRepository(ctx);
        retry.MigrateAndBackfillCalendarDates();
        Assert.Empty(ctx.ChangeTracker.Entries<DbRecordEntity>());
        Assert.Equal(Count - 1, ctx.CalendarIndex.Count());
        Assert.Equal(Count - 1, ctx.DbRecords.Count(r => r.StartDt != null));
        int changed = ids[^1];
        Assert.Equal(next.ToRecordColumns().StartIso, ctx.CalendarIndex.Single(x => x.RecordId == changed).StartIso);
        Assert.Equal(Count - 2, retry.GetCalendarDayCountsByRange(Day, Day.AddDays(1), null).Sum(d => d.Count));
        retry.MigrateAndBackfillCalendarDates((_, _) => Assert.Fail("Повторное построение календаря при входе"));
    }

    private sealed class StopAfterBatch : IProgress<int>
    {
        public void Report(int done)
        {
            if (done > 0 && done < Count) throw new OperationCanceledException();
        }
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public async Task Interrupted_calendar_field_resumes_even_when_the_calendar_has_other_data(string provider)
    {
        using var database = new MultiUserTestDatabase(provider);
        var (field, _) = Legacy(database, false);
        var repo = database.Repo;
        var other = SampleData.AddCollection(repo, "Другая коллекция").Id!.Value;
        var otherField = SampleData.AddCalendarDateField(repo, other).Id!.Value;
        var record = SampleData.AddRecord(repo, other).Id!.Value;
        repo.SetFieldValue(record, otherField, Value.ToStorage());
        Assert.True(repo.SetDateFieldVisible(field, true));
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            repo.FillCalendarIndexForFieldAsync(field, new StopAfterBatch()));
        using var ctx = database.OpenContext();
        Assert.InRange(ctx.CalendarIndex.Count(r => r.FieldId == field), 1, Count - 1);
        var retry = new ConstructorRepository(ctx);
        retry.MigrateAndBackfillCalendarDates();
        Assert.Equal(Count, ctx.CalendarIndex.Count(r => r.FieldId == field));
        Assert.Equal(Count + 1, retry.GetCalendarDayCountsByRange(Day, Day.AddDays(1), null).Sum(d => d.Count));
        retry.MigrateAndBackfillCalendarDates((_, _) => Assert.Fail("Повторная заливка даты при входе"));
    }

    [SkippableFact]
    public void Current_postgres_schema_does_not_request_an_exclusive_migration_lock()
    {
        using var database = new MultiUserTestDatabase("postgres");
        using var neighbor = database.OpenContext();
        using var tx = neighbor.Database.BeginTransaction();
        // Чтение истории оставляет ACCESS SHARE. Обычной проверке наличия миграций
        // оно не мешает, но безусловный вызов Migrate пытается взять ACCESS EXCLUSIVE.
        neighbor.Database.ExecuteSqlRaw("LOCK TABLE \"__EFMigrationsHistory\" IN ACCESS SHARE MODE");
        var options = new Npgsql.NpgsqlConnectionStringBuilder(database.Path) { Options = "-c lock_timeout=750ms" };
        using var user = DatabaseManager.Open(12, "Повторное подключение", options.ConnectionString, "postgres");
        Assert.Equal(database.Repo.MountedBaseId, user.Constructor.MountedBaseId);
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public async Task Calendar_migration_waits_for_heavy_work_but_an_up_to_date_base_does_not(string provider)
    {
        using var database = new MultiUserTestDatabase(provider);
        var (field, _) = Legacy(database, true);
        database.Manager.WaitMaintenance();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = await SmartBase.Core.HeavyWorkQueue.Shared.EnterAsync("Проверка очереди", "Запись");
        Assert.NotNull(first);
        Task<int> Connect() => Task.Run(() =>
        {
            using var mounted = DatabaseManager.Open(12, "Проверка даты", database.Path, provider,
                (name, _) => { if (name.StartsWith("В очереди", StringComparison.Ordinal)) waiting.TrySetResult(); });
            return mounted.Context.CalendarIndex.Count(x => x.FieldId == field);
        });
        var start = Connect();
        try
        {
            var signal = await Task.WhenAny(waiting.Task, start).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Same(waiting.Task, signal);
            Assert.False(start.IsCompleted);
            using var read = database.OpenContext();
            Assert.False(read.CalendarIndex.Any());
        }
        finally { first.Dispose(); }
        Assert.Equal(Count, await start.WaitAsync(TimeSpan.FromSeconds(30)));
        using var hold = await SmartBase.Core.HeavyWorkQueue.Shared.EnterAsync("Проверка очереди", "Повтор");
        Assert.Equal(Count, await Connect().WaitAsync(TimeSpan.FromSeconds(15)));
    }

    [Fact]
    public void Clean_calendar_summary_does_not_request_a_writer_lock_at_mount()
    {
        using var database = new MultiUserTestDatabase("sqlite-shared");
        database.Manager.WaitMaintenance();
        using var ctx = database.OpenContext();
        ctx.Database.OpenConnection();
        ctx.Database.ExecuteSqlRaw("PRAGMA query_only=ON");
        try { new ConstructorRepository(ctx).TidyCalendarDayCounts(); }
        finally { ctx.Database.ExecuteSqlRaw("PRAGMA query_only=OFF"); }
    }
}
