namespace SmartBase.Core.Models;

/// <summary>Размер карточки в виде «Карточки» («Настройки → Конструктор базы данных»).</summary>
public enum CardSize { Small, Medium, Large }

/// <summary>Что задает размер карточки: наименьшая ширина колонки, строки названия, сколько свойств
/// можно отметить и сколько строк занимает описание.</summary>
public sealed record CardLayout(double MinWidth, int TitleLines, int Limit, int DescriptionLines);

/// <summary>
/// Раскладка видов «Список» и «Карточки». Высота строки и карточки одна на весь вид и известна до
/// чтения записей: по ней вид считает, какие записи на экране, и создает только их и небольшой
/// запас, как таблица. Поэтому высота зависит только от настроек и числа отмеченных свойств, а не от
/// значений: длинный текст обрезается, пустое свойство места не освобождает.
/// </summary>
public static class CollectionViewLayout
{
    public const string List  = "list";
    public const string Cards = "cards";

    /// <summary>Описание под названием в списке добавляет строке столько пикселей.</summary>
    public const double ListDescriptionExtra = 14;

    // Карточка: рамка и поля 26, строка названия 18; перед свойствами отступ 10, свойство — строка 22
    // через 6, описание в N строк — N × 18 + 4.
    public const double CardChrome       = 26;
    public const double CardTitleLine    = 18;
    public const double CardBodyGap      = 10;
    public const double CardPropertyLine = 22;
    public const double CardPropertyGap  = 6;
    public const double CardTextLine     = 18;
    public const double CardTextExtra    = 4;

    /// <summary>Промежуток между карточками и поле вокруг сетки.</summary>
    public const double CardGap     = 12;
    public const double CardPadding = 16;

    public static CardLayout Card(CardSize size) => size switch
    {
        CardSize.Small => new(180, 1, 2, 1),
        CardSize.Large => new(300, 2, 6, 3),
        _              => new(220, 2, 3, 1),
    };

    /// <summary>
    /// Ширина столбца свойства в строке «Списка». Плашка самого длинного статуса («Запланировано»)
    /// и дата со временем со значком помещаются целиком. С подписями свойств (<paramref name="nameChars"/>
    /// — длина названия) прибавляется место под название; у пользователя название стоит и без
    /// подписей, поэтому оно уже в ширине.
    /// </summary>
    public static double ListColumnWidth(string fieldType, bool description, bool person, int nameChars) =>
        (description ? 240 : fieldType switch
        {
            "status" or "select"                    => 160,
            "number" or "rollup"                    => 72,
            "date" or "created_at" or "updated_at"  => 176,
            "file"                                  => 88,
            "checkbox"                              => 56,
            "date_period"                           => 120,
            _ when person                           => 176,
            _                                       => 160,
        }) + (nameChars > 0 && !person ? nameChars * 7 + 12 : 0);

    /// <summary>Высота строки списка: плотность из настроек, описание под названием прибавляет 14.</summary>
    public static double ListRowHeight(int density, bool descriptionUnder) =>
        density + (descriptionUnder ? ListDescriptionExtra : 0);

    /// <summary>Высота карточки по размеру и показанным свойствам (true — свойство-описание).</summary>
    public static double CardHeight(CardLayout card, IReadOnlyList<bool> descriptions)
    {
        var height = CardChrome + card.TitleLines * CardTitleLine;
        if (descriptions.Count == 0) return height;
        height += CardBodyGap + (descriptions.Count - 1) * CardPropertyGap;
        foreach (var description in descriptions)
            height += description ? card.DescriptionLines * CardTextLine + CardTextExtra : CardPropertyLine;
        return height;
    }

    /// <summary>Сколько карточек помещается в ряд: каждая не уже <see cref="CardLayout.MinWidth"/>,
    /// хотя бы одна.</summary>
    public static int CardColumns(double width, double minWidth)
    {
        var inner = width - 2 * CardPadding;
        if (inner <= minWidth || minWidth <= 0) return 1;
        return Math.Max(1, (int)Math.Floor((inner + CardGap) / (minWidth + CardGap)));
    }

    /// <summary>Ширина карточки, когда ряд из <paramref name="columns"/> делит ширину поровну.</summary>
    public static double CardWidth(double width, int columns) =>
        Math.Max(0, (width - 2 * CardPadding - (columns - 1) * CardGap) / Math.Max(1, columns));
}

/// <summary>
/// Какие свойства показывает строка «Списка» и «Карточка». Название показано всегда; остальные
/// человек отмечает окном у кнопки навбара, отдельно для каждого вида. Пока выбора нет, вид
/// показывает стандарт — статус и дату. Порядок — как у столбцов таблицы, а не как отмечали. Если
/// предел из настроек меньше отмеченного, видны первые по этому порядку, а выбор хранится целиком:
/// предел вернули — вернулись и свойства.
/// </summary>
public static class CollectionViewProperties
{
    /// <summary>Свойства в списке: до 3 или до 5.</summary>
    public static readonly int[] ListLimits = [3, 5];

    /// <summary>Стандарт без выбора: первое свойство «Статус» (нет его — первый «Список») и первая
    /// «Дата» по порядку свойств.</summary>
    public static IReadOnlyList<string> Defaults(IReadOnlyList<DbField> fields)
    {
        var ordered = fields.Where(f => f.Id.HasValue).OrderBy(f => f.Position).ThenBy(f => f.Id).ToList();
        var status = ordered.FirstOrDefault(f => f.FieldType == "status") ?? ordered.FirstOrDefault(f => f.FieldType == "select");
        var date = ordered.FirstOrDefault(f => f.FieldType == "date");
        return new[] { status, date }.OfType<DbField>().Select(f => f.Id!.Value.ToString()).ToList();
    }

    /// <summary>Что из <paramref name="options"/> (столбцы в порядке таблицы) показать: отмеченное или
    /// стандарт, не больше предела.</summary>
    public static IReadOnlyList<string> Shown(IReadOnlyList<string> options, IReadOnlySet<string>? chosen,
                                              IReadOnlyList<string> defaults, int limit)
    {
        var pick = chosen ?? defaults.ToHashSet();
        return options.Where(pick.Contains).Take(Math.Max(0, limit)).ToList();
    }

    /// <summary>Новый выбор после щелчка по свойству в окне: правка начинается с того, что видно. null —
    /// больше предела отметить нельзя.</summary>
    public static IReadOnlyList<string>? Toggle(IReadOnlyList<string> options, IReadOnlyList<string> shown,
                                                string key, bool on, int limit)
    {
        var next = on ? shown.Append(key).Distinct().ToList() : shown.Where(k => k != key).ToList();
        if (next.Count > limit) return null;
        return options.Where(next.Contains).ToList();
    }
}

/// <summary>
/// Текст значения в строке «Списка» и на «Карточке» — в одну строку, как в ячейке таблицы, но
/// короче: файлы — числом, люди — фамилией с инициалами. Описание приходит уже без разметки.
/// </summary>
public static class CollectionViewText
{
    /// <summary>Видимый текст значения свойства; пусто — значения нет.</summary>
    public static string Value(string fieldType, string? raw, NumberFormat numberFormat, string separator)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var text = fieldType switch
        {
            "file" => FileValue.ReadPaths(raw).Count is var count and > 0 ? Files(count) : "",
            "user" or "created_by" or "updated_by" => ShortName(raw),
            "created_at" or "updated_at" or "lookup" or "rollup" or "date_period"
                => FieldTypeInfo.FormatComputedDisplay(raw, fieldType),
            _ => CellDisplayText.Of(fieldType, raw, numberFormat, separator),
        };
        return OneLine(text);
    }

    /// <summary>«Иванов Алексей Сергеевич» → «Иванов А. С.»; одно слово остается как есть.</summary>
    public static string ShortName(string? name)
    {
        var parts = (name ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "";
        return string.Join(" ", parts.Take(1).Concat(parts.Skip(1).Select(p => char.ToUpperInvariant(p[0]) + ".")));
    }

    /// <summary>«1 файл», «3 файла», «5 файлов».</summary>
    public static string Files(int count)
    {
        var tens = count % 100;
        var units = count % 10;
        var word = tens is > 10 and < 20 ? "файлов" : units == 1 ? "файл" : units is > 1 and < 5 ? "файла" : "файлов";
        return $"{count} {word}";
    }

    /// <summary>Переносы и повторы пробелов — одним пробелом: строка списка и карточки однострочная,
    /// кроме описания, а у него строки задает ширина.</summary>
    public static string OneLine(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var builder = new System.Text.StringBuilder(text.Length);
        var space = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c)) { space = builder.Length > 0; continue; }
            if (space) builder.Append(' ');
            space = false;
            builder.Append(c);
        }
        return builder.ToString();
    }
}
