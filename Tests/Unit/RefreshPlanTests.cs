using SmartBase.Views;
using static SmartBase.Views.RefreshPlan;

namespace SmartBase.Tests.Unit;

/// <summary>
/// Правило «что перечитать после своего коммита» (<see cref="RefreshPlan"/>): автор правки не
/// перечитывается, устаревшие части перечитываются, ввод не затирается, скрытые разделы не
/// трогаются, таблица отличает структуру от строк.
/// </summary>
public sealed class RefreshPlanTests
{
    private const long Commit = 50;
    private const long Fresh  = 100;   // читали ПОСЛЕ коммита
    private const long Old    = 10;    // читали ДО коммита

    // Экран, где все части свежие: любой шаг в плане — только от явно состаренной отметки.
    private static Screen AllFresh(string module = "constructor", bool structural = false) => new(
        CommitStamp:             Commit,
        Structural:              structural,
        ActiveModule:            module,
        CalendarSidebarStamp:    Fresh,
        TasksSidebarStamp:       Fresh,
        ConstructorSidebarStamp: Fresh,
        CalendarStamp:           Fresh,
        TasksStamp:              Fresh,
        ConstructorShowsDb:      true,
        ConstructorStamp:        Fresh,
        CellEditing:             false,
        RecordPanelShowsDb:      true,
        RecordPanelStamp:        Fresh,
        RecordPanelFocused:      false);

    [Fact]
    public void Stale_means_read_before_commit_and_no_commit_is_never_stale()
    {
        Assert.True(IsStale(Old, Commit));
        Assert.False(IsStale(Commit, Commit));
        Assert.False(IsStale(Fresh, Commit));
        Assert.False(IsStale(0, 0));       // раздел еще ничего не читал, коммитов не было
        Assert.True(IsStale(0, Commit));   // раздел ничего не читал, а коммит был
    }

    // Таблица другой базы, которая ссылается на эту свойством «Связь», показывает ее данные
    // (названия целей, подстановки): правка этой базы обновляет ее строки, но не колонки.
    // Таблица без такой ссылки правкой чужой базы не трогается.
    [Fact]
    public void A_table_of_another_database_refreshes_rows_only_when_it_links_here()
    {
        var other = AllFresh() with { ConstructorShowsDb = false, ConstructorStamp = Old, RecordPanelShowsDb = false };

        Assert.Equal(Steps.None, After(other));
        Assert.Equal(Steps.ConstructorRows, After(other with { ConstructorLinksDb = true }));
        Assert.Equal(Steps.ConstructorRows, After(other with { ConstructorLinksDb = true, Structural = true,
            CalendarSidebarStamp = Fresh, TasksSidebarStamp = Fresh, ConstructorSidebarStamp = Fresh }));
        Assert.Equal(Steps.Retry, After(other with { ConstructorLinksDb = true, CellEditing = true }));
    }

    // Пересчет всего списка таблицы по чужой правке — не чаще раза в паузу; первый — сразу.
    [Fact]
    public void Remote_full_reload_waits_for_the_rest_of_the_gap()
    {
        Assert.Equal(0, RemoteFullReloadWait(lastAt: 0, now: 1_000));
        Assert.Equal(RemoteFullReloadGapMs - 1_000, RemoteFullReloadWait(lastAt: 10_000, now: 11_000));
        Assert.Equal(0, RemoteFullReloadWait(lastAt: 10_000, now: 10_000 + RemoteFullReloadGapMs));
        Assert.Equal(0, RemoteFullReloadWait(lastAt: 10_000, now: 60_000));
    }

    [Fact]
    public void Nothing_stale_means_nothing_to_do()
    {
        Assert.Equal(Steps.None, After(AllFresh()));
        Assert.Equal(Steps.None, After(AllFresh(structural: true)));
    }

    [Fact]
    public void Author_of_the_edit_is_skipped_and_stale_parts_are_refreshed()
    {
        // Правка ячейки: таблица обновила себя (свежая), панель показывала ту же базу и устарела.
        var steps = After(AllFresh() with { RecordPanelStamp = Old });

        Assert.Equal(Steps.RecordPanel, steps);
    }

    [Fact]
    public void Structural_commit_rebuilds_only_stale_sidebars_and_the_whole_table()
    {
        var steps = After(AllFresh(structural: true) with
        {
            CalendarSidebarStamp = Old,
            TasksSidebarStamp    = Old,
            ConstructorStamp     = Old,
        });

        Assert.True(steps.Has(Steps.CalendarSidebar));
        Assert.True(steps.Has(Steps.TasksSidebar));
        Assert.False(steps.Has(Steps.ConstructorSidebar));   // свежий — свой раздел уже перестроил
        Assert.True(steps.Has(Steps.ConstructorFull));
        Assert.False(steps.Has(Steps.ConstructorRows));
    }

    [Fact]
    public void Record_commit_refreshes_rows_in_place_and_leaves_sidebars_alone()
    {
        var steps = After(AllFresh() with
        {
            CalendarSidebarStamp    = Old,
            TasksSidebarStamp       = Old,
            ConstructorSidebarStamp = Old,
            ConstructorStamp        = Old,
        });

        Assert.Equal(Steps.ConstructorRows, steps);
    }

    [Fact]
    public void Only_the_visible_aggregate_section_is_reread()
    {
        var stale = AllFresh() with { CalendarStamp = Old, TasksStamp = Old };

        Assert.Equal(Steps.Calendar, After(stale with { ActiveModule = "calendar" }));
        Assert.Equal(Steps.Tasks,    After(stale with { ActiveModule = "tasks" }));
        Assert.Equal(Steps.None,     After(stale with { ActiveModule = "constructor" }));
        Assert.Equal(Steps.None,     After(stale with { ActiveModule = "notes" }));
    }

    [Fact]
    public void Table_of_another_database_and_closed_panel_are_not_touched()
    {
        var steps = After(AllFresh() with
        {
            ConstructorShowsDb = false, ConstructorStamp  = Old,
            RecordPanelShowsDb = false, RecordPanelStamp  = Old,
        });

        Assert.Equal(Steps.None, steps);
    }

    [Fact]
    public void Typing_in_a_cell_defers_the_table_but_not_the_rest()
    {
        var steps = After(AllFresh(module: "calendar") with
        {
            ConstructorStamp = Old, CellEditing = true,
            RecordPanelStamp = Old,
            CalendarStamp    = Old,
        });

        Assert.True(steps.Has(Steps.Retry));
        Assert.False(steps.Has(Steps.ConstructorRows));
        Assert.False(steps.Has(Steps.ConstructorFull));
        Assert.True(steps.Has(Steps.RecordPanel));   // фокус не в панели — ее перечитать можно
        Assert.True(steps.Has(Steps.Calendar));
    }

    [Fact]
    public void Focus_in_the_record_panel_defers_the_panel_only()
    {
        var steps = After(AllFresh() with
        {
            RecordPanelStamp = Old, RecordPanelFocused = true,
            ConstructorStamp = Old,
        });

        Assert.True(steps.Has(Steps.Retry));
        Assert.False(steps.Has(Steps.RecordPanel));
        Assert.True(steps.Has(Steps.ConstructorRows));
    }

    [Fact]
    public void No_retry_when_nobody_is_typing()
    {
        var steps = After(AllFresh() with { ConstructorStamp = Old, RecordPanelStamp = Old });

        Assert.False(steps.Has(Steps.Retry));
        Assert.True(steps.Has(Steps.ConstructorRows));
        Assert.True(steps.Has(Steps.RecordPanel));
    }

    [Fact]
    public void A_commit_in_a_source_database_rereads_the_backlinks_only()
    {
        // Коммит в другой базе, на которую смотрит блок ссылок: сама панель показывает другую базу.
        var source = AllFresh() with
        {
            RecordPanelShowsDb = false, RecordPanelStamp = Old,
            RecordPanelBacklinkSource = true, RecordPanelBacklinksStamp = Old,
        };
        Assert.Equal(Steps.RecordPanelBacklinks, After(source));
        // Блок прочитан после коммита — нечего делать; база не источник — тоже.
        Assert.Equal(Steps.None, After(source with { RecordPanelBacklinksStamp = Fresh }));
        Assert.Equal(Steps.None, After(source with { RecordPanelBacklinkSource = false }));
    }

    [Fact]
    public void Backlinks_ride_with_the_whole_panel_and_typing_does_not_reread_them()
    {
        var own = AllFresh() with
        {
            RecordPanelStamp = Old, RecordPanelBacklinkSource = true, RecordPanelBacklinksStamp = Old,
        };
        // Перечитанная панель читает и ссылки.
        Assert.Equal(Steps.RecordPanel, After(own));
        // Набор в панели: коммиты своей базы — сам набор; ссылки прочитает панель целиком, когда
        // повтор ее перечитает.
        Assert.Equal(Steps.Retry, After(own with { RecordPanelFocused = true }));
        Assert.Equal(Steps.None, After(own with { RecordPanelStamp = Fresh, RecordPanelFocused = true }));
        // Коммит в другой базе во время набора: ссылки читаются сразу, панель применит их, когда
        // поле освободится, и повтора ради них нет.
        Assert.Equal(Steps.RecordPanelBacklinks,
            After(own with { RecordPanelShowsDb = false, RecordPanelFocused = true }));
    }

    // Пачка чужих правок в нескольких базах, каждая из которых показана в открытой таблице (своя
    // база и базы, на которые таблица ссылается) и в панели записи: при чужих правках отметки
    // таблицы и панели не сравниваются, поэтому устаревшими их признает каждая база. Перечитать
    // их нужно один раз на пачку, а боковые панели остаются за каждой базой.
    [Fact]
    public void A_batch_over_several_databases_rereads_the_table_and_the_panel_once()
    {
        var round = new Round();
        var own   = AllFresh(structural: true) with { ConstructorStamp = 0, RecordPanelStamp = 0, CalendarSidebarStamp = Old };
        var other = AllFresh() with { ConstructorShowsDb = false, ConstructorLinksDb = true, ConstructorStamp = 0, RecordPanelStamp = 0 };

        round.Add(After(own), Steps.None, remote: true);
        round.Add(After(other), Steps.None, remote: true);
        round.Add(After(other), Steps.None, remote: true);

        // Полная пересборка своей базы покрывает строки, нужные базам по связи.
        Assert.Equal(Steps.ConstructorFull | Steps.RecordPanel, round.Run);
        Assert.Equal(Steps.None, round.Waiting);
        Assert.True(round.RowsRemote);
    }

    [Fact]
    public void Own_change_in_the_batch_rereads_rows_without_the_remote_pause()
    {
        var rows = After(AllFresh() with { ConstructorStamp = Old });
        var remoteOnly = new Round();
        remoteOnly.Add(rows, Steps.None, remote: true);
        remoteOnly.Add(rows, Steps.None, remote: true);
        Assert.Equal(Steps.ConstructorRows, remoteOnly.Run);
        Assert.True(remoteOnly.RowsRemote);

        var mixed = new Round();
        mixed.Add(rows, Steps.None, remote: true);
        mixed.Add(rows, Steps.None, remote: false);
        Assert.False(mixed.RowsRemote);

        // Правка в базе без открытой таблицы не снимает паузу.
        var elsewhere = new Round();
        elsewhere.Add(rows, Steps.None, remote: true);
        elsewhere.Add(Steps.None, Steps.None, remote: false);
        Assert.True(elsewhere.RowsRemote);
    }

    // Перечитанная целиком панель читает и блок ссылок: отдельное чтение блока по другой базе пачки
    // не нужно. Без чтения панели блок по базе-источнику перечитывается.
    [Fact]
    public void Whole_panel_in_the_batch_covers_the_backlinks()
    {
        var panel  = After(AllFresh() with { RecordPanelStamp = Old });
        var source = After(AllFresh() with
        {
            RecordPanelShowsDb = false, RecordPanelBacklinkSource = true, RecordPanelBacklinksStamp = Old,
        });
        Assert.Equal(Steps.RecordPanelBacklinks, source);

        var both = new Round();
        both.Add(panel, Steps.None, remote: true);
        both.Add(source, Steps.None, remote: true);
        Assert.Equal(Steps.RecordPanel, both.Run);

        var only = new Round();
        only.Add(source, Steps.None, remote: true);
        Assert.Equal(Steps.RecordPanelBacklinks, only.Run);
    }

    // Отложенное до конца ввода — только у плана с повтором и только то, что этот план не выполнил.
    [Fact]
    public void Waiting_parts_are_collected_from_plans_with_a_retry()
    {
        var typing = AllFresh(module: "calendar") with { ConstructorStamp = Old, CellEditing = true, CalendarStamp = Old };
        var steps = After(typing);
        var waiting = After(typing with { CellEditing = false, RecordPanelFocused = false });

        var round = new Round();
        round.Add(steps, waiting, remote: true);
        round.Add(After(AllFresh() with { RecordPanelStamp = Old }), Steps.Calendar, remote: true);

        Assert.Equal(Steps.Calendar | Steps.RecordPanel | Steps.Retry, round.Run);
        Assert.Equal(Steps.ConstructorRows, round.Waiting);

        var calm = new Round();
        calm.Add(After(AllFresh() with { ConstructorStamp = Old }), Steps.ConstructorRows, remote: true);
        Assert.Equal(Steps.None, calm.Waiting);
    }

    [Fact]
    public void Retry_round_after_typing_finds_the_rest_already_fresh()
    {
        // Первый заход: таблица в редакторе, календарь устарел → календарь перечитан, таблица ждет.
        // Второй заход с тем же коммитом: календарь уже свежий, редактор закрыт → только строки.
        var second = After(AllFresh(module: "calendar") with { ConstructorStamp = Old, CellEditing = false });

        Assert.Equal(Steps.ConstructorRows, second);
    }
}
