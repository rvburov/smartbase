using Avalonia.Threading;
using SmartBase.Database;
using SmartBase.Database.Repositories;

namespace SmartBase.Views;

public partial class MainWindow
{
    private readonly FileAutoBatch _fileAutoPending = new();
    private readonly HashSet<DatabaseManager> _fileAutoMounted = [];
    private HashSet<string> _fileAutoPaths = [];
    private CancellationTokenSource _fileAutoCancellation = new();
    private DispatcherTimer? _fileAutoTimer;
    private bool _fileAutoRunning;
    private bool _fileAutoClosed;
    private string? _fileAutoFailure;

    private void ConfigureFileAutoChanges()
    {
        ConstructorRepository.FileAutoWorkRequested += OnFileAutoWork;
        ConstructorRepository.FileAutoWorkSupported += AcceptsFileAutoWork;
        Closed += (_, _) =>
        {
            _fileAutoClosed = true;
            ConstructorRepository.FileAutoWorkRequested -= OnFileAutoWork;
            ConstructorRepository.FileAutoWorkSupported -= AcceptsFileAutoWork;
            Volatile.Write(ref _fileAutoPaths, []);
            _fileAutoTimer?.Stop();
            _fileAutoCancellation.Cancel();
            _fileAutoPending.Clear();
        };
        FileAutoMountsChanged();
    }

    private void FileAutoMountsChanged()
    {
        if (_fileAutoClosed) return;
        var current = _workspace.Mounted.Where(m => m.Permissions.AccessGranted).ToHashSet();
        if (_fileAutoMounted.SetEquals(current)) return;
        _fileAutoMounted.Clear();
        _fileAutoMounted.UnionWith(current);
        Volatile.Write(ref _fileAutoPaths, current.Select(m => m.Path).ToHashSet(StringComparer.Ordinal));
        _fileAutoCancellation.Cancel();
        _fileAutoCancellation = new();
    }

    private bool AcceptsFileAutoWork(string path) => Volatile.Read(ref _fileAutoPaths).Contains(path);

    private void OnFileAutoWork(FileAutoWork work)
    {
        if (AcceptsFileAutoWork(work.DbPath)) Dispatcher.UIThread.Post(() => QueueFileAutoWork(work));
    }

    private void QueueFileAutoWork(FileAutoWork work)
    {
        if (_fileAutoClosed) return;
        _fileAutoPending.Add(work);
        if (_fileAutoTimer is null)
        {
            _fileAutoTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _fileAutoTimer.Tick += FlushFileAutoWork;
        }
        // От первой правки, чтобы непрерывный ввод не откладывал работу навсегда.
        if (!_fileAutoRunning && !_fileAutoTimer.IsEnabled) _fileAutoTimer.Start();
    }

    private async void FlushFileAutoWork(object? sender, EventArgs args)
    {
        _fileAutoTimer?.Stop();
        if (_fileAutoClosed || _fileAutoRunning || !_fileAutoPending.Any) return;
        _fileAutoRunning = true;
        var pending = _fileAutoPending.Take();
        var token = _fileAutoCancellation.Token;
        try
        {
            foreach (var work in pending)
            {
                if (_fileAutoClosed) break;
                var manager = _workspace.Mounted.FirstOrDefault(m => m.Path == work.DbPath && m.Permissions.AccessGranted);
                if (manager is null) continue;
                try
                {
                    var result = await Core.HeavyWorkQueue.Shared.RunServiceAsync("Подбор файлов",
                        $"{manager.Name} / поле {work.FieldId}", () =>
                        {
                            using var measure = Core.BackgroundMetrics.Files.Measure();
                            return ConstructorRepository.ExecuteFileAutoWork(work, token);
                        }, token);
                    if (_fileAutoClosed) break;
                    // После await прежний manager мог быть отключен или заменен новым.
                    // Результат старого владельца не должен трогать закрытый UI-контекст.
                    if (!_workspace.Mounted.Contains(manager) || !manager.Permissions.AccessGranted) continue;
                    if (token.IsCancellationRequested || result == ConstructorRepository.FileAutoResolveResult.Cancelled)
                    {
                        QueueFileAutoWork(work);
                        continue;
                    }
                    if (result == ConstructorRepository.FileAutoResolveResult.Ok)
                    {
                        // После записи уведомление с номерами строк уже отправлено
                        // через ChangeBus. Если изменений нет, обновлять разделы незачем.
                        manager.Constructor.ForgetAutoFileValues(work.FieldId, work.Selected);
                        _fileAutoFailure = null;
                    }
                    else
                    {
                        var message = ConstructorRepository.FileAutoFailureMessage(result);
                        if (message.Length > 0 && message != _fileAutoFailure)
                        { _fileAutoFailure = message; Notify(message); }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    if (!_fileAutoClosed && _workspace.Mounted.Contains(manager)) QueueFileAutoWork(work);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Ошибка одной базы не теряет остальные запросы снятой пачки.
                    Serilog.Log.Warning("Не удалось завершить фоновый подбор файлов; прежние привязки сохранены");
                }
            }
        }
        finally
        {
            _fileAutoRunning = false;
            if (!_fileAutoClosed && _fileAutoPending.Any) _fileAutoTimer?.Start();
        }
    }
}
