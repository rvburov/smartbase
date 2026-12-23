namespace SmartBase.Core.Search;

/// <summary>
/// Подходит ли найденное под запрос и где совпало. Порт макета (mockup/js/search.js):
/// условия группы выполняются все, группы между ИЛИ — любая; условие свойства есть только
/// у записей; место (<c>группа:</c>, <c>коллекция:</c>) — путь в дереве.
/// </summary>
public static class SearchMatcher
{
    /// <summary>Совпадение по первой подходящей группе условий или null.</summary>
    public static SearchHit? Match(SearchItem item, SearchQuery query)
    {
        foreach (var group in query.Groups)
        {
            if (!MatchGroup(item, group)) continue;
            var (evidence, terms) = Evidence(item, group);
            return new SearchHit(item, evidence, terms, Score(item, terms));
        }
        return null;
    }

    /// <summary>Название свойства совпадает с началом: <c>[Ста</c> — «Статус».</summary>
    public static bool PropertyMatches(string fieldName, string name) =>
        SearchText.Fold(fieldName).StartsWith(SearchText.Fold(name), StringComparison.Ordinal);

    /// <summary>Тексты места: группы пути (у группы — она сама с родителями) или коллекция.</summary>
    public static IReadOnlyList<string> PlaceTexts(SearchItem item, string key) => key == SearchQuery.GroupKey
        ? item.Groups
        : item.Kind == SearchKind.Group || item.Collection.Length == 0 ? [] : [item.Collection];

    private static IEnumerable<SearchField> FieldsFor(SearchItem item, SearchToken token) => token.Type switch
    {
        SearchTokenType.Text or SearchTokenType.Phrase => item.Fields,
        // Значения свойств есть только у записей.
        SearchTokenType.Property => item.Kind == SearchKind.Record
            ? item.Fields.Where(field => PropertyMatches(field.Name, token.Name))
            : [],
        _ => PlaceTexts(item, token.Key).Select(text => new SearchField { Key = token.Key, Name = token.Key, Text = text, Hidden = true }),
    };

    private static bool Test(SearchItem item, SearchToken token)
    {
        var fields = FieldsFor(item, token);
        if (token.Type == SearchTokenType.Property && string.IsNullOrEmpty(token.Value))
            return fields.Any(field => field.Text.Trim().Length > 0);
        return fields.Any(field => field.Contains(token.Value));
    }

    private static bool MatchGroup(SearchItem item, IReadOnlyList<SearchToken> group)
    {
        var conditions = group.Where(SearchQuery.Active).ToList();
        if (conditions.Count == 0) return false;
        if (item.Kind != SearchKind.Record && conditions.Any(token => token.Type == SearchTokenType.Property)) return false;
        return conditions.All(token => Test(item, token) != token.Negate);
    }

    // Где совпало: поля со словами запроса (кроме названия — оно и так на виду) или поле условия.
    private static (IReadOnlyList<SearchField> Evidence, IReadOnlyList<string> Terms) Evidence(
        SearchItem item, IReadOnlyList<SearchToken> group)
    {
        var positive = group.Where(token => SearchQuery.Active(token) && !token.Negate && token.Type != SearchTokenType.Place).ToList();
        var terms = positive.Select(token => token.Value).OfType<string>().Where(value => value.Length > 0).Distinct().ToList();
        var found = new List<SearchField>();
        foreach (var token in positive)
        {
            foreach (var field in FieldsFor(item, token))
            {
                if (field.Hidden || field.Key == SearchField.TitleKey || field.Text.Length == 0 || found.Contains(field)) continue;
                if (string.IsNullOrEmpty(token.Value) || field.Contains(token.Value)) found.Add(field);
            }
        }
        return (found.Take(2).ToList(), terms);
    }

    // Название, начатое словом запроса, выше названия, где слово в середине.
    private static int Score(SearchItem item, IReadOnlyList<string> terms) => terms.Sum(term =>
    {
        var first = SearchText.FirstPosition(item.Title, term);
        return first == 0 ? 3 : first > 0 ? 2 : 0;
    });

    /// <summary>Порядок внутри раздела: выше счет, затем порядок дерева и таблицы.</summary>
    public static int Compare(SearchHit a, SearchHit b)
    {
        var byScore = b.Score.CompareTo(a.Score);
        return byScore != 0 ? byScore : a.Item.Order.CompareTo(b.Item.Order);
    }
}
