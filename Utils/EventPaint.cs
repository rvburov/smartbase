using System.Collections.Concurrent;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using SmartBase.Core.Models;

namespace SmartBase.Utils;

/// <summary>
/// Краски события: заливка плашки, она же под курсором, полоска у начала и текст. Один источник
/// для всех видов календаря и задач. Событие без своего цвета берет кисти палитры
/// (BrushEvent* в Colors.axaml), цвет коллекции смешивается с фоном темы: на светлой заливка
/// пастельная, а текст темнее цвета, на темной — наоборот.
/// </summary>
public sealed record EventPaint(IBrush Fill, IBrush Hover, IBrush Line, IBrush Text, IBrush OnLine)
{
    private static readonly ConcurrentDictionary<string, EventPaint> Cache = new(StringComparer.Ordinal);

    /// <summary>Краски по hex-цвету коллекции; пустой и «цвет по умолчанию» (<see cref="EventColors"/>) —
    /// событие без цвета.</summary>
    public static EventPaint For(string? hex)
    {
        var key = EventColors.Display(hex);
        if (key == EventColors.Grey || ColorTools.Parse(key) is not { } color) return Default;
        return Cache.GetOrAdd(key, _ => new EventPaint(
            new ImmutableSolidColorBrush(ColorTools.Blend(color, ColorTools.FillAlpha)),
            new ImmutableSolidColorBrush(ColorTools.Blend(color, ColorTools.FillAlphaStrong)),
            new ImmutableSolidColorBrush(color),
            new ImmutableSolidColorBrush(ColorTools.Ink(color)),
            OnBright(color)));
    }

    /// <summary>Полоска карточки задачи и ход коллекции: без своего цвета — серые, чтобы не спорить
    /// с синими чипами статуса.</summary>
    public static IBrush Stripe(string? hex) =>
        EventColors.Display(hex) == EventColors.Grey ? AppTheme.Brush("BrushSecondaryText") : For(hex).Line;

    private static EventPaint Default => new(
        AppTheme.Brush("BrushEventBg"), AppTheme.Brush("BrushEventHover"), AppTheme.Brush("BrushEventLine"),
        AppTheme.Brush("BrushEventText"), AppTheme.Brush("BrushOnDanger"));

    // Надпись на сплошном цвете: белая, на светлых (желтый, голубой) — темная.
    private static IBrush OnBright(Color c) =>
        0.299 * c.R + 0.587 * c.G + 0.114 * c.B > 170 ? Brushes.Black : Brushes.White;

    /// <summary>Тема сменилась — смеси с прежним фоном не годятся. Зовет <see cref="AppTheme"/>.</summary>
    internal static void Reset() => Cache.Clear();
}
