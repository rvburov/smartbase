using Serilog;
using SmartBase.Logging;
using SmartBase.Utils;

namespace SmartBase.Database;

/// <summary>
/// Перенос журнала WAL в файл базы после массовой правки — в фоне, после того как правка уже
/// закончилась и видна. Правка к этому моменту надежно лежит в журнале (коммит), перенос только
/// переписывает ее страницы в тело файла. Замер на широкой коллекции (1000 свойств): дубль или
/// удаление столбца на 20 тыс. записей — 0,5 с работы и 0,3 с коммита, а перенос 80 МБ журнала —
/// 3 с; на 100 тыс. — два десятка секунд, которые окно прогресса ждало ни за что.
///
/// Автоперенос SQLite выключен на всех подключениях программы к локальным базам
/// (AppDbContext.ApplyConnectionPragmas): он шел внутри коммита той правки, которой выпало
/// перевалить порог, — после дубля столбца на 100 тыс. записей его сделала мелкая правка
/// интерфейса, 17 с на UI-потоке. Журнал переносится только здесь: после массовых правок —
/// закрытие их контекста зовет <see cref="Schedule"/>, — и по размеру журнала у открытых баз
/// (<see cref="Watch"/>, проверка раз в секунду, порог — <see cref="AppDbContext.WalSizeLimitBytes"/>).
/// Перенос идет PASSIVE — не ждет читателей и не мешает писателям — и повторяется, пока журнал не
/// перенесен целиком. Соединение переноса — вне пула: закрытие базы (<see cref="Unwatch"/>) не
/// оставляет ее файл открытым.
/// PostgreSQL и сетевые пути (журнал DELETE) — без переноса.
/// </summary>
public static class WalCheckpointer
{
    private sealed record Stamp(long Size, DateTime Written);

    // Один объект на открытый файл или на еще не завершенную команду. Состояние
    // меняем под короткой блокировкой, все обращения к диску остаются за ней.
    private sealed class Journal
    {
        public int Watchers;
        public bool Watched => Watchers > 0;
        public bool Again;
        public long NotBefore;
        public Stamp? Transferred;
        public long Revision;
        public CancellationTokenSource? Run;
    }

    private static readonly Dictionary<string, Journal> Journals = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private static Timer? _timer;
    private static int _checking;

    public static bool Busy { get { lock (Journals) return Journals.Values.Any(j => j.Run is not null); } }

    private static Journal Get(string path) =>
        Journals.TryGetValue(path, out var current) ? current : Journals[path] = new();

    public static void Watch(string dbPath)
    {
        if (PgConnectionInfo.IsPostgresConnectionString(dbPath) || NetworkPath.IsNetwork(dbPath)) return;
        lock (Journals)
        {
            Get(dbPath).Watchers++;
            _timer ??= new Timer(_ => Tick(), null, 1000, 1000);
        }
    }

    // Файл мог измениться без изменения длины и времени в каталоге. На уже
    // открытом соединении поллер замечает это по PRAGMA data_version.
    internal static void Changed(string dbPath)
    {
        lock (Journals)
            if (Journals.TryGetValue(dbPath, out var state))
            {
                state.Transferred = null;
                state.Revision++;
            }
    }

    // Команда в очереди и пауза между попытками еще не держат файл, их можно
    // снять. Сам checkpoint не прерываем. Дожидаемся закрытия его дескриптора.
    public static void Unwatch(string dbPath)
    {
        lock (Journals)
        {
            if (!Journals.TryGetValue(dbPath, out var state)) return;
            if (state.Watched && --state.Watchers > 0) return;
            state.Again = false;
            if (!Journals.Values.Any(j => j.Watched)) { _timer?.Dispose(); _timer = null; }
            if (state.Run is not { } running) { Journals.Remove(dbPath); return; }
            state.NotBefore = 0;
            running.Cancel();
            WaitWhile(() => state.Run == running, TimeSpan.FromSeconds(30));
        }
    }

    /// <summary>Дождаться, пока фоновых переносов не останется (тесты, стенды).</summary>
    public static bool WaitIdle(TimeSpan timeout)
    {
        lock (Journals) return WaitWhile(() => Busy, timeout);
    }

    private static bool WaitWhile(Func<bool> busy, TimeSpan timeout)
    {
        var wait = System.Diagnostics.Stopwatch.StartNew();
        while (busy())
        {
            var left = timeout - wait.Elapsed;
            if (left <= TimeSpan.Zero) return false;
            Monitor.Wait(Journals, left);
        }
        return true;
    }

    private static Stamp? FileStamp(string path)
    {
        try
        {
            var wal = new FileInfo(path + "-wal");
            if (wal.Exists) return new Stamp(wal.Length, wal.LastWriteTimeUtc);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    private static void Tick()
    {
        if (Interlocked.Exchange(ref _checking, 1) != 0) return;
        try
        {
            string[] paths;
            lock (Journals)
                paths = Journals.Where(kv => kv.Value.Watched && kv.Value.Run is null).Select(kv => kv.Key).ToArray();
            foreach (var path in paths) CheckSize(path);
        }
        finally { Volatile.Write(ref _checking, 0); }
    }

    internal static bool CheckSize(string path, long limit = AppDbContext.WalSizeLimitBytes)
    {
        var current = FileStamp(path);
        lock (Journals)
        {
            if (!Journals.TryGetValue(path, out var state) || !state.Watched || state.Run is not null) return false;
            if (current != state.Transferred) state.Transferred = null;
            if (current is null || current.Size <= limit) return false;
            // PASSIVE не обязан уменьшать файл. Если все кадры уже перенесены,
            // сам размер такого журнала не требует еще одной команды каждую секунду.
            if (current == state.Transferred) return false;
            Start(path, state);
            return true;
        }
    }

    // Отложенная команда после массовой правки дает интерфейсу время на первые
    // строки. Явное обращение писателя всегда важнее сохраненной метки файла.
    public static void Schedule(string dbPath) => Schedule(dbPath, TimeSpan.Zero);

    public static void Schedule(string dbPath, TimeSpan delay)
    {
        if (PgConnectionInfo.IsPostgresConnectionString(dbPath) || NetworkPath.IsNetwork(dbPath)) return;
        lock (Journals)
        {
            var state = Get(dbPath);
            state.Transferred = null;
            if (delay > TimeSpan.Zero) state.NotBefore = Environment.TickCount64 + (long)delay.TotalMilliseconds;
            if (state.Run is not null) state.Again = true;
            else Start(dbPath, state);
        }
    }

    private static void Start(string path, Journal state)
    {
        state.Run = new();
        state.Again = false;
        var token = state.Run.Token;
        _ = Task.Run(() => Run(path, state, token));
    }

    private static async Task Run(string path, Journal state, CancellationToken token)
    {
        try
        {
            while (true)
            {
                long wait;
                lock (Journals)
                {
                    wait = state.NotBefore - Environment.TickCount64;
                    if (wait <= 0) { state.Again = false; state.NotBefore = 0; break; }
                }
                await Task.Delay(TimeSpan.FromMilliseconds(wait), token).ConfigureAwait(false);
            }
            for (var attempt = 0; attempt < 18; attempt++)
            {
                var complete = await Core.HeavyWorkQueue.Shared.RunServiceAsync("Перенос журнала SQLite",
                    Path.GetFileNameWithoutExtension(path), () => TryCheckpoint(path, state), token).ConfigureAwait(false);
                if (complete) break;
                // Старый снимок у читателя. Не занимаем ни очередь, ни файловый дескриптор.
                await Task.Delay(500 << Math.Min(attempt, 3), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (ex is not Microsoft.Data.Sqlite.SqliteException sq || !DbHealthMonitor.IsBusyError(sq))
                Log.Warning(ex, "Фоновый перенос журнала не выполнен: {Path:l}", DbErrors.Display(path));
        }
        finally
        {
            lock (Journals)
            {
                state.Run!.Dispose();
                state.Run = null;
                if (state.Again) Start(path, state);
                else if (!state.Watched) Journals.Remove(path);
                Monitor.PulseAll(Journals);
            }
        }
    }

    private static bool TryCheckpoint(string path, Journal state)
    {
        long revision;
        lock (Journals)
        {
            // Обязательная пауза могла начаться уже в очереди. Освобождаем
            // место, отложенный запуск подхватит finally в Run.
            if (state.NotBefore > Environment.TickCount64) return true;
            state.Again = false;
            revision = state.Revision;
        }
        var before = FileStamp(path);
        if (before is null && !File.Exists(path)) return true;
        // В активные операции и предупреждения о медленной базе попадает только
        // сама попытка. Пока мы в очереди или ждем читателя, база доступна.
        using var slow = Diag.Measure("перенос журнала базы", Diag.Background, DbErrors.Display(path));
        using var metric = Core.BackgroundMetrics.Wal.Measure();
        using var conn = NewCheckpointConnection(path);
        conn.Open();
        var (busy, log, done) = Checkpoint(conn);
        if (busy || log > 0 && done < log) return false;
        if (before is not null && log >= 0 && done >= log && FileStamp(path) == before)
        {
            lock (Journals)
                if (state.Revision == revision && !state.Again) state.Transferred = before;
        }
        return true;
    }

    // После PASSIVE сосед успевает дописать несколько страниц. Еще один
    // PASSIVE в той же ситуации снова оставит хвост. RESTART берем только
    // для малого остатка между большими пакетами и без ожидания читателей
    // и писателя. Таймауты самого импорта и соседей не меняем.
    internal static bool TryRestartSmallTail(string path)
    {
        if (NetworkPath.IsNetwork(path)) return false;
        try
        {
            using var measure = Core.BackgroundMetrics.Wal.Measure();
            using var conn = NewCheckpointConnection(path);
            conn.DefaultTimeout = 1;
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA busy_timeout=0; PRAGMA synchronous=NORMAL;";
            cmd.ExecuteNonQuery();
            cmd.CommandText = "PRAGMA main.wal_checkpoint(NOOP);";
            using (var state = cmd.ExecuteReader())
            {
                if (!state.Read() || state.GetInt32(0) != 0) return false;
                long log = state.GetInt64(1), done = state.GetInt64(2);
                // Если занят другой перенос или старый читатель удерживает
                // большое число страниц, оставляем их обычному процессу.
                if (done < 0 || log - done is <= 0 or > 256) return false;
            }
            cmd.CommandText = "PRAGMA main.wal_checkpoint(RESTART);";
            using var result = cmd.ExecuteReader();
            return result.Read() && result.GetInt32(0) == 0 && result.GetInt64(1) > 0
                && result.GetInt64(1) == result.GetInt64(2);
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex) when (DbHealthMonitor.IsBusyError(ex)) { return false; }
    }

    private static Microsoft.Data.Sqlite.SqliteConnection NewCheckpointConnection(string path) =>
        SqliteGate.NewConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWrite
        }.ToString());

    private static (bool Busy, long Log, long Done) Checkpoint(Microsoft.Data.Sqlite.SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        // synchronous=NORMAL — как у подключений программы: перенос синхронизирует файл базы.
        cmd.CommandText = "PRAGMA synchronous=NORMAL; PRAGMA wal_checkpoint(PASSIVE);";
        using var rd = cmd.ExecuteReader();
        return rd.Read() ? (rd.GetInt64(0) != 0, rd.GetInt64(1), rd.GetInt64(2)) : (false, -1, -1);
    }
}
