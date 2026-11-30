using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using SmartBase.Controls.Dialogs;
using SmartBase.Controls.Widgets;
using SmartBase.Core.Models;
using SmartBase.Utils;

namespace SmartBase.Tests.WindowPlacement;

/// <summary>Настоящие служебные формы: размер меняется их обработчиками,
/// а не подменой Content окна. Нативный сдвиг при resize предоставляет общий стенд.</summary>
internal static class ServiceWindowChecks
{
    public static void Run(Window owner, Action<bool, string> check, Action<Window> settle,
                           Func<Window, IDisposable> nativeShift)
    {
        var shortcutAction = ShortcutActions.All.First(action => action.Rebindable);
        var freeKey = new[] { Key.F12, Key.F11, Key.F10 }.First(key =>
            ShortcutSettings.ConflictOf(new ShortcutGesture(key,
                KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift), shortcutAction.Id) is null);
        Exercise("Захват сочетания", () => new ShortcutCaptureDialog(shortcutAction), (window, mark) =>
        {
            window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.A, RawInputModifiers.None);
            mark("needs-modifier");
            check(Find<NoticeBanner>(window, "NoticeBanner").IsVisible,
                "Захват сочетания: клавиша без модификатора не вызвала отказ.");
            var modifiers = RawInputModifiers.Control | RawInputModifiers.Alt | RawInputModifiers.Shift;
            window.KeyPressQwerty(Enum.Parse<PhysicalKey>(freeKey.ToString()), modifiers);
            window.KeyReleaseQwerty(Enum.Parse<PhysicalKey>(freeKey.ToString()), modifiers);
            mark("free-shortcut");
            check(!Find<NoticeBanner>(window, "NoticeBanner").IsVisible
                && Find<Button>(window, "ConfirmBtn").IsEnabled,
                "Захват сочетания: свободное сочетание не убрало отказ.");
        });

        Exercise("Прогресс операции", () => new ProgressDialog(), (window, mark) =>
        {
            var progress = (ProgressDialog)window;
            progress.EnableCancel(() => { });
            progress.SetProgress(.1, "Чтение");
            progress.SetInfo("");
            mark("short-phase");
            progress.SetProgress(.7, "Проверка и подготовка записей коллекции с длинным пользовательским названием "
                + "перед сохранением результатов обработки в выбранную базу данных");
            progress.SetInfo("Обработано записей: 123456");
            mark("long-phase-and-info");
            progress.SetSaving("Запись");
            progress.SetInfo("");
            mark("saving");
            check(Find<Button>(window, "CancelBtn").IsVisible,
                "Прогресс операции: включение отмены не показало кнопку.");
        });

        void Exercise(string name, Func<Window> create, Action<Window, Action<string>> cycle)
        {
            var window = create();
            try
            {
                window.Show(owner);
                settle(window);
                using var native = nativeShift(window);
                var heights = new HashSet<double> { Math.Round(window.ClientSize.Height) };
                var width = window.ClientSize.Width;
                foreach (var manual in new[] { false, true })
                {
                    if (manual)
                    {
                        window.Position += new PixelVector(31, 17);
                        settle(window);
                    }
                    var anchor = window.Position;
                    var positions = new Dictionary<string, PixelPoint>(StringComparer.Ordinal);
                    for (var pass = 0; pass < 3; pass++)
                    {
                        cycle(window, state =>
                        {
                            settle(window);
                            var context = $"{name}, ручная позиция {manual}, обход {pass + 1}, {state}";
                            check(window.IsVisible, context + ": окно преждевременно закрылось.");
                            check(Math.Abs(window.ClientSize.Width - width) <= 1,
                                context + ": изменение содержимого изменило фиксированную ширину.");
                            heights.Add(Math.Round(window.ClientSize.Height));
                            if (manual)
                                check(window.Position == anchor,
                                    context + $": ручная позиция сдвинулась из {anchor} в {window.Position}.");
                            else
                                Centered(window, owner, check, context);
                            if (positions.TryGetValue(state, out var previous))
                                check(window.Position == previous,
                                    context + $": повторное состояние накопило сдвиг из {previous} в {window.Position}.");
                            else positions.Add(state, window.Position);
                        });
                    }
                }
                check(heights.Count > 1, name + ": переходы не изменили настоящий размер окна.");
            }
            finally
            {
                if (window is ProgressDialog progress) progress.Done();
                else window.Close();
                settle(window);
            }
        }
    }

    private static T Find<T>(Window window, string name) where T : Control =>
        window.FindControl<T>(name) ?? throw new InvalidOperationException($"Не найден контрол {name}.");

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Centered(Window window, Window owner, Action<bool, string> check, string context)
    {
        var main = PixelSize.FromSize(owner.FrameSize ?? owner.ClientSize, owner.DesktopScaling);
        var child = PixelSize.FromSize(window.FrameSize ?? window.ClientSize, window.DesktopScaling);
        var expectedX = owner.Position.X + (main.Width - child.Width) / 2;
        var expectedY = owner.Position.Y + (main.Height - child.Height) / 2;
        var screen = window.Screens.ScreenFromWindow(owner) ?? window.Screens.Primary;
        if (screen is not null)
        {
            var area = screen.WorkingArea;
            expectedX = Math.Clamp(expectedX, area.X, Math.Max(area.X, area.Right - child.Width));
            expectedY = Math.Clamp(expectedY, area.Y, Math.Max(area.Y, area.Bottom - child.Height));
        }
        check(Math.Abs(window.Position.X - expectedX) <= 1 && Math.Abs(window.Position.Y - expectedY) <= 1,
            context + $": авторазмер увел окно из ожидаемой точки ({expectedX}, {expectedY}) в {window.Position}.");
    }

}
