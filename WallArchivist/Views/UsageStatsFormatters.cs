using System;
using System.Collections.Generic;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

internal static class UsageStatsFormatters
{
    internal static string FormatDurationCompact(long totalSeconds)
    {
        if (totalSeconds <= 0)
            return UiText.IsEnglish ? "0s" : "0秒";

        long days = totalSeconds / 86_400;
        long hours = (totalSeconds % 86_400) / 3_600;
        long minutes = (totalSeconds % 3_600) / 60;
        long seconds = totalSeconds % 60;

        if (days > 0)
        {
            return hours > 0
                ? UiText.Format($"{days:N0}天 {hours}小时")
                : UiText.Format($"{days:N0}天");
        }
        if (hours > 0)
        {
            return minutes > 0
                ? UiText.Format($"{hours}小时 {minutes}分")
                : UiText.Format($"{hours}小时");
        }
        if (minutes > 0)
        {
            return seconds > 0 && minutes < 10
                ? UiText.Format($"{minutes}分 {seconds}秒")
                : UiText.Format($"{minutes}分");
        }
        return UiText.Format($"{seconds}秒");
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
        UsageRankBy.ActiveScreen => UiText.Get("亮屏陪伴时长"),
        UsageRankBy.CalendarSpan => UiText.Get("严格挂图跨度"),
        UsageRankBy.Switches => UiText.Get("切换次数"),
        _ => UiText.Get("综合最爱")
    };

    internal static string FormatWallpaperType(string? type) => (type ?? "").Trim().ToLowerInvariant() switch
    {
        "video" => UiText.Get("视频"),
        "scene" => UiText.Get("场景"),
        "web" => UiText.Get("网页"),
        "application" => UiText.Get("应用"),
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
            (UiText.Get("累计亮屏陪伴"), FormatDurationCompact(s.TotalActiveScreenSeconds)),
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
