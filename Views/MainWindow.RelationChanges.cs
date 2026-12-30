using Avalonia.Threading;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Database.Repositories;

namespace SmartBase.Views;

public partial class MainWindow
{
    private readonly Dictionary<(string Path, int Collection, int? Field), RelationDataChange> _relationChanges = new();
    private CancellationTokenSource _relationChangesCancellation = new();
    private HashSet<DatabaseManager> _relationMounted = [];
    private DispatcherTimer? _relationChangesTimer;
    private bool _relationChangesRunning;
    private bool _relationRefreshAll;
    private readonly RelationMountDelay _relationMountDelay = new();
    private readonly RelationRetry _relationRetry = new();
    private ConstructorRepository.AutoRefreshSession _relationSession = new();
    private bool _relationChangesClosed;
    private string? _relationFailureFingerprint;

    private void ConfigureRelationChanges()
    {
        ConstructorRepository.RelationDataChanged += OnRelationDataChanged;
        Closed += (_, _) =>
        {
            _relationChangesClosed = true;
            ConstructorRepository.RelationDataChanged -= OnRelationDataChanged;
            _relationChangesTimer?.Stop();
            _relationChangesCancellation.Cancel();
            _relationChanges.Clear();
        };
        QueueAllRelationRefreshes();
    }

    private void OnRelationDataChanged(RelationDataChange change) =>
        Dispatcher.UIThread.Post(() => QueueRelationChange(change));

    private void QueueRelationChange(RelationDataChange change)
    {
        if (_relationChangesClosed) return;
        MergeChange(change);
        ScheduleRelationChanges();
    }

    private void MergeChange(RelationDataChange change)
    {
        var key = (change.DbPath, change.CollectionId, change.ChangedFieldId);
        if (_relationChanges.TryGetValue(key, out var previous))
            change = previous.Merge(change);
        _relationChanges[key] = change;
    }

    private long _lastRemotePass;

    // Собираем правки за 250 мс с первой, а не с последней. Непрерывная
    // запись других пользователей не должна бесконечно отодвигать подбор.
    private void ScheduleRelationChanges(int delayMs = 250)
    {
        if (_relationChangesRunning) return;
        if (_relationChangesTimer is null)
        {
            _relationChangesTimer = new DispatcherTimer();
            _relationChangesTimer.Tick += FlushRelationChanges;
        }
        if (_relationChangesTimer.IsEnabled && _relationChangesTimer.Interval.TotalMilliseconds <= delayMs) return;
        _relationChangesTimer.Stop();
        _relationChangesTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
        _relationChangesTimer.Start();
    }

    private bool MountsInProgress() =>
        _mountQueue.Pending().Any(s => s.State != MountQueue.ItemState.Failed);

    // Возвращение базы могло пропустить изменения. Сверяем журналы со снимком последнего
    // успешного запуска подбора, сохраняя недоступные цели.
    private void QueueAllRelationRefreshes(bool mountsOnly = false)
    {
        if (_relationChangesClosed) return;
        var mounted = _workspace.Mounted.Where(m => m.Permissions.AccessGranted).ToArray();
        if (_relationMounted.SetEquals(mounted))
        {
            if (mountsOnly) return;
        }
        else
        {
            FileAutoMountsChanged();
            // Отключение/смена допуска отменяет работу, захватившую прежние подключения.
            _relationChangesCancellation.Cancel();
            _relationChangesCancellation = new();
            _relationSession = new();
            _relationRetry.Reset();
            _relationMounted = mounted.ToHashSet();
            // Вернувшаяся база могла измениться, пока ее не было: списки связей — заново.
            ConstructorRepository.ForgetRelationCatalog();
        }
        // Один проход на все базы, включая вычисляемые и ручные связи.
        _relationRefreshAll = true;
        ScheduleRelationChanges();
    }

    private async void FlushRelationChanges(object? sender, EventArgs args)
    {
        _relationChangesTimer?.Stop();
        if (_relationChangesClosed || _relationChangesRunning || !_relationRefreshAll && _relationChanges.Count == 0) return;
        if (_relationMountDelay.Wait(_relationChanges.Count == 0 && MountsInProgress(), Environment.TickCount64))
        {
            ScheduleRelationChanges();
            return;
        }
        // У старых клиентов и широких изменений нет номеров строк. Объединяем пересчеты,
        // не задерживая свои точечные правки и проверку после подключения базы.
        if (!_relationRefreshAll && _relationChanges.Values.All(c => c.CollectionId == RelationDataChange.AnyCollection))
        {
            var now = Environment.TickCount64;
            var gap = WindowAway ? 15000 : RefreshPlan.RemoteFullReloadGapMs;
            if (_lastRemotePass != 0 && now - _lastRemotePass < gap)
            {
                _relationChangesTimer!.Interval = TimeSpan.FromMilliseconds(gap - (now - _lastRemotePass));
                _relationChangesTimer.Start();
                return;
            }
            _lastRemotePass = now;
        }
        var refreshAll = _relationRefreshAll;
        _relationRefreshAll = false;
        _relationChangesRunning = true;
        var changes = _relationChanges.Values.ToArray();
        _relationChanges.Clear();
        var token = _relationChangesCancellation.Token;
        var retry = false;
        var keepBatch = false;
        try
        {
            // Только адреса и права. Даже граф конфигов строится в фоне на своих подключениях.
            var mounted = _workspace.Mounted.Where(m => m.Permissions.AccessGranted).ToArray();
            var repositories = mounted.Select(m => m.Constructor).ToArray();
            ConstructorRepository.RelationRecovery? recovery = null;
            if (refreshAll)
            {
                try { recovery = new(_workspace.Registry.Get(ConstructorRepository.RelationRecovery.Setting)); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Serilog.Log.Warning("Не удалось прочитать отметку автосвязей. Ошибка {Type}", ex.GetType().Name);
                }
            }
            var work = ConstructorRepository.CaptureWindowRefresh(repositories, changes, recovery,
                _relationSession, refreshAll: refreshAll || changes.Any(c => c.CollectionId == 0));
            var results = await Core.HeavyWorkQueue.Shared.RunServiceAsync("Автоматические связи",
                string.Join(", ", mounted.Select(m => m.Name)), () =>
                {
                    using var measure = Core.BackgroundMetrics.Auto.Measure();
                    return work(token);
                }, token);
            if (!_relationChangesClosed && !token.IsCancellationRequested)
            {
                retry = RelationRetry.Transient(results);
                keepBatch = RelationRetry.KeepBatch(results);
                if (results.Any(r => r.Status == RelationAutoStatus.Conflict))
                    ConstructorRepository.ForgetRelationCatalog();
                if (recovery?.Next is { } next && next != recovery.Previous)
                {
                    try { _workspace.Registry.Set(ConstructorRepository.RelationRecovery.Setting, next); }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        Serilog.Log.Warning("Не удалось сохранить отметку автосвязей. Ошибка {Type}", ex.GetType().Name);
                    }
                }
                var failures = results.Where(r => !r.Applied && r.Status is not (RelationAutoStatus.Cancelled or RelationAutoStatus.NoRule or RelationAutoStatus.Ready))
                    .Select(r => (r.Status, r.Message)).Distinct().OrderBy(r => r.Status).ThenBy(r => r.Message, StringComparer.Ordinal).ToArray();
                var fingerprint = string.Join("\n", failures.Select(f => $"{f.Status}:{f.Message}"));
                if (failures.Length > 0 && fingerprint != _relationFailureFingerprint)
                {
                    _relationFailureFingerprint = fingerprint;
                    var reason = string.Join("\n", failures.Select(f => f.Message).Distinct(StringComparer.Ordinal));
                    Serilog.Log.Warning("Автоматические связи не обновлены: {Reason}", reason);
                    Notify(reason);
                }
                else if (failures.Length == 0 && results.Any(r => r.Applied)) _relationFailureFingerprint = null;
            }
            // Ребра поменял только подбор, который что-то записал. Без записи перечитывать нечего:
            // раньше проход без изменений все равно перечитывал открытую таблицу (даже другой
            // базы), панель записи и видимый раздел — второе чтение на каждую правку. Данные,
            // которые таблица другой базы показывает через связь, обновляет сама правка
            // (RefreshPlan: ConstructorLinksDb).
            if (!_relationChangesClosed && !token.IsCancellationRequested && results.Any(r => r.Applied && r.Changed > 0))
                RefreshRelationViews(mounted, structural: false);
        }
        catch (OperationCanceledException) when (_relationChangesClosed || _relationRefreshAll) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            retry = ex.GetBaseException() is System.Data.Common.DbException or TimeoutException or IOException;
            Serilog.Log.Warning(ex, "Не удалось запланировать фоновый подбор связей");
        }
        finally
        {
            _relationChangesRunning = false;
            if (!_relationChangesClosed)
            {
                var fresh = _relationRefreshAll || _relationChanges.Count > 0;
                var delay = _relationRetry.Next(retry && !token.IsCancellationRequested);
                // При неоднозначности ни одна строка правила не записалась. Если
                // исправят только одну, остальным тоже нужен повтор. После последней
                // попытки просто храним номера до следующей правки, без таймера.
                if (delay > 0 || (keepBatch || retry) && !token.IsCancellationRequested)
                {
                    foreach (var change in changes)
                        if (delay > 0 || change.CollectionId > 0) MergeChange(change);
                    if (delay > 0) _relationRefreshAll |= refreshAll;
                }
                if (fresh) ScheduleRelationChanges();
                else if (delay > 0) ScheduleRelationChanges(delay);
            }
        }
    }

    // Общим разделам достаточно одной отметки, остальным нужны только показанные базы.
    private void RefreshRelationViews(IReadOnlyList<DatabaseManager> mounted, bool structural, bool links = true)
    {
        if (mounted.Count == 0) return;
        var stamp = ChangeBus.Now();
        var ids = new HashSet<int>();
        bool backlinks = links && _recordPanelLogicalOpen;
        foreach (var manager in mounted)
        {
            if (manager.DbId == _currentConstructorDbId || _recordPanelLogicalOpen && RecordPanel.Shows(manager.Constructor))
                ids.Add(manager.DbId);
            if (backlinks && RecordPanel.BacklinksWatch(manager.Constructor))
            {
                ids.Add(manager.DbId);
                backlinks = false;
            }
        }
        if (ids.Count == 0) ids.Add(mounted[0].DbId);
        var round = new RefreshPlan.Round();
        foreach (var id in ids) ApplyLocalChanges(id, structural, stamp, links, round: round);
        RunRefresh(round, changed: null);
    }
}

// При постоянной ошибке не запускаем бесконечный обход. Отметка журнала
// не продвинута, при следующем подключении будет повторная проверка.
internal sealed class RelationRetry
{
    private int _attempt;

    public static bool Transient(IReadOnlyList<RelationAutoApplyResult> results) =>
        results.Any(r => r.Status == RelationAutoStatus.Conflict) ||
        results.Any(r => r.Status == RelationAutoStatus.Unavailable) &&
        !results.Any(r => r.Status is RelationAutoStatus.Ambiguous or RelationAutoStatus.NoAccess
            or RelationAutoStatus.InvalidRule or RelationAutoStatus.Cancelled);

    public static bool KeepBatch(IReadOnlyList<RelationAutoApplyResult> results) =>
        results.Any(r => r.Status is RelationAutoStatus.Conflict or RelationAutoStatus.Unavailable
            or RelationAutoStatus.Ambiguous);

    public void Reset() => _attempt = 0;

    public int Next(bool transient)
    {
        if (!transient) { Reset(); return 0; }
        return _attempt++ switch { 0 => 2000, 1 => 8000, 2 => 30000, _ => 0 };
    }
}

// Медленный сетевой путь не должен надолго задержать обновление доступных баз.
internal sealed class RelationMountDelay
{
    private long? _since;

    public bool Wait(bool mounting, long now)
    {
        _since ??= now;
        if (mounting && now - _since.Value < 5000) return true;
        _since = null;
        return false;
    }
}
