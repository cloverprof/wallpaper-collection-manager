using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace WallpaperDockWinUI.Services;

internal sealed record SimilarWallpaper(WallpaperInfo Wallpaper, long? FolderBytes);
internal sealed record SimilarWallpaperScan(int Compared, int Total, SimilarWallpaper[][] Groups);

internal static class SimilarWallpaperScanner
{
    private const int GridSize = 9;
    private sealed record Signature(ulong Across, ulong Down, double Aspect, int Red, int Green, int Blue);

    public static Task<SimilarWallpaperScan> ScanAsync(IReadOnlyList<WallpaperInfo> scope, IProgress<int>? progress,
        CancellationToken cancellation) => Task.Run(async () =>
    {
        var wallpapers = scope.DistinctBy(WorkshopWallpaperReference.ForWallpaper, StringComparer.OrdinalIgnoreCase).ToArray();
        var signatures = new Signature?[wallpapers.Length];
        var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellation };
        int processed = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, wallpapers.Length), options, async (index, token) =>
        {
            signatures[index] = await ReadSignatureAsync(wallpapers[index].PreviewPath, token);
            int done = Interlocked.Increment(ref processed);
            if (done % 10 == 0 || done == wallpapers.Length) progress?.Report(done);
        });

        var used = new HashSet<int>();
        var groups = new List<SimilarWallpaper[]>();
        for (int i = 0; i < wallpapers.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (signatures[i] is not { } reference || used.Contains(i)) continue;
            var similar = new List<int>();
            for (int j = i + 1; j < wallpapers.Length; j++)
                if (!used.Contains(j) && signatures[j] is { } candidate && IsSimilar(reference, candidate))
                    similar.Add(j);
            if (similar.Count == 0) continue;
            used.UnionWith(similar);
            similar.Insert(0, i);
            groups.Add(similar.Select(index => new SimilarWallpaper(wallpapers[index],
                FolderSize(wallpapers[index], cancellation))).ToArray());
        }
        return new SimilarWallpaperScan(signatures.Count(signature => signature is not null), wallpapers.Length, groups.ToArray());
    }, cancellation);

    private static async Task<Signature?> ReadSignatureAsync(string? path, CancellationToken cancellation)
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
            var scale = new BitmapTransform { ScaledWidth = GridSize, ScaledHeight = GridSize };
            foreach (uint index in frames.Distinct())
            {
                cancellation.ThrowIfCancellationRequested();
                var frame = await decoder.GetFrameAsync(index);
                if (frame.PixelWidth != decoder.PixelWidth || frame.PixelHeight != decoder.PixelHeight) continue;
                var pixels = await frame.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, scale,
                    ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
                var signature = CreateSignature(pixels.DetachPixelData(), frame.PixelWidth / (double)frame.PixelHeight);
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

    private static Signature? CreateSignature(byte[] pixels, double aspect)
    {
        const int samples = GridSize * GridSize;
        if (pixels.Length != samples * 4) return null;
        Span<int> luminance = stackalloc int[samples];
        int red = 0, green = 0, blue = 0, visible = 0;
        int darkest = 255, lightest = 0;
        for (int i = 0; i < samples; i++)
        {
            int offset = i * 4;
            int alpha = pixels[offset + 3];
            int b = pixels[offset] * alpha / 255;
            int g = pixels[offset + 1] * alpha / 255;
            int r = pixels[offset + 2] * alpha / 255;
            int light = (r * 3 + g * 6 + b) / 10;
            luminance[i] = light;
            darkest = Math.Min(darkest, light);
            lightest = Math.Max(lightest, light);
            red += r;
            green += g;
            blue += b;
            if (alpha > 32) visible++;
        }
        if (lightest - darkest < 17 || visible < samples / 4) return null;

        ulong across = 0, down = 0;
        for (int y = 0; y < GridSize - 1; y++)
            for (int x = 0; x < GridSize - 1; x++)
            {
                int index = y * GridSize + x;
                int light = luminance[index];
                across = (across << 1) | (light > luminance[index + 1] ? 1UL : 0UL);
                down = (down << 1) | (light > luminance[index + GridSize] ? 1UL : 0UL);
            }
        return new(across, down, aspect, red / samples, green / samples, blue / samples);
    }

    private static bool IsSimilar(Signature left, Signature right) =>
        Math.Max(left.Aspect, right.Aspect) <= Math.Min(left.Aspect, right.Aspect) * 1.25
        && Math.Abs(left.Red - right.Red) + Math.Abs(left.Green - right.Green) + Math.Abs(left.Blue - right.Blue) <= 72
        && BitOperations.PopCount(left.Across ^ right.Across) + BitOperations.PopCount(left.Down ^ right.Down) <= 13;

    private static long? FolderSize(WallpaperInfo wallpaper, CancellationToken cancellation)
    {
        if (wallpaper.ProjectJsonPath is not { } path || Path.GetDirectoryName(path) is not { } directory) return null;
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = System.IO.FileAttributes.ReparsePoint };
            long size = 0;
            foreach (string file in Directory.EnumerateFiles(directory, "*", options))
            {
                cancellation.ThrowIfCancellationRequested();
                size += new FileInfo(file).Length;
            }
            return size;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }
}
