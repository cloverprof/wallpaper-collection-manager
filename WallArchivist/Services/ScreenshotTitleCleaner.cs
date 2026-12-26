using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace WallArchivist.Services;

internal enum ScreenshotCardSuitability
{
    Normal,
    ExactWorkshopId,
    ReviewShowcaseOrCollection,
    TruncatedOrIncomplete,
    ImageOnlyNoTitle
}

internal enum ScreenshotIdSourceKind
{
    None,
    ExplicitWorkshopUrl,
    ExplicitLabeledId,
    OcrBareCandidate
}

internal sealed record CleanedScreenshotTitle(
    string RawText,
    string NormalizedText,
    string CleanedQuery,
    string[] FallbackQueries,
    string[] ExtractedSpecs,
    ulong[] DetectedWorkshopIds,
    ScreenshotIdSourceKind IdSource,
    ScreenshotCardSuitability Suitability,
    string? SuitabilityReason);

internal static partial class ScreenshotTitleCleaner
{
    private static readonly Regex BilibiliNoiseUrlPattern = new(
        @"https?://(?:www\.|m\.|space\.)?(?:bilibili\.com|b23\.tv)/\S*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BvOrAvPattern = new(
        @"(?<![A-Za-z0-9])(?:BV[0-9A-Za-z]{8,12}|av\d{5,12}|UID[:：\s]*\d{4,14})(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ExplicitLabeledIdPattern = new(
        @"(?:工坊\s*ID|创意工坊\s*ID|壁纸\s*ID|WE\s*ID|Workshop\s*ID|Steam\s*ID|工坊编号|壁纸编号|(?<![A-Za-z])ID)\s*[:：#]?\s*(\d{7,12})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ExplicitWorkshopUrlPattern = new(
        @"(?:steamcommunity\.com/(?:sharedfiles|workshop)/filedetails/\?[^\s""'<>]*?\bid=|steam://url/CommunityFilePage/|workshop:)(\d{6,15})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UpMetadataLinePattern = new(
        @"^\s*(?:UP\s|@|每日动态壁纸|热门动态壁纸|热门壁纸|\d{1,2}[-./]\d{1,2}$|\d{4}[-./]\d{1,2}[-./]\d{1,2}$|.*(?:小时前|分钟前|天前|昨天|前天)\s*$|.*[·•\.\s]\s*(?:\d{4}[-./])?\d{1,2}\s*[-一\.．/]\s*\d{1,2}\s*$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PlayCountOrDurationLinePattern = new(
        @"^\s*(?:\d+(?:\.\d+)?\s*万|\d{1,6}|[0-5]?\d\s*[:：]\s*[0-5]\d)\s*$",
        RegexOptions.Compiled);

    private static readonly Regex ShowcaseOrCollectionPattern = new(
        @"(?:个人艺术创作集|个人作品展示集|作品展示集|个人作品集|艺术创作集|精选提示词展示|提示词展示|提示词分享|附带提示词|含提示词|壁纸合集|动态壁纸合集|推荐合集|精选合集|盘点|教程|教学|如何制作|制作过程|保姆级|Top\s*\d+|第\s*\d+\s*期|创作集|展示集|ASMR|助眠|舔耳|掏耳|采耳|音声|耳かき|口腔音|抓挠麦克风|耳部按摩|低语把|催眠)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BracketSegmentPattern = new(
        @"([【\[（\(])([^】\]）\)]{1,48})([】\]）\)])",
        RegexOptions.Compiled);

    private static readonly Regex SpecTokenExtractPattern = new(
        @"\b(?:[248]K|1080[Pp]|1440[Pp]|2160[Pp]|60\s*fps|120\s*fps|144\s*fps|240\s*fps|HDR|UHD|Hi-Res|192\s*kHz|60\s*帧|120\s*帧|144\s*帧|纯代码渲染|纯代码音乐律动?)\b|(?:[248]K|60\s*帧|120\s*帧|144\s*帧|HDR|192\s*kHz|Hi-Res|纯代码渲染|纯代码音乐律动?)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Strictly generic wallpaper-sharing boilerplate tokens (NEVER role names, series names, or meaningful numbers!)
    private static readonly Regex GenericBoilerplateTokenPattern = new(
        @"(?:Wallpaper\s*Engine|Wallpaper|小红车|动态壁纸分享|动态壁纸推荐|静态壁纸分享|动态壁纸|静态壁纸|电脑壁纸|桌面壁纸|超清壁纸|高清壁纸|护眼壁纸|壁纸分享|壁纸推荐|壁纸合集|壁纸|纯代码音乐律动?|纯代码渲染|代码渲染|实时渲染|无水印|免费分享|自制分享|音频响应|可交互|互动壁纸|附带提示词|含提示词|超清|高清|蓝光|原画|无损|极清|丝滑|帧率|[248]K|1080[Pp]|1440[Pp]|2160[Pp]|UHD|HDR|ULTRA\s*HD|Hi-Res|192\s*kHz|\d{2,3}\s*(?:fps|帧|Hz)|Live\s*Wallpaper|Animated\s*Wallpaper|Desktop\s*Wallpaper|4K\s*HDR)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TrailingBoilerplatePattern = new(
        @"(?:[\s!！。，,·•\-—~～|｜丨/\\]*)(?:Wallpaper\s*Engine|动态壁纸分享|动态壁纸推荐|动态壁纸|静态壁纸|电脑壁纸|桌面壁纸|壁纸分享|壁纸推荐|壁纸|动态壁|Live\s*Wallpaper|Animated\s*Wallpaper)(?:[\s!！。，,·•\-—~～]*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LeadingBoilerplatePattern = new(
        @"^(?:[\s!！。，,·•\-—~～|｜丨/\\]*)(?:Wallpaper\s*Engine|动态壁纸分享|动态壁纸推荐|动态壁纸|壁纸分享|壁纸推荐)(?:[\s!！。，,·•\-—~～:：|｜丨]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string NormalizeOcrText(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return "";
        string text = rawText.Replace('\r', '\n');
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var keptLines = new List<string>();
        foreach (string line in lines)
        {
            string compact = CollapseCjkSpacing(line);
            if (compact.Length == 0) continue;
            if (PlayCountOrDurationLinePattern.IsMatch(compact)) continue;
            if (keptLines.Count > 0 && UpMetadataLinePattern.IsMatch(compact)) continue;
            keptLines.Add(compact);
        }

        string joined = JoinWrappedOcrLines(keptLines);
        joined = NormalizeOcrBracketArtifacts(joined);
        return MultiSpaceRegex().Replace(joined, " ").Trim();
    }

    public static CleanedScreenshotTitle Analyze(string? rawOcrOrUserText, bool isTruncated = false)
    {
        string raw = (rawOcrOrUserText ?? "").Trim();
        string normalized = NormalizeOcrText(raw);

        if (normalized.Length == 0)
        {
            return new CleanedScreenshotTitle(
                raw,
                "",
                "",
                [],
                [],
                [],
                ScreenshotIdSourceKind.None,
                isTruncated ? ScreenshotCardSuitability.TruncatedOrIncomplete : ScreenshotCardSuitability.ImageOnlyNoTitle,
                isTruncated ? UiText.Get("底部残缺且未识别到标题") : UiText.Get("仅检测到封面，未识别到标题，可手动补词或比对本地预览"));
        }

        // 1. Workshop ID extraction (reusing WorkshopSubscriptions.ParseWorkshopIds, strictly blocking Bilibili/noise IDs)
        var (detectedIds, idSource) = ExtractVerifiedWorkshopIds(raw, normalized);

        // 2. Extract technical specs (4K, 2K, 60fps, 120帧, HDR, 纯代码渲染) as reference metadata
        var specs = ExtractSpecs(normalized);

        // 3. Detect non-single-wallpaper / collection / portfolio / prompt showcase / tutorial
        bool isShowcase = ShowcaseOrCollectionPattern.IsMatch(normalized);

        // 4. Conservatively strip generic prefixes/suffixes while keeping proper nouns, works, characters, numbers & English
        string cleaned = StripGenericBoilerplate(normalized);
        if (cleaned.Length == 0 && detectedIds.Length == 0)
            cleaned = normalized;

        // 5. Build fallback queries for multi-stage lookup when primary query finds 0 items
        string[] fallbacks = BuildFallbackQueries(cleaned, normalized);

        // 6. Determine card suitability
        ScreenshotCardSuitability suitability;
        string? reason = null;
        if (detectedIds.Length > 0 && idSource is ScreenshotIdSourceKind.ExplicitWorkshopUrl or ScreenshotIdSourceKind.ExplicitLabeledId)
        {
            suitability = ScreenshotCardSuitability.ExactWorkshopId;
            reason = idSource == ScreenshotIdSourceKind.ExplicitWorkshopUrl ? UiText.Get("检测到明确工坊链接") : UiText.Get("检测到明确标注的工坊 ID");
        }
        else if (isShowcase)
        {
            suitability = ScreenshotCardSuitability.ReviewShowcaseOrCollection;
            reason = UiText.Get("疑似作品集、合集、教程、提示词或非壁纸类视频，默认不自动选择工坊条目");
        }
        else if (isTruncated)
        {
            suitability = ScreenshotCardSuitability.TruncatedOrIncomplete;
            reason = UiText.Get("卡片靠近截图底部或内容残缺，请核对后决定是否搜索");
        }
        else
        {
            suitability = ScreenshotCardSuitability.Normal;
        }

        return new CleanedScreenshotTitle(
            raw,
            normalized,
            cleaned,
            fallbacks,
            specs,
            detectedIds,
            idSource,
            suitability,
            reason);
    }

    public static (ulong[] Ids, ScreenshotIdSourceKind Source) ExtractVerifiedWorkshopIds(string rawText, string normalizedText)
    {
        // Remove Bilibili URLs, BV/av IDs, UIDs, durations, and dates before delegating to ParseWorkshopIds
        string sanitized = BilibiliNoiseUrlPattern.Replace(rawText, " ");
        sanitized = BvOrAvPattern.Replace(sanitized, " ");

        // Priority 1: Explicit Workshop URLs / steam:// / workshop:
        var explicitUrls = new List<ulong>();
        foreach (Match m in ExplicitWorkshopUrlPattern.Matches(sanitized))
        {
            if (ulong.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) && id > 0 && id != 431960UL)
            {
                if (!explicitUrls.Contains(id)) explicitUrls.Add(id);
            }
        }
        if (explicitUrls.Count > 0)
            return (explicitUrls.ToArray(), ScreenshotIdSourceKind.ExplicitWorkshopUrl);

        // Priority 2: Explicitly labeled Workshop IDs (e.g. "工坊ID: 3262683806")
        var labeled = new List<ulong>();
        foreach (Match m in ExplicitLabeledIdPattern.Matches(sanitized))
        {
            if (ulong.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id)
                && id >= 100_000_000UL && id <= 99_999_999_999UL && id != 431960UL)
            {
                if (!labeled.Contains(id)) labeled.Add(id);
            }
        }
        if (labeled.Count > 0)
            return (labeled.ToArray(), ScreenshotIdSourceKind.ExplicitLabeledId);

        // Priority 3: Bare 9-10 digit candidate via WorkshopSubscriptions.ParseWorkshopIds (must be validated by Steam consumerApp==431960)
        // Strip dates like 20261213 and resolutions like 3840x2160 first
        string bareSanitized = DateLikeStripRegex().Replace(sanitized, " ");
        var parsed = WorkshopSubscriptions.ParseWorkshopIds(bareSanitized);
        if (parsed.Ids.Length > 0)
            return (parsed.Ids, ScreenshotIdSourceKind.OcrBareCandidate);

        // Also check normalizedText if OCR had spaces inside digits only when explicitly labeled
        string normSanitized = BvOrAvPattern.Replace(BilibiliNoiseUrlPattern.Replace(normalizedText, " "), " ");
        foreach (Match m in ExplicitLabeledIdPattern.Matches(normSanitized))
        {
            if (ulong.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id)
                && id >= 100_000_000UL && id <= 99_999_999_999UL && id != 431960UL)
            {
                if (!labeled.Contains(id)) labeled.Add(id);
            }
        }
        if (labeled.Count > 0)
            return (labeled.ToArray(), ScreenshotIdSourceKind.ExplicitLabeledId);

        return ([], ScreenshotIdSourceKind.None);
    }

    private static string StripGenericBoilerplate(string text)
    {
        // Strip Workshop URLs if mixed with title
        string working = ExplicitWorkshopUrlPattern.Replace(text, " ");
        working = BilibiliNoiseUrlPattern.Replace(working, " ");

        // Split by vertical bar separators (｜, |, 丨) into top-level clauses
        string[] rawSegments = VerticalBarSplitRegex().Split(working);
        var keptSegments = new List<string>();
        foreach (string rawSeg in rawSegments)
        {
            string seg = rawSeg.Trim();
            if (seg.Length == 0) continue;
            if (IsPureBoilerplate(seg)) continue;

            // Process bracketed tags inside the segment: drop ONLY pure boilerplate brackets,
            // strip boilerplate tails inside mixed brackets like [krea2_动态壁纸],
            // unwrap non-boilerplate brackets at boundaries (e.g. 【PROJECT NEON】 -> PROJECT NEON)
            seg = BracketSegmentPattern.Replace(seg, match =>
            {
                string inner = match.Groups[2].Value.Trim();
                if (inner.Length == 0 || IsPureBoilerplate(inner))
                    return " ";
                // If a leading bracket mixes a tool tag with explicit "动态壁纸" (e.g. [krea2_动态壁纸]), drop the boilerplate tag cleanly
                if (match.Index == 0 && LeadingWallpaperBracketRegex().IsMatch(inner))
                {
                    string rem = GenericBoilerplateTokenPattern.Replace(inner, "").Trim(' ', '_', '-', '·', '/');
                    if (rem.Length == 0 || ShortAsciiToolTagRegex().IsMatch(rem))
                        return " ";
                    return $" {rem} ";
                }
                // Keep proper noun text (unwrap decorative brackets 【...】 / [...] / leading ASCII tag (...))
                char open = match.Groups[1].Value[0];
                if (open is '【' or '[' || (open == '(' && match.Index == 0 && LeadingAsciiParenTagRegex().IsMatch(inner)))
                    return $" {inner} ";
                return match.Value;
            });

            // Remove leading/trailing standalone generic boilerplate phrases when title text remains
            string stripped = LeadingBoilerplatePattern.Replace(seg, "").Trim();
            for (int pass = 0; pass < 3; pass++)
            {
                string next = TrailingBoilerplatePattern.Replace(stripped, "").Trim();
                if (next.Length == 0 || next == stripped) break;
                stripped = next;
            }

            // Trim dangling outer punctuation while keeping meaningful trailing marks like "22 33" or "05"
            stripped = stripped.Trim(' ', '｜', '|', '丨', '!', '！', '·', '•', '/', '\\');
            if (stripped.Length > 0 && !IsPureBoilerplate(stripped))
                keptSegments.Add(stripped);
        }

        string result = string.Join(" ", keptSegments);
        result = MultiSpaceRegex().Replace(result, " ").Trim();
        return result;
    }

    private static bool IsPureBoilerplate(string segment)
    {
        string residual = GenericBoilerplateTokenPattern.Replace(segment, "");
        residual = PureBoilerplatePunctRegex().Replace(residual, "");
        return residual.Length == 0;
    }

    private static string[] ExtractSpecs(string text)
    {
        var specs = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in SpecTokenExtractPattern.Matches(text))
        {
            string val = AnyWhitespaceRegex().Replace(m.Value.Trim(), "");
            if (val.Equals("4k", StringComparison.OrdinalIgnoreCase)) val = "4K";
            else if (val.Equals("2k", StringComparison.OrdinalIgnoreCase)) val = "2K";
            else if (val.Equals("8k", StringComparison.OrdinalIgnoreCase)) val = "8K";
            else if (val.Equals("hdr", StringComparison.OrdinalIgnoreCase)) val = "HDR";
            if (seen.Add(val)) specs.Add(val);
        }
        return specs.ToArray();
    }

    private static string[] BuildFallbackQueries(string cleaned, string normalized)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(cleaned)) seen.Add(cleaned);

        void TryAdd(string? q)
        {
            string trimmed = MultiSpaceRegex().Replace((q ?? "").Trim(), " ");
            if (trimmed.Length < 2) return;
            if (IsPureBoilerplate(trimmed)) return;
            if (seen.Add(trimmed)) list.Add(trimmed);
        }

        // Fallback 1: For 3+ word Latin/alphanumeric titles (e.g. "PROJECT NEON GEMINI"),
        // prioritize the trailing 2 significant tokens ("NEON GEMINI") ahead of single-word fallbacks.
        var words = cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length >= 3 && words.All(w => AsciiWordTokenRegex().IsMatch(w)))
        {
            TryAdd(string.Join(" ", words[^2..]));
        }

        // Fallback 2: If original had a leading bracketed non-boilerplate tag (e.g. 【Krea2】洁尔佩塔-触摸夕阳),
        // try without that leading bracket tag as well!
        var leadingTag = LeadingBracketTagRegex().Match(normalized);
        if (leadingTag.Success)
        {
            string withoutTag = StripGenericBoilerplate(leadingTag.Groups[1].Value);
            TryAdd(withoutTag);
        }

        // Fallback 3: If cleaned has a leading English/alphanumeric tool prefix followed by CJK (e.g. "Krea2 《光与影》 原神 桑多涅")
        var leadingPrefix = LeadingAsciiBeforeCjkRegex().Match(cleaned);
        if (leadingPrefix.Success)
            TryAdd(leadingPrefix.Groups[1].Value);

        // Fallback 4: Split by dash / colon / book-title marks to extract high-signal clauses
        string[] parts = ClauseSplitRegex().Split(cleaned)
            .Select(p => p.Trim(' ', '-', '—', '（', '）', '(', ')', '!', '！'))
            .Where(p => p.Length >= 2 && !IsPureBoilerplate(p))
            .ToArray();
        if (parts.Length >= 2)
        {
            // Longest clause first, then first clause (often character/work name)
            foreach (string part in parts.OrderByDescending(p => p.Length).Take(2))
                TryAdd(part);
            TryAdd(parts[0]);
        }

        // Fallback 5: Original normalized title (in case Workshop uploader literally kept the full noisy string!)
        if (!string.Equals(normalized, cleaned, StringComparison.OrdinalIgnoreCase) && normalized.Length <= 80)
            TryAdd(normalized);

        return list.Take(4).ToArray();
    }

    private static string CollapseCjkSpacing(string line)
    {
        string s = line.Trim();
        if (s.Length == 0) return "";
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (char.IsWhiteSpace(c))
            {
                // Skip repeated whitespace
                if (sb.Length == 0 || sb[^1] == ' ') continue;
                char prev = sb[^1];
                int nextIdx = i + 1;
                while (nextIdx < s.Length && char.IsWhiteSpace(s[nextIdx])) nextIdx++;
                if (nextIdx >= s.Length) break;
                char next = s[nextIdx];

                // Collapse spaces between CJK/fullwidth characters, or between CJK and digits/brackets/punctuation
                bool prevCjk = IsCjkOrFullwidth(prev);
                bool nextCjk = IsCjkOrFullwidth(next);
                bool bracketAttach = prev is '【' or '[' or '（' or '(' or '《' or '〖'
                    || next is '】' or ']' or '）' or ')' or '》' or '〗' or '!' or '！' or '，' or '。' or '、';
                bool cjkNumAttach = (prevCjk && char.IsDigit(next)) || (char.IsDigit(prev) && nextCjk);
                bool kUnitAttach = char.IsDigit(prev) && (next is 'k' or 'K') && (nextIdx + 1 >= s.Length || !char.IsLetter(s[nextIdx + 1]));

                if ((prevCjk && nextCjk) || bracketAttach || cjkNumAttach || kUnitAttach)
                    continue;

                sb.Append(' ');
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString().Trim();
    }

    private static string JoinWrappedOcrLines(List<string> lines)
    {
        if (lines.Count == 0) return "";
        if (lines.Count == 1) return lines[0];

        var sb = new StringBuilder(lines[0]);
        for (int i = 1; i < lines.Count; i++)
        {
            string next = lines[i];
            if (next.Length == 0) continue;
            char prevEnd = sb[^1];
            char nextStart = next[0];
            // If a CJK word wrapped across two lines (e.g., "动态壁" + "纸分享"), join without inserting a space
            if (IsCjkOrFullwidth(prevEnd) && IsCjkOrFullwidth(nextStart))
                sb.Append(next);
            else
                sb.Append(' ').Append(next);
        }
        return sb.ToString();
    }

    private static string NormalizeOcrBracketArtifacts(string text)
    {
        if (text.Length == 0) return "";
        string s = text.Replace('〖', '【').Replace('〗', '】');

        // Windows zh-Hans OCR occasionally reads "【PROJECT NEON】" as "(PROJECT NEONI", "(Wallpaperl", or "(Krea21"
        // Fix ONLY when the string starts with '(' + ASCII/Tag without a matching ')' and ends with 'I'/'l'/'1' before space or CJK.
        s = OcrBrokenLeftBracketRegex().Replace(s, "【$1】");

        // Windows zh-Hans OCR occasionally reads "【4K】" / "【2K】" as "【4 ℃" / "【2 ℃" or "℃" before "动态壁纸"
        s = OcrCelsiusKBracketRegex().Replace(s, "【$1K】");
        s = OcrCelsiusBeforeLiveRegex().Replace(s, " | 【4K】");

        // Windows zh-Hans OCR occasionally reads standalone ASCII "-" or "--" between spaces as Chinese "一" (e.g. "晴空 一 22 33")
        s = OcrYiAsDashSpacedRegex().Replace(s, " -- ");
        // Also when CJK collapsed right before "一" + multi-digit suffix (not "第一" / "唯一" / "统一")
        s = OcrYiAsDashCjkDigitsRegex().Replace(s, " -- ");

        return s;
    }

    private static bool IsCjkOrFullwidth(char c) =>
        (c >= '\u4E00' && c <= '\u9FFF')
        || (c >= '\u3400' && c <= '\u4DBF')
        || (c >= '\u3000' && c <= '\u303F')
        || (c >= '\uFF00' && c <= '\uFFEF')
        || (c >= '\u3040' && c <= '\u30FF');

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpaceRegex();

    [GeneratedRegex(@"\b(?:19|20)\d{2}[-./]?\d{2}[-./]?\d{2}\b")]
    private static partial Regex DateLikeStripRegex();

    [GeneratedRegex(@"\s*[｜|丨]\s*")]
    private static partial Regex VerticalBarSplitRegex();

    [GeneratedRegex(@"(?:动态壁纸|静态壁纸|壁纸分享|壁纸推荐)", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingWallpaperBracketRegex();

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,12}$")]
    private static partial Regex ShortAsciiToolTagRegex();

    [GeneratedRegex(@"^[A-Za-z0-9 _.-]{2,32}$")]
    private static partial Regex LeadingAsciiParenTagRegex();

    [GeneratedRegex(@"[\s【】\[\]（）\(\)《》〈〉「」『』<>|｜丨\-—_~～!！?？.,，。:：;；/\\·•+＋&＆]+")]
    private static partial Regex PureBoilerplatePunctRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex AnyWhitespaceRegex();

    [GeneratedRegex(@"^[A-Za-z0-9._-]+$")]
    private static partial Regex AsciiWordTokenRegex();

    [GeneratedRegex(@"^\s*[【\[（\(][^】\]）\)]{1,24}[】\]）\)]\s*(.+)$")]
    private static partial Regex LeadingBracketTagRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]{2,16}\s+([\u4e00-\u9fff《].+)$")]
    private static partial Regex LeadingAsciiBeforeCjkRegex();

    [GeneratedRegex(@"\s*(?:--|—|－|：|:|\s-\s|《|》)\s*")]
    private static partial Regex ClauseSplitRegex();

    [GeneratedRegex(@"^\(([A-Za-z][A-Za-z0-9 _.-]{1,28})[Il1](?=\s|[\u4e00-\u9fff])")]
    private static partial Regex OcrBrokenLeftBracketRegex();

    [GeneratedRegex(@"[【\[]\s*([248])\s*℃\s*([】\]])?")]
    private static partial Regex OcrCelsiusKBracketRegex();

    [GeneratedRegex(@"[|｜《]\s*℃\s*(?=动态壁纸)")]
    private static partial Regex OcrCelsiusBeforeLiveRegex();

    [GeneratedRegex(@"(?<=\S)\s+一\s+(?=[0-9A-Za-z])")]
    private static partial Regex OcrYiAsDashSpacedRegex();

    [GeneratedRegex(@"(?<![第唯统单这那哪每各])(?<=[\u4e00-\u9fff])一(?=\d{2}\b)")]
    private static partial Regex OcrYiAsDashCjkDigitsRegex();
}
