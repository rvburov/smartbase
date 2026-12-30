using Serilog;
using Serilog.Events;
using SmartBase.Utils;

namespace SmartBase.Logging;

/// <summary>
/// Диагностический лог приложения: Serilog пишет структурированные записи (уровень,
/// сообщение, исключение) в отдельную базу <c>logs.db</c> рядом с app.db (см.
/// <see cref="AppSettings.LogsDbPath"/>). Единый файл на приложение, не per-database —
/// поэтому логгер статический (как AppSettings/DatabaseRegistry), DI не используется.
///
/// Читает логи разработчик: внутри приложения — раздел «Профиль → Логи» (ProfileLogsTable),
/// снаружи — открыв logs.db в DB Browser for SQLite. Существующий crash.log (Program.cs)
/// остается независимым резервом на случай сбоя до/после инициализации Serilog.
///
/// Таблица <c>logs</c> создается приемником автоматически при первой записи; столбцы —
/// Timestamp/Level/RenderedMessage/Exception/Properties (схему задает Serilog.Sinks.SQLite,
/// ее же читает Logging/LogReader).
/// </summary>
public static class AppLog
{
    // Внутренние ошибки приемника за сеанс — не больше стольких строк в crash.log: сбой
    // приемника (диск полон, файл занят) повторяется на каждой записи и залил бы резерв.
    private const int SelfLogLimit = 20;
    private static int _selfLogCount;

    // Приемник SQLite присылает в SelfLog и обычные сообщения о каждой порции.
    // За первые секунды они расходовали все 20 записей резерва для реальных сбоев.
    // Пропускаем только известные полные строки. Неизвестный формат оставляем.
    internal static bool IsSinkActivity(string message)
    {
        var line = message.AsSpan().TrimEnd();
        int space = line.IndexOf(' ');
        if (space < 0 || !DateTime.TryParseExact(line[..space], "O", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out _)) return false;
        var body = line[(space + 1)..];
        const string send = "Sending batch of ", logs = " logs", deleted = " records deleted";
        const string cleanup = "Deleting log entries older than ";
        if (body.StartsWith(send, StringComparison.Ordinal) && body.EndsWith(logs, StringComparison.Ordinal)
            && body.Length > send.Length + logs.Length)
            return uint.TryParse(body[send.Length..^logs.Length], out _);
        if (body.EndsWith(deleted, StringComparison.Ordinal))
            return uint.TryParse(body[..^deleted.Length], out _);
        return body.StartsWith(cleanup, StringComparison.Ordinal)
            && DateTimeOffset.TryParse(body[cleanup.Length..], System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out _);
    }

    /// <summary>Настроить и запустить глобальный логгер. Вызывать один раз на старте
    /// (Program.Main), после создания папки данных (AppSettings.EnsureCreated).</summary>
    public static void Init()
    {
        // Внутренние ошибки самого Serilog (logs.db заблокирован, поврежден, диск полон) иначе
        // теряются молча — журнал выглядит пустым ровно тогда, когда нужен. Направляем их в
        // независимый crash.log (см. CrashLog), чтобы отказ приемника был виден хоть где-то.
        Serilog.Debugging.SelfLog.Enable(message =>
        {
            if (Volatile.Read(ref _selfLogCount) >= SelfLogLimit || IsSinkActivity(message)) return;
            if (Interlocked.Increment(ref _selfLogCount) <= SelfLogLimit)
                CrashLog.Append("serilog", message);
        });

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .Enrich.FromLogContext()
            .WriteTo.SQLite(
                sqliteDbPath: AppSettings.LogsDbPath,
                tableName: "logs",
                restrictedToMinimumLevel: LogEventLevel.Information,
                storeTimestampInUtc: true,
                // batchSize=1: писать каждую запись сразу (~0.1 c), а не копить пачкой по
                // 100 или ждать таймер сброса ~10 c. Для диагностики объем мал — эффективность
                // пакетов не нужна, зато свежие ошибки видны в разделе «Логи» мгновенно и
                // почти не теряются при аварийном завершении (окно до сброса ничтожно).
                batchSize: 1,
                // Автоочистка: записи старше 30 дней приемник удаляет сам — logs.db не разрастется.
                retentionPeriod: TimeSpan.FromDays(30))
            .CreateLogger();
    }

    /// <summary>Дописать буфер и закрыть приемник при выходе (Program.Main, finally).</summary>
    public static void Shutdown() => Log.CloseAndFlush();
}
