using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Input;
using Avalonia.VisualTree;
using Microsoft.EntityFrameworkCore;
using SmartBase.Controls.Behaviors;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Database.Repositories;
using SmartBase.Settings;
using SmartBase.Utils;
using SmartBase.Views.ConstructorDb;

namespace SmartBase.Tests.Sections;

/// <summary>
/// «Список» и «Карточки» на коллекции в 100 000 записей (--only views): открытие, быстрая
/// прокрутка по всей длине, смена настроек и выбора свойств, ширины окна. Записи читаются окнами в
/// фоне, а UI-поток только показывает готовое: созданы строки экрана, высота одна, место в списке
/// после смены набора свойств не сбрасывается. Паузы UI-потока ловит та же проба, что у всего
/// стенда (<see cref="StallProbe"/>) в настоящем цикле сообщений: при прокрутке пауза от --stall мс
/// — расхождение, у разовых действий (открытие, смена настройки или выбора свойств, ширины окна) —
/// от --ops мс. Первое открытие видов (компиляция кода на лету, шрифты) идет до замера, на малой
/// коллекции, и только печатается. Кадры безголовая платформа рисует программно на UI-потоке, в
/// программе это делает поток отрисовки, поэтому паузы здесь — с запасом на рисование кадра.
/// </summary>
internal static class CollectionViewChecks
{
    /// <param name="records">Записей в большой коллекции (--records, по умолчанию 100 000).</param>
    /// <param name="keep">Папка, где база стенда остается между запусками (--big): 10 млн записей
    /// заполняются минутами, второй запуск берет готовую.</param>
    public static int Run(double stallMs, double opsMs, bool trace, int records = 100_000, string? keep = null,
        bool openOnly = false, bool scrollOnly = false, bool native = false)
    {
        if (native) SmartBase.Program.BuildAvaloniaApp().SetupWithoutStarting();
        else AppBuilder.Configure<SmartBase.App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();
        SQLitePCL.Batteries_V2.Init();
        var settings = new MemorySettings();
        AppSettings.AttachStore(settings);
        CurrentUser.AttachStore(settings);
        AppTheme.Init();
        FontScale.Init();
        ConstructorSettings.Init();
        CalendarSettings.Init();
        TaskSettings.Init();

        var directory = keep ?? Path.Combine(Path.GetTempPath(), "sb-collection-views-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var checks = 0;
        var failures = 0;
        var uiThread = OperatingSystem.IsLinux() ? (int)Native.GetLinuxThreadId()
            : OperatingSystem.IsWindows() ? (int)Native.GetCurrentThreadId() : 0;
        var probe = new StallProbe(Math.Min(30, stallMs));
        Sampler? sampler = null;
        var exit = new CancellationTokenSource();
        Dispatcher.UIThread.Post(async () =>
        {
            Window? window = null;
            DatabaseManager? db = null;
            try
            {
                Directory.CreateDirectory(directory);
                var file = Path.Combine(directory, $"views-{records}.db");
                var ready = keep is not null && File.Exists(file);
                db = DatabaseManager.Open(7301, "Виды", file);
                var repo = db.Constructor;
                var name = $"Записи ({records:N0})";
                var collection = ready
                    ? db.Context.DbCollections.Single(c => c.Name == name).Id
                    : repo.AddCollection(new DbCollection { Name = name }).Id!.Value;
                int Field(string name, string type, int position) =>
                    repo.AddField(new DbField { CollectionId = collection, Name = name, FieldType = type, Position = position }).Id!.Value;
                int Existing(int owner, string name) => repo.GetFields(owner).Single(f => f.Name == name).Id!.Value;
                // Выбор свойств в базе стенд читает в фоне, как программа: на UI-потоке — только вид.
                Task<ConstructorRepository.ViewPropertyMarks> Marks() => repo.StructureReadAsync(r => r.GetViewProperties(collection));
                int status, date, amount, executor, description, small;
                if (ready)
                {
                    (status, date, amount, executor) = (Existing(collection, "Статус"), Existing(collection, "Дата"),
                        Existing(collection, "Количество"), Existing(collection, "Исполнитель"));
                    description = repo.EnsureDescriptionField(collection);
                    small = db.Context.DbCollections.Single(c => c.Name == "Прогрев").Id;
                    // Прошлый запуск мог оставить выбор свойств: сценарий начинается без него.
                    foreach (var kind in new[] { CollectionViewLayout.List, CollectionViewLayout.Cards })
                        await repo.StructureWriteAsync(r => r.ResetViewProperties(collection, kind));
                    Console.WriteLine($"База: {records:N0} записей, готовая — {file}");
                }
                else
                {
                    status = Field("Статус", "status", 1000);
                    date = Field("Дата", "date", 2000);
                    amount = Field("Количество", "number", 3000);
                    executor = Field("Исполнитель", "user", 4000);
                    description = repo.EnsureDescriptionField(collection);
                    var seed = Stopwatch.StartNew();
                    Seed(db.Context, collection, status, date, amount, executor, description, records);
                    Console.WriteLine($"База: {records:N0} записей за {seed.ElapsedMilliseconds} мс");
                    small = repo.AddCollection(new DbCollection { Name = "Прогрев" }).Id!.Value;
                    Seed(db.Context, small,
                         repo.AddField(new DbField { CollectionId = small, Name = "Статус", FieldType = "status", Position = 1000 }).Id!.Value,
                         repo.AddField(new DbField { CollectionId = small, Name = "Дата", FieldType = "date", Position = 2000 }).Id!.Value,
                         repo.AddField(new DbField { CollectionId = small, Name = "Количество", FieldType = "number", Position = 3000 }).Id!.Value,
                         repo.AddField(new DbField { CollectionId = small, Name = "Исполнитель", FieldType = "user", Position = 4000 }).Id!.Value,
                         repo.EnsureDescriptionField(small), 200);
                }

                var view = new ConstructorListView();
                window = new Window { Width = 1200, Height = 800, Content = view };
                window.Show();
                var scroll = view.FindControl<ScrollViewer>("ListScroll")!;
                await Task.Delay(50);

                // Прогрев: первое открытие обоих видов на малой коллекции, до пробы.
                var warm = Stopwatch.StartNew();
                view.Load(repo, small, mode: CollectionViewLayout.List);
                if (!await WaitAsync(() => view.Probe is { Busy: false, End: > 0 }))
                    throw new TimeoutException($"Не удалось открыть вид {view.Mode} при прогреве: {view.Probe}");
                var warmList = warm.ElapsedMilliseconds;
                warm.Restart();
                view.Load(repo, small, mode: CollectionViewLayout.Cards);
                if (!await WaitAsync(() => view.Probe is { Busy: false, End: > 0 }))
                    throw new TimeoutException($"Не удалось открыть вид {view.Mode} при прогреве: {view.Probe}");
                Console.WriteLine($"Первое открытие (до замера, с компиляцией): список {warmList} мс, карточки {warm.ElapsedMilliseconds} мс");
                view.Clear();
                await Task.Delay(50);
                if (trace) sampler = new Sampler(Path.Combine(directory, "trace.nettrace"));
                probe.Start();

                // ── Список ──────────────────────────────────────────────────────
                Console.WriteLine("Список:");
                probe.Step = "список: открытие";
                var open = Stopwatch.StartNew();
                view.Load(repo, collection, mode: CollectionViewLayout.List);
                var shellMs = open.ElapsedMilliseconds;
                Expect(view.Probe is { Visible: > 0, Blank: 0 }, "строки «Загрузка…» на экране в том же кадре, что и открытие");
                Expect(await WaitAsync(() => view.Probe is { Visible: > 0, Loading: 0, Blank: 0 }, 30_000),
                    "первый экран заполнен без пустых строк");
                Console.WriteLine($"  данные на экране за {open.ElapsedMilliseconds} мс, из них первый вызов Load {shellMs} мс");
                Expect(await WaitAsync(() => view.Probe is { Busy: false, End: > 0 } p && p.Total == records, 30_000),
                    $"первое окно и точное число записей за {open.ElapsedMilliseconds} мс");
                Expect(view.Probe.Shown.SequenceEqual(["Статус", "Дата"]), $"без выбора — статус и дата: {string.Join(", ", view.Probe.Shown)}");
                ExpectWindow(view, scroll, "после открытия");
                ExpectFixedHeights(view, "viewRow");

                if (openOnly) return;

                // Отдельный сценарий и для X11. В нем нет синтетической мыши
                // или захвата буфера Headless. Полный сценарий views идет ниже.
                if (scrollOnly)
                {
                    using var process = Process.GetCurrentProcess();
                    async Task Measure(string display, string key)
                    {
                        probe.Step = display + ": прокрутка";
                        var cpu = process.TotalProcessorTime;
                        var watch = Stopwatch.StartNew();
                        var (empty, placeholders) = await ScrollAsync(scroll, view);
                        watch.Stop();
                        var used = process.TotalProcessorTime - cpu;
                        var end = view.Probe;
                        Console.WriteLine($"view_scroll layout={key} native={native} ms={watch.ElapsedMilliseconds} " +
                            $"cpu_ms={(long)used.TotalMilliseconds} empty={empty} loading={placeholders} end={end.End}");
                        Expect(empty == 0, $"{display}, при прокрутке нет пустых мест");
                        Expect(!end.Busy && end.Visible > 0 && end.Loading == 0 && end.End == records,
                            $"{display}, готовы последние записи");
                        ExpectWindow(view, scroll, display);
                        probe.Step = "";
                        await Task.Delay(250);
                    }

                    await Measure("список", "list");
                    probe.Step = "карточки: открытие";
                    view.Load(repo, collection, mode: CollectionViewLayout.Cards);
                    Expect(await WaitAsync(() => view.Probe is { Busy: false, Start: 0, End: > 0, Loading: 0 } p
                        && p.Total == records && p.Visible > 0 && p.Blank == 0, 30_000),
                        "видно первое окно карточек");
                    await Measure("карточки", "cards");
                    return;
                }

                probe.Step = "список: отключение и возврат";
                var pitch = view.Probe.Pitch;
                // Масштаб окна оборачивает содержимое в LayoutTransformControl.
                // Возвращаем тот же корень вместе с его дочерними элементами.
                var content = window.Content;
                window.Content = null;
                ConstructorSettings.SetListDescription(true);
                await Task.Delay(200);
                Expect(!view.Probe.Busy && view.Probe.Pitch == pitch, "снятый список не перечитывает строки при изменении настроек");
                window.Content = content;
                Expect(await WaitAsync(() => !view.Probe.Busy && view.Probe.Pitch == pitch + 14),
                    "после возврата учтена настройка, измененная при закрытом списке");
                ConstructorSettings.SetListDescription(false);
                Expect(await WaitAsync(() => !view.Probe.Busy && view.Probe.Pitch == pitch),
                    "список снова принимает изменения настроек");

                probe.Step = "список: прокрутка";
                var (blank, loading) = await ScrollAsync(scroll, view);
                Expect(blank == 0, $"быстрая прокрутка: пустых мест на экране нет (было {blank}, «Загрузка…» — до {loading})");
                Expect(view.Probe.End == records && view.Probe.Visible > 0, "дошли до последней записи");
                ExpectWindow(view, scroll, "в конце списка");

                // Смена предела и описания под названием: перечитывается окно, место в списке то же.
                probe.Step = "список: настройки и свойства";
                await JumpAsync(scroll, view, 0.5);
                var before = FirstVisible(scroll, view);
                ConstructorSettings.SetListProperties(5);
                await repo.StructureWriteAsync(r => r.SaveViewProperties(collection, CollectionViewLayout.List,
                    [status.ToString(), date.ToString(), amount.ToString(), executor.ToString()]));
                view.Load(repo, collection, mode: CollectionViewLayout.List);
                Expect(await WaitAsync(() => !view.Probe.Busy && view.Probe.Shown.Count == 4),
                    $"предел 5: показаны четыре отмеченных — {string.Join(", ", view.Probe.Shown)}");
                Expect(Math.Abs(FirstVisible(scroll, view) - before) <= 1, $"перечитывание оставило место: {before} → {FirstVisible(scroll, view)}");
                ConstructorSettings.SetListProperties(3);
                Expect(await WaitAsync(() => !view.Probe.Busy && view.Probe.Shown.Count == 3),
                    $"предел 3: видны первые три по порядку столбцов — {string.Join(", ", view.Probe.Shown)}");
                Expect((await Marks()).List!.Count == 4, "выбор в базе не урезан пределом");
                ConstructorSettings.SetListDescription(true);
                Expect(await WaitAsync(() => !view.Probe.Busy && view.Probe.Pitch == AppSettings.ConstructorListRowHeightDefault + 14),
                    $"описание под названием: строка {AppSettings.ConstructorListRowHeightDefault + 14} (сейчас {view.Probe.Pitch})");
                Expect(Math.Abs(FirstVisible(scroll, view) - before) <= 1, "строка выше — место в списке то же");
                ExpectFixedHeights(view, "viewRow");
                ConstructorSettings.SetListDescription(false);
                await WaitAsync(() => !view.Probe.Busy && view.Probe.Pitch == AppSettings.ConstructorListRowHeightDefault);

                // Окно выбора: правка видна сразу, пишется в базу, место не сбрасывается.
                var offset = scroll.Offset;
                Expect(view.ToggleProperty(amount.ToString(), on: false), "снять «Количество» в окне");
                Expect(await WaitAsync(() => !view.Probe.Busy && !view.Probe.Shown.Contains("Количество")), "строки без «Количества»");
                Expect(await WaitForAsync(async () => (await Marks()).List?.Contains(amount.ToString()) == false), "выбор записан в базу");
                Expect(Math.Abs(scroll.Offset.Y - offset.Y) < 1, "прокрутка не сбросилась");
                view.ResetProperties();
                Expect(await WaitForAsync(async () => (await Marks()).List is null), "«Сбросить» снимает выбор в базе");

                // Узкое окно: название закреплено слева, свойства своей ширины листает полоса под
                // списком. Раньше свойства сжимались, а название уходило в ноль.
                probe.Step = "список: узкое окно";
                await RowScrollAsync(window, view);

                // ── Карточки ─────────────────────────────────────────────────────
                Console.WriteLine("Карточки:");
                probe.Step = "карточки: открытие";
                open.Restart();
                view.Load(repo, collection, mode: CollectionViewLayout.Cards);
                Expect(view.Probe is { Visible: > 0, Blank: 0 }, "карточки «Загрузка…» на экране в том же кадре");
                Expect(await WaitAsync(() => view.Probe is { Busy: false, End: > 0 } p && p.Total == records, 30_000), $"первое окно за {open.ElapsedMilliseconds} мс");
                Expect(view.Probe.Columns == 5, $"средние карточки при 1200 — пять в ряду (сейчас {view.Probe.Columns})");
                Expect(view.Probe.Pitch == 122 + 12, $"высота ряда 134 (сейчас {view.Probe.Pitch})");
                ExpectWindow(view, scroll, "после открытия");
                ExpectFixedHeights(view, "viewCard");

                probe.Step = "карточки: прокрутка";
                (blank, loading) = await ScrollAsync(scroll, view);
                Expect(blank == 0, $"быстрая прокрутка карточек: пустых мест нет (было {blank}, «Загрузка…» — до {loading})");
                Expect(view.Probe.End == records && view.Probe.Visible > 0, "дошли до последней карточки");
                await FillInsideFrameAsync(window, view, "в конце большой коллекции");

                probe.Step = "карточки: настройки, свойства, ширина";
                await JumpAsync(scroll, view, 0.3);
                before = FirstVisible(scroll, view);
                ConstructorSettings.SetCardSize(CardSize.Large);
                Expect(await WaitAsync(() => !view.Probe.Busy && view.Probe.Columns == 3), $"большие карточки — три в ряду (сейчас {view.Probe.Columns})");
                Expect(Math.Abs(FirstVisible(scroll, view) - before) <= view.Probe.Columns, $"смена размера оставила место: {before} → {FirstVisible(scroll, view)}");
                Expect(view.Probe.Start % view.Probe.Columns == 0, "окно начинается с ряда");
                Expect(view.ToggleProperty(description.ToString(), on: true), "отметить описание на карточке");
                Expect(await WaitAsync(() => !view.Probe.Busy && view.Probe.Pitch == 26 + 36 + 10 + 22 + 22 + 58 + 12 + 12),
                    $"описание в три строки: ряд {view.Probe.Pitch}");
                Expect(Math.Abs(FirstVisible(scroll, view) - before) <= view.Probe.Columns, "выбор не сбросил место");
                ExpectFixedHeights(view, "viewCard");
                window.Width = 700;
                Expect(await WaitAsync(() => !view.Probe.Busy && view.Probe.Columns == 2), $"узкое окно — две в ряду (сейчас {view.Probe.Columns})");
                Expect(view.Probe.Start % view.Probe.Columns == 0, "после смены ширины окно начинается с ряда");
                Expect(Math.Abs(FirstVisible(scroll, view) - before) <= 3, "смена ширины оставила место");
                Expect(view.Probe.Visible <= ((int)Math.Ceiling(scroll.Viewport.Height / view.Probe.Pitch) + 3) * 2,
                    $"после смены ширины видно {view.Probe.Visible}");
                probe.Step = "";
                window.Close();
                window = null;

                await SectionAsync(repo, collection, small, name);
                probe.Step = "";
            }
            catch (Exception ex)
            {
                failures++;
                Console.WriteLine("СБОЙ: " + ex);
            }
            finally
            {
                window?.Close();
                db?.Dispose();
                exit.Cancel();
            }
        });
        Dispatcher.UIThread.MainLoop(exit.Token);
        probe.Stop();
        sampler?.Stop();
        Report(probe, sampler, uiThread, stallMs, opsMs, ref checks, ref failures);
        if (keep is null) try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        Console.WriteLine($"Проверок: {checks}, расхождений: {failures}");
        return failures == 0 ? 0 : 1;

        void Expect(bool condition, string text)
        {
            checks++;
            if (!condition) failures++;
            Console.WriteLine($"  {(condition ? "OK" : "РАСХОЖДЕНИЕ")}: {text}");
        }

        // ── Раздел конструктора: открытие коллекции и смена видов ─────────────────
        // Настоящий ConstructorControllerView, как в окне программы. Время — от действия до того,
        // как вид на экране, и до того, как в нем данные; заголовок «Открываю…» — расхождение:
        // название известно из дерева, а вместо надписи сверху пишется «Загрузка…» в самих строках.
        async Task SectionAsync(ConstructorRepository repo, int collection, int small, string name)
        {
            Console.WriteLine("Раздел конструктора:");
            // Как в окне программы: раздел сначала в окне (кисти темы ищутся по дереву), потом база.
            var section = new ConstructorControllerView();
            var zoom = new LayoutTransformControl { Child = section };
            var host = new Window { Width = 1400, Height = 900, Content = zoom };
            LineMetrics.SetIsManaged(host, true);
            host.Show();
            section.Initialize(repo);
            try
            {
                var navbar = section.FindControl<SmartBase.Controls.Components.NavbarConstructor>("NavbarConstructor")!;
                var title = navbar.FindControl<TextBlock>("TitleDisplay")!;
                var selector = navbar.FindControl<ComboBox>("ViewSelector")!;
                var table = section.FindControl<TableView>("TableViewCtrl")!;
                var list = section.FindControl<ConstructorListView>("ListViewCtrl")!;
                var grid = table.FindControl<SmartBase.Views.ConstructorDb.DrawnGrid.GridPanel>("RecordsGrid")!;
                bool TableShown() => table.IsVisible && grid.Surface.RowCount > 0;
                bool TableReady() => TableShown() && grid.Surface.VisibleRowsLoaded();
                bool ListShown() => list.IsVisible && list.Probe is { Visible: > 0, Blank: 0 };
                bool ListReady() => ListShown() && list.Probe.Loading == 0;

                async Task<(long Title, long Shown, long Data, bool Opening)> Track(Action act, string expected,
                                                                                   Func<bool> shown, Func<bool> data)
                {
                    var clock = Stopwatch.StartNew();
                    long at = -1, seen = -1, filled = -1;
                    var opening = false;
                    act();
                    while (clock.ElapsedMilliseconds < 60_000 && (at < 0 || seen < 0 || filled < 0))
                    {
                        if (title.Text == "Открываю…") opening = true;
                        if (at < 0 && title.Text == expected) at = clock.ElapsedMilliseconds;
                        if (seen < 0 && shown()) seen = clock.ElapsedMilliseconds;
                        if (filled < 0 && data()) filled = clock.ElapsedMilliseconds;
                        await Task.Delay(2);
                    }
                    return (at, seen, filled, opening);
                }

                void Choose(string mode) => selector.SelectedIndex = ViewCatalog.Visible(ViewCatalog.ScopeConstructor)
                    .Select(v => v.Key).ToList().IndexOf(mode);

                // Прогрев кода таблицы и раздела на малой коллекции — до замера.
                var warm = await Track(() => section.OpenFrom(repo, small, "Прогрев"), "Прогрев", TableReady, TableReady);
                Console.WriteLine($"  прогрев (до замера): таблица {warm.Data} мс");

                probe.Step = "раздел: открытие коллекции";
                var open = await Track(() => section.OpenFrom(repo, collection, name), name, TableShown, TableReady);
                Console.WriteLine($"  открытие: название {open.Title} мс, строки таблицы на экране {open.Shown} мс, данные {open.Data} мс");
                Expect(!open.Opening, "при открытии в заголовке нет «Открываю…»");
                Expect(open.Title is >= 0 and <= 30, $"название коллекции в заголовке сразу ({open.Title} мс)");

                foreach (var (mode, label, shown, ready) in new (string, string, Func<bool>, Func<bool>)[]
                {
                    (CollectionViewLayout.List, "список", ListShown, ListReady),
                    (CollectionViewLayout.Cards, "карточки", ListShown, ListReady),
                    ("table", "таблица", TableShown, TableReady),
                })
                {
                    probe.Step = $"раздел: переключение на {label}";
                    Func<bool> visible = mode == "table" ? () => table.IsVisible && !list.IsVisible && shown()
                        : () => list.IsVisible && !table.IsVisible && list.Mode == mode && shown();
                    var step = await Track(() => Choose(mode), name, visible, () => visible() && ready());
                    Console.WriteLine($"  на {label}: вид на экране {step.Shown} мс, данные {step.Data} мс");
                    Expect(step.Shown is >= 0 and <= 150, $"{label}: вид сменился сразу ({step.Shown} мс)");
                    if (mode != "table") ExpectFonts(list, label);
                }
                probe.Step = "";
                await RecordsAsync(section, host, zoom, repo, small, Choose);
            }
            finally
            {
                probe.Step = "";
                host.Close();
            }
        }

        // Шрифт списка и карточек — тот же, что у таблицы и всего текста программы (FontFamilyBase,
        // FontSizeBase), заголовок карточки и плашка — полужирные (FontWeightBold). Названия и
        // значения рисуют свои элементы, а не TextBlock: без шрифта у вида они брали шрифт окна.
        void ExpectFonts(ConstructorListView list, string label)
        {
            var family = (FontFamily)list.FindResource("FontFamilyBase")!;
            var size = (double)list.FindResource("FontSizeBase")!;
            var bold = (FontWeight)list.FindResource("FontWeightBold")!;
            var shown = list.GetVisualDescendants().Where(c => c.IsEffectivelyVisible).ToList();
            var cells = shown.OfType<ViewCell>().ToList();
            var texts = shown.OfType<ViewText>().ToList();
            Expect(cells.Count > 0 && cells.All(c => Equals(c.GetValue(ViewCell.FontFamilyProperty), family)
                                                     && c.GetValue(ViewCell.FontSizeProperty) == size)
                   && texts.Count > 0 && texts.All(c => Equals(c.GetValue(ViewText.FontFamilyProperty), family)),
                   $"{label}: шрифт названий и значений как у таблицы ({family}, {size})");
            if (list.Mode == CollectionViewLayout.Cards)
                Expect(texts.All(c => c.GetValue(ViewText.FontWeightProperty) == bold),
                       $"{label}: заголовок карточки полужирный, как в макете");
            else
                Expect(texts.All(c => c.GetValue(ViewText.FontSizeProperty) <= size),
                       $"{label}: название строки не крупнее текста таблицы");
        }

        // ── Записи в «Списке» и «Карточках»: как в таблице ─────────────────────────
        // Малая коллекция («Прогрев», 200 записей): щелчки с Ctrl и Shift, меню, цвет и скрытые
        // записи (общие с таблицей), нижняя панель, «Новая запись» без прыжков, линии в пикселях.
        async Task RecordsAsync(ConstructorControllerView section, Window host, LayoutTransformControl zoom,
                                ConstructorRepository repo, int small, Action<string> choose)
        {
            Console.WriteLine("Записи в списке и карточках:");
            var list = section.FindControl<ConstructorListView>("ListViewCtrl")!;
            var footer = section.FindControl<SmartBase.Controls.Components.FooterConstructor>("FooterConstructor")!;
            var label = footer.FindControl<TextBlock>("PageLabel")!;
            var scroll = list.FindControl<ScrollViewer>("ListScroll")!;
            section.OpenFrom(repo, small, "Прогрев");
            await Task.Delay(100);
            choose(CollectionViewLayout.List);
            Expect(await WaitAsync(() => list.IsVisible && list.Probe is { Busy: false, Total: 200, Loading: 0 }), "список «Прогрева» открыт");
            await Task.Delay(50);

            List<ViewRecordBox> Items(string kind) => list.GetVisualDescendants().OfType<ViewRecordBox>()
                .Where(b => b.IsVisible && b.Classes.Contains(kind) && !b.Classes.Contains("add") && b.Tag is int)
                .OrderBy(b => b.Bounds.Y).ThenBy(b => b.Bounds.X).ToList();
            Point Center(Control c) => c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), host)!.Value;
            async Task Click(Control c, RawInputModifiers keys = RawInputModifiers.None, MouseButton button = MouseButton.Left)
            {
                var at = Center(c);
                host.MouseMove(at, keys);
                host.MouseDown(at, button, keys);
                Expect(c.RenderTransform is null, "нажатие не сужает запись");
                host.MouseUp(at, button, keys);
                await Task.Delay(30);
            }
            int Id(ViewRecordBox b) => (int)b.Tag!;

            Expect(!list.GetVisualDescendants().OfType<Button>().Any(b => b.Classes.Contains("viewRow") || b.Classes.Contains("viewCard")),
                "записи — рамки, а не кнопки: у нажатия нет анимации сужения");
            var rows = Items("viewRow");
            await Click(rows[0]);
            Expect(list.SelectedRecordIds.SequenceEqual([Id(rows[0])]) && rows[0].Classes.Contains("selected"), "щелчок выделяет запись");
            await Click(rows[2], RawInputModifiers.Control);
            Expect(list.SelectedRecordIds.SequenceEqual([Id(rows[0]), Id(rows[2])]), "Ctrl добавляет запись в выделение");
            await Click(rows[5], RawInputModifiers.Control | RawInputModifiers.Shift);
            Expect(await WaitAsync(() => list.SelectedRecordIds.Count == 5), $"Ctrl+Shift — диапазон от последней выделенной ({list.SelectedRecordIds.Count})");
            await Click(rows[2], RawInputModifiers.Shift);
            Expect(list.SelectedRecordIds.Count == 4 && !list.SelectedRecordIds.Contains(Id(rows[2])), "Shift снимает запись из выделения");
            await Click(rows[3], button: MouseButton.Right);
            Expect(list.SelectedRecordIds.Count == 4, "правый щелчок внутри выделения его не сбрасывает");
            var menu = list.LastMenu;
            var texts = menu?.Items.OfType<MenuItem>().Select(i => string.Join(" ",
                (i.Header as Control)?.GetLogicalDescendants().OfType<TextBlock>().Select(x => x.Text) ?? [])).ToList() ?? [];
            foreach (var item in new[] { "Создать запись", "Изменить", "Дублировать", "Расположение", "Отображение",
                                         "Изменить цвет", "Сдвинуть вверх", "Сдвинуть вниз", "Удалить" })
                Expect(texts.Any(x => x.Contains(item)), $"в меню записи есть «{item}»");
            menu?.Close();
            list.ClearSelection();

            var colored = Id(rows[1]);
            var hidden = Id(rows[4]);
            var table = section.FindControl<TableView>("TableViewCtrl")!;
            var grid = table.FindControl<SmartBase.Views.ConstructorDb.DrawnGrid.GridPanel>("RecordsGrid")!;
            var expected = ((ISolidColorBrush)ColorTools.Fill("#FFD6D6")!).Color;
            bool Painted(string kind) => Items(kind).FirstOrDefault(b => Id(b) == colored)?.Background
                is ISolidColorBrush bg && bg.Color == expected;
            bool Ready(string mode) => list.IsVisible && list.Mode == mode && list.Probe is { Busy: false, Loading: 0, Total: 200 };
            async Task TableAsync()
            {
                var before = grid.Rows;
                choose("table");
                Expect(await WaitAsync(() => table.IsVisible && !ReferenceEquals(before, grid.Rows)
                    && grid.Rows?.FindCachedByRecordId(colored) != null), "таблица прочитала записи");
            }

            // Держим очередь записи, пока следующий вид не прочитает старое значение.
            // Повторно открывать коллекцию или звать Refresh из проверки нельзя.
            var writer = (SemaphoreSlim)typeof(ConstructorRepository).GetField("_structureWriter",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(repo)!;
            void Color(object view, string? hex) => view.GetType().GetMethod("ApplyRowStyle",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null,
                [typeof(List<int>), typeof(StyleAspect), typeof(string)], null)!
                .Invoke(view, [new List<int> { colored }, StyleAspect.Background, hex]);

            Color(list, "#FFD6D6");
            Expect(await WaitAsync(() => Painted("viewRow")), "цвет применен в списке");
            await TableAsync();
            Expect(grid.RowStyleOf(colored).Bg == "#FFD6D6", "цвет списка виден в таблице");
            await writer.WaitAsync();
            try
            {
                Color(table, null);
                choose("list");
                Expect(await WaitAsync(() => Ready("list")), "список открылся до завершения сохранения");
            }
            finally { writer.Release(); }
            await table.StyleUpdate;
            Expect(await WaitAsync(() => Ready("list") && !Painted("viewRow"), 2000),
                "после снятия фона в таблице список сам убрал старую заливку");

            choose("cards");
            Expect(await WaitAsync(() => Ready("cards") && !Painted("viewCard")), "карточка без заливки");
            await writer.WaitAsync();
            try
            {
                Color(list, "#FFD6D6");
                await TableAsync();
            }
            finally { writer.Release(); }
            Expect(await WaitAsync(() => grid.RowStyleOf(colored).Bg == "#FFD6D6"
                && grid.Rows?.FindCachedByRecordId(colored) is not null, 5000),
                "после сохранения цвета карточки открытая таблица обновилась");

            var page = new RecordPageView();
            var panel = new Window { Width = 500, Height = 750, Content = page };
            panel.Show();
            try
            {
                section.AttachRecordPanel(page, id => id == colored);
                section.FieldsChanged += (_, _) => page.ReloadFromDb();
                section.RecordValueEdited += (_, id) => { if (id == colored) page.ReloadFromDb(); };
                page.RecordChanged += (_, id) => section.RefreshRecordRow(id);
                page.Show(repo, colored, small);
                var title = page.FindControl<SmartBase.Controls.Components.NavbarPage>("HeaderBar")!.FindControl<TextBox>("TitleBox")!;
                var row = grid.Rows!.FindCachedByRecordId(colored)!;
                const string key = SmartBase.ViewModels.ConstructorDb.TableRowVm.TitleKey;
                var original = row[key];
                var statusKey = repo.GetFields(small).Single(f => f.FieldType == "status").Id!.Value.ToString();
                var oldStatus = row[statusKey];
                var status = oldStatus == "В работе" ? "Выполнено" : "В работе";
                row[statusKey] = status;
                Expect(await WaitAsync(() => page.DataContext is SmartBase.ViewModels.ConstructorDb.RecordPageViewModel vm
                    && vm.Properties.Single(p => p.Field.FieldType == "status").Value == status),
                    "значение свойства из таблицы появилось в открытой записи");
                row[key] = "Из таблицы";
                Expect(await WaitAsync(() => title.Text == "Из таблицы"), "название из таблицы появилось в открытой записи");
                foreach (var (mode, kind) in new[] { ("cards", "viewCard"), ("list", "viewRow") })
                {
                    choose(mode);
                    Expect(await WaitAsync(() => Ready(mode)), $"открыт вид {mode}");
                    Expect(Items(kind).Any(b => Id(b) == colored
                        && b.GetVisualDescendants().OfType<ViewCell>().Any(t => t.Text == status)),
                        $"значение свойства из таблицы видно в {mode}");
                    var text = "Из записи " + mode;
                    title.Text = text;
                    Expect(await WaitAsync(() => Ready(mode) && Items(kind).Any(b => Id(b) == colored
                        && b.GetVisualDescendants().OfType<ViewText>().Any(t => t.Text == text))),
                        $"изменение названия в записи видно в {mode}");
                }
                await TableAsync();
                Expect(grid.Rows!.FindCachedByRecordId(colored)?[key] == "Из записи list", "таблица получила название из записи");
                grid.Rows!.FindCachedByRecordId(colored)![statusKey] = oldStatus;
                title.Text = original;
                Color(table, null);
                await table.StyleUpdate;
                // Прямой вход в список: нет даже скрытой таблицы, у которой можно взять свойства.
                AppSettings.SaveConstructorView("list");
                section.OpenFrom(repo, small, "Прогрев");
                Expect(await WaitAsync(() => section.CurrentCollectionId == small && Ready("list") && grid.Rows is null),
                    "коллекция открыта сразу списком");
                page.Show(repo, colored, small);
                Expect(page.CanMoveTitleProvider!(false), "порядок свойств доступен панели без открытия таблицы");
                var move = (EventHandler<bool>)typeof(RecordPageView).GetField(nameof(RecordPageView.TitleMoveRequested),
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(page)!;
                move(page, false);
                Expect(await WaitAsync(() => Ready("list") && page.CanMoveTitleProvider!(true)),
                    "сдвиг свойства из панели обновил порядок в списке");
                move(page, true);
                Expect(await WaitAsync(() => Ready("list") && list.Columns.FirstOrDefault().Key == key),
                    "название вернулось на первое место");
                // Два сдвига подряд: второй — пока список еще перечитывает колонки после первого.
                // Порядок берется из базы внутри записи, поэтому второй сдвиг не отменяет первый.
                int TitleAt() => list.Columns.Select(c => c.Key).ToList().IndexOf(key);
                move(page, false);
                move(page, false);
                Expect(await WaitAsync(() => Ready("list") && TitleAt() == 2, 5000),
                    $"два быстрых сдвига из панели — оба в порядке свойств (название на месте {TitleAt()}, ждали 2)");
                move(page, true);
                Expect(await WaitAsync(() => Ready("list") && TitleAt() == 1), "название сдвинуто обратно на шаг");
                move(page, true);
                Expect(await WaitAsync(() => Ready("list") && TitleAt() == 0), "название снова первое");
                var change = (EventHandler<(StyleAspect, string?)>)typeof(RecordPageView)
                    .GetField(nameof(RecordPageView.TitleColorRequested),
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(page)!;
                // Цвет записи — раньше цвета колонки «Название»: колонка, окрашенная позже, у названия
                // перекрывает цвет записи, как в таблице.
                var rowColor = ((ISolidColorBrush)ColorTools.Fill("#D6E8FF")!).Color;
                bool Framed(string kind) => Items(kind).FirstOrDefault(b => Id(b) == colored)?.Background
                    is ISolidColorBrush bg && bg.Color == rowColor;
                Color(list, "#D6E8FF");
                Expect(await WaitAsync(() => Ready("list") && Framed("viewRow")), "цвет записи заливает строку списка");
                change(page, (StyleAspect.Background, "#FFD6D6"));
                bool TitlePainted(string kind) => Items(kind).Any(b => Id(b) == colored &&
                    b.GetVisualDescendants().OfType<ViewText>().Any(t => t.Background is ISolidColorBrush bg && bg.Color == expected));
                // Строка залита целиком, как в таблице, а название со своим цветом лежит на фоне вида:
                // полупрозрачные заливки не смешиваются.
                bool TitleOwn(string kind, bool own) => Items(kind).Any(b => Id(b) == colored &&
                    b.GetVisualDescendants().OfType<ViewText>().Any(t => t.Underlaid
                        && Equals(t.GetValue(ViewText.BaseProperty), AppTheme.Brush("BrushBg"))
                        && (own ? t.Background is ISolidColorBrush bg && bg.Color == expected : t.Background is null)));
                Expect(await WaitAsync(() => Ready("list") && TitlePainted("viewRow")), "цвет свойства из панели в списке");
                Expect(Framed("viewRow") && TitleOwn("viewRow", true),
                    "строка с цветом записи залита целиком, название со своим цветом — на подложке");
                choose("cards");
                Expect(await WaitAsync(() => Ready("cards") && TitlePainted("viewCard")), "цвет свойства из панели на карточке");
                Expect(Framed("viewCard") && TitleOwn("viewCard", true),
                    "карточка с цветом записи залита целиком, название со своим цветом — на подложке");
                await TableAsync();
                Expect(grid.ColumnStyleOf(key).Bg == "#FFD6D6", "цвет свойства из панели виден в таблице");
                change(page, (StyleAspect.Background, null));
                await table.StyleUpdate;
                choose("list");
                Expect(await WaitAsync(() => Ready("list") && !TitlePainted("viewRow")), "сброс цвета свойства виден в списке");
                // Сброс у колонки выставлен позже цвета записи: в таблице ячейка «Названия» без цвета,
                // и в списке название без цвета на фоне вида, а строка вокруг залита.
                Expect(Framed("viewRow") && TitleOwn("viewRow", false),
                    "сброшенный позже цвет колонки снимает цвет записи с названия, как в таблице");
                Color(list, null);
                Expect(await WaitAsync(() => Ready("list") && !Framed("viewRow")), "цвет записи снят");

                const System.Reflection.BindingFlags inner =
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var opened = typeof(ConstructorControllerView).GetField("_openGeneration", inner)!;

                // Обновление, пришедшее во время чтения снимка (вид меняется синхронно, снимок
                // читается в фоне, его продолжение ждет UI-поток): таблица показывает снимок и сразу
                // одним обновлением строк догоняет это обновление, а не читает снимок заново.
                var outsideField = typeof(ConstructorControllerView).GetField("_externalRevision", inner);
                long Outside() => outsideField is null ? -1 : (long)outsideField.GetValue(section)!;
                var outside = Outside();
                choose("table");
                section.RefreshRowsRemote();
                Expect(await WaitAsync(() => table.IsVisible && list.Probe.Total == 0
                        && grid.Rows?.FindCachedByRecordId(colored) != null),
                    "таблица показана после обновления во время чтения снимка");
                Expect(outsideField is not null && Outside() - outside == 2,
                    $"показанная таблица догнала обновление во время чтения (обновлений строк {Outside() - outside}, ждали 2)");
                // То же при перечитывании открытой коллекции (правка структуры, возврат в раздел).
                outside = Outside();
                section.Refresh();
                section.RefreshRowsRemote();
                var caught = await WaitAsync(() => Outside() - outside >= 2, 5000);
                await Task.Delay(300);   // и не больше одного догоняющего обновления
                Expect(caught && Outside() - outside == 2,
                    $"перечитанная коллекция догнала обновление во время чтения (обновлений строк {Outside() - outside}, ждали 2)");
                choose("list");
                Expect(await WaitAsync(() => Ready("list")), "список открыт перед потоком обновлений");

                // Поток обновлений строк снаружи (правки коллег приходят с каждым опросом базы) во
                // время перехода на таблицу и перечитывания коллекции: чтение снимка не начинается
                // заново на каждое обновление, таблица показывается. Обновление приходит на каждом
                // свободном шаге UI-потока (не чаще раза в 2 мс), то есть и во время каждого чтения
                // снимка: оно идет в фоне, а его продолжение встает в очередь после обновления.
                var storming = true;
                var sinceStorm = Stopwatch.StartNew();
                void Storm()
                {
                    if (!storming) return;
                    if (sinceStorm.ElapsedMilliseconds >= 2) { sinceStorm.Restart(); section.RefreshRowsRemote(); }
                    Dispatcher.UIThread.Post(Storm, DispatcherPriority.Background);
                }
                Dispatcher.UIThread.Post(Storm, DispatcherPriority.Background);
                try
                {
                    // Таблица видна еще до чтения снимка, и обновления под потоком перезагружают ее
                    // прежние строки. Конец перехода — снимок показан: список перед этим очищен.
                    choose("table");
                    Expect(await WaitAsync(() => table.IsVisible && list.Probe.Total == 0
                            && grid.Rows?.FindCachedByRecordId(colored) != null, 5000),
                        "переход на таблицу под потоком обновлений строк закончился");
                    var before = (int)opened.GetValue(section)!;
                    section.Refresh();
                    await Task.Delay(1500);
                    var reads = (int)opened.GetValue(section)! - before;
                    Expect(reads == 1, $"перечитывание коллекции под потоком обновлений — одно открытие ({reads})");
                }
                finally { storming = false; }
                choose("list");
                Expect(await WaitAsync(() => Ready("list")), "список снова открыт");

                // Первое открытие коллекции в списке: пока читается ее заголовок, раздел еще без
                // коллекции. Обновление, пришедшее за это время, догоняет первую страницу списка.
                outside = Outside();
                section.OpenFrom(repo, small, "Прогрев");
                section.RefreshRowsRemote();
                caught = await WaitAsync(() => Ready("list") && Outside() - outside >= 2, 5000);
                await Task.Delay(300);
                Expect(caught && Outside() - outside == 2,
                    $"открытая в списке коллекция догнала обновление во время открытия (обновлений строк {Outside() - outside}, ждали 2)");
                AppSettings.SaveConstructorView("table");
            }
            finally { panel.Close(); }

            // Скрытая окном «Отображение записей» запись не видна и в списке.
            await repo.StructureWriteAsync(r => r.SaveRecordDisplay(small, [(hidden, false, 1)]));
            list.Refresh(null);
            Expect(await WaitAsync(() => list.Probe is { Busy: false, Total: 199 } && Items("viewRow").All(b => Id(b) != hidden)),
                $"скрытая запись не видна в списке ({list.Probe.Total})");
            await repo.StructureWriteAsync(r => r.SaveRecordDisplay(small, [(hidden, true, 1)]));
            list.Refresh(null);
            await WaitAsync(() => list.Probe is { Busy: false, Total: 200 });

            // Нижняя панель: диапазон и листание, как у таблицы.
            Expect(await WaitAsync(() => label.Text?.StartsWith("1 –") == true && label.Text.Contains("из 200")),
                $"нижняя панель: «{label.Text}»");
            var first = label.Text;
            footer.FindControl<Button>("NextPageBtn")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Expect(await WaitAsync(() => label.Text != first && label.Text?.StartsWith("1 –") == false), $"«›» листает: «{label.Text}»");
            footer.FindControl<Button>("LastRowBtn")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Expect(await WaitAsync(() => label.Text?.Contains("– 200 из 200") == true), $"«››» — к последней: «{label.Text}»");

            // «Новая запись»: встает на место плитки, ничего не мелькает и не прыгает.
            foreach (var mode in new[] { CollectionViewLayout.List, CollectionViewLayout.Cards })
            {
                if (mode == CollectionViewLayout.Cards)
                {
                    choose(mode);
                    await WaitAsync(() => list.Mode == mode && list.Probe is { Busy: false, Loading: 0 });
                    footer.FindControl<Button>("LastRowBtn")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    await WaitAsync(() => !list.Probe.Busy && list.Probe.End == list.Probe.Total);
                }
                await Task.Delay(50);
                var add = list.GetVisualDescendants().OfType<ViewRecordBox>().Single(b => b.IsVisible && b.Classes.Contains("add"));
                var before = (Offset: scroll.Offset.Y, Total: list.Probe.Total);
                var addAt = add.TranslatePoint(default, list)!.Value;
                var (fewest, blank) = (int.MaxValue, 0);
                // Нажатие без пауз: что на экране, смотрим с первого же кадра после него.
                var press = Center(add);
                host.MouseMove(press);
                host.MouseDown(press, MouseButton.Left);
                host.MouseUp(press, MouseButton.Left);
                var watch = Stopwatch.StartNew();
                while (watch.ElapsedMilliseconds < 10_000 && !(list.Probe is { Busy: false } p && p.Total == before.Total + 1))
                {
                    scroll.UpdateLayout();
                    fewest = Math.Min(fewest, list.Probe.Visible);
                    blank = Math.Max(blank, list.Probe.Blank);
                    await Task.Delay(2);
                }
                fewest = Math.Min(fewest, list.Probe.Visible);
                await Task.Delay(50);
                var what = mode == CollectionViewLayout.List ? "список" : "карточки";
                Expect(list.Probe.Total == before.Total + 1, $"{what}: запись создана ({list.Probe.Total})");
                Expect(fewest > 0 && blank == 0, $"{what}: записи не пропадали с экрана (видно не меньше {fewest}, пусто {blank})");
                Expect(Math.Abs(scroll.Offset.Y - before.Offset) < 1, $"{what}: прокрутка на месте ({before.Offset:0} → {scroll.Offset.Y:0})");
                var created = Items(mode == CollectionViewLayout.List ? "viewRow" : "viewCard").Last();
                var createdAt = created.TranslatePoint(default, list)!.Value;
                Expect(Math.Abs(createdAt.Y - addAt.Y) < 1 && Math.Abs(createdAt.X - addAt.X) < 1,
                    $"{what}: новая запись на месте «Новой записи»");
                Expect(list.SelectedRecordIds.SequenceEqual([Id(created)]), $"{what}: новая запись выделена");
                var made = Id(created);
                await Task.Run(() => repo.DeleteRecordsIsolated([made], new Progress<int>()));
                list.Refresh(-1);
                await WaitAsync(() => list.Probe is { Busy: false, Total: 200 });
            }

            // Линии: в один экранный пиксель на любом масштабе приложения, как у таблицы.
            host.MouseMove(new Point(2, 2));
            list.ClearSelection();
            var line = (AppTheme.Brush("BrushSeparator") as ISolidColorBrush)!.Color;
            foreach (var mode in new[] { CollectionViewLayout.List, CollectionViewLayout.Cards })
            {
                choose(mode);
                await WaitAsync(() => list.Mode == mode && list.Probe is { Busy: false, Loading: 0 });
                scroll.Offset = new Vector(0, 37.3);
                foreach (var scale in new[] { 0.8, 0.9, 1.0, 1.1, 1.25 })
                {
                    Scaling.SetScale(scale);
                    zoom.LayoutTransform = new ScaleTransform(scale, scale);
                    await Task.Delay(150);
                    host.UpdateLayout();
                    await Task.Delay(100);
                    var widths = LineWidths(host, list, mode, line);
                    if (scale == 1.0)
                        using (var shot = host.CaptureRenderedFrame()) shot?.Save(Path.Combine(directory, $"view-{mode}.png"));
                    Expect(widths.Count > 4 && widths.All(w => w == 1),
                        $"{(mode == CollectionViewLayout.List ? "список" : "карточки")} при {scale:P0}: линии в пиксель ({widths.Count} шт., толщины {string.Join(",", widths.Distinct())})");
                }
            }
            Scaling.SetScale(1.0);
            zoom.LayoutTransform = null;
        }

        // Созданы только строки или ряды экрана и по ряду над и под ним, видны — не больше.
        void ExpectWindow(ConstructorListView view, ScrollViewer scroll, string when)
        {
            var (created, visible) = (view.Probe.Created, view.Probe.Visible);
            var limit = ((int)Math.Ceiling(scroll.Viewport.Height / view.Probe.Pitch) + 3) * view.Probe.Columns;
            Expect(visible > 0 && visible <= created && created <= limit,
                $"{when}: создано {created}, видно {visible} из {view.Probe.Total} (предел {limit})");
        }

        // Полоса свойств «Списка» в узком окне: видна, название закреплено слева шириной TitleMin,
        // свойства уходят под полосу и обрезаны слева от нее; в широком окне полосы снова нет.
        async Task RowScrollAsync(Window window, ConstructorListView view)
        {
            var bar = view.FindControl<ScrollBar>("RowScrollBar")!;
            Expect(!bar.IsVisible, "в широком окне полосы под списком нет");
            var width = window.Width;
            window.Width = 480;
            Expect(await WaitAsync(() => bar.IsVisible && bar.Maximum > 0 && !view.Probe.Busy), $"узкое окно — полоса под списком (сдвиг до {bar.Maximum:0})");
            ViewRowPanel First() => view.GetVisualDescendants().OfType<ViewRecordBox>()
                .Where(b => b.IsVisible && b.Classes.Contains("viewRow") && b.Tag is int && b.Child is ViewRowPanel)
                .OrderBy(b => b.Bounds.Y).Select(b => (ViewRowPanel)b.Child!).First();
            Control Title(ViewRowPanel row) => (Control)row.Children[0];
            Control Cell(ViewRowPanel row) => ((Panel)row.Children[1]).Children[0];
            double X(Control c) => c.TranslatePoint(default, view)!.Value.X;
            var row = First();
            var (title, cell) = (X(Title(row)), X(Cell(row)));
            Expect(Math.Abs(Title(row).Bounds.Width - ViewRowPanel.TitleMin) < 0.5 && Title(row) is ViewText { Text.Length: > 0 },
                $"название видно и закреплено шириной {ViewRowPanel.TitleMin} (сейчас {Title(row).Bounds.Width:0.#})");
            bar.Value = bar.Maximum;
            await Task.Delay(50);
            row = First();
            Expect(Math.Abs(X(Title(row)) - title) < 0.5, $"полоса не двигает название ({title:0.#} → {X(Title(row)):0.#})");
            Expect(Math.Abs(X(Cell(row)) - (cell - bar.Maximum)) < 0.5 && ((Panel)row.Children[1]).ClipToBounds,
                $"свойства сдвинуты на {bar.Maximum:0} и обрезаны у названия ({cell:0.#} → {X(Cell(row)):0.#})");
            window.Width = width;
            Expect(await WaitAsync(() => !bar.IsVisible && !view.Probe.Busy), "широкое окно — полосы снова нет");
            row = First();
            Expect(Math.Abs(X(Cell(row)) - cell) < 0.5 || X(Cell(row)) > cell, "свойства вернулись на место");
        }

        // Фон выделенной карточки не выходит за ее рамку: снаружи рамки — фон списка, первая
        // точка не цвета фона — линия рамки, а не заливка выделения.
        async Task FillInsideFrameAsync(Window window, ConstructorListView view, string when)
        {
            var card = view.GetVisualDescendants().OfType<ViewRecordBox>()
                .Where(b => b.IsVisible && b.Classes.Contains("viewCard") && !b.Classes.Contains("add") && b.Tag is int)
                .Where(b => b.TranslatePoint(default, view) is { } at && at.Y >= 0 && at.Y + b.Bounds.Height <= view.Bounds.Height)
                .OrderBy(b => b.Bounds.Y).ThenBy(b => b.Bounds.X).FirstOrDefault();
            Expect(card is not null, $"{when}: карточка на экране");
            if (card is null) return;
            var center = card.TranslatePoint(new Point(card.Bounds.Width / 2, card.Bounds.Height / 2), window)!.Value;
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            Expect(await WaitAsync(() => card.Classes.Contains("selected")), $"{when}: карточка выделена");
            await Task.Delay(50);
            using var frame = window.CaptureRenderedFrame()!;
            using var locked = frame.Lock();
            var stride = locked.RowBytes;
            var pixels = new byte[stride * locked.Size.Height];
            System.Runtime.InteropServices.Marshal.Copy(locked.Address, pixels, 0, pixels.Length);
            var scale = locked.Size.Width / window.Bounds.Width;
            Color At(int x, int y) { var i = y * stride + x * 4; return Color.FromRgb(pixels[i + 2], pixels[i + 1], pixels[i]); }
            int Diff(Color a, Color b) => Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);
            var back = (AppTheme.Brush("BrushBg") as ISolidColorBrush)!.Color;
            var line = (AppTheme.Brush("BrushAccent") as ISolidColorBrush)!.Color;
            var fill = (AppTheme.Brush("BrushAccentLight") as ISolidColorBrush)!.Color;
            PixelPoint Px(Point p) => card.TranslatePoint(p, window) is { } q ? new PixelPoint((int)Math.Floor(q.X * scale), (int)Math.Floor(q.Y * scale)) : default;
            var (w, h) = (card.Bounds.Width, card.Bounds.Height);
            foreach (var (label, from, to) in new[]
            {
                ("слева", Px(new Point(-4, h / 2)), Px(new Point(6, h / 2))),
                ("справа", Px(new Point(w + 4, h / 2)), Px(new Point(w - 6, h / 2))),
                ("сверху", Px(new Point(w / 2, -4)), Px(new Point(w / 2, 6))),
                ("снизу", Px(new Point(w / 2, h + 4)), Px(new Point(w / 2, h - 6))),
            })
            {
                var steps = Math.Max(Math.Abs(to.X - from.X), Math.Abs(to.Y - from.Y));
                Color? first = null;
                for (var k = 0; k <= steps && first is null; k++)
                {
                    var x = from.X + Math.Sign(to.X - from.X) * k;
                    var y = from.Y + Math.Sign(to.Y - from.Y) * k;
                    var c = At(x, y);
                    if (Diff(c, back) > 12) first = c;
                }
                Expect(first is { } f && Diff(f, line) < Diff(f, fill),
                    $"{when}, {label}: снаружи рамки фон списка, первой идет линия рамки, а не заливка ({first})");
            }
        }

        void ExpectFixedHeights(ConstructorListView view, string kind)
        {
            var heights = view.GetVisualDescendants().OfType<ViewRecordBox>()
                .Where(b => b.IsVisible && b.Classes.Contains(kind) && !b.Classes.Contains("add"))
                .Select(b => b.Bounds.Height).Distinct().ToList();
            var expected = kind == "viewCard" ? view.Probe.Pitch - 12 : view.Probe.Pitch;
            Expect(heights.Count == 1 && Math.Abs(heights[0] - expected) < 0.5, $"высота одна на все: {string.Join(", ", heights)}");
        }
    }

    // Паузы по шагам сценария; у самых долгих — где был UI-поток (выборки стеков).
    private static void Report(StallProbe probe, Sampler? sampler, int uiThread, double stallMs, double opsMs,
                               ref int checks, ref int failures)
    {
        List<StallProbe.Stall> stalls;
        lock (probe.Stalls) stalls = [.. probe.Stalls.Where(s => s.Step.Length > 0)];
        double Limit(string step) => step.Contains("прокрутка", StringComparison.Ordinal) ? stallMs : opsMs;
        Console.WriteLine($"Паузы UI-потока от 30 мс по шагам (порог прокрутки {stallMs} мс, разовых действий {opsMs} мс):");
        foreach (var group in stalls.GroupBy(s => s.Step))
            Console.WriteLine($"  {group.Key}: {group.Count()}, от {Limit(group.Key)} мс: {group.Count(s => s.Ms >= Limit(group.Key))}, " +
                              $"самая долгая {group.Max(s => s.Ms):F0} мс");
        // Разовое построение окна может вытеснить из первых трех строк все
        // паузы прокрутки. Показываем отдельно худшие прыжки каждого вида.
        var longest = stalls.OrderByDescending(s => s.Ms).Take(3)
            .Union(stalls.Where(s => s.Step.Contains("прокрутка", StringComparison.Ordinal))
                .GroupBy(s => s.Step).SelectMany(g => g.OrderByDescending(s => s.Ms).Take(3)))
            .ToList();
        if (sampler is not null && uiThread != 0 && longest.Count > 0)
        {
            var spans = longest.Select(s => new Sampler.Span(s.StartUtc, s.StartUtc.AddMilliseconds(s.Ms), s.Step)).ToList();
            Sampler.Collect(sampler.Path, uiThread, spans);
            foreach (var span in spans)
            {
                Console.WriteLine($"  пауза {(span.EndUtc - span.StartUtc).TotalMilliseconds:F0} мс ({span.Label}):");
                foreach (var (share, key) in Sampler.Top(span, top: 3))
                    Console.WriteLine($"    {share,3:F0}% {key}");
            }
        }
        checks++;
        var over = stalls.Count(s => s.Ms >= Limit(s.Step));
        if (over > 0) failures++;
        Console.WriteLine($"  {(over == 0 ? "OK" : "РАСХОЖДЕНИЕ")}: пауз дольше порога — {over}");
    }

    // Записи, значения статуса, даты, числа, исполнителя и описания — пачкой SQL, как генератор стенда.
    private static void Seed(AppDbContext context, int collection, int status, int date, int amount, int executor, int description, int records)
    {
        using var tx = context.Database.BeginTransaction();
        context.Database.ExecuteSqlRaw($"""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {records})
            INSERT INTO db_records (CollectionId, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy, Position, StartDt, EndDt, AllDay, Title)
            SELECT {collection}, '2026-12-01T09:00:00Z', '2026-12-01T09:00:00Z', 'Стенд', 'Стенд', i * 10, NULL, NULL, 0, 'Запись ' || i FROM n
            """);
        // На миллионах записей число, исполнитель и описание — у каждой десятой: база меньше в разы.
        var some = records > 1_000_000 ? " AND Id % 10 = 0" : "";
        void Values(int field, string expression, string where = "") => context.Database.ExecuteSqlRaw(
            $"INSERT INTO db_field_values (RecordId, FieldId, Value) SELECT Id, {field}, {expression} FROM db_records WHERE CollectionId = {collection}{where}");
        Values(status, "CASE Id % 3 WHEN 0 THEN 'Запланировано' WHEN 1 THEN 'В работе' ELSE 'Выполнено' END");
        Values(date, "printf('2026-%02d-%02d', Id % 12 + 1, Id % 28 + 1)");
        Values(amount, "CAST(Id % 500 AS TEXT)", some);
        Values(executor, "CASE Id % 2 WHEN 0 THEN 'Иванов Алексей Сергеевич' ELSE 'Петрова Мария Андреевна' END", some);
        Values(description, "'## Описание ' || Id || char(10) || 'Текст записи **номер** ' || Id || ' — достаточно длинный, чтобы занять несколько строк карточки и обрезаться многоточием.'", some);
        tx.Commit();
    }

    // Быстрая прокрутка ползунком: вся длина за 120 шагов по кадру (около двух секунд), затем
    // ожидание последнего окна.
    // На каждом шаге — сколько мест экрана пусто (ни записи, ни «Загрузка…») после раскладки,
    // то есть в кадре, который видит человек.
    private static async Task<(int Blank, int Loading)> ScrollAsync(ScrollViewer scroll, ConstructorListView view, int steps = 120)
    {
        var (blank, loading) = (0, 0);
        for (var i = 1; i <= steps; i++)
        {
            scroll.Offset = new Vector(0, (scroll.Extent.Height - scroll.Viewport.Height) * i / steps);
            await Task.Delay(16);
            scroll.UpdateLayout();
            blank = Math.Max(blank, view.Probe.Blank);
            loading = Math.Max(loading, view.Probe.Loading);
        }
        await WaitAsync(() => !view.Probe.Busy && view.Probe.End == view.Probe.Total);
        return (blank, loading);
    }

    private static async Task JumpAsync(ScrollViewer scroll, ConstructorListView view, double share)
    {
        scroll.Offset = new Vector(0, (scroll.Extent.Height - scroll.Viewport.Height) * share);
        await Task.Delay(50);
        await WaitAsync(() => !view.Probe.Busy);
    }

    // Толщины линий записей в пикселях кадра: у строки списка — разделитель снизу (столбец пикселей
    // у правого края строки, где нет текста), у карточки — верх и низ рамки (столбец у правого
    // края) и левый край (ряд пикселей посередине). Пиксель линии — заметно темнее фона; толщина —
    // число таких пикселей подряд, а линия, размытая на два пикселя, дала бы 2.
    private static List<int> LineWidths(Window host, ConstructorListView list, string mode, Color line)
    {
        using var frame = host.CaptureRenderedFrame() ?? throw new InvalidOperationException("Кадр не снят.");
        using var buffer = frame.Lock();
        var (width, height, stride) = (buffer.Size.Width, buffer.Size.Height, buffer.RowBytes);
        var pixels = new byte[stride * height];
        System.Runtime.InteropServices.Marshal.Copy(buffer.Address, pixels, 0, pixels.Length);
        var scale = host.RenderScaling;
        Color At(int x, int y)
        {
            var i = y * stride + x * 4;
            return Color.FromRgb(pixels[i + 2], pixels[i + 1], pixels[i]);
        }
        static int Diff(Color a, Color b) => Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);
        var widths = new List<int>();
        // Пиксели вдоль отрезка: подряд идущие «линейные» дают одну линию.
        void Scan(IEnumerable<(int X, int Y)> path, Color background)
        {
            var threshold = Math.Max(6, Diff(line, background) / 3);
            var run = 0;
            foreach (var (x, y) in path)
            {
                if (x < 0 || y < 0 || x >= width || y >= height) continue;
                if (Diff(At(x, y), background) >= threshold) run++;
                else if (run > 0) { widths.Add(run); run = 0; }
            }
            if (run > 0) widths.Add(run);
        }
        PixelPoint Px(Control c, Point p) => c.TranslatePoint(p, host) is { } q
            ? new PixelPoint((int)Math.Floor(q.X * scale), (int)Math.Floor(q.Y * scale)) : default;
        var kind = mode == CollectionViewLayout.List ? "viewRow" : "viewCard";
        var items = list.GetVisualDescendants().OfType<ViewRecordBox>()
            .Where(b => b.IsVisible && b.Classes.Contains(kind) && !b.Classes.Contains("add") && b.Tag is int)
            .Where(b => b.TranslatePoint(default, list) is { } at && at.Y >= 0 && at.Y + b.Bounds.Height <= list.Bounds.Height)
            .OrderBy(b => b.Bounds.Y).ThenBy(b => b.Bounds.X)
            .ToList();
        if (items.Count == 0) return widths;
        var background = (AppTheme.Brush("BrushBg") as ISolidColorBrush)!.Color;
        if (mode == CollectionViewLayout.List)
        {
            var top = Px(items.First(), default);
            var bottom = Px(items.Last(), new Point(0, items.Last().Bounds.Height));
            var x = Px(items.First(), new Point(items.First().Bounds.Width - 6, 0)).X;
            Scan(Enumerable.Range(top.Y + 2, Math.Max(0, bottom.Y - top.Y)).Select(y => (x, y)), background);
            return widths;
        }
        foreach (var card in items.Take(6))
        {
            var (w, h) = (card.Bounds.Width, card.Bounds.Height);
            var x = Px(card, new Point(w - 14, 0)).X;
            var (y0, y1) = (Px(card, new Point(0, -3)).Y, Px(card, new Point(0, h + 3)).Y);
            Scan(Enumerable.Range(y0, Math.Max(0, y1 - y0)).Select(y => (x, y)), background);
            var y = Px(card, new Point(0, h / 2)).Y;
            var (x0, x1) = (Px(card, new Point(-3, 0)).X, Px(card, new Point(4, 0)).X);
            Scan(Enumerable.Range(x0, Math.Max(0, x1 - x0)).Select(xx => (xx, y)), background);
        }
        return widths;
    }

    private static int FirstVisible(ScrollViewer scroll, ConstructorListView view) =>
        (int)Math.Max(0, (scroll.Offset.Y - (view.Mode == CollectionViewLayout.Cards ? 10 : 0)) / view.Probe.Pitch) * view.Probe.Columns;

    private static async Task<bool> WaitAsync(Func<bool> done, int timeoutMs = 10_000)
    {
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < timeoutMs)
        {
            if (done()) return true;
            await Task.Delay(10);
        }
        return done();
    }

    private static async Task<bool> WaitForAsync(Func<Task<bool>> done, int timeoutMs = 10_000)
    {
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < timeoutMs)
        {
            if (await done()) return true;
            await Task.Delay(20);
        }
        return await done();
    }

    internal sealed class MemorySettings : ISettingsDatabase
    {
        private readonly Dictionary<string, string> _values = [];
        public bool Has(string key) => _values.ContainsKey(key);
        public string? Get(string key) => _values.GetValueOrDefault(key);
        public void Set(string key, string value) => _values[key] = value;
        public void Remove(string key) => _values.Remove(key);
        public IReadOnlyList<string> KeysWithPrefix(string prefix) =>
            _values.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
    }
}
