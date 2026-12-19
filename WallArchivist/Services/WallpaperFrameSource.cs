using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Windows.Media.Editing;
using Windows.Storage;

namespace WallArchivist.Services;

internal sealed record WallpaperFrame(int Width, int Height, byte[] Pixels);

internal static class WallpaperFrameSource
{
    private const int TargetWidth = 2560, TargetHeight = 1440;
    private const string PopoutClass = "WPEOverlappedWallpaper";

    // Never pass the catalog thumbnail to the decoder, even if a project is offline.
    internal static async Task<ThemeArtwork> ReadAsync(WallpaperInfo item, int percent, string? engine, bool smartFaceFraming = true)
    {
        string project = Path.GetFullPath(item.ProjectJsonPath ?? throw new InvalidDataException());
        string folder = Path.GetDirectoryName(project)!;
        using var data = JsonDocument.Parse(await File.ReadAllTextAsync(project));
        string type = data.RootElement.GetProperty("type").GetString()?.ToLowerInvariant() ?? "";
        string name = data.RootElement.TryGetProperty("file", out var node) ? node.GetString() ?? "" : "";
        string package = Path.Combine(folder, "scene.pkg");
        string source = type == "scene" && File.Exists(package) ? package : Path.GetFullPath(name, folder);
        string relative = Path.GetRelativePath(folder, source);
        if (!File.Exists(source) || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || Path.IsPathRooted(relative)) throw new InvalidDataException();
        if (item.PreviewPath is { Length: > 0 } preview && string.Equals(Path.GetFullPath(preview), source, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();

        string ext = Path.GetExtension(source).ToLowerInvariant();
        if (type == "image" && ext is ".bmp" or ".png" or ".jpg" or ".jpeg" or ".webp")
            return await ThemeArtwork.ImportAsync(source, smartFaceFraming);
        if (type == "video" && ext is ".mp4" or ".webm" or ".mkv" or ".avi" or ".mov" or ".wmv")
        {
            try
            {
                var clip = await MediaClip.CreateFromFileAsync(await StorageFile.GetFileFromPathAsync(source));
                var properties = clip.GetVideoEncodingProperties();
                var movie = new MediaComposition();
                movie.Clips.Add(clip);
                var at = TimeSpan.FromTicks((long)(clip.OriginalDuration.Ticks * (percent / 100d)));
                double scale = Math.Min(1, Math.Min(3840d / properties.Width, 2160d / properties.Height));
                int width = (int)Math.Round(properties.Width * scale), height = (int)Math.Round(properties.Height * scale);
                if (width < 1 || height < 1) throw new InvalidDataException();
                using var stream = await movie.GetThumbnailAsync(at, width, height, VideoFramePrecision.NearestFrame);
                return await ThemeArtwork.DecodeAsync(stream, smartFaceFraming);
            }
            catch (Exception e) when (engine is not null && e is COMException or NotSupportedException or InvalidOperationException)
            {
                // WMF can lack the codec. The engine can still render the video in a pop-out.
            }
        }
        else if (!(type == "scene" && ext is ".pkg" or ".json") && !(type == "web" && ext is ".html" or ".htm"))
            throw new NotSupportedException();
        if (string.IsNullOrWhiteSpace(engine) || !File.Exists(engine)) throw new FileNotFoundException();
        var frame = await Task.Run(() => RenderPopoutAsync(engine, type == "scene" && ext == ".pkg" ? source : project));
        return (await ThemeArtwork.EncodeAsync(frame, smartFaceFraming)) with { FromEngine = true };
    }

    // The engine renders the actual scene (including its foreground layers) into a named
    // pop-out. Only that HWND can be read or closed. No monitor, desktop capture, or global
    // play/pause, volume, or closeWallpaper command is used.
    private static async Task<WallpaperFrame> RenderPopoutAsync(string engine, string file)
    {
        string title = "WallArchivist-" + Guid.NewGuid().ToString("N");
        var command = new ProcessStartInfo(engine)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(engine)!
        };
        int left = GetSystemMetrics(76) - TargetWidth - 120;
        foreach (string value in new[] { "-control", "openWallpaper", "-file", file, "-playInWindow", title,
                     "-width", "2560", "-height", "1440", "-x", left.ToString(), "-y", "0", "-borderless" })
            command.ArgumentList.Add(value);
        using var launcherProcess = Process.Start(command) ?? throw new InvalidOperationException();
        nint handle = 0;
        try
        {
            var timeout = Stopwatch.StartNew();
            while (timeout.ElapsedMilliseconds < 10000)
            {
                handle = FindWindow(PopoutClass, title);
                if (handle != 0) break;
                await Task.Delay(18);
            }
            if (handle == 0) throw new TimeoutException();
            SetWindowPos(handle, 1, left, 0, TargetWidth, TargetHeight, 0x0010);
            await Task.Delay(1550);
            for (int i = 0; i < 14; i++)
            {
                if (FindWindow(PopoutClass, title) != handle) throw new InvalidOperationException();
                if (TryReadFrame(handle) is { } frame) return frame;
                await Task.Delay(360);
            }
            throw new InvalidDataException();
        }
        finally
        {
            if (handle != 0 && FindWindow(PopoutClass, title) == handle) PostMessage(handle, 0x0010, 0, 0);
        }
    }

    private static WallpaperFrame? TryReadFrame(nint window)
    {
        if (!GetClientRect(window, out var rect) || rect.Right is < 320 or > 4096 || rect.Bottom is < 180 or > 3072)
            return null;
        int w = rect.Right, h = rect.Bottom;
        var info = new BitmapHeader { Size = 40, Width = w, Height = -h, Planes = 1, BitCount = 32 };
        nint dc = CreateCompatibleDC(0);
        if (dc == 0) throw new Win32Exception();
        nint buffer = 0, previous = 0;
        try
        {
            buffer = CreateDIBSection(dc, ref info, 0, out var pixels, 0, 0);
            if (buffer == 0 || pixels == 0) throw new Win32Exception();
            previous = SelectObject(dc, buffer);
            if (!PrintWindow(window, dc, 3)) return null; // client only, full DWM content
            GdiFlush();
            var bytes = new byte[w * h * 4];
            Marshal.Copy(pixels, bytes, 0, bytes.Length);
            int min = 765, max = 0;
            for (int i = 0; i < bytes.Length; i += 4)
            {
                bytes[i + 3] = 255;
                int l = bytes[i] + bytes[i + 1] + bytes[i + 2];
                min = Math.Min(min, l);
                max = Math.Max(max, l);
            }
            return max - min < 20 ? null : new WallpaperFrame(w, h, bytes);
        }
        finally
        {
            if (previous != 0) SelectObject(dc, previous);
            if (buffer != 0) DeleteObject(buffer);
            DeleteDC(dc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { internal int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, Size = 40)]
    private struct BitmapHeader { internal uint Size; internal int Width, Height; internal ushort Planes, BitCount; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindow(string cls, string name);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint h, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint h, out Rect rect);
    [DllImport("user32.dll")] private static extern bool PrintWindow(nint h, nint dc, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool PostMessage(nint h, uint msg, nuint wp, nint lp);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, ref BitmapHeader bmi, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint value);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint value);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
}
