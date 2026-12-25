using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Database.Repositories;
using SmartBase.Utils;

namespace SmartBase.Tests.Benchmarks;

/// <summary>Одна строка. Сначала каждый видит результат предыдущего, затем все редактируют один снимок.</summary>
internal sealed class MultiUserSameRecordScenario : IMultiUserScenario, IDisposable
{
    private const string Title = "Общая запись";
    private const string Seed = "Начало";
    private const string Guard = "2026-11-10";
    private readonly MultiUserFixture _fixture;
    private readonly int _record;
    private readonly int _baseId;
    private readonly SemaphoreSlim[] _turns;
    private readonly Barrier _phase;
    private readonly Round[] _rounds;
    // Разбивка race-attempt. Не включаем ее повторно в счетчик операций или порог p95.
    internal ConcurrentQueue<MultiUserSample> RaceTimings { get; } = new();

    private sealed class Round
    {
        public int SavedInOrder;
        public int ReadBack;
        public ConcurrentDictionary<int, bool> Race { get; } = new();
        public int Accepted => Race.Count(x => x.Value);
        public int Conflicts => Race.Count - Accepted;
    }

    internal MultiUserSameRecordScenario(MultiUserFixture fixture)
    {
        _fixture = fixture;
        using var db = DatabaseManager.Open(901, Title, fixture.Connection, provider: fixture.Options.Provider);
        var repo = db.Constructor;
        _baseId = repo.MountedBaseId;
        _record = repo.AddRecord(new DbRecord { CollectionId = fixture.SourceCollection, Title = Title }).Id!.Value;
        repo.SetFieldValue(_record, fixture.SourceText, Seed);
        repo.SetFieldValue(_record, fixture.SourceDate, Guard);
        _turns = Enumerable.Range(0, fixture.Options.Clients).Select(i => new SemaphoreSlim(i == 0 ? 1 : 0, 1)).ToArray();
        _phase = new Barrier(_turns.Length);
        _rounds = Enumerable.Range(0, fixture.Options.Rounds).Select(_ => new Round()).ToArray();
    }

    private static string Turn(int round, int client) => $"R{round + 1}-U{client + 1}";
    private string Addition(int round, int client) => $"{Turn(round, _turns.Length - 1)} +U{client + 1}";

    private bool IsPrevious(string value, int round, int id)
    {
        if (id > 0) return value == Turn(round, id - 1);
        if (round == 0) return value == Seed;
        return _rounds[round - 1].Race.Any(p => p.Value && value == Addition(round - 1, p.Key));
    }

    private string Read(ConstructorRepository repo)
    {
        var values = repo.GetFieldValues(_record);
        if (values.GetValueOrDefault(_fixture.SourceDate) != Guard)
            throw new InvalidOperationException("Изменилось соседнее поле даты");
        return values[_fixture.SourceText];
    }

    public void Execute(AppDbContext context, ConstructorRepository repo, MultiUserClient client, int round)
    {
        var id = client.Id;
        var state = _rounds[round];
        void Write(string previous, string next)
        {
            // Отдельные сеансы редактирования на том же контексте. Их нельзя сливать
            // в журнале как последовательные нажатия клавиш одного редактора.
            var editor = new ConstructorRepository(context) { Permissions = repo.Permissions, MountedBaseId = _baseId };
            if (editor.UsesQueuedCellEdits)
                editor.SaveSharedCell(_record, _fixture.SourceText, previous, next, _fixture.SourceCollection, "text");
            else
                editor.SetFieldValue(_record, _fixture.SourceText, next);
        }

        // Ожидание своего хода не входит в задержку команды базы.
        _turns[id].Wait(client.Stop);
        var old = client.Measure("turn-read", () => Read(repo));
        if (!IsPrevious(old, round, id))
            throw new InvalidOperationException("Не видна предыдущая подтвержденная правка");
        var next = Turn(round, id);
        client.Measure("turn-write", () => Write(old, next));
        Interlocked.Increment(ref state.SavedInOrder);
        client.Measure("turn-check", () =>
        {
            if (Read(repo) != next) throw new InvalidOperationException("Сразу после записи прочитано другое значение");
        });
        Interlocked.Increment(ref state.ReadBack);
        if (id + 1 < _turns.Length) _turns[id + 1].Release();
        _phase.SignalAndWait(client.Stop);

        var snapshot = client.Measure("snapshot", () => Read(repo));
        if (snapshot != Turn(round, _turns.Length - 1))
            throw new InvalidOperationException("Участники получили разные снимки общей ячейки");
        _phase.SignalAndWait(client.Stop);
        var proposed = Addition(round, id);
        state.Race[id] = client.Measure("race-attempt", () =>
        {
            var began = Stopwatch.GetTimestamp();
            try
            {
                Write(snapshot, proposed);
                RaceTimings.Enqueue(new("save-response", Stopwatch.GetElapsedTime(began).TotalMilliseconds, true));
                return true;
            }
            catch (DbUpdateConcurrencyException) when (repo.UsesQueuedCellEdits)
            {
                var replied = Stopwatch.GetTimestamp();
                // Отказ из-за пропажи записи, смены файла или схемы не равен конфликту значения.
                var current = Read(repo);
                if (current == snapshot || current == proposed
                    || ConstructorRepository.ReadRelationBaseId(context) != _baseId
                    || repo.GetRecord(_record, refresh: true)?.CollectionId != _fixture.SourceCollection
                    || !repo.GetFields(_fixture.SourceCollection).Any(f => f.Id == _fixture.SourceText && f.FieldType == "text"))
                    throw;
                RaceTimings.Enqueue(new("save-response", Stopwatch.GetElapsedTime(began, replied).TotalMilliseconds, true));
                RaceTimings.Enqueue(new("verify-conflict", Stopwatch.GetElapsedTime(replied).TotalMilliseconds, true));
                return false;
            }
        });
        if (round + 1 < _rounds.Length)
        {
            _phase.SignalAndWait(client.Stop);
            if (id == 0) _turns[0].Release();
        }
    }

    internal int Ordered => _rounds.Sum(r => r.ReadBack);
    internal int Accepted => _rounds.Sum(r => r.Accepted);
    internal int Conflicts => _rounds.Sum(r => r.Conflicts);
    internal int Overwritten { get; private set; }
    internal int HistoryRows { get; private set; }
    internal string? FinalValue { get; private set; }

    public IEnumerable<MultiUserCheck> Verify(MultiUserClient[] clients)
    {
        using var context = new AppDbContext(_fixture.Connection);
        context.ApplyPerformancePragmas();
        var repo = new ConstructorRepository(context);
        var row = repo.GetRecord(_record);
        FinalValue = Read(repo);
        yield return new("Сохранились одна запись, ее название, коллекция и соседняя дата",
            context.DbRecords.Count() == 1 && row?.Title == Title && row.CollectionId == _fixture.SourceCollection
            && context.CalendarIndex.Count() == 1 && context.CalendarIndex.Any(e => e.RecordId == _record
                && e.FieldId == _fixture.SourceDate && e.StartIso.StartsWith(Guard)));
        yield return new("Каждый участник по очереди прочитал предыдущую и свою правку",
            _rounds.All(r => r.SavedInOrder == clients.Length && r.ReadBack == clients.Length));
        yield return new("Каждое одновременное сохранение подтверждено или явно отклонено из-за конфликта",
            _rounds.All(r => r.Race.Count == clients.Length && r.Accepted > 0));

        // Порядок выхода из вызова у потоков может отличаться от порядка записи.
        // Строки журнала создаются под блокировкой общей записи. Проверяем каждый переход.
        var history = context.ChangeLog.AsNoTracking().Where(e => e.UserKey.StartsWith("client-")
                && e.Action == "update" && e.TargetType == "record" && e.TargetName == Title)
            .OrderBy(e => e.Id).Select(e => new { e.UserKey, e.Detail }).ToList();
        HistoryRows = history.Count;
        var users = clients.ToDictionary(c => MultiUserFixture.UserKey(c.Id), c => c.Id);
        var position = 0;
        var value = Seed;
        bool Transition(int id, string updated)
        {
            if (position >= history.Count) return false;
            var entry = history[position++];
            var ok = entry.UserKey == MultiUserFixture.UserKey(id)
                && entry.Detail == ChangeDetail.Value(Title, "Текст", value, updated);
            value = updated;
            return ok;
        }
        var exact = true;
        Overwritten = 0;
        for (var round = 0; round < _rounds.Length; round++)
        {
            var state = _rounds[round];
            for (var id = 0; id < state.SavedInOrder; id++)
                exact &= Transition(id, Turn(round, id));
            var pending = state.Race.Where(p => p.Value).Select(p => p.Key).ToHashSet();
            var previousAddition = false;
            while (pending.Count > 0)
            {
                if (position >= history.Count || !users.TryGetValue(history[position].UserKey, out var id)
                    || !pending.Remove(id)) { exact = false; break; }
                // В журнале должна быть именно замена одного дополнения другим.
                // Число ответов об успехе само по себе этого не доказывает.
                var replaced = Transition(id, Addition(round, id));
                if (previousAddition && replaced) Overwritten++;
                previousAddition = replaced;
                exact &= replaced;
            }
        }
        yield return new("История содержит все подтвержденные правки в порядке записи, итог совпадает с последней",
            exact && position == history.Count && value == FinalValue,
            $"переходов {position}, в журнале {history.Count}, ожидалось «{value}», прочитано «{FinalValue}»");
        yield return new("Одновременные дополнения не затерли подтвержденный ввод другого участника",
            Overwritten == 0, $"из одного снимка сохранено {Accepted}, заменено без предупреждения {Overwritten}");
    }

    public void Dispose()
    {
        _phase.Dispose();
        foreach (var turn in _turns) turn.Dispose();
    }
}
