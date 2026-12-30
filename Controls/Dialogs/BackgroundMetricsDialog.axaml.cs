using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using SmartBase.Core;

namespace SmartBase.Controls.Dialogs;

/// <summary>Снимок по запросу. Само окно не запускает таймер или опрос базы.</summary>
public partial class BackgroundMetricsDialog : Window
{
    private string _report = "";

    public BackgroundMetricsDialog() => InitializeComponent();

    internal BackgroundMetricsDialog(Func<string> process) : this()
    {
        RefreshBtn.Click += (_, _) => RefreshReport(process());
        CloseBtn.Click += (_, _) => Close();
        CopyBtn.Click += async (_, _) =>
        {
            try
            {
                if (Clipboard is null) { CopyStatus.Text = "Буфер обмена недоступен"; return; }
                await Clipboard.SetTextAsync(_report);
                CopyStatus.Text = "Скопировано";
            }
            catch (Exception)
            {
                CopyStatus.Text = "Не удалось скопировать";
            }
        };
        RefreshReport(process());
    }

    private void RefreshReport(string process)
    {
        var (elapsed, rows) = BackgroundMetrics.Read();
        var period = elapsed.TotalMinutes < 1 ? $"{elapsed.TotalSeconds:N1} с" : $"{elapsed.TotalMinutes:N1} мин";
        CopyStatus.Text = "";
        ProcessText.Text = process;
        PeriodText.Text = $"Все базы за {period} · {DateTime.Now:dd.MM.yyyy HH:mm:ss}";
        Notes.Text = "Длительность указана для завершенных запусков и включает ожидание базы."
            + (elapsed.TotalMinutes < 1 ? " Частота появится через минуту после начала наблюдения." : "");
        MetricsTable.Children.Clear();
        MetricsTable.RowDefinitions.Clear();

        var text = new System.Text.StringBuilder(process).AppendLine().AppendLine(PeriodText.Text);
        void AddRow(string[] columns)
        {
            var row = MetricsTable.RowDefinitions.Count;
            MetricsTable.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            text.AppendJoin('\t', columns).AppendLine();
            for (var i = 0; i < columns.Length; i++)
            {
                var label = new TextBlock
                {
                    Text = columns[i],
                    TextAlignment = i == 0 ? TextAlignment.Left : TextAlignment.Right,
                    TextWrapping = TextWrapping.Wrap
                };
                if (row == 0) label.Classes.Add("header");
                Grid.SetRow(label, row);
                Grid.SetColumn(label, i);
                MetricsTable.Children.Add(label);
            }
        }
        AddRow(["Работа", "Запуски", "В работе", "В минуту", "Среднее, мс", "Макс., мс"]);
        foreach (var activity in rows) AddRow(activity.Columns(elapsed));
        _report = text.Append(Notes.Text).ToString();
    }
}
