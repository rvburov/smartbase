using Serilog;
using SmartBase.Core.Search;
using SmartBase.Database.Repositories;
using SmartBase.Utils;

namespace SmartBase.Database;

/// <summary>База, в которой ищет поиск по данным: номер, имя в пути найденного и репозиторий.</summary>
public sealed record DataSearchBase(int DbId, string Name, ConstructorRepository Repo);

/// <summary>
/// Поиск по данным всех подключенных баз (полоса заголовка, docs/developer/features/data-search.md).
/// Работает в фоне: строение баз читается при открытии панели, записи — на каждый запрос.
/// Найденные записи приходят порциями, пока их не станет больше <see cref="RecordLimit"/>.
/// </summary>
public static class DataSearchService
{
    /// <summary>Сколько записей показывает панель. Больше не ищем: панель пишет «100+», а запрос
    /// уточняют.</summary>
    public const int RecordLimit = 100;

    /// <summary>Строение всех баз. База, которую не удалось прочитать, в поиск не входит: ее
    /// ошибка уже видна в дереве, а поиск по остальным работает.</summary>
    public static SearchCatalog ReadCatalog(IReadOnlyList<DataSearchBase> bases, CancellationToken ct)
    {
        var sources = new List<SearchBaseSource>();
        foreach (var source in bases)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                sources.Add(source.Repo.ReadSearchSourceIsolated(source.DbId, source.Name, ct));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Warning(ex, "Поиск по данным: строение базы {Db:l} не прочитано", DbErrors.Display(source.Repo.DbPath));
            }
        }
        return new SearchCatalog(sources);
    }

    /// <summary>Записи под запрос во всех базах. <paramref name="onHits"/> получает порции
    /// найденного (в фоне). true — найдено больше <see cref="RecordLimit"/>, показаны первые.</summary>
    public static bool SearchRecords(IReadOnlyList<DataSearchBase> bases, SearchCatalog catalog, SearchQuery query,
                                     Action<IReadOnlyList<SearchHit>> onHits, CancellationToken ct, int limit = RecordLimit)
    {
        if (!query.IsEffective) return false;
        var found = 0;
        var more = false;
        foreach (var source in bases)
        {
            ct.ThrowIfCancellationRequested();
            if (catalog.Bases.FirstOrDefault(b => b.DbId == source.DbId) is not { } structure) continue;
            var scans = SearchPlanner.RecordScans(query, catalog, structure);
            try
            {
                source.Repo.SearchRecordsIsolated(scans, rows =>
                {
                    var hits = new List<SearchHit>();
                    foreach (var row in rows)
                    {
                        if (catalog.Record(source.DbId, row) is not { } item || SearchMatcher.Match(item, query) is not { } hit) continue;
                        if (found == limit) { more = true; break; }
                        found++;
                        hits.Add(hit);
                    }
                    if (hits.Count > 0) onHits(hits);
                    return !more;
                }, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Warning(ex, "Поиск по данным: записи базы {Db:l} не прочитаны", DbErrors.Display(source.Repo.DbPath));
            }
            if (more) break;
        }
        return more;
    }
}
