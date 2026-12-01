using Avalonia.Input;
using SmartBase.Core.Models;
using SmartBase.Settings;
using SmartBase.Utils;

namespace SmartBase.Tests.Unit;

/// <summary>Снятый раздел заметок отсутствует в интерфейсе, его старые настройки остаются архивом.</summary>
public sealed class RemovedNotesCompatibilityTests
{
    [Fact]
    public void Notes_are_absent_from_navigation_settings_guide_and_shortcut_actions()
    {
        Assert.DoesNotContain(ViewCatalog.Navigation, item => item.Key == "notes");
        Assert.Null(SettingsRegistry.FindByKey("notes"));
        Assert.DoesNotContain(GuideRegistry.All, page => page.Id == "notes" || page.File == "notes.md");
        Assert.DoesNotContain(ShortcutActions.All, action =>
            action.Id.StartsWith("notes.", StringComparison.Ordinal)
            || action.Id.StartsWith("notesTree.", StringComparison.Ordinal));
    }

    [Fact]
    public void Retired_notes_startup_falls_back_without_overwriting_the_saved_value()
    {
        var store = new Store();
        AppSettings.AttachStore(store);
        store.Set("startupModule", "notes");

        var startup = AppSettings.LoadStartupModule();

        Assert.Equal(AppSettings.StartupModuleDefault, startup);
        Assert.Contains(ViewCatalog.Navigation, item => item.Key == startup);
        Assert.Equal("notes", store.Get("startupModule"));
    }

    [Fact]
    public void Archived_note_settings_are_kept_but_their_shortcuts_are_inactive()
    {
        var store = new Store();
        AppSettings.AttachStore(store);
        var archived = new Dictionary<string, string>
        {
            ["notesVault"] = "/fixture/vault",
            ["notesLastFile"] = "Папка/План.md",
            ["notesViewMode"] = "source",
            ["notesSort"] = "desc",
            ["shortcut.notes.bold"] = "Ctrl+Alt+B",
            ["shortcut.notesTree.rename"] = "Ctrl+Alt+F2",
        };
        foreach (var (key, value) in archived) store.Set(key, value);
        store.Set("shortcut.table.copy", "Ctrl+Alt+C");
        string[] unknown =
        [
            "shortcut.table.fromOldVersion", "shortcut.notesFuture.command",
            "shortcut.notesTreeFuture.command", "shortcut.notes",
        ];
        foreach (var key in unknown) store.Set(key, "Ctrl+J");

        var removed = AppSettings.RemoveOrphanShortcutSettings(
            ShortcutActions.All.Where(action => action.Rebindable).Select(action => action.Id));
        ShortcutSettings.Init();

        Assert.Equal(unknown.Length, removed);
        foreach (var (key, value) in archived) Assert.Equal(value, store.Get(key));
        foreach (var key in unknown) Assert.Null(store.Get(key));
        Assert.True(ShortcutSettings.IsCustomized("table.copy"));
        Assert.True(ShortcutSettings.Matches("table.copy", Key.C, KeyModifiers.Control | KeyModifiers.Alt));
        Assert.False(ShortcutSettings.IsCustomized("notes.bold"));
        Assert.False(ShortcutSettings.IsCustomized("notesTree.rename"));
        Assert.Empty(ShortcutSettings.GesturesFor("notes.bold"));
        Assert.Empty(ShortcutSettings.GesturesFor("notesTree.rename"));
        Assert.False(ShortcutSettings.Matches("notes.bold", Key.B, KeyModifiers.Control | KeyModifiers.Alt));
    }

    private sealed class Store : ISettingsDatabase
    {
        private readonly Dictionary<string, string> _values = [];
        public bool Has(string key) => _values.ContainsKey(key);
        public string? Get(string key) => _values.GetValueOrDefault(key);
        public void Set(string key, string value) => _values[key] = value;
        public void Remove(string key) => _values.Remove(key);
        public IReadOnlyList<string> KeysWithPrefix(string prefix) =>
            _values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToList();
    }
}
