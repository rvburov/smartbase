using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;

namespace SmartBase.Utils;

/// <summary>
/// Тема оформления: светлая или темная. Ставит <see cref="Application.RequestedThemeVariant"/>,
/// а цвета обеих тем лежат в словарях Assets/Styles/Colors.axaml. Кисти там общие и меняют свой
/// Color сами, поэтому все, что ссылается на кисть — в разметке или в коде, — перекрашивается
/// без пересборки. Виды, которые считают цвет в C# (события календаря, цвет строки таблицы),
/// слушают <see cref="Changed"/> и пересобираются — так же, как на смену шрифта
/// (<see cref="FontScale"/>). Хранение — в <see cref="AppSettings"/>.
/// </summary>
public static class AppTheme
{
    /// <summary>Темная тема включена.</summary>
    public static bool IsDark { get; private set; }

    /// <summary>Фон темы — с ним смешиваются цвета коллекций (<see cref="ColorTools.Blend"/>).</summary>
    public static Color Background { get; private set; } = Colors.White;

    /// <summary>Отметка вида: размер шрифта и тема, с которыми он отрисован. Вид, которого не было в
    /// дереве при смене, сверяет ее при возвращении и пересобирается.</summary>
    public static (int FontDelta, bool Dark) Stamp => (FontScale.Delta, IsDark);

    /// <summary>Тема сменилась, ресурсы уже новые — видам, считающим цвет в C#, пора пересобраться.</summary>
    public static event Action? Changed;

    /// <summary>Старт: применить сохраненную тему. Вызывать после AppSettings.AttachStore.</summary>
    public static void Init() => Apply(AppSettings.LoadThemeDark());

    /// <summary>Выбрать тему, сохранить и применить вживую.</summary>
    public static void Set(bool dark)
    {
        if (dark == IsDark) return;
        AppSettings.SaveThemeDark(dark);
        Apply(dark);
    }

    /// <summary>Применить без сохранения (заставка до открытия app.db, стенды).</summary>
    public static void Apply(bool dark)
    {
        var changed = dark != IsDark;
        IsDark = dark;
        if (Application.Current is { } app)
        {
            // Кеши смешанных цветов и раскладок сбрасываются ДО смены варианта: рисованные таблицы
            // перечитывают токены прямо по ней и взяли бы краски прежней темы.
            var variant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            Background = app.TryGetResource("ColorBg", variant, out var bg) && bg is Color color ? color : Colors.White;
            ColorTools.Reset();
            EventPaint.Reset();
            app.RequestedThemeVariant = variant;   // и без смены IsDark: у нового Application он свой
        }
        if (changed) Changed?.Invoke();
    }

    /// <summary>Тень темы по ключу (Shadow* в Colors.axaml).</summary>
    public static BoxShadows Shadow(string key) =>
        Application.Current is { } app && app.TryGetResource(key, app.ActualThemeVariant, out var found) && found is BoxShadows shadow
            ? shadow
            : default;

    /// <summary>Кисть палитры по ключу. Одна на приложение: держать ее в поле можно, копировать
    /// нельзя — копия не сменит цвет вместе с темой.</summary>
    public static IBrush Brush(string key) =>
        Application.Current is { } app && app.TryGetResource(key, app.ActualThemeVariant, out var found) && found is IBrush brush
            ? brush
            : Brushes.Transparent;
}
