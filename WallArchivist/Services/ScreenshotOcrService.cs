using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;
using Windows.Storage.Streams;

namespace WallArchivist.Services;

internal sealed record OcrAvailabilityStatus(
    bool IsAvailable,
    bool HasChineseRecognizer,
    string? LanguageTag,
    string? WarningMessage);

internal sealed record ScreenshotRecognitionBatchResult(
    string SourceLabel,
    int ImageWidth,
    int ImageHeight,
    bool IsDarkBackground,
    int EstimatedColumns,
    OcrAvailabilityStatus OcrStatus,
    IReadOnlyList<(DetectedScreenshotCard Card, byte[] CoverBgra, CleanedScreenshotTitle Analysis)> Cards);

internal static class ScreenshotOcrService
{
    private static readonly Lazy<(OcrAvailabilityStatus Status, OcrEngine? Engine)> CachedOcr = new(() =>
    {
        var status = ProbeOcrAvailabilityUncached();
        if (!status.IsAvailable || string.IsNullOrWhiteSpace(status.LanguageTag))
            return (status, null);
        try
        {
            return (status, OcrEngine.TryCreateFromLanguage(new Language(status.LanguageTag)));
        }
        catch (Exception ex) when (ex is COMException or ArgumentException)
        {
            return (status, null);
        }
    }, LazyThreadSafetyMode.ExecutionAndPublication);

    public static OcrAvailabilityStatus ProbeOcrAvailability() => CachedOcr.Value.Status;

    private static OcrAvailabilityStatus ProbeOcrAvailabilityUncached()
    {
        try
        {
            var langs = OcrEngine.AvailableRecognizerLanguages;
            if (langs is null || langs.Count == 0)
            {
                return new OcrAvailabilityStatus(
                    IsAvailable: false,
                    HasChineseRecognizer: false,
                    LanguageTag: null,
                    WarningMessage: UiText.Get("系统未安装 Windows OCR 语言包，已保留截图封面；请手动输入搜索词，或在 Windows 设置 → 时间和语言中安装中文（简体）语言包。"));
            }

            var zh = langs.FirstOrDefault(l => l.LanguageTag.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase))
                  ?? langs.FirstOrDefault(l => l.LanguageTag.StartsWith("zh-CN", StringComparison.OrdinalIgnoreCase))
                  ?? langs.FirstOrDefault(l => l.LanguageTag.StartsWith("zh", StringComparison.OrdinalIgnoreCase));
            if (zh is not null && OcrEngine.TryCreateFromLanguage(zh) is not null)
            {
                return new OcrAvailabilityStatus(true, true, zh.LanguageTag, null);
            }

            var fallback = langs.FirstOrDefault(l => l.LanguageTag.StartsWith("en", StringComparison.OrdinalIgnoreCase)) ?? langs[0];
            if (OcrEngine.TryCreateFromLanguage(fallback) is not null)
            {
                string tag = fallback.LanguageTag;
                return new OcrAvailabilityStatus(
                    IsAvailable: true,
                    HasChineseRecognizer: false,
                    LanguageTag: tag,
                    WarningMessage: UiText.Format($"未检测到中文 OCR 语言包（当前仅可用 {tag}），中文标题识别可能不完整，可在每行手动修词。"));
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or NotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine($"OCR probe failed: {ex.GetType().Name}");
        }

        return new OcrAvailabilityStatus(
            IsAvailable: false,
            HasChineseRecognizer: false,
            LanguageTag: null,
            WarningMessage: UiText.Get("本机 Windows OCR 引擎暂不可用，已保留截图封面；可手动输入搜索词或切换到文本粘贴模式。"));
    }

    public const int MaxBatchImageFiles = 16;
    public const long MaxImageFileBytes = 32L * 1024 * 1024;

    public static async Task<DecodedImageBuffer?> DecodeImageStreamAsync(
        IRandomAccessStream stream,
        CancellationToken ct,
        int maxDimension = 4096)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            if (stream.Size == 0 || stream.Size > (ulong)MaxImageFileBytes)
                return null;
            var decoder = await BitmapDecoder.CreateAsync(stream).AsTask();
            ct.ThrowIfCancellationRequested();
            if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0) return null;

            uint w = decoder.PixelWidth;
            uint h = decoder.PixelHeight;
            uint maxDim = (uint)Math.Clamp(maxDimension, 32, 4096);
            var transform = new BitmapTransform();
            if (w > maxDim || h > maxDim)
            {
                double scale = maxDim / (double)Math.Max(w, h);
                w = Math.Max(1u, (uint)Math.Round(w * scale));
                h = Math.Max(1u, (uint)Math.Round(h * scale));
                transform.ScaledWidth = w;
                transform.ScaledHeight = h;
                transform.InterpolationMode = BitmapInterpolationMode.Fant;
            }

            var pixelProvider = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Straight,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask();

            ct.ThrowIfCancellationRequested();
            return new DecodedImageBuffer(pixelProvider.DetachPixelData(), (int)w, (int)h);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or COMException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine($"Screenshot decode failed: {ex.GetType().Name}");
            return null;
        }
    }

    public static async Task<DecodedImageBuffer?> DecodeImageBytesAsync(
        byte[] bytes,
        CancellationToken ct,
        int maxDimension = 4096)
    {
        if (bytes.Length == 0) return null;
        using var ras = new InMemoryRandomAccessStream();
        await ras.WriteAsync(bytes.AsBuffer());
        ras.Seek(0);
        return await DecodeImageStreamAsync(ras, ct, maxDimension);
    }

    public static async Task<DecodedImageBuffer?> DecodeImageFileAsync(string path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            ct.ThrowIfCancellationRequested();
            string fullPath = Path.GetFullPath(path);
            var info = new FileInfo(fullPath);
            if (!info.Exists || info.Length <= 0 || info.Length > MaxImageFileBytes)
                return null;
            var file = await StorageFile.GetFileFromPathAsync(fullPath).AsTask(ct);
            using var stream = await file.OpenReadAsync().AsTask(ct);
            return await DecodeImageStreamAsync(stream, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or ArgumentException)
        {
            System.Diagnostics.Debug.WriteLine($"File decode failed: {ex.GetType().Name}");
            return null;
        }
    }

    public static async Task<byte[]> EncodeBgraToPngBytesAsync(byte[] bgraPixels, int width, int height)
    {
        if (width <= 0 || height <= 0 || bgraPixels.Length < width * height * 4) return [];
        using var ras = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, ras);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Straight,
            (uint)width,
            (uint)height,
            96.0,
            96.0,
            bgraPixels);
        await encoder.FlushAsync();
        ras.Seek(0);
        var bytes = new byte[ras.Size];
        await ras.ReadAsync(bytes.AsBuffer(), (uint)bytes.Length, InputStreamOptions.None);
        return bytes;
    }

    public static async Task<ScreenshotRecognitionBatchResult> RecognizeScreenshotAsync(
        DecodedImageBuffer image,
        string sourceLabel,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // 1. Local pixel-based card segmentation (layout-agnostic, never hardcoded to 5 columns)
        var detection = ScreenshotCardDetector.Detect(image.BgraPixels, image.Width, image.Height);

        // 2. Reuse cached Windows local OCR engine if available
        var (ocrStatus, engine) = CachedOcr.Value;

        var cards = new List<(DetectedScreenshotCard Card, byte[] CoverBgra, CleanedScreenshotTitle Analysis)>(detection.Cards.Count);

        if (detection.Cards.Count > 0)
        {
            foreach (var card in detection.Cards)
            {
                ct.ThrowIfCancellationRequested();
                byte[] coverBgra = ScreenshotCardDetector.CropBgra(image.BgraPixels, image.Width, image.Height, card.CoverRect);

                string rawOcr = "";
                if (engine is not null && !card.TitleRect.IsEmpty)
                {
                    int scale = card.TitleRect.Height < 90 ? 3 : 2;
                    byte[] stripBgra = ScreenshotCardDetector.PrepareTitleStripForOcr(
                        image.BgraPixels,
                        image.Width,
                        image.Height,
                        card.TitleRect,
                        detection.IsDarkBackground,
                        scale,
                        out int stripW,
                        out int stripH,
                        out _);

                    if (stripBgra.Length > 0 && stripW > 0 && stripH > 0)
                    {
                        rawOcr = await RecognizeBgraRegionAsync(engine, stripBgra, stripW, stripH, ct);
                    }
                }

                // If single-image fallback had no separate title strip, try whole-image OCR ONLY to check for explicit text/IDs
                if (string.IsNullOrWhiteSpace(rawOcr) && card.IsSingleImageFallback && engine is not null)
                {
                    string wholeText = await RecognizeWholeImageFallbackAsync(engine, image, detection.IsDarkBackground, ct);
                    var probe = ScreenshotTitleCleaner.Analyze(wholeText);
                    if (probe.DetectedWorkshopIds.Length > 0)
                        rawOcr = wholeText;
                }

                var analysis = ScreenshotTitleCleaner.Analyze(rawOcr, card.IsTruncated);
                cards.Add((card, coverBgra, analysis));
            }
        }
        else if (engine is not null)
        {
            // No cover boxes found (e.g. text-only screenshot): extract text as 1 reviewable entry so image is preserved
            string wholeText = await RecognizeWholeImageFallbackAsync(engine, image, detection.IsDarkBackground, ct);
            var fullRect = new PixelRect(0, 0, image.Width, image.Height);
            var fallbackCard = new DetectedScreenshotCard(0, 0, 0, fullRect, new PixelRect(0, 0, 0, 0), IsTruncated: false, IsSingleImageFallback: true);
            var analysis = ScreenshotTitleCleaner.Analyze(wholeText);
            cards.Add((fallbackCard, image.BgraPixels, analysis));
        }

        // Desensitized debug log: only dimensions and counts, NEVER raw OCR text or screenshot data
        System.Diagnostics.Debug.WriteLine(
            $"Screenshot recognition complete: {image.Width}x{image.Height}, dark={detection.IsDarkBackground}, cards={cards.Count}, cols={detection.EstimatedColumns}, ocr={ocrStatus.LanguageTag ?? "unavailable"}");

        return new ScreenshotRecognitionBatchResult(
            sourceLabel,
            image.Width,
            image.Height,
            detection.IsDarkBackground,
            detection.EstimatedColumns,
            ocrStatus,
            cards);
    }

    private static async Task<string> RecognizeBgraRegionAsync(OcrEngine engine, byte[] bgra, int width, int height, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            using var sb = SoftwareBitmap.CreateCopyFromBuffer(
                bgra.AsBuffer(),
                BitmapPixelFormat.Bgra8,
                width,
                height,
                BitmapAlphaMode.Premultiplied);
            var result = await engine.RecognizeAsync(sb);
            if (result?.Lines is null || result.Lines.Count == 0) return "";

            // Sort OCR lines top-to-bottom (and left-to-right on the same visual line!)
            var orderedLines = result.Lines
                .Select(l =>
                {
                    double minX = l.Words.Count > 0 ? l.Words.Min(w => w.BoundingRect.X) : 0;
                    double minY = l.Words.Count > 0 ? l.Words.Min(w => w.BoundingRect.Y) : 0;
                    double maxH = l.Words.Count > 0 ? l.Words.Max(w => w.BoundingRect.Height) : 16;
                    return (Line: l, MinX: minX, MinY: minY, Height: maxH);
                })
                .OrderBy(item => item.MinY)
                .ToList();

            // Merge fragments sitting on the same visual baseline (e.g. split around a '|' separator!)
            var rows = new List<List<(OcrLine Line, double MinX, double MinY, double Height)>>();
            foreach (var item in orderedLines)
            {
                var row = rows.FirstOrDefault(r => Math.Abs(r[0].MinY - item.MinY) <= Math.Max(10, r[0].Height * 0.55));
                if (row is null) rows.Add([item]);
                else row.Add(item);
            }

            var joinedLines = new List<string>(rows.Count);
            foreach (var row in rows)
            {
                row.Sort((a, b) => a.MinX.CompareTo(b.MinX));
                joinedLines.Add(string.Join(" ", row.Select(r => r.Line.Text)));
            }
            return string.Join("\n", joinedLines);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        {
            System.Diagnostics.Debug.WriteLine($"Region OCR failed: {ex.GetType().Name}");
            return "";
        }
    }

    private static async Task<string> RecognizeWholeImageFallbackAsync(OcrEngine engine, DecodedImageBuffer image, bool isDark, CancellationToken ct)
    {
        var rect = new PixelRect(0, 0, image.Width, image.Height);
        int scale = Math.Max(image.Width, image.Height) < 800 ? 2 : 1;
        byte[] prepared = ScreenshotCardDetector.PrepareTitleStripForOcr(
            image.BgraPixels, image.Width, image.Height, rect, isDark, scale, out int pw, out int ph, out _);
        if (prepared.Length == 0 || pw <= 0 || ph <= 0) return "";
        return await RecognizeBgraRegionAsync(engine, prepared, pw, ph, ct);
    }

    /// <summary>
    /// Runs local Windows OCR on a single decoded cover image (e.g. Tier 4 Bilibili cover OCR fallback).
    /// Returns null cleanly if OCR is unavailable or finds no text.
    /// </summary>
    public static async Task<string?> RecognizeTextFromImageAsync(DecodedImageBuffer image, CancellationToken ct)
    {
        if (image is null || image.Width < 16 || image.Height < 16) return null;
        var (_, engine) = CachedOcr.Value;
        if (engine is null) return null;

        string text = await RecognizeWholeImageFallbackAsync(engine, image, isDark: true, ct);
        if (string.IsNullOrWhiteSpace(text))
            text = await RecognizeWholeImageFallbackAsync(engine, image, isDark: false, ct);
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }
}
