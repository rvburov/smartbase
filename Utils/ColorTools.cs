using System.Collections.Concurrent;
using Avalonia.Media;
using SmartBase.Core.Models;

namespace SmartBase.Utils;

/// <summary>
/// Превращение hex-цвета из <see cref="AppPalette"/> в кисти для отрисовки.
///
/// Две задачи. Первая — общая арифметика «пастель/насыщенный»: насыщенный
/// <c>#FF3B30</c> нельзя лить в фон строки, под ним не читается текст, поэтому фон
/// смешивается с фоном темы, а текст затемняется (на темной теме осветляется). Раньше обе формулы были скопированы в
/// пять файлов календаря — здесь их единственный экземпляр.
///
/// Вторая — <b>кеш кистей</b>. Виртуализованная таблица перебирает ячейки на каждой
/// прокрутке; <c>new SolidColorBrush(...)</c> на ячейку — мусор в куче и лишние
/// перерисовки. Кисти неизменяемы и переиспользуются между строками.
/// </summary>
public static class ColorTools
{
    // Насыщенность фоновой заливки. Значения — те же, что исторически стоят в календаре:
    // 40 — спокойный фон, 90 — заметный.
    public const byte FillAlpha       = 40;
    public const byte FillAlphaStrong = 90;

    private static readonly ConcurrentDictionary<string, IBrush> FillCache   = new();
    private static readonly ConcurrentDictionary<string, IBrush> StrongCache = new();
    private static readonly ConcurrentDictionary<string, IBrush> TextCache   = new();
    private static readonly ConcurrentDictionary<string, IBrush> SolidCache  = new();

    /// <summary>
    /// Приглушенная заливка под текст. ПОЛУПРОЗРАЧНАЯ намеренно: в таблице она ложится
    /// поверх подсветки наведения и выделения строки/колонки, и прозрачность дает
    /// естественное смешение вместо «цвет закрыл выделение». На пустом фоне выглядит так же,
    /// как Blend с тем же alpha, — и на светлой теме, и на темной.
    /// </summary>
    public static IBrush? Fill(string? hex) =>
        Cached(FillCache, hex, c => new SolidColorBrush(Color.FromArgb(FillAlpha, c.R, c.G, c.B)));

    /// Заметная заливка — тот же принцип, выше насыщенность.
    public static IBrush? FillStrong(string? hex) =>
        Cached(StrongCache, hex, c => new SolidColorBrush(Color.FromArgb(FillAlphaStrong, c.R, c.G, c.B)));

    /// Цвет текста: на светлой теме темнее исходного, на темной светлее — сам цвет на своей
    /// заливке читается плохо.
    public static IBrush? Text(string? hex) =>
        Cached(TextCache, hex, c => new SolidColorBrush(Ink(c)));

    /// Цвет как есть — для полосок, точек и чипов, где нужна полная насыщенность.
    public static IBrush? Solid(string? hex) =>
        Cached(SolidCache, hex, c => new SolidColorBrush(c));

    /// Затемнение (по умолчанию до 60 % яркости) — насыщенный цвет для текста и обводок.
    public static Color Darken(Color c, double f = 0.6)
        => Color.FromArgb(c.A, (byte)(c.R * f), (byte)(c.G * f), (byte)(c.B * f));

    /// Осветление: доля f до белого.
    public static Color Lighten(Color c, double f = 0.6) => Mix(Colors.White, c, f);

    /// Насыщенный цвет текста под тему: на светлой темнее исходного, на темной светлее.
    public static Color Ink(Color c) => AppTheme.IsDark ? Lighten(c) : Darken(c);

    /// Смешивание с фоном темы: прозрачность «запекается» в цвет, поэтому слои под
    /// плашкой (линии сетки, чередование) сквозь нее не просвечивают.
    public static Color Blend(Color c, byte alpha) => Mix(c, AppTheme.Background, alpha / 255.0);

    private static Color Mix(Color over, Color under, double a) => Color.FromRgb(
        (byte)(over.R * a + under.R * (1 - a)),
        (byte)(over.G * a + under.G * (1 - a)),
        (byte)(over.B * a + under.B * (1 - a)));

    /// Тема сменилась: цвет текста зависит от нее. Зовет AppTheme.
    internal static void Reset() => TextCache.Clear();

    /// Разбор hex с защитой от мусора в БД: неразбираемое значение = «нет цвета»,
    /// а не исключение посреди отрисовки строки.
    public static Color? Parse(string? hex) =>
        AppPalette.IsHex(hex) && Color.TryParse(hex, out var c) ? c : null;

    private static IBrush? Cached(ConcurrentDictionary<string, IBrush> cache, string? hex, Func<Color, IBrush> make)
    {
        if (!AppPalette.IsHex(hex)) return null;
        return cache.GetOrAdd(hex!, key => Color.TryParse(key, out var c) ? make(c) : Brushes.Transparent);
    }
}
