using System.Globalization;
using System.IO;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ViewModels;

public partial class MainViewModel
{
    private readonly object _wallpaperSetStoreGate = new();
    private WallpaperSetStore? _wallpaperSetStore;

    internal IReadOnlyList<WallpaperInfo> WallpaperSetLibrary => _wallpapers;

    internal static string WallpaperSetTitle(WallpaperInfo wallpaper) => wallpaper.DisplayName;

    internal static WallpaperSetItem ToWallpaperSetItem(WallpaperInfo wallpaper) =>
        new(ClassificationFolderCover.IdentityOf(wallpaper)!, WallpaperSetTitle(wallpaper));

    internal void ResetWallpaperSetsStore()
    {
        lock (_wallpaperSetStoreGate)
            _wallpaperSetStore = null;
    }

    internal WallpaperSetStore GetWallpaperSetsStore(bool reload = false)
    {
        lock (_wallpaperSetStoreGate)
        {
            if (_wallpaperSetStore is null || reload)
            {
                var store = new WallpaperSetStore(LocalDataPaths.ProfileDirectory);
                store.Load();
                try
                {
                    store.MigrateSavedViews(_directorySettings.SavedViews);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
                {
                    System.Diagnostics.Debug.WriteLine($"Legacy savedViews migration skipped: {ex.Message}");
                }
                _wallpaperSetStore = store;
            }
            return _wallpaperSetStore;
        }
    }

    internal WallpaperSetFolder[] OrderedUnifiedWallpaperSets(bool reload = false)
    {
        try { return GetWallpaperSetsStore(reload).OrderedUnifiedEntries(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not read unified wallpaper sets: {ex.Message}");
            return [];
        }
    }

    internal WallpaperInfo[] EvaluateSmartSet(SmartSetQuery query, bool respectCurrentAgeRatings = false)
    {
        var matches = FilterWallpapersCore(
            _wallpapers,
            useFolderFilters: false,
            applyCategoryAndRating: true,
            generalSceneryOnly: false,
            smartQuery: query,
            intersectCurrentAgeRatings: respectCurrentAgeRatings);
        if (matches.Count < 2 || query.SortRules is not { Length: > 0 } rules)
            return [.. matches];

        var nameComparer = StringComparer.Create(CultureInfo.GetCultureInfo("zh-CN"), ignoreCase: true);
        IOrderedEnumerable<WallpaperInfo>? sorted = null;
        foreach (var rule in rules)
        {
            sorted = rule.Field switch
            {
                GallerySortField.Name => rule.Descending
                    ? (sorted is null ? matches.OrderByDescending(w => w.DisplayName, nameComparer) : sorted.ThenByDescending(w => w.DisplayName, nameComparer))
                    : (sorted is null ? matches.OrderBy(w => w.DisplayName, nameComparer) : sorted.ThenBy(w => w.DisplayName, nameComparer)),
                GallerySortField.DiskSize => ApplySmartOrder(sorted, matches, DiskSizeOf, ComparePositiveLong(rule.Descending)),
                GallerySortField.SubscriptionTime => ApplySmartOrder(sorted, matches, SubscriptionTimeOf, CompareNonZeroUint(rule.Descending)),
                GallerySortField.CreationTime => ApplySmartOrder(sorted, matches, CreationTimeOf, CompareNonZeroUint(rule.Descending)),
                GallerySortField.UpdateTime => ApplySmartOrder(sorted, matches, UpdateTimeOf, CompareNonZeroUint(rule.Descending)),
                GallerySortField.WorkshopSubscribers => ApplySmartOrder(sorted, matches,
                    w => (WorkshopSubscribersOf(w), WorkshopLifetimeSubscribersOf(w)), CompareNonZeroUlongPair(rule.Descending)),
                GallerySortField.WorkshopFavorites => ApplySmartOrder(sorted, matches, WorkshopFavoritesOf, CompareNonZeroUlong(rule.Descending)),
                GallerySortField.WorkshopScore => ApplySmartOrder(sorted, matches,
                    w => (WorkshopScoreOf(w), WorkshopVotesUpOf(w)), CompareNonZeroScorePair(rule.Descending)),
                GallerySortField.ApprovedTrophy => rule.Descending
                    ? (sorted is null ? matches.OrderByDescending(w => IsApprovedOf(w) ? 1 : 0) : sorted.ThenByDescending(w => IsApprovedOf(w) ? 1 : 0))
                    : (sorted is null ? matches.OrderBy(w => IsApprovedOf(w) ? 1 : 0) : sorted.ThenBy(w => IsApprovedOf(w) ? 1 : 0)),
                GallerySortField.Random => rule.Descending
                    ? (sorted is null ? matches.OrderByDescending(w => RandomRankOf(w.ProjectJsonPath ?? w.Title)) : sorted.ThenByDescending(w => RandomRankOf(w.ProjectJsonPath ?? w.Title)))
                    : (sorted is null ? matches.OrderBy(w => RandomRankOf(w.ProjectJsonPath ?? w.Title)) : sorted.ThenBy(w => RandomRankOf(w.ProjectJsonPath ?? w.Title))),
                _ => sorted
            };
        }
        return sorted is null ? [.. matches] : sorted.ToArray();

        static IOrderedEnumerable<WallpaperInfo> ApplySmartOrder<TKey>(
            IOrderedEnumerable<WallpaperInfo>? current,
            List<WallpaperInfo> source,
            Func<WallpaperInfo, TKey> keySelector,
            IComparer<TKey> comparer) =>
            current is null ? source.OrderBy(keySelector, comparer) : current.ThenBy(keySelector, comparer);

        static IComparer<uint> CompareNonZeroUint(bool descending) =>
            Comparer<uint>.Create((l, r) => WorkshopSubscriptions.CompareUintMetric(l, r, descending));

        static IComparer<long> ComparePositiveLong(bool descending) =>
            Comparer<long>.Create((l, r) =>
            {
                if (l == r) return 0;
                if (l <= 0) return 1;
                if (r <= 0) return -1;
                return descending ? r.CompareTo(l) : l.CompareTo(r);
            });

        static IComparer<ulong> CompareNonZeroUlong(bool descending) =>
            Comparer<ulong>.Create((l, r) =>
            {
                if (l == r) return 0;
                if (l == 0) return 1;
                if (r == 0) return -1;
                return descending ? r.CompareTo(l) : l.CompareTo(r);
            });

        static IComparer<(ulong Primary, ulong Secondary)> CompareNonZeroUlongPair(bool descending) =>
            Comparer<(ulong Primary, ulong Secondary)>.Create((l, r) =>
            {
                bool lZero = l.Primary == 0 && l.Secondary == 0;
                bool rZero = r.Primary == 0 && r.Secondary == 0;
                if (lZero && rZero) return 0;
                if (lZero) return 1;
                if (rZero) return -1;
                int cmp = descending ? r.Primary.CompareTo(l.Primary) : l.Primary.CompareTo(r.Primary);
                return cmp != 0 ? cmp : (descending ? r.Secondary.CompareTo(l.Secondary) : l.Secondary.CompareTo(r.Secondary));
            });

        static IComparer<(double Score, uint Votes)> CompareNonZeroScorePair(bool descending) =>
            Comparer<(double Score, uint Votes)>.Create((l, r) =>
            {
                bool lZero = l.Score <= 0 && l.Votes == 0;
                bool rZero = r.Score <= 0 && r.Votes == 0;
                if (lZero && rZero) return 0;
                if (lZero) return 1;
                if (rZero) return -1;
                int cmp = descending ? r.Score.CompareTo(l.Score) : l.Score.CompareTo(r.Score);
                return cmp != 0 ? cmp : (descending ? r.Votes.CompareTo(l.Votes) : l.Votes.CompareTo(r.Votes));
            });
    }

    internal Dictionary<string, List<string>> BuildWallpaperReferenceLookup()
    {
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        void AddRef(string? key, string label)
        {
            if (string.IsNullOrWhiteSpace(key)) return;
            if (!map.TryGetValue(key, out var list)) map[key] = list = [];
            if (!list.Contains(label, StringComparer.Ordinal)) list.Add(label);
        }

        try
        {
            var sets = GetWallpaperSetsStore();
            foreach (var folder in sets.ManualFolders)
            {
                string label = UiText.Format($"壁纸集「{folder.Name}」");
                foreach (var item in folder.Wallpapers)
                    AddRef(item.Key, label);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            System.Diagnostics.Debug.WriteLine($"Failed loading wallpaper sets for reference lookup: {ex.Message}");
        }

        foreach (var (playlistName, items) in _playlistContents)
        {
            string label = UiText.Format($"播放列表「{playlistName}」");
            foreach (var wp in items)
            {
                if (ClassificationFolderCover.IdentityOf(wp) is { } id)
                    AddRef(id, label);
                if (!string.IsNullOrWhiteSpace(wp.ProjectJsonPath))
                    AddRef(wp.ProjectJsonPath, label);
            }
        }
        return map;
    }

    internal static string[] ReferencesForWallpaper(WallpaperInfo wallpaper, IReadOnlyDictionary<string, List<string>> lookup)
    {
        var hits = new List<string>();
        if (ClassificationFolderCover.IdentityOf(wallpaper) is { } id && lookup.TryGetValue(id, out var byId))
            hits.AddRange(byId);
        if (!string.IsNullOrWhiteSpace(wallpaper.ProjectJsonPath) && lookup.TryGetValue(wallpaper.ProjectJsonPath, out var byPath))
            hits.AddRange(byPath);
        return hits.Distinct(StringComparer.Ordinal).ToArray();
    }

    internal IEnumerable<WallpaperInfo> SearchWallpaperSetLibrary(IEnumerable<WallpaperInfo> source, string query)
    {
        query = query.Trim();
        if (query.Length == 0) return source;
        string normalized = TextKey.Normalize(query);
        return source.Where(wallpaper =>
            (wallpaper.Title?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
            (wallpaper.CustomDisplayName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
            (normalized.Length > 0 && wallpaper.ProjectJsonPath is { } path
                && _classificationIndex?.Matches(path, [], normalized) == true));
    }

    internal WallpaperInfo[] WallpaperSetSourceMembers(IReadOnlyList<WallpaperInfo> scope, FacetKey key)
    {
        var keys = new HashSet<FacetKey> { key };
        return scope.Where(wallpaper => IsInClassificationFolder(wallpaper, key.Kind, keys)).ToArray();
    }

    internal async Task<WallpaperSetImport> BuildWallpaperSetImportAsync(string name, FacetKey[] path, FacetKind[] levels,
        WallpaperInfo[] source)
    {
        await _classificationUpdate.WaitAsync();
        try { return await Task.Run(() => BuildWallpaperSetImport(name, path, levels, source)); }
        finally { _classificationUpdate.Release(); }
    }

    private WallpaperSetImport BuildWallpaperSetImport(string name, FacetKey[] path, FacetKind[] levels,
        WallpaperInfo[] source)
    {
        // A wallpaper can belong to multiple branches. Bound the size of the resulting snapshot.
        const int maxEntries = 100_000;
        int entries = 0;
        return Build(name, path, source, 0);

        WallpaperSetImport Build(string folderName, FacetKey[] folderPath, WallpaperInfo[] scope, int depth)
        {
            if (++entries > maxEntries) throw TooManyEntries();
            var children = new List<WallpaperSetImport>();
            var placed = new HashSet<WallpaperInfo>();
            if (depth < levels.Length)
            {
                foreach (var option in ClassificationFolderOptions(levels[depth], "", scope, folderPath))
                {
                    var members = WallpaperSetSourceMembers(scope, option.Key);
                    if (members.Length == 0) continue;
                    children.Add(Build(option.Name, [.. folderPath, option.Key], members, depth + 1));
                    placed.UnionWith(members);
                }
            }

            var direct = scope.Where(wallpaper => !placed.Contains(wallpaper)).Select(ToWallpaperSetItem)
                .DistinctBy(item => item.Key, StringComparer.OrdinalIgnoreCase).ToArray();
            entries += direct.Length;
            if (entries > maxEntries) throw TooManyEntries();
            return new(folderName, direct, children.ToArray());
        }

        static InvalidDataException TooManyEntries() => new(UiText.Get("生成的文件夹和壁纸条目过多。减少导入层级后重试。"));
    }
}
