using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using SmartBase.Controls.DrawnGrid;
using SmartBase.Utils;

namespace SmartBase.Views.ConstructorDb;

/// <summary>Первый кадр до получения схемы. У этой сетки нет записей и редакторов.
/// Число строк ограничено высотой окна. Имена неизвестных полей и номера не угадываем.</summary>
public sealed class OpeningTable : Control
{
    public override void Render(DrawingContext context)
    {
        var s = SurfaceStyle.Load(this, ConstructorSettings.RowHeightResourceKey);
        var pitch = s.RowHeight + s.LineWidth;
        var area = new Rect(Bounds.Size);
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        const double number = 60, column = 200;
        context.FillRectangle(s.Bg, area);
        context.FillRectangle(s.InactiveBg, new Rect(0, 0, area.Width, s.RowHeight));
        for (double x = number; x < area.Width; x += column)
            context.DrawLine(s.Separator, new(x, 0), new(x, area.Height));
        s.DrawText(context, "№", new(0, 0, number, s.RowHeight), s.Secondary, "secondary",
                   TextAlignment.Center, 1, s.LineHeight, 0, false, true, scale);
        for (double y = 0; y < area.Height; y += pitch)
        {
            var edge = y + s.RowHeight;
            context.DrawLine(s.Separator, new(0, edge), new(area.Width, edge));
            s.DrawText(context, y == 0 ? "Название" : "Загрузка…", new(number, y, column, s.RowHeight),
                       s.Secondary, "secondary", TextAlignment.Left, 1, s.LineHeight, 8, false, true, scale);
        }
    }
}
