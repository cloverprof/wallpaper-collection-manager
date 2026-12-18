using System.IO;
using System.Runtime.InteropServices;
using WallArchivist.Classification;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace WallArchivist.Services;

internal enum SimilarGroupMatchSummary
{
    FullFrame = 0,
    CroppedOrFramed = 1,
    Mixed = 2
}

internal sealed record SimilarWallpaper(WallpaperInfo Wallpaper, long? FolderBytes, int PreviewWidth = 0, int PreviewHeight = 0);
internal sealed record SimilarWallpaperGroup(SimilarWallpaper[] Members, SimilarGroupMatchSummary MatchSummary);
internal sealed record SimilarWallpaperScan(int Compared, int Total, SimilarWallpaperGroup[] Groups, int IgnoredPairCount = 0);

internal static class SimilarWallpaperScanner
{
    public static Task<SimilarWallpaperScan> ScanAsync(IReadOnlyList<WallpaperInfo> scope, IProgress<int>? progress,
        CancellationToken cancellation, IReadOnlySet<string>? ignoredPairs = null) => Task.Run(async () =>
    {
        var wallpapers = scope.DistinctBy(WorkshopWallpaperReference.ForWallpaper, StringComparer.OrdinalIgnoreCase).ToArray();
        var refs = wallpapers.Select(WorkshopWallpaperReference.ForWallpaper).ToArray();
        var signatures = new WallpaperVisualSignature?[wallpapers.Length];
        var widths = new int[wallpapers.Length];
        var heights = new int[wallpapers.Length];
        var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellation };
        int processed = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, wallpapers.Length), options, async (index, token) =>
        {
            var (sig, width, height) = await ReadSignatureAsync(wallpapers[index].PreviewPath, token);
            signatures[index] = sig;
            widths[index] = width;
            heights[index] = height;
            int done = Interlocked.Increment(ref processed);
            if (done % 10 == 0 || done == wallpapers.Length) progress?.Report(done);
        });

        // Connected-component clustering via Union-Find so groups are order-independent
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

        for (int i = 0; i < wallpapers.Length; i++)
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
                    Union(i, j, kind);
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

    private static async Task<(WallpaperVisualSignature? Signature, int Width, int Height)> ReadSignatureAsync(string? path, CancellationToken cancellation)
    {
        if (string.IsNullOrEmpty(path)) return (null, 0, 0);
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var stream = await file.OpenReadAsync();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0) return (null, 0, 0);
            int width = (int)decoder.PixelWidth;
            int height = (int)decoder.PixelHeight;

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
                if (signature is not null) return (signature, width, height);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException
            or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not compare wallpaper preview: {error.Message}");
        }
        return (null, 0, 0);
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
