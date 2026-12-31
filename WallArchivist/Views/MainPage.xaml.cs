using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.UI.Windowing;
using System.Collections.ObjectModel;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using WallArchivist.Classification;
using WallArchivist.Services;
using WallArchivist.ViewModels;
using WallArchivist.Views;
using Windows.UI;
using Windows.Media.SpeechRecognition;

namespace WallArchivist.Views
{
    /// <summary>
    /// A simple page that can be used on its own or navigated to within a Frame.
    /// </summary>
    public partial class MainPage : Page
    {
        public MainViewModel ViewModel { get; } = null!;
        
        // UI elements
        private Button? _microphoneButton;
        private Grid? _batchToolbarContainer;
        private TextBlock? _playbackStatusText;

        private GridView? _wallpaperList;
        private ObservableCollection<WallpaperGalleryEntry>? _galleryItems;
        private readonly List<GalleryEntryStamp> _galleryStamps = [];
        private WallpaperGalleryEntry? _modeChangeAnchor;
        private WallpaperSetsView? _wallpaperSetsView;

        // Speech recognition
        private SpeechRecognizer? _speechRecognizer;
        private bool _isListening;
        private bool _isStartingSpeech;
        private DispatcherTimer? _silenceTimer;
        private bool _isStopping = false; // 防止重复停止导致的崩溃
        private const int SilenceTimeoutSeconds = 3; // 3秒无话自动停止

        private const double GalleryScrollbarWidth = 12;
        private const double MouseScrollThreshold = 6;

        // Scroll/drag support for wallpaper list
        private ScrollViewer? _wallpaperScrollViewer;
        private bool _isGridPointerPressed = false;
        private bool _isDraggingGallery;
        private double _pointerStartY = 0;
        private double _initialVerticalOffset = 0;

        // Inertia support
        private readonly System.Collections.Generic.List<(double Y, long Time)> _pointerHistory = new();
        private Microsoft.UI.Xaml.DispatcherTimer? _inertiaTimer;
        private double _inertiaVelocity = 0; // pixels per ms (positive -> scroll down)
        private const double InertiaFrictionPerTick = 0.94; // per 16ms tick multiplier
        private const double InertiaThreshold = 0.1; // px/ms threshold to start inertia

        // Search debounce timer
        private DispatcherTimer? _searchDebounceTimer;

        // Batch operation mode
        private bool _isBatchMode = false;
        private bool _isClosing;
        private bool _isUnloaded;
        private bool _shutdownStarted;
        private bool _weIconLoadStarted;
        private bool _restoringBatchSelection;
        private bool _galleryHasFolders;
        private bool _smokeScreenshotTriggered;
        private Action? _emptyRecoveryAction;
        private Action? _emptySecondaryRecoveryAction;

        internal bool CanTouchUi => !_isClosing && !_isUnloaded && !App.Current.IsExiting;

        public MainPage()
        {
            this.InitializeComponent();
            ViewModel = (MainViewModel)(App.Current.Services.GetService(typeof(MainViewModel)) ?? throw new InvalidOperationException("ViewModel cannot be null"));
            ViewModel.PropertyChanged += ViewModel_PropertyChanged;
            Loaded += MainPage_Loaded;
            Unloaded += MainPage_Unloaded;
            BuildUI();
            InitializeWallpaperConfigHooks();
            InitializeUiSoundHooks();
            InitializeRandomDeckHooks();
            InitializeQuickLookHooks();
            InitializeSwitchHistoryHooks();
            InitializeNowPlayingHooks();
            InitializeMainImageDropAndPaste();
            InitializeRailHints();
            InitializeSessionPersistence();
            UpdateClassificationNavigation();
        }

        private void MainPage_Unloaded(object sender, RoutedEventArgs e)
        {
            if (!_isClosing)
                CaptureSessionStateImmediate();
            _isUnloaded = true;
            BeginShutdown(appExiting: App.Current.IsExiting);
        }

        internal void BeginShutdown(bool appExiting)
        {
            _isClosing = true;
            if (_shutdownStarted)
            {
                if (appExiting && App.Current.Services.GetService(typeof(IImageCacheService)) is IImageCacheService cacheOnRepeat)
                    cacheOnRepeat.Shutdown();
                return;
            }
            _shutdownStarted = true;

            _galleryRefreshQueued = false;
            StopCoverTimers();
            ReleaseSessionPersistence();
            try { WallpaperList.LayoutUpdated -= RestoreGalleryPosition; } catch { }
            try { WallpaperList.ContainerContentChanging -= PrepareCard; } catch { }
            StopInertia();
            StopSilenceTimer();
            DisposeSpeechRecognizerOnUnload();
            _searchDebounceTimer?.Stop();
            StopFollowingWallpaper();
            ReleaseHeaderCollapse();
            DisposeMainTourOnUnload();
            ReleaseWallpaperConfigHooks();
            ReleaseUiSoundHooks();
            ReleaseRandomDeckHooks();
            ReleaseQuickLookHooks();
            ReleaseSwitchHistoryHooks();
            ReleaseNowPlayingHooks();
            ReleaseMainImageDropAndPaste();
            ReleaseRailHints();
            ReleaseTextReadability();
            ReleaseTagOrganizer();

            ThemeService.Active.ThemeChanged -= AppearanceChanged;
            RatingLabels.ModeChanged -= OnRatingModeChanged;
            App.Current.WindowModeChanging -= RememberGalleryPosition;
            App.Current.WindowModeChanged -= UpdateAfterWindowModeChange;
            try
            {
                if (App.Current.MainWindow?.AppWindow is { } appWindow)
                    appWindow.Changed -= WindowVisibilityChanged;
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ObjectDisposedException)
            {
                System.Diagnostics.Debug.WriteLine($"MainPage_Unloaded AppWindow detach skipped: {ex.Message}");
            }
            ViewModel.PropertyChanged -= ViewModel_PropertyChanged;

            // Cancel all in-flight thumbnail decodes and unbind active Image.Source / Composition layers
            // BEFORE SystemBackdrop detachment, wall_glass.dll stop, or Window teardown.
            if (App.Current.Services.GetService(typeof(IImageCacheService)) is IImageCacheService imageCache)
            {
                if (appExiting) imageCache.Shutdown();
                else imageCache.SetPaused(true);
            }
            ClearRealizedGalleryImages();
            _galleryItems = null;
            _galleryStamps.Clear();
            try { WallpaperList.ItemsSource = null; }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ObjectDisposedException) { }
            _wallpaperSetsView?.ClearResourcesForShutdown();
            try { BrandMark.Source = null; }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ObjectDisposedException) { }
            try { OpenWallpaperEngineIcon.Source = null; }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ObjectDisposedException) { }
            _scene.SetSuspended(true);
            _railArt?.Release();
            ReleaseBackdropComposition();

            ShutdownWallpaperConfigWindow();
            ShutdownRandomDeckWindow();
            ShutdownStatsAndVaultWindow();
            ShutdownWorkshopBrowserWindow();
            ShutdownSimilarWallpapersWindow();
            ShutdownBilibiliHarvestWindow();
            ShutdownHdExportWindow();
            ActiveFilterChipsPanel?.Children.Clear();
            PinnedSavedViewsPanel?.Children.Clear();
        }

        private void ClearRealizedGalleryImages()
        {
            if (WallpaperList?.ItemsPanelRoot is not { } panel) return;
            foreach (var child in panel.Children)
            {
                if (child is GridViewItem { ContentTemplateRoot: WallpaperItem item })
                    item.ClearDisplayedImages();
            }
        }

        private void OnRatingModeChanged()
        {
            if (!CanTouchUi) return;
            ViewModel.NormalizeAgeRatingsForCurrentMode();
            ViewModel.RefreshRatingFacetLabels();
            RefreshAgeRatingFilters();
            RefreshQuickLookRatingLabel();
            UpdateUI(resetScroll: false);
            if (WallpaperList?.ItemsPanelRoot is { } panel)
            {
                foreach (var child in panel.Children)
                {
                    if (child is GridViewItem { ContentTemplateRoot: WallpaperItem item })
                        item.RefreshRatingBadge();
                }
            }
            if (_tagOrganizer.IsActive)
            {
                RefreshTagOrganizerBar();
                RefreshRealizedOrganizerCards();
            }
            _wallpaperSetsView?.RefreshRatingLabels();
        }

        private void BuildUI()
        {
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(EditIconButton, UiText.Get("更换应用图标"));
            BrandMark.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage
            {
                DecodePixelWidth = 96,
                DecodePixelType = Microsoft.UI.Xaml.Media.Imaging.DecodePixelType.Physical,
                UriSource = new Uri(App.BrandImagePath)
            };
            ArtHost.Child = _scene;
            ArtHost.SizeChanged += (_, _) => LayoutRims();
            BannerBlend.SizeChanged += (_, _) => LayoutBanner();
            WindowActions.SizeChanged += (_, _) => UpdateCaptionLayout();
            ConfigureCaption();
            ThemeService.Active.ThemeChanged += AppearanceChanged;
            RatingLabels.ModeChanged -= OnRatingModeChanged;
            RatingLabels.ModeChanged += OnRatingModeChanged;
            ConfigureCoverTimer();
            Masthead.DoubleTapped += (_, _) => App.Current.ToggleWindowMode();
            App.Current.WindowModeChanging += RememberGalleryPosition;
            App.Current.WindowModeChanged += UpdateAfterWindowModeChange;

            // 初始化引用
            _wallpaperList = WallpaperList;
            _microphoneButton = MicrophoneButton;
            _batchToolbarContainer = BatchToolbarContainer;
            _playbackStatusText = PlaybackStatusText;
            
            UpdateToolbarLayout();
            UpdateWindowModeButton();

            // 设置搜索框事件（150ms 防抖，清空/回车立即生效）
            SearchBox.TextChanged += SearchBox_TextChanged;
            SearchBox.KeyDown += SearchBox_KeyDown;

            // 设置麦克风按钮事件
            _microphoneButton.Click += MicrophoneButton_Click;

            InitializeBrowsingKeys();
            InitializeAgeRatingFilters();
            InitializeHeaderCollapse();
            InitializeTagOrganizer();
            ConfigureCardViewFlyout();
            if (ClassificationDataButton.Flyout is { } dataFlyout)
                UiFlyouts.Decorate(dataFlyout);
            UiFlyouts.Decorate(ToolbarOverflowFlyout);
            UiFlyouts.Decorate(RandomSplitFlyout);
            UiFlyouts.Decorate(CardViewFlyout);
            UiFlyouts.Decorate(ClassificationKindFlyout);

            _wallpaperList.Loaded += (_, _) =>
            {
                _wallpaperScrollViewer = FindScrollViewer(WallpaperList);
                AttachWallpaperScrollViewer(_wallpaperScrollViewer);
                AttachSessionScrollViewer(_wallpaperScrollViewer);
                RecalculateGalleryColumns(WallpaperList.ActualWidth);
            };
            _wallpaperList.PointerCanceled += GridView_PointerCanceled;
            _wallpaperList.PointerCaptureLost += GridView_PointerCaptureLost;

            // 保证能捕获到子元素上的指针事件（handledEventsToo = true）
            _wallpaperList.AddHandler(UIElement.PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(GridView_PointerPressed), true);
            _wallpaperList.AddHandler(UIElement.PointerMovedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(GridView_PointerMoved), true);
            _wallpaperList.AddHandler(UIElement.PointerReleasedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(GridView_PointerReleased), true);

            // 设置 ItemClick 与键盘快操事件处理程序
            _wallpaperList.ItemClick += WallpaperList_ItemClick;
            _wallpaperList.KeyDown += WallpaperList_KeyDown;
        }

        private async void MainPage_Loaded(object sender, RoutedEventArgs e)
        {
            if (!CanTouchUi) return;
            try
            {
                ApplyThemeResources();
                StartFollowingWallpaper();
                _ = LoadWallpaperEngineIconAsync();

                await ViewModel.LoadWallpapersAsync();
                if (!CanTouchUi || !IsLoaded) return;
                RestoreSessionAfterLibraryLoad();
                RefreshPinnedSavedViews(force: true);
                _ = RefreshNowPlayingFromConfigIfNeededAsync(force: true);

                // Show non-blocking welcome banner immediately without waiting for network checks.
                bool smokeNoFocus = SmokeLaunchOptions.Current.NoFocusSteal;
                if (!smokeNoFocus)
                    _ = TryShowFirstRunWelcomeAsync();
                UpdatePlaybackStatusDisplay();
                if (!smokeNoFocus)
                {
                    await RefreshSortSubscriptionTimesAsync();
                    if (!CanTouchUi || !IsLoaded) return;
                    _ = CheckCommunityUpdateBannerOnStartupAsync();
                    _ = CheckRecoverableVaultBackupOnStartupAsync();
                    _ = CheckAppUpdateOnStartupAsync();
                }
                if (!_smokeScreenshotTriggered && SmokeLaunchOptions.Current.ScreenshotPath is { } smokeScreenshotPath)
                {
                    _smokeScreenshotTriggered = true;
                    _ = OpenSmokeScreenshotAsync(smokeScreenshotPath);
                }
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (!CanTouchUi || App.Current.IsExiting) return;
                    _ = Task.Run(() =>
                    {
                        if (!App.Current.IsExiting)
                            App.ReclaimMemory(compactLoh: true, trimWorkingSet: false);
                    });
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"MainPage_Loaded warning: {ex}");
            }
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) =>
            HandleSearchBoxTextChanged();

        private void SearchBox_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
        {
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                CommitSearchBoxDraft(refocus: true);
                e.Handled = true;
            }
        }

        private void ViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (!CanTouchUi) return;
            // 当播放状态相关属性变化时
            if (e.PropertyName == nameof(MainViewModel.IsPlaying) || e.PropertyName == nameof(MainViewModel.CurrentPlayingPlaylist))
            {
                UpdatePlaybackStatusDisplay();
            }
            else if ((e.PropertyName is nameof(MainViewModel.Wallpapers) or nameof(MainViewModel.IsLoading)
                or nameof(MainViewModel.PendingReviewCount)) && !_galleryRefreshQueued)
            {
                if (_tagOrganizer.IsActive && e.PropertyName == nameof(MainViewModel.Wallpapers) && !ViewModel.IsLoading)
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (!CanTouchUi || !IsLoaded || !_tagOrganizer.IsActive) return;
                        RefreshRealizedOrganizerCards();
                        RefreshTagOrganizerBar();
                    });
                    return;
                }
                _galleryRefreshQueued = DispatcherQueue.TryEnqueue(() =>
                {
                    if (!CanTouchUi || !IsLoaded)
                    {
                        _galleryRefreshQueued = false;
                        return;
                    }
                    if (_galleryRefreshQueued) UpdateUI();
                });
            }
        }

        private T? FindParentOfType<T>(DependencyObject? start) where T : DependencyObject
        {
            while (start != null)
            {
                if (start is T t) return t;
                start = VisualTreeHelper.GetParent(start);
            }
            return null;
        }

        private void WallpaperList_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            // Header collapse/expand only changes gallery height; skip ItemsWrapGrid churn when width is unchanged.
            if (e.PreviousSize.Width > 0 && e.PreviousSize.Width == e.NewSize.Width) return;
            RecalculateGalleryColumns(e.NewSize.Width);
        }

        private void RecalculateGalleryColumns(double width, bool refreshOnDecodeChange = true)
        {
            if (WallpaperList.ItemsPanelRoot is not ItemsWrapGrid panel || width <= 0) return;
            _wallpaperScrollViewer ??= FindScrollViewer(WallpaperList);
            AttachWallpaperScrollViewer(_wallpaperScrollViewer);
            AttachSessionScrollViewer(_wallpaperScrollViewer);
            var prefs = ThemeService.Active.Current;
            double scale = XamlRoot?.RasterizationScale ?? 1.0;
            var metrics = CardLayoutSpec.ComputeGridMetrics(
                width,
                WallpaperList.Padding.Left,
                WallpaperList.Padding.Right,
                GalleryScrollbarWidth,
                prefs,
                scale,
                hasFolders: _galleryHasFolders);
            double cacheLength = prefs.LowMemory ? .25 : .75;
            if (panel.CacheLength != cacheLength) panel.CacheLength = cacheLength;
            bool itemWidthChanged = panel.ItemWidth != metrics.ItemWidth;
            if (itemWidthChanged) panel.ItemWidth = metrics.ItemWidth;
            if (panel.ItemHeight != metrics.ItemHeight) panel.ItemHeight = metrics.ItemHeight;
            if (itemWidthChanged)
                UpdateCoverTimer();
            if (App.Current.Services.GetService(typeof(IImageCacheService)) is IImageCacheService cache
                && cache.SetCardDecodeTarget(metrics.DecodeHeight, prefs.CardAspectRatio)
                && refreshOnDecodeChange)
            {
                RefreshRealizedCards();
            }
        }

        private void UpdateUI(bool resetScroll = false)
        {
            _galleryRefreshQueued = false;
            if (!CanTouchUi) return;
            bool sceneryOnly = ViewModel.GeneralSceneryOnly;
            var directory = _showingPendingReviews || sceneryOnly ? null : RefreshClassificationBrowser();
            var wallpapers = _showingPendingReviews ? ViewModel.VisiblePendingReviews() : ViewModel.Wallpapers;
            var (prefixContext, prefixFilters) = CurrentDisplayPrefixContext(hasDirectoryView: false);
            var uniformTags = directory is null ? ViewModel.UniformClassificationTags(wallpapers) : [];
            var folderNames = directory is null && ClassificationPanel.Visibility == Visibility.Visible
                ? _folderPath.Folders.Select(folder => folder.Name).ToArray() : [];
            var entries = ViewModel.IsLoading ? [] : directory?.Entries
                ?? wallpapers.Select(wallpaper => new WallpaperGalleryEntry(wallpaper,
                    DisplayTitle: ViewModel.FormatGalleryWallpaperTitle(wallpaper, prefixContext, prefixFilters, uniformTags, folderNames),
                    DiskSizeLabel: ViewModel.FormatWallpaperDiskSizeLabel(wallpaper),
                    SortBadge: ViewModel.FormatWallpaperSizeBadge(wallpaper))).ToArray();
            if (!ViewModel.IsLoading && ViewModel.HasUnmeasuredDiskSizes)
                _ = RefreshSortDiskSizesAsync();
            UpdatePendingReviewControls(wallpapers.Count);
            UpdateSceneryShortcutBinding();
            GallerySortButton.IsEnabled = !ViewModel.IsLoading;
            RandomSplitButton.IsEnabled = !ViewModel.IsLoading && wallpapers.Count > 0;
            GalleryNamingButton.IsEnabled = !sceneryOnly && !ViewModel.IsLoading && ViewModel.LibraryCount > 0;
            entries = SortGalleryEntries(entries);
            bool hasFolders = directory is { FolderCount: > 0 };
            bool galleryHasFoldersChanged = _galleryHasFolders != hasFolders;
            _galleryHasFolders = hasFolders;
            if (galleryHasFoldersChanged)
                RecalculateGalleryColumns(WallpaperList.ActualWidth, refreshOnDecodeChange: false);
            var selected = (_isBatchMode || (_tagOrganizer.IsActive && _tagOrganizer.Mode == TagOrganizerMode.MultiSelect))
                ? WallpaperList.SelectedItems.OfType<WallpaperGalleryEntry>().ToArray()
                : [];
            MemoryTrimHelper.NotifyForegroundActivity();
            bool didResetGallery = SyncGalleryEntries(entries);
            if (galleryHasFoldersChanged && ThemeService.Active.Current.CardInfoLayout == CardInfoLayout.Footer)
                SyncRealizedFolderFooterState(hasFolders);
            if (selected.Length > 0 && (didResetGallery || WallpaperList.SelectedItems.Count != selected.Length))
            {
                _restoringBatchSelection = true;
                try
                {
                    var folders = selected.Select(entry => entry.Folder?.Key).OfType<FacetKey>().ToHashSet();
                    var selection = selected.Where(entry => entry.Folder is null).Select(entry => entry.Wallpaper).ToHashSet();
                    var alreadySelected = didResetGallery
                        ? null
                        : WallpaperList.SelectedItems.OfType<WallpaperGalleryEntry>().ToHashSet();
                    var activeEntries = _galleryItems is not null ? (IReadOnlyList<WallpaperGalleryEntry>)_galleryItems : entries;
                    foreach (var entry in activeEntries)
                    {
                        bool shouldSelect = entry.Folder is { } folder ? folders.Contains(folder.Key) : selection.Contains(entry.Wallpaper);
                        if (shouldSelect && (alreadySelected is null || !alreadySelected.Contains(entry)))
                            WallpaperList.SelectedItems.Add(entry);
                    }
                }
                finally { _restoringBatchSelection = false; }
            }
            UpdateBatchToolbarState();
            UpdateActiveFilterStrip();
            UpdateHeading();
            NotifyCoverEntriesChanged(entries);
            UpdateCoverTimer();

            LoadingRing.Visibility = ViewModel.IsLoading ? Visibility.Visible : Visibility.Collapsed;
            WallpaperList.Visibility = entries.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            bool showEmpty = !ViewModel.IsLoading && entries.Length == 0;
            EmptyText.Visibility = showEmpty ? Visibility.Visible : Visibility.Collapsed;
            _emptyRecoveryAction = null;
            _emptySecondaryRecoveryAction = null;
            EmptyActionButton.Visibility = Visibility.Collapsed;
            EmptySecondaryActionButton.Visibility = Visibility.Collapsed;
            if (showEmpty && sceneryOnly)
            {
                GalleryEmptyTitle.Text = UiText.Get("没有找到全年龄风景壁纸");
                bool hasSearch = HasActiveSearchQuery;
                GalleryEmptyHint.Text = hasSearch
                    ? UiText.Get("清空搜索可查看所有全年龄风景壁纸。")
                    : UiText.Get("此模式显示带景色主题标签的已下载全年龄壁纸。");
                SetEmptyRecovery(hasSearch ? UiText.Get("清空搜索") : UiText.Get("退出全年龄风景模式"), () =>
                {
                    if (hasSearch) ClearAllSearchState(updateUi: true);
                    else SetGeneralSceneryOnly(false);
                });
            }
            else if (showEmpty && _showingPendingReviews)
            {
                GalleryEmptyTitle.Text = ViewModel.PendingReviewCount == 0 ? UiText.Get("暂无待确认壁纸") : UiText.Get("当前筛选下没有待确认壁纸");
                GalleryEmptyHint.Text = ViewModel.PendingReviewCount == 0
                    ? UiText.Get("Steam 下载完成后，在「创意工坊」中点「检查新订阅」。")
                    : UiText.Get("清空搜索或调整内容分级，即可查看其他待确认壁纸。");
                if (ViewModel.PendingReviewCount > 0 && HasAnyActiveFilter())
                    SetEmptyRecovery(UiText.Get("清空筛选"), ResetAllActiveFilters);
            }
            else if (showEmpty && ViewModel.AgeRatings == WallpaperRatingFilter.None)
            {
                GalleryEmptyTitle.Text = UiText.Get("尚未勾选年龄分级");
                GalleryEmptyHint.Text = UiText.Get("打开「筛选」，勾选要显示的年龄分级。");
                SetEmptyRecovery(UiText.Get("恢复全部分级"), () =>
                {
                    ViewModel.AgeRatings = WallpaperRatingFilter.All;
                    RefreshAgeRatingFilters();
                    UpdateUI(resetScroll: true);
                });
            }
            else if (showEmpty && ViewModel.WorkshopFavoriteFilter is not null)
            {
                GalleryEmptyTitle.Text = UiText.Get("当前范围没有已收藏的壁纸");
                GalleryEmptyHint.Text = UiText.Get("调整筛选条件，或在「我的收藏」关闭收藏筛选。");
                SetEmptyRecovery(UiText.Get("关闭收藏筛选"), () =>
                {
                    WorkshopFavoritesToggle.IsChecked = false;
                    ViewModel.SetWorkshopFavoriteFilter(null);
                    UpdateUI(resetScroll: true);
                });
            }
            else if (showEmpty && IsVisualVibeEmptyPromptNeeded())
            {
                GalleryEmptyTitle.Text = UiText.Get("尚未扫描色调与画风");
                GalleryEmptyHint.Text = UiText.Get("离线分析主色调、明暗、画面繁简与画风后，即可按视觉维度浏览与筛选。");
                SetEmptyRecovery(UiText.Get("扫描色调与画风…"), () => _ = OpenVisualVibeScanDialogAsync());
            }
            else if (showEmpty && ViewModel.LibraryCount == 0 && !HasAnyActiveFilter())
            {
                if (!ViewModel.HasDetectedSteamLibrary)
                {
                    GalleryEmptyTitle.Text = UiText.Get("未检测到 Steam 或 Wallpaper Engine");
                    GalleryEmptyHint.Text = UiText.Get("若使用绿色版 Steam 或重装过系统，请手动指定 Steam 或工坊目录（431960）。");
                    SetEmptyRecovery(UiText.Get("手动指定目录…"), () => _ = PickCustomSteamFolderAsync());
                    SetEmptySecondaryRecovery(UiText.Get("重新检测"), () => _ = ReloadLibraryFromEmptyStateAsync());
                }
                else
                {
                    GalleryEmptyTitle.Text = UiText.Get("还没有找到壁纸");
                    GalleryEmptyHint.Text = UiText.Get("在创意工坊订阅壁纸。Steam 下载完成后，点“检查新订阅”。");
                    SetEmptyRecovery(UiText.Get("搜索与订阅…"), () => SubscribeWorkshopButton_Click(this, new RoutedEventArgs()));
                    SetEmptySecondaryRecovery(UiText.Get("检查新订阅"), () => CheckWorkshopButton_Click(this, new RoutedEventArgs()));
                }
            }
            else if (showEmpty)
            {
                GalleryEmptyTitle.Text = directory is null || ViewModel.Wallpapers.Count == 0 ? UiText.Get("没有找到壁纸") : UiText.Get("没有匹配的分类");
                GalleryEmptyHint.Text = directory is null ? UiText.Get("检查工坊路径或调整搜索条件后重试。")
                    : UiText.Get("可以换一种分组，或打开「查看全部壁纸」。");
                if (HasAnyActiveFilter())
                    SetEmptyRecovery(UiText.Get("清空筛选"), ResetAllActiveFilters);
                else if (ClassificationPanel.Visibility == Visibility.Visible && !string.IsNullOrEmpty(ClassificationFolderSearch.Text))
                    SetEmptyRecovery(UiText.Get("清空文件夹搜索"), () => ClassificationFolderSearch.Text = "");
                else if (ClassificationPanel.Visibility == Visibility.Visible && _folderPath.Depth > 0)
                    SetEmptyRecovery(UiText.Get("返回上级目录"), () => GoToClassificationFolder(_folderPath.Depth - 1));
            }

            if (resetScroll)
            {
                CancelPendingSessionScrollRestore();
                StopInertia();
                if (_wallpaperScrollViewer is { VerticalOffset: > 0 } sv)
                    sv.ChangeView(null, 0, null, disableAnimation: true);
                ResetHeaderCollapse(refreshLayout: true);
            }
            else if (ViewModel.IsLoading || entries.Length == 0)
            {
                ResetHeaderCollapse(refreshLayout: true);
            }
            if (WallpaperSetsHost.Visibility == Visibility.Visible) _wallpaperSetsView?.RefreshLibrary();
            if (!ViewModel.IsLoading) ScheduleSessionWorkspaceSave();
        }

        private async void WallpaperList_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
        {
            if (e.Key == Windows.System.VirtualKey.Back)
            {
                if (ClassificationPanel.Visibility == Visibility.Visible && _folderPath.Depth > 0 && !_isBatchMode && !_tagOrganizer.IsActive)
                {
                    GoToClassificationFolder(_folderPath.Depth - 1);
                    e.Handled = true;
                }
                return;
            }
            if (e.Key == Windows.System.VirtualKey.Enter && !_isBatchMode && !_tagOrganizer.IsActive && XamlRoot is { } root)
            {
                try
                {
                    if (Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root) is DependencyObject focused
                        && FindParentOfType<GridViewItem>(focused) is { Content: WallpaperGalleryEntry entry } container)
                    {
                        e.Handled = true;
                        if (entry.Folder is { } folder)
                        {
                            OpenClassificationFolder(folder);
                        }
                        else if (entry.Wallpaper is { } wallpaper)
                        {
                            if (_showingPendingReviews) await OpenWallpaperReviewAsync(wallpaper);
                            else ApplyGalleryWallpaper(wallpaper, container);
                        }
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    System.Diagnostics.Debug.WriteLine($"WallpaperList_KeyDown failed: {ex.Message}");
                }
            }
        }

        private async void WallpaperList_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (_isBatchMode || _isDraggingGallery || e.ClickedItem is not WallpaperGalleryEntry entry) return;
            try
            {
                if (_tagOrganizer.IsActive)
                {
                    await HandleTagOrganizerItemClickAsync(entry);
                    return;
                }
                if (entry.Folder is { } folder)
                {
                    UiSoundService.Shared.Play(UiSoundCue.Tap);
                    OpenClassificationFolder(folder);
                    return;
                }

                if (entry.Wallpaper is not { } wallpaper) return;
                if (_showingPendingReviews) await OpenWallpaperReviewAsync(wallpaper);
                else
                {
                    var anchor = WallpaperList.ContainerFromItem(entry) as FrameworkElement ?? WallpaperList;
                    ApplyGalleryWallpaper(wallpaper, anchor);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"WallpaperList_ItemClick failed: {ex.Message}");
            }
        }

        private bool _pickingSteamFolder;

        private async Task PickCustomSteamFolderAsync()
        {
            if (!CanTouchUi || ViewModel.IsLoading || _pickingSteamFolder) return;
            _pickingSteamFolder = true;
            try
            {
                var picker = new Windows.Storage.Pickers.FolderPicker();
                picker.FileTypeFilter.Add("*");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.Current.MainWindow));
                var folder = await picker.PickSingleFolderAsync();
                if (folder is null || !CanTouchUi) return;

                if (!ViewModel.TryAddCustomSteamLibrary(folder.Path, out string? resolvedRoot))
                {
                    ShowToastNotification(
                        UiText.Get("未检测到 Steam 或 Wallpaper Engine"),
                        UiText.Get("请选择 Steam 根目录、steamapps 目录，或工坊壁纸目录（431960）。"));
                    return;
                }

                ShowToastNotification(UiText.Get("已添加 Steam 库目录"), resolvedRoot ?? folder.Path);
                await ViewModel.LoadWallpapersAsync();
                if (CanTouchUi) UpdateUI(resetScroll: true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (CanTouchUi)
                    ShowToastNotification(UiText.Get("未检测到 Steam 或 Wallpaper Engine"), ex.Message);
            }
            finally
            {
                _pickingSteamFolder = false;
            }
        }

        private async Task ReloadLibraryFromEmptyStateAsync()
        {
            if (!CanTouchUi || ViewModel.IsLoading) return;
            try
            {
                await ViewModel.LoadWallpapersAsync();
                if (CanTouchUi) UpdateUI(resetScroll: true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"ReloadLibraryFromEmptyStateAsync failed: {ex.Message}");
            }
        }

        private void ApplyGalleryWallpaper(WallpaperInfo wallpaper, FrameworkElement anchor) =>
            _ = TryApplyGalleryWallpaperImmediately(wallpaper, anchor);

        private bool TryApplyGalleryWallpaperImmediately(WallpaperInfo wallpaper, FrameworkElement anchor)
        {
            ViewModel.SelectedWallpaper = wallpaper;
            ViewModel.LoadMonitors();
            if (ViewModel.Monitors.Count > 1)
            {
                ShowMonitorSelectionMenu(anchor);
                return false;
            }
            ViewModel.SwitchWallpaper();
            return true;
        }

        // Helper: 在元素树中查找第一个 ScrollViewer（用于 GridView 的内部滚动器）
        private ScrollViewer? FindScrollViewer(DependencyObject parent)
        {
            if (parent == null)
                return null;

            int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, i);
                if (child is ScrollViewer sv)
                    return sv;

                var result = FindScrollViewer(child);
                if (result != null)
                    return result;
            }

            return null;
        }

        private void GridView_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            try
            {
                CancelPendingSessionScrollRestore();
                // 停止惯性（如果正在运行）
                StopInertia();

                var pt = e.GetCurrentPoint(_wallpaperList);
                if (pt.Properties.IsLeftButtonPressed && _wallpaperList != null)
                {
                    // 在批量模式或标签整理模式下，不执行拖拽逻辑，避免干扰选择或画笔点击
                    if (!_isBatchMode && !_tagOrganizer.IsActive)
                    {
                        _isGridPointerPressed = true;
                        _isDraggingGallery = false;
                        _pointerStartY = pt.Position.Y;
                        if (_wallpaperScrollViewer != null)
                            _initialVerticalOffset = _wallpaperScrollViewer.VerticalOffset;

                        // 清空历史记录并记录起点
                        _pointerHistory.Clear();
                        _pointerHistory.Add((pt.Position.Y, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

                    }
                    // 在批量模式下，不设置 e.Handled = true，让 GridView 能够处理选择
                }
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ArgumentException)
            {
                System.Diagnostics.Debug.WriteLine($"GridView_PointerPressed ignored: {ex.Message}");
            }
        }

        private void GridView_PointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            // 在批量模式或标签整理模式下，不执行拖拽逻辑，避免干扰选择或画笔点击
            if (_isBatchMode || _tagOrganizer.IsActive) return;

            if (!_isGridPointerPressed || _wallpaperScrollViewer == null)
                return;

            var pt = e.GetCurrentPoint(_wallpaperList);
            double delta = pt.Position.Y - _pointerStartY;
            if (!_isDraggingGallery)
            {
                if (Math.Abs(delta) < MouseScrollThreshold) return;
                _isDraggingGallery = true;
                WallpaperList.CapturePointer(e.Pointer);
            }
            double newOffset = _initialVerticalOffset - delta;

            // 记录位置及时间用于惯性计算（只保留最近 150ms 的点）
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _pointerHistory.Add((pt.Position.Y, now));
            while (_pointerHistory.Count > 2 && now - _pointerHistory[0].Time > 150)
                _pointerHistory.RemoveAt(0);

            // 限制范围
            double maxOffset = Math.Max(0, _wallpaperScrollViewer.ScrollableHeight);
            if (newOffset < 0) newOffset = 0;
            if (newOffset > maxOffset) newOffset = maxOffset;

            _wallpaperScrollViewer.ChangeView(null, newOffset, null, true);
            e.Handled = true;
        }

        private void GridView_PointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            // 在批量模式或标签整理模式下，不执行惯性相关的逻辑，避免干扰选择或画笔点击
            if (_isBatchMode || _tagOrganizer.IsActive)
            {
                _isGridPointerPressed = false;
                _isDraggingGallery = false;
                try { _wallpaperList?.ReleasePointerCapture(e.Pointer); }
                catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
                {
                    System.Diagnostics.Debug.WriteLine($"ReleasePointerCapture failed: {ex.Message}");
                }
                _pointerHistory.Clear();
                return;
            }

            if (_isGridPointerPressed && _wallpaperList != null)
            {
                _isGridPointerPressed = false;
                if (!_isDraggingGallery) return;
                e.Handled = true;
                try { _wallpaperList.ReleasePointerCapture(e.Pointer); }
                catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
                {
                    System.Diagnostics.Debug.WriteLine($"ReleasePointerCapture failed: {ex.Message}");
                }

                // 计算速度（像素/毫秒），使用历史记录的首尾点
                if (_pointerHistory.Count >= 2 && _wallpaperScrollViewer != null)
                {
                    var first = _pointerHistory[0];
                    var last = _pointerHistory[_pointerHistory.Count - 1];
                    double dy = last.Y - first.Y; // 向下为正
                    long dt = last.Time - first.Time; // ms
                    if (dt > 0)
                    {
                        double velocity = dy / dt; // px per ms (positive down)
                        // 转换为滚动方向的速度（offset 增加 = scroll down）
                        _inertiaVelocity = -velocity;

                        if (Math.Abs(velocity) >= InertiaThreshold)
                        {
                            StartInertia();
                        }
                    }
                }

                _pointerHistory.Clear();
                _isDraggingGallery = false;
            }
        }

        private void GridView_PointerCanceled(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            // 中断同等于释放
            _isGridPointerPressed = false;
            _isDraggingGallery = false;
            try { _wallpaperList?.ReleasePointerCapture(e.Pointer); }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
                System.Diagnostics.Debug.WriteLine($"ReleasePointerCapture failed: {ex.Message}");
            }
        }

        private void GridView_PointerCaptureLost(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            _isGridPointerPressed = false;
            _isDraggingGallery = false;
        }

        private void StartInertia()
        {
            if (!ThemeService.Active.Animations || _inertiaTimer != null)
                return;

            _inertiaTimer = new Microsoft.UI.Xaml.DispatcherTimer();
            _inertiaTimer.Interval = TimeSpan.FromMilliseconds(16);
            long lastTick = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _inertiaTimer.Tick += (s, e) =>
            {
                if (_wallpaperScrollViewer == null)
                {
                    StopInertia();
                    return;
                }

                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                double dt = Math.Max(1, now - lastTick); // ms
                lastTick = now;

                // 计算位移（offset += velocity * dt）
                double deltaOffset = _inertiaVelocity * dt;
                double newOffset = _wallpaperScrollViewer.VerticalOffset + deltaOffset;

                // 检查边界
                double maxOffset = Math.Max(0, _wallpaperScrollViewer.ScrollableHeight);
                if (newOffset < 0)
                {
                    newOffset = 0;
                    StopInertia();
                }
                else if (newOffset > maxOffset)
                {
                    newOffset = maxOffset;
                    StopInertia();
                }

                _wallpaperScrollViewer.ChangeView(null, newOffset, null, true);

                // 应用摩擦
                _inertiaVelocity *= Math.Pow(InertiaFrictionPerTick, dt / 16.0);
                if (Math.Abs(_inertiaVelocity) < 0.02)
                {
                    StopInertia();
                }
            };
            _inertiaTimer.Start();
        }

        private void StopInertia()
        {
            try
            {
                if (_inertiaTimer != null)
                {
                    _inertiaTimer.Stop();
                    _inertiaTimer = null;
                }
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
                System.Diagnostics.Debug.WriteLine($"StopInertia failed: {ex.Message}");
            }
        }

        private void ShowMonitorSelectionMenu(FrameworkElement anchor)
        {
            // Create a menu flyout for monitor selection
            MenuFlyout menuFlyout = UiFlyouts.CreateMenu();

            // Add "Apply to All Monitors" menu item
            MenuFlyoutItem allMonitorsItem = new MenuFlyoutItem { Text = UiText.Get("应用到所有显示器") };
            allMonitorsItem.Click += (sender, e) => ViewModel.SwitchWallpaper(-1);
            menuFlyout.Items.Add(allMonitorsItem);

            // Add separator
            menuFlyout.Items.Add(new MenuFlyoutSeparator());

            // Add monitor-specific menu items
            foreach (var monitor in ViewModel.Monitors)
            {
                string label = string.IsNullOrWhiteSpace(monitor.Name)
                    ? UiText.Format($"应用到显示器 {monitor.Index + 1}")
                    : UiText.Format($"屏幕 {monitor.Index + 1} · {monitor.Name}");
                MenuFlyoutItem monitorItem = new MenuFlyoutItem { Text = label };
                int monitorIndex = monitor.Index;
                monitorItem.Click += (sender, e) => ViewModel.SwitchWallpaper(monitorIndex);
                menuFlyout.Items.Add(monitorItem);
            }

            // Show the menu flyout at the cursor position
            menuFlyout.ShowAt(anchor);
        }

        private async void MicrophoneButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_isListening)
                {
                    // Stop listening and dispose recognizer when user manually stops
                    await StopSpeechRecognition(true);
                }
                else
                {
                    // Start listening
                    await StartSpeechRecognition();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error in MicrophoneButton_Click: {ex.Message}");
                ShowToastNotification(UiText.Get("错误"), UiText.Format($"麦克风按钮点击失败: {ex.Message}"), true);
            }
        }

        private async Task StartSpeechRecognition()
        {
            if (_isStopping || _isStartingSpeech || _isListening) return;
            _isStartingSpeech = true;
            SpeechRecognizer? created = null;
            try
            {
                if (_speechRecognizer == null)
                {
                    created = new SpeechRecognizer(new Windows.Globalization.Language("zh-CN"));

                    // 编译约束（这一步是必须的）；只有编译成功后才挂载到字段，避免首次失败永久污染状态
                    await created.CompileConstraintsAsync();

                    created.ContinuousRecognitionSession.ResultGenerated += ContinuousRecognitionSession_ResultGenerated;
                    created.ContinuousRecognitionSession.Completed += ContinuousRecognitionSession_Completed;
                    _speechRecognizer = created;
                    created = null;
                }

                // Start continuous recognition
                await _speechRecognizer.ContinuousRecognitionSession.StartAsync(SpeechContinuousRecognitionMode.Default);
                _isListening = true;

                // UI 更新：显示正在录音状态
                UpdateMicrophoneButtonState(true);

                // ---【新增】启动静默计时器 ---
                StartSilenceTimer();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Error starting speech recognition: {ex.Message}, HResult: {ex.HResult}");
                if (created is not null)
                {
                    try { created.Dispose(); } catch { }
                }
                _isListening = false; // 确保状态复位
                UpdateMicrophoneButtonState(false);
                ShowToastNotification(UiText.Get("语音识别错误"), UiText.Format($"语音识别启动失败: {ex.Message}\n错误代码: {ex.HResult.ToString("X8")}"), true);
            }
            finally
            {
                _isStartingSpeech = false;
            }
        }

        private void DisposeSpeechRecognizerOnUnload()
        {
            _isListening = false;
            _isStartingSpeech = false;
            _isStopping = false;
            var recognizer = _speechRecognizer;
            _speechRecognizer = null;
            if (recognizer is null) return;
            try
            {
                recognizer.ContinuousRecognitionSession.ResultGenerated -= ContinuousRecognitionSession_ResultGenerated;
                recognizer.ContinuousRecognitionSession.Completed -= ContinuousRecognitionSession_Completed;
                if (recognizer.State != SpeechRecognizerState.Idle)
                    _ = recognizer.ContinuousRecognitionSession.CancelAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"SpeechRecognizer unload cancel skipped: {ex.Message}");
            }
            try { recognizer.Dispose(); } catch { }
        }

        internal void ShowToastNotification(string title, string message, bool showSpeechLinks = false)
        {
            if (!CanTouchUi) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!CanTouchUi) return;
                // Create and show toast notification window
                var toastWindow = new ToastNotificationWindow(title, message, showSpeechLinks);
                toastWindow.ShowWithoutActivation();
            });
        }

        internal void ShowToastNotification(string title, string message, string actionText, Action action)
        {
            if (!CanTouchUi) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!CanTouchUi) return;
                var toastWindow = new ToastNotificationWindow(title, message, showSpeechLinks: false, actionText, action);
                toastWindow.ShowWithoutActivation();
            });
        }

        private void StartSilenceTimer()
        {
            // 如果已有计时器，先停止
            StopSilenceTimer();

            // 在 UI 线程创建计时器
            _silenceTimer = new DispatcherTimer();
            _silenceTimer.Interval = TimeSpan.FromSeconds(SilenceTimeoutSeconds);
            _silenceTimer.Tick += (s, e) =>
            {
                // 计时器时间到，说明用户停止说话了
                StopSilenceTimer();
                _ = StopSpeechRecognition(false); // 触发停止，但不销毁对象，让识别结果可以继续处理
            };
            _silenceTimer.Start();
        }

        private void StopSilenceTimer()
        {
            if (_silenceTimer != null)
            {
                _silenceTimer.Stop();
                _silenceTimer = null;
            }
        }

        private async Task StopSpeechRecognition(bool disposeRecognizer = false)
        {
            // 1. 检查是否已经在停止过程中，防止重复进入导致崩溃
            if (_isStopping || _speechRecognizer == null) return;
            
            _isStopping = true; // 标记开始停止
            StopSilenceTimer(); // 停止计时器

            try
            {
                // 2. 先更新 UI，让用户感觉到立即停止
                UpdateMicrophoneButtonState(false);

                // 3. 安全地停止会话
                if (_speechRecognizer.State != SpeechRecognizerState.Idle)
                {
                    try 
                    {
                        // StopAsync 可能会抛出异常（例如如果已经停了），必须捕获
                        await _speechRecognizer.ContinuousRecognitionSession.StopAsync();
                    }
                    catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
                System.Diagnostics.Debug.WriteLine($"Voice recognition cleanup ignored: {ex.Message}");
            }
                }

                // 4. 只有在用户明确要求时才销毁对象
                if (disposeRecognizer)
                {
                    // 取消事件订阅
                    _speechRecognizer.ContinuousRecognitionSession.ResultGenerated -= ContinuousRecognitionSession_ResultGenerated;
                    _speechRecognizer.ContinuousRecognitionSession.Completed -= ContinuousRecognitionSession_Completed;
                    
                    // 销毁对象
                    _speechRecognizer.Dispose();
                    _speechRecognizer = null;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"停止语音识别异常: {ex.Message}");
                ShowToastNotification(UiText.Get("错误"), UiText.Format($"停止语音识别失败: {ex.Message}"), true);
            }
            finally
            {
                // 5. 最终复位状态
                _isListening = false;
                _isStopping = false;
            }
        }

        private void UpdateMicrophoneButtonState(bool isListening)
        {
            string action = isListening ? UiText.Get("停止语音搜索") : UiText.Get("语音搜索");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(MicrophoneButton, action);
            ToolTipService.SetToolTip(MicrophoneButton, action);
            SearchBox.PlaceholderText = isListening ? UiText.Get("正在听…") : SearchPlaceholder();
            if (isListening && App.Current.Resources.TryGetValue("PrimaryBrush", out var accent) && accent is Brush brush)
                VoiceIcon.Foreground = brush;
            else
                VoiceIcon.ClearValue(IconElement.ForegroundProperty);
        }

        private void CategoryBar_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            // Height-only changes (e.g. the bar re-appearing after a header expand) need no relayout;
            // avoids a second full toolbar pass feeding back from every collapse transition.
            if (e.PreviousSize.Width == e.NewSize.Width)
            {
                CacheExpandedHeaderHeights();
                return;
            }
            UpdateToolbarLayout();
        }

        private void SearchBox_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (e.PreviousSize.Width == e.NewSize.Width || _isListening) return;
            SearchBox.PlaceholderText = SearchPlaceholder();
        }

        private string SearchPlaceholder()
        {
            double width = SearchBox.ActualWidth;
            if (width <= 0) width = Math.Max(0, Workspace.ActualWidth - 260);
            return width < (UiText.IsEnglish ? 220 : 200)
                ? UiText.Get("搜索壁纸")
                : UiText.Get("搜索壁纸名称或标签");
        }

        private static void SetCompactCommand(Control button, TextBlock label, bool compact)
        {
            button.Width = compact ? 34 : double.NaN;
            button.Padding = compact ? new Thickness(0) : new Thickness(8, 0, 8, 0);
            label.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        }

        private void WallpaperSetsToggle_Click(object sender, RoutedEventArgs e) =>
            SetWallpaperSetsOpen(WallpaperSetsToggle.IsChecked == true);

        private void SetWallpaperSetsOpen(bool open)
        {
            WallpaperSetsToggle.IsChecked = open;
            CloseNavigation();
            if (open && _showingPendingReviews) SetPendingReviewsVisible(false);
            if (open && _isBatchMode) SetBatchMode(false);
            if (open && _tagOrganizer.IsActive) ExitTagOrganizer(refreshIfPending: true);
            StopInertia();
            LibrarySurface.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
            WallpaperSetsHost.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(WallpaperSetsToggle, open
                ? UiText.Get("关闭壁纸集，返回壁纸库。")
                : UiText.Get("统一管理手动壁纸集与智能筛选集。"));
            if (open)
            {
                if (_wallpaperSetsView is null)
                {
                    _wallpaperSetsView = new WallpaperSetsView(
                        ViewModel,
                        ApplyGalleryWallpaper,
                        PopulatePlaylistTargets,
                        ExportWallpaperSetFolderAsSharePackAsync,
                        onRatingsChanged: () =>
                        {
                            RefreshAgeRatingFilters();
                            UpdateUI();
                        },
                        onRandomFromSet: PickRandomFromWallpaperSet,
                        onStartSetSlideshow: StartTemporarySlideshowFromWallpaperSet,
                        onApplySmartSet: ApplySmartSetFromSetsViewAsync,
                        onSetsChanged: OnUnifiedSetsChangedFromView,
                        onUndoableToast: ShowBatchUndoToast,
                        onErrorToast: (title, msg) => ShowToastNotification(title, msg));
                    _wallpaperSetsView.ScrollOffsetChanged += WallpaperSetsView_ScrollOffsetChanged;
                    _wallpaperSetsView.ScrollResetRequested += WallpaperSetsView_ScrollResetRequested;
                    _wallpaperSetsView.SessionStateChanged += OnWallpaperSetsSessionChanged;
                    _wallpaperSetsView.ScrollOffsetChanged += OnWallpaperSetsScrollChanged;
                }
                WallpaperSetsHost.Child ??= _wallpaperSetsView;
                _wallpaperSetsView.Open();
            }
            else
            {
                _wallpaperSetsView?.OnHidden();
            }
            ResetHeaderCollapse(refreshLayout: false);
            UpdateToolbarLayout();
            RefreshPinnedSavedViews(force: true);
            ScheduleSessionWorkspaceSave();
        }

        private void CloseSidebar_Click(object sender, RoutedEventArgs e) => App.Current.CloseDockMode();

        internal void SetWallpaperPreviewsPaused(bool paused)
        {
            if (_previewsPaused == paused)
                return;

            _previewsPaused = paused;
            UpdateCoverTimer();
            if (paused)
            {
                // Keep banner, rail artwork, and realized cards warm across brief minimize/restore
                // transitions so restoring under live glass never exposes transparent backdrop holes
                // or triggers an immediate WIC decode storm; deep background idle handles eviction.
                StopInertia();
                return;
            }

            if (!_visualCachesEvicted)
                return;

            _visualCachesEvicted = false;
            (App.Current.Services.GetService(typeof(IImageCacheService)) as IImageCacheService)?.SetPaused(false);
            if (_backdropArtEvicted)
            {
                _backdropArtEvicted = false;
                _scene.SetSuspended(false);
                ApplyThemeResources();
            }
            RefreshRealizedCards();
        }

        internal void EvictHiddenVisualCaches(bool includeBackdropArt)
        {
            if (!_previewsPaused || !CanTouchUi)
                return;

            if (!_visualCachesEvicted)
            {
                _visualCachesEvicted = true;
                (App.Current.Services.GetService(typeof(IImageCacheService)) as IImageCacheService)?.SetPaused(true);
                RefreshRealizedCards(clearImages: true);
            }

            if (includeBackdropArt && !_backdropArtEvicted)
            {
                _backdropArtEvicted = true;
                _scene.SetSuspended(true);
                _railArt?.Release();
                ReleaseBackdropComposition();
                ThemeService.Active.ReleaseArtworkCache();
            }
        }

        private void SyncRealizedFolderFooterState(bool hasFolders)
        {
            if (WallpaperList.ItemsPanelRoot is not { } panel) return;
            foreach (var child in panel.Children)
            {
                if (child is GridViewItem { ContentTemplateRoot: WallpaperItem item })
                    item.SetGalleryHasFolders(hasFolders);
            }
        }

        private void SyncRealizedSelectionState()
        {
            if (WallpaperList.ItemsPanelRoot is not { } panel) return;
            foreach (var child in panel.Children)
            {
                if (child is GridViewItem container && container.ContentTemplateRoot is WallpaperItem item)
                    item.SetSelected(container.IsSelected);
            }
        }

        private void RefreshRealizedCards(bool clearImages = false)
        {
            _wallpaperSetsView?.RefreshThumbnails();
            if (WallpaperList.ItemsPanelRoot is not { } panel) return;
            foreach (var child in panel.Children)
            {
                if (child is GridViewItem { ContentTemplateRoot: WallpaperItem item })
                {
                    if (clearImages) item.ClearDisplayedImages();
                    else item.ApplyAppearance();
                }
            }
        }

        private void UpdateWindowModeButton()
        {
            bool dock = App.Current.IsDockMode;
            string action = dock ? UiText.Get("切换为窗口模式") : UiText.Get("切换贴边停靠");
            WindowModeIcon.Visibility = dock ? Visibility.Visible : Visibility.Collapsed;
            DockGlyph.Visibility = dock ? Visibility.Collapsed : Visibility.Visible;
            ToolTipService.SetToolTip(WindowModeButton, dock
                ? UiText.Get("切换为窗口模式（当前：贴边停靠）")
                : UiText.Get("切换贴边停靠（当前：窗口模式）"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(WindowModeButton, action);
        }

        private void RememberGalleryPosition(object? sender, EventArgs args)
        {
            WallpaperList.LayoutUpdated -= RestoreGalleryPosition;
            StopInertia();
            _modeChangeAnchor = WallpaperList.ItemsPanelRoot is ItemsWrapGrid grid
                && grid.FirstVisibleIndex >= 0 && grid.FirstVisibleIndex < WallpaperList.Items.Count
                ? WallpaperList.Items[grid.FirstVisibleIndex] as WallpaperGalleryEntry
                : null;
        }

        private void UpdateAfterWindowModeChange(object? sender, EventArgs args)
        {
            DismissActiveTour();
            ConfigureCaption();
            ResetHeaderCollapse(refreshLayout: false);
            UpdateRail(MainGrid.ActualWidth);
            UpdateWindowModeButton();
            HandleWallpaperConfigAfterWindowModeChange();
            PaintWindow(ThemeService.Active);
            ThemeService.Active.UpdateCaption();
            if (_modeChangeAnchor is not null) WallpaperList.LayoutUpdated += RestoreGalleryPosition;
        }

        private void RestoreGalleryPosition(object? sender, object args)
        {
            WallpaperList.LayoutUpdated -= RestoreGalleryPosition;
            var anchor = _modeChangeAnchor;
            _modeChangeAnchor = null;
            if (anchor is null) return;
            var target = WallpaperList.Items.Contains(anchor) ? anchor : WallpaperList.Items.OfType<WallpaperGalleryEntry>().FirstOrDefault(entry =>
                anchor.Wallpaper is { } wallpaper ? wallpaper.Equals(entry.Wallpaper)
                    : anchor.Folder is { } folder && entry.Folder?.Key == folder.Key);
            if (target is not null) WallpaperList.ScrollIntoView(target, ScrollIntoViewAlignment.Leading);
        }

        private void WindowModeButton_Click(object sender, RoutedEventArgs e)
        {
            if (App.Current.IsDockMode) App.Current.OpenWindowedMode();
            else App.Current.OpenDockMode();
        }

        private void UpdatePlaybackStatusDisplay()
        {
            try
            {
                if (_playbackStatusText != null && ViewModel != null)
                {
                    if (ViewModel.IsPlaying && !string.IsNullOrEmpty(ViewModel.CurrentPlayingPlaylist))
                    {
                        string monitorSuffix = ViewModel.SelectedMonitorIndex >= 0
                            ? UiText.Format($" · 显示器 {ViewModel.SelectedMonitorIndex + 1}")
                            : "";
                        _playbackStatusText.Text = UiText.Format($"正在播放: {ViewModel.CurrentPlayingPlaylist}") + monitorSuffix;
                        _playbackStatusText.Visibility = Visibility.Visible;
                        _playbackStatusText.Foreground = ThemeService.Brush("PrimaryBrush");
                    }
                    else
                    {
                        _playbackStatusText.Text = UiText.Get("未播放");
                        _playbackStatusText.Visibility = Visibility.Collapsed;
                    }
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(_playbackStatusText, UiText.Format($"壁纸播放状态 · {_playbackStatusText.Text}"));
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(SchedulePlayButton, UiText.Format($"播放列表 · {_playbackStatusText.Text}"));
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"UpdatePlaybackStatusDisplay failed: {ex.Message}");
            }
        }

        private void ContinuousRecognitionSession_ResultGenerated(SpeechContinuousRecognitionSession sender, SpeechContinuousRecognitionResultGeneratedEventArgs args)
        {
            if (!CanTouchUi) return;
            // 识别结果处理必须切回 UI 线程
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!CanTouchUi) return;
                // 1. 如果还在听，就重置静默计时器（就像看门狗一样）
                if (_isListening)
                {
                    StartSilenceTimer();
                }

                // 2. 处理识别出来的文字
                if (!string.IsNullOrEmpty(args.Result.Text))
                {
                    CommitSearchInput(args.Result.Text, refocus: false);
                }
            });
        }

        private void ContinuousRecognitionSession_Completed(SpeechContinuousRecognitionSession sender, SpeechContinuousRecognitionCompletedEventArgs args)
        {
            if (!CanTouchUi) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!CanTouchUi) return;
                // 如果是非正常结束，确保清理状态
                if (_isListening)
                {
                    _ = StopSpeechRecognition(false); // 不销毁对象，让识别结果可以继续处理
                }
            });
        }

        private async Task LoadWallpaperEngineIconAsync()
        {
            if (_weIconLoadStarted || !CanTouchUi) return;
            _weIconLoadStarted = true;
            try
            {
                var wallpaperService = App.Current.Services.GetService(typeof(IWallpaperService)) as IWallpaperService;
                var icon = await Task.Run(() =>
                {
                    if (App.Current.IsExiting) return null;
                    string? exePath = wallpaperService?.GetWallpaperEnginePath();
                    return ExecutableIconExtractor.TryExtractWallpaperEngineIcon(exePath);
                });
                if (icon is null || !CanTouchUi || App.Current.IsExiting) return;

                if (DispatcherQueue.HasThreadAccess)
                    ApplyWallpaperEngineIcon(icon);
                else
                    DispatcherQueue.TryEnqueue(() => { if (CanTouchUi) ApplyWallpaperEngineIcon(icon); });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"LoadWallpaperEngineIconAsync skipped: {ex.Message}");
            }
        }

        private void ApplyWallpaperEngineIcon(ExecutableIconBitmap icon)
        {
            if (!CanTouchUi || !IsLoaded || App.Current.IsExiting) return;
            try
            {
                var bitmap = new WriteableBitmap(icon.Width, icon.Height);
                using (var stream = bitmap.PixelBuffer.AsStream())
                    stream.Write(icon.BgraPremultipliedPixels, 0, icon.BgraPremultipliedPixels.Length);
                bitmap.Invalidate();
                OpenWallpaperEngineIcon.Source = bitmap;
                OpenWallpaperEngineIcon.Visibility = Visibility.Visible;
                OpenWallpaperEngineFallbackIcon.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ObjectDisposedException or ArgumentException)
            {
                System.Diagnostics.Debug.WriteLine($"ApplyWallpaperEngineIcon fallback: {ex.Message}");
                OpenWallpaperEngineIcon.Source = null;
                OpenWallpaperEngineIcon.Visibility = Visibility.Collapsed;
                OpenWallpaperEngineFallbackIcon.Visibility = Visibility.Visible;
            }
        }

        private void OpenWallpaperEngineButton_Click(object sender, RoutedEventArgs e)
        {
            if (!CanTouchUi) return;
            try
            {
                var wallpaperService = App.Current.Services.GetService(typeof(IWallpaperService)) as IWallpaperService;
                if (wallpaperService is WallpaperEngineService weService)
                {
                    if (!weService.TryOpenWallpaperEngineMainWindow(out var diag) && diag is not null)
                        ShowToastNotification(diag.Title, diag.FormatCompactLine());
                }
                else if (wallpaperService != null)
                {
                    wallpaperService.OpenWallpaperEngineMainWindow();
                }
                else
                {
                    var diag = WorkshopDiagnostics.WeNotInstalled();
                    ShowToastNotification(diag.Title, diag.FormatCompactLine());
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                var diag = WorkshopDiagnostics.Classify(ex);
                ShowToastNotification(diag.Title, diag.FormatCompactLine());
            }
        }

        private void BatchOperationsButton_Click(object sender, RoutedEventArgs e) => SetBatchMode(!_isBatchMode);

        private void SetBatchMode(bool enabled)
        {
            if (_isBatchMode == enabled) return;
            if (enabled && _tagOrganizer.IsActive)
                ExitTagOrganizer(refreshIfPending: true);
            try
            {
                bool wasShowingFolders = IsShowingClassificationFolders;
                // 切换批量操作模式
                _isBatchMode = enabled;
                UpdateCoverTimer();
                BatchOperationsButton.IsChecked = _isBatchMode;
                string description = _isBatchMode ? UiText.Get("退出多选模式，清空当前选择。")
                    : UiText.Get("多选壁纸做批量操作，或选择文件夹加入播放列表。");
                ToolTipService.SetToolTip(BatchOperationsButton, description);

                // 显示或隐藏批量工具栏
                if (_isBatchMode)
                {
                    ShowBatchToolbar();
                }
                else
                {
                    HideBatchToolbar();
                }

                // 更新 GridView 的 SelectionMode
                if (_wallpaperList != null)
                {
                    if (_isBatchMode)
                    {
                        // 进入多选模式
                        _wallpaperList.SelectionMode = ListViewSelectionMode.Multiple;
                        // 关键：禁用 ItemClick 识别，让点击行为直接作用于 Selection
                        _wallpaperList.IsItemClickEnabled = false;
                        // 防止拖拽逻辑干扰多选选择
                        _wallpaperList.CanDragItems = false;
                    }
                    else
                    {
                        // 退出多选模式
                        _wallpaperList.SelectedItems.Clear();
                        _wallpaperList.SelectionMode = ListViewSelectionMode.None;
                        SyncRealizedSelectionState();
                        // 恢复单选点击识别
                        _wallpaperList.IsItemClickEnabled = true;
                        // 恢复拖拽功能
                        _wallpaperList.CanDragItems = true;
                    }

                }

                if (wasShowingFolders != IsShowingClassificationFolders) UpdateUI();
                else if (!_showingPendingReviews && !ViewModel.GeneralSceneryOnly) RefreshClassificationBrowser();
                UpdateBatchToolbarState();
            }
            catch (Exception ex)
            {
                ShowToastNotification(UiText.Get("切换批量操作失败"), ex.Message);
            }
        }

        private readonly record struct GalleryEntryStamp(
            string Name,
            string? DisplayTitle,
            string? DiskSizeLabel,
            string? SortBadge,
            bool IsPinned,
            FacetOption? Folder,
            string? PreviewPath,
            ArchiveRating EffectiveRating,
            bool IsFavorite,
            string? WallpaperType,
            int SingleCategoryHash,
            int CoversHash);

        private static string BuildGalleryEntryKey(WallpaperGalleryEntry entry)
        {
            if (entry.Folder is { } folder)
                return $"folder:{(int)folder.Key.Kind}:{folder.Key.Id}";
            if (entry.Wallpaper?.ProjectJsonPath is { Length: > 0 } path)
                return $"wall:{path}";
            return $"name:{entry.Name}";
        }

        private static GalleryEntryStamp CaptureGalleryEntryStamp(WallpaperGalleryEntry entry)
        {
            var singleHash = new HashCode();
            if (entry.SingleCategories is { Count: > 0 } singles)
            {
                singleHash.Add(singles.Count);
                for (int i = 0; i < singles.Count; i++)
                {
                    singleHash.Add(singles[i].Key);
                    singleHash.Add(singles[i].Name, StringComparer.Ordinal);
                }
            }

            var coversHash = new HashCode();
            if (entry.Covers is { Count: > 0 } covers)
            {
                coversHash.Add(covers.Count);
                for (int i = 0; i < covers.Count; i++)
                    coversHash.Add(covers[i].PreviewPath, StringComparer.OrdinalIgnoreCase);
            }

            var wp = entry.Wallpaper;
            return new GalleryEntryStamp(
                Name: entry.Name,
                DisplayTitle: entry.DisplayTitle,
                DiskSizeLabel: entry.DiskSizeLabel,
                SortBadge: entry.SortBadge,
                IsPinned: entry.IsPinned,
                Folder: entry.Folder,
                PreviewPath: wp?.PreviewPath,
                EffectiveRating: wp?.EffectiveArchiveRating ?? ArchiveRating.Unknown,
                IsFavorite: wp?.IsFavorite ?? false,
                WallpaperType: wp?.WallpaperType,
                SingleCategoryHash: singleHash.ToHashCode(),
                CoversHash: coversHash.ToHashCode());
        }

        /// <summary>
        /// Syncs <see cref="WallpaperList"/> incrementally when the entry set overlaps cleanly,
        /// preserving realized containers, decoded covers, and scroll position without full GridView
        /// re-inflation; falls back to a single bulk reset for disjoint views or massive churn.
        /// </summary>
        private bool SyncGalleryEntries(WallpaperGalleryEntry[] entries)
        {
            if (_galleryItems is null || !ReferenceEquals(WallpaperList.ItemsSource, _galleryItems))
            {
                _galleryItems = new ObservableCollection<WallpaperGalleryEntry>(entries);
                _galleryStamps.Clear();
                _galleryStamps.EnsureCapacity(entries.Length);
                for (int i = 0; i < entries.Length; i++)
                    _galleryStamps.Add(CaptureGalleryEntryStamp(entries[i]));
                WallpaperList.ItemsSource = _galleryItems;
                return true;
            }

            var sync = GalleryCollectionSync.Sync(
                _galleryItems,
                _galleryStamps,
                entries,
                BuildGalleryEntryKey,
                CaptureGalleryEntryStamp);
            if (!sync.RequiresReset)
                return false;

            _galleryItems = new ObservableCollection<WallpaperGalleryEntry>(entries);
            _galleryStamps.Clear();
            _galleryStamps.EnsureCapacity(entries.Length);
            for (int i = 0; i < entries.Length; i++)
                _galleryStamps.Add(CaptureGalleryEntryStamp(entries[i]));
            WallpaperList.ItemsSource = _galleryItems;
            return true;
        }

        private void SetEmptyRecovery(string label, Action action)
        {
            _emptyRecoveryAction = action;
            EmptyActionButton.Content = label;
            EmptyActionButton.Visibility = Visibility.Visible;
        }

        private void SetEmptySecondaryRecovery(string label, Action action)
        {
            _emptySecondaryRecoveryAction = action;
            EmptySecondaryActionButton.Content = label;
            EmptySecondaryActionButton.Visibility = Visibility.Visible;
        }

        private void EmptyActionButton_Click(object sender, RoutedEventArgs e) => _emptyRecoveryAction?.Invoke();

        private void EmptySecondaryActionButton_Click(object sender, RoutedEventArgs e) => _emptySecondaryRecoveryAction?.Invoke();

        private async void SchedulePlayButton_Click(object sender, RoutedEventArgs e)
        {
            if (_batchOperationRunning || XamlRoot is null) return;
            _batchOperationRunning = true;
            try
            {
                // 打开统一双页签播放列表编辑器对话框（WA 定时播单 + WE 原生播单）
                var dialog = new PlaylistEditorDialog { XamlRoot = XamlRoot };
                dialog.ConfigureEnginePlaylists(new WallpaperEnginePlaylists(WallpaperEngineExecutable()), ViewModel.WallpaperSetLibrary);
                FitBatchDialog(dialog);
                await TryShowContentDialogAsync(dialog);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ShowToastNotification(UiText.Get("错误"), UiText.Format($"打开播放列表编辑器失败: {ex.Message}"));
            }
            finally
            {
                _batchOperationRunning = false;
            }
        }
    }
}
