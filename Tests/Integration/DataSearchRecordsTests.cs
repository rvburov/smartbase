using Npgsql;
using SmartBase.Core.Models;
using SmartBase.Core.Search;
using SmartBase.Database;
using SmartBase.Database.Repositories;

namespace SmartBase.Tests.Integration;

/// <summary>
/// Поиск по данным с полосы заголовка на настоящей базе: отбор кандидатов в SQLite (образец GLOB с
/// классами регистра) и в PostgreSQL (ILIKE), затем точное сравнение в программе. Один сценарий
/// идет на обоих провайдерах, ответы обязаны совпасть строка в строку. Без стенда PostgreSQL
/// (порт 5455) вторая половина пропускается.
/// </summary>
public sealed class DataSearchRecordsTests
{
    // Буква «е с точками» — кодом: в текстах проекта ее нет, а в данных она бывает.
    private const string Yo = "\u0451";

    [Fact]
    public void Records_are_found_by_title_and_values_on_SQLite()
    {
        using var db = new TempDatabase();
        var lines = Scenario(db.Constructor);
        string Answer(string what) => lines.Single(l => l.StartsWith(what + ": ", StringComparison.Ordinal))[(what.Length + 2)..];

        // Регистр, «е с точками» и начало слова.
        Assert.Equal("[ОТЧ" + Yo.ToUpperInvariant() + "Т по этапу, Отчетные материалы, Сводный отч" + Yo + "т]", Answer("отчет"));
        Assert.Equal("[План первого этапа]", Answer("план"));
        // Мультисписок и несколько файлов хранятся в JSON с кодами букв — находятся по тексту.
        Assert.Equal("[План первого этапа]", Answer("дизайн"));
        Assert.Equal("[План первого этапа]", Answer("перечень.txt"));
        Assert.Equal("[Согласование исходных данных]", Answer("техзадание.pdf"));
        // Дата и число — как видит человек и как хранятся.
        Assert.Equal("[Согласование исходных данных]", Answer("05.12.2026"));
        Assert.Equal("[Согласование исходных данных]", Answer("2026-12-05"));
        Assert.Equal("[План первого этапа]", Answer("1500"));
        // Описание — без разметки.
        Assert.Equal("[План первого этапа]", Answer("комплектность"));
        // Условия свойства, места и исключения.
        Assert.Equal("[Согласование исходных данных]", Answer("[Статус:в работе]"));
        Assert.Equal("[План первого этапа, Сводный отч" + Yo + "т, Согласование исходных данных]", Answer("[Статус]"));
        Assert.Equal("[ОТЧ" + Yo.ToUpperInvariant() + "Т по этапу, Отчетные материалы]", Answer("отчет -[Статус:выполнено]"));
        Assert.Equal("[Отчетные материалы]", Answer("коллекция:справочник отчет"));
        Assert.Equal("[Исходные данные, Отчетные материалы]", Answer("группа:справочники"));
        Assert.Equal("[Отчетные материалы, План первого этапа]", Answer("план ИЛИ [Категория:отчетные]"));
        // Знаки образцов LIKE и GLOB в запросе — обычные знаки. Скобка без кавычек начинает
        // условие свойства, поэтому знаки ищутся фразой.
        Assert.Equal("[Скидка 50%]", Answer("50%"));
        Assert.Equal("[Скидка [*]]", Answer("\"[*]\""));
        // Без права просмотра коллекции ее записей нет.
        Assert.Equal("[]", Answer("закрытая"));
        // Предел: найдено больше — показаны первые, и это видно.
        Assert.Equal("2 из 3+", Answer("предел «отчет»"));
        // Сколько записей в базе (плитка «Записи» пустой панели) — не дальше предела счета.
        Assert.Equal("12", Answer("записей в строении"));
        Assert.Equal("5", Answer("записей до предела 5"));
    }

    [SkippableFact]
    public void PostgreSQL_answers_the_same_as_SQLite()
    {
        Skip.IfNot(PgTestServer.IsAvailable, "Стенд PostgreSQL sb-pg (порт 5455) не поднят");

        List<string> lite;
        using (var db = new TempDatabase()) lite = Scenario(db.Constructor);

        var cs = PgTestServer.ConnectionString(PgTestServer.Database1);
        using (var conn = new NpgsqlConnection(cs))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DROP SCHEMA IF EXISTS public CASCADE; CREATE SCHEMA public;";
            cmd.ExecuteNonQuery();
        }
        List<string> pg;
        using (var m = DatabaseManager.Open(102, "pg-data-search", cs, provider: "postgres"))
        {
            Assert.True(m.Context.IsPostgres);
            pg = Scenario(m.Constructor);
        }
        Assert.Equal(lite, pg);
    }

    [Fact]
    public void Cancelled_search_stops()
    {
        using var db = new TempDatabase();
        var repo = db.Constructor;
        var collection = SampleData.AddCollection(repo, "Много").Id!.Value;
        for (var i = 0; i < 300; i++) SampleData.AddRecord(repo, collection, "Запись " + i, (i + 1) * 10);
        var bases = new[] { new DataSearchBase(1, "База", repo) };
        var catalog = DataSearchService.ReadCatalog(bases, CancellationToken.None);
        using var cts = new CancellationTokenSource();
        var portions = 0;
        Assert.ThrowsAny<OperationCanceledException>(() =>
            DataSearchService.SearchRecords(bases, catalog, SearchQuery.Parse("запись"), _ =>
            {
                portions++;
                cts.Cancel();
            }, cts.Token, limit: 1000));
        Assert.Equal(1, portions);
    }

    /// <summary>Каждый ответ — строка «запрос: [названия]». Названия по алфавиту: порядок
    /// записей разных коллекций у провайдеров может отличаться.</summary>
    private static List<string> Scenario(ConstructorRepository repo)
    {
        var project = repo.AddGroup(new DbGroup { Name = "Рабочий проект" }).Id;
        var references = repo.AddGroup(new DbGroup { Name = "Справочники" }).Id;
        var work = SampleData.AddCollection(repo, "Рабочие материалы", project).Id!.Value;
        var code = SampleData.AddField(repo, work, "Обозначение", position: 10).Id!.Value;
        var status = repo.AddField(new DbField
        {
            CollectionId = work, Name = "Статус", FieldType = "status", Position = 20,
            ConfigJson = "{\"options\":[\"Запланировано\",\"В работе\",\"Выполнено\"]}",
        }).Id!.Value;
        var tags = repo.AddField(new DbField
        {
            CollectionId = work, Name = "Метки", FieldType = "multiselect", Position = 30,
            ConfigJson = "{\"options\":[\"Дизайн\",\"Расчет\"]}",
        }).Id!.Value;
        var files = SampleData.AddField(repo, work, "Файлы", "file", 40).Id!.Value;
        var date = SampleData.AddField(repo, work, "Срок", "date", 50).Id!.Value;
        var amount = SampleData.AddField(repo, work, "Количество", "number", 60).Id!.Value;
        var notes = repo.AddField(new DbField
        {
            CollectionId = work, Name = "Описание", FieldType = "text", Position = 70, IsDescription = true,
        }).Id!.Value;

        var plan = SampleData.AddRecord(repo, work, "План первого этапа", 10).Id!.Value;
        repo.SetFieldValue(plan, code, "ПР-024.01");
        repo.SetFieldValue(plan, status, "Запланировано");
        repo.SetFieldValue(plan, tags, MultiSelectValue.Serialize(["Дизайн", "Расчет"]));
        repo.SetFieldValue(plan, files, FileValue.Serialize(["C:\\Проект\\План.txt", "/home/u/Перечень.txt"]));
        repo.SetFieldValue(plan, amount, "1500");
        repo.SetFieldValue(plan, notes, "## Цель\n\nПроверить **комплектность** материалов");
        var agree = SampleData.AddRecord(repo, work, "Согласование исходных данных", 20).Id!.Value;
        repo.SetFieldValue(agree, status, "В работе");
        repo.SetFieldValue(agree, files, FileValue.Serialize(["/data/ТехЗадание.pdf"]));
        repo.SetFieldValue(agree, date, "2026-12-05T11:00");
        var report = SampleData.AddRecord(repo, work, "ОТЧ" + Yo.ToUpperInvariant() + "Т по этапу", 30).Id!.Value;
        var summary = SampleData.AddRecord(repo, work, "Сводный отч" + Yo + "т", 40).Id!.Value;
        repo.SetFieldValue(summary, status, "Выполнено");
        SampleData.AddRecord(repo, work, "Запланированный выпуск", 50);
        SampleData.AddRecord(repo, work, "Скидка 50%", 60);
        SampleData.AddRecord(repo, work, "Скидка 500", 70);
        SampleData.AddRecord(repo, work, "Скидка [*]", 80);
        SampleData.AddRecord(repo, work, "Скидка 1", 90);

        var dictionary = SampleData.AddCollection(repo, "Справочник материалов", references).Id!.Value;
        var category = SampleData.AddField(repo, dictionary, "Категория").Id!.Value;
        foreach (var (title, value) in new[] { ("Исходные данные", "Входящие"), ("Отчетные материалы", "Отчетные") })
            repo.SetFieldValue(SampleData.AddRecord(repo, dictionary, title).Id!.Value, category, value);

        var closed = SampleData.AddCollection(repo, "Закрытая", project).Id!.Value;
        SampleData.AddRecord(repo, closed, "Закрытая запись");

        var bases = new[] { new DataSearchBase(1, "Демонстрационная база", repo) };
        var catalog = DataSearchService.ReadCatalog(bases, CancellationToken.None);
        // Права просмотра — из кеша прав базы; здесь закрываем коллекцию в самом строении.
        var source = catalog.Bases[0];
        catalog = new SearchCatalog([source with
        {
            Collections = source.Collections.Select(c => c.Id == closed ? c with { CanView = false } : c).ToList(),
        }]);

        var lines = new List<string>();
        foreach (var q in new[]
                 {
                     "отчет", "план", "дизайн", "перечень.txt", "техзадание.pdf", "05.12.2026", "2026-12-05", "1500",
                     "комплектность", "[Статус:в работе]", "[Статус]", "отчет -[Статус:выполнено]",
                     "коллекция:справочник отчет", "группа:справочники", "план ИЛИ [Категория:отчетные]", "50%", "\"[*]\"",
                     "закрытая",
                 })
        {
            var hits = new List<SearchHit>();
            DataSearchService.SearchRecords(bases, catalog, SearchQuery.Parse(q), hits.AddRange, CancellationToken.None);
            lines.Add($"{q}: [{string.Join(", ", hits.Select(h => h.Item.Title).Order(StringComparer.Ordinal))}]");
        }

        var limited = new List<SearchHit>();
        var more = DataSearchService.SearchRecords(bases, catalog, SearchQuery.Parse("отчет"), limited.AddRange,
                                                   CancellationToken.None, limit: 2);
        lines.Add($"предел «отчет»: {limited.Count} из 3{(more ? "+" : "")}");
        lines.Add($"записей в строении: {source.Records}");
        lines.Add($"записей до предела 5: {repo.ReadSearchSourceIsolated(1, "База", CancellationToken.None, recordLimit: 5).Records}");
        return lines;
    }
}
