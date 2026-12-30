using SmartBase.ViewModels.ConstructorDb;

namespace SmartBase.Tests.Unit;

/// <summary>
/// Контракт табличного кеша связей (батч видимой страницы вместо N точечных GetLinks): Prime кладет
/// и пустые наборы, TryGet различает «нет ребра» и «не прогрето», Invalidate/Clear сбрасывают.
/// </summary>
public sealed class RelationLinksCacheTests
{
    private static Dictionary<int, List<(int Id, string Title)>> Batch(params (int Rec, (int, string)[] Links)[] rows)
    {
        var d = new Dictionary<int, List<(int Id, string Title)>>();
        foreach (var (rec, links) in rows) d[rec] = links.ToList();
        return d;
    }

    [Fact]
    public void Changed_target_is_matched_by_both_database_and_record_in_loaded_columns()
    {
        var cache = new RelationLinksCache();
        var ids = new HashSet<int> { 17, 31 };
        cache.Prime(5, [1, 2], Batch((1, [(42, "Иван")])));
        cache.PrimeTargets(7, [1, 2], new Dictionary<int, List<(SmartBase.Core.Models.RelationTarget, string)>>
        {
            [1] = [(new(83, 31), "Другой клиент")]
        });
        Assert.True(cache.References(1, 83, ids));
        Assert.False(cache.References(2, 83, ids));
        Assert.False(cache.References(1, 81, ids));
        Assert.False(cache.References(1, 0, ids));
        Assert.True(cache.References(1, 0, ids, ownDb: 83));
        Assert.False(cache.References(1, 0, ids, ownDb: 81));
        cache.Invalidate(7, 1);
        Assert.False(cache.References(1, 83, ids));
        ids.Add(42);
        Assert.True(cache.References(1, 0, ids));
        cache.ForgetRecord(1);
        Assert.False(cache.References(1, 0, ids));
    }

    [Fact]
    public void Prime_stores_links_and_empties_for_records_without_edges()
    {
        var cache = new RelationLinksCache();
        var batch = Batch((10, [(1, "A"), (2, "B")]));   // у записи 11 ребер нет

        cache.Prime(fieldId: 5, recordIds: [10, 11], batch);

        Assert.True(cache.TryGet(5, 10, out var l10));
        Assert.Equal([(1, "A"), (2, "B")], l10);
        Assert.True(cache.TryGet(5, 11, out var l11));   // прогрето, но пусто (не будет перезапроса)
        Assert.Empty(l11);
    }

    [Fact]
    public void TryGet_misses_for_unprimed_record_or_field()
    {
        var cache = new RelationLinksCache();
        cache.Prime(5, [10], Batch((10, [(1, "A")])));

        Assert.False(cache.TryGet(5, 99, out _));   // запись не прогрета
        Assert.False(cache.TryGet(6, 10, out _));   // другое поле не прогрето
    }

    [Fact]
    public void Scrolling_across_many_links_keeps_local_and_foreign_targets_on_the_visible_page()
    {
        var cache = new RelationLinksCache();
        var rows = Enumerable.Range(1, 200).ToArray();
        Dictionary<int, List<(SmartBase.Core.Models.RelationTarget Target, string Display)>> batch = new()
        {
            [1] = [(new(0, 7), "Здесь"), (new(9, 7), "Там")],
        };
        cache.PrimeTargets(1, rows, batch);
        // Двадцать тысяч ячеек — старый предел, на котором исчезали даже видимые подписи.
        for (int i = 2; i <= 102; i++) cache.PrimeTargets(i, rows, batch);
        Assert.True(cache.TryGetTargets(1, 1, out var targets));
        Assert.Equal(batch[1], targets);
        Assert.True(cache.TryGet(1, 1, out var local));
        Assert.Equal((7, "Здесь"), Assert.Single(local));
        Assert.True(cache.TryGetTargets(102, 2, out var empty));
        Assert.Empty(empty);
        cache.Invalidate(1, 1);
        Assert.False(cache.TryGetTargets(1, 1, out _));
        Assert.True(cache.TryGetTargets(102, 1, out _));
    }

    [Fact]
    public void Invalidate_and_clear_drop_entries()
    {
        var cache = new RelationLinksCache();
        cache.Prime(5, [10, 11], Batch((10, [(1, "A")]), (11, [(2, "B")])));

        cache.Invalidate(5, 10);
        Assert.False(cache.TryGet(5, 10, out _));   // сброшено точечно
        Assert.True(cache.TryGet(5, 11, out _));    // соседняя запись цела

        cache.Clear();
        Assert.False(cache.TryGet(5, 11, out _));   // все сброшено
    }
}
