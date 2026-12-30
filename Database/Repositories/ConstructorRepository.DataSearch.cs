using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SmartBase.Core.Models;
using SmartBase.Core.Search;

namespace SmartBase.Database.Repositories;

/// <summary>
/// Поиск по данным с полосы заголовка (docs/developer/features/data-search.md). Строение базы
/// читается целиком: группы, коллекции и свойства — сотни строк. Записи база отбирает по одному
/// слову (<see cref="SearchPlanner"/>), а точное сравнение со всем запросом идет в программе по
/// прочитанным записям (<see cref="SearchMatcher"/>).
///
/// Индекса по тексту нет (FTS пробовали и убрали), поэтому редкое слово в большой базе означает
/// проход по всем значениям. Проход идет на отдельных подключениях, прерывается каждым новым
/// символом запроса и останавливается, как только найдено достаточно: панель показывает первые
/// совпадения и пишет, что их больше.
/// </summary>
public partial class ConstructorRepository
{
    // Кандидатов читаем порциями: одна порция — один запрос значений по ключу записи.
    private const int SearchBatch = 200;

    /// <summary>Строение базы для поиска по данным, на ОТДЕЛЬНОМ подключении. Права просмотра
    /// коллекций — из кеша прав этой базы (<see cref="Permissions"/>). Записи видимых коллекций
    /// считаются не дальше <paramref name="recordLimit"/>.</summary>
    public SearchBaseSource ReadSearchSourceIsolated(int dbId, string baseName, CancellationToken ct,
                                                     int recordLimit = SearchCatalog.RecordCountLimit)
    {
        using var ctx = new AppDbContext(db.DbPath) { ExpectedBaseId = UsesSharedCellQueue ? MountedBaseId : 0 };
        ctx.ApplyPerformancePragmas();
        ct.ThrowIfCancellationRequested();
        var groups = ctx.DbGroups.AsNoTracking().OrderBy(g => g.Position).ThenBy(g => g.Id)
            .Select(g => new { g.Id, g.Name, g.ParentId }).ToList();
        var collections = ctx.DbCollections.AsNoTracking().OrderBy(c => c.Position).ThenBy(c => c.Id)
            .Select(c => new { c.Id, c.Name, c.GroupId }).ToList();
        var fields = ctx.DbFields.AsNoTracking().OrderBy(f => f.Position).ThenBy(f => f.Id)
            .Select(f => new { f.Id, f.CollectionId, f.Name, f.FieldType, f.ConfigJson, f.IsDescription, f.IsCalStart, f.IsTaskExec, f.IsTaskStatus }).ToList();
        ct.ThrowIfCancellationRequested();
        var users = fields.Any(f => f.FieldType == "user")
            ? ctx.DbUsers.AsNoTracking().Where(u => u.IsApproved).OrderBy(u => u.DisplayName).Select(u => u.DisplayName).ToList()
            : [];
        // Скрытого из списков (удаляется в фоне, копия еще заполняется — Vanishing) нет и в поиске:
        // иначе найденная запись открывала бы коллекцию, которой в дереве нет.
        if (new ConstructorRepository(ctx).Vanishing() is { } gone)
        {
            var goneGroups = VanishingSubtrees(gone.Groups, groups.Select(g => (g.Id, g.ParentId)));
            groups = groups.Where(g => !goneGroups.Contains(g.Id)).ToList();
            collections = collections.Where(c => !gone.Collections.Contains(c.Id)
                                                 && !(c.GroupId is int gid && goneGroups.Contains(gid))).ToList();
        }
        var byCollection = fields.ToLookup(f => f.CollectionId);
        var canView = collections.ToDictionary(c => c.Id, c => Permissions?.Can(PermAction.ViewCollection, c.Id) ?? true);
        ct.ThrowIfCancellationRequested();
        var records = CountSearchRecords(ctx, canView, recordLimit);
        return new SearchBaseSource(
            dbId, baseName,
            groups.Select(g => new SearchGroupSource(g.Id, g.Name, g.ParentId)).ToList(),
            collections.Select(c => new SearchCollectionSource(
                c.Id, c.Name, c.GroupId,
                canView[c.Id],
                byCollection[c.Id].Select(f => new SearchFieldSource(
                    f.Id, f.Name, f.FieldType, f.ConfigJson ?? "{}", f.IsDescription,
                    FieldTypeInfo.IsOptionList(f.FieldType) ? ReadOptions(f.ConfigJson) : [],
                    f.IsCalStart && f.FieldType == "date", f.IsTaskExec && f.FieldType == "user", f.IsTaskStatus)).ToList())).ToList(),
            users, records);
    }

    // Сколько записей в коллекциях, которые видно, — для плитки «Записи» пустой панели поиска. Не
    // дальше limit: точный счет большой базы — секунды (EstimateRecordCount), а панель открывают часто.
    private static int CountSearchRecords(AppDbContext ctx, IReadOnlyDictionary<int, bool> canView, int limit)
    {
        var visible = canView.Where(pair => pair.Value).Select(pair => pair.Key).ToList();
        if (visible.Count == 0) return 0;
        var where = visible.Count == canView.Count ? "" : $" WHERE CollectionId IN ({IdList(visible)})";
        var conn = ctx.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open) ctx.Database.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM (SELECT 1 FROM db_records{where} LIMIT @n) AS r";
        AddParam(cmd, "@n").Value = limit;
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Записи для поиска по данным, на двух ОТДЕЛЬНЫХ подключениях: одно отбирает кандидатов,
    /// второе читает их значения. Каждая порция уходит в <paramref name="onBatch"/>; false из
    /// него останавливает поиск (найдено достаточно). Отмена прерывает запрос внутри базы.
    /// </summary>
    public void SearchRecordsIsolated(IReadOnlyList<RecordScan> scans, Func<IReadOnlyList<SearchRecordRow>, bool> onBatch,
                                      CancellationToken ct)
    {
        if (scans.Count == 0) return;
        using var slow = Logging.Diag.Measure("поиск по данным", Logging.Diag.Background,
                                              $"{SmartBase.Utils.DbErrors.Display(db.DbPath)}, коллекций {scans.Select(s => s.CollectionId).Distinct().Count()}");
        using var scanCtx = new AppDbContext(db.DbPath) { ExpectedBaseId = UsesSharedCellQueue ? MountedBaseId : 0 };
        using var loadCtx = new AppDbContext(db.DbPath) { ExpectedBaseId = UsesSharedCellQueue ? MountedBaseId : 0 };
        scanCtx.ApplyPerformancePragmas();
        loadCtx.ApplyPerformancePragmas();
        scanCtx.Database.OpenConnection();
        loadCtx.Database.OpenConnection();
        var scanConn = scanCtx.Database.GetDbConnection();
        var loadConn = loadCtx.Database.GetDbConnection();
        using var stopScan = Interrupt(scanConn, ct);
        using var stopLoad = Interrupt(loadConn, ct);
        var postgres = scanCtx.IsPostgres;
        var seen = new HashSet<int>();
        var pending = new List<int>(SearchBatch);
        var read = 0;
        try
        {
            foreach (var scan in scans)
            {
                if (!CanView(scan.CollectionId)) continue;
                foreach (var (sql, patterns) in ScanQueries(scan, postgres))
                {
                    ct.ThrowIfCancellationRequested();
                    using var cmd = scanConn.CreateCommand();
                    cmd.CommandText = sql;
                    if (sql.Contains("@c", StringComparison.Ordinal)) AddParam(cmd, "@c").Value = scan.CollectionId;
                    for (var i = 0; i < patterns.Count; i++) AddParam(cmd, "@p" + i.ToString(CultureInfo.InvariantCulture)).Value = patterns[i];
                    using var cancelPg = postgres ? ct.Register(cmd.Cancel) : default;
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        var id = reader.GetInt32(0);
                        if (!seen.Add(id)) continue;
                        pending.Add(id);
                        if (pending.Count >= SearchBatch && !Flush()) return;
                    }
                }
                // Порция на каждую коллекцию: найденное в первых коллекциях видно, пока идут остальные.
                if (pending.Count > 0 && !Flush()) return;
            }
        }
        // Cancel у драйвера PostgreSQL может выдать OperationCanceledException с
        // собственным токеном. Для Task.Run это Faulted, пока не передан токен поиска.
        // Внешние отмены и настоящие ошибки чтения должны по-прежнему попасть в журнал.
        catch (Exception ex) when (ct.IsCancellationRequested && ex is
            (OperationCanceledException or SqliteException { SqliteErrorCode: 9 }
             or Npgsql.PostgresException { SqlState: "57014" }))
        {
            throw new OperationCanceledException("Поиск отменен.", ex, ct);
        }
        finally
        {
            slow.Context += $", прочитано {read:N0}";
        }

        bool Flush()
        {
            ct.ThrowIfCancellationRequested();
            var rows = LoadSearchRows(loadConn, pending);
            read += rows.Count;
            pending.Clear();
            rows.RemoveAll(row => !CanView(row.CollectionId));
            return rows.Count == 0 || onBatch(rows);
        }
    }

    // Запросы отбора одной коллекции: колонки записи, значения текстом, значения в JSON,
    // заполненные свойства. У каждого — свои образцы слова (@p0, @p1…), коллекция — @c.
    private static IEnumerable<(string Sql, List<string> Patterns)> ScanQueries(RecordScan scan, bool postgres)
    {
        if (scan.AllRecords)
        {
            yield return ("SELECT Id FROM db_records WHERE CollectionId = @c ORDER BY Position", []);
            yield break;
        }
        if (scan.FilledFields.Count > 0)
            yield return ($"SELECT RecordId FROM db_field_values WHERE FieldId IN ({IdList(scan.FilledFields)}) AND Value <> ''", []);
        if (scan.Word is not { Length: > 0 } word) yield break;

        var plain = TextPattern(word, postgres);
        if (scan.Columns.Count > 0)
        {
            var columns = scan.Columns.Select(column => Match(ColumnName(column), plain, postgres, 0));
            yield return ($"SELECT Id FROM db_records WHERE CollectionId = @c AND ({string.Join(" OR ", columns)}) ORDER BY Position",
                          plain.Patterns);
        }
        if (scan.TextFields.Count > 0)
            yield return ($"SELECT RecordId FROM db_field_values WHERE FieldId IN ({IdList(scan.TextFields)}) AND {Match("Value", plain, postgres, 0)}",
                          plain.Patterns);
        if (scan.JsonFields.Count > 0)
        {
            // Мультисписок и несколько файлов хранятся в JSON: буквы не латиницы в нем записаны
            // кодом \uXXXX. Один путь файла и прежнее одиночное значение — обычным текстом.
            var escaped = JsonPattern(word, postgres);
            var patterns = plain.Patterns.Concat(escaped.Patterns).ToList();
            var condition = escaped.Patterns.Count == 0
                ? Match("Value", plain, postgres, 0)
                : $"({Match("Value", plain, postgres, 0)} OR {Match("Value", escaped, postgres, plain.Patterns.Count)})";
            yield return ($"SELECT RecordId FROM db_field_values WHERE FieldId IN ({IdList(scan.JsonFields)}) AND {condition}", patterns);
        }
    }

    private static string ColumnName(RecordColumn column) => column switch
    {
        RecordColumn.Title     => "Title",
        RecordColumn.CreatedBy => "CreatedBy",
        RecordColumn.UpdatedBy => "UpdatedBy",
        RecordColumn.CreatedAt => "CreatedAt",
        _                      => "UpdatedAt",
    };

    private static string IdList(IReadOnlyList<int> ids) =>
        string.Join(",", ids.Select(id => id.ToString(CultureInfo.InvariantCulture)));

    // Образцы слова для одной колонки. Fold — колонку надо свернуть по «е с точками» (только PG:
    // в SQLite обе буквы стоят в классе образца).
    private sealed record WordPattern(List<string> Patterns, bool Fold);

    private static string Match(string column, WordPattern pattern, bool postgres, int first)
    {
        var target = postgres && pattern.Fold ? $"translate({column}, '\u0451\u0401', '\u0435\u0415')" : column;
        var parts = pattern.Patterns.Select((_, i) =>
            postgres ? $"{target} ILIKE @p{first + i} ESCAPE '!'" : $"{target} GLOB @p{first + i}");
        return "(" + string.Join(" OR ", parts) + ")";
    }

    // SQLite: один образец GLOB, где у каждой буквы класс из строчной и прописной («[пП][лЛ]…»),
    // у «е» — еще «е с точками». Встроенные LIKE и lower() различают регистр кириллицы, а
    // функция сравнения в программе на каждую строку в разы дороже прохода внутри базы.
    // PostgreSQL: ILIKE и варианты регистра (кириллицу ILIKE сводит не при всякой локали сервера,
    // как и в поиске задач), «е с точками» сворачивает translate.
    private static WordPattern TextPattern(string word, bool postgres)
    {
        var folded = SearchText.Fold(word);
        if (postgres)
            return new WordPattern(SearchText.CaseVariants(folded).Select(v => "%" + SearchLikeText(v) + "%").ToList(),
                                   folded.Contains('\u0435'));
        var glob = new StringBuilder("*");
        foreach (var c in folded) glob.Append(GlobClass(Alternatives(c)));
        return new WordPattern([glob.Append('*').ToString()], false);
    }

    // Слово в коде JSON: у каждой буквы — ее строчный и прописной код. Цифры кода в образце
    // любого регистра: программа пишет их прописными, но значение могло прийти и из другого места.
    private static WordPattern JsonPattern(string word, bool postgres)
    {
        var folded = SearchText.Fold(word);
        if (folded.All(c => c < 128 && JsonText(c.ToString()).Length == 1)) return new WordPattern([], false);
        if (postgres)
        {
            // ILIKE не связывает коды строчной и прописной буквы: варианты регистра слова.
            var variants = SearchText.CaseVariants(folded).Select(v => "%" + SearchLikeText(JsonText(v)) + "%").Distinct().ToList();
            return new WordPattern(variants, false);
        }
        var glob = new StringBuilder("*");
        foreach (var c in folded)
        {
            var codes = Alternatives(c).Select(alt => JsonText(alt.ToString())).Distinct().ToList();
            if (codes.All(code => code.Length == 1)) { glob.Append(GlobClass(codes.Select(code => code[0]))); continue; }
            var length = codes.Max(code => code.Length);
            for (var i = 0; i < length; i++)
            {
                var at = codes.Where(code => i < code.Length).Select(code => code[i])
                              .SelectMany(ch => char.IsAsciiLetter(ch) ? new[] { char.ToLowerInvariant(ch), char.ToUpperInvariant(ch) } : [ch]);
                glob.Append(GlobClass(at));
            }
        }
        return new WordPattern([glob.Append('*').ToString()], false);
    }

    private static IEnumerable<char> Alternatives(char folded)
    {
        yield return folded;
        var upper = char.ToUpperInvariant(folded);
        if (upper != folded) yield return upper;
        if (folded == '\u0435') { yield return '\u0451'; yield return '\u0401'; }
    }

    // Класс GLOB из одного знака или набора; знаки GLOB в нем теряют особый смысл. «]» стоит
    // первым (иначе закрыл бы класс), «-» последним (иначе задал бы диапазон), «^» не первым
    // (иначе обратил бы класс).
    private static string GlobClass(IEnumerable<char> chars)
    {
        var set = chars.Distinct().ToList();
        if (set.Count == 1 && set[0] is not ('*' or '?' or '[' or ']')) return set[0].ToString();
        var ordered = set.OrderBy(c => c switch { ']' => 0, '^' => 2, '-' => 3, _ => 1 }).ToList();
        // Только «^» и «-»: «-» первым тоже обычный знак.
        if (ordered[0] == '^') ordered.Reverse();
        return "[" + string.Concat(ordered) + "]";
    }

    private static string SearchLikeText(string text) =>
        text.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_");

    private static string JsonText(string text) => JsonEncodedText.Encode(text).ToString();

    // Записи порции и все их значения: точное сравнение идет в программе.
    private static List<SearchRecordRow> LoadSearchRows(DbConnection conn, List<int> ids)
    {
        var list = IdList(ids);
        var values = new Dictionary<int, Dictionary<int, string>>(ids.Count);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"SELECT RecordId, FieldId, Value FROM db_field_values WHERE RecordId IN ({list})";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(2)) continue;
                var record = reader.GetInt32(0);
                if (!values.TryGetValue(record, out var fields)) values[record] = fields = [];
                fields[reader.GetInt32(1)] = reader.GetString(2);
            }
        }
        var rows = new List<SearchRecordRow>(ids.Count);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Id, CollectionId, Position, Title, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy " +
                              $"FROM db_records WHERE Id IN ({list})";
            using var reader = cmd.ExecuteReader();
            string Text(int i) => reader.IsDBNull(i) ? "" : reader.GetString(i);
            while (reader.Read())
            {
                var id = reader.GetInt32(0);
                rows.Add(new SearchRecordRow(id, reader.GetInt32(1), reader.GetInt32(2), Text(3), Text(4), Text(5), Text(6), Text(7),
                    values.TryGetValue(id, out var fields) ? fields : new Dictionary<int, string>()));
            }
        }
        return rows;
    }

    // Отмена прерывает запрос SQLite внутри базы; у PostgreSQL — Cancel самой команды.
    private static CancellationTokenRegistration Interrupt(DbConnection conn, CancellationToken ct) =>
        ct.CanBeCanceled && conn is SqliteConnection sqlite
            ? ct.Register(() => { if (sqlite.Handle is { } handle) SQLitePCL.raw.sqlite3_interrupt(handle); })
            : default;
}
