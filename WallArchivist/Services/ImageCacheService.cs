using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;

namespace WallArchivist.Services;

public interface IImageCacheService
{
    bool IsPaused { get; }
    ImageSource? GetThumbnail(string? imagePath);
    Task<ImageSource?> GetThumbnailAsync(string? imagePath, CancellationToken cancellationToken = default);
    Task<WriteableBitmap?> GetGifFallbackAsync(BitmapImage firstFrame);
    bool SetPaused(bool paused);
    bool SetLowMemory(bool enabled);
    bool SetCardDecodeTarget(int decodeHeight, CardAspectRatio aspectRatio);
    void ReleaseClearedResources();
}

public sealed class ImageCacheService : IImageCacheService
{
    private sealed class Thumbnail(ImageSource source, LinkedListNode<string> node)
    {
        public ImageSource Source { get; } = source;
        public LinkedListNode<string> Node { get; } = node;
    }

    private sealed class NativePressureToken
    {
        private readonly long _bytes;
        public NativePressureToken(long bytes)
        {
            _bytes = Math.Max(4096, bytes);
            GC.AddMemoryPressure(_bytes);
        }
        ~NativePressureToken() => GC.RemoveMemoryPressure(_bytes);
    }

    private AppearanceSettings _limits = new();
    private int? _cardDecodeHeight;
    private CardAspectRatio _cardAspectRatio = CardAspectRatio.Square;
    private readonly Dictionary<string, Thumbnail> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<ImageSource?>> _inflightGifDecodes = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _lruOrder = new();
    private readonly ConditionalWeakTable<ImageSource, NativePressureToken> _pressure = new();
    private readonly SemaphoreSlim _gifDecodeSlots = new(4);
    private bool _paused;
    private int _previewGeneration;

    public bool IsPaused => _paused;

    private int EffectiveDecodeHeight => _limits.LowMemory
        ? Math.Min(_cardDecodeHeight ?? _limits.DecodeHeight, CardLayoutSpec.LowMemoryDecodeCap)
        : (_cardDecodeHeight ?? _limits.DecodeHeight);

    public bool SetLowMemory(bool enabled)
    {
        if (_limits.LowMemory == enabled) return false;
        _limits = _limits with { LowMemory = enabled };
        _cardDecodeHeight = null;
        ClearCache();
        return true;
    }

    public bool SetCardDecodeTarget(int decodeHeight, CardAspectRatio aspectRatio)
    {
        int clamped = _limits.LowMemory
            ? Math.Clamp(decodeHeight, CardLayoutSpec.LowMemoryDecodeCompact, CardLayoutSpec.LowMemoryDecodeCap)
            : Math.Clamp(decodeHeight, CardLayoutSpec.MinDecodeNormal, CardLayoutSpec.MaxDecodeNormal);
        bool heightChanged = EffectiveDecodeHeight != clamped;
        bool aspectChanged = _cardAspectRatio != aspectRatio;
        _cardDecodeHeight = clamped;
        _cardAspectRatio = aspectRatio;
        if (!heightChanged && !aspectChanged) return false;
        if (heightChanged) ClearCache();
        return heightChanged;
    }

    private void ClearCache()
    {
        _previewGeneration++;
        _cache.Clear();
        _lruOrder.Clear();
        lock (_inflightGifDecodes) _inflightGifDecodes.Clear();
    }

    public void ReleaseClearedResources()
    {
        // WriteableBitmap and BitmapImage are non-IClosable ImageSources; native backing memory
        // is freed deterministically when GC finalizes disconnected RCWs.
    }

    public bool SetPaused(bool paused)
    {
        if (_paused == paused) return false;
        _paused = paused;
        if (paused) ClearCache();
        return true;
    }

    private static bool IsGifPath(string path) =>
        Path.GetExtension(path).Equals(".gif", StringComparison.OrdinalIgnoreCase);

    private long EstimatedStaticBytes() =>
        CardLayoutSpec.EstimateStaticBytes(EffectiveDecodeHeight, _cardAspectRatio);

    private void AddToCache(string fullPath, ImageSource source, long estimatedBytes)
    {
        if (_cache.TryGetValue(fullPath, out var existing))
        {
            _lruOrder.Remove(existing.Node);
            _cache.Remove(fullPath);
        }
        while (_cache.Count >= _limits.CacheCapacity && _lruOrder.First is { } oldest)
        {
            _cache.Remove(oldest.Value);
            _lruOrder.RemoveFirst();
        }
        _pressure.AddOrUpdate(source, new NativePressureToken(estimatedBytes));
        var node = _lruOrder.AddLast(fullPath);
        _cache.Add(fullPath, new Thumbnail(source, node));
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
                return cached.Source;
            }
            if (!File.Exists(fullPath)) return null;

            // Never pass animated .gif files directly to WinUI BitmapImage(UriSource),
            // which retains multi-frame native decoders and file handles in memory.
            // Callers load uncached .gif thumbnails asynchronously via GetThumbnailAsync.
            if (IsGifPath(fullPath)) return null;

            // WinUI derives the width from the original aspect ratio.
            var thumbnail = new BitmapImage
            {
                DecodePixelHeight = EffectiveDecodeHeight,
                DecodePixelType = DecodePixelType.Physical,
                CreateOptions = BitmapCreateOptions.IgnoreImageCache,
                AutoPlay = false,
                UriSource = new Uri(fullPath)
            };
            AddToCache(fullPath, thumbnail, EstimatedStaticBytes());
            return thumbnail;
        }
        catch (Exception error) when (error is ArgumentException or UriFormatException or IOException
            or UnauthorizedAccessException or COMException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not load a wallpaper thumbnail: {error.Message}");
            return null;
        }
    }

    public Task<ImageSource?> GetThumbnailAsync(string? imagePath, CancellationToken cancellationToken = default)
    {
        if (_paused || cancellationToken.IsCancellationRequested || string.IsNullOrWhiteSpace(imagePath))
            return Task.FromResult<ImageSource?>(null);

        if (GetThumbnail(imagePath) is { } immediate)
            return Task.FromResult<ImageSource?>(immediate);

        string fullPath;
        try { fullPath = Path.GetFullPath(imagePath); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Task.FromResult<ImageSource?>(null);
        }

        if (!IsGifPath(fullPath)) return Task.FromResult<ImageSource?>(null);

        int generation = _previewGeneration;
        Task<ImageSource?> shared;
        lock (_inflightGifDecodes)
        {
            if (!_inflightGifDecodes.TryGetValue(fullPath, out shared!))
            {
                shared = RunSharedGifDecodeAsync(fullPath, generation);
                if (!shared.IsCompleted)
                    _inflightGifDecodes[fullPath] = shared;
            }
        }
        return cancellationToken.CanBeCanceled
            ? AwaitWithCancellationAsync(shared, cancellationToken)
            : shared;
    }

    private async Task<ImageSource?> RunSharedGifDecodeAsync(string fullPath, int generation)
    {
        Task<ImageSource?>? self = null;
        try
        {
            await Task.Yield();
            lock (_inflightGifDecodes) _inflightGifDecodes.TryGetValue(fullPath, out self);
            return await DecodeSingleGifFrameAsync(fullPath, generation, CancellationToken.None);
        }
        finally
        {
            lock (_inflightGifDecodes)
            {
                if (self is not null
                    && _inflightGifDecodes.TryGetValue(fullPath, out var current)
                    && ReferenceEquals(current, self))
                {
                    _inflightGifDecodes.Remove(fullPath);
                }
            }
        }
    }

    private static async Task<ImageSource?> AwaitWithCancellationAsync(Task<ImageSource?> shared, CancellationToken cancellationToken)
    {
        try
        {
            return await shared.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<ImageSource?> DecodeSingleGifFrameAsync(string fullPath, int generation, CancellationToken cancellationToken)
    {
        bool acquired = false;
        SoftwareBitmap? softwareBitmap = null;
        try
        {
            await _gifDecodeSlots.WaitAsync(cancellationToken);
            acquired = true;
            if (_paused || _previewGeneration != generation || cancellationToken.IsCancellationRequested)
                return null;
            if (_cache.TryGetValue(fullPath, out var existing))
            {
                _lruOrder.Remove(existing.Node);
                _lruOrder.AddLast(existing.Node);
                return existing.Source;
            }

            int height = EffectiveDecodeHeight;
            softwareBitmap = await Task.Run(() => ReadSingleGifSoftwareBitmapAsync(fullPath, height), cancellationToken);
            if (softwareBitmap is null || _paused || _previewGeneration != generation || cancellationToken.IsCancellationRequested)
                return null;

            int width = softwareBitmap.PixelWidth;
            int pixelHeight = softwareBitmap.PixelHeight;
            if (width <= 0 || pixelHeight <= 0) return null;

            var bitmap = new WriteableBitmap(width, pixelHeight);
            softwareBitmap.CopyToBuffer(bitmap.PixelBuffer);
            bitmap.Invalidate();
            softwareBitmap.Dispose();
            softwareBitmap = null;

            AddToCache(fullPath, bitmap, (long)width * pixelHeight * 4);
            return bitmap;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or COMException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not decode GIF thumbnail: {error.Message}");
            return null;
        }
        finally
        {
            softwareBitmap?.Dispose();
            if (acquired) _gifDecodeSlots.Release();
        }
    }

    public Task<WriteableBitmap?> GetGifFallbackAsync(BitmapImage firstFrame) =>
        // All .gif previews now decode directly to a single visible frame via GetThumbnailAsync.
        Task.FromResult<WriteableBitmap?>(null);

    private static async Task<SoftwareBitmap?> ReadSingleGifSoftwareBitmapAsync(string path, int maxHeight)
    {
        using var fileStream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 16384, useAsync: true);
        using var stream = fileStream.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.GifDecoderId, stream);
        if (decoder.FrameCount == 0) return null;

        var chosen = await decoder.GetFrameAsync(0);
        if (decoder.FrameCount > 1 && await IsNearlyBlankAsync(chosen))
        {
            uint count = decoder.FrameCount;
            uint[] sampleFrames = [1, count / 8, count / 4, count / 2, count - 1];
            foreach (uint index in sampleFrames.Distinct().Where(index => index > 0))
            {
                var candidate = await decoder.GetFrameAsync(index);
                // GIFs can store partial updates. A replacement must contain the full image.
                if (candidate.PixelWidth != chosen.PixelWidth || candidate.PixelHeight != chosen.PixelHeight
                    || await IsNearlyBlankAsync(candidate)) continue;
                chosen = candidate;
                break;
            }
        }

        if (chosen.PixelWidth == 0 || chosen.PixelHeight == 0) return null;
        double scale = Math.Min(1.0, maxHeight / (double)chosen.PixelHeight);
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)Math.Max(1, Math.Round(chosen.PixelWidth * scale)),
            ScaledHeight = (uint)Math.Max(1, Math.Round(chosen.PixelHeight * scale)),
            InterpolationMode = BitmapInterpolationMode.Linear
        };
        return await chosen.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            transform,
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage);
    }

    private static async Task<bool> IsNearlyBlankAsync(BitmapFrame frame)
    {
        if (frame.PixelWidth == 0 || frame.PixelHeight == 0) return true;
        var sample = new BitmapTransform
        {
            ScaledWidth = Math.Min(16u, frame.PixelWidth),
            ScaledHeight = Math.Min(16u, frame.PixelHeight)
        };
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
