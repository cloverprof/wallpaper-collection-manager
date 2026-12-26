using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace WallArchivist.Services;

public enum PkgEntryCategory
{
    Texture,
    Image,
    Audio,
    Video,
    Other
}

public enum TexPixelFormat
{
    Unknown = -1,
    Rgba8888 = 0,
    Dxt5 = 4,
    Dxt3 = 6,
    Dxt1 = 7,
    Rg88 = 8,
    R8 = 9
}

public enum TexContainerFormat
{
    Raw = -1,
    Bmp = 0,
    Jpeg = 2,
    Png = 13,
    Gif = 25,
    Webp = 34,
    Mp4 = 35
}

public sealed record TexMetadata(
    string VersionMagic,
    int ContainerVersion,
    TexPixelFormat Format,
    TexContainerFormat EmbeddedFormat,
    uint Flags,
    int TextureWidth,
    int TextureHeight,
    int ImageWidth,
    int ImageHeight,
    int ImageCount,
    int MipmapCount,
    bool IsLz4Compressed,
    bool IsVideoTexture);

public sealed record PkgEntryInfo(
    string FullPath,
    string FileName,
    string Extension,
    PkgEntryCategory Category,
    long AbsoluteOffset,
    int Length,
    int? Width,
    int? Height,
    TexMetadata? TexInfo);

public sealed record PkgPackageInfo(
    string PackagePath,
    string VersionMagic,
    long FileSizeBytes,
    IReadOnlyList<PkgEntryInfo> Entries);

public sealed record DecodedTexResult(
    TexMetadata Metadata,
    int Width,
    int Height,
    byte[]? BgraPixels,
    byte[]? EmbeddedContainerBytes,
    string SuggestedExtension);

public sealed record PkgExtractProgress(
    int CompletedCount,
    int TotalCount,
    string CurrentEntryPath);

public sealed record PkgExtractResult(
    int ExtractedCount,
    int FailedCount,
    IReadOnlyList<string> OutputFiles,
    IReadOnlyList<string> Errors);

/// <summary>
/// Pure C# Wallpaper Engine .pkg/.mpkg archive reader and .tex texture unpacker.
/// Format structures follow MIT-documented Wallpaper Engine PKG (PKGV0001..PKGV0022)
/// and TEX (TEXV/TEXI/TEXB v1..v4) specifications (see docs/Attribution.md).
/// Zero external executables, zero full-archive RAM copies, strict bounds &amp; path validation.
/// </summary>
public static class PkgTexUnpacker
{
    public const int MaxEntryCount = 100_000;
    public const int MaxEntryPathBytes = 4096;
    public const int MaxTexEntryBytes = 256 * 1024 * 1024;
    private const int StreamCopyBufferSize = 64 * 1024;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".webp", ".gif", ".tga", ".ico"
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".wav", ".ogg", ".flac", ".m4a", ".aac", ".opus", ".wma"
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".webm", ".mkv", ".mov", ".avi", ".wmv", ".m4v"
    };

    private static readonly HashSet<string> WindowsReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string? FindPrimaryPackageInDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return null;

        string scenePkg = Path.Combine(directory, "scene.pkg");
        if (File.Exists(scenePkg)) return scenePkg;

        string sceneMpkg = Path.Combine(directory, "scene.mpkg");
        if (File.Exists(sceneMpkg)) return sceneMpkg;

        string? largestPath = null;
        long largestLen = -1;
        try
        {
            foreach (string candidate in Directory.EnumerateFiles(directory, "*.*pkg", SearchOption.TopDirectoryOnly))
            {
                string ext = Path.GetExtension(candidate);
                if (!ext.Equals(".pkg", StringComparison.OrdinalIgnoreCase)
                    && !ext.Equals(".mpkg", StringComparison.OrdinalIgnoreCase))
                    continue;
                long len = new FileInfo(candidate).Length;
                if (len > largestLen)
                {
                    largestLen = len;
                    largestPath = candidate;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        return largestPath;
    }

    /// <summary>
    /// Inspects a .pkg / .mpkg archive without loading entry payloads into RAM.
    /// Rejects corrupt headers, out-of-bounds slices, and path-traversal entry names.
    /// </summary>
    public static PkgPackageInfo InspectPackage(string pkgPath)
    {
        if (string.IsNullOrWhiteSpace(pkgPath))
            throw new ArgumentException("Package path cannot be empty.", nameof(pkgPath));

        string fullPath = Path.GetFullPath(pkgPath);
        using var stream = OpenReadShared(fullPath);
        return InspectPackageStream(stream, fullPath);
    }

    internal static PkgPackageInfo InspectPackageStream(Stream stream, string packagePath = "")
    {
        if (!stream.CanSeek)
            throw new ArgumentException("Package stream must be seekable.", nameof(stream));

        stream.Position = 0;
        long fileLength = stream.Length;
        if (fileLength < 12)
            throw new InvalidDataException("PKG file is too small to contain a valid header.");

        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

        int magicLen = reader.ReadInt32();
        if (magicLen != 8 || stream.Position + magicLen > fileLength)
            throw new InvalidDataException($"Invalid PKG header length: {magicLen}.");

        byte[] magicBytes = reader.ReadBytes(magicLen);
        string magic = Encoding.ASCII.GetString(magicBytes);
        if (!IsValidPkgMagic(magic))
            throw new InvalidDataException($"Unsupported or corrupt PKG header magic: '{magic}'.");

        if (stream.Position + 4 > fileLength)
            throw new InvalidDataException("Unexpected end of PKG while reading entry count.");

        int entryCount = reader.ReadInt32();
        if (entryCount < 0 || entryCount > MaxEntryCount)
            throw new InvalidDataException($"Invalid PKG entry count: {entryCount}.");

        var rawEntries = new List<(string Path, int RelativeOffset, int Length)>(Math.Min(entryCount, 4096));
        for (int i = 0; i < entryCount; i++)
        {
            if (stream.Position + 4 > fileLength)
                throw new InvalidDataException($"Unexpected end of PKG entry table at entry {i}.");

            int pathLen = reader.ReadInt32();
            if (pathLen <= 0 || pathLen > MaxEntryPathBytes || stream.Position + pathLen + 8 > fileLength)
                throw new InvalidDataException($"Invalid PKG entry path length ({pathLen}) at entry {i}.");

            byte[] pathBytes = reader.ReadBytes(pathLen);
            string entryPath = Encoding.UTF8.GetString(pathBytes);
            string normalizedPath = ValidateAndNormalizeEntryPath(entryPath);

            int relOffset = reader.ReadInt32();
            int entryLen = reader.ReadInt32();
            if (relOffset < 0 || entryLen < 0)
                throw new InvalidDataException($"Negative offset/length for PKG entry '{normalizedPath}'.");

            rawEntries.Add((normalizedPath, relOffset, entryLen));
        }

        long dataStart = stream.Position;
        var entries = new List<PkgEntryInfo>(rawEntries.Count);

        for (int i = 0; i < rawEntries.Count; i++)
        {
            var (normalizedPath, relOffset, entryLen) = rawEntries[i];
            if (relOffset > fileLength - dataStart)
                throw new InvalidDataException($"PKG entry '{normalizedPath}' exceeds archive bounds.");
            long absOffset = dataStart + relOffset;
            if (entryLen > fileLength - absOffset)
                throw new InvalidDataException($"PKG entry '{normalizedPath}' exceeds archive bounds.");

            string ext = Path.GetExtension(normalizedPath);
            string fileName = Path.GetFileName(normalizedPath);
            PkgEntryCategory category = ClassifyExtension(ext);

            int? width = null;
            int? height = null;
            TexMetadata? texInfo = null;

            if (category == PkgEntryCategory.Texture && entryLen >= 32)
            {
                texInfo = TexImageDecoder.TryPeekHeader(stream, absOffset, entryLen);
                if (texInfo is not null)
                {
                    width = texInfo.ImageWidth > 0 ? texInfo.ImageWidth : texInfo.TextureWidth;
                    height = texInfo.ImageHeight > 0 ? texInfo.ImageHeight : texInfo.TextureHeight;
                    if (texInfo.IsVideoTexture || texInfo.EmbeddedFormat == TexContainerFormat.Mp4)
                        category = PkgEntryCategory.Video;
                }
            }

            entries.Add(new PkgEntryInfo(
                FullPath: normalizedPath,
                FileName: fileName,
                Extension: ext,
                Category: category,
                AbsoluteOffset: absOffset,
                Length: entryLen,
                Width: width,
                Height: height,
                TexInfo: texInfo));
        }

        return new PkgPackageInfo(packagePath, magic, fileLength, entries);
    }

    /// <summary>
    /// Reads a single entry's raw bytes on demand using shared read access.
    /// </summary>
    public static byte[] ReadEntryBytes(string pkgPath, PkgEntryInfo entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Length < 0 || entry.Length > MaxTexEntryBytes)
            throw new InvalidDataException($"Entry '{entry.FullPath}' size ({entry.Length}) is out of allowed bounds.");

        using var stream = OpenReadShared(pkgPath);
        if (entry.AbsoluteOffset < 0 || entry.Length > stream.Length || entry.AbsoluteOffset > stream.Length - entry.Length)
            throw new InvalidDataException($"Entry '{entry.FullPath}' exceeds archive bounds.");

        stream.Position = entry.AbsoluteOffset;
        byte[] result = new byte[entry.Length];
        stream.ReadExactly(result);
        return result;
    }

    /// <summary>
    /// Decodes a bounded BGRA8 thumbnail for a Texture or Image entry inside a PKG archive.
    /// Returns null for non-visual entries (Audio, Video, MP4 video textures, Other).
    /// </summary>
    public static BgraFrame? DecodeEntryPreviewBgra(string pkgPath, PkgEntryInfo entry, int maxEdge = 320)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Length <= 0 || entry.Length > MaxTexEntryBytes)
            return null;
        if (entry.Category == PkgEntryCategory.Video
            || entry.TexInfo?.IsVideoTexture == true
            || entry.TexInfo?.EmbeddedFormat == TexContainerFormat.Mp4)
        {
            return null;
        }

        int boundedEdge = Math.Clamp(maxEdge, 32, 2048);

        try
        {
            if (entry.Extension.Equals(".tex", StringComparison.OrdinalIgnoreCase))
            {
                using var stream = OpenReadShared(pkgPath);
                return TexImageDecoder.DecodePreviewFromStream(stream, entry.AbsoluteOffset, entry.Length, boundedEdge);
            }

            if (entry.Category == PkgEntryCategory.Image)
            {
                byte[] rented = ArrayPool<byte>.Shared.Rent(entry.Length);
                try
                {
                    using var stream = OpenReadShared(pkgPath);
                    if (entry.AbsoluteOffset < 0 || entry.Length > stream.Length || entry.AbsoluteOffset > stream.Length - entry.Length) return null;
                    stream.Position = entry.AbsoluteOffset;
                    stream.ReadExactly(rented, 0, entry.Length);

                    if (WicImageCodec.TryDecodeImageBytesToBgra(rented.AsSpan(0, entry.Length), boundedEdge, out var frame))
                        return frame;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OverflowException or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }

        return null;
    }

    /// <summary>
    /// Extracts selected entries from a PKG/MPKG archive into <paramref name="outputDir"/>
    /// with safe unique filenames, atomic writes, and optional .tex-to-PNG/native conversion.
    /// </summary>
    public static async Task<PkgExtractResult> ExtractEntriesAsync(
        string pkgPath,
        IReadOnlyList<PkgEntryInfo> selectedEntries,
        string outputDir,
        bool convertTexToPng = true,
        IProgress<PkgExtractProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selectedEntries);
        if (string.IsNullOrWhiteSpace(pkgPath))
            throw new ArgumentException("Package path cannot be empty.", nameof(pkgPath));
        if (string.IsNullOrWhiteSpace(outputDir))
            throw new ArgumentException("Output directory cannot be empty.", nameof(outputDir));

        string fullPkgPath = Path.GetFullPath(pkgPath);
        string fullOutDir = Path.GetFullPath(outputDir);
        Directory.CreateDirectory(fullOutDir);

        return await Task.Run(() =>
        {
            var outputFiles = new List<string>(selectedEntries.Count);
            var errors = new List<string>();
            var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            using var pkgStream = OpenReadShared(fullPkgPath);
            byte[] copyBuf = ArrayPool<byte>.Shared.Rent(StreamCopyBufferSize);
            try
            {
                for (int i = 0; i < selectedEntries.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = selectedEntries[i];
                    progress?.Report(new PkgExtractProgress(i, selectedEntries.Count, entry.FullPath));

                    try
                    {
                        if (entry.AbsoluteOffset < 0 || entry.Length < 0 || entry.Length > pkgStream.Length || entry.AbsoluteOffset > pkgStream.Length - entry.Length)
                            throw new InvalidDataException($"Entry '{entry.FullPath}' is outside archive bounds.");

                        bool isTex = entry.Extension.Equals(".tex", StringComparison.OrdinalIgnoreCase);
                        string baseName = SanitizeOutputBaseName(Path.GetFileNameWithoutExtension(entry.FileName));

                        if (isTex && convertTexToPng)
                        {
                            var decoded = TexImageDecoder.DecodeFromStream(
                                pkgStream, entry.AbsoluteOffset, entry.Length, decodeEmbeddedImageToBgra: false);

                            string ext = decoded.SuggestedExtension;
                            string targetPath = AllocateUniqueOutputPath(fullOutDir, baseName, ext, usedPaths);

                            if (decoded.EmbeddedContainerBytes is { Length: > 0 } embedded)
                            {
                                WriteBytesAtomically(targetPath, embedded);
                            }
                            else if (decoded.BgraPixels is { Length: > 0 } bgra && decoded.Width > 0 && decoded.Height > 0)
                            {
                                WicImageCodec.EncodeBgraToFileAtomically(
                                    bgra, decoded.Width, decoded.Height,
                                    decoded.Width, decoded.Height,
                                    ExportImageFormat.Png, targetPath, out _);
                            }
                            else
                            {
                                throw new InvalidDataException($"Decoded TEX '{entry.FullPath}' produced no pixel or container data.");
                            }

                            outputFiles.Add(targetPath);
                        }
                        else
                        {
                            string ext = SanitizeExtension(entry.Extension);
                            string targetPath = AllocateUniqueOutputPath(fullOutDir, baseName, ext, usedPaths);
                            StreamSliceAtomically(pkgStream, entry.AbsoluteOffset, entry.Length, targetPath, copyBuf, cancellationToken);
                            outputFiles.Add(targetPath);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        errors.Add($"{entry.FullPath}: {ex.Message}");
                    }
                }

                progress?.Report(new PkgExtractProgress(selectedEntries.Count, selectedEntries.Count, ""));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(copyBuf);
            }

            return new PkgExtractResult(outputFiles.Count, errors.Count, outputFiles, errors);
        }, cancellationToken).ConfigureAwait(false);
    }

    internal static bool IsValidPkgMagic(string magic)
    {
        if (magic.Length != 8 || !magic.StartsWith("PKGV", StringComparison.Ordinal))
            return false;
        if (!int.TryParse(magic.AsSpan(4, 4), out int version))
            return false;
        return version >= 1 && version <= 22;
    }

    internal static string ValidateAndNormalizeEntryPath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            throw new InvalidDataException("PKG entry path is empty.");

        foreach (char ch in rawPath)
        {
            if (ch == '\0' || char.IsControl(ch))
                throw new InvalidDataException("PKG entry path contains invalid control characters.");
        }

        if (rawPath.StartsWith('/') || rawPath.StartsWith('\\') || Path.IsPathRooted(rawPath) || rawPath.Contains(':'))
            throw new InvalidDataException($"PKG entry path must be relative: '{rawPath}'.");

        string normalized = rawPath.Replace('\\', '/');
        string[] segments = normalized.Split('/');
        var cleanSegments = new List<string>(segments.Length);
        foreach (string seg in segments)
        {
            if (seg.Length == 0 || seg == ".")
                continue;
            if (seg == "..")
                throw new InvalidDataException($"PKG entry path contains traversal segment '..': '{rawPath}'.");
            cleanSegments.Add(seg);
        }

        if (cleanSegments.Count == 0)
            throw new InvalidDataException($"PKG entry path has no valid segments: '{rawPath}'.");

        return string.Join('/', cleanSegments);
    }

    internal static PkgEntryCategory ClassifyExtension(string ext)
    {
        if (ext.Equals(".tex", StringComparison.OrdinalIgnoreCase)) return PkgEntryCategory.Texture;
        if (ImageExtensions.Contains(ext)) return PkgEntryCategory.Image;
        if (AudioExtensions.Contains(ext)) return PkgEntryCategory.Audio;
        if (VideoExtensions.Contains(ext)) return PkgEntryCategory.Video;
        return PkgEntryCategory.Other;
    }

    private static FileStream OpenReadShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    internal static string SanitizeOutputBaseName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return "asset";
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(rawName.Length);
        foreach (char ch in rawName)
        {
            if (ch == '\0' || char.IsControl(ch) || IsBidiOverride(ch))
                continue;
            if (Array.IndexOf(invalid, ch) >= 0 || ch is '/' or '\\' or ':')
                sb.Append('_');
            else
                sb.Append(ch);
        }
        string cleaned = sb.ToString().Trim(' ', '.');
        if (cleaned.Length == 0 || cleaned is "." or "..")
            cleaned = "asset";
        if (cleaned.Length > 120)
            cleaned = cleaned[..120].TrimEnd(' ', '.');
        if (cleaned.Length == 0)
            return "asset";

        // Guard Windows reserved DOS device names (e.g. CON, PRN, AUX, NUL, COM1..9, LPT1..9, including "CON.foo")
        int dotIdx = cleaned.IndexOf('.');
        string stem = (dotIdx >= 0 ? cleaned[..dotIdx] : cleaned).TrimEnd(' ');
        if (WindowsReservedDeviceNames.Contains(stem))
            cleaned = "_" + cleaned;

        return cleaned;
    }

    private static string SanitizeExtension(string? rawExt)
    {
        if (string.IsNullOrWhiteSpace(rawExt)) return ".bin";
        var sb = new StringBuilder(rawExt.Length);
        foreach (char ch in rawExt)
        {
            if (char.IsLetterOrDigit(ch) || ch == '.')
                sb.Append(ch);
        }
        string ext = sb.ToString();
        if (!ext.StartsWith('.')) ext = "." + ext;
        return ext.Length is >= 2 and <= 16 ? ext.ToLowerInvariant() : ".bin";
    }

    private static bool IsBidiOverride(char ch) =>
        ch is (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069') or '\u200E' or '\u200F';

    private static string AllocateUniqueOutputPath(
        string outputDir,
        string baseName,
        string extension,
        HashSet<string> usedPaths)
    {
        string normalizedRoot = Path.GetFullPath(outputDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        for (int suffix = 1; suffix < 100_000; suffix++)
        {
            string fileName = suffix == 1 ? $"{baseName}{extension}" : $"{baseName}_{suffix}{extension}";
            string candidate = Path.GetFullPath(Path.Combine(outputDir, fileName));
            if (!candidate.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Resolved output path escapes output directory: '{fileName}'.");
            if (!usedPaths.Contains(candidate) && !File.Exists(candidate))
            {
                usedPaths.Add(candidate);
                return candidate;
            }
        }
        throw new IOException($"Could not allocate a unique filename for '{baseName}{extension}'.");
    }

    internal static void WriteBytesAtomically(string targetPath, ReadOnlySpan<byte> bytes)
    {
        string dir = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(dir);
        string tempPath = Path.Combine(dir, $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: false);
            }
            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            TryDeleteQuietly(tempPath);
            throw;
        }
    }

    private static void StreamSliceAtomically(
        Stream source,
        long offset,
        int length,
        string targetPath,
        byte[] buffer,
        CancellationToken ct)
    {
        string dir = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(dir);
        string tempPath = Path.Combine(dir, $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            source.Position = offset;
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                int remaining = length;
                while (remaining > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    int toRead = Math.Min(remaining, buffer.Length);
                    int read = source.Read(buffer, 0, toRead);
                    if (read <= 0)
                        throw new EndOfStreamException("Unexpected end of PKG stream while extracting entry.");
                    fs.Write(buffer, 0, read);
                    remaining -= read;
                }
                fs.Flush(flushToDisk: false);
            }
            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            TryDeleteQuietly(tempPath);
            throw;
        }
    }

    internal static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup of temp staging file
        }
    }
}

/// <summary>
/// Pure C# Wallpaper Engine .tex binary decoder.
/// Supports TEXV0001..0005, TEXI0001, TEXB0001..0004, LZ4 block decompression,
/// RGBA8888, RG88, R8, DXT1 (BC1), DXT3 (BC2), DXT5 (BC3), power-of-two image cropping,
/// and embedded container passthrough (PNG/JPEG/GIF/BMP/WEBP/MP4).
/// </summary>
public static class TexImageDecoder
{
    private const int MaxDimension = 16384;
    private const int MaxDecompressedMipBytes = 256 * 1024 * 1024;
    private const uint FlagIsVideoTexture = 1u << 5;

    private readonly record struct ParsedTexHeader(
        TexMetadata Metadata,
        int FirstMipmapOffset,
        int FirstMipWidth,
        int FirstMipHeight,
        bool FirstMipIsLz4,
        int FirstMipUncompressedSize,
        int FirstMipDataOffset,
        int FirstMipByteCount);

    /// <summary>
    /// Peeks header metadata from a TEX entry inside a stream without reading mipmap payload bytes.
    /// </summary>
    public static TexMetadata? TryPeekHeader(Stream stream, long entryOffset, int entryLength)
    {
        if (entryLength < 32 || entryOffset < 0 || entryLength > stream.Length || entryOffset > stream.Length - entryLength)
            return null;

        int headerPeekLen = Math.Min(entryLength, 512);
        byte[] buf = ArrayPool<byte>.Shared.Rent(headerPeekLen);
        try
        {
            stream.Position = entryOffset;
            stream.ReadExactly(buf, 0, headerPeekLen);
            return TryParseHeader(buf.AsSpan(0, headerPeekLen), entryLength, out var parsed)
                ? parsed.Metadata
                : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    /// <summary>
    /// Decodes a bounded BGRA8 thumbnail directly from a TEX slice:
    /// - For multi-mipmap raw textures, picks the smallest mipmap whose dimensions >= <paramref name="maxEdge"/>.
    /// - For embedded image containers (PNG/JPG/WebP/BMP/GIF), decodes via WIC directly at <paramref name="maxEdge"/>.
    /// - For oversized single-mip textures, rents the decode buffer from <see cref="ArrayPool{T}.Shared"/> and returns it immediately after downscaling.
    /// </summary>
    internal static BgraFrame? DecodePreviewFromStream(
        Stream stream,
        long offset,
        int length,
        int maxEdge)
    {
        if (length <= 0 || length > PkgTexUnpacker.MaxTexEntryBytes || offset < 0 || length > stream.Length || offset > stream.Length - length)
            return null;

        byte[] rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            stream.Position = offset;
            stream.ReadExactly(rented, 0, length);
            return DecodePreview(rented.AsSpan(0, length), maxEdge);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal static BgraFrame? DecodePreview(ReadOnlySpan<byte> texBytes, int maxEdge)
    {
        if (!TryParseHeader(texBytes, texBytes.Length, out var parsed))
            return null;

        if (parsed.Metadata.IsVideoTexture || parsed.Metadata.EmbeddedFormat == TexContainerFormat.Mp4)
            return null;

        int chosenW = parsed.FirstMipWidth;
        int chosenH = parsed.FirstMipHeight;
        bool chosenLz4 = parsed.FirstMipIsLz4;
        int chosenUncomp = parsed.FirstMipUncompressedSize;
        int chosenDataOffset = parsed.FirstMipDataOffset;
        int chosenByteCount = parsed.FirstMipByteCount;

        // When multiple mipmaps exist for a raw pixel texture, pick the smallest mipmap >= maxEdge
        // so we skip decompressing & decoding the full 4K mip 0 entirely.
        if (parsed.Metadata.MipmapCount > 1
            && parsed.Metadata.EmbeddedFormat == TexContainerFormat.Raw
            && Math.Max(chosenW, chosenH) > maxEdge)
        {
            TrySelectMipForPreview(
                texBytes, parsed, maxEdge,
                ref chosenW, ref chosenH, ref chosenLz4, ref chosenUncomp, ref chosenDataOffset, ref chosenByteCount);
        }

        if (chosenDataOffset < 0 || chosenByteCount <= 0 || (long)chosenDataOffset + chosenByteCount > texBytes.Length)
            return null;

        ReadOnlySpan<byte> rawPayload = texBytes.Slice(chosenDataOffset, chosenByteCount);
        byte[]? rentedDecompressed = null;
        ReadOnlySpan<byte> payload;

        try
        {
            if (chosenLz4)
            {
                if (chosenUncomp <= 0 || chosenUncomp > MaxDecompressedMipBytes)
                    return null;
                rentedDecompressed = ArrayPool<byte>.Shared.Rent(chosenUncomp);
                int written = DecompressLz4Block(rawPayload, rentedDecompressed.AsSpan(0, chosenUncomp));
                if (written <= 0) return null;
                payload = rentedDecompressed.AsSpan(0, written);
            }
            else
            {
                payload = rawPayload;
            }

            TexContainerFormat detectedContainer = DetectEmbeddedContainer(parsed.Metadata.EmbeddedFormat, parsed.Metadata.IsVideoTexture, payload);
            if (detectedContainer != TexContainerFormat.Raw)
            {
                if (detectedContainer == TexContainerFormat.Mp4) return null;
                return WicImageCodec.TryDecodeImageBytesToBgra(payload, maxEdgeOrNull: maxEdge, out var frame)
                    ? frame
                    : null;
            }

            int mipW = chosenW > 0 ? chosenW : parsed.Metadata.TextureWidth;
            int mipH = chosenH > 0 ? chosenH : parsed.Metadata.TextureHeight;
            if (mipW <= 0 || mipH <= 0 || mipW > MaxDimension || mipH > MaxDimension)
                return null;

            int cropW = mipW;
            int cropH = mipH;
            if (parsed.Metadata.ImageWidth > 0 && parsed.Metadata.TextureWidth > 0 && parsed.Metadata.ImageWidth < parsed.Metadata.TextureWidth)
                cropW = Math.Clamp((int)Math.Round(mipW * ((double)parsed.Metadata.ImageWidth / parsed.Metadata.TextureWidth)), 1, mipW);
            if (parsed.Metadata.ImageHeight > 0 && parsed.Metadata.TextureHeight > 0 && parsed.Metadata.ImageHeight < parsed.Metadata.TextureHeight)
                cropH = Math.Clamp((int)Math.Round(mipH * ((double)parsed.Metadata.ImageHeight / parsed.Metadata.TextureHeight)), 1, mipH);

            long requiredPayload = GetRequiredPayloadBytes(parsed.Metadata.Format, mipW, mipH);
            if (requiredPayload < 0 || payload.Length < requiredPayload)
                return null;

            long pixelBytesLong = (long)cropW * cropH * 4L;
            if (pixelBytesLong <= 0 || pixelBytesLong > MaxDecompressedMipBytes)
                return null;
            int pixelBytes = (int)pixelBytesLong;
            int longest = Math.Max(cropW, cropH);
            if (longest <= maxEdge)
            {
                byte[] exactDst = new byte[pixelBytes];
                DecodePixelsToBgra(payload, parsed.Metadata.Format, mipW, mipH, cropW, cropH, exactDst);
                return new BgraFrame(cropW, cropH, exactDst);
            }

            byte[] rentedBgra = ArrayPool<byte>.Shared.Rent(pixelBytes);
            try
            {
                DecodePixelsToBgra(payload, parsed.Metadata.Format, mipW, mipH, cropW, cropH, rentedBgra);
                double scale = (double)maxEdge / longest;
                int outW = Math.Max(1, (int)Math.Round(cropW * scale));
                int outH = Math.Max(1, (int)Math.Round(cropH * scale));
                byte[] scaled = WicImageCodec.ScaleBgraFant(rentedBgra, cropW, cropH, outW, outH);
                return new BgraFrame(outW, outH, scaled);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rentedBgra);
            }
        }
        finally
        {
            if (rentedDecompressed is not null)
                ArrayPool<byte>.Shared.Return(rentedDecompressed);
        }
    }

    private static void TrySelectMipForPreview(
        ReadOnlySpan<byte> data,
        ParsedTexHeader parsed,
        int maxEdge,
        ref int chosenW,
        ref int chosenH,
        ref bool chosenLz4,
        ref int chosenUncomp,
        ref int chosenDataOffset,
        ref int chosenByteCount)
    {
        int containerVersion = parsed.Metadata.ContainerVersion;
        int mipCount = parsed.Metadata.MipmapCount;
        long cursor = (long)parsed.FirstMipDataOffset + parsed.FirstMipByteCount;
        bool useV4Extended = containerVersion == 4 && (parsed.FirstMipDataOffset - parsed.FirstMipmapOffset) > 20;

        for (int mipIndex = 1; mipIndex < mipCount; mipIndex++)
        {
            if (cursor < 0 || cursor >= data.Length) break;
            int pos = (int)cursor;
            int w, h, uncomp, len;
            bool lz4;

            if (containerVersion == 1)
            {
                if (pos + 12 > data.Length) break;
                w = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4)); pos += 4;
                h = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4)); pos += 4;
                len = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4)); pos += 4;
                lz4 = false;
                uncomp = len;
                if (w <= 0 || w > MaxDimension || h <= 0 || h > MaxDimension || len <= 0 || (long)pos + len > data.Length)
                    break;
            }
            else if (useV4Extended)
            {
                if (!TryReadMipHeaderV4Extended(data, data.Length, ref pos, out w, out h, out lz4, out uncomp, out len))
                    break;
            }
            else
            {
                if (!TryReadMipHeaderV2V3(data, data.Length, ref pos, out w, out h, out lz4, out uncomp, out len))
                    break;
            }

            if (Math.Max(w, h) >= maxEdge && Math.Max(w, h) < Math.Max(chosenW, chosenH))
            {
                chosenW = w;
                chosenH = h;
                chosenLz4 = lz4;
                chosenUncomp = uncomp;
                chosenDataOffset = pos;
                chosenByteCount = len;
            }
            cursor = (long)pos + len;
            if (Math.Max(w, h) <= maxEdge) break;
        }
    }

    public static DecodedTexResult DecodeFromStream(
        Stream stream,
        long offset,
        int length,
        bool decodeEmbeddedImageToBgra = false)
    {
        if (length <= 0 || length > PkgTexUnpacker.MaxTexEntryBytes || offset < 0 || length > stream.Length || offset > stream.Length - length)
            throw new InvalidDataException($"TEX slice length ({length}) is out of allowed bounds.");

        byte[] rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            stream.Position = offset;
            stream.ReadExactly(rented, 0, length);
            return Decode(rented.AsSpan(0, length), decodeEmbeddedImageToBgra);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static DecodedTexResult Decode(ReadOnlySpan<byte> texBytes, bool decodeEmbeddedImageToBgra = false)
    {
        if (!TryParseHeader(texBytes, texBytes.Length, out var parsed))
            throw new InvalidDataException("Invalid or unsupported Wallpaper Engine TEX header.");

        if (parsed.FirstMipDataOffset < 0
            || parsed.FirstMipByteCount <= 0
            || (long)parsed.FirstMipDataOffset + parsed.FirstMipByteCount > texBytes.Length)
        {
            throw new InvalidDataException("TEX primary mipmap payload exceeds entry bounds.");
        }

        ReadOnlySpan<byte> rawPayload = texBytes.Slice(parsed.FirstMipDataOffset, parsed.FirstMipByteCount);
        byte[]? rentedDecompressed = null;
        ReadOnlySpan<byte> payload;

        try
        {
            if (parsed.FirstMipIsLz4)
            {
                if (parsed.FirstMipUncompressedSize <= 0 || parsed.FirstMipUncompressedSize > MaxDecompressedMipBytes)
                    throw new InvalidDataException($"Invalid LZ4 uncompressed size: {parsed.FirstMipUncompressedSize}.");

                rentedDecompressed = ArrayPool<byte>.Shared.Rent(parsed.FirstMipUncompressedSize);
                int written = DecompressLz4Block(rawPayload, rentedDecompressed.AsSpan(0, parsed.FirstMipUncompressedSize));
                if (written <= 0)
                    throw new InvalidDataException("LZ4 decompression produced zero bytes.");
                payload = rentedDecompressed.AsSpan(0, written);
            }
            else
            {
                payload = rawPayload;
            }

            // Detect embedded container format via header FreeImageFormat OR payload magic bytes.
            TexContainerFormat detectedContainer = DetectEmbeddedContainer(parsed.Metadata.EmbeddedFormat, parsed.Metadata.IsVideoTexture, payload);
            if (detectedContainer != TexContainerFormat.Raw)
            {
                byte[] containerBytes = payload.ToArray();
                string ext = ContainerExtension(detectedContainer);
                int width = parsed.Metadata.ImageWidth > 0 ? parsed.Metadata.ImageWidth : parsed.FirstMipWidth;
                int height = parsed.Metadata.ImageHeight > 0 ? parsed.Metadata.ImageHeight : parsed.FirstMipHeight;
                byte[]? decodedBgra = null;

                if (decodeEmbeddedImageToBgra && detectedContainer != TexContainerFormat.Mp4)
                {
                    if (WicImageCodec.TryDecodeImageBytesToBgra(containerBytes, maxEdgeOrNull: null, out var frame))
                    {
                        decodedBgra = frame.Pixels;
                        width = frame.Width;
                        height = frame.Height;
                    }
                }

                var updatedMeta = parsed.Metadata with
                {
                    EmbeddedFormat = detectedContainer,
                    IsVideoTexture = parsed.Metadata.IsVideoTexture || detectedContainer == TexContainerFormat.Mp4
                };
                return new DecodedTexResult(updatedMeta, width, height, decodedBgra, containerBytes, ext);
            }

            int mipW = parsed.FirstMipWidth > 0 ? parsed.FirstMipWidth : parsed.Metadata.TextureWidth;
            int mipH = parsed.FirstMipHeight > 0 ? parsed.FirstMipHeight : parsed.Metadata.TextureHeight;
            if (mipW <= 0 || mipH <= 0 || mipW > MaxDimension || mipH > MaxDimension)
                throw new InvalidDataException($"Invalid TEX mipmap dimensions: {mipW}x{mipH}.");

            // Respect logical ImageWidth/ImageHeight vs power-of-two TextureWidth/TextureHeight.
            int cropW = parsed.Metadata.ImageWidth > 0 && parsed.Metadata.ImageWidth <= mipW
                ? parsed.Metadata.ImageWidth
                : mipW;
            int cropH = parsed.Metadata.ImageHeight > 0 && parsed.Metadata.ImageHeight <= mipH
                ? parsed.Metadata.ImageHeight
                : mipH;

            byte[] bgra = DecodePixelsToBgra(payload, parsed.Metadata.Format, mipW, mipH, cropW, cropH);
            return new DecodedTexResult(parsed.Metadata, cropW, cropH, bgra, EmbeddedContainerBytes: null, SuggestedExtension: ".png");
        }
        finally
        {
            if (rentedDecompressed is not null)
                ArrayPool<byte>.Shared.Return(rentedDecompressed);
        }
    }

    /// <summary>
    /// Minimal, bounds-checked pure C# LZ4 raw block decompressor.
    /// </summary>
    public static int DecompressLz4Block(ReadOnlySpan<byte> compressed, Span<byte> destination)
    {
        int srcPos = 0;
        int dstPos = 0;
        int srcLen = compressed.Length;
        int dstLen = destination.Length;

        while (srcPos < srcLen)
        {
            byte token = compressed[srcPos++];

            // 1. Literals
            int literalLen = token >> 4;
            int maxAllowedLiteral = Math.Min(srcLen - srcPos, dstLen - dstPos);
            if (literalLen == 15)
            {
                byte extra;
                do
                {
                    if (srcPos >= srcLen)
                        throw new InvalidDataException("Truncated LZ4 literal length.");
                    extra = compressed[srcPos++];
                    if (extra > maxAllowedLiteral - literalLen)
                        throw new InvalidDataException("LZ4 literal length exceeds buffer bounds.");
                    literalLen += extra;
                } while (extra == 255);
            }

            if (literalLen > srcLen - srcPos || literalLen > dstLen - dstPos)
                throw new InvalidDataException("LZ4 literal length exceeds buffer bounds.");

            if (literalLen > 0)
            {
                compressed.Slice(srcPos, literalLen).CopyTo(destination.Slice(dstPos, literalLen));
                srcPos += literalLen;
                dstPos += literalLen;
            }

            // End of LZ4 block occurs immediately after the final literal sequence.
            if (srcPos >= srcLen)
                break;

            // 2. Match offset (little-endian 16-bit)
            if (srcPos + 2 > srcLen)
                throw new InvalidDataException("Truncated LZ4 match offset.");

            int offset = compressed[srcPos] | (compressed[srcPos + 1] << 8);
            srcPos += 2;
            if (offset <= 0 || offset > dstPos)
                throw new InvalidDataException($"Invalid LZ4 match offset: {offset} at output position {dstPos}.");

            // 3. Match length
            int matchLen = (token & 0x0F) + 4;
            int maxAllowedMatch = dstLen - dstPos;
            if ((token & 0x0F) == 15)
            {
                byte extra;
                do
                {
                    if (srcPos >= srcLen)
                        throw new InvalidDataException("Truncated LZ4 match length.");
                    extra = compressed[srcPos++];
                    if (extra > maxAllowedMatch - matchLen)
                        throw new InvalidDataException("LZ4 match length exceeds destination buffer.");
                    matchLen += extra;
                } while (extra == 255);
            }

            if (matchLen > maxAllowedMatch)
                throw new InvalidDataException("LZ4 match length exceeds destination buffer.");

            int matchSrc = dstPos - offset;
            if (offset >= matchLen)
            {
                destination.Slice(matchSrc, matchLen).CopyTo(destination.Slice(dstPos, matchLen));
                dstPos += matchLen;
            }
            else
            {
                // Overlapping RLE-style copy must proceed byte-by-byte.
                for (int i = 0; i < matchLen; i++)
                    destination[dstPos++] = destination[matchSrc + i];
            }
        }

        return dstPos;
    }

    private static bool TryParseHeader(ReadOnlySpan<byte> data, int totalEntryLength, out ParsedTexHeader result)
    {
        result = default;
        int pos = 0;

        if (!TryReadNullTerminatedAscii(data, ref pos, 16, out string magic1)
            || !magic1.StartsWith("TEXV", StringComparison.Ordinal)
            || magic1.Length != 8)
            return false;

        if (!TryReadNullTerminatedAscii(data, ref pos, 16, out string magic2)
            || !magic2.StartsWith("TEXI", StringComparison.Ordinal))
            return false;

        // TexHeader: 7 x int32 = 28 bytes
        if (pos + 28 > data.Length)
            return false;

        int rawFormat = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4)); pos += 4;
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos, 4)); pos += 4;
        int texWidth = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4)); pos += 4;
        int texHeight = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4)); pos += 4;
        int imgWidth = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4)); pos += 4;
        int imgHeight = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4)); pos += 4;
        _ = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos, 4)); pos += 4; // UnkInt0

        if (texWidth < 0 || texWidth > MaxDimension || texHeight < 0 || texHeight > MaxDimension)
            return false;

        if (!TryReadNullTerminatedAscii(data, ref pos, 16, out string magicB)
            || !magicB.StartsWith("TEXB", StringComparison.Ordinal)
            || magicB.Length != 8
            || !int.TryParse(magicB.AsSpan(4, 4), out int containerVersion)
            || containerVersion < 1 || containerVersion > 4)
            return false;

        if (pos + 4 > data.Length) return false;
        int imageCount = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4)); pos += 4;
        if (imageCount <= 0 || imageCount > 4096) return false;

        int rawFreeImageFormat = -1;
        bool isVideoMp4Flag = false;

        if (containerVersion >= 3)
        {
            if (pos + 4 > data.Length) return false;
            rawFreeImageFormat = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4)); pos += 4;
        }
        if (containerVersion >= 4)
        {
            if (pos + 4 > data.Length) return false;
            isVideoMp4Flag = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4)) == 1; pos += 4;
        }

        if (pos + 4 > data.Length) return false;
        int mipmapCount = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4)); pos += 4;
        if (mipmapCount <= 0 || mipmapCount > 64) return false;

        int firstMipOffset = pos;
        int mipW, mipH, uncompressedSize, byteCount;
        bool isLz4;

        if (containerVersion == 1)
        {
            if (pos + 12 > data.Length) return false;
            mipW = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4)); pos += 4;
            mipH = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4)); pos += 4;
            byteCount = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4)); pos += 4;
            if (mipW <= 0 || mipW > MaxDimension || mipH <= 0 || mipH > MaxDimension) return false;
            if (byteCount <= 0 || (long)pos + byteCount > totalEntryLength) return false;
            isLz4 = false;
            uncompressedSize = byteCount;
        }
        else if (containerVersion is 2 or 3 || isVideoMp4Flag)
        {
            if (!TryReadMipHeaderV2V3(data, totalEntryLength, ref pos, out mipW, out mipH, out isLz4, out uncompressedSize, out byteCount))
                return false;
        }
        else
        {
            // TEXB0004 with isVideoMp4 == 0: try standard V3 mip header first; if dimensions/bounds do not match,
            // fall back to V4 extended mipmap header (param1, param2, conditionJson\0, param3, width, height, ...).
            int probePos = pos;
            if (TryReadMipHeaderV2V3(data, totalEntryLength, ref probePos, out mipW, out mipH, out isLz4, out uncompressedSize, out byteCount))
            {
                pos = probePos;
            }
            else
            {
                if (!TryReadMipHeaderV4Extended(data, totalEntryLength, ref pos, out mipW, out mipH, out isLz4, out uncompressedSize, out byteCount))
                    return false;
            }
        }

        TexPixelFormat pixelFormat = rawFormat switch
        {
            0 => TexPixelFormat.Rgba8888,
            4 => TexPixelFormat.Dxt5,
            6 => TexPixelFormat.Dxt3,
            7 => TexPixelFormat.Dxt1,
            8 => TexPixelFormat.Rg88,
            9 => TexPixelFormat.R8,
            _ => TexPixelFormat.Unknown
        };

        TexContainerFormat embeddedFormat = MapFreeImageFormat(rawFreeImageFormat, isVideoMp4Flag);
        bool isVideo = isVideoMp4Flag || (flags & FlagIsVideoTexture) != 0 || embeddedFormat == TexContainerFormat.Mp4;

        int resolvedImgW = imgWidth > 0 ? imgWidth : (mipW > 0 ? mipW : texWidth);
        int resolvedImgH = imgHeight > 0 ? imgHeight : (mipH > 0 ? mipH : texHeight);

        var metadata = new TexMetadata(
            VersionMagic: magic1,
            ContainerVersion: containerVersion,
            Format: pixelFormat,
            EmbeddedFormat: embeddedFormat,
            Flags: flags,
            TextureWidth: texWidth > 0 ? texWidth : mipW,
            TextureHeight: texHeight > 0 ? texHeight : mipH,
            ImageWidth: resolvedImgW,
            ImageHeight: resolvedImgH,
            ImageCount: imageCount,
            MipmapCount: mipmapCount,
            IsLz4Compressed: isLz4,
            IsVideoTexture: isVideo);

        result = new ParsedTexHeader(
            Metadata: metadata,
            FirstMipmapOffset: firstMipOffset,
            FirstMipWidth: mipW,
            FirstMipHeight: mipH,
            FirstMipIsLz4: isLz4,
            FirstMipUncompressedSize: uncompressedSize,
            FirstMipDataOffset: pos,
            FirstMipByteCount: byteCount);
        return true;
    }

    private static bool TryReadMipHeaderV2V3(
        ReadOnlySpan<byte> data,
        int totalEntryLength,
        ref int pos,
        out int width,
        out int height,
        out bool isLz4,
        out int uncompressedSize,
        out int byteCount)
    {
        width = height = uncompressedSize = byteCount = 0;
        isLz4 = false;
        if (pos + 20 > data.Length) return false;

        int w = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4));
        int h = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos + 4, 4));
        int lz4 = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos + 8, 4));
        int decomp = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos + 12, 4));
        int len = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos + 16, 4));

        if (w <= 0 || w > MaxDimension || h <= 0 || h > MaxDimension) return false;
        if (lz4 is not (0 or 1)) return false;
        if (decomp < 0 || decomp > MaxDecompressedMipBytes) return false;
        if (len <= 0 || (long)(pos + 20) + len > totalEntryLength) return false;

        pos += 20;
        width = w;
        height = h;
        isLz4 = lz4 == 1;
        uncompressedSize = decomp;
        byteCount = len;
        return true;
    }

    private static bool TryReadMipHeaderV4Extended(
        ReadOnlySpan<byte> data,
        int totalEntryLength,
        ref int pos,
        out int width,
        out int height,
        out bool isLz4,
        out int uncompressedSize,
        out int byteCount)
    {
        width = height = uncompressedSize = byteCount = 0;
        isLz4 = false;

        // param1 (4) + param2 (4) + conditionJson\0 + param3 (4)
        if (pos + 8 > data.Length) return false;
        pos += 8;
        if (!TryReadNullTerminatedAscii(data, ref pos, 256, out _)) return false;
        if (pos + 4 > data.Length) return false;
        pos += 4;

        return TryReadMipHeaderV2V3(data, totalEntryLength, ref pos, out width, out height, out isLz4, out uncompressedSize, out byteCount);
    }

    private static bool TryReadNullTerminatedAscii(ReadOnlySpan<byte> data, ref int pos, int maxLen, out string value)
    {
        value = "";
        int start = pos;
        int limit = Math.Min(data.Length, start + maxLen);
        int end = start;
        while (end < limit && data[end] != 0)
            end++;
        if (end >= limit || data[end] != 0)
            return false;

        value = Encoding.ASCII.GetString(data.Slice(start, end - start));
        pos = end + 1;
        return true;
    }

    private static TexContainerFormat MapFreeImageFormat(int rawFreeImageFormat, bool isVideoMp4Flag)
    {
        if (isVideoMp4Flag && rawFreeImageFormat == -1)
            return TexContainerFormat.Mp4;

        return rawFreeImageFormat switch
        {
            0 => TexContainerFormat.Bmp,
            2 => TexContainerFormat.Jpeg,
            13 => TexContainerFormat.Png,
            25 => TexContainerFormat.Gif,
            34 => TexContainerFormat.Webp,
            35 => TexContainerFormat.Mp4,
            _ => TexContainerFormat.Raw
        };
    }

    internal static TexContainerFormat DetectEmbeddedContainer(
        TexContainerFormat headerFormat,
        bool isVideoFlag,
        ReadOnlySpan<byte> payload)
    {
        // Strong magic-byte detection always wins so containers are never misinterpreted.
        if (payload.Length >= 8
            && payload[0] == 0x89 && payload[1] == 0x50 && payload[2] == 0x4E && payload[3] == 0x47
            && payload[4] == 0x0D && payload[5] == 0x0A && payload[6] == 0x1A && payload[7] == 0x0A)
            return TexContainerFormat.Png;

        if (payload.Length >= 3
            && payload[0] == 0xFF && payload[1] == 0xD8 && payload[2] == 0xFF)
            return TexContainerFormat.Jpeg;

        if (payload.Length >= 6
            && payload[0] == (byte)'G' && payload[1] == (byte)'I' && payload[2] == (byte)'F'
            && payload[3] == (byte)'8' && (payload[4] == (byte)'7' || payload[4] == (byte)'9') && payload[5] == (byte)'a')
            return TexContainerFormat.Gif;

        if (payload.Length >= 12
            && payload[0] == (byte)'R' && payload[1] == (byte)'I' && payload[2] == (byte)'F' && payload[3] == (byte)'F'
            && payload[8] == (byte)'W' && payload[9] == (byte)'E' && payload[10] == (byte)'B' && payload[11] == (byte)'P')
            return TexContainerFormat.Webp;

        if (payload.Length >= 12
            && payload[4] == (byte)'f' && payload[5] == (byte)'t' && payload[6] == (byte)'y' && payload[7] == (byte)'p')
            return TexContainerFormat.Mp4;

        if (payload.Length >= 54
            && payload[0] == (byte)'B' && payload[1] == (byte)'M'
            && (headerFormat == TexContainerFormat.Bmp
                || (BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(2, 4)) == (uint)payload.Length
                    && BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(14, 4)) is 40u or 108u or 124u)))
            return TexContainerFormat.Bmp;

        if (headerFormat != TexContainerFormat.Raw)
            return headerFormat;

        return isVideoFlag ? TexContainerFormat.Mp4 : TexContainerFormat.Raw;
    }

    private static string ContainerExtension(TexContainerFormat format) => format switch
    {
        TexContainerFormat.Png => ".png",
        TexContainerFormat.Jpeg => ".jpg",
        TexContainerFormat.Gif => ".gif",
        TexContainerFormat.Bmp => ".bmp",
        TexContainerFormat.Webp => ".webp",
        TexContainerFormat.Mp4 => ".mp4",
        _ => ".png"
    };

    internal static long GetRequiredPayloadBytes(TexPixelFormat format, int mipWidth, int mipHeight)
    {
        if (mipWidth <= 0 || mipHeight <= 0) return -1;
        return format switch
        {
            TexPixelFormat.Rgba8888 => (long)mipWidth * mipHeight * 4L,
            TexPixelFormat.Rg88 => (long)mipWidth * mipHeight * 2L,
            TexPixelFormat.R8 => (long)mipWidth * mipHeight,
            TexPixelFormat.Dxt1 => (long)((mipWidth + 3) >> 2) * ((mipHeight + 3) >> 2) * 8L,
            TexPixelFormat.Dxt3 or TexPixelFormat.Dxt5 => (long)((mipWidth + 3) >> 2) * ((mipHeight + 3) >> 2) * 16L,
            _ => -1
        };
    }

    private static byte[] DecodePixelsToBgra(
        ReadOnlySpan<byte> payload,
        TexPixelFormat format,
        int mipWidth,
        int mipHeight,
        int cropWidth,
        int cropHeight)
    {
        // Validate format, payload length, and output byte budget BEFORE allocating dst to prevent OOM bombs.
        long required = GetRequiredPayloadBytes(format, mipWidth, mipHeight);
        if (required < 0)
            throw new NotSupportedException($"Unsupported TEX pixel format: {format}.");
        if (payload.Length < required)
            throw new InvalidDataException($"{format} payload too short ({payload.Length} < {required}).");

        long outBytes = (long)cropWidth * cropHeight * 4L;
        if (outBytes <= 0 || outBytes > MaxDecompressedMipBytes)
            throw new InvalidDataException($"Decoded TEX output size ({outBytes} bytes) exceeds allowed limit.");

        byte[] dst = new byte[(int)outBytes];
        DecodePixelsToBgra(payload, format, mipWidth, mipHeight, cropWidth, cropHeight, dst);
        return dst;
    }

    private static void DecodePixelsToBgra(
        ReadOnlySpan<byte> payload,
        TexPixelFormat format,
        int mipWidth,
        int mipHeight,
        int cropWidth,
        int cropHeight,
        byte[] dst)
    {
        switch (format)
        {
            case TexPixelFormat.Rgba8888: DecodeRgba8888(payload, mipWidth, mipHeight, cropWidth, cropHeight, dst); break;
            case TexPixelFormat.Rg88: DecodeRg88(payload, mipWidth, mipHeight, cropWidth, cropHeight, dst); break;
            case TexPixelFormat.R8: DecodeR8(payload, mipWidth, mipHeight, cropWidth, cropHeight, dst); break;
            case TexPixelFormat.Dxt1: DecodeDxt1(payload, mipWidth, mipHeight, cropWidth, cropHeight, dst); break;
            case TexPixelFormat.Dxt3: DecodeDxt3(payload, mipWidth, mipHeight, cropWidth, cropHeight, dst); break;
            case TexPixelFormat.Dxt5: DecodeDxt5(payload, mipWidth, mipHeight, cropWidth, cropHeight, dst); break;
            default: throw new NotSupportedException($"Unsupported TEX pixel format: {format}.");
        }
    }

    private static void DecodeRgba8888(ReadOnlySpan<byte> src, int mipW, int mipH, int cropW, int cropH, byte[] dst)
    {
        long required = (long)mipW * mipH * 4;
        if (src.Length < required)
            throw new InvalidDataException($"RGBA8888 payload too short ({src.Length} < {required}).");

        for (int y = 0; y < cropH; y++)
        {
            int srcRow = y * mipW * 4;
            int dstRow = y * cropW * 4;
            for (int x = 0; x < cropW; x++)
            {
                int s = srcRow + x * 4;
                int d = dstRow + x * 4;
                dst[d] = src[s + 2];     // B
                dst[d + 1] = src[s + 1]; // G
                dst[d + 2] = src[s];     // R
                dst[d + 3] = src[s + 3]; // A
            }
        }
    }

    private static void DecodeRg88(ReadOnlySpan<byte> src, int mipW, int mipH, int cropW, int cropH, byte[] dst)
    {
        long required = (long)mipW * mipH * 2;
        if (src.Length < required)
            throw new InvalidDataException($"RG88 payload too short ({src.Length} < {required}).");

        // In Wallpaper Engine, RG88 stores grayscale luminance in R and alpha in G.
        for (int y = 0; y < cropH; y++)
        {
            int srcRow = y * mipW * 2;
            int dstRow = y * cropW * 4;
            for (int x = 0; x < cropW; x++)
            {
                int s = srcRow + x * 2;
                int d = dstRow + x * 4;
                byte lum = src[s];
                byte alpha = src[s + 1];
                dst[d] = lum;
                dst[d + 1] = lum;
                dst[d + 2] = lum;
                dst[d + 3] = alpha;
            }
        }
    }

    private static void DecodeR8(ReadOnlySpan<byte> src, int mipW, int mipH, int cropW, int cropH, byte[] dst)
    {
        long required = (long)mipW * mipH;
        if (src.Length < required)
            throw new InvalidDataException($"R8 payload too short ({src.Length} < {required}).");

        for (int y = 0; y < cropH; y++)
        {
            int srcRow = y * mipW;
            int dstRow = y * cropW * 4;
            for (int x = 0; x < cropW; x++)
            {
                byte lum = src[srcRow + x];
                int d = dstRow + x * 4;
                dst[d] = lum;
                dst[d + 1] = lum;
                dst[d + 2] = lum;
                dst[d + 3] = 255;
            }
        }
    }

    private static void DecodeDxt1(ReadOnlySpan<byte> src, int mipW, int mipH, int cropW, int cropH, byte[] dst)
    {
        int blocksX = (mipW + 3) >> 2;
        int blocksY = (mipH + 3) >> 2;
        long required = (long)blocksX * blocksY * 8;
        if (src.Length < required)
            throw new InvalidDataException($"DXT1 payload too short ({src.Length} < {required}).");

        Span<uint> palette = stackalloc uint[4];
        int activeBlocksX = Math.Min(blocksX, (cropW + 3) >> 2);
        int activeBlocksY = Math.Min(blocksY, (cropH + 3) >> 2);

        for (int by = 0; by < activeBlocksY; by++)
        {
            int rowBaseBlock = by * blocksX;
            for (int bx = 0; bx < activeBlocksX; bx++)
            {
                int blockOffset = (rowBaseBlock + bx) * 8;
                ushort c0 = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(blockOffset, 2));
                ushort c1 = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(blockOffset + 2, 2));
                uint indices = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(blockOffset + 4, 4));

                BuildDxtColorPalette(c0, c1, allowTransparentMode: true, palette);
                WriteDxtColorBlock(dst, cropW, cropH, bx << 2, by << 2, palette, indices);
            }
        }
    }

    private static void DecodeDxt3(ReadOnlySpan<byte> src, int mipW, int mipH, int cropW, int cropH, byte[] dst)
    {
        int blocksX = (mipW + 3) >> 2;
        int blocksY = (mipH + 3) >> 2;
        long required = (long)blocksX * blocksY * 16;
        if (src.Length < required)
            throw new InvalidDataException($"DXT3 payload too short ({src.Length} < {required}).");

        Span<uint> palette = stackalloc uint[4];
        int activeBlocksX = Math.Min(blocksX, (cropW + 3) >> 2);
        int activeBlocksY = Math.Min(blocksY, (cropH + 3) >> 2);

        for (int by = 0; by < activeBlocksY; by++)
        {
            int rowBaseBlock = by * blocksX;
            for (int bx = 0; bx < activeBlocksX; bx++)
            {
                int blockOffset = (rowBaseBlock + bx) * 16;
                ulong alphaBits = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(blockOffset, 8));
                ushort c0 = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(blockOffset + 8, 2));
                ushort c1 = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(blockOffset + 10, 2));
                uint indices = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(blockOffset + 12, 4));

                BuildDxtColorPalette(c0, c1, allowTransparentMode: false, palette);

                int baseX = bx << 2;
                int baseY = by << 2;
                for (int py = 0; py < 4; py++)
                {
                    int y = baseY + py;
                    if (y >= cropH) break;
                    int dstRow = y * cropW * 4;
                    for (int px = 0; px < 4; px++)
                    {
                        int x = baseX + px;
                        if (x >= cropW) break;
                        int pixelIdx = (py << 2) + px;
                        uint bgra = palette[(int)((indices >> (pixelIdx << 1)) & 3u)];
                        byte a4 = (byte)((alphaBits >> (pixelIdx << 2)) & 0xFu);
                        byte a8 = (byte)(a4 | (a4 << 4));

                        int d = dstRow + (x << 2);
                        dst[d] = (byte)bgra;
                        dst[d + 1] = (byte)(bgra >> 8);
                        dst[d + 2] = (byte)(bgra >> 16);
                        dst[d + 3] = a8;
                    }
                }
            }
        }
    }

    private static void DecodeDxt5(ReadOnlySpan<byte> src, int mipW, int mipH, int cropW, int cropH, byte[] dst)
    {
        int blocksX = (mipW + 3) >> 2;
        int blocksY = (mipH + 3) >> 2;
        long required = (long)blocksX * blocksY * 16;
        if (src.Length < required)
            throw new InvalidDataException($"DXT5 payload too short ({src.Length} < {required}).");

        Span<uint> palette = stackalloc uint[4];
        Span<byte> alphaPalette = stackalloc byte[8];
        int activeBlocksX = Math.Min(blocksX, (cropW + 3) >> 2);
        int activeBlocksY = Math.Min(blocksY, (cropH + 3) >> 2);

        for (int by = 0; by < activeBlocksY; by++)
        {
            int rowBaseBlock = by * blocksX;
            for (int bx = 0; bx < activeBlocksX; bx++)
            {
                int blockOffset = (rowBaseBlock + bx) * 16;

                byte a0 = src[blockOffset];
                byte a1 = src[blockOffset + 1];
                alphaPalette[0] = a0;
                alphaPalette[1] = a1;
                if (a0 > a1)
                {
                    alphaPalette[2] = (byte)((6 * a0 + 1 * a1 + 3) / 7);
                    alphaPalette[3] = (byte)((5 * a0 + 2 * a1 + 3) / 7);
                    alphaPalette[4] = (byte)((4 * a0 + 3 * a1 + 3) / 7);
                    alphaPalette[5] = (byte)((3 * a0 + 4 * a1 + 3) / 7);
                    alphaPalette[6] = (byte)((2 * a0 + 5 * a1 + 3) / 7);
                    alphaPalette[7] = (byte)((1 * a0 + 6 * a1 + 3) / 7);
                }
                else
                {
                    alphaPalette[2] = (byte)((4 * a0 + 1 * a1 + 2) / 5);
                    alphaPalette[3] = (byte)((3 * a0 + 2 * a1 + 2) / 5);
                    alphaPalette[4] = (byte)((2 * a0 + 3 * a1 + 2) / 5);
                    alphaPalette[5] = (byte)((1 * a0 + 4 * a1 + 2) / 5);
                    alphaPalette[6] = 0;
                    alphaPalette[7] = 255;
                }

                ulong alphaIndices =
                    src[blockOffset + 2]
                    | ((ulong)src[blockOffset + 3] << 8)
                    | ((ulong)src[blockOffset + 4] << 16)
                    | ((ulong)src[blockOffset + 5] << 24)
                    | ((ulong)src[blockOffset + 6] << 32)
                    | ((ulong)src[blockOffset + 7] << 40);

                ushort c0 = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(blockOffset + 8, 2));
                ushort c1 = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(blockOffset + 10, 2));
                uint colorIndices = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(blockOffset + 12, 4));

                BuildDxtColorPalette(c0, c1, allowTransparentMode: false, palette);

                int baseX = bx << 2;
                int baseY = by << 2;
                for (int py = 0; py < 4; py++)
                {
                    int y = baseY + py;
                    if (y >= cropH) break;
                    int dstRow = y * cropW * 4;
                    for (int px = 0; px < 4; px++)
                    {
                        int x = baseX + px;
                        if (x >= cropW) break;
                        int pixelIdx = (py << 2) + px;
                        uint bgra = palette[(int)((colorIndices >> (pixelIdx << 1)) & 3u)];
                        byte a8 = alphaPalette[(int)((alphaIndices >> (pixelIdx * 3)) & 7u)];

                        int d = dstRow + (x << 2);
                        dst[d] = (byte)bgra;
                        dst[d + 1] = (byte)(bgra >> 8);
                        dst[d + 2] = (byte)(bgra >> 16);
                        dst[d + 3] = a8;
                    }
                }
            }
        }
    }

    private static void BuildDxtColorPalette(ushort c0, ushort c1, bool allowTransparentMode, Span<uint> palette)
    {
        int r0 = (c0 >> 11) & 0x1F; r0 = (r0 << 3) | (r0 >> 2);
        int g0 = (c0 >> 5) & 0x3F;  g0 = (g0 << 2) | (g0 >> 4);
        int b0 = c0 & 0x1F;         b0 = (b0 << 3) | (b0 >> 2);

        int r1 = (c1 >> 11) & 0x1F; r1 = (r1 << 3) | (r1 >> 2);
        int g1 = (c1 >> 5) & 0x3F;  g1 = (g1 << 2) | (g1 >> 4);
        int b1 = c1 & 0x1F;         b1 = (b1 << 3) | (b1 >> 2);

        palette[0] = PackBgra(b0, g0, r0, 255);
        palette[1] = PackBgra(b1, g1, r1, 255);

        if (!allowTransparentMode || c0 > c1)
        {
            palette[2] = PackBgra((2 * b0 + b1 + 1) / 3, (2 * g0 + g1 + 1) / 3, (2 * r0 + r1 + 1) / 3, 255);
            palette[3] = PackBgra((b0 + 2 * b1 + 1) / 3, (g0 + 2 * g1 + 1) / 3, (r0 + 2 * r1 + 1) / 3, 255);
        }
        else
        {
            palette[2] = PackBgra((b0 + b1) >> 1, (g0 + g1) >> 1, (r0 + r1) >> 1, 255);
            palette[3] = 0u;
        }
    }

    private static void WriteDxtColorBlock(
        byte[] dst,
        int cropW,
        int cropH,
        int baseX,
        int baseY,
        ReadOnlySpan<uint> palette,
        uint indices)
    {
        for (int py = 0; py < 4; py++)
        {
            int y = baseY + py;
            if (y >= cropH) break;
            int dstRow = y * cropW * 4;
            for (int px = 0; px < 4; px++)
            {
                int x = baseX + px;
                if (x >= cropW) break;
                int pixelIdx = (py << 2) + px;
                uint bgra = palette[(int)((indices >> (pixelIdx << 1)) & 3u)];
                int d = dstRow + (x << 2);
                dst[d] = (byte)bgra;
                dst[d + 1] = (byte)(bgra >> 8);
                dst[d + 2] = (byte)(bgra >> 16);
                dst[d + 3] = (byte)(bgra >> 24);
            }
        }
    }

    private static uint PackBgra(int b, int g, int r, int a) =>
        (uint)((byte)b | ((byte)g << 8) | ((byte)r << 16) | ((byte)a << 24));
}
