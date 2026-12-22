using SmartBase.Core.Models;

namespace SmartBase.Tests.Unit;

/// <summary>
/// Раскладка «Списка» и «Карточек» (Core/Models/CollectionViewLayout.cs): высоты, которые вид
/// знает до чтения записей, выбор показанных свойств и их текст. Те же числа у макета
/// (mockup/js/screens.js, cardHeight) — расхождение значило бы, что программа и макет рисуют разное.
/// </summary>
public sealed class CollectionViewLayoutTests
{
    [Theory]
    [InlineData(CardSize.Small, 180, 1, 2, 1)]
    [InlineData(CardSize.Medium, 220, 2, 3, 1)]
    [InlineData(CardSize.Large, 300, 2, 6, 3)]
    public void Card_sizes_match_the_settings_text(CardSize size, double width, int titleLines, int limit, int descriptionLines)
    {
        Assert.Equal(new CardLayout(width, titleLines, limit, descriptionLines), CollectionViewLayout.Card(size));
    }

    // Рамка и поля 26, строка названия 18; перед свойствами 10, свойство 22 через 6, описание N × 18 + 4.
    [Fact]
    public void Card_height_depends_only_on_size_and_shown_properties()
    {
        var medium = CollectionViewLayout.Card(CardSize.Medium);
        Assert.Equal(62, CollectionViewLayout.CardHeight(medium, []));
        Assert.Equal(122, CollectionViewLayout.CardHeight(medium, [false, false]));
        Assert.Equal(150, CollectionViewLayout.CardHeight(medium, [false, false, false]));

        var small = CollectionViewLayout.Card(CardSize.Small);
        Assert.Equal(44, CollectionViewLayout.CardHeight(small, []));
        Assert.Equal(76, CollectionViewLayout.CardHeight(small, [false]));

        var large = CollectionViewLayout.Card(CardSize.Large);
        Assert.Equal(26 + 36 + 10 + 22 + 58 + 6, CollectionViewLayout.CardHeight(large, [false, true]));
        Assert.Equal(26 + 36 + 10 + 6 * 22 + 5 * 6, CollectionViewLayout.CardHeight(large, [false, false, false, false, false, false]));
    }

    [Theory]
    [InlineData(30, false, 30)]
    [InlineData(38, false, 38)]
    [InlineData(48, true, 62)]
    public void List_row_height_is_density_plus_description(int density, bool description, double expected)
    {
        Assert.Equal(expected, CollectionViewLayout.ListRowHeight(density, description));
    }

    // Карточка не уже своей ширины: 16 поля с краев, 12 между карточками.
    [Theory]
    [InlineData(100, 220, 1)]
    [InlineData(252, 220, 1)]
    [InlineData(483, 220, 1)]
    [InlineData(484, 220, 2)]
    [InlineData(715, 220, 2)]
    [InlineData(716, 220, 3)]
    [InlineData(1000, 220, 4)]
    [InlineData(1000, 180, 5)]
    [InlineData(1000, 300, 3)]
    public void Cards_per_row_keep_the_minimum_width(double width, double minWidth, int expected)
    {
        var columns = CollectionViewLayout.CardColumns(width, minWidth);
        Assert.Equal(expected, columns);
        if (columns > 1) Assert.True(CollectionViewLayout.CardWidth(width, columns) >= minWidth);
        Assert.True(CollectionViewLayout.CardWidth(width, columns + 1) < minWidth);
    }

    // ── Выбор свойств ─────────────────────────────────────────────────────────

    private static DbField Field(int id, string type, int position) =>
        new() { Id = id, Name = "П" + id, FieldType = type, Position = position };

    [Fact]
    public void Default_is_the_first_status_and_the_first_date()
    {
        var fields = new[] { Field(1, "date", 3000), Field(2, "select", 1000), Field(3, "status", 2000), Field(4, "date", 500) };
        Assert.Equal(new[] { "3", "4" }, CollectionViewProperties.Defaults(fields));

        // Без «Статуса» его место занимает первый «Список», без даты — ничего.
        Assert.Equal(new[] { "2" }, CollectionViewProperties.Defaults([Field(2, "select", 1000), Field(5, "text", 1)]));
        Assert.Empty(CollectionViewProperties.Defaults([Field(5, "text", 1)]));
    }

    // Порядок — столбцов таблицы, а не отметок; предел режет хвост, но выбор не теряет.
    [Fact]
    public void Shown_properties_follow_column_order_and_the_limit()
    {
        string[] order = ["5", "2", "9", "7", "1"];
        var chosen = new HashSet<string> { "1", "9", "5", "7" };

        Assert.Equal(new[] { "5", "9", "7" }, CollectionViewProperties.Shown(order, chosen, [], 3));
        Assert.Equal(new[] { "5", "9", "7", "1" }, CollectionViewProperties.Shown(order, chosen, [], 5));
        Assert.Equal(new[] { "2", "1" }, CollectionViewProperties.Shown(order, null, ["1", "2"], 3));
        Assert.Empty(CollectionViewProperties.Shown(order, new HashSet<string>(), ["1", "2"], 3));
    }

    [Fact]
    public void Toggling_starts_from_what_is_shown_and_respects_the_limit()
    {
        string[] order = ["5", "2", "9", "7"];

        Assert.Equal(new[] { "5", "2", "9" }, CollectionViewProperties.Toggle(order, ["9", "5"], "2", on: true, limit: 3));
        Assert.Null(CollectionViewProperties.Toggle(order, ["5", "2", "9"], "7", on: true, limit: 3));
        Assert.Equal(new[] { "9" }, CollectionViewProperties.Toggle(order, ["5", "9"], "5", on: false, limit: 3));
        // Отметка уже отмеченного ничего не добавляет.
        Assert.Equal(new[] { "5", "9" }, CollectionViewProperties.Toggle(order, ["5", "9"], "9", on: true, limit: 2));
    }

    // ── Текст значений ────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Иванов Алексей Сергеевич", "Иванов А. С.")]
    [InlineData("  Петрова   мария ", "Петрова М.")]
    [InlineData("admin", "admin")]
    [InlineData("", "")]
    public void People_are_shown_by_surname_and_initials(string name, string expected)
    {
        Assert.Equal(expected, CollectionViewText.ShortName(name));
        Assert.Equal(expected, CollectionViewText.Value("user", name, NumberFormat.Default, ", "));
    }

    [Theory]
    [InlineData(1, "1 файл")]
    [InlineData(3, "3 файла")]
    [InlineData(5, "5 файлов")]
    [InlineData(11, "11 файлов")]
    [InlineData(21, "21 файл")]
    [InlineData(112, "112 файлов")]
    public void Files_are_counted(int count, string expected)
    {
        Assert.Equal(expected, CollectionViewText.Files(count));
    }

    /// <summary>Плашка статуса «Запланировано» и дата со временем в строке списка не обрезаются.</summary>
    [Fact]
    public void List_columns_fit_status_and_date_with_time()
    {
        Assert.Equal(160, CollectionViewLayout.ListColumnWidth("status", false, false, 0));
        Assert.Equal(176, CollectionViewLayout.ListColumnWidth("date", false, false, 0));
        Assert.Equal(176, CollectionViewLayout.ListColumnWidth("updated_at", false, false, 0));
        Assert.Equal(240, CollectionViewLayout.ListColumnWidth("text", true, false, 0));
        // С подписями названием прибавляется место под название; у пользователя оно и так в ширине.
        Assert.Equal(160 + 6 * 7 + 12, CollectionViewLayout.ListColumnWidth("status", false, false, 6));
        Assert.Equal(176, CollectionViewLayout.ListColumnWidth("user", false, true, 11));
    }

    [Fact]
    public void Values_are_one_line_and_typed()
    {
        Assert.Equal("Первая строка вторая", CollectionViewText.Value("text", " Первая строка\r\n\tвторая ", NumberFormat.Default, ", "));
        Assert.Equal("✓", CollectionViewText.Value("checkbox", "1", NumberFormat.Default, ", "));
        Assert.Equal("", CollectionViewText.Value("checkbox", "0", NumberFormat.Default, ", "));
        Assert.Equal("2 файла", CollectionViewText.Value("file", FileValue.Serialize(["/a/1.pdf", "/a/2.pdf"]), NumberFormat.Default, ", "));
        Assert.Equal("1 файл", CollectionViewText.Value("file", "/a/1.pdf", NumberFormat.Default, ", "));
        Assert.Equal("a; b", CollectionViewText.Value("multiselect", MultiSelectValue.Serialize(["a", "b"]), NumberFormat.Default, "; "));
        Assert.Equal("", CollectionViewText.Value("text", null, NumberFormat.Default, ", "));
    }
}
