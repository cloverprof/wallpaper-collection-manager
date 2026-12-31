using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using WallArchivist.Classification;
using WallArchivist.Controls;
using WallArchivist.Services;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using WinRT.Interop;

namespace WallArchivist.Views;

internal enum UsageStatsTab
{
    Overview = 0,
    Facets = 1,
    Timeline = 2,
    Unused = 3,
    Health = 4,
    Vault = 5
}

internal sealed record UsageStatsWindowOptions(
    Func<UsageRankBy, WallpaperUsageInsights?> BuildInsights,
    Func<IReadOnlyList<MonitorInfo>> GetMonitors,
    Action<WallpaperInfo, int> ApplyWallpaper,
    Action<WallpaperInfo> LocateWallpaper,
    Func<Task> ReloadAfterVaultImportAsync,
    WallpaperUsageTracker? UsageTracker,
    PersonalDataVaultService? DataVault,
    Window? OwnerWindow,
    Action<string, string>? NotifyToast = null,
    Func<IProgress<LibraryHealthScanProgress>?, CancellationToken, Task<LibraryHealthReport>>? ScanLibraryHealthAsync = null,
    Func<Task>? ReloadAfterHealthCleanupAsync = null);

internal sealed partial class UsageStatsWindow : Window
{
    private const int ThumbnailDecodeWidth = 120;
    private const long MaxGifBytes = 32L * 1024 * 1024;
    private const int DefaultWidthDip = 940;
    private const int DefaultHeightDip = 680;
    private const int MinWidthDip = 700;
    private const int MinHeightDip = 520;
    private const int MaxShadowTargets = 16;

    private readonly UsageStatsWindowOptions _options;
    private readonly nint _hwnd;
    private readonly OverlappedPresenter _presenter;
    private readonly Grid _root;
    private readonly Border _headerScrimLayer;
    private readonly Border _footerScrimLayer;
    private readonly Grid _titleDragRegion;
    private readonly TextBlock _titleText;
    private readonly Border _livePill;
    private readonly Ellipse _liveDot;
    private readonly TextBlock _livePillText;
    private readonly StackPanel _headerActionsPanel;
    private readonly Button _refreshButton;
    private readonly InteractiveTourController _tourController;
    private readonly TourEntryChrome _tourChrome;
    private readonly StackPanel _tabStrip;
    private readonly Border _quickFindBar;
    private readonly TextBox _quickFindBox;
    private readonly TextBlock _quickFindCount;
    private readonly Button _quickFindCloseButton;
    private readonly List<TextBlock> _quickFindMatches = new();
    private int _quickFindIndex = -1;
    private readonly ScrollViewer _contentScroll;
    private readonly StackPanel _contentHost;
    private readonly Border _scrollBottomFade;
    private readonly Border _statusBar;
    private readonly TextBlock _statusText;
    private readonly Dictionary<UsageStatsTab, Button> _tabButtons = new();
    private readonly List<Image> _trackedImages = new();
    private readonly List<Action> _trackedBitmapDetachers = new();
    private readonly SemaphoreSlim _gifDecodeGate = new(3, 3);
    private readonly DispatcherTimer _liveRefreshTimer;
    private readonly Random _random = new();
    private readonly GlassControlBrushes _glassBrushes = new();
    private readonly List<TextBlock> _fixedShadowTargets = [];
    private readonly List<TextBlock> _scrolledShadowTargets = [];
    private readonly List<Border> _rimCards = [];
    private readonly double[] _tabScrollOffsets = new double[6];
    private int _tabWheelAccum;

    private CancellationTokenSource? _decodeCts;
    private int _renderGeneration;
    private bool _isClosed;
    private bool _isHidden;
    private bool _allowRealClose;
    private bool _cleanedUp;

    internal bool IsHidden => _isHidden;
    private bool _isLight;
    private bool _lastHighContrast;
    private bool _isVaultBusy;
    private SystemBackdrop? _backdrop;
    private SecondaryThemeSignature? _lastThemeSignature;
    private SecondaryGlassSurfacePalette _currentPalette;
    private TextShadowHelper? _textShadowHelper;
    private LinearGradientBrush? _glassRimBrush;
    private LinearGradientBrush? _headerScrimBrush;
    private LinearGradientBrush? _footerScrimBrush;
    private LinearGradientBrush? _scrollBottomFadeBrush;
    private Brush _activeRimBrush;

    private UsageStatsTab _activeTab = UsageStatsTab.Overview;
    private UsageRankBy _rankBy = UsageRankBy.Composite;
    private WallpaperUsageInsights? _insights;
    private IReadOnlyList<MonitorInfo> _monitors = [];

    // Pending import preview state (Layer 2 Vault)
    private VaultInspectionResult? _pendingImport;
    private VaultImportMode _pendingImportMode = VaultImportMode.Merge;
    private string? _vaultMessage;
    private bool _vaultMessageIsError;

    // Theme-reactive instance brushes (zero leaks, zero resource dictionary errors)
    private SolidColorBrush _cardBrush = new(Color.FromArgb(156, 25, 31, 46));
    private SolidColorBrush _cardSubtleBrush = new(Color.FromArgb(118, 30, 37, 54));
    private SolidColorBrush _cardHoverBrush = new(Color.FromArgb(182, 36, 44, 64));
    private SolidColorBrush _borderBrush = new(Color.FromArgb(52, 255, 255, 255));
    private SolidColorBrush _borderStrongBrush = new(Color.FromArgb(110, 122, 162, 247));
    private SolidColorBrush _textPrimaryBrush = new(Color.FromArgb(255, 240, 244, 255));
    private SolidColorBrush _textSecondaryBrush = new(Color.FromArgb(225, 200, 212, 232));
    private SolidColorBrush _accentBrush = new(Color.FromArgb(255, 122, 162, 247));
    private SolidColorBrush _accentSoftBrush = new(Color.FromArgb(52, 122, 162, 247));
    private SolidColorBrush _successBrush = new(Color.FromArgb(255, 74, 222, 128));
    private SolidColorBrush _successSoftBrush = new(Color.FromArgb(44, 74, 222, 128));
    private SolidColorBrush _warningBrush = new(Color.FromArgb(255, 251, 191, 36));
    private SolidColorBrush _warningSoftBrush = new(Color.FromArgb(44, 251, 191, 36));
    private SolidColorBrush _dangerBrush = new(Color.FromArgb(255, 248, 113, 113));
    private SolidColorBrush _dangerSoftBrush = new(Color.FromArgb(44, 248, 113, 113));
    private SolidColorBrush _trackBrush = new(Color.FromArgb(46, 255, 255, 255));
    private readonly SolidColorBrush _sectionHeaderBrush = new(Colors.Transparent);
    private readonly SolidColorBrush _statusBarGlazeBrush = new(Colors.Transparent);
    private SolidColorBrush _transparentBrush = new(Colors.Transparent);
    private SolidColorBrush _goldBrush = new(Color.FromArgb(255, 250, 204, 21));
    private SolidColorBrush _goldSoftBrush = new(Color.FromArgb(46, 250, 204, 21));
    private SolidColorBrush _goldBorderBrush = new(Color.FromArgb(120, 250, 204, 21));
    private SolidColorBrush _silverBrush = new(Color.FromArgb(255, 203, 213, 225));
    private SolidColorBrush _silverSoftBrush = new(Color.FromArgb(46, 203, 213, 225));
    private SolidColorBrush _bronzeBrush = new(Color.FromArgb(255, 217, 119, 6));
    private SolidColorBrush _bronzeSoftBrush = new(Color.FromArgb(46, 217, 119, 6));

    internal UsageStatsWindow(UsageStatsWindowOptions options, UsageStatsTab initialTab = UsageStatsTab.Overview)
    {
        _options = options;
        _activeTab = initialTab;
        Title = UiText.Get("WallArchivist · 使用统计与备份");

        _hwnd = WindowNative.GetWindowHandle(this);
        _presenter = OverlappedPresenter.Create();
        _presenter.IsResizable = true;
        _presenter.IsMinimizable = true;
        _presenter.IsMaximizable = true;
        _presenter.PreferredMinimumWidth = MinWidthDip;
        _presenter.PreferredMinimumHeight = MinHeightDip;
        AppWindow.SetPresenter(_presenter);

        WindowMaterialHelper.ApplySharedIcon(this, App.AppIconPath);

        ExtendsContentIntoTitleBar = true;
        _activeRimBrush = _borderBrush;

        _root = new Grid();
        Typography.SetNumeralAlignment(_root, FontNumeralAlignment.Tabular);
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Title bar
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Tabs
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Body
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Footer

        // Adaptive translucent scrim behind title bar + tab strip
        _headerScrimLayer = new Border
        {
            IsHitTestVisible = false,
            Background = _transparentBrush
        };
        Grid.SetRow(_headerScrimLayer, 0);
        Grid.SetRowSpan(_headerScrimLayer, 2);
        _root.Children.Add(_headerScrimLayer);

        // Custom title bar row: left drag region + right non-drag actions (Refresh + Spotlight Tour)
        var titleBarRow = new Grid { Height = 44 };
        titleBarRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleBarRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _titleDragRegion = new Grid
        {
            Height = 44,
            Padding = new Thickness(20, 0, 8, 0),
            ColumnSpacing = 10,
            Background = _transparentBrush
        };
        _titleDragRegion.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _titleDragRegion.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _titleDragRegion.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _titleDragRegion.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var headerIcon = new FontIcon
        {
            Glyph = "\uE9D9",
            FontSize = 15,
            VerticalAlignment = VerticalAlignment.Center
        };
        _titleDragRegion.Children.Add(headerIcon);

        _titleText = new TextBlock
        {
            Text = UiText.Get("使用统计与备份"),
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(_titleText, 1);
        _titleDragRegion.Children.Add(_titleText);

        _liveDot = new Ellipse
        {
            Width = 7,
            Height = 7,
            VerticalAlignment = VerticalAlignment.Center
        };
        _livePillText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        };
        var liveStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { _liveDot, _livePillText }
        };
        _livePill = new Border
        {
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 3, 8, 3),
            VerticalAlignment = VerticalAlignment.Center,
            Child = liveStack,
            Visibility = Visibility.Collapsed
        };
        Grid.SetColumn(_livePill, 3);
        _titleDragRegion.Children.Add(_livePill);

        _refreshButton = new Button
        {
            Height = 32,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(0),
            Background = _transparentBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Children =
                {
                    new FontIcon { Glyph = "\uE72C", FontSize = 12 },
                    new TextBlock { Text = UiText.Get("刷新"), FontSize = 12 }
                }
            }
        };
        AutomationProperties.SetName(_refreshButton, UiText.Get("刷新统计与备份状态"));
        _refreshButton.Click += (_, _) =>
        {
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            if (_activeTab == UsageStatsTab.Health)
                StartHealthScan(force: true);
            else
                RefreshAndRender();
        };

        string profileDir = LocalDataPaths.ProfileDirectory;
        _tourController = new InteractiveTourController(
            _root,
            tourId: "usage-stats",
            profileDirectory: profileDir,
            options: new InteractiveTourOptions(CaptionTopClearance: 44.0));
        _tourChrome = TourChromeHelper.CreateEntry(
            tourId: "usage-stats",
            profileDirectory: profileDir,
            startTourAction: StartUsageStatsTour,
            interactionDismissScope: _root,
            compact: false);

        _headerActionsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 148, 0),
            Children = { _refreshButton, _tourChrome.Root }
        };
        Grid.SetColumn(_headerActionsPanel, 1);

        titleBarRow.Children.Add(_titleDragRegion);
        titleBarRow.Children.Add(_headerActionsPanel);
        _root.Children.Add(titleBarRow);

        // Navigation Tab Strip (compact Fluent 2 segmented track)
        _tabStrip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2
        };
        AddTabButton(UsageStatsTab.Overview, "\uE9D9", UiText.Get("总览与排行"));
        AddTabButton(UsageStatsTab.Facets, "\uE8EC", UiText.Get("作品与角色"));
        AddTabButton(UsageStatsTab.Timeline, "\uE81C", UiText.Get("最近切换"));
        AddTabButton(UsageStatsTab.Unused, "\uE734", UiText.Get("尚未使用"));
        AddTabButton(UsageStatsTab.Health, "\uE9D5", UiText.Get("维护与体检"));
        AddTabButton(UsageStatsTab.Vault, "\uE72E", UiText.Get("数据备份"));

        _tabSegmentTrack = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(2),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(20, 2, 20, 10),
            Child = _tabStrip
        };
        _tabSegmentTrack.PointerWheelChanged += OnTabStripPointerWheelChanged;

        var tabBar = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = _tabSegmentTrack
        };
        Grid.SetRow(tabBar, 1);
        _root.Children.Add(tabBar);

        // Collapsible quick-find bar (opened on Ctrl+F, dismissed on Esc)
        _quickFindBox = new TextBox
        {
            PlaceholderText = UiText.Get("查找当前页内容…"),
            Height = 32,
            Padding = new Thickness(10, 0, 8, 0),
            CornerRadius = new CornerRadius(6),
            MinWidth = 200,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        if (Application.Current?.Resources.TryGetValue("GlassCompactTextBoxStyle", out var quickFindStyleObj) == true
            && quickFindStyleObj is Style quickFindStyle)
        {
            _quickFindBox.Style = quickFindStyle;
        }
        _quickFindBox.TextChanged += (_, _) => RunQuickFind(jumpToNext: false);
        _quickFindBox.KeyDown += (_, ke) =>
        {
            if (ke.Key == VirtualKey.Enter)
            {
                ke.Handled = true;
                RunQuickFind(jumpToNext: true);
            }
        };
        _quickFindCount = new TextBlock
        {
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(_quickFindCount, FontNumeralAlignment.Tabular);
        _quickFindCloseButton = new Button
        {
            Width = 32,
            Height = 32,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(0),
            Background = _transparentBrush,
            Content = new FontIcon { Glyph = "\uE711", FontSize = 12 }
        };
        AutomationProperties.SetName(_quickFindCloseButton, UiText.Get("关闭查找栏"));
        _quickFindCloseButton.Click += (_, _) => CloseQuickFind();

        var quickFindGrid = new Grid { ColumnSpacing = 8 };
        quickFindGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        quickFindGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        quickFindGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        quickFindGrid.Children.Add(_quickFindBox);
        Grid.SetColumn(_quickFindCount, 1);
        quickFindGrid.Children.Add(_quickFindCount);
        Grid.SetColumn(_quickFindCloseButton, 2);
        quickFindGrid.Children.Add(_quickFindCloseButton);

        _quickFindBar = new Border
        {
            Visibility = Visibility.Collapsed,
            Padding = new Thickness(20, 8, 20, 8),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = quickFindGrid
        };

        var bodyStack = new Grid();
        bodyStack.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        bodyStack.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        bodyStack.Children.Add(_quickFindBar);

        // Scrollable body
        _contentHost = new StackPanel
        {
            Spacing = 14,
            Padding = new Thickness(20, 14, 20, 36)
        };
        _contentScroll = new ScrollViewer
        {
            Content = _contentHost,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetRow(_contentScroll, 1);
        bodyStack.Children.Add(_contentScroll);
        // 32px bottom fade sits directly above the status footer so scrolled rows soften cleanly instead of overprinting footer text.
        _scrollBottomFade = new Border
        {
            Height = 32,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false,
            Background = _transparentBrush
        };
        Grid.SetRow(_scrollBottomFade, 1);
        bodyStack.Children.Add(_scrollBottomFade);
        Grid.SetRow(bodyStack, 2);
        _root.Children.Add(bodyStack);

        // Footer status bar with adaptive edge scrim
        _footerScrimLayer = new Border
        {
            IsHitTestVisible = false,
            Background = _transparentBrush
        };
        Grid.SetRow(_footerScrimLayer, 3);
        _root.Children.Add(_footerScrimLayer);

        _statusText = new TextBlock
        {
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            IsTextSelectionEnabled = true
        };
        Typography.SetNumeralAlignment(_statusText, FontNumeralAlignment.Tabular);
        _statusBar = new Border
        {
            Padding = new Thickness(20, 9, 20, 10),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = _statusText
        };
        Grid.SetRow(_statusBar, 3);
        _root.Children.Add(_statusBar);

        _fixedShadowTargets.Add(_titleText);
        _fixedShadowTargets.Add(_livePillText);
        _fixedShadowTargets.Add(_statusText);

        Content = _root;

        try { SetTitleBar(_titleDragRegion); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { }

        _tabBarBorder = tabBar;
        _headerIcon = headerIcon;

        SizeAndCenterWindow();
        ApplyTheme(ThemeService.Active);
        _root.Loaded += OnRootLoaded;
        _root.SizeChanged += OnRootSizeChanged;
        _root.PreviewKeyDown += OnRootPreviewKeyDown;
        ThemeService.Active.ThemeChanged += OnThemeChanged;
        RatingLabels.ModeChanged -= OnRatingModeChanged;
        RatingLabels.ModeChanged += OnRatingModeChanged;
        AppWindow.Closing += OnAppWindowClosing;
        Closed += OnWindowClosed;

        if (_options.UsageTracker is not null)
            _options.UsageTracker.Changed += OnTrackerChanged;

        // Only runs while this dashboard window is open
        _liveRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _liveRefreshTimer.Tick += OnLiveRefreshTimerTick;
        _liveRefreshTimer.Start();

        RefreshAndRender();
    }

    private readonly Border _tabBarBorder;
    private readonly Border _tabSegmentTrack;
    private readonly FontIcon _headerIcon;

    internal void SelectTab(UsageStatsTab tab)
    {
        if (_isClosed) return;
        if (_isHidden)
        {
            _isHidden = false;
            _activeTab = tab;
            RatingLabels.ModeChanged -= OnRatingModeChanged;
            RatingLabels.ModeChanged += OnRatingModeChanged;
            MemoryTrimHelper.RegisterWindowOpened();
            ApplyTheme(ThemeService.Active);
            _liveRefreshTimer.Start();
            UpdateTabStyles();
            RefreshAndRender(keepScroll: false);
            AppWindow.Show();
            WindowMaterialHelper.BringToFront(this);
            if (!ThemeService.Active.IsHighContrast && _tabButtons.TryGetValue(_activeTab, out var activeTabBtn))
                activeTabBtn.Focus(FocusState.Pointer);
            return;
        }
        if (_activeTab != tab)
        {
            SwitchToTab(tab, restoreTabScroll: false);
        }
        WindowMaterialHelper.BringToFront(this);
    }

    private void SwitchToTab(UsageStatsTab tab, bool restoreTabScroll = true)
    {
        if (_isClosed || _activeTab == tab) return;
        _tabScrollOffsets[(int)_activeTab] = _contentScroll.VerticalOffset;
        _activeTab = tab;
        UpdateTabStyles();
        RenderActiveTab(keepScroll: false, restoreTabScroll: restoreTabScroll);
    }

    private void HideForReuse()
    {
        if (_isClosed || _isHidden) return;
        _isHidden = true;
        RatingLabels.ModeChanged -= OnRatingModeChanged;
        _liveRefreshTimer.Stop();
        CancelHealthScan();
        CancelDecodes();
        ClearTrackedImages();
        CloseQuickFind();
        _textShadowHelper?.Clear();
        _scrolledShadowTargets.Clear();
        _rimCards.Clear();
        Array.Clear(_tabScrollOffsets);
        _tabWheelAccum = 0;
        _kpiGrid = null;
        _kpiCards = null;
        _kpiTwoByTwo = null;
        _leaderboardWide = null;
        _quickFindMatches.Clear();
        _contentHost.Children.Clear();
        _healthReport = null;
        _healthError = null;
        _insights = null;
        _pendingImport = null;
        WindowMaterialHelper.SuspendForHide(this);
        _lastThemeSignature = null;
        AppWindow.Hide();
        MemoryTrimHelper.RegisterWindowClosed(compactLoh: true);
    }

    internal void ForceClose()
    {
        _allowRealClose = true;
        if (_isClosed) return;
        try { Close(); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
    }

    private void AddTabButton(UsageStatsTab tab, string glyph, string label)
    {
        int shortcutNumber = (int)tab + 1;
        var btn = new Button
        {
            Height = 32,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 0, 10, 0),
            BorderThickness = new Thickness(1),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Children =
                {
                    new FontIcon { Glyph = glyph, FontSize = 12 },
                    new TextBlock { Text = label, FontSize = 13, FontWeight = FontWeights.Medium }
                }
            }
        };
        AutomationProperties.SetName(btn, label);
        ToolTipService.SetToolTip(btn, UiText.Format($"{label}  Alt+{shortcutNumber}"));
        btn.Click += (_, _) =>
        {
            if (_activeTab == tab) return;
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            SwitchToTab(tab);
        };
        _tabButtons[tab] = btn;
        _tabStrip.Children.Add(btn);
    }

    private void OnTabStripPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_isClosed || _tourController.IsActive) return;
        int delta = e.GetCurrentPoint(_tabSegmentTrack).Properties.MouseWheelDelta;
        int next = StudioWorkspaceSelector.StepTabByWheel(ref _tabWheelAccum, delta, (int)_activeTab, 6);
        if (next != (int)_activeTab)
        {
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            SwitchToTab((UsageStatsTab)next);
        }
        e.Handled = true;
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (_isClosed || _isHidden) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosed || _isHidden) return;
            bool prevLight = _isLight;
            bool prevHc = _lastHighContrast;
            if (!ApplyTheme(ThemeService.Active)) return;
            // Owned SolidColorBrushes already update in-place inside ApplyTheme; only rebuild
            // the tab visual tree when light/dark or HighContrast mode actually switches.
            if (prevLight != _isLight || prevHc != _lastHighContrast)
                RenderActiveTab(keepScroll: true);
        });
    }

    private void OnRatingModeChanged()
    {
        if (_isClosed || _isHidden) return;
        if (_activeTab is not (UsageStatsTab.Vault or UsageStatsTab.Health))
            RenderActiveTab(keepScroll: true);
    }

    private void OnTrackerChanged(object? sender, EventArgs e)
    {
        if (_isClosed || _isHidden) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosed || _isHidden || _activeTab is UsageStatsTab.Vault or UsageStatsTab.Health) return;
            RefreshAndRender(keepScroll: true);
        });
    }

    private void OnLiveGlassChanged()
    {
        if (_isClosed || _isHidden) return;
        ApplyTheme(ThemeService.Active);
    }

    private bool ApplyTheme(ThemeService themes)
    {
        var signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(themes, this);
        if (_lastThemeSignature == signature)
            return false;

        WindowMaterialHelper.Sync(this, _root, ref _backdrop, OnLiveGlassChanged);
        signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(themes, this);
        _lastThemeSignature = signature;
        var palette = WindowMaterialHelper.ComputeSurfacePalette(signature);
        _currentPalette = palette;
        _isLight = palette.IsLight;
        _lastHighContrast = themes.IsHighContrast;
        Color accent = GetThemeAccentColor(themes);

        _glassBrushes.Update(
            palette,
            accent,
            themes.IsHighContrast,
            ThemeService.Brush("BackgroundBrush").Color,
            ThemeService.Brush("TextPrimaryBrush").Color,
            ThemeService.Brush("PrimaryBrush").Color);

        WindowMaterialHelper.SetBrushColor(_cardBrush, palette.Card);
        WindowMaterialHelper.SetBrushColor(_cardSubtleBrush, palette.PanelSubtle);
        WindowMaterialHelper.SetBrushColor(_cardHoverBrush, palette.CardHover);
        WindowMaterialHelper.SetBrushColor(_sectionHeaderBrush, Colors.Transparent);
        WindowMaterialHelper.SetBrushColor(_borderBrush, palette.BorderHairline);
        WindowMaterialHelper.SetBrushColor(_textPrimaryBrush, palette.TextPrimary);
        WindowMaterialHelper.SetBrushColor(_textSecondaryBrush, palette.TextSecondary);

        if (themes.IsHighContrast)
        {
            var textPrimary = WindowMaterialHelper.ToWinUiColor(palette.TextPrimary);
            var panelSubtle = WindowMaterialHelper.ToWinUiColor(palette.PanelSubtle);
            var borderHairline = WindowMaterialHelper.ToWinUiColor(palette.BorderHairline);
            _borderStrongBrush.Color = textPrimary;
            _accentBrush.Color = accent;
            _accentSoftBrush.Color = panelSubtle;
            _successBrush.Color = textPrimary;
            _successSoftBrush.Color = panelSubtle;
            _warningBrush.Color = textPrimary;
            _warningSoftBrush.Color = panelSubtle;
            _dangerBrush.Color = textPrimary;
            _dangerSoftBrush.Color = panelSubtle;
            _trackBrush.Color = borderHairline;
            _goldBrush.Color = textPrimary;
            _goldSoftBrush.Color = panelSubtle;
            _goldBorderBrush.Color = borderHairline;
            _silverBrush.Color = textPrimary;
            _silverSoftBrush.Color = panelSubtle;
            _bronzeBrush.Color = textPrimary;
            _bronzeSoftBrush.Color = panelSubtle;
        }
        else if (_isLight)
        {
            _borderStrongBrush.Color = Color.FromArgb(135, accent.R, accent.G, accent.B);
            _accentBrush.Color = Color.FromArgb(255, accent.R, accent.G, accent.B);
            _accentSoftBrush.Color = Color.FromArgb(34, accent.R, accent.G, accent.B);
            _successBrush.Color = Color.FromArgb(255, 21, 128, 61);
            _successSoftBrush.Color = Color.FromArgb(30, 34, 197, 94);
            _warningBrush.Color = Color.FromArgb(255, 180, 83, 9);
            _warningSoftBrush.Color = Color.FromArgb(30, 245, 158, 11);
            _dangerBrush.Color = Color.FromArgb(255, 185, 28, 28);
            _dangerSoftBrush.Color = Color.FromArgb(28, 239, 68, 68);
            _trackBrush.Color = Color.FromArgb(26, 15, 23, 42);
            _goldBrush.Color = Color.FromArgb(255, 180, 83, 9);
            _goldSoftBrush.Color = Color.FromArgb(34, 180, 83, 9);
            _goldBorderBrush.Color = Color.FromArgb(120, 180, 83, 9);
            _silverBrush.Color = Color.FromArgb(255, 71, 85, 105);
            _silverSoftBrush.Color = Color.FromArgb(30, 71, 85, 105);
            _bronzeBrush.Color = Color.FromArgb(255, 154, 52, 18);
            _bronzeSoftBrush.Color = Color.FromArgb(32, 154, 52, 18);
        }
        else
        {
            _borderStrongBrush.Color = Color.FromArgb(140, accent.R, accent.G, accent.B);
            _accentBrush.Color = Color.FromArgb(255, accent.R, accent.G, accent.B);
            _accentSoftBrush.Color = Color.FromArgb(48, accent.R, accent.G, accent.B);
            _successBrush.Color = Color.FromArgb(255, 74, 222, 128);
            _successSoftBrush.Color = Color.FromArgb(38, 74, 222, 128);
            _warningBrush.Color = Color.FromArgb(255, 251, 191, 36);
            _warningSoftBrush.Color = Color.FromArgb(38, 251, 191, 36);
            _dangerBrush.Color = Color.FromArgb(255, 248, 113, 113);
            _dangerSoftBrush.Color = Color.FromArgb(38, 248, 113, 113);
            _trackBrush.Color = Color.FromArgb(42, 255, 255, 255);
            _goldBrush.Color = Color.FromArgb(255, 250, 204, 21);
            _goldSoftBrush.Color = Color.FromArgb(46, 250, 204, 21);
            _goldBorderBrush.Color = Color.FromArgb(120, 250, 204, 21);
            _silverBrush.Color = Color.FromArgb(255, 203, 213, 225);
            _silverSoftBrush.Color = Color.FromArgb(46, 203, 213, 225);
            _bronzeBrush.Color = Color.FromArgb(255, 217, 119, 6);
            _bronzeSoftBrush.Color = Color.FromArgb(46, 217, 119, 6);
        }

        WindowMaterialHelper.SetBrushColor(_statusBarGlazeBrush, palette.PanelSubtle);

        var chromeRim = WindowMaterialHelper.UpdateGlassRimBrush(
            ref _glassRimBrush,
            palette.IsTranslucent && !themes.IsHighContrast,
            _isLight,
            _borderBrush);
        _activeRimBrush = chromeRim;

        bool useScrim = palette.IsTranslucent && !themes.IsHighContrast;
        _headerScrimLayer.Background = useScrim
            ? WindowMaterialHelper.UpdateAdaptiveTextScrimBrush(ref _headerScrimBrush, palette, bottomToTop: false) ?? _transparentBrush
            : _transparentBrush;
        _footerScrimLayer.Background = useScrim
            ? WindowMaterialHelper.UpdateAdaptiveTextScrimBrush(ref _footerScrimBrush, palette, bottomToTop: true) ?? _transparentBrush
            : _transparentBrush;
        _scrollBottomFade.Background = useScrim
            ? UpdateScrollBottomFadeBrush(ref _scrollBottomFadeBrush, _isLight)
            : _transparentBrush;

        _headerIcon.Foreground = _accentBrush;
        _titleText.Foreground = _textPrimaryBrush;
        _tabSegmentTrack.Background = _glassBrushes.Card;
        _tabSegmentTrack.BorderBrush = _activeRimBrush;
        _tabBarBorder.BorderBrush = _borderBrush;
        _statusBar.Background = _statusBarGlazeBrush;
        _statusBar.BorderBrush = _borderBrush;
        _statusText.Foreground = _textSecondaryBrush;
        _quickFindBar.Background = _cardSubtleBrush;
        _quickFindBar.BorderBrush = _borderBrush;
        _quickFindCount.Foreground = _textSecondaryBrush;
        _quickFindCloseButton.Foreground = _textPrimaryBrush;
        _refreshButton.Background = _transparentBrush;
        _refreshButton.BorderBrush = _transparentBrush;
        _refreshButton.Foreground = _textPrimaryBrush;

        for (int i = 0; i < _rimCards.Count; i++)
            _rimCards[i].BorderBrush = _activeRimBrush;

        WindowMaterialHelper.ApplyTitleBarColors(this, _textPrimaryBrush.Color);
        _tourChrome.UpdateTheme(_textPrimaryBrush.Color, _accentBrush);

        UpdateTabStyles();
        RefreshReadabilityTextShadows(themes);
        return true;
    }

    private void RefreshReadabilityTextShadows(ThemeService? themes = null)
    {
        if (_isClosed || _isHidden || _root.XamlRoot is null) return;
        themes ??= ThemeService.Active;
        var readability = WindowMaterialHelper.ComputeSecondaryReadability(themes, _currentPalette);
        WindowMaterialHelper.ApplyReadabilityTextShadows(
            ref _textShadowHelper,
            _root,
            "UsageStatsTextShadowHost",
            readability,
            _fixedShadowTargets,
            _contentScroll,
            _scrolledShadowTargets,
            insertIndex: 0);
        if (_root.Children.OfType<Canvas>().FirstOrDefault(c => c.Name == "UsageStatsTextShadowHost") is { } host)
            Grid.SetRowSpan(host, 4);
    }

    private void RegisterScrolledShadowTarget(TextBlock target)
    {
        if (_fixedShadowTargets.Count + _scrolledShadowTargets.Count >= MaxShadowTargets)
            return;
        _scrolledShadowTargets.Add(target);
    }

    private void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        if (_isClosed) return;
        if (!ThemeService.Active.IsHighContrast && _tabButtons.TryGetValue(_activeTab, out var activeTabBtn))
            activeTabBtn.Focus(FocusState.Pointer);
        UpdateHeaderActionsRightMargin();
        _tourChrome.UpdateCompactMode(_root.ActualWidth < 820);
        _tourChrome.ScheduleFirstVisitHintIfUnseen();
        RefreshReadabilityTextShadows();
    }

    private void UpdateHeaderActionsRightMargin()
    {
        try
        {
            double scale = _root.XamlRoot?.RasterizationScale ?? 1.0;
            if (scale <= 0) scale = 1.0;
            int insetPx = AppWindow.TitleBar.RightInset;
            double rightDip = insetPx > 0 ? Math.Ceiling(insetPx / scale) + 8.0 : 148.0;
            _headerActionsPanel.Margin = new Thickness(4, 0, Math.Max(rightDip, 140.0), 0);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _headerActionsPanel.Margin = new Thickness(4, 0, 148.0, 0);
        }
    }

    private void StartUsageStatsTour()
    {
        if (_isClosed) return;
        var steps = new List<InteractiveTourStep>
        {
            new(
                Id: "overview-rankings",
                Title: UiText.Get("总览与常用排行"),
                Body: UiText.Get("查看亮屏时长、最长连用纪录，以及按综合热度排序的常用壁纸。"),
                ResolveTarget: () => _tabButtons.TryGetValue(UsageStatsTab.Overview, out var btn) ? btn : _tabStrip,
                PreferredPlacement: TourPlacementSide.Bottom,
                SpotlightPadding: TourSpotlightMath.DenseToolbarSpotlightPadding),
            new(
                Id: "vault-backups",
                Title: UiText.Get("查看数据备份"),
                Body: UiText.Get("在这里管理自动快照、跨机迁移包和外部同步目录。"),
                ResolveTarget: () => _tabButtons.TryGetValue(UsageStatsTab.Vault, out var btn) ? btn : _tabStrip,
                PreferredPlacement: TourPlacementSide.Bottom,
                SpotlightPadding: TourSpotlightMath.DenseToolbarSpotlightPadding),
            new(
                Id: "live-and-refresh",
                Title: UiText.Get("实时状态与刷新"),
                Body: UiText.Get("查看当前亮屏计时状态，随时点击刷新以同步最新统计与备份。"),
                ResolveTarget: () => _refreshButton,
                PreferredPlacement: TourPlacementSide.Bottom,
                SpotlightPadding: TourSpotlightMath.DenseToolbarSpotlightPadding,
                ResolveHighlightTargets: () => _livePill.Visibility == Visibility.Visible
                    ? new FrameworkElement?[] { _livePill, _refreshButton }
                    : new FrameworkElement?[] { _refreshButton })
        };

        _tourController.Start(steps);
    }

    private static Color GetThemeAccentColor(ThemeService themes)
    {
        if (themes.AccentColor.A > 0)
            return themes.AccentColor;
        try
        {
            if (ThemeService.Brush("PrimaryBrush") is SolidColorBrush sb && sb.Color.A > 0)
                return sb.Color;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        return Color.FromArgb(255, 240, 244, 255);
    }

    private void UpdateTabStyles()
    {
        foreach (var (tab, btn) in _tabButtons)
        {
            bool active = tab == _activeTab;
            btn.Background = active ? _glassBrushes.CardOn : _transparentBrush;
            btn.BorderBrush = active ? _glassBrushes.BorderHover : _transparentBrush;
            btn.Foreground = active ? _glassBrushes.TextPrimary : _glassBrushes.TextSecondary;
            btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void RefreshAndRender(bool keepScroll = false)
    {
        if (_isClosed) return;
        _monitors = _options.GetMonitors();
        _insights = _options.BuildInsights(_rankBy);
        UpdateLiveHeaderPill();
        RenderActiveTab(keepScroll);
    }

    private void UpdateLiveHeaderPill()
    {
        if (_isClosed) return;
        if (_insights is null || string.IsNullOrWhiteSpace(_insights.CurrentActiveWallpaperKey))
        {
            _livePill.Visibility = Visibility.Collapsed;
            return;
        }

        _livePill.Visibility = Visibility.Visible;
        _livePill.Background = _cardSubtleBrush;
        _livePill.BorderBrush = _borderBrush;
        _livePillText.Foreground = _textSecondaryBrush;
        if (_insights.IsCurrentlyViewing)
        {
            _liveDot.Fill = _successBrush;
            _livePillText.Text = UiText.Get("亮屏计时中");
        }
        else
        {
            _liveDot.Fill = _warningBrush;
            _livePillText.Text = UiText.Get("计时已暂停（锁屏/息屏）");
        }
    }

    private void RenderActiveTab(bool keepScroll, bool restoreTabScroll = false)
    {
        if (_isClosed) return;
        double savedOffset = keepScroll
            ? _contentScroll.VerticalOffset
            : (restoreTabScroll ? _tabScrollOffsets[(int)_activeTab] : 0);

        if (_activeTab != UsageStatsTab.Health)
            CancelHealthScan();
        CancelDecodes();
        ClearTrackedImages();
        _scrolledShadowTargets.Clear();
        _rimCards.Clear();
        _healthLoadingText = null;
        _kpiGrid = null;
        _kpiCards = null;
        _kpiTwoByTwo = null;
        _leaderboardWide = null;
        _contentHost.Children.Clear();

        switch (_activeTab)
        {
            case UsageStatsTab.Overview:
                RenderOverviewTab();
                break;
            case UsageStatsTab.Facets:
                RenderFacetsTab();
                break;
            case UsageStatsTab.Timeline:
                RenderTimelineTab();
                break;
            case UsageStatsTab.Unused:
                RenderUnusedTab();
                break;
            case UsageStatsTab.Health:
                RenderHealthTab();
                break;
            case UsageStatsTab.Vault:
                RenderVaultTab();
                break;
        }

        UpdateFooterStatus();
        RefreshReadabilityTextShadows();

        if (savedOffset <= 0)
            _contentScroll.ChangeView(null, 0, null, disableAnimation: true);
        else
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isClosed && !_isHidden)
                    _contentScroll.ChangeView(null, savedOffset, null, disableAnimation: true);
            });
    }

    private void UpdateFooterStatus()
    {
        if (_isClosed) return;
        if (_activeTab == UsageStatsTab.Health)
        {
            if (_healthScanning)
            {
                _statusText.Text = FormatHealthScanStatus();
                return;
            }
            _statusText.Text = _healthReport is { } hr
                ? UiText.Format($"共扫描 {hr.TotalWallpapers:N0} 张壁纸 · 残缺 {hr.CorruptProjects.Length:N0} · 缺失预览 {hr.MissingPreviews.Length:N0} · 孤立配置 {hr.OrphanedRecords.Length:N0}")
                : UiText.Get("只读扫描壁纸库健康状况，清理孤立配置时自动保留 .previous 备份。");
            return;
        }
        if (_activeTab == UsageStatsTab.Vault && _options.DataVault is { } vault)
        {
            var last = vault.LastAutoBackupUtc;
            _statusText.Text = last is not null
                ? UiText.Format($"备份目录：{vault.AutoBackupDirectory} · 上次：{last.Value.ToLocalTime():yyyy-MM-dd HH:mm}")
                : UiText.Format($"备份目录：{vault.AutoBackupDirectory}");
            return;
        }

        if (_insights is { } ins)
        {
            string hookState = _options.UsageTracker?.GetStatus().SystemHooksRegistered == true
                ? UiText.Get("系统息屏/锁屏感知已开启")
                : UiText.Get("基础计时模式");
            _statusText.Text = UiText.Format($"更新于 {ins.GeneratedAtUtc.ToLocalTime():HH:mm:ss} · {hookState} · 每 30 秒自动刷新");
        }
        else
        {
            _statusText.Text = UiText.Get("统计引擎尚未初始化。");
        }
    }

    private Border CreateCard(UIElement child, Thickness? padding = null, bool subtle = false, SolidColorBrush? borderOverride = null)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = subtle ? _cardSubtleBrush : _cardBrush,
            BorderBrush = borderOverride ?? _activeRimBrush,
            BorderThickness = new Thickness(1),
            Padding = padding ?? new Thickness(14, 12, 14, 12),
            Child = child
        };
        if (borderOverride is null)
            _rimCards.Add(card);
        return card;
    }

    private FrameworkElement BuildThumbnailBox(WallpaperInfo? wallpaper, double width, double height, int generation, CancellationToken token)
    {
        var placeholder = new FontIcon
        {
            Glyph = "\uE91B",
            FontSize = Math.Max(14, height * 0.34),
            Foreground = _textSecondaryBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var image = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        _trackedImages.Add(image);

        var grid = new Grid
        {
            Width = width,
            Height = height,
            Background = _cardSubtleBrush,
            Children = { placeholder, image }
        };

        string? path = wallpaper?.PreviewPath;
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            _ = LoadBoundedThumbnailAsync(image, placeholder, path, generation, token);

        return new Border
        {
            Width = width,
            Height = height,
            CornerRadius = new CornerRadius(6),
            BorderBrush = _borderBrush,
            BorderThickness = new Thickness(1),
            Child = grid
        };
    }

    private async Task LoadBoundedThumbnailAsync(Image image, FontIcon placeholder, string path, int generation, CancellationToken token)
    {
        try
        {
            if (token.IsCancellationRequested || _isClosed || generation != _renderGeneration) return;

            if (path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
            {
                bool acquired = false;
                WriteableBitmap? wb = null;
                try
                {
                    await _gifDecodeGate.WaitAsync(token);
                    acquired = true;
                    if (token.IsCancellationRequested || _isClosed || _isHidden || generation != _renderGeneration) return;
                    wb = await DecodeGifFirstFrameAsync(path, ThumbnailDecodeWidth, token);
                }
                finally
                {
                    if (acquired)
                    {
                        try { _gifDecodeGate.Release(); } catch (ObjectDisposedException) { }
                    }
                }
                if (wb is null || token.IsCancellationRequested || _isClosed || _isHidden || generation != _renderGeneration) return;
                image.Source = wb;
                placeholder.Visibility = Visibility.Collapsed;
                return;
            }

            var bmp = new BitmapImage
            {
                DecodePixelWidth = ThumbnailDecodeWidth,
                DecodePixelType = DecodePixelType.Physical,
                CreateOptions = BitmapCreateOptions.IgnoreImageCache
            };
            RoutedEventHandler? onOpened = null;
            ExceptionRoutedEventHandler? onFailed = null;
            void DetachBitmapHandlers()
            {
                if (onOpened is not null) { bmp.ImageOpened -= onOpened; onOpened = null; }
                if (onFailed is not null) { bmp.ImageFailed -= onFailed; onFailed = null; }
            }
            onOpened = (_, _) =>
            {
                DetachBitmapHandlers();
                if (generation == _renderGeneration && !_isClosed && !_isHidden)
                    placeholder.Visibility = Visibility.Collapsed;
            };
            onFailed = (_, _) => DetachBitmapHandlers();
            bmp.ImageOpened += onOpened;
            bmp.ImageFailed += onFailed;
            _trackedBitmapDetachers.Add(DetachBitmapHandlers);
            bmp.UriSource = new Uri(path);
            if (!token.IsCancellationRequested && !_isClosed && !_isHidden && generation == _renderGeneration)
                image.Source = bmp;
            else
                DetachBitmapHandlers();
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException or UnauthorizedAccessException or COMException or ArgumentException or NotSupportedException)
        {
            // Keep placeholder gracefully on cancellation or missing/corrupt preview
        }
    }

    private static async Task<WriteableBitmap?> DecodeGifFirstFrameAsync(string path, int targetWidth, CancellationToken token)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists || !NativeImageStreamGuard.IsReadableSize((ulong)fi.Length, (ulong)MaxGifBytes)) return null;

        using var ras = await ThemeArtwork.OpenNativeReadStreamAsync(path, token);
        token.ThrowIfCancellationRequested();
        if (!NativeImageStreamGuard.IsReadableSize(ras.Size, (ulong)MaxGifBytes)) return null;
        var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.GifDecoderId, ras);
        token.ThrowIfCancellationRequested();
        if (decoder.FrameCount == 0 || decoder.PixelWidth == 0 || decoder.PixelHeight == 0) return null;

        uint scaledW = Math.Max(1u, Math.Min((uint)Math.Max(1, targetWidth), decoder.PixelWidth));
        uint scaledH = Math.Max(1u, (uint)Math.Round(decoder.PixelHeight * ((double)scaledW / decoder.PixelWidth)));
        var transform = new BitmapTransform
        {
            ScaledWidth = scaledW,
            ScaledHeight = scaledH,
            InterpolationMode = BitmapInterpolationMode.Fant
        };
        var frame = await decoder.GetFrameAsync(0);
        token.ThrowIfCancellationRequested();
        var pixels = await frame.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            transform,
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage);

        byte[] bgra = pixels.DetachPixelData();
        if (token.IsCancellationRequested) return null;

        var wb = new WriteableBitmap((int)scaledW, (int)scaledH);
        using (var pixelStream = wb.PixelBuffer.AsStream())
        {
            await pixelStream.WriteAsync(bgra, 0, bgra.Length, token);
        }
        wb.Invalidate();
        return wb;
    }

    private static LinearGradientBrush UpdateScrollBottomFadeBrush(ref LinearGradientBrush? cached, bool isLight)
    {
        byte peak = isLight ? (byte)168 : (byte)132;
        byte mid = isLight ? (byte)76 : (byte)58;
        byte r = isLight ? (byte)248 : (byte)10;
        byte g = isLight ? (byte)250 : (byte)14;
        byte b = isLight ? (byte)253 : (byte)22;
        if (cached is null || cached.GradientStops.Count != 3)
        {
            cached = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0),
                EndPoint = new Windows.Foundation.Point(0, 1)
            };
            cached.GradientStops.Add(new GradientStop { Offset = 0.0, Color = Color.FromArgb(0, r, g, b) });
            cached.GradientStops.Add(new GradientStop { Offset = 0.55, Color = Color.FromArgb(mid, r, g, b) });
            cached.GradientStops.Add(new GradientStop { Offset = 1.0, Color = Color.FromArgb(peak, r, g, b) });
            return cached;
        }
        cached.GradientStops[0].Color = Color.FromArgb(0, r, g, b);
        cached.GradientStops[1].Color = Color.FromArgb(mid, r, g, b);
        cached.GradientStops[2].Color = Color.FromArgb(peak, r, g, b);
        return cached;
    }

    private FrameworkElement BuildApplyActionButton(WallpaperInfo wallpaper, bool compact = true)
    {
        var padding = new Thickness(12, 0, 12, 0);
        if (_monitors.Count > 1)
        {
            var split = new SplitButton
            {
                Content = UiText.Get("设为壁纸"),
                Height = 32,
                MinHeight = 32,
                Padding = padding,
                VerticalContentAlignment = VerticalAlignment.Center,
                FontSize = 12,
                CornerRadius = new CornerRadius(6)
            };
            split.Click += (_, _) =>
            {
                UiSoundService.Shared.Play(UiSoundCue.Confirm);
                _options.ApplyWallpaper(wallpaper, -1);
            };
            var menu = UiFlyouts.CreateMenu();
            var allItem = new MenuFlyoutItem { Text = UiText.Get("应用到所有显示器") };
            allItem.Click += (_, _) =>
            {
                UiSoundService.Shared.Play(UiSoundCue.Confirm);
                _options.ApplyWallpaper(wallpaper, -1);
            };
            menu.Items.Add(allItem);
            menu.Items.Add(new MenuFlyoutSeparator());
            for (int i = 0; i < _monitors.Count; i++)
            {
                int monitorIdx = _monitors[i].Index;
                var mItem = new MenuFlyoutItem { Text = UiText.Format($"应用到显示器 {i + 1}") };
                mItem.Click += (_, _) =>
                {
                    UiSoundService.Shared.Play(UiSoundCue.Confirm);
                    _options.ApplyWallpaper(wallpaper, monitorIdx);
                };
                menu.Items.Add(mItem);
            }
            split.Flyout = menu;
            return split;
        }

        var btn = new Button
        {
            Content = UiText.Get("设为壁纸"),
            Height = 32,
            MinWidth = 56,
            Padding = padding,
            VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = 12,
            CornerRadius = new CornerRadius(6)
        };
        if (Application.Current?.Resources.TryGetValue("GlassCompactButtonStyle", out var compactStyleObj) == true
            && compactStyleObj is Style compactStyle)
        {
            btn.Style = compactStyle;
            btn.Height = 32;
            btn.MinWidth = 56;
            btn.Padding = padding;
            btn.VerticalContentAlignment = VerticalAlignment.Center;
            btn.FontSize = 12;
        }
        btn.Background = _cardSubtleBrush;
        btn.BorderBrush = _borderBrush;
        btn.Foreground = _textPrimaryBrush;
        btn.Click += (_, _) =>
        {
            UiSoundService.Shared.Play(UiSoundCue.Confirm);
            _options.ApplyWallpaper(wallpaper, -1);
        };
        return btn;
    }

    private Button BuildLocateButton(WallpaperInfo wallpaper, bool compact = true)
    {
        var padding = new Thickness(12, 0, 12, 0);
        var btn = new Button
        {
            Content = UiText.Get("定位"),
            Height = 32,
            MinWidth = 56,
            Padding = padding,
            VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = 12,
            CornerRadius = new CornerRadius(6),
            Background = _cardSubtleBrush,
            BorderBrush = _borderBrush,
            Foreground = _textPrimaryBrush
        };
        if (Application.Current?.Resources.TryGetValue("GlassCompactButtonStyle", out var compactStyleObj) == true
            && compactStyleObj is Style compactStyle)
        {
            btn.Style = compactStyle;
            btn.Height = 32;
            btn.MinWidth = 56;
            btn.Padding = padding;
            btn.VerticalContentAlignment = VerticalAlignment.Center;
            btn.FontSize = 12;
            btn.Background = _cardSubtleBrush;
            btn.BorderBrush = _borderBrush;
            btn.Foreground = _textPrimaryBrush;
        }
        ToolTipService.SetToolTip(btn, UiText.Get("在主图库中定位并选中此壁纸"));
        btn.Click += (_, _) =>
        {
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            _options.LocateWallpaper(wallpaper);
        };
        return btn;
    }

    private void CancelDecodes()
    {
        _renderGeneration++;
        try { _decodeCts?.Cancel(); } catch { }
        try { _decodeCts?.Dispose(); } catch { }
        _decodeCts = null;
    }

    private CancellationToken BeginDecodeScope(out int generation)
    {
        CancelDecodes();
        generation = _renderGeneration;
        _decodeCts = new CancellationTokenSource();
        return _decodeCts.Token;
    }

    private void ClearTrackedImages()
    {
        for (int i = 0; i < _trackedBitmapDetachers.Count; i++)
        {
            try { _trackedBitmapDetachers[i](); } catch { }
        }
        _trackedBitmapDetachers.Clear();
        foreach (var img in _trackedImages)
        {
            try { img.Source = null; } catch { }
        }
        _trackedImages.Clear();
    }

    private void SizeAndCenterWindow() =>
        WindowMaterialHelper.PositionSecondaryWindow(
            this, _options.OwnerWindow,
            preferredWidthDip: DefaultWidthDip, preferredHeightDip: DefaultHeightDip,
            minWidthDip: MinWidthDip, minHeightDip: MinHeightDip);

    private void OnLiveRefreshTimerTick(object? sender, object e)
    {
        if (_isClosed || _isHidden || _activeTab is UsageStatsTab.Vault or UsageStatsTab.Health) return;
        RefreshAndRender(keepScroll: true);
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (args.Cancel) return;
        if (!_allowRealClose)
        {
            args.Cancel = true;
            HideForReuse();
            return;
        }
        _isClosed = true;
        WindowMaterialHelper.ClearTitleBarSafely(this);
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        if (_cleanedUp) return;
        _cleanedUp = true;
        _isClosed = true;
        Closed -= OnWindowClosed;
        AppWindow.Closing -= OnAppWindowClosing;
        _liveRefreshTimer.Stop();
        _liveRefreshTimer.Tick -= OnLiveRefreshTimerTick;
        _root.Loaded -= OnRootLoaded;
        _root.SizeChanged -= OnRootSizeChanged;
        _root.PreviewKeyDown -= OnRootPreviewKeyDown;
        _tabSegmentTrack.PointerWheelChanged -= OnTabStripPointerWheelChanged;
        ThemeService.Active.ThemeChanged -= OnThemeChanged;
        RatingLabels.ModeChanged -= OnRatingModeChanged;
        if (_options.UsageTracker is not null)
            _options.UsageTracker.Changed -= OnTrackerChanged;
        _tourController.Dispose();
        _tourChrome.Dispose();
        _textShadowHelper?.Dispose();
        _textShadowHelper = null;
        _scrolledShadowTargets.Clear();
        _rimCards.Clear();
        CancelHealthScan();
        CancelDecodes();
        ClearTrackedImages();
        try { _gifDecodeGate.Dispose(); } catch (ObjectDisposedException) { }
        _kpiGrid = null;
        _kpiCards = null;
        _kpiTwoByTwo = null;
        _leaderboardWide = null;
        _quickFindMatches.Clear();
        _contentHost.Children.Clear();
        WindowMaterialHelper.Detach(this, ref _backdrop);
    }

    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_isClosed) return;
        if (e.Key == VirtualKey.F1)
        {
            if (_tourController.IsActive) return;
            e.Handled = true;
            _ = ShortcutHelpDialog.ShowAsync(_root.XamlRoot, "使用统计与备份",
            [
                ("Alt + 1..6", "切换到第 1–6 个标签页"),
                ("Ctrl + Tab", "循环切换标签页"),
                ("Ctrl + F", "打开并聚焦当前页查找栏"),
                ("Enter", "在查找栏内跳转到下一处匹配"),
                ("Esc", "关闭查找栏或关闭统计窗口"),
                ("F1", "打开本快捷键一览")
            ]);
            return;
        }
        bool ctrl = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & CoreVirtualKeyStates.Down) != 0;
        bool alt = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu) & CoreVirtualKeyStates.Down) != 0;
        bool shift = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & CoreVirtualKeyStates.Down) != 0;
        if (alt && !ctrl && !_tourController.IsActive)
        {
            int targetIdx = e.Key switch
            {
                VirtualKey.Number1 or VirtualKey.NumberPad1 => 0,
                VirtualKey.Number2 or VirtualKey.NumberPad2 => 1,
                VirtualKey.Number3 or VirtualKey.NumberPad3 => 2,
                VirtualKey.Number4 or VirtualKey.NumberPad4 => 3,
                VirtualKey.Number5 or VirtualKey.NumberPad5 => 4,
                VirtualKey.Number6 or VirtualKey.NumberPad6 => 5,
                _ => -1
            };
            if (targetIdx >= 0)
            {
                if (_root.XamlRoot is { } xr && VisualTreeHelper.GetOpenPopupsForXamlRoot(xr).Count > 0) return;
                e.Handled = true;
                if ((int)_activeTab != targetIdx)
                {
                    UiSoundService.Shared.Play(UiSoundCue.Tap);
                    SwitchToTab((UsageStatsTab)targetIdx);
                }
                return;
            }
        }
        if (ctrl && !alt && e.Key == VirtualKey.Tab && !_tourController.IsActive)
        {
            if (_root.XamlRoot is { } xr && VisualTreeHelper.GetOpenPopupsForXamlRoot(xr).Count > 0) return;
            e.Handled = true;
            int nextIdx = ((int)_activeTab + (shift ? 5 : 1)) % 6;
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            SwitchToTab((UsageStatsTab)nextIdx);
            return;
        }
        if (ctrl && e.Key == VirtualKey.F)
        {
            if (_tourController.IsActive) return;
            e.Handled = true;
            OpenQuickFind();
            return;
        }

        if (e.Key != VirtualKey.Escape) return;
        if (_tourController.IsActive) return;
        if (_quickFindBar.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            CloseQuickFind();
            return;
        }
        if (_root.XamlRoot is { } xamlRoot)
        {
            if (VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot).Count > 0) return;
            if (FocusManager.GetFocusedElement(xamlRoot) is TextBox or PasswordBox or RichEditBox) return;
        }
        if (_isVaultBusy) return;
        e.Handled = true;
        HideForReuse();
    }

    private void OpenQuickFind()
    {
        _quickFindBar.Background = _cardSubtleBrush;
        _quickFindBar.BorderBrush = _borderBrush;
        _quickFindCount.Foreground = _textSecondaryBrush;
        _quickFindBar.Visibility = Visibility.Visible;
        _quickFindBox.Focus(FocusState.Programmatic);
        _quickFindBox.SelectAll();
        RunQuickFind(jumpToNext: false);
    }

    private void CloseQuickFind()
    {
        _quickFindBox.Text = "";
        _quickFindMatches.Clear();
        _quickFindIndex = -1;
        _quickFindCount.Text = "";
        _quickFindBar.Visibility = Visibility.Collapsed;
    }

    private void RunQuickFind(bool jumpToNext)
    {
        string query = (_quickFindBox.Text ?? "").Trim();
        _quickFindMatches.Clear();
        if (query.Length == 0)
        {
            _quickFindIndex = -1;
            _quickFindCount.Text = "";
            return;
        }

        CollectMatchingTextBlocks(_contentHost, query, _quickFindMatches);
        if (_quickFindMatches.Count == 0)
        {
            _quickFindIndex = -1;
            _quickFindCount.Text = "0/0";
            return;
        }

        _quickFindIndex = jumpToNext
            ? (_quickFindIndex + 1) % _quickFindMatches.Count
            : 0;
        _quickFindCount.Text = $"{_quickFindIndex + 1}/{_quickFindMatches.Count}";
        try { _quickFindMatches[_quickFindIndex].StartBringIntoView(); } catch { }
    }

    private static void CollectMatchingTextBlocks(DependencyObject parent, string query, List<TextBlock> results)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is TextBlock tb
                && tb.Visibility == Visibility.Visible
                && !string.IsNullOrWhiteSpace(tb.Text)
                && tb.Text.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(tb);
            }
            CollectMatchingTextBlocks(child, query, results);
        }
    }
}
