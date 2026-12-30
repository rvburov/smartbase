using SmartBase.Core.Models;
using SmartBase.Core.Search;
using SmartBase.Core.Importers;
using SmartBase.Database;
using SmartBase.Database.Repositories;

namespace SmartBase.Tests.Integration;

public sealed class SectionPermissionTests
{
    private static readonly DateTime Day = new(2026, 9, 14);
    private static CalendarRecord Event(int? collection) => new()
    {
        CollectionId = collection, Title = "Встреча", Description = "План",
        StartDt = Day.AddHours(9), EndDt = Day.AddHours(10),
    };

    private static void Restrict(TempDatabase db, int? collection, PermAction deny) =>
        Restrict(db.Manager, collection, deny);

    private static void Restrict(DatabaseManager db, int? collection, PermAction deny)
    {
        var me = db.Context.DbUsers.Single(u => u.Id == db.Permissions.CurrentUserId);
        db.Permissions.SetMask(me.Id, collection, (int)(PermAction.All & ~deny));
        me.IsAdmin = false;
        db.Context.SaveChanges();
        db.Permissions.Reload(notify: false);
    }

    [Fact]
    public async Task Calendar_filters_hidden_collections_even_without_sidebar()
    {
        using var db = new TempDatabase();
        var repo = db.Constructor;
        var hidden = SampleData.AddCollection(repo).Id!.Value;
        var open = SampleData.AddCollection(repo, "Открытая").Id!.Value;
        repo.AddCalendarRecord(Event(hidden));
        repo.AddCalendarRecord(Event(open));
        var end = Day.AddDays(1);
        Assert.Equal(2, repo.GetCalendarRecordsByRange(Day, end).Count);
        var notices = new Notifications.DueEventCache();
        // События уже попали в пятиминутное окно до отзыва доступа.
        Assert.Empty(notices.Decide([db.Manager], _ => 1, Day, Day.AddHours(9).AddMinutes(-1), 5).Banners);
        var columns = repo.GetExportColumnsIsolated(hidden, false);
        Restrict(db, hidden, PermAction.ViewCollection);
        Assert.Equal(open, Assert.Single(notices.Decide([db.Manager], _ => 1,
            Day.AddHours(9).AddMinutes(-1), Day.AddHours(9), 5).Banners).Record!.CollectionId);
        Assert.Equal(open, Assert.Single(repo.ReadNotificationStartsIsolated(db.Manager.DbId, Day, end, 6)).CollectionId);
        Assert.Equal(1, repo.CountNotificationStartsIsolated(Day, end));
        Assert.Throws<PermissionDeniedException>(() => repo.GetExportColumnsIsolated(hidden, false));
        Assert.Throws<PermissionDeniedException>(() => repo.CountRecordsIsolated(hidden));
        Assert.Throws<PermissionDeniedException>(() => repo.ReadExportRowsIsolated(hidden, columns, false, default).ToList());
        var both = new HashSet<int> { hidden, open };
        Assert.Equal(open, Assert.Single(repo.GetCalendarRecordsByRangeIsolated(Day, end)).CollectionId);
        Assert.Equal(open, Assert.Single(await repo.LoadCalendarGridRangeAsync(Day, end, both, 10)).CollectionId);
        Assert.Equal(1, await repo.CountCalendarDayEventsAsync(Day, end, both));
        Assert.Equal(1, repo.GetCalendarDayCountsByRange(Day, end, null).Sum(d => d.Count));
        Assert.DoesNotContain(hidden, (await repo.LoadDiagramStatsAsync(Day, end, null)).Keys);
        Assert.Empty(repo.GetCalendarRecordsByRange(Day, end, new HashSet<int> { hidden }));
    }

    [Fact]
    public void Search_rechecks_a_plan_created_before_revocation()
    {
        using var db = new TempDatabase();
        var repo = db.Constructor;
        var col = SampleData.AddCollection(repo).Id!.Value;
        SampleData.AddRecord(repo, col, "Тема");
        var scans = new[] { new RecordScan { CollectionId = col, AllRecords = true } };
        var found = new List<SearchRecordRow>();
        void Search() => repo.SearchRecordsIsolated(scans, batch => { found.AddRange(batch); return true; }, default);
        Search();
        Assert.Single(found);
        found.Clear();
        Restrict(db, col, PermAction.ViewCollection);
        Search();
        Assert.Empty(found);
    }

    [Fact]
    public async Task Tasks_filter_hidden_collections_and_old_page_requests()
    {
        using var db = new TempDatabase();
        var repo = db.Constructor;
        var hidden = SampleData.AddCollection(repo).Id!.Value;
        var open = SampleData.AddCollection(repo, "Открытая").Id!.Value;
        var task = repo.AddTaskRecord(hidden, "Скрытая", "", "", "", null);
        repo.AddTaskRecord(open, "Открытая", "", "", "", null);
        var stats = repo.GetTaskCollectionStats();
        var view = new ConstructorRepository.TaskView("All", "", [], Day);
        Restrict(db, hidden, PermAction.ViewCollection);
        Assert.Equal(open, Assert.Single(repo.GetTaskRecords()).CollectionId);
        Assert.Equal(open, Assert.Single((await repo.GetTaskCollectionStatsAsync()).Keys));
        Assert.Empty(repo.GetTaskRecordsByIds(hidden, [task.Id!.Value]));
        Assert.Empty(await repo.LoadTaskPageAsync(hidden, stats[hidden], view, false, 0, 10));
        Assert.Equal(1, (await repo.CountTaskViewsAsync(stats, [view], 100))[view.Key]);
        Assert.Equal(0, repo.CountTaskView(hidden, stats[hidden], view).Total);
    }

    [Fact]
    public void Create_and_edit_are_independent_in_all_sections()
    {
        using var db = new TempDatabase();
        var repo = db.Constructor;
        var col = SampleData.AddCollection(repo).Id!.Value;
        repo.EnsureTaskCollection(col);
        Restrict(db, col, PermAction.EditRecord);
        var ev = repo.AddCalendarRecord(Event(col));
        var task = repo.AddTaskRecord(col, "Задача", "Исполнитель", "", "Новая", null);
        Assert.Equal("План", repo.GetRecordDescription(ev.Id!.Value));
        Assert.Equal("Исполнитель", Assert.Single(repo.GetTaskRecordsByIds(col, [task.Id!.Value])).Executor);
        ev.Description = task.Description = "Правка";
        Assert.Throws<PermissionDeniedException>(() => repo.UpdateCalendarRecord(ev));
        Assert.Throws<PermissionDeniedException>(() => repo.UpdateTaskRecord(task));
        Assert.Throws<PermissionDeniedException>(() => repo.SetRecordTitle(ev.Id.Value, "Правка"));
        Assert.Throws<PermissionDeniedException>(() => repo.SetRecordDescription(task.Id.Value, "Правка"));
        Assert.Equal("План", repo.GetRecordDescription(ev.Id.Value));
        Assert.Equal("", repo.GetRecordDescription(task.Id.Value));
    }

    [Fact]
    public void Edit_without_create_can_change_existing_cards_but_not_add_new_ones()
    {
        using var db = new TempDatabase();
        var repo = db.Constructor;
        var col = SampleData.AddCollection(repo).Id!.Value;
        var ev = repo.AddCalendarRecord(Event(col));
        var task = repo.AddTaskRecord(col, "Задача", "", "", "", null);
        Restrict(db, col, PermAction.CreateRecord);
        ev.Description = "Событие";
        task.Description = "Задание";
        repo.UpdateCalendarRecord(ev);
        repo.UpdateTaskRecord(task);
        Assert.Equal("Событие", repo.GetRecordDescription(ev.Id!.Value));
        Assert.Equal("Задание", repo.GetRecordDescription(task.Id!.Value));
        Assert.Throws<PermissionDeniedException>(() => repo.AddCalendarRecord(Event(col)));
        Assert.Throws<PermissionDeniedException>(() => repo.AddTaskRecord(col, "Еще", "", "", "", null));
        Assert.Throws<PermissionDeniedException>(() => repo.AddRecordIsolated(new DbRecord { CollectionId = col }, null));
        Assert.Equal(2, repo.GetRecords(col).Count);
    }

    [Fact]
    public async Task Paste_checks_revoked_permission_even_before_the_window_refreshes()
    {
        using var db = new TempDatabase();
        var repo = db.Constructor;
        var col = SampleData.AddCollection(repo).Id!.Value;
        var field = SampleData.AddField(repo, col, "Код").Id!.Value;
        var row = SampleData.AddRecord(repo, col, "А").Id!.Value;
        var me = db.Context.DbUsers.Single(u => u.Id == db.Permissions.CurrentUserId);
        db.Permissions.SetMask(me.Id, col, (int)(PermAction.All & ~PermAction.EditRecord));
        me.IsAdmin = false;
        db.Context.SaveChanges();
        Assert.True(db.Permissions.IsAdmin);
        await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            repo.SetCellsBulkIsolatedAsync(col, [new(row, field, "Правка")], null, "Вставка"));
        Assert.Empty(repo.GetFieldValues(row));
        await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            repo.GridBatchWorkAsync(r => r.SetCellsBulk(col, [new(row, field, "Правка")], null, "Вставка")));
        Assert.Empty(repo.GetFieldValues(row));
    }

    [Fact]
    public void Default_collection_cannot_bypass_create_denial()
    {
        using var db = new TempDatabase();
        var repo = db.Constructor;
        var col = SampleData.AddCollection(repo, "Без названия").Id!.Value;
        Restrict(db, col, PermAction.CreateRecord);
        Assert.Throws<PermissionDeniedException>(() => repo.AddCalendarRecord(Event(null)));
        Assert.Throws<PermissionDeniedException>(() => repo.AddTaskRecord(null, "Задача", "", "", "", null));
        Assert.Empty(repo.GetRecords(col));
        Assert.Empty(repo.GetFields(col));
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("sqlite-shared")]
    [InlineData("postgres")]
    public async Task Closed_collection_blocks_stale_cards_and_queued_edits(string profile)
    {
        using var db = new MultiUserTestDatabase(profile);
        var repo = db.Repo;
        var col = SampleData.AddCollection(repo).Id!.Value;
        var ev = repo.AddCalendarRecord(Event(col));
        var task = repo.AddTaskRecord(col, "Задача", "", "", "", null);
        Restrict(db.Manager, col, PermAction.ViewCollection);
        Assert.Empty(await repo.LoadCalendarGridRangeAsync(Day, Day.AddDays(1), null, 5));
        Assert.Empty(await repo.GetTaskCollectionStatsAsync());
        ev.Title = task.Title = "Правка";
        Assert.Throws<PermissionDeniedException>(() => repo.UpdateCalendarRecord(ev));
        Assert.Throws<PermissionDeniedException>(() => repo.UpdateTaskRecord(task));
        Assert.Throws<PermissionDeniedException>(() =>
            repo.SaveSharedCell(ev.Id!.Value, null, "Встреча", "Правка", col));
        Assert.Equal("Встреча", db.Manager.Context.DbRecords.Single(r => r.Id == ev.Id).Title);
    }

    [Theory]
    [InlineData(PermAction.DeleteCollection)]
    [InlineData(PermAction.DuplicateCollection)]
    public void Group_respects_nested_collection_override(PermAction denied)
    {
        using var db = new TempDatabase();
        var repo = db.Constructor;
        var group = repo.AddGroup(new DbGroup { Name = "Группа" }).Id!.Value;
        var child = repo.AddGroup(new DbGroup { Name = "Внутри", ParentId = group }).Id!.Value;
        var col = SampleData.AddCollection(repo, groupId: child).Id!.Value;
        Restrict(db, col, denied);
        if (denied == PermAction.DeleteCollection)
            Assert.Throws<PermissionDeniedException>(() => repo.DeleteGroupIsolated(group));
        else
            Assert.Throws<PermissionDeniedException>(() => repo.DuplicateGroupIsolated(group));
        Assert.Single(repo.GetAllCollections());
        Assert.Equal(2, repo.GetAllGroups().Count);
    }

    [Fact]
    public void Import_can_initialize_columns_without_permission_to_edit_them_later()
    {
        using var db = new TempDatabase();
        var repo = db.Constructor;
        Restrict(db, null, PermAction.EditField | PermAction.EditRecord);
        var col = repo.ImportStreamedCollectionIsolated("Импорт", null, new ImportSchema("Тема", ["Код"], 1, 0),
            [new ImportRow("А", ["1"])], default);
        Assert.Equal("А", Assert.Single(repo.GetRecords(col)).Title);
        Assert.Equal("Тема", repo.GetSystemFieldNames(col)["__title__"]);
        Assert.Throws<PermissionDeniedException>(() => repo.SetSystemFieldName(col, "__title__", "Имя", "Название"));
        Assert.Throws<PermissionDeniedException>(() => repo.SaveColumnOrder(col, ["__title__"]));
    }

    [Theory]
    [InlineData(PermAction.CreateField)]
    [InlineData(PermAction.CreateRecord)]
    public void Import_checks_the_content_before_creating_the_collection(PermAction denied)
    {
        using var db = new TempDatabase();
        Restrict(db, null, denied);
        var error = Assert.Throws<PermissionDeniedException>(() => db.Constructor.ImportStreamedCollection(
            "Импорт", null, new ImportSchema("Название", ["Код"], 1, 0), [new ImportRow("А", ["1"])], default));
        Assert.Equal(denied, error.Action);
        Assert.Empty(db.Constructor.GetAllCollections());
    }

    [Theory]
    [InlineData(PermAction.DeleteRecord)]
    [InlineData(PermAction.CreateField)]
    [InlineData(PermAction.CreateRecord)]
    public void Cross_database_move_checks_source_and_target_before_changing_data(PermAction denied)
    {
        using var from = new TempDatabase();
        using var to = new TempDatabase(2);
        var src = SampleData.AddCollection(from.Constructor).Id!.Value;
        var dst = SampleData.AddCollection(to.Constructor).Id!.Value;
        var field = SampleData.AddField(from.Constructor, src, "Код").Id!.Value;
        var row = SampleData.AddRecord(from.Constructor, src, "А").Id!.Value;
        from.Constructor.SetFieldValue(row, field, "1");
        if (denied == PermAction.DeleteRecord) Restrict(from, src, denied);
        else Restrict(to, dst, denied);
        var error = Assert.Throws<PermissionDeniedException>(() => to.Constructor.MoveRecordsToCollectionIsolated(
            from.Path, src, [row], dst, true, from.LinkId, to.LinkId));
        Assert.Equal(denied, error.Action);
        Assert.Single(from.Constructor.GetRecords(src));
        Assert.Empty(to.Constructor.GetRecords(dst));
        Assert.Empty(to.Constructor.GetFields(dst));
    }

    [Fact]
    public void Shared_order_and_display_settings_require_the_corresponding_rights()
    {
        using var db = new TempDatabase();
        var repo = db.Constructor;
        var col = SampleData.AddCollection(repo).Id!.Value;
        var field = SampleData.AddField(repo, col, "Код").Id!.Value;
        var record = SampleData.AddRecord(repo, col, "Строка").Id!.Value;
        Restrict(db, col, PermAction.EditRecord | PermAction.EditField | PermAction.EditCollection);
        Assert.Throws<PermissionDeniedException>(() => repo.SaveRecordOrder(col, [record]));
        Assert.Throws<PermissionDeniedException>(() => repo.ReorderRecords([record]));
        Assert.Throws<PermissionDeniedException>(() => repo.SaveRecordDisplay(col, [(record, false, 1)]));
        Assert.Throws<PermissionDeniedException>(() => repo.SaveColumnOrder(col, [field.ToString()]));
        Assert.Throws<PermissionDeniedException>(() => repo.ReorderFields([field]));
        Assert.Throws<PermissionDeniedException>(() => repo.SaveColumnDisplay(col, [(field.ToString(), false, 1)]));
        Assert.Throws<PermissionDeniedException>(() => repo.SaveUiSettings(col, true, true, "table"));
    }
}
