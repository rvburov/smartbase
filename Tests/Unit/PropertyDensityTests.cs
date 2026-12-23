using SmartBase.Controls.DrawnGrid;
using Xunit;

namespace SmartBase.Tests.Unit;

/// <summary>Карточки свойств страницы записи идут за «Плотностью строк таблицы»: на 4 выше строки,
/// зазор растет вместе с плотностью, у компактной нет отступа по вертикали — иначе мультисписок и
/// связь (30) не вошли бы в карточку 32.</summary>
public class PropertyDensityTests
{
    [Theory]
    [InlineData(28, 32, 4, 0)]
    [InlineData(36, 40, 6, 3)]
    [InlineData(44, 48, 8, 3)]
    public void Card_follows_table_row_height(int row, double height, double gap, double padV)
    {
        var d = PropertySurface.Density(row);
        Assert.Equal((height, gap, padV), d);
        Assert.Equal(row + 4, d.Height);
        // Содержимое карточки (без рамки 1 и отступов) вмещает мультисписок и связь высотой 30.
        Assert.True(d.Height - 2 * (PropertySurface.BorderWidth + d.PadV) >= 30);
    }
}
