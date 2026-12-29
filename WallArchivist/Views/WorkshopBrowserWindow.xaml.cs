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
using WallArchivist.Classification;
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
    public Func<XamlRoot?, Window?, Task>? OpenScreenshotModeFallbackAsync { get; init; }
    public Func<XamlRoot?, Window?, Task>? OpenSharePackImportAsync { get; init; }
    public WorkshopFilterPresetsStore? PresetsStore { get; init; }
    public Func<IReadOnlyList<WorkshopBrowserPresetEntry>>? LoadPresets { get; init; }
    public Action<IReadOnlyList<WorkshopBrowserPresetEntry>>? SavePresets { get; init; }
    public Func<ClassificationRules?>? GetClassificationRules { get; init; }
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
    private const double FilterRailWidthDip = 220.0;
    private const double DetailDrawerWidthDip = 328.0;
    private const int SearchDebounceMs = 280;
    private const string TaskbarAppUserModelId = "WallArchivist.WorkshopBrowser";

    private sealed record SortOption(WorkshopBrowseSort Sort, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record MotionOption(WorkshopPreviewMotionMode Mode, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly WorkshopBrowserWindowOptions _options;
    private readonly CancellationTokenSource _windowCts = new();
    private CancellationTokenSource? _searchCts;
    private DispatcherTimer? _searchDebounceTimer;
    private readonly WorkshopBrowseHistoryStack _history = new();
    private readonly Dictionary<uint, string> _cursorByPage = [];
    private string _lastQuerySignature = "";
    private bool _hasSavedApiKey;
    private string? _cachedApiKey;
    private bool _apiKeyLoaded;
    private bool _isMaximized;
    private int _layoutSyncQueued;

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
    private bool _isHidden;
    private bool _allowRealClose;
    private bool _suppressUiEvents;

    internal bool IsHidden => _isHidden;
    internal bool IsMaximized => _isMaximized;
    internal event Action<bool>? MaximizedStateChanged;
    internal event Action? HiddenForReuse;
    private bool IsClosingOrHidden => _isClosed || _isHidden;
    private int _requestEpoch;
    private int _hideEpoch;

    private static bool IsRoClosedOrWindowDestroyed(Exception ex) =>
        ex is COMException or InvalidOperationException or ObjectDisposedException;

    private static void TryHideFlyout(Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase? flyout)
    {
        if (flyout is not { IsOpen: true }) return;
        try { flyout.Hide(); }
        catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
    }

    private WorkshopBrowsePage? _currentPageData;
    private List<WorkshopBrowseItem> _rawPageItems = [];
    private readonly ObservableCollection<WorkshopBrowseItem> _visibleItems = [];
    private readonly Dictionary<ulong, WorkshopBrowseItem> _selectedItems = [];
    private string _lastSearchTextForSelection = "";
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
    private readonly SolidColorBrush _statusBarGlazeBrush = new(Colors.Transparent);
    private TextShadowHelper? _textShadowHelper;

    // Owned theme brushes mutated in-place (zero allocation churn on theme/live-glass updates)
    private readonly SolidColorBrush _transparentBrush = new(Colors.Transparent);
    private readonly SolidColorBrush _panelBrush = new();
    private readonly SolidColorBrush _panelSubtleBrush = new();
    private readonly SolidColorBrush _cardBrush = new();
    private readonly SolidColorBrush _cardHoverBrush = new();
    private readonly SolidColorBrush _coverFallbackBrush = new();
    private readonly SolidColorBrush _coverLoadingBrush = new();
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
    private readonly SolidColorBrush _localFilterBadgeBgBrush = new();
    private readonly SolidColorBrush _localFilterBadgeFgBrush = new();
    private readonly SolidColorBrush _localFilterBadgeBorderBrush = new(Colors.Transparent);

    private string? _lastDetectedPasteTarget;
    private ulong _lastDetectedPasteId;
    private bool _lastDetectedPasteIsCollection;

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
        InitializeSmartAliasExpansion();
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
        QueuePopoverButton.SizeChanged += TitleBarTourHost_SizeChanged;
        ThemeService.Active.ThemeChanged += OnThemeChanged;
        AppWindow.Changed += OnAppWindowChanged;
        AppWindow.Closing += OnAppWindowClosing;
        Closed += Window_Closed;

        if (!string.IsNullOrWhiteSpace(options.InitialSearchText))
        {
            _suppressUiEvents = true;
            SearchInput.Text = options.InitialSearchText;
            _suppressUiEvents = false;
            OnSearchTextChangedForAliases(options.InitialSearchText, resetMultiAlias: true);
        }

        UpdateModeVisuals();
        UpdateRatingSafetyPill();
        UpdateDensityToggleVisual();
        UpdateResponsiveLayout(Root.ActualWidth > 0 ? Root.ActualWidth : 1380);
        UpdateDiskSpaceSummary();
        UpdateSelectionSummary();
        PushAndExecuteInitialBrowse();
    }

    private void ConfigureWindowChrome()
    {
        Title = UiText.Get("创意工坊浏览");

        var owner = App.Current.MainWindow;

        // Mandatory liquid-glass ordering: presenter -> icon -> titlebar -> placement
        // BEFORE ApplyThemeResources() attaches SystemBackdrop and wall_glass.dll.
        // Keep independent top-level workbench (no Win32 owner binding) so it minimizes/focuses freely.
        var presenter = OverlappedPresenter.Create();
        presenter.IsMinimizable = true;
        presenter.IsMaximizable = true;
        presenter.IsResizable = true;
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = true;

        WindowMaterialHelper.ApplySharedIcon(this, App.AppIconPath);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragArea);
        // Independent taskbar identity (no Win32 owner binding) so Workshop & MainWindow minimize/restore cleanly.
        WindowMaterialHelper.ApplyWindowAppUserModelId(WindowNative.GetWindowHandle(this), TaskbarAppUserModelId);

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

        RatingFlyoutHeading.Text = UiText.Get("工坊分级（官方 3 档）");
        FlyoutRatingEveryone.Content = UiText.Get("全年龄");
        FlyoutRatingQuestionable.Content = UiText.Get("轻度");
        FlyoutRatingMature.Content = "R-18";
        FlyoutRatingUnknown.Content = UiText.Get("未分级");
        ResetSafeGLabel.Text = UiText.Get("仅看全年龄（Ctrl+Shift+G）");
        RatingFlyoutSafetyNote.Text = UiText.Get("Steam 创意工坊官方仅提供 3 档分级（全年龄 / 轻度 / R-18）。默认继承主库分级，本地「大尺度」按 R-18 映射；R-18 不会写入预设。");

        ShortcutsHeading.Text = UiText.Get("快捷键");
        ShortcutsBody.Text = UiText.Get("/  聚焦搜索框\nEsc  关闭详情或筛选抽屉\nCtrl+Shift+G  仅看全年龄\n[ / ]  上一页 / 下一页\nAlt+← / →  后退 / 前进");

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

        HideInstalledLabel.Text = UiText.Get("隐藏已在库中");
        AutomationProperties.SetName(HideInstalledToggle, HideInstalledLabel.Text);
        ToolTipService.SetToolTip(HideInstalledToggle, UiText.Get("隐藏本地已订阅或已在库中的工坊作品。"));
        PrivacyBlurLabel.Text = UiText.Get("遮罩非全年龄");
        AutomationProperties.SetName(PrivacyBlurToggle, PrivacyBlurLabel.Text);
        ToolTipService.SetToolTip(PrivacyBlurToggle, UiText.Get("开启后非全年龄封面默认模糊锁住；允许 R-18 时若仍见遮罩，请关闭此开关。"));
        PrivacyBlurToggle.IsChecked = _maskSensitive;

        EmptyResetFiltersButton.Content = UiText.Get("重置筛选");
        EmptyOpenBrowserButton.Content = UiText.Get("在浏览器打开");
        ApplyDiagnosticLocalizedText();
        ApplyAliasLocalizedText();

        NameAction(PrevPageButton, UiText.Get("上一页"));
        NameAction(NextPageButton, UiText.Get("下一页"));
        ToolTipService.SetToolTip(PrevPageButton, UiText.Get("上一页"));
        ToolTipService.SetToolTip(NextPageButton, UiText.Get("下一页"));
        ToolTipService.SetToolTip(ContextBack, UiText.Get("返回画廊"));
        NameAction(QueuePopoverButton, UiText.Get("下载队列"));
        NameAction(QuickSelectPageButton, UiText.Get("全选本页可订阅"));
        ToolTipService.SetToolTip(SubscribeSelectedButton, UiText.Get("订阅并让 Steam 开始下载已勾选的工坊作品。"));
        PagePrefixText.Text = UiText.Get("第");
        PageTotalText.Text = "/ —";

        SelectAllEligibleButton.Content = UiText.Get("全选本页");
        ToolTipService.SetToolTip(SelectAllEligibleButton, UiText.Get("全选本页可订阅"));
        AutomationProperties.SetName(SelectAllEligibleButton, UiText.Get("全选本页可订阅"));
        ClearSelectionButton.Content = UiText.Get("取消");
        AutoRefreshCheck.Content = UiText.Get("下载完自动刷新");
        SubscribeSelectedLabel.Text = UiText.Get("批量订阅");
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
        OpenScreenshotLegacyLabel.Text = UiText.Get("打开截图识图窗口");

        ToolTipService.SetToolTip(NavBackButton, UiText.Get("后退（Alt+←）"));
        ToolTipService.SetToolTip(NavForwardButton, UiText.Get("前进（Alt+→）"));
        ToolTipService.SetToolTip(ToggleFiltersButton, UiText.Get("展开或收起左侧筛选栏"));
        ToolTipService.SetToolTip(RatingSafetyPillButton, UiText.Get("年龄分级保护（Ctrl+Shift+G 仅看全年龄）"));
        ToolTipService.SetToolTip(ShortcutsHelpButton, UiText.Get("查看键盘快捷键"));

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
        if (_isClosed || _isHidden) return;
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
        bool darkLiveGlass = !light && palette.IsTranslucent && (signature.Material.LiveGlassAttached || palette.Panel.A == 0);

        WindowMaterialHelper.SetBrushColor(_panelBrush, Surface(palette.Panel, 130, 214, darkLiveGlass));
        WindowMaterialHelper.SetBrushColor(_panelSubtleBrush, Surface(palette.PanelSubtle, 20, 92, darkLiveGlass));
        WindowMaterialHelper.SetBrushColor(_borderHairlineBrush, darkLiveGlass && !theme.IsHighContrast
            ? Color.FromArgb(Math.Max(palette.BorderHairline.A, (byte)0x48), 0xFF, 0xFF, 0xFF)
            : WindowMaterialHelper.ToWinUiColor(palette.BorderHairline));
        WindowMaterialHelper.SetBrushColor(_statusBarGlazeBrush, darkLiveGlass && !theme.IsHighContrast
            ? WindowMaterialHelper.ToWinUiColor(palette.PanelSubtle)
            : Colors.Transparent);
        WindowMaterialHelper.SetBrushColor(_cardBrush, Surface(palette.Card, 150, 210, darkLiveGlass));
        WindowMaterialHelper.SetBrushColor(_cardHoverBrush, Surface(palette.CardHover, 166, 226, darkLiveGlass));
        WindowMaterialHelper.SetBrushColor(_coverFallbackBrush, Surface(palette.CoverFallback, 120, 190, darkLiveGlass));
        WindowMaterialHelper.SetBrushColor(
            _coverLoadingBrush,
            theme.IsHighContrast
                ? WindowMaterialHelper.ToWinUiColor(palette.PanelSubtle)
                : light
                    ? Color.FromArgb(0x28, 0x0F, 0x17, 0x2A)
                    : Color.FromArgb(0x34, 0x12, 0x19, 0x26));
        WindowMaterialHelper.SetBrushColor(_textPrimaryBrush, palette.TextPrimary);
        WindowMaterialHelper.SetBrushColor(_textSecondaryBrush, palette.TextSecondary);
        WindowMaterialHelper.SetBrushColor(_tabActiveBgBrush, palette.TabActiveBackground);
        WindowMaterialHelper.SetBrushColor(_pillBgBrush, Surface(palette.PillBackground, 120, 210, darkLiveGlass));
        WindowMaterialHelper.SetBrushColor(_pillBorderBrush, palette.PillBorder);
        WindowMaterialHelper.SetBrushColor(_accentBrush, signature.PrimaryColor);

        if (theme.IsHighContrast)
        {
            WindowMaterialHelper.SetBrushColor(_safeGreenBrush, palette.TextPrimary);
            WindowMaterialHelper.SetBrushColor(_safeGreenBgBrush, palette.PanelSubtle);
            WindowMaterialHelper.SetBrushColor(_warnAmberBrush, palette.TextPrimary);
            WindowMaterialHelper.SetBrushColor(_warnAmberBgBrush, palette.PanelSubtle);
            WindowMaterialHelper.SetBrushColor(_dangerRedBrush, palette.TextPrimary);
            WindowMaterialHelper.SetBrushColor(_dangerRedBgBrush, palette.PanelSubtle);
            WindowMaterialHelper.SetBrushColor(_infoBlueBrush, palette.TextPrimary);
            WindowMaterialHelper.SetBrushColor(_infoBlueBgBrush, palette.PanelSubtle);
            WindowMaterialHelper.SetBrushColor(_localFilterBadgeFgBrush, palette.TextPrimary);
            WindowMaterialHelper.SetBrushColor(_localFilterBadgeBgBrush, palette.PanelSubtle);
            WindowMaterialHelper.SetBrushColor(_localFilterBadgeBorderBrush, palette.BorderHairline);
        }
        else
        {
            WindowMaterialHelper.SetBrushColor(_safeGreenBrush, light ? Color.FromArgb(255, 5, 122, 85) : Color.FromArgb(255, 52, 211, 153));
            WindowMaterialHelper.SetBrushColor(_safeGreenBgBrush, light ? Color.FromArgb(34, 16, 185, 129) : Color.FromArgb(44, 16, 185, 129));
            WindowMaterialHelper.SetBrushColor(_warnAmberBrush, light ? Color.FromArgb(255, 146, 64, 14) : Color.FromArgb(255, 251, 191, 36));
            WindowMaterialHelper.SetBrushColor(_warnAmberBgBrush, light ? Color.FromArgb(38, 245, 158, 11) : Color.FromArgb(44, 245, 158, 11));
            WindowMaterialHelper.SetBrushColor(_dangerRedBrush, light ? Color.FromArgb(255, 185, 28, 28) : Color.FromArgb(255, 248, 113, 113));
            WindowMaterialHelper.SetBrushColor(_dangerRedBgBrush, light ? Color.FromArgb(36, 239, 68, 68) : Color.FromArgb(44, 239, 68, 68));
            WindowMaterialHelper.SetBrushColor(_infoBlueBrush, light ? Color.FromArgb(255, 29, 78, 216) : Color.FromArgb(255, 96, 165, 250));
            WindowMaterialHelper.SetBrushColor(_infoBlueBgBrush, light ? Color.FromArgb(30, 59, 130, 246) : Color.FromArgb(44, 59, 130, 246));
            if (darkLiveGlass)
            {
                WindowMaterialHelper.SetBrushColor(_localFilterBadgeBgBrush, palette.PanelSubtle);
                WindowMaterialHelper.SetBrushColor(_localFilterBadgeFgBrush, Color.FromArgb(0xFF, 0xD8, 0xEC, 0xFF));
                WindowMaterialHelper.SetBrushColor(_localFilterBadgeBorderBrush, Color.FromArgb(0x4A, 0xBF, 0xDB, 0xFE));
            }
            else
            {
                WindowMaterialHelper.SetBrushColor(_localFilterBadgeBgBrush, light ? Color.FromArgb(30, 59, 130, 246) : Color.FromArgb(44, 59, 130, 246));
                WindowMaterialHelper.SetBrushColor(_localFilterBadgeFgBrush, light ? Color.FromArgb(255, 29, 78, 216) : Color.FromArgb(255, 96, 165, 250));
                WindowMaterialHelper.SetBrushColor(_localFilterBadgeBorderBrush, Colors.Transparent);
            }
        }

        var chromeRim = WindowMaterialHelper.UpdateGlassRimBrush(
            ref _glassRimBrush, palette.IsTranslucent, light, _borderHairlineBrush);
        UpdateOptics(palette, darkLiveGlass);
        ModeSwitchContainer.BorderBrush = chromeRim;
        EmptyStatePanel.BorderBrush = ContextSeal.BorderBrush = chromeRim;
        FilterRailCard.BorderBrush = chromeRim;
        DetailDrawerCard.BorderBrush = chromeRim;
        FloatingSelectionBar.BorderBrush = chromeRim;
        OverlayDrawerHost.BorderBrush = chromeRim;
        ScreenshotPlaceholderPanel.BorderBrush = chromeRim;
        TitleBarScrim.Background = WindowMaterialHelper.UpdateAdaptiveTextScrimBrush(ref _topScrimBrush, palette);

        if (!_themeBindingsInitialized)
        {
            _themeBindingsInitialized = true;
            WindowTitleText.Foreground = _textPrimaryBrush;
            TitleIcon.Foreground = _accentBrush;
            ModeSwitchContainer.Background = _panelBrush;
            QueuePopoverButton.Foreground = _textPrimaryBrush;
            QueuePopoverIcon.Foreground = _textPrimaryBrush;
            QueueCountBadge.Background = _accentBrush;
            QueueCountText.Foreground = _badgeFgBrush;
            QueueActiveDot.Fill = _safeGreenBrush;
            QueueFlyoutFooter.BorderBrush = _borderHairlineBrush;
            QueueHeaderStatusText.Foreground = _textSecondaryBrush;
            QueueEmptyIcon.Foreground = _textSecondaryBrush;
            QueueRetryAllButton.Foreground = _accentBrush;
            QueueClearDoneButton.Foreground = _textSecondaryBrush;

            OverlayScrim.Background = _veilBrush;
            EmptyStatePanel.Background = _raisedBrush;
            SearchProgress.Foreground = ContextIcon.Foreground = _accentBrush;
            ContextHeader.BorderBrush = DiskBudgetBar.Background = _borderHairlineBrush;
            ExploreStatusBar.Background = _statusBarGlazeBrush;
            ExploreStatusBar.BorderBrush = _borderHairlineBrush;
            FloatingBarSeparator.Background = _borderHairlineBrush;
            ContextSeal.Background = _tabActiveBgBrush;
            ContextCaption.Foreground = QueueEmpty.Foreground = _textSecondaryBrush;
            ContextTitle.Foreground = ContextBack.Foreground = _textPrimaryBrush;
            SearchBoxContainer.Background = _pillBgBrush;
            SearchBoxContainer.BorderBrush = _pillBorderBrush;
            SortCombo.Background = _pillBgBrush;
            SortCombo.BorderBrush = _pillBorderBrush;
            PageJumpInput.Background = _panelSubtleBrush;
            PageJumpInput.BorderBrush = _borderHairlineBrush;
            PageJumpInput.Foreground = _textPrimaryBrush;
            SearchInput.Foreground = _textPrimaryBrush;
            SearchInput.PlaceholderForeground = _textSecondaryBrush;
            Typography.SetNumeralAlignment(Root, FontNumeralAlignment.Tabular);
            FilterRailCard.Background = _panelBrush;
            DetailDrawerCard.Background = _raisedBrush;
            OverlayDrawerHost.Background = _raisedBrush;
            FloatingSelectionBar.Background = _raisedBrush;
            LinksModePanel.Background = _panelBrush;
            LinksModePanel.BorderBrush = _borderHairlineBrush;
            LinksModeInfoCard.Background = _panelSubtleBrush;
            LinksModeInfoCard.BorderBrush = _borderHairlineBrush;
            ScreenshotModePanel.Background = _panelBrush;
            ScreenshotModePanel.BorderBrush = _borderHairlineBrush;
            ScreenshotPlaceholderPanel.Background = _panelSubtleBrush;

            ToggleFiltersButton.Foreground = _textPrimaryBrush;
            NavBackButton.Foreground = _textPrimaryBrush;
            NavForwardButton.Foreground = _textPrimaryBrush;
            DensityToggleButton.Foreground = _textPrimaryBrush;
            ShortcutsHelpButton.Foreground = _textPrimaryBrush;
            SettingsButton.Foreground = _textPrimaryBrush;
            QuickSelectPageButton.Foreground = _textSecondaryBrush;
            PrevPageButton.Foreground = _textPrimaryBrush;
            NextPageButton.Foreground = _textPrimaryBrush;
            SelectAllEligibleButton.Foreground = _textPrimaryBrush;
            ClearSelectionButton.Foreground = _textSecondaryBrush;
            BackendBadgeBorder.Background = _panelSubtleBrush;
            BackendBadgeBorder.BorderBrush = _borderHairlineBrush;
            BackendBadgeText.Foreground = _textSecondaryBrush;
            DowngradeNoticeBadge.Background = _warnAmberBgBrush;
            DowngradeNoticeBadge.BorderBrush = _borderHairlineBrush;
            DowngradeNoticeText.Foreground = _warnAmberBrush;
            ApplyDiagnosticThemeResources();
            ApplyAliasThemeResources();
            PasteHintBanner.Background = _infoBlueBgBrush;
            PasteHintBanner.BorderBrush = _borderHairlineBrush;
            PasteHintText.Foreground = _textPrimaryBrush;

            ResultSummaryText.Foreground = _textSecondaryBrush;
            PagePrefixText.Foreground = _textSecondaryBrush;
            PageTotalText.Foreground = _textPrimaryBrush;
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

        // Lift bottom status/pagination text foregrounds on bright desktop wallpapers in dark live glass
        var statusInk = darkLiveGlass && !theme.IsHighContrast ? _textPrimaryBrush : _textSecondaryBrush;
        QuickSelectPageButton.Foreground = statusInk;
        PagePrefixText.Foreground = statusInk;
        ResultSummaryText.Foreground = statusInk;
        DiskSpaceText.Foreground = statusInk;

        var readability = WindowMaterialHelper.ComputeSecondaryReadability(theme, palette);
        WindowMaterialHelper.ApplyReadabilityTextShadows(
            ref _textShadowHelper, Root, "WorkshopTextShadowHost", readability,
            [WindowTitleText, ResultSummaryText, PagePrefixText, PageTotalText, SelectionSummaryText, DiskSpaceText, ContextTitle, ContextCaption]);
        if (Root.Children.OfType<Canvas>().FirstOrDefault(c => c.Name == "WorkshopTextShadowHost") is { } shadowHost)
            Grid.SetRowSpan(shadowHost, 3);

        WindowMaterialHelper.ApplyTitleBarColors(this, WindowMaterialHelper.ToWinUiColor(palette.TextPrimary));
        _tourChrome?.UpdateTheme(_textPrimaryBrush.Color, _accentBrush);
        UiFlyouts.RefreshTheme(QueueFlyout);
        UiFlyouts.RefreshTheme(SettingsFlyout);
        UiFlyouts.RefreshTheme(RatingSafetyFlyout);
        UiFlyouts.RefreshTheme(WorkCharactersOverflowFlyout);
        ApplyWorkshopPresetBarTheme();
        UpdateModeVisuals();
        UpdateRatingSafetyPill();
        UpdateDetailDrawerTheme();
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (IsClosingOrHidden) return;
        try
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (IsClosingOrHidden) return;
                try { ApplyThemeResources(); }
                catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
            });
        }
        catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
    }

    private bool IsWindowMinimized()
    {
        try
        {
            return AppWindow?.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };
        }
        catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex))
        {
            return false;
        }
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (IsClosingOrHidden || (!args.DidPresenterChange && !args.DidVisibilityChange))
            return;

        bool nextMaximized;
        try
        {
            nextMaximized = sender.IsVisible
                && sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };
        }
        catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex))
        {
            return;
        }

        if (nextMaximized == _isMaximized)
            return;

        _isMaximized = nextMaximized;
        bool stateSnapshot = nextMaximized;
        try
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (IsClosingOrHidden || _isMaximized != stateSnapshot) return;
                try { MaximizedStateChanged?.Invoke(stateSnapshot); }
                catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
            });
        }
        catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
    }

    private void Root_Loaded(object sender, RoutedEventArgs e)
    {
        if (IsClosingOrHidden) return;
        UpdateTitleBarPassthroughRects();
        UpdateResponsiveLayout(Root.ActualWidth);
        if (CardsRepeater.ActualWidth >= 1)
            UpdateCardGridLayout(CardsRepeater.ActualWidth);
        _tourChrome?.ScheduleFirstVisitHintIfUnseen();
    }

    private void Root_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (IsClosingOrHidden) return;
        ScheduleLayoutSync();
    }

    private void TitleBarTourHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (IsClosingOrHidden) return;
        ScheduleLayoutSync();
    }

    private void ScheduleLayoutSync()
    {
        if (IsClosingOrHidden || Interlocked.Exchange(ref _layoutSyncQueued, 1) != 0)
            return;

        bool queued = false;
        try
        {
            queued = DispatcherQueue.TryEnqueue(() =>
            {
                Interlocked.Exchange(ref _layoutSyncQueued, 0);
                if (IsClosingOrHidden || IsWindowMinimized() || !Root.IsLoaded)
                    return;
                try
                {
                    UpdateTitleBarPassthroughRects();
                    if (Root.ActualWidth >= 1)
                        UpdateResponsiveLayout(Root.ActualWidth);
                    if (CardsRepeater.ActualWidth >= 1)
                        UpdateCardGridLayout(CardsRepeater.ActualWidth);
                }
                catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
            });
        }
        catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex))
        {
            queued = false;
        }

        if (!queued)
            Interlocked.Exchange(ref _layoutSyncQueued, 0);
    }

    private void UpdateTitleBarPassthroughRects()
    {
        if (IsClosingOrHidden || !Root.IsLoaded || Root.XamlRoot is null) return;
        try
        {
            var nonClient = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            var elements = _tourChrome is not null
                ? new FrameworkElement[] { ModeSwitchContainer, QueuePopoverButton, SettingsButton, _tourChrome.Root }
                : new FrameworkElement[] { ModeSwitchContainer, QueuePopoverButton, SettingsButton };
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
                Body: UiText.Get("可搜词、排除词或直接粘贴工坊链接/ID。默认继承主库年龄分级，按 Ctrl+Shift+G 秒回仅全年龄。"),
                ResolveTarget: () => SearchInput),
            new(
                Id: "ws-filters",
                Title: UiText.Get("多维筛选与本地体积过滤"),
                Body: UiText.Get("左侧支持类型、适配主屏分辨率、三态标签（单击包含/双击或右键排除）与已保存预设。"),
                ResolveTarget: () => _filterRailExpanded && FilterRailCard.Visibility == Visibility.Visible ? FilterRailCard : ToggleFiltersButton),
            new(
                Id: "ws-queue",
                Title: UiText.Get("悬停一键订阅与下载队列"),
                Body: UiText.Get("悬停封面右下角可直接订阅或设为壁纸；点击顶栏下载图标随时打开紧凑下载队列气泡。"),
                ResolveTarget: () => QueuePopoverButton)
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
        if (IsClosingOrHidden) return;
        bool ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        bool shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        bool alt = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        // Ctrl+Shift+G always resets immediately to safe G-only mode even inside TextBoxes
        if (ctrl && shift && e.Key == VirtualKey.G) { e.Handled = true; ResetToSafeEveryoneOnly(); return; }
        if (e.Key == VirtualKey.F1 && !ctrl && !shift && !alt)
        {
            e.Handled = true;
            _ = ShortcutHelpDialog.ShowAsync(Root.XamlRoot, "创意工坊浏览",
            [
                ("Ctrl + F, /", "聚焦工坊搜索框"),
                ("Ctrl + Shift + G", "立即切换至全年龄安全模式"),
                ("Alt + ← / →", "后退或前进浏览历史"),
                ("[ / ]", "切换上一页或下一页"),
                ("Esc", "关闭详情抽屉、队列气泡或退出输入"),
                ("F1", "打开本快捷键一览")
            ]);
            return;
        }
        if (ShortcutHelpDialog.IsOpenFor(Root.XamlRoot)) return;
        if (ctrl && !shift && !alt && e.Key == VirtualKey.F && _activeTab == WorkshopBrowserTab.Explore)
        {
            e.Handled = true; SearchInput.Focus(FocusState.Keyboard); SearchInput.SelectAll(); return;
        }
        if (e.Key == VirtualKey.Escape)
        {
            if (_detailDrawerOpen || OverlayDrawerHost.Visibility == Visibility.Visible)
            { e.Handled = true; CloseDetailDrawer(); CloseOverlayDrawer(); }
            else if (_queuePopoverOpen)
            { e.Handled = true; QueueFlyout.Hide(); }
            else if (IsTextInputFocused() && _activeTab == WorkshopBrowserTab.Explore)
            { e.Handled = true; CardsScrollViewer.Focus(FocusState.Programmatic); }
            return;
        }
        if (alt && e.Key == VirtualKey.Left) { e.Handled = true; NavigateHistory(-1); return; }
        if (alt && e.Key == VirtualKey.Right) { e.Handled = true; NavigateHistory(1); return; }
        if (IsTextInputFocused() || _activeTab != WorkshopBrowserTab.Explore) return;
        // '/' key focuses omni-search box
        if ((int)e.Key == 191 && !ctrl && !shift && !alt)
        {
            e.Handled = true; SearchInput.Focus(FocusState.Keyboard); SearchInput.SelectAll(); return;
        }
        // '[' / ']' paginate previous / next
        if ((int)e.Key == 219 && !ctrl && !alt) { e.Handled = true; GoToRelativePage(-1); return; }
        if ((int)e.Key == 221 && !ctrl && !alt) { e.Handled = true; GoToRelativePage(1); }
    }

    internal void RefreshExternalLibraryState()
    {
        if (IsClosingOrHidden) return;
        try
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (IsClosingOrHidden) return;
                try
                {
                    RefreshRealizedCardStates();
                    if (_activeDetailItem is { } active) BindDetail(active);
                    UpdateSelectionSummary();
                }
                catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
            });
        }
        catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
    }

    internal void ShowAndRefresh(WallpaperRatingFilter syncedRatingFilter)
    {
        if (_isClosed) return;
        if (!_isHidden)
        {
            WindowMaterialHelper.BringToFront(this);
            return;
        }

        _isHidden = false;
        MemoryTrimHelper.RegisterWindowOpened();
        ApplyThemeResources();

        if (syncedRatingFilter == WallpaperRatingFilter.Everyone)
        {
            _maskSensitive = true;
            _suppressUiEvents = true;
            try
            {
                PrivacyBlurToggle.IsChecked = true;
                _ratingFilter = WallpaperRatingFilter.Everyone;
                SyncRatingCheckboxes();
            }
            finally { _suppressUiEvents = false; }
            UpdateRatingSafetyPill();
        }
        else if (_ratingFilter != syncedRatingFilter && syncedRatingFilter != WallpaperRatingFilter.None)
        {
            _suppressUiEvents = true;
            try
            {
                _ratingFilter = syncedRatingFilter;
                SyncRatingCheckboxes();
            }
            finally { _suppressUiEvents = false; }
            UpdateRatingSafetyPill();
        }

        if (CardsRepeater.ItemsSource is null)
            CardsRepeater.ItemsSource = _visibleItems;
        if (QueueListHost.ItemsSource is null)
            QueueListHost.ItemsSource = _queueEntries;
        if (_queueEntries.Count > 0)
        {
            RenderQueueList();
            if (!WorkshopBrowserQueueLogic.ShouldClearEntriesOnHide(_queueEntries)
                && !_queuePollTimer.IsEnabled)
            {
                _queuePollTimer.Start();
            }
        }
        UpdateDiskSpaceSummary();
        UpdateSelectionSummary();
        if (!string.IsNullOrWhiteSpace(SearchInput.Text))
            OnSearchTextChangedForAliases(SearchInput.Text, resetMultiAlias: true);
        AppWindow.Show();
        WindowMaterialHelper.BringToFront(this);
        try
        {
            _isMaximized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };
            if (_isMaximized)
                MaximizedStateChanged?.Invoke(true);
        }
        catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
        PushAndExecuteInitialBrowse();
    }

    private void HideForReuse()
    {
        if (_isClosed || _isHidden) return;
        // Synchronously fence off all async callbacks & cancel active CTS BEFORE touching UI or AppWindow.Hide()
        // so late WinRT/XAML mutations never hit RO_E_CLOSED (0x80000013 / 0xC000027B).
        _isHidden = true;
        Interlocked.Increment(ref _hideEpoch);
        Interlocked.Increment(ref _requestEpoch);
        StopRateLimitCountdown();
        CancelDebouncedSearch();
        CancelActiveSearch();
        CancelOnlineAliasLookup();
        CancelDetailLoad();
        _authorResolver?.CancelPending();
        StopAllHoverGifs();

        SaveLastBrowseStateOnClose();
        CleanupAliasesForHide();
        CloseDetailDrawer();
        CloseOverlayDrawer();
        TryHideFlyout(QueueFlyout);
        TryHideFlyout(SettingsFlyout);
        TryHideFlyout(RatingSafetyFlyout);
        ReleaseDetailHeroResources();
        ClearCardsForHide();
        ClearQueueResourcesForHide();
        _rawPageItems.Clear();
        _selectedItems.Clear();
        _history.Clear();
        _cursorByPage.Clear();
        _detailTagButtons.Clear();
        _currentPageData = null;
        _textShadowHelper?.Clear();
        WindowMaterialHelper.SuspendForHide(this);
        _lastThemeSignature = null;
        _isMaximized = false;
        try { AppWindow.Hide(); }
        catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
        MemoryTrimHelper.RegisterWindowClosed(compactLoh: true);
        HiddenForReuse?.Invoke();
    }

    internal void ForceClose()
    {
        _allowRealClose = true;
        if (_isClosed) return;
        try { Close(); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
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
            _hasSavedApiKey = true; _cachedApiKey = raw; _apiKeyLoaded = true; _cursorByPage.Clear(); UpdateApiKeyStatusUi();
            _options.ShowToast?.Invoke(UiText.Get("已保存个人 API Key"), UiText.Get("密钥已通过 Windows DPAPI 本机加密存储。"));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { _options.ShowToast?.Invoke(UiText.Get("保存密钥失败"), FormatFriendlyError(ex)); }
    }

    private void ClearApiKeyButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            WorkshopApiKeyVault.ClearApiKey(LocalDataPaths.ProfileDirectory);
            _hasSavedApiKey = false; _cachedApiKey = null; _apiKeyLoaded = true; _cursorByPage.Clear(); ApiKeyPasswordBox.Password = ""; UpdateApiKeyStatusUi();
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
        Closed -= Window_Closed;
        MaximizedStateChanged = null;
        HiddenForReuse = null;
        _cachedApiKey = null;
        _apiKeyLoaded = false;
        SaveLastBrowseStateOnClose();
        StopRateLimitCountdown();
        DisposeDebouncedSearch();
        CancelActiveSearch();
        DisposeAliasesOnClose();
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
        _rawPageItems.Clear();
        _selectedItems.Clear();
        _history.Clear();
        _cursorByPage.Clear();
        _detailTagButtons.Clear();
        _currentPageData = null;
        _authorResolver?.Dispose();
        _authorResolver = null;

        Root.Loaded -= Root_Loaded;
        Root.SizeChanged -= Root_SizeChanged;
        Root.PreviewKeyDown -= Root_KeyDown;
        TitleBarTourHost.SizeChanged -= TitleBarTourHost_SizeChanged;
        ModeSwitchContainer.SizeChanged -= TitleBarTourHost_SizeChanged;
        QueuePopoverButton.SizeChanged -= TitleBarTourHost_SizeChanged;
        ThemeService.Active.ThemeChanged -= OnThemeChanged;

        // Mandatory per-HWND liquid-glass teardown (never affects MainWindow)
        AppWindow.Changed -= OnAppWindowChanged;
        AppWindow.Closing -= OnAppWindowClosing;
        WindowMaterialHelper.Detach(this, ref _backdrop);
        _windowCts.Dispose();
    }
}
