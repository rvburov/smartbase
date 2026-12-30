using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using SmartBase.Database.Repositories;

namespace SmartBase.Database;

/// <summary>Что затронуто записью журнала. Сохраняется вместе с самой правкой, поэтому
/// соседнее подключение видит только подтвержденные изменения. Не требует внешних ключей
/// на удаляемые записи. Неизвестный формат всегда расширяет область обновления.</summary>
internal sealed record ChangeScope(int Collection, int? Field, int[]? Rows, long Writer,
    int? First = null, int? Last = null, ChangeScope? Origin = null)
{
    // При возврате исходного значения после побуквенного ввода строка видимой истории
    // исчезает. MAX(Id) при этом мог не измениться. Одна служебная отметка в той же
    // транзакции позволяет перечитать изменения даже после закрытия и открытия базы.
    internal const string UnloggedKey = "relations.unlogged";
    internal static void NoteUnlogged(AppDbContext context)
    {
        context.Database.ExecuteSqlInterpolated($"""
            INSERT INTO db_meta (Key, Value) VALUES ({UnloggedKey}, {Guid.NewGuid().ToString("N")})
            ON CONFLICT (Key) DO UPDATE SET Value = excluded.Value
            """);
    }

    // При объединении двух соседних правок удаляется последняя строка истории.
    // Пара номер + время доказывает, что снята именно известная поллеру строка.
    // Храним только одну замену. Пропуск нескольких оставляет общую проверку.
    internal sealed record Cursor(long Id, string Stamp);
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Cursor? Replaces { get; init; }

    internal bool ReplacesCursor(long id, string? stamp) =>
        id > 0 && !string.IsNullOrEmpty(stamp) && Replaces is { } old && old.Id == id && old.Stamp == stamp &&
        Rows is [_] && Field.HasValue && Origin is null;

    private sealed record Undo(ChangeScope Scope, Cursor Head);

    internal void NoteUndo(AppDbContext context)
    {
        if (Replaces is not { Id: > 0 } removed) { NoteUnlogged(context); return; }
        // DELETE находится в трекере до SaveChanges. Фиксируем, какая граница
        // должна остаться после него, не читая весь журнал. Значения ячеек и
        // заголовки в служебную отметку не попадают.
        var head = context.ChangeLog.AsNoTracking().Where(e => e.Id != removed.Id)
            .OrderByDescending(e => e.Id).Select(e => new Cursor(e.Id, e.Ts)).FirstOrDefault() ?? new Cursor(0, "");
        NoteWithPrevious(context, JsonSerializer.Serialize(new Undo(this, head)));
    }

    // Часть большого столбца уже сохранена, но вся команда еще не завершена.
    // Пишем тот же сигнал для старых клиентов. Новые знают, что перечитывать.
    internal static void NoteFieldChunk(AppDbContext context, int collection, int field) =>
        NoteWithPrevious(context, "field:" + For(collection, field).Encode());

    private static void NoteWithPrevious(AppDbContext context, string payload)
    {
        var marker = Guid.NewGuid().ToString("N") + "|" + payload + "|";
        // Вставка и замена атомарны и на PostgreSQL. Последние 32 символа
        // ссылаются на прежнюю отметку. Два отката между тиками не сливаем.
        context.Database.ExecuteSqlInterpolated($"""
            INSERT INTO db_meta (Key, Value) VALUES ({UnloggedKey}, {marker})
            ON CONFLICT (Key) DO UPDATE SET Value = excluded.Value || substr(db_meta.Value, 1, 32)
            """);
    }

    private static string? LinkedPayload(string? previous, string? current)
    {
        if (current is not { Length: > 34 and <= 2048 } || current[32] != '|' ||
            !Guid.TryParseExact(current.AsSpan(0, 32), "N", out _)) return null;
        var split = current.LastIndexOf('|');
        var token = previous ?? "";
        if (split <= 33 || token.Length > 0 && (token.Length < 32 ||
            !Guid.TryParseExact(token.AsSpan(0, 32), "N", out _)) ||
            !current.AsSpan(split + 1).SequenceEqual(token.AsSpan(0, Math.Min(32, token.Length)))) return null;
        return current[33..split];
    }

    internal static ChangeScope? ReadFieldChunk(string? previous, string? current)
    {
        if (LinkedPayload(previous, current) is not { } text || !text.StartsWith("field:", StringComparison.Ordinal))
            return null;
        return Decode(text[6..]) is { Field: > 0, Rows: null, Origin: null, First: null, Replaces: null } field
            ? field : null;
    }

    internal static ChangeScope? ReadUndo(string? previous, string? current, long id, string stamp)
    {
        if (LinkedPayload(previous, current) is not { Length: > 0 } payload || payload[0] != '{') return null;
        try
        {
            var undo = JsonSerializer.Deserialize<Undo>(payload);
            if (undo?.Head is not { Id: >= 0 } head || head.Id != id || head.Stamp != stamp ||
                undo.Scope is not { Collection: > 0, Field: >= 0, Writer: > 0, Rows: [> 0],
                    First: null, Last: null, Origin: null, Replaces: { Id: > 0, Stamp.Length: > 0 } } scope) return null;
            return scope;
        }
        catch (JsonException) { return null; }
    }

    internal const int Limit = 512;
    internal static readonly long Session = Random.Shared.NextInt64(1, long.MaxValue);

    // Изменения структуры и прав не всегда относятся к одной коллекции. Даже
    // без номеров строк различаем два окна под одной учетной записью. При
    // восстановлении Decode вернет null и запросит безопасное общее обновление.
    internal static readonly string Unscoped = JsonSerializer.Serialize(new { Writer = Session });

    internal static ChangeScope For(int collection, int? field = null, int? row = null) =>
        new(collection, field, row is > 0 ? [row.Value] : null, Session);

    internal static ChangeScope Batch(int collection, IEnumerable<int> rows, int? field = null)
    {
        // Длинная вставка не раздувает журнал или память. Диапазон может захватить
        // соседние номера из другой транзакции. При чтении снова проверяем коллекцию.
        var distinct = new HashSet<int>();
        var first = int.MaxValue;
        var last = 0;
        foreach (var id in rows)
        {
            if (id <= 0) return For(collection, field);
            first = Math.Min(first, id);
            last = Math.Max(last, id);
            if (distinct.Count <= Limit) distinct.Add(id);
        }
        if (distinct.Count > Limit) return new(collection, field, null, Session, first, last);
        return new(collection, field, distinct.Count == 0 ? null : [.. distinct], Session);
    }

    internal string Encode() => JsonSerializer.Serialize(this);

    internal static ChangeScope? Decode(string? json)
    {
        if (json is not { Length: > 0 and <= 16384 }) return null;
        try
        {
            var result = JsonSerializer.Deserialize<ChangeScope>(json);
            static bool Invalid(ChangeScope part) => part.Collection <= 0 || part.Writer <= 0 || part.Field is < 0
                || part.First.HasValue != part.Last.HasValue || part.First is <= 0
                || part.Last < part.First || part.First.HasValue && part.Rows is not null
                || part.Rows is { Length: 0 or > Limit } || part.Rows?.Any(r => r <= 0) == true;
            if (result is null || Invalid(result)) return null;
            if (result.Origin is { } origin && (Invalid(origin) || origin.Origin is not null ||
                origin.Writer != result.Writer)) return null;
            return result;
        }
        catch (JsonException) { return null; }
    }

    internal IEnumerable<RelationDataChange> ToChanges(string path, int dbId)
    {
        if (Origin is not null) yield return Origin.ToChange(path, dbId);
        yield return ToChange(path, dbId);
    }

    internal RelationDataChange ToChange(string path, int dbId)
    {
        var change = new RelationDataChange(path, dbId, Collection, Field, Rows is [var one] ? one : null);
        if (First is int from && Last is int to) return change with { Range = (from, to) };
        return Rows is { Length: > 1 }
            ? change with { Rows = System.Collections.Immutable.ImmutableHashSet.CreateRange(Rows) } : change;
    }
}
