// Стенд раскладки markdown: собирает документ виджетом AppMarkdown, меряет его настоящим
// шрифтом и проверяет то, что видно только после раскладки.
//
// Зачем отдельный стенд. Дерево контролов проверяют модульные тесты
// (Tests/Unit/MarkupRenderTests), но они работают БЕЗ платформы: текст там не меряется и не
// переносится. А самые дорогие ошибки живут именно в раскладке — на этом стенде пойманы две:
//
//   * `LineSpacing` входит в измеренную высоту, но не входит в раскладку отрисовки, и на
//     настоящем шрифте ПОСЛЕДНЯЯ СТРОКА абзаца переставала рисоваться. Лечится высотой строки
//     (`LineHeight`) вместо просвета;
//   * просвет между блоками обязан отражать пустые строки исходника, чтобы структура
//     размеченного текста сохранялась при показе описаний записей, расширений и справки.
//
// Подключаются общие ресурсы текста и цветов. Проверяется устройство раскладки,
// сохранность строк и отступов; палитра не сравнивается.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using SmartBase.Controls.Widgets;

AppBuilder.Configure<Application>()
          .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = true })
          .SetupWithoutStarting();

// Размеры и цвета markdown берутся из настоящих общих токенов приложения.
var app     = Application.Current!;
var baseUri = new Uri("avares://SmartBase/");
app.Styles.Add(new Avalonia.Themes.Fluent.FluentTheme());
foreach (var name in new[] { "Colors", "Icons" })
    app.Resources.MergedDictionaries.Add(
        new Avalonia.Markup.Xaml.Styling.ResourceInclude(baseUri)
        {
            Source = new Uri($"avares://SmartBase/Assets/Styles/{name}.axaml"),
        });
app.Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(baseUri)
{
    Source = new Uri("avares://SmartBase/Assets/Styles/Typography.axaml"),
});
SmartBase.Utils.FontScale.Init();

var failed = 0;

Check("абзац не теряет перенесенные строки", """
    Длинный абзац, который обязан перенестись на несколько строк, чтобы стало видно, теряется ли последняя из них при отрисовке.
    """,
    blocks =>
    {
        var block = (TextBlock)blocks[0];
        Expect(block.TextLayout.TextLines.Count > 1, "абзац должен переноситься");
        // Раскладка отрисовки обязана совпадать с измеренной высотой: если она ниже, разница
        // и есть потерянные строки.
        Expect(Math.Abs(block.TextLayout.Height - block.Bounds.Height) <= 1,
               $"высота раскладки {block.TextLayout.Height:F1} против измеренной {block.Bounds.Height:F1}");
    });

Check("просвет равен пустым строкам исходника", """
    вплотную

    через одну


    через две
    """,
    blocks =>
    {
        var line = ((TextBlock)blocks[0]).TextLayout.Height;   // высота одной строки текста
        Expect(Near(blocks[0].Margin.Bottom, line),     "одна пустая строка — один просвет");
        Expect(Near(blocks[1].Margin.Bottom, line * 2), "две пустые строки — два просвета");
        Expect(blocks[2].Margin.Bottom == 0,            "последний блок без просвета");
    });

Check("заголовок отбит воздухом и не обрезан", """
    Текст до.
    # Заголовок
    Текст после.
    """,
    blocks =>
    {
        var heading = (TextBlock)blocks[1];
        // Вертикальный ритм заголовка равен строке текста. Более крупные глифы выступают
        // за границы строки, поэтому обрезка по границам блока должна быть снята.
        Expect(Near(heading.Bounds.Height, blocks[0].Bounds.Height),
               $"строка заголовка {heading.Bounds.Height:F1} равна строке текста {blocks[0].Bounds.Height:F1}");
        Expect(!heading.ClipToBounds, "заголовку разрешено выступать за строку, иначе он обрезан");

        // Заголовок отделяется от соседнего текста просветом в одну обычную строку,
        // даже если в исходнике вокруг него нет пустых строк.
        var line = ((TextBlock)blocks[0]).TextLayout.Height;
        Expect(Near(blocks[0].Margin.Bottom, line), "перед заголовком просвет в одну строку");
        Expect(Near(blocks[1].Margin.Bottom, line), "после заголовка просвет в одну строку");

        // Полная высота блока включает заголовок и просветы с обеих сторон.
        var headingBlockHeight = blocks[0].Margin.Bottom + heading.Bounds.Height + blocks[1].Margin.Bottom;
        Console.WriteLine($"    заголовок с воздухом занимает {headingBlockHeight:F1}");
    });

Console.WriteLine(failed == 0 ? "\nВсе проверки пройдены." : $"\nНе пройдено проверок: {failed}.");
return failed == 0 ? 0 : 1;

void Check(string name, string markdown, Action<IReadOnlyList<Control>> assert)
{
    Console.WriteLine($"\n{name}");

    var view = new AppMarkdown { Markdown = markdown };
    view.Measure(new Size(320, double.PositiveInfinity));
    view.Arrange(new Rect(0, 0, 320, view.DesiredSize.Height));

    foreach (var child in view.Children)
    {
        var text  = child is TextBlock t ? t.Inlines?.Text ?? "" : child.GetType().Name;
        var lines = child is TextBlock tb ? tb.TextLayout.TextLines.Count : 0;
        Console.WriteLine($"    высота={child.Bounds.Height,6:F1} просвет={child.Margin.Bottom,6:F1} "
                          + $"строк={lines} | {text[..Math.Min(34, text.Length)]}");
    }
    assert(view.Children);
}

void Expect(bool ok, string what)
{
    Console.WriteLine(ok ? $"    ок:     {what}" : $"    ПРОВАЛ: {what}");
    if (!ok) failed++;
}

static bool Near(double a, double b) => Math.Abs(a - b) <= 0.5;
