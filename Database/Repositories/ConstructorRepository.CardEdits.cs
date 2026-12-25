using Microsoft.EntityFrameworkCore;
using SmartBase.Core.Models;

namespace SmartBase.Database.Repositories;

public partial class ConstructorRepository
{
    // Вызывается после блокировки записи в той же транзакции, что и сохранение.
    // Поле, которое человек не менял, берем из базы. Одинаковые правки совместимы.
    private static T MergeCardField<T>(T original, T edited, T current)
    {
        var comparer = EqualityComparer<T>.Default;
        if (comparer.Equals(edited, original)) return current;
        if (comparer.Equals(current, original) || comparer.Equals(current, edited)) return edited;
        throw CardConflict();
    }

    private static DbUpdateConcurrencyException CardConflict() =>
        new("Запись уже изменена или удалена. Правка не сохранена.");

    private void MergeTaskCard(TaskRecord original, TaskRecord edited)
    {
        if (original.Id is not int id || original.CollectionId is not int collection || edited.Id != id
            || edited.ExecFieldId != original.ExecFieldId) throw CardConflict();
        var current = ReadTaskCards(collection, [id], original.ExecFieldId).SingleOrDefault()
            ?? throw CardConflict();
        edited.Title = MergeCardField(original.Title, edited.Title, current.Title);
        edited.Description = MergeCardField(original.Description, edited.Description, current.Description);
        edited.Executor = MergeCardField(original.Executor, edited.Executor, current.Executor);
        edited.Assigner = MergeCardField(original.Assigner, edited.Assigner, current.Assigner);
        edited.Status = MergeCardField(original.Status, edited.Status, current.Status);

        // Срок — одно значение. Нельзя склеивать начало одного интервала с концом другого.
        static (int?, string?) Due(TaskRecord t) => t.DueStart is DateTime start
            ? (t.DueFieldId, new DateValue(start, t.DueEnd ?? start, t.AllDay).ToStorage())
            : (null, null);
        if (Due(edited) == Due(original))
        {
            edited.DueFieldId = current.DueFieldId;
            edited.DueStart = current.DueStart;
            edited.DueEnd = current.DueEnd;
            edited.AllDay = current.AllDay;
        }
        else
        {
            MergeCardField(Due(original), Due(edited), Due(current));
            edited.DueFieldId = current.DueFieldId;
        }
        if (edited.DueStart is null) edited.CollectionId = collection;
    }

    private void MergeCalendarCard(CalendarRecord original, CalendarRecord edited)
    {
        if (original.Id is not int id || edited.Id != id || original.CollectionId is not int collection)
            throw CardConflict();
        var live = db.CalendarIndex.AsNoTracking()
            .Where(e => e.RecordId == id && e.CollectionId == collection && e.FieldId == original.FieldId)
            .Select(e => new { e.Record.Title, e.StartIso, e.EndIso, e.AllDay }).SingleOrDefault();
        if (live is null || !TryParseIso(live.StartIso, out var start) || !TryParseIso(live.EndIso, out var end))
            throw CardConflict();
        edited.Title = MergeCardField(original.Title, edited.Title, live.Title ?? "");
        edited.Description = MergeCardField(original.Description, edited.Description, GetRecordDescription(id));
        var before = new DateValue(original.StartDt, original.EndDt, original.AllDay).ToStorage();
        var next = new DateValue(edited.StartDt, edited.EndDt, edited.AllDay).ToStorage();
        var current = new DateValue(start, end, live.AllDay).ToStorage();
        if (before == next && current != before)
            (edited.StartDt, edited.EndDt, edited.AllDay) = (start, end, live.AllDay);
        else
            MergeCardField(before, next, current);

        if (edited.CollectionId != collection || edited.FieldId == original.FieldId) return;
        // Перенос даты между полями той же записи. Очищаем источник только после
        // сверки обеих ячеек, чтобы отказ записи или конфликт откатил и очистку.
        if (current != before || edited.FieldId <= 0
            || !db.DbFields.Any(f => f.Id == edited.FieldId && f.CollectionId == collection
                && f.FieldType == "date" && f.IsCalStart)
            || db.DbFieldValues.Any(v => v.RecordId == id && v.FieldId == edited.FieldId && v.Value != ""))
            throw CardConflict();
        SetFieldValue(id, original.FieldId, "");
    }
}
