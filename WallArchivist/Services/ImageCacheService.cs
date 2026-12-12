using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace WallArchivist.Services;

public interface IImageCacheService
{
    ImageSource? GetThumbnail(string? imagePath);
    Task<WriteableBitmap?> GetGifFallbackAsync(BitmapImage firstFrame);
    bool SetPaused(bool paused);
    bool SetLowMemory(bool enabled);
}

public sealed class ImageCacheService : IImageCacheService
{
    private sealed class Thumbnail(BitmapImage firstFrame, LinkedListNode<string> node)
    {
        public BitmapImage FirstFrame { get; } = firstFrame;
        public LinkedListNode<string> Node { get; } = node;
        public Task<WriteableBitmap?>? Fallback { get; set; }
    }

    private sealed record GifFrame(int Width, int Height, byte[] Pixels);

    private AppearanceSettings _limits = new();
    private readonly Dictionary<string, Thumbnail> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _lruOrder = new();
    private readonly SemaphoreSlim _gifDecodeSlots = new(3);
    private bool _paused;
    private int _previewGeneration;

    public bool SetLowMemory(bool enabled)
    {
        if (_limits.LowMemory == enabled) return false;
        _limits = _limits with { LowMemory = enabled };
        ClearCache();
        return true;
    }

    private void ClearCache()
    {
        _previewGeneration++;
        _cache.Clear();
        _lruOrder.Clear();
    }

    public bool SetPaused(bool paused)
    {
        if (_paused == paused) return false;
        _paused = paused;
        if (paused) ClearCache();
        return true;
    }

    public ImageSource? GetThumbnail(string? imagePath)
    {
        if (_paused || string.IsNullOrWhiteSpace(imagePath)) return null;

        try
        {
            string fullPath = Path.GetFullPath(imagePath);
            if (_cache.TryGetValue(fullPath, out var cached))
            {
                _lruOrder.Remove(cached.Node);
                _lruOrder.AddLast(cached.Node);
                return cached.Fallback is { IsCompletedSuccessfully: true, Result: { } replacement }
                    ? replacement : cached.FirstFrame;
            }
            if (!File.Exists(fullPath)) return null;

            // WinUI derives the width from the original aspect ratio.
            var thumbnail = new BitmapImage
            {
                DecodePixelHeight = _limits.DecodeHeight,
                AutoPlay = false,
                UriSource = new Uri(fullPath)
            };
            while (_cache.Count >= _limits.CacheCapacity && _lruOrder.First is { } oldest)
            {
                _cache.Remove(oldest.Value);
                _lruOrder.RemoveFirst();
            }
            var node = _lruOrder.AddLast(fullPath);
            _cache.Add(fullPath, new(thumbnail, node));
            return thumbnail;
        }
        catch (Exception error) when (error is ArgumentException or UriFormatException or IOException
            or UnauthorizedAccessException or COMException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not load a wallpaper thumbnail: {error.Message}");
            return null;
        }
    }

    public Task<WriteableBitmap?> GetGifFallbackAsync(BitmapImage firstFrame)
    {
        if (firstFrame.UriSource is not { IsFile: true } uri || !Path.GetExtension(uri.LocalPath).Equals(".gif", StringComparison.OrdinalIgnoreCase)
            || !_cache.TryGetValue(uri.LocalPath, out var thumbnail))
            return Task.FromResult<WriteableBitmap?>(null);
        return thumbnail.Fallback ??= LoadGifFallbackAsync(uri.LocalPath, _previewGeneration);
    }

    private async Task<WriteableBitmap?> LoadGifFallbackAsync(string path, int generation)
    {
        await _gifDecodeSlots.WaitAsync();
        try
        {
            if (_previewGeneration != generation) return null;
            int height = _limits.DecodeHeight;
            var frame = await Task.Run(() => ReadVisibleGifFrameAsync(path, height));
            if (frame is null || _previewGeneration != generation) return null;
            var source = new WriteableBitmap(frame.Width, frame.Height);
            using (var pixels = source.PixelBuffer.AsStream()) pixels.Write(frame.Pixels);
            source.Invalidate();
            return source;
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or COMException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not use a later GIF frame: {error.Message}");
            return null;
        }
        finally { _gifDecodeSlots.Release(); }
    }

    private static async Task<GifFrame?> ReadVisibleGifFrameAsync(string path, int height)
    {
        var file = await StorageFile.GetFileFromPathAsync(path);
        using var stream = await file.OpenReadAsync();
        var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.GifDecoderId, stream);
        if (decoder.FrameCount < 2) return null;
        var first = await decoder.GetFrameAsync(0);
        if (!await IsNearlyBlankAsync(first)) return null;

        uint count = decoder.FrameCount;
        uint[] sampleFrames = [1, count / 8, count / 4, count / 2, count - 1];
        foreach (uint index in sampleFrames.Distinct().Where(index => index > 0))
        {
            var candidate = await decoder.GetFrameAsync(index);
            // GIFs can store partial updates. A replacement must contain the full image.
            if (candidate.PixelWidth != first.PixelWidth || candidate.PixelHeight != first.PixelHeight
                || await IsNearlyBlankAsync(candidate)) continue;
            double scale = Math.Min(1.0, height / (double)candidate.PixelHeight);
            var fit = new BitmapTransform
            {
                ScaledWidth = (uint)Math.Max(1, Math.Round(candidate.PixelWidth * scale)),
                ScaledHeight = (uint)Math.Max(1, Math.Round(candidate.PixelHeight * scale))
            };
            var pixels = await candidate.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                fit, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            return new((int)fit.ScaledWidth, (int)fit.ScaledHeight, pixels.DetachPixelData());
        }
        return null;
    }

    private static async Task<bool> IsNearlyBlankAsync(BitmapFrame frame)
    {
        var sample = new BitmapTransform { ScaledWidth = Math.Min(16u, frame.PixelWidth), ScaledHeight = Math.Min(16u, frame.PixelHeight) };
        var pixels = await frame.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            sample, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        var data = pixels.DetachPixelData();
        int required = Math.Max(1, data.Length / (4 * 20));
        int visible = 0;
        for (int i = 0; i < data.Length; i += 4)
        {
            if (data[i + 3] > 32 && (data[i] > 24 || data[i + 1] > 24 || data[i + 2] > 24) && ++visible >= required)
                return false;
        }
        return true;
    }
}
