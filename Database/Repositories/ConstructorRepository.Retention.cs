using Microsoft.EntityFrameworkCore;

namespace SmartBase.Database.Repositories;

public partial class ConstructorRepository
{
    // Пустая проверка не берет замок записи SQLite и не вызывает триггеры.
    // В очереди не держим открытое подключение. Удаление можно безопасно
    // остановить между пакетами, остаток подберет следующее подключение.
    private Task TrimExpired(DateTime boundary, int? retentionMonths, string name, CancellationToken ct)
    {
        var tasks = retentionMonths is null;
        var cutoff = boundary.ToString("o");
        var path = db.DbPath;
        var expected = db.ExpectedBaseId;
        const int batch = 1000;
        AppDbContext Open()
        {
            var ctx = new AppDbContext(path) { ExpectedBaseId = expected };
            ctx.ApplyPerformancePragmas();
            return ctx;
        }
        return Task.Run(async () =>
        {
            try
            {
                if (ct.IsCancellationRequested) return;
                using var measure = Core.BackgroundMetrics.Retention.Measure();
                using (var ctx = Open())
                {
                    FormattableString probe = tasks
                        ? (FormattableString)$"""SELECT Id AS "Value" FROM task_events WHERE Ts < {cutoff} LIMIT 1"""
                        : $"""SELECT Id AS "Value" FROM change_log WHERE Ts < {cutoff} LIMIT 1""";
                    if (!ctx.Database.SqlQuery<long>(probe).Any()) return;
                }
                var title = tasks ? "Очистка старых уведомлений" : "Очистка журнала";
                await Core.HeavyWorkQueue.Shared.RunServiceAsync(title, name, () =>
                {
                    using var ctx = Open();
                    // Условия проверяются той же командой, что удаляет строки.
                    // Если администратор изменил срок при ожидании, старый срок уже неприменим.
                    FormattableString trim = tasks
                        ? (FormattableString)$"""
                            DELETE FROM task_events WHERE Id IN
                            (SELECT Id FROM task_events WHERE Ts < {cutoff} ORDER BY Ts LIMIT {batch})
                            """
                        : $"""
                            DELETE FROM change_log
                            WHERE EXISTS (SELECT 1 FROM db_meta WHERE Key = {PermissionService.MetaRetentionEnabled} AND Value = '1')
                              AND EXISTS (SELECT 1 FROM db_meta WHERE Key = {PermissionService.MetaRetentionMonths}
                                          AND Value = {retentionMonths.ToString()})
                              AND Id IN
                            (SELECT Id FROM change_log WHERE Ts < {cutoff} ORDER BY Ts LIMIT {batch})
                            """;
                    while (!ct.IsCancellationRequested)
                    {
                        if (ctx.Database.ExecuteSqlInterpolated(trim) < batch) break;
                        Thread.Sleep(20);
                    }
                    return true;
                }, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Serilog.Log.Warning("Очистка по сроку хранения отложена до следующего подключения. Ошибка {Type}",
                    ex.GetType().Name);
            }
        });
    }
}
