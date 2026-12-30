using SmartBase.Database;

namespace SmartBase.Tests.Unit;

/// <summary>
/// Копилка своих коммитов (<see cref="ChangeBatch"/>): сводит пачку коммитов по базе в один
/// итог — набор типов, момент последнего коммита, признак структурности, — и сообщает, когда
/// пора заводить таймер обновления.
/// </summary>
public sealed class ChangeBatchTests
{
    private static ChangeBus.Change Rec(string action = "update") => new(action, "record", null);
    private static ChangeBus.Change Field()                        => new("create", "field", "Коллекция");

    // Пачка из одних чужих правок помечена: таблица с отбором пересчитывает весь список с паузой.
    // Хоть одна своя правка в пачке снимает метку — свое обновляется без паузы.
    [Fact]
    public void Only_remote_cell_updates_with_known_rows_may_skip_the_count()
    {
        var batch = new ChangeBatch();
        ChangeBus.Change Cell(int row) => Rec() with { Scope = ChangeScope.For(1, 0, row) };
        batch.Add("a", [Cell(8), Cell(8)], 1, remote: true);
        batch.Add("a", [Cell(11)], 2, remote: true);
        Assert.Equal([8, 11], Assert.Single(batch.Drain()).EditedRecords!.Order());
        batch.Add("a", [Cell(8), Rec("delete")], 3, remote: true);
        Assert.Null(Assert.Single(batch.Drain()).EditedRecords);
        batch.Add("a", [Cell(8), Rec()], 4, remote: true);
        Assert.Null(Assert.Single(batch.Drain()).EditedRecords);
        batch.Add("a", [new("update", "records", "Коллекция")
            { Scope = ChangeScope.Batch(1, [8, 11, 12], 23) }], 5, remote: true);
        var links = Assert.Single(batch.Drain());
        Assert.False(links.Structural);
        Assert.Equal([8, 11, 12], links.EditedRecords!.Order());
        batch.Add("a", [Cell(8)], 5, remote: false);
        Assert.Null(Assert.Single(batch.Drain()).EditedRecords);
    }

    [Fact]
    public void Entry_is_remote_only_when_every_change_came_from_the_poller()
    {
        var batch = new ChangeBatch();
        batch.Add(@"C:\db\a.db", [Rec()], 10, remote: true);
        batch.Add(@"C:\db\a.db", [Rec()], 11, remote: true);
        batch.Add(@"C:\db\b.db", [Rec()], 12, remote: true);
        batch.Add(@"C:\db\b.db", [Rec()], 13);

        var entries = batch.Drain().ToDictionary(e => e.DbPath, StringComparer.OrdinalIgnoreCase);

        Assert.True(entries[@"C:\db\a.db"].Remote);
        Assert.False(entries[@"C:\db\b.db"].Remote);
        Assert.True(entries[@"C:\db\b.db"].HasRemote);
    }

    [Fact]
    public void Continuous_changes_request_one_timer_and_cannot_postpone_refresh_forever()
    {
        static long Ms(int milliseconds) => System.Diagnostics.Stopwatch.Frequency * milliseconds / 1000;
        var batch = new ChangeBatch();
        Assert.Null(batch.RefreshDelay(Ms(0)));
        Assert.True(batch.Add("local", [Rec()], Ms(0)));
        for (var i = 1; i <= 14; i++)
            Assert.False(batch.Add("remote", [Rec()], Ms(i * 100), remote: true));
        var wait = batch.RefreshDelay(Ms(1400));
        Assert.InRange(wait!.Value.TotalMilliseconds, 99, 101);
        Assert.Equal(TimeSpan.Zero, batch.RefreshDelay(Ms(1501)));
        Assert.Equal(2, batch.Drain().Count);
        Assert.Null(batch.RefreshDelay(Ms(1600)));
        Assert.True(batch.Add("remote", [Rec()], Ms(2000), remote: true));
        Assert.False(batch.Add("local", [Rec()], Ms(2200)));
        Assert.InRange(batch.RefreshDelay(Ms(2300))!.Value.TotalMilliseconds, 199, 201);
        Assert.Equal(TimeSpan.Zero, batch.RefreshDelay(Ms(2501)));
    }

    [Fact]
    public void First_add_reports_empty_before_and_later_adds_do_not()
    {
        var batch = new ChangeBatch();

        Assert.True(batch.IsEmpty);
        Assert.True(batch.Add(@"C:\db\a.db", [Rec()], 10));
        Assert.False(batch.Add(@"C:\db\a.db", [Rec()], 11));
        Assert.False(batch.Add(@"C:\db\b.db", [Rec()], 12));
        Assert.False(batch.IsEmpty);
    }

    [Fact]
    public void Drain_merges_commits_of_one_database_and_keeps_the_latest_stamp()
    {
        var batch = new ChangeBatch();
        batch.Add(@"C:\db\a.db", [Rec("create")], 10);
        batch.Add(@"C:\DB\A.DB", [Rec("update"), Rec("delete")], 30);   // тот же файл иным регистром
        batch.Add(@"C:\db\a.db", [Rec()], 20);                          // запоздавший — момент не откатывает

        var entries = batch.Drain();

        var one = Assert.Single(entries);
        Assert.Equal(30, one.Stamp);
        Assert.Equal(["record"], one.Types.ToList());
        Assert.False(one.Structural);
        Assert.True(batch.IsEmpty);
    }

    [Fact]
    public void Structural_flag_follows_groups_collections_and_fields()
    {
        var batch = new ChangeBatch();
        batch.Add("a", [Rec()], 1);
        batch.Add("a", [Field()], 2);
        batch.Add("b", [new ChangeBus.Change("delete", "records", null)], 3);

        var byPath = batch.Drain().ToDictionary(e => e.DbPath);

        Assert.True(byPath["a"].Structural);
        Assert.Equal(["field", "record"], byPath["a"].Types.Order().ToList());
        Assert.False(byPath["b"].Structural);
    }

    [Fact]
    public void Drain_on_empty_batch_returns_nothing()
    {
        var batch = new ChangeBatch();
        Assert.Empty(batch.Drain());
        Assert.True(batch.IsEmpty);
    }
}
