using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using SmartBase.Core.Models;
using SmartBase.Database.Entities;

namespace SmartBase.Database.Repositories;

public partial class ConstructorRepository
{
    // Только даты текущего пакета. Не перечитываем коллекцию после импорта.
    // Видимость в календаре — фильтр чтения, скрытые даты нужны в том числе задачам.
    private static CalendarIndexEntity? ImportedDate(int collection, int record, int field, string? value)
    {
        if (!DateValue.TryParse(value, out var dv)) return null;
        var (start, end) = dv.ToRecordColumns();
        return new CalendarIndexEntity
        {
            RecordId = record, FieldId = field, CollectionId = collection,
            StartIso = start, EndIso = end, AllDay = dv.AllDay,
        };
    }

    private void InsertImportedDates(int collection, (int Field, int Index)[] columns, int count,
        Func<int, int> recordAt, Func<int, IReadOnlyList<string?>> valuesAt, CancellationToken ct)
    {
        IEnumerable<CalendarIndexEntity> Rows()
        {
            for (int i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var cells = valuesAt(i);
                foreach (var (field, index) in columns)
                    if (index < cells.Count && cells[index] is { Length: > 0 } value
                        && ImportedDate(collection, recordAt(i), field, value) is { } date)
                        yield return date;
            }
        }

        if (!db.IsPostgres)
        {
            InsertRows(db, "calendar_index", "RecordId, FieldId, CollectionId, StartIso, EndIso, AllDay",
                Rows().Select(d => new object[] { d.RecordId, d.FieldId, collection, d.StartIso, d.EndIso, d.AllDay ? 1 : 0 }));
            return;
        }

        // Число реально добавленных строк должно совпасть даже при подавлении
        // отдельной вставки триггером. Команда идет в транзакции значений.
        foreach (var page in Rows().Chunk(NetBatchCommands))
        {
            using var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
            cmd.CommandText = """
                INSERT INTO calendar_index (RecordId, FieldId, CollectionId, StartIso, EndIso, AllDay)
                SELECT rid, fid, @collection, s, e, a
                FROM unnest(@records, @fields, @starts, @ends, @days) AS dates(rid, fid, s, e, a)
                """;
            AddParam(cmd, "@collection").Value = collection;
            AddParam(cmd, "@records").Value = page.Select(d => d.RecordId).ToArray();
            AddParam(cmd, "@fields").Value = page.Select(d => d.FieldId).ToArray();
            AddParam(cmd, "@starts").Value = page.Select(d => d.StartIso).ToArray();
            AddParam(cmd, "@ends").Value = page.Select(d => d.EndIso).ToArray();
            AddParam(cmd, "@days").Value = page.Select(d => d.AllDay ? 1 : 0).ToArray();
            CheckInsertedValues(page.Length, cmd.ExecuteNonQuery());
        }
    }
}
