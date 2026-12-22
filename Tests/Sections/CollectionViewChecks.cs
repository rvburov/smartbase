using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.EntityFrameworkCore;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Database.Repositories;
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
    private const int Records = 100_000;

    public static int Run(double stallMs, double opsMs, bool trace)
    {
        AppBuilder.Configure<SmartBase.App>()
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

        var directory = Path.Combine(Path.GetTempPath(), "sb-collection-views-" + Guid.NewGuid().ToString("N"));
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
                db = DatabaseManager.Open(7301, "Виды", Path.Combine(directory, "views.db"));
                var repo = db.Constructor;
                var collection = repo.AddCollection(new DbCollection { Name = "Сто тысяч" }).Id!.Value;
                int Field(string name, string type, int position) =>
                    repo.AddField(new DbField { CollectionId = collection, Name = name, FieldType = type, Position = position }).Id!.Value;
                // Выбор свойств в базе стенд читает в фоне, как программа: на UI-потоке — только вид.
                Task<ConstructorRepository.ViewPropertyMarks> Marks() => repo.StructureReadAsync(r => r.GetViewProperties(collection));
                var status = Field("Статус", "status", 1000);
                var date = Field("Дата", "date", 2000);
                var amount = Field("Количество", "number", 3000);
                var executor = Field("Исполнитель", "user", 4000);
                var description = repo.EnsureDescriptionField(collection);
                var seed = Stopwatch.StartNew();
                Seed(db.Context, collection, status, date, amount, executor, description, Records);
                Console.WriteLine($"База: {Records} записей за {seed.ElapsedMilliseconds} мс");
                var small = repo.AddCollection(new DbCollection { Name = "Прогрев" }).Id!.Value;
                Seed(db.Context, small,
                     repo.AddField(new DbField { CollectionId = small, Name = "Статус", FieldType = "status", Position = 1000 }).Id!.Value,
                     repo.AddField(new DbField { CollectionId = small, Name = "Дата", FieldType = "date", Position = 2000 }).Id!.Value,
                     repo.AddField(new DbField { CollectionId = small, Name = "Количество", FieldType = "number", Position = 3000 }).Id!.Value,
                     repo.AddField(new DbField { CollectionId = small, Name = "Исполнитель", FieldType = "user", Position = 4000 }).Id!.Value,
                     repo.EnsureDescriptionField(small), 200);

                var view = new ConstructorListView();
                window = new Window { Width = 1200, Height = 800, Content = view };
                window.Show();
                var scroll = view.FindControl<ScrollViewer>("ListScroll")!;
                await Task.Delay(50);

                // Прогрев: первое открытие обоих видов на малой коллекции, до пробы.
                var warm = Stopwatch.StartNew();
                view.Load(repo, small, mode: CollectionViewLayout.List);
                await WaitAsync(() => view.Probe is { Busy: false, End: > 0 });
                var warmList = warm.ElapsedMilliseconds;
                warm.Restart();
                view.Load(repo, small, mode: CollectionViewLayout.Cards);
                await WaitAsync(() => view.Probe is { Busy: false, End: > 0 });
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
                Expect(await WaitAsync(() => view.Probe is { Busy: false, Total: Records, End: > 0 }, 30_000),
                    $"первое окно и точное число записей за {open.ElapsedMilliseconds} мс");
                Expect(view.Probe.Shown.SequenceEqual(["Статус", "Дата"]), $"без выбора — статус и дата: {string.Join(", ", view.Probe.Shown)}");
                ExpectWindow(view, scroll, "после открытия");
                ExpectFixedHeights(view, "viewRow");

                probe.Step = "список: прокрутка";
                await ScrollAsync(scroll, view);
                Expect(view.Probe.End == Records && view.Probe.Visible > 0, "дошли до последней записи");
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
                Expect(await WaitAsync(() => !view.Probe.Busy && view.Probe.Pitch == 52), $"описание под названием: строка 52 (сейчас {view.Probe.Pitch})");
                Expect(Math.Abs(FirstVisible(scroll, view) - before) <= 1, "строка выше — место в списке то же");
                ExpectFixedHeights(view, "viewRow");
                ConstructorSettings.SetListDescription(false);
                await WaitAsync(() => !view.Probe.Busy && view.Probe.Pitch == 38);

                // Окно выбора: правка видна сразу, пишется в базу, место не сбрасывается.
                var offset = scroll.Offset;
                Expect(view.ToggleProperty(amount.ToString(), on: false), "снять «Количество» в окне");
                Expect(await WaitAsync(() => !view.Probe.Busy && !view.Probe.Shown.Contains("Количество")), "строки без «Количества»");
                Expect(await WaitForAsync(async () => (await Marks()).List?.Contains(amount.ToString()) == false), "выбор записан в базу");
                Expect(Math.Abs(scroll.Offset.Y - offset.Y) < 1, "прокрутка не сбросилась");
                view.ResetProperties();
                Expect(await WaitForAsync(async () => (await Marks()).List is null), "«Сбросить» снимает выбор в базе");

                // ── Карточки ─────────────────────────────────────────────────────
                Console.WriteLine("Карточки:");
                probe.Step = "карточки: открытие";
                open.Restart();
                view.Load(repo, collection, mode: CollectionViewLayout.Cards);
                Expect(await WaitAsync(() => view.Probe is { Busy: false, Total: Records, End: > 0 }, 30_000), $"первое окно за {open.ElapsedMilliseconds} мс");
                Expect(view.Probe.Columns == 5, $"средние карточки при 1200 — пять в ряду (сейчас {view.Probe.Columns})");
                Expect(view.Probe.Pitch == 122 + 12, $"высота ряда 134 (сейчас {view.Probe.Pitch})");
                ExpectWindow(view, scroll, "после открытия");
                ExpectFixedHeights(view, "viewCard");

                probe.Step = "карточки: прокрутка";
                await ScrollAsync(scroll, view);
                Expect(view.Probe.End == Records && view.Probe.Visible > 0, "дошли до последней карточки");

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
        try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        Console.WriteLine($"Проверок: {checks}, расхождений: {failures}");
        return failures == 0 ? 0 : 1;

        void Expect(bool condition, string text)
        {
            checks++;
            if (!condition) failures++;
            Console.WriteLine($"  {(condition ? "OK" : "РАСХОЖДЕНИЕ")}: {text}");
        }

        // Созданы только строки или ряды экрана и по ряду над и под ним, видны — не больше.
        void ExpectWindow(ConstructorListView view, ScrollViewer scroll, string when)
        {
            var (created, visible) = (view.Probe.Created, view.Probe.Visible);
            var limit = ((int)Math.Ceiling(scroll.Viewport.Height / view.Probe.Pitch) + 3) * view.Probe.Columns;
            Expect(visible > 0 && visible <= created && created <= limit,
                $"{when}: создано {created}, видно {visible} из {view.Probe.Total} (предел {limit})");
        }

        void ExpectFixedHeights(ConstructorListView view, string kind)
        {
            var heights = view.GetVisualDescendants().OfType<Button>()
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
        var longest = stalls.OrderByDescending(s => s.Ms).Take(3).ToList();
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
        void Values(int field, string expression) => context.Database.ExecuteSqlRaw(
            $"INSERT INTO db_field_values (RecordId, FieldId, Value) SELECT Id, {field}, {expression} FROM db_records WHERE CollectionId = {collection}");
        Values(status, "CASE Id % 3 WHEN 0 THEN 'Запланировано' WHEN 1 THEN 'В работе' ELSE 'Выполнено' END");
        Values(date, "printf('2026-%02d-%02d', Id % 12 + 1, Id % 28 + 1)");
        Values(amount, "CAST(Id % 500 AS TEXT)");
        Values(executor, "CASE Id % 2 WHEN 0 THEN 'Иванов Алексей Сергеевич' ELSE 'Петрова Мария Андреевна' END");
        Values(description, "'## Описание ' || Id || char(10) || 'Текст записи **номер** ' || Id || ' — достаточно длинный, чтобы занять несколько строк карточки и обрезаться многоточием.'");
        tx.Commit();
    }

    // Быстрая прокрутка ползунком: вся длина за 120 шагов по кадру (около двух секунд), затем
    // ожидание последнего окна.
    private static async Task ScrollAsync(ScrollViewer scroll, ConstructorListView view, int steps = 120)
    {
        for (var i = 1; i <= steps; i++)
        {
            scroll.Offset = new Vector(0, (scroll.Extent.Height - scroll.Viewport.Height) * i / steps);
            await Task.Delay(16);
        }
        await WaitAsync(() => !view.Probe.Busy && view.Probe.End == view.Probe.Total);
    }

    private static async Task JumpAsync(ScrollViewer scroll, ConstructorListView view, double share)
    {
        scroll.Offset = new Vector(0, (scroll.Extent.Height - scroll.Viewport.Height) * share);
        await Task.Delay(50);
        await WaitAsync(() => !view.Probe.Busy);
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

    private sealed class MemorySettings : ISettingsDatabase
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
