using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI;
using WinRT.Interop;

namespace WallArchivist.Views;

internal enum WorkshopBrowserTab
{
    Explore,
    BatchLinks,
    Screenshot
}

internal enum WorkshopPreviewMotionMode
{
    HoverOnly,
    All,
    Off
}

internal sealed record WorkshopBrowserPresetEntry(string Id, string Name, WorkshopSearchQuery Query);

/// <summary>
/// Options and integration seams passed to <see cref="WorkshopBrowserWindow"/>.
/// Built purely against Wave 0 <see cref="IWorkshopBrowserGateway"/> contracts so Wave 1A/1B
/// backend handlers, controllers, preview caches, and download queues can plug in cleanly.
/// </summary>
internal sealed class WorkshopBrowserWindowOptions
{
    public required IWorkshopBrowserGateway Gateway { get; init; }
    public Func<ulong, bool>? IsLocallyInstalled { get; init; }
    public Func<ulong, string?>? ResolveLocalProjectPath { get; init; }
    public Func<ulong, string?>? GetCachedAuthorName { get; init; }
    public Func<string, bool>? SwitchWallpaper { get; init; }
    public Action<string>? OpenWallpaperLocation { get; init; }
    public Action<IReadOnlyList<ulong>>? OnBeforeSubscribe { get; init; }
    public Func<CancellationToken, Task>? OnLibraryRefreshRequestedAsync { get; init; }
    public Action<string, string>? ShowToast { get; init; }
    public Func<bool>? IsLowMemoryMode { get; init; }
    public Func<string?>? GetDownloadDriveRoot { get; init; }
    public Action? LaunchSteam { get; init; }
    public Action? LaunchWallpaperEngine { get; init; }
    public Func<WorkshopSearchQuery, CancellationToken, Task<WorkshopBrowsePage>>? RetryWebOnlyAsync { get; init; }
    public Func<Task>? OpenScreenshotModeFallbackAsync { get; init; }
    public Func<Task>? OpenSharePackImportAsync { get; init; }
    public WorkshopFilterPresetsStore? PresetsStore { get; init; }
    public Func<IReadOnlyList<WorkshopBrowserPresetEntry>>? LoadPresets { get; init; }
    public Action<IReadOnlyList<WorkshopBrowserPresetEntry>>? SavePresets { get; init; }
    public UIElement? EmbeddedScreenshotView { get; init; }
    public string? InitialSearchText { get; init; }
    public WorkshopBrowserTab InitialTab { get; init; } = WorkshopBrowserTab.Explore;
    public WallpaperRatingFilter InitialRatingFilter { get; init; } = WallpaperRatingFilter.Everyone;
}

/// <summary>
/// Standalone liquid-glass Steam Workshop browser window with 3-column responsive layout:
/// collapsible left filter rail, virtualized ItemsRepeater gallery, collapsible right detail drawer,
/// and bottom floating multi-select action bar with expandable download queue dock.
/// </summary>
public sealed partial class WorkshopBrowserWindow : Window
{
    private const double NarrowBreakpointDip = 1080.0;
    private const double FilterRailWidthDip = 240.0;
    private const double DetailDrawerWidthDip = 340.0;
    private const int SearchDebounceMs = 280;

    private sealed record SortOption(WorkshopBrowseSort Sort, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record MotionOption(WorkshopPreviewMotionMode Mode, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record BreadcrumbEntry(
        WorkshopBrowseMode Mode,
        string Label,
        WorkshopSearchQuery Query,
        double ScrollOffset,
        string? ContextName);

    private readonly WorkshopBrowserWindowOptions _options;
    private readonly CancellationTokenSource _windowCts = new();
    private CancellationTokenSource? _searchCts;
    private DispatcherTimer? _searchDebounceTimer;
    private readonly List<BreadcrumbEntry> _history = [];
    private readonly Dictionary<uint, string> _cursorByPage = [];
    private string _lastQuerySignature = "";
    private bool _hasSavedApiKey;
    private int _historyIndex = -1;

    private WorkshopBrowserTab _activeTab = WorkshopBrowserTab.Explore;
    private WorkshopPreviewMotionMode _motionMode = WorkshopPreviewMotionMode.HoverOnly;
    private WallpaperRatingFilter _ratingFilter = WallpaperRatingFilter.Everyone;
    private WorkshopBrowseSort _currentSort = WorkshopBrowseSort.TrendingWeek;
    private WorkshopBrowseMode _currentMode = WorkshopBrowseMode.Items;
    private ulong _currentAuthorSteamId;
    private string? _currentAuthorName;
    private ulong _currentCollectionId;
    private string? _currentCollectionTitle;
    private bool _hideLocallyInstalled;
    private bool _maskSensitive = true;
    private bool _filterRailExpanded = true;
    private bool _detailDrawerOpen;
    private bool _isNarrowViewport;
    private bool _overlayShowsDetail;
    private bool _isSearching;
    private bool _isClosed;
    private bool _suppressUiEvents;
    private int _requestEpoch;

    private WorkshopBrowsePage? _currentPageData;
    private List<WorkshopBrowseItem> _rawPageItems = [];
    private readonly ObservableCollection<WorkshopBrowseItem> _visibleItems = [];
    private readonly HashSet<ulong> _selectedIds = [];
    private WorkshopBrowseItem? _activeDetailItem;

    // Interactive tour chrome
    private InteractiveTourController? _tourController;
    private TourEntryChrome? _tourChrome;

    // Secondary window true liquid glass & readability state
    private SystemBackdrop? _backdrop;
    private SecondaryThemeSignature? _lastThemeSignature;
    private bool _themeBindingsInitialized;
    private LinearGradientBrush? _glassRimBrush;
    private LinearGradientBrush? _topScrimBrush;
    private TextShadowHelper? _textShadowHelper;

    // Owned theme brushes mutated in-place (zero allocation churn on theme/live-glass updates)
    private readonly SolidColorBrush _transparentBrush = new(Colors.Transparent);
    private readonly SolidColorBrush _panelBrush = new();
    private readonly SolidColorBrush _panelSubtleBrush = new();
    private readonly SolidColorBrush _cardBrush = new();
    private readonly SolidColorBrush _cardHoverBrush = new();
    private readonly SolidColorBrush _specStripBrush = new();
    private readonly SolidColorBrush _coverFallbackBrush = new();
    private readonly SolidColorBrush _textPrimaryBrush = new();
    private readonly SolidColorBrush _textSecondaryBrush = new();
    private readonly SolidColorBrush _borderHairlineBrush = new();
    private readonly SolidColorBrush _tabActiveBgBrush = new();
    private readonly SolidColorBrush _pillBgBrush = new();
    private readonly SolidColorBrush _pillBorderBrush = new();
    private readonly SolidColorBrush _accentBrush = new();
    private readonly SolidColorBrush _safeGreenBrush = new();
    private readonly SolidColorBrush _safeGreenBgBrush = new();
    private readonly SolidColorBrush _warnAmberBrush = new();
    private readonly SolidColorBrush _warnAmberBgBrush = new();
    private readonly SolidColorBrush _dangerRedBrush = new();
    private readonly SolidColorBrush _dangerRedBgBrush = new();
    private readonly SolidColorBrush _infoBlueBrush = new();
    private readonly SolidColorBrush _infoBlueBgBrush = new();

    private string? _lastDetectedPasteTarget;
    private ulong _lastDetectedPasteId;
    private bool _lastDetectedPasteIsCollection;

    private WorkshopDiagnostic? _lastEmptyDiagnostic;
    private WorkshopDiagnostic? _bannerDiagnostic;
    private Func<Task>? _lastEmptyRetryAction;
    private Action? _bannerActionCallback;
    private DispatcherTimer? _rateLimitTimer;
    private int _rateLimitRemainingSeconds;

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);

    internal WorkshopBrowserWindow(WorkshopBrowserWindowOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _activeTab = options.InitialTab;
        _ratingFilter = options.InitialRatingFilter == WallpaperRatingFilter.None
            ? WallpaperRatingFilter.Everyone
            : options.InitialRatingFilter;
        _maskSensitive = _ratingFilter == WallpaperRatingFilter.Everyone;
        if (options.IsLowMemoryMode?.Invoke() == true)
            _motionMode = WorkshopPreviewMotionMode.Off;

        InitializeComponent();
        _hasSavedApiKey = WorkshopApiKeyVault.HasSavedApiKey(LocalDataPaths.ProfileDirectory);
        InitializeAuthorResolver();
        InitializePreviewPipeline();
        ConfigureWindowChrome();
        InitializeInteractiveTour();
        InitializeCommandOptions();
        InitializeFiltersPanel();
        SyncRatingCheckboxes();
        InitializeCardsRepeater();
        InitializeDetailDrawer();
        InitializeQueueAndModes();
        ApplyLocalizedText();
        ApplyThemeResources();
        UpdateApiKeyStatusUi();

        Root.Loaded += Root_Loaded;
        Root.SizeChanged += Root_SizeChanged;
        Root.PreviewKeyDown += Root_KeyDown;
        TitleBarTourHost.SizeChanged += TitleBarTourHost_SizeChanged;
        ModeSwitchContainer.SizeChanged += TitleBarTourHost_SizeChanged;
        ThemeService.Active.ThemeChanged += OnThemeChanged;
        Closed += Window_Closed;

        if (!string.IsNullOrWhiteSpace(options.InitialSearchText))
        {
            _suppressUiEvents = true;
            SearchInput.Text = options.InitialSearchText;
            _suppressUiEvents = false;
        }

        UpdateModeVisuals();
        UpdateRatingSafetyPill();
        UpdateResponsiveLayout(Root.ActualWidth > 0 ? Root.ActualWidth : 1380);
        UpdateDiskSpaceSummary();
        UpdateSelectionSummary();
        PushAndExecuteInitialBrowse();
    }

    private void ConfigureWindowChrome()
    {
        Title = UiText.Get("创意工坊浏览");

        var owner = App.Current.MainWindow;
        var ownerHwnd = WindowNative.GetWindowHandle(owner);
        var hwnd = WindowNative.GetWindowHandle(this);

        // Mandatory liquid-glass ordering: presenter -> icon -> titlebar -> owner HWND -> placement
        // BEFORE ApplyThemeResources() attaches SystemBackdrop and wall_glass.dll.
        var presenter = OverlappedPresenter.Create();
        presenter.IsMinimizable = true;
        presenter.IsMaximizable = true;
        presenter.IsResizable = true;
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = true;

        try { AppWindow.SetIcon(App.AppIconPath); }
        catch (Exception ex) when (ex is IOException or ArgumentException or COMException) { }

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragArea);

        if (ownerHwnd != 0 && hwnd != 0 && ownerHwnd != hwnd)
            _ = SetWindowLongPtr(hwnd, -8, ownerHwnd);

        WindowMaterialHelper.PositionSecondaryWindow(
            this, owner,
            preferredWidthDip: 1380, preferredHeightDip: 860,
            minWidthDip: 960, minHeightDip: 640);
    }

    private void InitializeInteractiveTour()
    {
        _tourController = new InteractiveTourController(
            Root,
            tourId: "workshop-browser",
            profileDirectory: LocalDataPaths.ProfileDirectory,
            options: new InteractiveTourOptions(CaptionTopClearance: 44.0));
        _tourChrome = TourChromeHelper.CreateEntry(
            tourId: "workshop-browser",
            profileDirectory: LocalDataPaths.ProfileDirectory,
            startTourAction: StartInteractiveTour,
            interactionDismissScope: Root,
            compact: true);
        _tourChrome.HintPill.SizeChanged += TitleBarTourHost_SizeChanged;
        TitleBarTourHost.Children.Add(_tourChrome.Root);
    }

    private void InitializeCommandOptions()
    {
        _suppressUiEvents = true;
        try
        {
            SortCombo.ItemsSource = new SortOption[]
            {
                new(WorkshopBrowseSort.Relevance, UiText.Get("关键词相关")),
                new(WorkshopBrowseSort.TrendingDay, UiText.Get("今日热门")),
                new(WorkshopBrowseSort.TrendingWeek, UiText.Get("本周热门")),
                new(WorkshopBrowseSort.TrendingMonth, UiText.Get("本月热门")),
                new(WorkshopBrowseSort.TrendingYear, UiText.Get("年度热门")),
                new(WorkshopBrowseSort.MostSubscribed, UiText.Get("最多订阅")),
                new(WorkshopBrowseSort.MostFavorited, UiText.Get("最多收藏")),
                new(WorkshopBrowseSort.TopRated, UiText.Get("最高评分")),
                new(WorkshopBrowseSort.MostRecent, UiText.Get("最新发布")),
                new(WorkshopBrowseSort.LastUpdated, UiText.Get("最近更新"))
            };
            SortCombo.SelectedIndex = 2; // TrendingWeek

            MotionOption[] motionOptions =
            [
                new(WorkshopPreviewMotionMode.HoverOnly, UiText.Get("动图：悬停")),
                new(WorkshopPreviewMotionMode.All, UiText.Get("动图：全部")),
                new(WorkshopPreviewMotionMode.Off, UiText.Get("动图：关闭"))
            ];
            SettingsMotionCombo.ItemsSource = motionOptions;
            int motionIdx = _motionMode switch
            {
                WorkshopPreviewMotionMode.All => 1,
                WorkshopPreviewMotionMode.Off => 2,
                _ => 0
            };
            SettingsMotionCombo.SelectedIndex = motionIdx;

            FlyoutRatingEveryone.Checked += (_, _) => OnRatingCheckChanged(FlyoutRatingEveryone, WallpaperRatingFilter.Everyone, true);
            FlyoutRatingEveryone.Unchecked += (_, _) => OnRatingCheckChanged(FlyoutRatingEveryone, WallpaperRatingFilter.Everyone, false);
            FlyoutRatingQuestionable.Checked += (_, _) => OnRatingCheckChanged(FlyoutRatingQuestionable, WallpaperRatingFilter.Questionable, true);
            FlyoutRatingQuestionable.Unchecked += (_, _) => OnRatingCheckChanged(FlyoutRatingQuestionable, WallpaperRatingFilter.Questionable, false);
            FlyoutRatingMature.Checked += (_, _) => OnRatingCheckChanged(FlyoutRatingMature, WallpaperRatingFilter.Mature, true);
            FlyoutRatingMature.Unchecked += (_, _) => OnRatingCheckChanged(FlyoutRatingMature, WallpaperRatingFilter.Mature, false);
            FlyoutRatingUnknown.Checked += (_, _) => OnRatingCheckChanged(FlyoutRatingUnknown, WallpaperRatingFilter.Unknown, true);
            FlyoutRatingUnknown.Unchecked += (_, _) => OnRatingCheckChanged(FlyoutRatingUnknown, WallpaperRatingFilter.Unknown, false);
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void ApplyLocalizedText()
    {
        WindowTitleText.Text = UiText.Get("创意工坊浏览");
        ExploreModeLabel.Text = UiText.Get("探索与搜索");
        LinksModeLabel.Text = UiText.Get("批量链接与合集");
        ScreenshotModeLabel.Text = UiText.Get("从截图找壁纸");

        ToggleFiltersLabel.Text = UiText.Get("筛选");
        SearchInput.PlaceholderText = UiText.Get("搜索关键词、-排除词，或粘贴工坊链接 / 合集 / ID");
        SearchSubmitLabel.Text = UiText.Get("搜索");

        RatingFlyoutHeading.Text = UiText.Get("年龄分级过滤");
        FlyoutRatingEveryone.Content = UiText.Get("大众级（G）");
        FlyoutRatingQuestionable.Content = UiText.Get("家长指导级（PG-13）");
        FlyoutRatingMature.Content = UiText.Get("限制级（R-18）");
        FlyoutRatingUnknown.Content = UiText.Get("未知分级");
        ResetSafeGLabel.Text = UiText.Get("仅看 G 级（Ctrl+Shift+G）");
        RatingFlyoutSafetyNote.Text = UiText.Get("默认继承主库年龄分级；R-18 不会写入预设。");

        ShortcutsHeading.Text = UiText.Get("快捷键");
        ShortcutsBody.Text = UiText.Get("/  聚焦搜索框\nEsc  关闭详情或筛选抽屉\nCtrl+Shift+G  立即切回纯 G 级\n[ / ]  上一页 / 下一页\nAlt+← / →  后退 / 前进");

        SettingsFlyoutHeading.Text = UiText.Get("工坊设置");
        SettingsApiKeyHeading.Text = UiText.Get("个人 Steam Web API Key（可选）");
        ApiKeyPasswordBox.PlaceholderText = UiText.Get("输入个人 Steam Web API Key…");
        SaveApiKeyButton.Content = UiText.Get("保存密钥");
        ClearApiKeyButton.Content = UiText.Get("清除密钥");
        ApiKeyPrivacyNote.Text = UiText.Get("用于 QueryFiles/v1 cursor 深度翻页；仅使用 Windows DPAPI 本机加密保存，绝不写入预设或日志。");
        SettingsMotionHeading.Text = UiText.Get("预览动图模式");
        ToolTipService.SetToolTip(SettingsButton, UiText.Get("工坊设置"));
        AutomationProperties.SetName(SettingsButton, UiText.Get("工坊设置"));
        AutomationProperties.SetName(ApiKeyPasswordBox, UiText.Get("个人 Steam Web API Key（可选）"));
        AutomationProperties.SetName(SettingsMotionCombo, UiText.Get("预览动图模式"));

        HideInstalledToggle.Content = UiText.Get("隐藏已入库");
        PrivacyBlurToggle.Content = UiText.Get("遮罩非 G");
        PrivacyBlurToggle.IsChecked = _maskSensitive;

        EmptyResetFiltersButton.Content = UiText.Get("重置筛选");
        EmptyOpenBrowserButton.Content = UiText.Get("在浏览器打开");
        EmptyRetryButton.Content = UiText.Get("重试");
        EmptyRetryWebButton.Content = UiText.Get("仅用网页模式重试");
        EmptyCopyDiagButton.Content = UiText.Get("复制诊断信息");
        ToolTipService.SetToolTip(DiagnosticBannerCloseButton, UiText.Get("关闭提示"));
        AutomationProperties.SetName(DiagnosticBannerCloseButton, UiText.Get("关闭提示"));

        NameAction(PrevPageButton, UiText.Get("上一页"));
        NameAction(NextPageButton, UiText.Get("下一页"));
        PagePrefixText.Text = UiText.Get("第");
        PageTotalText.Text = "/ —";

        SelectAllEligibleButton.Content = UiText.Get("全选");
        ToolTipService.SetToolTip(SelectAllEligibleButton, UiText.Get("全选本页可订阅"));
        AutomationProperties.SetName(SelectAllEligibleButton, UiText.Get("全选本页可订阅"));
        ClearSelectionButton.Content = UiText.Get("清空选择");
        AutoRefreshCheck.Content = UiText.Get("下载完自动刷新");
        SubscribeSelectedLabel.Text = UiText.Get("订阅并下载");
        QueueDrawerHeading.Text = UiText.Get("下载队列");
        QueueRetryAllButton.Content = UiText.Get("重试失败项");
        QueueClearDoneButton.Content = UiText.Get("清除已完成");

        LinksModeHeading.Text = UiText.Get("批量粘贴链接与合集");
        LinksModeHint.Text = UiText.Get("支持混合粘贴 Steam 工坊链接、合集链接、steam:// 地址或纯工坊 ID，会自动忽略分辨率与 17 位作者 ID。");
        BatchLinksInput.PlaceholderText = UiText.Get("粘贴一个或多个工坊链接、合集链接或工坊 ID（每行或任意分隔均可）");
        PasteLinksButton.Content = UiText.Get("粘贴剪贴板");
        ImportLinksFileButton.Content = UiText.Get("导入文本…");
        ImportSharePackButton.Content = UiText.Get("导入分享包…");
        ClearLinksButton.Content = UiText.Get("清空");
        ParseLinksToGalleryButton.Content = UiText.Get("解析到画廊比对");
        QueueLinksDirectButton.Content = UiText.Get("加入下载队列");
        LinksModeInfoText.Text = UiText.Get("解析到画廊后可继续按分级、类型、体积筛选并预览高清大图；直接加入队列会按 8 项分片提交订阅并触发 Steam 高优先级下载。");

        ScreenshotHeading.Text = UiText.Get("从截图找壁纸");
        ScreenshotDesc.Text = UiText.Get("粘贴壁纸分享截图或选择本地图片，自动拆卡识别标题并比对工坊封面后批量订阅。");
        OpenScreenshotLegacyButton.Content = UiText.Get("打开截图识图窗口");

        ToolTipService.SetToolTip(NavBackButton, UiText.Get("后退（Alt+←）"));
        ToolTipService.SetToolTip(NavForwardButton, UiText.Get("前进（Alt+→）"));
        ToolTipService.SetToolTip(ToggleFiltersButton, UiText.Get("展开或收起左侧筛选栏"));
        ToolTipService.SetToolTip(RatingSafetyPillButton, UiText.Get("年龄分级保护（Ctrl+Shift+G 秒回纯 G 级）"));
        ToolTipService.SetToolTip(ShortcutsHelpButton, UiText.Get("查看键盘快捷键"));
        ToolTipService.SetToolTip(PrivacyBlurToggle, UiText.Get("隐藏未知及非 G 级的封面和详情预览。关闭后会显示当前分级允许的图片。"));

        AutomationProperties.SetName(ExploreModeButton, ExploreModeLabel.Text);
        AutomationProperties.SetName(LinksModeButton, LinksModeLabel.Text);
        AutomationProperties.SetName(ScreenshotModeButton, ScreenshotModeLabel.Text);
        AutomationProperties.SetName(SearchInput, UiText.Get("工坊搜索框"));
        AutomationProperties.SetName(SortCombo, UiText.Get("排序方式"));
        AutomationProperties.SetName(PageJumpInput, UiText.Get("跳转页码"));

        QueueEmpty.Text = UiText.Get("当前没有下载任务");
        NameAction(ContextBack, UiText.Get("后退（Alt+←）"));
        UpdateQueueToggleText();
    }

    private void OnLiveGlassChanged()
    {
        if (_isClosed) return;
        ApplyThemeResources();
    }

    private void ApplyThemeResources()
    {
        var theme = ThemeService.Active;
        var signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme, this);
        if (_lastThemeSignature == signature)
            return;

        WindowMaterialHelper.Sync(this, Root, ref _backdrop, OnLiveGlassChanged);
        signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme, this);
        _lastThemeSignature = signature;
        var palette = WindowMaterialHelper.ComputeSurfacePalette(signature);
        bool light = palette.IsLight;

        WindowMaterialHelper.SetBrushColor(_panelBrush, Surface(palette.Panel, 130, 214));
        WindowMaterialHelper.SetBrushColor(_panelSubtleBrush, Surface(palette.PanelSubtle, 20, 92));
        WindowMaterialHelper.SetBrushColor(_cardBrush, Surface(palette.Card, 86, 210));
        WindowMaterialHelper.SetBrushColor(_cardHoverBrush, Surface(palette.CardHover, 116, 224));
        WindowMaterialHelper.SetBrushColor(_specStripBrush, Surface(palette.SpecStrip, 108, 206));
        WindowMaterialHelper.SetBrushColor(_coverFallbackBrush, Surface(palette.CoverFallback, 120, 190));
        WindowMaterialHelper.SetBrushColor(_textPrimaryBrush, palette.TextPrimary);
        WindowMaterialHelper.SetBrushColor(_textSecondaryBrush, palette.TextSecondary);
        WindowMaterialHelper.SetBrushColor(_borderHairlineBrush, palette.BorderHairline);
        WindowMaterialHelper.SetBrushColor(_tabActiveBgBrush, palette.TabActiveBackground);
        WindowMaterialHelper.SetBrushColor(_pillBgBrush, Surface(palette.PillBackground, 120, 210));
        WindowMaterialHelper.SetBrushColor(_pillBorderBrush, palette.PillBorder);
        WindowMaterialHelper.SetBrushColor(_accentBrush, signature.PrimaryColor);

        WindowMaterialHelper.SetBrushColor(_safeGreenBrush, light ? Color.FromArgb(255, 5, 122, 85) : Color.FromArgb(255, 52, 211, 153));
        WindowMaterialHelper.SetBrushColor(_safeGreenBgBrush, light ? Color.FromArgb(34, 16, 185, 129) : Color.FromArgb(44, 16, 185, 129));
        WindowMaterialHelper.SetBrushColor(_warnAmberBrush, light ? Color.FromArgb(255, 146, 64, 14) : Color.FromArgb(255, 251, 191, 36));
        WindowMaterialHelper.SetBrushColor(_warnAmberBgBrush, light ? Color.FromArgb(38, 245, 158, 11) : Color.FromArgb(44, 245, 158, 11));
        WindowMaterialHelper.SetBrushColor(_dangerRedBrush, light ? Color.FromArgb(255, 185, 28, 28) : Color.FromArgb(255, 248, 113, 113));
        WindowMaterialHelper.SetBrushColor(_dangerRedBgBrush, light ? Color.FromArgb(36, 239, 68, 68) : Color.FromArgb(44, 239, 68, 68));
        WindowMaterialHelper.SetBrushColor(_infoBlueBrush, light ? Color.FromArgb(255, 29, 78, 216) : Color.FromArgb(255, 96, 165, 250));
        WindowMaterialHelper.SetBrushColor(_infoBlueBgBrush, light ? Color.FromArgb(30, 59, 130, 246) : Color.FromArgb(44, 59, 130, 246));

        var chromeRim = WindowMaterialHelper.UpdateGlassRimBrush(
            ref _glassRimBrush, palette.IsTranslucent, light, _borderHairlineBrush);
        UpdateOptics(palette);
        ModeSwitchContainer.BorderBrush = chromeRim;
        EmptyStatePanel.BorderBrush = ContextSeal.BorderBrush = chromeRim;
        FilterRailCard.BorderBrush = chromeRim;
        DetailDrawerCard.BorderBrush = chromeRim;
        BottomDockCard.BorderBrush = chromeRim;
        OverlayDrawerHost.BorderBrush = chromeRim;
        TitleBarScrim.Background = WindowMaterialHelper.UpdateAdaptiveTextScrimBrush(ref _topScrimBrush, palette);

        if (!_themeBindingsInitialized)
        {
            _themeBindingsInitialized = true;
            WindowTitleText.Foreground = _textPrimaryBrush;
            TitleIcon.Foreground = _accentBrush;
            ModeSwitchContainer.Background = _panelBrush;
            OverlayScrim.Background = _veilBrush;
            EmptyStatePanel.Background = _raisedBrush;
            SearchProgress.Foreground = ContextIcon.Foreground = _accentBrush;
            ContextHeader.BorderBrush = DiskBudgetBar.Background = _borderHairlineBrush;
            ContextSeal.Background = _tabActiveBgBrush;
            ContextCaption.Foreground = QueueEmpty.Foreground = _textSecondaryBrush;
            ContextTitle.Foreground = ContextBack.Foreground = _textPrimaryBrush;
            QueueDrawerPanel.Background = _panelSubtleBrush;
            SearchInput.Background = _pillBgBrush;
            SearchInput.BorderBrush = _pillBorderBrush;
            SearchInput.Foreground = _textPrimaryBrush;
            SearchInput.PlaceholderForeground = _textSecondaryBrush;
            Typography.SetNumeralAlignment(Root, FontNumeralAlignment.Tabular);
            FilterRailCard.Background = _panelBrush;
            DetailDrawerCard.Background = _raisedBrush;
            OverlayDrawerHost.Background = _raisedBrush;
            BottomDockCard.Background = _raisedBrush;
            QueueDrawerPanel.BorderBrush = _borderHairlineBrush;
            LinksModePanel.Background = _panelBrush;
            LinksModePanel.BorderBrush = _borderHairlineBrush;
            LinksModeInfoCard.Background = _panelSubtleBrush;
            LinksModeInfoCard.BorderBrush = _borderHairlineBrush;
            ScreenshotModePanel.Background = _panelBrush;
            ScreenshotModePanel.BorderBrush = _borderHairlineBrush;

            ToggleFiltersButton.Background = _panelSubtleBrush;
            ToggleFiltersButton.BorderBrush = _borderHairlineBrush;
            ShortcutsHelpButton.Background = _panelSubtleBrush;
            ShortcutsHelpButton.BorderBrush = _borderHairlineBrush;
            SettingsButton.Foreground = _textPrimaryBrush;
            HideInstalledToggle.Background = _panelSubtleBrush;
            HideInstalledToggle.BorderBrush = _borderHairlineBrush;
            PrivacyBlurToggle.Background = _panelSubtleBrush;
            PrivacyBlurToggle.BorderBrush = _borderHairlineBrush;
            PrevPageButton.Background = _panelSubtleBrush;
            PrevPageButton.BorderBrush = _borderHairlineBrush;
            NextPageButton.Background = _panelSubtleBrush;
            NextPageButton.BorderBrush = _borderHairlineBrush;
            SelectAllEligibleButton.Background = _panelSubtleBrush;
            SelectAllEligibleButton.BorderBrush = _borderHairlineBrush;
            ClearSelectionButton.Background = _panelSubtleBrush;
            ClearSelectionButton.BorderBrush = _borderHairlineBrush;
            ToggleQueueButton.Background = _panelSubtleBrush;
            ToggleQueueButton.BorderBrush = _borderHairlineBrush;
            BackendBadgeBorder.Background = _panelSubtleBrush;
            BackendBadgeBorder.BorderBrush = _borderHairlineBrush;
            BackendBadgeText.Foreground = _textSecondaryBrush;
            DowngradeNoticeBadge.Background = _warnAmberBgBrush;
            DowngradeNoticeBadge.BorderBrush = _borderHairlineBrush;
            DowngradeNoticeText.Foreground = _warnAmberBrush;
            DiagnosticBanner.Background = _warnAmberBgBrush;
            DiagnosticBanner.BorderBrush = _borderHairlineBrush;
            DiagnosticBannerCodeBorder.Background = _panelSubtleBrush;
            DiagnosticBannerCodeBorder.BorderBrush = _borderHairlineBrush;
            DiagnosticBannerCodeText.Foreground = _warnAmberBrush;
            DiagnosticBannerMessageText.Foreground = _textPrimaryBrush;
            EmptyErrorCodeBadge.Background = _panelSubtleBrush;
            EmptyErrorCodeBadge.BorderBrush = _borderHairlineBrush;
            EmptyErrorCodeText.Foreground = _textSecondaryBrush;
            EmptyRetryWebButton.BorderBrush = _borderHairlineBrush;
            EmptyRetryWebButton.Foreground = _textSecondaryBrush;
            EmptyCopyDiagButton.BorderBrush = _borderHairlineBrush;
            EmptyCopyDiagButton.Foreground = _textSecondaryBrush;
            PasteHintBanner.Background = _infoBlueBgBrush;
            PasteHintBanner.BorderBrush = _borderHairlineBrush;
            PasteHintText.Foreground = _textPrimaryBrush;

            ResultSummaryText.Foreground = _textSecondaryBrush;
            PagePrefixText.Foreground = _textSecondaryBrush;
            PageTotalText.Foreground = _textSecondaryBrush;
            EmptyStateIcon.Foreground = _textSecondaryBrush;
            EmptyStateTitle.Foreground = _textPrimaryBrush;
            EmptyStateSubtitle.Foreground = _textSecondaryBrush;
            LinksModeHeading.Foreground = _textPrimaryBrush;
            LinksModeHint.Foreground = _textSecondaryBrush;
            BatchLinksCountText.Foreground = _textSecondaryBrush;
            LinksModeInfoText.Foreground = _textSecondaryBrush;
            ScreenshotIcon.Foreground = _accentBrush;
            ScreenshotHeading.Foreground = _textPrimaryBrush;
            ScreenshotDesc.Foreground = _textSecondaryBrush;
            QueueDrawerHeading.Foreground = _textPrimaryBrush;
            SelectionSummaryText.Foreground = _textPrimaryBrush;
            DiskSpaceText.Foreground = _textSecondaryBrush;
        }

        var readability = WindowMaterialHelper.ComputeSecondaryReadability(theme, palette);
        WindowMaterialHelper.ApplyReadabilityTextShadows(
            ref _textShadowHelper, Root, "WorkshopTextShadowHost", readability,
            [WindowTitleText, ResultSummaryText, PagePrefixText, PageTotalText, SelectionSummaryText, DiskSpaceText, ContextTitle, ContextCaption]);
        if (Root.Children.OfType<Canvas>().FirstOrDefault(c => c.Name == "WorkshopTextShadowHost") is { } shadowHost)
            Grid.SetRowSpan(shadowHost, 4);

        WindowMaterialHelper.ApplyTitleBarColors(this, WindowMaterialHelper.ToWinUiColor(palette.TextPrimary));
        _tourChrome?.UpdateTheme(_textPrimaryBrush.Color, _accentBrush);
        UpdateModeVisuals();
        UpdateRatingSafetyPill();
        UpdateDetailDrawerTheme();
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (_isClosed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosed) return;
            ApplyThemeResources();
        });
    }

    private void Root_Loaded(object sender, RoutedEventArgs e)
    {
        if (_isClosed) return;
        UpdateTitleBarPassthroughRects();
        UpdateResponsiveLayout(Root.ActualWidth);
        _tourChrome?.ScheduleFirstVisitHintIfUnseen();
    }

    private void Root_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isClosed) return;
        UpdateTitleBarPassthroughRects();
        UpdateResponsiveLayout(e.NewSize.Width);
    }

    private void TitleBarTourHost_SizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateTitleBarPassthroughRects();

    private void UpdateTitleBarPassthroughRects()
    {
        if (_isClosed || !Root.IsLoaded || Root.XamlRoot is null) return;
        try
        {
            var nonClient = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            var elements = _tourChrome is not null
                ? new FrameworkElement[] { ModeSwitchContainer, SettingsButton, _tourChrome.Root }
                : new FrameworkElement[] { ModeSwitchContainer, SettingsButton };
            var rects = TourChromeHelper.ComputePassthroughRects(
                Root,
                Root.XamlRoot.RasterizationScale,
                elements);
            nonClient.SetRegionRects(NonClientRegionKind.Passthrough, rects);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException) { }
    }

    private void UpdateResponsiveLayout(double width)
    {
        bool narrow = width > 0 && width < NarrowBreakpointDip;
        bool changed = narrow != _isNarrowViewport;
        _isNarrowViewport = narrow;

        if (narrow)
        {
            if (changed)
            {
                _filterRailExpanded = false;
                CloseOverlayDrawer();
            }
            FilterColumnDef.Width = new GridLength(0);
            FilterRailCard.Visibility = ReferenceEquals(OverlayDrawerHost.Child, FilterRailCard) ? Visibility.Visible : Visibility.Collapsed;
            DetailColumnDef.Width = new GridLength(0);
            DetailDrawerCard.Visibility = ReferenceEquals(OverlayDrawerHost.Child, DetailDrawerCard) ? Visibility.Visible : Visibility.Collapsed;
            if (changed && _detailDrawerOpen) ShowDetailDrawerOverlay();
        }
        else
        {
            if (changed) CloseOverlayDrawer();
            if (!ReferenceEquals(FilterRailCard.Parent, WorkspaceGrid))
                RestoreFilterRailToColumn();
            if (!ReferenceEquals(DetailDrawerCard.Parent, WorkspaceGrid))
                RestoreDetailDrawerToColumn();

            FilterColumnDef.Width = new GridLength(_filterRailExpanded ? FilterRailWidthDip : 0);
            FilterRailCard.Visibility = _filterRailExpanded ? Visibility.Visible : Visibility.Collapsed;
            DetailColumnDef.Width = new GridLength(_detailDrawerOpen ? DetailDrawerWidthDip : 0);
            DetailDrawerCard.Visibility = _detailDrawerOpen ? Visibility.Visible : Visibility.Collapsed;
        }

        CenterWorkspaceHost.Margin = new Thickness(
            !narrow && _filterRailExpanded ? 10 : 0, 0, !narrow && _detailDrawerOpen ? 10 : 0, 0);
        UpdateDockLayout(width);
    }

    private void StartInteractiveTour()
    {
        if (_isClosed || _tourController is null) return;
        _tourChrome?.DismissHint(markSeen: true);
        InteractiveTourStep[] steps =
        [
            new(
                Id: "ws-mode-switch",
                Title: UiText.Get("切换工坊模式"),
                Body: UiText.Get("在探索与搜索、批量链接与合集、从截图找壁纸之间自由切换。"),
                ResolveTarget: () => ModeSwitchContainer),
            new(
                Id: "ws-search-safe",
                Title: UiText.Get("一框多用与安全分级"),
                Body: UiText.Get("可搜词、排除词或直接粘贴工坊链接/ID。默认仅显示 G 级，按 Ctrl+Shift+G 秒回安全模式。"),
                ResolveTarget: () => SearchInput),
            new(
                Id: "ws-filters",
                Title: UiText.Get("多维筛选与本地体积过滤"),
                Body: UiText.Get("左侧支持类型、适配主屏分辨率、三态标签（单击包含/双击或右键排除）与已保存预设。"),
                ResolveTarget: () => _filterRailExpanded && FilterRailCard.Visibility == Visibility.Visible ? FilterRailCard : ToggleFiltersButton),
            new(
                Id: "ws-queue",
                Title: UiText.Get("批量勾选与下载队列"),
                Body: UiText.Get("勾选壁纸后可在底部查看预计体积与磁盘余量，展开队列查看分片订阅和下载进度。"),
                ResolveTarget: () => BottomDockCard)
        ];
        _tourController.Start(steps);
    }

    private void ExploreModeButton_Click(object sender, RoutedEventArgs e)
    {
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        SwitchTab(WorkshopBrowserTab.Explore);
    }

    private void LinksModeButton_Click(object sender, RoutedEventArgs e)
    {
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        SwitchTab(WorkshopBrowserTab.BatchLinks);
    }

    private void ScreenshotModeButton_Click(object sender, RoutedEventArgs e)
    {
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        SwitchTab(WorkshopBrowserTab.Screenshot);
    }

    private void SwitchTab(WorkshopBrowserTab tab)
    {
        _activeTab = tab;
        UpdateModeVisuals();
        if (tab != WorkshopBrowserTab.Explore)
            StopAllHoverGifs();
    }

    private void UpdateModeVisuals()
    {
        bool explore = _activeTab == WorkshopBrowserTab.Explore;
        bool links = _activeTab == WorkshopBrowserTab.BatchLinks;
        bool shot = _activeTab == WorkshopBrowserTab.Screenshot;

        ExploreModeButton.IsChecked = explore;
        LinksModeButton.IsChecked = links;
        ScreenshotModeButton.IsChecked = shot;

        ExploreModeButton.Background = explore ? _tabActiveBgBrush : _transparentBrush;
        ExploreModeButton.Foreground = explore ? _accentBrush : _textPrimaryBrush;
        LinksModeButton.Background = links ? _tabActiveBgBrush : _transparentBrush;
        LinksModeButton.Foreground = links ? _accentBrush : _textPrimaryBrush;
        ScreenshotModeButton.Background = shot ? _tabActiveBgBrush : _transparentBrush;
        ScreenshotModeButton.Foreground = shot ? _accentBrush : _textPrimaryBrush;

        ExploreModePanel.Visibility = explore ? Visibility.Visible : Visibility.Collapsed;
        LinksModePanel.Visibility = links ? Visibility.Visible : Visibility.Collapsed;
        ScreenshotModePanel.Visibility = shot ? Visibility.Visible : Visibility.Collapsed;
        TopCommandCard.Visibility = explore ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToggleFiltersButton_Click(object sender, RoutedEventArgs e)
    {
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        if (_isNarrowViewport)
        {
            if (OverlayDrawerHost.Visibility == Visibility.Visible && !_overlayShowsDetail)
                CloseOverlayDrawer();
            else
                ShowFilterRailOverlay();
            return;
        }
        _filterRailExpanded = !_filterRailExpanded;
        UpdateResponsiveLayout(Root.ActualWidth);
    }

    private void ShowFilterRailOverlay()
    {
        if (_detailDrawerOpen) CloseDetailDrawer();
        _overlayShowsDetail = false;
        DetachOverlayChild();
        if (FilterRailCard.Parent is Panel oldParent)
            oldParent.Children.Remove(FilterRailCard);
        FilterRailCard.Visibility = Visibility.Visible;
        OverlayDrawerHost.HorizontalAlignment = HorizontalAlignment.Left;
        OverlayDrawerHost.Width = Math.Min(FilterRailWidthDip, Math.Max(220, Root.ActualWidth - 48));
        OverlayDrawerHost.Child = FilterRailCard;
        OverlayScrim.Visibility = Visibility.Visible;
        OverlayDrawerHost.Visibility = Visibility.Visible;
    }

    private void ShowDetailDrawerOverlay()
    {
        _overlayShowsDetail = true;
        DetachOverlayChild();
        if (DetailDrawerCard.Parent is Panel oldParent)
            oldParent.Children.Remove(DetailDrawerCard);
        DetailDrawerCard.Visibility = Visibility.Visible;
        OverlayDrawerHost.HorizontalAlignment = HorizontalAlignment.Right;
        OverlayDrawerHost.Width = Math.Min(DetailDrawerWidthDip, Math.Max(260, Root.ActualWidth - 48));
        OverlayDrawerHost.Child = DetailDrawerCard;
        OverlayScrim.Visibility = Visibility.Visible;
        OverlayDrawerHost.Visibility = Visibility.Visible;
    }

    private void DetachOverlayChild()
    {
        if (OverlayDrawerHost.Child is Border existing)
        {
            OverlayDrawerHost.Child = null;
            if (ReferenceEquals(existing, FilterRailCard))
                RestoreFilterRailToColumn();
            else if (ReferenceEquals(existing, DetailDrawerCard))
                RestoreDetailDrawerToColumn();
        }
    }

    private void RestoreFilterRailToColumn()
    {
        if (!WorkspaceGrid.Children.Contains(FilterRailCard))
        {
            Grid.SetColumn(FilterRailCard, 0);
            WorkspaceGrid.Children.Insert(0, FilterRailCard);
        }
    }

    private void RestoreDetailDrawerToColumn()
    {
        if (!WorkspaceGrid.Children.Contains(DetailDrawerCard))
        {
            Grid.SetColumn(DetailDrawerCard, 2);
            WorkspaceGrid.Children.Add(DetailDrawerCard);
        }
    }

    private void CloseOverlayDrawer()
    {
        OverlayScrim.Visibility = Visibility.Collapsed;
        OverlayDrawerHost.Visibility = Visibility.Collapsed;
        DetachOverlayChild();
        if (_isNarrowViewport)
        {
            FilterRailCard.Visibility = Visibility.Collapsed;
            DetailDrawerCard.Visibility = Visibility.Collapsed;
        }
    }

    private void OverlayScrim_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_overlayShowsDetail) CloseDetailDrawer();
        else CloseOverlayDrawer();
    }

    private void Root_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_isClosed) return;
        bool ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        bool shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        bool alt = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        // Ctrl+Shift+G always resets immediately to safe G-only mode even inside TextBoxes
        if (ctrl && shift && e.Key == VirtualKey.G)
        {
            e.Handled = true;
            ResetToSafeEveryoneOnly();
            return;
        }

        if (e.Key == VirtualKey.Escape)
        {
            if (_detailDrawerOpen || OverlayDrawerHost.Visibility == Visibility.Visible)
            {
                e.Handled = true;
                CloseDetailDrawer();
                CloseOverlayDrawer();
                return;
            }
            if (IsTextInputFocused())
            {
                e.Handled = true;
                CardsScrollViewer.Focus(FocusState.Programmatic);
            }
            return;
        }

        if (alt && e.Key == VirtualKey.Left)
        {
            e.Handled = true;
            NavigateHistory(-1);
            return;
        }
        if (alt && e.Key == VirtualKey.Right)
        {
            e.Handled = true;
            NavigateHistory(1);
            return;
        }

        if (IsTextInputFocused() || _activeTab != WorkshopBrowserTab.Explore)
            return;

        // '/' key focuses omni-search box
        if ((int)e.Key == 191 && !ctrl && !shift && !alt)
        {
            e.Handled = true;
            SearchInput.Focus(FocusState.Keyboard);
            SearchInput.SelectAll();
            return;
        }

        // '[' / ']' paginate previous / next
        if ((int)e.Key == 219 && !ctrl && !alt)
        {
            e.Handled = true;
            GoToRelativePage(-1);
            return;
        }
        if ((int)e.Key == 221 && !ctrl && !alt)
        {
            e.Handled = true;
            GoToRelativePage(1);
        }
    }

    internal void RefreshExternalLibraryState()
    {
        if (_isClosed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosed) return;
            RefreshRealizedCardStates();
            if (_activeDetailItem is { } active) BindDetail(active);
            UpdateSelectionSummary();
        });
    }

    private void UpdateApiKeyStatusUi()
    {
        ApiKeyStatusText.Text = _hasSavedApiKey
            ? UiText.Get("已保存个人 API Key（本机 DPAPI 加密）。")
            : UiText.Get("未配置（默认使用免 Key Web SSR / Steam 本地通道）。");
        ApiKeyStatusText.Foreground = _hasSavedApiKey ? _safeGreenBrush : _textSecondaryBrush;
        ClearApiKeyButton.IsEnabled = _hasSavedApiKey;
    }

    private void SaveApiKeyButton_Click(object sender, RoutedEventArgs e)
    {
        string raw = ApiKeyPasswordBox.Password.Trim();
        ApiKeyPasswordBox.Password = "";
        if (raw.Length == 0) { _options.ShowToast?.Invoke(UiText.Get("密钥不能为空"), UiText.Get("请输入有效的 Steam Web API Key 后再保存。")); return; }
        try
        {
            WorkshopApiKeyVault.SaveApiKey(LocalDataPaths.ProfileDirectory, raw);
            _hasSavedApiKey = true; _cursorByPage.Clear(); UpdateApiKeyStatusUi();
            _options.ShowToast?.Invoke(UiText.Get("已保存个人 API Key"), UiText.Get("密钥已通过 Windows DPAPI 本机加密存储。"));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { _options.ShowToast?.Invoke(UiText.Get("保存密钥失败"), FormatFriendlyError(ex)); }
    }

    private void ClearApiKeyButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            WorkshopApiKeyVault.ClearApiKey(LocalDataPaths.ProfileDirectory);
            _hasSavedApiKey = false; _cursorByPage.Clear(); ApiKeyPasswordBox.Password = ""; UpdateApiKeyStatusUi();
            _options.ShowToast?.Invoke(UiText.Get("已清除个人 API Key"), UiText.Get("已切回免 Key Web SSR / Steam 本地通道。"));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { _options.ShowToast?.Invoke(UiText.Get("清除密钥失败"), FormatFriendlyError(ex)); }
    }

    private void SettingsMotionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppressUiEvents && !_isClosed && SettingsMotionCombo.SelectedItem is MotionOption option) SetMotionMode(option.Mode);
    }

    private void SetMotionMode(WorkshopPreviewMotionMode mode)
    {
        _motionMode = mode;
        _suppressUiEvents = true;
        try
        {
            int idx = mode switch { WorkshopPreviewMotionMode.All => 1, WorkshopPreviewMotionMode.Off => 2, _ => 0 };
            SettingsMotionCombo.SelectedIndex = idx;
        }
        finally { _suppressUiEvents = false; }
        ApplyMotionModeToRealizedCards();
    }

    private bool IsTextInputFocused()
    {
        if (Root.XamlRoot is null) return false;
        var focused = FocusManager.GetFocusedElement(Root.XamlRoot);
        return focused is TextBox or PasswordBox or RichEditBox;
    }

    private void Window_Closed(object sender, WindowEventArgs args)
    {
        _isClosed = true;
        StopRateLimitCountdown();
        CancelDebouncedSearch();
        CancelActiveSearch();
        StopQueuePolling();
        StopAllHoverGifs();
        try { _windowCts.Cancel(); } catch (ObjectDisposedException) { }

        try { _tourController?.Dispose(); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
        _tourController = null;
        if (_tourChrome is not null)
        {
            try { _tourChrome.HintPill.SizeChanged -= TitleBarTourHost_SizeChanged; } catch (Exception ex) when (ex is not OutOfMemoryException) { }
            try { _tourChrome.Dispose(); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
            _tourChrome = null;
        }

        _textShadowHelper?.Dispose();
        _textShadowHelper = null;
        CancelDetailLoad();
        ReleaseDetailHeroResources();
        DisposeCardsAndPreviewCache();

        Root.Loaded -= Root_Loaded;
        Root.SizeChanged -= Root_SizeChanged;
        Root.PreviewKeyDown -= Root_KeyDown;
        TitleBarTourHost.SizeChanged -= TitleBarTourHost_SizeChanged;
        ModeSwitchContainer.SizeChanged -= TitleBarTourHost_SizeChanged;
        ThemeService.Active.ThemeChanged -= OnThemeChanged;

        // Mandatory per-HWND liquid-glass teardown (never affects MainWindow)
        WindowMaterialHelper.Detach(this, ref _backdrop);
        _windowCts.Dispose();
    }

    private void ShowDiagnosticBanner(WorkshopDiagnostic diagnostic, string? actionLabel = null, Action? onAction = null)
    {
        if (_isClosed) return;
        _bannerDiagnostic = diagnostic;
        _bannerActionCallback = onAction;
        DiagnosticBannerCodeText.Text = diagnostic.CodeChipText;
        DiagnosticBannerMessageText.Text = diagnostic.Message;
        if (!string.IsNullOrWhiteSpace(actionLabel) && onAction is not null)
        {
            DiagnosticBannerActionButton.Content = actionLabel;
            DiagnosticBannerActionButton.Visibility = Visibility.Visible;
        }
        else
        {
            DiagnosticBannerActionButton.Visibility = Visibility.Collapsed;
        }
        DiagnosticBanner.Visibility = Visibility.Visible;
    }

    private void HideDiagnosticBanner(string? onlyIfCode = null)
    {
        if (onlyIfCode is not null && !string.Equals(_bannerDiagnostic?.Code, onlyIfCode, StringComparison.Ordinal))
            return;
        _bannerDiagnostic = null;
        _bannerActionCallback = null;
        DiagnosticBanner.Visibility = Visibility.Collapsed;
    }

    private void DiagnosticBannerActionButton_Click(object sender, RoutedEventArgs e) =>
        _bannerActionCallback?.Invoke();

    private void DiagnosticBannerCloseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_bannerDiagnostic?.Code == WorkshopErrorCodes.CdnUnavailable)
            _cdnBannerDismissedForEpoch = _coverPageEpoch;
        HideDiagnosticBanner();
    }

    private void ShowErrorEmptyState(WorkshopDiagnostic diagnostic, Func<Task> retryAction)
    {
        StopRateLimitCountdown();
        _lastEmptyDiagnostic = diagnostic;
        _lastEmptyRetryAction = retryAction;

        EmptyStateIcon.Glyph = diagnostic.Code switch
        {
            WorkshopErrorCodes.SteamNotRunning or WorkshopErrorCodes.SteamNotLoggedIn or WorkshopErrorCodes.SteamInitFailed => "\uE7BA",
            WorkshopErrorCodes.WorkshopNotFound => "\uE721",
            WorkshopErrorCodes.WorkshopRateLimited => "\uE916",
            _ => "\uE783"
        };
        EmptyErrorCodeText.Text = diagnostic.CodeChipText;
        EmptyErrorCodeBadge.Visibility = Visibility.Visible;
        EmptyStateTitle.Text = diagnostic.Title;
        EmptyStateSubtitle.Text = diagnostic.Message;

        EmptyRetryButton.Visibility = Visibility.Visible;
        EmptyRetryButton.IsEnabled = true;
        EmptyRetryButton.Content = UiText.Get("重试");

        bool showLaunchSteam = diagnostic.PrimaryAction == WorkshopDiagnosticAction.LaunchSteam
            || diagnostic.SecondaryAction == WorkshopDiagnosticAction.LaunchSteam;
        bool showLaunchWe = diagnostic.PrimaryAction == WorkshopDiagnosticAction.LaunchWallpaperEngine
            || diagnostic.SecondaryAction == WorkshopDiagnosticAction.LaunchWallpaperEngine;

        if (showLaunchSteam)
        {
            EmptyLaunchAppButton.Content = UiText.Get("启动 Steam");
            EmptyLaunchAppButton.Tag = WorkshopDiagnosticAction.LaunchSteam;
            EmptyLaunchAppButton.Visibility = Visibility.Visible;
        }
        else if (showLaunchWe)
        {
            EmptyLaunchAppButton.Content = UiText.Get("启动 WE");
            EmptyLaunchAppButton.Tag = WorkshopDiagnosticAction.LaunchWallpaperEngine;
            EmptyLaunchAppButton.Visibility = Visibility.Visible;
        }
        else
        {
            EmptyLaunchAppButton.Visibility = Visibility.Collapsed;
            EmptyLaunchAppButton.Tag = null;
        }

        bool showWebRetry = _options.RetryWebOnlyAsync is not null
            && (diagnostic.SecondaryAction == WorkshopDiagnosticAction.RetryWebOnly
                || diagnostic.Code is WorkshopErrorCodes.SteamNotRunning or WorkshopErrorCodes.SteamInitFailed);
        EmptyRetryWebButton.Visibility = showWebRetry ? Visibility.Visible : Visibility.Collapsed;

        EmptyOpenBrowserButton.Visibility = Visibility.Visible;
        EmptyDiagFooterRow.Visibility = Visibility.Visible;

        EmptyStatePanel.Visibility = Visibility.Visible;
        CardsScrollViewer.Visibility = Visibility.Collapsed;

        if (diagnostic.Code == WorkshopErrorCodes.WorkshopRateLimited)
        {
            int wait = diagnostic.RetryAfterSeconds ?? WorkshopSubscriptions.HttpRateLimitRemainingSeconds;
            if (wait > 0) StartRateLimitCountdown(wait);
        }
    }

    private void ClearErrorEmptyState()
    {
        StopRateLimitCountdown();
        _lastEmptyDiagnostic = null;
        _lastEmptyRetryAction = null;
        EmptyStateIcon.Glyph = "\uE721";
        EmptyErrorCodeBadge.Visibility = Visibility.Collapsed;
        EmptyRetryButton.Visibility = Visibility.Collapsed;
        EmptyLaunchAppButton.Visibility = Visibility.Collapsed;
        EmptyLaunchAppButton.Tag = null;
        EmptyRetryWebButton.Visibility = Visibility.Collapsed;
        EmptyDiagFooterRow.Visibility = Visibility.Collapsed;
    }

    private void StartRateLimitCountdown(int seconds)
    {
        StopRateLimitCountdown();
        _rateLimitRemainingSeconds = Math.Clamp(seconds, 1, 300);
        EmptyRetryButton.IsEnabled = false;
        EmptyRetryButton.Content = UiText.Format($"重试（{_rateLimitRemainingSeconds}s）");

        _rateLimitTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _rateLimitTimer.Tick += (_, _) =>
        {
            if (_isClosed)
            {
                StopRateLimitCountdown();
                return;
            }
            _rateLimitRemainingSeconds--;
            if (_rateLimitRemainingSeconds <= 0)
            {
                StopRateLimitCountdown();
                EmptyRetryButton.IsEnabled = true;
                EmptyRetryButton.Content = UiText.Get("重试");
            }
            else
            {
                EmptyRetryButton.Content = UiText.Format($"重试（{_rateLimitRemainingSeconds}s）");
            }
        };
        _rateLimitTimer.Start();
    }

    private void StopRateLimitCountdown()
    {
        if (_rateLimitTimer is null) return;
        _rateLimitTimer.Stop();
        _rateLimitTimer = null;
    }

    private void EmptyRetryButton_Click(object sender, RoutedEventArgs e)
    {
        WorkshopSubscriptions.ResetHttpBrowseCircuitForRetry();
        if (_lastEmptyRetryAction is { } action)
            _ = action();
        else
            _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: false);
    }

    private void EmptyLaunchAppButton_Click(object sender, RoutedEventArgs e)
    {
        if (EmptyLaunchAppButton.Tag is WorkshopDiagnosticAction.LaunchWallpaperEngine)
            TriggerLaunchWallpaperEngine();
        else
            TriggerLaunchSteam();
    }

    private void EmptyRetryWebButton_Click(object sender, RoutedEventArgs e) =>
        _ = RunWebOnlyRetryAsync();

    private void EmptyCopyDiagButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastEmptyDiagnostic is not { } diag) return;
        CopyDiagnosticToClipboard(diag, $"Tab={_activeTab}; Mode={_currentMode}; Sort={_currentSort}");
    }

    private void TriggerLaunchSteam()
    {
        if (_options.LaunchSteam is { } launch)
        {
            launch();
            return;
        }
        if (!WorkshopDiagnostics.TryLaunchSteam())
            _options.ShowToast?.Invoke(UiText.Get("Steam 未启动"), WorkshopDiagnostics.SteamNotRunning().FormatCompactLine());
    }

    private void TriggerLaunchWallpaperEngine()
    {
        if (_options.LaunchWallpaperEngine is { } launch)
        {
            launch();
            return;
        }
        var diag = WorkshopDiagnostics.WeNotInstalled();
        _options.ShowToast?.Invoke(diag.Title, diag.FormatCompactLine());
    }

    private void CopyDiagnosticToClipboard(WorkshopDiagnostic diagnostic, string context)
    {
        try
        {
            var pkg = new DataPackage();
            pkg.SetText(diagnostic.FormatClipboardText(context));
            Clipboard.SetContent(pkg);
            _options.ShowToast?.Invoke(UiText.Get("已复制诊断信息"), diagnostic.CodeChipText);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _options.ShowToast?.Invoke(UiText.Get("复制失败"), WorkshopDiagnostics.Classify(ex).FormatCompactLine());
        }
    }
}
