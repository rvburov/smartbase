using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace SmartBase.Tests.UiCatalog;

public sealed class CatalogCapture(string root, string output)
{
    private readonly List<Frame> _frames = [];
    public int Count => _frames.Count;

    public void Window(Window window, string id, string title, string source, string group = "screens", string? note = null, bool close = true)
    {
        if (!window.IsVisible) window.Show();
        Settle(window);
        using var bitmap = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Не отрисовано окно: " + title);
        Save(bitmap, id, title, source, group, note, window.GetType().FullName!);
        if (close) { window.Close(); Dispatcher.UIThread.RunJobs(); }
    }

    public void Control(Control control, string id, string title, string source, string group = "components", string? note = null, Action<Window, Control>? state = null)
    {
        var window = new Window
        {
            SizeToContent = SizeToContent.WidthAndHeight,
            Content = new Border { Padding = new Thickness(16), Child = control },
        };
        window.Show();
        Settle(window);
        state?.Invoke(window, control);
        Settle(window);
        using var whole = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Не отрисован компонент: " + title);
        if (window.ClientSize.Width <= 0 || window.ClientSize.Height <= 0)
            throw new InvalidOperationException("Пустая клиентская область компонента: " + title);
        // TranslatePoint учитывает преобразования предков, в том числе WindowZoom.
        // Координаты Avalonia заданы в DIP, размеры кадра — в физических пикселях.
        var corners = new[]
        {
            new Point(0, 0), new Point(control.Bounds.Width, 0),
            new Point(0, control.Bounds.Height), new Point(control.Bounds.Width, control.Bounds.Height),
        }.Select(point => control.TranslatePoint(point, window)
            ?? throw new InvalidOperationException("Нет координат компонента: " + title)).ToArray();
        var scaleX = whole.PixelSize.Width / window.ClientSize.Width;
        var scaleY = whole.PixelSize.Height / window.ClientSize.Height;
        var x = (int)Math.Clamp(Math.Floor(corners.Min(point => point.X) * scaleX), 0, whole.PixelSize.Width);
        var y = (int)Math.Clamp(Math.Floor(corners.Min(point => point.Y) * scaleY), 0, whole.PixelSize.Height);
        var right = (int)Math.Clamp(Math.Ceiling(corners.Max(point => point.X) * scaleX), 0, whole.PixelSize.Width);
        var bottom = (int)Math.Clamp(Math.Ceiling(corners.Max(point => point.Y) * scaleY), 0, whole.PixelSize.Height);
        var width = right - x;
        var height = bottom - y;
        if (width <= 0 || height <= 0)
            throw new InvalidOperationException("Компонент находится за границами кадра: " + title);
        using (var sourceBuffer = whole.Lock())
        {
            var pixelFormat = sourceBuffer.Format;
            var alphaFormat = whole.AlphaFormat
                ?? throw new InvalidOperationException("Неизвестный формат прозрачности кадра: " + title);
            if (pixelFormat.BitsPerPixel % 8 != 0)
                throw new NotSupportedException("Неподдерживаемый размер пикселя кадра: " + pixelFormat);
            var bytesPerPixel = pixelFormat.BitsPerPixel / 8;
            // RGBA и BGRA нельзя менять местами при копировании исходных байтов.
            using var cropped = new WriteableBitmap(new PixelSize(width, height), whole.Dpi, pixelFormat, alphaFormat);
            using (var targetBuffer = cropped.Lock())
            {
                var row = new byte[checked(width * bytesPerPixel)];
                for (var rowIndex = 0; rowIndex < height; rowIndex++)
                {
                    Marshal.Copy(sourceBuffer.Address + (y + rowIndex) * sourceBuffer.RowBytes + x * bytesPerPixel, row, 0, row.Length);
                    Marshal.Copy(row, 0, targetBuffer.Address + rowIndex * targetBuffer.RowBytes, row.Length);
                }
            }
            Save(cropped, id, title, source, group, note, control.GetType().FullName!);
        }
        window.Close();
        Dispatcher.UIThread.RunJobs();
    }

    public void Settle(Window window, int milliseconds = 150)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(10);
        } while (timer.ElapsedMilliseconds < milliseconds);
    }

    private void Save(WriteableBitmap bitmap, string id, string title, string source, string group, string? note, string className)
    {
        if (id.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))) throw new ArgumentException("Недопустимое имя кадра: " + id);
        if (_frames.Any(frame => frame.Id == id)) throw new InvalidOperationException("Кадр уже существует: " + id);
        var sourcePath = Path.Combine(root, source.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(sourcePath)) throw new FileNotFoundException("Нет исходника для кадра.", sourcePath);
        var relative = "frames/" + id + ".png";
        var file = Path.Combine(output, "frames", id + ".png");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        bitmap.Save(file);
        _frames.Add(new(id, title, source, group, relative, bitmap.PixelSize.Width, bitmap.PixelSize.Height, note, Hash(sourcePath), className));
        Console.WriteLine($"{id}: {bitmap.PixelSize.Width} x {bitmap.PixelSize.Height} — {source}");
    }

    public void SaveManifest()
    {
        var sourcePaths = new[] { "App.axaml", "Assets/Styles/Colors.axaml", "Assets/Styles/Controls.axaml", "Assets/Styles/Typography.axaml", "Assets/Styles/WindowMetrics.axaml", "Assets/Styles/SettingRows.axaml", "Assets/Styles/Icons.axaml", "Controls/Widgets/AppCheckBox.axaml" };
        var commit = ReadCommit();
        Application.Current!.TryFindResource("FontFamilyBase", out var font);
        var manifest = new
        {
            schemaVersion = 1,
            commit,
            platform = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux",
            osDescription = RuntimeInformation.OSDescription,
            framework = RuntimeInformation.FrameworkDescription,
            scale = 1,
            fontFamily = font?.ToString(),
            nonClientIncluded = false,
            sharedSources = sourcePaths.Select(source => new { source, sha256 = Hash(Path.Combine(root, source)) }),
            items = _frames,
        };
        Directory.CreateDirectory(output);
        File.WriteAllText(Path.Combine(output, "manifest.json"), JsonSerializer.Serialize(manifest, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    private string ReadCommit()
    {
        using var process = Process.Start(new ProcessStartInfo("git", "rev-parse HEAD") { WorkingDirectory = root, RedirectStandardOutput = true, UseShellExecute = false });
        var result = process!.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException("Не определен коммит исходников.");
        return result;
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
    private sealed record Frame(string Id, string Title, string Source, string Group, string Image, int Width, int Height, string? Note, string SourceSha256, string ClassName);
}
