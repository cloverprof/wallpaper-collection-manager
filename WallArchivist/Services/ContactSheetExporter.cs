using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using WallArchivist.Classification;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace WallArchivist.Services;

internal static class ContactSheetExporter
{
    private const int Columns = 4;
    private const int Rows = 5;
    private const int CellWidth = 300;
    private const int CellHeight = 200;
    private const int HeaderHeight = 24;
    private const int Padding = 4;
    private const int SheetWidth = Columns * CellWidth;
    private const int SheetHeight = Rows * CellHeight;

    private static readonly Dictionary<char, byte[]> Glyphs = new()
    {
        ['0'] = [0b01110, 0b10001, 0b10011, 0b10101, 0b11001, 0b10001, 0b01110],
        ['1'] = [0b00100, 0b01100, 0b00100, 0b00100, 0b00100, 0b00100, 0b01110],
        ['2'] = [0b01110, 0b10001, 0b00001, 0b00110, 0b01000, 0b10000, 0b11111],
        ['3'] = [0b11110, 0b00001, 0b00001, 0b01110, 0b00001, 0b00001, 0b11110],
        ['4'] = [0b00010, 0b00110, 0b01010, 0b10010, 0b11111, 0b00010, 0b00010],
        ['5'] = [0b11111, 0b10000, 0b11110, 0b00001, 0b00001, 0b10001, 0b01110],
        ['6'] = [0b01110, 0b10000, 0b11110, 0b10001, 0b10001, 0b10001, 0b01110],
        ['7'] = [0b11111, 0b00001, 0b00010, 0b00100, 0b01000, 0b01000, 0b01000],
        ['8'] = [0b01110, 0b10001, 0b10001, 0b01110, 0b10001, 0b10001, 0b01110],
        ['9'] = [0b01110, 0b10001, 0b10001, 0b01111, 0b00001, 0b00010, 0b11100],
        ['#'] = [0b01010, 0b01010, 0b11111, 0b01010, 0b11111, 0b01010, 0b01010],
        ['-'] = [0b00000, 0b00000, 0b00000, 0b11111, 0b00000, 0b00000, 0b00000],
        [' '] = [0b00000, 0b00000, 0b00000, 0b00000, 0b00000, 0b00000, 0b00000],
    };

    public static async Task<int> ExportSheetsAsync(
        string outputDirectory,
        IReadOnlyList<WallpaperInfo> wallpapers,
        ClassificationRules? rules = null,
        ClassificationIndex? index = null,
        IProgress<string>? progress = null,
        CancellationToken cancellation = default)
    {
        var items = wallpapers.Where(w => !string.IsNullOrWhiteSpace(w.WorkshopId)).ToArray();
        if (items.Length == 0) return 0;

        Directory.CreateDirectory(outputDirectory);
        const int perSheet = Columns * Rows;
        int totalSheets = (items.Length + perSheet - 1) / perSheet;
        var indexLines = new StringBuilder();
        indexLines.AppendLine("# WallArchivist 20-Grid Preview Contact Sheets Index");
        indexLines.AppendLine("# Format: Sheet | Slot | WorkshopId | Title | Type | Author");
        indexLines.AppendLine();
        var promptEntries = new List<(string SheetName, int Slot, string WorkshopId, string Title, string[]? MatchedWorks)>(items.Length);

        for (int sheetIndex = 0; sheetIndex < totalSheets; sheetIndex++)
        {
            cancellation.ThrowIfCancellationRequested();
            progress?.Report(UiText.Format($"正在生成预览拼图 {sheetIndex + 1:N0} / {totalSheets:N0}"));

            var canvas = new byte[SheetWidth * SheetHeight * 4];
            FillRect(canvas, 0, 0, SheetWidth, SheetHeight, r: 16, g: 18, b: 22);

            int start = sheetIndex * perSheet;
            int count = Math.Min(perSheet, items.Length - start);
            string sheetName = $"sheet-{sheetIndex + 1:D3}.jpg";

            for (int slot = 0; slot < count; slot++)
            {
                cancellation.ThrowIfCancellationRequested();
                var wp = items[start + slot];
                int col = slot % Columns;
                int row = slot / Columns;
                int cellX = col * CellWidth;
                int cellY = row * CellHeight;

                FillRect(canvas, cellX + 1, cellY + 1, CellWidth - 2, CellHeight - 2, r: 26, g: 29, b: 36);
                FillRect(canvas, cellX + 1, cellY + 1, CellWidth - 2, HeaderHeight, r: 14, g: 16, b: 21);

                string label = $"#{slot + 1:D2}  {wp.WorkshopId}";
                DrawPixelText(canvas, label, cellX + 8, cellY + 5, scale: 2, r: 242, g: 245, b: 250);

                int boxX = cellX + Padding;
                int boxY = cellY + HeaderHeight + Padding;
                int boxW = CellWidth - Padding * 2;
                int boxH = CellHeight - HeaderHeight - Padding * 2;

                var decoded = await DecodeThumbnailAsync(wp.PreviewPath, boxW, boxH, cancellation);
                if (decoded is { } thumb)
                {
                    int dx = boxX + (boxW - thumb.Width) / 2;
                    int dy = boxY + (boxH - thumb.Height) / 2;
                    BlitBgra(canvas, dx, dy, thumb.Width, thumb.Height, thumb.Pixels);
                }

                string safeTitle = (wp.Title ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
                string safeAuthor = (wp.ProjectAuthor ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
                indexLines.AppendLine($"{sheetName} | #{slot + 1:D2} | {wp.WorkshopId} | {safeTitle} | {wp.WallpaperType ?? ""} | {safeAuthor}");

                string[]? matchedWorks = null;
                if (index is not null && wp.ProjectJsonPath is { Length: > 0 } key)
                {
                    var ids = index.GetTags(key)
                        .Where(t => t.Key.Kind == FacetKind.Work && t.Key.Id.Length > 0)
                        .Select(t => t.Key.Id)
                        .Distinct(StringComparer.Ordinal)
                        .ToArray();
                    if (ids.Length > 0) matchedWorks = ids;
                }
                promptEntries.Add((sheetName, slot + 1, wp.WorkshopId!, safeTitle, matchedWorks));
            }

            string outFile = Path.Combine(outputDirectory, sheetName);
            await SaveJpegAsync(outFile, canvas, SheetWidth, SheetHeight);
        }

        var utf8NoBom = new UTF8Encoding(false);
        await File.WriteAllTextAsync(Path.Combine(outputDirectory, "sheets-index.txt"), indexLines.ToString(), utf8NoBom, cancellation);
        if (rules is not null)
        {
            string promptText = ClassificationExchange.BuildVisionSheetsPromptFile(rules, promptEntries);
            await File.WriteAllTextAsync(Path.Combine(outputDirectory, "00-vision-prompt.txt"), promptText, utf8NoBom, cancellation);
        }
        return totalSheets;
    }

    private sealed record DecodedThumb(int Width, int Height, byte[] Pixels);

    private static async Task<DecodedThumb?> DecodeThumbnailAsync(string? path, int maxW, int maxH, CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var stream = await file.OpenReadAsync();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0) return null;

            BitmapFrame chosen = await decoder.GetFrameAsync(0);
            if (decoder.FrameCount > 1 && await IsNearlyBlankAsync(chosen))
            {
                uint count = decoder.FrameCount;
                uint[] samples = [1, count / 8, count / 4, count / 2, count - 1];
                foreach (uint idx in samples.Distinct().Where(i => i > 0))
                {
                    cancellation.ThrowIfCancellationRequested();
                    var candidate = await decoder.GetFrameAsync(idx);
                    if (candidate.PixelWidth == decoder.PixelWidth
                        && candidate.PixelHeight == decoder.PixelHeight
                        && !await IsNearlyBlankAsync(candidate))
                    {
                        chosen = candidate;
                        break;
                    }
                }
            }

            double scale = Math.Min(maxW / (double)chosen.PixelWidth, maxH / (double)chosen.PixelHeight);
            uint tw = (uint)Math.Clamp((int)Math.Round(chosen.PixelWidth * scale), 1, maxW);
            uint th = (uint)Math.Clamp((int)Math.Round(chosen.PixelHeight * scale), 1, maxH);
            var transform = new BitmapTransform
            {
                ScaledWidth = tw,
                ScaledHeight = th,
                InterpolationMode = BitmapInterpolationMode.Fant
            };
            var data = await chosen.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
            return new((int)tw, (int)th, data.DetachPixelData());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException
            or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal static async Task<bool> IsNearlyBlankAsync(BitmapFrame frame)
    {
        var sample = new BitmapTransform { ScaledWidth = Math.Min(16u, frame.PixelWidth), ScaledHeight = Math.Min(16u, frame.PixelHeight) };
        var data = (await frame.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            sample, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage)).DetachPixelData();
        int required = Math.Max(1, data.Length / (4 * 20));
        int visible = 0;
        for (int i = 0; i < data.Length; i += 4)
        {
            if (data[i + 3] > 32 && (data[i] > 24 || data[i + 1] > 24 || data[i + 2] > 24) && ++visible >= required)
                return false;
        }
        return true;
    }

    private static async Task SaveJpegAsync(string path, byte[] bgra, int width, int height)
    {
        using var fileStream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        using var randomAccess = fileStream.AsRandomAccessStream();
        var props = new BitmapPropertySet
        {
            ["ImageQuality"] = new BitmapTypedValue(0.88f, Windows.Foundation.PropertyType.Single)
        };
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, randomAccess, props);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, bgra);
        await encoder.FlushAsync();
    }

    private static void FillRect(byte[] canvas, int x, int y, int w, int h, byte r, byte g, byte b)
    {
        int x0 = Math.Max(0, x);
        int y0 = Math.Max(0, y);
        int x1 = Math.Min(SheetWidth, x + w);
        int y1 = Math.Min(SheetHeight, y + h);
        for (int py = y0; py < y1; py++)
        {
            int rowOffset = py * SheetWidth * 4;
            for (int px = x0; px < x1; px++)
            {
                int o = rowOffset + px * 4;
                canvas[o] = b;
                canvas[o + 1] = g;
                canvas[o + 2] = r;
                canvas[o + 3] = 255;
            }
        }
    }

    private static void BlitBgra(byte[] canvas, int dx, int dy, int w, int h, byte[] src)
    {
        for (int py = 0; py < h; py++)
        {
            int ty = dy + py;
            if ((uint)ty >= SheetHeight) continue;
            int dstRow = ty * SheetWidth * 4;
            int srcRow = py * w * 4;
            for (int px = 0; px < w; px++)
            {
                int tx = dx + px;
                if ((uint)tx >= SheetWidth) continue;
                int so = srcRow + px * 4;
                int doff = dstRow + tx * 4;
                byte a = src[so + 3];
                if (a == 255)
                {
                    canvas[doff] = src[so];
                    canvas[doff + 1] = src[so + 1];
                    canvas[doff + 2] = src[so + 2];
                    canvas[doff + 3] = 255;
                }
                else if (a > 0)
                {
                    int inv = 255 - a;
                    canvas[doff] = (byte)Math.Min(255, src[so] + (canvas[doff] * inv) / 255);
                    canvas[doff + 1] = (byte)Math.Min(255, src[so + 1] + (canvas[doff + 1] * inv) / 255);
                    canvas[doff + 2] = (byte)Math.Min(255, src[so + 2] + (canvas[doff + 2] * inv) / 255);
                    canvas[doff + 3] = 255;
                }
            }
        }
    }

    private static void DrawPixelText(byte[] canvas, string text, int x, int y, int scale, byte r, byte g, byte b)
    {
        int cursor = x;
        foreach (char ch in text)
        {
            if (Glyphs.TryGetValue(ch, out var rows))
            {
                for (int gy = 0; gy < rows.Length; gy++)
                {
                    byte bits = rows[gy];
                    for (int gx = 0; gx < 5; gx++)
                    {
                        if ((bits & (1 << (4 - gx))) != 0)
                            FillRect(canvas, cursor + gx * scale, y + gy * scale, scale, scale, r, g, b);
                    }
                }
            }
            cursor += 6 * scale;
        }
    }
}
