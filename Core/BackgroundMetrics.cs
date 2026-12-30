using System.Diagnostics;

namespace SmartBase.Core;

/// <summary>Только счетчики за сеанс. Нет таймера, списка запусков, путей к
/// файлам и параметров подключений. Время включает ожидание ответа базы.</summary>
public static class BackgroundMetrics
{
    public static readonly Counter Poll = new("Опрос изменений одной базы");
    public static readonly Counter Health = new("Доступность базы");
    public static readonly Counter Reconnect = new("Повтор подключения");
    public static readonly Counter Notices = new("Уведомления");
    public static readonly Counter Catalog = new("Структура связей");
    public static readonly Counter Auto = new("Автоматические связи");
    public static readonly Counter AutoFull = new("Подбор по всему правилу");
    public static readonly Counter Files = new("Подбор файлов");
    public static readonly Counter Check = new("Полный обход связей");
    public static readonly Counter Warm = new("Подготовка разделов");
    public static readonly Counter Bulk = new("Операции с коллекциями");
    public static readonly Counter CopyBatch = new("Пакет копирования записей");
    public static readonly Counter LinkBatch = new("Пакет копирования связей");
    public static readonly Counter DeleteBatch = new("Пакет удаления записей");
    public static readonly Counter Backup = new("Резервная копия");
    public static readonly Counter Retention = new("Проверка срока хранения");
    public static readonly Counter Repair = new("Восстановление базы");
    public static readonly Counter Wal = new("Перенос журнала SQLite");
    public static readonly Counter Compact = new("Сжатие файла");
    private static readonly Counter[] All = [Poll, Health, Reconnect, Notices, Catalog, Auto, AutoFull, Files, Check, Warm, Bulk, CopyBatch, LinkBatch, DeleteBatch, Backup, Retention, Repair, Wal, Compact];
    private static readonly long Start = Stopwatch.GetTimestamp();

    // Два снимка процесса по запросу человека. У одного загруженного
    // ядра 100 %, у двух 200 %, независимо от числа ядер на компьютере.
    internal readonly record struct ProcessSample(TimeSpan At, TimeSpan Cpu, long WorkingSet)
    {
        internal double? PercentFrom(ProcessSample? prior) =>
            prior is { } p && Cpu >= p.Cpu && (At - p.At).TotalSeconds >= 1
                ? 100d * (Cpu - p.Cpu).TotalSeconds / (At - p.At).TotalSeconds : null;

        internal string Describe(ProcessSample? prior)
        {
            var line = $"SmartBase · ЦП с запуска {Cpu.TotalSeconds:N1} с · память {WorkingSet / 1048576d:N1} МиБ";
            if (PercentFrom(prior) is not { } percent)
                return line + "\nДля замера нагрузки через минуту нажмите «Обновить» или откройте окно заново.";
            var cores = Environment.ProcessorCount;
            return line + $"\nЦП за {(At - prior!.Value.At).TotalSeconds:N1} с между замерами — {percent:N2} % одного ядра"
                + $"\nВ среднем по доступным логическим ядрам — {percent / cores:N2} % (ядер — {cores})";
        }
    }

    internal sealed record Activity(string Name, long Started, long Running, double? AverageMs, double? MaxMs)
    {
        internal string[] Columns(TimeSpan elapsed) =>
        [
            Name, $"{Started:N0}", $"{Running:N0}",
            elapsed.TotalMinutes < 1 ? "—" : $"{Started / elapsed.TotalMinutes:N1}",
            AverageMs?.ToString("N1") ?? "—", MaxMs?.ToString("N1") ?? "—"
        ];
    }

    // Общий снимок для окна и копирования. Явный ноль у полного обхода помогает
    // убедиться, что при подключении была только проверка структуры.
    internal static (TimeSpan Elapsed, Activity[] Rows) Read()
    {
        var elapsed = Stopwatch.GetElapsedTime(Start);
        var rows = All.Where(c => c == Check || c.Started != 0).Select(c => c.Read()).ToArray();
        return (elapsed, rows);
    }

    public sealed class Counter(string name)
    {
        private readonly object _gate = new();
        private long _started, _finished, _ticks, _max;
        internal string Name { get; } = name;
        internal long Started { get { lock (_gate) return _started; } }

        public Sample Measure()
        {
            lock (_gate) _started++;
            return new(this);
        }

        internal Activity Read()
        {
            lock (_gate)
                return new(Name, _started, _started - _finished,
                    _finished == 0 ? null : (double)_ticks / _finished / TimeSpan.TicksPerMillisecond,
                    _finished == 0 ? null : TimeSpan.FromTicks(_max).TotalMilliseconds);
        }

        public sealed class Sample(Counter counter) : IDisposable
        {
            private long _start = Stopwatch.GetTimestamp();
            public void Dispose()
            {
                var start = Interlocked.Exchange(ref _start, 0);
                if (start == 0) return;
                var ticks = Stopwatch.GetElapsedTime(start).Ticks;
                lock (counter._gate)
                {
                    counter._finished++;
                    counter._ticks += ticks;
                    counter._max = Math.Max(counter._max, ticks);
                }
            }
        }
    }
}
