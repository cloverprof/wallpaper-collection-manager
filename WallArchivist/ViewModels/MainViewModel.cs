using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Tasks;
using WallArchivist.Services;

namespace WallArchivist.ViewModels
{
    public partial class MainViewModel : INotifyPropertyChanged
    {
        private readonly ISteamLibraryService _steamLibraryService;
        private readonly IWallpaperService _wallpaperService;
        private readonly IMonitorService _monitorService;
        private readonly IColorService _colorService;
        private readonly IFavoritesService _favoritesService;
        private readonly WallpaperThemeOverrideStore _themeOverrideStore;
        private readonly WallpaperThemeCacheStore _themeCacheStore;
        private readonly WallpaperUsageTracker? _usageTracker;
        private readonly SemaphoreSlim _wallpaperLoad = new(1);
        private readonly HashSet<string> _removedWorkshopProjects = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _temporarilyHiddenIds = new(StringComparer.Ordinal);
        private bool _workshopSnapshotReady;
        internal Classification.LibraryUndoManager UndoManager { get; } = new();

        private List<WallpaperInfo> _wallpapers = new List<WallpaperInfo>();
        private volatile WallpaperInfo[] _wallpapersSnapshot = [];
        private List<WallpaperInfo> _filteredWallpapers = new List<WallpaperInfo>();

        internal WallpaperInfo[] GetWallpapersSnapshot() => _wallpapersSnapshot;
        private WallpaperInfo? _selectedWallpaper;
        private bool _isLoading = false;
        private bool _hasDetectedSteamLibrary = true;
        public bool HasDetectedSteamLibrary => _hasDetectedSteamLibrary;

        public bool TryAddCustomSteamLibrary(string folderPath, out string? resolvedRoot) =>
            SteamLibraryService.TryAddCustomLibraryPath(folderPath, out resolvedRoot);
        private string _searchText = string.Empty;
        private List<MonitorInfo> _monitors = new List<MonitorInfo>();
        private int _selectedMonitorIndex = -1;
        private string _selectedCategory = "All";
        private List<string> _categories = new List<string>();

        public event PropertyChangedEventHandler? PropertyChanged;

        public List<WallpaperInfo> Wallpapers
        {
            get => _filteredWallpapers;
            set => SetProperty(ref _filteredWallpapers, value);
        }

        public WallpaperInfo? SelectedWallpaper
        {
            get => _selectedWallpaper;
            set
            {
                if (SetProperty(ref _selectedWallpaper, value))
                {
                    // Update accent color when wallpaper is selected
                    if (value != null && !string.IsNullOrEmpty(value.ThemeColor))
                    {
                        UpdateAccentColor(value.ThemeColor);
                    }
                }
            }
        }

        public bool IsLoading
        {
            get => _isLoading;
            set => SetProperty(ref _isLoading, value);
        }

        public string SearchText
        {
            get => _searchText;
            set
            {
                if (SetProperty(ref _searchText, value))
                {
                    FilterWallpapers();
                }
            }
        }

        public List<MonitorInfo> Monitors
        {
            get => _monitors;
            set => SetProperty(ref _monitors, value);
        }

        public int SelectedMonitorIndex
        {
            get => _selectedMonitorIndex;
            set => SetProperty(ref _selectedMonitorIndex, value);
        }

        public string SelectedCategory
        {
            get => _selectedCategory;
            set
            {
                if (SetProperty(ref _selectedCategory, value))
                {
                    FilterWallpapers();
                }
            }
        }

        public List<string> Categories
        {
            get => _categories;
            set => SetProperty(ref _categories, value);
        }

        public MainViewModel(
            ISteamLibraryService steamLibraryService,
            IWallpaperService wallpaperService,
            IMonitorService monitorService,
            IColorService colorService,
            IFavoritesService favoritesService,
            WallpaperThemeOverrideStore themeOverrideStore,
            WallpaperThemeCacheStore themeCacheStore,
            WallpaperUsageTracker? usageTracker = null)
        {
            _steamLibraryService = steamLibraryService;
            _wallpaperService = wallpaperService;
            _monitorService = monitorService;
            _colorService = colorService;
            _favoritesService = favoritesService;
            _themeOverrideStore = themeOverrideStore;
            _themeCacheStore = themeCacheStore;
            _usageTracker = usageTracker;
            
            // 初始化播放列表文件路径
            string appFolderPath = LocalDataPaths.ProfileDirectory;
            Directory.CreateDirectory(appFolderPath);
            _playlistsFilePath = Path.Combine(appFolderPath, "playlists.json");
            _playlistContentsFilePath = Path.Combine(appFolderPath, "playlist_contents.json");
            _playbackConfigFilePath = Path.Combine(appFolderPath, "playback_config.json");
            
            // 加载播放列表数据
            LoadPlaylists();
            LoadPlaylistContents();
            
            // 加载播放配置
            LoadPlaybackConfig();
            
            // 订阅 FavoritesService 的 DataChanged 事件，以便在数据变化时自动刷新 UI
            _favoritesService.DataChanged += FavoritesService_DataChanged;
            
            LoadMonitors();
            LoadCategories();
            LoadGroups();
            _directorySettings = _classificationStore.ReadDirectorySettings();
        }
        
        private void FavoritesService_DataChanged(object? sender, Services.DataChangedEventArgs e)
        {
            // 根据数据类型执行相应的刷新操作
            if (e.DataType == "groups")
            {
                LoadGroups();
                FilterWallpapers(forceNotify: true);
            }
            else if (e.DataType == "categories")
            {
                LoadCategories();
                FilterWallpapers(forceNotify: true);
            }
            else if (e.DataType == "favorites")
            {
                FilterWallpapers(forceNotify: true);
            }
            else if (e.DataType == "metadata")
            {
                FilterWallpapers(forceNotify: true);
            }
        }

        public Task LoadWallpapersAsync() => LoadWallpapersAsync(checkNewSubscriptions: false);

        internal async Task<int> CheckNewSubscriptionsAsync()
        {
            int added = await LoadWallpapersAsync(checkNewSubscriptions: true);
            if (ClassificationReviewNotice is { } message) throw new InvalidOperationException(message);
            return added;
        }

        private async Task<int> LoadWallpapersAsync(bool checkNewSubscriptions)
        {
            await _wallpaperLoad.WaitAsync();
            if (!checkNewSubscriptions) IsLoading = true;
            try
            {
                var loaded = checkNewSubscriptions ? _wallpapers.Where(wallpaper => wallpaper.ProjectJsonPath is not null)
                    .ToDictionary(wallpaper => wallpaper.ProjectJsonPath!, StringComparer.OrdinalIgnoreCase) : null;
                bool loadStatsCache = !_workshopStatsCacheLoaded;
                var (libraryPaths, foundLibrary, allWallpapers, cachedStats) = await Task.Run(() =>
                {
                    // Warm deferred index/cache stores off the UI thread alongside Steam library scanning.
                    _visualStyleIndex.EnsureLoaded();
                    _themeOverrideStore.EnsureLoaded();
                    _themeCacheStore.EnsureLoaded();

                    var statsFromDisk = loadStatsCache ? WorkshopSubscriptions.ReadStatsCache(LocalDataPaths.ProfileDirectory) : null;
                    var libraries = _steamLibraryService.GetAllSteamLibraryPaths();
                    bool found = false;
                    var scanned = new List<WallpaperInfo>();
                    var scanCache = WallpaperScanCache.Load(LocalDataPaths.ProfileDirectory);
                    foreach (string library in libraries)
                    {
                        string steamApps = Path.Combine(library, "steamapps");
                        string workshop = Path.Combine(steamApps, "workshop", "content", "431960");
                        if (Directory.Exists(workshop))
                        {
                            found = true;
                            scanned.AddRange(_wallpaperService.ScanWallpapers(workshop, loaded, scanCache));
                        }
                        else if (File.Exists(Path.Combine(steamApps, "appmanifest_431960.acf")))
                        {
                            found = true;
                        }
                    }
                    if (found)
                    {
                        var active = scanned.Select(w => w.ProjectJsonPath).OfType<string>()
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);
                        scanCache.Prune(active);
                        scanCache.SaveIfDirty();
                    }
                    return (libraries, found, scanned, statsFromDisk);
                });

                if (cachedStats is not null)
                {
                    _workshopStatsCacheLoaded = true;
                    if (_workshopStats.Count == 0 && cachedStats.Count > 0)
                        _workshopStats = cachedStats;
                }

                if (!foundLibrary)
                {
                    _hasDetectedSteamLibrary = false;
                    if (checkNewSubscriptions) throw new InvalidOperationException(UiText.Get("未找到 Wallpaper Engine 的 Steam 工坊资料库。"));
                    Console.WriteLine("Error: Could not find the Wallpaper Engine workshop library.");
                    _wallpapers = new List<WallpaperInfo>();
                    _wallpapersSnapshot = [];
                    SelectedWallpaper = null;
                    _workshopSnapshotReady = false;
                    _classificationIndex = null;
                    _reviewLibrary.Clear();
                    _removedWorkshopProjects.Clear();
                    _temporarilyHiddenIds.Clear();
                    UndoManager.Clear();
                    OnPropertyChanged(nameof(PendingReviewCount));
                    FilterWallpapers(forceNotify: true);
                    return 0;
                }
                _hasDetectedSteamLibrary = true;
                if (!checkNewSubscriptions)
                {
                    _removedWorkshopProjects.Clear();
                    _temporarilyHiddenIds.Clear();
                    UndoManager.Clear();
                }
                else if (_removedWorkshopProjects.Count > 0)
                {
                    var scannedPaths = allWallpapers.Select(wallpaper => wallpaper.ProjectJsonPath).OfType<string>()
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    _removedWorkshopProjects.RemoveWhere(path => !scannedPaths.Contains(path) && !File.Exists(path));
                    allWallpapers.RemoveAll(wallpaper => wallpaper.ProjectJsonPath is { } path
                        && _removedWorkshopProjects.Contains(path));
                }
                if (checkNewSubscriptions && _classificationIndex is not null && allWallpapers.SequenceEqual(_wallpapers))
                    return RefreshClassificationReviews(includeNewSubscriptions: true);
                IsLoading = true;

                // 批量加载收藏/分类/元数据，避免在循环内逐项调用 IsFavorite/GetCategory/GetAlias 等
                // 这些方法每次都会重新读取 favorites.json / categories.json / metadata.json，
                // 1000 张壁纸原会触发 5000 次磁盘 I/O
                var favoritesSet = _favoritesService.GetFavoritesSet();
                var categoryMap = _favoritesService.GetAllCategoryMap();
                var metadataMap = _favoritesService.GetAllMetadataMap();

                foreach (var wallpaper in allWallpapers)
                {
                    if (wallpaper.ProjectJsonPath is not { Length: > 0 } path)
                    {
                        wallpaper.IsFavorite = false;
                        wallpaper.Category = "All";
                        continue;
                    }
                    string reference = WorkshopWallpaperReference.ForWallpaper(wallpaper);
                    wallpaper.IsFavorite = favoritesSet.Contains(path) || favoritesSet.Contains(reference);
                    wallpaper.Category = categoryMap.GetValueOrDefault(path) ?? categoryMap.GetValueOrDefault(reference) ?? "All";

                    if (metadataMap.TryGetValue(path, out var meta) || metadataMap.TryGetValue(reference, out meta))
                    {
                        wallpaper.Alias = meta.Alias;
                        wallpaper.DisplayNameOverride = meta.DisplayNameOverride;
                        (wallpaper.RefinedRating, wallpaper.RatingSource) = meta.ResolveRefinedRating();
                        wallpaper.Groups = meta.Groups != null ? new List<string>(meta.Groups) : null;
                    }
                    else
                    {
                        wallpaper.Alias = null;
                        wallpaper.DisplayNameOverride = null;
                        wallpaper.RefinedRating = null;
                        wallpaper.RatingSource = null;
                        wallpaper.Groups = null;
                    }
                }

                // Deduplicate wallpapers by ProjectJsonPath, prefer entries that have a PreviewPath set
                var deduped = allWallpapers
                    .Where(w => !string.IsNullOrEmpty(w.ProjectJsonPath))
                    .GroupBy(w => System.IO.Path.GetFullPath(w.ProjectJsonPath!).TrimEnd(System.IO.Path.DirectorySeparatorChar).ToLowerInvariant())
                    .Select(g =>
                    {
                        // Choose the best candidate from the group using multiple heuristics:
                        // 1) has PreviewPath (preferred)
                        // 2) has ThemeColor
                        // 3) longer Title
                        var best = g
                            .OrderByDescending(w => !string.IsNullOrEmpty(w.PreviewPath) ? 1 : 0)
                            .ThenByDescending(w => !string.IsNullOrEmpty(w.ThemeColor) ? 1 : 0)
                            .ThenByDescending(w => (w.Title?.Length ?? 0))
                            .First();

                        if (g.Count() > 1)
                        {
                            var fullPath = System.IO.Path.GetFullPath(best.ProjectJsonPath!);
                            Console.WriteLine($"ScanWallpapers: merged {g.Count()} entries for {fullPath}; chosen hasPreview={( !string.IsNullOrEmpty(best.PreviewPath) ? "yes" : "no" )}");
                        }

                        return best;
                    })
                    .ToList();

                // Log if duplicates were removed to help diagnose machines with duplicate entries
                if (deduped.Count < allWallpapers.Count)
                {
                    Console.WriteLine($"ScanWallpapers: removed {allWallpapers.Count - deduped.Count} duplicate wallpaper entries.");
                }

                // Include any wallpapers that somehow lack a ProjectJsonPath (preserve original order)
                deduped.AddRange(allWallpapers.Where(w => string.IsNullOrEmpty(w.ProjectJsonPath)));

                _wallpapers = deduped;
                _wallpapersSnapshot = deduped.ToArray();
                SeedDiskSizesFromScan(deduped);
                _workshopSnapshotReady = true;
                ReattachPlaylistWallpapers();
                ResumePendingPlaybackIfNeeded();
                await InitializeClassificationAsync(libraryPaths);
                FilterWallpapers();
                int reviewCount = RefreshClassificationReviews(includeNewSubscriptions: true);
                if (!checkNewSubscriptions && MemoryTrimHelper.ActiveHeavyWindowCount == 0)
                    MemoryTrimHelper.ScheduleTrim(compactLoh: true, debounceMs: 4000, gentle: true);
                return reviewCount;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error loading wallpapers: {ex.Message}");
                if (checkNewSubscriptions) throw;
                return 0;
            }
            finally
            {
                IsLoading = false;
                _wallpaperLoad.Release();
            }
        }

        public void LoadMonitors()
        {
            Monitors = _monitorService.GetAllMonitors();
        }

        public void LoadCategories()
        {
            var categories = _favoritesService.GetCategories();
            categories.Insert(0, "All");
            categories.Insert(1, "Favorites");
            Categories = categories;
        }

        // Manual groups and content rating
        private List<string> _groups = new List<string>();
        private WallpaperRatingFilter _ageRatings = WallpaperRatingFilter.All;
        private bool _generalSceneryOnly;

        // 播放列表相关
        private List<string> _playlists = new List<string>();
        private Dictionary<string, List<WallpaperInfo>> _playlistContents = new Dictionary<string, List<WallpaperInfo>>();
        private Microsoft.UI.Xaml.DispatcherTimer? _playlistTimer;
        private string? _currentPlayingPlaylist;
        private int _currentPlaylistIndex = 0;
        private string _playOrder = "Sequential";
        private int _playInterval = 300; // 默认 5 分钟
        private bool _isPlaying = false;
        private bool _pendingResumePlayback;
        private bool _isTemporarySlideshow;
        private List<WallpaperInfo>? _temporarySlideshowItems;
        private readonly Classification.FilteredShuffleBag _quickRandomBag = new();
        private readonly Classification.FilteredShuffleBag _slideshowShuffleBag = new();
        private readonly string _playlistsFilePath;
        private readonly string _playlistContentsFilePath;
        private readonly string _playbackConfigFilePath;

        public List<string> Playlists
        {
            get => _playlists;
            set => SetProperty(ref _playlists, value);
        }

        // 播放状态相关属性
        public bool IsPlaying
        {
            get => _isPlaying;
            set => SetProperty(ref _isPlaying, value);
        }

        public string? CurrentPlayingPlaylist
        {
            get => _currentPlayingPlaylist;
            set => SetProperty(ref _currentPlayingPlaylist, value);
        }

        public int PlayInterval
        {
            get => _playInterval;
            set => SetProperty(ref _playInterval, value);
        }

        public string PlayOrder
        {
            get => _playOrder;
            set => SetProperty(ref _playOrder, value);
        }

        public List<string> Groups
        {
            get => _groups;
            set => SetProperty(ref _groups, value);
        }

        internal WallpaperRatingFilter AgeRatings
        {
            get => _ageRatings;
            set
            {
                if (SetProperty(ref _ageRatings, value)) FilterWallpapers();
            }
        }

        internal bool GeneralSceneryOnly
        {
            get => _generalSceneryOnly;
            set
            {
                if (SetProperty(ref _generalSceneryOnly, value)) FilterWallpapers();
            }
        }

        public void LoadGroups()
        {
            var groups = _favoritesService.GetAllGroups();
            groups.Sort();
            groups.Insert(0, "All");
            Groups = groups;
        }

        // Convenience methods for other components to trigger refreshes after metadata changes
        public void RefreshGroupsAndFilter()
        {
            LoadGroups();
            FilterWallpapers(forceNotify: true);
        }

        public void RefreshFilters()
        {
            FilterWallpapers(forceNotify: true);
        }

        public async Task RefreshWallpapers()
        {
            await LoadWallpapersAsync();
        }

        public void DeleteGroup(string groupName)
        {
            if (groupName == "All" || groupName == "Favorites")
                return;

            _favoritesService.RemoveGroup(groupName);
            foreach (var wallpaper in _wallpapers)
            {
                if (wallpaper.Groups is { } assigned && assigned.RemoveAll(group => group == groupName) > 0 && assigned.Count == 0)
                    wallpaper.Groups = null;
            }

            RefreshGroupsAndFilter();
        }

        public void AddGroup(string groupName)
        {
            string trimmed = (groupName ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(trimmed)
                && !string.Equals(trimmed, "All", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(trimmed, "Favorites", StringComparison.OrdinalIgnoreCase))
            {
                _favoritesService.AddGroup(trimmed);
                LoadGroups();
                FilterWallpapers(forceNotify: true);
            }
        }

        public void SwitchWallpaper(int monitorIndex = -1)
        {
            if (SelectedWallpaper != null && !string.IsNullOrEmpty(SelectedWallpaper.ProjectJsonPath))
            {
                _wallpaperService.SwitchWallpaper(SelectedWallpaper.ProjectJsonPath, monitorIndex);
            }
        }

        public void ToggleFavorite(WallpaperInfo wallpaper)
        {
            if (wallpaper != null && !string.IsNullOrEmpty(wallpaper.ProjectJsonPath))
            {
                if (wallpaper.IsFavorite)
                {
                    wallpaper.IsFavorite = false;
                    _favoritesService.RemoveFavorite(wallpaper.ProjectJsonPath);
                }
                else
                {
                    wallpaper.IsFavorite = true;
                    _favoritesService.AddFavorite(wallpaper.ProjectJsonPath);
                }
            }
        }

        private void UpdateAccentColor(string schemeColor)
        {
            try
            {
                var color = _colorService.ParseSchemeColor(schemeColor);
                _colorService.UpdateAccentColor(color);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error updating accent color: {ex.Message}");
            }
        }

        internal IReadOnlySet<ulong>? WorkshopFavoriteFilter { get; private set; }

        internal void SetWorkshopFavoriteFilter(IReadOnlySet<ulong>? ids)
        {
            if (ReferenceEquals(WorkshopFavoriteFilter, ids)) return;
            WorkshopFavoriteFilter = ids;
            FilterWallpapers();
        }

        internal void FilterWallpapers(bool forceNotify = false)
        {
            var next = FilterWallpapersSinglePass();
            bool sameRef = ReferenceEquals(_filteredWallpapers, next);
            Wallpapers = next;
            if (sameRef && forceNotify)
                OnPropertyChanged(nameof(Wallpapers));
        }

        internal bool MatchesContentRating(WallpaperInfo wallpaper) => AgeRatings.Allows(wallpaper.EffectiveArchiveRating);

        internal (int Safe, int Mild, int Nsfw, int Adult, int Unknown, int RefinedCount) GetArchiveRatingCounts()
        {
            int safe = 0, mild = 0, nsfw = 0, adult = 0, unknown = 0, refined = 0;
            for (int i = 0; i < _wallpapers.Count; i++)
            {
                var wp = _wallpapers[i];
                if (wp.IsRatingRefined) refined++;
                switch (wp.EffectiveArchiveRating)
                {
                    case ArchiveRating.Safe: safe++; break;
                    case ArchiveRating.Mild: mild++; break;
                    case ArchiveRating.Nsfw: nsfw++; break;
                    case ArchiveRating.Adult: adult++; break;
                    default: unknown++; break;
                }
            }
            return (safe, mild, nsfw, adult, unknown, refined);
        }

        internal bool MatchesGeneralScenery(WallpaperInfo wallpaper) =>
            wallpaper.EffectiveArchiveRating == ArchiveRating.Safe && wallpaper.ProjectJsonPath is { } path
            && _classificationIndex?.GetTags(path).Any(tag => tag.Key.Kind == Classification.FacetKind.Scenery) == true;

        protected bool SetProperty<T>(ref T storage, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(storage, value))
            {
                return false;
            }

            storage = value;
            OnPropertyChanged(propertyName);
            return true;
        }

        protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        // 播放列表相关方法
        public void AddPlaylist(string playlistName)
        {
            if (!string.IsNullOrWhiteSpace(playlistName) && !_playlists.Contains(playlistName))
            {
                _playlists.Add(playlistName);
                _playlistContents[playlistName] = new List<WallpaperInfo>();
                SavePlaylists();
                SavePlaylistContents();
                OnPropertyChanged(nameof(Playlists));
            }
        }

        public void LoadPlaylists()
        {
            try
            {
                var playlists = Classification.ClassificationStore.ReadJsonWithPreviousFallback(
                    _playlistsFilePath,
                    Classification.DefaultCompactJsonContext.Default.ListString);
                if (playlists != null)
                {
                    _playlists = playlists;
                    OnPropertyChanged(nameof(Playlists));
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error loading playlists: {ex.Message}");
            }
        }

        public void LoadPlaylistContents()
        {
            try
            {
                var playlistContents = Classification.ClassificationStore.ReadJsonWithPreviousFallback(
                    _playlistContentsFilePath,
                    Classification.DefaultCompactJsonContext.Default.DictionaryStringListWallpaperInfo);
                if (playlistContents != null)
                {
                    _playlistContents = playlistContents;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error loading playlist contents: {ex.Message}");
            }
        }

        private void SavePlaylists()
        {
            try
            {
                string json = JsonSerializer.Serialize(_playlists, Classification.DefaultCompactJsonContext.Default.ListString);
                Classification.ClassificationStore.WriteAtomic(_playlistsFilePath, json, keepBackup: true);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error saving playlists: {ex.Message}");
            }
        }

        private void SavePlaylistContents()
        {
            try
            {
                string json = JsonSerializer.Serialize(_playlistContents, Classification.DefaultCompactJsonContext.Default.DictionaryStringListWallpaperInfo);
                Classification.ClassificationStore.WriteAtomic(_playlistContentsFilePath, json, keepBackup: true);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error saving playlist contents: {ex.Message}");
            }
        }

        public List<WallpaperInfo> GetPlaylistContent(string playlistName)
        {
            if (_playlistContents.TryGetValue(playlistName, out var content))
            {
                return content;
            }
            return new List<WallpaperInfo>();
        }

        internal (int Added, int AlreadyPresent) AddWallpapersToPlaylist(string playlistName,
            IReadOnlyList<WallpaperInfo> wallpapers, bool create)
        {
            bool exists = _playlists.Contains(playlistName, StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(playlistName) || create == exists)
                throw new InvalidOperationException(exists ? UiText.Get("此播放列表已存在。") : UiText.Get("找不到所选播放列表。"));

            var current = _playlistContents.GetValueOrDefault(playlistName) ?? [];
            var existing = current.ToHashSet();
            var selected = wallpapers.Distinct().ToArray();
            var additions = selected.Where(wallpaper => !existing.Contains(wallpaper)).ToArray();
            if (additions.Length == 0) return (0, selected.Length);

            var next = new Dictionary<string, List<WallpaperInfo>>(_playlistContents)
            {
                [playlistName] = [.. current, .. additions]
            };
            Classification.ClassificationStore.WriteAtomic(
                _playlistContentsFilePath,
                JsonSerializer.Serialize(next, Classification.DefaultCompactJsonContext.Default.DictionaryStringListWallpaperInfo),
                keepBackup: true);
            if (create)
            {
                var names = new List<string>(_playlists) { playlistName };
                Classification.ClassificationStore.WriteAtomic(
                    _playlistsFilePath,
                    JsonSerializer.Serialize(names, Classification.DefaultCompactJsonContext.Default.ListString),
                    keepBackup: true);
                _playlists = names;
            }
            _playlistContents = next;
            if (create) OnPropertyChanged(nameof(Playlists));
            return (additions.Length, selected.Length - additions.Length);
        }

        public void RemoveWallpaperFromPlaylist(WallpaperInfo wallpaper, string playlistName)
        {
            if (wallpaper != null && !string.IsNullOrWhiteSpace(playlistName) && _playlistContents.ContainsKey(playlistName))
            {
                _playlistContents[playlistName].Remove(wallpaper);
                SavePlaylistContents();
            }
        }

        public void SavePlaylistContent(string playlistName, List<WallpaperInfo> content)
        {
            if (!string.IsNullOrWhiteSpace(playlistName))
            {
                _playlistContents[playlistName] = content;
                SavePlaylistContents();
            }
        }

        public void DeletePlaylist(string playlistName)
        {
            if (!string.IsNullOrWhiteSpace(playlistName) && _playlists.Contains(playlistName))
            {
                // 如果要删除的是当前正在播放的播放列表，则停止播放
                if (_currentPlayingPlaylist == playlistName)
                {
                    StopPlaylistPlayback();
                }
                
                _playlists.Remove(playlistName);
                _playlistContents.Remove(playlistName);
                SavePlaylists();
                SavePlaylistContents();
                OnPropertyChanged(nameof(Playlists));
            }
        }

        public void RenamePlaylist(string oldName, string newName)
        {
            if (!string.IsNullOrWhiteSpace(oldName) && !string.IsNullOrWhiteSpace(newName) && oldName != newName)
            {
                int index = _playlists.IndexOf(oldName);
                if (index != -1 && !_playlists.Contains(newName))
                {
                    // 更新播放列表名称
                    _playlists[index] = newName;
                    
                    // 更新播放列表内容字典
                    if (_playlistContents.ContainsKey(oldName))
                    {
                        var content = _playlistContents[oldName];
                        _playlistContents.Remove(oldName);
                        _playlistContents[newName] = content;
                    }
                    
                    // 如果重命名的是当前正在播放的播放列表，则更新当前播放列表名称
                    if (_currentPlayingPlaylist == oldName)
                    {
                        _currentPlayingPlaylist = newName;
                        SavePlaybackConfig();
                    }
                    
                    SavePlaylists();
                    SavePlaylistContents();
                    OnPropertyChanged(nameof(Playlists));
                }
            }
        }

        internal WallpaperInfo? PickRandomWallpaper(IReadOnlyList<WallpaperInfo> scope, int monitorIndex = -1)
        {
            var chosen = _quickRandomBag.PickNext(scope);
            if (chosen?.ProjectJsonPath is { Length: > 0 } path)
            {
                SelectedWallpaper = chosen;
                _usageTracker?.MarkPendingSwitchSource(path, UsageSwitchSource.Random);
                _wallpaperService.SwitchWallpaper(path, monitorIndex);
                return chosen;
            }
            return null;
        }

        internal WallpaperUsageInsights? BuildUsageInsights(UsageRankBy rankBy = UsageRankBy.Composite) =>
            _usageTracker?.BuildInsights(_wallpapers, _classificationIndex, rankBy);

        internal bool StartTemporarySlideshow(string label, IReadOnlyList<WallpaperInfo> wallpapers, int intervalSeconds, string playOrder)
        {
            var items = wallpapers
                .Where(w => w?.ProjectJsonPath is { Length: > 0 } p && Path.IsPathFullyQualified(p) && File.Exists(p))
                .DistinctBy(w => w.ProjectJsonPath!, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (items.Count == 0) return false;

            StopPlaylistPlayback(save: false);
            _isTemporarySlideshow = true;
            _temporarySlideshowItems = items;
            _slideshowShuffleBag.Reset();
            _currentPlayingPlaylist = label;
            _playInterval = Math.Max(5, intervalSeconds);
            _playOrder = string.Equals(playOrder, "Random", StringComparison.OrdinalIgnoreCase) ? "Random" : "Sequential";
            _currentPlaylistIndex = 0;
            _isPlaying = true;
            _pendingResumePlayback = false;

            OnPropertyChanged(nameof(CurrentPlayingPlaylist));
            OnPropertyChanged(nameof(PlayInterval));
            OnPropertyChanged(nameof(PlayOrder));
            OnPropertyChanged(nameof(IsPlaying));

            _playlistTimer = new Microsoft.UI.Xaml.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(_playInterval)
            };
            _playlistTimer.Tick += PlaylistTimer_Tick;
            PlayNextWallpaper();
            if (!_isPlaying || _playlistTimer is null) return false;
            _playlistTimer.Start();
            return true;
        }

        public void StartPlaylistPlayback(string playlistName, int interval, string playOrder, int targetMonitorIndex = -1)
        {
            // 停止当前播放
            StopPlaylistPlayback(save: false);

            if (string.IsNullOrEmpty(playlistName) || !_playlistContents.TryGetValue(playlistName, out var list) || list.Count == 0)
            {
                SavePlaybackConfig();
                return;
            }

            // 设置当前播放列表
            _isTemporarySlideshow = false;
            _temporarySlideshowItems = null;
            _slideshowShuffleBag.Reset();
            _currentPlayingPlaylist = playlistName;
            _playInterval = Math.Max(5, interval);
            _playOrder = string.Equals(playOrder, "Random", StringComparison.OrdinalIgnoreCase) ? "Random" : "Sequential";
            SelectedMonitorIndex = targetMonitorIndex >= 0 ? targetMonitorIndex : -1;
            _currentPlaylistIndex = 0;
            _isPlaying = true;
            _pendingResumePlayback = false;

            // 通知 UI 更新
            OnPropertyChanged(nameof(CurrentPlayingPlaylist));
            OnPropertyChanged(nameof(PlayInterval));
            OnPropertyChanged(nameof(PlayOrder));
            OnPropertyChanged(nameof(IsPlaying));

            // 创建定时器
            _playlistTimer = new Microsoft.UI.Xaml.DispatcherTimer();
            _playlistTimer.Interval = TimeSpan.FromSeconds(_playInterval);
            _playlistTimer.Tick += PlaylistTimer_Tick;

            // 立即播放第一个壁纸
            PlayNextWallpaper();
            if (!_isPlaying || _playlistTimer is null) return;

            // 启动定时器
            _playlistTimer.Start();

            // 保存播放配置
            SavePlaybackConfig();
        }

        public void StopPlaylistPlayback() => StopPlaylistPlayback(save: !_isTemporarySlideshow);

        private void StopPlaylistPlayback(bool save)
        {
            bool wasTemp = _isTemporarySlideshow;
            _pendingResumePlayback = false;
            _isTemporarySlideshow = false;
            _temporarySlideshowItems = null;
            _slideshowShuffleBag.Reset();
            if (_playlistTimer != null)
            {
                _playlistTimer.Stop();
                _playlistTimer.Tick -= PlaylistTimer_Tick;
                _playlistTimer = null;
            }
            _currentPlayingPlaylist = null;
            _isPlaying = false;

            // 通知 UI 更新
            OnPropertyChanged(nameof(CurrentPlayingPlaylist));
            OnPropertyChanged(nameof(IsPlaying));

            // 保存播放配置（临时轮播不覆盖持久化配置）
            if (save && !wasTemp) SavePlaybackConfig();
        }

        private void PlaylistTimer_Tick(object? sender, object e)
        {
            PlayNextWallpaper();
        }

        internal bool PlayNextWallpaper()
        {
            List<WallpaperInfo>? playlist;
            if (_isTemporarySlideshow)
            {
                playlist = _temporarySlideshowItems;
            }
            else if (!string.IsNullOrEmpty(_currentPlayingPlaylist) && _playlistContents.TryGetValue(_currentPlayingPlaylist, out var savedList))
            {
                playlist = savedList;
            }
            else
            {
                StopPlaylistPlayback();
                return false;
            }

            if (playlist is null || playlist.Count == 0)
            {
                StopPlaylistPlayback();
                return false;
            }

            bool publicSafeOnly = GeneralSceneryOnly || AgeRatings == WallpaperRatingFilter.Everyone;
            IReadOnlyList<WallpaperInfo> eligible = publicSafeOnly
                ? WallpaperSwitchHistory.FilterAllowedWallpapers(
                    playlist,
                    publicSafeOnly: true,
                    sceneryPredicate: GeneralSceneryOnly ? MatchesGeneralScenery : null)
                : playlist;

            if (eligible.Count == 0)
            {
                // Public / Scenery mode active and no Safe wallpapers remain in this playlist:
                // skip this tick cleanly without switching to non-Safe art or wiping saved playback state.
                if (!publicSafeOnly)
                    StopPlaylistPlayback();
                return false;
            }

            WallpaperInfo? chosen = null;
            if (_playOrder == "Random")
            {
                chosen = _slideshowShuffleBag.PickNext(eligible);
            }
            else
            {
                int count = eligible.Count;
                for (int attempt = 0; attempt < count; attempt++)
                {
                    int idx = ((_currentPlaylistIndex % count) + count) % count;
                    _currentPlaylistIndex = (idx + 1) % count;
                    var candidate = eligible[idx];
                    if (candidate?.ProjectJsonPath is { Length: > 0 } p && Path.IsPathFullyQualified(p) && File.Exists(p))
                    {
                        chosen = candidate;
                        break;
                    }
                }
            }

            if (chosen?.ProjectJsonPath is { Length: > 0 } path)
            {
                _wallpaperService.SwitchWallpaper(path, SelectedMonitorIndex);
                return true;
            }
            if (!publicSafeOnly)
                StopPlaylistPlayback();
            return false;
        }

        private void ResumePendingPlaybackIfNeeded()
        {
            if (!_pendingResumePlayback) return;
            _pendingResumePlayback = false;
            if (!string.IsNullOrEmpty(_currentPlayingPlaylist) && _playlistContents.TryGetValue(_currentPlayingPlaylist, out var list) && list.Count > 0)
            {
                StartPlaylistPlayback(_currentPlayingPlaylist, _playInterval, _playOrder, SelectedMonitorIndex);
            }
            else
            {
                StopPlaylistPlayback(save: true);
            }
        }

        // 播放配置相关
        public void LoadPlaybackConfig()
        {
            try
            {
                var config = Classification.ClassificationStore.ReadJsonWithPreviousFallback(
                    _playbackConfigFilePath,
                    AppStoresDefaultJsonContext.Default.PlaybackConfig);
                if (config is null) return;

                _currentPlayingPlaylist = config.CurrentPlayingPlaylist;
                _playInterval = Math.Max(5, config.PlayInterval);
                _playOrder = string.Equals(config.PlayOrder, "Random", StringComparison.OrdinalIgnoreCase) ? "Random" : "Sequential";
                _selectedMonitorIndex = config.TargetMonitorIndex >= 0 ? config.TargetMonitorIndex : -1;
                _isPlaying = false;
                _pendingResumePlayback = config.IsPlaying
                    && !string.IsNullOrEmpty(_currentPlayingPlaylist)
                    && _playlistContents.ContainsKey(_currentPlayingPlaylist);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error loading playback config: {ex.Message}");
            }
        }

        public void SavePlaybackConfig()
        {
            try
            {
                var config = new PlaybackConfig
                {
                    CurrentPlayingPlaylist = _currentPlayingPlaylist,
                    PlayInterval = _playInterval,
                    PlayOrder = _playOrder,
                    IsPlaying = _isPlaying,
                    TargetMonitorIndex = _selectedMonitorIndex
                };

                string json = JsonSerializer.Serialize(config, AppStoresDefaultJsonContext.Indented.PlaybackConfig);
                Classification.ClassificationStore.WriteAtomic(_playbackConfigFilePath, json, keepBackup: true);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error saving playback config: {ex.Message}");
            }
        }

        // 批量操作相关方法
        public void AddWallpaperToGroup(WallpaperInfo wallpaper, string groupName)
        {
            if (wallpaper != null && !string.IsNullOrWhiteSpace(groupName) && !string.IsNullOrEmpty(wallpaper.ProjectJsonPath))
            {
                if (wallpaper.Groups == null)
                {
                    wallpaper.Groups = new List<string>();
                }
                
                if (!wallpaper.Groups.Contains(groupName))
                {
                    wallpaper.Groups.Add(groupName);
                    _favoritesService.AddGroupToWallpaper(wallpaper.ProjectJsonPath, groupName);
                }
            }
        }

        public int AddWallpapersToGroup(IEnumerable<WallpaperInfo> wallpapers, string groupName, bool recordUndo = true)
        {
            if (string.IsNullOrWhiteSpace(groupName)
                || string.Equals(groupName, "All", StringComparison.OrdinalIgnoreCase)
                || string.Equals(groupName, "Favorites", StringComparison.OrdinalIgnoreCase))
                return 0;

            var touched = new List<WallpaperInfo>();
            var paths = new List<string>();
            foreach (var wallpaper in wallpapers)
            {
                if (wallpaper is null || string.IsNullOrEmpty(wallpaper.ProjectJsonPath)) continue;
                wallpaper.Groups ??= new List<string>();
                if (!wallpaper.Groups.Contains(groupName))
                {
                    wallpaper.Groups.Add(groupName);
                    touched.Add(wallpaper);
                    paths.Add(wallpaper.ProjectJsonPath);
                }
            }
            if (paths.Count > 0)
            {
                _favoritesService.AddGroupToWallpapers(paths, groupName);
                if (recordUndo)
                {
                    var snapshot = touched.ToArray();
                    UndoManager.Push(UiText.Format($"加入分组「{groupName}」（{snapshot.Length:N0} 张）"), () =>
                    {
                        RemoveWallpapersFromGroup(snapshot, groupName, recordUndo: false);
                        RefreshGroupsAndFilter();
                    }, WallArchivist.Classification.UndoEffects.GridStructure);
                }
            }
            return paths.Count;
        }

        public int RemoveWallpapersFromGroup(IEnumerable<WallpaperInfo> wallpapers, string groupName, bool recordUndo = true)
        {
            if (string.IsNullOrWhiteSpace(groupName)) return 0;
            var touched = new List<WallpaperInfo>();
            var paths = new List<string>();
            foreach (var wallpaper in wallpapers)
            {
                if (wallpaper is null || string.IsNullOrEmpty(wallpaper.ProjectJsonPath) || wallpaper.Groups is null) continue;
                if (wallpaper.Groups.Remove(groupName))
                {
                    if (wallpaper.Groups.Count == 0) wallpaper.Groups = null;
                    touched.Add(wallpaper);
                    paths.Add(wallpaper.ProjectJsonPath);
                }
            }
            if (paths.Count > 0)
            {
                _favoritesService.RemoveGroupFromWallpapers(paths, groupName);
                if (recordUndo)
                {
                    var snapshot = touched.ToArray();
                    UndoManager.Push(UiText.Format($"移出分组「{groupName}」（{snapshot.Length:N0} 张）"), () =>
                    {
                        AddWallpapersToGroup(snapshot, groupName, recordUndo: false);
                        RefreshGroupsAndFilter();
                    }, WallArchivist.Classification.UndoEffects.GridStructure);
                }
            }
            return paths.Count;
        }

        public int SetWallpapersR18(IEnumerable<WallpaperInfo> wallpapers, bool isR18, bool recordUndo = true) =>
            SetWallpapersArchiveRating(
                wallpapers,
                isR18 ? ArchiveRating.Adult : null,
                isR18 ? RatingSource.Manual : null,
                recordUndo);

        internal int SetWallpapersArchiveRating(
            IEnumerable<WallpaperInfo> wallpapers,
            ArchiveRating? refinedRating,
            RatingSource? source = RatingSource.Manual,
            bool recordUndo = true)
        {
            ArchiveRating? normalizedRating = refinedRating is { } r && r != ArchiveRating.Unknown && Enum.IsDefined(r) ? r : null;
            RatingSource? normalizedSource = normalizedRating is null ? null : (source ?? RatingSource.Manual);

            var snapshot = new List<(WallpaperInfo Wallpaper, ArchiveRating? PreviousRating, RatingSource? PreviousSource)>();
            var changes = new List<(string ProjectJsonPath, ArchiveRating? Rating, RatingSource? Source)>();
            foreach (var wallpaper in wallpapers)
            {
                if (wallpaper is null || string.IsNullOrEmpty(wallpaper.ProjectJsonPath)) continue;
                if (wallpaper.RefinedRating == normalizedRating && wallpaper.RatingSource == normalizedSource) continue;
                snapshot.Add((wallpaper, wallpaper.RefinedRating, wallpaper.RatingSource));
                changes.Add((wallpaper.ProjectJsonPath, normalizedRating, normalizedSource));
            }
            if (changes.Count == 0) return 0;

            ApplyPersistedRatingChanges(changes, snapshot, normalizedRating, normalizedSource);

            if (recordUndo)
            {
                var captured = snapshot.ToArray();
                string desc = normalizedRating is { } target
                    ? UiText.Format($"设置分级为「{RatingLabels.Name(target)}」（{captured.Length:N0} 张）")
                    : UiText.Format($"恢复工坊原分级（{captured.Length:N0} 张）");
                UndoManager.Push(desc, () => RestoreArchiveRatingSnapshot(captured));
            }
            return changes.Count;
        }

        internal int SetWallpapersArchiveRatingTier(
            IEnumerable<WallpaperInfo> wallpapers,
            RatingTier tier,
            RatingSource source = RatingSource.Manual,
            bool recordUndo = true)
        {
            var snapshot = new List<(WallpaperInfo Wallpaper, ArchiveRating? PreviousRating, RatingSource? PreviousSource)>();
            var changes = new List<(string ProjectJsonPath, ArchiveRating? Rating, RatingSource? Source)>();
            var resolvedTargets = new List<(WallpaperInfo Wallpaper, ArchiveRating? NextRating, RatingSource? NextSource)>();
            foreach (var wallpaper in wallpapers)
            {
                if (wallpaper is null || string.IsNullOrEmpty(wallpaper.ProjectJsonPath)) continue;
                var resolved = RatingLabels.ResolveAssignment(wallpaper.EffectiveArchiveRating, tier);
                ArchiveRating? nextRating = resolved != ArchiveRating.Unknown && Enum.IsDefined(resolved) ? resolved : null;
                RatingSource? nextSource = nextRating is null ? null : source;
                if (wallpaper.RefinedRating == nextRating && wallpaper.RatingSource == nextSource) continue;
                snapshot.Add((wallpaper, wallpaper.RefinedRating, wallpaper.RatingSource));
                changes.Add((wallpaper.ProjectJsonPath, nextRating, nextSource));
                resolvedTargets.Add((wallpaper, nextRating, nextSource));
            }
            if (changes.Count == 0) return 0;

            _favoritesService.SetRefinedRatingBatch(changes);
            foreach (var (wp, nextRating, nextSource) in resolvedTargets)
            {
                wp.RefinedRating = nextRating;
                wp.RatingSource = nextSource;
                UpdateHistoryRating(wp);
                if (wp.ProjectJsonPath is { } path)
                    _classificationIndex?.UpdateRatingTag(path, wp.EffectiveArchiveRating, WallpaperContentRatings.FormatOriginNote(wp));
            }
            FilterWallpapers(forceNotify: true);

            if (recordUndo)
            {
                var captured = snapshot.ToArray();
                string desc = UiText.Format($"设置分级为「{tier.Label}」（{captured.Length:N0} 张）");
                UndoManager.Push(desc, () => RestoreArchiveRatingSnapshot(captured));
            }
            return changes.Count;
        }

        internal void RefreshRatingFacetLabels()
        {
            _classificationIndex?.RefreshRatingLabels();
        }

        private void RestoreArchiveRatingSnapshot(
            (WallpaperInfo Wallpaper, ArchiveRating? PreviousRating, RatingSource? PreviousSource)[] snapshot)
        {
            if (snapshot.Length == 0) return;
            var changes = new List<(string ProjectJsonPath, ArchiveRating? Rating, RatingSource? Source)>(snapshot.Length);
            foreach (var (wallpaper, prevRating, prevSource) in snapshot)
            {
                if (string.IsNullOrEmpty(wallpaper.ProjectJsonPath)) continue;
                changes.Add((wallpaper.ProjectJsonPath, prevRating, prevSource));
            }
            if (changes.Count == 0) return;
            _favoritesService.SetRefinedRatingBatch(changes);
            foreach (var (wallpaper, prevRating, prevSource) in snapshot)
            {
                if (string.IsNullOrEmpty(wallpaper.ProjectJsonPath)) continue;
                wallpaper.RefinedRating = prevRating;
                wallpaper.RatingSource = prevSource;
                UpdateHistoryRating(wallpaper);
                _classificationIndex?.UpdateRatingTag(wallpaper.ProjectJsonPath, wallpaper.EffectiveArchiveRating, WallpaperContentRatings.FormatOriginNote(wallpaper));
            }
            FilterWallpapers(forceNotify: true);
        }

        private void ApplyPersistedRatingChanges(
            List<(string ProjectJsonPath, ArchiveRating? Rating, RatingSource? Source)> changes,
            List<(WallpaperInfo Wallpaper, ArchiveRating? PreviousRating, RatingSource? PreviousSource)> snapshot,
            ArchiveRating? newRating,
            RatingSource? newSource)
        {
            _favoritesService.SetRefinedRatingBatch(changes);
            foreach (var (wp, _, _) in snapshot)
            {
                wp.RefinedRating = newRating;
                wp.RatingSource = newSource;
                UpdateHistoryRating(wp);
                if (wp.ProjectJsonPath is { } path)
                    _classificationIndex?.UpdateRatingTag(path, wp.EffectiveArchiveRating, WallpaperContentRatings.FormatOriginNote(wp));
            }
            FilterWallpapers(forceNotify: true);
        }

        public int RemoveWallpapers(IEnumerable<WallpaperInfo> wallpapers, bool temporaryHide = false)
        {
            var selected = wallpapers.ToHashSet();
            var removedItems = _wallpapers.Where(selected.Contains).ToArray();
            int removed = _wallpapers.RemoveAll(selected.Contains);
            if (removed > 0)
            {
                _wallpapersSnapshot = _wallpapers.ToArray();
                if (SelectedWallpaper is not null && selected.Contains(SelectedWallpaper))
                    SelectedWallpaper = null;
                if (temporaryHide)
                {
                    var hiddenIds = removedItems.Select(w => w.WorkshopId).OfType<string>().ToArray();
                    var hiddenPaths = removedItems.Select(w => w.ProjectJsonPath).OfType<string>().ToArray();
                    _temporarilyHiddenIds.UnionWith(hiddenIds);
                    _removedWorkshopProjects.UnionWith(hiddenPaths);
                    UndoManager.Push(UiText.Format($"暂时隐藏 {removed:N0} 张壁纸"), () =>
                    {
                        var existing = _wallpapers.ToHashSet();
                        foreach (var item in removedItems)
                            if (existing.Add(item)) _wallpapers.Add(item);
                        _wallpapersSnapshot = _wallpapers.ToArray();
                        _temporarilyHiddenIds.ExceptWith(hiddenIds);
                        _removedWorkshopProjects.ExceptWith(hiddenPaths);
                        RefreshClassificationReviews();
                        FilterWallpapers(forceNotify: true);
                    }, WallArchivist.Classification.UndoEffects.GridStructure);
                }
                else
                {
                    // Keep recent unsubscriptions out of a new-subscription check.
                    _removedWorkshopProjects.UnionWith(removedItems.Select(wallpaper => wallpaper.ProjectJsonPath).OfType<string>());
                }
                RefreshClassificationReviews();
                FilterWallpapers(forceNotify: true);
            }
            return removed;
        }
    }
}
