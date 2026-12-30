using System.Data.Common;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using SmartBase.Core.Models;
using SmartBase.Database.Entities;
using SmartBase.Logging;

namespace SmartBase.Database.Repositories;

/// <summary>
/// Страницы таблицы для виртуального списка строк (этап 1 плана drawn-grid.md, «Данные»).
///
/// Три режима показа, все — на индексах, без материализации коллекции:
/// <list type="bullet">
/// <item>обычный порядок (Position, Id) — keyset в обе стороны и смещение по покрывающему индексу
///   <c>(CollectionId, Position)</c>; смещение идет с того края, который ближе (прыжок в конец
///   9 млн строк — 1,5 мс вместо 700);</item>
/// <item>сортировка по колонке — keyset по индексу <c>(FieldId, Value)</c>: у таблицы без rowid в
///   хвосте индекса лежит RecordId, поэтому пара (Value, RecordId) — полный ключ сика. Вид состоит
///   из «головы» (непустые значения в порядке индекса) и «хвоста» (записи без значения, в порядке
///   таблицы — пустые всегда в конце, как у прежнего компаратора). Порядок головы — байтовый
///   порядок SQLite: для дат в ISO-каноне он хронологический, для текста — регистрозависимый (до
///   типизированных значений, Этап 4 дорожной карты); числа этим путем не сортируются
///   (<see cref="ColumnSort.IsIndexSortable"/>), для них — список id в фоне;</item>
/// <item>список id (фильтр, типизированная сортировка) — страницы срезом списка.</item>
/// </list>
/// Значения страницы читаются только для окна колонок (<paramref name="fieldIds"/>): на 1000
/// свойствах строка несет десятки значений, а видно 10–20 колонок; недостающие дочитываются при
/// прокрутке вбок (<see cref="LoadValuesAsync"/>). Все чтения — на отдельном подключении в фоне.
/// </summary>
public sealed partial class ConstructorRepository
{
    /// <summary>Записи одной страницы и, в режиме сортировки по индексу, значение колонки
    /// сортировки у каждой (курсор keyset соседних страниц; null у записи хвоста — без значения).
    /// <see cref="HeadCount"/> — длина головы, если чтение ее выяснило (голова кончилась внутри
    /// страницы) или знало.</summary>
    public sealed record RecordPage(List<DbRecord> Records, string?[]? SortValues = null, int? HeadCount = null)
    {
        public static readonly RecordPage Empty = new([]);
    }

    // Одна запись из читателя raw SQL (порядок колонок — RecordCols).
    private static DbRecord ReadRecord(DbDataReader rdr) => new()
    {
        Id           = rdr.GetInt32(0),
        CollectionId = rdr.GetInt32(1),
        CreatedAt    = rdr.IsDBNull(2) ? null : rdr.GetString(2),
        Position     = rdr.GetInt32(3),
        StartDt      = rdr.IsDBNull(4) ? null : rdr.GetString(4),
        EndDt        = rdr.IsDBNull(5) ? null : rdr.GetString(5),
        AllDay       = rdr.GetInt32(6) != 0,
        Title        = rdr.IsDBNull(7) ? "" : rdr.GetString(7),
        UpdatedAt    = rdr.IsDBNull(8)  ? null : rdr.GetString(8),
        CreatedBy    = rdr.IsDBNull(9)  ? null : rdr.GetString(9),
        UpdatedBy    = rdr.IsDBNull(10) ? null : rdr.GetString(10),
        Color        = rdr.IsDBNull(11) ? null : rdr.GetString(11),
    };

    /// <summary>Связи записей страницы по полям-связям окна: fieldId → (recordId → цели). Записи
    /// без ребер в словаре поля отсутствуют.</summary>
    public sealed class PageLinks : Dictionary<int, Dictionary<int, List<(int Id, string Title)>>>
    {
        public Dictionary<int, Dictionary<int, List<(RelationTarget Target, string Display)>>> Targets { get; } = [];
    }

    /// <summary>Страница таблицы одним фоновым чтением: записи, значения ячеек окна, оформление
    /// ячеек и связи по полям-связям окна (иначе их читала бы UI-нить на общем контексте).</summary>
    public sealed record PageData(RecordPage Page,
                                  Dictionary<int, Dictionary<int, string>> Values,
                                  Dictionary<int, Dictionary<string, RowStyle>> CellStyles,
                                  PageLinks Links,
                                  Dictionary<int, RowStyle> RowStyles);

    /// <summary>Дочитанные значения колонок и связи по дочитанным полям-связям.</summary>
    public sealed record TopUpData(Dictionary<int, Dictionary<int, string>> Values, PageLinks Links);

    // Связи записей по каждому полю-связи — на этом (изолированном) репозитории.
    // Токен живет только на отдельном читателе страницы. Команду отменяем
    // до возврата подключения в пул. Совместный контекст окна, запись и экспорт
    // не получают этот токен даже при закрытии таблицы посреди запроса.
    private CancellationToken PageReadToken { get; init; }

    private CancellationTokenRegistration CancelPageCommand(DbCommand cmd) =>
        !PageReadToken.CanBeCanceled ? default : db.IsPostgres
            ? PageReadToken.Register(cmd.Cancel) : Interrupt(cmd.Connection!, PageReadToken);

    internal PageLinks ReadPageLinks(IReadOnlyList<int> recordIds, IReadOnlyList<int>? relationFieldIds)
    {
        var links = new PageLinks();
        if (relationFieldIds is null || recordIds.Count == 0) return links;
        foreach (var fid in relationFieldIds)
        {
            PageReadToken.ThrowIfCancellationRequested();
            var targets = GetRelationLinksBatch(fid, recordIds);
            links.Targets[fid] = targets;
            links[fid] = targets.ToDictionary(kv => kv.Key,
                kv => kv.Value.Where(v => v.Target.DbId == 0).Select(v => (v.Target.RecordId, v.Display)).ToList())
                .Where(kv => kv.Value.Count > 0).ToDictionary(kv => kv.Key, kv => kv.Value);
        }
        return links;
    }

    /// <summary>Предел точечных проб по парам строка и поле. Выше читаем диапазон
    /// значений SQLite или передаем в PostgreSQL список полей одним параметром.</summary>
    public const int FieldWindowLimit = 400;

    // ── Страница: записи + значения окна + оформление ─────────────────────────

    // На общей папке путь может уже вести к другому файлу. Проверка номера и все
    // запросы одной страницы идут на одном подключении, включая дочитку оформления.
    private void PrepareGridRead(AppDbContext context)
    {
        context.ApplyPerformancePragmas();
        if (!UsesSharedCellQueue) return;
        context.ExpectedBaseId = MountedBaseId;
        context.Database.OpenConnection();
    }

    /// <summary>
    /// Страница таблицы на отдельном подключении в фоне. <paramref name="records"/> выбирает записи
    /// на изолированном репозитории — режим (keyset, смещение, срез списка id, сортировка по
    /// индексу) решает вызывающий, здесь только чтение. <paramref name="fieldIds"/> — окно колонок
    /// (null — все поля, пустой список — только записи без значений); <paramref name="relationFieldIds"/> —
    /// поля-связи окна, чьи ребра читаются здесь же для табличного кеша связей.
    /// </summary>
    public Task<PageData> LoadPageAsync(int collectionId, Func<ConstructorRepository, RecordPage> records,
                                        IReadOnlyList<int>? fieldIds, IReadOnlyList<int>? relationFieldIds = null,
                                        bool hasDerived = true) =>
        LoadVisiblePageAsync(collectionId, records, fieldIds, relationFieldIds, hasDerived, default);

    internal Task<PageData> LoadVisiblePageAsync(int collectionId, Func<ConstructorRepository, RecordPage> records,
        IReadOnlyList<int>? fieldIds, IReadOnlyList<int>? relationFieldIds, bool hasDerived, CancellationToken ct)
    {
        var crossPaths = SnapshotGridPaths();
        return Task.Run(() =>
        {
            var t0 = GridTimings.Start();
            using var ctx = new AppDbContext(db.DbPath);
            PrepareGridRead(ctx);
            var repo = new ConstructorRepository(ctx) { Permissions = Permissions, PageReadToken = ct };
            using var foreignScope = (ForeignResolver(crossPaths)?.Target as ForeignPropertyReader)?.OpenScope();
            GridTimings.Stop(t0, "страница (фон): подключение");

            var t1 = GridTimings.Start();
            ct.ThrowIfCancellationRequested();
            var page   = records(repo);
            ct.ThrowIfCancellationRequested();
            GridTimings.Stop(t1, "страница (фон): записи");
            var ids    = page.Records.Select(r => r.Id!.Value).ToList();
            var t2 = GridTimings.Start();
            var values = repo.ReadPageValues(ids, fieldIds, hasDerived);
            ct.ThrowIfCancellationRequested();
            GridTimings.Stop(t2, "страница (фон): значения");
            var t3 = GridTimings.Start();
            var (cells, styles) = repo.ReadPageStyles(collectionId, ids);
            GridTimings.Stop(t3, "страница (фон): оформление ячеек");
            var t4 = GridTimings.Start();
            var links  = repo.ReadPageLinks(ids, relationFieldIds);
            GridTimings.Stop(t4, "страница (фон): связи");
            return new PageData(page, values, cells, links, styles);
        }, ct);
    }

    /// <summary>Дочитать значения колонок, которых не было в окне при загрузке страницы (прокрутка
    /// вбок): recordId → (fieldId → значение); записи без значения в словарь не попадают. Плюс связи
    /// по дочитанным полям-связям.</summary>
    public Task<TopUpData> LoadValuesAsync(IReadOnlyList<int> recordIds, IReadOnlyList<int> fieldIds,
                                           IReadOnlyList<int>? relationFieldIds = null, bool hasDerived = true) =>
        LoadVisibleValuesAsync(recordIds, fieldIds, relationFieldIds, hasDerived, default);

    internal Task<TopUpData> LoadVisibleValuesAsync(IReadOnlyList<int> recordIds, IReadOnlyList<int> fieldIds,
        IReadOnlyList<int>? relationFieldIds, bool hasDerived, CancellationToken ct)
    {
        var paths = SnapshotGridPaths();
        return Task.Run(() =>
        {
            using var ctx = new AppDbContext(db.DbPath);
            PrepareGridRead(ctx);
            var repo = new ConstructorRepository(ctx) { Permissions = Permissions, PageReadToken = ct };
            using var foreignScope = (ForeignResolver(paths)?.Target as ForeignPropertyReader)?.OpenScope();
            ct.ThrowIfCancellationRequested();
            return new TopUpData(repo.ReadPageValues(recordIds, fieldIds, hasDerived), repo.ReadPageLinks(recordIds, relationFieldIds));
        }, ct);
    }

    // У строки и ячейки общий префикс первичного ключа. Читаем их одним
    // запросом за страницу. NULL вместо ключа ячейки означает стиль строки.
    // В том числе нужны метки снятого цвета и сброшенного выравнивания.
    internal (Dictionary<int, Dictionary<string, RowStyle>> Cells, Dictionary<int, RowStyle> Rows)
        ReadPageStyles(int collectionId, IReadOnlyList<int> ids)
    {
        var cells = new Dictionary<int, Dictionary<string, RowStyle>>();
        var rows = new Dictionary<int, RowStyle>();
        if (ids.Count == 0) return (cells, rows);

        var conn = db.Database.GetDbConnection();
        var opened = conn.State != System.Data.ConnectionState.Open;
        if (opened) conn.Open();
        try
        {
            const int chunk = 200;
            for (var start = 0; start < ids.Count; start += chunk)
            {
                var count = Math.Min(chunk, ids.Count - start);
                using var cmd = conn.CreateCommand();
                var filter = db.IsPostgres ? "RecordId = ANY(@ids)"
                    : $"RecordId IN ({string.Join(",", Enumerable.Range(0, count).Select(i => $"@i{i}"))})";
                cmd.CommandText = $"""
                    SELECT RecordId, Key, Bg, Fg, HAlign, VAlign, NULL, NULL, NULL, NULL
                    FROM cell_style WHERE CollectionId = @collection AND {filter}
                    UNION ALL
                    SELECT RecordId, NULL, Bg, Fg, HAlign, VAlign, BgAt, FgAt, HAlignAt, VAlignAt
                    FROM record_display WHERE CollectionId = @collection AND {filter}
                      AND (Bg IS NOT NULL OR Fg IS NOT NULL OR HAlign IS NOT NULL OR VAlign IS NOT NULL
                        OR BgAt IS NOT NULL OR FgAt IS NOT NULL OR HAlignAt IS NOT NULL OR VAlignAt IS NOT NULL)
                    """;
                AddParam(cmd, "@collection").Value = collectionId;
                if (db.IsPostgres) AddParam(cmd, "@ids").Value = ids.Skip(start).Take(count).ToArray();
                else for (var i = 0; i < count; i++) AddParam(cmd, $"@i{i}").Value = ids[start + i];

                using var cancel = CancelPageCommand(cmd);
                PageReadToken.ThrowIfCancellationRequested();
                using var reader = cmd.ExecuteReader();
                string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
                long Stamp(int i) => reader.IsDBNull(i) ? 0 : reader.GetInt64(i);
                while (reader.Read())
                {
                    var id = reader.GetInt32(0);
                    if (reader.IsDBNull(1))
                    {
                        rows[id] = RowStyle.Clean(Text(2), Text(3), Text(4), Text(5),
                            new StyleStamps(Stamp(6), Stamp(7), Stamp(8), Stamp(9)));
                    }
                    else
                    {
                        if (!cells.TryGetValue(id, out var row)) cells[id] = row = [];
                        row[reader.GetString(1)] = RowStyle.Clean(Text(2), Text(3), Text(4), Text(5));
                    }
                }
            }
        }
        finally { if (opened) conn.Close(); }
        return (cells, rows);
    }

    /// <summary>Значения записей только по полям <paramref name="fieldIds"/>. Все поля
    /// нужны при null. Сырой SQL: диапазон по первичному ключу
    /// (RecordId, FieldId) на запись, а при окне — точечные пробы; порциями по 200 записей. Это
    /// горячий путь каждой страницы, EF-вариант <see cref="GetFieldValuesBatch(IReadOnlyList{int})"/>
    /// с группировкой анонимных объектов здесь вдвое дороже.</summary>
    public Dictionary<int, Dictionary<int, string>> GetFieldValuesBatch(IReadOnlyList<int> recordIds,
                                                                        IReadOnlyList<int>? fieldIds) =>
        ReadPageValues(recordIds, fieldIds, hasDerived: true);

    private Dictionary<int, Dictionary<int, string>> ReadPageValues(IReadOnlyList<int> recordIds,
                                                                    IReadOnlyList<int>? fieldIds, bool hasDerived)
    {
        var result = new Dictionary<int, Dictionary<int, string>>();
        if (recordIds.Count == 0 || fieldIds is { Count: 0 }) return result;
        // Даже при очень широком окне не материализуем строки вне него.
        // Особенно важно при дочитке, когда там может быть уже измененное
        // значение, и при расчетах, способных обратиться к другой базе.
        var wide = fieldIds is { Count: > FieldWindowLimit };
        var keep = wide && !db.IsPostgres ? fieldIds!.ToHashSet() : null;
        var array = wide && db.IsPostgres ? fieldIds!.ToArray() : null;

        var conn   = db.Database.GetDbConnection();
        var opened = conn.State != System.Data.ConnectionState.Open;
        if (opened) conn.Open();
        try
        {
            var fieldFilter = array is not null ? " AND FieldId = ANY(@fields)"
                : fieldIds is null || wide ? ""
                : $" AND FieldId IN ({string.Join(",", fieldIds.Select((_, i) => $"@f{i}"))})";
            const int Chunk = 200;
            for (var start = 0; start < recordIds.Count; start += Chunk)
            {
                var take  = Math.Min(Chunk, recordIds.Count - start);
                var names = string.Join(",", Enumerable.Range(0, take).Select(i => $"@i{i}"));
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"SELECT RecordId, FieldId, Value FROM db_field_values WHERE RecordId IN ({names}){fieldFilter}";
                for (var i = 0; i < take; i++) AddParam(cmd, $"@i{i}").Value = recordIds[start + i];
                if (array is not null) AddParam(cmd, "@fields").Value = array;
                else if (!wide && fieldIds is not null)
                    for (var i = 0; i < fieldIds.Count; i++) AddParam(cmd, $"@f{i}").Value = fieldIds[i];

                using var cancel = CancelPageCommand(cmd);
                PageReadToken.ThrowIfCancellationRequested();
                using var rdr = cmd.ExecuteReader();
                while (rdr.Read())
                {
                    var rid = rdr.GetInt32(0);
                    var field = rdr.GetInt32(1);
                    if (keep is not null && !keep.Contains(field)) continue;
                    if (!result.TryGetValue(rid, out var byField)) result[rid] = byField = [];
                    byField[field] = rdr.IsDBNull(2) ? "" : rdr.GetString(2);
                }
            }
        }
        finally { if (opened) conn.Close(); }
        if (hasDerived)
        {
            FillRelationComputedValues(recordIds, result, fieldIds);
            FillDatePeriodValues(recordIds, result, fieldIds, allValuesLoaded: fieldIds is null);
        }
        return result;
    }

    // ── Сортировка по индексу (FieldId, Value): голова и хвост ────────────────

    // Фильтр скрытых записей по RecordId (для запросов от таблицы значений, где нет алиаса записи).
    private static string HiddenFilterByRecordId(bool excludeHidden, string recordIdExpr) => excludeHidden
        ? $" AND NOT EXISTS (SELECT 1 FROM record_display d WHERE d.CollectionId = @c AND d.RecordId = {recordIdExpr} AND d.Visible = 0)"
        : "";

    /// <summary>
    /// Страница «головы» сортированного вида: записи с НЕПУСТЫМ значением поля в порядке индекса
    /// (Value, RecordId), <paramref name="asc"/> — направление. Режим — по параметрам: keyset после
    /// курсора (<paramref name="afterValue"/>, <paramref name="afterId"/>) — следующая страница в
    /// порядке показа; keyset до курсора (<paramref name="beforeValue"/>, <paramref name="beforeId"/>) —
    /// страница выше при прокрутке вверх; иначе смещение <paramref name="skip"/> по покрывающему
    /// индексу, а при известной длине головы <paramref name="headCount"/> — с ближнего края.
    /// Возвращает записи в порядке показа и значение сортировки у каждой.
    /// </summary>
    public RecordPage GetRecordsSortedHead(int collectionId, int fieldId, bool asc, bool excludeHidden, int take,
                                           string? afterValue, int? afterId, string? beforeValue, int? beforeId,
                                           int skip = 0, int? headCount = null)
    {
        if (take <= 0) return RecordPage.Empty;
        if (IsFileField(fieldId))
            return GetFileRecordsSortedHead(collectionId, fieldId, asc, excludeHidden, take,
                afterValue, afterId, beforeValue, beforeId, skip, headCount);
        var hidden = HiddenFilterByRecordId(excludeHidden, "fv.RecordId");
        var args   = new List<(string, object)> { ("@f", fieldId) };
        if (excludeHidden) args.Add(("@c", collectionId));

        // Порядок индекса «в направлении показа» (forward) и против него.
        string Order(string alias, bool forward) =>
            asc == forward ? $"{alias}.Value, {alias}.RecordId" : $"{alias}.Value DESC, {alias}.RecordId DESC";

        if (afterValue is not null && afterId is int aid)
        {
            args.Add(("@v", afterValue)); args.Add(("@id", aid)); args.Add(("@take", take));
            return ReadSortedRows($@"SELECT {RecordCols}, fv.Value FROM db_field_values fv
                                     JOIN db_records r ON r.Id = fv.RecordId
                                     WHERE fv.FieldId = @f AND fv.Value <> '' AND (fv.Value, fv.RecordId) {(asc ? ">" : "<")} (@v, @id){hidden}
                                     ORDER BY {Order("fv", true)} LIMIT @take", reverse: false, args);
        }
        if (beforeValue is not null && beforeId is int bid)
        {
            args.Add(("@v", beforeValue)); args.Add(("@id", bid)); args.Add(("@take", take));
            return ReadSortedRows($@"SELECT {RecordCols}, fv.Value FROM db_field_values fv
                                     JOIN db_records r ON r.Id = fv.RecordId
                                     WHERE fv.FieldId = @f AND fv.Value <> '' AND (fv.Value, fv.RecordId) {(asc ? "<" : ">")} (@v, @id){hidden}
                                     ORDER BY {Order("fv", false)} LIMIT @take", reverse: true, args);
        }

        // Смещение: подзапрос по покрывающему индексу отбирает только (RecordId, Value) — записи
        // пропускаемых строк не читаются; с конца головы, если так ближе.
        var fromEnd = headCount is int h && skip > h / 2;
        var offset  = fromEnd ? Math.Max(0, headCount!.Value - skip - take) : skip;
        var limit   = fromEnd ? Math.Min(take, Math.Max(0, headCount!.Value - skip)) : take;
        if (limit <= 0) return RecordPage.Empty;
        args.Add(("@take", limit)); args.Add(("@skip", offset));
        return ReadSortedRows($@"SELECT {RecordCols}, page.Value FROM
                                   (SELECT fv.RecordId, fv.Value FROM db_field_values fv
                                    WHERE fv.FieldId = @f AND fv.Value <> ''{hidden}
                                    ORDER BY {Order("fv", !fromEnd)} LIMIT @take OFFSET @skip) page
                                 JOIN db_records r ON r.Id = page.RecordId
                                 ORDER BY {Order("page", !fromEnd)}", reverse: fromEnd, args);
    }

    /// <summary>
    /// Страница «хвоста» сортированного вида: записи БЕЗ непустого значения поля, в порядке
    /// таблицы (Position, Id) независимо от направления сортировки — пустые всегда в конце.
    /// Режимы как у <see cref="GetRecordsSortedHead"/>: keyset после/до курсора по (Position, Id),
    /// иначе смещение; при известных длинах хвоста и головы — с ближнего края, а отбор «без
    /// значения» — списком id головы (<c>NOT IN</c>), когда голова короче пропускаемой части.
    /// </summary>
    public List<DbRecord> GetRecordsWithoutValue(int collectionId, int fieldId, bool excludeHidden, int take,
                                                 int? afterPos, int? afterId, int? beforePos, int? beforeId,
                                                 int skip = 0, int? tailCount = null, int? headCount = null)
    {
        if (take <= 0) return [];
        var hidden = HiddenFilter(excludeHidden);
        var nonEmptyValue = IsFileField(fieldId) ? FileDisplaySql("v.Value") : "v.Value";
        var probe  = $" AND NOT EXISTS (SELECT 1 FROM db_field_values v WHERE v.RecordId = r.Id AND v.FieldId = @f AND {nonEmptyValue} <> '')";
        var args   = new List<(string, object)> { ("@c", collectionId), ("@f", fieldId) };

        if (afterPos is int ap && afterId is int aid)
        {
            args.Add(("@p", ap)); args.Add(("@id", aid)); args.Add(("@take", take));
            return ReadRecordRows($@"SELECT {RecordCols} FROM db_records r
                                     WHERE r.CollectionId = @c{probe} AND (r.Position, r.Id) > (@p, @id){hidden}
                                     ORDER BY r.Position, r.Id LIMIT @take", args.ToArray());
        }
        if (beforePos is int bp && beforeId is int bid)
        {
            args.Add(("@p", bp)); args.Add(("@id", bid)); args.Add(("@take", take));
            var rows = ReadRecordRows($@"SELECT {RecordCols} FROM db_records r
                                         WHERE r.CollectionId = @c{probe} AND (r.Position, r.Id) < (@p, @id){hidden}
                                         ORDER BY r.Position DESC, r.Id DESC LIMIT @take", args.ToArray());
            rows.Reverse();
            return rows;
        }

        var fromEnd = tailCount is int t && skip > t / 2;
        var offset  = fromEnd ? Math.Max(0, tailCount!.Value - skip - take) : skip;
        var limit   = fromEnd ? Math.Min(take, Math.Max(0, tailCount!.Value - skip)) : take;
        if (limit <= 0) return [];
        // Пропускаемых строк больше, чем записей в голове — дешевле один раз собрать id головы.
        if (headCount is int hc && hc < offset)
            probe = $" AND r.Id NOT IN (SELECT v.RecordId FROM db_field_values v WHERE v.FieldId = @f AND {nonEmptyValue} <> '')";
        args.Add(("@take", limit)); args.Add(("@skip", offset));
        var order = fromEnd ? "i.Position DESC, i.Id DESC" : "i.Position, i.Id";
        return ReadRecordRows($@"SELECT {RecordCols} FROM db_records r
                                 JOIN (SELECT i.Id FROM db_records i
                                       WHERE i.CollectionId = @c{probe.Replace("r.Id", "i.Id")}{HiddenFilter(excludeHidden, "i")}
                                       ORDER BY {order} LIMIT @take OFFSET @skip) page ON page.Id = r.Id
                                 ORDER BY r.Position, r.Id", args.ToArray());
    }

    /// <summary>Длина «головы» сортированного вида: сколько записей несут непустое значение поля.
    /// Скан диапазона индекса (FieldId, Value): на 9 млн значений — около 2 с, поэтому в UI
    /// зовется только через <see cref="CountNonEmptyValuesAsync"/>.</summary>
    public int CountNonEmptyValues(int collectionId, int fieldId, bool excludeHidden)
    {
        if (IsFileField(fieldId)) return CountFileNonEmptyValues(collectionId, fieldId, excludeHidden);
        var args = new List<(string, object)> { ("@f", fieldId) };
        if (excludeHidden) args.Add(("@c", collectionId));
        return (int)ScalarSql($"SELECT COUNT(*) FROM db_field_values fv WHERE fv.FieldId = @f AND fv.Value <> ''" +
                              HiddenFilterByRecordId(excludeHidden, "fv.RecordId"), args.ToArray());
    }

    /// <summary><see cref="CountNonEmptyValues"/> на отдельном подключении в фоне.</summary>
    public Task<int> CountNonEmptyValuesAsync(int collectionId, int fieldId, bool excludeHidden, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            using var slow = Diag.Measure("длина головы сортировки", Diag.UiQuery,
                                          $"{SmartBase.Utils.DbErrors.Display(db.DbPath)}, коллекция {collectionId}, поле {fieldId}");
            using var ctx = new AppDbContext(db.DbPath);
            PrepareGridRead(ctx);
            return new ConstructorRepository(ctx).CountNonEmptyValues(collectionId, fieldId, excludeHidden);
        }, ct);

    // ── Ранг записи в срезе: индекс строки по id ─────────────────────────────
    //
    // Ручные высоты строк хранятся по id записи, а раскладке рисованной сетки нужны индексы строк
    // в текущем срезе (положение строки — сумма высот строк выше). Ранг — счет записей, идущих в
    // порядке среза раньше данной: по индексу (CollectionId, Position) для порядка таблицы, по
    // индексу (FieldId, Value) для головы сортировки; хвост без значения — как порядок таблицы.
    // По нескольким строкам дешевле точечные запросы, массовая настройка высот
    // требует одного прохода по порядку строк.

    /// <summary>Индекс записи в порядке таблицы (Position, Id) среди показанных; null — записи
    /// в коллекции нет или она скрыта.</summary>
    public int? RankInTableOrder(int collectionId, int recordId, bool excludeHidden)
    {
        if (!RecordShown(collectionId, recordId, excludeHidden)) return null;
        return (int)ScalarSql($@"SELECT COUNT(*) FROM db_records i
                                 WHERE i.CollectionId = @c{HiddenFilter(excludeHidden, "i")}
                                   AND (i.Position, i.Id) < (SELECT r.Position, r.Id FROM db_records r WHERE r.Id = @id)",
                              ("@c", collectionId), ("@id", recordId));
    }

    /// <summary>Индекс записи в сортированном по индексу виде: в голове (непустое значение поля) —
    /// по (Value, RecordId) в направлении сортировки; в хвосте — длина головы плюс ранг среди записей
    /// без значения в порядке таблицы. null — записи нет или скрыта.</summary>
    public int? RankInSortedView(int collectionId, int fieldId, bool asc, bool excludeHidden, int recordId, int headCount)
    {
        if (IsFileField(fieldId)) return RankInFileSortedView(collectionId, fieldId, asc, excludeHidden, recordId, headCount);
        if (!RecordShown(collectionId, recordId, excludeHidden)) return null;
        var args = new List<(string, object)> { ("@c", collectionId), ("@f", fieldId), ("@id", recordId) };
        var hidden = HiddenFilterByRecordId(excludeHidden, "fv.RecordId");
        var value  = ScalarText("SELECT Value FROM db_field_values WHERE RecordId = @id AND FieldId = @f", ("@id", recordId), ("@f", fieldId));
        if (value is { Length: > 0 })
        {
            args.Add(("@v", value));
            return (int)ScalarSql($@"SELECT COUNT(*) FROM db_field_values fv
                                     WHERE fv.FieldId = @f AND fv.Value <> '' AND (fv.Value, fv.RecordId) {(asc ? "<" : ">")} (@v, @id){hidden}",
                                  args.ToArray());
        }
        var tailRank = ScalarSql($@"SELECT COUNT(*) FROM db_records i
                                    WHERE i.CollectionId = @c{HiddenFilter(excludeHidden, "i")}
                                      AND NOT EXISTS (SELECT 1 FROM db_field_values v WHERE v.RecordId = i.Id AND v.FieldId = @f AND v.Value <> '')
                                      AND (i.Position, i.Id) < (SELECT r.Position, r.Id FROM db_records r WHERE r.Id = @id)",
                                 args.ToArray());
        return headCount + (int)tailRank;
    }

    /// <summary>Индексы записей в срезе на отдельном подключении в фоне: порядок таблицы или
    /// сортировка по индексу (<paramref name="sortFieldId"/>). Записей, которых в срезе нет, в ответе нет.</summary>
    public Task<Dictionary<int, int>> RankRecordsAsync(int collectionId, IReadOnlyList<int> recordIds, bool excludeHidden,
                                                       int? sortFieldId, bool sortAsc, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            using var slow = Diag.Measure("индексы строк с ручной высотой", Diag.Background,
                                          $"{SmartBase.Utils.DbErrors.Display(db.DbPath)}, коллекция {collectionId}, записей {recordIds.Count}");
            using var ctx = new AppDbContext(db.DbPath);
            PrepareGridRead(ctx);
            var repo   = new ConstructorRepository(ctx);
            if (recordIds.Count > 12)
                return repo.RankMany(collectionId, recordIds, excludeHidden, sortFieldId, sortAsc, ct);
            var result = new Dictionary<int, int>();
            var head   = sortFieldId is int f ? repo.CountNonEmptyValues(collectionId, f, excludeHidden) : 0;
            foreach (var rid in recordIds)
            {
                ct.ThrowIfCancellationRequested();
                var rank = sortFieldId is int fid
                    ? repo.RankInSortedView(collectionId, fid, sortAsc, excludeHidden, rid, head)
                    : repo.RankInTableOrder(collectionId, rid, excludeHidden);
                if (rank is int r) result[rid] = r;
            }
            return result;
        }, ct);

    // Фильтр номеров идет ПОСЛЕ оконной функции. Иначе ранги считались бы среди
    // одних строк с заданной высотой. Строки без значения идут после сортированных
    // и всегда в обычном порядке таблицы, в том числе при обратной сортировке.
    private Dictionary<int, int> RankMany(int collectionId, IReadOnlyList<int> recordIds, bool excludeHidden,
        int? sortFieldId, bool asc, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var join = "";
        var order = "r.Position, r.Id";
        if (sortFieldId is int fid)
        {
            var dir = asc ? "ASC" : "DESC";
            var values = IsFileField(fid) ? FileSortedValuesSql :
                "SELECT RecordId, Value FROM db_field_values WHERE FieldId=@f";
            join = $"LEFT JOIN ({values}) v ON v.RecordId=r.Id AND v.Value <> ''";
            order = $"CASE WHEN v.RecordId IS NULL THEN 1 ELSE 0 END, v.Value {dir}, v.RecordId {dir}, {order}";
        }
        var filter = db.IsPostgres ? "Id = ANY(@ids)" : "Id IN (SELECT value FROM json_each(@ids))";
        db.Database.OpenConnection();
        try
        {
            var conn = db.Database.GetDbConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT Id, rn FROM (
                    SELECT r.Id, ROW_NUMBER() OVER (ORDER BY {order}) AS rn
                    FROM db_records r {join}
                    WHERE r.CollectionId=@c{HiddenFilter(excludeHidden)}
                ) ranked WHERE {filter}
                """;
            AddParam(cmd, "@c").Value = collectionId;
            if (sortFieldId is { } field) AddParam(cmd, "@f").Value = field;
            AddParam(cmd, "@ids").Value = db.IsPostgres ? recordIds.ToArray()
                : System.Text.Json.JsonSerializer.Serialize(recordIds);
            using var stop = db.IsPostgres ? ct.Register(cmd.Cancel) : Interrupt(conn, ct);
            ct.ThrowIfCancellationRequested();
            using var reader = cmd.ExecuteReader();
            var result = new Dictionary<int, int>(recordIds.Count);
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                result[reader.GetInt32(0)] = checked((int)(reader.GetInt64(1) - 1));
            }
            return result;
        }
        catch (System.Data.Common.DbException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        finally { db.Database.CloseConnection(); }
    }

    private bool RecordShown(int collectionId, int recordId, bool excludeHidden) =>
        ScalarSql($"SELECT COUNT(*) FROM db_records r WHERE r.Id = @id AND r.CollectionId = @c{HiddenFilter(excludeHidden)}",
                  ("@id", recordId), ("@c", collectionId)) > 0;

    // Текстовый скаляр raw SQL; null — строки нет или NULL.
    private string? ScalarText(string sql, params (string Name, object Value)[] args)
    {
        var conn   = db.Database.GetDbConnection();
        var opened = conn.State != System.Data.ConnectionState.Open;
        if (opened) conn.Open();
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in args) AddParam(cmd, name).Value = value;
            var v = cmd.ExecuteScalar();
            return v is null || v is DBNull ? null : Convert.ToString(v);
        }
        finally { if (opened) conn.Close(); }
    }

    // ── Счетчик записей без ожидания ─────────────────────────────────────────

    /// <summary>
    /// Оценка числа записей за O(1): номер последней записи, деленный на шаг номеров. Записи
    /// получают номера <c>(i + 1) × шаг</c> (<see cref="AllocatePositions"/>, миграция
    /// RepairRecordPositions): шаг 1000, на коллекции больше 2,1 млн записей мельче, чтобы
    /// уложиться в int (10 млн — 214). Шаг — номер первой записи, но не больше 1000: при
    /// постоянном делителе 1000 коллекция в 10 млн оценивалась в 2,1 млн, и прыжок в конец до
    /// точного счета попадал в ее пятую часть; после удаления первых записей номер первой
    /// растет, и делитель остается 1000. Завышена после удалений и не учитывает скрытые —
    /// годится только протяженности полосы прокрутки до прихода точного
    /// <see cref="CountRecordsAsync"/>: точный COUNT на 9 млн строк — 0,7–1,3 с, а со скрытыми
    /// записями — 3 с, и первый кадр таблицы его не ждет.
    /// </summary>
    public int EstimateRecordCount(int collectionId)
    {
        var last = ScalarSql("SELECT COALESCE((SELECT r.Position FROM db_records r WHERE r.CollectionId = @c " +
                             "ORDER BY r.Position DESC, r.Id DESC LIMIT 1), -1)", ("@c", collectionId));
        if (last < 0) return 0;
        var first = ScalarSql("SELECT r.Position FROM db_records r WHERE r.CollectionId = @c " +
                              "ORDER BY r.Position, r.Id LIMIT 1", ("@c", collectionId));
        var step = first is > 0 and < PositionStep ? first : PositionStep;
        return (int)Math.Clamp(last / step, 1, int.MaxValue);
    }

    // Скаляр raw SQL на подключении этого контекста.
    private long ScalarSql(string sql, params (string Name, object Value)[] args)
    {
        var conn   = db.Database.GetDbConnection();
        var opened = conn.State != System.Data.ConnectionState.Open;
        if (opened) conn.Open();
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in args) AddParam(cmd, name).Value = value;
            var v = cmd.ExecuteScalar();
            return v is null || v is DBNull ? 0 : Convert.ToInt64(v);
        }
        finally { if (opened) conn.Close(); }
    }

    // Читатель страницы головы: колонки записи + значение сортировки (индекс 12).
    private RecordPage ReadSortedRows(string sql, bool reverse, List<(string Name, object Value)> args)
    {
        var records = new List<DbRecord>();
        var values  = new List<string?>();
        var conn    = db.Database.GetDbConnection();
        var opened  = conn.State != System.Data.ConnectionState.Open;
        if (opened) conn.Open();
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in args) AddParam(cmd, name).Value = value;
            using var cancel = CancelPageCommand(cmd);
            PageReadToken.ThrowIfCancellationRequested();
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read())
            {
                records.Add(ReadRecord(rdr));
                values.Add(rdr.IsDBNull(12) ? "" : rdr.GetString(12));
            }
        }
        finally { if (opened) conn.Close(); }

        if (reverse) { records.Reverse(); values.Reverse(); }
        return new RecordPage(records, values.ToArray());
    }

    // ── Отбор и сортировка в фоне (список id) ─────────────────────────────────

    /// <summary>
    /// Список id записей для показа с фильтрами и сортировкой — в фоне на отдельном подключении,
    /// с отменой. Отбор — <see cref="FilteredRecords"/> (как в окне фильтра); порядок:
    /// без сортировки — таблицы (Position, Id); «Название» и вычисляемые колонки — по колонке
    /// записи в SQL; связь — по показанному тексту (названия целей) прежним компаратором;
    /// число — типизированным ключом (пустые и нечисловые в конце); остальные типы — по значению
    /// в SQL (байтовый порядок, как у сортировки по индексу без фильтра). Устойчивость: равные
    /// значения идут в порядке таблицы.
    /// </summary>
    public Task<List<int>> GetFilteredRecordIdsAsync(int collectionId,
        IReadOnlyDictionary<string, HashSet<string>> filters, bool excludeHidden,
        string? sortKey, bool sortAsc, string? sortFieldType, CancellationToken ct)
    {
        // Снимки на вызывающем (UI) потоке: фон живые словари и реестр баз не трогает.
        var filtersCopy = filters.ToDictionary(kv => kv.Key, kv => new HashSet<string>(kv.Value));
        var crossPaths  = CrossDbPathsForKeys(collectionId, filtersCopy.Keys.Append(sortKey ?? ""));
        var dbPath      = db.DbPath;
        var run         = RelationColumnRun.Capture(ct);

        return Task.Run(async () =>
        {
            using var _ = run;
            await _gridSortGate.WaitAsync(ct);
            try
            {
                using var slow = Diag.Measure("отбор и сортировка таблицы", Diag.UiQuery,
                                              $"{SmartBase.Utils.DbErrors.Display(dbPath)}, коллекция {collectionId}, фильтров {filtersCopy.Count}" +
                                              (sortKey is null ? "" : $", сортировка по {sortKey}"));
                await using var ctx = new AppDbContext(dbPath) { ExpectedBaseId = UsesSharedCellQueue ? MountedBaseId : 0 };
                ctx.ApplyPerformancePragmas();
                if (!ctx.IsPostgres) ctx.Database.OpenConnection();
                using var interrupt = ct.CanBeCanceled && ctx.Database.GetDbConnection() is Microsoft.Data.Sqlite.SqliteConnection sqlite
                    ? ct.Register(() => SQLitePCL.raw.sqlite3_interrupt(sqlite.Handle!)) : default;
                ct.ThrowIfCancellationRequested();
                var repo = new ConstructorRepository(ctx) { Permissions = Permissions, ComputedRun = run };
                // На первом клике по числу без фильтров не строим IQueryable и не компилируем
                // большой обработчик остальных типов. Подсказка UI может быть устаревшей.
                var ids = filtersCopy.Count == 0 && sortFieldType == "number" && int.TryParse(sortKey, out var field)
                          && repo.SortFieldType(collectionId, field) == "number"
                    ? await repo.NumberSortedIdsAsync(collectionId, null, field, sortAsc, excludeHidden, ct)
                    : await repo.FilteredIdsSortedAsync(collectionId, filtersCopy, excludeHidden, sortKey, sortAsc,
                        sortFieldType, ForeignResolver(crossPaths), ct);
                slow.Context += $", отобрано {ids.Count:N0}";
                return ids;
            }
            catch (Microsoft.Data.Sqlite.SqliteException) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
            finally { _gridSortGate.Release(); }
        }, ct);
    }

    // Не строим одновременно несколько полных списков одной таблицы при смене фильтра.
    private readonly SemaphoreSlim _gridSortGate = new(1, 1);

    private async Task<List<int>> FilteredIdsSortedAsync(int collectionId, Dictionary<string, HashSet<string>> filters,
        bool excludeHidden, string? sortKey, bool sortAsc, string? sortFieldType,
        Func<int, IReadOnlyList<int>, Dictionary<int, string>?>? resolveForeign, CancellationToken ct)
    {
        var q = FilteredQuery();

        IQueryable<DbRecordEntity> FilteredQuery()
        {
            // Вычисляемые условия разрешаются до первого await; scope не переносится между потоками.
            using var foreignScope = (resolveForeign?.Target as ForeignPropertyReader)?.OpenScope();
            return FilteredRecords(collectionId, filters, excludeHidden, resolveForeign);
        }

        if (sortKey is null)
            return await q.OrderBy(r => r.Position).ThenBy(r => r.Id).Select(r => r.Id).ToListAsync(ct);

        // Сортировка по цвету (ColorQuery): записи цвета сверху или снизу, остальное — порядок таблицы.
        if (ColorQuery.TryParseSortKey(sortKey, out var colorColumn, out var colorToken))
            return await ColorSortedIdsAsync(q, collectionId, colorColumn, colorToken, sortAsc, ct);

        if (sortKey == TitleKey)
        {
            var ordered = OrderedIds(q, r => r.Title, sortAsc);
            if (db.IsPostgres) return await ordered.ToListAsync(ct);
            var ids = new List<int>(filters.Count == 0 ? Math.Min(EstimateRecordCount(collectionId), 1_000_000) : 0);
            using var cmd = ordered.CreateDbCommand();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if ((ids.Count & 4095) == 0) ct.ThrowIfCancellationRequested();
                ids.Add(reader.GetInt32(0));
            }
            return ids;
        }

        if (!int.TryParse(sortKey, out var fid))
            return await q.OrderBy(r => r.Position).ThenBy(r => r.Id).Select(r => r.Id).ToListAsync(ct);

        // Поле могло сменить тип, пока запрос ждал фона: живая схема важнее снимка UI.
        var storedType = SortFieldType(collectionId, fid);
        if (storedType is null)
            return await q.OrderBy(r => r.Position).ThenBy(r => r.Id).Select(r => r.Id).ToListAsync(ct);
        var fieldType = storedType;
        if (FieldTypeInfo.IsAuditComputed(fieldType))
        {
            Demand(PermAction.ViewCollection, collectionId);
            return await AuditSortedIdsAsync(q, fieldType, sortAsc, ct);
        }

        if (fieldType == "date_period")
        {
            var field = DatePeriodField(fid);
            if (field is null)
                return await q.OrderBy(r => r.Position).ThenBy(r => r.Id).Select(r => r.Id).ToListAsync(ct);
            if (DatePeriodConfig.FromConfig(field.ConfigJson) is { Automatic: false }
                && Permissions?.Can(PermAction.ViewCollection, collectionId) != false)
                return await NumberSortedIdsAsync(collectionId, filters.Count == 0 ? null : q, fid, sortAsc, excludeHidden, ct);
            // Храним только id и числовой ключ, без строк и словарей всех ячеек.
            // Порядок чтения — порядок таблицы; порядковый номер сохраняет устойчивость.
            var values = new List<(int Id, double Key, bool Empty, int Order)>();
            foreach (var (id, value) in StreamDatePeriodColumn(field, q, ct))
                values.Add((id, ColumnSort.NumberKey(value), value.Length == 0, values.Count));
            ct.ThrowIfCancellationRequested();
            var comparisons = 0;
            try
            {
                values.Sort((a, b) =>
                {
                    if ((++comparisons & 4095) == 0) ct.ThrowIfCancellationRequested();
                    if (a.Empty != b.Empty) return a.Empty ? 1 : -1;
                    var difference = a.Key.CompareTo(b.Key);
                    if (difference != 0) return sortAsc ? difference : -difference;
                    return a.Order.CompareTo(b.Order);
                });
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
                && ct.IsCancellationRequested && ex.InnerException is OperationCanceledException)
            {
                throw new OperationCanceledException(ct);
            }
            ct.ThrowIfCancellationRequested();
            return values.Select(value => value.Id).ToList();
        }

        if (FieldTypeInfo.IsRelationComputed(fieldType))
        {
            var field = db.DbFields.AsNoTracking().Where(f => f.Id == fid).ToList().Select(ToDbField).FirstOrDefault();
            using var phase = field is null ? null : ComputedRun?.Phase($"Столбец «{field.Name}»: чтение записей");
            var ordered = await q.OrderBy(r => r.Position).ThenBy(r => r.Id).Select(r => r.Id).ToListAsync(ct);
            if (field is null) return ordered;
            using var foreignScope = (resolveForeign?.Target as ForeignPropertyReader)?.OpenScope();
            var valueOf = RelationComputedValuesFor(collectionId, field, ordered, ct);
            ct.ThrowIfCancellationRequested();
            return RelationComputedSort.Order(ordered, valueOf, fieldType, sortAsc);
        }

        if (fieldType == "relation")
        {
            // Как раньше: показанный текст ячейки (названия целей через разделитель), компаратор
            // текста; записи без связей — в конце. Устойчиво (OrderBy) — равные в порядке таблицы.
            var ordered = await q.OrderBy(r => r.Position).ThenBy(r => r.Id).Select(r => r.Id).ToListAsync(ct);
            var field   = db.DbFields.AsNoTracking().FirstOrDefault(f => f.Id == fid);
            var sep     = RelationConfig.FromConfig(field?.ConfigJson)?.SeparatorString ?? ", ";
            var titles  = RelationTitlesBySource(collectionId, fid, resolveForeign);
            ct.ThrowIfCancellationRequested();
            var cmp = ColumnSort.BuildComparer("text", sortAsc);
            return ordered.OrderBy(id => titles.TryGetValue(id, out var t) ? string.Join(sep, t) : "",
                                   Comparer<string>.Create((a, b) => cmp(a, b))).ToList();
        }

        if (fieldType == "number")
            return await NumberSortedIdsAsync(collectionId, filters.Count == 0 ? null : q, fid, sortAsc, excludeHidden, ct);

        if (fieldType == "file")
            return await FileSortedIdsAsync(q, fid, sortAsc, ct);

        // Текст и прочие строковые типы (дата в ISO-каноне тоже): порядок значения в SQL, пустые и
        // отсутствующие — в конце, равные — в порядке таблицы.
        var withValue = q.Select(r => new
        {
            r.Id, r.Position,
            Value = db.DbFieldValues.Where(v => v.RecordId == r.Id && v.FieldId == fid).Select(v => v.Value).FirstOrDefault(),
        });
        // Отсутствующая строка значения (NULL) и пустая строка — один и тот же «хвост»: COALESCE,
        // иначе NULL и '' разошлись бы по направлению и сломали порядок таблицы внутри хвоста.
        var byEmpty = withValue.OrderBy(x => x.Value == null || x.Value == "" ? 1 : 0);
        var sorted  = sortAsc ? byEmpty.ThenBy(x => x.Value ?? "") : byEmpty.ThenByDescending(x => x.Value ?? "");
        return await sorted.ThenBy(x => x.Position).ThenBy(x => x.Id).Select(x => x.Id).ToListAsync(ct);
    }

    // Порядок по колонке самой записи (название, аудит): пустые в конце, направление, равные — в
    // порядке таблицы. Ключ «пусто» собирается из того же выражения, чтобы EF перевел его в SQL.
    private static IQueryable<int> OrderedIds(IQueryable<DbRecordEntity> q,
                                              Expression<Func<DbRecordEntity, string>> key, bool asc)
    {
        var empty = Expression.Lambda<Func<DbRecordEntity, int>>(
            Expression.Condition(Expression.Equal(key.Body, Expression.Constant("")),
                                 Expression.Constant(1), Expression.Constant(0)),
            key.Parameters);
        var byEmpty = q.OrderBy(empty);
        var sorted  = asc ? byEmpty.ThenBy(key) : byEmpty.ThenByDescending(key);
        return sorted.ThenBy(r => r.Position).ThenBy(r => r.Id).Select(r => r.Id);
    }

    // Эта точечная проверка нужна даже при сортировке без фильтров. Берем тип тем же
    // подключением, без компиляции отдельного запроса EF при первом нажатии на колонку.
    private string? SortFieldType(int collection, int field)
    {
        var connection = db.Database.GetDbConnection();
        var opened = connection.State != System.Data.ConnectionState.Open;
        if (opened) connection.Open();
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT FieldType FROM db_fields WHERE Id = @f AND CollectionId = @c";
            AddParam(command, "@f").Value = field;
            AddParam(command, "@c").Value = collection;
            return command.ExecuteScalar() as string;
        }
        finally { if (opened) connection.Close(); }
    }

    // Число: типизированный ключ в памяти. Без фильтров — сырой поток (Id, Value) по всей коллекции
    // (материализация 10 млн объектов EF заняла бы минуты); с фильтрами — проекция отобранных.
    private async Task<List<int>> NumberSortedIdsAsync(int collectionId, IQueryable<DbRecordEntity>? filtered, int fid,
                                                       bool asc, bool excludeHidden, CancellationToken ct)
    {
        var capacity = filtered is null ? Math.Min(EstimateRecordCount(collectionId), 1_000_000) : 0;
        var keys = new List<NumberSortRow>(Math.Min(capacity, 4096));
        var ids = new List<int>(capacity);
        var ordered = true;
        var conn = db.Database.GetDbConnection();
        var opened = conn.State != System.Data.ConnectionState.Open;
        if (opened) await conn.OpenAsync(ct);
        try
        {
            using var cmd = filtered is null ? conn.CreateCommand() : filtered.OrderBy(r => r.Position).ThenBy(r => r.Id)
                .Select(r => new
                {
                    r.Id,
                    Value = db.DbFieldValues.Where(v => v.RecordId == r.Id && v.FieldId == fid).Select(v => v.Value).FirstOrDefault(),
                }).CreateDbCommand();
            if (filtered is null)
            {
                cmd.CommandText = $@"SELECT r.Id, fv.Value FROM db_records r
                                     LEFT JOIN db_field_values fv ON fv.RecordId = r.Id AND fv.FieldId = @f
                                     WHERE r.CollectionId = @c{HiddenFilter(excludeHidden)}
                                     ORDER BY r.Position, r.Id";
                AddParam(cmd, "@f").Value = fid;
                AddParam(cmd, "@c").Value = collectionId;
            }
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (reader.Read())
            {
                var count = keys.Count + ids.Count;
                if ((count & 4095) == 0) ct.ThrowIfCancellationRequested();
                // Оцениваем плотность по первой порции, пустые значения обходятся одним id.
                if (count == 4096 && capacity > count && keys.Count != 0)
                    keys.Capacity = Math.Min(capacity, count + (int)((long)capacity * keys.Count * 5 / (4 * count)));
                var value = reader is Microsoft.Data.Sqlite.SqliteDataReader sqlite ? ReadNumberKey(sqlite)
                    : ColumnSort.NumberKey(reader.IsDBNull(1) ? "" : reader.GetString(1));
                var id = reader.GetInt32(0);
                if (double.IsPositiveInfinity(value)) { ids.Add(id); continue; }
                var key = NumberOrderKey(value, asc);
                if (ordered && keys.Count != 0 && keys[^1].Key > key) ordered = false;
                keys.Add(new(key, id));
            }
        }
        finally { if (opened) await conn.CloseAsync(); }
        return FinishNumberSort(keys, ids, ordered, ct);
    }

    // 12 байт на число. Второе поле сначала содержит id, на время сортировки
    // номер в порядке таблицы, затем снова id. Отдельный буфер не нужен.
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = 4)]
    private readonly record struct NumberSortRow(ulong Key, int Index);

    private static ulong NumberOrderKey(double value, bool asc)
    {
        // Порядок double.CompareTo: все NaN равны и меньше любого числа, оба нуля равны.
        if (double.IsNaN(value)) return asc ? 0 : ulong.MaxValue;
        const ulong sign = 1UL << 63;
        var bits = value == 0 ? 0UL : BitConverter.DoubleToUInt64Bits(value);
        var key = (bits & sign) == 0 ? bits ^ sign : ~bits;
        return asc ? key : ~key;
    }

    private static List<int> FinishNumberSort(List<NumberSortRow> numbers, List<int> ids, bool ordered, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (numbers.Count == 0) return ids;
        var tail = ids.Count;
        System.Runtime.InteropServices.CollectionsMarshal.SetCount(ids, checked(tail + numbers.Count));
        var result = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(ids);
        if (tail > 0) result[..tail].CopyTo(result[numbers.Count..]);
        var rows = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(numbers);
        for (int i = 0; i < rows.Length; i++)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            result[i] = rows[i].Index;
            if (!ordered) rows[i] = new(rows[i].Key, i);
        }
        if (ordered) return ids;
        var comparisons = 0;
        try
        {
            rows.Sort((a, b) =>
            {
                if ((++comparisons & 4095) == 0) ct.ThrowIfCancellationRequested();
                var c = a.Key.CompareTo(b.Key);
                return c == 0 ? a.Index.CompareTo(b.Index) : c;
            });
        }
        catch (InvalidOperationException ex) when (ex.InnerException is OperationCanceledException && ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        // Сначала извлекаем все id, затем перезаписываем исходный массив.
        for (int i = 0; i < rows.Length; i++)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            rows[i] = new(0, result[rows[i].Index]);
        }
        for (int i = 0; i < rows.Length; i++)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            result[i] = rows[i].Index;
        }
        return ids;
    }

    // Байты SQLite действительны до следующего шага читателя. Короткие числа
    // разбираем без выделения строки на каждую запись, остальные — общим разбором.
    private static double ReadNumberKey(Microsoft.Data.Sqlite.SqliteDataReader reader)
    {
        var bytes = SQLitePCL.raw.sqlite3_column_blob(reader.Handle!, 1);
        if (bytes.IsEmpty) return double.PositiveInfinity;
        // До 15 цифр целое представимо точно. Дроби, знаки, пробелы, экспоненты
        // и длинные числа оставляем штатному разбору.
        if (bytes.Length <= 15)
        {
            long integer = 0;
            var i = 0;
            for (; i < bytes.Length; i++)
            {
                var digit = bytes[i] - '0';
                if ((uint)digit > 9) break;
                integer = integer * 10 + digit;
            }
            if (i == bytes.Length) return integer;
        }
        if (bytes.Length > 64) return ColumnSort.NumberKey(reader.GetString(1));
        Span<char> text = stackalloc char[64];
        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] > 127) return ColumnSort.NumberKey(reader.GetString(1));
            text[i] = bytes[i] == ',' ? '.' : (char)bytes[i];
        }
        return double.TryParse(text[..bytes.Length], System.Globalization.NumberStyles.Any,
            System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : double.PositiveInfinity;
    }

    // Фоновый резолвер открывает только затребованные базы из снимка подключений.
    private Dictionary<int, string> SnapshotGridPaths()
    {
        var paths = RelationDbResolver.MountedPaths();
        // Без рабочего пространства старые ребра с ненулевым номером недоступны
        // и в карточке. Сортировка и фильтр должны показывать те же значения.
        if (paths.Count > 0 && MountedBaseId > 0) paths[MountedBaseId] = DbPath;
        return paths;
    }

    private Dictionary<int, string> CrossDbPathsForKeys(int collectionId, IEnumerable<string> keys) =>
        SnapshotGridPaths();

    // Вызывать в потоке чтения. Запросы вложенных свойств используют только
    // свои подключения к уже известным базам, без общего контекста окна.
    internal IDisposable OpenRelationReadScope() => new ForeignPropertyReader(SnapshotGridPaths()).OpenScope();

    // Резолвер названий целей чужих баз для фонового потока: свежие изолированные подключения по
    // снятым заранее путям; путь не снят → null → «(база недоступна)», как в ячейке.
    private static Func<int, IReadOnlyList<int>, Dictionary<int, string>?>? ForeignResolver(Dictionary<int, string>? crossPaths) =>
        crossPaths is null ? null : new ForeignPropertyReader(crossPaths).Resolve;

    // Именованный владелец делегата сохраняет прежний API Title-резолвера и дает общему чтению
    // связей доступ к выбранному свойству. Вложенные lookup работают на тех же своих контекстах.
    private sealed class ForeignPropertyReader(Dictionary<int, string> paths)
    {
        public Dictionary<int, string>? Resolve(int dbId, IReadOnlyList<int> ids) => ResolveProperty(dbId, ids, TitleKey);

        public Dictionary<int, string>? ResolveProperty(int dbId, IReadOnlyCollection<int> ids, string propertyKey)
        {
            using var scope = new ReadScope(paths);
            scope.Activate();
            return scope.Resolve(dbId)?.GetRecordPropertyValues(ids, propertyKey);
        }

        public IDisposable OpenScope()
        {
            var scope = new ReadScope(paths);
            scope.Activate();
            return scope;
        }

        private sealed class ReadScope(Dictionary<int, string> paths) : IDisposable
        {
            private readonly Dictionary<int, (AppDbContext Db, ConstructorRepository Repo)> _opened = [];
            private IDisposable? _active;

            public IDisposable Activate() => _active = RelationDbResolver.UseScopedResolver(Resolve,
                repo => paths.FirstOrDefault(kv => kv.Value == repo.DbPath).Key);

            public ConstructorRepository? Resolve(int dbId)
            {
                if (_opened.TryGetValue(dbId, out var cached)) return cached.Repo;
                if (!paths.TryGetValue(dbId, out var path)) return null;
                AppDbContext? context = null;
                try
                {
                    context = new AppDbContext(path);
                    if (!context.IsPostgres && NetworkPath.IsKnownNetwork(path)) context.ExpectedBaseId = dbId;
                    context.ApplyPerformancePragmas();
                    var permissions = new PermissionService(context) { DbId = dbId };
                    permissions.Reload(notify: false);
                    var repo = new ConstructorRepository(context) { Permissions = permissions };
                    _opened[dbId] = (context, repo);
                    return repo;
                }
                catch (Exception ex) when (ex is System.Data.Common.DbException or System.IO.IOException
                                                    or InvalidOperationException or ArgumentException)
                {
                    context?.Dispose();
                    return null;
                }
            }

            public void Dispose()
            {
                _active?.Dispose();
                _active = null;
                foreach (var (context, _) in _opened.Values) context.Dispose();
                _opened.Clear();
            }
        }
    }
}
