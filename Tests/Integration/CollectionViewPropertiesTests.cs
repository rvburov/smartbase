using Microsoft.EntityFrameworkCore;
using Npgsql;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Database.Repositories;

namespace SmartBase.Tests.Integration;

/// <summary>
/// Выбор свойств «Списка» и «Карточек» — два аспекта column_meta (InList, OnCard). Отметка у
/// «Названия» значит «выбор задан»: без нее вид показывает стандарт, с ней — ровно отмеченное,
/// в том числе ничего. Аспекты не трогают друг друга и остальные аспекты колонки, а при дубле и
/// переносе коллекции едут теми же путями, что ширина и оформление, — на новые id свойств.
/// </summary>
public sealed class CollectionViewPropertiesTests
{
    private const string Title = "__title__";

    private static (ConstructorRepository Repo, int ColId, string A, string B, string C) Seed(ConstructorRepository repo)
    {
        var col = SampleData.AddCollection(repo);
        var a = SampleData.AddField(repo, col.Id!.Value, "A", "text");
        var b = SampleData.AddField(repo, col.Id!.Value, "B", "number");
        var c = SampleData.AddField(repo, col.Id!.Value, "C", "date");
        SampleData.AddRecord(repo, col.Id!.Value, "R1", 1000);
        return (repo, col.Id!.Value, a.Id!.Value.ToString(), b.Id!.Value.ToString(), c.Id!.Value.ToString());
    }

    // Список — A и C, карточки — только B: виды не делят выбор.
    private static void Choose(ConstructorRepository repo, int colId, string a, string b, string c)
    {
        repo.SaveViewProperties(colId, CollectionViewLayout.List, [a, c]);
        repo.SaveViewProperties(colId, CollectionViewLayout.Cards, [b]);
    }

    [Fact]
    public void First_window_reads_only_its_styles_and_keeps_visibility_and_columns()
    {
        using var db = new TempDatabase();
        CheckFirstWindow(db.Constructor);
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public void Hidden_rows_have_a_partial_index_and_restoring_visibility_keeps_the_style(string provider)
    {
        using var fixture = new MultiUserTestDatabase(provider);
        var repo = fixture.Repo;
        var col = SampleData.AddCollection(repo, "С оформлением").Id!.Value;
        var other = SampleData.AddCollection(repo, "Другая").Id!.Value;
        var id = SampleData.AddRecord(repo, col, "Строка").Id!.Value;
        repo.SetRowStyle(col, [id], StyleAspect.Background, "#FF0000");
        Assert.False(repo.HasHiddenRecords(col));
        repo.SaveRecordDisplay(col, [(id, false, 1)]);
        Assert.True(repo.HasHiddenRecords(col));
        Assert.False(repo.HasHiddenRecords(other));
        repo.SaveRecordDisplay(col, [(id, true, 1)]);
        Assert.False(repo.HasHiddenRecords(col));
        Assert.Equal("#FF0000", repo.GetRowStyles(col)[id].Bg);

        using var read = fixture.OpenContext();
        var definition = read.IsPostgres
            ? read.Database.SqlQueryRaw<string>(
                """SELECT indexdef AS "Value" FROM pg_indexes WHERE tablename = 'record_display' AND indexname = 'IX_record_display_hidden'""")
            : read.Database.SqlQueryRaw<string>(
                """SELECT sql AS "Value" FROM sqlite_master WHERE tbl_name = 'record_display' AND name = 'IX_record_display_hidden'""");
        Assert.Matches(@"(?i)WHERE\s+\(?visible\s*=\s*0", Assert.Single(definition));
    }

    private static void CheckFirstWindow(ConstructorRepository repo)
    {
        var (_, col, a, b, c) = Seed(repo);
        var first = repo.GetRecordsPageAfter(col, null, null, 1).Single().Id!.Value;
        var last = SampleData.AddRecord(repo, col, "R2", 2000).Id!.Value;
        repo.SetRowStyle(col, [first, last], StyleAspect.Background, "#FF0000");
        Assert.False(repo.HasHiddenRecords(col));
        repo.SaveRecordDisplay(col, [(first, false, 1)]);
        Assert.True(repo.HasHiddenRecords(col));
        Assert.Equal(last, repo.GetRecordsPageAfter(col, null, null, 1, true).Single().Id);
        var styles = repo.GetRowStyles(col, [last]);
        Assert.Equal("#FF0000", Assert.Single(styles).Value.Bg);
        Assert.Equal(repo.GetRowStyles(col)[last], styles[last]);
        Assert.Empty(repo.GetRowStyles(col, []));

        // Цвета и метки сброса страницы совпадают с точечным чтением EF.
        repo.SetColumnStyle(col, [b], StyleAspect.Background, "#008000");
        repo.SetRowStyle(col, [last], StyleAspect.Background, null);
        repo.SetRowStyle(col, [first], StyleAspect.VAlign, "bottom");
        repo.SetCellStyle(col, [(first, b), (last, a)], StyleAspect.Background, "#4080FF");
        repo.SetCellStyle(col, [(last, c)], StyleAspect.HAlign, "right");
        var target = repo.ReadPageStyles(col, [last]);
        Assert.Equal(last, Assert.Single(target.Rows).Key);
        Assert.Equal(repo.GetRowStyles(col)[last], target.Rows[last]);
        Assert.Null(target.Rows[last].Bg);
        Assert.True(target.Rows[last].At.Bg > 0);
        Assert.Equal(last, Assert.Single(target.Cells).Key);
        Assert.Equal(repo.GetCellStylesBatch(col, [last])[last], target.Cells[last]);
        var pages = repo.ReadPageStyles(col, [first, .. Enumerable.Repeat(-1, 199), last, first]);
        Assert.Equal(repo.GetRowStyles(col), pages.Rows);
        Assert.Equal(2, pages.Cells.Count);
        Assert.Equal(repo.GetCellStylesBatch(col, [first])[first], pages.Cells[first]);
        Assert.Equal(target.Cells[last], pages.Cells[last]);
        var empty = repo.ReadPageStyles(col, []);
        Assert.Empty(empty.Cells);
        Assert.Empty(empty.Rows);
        var other = repo.ReadPageStyles(-1, [first, last]);
        Assert.Empty(other.Cells);
        Assert.Empty(other.Rows);

        Choose(repo, col, a, b, c);
        repo.SetSystemFieldName(col, Title, "Заголовок", "Название");
        var (order, title, marks) = repo.GetListColumns(col);
        Assert.Equal("Заголовок", title);
        Assert.Equal(repo.GetColumnOrder(col), order);
        Assert.True(marks.List!.SetEquals([a, c]));
        Assert.True(marks.Cards!.SetEquals([b]));
        repo.SaveViewProperties(col, CollectionViewLayout.List, []);
        repo.ResetViewProperties(col, CollectionViewLayout.Cards);
        var changed = repo.GetListColumns(col).Marks;
        Assert.Empty(changed.List!);
        Assert.Null(changed.Cards);
    }

    // Ключи — по именам свойств: после дубля и переноса у свойств новые id.
    private static void AssertChosen(ConstructorRepository repo, int colId)
    {
        var names = repo.GetFields(colId).ToDictionary(f => f.Id!.Value.ToString(), f => f.Name);
        var marks = repo.GetViewProperties(colId);
        Assert.NotNull(marks.List);
        Assert.NotNull(marks.Cards);
        Assert.Equal(new[] { "A", "C" }, marks.List!.Select(k => names[k]).Order());
        Assert.Equal(new[] { "B" }, marks.Cards!.Select(k => names[k]));
    }

    [Fact]
    public void Without_a_choice_both_views_show_the_default()
    {
        using var db = new TempDatabase();
        var (repo, colId, _, _, _) = Seed(db.Constructor);

        var marks = repo.GetViewProperties(colId);

        Assert.Null(marks.List);
        Assert.Null(marks.Cards);
    }

    [Fact]
    public void Choice_is_stored_per_view_and_replaced_whole()
    {
        using var db = new TempDatabase();
        var (repo, colId, a, b, c) = Seed(db.Constructor);
        Choose(repo, colId, a, b, c);
        AssertChosen(repo, colId);

        repo.SaveViewProperties(colId, CollectionViewLayout.List, [b]);

        var marks = repo.GetViewProperties(colId);
        Assert.Equal(new[] { b }, marks.List!);
        Assert.Equal(new[] { b }, marks.Cards!);
    }

    // Снятые все галочки — тоже выбор: вид показывает одно название, а не стандарт.
    [Fact]
    public void Empty_choice_differs_from_no_choice()
    {
        using var db = new TempDatabase();
        var (repo, colId, _, _, _) = Seed(db.Constructor);

        repo.SaveViewProperties(colId, CollectionViewLayout.Cards, []);

        var marks = repo.GetViewProperties(colId);
        Assert.Null(marks.List);
        Assert.NotNull(marks.Cards);
        Assert.Empty(marks.Cards!);
    }

    [Fact]
    public void Reset_returns_the_default_and_leaves_no_empty_rows()
    {
        using var db = new TempDatabase();
        var (repo, colId, a, b, c) = Seed(db.Constructor);
        Choose(repo, colId, a, b, c);

        repo.ResetViewProperties(colId, CollectionViewLayout.List);
        Assert.Null(repo.GetViewProperties(colId).List);
        Assert.NotNull(repo.GetViewProperties(colId).Cards);

        repo.ResetViewProperties(colId, CollectionViewLayout.Cards);
        Assert.Null(repo.GetViewProperties(colId).Cards);
        Assert.Empty(db.Context.ColumnMeta.AsNoTracking().Where(m => m.CollectionId == colId));
    }

    // Строка column_meta общая на все аспекты колонки: выбор и его сброс не уносят ширину.
    [Fact]
    public void View_marks_keep_other_column_aspects()
    {
        using var db = new TempDatabase();
        var (repo, colId, a, b, c) = Seed(db.Constructor);
        repo.SaveColumnWidths(colId, new Dictionary<string, double> { [a] = 222 });
        Choose(repo, colId, a, b, c);
        repo.ResetViewProperties(colId, CollectionViewLayout.List);
        repo.ResetViewProperties(colId, CollectionViewLayout.Cards);

        Assert.Equal(222, repo.GetColumnWidths(colId)[a]);
        Assert.Single(db.Context.ColumnMeta.AsNoTracking().Where(m => m.CollectionId == colId));
    }

    // Свойство удалили, пока окно было открыто: его отметка не записывается. Удаление свойства
    // уносит и его отметку.
    [Fact]
    public void Missing_and_deleted_properties_are_not_marked()
    {
        using var db = new TempDatabase();
        var (repo, colId, a, b, _) = Seed(db.Constructor);

        repo.SaveViewProperties(colId, CollectionViewLayout.List, [a, b, "987654", Title]);
        Assert.Equal(new[] { a, b }.Order(), repo.GetViewProperties(colId).List!.Order());

        repo.DeleteFieldIsolated(int.Parse(b));
        Assert.Equal(new[] { a }, repo.GetViewProperties(colId).List!);
    }

    [Fact]
    public void Unknown_view_is_refused()
    {
        using var db = new TempDatabase();
        var (repo, colId, a, _, _) = Seed(db.Constructor);

        Assert.Throws<ArgumentException>(() => repo.SaveViewProperties(colId, "table", [a]));
    }

    // ── Дубль и перенос ───────────────────────────────────────────────────────

    [Fact]
    public void Choice_survives_collection_duplicate()
    {
        using var db = new TempDatabase();
        var (repo, colId, a, b, c) = Seed(db.Constructor);
        Choose(repo, colId, a, b, c);

        AssertChosen(repo, repo.DuplicateCollectionIsolated(colId));
        AssertChosen(repo, colId);
    }

    [Fact]
    public void Choice_survives_cross_database_move()
    {
        using var src = new TempDatabase(dbId: 1, name: "src");
        using var tgt = new TempDatabase(dbId: 2, name: "tgt");
        var (repo, colId, a, b, c) = Seed(src.Constructor);
        Choose(repo, colId, a, b, c);

        AssertChosen(tgt.Constructor, tgt.Constructor.MoveCollectionIsolated(src.Path, colId, targetGroupId: null));
    }

    [Fact]
    public void Choice_survives_snapshot_move()
    {
        using var src = new TempDatabase(dbId: 1, name: "src");
        using var tgt = new TempDatabase(dbId: 2, name: "tgt");
        var (repo, colId, a, b, c) = Seed(src.Constructor);
        Choose(repo, colId, a, b, c);

        var moved = ConstructorRepository.MoveCollection(repo, tgt.Constructor, colId, null, "Перенесенная");

        AssertChosen(tgt.Constructor, moved.Id!.Value);
    }

    // ── PostgreSQL ────────────────────────────────────────────────────────────

    private static void ResetSchema(string connString)
    {
        using var conn = new NpgsqlConnection(connString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DROP SCHEMA IF EXISTS public CASCADE; CREATE SCHEMA public;";
        cmd.ExecuteNonQuery();
    }

    /// <summary>На сервере свои пути: миграция столбцов, дубль через карту id (CopyCollectionDataPg)
    /// и перенос между двумя базами (CopyCollectionGeneric).</summary>
    [SkippableFact]
    public void Choice_round_trips_and_travels_on_postgres()
    {
        Skip.IfNot(PgTestServer.IsAvailable, "Стенд PostgreSQL sb-pg (порт 5455) не поднят");
        var cs1 = PgTestServer.ConnectionString(PgTestServer.Database1);
        var cs2 = PgTestServer.ConnectionString(PgTestServer.Database2);
        ResetSchema(cs1);
        ResetSchema(cs2);

        int srcColId;
        using (var m1 = DatabaseManager.Open(101, "pg1", cs1, provider: "postgres"))
        {
            var (repo, colId, a, b, c) = Seed(m1.Constructor);
            Assert.Null(repo.GetViewProperties(colId).List);
            Choose(repo, colId, a, b, c);
            AssertChosen(repo, colId);
            AssertChosen(repo, repo.DuplicateCollection(colId).Id!.Value);

            repo.SaveViewProperties(colId, CollectionViewLayout.List, []);
            Assert.Empty(repo.GetViewProperties(colId).List!);
            repo.ResetViewProperties(colId, CollectionViewLayout.List);
            Assert.Null(repo.GetViewProperties(colId).List);
            repo.SaveViewProperties(colId, CollectionViewLayout.List, [a, c]);
            srcColId = colId;
            CheckFirstWindow(m1.Constructor);
        }

        using var m2 = DatabaseManager.Open(103, "pg2", cs2, provider: "postgres");
        AssertChosen(m2.Constructor, m2.Constructor.MoveCollectionIsolated(cs1, srcColId, targetGroupId: null));
    }
}
