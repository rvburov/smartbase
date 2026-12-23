using System.Text;
using System.Text.RegularExpressions;

namespace SmartBase.Core.Search;

/// <summary>
/// Сравнение текста в поиске по данным (полоса заголовка, <see cref="SearchQuery"/>). Регистр и
/// буква «е с точками» не важны. Слово запроса из букв совпадает только с началом слова: «план»
/// находит «План.txt», но не «Запланировано». Число или знак ищутся в любом месте: «024» находит
/// «ПР-024.07». Те же правила у макета (mockup/js/search.js), по ним он согласован с хозяином.
///
/// Свертка сохраняет длину строки: позиции совпадений в свернутом тексте — позиции в исходном,
/// по ним панель подсвечивает найденное.
/// </summary>
public static partial class SearchText
{
    // Буква «е с точками» записана кодом: в текстах проекта ее нет, а в данных и запросе она возможна.
    private const char Yo = '\u0451';
    private const char Ye = '\u0435';

    /// <summary>Текст для сравнения: строчные буквы, «е с точками» как «е». Длина прежняя.</summary>
    public static string Fold(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return string.Create(text.Length, text, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                var lower = char.ToLowerInvariant(source[i]);
                span[i] = lower == Yo ? Ye : lower;
            }
        });
    }

    /// <summary>Буква или цифра: граница слова — любой другой знак.</summary>
    public static bool IsWordChar(char c) => char.IsLetter(c) || char.IsNumber(c);

    /// <summary>Где в <paramref name="text"/> найдено слово запроса (позиции начала, по возрастанию).</summary>
    public static List<int> Positions(string? text, string? term)
    {
        var found = new List<int>();
        var needle = Fold(term);
        if (needle.Length == 0 || string.IsNullOrEmpty(text)) return found;
        var folded = Fold(text);
        var anywhere = !char.IsLetter(needle[0]);
        for (var at = folded.IndexOf(needle, StringComparison.Ordinal); at >= 0;
             at = at + 1 < folded.Length ? folded.IndexOf(needle, at + 1, StringComparison.Ordinal) : -1)
            if (anywhere || at == 0 || !IsWordChar(folded[at - 1])) found.Add(at);
        return found;
    }

    /// <summary>Первое совпадение или -1.</summary>
    public static int FirstPosition(string? text, string? term)
    {
        var positions = Positions(text, term);
        return positions.Count > 0 ? positions[0] : -1;
    }

    public static bool Contains(string? text, string? term) => FirstPosition(text, term) >= 0;

    /// <summary>Самое длинное слово условия (буквы и цифры подряд) — по нему база отбирает
    /// кандидатов. В слове нет дефисов и точек, поэтому варианты регистра «план», «План», «ПЛАН»
    /// находят и «План-график». Условие без букв и цифр берется целиком.</summary>
    public static string LongestWord(string? term)
    {
        var text = term ?? "";
        var best = "";
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var inWord = i < text.Length && IsWordChar(text[i]);
            if (inWord && start < 0) start = i;
            if (!inWord && start >= 0)
            {
                if (i - start > best.Length) best = text[start..i];
                start = -1;
            }
        }
        return best.Length > 0 ? best : text.Trim();
    }

    /// <summary>Пробелы и переводы строк подряд — один пробел: строка панели однострочная.</summary>
    public static string Collapse(string? text) =>
        string.IsNullOrEmpty(text) ? "" : Whitespace().Replace(text, " ").Trim();

    /// <summary>Отрезок текста вокруг первого совпадения, чтобы оно было видно в одной строке.
    /// Разрезанные края слов отбрасываются, на месте отрезанного — многоточие.</summary>
    public static string Snippet(string? text, IReadOnlyList<string> terms, int width = 90)
    {
        var plain = text ?? "";
        var first = int.MaxValue;
        foreach (var term in terms)
        {
            var at = FirstPosition(plain, term);
            if (at >= 0 && at < first) first = at;
        }
        if (first == int.MaxValue) first = 0;
        if (plain.Length <= width) return plain;
        var start = Math.Max(0, Math.Min(first - (int)Math.Round(width / 3.0, MidpointRounding.AwayFromZero), plain.Length - width));
        var end = start + width;
        var cut = plain.Substring(start, width);
        if (start > 0) cut = LeadingPart().Replace(cut, "", 1);
        if (end < plain.Length) cut = TrailingPart().Replace(cut, "", 1);
        return (start > 0 ? "\u2026" : "") + cut + (end < plain.Length ? "\u2026" : "");
    }

    /// <summary>Участки текста, совпавшие со словами запроса: начало и конец, без пересечений.</summary>
    public static List<(int Start, int End)> Highlights(string? text, IEnumerable<string> terms)
    {
        var ranges = new List<(int Start, int End)>();
        foreach (var term in terms)
        {
            var length = Fold(term).Length;
            if (length == 0) continue;
            foreach (var at in Positions(text, term)) ranges.Add((at, at + length));
        }
        ranges.Sort((a, b) => a.Start.CompareTo(b.Start));
        var merged = new List<(int Start, int End)>();
        foreach (var range in ranges)
        {
            if (merged.Count > 0 && range.Start <= merged[^1].End)
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, range.End));
            else merged.Add(range);
        }
        return merged;
    }

    /// <summary>Значение в кавычках, если в нем пробел: так его можно вставить в запрос.</summary>
    public static string Quote(string value) =>
        value.Any(char.IsWhiteSpace) ? "\"" + value + "\"" : value;

    /// <summary>Варианты регистра слова для отбора в базе: строчные, с прописной и все прописные.
    /// Встроенное сравнение SQLite различает регистр кириллицы, а функция на каждую строку
    /// дороже: варианты сравниваются в самой базе.</summary>
    public static IReadOnlyList<string> CaseVariants(string folded)
    {
        if (folded.Length == 0) return [];
        var title = new StringBuilder(folded);
        title[0] = char.ToUpperInvariant(title[0]);
        return new[] { folded, title.ToString(), folded.ToUpperInvariant() }.Distinct(StringComparer.Ordinal).ToList();
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"^\S*\s")]
    private static partial Regex LeadingPart();

    [GeneratedRegex(@"\s\S*$")]
    private static partial Regex TrailingPart();
}
