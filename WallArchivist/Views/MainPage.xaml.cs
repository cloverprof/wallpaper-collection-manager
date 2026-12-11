using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.UI.Windowing;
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
        private Grid? _topBar;
        private TextBox? _searchBox;
        private Grid? _categoryBar;
        private Button? _allButton;
        private Button? _favoritesButton;
        private Button? _microphoneButton;
        private Grid? _batchToolbarContainer;
        private TextBlock? _playbackStatusText;

        private GridView? _wallpaperList;
        private WallpaperGalleryEntry? _modeChangeAnchor;
        private WallpaperSetsView? _wallpaperSetsView;

        // Speech recognition
        private SpeechRecognizer? _speechRecognizer;
        private bool _isListening;
        private DispatcherTimer? _silenceTimer;
        private bool _isStopping = false; // 防止重复停止导致的崩溃
        private const int SilenceTimeoutSeconds = 3; // 3秒无话自动停止

        private const double PreferredGallerySlotWidth = 216;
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

        // Batch operation mode
        private bool _isBatchMode = false;
        private Grid? _batchToolbar;
        private TextBlock? _batchSelectionCount;

        public MainPage()
        {
            this.InitializeComponent();
            ViewModel = (MainViewModel)(App.Current.Services.GetService(typeof(MainViewModel)) ?? throw new InvalidOperationException("ViewModel cannot be null"));
            ViewModel.PropertyChanged += ViewModel_PropertyChanged;
            Loaded += MainPage_Loaded;
            BuildUI();
            UpdateClassificationNavigation();
        }

        private void BuildUI()
        {
            // 保存引用以便后续应用主题资源
            _topBar = CategoryBar;

            // Subscribe to theme changes so we can refresh visual brushes (ThemeService will raise ThemeChanged)
            var themeService = App.Current.Services.GetService(typeof(IThemeService)) as IThemeService;
            if (themeService != null)
            {
                // Apply theme resources immediately and when theme changes
                ApplyThemeResources();
                // Subscribe to theme changes if available
                if (themeService is Services.ThemeService ts)
                {
                    ts.ThemeChanged += (s, e) => ApplyThemeResources();
                }
            }

            MainGrid.DoubleTapped += (_, _) => App.Current.ToggleWindowMode();
            App.Current.WindowModeChanging += RememberGalleryPosition;
            App.Current.WindowModeChanged += UpdateAfterWindowModeChange;

            // 初始化引用
            _wallpaperList = WallpaperList;
            _searchBox = SearchBox;
            _microphoneButton = MicrophoneButton;
            _batchToolbarContainer = BatchToolbarContainer;
            _playbackStatusText = PlaybackStatusText;
            
            UpdateToolbarLayout();
            UpdateWindowModeButton();

            // 设置搜索框事件
            _searchBox.TextChanged += SearchBox_TextChanged;

            // 设置麦克风按钮事件
            _microphoneButton.Click += MicrophoneButton_Click;

            InitializeAgeRatingFilters();

            _wallpaperList.Loaded += (_, _) =>
            {
                _wallpaperScrollViewer = FindScrollViewer(WallpaperList);
                RecalculateGalleryColumns(WallpaperList.ActualWidth);
            };
            _wallpaperList.PointerCanceled += GridView_PointerCanceled;
            _wallpaperList.PointerCaptureLost += GridView_PointerCaptureLost;

            // 保证能捕获到子元素上的指针事件（handledEventsToo = true）
            _wallpaperList.AddHandler(UIElement.PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(GridView_PointerPressed), true);
            _wallpaperList.AddHandler(UIElement.PointerMovedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(GridView_PointerMoved), true);
            _wallpaperList.AddHandler(UIElement.PointerReleasedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(GridView_PointerReleased), true);

            // 设置 ItemClick 事件处理程序
            _wallpaperList.ItemClick += WallpaperList_ItemClick;
        }





        private async void MainPage_Loaded(object sender, RoutedEventArgs e)
        {
            // 在 UI 构建完成后把自定义顶栏注册为窗口标题栏（隐藏系统 caption buttons）
            SetupTitleBar();

            // 应用主题资源
            ApplyThemeResources();

            await ViewModel.LoadWallpapersAsync();
            _folderPath.RestoreGroupings(ViewModel.ClassificationFolderGroupings);
            SetClassificationPanelOpen(true);
            
            // 更新播放状态显示
            UpdatePlaybackStatusDisplay();
            await RefreshSortSubscriptionTimesAsync();
            
        }

        private void SetupTitleBar()
        {
            try
            {
                var app = App.Current as App;
                if (app?.MainWindow != null && _topBar != null)
                {
                    // Optionally set title bar for drag region if needed
                    // app.MainWindow.SetTitleBar(_topBar);

                    // Apply theme-aware background for title/top bar
                    ApplyThemeResources();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"SetupTitleBar failed: {ex.Message}");
            }
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_applyingSavedGalleryView) return;
            ViewModel.SearchText = _searchBox.Text;
            UpdateUI();
        }

        private void ViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            // 当播放状态相关属性变化时
            if (e.PropertyName == nameof(MainViewModel.IsPlaying) || e.PropertyName == nameof(MainViewModel.CurrentPlayingPlaylist))
            {
                UpdatePlaybackStatusDisplay();
            }
            else if ((e.PropertyName is nameof(MainViewModel.Wallpapers) or nameof(MainViewModel.IsLoading)
                or nameof(MainViewModel.PendingReviewCount)) && !_galleryRefreshQueued)
            {
                _galleryRefreshQueued = DispatcherQueue.TryEnqueue(() =>
                {
                    if (_galleryRefreshQueued) UpdateUI();
                });
            }
        }

        private void ApplyThemeResources()
        {
            try
            {
                var res = App.Current.Resources;

                // Category bar background
                if (_topBar != null && res.ContainsKey("SurfaceBrush") && res["SurfaceBrush"] is SolidColorBrush surfaceBrush)
                {
                    var s = surfaceBrush.Color;
                    _topBar.Background = new SolidColorBrush(Color.FromArgb(220, s.R, s.G, s.B));
                }

                // Search box background and border
                if (_searchBox != null && res.ContainsKey("SurfaceBrush") && res["SurfaceBrush"] is SolidColorBrush sb)
                {
                    var sc = sb.Color;
                    _searchBox.Background = new SolidColorBrush(Color.FromArgb(180, sc.R, sc.G, sc.B));
                    if (res.ContainsKey("BorderBrush") && res["BorderBrush"] is SolidColorBrush bb)
                        _searchBox.BorderBrush = bb;
                    if (res.ContainsKey("TextPrimaryBrush") && res["TextPrimaryBrush"] is SolidColorBrush searchTpb)
                        _searchBox.Foreground = searchTpb;
                }

                if (AgeRatingButton is not null && res.ContainsKey("SurfaceBrush") && res["SurfaceBrush"] is SolidColorBrush ratingSurface)
                {
                    var color = ratingSurface.Color;
                    AgeRatingButton.Background = new SolidColorBrush(Color.FromArgb(180, color.R, color.G, color.B));
                    if (res.ContainsKey("BorderBrush") && res["BorderBrush"] is SolidColorBrush ratingBorder)
                        AgeRatingButton.BorderBrush = ratingBorder;
                    if (res.ContainsKey("TextPrimaryBrush") && res["TextPrimaryBrush"] is SolidColorBrush ratingText)
                        AgeRatingButton.Foreground = ratingText;
                }

                // Category buttons / text color
                if (res.ContainsKey("TextPrimaryBrush") && res["TextPrimaryBrush"] is SolidColorBrush tpb)
                {
                    if (_allButton != null) _allButton.Foreground = tpb;
                    if (_favoritesButton != null) _favoritesButton.Foreground = tpb;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"ApplyThemeResources failed: {ex.Message}");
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

        private void WallpaperList_SizeChanged(object sender, SizeChangedEventArgs e) =>
            RecalculateGalleryColumns(e.NewSize.Width);

        private void RecalculateGalleryColumns(double width)
        {
            if (WallpaperList.ItemsPanelRoot is not ItemsWrapGrid panel || width <= 0) return;
            _wallpaperScrollViewer ??= FindScrollViewer(WallpaperList);
            double available = width - WallpaperList.Padding.Left - WallpaperList.Padding.Right - GalleryScrollbarWidth;
            if (available <= 0) return;
            bool compact = width < 380;
            int columns = compact && available >= 220 ? 2 : Math.Max(1, (int)Math.Round(available / PreferredGallerySlotWidth));
            panel.ItemWidth = Math.Floor(available / columns);
            panel.ItemHeight = compact ? 144 : 180;
        }

        private void AllButton_Click(object sender, RoutedEventArgs e)
        {
            ViewModel.SelectedCategory = "All";
            UpdateUI();
        }

        private void FavoritesButton_Click(object sender, RoutedEventArgs e)
        {
            ViewModel.SelectedCategory = "Favorites";
            UpdateUI();
        }

        private void UpdateUI(bool resetScroll = false)
        {
            _galleryRefreshQueued = false;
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
                    SizeBadge: ViewModel.FormatWallpaperSizeBadge(wallpaper))).ToArray();
            if (!ViewModel.IsLoading && ViewModel.HasUnmeasuredDiskSizes)
                _ = RefreshSortDiskSizesAsync();
            UpdatePendingReviewControls(wallpapers.Count);
            UpdateSceneryShortcutBinding();
            GallerySortButton.IsEnabled = !ViewModel.IsLoading;
            GalleryNamingButton.IsEnabled = !sceneryOnly && !ViewModel.IsLoading && ViewModel.LibraryCount > 0;
            entries = SortGalleryEntries(entries);
            var selected = _isBatchMode ? WallpaperList.SelectedItems.OfType<WallpaperGalleryEntry>().ToArray() : [];
            WallpaperList.ItemsSource = entries;
            if (selected.Length > 0)
            {
                var folders = selected.Select(entry => entry.Folder?.Key).OfType<FacetKey>().ToHashSet();
                var selection = selected.Where(entry => entry.Folder is null).Select(entry => entry.Wallpaper).ToHashSet();
                foreach (var entry in entries)
                    if (entry.Folder is { } folder ? folders.Contains(folder.Key) : selection.Contains(entry.Wallpaper))
                        WallpaperList.SelectedItems.Add(entry);
            }
            UpdateBatchToolbarState();

            LoadingRing.Visibility = ViewModel.IsLoading ? Visibility.Visible : Visibility.Collapsed;
            WallpaperList.Visibility = entries.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            bool showEmpty = !ViewModel.IsLoading && entries.Length == 0;
            EmptyText.Visibility = showEmpty ? Visibility.Visible : Visibility.Collapsed;
            if (showEmpty && sceneryOnly)
            {
                GalleryEmptyTitle.Text = UiText.Get("没有找到大众级风景壁纸");
                GalleryEmptyHint.Text = string.IsNullOrWhiteSpace(SearchBox.Text)
                    ? UiText.Get("此模式显示带景色主题标签的已下载大众级壁纸。")
                    : UiText.Get("清空搜索可查看所有大众级风景壁纸。");
            }
            else if (showEmpty && _showingPendingReviews)
            {
                GalleryEmptyTitle.Text = ViewModel.PendingReviewCount == 0 ? UiText.Get("暂无待确认壁纸") : UiText.Get("当前筛选下没有待确认壁纸");
                GalleryEmptyHint.Text = ViewModel.PendingReviewCount == 0
                    ? UiText.Get("Steam 下载完成后，点顶部「检查新订阅」。")
                    : UiText.Get("清空搜索或调整内容分级，即可查看其他待确认壁纸。");
            }
            else if (showEmpty && ViewModel.AgeRatings == WallpaperRatingFilter.None)
            {
                GalleryEmptyTitle.Text = UiText.Get("尚未勾选年龄分级");
                GalleryEmptyHint.Text = UiText.Get("打开「年龄分级」，勾选要显示的分级。");
            }
            else if (showEmpty && ViewModel.WorkshopFavoriteFilter is not null)
            {
                GalleryEmptyTitle.Text = UiText.Get("当前范围没有已收藏的壁纸");
                GalleryEmptyHint.Text = UiText.Get("调整筛选条件，或在「我的收藏」关闭收藏筛选。");
            }
            else if (showEmpty)
            {
                GalleryEmptyTitle.Text = directory is null || ViewModel.Wallpapers.Count == 0 ? UiText.Get("没有找到壁纸") : UiText.Get("没有匹配的分类");
                GalleryEmptyHint.Text = directory is null ? UiText.Get("检查工坊路径或调整搜索条件后重试。")
                    : UiText.Get("可以换一种分组，或打开「查看全部壁纸」。");
            }

            if (resetScroll)
            {
                StopInertia();
                _wallpaperScrollViewer?.ChangeView(null, 0, null, disableAnimation: true);
            }
            if (WallpaperSetsHost.Visibility == Visibility.Visible) _wallpaperSetsView?.RefreshLibrary();
        }

        private async void WallpaperList_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (_isBatchMode || _isDraggingGallery || e.ClickedItem is not WallpaperGalleryEntry entry) return;
            if (entry.Folder is { } folder)
            {
                OpenClassificationFolder(folder);
                return;
            }

            if (entry.Wallpaper is not { } wallpaper) return;
            if (_showingPendingReviews) await OpenWallpaperReviewAsync(wallpaper);
            else ApplyGalleryWallpaper(wallpaper, this);
        }

        private void ApplyGalleryWallpaper(WallpaperInfo wallpaper, FrameworkElement anchor)
        {
            ViewModel.SelectedWallpaper = wallpaper;
            if (ViewModel.Monitors.Count > 1) ShowMonitorSelectionMenu(anchor);
            else ViewModel.SwitchWallpaper();
        }

        private IEnumerable<WallpaperInfo> SelectedGalleryWallpapers() => WallpaperList.SelectedItems
            .OfType<WallpaperGalleryEntry>().Where(entry => entry.Folder is null).Select(entry => entry.Wallpaper).OfType<WallpaperInfo>();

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
                // 停止惯性（如果正在运行）
                StopInertia();

                var pt = e.GetCurrentPoint(_wallpaperList);
                if (pt.Properties.IsLeftButtonPressed && _wallpaperList != null)
                {
                    // 在批量模式下，不执行拖拽逻辑，避免干扰选择
                    if (!_isBatchMode)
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
            catch { }
        }

        private void GridView_PointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            // 在批量模式下，不执行拖拽逻辑，避免干扰选择
            if (_isBatchMode) return;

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
            if (newOffset < 0) newOffset = 0;
            if (_wallpaperScrollViewer.ScrollableHeight > 0 && newOffset > _wallpaperScrollViewer.ScrollableHeight)
                newOffset = _wallpaperScrollViewer.ScrollableHeight;

            _wallpaperScrollViewer.ChangeView(null, newOffset, null, true);
            e.Handled = true;
        }

        private void GridView_PointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            // 在批量模式下，不执行惯性相关的逻辑，避免干扰选择
            if (_isBatchMode)
            {
                _isGridPointerPressed = false;
                _isDraggingGallery = false;
                try { _wallpaperList?.ReleasePointerCapture(e.Pointer); } catch { }
                _pointerHistory.Clear();
                return;
            }

            if (_isGridPointerPressed && _wallpaperList != null)
            {
                _isGridPointerPressed = false;
                if (!_isDraggingGallery) return;
                e.Handled = true;
                try { _wallpaperList.ReleasePointerCapture(e.Pointer); } catch { }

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
            try { _wallpaperList?.ReleasePointerCapture(e.Pointer); } catch { }
        }

        private void GridView_PointerCaptureLost(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            _isGridPointerPressed = false;
            _isDraggingGallery = false;
        }

        private void StartInertia()
        {
            if (_inertiaTimer != null)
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
                if (newOffset < 0)
                {
                    newOffset = 0;
                    StopInertia();
                }
                else if (_wallpaperScrollViewer.ScrollableHeight > 0 && newOffset > _wallpaperScrollViewer.ScrollableHeight)
                {
                    newOffset = _wallpaperScrollViewer.ScrollableHeight;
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
            catch { }
        }

        private void ShowMonitorSelectionMenu(FrameworkElement anchor)
        {
            // Create a menu flyout for monitor selection
            MenuFlyout menuFlyout = new MenuFlyout();

            // Add "Apply to All Monitors" menu item
            MenuFlyoutItem allMonitorsItem = new MenuFlyoutItem { Text = "Apply to All Monitors" };
            allMonitorsItem.Click += (sender, e) => ViewModel.SwitchWallpaper(-1);
            menuFlyout.Items.Add(allMonitorsItem);

            // Add separator
            menuFlyout.Items.Add(new MenuFlyoutSeparator());

            // Add monitor-specific menu items
            foreach (var monitor in ViewModel.Monitors)
            {
                MenuFlyoutItem monitorItem = new MenuFlyoutItem { Text = $"Apply to Monitor {monitor.Index + 1}" };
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
            try
            {
                // 如果正在停止中，不允许重新开始，防止状态错乱
                if (_isStopping) return;

                if (_speechRecognizer == null)
                {
                    _speechRecognizer = new SpeechRecognizer(new Windows.Globalization.Language("zh-CN"));
                    
                    // 编译约束（这一步是必须的）
                    await _speechRecognizer.CompileConstraintsAsync();

                    // 订阅事件
                    _speechRecognizer.ContinuousRecognitionSession.ResultGenerated += ContinuousRecognitionSession_ResultGenerated;
                    
                    // 错误处理事件（可选，建议加上以增强健壮性）
                    _speechRecognizer.ContinuousRecognitionSession.Completed += ContinuousRecognitionSession_Completed;
                }

                // Start continuous recognition
                await _speechRecognizer.ContinuousRecognitionSession.StartAsync(SpeechContinuousRecognitionMode.Default);
                _isListening = true;

                // UI 更新：显示正在录音状态
                UpdateMicrophoneButtonState(true);

                // ---【新增】启动静默计时器 ---
                StartSilenceTimer();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error starting speech recognition: {ex.Message}, HResult: {ex.HResult}");
                _isListening = false; // 确保状态复位
                ShowToastNotification(UiText.Get("语音识别错误"), UiText.Format($"语音识别启动失败: {ex.Message}\n错误代码: {ex.HResult.ToString("X8")}"), true);
            }
        }

        private void ShowToastNotification(string title, string message, bool showSpeechLinks = false)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                // Create and show toast notification window
                var toastWindow = new ToastNotificationWindow(title, message, showSpeechLinks);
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
                    catch { /* 忽略停止过程中的错误 */ }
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

        private void CategoryBar_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateToolbarLayout();

        private string SearchPlaceholder() => CategoryBar.ActualWidth is > 0 and < 480
            ? UiText.Get("搜索壁纸") : UiText.Get("搜索壁纸或分类词");

        private void UpdateToolbarLayout()
        {
            double width = CategoryBar.ActualWidth;
            bool dock = App.Current.IsDockMode;
            bool compact = dock || (width > 0 && width < (UiText.IsEnglish ? 920 : 820));
            bool inSets = WallpaperSetsToggle.IsChecked == true;
            bool sceneryOnly = ViewModel?.GeneralSceneryOnly == true;

            bool stackOptions = compact && !inSets;
            CategoryBar.Padding = dock ? new Thickness(12, 8, 12, 8) : new Thickness(16, 8, 16, 8);
            Grid.SetColumnSpan(SearchBar, stackOptions ? 2 : 1);
            Grid.SetRow(BrowseOptions, stackOptions ? 1 : 0);
            Grid.SetColumn(BrowseOptions, stackOptions ? 0 : inSets ? 1 : 2);
            Grid.SetColumnSpan(BrowseOptions, stackOptions ? 2 : 1);
            BrowseOptions.Margin = stackOptions ? new Thickness(0, 6, 0, 0) : new Thickness(0);
            BrowseOptions.HorizontalAlignment = inSets ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            Grid.SetRow(WindowActions, inSets ? 0 : 1);
            WindowActions.Margin = inSets ? new Thickness(0) : new Thickness(0, 6, 0, 0);
            Grid.SetRow(LibraryActions, stackOptions ? 2 : 1);
            Grid.SetColumnSpan(LibraryActions, 3);
            LibraryActions.Margin = new Thickness(0, 6, stackOptions || inSets ? 0 : 80, 0);

            AgeRatingButton.Content = sceneryOnly ? (compact ? UiText.Get("风景") : UiText.Get("大众级风景")) : (compact ? UiText.Get("分级") : UiText.Get("年龄分级"));
            bool characterFilterIconOnly = compact && width is > 0 and < 380;
            MissingCharacterLabel.Text = compact ? UiText.Get("缺角色") : UiText.Get("待补角色标签");
            MissingCharacterIcon.Visibility = characterFilterIconOnly ? Visibility.Visible : Visibility.Collapsed;
            SetCompactCommand(MissingCharacterToggle, MissingCharacterLabel, characterFilterIconOnly);
            WallpaperSetsToggle.Content = compact && UiText.IsEnglish ? "Sets" : UiText.Get("壁纸集");
            if (!_isListening) SearchBox.PlaceholderText = SearchPlaceholder();
            SearchBar.Visibility = inSets ? Visibility.Collapsed : Visibility.Visible;
            ClassificationToggle.Visibility = inSets || sceneryOnly ? Visibility.Collapsed : Visibility.Visible;
            MissingCharacterToggle.Visibility = inSets || _showingPendingReviews || sceneryOnly ? Visibility.Collapsed : Visibility.Visible;
            PendingReviewButton.Visibility = WallpaperSetsToggle.Visibility = sceneryOnly ? Visibility.Collapsed : Visibility.Visible;
            SubscriptionActions.Visibility = inSets ? Visibility.Collapsed : Visibility.Visible;
            ClassificationPanel.Margin = dock ? new Thickness(12, 0, 12, 6) : new Thickness(16, 0, 16, 6);
            PendingReviewPanel.Margin = SceneryModePanel.Margin = ClassificationPanel.Margin;
            GallerySortButton.Visibility = inSets ? Visibility.Collapsed : Visibility.Visible;
            GalleryViewsButton.Visibility = BatchOperationsButton.Visibility = inSets || sceneryOnly ? Visibility.Collapsed : Visibility.Visible;
            GalleryNamingButton.Visibility = sceneryOnly ? Visibility.Collapsed : Visibility.Visible;
            CloseSidebarButton.Visibility = dock ? Visibility.Visible : Visibility.Collapsed;
            SetCompactCommand(GallerySortButton, GallerySortLabel, compact);
            SetCompactCommand(GalleryViewsButton, GalleryViewsLabel, compact);
            SetCompactCommand(BatchOperationsButton, BatchOperationsLabel, compact);
            SetCompactCommand(GalleryNamingButton, GalleryNamingLabel, compact);
            SetCompactCommand(ClassificationDataButton, ClassificationDataLabel, compact);
            SetCompactCommand(SubscribeWorkshopButton, SubscribeWorkshopLabel, compact);
            SetCompactCommand(CheckWorkshopButton, CheckWorkshopLabel, compact);
            SetCompactCommand(PendingReviewButton, PendingReviewLabel, compact);
            SetCompactCommand(SchedulePlayButton, SchedulePlayLabel, compact);
            SetCompactCommand(OpenWallpaperEngineButton, WallpaperEngineLabel, compact);
            PlaybackStatusText.Visibility = width >= (UiText.IsEnglish ? 1120 : 900) ? Visibility.Visible : Visibility.Collapsed;
            UpdateBatchToolbarLayout(width);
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
            StopInertia();
            LibrarySurface.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
            WallpaperSetsHost.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            ToolTipService.SetToolTip(WallpaperSetsToggle, open ? UiText.Get("关闭壁纸集，返回壁纸库。")
                : UiText.Get("打开你创建的壁纸集。可新建文件夹、挑选壁纸或导入分类。"));
            if (open)
            {
                _wallpaperSetsView ??= new WallpaperSetsView(ViewModel, ApplyGalleryWallpaper, PopulatePlaylistTargets, ExportWallpaperSetFolderAsSharePackAsync);
                WallpaperSetsHost.Child ??= _wallpaperSetsView;
                _wallpaperSetsView.Open();
            }
            UpdateToolbarLayout();
        }

        private void CloseSidebar_Click(object sender, RoutedEventArgs e) => App.Current.CloseDockMode();

        internal void SetWallpaperPreviewsPaused(bool paused)
        {
            if (App.Current.Services.GetService(typeof(IImageCacheService)) is not IImageCacheService imageCache
                || !imageCache.SetPaused(paused))
                return;

            _wallpaperSetsView?.RefreshThumbnails();
            if (WallpaperList.ItemsPanelRoot is not { } panel) return;
            foreach (var child in panel.Children)
            {
                if (child is GridViewItem { ContentTemplateRoot: WallpaperItem item }) item.RefreshPreview();
            }
        }

        private void UpdateWindowModeButton()
        {
            bool dock = App.Current.IsDockMode;
            string action = dock ? UiText.Get("打开窗口") : UiText.Get("返回侧栏");
            WindowModeIcon.Glyph = dock ? "\uE8A7" : "\uE90F";
            ToolTipService.SetToolTip(WindowModeButton, dock ? UiText.Get("切换到窗口模式") : UiText.Get("返回侧栏模式"));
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
            UpdateToolbarLayout();
            UpdateWindowModeButton();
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
                        _playbackStatusText.Text = UiText.Format($"正在播放: {ViewModel.CurrentPlayingPlaylist}");
                        _playbackStatusText.Foreground = new SolidColorBrush(Microsoft.UI.Colors.Green);
                    }
                    else
                    {
                        _playbackStatusText.Text = UiText.Get("未播放");
                        _playbackStatusText.Foreground = new SolidColorBrush(Microsoft.UI.Colors.Gray);
                    }
                    ToolTipService.SetToolTip(_playbackStatusText, UiText.Format($"壁纸播放状态 · {_playbackStatusText.Text}"));
                    ToolTipService.SetToolTip(SchedulePlayButton, UiText.Format($"播放列表 · {_playbackStatusText.Text}"));
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"UpdatePlaybackStatusDisplay failed: {ex.Message}");
            }
        }

        private void ContinuousRecognitionSession_ResultGenerated(SpeechContinuousRecognitionSession sender, SpeechContinuousRecognitionResultGeneratedEventArgs args)
        {
            // 识别结果处理必须切回 UI 线程
            DispatcherQueue.TryEnqueue(() =>
            {
                // 1. 如果还在听，就重置静默计时器（就像看门狗一样）
                if (_isListening)
                {
                    StartSilenceTimer();
                }

                // 2. 处理识别出来的文字
                if (!string.IsNullOrEmpty(args.Result.Text))
                {
                    // 更新搜索框文字
                    if (_searchBox != null)
                    {
                        _searchBox.Text = args.Result.Text;
                        
                        // 可选：实时触发搜索
                        ViewModel.SearchText = args.Result.Text;
                        UpdateUI();
                    }
                }
            });
        }

        private void ContinuousRecognitionSession_Completed(SpeechContinuousRecognitionSession sender, SpeechContinuousRecognitionCompletedEventArgs args)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                // 如果是非正常结束，确保清理状态
                if (_isListening)
                {
                    _ = StopSpeechRecognition(false); // 不销毁对象，让识别结果可以继续处理
                }
            });
        }

        private void OpenWallpaperEngineButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Console.WriteLine("点击了打开 Wallpaper Engine 按钮");
                
                var wallpaperService = App.Current.Services.GetService(typeof(IWallpaperService)) as IWallpaperService;
                if (wallpaperService != null)
                {
                    Console.WriteLine("成功获取 Wallpaper Engine 服务");
                    wallpaperService.OpenWallpaperEngineMainWindow();
                    Console.WriteLine("已调用 OpenWallpaperEngineMainWindow 方法");
                }
                else
                {
                    Console.WriteLine("错误：无法获取 Wallpaper Engine 服务");
                    ShowToastNotification(UiText.Get("错误"), UiText.Get("无法获取 Wallpaper Engine 服务"));
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"错误：打开 Wallpaper Engine 失败: {ex.Message}");
                ShowToastNotification(UiText.Get("错误"), UiText.Format($"打开 Wallpaper Engine 失败: {ex.Message}"));
            }
        }

        private void BatchOperationsButton_Click(object sender, RoutedEventArgs e) => SetBatchMode(!_isBatchMode);

        private void SetBatchMode(bool enabled, bool preserveFavoriteFilter = false)
        {
            if (_isBatchMode == enabled) return;
            try
            {
                bool wasShowingFolders = IsShowingClassificationFolders;
                // 切换批量操作模式
                _isBatchMode = enabled;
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
                        // 恢复单选点击识别
                        _wallpaperList.IsItemClickEnabled = true;
                        // 恢复拖拽功能
                        _wallpaperList.CanDragItems = true;
                    }

                }

                bool clearedFavorites = !_isBatchMode && !preserveFavoriteFilter && ViewModel.WorkshopFavoriteFilter is not null;
                if (clearedFavorites) ViewModel.SetWorkshopFavoriteFilter(null);
                if (wasShowingFolders != IsShowingClassificationFolders || clearedFavorites) UpdateUI();
                else RefreshClassificationBrowser();
                UpdateBatchToolbarState();
            }
            catch (Exception ex)
            {
                ShowToastNotification(UiText.Get("切换批量操作失败"), ex.Message);
            }
        }

        private void ShowBatchToolbar()
        {
            // 创建并显示批量工具栏
            if (_batchToolbar == null && _batchToolbarContainer != null)
            {
                _batchToolbar = new Grid
                {
                    ColumnSpacing = 6,
                    RowSpacing = 4
                };

                for (int i = 0; i < 7; i++) _batchToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                for (int i = 0; i < 4; i++) _batchToolbar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                AddBatchToolbarButton(_batchToolbar, 0, UiText.Get("全选"), UiText.Get("选中当前显示的壁纸和文件夹。"), SelectAllButton_Click);
                _workshopFavoritesButton = AddBatchToolbarButton(_batchToolbar, 1, UiText.Get("我的收藏"),
                    UiText.Get("筛选 Wallpaper Engine 收藏，或批量更改所选壁纸的收藏状态。"), WorkshopFavoritesButton_Click);
                AddBatchToolbarButton(_batchToolbar, 2, UiText.Get("批量补标签"), UiText.Get("给选中的壁纸加上同一组标签。"), BatchAddTagsButton_Click);
                _addToPlaylistButton = AddBatchToolbarButton(_batchToolbar, 3, UiText.Get("加入播放列表"),
                    UiText.Get("把选中的壁纸和文件夹里的壁纸加入播放列表。"), AddToPlaylistButton_Click);
                AddBatchToolbarButton(_batchToolbar, 4, UiText.Get("加入分组"), UiText.Get("选择本地分组，整理当前选中的壁纸。"), AddToGroupButton_Click);
                AddBatchToolbarButton(_batchToolbar, 5, UiText.Get("取消订阅…"),
                    UiText.Get("先核对所选壁纸，再从当前 Steam 账号取消工坊订阅。"), BatchUnsubscribeButton_Click);
                AddBatchToolbarButton(_batchToolbar, 6, UiText.Get("暂时隐藏"),
                    UiText.Get("暂时移走所选壁纸。重新加载壁纸库后恢复显示。"), BatchHideButton_Click);

                _batchSelectionCount = new TextBlock { FontSize = 13 };
                var toolbar = new StackPanel { Spacing = 6, Margin = new Thickness(16, 0, 16, 8) };
                toolbar.Children.Add(_batchSelectionCount);
                toolbar.Children.Add(_batchToolbar);
                _batchToolbarContainer.Children.Clear();
                _batchToolbarContainer.Children.Add(toolbar);
                WallpaperList.SelectionChanged += (_, _) => UpdateBatchToolbarState();
                UpdateBatchToolbarLayout(CategoryBar.ActualWidth);
                UpdateBatchToolbarState();
                _batchToolbarContainer.Visibility = Visibility.Visible;
            }
            else if (_batchToolbar != null && _batchToolbarContainer != null)
            {
                _batchToolbar.Visibility = Visibility.Visible;
                _batchToolbarContainer.Visibility = Visibility.Visible;
            }
        }

        private void UpdateBatchToolbarLayout(double width)
        {
            if (_batchToolbar is null) return;
            int columns = width switch { >= 600 => 7, >= 465 => 4, >= 350 => 3, _ => 2 };
            for (int i = 0; i < _batchToolbar.Children.Count; i++)
            {
                if (_batchToolbar.Children[i] is not FrameworkElement button) continue;
                Grid.SetRow(button, i / columns);
                Grid.SetColumn(button, i % columns);
            }
        }

        private void UpdateBatchToolbarState()
        {
            GalleryViewsButton.IsEnabled = !_isBatchMode && !_showingPendingReviews && !ViewModel.GeneralSceneryOnly && !ViewModel.IsLoading;
            if (!_isBatchMode || _batchToolbar is null || _batchSelectionCount is null) return;
            int count = WallpaperList.SelectedItems.Count;
            int wallpaperCount = SelectedGalleryWallpapers().Count();
            int folderCount = count - wallpaperCount;
            bool allSelected = count > 0 && count == WallpaperList.Items.Count;
            string selection = (folderCount, wallpaperCount) switch
            {
                (0, 0) => UiText.Get("选择壁纸或文件夹"),
                (0, _) => UiText.Format($"已选 {wallpaperCount:N0} 张壁纸"),
                (_, 0) => UiText.Format($"已选 {folderCount:N0} 个文件夹"),
                _ => UiText.Format($"已选 {folderCount:N0} 个文件夹 · {wallpaperCount:N0} 张壁纸")
            };
            if (count > 0)
            {
                var resolved = ResolveGalleryPlaylistSelection(WallpaperList.SelectedItems.OfType<WallpaperGalleryEntry>());
                long selectedBytes = ViewModel.TotalDiskSizeOf(resolved.Wallpapers);
                if (selectedBytes > 0)
                    selection += UiText.Format($" · 合计 {WallpaperDiskSize.FormatCompact(selectedBytes)}");
            }
            _batchSelectionCount.Text = ViewModel.WorkshopFavoriteFilter is null ? selection : UiText.Format($"我的收藏 · {selection}");
            if (_batchToolbar.Children[0] is Button selectAll)
            {
                selectAll.Content = allSelected ? UiText.Get("清空选择") : UiText.Get("全选");
                ToolTipService.SetToolTip(selectAll, allSelected ? UiText.Get("取消当前批量选择。") : UiText.Get("选中当前显示的壁纸和文件夹。"));
                selectAll.IsEnabled = WallpaperList.Items.Count > 0;
            }
            foreach (var button in _batchToolbar.Children.Skip(1).OfType<Button>())
                button.IsEnabled = button == _workshopFavoritesButton ? !ViewModel.IsLoading
                    : button == _addToPlaylistButton ? count > 0 : wallpaperCount > 0;
        }

        private void HideBatchToolbar()
        {
            // 隐藏批量工具栏
            if (_batchToolbar != null)
            {
                _batchToolbar.Visibility = Visibility.Collapsed;
            }
            if (_batchToolbarContainer != null)
            {
                _batchToolbarContainer.Visibility = Visibility.Collapsed;
            }
        }

        private Button AddBatchToolbarButton(Grid parent, int column, string text, string description,
            RoutedEventHandler clickHandler)
        {
            Button button = new Button
            {
                Content = text,
                Padding = new Thickness(8, 4, 8, 4),
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Microsoft.UI.Xaml.Thickness(1),
                BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Gray),
                CornerRadius = new Microsoft.UI.Xaml.CornerRadius(4)
            };
            button.Click += clickHandler;
            ToolTipService.SetToolTip(button, description);
            Grid.SetColumn(button, column);
            parent.Children.Add(button);
            return button;
        }

        private void AddToGroupButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_wallpaperList != null && _wallpaperList.SelectedItems.Count > 0)
                {
                    // 获取所有可用的分组
                    var vm = App.Current.Services.GetService(typeof(MainViewModel)) as MainViewModel;
                    if (vm != null)
                    {
                        // 创建分组选择器
                        MenuFlyout groupMenu = new MenuFlyout();

                        // 添加分组选项
                        foreach (var group in vm.Groups)
                        {
                            MenuFlyoutItem groupItem = new MenuFlyoutItem { Text = group };
                            groupItem.Click += (s, args) =>
                            {
                                // 将选中的壁纸添加到选定的分组
                                AddSelectedWallpapersToGroup(group);
                            };
                            groupMenu.Items.Add(groupItem);
                        }

                        // 添加分隔符
                        groupMenu.Items.Add(new MenuFlyoutSeparator());

                        // 添加新建分组选项
                        MenuFlyoutItem newGroupItem = new MenuFlyoutItem { Text = UiText.Get("新建分组") };
                        newGroupItem.Click += async (s, args) =>
                        {
                            // 弹出新建分组对话框
                            var dlg = new InputDialog { TitleText = UiText.Get("新建分组"), Input = string.Empty };
                            dlg.RequireNonEmpty = true;

                            bool ok = await dlg.ShowCenteredAsync();
                            if (ok)
                            {
                                string groupName = dlg.Input?.Trim() ?? string.Empty;
                                if (!string.IsNullOrWhiteSpace(groupName))
                                {
                                    // 添加新分组
                                    vm.AddGroup(groupName);
                                    // 将选中的壁纸添加到新分组
                                    AddSelectedWallpapersToGroup(groupName);
                                }
                            }
                        };
                        groupMenu.Items.Add(newGroupItem);

                        // 显示分组选择器
                        groupMenu.ShowAt(sender as FrameworkElement);
                    }
                }
                else
                {
                    ShowToastNotification(UiText.Get("提示"), UiText.Get("请先选择要添加到分组的壁纸"));
                }
            }
            catch (Exception ex)
            {
                ShowToastNotification(UiText.Get("错误"), UiText.Format($"批量添加分组失败: {ex.Message}"));
            }
        }

        private void AddSelectedWallpapersToGroup(string groupName)
        {
            try
            {
                if (_wallpaperList != null && _wallpaperList.SelectedItems.Count > 0)
                {
                    var vm = App.Current.Services.GetService(typeof(MainViewModel)) as MainViewModel;
                    if (vm != null)
                    {
                        var selected = SelectedGalleryWallpapers().ToArray();
                        foreach (var wallpaper in selected) vm.AddWallpaperToGroup(wallpaper, groupName);
                        // 刷新分组和过滤，确保 UI 即时更新
                        vm.RefreshGroupsAndFilter();
                        ShowToastNotification(UiText.Get("成功"), UiText.Format($"已将 {selected.Length} 张壁纸添加到分组「{groupName}」。"));
                    }
                }
            }
            catch (Exception ex)
            {
                ShowToastNotification(UiText.Get("错误"), UiText.Format($"添加到分组失败: {ex.Message}"));
            }
        }

        private async void BatchHideButton_Click(object sender, RoutedEventArgs e)
        {
            var selected = SelectedGalleryWallpapers().ToArray();
            if (selected.Length == 0)
            {
                ShowToastNotification(UiText.Get("提示"), UiText.Get("请先选择要隐藏的壁纸。"));
                return;
            }

            try
            {
                var confirm = new ContentDialog
                {
                    Title = UiText.Get("暂时隐藏所选壁纸"),
                    Content = UiText.Format($"本次隐藏 {selected.Length} 张。重新加载壁纸库后会恢复显示。"),
                    PrimaryButtonText = UiText.Get("隐藏"), CloseButtonText = UiText.Get("取消"), XamlRoot = XamlRoot,
                    DefaultButton = ContentDialogButton.Close
                };
                if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

                WallpaperList.SelectedItems.Clear();
                int count = ViewModel.RemoveWallpapers(selected);
                UpdateUI();
                ShowToastNotification(UiText.Get("已隐藏"), UiText.Format($"本次隐藏 {count} 张壁纸。"));
            }
            catch (Exception error)
            {
                ShowToastNotification(UiText.Get("错误"), UiText.Format($"批量隐藏失败。{error.Message}"));
            }
        }

        private void SelectAllButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                // 实现全选功能
                if (_wallpaperList != null)
                {
                    if (_wallpaperList.SelectedItems.Count == _wallpaperList.Items.Count)
                        _wallpaperList.SelectedItems.Clear();
                    else _wallpaperList.SelectAll();
                }
            }
            catch (Exception ex)
            {
                ShowToastNotification(UiText.Get("错误"), UiText.Format($"全选失败: {ex.Message}"));
            }
        }



        private async void SchedulePlayButton_Click(object sender, RoutedEventArgs e)
        {
            if (_batchOperationRunning || XamlRoot is null) return;
            try
            {
                // 打开播放列表编辑器对话框
                var dialog = new PlaylistEditorDialog();
                
                // 设置对话框的 XamlRoot
                if (this.Content is FrameworkElement rootElement)
                {
                    dialog.XamlRoot = rootElement.XamlRoot;
                }
                
                // 显示对话框
                await dialog.ShowAsync();
                if (dialog.OpenEnginePlaylists)
                {
                    var store = new WallpaperEnginePlaylists(WallpaperEngineExecutable());
                    var engineEditor = new EnginePlaylistEditorDialog(store, ViewModel.WallpaperSetLibrary) { XamlRoot = XamlRoot };
                    FitBatchDialog(engineEditor);
                    engineEditor.FitEntries(XamlRoot.Size.Height);
                    await engineEditor.ShowAsync();
                }
            }
            catch (Exception ex)
            {
                ShowToastNotification(UiText.Get("错误"), UiText.Format($"打开播放列表编辑器失败: {ex.Message}"));
            }
        }
    }
}
