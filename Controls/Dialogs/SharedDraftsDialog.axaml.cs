using Avalonia.Controls;
using SmartBase.Database;
using SmartBase.ViewModels.ConstructorDb;

namespace SmartBase.Controls.Dialogs;

public partial class SharedDraftsDialog : Window
{
    private readonly Workspace? _workspace;
    private SharedCellEdits.Recovery? _shown;
    private int _index;

    public SharedDraftsDialog()
    {
        InitializeComponent();
        PrevBtn.Click += (_, _) => { _index--; Refresh(); };
        NextBtn.Click += (_, _) => { _index++; Refresh(); };
        CopyBtn.Click += async (_, _) =>
        {
            if (_shown is not { } item) return;
            try
            {
                if (Clipboard is null) throw new InvalidOperationException();
                await Clipboard.SetTextAsync(item.Value);
                StatusLabel.Text = "Текст скопирован. Черновик остался в списке.";
            }
            catch (Exception) { StatusLabel.Text = "Не удалось скопировать. Выделите текст и скопируйте вручную."; }
        };
        DiscardBtn.Click += async (_, _) =>
        {
            if (_shown is not { } item || !await new ConfirmDialog(
                "Удалить этот черновик? Значение в базе останется без изменений.", "Удалить").ShowDialog<bool>(this)) return;
            SharedCellEdits.Discard(item);
            Refresh();
        };
        RetryBtn.Click += (_, _) =>
        {
            if (_shown is not { } item) return;
            var db = _workspace?.Mounted.FirstOrDefault(m => item.Matches(m.Constructor));
            if (db is null)
                StatusLabel.Text = "Исходная база пока недоступна. Дождитесь подключения или скопируйте текст.";
            else if (!SharedCellEdits.Retry(db.Constructor, item))
                StatusLabel.Text = "Другая запись еще идет или черновик изменился. Откройте список заново.";
            else Close();
        };
        Opened += (_, _) => Refresh();
    }

    internal SharedDraftsDialog(Workspace workspace) : this() => _workspace = workspace;

    private void Refresh()
    {
        var items = SharedCellEdits.VisibleDrafts();
        if (items.Length == 0) { Close(); return; }
        _index = Math.Clamp(_index, 0, items.Length - 1);
        _shown = items[_index];
        PositionLabel.Text = $"{_index + 1} из {items.Length}";
        PrevBtn.IsEnabled = _index > 0;
        NextBtn.IsEnabled = _index + 1 < items.Length;
        AddressLabel.Text = _shown.Address;
        ToolTip.SetTip(AddressLabel, _shown.DisplayPath);
        ValueBox.Text = _shown.Value;
        ValueBox.Watermark = _shown.Value.Length == 0 ? "Очистить значение" : null;
        DiscardBtn.IsEnabled = SharedCellEdits.IsFailed(_shown);
        RetryBtn.IsEnabled = DiscardBtn.IsEnabled && _shown.Collection > 0 && (_shown.Field is null || _shown.FieldType is not null);
        StatusLabel.Text = _shown.Section is not null
            ? "Скопируйте введенные данные, заново откройте запись и сравните значения перед сохранением."
            : !DiscardBtn.IsEnabled
            ? "Сохранение еще идет. Можно скопировать текст. Для проверки результата откройте список заново."
            : RetryBtn.IsEnabled
            ? "Черновик хранится до выхода. После подключения можно сохранить его, если прежнее значение в базе не изменилось."
            : "Не удалось определить исходное свойство. Скопируйте текст и проверьте запись в базе.";
    }
}
