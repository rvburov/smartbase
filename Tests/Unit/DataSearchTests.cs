using SmartBase.Core.Search;

namespace SmartBase.Tests.Unit;

/// <summary>
/// Поиск по данным с полосы заголовка (Core/Search): язык запроса, сравнение слов, совпадение с
/// группами, коллекциями, свойствами и записями, подсказки и план отбора записей в базе.
/// Ожидания повторяют макет (mockup/js/search.js), по которому согласован поиск.
/// </summary>
public sealed class DataSearchTests
{
    // Буква «е с точками» — кодом: в текстах проекта ее нет.
    private const string Yo = "\u0451";

    // ── Сравнение слов ──────────────────────────────────────────────────────────

    [Fact]
    public void Letter_term_matches_only_at_word_start()
    {
        Assert.True(SearchText.Contains("План.txt", "план"));
        Assert.True(SearchText.Contains("Проверка плана", "ПЛАН"));
        Assert.False(SearchText.Contains("Запланировано", "план"));
    }

    [Fact]
    public void Digit_term_matches_anywhere()
    {
        Assert.True(SearchText.Contains("ПР-024.07", "024"));
        Assert.True(SearchText.Contains("ПР-024.07", "4.0"));
        Assert.Equal([3], SearchText.Positions("ПР-024.07", "024"));
    }

    [Fact]
    public void Yo_and_case_do_not_matter_and_length_is_kept()
    {
        var text = "Отч" + Yo + "т по этапу";
        Assert.True(SearchText.Contains(text, "отчет"));
        Assert.True(SearchText.Contains("Отчет", "ОТЧ" + Yo.ToUpperInvariant() + "Т"));
        Assert.Equal(text.Length, SearchText.Fold(text).Length);
        Assert.Equal([(0, 5)], SearchText.Highlights(text, ["отчет"]));
    }

    [Fact]
    public void Highlights_merge_overlapping_terms()
    {
        Assert.Equal([(0, 8)], SearchText.Highlights("Исходные данные", ["исход", "исходные"]));
        Assert.Equal([(0, 8), (9, 15)], SearchText.Highlights("Исходные данные", ["данные", "исходные"]));
    }

    [Fact]
    public void Snippet_keeps_the_match_visible_and_cuts_on_words()
    {
        var text = string.Join(" ", Enumerable.Range(1, 40).Select(i => "слово" + i)) + " материалов конец";
        var snippet = SearchText.Snippet(text, ["материал"], 40);
        Assert.StartsWith("\u2026", snippet);
        Assert.Contains("материалов", snippet);
        Assert.DoesNotContain("  ", snippet);
        Assert.Equal("коротко", SearchText.Snippet("коротко", ["нет"], 40));
    }

    [Fact]
    public void Longest_word_drops_separators()
    {
        Assert.Equal("024", SearchText.LongestWord("ПР-024.07"));
        Assert.Equal("2026", SearchText.LongestWord("05.12.2026"));
        Assert.Equal("исходные", SearchText.LongestWord("исходные данные"));
        Assert.Equal("%", SearchText.LongestWord("%"));
        Assert.Equal(["план", "План", "ПЛАН"], SearchText.CaseVariants("план"));
        Assert.Equal(["024"], SearchText.CaseVariants("024"));
    }

    // ── Язык запроса ────────────────────────────────────────────────────────────

    [Fact]
    public void Query_parses_words_phrases_negation_places_and_properties()
    {
        var query = SearchQuery.Parse("комплект \"исходные данные\" -[Статус:Выполнено] коллекция:\"Рабочие материалы\" -группа:Архив [Файлы]");
        var t = query.Tokens;
        Assert.Equal(6, t.Count);
        Assert.Equal((SearchTokenType.Text, "комплект"), (t[0].Type, t[0].Value));
        Assert.Equal((SearchTokenType.Phrase, "исходные данные"), (t[1].Type, t[1].Value));
        Assert.Equal((SearchTokenType.Property, "Статус", "Выполнено", true), (t[2].Type, t[2].Name, t[2].Value, t[2].Negate));
        Assert.Equal((SearchTokenType.Place, "коллекция", "Рабочие материалы"), (t[3].Type, t[3].Key, t[3].Value));
        Assert.Equal((SearchTokenType.Place, "группа", "Архив", true), (t[4].Type, t[4].Key, t[4].Value, t[4].Negate));
        Assert.Equal((SearchTokenType.Property, "Файлы", (string?)null), (t[5].Type, t[5].Name, t[5].Value));
        Assert.Single(query.Groups);
    }

    [Fact]
    public void Or_splits_groups_and_unfinished_conditions_wait()
    {
        var query = SearchQuery.Parse("план ИЛИ отчет OR");
        Assert.Equal(2, query.Groups.Count);
        Assert.True(query.IsEffective);

        Assert.False(SearchQuery.Parse("коллекция:").IsEffective);
        Assert.False(SearchQuery.Parse("[Ста").IsEffective);
        Assert.False(SearchQuery.Parse("[Статус:").IsEffective);
        Assert.True(SearchQuery.Parse("[Статус]").IsEffective);
        Assert.True(SearchQuery.Parse("[Статус:В раб").IsEffective);
        Assert.False(SearchQuery.Parse("   ").IsEffective);
        // «-» перед пробелом и одиночный «-» — обычное слово, не исключение.
        Assert.False(SearchQuery.Parse("- план").Tokens[0].Negate);
    }

    // ── Совпадения ──────────────────────────────────────────────────────────────

    private static SearchCatalog Catalog(bool canView = true) => new(
    [
        new SearchBaseSource(1, "Демонстрационная база",
            [new SearchGroupSource(10, "Рабочий проект", null), new SearchGroupSource(11, "Архив", 10)],
            [
                new SearchCollectionSource(20, "Рабочие материалы", 10, canView,
                [
                    new SearchFieldSource(1, "Обозначение", "text", "{}", false, []),
                    new SearchFieldSource(2, "Статус", "status", "{\"options\":[\"Запланировано\",\"В работе\",\"Выполнено\"]}", false,
                                          ["Запланировано", "В работе", "Выполнено"]),
                    new SearchFieldSource(3, "Дата", "date", "{}", false, []),
                    new SearchFieldSource(4, "Количество", "number", "{}", false, []),
                    new SearchFieldSource(5, "Файлы", "file", "{}", false, []),
                    new SearchFieldSource(6, "Описание", "text", "{}", true, []),
                    new SearchFieldSource(7, "Готово", "checkbox", "{}", false, []),
                    new SearchFieldSource(8, "Исполнитель", "user", "{}", false, []),
                ]),
                new SearchCollectionSource(21, "Старые отчеты", 11, true, [new SearchFieldSource(9, "Категория", "text", "{}", false, [])]),
            ],
            ["Иванов Иван"]),
    ]);

    private static SearchRecordRow Row(int id, int collection, string title, params (int Field, string Value)[] values) =>
        new(id, collection, id * 1000, title, "", "", "", "", values.ToDictionary(v => v.Field, v => v.Value));

    private static SearchItem Record(SearchCatalog catalog, SearchRecordRow row) => catalog.Record(1, row)!;

    private static SearchHit? Match(SearchItem item, string query) => SearchMatcher.Match(item, SearchQuery.Parse(query));

    [Fact]
    public void Structure_items_follow_the_tree()
    {
        var items = Catalog().StructureItems;
        // Вложенные группы — раньше коллекций, как в дереве; свойства — сразу за своей коллекцией.
        Assert.Equal(["Рабочий проект", "Архив", "Старые отчеты", "Категория", "Рабочие материалы", "Обозначение"],
                     items.Take(6).Select(i => i.Title));
        var archive = items.First(i => i.Title == "Архив");
        Assert.Equal(["Демонстрационная база", "Рабочий проект"], archive.Path(withBase: true));
        Assert.Equal("1 коллекция", archive.Info);
        var date = items.First(i => i.Kind == SearchKind.Property && i.Title == "Дата");
        Assert.Equal(["Рабочий проект", "Рабочие материалы"], date.Path(withBase: false));
        Assert.Equal("Дата", date.Info);
    }

    [Fact]
    public void Property_is_found_by_type_and_collection_by_place()
    {
        var items = Catalog().StructureItems;
        var byType = items.Where(i => Match(i, "файл") is not null).Select(i => i.Title).ToList();
        Assert.Equal(["Файлы"], byType);

        var inArchive = items.Where(i => Match(i, "группа:архив") is not null).Select(i => i.Title).ToList();
        Assert.Equal(["Архив", "Старые отчеты", "Категория"], inArchive);
        // Группа не лежит в коллекции.
        Assert.DoesNotContain(items.Where(i => Match(i, "коллекция:материалы") is not null), i => i.Kind == SearchKind.Group);
    }

    [Fact]
    public void Record_values_are_matched_as_people_see_them()
    {
        var catalog = Catalog();
        var item = Record(catalog, Row(5, 20, "Комплект рабочих материалов",
            (1, "ПР-024.03"), (2, "Запланировано"), (3, "2026-12-05T11:00"), (4, "1500.5"),
            (5, "{\"paths\":[\"C:\\\\Проект\\\\План.txt\",\"/home/u/Исходные данные.csv\"]}"),
            (6, "## Цель\n\nПроверить **комплектность** материалов"), (7, "1"), (8, "Иванов Иван")));

        Assert.NotNull(Match(item, "05.12.2026"));
        Assert.NotNull(Match(item, "2026-12-05"));
        Assert.NotNull(Match(item, "11:00"));
        Assert.NotNull(Match(item, "1500"));
        Assert.NotNull(Match(item, "план.txt"));
        Assert.NotNull(Match(item, "\"исходные данные\""));
        Assert.NotNull(Match(item, "комплектность"));
        Assert.Null(Match(item, "цель##"));
        Assert.NotNull(Match(item, "иванов"));
        Assert.NotNull(Match(item, "024"));
        // Чекбокс не ищется: «✓» и «1» не текст.
        Assert.Null(Match(item, "[Готово:1]"));

        var hit = Match(item, "комплект")!;
        Assert.Equal(3, hit.Score);
        Assert.Equal(["Описание"], hit.Evidence.Select(f => f.Name));
        Assert.Equal("Проверить комплектность материалов", hit.Evidence[0].Text.Replace("Цель ", ""));
    }

    [Fact]
    public void Conditions_and_or_negation_and_properties_combine()
    {
        var catalog = Catalog();
        var done = Record(catalog, Row(1, 20, "Выпуск комплекта", (2, "Выполнено")));
        var planned = Record(catalog, Row(2, 20, "Комплект рабочих материалов", (2, "Запланировано")));
        var report = Record(catalog, Row(3, 21, "Отчет по этапу", (9, "Отчетные материалы")));

        Assert.Equal([planned], Found("комплект -[Статус:Выполнено]", done, planned, report));
        Assert.Equal([done], Found("[Стат:выполн]", done, planned, report));
        Assert.Equal([done, planned], Found("[Статус]", done, planned, report));
        Assert.Equal([report], Found("-[Статус]", done, planned, report));
        Assert.Equal([done, report], Found("выпуск ИЛИ отчет", done, planned, report));
        Assert.Equal([report], Found("коллекция:отчеты материалы", done, planned, report));
        Assert.Equal([done, planned], Found("-группа:архив", done, planned, report));
        // Значение свойства — с начала слова, как и слова запроса.
        Assert.Empty(Found("[Статус:полнено]", done, planned, report));
    }

    private static List<SearchItem> Found(string query, params SearchItem[] items) =>
        items.Where(i => Match(i, query) is not null).ToList();

    [Fact]
    public void Collection_without_view_right_gives_only_its_name()
    {
        var catalog = Catalog(canView: false);
        Assert.Contains(catalog.StructureItems, i => i.Kind == SearchKind.Collection && i.Title == "Рабочие материалы" && i.Info == "нет доступа");
        Assert.DoesNotContain(catalog.StructureItems, i => i.Kind == SearchKind.Property && i.CollectionId == 20);
        Assert.Null(catalog.Record(1, Row(1, 20, "Запись")));
        Assert.DoesNotContain(SearchPlanner.RecordScans(SearchQuery.Parse("запись"), catalog, catalog.Bases[0]), s => s.CollectionId == 20);
    }

    // ── Подсказки ───────────────────────────────────────────────────────────────

    [Fact]
    public void Suggestions_complete_property_names_values_and_places()
    {
        var vocabulary = Catalog().Vocabulary;

        var names = vocabulary.Suggest("[Ст", 3);
        Assert.Equal(["[Статус:"], names.Select(s => s.Label));
        Assert.Equal("status", names[0].FieldType);

        // Набранная часть ищется в любом месте значения, как в макете.
        Assert.Equal(3, vocabulary.Suggest("[Статус:в", 9).Count);
        var values = vocabulary.Suggest("-[Статус:вы", 11);
        Assert.Equal(["[Статус:Выполнено]"], values.Select(s => s.Label));
        Assert.Equal("-[Статус:Выполнено] ", values[0].Insert);

        var people = vocabulary.Suggest("[Исп:ив", 7);
        Assert.Equal(["[Исполнитель:Иванов Иван]"], people.Select(s => s.Label));

        var places = vocabulary.Suggest("коллекция:раб", 13);
        Assert.Equal("коллекция:\"Рабочие материалы\"", places.Single().Label);
        Assert.Equal("коллекция:\"Рабочие материалы\" ", places[0].Insert);
        Assert.Equal(SearchQuery.CollectionKey, places[0].PlaceKey);

        // Подсказка только у условия, которое кончается у курсора; у слова ее нет.
        Assert.Empty(vocabulary.Suggest("[Ст", 1));
        Assert.Empty(vocabulary.Suggest("отчет", 5));
        // Набранное целиком не подсказывается.
        Assert.Empty(vocabulary.Suggest("группа:Архив", 12));
    }

    // ── План отбора в базе ──────────────────────────────────────────────────────

    [Fact]
    public void Plan_takes_the_narrowest_condition()
    {
        var catalog = Catalog();
        var source = catalog.Bases[0];

        var byValue = SearchPlanner.RecordScans(SearchQuery.Parse("комплект [Статус:В работе]"), catalog, source).Single();
        Assert.Equal((20, "работе"), (byValue.CollectionId, byValue.Word));
        Assert.Equal([2], byValue.TextFields);
        Assert.Empty(byValue.Columns);

        var byWord = SearchPlanner.RecordScans(SearchQuery.Parse("коллекция:материалы \"исходные данные\""), catalog, source).Single();
        Assert.Equal("исходные", byWord.Word);
        Assert.Equal([RecordColumn.Title], byWord.Columns);
        Assert.Equal([1, 2, 3, 4, 6, 8], byWord.TextFields);
        Assert.Equal([5], byWord.JsonFields);

        var filled = SearchPlanner.RecordScans(SearchQuery.Parse("[Файлы]"), catalog, source).Single();
        Assert.Equal([5], filled.FilledFields);

        var all = SearchPlanner.RecordScans(SearchQuery.Parse("-отчет группа:архив"), catalog, source).Single();
        Assert.True(all.AllRecords);
        Assert.Equal(21, all.CollectionId);

        // Каждая группа ИЛИ отбирает свое.
        var or = SearchPlanner.RecordScans(SearchQuery.Parse("план ИЛИ [Категория:отчет]"), catalog, source);
        Assert.Equal([(20, "план"), (21, "план"), (21, "отчет")], or.Select(s => (s.CollectionId, s.Word!)));
    }

    // Плитка «Записи» пустой панели: записи всех баз; «+» — только если счет какой-то базы
    // остановился на пределе, а не если сумма баз его переросла.
    [Fact]
    public void Record_count_sums_bases_and_knows_when_it_stopped()
    {
        SearchBaseSource Base(int id, int records) => new(id, "База " + id, [], [], [], records);
        var under = new SearchCatalog([Base(1, 6_000), Base(2, 7_000)]);
        Assert.Equal(13_000, under.RecordCount);
        Assert.False(under.RecordCountCapped);
        var capped = new SearchCatalog([Base(1, 5), Base(2, SearchCatalog.RecordCountLimit)]);
        Assert.Equal(SearchCatalog.RecordCountLimit + 5, capped.RecordCount);
        Assert.True(capped.RecordCountCapped);
    }

    // Плитки «Где искать»: у каждого вида — короткая подсказка и полное «где ищет».
    [Fact]
    public void Every_kind_has_a_hint_and_where()
    {
        Assert.Equal(["Группы", "Коллекции", "Свойства", "Записи"], SearchCatalog.Kinds.Select(k => k.Title));
        Assert.Equal(["по названию", "по названию", "название и тип", "все значения"], SearchCatalog.Kinds.Select(k => k.Hint));
        Assert.All(SearchCatalog.Kinds, kind => Assert.StartsWith("по ", kind.Where, StringComparison.Ordinal));
    }
}
