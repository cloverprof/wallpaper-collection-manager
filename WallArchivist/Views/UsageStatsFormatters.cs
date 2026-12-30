using System;
using System.Collections.Generic;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

internal static class UsageStatsFormatters
{
    internal static string FormatDurationCompact(long totalSeconds) =>
        FormatDurationCompact(totalSeconds, UiText.IsEnglish);

    internal static string FormatDurationCompact(long totalSeconds, bool english)
    {
        if (totalSeconds <= 0)
            return english ? "0s" : "0秒";

        long days = totalSeconds / 86_400;
        long hours = (totalSeconds % 86_400) / 3_600;
        long minutes = (totalSeconds % 3_600) / 60;
        long seconds = totalSeconds % 60;

        if (days > 0)
        {
            if (english)
                return hours > 0 ? $"{days:N0}d {hours}h" : $"{days:N0}d";
            return hours > 0
                ? UiText.Format($"{days:N0}天 {hours}小时")
                : UiText.Format($"{days:N0}天");
        }
        if (hours > 0)
        {
            if (english)
                return minutes > 0 ? $"{hours}h {minutes}m" : $"{hours}h";
            return minutes > 0
                ? UiText.Format($"{hours}小时 {minutes}分")
                : UiText.Format($"{hours}小时");
        }
        if (minutes > 0)
        {
            if (english)
                return seconds > 0 && minutes < 10 ? $"{minutes}m {seconds}s" : $"{minutes}m";
            return seconds > 0 && minutes < 10
                ? UiText.Format($"{minutes}分 {seconds}秒")
                : UiText.Format($"{minutes}分");
        }
        return english ? $"{seconds}s" : UiText.Format($"{seconds}秒");
    }

    internal readonly record struct MetricPart(string Text, bool IsNumber);

    internal static MetricPart[] BuildDurationParts(long totalSeconds) =>
        BuildDurationParts(totalSeconds, UiText.IsEnglish);

    internal static MetricPart[] BuildDurationParts(long totalSeconds, bool english)
    {
        if (totalSeconds <= 0)
            return [new("0", true), new(english ? "s" : "秒", false)];

        long days = totalSeconds / 86_400;
        long hours = (totalSeconds % 86_400) / 3_600;
        long minutes = (totalSeconds % 3_600) / 60;
        long seconds = totalSeconds % 60;

        if (days > 0)
        {
            if (hours > 0)
            {
                return english
                    ? [new($"{days:N0}", true), new("d ", false), new($"{hours}", true), new("h", false)]
                    : [new($"{days:N0}", true), new("天 ", false), new($"{hours}", true), new("小时", false)];
            }
            return [new($"{days:N0}", true), new(english ? "d" : "天", false)];
        }
        if (hours > 0)
        {
            if (minutes > 0)
            {
                return english
                    ? [new($"{hours}", true), new("h ", false), new($"{minutes}", true), new("m", false)]
                    : [new($"{hours}", true), new("小时 ", false), new($"{minutes}", true), new("分", false)];
            }
            return [new($"{hours}", true), new(english ? "h" : "小时", false)];
        }
        if (minutes > 0)
        {
            if (seconds > 0 && minutes < 10)
            {
                return english
                    ? [new($"{minutes}", true), new("m ", false), new($"{seconds}", true), new("s", false)]
                    : [new($"{minutes}", true), new("分 ", false), new($"{seconds}", true), new("秒", false)];
            }
            return [new($"{minutes}", true), new(english ? "m" : "分", false)];
        }
        return [new($"{seconds}", true), new(english ? "s" : "秒", false)];
    }

    internal static MetricPart[] BuildSwitchCountParts(int switchCount) =>
        BuildSwitchCountParts(switchCount, UiText.IsEnglish);

    internal static MetricPart[] BuildSwitchCountParts(int switchCount, bool english)
    {
        if (english)
            return [new($"{switchCount:N0}", true), new(switchCount == 1 ? " switch" : " switches", false)];
        return [new($"{switchCount:N0}", true), new(" 次", false)];
    }

    internal static double ComputeLeaderboardActionsColumnWidth(bool english, bool multiMonitor) =>
        english ? (multiMonitor ? 230 : 198) : (multiMonitor ? 182 : 148);

    internal static double ResolveLeaderboardWideBreakpoint(bool english, bool multiMonitor, double metricColWidth = 108)
    {
        double actionsWidth = ComputeLeaderboardActionsColumnWidth(english, multiMonitor);
        // Rank(36) + Thumb(48) + 3*metricCol + 6*spacing(60) + host/card pad(64) + minTitle(160)
        double computed = 36 + 48 + (metricColWidth * 3) + 60 + 64 + actionsWidth + 160;
        return Math.Max(860, computed);
    }

    internal static string FormatDurationShort(long totalSeconds)
    {
        if (totalSeconds <= 0)
            return UiText.IsEnglish ? "0m" : "0分";
        if (totalSeconds < 60)
            return UiText.IsEnglish ? "<1m" : "<1分";
        return FormatDurationCompact(totalSeconds);
    }

    internal static string FormatBytes(long bytes) =>
        bytes > 0 ? WallpaperDiskSize.FormatCompact(bytes) : "0 B";

    internal static string FormatSwitchSource(UsageSwitchSource source) => source switch
    {
        UsageSwitchSource.Random => UiText.Get("随机抽取"),
        UsageSwitchSource.External => UiText.Get("外部切换"),
        _ => UiText.Get("应用切换")
    };

    internal static string FormatRankBy(UsageRankBy rankBy) => rankBy switch
    {
        UsageRankBy.ActiveScreen => UiText.Get("亮屏时长"),
        UsageRankBy.CalendarSpan => UiText.Get("挂图时长"),
        UsageRankBy.Switches => UiText.Get("切换次数"),
        _ => UiText.Get("综合排行")
    };

    internal static string FormatLeaderboardStatsLine(long activeScreenSeconds, long calendarSpanSeconds, int switchCount) =>
        FormatLeaderboardStatsLine(activeScreenSeconds, calendarSpanSeconds, switchCount, UiText.IsEnglish);

    internal static string FormatLeaderboardStatsLine(long activeScreenSeconds, long calendarSpanSeconds, int switchCount, bool english)
    {
        string active = FormatDurationCompact(activeScreenSeconds, english);
        string span = FormatDurationCompact(calendarSpanSeconds, english);
        if (english)
        {
            string switchWord = switchCount == 1 ? "switch" : "switches";
            return $"Active {active} · Total {span} · {switchCount:N0} {switchWord}";
        }
        return $"亮屏 {active} · 显示 {span} · 切换 {switchCount:N0} 次";
    }

    internal static string FormatLeaderboardTags(string[] works, string[] characters)
    {
        if (works.Length == 0 && characters.Length == 0) return "";
        var labels = new string[4];
        int count = 0;
        void Add(string label)
        {
            if (label.Length > 0 && !labels.AsSpan(0, count).Contains(label, StringComparer.OrdinalIgnoreCase))
                labels[count++] = label;
        }

        foreach (string work in works)
        {
            Add(work.Trim());
            if (count == 2) break;
        }

        int workCount = count;
        foreach (string character in characters)
        {
            string name = character.Trim();
            // Match the longest complete work name. A colon or space can itself be
            // part of a title, and a work omitted from the line must stay qualified.
            string prefix = "";
            foreach (string work in works)
            {
                string title = work.Trim();
                if (title.Length <= prefix.Length || !name.StartsWith(title, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (name.Length == title.Length || char.IsWhiteSpace(name[title.Length]) || IsSeparator(name[title.Length]))
                    prefix = title;
            }

            if (labels.AsSpan(0, workCount).Contains(prefix, StringComparer.OrdinalIgnoreCase))
            {
                var rest = name.AsSpan(prefix.Length).TrimStart();
                if (!rest.IsEmpty && IsSeparator(rest[0])) rest = rest[1..].TrimStart();
                name = rest.ToString();
            }
            Add(name);
            if (count == workCount + 2) break;
        }
        return string.Join(" · ", labels, 0, count);

        static bool IsSeparator(char c) => c is '，' or ',' or '·' or '—' or '/' or '／' or '：' or ':' or '›';
    }

    internal static string FormatWallpaperType(string? type) => (type ?? "").Trim().ToLowerInvariant() switch
    {
        "video" => UiText.Get("视频"),
        "scene" => UiText.Get("场景"),
        "web" => UiText.Get("网页"),
        "application" => UiText.Get("应用程序"),
        "image" => UiText.Get("图片"),
        _ => UiText.Get("壁纸")
    };

    internal static string FormatManifestHeadline(VaultManifest manifest)
    {
        string dateText = manifest.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        string sizeText = FormatBytes(manifest.Summary.TotalPayloadBytes);
        return UiText.Format($"备份于 {dateText} · 来自 {manifest.MachineTag} · v{manifest.AppVersion} · {manifest.Summary.FileCount} 个文件（{sizeText}）");
    }

    internal static IReadOnlyList<(string Label, string Value)> BuildManifestMetrics(VaultManifest manifest)
    {
        var s = manifest.Summary;
        return
        [
            (UiText.Get("统计记录壁纸"), UiText.Format($"{s.TrackedWallpaperCount:N0} 张")),
            (UiText.Get("切换会话日志"), UiText.Format($"{s.UsageSessionCount:N0} 条")),
            (UiText.Get("累计亮屏"), FormatDurationCompact(s.TotalActiveScreenSeconds)),
            (UiText.Get("分类规则作品"), UiText.Format($"{s.RuleWorkCount:N0} 项")),
            (UiText.Get("手动标签覆盖"), UiText.Format($"{s.ManualTagCount:N0} 项")),
            (UiText.Get("主题取景覆写"), UiText.Format($"{s.ThemeOverrideCount:N0} 项")),
            (UiText.Get("壁纸集 / 视图"), $"{s.WallpaperSetCount:N0} / {s.SavedViewCount:N0}"),
            (UiText.Get("收藏 / 分组 / 预设"), $"{s.FavoriteCount:N0} / {s.GroupCount:N0} / {s.PresetWallpaperCount:N0}")
        ];
    }

    internal static string FormatManifestCompactSummary(VaultManifest manifest)
    {
        var s = manifest.Summary;
        return UiText.Format($"统计 {s.TrackedWallpaperCount:N0} 张（亮屏 {FormatDurationCompact(s.TotalActiveScreenSeconds)}）· 规则作品 {s.RuleWorkCount:N0} · 手动标签 {s.ManualTagCount:N0} · 主题覆写 {s.ThemeOverrideCount:N0} · 壁纸集 {s.WallpaperSetCount:N0} · 视图 {s.SavedViewCount:N0}");
    }
}
