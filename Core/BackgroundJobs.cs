namespace SmartBase.Core;

/// <summary>Одна долгая работа, идущая в фоне.</summary>
/// <param name="Id">Ключ работы: повторный отчет с тем же ключом обновляет ее, а не заводит вторую.</param>
/// <param name="Title">Что делается — «Чтение документов», «Обновление базы «Архив»».</param>
/// <param name="Detail">Подробности одной строкой — числа, оценка времени, чей это раздел.</param>
/// <param name="Done">Сделано; 0 при неизвестном объеме.</param>
/// <param name="Total">Всего; 0 — объем неизвестен, полоса не рисуется.</param>
/// <param name="Failed">Работа сорвалась — значок краснеет.</param>
/// <param name="Stop">Чем остановить; null — остановить нельзя.</param>
/// <param name="Icon">Ключ иконки общего набора; null — строка без отдельной иконки.</param>
public sealed record BackgroundJob(
    string  Id,
    string  Title,
    string  Detail,
    int     Done,
    int     Total,
    bool    Failed,
    Action? Stop,
    string? Icon = null,
    bool Waiting = false,
    bool Finished = false);

/// <summary>
/// Реестр идущих фоновых работ — один на приложение.
///
/// Заведен потому, что долгая фоновая работа перестала быть делом одного экрана. Чтение
/// документов человек запускает в библиотеке, а уходит из нее сразу же — и дальше ход работы
/// виден только там, где ее нет. Значок в панели разделов решает это: он появляется, пока
/// что-то идет, и показывает, что именно, из любого раздела.
///
/// <b>Реестр не знает про Avalonia</b> — сюда отчитываются службы из <c>Database/</c>, которым
/// про интерфейс знать нечего. Подписчик (панель разделов) сам уходит в UI-поток.
///
/// Подключение и обновление баз, тяжелые команды и их очередь видны
/// в общей панели. Для долгих операций, начатых пользователем, сохраняем
/// последние результаты. Сообщение о сбое остается до снятия пользователем
/// или повторного запуска под тем же ключом.
/// </summary>
public static class BackgroundJobs
{
    private static readonly object Lock = new();
    private static readonly Dictionary<string, BackgroundJob> Jobs = new(StringComparer.Ordinal);

    // Словарь повторно занимает освободившиеся позиции. Порядок выдачи и время
    // завершения храним явно, чтобы новый результат не вытеснил сам себя.
    private static readonly Dictionary<string, long> Order = new(StringComparer.Ordinal);
    private static long _sequence;

    /// <summary>Список работ изменился. Приходит с ЛЮБОГО потока — подписчик маршалит сам.</summary>
    public static event Action? Changed;

    /// <summary>В начале идут активные операции, затем очередь и результаты.</summary>
    public static IReadOnlyList<BackgroundJob> All
    {
        get { lock (Lock) return [.. Jobs.Values.OrderBy(j => j.Finished ? 3 : j.Failed ? 2 : j.Waiting ? 1 : 0)
                                    .ThenBy(j => j.Finished ? -Order[j.Id] : Order[j.Id])]; }
    }

    /// <summary>Есть ли что показать в меню, включая результаты.</summary>
    public static bool Any { get { lock (Lock) return Jobs.Count > 0; } }

    /// <summary>Сорвалась ли какая-нибудь из идущих работ.</summary>
    public static bool AnyFailed { get { lock (Lock) return Jobs.Values.Any(j => j.Failed); } }

    /// <summary>
    /// Общая доля готовности по всем работам: сумма сделанного к сумме всего. Работы с
    /// неизвестным объемом в счет не идут — иначе одна такая обнулила бы полосу у остальных.
    /// Возвращает null, когда мерить нечего: кольцо тогда просто серое.
    /// </summary>
    public static double? Progress()
    {
        lock (Lock)
        {
            long done = 0;
            long all  = 0;
            foreach (var j in Jobs.Values)
            {
                if (j.Total <= 0) continue;
                done += Math.Clamp(j.Done, 0, j.Total);
                all  += j.Total;
            }
            return all > 0 ? done / (double)all : null;
        }
    }

    /// <summary>Завести работу или обновить уже заведенную с тем же ключом.</summary>
    public static void Report(string id, string title, string detail,
                              int done = 0, int total = 0, Action? stop = null, string? icon = null, bool waiting = false)
    {
        var job = new BackgroundJob(id, title, detail, done, total, false, stop, icon, waiting);
        lock (Lock)
        {
            if (Jobs.GetValueOrDefault(id) == job) return;
            if (!Jobs.ContainsKey(id)) Order[id] = ++_sequence;
            Jobs[id] = job;
        }
        NotifyChanged();
    }

    // Сохраняем последние результаты явно заказанных операций. История не удерживает
    // делегаты, репозитории или окна. Не вытесняем непрочитанные сообщения об ошибках.
    internal static void Complete(string id, string title, string detail, string? icon)
    {
        lock (Lock)
        {
            Order[id] = ++_sequence;
            Jobs[id] = new(id, title, detail, 0, 0, false, null, icon, Finished: true);
            while (Jobs.Values.Count(j => j.Finished) > 10)
            {
                var oldest = Jobs.Values.Where(j => j.Finished).MinBy(j => Order[j.Id])!.Id;
                Jobs.Remove(oldest);
                Order.Remove(oldest);
            }
        }
        NotifyChanged();
    }

    /// <summary>
    /// Работа сорвалась. Остается в списке — иначе человек не узнал бы, почему она кончилась;
    /// уходит по <see cref="Finish"/>, когда о ней прочитали (ссылка «Убрать» в панели фоновых
    /// работ), или при следующем запуске: <see cref="Report"/> с тем же ключом заменяет ее идущей.
    /// </summary>
    public static void Fail(string id, string title, string detail, string? icon = null)
    {
        lock (Lock)
        {
            Order[id] = ++_sequence;
            Jobs[id] = new BackgroundJob(id, title, detail, 0, 0, true, null, icon);
        }
        NotifyChanged();
    }

    /// <summary>Убрать работу из списка — закончилась сама, остановлена или о сбое прочитали.</summary>
    public static void Finish(string id)
    {
        bool removed;
        lock (Lock)
        {
            removed = Jobs.Remove(id);
            Order.Remove(id);
        }
        if (removed) NotifyChanged();
    }

    private static void NotifyChanged()
    {
        // Ошибка уже закрытой панели не должна прерывать выдачу места в очереди
        // или обрывать операцию перед сохранением данных.
        if (Changed is not { } changed) return;
        foreach (var handler in Delegate.EnumerateInvocationList(changed))
            try { handler(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { Serilog.Log.Warning(ex, "Не удалось обновить список фоновых работ"); }
    }

    internal static async Task<T> ObserveAsync<T>(Task<T> task, string title, string target)
    {
        if (task.IsCompleted) return await task.ConfigureAwait(false);
        using var timer = new CancellationTokenSource();
        if (await Task.WhenAny(task, Task.Delay(600, timer.Token)).ConfigureAwait(false) == task)
        {
            timer.Cancel();
            return await task.ConfigureAwait(false);
        }
        var id = $"service:{Guid.NewGuid():N}";
        Report(id, title, target);
        try { return await task.ConfigureAwait(false); }
        finally { Finish(id); }
    }
}
