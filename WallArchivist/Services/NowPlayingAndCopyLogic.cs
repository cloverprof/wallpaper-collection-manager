using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using WallArchivist.Classification;

namespace WallArchivist.Services;

internal enum WallpaperCopyKind
{
    TitleAndWorkshopId = 0,
    TitleOnly = 1,
    WorkshopIdOnly = 2
}

internal static class WallpaperCopyFormatter
{
    internal static string? ExtractNumericWorkshopId(WallpaperInfo? wallpaper) =>
        wallpaper is null ? null : ExtractNumericWorkshopId(wallpaper.WorkshopId, wallpaper.ProjectJsonPath);

    internal static string? ExtractNumericWorkshopId(string? workshopId, string? projectJsonPath)
    {
        if (TryParsePositiveWorkshopId(workshopId, out string? parsed))
            return parsed;

        string? canonical = WallpaperUsageKey.Normalize(projectJsonPath, workshopId);
        return WallpaperUsageKey.ExtractWorkshopId(canonical);
    }

    internal static string ResolveShareTitle(WallpaperInfo? wallpaper)
    {
        if (wallpaper is null) return UiText.Get("未命名壁纸");
        string? candidate = !string.IsNullOrWhiteSpace(wallpaper.DisplayName)
            ? wallpaper.DisplayName
            : wallpaper.Title;
        return NormalizeTitle(candidate);
    }

    internal static string FormatTitleOnly(string? title) => NormalizeTitle(title);

    internal static string? FormatWorkshopIdOnly(string? workshopId, string? projectJsonPath = null) =>
        ExtractNumericWorkshopId(workshopId, projectJsonPath);

    internal static string FormatTitleAndWorkshopId(string? title, string? workshopId, bool isEnglish, string? projectJsonPath = null)
    {
        string cleanTitle = NormalizeTitle(title);
        string? numericId = ExtractNumericWorkshopId(workshopId, projectJsonPath);
        if (numericId is null)
            return cleanTitle;

        return isEnglish
            ? $"{cleanTitle} (Workshop ID: {numericId})"
            : $"{cleanTitle} (工坊号: {numericId})";
    }

    internal static string? FormatCopyText(WallpaperInfo wallpaper, WallpaperCopyKind kind, bool isEnglish)
    {
        string title = ResolveShareTitle(wallpaper);
        string? numericId = ExtractNumericWorkshopId(wallpaper);
        return FormatCopyText(title, numericId, kind, isEnglish);
    }

    internal static string? FormatCopyText(string? title, string? workshopId, WallpaperCopyKind kind, bool isEnglish, string? projectJsonPath = null) =>
        kind switch
        {
            WallpaperCopyKind.TitleAndWorkshopId => FormatTitleAndWorkshopId(title, workshopId, isEnglish, projectJsonPath),
            WallpaperCopyKind.TitleOnly => FormatTitleOnly(title),
            WallpaperCopyKind.WorkshopIdOnly => FormatWorkshopIdOnly(workshopId, projectJsonPath),
            _ => FormatTitleOnly(title)
        };

    private static string NormalizeTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return UiText.Get("未命名壁纸");
        return title.Trim();
    }

    private static bool TryParsePositiveWorkshopId(string? raw, out string? normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string trimmed = raw.Trim();
        if (trimmed.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed["workshop:".Length..].Trim();
        if (ulong.TryParse(trimmed, out ulong id) && id != 0)
        {
            normalized = id.ToString();
            return true;
        }
        return false;
    }
}

internal sealed record NowPlayingMonitorEntry(
    string MonitorKey,
    int MonitorIndex,
    string RawFilePath);

internal sealed record NowPlayingItem(
    string MonitorKey,
    int MonitorIndex,
    string RawFilePath,
    string? CanonicalKey,
    WallpaperInfo? Wallpaper,
    string DisplayTitle,
    string? WorkshopId,
    string? PreviewPath,
    bool IsInLibrary,
    bool IsHiddenByRatingFilter,
    bool IsLocalWallpaper);

internal sealed record NowPlayingSnapshot(
    IReadOnlyList<NowPlayingItem> Monitors,
    int ActiveMonitorIndex)
{
    internal static readonly NowPlayingSnapshot Empty = new([], -1);

    internal bool HasActiveWallpaper => ActiveMonitorIndex >= 0 && ActiveMonitorIndex < Monitors.Count;
    internal NowPlayingItem? ActiveItem => HasActiveWallpaper ? Monitors[ActiveMonitorIndex] : null;
    internal bool IsMultiMonitor => Monitors.Count > 1;
}

internal static class NowPlayingStateResolver
{
    internal static int ParseMonitorIndex(string? monitorKey)
    {
        if (string.IsNullOrWhiteSpace(monitorKey)) return int.MaxValue;
        string trimmed = monitorKey.Trim();
        if (trimmed.StartsWith("Monitor", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(trimmed["Monitor".Length..], out int idx)
            && idx >= 0)
        {
            return idx;
        }
        return int.MaxValue;
    }

    internal static NowPlayingMonitorEntry[] ParseMonitorSignature(string? signature)
    {
        if (string.IsNullOrWhiteSpace(signature)) return [];

        var byKey = new Dictionary<string, NowPlayingMonitorEntry>(StringComparer.OrdinalIgnoreCase);
        var lines = signature.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string line in lines)
        {
            int eq = line.IndexOf('=');
            if (eq <= 0 || eq + 1 >= line.Length) continue;
            string key = line[..eq].Trim();
            string file = line[(eq + 1)..].Trim();
            if (key.Length == 0 || file.Length == 0) continue;
            byKey[key] = new NowPlayingMonitorEntry(key, ParseMonitorIndex(key), file);
        }

        if (byKey.Count == 0) return [];
        var list = byKey.Values.ToArray();
        Array.Sort(list, CompareMonitorEntry);
        return list;
    }

    internal static NowPlayingMonitorEntry[] ApplyLiveSwitch(
        IReadOnlyList<NowPlayingMonitorEntry> current,
        string? projectJsonPath,
        int monitorIndex)
    {
        if (string.IsNullOrWhiteSpace(projectJsonPath))
            return current is NowPlayingMonitorEntry[] arr ? arr : current.ToArray();

        string trimmedPath = projectJsonPath.Trim();
        if (monitorIndex < 0)
        {
            if (current.Count == 0)
                return [new NowPlayingMonitorEntry("Monitor0", 0, trimmedPath)];

            var updated = new NowPlayingMonitorEntry[current.Count];
            for (int i = 0; i < current.Count; i++)
                updated[i] = current[i] with { RawFilePath = trimmedPath };
            return updated;
        }

        string targetKey = $"Monitor{monitorIndex}";
        var next = new List<NowPlayingMonitorEntry>(current.Count + 1);
        bool replaced = false;
        for (int i = 0; i < current.Count; i++)
        {
            var existing = current[i];
            if (existing.MonitorIndex == monitorIndex
                || string.Equals(existing.MonitorKey, targetKey, StringComparison.OrdinalIgnoreCase))
            {
                next.Add(new NowPlayingMonitorEntry(targetKey, monitorIndex, trimmedPath));
                replaced = true;
            }
            else
            {
                next.Add(existing);
            }
        }
        if (!replaced)
            next.Add(new NowPlayingMonitorEntry(targetKey, monitorIndex, trimmedPath));

        next.Sort(CompareMonitorEntry);
        return next.ToArray();
    }

    internal static NowPlayingSnapshot ResolveSnapshot(
        IReadOnlyList<NowPlayingMonitorEntry> entries,
        IReadOnlyList<WallpaperInfo> library,
        string? fallbackUsageKey,
        string? fallbackUsageTitle,
        int preferredMonitorIndex,
        Func<WallpaperInfo, bool>? isAllowedByRatingFilter = null,
        Func<string, string?>? fallbackTitleFromFile = null,
        Func<string, string?>? fallbackPreviewFromFile = null)
    {
        Dictionary<string, WallpaperInfo>? byWorkshopId = null;
        Dictionary<string, WallpaperInfo>? byThemeKey = null;
        if (library.Count > 0)
        {
            byWorkshopId = new Dictionary<string, WallpaperInfo>(library.Count, StringComparer.Ordinal);
            byThemeKey = new Dictionary<string, WallpaperInfo>(library.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < library.Count; i++)
            {
                var wp = library[i];
                if (WallpaperCopyFormatter.ExtractNumericWorkshopId(wp) is { } wid)
                    byWorkshopId.TryAdd(wid, wp);
                if (WallpaperThemeKey.FromPath(wp.ProjectJsonPath) is { } themeKey)
                    byThemeKey.TryAdd(themeKey, wp);
            }
        }

        WallpaperInfo? MatchLibrary(string? rawFileOrKey, string? canonicalKey, string? workshopId)
        {
            if (workshopId is not null && byWorkshopId is not null && byWorkshopId.TryGetValue(workshopId, out var byId))
                return byId;
            if (canonicalKey is not null && byThemeKey is not null && byThemeKey.TryGetValue(canonicalKey, out var byCanon))
                return byCanon;
            if (!string.IsNullOrWhiteSpace(rawFileOrKey)
                && WallpaperThemeKey.FromPath(rawFileOrKey) is { } pathKey
                && byThemeKey is not null
                && byThemeKey.TryGetValue(pathKey, out var byPath))
                return byPath;
            return null;
        }

        var items = new List<NowPlayingItem>(Math.Max(1, entries.Count));
        if (entries.Count > 0)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                string? canonical = WallpaperUsageKey.Normalize(entry.RawFilePath);
                string? workshopId = WallpaperUsageKey.ExtractWorkshopId(canonical)
                    ?? WallpaperCopyFormatter.ExtractNumericWorkshopId(null, entry.RawFilePath);
                var matched = MatchLibrary(entry.RawFilePath, canonical, workshopId);
                if (matched is not null && workshopId is null)
                    workshopId = WallpaperCopyFormatter.ExtractNumericWorkshopId(matched);

                bool hiddenByRating = matched is not null
                    && isAllowedByRatingFilter is not null
                    && !isAllowedByRatingFilter(matched);

                string title = matched is not null
                    ? WallpaperCopyFormatter.ResolveShareTitle(matched)
                    : ResolveFallbackTitle(entry.RawFilePath, i == 0 ? fallbackUsageTitle : null, workshopId, fallbackTitleFromFile);

                string? preview = matched?.PreviewPath
                    ?? fallbackPreviewFromFile?.Invoke(entry.RawFilePath);

                items.Add(new NowPlayingItem(
                    entry.MonitorKey,
                    entry.MonitorIndex,
                    entry.RawFilePath,
                    canonical,
                    matched,
                    title,
                    workshopId,
                    preview,
                    IsInLibrary: matched is not null,
                    IsHiddenByRatingFilter: hiddenByRating,
                    IsLocalWallpaper: workshopId is null));
            }
        }
        else if (!string.IsNullOrWhiteSpace(fallbackUsageKey))
        {
            string? canonical = WallpaperUsageKey.Normalize(fallbackUsageKey);
            string? workshopId = WallpaperUsageKey.ExtractWorkshopId(canonical);
            var matched = MatchLibrary(fallbackUsageKey, canonical, workshopId);
            if (matched is not null && workshopId is null)
                workshopId = WallpaperCopyFormatter.ExtractNumericWorkshopId(matched);

            bool hiddenByRating = matched is not null
                && isAllowedByRatingFilter is not null
                && !isAllowedByRatingFilter(matched);

            string title = matched is not null
                ? WallpaperCopyFormatter.ResolveShareTitle(matched)
                : ResolveFallbackTitle(fallbackUsageKey, fallbackUsageTitle, workshopId, fallbackTitleFromFile);

            items.Add(new NowPlayingItem(
                "Monitor0",
                0,
                matched?.ProjectJsonPath ?? fallbackUsageKey,
                canonical,
                matched,
                title,
                workshopId,
                matched?.PreviewPath,
                IsInLibrary: matched is not null,
                IsHiddenByRatingFilter: hiddenByRating,
                IsLocalWallpaper: workshopId is null));
        }

        if (items.Count == 0)
            return NowPlayingSnapshot.Empty;

        int activeIdx = 0;
        if (preferredMonitorIndex >= 0)
        {
            int found = items.FindIndex(item => item.MonitorIndex == preferredMonitorIndex);
            if (found >= 0) activeIdx = found;
        }
        return new NowPlayingSnapshot(items, activeIdx);
    }

    private static string ResolveFallbackTitle(
        string rawFileOrKey,
        string? fallbackUsageTitle,
        string? workshopId,
        Func<string, string?>? fallbackTitleFromFile)
    {
        if (fallbackTitleFromFile is not null)
        {
            string? fromFile = fallbackTitleFromFile(rawFileOrKey);
            if (!string.IsNullOrWhiteSpace(fromFile))
                return fromFile.Trim();
        }
        if (!string.IsNullOrWhiteSpace(fallbackUsageTitle))
            return fallbackUsageTitle.Trim();

        try
        {
            string normalized = rawFileOrKey.Trim().Replace('/', Path.DirectorySeparatorChar);
            string? dirName = Path.GetFileName(Path.GetDirectoryName(normalized));
            if (!string.IsNullOrWhiteSpace(dirName) && !string.Equals(dirName, "431960", StringComparison.OrdinalIgnoreCase))
                return dirName;
        }
        catch (ArgumentException) { }

        return workshopId is not null ? $"#{workshopId}" : UiText.Get("未知壁纸");
    }

    private static int CompareMonitorEntry(NowPlayingMonitorEntry a, NowPlayingMonitorEntry b)
    {
        int cmp = a.MonitorIndex.CompareTo(b.MonitorIndex);
        return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.MonitorKey, b.MonitorKey);
    }
}

internal sealed record ClassificationLocatePlan(
    FacetOption[] TargetFolders,
    FacetKind Depth0Grouping,
    FacetKind? Depth1Grouping,
    string DisplayPath,
    bool IsDirectAtTarget);

internal static class ClassificationHierarchyLocator
{
    internal static bool IsAllowedByActiveRatingFilter(
        WallpaperInfo wallpaper,
        WallpaperRatingFilter ageRatings,
        bool generalSceneryOnly,
        Func<WallpaperInfo, bool>? hasSceneryTag = null)
    {
        if (wallpaper is null) return false;
        if (generalSceneryOnly)
        {
            if (wallpaper.EffectiveArchiveRating != ArchiveRating.Safe)
                return false;
            return hasSceneryTag is null || hasSceneryTag(wallpaper);
        }

        return ageRatings.Allows(wallpaper.EffectiveArchiveRating);
    }

    internal static WallpaperRatingFilter RelaxRatingFilterFor(WallpaperRatingFilter current, ArchiveRating rating) =>
        RatingLabels.NormalizeFilter(current | WallpaperContentRatings.ToFilterFlag(rating));

    internal static ClassificationLocatePlan ResolveStandardHierarchy(
        WallpaperInfo target,
        IReadOnlyList<WallpaperInfo> visibleLibrary,
        Func<FacetKind, IReadOnlyList<FacetKey>, IReadOnlyList<WallpaperInfo>, IReadOnlyList<FacetOption>> getOptions,
        Func<WallpaperInfo, FacetKind, IReadOnlySet<FacetKey>, bool> isInFolder,
        bool showTopicWorks,
        string rootLabel)
    {
        if (target is null || visibleLibrary.Count == 0)
            return new ClassificationLocatePlan([], FacetKind.Work, null, rootLabel, IsDirectAtTarget: false);

        // Depth 0: Standard Work grouping
        var rawDepth0 = getOptions(FacetKind.Work, [], visibleLibrary);
        var visibleDepth0 = ClassificationDirectorySettings.ApplyTopicWorkView(rawDepth0, FacetKind.Work, showTopicWorks);
        var contents0 = new ClassificationFolderContents(
            visibleDepth0,
            parentScope: null,
            isInFolder: (wp, keys) => isInFolder(wp, FacetKind.Work, keys));

        var matchingWorkFolders = new List<FacetOption>();
        var probeKey = new HashSet<FacetKey>(1);
        for (int i = 0; i < contents0.Folders.Length; i++)
        {
            var folder = contents0.Folders[i];
            probeKey.Clear();
            probeKey.Add(folder.Key);
            if (isInFolder(target, FacetKind.Work, probeKey))
                matchingWorkFolders.Add(folder);
        }

        if (matchingWorkFolders.Count == 0)
        {
            bool directAtRoot = contents0
                .DirectWallpapers(visibleLibrary, includeUngrouped: true, (wp, keys) => isInFolder(wp, FacetKind.Work, keys))
                .Any(item => ReferenceEquals(item.Wallpaper, target) || Equals(item.Wallpaper, target));
            return new ClassificationLocatePlan([], FacetKind.Work, null, rootLabel, IsDirectAtTarget: directAtRoot);
        }

        // Prefer real Works (non-empty, non-topic) -> topic Works -> Unclassified ("")
        FacetOption bestWork = PickBestWorkFolder(matchingWorkFolders);
        probeKey.Clear();
        probeKey.Add(bestWork.Key);
        var scope1 = visibleLibrary.Where(wp => isInFolder(wp, FacetKind.Work, probeKey)).ToArray();
        FacetKey[] depth1Filter = [bestWork.Key];

        if (!string.IsNullOrEmpty(bestWork.Key.Id))
        {
            // Real or topic Work -> standard Depth 1 is Character
            var charOptions = getOptions(FacetKind.Character, depth1Filter, scope1);
            var contents1 = new ClassificationFolderContents(
                charOptions,
                parentScope: scope1,
                isInFolder: (wp, keys) => isInFolder(wp, FacetKind.Character, keys));

            FacetOption? bestChar = PickBestMatchingFolder(
                contents1.Folders,
                folder =>
                {
                    probeKey.Clear();
                    probeKey.Add(folder.Key);
                    return isInFolder(target, FacetKind.Character, probeKey);
                });
            if (bestChar is not null)
            {
                return new ClassificationLocatePlan(
                    [bestWork, bestChar],
                    FacetKind.Work,
                    FacetKind.Character,
                    $"{bestWork.Name} › {bestChar.Name}",
                    IsDirectAtTarget: true);
            }

            return new ClassificationLocatePlan(
                [bestWork],
                FacetKind.Work,
                FacetKind.Character,
                bestWork.Name,
                IsDirectAtTarget: true);
        }
        else
        {
            // Unclassified Work -> check if target belongs to a multi-item Scenery folder inside Unclassified
            var sceneryOptions = getOptions(FacetKind.Scenery, depth1Filter, scope1);
            var contents1 = new ClassificationFolderContents(
                sceneryOptions,
                parentScope: scope1,
                isInFolder: (wp, keys) => isInFolder(wp, FacetKind.Scenery, keys));

            FacetOption? bestScenery = PickBestMatchingFolder(
                contents1.Folders,
                folder =>
                {
                    probeKey.Clear();
                    probeKey.Add(folder.Key);
                    return isInFolder(target, FacetKind.Scenery, probeKey);
                });
            if (bestScenery is not null)
            {
                return new ClassificationLocatePlan(
                    [bestWork, bestScenery],
                    FacetKind.Work,
                    FacetKind.Scenery,
                    $"{bestWork.Name} › {bestScenery.Name}",
                    IsDirectAtTarget: true);
            }

            return new ClassificationLocatePlan(
                [bestWork],
                FacetKind.Work,
                FacetKind.Character,
                bestWork.Name,
                IsDirectAtTarget: true);
        }
    }

    private static FacetOption PickBestWorkFolder(List<FacetOption> candidates)
    {
        FacetOption best = candidates[0];
        int bestBucket = WorkPriorityBucket(best.Key);
        for (int i = 1; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            int bucket = WorkPriorityBucket(candidate.Key);
            if (bucket < bestBucket || (bucket == bestBucket && candidate.Count > best.Count))
            {
                best = candidate;
                bestBucket = bucket;
            }
        }
        return best;
    }

    private static int WorkPriorityBucket(FacetKey key)
    {
        if (string.IsNullOrEmpty(key.Id)) return 2;
        return ClassificationDirectorySettings.IsGenericTopicWork(key) ? 1 : 0;
    }

    private static FacetOption? PickBestMatchingFolder(FacetOption[] folders, Func<FacetOption, bool> matches)
    {
        FacetOption? best = null;
        for (int i = 0; i < folders.Length; i++)
        {
            var folder = folders[i];
            if (!matches(folder)) continue;
            if (best is null || folder.Count > best.Count)
                best = folder;
        }
        return best;
    }
}
