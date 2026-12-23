using SmartBase.Core.Models;

namespace SmartBase.Core.Search;

/// <summary>Подсказка к условию под курсором: что вставить вместо условия.</summary>
/// <param name="FieldType">Тип свойства — значок строки; у места — null.</param>
/// <param name="PlaceKey">Ключ места (<see cref="SearchQuery.GroupKey"/> или <see cref="SearchQuery.CollectionKey"/>); у свойства — null.</param>
public sealed record SearchSuggestion(string Label, string Hint, string? FieldType, string? PlaceKey, string Insert, int Start, int End);

/// <summary>Свойство для подсказок: название, тип, коллекция и известные значения (пункты
/// списка, люди базы). Значения других типов не перечисляются: их пришлось бы читать из всех
/// записей.</summary>
public sealed record VocabularyProperty(string Name, string FieldType, string Collection, IReadOnlyList<string> Values);

/// <summary>Место для подсказок <c>группа:</c> и <c>коллекция:</c>.</summary>
public sealed record VocabularyPlace(string Name, string Hint);

/// <summary>Словарь подсказок: свойства, группы и коллекции всех баз.</summary>
public sealed class SearchVocabulary
{
    public IReadOnlyList<VocabularyProperty> Properties { get; init; } = [];
    public IReadOnlyList<VocabularyPlace> Groups { get; init; } = [];
    public IReadOnlyList<VocabularyPlace> Collections { get; init; } = [];

    private const int MaxSuggestions = 6;
    private const int MaxProperties = 8;
    private const int MaxValueLength = 40;

    public static SearchVocabulary Build(IReadOnlyList<SearchBaseSource> bases, IReadOnlyList<SearchItem> structure)
    {
        var properties = new List<VocabularyProperty>();
        foreach (var source in bases)
            foreach (var collection in source.Collections.Where(c => c.CanView))
                foreach (var field in collection.Fields)
                {
                    IReadOnlyList<string> values = FieldTypeInfo.IsOptionList(field.FieldType) ? field.Options
                        : field.FieldType == "user" ? source.Users
                        : [];
                    properties.Add(new VocabularyProperty(field.Name, field.FieldType, collection.Name, values));
                }
        var groups = structure.Where(i => i.Kind == SearchKind.Group)
            .Select(i => new VocabularyPlace(i.Title, "группа · " + i.Info)).ToList();
        var collections = structure.Where(i => i.Kind == SearchKind.Collection)
            .Select(i => new VocabularyPlace(i.Title, "коллекция · " + (i.Groups.Count > 0 ? i.Groups[^1] : i.BaseName))).ToList();
        return new SearchVocabulary { Properties = properties, Groups = groups, Collections = collections };
    }

    /// <summary>Подсказки для условия, которое кончается у курсора: свойство и его значение после
    /// <c>[</c>, группа или коллекция после <c>группа:</c> и <c>коллекция:</c>. Обычные слова
    /// подсказок не получают: Enter у них открывает найденное.</summary>
    public IReadOnlyList<SearchSuggestion> Suggest(string? text, int caret)
    {
        var query = SearchQuery.Parse(text);
        var token = query.Tokens.FirstOrDefault(t => t.Type != SearchTokenType.Or && caret >= t.Start && caret == t.End);
        if (token is null) return [];
        var minus = token.Negate ? "-" : "";

        if (token.Type == SearchTokenType.Property && !token.Closed)
        {
            if (token.Value is null)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                return Properties
                    .Where(p => SearchMatcher.PropertyMatches(p.Name, token.Name) && seen.Add(p.Name))
                    .Take(MaxProperties)
                    .Select(p => new SearchSuggestion($"[{p.Name}:",
                        $"свойство · тип «{FieldTypeInfo.Label(p.FieldType)}» · {p.Collection}",
                        p.FieldType, null, $"{minus}[{p.Name}:", token.Start, token.End))
                    .ToList();
            }
            var matched = Properties.Where(p => SearchMatcher.PropertyMatches(p.Name, token.Name)).ToList();
            if (matched.Count == 0) return [];
            var name = matched[0].Name;
            var values = new List<(string Value, VocabularyProperty Owner)>();
            var known = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in matched)
                foreach (var value in property.Values)
                    if (value.Length <= MaxValueLength && known.Add(value)) values.Add((value, property));
            return Pick(values, v => v.Value, token.Value)
                .Select(v => new SearchSuggestion($"[{name}:{v.Value}]",
                    $"{FieldTypeInfo.Label(v.Owner.FieldType)} · {v.Owner.Collection}",
                    v.Owner.FieldType, null, $"{minus}[{name}:{v.Value}] ", token.Start, token.End))
                .ToList();
        }

        if (token.Type == SearchTokenType.Place && !(token.Quoted && token.Closed))
        {
            var places = token.Key == SearchQuery.GroupKey ? Groups : Collections;
            return Pick(places.DistinctBy(p => p.Name).ToList(), p => p.Name, token.Value)
                .Select(p => new SearchSuggestion($"{token.Key}:{SearchText.Quote(p.Name)}", p.Hint, null, token.Key,
                    $"{minus}{token.Key}:{SearchText.Quote(p.Name)} ", token.Start, token.End))
                .ToList();
        }
        return [];
    }

    // Значения, в которых есть набранная часть; уже набранное целиком не подсказывается.
    private static IEnumerable<T> Pick<T>(IReadOnlyList<T> values, Func<T, string> nameOf, string? partial)
    {
        var part = SearchText.Fold(partial);
        return values.Where(v =>
        {
            var name = SearchText.Fold(nameOf(v));
            return name.Contains(part, StringComparison.Ordinal) && name != part;
        }).Take(MaxSuggestions);
    }
}
