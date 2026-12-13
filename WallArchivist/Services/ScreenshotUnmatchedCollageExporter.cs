using System.Globalization;
using System.Text;

namespace WallArchivist.Services;

internal sealed record UnmatchedCollageImage(
    byte[] BgraPixels,
    int Width,
    int Height,
    int TileCount,
    string ReportText);

internal static class ScreenshotUnmatchedCollageExporter
{
    private const int CellWidth = 360;
    private const int CellHeight = 236;
    private const int HeaderHeight = 30;
    private const int Padding = 8;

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
        ['A'] = [0b01110, 0b10001, 0b10001, 0b11111, 0b10001, 0b10001, 0b10001],
        ['B'] = [0b11110, 0b10001, 0b10001, 0b11110, 0b10001, 0b10001, 0b11110],
        ['C'] = [0b01110, 0b10001, 0b10000, 0b10000, 0b10000, 0b10001, 0b01110],
        ['E'] = [0b11111, 0b10000, 0b10000, 0b11110, 0b10000, 0b10000, 0b11111],
        ['F'] = [0b11111, 0b10000, 0b10000, 0b11110, 0b10000, 0b10000, 0b10000],
        ['H'] = [0b10001, 0b10001, 0b10001, 0b11111, 0b10001, 0b10001, 0b10001],
        ['I'] = [0b01110, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100, 0b01110],
        ['N'] = [0b10001, 0b11001, 0b10101, 0b10011, 0b10001, 0b10001, 0b10001],
        ['O'] = [0b01110, 0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b01110],
        ['R'] = [0b11110, 0b10001, 0b10001, 0b11110, 0b10100, 0b10010, 0b10001],
        ['S'] = [0b01111, 0b10000, 0b10000, 0b01110, 0b00001, 0b00001, 0b11110],
        ['T'] = [0b11111, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100],
        ['V'] = [0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b01010, 0b00100],
        ['W'] = [0b10001, 0b10001, 0b10001, 0b10101, 0b10101, 0b11011, 0b10001],
        ['X'] = [0b10001, 0b10001, 0b01010, 0b00100, 0b01010, 0b10001, 0b10001],
        ['['] = [0b01110, 0b01000, 0b01000, 0b01000, 0b01000, 0b01000, 0b01110],
        [']'] = [0b01110, 0b00010, 0b00010, 0b00010, 0b00010, 0b00010, 0b01110],
    };

    /// <summary>
    /// Selects active (non-skipped) cards that failed to match or still require manual confirmation.
    /// </summary>
    public static IReadOnlyList<ScreenshotSourceCard> SelectUnmatchedCards(
        IReadOnlyList<ScreenshotSourceCard> cards,
        Func<WorkshopRemoteItem, bool>? isAlreadyOwned = null)
    {
        var list = new List<ScreenshotSourceCard>();
        foreach (var card in cards)
        {
            if (card.IsSkipped) continue;
            if (card.SelectedCandidateId is not null) continue;
            // Skip if top high-confidence item is already installed/subscribed
            if (card.Candidates.Count > 0
                && card.Candidates[0].Confidence == ScreenshotMatchConfidence.High
                && isAlreadyOwned is not null
                && isAlreadyOwned(card.Candidates[0].Item))
                continue;
            // Include failed, no-result, review-needed, image-only, or truncated cards (and pending cards with empty query)
            bool needsAttention = card.SearchState is ScreenshotCardSearchState.Failed
                || (card.SearchState == ScreenshotCardSearchState.Completed && card.TopConfidence != ScreenshotMatchConfidence.High)
                || card.Analysis.Suitability is ScreenshotCardSuitability.ImageOnlyNoTitle
                    or ScreenshotCardSuitability.TruncatedOrIncomplete;
            if (needsAttention)
                list.Add(card);
        }
        return list;
    }

    public static string BuildUnmatchedReportText(IReadOnlyList<ScreenshotSourceCard> unmatchedCards)
    {
        if (unmatchedCards.Count == 0) return "";
        var sb = new StringBuilder();
        sb.AppendLine("# WallArchivist 未自动识别/未匹配壁纸清单（可连同拼图直接发给 AI 识别）");
        sb.AppendLine();
        sb.AppendLine("请对照拼图中对应的编号（#01, #02...），帮我辨认每张壁纸的：");
        sb.AppendLine("1. 所属作品名与角色名（中/英/日文）");
        sb.AppendLine("2. 适合在 Steam Wallpaper Engine 创意工坊搜索的精确关键词（每张给 2–3 个，不要带 4K/60fps/动态壁纸分享 等废词）");
        sb.AppendLine("3. 如果该视频本身不是单张壁纸（如合集、作品展示、非壁纸视频），请直接标注“跳过”。");
        sb.AppendLine();

        for (int i = 0; i < unmatchedCards.Count; i++)
        {
            var card = unmatchedCards[i];
            string slot = $"#{i + 1:D2}";
            string origin = $"批次#{card.BatchNumber}-{card.CardIndexInBatch}";
            string status = DescribeCardStatus(card);
            string ocr = string.IsNullOrWhiteSpace(card.Analysis.NormalizedText) ? "（未识别出标题文字）" : card.Analysis.NormalizedText;
            string query = string.IsNullOrWhiteSpace(card.EditableQuery) ? "（空）" : card.EditableQuery;
            sb.AppendLine($"{slot} [{origin}] 状态：{status}");
            sb.AppendLine($"    OCR 原文：{ocr}");
            sb.AppendLine($"    当前搜索词：{query}");
            if (!string.IsNullOrWhiteSpace(card.ErrorMessage))
                sb.AppendLine($"    失败原因：{card.ErrorMessage}");
            else if (!string.IsNullOrWhiteSpace(card.ReviewNote))
                sb.AppendLine($"    备注：{card.ReviewNote}");
            if (card.Candidates.Count > 0)
            {
                var top = card.Candidates[0];
                string vis = top.VisualScore.HasValue ? $"{(int)MathF.Round(top.VisualScore.Value * 100f)}%" : "n/a";
                sb.AppendLine($"    最接近候选：ID {top.Item.Id} | {top.Item.Title}（封面相似度 {vis}）");
            }
        }
        return sb.ToString().TrimEnd();
    }

    public static UnmatchedCollageImage? BuildCollage(IReadOnlyList<ScreenshotSourceCard> unmatchedCards, int maxColumns = 4)
    {
        if (unmatchedCards.Count == 0) return null;
        int cols = Math.Clamp(Math.Min(unmatchedCards.Count, maxColumns), 1, 4);
        int rows = (unmatchedCards.Count + cols - 1) / cols;
        int sheetWidth = cols * CellWidth;
        int sheetHeight = rows * CellHeight;

        var canvas = new byte[sheetWidth * sheetHeight * 4];
        FillRect(canvas, sheetWidth, sheetHeight, 0, 0, sheetWidth, sheetHeight, r: 16, g: 18, b: 24);

        for (int i = 0; i < unmatchedCards.Count; i++)
        {
            var card = unmatchedCards[i];
            int col = i % cols;
            int row = i / cols;
            int cx = col * CellWidth;
            int cy = row * CellHeight;

            // Card frame + header bar
            FillRect(canvas, sheetWidth, sheetHeight, cx + 2, cy + 2, CellWidth - 4, CellHeight - 4, r: 28, g: 31, b: 40);
            FillRect(canvas, sheetWidth, sheetHeight, cx + 2, cy + 2, CellWidth - 4, HeaderHeight, r: 15, g: 18, b: 26);

            string tag = card.SearchState == ScreenshotCardSearchState.Failed
                ? "ERR"
                : card.Candidates.Count == 0
                    ? "NO HIT"
                    : "REVIEW";
            string headerLabel = $"#{i + 1:D2}  B{card.BatchNumber}-{card.CardIndexInBatch}  [{tag}]";
            DrawPixelText(canvas, sheetWidth, sheetHeight, headerLabel, cx + 10, cy + 9, scale: 2, r: 245, g: 248, b: 255);

            // Fit original cropped cover cleanly into the tile box
            int boxX = cx + Padding;
            int boxY = cy + HeaderHeight + Padding;
            int boxW = CellWidth - Padding * 2;
            int boxH = CellHeight - HeaderHeight - Padding * 2;

            if (card.CoverBgra.Length >= card.CoverWidth * card.CoverHeight * 4 && card.CoverWidth > 0 && card.CoverHeight > 0)
            {
                double scale = Math.Min(boxW / (double)card.CoverWidth, boxH / (double)card.CoverHeight);
                int tw = Math.Clamp((int)Math.Round(card.CoverWidth * scale), 1, boxW);
                int th = Math.Clamp((int)Math.Round(card.CoverHeight * scale), 1, boxH);
                int dx = boxX + (boxW - tw) / 2;
                int dy = boxY + (boxH - th) / 2;
                BlitResampledBgra(canvas, sheetWidth, sheetHeight, dx, dy, tw, th, card.CoverBgra, card.CoverWidth, card.CoverHeight);
            }
        }

        string report = BuildUnmatchedReportText(unmatchedCards);
        return new UnmatchedCollageImage(canvas, sheetWidth, sheetHeight, unmatchedCards.Count, report);
    }

    private static string DescribeCardStatus(ScreenshotSourceCard card)
    {
        if (card.SearchState == ScreenshotCardSearchState.Failed) return "搜索失败";
        if (card.Analysis.Suitability == ScreenshotCardSuitability.ImageOnlyNoTitle) return "未识别出标题";
        if (card.Analysis.Suitability == ScreenshotCardSuitability.TruncatedOrIncomplete) return "底部残缺";
        if (card.Analysis.Suitability == ScreenshotCardSuitability.ReviewShowcaseOrCollection) return "疑似合集/非单张壁纸";
        if (card.Candidates.Count == 0) return "工坊无匹配结果";
        return "封面未达到高可信（待人工核对）";
    }

    private static void FillRect(byte[] canvas, int canvasW, int canvasH, int x, int y, int w, int h, byte r, byte g, byte b)
    {
        int x0 = Math.Max(0, x);
        int y0 = Math.Max(0, y);
        int x1 = Math.Min(canvasW, x + w);
        int y1 = Math.Min(canvasH, y + h);
        for (int py = y0; py < y1; py++)
        {
            int rowStart = py * canvasW * 4;
            for (int px = x0; px < x1; px++)
            {
                int o = rowStart + px * 4;
                canvas[o] = b;
                canvas[o + 1] = g;
                canvas[o + 2] = r;
                canvas[o + 3] = 255;
            }
        }
    }

    private static void BlitResampledBgra(
        byte[] dst, int dstW, int dstH, int dx, int dy, int tw, int th,
        byte[] src, int srcW, int srcH)
    {
        for (int py = 0; py < th; py++)
        {
            int ty = dy + py;
            if ((uint)ty >= (uint)dstH) continue;
            float fy = (py + 0.5f) * srcH / th - 0.5f;
            float cy = Math.Clamp(fy, 0f, srcH - 1.0001f);
            int y0 = (int)cy;
            int y1 = Math.Min(y0 + 1, srcH - 1);
            float wy = cy - y0;

            int dstRow = ty * dstW * 4;
            for (int px = 0; px < tw; px++)
            {
                int tx = dx + px;
                if ((uint)tx >= (uint)dstW) continue;
                float fx = (px + 0.5f) * srcW / tw - 0.5f;
                float cx = Math.Clamp(fx, 0f, srcW - 1.0001f);
                int x0 = (int)cx;
                int x1 = Math.Min(x0 + 1, srcW - 1);
                float wx = cx - x0;

                float w00 = (1f - wx) * (1f - wy);
                float w10 = wx * (1f - wy);
                float w01 = (1f - wx) * wy;
                float w11 = wx * wy;
                int i00 = (y0 * srcW + x0) * 4;
                int i10 = (y0 * srcW + x1) * 4;
                int i01 = (y1 * srcW + x0) * 4;
                int i11 = (y1 * srcW + x1) * 4;

                int doff = dstRow + tx * 4;
                dst[doff] = (byte)Math.Clamp((int)MathF.Round(src[i00] * w00 + src[i10] * w10 + src[i01] * w01 + src[i11] * w11), 0, 255);
                dst[doff + 1] = (byte)Math.Clamp((int)MathF.Round(src[i00 + 1] * w00 + src[i10 + 1] * w10 + src[i01 + 1] * w01 + src[i11 + 1] * w11), 0, 255);
                dst[doff + 2] = (byte)Math.Clamp((int)MathF.Round(src[i00 + 2] * w00 + src[i10 + 2] * w10 + src[i01 + 2] * w01 + src[i11 + 2] * w11), 0, 255);
                dst[doff + 3] = 255;
            }
        }
    }

    private static void DrawPixelText(byte[] canvas, int canvasW, int canvasH, string text, int x, int y, int scale, byte r, byte g, byte b)
    {
        int cursor = x;
        foreach (char rawCh in text)
        {
            char ch = char.ToUpperInvariant(rawCh);
            if (!Glyphs.TryGetValue(ch, out var rows))
            {
                cursor += 4 * scale;
                continue;
            }
            for (int ry = 0; ry < rows.Length; ry++)
            {
                byte bits = rows[ry];
                for (int rx = 0; rx < 5; rx++)
                {
                    if ((bits & (1 << (4 - rx))) == 0) continue;
                    FillRect(canvas, canvasW, canvasH, cursor + rx * scale, y + ry * scale, scale, scale, r, g, b);
                }
            }
            cursor += 6 * scale;
        }
    }
}
