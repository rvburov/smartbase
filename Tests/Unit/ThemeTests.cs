using System.Globalization;
using System.Xml.Linq;
using SmartBase.Utils;

namespace SmartBase.Tests.Unit;

/// <summary>
/// Тема оформления: настройка хранит только отличие от стандарта (светлой), а палитра
/// Colors.axaml полна в обеих темах. Пропавший в темном словаре ключ молча подставил бы
/// светлый цвет, вписанный в кисть цвет не сменился бы вместе с темой.
/// </summary>
public sealed class ThemeTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    private sealed class FakeStore : ISettingsDatabase
    {
        private readonly Dictionary<string, string> _d = new();
        public bool Has(string key) => _d.ContainsKey(key);
        public string? Get(string key) => _d.GetValueOrDefault(key);
        public void Set(string key, string value) => _d[key] = value;
        public void Remove(string key) => _d.Remove(key);
        public IReadOnlyList<string> KeysWithPrefix(string prefix) =>
            [.. _d.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal))];
    }

    private static FakeStore Attach()
    {
        var store = new FakeStore();
        AppSettings.AttachStore(store);
        return store;
    }

    [Fact]
    public void Light_is_the_default_and_leaves_no_key()
    {
        var store = Attach();
        Assert.False(AppSettings.LoadThemeDark());
        AppSettings.SaveThemeDark(true);
        Assert.True(AppSettings.LoadThemeDark());
        Assert.Equal("dark", store.Get("theme"));
        AppSettings.SaveThemeDark(false);
        Assert.False(AppSettings.LoadThemeDark());
        Assert.False(store.Has("theme"));
    }

    [Fact]
    public void Unknown_value_reads_as_light()
    {
        Attach().Set("theme", "Dark mode");
        Assert.False(AppSettings.LoadThemeDark());
    }

    [Fact]
    public void Both_themes_define_the_same_colors()
    {
        var light = Theme("Default");
        var dark  = Theme("Dark");
        Assert.NotEmpty(light);
        Assert.Equal(light.Keys.Order(StringComparer.Ordinal), dark.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Every_brush_follows_a_theme_color()
    {
        var colors  = Theme("Default").Keys.ToHashSet(StringComparer.Ordinal);
        var brushes = Palette().Descendants().Where(e => e.Name.LocalName == "SolidColorBrush").ToList();
        Assert.NotEmpty(brushes);
        var wrong = brushes
            .Where(b => (string?)b.Attribute("Color") is not { } color
                     || !color.StartsWith("{DynamicResource ", StringComparison.Ordinal)
                     || !colors.Contains(color["{DynamicResource ".Length..^1]))
            .Select(b => (string?)b.Attribute(X + "Key"))
            .ToList();
        Assert.True(wrong.Count == 0, "Кисть не связана с цветом темы: " + string.Join(", ", wrong));
    }

    [Theory]
    [InlineData("ColorPrimaryText", "ColorBg")]
    [InlineData("ColorPrimaryText", "ColorSecondaryBg")]
    [InlineData("ColorPrimaryText", "ColorField")]
    [InlineData("ColorSecondaryText", "ColorBg")]
    [InlineData("ColorSelectedText", "ColorAccentLight")]
    [InlineData("ColorLink", "ColorAccentLight")]
    [InlineData("ColorOnAccentFill", "ColorAccentFill")]
    [InlineData("ColorOnDanger", "ColorRed")]
    [InlineData("ColorRed", "ColorRedLight")]
    [InlineData("ColorGreen", "ColorGreenLight")]
    [InlineData("ColorEventText", "ColorEventBg")]
    public void Text_is_readable_in_both_themes(string text, string back)
    {
        foreach (var name in new[] { "Default", "Dark" })
        {
            var theme = Theme(name);
            var (a, b) = (Luminance(theme[text]), Luminance(theme[back]));
            var contrast = (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
            Assert.True(contrast >= 4.5, $"{name}: {text} на {back} — контраст {contrast:F2}, нужно 4,5");
        }
    }

    private static double Luminance(string hex)
    {
        double Channel(int at)
        {
            var c = int.Parse(hex.AsSpan(hex.Length - 6 + at, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(0) + 0.7152 * Channel(2) + 0.0722 * Channel(4);
    }

    private static Dictionary<string, string> Theme(string key) =>
        Palette().Descendants()
            .Single(e => e.Name.LocalName == "ResourceDictionary" && (string?)e.Attribute(X + "Key") == key)
            .Elements().Where(e => e.Name.LocalName == "Color")
            .ToDictionary(e => (string)e.Attribute(X + "Key")!, e => e.Value.Trim(), StringComparer.Ordinal);

    private static XDocument Palette()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SmartBase.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return XDocument.Load(Path.Combine(dir.FullName, "Assets", "Styles", "Colors.axaml"));
    }
}
