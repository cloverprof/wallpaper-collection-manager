using System.Collections.Concurrent;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class W35LocalVisionWicChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckWicCenterCropAndIndexedFallback(check);
        CheckVisualVibeParallelWicScanAndZeroLohChurn(check);
        CheckBoundedPipelineCancellationAndDrain(check);
        CheckStaticLocalVisionGuards(check);
        Console.WriteLine("W35 native WIC 224x224 zero-LOH visual scanner & bounded pipeline checks passed.");
    }

    private static void CheckWicCenterCropAndIndexedFallback(Action<bool, string> check)
    {
        var tempRoot = Directory.CreateTempSubdirectory("wallarchivist-w35-wic-");
        try
        {
            // 1. 320x180 wide 32bpp BMP: red left margin, solid vivid blue center 180x180, red right margin.
            // Center-crop to 224x224 MUST discard left/right red margins and classify cleanly as "blue"!
            string widePath = Path.Combine(tempRoot.FullName, "wide-blue-center.bmp");
            WriteWideCenterColorBmp32(widePath, width: 320, height: 180,
                edgeR: 210, edgeG: 20, edgeB: 20,
                centerR: 18, centerG: 48, centerB: 180);

            // 2. 8-bit indexed palette BMP (exercises converter-then-scaler fallback for indexed formats)
            string indexedPath = Path.Combine(tempRoot.FullName, "indexed-green.bmp");
            WriteIndexed8Bmp(indexedPath, width: 64, height: 64, r: 36, g: 184, b: 78);

            // 3. Too-small 8x8 BMP -> rejected cleanly (< 16px guard)
            string tinyPath = Path.Combine(tempRoot.FullName, "tiny.bmp");
            WriteIndexed8Bmp(tinyPath, width: 8, height: 8, r: 200, g: 200, b: 200);

            var sharedBuf = new byte[WicVisualFrameDecoder.FrameByteLength];
            using var session = new WicVisualFrameDecoder.DecodeSession();
            check(session.IsAvailable, "W35 WIC: Native IWICImagingFactory session initializes cleanly");

            bool okWide = session.TryDecodeCenterCrop224(widePath, sharedBuf);
            var wideAnalysis = VisualPixelStyleAnalyzer.AnalyzeBgra(sharedBuf, 224, 224);
            check(okWide && wideAnalysis.ColorTones.SequenceEqual(["blue"]),
                $"W35 WIC: 320x180 center-crop discards outer red margins and yields exact 'blue' tone (ok={okWide}, tones=[{string.Join(",", wideAnalysis.ColorTones)}])");

            bool okIndexed = session.TryDecodeCenterCrop224(indexedPath, sharedBuf);
            var indexedAnalysis = VisualPixelStyleAnalyzer.AnalyzeBgra(sharedBuf, 224, 224);
            check(okIndexed && indexedAnalysis.ColorTones.SequenceEqual(["green"]),
                $"W35 WIC: 8bpp indexed BMP decodes cleanly via converter fallback to 'green' (ok={okIndexed}, tones=[{string.Join(",", indexedAnalysis.ColorTones)}])");

            bool okTiny = session.TryDecodeCenterCrop224(tinyPath, sharedBuf);
            bool okMissing = session.TryDecodeCenterCrop224(Path.Combine(tempRoot.FullName, "does-not-exist.bmp"), sharedBuf);
            check(!okTiny && !okMissing,
                "W35 WIC: Rejects <16px frames and missing paths safely without throwing");
        }
        finally
        {
            try { tempRoot.Delete(recursive: true); } catch { }
        }
    }

    private static void CheckVisualVibeParallelWicScanAndZeroLohChurn(Action<bool, string> check)
    {
        var tempRoot = Directory.CreateTempSubdirectory("wallarchivist-w35-vibe-");
        try
        {
            const int count = 24;
            var candidates = new List<VisualVibeCandidate>(count);
            for (int i = 0; i < count; i++)
            {
                string path = Path.Combine(tempRoot.FullName, $"wp_{i}.bmp");
                if (i % 2 == 0)
                    WriteIndexed8Bmp(path, 64, 64, r: 20, g: 52, b: 170); // blue
                else
                    WriteIndexed8Bmp(path, 64, 64, r: 215, g: 130, b: 28); // orange
                candidates.Add(new VisualVibeCandidate($"workshop:{350000 + i}", path));
            }
            // Add 1 unreadable path to confirm graceful skip
            candidates.Add(new VisualVibeCandidate("workshop:359999", Path.Combine(tempRoot.FullName, "missing.bmp")));

            string noModelsDir = Path.Combine(tempRoot.FullName, "no-models");
            using var noEncoder = new LocalVisualClassifier(noModelsDir, TimeSpan.FromMilliseconds(100));
            var pixelClassifier = new VisualVibeClassifier(noEncoder, noModelsDir);
            var index = new VisualStyleIndex(tempRoot.FullName);

            var report = VisualVibeScanner.ScanWithWicAsync(candidates, index, pixelClassifier, forceRescan: false)
                .GetAwaiter().GetResult();
            check(report.ScannedCount == count && report.SkippedUnreadableCount == 1 && !report.Canceled
                && index.Count == count
                && index.TryGet("workshop:350000", out var eEven) && eEven.ColorTones.SequenceEqual(["blue"])
                && index.TryGet("workshop:350001", out var eOdd) && eOdd.ColorTones.SequenceEqual(["orange"]),
                $"W35 VisualVibeScanner.ScanWithWicAsync: Parallel WIC scan indexed {report.ScannedCount}/{count} accurately with 1 unreadable skipped");

            // Measure bounded pipeline allocation delta over 20 frames after warm-up: must stay well below 20 * 200KB (4 MB) LOH churn!
            var warmList = candidates.Take(count).ToArray();
            int decodedWarm = 0;
            WicVisualFrameDecoder.RunBoundedPipelineAsync(
                warmList,
                static c => c.PreviewPath,
                onDecoded: (_, span, w, h) =>
                {
                    if (w == 224 && h == 224 && span.Length == WicVisualFrameDecoder.FrameByteLength)
                        decodedWarm++;
                },
                onSkipped: _ => { },
                cancellationToken: CancellationToken.None,
                maxBuffered: 4,
                decodeWorkers: 2).GetAwaiter().GetResult();
            check(decodedWarm == count, $"W35 BoundedPipeline: Warm run decoded all {decodedWarm}/{count} 224x224 frames");

            long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
            int decodedMeasured = 0;
            WicVisualFrameDecoder.RunBoundedPipelineAsync(
                warmList,
                static c => c.PreviewPath,
                onDecoded: (_, _, _, _) => decodedMeasured++,
                onSkipped: _ => { },
                cancellationToken: CancellationToken.None,
                maxBuffered: 4,
                decodeWorkers: 2).GetAwaiter().GetResult();
            long allocAfter = GC.GetTotalAllocatedBytes(precise: true);
            long allocDelta = allocAfter - allocBefore;
            // Without ArrayPool reuse, 24 * 200,704 = 4,816,896 bytes of LOH alone! With ArrayPool, total alloc should be < 512 KB.
            check(decodedMeasured == count && allocDelta < 1_000_000,
                $"W35 Zero-LOH Reuse: 24-frame bounded pipeline allocated only {allocDelta:N0} B (vs 4.8 MB raw LOH without pooling)");
        }
        finally
        {
            try { tempRoot.Delete(recursive: true); } catch { }
        }
    }

    private static void CheckBoundedPipelineCancellationAndDrain(Action<bool, string> check)
    {
        var tempRoot = Directory.CreateTempSubdirectory("wallarchivist-w35-cancel-");
        try
        {
            var paths = new List<string>(16);
            for (int i = 0; i < 16; i++)
            {
                string p = Path.Combine(tempRoot.FullName, $"c_{i}.bmp");
                WriteIndexed8Bmp(p, 48, 48, r: 40, g: 120, b: 200);
                paths.Add(p);
            }

            using var cts = new CancellationTokenSource();
            int seen = 0;
            bool threwCanceled = false;
            try
            {
                WicVisualFrameDecoder.RunBoundedPipelineAsync(
                    paths,
                    static p => p,
                    onDecoded: (_, _, _, _) =>
                    {
                        if (++seen >= 3) cts.Cancel();
                    },
                    onSkipped: _ => { },
                    cancellationToken: cts.Token,
                    maxBuffered: 4,
                    decodeWorkers: 2).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                threwCanceled = true;
            }

            check(threwCanceled && seen >= 3 && seen < 16,
                $"W35 BoundedPipeline Cancellation: Stopped promptly after {seen}/16 items and drained cleanly");
        }
        finally
        {
            try { tempRoot.Delete(recursive: true); } catch { }
        }
    }

    private static void CheckStaticLocalVisionGuards(Action<bool, string> check)
    {
        string? repoRoot = FindRepoRoot();
        check(repoRoot is not null, "W35: Located repository root for LocalVision static guards");
        if (repoRoot is null) return;

        string localVisionCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "ViewModels", "MainViewModel.LocalVision.cs"));
        string vibeScannerCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "VisualVibeScanner.cs"));

        check(!localVisionCs.Contains("Windows.Graphics.Imaging", StringComparison.Ordinal)
            && !localVisionCs.Contains("BitmapDecoder.CreateAsync", StringComparison.Ordinal)
            && !localVisionCs.Contains("DetachPixelData", StringComparison.Ordinal)
            && localVisionCs.Contains("VisualVibeScanner.ScanWithWicAsync", StringComparison.Ordinal)
            && localVisionCs.Contains("WicVisualFrameDecoder.RunBoundedPipelineAsync", StringComparison.Ordinal),
            "W35 Static Guard: MainViewModel.LocalVision removes WinRT BitmapDecoder/DetachPixelData LOH path and wires native WIC pipelines");

        check(vibeScannerCs.Contains("ScanWithWicAsync", StringComparison.Ordinal)
            && vibeScannerCs.Contains("WicVisualFrameDecoder.DecodeSession", StringComparison.Ordinal)
            && vibeScannerCs.Contains("WicVisualFrameDecoder.RunBoundedPipelineAsync", StringComparison.Ordinal),
            "W35 Static Guard: VisualVibeScanner provides parallel pixel-only WIC path and bounded semantic WIC pipeline");
    }

    private static void WriteWideCenterColorBmp32(
        string path, int width, int height,
        byte edgeR, byte edgeG, byte edgeB,
        byte centerR, byte centerG, byte centerB)
    {
        int pixelBytes = width * height * 4;
        var bgra = new byte[pixelBytes];
        int margin = (width - height) / 2;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                bool inCenter = x >= margin && x < width - margin;
                int o = (y * width + x) * 4;
                bgra[o] = inCenter ? centerB : edgeB;
                bgra[o + 1] = inCenter ? centerG : edgeG;
                bgra[o + 2] = inCenter ? centerR : edgeR;
                bgra[o + 3] = 255;
            }
        }
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var bw = new BinaryWriter(fs);
        bw.Write((byte)'B'); bw.Write((byte)'M');
        bw.Write(54 + pixelBytes);
        bw.Write(0);
        bw.Write(54);
        bw.Write(40);
        bw.Write(width);
        bw.Write(-height);
        bw.Write((ushort)1);
        bw.Write((ushort)32);
        bw.Write(0);
        bw.Write(pixelBytes);
        bw.Write(2835);
        bw.Write(2835);
        bw.Write(0);
        bw.Write(0);
        bw.Write(bgra);
    }

    private static void WriteIndexed8Bmp(string path, int width, int height, byte r, byte g, byte b)
    {
        int stride = (width + 3) & ~3;
        int pixelBytes = stride * height;
        int paletteBytes = 256 * 4;
        int dataOffset = 54 + paletteBytes;
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var bw = new BinaryWriter(fs);
        bw.Write((byte)'B'); bw.Write((byte)'M');
        bw.Write(dataOffset + pixelBytes);
        bw.Write(0);
        bw.Write(dataOffset);
        bw.Write(40);
        bw.Write(width);
        bw.Write(-height);
        bw.Write((ushort)1);
        bw.Write((ushort)8);
        bw.Write(0);
        bw.Write(pixelBytes);
        bw.Write(2835);
        bw.Write(2835);
        bw.Write(256);
        bw.Write(256);
        for (int i = 0; i < 256; i++)
        {
            bw.Write(b);
            bw.Write(g);
            bw.Write(r);
            bw.Write((byte)0);
        }
        bw.Write(new byte[pixelBytes]);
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
