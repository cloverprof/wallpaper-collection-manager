using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
#if WINDOWS10_0_17763_0_OR_GREATER
using Windows.Media.Editing;
using Windows.Storage;
using Windows.Storage.Streams;
#endif

namespace WallArchivist.Services;

public enum ExportResolutionPreset
{
    Original,
    Fhd1080p,
    Qhd1440p,
    Uhd4k,
    Custom
}

public enum ExportImageFormat
{
    Png,
    Jpeg,
    Webp
}

public enum ExportWallpaperKind
{
    Unknown,
    Image,
    Video,
    Scene,
    Web
}

public sealed record BgraFrame(int Width, int Height, byte[] Pixels);

public sealed record WallpaperExportSource(
    ExportWallpaperKind Kind,
    string ProjectJsonPath,
    string Directory,
    string? PrimaryFilePath,
    string? ScenePkgPath,
    string? WebEntryUri,
    int? NativeWidth,
    int? NativeHeight,
    double? DurationSeconds);

public sealed record ExportResult(
    string OutputPath,
    int Width,
    int Height,
    ExportImageFormat ActualFormat,
    long FileSizeBytes,
    bool UsedWebpFallback = false,
    string? Note = null);

public sealed record VideoProbeInfo(
    int Width,
    int Height,
    double DurationSeconds,
    bool UsedFfmpeg);

public sealed record SceneRenderProgress(
    string Stage,
    double RemainingSeconds,
    double TotalDelaySeconds);

public readonly record struct ScenePreviewWindowInfo(
    nint Hwnd,
    string ClassName,
    string Title);

/// <summary>
/// High-resolution full-composite wallpaper exporter supporting all 4 Wallpaper Engine types:
/// Image, Video (ffmpeg fast-seek + Windows MediaComposition fallback),
/// Scene (isolated standalone WE pop-out capture via PrintWindow with HWND-diff cleanup),
/// and Web (local entry URI resolution + WebView2 PNG conversion helpers).
/// Never modifies the user's active desktop wallpaper or Wallpaper Engine config.json.
/// </summary>
public static class WallpaperHdExporter
{
    public const int MinCustomDimension = 16;
    public const int MaxCustomDimension = 16384;
    public const double MaxIntroDelaySeconds = 120.0;
    public const string ScenePopoutWindowClass = "WPEOverlappedWallpaper";
    private const string PopoutTitlePrefix = "WallArchivist-HdExport-";

    // Serialize video probe & frame extraction so rapid open/close or filmstrip loops
    // never spawn overlapping Media Foundation topologies or ffmpeg decoder pools.
    private static readonly SemaphoreSlim VideoDecodeGate = new(1, 1);
    private static readonly object ToolPathCacheGate = new();
    private static string? s_cachedPathEnv;
    private static readonly Dictionary<string, string?> s_toolPathCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".webp", ".gif"
    };

    private static readonly HashSet<string> VideoExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".webm", ".mkv", ".mov", ".avi", ".wmv", ".m4v"
    };

    private static readonly HashSet<string> WebExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".html", ".htm"
    };

    public static string GetFileExtension(ExportImageFormat format) => format switch
    {
        ExportImageFormat.Png => ".png",
        ExportImageFormat.Jpeg => ".jpg",
        ExportImageFormat.Webp => ".webp",
        _ => ".png"
    };

    /// <summary>
    /// Computes aspect-preserving output dimensions for a source image/video frame.
    /// Never stretches the aspect ratio and never artificially upscales unless <paramref name="allowUpscale"/> is true.
    /// </summary>
    public static (int Width, int Height) ComputeOutputDimensions(
        int srcW,
        int srcH,
        ExportResolutionPreset preset,
        int customW = 0,
        int customH = 0,
        bool allowUpscale = false)
    {
        if (srcW <= 0 || srcH <= 0)
            return ComputeRenderViewportDimensions(preset, customW, customH, 1920, 1080);

        if (preset == ExportResolutionPreset.Original)
            return (srcW, srcH);

        int boxW;
        int boxH;
        switch (preset)
        {
            case ExportResolutionPreset.Fhd1080p:
                boxW = 1920; boxH = 1080;
                break;
            case ExportResolutionPreset.Qhd1440p:
                boxW = 2560; boxH = 1440;
                break;
            case ExportResolutionPreset.Uhd4k:
                boxW = 3840; boxH = 2160;
                break;
            case ExportResolutionPreset.Custom:
                if (customW <= 0 && customH <= 0)
                    return (srcW, srcH);
                if (customW > 0 && customH > 0)
                {
                    boxW = Math.Clamp(customW, MinCustomDimension, MaxCustomDimension);
                    boxH = Math.Clamp(customH, MinCustomDimension, MaxCustomDimension);
                }
                else if (customW > 0)
                {
                    boxW = Math.Clamp(customW, MinCustomDimension, MaxCustomDimension);
                    boxH = (int)Math.Round(Math.Clamp(boxW * (double)srcH / srcW, 1.0, MaxCustomDimension));
                }
                else
                {
                    boxH = Math.Clamp(customH, MinCustomDimension, MaxCustomDimension);
                    boxW = (int)Math.Round(Math.Clamp(boxH * (double)srcW / srcH, 1.0, MaxCustomDimension));
                }
                break;
            default:
                return (srcW, srcH);
        }

        double rawScale = Math.Min((double)boxW / srcW, (double)boxH / srcH);
        double scale = allowUpscale ? rawScale : Math.Min(1.0, rawScale);
        int outW = Math.Max(1, (int)Math.Round(srcW * scale));
        int outH = Math.Max(1, (int)Math.Round(srcH * scale));
        return (outW, outH);
    }

    /// <summary>
    /// Computes the target render viewport size for real-time rendered wallpapers (Scene &amp; Web).
    /// </summary>
    public static (int Width, int Height) ComputeRenderViewportDimensions(
        ExportResolutionPreset preset,
        int customW = 0,
        int customH = 0,
        int defaultWidth = 2560,
        int defaultHeight = 1440)
    {
        return preset switch
        {
            ExportResolutionPreset.Fhd1080p => (1920, 1080),
            ExportResolutionPreset.Qhd1440p => (2560, 1440),
            ExportResolutionPreset.Uhd4k => (3840, 2160),
            ExportResolutionPreset.Custom => (
                Math.Clamp(customW > 0 ? customW : defaultWidth, MinCustomDimension, MaxCustomDimension),
                Math.Clamp(customH > 0 ? customH : defaultHeight, MinCustomDimension, MaxCustomDimension)),
            _ => (
                Math.Clamp(defaultWidth, MinCustomDimension, MaxCustomDimension),
                Math.Clamp(defaultHeight, MinCustomDimension, MaxCustomDimension))
        };
    }

    /// <summary>
    /// Inspects a wallpaper's project.json safely to classify its export type and locate primary media / package / web entry.
    /// </summary>
    public static WallpaperExportSource InspectWallpaperSource(WallpaperInfo wallpaper)
    {
        ArgumentNullException.ThrowIfNull(wallpaper);
        if (string.IsNullOrWhiteSpace(wallpaper.ProjectJsonPath))
            throw new InvalidDataException("Wallpaper has no project.json path.");
        return InspectWallpaperSource(wallpaper.ProjectJsonPath, wallpaper.PreviewPath);
    }

    public static WallpaperExportSource InspectWallpaperSource(string projectJsonPath, string? previewPath = null)
    {
        if (string.IsNullOrWhiteSpace(projectJsonPath) || !File.Exists(projectJsonPath))
            throw new FileNotFoundException("Wallpaper project.json was not found.", projectJsonPath);

        string fullProject = Path.GetFullPath(projectJsonPath);
        string dir = Path.GetDirectoryName(fullProject)!;
        string rawType = "";
        string rawFile = "";

        using (var doc = JsonDocument.Parse(File.ReadAllText(fullProject)))
        {
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String)
                    rawType = (t.GetString() ?? "").Trim().ToLowerInvariant();
                if (doc.RootElement.TryGetProperty("file", out var f) && f.ValueKind == JsonValueKind.String)
                    rawFile = (f.GetString() ?? "").Trim();
            }
        }

        string? safeFile = ResolveSafeFileInDirectory(dir, rawFile);
        if (safeFile is not null && !string.IsNullOrWhiteSpace(previewPath))
        {
            try
            {
                if (string.Equals(Path.GetFullPath(previewPath), safeFile, StringComparison.OrdinalIgnoreCase))
                    safeFile = null;
            }
            catch
            {
                // Ignore malformed preview path comparison
            }
        }

        string? pkgPath = PkgTexUnpacker.FindPrimaryPackageInDirectory(dir);
        string? primaryExt = safeFile is not null ? Path.GetExtension(safeFile).ToLowerInvariant() : null;

        ExportWallpaperKind kind;
        if (rawType == "image" || (rawType.Length == 0 && primaryExt is not null && ImageExts.Contains(primaryExt)))
            kind = ExportWallpaperKind.Image;
        else if (rawType == "video" || (rawType.Length == 0 && primaryExt is not null && VideoExts.Contains(primaryExt)))
            kind = ExportWallpaperKind.Video;
        else if (rawType == "scene" || pkgPath is not null || string.Equals(primaryExt, ".json", StringComparison.OrdinalIgnoreCase))
            kind = ExportWallpaperKind.Scene;
        else if (rawType == "web" || (primaryExt is not null && WebExts.Contains(primaryExt)))
            kind = ExportWallpaperKind.Web;
        else
            kind = ExportWallpaperKind.Unknown;

        string? webEntry = null;
        if (kind == ExportWallpaperKind.Web)
        {
            string? htmlFile = safeFile is not null && WebExts.Contains(Path.GetExtension(safeFile))
                ? safeFile
                : ResolveSafeFileInDirectory(dir, "index.html") ?? ResolveSafeFileInDirectory(dir, "index.htm");
            if (htmlFile is not null)
            {
                safeFile = htmlFile;
                webEntry = new Uri(htmlFile).AbsoluteUri;
            }
        }

        int? nativeW = null;
        int? nativeH = null;
        if (kind == ExportWallpaperKind.Image && safeFile is not null
            && WicImageCodec.TryProbeImageDimensions(safeFile, out int iw, out int ih))
        {
            nativeW = iw;
            nativeH = ih;
        }

        return new WallpaperExportSource(
            Kind: kind,
            ProjectJsonPath: fullProject,
            Directory: dir,
            PrimaryFilePath: safeFile,
            ScenePkgPath: pkgPath,
            WebEntryUri: webEntry,
            NativeWidth: nativeW,
            NativeHeight: nativeH,
            DurationSeconds: null);
    }

    // =========================================================================
    // Type 4 · Web Wallpapers (Entry URI + Shared PNG/Convert Helper)
    // =========================================================================

    /// <summary>
    /// Resolves a local file:// URI for a Web wallpaper's entry HTML file, rejecting any path traversal.
    /// </summary>
    public static string? ResolveWebEntryUri(WallpaperInfo? wallpaper)
    {
        if (wallpaper?.ProjectJsonPath is not { Length: > 0 } projectPath)
            return null;
        return ResolveWebEntryUri(projectPath);
    }

    public static string? ResolveWebEntryUri(string projectJsonPath)
    {
        if (string.IsNullOrWhiteSpace(projectJsonPath) || !File.Exists(projectJsonPath))
            return null;

        try
        {
            string fullProject = Path.GetFullPath(projectJsonPath);
            string dir = Path.GetDirectoryName(fullProject)!;
            string rawFile = "";
            using (var doc = JsonDocument.Parse(File.ReadAllText(fullProject)))
            {
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("file", out var fileProp)
                    && fileProp.ValueKind == JsonValueKind.String)
                {
                    rawFile = (fileProp.GetString() ?? "").Trim();
                }
            }

            string? candidate = ResolveSafeFileInDirectory(dir, rawFile);
            if (candidate is null || !WebExts.Contains(Path.GetExtension(candidate)))
            {
                candidate = ResolveSafeFileInDirectory(dir, "index.html")
                    ?? ResolveSafeFileInDirectory(dir, "index.htm");
            }
            return candidate is not null ? new Uri(candidate).AbsoluteUri : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Converts captured PNG bytes (e.g. from WebView2 CapturePreviewAsync) to the target resolution and image format.
    /// </summary>
    public static Task<ExportResult> SavePngOrConvertAsync(
        byte[] pngBytes,
        int targetWidth,
        int targetHeight,
        ExportImageFormat format,
        string outputPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pngBytes);
        if (pngBytes.Length == 0)
            throw new InvalidDataException("Captured PNG buffer is empty.");

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!WicImageCodec.TryDecodeImageBytesToBgra(pngBytes, maxEdgeOrNull: null, out var frame))
                throw new InvalidDataException("Failed to decode captured PNG image bytes.");

            int outW = targetWidth > 0 ? targetWidth : frame.Width;
            int outH = targetHeight > 0 ? targetHeight : frame.Height;

            // Exact passthrough if already PNG at matching dimensions.
            if (format == ExportImageFormat.Png && outW == frame.Width && outH == frame.Height)
            {
                string fullOut = Path.GetFullPath(outputPath);
                PkgTexUnpacker.WriteBytesAtomically(fullOut, pngBytes);
                return new ExportResult(fullOut, frame.Width, frame.Height, ExportImageFormat.Png, new FileInfo(fullOut).Length);
            }

            return EncodeBgraInternal(frame.Pixels, frame.Width, frame.Height, outW, outH, format, outputPath);
        }, cancellationToken);
    }

    /// <summary>
    /// Encodes a raw BGRA8888 frame to PNG, JPEG (Q95), or WebP (with clean PNG fallback if OS codec missing),
    /// using WIC Fant resampling when dimensions change.
    /// </summary>
    public static Task<ExportResult> SaveBgraAsImageAsync(
        byte[] bgraPixels,
        int srcWidth,
        int srcHeight,
        ExportResolutionPreset preset,
        int customW,
        int customH,
        ExportImageFormat format,
        string outputPath,
        CancellationToken cancellationToken = default,
        bool allowUpscale = false)
    {
        ArgumentNullException.ThrowIfNull(bgraPixels);
        var (outW, outH) = ComputeOutputDimensions(srcWidth, srcHeight, preset, customW, customH, allowUpscale);
        return SaveBgraAsImageAsync(bgraPixels, srcWidth, srcHeight, outW, outH, format, outputPath, cancellationToken);
    }

    public static Task<ExportResult> SaveBgraAsImageAsync(
        byte[] bgraPixels,
        int srcWidth,
        int srcHeight,
        int targetWidth,
        int targetHeight,
        ExportImageFormat format,
        string outputPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bgraPixels);
        if (srcWidth <= 0 || srcHeight <= 0 || bgraPixels.Length < checked(srcWidth * srcHeight * 4))
            throw new ArgumentException("BGRA buffer does not match source dimensions.");

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            int outW = targetWidth > 0 ? targetWidth : srcWidth;
            int outH = targetHeight > 0 ? targetHeight : srcHeight;
            return EncodeBgraInternal(bgraPixels, srcWidth, srcHeight, outW, outH, format, outputPath);
        }, cancellationToken);
    }

    // =========================================================================
    // Type 1 · Image Wallpapers
    // =========================================================================

    public static async Task<ExportResult> ExportImageWallpaperAsync(
        string imagePath,
        ExportResolutionPreset preset,
        int customW,
        int customH,
        ExportImageFormat format,
        string outputPath,
        CancellationToken cancellationToken = default,
        bool allowUpscale = false)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
            throw new FileNotFoundException("Source image wallpaper file not found.", imagePath);

        string fullSrc = Path.GetFullPath(imagePath);
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] srcBytes = ReadAllBytesShared(fullSrc);
            if (!WicImageCodec.TryDecodeImageBytesToBgra(srcBytes, maxEdgeOrNull: null, out var frame))
                throw new InvalidDataException($"Could not decode image wallpaper '{fullSrc}'.");

            var (outW, outH) = ComputeOutputDimensions(frame.Width, frame.Height, preset, customW, customH, allowUpscale);

            // Lossless fast-path: original size + matching container avoids re-encoding loss.
            if (outW == frame.Width && outH == frame.Height && MatchesFormatMagic(srcBytes, format))
            {
                string fullOut = Path.GetFullPath(outputPath);
                PkgTexUnpacker.WriteBytesAtomically(fullOut, srcBytes);
                return new ExportResult(fullOut, frame.Width, frame.Height, format, new FileInfo(fullOut).Length);
            }

            return EncodeBgraInternal(frame.Pixels, frame.Width, frame.Height, outW, outH, format, outputPath);
        }, cancellationToken).ConfigureAwait(false);
    }

    // =========================================================================
    // Type 2 · Video Wallpapers (ffmpeg + Windows MediaComposition fallback)
    // =========================================================================

    /// <summary>
    /// Computes deduplicated, ascending candidate timestamps (in seconds) clamped to the video's duration.
    /// </summary>
    public static IReadOnlyList<double> ComputeCandidateTimestamps(double durationSeconds)
    {
        if (!double.IsFinite(durationSeconds) || durationSeconds <= 0.25)
            return [0.0];

        double maxSeek = Math.Max(0.0, durationSeconds - 0.1);
        double[] raw = [0.0, 2.0, 5.0, 10.0, durationSeconds * 0.5];
        var clamped = new List<double>(raw.Length);

        foreach (double t in raw)
        {
            double c = Math.Round(Math.Clamp(t, 0.0, maxSeek), 2);
            clamped.Add(c);
        }

        clamped.Sort();

        var deduped = new List<double>(clamped.Count);
        foreach (double t in clamped)
        {
            if (deduped.Count == 0 || Math.Abs(t - deduped[^1]) >= 0.25)
                deduped.Add(t);
        }

        return deduped.Count > 0 ? deduped : [0.0];
    }

    /// <summary>
    /// Probes true video width, height, and duration using ffprobe (when available) or Windows MediaClip fallback.
    /// </summary>
    public static async Task<VideoProbeInfo> ProbeVideoAsync(string videoPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
            throw new FileNotFoundException("Video wallpaper file not found.", videoPath);

        string fullPath = Path.GetFullPath(videoPath);
        await VideoDecodeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? ffprobe = TryFindToolExecutable("ffprobe.exe", siblingOf: "ffmpeg.exe");
            if (ffprobe is not null)
            {
                var probed = await TryProbeWithFfprobeAsync(ffprobe, fullPath, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (probed is not null && probed.Width > 0 && probed.Height > 0)
                    return probed;
            }

#if WINDOWS10_0_17763_0_OR_GREATER
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = await StorageFile.GetFileFromPathAsync(fullPath).AsTask(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                // Prefer lightweight metadata probe first so probing never spins up a full Media Foundation
                // editing topology + worker thread pool just to read W/H/Duration.
                try
                {
                    var videoProps = await file.Properties.GetVideoPropertiesAsync().AsTask(cancellationToken).ConfigureAwait(false);
                    if (videoProps.Width > 0 && videoProps.Height > 0)
                    {
                        return new VideoProbeInfo(
                            Width: (int)videoProps.Width,
                            Height: (int)videoProps.Height,
                            DurationSeconds: videoProps.Duration.TotalSeconds,
                            UsedFfmpeg: false);
                    }
                }
                catch (Exception propEx) when (propEx is not OperationCanceledException)
                {
                    Debug.WriteLine($"VideoProperties probe skipped for '{fullPath}': {propEx.Message}");
                }

                cancellationToken.ThrowIfCancellationRequested();
                var clip = await MediaClip.CreateFromFileAsync(file).AsTask(cancellationToken).ConfigureAwait(false);
                var props = clip.GetVideoEncodingProperties();
                return new VideoProbeInfo(
                    Width: (int)props.Width,
                    Height: (int)props.Height,
                    DurationSeconds: clip.OriginalDuration.TotalSeconds,
                    UsedFfmpeg: false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Debug.WriteLine($"MediaClip probe failed for '{fullPath}': {ex.Message}");
            }
#endif
            return new VideoProbeInfo(0, 0, 0.0, UsedFfmpeg: false);
        }
        finally
        {
            VideoDecodeGate.Release();
        }
    }

    /// <summary>
    /// Extracts a single video frame at <paramref name="timestampSeconds"/>.
    /// Uses ffmpeg fast-seek when available on PATH, with automatic Windows MediaComposition fallback.
    /// </summary>
    public static async Task<BgraFrame> ExtractVideoFrameAsync(
        string videoPath,
        double timestampSeconds,
        int? maxEdgeOrNull = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
            throw new FileNotFoundException("Video wallpaper file not found.", videoPath);

        string fullPath = Path.GetFullPath(videoPath);
        double safeSeconds = double.IsFinite(timestampSeconds) && timestampSeconds > 0 ? timestampSeconds : 0.0;

        await VideoDecodeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? ffmpeg = TryFindToolExecutable("ffmpeg.exe");
            if (ffmpeg is not null)
            {
                var frame = await TryExtractWithFfmpegAsync(ffmpeg, fullPath, safeSeconds, maxEdgeOrNull, cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (frame is not null)
                    return frame;

                // If seeking past a short video's last keyframe returned empty, retry at 0s before falling back.
                if (safeSeconds > 0.0)
                {
                    frame = await TryExtractWithFfmpegAsync(ffmpeg, fullPath, 0.0, maxEdgeOrNull, cancellationToken)
                        .ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (frame is not null)
                        return frame;
                }
            }

#if WINDOWS10_0_17763_0_OR_GREATER
            cancellationToken.ThrowIfCancellationRequested();
            return await ExtractWithMediaCompositionAsync(fullPath, safeSeconds, maxEdgeOrNull, cancellationToken)
                .ConfigureAwait(false);
#else
            throw new InvalidOperationException(
                "Unable to extract video frame: ffmpeg is not available on PATH in this runtime environment.");
#endif
        }
        finally
        {
            VideoDecodeGate.Release();
        }
    }

    /// <summary>
    /// Extracts filmstrip thumbnails sequentially, reusing a single MediaComposition session
    /// when falling back to Windows Media Foundation so N filmstrip frames do not allocate N topologies.
    /// </summary>
    public static async Task ExtractVideoFilmstripAsync(
        string videoPath,
        IReadOnlyList<double> timestamps,
        int maxEdge,
        Action<int, BgraFrame> onFrame,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(timestamps);
        ArgumentNullException.ThrowIfNull(onFrame);
        if (timestamps.Count == 0 || string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
            return;

        string fullPath = Path.GetFullPath(videoPath);
        string? ffmpeg = TryFindToolExecutable("ffmpeg.exe");
        if (ffmpeg is not null)
        {
            for (int i = 0; i < timestamps.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                double safeSec = double.IsFinite(timestamps[i]) && timestamps[i] > 0 ? timestamps[i] : 0.0;
                BgraFrame? frame = null;
                await VideoDecodeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    frame = await TryExtractWithFfmpegAsync(ffmpeg, fullPath, safeSec, maxEdge, cancellationToken)
                        .ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { }
                finally
                {
                    VideoDecodeGate.Release();
                }
                if (frame is not null)
                    onFrame(i, frame);
            }
            return;
        }

#if WINDOWS10_0_17763_0_OR_GREATER
        await VideoDecodeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        MediaComposition? composition = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = await StorageFile.GetFileFromPathAsync(fullPath).AsTask(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var clip = await MediaClip.CreateFromFileAsync(file).AsTask(cancellationToken).ConfigureAwait(false);
            var props = clip.GetVideoEncodingProperties();
            if (props.Width == 0 || props.Height == 0)
                return;

            composition = new MediaComposition();
            composition.Clips.Add(clip);

            int w = (int)props.Width;
            int h = (int)props.Height;
            if (maxEdge > 0)
            {
                int longest = Math.Max(w, h);
                if (longest > maxEdge)
                {
                    double s = (double)maxEdge / longest;
                    w = Math.Max(1, (int)Math.Round(w * s));
                    h = Math.Max(1, (int)Math.Round(h * s));
                }
            }
            double maxValidSec = Math.Max(0.0, clip.OriginalDuration.TotalSeconds - 0.05);

            for (int i = 0; i < timestamps.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                double safeSec = double.IsFinite(timestamps[i]) && timestamps[i] > 0 ? timestamps[i] : 0.0;
                var at = TimeSpan.FromSeconds(Math.Clamp(safeSec, 0.0, maxValidSec));
                try
                {
                    using var thumbStream = await composition
                        .GetThumbnailAsync(at, w, h, VideoFramePrecision.NearestFrame)
                        .AsTask(cancellationToken)
                        .ConfigureAwait(false);
                    uint size = checked((uint)thumbStream.Size);
                    if (size == 0) continue;

                    byte[] encoded = new byte[size];
                    using (var inputStream = thumbStream.GetInputStreamAt(0))
                    using (var reader = new DataReader(inputStream))
                    {
                        await reader.LoadAsync(size).AsTask(cancellationToken).ConfigureAwait(false);
                        reader.ReadBytes(encoded);
                    }

                    if (WicImageCodec.TryDecodeImageBytesToBgra(encoded, encoded.Length, maxEdgeOrNull: null, out var frame))
                        onFrame(i, frame);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { }
            }
        }
        finally
        {
            if (composition is not null)
            {
                try { composition.Clips.Clear(); } catch { }
            }
            VideoDecodeGate.Release();
        }
#endif
    }

    public static async Task<ExportResult> ExportVideoFrameAsync(
        string videoPath,
        double timestampSeconds,
        ExportResolutionPreset preset,
        int customW,
        int customH,
        ExportImageFormat format,
        string outputPath,
        CancellationToken cancellationToken = default,
        bool allowUpscale = false)
    {
        var frame = await ExtractVideoFrameAsync(videoPath, timestampSeconds, maxEdgeOrNull: null, cancellationToken)
            .ConfigureAwait(false);
        return await SaveBgraAsImageAsync(
            frame.Pixels, frame.Width, frame.Height, preset, customW, customH, format, outputPath, cancellationToken, allowUpscale)
            .ConfigureAwait(false);
    }

    // =========================================================================
    // Type 3 · Scene Wallpapers (Isolated Standalone WE Window Render + Capture)
    // =========================================================================

    /// <summary>
    /// Renders a Wallpaper Engine Scene wallpaper into an isolated standalone pop-out window
    /// (without touching the user's desktop wallpaper or config.json), waits <paramref name="introDelaySeconds"/>,
    /// captures full client pixels via PrintWindow, and closes ONLY the newly created preview window.
    /// </summary>
    public static async Task<BgraFrame> RenderSceneCompositeAsync(
        WallpaperInfo wallpaper,
        int targetWidth,
        int targetHeight,
        double introDelaySeconds = 2.5,
        string? wallpaperEnginePath = null,
        IProgress<SceneRenderProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(wallpaper);

        var source = InspectWallpaperSource(wallpaper);
        string launchTarget = source.ScenePkgPath is { Length: > 0 } pkg && File.Exists(pkg)
            ? pkg
            : source.ProjectJsonPath;

        string? engineExe = ResolveSceneEngineExecutable(wallpaperEnginePath);
        if (string.IsNullOrWhiteSpace(engineExe) || !File.Exists(engineExe))
        {
            throw new InvalidOperationException(
                UiText.Get("未找到 Wallpaper Engine 主程序，无法渲染场景画面。可在“素材解包”中离线提取原始贴图。"));
        }

        int width = Math.Clamp(targetWidth, MinCustomDimension, MaxCustomDimension);
        int height = Math.Clamp(targetHeight, MinCustomDimension, MaxCustomDimension);
        double clampedDelay = Math.Clamp(double.IsFinite(introDelaySeconds) ? introDelaySeconds : 2.5, 0.0, MaxIntroDelaySeconds);

        return await Task.Run(async () =>
        {
            string uniqueTitle = PopoutTitlePrefix + Guid.NewGuid().ToString("N");
            var beforeSnapshot = SnapshotScenePreviewWindows();
            var beforeHwnds = beforeSnapshot.Select(w => w.Hwnd).ToArray();

            int virtualLeft = GetSystemMetrics(76); // SM_XVIRTUALSCREEN
            int offscreenLeft = virtualLeft - width - 160;

            var startInfo = new ProcessStartInfo(engineExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetDirectoryName(engineExe)!
            };
            foreach (string arg in new[]
            {
                "-control", "openWallpaper",
                "-file", launchTarget,
                "-playInWindow", uniqueTitle,
                "-width", width.ToString(CultureInfo.InvariantCulture),
                "-height", height.ToString(CultureInfo.InvariantCulture),
                "-x", offscreenLeft.ToString(CultureInfo.InvariantCulture),
                "-y", "0",
                "-borderless"
            })
            {
                startInfo.ArgumentList.Add(arg);
            }

            progress?.Report(new SceneRenderProgress("launching", clampedDelay, clampedDelay));
            using var launcher = Process.Start(startInfo)
                ?? throw new InvalidOperationException(
                    UiText.Get("无法启动 Wallpaper Engine 独立渲染窗口。可在“素材解包”中离线提取原始贴图。"));

            nint previewHwnd = 0;
            try
            {
                var launchWatch = Stopwatch.StartNew();
                while (launchWatch.Elapsed < TimeSpan.FromSeconds(12))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    nint direct = FindWindow(ScenePopoutWindowClass, uniqueTitle);
                    if (direct != 0 && !beforeHwnds.Contains(direct))
                    {
                        previewHwnd = direct;
                        break;
                    }

                    var currentSnapshot = SnapshotScenePreviewWindows();
                    nint diffMatch = FindNewPreviewWindow(beforeSnapshot, currentSnapshot, uniqueTitle);
                    if (diffMatch != 0)
                    {
                        previewHwnd = diffMatch;
                        break;
                    }

                    await Task.Delay(35, cancellationToken).ConfigureAwait(false);
                }

                if (previewHwnd == 0)
                {
                    throw new InvalidOperationException(
                        UiText.Get("Wallpaper Engine 渲染窗口打开超时。可在“素材解包”中离线提取原始贴图。"));
                }

                // Keep the temporary preview window strictly off-screen and non-activating.
                SetWindowPos(previewHwnd, new nint(1) /* HWND_BOTTOM */, offscreenLeft, 0, width, height, 0x0010 /* SWP_NOACTIVATE */);

                // Cancelable intro-delay countdown so particle/shader/fade-in effects settle.
                var delayWatch = Stopwatch.StartNew();
                while (delayWatch.Elapsed.TotalSeconds < clampedDelay)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    double remaining = Math.Max(0.0, clampedDelay - delayWatch.Elapsed.TotalSeconds);
                    progress?.Report(new SceneRenderProgress("waiting", remaining, clampedDelay));
                    int stepMs = (int)Math.Min(200, Math.Max(25, remaining * 1000));
                    await Task.Delay(stepMs, cancellationToken).ConfigureAwait(false);
                }

                progress?.Report(new SceneRenderProgress("capturing", 0.0, clampedDelay));
                for (int attempt = 0; attempt < 12; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!IsWindow(previewHwnd))
                        break;

                    if (TryCaptureWindowClientBgra(previewHwnd) is { } frame)
                        return frame;

                    await Task.Delay(300, cancellationToken).ConfigureAwait(false);
                }

                throw new InvalidOperationException(
                    UiText.Get("未从 Wallpaper Engine 渲染窗口捕获到有效画面。可增加延迟秒数，或在“素材解包”中离线提取原始贴图。"));
            }
            finally
            {
                // Strictly close ONLY newly created preview HWND(s) — NEVER touch existing desktop WE windows or processes.
                var afterSnapshot = SnapshotScenePreviewWindows();
                var afterHwnds = afterSnapshot.Select(w => w.Hwnd).ToArray();
                var cleanupTargets = ComputeSafeCleanupTargets(beforeHwnds, afterHwnds, previewHwnd);
                foreach (nint hwnd in cleanupTargets)
                {
                    if (hwnd != 0 && IsWindow(hwnd))
                        PostMessage(hwnd, 0x0010 /* WM_CLOSE */, 0, 0);
                }

                // If cancelled before Wallpaper Engine finished creating the pop-out window, watch briefly
                // in the background so a late-arriving pop-out HWND is closed and never leaks GPU/VRAM.
                if (previewHwnd == 0 && cleanupTargets.Count == 0)
                    _ = CloseLateScenePreviewWindowAsync(uniqueTitle, beforeHwnds);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Pure HWND snapshot diff helper: finds a newly appeared preview window that was NOT present before launch.
    /// Prefers an exact title match; falls back to a newly created WPEOverlappedWallpaper window if unique.
    /// </summary>
    public static nint FindNewPreviewWindow(
        IReadOnlyCollection<ScenePreviewWindowInfo> beforeSnapshot,
        IReadOnlyCollection<ScenePreviewWindowInfo> afterSnapshot,
        string expectedTitle)
    {
        var beforeSet = new HashSet<nint>();
        foreach (var w in beforeSnapshot)
            if (w.Hwnd != 0) beforeSet.Add(w.Hwnd);

        nint uniqueClassCandidate = 0;
        int classCandidateCount = 0;

        foreach (var w in afterSnapshot)
        {
            if (w.Hwnd == 0 || beforeSet.Contains(w.Hwnd))
                continue;

            if (!string.IsNullOrEmpty(expectedTitle)
                && string.Equals(w.Title, expectedTitle, StringComparison.Ordinal))
            {
                return w.Hwnd;
            }

            if (string.Equals(w.ClassName, ScenePopoutWindowClass, StringComparison.OrdinalIgnoreCase))
            {
                uniqueClassCandidate = w.Hwnd;
                classCandidateCount++;
            }
        }

        return classCandidateCount == 1 ? uniqueClassCandidate : 0;
    }

    /// <summary>
    /// Pure safe-cleanup helper: returns ONLY newly spawned preview HWNDs that did not exist in
    /// <paramref name="beforeHwnds"/>, guaranteeing the user's running Wallpaper Engine windows are never closed.
    /// </summary>
    public static IReadOnlyList<nint> ComputeSafeCleanupTargets(
        IReadOnlyCollection<nint> beforeHwnds,
        IReadOnlyCollection<nint> afterHwnds,
        nint matchedTitleHwnd)
    {
        var beforeSet = new HashSet<nint>();
        foreach (nint h in beforeHwnds)
            if (h != 0) beforeSet.Add(h);

        var targets = new List<nint>(2);
        var added = new HashSet<nint>();

        if (matchedTitleHwnd != 0 && !beforeSet.Contains(matchedTitleHwnd) && added.Add(matchedTitleHwnd))
            targets.Add(matchedTitleHwnd);

        foreach (nint h in afterHwnds)
        {
            if (h != 0 && !beforeSet.Contains(h) && added.Add(h))
                targets.Add(h);
        }

        return targets;
    }

    // =========================================================================
    // Internal Helpers
    // =========================================================================

    private static ExportResult EncodeBgraInternal(
        byte[] bgraPixels,
        int srcWidth,
        int srcHeight,
        int outWidth,
        int outHeight,
        ExportImageFormat requestedFormat,
        string outputPath)
    {
        string fullOut = Path.GetFullPath(outputPath);
        ExportImageFormat actualFormat = requestedFormat;
        bool usedWebpFallback = false;

        WicImageCodec.EncodeBgraToFileAtomically(
            bgraPixels, srcWidth, srcHeight, outWidth, outHeight, requestedFormat, fullOut, out bool fellBackToPng);

        if (fellBackToPng)
        {
            usedWebpFallback = true;
            actualFormat = ExportImageFormat.Png;
            if (fullOut.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
            {
                string pngPath = AllocateNonCollidingSiblingPath(Path.ChangeExtension(fullOut, ".png"));
                File.Move(fullOut, pngPath, overwrite: false);
                fullOut = pngPath;
            }
        }

        long fileSize = new FileInfo(fullOut).Length;
        string? note = usedWebpFallback
            ? "System WIC WebP encoder is unavailable; exported cleanly as lossless PNG."
            : null;
        return new ExportResult(fullOut, outWidth, outHeight, actualFormat, fileSize, usedWebpFallback, note);
    }

    private static string? ResolveSafeFileInDirectory(string directory, string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return null;
        try
        {
            if (Path.IsPathRooted(relativePath)) return null;
            string rootFull = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            string candidate = Path.GetFullPath(Path.Combine(directory, relativePath));
            if (!candidate.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                return null;
            return File.Exists(candidate) ? candidate : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static byte[] ReadAllBytesShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length <= 0 || fs.Length > 256L * 1024 * 1024)
            throw new InvalidDataException($"Image file size ({fs.Length}) is out of allowed bounds.");
        byte[] bytes = new byte[checked((int)fs.Length)];
        fs.ReadExactly(bytes);
        return bytes;
    }

    private static bool MatchesFormatMagic(ReadOnlySpan<byte> bytes, ExportImageFormat format) => format switch
    {
        ExportImageFormat.Png => bytes.Length >= 8
            && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47,
        ExportImageFormat.Jpeg => bytes.Length >= 3
            && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF,
        ExportImageFormat.Webp => bytes.Length >= 12
            && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P',
        _ => false
    };

    private static string? ResolveSceneEngineExecutable(string? explicitPath)
    {
        string? candidate = explicitPath;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            var service = new WallpaperEngineService(new SteamLibraryService());
            candidate = service.GetWallpaperEnginePath();
        }
        if (string.IsNullOrWhiteSpace(candidate) || !File.Exists(candidate))
            return null;

        // Prefer 64-bit binary when side-by-side for high-resolution 4K scene rendering.
        string? dir = Path.GetDirectoryName(candidate);
        if (!string.IsNullOrEmpty(dir))
        {
            string exe64 = Path.Combine(dir, "wallpaper64.exe");
            if (File.Exists(exe64)) return exe64;
        }
        return candidate;
    }

    private static string? TryFindToolExecutable(string exeName, string? siblingOf = null)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        string cacheKey = string.IsNullOrEmpty(siblingOf) ? exeName : $"{exeName}|{siblingOf}";
        lock (ToolPathCacheGate)
        {
            if (!string.Equals(s_cachedPathEnv, pathEnv, StringComparison.Ordinal))
            {
                s_cachedPathEnv = pathEnv;
                s_toolPathCache.Clear();
            }
            else if (s_toolPathCache.TryGetValue(cacheKey, out string? cached))
            {
                if (cached is null || File.Exists(cached))
                    return cached;
                s_toolPathCache.Remove(cacheKey);
            }
        }

        string? resolved = null;
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string dir = rawDir.Trim().Trim('"');
                if (dir.Length == 0) continue;
                try
                {
                    string candidate = Path.Combine(dir, exeName);
                    if (File.Exists(candidate))
                    {
                        resolved = candidate;
                        break;
                    }
                }
                catch
                {
                    // Ignore malformed PATH entries
                }
            }
        }

        if (resolved is null && !string.IsNullOrWhiteSpace(siblingOf))
        {
            string? siblingPath = TryFindToolExecutable(siblingOf);
            if (!string.IsNullOrEmpty(siblingPath))
            {
                string candidate = Path.Combine(Path.GetDirectoryName(siblingPath)!, exeName);
                if (File.Exists(candidate))
                    resolved = candidate;
            }
        }

        lock (ToolPathCacheGate)
        {
            if (string.Equals(s_cachedPathEnv, pathEnv, StringComparison.Ordinal))
                s_toolPathCache[cacheKey] = resolved;
        }
        return resolved;
    }

    private static async Task<VideoProbeInfo?> TryProbeWithFfprobeAsync(
        string ffprobeExe,
        string videoPath,
        CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(ffprobeExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (string arg in new[]
            {
                "-v", "error",
                "-select_streams", "v:0",
                "-show_entries", "stream=width,height",
                "-show_entries", "format=duration",
                "-of", "json",
                videoPath
            })
            {
                psi.ArgumentList.Add(arg);
            }

            using var proc = Process.Start(psi);
            if (proc is null) return null;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var killReg = timeout.Token.Register(() => TryKillProcessTree(proc));

            Task<string>? stdoutTask = null;
            Task<string>? stderrTask = null;
            string json;
            try
            {
                stdoutTask = proc.StandardOutput.ReadToEndAsync(timeout.Token);
                stderrTask = proc.StandardError.ReadToEndAsync(timeout.Token);
                await Task.WhenAll(stdoutTask, stderrTask, proc.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
                json = await stdoutTask.ConfigureAwait(false);
            }
            finally
            {
                TryKillProcessTree(proc);
                await ObserveAndDrainTasksAsync(stdoutTask, stderrTask).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(json))
                return null;

            using var doc = JsonDocument.Parse(json);
            int width = 0, height = 0;
            double duration = 0.0;

            if (doc.RootElement.TryGetProperty("streams", out var streams)
                && streams.ValueKind == JsonValueKind.Array
                && streams.GetArrayLength() > 0)
            {
                var first = streams[0];
                if (first.TryGetProperty("width", out var w) && w.TryGetInt32(out int wi)) width = wi;
                if (first.TryGetProperty("height", out var h) && h.TryGetInt32(out int hi)) height = hi;
            }

            if (doc.RootElement.TryGetProperty("format", out var fmt)
                && fmt.ValueKind == JsonValueKind.Object
                && fmt.TryGetProperty("duration", out var d)
                && d.ValueKind == JsonValueKind.String
                && double.TryParse(d.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double dur))
            {
                duration = dur;
            }

            return new VideoProbeInfo(width, height, duration, UsedFfmpeg: true);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Debug.WriteLine("ffprobe timed out; falling back.");
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Debug.WriteLine($"ffprobe failed: {ex.Message}");
            return null;
        }
    }

    private static async Task<BgraFrame?> TryExtractWithFfmpegAsync(
        string ffmpegExe,
        string videoPath,
        double timestampSeconds,
        int? maxEdgeOrNull,
        CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(ffmpegExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-threads");
            psi.ArgumentList.Add("2");
            psi.ArgumentList.Add("-ss");
            psi.ArgumentList.Add(timestampSeconds.ToString("0.###", CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(videoPath);
            psi.ArgumentList.Add("-an");
            psi.ArgumentList.Add("-sn");
            psi.ArgumentList.Add("-dn");
            psi.ArgumentList.Add("-frames:v");
            psi.ArgumentList.Add("1");

            if (maxEdgeOrNull is > 0)
            {
                int m = Math.Clamp(maxEdgeOrNull.Value, 32, MaxCustomDimension);
                psi.ArgumentList.Add("-vf");
                psi.ArgumentList.Add($"scale='min({m},iw)':'min({m},ih)':force_original_aspect_ratio=decrease:flags=lanczos");
            }

            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("image2pipe");
            psi.ArgumentList.Add("-vcodec");
            psi.ArgumentList.Add("png");
            psi.ArgumentList.Add("pipe:1");

            using var proc = Process.Start(psi);
            if (proc is null) return null;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            using var killReg = timeout.Token.Register(() => TryKillProcessTree(proc));

            using var ms = new MemoryStream();
            Task? copyOut = null;
            Task<string>? drainErr = null;
            try
            {
                copyOut = proc.StandardOutput.BaseStream.CopyToAsync(ms, timeout.Token);
                drainErr = proc.StandardError.ReadToEndAsync(timeout.Token);

                await Task.WhenAll(copyOut, drainErr, proc.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
            }
            finally
            {
                // Always kill orphan ffmpeg.exe and wait for stream readers to settle before disposing ms/proc (fixes CA2025).
                TryKillProcessTree(proc);
                await ObserveAndDrainTasksAsync(copyOut, drainErr).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            if (proc.ExitCode != 0 || ms.Length < 16)
                return null;

            return WicImageCodec.TryDecodeImageBytesToBgra(ms.GetBuffer(), checked((int)ms.Length), maxEdgeOrNull: null, out var frame)
                ? frame
                : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Debug.WriteLine("ffmpeg frame extraction timed out; falling back to MediaComposition.");
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Debug.WriteLine($"ffmpeg frame extraction failed: {ex.Message}");
            return null;
        }
    }

    private static string AllocateNonCollidingSiblingPath(string desiredPath)
    {
        if (!File.Exists(desiredPath))
            return desiredPath;

        string dir = Path.GetDirectoryName(desiredPath) ?? "";
        string stem = Path.GetFileNameWithoutExtension(desiredPath);
        string ext = Path.GetExtension(desiredPath);
        for (int i = 1; i < 10_000; i++)
        {
            string candidate = Path.Combine(dir, $"{stem}_{i}{ext}");
            if (!File.Exists(candidate))
                return candidate;
        }
        return Path.Combine(dir, $"{stem}_{Guid.NewGuid():N}{ext}");
    }

    private static void TryKillProcessTree(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Process already exited or handle unavailable.
        }
    }

    private static async Task ObserveAndDrainTasksAsync(params Task?[] tasks)
    {
        for (int i = 0; i < tasks.Length; i++)
        {
            var t = tasks[i];
            if (t is null) continue;
            try
            {
                await t.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // Intentionally observed so disposed streams/processes are never raced by an active reader.
            }
        }
    }

    private static async Task CloseLateScenePreviewWindowAsync(string uniqueTitle, nint[] beforeHwnds)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(3.5))
        {
            try
            {
                nint direct = FindWindow(ScenePopoutWindowClass, uniqueTitle);
                if (direct != 0 && !beforeHwnds.Contains(direct) && IsWindow(direct))
                {
                    PostMessage(direct, 0x0010 /* WM_CLOSE */, 0, 0);
                    return;
                }
                await Task.Delay(120).ConfigureAwait(false);
            }
            catch
            {
                return;
            }
        }
    }

#if WINDOWS10_0_17763_0_OR_GREATER
    private static async Task<BgraFrame> ExtractWithMediaCompositionAsync(
        string fullVideoPath,
        double timestampSeconds,
        int? maxEdgeOrNull,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var file = await StorageFile.GetFileFromPathAsync(fullVideoPath).AsTask(ct).ConfigureAwait(false);
        var clip = await MediaClip.CreateFromFileAsync(file).AsTask(ct).ConfigureAwait(false);
        var props = clip.GetVideoEncodingProperties();
        if (props.Width == 0 || props.Height == 0)
            throw new InvalidDataException("Video stream has invalid dimensions.");

        var composition = new MediaComposition();
        composition.Clips.Add(clip);
        try
        {
            return await ExtractSingleCompositionFrameAsync(composition, clip, props, timestampSeconds, maxEdgeOrNull, ct)
                .ConfigureAwait(false);
        }
        finally
        {
            try { composition.Clips.Clear(); } catch { }
        }
    }

    private static async Task<BgraFrame> ExtractSingleCompositionFrameAsync(
        MediaComposition composition,
        MediaClip clip,
        Windows.Media.MediaProperties.VideoEncodingProperties props,
        double timestampSeconds,
        int? maxEdgeOrNull,
        CancellationToken ct)
    {
        double maxValidSec = Math.Max(0.0, clip.OriginalDuration.TotalSeconds - 0.05);
        var at = TimeSpan.FromSeconds(Math.Clamp(timestampSeconds, 0.0, maxValidSec));

        int w = (int)props.Width;
        int h = (int)props.Height;
        if (maxEdgeOrNull is > 0)
        {
            int longest = Math.Max(w, h);
            if (longest > maxEdgeOrNull.Value)
            {
                double s = (double)maxEdgeOrNull.Value / longest;
                w = Math.Max(1, (int)Math.Round(w * s));
                h = Math.Max(1, (int)Math.Round(h * s));
            }
        }

        ct.ThrowIfCancellationRequested();
        using var thumbStream = await composition
            .GetThumbnailAsync(at, w, h, VideoFramePrecision.NearestFrame)
            .AsTask(ct)
            .ConfigureAwait(false);
        uint size = checked((uint)thumbStream.Size);
        if (size == 0)
            throw new InvalidDataException("Windows MediaComposition returned an empty video thumbnail stream.");

        byte[] encoded = new byte[size];
        using (var inputStream = thumbStream.GetInputStreamAt(0))
        using (var reader = new DataReader(inputStream))
        {
            await reader.LoadAsync(size).AsTask(ct).ConfigureAwait(false);
            reader.ReadBytes(encoded);
        }

        if (!WicImageCodec.TryDecodeImageBytesToBgra(encoded, encoded.Length, maxEdgeOrNull: null, out var frame))
            throw new InvalidDataException("Failed to decode MediaComposition video frame.");
        return frame;
    }
#endif

    // =========================================================================
    // Win32 Window Snapshot & PrintWindow Capture (Scene Pop-out)
    // =========================================================================

    private static List<ScenePreviewWindowInfo> SnapshotScenePreviewWindows()
    {
        var list = new List<ScenePreviewWindowInfo>();
        var classBuf = new StringBuilder(128);
        var titleBuf = new StringBuilder(256);

        EnumWindows((hwnd, _) =>
        {
            classBuf.Clear();
            int clsLen = GetClassName(hwnd, classBuf, classBuf.Capacity);
            if (clsLen <= 0) return true;
            string cls = classBuf.ToString();
            if (!string.Equals(cls, ScenePopoutWindowClass, StringComparison.OrdinalIgnoreCase))
                return true;

            titleBuf.Clear();
            _ = GetWindowText(hwnd, titleBuf, titleBuf.Capacity);
            list.Add(new ScenePreviewWindowInfo(hwnd, cls, titleBuf.ToString()));
            return true;
        }, 0);

        return list;
    }

    private static BgraFrame? TryCaptureWindowClientBgra(nint hwnd)
    {
        if (!GetClientRect(hwnd, out var rect))
            return null;
        int w = rect.Right - rect.Left;
        int h = rect.Bottom - rect.Top;
        if (w < 64 || h < 64 || w > MaxCustomDimension || h > MaxCustomDimension)
            return null;

        var info = new BitmapInfoHeader
        {
            Size = 40,
            Width = w,
            Height = -h, // top-down DIB
            Planes = 1,
            BitCount = 32
        };

        nint dc = CreateCompatibleDC(0);
        if (dc == 0) throw new Win32Exception();
        nint dib = 0;
        nint prev = 0;
        try
        {
            dib = CreateDIBSection(dc, ref info, 0, out nint pixelPtr, 0, 0);
            if (dib == 0 || pixelPtr == 0) throw new Win32Exception();
            prev = SelectObject(dc, dib);

            // PW_CLIENTONLY (1) | PW_RENDERFULLCONTENT (2) = 3; fall back to PW_RENDERFULLCONTENT (2).
            if (!PrintWindow(hwnd, dc, 3) && !PrintWindow(hwnd, dc, 2))
                return null;
            GdiFlush();

            byte[] pixels = new byte[checked(w * h * 4)];
            Marshal.Copy(pixelPtr, pixels, 0, pixels.Length);

            int minLuma = 765;
            int maxLuma = 0;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                pixels[i + 3] = 255;
                int luma = pixels[i] + pixels[i + 1] + pixels[i + 2];
                if (luma < minLuma) minLuma = luma;
                if (luma > maxLuma) maxLuma = luma;
            }

            // Reject uniformly solid/black uninitialized frames while loading.
            if (maxLuma - minLuma < 16)
                return null;

            return new BgraFrame(w, h, pixels);
        }
        finally
        {
            if (prev != 0) SelectObject(dc, prev);
            if (dib != 0) DeleteObject(dib);
            DeleteDC(dc);
        }
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRect { internal int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, Size = 40)]
    private struct BitmapInfoHeader
    {
        internal uint Size;
        internal int Width;
        internal int Height;
        internal ushort Planes;
        internal ushort BitCount;
    }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindow(string cls, string name);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hWnd);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint h, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint h, out WinRect rect);
    [DllImport("user32.dll")] private static extern bool PrintWindow(nint h, nint dc, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool PostMessage(nint h, uint msg, nuint wp, nint lp);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, ref BitmapInfoHeader bmi, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint value);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint value);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
}

/// <summary>
/// Native Windows Imaging Component (WIC) COM codec providing high-quality Fant scaling,
/// image decoding, and PNG / JPEG (Q95) / WebP encoding with zero external NuGet dependencies.
/// Works identically in both net10.0-windows tests and net10.0-windows10.0.19041.0 WinUI runtime.
/// </summary>
internal static class WicImageCodec
{
    private static readonly Guid ClsidWicImagingFactory = new("cacaf262-9370-4615-a13b-9f5539da4c0a");
    private static readonly Guid GuidPixelFormat32bppBgra = new("6fddc324-4e03-4bfe-b185-3d77768dc90f");
    private static readonly Guid GuidPixelFormat24bppBgr = new("6fddc324-4e03-4bfe-b185-3d77768dc90c");
    private static readonly Guid GuidContainerFormatPng = new("1b7cfaf4-713f-473c-bbcd-6137425faeaf");
    private static readonly Guid GuidContainerFormatJpeg = new("19e4a5aa-5662-4fc5-a0c0-1758028e1057");
    private static readonly Guid GuidContainerFormatWebp = new("e094b0e2-67f2-45b3-b0ea-115337ca7cf3");

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const int WicDecodeMetadataCacheOnLoad = 1;
    private const int WicBitmapEncoderNoCache = 2;
    private const int WicBitmapInterpolationModeFant = 3;
    private const float JpegQuality = 0.95f;

    internal static bool TryProbeImageDimensions(string filePath, out int width, out int height)
    {
        width = 0;
        height = 0;
        IWICImagingFactory? factory = null;
        IWICBitmapDecoder? decoder = null;
        IWICBitmapFrameDecode? frame = null;
        try
        {
            factory = CreateFactory();
            factory.CreateDecoderFromFilename(filePath, IntPtr.Zero, GenericRead, WicDecodeMetadataCacheOnLoad, out decoder);
            decoder.GetFrame(0, out frame);
            frame.GetSize(out uint w, out uint h);
            if (w == 0 || h == 0) return false;
            width = (int)w;
            height = (int)h;
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"WIC decode/probe failed: {ex.Message}");
            return false;
        }
        finally
        {
            ReleaseCom(frame);
            ReleaseCom(decoder);
            ReleaseCom(factory);
        }
    }

    internal static bool TryDecodeImageBytesToBgra(byte[]? imageBytes, int? maxEdgeOrNull, out BgraFrame frame)
    {
        if (imageBytes is null || imageBytes.Length == 0)
        {
            frame = new BgraFrame(0, 0, []);
            return false;
        }
        return TryDecodeImageBytesToBgra(imageBytes, imageBytes.Length, maxEdgeOrNull, out frame);
    }

    internal static bool TryDecodeImageBytesToBgra(ReadOnlySpan<byte> imageBytes, int? maxEdgeOrNull, out BgraFrame frame)
    {
        if (imageBytes.IsEmpty)
        {
            frame = new BgraFrame(0, 0, []);
            return false;
        }
        byte[] rented = System.Buffers.ArrayPool<byte>.Shared.Rent(imageBytes.Length);
        try
        {
            imageBytes.CopyTo(rented);
            return TryDecodeImageBytesToBgra(rented, imageBytes.Length, maxEdgeOrNull, out frame);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal static bool TryDecodeImageBytesToBgra(byte[] imageBytes, int length, int? maxEdgeOrNull, out BgraFrame frame)
    {
        frame = new BgraFrame(0, 0, []);
        if (imageBytes is null || length <= 0 || length > imageBytes.Length) return false;

        GCHandle pin = GCHandle.Alloc(imageBytes, GCHandleType.Pinned);
        IWICImagingFactory? factory = null;
        IWICStream? stream = null;
        IWICBitmapDecoder? decoder = null;
        IWICBitmapFrameDecode? frameDecode = null;
        IWICFormatConverter? converter = null;
        IWICBitmapScaler? scaler = null;

        try
        {
            factory = CreateFactory();
            factory.CreateStream(out stream);
            stream.InitializeFromMemory(pin.AddrOfPinnedObject(), (uint)length);
            factory.CreateDecoderFromStream(stream, IntPtr.Zero, WicDecodeMetadataCacheOnLoad, out decoder);
            decoder.GetFrame(0, out frameDecode);
            frameDecode.GetSize(out uint srcW, out uint srcH);
            if (srcW == 0 || srcH == 0 || srcW > 16384 || srcH > 16384)
                return false;

            IWICBitmapSource current = (IWICBitmapSource)frameDecode;
            int outW = (int)srcW;
            int outH = (int)srcH;

            if (maxEdgeOrNull is > 0)
            {
                int longest = Math.Max(outW, outH);
                if (longest > maxEdgeOrNull.Value)
                {
                    double scale = (double)maxEdgeOrNull.Value / longest;
                    outW = Math.Max(1, (int)Math.Round(outW * scale));
                    outH = Math.Max(1, (int)Math.Round(outH * scale));
                    factory.CreateBitmapScaler(out scaler);
                    scaler.Initialize(current, (uint)outW, (uint)outH, WicBitmapInterpolationModeFant);
                    current = (IWICBitmapSource)scaler;
                }
            }

            factory.CreateFormatConverter(out converter);
            Guid targetFmt = GuidPixelFormat32bppBgra;
            converter.Initialize(current, ref targetFmt, 0, IntPtr.Zero, 0.0, 0);

            int stride = checked(outW * 4);
            byte[] pixels = new byte[checked(stride * outH)];
            converter.CopyPixels(IntPtr.Zero, (uint)stride, (uint)pixels.Length, pixels);
            frame = new BgraFrame(outW, outH, pixels);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"WIC decode/probe failed: {ex.Message}");
            return false;
        }
        finally
        {
            ReleaseCom(converter);
            ReleaseCom(scaler);
            ReleaseCom(frameDecode);
            ReleaseCom(decoder);
            ReleaseCom(stream);
            ReleaseCom(factory);
            if (pin.IsAllocated) pin.Free();
        }
    }

    internal static byte[] ScaleBgraFant(byte[] bgraPixels, int srcWidth, int srcHeight, int dstWidth, int dstHeight)
    {
        if (srcWidth == dstWidth && srcHeight == dstHeight)
            return bgraPixels.ToArray();

        IWICImagingFactory? factory = null;
        IWICBitmap? bitmap = null;
        IWICBitmapScaler? scaler = null;
        try
        {
            factory = CreateFactory();
            Guid fmt = GuidPixelFormat32bppBgra;
            uint srcStride = checked((uint)(srcWidth * 4));
            factory.CreateBitmapFromMemory(
                (uint)srcWidth, (uint)srcHeight, ref fmt, srcStride, (uint)bgraPixels.Length, bgraPixels, out bitmap);

            factory.CreateBitmapScaler(out scaler);
            scaler.Initialize((IWICBitmapSource)bitmap, (uint)dstWidth, (uint)dstHeight, WicBitmapInterpolationModeFant);

            int dstStride = checked(dstWidth * 4);
            byte[] scaled = new byte[checked(dstStride * dstHeight)];
            scaler.CopyPixels(IntPtr.Zero, (uint)dstStride, (uint)scaled.Length, scaled);
            return scaled;
        }
        finally
        {
            ReleaseCom(scaler);
            ReleaseCom(bitmap);
            ReleaseCom(factory);
        }
    }

    internal static void EncodeBgraToFileAtomically(
        byte[] bgraPixels,
        int srcWidth,
        int srcHeight,
        int targetWidth,
        int targetHeight,
        ExportImageFormat format,
        string targetPath,
        out bool fellBackFromWebpToPng)
    {
        fellBackFromWebpToPng = false;
        string fullTarget = Path.GetFullPath(targetPath);
        string dir = Path.GetDirectoryName(fullTarget)!;
        Directory.CreateDirectory(dir);
        string tempPath = Path.Combine(dir, $".{Path.GetFileName(fullTarget)}.{Guid.NewGuid():N}.tmp");

        try
        {
            EncodeBgraToPath(bgraPixels, srcWidth, srcHeight, targetWidth, targetHeight, format, tempPath, out fellBackFromWebpToPng);
            File.Move(tempPath, fullTarget, overwrite: true);
        }
        catch
        {
            PkgTexUnpacker.TryDeleteQuietly(tempPath);
            throw;
        }
    }

    private static void EncodeBgraToPath(
        byte[] bgraPixels,
        int srcWidth,
        int srcHeight,
        int targetWidth,
        int targetHeight,
        ExportImageFormat format,
        string outputPath,
        out bool fellBackFromWebpToPng)
    {
        fellBackFromWebpToPng = false;
        IWICImagingFactory? factory = null;
        IWICBitmap? sourceBitmap = null;
        IWICBitmapScaler? scaler = null;
        IWICFormatConverter? converter = null;
        IWICStream? stream = null;
        IWICBitmapEncoder? encoder = null;
        IWICBitmapFrameEncode? frameEncode = null;
        IPropertyBag2? propBag = null;

        try
        {
            factory = CreateFactory();

            Guid containerGuid = format switch
            {
                ExportImageFormat.Png => GuidContainerFormatPng,
                ExportImageFormat.Jpeg => GuidContainerFormatJpeg,
                ExportImageFormat.Webp => GuidContainerFormatWebp,
                _ => GuidContainerFormatPng
            };

            try
            {
                factory.CreateEncoder(ref containerGuid, IntPtr.Zero, out encoder);
            }
            catch (COMException) when (format == ExportImageFormat.Webp)
            {
                // System lacks WIC WebP encoder extension; cleanly fall back to PNG.
                fellBackFromWebpToPng = true;
                Guid pngGuid = GuidContainerFormatPng;
                factory.CreateEncoder(ref pngGuid, IntPtr.Zero, out encoder);
            }

            factory.CreateStream(out stream);
            stream.InitializeFromFilename(outputPath, GenericWrite);
            encoder.Initialize(stream, WicBitmapEncoderNoCache);
            encoder.CreateNewFrame(out frameEncode, out propBag);

            if (format == ExportImageFormat.Jpeg && !fellBackFromWebpToPng && propBag is not null)
            {
                TrySetJpegQuality(propBag, JpegQuality);
            }

            frameEncode.Initialize(propBag);
            frameEncode.SetSize((uint)targetWidth, (uint)targetHeight);
            frameEncode.SetResolution(96.0, 96.0);

            Guid srcFmt = GuidPixelFormat32bppBgra;
            uint srcStride = checked((uint)(srcWidth * 4));
            factory.CreateBitmapFromMemory(
                (uint)srcWidth, (uint)srcHeight, ref srcFmt, srcStride, (uint)bgraPixels.Length, bgraPixels, out sourceBitmap);

            IWICBitmapSource activeSource = (IWICBitmapSource)sourceBitmap;
            if (targetWidth != srcWidth || targetHeight != srcHeight)
            {
                factory.CreateBitmapScaler(out scaler);
                scaler.Initialize(activeSource, (uint)targetWidth, (uint)targetHeight, WicBitmapInterpolationModeFant);
                activeSource = (IWICBitmapSource)scaler;
            }

            Guid desiredFormat = (format == ExportImageFormat.Jpeg && !fellBackFromWebpToPng)
                ? GuidPixelFormat24bppBgr
                : GuidPixelFormat32bppBgra;
            Guid negotiatedFormat = desiredFormat;
            frameEncode.SetPixelFormat(ref negotiatedFormat);

            if (negotiatedFormat != GuidPixelFormat32bppBgra)
            {
                factory.CreateFormatConverter(out converter);
                converter.Initialize(activeSource, ref negotiatedFormat, 0, IntPtr.Zero, 0.0, 0);
                activeSource = (IWICBitmapSource)converter;
            }

            frameEncode.WriteSource(activeSource, IntPtr.Zero);
            frameEncode.Commit();
            encoder.Commit();
        }
        finally
        {
            ReleaseCom(propBag);
            ReleaseCom(frameEncode);
            ReleaseCom(encoder);
            ReleaseCom(stream);
            ReleaseCom(converter);
            ReleaseCom(scaler);
            ReleaseCom(sourceBitmap);
            ReleaseCom(factory);
        }
    }

    private static void TrySetJpegQuality(IPropertyBag2 propBag, float quality)
    {
        IntPtr namePtr = Marshal.StringToCoTaskMemUni("ImageQuality");
        try
        {
            var bag = new PropBag2
            {
                dwType = 1, // PROPBAG2_TYPE_DATA
                vt = 4,     // VT_R4 (float)
                cfType = 0,
                dwHint = 0,
                pstrName = namePtr,
                clsid = Guid.Empty
            };
            object boxedQuality = quality;
            propBag.Write(1, ref bag, ref boxedQuality);
        }
        catch (COMException ex)
        {
            Debug.WriteLine($"WIC JPEG ImageQuality property skipped: 0x{ex.HResult:X8}");
        }
        finally
        {
            Marshal.FreeCoTaskMem(namePtr);
        }
    }

    private static IWICImagingFactory CreateFactory()
    {
        Type? comType = Type.GetTypeFromCLSID(ClsidWicImagingFactory, throwOnError: true);
        return (IWICImagingFactory)Activator.CreateInstance(comType!)!;
    }

    private static void ReleaseCom(object? comObj)
    {
        if (comObj is not null && Marshal.IsComObject(comObj))
        {
            try { Marshal.FinalReleaseComObject(comObj); }
            catch { /* ignore release failures */ }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropBag2
    {
        public uint dwType;
        public ushort vt;
        public ushort cfType;
        public uint dwHint;
        public IntPtr pstrName;
        public Guid clsid;
    }

    [ComImport, Guid("22F55882-280B-11d0-A8A9-00A0C90C2004"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyBag2
    {
        void Read(uint cProperties, ref PropBag2 pPropBag, IntPtr pErrLog, [Out] object[] pvarValue, [Out] int[] phrError);
        void Write(uint cProperties, ref PropBag2 pPropBag, [In, MarshalAs(UnmanagedType.Struct)] ref object pvarValue);
    }

    [ComImport, Guid("00000120-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapSource
    {
        void GetSize(out uint puiWidth, out uint puiHeight);
        void GetPixelFormat(out Guid pPixelFormat);
        void GetResolution(out double pDpiX, out double pDpiY);
        void CopyPalette(IntPtr pIPalette);
        void CopyPixels(IntPtr prc, uint cbStride, uint cbBufferSize, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] byte[] pbBuffer);
    }

    [ComImport, Guid("00000121-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmap
    {
        void GetSize(out uint puiWidth, out uint puiHeight);
        void GetPixelFormat(out Guid pPixelFormat);
        void GetResolution(out double pDpiX, out double pDpiY);
        void CopyPalette(IntPtr pIPalette);
        void CopyPixels(IntPtr prc, uint cbStride, uint cbBufferSize, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] byte[] pbBuffer);
    }

    [ComImport, Guid("3B16811B-6A43-4ec9-A813-3D930C13B940"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapFrameDecode
    {
        void GetSize(out uint puiWidth, out uint puiHeight);
        void GetPixelFormat(out Guid pPixelFormat);
        void GetResolution(out double pDpiX, out double pDpiY);
        void CopyPalette(IntPtr pIPalette);
        void CopyPixels(IntPtr prc, uint cbStride, uint cbBufferSize, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] byte[] pbBuffer);
        void GetMetadataQueryReader(out IntPtr ppIMetadataQueryReader);
        void GetColorContexts(uint cCount, IntPtr ppIColorContexts, out uint pcActualCount);
        void GetThumbnail(out IWICBitmapSource ppIThumbnail);
    }

    [ComImport, Guid("00000301-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICFormatConverter
    {
        void GetSize(out uint puiWidth, out uint puiHeight);
        void GetPixelFormat(out Guid pPixelFormat);
        void GetResolution(out double pDpiX, out double pDpiY);
        void CopyPalette(IntPtr pIPalette);
        void CopyPixels(IntPtr prc, uint cbStride, uint cbBufferSize, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] byte[] pbBuffer);
        void Initialize(IWICBitmapSource pISource, ref Guid dstFormat, int dither, IntPtr pIPalette, double alphaThresholdPercent, int paletteTranslate);
    }

    [ComImport, Guid("00000302-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapScaler
    {
        void GetSize(out uint puiWidth, out uint puiHeight);
        void GetPixelFormat(out Guid pPixelFormat);
        void GetResolution(out double pDpiX, out double pDpiY);
        void CopyPalette(IntPtr pIPalette);
        void CopyPixels(IntPtr prc, uint cbStride, uint cbBufferSize, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] byte[] pbBuffer);
        void Initialize(IWICBitmapSource pISource, uint uiWidth, uint uiHeight, int mode);
    }

    [ComImport, Guid("135FF860-22B7-4ddf-B0F6-218F4F299A43"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICStream
    {
        // ISequentialStream (2 methods)
        void Read([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] byte[] pv, uint cb, out uint pcbRead);
        void Write([In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] byte[] pv, uint cb, out uint pcbWritten);
        // IStream (9 methods)
        void Seek(long dlibMove, uint dwOrigin, out ulong plibNewPosition);
        void SetSize(ulong libNewSize);
        void CopyTo(IntPtr pstm, ulong cb, out ulong pcbRead, out ulong pcbWritten);
        void Commit(uint grfCommitFlags);
        void Revert();
        void LockRegion(ulong libOffset, ulong cb, uint dwLockType);
        void UnlockRegion(ulong libOffset, ulong cb, uint dwLockType);
        void Stat(IntPtr pstatstg, uint grfStatFlag);
        void Clone(out IntPtr ppstm);
        // IWICStream (4 methods)
        void InitializeFromIStream(IntPtr pIStream);
        void InitializeFromFilename([MarshalAs(UnmanagedType.LPWStr)] string wzFileName, uint dwDesiredAccess);
        void InitializeFromMemory(IntPtr pbBuffer, uint cbBufferSize);
        void InitializeFromIStreamRegion(IntPtr pIStream, ulong ulOffset, ulong ulMaxSize);
    }

    [ComImport, Guid("9EDDE9E7-8DEE-47ea-99DF-E6FAF2ED44BF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapDecoder
    {
        void QueryCapability(IntPtr pIStream, out uint pdwCapability);
        void Initialize(IntPtr pIStream, int cacheOptions);
        void GetContainerFormat(out Guid pguidContainerFormat);
        void GetDecoderInfo(out IntPtr ppIDecoderInfo);
        void CopyPalette(IntPtr pIPalette);
        void GetMetadataQueryReader(out IntPtr ppIMetadataQueryReader);
        void GetPreview(out IWICBitmapSource ppIBitmapSource);
        void GetColorContexts(uint cCount, IntPtr ppIColorContexts, out uint pcActualCount);
        void GetThumbnail(out IWICBitmapSource ppIThumbnail);
        void GetFrameCount(out uint pCount);
        void GetFrame(uint index, out IWICBitmapFrameDecode ppIBitmapFrame);
    }

    [ComImport, Guid("00000103-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapEncoder
    {
        void Initialize(IWICStream pIStream, int cacheOption);
        void GetContainerFormat(out Guid pguidContainerFormat);
        void GetEncoderInfo(out IntPtr ppIEncoderInfo);
        void SetColorContexts(uint cCount, IntPtr ppIColorContexts);
        void SetPalette(IntPtr pIPalette);
        void SetThumbnail(IWICBitmapSource pIThumbnail);
        void SetPreview(IWICBitmapSource pIPreview);
        void CreateNewFrame(out IWICBitmapFrameEncode ppIFrameEncode, out IPropertyBag2 ppIEncoderOptions);
        void Commit();
        void GetMetadataQueryWriter(out IntPtr ppIMetadataQueryWriter);
    }

    [ComImport, Guid("00000105-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapFrameEncode
    {
        void Initialize(IPropertyBag2? pIEncoderOptions);
        void SetSize(uint uiWidth, uint uiHeight);
        void SetResolution(double dpiX, double dpiY);
        void SetPixelFormat(ref Guid pPixelFormat);
        void SetColorContexts(uint cCount, IntPtr ppIColorContexts);
        void SetPalette(IntPtr pIPalette);
        void SetThumbnail(IWICBitmapSource pIThumbnail);
        void WritePixels(uint lineCount, uint cbStride, uint cbBufferSize, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] byte[] pbPixels);
        void WriteSource(IWICBitmapSource pIBitmapSource, IntPtr prc);
        void Commit();
        void GetMetadataQueryWriter(out IntPtr ppIMetadataQueryWriter);
    }

    [ComImport, Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICImagingFactory
    {
        void CreateDecoderFromFilename([MarshalAs(UnmanagedType.LPWStr)] string wzFilename, IntPtr pguidVendor, uint dwDesiredAccess, int metadataOptions, out IWICBitmapDecoder ppIDecoder);
        void CreateDecoderFromStream(IWICStream pIStream, IntPtr pguidVendor, int metadataOptions, out IWICBitmapDecoder ppIDecoder);
        void CreateDecoderFromFileHandle(IntPtr hFile, IntPtr pguidVendor, int metadataOptions, out IWICBitmapDecoder ppIDecoder);
        void CreateComponentInfo(ref Guid clsidComponent, out IntPtr ppIInfo);
        void CreateDecoder(ref Guid guidContainerFormat, IntPtr pguidVendor, out IWICBitmapDecoder ppIDecoder);
        void CreateEncoder(ref Guid guidContainerFormat, IntPtr pguidVendor, out IWICBitmapEncoder ppIEncoder);
        void CreatePalette(out IntPtr ppIPalette);
        void CreateFormatConverter(out IWICFormatConverter ppIFormatConverter);
        void CreateBitmapScaler(out IWICBitmapScaler ppIBitmapScaler);
        void CreateBitmapClipper(out IntPtr ppIBitmapClipper);
        void CreateBitmapFlipRotator(out IntPtr ppIBitmapFlipRotator);
        void CreateStream(out IWICStream ppIWICStream);
        void CreateColorContext(out IntPtr ppIWICColorContext);
        void CreateColorTransformer(out IntPtr ppIWICColorTransform);
        void CreateBitmap(uint uiWidth, uint uiHeight, ref Guid pixelFormat, int option, out IWICBitmap ppIBitmap);
        void CreateBitmapFromSource(IWICBitmapSource pIBitmapSource, int option, out IWICBitmap ppIBitmap);
        void CreateBitmapFromSourceRect(IWICBitmapSource pIBitmapSource, uint x, uint y, uint width, uint height, out IWICBitmap ppIBitmap);
        void CreateBitmapFromMemory(uint uiWidth, uint uiHeight, ref Guid pixelFormat, uint cbStride, uint cbBufferSize, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 4)] byte[] pbBuffer, out IWICBitmap ppIBitmap);
    }
}
