using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Database.Repositories;
using SmartBase.Notifications;

namespace SmartBase.Tests.Integration;

public sealed class NotificationStartsTests
{
    private static readonly DateTime Now = new(2026, 12, 28, 13, 15, 0);
    private static void Add(ConstructorRepository repo, int col, int date, DateTime time)
    {
        int id = SampleData.AddRecord(repo, col, time.ToString("O")).Id!.Value;
        repo.SetFieldValue(id, date, new DateValue(time, time.AddHours(1), false).ToStorage());
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public void Dense_window_counts_visible_starts_excludes_overlap_and_keeps_the_right_boundary(string provider)
    {
        using var f = new RelationIntegrityFixture(provider);
        var repo = f.Source.Constructor;
        int col = f.SourceCollection;
        int date = SampleData.AddCalendarDateField(repo, col).Id!.Value;
        int hidden = SampleData.AddField(repo, col, "Скрытая дата", "date").Id!.Value;
        var from = Now.AddMinutes(-1);
        Add(repo, col, date, from);
        Add(repo, col, hidden, Now);
        Add(repo, col, date, Now);
        for (int i = 0; i < 80; i++) Add(repo, col, date, Now.AddMinutes(1));
        var cache = new DueEventCache();
        var tick = cache.Decide([f.Source], _ => 1, from, Now, 5);
        Assert.Equal(1, tick.FiredCount);
        Assert.Equal(f.Source.DbId, Assert.Single(tick.Banners).Record!.DbId);
        Assert.Equal(6, repo.ReadNotificationStartsIsolated(f.Source.DbId, Now, Now.AddMinutes(1), 6).Count);
        var dense = cache.Decide([f.Source], _ => 1, Now, Now.AddMinutes(1), 5);
        Assert.Equal(80, dense.FiredCount);
        Assert.Null(Assert.Single(dense.Banners).Record);
        Assert.Equal(81, repo.CountNotificationStartsIsolated(from, Now.AddMinutes(1)));
        Assert.Empty(cache.Decide([f.Source], _ => 1, dense.NewWatermark, Now.AddMinutes(2), 5).Banners);
    }

    [Fact]
    public void Waiting_database_gets_its_first_reminder_once_and_respects_a_new_watermark()
    {
        using var a = new TempDatabase(51, "А");
        using var b = new TempDatabase(52, "Б");
        var repo = b.Constructor;
        var col = SampleData.AddCollection(repo).Id!.Value;
        int date = SampleData.AddCalendarDateField(repo, col).Id!.Value;
        Add(repo, col, date, Now);
        var cache = new DueEventCache();
        var first = cache.Decide([a.Manager], _ => 1, Now.AddMinutes(-1), Now, 5, [b.Manager.DbId]);
        Assert.Empty(first.Banners);
        var second = cache.Decide([a.Manager, b.Manager], _ => 1, first.NewWatermark, Now.AddSeconds(30), 5);
        Assert.Equal(b.Manager.DbId, Assert.Single(second.Banners).Record!.DbId);
        Assert.Empty(cache.Decide([b.Manager], _ => 1, second.NewWatermark, Now.AddMinutes(1), 5).Banners);

        // Пропуск был до повторного включения уведомлений.
        cache = new();
        cache.Decide([a.Manager], _ => 1, Now.AddMinutes(-1), Now, 5, [b.Manager.DbId]);
        Assert.Empty(cache.Decide([b.Manager], _ => 1, Now.AddSeconds(15), Now.AddMinutes(1), 5).Banners);

        // Тот же слот реестра, но база уже другая.
        using var previous = new TempDatabase(b.Manager.DbId, "Вместо Б");
        cache = new();
        cache.Decide([previous.Manager], _ => throw new TimeoutException(), Now.AddMinutes(-1), Now, 5);
        Assert.Empty(cache.Decide([b.Manager], _ => 1, Now, Now.AddMinutes(1), 5).Banners);
    }

    [Fact]
    public void Identical_record_numbers_in_two_bases_keep_both_banners_and_retry_only_the_failed_base()
    {
        using var a = new TempDatabase(51, "A");
        using var b = new TempDatabase(52, "Б");
        DatabaseManager[] dbs = [a.Manager, b.Manager];
        foreach (var db in dbs)
        {
            var col = SampleData.AddCollection(db.Constructor).Id!.Value;
            int date = SampleData.AddCalendarDateField(db.Constructor, col).Id!.Value;
            Add(db.Constructor, col, date, Now);
        }
        var cache = new DueEventCache();
        var start = Now.AddMinutes(-1);
        var two = cache.Decide(dbs, _ => 1, start, Now, 5);
        Assert.Equal(2, two.FiredCount);
        Assert.Equal(2, two.Banners.Select(banner => banner.Tag).Distinct().Count());
        Assert.Single(two.Banners.Select(banner => (banner.Record!.Id, banner.Record.FieldId)).Distinct());

        cache = new();
        var first = cache.Decide(dbs, db => db == a.Manager ? throw new TimeoutException() : 1,
            start, Now, 5);
        Assert.Equal(b.Manager.DbId, Assert.Single(first.Banners).Record!.DbId);
        var second = cache.Decide(dbs, _ => 1, Now, Now.AddSeconds(30), 5);
        Assert.Equal(a.Manager.DbId, Assert.Single(second.Banners).Record!.DbId);
        Assert.Empty(cache.Decide(dbs, _ => 1, second.NewWatermark, Now.AddMinutes(1), 5).Banners);
    }
}
