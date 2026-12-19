using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WallArchivist.Services;

internal enum WallpaperAspectBucket
{
    Unknown = 0,
    Standard16x9 = 1,
    Tall16x10 = 2,
    Ultrawide21x9 = 3,
    Classic4x3OrSquare = 4,
    Portrait = 5
}

internal enum AspectProbeSource
{
    None = 0,
    MediaFileHeader = 1,
    PreviewImageHeader = 2,
    WorkshopTagResolution = 3
}

internal readonly record struct WallpaperAspectInfo(
    WallpaperAspectBucket Bucket,
    int Width,
    int Height,
    double AspectRatio,
    AspectProbeSource Source)
{
    public static readonly WallpaperAspectInfo Unknown = new(WallpaperAspectBucket.Unknown, 0, 0, 0.0, AspectProbeSource.None);
    public bool HasDimensions => Width > 0 && Height > 0;
}

/// <summary>
/// Fast, zero-full-decode wallpaper media &amp; preview aspect-ratio classifier with bounded mtime+size caching.
/// Supports PNG, JPEG, GIF, BMP, WEBP image headers, MP4/MOV tkhd box headers, and Workshop resolution tags.
/// </summary>
internal sealed partial class WallpaperAspectClassifier
{
    internal static readonly WallpaperAspectClassifier Shared = new();

    private const int MaxCacheEntries = 8192;
    private const int MaxJpegScanBytes = 64 * 1024;
    private const int MaxMp4BoxDepth = 6;
    private const int MaxMp4BoxesPerLevel = 256;

    private readonly record struct CacheEntry(long WriteTicks, long Length, WallpaperAspectInfo Info);

    private readonly ConcurrentDictionary<string, CacheEntry> _fileCache = new(StringComparer.OrdinalIgnoreCase);

    public static WallpaperAspectBucket ClassifyRatio(int width, int height)
    {
        if (width <= 0 || height <= 0) return WallpaperAspectBucket.Unknown;
        return ClassifyRatio((double)width / height);
    }

    public static WallpaperAspectBucket ClassifyRatio(double ratio)
    {
        if (!double.IsFinite(ratio) || ratio <= 0.05 || ratio > 20.0)
            return WallpaperAspectBucket.Unknown;

        if (ratio < 0.95) return WallpaperAspectBucket.Portrait;
        if (ratio < 1.52) return WallpaperAspectBucket.Classic4x3OrSquare;
        if (ratio < 1.69) return WallpaperAspectBucket.Tall16x10;
        if (ratio < 2.10) return WallpaperAspectBucket.Standard16x9;
        return WallpaperAspectBucket.Ultrawide21x9;
    }

    public static string GetBucketLabel(WallpaperAspectBucket bucket, bool? englishOverride = null)
    {
        bool en = englishOverride ?? UiText.IsEnglish;
        return bucket switch
        {
            WallpaperAspectBucket.Standard16x9 => en ? "16:9 Widescreen" : "16:9 宽屏",
            WallpaperAspectBucket.Tall16x10 => en ? "16:10 Laptop / Tall" : "16:10 生产力屏",
            WallpaperAspectBucket.Ultrawide21x9 => en ? "21:9+ Ultrawide" : "21:9 超宽带鱼屏",
            WallpaperAspectBucket.Classic4x3OrSquare => en ? "4:3 / Square" : "4:3 / 方屏",
            WallpaperAspectBucket.Portrait => en ? "Portrait (Vertical)" : "竖屏壁纸",
            _ => en ? "Unknown Aspect" : "未知比例"
        };
    }

    public WallpaperAspectInfo Classify(WallpaperInfo wallpaper)
    {
        if (wallpaper is null) return WallpaperAspectInfo.Unknown;

        // 1. Prefer real underlying media file (image or mp4/mov) from project.json when available.
        if (!string.IsNullOrWhiteSpace(wallpaper.ProjectJsonPath) && File.Exists(wallpaper.ProjectJsonPath))
        {
            string? mediaPath = TryResolveProjectMediaPath(wallpaper.ProjectJsonPath);
            if (!string.IsNullOrWhiteSpace(mediaPath))
            {
                var mediaInfo = ProbeFileCached(mediaPath, AspectProbeSource.MediaFileHeader);
                if (mediaInfo.Bucket != WallpaperAspectBucket.Unknown)
                    return mediaInfo;
            }
        }

        // 2. Probe preview image header (fast, zero full decode).
        WallpaperAspectInfo previewInfo = WallpaperAspectInfo.Unknown;
        string? previewPath = wallpaper.PreviewPath;
        if (string.IsNullOrWhiteSpace(previewPath) && !string.IsNullOrWhiteSpace(wallpaper.ProjectJsonPath))
        {
            string? dir = Path.GetDirectoryName(wallpaper.ProjectJsonPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                foreach (string candidate in new[] { "preview.jpg", "preview.png", "preview.gif", "preview.webp" })
                {
                    string full = Path.Combine(dir, candidate);
                    if (File.Exists(full)) { previewPath = full; break; }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(previewPath) && File.Exists(previewPath))
            previewInfo = ProbeFileCached(previewPath, AspectProbeSource.PreviewImageHeader);

        // Steam Workshop often stores 1:1 square thumbnails (e.g. 512x512) even for 16:9 / 21:9 scene wallpapers.
        // When preview is near-square, prefer explicit resolution/aspect tags from Workshop metadata if present.
        bool previewIsNearSquare = previewInfo.HasDimensions && Math.Abs(previewInfo.AspectRatio - 1.0) < 0.06;
        if (!previewInfo.HasDimensions || previewIsNearSquare)
        {
            if (TryClassifyFromTags(wallpaper.WorkshopTags, out var tagInfo))
                return tagInfo;
        }

        return previewInfo;
    }

    public Dictionary<WallpaperAspectBucket, int> SummarizeBuckets(IEnumerable<WallpaperInfo> wallpapers)
    {
        var counts = new Dictionary<WallpaperAspectBucket, int>();
        foreach (var w in wallpapers)
        {
            var bucket = Classify(w).Bucket;
            counts[bucket] = counts.TryGetValue(bucket, out int cur) ? cur + 1 : 1;
        }
        return counts;
    }

    public void ClearCache() => _fileCache.Clear();

    public WallpaperAspectInfo ProbeFileCached(string filePath, AspectProbeSource source = AspectProbeSource.PreviewImageHeader)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return WallpaperAspectInfo.Unknown;
        try
        {
            var fi = new FileInfo(filePath);
            if (!fi.Exists || fi.Length < 10) return WallpaperAspectInfo.Unknown;
            long ticks = fi.LastWriteTimeUtc.Ticks;
            long len = fi.Length;

            if (_fileCache.TryGetValue(filePath, out var cached)
                && cached.WriteTicks == ticks && cached.Length == len)
            {
                return cached.Info;
            }

            WallpaperAspectInfo info = WallpaperAspectInfo.Unknown;
            string ext = fi.Extension.ToLowerInvariant();
            if (ext is ".mp4" or ".m4v" or ".mov")
            {
                if (TryProbeMp4Dimensions(filePath, out int vw, out int vh))
                    info = BuildInfo(vw, vh, AspectProbeSource.MediaFileHeader);
            }
            else if (TryProbeImageDimensions(filePath, out int iw, out int ih))
            {
                info = BuildInfo(iw, ih, source);
            }

            if (_fileCache.Count >= MaxCacheEntries)
                _fileCache.Clear();
            _fileCache[filePath] = new CacheEntry(ticks, len, info);
            return info;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return WallpaperAspectInfo.Unknown;
        }
    }

    /// <summary>
    /// Fast header-only image dimension probe for PNG, JPEG, GIF, BMP, and WEBP.
    /// Reads only file headers without decoding pixel payloads.
    /// </summary>
    public static bool TryProbeImageDimensions(string filePath, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return false;

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return TryProbeImageDimensions(fs, out width, out height);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public static bool TryProbeImageDimensions(Stream stream, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (!stream.CanRead) return false;

        Span<byte> header = stackalloc byte[32];
        int read = ReadExactOrAvailable(stream, header);
        if (read < 10) return false;

        // PNG: 89 50 4E 47 0D 0A 1A 0A, IHDR width/height at [16..24]
        if (read >= 24
            && header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47
            && header[4] == 0x0D && header[5] == 0x0A && header[6] == 0x1A && header[7] == 0x0A)
        {
            int w = (int)BinaryPrimitives.ReadUInt32BigEndian(header[16..20]);
            int h = (int)BinaryPrimitives.ReadUInt32BigEndian(header[20..24]);
            return ValidateDimensions(w, h, out width, out height);
        }

        // GIF: "GIF87a" or "GIF89a", width/height at [6..10] LE
        if (header[0] == (byte)'G' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'8'
            && (header[4] == (byte)'7' || header[4] == (byte)'9') && header[5] == (byte)'a')
        {
            int w = BinaryPrimitives.ReadUInt16LittleEndian(header[6..8]);
            int h = BinaryPrimitives.ReadUInt16LittleEndian(header[8..10]);
            return ValidateDimensions(w, h, out width, out height);
        }

        // BMP: "BM", DIB header size at [14..18]
        if (read >= 26 && header[0] == (byte)'B' && header[1] == (byte)'M')
        {
            uint dibSize = BinaryPrimitives.ReadUInt32LittleEndian(header[14..18]);
            if (dibSize == 12)
            {
                int w = BinaryPrimitives.ReadUInt16LittleEndian(header[18..20]);
                int h = BinaryPrimitives.ReadUInt16LittleEndian(header[20..22]);
                return ValidateDimensions(w, h, out width, out height);
            }
            if (dibSize >= 40)
            {
                int w = BinaryPrimitives.ReadInt32LittleEndian(header[18..22]);
                int rawH = BinaryPrimitives.ReadInt32LittleEndian(header[22..26]);
                int h = rawH == int.MinValue ? 0 : Math.Abs(rawH);
                return ValidateDimensions(w, h, out width, out height);
            }
        }

        // WEBP: "RIFF" .... "WEBP"
        if (read >= 30
            && header[0] == (byte)'R' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'F'
            && header[8] == (byte)'W' && header[9] == (byte)'E' && header[10] == (byte)'B' && header[11] == (byte)'P')
        {
            // VP8X extended
            if (header[12] == (byte)'V' && header[13] == (byte)'P' && header[14] == (byte)'8' && header[15] == (byte)'X')
            {
                int w = 1 + (header[24] | (header[25] << 8) | (header[26] << 16));
                int h = 1 + (header[27] | (header[28] << 8) | (header[29] << 16));
                return ValidateDimensions(w, h, out width, out height);
            }
            // VP8L lossless
            if (header[12] == (byte)'V' && header[13] == (byte)'P' && header[14] == (byte)'8' && header[15] == (byte)'L'
                && header[20] == 0x2F)
            {
                uint bits = BinaryPrimitives.ReadUInt32LittleEndian(header[21..25]);
                int w = (int)(bits & 0x3FFF) + 1;
                int h = (int)((bits >> 14) & 0x3FFF) + 1;
                return ValidateDimensions(w, h, out width, out height);
            }
            // VP8 lossy
            if (header[12] == (byte)'V' && header[13] == (byte)'P' && header[14] == (byte)'8' && header[15] == (byte)' '
                && header[23] == 0x9D && header[24] == 0x01 && header[25] == 0x2A)
            {
                int w = BinaryPrimitives.ReadUInt16LittleEndian(header[26..28]) & 0x3FFF;
                int h = BinaryPrimitives.ReadUInt16LittleEndian(header[28..30]) & 0x3FFF;
                return ValidateDimensions(w, h, out width, out height);
            }
        }

        // JPEG: FF D8
        if (header[0] == 0xFF && header[1] == 0xD8)
        {
            if (stream.CanSeek)
            {
                stream.Position = 2;
                return TryProbeJpegMarkers(stream, out width, out height);
            }
        }

        return false;
    }

    /// <summary>
    /// Fast ISO BMFF box-header scan (moov -> trak -> tkhd) for MP4/MOV video dimensions without decoding frames.
    /// </summary>
    public static bool TryProbeMp4Dimensions(string filePath, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return false;

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return TryScanMp4Container(fs, 0, fs.Length, depth: 0, out width, out height);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public static bool TryClassifyFromTags(IReadOnlyList<string>? tags, out WallpaperAspectInfo info)
    {
        info = WallpaperAspectInfo.Unknown;
        if (tags is null || tags.Count == 0) return false;

        // First look for explicit WxH resolution tags (e.g. "3840 x 2160", "2560x1600", "1080x1920").
        foreach (string tag in tags)
        {
            if (string.IsNullOrWhiteSpace(tag)) continue;
            var match = ResolutionTagRegex().Match(tag);
            if (match.Success
                && int.TryParse(match.Groups["w"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int w)
                && int.TryParse(match.Groups["h"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int h)
                && w is >= 160 and <= 32768 && h is >= 160 and <= 32768)
            {
                info = BuildInfo(w, h, AspectProbeSource.WorkshopTagResolution);
                return true;
            }
        }

        // Next look for named aspect tags used by Steam Workshop.
        foreach (string tag in tags)
        {
            if (string.IsNullOrWhiteSpace(tag)) continue;
            string t = tag.Trim().ToLowerInvariant();
            if (t.Contains("ultrawide") || t.Contains("dual") || t.Contains("triple") || t.Contains("21:9") || t.Contains("32:9"))
            {
                info = new WallpaperAspectInfo(WallpaperAspectBucket.Ultrawide21x9, 0, 0, 21.0 / 9.0, AspectProbeSource.WorkshopTagResolution);
                return true;
            }
            if (t.Contains("portrait") || t.Contains("vertical") || t.Contains("mobile") || t.Contains("phone") || t.Contains("9:16"))
            {
                info = new WallpaperAspectInfo(WallpaperAspectBucket.Portrait, 0, 0, 9.0 / 16.0, AspectProbeSource.WorkshopTagResolution);
                return true;
            }
            if (t.Contains("16:10"))
            {
                info = new WallpaperAspectInfo(WallpaperAspectBucket.Tall16x10, 0, 0, 16.0 / 10.0, AspectProbeSource.WorkshopTagResolution);
                return true;
            }
            if (t.Contains("4k") || t.Contains("1080p") || t.Contains("1440p") || t.Contains("16:9"))
            {
                info = new WallpaperAspectInfo(WallpaperAspectBucket.Standard16x9, 0, 0, 16.0 / 9.0, AspectProbeSource.WorkshopTagResolution);
                return true;
            }
        }

        return false;
    }

    private static WallpaperAspectInfo BuildInfo(int width, int height, AspectProbeSource source)
    {
        double ratio = (double)width / height;
        return new WallpaperAspectInfo(ClassifyRatio(ratio), width, height, ratio, source);
    }

    private static string? TryResolveProjectMediaPath(string projectJsonPath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(projectJsonPath);
            if (string.IsNullOrWhiteSpace(dir)) return null;
            using var fs = File.OpenRead(projectJsonPath);
            using var doc = JsonDocument.Parse(fs);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!doc.RootElement.TryGetProperty("file", out var fileProp) || fileProp.ValueKind != JsonValueKind.String)
                return null;

            string? rel = fileProp.GetString();
            if (string.IsNullOrWhiteSpace(rel) || Path.IsPathRooted(rel)) return null;
            string ext = Path.GetExtension(rel).ToLowerInvariant();
            if (ext is not (".mp4" or ".m4v" or ".mov" or ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".gif"))
                return null;

            string fullDir = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            string fullCandidate = Path.GetFullPath(Path.Combine(fullDir, rel));
            return fullCandidate.StartsWith(fullDir, StringComparison.OrdinalIgnoreCase) && File.Exists(fullCandidate)
                ? fullCandidate : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool TryProbeJpegMarkers(Stream stream, out int width, out int height)
    {
        width = 0;
        height = 0;
        Span<byte> buf = stackalloc byte[8];
        long startPos = stream.Position;

        while (stream.Position - startPos < MaxJpegScanBytes)
        {
            int b = stream.ReadByte();
            if (b < 0) return false;
            if (b != 0xFF) continue;

            int marker;
            do { marker = stream.ReadByte(); }
            while (marker == 0xFF);
            if (marker < 0) return false;

            // Standalone markers with no payload length
            if (marker is 0x00 or 0x01 or (>= 0xD0 and <= 0xD9))
            {
                if (marker == 0xD9) return false; // EOI
                continue;
            }
            if (marker == 0xDA) return false; // SOS (image scan begins)

            if (ReadExactOrAvailable(stream, buf[..2]) < 2) return false;
            int segLen = BinaryPrimitives.ReadUInt16BigEndian(buf[..2]);
            if (segLen < 2) return false;

            // SOF0..SOF15 excluding DHT (0xC4), JPG (0xC8), DAC (0xCC)
            if (marker is >= 0xC0 and <= 0xCF && marker is not (0xC4 or 0xC8 or 0xCC))
            {
                if (segLen < 7 || ReadExactOrAvailable(stream, buf[..5]) < 5) return false;
                int h = BinaryPrimitives.ReadUInt16BigEndian(buf[1..3]);
                int w = BinaryPrimitives.ReadUInt16BigEndian(buf[3..5]);
                return ValidateDimensions(w, h, out width, out height);
            }

            long nextPos = stream.Position + (segLen - 2);
            if (nextPos >= stream.Length) return false;
            stream.Position = nextPos;
        }

        return false;
    }

    private static bool TryScanMp4Container(Stream stream, long start, long end, int depth, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (depth > MaxMp4BoxDepth || start >= end) return false;

        Span<byte> hdr = stackalloc byte[16];
        long pos = start;
        int boxes = 0;

        while (pos + 8 <= end && boxes++ < MaxMp4BoxesPerLevel)
        {
            stream.Position = pos;
            if (ReadExactOrAvailable(stream, hdr[..8]) < 8) return false;
            long boxSize = BinaryPrimitives.ReadUInt32BigEndian(hdr[..4]);
            uint boxType = BinaryPrimitives.ReadUInt32BigEndian(hdr[4..8]);
            long headerLen = 8;

            if (boxSize == 1)
            {
                if (pos + 16 > end || ReadExactOrAvailable(stream, hdr[8..16]) < 8) return false;
                boxSize = (long)BinaryPrimitives.ReadUInt64BigEndian(hdr[8..16]);
                headerLen = 16;
            }
            else if (boxSize == 0)
            {
                boxSize = end - pos;
            }

            if (boxSize < headerLen || pos + boxSize > end) return false;

            long payloadStart = pos + headerLen;
            long payloadEnd = pos + boxSize;

            // Container boxes: moov (0x6D6F6F76), trak (0x7472616B)
            if (boxType is 0x6D6F6F76 or 0x7472616B)
            {
                if (TryScanMp4Container(stream, payloadStart, payloadEnd, depth + 1, out width, out height))
                    return true;
            }
            // Track header box: tkhd (0x746B6864) — last 8 bytes are 16.16 fixed-point width & height
            else if (boxType == 0x746B6864 && (payloadEnd - payloadStart) >= 84)
            {
                stream.Position = payloadStart;
                int version = stream.ReadByte();
                long dimsOffset = version == 1 ? payloadStart + 88 : payloadStart + 76;
                if (dimsOffset + 8 <= payloadEnd)
                {
                    stream.Position = dimsOffset;
                    if (ReadExactOrAvailable(stream, hdr[..8]) == 8)
                    {
                        int w = BinaryPrimitives.ReadUInt16BigEndian(hdr[..2]);
                        int h = BinaryPrimitives.ReadUInt16BigEndian(hdr[4..6]);
                        if (ValidateDimensions(w, h, out width, out height))
                            return true;
                    }
                }
            }

            pos = payloadEnd;
        }

        return false;
    }

    private static int ReadExactOrAvailable(Stream stream, Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = stream.Read(buffer[total..]);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    private static bool ValidateDimensions(int w, int h, out int width, out int height)
    {
        if (w is > 0 and <= 65536 && h is > 0 and <= 65536)
        {
            width = w;
            height = h;
            return true;
        }
        width = 0;
        height = 0;
        return false;
    }

    [GeneratedRegex(@"(?<!\d)(?<w>\d{3,5})\s*[xX×]\s*(?<h>\d{3,5})(?!\d)")]
    private static partial Regex ResolutionTagRegex();
}
