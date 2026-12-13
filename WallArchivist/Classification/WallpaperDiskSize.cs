using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using WallArchivist.Services;

namespace WallArchivist.Classification;

internal static class WallpaperDiskSize
{
    private const long KiB = 1024L;
    private const long MiB = 1024L * 1024L;
    private const long GiB = 1024L * 1024L * 1024L;

    public static string FormatCompact(long bytes)
    {
        if (bytes <= 0) return "";
        if (bytes < MiB)
        {
            long k = Math.Max(1L, (long)Math.Round(bytes / (double)KiB, MidpointRounding.AwayFromZero));
            return k < 1024 ? $"{k}K" : "1M";
        }
        if (bytes < GiB)
        {
            long m = Math.Max(1L, (long)Math.Round(bytes / (double)MiB, MidpointRounding.AwayFromZero));
            return m < 1024 ? $"{m}M" : "1.0G";
        }

        double g = bytes / (double)GiB;
        return g.ToString("0.0", CultureInfo.InvariantCulture) + "G";
    }

    public static long MeasureWallpaperBytes(string? projectJsonPath)
    {
        if (string.IsNullOrWhiteSpace(projectJsonPath) || !File.Exists(projectJsonPath)) return 0;
        string? directory = Path.GetDirectoryName(projectJsonPath);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return 0;

        try
        {
            long total = 0;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*", options))
            {
                try { total += file.Length; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Debug.WriteLine($"Skipped unreadable file while measuring size ({file.FullName}): {error.Message}");
                }
            }
            return total;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    public static Dictionary<string, long> MeasureMissing(IEnumerable<WallpaperInfo> wallpapers,
        IReadOnlyDictionary<string, long> existing)
    {
        var missing = wallpapers.Select(wallpaper => wallpaper.ProjectJsonPath)
            .Where(path => !string.IsNullOrWhiteSpace(path) && !existing.ContainsKey(path!))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (missing.Length == 0)
            return new Dictionary<string, long>(existing, StringComparer.OrdinalIgnoreCase);

        var result = new ConcurrentDictionary<string, long>(existing, StringComparer.OrdinalIgnoreCase);
        Parallel.ForEach(missing, new ParallelOptions { MaxDegreeOfParallelism = 8 }, path =>
            result[path!] = MeasureWallpaperBytes(path));
        return new Dictionary<string, long>(result, StringComparer.OrdinalIgnoreCase);
    }
}
