using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SmartBase.Tests.Integration;

/// <summary>
/// Действия тестов с файлами базы, которые Windows и macOS выполняют иначе, чем Linux.
/// Тесты обрыва сетевой папки переносят ее и снимают копии файла посреди записи; на Linux
/// это проходит всегда, поэтому быстрый профиль CI таких расхождений не видит.
/// </summary>
internal static class FileSystemQuirks
{
    /// <summary>
    /// Переносит папку. Windows не переносит папку, пока в ней открыт файл, а база сразу после
    /// открытия еще несколько мгновений держит его фоновыми чистками (см.
    /// <c>DatabaseManager.WaitMaintenance</c>). Перенос повторяется, пока файл не освободится.
    /// Держит дольше 10 секунд — это уже утечка дескриптора, и ошибка остается.
    /// </summary>
    public static void MoveFolder(string from, string to)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                Directory.Move(from, to);
                return;
            }
            catch (Exception ex) when (OperatingSystem.IsWindows()
                                       && (ex is IOException or UnauthorizedAccessException)
                                       && watch.Elapsed < TimeSpan.FromSeconds(10))
            {
                Thread.Sleep(50);
            }
        }
    }

    /// <summary>
    /// Копирует файл, на который SQLite держит замок записи. На macOS замок, которым .NET отмечает
    /// файл, открытый для чтения (flock), конфликтует с замками SQLite (fcntl), и
    /// <see cref="File.Copy(string, string)"/> отвечает «being used by another process». На Linux
    /// эти замки независимы, на Windows SQLite запирает байты за концом файла. Здесь macOS
    /// открывает файл через open(2): так замок не берется.
    /// </summary>
    public static void CopyLockedFile(string source, string target)
    {
        if (!OperatingSystem.IsMacOS())
        {
            File.Copy(source, target);
            return;
        }
        var fd = open(source, 0 /* O_RDONLY */);
        if (fd < 0) throw new IOException($"Не открылся {source}: errno {Marshal.GetLastPInvokeError()}");
        using var input = new FileStream(new SafeFileHandle(fd, ownsHandle: true), FileAccess.Read);
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
        input.CopyTo(output);
    }

    /// <summary>
    /// Сколько дескрипторов этого процесса открыто на файл. Считается только на Linux
    /// (/proc/self/fd); на других системах — 0. Нужен, чтобы оставленное открытым подключение
    /// было видно и там, где открытый файл ничему не мешает.
    /// </summary>
    public static int OpenDescriptors(string path)
    {
        if (!OperatingSystem.IsLinux()) return 0;
        var full = Path.GetFullPath(path);
        var count = 0;
        foreach (var fd in Directory.EnumerateFileSystemEntries("/proc/self/fd"))
        {
            try
            {
                if (new FileInfo(fd).LinkTarget == full) count++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Дескриптор успел закрыться между перечислением и чтением ссылки.
            }
        }
        return count;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
}
