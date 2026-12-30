using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using SmartBase.Core;
using SmartBase.Core.Models;

namespace SmartBase.Database.Repositories;

public partial class ConstructorRepository
{
    // 0 означает старую базу целиком. Метка живет от изменения схемы или тумблера
    // до последнего коммита. Повторная обработка уже зафиксированной порции безопасна.
    private const string CalendarRepairPrefix = "repair.calendar.";
    private const string EmptyCalendarChecked = "checked.calendar.legacy.empty";
    private static string RepairKey(int field) => CalendarRepairPrefix + field;

    private void MarkCalendarRepair(int field) =>
        db.Database.ExecuteSqlInterpolated($"""
            INSERT INTO db_meta (Key, Value) VALUES ({RepairKey(field)}, {Guid.NewGuid().ToString("N")})
            ON CONFLICT (Key) DO NOTHING
            """);

    private void ResumeCalendarRepairs(Action<long, long>? progress)
    {
        var pending = db.DbMeta.AsNoTracking().Where(m => m.Key.StartsWith(CalendarRepairPrefix)).ToList();
        // При штатном подключении не читаем значения полей. Проверка пустого индекса
        // нужна старым версиям, которые еще не оставляли метки.
        if (pending.Count == 0 && !db.CalendarIndex.Any() && HasAnyLegacyDates())
        {
            MarkCalendarRepair(0);
            pending = db.DbMeta.AsNoTracking().Where(m => m.Key == RepairKey(0)).ToList();
        }

        foreach (var marker in pending)
            if (int.TryParse(marker.Key.AsSpan(CalendarRepairPrefix.Length), out int field) && field >= 0)
                RepairCalendar(field, marker.Value, progress);
    }

    private bool HasAnyLegacyDates()
    {
        if (!db.DbFields.Any(f => f.FieldType == "date" && f.IsCalStart)
            || db.DbMeta.Any(m => m.Key == EmptyCalendarChecked)) return false;
        var fields = db.DbFields.Where(f => f.FieldType == "date").Select(f => f.Id).ToList();
        return db.DbFieldValues.Any(v => fields.Contains(v.FieldId) && v.Value != "");
    }

    // Отдельное подключение и проверка доступа после ожидания в общей очереди.
    // Здесь нет транзакции на всю заливку, повторное открытие использует ту же метку.
    internal Task RepairDateFieldAsync(int field, Action<long, long>? progress) => Task.Run(() =>
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(field);
        using var ctx = db.Fork();
        ctx.ApplyPerformancePragmas();
        ctx.Database.OpenConnection();
        var worker = CreateStructureRepository(ctx);
        CheckStructureAccess(ctx, worker.Permissions, write: true);
        worker.Demand(PermAction.EditField, worker.CollectionOfField(field));
        var key = RepairKey(field);
        var token = ctx.DbMeta.AsNoTracking().Where(m => m.Key == key).Select(m => m.Value).SingleOrDefault();
        if (token is null)
        {
            if (!ctx.DbFields.Any(f => f.Id == field && f.FieldType == "date")) return;
            worker.MarkCalendarRepair(field);
            token = ctx.DbMeta.AsNoTracking().Where(m => m.Key == key).Select(m => m.Value).SingleOrDefault();
        }
        if (token is not null) worker.RepairCalendar(field, token, progress);
    });

    private sealed record CalendarInput(int RecordId, int FieldId, string Value);
    private sealed record ParsedEvent(int Rid, int Fid, string Raw, string Start, string End, int AllDay);

    private void RepairCalendar(int field, string token, Action<long, long>? progress)
    {
        using var metric = BackgroundMetrics.Repair.Measure();
        progress?.Invoke(0, 0);
        var dates = db.DbFields.Where(f => f.FieldType == "date" && (field == 0 || f.Id == field))
            .Select(f => f.Id).ToList();
        // Фиксируем верхнюю границу. Новые записи сами поддерживают проекцию.
        var upper = dates.Count == 0 ? 0 : db.DbRecords.Max(r => (int?)r.Id) ?? 0;
        var total = upper == 0 ? 0 : db.DbFieldValues.LongCount(v => dates.Contains(v.FieldId) && v.Value != "");
        long done = 0;
        int rid = 0, fid = 0;
        const int batch = 512;
        while (upper > 0 && total > 0)
        {
            // + 0 не дает планировщику выбрать (FieldId, Value) с сортировкой
            // всего поля заново для каждой страницы. Идем по PK (RecordId, FieldId).
            var page = db.Database.SqlQuery<CalendarInput>($"""
                SELECT v.RecordId AS "RecordId", v.FieldId AS "FieldId", v.Value AS "Value"
                FROM db_field_values v JOIN db_fields f ON f.Id = v.FieldId + 0
                WHERE (v.RecordId, v.FieldId) > ({rid}, {fid}) AND v.RecordId <= {upper}
                  AND v.Value <> '' AND f.FieldType = 'date' AND ({field} = 0 OR f.Id = {field})
                ORDER BY v.RecordId, v.FieldId LIMIT {batch}
                """).ToList();
            if (page.Count == 0) break;
            var parsed = new List<ParsedEvent>(page.Count);
            foreach (var row in page)
            {
                if (!DateValue.TryParse(row.Value, out var date)) continue;
                var (start, end) = date.ToRecordColumns();
                parsed.Add(new(row.RecordId, row.FieldId, row.Value, start, end, date.AllDay ? 1 : 0));
            }
            if (parsed.Count > 0) ApplyCalendarPage(parsed, field == 0);
            done += page.Count;
            progress?.Invoke(done, total);
            if (page.Count < batch) break;
            (rid, fid) = (page[^1].RecordId, page[^1].FieldId);
            Thread.Sleep(2);
        }
        // Если все старые строки не распознаны, не разбираем их снова при каждом
        // подключении. Редактирование и импорт и дальше пишут индекс поштучно.
        if (field == 0 && !db.CalendarIndex.Any())
            db.Database.ExecuteSqlInterpolated($"""
                INSERT INTO db_meta (Key, Value) VALUES ({EmptyCalendarChecked}, '1')
                ON CONFLICT (Key) DO NOTHING
                """);
        var key = RepairKey(field);
        db.DbMeta.Where(m => m.Key == key && m.Value == token).ExecuteDelete();
    }

    private static readonly JsonSerializerOptions CalendarJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private void ApplyCalendarPage(List<ParsedEvent> parsed, bool fillRecordDates)
    {
        var json = JsonSerializer.Serialize(parsed, CalendarJson);
        ExecuteAtomicWrite(() =>
        {
            LockRecordsForWrite(parsed.Select(e => e.Rid));
            using var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
            cmd.CommandTimeout = db.Database.GetCommandTimeout() ?? 30;
            AddParam(cmd, "@events").Value = json;
            var input = db.IsPostgres
                ? """
                    SELECT * FROM json_to_recordset(CAST(@events AS json))
                        AS p(rid int, fid int, raw text, start text, "end" text, "allDay" int)
                    """
                : """
                    SELECT json_extract(value,'$.rid'), json_extract(value,'$.fid'), json_extract(value,'$.raw'),
                           json_extract(value,'$.start'), json_extract(value,'$.end'), json_extract(value,'$.allDay')
                    FROM json_each(@events)
                    """;
            // Еще раз сверяем значение под блокировкой. Нельзя вернуть дату после
            // изменения или удаления записи между чтением страницы и записью.
            var valid = $"""
                WITH candidates(rid, fid, oldvalue, starts, ends, allday) AS ({input}),
                valid AS (
                    SELECT p.*, f.CollectionId, f.IsCalStart
                    FROM candidates p
                    JOIN db_field_values v ON v.RecordId = p.rid AND v.FieldId = p.fid AND v.Value = p.oldvalue
                    JOIN db_fields f ON f.Id = p.fid AND f.FieldType = 'date'
                    JOIN db_records r ON r.Id = p.rid AND r.CollectionId = f.CollectionId
                    {(db.IsPostgres ? "FOR SHARE OF v, f" : "")}
                )
                """;
            cmd.CommandText = valid + """

                INSERT INTO calendar_index (RecordId, FieldId, CollectionId, StartIso, EndIso, AllDay)
                SELECT rid, fid, CollectionId, starts, ends, allday FROM valid WHERE TRUE
                ON CONFLICT (RecordId, FieldId) DO NOTHING
                """;
            if (fillRecordDates)
                cmd.CommandText += ";" + valid + """

                    UPDATE db_records AS r SET StartDt = w.starts, EndDt = w.ends, AllDay = w.allday
                    FROM (SELECT *, row_number() OVER (PARTITION BY rid ORDER BY fid) AS n
                          FROM valid WHERE IsCalStart = 1) AS w
                    WHERE r.Id = w.rid AND r.StartDt IS NULL AND w.n = 1
                    """;
            return cmd.ExecuteNonQuery();
        });
    }
}
