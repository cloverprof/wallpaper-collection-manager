using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Media.Editing;
using Windows.Storage;
using Windows.Storage.Streams;

namespace WallArchivist.Services;

internal readonly record struct ReadabilitySampleBuffer(int Width, int Height, byte[] Bgra);

internal sealed record ThemeArtworkRestoreInfo(
    string Id,
    string Tint,
    double Aspect,
    string? SourcePath,
    string? CacheWallpaperKey,
    ThemePalette? Palette,
    ThemeFraming? Framing,
    int SourceWidth,
    int SourceHeight,
    string? VideoSourcePath,
    int VideoFramePercent);

// Frame selection is shared with catalog previews. Keep just a single static, metadata-free
// frame locally so a change of subscription, path or playback settings cannot change the skin.
internal sealed record ThemeArtwork(
    string Id,
    string Tint,
    double Aspect,
    BitmapImage Image,
    byte[]? Png,
    bool FromEngine = false,
    string? SourcePath = null,
    ThemePalette? Palette = null,
    ThemeFraming? Framing = null,
    int SourceWidth = 0,
    int SourceHeight = 0)
{
    internal const uint MaxDisplayWidth = 1920;
    private const uint MaxDisplayHeight = 1080;
    private const int SampleWidth = 128;
    private const int SampleHeight = 72;
    private const int FaceAnalysisMaxEdge = 640;
    private static readonly int[] RetryDelaysMs = [90, 160, 260, 420, 650];

    // Stored strictly in a private non-record field so TakeRailBytes() releases the ONLY reference
    // to the transient encoded JPEG/PNG buffer (zero retained LOH memory after GPU upload).
    private byte[]? _transientRailBytes;
    private volatile string? _cachedSourcePath;
    private volatile string? _cacheWallpaperKey;
    private string? _videoSourcePath;
    private int _videoFramePercent = 15;

    internal ReadabilitySampleBuffer? ReadabilitySample { get; private set; }
    internal string? EffectiveSourcePath => _cachedSourcePath ?? SourcePath;
    internal bool HasVideoSource => !string.IsNullOrWhiteSpace(_videoSourcePath);

    internal byte[]? TakeRailBytes() => Interlocked.Exchange(ref _transientRailBytes, null);
    internal void ClearRailBytes() => Interlocked.Exchange(ref _transientRailBytes, null);

    internal ThemeArtworkRestoreInfo? CaptureRestoreInfo()
    {
        string? resolvedPath = EffectiveSourcePath ?? ResolveCachedImagePath();
        if (string.IsNullOrWhiteSpace(resolvedPath) && string.IsNullOrWhiteSpace(_videoSourcePath))
            return null;
        return new ThemeArtworkRestoreInfo(
            Id, Tint, Aspect, resolvedPath, _cacheWallpaperKey, Palette, Framing,
            SourceWidth, SourceHeight, _videoSourcePath, _videoFramePercent);
    }

    internal static ThemeArtwork? TryRehydrateSync(ThemeArtworkRestoreInfo info)
    {
        string? resolvedPath = null;
        if (!string.IsNullOrWhiteSpace(info.SourcePath) && File.Exists(info.SourcePath))
        {
            resolvedPath = info.SourcePath;
        }
        else if (!string.IsNullOrWhiteSpace(info.CacheWallpaperKey)
            && App.Current.Services.GetService(typeof(WallpaperThemeCacheStore)) is WallpaperThemeCacheStore store
            && store.TryGetEntry(info.CacheWallpaperKey, out var entry))
        {
            string? cached = store.ResolveImagePath(entry);
            if (!string.IsNullOrWhiteSpace(cached) && File.Exists(cached))
                resolvedPath = cached;
        }

        if (string.IsNullOrWhiteSpace(resolvedPath))
            return null;

        try
        {
            var image = new BitmapImage
            {
                AutoPlay = false,
                DecodePixelWidth = (int)MaxDisplayWidth,
                DecodePixelType = DecodePixelType.Physical,
                CreateOptions = BitmapCreateOptions.IgnoreImageCache,
                UriSource = new Uri(resolvedPath)
            };
            var restored = new ThemeArtwork(
                info.Id, info.Tint, info.Aspect, image, null,
                FromEngine: false, SourcePath: resolvedPath, Palette: info.Palette, Framing: info.Framing,
                SourceWidth: info.SourceWidth, SourceHeight: info.SourceHeight);
            if (!string.IsNullOrWhiteSpace(info.CacheWallpaperKey))
                restored.SetCacheWallpaperKey(info.CacheWallpaperKey);
            if (!string.IsNullOrWhiteSpace(info.VideoSourcePath))
                restored.WithVideoSource(info.VideoSourcePath, info.VideoFramePercent);
            return restored;
        }
        catch (Exception ex) when (ex is UriFormatException or IOException or UnauthorizedAccessException or COMException)
        {
            System.Diagnostics.Debug.WriteLine($"ThemeArtwork sync rehydrate skipped: {ex.Message}");
            return null;
        }
    }

    internal static async Task<IRandomAccessStream> OpenNativeReadStreamAsync(string fullPath, CancellationToken cancellationToken = default)
    {
        string resolved = Path.GetFullPath(fullPath);
        var file = await StorageFile.GetFileFromPathAsync(resolved).AsTask(cancellationToken).ConfigureAwait(false);
        return await file.OpenAsync(FileAccessMode.Read, StorageOpenOptions.AllowReadersAndWriters)
            .AsTask(cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<IRandomAccessStream> OpenNativeWriteStreamAsync(string fullPath, CancellationToken cancellationToken = default)
    {
        var (dir, fileName) = NativeImageStreamGuard.ResolveWriteTarget(fullPath);
        Directory.CreateDirectory(dir);
        var folder = await StorageFolder.GetFolderFromPathAsync(dir).AsTask(cancellationToken).ConfigureAwait(false);
        var file = await folder.CreateFileAsync(fileName, CreationCollisionOption.ReplaceExisting)
            .AsTask(cancellationToken).ConfigureAwait(false);
        return await file.OpenAsync(FileAccessMode.ReadWrite).AsTask(cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<InMemoryRandomAccessStream> ToNativeMemoryStreamAsync(byte[] bytes)
    {
        var stream = new InMemoryRandomAccessStream();
        try
        {
            using var writer = new DataWriter(stream.GetOutputStreamAt(0));
            writer.WriteBytes(bytes);
            await writer.StoreAsync().AsTask().ConfigureAwait(false);
            await writer.FlushAsync().AsTask().ConfigureAwait(false);
            writer.DetachStream();
            stream.Seek(0);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal static async Task<ThemeArtwork?> TryRehydrateVideoAsync(ThemeArtworkRestoreInfo info)
    {
        if (string.IsNullOrWhiteSpace(info.VideoSourcePath) || !File.Exists(info.VideoSourcePath))
            return null;
        try
        {
            var bytes = await ExtractVideoThumbnailBytesAsync(info.VideoSourcePath, info.VideoFramePercent);
            using var imageStream = await ToNativeMemoryStreamAsync(bytes);
            var image = new BitmapImage
            {
                AutoPlay = false,
                DecodePixelWidth = (int)MaxDisplayWidth,
                DecodePixelType = DecodePixelType.Physical
            };
            await image.SetSourceAsync(imageStream);
            var restored = new ThemeArtwork(
                info.Id, info.Tint, info.Aspect, image, null,
                FromEngine: false, SourcePath: null, Palette: info.Palette, Framing: info.Framing,
                SourceWidth: info.SourceWidth, SourceHeight: info.SourceHeight)
                .WithTransientRailBytes(bytes)
                .WithVideoSource(info.VideoSourcePath, info.VideoFramePercent);
            if (!string.IsNullOrWhiteSpace(info.CacheWallpaperKey))
                restored.SetCacheWallpaperKey(info.CacheWallpaperKey);
            return restored;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"ThemeArtwork video rehydrate skipped: {ex.Message}");
            return null;
        }
    }

    internal void AttachCachedSourcePath(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
            _cachedSourcePath = path;
    }

    internal void SetCacheWallpaperKey(string? wallpaperKey)
    {
        if (!string.IsNullOrWhiteSpace(wallpaperKey))
            _cacheWallpaperKey = wallpaperKey;
    }

    internal string? ResolveCachedImagePath()
    {
        string? cached = _cachedSourcePath;
        if (!string.IsNullOrWhiteSpace(cached) && File.Exists(cached))
            return cached;

        string? key = _cacheWallpaperKey;
        if (!string.IsNullOrWhiteSpace(key)
            && App.Current.Services.GetService(typeof(WallpaperThemeCacheStore)) is WallpaperThemeCacheStore store
            && store.TryGetEntry(key, out var entry))
        {
            string? resolved = store.ResolveImagePath(entry);
            if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
            {
                _cachedSourcePath = resolved;
                return resolved;
            }
        }
        return null;
    }

    internal async Task<byte[]?> ExtractVideoFrameBytesAsync()
    {
        string? videoPath = _videoSourcePath;
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
            return null;
        return await ExtractVideoThumbnailBytesAsync(videoPath, _videoFramePercent);
    }

    private ThemeArtwork WithTransientRailBytes(byte[]? bytes)
    {
        _transientRailBytes = bytes;
        return this;
    }

    private ThemeArtwork WithVideoSource(string videoPath, int percent)
    {
        _videoSourcePath = videoPath;
        _videoFramePercent = percent;
        return this;
    }

    private ThemeArtwork WithReadabilitySample(ReadabilitySampleBuffer sample)
    {
        ReadabilitySample = sample;
        return this;
    }

    internal static async Task<ThemeArtwork> ImportAsync(string path, bool smartFaceFraming = true)
    {
        string fullPath = Path.GetFullPath(path);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                byte[] bytes = await ReadFileBytesOnceAsync(fullPath);
                using var input = await ToNativeMemoryStreamAsync(bytes);
                return await DecodeAsync(input, smartFaceFraming);
            }
            catch (Exception ex) when (attempt < 2 &&
                (ex is IOException or UnauthorizedAccessException or COMException or InvalidDataException))
            {
                await Task.Delay(RetryDelaysMs[attempt]);
            }
        }
    }

    // Automatic WE desktop-follow stays in memory only unless explicitly saved in Appearance.
    // Reads the file atomically once (single retry loop against WE mid-write locks), computes
    // perceptual palette & face-aware/saliency framing, and decodes directly to a display-capped BitmapImage.
    internal static async Task<ThemeArtwork> ImportTransientAsync(string path, int monitorCount = 1, bool smartFaceFraming = true)
    {
        string fullPath = Path.GetFullPath(path);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                byte[] bytes = await ReadFileBytesOnceAsync(fullPath);
                return await DecodeTransientFromBytesAsync(bytes, fullPath, monitorCount, smartFaceFraming);
            }
            catch (Exception ex) when (attempt < RetryDelaysMs.Length &&
                (ex is IOException or UnauthorizedAccessException or COMException or InvalidDataException))
            {
                await Task.Delay(RetryDelaysMs[attempt]);
            }
        }
    }

    // Fast cache-hit loader: streams directly from disk into WIC/BitmapImage with ZERO managed LOH
    // byte[] copy and skips BitmapDecoder pixel sampling & ThemeVisualAnalyzer completely.
    // RailBackdrop streams separately from SourcePath via a native WinRT stream (disposed on LoadCompleted).
    internal static async Task<ThemeArtwork> ImportFromCachedMetadataAsync(
        string imagePath,
        ThemePalette palette,
        ThemeFraming framing,
        double aspect,
        int sourceWidth = 0,
        int sourceHeight = 0)
    {
        string fullPath = Path.GetFullPath(imagePath);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var imageStream = await OpenNativeReadStreamAsync(fullPath);
                if (imageStream.Size == 0 || imageStream.Size > 64 * 1024 * 1024)
                    throw new InvalidDataException($"Image file length out of range: {imageStream.Size}");
                var image = new BitmapImage
                {
                    AutoPlay = false,
                    DecodePixelWidth = (int)MaxDisplayWidth,
                    DecodePixelType = DecodePixelType.Physical
                };
                await image.SetSourceAsync(imageStream);
                int w = sourceWidth > 0 ? sourceWidth : image.PixelWidth;
                int h = sourceHeight > 0 ? sourceHeight : image.PixelHeight;
                double resolvedAspect = double.IsFinite(aspect) && aspect > 0
                    ? aspect
                    : (h > 0 ? (double)w / h : 16d / 9);
                return new ThemeArtwork(Guid.NewGuid().ToString("N"), palette.TintHex, resolvedAspect, image, null,
                    FromEngine: false, SourcePath: fullPath, Palette: palette, Framing: framing,
                    SourceWidth: w, SourceHeight: h);
            }
            catch (Exception ex) when (attempt < 2 &&
                (ex is IOException or UnauthorizedAccessException or COMException or InvalidDataException))
            {
                await Task.Delay(RetryDelaysMs[attempt]);
            }
        }
    }

    // Fast direct video frame extraction for video wallpapers so desktop-follow does not wait
    // for Wallpaper Engine's lazy override JPEG flush.
    internal static async Task<(ThemeArtwork Artwork, byte[] EncodedFrameBytes)> ImportVideoFrameWithBytesAsync(
        string videoPath, int percent = 15, bool smartFaceFraming = true)
    {
        string fullPath = Path.GetFullPath(videoPath);
        var bytes = await ExtractVideoThumbnailBytesAsync(fullPath, percent);
        var artwork = await DecodeTransientFromBytesAsync(bytes, sourcePath: null, monitorCount: 1, smartFaceFraming: smartFaceFraming);
        artwork.WithVideoSource(fullPath, percent);
        return (artwork, bytes);
    }

    private static async Task<byte[]> ExtractVideoThumbnailBytesAsync(string fullPath, int percent)
    {
        var file = await StorageFile.GetFileFromPathAsync(fullPath);
        var clip = await MediaClip.CreateFromFileAsync(file);
        var props = clip.GetVideoEncodingProperties();
        var movie = new MediaComposition();
        movie.Clips.Add(clip);
        var at = TimeSpan.FromTicks((long)(clip.OriginalDuration.Ticks * (Math.Clamp(percent, 0, 95) / 100d)));
        double scale = Math.Min(1d, Math.Min((double)MaxDisplayWidth / Math.Max(1u, props.Width), (double)MaxDisplayHeight / Math.Max(1u, props.Height)));
        int width = Math.Max(1, (int)Math.Round(props.Width * scale));
        int height = Math.Max(1, (int)Math.Round(props.Height * scale));
        using var thumbStream = await movie.GetThumbnailAsync(at, width, height, VideoFramePrecision.NearestFrame);
        using var reader = new DataReader(thumbStream.GetInputStreamAt(0));
        uint size = checked((uint)thumbStream.Size);
        if (size == 0) throw new InvalidDataException();
        var bytes = new byte[size];
        await reader.LoadAsync(size);
        reader.ReadBytes(bytes);
        return bytes;
    }

    internal static async Task<ThemeArtwork> ImportVideoFrameTransientAsync(string videoPath, int percent = 15, bool smartFaceFraming = true) =>
        (await ImportVideoFrameWithBytesAsync(videoPath, percent, smartFaceFraming)).Artwork;

    // Decodes a pre-extracted BGRA frame (e.g. primary texture from scene.pkg) directly into a
    // display-capped BitmapImage + compact JPEG bytes for RailBackdrop and Layer B cache,
    // dropping the raw BGRA buffer immediately so zero LOH pixel arrays are retained.
    internal static async Task<(ThemeArtwork Artwork, byte[] EncodedJpegBytes)> ImportTransientBgraAsync(
        BgraFrame frame,
        int monitorCount = 1,
        bool smartFaceFraming = true)
    {
        if (frame.Width <= 0 || frame.Height <= 0 || frame.Pixels.Length < checked(frame.Width * frame.Height * 4))
            throw new InvalidDataException("Scene BGRA frame dimensions are invalid.");

        int w = frame.Width;
        int h = frame.Height;
        double aspect = (double)w / h;
        var (analysis, readability) = await Task.Run(() =>
            (AnalyzeFullFrame(frame.Pixels, w, h, smartFaceFraming, monitorCount),
             BuildReadabilitySample(frame.Pixels, w, h)));

        var props = new BitmapPropertySet
        {
            ["ImageQuality"] = new BitmapTypedValue(WallpaperThemeCacheStore.CacheJpegQuality, Windows.Foundation.PropertyType.Single)
        };
        using var jpegStream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, jpegStream, props);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)w, (uint)h, 96, 96, frame.Pixels);
        await encoder.FlushAsync();

        uint size = checked((uint)jpegStream.Size);
        if (size == 0) throw new InvalidDataException("Encoded scene JPEG was empty.");
        var jpegBytes = new byte[size];
        using (var reader = new DataReader(jpegStream.GetInputStreamAt(0)))
        {
            await reader.LoadAsync(size);
            reader.ReadBytes(jpegBytes);
        }

        jpegStream.Seek(0);
        var image = new BitmapImage
        {
            AutoPlay = false,
            DecodePixelWidth = (int)Math.Min(MaxDisplayWidth, (uint)w),
            DecodePixelType = DecodePixelType.Physical
        };
        await image.SetSourceAsync(jpegStream);

        var artwork = new ThemeArtwork(Guid.NewGuid().ToString("N"), analysis.Palette.TintHex, aspect, image, null,
            FromEngine: false, SourcePath: null, Palette: analysis.Palette, Framing: analysis.Framing,
            SourceWidth: w, SourceHeight: h)
            .WithTransientRailBytes(jpegBytes)
            .WithReadabilitySample(readability);
        return (artwork, jpegBytes);
    }

    internal static ThemePalette ReadPaletteFromBgra(BgraFrame frame, int monitorCount = 1)
    {
        if (frame.Width <= 0 || frame.Height <= 0 || frame.Pixels.Length < checked(frame.Width * frame.Height * 4))
            throw new InvalidDataException("Scene BGRA frame dimensions are invalid.");
        var sample = BuildReadabilitySample(frame.Pixels, frame.Width, frame.Height);
        return ThemeVisualAnalyzer.AnalyzePaletteOnly(sample.Bgra, sample.Width, sample.Height,
            (double)frame.Width / Math.Max(1, frame.Height), monitorCount);
    }

    /// <summary>
    /// Encodes an uncropped full frame (preserving original aspect ratio, capped at 2560x1440,
    /// JPEG quality 88) directly to a staging file on disk without retaining a managed LOH JPEG buffer.
    /// </summary>
    internal static async Task<(int Width, int Height)> EncodeCacheJpegFromFileAsync(string sourceImagePath, string tempOutputPath)
    {
        byte[] bytes = await ReadFileBytesOnceAsync(Path.GetFullPath(sourceImagePath)).ConfigureAwait(false);
        return await EncodeCacheJpegFromBytesAsync(bytes, tempOutputPath).ConfigureAwait(false);
    }

    internal static async Task<(int Width, int Height)> EncodeCacheJpegFromBytesAsync(byte[] sourceBytes, string tempOutputPath)
    {
        using var input = await ToNativeMemoryStreamAsync(sourceBytes).ConfigureAwait(false);
        var decoder = await BitmapDecoder.CreateAsync(input);
        var (frame, _) = await SelectBestFrameAsync(decoder);
        uint ow = frame.OrientedPixelWidth, oh = frame.OrientedPixelHeight;
        if (ow == 0 || oh == 0) throw new InvalidDataException();

        double scale = Math.Min(1d, Math.Min((double)WallpaperThemeCacheStore.CacheMaxWidth / ow,
            (double)WallpaperThemeCacheStore.CacheMaxHeight / oh));
        uint scaledW = Math.Max(1u, (uint)Math.Round(frame.PixelWidth * scale));
        uint scaledH = Math.Max(1u, (uint)Math.Round(frame.PixelHeight * scale));
        var pixelData = await frame.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
            new BitmapTransform { ScaledWidth = scaledW, ScaledHeight = scaledH, InterpolationMode = BitmapInterpolationMode.Fant },
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        uint outW = frame.OrientedPixelWidth != frame.PixelWidth ? scaledH : scaledW;
        uint outH = frame.OrientedPixelWidth != frame.PixelWidth ? scaledW : scaledH;

        var props = new BitmapPropertySet
        {
            ["ImageQuality"] = new BitmapTypedValue(WallpaperThemeCacheStore.CacheJpegQuality, Windows.Foundation.PropertyType.Single)
        };
        using var output = await OpenNativeWriteStreamAsync(tempOutputPath).ConfigureAwait(false);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output, props).AsTask().ConfigureAwait(false);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, outW, outH, 96, 96, pixelData.DetachPixelData());
        await encoder.FlushAsync().AsTask().ConfigureAwait(false);
        return ((int)outW, (int)outH);
    }

    // Low-memory mode only asks the decoder for a small palette sample, never a full scene.
    internal static async Task<ThemePalette> ReadPaletteAsync(string path, int monitorCount = 1)
    {
        string fullPath = Path.GetFullPath(path);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                byte[] bytes = await ReadFileBytesOnceAsync(fullPath).ConfigureAwait(false);
                using var input = await ToNativeMemoryStreamAsync(bytes).ConfigureAwait(false);
                var decoder = await BitmapDecoder.CreateAsync(input);
                var (frame, _) = await SelectBestFrameAsync(decoder);
                uint ow = frame.OrientedPixelWidth, oh = frame.OrientedPixelHeight;
                if (ow == 0 || oh == 0) throw new InvalidDataException();
                var (sw, sh, pixels) = await ReadSamplePixelsAsync(frame);
                return ThemeVisualAnalyzer.AnalyzePaletteOnly(pixels, sw, sh, (double)ow / oh, monitorCount);
            }
            catch (Exception ex) when (attempt < RetryDelaysMs.Length &&
                (ex is IOException or UnauthorizedAccessException or COMException or InvalidDataException))
            {
                await Task.Delay(RetryDelaysMs[attempt]).ConfigureAwait(false);
            }
        }
    }

    internal static async Task<ThemeArtwork> DecodeAsync(IRandomAccessStream input, bool smartFaceFraming = true)
    {
        var decoder = await BitmapDecoder.CreateAsync(input);
        var (frame, _) = await SelectBestFrameAsync(decoder);

        if (frame.PixelWidth == 0 || frame.PixelHeight == 0) throw new InvalidDataException();
        double scale = Math.Min(1, Math.Min(3840d / frame.OrientedPixelWidth, 2160d / frame.OrientedPixelHeight));
        uint w = Math.Max(1, (uint)Math.Round(frame.PixelWidth * scale));
        uint h = Math.Max(1, (uint)Math.Round(frame.PixelHeight * scale));
        var data = await frame.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            new BitmapTransform { ScaledWidth = w, ScaledHeight = h, InterpolationMode = BitmapInterpolationMode.Fant },
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        if (frame.OrientedPixelWidth != frame.PixelWidth) (w, h) = (h, w);
        return await EncodeAsync(new WallpaperFrame((int)w, (int)h, data.DetachPixelData()), smartFaceFraming);
    }

    internal static async Task<ThemeArtwork> EncodeAsync(WallpaperFrame frame, bool smartFaceFraming = true)
    {
        var pixels = frame.Pixels;
        uint w = (uint)frame.Width, h = (uint)frame.Height;
        var analysis = await Task.Run(() => AnalyzeFullFrame(pixels, frame.Width, frame.Height, smartFaceFraming));

        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, w, h, 96, 96, pixels);
        await encoder.FlushAsync();
        stream.Seek(0);
        var image = new BitmapImage
        {
            AutoPlay = false,
            DecodePixelWidth = (int)Math.Min(MaxDisplayWidth, w),
            DecodePixelType = DecodePixelType.Physical
        };
        await image.SetSourceAsync(stream);
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        var bytes = new byte[checked((int)stream.Size)];
        await reader.LoadAsync((uint)bytes.Length);
        reader.ReadBytes(bytes);
        return new ThemeArtwork(Guid.NewGuid().ToString("N"), analysis.Palette.TintHex, (double)w / h, image, bytes,
            Palette: analysis.Palette, Framing: analysis.Framing, SourceWidth: (int)w, SourceHeight: (int)h)
            .WithReadabilitySample(BuildReadabilitySample(pixels, frame.Width, frame.Height));
    }

    private static async Task<byte[]> ReadFileBytesOnceAsync(string fullPath)
    {
        using var fileStream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fileStream.Length == 0 || fileStream.Length > 64 * 1024 * 1024)
            throw new InvalidDataException($"Image file length out of range: {fileStream.Length}");
        var buffer = new byte[checked((int)fileStream.Length)];
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await fileStream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset)).ConfigureAwait(false);
            if (read == 0) break;
            offset += read;
        }
        if (offset == 0) throw new InvalidDataException("Image file was empty.");
        if (offset < buffer.Length) Array.Resize(ref buffer, offset);
        return buffer;
    }

    private static async Task<ThemeArtwork> DecodeTransientFromBytesAsync(
        byte[] bytes, string? sourcePath, int monitorCount, bool smartFaceFraming = true)
    {
        using var input = await ToNativeMemoryStreamAsync(bytes);
        var decoder = await BitmapDecoder.CreateAsync(input);
        var (frame, frameIndex) = await SelectBestFrameAsync(decoder);
        uint ow = frame.OrientedPixelWidth, oh = frame.OrientedPixelHeight;
        if (ow == 0 || oh == 0) throw new InvalidDataException();

        double aspect = (double)ow / oh;
        bool useFaces = smartFaceFraming && LocalFaceDetector.Shared.HasAnyModel;
        var (sw, sh, samplePixels) = useFaces
            ? await ReadSamplePixelsAsync(frame, FaceAnalysisMaxEdge, FaceAnalysisMaxEdge)
            : await ReadSamplePixelsAsync(frame, SampleWidth, SampleHeight);
        var analysis = await Task.Run(() =>
            ThemeVisualAnalyzer.AnalyzeWithFaces(samplePixels, sw, sh, aspect, monitorCount, enableFaceDetection: useFaces));

        byte[] displayBytes = bytes;
        // Only re-encode when a multi-frame GIF skipped a blank frame 0.
        if (frameIndex > 0)
        {
            uint fw = frame.OrientedPixelWidth, fh = frame.OrientedPixelHeight;
            var framePixels = await frame.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
            using var singleStream = new InMemoryRandomAccessStream();
            var enc = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, singleStream);
            enc.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, fw, fh, 96, 96, framePixels.DetachPixelData());
            await enc.FlushAsync();
            using var reader = new DataReader(singleStream.GetInputStreamAt(0));
            displayBytes = new byte[checked((int)singleStream.Size)];
            await reader.LoadAsync((uint)displayBytes.Length);
            reader.ReadBytes(displayBytes);
        }

        using var imageStream = await ToNativeMemoryStreamAsync(displayBytes);
        var image = new BitmapImage
        {
            AutoPlay = false,
            DecodePixelWidth = (int)Math.Min(MaxDisplayWidth, ow),
            DecodePixelType = DecodePixelType.Physical
        };
        await image.SetSourceAsync(imageStream);
        return new ThemeArtwork(Guid.NewGuid().ToString("N"), analysis.Palette.TintHex, aspect, image, null,
            FromEngine: false, SourcePath: sourcePath, Palette: analysis.Palette, Framing: analysis.Framing,
            SourceWidth: (int)ow, SourceHeight: (int)oh)
            .WithTransientRailBytes(displayBytes)
            .WithReadabilitySample(BuildReadabilitySample(samplePixels, sw, sh));
    }

    private static async Task<(BitmapFrame Frame, uint FrameIndex)> SelectBestFrameAsync(BitmapDecoder decoder)
    {
        var frame = await decoder.GetFrameAsync(0);
        uint chosen = 0;
        if (decoder.FrameCount > 1 && await ContactSheetExporter.IsNearlyBlankAsync(frame))
        {
            uint count = decoder.FrameCount;
            uint[] indices = [1, count / 4, count / 2, count - 1];
            foreach (var index in indices.Distinct().Where(i => i > 0))
            {
                var candidate = await decoder.GetFrameAsync(index);
                if (candidate.PixelWidth == frame.PixelWidth && candidate.PixelHeight == frame.PixelHeight &&
                    !await ContactSheetExporter.IsNearlyBlankAsync(candidate))
                {
                    frame = candidate;
                    chosen = index;
                    break;
                }
            }
        }
        return (frame, chosen);
    }

    private static async Task<(int Width, int Height, byte[] Pixels)> ReadSamplePixelsAsync(
        BitmapFrame frame, int maxW = SampleWidth, int maxH = SampleHeight)
    {
        uint ow = frame.OrientedPixelWidth, oh = frame.OrientedPixelHeight;
        double scale = Math.Min(1d, Math.Min((double)maxW / Math.Max(1u, ow), (double)maxH / Math.Max(1u, oh)));
        uint sw = Math.Max(1u, (uint)Math.Round(frame.PixelWidth * scale));
        uint sh = Math.Max(1u, (uint)Math.Round(frame.PixelHeight * scale));
        var sample = await frame.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            new BitmapTransform { ScaledWidth = sw, ScaledHeight = sh, InterpolationMode = BitmapInterpolationMode.Fant },
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        int outW = frame.OrientedPixelWidth != frame.PixelWidth ? (int)sh : (int)sw;
        int outH = frame.OrientedPixelWidth != frame.PixelWidth ? (int)sw : (int)sh;
        return (outW, outH, sample.DetachPixelData());
    }

    private static ThemeVisualAnalysis AnalyzeFullFrame(byte[] bgra, int width, int height, bool smartFaceFraming = true, int monitorCount = 1)
    {
        bool useFaces = smartFaceFraming && LocalFaceDetector.Shared.HasAnyModel;
        int targetW = useFaces ? FaceAnalysisMaxEdge : SampleWidth;
        int targetH = useFaces ? FaceAnalysisMaxEdge : SampleHeight;
        if (width <= targetW && height <= targetH)
            return ThemeVisualAnalyzer.AnalyzeWithFaces(bgra, width, height, (double)width / Math.Max(1, height), monitorCount, enableFaceDetection: useFaces);

        double scale = Math.Min((double)targetW / width, (double)targetH / height);
        int sw = Math.Max(1, (int)Math.Round(width * scale));
        int sh = Math.Max(1, (int)Math.Round(height * scale));
        int byteCount = sw * sh * 4;
        var small = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            // Area-averaged box downsample (matching WIC Fant) so 4K->640 downscales preserve
            // fine anime eye/lineart features for LocalFaceDetector instead of aliasing away thin strokes.
            for (int y = 0; y < sh; y++)
            {
                int sy0 = y * height / sh;
                int sy1 = Math.Max(sy0 + 1, Math.Min(height, (y + 1) * height / sh));
                int dstRow = y * sw;
                for (int x = 0; x < sw; x++)
                {
                    int sx0 = x * width / sw;
                    int sx1 = Math.Max(sx0 + 1, Math.Min(width, (x + 1) * width / sw));
                    int sumB = 0, sumG = 0, sumR = 0, sumA = 0, cnt = 0;
                    for (int sy = sy0; sy < sy1; sy++)
                    {
                        int srcRow = sy * width;
                        for (int sx = sx0; sx < sx1; sx++)
                        {
                            int src = (srcRow + sx) * 4;
                            sumB += bgra[src];
                            sumG += bgra[src + 1];
                            sumR += bgra[src + 2];
                            sumA += bgra[src + 3];
                            cnt++;
                        }
                    }
                    int dst = (dstRow + x) * 4;
                    small[dst] = (byte)(sumB / cnt);
                    small[dst + 1] = (byte)(sumG / cnt);
                    small[dst + 2] = (byte)(sumR / cnt);
                    small[dst + 3] = (byte)(sumA / cnt);
                }
            }
            return ThemeVisualAnalyzer.AnalyzeWithFaces(small.AsSpan(0, byteCount), sw, sh,
                (double)width / Math.Max(1, height), monitorCount, enableFaceDetection: useFaces);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(small);
        }
    }

    private static ReadabilitySampleBuffer BuildReadabilitySample(byte[] bgra, int width, int height)
    {
        const int maxWidth = 96;
        if (width <= maxWidth)
        {
            var copy = new byte[width * height * 4];
            System.Buffer.BlockCopy(bgra, 0, copy, 0, Math.Min(bgra.Length, copy.Length));
            return new ReadabilitySampleBuffer(width, height, copy);
        }

        double scale = (double)maxWidth / width;
        int sw = Math.Max(4, (int)Math.Round(width * scale));
        int sh = Math.Max(4, (int)Math.Round(height * scale));
        var small = new byte[sw * sh * 4];
        for (int y = 0; y < sh; y++)
        {
            int sy = Math.Min(height - 1, (int)((y + 0.5) * height / sh));
            int srcRow = sy * width;
            int dstRow = y * sw;
            for (int x = 0; x < sw; x++)
            {
                int sx = Math.Min(width - 1, (int)((x + 0.5) * width / sw));
                int src = (srcRow + sx) * 4;
                int dst = (dstRow + x) * 4;
                small[dst] = bgra[src];
                small[dst + 1] = bgra[src + 1];
                small[dst + 2] = bgra[src + 2];
                small[dst + 3] = bgra[src + 3];
            }
        }
        return new ReadabilitySampleBuffer(sw, sh, small);
    }

    private static async Task<byte[]> EncodePngFromFileAsync(string sourcePath)
    {
        string fullPath = Path.GetFullPath(sourcePath);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                byte[] sourceBytes = await ReadFileBytesOnceAsync(fullPath).ConfigureAwait(false);
                return await EncodePngFromBytesAsync(sourceBytes).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < 2 &&
                (ex is IOException or UnauthorizedAccessException or COMException or InvalidDataException))
            {
                await Task.Delay(RetryDelaysMs[attempt]).ConfigureAwait(false);
            }
        }
    }

    private static async Task<byte[]> EncodePngFromBytesAsync(byte[] sourceBytes)
    {
        using var input = await ToNativeMemoryStreamAsync(sourceBytes).ConfigureAwait(false);
        var decoder = await BitmapDecoder.CreateAsync(input).AsTask().ConfigureAwait(false);
        var (frame, _) = await SelectBestFrameAsync(decoder).ConfigureAwait(false);
        if (frame.PixelWidth == 0 || frame.PixelHeight == 0) throw new InvalidDataException();

        double scale = Math.Min(1, Math.Min(3840d / frame.OrientedPixelWidth, 2160d / frame.OrientedPixelHeight));
        uint w = Math.Max(1, (uint)Math.Round(frame.PixelWidth * scale));
        uint h = Math.Max(1, (uint)Math.Round(frame.PixelHeight * scale));
        var data = await frame.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            new BitmapTransform { ScaledWidth = w, ScaledHeight = h, InterpolationMode = BitmapInterpolationMode.Fant },
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask().ConfigureAwait(false);
        if (frame.OrientedPixelWidth != frame.PixelWidth) (w, h) = (h, w);

        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output).AsTask().ConfigureAwait(false);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, w, h, 96, 96, data.DetachPixelData());
        await encoder.FlushAsync().AsTask().ConfigureAwait(false);
        using var reader = new DataReader(output.GetInputStreamAt(0));
        var pngBytes = new byte[checked((int)output.Size)];
        await reader.LoadAsync((uint)pngBytes.Length).AsTask().ConfigureAwait(false);
        reader.ReadBytes(pngBytes);
        return pngBytes;
    }

    internal async Task<byte[]?> ResolvePngBytesAsync()
    {
        if (Png is { Length: > 0 } png) return png;
        if (Volatile.Read(ref _transientRailBytes) is { Length: > 0 } railBytes)
            return await EncodePngFromBytesAsync(railBytes).ConfigureAwait(false);
        if (EffectiveSourcePath is { Length: > 0 } src && File.Exists(src))
            return await EncodePngFromFileAsync(src).ConfigureAwait(false);
        if (ResolveCachedImagePath() is { Length: > 0 } cachedPath)
            return await EncodePngFromFileAsync(cachedPath).ConfigureAwait(false);
        if (await ExtractVideoFrameBytesAsync() is { Length: > 0 } videoBytes)
            return await EncodePngFromBytesAsync(videoBytes).ConfigureAwait(false);
        return null;
    }

    internal async Task SaveAsync(string directory, AppearanceSettings next, string? previous)
    {
        byte[]? bytes = await ResolvePngBytesAsync().ConfigureAwait(false);
        if (bytes is null)
            throw new InvalidOperationException("No artwork source is available to save.");
        SaveBytes(directory, next, previous, bytes);
    }

    internal void Save(string directory, AppearanceSettings next, string? previous)
    {
        byte[] bytes = Png ?? throw new InvalidOperationException();
        SaveBytes(directory, next, previous, bytes);
    }

    private void SaveBytes(string directory, AppearanceSettings next, string? previous, byte[] bytes)
    {
        Directory.CreateDirectory(directory);
        string presetPath = ThemePresetStore.PresetArtworkPath(directory, Id);
        string legacyPath = AppearanceSettings.LegacyArtworkPath(directory, Id);
        bool wroteNewFile = false;
        string pathToWrite = File.Exists(presetPath) ? presetPath : legacyPath;
        if (!File.Exists(pathToWrite))
        {
            string temp = $"{pathToWrite}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllBytes(temp, bytes);
                File.Move(temp, pathToWrite, overwrite: false);
                wroteNewFile = true;
            }
            catch (IOException) when (File.Exists(pathToWrite))
            {
                // Another path (e.g. preset save) already materialized the immutable artwork id.
            }
            finally
            {
                if (File.Exists(temp))
                {
                    try { File.Delete(temp); } catch { }
                }
            }
        }
        try
        {
            next.Save(directory);
        }
        catch
        {
            if (wroteNewFile)
            {
                try { File.Delete(pathToWrite); } catch { }
            }
            throw;
        }
        if (previous is null || string.Equals(previous, Id, StringComparison.OrdinalIgnoreCase)) return;
        // Reference-counted cleanup: never delete artwork still referenced by any saved preset.
        ThemePresetStore.TryDeleteUnreferencedArtwork(directory, previous, preserveArtworkId: next.ArtworkId);
    }
}
