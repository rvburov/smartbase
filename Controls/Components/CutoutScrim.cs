using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering;

namespace SmartBase.Controls.Components;

/// <summary>Вырез в затемнении: прямоугольник в координатах затемнения и скругление его углов.</summary>
public readonly record struct ScrimCutout(Rect Rect, double Radius);

/// <summary>
/// Затемнение с вырезами: полупрозрачная заливка на всю свою площадь, кроме вырезов. Вырезы не
/// затемнены и пропускают нажатия к тому, что под ними; остальное нажатие ловит само затемнение.
/// Пока открыт поиск по данным, так затемнено все главное окно вместе с полосой заголовка и местом
/// кнопок окна, кроме поля поиска (MainWindow, SearchScrim; вырез отдает AppTitleBar).
/// </summary>
public sealed class CutoutScrim : Control, ICustomHitTest
{
    public static readonly StyledProperty<IBrush?> BackgroundProperty =
        Border.BackgroundProperty.AddOwner<CutoutScrim>();

    static CutoutScrim() => AffectsRender<CutoutScrim>(BackgroundProperty);

    public IBrush? Background
    {
        get => GetValue(BackgroundProperty);
        set => SetValue(BackgroundProperty, value);
    }

    /// <summary>Вырезы в координатах затемнения. Спрашиваются при каждой отрисовке и нажатии:
    /// поле поиска двигается вместе с шириной окна. Сдвинулись — <see cref="Refresh"/>.</summary>
    public Func<Visual, IReadOnlyList<ScrimCutout>>? Cutouts { get; set; }

    /// <summary>Перерисовать: вырезы сдвинулись.</summary>
    public void Refresh() => InvalidateVisual();

    private IReadOnlyList<ScrimCutout> Holes() => Cutouts?.Invoke(this) ?? [];

    public override void Render(DrawingContext context)
    {
        if (Background is not { } brush) return;
        // Заливка с вырезами одной фигурой: чет-нечет оставляет пустым то, что внутри выреза.
        var geometry = new StreamGeometry();
        using (var figure = geometry.Open())
        {
            figure.SetFillRule(FillRule.EvenOdd);
            Outline(figure, new Rect(Bounds.Size), 0);
            foreach (var hole in Holes())
                if (hole.Rect.Width > 0 && hole.Rect.Height > 0) Outline(figure, hole.Rect, hole.Radius);
        }
        context.DrawGeometry(brush, null, geometry);
    }

    public bool HitTest(Point point)
    {
        if (!new Rect(Bounds.Size).Contains(point)) return false;
        foreach (var hole in Holes())
            if (hole.Rect.Contains(point)) return false;
        return true;
    }

    // Контур прямоугольника со скругленными углами.
    private static void Outline(StreamGeometryContext figure, Rect rect, double radius)
    {
        radius = Math.Max(0, Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2));
        if (radius == 0)
        {
            figure.BeginFigure(rect.TopLeft, true);
            figure.LineTo(rect.TopRight);
            figure.LineTo(rect.BottomRight);
            figure.LineTo(rect.BottomLeft);
            figure.EndFigure(true);
            return;
        }
        var corner = new Size(radius, radius);
        figure.BeginFigure(new Point(rect.Left + radius, rect.Top), true);
        figure.LineTo(new Point(rect.Right - radius, rect.Top));
        figure.ArcTo(new Point(rect.Right, rect.Top + radius), corner, 0, false, SweepDirection.Clockwise);
        figure.LineTo(new Point(rect.Right, rect.Bottom - radius));
        figure.ArcTo(new Point(rect.Right - radius, rect.Bottom), corner, 0, false, SweepDirection.Clockwise);
        figure.LineTo(new Point(rect.Left + radius, rect.Bottom));
        figure.ArcTo(new Point(rect.Left, rect.Bottom - radius), corner, 0, false, SweepDirection.Clockwise);
        figure.LineTo(new Point(rect.Left, rect.Top + radius));
        figure.ArcTo(new Point(rect.Left + radius, rect.Top), corner, 0, false, SweepDirection.Clockwise);
        figure.EndFigure(true);
    }
}
