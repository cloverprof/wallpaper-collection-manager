using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Services;
using Windows.Graphics.Imaging;
using System.Runtime.InteropServices.WindowsRuntime;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    private sealed class DecodedBitmapEntry(
        string key,
        WriteableBitmap bitmap,
        long byteSize,
        string logicalIdentity,
        int maxDim,
        int sourceWidth,
        int sourceHeight)
    {
        public string Key { get; } = key;
        public WriteableBitmap Bitmap { get; } = bitmap;
        public long ByteSize { get; } = byteSize;
        public string LogicalIdentity { get; } = logicalIdentity;
        public int MaxDim { get; } = maxDim;
        public int SourceWidth { get; } = sourceWidth;
        public int SourceHeight { get; } = sourceHeight;
    }

    /// <summary>
    /// Bounded LRU cache of already-decoded WriteableBitmaps so switching videos or scrolling
    /// commits cached frames synchronously with ZERO placeholder flash (Astra Section 03.7).
    /// Eviction drops only cache references — never clears images currently displayed on screen.
    /// </summary>
    private sealed class DecodedImageLruCache
    {
        private readonly Dictionary<string, LinkedListNode<DecodedBitmapEntry>> _map = new(StringComparer.Ordinal);
        private readonly LinkedList<DecodedBitmapEntry> _lru = new();
        private long _totalBytes;
        private long _maxBytes = 96L * 1024 * 1024;
        private int _maxEntries = 96;

        public long MaxBytes => _maxBytes;
        public int MaxEntries => _maxEntries;
        public int Count => _map.Count;
        public long TotalBytes => _totalBytes;

        public void SetBudget(bool lowMemory)
        {
            _maxBytes = lowMemory ? 24L * 1024 * 1024 : 96L * 1024 * 1024;
            _maxEntries = lowMemory ? 24 : 96;
            EvictIfNeeded();
        }

        public bool TryGetExact(string cacheKey, out WriteableBitmap? bitmap, out int sourceWidth, out int sourceHeight)
        {
            if (_map.TryGetValue(cacheKey, out var node))
            {
                Promote(node);
                bitmap = node.Value.Bitmap;
                sourceWidth = node.Value.SourceWidth;
                sourceHeight = node.Value.SourceHeight;
                return true;
            }
            bitmap = null;
            sourceWidth = 0;
            sourceHeight = 0;
            return false;
        }

        public bool TryGetExact(string cacheKey, out WriteableBitmap? bitmap) =>
            TryGetExact(cacheKey, out bitmap, out _, out _);

        /// <summary>
        /// Returns the highest-resolution cached bitmap for the same logical artwork so
        /// upgrading resolution never drops back to a skeleton or placeholder.
        /// </summary>
        public bool TryGetAnyForLogical(string logicalIdentity, out WriteableBitmap? bitmap, out int maxDim, out int sourceWidth, out int sourceHeight)
        {
            DecodedBitmapEntry? best = null;
            for (var node = _lru.First; node is not null; node = node.Next)
            {
                if (!string.Equals(node.Value.LogicalIdentity, logicalIdentity, StringComparison.Ordinal))
                    continue;
                if (best is null || node.Value.MaxDim > best.MaxDim)
                    best = node.Value;
            }
            if (best is not null)
            {
                bitmap = best.Bitmap;
                maxDim = best.MaxDim;
                sourceWidth = best.SourceWidth;
                sourceHeight = best.SourceHeight;
                return true;
            }
            bitmap = null;
            maxDim = 0;
            sourceWidth = 0;
            sourceHeight = 0;
            return false;
        }

        public void Put(string cacheKey, string logicalIdentity, WriteableBitmap bitmap, int width, int height, int sourceWidth, int sourceHeight)
        {
            long bytes = Math.Max(1L, (long)width * height * 4L);
            int maxDim = Math.Max(width, height);
            if (_map.TryGetValue(cacheKey, out var existing))
            {
                _totalBytes -= existing.Value.ByteSize;
                existing.Value = new DecodedBitmapEntry(cacheKey, bitmap, bytes, logicalIdentity, maxDim, sourceWidth, sourceHeight);
                _totalBytes += bytes;
                Promote(existing);
            }
            else
            {
                var entry = new DecodedBitmapEntry(cacheKey, bitmap, bytes, logicalIdentity, maxDim, sourceWidth, sourceHeight);
                var node = new LinkedListNode<DecodedBitmapEntry>(entry);
                _lru.AddFirst(node);
                _map[cacheKey] = node;
                _totalBytes += bytes;
            }
            EvictIfNeeded();
        }

        public void Clear()
        {
            _map.Clear();
            _lru.Clear();
            _totalBytes = 0;
        }

        private void Promote(LinkedListNode<DecodedBitmapEntry> node)
        {
            if (!ReferenceEquals(_lru.First, node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
            }
        }

        private void EvictIfNeeded()
        {
            while ((_map.Count > _maxEntries || _totalBytes > _maxBytes) && _lru.Last is { } tail)
            {
                _lru.RemoveLast();
                _map.Remove(tail.Value.Key);
                _totalBytes -= tail.Value.ByteSize;
            }
        }
    }

    private sealed class RefCountedDecodedFrame(
        SoftwareBitmap bitmap,
        int width,
        int height,
        int sourceWidth,
        int sourceHeight)
    {
        private int _refCount = 1;
        public SoftwareBitmap Bitmap { get; } = bitmap;
        public int Width { get; } = width;
        public int Height { get; } = height;
        public int SourceWidth { get; } = sourceWidth;
        public int SourceHeight { get; } = sourceHeight;

        public DecodedFrameLease? TryAcquireLease()
        {
            while (true)
            {
                int current = Volatile.Read(ref _refCount);
                if (current <= 0) return null;
                if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                    return new DecodedFrameLease(this);
            }
        }

        public void ReleaseRef()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                try { Bitmap.Dispose(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private sealed class DecodedFrameLease(RefCountedDecodedFrame frame) : IDisposable
    {
        private RefCountedDecodedFrame? _frame = frame;
        public SoftwareBitmap Bitmap => _frame!.Bitmap;
        public int Width => _frame!.Width;
        public int Height => _frame!.Height;
        public int SourceWidth => _frame!.SourceWidth;
        public int SourceHeight => _frame!.SourceHeight;

        public void Dispose() => Interlocked.Exchange(ref _frame, null)?.ReleaseRef();
    }

    private sealed class SingleFlightDecodeEntry
    {
        public required CancellationTokenSource Cts { get; init; }
        public required Task<RefCountedDecodedFrame?> Task { get; init; }
        public int Waiters;
    }

    private readonly DecodedImageLruCache _decodedCache = new();
    private readonly Dictionary<string, SingleFlightDecodeEntry> _singleFlightDecodes = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _decodeGate = new(2, 2);
    private readonly SemaphoreSlim _lowMemoryDecodeGate = new(1, 1);
    private WorkshopThumbnailDiskCache? _steamDiskCache;
    private int _maxConcurrentDecodes = 2;
    private bool _lowMemoryImageMode;
    private int _imagePipelineDisposed;

    private void InitializeImagePipeline()
    {
        bool lowMem = ThemeService.Active.Current.LowMemory;
        _steamDiskCache = new WorkshopThumbnailDiskCache(lowMemory: lowMem);
        ApplyImageCacheBudget(lowMem);
        BilibiliImagePipeline.Shared.AssetReady += OnImageAssetReady;
    }

    private void ApplyImageCacheBudget(bool lowMemory)
    {
        _lowMemoryImageMode = lowMemory;
        _maxConcurrentDecodes = lowMemory ? 1 : 2;
        _decodedCache.SetBudget(lowMemory);
        _steamDiskCache?.SetLowMemory(lowMemory);
    }

    private void ClearDecodedImagesForHide()
    {
        _decodedCache.Clear();
        _pendingAssetReady.Clear();
        lock (_singleFlightDecodes)
        {
            foreach (var entry in _singleFlightDecodes.Values)
            {
                try { entry.Cts.Cancel(); } catch (ObjectDisposedException) { }
            }
            _singleFlightDecodes.Clear();
        }
        _steamDiskCache?.FlushNow();
    }

    private void DisposeImagePipeline()
    {
        if (Interlocked.Exchange(ref _imagePipelineDisposed, 1) != 0)
            return;
        BilibiliImagePipeline.Shared.AssetReady -= OnImageAssetReady;
        _pendingAssetReady.Clear();
        _decodedCache.Clear();
        lock (_singleFlightDecodes)
        {
            foreach (var entry in _singleFlightDecodes.Values)
            {
                try { entry.Cts.Cancel(); } catch (ObjectDisposedException) { }
            }
            _singleFlightDecodes.Clear();
        }
        DisposeImageTimers();
        _trackedImageSlots.Clear();
        try { _steamDiskCache?.Dispose(); } catch (Exception) { }
        _steamDiskCache = null;
        try { _decodeGate.Dispose(); } catch (ObjectDisposedException) { }
        try { _lowMemoryDecodeGate.Dispose(); } catch (ObjectDisposedException) { }
    }

    private static string BuildLogicalImageKey(bool isBiliCover, string identityOrUrl, ulong updatedUnix) =>
        isBiliCover
            ? $"bili:{BilibiliApiClient.StripStandardBiliCdnSuffix(BilibiliApiClient.NormalizeHttpsImageUrl(identityOrUrl))}"
            : $"ws:{identityOrUrl}:{updatedUnix}";

    private static string BuildDecodedCacheKey(string logicalKey, DecodeTarget target, int sourceQualityTier = -1)
    {
        int tier = sourceQualityTier >= 0 ? sourceQualityTier : ResolveTargetQualityTier(target);
        return $"{logicalKey}@q{tier}:{(int)target.Purpose}:{target.PixelWidth}x{target.PixelHeight}";
    }

    internal static int ResolveTargetQualityTier(DecodeTarget target)
    {
        if (target.UsesFullResolutionAsset) return 3;
        if (target.UsesHdBiliAsset) return 2;
        if (target.PixelWidth <= 320 && target.PixelHeight <= 180) return 0;
        return 1;
    }

    private async Task<DecodedFrameLease?> DecodeSingleFlightAsync(
        string cacheKey,
        byte[] imageBytes,
        DecodeTarget target,
        CancellationToken ct)
    {
        if (Volatile.Read(ref _imagePipelineDisposed) != 0 || _isClosed)
            return null;
        ct.ThrowIfCancellationRequested();

        SingleFlightDecodeEntry entry;
        lock (_singleFlightDecodes)
        {
            if (!_singleFlightDecodes.TryGetValue(cacheKey, out entry!))
            {
                var entryCts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
                var task = RunDecodedWorkerAsync(imageBytes, target, entryCts.Token);
                entry = new SingleFlightDecodeEntry { Cts = entryCts, Task = task, Waiters = 1 };
                _singleFlightDecodes[cacheKey] = entry;
            }
            else
            {
                entry.Waiters++;
            }
        }

        try
        {
            var frame = await entry.Task.WaitAsync(ct);
            return frame?.TryAcquireLease();
        }
        finally
        {
            bool cancelAndDispose = false;
            lock (_singleFlightDecodes)
            {
                entry.Waiters--;
                if (entry.Waiters <= 0)
                {
                    if (_singleFlightDecodes.TryGetValue(cacheKey, out var cur) && ReferenceEquals(cur, entry))
                        _singleFlightDecodes.Remove(cacheKey);
                    cancelAndDispose = true;
                }
            }
            if (cancelAndDispose)
            {
                try { entry.Cts.Cancel(); } catch (ObjectDisposedException) { }
                if (entry.Task.IsCompleted)
                {
                    if (entry.Task.IsCompletedSuccessfully)
                        entry.Task.Result?.ReleaseRef();
                    try { entry.Cts.Dispose(); } catch (ObjectDisposedException) { }
                }
                else
                {
                    _ = entry.Task.ContinueWith(
                        static (t, state) =>
                        {
                            if (t.IsCompletedSuccessfully)
                                t.Result?.ReleaseRef();
                            try { ((CancellationTokenSource)state!).Dispose(); } catch (ObjectDisposedException) { }
                        },
                        entry.Cts,
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            }
        }
    }

    private async Task<RefCountedDecodedFrame?> RunDecodedWorkerAsync(
        byte[] imageBytes,
        DecodeTarget target,
        CancellationToken ct)
    {
        if (Volatile.Read(ref _imagePipelineDisposed) != 0 || _isClosed || ct.IsCancellationRequested)
            return null;

        bool acquiredLowMem = false;
        bool acquiredDecode = false;
        try
        {
            if (_maxConcurrentDecodes <= 1)
            {
                await _lowMemoryDecodeGate.WaitAsync(ct).ConfigureAwait(false);
                acquiredLowMem = true;
            }
            await _decodeGate.WaitAsync(ct).ConfigureAwait(false);
            acquiredDecode = true;

            if (Volatile.Read(ref _imagePipelineDisposed) != 0 || _isClosed)
                return null;
            ct.ThrowIfCancellationRequested();

            return await Task.Run(() => DecodeSingleFrameAsync(imageBytes, target, ct), ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _imagePipelineDisposed) != 0 || _isClosed)
        {
            return null;
        }
        finally
        {
            if (acquiredDecode)
            {
                try { _decodeGate.Release(); } catch (ObjectDisposedException) { }
            }
            if (acquiredLowMem)
            {
                try { _lowMemoryDecodeGate.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private WriteableBitmap CreateBitmapOnUiThread(
        string cacheKey,
        string logicalKey,
        SoftwareBitmap softwareBitmap,
        int width,
        int height,
        int sourceWidth,
        int sourceHeight)
    {
        var bmp = new WriteableBitmap(width, height);
        softwareBitmap.CopyToBuffer(bmp.PixelBuffer);
        bmp.Invalidate();
        _decodedCache.Put(cacheKey, logicalKey, bmp, width, height, sourceWidth, sourceHeight);
        return bmp;
    }

    private static async Task<RefCountedDecodedFrame?> DecodeSingleFrameAsync(
        byte[] imageBytes,
        DecodeTarget target,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var ras = await ThemeArtwork.ToNativeMemoryStreamAsync(imageBytes).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var decoder = await BitmapDecoder.CreateAsync(ras);
        ct.ThrowIfCancellationRequested();
        if (decoder.FrameCount == 0)
            return null;

        var chosen = await decoder.GetFrameAsync(0);
        ct.ThrowIfCancellationRequested();
        if (IsGifBytes(imageBytes) && decoder.FrameCount > 1 && await IsGifFrameNearlyBlankAsync(chosen))
        {
            uint count = decoder.FrameCount;
            uint[] sampleFrames = [1, count / 8, count / 4, count / 2, count - 1];
            foreach (uint index in sampleFrames.Distinct().Where(idx => idx > 0))
            {
                ct.ThrowIfCancellationRequested();
                var candidate = await decoder.GetFrameAsync(index);
                if (candidate.PixelWidth != chosen.PixelWidth || candidate.PixelHeight != chosen.PixelHeight
                    || await IsGifFrameNearlyBlankAsync(candidate))
                    continue;
                chosen = candidate;
                break;
            }
        }

        ct.ThrowIfCancellationRequested();
        if (chosen.PixelWidth == 0 || chosen.PixelHeight == 0)
            return null;

        var (scaledW, scaledH) = BilibiliComparisonLayout.ComputeScaledSize(
            chosen.PixelWidth, chosen.PixelHeight, target);
        if (scaledW == 0 || scaledH == 0)
            return null;

        var softwareBitmap = await chosen.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            new BitmapTransform
            {
                ScaledWidth = scaledW,
                ScaledHeight = scaledH,
                InterpolationMode = BitmapInterpolationMode.Linear
            },
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.DoNotColorManage).AsTask().ConfigureAwait(false);

        if (ct.IsCancellationRequested || softwareBitmap.PixelWidth <= 0 || softwareBitmap.PixelHeight <= 0)
        {
            softwareBitmap.Dispose();
            return null;
        }

        return new RefCountedDecodedFrame(
            softwareBitmap,
            softwareBitmap.PixelWidth,
            softwareBitmap.PixelHeight,
            (int)chosen.PixelWidth,
            (int)chosen.PixelHeight);
    }

    private static async Task<bool> IsGifFrameNearlyBlankAsync(BitmapFrame frame)
    {
        if (frame.PixelWidth == 0 || frame.PixelHeight == 0) return true;
        var pixels = await frame.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Straight,
            new BitmapTransform
            {
                ScaledWidth = Math.Min(16u, frame.PixelWidth),
                ScaledHeight = Math.Min(16u, frame.PixelHeight)
            },
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage);
        byte[] data = pixels.DetachPixelData();
        int required = Math.Max(1, data.Length / (4 * 20));
        int visible = 0;
        for (int i = 0; i < data.Length; i += 4)
        {
            if (data[i + 3] > 32 && (data[i] > 24 || data[i + 1] > 24 || data[i + 2] > 24) && ++visible >= required)
                return false;
        }
        return true;
    }

    private static bool IsGifBytes(byte[] data) =>
        data.Length >= 6 && data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F';
}
