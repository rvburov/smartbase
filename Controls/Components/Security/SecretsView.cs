using SmartBase.Database.Repositories;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using SmartBase.Controls.Dialogs;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Utils;
using static SmartBase.Controls.Widgets.SettingRows;

namespace SmartBase.Controls.Components.Security;

/// <summary>Менеджер паролей баз данных и подключений PostgreSQL. Значения паролей
/// не показывает; доступ и состояния строк определяет <see cref="SecretsInventory"/>.</summary>
public sealed class SecretsView : UserControl
{
    private readonly StackPanel _rows = new() { Spacing = 0, Margin = new Thickness(16, 0, 16, 32) };

    private Workspace? _workspace;

    public SecretsView() =>
        Content = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content                     = _rows,
        };

    /// <summary>
    /// База переименована окном настроек базы (шестеренка у пароля сервера PostgreSQL). Имя уже
    /// записано в реестр; переименовать смонтированную базу и перечитать сайдбары — дело главного
    /// окна.
    /// </summary>
    public event EventHandler<(int Id, string Name)>? DatabaseRenamed;

    /// <summary>Показать опись заново — при каждом заходе в раздел и при смене открытых баз.</summary>
    public void Show(Workspace? workspace)
    {
        _workspace = workspace;
        Build();
    }


    private IReadOnlyList<DatabaseManager> Databases => _workspace?.Mounted ?? [];

    // ── Опись ─────────────────────────────────────────────────────────────────

    private void Build()
    {
        var rows = _rows.Children;
        rows.Clear();

        var listing = SecretsInventory.Build(Collect(), DateTimeOffset.Now);


        // Над списком ничего нет: ни пояснения, ни сводки. Строки говорят сами за себя, а
        // объяснение каждой — в ее подсказке.
        if (!listing.Admin)
            rows.Add(Widgets.SettingRows.Row(SecretsInventory.NoAccessTitle,
                                             SecretsInventory.NoAccessText));
        else
            foreach (var entry in listing.Entries)
                Add(rows, Row(entry, entry.Status, ToneBrush(entry.Tone), Buttons(entry)));

    }

    /// <summary>
    /// Собрать то, из чего складывается опись. Решений здесь нет — только чтение: кто что видит,
    /// решает <see cref="SecretsInventory.Build"/>.
    /// </summary>
    private InventoryFacts Collect()
    {
        var registered = _workspace?.Registry.GetAll() ?? [];
        var databases  = new List<InventoryDatabase>();

        // Только ОТКРЫТЫЕ базы: у закрытой, недоступной или сжимаемой пароль лежит в файле,
        // который сейчас не читается, и менять его отсюда нечем.
        foreach (var manager in Databases)
        {
            // Базу отключили, пока она монтировалась: записи в реестре уже нет, и главное окно
            // вот-вот ее размонтирует.
            if (registered.FirstOrDefault(d => d.Id == manager.DbId) is not { } entry) continue;

            var permissions = manager.Permissions;

            databases.Add(new InventoryDatabase(
                manager.DbId, NameOf(manager), permissions.IsAdmin, entry.IsPostgres,
                entry.Path, entry.PgHost ?? "", entry.PgPort ?? PgConnectionInfo.DefaultPort,
                entry.PgDatabase ?? "", !string.IsNullOrEmpty(entry.PgPassword),
                permissions.HasPassword, permissions.PasswordAccessEnabled,
                permissions.LastPasswordUnlock));
        }

        return new InventoryFacts(databases);
    }

    private static string NameOf(DatabaseManager database) =>
        string.IsNullOrWhiteSpace(database.Name) ? "База данных" : database.Name;

    // ── Строка ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Строка секрета: иконка рода, название, состояние (одним цветом), путь настройки, путь
    /// хранения и кнопки, прижатые к правому краю. Статическая и без рабочего пространства —
    /// чтобы раскладку можно было померить безголовым стендом, не открывая ни одной базы.
    ///
    /// Подсказки у строки нет: все, что о секрете нужно знать в списке, стоит в самих строках.
    /// Плашка с объяснением требовала навести курсор и дождаться ее, а отвечала на вопрос, за
    /// которым сюда и приходят, — «куда идти менять».
    /// </summary>
    /// <param name="entry">Строка описи.</param>
    /// <param name="status">Состояние словами.</param>
    /// <param name="statusBrush">Цвет состояния.</param>
    /// <param name="buttons">Только те кнопки, что у строки есть: пустых мест под отсутствующие
    /// нет, и кнопки всех строк стоят у одного края.</param>
    public static Border Row(SecretEntry entry, string status, IBrush statusBrush,
                               IReadOnlyList<Button> buttons)
    {
        var title = new TextBlock
        {
            Classes      = { "title" },
            Text         = entry.Title,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var state = new TextBlock
        {
            Classes      = { "desc" },
            Text         = status,
            Foreground   = statusBrush,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        // Путь бывает длиннее строки — обрезается многоточием, а не переносится: строка списка
        // обязана оставаться строкой. Так же и путь настройки: он короче, но на узком окне
        // упирается в кнопки.
        TextBlock Line(string text) => new()
        {
            Classes      = { "desc" },
            Text         = text,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        return ListRow(Icon(KindIcon(entry.Kind), Ink("BrushSecondaryText", "#8E8E93")),
                       [title, state, Line(entry.Setup), Line(entry.Where)], buttons);
    }

    /// <summary>Иконка рода секрета.</summary>
    public static string KindIcon(SecretKind kind) => kind switch
    {
        SecretKind.DatabasePassword => "IconDatabase",
        SecretKind.PgPassword       => "IconServer",
        _                           => "IconKey",
    };

    private static IBrush ToneBrush(SecretTone tone) => tone switch
    {
        SecretTone.Good  => Ink("BrushGreen", "#34C759"),
        SecretTone.Alarm => Ink("BrushRed", "#FF3B30"),
        _                => Ink("BrushSecondaryText", "#8E8E93"),
    };

    /// <summary>
    /// Кнопки строки слева направо: шестеренка, ключ, корзина. Ключ и корзина — только там, где
    /// есть что показать и что убрать: корзина у пустого места удаляла бы ничто.
    /// </summary>
    private List<Button> Buttons(SecretEntry entry)
    {
        var id  = entry.Id;
        var set = entry.State == SecretState.Set;

        var buttons = new List<Button>();

        switch (entry.Kind)
        {
            case SecretKind.DatabasePassword:
                buttons.Add(Gear(set ? "Сменить пароль" : "Установить пароль",
                                 () => _ = SetDatabasePasswordAsync(id)));
                if (set) buttons.Add(Trash("Убрать пароль", () => _ = RemoveDatabasePasswordAsync(id)));
                break;

            case SecretKind.PgPassword:
                // Корзины нет: без пароля сервер пускает только по доверию к машине, и «убрать
                // пароль» здесь значило бы молча сломать подключение.
                buttons.Add(Gear("Настройки базы данных", () => _ = ServerSettingsAsync(id)));
                break;

        }

        return buttons;
    }

    private static Button Gear(string tip, Action click) => IconButton("IconSettings", tip, click);

    private static Button Trash(string tip, Action click) =>
        IconButton("IconTrash", tip, click, red: true);

    // ── Пароль базы ───────────────────────────────────────────────────────────

    private async Task SetDatabasePasswordAsync(int dbId)
    {
        if (VisualRoot is not Window win) return;
        if (await AdminDatabaseAsync(win, dbId) is not { } db) return;

        var password = await PasswordDialog.ForSet(NameOf(db), db.Permissions.HasPassword)
                                           .ShowDialog<string?>(win);

        if (!string.IsNullOrEmpty(password))
            await RunAdminAsync(win, db, p => p.SetPassword(password));

        Build();
    }

    private async Task RemoveDatabasePasswordAsync(int dbId)
    {
        if (VisualRoot is not Window win) return;
        if (await AdminDatabaseAsync(win, dbId) is not { } db) return;

        var yes = await new ConfirmDialog(
                SecretsInventory.RemovePasswordQuestion(NameOf(db), db.Permissions.PasswordAccessEnabled),
                confirmText: "Убрать")
            .ShowDialog<bool>(win);

        if (yes) await RunAdminAsync(win, db, p => p.RemovePassword());

        Build();
    }

    /// <summary>
    /// База, если она еще открыта и текущий пользователь все еще ее администратор. Строка могла
    /// провисеть на экране дольше, чем длилось админство: сосед понизил, базу отключили.
    /// </summary>
    private async Task<DatabaseManager?> AdminDatabaseAsync(Window win, int dbId)
    {
        var db = Databases.FirstOrDefault(d => d.DbId == dbId);

        if (db is not null && db.Permissions.IsAdmin) return db;

        await ConfirmDialog.Info(db is null
                ? "Эта база данных больше не открыта."
                : "Этим распоряжается только администратор базы данных, а вы им больше не являетесь.")
            .ShowDialog(win);

        Build();
        return null;
    }

    private readonly HashSet<DatabaseManager> _saving = [];

    private async Task RunAdminAsync(Window win, DatabaseManager db, Action<PermissionService> action)
    {
        if (!ReferenceEquals(_workspace?.Get(db.DbId), db) || !_saving.Add(db)) return;
        try
        {
            var result = await db.Permissions.RunIsolatedAsync(db.Constructor.MountedBaseId, p =>
            {
                if (!p.IsAdmin) return false;
                action(p);
                return true;
            }, write: true);
            if (!ReferenceEquals(_workspace?.Get(db.DbId), db)) return;
            result.Apply(true);
            if (!result.Value && win.IsVisible)
                await ConfirmDialog.Info("Права администратора отозваны.").ShowDialog(win);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            DbErrors.HandleRead(error, db.Path);
            DbErrors.Notify?.Invoke("Нет подтверждения изменения пароля. Проверьте состояние базы перед повтором.");
        }
        finally { _saving.Remove(db); }
    }

    // ── Пароль сервера PostgreSQL ─────────────────────────────────────────────

    /// <summary>
    /// Окно настроек базы — то же, что открывает шестеренка в «Управлении базой данных»: пароль
    /// сервера меняется вместе с пробой подключения, и вторая, урезанная форма ввода здесь
    /// разошлась бы с той при первой же правке. Сжатия и сведений о файле у серверной базы нет.
    /// </summary>
    private async Task ServerSettingsAsync(int dbId)
    {
        if (VisualRoot is not Window win || _workspace is not { } workspace) return;
        if (await AdminDatabaseAsync(win, dbId) is not { } db) return;

        if (workspace.Registry.GetAll().FirstOrDefault(d => d.Id == dbId && d.IsPostgres) is not { } entry)
        {
            Build();
            return;
        }

        // canManage: права администратора базы уже проверены выше (AdminDatabaseAsync) —
        // сюда без них не попасть.
        var result = await new DbSettingsDialog(entry, storage: null, canMaintain: false,
                                                canManage: true, onCompact: null)
            .ShowDialog<DbSettingsResult?>(win);

        if (result?.NewName is { } newName)
        {
            workspace.Registry.Rename(dbId, newName);
            DatabaseRenamed?.Invoke(this, (dbId, newName));
        }

        // База открыта — переподключать ее не нужно: новый пароль уже проверен пробой в окне и
        // пригодится при следующем открытии.
        if (result?.NewPgPassword is { } password)
            workspace.Registry.UpdatePgPassword(dbId, password);

        Build();
    }

}
