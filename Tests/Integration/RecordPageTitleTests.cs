using Microsoft.EntityFrameworkCore;
using SmartBase.ViewModels.ConstructorDb;

namespace SmartBase.Tests.Integration;

/// <summary>
/// Карточка «Название» в панели записи (<see cref="RecordPageViewModel"/>): стоит на месте
/// колонки «Название» в таблице, подписана ее именем, а набранное в любом из трех мест правки
/// (шапка, карточка, нижний блок) сохраняется одним правилом — без крайних пробелов, пустое как
/// «Без названия».
/// </summary>
public sealed class RecordPageTitleTests
{
    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public void Saving_the_same_title_keeps_the_author_and_timestamp(string provider)
    {
        using var db = new MultiUserTestDatabase(provider);
        var col = SampleData.AddCollection(db.Repo, "Проекты").Id!.Value;
        var record = SampleData.AddRecord(db.Repo, col, "Заказ").Id!.Value;
        using var read = db.OpenContext();
        const string stamp = "2020-02-01T13:27:48.0000000+00:00";
        read.DbRecords.Where(r => r.Id == record).ExecuteUpdate(s => s
            .SetProperty(r => r.UpdatedBy, "Сотрудник").SetProperty(r => r.UpdatedAt, stamp));
        var count = read.ChangeLog.Count();
        db.Repo.SetRecordTitle(record, "Заказ");
        var same = read.DbRecords.AsNoTracking().Single(r => r.Id == record);
        Assert.Equal(stamp, same.UpdatedAt);
        Assert.Equal("Сотрудник", same.UpdatedBy);
        Assert.Equal(count, read.ChangeLog.Count());
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public void Reopening_the_record_reads_a_committed_title_without_tracking_visited_rows(string provider)
    {
        using var db = new MultiUserTestDatabase(provider);
        var col = SampleData.AddCollection(db.Repo, "Заказы").Id!.Value;
        var record = SampleData.AddRecord(db.Repo, col, "Исходное").Id!.Value;
        using var reader = db.OpenContext();
        var repo = new Database.Repositories.ConstructorRepository(reader);
        Assert.Equal("Исходное", repo.GetRecord(record)?.Title);
        var tracked = reader.ChangeTracker.Entries<Database.Entities.DbRecordEntity>().Count();
        // В этом контексте до открытия карточки могла быть правка этой же строки.
        _ = reader.DbRecords.Find(record);
        db.Repo.SetRecordTitle(record, "Название из соседнего окна");
        var card = new RecordPageViewModel(repo, record, col);
        Assert.Equal("Название из соседнего окна", card.EditableTitle);
        db.Repo.DeleteRecord(record);
        Assert.Null(repo.GetRecord(record));
        Assert.Equal(0, tracked);
    }

    private static List<string> Order(RecordPageViewModel vm) =>
        vm.OrderedItems.Select(i => i switch
        {
            TitleItem    => "title",
            FieldItem fi => fi.Row.Field.Name,
            _            => "?",
        }).ToList();

    [Fact]
    public void Title_card_stands_where_the_title_column_does()
    {
        using var db = new TempDatabase();
        var repo  = db.Constructor;
        var col   = SampleData.AddCollection(repo, "События").Id!.Value;
        var first = SampleData.AddField(repo, col, "Проверка", position: 10).Id!.Value;
        SampleData.AddField(repo, col, "Итог", position: 20);
        var rid   = SampleData.AddRecord(repo, col, "Событие").Id!.Value;

        var vm = new RecordPageViewModel(repo, rid, col);
        Assert.Equal(new[] { "title", "Проверка", "Итог" }, Order(vm));
        Assert.Equal("Название", vm.TitleLabel);

        // Колонку «Название» сдвинули и переименовали в таблице — карточка следом.
        repo.SaveColumnOrder(col, [first.ToString(), TableRowVm.TitleKey]);
        repo.SetSystemFieldName(col, TableRowVm.TitleKey, "Тема", "Название");

        vm = new RecordPageViewModel(repo, rid, col);
        Assert.Equal(new[] { "Проверка", "title", "Итог" }, Order(vm));
        Assert.Equal("Тема", vm.TitleLabel);
    }

    [Fact]
    public async Task Typed_title_is_trimmed_and_empty_is_stored_as_placeholder()
    {
        using var db = new TempDatabase();
        var repo = db.Constructor;
        var col  = SampleData.AddCollection(repo, "События").Id!.Value;
        var rid  = SampleData.AddRecord(repo, col, "Событие").Id!.Value;
        var vm   = new RecordPageViewModel(repo, rid, col);

        vm.SaveTitleInput("  Длинное название события  ");
        await SharedCellEditTests.WaitForSave(db);
        Assert.Equal("Длинное название события", repo.GetRecord(rid, refresh: true)!.Title);
        Assert.Equal("Длинное название события", vm.EditableTitle);

        vm.SaveTitleInput("   ");
        await SharedCellEditTests.WaitForSave(db);
        Assert.Equal("Без названия", repo.GetRecord(rid, refresh: true)!.Title);
        Assert.Equal("", vm.EditableTitle);   // полям ввода «Без названия» — плейсхолдер, не текст

        // Многострочное (импорт) хранится как есть, без крайних пробелов.
        vm.SaveTitleInput("Первая\nВторая\n");
        await SharedCellEditTests.WaitForSave(db);
        Assert.Equal("Первая\nВторая", repo.GetRecord(rid, refresh: true)!.Title);
    }
}
