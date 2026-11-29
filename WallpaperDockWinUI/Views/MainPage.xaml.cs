using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.UI.Windowing;
using System.Threading.Tasks;
using WallpaperDockWinUI.Services;
using WallpaperDockWinUI.ViewModels;
using WallpaperDockWinUI.Views;
using Windows.UI;
using Windows.Media.SpeechRecognition;

namespace WallpaperDockWinUI.Views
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
        private ComboBox? _groupComboBox;
        private ComboBox? _r18ComboBox;
        private Button? _microphoneButton;
        private Button? _openWallpaperEngineButton;
        private Button? _batchOperationsButton;
        private Button? _schedulePlayButton;
        private Grid? _batchToolbarContainer;
        private TextBlock? _playbackStatusText;

        private GridView? _wallpaperList;
        private WallpaperGalleryEntry? _modeChangeAnchor;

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
            _groupComboBox = GroupComboBox;
            _r18ComboBox = R18ComboBox;
            _wallpaperList = WallpaperList;
            _searchBox = SearchBox;
            _microphoneButton = MicrophoneButton;
            _openWallpaperEngineButton = OpenWallpaperEngineButton;
            _batchOperationsButton = BatchOperationsButton;
            _schedulePlayButton = SchedulePlayButton;
            _batchToolbarContainer = BatchToolbarContainer;
            _playbackStatusText = PlaybackStatusText;
            
            UpdateToolbarLayout();
            UpdateWindowModeButton();

            // 为按钮添加悬浮提示
            if (_openWallpaperEngineButton != null)
            {
                ToolTip toolTip = new ToolTip { Content = "打开 Wallpaper Engine" };
                ToolTipService.SetToolTip(_openWallpaperEngineButton, toolTip);
            }

            if (_batchOperationsButton != null)
            {
                ToolTip toolTip = new ToolTip { Content = "批量操作" };
                ToolTipService.SetToolTip(_batchOperationsButton, toolTip);
            }

            if (_schedulePlayButton != null)
            {
                ToolTip toolTip = new ToolTip { Content = "播放列表" };
                ToolTipService.SetToolTip(_schedulePlayButton, toolTip);
            }

            // 设置搜索框事件
            _searchBox.TextChanged += SearchBox_TextChanged;

            // 设置麦克风按钮事件
            _microphoneButton.Click += MicrophoneButton_Click;

            // 设置打开 Wallpaper Engine 按钮事件
            _openWallpaperEngineButton.Click += OpenWallpaperEngineButton_Click;

            // 设置批量操作按钮事件
            _batchOperationsButton.Click += BatchOperationsButton_Click;

            // 设置定时播放设置按钮事件
            _schedulePlayButton.Click += SchedulePlayButton_Click;

            // 设置分组下拉框
            _groupComboBox.ItemsSource = ViewModel.Groups;
            _groupComboBox.SelectedItem = ViewModel.SelectedGroup;
            _groupComboBox.SelectionChanged += (s, e) =>
            {
                if (_groupComboBox.SelectedItem is string g)
                {
                    ViewModel.SelectedGroup = g;
                    UpdateUI();
                }
            };

            // 创建一个简单的右键菜单
            MenuFlyout contextMenu = new MenuFlyout();

            // 添加刷新分组选项
            MenuFlyoutItem refreshItem = new MenuFlyoutItem {
                Text = "刷新分组",
                Icon = new SymbolIcon(Symbol.Refresh)
            };
            refreshItem.Click += (s, e) => {
                ViewModel.LoadGroups();
            };
            contextMenu.Items.Add(refreshItem);

            // 添加分隔符
            contextMenu.Items.Add(new MenuFlyoutSeparator());

            // 添加管理分组选项
            MenuFlyoutItem manageGroupsItem = new MenuFlyoutItem {
                Text = "管理分组",
                Icon = new SymbolIcon(Symbol.Manage)
            };
            manageGroupsItem.Click += async (s, e) => {
                // 显示分组管理对话框或菜单
                MenuFlyout manageMenu = new MenuFlyout();
                
                // 添加新增分组选项
                MenuFlyoutItem addGroupItem = new MenuFlyoutItem {
                    Text = "新增分组",
                    Icon = new SymbolIcon(Symbol.Add)
                };
                addGroupItem.Click += async (s2, e2) => {
                    var dlg = new InputDialog { TitleText = "新增分组", Input = string.Empty };
                    dlg.RequireNonEmpty = true;
                    
                    bool ok = await dlg.ShowCenteredAsync();
                    if (ok)
                    {
                        string groupName = dlg.Input?.Trim() ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(groupName))
                        {
                            ViewModel.AddGroup(groupName);
                        }
                    }
                };
                manageMenu.Items.Add(addGroupItem);
                
                // 添加分隔符
                manageMenu.Items.Add(new MenuFlyoutSeparator());
                
                // 添加现有分组及其操作
                bool hasCustomGroups = false;
                foreach (var group in ViewModel.Groups) {
                    if (group == "All" || group == "Favorites")
                        continue;
                    
                    hasCustomGroups = true;
                    
                    MenuFlyoutSubItem groupItem = new MenuFlyoutSubItem {
                        Text = group
                    };
                    
                    // 删除分组选项
                    MenuFlyoutItem deleteItem = new MenuFlyoutItem {
                        Text = "删除",
                        Icon = new SymbolIcon(Symbol.Delete)
                    };
                    deleteItem.Click += async (_, _) => await DeleteManualGroupAsync(group);
                    groupItem.Items.Add(deleteItem);
                    
                    // 重命名分组选项
                    MenuFlyoutItem renameItem = new MenuFlyoutItem {
                        Text = "重命名",
                        Icon = new SymbolIcon(Symbol.Edit)
                    };
                    renameItem.Click += async (s2, e2) => {
                        var dlg = new InputDialog { TitleText = "重命名分组", Input = group };
                        dlg.RequireNonEmpty = true;
                        
                        var existingGroups = ViewModel.Groups.Where(g => g != "All" && g != "Favorites").ToList();
                        dlg.Validator = (text) => {
                            if (string.IsNullOrWhiteSpace(text))
                                return "名称不能为空";
                            if (text != group && existingGroups.Contains(text))
                                return "分组名称已存在";
                            return null;
                        };
                        
                        bool ok = await dlg.ShowCenteredAsync();
                        if (ok)
                        {
                            string newGroupName = dlg.Input?.Trim() ?? string.Empty;
                            if (!string.IsNullOrWhiteSpace(newGroupName) && newGroupName != group)
                            {
                                ViewModel.RenameGroup(group, newGroupName);
                            }
                        }
                    };
                    groupItem.Items.Add(renameItem);
                    
                    manageMenu.Items.Add(groupItem);
                }
                
                // 如果没有自定义分组，添加提示
                if (!hasCustomGroups) {
                    MenuFlyoutItem noGroupsItem = new MenuFlyoutItem {
                        Text = "暂无自定义分组",
                        IsEnabled = false
                    };
                    manageMenu.Items.Add(noGroupsItem);
                }
                
                // 显示管理菜单
                manageMenu.ShowAt(_groupComboBox);
            };
            contextMenu.Items.Add(manageGroupsItem);
            
            // 为 ComboBox 添加右键菜单
            _groupComboBox.ContextFlyout = contextMenu;

            // 设置R18筛选
            _r18ComboBox.Items.Add(new ComboBoxItem { Content = "全部", Tag = ViewModels.MainViewModel.R18FilterMode.All });
            _r18ComboBox.Items.Add(new ComboBoxItem { Content = "隐藏R18", Tag = ViewModels.MainViewModel.R18FilterMode.Hide });
            _r18ComboBox.Items.Add(new ComboBoxItem { Content = "仅R18", Tag = ViewModels.MainViewModel.R18FilterMode.Only });
            _r18ComboBox.SelectedIndex = 0;
            _r18ComboBox.SelectionChanged += (s, e) =>
            {
                if (_r18ComboBox.SelectedItem is ComboBoxItem item && item.Tag is ViewModels.MainViewModel.R18FilterMode mode)
                {
                    ViewModel.R18Mode = mode;
                    UpdateUI();
                }
            };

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
            ViewModel.SearchText = _searchBox.Text;
            UpdateUI();
        }

        private void ViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            // 当 ViewModel 通知 Groups 集合已更改时
            if (e.PropertyName == nameof(MainViewModel.Groups))
            {
                if (_groupComboBox != null)
                {
                    // 重新绑定数据源以强制 UI 刷新下拉列表内容
                    _groupComboBox.ItemsSource = null; // 先清空，防止某些情况下 UI 不重绘
                    _groupComboBox.ItemsSource = ViewModel.Groups;
                    _groupComboBox.SelectedItem = ViewModel.SelectedGroup;
                }
            }
            // 当播放状态相关属性变化时
            else if (e.PropertyName == nameof(MainViewModel.IsPlaying) || e.PropertyName == nameof(MainViewModel.CurrentPlayingPlaylist))
            {
                UpdatePlaybackStatusDisplay();
            }
            else if ((e.PropertyName is nameof(MainViewModel.Wallpapers) or nameof(MainViewModel.IsLoading)) && !_galleryRefreshQueued)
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

                // ComboBox styles
                if (_groupComboBox != null && res.ContainsKey("SurfaceBrush") && res["SurfaceBrush"] is SolidColorBrush cbBrush)
                {
                    var cbc = cbBrush.Color;
                    _groupComboBox.Background = new SolidColorBrush(Color.FromArgb(180, cbc.R, cbc.G, cbc.B));
                    if (res.ContainsKey("BorderBrush") && res["BorderBrush"] is SolidColorBrush cbb)
                        _groupComboBox.BorderBrush = cbb;
                    if (res.ContainsKey("TextPrimaryBrush") && res["TextPrimaryBrush"] is SolidColorBrush cbt)
                        _groupComboBox.Foreground = cbt;
                }

                if (_r18ComboBox != null && res.ContainsKey("SurfaceBrush") && res["SurfaceBrush"] is SolidColorBrush r18Brush)
                {
                    var r18c = r18Brush.Color;
                    _r18ComboBox.Background = new SolidColorBrush(Color.FromArgb(180, r18c.R, r18c.G, r18c.B));
                    if (res.ContainsKey("BorderBrush") && res["BorderBrush"] is SolidColorBrush r18bb)
                        _r18ComboBox.BorderBrush = r18bb;
                    if (res.ContainsKey("TextPrimaryBrush") && res["TextPrimaryBrush"] is SolidColorBrush r18t)
                        _r18ComboBox.Foreground = r18t;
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
            var directory = RefreshClassificationBrowser();
            var entries = ViewModel.IsLoading ? [] : directory?.Entries
                ?? ViewModel.Wallpapers.Select(wallpaper => new WallpaperGalleryEntry(wallpaper)).ToArray();
            var selection = _isBatchMode ? SelectedGalleryWallpapers().ToHashSet() : null;
            WallpaperList.ItemsSource = entries;
            if (selection is { Count: > 0 })
            {
                foreach (var entry in entries)
                    if (entry.Wallpaper is { } wallpaper && selection.Contains(wallpaper)) WallpaperList.SelectedItems.Add(entry);
            }
            UpdateBatchToolbarState();

            LoadingRing.Visibility = ViewModel.IsLoading ? Visibility.Visible : Visibility.Collapsed;
            WallpaperList.Visibility = entries.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            bool showEmpty = !ViewModel.IsLoading && entries.Length == 0;
            EmptyText.Visibility = showEmpty ? Visibility.Visible : Visibility.Collapsed;
            if (showEmpty)
            {
                GalleryEmptyTitle.Text = directory is null || ViewModel.Wallpapers.Count == 0 ? "没有找到壁纸" : "没有匹配的分类";
                GalleryEmptyHint.Text = directory is null ? "检查工坊路径或调整搜索条件后重试。"
                    : "可以换一种分组，或打开「查看全部壁纸」。";
            }

            if (resetScroll)
            {
                StopInertia();
                _wallpaperScrollViewer?.ChangeView(null, 0, null, disableAnimation: true);
            }
        }

        private void WallpaperList_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (_isBatchMode || _isDraggingGallery || e.ClickedItem is not WallpaperGalleryEntry entry) return;
            if (entry.Folder is { } folder)
            {
                OpenClassificationFolder(folder);
                return;
            }

            if (entry.Wallpaper is not { } wallpaper) return;
            ViewModel.SelectedWallpaper = wallpaper;
            if (ViewModel.Monitors.Count > 1) ShowMonitorSelectionMenu(wallpaper);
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

        private void ShowMonitorSelectionMenu(WallpaperInfo wallpaper)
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
            menuFlyout.ShowAt(this);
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
                ShowToastNotification("错误", $"麦克风按钮点击失败: {ex.Message}", true);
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
                ShowToastNotification("语音识别错误", $"语音识别启动失败: {ex.Message}\n错误代码: {ex.HResult.ToString("X8")}", true);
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
                ShowToastNotification("错误", $"停止语音识别失败: {ex.Message}", true);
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
            string action = isListening ? "停止语音搜索" : "语音搜索";
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(MicrophoneButton, action);
            ToolTipService.SetToolTip(MicrophoneButton, action);
            SearchBox.PlaceholderText = isListening ? "正在听…" : "搜索壁纸或分类词";
            if (isListening && App.Current.Resources.TryGetValue("PrimaryBrush", out var accent) && accent is Brush brush)
                VoiceIcon.Foreground = brush;
            else
                VoiceIcon.ClearValue(IconElement.ForegroundProperty);
        }

        private void CategoryBar_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateToolbarLayout();

        private void UpdateToolbarLayout()
        {
            double width = CategoryBar.ActualWidth;
            bool dock = App.Current.IsDockMode;
            bool compact = dock || (width > 0 && width < 470);
            GroupComboBox.Width = dock ? double.NaN : compact ? 76 : 124;
            R18ComboBox.Width = dock ? double.NaN : compact ? 80 : 96;
            DockClassificationToggle.Visibility = dock ? Visibility.Visible : Visibility.Collapsed;
            DockFiltersToggle.Visibility = DockClassificationToggle.Visibility;
            ClassificationToggle.Visibility = dock ? Visibility.Collapsed : Visibility.Visible;
            DockGroupLabel.Visibility = DockClassificationToggle.Visibility;
            DockRatingLabel.Visibility = DockClassificationToggle.Visibility;
            Grid.SetRow(LibraryFilterOptions, dock ? 1 : 0);
            Grid.SetColumnSpan(LibraryFilterOptions, dock ? 5 : 2);
            LibraryFilterOptions.HorizontalAlignment = dock ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
            LibraryFilterOptions.ColumnSpacing = dock ? 8 : 4;
            LibraryFilterOptions.RowSpacing = dock ? 4 : 0;
            SearchBar.Padding = dock ? new Thickness(12, 8, 12, 12) : new Thickness(16, 8, 16, 12);
            ClassificationPanel.Margin = dock ? new Thickness(12, 0, 12, 8) : new Thickness(16, 0, 16, 8);
            UpdateLibraryFilterVisibility();
            WideToolbarActions.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            CompactToolbarActions.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
            CompactCloseSidebarAction.Visibility = dock ? Visibility.Visible : Visibility.Collapsed;
            PlaybackStatusText.Visibility = width >= 640 ? Visibility.Visible : Visibility.Collapsed;
            UpdateBatchToolbarLayout(compact);
        }

        private void DockFiltersToggle_Click(object sender, RoutedEventArgs e) => UpdateLibraryFilterVisibility();

        private void CloseSidebar_Click(object sender, RoutedEventArgs e) => App.Current.CloseDockMode();

        internal void SetWallpaperPreviewsPaused(bool paused)
        {
            if (App.Current.Services.GetService(typeof(IImageCacheService)) is not IImageCacheService imageCache
                || !imageCache.SetPaused(paused) || WallpaperList.ItemsPanelRoot is not { } panel)
                return;

            foreach (var child in panel.Children)
            {
                if (child is GridViewItem { ContentTemplateRoot: WallpaperItem item }) item.RefreshPreview();
            }
        }

        private void UpdateLibraryFilterVisibility()
        {
            bool dock = App.Current.IsDockMode;
            bool expanded = DockFiltersToggle.IsChecked == true;
            LibraryFilterOptions.Visibility = !dock || expanded ? Visibility.Visible : Visibility.Collapsed;
            CategoryBar.RowSpacing = dock && expanded ? 8 : 0;
        }

        private void UpdateWindowModeButton()
        {
            bool dock = App.Current.IsDockMode;
            string action = dock ? "打开窗口" : "返回侧栏";
            WindowModeIcon.Glyph = dock ? "\uE8A7" : "\uE90F";
            ToolTipService.SetToolTip(WindowModeButton, action);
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
                        _playbackStatusText.Text = $"正在播放: {ViewModel.CurrentPlayingPlaylist}";
                        _playbackStatusText.Foreground = new SolidColorBrush(Microsoft.UI.Colors.Green);
                    }
                    else
                    {
                        _playbackStatusText.Text = "未播放";
                        _playbackStatusText.Foreground = new SolidColorBrush(Microsoft.UI.Colors.Gray);
                    }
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
                    ShowToastNotification("错误", "无法获取 Wallpaper Engine 服务");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"错误：打开 Wallpaper Engine 失败: {ex.Message}");
                ShowToastNotification("错误", $"打开 Wallpaper Engine 失败: {ex.Message}");
            }
        }

        private void BatchOperationsButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                bool wasShowingFolders = IsShowingClassificationFolders;
                // 切换批量操作模式
                _isBatchMode = !_isBatchMode;
                CompactBatchAction.IsChecked = _isBatchMode;

                // 更新批量操作按钮的图标颜色
                if (_batchOperationsButton != null)
                {
                    // 遍历视觉树找到图标元素并修改颜色
                    if (_batchOperationsButton.Content is Viewbox viewbox)
                    {
                        if (viewbox.Child is Canvas canvas)
                        {
                            foreach (var child in canvas.Children)
                            {
                                if (child is Rectangle rect)
                                {
                                    rect.Stroke = new SolidColorBrush(_isBatchMode ? Microsoft.UI.Colors.Blue : Microsoft.UI.Colors.Gray);
                                }
                                else if (child is Microsoft.UI.Xaml.Shapes.Path path)
                                {
                                    path.Stroke = new SolidColorBrush(_isBatchMode ? Microsoft.UI.Colors.Blue : Microsoft.UI.Colors.Gray);
                                }
                            }
                        }
                    }
                }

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

                if (wasShowingFolders != IsShowingClassificationFolders) UpdateUI();
                else RefreshClassificationBrowser();
                UpdateBatchToolbarState();
            }
            catch (Exception ex)
            {
                ShowToastNotification("切换批量操作失败", ex.Message);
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

                for (int i = 0; i < 5; i++) _batchToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                for (int i = 0; i < 3; i++) _batchToolbar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                AddBatchToolbarButton(_batchToolbar, 0, "全选", SelectAllButton_Click);
                AddBatchToolbarButton(_batchToolbar, 1, "加入播放列表", AddToPlaylistButton_Click);
                AddBatchToolbarButton(_batchToolbar, 2, "取消订阅…", BatchUnsubscribeButton_Click);
                AddBatchToolbarButton(_batchToolbar, 3, "加入分组", AddToGroupButton_Click);
                AddBatchToolbarButton(_batchToolbar, 4, "本次隐藏", BatchHideButton_Click);

                _batchSelectionCount = new TextBlock { FontSize = 13 };
                var toolbar = new StackPanel { Spacing = 6, Margin = new Thickness(16, 0, 16, 8) };
                toolbar.Children.Add(_batchSelectionCount);
                toolbar.Children.Add(_batchToolbar);
                _batchToolbarContainer.Children.Clear();
                _batchToolbarContainer.Children.Add(toolbar);
                WallpaperList.SelectionChanged += (_, _) => UpdateBatchToolbarState();
                UpdateBatchToolbarLayout(CategoryBar.ActualWidth < 470);
                UpdateBatchToolbarState();
                _batchToolbarContainer.Visibility = Visibility.Visible;
            }
            else if (_batchToolbar != null && _batchToolbarContainer != null)
            {
                _batchToolbar.Visibility = Visibility.Visible;
                _batchToolbarContainer.Visibility = Visibility.Visible;
            }
        }

        private void UpdateBatchToolbarLayout(bool compact)
        {
            if (_batchToolbar is null) return;
            int columns = compact ? 2 : 5;
            for (int i = 0; i < _batchToolbar.Children.Count; i++)
            {
                if (_batchToolbar.Children[i] is not FrameworkElement button) continue;
                Grid.SetRow(button, i / columns);
                Grid.SetColumn(button, i % columns);
            }
        }

        private void UpdateBatchToolbarState()
        {
            if (!_isBatchMode || _batchToolbar is null || _batchSelectionCount is null) return;
            int count = WallpaperList.SelectedItems.Count;
            bool allSelected = count > 0 && count == WallpaperList.Items.Count;
            _batchSelectionCount.Text = count == 0 ? "选择要操作的壁纸" : $"已选 {count:N0} 张壁纸";
            if (_batchToolbar.Children[0] is Button selectAll)
            {
                selectAll.Content = allSelected ? "清空选择" : "全选";
                selectAll.IsEnabled = WallpaperList.Items.Count > 0;
            }
            foreach (var button in _batchToolbar.Children.Skip(1).OfType<Button>())
                button.IsEnabled = count > 0;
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

        private void AddBatchToolbarButton(Grid parent, int column, string text, RoutedEventHandler clickHandler)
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
            Grid.SetColumn(button, column);
            parent.Children.Add(button);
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
                        MenuFlyoutItem newGroupItem = new MenuFlyoutItem { Text = "新建分组" };
                        newGroupItem.Click += async (s, args) =>
                        {
                            // 弹出新建分组对话框
                            var dlg = new InputDialog { TitleText = "新建分组", Input = string.Empty };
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
                    ShowToastNotification("提示", "请先选择要添加到分组的壁纸");
                }
            }
            catch (Exception ex)
            {
                ShowToastNotification("错误", $"批量添加分组失败: {ex.Message}");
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
                        ShowToastNotification("成功", $"已将 {selected.Length} 张壁纸添加到分组「{groupName}」。");
                    }
                }
            }
            catch (Exception ex)
            {
                ShowToastNotification("错误", $"添加到分组失败: {ex.Message}");
            }
        }

        private async void BatchHideButton_Click(object sender, RoutedEventArgs e)
        {
            var selected = SelectedGalleryWallpapers().ToArray();
            if (selected.Length == 0)
            {
                ShowToastNotification("提示", "请先选择要隐藏的壁纸。");
                return;
            }

            try
            {
                var confirm = new ContentDialog
                {
                    Title = "暂时隐藏所选壁纸",
                    Content = $"本次隐藏 {selected.Length} 张。重新加载壁纸库后会恢复显示。",
                    PrimaryButtonText = "隐藏", CloseButtonText = "取消", XamlRoot = XamlRoot,
                    DefaultButton = ContentDialogButton.Close
                };
                if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

                WallpaperList.SelectedItems.Clear();
                int count = ViewModel.RemoveWallpapers(selected);
                UpdateUI();
                ShowToastNotification("已隐藏", $"本次隐藏 {count} 张壁纸。");
            }
            catch (Exception error)
            {
                ShowToastNotification("错误", $"批量隐藏失败。{error.Message}");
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
                ShowToastNotification("错误", $"全选失败: {ex.Message}");
            }
        }



        private async void SchedulePlayButton_Click(object sender, RoutedEventArgs e)
        {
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
            }
            catch (Exception ex)
            {
                ShowToastNotification("错误", $"打开播放列表编辑器失败: {ex.Message}");
            }
        }
    }
}
