using Avalonia.Threading;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Database.Repositories;

namespace SmartBase.Views;

public partial class MainWindow
{
    private readonly Dictionary<(string Path, int Collection), RelationDataChange> _relationChanges = new();
    private CancellationTokenSource _relationChangesCancellation = new();
    private HashSet<DatabaseManager> _relationMounted = [];
    private DispatcherTimer? _relationChangesTimer;
    private bool _relationChangesRunning;
    private bool _relationRefreshAll;
    private readonly RelationMountDelay _relationMountDelay = new();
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
        var key = (change.DbPath, change.CollectionId);
        if (_relationChanges.TryGetValue(key, out var previous))
            change = change with
            {
                ChangedFieldId = previous.ChangedFieldId == change.ChangedFieldId ? change.ChangedFieldId : null,
                RecordId = previous.RecordId == change.RecordId ? change.RecordId : null,
            };
        _relationChanges[key] = change;
        ScheduleRelationChanges();
    }

    private long _lastRemotePass;

    // Каждый новый повод перезапускает отсчет с 250 мс, даже если таймер выжидал паузу широких
    // пересчетов: проход сам снова отложит одни широкие пересчеты на остаток паузы, а проверка
    // после подключения базы и свои точечные правки ее не ждут.
    private void ScheduleRelationChanges()
    {
        if (_relationChangesRunning) return;
        if (_relationChangesTimer is null)
        {
            _relationChangesTimer = new DispatcherTimer();
            _relationChangesTimer.Tick += FlushRelationChanges;
        }
        _relationChangesTimer.Stop();
        _relationChangesTimer.Interval = TimeSpan.FromMilliseconds(250);
        _relationChangesTimer.Start();
    }

    private bool MountsInProgress() =>
        _mountQueue.Pending().Any(s => s.State != MountQueue.ItemState.Failed);

    // У поллера нет надежных id измененных свойств; возвращение базы также могло пропустить
    // несколько правок. Проверяем правила всех открытых источников, сохраняя недоступные цели.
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
            _relationChangesTimer?.Start();
            return;
        }
        // Журнал не сообщает номера строк. Объединяем частые широкие пересчеты,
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
        try
        {
            // Только адреса и права. Даже граф конфигов строится в фоне на своих подключениях.
            var mounted = _workspace.Mounted.Where(m => m.Permissions.AccessGranted).ToArray();
            var work = ConstructorRepository.CaptureAutoRefreshGraph(mounted.Select(m => m.Constructor).ToArray(),
                changes, refreshAll: refreshAll || changes.Any(c => c.CollectionId == 0), mountedOnly: true,
                cachedRules: true);
            var token = _relationChangesCancellation.Token;
            var results = await Task.Run(() => work(token));
            if (!_relationChangesClosed && !token.IsCancellationRequested)
            {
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
            Serilog.Log.Warning(ex, "Не удалось запланировать фоновый подбор связей");
        }
        finally
        {
            _relationChangesRunning = false;
            if (!_relationChangesClosed && (_relationRefreshAll || _relationChanges.Count > 0)) ScheduleRelationChanges();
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
