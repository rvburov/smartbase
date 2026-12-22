using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using SmartBase.Controls.Behaviors;
using SmartBase.Core.Models;

namespace SmartBase.Views.ConstructorDb;

/// <summary>
/// Поле записей «Списка» и «Карточек»: каждая запись стоит на своем месте по номеру
/// (<see cref="IndexProperty"/>) — ряд <c>номер / Columns</c> высотой <see cref="Pitch"/>, ячейка
/// <c>номер % Columns</c>. Высота поля — все ряды коллекции, а дочерних элементов только видимые.
/// Прокрутка меняет номер у вышедших за экран элементов, остальные не перекладываются заново.
///
/// Линии — разделитель под строкой списка и рамку карточки — рисует само поле поверх записей, как
/// таблица свои: в один экранный пиксель (<see cref="LineMetrics.PhysTarget"/>) по сетке пикселей
/// экрана при любом масштабе приложения и мониторе. Рамка (Border) записи задает только цвет
/// (BorderBrush из стилей: обычный, выделенный, под указателем), своей толщины у нее нет: при
/// масштабе 90 % или 125 % граница записи попадает между пикселями, и линия Border расплывалась бы
/// на два пикселя.
/// </summary>
internal sealed class ViewWindowPanel : Panel
{
    public static readonly AttachedProperty<int> IndexProperty =
        AvaloniaProperty.RegisterAttached<ViewWindowPanel, Control, int>("Index");

    static ViewWindowPanel() => AffectsParentArrange<ViewWindowPanel>(IndexProperty);

    public static void SetIndex(Control control, int index) => control.SetValue(IndexProperty, index);
    public static int GetIndex(Control control) => control.GetValue(IndexProperty);

    private readonly LinesLayer _lines;

    public ViewWindowPanel()
    {
        _lines = new LinesLayer(this) { IsHitTestVisible = false, ZIndex = int.MaxValue };
        Children.Add(_lines);
    }

    public double Pitch { get; private set; } = 38;
    public int Columns { get; private set; } = 1;
    public int Lines { get; private set; }

    /// <summary>Рамка вокруг каждой записи с этим радиусом (карточки); null — линия под строкой (список).</summary>
    public CornerRadius? Outline { get; set; }

    public void Set(double pitch, int columns, int lines)
    {
        if (pitch == Pitch && columns == Columns && lines == Lines) return;
        Pitch = pitch;
        Columns = Math.Max(1, columns);
        Lines = Math.Max(0, lines);
        InvalidateMeasure();
    }

    /// <summary>Убрать все записи; слой линий остается.</summary>
    public void ClearRecords()
    {
        Children.Clear();
        Children.Add(_lines);
    }

    /// <summary>Перерисовать линии: прокрутка сдвинула поле относительно пикселей экрана или у
    /// записи сменился цвет рамки.</summary>
    public void InvalidateLines() => _lines.InvalidateVisual();

    private double Slot(double width) => double.IsInfinity(width) ? 0 : width / Columns;

    protected override Size MeasureOverride(Size availableSize)
    {
        var slot = new Size(Slot(availableSize.Width), Pitch);
        foreach (var child in Children)
            if (child.IsVisible && !ReferenceEquals(child, _lines)) child.Measure(slot);
        return new Size(double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width, Lines * Pitch);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var width = Slot(finalSize.Width);
        foreach (var child in Children)
        {
            if (!child.IsVisible) continue;
            if (ReferenceEquals(child, _lines))
            {
                child.Arrange(new Rect(finalSize));
                continue;
            }
            var index = GetIndex(child);
            child.Arrange(new Rect(index % Columns * width, index / Columns * Pitch, width, Pitch));
        }
        _lines.InvalidateVisual();
        return finalSize;
    }

    /// <summary>Слой поверх записей: линии по сетке пикселей экрана.</summary>
    private sealed class LinesLayer : Control
    {
        private readonly ViewWindowPanel owner;

        public LinesLayer(ViewWindowPanel owner)
        {
            this.owner = owner;
            // Кисти темы меняют цвет на месте: нарисованное раньше осталось бы прежнего цвета.
            ActualThemeVariantChanged += (_, _) => InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            if (TopLevel.GetTopLevel(this) is not { } top || this.TransformToVisual(top) is not { } m) return;
            var rs = top.RenderScaling;
            // Сколько пикселей экрана в единице поля (масштаб приложения и монитора) и где начало поля.
            var (sx, sy) = (m.M11 * rs, m.M22 * rs);
            var (ox, oy) = (m.M31 * rs, m.M32 * rs);
            if (sx <= 0 || sy <= 0) return;
            double SnapX(double x) => (Math.Round(ox + x * sx) - ox) / sx;
            double SnapY(double y) => (Math.Round(oy + y * sy) - oy) / sy;
            var physical = LineMetrics.PhysTarget(rs);
            var (tx, ty) = (physical / sx, physical / sy);
            var outline = owner.Outline;
            foreach (var child in owner.Children)
            {
                if (!child.IsVisible || child is not Border { BorderBrush: { } brush } box) continue;
                var r = box.Bounds;
                if (outline is not { } radius)
                {
                    var bottom = SnapY(r.Bottom);
                    context.FillRectangle(brush, new Rect(r.X, bottom - ty, r.Width, ty));
                    continue;
                }
                // Рамка внутри границ карточки (Margin задает промежуток): середина линии — на
                // середине пикселя, тогда линия ровно в пиксель.
                var (left, right) = (SnapX(r.X), SnapX(r.Right));
                var (upper, lower) = (SnapY(r.Y), SnapY(r.Bottom));
                var rect = new Rect(left + tx / 2, upper + ty / 2, Math.Max(0, right - left - tx), Math.Max(0, lower - upper - ty));
                context.DrawRectangle(null, new Pen(brush, tx), rect, radius.TopLeft, radius.TopLeft);
            }
        }
    }
}

/// <summary>
/// Строка «Списка»: название, затем свойства столбцами. Ширины свойств у всех строк вида одни
/// (<see cref="Widths"/>), поэтому столбцы ровные. Узкая панель (открыта страница записи) сначала
/// сжимает название до 140, затем свойства — поровну по доле, но не уже 64.
/// </summary>
internal sealed class ViewRowPanel : Panel
{
    public const double Gap = 16, TitleMin = 140, CellMin = 64;

    public IReadOnlyList<double> Widths { get; init; } = [];

    private double[] Columns(double width)
    {
        var count = Math.Min(Widths.Count, Math.Max(0, Children.Count - 1));
        var result = new double[count + 1];
        var gaps = count * Gap;
        var wanted = 0d;
        for (var i = 0; i < count; i++) wanted += Widths[i];
        if (double.IsInfinity(width) || width - gaps - wanted >= TitleMin)
        {
            for (var i = 0; i < count; i++) result[i + 1] = Widths[i];
            result[0] = double.IsInfinity(width) ? TitleMin : width - gaps - wanted;
            return result;
        }
        var room = Math.Max(0, width - gaps - TitleMin);
        var scale = wanted > 0 ? room / wanted : 0;
        var used = 0d;
        for (var i = 0; i < count; i++) used += result[i + 1] = Math.Max(CellMin, Widths[i] * scale);
        result[0] = Math.Max(0, width - gaps - used);
        return result;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var columns = Columns(availableSize.Width);
        var height = 0d;
        for (var i = 0; i < Children.Count; i++)
        {
            var width = i < columns.Length ? columns[i] : 0;
            Children[i].Measure(new Size(width, availableSize.Height));
            height = Math.Max(height, Children[i].DesiredSize.Height);
        }
        var total = columns.Sum() + (columns.Length - 1) * Gap;
        return new Size(double.IsInfinity(availableSize.Width) ? total : availableSize.Width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var columns = Columns(finalSize.Width);
        var x = 0d;
        for (var i = 0; i < Children.Count; i++)
        {
            var width = i < columns.Length ? columns[i] : 0;
            Children[i].Arrange(new Rect(x, 0, width, finalSize.Height));
            x += width + Gap;
        }
        return finalSize;
    }
}

/// <summary>
/// Надпись «Списка» и «Карточек». В отличие от TextBlock текст раскладывается один раз на замер и
/// размещение, а одинаковые надписи одной ширины (статусы, даты, исполнители) берут готовую
/// раскладку из общего кеша — как ячейки таблицы. Раскладка текста — самая дорогая часть показа
/// нового окна записей при прокрутке. С заданной <see cref="Pill"/> надпись рисуется плашкой
/// (статус, вариант списка): жирный текст на скругленном фоне, без отдельных элементов.
/// </summary>
internal sealed class ViewText : Control
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<ViewText, string?>(nameof(Text));
    public static readonly StyledProperty<FontFamily> FontFamilyProperty = TextElement.FontFamilyProperty.AddOwner<ViewText>();
    public static readonly StyledProperty<double> FontSizeProperty = TextElement.FontSizeProperty.AddOwner<ViewText>();
    public static readonly StyledProperty<FontWeight> FontWeightProperty = TextElement.FontWeightProperty.AddOwner<ViewText>();
    public static readonly StyledProperty<IBrush?> ForegroundProperty = TextElement.ForegroundProperty.AddOwner<ViewText>();
    public static readonly StyledProperty<IBrush?> PillProperty = AvaloniaProperty.Register<ViewText, IBrush?>(nameof(Pill));

    // Цвет задается при создании раскладки, поэтому он, как и текст, требует новой раскладки.
    static ViewText() => AffectsMeasure<ViewText>(TextProperty, FontFamilyProperty, FontSizeProperty, FontWeightProperty,
                                                  ForegroundProperty, PillProperty);

    // Плашка: поля 10 и 3, строка 16 — высота 22, как у свойства на карточке; скругление в половину высоты.
    private const double PillX = 10, PillY = 3, PillLine = 16;
    // Плашка статуса — полужирная, как FontWeightBold в Typography.axaml и плашка в макете.
    internal static readonly FontWeight PillWeight = FontWeight.SemiBold;

    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public FontWeight FontWeight { get => GetValue(FontWeightProperty); set => SetValue(FontWeightProperty, value); }
    public IBrush? Pill { get => GetValue(PillProperty); set => SetValue(PillProperty, value); }

    /// <summary>Строк не больше (каждая режется многоточием); перенос по словам — <see cref="Wrap"/>.</summary>
    public int MaxLines { get; init; } = 1;
    public bool Wrap { get; init; }
    public double LineHeight { get; init; } = double.NaN;

    private TextLayout? _layout;

    private double Inset => Pill is null ? 0 : 2 * PillX;

    protected override Size MeasureOverride(Size availableSize)
    {
        _layout = Layout(availableSize.Width - Inset);
        var extra = Pill is null ? default : new Size(2 * PillX, 2 * PillY);
        return new Size(Math.Ceiling(_layout.WidthIncludingTrailingWhitespace) + extra.Width, Math.Ceiling(_layout.Height) + extra.Height);
    }

    // Место уже, чем при замере, и текст не помещается — режем заново; иначе раскладка замера.
    protected override Size ArrangeOverride(Size finalSize)
    {
        if (_layout is null || finalSize.Width - Inset + 0.5 < _layout.WidthIncludingTrailingWhitespace)
            _layout = Layout(finalSize.Width - Inset);
        return finalSize;
    }

    public override void Render(DrawingContext context)
    {
        if (_layout is null) return;
        if (Pill is not { } pill)
        {
            _layout.Draw(context, default);
            return;
        }
        var width = Math.Min(Bounds.Width, Math.Ceiling(_layout.WidthIncludingTrailingWhitespace) + 2 * PillX);
        var height = Math.Ceiling(_layout.Height) + 2 * PillY;
        context.DrawRectangle(pill, null, new Rect(0, 0, width, height), height / 2, height / 2);
        _layout.Draw(context, new Point(PillX, PillY));
    }

    private TextLayout Layout(double width)
    {
        var pill = Pill is not null;
        return ViewTextCache.Get(Text ?? "", width, FontFamily(), GetValue(FontSizeProperty), pill ? PillWeight : FontWeight,
                                 Foreground, MaxLines, Wrap, pill ? PillLine : LineHeight);
    }

    private FontFamily FontFamily() => GetValue(FontFamilyProperty) ?? Avalonia.Media.FontFamily.Default;
}

/// <summary>
/// Готовые раскладки надписей «Списка» и «Карточек» на UI-потоке: ключ — текст, ширина, шрифт,
/// цвет, предел строк, перенос и высота строки; вытеснение по давности обращения. Одинаковые
/// значения (статусы, даты, исполнители) раскладываются один раз на все строки и карточки.
/// </summary>
internal static class ViewTextCache
{
    private readonly record struct Key(string Text, int Width, FontFamily Family, double Size, FontWeight Weight,
                                       IBrush? Brush, int MaxLines, bool Wrap, double LineHeight);

    // Несколько экранов записей с запасом на повторы.
    private const int Capacity = 4096;
    private static readonly Dictionary<Key, LinkedListNode<(Key Key, TextLayout Layout)>> Cache = [];
    private static readonly LinkedList<(Key Key, TextLayout Layout)> Recent = new();

    public static TextLayout Get(string text, double width, FontFamily family, double size, FontWeight weight,
                                 IBrush? brush, int maxLines = 1, bool wrap = false, double lineHeight = double.NaN)
    {
        var key = new Key(text, double.IsInfinity(width) ? int.MaxValue : (int)Math.Ceiling(Math.Max(1, width)),
                          family, size, weight, brush, maxLines, wrap, lineHeight);
        if (Cache.TryGetValue(key, out var node))
        {
            if (!ReferenceEquals(node, Recent.First))
            {
                Recent.Remove(node);
                Recent.AddFirst(node);
            }
            return node.Value.Layout;
        }
        var layout = new TextLayout(text, new Typeface(family, FontStyle.Normal, weight), size, brush,
                                    TextAlignment.Left, wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
                                    TextTrimming.CharacterEllipsis, null, FlowDirection.LeftToRight,
                                    key.Width == int.MaxValue ? double.PositiveInfinity : key.Width,
                                    double.PositiveInfinity, lineHeight, 0, Math.Max(1, maxLines));
        Cache[key] = Recent.AddFirst((key, layout));
        if (Cache.Count > Capacity)
        {
            Cache.Remove(Recent.Last!.Value.Key);
            Recent.RemoveLast();
        }
        return layout;
    }
}

/// <summary>Как делится место между подписью и значением свойства.</summary>
internal enum ViewLead
{
    /// <summary>Значок: своей ширины не теряет.</summary>
    Icon,
    /// <summary>Название свойства: сжимается раньше значения.</summary>
    Name,
    /// <summary>Подпись перед описанием: описание длинное и занимает только оставшееся место.</summary>
    BeforeText,
}

/// <summary>
/// Свойство в строке «Списка» и на «Карточке» одним элементом: подпись (значок типа или название
/// свойства) и значение — текст или плашка (<see cref="Pill"/>). Длинное значение обрезается
/// многоточием в границах ячейки. Рисуется само, без вложенных элементов: при создании строк и
/// карточек дороги стили и шаблоны каждого элемента, а при прокрутке — раскладка текста, которую
/// здесь дает общий кеш (<see cref="ViewTextCache"/>).
/// </summary>
internal sealed class ViewCell : Control
{
    public const double Gap = 6;
    private const double PillX = 10, PillY = 3, PillLine = 16, IconSize = 14;

    public static readonly StyledProperty<string?> TextProperty = ViewText.TextProperty.AddOwner<ViewCell>();
    public static readonly StyledProperty<FontFamily> FontFamilyProperty = TextElement.FontFamilyProperty.AddOwner<ViewCell>();
    public static readonly StyledProperty<double> FontSizeProperty = TextElement.FontSizeProperty.AddOwner<ViewCell>();
    public static readonly StyledProperty<IBrush?> ForegroundProperty = TextElement.ForegroundProperty.AddOwner<ViewCell>();
    public static readonly StyledProperty<IBrush?> PillProperty = ViewText.PillProperty.AddOwner<ViewCell>();

    static ViewCell() => AffectsMeasure<ViewCell>(TextProperty, FontFamilyProperty, FontSizeProperty, ForegroundProperty, PillProperty);

    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public IBrush? Pill { get => GetValue(PillProperty); set => SetValue(PillProperty, value); }

    public ViewLead Lead { get; init; }
    public Geometry? Icon { get; init; }
    public IBrush? IconBrush { get; init; }
    public double IconStroke { get; init; } = 1.6;
    /// <summary>Название свойства перед значением (вместо значка).</summary>
    public string? Name { get; init; }
    public IBrush? NameBrush { get; init; }
    /// <summary>Описание на карточке: перенос по словам до <see cref="MaxLines"/> строк, подпись и текст сверху.</summary>
    public bool Wrap { get; init; }
    public int MaxLines { get; init; } = 1;
    public double LineHeight { get; init; } = double.NaN;

    private Pen? _pen;
    private TextLayout? _name, _value;
    private double _width = double.NaN, _leadWidth, _valueWidth;

    private bool HasLead => Icon is not null || Name is not null;
    private bool Top => Wrap;

    protected override Size MeasureOverride(Size availableSize) => Split(availableSize.Width);

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Math.Abs(finalSize.Width - _width) > 0.5) Split(finalSize.Width);
        return finalSize;
    }

    // Деление места между подписью и значением: значок не сжимается, название сжимается первым,
    // описание после подписи берет весь остаток. Значение раскладывается один раз в своих границах.
    private Size Split(double width)
    {
        _width = width;
        var family = GetValue(FontFamilyProperty) ?? FontFamily.Default;
        var size = GetValue(FontSizeProperty);
        var pill = Pill is not null;
        var inset = pill ? 2 * PillX : 0;
        var line = pill ? PillLine : LineHeight;
        var weight = pill ? ViewText.PillWeight : FontWeight.Normal;
        var text = Text ?? "";
        _name = Name is null ? null : ViewTextCache.Get(Name, double.PositiveInfinity, family, size, FontWeight.Normal, NameBrush, 1, false, LineHeight);
        var lead = Icon is not null ? IconSize : _name is not null ? Math.Ceiling(_name.WidthIncludingTrailingWhitespace) : 0;
        var room = double.IsInfinity(width) ? double.PositiveInfinity : Math.Max(0, width - (HasLead ? Gap : 0));
        if (Lead == ViewLead.Name && _name is not null)
        {
            _value = ViewTextCache.Get(text, room - inset, family, size, weight, Foreground, MaxLines, Wrap, line);
            _valueWidth = Math.Min(room, Math.Ceiling(_value.WidthIncludingTrailingWhitespace) + inset);
            _leadWidth = Math.Max(0, Math.Min(lead, room - _valueWidth));
            if (_leadWidth + 0.5 < lead)
                _name = ViewTextCache.Get(Name!, _leadWidth, family, size, FontWeight.Normal, NameBrush, 1, false, LineHeight);
        }
        else
        {
            _leadWidth = Math.Min(lead, room);
            var rest = Math.Max(0, room - _leadWidth);
            _value = ViewTextCache.Get(text, rest - inset, family, size, weight, Foreground, MaxLines, Wrap, line);
            _valueWidth = Lead == ViewLead.BeforeText && !double.IsInfinity(rest)
                ? rest : Math.Min(rest, Math.Ceiling(_value.WidthIncludingTrailingWhitespace) + inset);
        }
        var height = Math.Max(Icon is not null ? IconSize : _name?.Height ?? 0, Math.Ceiling(_value.Height) + (pill ? 2 * PillY : 0));
        return new Size((HasLead ? _leadWidth + Gap : 0) + _valueWidth, Math.Ceiling(height));
    }

    public override void Render(DrawingContext context)
    {
        var height = Bounds.Height;
        double Y(double part) => Top ? 0 : Math.Max(0, (height - part) / 2);
        if (Icon is not null && _leadWidth > 0)
        {
            _pen ??= new Pen(IconBrush ?? Brushes.Gray, IconStroke, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
            var scale = IconSize / 24;
            using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(0, Top ? 2 : Y(IconSize))))
                context.DrawGeometry(null, _pen, Icon);
        }
        else if (_name is not null && _leadWidth > 0)
            _name.Draw(context, new Point(0, Y(_name.Height)));
        if (_value is null) return;
        var x = HasLead ? _leadWidth + Gap : 0;
        if (Pill is { } pill)
        {
            var w = Math.Min(_valueWidth, Math.Ceiling(_value.WidthIncludingTrailingWhitespace) + 2 * PillX);
            var h = Math.Ceiling(_value.Height) + 2 * PillY;
            var y = Y(h);
            context.DrawRectangle(pill, null, new Rect(x, y, w, h), h / 2, h / 2);
            _value.Draw(context, new Point(x + PillX, y + PillY));
        }
        else
            _value.Draw(context, new Point(x, Y(_value.Height)));
    }
}

/// <summary>
/// Тело карточки: название, под ним свойства столбиком (между названием и свойствами 10, между
/// свойствами 6). Скрытое пустое свойство не занимает места: нижние поднимаются, а высота карточки
/// задана снаружи и не меняется.
/// </summary>
internal sealed class ViewCardBody : Panel
{
    private static readonly Thickness Inner = new(14, 12);

    protected override Size MeasureOverride(Size availableSize)
    {
        var inner = new Size(Math.Max(0, availableSize.Width - Inner.Left - Inner.Right), double.PositiveInfinity);
        var height = 0d;
        var after = -1d;
        foreach (var child in Children)
        {
            if (!child.IsVisible) continue;
            child.Measure(inner);
            height += Math.Max(0, after) + child.DesiredSize.Height;
            after = after < 0 ? CollectionViewLayout.CardBodyGap : CollectionViewLayout.CardPropertyGap;
        }
        var width = double.IsInfinity(availableSize.Width) ? inner.Width : availableSize.Width;
        return new Size(width, height + Inner.Top + Inner.Bottom);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var width = Math.Max(0, finalSize.Width - Inner.Left - Inner.Right);
        var y = Inner.Top;
        var after = -1d;
        foreach (var child in Children)
        {
            if (!child.IsVisible) continue;
            y += Math.Max(0, after);
            child.Arrange(new Rect(Inner.Left, y, width, child.DesiredSize.Height));
            y += child.DesiredSize.Height;
            after = after < 0 ? CollectionViewLayout.CardBodyGap : CollectionViewLayout.CardPropertyGap;
        }
        return finalSize;
    }
}
