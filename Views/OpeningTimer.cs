using Avalonia.Controls;
using Avalonia.Threading;
using SmartBase.Logging;

namespace SmartBase.Views;

/// <summary>Один замер на переключение. Только UI-поток. В памяти остается последнее
/// успешное время по каждому из фиксированных видов, без названий баз и коллекций.</summary>
internal sealed class OpeningTimer
{
    private static readonly Dictionary<string, TimeSpan> Sections = [];
    private static readonly Dictionary<string, TimeSpan> Views = [];
    private Diag.Scope? _scope;
    private string _name = "";
    private bool _records;

    public void Start(string name, bool records = false)
    {
        Cancel();
        _name = name;
        _records = records;
        _scope = records
            ? Diag.Measure($"первые данные вида «{name}»", Diag.UiOpen)
            : Diag.Measure($"открытие раздела «{name}»", Diag.UiOpen, "разметка раздела");
    }

    public void Cancel()
    {
        _scope?.Discard();
        _scope = null;
    }

    public void AfterLayout(Control owner, Action? updated = null)
    {
        if (_scope is not { } scope) return;
        // Loaded идет после прохода разметки. Повторный переход до него отменяет замер.
        Dispatcher.UIThread.Post(() =>
        {
            if (_scope != scope) return;
            if (!owner.IsEffectivelyVisible || TopLevel.GetTopLevel(owner) is null)
            {
                Cancel();
                return;
            }
            _scope = null;
            scope.Dispose();
            (_records ? Views : Sections)[_name] = scope.Elapsed;
            updated?.Invoke();
        }, DispatcherPriority.Loaded);
    }

    public static string Summary()
    {
        static string Line(string title, Dictionary<string, TimeSpan> times) =>
            title + " — " + string.Join("   ·   ", times.Select(t => $"{t.Key} {t.Value.TotalMilliseconds:N0} мс"));
        var lines = new List<string>(2);
        if (Sections.Count > 0) lines.Add(Line("Открытие разделов (разметка)", Sections));
        if (Views.Count > 0) lines.Add(Line("Первые данные", Views));
        return string.Join(Environment.NewLine, lines);
    }
}
