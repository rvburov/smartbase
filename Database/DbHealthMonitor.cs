using System.Globalization;
using Microsoft.Data.Sqlite;
using Npgsql;
using Serilog;
using SmartBase.Database.Entities;
using SmartBase.Logging;

namespace SmartBase.Database;

/// <summary>
/// Монитор доступности смонтированных БД. Общая база в сетевой папке может пропасть на
/// ходу (сервер выключили, файл удалили/переместили) — приложение не должно ни падать,
/// ни молча работать с «мертвым» файлом. Монитор периодически пробует каждую
/// недефолтную БД; при потере поднимает <see cref="DatabaseLost"/> (MainWindow
/// размонтирует, покажет заглушку «недоступна» и уведомление), затем сам ретраит путь
/// с бэкофом и, когда файл вернулся, ставит базу в очередь монтирования — она оживает
/// без действий пользователя.
///
/// Две вещи, которых не видно по одной пробе:
///  • сервер перезагружают целиком, и базы на одном пути (<see cref="NetworkPath.ServerRoot"/>)
///    пропадают вместе — потеря одной сразу проверяет соседей и объявляется одной пачкой,
///    чтобы UI-поток не упирался в каждую мертвую базу по очереди;
///  • после обрыва SQLite может вернуть BUSY при попытке взять блокировку.
///    Рабочий код сообщает об этом через <see cref="ReportBusy"/>, и монитор
///    проверяет файл отдельным подключением, не дожидаясь планового тика.
///
/// События поднимаются ИЗ ФОНОВОГО ПОТОКА — подписчик маршалит в UI сам.
/// </summary>
public sealed class DbHealthMonitor : IDisposable
{
    /// <summary>БД потеряна: (dbId, причина — «файл не найден» / «связь потеряна»).</summary>
    public event Action<int, string>? DatabaseLost;

    /// <summary>Файл общей базы держит другой процесс: серия BUSY при доступном пути
    /// — (dbId, надпись под именем базы); null — занятость прошла, надпись снять.</summary>
    public event Action<int, string?>? DatabaseBusy;

    private readonly Workspace  _ws;
    private readonly MountQueue _queue;
    private readonly Timer      _timer;
    private readonly object     _gate = new();

    // Счетчик подряд неудачных проб по dbId (потеря объявляется после 2 подряд —
    // одиночный таймаут сети не должен ронять базу).
    private readonly Dictionary<int, int> _failStreak = [];
    private readonly Dictionary<int, DatabaseManager> _probing = [];
    private readonly Dictionary<int, long> _serverResponse = [];
    private bool _disposed;
    private bool _started;

    // Потерянные БД, которые монитор ретраит сам. Бэкоф 5 → 15 → 60 с (потолок). Причина и
    // время потери — для живой надписи под именем базы в сайдбаре и настройках.
    private sealed record LostDb(DatabaseRefEntity Entry, string Reason, DateTime LostAt,
                                 int Attempt, DateTime NextTry, int ExpectedBaseId = 0);
    private readonly Dictionary<int, LostDb> _lost = [];
    // Внеплановая проверка, запрошенная из рабочего кода (ReportFailure/ReportBusy).
    private readonly HashSet<int> _urgent = [];
    // Срочные проверки, вызванные BUSY сетевой базы, и история повторов.
    // Если файл доступен, но систематически занят, показываем одно предупреждение.
    private readonly HashSet<int> _busyReported = [];
    private readonly Dictionary<int, Queue<DateTime>> _busyHistory = [];
    private readonly HashSet<int> _busyShown = [];

    private static readonly TimeSpan BusyWindow     = TimeSpan.FromMinutes(10);
    private const int             BusyToEscalate    = 5;
    private static readonly TimeSpan BusyClearAfter = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan BusyLogPeriod  = TimeSpan.FromMinutes(1);
    public const string BusyStatus = "занята другим компьютером";

    private const int ProbePeriodMs   = 10_000;  // штатный тик
    private const int ProbeWaitMs     = 5_000;   // ожидание пробы (дальше поток бросаем)
    // Локальный файл не «виснет», как сетевая папка: проба дольше ProbeWaitMs — это занятый диск,
    // а не потеря. Замер: перенос гигабайтного журнала после удаления столбца на базе 31 ГБ держал
    // чтение нового подключения 7 с, и две такие пробы подряд объявляли базу «потерянной» —
    // она пропадала из боковой панели и монтировалась заново. Локальной базе дается минута.
    private const int LocalProbeWaitMs = 60_000;
    private const int FailsToDeclare  = 2;       // подряд неудач до объявления потери

    public DbHealthMonitor(Workspace ws, MountQueue queue)
    {
        _ws    = ws;
        _queue = queue;
        _timer = new Timer(_ => Tick(), null, Timeout.Infinite, Timeout.Infinite);
        AppDbContext.SharedFileVerified += NoteVerifiedFile;
    }

    public void Start()
    {
        lock (_gate)
        {
            // Повторный показ окна из трея не должен отодвигать проверку.
            if (_disposed || _started) return;
            _timer.Change(ProbePeriodMs, ProbePeriodMs);
            _started = true;
        }
    }

    public void Dispose()
    {
        lock (_gate) { _disposed = true; _lost.Clear(); _probing.Clear(); }
        AppDbContext.SharedFileVerified -= NoteVerifiedFile;
        _timer.Dispose();
    }

    /// <summary>Ошибка БД из рабочего кода (правка ячейки, подгрузка страницы и т.п.):
    /// коды «файл пропал/поврежден» → немедленная внеплановая проверка этой БД.
    /// BUSY/LOCKED потерей НЕ считаются — это штатная конкуренция писателей
    /// (для сетевой базы см. <see cref="ReportBusy"/>).</summary>
    public void ReportFailure(int dbId, Exception ex)
    {
        if (IsUnavailableError(ex) && _ws.Get(dbId) is { } db)
            RequestProbe(db, urgent: true);
    }

    /// <summary>То же по пути файла — для мест, где известен только DbPath.</summary>
    public void ReportFailureByPath(string dbPath, Exception ex)
    {
        if (FindMounted(dbPath) is { } db) ReportFailure(db.DbId, ex);
    }

    /// <summary>
    /// Сетевая SQLite-база ответила BUSY (запрос ждал busy_timeout и упал «database is locked»).
    /// Штатно так бывает, когда чужой писатель держит файл дольше busy_timeout, — редкость.
    /// После обрыва Windows может вернуть ту же ошибку для недоступного файла.
    /// При неудачной пробе объявляем потерю немедленно. При успешной учитываем
    /// частоту конфликтов, чтобы показать предупреждение о занятой базе.
    /// </summary>
    public void ReportBusy(int dbId)
    {
        var db = _ws.Get(dbId);
        if (db is null || !db.IsShared || db.Provider != "sqlite") return;
        RequestProbe(db, urgent: true, fromBusy: true);
    }

    /// <summary>То же по пути файла.</summary>
    public void ReportBusyByPath(string dbPath)
    {
        if (FindMounted(dbPath) is { } db) ReportBusy(db.DbId);
    }

    private DatabaseManager? FindMounted(string dbPath) =>
        _ws.Mounted.FirstOrDefault(m => string.Equals(m.Path, dbPath, StringComparison.OrdinalIgnoreCase));

    /// <summary>Взять под ретраи БД, которую не удалось смонтировать (стартовая очередь или
    /// повторная попытка после потери): монитор периодически пробует путь и, когда файл
    /// вернется, снова ставит базу в очередь. Вызывается из MainWindow (UI-поток — там
    /// безопасен доступ к реестру за записью). <paramref name="reason"/> — для надписи
    /// под именем базы («не удалось открыть», «файл не найден»).</summary>
    public void TrackFailed(DatabaseRefEntity entry, string reason = "не удалось подключиться")
    {
        var now = DateTime.Now;
        // Стартуем сразу с потолка бэкофа: монтирование только что честно упало,
        // частить по мертвому пути смысла нет.
        var wait = BackoffSeconds(2);
        lock (_gate)
        {
            if (_disposed || _lost.ContainsKey(entry.Id)) return;
            _lost[entry.Id] = new LostDb(entry, reason, now, 2, DateTime.UtcNow.AddSeconds(wait));
        }
        _queue.UpdateFailedText(entry.Id, LostStatus(reason, now, RetryPhrase(wait)));
    }

    /// <summary>БД отключили в настройках или она смонтировалась — забыть ее (ретраи и счетчики).</summary>
    public void Forget(int dbId)
    {
        lock (_gate)
        {
            _probing.Remove(dbId);
            _serverResponse.Remove(dbId);
            _lost.Remove(dbId);
            _urgent.Remove(dbId);
            _busyReported.Remove(dbId);
            _failStreak.Remove(dbId);
            _busyHistory.Remove(dbId);
            _busyShown.Remove(dbId);
        }
    }

    /// <summary>Надпись под именем недоступной базы (сайдбар и «Управление базой данных»):
    /// «недоступна (связь потеряна) с 14:05 · повтор через ≈ 1 мин». Одно место сборки —
    /// чтобы сайдбары и настройки никогда не расходились.</summary>
    public static string LostStatus(string reason, DateTime lostAt, string? phase = null) =>
        $"недоступна ({reason}) с {lostAt:HH:mm}" + (phase is null ? "" : $" · {phase}");

    private static string RetryPhrase(int seconds) =>
        seconds < 50 ? $"повтор через {seconds} с"
                     : $"повтор через ≈ {Math.Ceiling(seconds / 60.0):0} мин";

    /// <summary>«База недоступна/повреждена». SQLite: IOERR(10), CORRUPT(11), CANTOPEN(14),
    /// NOTADB(26), READONLY_DBMOVED (открытый файл сменил путь) и файловые исключения ОС.
    /// PostgreSQL: обрыв соединения (класс 08*),
    /// сервер гасится/недоступен (57P01–57P03), базы нет (3D000), отказ аутентификации (28*),
    /// переполнение max_connections (53300 — сервер насыщен, лечится тем же backoff-ремонтом) —
    /// плюс сетевые SocketException/TimeoutException и транзиентные ошибки Npgsql.
    /// Через этот фильтр DbErrors и монитор работают для обоих провайдеров.</summary>
    public static bool IsUnavailableError(Exception ex) =>
        ex is IOException or FileNotFoundException or DirectoryNotFoundException
          or System.Net.Sockets.SocketException or TimeoutException
        || (ex is SqliteException se && (se.SqliteErrorCode is 10 or 11 or 14 or 26
            || se.SqliteExtendedErrorCode == SQLitePCL.raw.SQLITE_READONLY_DBMOVED))
        || (ex is PostgresException pe &&
            (pe.SqlState.StartsWith("08", StringComparison.Ordinal)
             || pe.SqlState.StartsWith("28", StringComparison.Ordinal)
             || pe.SqlState is "57P01" or "57P02" or "57P03" or "3D000" or "53300"))
        || (ex is NpgsqlException { InnerException: null } ne && ne.IsTransient)
        || (ex.InnerException is not null && IsUnavailableError(ex.InnerException));

    /// <summary>«Файл базы поврежден»: SQLite CORRUPT(11) / NOTADB(26) — подмножество
    /// <see cref="IsUnavailableError"/>, но в журнале зовется своим именем: это не сеть и не
    /// занятость, а сами данные, и лечится проверкой целостности или резервной копией.</summary>
    public static bool IsCorruptionError(Exception ex) =>
        (ex is SqliteException se && se.SqliteErrorCode is 11 or 26)
        || (ex.InnerException is not null && IsCorruptionError(ex.InnerException));

    /// <summary>«Занято, не потеря»: SQLite BUSY(5)/LOCKED(6) — файл держит другой писатель;
    /// PostgreSQL 40001 (serialization), 40P01 (deadlock), 55P03 (lock timeout) — штатная
    /// конкуренция транзакций, повтор действия обычно проходит.</summary>
    public static bool IsBusyError(Exception ex) =>
        (ex is SqliteException se && se.SqliteErrorCode is 5 or 6)
        || (ex is PostgresException pe && pe.SqlState is "40001" or "40P01" or "55P03")
        || (ex.InnerException is not null && IsBusyError(ex.InnerException));

    // ── Основной цикл ───────────────────────────────────────────────────────────

    // Повторная проба после свежего подключения с тем же номером файла ничего не добавляет.
    // Старый дескриптор поллера сюда не попадает. Сигналы ошибок проверяются без пропусков.
    private void NoteVerifiedFile(string path, int baseId)
    {
        if (FindMounted(path) is not { IsShared: true } db || db.Constructor.MountedBaseId != baseId ||
            !string.Equals(db.Path, path, StringComparison.Ordinal)) return;
        lock (_gate)
            if (!_disposed && _ws.Get(db.DbId) == db) _serverResponse[db.DbId] = Environment.TickCount64;
    }

    // Успешный запрос к журналу PostgreSQL уже проверил связь с сервером.
    // Для файлов SQLite даже успешное чтение старого дескриптора не заменяет свежую пробу.
    internal void NoteServerResponse(DatabaseManager db)
    {
        lock (_gate)
        {
            if (!_disposed && db.Provider == "postgres" && _ws.Get(db.DbId) == db)
                _serverResponse[db.DbId] = Environment.TickCount64;
        }
    }

    // Внеплановый сигнал об одной базе не должен создавать по запросу ко всем остальным.
    // Одновременные сигналы объединяются с уже идущей проверкой.
    // Возвращает true, если проверка действительно отправлена в фон.
    internal bool RequestProbe(DatabaseManager db, bool urgent, bool fromBusy = false)
    {
        var id = db.DbId;
        if (id == _ws.Default.DbId) return false;
        lock (_gate)
        {
            if (_disposed || _lost.ContainsKey(id) || _ws.Get(id) != db) return false;
            if (urgent) _urgent.Add(id);
            if (fromBusy) _busyReported.Add(id);
            if (_probing.ContainsKey(id)) return false;
            if (_serverResponse.Remove(id, out var seen) && !_urgent.Contains(id) && !_busyShown.Contains(id)
                && Environment.TickCount64 - seen < ProbeWaitMs)
            {
                _failStreak.Remove(id);
                return false;
            }
            _probing[id] = db;
        }
        _ = Task.Run(() => ProbeMounted(db));
        return true;
    }

    private void Tick()
    {
        // 1. Пробы смонтированных недефолтных БД (дефолтная — локальная база программы,
        //    ее отказ — фатальный сценарий сплэша, не наш).
        foreach (var db in _ws.Mounted) RequestProbe(db, urgent: false);

        _ = RetryDueAsync(DateTime.UtcNow);
    }

    internal Task RetryDueAsync(DateTime now)
    {
        List<Task>? pending = null;
        lock (_gate)
        {
            if (_disposed || _lost.Count == 0) return Task.CompletedTask;
            foreach (var (id, lost) in _lost.ToArray())
            {
                // Окно могло еще не обработать DatabaseLost. В этот момент Enqueue
                // пропустит уже смонтированную базу и повтор будет потерян.
                if (lost.NextTry == DateTime.MaxValue || lost.NextTry > now || _ws.Get(id) is not null) continue;
                var checking = lost with { NextTry = DateTime.MaxValue };
                _lost[id] = checking;
                (pending ??= []).Add(Task.Run(() => RetryAsync(id, checking)));
            }
        }
        return pending is null ? Task.CompletedTask : Task.WhenAll(pending);
    }

    private async Task RetryAsync(int id, LostDb lost)
    {
        using var measure = Core.BackgroundMetrics.Reconnect.Measure();
        _queue.UpdateFailedText(id, LostStatus(lost.Reason, lost.LostAt, "проверяю…"));
        ProbeOutcome outcome;
        try { outcome = await ProbeAsync(ProbeTarget(lost.Entry), TimeSpan.FromMilliseconds(ProbeWaitMs), lost.ExpectedBaseId); }
        catch (Exception ex)
        {
            Log.Warning(ex, "Ошибка повторной проверки базы «{Name:l}»", lost.Entry.Name);
            outcome = ProbeOutcome.Unreadable;
        }
        lock (_gate)
        {
            if (!ReferenceEquals(_lost.GetValueOrDefault(id), lost)) return;
            if (outcome == ProbeOutcome.Ok)
            {
                _lost.Remove(id);
                Log.Information("База «{Name:l}» снова доступна через {Down:l} (попытка {Attempt})",
                                lost.Entry.Name, Diag.Duration(DateTime.Now - lost.LostAt), lost.Attempt + 1);
                _queue.Enqueue(lost.Entry);
                return;
            }
            var attempt = lost.Attempt + 1;
            var wait = BackoffSeconds(attempt);
            var reason = outcome switch
            {
                ProbeOutcome.Replaced => "по этому пути другая база",
                ProbeOutcome.Missing => "файл не найден",
                _ => lost.Reason,
            };
            _lost[id] = lost with { Reason = reason, Attempt = attempt, NextTry = DateTime.UtcNow.AddSeconds(wait) };
            _queue.UpdateFailedText(id, LostStatus(reason, lost.LostAt, RetryPhrase(wait)));
        }
    }

    private async Task ProbeMounted(DatabaseManager db)
    {
        using var measure = Core.BackgroundMetrics.Health.Measure();
        var (dbId, name, path) = (db.DbId, db.Name, db.Path);
        try
        {
            var outcome = await ProbeAsync(path, TimeSpan.FromMilliseconds(db.IsShared ? ProbeWaitMs : LocalProbeWaitMs),
                                           db.Constructor.MountedBaseId);
            var ok = outcome == ProbeOutcome.Ok;
            var gone = outcome == ProbeOutcome.Missing;
            bool fromBusy;
            lock (_gate)
            {
                if (_probing.GetValueOrDefault(dbId) != db || _ws.Get(dbId) != db || _lost.ContainsKey(dbId)) return;
                var urgent = _urgent.Remove(dbId);
                fromBusy = _busyReported.Remove(dbId);
                if (ok) _failStreak.Remove(dbId);
                else
                {
                    var streak = _failStreak.GetValueOrDefault(dbId) + 1;
                    _failStreak[dbId] = streak;
                    // Файл исчез — теряем сразу; иначе (таймаут/ошибка чтения) ждем подтверждения,
                    // кроме случая urgent: рабочий код уже словил CANTOPEN/IOERR/BUSY — не тянем.
                    if (!gone && outcome != ProbeOutcome.Replaced && !urgent && streak < FailsToDeclare) return;
                }
            }

            if (ok)
            {
                if (fromBusy) NoteBusy(dbId, name, path);
                else ClearBusyIfQuiet(dbId, name);
                return;
            }

            await DeclareLostAsync(db,
                PgConnectionInfo.IsPostgresConnectionString(path) ? "сервер недоступен"
                : outcome == ProbeOutcome.Replaced                 ? "по этому пути другая база"
                : gone                                            ? "файл не найден"
                                                                  : "связь потеряна");
        }
        finally
        {
            lock (_gate)
                if (_probing.GetValueOrDefault(dbId) == db)
                {
                    _probing.Remove(dbId);
                    if (_urgent.Contains(dbId)) RequestProbe(db, urgent: true);
                }
        }
    }

    // Серию из пяти случаев BUSY за десять минут показываем в окне.
    // Отдельные случаи пишем в журнал не чаще раза в минуту.
    private void NoteBusy(int dbId, string name, string path)
    {
        int count;
        bool escalate;
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            if (!_busyHistory.TryGetValue(dbId, out var q)) _busyHistory[dbId] = q = new Queue<DateTime>();
            q.Enqueue(now);
            while (q.Count > 0 && now - q.Peek() > BusyWindow) q.Dequeue();
            count    = q.Count;
            escalate = count >= BusyToEscalate && _busyShown.Add(dbId);
        }

        if (escalate)
        {
            Log.Warning("База «{Name:l}» отвечала BUSY {Count} раз за {Window:l} — возможно, файл держит другой процесс или компьютер: {Path:l}. Проверьте открытые файлы на сервере и файлы -wal/-shm рядом с базой",
                        name, count, Diag.Duration(BusyWindow), path);
            DatabaseBusy?.Invoke(dbId, BusyStatus);
        }
        else if (Diag.Throttle("busy-probe:" + path, BusyLogPeriod))
            Log.Information("База «{Name:l}» отвечала BUSY, свежая проба прошла", name);
    }

    // Плановая проба прошла, а BUSY давно не было — занятость прошла, надпись снимаем.
    private void ClearBusyIfQuiet(int dbId, string name)
    {
        lock (_gate)
        {
            if (!_busyShown.Contains(dbId)) return;
            if (_busyHistory.TryGetValue(dbId, out var q) && q.Count > 0
                && DateTime.UtcNow - q.Last() < BusyClearAfter) return;
            _busyShown.Remove(dbId);
            _busyHistory.Remove(dbId);
        }
        Log.Information("База «{Name:l}»: занятость файла прошла — надпись снята", name);
        DatabaseBusy?.Invoke(dbId, null);
    }

    // Потеря базы — и сразу проверка ее соседей по серверу: их пробуем параллельно, упавшие
    // объявляем той же пачкой (MainWindow размонтирует все и один раз пересоберет сайдбары).
    private async Task DeclareLostAsync(DatabaseManager db, string reason)
    {
        var lost = new List<(DatabaseManager Db, string Reason)> { (db, reason) };
        var root = db.Provider == "sqlite" ? NetworkPath.ServerRoot(db.Path) : null;
        if (root is not null)
        {
            var siblings = _ws.Mounted.Where(m => m != db && m != _ws.Default && m.Provider == "sqlite"
                && string.Equals(NetworkPath.ServerRoot(m.Path), root, StringComparison.OrdinalIgnoreCase)).ToList();
            lock (_gate) siblings.RemoveAll(m => _lost.ContainsKey(m.DbId));
            var probes = siblings.Select(async m => (m, await ProbeAsync(m.Path, TimeSpan.FromMilliseconds(ProbeWaitMs),
                                                                         m.Constructor.MountedBaseId)));
            foreach (var (other, outcome) in await Task.WhenAll(probes))
            {
                if (outcome != ProbeOutcome.Ok)
                    lost.Add((other, outcome == ProbeOutcome.Missing ? "файл не найден"
                        : outcome == ProbeOutcome.Replaced ? "по этому пути другая база" : "связь потеряна"));
            }
        }

        List<(int Id, string Reason)> notify = [];
        lock (_gate)
        {
            if (_probing.GetValueOrDefault(db.DbId) != db) return;
            foreach (var (manager, cause) in lost)
            {
                var id = manager.DbId;
                if (_lost.ContainsKey(id) || _ws.Get(id) != manager) continue;
                _failStreak.Remove(id);
                _busyReported.Remove(id);
                var entry = new DatabaseRefEntity
                {
                    Id = id, Name = manager.Name, Path = manager.Path, Provider = manager.Provider,
                };
                _lost[id] = new LostDb(entry, cause, DateTime.Now, 0, DateTime.UtcNow.AddSeconds(BackoffSeconds(0)),
                    manager.Constructor.MountedBaseId);
                Log.Warning("База «{Name:l}» потеряна ({Reason:l}): {Where:l}", manager.Name, cause, manager.Context.DisplayPath);
                notify.Add((id, cause));
            }
        }
        foreach (var (id, cause) in notify) DatabaseLost?.Invoke(id, cause);
    }

    private static int BackoffSeconds(int attempt) => attempt switch
    {
        0 => 5,
        1 => 15,
        _ => 60,
    };

    // Цель пробы для записи реестра/синтетической записи ретраев: у PG-записи реестра
    // Path — отображаемая строка без пароля, подключаться надо по собранной из Pg*-полей;
    // у синтетической записи монитора Path — уже готовая строка подключения.
    private static string ProbeTarget(DatabaseRefEntity entry) =>
        entry.IsPostgres ? entry.ToPgInfo()?.ToConnectionString() ?? entry.Path : entry.Path;

    /// <summary>Исход пробы пути: читается / файла нет / файл есть, но не читается / не ответила
    /// за отведенное время (зависшая сетевая папка — поток пробы остается стоять в ядре).</summary>
    public enum ProbeOutcome { Ok, Missing, Unreadable, Timeout, Replaced }

    /// <summary>Проба пути с пределом ожидания — для очереди монтирования: на зависшей папке
    /// монтирование не начинается вовсе, а не виснет в первом же обращении к файлу.</summary>
    public static ProbeOutcome Probe(string path, TimeSpan wait) =>
        ProbeAsync(path, wait).GetAwaiter().GetResult();

    public static async Task<ProbeOutcome> ProbeAsync(string path, TimeSpan wait, int expectedBaseId = 0)
    {
        try
        {
            var (ok, exists, actual) = await StartProbe(path).WaitAsync(wait).ConfigureAwait(false);
            if (ok && expectedBaseId > 0 && actual.HasValue && actual != expectedBaseId) return ProbeOutcome.Replaced;
            return ok ? ProbeOutcome.Ok : exists ? ProbeOutcome.Unreadable : ProbeOutcome.Missing;
        }
        catch (TimeoutException) { return ProbeOutcome.Timeout; }
    }

    /// <summary>Подмена пробы для стендов и тестов: вернула значение — оно и есть результат
    /// пробы пути, null — обычная проба. Настоящую пропажу сетевой папки в тесте не
    /// устроить (открытый SQLite-файл на Windows не удалить и не переименовать).</summary>
    public static Func<string, (bool Ok, bool FileExists)?>? ProbeOverride;

    // Проба сетевого файла идет на своей нити. На зависшей сетевой папке
    // проба стоит в ядре минутами — пул терял бы рабочий поток на каждую такую попытку. И
    // наоборот: когда пул занят (старт с десятком баз, экспорт, параллельный прогон тестов),
    // задача из пула ждала бы свободного потока дольше самого предела ожидания, и здоровая
    // папка выглядела бы «не отвечает» — так и падал тест очереди монтирования на раннерах CI.
    // Снаружи это обычная Task: Wait с пределом, Result, IsCompletedSuccessfully.
    // Пока системный вызов не завершен, все наблюдатели пути используют одну пробу.
    private static readonly Dictionary<string, Task<(bool Ok, bool FileExists, int? BaseId)>> Probes = [];
    private sealed class ServerProbes
    {
        public readonly SemaphoreSlim Slots = new(4);
        public int Users;
    }
    private static readonly Dictionary<string, ServerProbes> Servers = [];

    private static Task<(bool Ok, bool FileExists, int? BaseId)> StartProbe(string path)
    {
        var key = path;
        if (!PgConnectionInfo.IsPostgresConnectionString(path))
        {
            try { key = Path.GetFullPath(path); }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { }
            if (OperatingSystem.IsWindows()) key = key.ToUpperInvariant();
        }
        var tcs = new TaskCompletionSource<(bool Ok, bool FileExists, int? BaseId)>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (Probes)
        {
            if (Probes.TryGetValue(key, out var current)) return current;
            Probes.Add(key, tcs.Task);
        }
        // Определение тома само может ждать ответа системы. Время ожидания пробы
        // начинается раньше, а для уже известной операции поток снова не выделяется.
        _ = Task.Run(() => RunProbeAsync(path, key, tcs));
        return tcs.Task;
    }

    private static async Task RunProbeAsync(string path, string key,
        TaskCompletionSource<(bool Ok, bool FileExists, int? BaseId)> result)
    {
        string? root = null;
        ServerProbes? server = null;
        void Complete((bool Ok, bool FileExists, int? BaseId) value)
        {
            server?.Slots.Release();
            lock (Probes)
            {
                if (server is not null && --server.Users == 0) Servers.Remove(root!);
                Probes.Remove(key);
            }
            result.SetResult(value);
        }
        try
        {
            var postgres = PgConnectionInfo.IsPostgresConnectionString(path);
            root = postgres ? null : NetworkPath.ServerRoot(path);
            if (root is null && ProbeOverride is null)
            {
                // Сюда уже пришли из Task.Run. Для локального файла второй поток не нужен.
                // Серверная проба освобождает рабочий поток на время ожидания сети.
                if (!postgres) Complete(ProbePathDetailed(path));
                else Complete(await ProbeServerAsync(path).ConfigureAwait(false));
                return;
            }
            if (root is not null)
            {
                lock (Probes)
                {
                    if (!Servers.TryGetValue(root, out server)) Servers[root] = server = new ServerProbes();
                    server.Users++;
                }
                await server.Slots.WaitAsync().ConfigureAwait(false);
            }
            new Thread(() =>
            {
                (bool Ok, bool FileExists, int? BaseId) value;
                try { value = ProbePathDetailed(path); }
                catch { value = (false, true, null); }
                Complete(value);
            }) { IsBackground = true, Name = "db-probe" }.Start();
        }
        catch { Complete((false, true, null)); }
    }

    private static async Task<(bool Ok, bool FileExists, int? BaseId)> ProbeServerAsync(string path)
    {
        using var limit = new CancellationTokenSource(ProbeWaitMs);
        await using var pg = new NpgsqlConnection(path);
        await pg.OpenAsync(limit.Token).ConfigureAwait(false);
        await using var ping = pg.CreateCommand();
        ping.CommandText = "SELECT 1;";
        await ping.ExecuteScalarAsync(limit.Token).ConfigureAwait(false);
        return (true, true, null);
    }

    // Проба: File.Exists ОБЯЗАТЕЛЕН отдельно от открытия — на POSIX удаленный файл
    // продолжает «работать» через уже открытый хендл долгоживущего контекста, записи
    // молча уходят в отвязанный inode. Проверяем заголовок БД через одноразовое подключение.
    // Для PostgreSQL (path — строка подключения) проба сервера: короткое подключение
    // (Timeout=5 уже в строке) + SELECT 1; понятия «файл исчез» у сервера нет.
    private static (bool Ok, bool FileExists, int? BaseId) ProbePathDetailed(string path)
    {
        if (ProbeOverride?.Invoke(path) is { } forced) return (forced.Ok, forced.FileExists, null);

        if (PgConnectionInfo.IsPostgresConnectionString(path))
        {
            try
            {
                using var pg = new NpgsqlConnection(path);
                pg.Open();
                using var ping = pg.CreateCommand();
                ping.CommandText = "SELECT 1;";
                ping.ExecuteScalar();
                return (true, true, null);
            }
            catch
            {
                return (false, true, null);
            }
        }

        try
        {
            if (!File.Exists(path)) return (false, false, null);
            using var conn = SqliteGate.NewConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1,
            }.ToString());
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='db_meta'";
            if (cmd.ExecuteScalar() is null) return (true, true, 0);
            cmd.CommandText = "SELECT Value FROM db_meta WHERE Key='relation.base'";
            return (true, true, int.TryParse(cmd.ExecuteScalar() as string, NumberStyles.None,
                CultureInfo.InvariantCulture, out var id) && RelationDbResolver.IsLinkId(id) ? id : 0);
        }
        catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == 776)
        {
            // SQLITE_READONLY_ROLLBACK. После обрыва остался журнал незавершенной
            // транзакции. Проба только для чтения его не трогает. Даем штатному
            // открытию без CREATE выполнить откат SQLite и сверить номер базы.
            return (true, true, null);
        }
        catch (Exception ex) when (IsBusyError(ex))
        {
            // Чужой эксклюзивный писатель не означает исчезновения файла.
            return (true, true, null);
        }
        catch
        {
            // Файл есть, но не читается (сеть отвалилась на открытом хендле, повреждение).
            return (false, File.Exists(path), null);
        }
    }
}
