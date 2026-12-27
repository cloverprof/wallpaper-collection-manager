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
    bool IsShutdown { get; }
    ImageSource? GetThumbnail(string? imagePath);
    ImageSource? GetFrostedBandThumbnail(string? imagePath);
    byte? TryGetBottomLuma(string? imagePath);
    Task<byte?> SampleBottomLumaAsync(string? imagePath, CancellationToken cancellationToken = default);
    Task<ImageSource?> GetThumbnailAsync(string? imagePath, CancellationToken cancellationToken = default);
    bool SetPaused(bool paused);
    bool SetLowMemory(bool enabled);
    bool SetCardDecodeTarget(int decodeHeight, CardAspectRatio aspectRatio);
    void Shutdown();
}

public sealed class ImageCacheService : IImageCacheService, IDisposable
{
    private sealed class Thumbnail(ImageSource source, LinkedListNode<string> node)
    {
        public ImageSource Source { get; } = source;
        public LinkedListNode<string> Node { get; } = node;
    }

    private sealed class LumaEntry(byte luma, LinkedListNode<string> node)
    {
        public byte Luma { get; set; } = luma;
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

    private const int BandCacheCapacity = 128;
    private const int KnownFileExistsCapacity = 4096;

    private AppearanceSettings _limits = new();
    private int? _cardDecodeHeight;
    private CardAspectRatio _cardAspectRatio = CardAspectRatio.Square;
    private readonly Dictionary<string, Thumbnail> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Thumbnail> _bandCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LumaEntry> _bottomLumaCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _knownFileExists = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<ImageSource?>> _inflightGifDecodes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<byte?>> _inflightLumaSamples = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _lruOrder = new();
    private readonly LinkedList<string> _bandLruOrder = new();
    private readonly LinkedList<string> _lumaLruOrder = new();
    private readonly object _lumaLock = new();
    private readonly ConditionalWeakTable<ImageSource, NativePressureToken> _pressure = new();
    private readonly SemaphoreSlim _gifDecodeSlots = new(4);
    private readonly SemaphoreSlim _lumaDecodeSlots = new(2);
    private readonly ImageCacheShutdownGuard _lifecycle = new();

    public bool IsPaused => _lifecycle.IsPaused;
    public bool IsShutdown => _lifecycle.IsShutdown;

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
        _lifecycle.ResetGeneration();
        _cache.Clear();
        _lruOrder.Clear();
        _bandCache.Clear();
        _bandLruOrder.Clear();
        _knownFileExists.Clear();
        lock (_inflightGifDecodes) _inflightGifDecodes.Clear();
        lock (_inflightLumaSamples) _inflightLumaSamples.Clear();
    }

    public void Shutdown()
    {
        if (!_lifecycle.Shutdown()) return;
        _cache.Clear();
        _lruOrder.Clear();
        _bandCache.Clear();
        _bandLruOrder.Clear();
        _knownFileExists.Clear();
        lock (_lumaLock)
        {
            _bottomLumaCache.Clear();
            _lumaLruOrder.Clear();
        }
        lock (_inflightGifDecodes) _inflightGifDecodes.Clear();
        lock (_inflightLumaSamples) _inflightLumaSamples.Clear();
    }

    public void Dispose() => Shutdown();

    public bool SetPaused(bool paused)
    {
        if (!_lifecycle.SetPaused(paused)) return false;
        if (paused)
        {
            _cache.Clear();
            _lruOrder.Clear();
            _bandCache.Clear();
            _bandLruOrder.Clear();
            _knownFileExists.Clear();
            lock (_inflightGifDecodes) _inflightGifDecodes.Clear();
            lock (_inflightLumaSamples) _inflightLumaSamples.Clear();
        }
        return true;
    }

    private static bool IsGifPath(string path) => ImageCachePathHelper.IsGifPath(path);

    private bool FileExistsCached(string fullPath)
    {
        if (_knownFileExists.TryGetValue(fullPath, out bool exists))
            return exists;
        exists = File.Exists(fullPath);
        if (_knownFileExists.Count >= KnownFileExistsCapacity)
            _knownFileExists.Clear();
        _knownFileExists[fullPath] = exists;
        return exists;
    }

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
        if (!_lifecycle.CanStartDecode || string.IsNullOrWhiteSpace(imagePath)) return null;

        try
        {
            string fullPath = ImageCachePathHelper.NormalizeFast(imagePath);
            if (_cache.TryGetValue(fullPath, out var cached))
            {
                _lruOrder.Remove(cached.Node);
                _lruOrder.AddLast(cached.Node);
                return cached.Source;
            }
            // Never pass animated .gif files directly to WinUI BitmapImage(UriSource),
            // which retains multi-frame native decoders and file handles in memory.
            // Check .gif BEFORE File.Exists so uncached GIFs never stall the UI thread on disk I/O.
            if (IsGifPath(fullPath)) return null;
            if (!FileExistsCached(fullPath)) return null;

            // WinUI derives the width from the original aspect ratio.
            var thumbnail = new BitmapImage
            {
                DecodePixelHeight = EffectiveDecodeHeight,
                DecodePixelType = DecodePixelType.Physical,
                CreateOptions = BitmapCreateOptions.IgnoreImageCache,
                AutoPlay = false,
                UriSource = new Uri(fullPath)
            };
            if (!_lifecycle.CanStartDecode) return null;
            AddToCache(fullPath, thumbnail, EstimatedStaticBytes());
            return thumbnail;
        }
        catch (Exception error) when (error is ArgumentException or UriFormatException or IOException
            or UnauthorizedAccessException or COMException or InvalidOperationException or ObjectDisposedException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not load a wallpaper thumbnail: {error.Message}");
            return null;
        }
    }

    private long EstimatedBandBytes()
    {
        double widthFactor = _cardAspectRatio switch
        {
            CardAspectRatio.FourThree => 4.0 / 3.0,
            CardAspectRatio.Widescreen => 16.0 / 9.0,
            _ => 1.0
        };
        int h = Math.Max(1, (int)Math.Round(CardLayoutSpec.FrostedDecodeWidth / widthFactor));
        return Math.Max(4096L, (long)CardLayoutSpec.FrostedDecodeWidth * h * 4L);
    }

    private void AddToBandCache(string fullPath, ImageSource source)
    {
        if (_bandCache.TryGetValue(fullPath, out var existing))
        {
            _bandLruOrder.Remove(existing.Node);
            _bandCache.Remove(fullPath);
        }
        while (_bandCache.Count >= BandCacheCapacity && _bandLruOrder.First is { } oldest)
        {
            _bandCache.Remove(oldest.Value);
            _bandLruOrder.RemoveFirst();
        }
        _pressure.AddOrUpdate(source, new NativePressureToken(EstimatedBandBytes()));
        var node = _bandLruOrder.AddLast(fullPath);
        _bandCache.Add(fullPath, new Thumbnail(source, node));
    }

    public ImageSource? GetFrostedBandThumbnail(string? imagePath)
    {
        if (!_lifecycle.CanStartDecode || _limits.LowMemory || string.IsNullOrWhiteSpace(imagePath)) return null;
        try
        {
            string fullPath = ImageCachePathHelper.NormalizeFast(imagePath);
            if (_bandCache.TryGetValue(fullPath, out var cached))
            {
                _bandLruOrder.Remove(cached.Node);
                _bandLruOrder.AddLast(cached.Node);
                return cached.Source;
            }
            if (IsGifPath(fullPath) || !FileExistsCached(fullPath)) return null;

            // 48px-wide cover decode (~9 KB) stretched with bilinear filtering creates a light, crisp frosted band (~7-8px soft blur).
            var band = new BitmapImage
            {
                DecodePixelWidth = CardLayoutSpec.FrostedDecodeWidth,
                DecodePixelType = DecodePixelType.Physical,
                CreateOptions = BitmapCreateOptions.IgnoreImageCache,
                AutoPlay = false,
                UriSource = new Uri(fullPath)
            };
            if (!_lifecycle.CanStartDecode) return null;
            AddToBandCache(fullPath, band);
            return band;
        }
        catch (Exception error) when (error is ArgumentException or UriFormatException or IOException
            or UnauthorizedAccessException or COMException or InvalidOperationException or ObjectDisposedException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not load frosted band thumbnail: {error.Message}");
            return null;
        }
    }

    public byte? TryGetBottomLuma(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath)) return null;
        string fullPath;
        try { fullPath = ImageCachePathHelper.NormalizeFast(imagePath); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        lock (_lumaLock)
        {
            if (!_bottomLumaCache.TryGetValue(fullPath, out var entry)) return null;
            _lumaLruOrder.Remove(entry.Node);
            _lumaLruOrder.AddLast(entry.Node);
            return entry.Luma;
        }
    }

    private void StoreBottomLuma(string fullPath, byte luma)
    {
        lock (_lumaLock)
        {
            if (_bottomLumaCache.TryGetValue(fullPath, out var existing))
            {
                existing.Luma = luma;
                _lumaLruOrder.Remove(existing.Node);
                _lumaLruOrder.AddLast(existing.Node);
                return;
            }
            while (_bottomLumaCache.Count >= CardLayoutSpec.BottomLumaCacheCapacity && _lumaLruOrder.First is { } oldest)
            {
                _bottomLumaCache.Remove(oldest.Value);
                _lumaLruOrder.RemoveFirst();
            }
            var node = _lumaLruOrder.AddLast(fullPath);
            _bottomLumaCache.Add(fullPath, new LumaEntry(luma, node));
        }
    }

    public Task<byte?> SampleBottomLumaAsync(string? imagePath, CancellationToken cancellationToken = default)
    {
        if (!_lifecycle.CanStartDecode || cancellationToken.IsCancellationRequested || string.IsNullOrWhiteSpace(imagePath))
            return Task.FromResult<byte?>(null);

        string fullPath;
        try { fullPath = ImageCachePathHelper.NormalizeFast(imagePath); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Task.FromResult<byte?>(null);
        }

        if (TryGetBottomLuma(fullPath) is { } cached)
            return Task.FromResult<byte?>(cached);

        var lease = _lifecycle.TryEnterDecode();
        if (lease is null) return Task.FromResult<byte?>(null);

        Task<byte?> shared;
        bool ownsLease = false;
        lock (_inflightLumaSamples)
        {
            if (!_inflightLumaSamples.TryGetValue(fullPath, out shared!))
            {
                ownsLease = true;
                shared = RunSharedBottomLumaAsync(fullPath, lease);
                if (!shared.IsCompleted)
                    _inflightLumaSamples[fullPath] = shared;
            }
        }
        if (!ownsLease) lease.Dispose();
        return cancellationToken.CanBeCanceled
            ? AwaitLumaWithCancellationAsync(shared, cancellationToken)
            : shared;
    }

    private async Task<byte?> RunSharedBottomLumaAsync(string fullPath, ImageCacheShutdownGuard.DecodeLease lease)
    {
        Task<byte?>? self = null;
        bool acquired = false;
        try
        {
            await Task.Yield();
            if (!_lifecycle.IsCurrent(lease.Generation) || lease.Token.IsCancellationRequested)
                return null;
            lock (_inflightLumaSamples) _inflightLumaSamples.TryGetValue(fullPath, out self);
            await _lumaDecodeSlots.WaitAsync(lease.Token).ConfigureAwait(false);
            acquired = true;
            if (!_lifecycle.IsCurrent(lease.Generation) || lease.Token.IsCancellationRequested)
                return null;
            if (TryGetBottomLuma(fullPath) is { } existing)
                return existing;

            byte? luma = await Task.Run(() => ReadBottomLumaAsync(fullPath, lease.Token), lease.Token).ConfigureAwait(false);
            if (luma is { } value && _lifecycle.IsCurrent(lease.Generation))
                StoreBottomLuma(fullPath, value);
            return luma;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException
            or COMException or InvalidOperationException or ObjectDisposedException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not sample cover bottom luma: {error.Message}");
            return null;
        }
        finally
        {
            if (acquired) _lumaDecodeSlots.Release();
            lock (_inflightLumaSamples)
            {
                if (self is not null
                    && _inflightLumaSamples.TryGetValue(fullPath, out var current)
                    && ReferenceEquals(current, self))
                {
                    _inflightLumaSamples.Remove(fullPath);
                }
            }
            lease.Dispose();
        }
    }

    private static async Task<byte?> AwaitLumaWithCancellationAsync(Task<byte?> shared, CancellationToken cancellationToken)
    {
        try { return await shared.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return null; }
    }

    private static async Task<byte?> ReadBottomLumaAsync(string fullPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var info = new FileInfo(fullPath);
        if (!info.Exists || info.Length <= 0 || !NativeImageStreamGuard.IsReadableSize((ulong)info.Length))
            return null;

        // Native WinRT StorageFile stream avoids FileStream.AsRandomAccessStream() managed callbacks.
        // Never forward cancellationToken into BitmapDecoder/GetPixelDataAsync .AsTask(token):
        // Windows.Graphics.dll+0x57586 AVs on NULL IPixelDataProvider if GetPixelDataAsync.Cancel() fires mid-decode.
        using var stream = await ThemeArtwork.OpenNativeReadStreamAsync(fullPath, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var decoder = IsGifPath(fullPath)
            ? await BitmapDecoder.CreateAsync(BitmapDecoder.GifDecoderId, stream).AsTask().ConfigureAwait(false)
            : await BitmapDecoder.CreateAsync(stream).AsTask().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        uint srcW = decoder.PixelWidth;
        uint srcH = decoder.PixelHeight;
        if (srcW == 0 || srcH == 0) return null;

        const uint target = 32u;
        var transform = new BitmapTransform
        {
            ScaledWidth = Math.Min(target, srcW),
            ScaledHeight = Math.Min(target, srcH),
            InterpolationMode = BitmapInterpolationMode.Linear
        };
        var pixels = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Straight,
            transform,
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage).AsTask().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        byte[] data = pixels.DetachPixelData();
        return CardLayoutSpec.ComputeBottomLeftRegionStats(
            data,
            (int)transform.ScaledWidth,
            (int)transform.ScaledHeight);
    }

    public Task<ImageSource?> GetThumbnailAsync(string? imagePath, CancellationToken cancellationToken = default)
    {
        if (!_lifecycle.CanStartDecode || cancellationToken.IsCancellationRequested || string.IsNullOrWhiteSpace(imagePath))
            return Task.FromResult<ImageSource?>(null);

        if (GetThumbnail(imagePath) is { } immediate)
            return Task.FromResult<ImageSource?>(immediate);

        string fullPath;
        try { fullPath = ImageCachePathHelper.NormalizeFast(imagePath); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Task.FromResult<ImageSource?>(null);
        }

        if (!IsGifPath(fullPath)) return Task.FromResult<ImageSource?>(null);

        var lease = _lifecycle.TryEnterDecode();
        if (lease is null) return Task.FromResult<ImageSource?>(null);

        Task<ImageSource?> shared;
        bool ownsLease = false;
        lock (_inflightGifDecodes)
        {
            if (!_inflightGifDecodes.TryGetValue(fullPath, out shared!))
            {
                ownsLease = true;
                shared = RunSharedGifDecodeAsync(fullPath, lease);
                if (!shared.IsCompleted)
                    _inflightGifDecodes[fullPath] = shared;
            }
        }
        if (!ownsLease) lease.Dispose();
        return cancellationToken.CanBeCanceled
            ? AwaitWithCancellationAsync(shared, cancellationToken)
            : shared;
    }

    private async Task<ImageSource?> RunSharedGifDecodeAsync(string fullPath, ImageCacheShutdownGuard.DecodeLease lease)
    {
        Task<ImageSource?>? self = null;
        try
        {
            await Task.Yield();
            if (!_lifecycle.IsCurrent(lease.Generation) || lease.Token.IsCancellationRequested)
                return null;
            lock (_inflightGifDecodes) _inflightGifDecodes.TryGetValue(fullPath, out self);
            return await DecodeSingleGifFrameAsync(fullPath, lease.Generation, lease.Token);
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
            lease.Dispose();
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
            if (!_lifecycle.IsCurrent(generation) || cancellationToken.IsCancellationRequested)
                return null;
            if (_cache.TryGetValue(fullPath, out var existing))
            {
                _lruOrder.Remove(existing.Node);
                _lruOrder.AddLast(existing.Node);
                return existing.Source;
            }

            int height = EffectiveDecodeHeight;
            softwareBitmap = await Task.Run(() => ReadSingleGifSoftwareBitmapAsync(fullPath, height, cancellationToken), cancellationToken);
            if (softwareBitmap is null || !_lifecycle.IsCurrent(generation) || cancellationToken.IsCancellationRequested)
                return null;

            int width = softwareBitmap.PixelWidth;
            int pixelHeight = softwareBitmap.PixelHeight;
            if (width <= 0 || pixelHeight <= 0) return null;

            var bitmap = new WriteableBitmap(width, pixelHeight);
            softwareBitmap.CopyToBuffer(bitmap.PixelBuffer);
            bitmap.Invalidate();
            softwareBitmap.Dispose();
            softwareBitmap = null;

            if (!_lifecycle.IsCurrent(generation) || cancellationToken.IsCancellationRequested)
                return null;

            AddToCache(fullPath, bitmap, (long)width * pixelHeight * 4);
            return bitmap;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException
            or COMException or InvalidOperationException or ObjectDisposedException)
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

    private static async Task<SoftwareBitmap?> ReadSingleGifSoftwareBitmapAsync(string path, int maxHeight, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Use a native WinRT StorageFile stream instead of FileStream.AsRandomAccessStream() so
        // WindowsCodecs reads directly from the OS handle without per-read SHCore -> CoreCLR -> ComWrappers callbacks.
        using var stream = await ThemeArtwork.OpenNativeReadStreamAsync(path, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.GifDecoderId, stream).AsTask().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (decoder.FrameCount == 0) return null;

        var chosen = await decoder.GetFrameAsync(0);
        cancellationToken.ThrowIfCancellationRequested();
        if (decoder.FrameCount > 1 && await IsNearlyBlankAsync(chosen))
        {
            uint count = decoder.FrameCount;
            uint[] sampleFrames = [1, count / 8, count / 4, count / 2, count - 1];
            foreach (uint index in sampleFrames.Distinct().Where(index => index > 0))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var candidate = await decoder.GetFrameAsync(index);
                // GIFs can store partial updates. A replacement must contain the full image.
                if (candidate.PixelWidth != chosen.PixelWidth || candidate.PixelHeight != chosen.PixelHeight
                    || await IsNearlyBlankAsync(candidate)) continue;
                chosen = candidate;
                break;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (chosen.PixelWidth == 0 || chosen.PixelHeight == 0) return null;
        double scale = Math.Min(1.0, maxHeight / (double)chosen.PixelHeight);
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)Math.Max(1, Math.Round(chosen.PixelWidth * scale)),
            ScaledHeight = (uint)Math.Max(1, Math.Round(chosen.PixelHeight * scale)),
            InterpolationMode = BitmapInterpolationMode.Linear
        };
        var softwareBitmap = await chosen.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            transform,
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage).AsTask().ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested)
        {
            softwareBitmap.Dispose();
            return null;
        }
        return softwareBitmap;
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
