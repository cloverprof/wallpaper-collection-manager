using System.Collections.Concurrent;
using System.IO;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Text;
using WallArchivist.Classification;

namespace WallArchivist.Services;

internal sealed record SimilarWallpaper(WallpaperInfo Wallpaper, long? FolderBytes, int PreviewWidth = 0, int PreviewHeight = 0);
internal sealed record SimilarWallpaperGroup(SimilarWallpaper[] Members, SimilarGroupMatchSummary MatchSummary);
internal sealed record SimilarWallpaperScan(int Compared, int Total, SimilarWallpaperGroup[] Groups, int IgnoredPairCount = 0);

internal static class SimilarWallpaperScanner
{
    private const int SamplePixelBytes = SimilarWallpaperMatcher.SampleSize * SimilarWallpaperMatcher.SampleSize * 4;
    private const int CacheFormatVersion = 1;
    private const int MaxCacheEntries = 8192;
    private static readonly byte[] CacheMagic = "WASIM001"u8.ToArray();

    private sealed record CachedPreviewSample(
        string Path,
        long FileLength,
        long LastWriteUtcTicks,
        int Width,
        int Height,
        byte[]? Bgra32);

    private static string DefaultCacheFilePath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AppIdentity.Name,
            "Cache",
            "similar-signatures.v1.bin");

    public static Task<SimilarWallpaperScan> ScanAsync(
        IReadOnlyList<WallpaperInfo> scope,
        IProgress<int>? progress,
        CancellationToken cancellation,
        IReadOnlySet<string>? ignoredPairs = null,
        string? cacheFilePath = null) => Task.Run(() =>
    {
        var wallpapers = scope.DistinctBy(WorkshopWallpaperReference.ForWallpaper, StringComparer.OrdinalIgnoreCase).ToArray();
        var refs = wallpapers.Select(WorkshopWallpaperReference.ForWallpaper).ToArray();
        var signatures = new WallpaperVisualSignature?[wallpapers.Length];
        var widths = new int[wallpapers.Length];
        var heights = new int[wallpapers.Length];

        string? resolvedCachePath = cacheFilePath is null
            ? DefaultCacheFilePath()
            : (cacheFilePath.Length == 0 ? null : cacheFilePath);

        var loadedCache = resolvedCachePath is not null
            ? LoadCache(resolvedCachePath)
            : new Dictionary<string, CachedPreviewSample>(StringComparer.OrdinalIgnoreCase);
        var updatedEntries = new ConcurrentDictionary<string, CachedPreviewSample>(StringComparer.OrdinalIgnoreCase);
        int cacheDirty = 0;

        int decodeWorkers = Math.Clamp(Environment.ProcessorCount, 2, 8);
        var decodeOptions = new ParallelOptions { MaxDegreeOfParallelism = decodeWorkers, CancellationToken = cancellation };
        int processed = 0;

        // 1. Decode / hit cache in parallel using thread-local native WIC factory & reusable 4KB pixel buffer
        Parallel.ForEach(
            Partitioner.Create(0, wallpapers.Length, Math.Max(1, wallpapers.Length / (decodeWorkers * 4))),
            decodeOptions,
            () => (Factory: CreateWicFactory(), Buffer: new byte[SamplePixelBytes]),
            (range, _, state) =>
            {
                for (int index = range.Item1; index < range.Item2; index++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    string? path = wallpapers[index].PreviewPath;
                    var (sig, width, height) = ReadOrCacheSignature(
                        path,
                        state.Factory,
                        state.Buffer,
                        loadedCache,
                        updatedEntries,
                        ref cacheDirty,
                        cancellation);
                    signatures[index] = sig;
                    widths[index] = width;
                    heights[index] = height;
                    int done = Interlocked.Increment(ref processed);
                    if (done % 16 == 0 || done == wallpapers.Length) progress?.Report(done);
                }
                return state;
            },
            state => ReleaseCom(state.Factory));

        if (resolvedCachePath is not null && Volatile.Read(ref cacheDirty) != 0 && !cancellation.IsCancellationRequested)
        {
            foreach (var kv in updatedEntries)
                loadedCache[kv.Key] = kv.Value;
            SaveCacheAtomic(resolvedCachePath, loadedCache);
        }

        // 2. Parallel O(N^2) pairwise matching with deterministic edge merge + Union-Find clustering
        int matchWorkers = Math.Clamp(Environment.ProcessorCount, 2, 12);
        var matchOptions = new ParallelOptions { MaxDegreeOfParallelism = matchWorkers, CancellationToken = cancellation };
        var matchedEdges = new List<(int A, int B, SimilarMatchKind Kind)>();
        object edgeLock = new();

        if (wallpapers.Length >= 2)
        {
            Parallel.ForEach(
                Partitioner.Create(0, wallpapers.Length, Math.Max(1, wallpapers.Length / (matchWorkers * 8))),
                matchOptions,
                () => new List<(int A, int B, SimilarMatchKind Kind)>(),
                (range, _, localEdges) =>
                {
                    for (int i = range.Item1; i < range.Item2; i++)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (signatures[i] is not { } reference) continue;
                        for (int j = i + 1; j < wallpapers.Length; j++)
                        {
                            if (signatures[j] is not { } candidate) continue;
                            if (ignoredPairs is { Count: > 0 }
                                && ignoredPairs.Contains(SimilarIgnoreStore.MakePairKey(refs[i], refs[j])))
                                continue;
                            var kind = SimilarWallpaperMatcher.ClassifyMatch(reference, candidate);
                            if (kind != SimilarMatchKind.None)
                                localEdges.Add((i, j, kind));
                        }
                    }
                    return localEdges;
                },
                localEdges =>
                {
                    if (localEdges.Count == 0) return;
                    lock (edgeLock) matchedEdges.AddRange(localEdges);
                });
        }

        matchedEdges.Sort(static (x, y) =>
        {
            int cmp = x.A.CompareTo(y.A);
            return cmp != 0 ? cmp : x.B.CompareTo(y.B);
        });

        var parent = Enumerable.Range(0, wallpapers.Length).ToArray();
        var hasFullFrame = new bool[wallpapers.Length];
        var hasCropped = new bool[wallpapers.Length];
        int Find(int x)
        {
            while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; }
            return x;
        }
        void Union(int a, int b, SimilarMatchKind kind)
        {
            int ra = Find(a), rb = Find(b);
            int target = Math.Min(ra, rb);
            if (ra != rb)
            {
                int other = Math.Max(ra, rb);
                parent[other] = target;
                hasFullFrame[target] |= hasFullFrame[other];
                hasCropped[target] |= hasCropped[other];
            }
            if (kind == SimilarMatchKind.FullFrame) hasFullFrame[target] = true;
            else if (kind == SimilarMatchKind.CroppedOrFramed) hasCropped[target] = true;
        }

        foreach (var (a, b, kind) in matchedEdges)
            Union(a, b, kind);

        var buckets = new Dictionary<int, List<int>>();
        for (int i = 0; i < wallpapers.Length; i++)
        {
            if (signatures[i] is null) continue;
            int root = Find(i);
            if (!buckets.TryGetValue(root, out var list)) buckets[root] = list = [];
            list.Add(i);
        }

        var groups = new List<SimilarWallpaperGroup>();
        foreach (var (root, members) in buckets)
        {
            if (members.Count < 2) continue;
            cancellation.ThrowIfCancellationRequested();
            var summary = hasFullFrame[root] && hasCropped[root]
                ? SimilarGroupMatchSummary.Mixed
                : hasCropped[root]
                    ? SimilarGroupMatchSummary.CroppedOrFramed
                    : SimilarGroupMatchSummary.FullFrame;
            groups.Add(new SimilarWallpaperGroup(
                members.Select(index => new SimilarWallpaper(
                    wallpapers[index],
                    FolderSize(wallpapers[index], cancellation),
                    widths[index],
                    heights[index])).ToArray(),
                summary));
        }

        return new SimilarWallpaperScan(
            signatures.Count(signature => signature is not null),
            wallpapers.Length,
            groups.ToArray(),
            ignoredPairs?.Count ?? 0);
    }, cancellation);

    private static (WallpaperVisualSignature? Signature, int Width, int Height) ReadOrCacheSignature(
        string? path,
        IWICImagingFactory? factory,
        byte[] scratchBuffer,
        Dictionary<string, CachedPreviewSample> loadedCache,
        ConcurrentDictionary<string, CachedPreviewSample> updatedEntries,
        ref int cacheDirty,
        CancellationToken cancellation)
    {
        if (string.IsNullOrEmpty(path)) return (null, 0, 0);

        long fileLength;
        long lastWriteTicks;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0) return (null, 0, 0);
            fileLength = info.Length;
            lastWriteTicks = info.LastWriteTimeUtc.Ticks;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, 0, 0);
        }

        if (loadedCache.TryGetValue(path, out var hit)
            && hit.FileLength == fileLength
            && hit.LastWriteUtcTicks == lastWriteTicks)
        {
            if (hit.Bgra32 is not { Length: SamplePixelBytes } cachedBgra || hit.Width <= 0 || hit.Height <= 0)
                return (null, hit.Width, hit.Height);
            var cachedSig = SimilarWallpaperMatcher.CreateSignature(
                cachedBgra,
                SimilarWallpaperMatcher.SampleSize,
                SimilarWallpaperMatcher.SampleSize,
                hit.Width / (double)hit.Height);
            return (cachedSig, hit.Width, hit.Height);
        }

        if (factory is null) return (null, 0, 0);

        if (TryDecodePreviewWic(factory, path, scratchBuffer, cancellation, out var sig, out int width, out int height))
        {
            byte[]? persisted = null;
            if (sig is not null)
            {
                persisted = new byte[SamplePixelBytes];
                Buffer.BlockCopy(scratchBuffer, 0, persisted, 0, SamplePixelBytes);
            }
            updatedEntries[path] = new CachedPreviewSample(path, fileLength, lastWriteTicks, width, height, persisted);
            Interlocked.Exchange(ref cacheDirty, 1);
            return (sig, width, height);
        }

        return (null, 0, 0);
    }

    private static bool TryDecodePreviewWic(
        IWICImagingFactory factory,
        string path,
        byte[] pixelBuffer,
        CancellationToken cancellation,
        out WallpaperVisualSignature? signature,
        out int width,
        out int height)
    {
        signature = null;
        width = 0;
        height = 0;

        IWICBitmapDecoder? decoder = null;
        try
        {
            const uint genericRead = 0x80000000u;
            const uint decodeMetadataCacheOnDemand = 0u;
            if (factory.CreateDecoderFromFilename(path, IntPtr.Zero, genericRead, decodeMetadataCacheOnDemand, out decoder) != 0
                || decoder is null)
                return false;

            if (decoder.GetFrameCount(out uint count) != 0 || count == 0)
                return false;

            uint[] frames = count > 1 ? [0, 1, count / 8, count / 4, count / 2, count - 1] : [0];
            uint containerW = 0, containerH = 0;
            uint prevIndex = uint.MaxValue;

            foreach (uint frameIndex in frames)
            {
                if (frameIndex == prevIndex || frameIndex >= count) continue;
                prevIndex = frameIndex;
                cancellation.ThrowIfCancellationRequested();

                if (!TryDecodeFrameToBuffer(factory, decoder, frameIndex, pixelBuffer, ref containerW, ref containerH, out int fw, out int fh))
                    continue;

                if (width == 0) { width = fw; height = fh; }
                var candidateSig = SimilarWallpaperMatcher.CreateSignature(
                    pixelBuffer,
                    SimilarWallpaperMatcher.SampleSize,
                    SimilarWallpaperMatcher.SampleSize,
                    fw / (double)fh);
                if (candidateSig is not null)
                {
                    signature = candidateSig;
                    width = (int)containerW;
                    height = (int)containerH;
                    return true;
                }
            }

            return containerW > 0 && containerH > 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException
            or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not compare wallpaper preview: {error.Message}");
            return false;
        }
        finally
        {
            ReleaseCom(decoder);
        }
    }

    private static bool TryDecodeFrameToBuffer(
        IWICImagingFactory factory,
        IWICBitmapDecoder decoder,
        uint frameIndex,
        byte[] pixelBuffer,
        ref uint containerW,
        ref uint containerH,
        out int frameWidth,
        out int frameHeight)
    {
        frameWidth = 0;
        frameHeight = 0;
        IWICBitmapFrameDecode? frame = null;
        IWICBitmapScaler? scaler = null;
        IWICFormatConverter? converter = null;
        IWICFormatConverter? preConverter = null;

        try
        {
            if (decoder.GetFrame(frameIndex, out frame) != 0 || frame is null) return false;
            if (frame.GetSize(out uint fw, out uint fh) != 0 || fw == 0 || fh == 0) return false;
            if (frameIndex == 0) { containerW = fw; containerH = fh; }
            else if (containerW > 0 && (fw != containerW || fh != containerH)) return false;

            const uint sampleDim = SimilarWallpaperMatcher.SampleSize;
            const uint interpFant = 3u;
            Guid dstFmt = WicNative.GuidWicPixelFormat32bppBgra;
            IWICBitmapSource? finalSource = null;

            // Prefer scaler-first so WIC JPEG decoder uses fast DCT downscaling; fall back to convert-then-scale for indexed GIF/PNG.
            if (factory.CreateBitmapScaler(out scaler) == 0 && scaler is not null
                && scaler.Initialize(frame, sampleDim, sampleDim, interpFant) == 0
                && factory.CreateFormatConverter(out converter) == 0 && converter is not null
                && converter.Initialize(scaler, in dstFmt, 0, IntPtr.Zero, 0.0, 0) == 0)
            {
                finalSource = converter;
            }
            else
            {
                ReleaseCom(converter); converter = null;
                ReleaseCom(scaler); scaler = null;
                if (factory.CreateFormatConverter(out preConverter) == 0 && preConverter is not null
                    && preConverter.Initialize(frame, in dstFmt, 0, IntPtr.Zero, 0.0, 0) == 0
                    && factory.CreateBitmapScaler(out scaler) == 0 && scaler is not null
                    && scaler.Initialize(preConverter, sampleDim, sampleDim, interpFant) == 0)
                {
                    finalSource = scaler;
                }
            }

            if (finalSource is null) return false;

            const uint stride = sampleDim * 4;
            var pin = GCHandle.Alloc(pixelBuffer, GCHandleType.Pinned);
            try
            {
                if (finalSource.CopyPixels(IntPtr.Zero, stride, (uint)pixelBuffer.Length, pin.AddrOfPinnedObject()) != 0)
                    return false;
            }
            finally
            {
                pin.Free();
            }

            frameWidth = (int)fw;
            frameHeight = (int)fh;
            return true;
        }
        finally
        {
            ReleaseCom(converter);
            ReleaseCom(scaler);
            ReleaseCom(preConverter);
            ReleaseCom(frame);
        }
    }

    private static Dictionary<string, CachedPreviewSample> LoadCache(string cachePath)
    {
        var map = new Dictionary<string, CachedPreviewSample>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(cachePath)) return map;
        try
        {
            using var fs = new FileStream(cachePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);
            byte[] magic = br.ReadBytes(CacheMagic.Length);
            if (magic.Length != CacheMagic.Length || !magic.AsSpan().SequenceEqual(CacheMagic)) return map;
            int version = br.ReadInt32();
            if (version != CacheFormatVersion) return map;
            int count = br.ReadInt32();
            if (count < 0 || count > MaxCacheEntries) return map;

            for (int i = 0; i < count; i++)
            {
                string path = br.ReadString();
                long fileLength = br.ReadInt64();
                long lastWriteTicks = br.ReadInt64();
                int width = br.ReadInt32();
                int height = br.ReadInt32();
                byte hasPixels = br.ReadByte();
                byte[]? pixels = null;
                if (hasPixels == 1)
                {
                    pixels = br.ReadBytes(SamplePixelBytes);
                    if (pixels.Length != SamplePixelBytes) return new Dictionary<string, CachedPreviewSample>(StringComparer.OrdinalIgnoreCase);
                }
                else if (hasPixels != 0)
                {
                    return new Dictionary<string, CachedPreviewSample>(StringComparer.OrdinalIgnoreCase);
                }
                map[path] = new CachedPreviewSample(path, fileLength, lastWriteTicks, width, height, pixels);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException or FormatException or ArgumentException)
        {
            map.Clear();
        }
        return map;
    }

    private static void SaveCacheAtomic(string cachePath, Dictionary<string, CachedPreviewSample> map)
    {
        string? dir = Path.GetDirectoryName(cachePath);
        if (string.IsNullOrEmpty(dir)) return;
        string tempPath = $"{cachePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(dir);
            var entries = map.Values.Take(MaxCacheEntries).ToArray();
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 65536))
            using (var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: false))
            {
                bw.Write(CacheMagic);
                bw.Write(CacheFormatVersion);
                bw.Write(entries.Length);
                foreach (var entry in entries)
                {
                    bw.Write(entry.Path);
                    bw.Write(entry.FileLength);
                    bw.Write(entry.LastWriteUtcTicks);
                    bw.Write(entry.Width);
                    bw.Write(entry.Height);
                    if (entry.Bgra32 is { Length: SamplePixelBytes } pixels)
                    {
                        bw.Write((byte)1);
                        bw.Write(pixels);
                    }
                    else
                    {
                        bw.Write((byte)0);
                    }
                }
            }
            File.Move(tempPath, cachePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    private static long? FolderSize(WallpaperInfo wallpaper, CancellationToken cancellation)
    {
        if (wallpaper.CachedDiskBytes > 0) return wallpaper.CachedDiskBytes;
        if (wallpaper.ProjectJsonPath is not { } path || Path.GetDirectoryName(path) is not { } directory || !Directory.Exists(directory))
            return null;
        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = System.IO.FileAttributes.ReparsePoint
            };
            var entries = new FileSystemEnumerable<long>(
                directory,
                (ref FileSystemEntry entry) => entry.Length,
                options)
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory
            };
            long size = 0;
            int seen = 0;
            foreach (long len in entries)
            {
                if ((++seen & 0xFF) == 0)
                    cancellation.ThrowIfCancellationRequested();
                if (len > 0) size += len;
            }
            return size;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static IWICImagingFactory? CreateWicFactory()
    {
        try
        {
            if (Type.GetTypeFromCLSID(WicNative.ClsidWicImagingFactory) is not { } factoryType) return null;
            return Activator.CreateInstance(factoryType) as IWICImagingFactory;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            return null;
        }
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
            Marshal.ReleaseComObject(obj);
    }

    private static class WicNative
    {
        public static readonly Guid ClsidWicImagingFactory = new("cacaf262-9370-4615-a13b-9f5539da4c0a");
        public static readonly Guid GuidWicPixelFormat32bppBgra = new("6fddc324-4e03-4bfe-b185-3d77768dc90f");
    }

    [ComImport, Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICImagingFactory
    {
        [PreserveSig] int CreateDecoderFromFilename([MarshalAs(UnmanagedType.LPWStr)] string f, IntPtr v, uint a, uint m, out IWICBitmapDecoder d);
        [PreserveSig] int CreateDecoderFromStream(IntPtr s, IntPtr v, uint m, out IntPtr d);
        [PreserveSig] int CreateDecoderFromFileHandle(IntPtr h, IntPtr v, uint m, out IntPtr d);
        [PreserveSig] int CreateComponentInfo(in Guid c, out IntPtr i);
        [PreserveSig] int CreateDecoder(in Guid g, IntPtr v, out IntPtr d);
        [PreserveSig] int CreateEncoder(in Guid g, IntPtr v, out IntPtr e);
        [PreserveSig] int CreatePalette(out IntPtr p);
        [PreserveSig] int CreateFormatConverter(out IWICFormatConverter c);
        [PreserveSig] int CreateBitmapScaler(out IWICBitmapScaler s);
        [PreserveSig] int CreateBitmapClipper(out IntPtr c);
        [PreserveSig] int CreateBitmapFlipRotator(out IntPtr r);
        [PreserveSig] int CreateStream(out IntPtr s);
    }

    [ComImport, Guid("9edde9e7-8dee-47ea-99df-e6faf2ed44bf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapDecoder
    {
        [PreserveSig] int QueryCapability(IntPtr s, out uint c);
        [PreserveSig] int Initialize(IntPtr s, uint o);
        [PreserveSig] int GetContainerFormat(out Guid g);
        [PreserveSig] int GetDecoderInfo(out IntPtr i);
        [PreserveSig] int CopyPalette(IntPtr p);
        [PreserveSig] int GetMetadataQueryReader(out IntPtr r);
        [PreserveSig] int GetPreview(out IntPtr s);
        [PreserveSig] int GetColorContexts(uint c, IntPtr cc, out uint a);
        [PreserveSig] int GetThumbnail(out IntPtr t);
        [PreserveSig] int GetFrameCount(out uint count);
        [PreserveSig] int GetFrame(uint index, out IWICBitmapFrameDecode frame);
    }

    [ComImport, Guid("00000120-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapSource
    {
        [PreserveSig] int GetSize(out uint w, out uint h);
        [PreserveSig] int GetPixelFormat(out Guid f);
        [PreserveSig] int GetResolution(out double dx, out double dy);
        [PreserveSig] int CopyPalette(IntPtr p);
        [PreserveSig] int CopyPixels(IntPtr prc, uint cbStride, uint cbBufferSize, IntPtr pbBuffer);
    }

    [ComImport, Guid("3b16811b-6a43-4ec9-a813-3d930c13b940"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapFrameDecode : IWICBitmapSource
    {
        [PreserveSig] new int GetSize(out uint w, out uint h);
        [PreserveSig] new int GetPixelFormat(out Guid f);
        [PreserveSig] new int GetResolution(out double dx, out double dy);
        [PreserveSig] new int CopyPalette(IntPtr p);
        [PreserveSig] new int CopyPixels(IntPtr prc, uint cbStride, uint cbBufferSize, IntPtr pbBuffer);
        [PreserveSig] int GetMetadataQueryReader(out IntPtr r);
    }

    [ComImport, Guid("00000301-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICFormatConverter : IWICBitmapSource
    {
        [PreserveSig] new int GetSize(out uint w, out uint h);
        [PreserveSig] new int GetPixelFormat(out Guid f);
        [PreserveSig] new int GetResolution(out double dx, out double dy);
        [PreserveSig] new int CopyPalette(IntPtr p);
        [PreserveSig] new int CopyPixels(IntPtr prc, uint cbStride, uint cbBufferSize, IntPtr pbBuffer);
        [PreserveSig] int Initialize([MarshalAs(UnmanagedType.Interface)] IWICBitmapSource s, in Guid dst, uint d, IntPtr p, double a, uint pt);
    }

    [ComImport, Guid("00000302-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapScaler : IWICBitmapSource
    {
        [PreserveSig] new int GetSize(out uint w, out uint h);
        [PreserveSig] new int GetPixelFormat(out Guid f);
        [PreserveSig] new int GetResolution(out double dx, out double dy);
        [PreserveSig] new int CopyPalette(IntPtr p);
        [PreserveSig] new int CopyPixels(IntPtr prc, uint cbStride, uint cbBufferSize, IntPtr pbBuffer);
        [PreserveSig] int Initialize([MarshalAs(UnmanagedType.Interface)] IWICBitmapSource s, uint w, uint h, uint m);
    }
}
