using Avalonia;
using Avalonia.Controls;
using SmartBase.Core.Models;
using SmartBase.Database.Repositories;

namespace SmartBase.Controls.Dialogs;

/// <summary>
/// Единое окно «действие запрещено правами». Запрещенные пункты меню и кнопки остаются
/// доступными и объясняют причину по клику — иначе интерфейс молчит, и человек думает,
/// что программа сломалась (так же ведет себя замок у коллекции без права просмотра).
///
/// Текст — тот же, что у <see cref="PermissionDeniedException"/> (единый источник
/// формулировок), поэтому сообщение одинаково и при клике по пункту меню, и когда
/// операцию отбил репозиторий (право отозвали, пока меню было открыто).
/// </summary>
public static class PermissionNotice
{
    // В календаре и задачах выделение пересекает коллекции и базы. Проверяем
    // весь набор до первой записи, иначе отказ в конце оставит часть изменений.
    internal static bool CheckRecords(Visual anchor, PermAction action,
        IEnumerable<(ConstructorRepository? Repo, int? Collection)> targets)
    {
        foreach (var (repo, collection) in targets.Distinct())
        {
            if (repo is null || collection is not int id || !repo.CanView(id))
            {
                Show(anchor, PermAction.ViewCollection);
                return false;
            }
            if (repo.Permissions?.Can(action, id) == false)
            {
                Show(anchor, action);
                return false;
            }
        }
        return true;
    }

    // При переносе права источника и цели независимы, номера коллекций разных баз совпадают.
    internal static bool CanSaveIn(ConstructorRepository source, int? original,
        ConstructorRepository target, int? collection)
    {
        if (collection is int id && !target.CanView(id)) return false;
        if (original.HasValue)
        {
            if (ReferenceEquals(source, target) && original == collection) return true;
            if (source.Permissions?.Can(PermAction.DeleteRecord, original) == false) return false;
        }
        return (collection.HasValue || target.Permissions?.Can(PermAction.CreateCollection) != false)
            && target.Permissions?.Can(PermAction.CreateRecord, collection) != false;
    }

    // При отзыве прав нельзя автоматически отправлять черновик в соседнюю коллекцию.
    // Снимок структуры уже есть у формы. Смена прав не требует чтения с сетевого диска.
    internal static bool UpdateTargets(ComboBox combo, List<(string Name, int? Id, string Color)> targets,
        IReadOnlyList<DbCollection> all, ConstructorRepository source, int? original,
        ConstructorRepository target, bool changed)
    {
        var next = new List<(string Name, int? Id, string Color)>();
        if (all.Count == 0 && CanSaveIn(source, original, target, null))
            next.Add(("Без названия", null, "#007AFF"));
        foreach (var c in all)
            if (c.Id is int id && CanSaveIn(source, original, target, id))
                next.Add((c.Name, id, c.Color ?? "#8E8E93"));

        if (changed && targets.SequenceEqual(next)) return false;
        var index = combo.SelectedIndex;
        var selected = index >= 0 && index < targets.Count ? targets[index].Id : null;
        var restore = changed && targets.Count > 0;
        targets.Clear();
        targets.AddRange(next);
        combo.ItemsSource = targets.Select(c => TitleText.FirstLine(c.Name)).ToList();
        combo.SelectedIndex = restore ? targets.FindIndex(c => c.Id == selected)
            : targets.Count == 0 ? -1 : 0;
        return !restore || combo.SelectedIndex < 0;
    }

    // Модальное окно остается на экране во время обновления прав с другой машины.
    internal static void Watch(Window window, IEnumerable<ConstructorRepository> repositories, Action refresh)
    {
        var services = repositories.Select(r => r.Permissions).OfType<PermissionService>().Distinct().ToList();
        void Changed(object? sender, EventArgs e) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (window.IsVisible) refresh();
        });
        window.Opened += (_, _) =>
        {
            foreach (var service in services) service.Changed += Changed;
            refresh();
        };
        window.Closed += (_, _) =>
        {
            foreach (var service in services) service.Changed -= Changed;
        };
    }

    /// <summary>Показать причину отказа для действия (fire-and-forget: окно модальное,
    /// вызывающему ждать нечего).</summary>
    public static void Show(Visual? anchor, PermAction action) =>
        Show(anchor, new PermissionDeniedException(action).Message);

    /// <summary>Показать готовый текст отказа (например, из перехваченного исключения).</summary>
    public static void Show(Visual? anchor, string message)
    {
        if (TopLevel.GetTopLevel(anchor) is Window owner)
            _ = ConfirmDialog.Info(message).ShowDialog(owner);
    }

    /// <summary>
    /// Выполнить действие, если право есть; иначе — окно с причиной. Возвращает,
    /// выполнилось ли действие.
    /// </summary>
    public static bool Run(Visual? anchor, bool allowed, PermAction action, Action run)
    {
        if (!allowed)
        {
            Show(anchor, action);
            return false;
        }
        run();
        return true;
    }
}
