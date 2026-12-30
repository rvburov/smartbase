using Serilog;
using SmartBase.Database.Entities;
using SmartBase.Logging;

namespace SmartBase.Database;

/// <summary>
/// Очередь фонового монтирования БД. Старт открывает только дефолтную базу, остальные
/// проверяются независимо. Локальные миграции идут по одной, сетевые — максимум две
/// одновременно. Зависшая проверка папки не занимает место в очереди миграций.
///
/// События поднимаются ИЗ ФОНОВОГО ПОТОКА — подписчик (MainWindow) маршалит в UI сам.
/// </summary>
public sealed class MountQueue : IDisposable
{
    public enum ItemState { Queued, Mounting, Failed, Maintenance }

    /// <summary>Статус немонтированной БД для сайдбара/настроек: короткий текст обновляется
    /// живьем из тех же stage-колбэков, что сплэш и окно подключения. <c>Reason</c> у Failed —
    /// причина без обвязки («файл не найден», «связь потеряна») для ретраев монитора.</summary>
    public sealed record ItemStatus(int DbId, string Name, ItemState State, string Text, string? Reason = null);

    /// <summary>Изменился статус БД (dbId, сменилось ли состояние — не только процент).</summary>
    public event Action<int, bool>? Changed;
    /// <summary>Монтирование завершено: менеджер или null при ошибке (статус станет Failed).</summary>
    public event Action<int, DatabaseManager?>? Completed;

    private readonly Workspace _ws;
    private readonly object _gate = new();
    private readonly HashSet<int> _active = [];
    private readonly SemaphoreSlim _local = new(1);
    private readonly SemaphoreSlim _remote = new(2);
    private readonly Dictionary<int, ItemStatus> _status = [];

    private readonly string _jobPrefix = "mount." + Guid.NewGuid().ToString("N") + ".";
    private bool _disposed;
    private readonly HashSet<int> _forgotten = [];

    private const string WaitingForWork = "В очереди · ";

    // Вызывается потоком монтирования перед самой тяжелой фазой, без транзакции.
    // Обычное открытие файла не ждет дублирования другой базы. Вложенное открытие
    // из текущей команды (без канала прогресса) не занимает второе место.
    internal static IDisposable? EnterHeavyStage(Action<string, double?>? stage, string phase, string name)
    {
        if (stage is null) return null;
        using var cancel = new CancellationTokenSource();
        var entry = Core.HeavyWorkQueue.Shared.EnterAsync(phase, name, ct: cancel.Token, publish: false);
        try
        {
            // От ожидания места не должен сработать сторож зависшей сетевой базы.
            while (!entry.IsCompleted)
            {
                stage(WaitingForWork + phase, null);
                entry.Wait(TimeSpan.FromSeconds(5));
            }
            stage(phase + $" «{name}»…", null);
            return entry.GetAwaiter().GetResult();
        }
        catch
        {
            cancel.Cancel();
            entry.GetAwaiter().GetResult()?.Dispose();
            throw;
        }
    }

    public MountQueue(Workspace ws)
    {
        _ws = ws;
        Changed += ReportBackground;
    }

    private void ReportBackground(int dbId, bool stateChanged)
    {
        lock (_gate)
        {
            if (_disposed) return;
            var id = _jobPrefix + dbId;
            // Сжатие файла уже отображает общая очередь, включая ожидание и результат.
            if (_forgotten.Contains(dbId) || !_status.TryGetValue(dbId, out var status)
                || status.State == ItemState.Maintenance) Core.BackgroundJobs.Finish(id);
            else if (status.State == ItemState.Failed)
            {
                // «Убрать» подтверждает ошибку: новый текст обратного отсчета не возвращает ее.
                if (!stateChanged && !Core.BackgroundJobs.All.Any(j => j.Id == id)) return;
                Core.BackgroundJobs.Fail(id, "Подключение базы", $"{status.Name}: {status.Text}");
            }
            else Core.BackgroundJobs.Report(id, "Подключение базы",
                $"{status.Name}: {status.Text}", waiting: status.State == ItemState.Queued ||
                    status.Text.StartsWith(WaitingForWork, StringComparison.Ordinal));
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            Changed -= ReportBackground;
            foreach (var id in _status.Keys) Core.BackgroundJobs.Finish(_jobPrefix + id);
        }
    }

    /// <summary>До постановки в очередь не запрашиваем у файловой системы даже размер файла.</summary>
    public void EnqueueStartupBatch(IEnumerable<DatabaseRefEntity> entries)
    {
        foreach (var e in entries)
            Enqueue(e);
    }

    /// <summary>Поставить БД в хвост очереди. Повторная постановка «упавшей» базы
    /// («Подключить заново») сбрасывает ее статус на «в очереди…».</summary>
    public void Enqueue(DatabaseRefEntity entry) => Enqueue(entry, afterMaintenance: false);

    private void Enqueue(DatabaseRefEntity entry, bool afterMaintenance)
    {
        lock (_gate)
        {
            if (_ws.Get(entry.Id) is not null) return;                 // уже смонтирована
            if (_disposed || (afterMaintenance && _forgotten.Contains(entry.Id))) return;
            if (!afterMaintenance && _status.GetValueOrDefault(entry.Id)?.State == ItemState.Maintenance) return;
            if (!_active.Add(entry.Id)) return;
            _forgotten.Remove(entry.Id);
            _status[entry.Id] = new ItemStatus(entry.Id, entry.Name, ItemState.Queued, "в очереди…");
        }
        Changed?.Invoke(entry.Id, true);
        _ = Task.Run(() => PumpAsync(entry));
    }

    /// <summary>Пометить ранее смонтированную БД потерянной на ходу (сервер выключился, файл
    /// удалили — см. DbHealthMonitor): Failed-статус БЕЗ постановки в очередь, чтобы база
    /// переиспользовала всю инфраструктуру заглушек (узел «недоступна…» в сайдбаре, статус в
    /// настройках, «Подключить заново»). Переподключение ретраит монитор или пользователь.</summary>
    public void MarkFailed(int dbId, string name, string text, string? reason = null)
    {
        lock (_gate)
        {
            // База в этот момент не должна числиться ждущей (ее только что размонтировали).
            _status[dbId] = new ItemStatus(dbId, name, ItemState.Failed, text, reason);
        }
        Changed?.Invoke(dbId, true);
    }

    /// <summary>Живая надпись недоступной базы («повтор через ≈ 1 мин», «проверяю…» — ставит
    /// монитор на каждом переходе ретрая): меняется только текст, состояние и причина прежние,
    /// дерево/список не пересобираются (Changed со stateChanged=false — тем же путем, что
    /// проценты миграции). База не в состоянии Failed (уже в очереди/смонтирована) — тишина.</summary>
    public void UpdateFailedText(int dbId, string text)
    {
        lock (_gate)
        {
            if (!_status.TryGetValue(dbId, out var s) || s.State != ItemState.Failed) return;
            if (s.Text == text) return;
            _status[dbId] = s with { Text = text };
        }
        Changed?.Invoke(dbId, false);
    }

    /// <summary>Забыть БД (отключили в настройках). Запоздалое подключение закроет сама очередь.</summary>
    public void Forget(int dbId)
    {
        lock (_gate)
        {
            _forgotten.Add(dbId);
            _status.Remove(dbId);
        }
        Changed?.Invoke(dbId, true);
    }

    /// <summary>
    /// Обслуживание файла УЖЕ ОТЦЕПЛЕННОЙ базы («Сжать файл»): состояние Maintenance с живой
    /// надписью («сжимаю файл · 45 % · ≈ 2 мин» — тем же путем, что проценты миграции), работа
    /// в фоновом потоке, по завершении база встает в очередь монтирования обратно.
    /// <paramref name="work"/> получает stage-колбэк формата DatabaseManager.Open («Фаза\nинфо»)
    /// и возвращает текст ошибки (null — успех); исключения тоже становятся ошибкой. Ошибка
    /// уходит в <see cref="MaintenanceFinished"/> — MainWindow покажет карточку. Базу, которая
    /// сейчас в очереди или монтируется, не трогаем (null). Место общей очереди
    /// удерживаем до окончания работы с файлом.
    /// </summary>
    internal Task<bool>? RunMaintenance(DatabaseRefEntity entry, Func<Action<string, double?>, string?> work)
    {
        lock (_gate)
        {
            if (_ws.Get(entry.Id) is not null) return null;              // не отцеплена
            if (_disposed || _active.Contains(entry.Id)) return null;
            if (_status.TryGetValue(entry.Id, out var s) && s.State is ItemState.Mounting or ItemState.Maintenance)
                return null;
            _status[entry.Id] = new ItemStatus(entry.Id, entry.Name, ItemState.Maintenance, "сжимаю файл…");
        }
        Changed?.Invoke(entry.Id, true);

        return Task.Run(() =>
        {
            string? error;
            try { error = work((msg, frac) => OnMaintenanceStage(entry, msg, frac)); }
            catch (Exception ex)
            {
                Log.Error(ex, "Обслуживание файла БД «{Name:l}» не удалось", entry.Name);
                error = DbErrorText(ex);
            }
            // База возвращается в работу тем же путем, что при подключении. Enqueue переводит
            // Maintenance → Queued под тем же замком — без промежуточного «не подключена» в
            // списке настроек. Отключенную за время обслуживания базу не подключаем заново.
            Enqueue(entry, afterMaintenance: true);
            MaintenanceFinished?.Invoke(entry.Id, error);
            return error is null;
        });
    }

    /// <summary>Обслуживание завершено: (dbId, текст ошибки или null при успехе). Из фонового потока.</summary>
    public event Action<int, string?>? MaintenanceFinished;

    private void OnMaintenanceStage(DatabaseRefEntity entry, string msg, double? frac)
    {
        var nl    = msg.IndexOf('\n');
        var info  = nl < 0 ? "" : msg[(nl + 1)..];
        var parts = new List<string> { "сжимаю файл" };
        if (frac is { } f) parts.Add($"{(int)(Math.Clamp(f, 0, 1) * 100)}%");
        const string marker = "осталось ";
        var i = info.IndexOf(marker, StringComparison.Ordinal);
        if (i >= 0) parts.Add(info[(i + marker.Length)..].TrimEnd());
        var text = string.Join(" · ", parts);
        lock (_gate)
        {
            if (!_status.TryGetValue(entry.Id, out var s) || s.State != ItemState.Maintenance) return;
            if (s.Text == text) return;
            _status[entry.Id] = s with { Text = text };
        }
        Changed?.Invoke(entry.Id, false);
    }

    // Текст ошибки обслуживания для карточки: занятость файла — по-человечески, остальное —
    // сообщение исключения.
    private static string DbErrorText(Exception ex) =>
        DbHealthMonitor.IsBusyError(ex)
            ? "файл занят другими пользователями — попробуйте позже, когда никто не сохраняет изменения"
            : ex.Message;

    /// <summary>Статусы всех ждущих/монтирующихся/упавших БД (для узлов-заглушек сайдбара).</summary>
    public IReadOnlyList<ItemStatus> Pending()
    {
        lock (_gate) return _status.Values.ToList();
    }

    /// <summary>Короткий статус конкретной БД или null, если ее нет в очереди.</summary>
    public ItemStatus? StatusOf(int dbId)
    {
        lock (_gate) return _status.GetValueOrDefault(dbId);
    }

    /// <summary>Ожидание пробы пути перед монтированием сетевой базы: папка не ответила — монтирование
    /// не начинается, база помечается «недоступна (папка не отвечает)» и уходит под ретраи монитора.
    /// Раньше первое же обращение к файлу на зависшей папке вставало в ядре без предела времени: база
    /// висела «подключается…», очередь стояла, а процесс после закрытия окна не мог завершиться.</summary>
    public static TimeSpan PreMountProbeWait { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Монтирование без единого сигнала прогресса дольше этого считается зависшим: база
    /// помечается недоступной, очередь идет дальше. Само монтирование не прерывается (операцию в
    /// ядре не отменить); завершится позже — база подключится.</summary>
    public static TimeSpan StallLimit { get; set; } = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan StallPoll = TimeSpan.FromSeconds(2);

    // Последний сигнал прогресса монтирования и его этап — для сторожа зависания.
    private sealed class MountProgress
    {
        private long _lastTicks = DateTime.UtcNow.Ticks;
        private volatile string _stage = "подключение";

        public DateTime LastActivity => new(Interlocked.Read(ref _lastTicks), DateTimeKind.Utc);
        public string   Stage        => _stage;

        public void Touch(string msg)
        {
            Interlocked.Exchange(ref _lastTicks, DateTime.UtcNow.Ticks);
            var nl = msg.IndexOf('\n');
            _stage = nl < 0 ? msg : msg[..nl];
        }
    }

    private async Task PumpAsync(DatabaseRefEntity entry)
    {
        DatabaseManager? manager = null;
        Task<DatabaseManager?>? late = null;
        string? reason = null;
        try
        {
            var network = !entry.IsPostgres && NetworkPath.IsNetwork(entry.Path);
            if (!entry.IsPostgres && !network && !File.Exists(entry.Path)) reason = "файл не найден";
            if (network)
            {
                reason = (await DbHealthMonitor.ProbeAsync(entry.Path, PreMountProbeWait)) switch
                {
                    DbHealthMonitor.ProbeOutcome.Ok => null,
                    DbHealthMonitor.ProbeOutcome.Missing => "файл не найден",
                    DbHealthMonitor.ProbeOutcome.Unreadable => "файл не читается",
                    _ => MountBlockedException.ShareNotResponding
                };
            }

            if (reason is null)
            {
                var slots = network || entry.IsPostgres ? _remote : _local;
                await slots.WaitAsync();
                try
                {
                    lock (_gate)
                    {
                        if (_disposed || _forgotten.Contains(entry.Id))
                        {
                            _active.Remove(entry.Id);
                            return;
                        }
                        _status[entry.Id] = new(entry.Id, entry.Name, ItemState.Mounting, "подключается…");
                    }
                    Changed?.Invoke(entry.Id, true);
                    var progress = new MountProgress();
                    var task = Task.Run(() => _ws.Mount(entry, (msg, frac) =>
                    {
                        progress.Touch(msg);
                        OnStage(entry, msg, frac);
                    }));
                    while (await Task.WhenAny(task, Task.Delay(StallPoll)) != task)
                    {
                        if (DateTime.UtcNow - progress.LastActivity < StallLimit) continue;
                        reason = MountBlockedException.ShareNotResponding;
                        Log.Warning("Монтирование «{Name:l}» не продвигается {Stall:l} (этап «{Stage:l}»)",
                                    entry.Name, Diag.Duration(StallLimit), progress.Stage);
                        late = task;
                        break;
                    }
                    if (late is null) manager = await task;
                }
                finally { slots.Release(); }
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Сбой монтирования БД «{Name:l}»", entry.Name);
        }

        Finish(entry, manager, reason, late is not null);
        if (late is null) return;
        // Не запускаем еще одну миграцию того же файла, пока первая не вернулась.
        try { manager = await late; }
        catch (Exception ex) { Log.Warning(ex, "Сбой отложенного подключения «{Name:l}»", entry.Name); }
        Finish(entry, manager, null, false);
    }

    private void Finish(DatabaseRefEntity entry, DatabaseManager? manager, string? reason, bool stillRunning)
    {
        bool discard;
        lock (_gate)
        {
            if (!stillRunning) _active.Remove(entry.Id);
            discard = _disposed || _forgotten.Contains(entry.Id);
            if (discard || manager is not null) _status.Remove(entry.Id);
            else
            {
                reason ??= _ws.TakeMountFailReason(entry.Id)
                        ?? (entry.IsPostgres ? "сервер не отвечает" : "не удалось открыть");
                _status[entry.Id] = new(entry.Id, entry.Name, ItemState.Failed, $"недоступна ({reason})", reason);
            }
        }
        if (discard)
        {
            if (manager is not null) _ws.Unmount(entry.Id);
            return;
        }
        Changed?.Invoke(entry.Id, true);
        Completed?.Invoke(entry.Id, manager);
    }

    private void OnStage(DatabaseRefEntity entry, string msg, double? frac)
    {
        var nl    = msg.IndexOf('\n');
        var phase = nl < 0 ? msg : msg[..nl];
        var info  = nl < 0 ? ""  : msg[(nl + 1)..];
        var text  = ShortText(phase, info, frac);
        lock (_gate)
        {
            // Гонка с Forget: статус уже сняли — не воскрешаем.
            if (_disposed || _forgotten.Contains(entry.Id) ||
                _status.GetValueOrDefault(entry.Id)?.State != ItemState.Mounting) return;
            _status[entry.Id] = new ItemStatus(entry.Id, entry.Name, ItemState.Mounting, text);
        }
        Changed?.Invoke(entry.Id, false);
    }

    // Компактная строка для сайдбара: «Обновление · 45% · ≈ 2 мин». Полные фразы стадий
    // (см. DatabaseManager) в узкой колонке не помещаются, поэтому фаза укорачивается,
    // а из инфо-строки берется только оценка времени (слово «осталось» опускаем — рядом
    // с процентами «≈ 2 мин» читается однозначно).
    private static string ShortText(string phase, string info, double? frac)
    {
        if (phase.StartsWith(WaitingForWork, StringComparison.Ordinal)) return phase;
        var p = phase.StartsWith("Обновление")           ? "Обновление"
              : phase.StartsWith("Сжимаю файл")          ? "Сжатие"
              : phase.StartsWith("Индексирую календарь") ? "Индексация"
              : "подключается…";

        var parts = new List<string> { p };
        if (frac is { } f) parts.Add($"{(int)(Math.Clamp(f, 0, 1) * 100)}%");

        const string marker = "осталось ";
        var i = info.IndexOf(marker, StringComparison.Ordinal);
        if (i >= 0) parts.Add(info[(i + marker.Length)..].TrimEnd());

        return string.Join(" · ", parts);
    }
}
