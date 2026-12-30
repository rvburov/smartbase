using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Serilog;
using SmartBase.Core.Models;
using SmartBase.Core.Exporters.TableWriters;

namespace SmartBase.Database;

public sealed partial class DatabaseManager
{
    private const string TitleRepairKey = "repair.title-null";
    private const string NumberRepairKey = "repair.number-display";
    private const int RepairBatch = 512;

    private static bool NeedsLegacyRepair(DbConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT COUNT(*) FROM db_meta WHERE Key IN ('{TitleRepairKey}', '{NumberRepairKey}') AND Value = '1'
            """;
        return Convert.ToInt64(cmd.ExecuteScalar()) != 2;
    }

    private static async Task RepairLegacyValuesAsync(string path, int expected, string name, CancellationToken ct)
    {
        try
        {
            await Core.HeavyWorkQueue.Shared.RunServiceAsync("Исправление старых значений", name, () =>
            {
                using var measure = Core.BackgroundMetrics.Repair.Measure();
                using var ctx = new AppDbContext(path) { ExpectedBaseId = expected };
                ctx.ApplyPerformancePragmas();
                ctx.Database.OpenConnection();
                var conn = ctx.Database.GetDbConnection();
                // Другой экземпляр мог закончить ремонт, пока мы ждали места.
                if (ReadMetaLong(conn, TitleRepairKey) != 1)
                {
                    RepairNullTitles(ctx, ct);
                    MarkRepaired(ctx, TitleRepairKey, ct);
                }
                if (ReadMetaLong(conn, NumberRepairKey) != 1)
                {
                    RepairFormattedNumbers(ctx, ct);
                    MarkRepaired(ctx, NumberRepairKey, ct);
                }
                return true;
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Warning("Ремонт старого файла отложен до следующего подключения. Ошибка {Type}", ex.GetType().Name);
        }
    }

    private static void MarkRepaired(AppDbContext ctx, string key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ctx.Database.ExecuteSqlInterpolated($"""
            INSERT INTO db_meta (Key, Value) VALUES ({key}, '1')
            ON CONFLICT (Key) DO UPDATE SET Value = '1'
            """);
    }

    // Старые файлы без ограничения NOT NULL могли содержать NULL в названии.
    // Сначала читаем, чтобы не удерживать блокировку записи на время поиска.
    private static void RepairNullTitles(AppDbContext ctx, CancellationToken ct)
    {
        var after = 0;
        var total = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var ids = ctx.Database.SqlQuery<int>($"""
                SELECT Id AS Value FROM db_records WHERE Id > {after} AND Title IS NULL
                ORDER BY Id LIMIT {RepairBatch}
                """).ToList();
            if (ids.Count == 0) break;
            var json = System.Text.Json.JsonSerializer.Serialize(ids);
            total += ctx.Database.ExecuteSqlInterpolated($"""
                UPDATE db_records SET Title = '' WHERE Title IS NULL AND Id IN (SELECT value FROM json_each({json}))
                """);
            if (ids.Count < RepairBatch) break;
            after = ids[^1];
            Thread.Sleep(10);
        }
        if (total > 0) Log.Information("Исправлено пустых названий записей {Count}", total);
    }

    // До 15.09.2026 панель могла записать строку показа («1 234 567,50 ₽») вместо
    // числа. Чужой текст и значения без формата оставляем как есть.
    private static void RepairFormattedNumbers(AppDbContext ctx, CancellationToken ct)
    {
        var fields = ctx.DbFields.AsNoTracking().Where(f => f.FieldType == "number")
            .Select(f => new { f.Id, f.ConfigJson }).ToList();
        var count = 0;
        foreach (var field in fields)
        {
            var format = NumberFormatValue.FromConfig(field.ConfigJson);
            if (format.Kind == NumberFormatKind.Plain) continue;
            var after = "";
            var last = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                // В файле WITHOUT ROWID индекс (FieldId, Value) содержит и RecordId.
                // Курсор двигается по всем кандидатам, даже если ни один не исправлен.
                var candidates = ctx.Database.SqlQuery<NumberCandidate>($"""
                    SELECT RecordId, Value FROM db_field_values WHERE FieldId = {field.Id}
                      AND (Value, RecordId) > ({after}, {last}) AND Value GLOB '*[^0-9.,-]*'
                    ORDER BY Value, RecordId LIMIT {RepairBatch}
                    """).ToList();
                var edits = new List<NumberEdit>();
                foreach (var row in candidates)
                {
                    if (WriterHelpers.TryNumber(row.Value, out _)
                        || !NumberFormatValue.TryParseDisplay(row.Value, format, format.DecimalSeparator, out var value)
                        || !WriterHelpers.TryNumber(value, out _)) continue;
                    edits.Add(new(row.RecordId, row.Value, value));
                }
                if (edits.Count > 0)
                    count += SaveRepairedNumbers(ctx, field.Id, field.ConfigJson, edits);
                if (candidates.Count < RepairBatch) break;
                (after, last) = (candidates[^1].Value, candidates[^1].RecordId);
                Thread.Sleep(10);
            }
        }
        if (count > 0) Log.Information("Исправлено чисел в старом формате {Count}", count);
    }

    private sealed record NumberCandidate(int RecordId, string Value);
    internal sealed record NumberEdit(int Record, string Original, string Value);

    internal static int SaveRepairedNumbers(AppDbContext ctx, int field, string? config, IReadOnlyList<NumberEdit> edits)
    {
        using var transaction = ctx.Database.BeginTransaction();
        if (!ctx.DbFields.AsNoTracking().Any(f => f.Id == field && f.FieldType == "number" && f.ConfigJson == config))
            throw new InvalidOperationException("Формат числа изменился во время ремонта.");
        using var cmd = ctx.Database.GetDbConnection().CreateCommand();
        cmd.Transaction = transaction.GetDbTransaction();
        cmd.CommandText = """
            UPDATE db_field_values SET Value = @new
            WHERE RecordId = @id AND FieldId = @field AND Value = @old
            """;
        DbParameter Parameter(string name)
        {
            var parameter = cmd.CreateParameter();
            parameter.ParameterName = name;
            cmd.Parameters.Add(parameter);
            return parameter;
        }
        Parameter("@field").Value = field;
        var record = Parameter("@id");
        var before = Parameter("@old");
        var after = Parameter("@new");
        var count = 0;
        foreach (var edit in edits)
        {
            record.Value = edit.Record;
            before.Value = edit.Original;
            after.Value = edit.Value;
            count += cmd.ExecuteNonQuery();
        }
        // Процесс мог завершиться до следующей порции. Отметка нужна и
        // поллеру, и восстановлению автоматических связей при следующем запуске.
        if (count > 0) ChangeScope.NoteUnlogged(ctx);
        transaction.Commit();
        return count;
    }
}
