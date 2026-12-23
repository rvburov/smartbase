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
/// последнего виденного Id, отбрасываем свои правки (UserKey) и отдаем остальным
/// подписчику: MainWindow обновляет сайдбары/таблицу/календарь.
///
/// События поднимаются ИЗ ФОНОВОГО ПОТОКА — подписчик маршалит в UI сам.
/// </summary>
public sealed class ChangePoller : IDisposable
{
    /// <summary>Чужая правка: действие + тип объекта (для выбора, что обновлять в UI).</summary>
    public sealed record RemoteChange(string Action, string TargetType, string? CollectionName);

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
        public long   LastLogId   = -1;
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
        _timer  = new Timer(_ => Tick(), null, Timeout.Infinite, Timeout.Infinite);
        Utils.ConstructorSettings.Changed += ApplyPeriod;
    }

    public void Start()
    {
        _started = true;
        ApplyPeriod();
    }

    /// <summary>Один тик вручную (стенды и тесты — без ожидания таймера).</summary>
    public void PollNow() => Task.WhenAll(Tick()).GetAwaiter().GetResult();

    /// <summary>Окно активно/в фоне: в фоне частота проверки снижается.</summary>
    public void SetForeground(bool fg)
    {
        _foreground = fg;
        ApplyPeriod();
    }

    // Пересадить таймер на период текущего режима. До Start ничего не делаем: поллер еще не
    // работает, и заводить его раньше времени (например по смене настройки) нельзя.
    private void ApplyPeriod()
    {
        if (!_started) return;
        var period = _foreground ? ForegroundMs : BackgroundMs;
        try { _timer.Change(period, period); }
        catch (ObjectDisposedException) { /* окно уже закрылось — таймера нет */ }
    }

    public void Dispose()
    {
        Utils.ConstructorSettings.Changed -= ApplyPeriod;
        _timer.Dispose();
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
            PollOne(w);
            if (w.IsPostgres) _health.NoteServerResponse(w.Db);
            w.BusyStreak = 0;
            w.FailLogged = false;
        }
        catch (Exception ex) when (DbHealthMonitor.IsBusyError(ex))
        {
            if (w.LastLogId < 0 || ++w.BusyStreak >= BusyStreakToReopen)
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
        var upper = ReadLong(w.Conn!, MaxLogIdSql(w.IsPostgres));
        if (w.LastLogId < 0)
        {
            w.LastLogId = upper;
            w.DataVersion = version;
            return;
        }

        // Не подтверждаем версию до конца журнала. За один тик публикуем до четырех
        // порций, остальное придет в следующий тик даже без новых коммитов.
        for (var page = 0; page < 4 && w.LastLogId < upper && Current(w); page++)
        {
            var changes = new List<RemoteChange>();
            var last = w.LastLogId;
            using (var cmd = w.Conn!.CreateCommand())
            {
                cmd.CommandText = "SELECT Id, UserKey, Action, TargetType, CollectionName FROM change_log " +
                                  "WHERE Id > @last AND Id <= @upper ORDER BY Id LIMIT 500;";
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
                    last = reader.GetInt64(0);
                    if (string.Equals(reader.GetString(1), CurrentUser.Key, StringComparison.OrdinalIgnoreCase)) continue;
                    changes.Add(new RemoteChange(reader.GetString(2), reader.GetString(3),
                                                 reader.IsDBNull(4) ? null : reader.GetString(4)));
                }
            }
            if (!Current(w)) return;
            // Чужая правка свойств — список свойств-связей базы в памяти окна устарел.
            if (changes.Any(c => c.TargetType is "field" or "collection"))
                Repositories.ConstructorRepository.ForgetRelationCatalog(w.Db.Constructor.DbPath);
            if (changes.Count > 0) RemoteChanges?.Invoke(w.Db.DbId, changes);
            // Очистка журнала могла удалить все оставшиеся строки.
            w.LastLogId = last == w.LastLogId ? upper : last;
        }
        if (w.LastLogId >= upper) w.DataVersion = version;
    }

    // Постоянное соединение наблюдения. SQLite: read-only, мимо пула (пул общий с рабочими
    // контекстами, а этому соединению важно жить долго — data_version считается относительно
    // него) и с коротким busy_timeout: без него PRAGMA data_version падала BUSY на каждом
    // чужом коммите, и наблюдение сбрасывалось вместе с курсором.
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

    private static string MaxLogIdSql(bool postgres) =>
        postgres ? "SELECT COALESCE(MAX(id), 0) FROM change_log;"
                 : "SELECT COALESCE(MAX(\"Id\"), 0) FROM \"change_log\";";

    private static long ReadLong(DbConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }
}
