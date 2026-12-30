using Microsoft.EntityFrameworkCore;
using SmartBase.Database;
using SmartBase.Database.Entities;

namespace SmartBase.Tests.Integration;

public sealed class RelationDeleteScopeTests
{
    [SkippableTheory]
    [InlineData("sqlite", 5)]
    [InlineData("postgres", 5)]
    [InlineData("sqlite", 8500)]
    [InlineData("postgres", 8500)]
    public void Large_cross_database_deletion_preview_counts_unique_sources_across_pages(string provider, int rows)
    {
        using var f = new RelationIntegrityFixture(provider);
        var other = RelationIntegrityFixture.TargetId;
        var second = SampleData.AddRecord(f.Source.Constructor, f.SourceCollection, "Второй").Id!.Value;
        var target = f.Target.Constructor;
        var another = SampleData.AddCollection(target, "Вне выбора").Id!.Value;
        var third = SampleData.AddRecord(f.Source.Constructor, f.SourceCollection, "Вне выбора").Id!.Value;
        var outside = SampleData.AddRecord(target, another, "За пределами").Id!.Value;
        var empty = SampleData.AddCollection(target, "Нет ссылок").Id!.Value;
        f.Target.Context.Database.ExecuteSql($"""
            WITH RECURSIVE number(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM number WHERE i < {rows})
            INSERT INTO db_records (Id,CollectionId,CreatedAt,UpdatedAt,CreatedBy,UpdatedBy,Position,AllDay,Title)
            SELECT 50000+i,CollectionId,CreatedAt,UpdatedAt,CreatedBy,UpdatedBy,Position+i,AllDay,Title
            FROM db_records CROSS JOIN number WHERE Id = {f.RemoteRecords[0]}
            """);
        f.Source.Context.Database.ExecuteSql($"""
            WITH RECURSIVE number(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM number WHERE i < {rows})
            INSERT INTO db_record_links (FieldId,FromRecordId,TargetDbId,ToRecordId,Position)
            SELECT {f.Relation},{f.SourceRecord},{other},50000+i,i FROM number
            """);
        f.InsertEdge(f.Relation, second, other, 50000 + rows);
        f.InsertEdge(f.Relation, third, other, outside);
        var source = f.Source.Constructor;
        Assert.True(source.HasIncomingAcrossBases(target, other, [f.RemoteCollection]));
        Assert.False(source.HasIncomingAcrossBases(target, other, [empty]));
        var hit = Assert.Single(source.IncomingAcrossBases(target, other, [f.RemoteCollection], []));
        Assert.Equal(f.Relation, hit.FieldId);
        Assert.Equal(2, hit.Sources);
        Assert.Equal(3, Assert.Single(source.IncomingAcrossBases(target, other, [f.RemoteCollection, another], [])).Sources);
        Assert.Empty(source.IncomingAcrossBases(target, other, [f.RemoteCollection], [f.SourceCollection]));
        Assert.Empty(source.IncomingAcrossBases(target, other + 1, [f.RemoteCollection], []));
    }

    [SkippableTheory]
    [InlineData("sqlite", "single")]
    [InlineData("sqlite", "calendar")]
    [InlineData("sqlite", "set")]
    [InlineData("sqlite", "bulk")]
    [InlineData("sqlite", "collection")]
    [InlineData("sqlite", "background")]
    [InlineData("postgres", "single")]
    [InlineData("postgres", "calendar")]
    [InlineData("postgres", "set")]
    [InlineData("postgres", "bulk")]
    [InlineData("postgres", "collection")]
    [InlineData("postgres", "background")]
    public void Delete_removes_both_local_forms_but_keeps_external_targets_with_the_same_id(string provider, string operation)
    {
        using var fixture = new RelationIntegrityFixture(provider);
        var repo = fixture.Source.Constructor;
        var db = fixture.Source.Context;
        var col = fixture.LocalCollection;
        var target = fixture.LocalRecords[0];
        var source = fixture.SourceRecord;
        var own = RelationIntegrityFixture.SourceId;
        var other = RelationIntegrityFixture.TargetId;
        var local = fixture.InsertEdge(fixture.Relation, source, 0, target);
        var explicitLocal = fixture.InsertEdge(fixture.Relation, source, own, target);
        var external = fixture.InsertEdge(fixture.Relation, source, other, target);
        db.UiRowHeights.Add(new UiRowHeightEntity { CollectionId = col, RecordId = target, Height = 36 });
        db.SaveChanges();
        var tracked = 0;
        db.ChangeTracker.Tracked += (_, args) => { if (args.Entry.Entity is DbRecordLinkEntity) tracked++; };

        switch (operation)
        {
            case "single": repo.DeleteRecord(target); break;
            case "calendar": repo.DeleteCalendarRecord(target); break;
            case "set": repo.DeleteCalendarRecords(fixture.LocalRecords); break;
            case "bulk": repo.DeleteRecordsData(fixture.LocalRecords, batchSize: 1); break;
            case "collection": repo.DeleteCollection(col); break;
            case "background": repo.DeleteCollectionData(col, batchSize: 1); break;
            default: throw new ArgumentOutOfRangeException(nameof(operation));
        }

        Assert.Equal(0, tracked);
        Assert.False(db.DbRecordLinks.Any(l => l.Id == local || l.Id == explicitLocal));
        Assert.True(db.DbRecordLinks.Any(l => l.Id == external));
        Assert.False(db.UiRowHeights.Any(r => r.RecordId == target));
        if (operation is "single" or "calendar" or "set")
        {
            var log = db.ChangeLog.Where(c => c.Action == "delete" && c.TargetType == "record").ToList();
            Assert.Contains(log, row => ChangeScope.Decode(row.ScopeJson) is { } scope &&
                scope.Collection == col && scope.Rows?.Contains(target) == true);
        }
    }
}
