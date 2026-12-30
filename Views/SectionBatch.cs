using SmartBase.Core;
using SmartBase.Database.Repositories;

namespace SmartBase.Views;

// Календарь и задачи могут менять записи сразу в нескольких базах. Держим
// снимок выбранных подключений, иначе после ожидания работа с тем же номером
// записи может попасть в другую базу. В рабочем потоке список окна не читаем.
internal static class SectionBatch
{
    internal static Task<bool> RunAsync(string title,
        IReadOnlyList<(int DbId, string Name, ConstructorRepository Repo)> databases,
        IEnumerable<(int DbId, string Collection)> selection,
        Action<IReadOnlyDictionary<int, ConstructorRepository>, HeavyWorkQueue.BatchProgress> work)
    {
        var selected = selection.Distinct().ToArray();
        var ids = selected.Select(t => t.DbId).ToHashSet();
        var sources = databases.Where(d => ids.Contains(d.DbId)).ToDictionary(d => d.DbId);
        if (ids.Count == 0 || sources.Count != ids.Count)
            throw new InvalidOperationException("Одна из выбранных баз уже отключена.");
        var repos = sources.ToDictionary(d => d.Key, d => d.Value.Repo);
        string Label((int DbId, string Collection) item) =>
            string.IsNullOrWhiteSpace(item.Collection) ? sources[item.DbId].Name
                : $"{sources[item.DbId].Name} · {item.Collection}";
        var target = string.Join(", ", selected.Take(3).Select(Label));
        if (selected.Length > 3) target += $" и еще {selected.Length - 3}";
        bool Available() => sources.Values.All(s => databases.Any(d =>
            d.DbId == s.DbId && d.Repo == s.Repo && d.Repo.Permissions?.AccessGranted != false));
        return HeavyWorkQueue.Shared.RunBatchAsync(title, target, Available, p => work(repos, p));
    }
}
