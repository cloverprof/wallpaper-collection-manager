using System.IO;
using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ViewModels;

public partial class MainViewModel
{
    private readonly ClassificationStore _classificationStore = new(LocalDataPaths.ProfileDirectory,
        Path.Combine(AppContext.BaseDirectory, "Assets", "ClassificationRules.json"), LocalDataPaths.ClassificationRecoveryDirectory);
    private readonly SemaphoreSlim _classificationUpdate = new(1);
    private ClassificationRules _personalRules = new(ClassificationRules.CurrentVersion, [], [], null);
    private ClassificationRules _communityRules = new(ClassificationRules.CurrentVersion, [], [], null);
    private CommunityLocalState _communityState = new();
    private string _communitySha256 = "";
    private bool _hasDownloadedCommunityPack;
    private ClassificationRules _classificationRules = new(ClassificationRules.CurrentVersion, [], [], null);
    private string? _classificationRevision;
    private bool _personalRulesLoaded;
    private ClassificationIndex? _classificationIndex;
    private readonly VisualStyleIndex _visualStyleIndex = new(LocalDataPaths.ProfileDirectory, deferLoad: true);
    private readonly VisualObjectIndex _visualObjectIndex = new(LocalDataPaths.ProfileDirectory, deferLoad: true);
    private readonly PinnedItemsStore _pinnedItems = new(LocalDataPaths.ProfileDirectory);
    internal ClassificationIndex? CurrentClassificationIndex => _classificationIndex;
    internal bool HasVisualStyleIndex => _visualStyleIndex.Count > 0;
    internal IReadOnlyDictionary<string, VisualStyleEntry> VisualStyleSnapshot() => _visualStyleIndex.Snapshot();
    private ClassificationHistory _history = new();
    private IReadOnlyList<FacetKey> _classificationFilters = [];
    private Dictionary<string, List<string>> _enginePreferences = new(StringComparer.Ordinal);
    private WorkshopCache _workshopCache = new();
    private IReadOnlyDictionary<ulong, uint> _subscriptionTimes = new Dictionary<ulong, uint>();
    private IReadOnlyDictionary<ulong, WorkshopSubscribedStats> _workshopStats = new Dictionary<ulong, WorkshopSubscribedStats>();
    private bool _workshopStatsCacheLoaded;
    private int _randomSortSeed = Random.Shared.Next(1, int.MaxValue);
    private IReadOnlyDictionary<string, long> _diskSizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
    private ClassificationDirectorySettings _directorySettings = new([], [], []);
    private Dictionary<string, WallpaperTagOverrides> _wallpaperTagOverrides = new(StringComparer.OrdinalIgnoreCase);
    private bool _tagOverridesReadable = true;
    private bool _missingCharacterOnly;
    private bool _unclassifiedOnly;
    private bool _themeCachedOnly;
    private const string ManualGroupPrefix = "手动分组：";
    private const string LocalFavoriteLabel = AppIdentity.Name + " 收藏";

    public string? ClassificationNotice { get; private set; }
    public int LibraryCount => _wallpapers.Count;
    public string PersonalClassificationRulesJson => _personalRules.ToJson();
    internal ClassificationRules CurrentClassificationRules => _classificationRules;
    internal IReadOnlyList<HiddenClassificationFolder> HiddenClassificationFolders => _directorySettings.HiddenFolders;
    internal IReadOnlyDictionary<int, FacetKind> ClassificationFolderGroupings => _directorySettings.Groupings;
    internal bool ShowTopicWorksInWorkView => _directorySettings.ShowTopicWorksInWorkView;

    internal void SetShowTopicWorksInWorkView(bool show)
    {
        if (_directorySettings.ShowTopicWorksInWorkView == show) return;
        SaveDirectorySettings(_directorySettings with { ShowTopicWorksInWorkView = show });
    }
    private GallerySortRule[]? _activeViewSortOverride;
    internal IReadOnlyList<GallerySortRule> GallerySortRules => _activeViewSortOverride ?? _directorySettings.SortRules;
    internal bool HasActiveViewSortOverride => _activeViewSortOverride is not null;
    internal bool NeedsWorkshopSortStats => GallerySortRules.Any(rule => rule.Field is
        GallerySortField.SubscriptionTime or GallerySortField.CreationTime or GallerySortField.UpdateTime
        or GallerySortField.WorkshopSubscribers or GallerySortField.WorkshopFavorites
        or GallerySortField.WorkshopScore or GallerySortField.ApprovedTrophy);
    internal bool SortsByDiskSize => GallerySortRules.Any(rule => rule.Field == GallerySortField.DiskSize);
    internal bool HasUnmeasuredDiskSizes => SortsByDiskSize
        && _wallpapers.Any(wallpaper => wallpaper.ProjectJsonPath is { Length: > 0 } path && !_diskSizes.ContainsKey(path));
    internal IReadOnlyList<SavedGalleryView> SavedGalleryViews => _directorySettings.SavedViews;
    internal SceneryShortcut? GeneralSceneryShortcut => _directorySettings.SceneryShortcut;
    internal IReadOnlyDictionary<string, WallpaperTagOverrides> ManualOverridesSnapshot() =>
        new Dictionary<string, WallpaperTagOverrides>(_wallpaperTagOverrides, StringComparer.OrdinalIgnoreCase);

    internal IReadOnlyDictionary<string, long> DiskSizesSnapshot() =>
        new Dictionary<string, long>(_diskSizes, StringComparer.OrdinalIgnoreCase);

    internal async Task ReloadProfileAfterCleanupAsync()
    {
        try
        {
            _wallpaperTagOverrides = await Task.Run(_classificationStore.ReadTagOverrides);
            _tagOverridesReadable = true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Debug.WriteLine($"Reload manual overrides failed: {ex.Message}");
        }
        LoadPlaylists();
        LoadPlaylistContents();
        ReattachPlaylistWallpapers();
        LoadGroups();
        LoadCategories();
        _themeOverrideStore.Reload();
        _visualStyleIndex.Reload();
        _visualObjectIndex.Reload();
        FilterWallpapers(forceNotify: true);
    }

    internal WallpaperDisplayPrefixSettings DisplayPrefixSettings => _directorySettings.DisplayPrefixes;

    internal void SaveDisplayPrefixSettings(WallpaperDisplayPrefixSettings settings)
    {
        var normalized = WallpaperDisplayPrefixSettings.Normalize(settings);
        SaveDirectorySettings(_directorySettings with { DisplayPrefixes = normalized });
    }

    internal string FormatGalleryWallpaperTitle(WallpaperInfo wallpaper, WallpaperDisplayContext context,
        IReadOnlyList<FacetKey> folderFilters, IReadOnlySet<FacetKey>? uniformScopeTags = null,
        IReadOnlyList<string>? folderNames = null) =>
        _directorySettings.DisplayPrefixes.FormatDisplayTitle(
            wallpaper, ClassificationTags(wallpaper), context, folderFilters, uniformScopeTags, folderNames);

    internal HashSet<FacetKey> UniformClassificationTags(IReadOnlyList<WallpaperInfo> scope)
    {
        if (!_directorySettings.DisplayPrefixes.SkipUniformScopeTags || scope.Count < 2 || _classificationIndex is null)
            return [];

        HashSet<FacetKey>? common = null;
        int counted = 0;
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var wallpaper in scope)
        {
            if (wallpaper.ProjectJsonPath is not { Length: > 0 } path || !seenPaths.Add(path))
                continue;
            counted++;
            var keys = _classificationIndex.GetTags(path)
                .Where(tag => tag.Key.Id.Length > 0)
                .Select(tag => tag.Key);
            if (common is null)
                common = keys.ToHashSet();
            else
                common.IntersectWith(keys);
            if (common.Count == 0)
                return [];
        }
        return counted >= 2 && common is not null ? common : [];
    }

    internal void SaveGeneralSceneryShortcut(SceneryShortcut? shortcut)
    {
        if (shortcut is not null && SceneryShortcut.Normalize(shortcut) is null)
            throw new InvalidOperationException(UiText.Get("请选择可在应用中使用的快捷键。"));
        if (shortcut != GeneralSceneryShortcut)
            SaveDirectorySettings(_directorySettings with { SceneryShortcut = shortcut });
    }

    internal bool MissingCharacterOnly
    {
        get => _missingCharacterOnly;
        set
        {
            if (_missingCharacterOnly == value) return;
            _missingCharacterOnly = value;
            FilterWallpapers();
        }
    }

    internal bool UnclassifiedOnly
    {
        get => _unclassifiedOnly;
        set
        {
            if (_unclassifiedOnly == value) return;
            _unclassifiedOnly = value;
            FilterWallpapers();
        }
    }

    internal bool ThemeCachedOnly
    {
        get => _themeCachedOnly;
        set
        {
            if (_themeCachedOnly == value) return;
            _themeCachedOnly = value;
            FilterWallpapers();
        }
    }

    internal void SetActiveViewSortOverride(GallerySortRule[]? rules, bool rerollRandom = true)
    {
        _activeViewSortOverride = rules is null ? null : GallerySortRule.Normalize(rules);
        if (rerollRandom && SmartSetQuery.HasRandomSort(_activeViewSortOverride))
            RerollRandomSortSeed();
    }

    internal void SaveGallerySortRules(GallerySortRule[] rules)
    {
        _activeViewSortOverride = null;
        if (!_directorySettings.SortRules.SequenceEqual(rules))
            SaveDirectorySettings(_directorySettings with { SortRules = rules });
    }

    internal void SetWorkshopStats(IReadOnlyDictionary<ulong, WorkshopSubscribedStats> stats)
    {
        if (stats.Count == 0) return;
        _workshopStats = stats;
        _subscriptionTimes = stats
            .Where(pair => pair.Value.SubscribedUnix != 0)
            .ToDictionary(pair => pair.Key, pair => pair.Value.SubscribedUnix);
        WorkshopSubscriptions.SaveStatsCache(LocalDataPaths.ProfileDirectory, stats);
    }

    internal void RerollRandomSortSeed() => _randomSortSeed = SmartSetRandomSeed.Next(_randomSortSeed);

    internal int RandomRankOf(string? key)
    {
        unchecked
        {
            uint hash = (uint)_randomSortSeed ^ 2166136261u;
            foreach (char ch in (key ?? "").ToLowerInvariant())
            {
                hash ^= ch;
                hash *= 16777619u;
            }
            return (int)(hash & 0x7FFFFFFFu);
        }
    }

    internal uint SubscriptionTimeOf(WallpaperInfo wallpaper) =>
        WorkshopSubscriptions.ResolveSubscriptionTime(wallpaper, _workshopStats, _subscriptionTimes);

    internal uint CreationTimeOf(WallpaperInfo wallpaper) =>
        WorkshopSubscriptions.ResolveCreationTime(wallpaper, _workshopStats);

    internal uint UpdateTimeOf(WallpaperInfo wallpaper) =>
        WorkshopSubscriptions.ResolveUpdateTime(wallpaper, _workshopStats);

    internal ulong WorkshopSubscribersOf(WallpaperInfo wallpaper) =>
        WorkshopSubscriptions.IdOf(wallpaper) is var id && id != 0 && _workshopStats.TryGetValue(id, out var st)
            ? st.Subscribers : 0;

    internal ulong WorkshopLifetimeSubscribersOf(WallpaperInfo wallpaper) =>
        WorkshopSubscriptions.IdOf(wallpaper) is var id && id != 0 && _workshopStats.TryGetValue(id, out var st)
            ? st.LifetimeSubscribers : 0;

    internal ulong WorkshopFavoritesOf(WallpaperInfo wallpaper) =>
        WorkshopSubscriptions.IdOf(wallpaper) is var id && id != 0 && _workshopStats.TryGetValue(id, out var st)
            ? st.Favorites : 0;

    internal double WorkshopScoreOf(WallpaperInfo wallpaper) =>
        WorkshopSubscriptions.IdOf(wallpaper) is var id && id != 0 && _workshopStats.TryGetValue(id, out var st)
            ? st.EffectiveScore : 0.0;

    internal int WorkshopApprovalPercentOf(WallpaperInfo wallpaper) =>
        WorkshopSubscriptions.IdOf(wallpaper) is var id && id != 0 && _workshopStats.TryGetValue(id, out var st)
            ? st.ApprovalPercent : 0;

    internal uint WorkshopVotesUpOf(WallpaperInfo wallpaper) =>
        WorkshopSubscriptions.IdOf(wallpaper) is var id && id != 0 && _workshopStats.TryGetValue(id, out var st)
            ? st.VotesUp : 0;

    internal bool IsApprovedOf(WallpaperInfo wallpaper)
    {
        if (wallpaper.IsApproved) return true;
        ulong id = WorkshopSubscriptions.IdOf(wallpaper);
        if (id != 0 && _workshopStats.TryGetValue(id, out var st) && st.AcceptedForUse) return true;
        return wallpaper.WorkshopTags.Any(t => string.Equals(t, "Approved", StringComparison.OrdinalIgnoreCase));
    }

    private WallpaperSortMetrics SortMetricsOf(WallpaperInfo wallpaper) => new(
        SubscriptionTimeOf(wallpaper),
        DiskSizeOf(wallpaper),
        CreationTimeOf(wallpaper),
        UpdateTimeOf(wallpaper),
        WorkshopSubscribersOf(wallpaper),
        WorkshopFavoritesOf(wallpaper),
        WorkshopScoreOf(wallpaper),
        IsApprovedOf(wallpaper));

    private GallerySortField? ActiveBadgeSortField()
    {
        foreach (var rule in GallerySortRules)
        {
            if (rule.Field is GallerySortField.DiskSize
                or GallerySortField.WorkshopSubscribers
                or GallerySortField.WorkshopFavorites
                or GallerySortField.WorkshopScore
                or GallerySortField.ApprovedTrophy
                or GallerySortField.CreationTime
                or GallerySortField.UpdateTime
                or GallerySortField.SubscriptionTime)
                return rule.Field;
        }
        return null;
    }

    private static string FormatCompactMetricCount(ulong value)
    {
        if (UiText.IsEnglish)
        {
            if (value >= 1_000_000) return $"{value / 1_000_000.0:0.#}M";
            if (value >= 1_000) return $"{value / 1_000.0:0.#}K";
            return value.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
        }
        if (value >= 10_000) return $"{value / 10_000.0:0.#}万";
        return value.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string? FormatShortDate(uint unixSeconds, bool includeDay) =>
        WorkshopSubscriptions.FormatShortDate(unixSeconds, includeDay);

    internal long DiskSizeOf(WallpaperInfo wallpaper) =>
        wallpaper.ProjectJsonPath is { Length: > 0 } path
            ? (_diskSizes.TryGetValue(path, out var bytes) ? bytes : wallpaper.CachedDiskBytes)
            : wallpaper.CachedDiskBytes;

    internal long TotalDiskSizeOf(IEnumerable<WallpaperInfo> wallpapers)
    {
        long total = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var wallpaper in wallpapers)
        {
            if (wallpaper.ProjectJsonPath is { Length: > 0 } path && !seen.Add(path)) continue;
            long bytes = DiskSizeOf(wallpaper);
            if (bytes > 0) total += bytes;
        }
        return total;
    }

    private void SeedDiskSizesFromScan(IEnumerable<WallpaperInfo> wallpapers)
    {
        var map = new Dictionary<string, long>(_diskSizes, StringComparer.OrdinalIgnoreCase);
        foreach (var wallpaper in wallpapers)
        {
            if (wallpaper.ProjectJsonPath is { Length: > 0 } path && wallpaper.CachedDiskBytes > 0)
                map[path] = wallpaper.CachedDiskBytes;
        }
        _diskSizes = map;
    }

    internal bool IsSortedByDiskSize => ActiveBadgeSortField() == GallerySortField.DiskSize;

    internal string? FormatWallpaperDiskSizeLabel(WallpaperInfo wallpaper) =>
        DiskSizeOf(wallpaper) is > 0 and var bytes ? MetricFormat.Size(bytes).FullText : null;

    internal string? FormatFolderDiskSizeLabel(FacetOption folder)
    {
        if (folder.TotalBytes <= 0) return null;
        string formatted = MetricFormat.Size(folder.TotalBytes).FullText;
        return folder.KnownSizeCount > 0 && folder.KnownSizeCount < folder.Count ? $"≥{formatted}" : formatted;
    }

    internal string? FormatWallpaperSizeBadge(WallpaperInfo wallpaper)
    {
        var active = ActiveBadgeSortField();
        switch (active)
        {
            case GallerySortField.DiskSize:
                // Disk size is always shown on the left side via DiskSizeLabel; suppress duplicate sort badge.
                return null;
            case GallerySortField.WorkshopSubscribers:
            {
                ulong subs = WorkshopSubscribersOf(wallpaper);
                if (subs == 0) return null;
                return MetricFormat.Subs(subs).FullText;
            }
            case GallerySortField.WorkshopFavorites:
            {
                ulong favs = WorkshopFavoritesOf(wallpaper);
                if (favs == 0) return null;
                string num = MetricFormat.SubsNumber(favs, hasCount: true);
                return UiText.Format($"{num} 藏");
            }
            case GallerySortField.WorkshopScore:
            case GallerySortField.ApprovedTrophy:
                // Opus §1: No WE star/approval on owned library cards.
                return null;
            case GallerySortField.CreationTime:
                return FormatShortDate(CreationTimeOf(wallpaper), includeDay: false);
            case GallerySortField.UpdateTime:
                return FormatShortDate(UpdateTimeOf(wallpaper), includeDay: false);
            case GallerySortField.SubscriptionTime:
                return FormatShortDate(SubscriptionTimeOf(wallpaper), includeDay: true);
            default:
                return null;
        }
    }

    internal string? FormatFolderSortBadge(FacetOption folder)
    {
        var active = ActiveBadgeSortField();
        switch (active)
        {
            case GallerySortField.DiskSize:
                // Folder total size is always shown via FormatFolderDiskSizeLabel; avoid duplicating it.
                return null;
            case GallerySortField.WorkshopSubscribers:
            {
                if (folder.MaxSubscribers == 0) return null;
                string num = FormatCompactMetricCount(folder.MaxSubscribers);
                return UiText.Format($"最高 {num}");
            }
            case GallerySortField.WorkshopFavorites:
            {
                if (folder.MaxFavorites == 0) return null;
                string num = FormatCompactMetricCount(folder.MaxFavorites);
                return UiText.Format($"最高 {num}");
            }
            case GallerySortField.WorkshopScore:
            {
                if (folder.BestScore <= 0) return null;
                int pct = Math.Clamp((int)Math.Round(folder.BestScore * 100.0), 0, 100);
                return UiText.Format($"最高 {pct}%");
            }
            case GallerySortField.ApprovedTrophy:
            {
                if (folder.ApprovedCount <= 0) return null;
                int cnt = folder.ApprovedCount;
                return UiText.Format($"🏆 {cnt:N0}");
            }
            case GallerySortField.CreationTime:
                return FormatShortDate(folder.LatestCreationTime, includeDay: false);
            case GallerySortField.UpdateTime:
                return FormatShortDate(folder.LatestUpdateTime, includeDay: false);
            case GallerySortField.SubscriptionTime:
                return FormatShortDate(folder.LatestSubscriptionTime, includeDay: false);
            default:
                return null;
        }
    }

    internal async Task<bool> RefreshDiskSizesAsync()
    {
        var snapshot = _wallpapers.ToArray();
        var current = _diskSizes;
        if (snapshot.All(wallpaper => wallpaper.ProjectJsonPath is not { Length: > 0 } path || current.ContainsKey(path)))
            return false;
        _diskSizes = await Task.Run(() => WallpaperDiskSize.MeasureMissing(snapshot, current));
        return true;
    }

    private Task InitializeClassificationAsync(IEnumerable<string> libraryPaths) =>
        WithClassificationUpdateAsync(async () =>
    {
        var libPathsSnapshot = libraryPaths as string[] ?? libraryPaths.ToArray();

        // Execute all 7 independent startup disk reads in parallel off the UI thread (eliminates 7 UI hops).
        var communityTask = Task.Run<(LoadedCommunityLayer? Layer, string? Error)>(() =>
        {
            try
            {
                var c = _classificationStore.ReadCommunityLayer();
                return (c, c.Notice);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            {
                return (null, UiText.Get("无法加载社区分类库，已仅使用本地规则。"));
            }
        });
        var rulesTask = Task.Run<(LoadedClassificationRules? Loaded, string? Error)>(() =>
        {
            try
            {
                var l = _classificationStore.ReadRules();
                return (l, l.IsLocal ? l.Notice : null);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            {
                return (null, UiText.Get("无法加载关键词规则。仍可以按作者、类型和原有标签筛选。"));
            }
        });
        var cacheTask = Task.Run(_classificationStore.ReadWorkshopCache);
        var dirSettingsTask = Task.Run(_classificationStore.ReadDirectorySettings);
        var pinnedTask = Task.Run(_pinnedItems.Load);
        var overridesTask = Task.Run<(Dictionary<string, WallpaperTagOverrides>? Overrides, bool Readable, string? Error)>(() =>
        {
            try
            {
                return (_classificationStore.ReadTagOverrides(), true, null);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            {
                return (null, false, UiText.Get("手动标签无法读取。请检查配置目录下的 classification.manual.json。"));
            }
        });
        var enginePrefsTask = Task.Run(() => EnginePreferences.Read(libPathsSnapshot));

        await Task.WhenAll(communityTask, rulesTask, cacheTask, dirSettingsTask, pinnedTask, overridesTask, enginePrefsTask);

        var (community, communityNotice) = await communityTask;
        var (loaded, rulesNotice) = await rulesTask;
        var cache = await cacheTask;
        _directorySettings = await dirSettingsTask;
        var (overrides, overridesReadable, overridesNotice) = await overridesTask;
        if (overrides is not null) _wallpaperTagOverrides = overrides;
        _tagOverridesReadable = overridesReadable;
        _enginePreferences = await enginePrefsTask;

        string? notice = overridesNotice ?? rulesNotice ?? communityNotice;
        _communityRules = community?.Rules ?? new ClassificationRules(ClassificationRules.CurrentVersion, [], [], null);
        _communityState = community?.State ?? new CommunityLocalState();
        _communitySha256 = community?.Sha256 ?? "";
        _hasDownloadedCommunityPack = community?.HasDownloadedPack == true;
        _personalRules = loaded?.IsLocal == true
            ? loaded.Rules
            : new ClassificationRules(ClassificationRules.CurrentVersion, [], [], null);
        var effectiveRules = CommunityClassification.Combine(_communityRules, _personalRules, _communityState);
        await RebuildClassificationAsync(effectiveRules, cache);
        _classificationRevision = loaded?.Revision;
        _personalRulesLoaded = loaded?.IsLocal == true;
        ClassificationNotice = notice;
    });

    internal async Task<bool> RefreshClassificationRulesAsync()
    {
        if (IsLoading || _classificationIndex is null || !await _classificationUpdate.WaitAsync(0))
            return false;

        try
        {
            var loaded = await Task.Run(_classificationStore.ReadRules);
            var community = await Task.Run(_classificationStore.ReadCommunityLayer);
            bool personalChanged = loaded.Revision != _classificationRevision;
            bool communityChanged = community.Sha256 != _communitySha256
                || community.State.Enabled != _communityState.Enabled
                || community.HasDownloadedPack != _hasDownloadedCommunityPack;
            // The running instance may hold a newer revision than the recovery file.
            if (personalChanged && _personalRulesLoaded && loaded.Notice is not null) personalChanged = false;

            string? loadedNotice = loaded.IsLocal ? loaded.Notice : community.Notice;
            var notice = _tagOverridesReadable ? loadedNotice : ClassificationNotice;
            if (!personalChanged && !communityChanged && notice == ClassificationNotice) return false;
            if (personalChanged || communityChanged)
            {
                if (personalChanged)
                {
                    _personalRules = loaded.IsLocal
                        ? loaded.Rules
                        : new ClassificationRules(ClassificationRules.CurrentVersion, [], [], null);
                    _classificationRevision = loaded.Revision;
                    _personalRulesLoaded = loaded.IsLocal;
                }
                if (communityChanged)
                {
                    _communityRules = community.Rules;
                    _communityState = community.State;
                    _communitySha256 = community.Sha256;
                    _hasDownloadedCommunityPack = community.HasDownloadedPack;
                }
                var effective = CommunityClassification.Combine(_communityRules, _personalRules, _communityState);
                await RebuildClassificationAsync(effective, _workshopCache);
            }
            ClassificationNotice = notice;
            if (personalChanged || communityChanged) FilterWallpapers();
            return true;
        }
        finally { _classificationUpdate.Release(); }
    }

    private async Task WithClassificationUpdateAsync(Func<Task> update)
    {
        await _classificationUpdate.WaitAsync();
        try { await update(); }
        finally { _classificationUpdate.Release(); }
    }

    private async Task RebuildClassificationAsync(ClassificationRules effectiveRules, WorkshopCache cache, ClassificationRules? savePersonalRules = null,
        bool resetHistoryMatches = false)
    {
        var wallpapers = _wallpapers.Where(wallpaper => wallpaper.ProjectJsonPath is not null).ToArray();
        var snapshot = wallpapers.Select(wallpaper => IndexInput(wallpaper, cache)).ToArray();
        var visualSnapshot = _visualStyleIndex.Count > 0 ? _visualStyleIndex.Snapshot() : null;
        var visualObjectSnapshot = _visualObjectIndex.Count > 0 ? _visualObjectIndex.Snapshot() : null;
        var communityObjects = _communityState.Enabled ? CommunityObjectPack.Shared : null;
        var index = await Task.Run(() => new ClassificationIndex(snapshot, effectiveRules, visualSnapshot, visualObjectSnapshot, communityObjects));
        if (savePersonalRules is not null)
        {
            _classificationRevision = await Task.Run(() => _classificationStore.SaveRules(savePersonalRules));
            _personalRules = savePersonalRules;
            _personalRulesLoaded = true;
        }
        for (int i = 0; i < wallpapers.Length; i++)
        {
            wallpapers[i].WorkshopRating = WallpaperContentRatings.FromTags(snapshot[i].WorkshopTags);
            index.UpdateRatingTag(snapshot[i].Key, wallpapers[i].EffectiveArchiveRating, WallpaperContentRatings.FormatOriginNote(wallpapers[i]));
        }
        _history = await Task.Run(() => ClassificationHistory.Refresh(LocalDataPaths.ProfileDirectory,
            _personalRules, effectiveRules, index, wallpapers, resetHistoryMatches));
        for (int i = 0; i < wallpapers.Length; i++)
        {
            if (ClassificationFolderCover.IdentityOf(wallpapers[i]) is { } identity
                && _wallpaperTagOverrides.TryGetValue(identity, out var edits))
                index.ApplyTagOverrides(snapshot[i].Key, edits);
        }
        _classificationRules = effectiveRules;
        _workshopCache = cache;
        _classificationIndex = index;
        RefreshClassificationReviews();
    }

    private static ClassificationInput IndexInput(WallpaperInfo wallpaper, WorkshopCache cache)
    {
        var metadata = wallpaper.WorkshopId is { } id ? cache.Items.GetValueOrDefault(id) : null;
        string? name = metadata?.AuthorId is { } authorId ? cache.Names.GetValueOrDefault(authorId) : null;
        var tags = wallpaper.WorkshopTags.Concat(metadata?.Tags ?? [])
            .Where(tag => !string.IsNullOrWhiteSpace(tag)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return new ClassificationInput(wallpaper.ProjectJsonPath!, wallpaper.WorkshopId, wallpaper.Title ?? "",
            wallpaper.Alias, wallpaper.WallpaperType, tags, [], metadata?.AuthorId,
            string.IsNullOrWhiteSpace(name) ? wallpaper.ProjectAuthor : name,
            wallpaper.EffectiveArchiveRating,
            WallpaperContentRatings.FormatOriginNote(wallpaper));
    }

    public void SetClassificationFilters(IReadOnlyList<FacetKey> filters)
    {
        _classificationFilters = filters.ToArray();
        FilterWallpapers();
    }

    private List<WallpaperInfo> FilterWallpapersSinglePass()
    {
        bool generalScenery = GeneralSceneryOnly;
        return FilterWallpapersCore(
            _wallpapers,
            useFolderFilters: !generalScenery,
            applyCategoryAndRating: true,
            generalSceneryOnly: generalScenery);
    }

    private List<WallpaperInfo> FilterByClassification(List<WallpaperInfo> wallpapers, bool useFolderFilters = true) =>
        FilterWallpapersCore(wallpapers, useFolderFilters, applyCategoryAndRating: false, generalSceneryOnly: false);

    private List<WallpaperInfo> FilterWallpapersCore(
        List<WallpaperInfo> source,
        bool useFolderFilters,
        bool applyCategoryAndRating,
        bool generalSceneryOnly,
        SmartSetQuery? smartQuery = null,
        bool intersectCurrentAgeRatings = false)
    {
        bool isSmart = smartQuery is not null;
        bool favOnly = !isSmart && applyCategoryAndRating && !generalSceneryOnly && SelectedCategory == "Favorites";
        string? categoryFilter = !isSmart && applyCategoryAndRating && !generalSceneryOnly && !favOnly && SelectedCategory != "All" ? SelectedCategory : null;
        var workshopFavorites = isSmart
            ? (smartQuery!.WorkshopFavoriteFilter ? (smartQuery.WorkshopFavoriteIds ?? []).ToHashSet() : null)
            : (applyCategoryAndRating && !generalSceneryOnly ? WorkshopFavoriteFilter : null);
        var effectiveRatings = isSmart
            ? (intersectCurrentAgeRatings ? (smartQuery!.AgeRatings & AgeRatings) : smartQuery!.AgeRatings)
            : AgeRatings;
        bool filterRating = isSmart
            ? effectiveRatings != WallpaperRatingFilter.All
            : (applyCategoryAndRating && !generalSceneryOnly && effectiveRatings != WallpaperRatingFilter.All);

        var query = WallpaperSearchQuery.Parse(isSmart ? smartQuery!.ToSearchQuery() : SearchText, _classificationRules);
        var filters = isSmart
            ? (smartQuery!.ClassificationOpen ? smartQuery.Folders.Select(f => f.Key).ToArray() : [])
            : (useFolderFilters ? _classificationFilters : []);
        bool missingCharacter = isSmart ? smartQuery!.MissingCharacterOnly : (useFolderFilters && MissingCharacterOnly);
        bool unclassifiedOnly = isSmart ? smartQuery!.UnclassifiedOnly : (useFolderFilters && UnclassifiedOnly);
        bool themeCachedOnly = isSmart ? smartQuery!.ThemeCachedOnly : (useFolderFilters && ThemeCachedOnly);
        bool hasClassificationOrSearch = !query.IsEmpty || filters.Count > 0 || missingCharacter || unclassifiedOnly || themeCachedOnly;

        if (!generalSceneryOnly && !favOnly && categoryFilter is null && workshopFavorites is null && !filterRating && !hasClassificationOrSearch)
            return source;

        FacetKey[] indexedFilters = [];
        FacetKey[] preferences = [];
        FacetKey? work = null;
        bool needThemeKeys = false;
        HashSet<string>? cachedKeys = null;
        HashSet<string>? overrideKeys = null;
        IReadOnlyDictionary<string, VisualStyleEntry>? visualStyles = null;
        IReadOnlyDictionary<string, VisualObjectEntry>? visualObjects = null;
        CommunityObjectPack? communityObjects = null;

        if (hasClassificationOrSearch)
        {
            if (filters.Count > 0)
            {
                indexedFilters = filters.Where(filter => filter.Kind != FacetKind.Preference).ToArray();
                preferences = filters.Where(filter => filter.Kind == FacetKind.Preference).ToArray();
                for (int i = 0; i < indexedFilters.Length; i++)
                {
                    if (indexedFilters[i].Kind == FacetKind.Work)
                    {
                        work = indexedFilters[i];
                        break;
                    }
                }
            }
            // Snapshot theme keys & visual styles at most once per filter pass (zero locks/allocations on ordinary searches).
            needThemeKeys = themeCachedOnly || query.NeedsThemeState;
            cachedKeys = needThemeKeys && _themeCacheStore.Count > 0 ? _themeCacheStore.SnapshotKeys() : null;
            overrideKeys = query.NeedsThemeState && _themeOverrideStore.Count > 0 ? _themeOverrideStore.SnapshotKeys() : null;
            visualStyles = query.UsesVisualStyle && _visualStyleIndex.Count > 0
                ? _visualStyleIndex.Snapshot()
                : null;
            visualObjects = query.UsesVisualObject && _visualObjectIndex.Count > 0
                ? _visualObjectIndex.Snapshot()
                : null;
            communityObjects = query.UsesVisualObject && _communityState.Enabled
                ? CommunityObjectPack.Shared
                : null;
        }

        var result = new List<WallpaperInfo>(source.Count);
        var index = _classificationIndex;
        bool needPreferences = !query.IsEmpty && query.UsesPreferences;
        bool needManualOverride = !query.IsEmpty && query.UsesManualOverride;
        bool needApproved = !query.IsEmpty && query.UsesApproved;
        bool needDiskSize = !query.IsEmpty && query.UsesDiskSize;
        bool needWorkshopFav = !query.IsEmpty && query.UsesWorkshopFavorite && workshopFavorites is not null;
        List<string>? prefBuffer = needPreferences ? new List<string>(4) : null;
        IReadOnlyList<string> emptyPrefs = Array.Empty<string>();

        for (int i = 0; i < source.Count; i++)
        {
            var wallpaper = source[i];
            if (generalSceneryOnly)
            {
                if (!MatchesGeneralScenery(wallpaper)) continue;
            }
            else if (applyCategoryAndRating)
            {
                if (favOnly && !wallpaper.IsFavorite) continue;
                if (categoryFilter is not null && wallpaper.Category != categoryFilter) continue;
                if (workshopFavorites is not null && !workshopFavorites.Contains(WorkshopSubscriptions.IdOf(wallpaper))) continue;
                if (filterRating && !effectiveRatings.Allows(wallpaper.EffectiveArchiveRating)) continue;
            }

            if (hasClassificationOrSearch)
            {
                bool hasCache = false;
                bool hasOverride = false;
                if (needThemeKeys && (cachedKeys is not null || overrideKeys is not null))
                {
                    string? themeKey = WallpaperThemeKey.FromWallpaper(wallpaper);
                    if (themeKey is not null)
                    {
                        hasCache = cachedKeys?.Contains(themeKey) == true;
                        hasOverride = overrideKeys?.Contains(themeKey) == true;
                    }
                }
                if (themeCachedOnly && !hasCache) continue;

                VisualStyleEntry? visualEntry = null;
                if (visualStyles is not null && VisualStyleIndex.KeyOf(wallpaper) is { } visualKey)
                    visualStyles.TryGetValue(visualKey, out visualEntry);

                if (index is not null && wallpaper.ProjectJsonPath is { } path)
                {
                    if (!index.Matches(path, indexedFilters)) continue;
                    if (missingCharacter && !index.IsMissingCharacter(path, work)) continue;
                    if (unclassifiedOnly && !IsUnconfirmedWork(wallpaper)) continue;
                    if (preferences.Length > 0 && !MatchesPreferences(wallpaper, preferences)) continue;
                    if (!query.IsEmpty)
                    {
                        IReadOnlyList<string> prefs = emptyPrefs;
                        if (needPreferences)
                        {
                            FillPreferences(wallpaper, prefBuffer!);
                            prefs = prefBuffer!;
                        }
                        bool isWeFav = needWorkshopFav && workshopFavorites!.Contains(WorkshopSubscriptions.IdOf(wallpaper));
                        var ctx = new WallpaperSearchContext(
                            wallpaper,
                            index,
                            prefs,
                            SearchPreferenceKey,
                            needManualOverride && HasWallpaperTagOverrides(wallpaper),
                            isWeFav,
                            needApproved && IsApprovedOf(wallpaper),
                            needDiskSize ? DiskSizeOf(wallpaper) : 0L,
                            hasCache,
                            hasOverride,
                            visualEntry);
                        if (!query.Matches(ctx)) continue;
                    }
                }
                else
                {
                    if (missingCharacter || indexedFilters.Length > 0 || preferences.Length > 0) continue;
                    if (!query.IsEmpty)
                    {
                        VisualObjectEntry? visualObjectEntry = null;
                        if (visualObjects is not null || communityObjects is not null)
                        {
                            string? visualObjKey = visualObjects is not null ? VisualStyleIndex.KeyOf(wallpaper) : null;
                            visualObjectEntry = CommunityObjectPack.ResolveEffective(
                                wallpaper.WorkshopId, visualObjKey, visualObjects, communityObjects, out _);
                        }
                        IReadOnlyList<string> prefs = emptyPrefs;
                        if (needPreferences)
                        {
                            FillPreferences(wallpaper, prefBuffer!);
                            prefs = prefBuffer!;
                        }
                        bool isWeFav = needWorkshopFav && workshopFavorites!.Contains(WorkshopSubscriptions.IdOf(wallpaper));
                        var ctx = new WallpaperSearchContext(
                            wallpaper,
                            null,
                            prefs,
                            SearchPreferenceKey,
                            needManualOverride && HasWallpaperTagOverrides(wallpaper),
                            isWeFav,
                            needApproved && IsApprovedOf(wallpaper),
                            needDiskSize ? DiskSizeOf(wallpaper) : 0L,
                            hasCache,
                            hasOverride,
                            visualEntry,
                            visualObjectEntry);
                        if (!query.Matches(ctx)) continue;
                    }
                }
            }

            result.Add(wallpaper);
        }

        return result;
    }

    private bool MatchesPreferences(WallpaperInfo wallpaper, IReadOnlyList<FacetKey> preferences) =>
        preferences.All(filter => Preferences(wallpaper).Any(value => PreferenceKey(value) == filter.Id));

    private WallpaperInfo[]? _wallpapersByPathSource;
    private Dictionary<string, WallpaperInfo>? _wallpapersByPathCache;

    private Dictionary<string, WallpaperInfo> GetWallpapersByPathLookup()
    {
        var snapshot = _wallpapersSnapshot;
        if (ReferenceEquals(_wallpapersByPathSource, snapshot) && _wallpapersByPathCache is not null)
            return _wallpapersByPathCache;

        var map = new Dictionary<string, WallpaperInfo>(snapshot.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < snapshot.Length; i++)
        {
            var wp = snapshot[i];
            if (!string.IsNullOrEmpty(wp.ProjectJsonPath))
                map[wp.ProjectJsonPath] = wp;
        }
        _wallpapersByPathSource = snapshot;
        _wallpapersByPathCache = map;
        return map;
    }

    internal IReadOnlyList<FacetOption> ClassificationFolderOptions(FacetKind kind, string query, IReadOnlyList<WallpaperInfo> scope,
        IReadOnlyList<FacetKey>? folderPath = null, FolderCoverRotation? rotation = null)
    {
        var filters = folderPath ?? _classificationFilters;
        Dictionary<FacetKey, string>? preferredCovers = null;
        var covers = _directorySettings.Covers;
        for (int i = 0; i < covers.Length; i++)
        {
            var cover = covers[i];
            if (cover.IsChildOf(filters))
            {
                preferredCovers ??= new Dictionary<FacetKey, string>(4);
                preferredCovers[cover.Path[^1]] = cover.WallpaperIdentity;
            }
        }
        int CoverPriority(FacetKey folder, WallpaperInfo wallpaper)
        {
            string? preferred = preferredCovers is not null && preferredCovers.TryGetValue(folder, out var identity) ? identity : null;
            int priority = ClassificationFolderCover.PriorityOf(wallpaper, preferred);
            if (preferred is null) rotation?.Include(folder, wallpaper, priority);
            return priority;
        }

        IReadOnlyList<FacetOption> options;
        if (kind == FacetKind.Preference) options = PreferenceFolderOptions(scope, query, CoverPriority, filters);
        else
        {
            var byPath = GetWallpapersByPathLookup();
            if (scope.Count > 0 && (scope[0].ProjectJsonPath is not { } firstPath || !byPath.ContainsKey(firstPath)))
            {
                byPath = new Dictionary<string, WallpaperInfo>(scope.Count, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < scope.Count; i++)
                {
                    var wp = scope[i];
                    if (!string.IsNullOrEmpty(wp.ProjectJsonPath))
                        byPath[wp.ProjectJsonPath] = wp;
                }
            }
            options = _classificationIndex?.Options(kind, scope.Select(wallpaper => wallpaper.ProjectJsonPath!),
                filters, query, limit: int.MaxValue,
                coverPriority: (folder, path) => CoverPriority(folder, byPath[path]),
                metricsFor: path => SortMetricsOf(byPath[path])) ?? [];
        }
        if (HiddenClassificationFolders.Count == 0) return options;

        var hiddenKeys = new HashSet<FacetKey>(HiddenClassificationFolders.Count);
        for (int i = 0; i < HiddenClassificationFolders.Count; i++)
            hiddenKeys.Add(HiddenClassificationFolders[i].Key);
        var visible = new List<FacetOption>(options.Count);
        for (int i = 0; i < options.Count; i++)
        {
            if (!hiddenKeys.Contains(options[i].Key))
                visible.Add(options[i]);
        }
        return visible;
    }

    private IReadOnlyList<FacetOption> PreferenceFolderOptions(IReadOnlyList<WallpaperInfo> scope, string query,
        Func<FacetKey, WallpaperInfo, int> coverPriority, IReadOnlyList<FacetKey> filters)
    {
        var normalizedQuery = TextKey.Normalize(query);
        return scope.SelectMany(wallpaper => Preferences(wallpaper).DistinctBy(PreferenceKey)
                .Select(preference => (Name: preference, Wallpaper: wallpaper)))
            .GroupBy(entry => PreferenceKey(entry.Name), StringComparer.Ordinal)
            .Where(group => (group.Key.Contains(normalizedQuery, StringComparison.Ordinal)
                || TextKey.Normalize(group.First().Name).Contains(normalizedQuery, StringComparison.Ordinal))
                && !filters.Contains(new FacetKey(FacetKind.Preference, group.Key)))
            .Select(group =>
            {
                var key = new FacetKey(FacetKind.Preference, group.Key);
                string firstName = "";
                int count = 0;
                int bestPriority = int.MaxValue;
                string? coverPath = null;
                uint latestSub = 0;
                long totalBytes = 0;
                int knownSizeCount = 0;
                uint latestCreated = 0;
                uint latestUpdated = 0;
                ulong maxSubs = 0;
                ulong maxFavs = 0;
                double bestScore = double.MinValue;
                int approvedCount = 0;

                foreach (var entry in group)
                {
                    if (count == 0) firstName = entry.Name;
                    count++;
                    int priority = coverPriority(key, entry.Wallpaper);
                    if (priority < bestPriority)
                    {
                        bestPriority = priority;
                        coverPath = entry.Wallpaper.ProjectJsonPath;
                    }
                    var m = SortMetricsOf(entry.Wallpaper);
                    if (m.SubscriptionTime > latestSub) latestSub = m.SubscriptionTime;
                    if (m.DiskBytes > 0) { totalBytes += m.DiskBytes; knownSizeCount++; }
                    if (m.CreationTime > latestCreated) latestCreated = m.CreationTime;
                    if (m.UpdateTime > latestUpdated) latestUpdated = m.UpdateTime;
                    if (m.Subscribers > maxSubs) maxSubs = m.Subscribers;
                    if (m.Favorites > maxFavs) maxFavs = m.Favorites;
                    if (m.Score > bestScore) bestScore = m.Score;
                    if (m.IsApproved) approvedCount++;
                }

                return new FacetOption(key, firstName, count, coverPath)
                {
                    LatestSubscriptionTime = latestSub,
                    TotalBytes = totalBytes,
                    KnownSizeCount = knownSizeCount,
                    LatestCreationTime = latestCreated,
                    LatestUpdateTime = latestUpdated,
                    MaxSubscribers = maxSubs,
                    MaxFavorites = maxFavs,
                    BestScore = count > 0 ? bestScore : 0.0,
                    ApprovedCount = approvedCount
                };
            })
            .OrderByDescending(option => option.Count).ThenBy(option => option.Name).ToArray();
    }

    internal bool IsInClassificationFolder(WallpaperInfo wallpaper, FacetKind kind, IReadOnlySet<FacetKey> folderKeys)
    {
        if (kind == FacetKind.Preference)
            return Preferences(wallpaper).Any(preference => folderKeys.Contains(new FacetKey(kind, PreferenceKey(preference))));
        return wallpaper.ProjectJsonPath is { } path && _classificationIndex?.MatchesAnyOption(path, kind, folderKeys) == true;
    }

    internal string? ClassificationCoverFor(IReadOnlyList<FacetKey> path) => _directorySettings.CoverFor(path);

    internal IReadOnlyList<string> GetPinnedKeys(string scope) => _pinnedItems.GetPinned(scope);

    internal bool IsItemPinned(string scope, string? itemKey) => _pinnedItems.IsPinned(scope, itemKey);

    internal (int Index, int Count) PinnedSameKindPosition(string scope, string? itemKey) =>
        _pinnedItems.SameKindPosition(scope, itemKey);

    internal T[] OrderWithScopedPins<T>(string scope, T[] sortedItems, Func<T, string?> keySelector, Func<T, bool> isFolder) =>
        _pinnedItems.ApplyPinnedOrder(scope, sortedItems, keySelector, isFolder);

    internal bool PinItemsInScope(string scope, IEnumerable<string> itemKeys, string? undoDescription = null)
    {
        string[] before = _pinnedItems.SnapshotScope(scope);
        if (!_pinnedItems.Pin(scope, itemKeys)) return false;
        if (!string.IsNullOrWhiteSpace(undoDescription))
            UndoManager.Push(undoDescription, () => _pinnedItems.RestoreScope(scope, before), UndoEffects.GridStructure);
        return true;
    }

    internal bool UnpinItemsInScope(string scope, IEnumerable<string> itemKeys, string? undoDescription = null)
    {
        string[] before = _pinnedItems.SnapshotScope(scope);
        if (!_pinnedItems.Unpin(scope, itemKeys)) return false;
        if (!string.IsNullOrWhiteSpace(undoDescription))
            UndoManager.Push(undoDescription, () => _pinnedItems.RestoreScope(scope, before), UndoEffects.GridStructure);
        return true;
    }

    internal bool MovePinnedItemToTop(string scope, string itemKey, string label)
    {
        string[] before = _pinnedItems.SnapshotScope(scope);
        if (!_pinnedItems.MoveToTop(scope, itemKey)) return false;
        UndoManager.Push(UiText.Format($"移到最前「{label}」"), () => _pinnedItems.RestoreScope(scope, before), UndoEffects.GridStructure);
        return true;
    }

    internal bool MovePinnedItemUp(string scope, string itemKey, string label)
    {
        string[] before = _pinnedItems.SnapshotScope(scope);
        if (!_pinnedItems.MoveUp(scope, itemKey)) return false;
        UndoManager.Push(UiText.Format($"上移置顶「{label}」"), () => _pinnedItems.RestoreScope(scope, before), UndoEffects.GridStructure);
        return true;
    }

    internal bool MovePinnedItemDown(string scope, string itemKey, string label)
    {
        string[] before = _pinnedItems.SnapshotScope(scope);
        if (!_pinnedItems.MoveDown(scope, itemKey)) return false;
        UndoManager.Push(UiText.Format($"下移置顶「{label}」"), () => _pinnedItems.RestoreScope(scope, before), UndoEffects.GridStructure);
        return true;
    }

    internal bool SetClassificationFolderCover(FacetKey[] path, string? wallpaperIdentity,
        string? folderName = null, bool recordUndo = true)
    {
        string? previous = _directorySettings.CoverFor(path);
        if (string.Equals(previous, wallpaperIdentity, StringComparison.OrdinalIgnoreCase))
            return false;

        var pathSnapshot = path.ToArray();
        SaveDirectorySettings(_directorySettings.WithCover(pathSnapshot, wallpaperIdentity));
        if (recordUndo)
        {
            string label = !string.IsNullOrWhiteSpace(folderName)
                ? folderName
                : pathSnapshot.Length > 0 ? pathSnapshot[^1].Id : "";
            string description = wallpaperIdentity is null
                ? UiText.Format($"恢复「{label}」的自动封面")
                : UiText.Format($"设为「{label}」的封面");
            UndoManager.Push(description, () => RestoreSingleFolderCover(pathSnapshot, previous), UndoEffects.GridStructure);
        }
        return true;
    }

    internal int ResetClassificationFolderCovers(IEnumerable<FacetKey[]> paths)
    {
        var (updated, removedCovers) = _directorySettings.ClearCoversWithSnapshot(paths);
        int removed = removedCovers.Length;
        if (removed == 0) return 0;
        SaveDirectorySettings(updated);
        var snapshot = removedCovers;
        UndoManager.Push(
            UiText.Format($"恢复 {removed:N0} 个文件夹的自动封面"),
            () => RestoreClassificationFolderCovers(snapshot),
            UndoEffects.GridStructure);
        return removed;
    }

    internal string? LocalManualGroup(FacetOption option)
    {
        if (option.Key.Kind != FacetKind.Preference || !option.Name.StartsWith(ManualGroupPrefix, StringComparison.Ordinal))
            return null;
        var name = option.Name[ManualGroupPrefix.Length..];
        return name is not ("All" or "Favorites") && Groups.Contains(name, StringComparer.Ordinal) ? name : null;
    }

    internal static FacetKey ManualGroupKey(string groupName) =>
        new(FacetKind.Preference, TextKey.Normalize(ManualGroupPrefix + groupName));

    internal bool HideClassificationFolder(FacetOption option)
    {
        if (HiddenClassificationFolders.Any(folder => folder.Key == option.Key))
            return false;
        SaveDirectorySettings(_directorySettings with
        {
            HiddenFolders = [.. HiddenClassificationFolders, new(option.Key, option.Name)]
        });
        var key = option.Key;
        UndoManager.Push(UiText.Format($"隐藏「{option.Name}」"), () => UnhideClassificationFolder(key), UndoEffects.GridStructure);
        return true;
    }

    internal int RestoreClassificationFolders(IEnumerable<FacetKey> keys)
    {
        var restored = keys.ToHashSet();
        var removed = HiddenClassificationFolders.Where(folder => restored.Contains(folder.Key)).ToArray();
        if (removed.Length == 0) return 0;
        SaveDirectorySettings(_directorySettings with
        {
            HiddenFolders = HiddenClassificationFolders.Where(folder => !restored.Contains(folder.Key)).ToArray()
        });
        UndoManager.Push(UiText.Format($"恢复 {removed.Length:N0} 个隐藏分类"), () => RestoreHiddenEntries(removed), UndoEffects.GridStructure);
        return removed.Length;
    }

    internal void SaveClassificationGrouping(int depth, FacetKind kind)
    {
        if (!ClassificationFolderPath.IsActiveFacetKind(kind)) return;
        if (_directorySettings.Groupings.TryGetValue(depth, out var saved) && saved == kind) return;
        var groupings = new Dictionary<int, FacetKind>(_directorySettings.Groupings) { [depth] = kind };
        SaveDirectorySettings(_directorySettings with { Groupings = groupings });
    }

    private void SaveDirectorySettings(ClassificationDirectorySettings settings)
    {
        _classificationStore.SaveDirectorySettings(settings);
        _directorySettings = settings;
    }

    private void RestoreSingleFolderCover(FacetKey[] path, string? previousIdentity) =>
        SaveDirectorySettings(_directorySettings.WithCover(path, previousIdentity));

    private void RestoreClassificationFolderCovers(ClassificationFolderCover[] snapshot) =>
        SaveDirectorySettings(_directorySettings.WithCoversRestored(snapshot));

    private void UnhideClassificationFolder(FacetKey key)
    {
        if (!HiddenClassificationFolders.Any(folder => folder.Key == key)) return;
        SaveDirectorySettings(_directorySettings with
        {
            HiddenFolders = HiddenClassificationFolders.Where(folder => folder.Key != key).ToArray()
        });
    }

    private void RestoreHiddenEntries(HiddenClassificationFolder[] entries)
    {
        var merged = HiddenClassificationFolders.ToList();
        bool changed = false;
        foreach (var entry in entries)
        {
            if (merged.Any(folder => folder.Key == entry.Key)) continue;
            merged.Add(entry);
            changed = true;
        }
        if (changed)
            SaveDirectorySettings(_directorySettings with { HiddenFolders = merged.ToArray() });
    }

    public IReadOnlyList<ClassificationTag> ClassificationTags(WallpaperInfo wallpaper)
    {
        var tags = _classificationIndex?.GetTags(wallpaper.ProjectJsonPath ?? "") ?? [];
        var preferences = Preferences(wallpaper, includeUnmarked: false).Select(value =>
            new ClassificationTag(new FacetKey(FacetKind.Preference, PreferenceKey(value)), value, UiText.Get("已有标记")));
        return tags.Where(tag => tag.Key.Id.Length > 0).Concat(preferences).DistinctBy(tag => tag.Key)
            .OrderBy(tag => tag.Key.Kind).ThenBy(tag => tag.Name).ToArray();
    }

    internal bool CanEditWallpaperTags => !IsLoading && _classificationIndex is not null;

    internal IReadOnlyList<ClassificationTag> WallpaperTagChoices() => _classificationIndex?.EditableTags().ToArray() ?? [];

    internal IReadOnlyList<ClassificationTag> AutomaticWallpaperTags(WallpaperInfo wallpaper) =>
        _classificationIndex?.GetAutomaticTags(wallpaper.ProjectJsonPath ?? "")
            .Where(tag => WallpaperTagOverrides.CanEdit(tag.Key)).ToArray() ?? [];

    internal bool HasWallpaperTagOverrides(WallpaperInfo wallpaper) =>
        ClassificationFolderCover.IdentityOf(wallpaper) is { } identity && _wallpaperTagOverrides.ContainsKey(identity);

    internal void SaveWallpaperTags(WallpaperInfo wallpaper, IReadOnlySet<FacetKey> original,
        IReadOnlyDictionary<FacetKey, ClassificationTag> selected, bool reset)
    {
        if (!_tagOverridesReadable)
            throw new InvalidDataException(UiText.Get("无法读取手动标签文件，请修复配置目录下的 classification.manual.json 后重试。"));
        if (_classificationIndex is not { } index || ClassificationFolderCover.IdentityOf(wallpaper) is not { } identity
            || wallpaper.ProjectJsonPath is not { } path || !_wallpapers.Contains(wallpaper))
            throw new InvalidOperationException(UiText.Get("这张壁纸已不在当前壁纸库，请刷新后重试。"));

        var previous = _wallpaperTagOverrides.GetValueOrDefault(identity);
        var automatic = index.GetAutomaticTags(path);
        // A concurrent metadata refresh can add or change an untouched tag while the editor is open.
        var effective = reset ? selected.Values : index.GetTags(path)
            .Where(tag => !original.Contains(tag.Key) || selected.ContainsKey(tag.Key))
            .Concat(selected.Values.Where(tag => !original.Contains(tag.Key)));
        var edits = WallpaperTagOverrides.FromSelection(automatic, reset ? null : previous, effective);
        SaveWallpaperTagChanges(index, new Dictionary<string, WallpaperTagOverrides>(StringComparer.OrdinalIgnoreCase)
        {
            [identity] = edits
        }, undoDescription: UiText.Format($"修改标签 · {wallpaper.DisplayName}"));
    }

    internal int AddWallpaperTags(IReadOnlyList<WallpaperInfo> wallpapers, IEnumerable<ClassificationTag> selection)
    {
        if (!_tagOverridesReadable)
            throw new InvalidDataException(UiText.Get("无法读取手动标签文件。"));
        if (!CanEditWallpaperTags || _classificationIndex is not { } index)
            throw new InvalidOperationException(UiText.Get("壁纸库正在更新，请稍后重试。"));

        var tags = selection.Where(tag => WallpaperTagOverrides.CanEdit(tag.Key)).DistinctBy(tag => tag.Key).ToArray();
        if (tags.Length == 0) return 0;
        var library = _wallpapers.ToHashSet();
        var changes = new Dictionary<string, WallpaperTagOverrides>(StringComparer.OrdinalIgnoreCase);
        foreach (var wallpaper in wallpapers)
        {
            if (ClassificationFolderCover.IdentityOf(wallpaper) is not { } identity
                || wallpaper.ProjectJsonPath is not { } path || !library.Contains(wallpaper))
                throw new InvalidOperationException(UiText.Get("所选壁纸已发生变化，请重新选择。"));
            var effective = index.GetTags(path);
            var existing = effective.Select(tag => tag.Key).ToHashSet();
            if (tags.All(tag => existing.Contains(tag.Key))) continue;
            changes[identity] = WallpaperTagOverrides.FromSelection(index.GetAutomaticTags(path),
                _wallpaperTagOverrides.GetValueOrDefault(identity), effective.Concat(tags));
        }
        if (changes.Count > 0)
            SaveWallpaperTagChanges(index, changes, undoDescription: UiText.Format($"批量添加标签（{changes.Count:N0} 张）"));
        return changes.Count;
    }

    internal (ClassificationTag Tag, int Count)[] EditableTagsInSelection(IReadOnlyList<WallpaperInfo> wallpapers)
    {
        if (_classificationIndex is not { } index || wallpapers.Count == 0) return [];
        var counts = new Dictionary<FacetKey, (ClassificationTag Tag, int Count)>();
        foreach (var wallpaper in wallpapers)
        {
            if (wallpaper.ProjectJsonPath is not { Length: > 0 } path) continue;
            foreach (var tag in index.GetTags(path))
            {
                if (!WallpaperTagOverrides.CanEdit(tag.Key)) continue;
                counts[tag.Key] = counts.TryGetValue(tag.Key, out var existing)
                    ? (existing.Tag, existing.Count + 1)
                    : (tag, 1);
            }
        }
        return counts.Values.OrderByDescending(x => x.Count).ThenBy(x => x.Tag.Key.Kind).ThenBy(x => x.Tag.Name).ToArray();
    }

    internal int RemoveWallpaperTags(IReadOnlyList<WallpaperInfo> wallpapers, IEnumerable<FacetKey> keysToRemove)
    {
        if (!_tagOverridesReadable)
            throw new InvalidDataException(UiText.Get("无法读取手动标签文件。"));
        if (!CanEditWallpaperTags || _classificationIndex is not { } index)
            throw new InvalidOperationException(UiText.Get("壁纸库正在更新，请稍后重试。"));

        var targets = keysToRemove.Where(WallpaperTagOverrides.CanEdit).ToHashSet();
        if (targets.Count == 0) return 0;
        var library = _wallpapers.ToHashSet();
        var changes = new Dictionary<string, WallpaperTagOverrides>(StringComparer.OrdinalIgnoreCase);
        foreach (var wallpaper in wallpapers)
        {
            if (ClassificationFolderCover.IdentityOf(wallpaper) is not { } identity
                || wallpaper.ProjectJsonPath is not { } path || !library.Contains(wallpaper))
                continue;
            var effective = index.GetTags(path).ToArray();
            var remaining = effective.Where(tag =>
                !targets.Contains(tag.Key)
                && !(tag.Key.Kind == FacetKind.Character
                    && WallpaperTagOverrides.ParentWork(tag.Key) is { } parentWork
                    && targets.Contains(parentWork))).ToArray();
            if (remaining.Length == effective.Length) continue;
            changes[identity] = WallpaperTagOverrides.FromSelection(index.GetAutomaticTags(path),
                _wallpaperTagOverrides.GetValueOrDefault(identity), remaining);
        }
        if (changes.Count > 0)
            SaveWallpaperTagChanges(index, changes, undoDescription: UiText.Format($"批量移除标签（{changes.Count:N0} 张）"));
        return changes.Count;
    }

    internal int ClearWallpaperTagOverrides(IReadOnlyList<WallpaperInfo> wallpapers)
    {
        if (!_tagOverridesReadable)
            throw new InvalidDataException(UiText.Get("无法读取手动标签文件。"));
        if (!CanEditWallpaperTags || _classificationIndex is not { } index)
            throw new InvalidOperationException(UiText.Get("壁纸库正在更新，请稍后重试。"));

        var changes = new Dictionary<string, WallpaperTagOverrides>(StringComparer.OrdinalIgnoreCase);
        foreach (var wallpaper in wallpapers)
        {
            if (ClassificationFolderCover.IdentityOf(wallpaper) is not { } identity) continue;
            if (!_wallpaperTagOverrides.ContainsKey(identity)) continue;
            changes[identity] = new WallpaperTagOverrides([], []);
        }
        if (changes.Count > 0)
            SaveWallpaperTagChanges(index, changes, undoDescription: UiText.Format($"清除手动标签覆盖（{changes.Count:N0} 张）"));
        return changes.Count;
    }

    private void SaveWallpaperTagChanges(ClassificationIndex index, Dictionary<string, WallpaperTagOverrides> changes,
        string? undoDescription = null)
    {
        Dictionary<string, WallpaperTagOverrides>? previousSnapshot = null;
        if (undoDescription is not null)
        {
            previousSnapshot = new Dictionary<string, WallpaperTagOverrides>(StringComparer.OrdinalIgnoreCase);
            foreach (string identity in changes.Keys)
                previousSnapshot[identity] = _wallpaperTagOverrides.GetValueOrDefault(identity) ?? new WallpaperTagOverrides([], []);
        }

        var records = new Dictionary<string, WallpaperTagOverrides>(_wallpaperTagOverrides, StringComparer.OrdinalIgnoreCase);
        foreach (var (identity, edits) in changes)
        {
            if (edits.IsEmpty) records.Remove(identity);
            else records[identity] = edits;
        }
        _classificationStore.SaveTagOverrides(records);
        _wallpaperTagOverrides = records;

        foreach (var item in _wallpapers)
            if (item.ProjectJsonPath is { } path && ClassificationFolderCover.IdentityOf(item) is { } identity
                && changes.ContainsKey(identity))
                index.ApplyTagOverrides(path, records.GetValueOrDefault(identity));
        RefreshClassificationReviews();
        FilterWallpapers(forceNotify: true);

        if (previousSnapshot is not null && undoDescription is not null)
        {
            UndoManager.Push(undoDescription, () =>
            {
                if (_classificationIndex is { } currentIndex)
                    SaveWallpaperTagChanges(currentIndex, previousSnapshot, undoDescription: null);
            });
        }
    }

    private readonly Dictionary<string, string> _categoryPrefLabels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _groupPrefLabels = new(StringComparer.Ordinal);

    private string GetCategoryPreferenceLabel(string category)
    {
        if (!_categoryPrefLabels.TryGetValue(category, out string? label))
        {
            if (_categoryPrefLabels.Count >= 256) _categoryPrefLabels.Clear();
            label = $"手动分类：{category}";
            _categoryPrefLabels[category] = label;
        }
        return label;
    }

    private string GetGroupPreferenceLabel(string group)
    {
        if (!_groupPrefLabels.TryGetValue(group, out string? label))
        {
            if (_groupPrefLabels.Count >= 256) _groupPrefLabels.Clear();
            label = ManualGroupPrefix + group;
            _groupPrefLabels[group] = label;
        }
        return label;
    }

    private void FillPreferences(WallpaperInfo wallpaper, List<string> target, bool includeUnmarked = true)
    {
        target.Clear();
        if (wallpaper.IsFavorite) target.Add(LocalFavoriteLabel);
        if (wallpaper.Category is { Length: > 0 } category && category != "All")
            target.Add(GetCategoryPreferenceLabel(category));
        if (wallpaper.Groups is { Count: > 0 } groups)
        {
            for (int i = 0; i < groups.Count; i++)
                target.Add(GetGroupPreferenceLabel(groups[i]));
        }
        List<string>? settings = null;
        bool hasEnginePref = wallpaper.WorkshopId is { } id && _enginePreferences.TryGetValue(id, out settings);
        if (hasEnginePref && settings is not null)
        {
            for (int i = 0; i < settings.Count; i++)
                target.Add(settings[i]);
        }
        if (includeUnmarked && target.Count == 0 && !hasEnginePref)
            target.Add("无本地喜好标记");
    }

    private IEnumerable<string> Preferences(WallpaperInfo wallpaper, bool includeUnmarked = true)
    {
        if (wallpaper.IsFavorite) yield return LocalFavoriteLabel;
        if (wallpaper.Category is { Length: > 0 } category && category != "All")
            yield return $"手动分类：{category}";
        foreach (string group in wallpaper.Groups ?? []) yield return ManualGroupPrefix + group;
        if (wallpaper.WorkshopId is { } id && _enginePreferences.TryGetValue(id, out var settings))
            foreach (string setting in settings) yield return setting;
        if (includeUnmarked && !wallpaper.IsFavorite && wallpaper.Category is null or "" or "All"
            && wallpaper.Groups is not { Count: > 0 }
            && (wallpaper.WorkshopId is null || !_enginePreferences.ContainsKey(wallpaper.WorkshopId)))
            yield return "无本地喜好标记";
    }

    // Keep saved folder, cover, and filter keys from WallpaperDock profiles.
    // The query checks display text in place. Only the legacy favorite ID differs.
    private static string SearchPreferenceKey(string label) => label == LocalFavoriteLabel ? "wallpaperdock 收藏" : "";

    private static string PreferenceKey(string label) => label == LocalFavoriteLabel ? "wallpaperdock 收藏" : TextKey.Normalize(label);

    public sealed record AiExportSummary(int EntryCount, int BatchFiles, int ContactSheets, string ExportPath, string? CompanionFolder);

    public (int UnconfirmedWorks, int MissingCharactersInKnownWorks) CountAiExportCandidates()
    {
        int unconfirmed = 0, missingChars = 0;
        foreach (var wp in _wallpapers)
        {
            if (wp.WorkshopId is null || wp.ProjectJsonPath is null) continue;
            if (IsUnconfirmedWork(wp)) unconfirmed++;
            if (IsMissingCharacterInKnownWork(wp)) missingChars++;
        }
        return (unconfirmed, missingChars);
    }

    private bool IsUnconfirmedWork(WallpaperInfo wallpaper)
    {
        if (_classificationIndex is null || wallpaper.ProjectJsonPath is not { } key) return true;
        return !_classificationIndex.GetTags(key).Any(t => t.Key.Kind == FacetKind.Work && t.Key.Id.Length > 0);
    }

    private bool IsMissingCharacterInKnownWork(WallpaperInfo wallpaper)
    {
        if (_classificationIndex is null || wallpaper.ProjectJsonPath is not { } key) return false;
        var tags = _classificationIndex.GetTags(key);
        bool hasRealWork = tags.Any(t => t.Key.Kind == FacetKind.Work && t.Key.Id.Length > 0
            && !t.Key.Id.StartsWith("topic-", StringComparison.OrdinalIgnoreCase));
        return hasRealWork && !tags.Any(t => t.Key.Kind == FacetKind.Character && t.Key.Id.Length > 0);
    }

    internal int LastImportStrippedRatingOverrides { get; private set; }

    public async Task ImportClassificationRulesAsync(string json)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(json) > ClassificationStore.MaxRuleBytes)
            throw new InvalidDataException(UiText.Get("规则文件不得大于 8 MB。"));
        var parsed = await Task.Run(() => ClassificationRules.Parse(json));
        var (personal, visualOverrides) = parsed.ExtractAndStripVisualOverrides();
        var (cleanedPersonal, ratingOverrides) = personal.ExtractAndStripRatingOverrides();
        personal = cleanedPersonal;
        LastImportStrippedRatingOverrides = ratingOverrides.Length;
        if (ratingOverrides.Length > 0)
            System.Diagnostics.Debug.WriteLine($"Full rule import stripped {ratingOverrides.Length} rating override(s) from classification.rules.json.");
        await WithClassificationUpdateAsync(async () =>
        {
            if (visualOverrides.Length > 0)
                await Task.Run(() => _visualStyleIndex.ApplyVisualOverrides(visualOverrides, save: true));
            var effective = CommunityClassification.Combine(_communityRules, personal, _communityState);
            await RebuildClassificationAsync(effective, _workshopCache, savePersonalRules: personal, resetHistoryMatches: true);
            ClassificationNotice = ratingOverrides.Length > 0
                ? (UiText.IsEnglish
                    ? $"Ignored {ratingOverrides.Length:N0} rating override(s) from the full rules file; use incremental merge to review rating suggestions."
                    : $"完整规则导入已忽略其中的 {ratingOverrides.Length:N0} 条分级覆盖；如需应用分级建议请改用「增量合并（推荐）」。")
                : null;
            SetClassificationFilters([]);
        });
    }

    public PatchMergeSummary PreviewRulePatch(string rawText)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(rawText) > ClassificationStore.MaxRuleBytes)
            throw new InvalidDataException(UiText.Get("规则文件不得大于 8 MB。"));
        var activeCommunity = _communityState.Enabled ? _communityRules : null;
        var (_, summary, _, ratingOverrides) = CommunityClassification.MergePatchWithOverrides(_personalRules, activeCommunity, rawText);
        if (ratingOverrides.Length == 0)
            return summary;
        var plan = EvaluateRatingPatch(ratingOverrides);
        return summary with
        {
            RejectedCoverDowngrades = plan.RejectedCoverDowngrades.Length,
            PendingRatingReviews = plan.TotalPendingCount
        };
    }

    internal ClassificationImpactDiff PreviewPersonalRuleImpact(string rawText, bool fullReplace)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(rawText) > ClassificationStore.MaxRuleBytes)
            throw new InvalidDataException(UiText.Get("规则文件不得大于 8 MB。"));
        var activeCommunity = _communityState.Enabled ? _communityRules : null;
        int strippedRatingOverrides = 0;
        ClassificationRules nextPersonal;
        if (fullReplace)
        {
            var visualCleaned = ClassificationRules.Parse(rawText).ExtractAndStripVisualOverrides().CleanedRules;
            var ratingStripped = visualCleaned.ExtractAndStripRatingOverrides();
            nextPersonal = ratingStripped.CleanedRules;
            strippedRatingOverrides = ratingStripped.RatingOverrides.Length;
        }
        else
        {
            nextPersonal = CommunityClassification.MergePatchWithOverrides(_personalRules, activeCommunity, rawText).PersonalRules;
        }
        var nextEffective = CommunityClassification.Combine(_communityRules, nextPersonal, _communityState);
        var wallpapers = _wallpapers.Where(w => w.ProjectJsonPath is not null).ToArray();
        var inputs = wallpapers.Select(w => IndexInput(w, _workshopCache)).ToArray();
        var byPath = wallpapers.ToDictionary(w => w.ProjectJsonPath!, StringComparer.OrdinalIgnoreCase);
        return ClassificationDiffPreview.ComputeImpact(
            inputs, _classificationRules, nextEffective, _wallpaperTagOverrides,
            input => byPath.TryGetValue(input.Key, out var wp) ? ClassificationFolderCover.IdentityOf(wp) : null)
            with { StrippedRatingOverrides = strippedRatingOverrides };
    }

    internal async Task RollbackPreviousPersonalRulesAsync()
    {
        string prevPath = Path.Combine(LocalDataPaths.ProfileDirectory, "classification.rules.json.previous");
        if (!File.Exists(prevPath))
            throw new FileNotFoundException(UiText.Get("找不到上一版个人规则快照。"));
        string json = await Task.Run(() => ClassificationStore.ReadRuleText(prevPath));
        await ImportClassificationRulesAsync(json);
    }

    internal async Task RollbackPreviousManualOverridesAsync()
    {
        string prevPath = Path.Combine(LocalDataPaths.ProfileDirectory, "classification.manual.json.previous");
        if (!File.Exists(prevPath))
            throw new FileNotFoundException(UiText.Get("找不到上一版手动标签快照。"));
        var restored = await Task.Run(() =>
        {
            string raw = File.ReadAllText(prevPath);
            var parsed = JsonSerializer.Deserialize(raw, ClassificationJsonContext.WebIndented.DictionaryStringWallpaperTagOverrides)
                ?? throw new InvalidDataException(UiText.Get("手动标签快照为空。"));
            ClassificationStore.ValidateTagOverrides(parsed);
            return new Dictionary<string, WallpaperTagOverrides>(parsed, StringComparer.OrdinalIgnoreCase);
        });
        await WithClassificationUpdateAsync(async () =>
        {
            await Task.Run(() => _classificationStore.SaveTagOverrides(restored));
            _wallpaperTagOverrides = restored;
            _tagOverridesReadable = true;
            await RebuildClassificationAsync(_classificationRules, _workshopCache);
            FilterWallpapers(forceNotify: true);
        });
    }

    public async Task<PatchMergeSummary> MergeClassificationRulesAsync(string rawText)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(rawText) > ClassificationStore.MaxRuleBytes)
            throw new InvalidDataException(UiText.Get("规则文件不得大于 8 MB。"));
        PatchMergeSummary summary = default!;
        await WithClassificationUpdateAsync(async () =>
        {
            var activeCommunity = _communityState.Enabled ? _communityRules : null;
            var (mergedPersonal, mergeSummary, visualOverrides, ratingOverrides) = await Task.Run(() =>
                CommunityClassification.MergePatchWithOverrides(_personalRules, activeCommunity, rawText));

            var ratingPlan = ratingOverrides.Length > 0 ? EvaluateRatingPatch(ratingOverrides) : null;
            summary = ratingPlan is null
                ? mergeSummary
                : mergeSummary with
                {
                    RejectedCoverDowngrades = ratingPlan.RejectedCoverDowngrades.Length,
                    PendingRatingReviews = ratingPlan.TotalPendingCount
                };

            bool hasSemanticChanges = mergeSummary.AddedWorks + mergeSummary.UpdatedWorks
                + mergeSummary.AddedCharacters + mergeSummary.AddedScenery + mergeSummary.UpsertedItems > 0;
            if (visualOverrides.Length > 0)
                await Task.Run(() => _visualStyleIndex.ApplyVisualOverrides(visualOverrides, save: true));

            if (ratingPlan is { ApplyDirect.Length: > 0 })
                ApplyDirectRatingPlan(ratingPlan.ApplyDirect);

            var effective = hasSemanticChanges
                ? CommunityClassification.Combine(_communityRules, mergedPersonal, _communityState)
                : _classificationRules;
            await RebuildClassificationAsync(effective, _workshopCache,
                savePersonalRules: hasSemanticChanges ? mergedPersonal : null);

            if (ratingPlan is { TotalPendingCount: > 0 })
                EnqueuePendingRatingSuggestions(ratingPlan.PendingDowngrades.Concat(ratingPlan.PendingManualConflicts));

            ClassificationNotice = null;
            FilterWallpapers(forceNotify: true);
        });
        return summary;
    }

    private RatingPatchPlan EvaluateRatingPatch(IReadOnlyList<ItemRatingPatch> patches)
    {
        var byWorkshopId = _wallpapers
            .Where(w => !string.IsNullOrEmpty(w.WorkshopId) && !string.IsNullOrEmpty(w.ProjectJsonPath))
            .DistinctBy(w => w.WorkshopId!, StringComparer.Ordinal)
            .ToDictionary(w => w.WorkshopId!, StringComparer.Ordinal);

        return ArchiveRatingPatchPlanner.Evaluate(patches, id =>
            byWorkshopId.TryGetValue(id, out var wp)
                ? new RatingPatchTarget(id, wp.ProjectJsonPath!, wp.Title ?? id, wp.RawWorkshopRating, wp.RefinedRating, wp.RatingSource)
                : null);
    }

    private void ApplyDirectRatingPlan(DirectRatingChange[] directChanges)
    {
        var byPath = _wallpapers
            .Where(w => !string.IsNullOrEmpty(w.ProjectJsonPath))
            .DistinctBy(w => w.ProjectJsonPath!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(w => w.ProjectJsonPath!, StringComparer.OrdinalIgnoreCase);

        var metadataChanges = new List<(string ProjectJsonPath, ArchiveRating? Rating, RatingSource? Source)>(directChanges.Length);
        var touched = new List<(WallpaperInfo Wallpaper, ArchiveRating? Rating, RatingSource? Source)>(directChanges.Length);
        foreach (var change in directChanges)
        {
            if (!byPath.TryGetValue(change.ProjectJsonPath, out var wp)) continue;
            metadataChanges.Add((change.ProjectJsonPath, change.Rating, change.Source));
            touched.Add((wp, change.Rating, change.Source));
        }
        if (metadataChanges.Count > 0)
        {
            _favoritesService.SetRefinedRatingBatch(metadataChanges);
            foreach (var (wp, rating, source) in touched)
            {
                wp.RefinedRating = rating;
                wp.RatingSource = source;
                UpdateHistoryRating(wp);
                if (wp.ProjectJsonPath is { } path)
                    _classificationIndex?.UpdateRatingTag(path, wp.EffectiveArchiveRating, WallpaperContentRatings.FormatOriginNote(wp));
            }
            FilterWallpapers(forceNotify: true);
        }
    }

    internal async Task RenameClassificationCategoryAsync(FacetKey key, string newName, bool keepOldNameAsAlias)
    {
        await WithClassificationUpdateAsync(async () =>
        {
            var activeCommunity = _communityState.Enabled ? _communityRules : null;
            var updatedPersonal = await Task.Run(() =>
            {
                var seeded = CommunityClassification.EnsureDefinitionsInPersonal(_personalRules, activeCommunity, [key]);
                return seeded.RenameCategory(key, newName, keepOldNameAsAlias);
            });
            var effective = CommunityClassification.Combine(_communityRules, updatedPersonal, _communityState);
            await RebuildClassificationAsync(effective, _workshopCache, savePersonalRules: updatedPersonal);
            ClassificationNotice = null;
            FilterWallpapers();
        });
    }

    internal async Task MergeClassificationCategoryAsync(FacetKey source, FacetKey target, bool keepSourceNameAsAlias)
    {
        await WithClassificationUpdateAsync(async () =>
        {
            var activeCommunity = _communityState.Enabled ? _communityRules : null;
            var updatedPersonal = await Task.Run(() =>
            {
                var seeded = CommunityClassification.EnsureDefinitionsInPersonal(_personalRules, activeCommunity, [source, target]);
                return seeded.MergeCategory(source, target, keepSourceNameAsAlias);
            });
            var nextCommunityState = _communityState.WithRedirect(source, target);
            var effective = CommunityClassification.Combine(_communityRules, updatedPersonal, nextCommunityState);
            await RebuildClassificationAsync(effective, _workshopCache, savePersonalRules: updatedPersonal);
            _communityState = nextCommunityState;
            await Task.Run(() => _classificationStore.SaveCommunityState(_communityState));

            // Remap manual tag overrides and directory settings referencing the merged source key.
            var editableByKey = _classificationIndex?.EditableTags().ToDictionary(tag => tag.Key)
                ?? new Dictionary<FacetKey, ClassificationTag>();
            var targetTag = editableByKey.GetValueOrDefault(target);
            if (_tagOverridesReadable && _wallpaperTagOverrides.Count > 0)
            {
                var remapped = new Dictionary<string, WallpaperTagOverrides>(_wallpaperTagOverrides, StringComparer.OrdinalIgnoreCase);
                bool overridesChanged = false;
                foreach (var (identity, edits) in _wallpaperTagOverrides)
                {
                    bool touchesWorkChildren = source.Kind == FacetKind.Work && target.Kind == FacetKind.Work;
                    bool hasRelevantAdded = edits.Added.Any(t => t.Key == source
                        || (touchesWorkChildren && t.Key.Kind == FacetKind.Character && WallpaperTagOverrides.ParentWork(t.Key) == source));
                    bool hasRelevantRemoved = edits.Removed.Any(k => k == source
                        || (touchesWorkChildren && k.Kind == FacetKind.Character && WallpaperTagOverrides.ParentWork(k) == source));
                    if (!hasRelevantAdded && !hasRelevantRemoved) continue;

                    var added = new List<ClassificationTag>();
                    foreach (var t in edits.Added)
                    {
                        if (t.Key == source)
                        {
                            if (targetTag is not null && added.All(x => x.Key != target))
                                added.Add(targetTag);
                        }
                        else if (touchesWorkChildren && t.Key.Kind == FacetKind.Character && WallpaperTagOverrides.ParentWork(t.Key) == source)
                        {
                            int slash = t.Key.Id.IndexOf('/');
                            string charSuffix = slash >= 0 ? t.Key.Id[(slash + 1)..] : t.Key.Id;
                            var mappedCharKey = new FacetKey(FacetKind.Character, $"{target.Id}/{charSuffix}");
                            string charShort = t.NameInWork ?? t.Name;
                            var mappedChar = editableByKey.GetValueOrDefault(mappedCharKey)
                                ?? new ClassificationTag(mappedCharKey, targetTag is not null ? $"{targetTag.Name} › {charShort}" : t.Name,
                                    t.Evidence, t.SearchAliases, t.NameInWork);
                            if (added.All(x => x.Key != mappedChar.Key))
                                added.Add(mappedChar);
                        }
                        else if (added.All(x => x.Key != t.Key))
                        {
                            added.Add(t);
                        }
                    }

                    var removed = new List<FacetKey>();
                    foreach (var k in edits.Removed)
                    {
                        FacetKey mapped = k;
                        if (k == source)
                        {
                            mapped = target;
                        }
                        else if (touchesWorkChildren && k.Kind == FacetKind.Character && WallpaperTagOverrides.ParentWork(k) == source)
                        {
                            int slash = k.Id.IndexOf('/');
                            string charSuffix = slash >= 0 ? k.Id[(slash + 1)..] : k.Id;
                            mapped = new FacetKey(FacetKind.Character, $"{target.Id}/{charSuffix}");
                        }
                        if (added.All(x => x.Key != mapped) && !removed.Contains(mapped))
                            removed.Add(mapped);
                    }

                    var next = new WallpaperTagOverrides(added.ToArray(), removed.ToArray());
                    if (next.IsEmpty) remapped.Remove(identity);
                    else remapped[identity] = next;
                    overridesChanged = true;
                }
                if (overridesChanged)
                {
                    _classificationStore.SaveTagOverrides(remapped);
                    _wallpaperTagOverrides = remapped;
                    if (_classificationIndex is { } idx)
                    {
                        foreach (var item in _wallpapers)
                            if (item.ProjectJsonPath is { } p && ClassificationFolderCover.IdentityOf(item) is { } id)
                                idx.ApplyTagOverrides(p, remapped.GetValueOrDefault(id));
                    }
                }
            }

            bool savedViewsChanged = _directorySettings.SavedViews.Any(v => v.Folders.Any(f =>
                f.Key == source || (source.Kind == FacetKind.Work && f.Key.Kind == FacetKind.Character && WallpaperTagOverrides.ParentWork(f.Key) == source)));
            var (covers, coversChanged) = _directorySettings.WithMergedCategoryCovers(source, target);
            bool dirChanged = _directorySettings.HiddenFolders.Any(h => h.Key == source)
                || coversChanged
                || savedViewsChanged;
            if (dirChanged)
            {
                var hidden = _directorySettings.HiddenFolders.Where(h => h.Key != source).ToArray();
                var savedViews = !savedViewsChanged ? _directorySettings.SavedViews : _directorySettings.SavedViews.Select(v =>
                {
                    var folders = v.Folders.Select(f =>
                    {
                        if (f.Key == source)
                            return new SavedGalleryFolder(target, targetTag?.Name ?? f.Name);
                        if (source.Kind == FacetKind.Work && f.Key.Kind == FacetKind.Character && WallpaperTagOverrides.ParentWork(f.Key) == source)
                        {
                            int slash = f.Key.Id.IndexOf('/');
                            string charSuffix = slash >= 0 ? f.Key.Id[(slash + 1)..] : f.Key.Id;
                            var mappedKey = new FacetKey(FacetKind.Character, $"{target.Id}/{charSuffix}");
                            return new SavedGalleryFolder(mappedKey, editableByKey.GetValueOrDefault(mappedKey)?.Name ?? f.Name);
                        }
                        return f;
                    }).DistinctBy(f => f.Key).ToArray();
                    return v with { Folders = folders };
                }).ToArray();
                SaveDirectorySettings(_directorySettings with { HiddenFolders = hidden, Covers = covers, SavedViews = savedViews });
            }

            ClassificationNotice = null;
            FilterWallpapers(forceNotify: true);
        });
    }

    public async Task<(int Known, int Named)> RefreshWorkshopAuthorsAsync(
        IProgress<string> progress, CancellationToken cancellationToken, bool direct, bool currentResults)
    {
        var ids = (currentResults ? Wallpapers : _wallpapers)
            .Select(wallpaper => wallpaper.WorkshopId).OfType<string>().Distinct().ToArray();
        var cache = await Task.Run(_classificationStore.ReadWorkshopCache);
        try
        {
            await SteamWorkshopCatalog.RefreshAsync(ids, cache, _classificationStore.SaveWorkshopCache,
                progress, cancellationToken, direct);
        }
        finally
        {
            await WithClassificationUpdateAsync(async () =>
            {
                await RebuildClassificationAsync(_classificationRules, cache);
                FilterWallpapers();
            });
        }
        var authors = ids.Select(id => cache.Items.GetValueOrDefault(id)?.AuthorId).OfType<string>().ToArray();
        return (authors.Length, authors.Count(id => !string.IsNullOrWhiteSpace(cache.Names.GetValueOrDefault(id))));
    }

    public async Task<AiExportSummary> ExportClassificationDataAsync(
        string filePath,
        AiExportScope scope,
        AiExportFormat format = AiExportFormat.CompactJson,
        bool exportContactSheets = false,
        IProgress<string>? progress = null,
        CancellationToken cancellation = default)
    {
        IEnumerable<WallpaperInfo> selected = scope switch
        {
            AiExportScope.CurrentFiltered => Wallpapers,
            AiExportScope.UnconfirmedWorksOnly => _wallpapers.Where(IsUnconfirmedWork),
            AiExportScope.MissingCharactersInKnownWorks => _wallpapers.Where(IsMissingCharacterInKnownWork),
            _ => _wallpapers
        };
        var sourceWallpapers = selected
            .Where(wallpaper => wallpaper.WorkshopId != null && wallpaper.ProjectJsonPath != null)
            .ToArray();
        var inputs = sourceWallpapers.Select(wallpaper => IndexInput(wallpaper, _workshopCache)).ToArray();
        var keywords = scope == AiExportScope.EntireLibrary
            ? _classificationIndex?.FrequentKeywords ?? []
            : TitleKeywords.Collect(inputs.Select(item => TextKey.Normalize(item.Title)));

        int batchFiles = 0;
        string? companionFolder = null;
        switch (format)
        {
            case AiExportFormat.CompactJson:
            {
                await using var stream = File.Create(filePath);
                await ClassificationExchange.WriteCompactAsync(stream, inputs, keywords, _classificationRules, _classificationIndex);
                break;
            }
            case AiExportFormat.ChatBatches:
            {
                var (batchDir, count) = await ClassificationExchange.WriteChatBatchesAsync(
                    filePath, inputs, keywords, _classificationRules, _classificationIndex);
                batchFiles = count;
                companionFolder = batchDir;
                break;
            }
            default:
            {
                await using var stream = File.Create(filePath);
                await ClassificationExchange.WriteAsync(stream, inputs, keywords, _classificationRules);
                break;
            }
        }

        int sheets = 0;
        if (exportContactSheets && sourceWallpapers.Length > 0)
        {
            string parentDir = Path.GetDirectoryName(filePath) ?? ".";
            string stem = Path.GetFileNameWithoutExtension(filePath);
            string sheetsDir = Path.Combine(parentDir, $"{stem}-sheets");
            sheets = await ContactSheetExporter.ExportSheetsAsync(
                sheetsDir, sourceWallpapers, _classificationRules, _classificationIndex, progress, cancellation);
            companionFolder ??= sheetsDir;
        }

        return new AiExportSummary(inputs.Length, batchFiles, sheets, filePath, companionFolder);
    }
}
