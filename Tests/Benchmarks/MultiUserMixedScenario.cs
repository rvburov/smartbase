using Microsoft.EntityFrameworkCore;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Database.Repositories;

namespace SmartBase.Tests.Benchmarks;

/// <summary>Три способа записи в одну базу. Соседние участники начинают с разных разделов.</summary>
internal sealed class MultiUserMixedScenario : IMultiUserScenario
{
    private readonly MultiUserFixture _fixture;
    private readonly int _executor;

    internal MultiUserMixedScenario(MultiUserFixture fixture)
    {
        _fixture = fixture;
        using var db = DatabaseManager.Open(901, "Совместная работа", fixture.Connection,
            provider: fixture.Options.Provider);
        var repo = db.Constructor;
        repo.SetDateFieldVisible(fixture.SourceDate, true);
        repo.EnsureDescriptionField(fixture.SourceCollection);
        repo.SetDateFieldVisible(fixture.TargetDate, true);
        _executor = repo.EnsureTaskCollection(fixture.TargetCollection);
    }

    public void Execute(AppDbContext context, ConstructorRepository repo, MultiUserClient client, int round)
    {
        var f = _fixture;
        var tag = $"{client.Id:D4}-{round:D4}";
        var author = $"Участник {client.Id:D4}";
        var start = new DateTime(2026, 11, 1, 10, 0, 0).AddDays((client.Id + round) % 28);
        var due = new DateValue(start, start.AddHours(1), false);
        var ids = new int[3];

        for (var i = 0; i < ids.Length; i++)
        {
            var kind = (client.Id + round + i) % ids.Length;
            switch (kind)
            {
                case 0:
                    var row = client.Measure("table-create", () => repo.AddRecord(new DbRecord
                    {
                        CollectionId = f.SourceCollection, Title = "Строка " + tag,
                    }));
                    ids[0] = row.Id!.Value;
                    var text = "Ячейка " + tag;
                    client.Records.Add(ids[0], new(ids[0], f.SourceCollection, "Строка " + tag, "", "", author));
                    client.Measure("table-edit", () => repo.SetFieldValue(ids[0], f.SourceText, text));
                    client.Records[ids[0]] = client.Records[ids[0]] with { Text = text };
                    break;
                case 1:
                    var entry = client.Measure("calendar-create", () => repo.AddCalendarRecord(new CalendarRecord
                    {
                        CollectionId = f.SourceCollection, FieldId = f.SourceDate, Title = "Событие " + tag,
                        StartDt = due.Start, EndDt = due.End, AllDay = false,
                    }));
                    ids[1] = entry.Id!.Value;
                    client.Records.Add(ids[1], new(ids[1], f.SourceCollection, "Событие " + tag, "", due.ToStorage(), author));
                    break;
                case 2:
                    var task = client.Measure("task-create", () => repo.AddTaskRecord(f.TargetCollection,
                        "Задача " + tag, author, author, ConstructorRepository.TaskStatusActive, due));
                    ids[2] = task.Id!.Value;
                    client.Records.Add(ids[2], new(ids[2], f.TargetCollection, "Задача " + tag, "", due.ToStorage(), author));
                    break;
            }
        }

        // Сброс трекера исключает ответ из уже созданных объектов. Читаем на своем же подключении.
        context.ChangeTracker.Clear();
        client.Measure("session-readback", () =>
        {
            var fields = repo.GetFieldValuesBatch(ids);
            foreach (var id in ids)
            {
                var expected = client.Records[id];
                var row = repo.GetRecord(id);
                if (row?.Title != expected.Title || row.CollectionId != expected.CollectionId
                    || row.CreatedBy != author || !fields.TryGetValue(id, out var values)
                    || !MatchesValue(expected, values))
                    throw new InvalidOperationException($"Участник не прочитал свою запись {id} после сохранения");
            }
            var card = repo.GetTaskRecordsByIds(f.TargetCollection, [ids[2]]).Single();
            if (card.Id != ids[2] || !MatchesTask(client.Records[ids[2]], card))
                throw new InvalidOperationException($"Задача {ids[2]} прочитана с другими данными");
        });
        context.ChangeTracker.Clear();
    }

    private bool MatchesValue(MultiUserExpectedRecord expected, Dictionary<int, string> values) =>
        expected.Date.Length == 0
            ? values.GetValueOrDefault(_fixture.SourceText, "") == expected.Text
            : values.GetValueOrDefault(DateField(expected)) == expected.Date;

    private int DateField(MultiUserExpectedRecord expected) =>
        expected.CollectionId == _fixture.TargetCollection ? _fixture.TargetDate : _fixture.SourceDate;

    private bool MatchesTask(MultiUserExpectedRecord expected, TaskRecord task) =>
        DateValue.TryParseStorage(expected.Date, out var due) && task.Title == expected.Title
        && task.ExecFieldId == _executor && task.Executor == expected.Author && task.Assigner == expected.Author
        && task.Status == ConstructorRepository.TaskStatusActive && task.DueFieldId == _fixture.TargetDate
        && task.DueStart == due.Start && task.DueEnd == due.End && !task.AllDay;

    public IEnumerable<MultiUserCheck> Verify(MultiUserClient[] clients)
    {
        var f = _fixture;
        using var context = new AppDbContext(f.Connection);
        context.ApplyPerformancePragmas();
        var repo = new ConstructorRepository(context);
        var expected = clients.SelectMany(c => c.Records.Values).ToDictionary(r => r.Id);
        var total = f.Options.Clients * f.Options.Rounds;
        var rows = context.DbRecords.AsNoTracking().ToList();
        yield return new("У каждого участника сохранены все строки, события и задачи",
            clients.All(c => c.Records.Count == 3 * f.Options.Rounds) && rows.Count == total * 3,
            $"в базе {rows.Count}, подтверждено {expected.Count}, ожидалось {3 * total}");
        yield return new("Независимое чтение подтвердило все записи, коллекции и авторов",
            rows.Count == expected.Count && rows.All(row => expected.TryGetValue(row.Id, out var e)
                && row.Title == e.Title && row.CollectionId == e.CollectionId && row.CreatedBy == e.Author));
        var values = context.DbFieldValues.AsNoTracking().ToList().GroupBy(v => v.RecordId)
            .ToDictionary(g => g.Key, g => g.ToDictionary(v => v.FieldId, v => v.Value));
        // Создание строки и ввод текста — две команды. Если отказала вторая,
        // подтвержденная первой пустая строка должна остаться в базе.
        yield return new("Содержимое ячеек и даты совпадают с подтвержденными значениями",
            expected.Values.All(e => MatchesValue(e, values.GetValueOrDefault(e.Id) ?? [])));
        var events = context.CalendarIndex.AsNoTracking().ToList();
        var datedCount = expected.Values.Count(e => e.Date.Length != 0);
        yield return new("Календарь содержит подтвержденные события и сроки задач без потерь и повторов",
            events.Count == datedCount && events.Select(e => e.RecordId).Distinct().Count() == events.Count
            && events.All(e => expected.TryGetValue(e.RecordId, out var wanted)
                && e.CollectionId == wanted.CollectionId && e.FieldId == DateField(wanted) && !e.AllDay
                && DateValue.TryParseStorage(wanted.Date, out var date)
                && (e.StartIso, e.EndIso) == date.ToRecordColumns()),
            $"в календаре {events.Count}, подтверждено {datedCount}");
        var taskCount = expected.Values.Count(e => e.CollectionId == f.TargetCollection);
        var tasks = repo.GetTaskRecords(new HashSet<int> { f.TargetCollection }, total + 1);
        yield return new("Карточки подтвержденных задач, исполнители, сроки и статусы сохранены",
            tasks.Count == taskCount && tasks.Select(t => t.Id).Distinct().Count() == taskCount
            && tasks.All(task => task.Id is int id && expected.TryGetValue(id, out var wanted)
                && wanted.CollectionId == f.TargetCollection && MatchesTask(wanted, task)),
            $"карточек {tasks.Count}, подтверждено {taskCount}");
    }
}
