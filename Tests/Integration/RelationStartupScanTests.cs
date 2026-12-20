using SmartBase.Core.Models;
using SmartBase.Database.Repositories;

namespace SmartBase.Tests.Integration;

public sealed class RelationStartupScanTests
{
    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public async Task Empty_source_is_skipped_but_an_orphan_edge_still_requires_diagnostics(string provider)
    {
        using var f = new RelationIntegrityFixture(provider);
        var scan = ConstructorRepository.CaptureStartupIntegrityScan();
        Task<RelationIntegrityReport?> Run() => scan(f.Source.Constructor, CancellationToken.None);
        Assert.Equal(RelationIntegrityStatus.Completed, (await Run())?.Status);
        f.ExecuteSource("DELETE FROM db_fields WHERE FieldType IN ('relation','lookup','rollup')");
        Assert.Null(await Run());
        var edge = f.InsertEdge(900003, f.SourceRecord, 0, f.LocalRecords[0], bypassConstraints: true);
        var report = await Run();
        Assert.NotNull(report);
        Assert.Equal(RelationIntegrityStatus.Completed, report.Status);
        Assert.Contains(report.Issues, issue => issue.EdgeId == edge && issue.Kind == RelationIntegrityIssueKind.MissingSourceField);
        Assert.Equal(edge, Assert.Single(f.EdgeIds()));
    }
}
