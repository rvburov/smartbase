namespace SmartBase.Core.Search;

/// <summary>Вид условия запроса.</summary>
public enum SearchTokenType
{
    /// <summary>Слово.</summary>
    Text,
    /// <summary>Фраза в кавычках.</summary>
    Phrase,
    /// <summary>Место в дереве: <c>группа:</c> или <c>коллекция:</c>.</summary>
    Place,
    /// <summary>Свойство записи: <c>[Статус:В работе]</c> или <c>[Статус]</c>.</summary>
    Property,
    /// <summary>Разделитель вариантов «ИЛИ».</summary>
    Or,
}

/// <summary>Условие запроса. Начало и конец в строке нужны подсказкам: подсказка заменяет
/// условие под курсором.</summary>
public sealed record SearchToken
{
    public required SearchTokenType Type { get; init; }
    public bool Negate { get; init; }
    /// <summary>Слово, фраза, место или значение свойства; у <c>[Статус]</c> — null.</summary>
    public string? Value { get; init; }
    /// <summary>Название свойства (часть, с начала).</summary>
    public string Name { get; init; } = "";
    /// <summary>Ключ места: <see cref="SearchQuery.GroupKey"/> или <see cref="SearchQuery.CollectionKey"/>.</summary>
    public string Key { get; init; } = "";
    public bool Quoted { get; init; }
    /// <summary>Кавычка или скобка закрыта.</summary>
    public bool Closed { get; init; } = true;
    public int Start { get; init; }
    public int End { get; init; }
}

/// <summary>
/// Запрос поиска по данным, как в поиске программ для заметок: слова, "фраза", -исключение, ИЛИ,
/// группа:, коллекция: и [свойство:значение]. Условия одной группы должны выполниться все,
/// группы между ИЛИ — любая. Разбор повторяет макет (mockup/js/search.js).
/// </summary>
public sealed class SearchQuery
{
    public const string GroupKey = "группа";
    public const string CollectionKey = "коллекция";
    private static readonly string[] PlaceKeys = [GroupKey, CollectionKey];

    public string Text { get; }
    public IReadOnlyList<SearchToken> Tokens { get; }
    /// <summary>Группы условий между ИЛИ.</summary>
    public IReadOnlyList<IReadOnlyList<SearchToken>> Groups { get; }

    private SearchQuery(string text, List<SearchToken> tokens, List<List<SearchToken>> groups)
    {
        Text = text;
        Tokens = tokens;
        Groups = groups;
    }

    /// <summary>Хотя бы одно условие дописано: запросу есть что отбирать.</summary>
    public bool IsEffective => Groups.Any(group => group.Any(Active));

    /// <summary>Недописанное условие (<c>коллекция:</c>, <c>[Ста</c>, <c>[Статус:</c>) пока ничего
    /// не отбирает: оно ждет подсказки. <c>[Статус]</c> и <c>[Статус:]</c> — свойство заполнено.</summary>
    public static bool Active(SearchToken token) => token.Type == SearchTokenType.Property
        ? token.Name.Length > 0 && (token.Closed || !string.IsNullOrEmpty(token.Value))
        : !string.IsNullOrEmpty(token.Value);

    public static SearchQuery Parse(string? query)
    {
        var text = query ?? "";
        var tokens = new List<SearchToken>();
        var index = 0;

        (string Value, bool Quoted, bool Closed) ReadValue()
        {
            if (index < text.Length && text[index] == '"')
            {
                var close = text.IndexOf('"', index + 1);
                var value = text[(index + 1)..(close < 0 ? text.Length : close)];
                index = close < 0 ? text.Length : close + 1;
                return (value, true, close >= 0);
            }
            var start = index;
            while (index < text.Length && !char.IsWhiteSpace(text[index])) index++;
            return (text[start..index], false, true);
        }

        while (index < text.Length)
        {
            if (char.IsWhiteSpace(text[index])) { index++; continue; }
            var start = index;
            var negate = false;
            if (text[index] == '-' && index + 1 < text.Length && !char.IsWhiteSpace(text[index + 1]))
            {
                negate = true;
                index++;
            }
            if (text[index] == '[')
            {
                var close = text.IndexOf(']', index);
                var inner = text[(index + 1)..(close < 0 ? text.Length : close)];
                index = close < 0 ? text.Length : close + 1;
                var colon = inner.IndexOf(':');
                var name = (colon < 0 ? inner : inner[..colon]).Trim();
                string? value = null;
                if (colon >= 0)
                {
                    value = inner[(colon + 1)..].Trim();
                    if (value.StartsWith('"')) value = value[1..];
                    if (value.EndsWith('"')) value = value[..^1];
                }
                tokens.Add(new SearchToken
                {
                    Type = SearchTokenType.Property, Negate = negate, Name = name, Value = value,
                    Closed = close >= 0, Start = start, End = index,
                });
                continue;
            }
            var letters = index;
            while (letters < text.Length && char.IsLetter(text[letters])) letters++;
            if (letters > index && letters < text.Length && text[letters] == ':'
                && PlaceKeys.Contains(text[index..letters].ToLowerInvariant()))
            {
                var key = text[index..letters].ToLowerInvariant();
                index = letters + 1;
                var (value, quoted, closed) = index >= text.Length || char.IsWhiteSpace(text[index])
                    ? ("", false, true)
                    : ReadValue();
                tokens.Add(new SearchToken
                {
                    Type = SearchTokenType.Place, Negate = negate, Key = key, Value = value,
                    Quoted = quoted, Closed = closed, Start = start, End = index,
                });
                continue;
            }
            var read = ReadValue();
            if (!negate && !read.Quoted && read.Value is "ИЛИ" or "OR")
            {
                tokens.Add(new SearchToken { Type = SearchTokenType.Or, Start = start, End = index });
                continue;
            }
            if (read.Value.Length > 0)
                tokens.Add(new SearchToken
                {
                    Type = read.Quoted ? SearchTokenType.Phrase : SearchTokenType.Text, Negate = negate,
                    Value = read.Value, Quoted = read.Quoted, Closed = read.Closed, Start = start, End = index,
                });
        }

        var groups = new List<List<SearchToken>> { new() };
        foreach (var token in tokens)
        {
            if (token.Type == SearchTokenType.Or)
            {
                if (groups[^1].Count > 0) groups.Add([]);
                continue;
            }
            groups[^1].Add(token);
        }
        if (groups[^1].Count == 0 && groups.Count > 1) groups.RemoveAt(groups.Count - 1);
        return new SearchQuery(text, tokens, groups);
    }
}
