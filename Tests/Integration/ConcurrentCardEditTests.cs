using Microsoft.EntityFrameworkCore;
using SmartBase.Core.Models;
using SmartBase.Database.Repositories;
using SmartBase.ViewModels.ConstructorDb;

namespace SmartBase.Tests.Integration;

public sealed class ConcurrentCardEditTests
{
    private static readonly DateTime Day = new(2026, 11, 10);
    private static readonly DateValue Due = new(Day.AddHours(9), Day.AddHours(10), false);

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("sqlite-shared")]
    [InlineData("postgres")]
    public void Task_merges_independent_changes_and_rejects_a_conflicting_edit_atomically(string profile)
    {
        using var f = new MultiUserTestDatabase(profile);
        var collection = SampleData.AddCollection(f.Repo, "Работы").Id!.Value;
        var task = f.Repo.AddTaskRecord(collection, "До", "Первый", "Автор",
            ConstructorRepository.TaskStatusActive, Due);
        var id = task.Id!.Value;
        using var ctx = f.OpenContext();
        var other = new ConstructorRepository(ctx);
        TaskRecord Read() => other.GetTaskRecordsByIds(collection, [id]).Single();

        var opened = Read();
        var dialog = opened.Copy().TrackEdits(opened);
        task.Title = "После";
        task.Executor = "Второй";
        task.DueStart = Due.Start.AddDays(1);
        task.DueEnd = Due.End.AddDays(1);
        f.Repo.UpdateTaskRecord(task);
        dialog.Description = "Из окна";
        other.UpdateTaskRecord(dialog);
        var merged = Read();
        Assert.Equal("После", merged.Title);
        Assert.Equal("Второй", merged.Executor);
        Assert.Equal("Из окна", merged.Description);
        Assert.Equal(task.DueStart, merged.DueStart);
        Assert.Equal(task.DueEnd, merged.DueEnd);

        // Повторная правка отталкивается от принятой версии. При конфликте срока
        // не должны примениться даже независимые поля этой же команды.
        dialog.Description = "Второй ввод";
        other.UpdateTaskRecord(dialog);
        f.Repo.SetFieldValue(id, task.DueFieldId!.Value, Due.ToStorage());
        dialog.Title = "Отклоненное название";
        dialog.DueStart = Day.AddDays(3);
        dialog.DueEnd = Day.AddDays(4);
        Assert.Throws<DbUpdateConcurrencyException>(() => other.UpdateTaskRecord(dialog));
        var after = Read();
        Assert.Equal("После", after.Title);
        Assert.Equal("Второй ввод", after.Description);
        Assert.Equal(Due.Start, after.DueStart);
        Assert.Equal("Отклоненное название", dialog.Title);
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("sqlite-shared")]
    [InlineData("postgres")]
    public void Same_event_keeps_other_fields_and_only_one_of_eight_competing_titles(string profile)
    {
        using var f = new MultiUserTestDatabase(profile);
        var collection = SampleData.AddCollection(f.Repo, "Встречи").Id!.Value;
        var entry = f.Repo.AddCalendarRecord(new CalendarRecord
        {
            Title = "Встреча", CollectionId = collection, StartDt = Due.Start, EndDt = Due.End,
        });
        CalendarRecord Read(ConstructorRepository repo) =>
            repo.GetCalendarRecordsByRange(Day, Day.AddDays(3)).Single(r => r.Id == entry.Id);
        using var ctx = f.OpenContext();
        var other = new ConstructorRepository(ctx);
        var moved = Read(other);
        var edited = Read(f.Repo);
        moved.StartDt = Due.Start.AddDays(1);
        moved.EndDt = Due.End.AddDays(1);
        other.UpdateCalendarRecord(moved);
        edited.Description = "Зал";
        f.Repo.UpdateCalendarRecord(edited);
        Assert.Equal(moved.StartDt, Read(other).StartDt);
        Assert.Equal("Зал", Read(other).Description);

        var copies = new CalendarRecord[8];
        int winner = -1, conflicts = 0;
        MultiUserTestDatabase.RunClients(f, copies.Length, (repo, _, client) =>
        {
            copies[client].Title = $"Встреча {client}";
            try
            {
                repo.UpdateCalendarRecord(copies[client]);
                Assert.Equal(-1, Interlocked.Exchange(ref winner, client));
            }
            catch (DbUpdateConcurrencyException) { Interlocked.Increment(ref conflicts); }
        }, beforeStart: (repo, _, client) => copies[client] = Read(repo));
        Assert.Equal(7, conflicts);
        Assert.Equal($"Встреча {winner}", Read(other).Title);
        Assert.Equal("Зал", Read(other).Description);
        Assert.Equal(moved.StartDt, Read(other).StartDt);
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("sqlite-shared")]
    [InlineData("postgres")]
    public async Task Stale_card_retains_input_and_conflict_does_not_clear_either_date(string profile)
    {
        using var f = new MultiUserTestDatabase(profile);
        var collection = SampleData.AddCollection(f.Repo, "План").Id!.Value;
        var row = f.Repo.AddCalendarRecord(new CalendarRecord
        {
            Title = "До", CollectionId = collection, StartDt = Due.Start, EndDt = Due.End,
        });
        var id = row.Id!.Value;
        var oldField = row.FieldId;
        var another = f.Repo.AddField(new DbField { CollectionId = collection, Name = "Другая дата",
            FieldType = "date", IsCalStart = true, Position = 5000 }).Id!.Value;
        var pending = row.Copy().TrackEdits(row);
        pending.FieldId = another;
        pending.Title = "Моя версия";
        using var ctx = f.OpenContext();
        var other = new ConstructorRepository(ctx);
        other.SetRecordTitle(id, "Сосед");
        try
        {
            Assert.False(await SharedCellEdits.SaveCardAsync(f.Repo, id, "Календарь", pending.Title,
                writer => writer.UpdateCalendarRecord(pending)));
            var draft = Assert.Single(SharedCellEdits.Unconfirmed(), d => d.Path == f.Path);
            Assert.Equal("Моя версия", draft.Value);
            Assert.False(SharedCellEdits.Retry(f.Repo, draft));
            Assert.Equal("Сосед", other.GetRecord(id, refresh: true)!.Title);
            Assert.Equal(Due.ToStorage(), other.GetFieldValues(id)[oldField]);
            Assert.False(other.GetFieldValues(id).ContainsKey(another));
            if (profile == "postgres")
            {
                Assert.DoesNotContain("Host=", draft.Address, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Password=", draft.DisplayPath, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Password=", draft.ToString(), StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            foreach (var draft in SharedCellEdits.Unconfirmed().Where(d => d.Path == f.Path))
                SharedCellEdits.Discard(draft);
        }

        var fresh = other.GetCalendarRecordsByRange(Day, Day.AddDays(1)).Single();
        fresh.FieldId = another;
        other.UpdateCalendarRecord(fresh);
        Assert.Equal(Due.ToStorage(), other.GetFieldValues(id)[another]);
        Assert.True(string.IsNullOrEmpty(other.GetFieldValues(id).GetValueOrDefault(oldField)));
    }
}
