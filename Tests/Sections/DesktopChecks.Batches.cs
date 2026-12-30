using Avalonia.Controls;
using Microsoft.EntityFrameworkCore;
using SmartBase.Controls.Dialogs;
using SmartBase.Core;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Views;
using SmartBase.Views.ConstructorDb;

namespace SmartBase.Tests.Sections;

internal static partial class DesktopChecks
{
    // Работаем только с копией из текущего прогона. Подтверждаем удаление только
    // тех записей, номера которых получены после дублирования в этой же копии.
    private static async Task CheckQueuedSelections(MainWindow window,
        DatabaseManager db, int col, Action<string> phase)
    {
        const int size = 101;
        var repo = db.Constructor;
        var name = repo.GetCollection(col)!.Name;
        var ids = repo.GetRecordsPage(col, 0, size).Select(r => r.Id!.Value).ToArray();
        if (ids.Length != size) throw new Exception("Слишком мало строк для проверки очереди");
        var before = repo.CountRecords(col);
        var calendar = Field(window, "_calendarView")!;
        var tasks = Field(window, "_tasksView")!;
        var module = window.FindControl<ConstructorControllerView>("ConstructorModule")!;
        typeof(MainWindow).GetField("_currentConstructorDbId", Private)!.SetValue(window, db.DbId);
        module.OpenFrom(repo, col, name);
        await Until(() => module.CurrentCollectionId == col, "Открытие временной копии");

        static object Command(object view, string method, params object[] args) =>
            view.GetType().GetMethod(method, Private)!.Invoke(view, args)!;
        static BackgroundJob Waiting(string title) => BackgroundJobs.All.Single(j => j.Title == title && j.Waiting);
        TaskRecord TaskRow(int id) => new() { DbId = db.DbId, Id = id, CollectionId = col, CollectionName = name };
        CalendarRecord Event(int id) => new() { DbId = db.DbId, Id = id, CollectionId = col, CollectionName = name };
        async Task Confirm(Task action, string prefix)
        {
            await Until(() => action.IsCompleted || window.OwnedWindows.OfType<ConfirmDialog>().Any(d => d.IsVisible),
                "Подтверждение выбранных задач", 30);
            if (action.IsCompleted) { await action; throw new Exception("Пропущен диалог задач"); }
            var dlg = window.OwnedWindows.OfType<ConfirmDialog>().Single(w => w.IsVisible);
            if (dlg.FindControl<TextBlock>("MessageLabel")?.Text?.StartsWith(prefix, StringComparison.Ordinal) != true)
                throw new Exception("Неожиданное подтверждение задач");
            dlg.FindControl<Button>("ConfirmBtn")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        }

        using var first = await HeavyWorkQueue.Shared.EnterAsync("Проверка очереди", name, publish: false);
        var cancelled = (Task)Command(module, "DuplicateRecords", ids);
        var events = ids.Select(Event).ToList();
        var copies = (Task<List<CalendarRecord>>)Command(calendar, "BulkDuplicateWithProgress", events);
        var taskCopies = (Task)Command(tasks, "DuplicateTasksWithConfirm", ids.Select(TaskRow).ToList());
        await Confirm(taskCopies, "Вы дублируете 101 ");
        await Until(() => BackgroundJobs.All.Any(j => j.Waiting && j.Title == "Дублирование задач"),
            "Ожидание пакетной операции задач", 10);
        var rows = Waiting("Дублирование записей");
        var cal = Waiting("Дублирование записей календаря");
        var task = Waiting("Дублирование задач");
        if (rows.Stop is null || task.Stop is null || cal.Stop is null ||
            !cal.Detail.Contains(name) || !task.Detail.Contains(db.Name) || repo.CountRecords(col) != before)
            throw new Exception("Ожидающая команда уже изменила записи или потеряла описание");
        rows.Stop();
        task.Stop();
        await Task.WhenAll(cancelled, taskCopies).WaitAsync(TimeSpan.FromSeconds(20));
        if (copies.IsCompleted || repo.CountRecords(col) != before)
            throw new Exception("Пакет начался до освобождения очереди");
        first!.Dispose();
        var made = await copies.WaitAsync(TimeSpan.FromSeconds(90));
        var newIds = made.Select(c => c.Id!.Value).ToArray();
        if (newIds.Length != size || newIds.Distinct().Count() != size || newIds.Intersect(ids).Any() ||
            repo.CountRecords(col) != before + size)
            throw new Exception("Календарь не создал ожидаемый пакет копий");
        var delete = (Task)Command(tasks, "DeleteTasksWithConfirm", newIds.Select(TaskRow).ToList());
        await Confirm(delete, "Вы удаляете 101 ");
        await delete.WaitAsync(TimeSpan.FromSeconds(90));
        var data = db.Context.DbRecords.AsNoTracking().Where(r => r.CollectionId == col);
        if (data.Count() != before || data.Any(r => Enumerable.Contains(newIds, r.Id)) ||
            data.Count(r => Enumerable.Contains(ids, r.Id)) != size)
            throw new Exception("После удаления задач состав строк не совпал");
        Console.WriteLine($"batch table_cancel=1 tasks_cancel=1 calendar_copies={size} tasks_deleted={size}");
        phase("batch");
    }

    private static async Task CheckCompactQueue(MainWindow window, Workspace ws, Action<string> phase)
    {
        var db = ws.Mounted.Single(m => m.Name == "База 5");
        var entry = ws.Registry.GetAll().Single(d => d.Id == db.DbId);
        int col = db.Constructor.GetAllCollections().Single(c => c.Name == Orders).Id!.Value;
        var count = db.Constructor.CountRecords(col);
        int id = db.Constructor.MountedBaseId;
        Task Compact() => (Task)typeof(MainWindow).GetMethod("CompactConfirmedAsync", Private)!.Invoke(window, [db, entry])!;
        using var slot = await HeavyWorkQueue.Shared.EnterAsync("Проверка ожидания", db.Name, publish: false);
        var cancel = Compact();
        var waiting = BackgroundJobs.All.Single(j => j.Title == "Сжатие файла" && j.Waiting);
        if (waiting.Stop is null || ws.Get(db.DbId) != db) throw new Exception("Файл отключен до начала сжатия");
        waiting.Stop();
        await cancel.WaitAsync(TimeSpan.FromSeconds(15));
        if (ws.Get(db.DbId) != db) throw new Exception("Отмена ожидания отключила базу");
        slot!.Dispose();
        await Compact().WaitAsync(TimeSpan.FromSeconds(120));
        await Until(() => ws.Get(db.DbId) is { } manager && manager != db, "Возврат после сжатия");
        var after = ws.Get(db.DbId)!;
        if (after.Constructor.MountedBaseId != id || after.Constructor.CountRecords(col) != count ||
            BackgroundJobs.All.Any(j => j.Title == "Сжатие файла" && j.Failed))
            throw new Exception("Сбой при возврате файла после обслуживания");
        Console.WriteLine($"compact cancelled=1 completed=1 remounted=1 rows={count}");
        phase("compact");
    }
}
