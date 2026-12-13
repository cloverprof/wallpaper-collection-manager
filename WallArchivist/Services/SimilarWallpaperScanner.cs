using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace WallArchivist.Services;

internal sealed record SimilarWallpaper(WallpaperInfo Wallpaper, long? FolderBytes);
internal sealed record SimilarWallpaperScan(int Compared, int Total, SimilarWallpaper[][] Groups);

internal static class SimilarWallpaperScanner
{
    public static Task<SimilarWallpaperScan> ScanAsync(IReadOnlyList<WallpaperInfo> scope, IProgress<int>? progress,
        CancellationToken cancellation) => Task.Run(async () =>
    {
        var wallpapers = scope.DistinctBy(WorkshopWallpaperReference.ForWallpaper, StringComparer.OrdinalIgnoreCase).ToArray();
        var signatures = new WallpaperVisualSignature?[wallpapers.Length];
        var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellation };
        int processed = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, wallpapers.Length), options, async (index, token) =>
        {
            signatures[index] = await ReadSignatureAsync(wallpapers[index].PreviewPath, token);
            int done = Interlocked.Increment(ref processed);
            if (done % 10 == 0 || done == wallpapers.Length) progress?.Report(done);
        });

        // Connected-component clustering via Union-Find so groups are order-independent
        var parent = Enumerable.Range(0, wallpapers.Length).ToArray();
        int Find(int x)
        {
            while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; }
            return x;
        }
        void Union(int a, int b)
        {
            int ra = Find(a), rb = Find(b);
            if (ra != rb) parent[Math.Max(ra, rb)] = Math.Min(ra, rb);
        }

        for (int i = 0; i < wallpapers.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (signatures[i] is not { } reference) continue;
            for (int j = i + 1; j < wallpapers.Length; j++)
            {
                if (signatures[j] is { } candidate && SimilarWallpaperMatcher.IsSimilar(reference, candidate))
                    Union(i, j);
            }
        }

        var buckets = new Dictionary<int, List<int>>();
        for (int i = 0; i < wallpapers.Length; i++)
        {
            if (signatures[i] is null) continue;
            int root = Find(i);
            if (!buckets.TryGetValue(root, out var list)) buckets[root] = list = [];
            list.Add(i);
        }

        var groups = new List<SimilarWallpaper[]>();
        foreach (var members in buckets.Values)
        {
            if (members.Count < 2) continue;
            cancellation.ThrowIfCancellationRequested();
            groups.Add(members.Select(index => new SimilarWallpaper(wallpapers[index],
                FolderSize(wallpapers[index], cancellation))).ToArray());
        }
        return new SimilarWallpaperScan(signatures.Count(signature => signature is not null), wallpapers.Length, groups.ToArray());
    }, cancellation);

    private static async Task<WallpaperVisualSignature?> ReadSignatureAsync(string? path, CancellationToken cancellation)
    {
        if (string.IsNullOrEmpty(path)) return null;
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var stream = await file.OpenReadAsync();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0) return null;

            uint count = decoder.FrameCount;
            uint[] frames = count > 1 ? [0, 1, count / 8, count / 4, count / 2, count - 1] : [0];
            var scale = new BitmapTransform
            {
                ScaledWidth = SimilarWallpaperMatcher.SampleSize,
                ScaledHeight = SimilarWallpaperMatcher.SampleSize,
                InterpolationMode = BitmapInterpolationMode.Fant
            };
            foreach (uint index in frames.Distinct())
            {
                cancellation.ThrowIfCancellationRequested();
                var frame = await decoder.GetFrameAsync(index);
                if (frame.PixelWidth != decoder.PixelWidth || frame.PixelHeight != decoder.PixelHeight) continue;
                var pixels = await frame.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, scale,
                    ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
                var signature = SimilarWallpaperMatcher.CreateSignature(
                    pixels.DetachPixelData(),
                    SimilarWallpaperMatcher.SampleSize,
                    SimilarWallpaperMatcher.SampleSize,
                    frame.PixelWidth / (double)frame.PixelHeight);
                if (signature is not null) return signature;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException
            or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not compare wallpaper preview: {error.Message}");
        }
        return null;
    }

    private static long? FolderSize(WallpaperInfo wallpaper, CancellationToken cancellation)
    {
        if (wallpaper.CachedDiskBytes > 0) return wallpaper.CachedDiskBytes;
        if (wallpaper.ProjectJsonPath is not { } path || Path.GetDirectoryName(path) is not { } directory) return null;
        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = System.IO.FileAttributes.ReparsePoint
            };
            long size = 0;
            foreach (string file in Directory.EnumerateFiles(directory, "*", options))
            {
                cancellation.ThrowIfCancellationRequested();
                try { size += new FileInfo(file).Length; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            return size;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }
}
