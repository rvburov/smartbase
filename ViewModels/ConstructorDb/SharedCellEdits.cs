using Avalonia.Controls;
using Avalonia.Threading;
using Microsoft.EntityFrameworkCore;
using SmartBase.Controls.Dialogs;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Database.Repositories;
using SmartBase.Utils;

namespace SmartBase.ViewModels.ConstructorDb;

// Один писатель на путь. SQL и обработчики окна выполняются вне замка очереди.
internal static class SharedCellEdits
{
    private readonly record struct Cell(ConstructorRepository Repo, int Record, int? Field);
    // Не храним в неподтвержденном тексте окно, репозиторий и его контекст после отключения.
    internal sealed record Recovery(object Session, string Path, int BaseId, string User, int Record,
        int? Field, int Collection, string? FieldType, string Expected, string Value)
    {
        // Когда база отказала: после паузы новый ввод в ту же ячейку снова идет в базу. Спор о значении
        // и отказ в правах повтором не лечатся (null): такой черновик ждет решения пользователя.
        internal long? FailedAt { get; init; }
        internal string? Section { get; init; }
        internal string DisplayPath => PgConnectionInfo.IsPostgresConnectionString(Path) ? $"PostgreSQL · база {BaseId}" : Path;
        public override string ToString() => Address;
        internal string Address => $"{System.IO.Path.GetFileName(DisplayPath)} · запись {Record} · " +
            (Section ?? (Field is int id ? $"свойство {id}" : "Название"));
        internal bool Matches(ConstructorRepository repo) =>
            BaseId != 0 && repo.MountedBaseId == BaseId && Path == repo.DbPath && User == CurrentUser.Key
            && repo.UsesQueuedCellEdits;
    }

    private sealed record Draft(Recovery Input, Action<ConstructorRepository.CellReceipt>? Saved, bool Queued = true)
    {
        public TaskCompletionSource? Readers { get; set; }
    }
    private static readonly object Sync = new();
    private static readonly Dictionary<Cell, Draft> Drafts = [];
    private static readonly Dictionary<Cell, (Draft Draft, string Stored)> Posted = [];
    private static readonly List<Recovery> Failed = [];
    private static readonly List<Recovery> SavingCards = [];
    private sealed class CellQueue(Cell first) : Queue<Cell>([first])
    {
        public TaskCompletionSource<bool>? Confirmation;
        public bool Failed;
    }
    private static readonly Dictionary<string, CellQueue> Queues = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> Slow = new(StringComparer.OrdinalIgnoreCase);
    // Пока ячейка открыта, буквы после отказа копятся в черновике и не дергают пропавшую папку.
    internal static TimeSpan RetryPause { get; set; } = TimeSpan.FromSeconds(5);
    internal static bool HasDrafts { get { lock (Sync) return Drafts.Count > 0 || Failed.Count > 0 || SavingCards.Count > 0; } }
    internal static bool Busy(ConstructorRepository repo) { lock (Sync) return Queues.ContainsKey(repo.DbPath); }

    // Заменяя строки сразу после Enter, нельзя брать из базы значение до своего
    // COMMIT. Иначе у следующего ввода будет неверное ожидаемое значение.
    // Ждем только уже отправленные ячейки этой коллекции. Новые правки
    // других ячеек и очередь соседних коллекций не задерживают чтение.
    internal static Task BeforeRead(ConstructorRepository repo, int collection)
    {
        lock (Sync)
        {
            if (!Queues.ContainsKey(repo.DbPath)) return Task.CompletedTask;
            List<Task>? pending = null;
            foreach (var draft in Drafts.Values)
            {
                var input = draft.Input;
                if (input.Path != repo.DbPath || input.Collection != 0 && input.Collection != collection) continue;
                draft.Readers ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                (pending ??= []).Add(draft.Readers.Task);
            }
            return pending switch
            {
                null => Task.CompletedTask,
                [var only] => only,
                _ => Task.WhenAll(pending),
            };
        }
    }

    // Под Sync. При отказе черновик уже в Failed, таблица может читать
    // текущее значение. Решение о повторе остается у пользователя.
    private static void FinishCell(Cell cell)
    {
        if (Drafts.Remove(cell, out var draft)) draft.Readers?.TrySetResult();
    }

    // Быстрая команда после Enter ждет именно текущий ввод. Новая правка отменяет
    // ожидание, чтобы отложенная очистка не задела более позднее значение.
    internal static Task<bool> ConfirmPendingAsync(ConstructorRepository repo)
    {
        lock (Sync)
        {
            if (!Queues.TryGetValue(repo.DbPath, out var queue)) return Task.FromResult(true);
            return (queue.Confirmation ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    internal sealed record Update(ConstructorRepository Repo, int Record, int? Field, ConstructorRepository.CellReceipt Receipt);
    internal static Update? Applying { get; private set; }
    internal static event Action? RecoveryChanged;

    // Карточка может затрагивать несколько свойств. Храним введенное для копирования,
    // но повторять всю команду поверх новой версии без проверки человеком нельзя.
    internal static async Task<bool> SaveCardAsync(ConstructorRepository repo, int record, string section,
        string text, Action<ConstructorRepository> save)
    {
        var draft = new Recovery(repo.EditSession, repo.DbPath, repo.MountedBaseId, CurrentUser.Key,
            record, null, 0, null, "", text) { Section = section };
        lock (Sync) SavingCards.Add(draft);
        try
        {
            await repo.StructureWriteAsync(save);
            repo.ForgetSharedCell(record, null);
            return true;
        }
        catch (Exception error) when (error is DbUpdateConcurrencyException or TimeoutException
            or InvalidOperationException || DbErrors.Handle(error, repo.DbPath))
        {
            lock (Sync) Failed.Add(draft);
            RecoveryChanged?.Invoke();
            var message = error is SmartBase.Core.Models.PermissionDeniedException ? error.Message
                : error is DbUpdateConcurrencyException
                ? "Запись изменена или удалена другим пользователем."
                : "Нет подтверждения сохранения.";
            DbErrors.Notify?.Invoke(message + " Ввод доступен в разделе «Несохраненные правки».");
            return false;
        }
        finally
        {
            lock (Sync) SavingCards.Remove(draft);
        }
    }

    internal static Recovery[] Unconfirmed()
    {
        lock (Sync) return Failed.Where(r => r.User == CurrentUser.Key).ToArray();
    }

    // Если драйвер еще не вернулся, доступна копия последнего ввода без
    // возможности удалить или повторно запустить незавершенную операцию.
    internal static Recovery[] VisibleDrafts()
    {
        lock (Sync) return Failed.Concat(Drafts.Values.Select(d => d.Input).Where(r => Slow.Contains(r.Path)))
            .Where(r => r.User == CurrentUser.Key).ToArray();
    }

    internal static bool IsFailed(Recovery item)
    {
        lock (Sync) return Failed.Any(r => ReferenceEquals(r, item));
    }

    internal static bool Discard(Recovery item)
    {
        lock (Sync)
        {
            var index = Failed.FindIndex(r => ReferenceEquals(r, item) && r.User == CurrentUser.Key);
            if (index < 0) return false;
            Failed.RemoveAt(index);
        }
        RecoveryChanged?.Invoke();
        return true;
    }

    // Только после явного выбора пользователя. Кнопка из старого снимка не может
    // повторно отправить замененную правку и не может встать за более новой записью.
    internal static bool Retry(ConstructorRepository repo, Recovery item)
    {
        if (!item.Matches(repo) || item.Collection <= 0 || item.Field is not null && item.FieldType is null)
            return false;
        var cell = new Cell(repo, item.Record, item.Field);
        lock (Sync)
        {
            var index = Failed.FindIndex(r => ReferenceEquals(r, item));
            if (index < 0 || Queues.ContainsKey(item.Path)) return false;
            Failed.RemoveAt(index);
            Posted.Remove(cell);
            Drafts[cell] = new Draft(item with { Session = repo.EditSession },
                _ => DbErrors.Notify?.Invoke("Сохранение правки в базе подтверждено."));
            Queues[item.Path] = new CellQueue(cell);
        }
        Start(item.Path);
        RecoveryChanged?.Invoke();
        return true;
    }

    internal static void Submit(ConstructorRepository repo, int record, int? field, string expected, string value,
                                Action<ConstructorRepository.CellReceipt> saved, int collection = 0, string? fieldType = null)
    {
        var cell = new Cell(repo, record, field);
        var path = repo.DbPath;
        var user = CurrentUser.Key;
        lock (Sync)
        {
            var old = Drafts.GetValueOrDefault(cell);
            if (old?.Input.Value == value || old is null && value == expected) return;
            if (Posted.Remove(cell, out var posted) && expected == posted.Draft.Input.Value)
                expected = posted.Stored;
            // Пока та же ячейка открыта и человек продолжает печатать после отказа,
            // обновляем черновик. Не открываем пропавшую папку на каждую букву. После паузы
            // новая правка идет в базу от последнего подтвержденного значения: короткий сбой
            // не рвет подключение, и без этого ячейка молча перестала бы сохраняться.
            if (old is null && Failed.Count > 0)
            {
                var index = Failed.FindLastIndex(r => r.Section is null && r.Session == repo.EditSession && r.User == user
                    && r.Record == record && r.Field == field && r.Collection == collection
                    && r.FieldType == fieldType && r.Value == expected);
                if (index >= 0)
                {
                    var failed = Failed[index];
                    if (failed.FailedAt is not { } at || Environment.TickCount64 - at < RetryPause.TotalMilliseconds)
                    {
                        Failed[index] = failed with { Value = value };
                        return;
                    }
                    Failed.RemoveAt(index);
                    expected = failed.Expected;
                    Dispatcher.UIThread.Post(() => RecoveryChanged?.Invoke());
                }
            }
            var input = new Recovery(repo.EditSession, path, repo.MountedBaseId, user, record, field,
                collection, fieldType, old?.Input.Expected ?? expected, value);
            Drafts[cell] = new Draft(input, saved) { Readers = old?.Readers };
            if (Queues.TryGetValue(path, out var queue))
            {
                queue.Confirmation?.TrySetResult(false);
                queue.Confirmation = null;
                if (old is not { Queued: true }) queue.Enqueue(cell);
                return;
            }
            Queues[path] = new CellQueue(cell);
        }
        Start(path);
    }

    private static void Start(string path)
    {
        _ = Task.Run(() => Run(path));
        _ = ReportSlowAsync(path);
    }

    private static void Run(string path)
    {
        while (true)
        {
            Cell cell;
            Draft work;
            lock (Sync)
            {
                var queue = Queues[path];
                if (!queue.TryDequeue(out cell))
                {
                    Queues.Remove(path);
                    // Уведомления о подтвержденных ячейках уже отправлены в диспетчер.
                    if (queue.Confirmation is { } done)
                        Dispatcher.UIThread.Post(() => done.TrySetResult(!queue.Failed));
                    if (Slow.Remove(path)) Dispatcher.UIThread.Post(() => RecoveryChanged?.Invoke());
                    return;
                }
                if (!Drafts.TryGetValue(cell, out var next) || !next.Queued) continue;
                Drafts[cell] = work = next with { Queued = false };
            }
            ConstructorRepository.CellReceipt receipt;
            try
            {
                var input = work.Input;
                if (!input.Matches(cell.Repo)) throw new DbUpdateConcurrencyException("Подключение изменилось.");
                receipt = cell.Repo.SaveSharedCell(cell.Record, cell.Field, input.Expected, input.Value,
                                                  input.Collection, input.FieldType);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                lock (Sync)
                {
                    // За время ожидания в редакторе могли набрать продолжение.
                    Queues[path].Failed = true;
                    Failed.Add(Drafts[cell].Input with
                    {
                        FailedAt = error is DbUpdateConcurrencyException or PermissionDeniedException
                            ? null : Environment.TickCount64,
                    });
                    FinishCell(cell);
                }
                ReportFailure(error, path);
                continue;
            }
            bool removed;
            lock (Sync)
            {
                var latest = Drafts[cell];
                if (!ReferenceEquals(work, latest))
                {
                    Drafts[cell] = latest with { Input = latest.Input with { Expected = receipt.Value } };
                    continue;
                }
                FinishCell(cell);
                Posted[cell] = (work, receipt.Value);
                removed = Failed.RemoveAll(r => r.Section is null && r.Record == cell.Record && r.Field == cell.Field
                    && r.Collection == work.Input.Collection && r.FieldType == work.Input.FieldType
                    && r.BaseId == work.Input.BaseId && r.Path == path && r.User == work.Input.User
                    && r.Value == receipt.Value) != 0;
            }
            Dispatcher.UIThread.Post(() =>
            {
                if (removed) RecoveryChanged?.Invoke();
                cell.Repo.ForgetSharedCell(cell.Record, cell.Field);
                lock (Sync)
                {
                    if (!ReferenceEquals(Posted.GetValueOrDefault(cell).Draft, work)) return;
                    Posted.Remove(cell);
                }
                Applying = new(cell.Repo, cell.Record, cell.Field, receipt);
                try { work.Saved?.Invoke(receipt); }
                finally { Applying = null; }
            });
        }
    }

    private static async Task ReportSlowAsync(string path)
    {
        await Task.Delay(1000).ConfigureAwait(false);
        lock (Sync) if (!Queues.ContainsKey(path) || !Slow.Add(path)) return;
        Dispatcher.UIThread.Post(() =>
        {
            RecoveryChanged?.Invoke();
            DbErrors.Notify?.Invoke("Сохраняю изменения в базе. Введенный текст можно скопировать.");
        });
    }

    private static void ReportFailure(Exception error, string path)
    {
        var reason = error switch
        {
            DbUpdateConcurrencyException => "Запись, свойство или база изменились. Правка не сохранена.",
            PermissionDeniedException => "Нет прав на изменение записи. Правка не сохранена.",
            _ when DbHealthMonitor.IsBusyError(error) => "База занята. Правка не сохранена.",
            _ => "Нет подтверждения записи. Перед повтором проверьте значение в базе."
        };
        if (DbHealthMonitor.IsBusyError(error)) DbErrors.ReportBusy?.Invoke(path);
        else if (DbHealthMonitor.IsUnavailableError(error)) DbErrors.ReportFailure?.Invoke(path, error);
        Serilog.Log.Warning("Нет подтверждения правки в базе ({Kind})", error.GetType().Name);
        Dispatcher.UIThread.Post(() =>
        {
            RecoveryChanged?.Invoke();
            DbErrors.Notify?.Invoke(reason + " Откройте «Несохраненные правки» внизу окна.");
        });
    }

    internal static async Task<bool> ConfirmExitAsync(Window owner)
    {
        for (var i = 0; i < 10; i++)
        {
            lock (Sync) if (Queues.Count == 0 && SavingCards.Count == 0) break;
            await Task.Delay(100);
        }
        Recovery[] drafts;
        lock (Sync) drafts = Failed.Concat(SavingCards).Concat(Drafts.Values.Select(d => d.Input))
            .Where(r => r.User == CurrentUser.Key).ToArray();
        if (drafts.Length == 0) return true;
        var copy = await new ConfirmDialog(
            $"Изменений без подтверждения сохранения — {drafts.Length}. Черновики хранятся в памяти до выхода. " +
            "Скопировать их в буфер обмена перед выходом?", "Скопировать", "Не копировать").ShowDialog<bool>(owner);
        if (!copy)
            return await new ConfirmDialog("Выйти без копирования? Неподтвержденные правки могут пропасть.",
                                            "Выйти", "Остаться").ShowDialog<bool>(owner);
        try
        {
            var text = string.Join(Environment.NewLine, drafts.Select(item => $"{item.Address}\t{item.Value}"));
            if (owner.Clipboard is not { } clipboard) throw new InvalidOperationException();
            await clipboard.SetTextAsync(text);
        }
        catch (Exception)
        {
            return await new ConfirmDialog("Не удалось скопировать черновики. Выйти с потерей неподтвержденных изменений?",
                                            "Выйти", "Остаться").ShowDialog<bool>(owner);
        }
        return await new ConfirmDialog("Черновики скопированы. Вставьте их в документ и сохраните перед выходом. " +
            "После восстановления связи проверьте данные в базе. Выйти сейчас?", "Выйти", "Остаться").ShowDialog<bool>(owner);
    }
}
