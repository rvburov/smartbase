using Microsoft.EntityFrameworkCore;
using SmartBase.Core.Models;

namespace SmartBase.Database.Repositories;

public partial class ConstructorRepository
{
    // Список свойств «Связь» каждой подключенной базы — в памяти окна между проходами автосвязей.
    // Раньше проход на каждую правку (свою или чужую) открывал КАЖДУЮ подключенную базу ради этого
    // списка, а у сетевой базы открытие — это файл по сети, прагмы и разбор схемы. Список меняется
    // только правкой свойств: свою ловит шина (ChangeBus.Publish), чужую — поллер (ChangePoller),
    // смену набора баз — главное окно. На случай правки мимо них проход перечитывает запись, если
    // ей больше RelationCatalogLifetime.
    // Links — какие коллекции базы ссылаются на другие базы (обновление таблиц), Targets — на какие
    // коллекции каких баз ведут ее связи (блок «Ссылаются на эту запись»).
    private sealed record RelationCatalog(long Epoch, long Generation, long ReadAt, DbField[] Fields,
                                          (int Collection, int TargetDb)[] Links,
                                          (int TargetDb, int TargetCollection)[] Targets);

    private static readonly Dictionary<string, RelationCatalog> RelationCatalogs = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, long> RelationCatalogGenerations = new(StringComparer.Ordinal);
    private static long _relationCatalogEpoch;
    private static readonly long RelationCatalogLifetimeMs = (long)TimeSpan.FromMinutes(1).TotalMilliseconds;

    /// <summary>Метка запроса списка связей в SQL (тесты считают чтения по ней).</summary>
    internal const string RelationCatalogTag = "relation-rule-list";

    /// <summary>Свойства базы могли измениться — забыть ее список связей; null — списки всех баз
    /// (сменился набор подключенных баз: вернувшаяся база могла измениться, пока ее не было).</summary>
    public static void ForgetRelationCatalog(string? dbPath = null)
    {
        lock (RelationCatalogs)
        {
            if (dbPath is null)
            {
                _relationCatalogEpoch++;
                RelationCatalogs.Clear();
                return;
            }
            RelationCatalogGenerations[dbPath] = RelationCatalogGenerations.GetValueOrDefault(dbPath) + 1;
            RelationCatalogs.Remove(dbPath);
        }
    }

    /// <summary>Коллекция базы <paramref name="dbPath"/> ссылается свойством «Связь» на базу с номером
    /// связи <paramref name="linkId"/> — по списку из памяти, без чтения. null — списка нет (проход
    /// его еще не читал или его забыли): вызывающий считает, что ссылается.</summary>
    public static bool? LinksTo(string dbPath, int collectionId, int linkId)
    {
        lock (RelationCatalogs)
            return RelationCatalogs.TryGetValue(dbPath, out var known) && known.Epoch == _relationCatalogEpoch
                ? known.Links.Contains((collectionId, linkId))
                : null;
    }

    /// <summary>У базы <paramref name="dbPath"/> есть свойство «Связь» на коллекцию
    /// <paramref name="collectionId"/> базы с номером связи <paramref name="linkId"/> — по списку из
    /// памяти, без чтения. null — списка нет или он старше RelationCatalogLifetime (проход его еще не
    /// читал, забыл или давно не перечитывал): вызывающий считает, что есть. Срок тот же, что у
    /// прохода: базу без такой связи блок «Ссылаются на эту запись» не читает вовсе, и правку свойств
    /// мимо шины и поллера он должен застать не позже прохода.</summary>
    public static bool? RefersTo(string dbPath, int linkId, int collectionId)
    {
        lock (RelationCatalogs)
            return RelationCatalogs.TryGetValue(dbPath, out var known) && known.Epoch == _relationCatalogEpoch
                   && Environment.TickCount64 - known.ReadAt < RelationCatalogLifetimeMs
                ? known.Targets.Contains((linkId, collectionId))
                : null;
    }

    // Свойства «Связь» базы: из памяти или чтением на своем подключении. cached = false — всегда
    // чтение и ничего не запоминается (API без окна, тесты).
    private static DbField[] RelationFields(string path, bool cached, int expectedBaseId)
    {
        long epoch, generation;
        lock (RelationCatalogs)
        {
            epoch = _relationCatalogEpoch;
            generation = RelationCatalogGenerations.GetValueOrDefault(path);
            if (cached && RelationCatalogs.TryGetValue(path, out var known) && known.Epoch == epoch
                && Environment.TickCount64 - known.ReadAt < RelationCatalogLifetimeMs)
                return known.Fields;
        }

        DbField[] fields;
        using (var catalog = new AppDbContext(path) { ExpectedBaseId = expectedBaseId })
            fields = catalog.DbFields.AsNoTracking().TagWith(RelationCatalogTag).Where(f => f.FieldType == "relation")
                .Select(f => new DbField { Id = f.Id, CollectionId = f.CollectionId, ConfigJson = f.ConfigJson, FieldType = "relation" })
                .ToArray();
        if (!cached) return fields;

        var foreign = fields.Select(f => (f.CollectionId, Config: RelationConfig.FromConfig(f.ConfigJson)))
            .Where(f => f.Config is { TargetDbId: > 0 }).ToArray();
        var links = foreign.Select(f => (Collection: f.CollectionId, TargetDb: f.Config!.TargetDbId)).Distinct().ToArray();
        var targets = foreign.Select(f => (TargetDb: f.Config!.TargetDbId, TargetCollection: f.Config.TargetCollectionId))
            .Distinct().ToArray();
        lock (RelationCatalogs)
        {
            // Свойства правили во время чтения: прочитанное могло этого не застать — не запоминаем.
            if (epoch == _relationCatalogEpoch && generation == RelationCatalogGenerations.GetValueOrDefault(path))
                RelationCatalogs[path] = new(epoch, generation, Environment.TickCount64, fields, links, targets);
        }
        return fields;
    }
}
