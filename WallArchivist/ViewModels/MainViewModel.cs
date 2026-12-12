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
        private readonly SemaphoreSlim _wallpaperLoad = new(1);
        private readonly HashSet<string> _removedWorkshopProjects = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _temporarilyHiddenIds = new(StringComparer.Ordinal);
        private bool _workshopSnapshotReady;

        private List<WallpaperInfo> _wallpapers = new List<WallpaperInfo>();
        private List<WallpaperInfo> _filteredWallpapers = new List<WallpaperInfo>();
        private WallpaperInfo? _selectedWallpaper;
        private bool _isLoading = false;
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

        public MainViewModel(ISteamLibraryService steamLibraryService, IWallpaperService wallpaperService, IMonitorService monitorService, IColorService colorService, IFavoritesService favoritesService)
        {
            _steamLibraryService = steamLibraryService;
            _wallpaperService = wallpaperService;
            _monitorService = monitorService;
            _colorService = colorService;
            _favoritesService = favoritesService;
            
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
                FilterWallpapers();
            }
            else if (e.DataType == "categories")
            {
                LoadCategories();
                FilterWallpapers();
            }
            else if (e.DataType == "favorites")
            {
                FilterWallpapers();
            }
            else if (e.DataType == "metadata")
            {
                FilterWallpapers();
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
                var (libraryPaths, foundLibrary, allWallpapers) = await Task.Run(() =>
                {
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
                    return (libraries, found, scanned);
                });

                if (!foundLibrary)
                {
                    if (checkNewSubscriptions) throw new InvalidOperationException(UiText.Get("未找到 Wallpaper Engine 的 Steam 工坊资料库。"));
                    Console.WriteLine("Error: Could not find the Wallpaper Engine workshop library.");
                    return 0;
                }
                if (!checkNewSubscriptions)
                {
                    _removedWorkshopProjects.Clear();
                    _temporarilyHiddenIds.Clear();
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
                    string path = wallpaper.ProjectJsonPath!;
                    string reference = WorkshopWallpaperReference.ForWallpaper(wallpaper);
                    wallpaper.IsFavorite = favoritesSet.Contains(path) || favoritesSet.Contains(reference);
                    wallpaper.Category = categoryMap.GetValueOrDefault(path) ?? categoryMap.GetValueOrDefault(reference) ?? "All";

                    if (metadataMap.TryGetValue(path, out var meta) || metadataMap.TryGetValue(reference, out meta))
                    {
                        wallpaper.Alias = meta.Alias;
                        wallpaper.DisplayNameOverride = meta.DisplayNameOverride;
                        wallpaper.IsR18 = meta.IsR18;
                        wallpaper.Groups = meta.Groups != null ? new List<string>(meta.Groups) : null;
                    }
                    else
                    {
                        wallpaper.Alias = null;
                        wallpaper.DisplayNameOverride = null;
                        wallpaper.IsR18 = false;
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
                SeedDiskSizesFromScan(deduped);
                _workshopSnapshotReady = true;
                ReattachPlaylistWallpapers();
                await InitializeClassificationAsync(libraryPaths);
                FilterWallpapers();
                return checkNewSubscriptions ? RefreshClassificationReviews(includeNewSubscriptions: true) : 0;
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

        public enum R18FilterMode
        {
            All,        // 显示全部（包括R18）
            Hide,       // 不显示R18
            Only        // 只显示R18
        }

        // 播放列表相关
        private List<string> _playlists = new List<string>();
        private Dictionary<string, List<WallpaperInfo>> _playlistContents = new Dictionary<string, List<WallpaperInfo>>();
        private Microsoft.UI.Xaml.DispatcherTimer? _playlistTimer;
        private string? _currentPlayingPlaylist;
        private int _currentPlaylistIndex = 0;
        private string _playOrder = "Sequential";
        private int _playInterval = 300; // 默认 5 分钟
        private bool _isPlaying = false;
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

        public R18FilterMode R18Mode
        {
            get => AgeRatings == WallpaperRatingFilter.Mature ? R18FilterMode.Only
                : AgeRatings.Allows(WallpaperContentRating.Mature) ? R18FilterMode.All : R18FilterMode.Hide;
            set => AgeRatings = WallpaperContentRatings.FromLegacyFilter((int)value);
        }

        public bool ShowR18
        {
            get => AgeRatings.Allows(WallpaperContentRating.Mature);
            set => R18Mode = value ? R18FilterMode.All : R18FilterMode.Hide;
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
            FilterWallpapers();
        }

        public void RefreshFilters()
        {
            FilterWallpapers();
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
            if (!string.IsNullOrWhiteSpace(groupName))
            {
                _favoritesService.AddGroup(groupName);
                LoadGroups();
                FilterWallpapers();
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
                    _favoritesService.RemoveFavorite(wallpaper.ProjectJsonPath);
                    wallpaper.IsFavorite = false;
                }
                else
                {
                    _favoritesService.AddFavorite(wallpaper.ProjectJsonPath);
                    wallpaper.IsFavorite = true;
                }
                FilterWallpapers();
            }
        }

        public void SetCategory(WallpaperInfo wallpaper, string category)
        {
            if (wallpaper != null && !string.IsNullOrEmpty(wallpaper.ProjectJsonPath))
            {
                _favoritesService.SetCategory(wallpaper.ProjectJsonPath, category);
                wallpaper.Category = category;
                LoadCategories();
                FilterWallpapers();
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

        private void FilterWallpapers()
        {
            if (GeneralSceneryOnly)
            {
                Wallpapers = FilterByClassification(_wallpapers.Where(MatchesGeneralScenery).ToList(), useFolderFilters: false);
                return;
            }

            var filtered = _wallpapers;

            // Filter by category
            if (SelectedCategory == "Favorites")
            {
                filtered = filtered.Where(w => w.IsFavorite).ToList();
            }
            else if (SelectedCategory != "All")
            {
                filtered = filtered.Where(w => w.Category == SelectedCategory).ToList();
            }

            if (WorkshopFavoriteFilter is { } favorites)
                filtered = filtered.Where(w => favorites.Contains(WorkshopSubscriptions.IdOf(w))).ToList();

            if (AgeRatings != WallpaperRatingFilter.All)
                filtered = filtered.Where(MatchesContentRating).ToList();

            // Filter by search text
            filtered = FilterByClassification(filtered);

            Wallpapers = filtered;
        }

        internal bool MatchesContentRating(WallpaperInfo wallpaper) => AgeRatings.Allows(wallpaper.EffectiveRating);

        private bool MatchesGeneralScenery(WallpaperInfo wallpaper) =>
            wallpaper.EffectiveRating == WallpaperContentRating.Everyone && wallpaper.ProjectJsonPath is { } path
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
                if (File.Exists(_playlistsFilePath))
                {
                    string json = File.ReadAllText(_playlistsFilePath);
                    var playlists = JsonSerializer.Deserialize<List<string>>(json);
                    if (playlists != null)
                    {
                        _playlists = playlists;
                        OnPropertyChanged(nameof(Playlists));
                    }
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
                if (File.Exists(_playlistContentsFilePath))
                {
                    string json = File.ReadAllText(_playlistContentsFilePath);
                    var playlistContents = JsonSerializer.Deserialize<Dictionary<string, List<WallpaperInfo>>>(json);
                    if (playlistContents != null)
                    {
                        _playlistContents = playlistContents;
                    }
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
                string json = JsonSerializer.Serialize(_playlists);
                File.WriteAllText(_playlistsFilePath, json);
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
                string json = JsonSerializer.Serialize(_playlistContents);
                File.WriteAllText(_playlistContentsFilePath, json);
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

        public void AddWallpaperToPlaylist(WallpaperInfo wallpaper, string playlistName)
        {
            if (wallpaper != null && !string.IsNullOrWhiteSpace(playlistName))
            {
                if (!_playlistContents.ContainsKey(playlistName))
                {
                    _playlistContents[playlistName] = new List<WallpaperInfo>();
                }
                
                if (!_playlistContents[playlistName].Contains(wallpaper))
                {
                    _playlistContents[playlistName].Add(wallpaper);
                    SavePlaylistContents();
                }
            }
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
            Classification.ClassificationStore.WriteAtomic(_playlistContentsFilePath, JsonSerializer.Serialize(next));
            if (create)
            {
                var names = new List<string>(_playlists) { playlistName };
                Classification.ClassificationStore.WriteAtomic(_playlistsFilePath, JsonSerializer.Serialize(names));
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

        public void StartPlaylistPlayback(string playlistName, int interval, string playOrder)
        {
            // 停止当前播放
            StopPlaylistPlayback();

            // 设置当前播放列表
            _currentPlayingPlaylist = playlistName;
            _playInterval = interval;
            _playOrder = playOrder;
            _currentPlaylistIndex = 0;
            _isPlaying = true;

            // 通知 UI 更新
            OnPropertyChanged(nameof(CurrentPlayingPlaylist));
            OnPropertyChanged(nameof(PlayInterval));
            OnPropertyChanged(nameof(PlayOrder));
            OnPropertyChanged(nameof(IsPlaying));

            // 创建定时器
            _playlistTimer = new Microsoft.UI.Xaml.DispatcherTimer();
            _playlistTimer.Interval = TimeSpan.FromSeconds(interval);
            _playlistTimer.Tick += PlaylistTimer_Tick;

            // 立即播放第一个壁纸
            PlayNextWallpaper();

            // 启动定时器
            _playlistTimer.Start();

            // 保存播放配置
            SavePlaybackConfig();
        }

        public void StopPlaylistPlayback() => StopPlaylistPlayback(save: true);

        private void StopPlaylistPlayback(bool save)
        {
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

            // 保存播放配置
            if (save) SavePlaybackConfig();
        }

        private void PlaylistTimer_Tick(object sender, object e)
        {
            PlayNextWallpaper();
        }

        private void PlayNextWallpaper()
        {
            if (string.IsNullOrEmpty(_currentPlayingPlaylist) || !_playlistContents.ContainsKey(_currentPlayingPlaylist))
            {
                StopPlaylistPlayback();
                return;
            }

            var playlist = _playlistContents[_currentPlayingPlaylist];
            if (playlist.Count == 0)
            {
                StopPlaylistPlayback();
                return;
            }

            // 确定下一个要播放的壁纸索引
            int nextIndex;
            if (_playOrder == "Random")
            {
                // 随机播放
                Random random = new Random();
                nextIndex = random.Next(0, playlist.Count);
            }
            else
            {
                // 顺序播放
                nextIndex = _currentPlaylistIndex;
                _currentPlaylistIndex = (_currentPlaylistIndex + 1) % playlist.Count;
            }

            // 播放壁纸
            var wallpaper = playlist[nextIndex];
            if (wallpaper?.ProjectJsonPath is { } path && Path.IsPathFullyQualified(path) && File.Exists(path))
            {
                _wallpaperService.SwitchWallpaper(path);
            }
        }

        // 播放配置相关
        private class PlaybackConfig
        {
            public string? CurrentPlayingPlaylist { get; set; }
            public int PlayInterval { get; set; } = 300;
            public string PlayOrder { get; set; } = "Sequential";
            public bool IsPlaying { get; set; } = false;
        }

        public void LoadPlaybackConfig()
        {
            try
            {
                if (File.Exists(_playbackConfigFilePath))
                {
                    string json = File.ReadAllText(_playbackConfigFilePath);
                    var config = JsonSerializer.Deserialize<PlaybackConfig>(json);
                    if (config != null)
                    {
                        _currentPlayingPlaylist = config.CurrentPlayingPlaylist;
                        _playInterval = config.PlayInterval;
                        _playOrder = config.PlayOrder;
                        _isPlaying = config.IsPlaying;

                        // 如果配置中显示正在播放，则尝试恢复播放
                        if (_isPlaying && !string.IsNullOrEmpty(_currentPlayingPlaylist) && _playlistContents.ContainsKey(_currentPlayingPlaylist))
                        {
                            StartPlaylistPlayback(_currentPlayingPlaylist, _playInterval, _playOrder);
                        }
                    }
                }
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
                    IsPlaying = _isPlaying
                };

                string json = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(_playbackConfigFilePath, json);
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

        public int RemoveWallpapers(IEnumerable<WallpaperInfo> wallpapers, bool temporaryHide = false)
        {
            var selected = wallpapers.ToHashSet();
            int removed = _wallpapers.RemoveAll(selected.Contains);
            if (removed > 0)
            {
                if (temporaryHide) _temporarilyHiddenIds.UnionWith(selected.Select(w => w.WorkshopId).OfType<string>());
                // Keep hides and recent unsubscriptions out of a new-subscription check.
                _removedWorkshopProjects.UnionWith(selected.Select(wallpaper => wallpaper.ProjectJsonPath).OfType<string>());
                RefreshClassificationReviews();
                FilterWallpapers();
            }
            return removed;
        }
    }
}
