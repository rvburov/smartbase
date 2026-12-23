namespace SmartBase.Core.Search;

/// <summary>Колонка самой записи, в которой база ищет слово.</summary>
public enum RecordColumn { Title, CreatedBy, UpdatedBy, CreatedAt, UpdatedAt }

/// <summary>
/// Как база отбирает кандидатов в одной коллекции: по одному слову в названии, колонках записи и
/// значениях свойств, без учета вида значения. Отбор шире запроса — точное сравнение
/// (<see cref="SearchMatcher"/>) идет по прочитанным записям: слово в начале слова, даты и числа
/// в том виде, в каком их видит человек, все условия и ИЛИ.
/// </summary>
public sealed record RecordScan
{
    public required int CollectionId { get; init; }
    /// <summary>Слово отбора; null — без отбора по тексту.</summary>
    public string? Word { get; init; }
    public IReadOnlyList<RecordColumn> Columns { get; init; } = [];
    /// <summary>Свойства, значение которых хранится текстом.</summary>
    public IReadOnlyList<int> TextFields { get; init; } = [];
    /// <summary>Свойства, значение которых хранится в JSON (мультисписок, несколько файлов).</summary>
    public IReadOnlyList<int> JsonFields { get; init; } = [];
    /// <summary>Свойства, которые должны быть заполнены (<c>[Статус]</c>).</summary>
    public IReadOnlyList<int> FilledFields { get; init; } = [];
    /// <summary>Все записи коллекции: в условиях только место и исключения.</summary>
    public bool AllRecords { get; init; }
}

/// <summary>
/// План поиска записей одной базы. Для каждой группы условий (между ИЛИ) выбирается самое узкое
/// условие: значение свойства — только его свойства; иначе самое длинное слово запроса — название и
/// все значения; иначе заполненное свойство; иначе все записи коллекций, подходящих по месту.
/// Коллекции без права просмотра в план не входят.
/// </summary>
public static class SearchPlanner
{
    public static IReadOnlyList<RecordScan> RecordScans(SearchQuery query, SearchCatalog catalog, SearchBaseSource source)
    {
        var scans = new List<RecordScan>();
        foreach (var group in query.Groups)
        {
            var conditions = group.Where(SearchQuery.Active).ToList();
            if (conditions.Count == 0) continue;
            foreach (var collection in source.Collections.Where(c => c.CanView))
                if (Plan(conditions, catalog, source, collection) is { } scan) scans.Add(scan);
        }
        return scans;
    }

    private static RecordScan? Plan(List<SearchToken> conditions, SearchCatalog catalog, SearchBaseSource source,
                                    SearchCollectionSource collection)
    {
        // Место: коллекция вне группы или с чужим названием записей не дает.
        var probe = new SearchItem
        {
            Kind = SearchKind.Record, DbId = source.DbId, Id = 0, Title = "", Fields = [],
            Groups = catalog.GroupsOf(source.DbId, collection.Id), Collection = collection.Name,
        };
        foreach (var place in conditions.Where(t => t.Type == SearchTokenType.Place))
        {
            var found = SearchMatcher.PlaceTexts(probe, place.Key).Any(text => SearchText.Contains(text, place.Value));
            if (found == place.Negate) return null;
        }

        var properties = conditions.Where(t => t.Type == SearchTokenType.Property && !t.Negate).ToList();
        // Свойство условия должно быть в коллекции, иначе записи ее под условие не подходят.
        foreach (var property in properties)
            if (!TitleMatches(property.Name) && !collection.Fields.Any(f => f.Searchable && SearchMatcher.PropertyMatches(f.Name, property.Name)))
                return null;

        var valued = properties.Where(t => !string.IsNullOrEmpty(t.Value))
            .OrderByDescending(t => SearchText.LongestWord(t.Value).Length).FirstOrDefault();
        if (valued is not null)
        {
            var fields = collection.Fields.Where(f => f.Searchable && SearchMatcher.PropertyMatches(f.Name, valued.Name)).ToList();
            return Scan(collection, SearchText.LongestWord(valued.Value), fields, TitleMatches(valued.Name));
        }

        var words = conditions
            .Where(t => t.Type is SearchTokenType.Text or SearchTokenType.Phrase && !t.Negate)
            .Select(t => SearchText.LongestWord(t.Value))
            .Where(w => w.Length > 0)
            .OrderByDescending(w => w.Length)
            .ToList();
        if (words.Count > 0)
            return Scan(collection, words[0], collection.Fields.Where(f => f.Searchable).ToList(), title: true);

        var filled = properties.FirstOrDefault();
        if (filled is not null && !TitleMatches(filled.Name))
        {
            var fields = collection.Fields.Where(f => f.Searchable && SearchMatcher.PropertyMatches(f.Name, filled.Name)).ToList();
            // Колонки записи заполнены почти всегда: проще пройти все записи.
            if (fields.All(f => f.StoresText))
                return new RecordScan { CollectionId = collection.Id, FilledFields = fields.Select(f => f.Id).ToList() };
        }
        return new RecordScan { CollectionId = collection.Id, AllRecords = true };
    }

    private static bool TitleMatches(string name) => SearchMatcher.PropertyMatches(SearchCatalog.TitleName, name);

    private static RecordScan Scan(SearchCollectionSource collection, string word, List<SearchFieldSource> fields, bool title)
    {
        var columns = new List<RecordColumn>();
        if (title) columns.Add(RecordColumn.Title);
        foreach (var audit in fields.Where(f => f.IsAudit).Select(f => f.FieldType).Distinct())
            columns.Add(audit switch
            {
                "created_by" => RecordColumn.CreatedBy,
                "updated_by" => RecordColumn.UpdatedBy,
                "created_at" => RecordColumn.CreatedAt,
                _            => RecordColumn.UpdatedAt,
            });
        return new RecordScan
        {
            CollectionId = collection.Id, Word = word, Columns = columns,
            TextFields = fields.Where(f => f.StoresText && !f.StoresJson).Select(f => f.Id).ToList(),
            JsonFields = fields.Where(f => f.StoresJson).Select(f => f.Id).ToList(),
        };
    }
}
