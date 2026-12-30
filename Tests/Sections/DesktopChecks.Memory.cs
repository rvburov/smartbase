using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SmartBase.Tests.Sections;

internal static partial class DesktopChecks
{
    // Один снимок на границе этапа. Чтение файловых счетчиков не создает
    // периодических проб во время измерения простоя. loopback относится ко всему
    // сетевому пространству имен, ЦП сервера — к выделенной группе процессов.
    private readonly record struct Activity((double Read, double Rchar, double Write)? Io, long? Loop, long? Server)
    {
        internal static Activity Capture(string? serverStat, bool postgres)
        {
            long? server = null;
            if (serverStat is not null)
            {
                var usage = File.ReadLines(serverStat).FirstOrDefault(s => s.StartsWith("usage_usec ", StringComparison.Ordinal));
                if (usage is null || !long.TryParse(usage.AsSpan(11), out var usec))
                    throw new InvalidDataException("В cpu.stat отдельной группы PostgreSQL нет usage_usec");
                server = usec;
            }
            long? loop = null;
            if (postgres && OperatingSystem.IsLinux())
            {
                try
                {
                    foreach (var line in File.ReadLines("/proc/net/dev"))
                    {
                        var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (fields.Length > 1 && fields[0] == "lo:" && long.TryParse(fields[1], out var bytes))
                        {
                            loop = bytes;
                            break;
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            return new(WideLoadChecks.ReadProcessIo(), loop, server);
        }

        public string Since(Activity start)
        {
            var text = "";
            if (Io is { } b && start.Io is { } a)
                text += FormattableString.Invariant($" disk_read_mib={b.Read-a.Read:F3} disk_write_mib={b.Write-a.Write:F3} read_calls_mib={b.Rchar-a.Rchar:F3}");
            if (Loop - start.Loop is long loop && loop >= 0)
                text += FormattableString.Invariant($" loopback_mib={loop/1048576.0:F3}");
            if (Server - start.Server is long cpu)
            {
                if (cpu < 0) throw new InvalidDataException("Счетчик процессорного времени PostgreSQL был сброшен");
                text += FormattableString.Invariant($" pg_cpu_ms={cpu/1000.0:F3}");
            }
            return text;
        }
    }

    // Только по --memory-check и в отдельном процессе стенда. В приложении нет
    // принудительного GC и вызовов распределителя памяти операционной системы.
    [StructLayout(LayoutKind.Sequential)]
    private struct MallocInfo
    {
        public nuint Arena, FreeBlocks, FastBlocks, Mappings, Mapped,
            Peak, FastBytes, Used, Free, Top;
    }

    [DllImport("libc", EntryPoint = "mallinfo2")]
    private static extern MallocInfo ReadMallocInfo();

    [DllImport("libc", EntryPoint = "malloc_trim")]
    private static extern int TrimMemory(nuint pad);

    internal static void MemoryReport(string stage, bool trim = false)
    {
        using var process = Process.GetCurrentProcess();
        var gc = GC.GetGCMemoryInfo();
        var alloc = "";
        if (OperatingSystem.IsLinux())
        {
            try
            {
                var info = ReadMallocInfo();
                alloc = FormattableString.Invariant(
                    $" arena_mib={info.Arena/1048576.0:F1} mapped_mib={info.Mapped/1048576.0:F1} used_mib={info.Used/1048576.0:F1} free_mib={info.Free/1048576.0:F1}");
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        }
        Console.WriteLine(FormattableString.Invariant(
            $"memory {stage} rss_mib={process.WorkingSet64/1048576.0:F1} heap_mib={GC.GetTotalMemory(false)/1048576.0:F1} committed_mib={gc.TotalCommittedBytes/1048576.0:F1} sqlite_mib={SQLitePCL.raw.sqlite3_memory_used()/1048576.0:F1}{alloc}"));
        if (trim && alloc.Length > 0)
        {
            try { Console.WriteLine($"trim result={TrimMemory(0)}"); }
            catch (EntryPointNotFoundException) { }
        }
    }
}
