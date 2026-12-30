using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using SmartBase.Controls.DrawnGrid;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Database.Entities;
using SmartBase.ViewModels.ConstructorDb;

namespace SmartBase.Tests.Sections;

internal static partial class DesktopChecks
{
    // Отдельный процесс имеет собственную сессию журнала. Он не может сообщить
    // окну об изменении через локальные события или общий объект репозитория.
    // Вход сюда только после проверки каталога, реестра и меток всех девяти баз.
    private static int WriteAsPeer(IReadOnlyList<DatabaseRefEntity> entries, string source)
    {
        var root = entries.Single(e => e.IsDefault);
        var entry = source switch
        {
            "sqlite" => root,
            "pg" => entries.Single(e => e.IsPostgres && e.PgDatabase == PgNames[0]),
            _ => throw new ArgumentException("Неизвестная база стенда")
        };
        using var clients = DatabaseManager.Open(root.Id, root.Name, root.Path);
        using var server = entry.IsPostgres
            ? DatabaseManager.Open(entry.Id, entry.Name, entry.ToPgInfo()!.ToConnectionString(), "postgres")
            : null;
        var orders = server ?? clients;
        var order = First(orders, Orders, 0);
        var index = order.Id!.Value % 100;
        var target = First(clients, "Клиенты", index);
        if (order.Title != "Заказ 1" || target.Title != $"Клиент {index + 1}")
            throw new InvalidDataException("Изменен исходный набор заказов или клиентов");
        Rename(orders, order, "order");
        Rename(clients, target, "client");
        Rename(orders, order, "focus");
        return 0;

        static DbRecord First(DatabaseManager db, string name, int offset)
        {
            var repo = db.Constructor;
            var col = repo.GetAllCollections().Single(c => c.Name == name).Id!.Value;
            return repo.GetRecordsPage(col, offset, 1).Single();
        }
        static void Rename(DatabaseManager db, DbRecord record, string phase)
        {
            var id = record.Id!.Value;
            var title = record.Title!;
            db.Constructor.SetRecordTitle(id, title + " (тест)");
            try
            {
                Console.WriteLine($"peer {phase}");
                if (Console.ReadLine() != "restore") throw new EndOfStreamException();
            }
            finally { db.Constructor.SetRecordTitle(id, title); }
            Console.WriteLine($"peer {phase}_restored");
            if (Console.ReadLine() != "next") throw new EndOfStreamException();
        }
    }

    private static async Task CheckPeer(string dir, string source, int count, bool postgres,
        GridSurface grid, ChangePoller changes, Func<string?> caption)
    {
        var rows = grid.Rows ?? throw new InvalidOperationException("Нет открытой таблицы");
        var original = rows[0][TableRowVm.TitleKey];
        var client = caption() ?? throw new InvalidOperationException("Нет подписи заказчика");
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Нет пути к стенду");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true
        };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        foreach (var arg in new[] { "--only", "desktopwriter", "--source", source, "--data", dir,
            "--records", count.ToString(CultureInfo.InvariantCulture) }) start.ArgumentList.Add(arg);
        if (postgres) start.ArgumentList.Add("--test-pg");
        using var peer = Process.Start(start) ?? throw new InvalidOperationException("Не запущен писатель");
        try
        {
            await Observe("order", () => grid.Rows is { Count: > 0 } r ? r[0][TableRowVm.TitleKey] : null, original);
            await Observe("client", caption, client);
            await Observe("focus", () => grid.Rows is { Count: > 0 } r ? r[0][TableRowVm.TitleKey] : null, original);
        }
        finally
        {
            peer.StandardInput.Close();
            await peer.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        }
        if (peer.ExitCode != 0) throw new Exception($"Ошибка второго процесса {peer.ExitCode}");

        async Task Observe(string kind, Func<string?> value, string old)
        {
            var snapshot = grid.Rows!;
            var neighbor = snapshot[1];
            var revision = neighbor.Revision;
            foreach (var restore in new[] { false, true })
            {
                var phase = kind + (restore ? "_restored" : "");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                string? line;
                do { line = await peer.StandardOutput.ReadLineAsync(timeout.Token); }
                while (line is not null && !line.StartsWith("peer ", StringComparison.Ordinal));
                if (line != $"peer {phase}") throw new InvalidDataException($"Нет подтверждения записи {phase}");
                var started = Stopwatch.StartNew();
                var expected = old + (restore ? "" : " (тест)");
                var switches = 0;
                bool Ready()
                {
                    if (value() == expected) return true;
                    if (kind == "focus")
                    {
                        // Тот же путь, что у Deactivated / Activated. Физический фокус
                        // X11 остается у проверяемого окна.
                        changes.SetForeground(false);
                        changes.SetForeground(true);
                        switches++;
                    }
                    return false;
                }
                await Until(Ready, $"Правка второго процесса {source} {phase}", kind == "focus" ? 12 : 40,
                    kind == "focus" ? 200 : 50);
                // Обе правки и возврат исходного значения должны обойтись
                // без повторного запроса соседней записи.
                var unchanged = ReferenceEquals(grid.Rows, snapshot) && ReferenceEquals(snapshot[1], neighbor)
                    && neighbor.Revision == revision;
                if (!unchanged)
                    throw new InvalidOperationException($"Перечитана соседняя строка {source} {phase}");
                Console.WriteLine($"remote source={source} change={phase} ms={started.ElapsedMilliseconds} neighbor_kept={unchanged} switches={switches}");
                await peer.StandardInput.WriteLineAsync(restore ? "next" : "restore");
            }
        }
    }
}
