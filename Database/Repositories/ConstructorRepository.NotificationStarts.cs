using Microsoft.EntityFrameworkCore;
using SmartBase.Core.Models;

namespace SmartBase.Database.Repositories;

public partial class ConstructorRepository
{
    // Баннер нужен только в момент начала. Многодневные события, уже начавшиеся
    // до метки, и карточки календаря за весь день здесь не нужны.
    internal List<CalendarRecord> ReadNotificationStartsIsolated(
        int dbId, DateTime from, DateTime through, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        if (through <= from) return [];
        using var ctx = new AppDbContext(db.DbPath) { ExpectedBaseId = UsesSharedCellQueue ? MountedBaseId : 0 };
        ctx.ApplyPerformancePragmas();
        ctx.Database.OpenConnection();
        var repo = SectionReader(ctx);
        var fields = repo.ReadCalendarFields(withCollections: true);
        var cols = fields.Readable(null, repo.CanView);
        if (cols.Count == 0) return [];

        using var cmd = ctx.Database.GetDbConnection().CreateCommand();
        string where = $"ci.CollectionId IN ({string.Join(',', cols)}) AND ci.AllDay IN (0,1)" +
                       $" AND ci.StartIso > @lo AND ci.StartIso <= @hi{fields.HiddenClause("ci.")}";
        // Порядок нужен лишь у полного небольшого ответа, его задает планировщик.
        cmd.CommandText = CalendarRowsSql(where, 0, "", null) + $" LIMIT {limit}";
        AddParam(cmd, "@lo").Value = DateTime.SpecifyKind(from, DateTimeKind.Unspecified).ToString("o");
        AddParam(cmd, "@hi").Value = DateTime.SpecifyKind(through, DateTimeKind.Unspecified).ToString("o");
        List<CalendarRecord> result = [];
        ReadCalendarRows(cmd, result);
        foreach (var r in result) r.DbId = dbId;
        return result;
    }

    internal int CountNotificationStartsIsolated(DateTime from, DateTime through)
    {
        if (through <= from) return 0;
        using var ctx = new AppDbContext(db.DbPath) { ExpectedBaseId = UsesSharedCellQueue ? MountedBaseId : 0 };
        ctx.ApplyPerformancePragmas();
        // Сводки полных дней и индекс на краях. Переводим (from, through] в [start, end).
        return SectionReader(ctx).CountCalendarDayEvents(from.AddTicks(1), through.AddTicks(1), null);
    }
}
