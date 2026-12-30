using System.Data.Common;
using Microsoft.Data.Sqlite;
using Npgsql;
using Serilog;
using SmartBase.Utils;

namespace SmartBase.Database;

/// <summary>
/// Фоновая проверка чужих изменений в смонтированных БД (~каждые 3 с): несколько
/// пользователей могут работать с одним файлом (сетевая папка) или несколько копий
/// приложения — с одним локальным файлом. Дешевый детектор — <c>PRAGMA data_version</c>:
/// меняется, когда БД изменил ДРУГОЙ коннект (в т.ч. другой процесс), но только
/// относительно СВОЕГО соединения — поэтому на каждую БД держится одно постоянное
/// read-only подключение (свежее подключение на каждый тик ничего не увидит). Версия
/// не изменилась — тик стоит микросекунды. Изменилась — читаем хвост change_log после
/// последнего виденного Id, отбрасываем свои правки (процесс и пользователь) и отдаем остальные
/// подписчику: MainWindow обновляет сайдбары/таблицу/календарь.
///
/// События поднимаются ИЗ ФОНОВОГО ПОТОКА — подписчик маршалит в UI сам.
/// </summary>
public sealed class ChangePoller : IDisposable
{
    /// <summary>Чужая правка: действие + тип объекта (для выбора, что обновлять в UI).</summary>
    public sealed record RemoteChange(string Action, string TargetType, string? CollectionName)
    {
        internal ChangeScope? Scope { get; init; }
    }

    /// <summary>Чужие изменения в БД (dbId, строки журнала новее последнего виденного).</summary>
    public event Action<int, IReadOnlyList<RemoteChange>>? RemoteChanges;

    private readonly Workspace       _ws;
    private readonly DbHealthMonitor _health;
    private readonly Timer           _timer;
    private readonly object _gate = new();
    private bool _disposed;

    // Период опроса задает настройка «Проверка чужих изменений» (стандарт — прежние 3 с при
    // активном окне и 15 с в фоне). Свойства, а не константы: настройку меняют на ходу, и
    // таймер пересаживается на новый период сразу (см. ApplyPeriod).
    private static int ForegroundMs => Utils.ConstructorSettings.PollSeconds * 1000;
    private static int BackgroundMs => Utils.ConstructorSettings.BackgroundPollSeconds * 1000;

    // Активно ли окно — запоминаем, чтобы при смене настройки пересчитать ИМЕННО текущий
    // период: иначе смена настройки на свернутом окне вернула бы его в активный режим.
    private bool _foreground = true;
    private bool _started;

    // Наблюдение за одной БД: постоянное соединение + последняя версия + курсор журнала.
    // Для PostgreSQL (Path — строка подключения) data_version не существует; дешевый
    // детектор — MAX(id) журнала обратным сканом PK (микросекунды на тик).
    private sealed class Watch(DatabaseManager db)
    {
        public readonly DatabaseManager Db = db;
        public string Path => Db.Path;
        public bool IsPostgres => Db.Provider == "postgres";
        public DbConnection? Conn;
        public bool Busy;
        public bool FailLogged;
        public long   DataVersion = -1;
        public long   LastLogId   = db.LogAtMount.Id;
        public string LastStamp   = db.LogAtMount.Stamp;
        public string Unlogged    = db.LogAtMount.Unlogged;
        public long   MountFence  = db.LogAtMount.Fence;
        public readonly List<(long Lower, long Upper, long Fence)> Gaps = [];
        public int    BusyStreak;   // подряд BUSY на этом соединении (см. Tick)
    }

    // BUSY подряд, после которых постоянное соединение переоткрывается: мертвый хендл сетевого
    // файла после перезагрузки сервера сам не оживет, а чужой коммит столько не держится.
    private const int BusyStreakToReopen = 3;
    private readonly Dictionary<int, Watch> _watch = [];
    public ChangePoller(Workspace ws, DbHealthMonitor health)
    {
        _ws     = ws;
        _health = health;
        _timer  = new Timer(_ => OnTimer(), null, Timeout.Infinite, Timeout.Infinite);
        Utils.ConstructorSettings.Changed += ApplyPeriod;
    }

    // Считаем срок от последней проверки. При частой смене окна или
    // настроек перенос "еще на период с этого момента" оставлял клиента
    // без чужих правок на неограниченное время.
    private long _lastTick;
    private int _period;
    private bool _timerClosed;

    public void Start()
    {
        lock (_timer)
        {
            if (_started || _timerClosed) return;
            _started = true;
            _lastTick = Environment.TickCount64;
            Reschedule();
        }
    }

    /// <summary>Один тик вручную (стенды и тесты — без ожидания таймера).</summary>
    public void PollNow() => Task.WhenAll(Tick()).GetAwaiter().GetResult();

    /// <summary>Окно активно/в фоне: в фоне частота проверки снижается.</summary>
    public void SetForeground(bool fg)
    {
        lock (_timer)
        {
            _foreground = fg;
            Reschedule();
        }
    }

    private void ApplyPeriod()
    {
        lock (_timer) Reschedule();
    }

    private void Reschedule()
    {
        if (!_started || _timerClosed) return;
        var period = _foreground ? ForegroundMs : BackgroundMs;
        if (_period == period) return;
        _period = period;
        var elapsed = Environment.TickCount64 - _lastTick;
        _timer.Change(Math.Max(0L, period - elapsed), Timeout.Infinite);
    }

    private void OnTimer()
    {
        lock (_timer)
        {
            if (_timerClosed) return;
            var now = Environment.TickCount64;
            // После смены периода в пуле может остаться старый вызов.
            var remaining = _period - (now - _lastTick);
            if (remaining > 0)
            {
                _timer.Change(remaining, Timeout.Infinite);
                return;
            }
            _lastTick = now;
            _timer.Change(_period, Timeout.Infinite);
        }
        Tick();
    }

    public void Dispose()
    {
        Utils.ConstructorSettings.Changed -= ApplyPeriod;
        lock (_timer)
        {
            _timerClosed = true;
            _timer.Dispose();
        }
        lock (_gate)
        {
            _disposed = true;
            foreach (var w in _watch.Values)
                if (!w.Busy) _ = Task.Run(() => Close(w));
            _watch.Clear();
        }
    }

    private static void Close(Watch w)
    {
        var conn = w.Conn;
        w.Conn = null;
        try { conn?.Dispose(); } catch { /* подключение уже могло оборваться */ }
    }

    // У каждой базы свой читатель. Зависшее открытие, чтение или закрытие одного файла
    // не мешает следующему тику проверить остальные базы.
    private List<Task> Tick()
    {
        List<Task> jobs = [];
        lock (_gate)
        {
            if (_disposed) return jobs;
            var mounted = _ws.Mounted.ToDictionary(m => m.DbId);
            foreach (var (id, w) in _watch.ToArray())
            {
                if (mounted.GetValueOrDefault(id) == w.Db) continue;
                _watch.Remove(id);
                if (!w.Busy) _ = Task.Run(() => Close(w));
            }
            foreach (var (id, db) in mounted)
            {
                if (!_watch.TryGetValue(id, out var w)) _watch[id] = w = new Watch(db);
                if (w.Busy) continue;
                w.Busy = true;
                jobs.Add(Task.Run(() => Poll(w)));
            }
        }
        return jobs;
    }

    private bool Current(Watch w)
    {
        lock (_gate) return !_disposed && _watch.GetValueOrDefault(w.Db.DbId) == w && _ws.Get(w.Db.DbId) == w.Db;
    }

    private void Poll(Watch w)
    {
        try
        {
            if (!Current(w)) return;
            using var measure = Core.BackgroundMetrics.Poll.Measure();
            PollOne(w);
            if (w.IsPostgres) _health.NoteServerResponse(w.Db);
            w.BusyStreak = 0;
            w.FailLogged = false;
        }
        catch (Exception ex) when (DbHealthMonitor.IsBusyError(ex))
        {
            if (w.DataVersion < 0 || ++w.BusyStreak >= BusyStreakToReopen)
            {
                Close(w);
                w.BusyStreak = 0;
                Log.Warning("Поллер чужих правок: база «{Name:l}» занята — соединение будет переоткрыто", w.Db.Name);
            }
            if (Current(w)) _health.ReportBusy(w.Db.DbId);
        }
        catch (Exception ex)
        {
            if (Current(w))
            {
                if (!w.FailLogged)
                    Log.Warning(ex, "Поллер чужих правок: наблюдение за базой «{Name:l}» прервано", w.Db.Name);
                w.FailLogged = true;
                _health.ReportFailure(w.Db.DbId, ex);
            }
            Close(w);
        }
        finally
        {
            bool retiring;
            lock (_gate)
            {
                w.Busy = false;
                retiring = _watch.GetValueOrDefault(w.Db.DbId) != w;
            }
            if (retiring) Close(w);
        }
    }

    private void PollOne(Watch w)
    {
        if (w.Conn is null)
        {
            OpenWatch(w);
            w.DataVersion = -1;
        }
        var version = w.IsPostgres ? -1 : ReadLong(w.Conn!, "PRAGMA data_version;");
        if (!w.IsPostgres && version == w.DataVersion) return;
        if (!w.IsPostgres && !w.Db.IsShared && w.DataVersion >= 0)
            WalCheckpointer.Changed(w.Path);
        var (upper, stamp, unlogged, _) = ReadPosition(w.Conn!, false);
        void ResetCursor()
        {
            // Очистка журнала не отменяет открытые транзакции.
            if (w.IsPostgres)
            {
                // До общего обновления еще раз проверяем писателей этой базы.
                // Завершившиеся правки оно уже увидит. Ждать старую границу
                // после него нужно только при все еще открытой записи.
                var fence = ReadPosition(w.Conn!, true).Fence;
                w.Gaps.Clear();
                w.MountFence = fence;
            }
            Recover(w);
            w.LastLogId = upper;
            w.LastStamp = stamp;
            w.Unlogged = unlogged;
            w.DataVersion = version;
        }
        var undo = unlogged != w.Unlogged ? ChangeScope.ReadUndo(w.Unlogged, unlogged, upper, stamp) : null;
        var reverting = w.LastLogId > upper && undo?.ReplacesCursor(w.LastLogId, w.LastStamp) == true;
        // После предыдущего возврата в PostgreSQL номер уже выдан, а строки
        // в журнале нет. При еще одной быстрой отмене проверяем этот промежуток
        // до выбора области. Поздние коммиты по-прежнему обрабатываются.
        if (reverting && w.MountFence == 0 && w.Gaps.Count > 0) RevisitGaps(w);
        if (reverting && w.MountFence == 0 && w.Gaps.Count == 0)
        {
            // Известную последнюю правку вернули к исходному значению. Совпали
            // обе границы журнала и прежняя служебная отметка. В остальных
            // случаях уменьшение номера по-прежнему требует восстановления.
            Publish(w, [new RemoteChange("update", "record", null) { Scope = undo }]);
            w.LastLogId = upper;
            w.LastStamp = stamp;
            w.Unlogged = unlogged;
            w.DataVersion = version;
            return;
        }
        if (w.LastLogId > upper || w.LastLogId == upper && w.LastStamp != stamp)
        {
            // У восстановленной копии может оказаться тот же последний номер.
            ResetCursor();
            return;
        }
        if (unlogged != w.Unlogged)
        {
            var field = ChangeScope.ReadFieldChunk(w.Unlogged, unlogged);
            if (field is not null) Publish(w, [new RemoteChange("update", "field", null) { Scope = field }]);
            else if (undo is not null) Publish(w, [new RemoteChange("update", "record", null) { Scope = undo }]);
            else Recover(w);
            w.Unlogged = unlogged;
        }
        if (w.MountFence > 0 || w.Gaps.Count > 0) RevisitGaps(w);

        // Не подтверждаем версию до конца журнала. За один тик публикуем до четырех
        // порций, остальное придет в следующий тик даже без новых коммитов.
        for (var page = 0; page < 4 && w.LastLogId < upper && Current(w); page++)
        {
            var changes = new List<RemoteChange>();
            var gaps = new List<(long, long)>();
            var last = w.LastLogId;
            var lastStamp = w.LastStamp;
            var valid = last == 0;
            using (var cmd = w.Conn!.CreateCommand())
            {
                // Граница могла исчезнуть при чистке журнала, а номер в новой
                // копии может относиться к другой записи. Берем вместе с хвостом
                // одну известную строку. Никаких дополнительных запросов в простое.
                cmd.CommandText = "SELECT Id, UserKey, Action, TargetType, CollectionName, ScopeJson, Ts FROM change_log " +
                                  "WHERE Id >= @last AND Id <= @upper ORDER BY Id LIMIT " +
                                  (last == 0 ? "500;" : "501;");
                foreach (var (name, value) in new[] { ("@last", last), ("@upper", upper) })
                {
                    var p = cmd.CreateParameter();
                    p.ParameterName = name;
                    p.Value = value;
                    cmd.Parameters.Add(p);
                }
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var id = reader.GetInt64(0);
                    lastStamp = reader.GetString(6);
                    if (id == w.LastLogId)
                    {
                        valid = lastStamp == w.LastStamp;
                        if (!valid) break;
                        continue;
                    }
                    if (!valid)
                    {
                        // При наборе текста вместо удаленной строки приходит новая.
                        // Разрешаем только непосредственную замену предыдущей
                        // границы одним событием, без пропущенных номеров.
                        if (id != last + 1 || reader.GetString(2) != "update" || reader.GetString(3) != "record" ||
                            reader.IsDBNull(5) || ChangeScope.Decode(reader.GetString(5))?.ReplacesCursor(
                                w.LastLogId, w.LastStamp) != true) break;
                        valid = true;
                    }
                    if (w.IsPostgres && id - last > 1) gaps.Add((last, id));
                    last = id;
                    if (ReadRemoteChange(reader) is { } change) changes.Add(change);
                }
            }
            if (!Current(w)) return;
            if (!valid || last == w.LastLogId)
            {
                ResetCursor();
                return;
            }
            long fence = 0;
            if (gaps.Count > 0)
            {
                // XID и номера журнала могут выдаваться в противоположном порядке.
                // У самого нового писателя XID бывает равен xmax снимка или больше.
                // Выдаем границу ПОСЛЕ обнаружения пробела, только при его наличии.
                fence = ReadLong(w.Conn!, "SELECT txid_current()");
            }
            Publish(w, changes);
            foreach (var gap in gaps) w.Gaps.Add((gap.Item1, gap.Item2, fence));
            if (w.Gaps.Count > 64) DeferRecovery(w);
            w.LastLogId = last;
            w.LastStamp = lastStamp;
        }
        if (w.LastLogId >= upper) w.DataVersion = version;
    }

    private static RemoteChange? ReadRemoteChange(DbDataReader reader)
    {
        var json = reader.IsDBNull(5) ? null : reader.GetString(5);
        var scope = json == ChangeScope.Unscoped ? null : ChangeScope.Decode(json);
        // Старый клиент не записывает процесс. Пропускать его изменение
        // только из-за совпадения имени пользователя нельзя.
        if ((json == ChangeScope.Unscoped || scope?.Writer == ChangeScope.Session) &&
            string.Equals(reader.GetString(1), CurrentUser.Key, StringComparison.OrdinalIgnoreCase)) return null;
        return new RemoteChange(reader.GetString(2), reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4)) { Scope = scope };
    }

    private void Publish(Watch w, List<RemoteChange> changes)
    {
        if (changes.Count == 0 || !Current(w)) return;
        if (changes.Any(c => c.TargetType is "field" or "collection"))
            Repositories.ConstructorRepository.ForgetRelationCatalog(w.Db.Constructor.DbPath);
        RemoteChanges?.Invoke(w.Db.DbId, changes);
    }

    private void Recover(Watch w)
    {
        if (!Current(w)) return;
        Repositories.ConstructorRepository.ForgetRelationCatalog(w.Db.Constructor.DbPath);
        RemoteChanges?.Invoke(w.Db.DbId, [new("update", "collection", null), new("update", "user", null)]);
    }

    private static void DeferRecovery(Watch w)
    {
        foreach (var gap in w.Gaps) w.MountFence = Math.Max(w.MountFence, gap.Fence);
        w.Gaps.Clear();
    }

    // В PostgreSQL номер выдается до COMMIT. Пока видны не все номера, выдаем
    // уже подтвержденные изменения точечно. Оставшиеся промежутки закрываем
    // после завершения писателей. В отсутствие пропусков запросов здесь нет.
    private void RevisitGaps(Watch w)
    {
        var safe = ReadLong(w.Conn!, "SELECT txid_snapshot_xmin(txid_current_snapshot())");
        // Старый снимок может принадлежать посторонней транзакции. Проверка
        // писателей ОБЯЗАТЕЛЬНО предшествует чтению данных в свежем снимке.
        if ((w.MountFence > safe || w.Gaps.Any(g => g.Fence > safe)) &&
            ReadLong(w.Conn!, "SELECT CASE WHEN " + PgJournalWriter + " THEN 1 ELSE 0 END") == 0)
            safe = long.MaxValue;
        if (w.MountFence > 0 && w.MountFence <= safe)
        {
            Recover(w);
            w.MountFence = 0;
            w.Gaps.RemoveAll(g => g.Fence <= safe);
        }
        if (w.Gaps.Count == 0 || !Current(w)) return;
        var changes = new List<RemoteChange>();
        var seen = new List<long>();
        using (var cmd = w.Conn!.CreateCommand())
        {
            // Поиск только по диапазонам первичного ключа, даже если журнал огромный.
            cmd.CommandText = """
                SELECT e.id, e.userkey, e.action, e.targettype, e.collectionname, e.scopejson
                FROM unnest(@lo, @hi) AS g(lo, hi)
                CROSS JOIN LATERAL (
                    SELECT id, userkey, action, targettype, collectionname, scopejson
                    FROM change_log WHERE id > g.lo AND id < g.hi ORDER BY id LIMIT 501
                ) AS e
                LIMIT 501
                """;
            cmd.Parameters.Add(new NpgsqlParameter("lo", w.Gaps.Select(g => g.Lower).ToArray()));
            cmd.Parameters.Add(new NpgsqlParameter("hi", w.Gaps.Select(g => g.Upper).ToArray()));
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                seen.Add(reader.GetInt64(0));
                if (ReadRemoteChange(reader) is { } change) changes.Add(change);
            }
        }
        if (seen.Count > 500)
        {
            // Всплеск после массовой записи. Не раздуваем очередь интерфейса.
            Recover(w);
            w.Gaps.RemoveAll(g => g.Fence <= safe);
            DeferRecovery(w);
            return;
        }
        if (changes.Any(c => c.Scope is null)) Recover(w);
        else Publish(w, changes);
        w.Gaps.RemoveAll(g => g.Fence <= safe);
        if (seen.Count == 0 || w.Gaps.Count == 0) return;

        // Могла прийти середина диапазона. Обе стороны еще могут быть
        // незавершенными транзакциями. Событие из середины второй раз не отдаем.
        seen.Sort();
        var pending = w.Gaps.ToArray();
        w.Gaps.Clear();
        foreach (var (lower, upper, fence) in pending)
        {
            var last = lower;
            foreach (var id in seen)
            {
                if (id <= last) continue;
                if (id >= upper) break;
                if (id - last > 1) w.Gaps.Add((last, id, fence));
                last = id;
            }
            if (upper - last > 1) w.Gaps.Add((last, upper, fence));
        }
        if (w.Gaps.Count > 64) DeferRecovery(w);
    }

    // SQLite открываем только на чтение и мимо пула. Для data_version
    // нужно одно и то же соединение. Короткий busy_timeout позволяет
    // сохранить его, пока другой процесс фиксирует изменения.
    private static void OpenWatch(Watch w)
    {
        w.Conn = w.IsPostgres
            ? new NpgsqlConnection(w.Path)
            : SqliteGate.NewConnection(new SqliteConnectionStringBuilder
            {
                DataSource = w.Path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2,
            }.ToString());
        w.Conn.Open();
        if (w.IsPostgres) return;
        using var cmd = w.Conn.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout=2000;";
        cmd.ExecuteNonQuery();
        if (w.Db.IsShared && w.Db.Constructor.MountedBaseId is > 0 and var expected)
        {
            cmd.CommandText = $"SELECT Value FROM db_meta WHERE Key = '{Repositories.ConstructorRepository.RelationBaseKey}'";
            if (!int.TryParse(cmd.ExecuteScalar() as string, out var actual) || actual != expected)
                throw new IOException("Журнал изменений принадлежит другой базе.");
        }
    }

    // Один сетевой запрос. Метку и номер берем из одной строки по первичному
    // ключу. Даже у пустого журнала запрос возвращает строку. В SQLite
    // повторно запрашиваем их, только когда изменилась PRAGMA data_version.
    internal readonly record struct Position(long Id, string Stamp, string Unlogged, long Fence);
    private const string Head = "SELECT COALESCE(h.id,0), COALESCE(h.ts,''), COALESCE((SELECT value FROM db_meta " +
        "WHERE key = '" + ChangeScope.UnloggedKey + "'), '')";
    private const string Tail = " FROM (SELECT 1) AS seed LEFT JOIN " +
        "(SELECT id,ts FROM change_log ORDER BY id DESC LIMIT 1) AS h ON TRUE;";
    internal const string PollSql = Head + Tail;

    // При подключении и восстановлении смотрим только реально пишущих в журнал
    // этой базы. Долгая транзакция в соседней базе не требует полного обновления.
    internal const string PgJournalWriter = """
        EXISTS (
            SELECT 1 FROM pg_locks
            WHERE locktype = 'relation' AND relation = 'change_log'::regclass
              AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
              AND granted AND pid IS DISTINCT FROM pg_backend_pid()
              AND mode IN ('RowExclusiveLock', 'ShareRowExclusiveLock', 'ExclusiveLock', 'AccessExclusiveLock')
        )
        """;

    internal static Position ReadPosition(DbConnection connection, bool pgMount)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = pgMount
            ? Head + ", CASE WHEN " + PgJournalWriter + " THEN txid_current() ELSE 0 END" + Tail
            : PollSql;
        using var reader = cmd.ExecuteReader();
        reader.Read();
        return new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), pgMount ? reader.GetInt64(3) : 0);
    }

    private static long ReadLong(DbConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }
}
