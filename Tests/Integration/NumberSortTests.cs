using SmartBase.Core.Models;
using SmartBase.Database.Entities;

namespace SmartBase.Tests.Integration;

public sealed class NumberSortTests
{
    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("sqlite-shared")]
    [InlineData("postgres")]
    public async Task Numeric_order_matches_key_including_special_values_rounding_and_empty_tail(string profile)
    {
        using var db = new MultiUserTestDatabase(profile);
        var repo = db.Repo;
        var col = SampleData.AddCollection(repo).Id!.Value;
        var fid = SampleData.AddField(repo, col, "Сумма", "number").Id!.Value;
        var group = SampleData.AddField(repo, col, "Группа").Id!.Value;
        string?[] values = ["10", "2", "2,5", "2.5", "  -1.25 ", "-1e10", "0", "-0", "NaN", "nan",
            "Infinity", "-Infinity", "1e999", "-1e999", "abc", null, "", "−2", "(10)", "1,2,3", "1e-310",
            "999999999999999", "9007199254740993", "9007199254740992", "9007199254740994",
            "1.7976931348623157e308", "1.7976931348623155e308", new string('9', 90)];
        var rows = new List<(int Id, int Position, double Key, bool Included)>();
        using var ctx = db.OpenContext();
        for (var i = 0; i < values.Length; i++)
        {
            var row = SampleData.AddRecord(repo, col, $"П{i}", 1000 * (1 + (i * 7 % 11)));
            var id = row.Id!.Value;
            var keep = i % 5 != 0;
            ctx.DbFieldValues.Add(new DbFieldValueEntity { RecordId = id, FieldId = group, Value = keep ? "А" : "Б" });
            if (values[i] is { } value)
                ctx.DbFieldValues.Add(new DbFieldValueEntity { RecordId = id, FieldId = fid, Value = value });
            rows.Add((id, row.Position, ColumnSort.NumberKey(values[i] ?? ""), keep));
        }
        ctx.SaveChanges();
        foreach (var filtered in new[] { false, true })
        {
            var filters = new Dictionary<string, HashSet<string>>();
            if (filtered) filters[group.ToString()] = ["А"];
            var ordered = rows.Where(r => !filtered || r.Included).OrderBy(r => r.Position).ThenBy(r => r.Id).ToArray();
            var numbers = ordered.Where(r => !double.IsPositiveInfinity(r.Key));
            var tail = ordered.Where(r => double.IsPositiveInfinity(r.Key));
            foreach (var asc in new[] { true, false })
            {
                var expected = (asc ? numbers.OrderBy(r => r.Key) : numbers.OrderByDescending(r => r.Key)).Concat(tail);
                foreach (var hint in new[] { "text", "number" })
                {
                    var ids = await repo.GetFilteredRecordIdsAsync(col, filters, false, fid.ToString(), asc, hint, CancellationToken.None);
                    Assert.Equal(expected.Select(r => r.Id), ids);
                }
            }
        }
    }

    [Fact]
    public async Task Empty_column_and_ordered_numbers_keep_the_table_order_of_empty_cells()
    {
        using var db = new TempDatabase();
        var repo = db.Constructor;
        var col = SampleData.AddCollection(repo).Id!.Value;
        var fid = SampleData.AddField(repo, col, "Сумма", "number").Id!.Value;
        var rows = SampleData.AddRecords(repo, col, 9).Select(r => r.Id!.Value).ToArray();
        Task<List<int>> Read() => repo.GetFilteredRecordIdsAsync(col, new Dictionary<string, HashSet<string>>(),
            false, fid.ToString(), true, "number", CancellationToken.None);
        Assert.Equal(rows, await Read());
        repo.SaveRecordDisplay(col, [(rows[0], false, 1)]);
        var visible = await repo.GetFilteredRecordIdsAsync(col, new Dictionary<string, HashSet<string>>(),
            true, fid.ToString(), false, "number", CancellationToken.None);
        Assert.Equal(rows.Skip(1), visible);
        repo.SetFieldValue(rows[2], fid, "1");
        repo.SetFieldValue(rows[5], fid, "10");
        Assert.Equal(new[] { rows[2], rows[5] }.Concat(rows.Where((_, i) => i != 2 && i != 5)), await Read());
    }
}
