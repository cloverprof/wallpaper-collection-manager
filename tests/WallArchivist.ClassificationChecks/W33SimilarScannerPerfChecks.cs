using System.Diagnostics;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class W33SimilarScannerPerfChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckWicScanAndBinaryCacheLifecycle(check);
        CheckParallelPairwisePerformance(check);
        CheckSimilarWindowUiGuards(check);
        Console.WriteLine("W33 similar wallpaper native WIC scanner, cache & UI checks passed.");
    }

    private static void CheckWicScanAndBinaryCacheLifecycle(Action<bool, string> check)
    {
        var tempRoot = Directory.CreateTempSubdirectory("wallarchivist-w33-sim-");
        try
        {
            const int w = 64, h = 36;
            byte[] sceneA = RenderSceneBgra(w, h, seed: 1);
            byte[] sceneABright = AdjustBrightness(sceneA, w, h, add: 36f);
            byte[] sceneB = RenderSceneBgra(w, h, seed: 2);
            byte[] flatBlank = MakeFlatBgra(w, h, 30, 30, 30);

            string p1 = Path.Combine(tempRoot.FullName, "wp1.bmp");
            string p2 = Path.Combine(tempRoot.FullName, "wp2.bmp");
            string p3 = Path.Combine(tempRoot.FullName, "wp3.bmp");
            string p4 = Path.Combine(tempRoot.FullName, "wp4.bmp");
            string cachePath = Path.Combine(tempRoot.FullName, "similar-signatures.v1.bin");

            WriteBmp32(p1, w, h, sceneA);
            WriteBmp32(p2, w, h, sceneABright);
            WriteBmp32(p3, w, h, sceneB);
            WriteBmp32(p4, w, h, flatBlank);

            var scope = new[]
            {
                MakeWp("330001", "Scene A", p1),
                MakeWp("330002", "Scene A Bright", p2),
                MakeWp("330003", "Scene B", p3),
                MakeWp("330004", "Flat Frame", p4)
            };

            // 1. Cold scan via native WIC decodes all previews, creates binary cache, finds exact 1 group (wp1 + wp2)
            var cold = SimilarWallpaperScanner.ScanAsync(scope, progress: null, CancellationToken.None, ignoredPairs: null, cacheFilePath: cachePath)
                .GetAwaiter().GetResult();
            check(cold.Total == 4 && cold.Compared == 3 && cold.Groups.Length == 1
                && cold.Groups[0].Members.Length == 2
                && cold.Groups[0].Members.All(m => m.PreviewWidth == w && m.PreviewHeight == h)
                && File.Exists(cachePath) && new FileInfo(cachePath).Length > 64,
                $"W33 WIC Cold Scan: Compared={cold.Compared}/4, Groups={cold.Groups.Length}, Dimensions={w}x{h}, CacheCreated={File.Exists(cachePath)}");

            // 2. Warm scan hits binary cache and yields identical grouping & dimensions
            var warm = SimilarWallpaperScanner.ScanAsync(scope, progress: null, CancellationToken.None, ignoredPairs: null, cacheFilePath: cachePath)
                .GetAwaiter().GetResult();
            check(warm.Compared == 3 && warm.Groups.Length == 1 && warm.Groups[0].Members.Length == 2
                && warm.Groups[0].Members.All(m => m.PreviewWidth == w && m.PreviewHeight == h),
                "W33 Binary Cache Hit: Warm scan reproduces identical similar group and preview dimensions");

            // 3. Cache invalidation when preview file changes (replace wp2 with distinct sceneC + bump timestamp)
            byte[] sceneC = RenderSceneBgra(w, h, seed: 3);
            WriteBmp32(p2, w, h, sceneC);
            File.SetLastWriteTimeUtc(p2, File.GetLastWriteTimeUtc(p2).AddSeconds(5));
            var afterModify = SimilarWallpaperScanner.ScanAsync(scope, progress: null, CancellationToken.None, ignoredPairs: null, cacheFilePath: cachePath)
                .GetAwaiter().GetResult();
            check(afterModify.Compared == 3 && afterModify.Groups.Length == 0,
                $"W33 Cache Invalidation: Modified preview invalidates cache entry cleanly (groups={afterModify.Groups.Length})");

            // 4. Restore matching image + corrupt/truncate the binary cache file -> graceful recovery with fresh WIC decode
            WriteBmp32(p2, w, h, sceneABright);
            File.SetLastWriteTimeUtc(p2, File.GetLastWriteTimeUtc(p2).AddSeconds(10));
            File.WriteAllBytes(cachePath, [0x57, 0x41, 0x53, 0x49, 0x4D, 0x30, 0x30, 0x31, 0x01, 0x00, 0x00, 0x00, 0x05]);
            var recovered = SimilarWallpaperScanner.ScanAsync(scope, progress: null, CancellationToken.None, ignoredPairs: null, cacheFilePath: cachePath)
                .GetAwaiter().GetResult();
            check(recovered.Compared == 3 && recovered.Groups.Length == 1 && recovered.Groups[0].Members.Length == 2,
                "W33 Cache Corruption Recovery: Truncated/corrupt cache file falls back cleanly to fresh WIC decode");
        }
        finally
        {
            try { tempRoot.Delete(recursive: true); } catch { }
        }
    }

    private static void CheckParallelPairwisePerformance(Action<bool, string> check)
    {
        // Build 320 diverse signatures (51,040 pairs) + 1 embedded zoom-crop duplicate pair; assert < 2000ms and exact detection
        const int count = 320;
        const int w = 32, h = 32;
        var sigs = new WallpaperVisualSignature[count];
        for (int i = 0; i < count - 1; i++)
        {
            byte[] px = RenderSceneBgra(w, h, seed: 100 + i);
            sigs[i] = SimilarWallpaperMatcher.CreateSignature(px, w, h, 16.0 / 9.0)!;
        }
        byte[] dupBright = AdjustBrightness(RenderSceneBgra(w, h, seed: 100), w, h, add: 30f);
        sigs[count - 1] = SimilarWallpaperMatcher.CreateSignature(dupBright, w, h, 16.0 / 9.0)!;

        var sw = Stopwatch.StartNew();
        int hits = 0;
        bool targetFound = false;
        Parallel.For(0, count, i =>
        {
            var a = sigs[i];
            for (int j = i + 1; j < count; j++)
            {
                if (SimilarWallpaperMatcher.ClassifyMatch(a, sigs[j]) != SimilarMatchKind.None)
                {
                    Interlocked.Increment(ref hits);
                    if (i == 0 && j == count - 1) targetFound = true;
                }
            }
        });
        sw.Stop();
        check(targetFound && sw.ElapsedMilliseconds < 2000,
            $"W33 SIMD+Parallel Matcher: 320-item O(N^2) (51,040 pairs) completed in {sw.ElapsedMilliseconds}ms, targetFound={targetFound}, hits={hits}");
    }

    private static void CheckSimilarWindowUiGuards(Action<bool, string> check)
    {
        string? repoRoot = FindRepoRoot();
        check(repoRoot is not null, "W33: Located repository root for SimilarWallpapersWindow UI guards");
        if (repoRoot is null) return;

        string xaml = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "SimilarWallpapersWindow.xaml"));
        string cs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "SimilarWallpapersWindow.xaml.cs"));
        string scannerCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "SimilarWallpaperScanner.cs"));

        check(cs.Contains("_footerGlazeBrush", StringComparison.Ordinal)
            && cs.Contains("0x32, 0x08, 0x0D, 0x16", StringComparison.Ordinal)
            && cs.Contains("StatusFooterBorder.Background = _footerGlazeBrush;", StringComparison.Ordinal),
            "W33 SimilarWindow: StatusFooterBorder uses 0x32 dark-glass glaze in dark live-glass");

        check(cs.Contains("FooterHintText.Text = UiText.Get(\"F1 快捷键\");", StringComparison.Ordinal)
            && !cs.Contains("← / → 翻组 · Esc 关闭", StringComparison.Ordinal),
            "W33 SimilarWindow: Duplicate navigation copy removed in favor of concise F1 shortcut hint");

        check(xaml.Contains("TabIndex=\"100\"", StringComparison.Ordinal)
            && xaml.Contains("AllowFocusOnInteraction=\"False\"", StringComparison.Ordinal)
            && cs.Contains("GroupPickerCombo.Focus(FocusState.Programmatic)", StringComparison.Ordinal),
            "W33 SimilarWindow: Initial focus avoids white focus box on titlebar ShortcutsHelpButton");

        check(!scannerCs.Contains("StorageFile.GetFileFromPathAsync", StringComparison.Ordinal)
            && scannerCs.Contains("CreateDecoderFromFilename", StringComparison.Ordinal)
            && scannerCs.Contains("FileSystemEnumerable<long>", StringComparison.Ordinal),
            "W33 Scanner: Native WIC pipeline replaces WinRT StorageFile broker and uses FileSystemEnumerable");
    }

    private static WallpaperInfo MakeWp(string id, string title, string previewPath) => new()
    {
        WorkshopId = id,
        Title = title,
        WallpaperType = "scene",
        PreviewPath = previewPath,
        ProjectJsonPath = Path.Combine(Path.GetDirectoryName(previewPath)!, $"{id}.json"),
        CachedDiskBytes = 1024 * 1024
    };

    private static void WriteBmp32(string path, int width, int height, byte[] bgraTopDown)
    {
        int pixelBytes = width * height * 4;
        int fileSize = 54 + pixelBytes;
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var bw = new BinaryWriter(fs);
        bw.Write((byte)'B'); bw.Write((byte)'M');
        bw.Write(fileSize);
        bw.Write(0);
        bw.Write(54);
        bw.Write(40);
        bw.Write(width);
        bw.Write(-height); // top-down DIB
        bw.Write((ushort)1);
        bw.Write((ushort)32);
        bw.Write(0);
        bw.Write(pixelBytes);
        bw.Write(2835);
        bw.Write(2835);
        bw.Write(0);
        bw.Write(0);
        bw.Write(bgraTopDown);
    }

    private static byte[] MakeFlatBgra(int w, int h, byte r, byte g, byte b)
    {
        var buf = new byte[w * h * 4];
        for (int i = 0; i < w * h * 4; i += 4) { buf[i] = b; buf[i + 1] = g; buf[i + 2] = r; buf[i + 3] = 255; }
        return buf;
    }

    private static byte[] AdjustBrightness(byte[] src, int w, int h, float add)
    {
        var dst = new byte[src.Length];
        for (int i = 0; i < w * h * 4; i += 4)
        {
            for (int c = 0; c < 3; c++)
                dst[i + c] = (byte)Math.Clamp((int)MathF.Round(src[i + c] + add), 0, 255);
            dst[i + 3] = src[i + 3];
        }
        return dst;
    }

    private static byte[] RenderSceneBgra(int w, int h, int seed)
    {
        var buf = new byte[w * h * 4];
        var rng = new Random(seed * 7919 + 17);
        float cx1 = (float)rng.NextDouble();
        float cy1 = (float)rng.NextDouble();
        float cx2 = (float)rng.NextDouble();
        float cy2 = (float)rng.NextDouble();
        float freqX = 2.0f + (float)rng.NextDouble() * 5.0f;
        float freqY = 2.0f + (float)rng.NextDouble() * 5.0f;
        float phase = (float)rng.NextDouble() * MathF.PI * 2f;
        float rBias = 35f + (float)rng.NextDouble() * 110f;
        float gBias = 35f + (float)rng.NextDouble() * 110f;
        float bBias = 35f + (float)rng.NextDouble() * 110f;

        for (int y = 0; y < h; y++)
        {
            float ny = y / (float)Math.Max(1, h - 1);
            for (int x = 0; x < w; x++)
            {
                float nx = x / (float)Math.Max(1, w - 1);
                float wave = 0.5f + 0.5f * MathF.Sin(nx * freqX + ny * freqY + phase);
                float d1 = (nx - cx1) * (nx - cx1) + (ny - cy1) * (ny - cy1);
                float d2 = (nx - cx2) * (nx - cx2) + (ny - cy2) * (ny - cy2);
                float r = rBias + 95f * wave + (d1 < 0.05f ? 90f : 0f);
                float g = gBias + 85f * (1f - wave) + (d2 < 0.06f ? 80f : 0f);
                float b = bBias + 90f * MathF.Cos(nx * freqY - ny * freqX + phase) * 0.5f + 45f;
                if (nx > cx1 && ny < cy2) { r *= 0.45f; g *= 1.15f; }
                int o = (y * w + x) * 4;
                buf[o] = (byte)Math.Clamp((int)b, 0, 255);
                buf[o + 1] = (byte)Math.Clamp((int)g, 0, 255);
                buf[o + 2] = (byte)Math.Clamp((int)r, 0, 255);
                buf[o + 3] = 255;
            }
        }
        return buf;
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "WallArchivist", "WallArchivist.csproj")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }
}
