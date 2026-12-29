using System.IO;
using System.Text.Json;

namespace WallArchivist.Services;

internal sealed record DesktopWallpaperSource(
    string Directory,
    string WallpaperType,
    string? DirectImagePath,
    string? VideoPath,
    string? PreviewPath,
    string? SchemeColorHex,
    string? ScenePackagePath = null);

internal readonly record struct DesktopFileStamp(string Path, long WriteTicks, long Length)
{
    internal bool Exists => WriteTicks != 0 && Length > 0;
}

/// <summary>
/// Resolves Wallpaper Engine active wallpaper selections and override images without
/// WinUI dependencies so desktop-follow resolution can be exhaustively unit tested.
/// </summary>
internal static class DesktopWallpaperResolver
{
    private const int MaxProjectJsonBytes = 2 * 1024 * 1024;

    internal static DesktopFileStamp ReadLatestOverrideStamp(string themesDirectory, string primaryOverridePath)
    {
        DesktopFileStamp best = ReadFileStamp(primaryOverridePath);
        try
        {
            if (!Directory.Exists(themesDirectory)) return best;
            foreach (string candidate in Directory.EnumerateFiles(themesDirectory, "WallpaperEngineOverride*.jpg"))
            {
                var stamp = ReadFileStamp(candidate);
                if (!stamp.Exists) continue;
                // Prefer the newest timestamp; on a tie, prefer the canonical WallpaperEngineOverride.jpg.
                if (stamp.WriteTicks > best.WriteTicks ||
                    (stamp.WriteTicks == best.WriteTicks && !best.Exists) ||
                    (stamp.WriteTicks == best.WriteTicks && StringComparer.OrdinalIgnoreCase.Equals(candidate, primaryOverridePath)))
                {
                    best = stamp;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine(ex.Message);
        }
        return best;
    }

    internal static DesktopFileStamp ReadFileStamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length > 0
                ? new DesktopFileStamp(path, info.LastWriteTimeUtc.Ticks, info.Length)
                : default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return default;
        }
    }

    internal static DesktopWallpaperSource? ResolveActiveSource(string? engineFileOrProject)
    {
        if (string.IsNullOrWhiteSpace(engineFileOrProject)) return null;
        try
        {
            string normalized = engineFileOrProject.Trim().Replace('/', Path.DirectorySeparatorChar);
            string fullPath = Path.GetFullPath(normalized);
            string? folder = Directory.Exists(fullPath) ? fullPath : Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return null;

            string projectPath = Path.Combine(folder, "project.json");
            string type = "";
            string? fileRel = null;
            string? previewRel = null;
            string? schemeHex = null;

            var projectInfo = new FileInfo(projectPath);
            if (projectInfo.Exists && projectInfo.Length > 0 && projectInfo.Length <= MaxProjectJsonBytes)
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(projectPath));
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (root.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String)
                        type = typeEl.GetString()?.Trim().ToLowerInvariant() ?? "";
                    if (root.TryGetProperty("file", out var fileEl) && fileEl.ValueKind == JsonValueKind.String)
                        fileRel = fileEl.GetString();
                    if (root.TryGetProperty("preview", out var prevEl) && prevEl.ValueKind == JsonValueKind.String)
                        previewRel = prevEl.GetString();

                    if (root.TryGetProperty("general", out var genEl) && genEl.ValueKind == JsonValueKind.Object)
                    {
                        if (genEl.TryGetProperty("properties", out var propsEl) && propsEl.ValueKind == JsonValueKind.Object &&
                            propsEl.TryGetProperty("schemecolor", out var schemeEl) && schemeEl.ValueKind == JsonValueKind.Object &&
                            schemeEl.TryGetProperty("value", out var valEl) && valEl.ValueKind == JsonValueKind.String)
                        {
                            schemeHex = ThemeVisualAnalyzer.ParseSchemeColorHex(valEl.GetString());
                        }
                        if (schemeHex is null &&
                            genEl.TryGetProperty("subtheme", out var subEl) && subEl.ValueKind == JsonValueKind.Object &&
                            subEl.TryGetProperty("schemecolor", out var subScheme) && subScheme.ValueKind == JsonValueKind.String)
                        {
                            schemeHex = ThemeVisualAnalyzer.ParseSchemeColorHex(subScheme.GetString());
                        }
                    }
                }
            }

            string? directImage = null;
            string? videoPath = null;

            string? candidateMedia = ResolveSafeChildPath(folder, fileRel);
            if (candidateMedia is null && File.Exists(fullPath) &&
                !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileName(fullPath), "project.json"))
            {
                candidateMedia = fullPath;
            }

            if (candidateMedia is not null)
            {
                string ext = Path.GetExtension(candidateMedia).ToLowerInvariant();
                if (ext is ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".jfif")
                {
                    directImage = candidateMedia;
                    if (string.IsNullOrEmpty(type)) type = "image";
                }
                else if (ext is ".mp4" or ".webm" or ".mkv" or ".avi" or ".mov" or ".wmv")
                {
                    videoPath = candidateMedia;
                    if (string.IsNullOrEmpty(type)) type = "video";
                }
            }

            string? scenePkgPath = null;
            if (directImage is null && videoPath is null)
            {
                scenePkgPath = PkgTexUnpacker.FindPrimaryPackageInDirectory(folder);
                if (scenePkgPath is not null && string.IsNullOrEmpty(type))
                    type = "scene";
            }

            string? previewPath = ResolveSafeChildPath(folder, previewRel);
            if (previewPath is null)
            {
                foreach (string fallback in new[] { "preview.jpg", "preview.png", "preview.gif", "preview.webp" })
                {
                    previewPath = ResolveSafeChildPath(folder, fallback);
                    if (previewPath is not null) break;
                }
            }

            if (directImage is null && videoPath is null && scenePkgPath is null && previewPath is null && schemeHex is null)
                return null;

            return new DesktopWallpaperSource(folder, type, directImage, videoPath, previewPath, schemeHex, scenePkgPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            System.Diagnostics.Debug.WriteLine($"ResolveActiveSource failed: {ex.Message}");
            return null;
        }
    }

    private static string? ResolveSafeChildPath(string folder, string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative)) return null;
        try
        {
            string root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            string candidate = Path.GetFullPath(Path.Combine(folder, relative));
            if (!candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
            return File.Exists(candidate) ? candidate : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
