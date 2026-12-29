using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace WallArchivist.Services;

internal sealed record BilibiliAiHarvestEntry(
    string Bvid,
    long Aid,
    string Title,
    string CoverUrl,
    ulong[] WorkshopIds,
    string[] CandidateTitles,
    bool IsFakeShare,
    string[] CloudLinks,
    BilibiliSourceKind SourceType,
    long? MediaId,
    string SourceName,
    string? Description = null,
    string? PinnedComment = null);

internal sealed record BilibiliAiImportResult(
    IReadOnlyList<BilibiliAiHarvestEntry> Entries,
    int DuplicateCount,
    int SkippedInvalidCount,
    string[] Warnings)
{
    public bool HasEntries => Entries.Count > 0;
}

internal sealed record BilibiliCleanupHistoryEntry(
    DateTimeOffset TimestampUtc,
    string Bvid,
    long Aid,
    string VideoUrl,
    string Title,
    string SourceName,
    BilibiliSourceKind SourceKind,
    long? FavoriteMediaId,
    ulong[] SubscribedWorkshopIds,
    string Action);

internal static class BilibiliAiBridge
{
    public const string PendingExportFormat = "wallarchivist-bilibili-pending-v1";
    public const string HarvestImportFormat = "wallarchivist-bilibili-harvest-v1";
    public const int MaxImportPayloadBytes = 8 * 1024 * 1024;

    private static readonly Regex BvidRegex = new(@"^BV[0-9A-Za-z]{8,12}$", RegexOptions.Compiled);
    private static readonly Regex CodeFenceRegex = new(
        @"(?s)```(?:json)?\s*\r?\n(.*?)\r?\n?```",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal sealed record PendingExportVideo(
        string Bvid,
        long Aid,
        string Title,
        string VideoUrl,
        string CoverUrl,
        string SourceType,
        string SourceName,
        long? MediaId,
        string OwnerName,
        string Category,
        string[] Tags,
        string? Description,
        string? PinnedComment);

    internal sealed record PendingExportPayload(
        string Format,
        int Version,
        DateTimeOffset GeneratedAtUtc,
        int Count,
        PendingExportVideo[] Videos);

    internal sealed record AnalysisReportItem(
        string Bvid,
        long Aid,
        string Title,
        string VideoUrl,
        string SourceKind,
        string SourceName,
        string Bucket,
        string MatchedTier,
        ulong[] SelectedWorkshopIds,
        ulong[] AlreadyOwnedWorkshopIds,
        float? TopVisualScore,
        string? TopCandidateTitle,
        string[] CloudLinks,
        string StatusNote);

    internal sealed record AnalysisReportPayload(
        string Format,
        int Version,
        DateTimeOffset GeneratedAtUtc,
        BilibiliHarvestAnalysisSummary Summary,
        AnalysisReportItem[] Items);

    public static string ExportPendingForAiJson(IEnumerable<BilibiliVideoItem> videos)
    {
        ArgumentNullException.ThrowIfNull(videos);

        var items = videos.Select(v => new PendingExportVideo(
            Bvid: v.Bvid,
            Aid: v.Aid,
            Title: v.Title,
            VideoUrl: v.VideoUrl,
            CoverUrl: v.CoverUrl,
            SourceType: v.SourceKind.ToString(),
            SourceName: v.SourceName,
            MediaId: v.FavoriteMediaId,
            OwnerName: v.OwnerName,
            Category: v.CategoryName,
            Tags: v.Tags,
            Description: Truncate(v.Description, 600),
            PinnedComment: Truncate(v.PinnedComment, 600))).ToArray();

        var payload = new PendingExportPayload(
            Format: PendingExportFormat,
            Version: 1,
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            Count: items.Length,
            Videos: items);

        return JsonSerializer.Serialize(payload, BilibiliWorkshopJsonContext.WebIndented.PendingExportPayload);
    }

    public static string ExportAnalysisReportJson(
        BilibiliHarvestAnalysisSummary summary,
        IReadOnlyList<BilibiliHarvestItem> items)
    {
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentNullException.ThrowIfNull(items);

        var payload = new AnalysisReportPayload(
            Format: "wallarchivist-bilibili-analysis-report-v1",
            Version: 1,
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            Summary: summary,
            Items: items.Select(i => new AnalysisReportItem(
                Bvid: i.Video.Bvid,
                Aid: i.Video.Aid,
                Title: i.Video.Title,
                VideoUrl: i.Video.VideoUrl,
                SourceKind: i.Video.SourceKind.ToString(),
                SourceName: i.Video.SourceName,
                Bucket: i.Bucket.ToString(),
                MatchedTier: i.MatchedTier.ToString(),
                SelectedWorkshopIds: i.SelectedWorkshopIds.ToArray(),
                AlreadyOwnedWorkshopIds: i.AlreadyOwnedWorkshopIds,
                TopVisualScore: i.Candidates.Count > 0 ? i.Candidates[0].VisualScore : null,
                TopCandidateTitle: i.Candidates.Count > 0 ? i.Candidates[0].Item.Title : null,
                CloudLinks: i.FakeShare.CloudLinks,
                StatusNote: i.StatusNote)).ToArray());

        return JsonSerializer.Serialize(payload, BilibiliWorkshopJsonContext.WebIndented.AnalysisReportPayload);
    }

    public static string GenerateAiAgentPrompt(string? exportPath = null)
    {
        string inputHint = !string.IsNullOrWhiteSpace(exportPath)
            ? $"待分析视频清单已导出至本地文件：`{exportPath}`（你也可以直接浏览我的 B 站「稍后再看」或指定收藏夹页面）。"
            : "请帮我浏览我的 B 站「稍后再看」或指定收藏夹页面（或阅读我粘贴的视频清单）。";

        return $$"""
你现在是 WallArchivist 的 B 站收藏分析助手（Bilibili Wallpaper Import）。
{{inputHint}}

## 任务目标 / Mission
1. 识别真正分享 **Wallpaper Engine / 小红车 / Steam 创意工坊动态壁纸** 的视频（忽略普通非壁纸视频，如教程、美食、游戏攻略、ASMR 等）。
2. 逐条打开或读取视频的 **标题、简介（desc）和 UP 主置顶评论（pinned comment）**：
   - 提取所有明确的 Steam 创意工坊链接或 8~11 位工坊 ID（填入 `workshopIds`；支持单视频多 ID）。
   - 如果没有明确工坊 ID，请给出 1~3 个最干净的搜索候选标题（中/英文原名或角色名，去掉 `4K/60帧/动态壁纸分享/小红车` 等噪声词，填入 `candidateTitles`）。
3. **站外与网盘来源识别**：
   - 如果视频没有提供任何 Steam 创意工坊 ID，而简介或置顶评论只引导去夸克网盘（`pan.quark.cn`）、百度网盘（`pan.baidu.com`）、123云盘、阿里云盘、蓝奏云、私信领、公众号回复或群文件自取，请将 `isFakeShare` 设为 `true`，并将发现的网盘链接填入 `cloudLinks`（不要胡乱编造工坊 ID！）。
4. 仅输出严格符合下方 Schema 的单个 JSON 代码块，方便我一键粘贴回 WallArchivist 自动做封面视觉校验、Steam 订阅与清理。

## 严格输出 JSON Schema / Output JSON Schema
```json
{
  "format": "{{HarvestImportFormat}}",
  "version": 1,
  "entries": [
    {
      "bvid": "BV1xx411c7mD",
      "aid": 123456789,
      "title": "【4K动态壁纸】鸣潮 守岸人 星海落幕",
      "coverUrl": "https://i0.hdslb.com/bfs/archive/example.jpg",
      "workshopIds": [3262683806],
      "candidateTitles": ["守岸人", "Shorekeeper"],
      "isFakeShare": false,
      "cloudLinks": [],
      "sourceType": "WatchLater",
      "mediaId": null,
      "sourceName": "稍后再看"
    }
  ]
}
```

## 字段规范 / Field Rules
- `bvid`: 必填，B 站 BV 号（如 `BV1...`）；同一 BV 号请勿重复输出。
- `aid`: 可选整数（若页面可见请填入，便于后续精准清理稍后再看/收藏夹）。
- `title`: 视频原标题。
- `coverUrl`: 视频封面 HTTPS 链接（用于 WallArchivist 本地封面视觉比对二次核验）。
- `workshopIds`: 整数数组，仅填写明确的 Steam 创意工坊文件 ID（禁止填 `431960`、QQ群号、BV/av 号或 UID）。
- `candidateTitles`: 字符串数组，无明确 ID 时提供的精简搜索词（可含中/英文角色名）。
- `isFakeShare`: 布尔值，无工坊 ID 且为网盘/私信/公众号引流时填 `true`。
- `cloudLinks`: 字符串数组，仅记录发现的 HTTPS 网盘链接供参考。
- `sourceType`: `"WatchLater"` 或 `"FavoriteFolder"`。
- `mediaId`: 收藏夹 ID（`sourceType` 为 `"FavoriteFolder"` 时填写，否则为 `null`）。
""";
    }

    public static BilibiliAiImportResult ImportAiHarvestJson(string? rawJsonOrClipboard)
    {
        if (string.IsNullOrWhiteSpace(rawJsonOrClipboard))
            throw new InvalidDataException(UiText.Get("导入内容为空，请粘贴 AI 生成的 JSON 结果。"));

        if (Encoding.UTF8.GetByteCount(rawJsonOrClipboard) > MaxImportPayloadBytes)
            throw new InvalidDataException(UiText.Get("导入 JSON 体积超过 8 MB 安全上限。"));

        string extracted = ExtractJsonPayload(rawJsonOrClipboard);
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(extracted, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(UiText.Format($"JSON 格式无效，无法解析：{ex.Message}"), ex);
        }

        using (doc)
        {
            var root = doc.RootElement;
            JsonElement entriesEl;
            if (root.ValueKind == JsonValueKind.Array)
            {
                entriesEl = root;
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("format", out var fmtEl) && fmtEl.ValueKind == JsonValueKind.String)
                {
                    string fmt = fmtEl.GetString() ?? "";
                    if (fmt.Length > 0
                        && !fmt.Equals(HarvestImportFormat, StringComparison.OrdinalIgnoreCase)
                        && !fmt.Equals(PendingExportFormat, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(UiText.Format($"不支持的导入格式：{SanitizeSingleLine(fmt, 80)}"));
                    }
                }

                if (root.TryGetProperty("entries", out var e) && e.ValueKind == JsonValueKind.Array)
                    entriesEl = e;
                else if (root.TryGetProperty("videos", out var v) && v.ValueKind == JsonValueKind.Array)
                    entriesEl = v;
                else
                    throw new InvalidDataException(UiText.Get("JSON 缺少 entries 数组字段。"));
            }
            else
            {
                throw new InvalidDataException(UiText.Get("JSON 根节点必须是对象或数组。"));
            }

            var byKey = new Dictionary<string, BilibiliAiHarvestEntry>(StringComparer.OrdinalIgnoreCase);
            var orderedKeys = new List<string>();
            var warnings = new List<string>();
            int duplicates = 0;
            int skippedInvalid = 0;

            int index = 0;
            foreach (var item in entriesEl.EnumerateArray())
            {
                index++;
                if (item.ValueKind != JsonValueKind.Object)
                {
                    skippedInvalid++;
                    warnings.Add($"第 {index} 项不是有效的 JSON 对象，已跳过。");
                    continue;
                }

                string bvid = SanitizeSingleLine(ReadString(item, "bvid"), 256);
                long aid = ReadLong(item, "aid");
                if (bvid.Length > 0 && !BvidRegex.IsMatch(bvid))
                {
                    // Try extracting BV from a pasted full video URL before bounding length
                    var bvMatch = Regex.Match(bvid, @"BV[0-9A-Za-z]{8,12}");
                    bvid = bvMatch.Success ? bvMatch.Value : "";
                }

                if (bvid.Length == 0 && aid <= 0)
                {
                    skippedInvalid++;
                    warnings.Add($"第 {index} 项缺少有效的 bvid 或 aid，已跳过。");
                    continue;
                }

                string title = SanitizeSingleLine(ReadString(item, "title"), 240);
                string coverUrl = SanitizeHttpUrl(ReadString(item, "coverUrl"));
                ulong[] workshopIds = ReadWorkshopIds(item, "workshopIds");
                string[] candidateTitles = ReadStringArray(item, "candidateTitles", maxItems: 6, maxLen: 160);
                bool isFakeShare = ReadBool(item, "isFakeShare");
                string[] cloudLinks = ReadStringArray(item, "cloudLinks", maxItems: 10, maxLen: 300)
                    .Select(SanitizeHttpUrl)
                    .Where(u => u.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                string sourceTypeRaw = ReadString(item, "sourceType");
                long? mediaId = ReadNullableLong(item, "mediaId");
                BilibiliSourceKind sourceKind = ParseSourceKind(sourceTypeRaw, mediaId);
                string sourceName = SanitizeSingleLine(ReadString(item, "sourceName"), 80);
                if (sourceName.Length == 0)
                    sourceName = sourceKind == BilibiliSourceKind.FavoriteFolder ? "收藏夹（AI 导入）"
                        : sourceKind == BilibiliSourceKind.WatchLater ? "稍后再看（AI 导入）"
                        : "AI 导入";

                string? desc = SanitizeMultiLine(ReadString(item, "description"), 1200);
                string? pinned = SanitizeMultiLine(ReadString(item, "pinnedComment"), 1200);

                var parsed = new BilibiliAiHarvestEntry(
                    Bvid: bvid,
                    Aid: aid,
                    Title: title,
                    CoverUrl: coverUrl,
                    WorkshopIds: workshopIds,
                    CandidateTitles: candidateTitles,
                    IsFakeShare: isFakeShare,
                    CloudLinks: cloudLinks,
                    SourceType: sourceKind,
                    MediaId: mediaId is > 0 ? mediaId : null,
                    SourceName: sourceName,
                    Description: string.IsNullOrWhiteSpace(desc) ? null : desc,
                    PinnedComment: string.IsNullOrWhiteSpace(pinned) ? null : pinned);

                string dedupKey = bvid.Length > 0 ? bvid : $"av{aid}";
                if (byKey.TryGetValue(dedupKey, out var existing))
                {
                    duplicates++;
                    byKey[dedupKey] = MergeDuplicateEntries(existing, parsed);
                }
                else
                {
                    byKey[dedupKey] = parsed;
                    orderedKeys.Add(dedupKey);
                }
            }

            if (duplicates > 0)
                warnings.Add($"已自动去重并合并 {duplicates} 条重复 BV 记录。");

            var finalEntries = orderedKeys.Select(k => byKey[k]).ToArray();
            return new BilibiliAiImportResult(finalEntries, duplicates, skippedInvalid, warnings.ToArray());
        }
    }

    private static BilibiliAiHarvestEntry MergeDuplicateEntries(BilibiliAiHarvestEntry a, BilibiliAiHarvestEntry b)
    {
        return a with
        {
            Aid = a.Aid > 0 ? a.Aid : b.Aid,
            Title = !string.IsNullOrWhiteSpace(a.Title) ? a.Title : b.Title,
            CoverUrl = !string.IsNullOrWhiteSpace(a.CoverUrl) ? a.CoverUrl : b.CoverUrl,
            WorkshopIds = a.WorkshopIds.Concat(b.WorkshopIds).Distinct().ToArray(),
            CandidateTitles = a.CandidateTitles.Concat(b.CandidateTitles).Distinct(StringComparer.OrdinalIgnoreCase).Take(6).ToArray(),
            IsFakeShare = a.IsFakeShare || b.IsFakeShare,
            CloudLinks = a.CloudLinks.Concat(b.CloudLinks).Distinct(StringComparer.OrdinalIgnoreCase).Take(10).ToArray(),
            MediaId = a.MediaId ?? b.MediaId,
            Description = !string.IsNullOrWhiteSpace(a.Description) ? a.Description : b.Description,
            PinnedComment = !string.IsNullOrWhiteSpace(a.PinnedComment) ? a.PinnedComment : b.PinnedComment
        };
    }

    private static string ExtractJsonPayload(string raw)
    {
        string trimmed = raw.Trim();
        var fenceMatch = CodeFenceRegex.Match(trimmed);
        if (fenceMatch.Success)
            return fenceMatch.Groups[1].Value.Trim();

        // If AI wrapped raw JSON in prose without fences, locate outermost { ... } or [ ... ]
        if (trimmed.Length > 0 && trimmed[0] != '{' && trimmed[0] != '[')
        {
            int objStart = trimmed.IndexOf('{');
            int arrStart = trimmed.IndexOf('[');
            int start = (objStart >= 0 && arrStart >= 0) ? Math.Min(objStart, arrStart) : Math.Max(objStart, arrStart);
            if (start >= 0)
            {
                char closer = trimmed[start] == '{' ? '}' : ']';
                int end = trimmed.LastIndexOf(closer);
                if (end > start)
                    return trimmed[start..(end + 1)];
            }
        }
        return trimmed;
    }

    private static BilibiliSourceKind ParseSourceKind(string raw, long? mediaId)
    {
        if (raw.Equals("WatchLater", StringComparison.OrdinalIgnoreCase) || raw.Contains("稍后再看", StringComparison.Ordinal))
            return BilibiliSourceKind.WatchLater;
        if (raw.Equals("FavoriteFolder", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("Favorite", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("收藏", StringComparison.Ordinal)
            || mediaId is > 0)
            return BilibiliSourceKind.FavoriteFolder;
        return BilibiliSourceKind.AiImport;
    }

    private static ulong[] ReadWorkshopIds(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<ulong>();
        var seen = new HashSet<ulong>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Number && item.TryGetUInt64(out ulong num))
            {
                if (IsValidWorkshopId(num) && seen.Add(num)) list.Add(num);
            }
            else if (item.ValueKind == JsonValueKind.String)
            {
                string s = (item.GetString() ?? "").Trim();
                if (ulong.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out ulong parsedNum))
                {
                    if (IsValidWorkshopId(parsedNum) && seen.Add(parsedNum)) list.Add(parsedNum);
                }
                else
                {
                    var extracted = BilibiliHarvestMatcher.ExtractDirectWorkshopIdsFromTexts(s);
                    foreach (ulong id in extracted.ExplicitIds)
                        if (seen.Add(id)) list.Add(id);
                }
            }
        }
        return list.ToArray();
    }

    private static bool IsValidWorkshopId(ulong id) =>
        id >= 100_000_000UL && id <= 99_999_999_999UL && id != 431960UL;

    private static string[] ReadStringArray(JsonElement obj, string prop, int maxItems, int maxLen)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;
            string clean = SanitizeSingleLine(item.GetString(), maxLen);
            if (clean.Length > 0 && seen.Add(clean))
            {
                list.Add(clean);
                if (list.Count >= maxItems) break;
            }
        }
        return list.ToArray();
    }

    private static string SanitizeHttpUrl(string? raw)
    {
        string clean = SanitizeSingleLine(raw, 500);
        if (clean.Length == 0) return "";
        clean = BilibiliApiClient.NormalizeHttpsImageUrl(clean);
        if (!Uri.TryCreate(clean, UriKind.Absolute, out var uri))
            return "";
        return uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps ? clean : "";
    }

    private static string SanitizeSingleLine(string? text, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder(Math.Min(text.Length, maxLen));
        foreach (char c in text)
        {
            if (IsUnsafeControlOrBiDi(c)) continue;
            char ch = c is '\r' or '\n' or '\t' ? ' ' : c;
            sb.Append(ch);
            if (sb.Length >= maxLen) break;
        }
        return Regex.Replace(sb.ToString().Trim(), @"\s{2,}", " ");
    }

    private static string SanitizeMultiLine(string? text, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder(Math.Min(text.Length, maxLen));
        foreach (char c in text)
        {
            if (c != '\n' && c != '\r' && IsUnsafeControlOrBiDi(c)) continue;
            sb.Append(c);
            if (sb.Length >= maxLen) break;
        }
        return sb.ToString().Trim();
    }

    private static bool IsUnsafeControlOrBiDi(char c) =>
        char.IsControl(c)
        || (c >= '\u202A' && c <= '\u202E')
        || (c >= '\u2066' && c <= '\u2069')
        || c == '\u200E' || c == '\u200F';

    private static string Truncate(string? s, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        string trimmed = s.Trim();
        return trimmed.Length <= maxLen ? trimmed : trimmed[..maxLen] + "…";
    }

    private static string ReadString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? (el.GetString() ?? "") : "";

    private static bool ReadBool(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.True;

    private static long ReadLong(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el)) return 0;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long v)) return v;
        if (el.ValueKind == JsonValueKind.String && long.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long sv)) return sv;
        return 0;
    }

    private static long? ReadNullableLong(JsonElement obj, string prop)
    {
        long v = ReadLong(obj, prop);
        return v > 0 ? v : null;
    }
}

/// <summary>
/// Atomic local audit &amp; rollback log (bilibili-harvest-history.json) recording every cleaned
/// Watch Later / Favorite video so the user can always view or reopen any cleaned video link.
/// </summary>
internal sealed class BilibiliHarvestHistoryStore
{
    public const string FileName = "bilibili-harvest-history.json";
    private const int MaxStoredEntries = 2000;

    internal sealed record HistoryPayload(int Version, List<BilibiliCleanupHistoryEntry> Entries);

    public string HistoryFilePath { get; }

    public BilibiliHarvestHistoryStore(string? profileDirectory = null)
    {
        string dir = string.IsNullOrWhiteSpace(profileDirectory)
            ? LocalDataPaths.ProfileDirectory
            : profileDirectory;
        HistoryFilePath = Path.Combine(dir, FileName);
    }

    public IReadOnlyList<BilibiliCleanupHistoryEntry> LoadEntries()
    {
        foreach (string path in new[] { HistoryFilePath, HistoryFilePath + ".previous" })
        {
            if (!File.Exists(path)) continue;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                var payload = JsonSerializer.Deserialize(fs, BilibiliWorkshopJsonContext.WebIndented.HistoryPayload);
                if (payload?.Entries is not null)
                    return payload.Entries;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                System.Diagnostics.Debug.WriteLine($"Failed reading Bilibili harvest history ({Path.GetFileName(path)}): {ex.GetType().Name}");
            }
        }
        return [];
    }

    public void AppendEntries(IEnumerable<BilibiliCleanupHistoryEntry> newEntries)
    {
        ArgumentNullException.ThrowIfNull(newEntries);
        var toAdd = newEntries.ToArray();
        if (toAdd.Length == 0) return;

        var existing = LoadEntries().ToList();
        existing.InsertRange(0, toAdd);
        if (existing.Count > MaxStoredEntries)
            existing.RemoveRange(MaxStoredEntries, existing.Count - MaxStoredEntries);

        SaveAllAtomic(existing);
    }

    public void ClearHistory()
    {
        SaveAllAtomic([]);
    }

    private void SaveAllAtomic(List<BilibiliCleanupHistoryEntry> entries)
    {
        string? dir = Path.GetDirectoryName(HistoryFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var payload = new HistoryPayload(Version: 1, Entries: entries);
        string json = JsonSerializer.Serialize(payload, BilibiliWorkshopJsonContext.WebIndented.HistoryPayload);
        string tempPath = HistoryFilePath + ".tmp";
        string prevPath = HistoryFilePath + ".previous";

        File.WriteAllText(tempPath, json, Encoding.UTF8);
        if (File.Exists(HistoryFilePath))
        {
            try { File.Copy(HistoryFilePath, prevPath, overwrite: true); }
            catch (IOException) { }
        }
        File.Move(tempPath, HistoryFilePath, overwrite: true);
    }
}
