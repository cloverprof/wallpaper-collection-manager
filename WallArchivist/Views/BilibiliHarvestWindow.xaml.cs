using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Classification;
using WallArchivist.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.UI;
using WinRT.Interop;

namespace WallArchivist.Views;

internal sealed class BilibiliHarvestWindowOptions
{
    public required IWorkshopSearchGateway Gateway { get; init; }
    public required Func<ClassificationRules> GetRules { get; init; }
    public required Func<DecodedImageBuffer, CancellationToken, Task<string?>> CoverOcrAsync { get; init; }
    public required Func<string, CancellationToken, Task<byte[]?>> DownloadPreviewBytesAsync { get; init; }
    public required Func<ulong, bool> IsOwnedLocally { get; init; }
    public required Func<CancellationToken, Task> OnSubscribedRefreshAsync { get; init; }
    public required Action<string, string> ShowToast { get; init; }
}

/// <summary>
/// Dual-mode Bilibili Wallpaper Harvester window (Task 21 redesigned comparison UI):
///   - Compact ~180 DIP fixed chrome (36 DIP title + 40 DIP collapsible summary/progress + 40 DIP 8-tab bar + 48 DIP footer).
///   - Virtualized ItemsRepeater + StackLayout with per-row image lifecycle and aligned comparison columns.
///   - Built-in Official Web QR Scan (DPAPI-protected session) and AI JSON Bridge modes preserved intact.
/// </summary>
public sealed partial class BilibiliHarvestWindow : Window
{
    private enum HarvestMode
    {
        BuiltIn,
        AiBridge
    }

    private sealed record MaxScanPreset(int Count, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly BilibiliHarvestWindowOptions _options;
    private readonly BilibiliApiClient _apiClient;
    private readonly BilibiliHarvestCoordinator _coordinator;
    private readonly BilibiliHarvestCheckpointStore _checkpointStore;
    private readonly List<CheckBox> _folderCheckBoxes = [];
    private readonly ConcurrentDictionary<string, int> _activeCandidateIndex = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedFakeLinks = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedCompilations = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedSourceCandidates = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedSearchBars = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedHistoryIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _displayedRowKeys = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<BilibiliHarvestItem> _pendingScanItems = new();

    private const int CheckpointFlushItemInterval = 10;
    private const long CheckpointFlushTimeIntervalMs = 5000;

    private Border? _tabCleanupBarBorder;
    private FontIcon? _tabCleanupBarIcon;
    private TextBlock? _tabCleanupBarText;
    private Button? _tabMarkAllRemovalButton;
    private TextBlock? _tabMarkAllRemovalLabel;
    private Button? _tabKeepAllButton;
    private TextBlock? _tabKeepAllLabel;

    private BilibiliHarvestCheckpoint? _activeRestoredCheckpoint;
    private BilibiliCheckpointSources _lastSelectedSources = new(true, [], []);
    private BilibiliCheckpointFilterState _lastFilterState = new(null, null, 0, true);
    private bool _scanCompletedCleanly;
    private int _itemsSinceLastCheckpointFlush;
    private long _lastCheckpointFlushTickMs;
    private int _checkpointFlushInFlight;
    private long _checkpointWriteEpoch;

    private CheckBox? _watchLaterCheck;
    private BilibiliAccountInfo? _account;
    private IReadOnlyList<BilibiliFavoriteFolder> _folders = [];
    private HarvestMode _mode = HarvestMode.BuiltIn;
    private BilibiliTabKey _activeTab = BilibiliTabKey.HighConfidence;
    private BilibiliHarvestAnalysisSummary? _lastSummary;
    private int _cachedHistoryCount;
    private bool _sourcePanelExpanded = true;
    private bool _userSwitchedTab;
    private int _scanEpoch;
    private string _latestProgressMessage = "";

    private string? _activeQrKey;
    private int _qrRequestEpoch;
    private DispatcherTimer? _qrPollTimer;
    private CancellationTokenSource? _qrCts;
    private CancellationTokenSource? _scanCts;
    private readonly BilibiliCompilationPriorityQueue _compilationQueue = new();
    private CancellationTokenSource? _compilationQueueCts;
    private bool _isCompilationQueueRunning;
    private readonly CancellationTokenSource _windowCts = new();
    private InteractiveTourController? _tourController;
    private TourEntryChrome? _tourChrome;
    private readonly SolidColorBrush _transparentBrush = new(Colors.Transparent);
    private readonly SolidColorBrush _whiteBrush = new(Colors.White);
    private SystemBackdrop? _backdrop;
    private SecondaryThemeSignature? _lastThemeSignature;
    private bool _themeBindingsInitialized;
    private LinearGradientBrush? _glassRimBrush;

    // Theme-resolved owned brushes — mutated in-place on genuine theme or live-glass changes
    // so realized rows and XAML chrome never trigger brush detachment or allocation churn.
    private readonly SolidColorBrush _panelBrush = new(Color.FromArgb(105, 18, 24, 34));
    private readonly SolidColorBrush _panelSubtleBrush = new(Color.FromArgb(28, 255, 255, 255));
    private readonly SolidColorBrush _cardBrush = new(Color.FromArgb(81, 20, 27, 38));
    private readonly SolidColorBrush _cardHoverBrush = new(Color.FromArgb(105, 32, 43, 58));
    private readonly SolidColorBrush _selectedTintBrush = new(Color.FromArgb(0x14, 96, 165, 250));
    private readonly SolidColorBrush _specStripBrush = new(Color.FromArgb(100, 28, 39, 54));
    private readonly SolidColorBrush _coverFallbackBrush = new(Color.FromArgb(176, 22, 28, 36));
    private readonly SolidColorBrush _badgeOverlayBrush = new(Color.FromArgb(0xB3, 0x0A, 0x0F, 0x18));
    private readonly SolidColorBrush _badgeTextBrush = new(Color.FromArgb(0xFF, 0xF2, 0xF6, 0xFC));
    private readonly SolidColorBrush _textPrimaryBrush = new(Color.FromArgb(255, 245, 247, 251));
    private readonly SolidColorBrush _textSecondaryBrush = new(Color.FromArgb(238, 214, 223, 236));
    private readonly SolidColorBrush _borderHairlineBrush = new(Color.FromArgb(52, 255, 255, 255));
    private readonly SolidColorBrush _tabActiveBgBrush = new(Color.FromArgb(36, 255, 255, 255));
    private readonly SolidColorBrush _tabAccentLineBrush = new(Color.FromArgb(255, 96, 165, 250));
    private readonly SolidColorBrush _dotExactBrush = new(Color.FromArgb(255, 101, 215, 164));
    private readonly SolidColorBrush _dotPendingBrush = new(Color.FromArgb(255, 255, 198, 107));
    private readonly SolidColorBrush _dotConflictBrush = new(Color.FromArgb(255, 255, 137, 137));

    private BilibiliCoverSize _currentCoverSize = new(160, 90);
    private long _lastLiveProgressTickMs;
    private int _liveProgressQueued;
    private bool _isScanning;
    private bool _isExecuting;
    private bool _isDialogOpen;
    private bool _disposeDeferredUntilExecutionEnds;
    private bool _isClosed;
    private bool _suppressFilterEvents;

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);

    internal BilibiliHarvestWindow(BilibiliHarvestWindowOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _apiClient = new BilibiliApiClient(LocalDataPaths.ProfileDirectory);
        _checkpointStore = new BilibiliHarvestCheckpointStore(LocalDataPaths.ProfileDirectory);
        _coordinator = new BilibiliHarvestCoordinator(
            _apiClient,
            _options.Gateway,
            _options.GetRules(),
            _options.CoverOcrAsync,
            new BilibiliHarvestHistoryStore(LocalDataPaths.ProfileDirectory));

        _authors = new WorkshopAuthorResolver(options.Gateway, _windowCts.Token);
        InitializeComponent();
        ConfigureWindowChrome();
        InitializeInteractiveTour();
        InitializeRestoreBanner();
        InitializeTabCleanupBar();
        InitializeFilterPresets();
        InitializeCardsRepeater();
        CreateTabs();
        ApplyLocalizedText();
        ApplyThemeResources();
        RefreshHistoryCountCache();
        UpdateSourcePanelVisibility();
        UpdateSourceSummaryHeader();
        UpdateModeVisuals();
        UpdateTabCounts(_coordinator.BuildSummary(isDryRunOverride: true));
        RenderActiveTab();
        UpdateFooterSummary();

        UiFlyouts.Decorate(BatchActionsFlyout);
        UiFlyouts.Decorate(RestoreStatusFlyout);
        UiFlyouts.Decorate(TabOverflowFlyout);
        BatchActionsFlyout.Opening += OnBatchActionsFlyoutOpening;
        RestoreStatusFlyout.Opening += OnRestoreStatusFlyoutOpening;
        Root.PreviewKeyDown += Root_PreviewKeyDown;
        Root.Loaded += Root_Loaded;
        Root.SizeChanged += Root_SizeChanged;
        TitleBarTourHost.SizeChanged += TitleBarTourHost_SizeChanged;
        ThemeService.Active.ThemeChanged += OnThemeChanged;
        Closed += Window_Closed;

        _ = InitializeSessionOrQrAsync();
    }

    private void ConfigureWindowChrome()
    {
        Title = UiText.Get("B 站收藏导入");

        var owner = App.Current.MainWindow;
        var ownerHwnd = WindowNative.GetWindowHandle(owner);
        var hwnd = WindowNative.GetWindowHandle(this);

        // Complete presenter, icon, titlebar, owner HWND, and placement BEFORE attaching SystemBackdrop
        // (done once in ApplyThemeResources) so DWM creates the acrylic surface once with zero black frames.
        var presenter = OverlappedPresenter.Create();
        presenter.IsMinimizable = true;
        presenter.IsMaximizable = true;
        presenter.IsResizable = true;
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = true;

        try { AppWindow.SetIcon(App.AppIconPath); }
        catch (Exception ex) when (ex is IOException or ArgumentException or COMException) { }

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarArea);

        _ = SetWindowLongPtr(hwnd, -8, ownerHwnd);

        WindowMaterialHelper.PositionSecondaryWindow(
            this, owner,
            preferredWidthDip: 1280, preferredHeightDip: 780,
            minWidthDip: 920, minHeightDip: 620);

        _currentCoverSize = BilibiliCompareViewModel.ResolveCoverSize(1280);
    }

    private void InitializeInteractiveTour()
    {
        _tourController = new InteractiveTourController(
            Root,
            tourId: "bilibili-import",
            profileDirectory: LocalDataPaths.ProfileDirectory,
            options: new InteractiveTourOptions(CaptionTopClearance: 36.0));
        _tourChrome = TourChromeHelper.CreateEntry(
            tourId: "bilibili-import",
            profileDirectory: LocalDataPaths.ProfileDirectory,
            startTourAction: StartInteractiveTour,
            interactionDismissScope: Root,
            compact: false);
        _tourChrome.HintPill.SizeChanged += TitleBarTourHost_SizeChanged;
        TitleBarTourHost.Children.Add(_tourChrome.Root);
    }

    private void Root_Loaded(object sender, RoutedEventArgs e)
    {
        if (_isClosed) return;
        UpdateTitleBarPassthroughRects();
        _tourChrome?.ScheduleFirstVisitHintIfUnseen();
    }

    private void TitleBarTourHost_SizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateTitleBarPassthroughRects();

    private void UpdateTitleBarPassthroughRects()
    {
        if (_isClosed || !Root.IsLoaded || Root.XamlRoot is null)
            return;
        try
        {
            var nonClient = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            var interactive = new List<FrameworkElement>(6)
            {
                ToggleSourcePanelButton,
                RestoreStatusButton,
                LegacySupplementButton,
                CompactRescanButton,
                CancelScanButton
            };
            if (_tourChrome is not null)
                interactive.Add(_tourChrome.Root);
            var rects = TourChromeHelper.ComputePassthroughRects(
                Root,
                Root.XamlRoot.RasterizationScale,
                interactive.ToArray());
            nonClient.SetRegionRects(NonClientRegionKind.Passthrough, rects);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        {
            // Ignore transient window teardown or DPI transition errors
        }
    }

    private void Root_PreviewKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Z) return;
        bool ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (!ctrlDown) return;
        var (isTextInput, _) = InspectKeyOrigin(e.OriginalSource, Root);
        if (isTextInput) return;
        if (ExecuteUndo())
            e.Handled = true;
    }

    private void StartInteractiveTour()
    {
        if (_isClosed || _tourController is null) return;
        _tourChrome?.DismissHint(markSeen: true);

        var steps = new InteractiveTourStep[]
        {
            new(
                Id: "bili-source",
                Title: UiText.Get("选择扫描来源"),
                Body: UiText.Get("扫码后勾选稍后再看或收藏夹，扫描只读不删。"),
                ResolveTarget: () => ToggleSourcePanelButton),
            new(
                Id: "bili-scan",
                Title: UiText.Get("开始扫描匹配"),
                Body: UiText.Get("自动识别壁纸视频并前往工坊比对封面。"),
                ResolveTarget: ResolveScanTourTarget),
            new(
                Id: "bili-compare",
                Title: UiText.Get("分类核对结果"),
                Body: UiText.Get("点击封面放大比较，可固定一张工坊图作对照。按方向键切换焦点，按空格选择。"),
                ResolveTarget: () => TabBarBorder.Visibility == Visibility.Visible ? TabBarBorder : EmptyStatePanel),
            new(
                Id: "bili-execute",
                Title: UiText.Get("确认执行操作"),
                Body: UiText.Get("核对勾选后点击这里，订阅壁纸并移出对应视频。"),
                ResolveTarget: () => FooterCard.Visibility == Visibility.Visible ? ExecuteActionsButton : TopPanelCard)
        };

        _tourController.Start(steps);
    }

    private FrameworkElement ResolveScanTourTarget()
    {
        if (SourceDetailPanel.Visibility == Visibility.Visible)
        {
            if (BuiltInModePanel.Visibility == Visibility.Visible)
            {
                if (LoggedInSourcePanel.Visibility == Visibility.Visible && StartScanButton.Visibility == Visibility.Visible)
                    return StartScanButton;
                if (QrLoginCard.Visibility == Visibility.Visible)
                    return QrLoginCard;
            }
            if (AiBridgeModePanel.Visibility == Visibility.Visible && ImportAiClipboardButton.Visibility == Visibility.Visible)
                return ImportAiClipboardButton;
        }
        if (CompactRescanButton.Visibility == Visibility.Visible)
            return CompactRescanButton;
        return TopSummaryBar;
    }

    private int _rowLayoutSyncQueued;

    private void OnCardsScrollViewerSizeChanged(object sender, SizeChangedEventArgs e) =>
        ScheduleRowLayoutSync();

    private void ScheduleRowLayoutSync()
    {
        if (_isClosed) return;
        if (Interlocked.Exchange(ref _rowLayoutSyncQueued, 1) != 0)
            return;

        bool queued = DispatcherQueue.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref _rowLayoutSyncQueued, 0);
            if (_isClosed) return;
            double maxRow = BilibiliComparisonLayout.ResolveRowMaxWidth(Root.ActualWidth);
            if (CardsRepeater.MaxWidth != maxRow)
                CardsRepeater.MaxWidth = maxRow;
            UpdateRealizedCoverSizes(_currentCoverSize);
        });
        if (!queued)
            Interlocked.Exchange(ref _rowLayoutSyncQueued, 0);
    }

    private void Root_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isClosed) return;
        UpdateTabOverflowLayout();
        UpdateTitleBarPassthroughRects();
        ScheduleRowLayoutSync();
    }

    private void UpdateTitleBarCaptionColors() =>
        WindowMaterialHelper.ApplyTitleBarColors(this, _textPrimaryBrush.Color);

    private void InitializeFilterPresets()
    {
        _suppressFilterEvents = true;
        try
        {
            MaxScanCombo.ItemsSource = new[]
            {
                new MaxScanPreset(0, UiText.Get("不限")),
                new MaxScanPreset(100, "100"),
                new MaxScanPreset(300, "300"),
                new MaxScanPreset(500, "500"),
                new MaxScanPreset(1000, "1000")
            };
            MaxScanCombo.SelectedIndex = 0;
            MaxScanCombo.SelectionChanged += (_, _) =>
            {
                if (_suppressFilterEvents || _isClosed) return;
                if (MaxScanCombo.SelectedItem is MaxScanPreset preset)
                {
                    _suppressFilterEvents = true;
                    MaxScanCombo.Text = preset.Label;
                    _suppressFilterEvents = false;
                }
                CaptureCurrentFilterState();
                PersistRememberedScanOptions();
                PersistCheckpointNowIfIdle();
            };
            CoverOcrCheck.Click += (_, _) =>
            {
                if (_suppressFilterEvents || _isClosed) return;
                CaptureCurrentFilterState();
                PersistRememberedScanOptions();
                PersistCheckpointNowIfIdle();
            };
        }
        finally
        {
            _suppressFilterEvents = false;
        }
        ApplyRememberedScanOptionsToUi();
        CaptureCurrentFilterState();
    }

    private void ApplyLocalizedText()
    {
        WindowTitleText.Text = UiText.Get("B 站收藏导入");
        SourceDrawerTitleText.Text = UiText.Get("来源与扫描设置");
        AutomationProperties.SetName(CloseSourceDrawerButton, UiText.Get("收起来源与扫描设置"));

        BuiltInModeLabel.Text = UiText.Get("扫码导入");
        AiBridgeModeLabel.Text = UiText.Get("JSON 导入");

        MaxScanLabel.Text = UiText.Get("上限");
        CoverOcrCheck.Content = UiText.Get("识别封面文字");
        ToolTipService.SetToolTip(CoverOcrCheck, UiText.Get("标题无匹配时，识别封面中的工坊 ID 或文字。"));
        ToolTipService.SetToolTip(MaxScanCombo, UiText.Get("可选择预设或直接输入扫描数量，0 或留空为不限。"));

        QrLoginHeading.Text = UiText.Get("使用哔哩哔哩 App 扫码登录");
        QrStatusText.Text = UiText.Get("正在生成登录二维码…");
        QrPrivacyHint.Text = UiText.Get("登录凭证仅加密保存在本地。");
        RefreshQrLabel.Text = UiText.Get("刷新二维码");

        SourceSelectionHint.Text = UiText.Get("选择要扫描的来源，扫描不会修改收藏内容。");
        RefreshSourcesLabel.Text = UiText.Get("刷新列表");
        LogoutLabel.Text = UiText.Get("退出登录");
        StartScanLabel.Text = UiText.Get("开始扫描");
        CompactRescanLabel.Text = UiText.Get("重新扫描");

        AiStep1Title.Text = UiText.Get("1. 复制提示词");
        AiStep1Desc.Text = UiText.Get("供外部浏览器或 AI 读取简介与置顶评论并输出标准 JSON。");
        CopyAiPromptLabel.Text = UiText.Get("复制提示词");

        AiStep2Title.Text = UiText.Get("2. 导出待分析清单");
        AiStep2Desc.Text = UiText.Get("将待确认或未匹配视频导出为 JSON 文件。");
        ExportPendingJsonLabel.Text = UiText.Get("导出 JSON");

        AiStep3Title.Text = UiText.Get("3. 导入分析结果");
        AiStep3Desc.Text = UiText.Get("导入 JSON 后执行相同的封面比对与筛选。");
        ImportAiClipboardLabel.Text = UiText.Get("从剪贴板导入");
        ToolTipService.SetToolTip(ImportAiFileButton, UiText.Get("从 JSON 文件导入…"));

        CancelScanLabel.Text = UiText.Get("取消");
        BatchActionsLabel.Text = UiText.Get("批量选择");
        ExportReportLabel.Text = UiText.Get("导出报告");
        ExecuteActionsLabel.Text = UiText.Get("确认执行");

        UpdateTabLabels();
        if (_tabMarkAllRemovalLabel is not null)
            _tabMarkAllRemovalLabel.Text = UiText.Get("全部标为移出");
        if (_tabKeepAllLabel is not null)
            _tabKeepAllLabel.Text = UiText.Get("全部保留");
        if (_tabMarkAllRemovalButton is not null && _tabMarkAllRemovalLabel is not null)
            AutomationProperties.SetName(_tabMarkAllRemovalButton, _tabMarkAllRemovalLabel.Text);
        if (_tabKeepAllButton is not null && _tabKeepAllLabel is not null)
            AutomationProperties.SetName(_tabKeepAllButton, _tabKeepAllLabel.Text);
        UpdateTabCleanupBar();

        AutomationProperties.SetName(BuiltInModeButton, BuiltInModeLabel.Text);
        AutomationProperties.SetName(AiBridgeModeButton, AiBridgeModeLabel.Text);
        AutomationProperties.SetName(ImportAiFileButton, UiText.Get("从文件导入 JSON"));
        AutomationProperties.SetName(ToggleSourcePanelButton, UiText.Get("展开或收起来源设置"));
        AutomationProperties.SetName(BatchActionsButton, BatchActionsLabel.Text);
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

        WindowMaterialHelper.SetBrushColor(_panelBrush, palette.Panel);
        WindowMaterialHelper.SetBrushColor(_panelSubtleBrush, palette.PanelSubtle);
        WindowMaterialHelper.SetBrushColor(_cardBrush, palette.Card);
        WindowMaterialHelper.SetBrushColor(_cardHoverBrush, palette.CardHover);
        WindowMaterialHelper.SetBrushColor(_selectedTintBrush,
            Color.FromArgb(0x14, signature.PrimaryColor.R, signature.PrimaryColor.G, signature.PrimaryColor.B));
        WindowMaterialHelper.SetBrushColor(_specStripBrush, palette.SpecStrip);
        WindowMaterialHelper.SetBrushColor(_coverFallbackBrush, palette.CoverFallback);
        WindowMaterialHelper.SetBrushColor(_badgeOverlayBrush, Color.FromArgb(0xB3, 0x0A, 0x0F, 0x18));
        WindowMaterialHelper.SetBrushColor(_textPrimaryBrush, palette.TextPrimary);
        WindowMaterialHelper.SetBrushColor(_textSecondaryBrush, palette.TextSecondary);
        WindowMaterialHelper.SetBrushColor(_borderHairlineBrush, palette.BorderHairline);
        WindowMaterialHelper.SetBrushColor(_tabActiveBgBrush, palette.TabActiveBackground);

        var chromeBorder = WindowMaterialHelper.UpdateGlassRimBrush(
            ref _glassRimBrush, palette.IsTranslucent, light, _borderHairlineBrush);
        TopPanelCard.BorderBrush = chromeBorder;
        FooterCard.BorderBrush = chromeBorder;

        WindowMaterialHelper.SetBrushColor(_tabAccentLineBrush, signature.PrimaryColor);
        WindowMaterialHelper.SetBrushColor(_dotExactBrush, light ? Color.FromArgb(255, 9, 105, 61) : Color.FromArgb(255, 101, 215, 164));
        WindowMaterialHelper.SetBrushColor(_dotPendingBrush, light ? Color.FromArgb(255, 139, 72, 0) : Color.FromArgb(255, 255, 198, 107));
        WindowMaterialHelper.SetBrushColor(_dotConflictBrush, light ? Color.FromArgb(255, 170, 31, 31) : Color.FromArgb(255, 255, 137, 137));

        if (!_themeBindingsInitialized)
        {
            _themeBindingsInitialized = true;
            WindowTitleText.Foreground = _textPrimaryBrush;
            SourceDrawerTitleText.Foreground = _textPrimaryBrush;
            TopPanelCard.Background = _panelBrush;
            RestoreStatusText.Foreground = _textSecondaryBrush;
            LegacySupplementButton.Background = _selectedTintBrush;
            LegacySupplementButton.BorderBrush = _tabAccentLineBrush;
            LegacySupplementLabel.Foreground = _tabAccentLineBrush;
            SourceDetailPanel.BorderBrush = _borderHairlineBrush;
            ModeSwitchContainer.Background = _panelSubtleBrush;
            ModeSwitchContainer.BorderBrush = _borderHairlineBrush;
            QrLoginCard.Background = _panelSubtleBrush;
            QrLoginCard.BorderBrush = _borderHairlineBrush;
            AiStep1Card.Background = _panelSubtleBrush;
            AiStep1Card.BorderBrush = _borderHairlineBrush;
            AiStep2Card.Background = _panelSubtleBrush;
            AiStep2Card.BorderBrush = _borderHairlineBrush;
            AiStep3Card.Background = _panelSubtleBrush;
            AiStep3Card.BorderBrush = _borderHairlineBrush;
            TabBarBorder.BorderBrush = _borderHairlineBrush;
            FooterCard.Background = _panelBrush;

            SourceSummaryText.Foreground = _textPrimaryBrush;
            ToggleSourceChevron.Foreground = _textSecondaryBrush;
            ProgressStatusText.Foreground = _textSecondaryBrush;
            MaxScanLabel.Foreground = _textSecondaryBrush;
            QrLoginHeading.Foreground = _textPrimaryBrush;
            QrPrivacyHint.Foreground = _textSecondaryBrush;
            AccountNicknameText.Foreground = _textPrimaryBrush;
            AccountUidText.Foreground = _textSecondaryBrush;
            SourceSelectionHint.Foreground = _textSecondaryBrush;
            AiStep1Title.Foreground = _textPrimaryBrush;
            AiStep1Desc.Foreground = _textSecondaryBrush;
            AiStep2Title.Foreground = _textPrimaryBrush;
            AiStep2Desc.Foreground = _textSecondaryBrush;
            AiStep3Title.Foreground = _textPrimaryBrush;
            AiStep3Desc.Foreground = _textSecondaryBrush;
            EmptyStateTitle.Foreground = _textPrimaryBrush;
            EmptyStateSubtitle.Foreground = _textSecondaryBrush;
            FooterSummaryText.Foreground = _textPrimaryBrush;
            SourceStatusDot.Fill = _account is { IsLoggedIn: true } ? _dotExactBrush : _dotPendingBrush;
            if (_tabCleanupBarBorder is not null)
            {
                _tabCleanupBarBorder.Background = _panelSubtleBrush;
                _tabCleanupBarBorder.BorderBrush = _borderHairlineBrush;
            }
            if (_tabCleanupBarIcon is not null)
                _tabCleanupBarIcon.Foreground = _textSecondaryBrush;
            if (_tabCleanupBarText is not null)
                _tabCleanupBarText.Foreground = _textSecondaryBrush;
            if (_tabKeepAllButton is not null)
            {
                _tabKeepAllButton.Background = _transparentBrush;
                _tabKeepAllButton.BorderBrush = _borderHairlineBrush;
                _tabKeepAllButton.Foreground = _textPrimaryBrush;
            }
        }

        UpdateTitleBarCaptionColors();
        _tourChrome?.UpdateTheme(_textPrimaryBrush.Color, _tabAccentLineBrush);
        ApplyBilibiliPresetBarTheme();
        UpdateModeVisuals();
        UpdateTabVisuals();
        if (_activeRestoredCheckpoint is not null)
            UpdateRestoreBannerVisuals(_activeRestoredCheckpoint);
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

    private void ToggleSourcePanelButton_Click(object sender, RoutedEventArgs e)
    {
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _sourcePanelExpanded = !_sourcePanelExpanded;
        UpdateSourcePanelVisibility();
    }

    private void UpdateSourcePanelVisibility()
    {
        TopPanelCard.Visibility = _sourcePanelExpanded ? Visibility.Visible : Visibility.Collapsed;
        ToggleSourceChevron.Glyph = _sourcePanelExpanded ? "\uE70E" : "\uE70D";

        bool hasPartialResume = _activeRestoredCheckpoint is { IsComplete: false } cp && GetRemainingQueueCount(cp) > 0;
        bool showHeaderAction = !_sourcePanelExpanded && !_isScanning && !_isExecuting
            && (_account is { IsLoggedIn: true } || _mode == HarvestMode.AiBridge || hasPartialResume);

        CompactRescanButton.Visibility = showHeaderAction ? Visibility.Visible : Visibility.Collapsed;
        if (showHeaderAction)
        {
            if (hasPartialResume)
            {
                CompactRescanLabel.Text = UiText.Get("继续扫描");
                CompactRescanButton.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
            }
            else if (_mode == HarvestMode.AiBridge)
            {
                CompactRescanLabel.Text = UiText.Get("继续导入");
                CompactRescanButton.Style = (Style)Application.Current.Resources["DefaultButtonStyle"];
            }
            else
            {
                CompactRescanLabel.Text = UiText.Get("重新扫描");
                CompactRescanButton.Style = (Style)Application.Current.Resources["DefaultButtonStyle"];
            }
        }
        UpdateTitleBarPassthroughRects();
    }

    private void UpdateSourceSummaryHeader()
    {
        bool includeWatchLater = _watchLaterCheck?.IsChecked ?? true;
        var selectedFolderObjs = _folderCheckBoxes
            .Where(cb => cb.IsChecked == true && cb.Tag is BilibiliFavoriteFolder)
            .Select(cb => (BilibiliFavoriteFolder)cb.Tag)
            .ToArray();
        var selectedFolders = selectedFolderObjs.Select(f => f.Title).ToArray();

        _lastSelectedSources = new BilibiliCheckpointSources(
            includeWatchLater,
            selectedFolderObjs.Select(f => f.MediaId).ToArray(),
            selectedFolders);

        string summary;
        string tooltip;
        if (_mode == HarvestMode.AiBridge)
        {
            summary = UiText.Get("JSON 导入");
            tooltip = UiText.Get("从外部 AI 或浏览器导出的 JSON 结果");
        }
        else if (_account is not { IsLoggedIn: true })
        {
            summary = UiText.Get("未登录 B 站");
            tooltip = UiText.Get("扫码登录后选择稍后再看或收藏夹");
        }
        else
        {
            var raw = BilibiliCompareViewModel.FormatSourceSummary(includeWatchLater, selectedFolders);
            summary = raw.Summary;
            tooltip = raw.FullTooltip;
            int total = _coordinator.CurrentScanTotal;
            if (total > 0)
                summary = $"{summary} · {UiText.Format($"{total} 条")}";
        }

        SourceSummaryText.Text = summary;
        ToolTipService.SetToolTip(ToggleSourcePanelButton, string.IsNullOrWhiteSpace(tooltip) ? null : tooltip);
        SourceStatusDot.Fill = _account is { IsLoggedIn: true } || _mode == HarvestMode.AiBridge
            ? _dotExactBrush
            : _dotPendingBrush;
    }

    private void SetScanControlsEnabled(bool enabled)
    {
        BuiltInModeButton.IsEnabled = enabled;
        AiBridgeModeButton.IsEnabled = enabled;
        MaxScanCombo.IsEnabled = enabled;
        CoverOcrCheck.IsEnabled = enabled;
        RefreshSourcesButton.IsEnabled = enabled;
        LogoutButton.IsEnabled = enabled;
        StartScanButton.IsEnabled = enabled;
        ImportAiClipboardButton.IsEnabled = enabled;
        ImportAiFileButton.IsEnabled = enabled;
        CompactRescanButton.IsEnabled = enabled;
        LegacySupplementButton.IsEnabled = enabled;
        if (_watchLaterCheck is not null) _watchLaterCheck.IsEnabled = enabled;
        foreach (var cb in _folderCheckBoxes)
            cb.IsEnabled = enabled;
        UpdateTabCleanupBar();
    }

    private void UpdateModeVisuals()
    {
        bool builtIn = _mode == HarvestMode.BuiltIn;
        BuiltInModeButton.IsChecked = builtIn;
        AiBridgeModeButton.IsChecked = !builtIn;

        var primary = _tabAccentLineBrush;
        var sel = _tabActiveBgBrush;
        var text = _textPrimaryBrush;

        BuiltInModeButton.Background = builtIn ? sel : _transparentBrush;
        BuiltInModeButton.Foreground = builtIn ? primary : text;
        AiBridgeModeButton.Background = !builtIn ? sel : _transparentBrush;
        AiBridgeModeButton.Foreground = !builtIn ? primary : text;

        BuiltInModePanel.Visibility = builtIn ? Visibility.Visible : Visibility.Collapsed;
        AiBridgeModePanel.Visibility = !builtIn ? Visibility.Visible : Visibility.Collapsed;
        UpdateSourceSummaryHeader();
    }

    private void BuiltInModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isScanning || _isExecuting) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _mode = HarvestMode.BuiltIn;
        UpdateModeVisuals();
        if (_account is not { IsLoggedIn: true } && _activeQrKey is null)
            _ = RefreshQrCodeAsync();
    }

    private void AiBridgeModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isScanning || _isExecuting) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _mode = HarvestMode.AiBridge;
        StopQrPolling();
        UpdateModeVisuals();
    }

    private int ResolveMaxScanCount()
    {
        string raw = MaxScanCombo.Text?.Trim() ?? "";
        if (TryParseMaxScanText(raw, out int parsed))
            return parsed;
        if (MaxScanCombo.SelectedItem is MaxScanPreset preset)
            return preset.Count;
        return 0;
    }

    private static bool TryParseMaxScanText(string raw, out int count)
    {
        count = 0;
        if (string.IsNullOrWhiteSpace(raw)
            || string.Equals(raw, "不限", StringComparison.OrdinalIgnoreCase)
            || string.Equals(raw, "Unlimited", StringComparison.OrdinalIgnoreCase))
        {
            count = 0;
            return true;
        }
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int val) && val >= 0)
        {
            count = val;
            return true;
        }
        return false;
    }

    private BilibiliHarvestOptions BuildHarvestOptions(bool isDryRun = true)
    {
        int maxScan = ResolveMaxScanCount();
        return new BilibiliHarvestOptions(
            IsDryRun: isDryRun,
            FetchDetailsAndPinnedComments: true,
            EnableCoverOcrFallback: CoverOcrCheck.IsChecked == true,
            MaxCandidatesPerVideo: BilibiliHarvestCoordinator.MaxRetainedCandidatesPerVideo,
            MaxVideosToScan: maxScan,
            Sort: WorkshopSearchSort.Relevance,
            RatingFilter: WallpaperRatingFilter.All,
            CandidateFilter: WorkshopCandidateFilter.Default);
    }


    private void MaxScanCombo_TextSubmitted(ComboBox sender, ComboBoxTextSubmittedEventArgs args)
    {
        if (_isClosed) return;
        if (!TryParseMaxScanText(args.Text?.Trim() ?? "", out int count))
        {
            args.Handled = true;
            return;
        }
        _suppressFilterEvents = true;
        sender.SelectedIndex = -1;
        sender.Text = count <= 0 ? UiText.Get("不限") : count.ToString(CultureInfo.InvariantCulture);
        _suppressFilterEvents = false;
        args.Handled = true;
        CaptureCurrentFilterState();
        PersistRememberedScanOptions();
        PersistCheckpointNowIfIdle();
    }

    private async Task InitializeSessionOrQrAsync()
    {
        // Auto-restore AI JSON checkpoint immediately on open (AccountMid == 0)
        var initialCheckpoint = _checkpointStore.Load();
        if (!_isClosed && initialCheckpoint is { Mode: BilibiliCheckpointMode.AiBridge } aiCp
            && (aiCp.AnalyzedItems.Length > 0 || aiCp.PendingVideoQueue.Length > 0))
        {
            _mode = HarvestMode.AiBridge;
            StopQrPolling();
            UpdateModeVisuals();
            ApplyRestoredCheckpointToUi(aiCp);
        }

        if (_apiClient.HasSavedSession)
        {
            SetQrStatus(UiText.Get("正在验证已保存的 B 站登录态…"));
            try
            {
                var info = await _apiClient.GetAccountInfoAsync(_windowCts.Token);
                if (_isClosed) return;
                if (info.IsLoggedIn)
                {
                    await OnLoginSucceededAsync(info);
                    return;
                }
            }
            catch (OperationCanceledException) when (_windowCts.IsCancellationRequested || _isClosed) { return; }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException or ObjectDisposedException or JsonException)
            {
                System.Diagnostics.Debug.WriteLine($"Bilibili saved session validation skipped: {ex.GetType().Name}");
            }
        }

        if (!_isClosed && _mode == HarvestMode.BuiltIn)
            await RefreshQrCodeAsync();
    }

    private async void RefreshQrButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            await RefreshQrCodeAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed)
                SetQrStatus(UiText.Format($"获取二维码失败：{ex.Message}"));
        }
    }

    private async Task RefreshQrCodeAsync()
    {
        if (_isClosed) return;
        StopQrPolling();

        int qrEpoch = Interlocked.Increment(ref _qrRequestEpoch);
        _qrCts = new CancellationTokenSource();
        var ct = _qrCts.Token;

        QrLoadingRing.IsActive = true;
        QrLoadingRing.Visibility = Visibility.Visible;
        RefreshQrButton.IsEnabled = false;
        SetQrStatus(UiText.Get("正在生成官方登录二维码…"));

        try
        {
            var result = await _apiClient.GenerateQrCodeAsync(ct);
            if (_isClosed || ct.IsCancellationRequested || qrEpoch != _qrRequestEpoch) return;

            RenderQrBitmap(result.QrMatrix);
            SetQrStatus(UiText.Get("等待扫码"));
            StartQrPolling(result.QrcodeKey);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _isClosed || qrEpoch != _qrRequestEpoch) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed && qrEpoch == _qrRequestEpoch)
                SetQrStatus(UiText.Format($"获取二维码失败：{ex.Message}"));
        }
        finally
        {
            if (!_isClosed && qrEpoch == _qrRequestEpoch)
            {
                QrLoadingRing.IsActive = false;
                QrLoadingRing.Visibility = Visibility.Collapsed;
                RefreshQrButton.IsEnabled = true;
            }
        }
    }

    private void RenderQrBitmap(QrCodeMatrix matrix)
    {
        byte[] pixels = matrix.RenderBgraPixels(modulePixelSize: 6, quietZoneModules: 3, out int width, out int height);
        var wb = new WriteableBitmap(width, height);
        using (var stream = wb.PixelBuffer.AsStream())
        {
            stream.Write(pixels, 0, pixels.Length);
        }
        wb.Invalidate();
        QrCodeImage.Source = wb;
    }

    private void StartQrPolling(string qrcodeKey)
    {
        StopQrPolling();
        if (_isClosed || string.IsNullOrWhiteSpace(qrcodeKey)) return;
        _activeQrKey = qrcodeKey;
        _qrCts = new CancellationTokenSource();
        _qrPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1800) };
        _qrPollTimer.Tick += OnQrPollTick;
        _qrPollTimer.Start();
    }

    private void StopQrPolling()
    {
        if (_qrPollTimer is not null)
        {
            _qrPollTimer.Stop();
            _qrPollTimer.Tick -= OnQrPollTick;
            _qrPollTimer = null;
        }
        _activeQrKey = null;
        if (_qrCts is not null)
        {
            try { _qrCts.Cancel(); } catch (ObjectDisposedException) { }
            _qrCts.Dispose();
            _qrCts = null;
        }
    }

    private async void OnQrPollTick(object? sender, object e)
    {
        if (_isClosed || string.IsNullOrWhiteSpace(_activeQrKey))
        {
            StopQrPolling();
            return;
        }

        string key = _activeQrKey;
        if (_qrPollTimer is not null) _qrPollTimer.Stop();

        var pollCt = _qrCts?.Token ?? CancellationToken.None;
        try
        {
            var poll = await _apiClient.PollQrCodeAsync(key, pollCt);
            if (_isClosed || _activeQrKey != key) return;

            switch (poll.State)
            {
                case BilibiliQrPollState.Waiting:
                    SetQrStatus(UiText.Get("等待扫码"));
                    _qrPollTimer?.Start();
                    break;
                case BilibiliQrPollState.Scanned:
                    SetQrStatus(UiText.Get("已扫码，请在手机端确认登录…"));
                    _qrPollTimer?.Start();
                    break;
                case BilibiliQrPollState.Expired:
                    StopQrPolling();
                    SetQrStatus(UiText.Get("二维码已过期，请点击「刷新二维码」重试。"));
                    break;
                case BilibiliQrPollState.Success:
                    StopQrPolling();
                    Interlocked.Increment(ref _qrRequestEpoch);
                    QrCodeImage.Source = null;
                    UiSoundService.Shared.Play(UiSoundCue.Confirm);
                    SetQrStatus(UiText.Get("正在验证已保存的 B 站登录态…"));
                    try
                    {
                        var info = await _apiClient.GetAccountInfoAsync(_windowCts.Token);
                        if (_isClosed) return;
                        if (info.IsLoggedIn)
                        {
                            await OnLoginSucceededAsync(info);
                        }
                        else
                        {
                            SetQrStatus(UiText.Get("登录态验证失败，请点击「刷新二维码」重试。"));
                            RefreshQrButton.IsEnabled = true;
                        }
                    }
                    catch (OperationCanceledException) when (_windowCts.IsCancellationRequested || _isClosed) { }
                    catch (Exception navEx) when (navEx is not OutOfMemoryException)
                    {
                        if (!_isClosed)
                        {
                            SetQrStatus(UiText.Format($"登录验证失败：{navEx.Message}"));
                            RefreshQrButton.IsEnabled = true;
                        }
                    }
                    break;
                default:
                    StopQrPolling();
                    SetQrStatus(UiText.Format($"登录状态异常：{poll.Message}"));
                    break;
            }
        }
        catch (OperationCanceledException) when (pollCt.IsCancellationRequested || _windowCts.IsCancellationRequested || _isClosed) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed && _activeQrKey == key)
            {
                SetQrStatus(UiText.Format($"轮询状态失败：{ex.Message}"));
                _qrPollTimer?.Start();
            }
        }
    }

    private void SetQrStatus(string text)
    {
        if (!_isClosed) QrStatusText.Text = text;
    }

    private async Task OnLoginSucceededAsync(BilibiliAccountInfo info)
    {
        StopQrPolling();
        Interlocked.Increment(ref _qrRequestEpoch);
        _account = info;
        QrLoginCard.Visibility = Visibility.Collapsed;
        LoggedInSourcePanel.Visibility = Visibility.Visible;
        AccountNicknameText.Text = string.IsNullOrWhiteSpace(info.Nickname) ? "Bilibili" : info.Nickname;
        AccountUidText.Text = $"UID {info.Mid}";
        UpdateSourceSummaryHeader();
        UpdateSourcePanelVisibility();

        _ = LoadAccountAvatarAsync(info.AvatarUrl);
        await LoadSourcesAsync();
        if (!_isClosed && _coordinator.Items.Count == 0 && _mode == HarvestMode.BuiltIn)
            TryRestoreBuiltInCheckpoint(info.Mid);
    }

    private async Task LoadAccountAvatarAsync(string avatarUrl)
    {
        if (_isClosed || string.IsNullOrWhiteSpace(avatarUrl)) return;
        try
        {
            byte[]? bytes = await _apiClient.DownloadCoverBytesAsync(avatarUrl, _windowCts.Token);
            if (_isClosed || bytes is not { Length: > 0 }) return;
            using var ras = await ThemeArtwork.ToNativeMemoryStreamAsync(bytes);
            if (_isClosed) return;
            var bmp = new BitmapImage
            {
                DecodePixelWidth = 64,
                DecodePixelType = DecodePixelType.Physical
            };
            await bmp.SetSourceAsync(ras);
            if (!_isClosed) AccountAvatarImage.Source = bmp;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Avatar load skipped: {ex.GetType().Name}");
        }
    }

    private async void RefreshSourcesButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            await LoadSourcesAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed)
                SourceSelectionHint.Text = UiText.Format($"读取收藏夹失败：{ex.Message}");
        }
    }

    private async Task LoadSourcesAsync()
    {
        if (_isClosed || _account is not { IsLoggedIn: true }) return;
        RefreshSourcesButton.IsEnabled = false;
        SourceSelectionHint.Text = UiText.Get("正在读取稍后再看与收藏夹列表…");

        try
        {
            _folders = await _apiClient.GetFavoriteFoldersAsync(_account.Mid, _windowCts.Token);
            if (_isClosed) return;
            BuildSourceChecklist();
            UpdateSourceSummaryHeader();
            SourceSelectionHint.Text = UiText.Get("选择要扫描的来源，扫描不会修改收藏内容。");
        }
        catch (OperationCanceledException) when (_windowCts.IsCancellationRequested || _isClosed) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed)
            {
                if (_watchLaterCheck is null)
                {
                    _folders = [];
                    BuildSourceChecklist();
                }
                UpdateSourceSummaryHeader();
                SourceSelectionHint.Text = UiText.Format($"读取收藏夹失败：{ex.Message}");
            }
        }
        finally
        {
            if (!_isClosed && !_isScanning) RefreshSourcesButton.IsEnabled = true;
        }
    }

    private void BuildSourceChecklist()
    {
        SourceChecklistHost.Children.Clear();
        _folderCheckBoxes.Clear();

        bool hasRememberedSources = TryApplyRememberedSourcesToChecklist(out bool rememberedWatchLater, out var rememberedFolderIds);
        var wrap = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        _watchLaterCheck = new CheckBox
        {
            Content = UiText.Get("稍后再看"),
            IsChecked = hasRememberedSources ? rememberedWatchLater : true,
            MinWidth = 0,
            FontSize = 12.5
        };
        _watchLaterCheck.Click += (_, _) =>
        {
            UpdateSourceSummaryHeader();
            PersistRememberedScanOptions();
        };
        wrap.Children.Add(_watchLaterCheck);
        SourceChecklistHost.Children.Add(wrap);

        StackPanel? currentRow = null;
        int col = 0;
        foreach (var folder in _folders)
        {
            if (currentRow is null || col >= 4)
            {
                currentRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
                SourceChecklistHost.Children.Add(currentRow);
                col = 0;
            }

            bool looksWallpaper = folder.Title.Contains("壁纸", StringComparison.OrdinalIgnoreCase)
                || folder.Title.Contains("Wallpaper", StringComparison.OrdinalIgnoreCase)
                || folder.Title.Contains("小红车", StringComparison.OrdinalIgnoreCase);

            var cb = new CheckBox
            {
                Content = $"{folder.Title} ({folder.MediaCount})",
                IsChecked = hasRememberedSources ? rememberedFolderIds.Contains(folder.MediaId) : looksWallpaper,
                MinWidth = 0,
                FontSize = 12,
                Tag = folder
            };
            cb.Click += (_, _) =>
            {
                UpdateSourceSummaryHeader();
                PersistRememberedScanOptions();
            };
            _folderCheckBoxes.Add(cb);
            currentRow.Children.Add(cb);
            col++;
        }
    }

    private void LogoutButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isScanning || _isExecuting) return;
        UiSoundService.Shared.Play(UiSoundCue.SoftBack);
        CancelScan();

        // Clear any BuiltIn checkpoint belonging to the signed-out account
        var existingCp = _checkpointStore.Load();
        if (existingCp is { Mode: BilibiliCheckpointMode.BuiltIn })
        {
            Interlocked.Increment(ref _checkpointWriteEpoch);
            _checkpointStore.Delete();
        }

        _activeRestoredCheckpoint = null;
        _scanCompletedCleanly = false;
        HideRestoreBanner();
        _coordinator.Clear();
        ResetCandidateState();
        _activeCandidateIndex.Clear();
        ClearDisplayedRows();
        var emptySummary = _coordinator.BuildSummary(isDryRunOverride: true);
        _lastSummary = emptySummary;
        UpdateTabCounts(emptySummary);
        RenderActiveTab();
        UpdateFooterSummary(emptySummary);
        ProgressStatusText.Text = "";

        _apiClient.Logout();
        _account = null;
        _folders = [];
        AccountAvatarImage.Source = null;
        LoggedInSourcePanel.Visibility = Visibility.Collapsed;
        QrLoginCard.Visibility = Visibility.Visible;
        _sourcePanelExpanded = true;
        UpdateSourcePanelVisibility();
        UpdateSourceSummaryHeader();
        _ = RefreshQrCodeAsync();
    }

    private void CompactRescanButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeRestoredCheckpoint is { IsComplete: false } cp && GetRemainingQueueCount(cp) > 0)
        {
            _ = ResumeFromCheckpointAsync(cp);
            return;
        }
        if (_mode == HarvestMode.AiBridge)
        {
            _sourcePanelExpanded = true;
            UpdateSourcePanelVisibility();
            return;
        }
        StartScanButton_Click(sender, e);
    }

    private async void StartScanButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isScanning || _isExecuting || _account is not { IsLoggedIn: true }) return;
        bool includeWatchLater = _watchLaterCheck?.IsChecked == true;
        var selectedFolders = _folderCheckBoxes
            .Where(cb => cb.IsChecked == true && cb.Tag is BilibiliFavoriteFolder)
            .Select(cb => (BilibiliFavoriteFolder)cb.Tag)
            .ToArray();

        if (!includeWatchLater && selectedFolders.Length == 0)
        {
            _options.ShowToast(UiText.Get("请选择扫描来源"), UiText.Get("至少勾选「稍后再看」或一个收藏夹。"));
            return;
        }

        UiSoundService.Shared.Play(UiSoundCue.Tap);
        CaptureCurrentFilterState();
        _lastSelectedSources = new BilibiliCheckpointSources(
            includeWatchLater,
            selectedFolders.Select(f => f.MediaId).ToArray(),
            selectedFolders.Select(f => f.Title).ToArray());

        int epoch = BeginScanUi(preserveExisting: false);
        var progress = new Progress<string>(msg =>
        {
            if (!_isClosed && epoch == _scanEpoch)
            {
                _latestProgressMessage = msg;
                ProgressStatusText.Text = msg;
            }
        });

        var scanToken = _scanCts!.Token;
        bool shouldStartCompQueue = false;
        try
        {
            var summary = await _coordinator.ScanSelectedSourcesAsync(
                includeWatchLater,
                selectedFolders,
                BuildHarvestOptions(isDryRun: true),
                progress,
                onItemUpdated: item => EnqueueScannedItem(item, epoch),
                scanToken,
                onQueueFetched: _ => ScheduleBackgroundCheckpointFlush(isComplete: false));

            if (_isClosed || epoch != _scanEpoch) return;
            FlushPendingScanItems();
            _scanCompletedCleanly = true;
            shouldStartCompQueue = true;
            _lastSummary = summary;
            if (!_userSwitchedTab)
                _activeTab = PickBestInitialTab(summary);
            UiSoundService.Shared.Play(UiSoundCue.Confirm);
            UpdateTabVisuals();
            UpdateTabCounts(summary);
            RenderActiveTab(rebindRealized: true);
            UpdateFooterSummary(summary);
            ProgressStatusText.Text = UiText.Format($"扫描完成 · 共 {summary.TotalScanned} 条");
            PersistCheckpointSync(isComplete: true);
        }
        catch (OperationCanceledException) when (scanToken.IsCancellationRequested || _isClosed)
        {
            if (!_isClosed && epoch == _scanEpoch)
            {
                FlushPendingScanItems();
                _scanCompletedCleanly = false;
                var summary = _coordinator.BuildSummary(isDryRunOverride: true);
                _lastSummary = summary;
                UpdateTabCounts(summary);
                RenderActiveTab();
                UpdateFooterSummary(summary);
                ProgressStatusText.Text = UiText.Format($"已取消扫描 · 已分析 {summary.TotalScanned} 条");
                var savedCp = PersistCheckpointSync(isComplete: false);
                if (savedCp is not null && GetRemainingQueueCount(savedCp) > 0)
                    ShowRestoreBanner(savedCp);
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed && epoch == _scanEpoch)
            {
                FlushPendingScanItems();
                _scanCompletedCleanly = false;
                var summary = _coordinator.BuildSummary(isDryRunOverride: true);
                _lastSummary = summary;
                UpdateTabCounts(summary);
                UpdateFooterSummary(summary);
                PersistCheckpointSync(isComplete: false);
                _options.ShowToast(UiText.Get("扫描出错"), ex.Message);
            }
        }
        finally
        {
            if (epoch == _scanEpoch)
            {
                EndScanUi();
                if (shouldStartCompQueue && !_isClosed)
                    StartBackgroundCompilationQueue();
            }
        }
    }

    private int BeginScanUi(bool preserveExisting = false)
    {
        ResetCandidateState();
        CancelScan();
        _scanCts = new CancellationTokenSource();
        int epoch = Interlocked.Increment(ref _scanEpoch);
        _isScanning = true;
        _scanCompletedCleanly = false;
        _activeRestoredCheckpoint = null;
        HideRestoreBanner();
        Interlocked.Exchange(ref _itemsSinceLastCheckpointFlush, 0);
        Volatile.Write(ref _lastCheckpointFlushTickMs, Environment.TickCount64);
        Volatile.Write(ref _lastLiveProgressTickMs, 0);
        Interlocked.Exchange(ref _liveProgressQueued, 0);

        while (_pendingScanItems.TryDequeue(out _)) { }
        if (!preserveExisting)
        {
            _userSwitchedTab = false;
            _activeCandidateIndex.Clear();
            _expandedFakeLinks.Clear();
            _expandedCompilations.Clear();
            _expandedSourceCandidates.Clear();
            _expandedSearchBars.Clear();
            ClearDisplayedRows();
            var emptySummary = new BilibiliHarvestAnalysisSummary(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, true);
            _lastSummary = emptySummary;
            UpdateTabCounts(emptySummary);
            UpdateFooterSummary(emptySummary);
        }

        EmptyStateTitle.Text = UiText.Get("正在扫描…");
        EmptyStateSubtitle.Text = UiText.Get("该分类下暂未发现条目，扫描结果会实时追加到这里。");

        // Auto-collapse source details when scan starts so 5-6 cards are visible immediately
        _sourcePanelExpanded = false;
        UpdateSourcePanelVisibility();

        _latestProgressMessage = preserveExisting
            ? UiText.Get("正在继续扫描剩余视频…")
            : UiText.Get("正在准备扫描…");
        ProgressStatusText.Text = _latestProgressMessage;
        ScanProgressBar.Visibility = Visibility.Visible;
        ScanProgressBar.IsIndeterminate = true;
        ScanProgressBar.Minimum = 0;
        ScanProgressBar.Maximum = 100;
        ScanProgressBar.Value = 0;
        CancelScanButton.Visibility = Visibility.Visible;
        CancelScanButton.IsEnabled = true;

        UpdateSourceSummaryHeader();
        SetScanControlsEnabled(false);
        ExportReportButton.IsEnabled = false;
        ExecuteActionsButton.IsEnabled = false;
        BatchActionsButton.IsEnabled = false;

        return epoch;
    }

    private void EnqueueScannedItem(BilibiliHarvestItem item, int epoch)
    {
        if (_isClosed || epoch != _scanEpoch) return;
        ApplyRowPolicy(item);
        _pendingScanItems.Enqueue(item);

        int sinceFlush = Interlocked.Increment(ref _itemsSinceLastCheckpointFlush);
        long now = Environment.TickCount64;
        long lastFlush = Volatile.Read(ref _lastCheckpointFlushTickMs);
        if (sinceFlush >= CheckpointFlushItemInterval || (now - lastFlush) >= CheckpointFlushTimeIntervalMs)
            ScheduleBackgroundCheckpointFlush(isComplete: false);

        bool force = _coordinator.CurrentScanTotal > 0
            && _coordinator.CurrentScanCompleted >= _coordinator.CurrentScanTotal;
        ScheduleLiveScanProgressUpdate(epoch, force);
    }

    private void ScheduleLiveScanProgressUpdate(int epoch, bool force = false)
    {
        if (_isClosed || !_isScanning || epoch != _scanEpoch) return;
        long now = Environment.TickCount64;
        if (!force && now - Volatile.Read(ref _lastLiveProgressTickMs) < 300)
            return;
        if (Interlocked.Exchange(ref _liveProgressQueued, 1) != 0 && !force)
            return;

        Volatile.Write(ref _lastLiveProgressTickMs, now);
        bool enqueued = DispatcherQueue.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref _liveProgressQueued, 0);
            if (_isClosed || !_isScanning || epoch != _scanEpoch) return;
            ApplyLiveScanProgressUi();
        });
        if (!enqueued)
            Interlocked.Exchange(ref _liveProgressQueued, 0);
    }

    private void ApplyLiveScanProgressUi()
    {
        int total = _coordinator.CurrentScanTotal;
        int completed = _coordinator.CurrentScanCompleted;
        int wpTotal = _coordinator.CurrentWallpaperTotal;
        int wpCompleted = _coordinator.CurrentWallpaperCompleted;

        if (wpTotal > 0)
        {
            ScanProgressBar.IsIndeterminate = false;
            ScanProgressBar.Maximum = wpTotal;
            ScanProgressBar.Value = Math.Clamp(wpCompleted, 0, wpTotal);
        }
        else if (total > 0)
        {
            ScanProgressBar.IsIndeterminate = false;
            ScanProgressBar.Maximum = total;
            ScanProgressBar.Value = Math.Clamp(completed, 0, total);
        }

        // Single BuildSummary pass updates tabs, incremental list rows, and footer together
        var live = _coordinator.BuildSummary(isDryRunOverride: true);
        _lastSummary = live;
        UpdateSourceSummaryHeader();
        UpdateTabCounts(live);
        FlushPendingScanItems();
        UpdateFooterSummary(live);
    }

    private void EndScanUi()
    {
        _isScanning = false;
        if (_isClosed) return;
        ScanProgressBar.IsIndeterminate = false;
        ScanProgressBar.Visibility = Visibility.Collapsed;
        CancelScanButton.Visibility = Visibility.Collapsed;
        SetScanControlsEnabled(true);
        UpdateSourcePanelVisibility();
        UpdateSourceSummaryHeader();
        UpdateFooterSummary(_lastSummary);
        RefreshRealizedRowSelections();
    }

    private void CancelScanButton_Click(object sender, RoutedEventArgs e)
    {
        UiSoundService.Shared.Play(UiSoundCue.SoftBack);
        CancelScan();
    }

    private void CancelScan()
    {
        CancelBackgroundCompilationQueue();
        if (_scanCts is not null)
        {
            try { _scanCts.Cancel(); } catch (ObjectDisposedException) { }
            _scanCts.Dispose();
            _scanCts = null;
        }
    }

    // ─── Stage 3 Background Steam-Only Compilation Resolver Queue ────────────

    private void CancelBackgroundCompilationQueue()
    {
        _compilationQueue.Clear();
        _isCompilationQueueRunning = false;
        if (_compilationQueueCts is not null)
        {
            try { _compilationQueueCts.Cancel(); } catch (ObjectDisposedException) { }
            _compilationQueueCts.Dispose();
            _compilationQueueCts = null;
        }
    }

    private void PrioritizeCompilationItem(BilibiliHarvestItem item)
    {
        if (_isClosed || _isScanning || _isExecuting || !item.NeedsCompilationResolution)
            return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        StartBackgroundCompilationQueue(prioritizeKey: item.Key);
    }

    private void StartBackgroundCompilationQueue(string? prioritizeKey = null)
    {
        if (_isClosed || _isScanning)
            return;

        string[] unresolved = _coordinator.GetUnresolvedCompilationKeys();
        if (unresolved.Length > 0)
            _compilationQueue.EnqueueRange(unresolved);

        if (!string.IsNullOrWhiteSpace(prioritizeKey))
            _compilationQueue.Prioritize(prioritizeKey);

        RefreshRealizedCompilationRows();

        if (_isCompilationQueueRunning || _compilationQueue.PendingCount == 0)
            return;

        if (_compilationQueueCts is not null)
        {
            try { _compilationQueueCts.Cancel(); } catch (ObjectDisposedException) { }
            _compilationQueueCts.Dispose();
            _compilationQueueCts = null;
        }

        _isCompilationQueueRunning = true;
        var localCts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        _compilationQueueCts = localCts;
        int epoch = _scanEpoch;
        _ = RunCompilationQueueLoopAsync(epoch, localCts);
    }

    private async Task RunCompilationQueueLoopAsync(int epoch, CancellationTokenSource localCts)
    {
        var ct = localCts.Token;
        try
        {
            while (!_isClosed && !ct.IsCancellationRequested && epoch == _scanEpoch && _compilationQueue.PendingCount > 0)
            {
                var options = BuildHarvestOptions(isDryRun: true);
                await Task.Run(() => _coordinator.RunBackgroundCompilationQueueAsync(
                    _compilationQueue,
                    options,
                    onItemStateChanged: (item, state) =>
                    {
                        DispatcherQueue.TryEnqueue(() => OnCompilationItemStateChangedOnUi(item, state, epoch));
                    },
                    ct), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _isClosed) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Background compilation queue stopped cleanly: {ex.GetType().Name}");
        }
        finally
        {
            bool isCurrent = ReferenceEquals(_compilationQueueCts, localCts);
            if (isCurrent)
            {
                _compilationQueueCts = null;
                _isCompilationQueueRunning = false;
                try { localCts.Dispose(); } catch (ObjectDisposedException) { }
            }
            if (isCurrent && !_isClosed && !ct.IsCancellationRequested && epoch == _scanEpoch)
            {
                RefreshRealizedCompilationRows();
                if (_compilationQueue.PendingCount > 0)
                    StartBackgroundCompilationQueue();
            }
        }
    }

    private void OnCompilationItemStateChangedOnUi(BilibiliHarvestItem item, CompilationResolveState state, int epoch)
    {
        if (_isClosed || epoch != _scanEpoch)
            return;

        foreach (var ctrl in _realizedControllers.ToArray())
        {
            if (ReferenceEquals(ctrl.BoundItem, item))
                UpdateSelection(ctrl, item);
        }

        if (state == CompilationResolveState.Resolved)
        {
            if (_expandedCompilations.Contains(item.Key))
            {
                SyncGroups(item);
                foreach (var ctrl in _realizedControllers.ToArray())
                {
                    if (ctrl.Group is not null && ReferenceEquals(ctrl.BoundItem, item))
                        BindItemRow(ctrl, item);
                }
            }

            // Refresh other visible compilation rows in case the next prioritized item changed
            RefreshRealizedCompilationRows();

            if (!_isScanning && !_isExecuting)
                ScheduleBackgroundCheckpointFlush(isComplete: _scanCompletedCleanly);
        }
    }

    private void RefreshRealizedCompilationRows()
    {
        foreach (var ctrl in _realizedControllers.ToArray())
        {
            if (ctrl.TemplateId == "Compilation" && ctrl.BoundItem is { } item)
                UpdateSelection(ctrl, item);
        }
    }

    private void CopyAiPromptButton_Click(object sender, RoutedEventArgs e)
    {
        UiSoundService.Shared.Play(UiSoundCue.Confirm);
        string prompt = BilibiliAiBridge.GenerateAiAgentPrompt();
        CopyTextToClipboard(prompt);
        _options.ShowToast(UiText.Get("已复制提示词"), UiText.Get("可粘贴给外部浏览器或 AI 工具。"));
    }

    private async void ExportPendingJsonButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            var pending = _coordinator.GetPendingVideosForAiExport();
            if (pending.Count == 0)
                pending = _coordinator.Items.Select(i => i.Video).ToArray();

            if (pending.Count == 0)
            {
                _options.ShowToast(UiText.Get("暂无可导出视频"), UiText.Get("请先在「扫码导入」执行扫描。"));
                return;
            }

            string json = BilibiliAiBridge.ExportPendingForAiJson(pending);
            string? savedPath = await SaveJsonWithPickerAsync($"bilibili-pending-{DateTime.Now:yyyyMMdd-HHmm}.json", json);
            if (savedPath is null || _isClosed) return;

            string prompt = BilibiliAiBridge.GenerateAiAgentPrompt(savedPath);
            CopyTextToClipboard(prompt);
            _options.ShowToast(UiText.Get("已导出并复制提示词"), UiText.Format($"已保存 {pending.Count} 条视频清单，配套 AI 提示词已复制到剪贴板。"));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed)
                _options.ShowToast(UiText.Get("导出失败"), ex.Message);
        }
    }

    private async void ImportAiClipboardButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isScanning || _isExecuting) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        try
        {
            var data = Clipboard.GetContent();
            if (!data.Contains(StandardDataFormats.Text))
            {
                _options.ShowToast(UiText.Get("剪贴板无文本"), UiText.Get("请先复制 AI 输出的 JSON 代码块再导入。"));
                return;
            }
            string raw = await data.GetTextAsync();
            if (_isClosed || _isScanning || _isExecuting) return;
            await RunAiImportAsync(raw);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed)
                _options.ShowToast(UiText.Get("导入失败"), ex.Message);
        }
    }

    private async void ImportAiFileButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isScanning || _isExecuting) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        try
        {
            var picker = new FileOpenPicker();
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            picker.FileTypeFilter.Add(".json");
            picker.FileTypeFilter.Add(".txt");
            var file = await picker.PickSingleFileAsync();
            if (file is null || _isClosed || _isScanning || _isExecuting) return;
            string raw = await FileIO.ReadTextAsync(file, Windows.Storage.Streams.UnicodeEncoding.Utf8);
            if (_isClosed || _isScanning || _isExecuting) return;
            await RunAiImportAsync(raw);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed)
                _options.ShowToast(UiText.Get("读取文件失败"), ex.Message);
        }
    }

    private async Task RunAiImportAsync(string rawJson)
    {
        CaptureCurrentFilterState();
        int epoch = BeginScanUi(preserveExisting: false);
        var progress = new Progress<string>(msg =>
        {
            if (!_isClosed && epoch == _scanEpoch)
            {
                _latestProgressMessage = msg;
                ProgressStatusText.Text = msg;
            }
        });

        var scanToken = _scanCts!.Token;
        bool shouldStartCompQueue = false;
        try
        {
            var (importInfo, summary) = await _coordinator.ImportAiHarvestJsonAsync(
                rawJson,
                BuildHarvestOptions(isDryRun: true),
                progress,
                onItemUpdated: item => EnqueueScannedItem(item, epoch),
                scanToken);

            if (_isClosed || epoch != _scanEpoch) return;
            FlushPendingScanItems();
            _scanCompletedCleanly = true;
            shouldStartCompQueue = true;
            _lastSummary = summary;
            if (!_userSwitchedTab)
                _activeTab = PickBestInitialTab(summary);
            UiSoundService.Shared.Play(UiSoundCue.Confirm);
            UpdateTabVisuals();
            UpdateTabCounts(summary);
            RenderActiveTab(rebindRealized: true);
            UpdateFooterSummary(summary);
            ProgressStatusText.Text = UiText.Format($"导入完成 · 共 {summary.TotalScanned} 条");
            PersistCheckpointSync(isComplete: true);

            if (importInfo.Warnings.Length > 0)
                _options.ShowToast(UiText.Get("AI 结果已核验导入"), string.Join("；", importInfo.Warnings.Take(2)));
        }
        catch (OperationCanceledException) when (scanToken.IsCancellationRequested || _isClosed)
        {
            if (!_isClosed && epoch == _scanEpoch)
            {
                FlushPendingScanItems();
                _scanCompletedCleanly = false;
                var summary = _coordinator.BuildSummary(isDryRunOverride: true);
                _lastSummary = summary;
                UpdateTabCounts(summary);
                RenderActiveTab();
                UpdateFooterSummary(summary);
                ProgressStatusText.Text = UiText.Format($"已取消导入 · 已分析 {summary.TotalScanned} 条");
                var savedCp = PersistCheckpointSync(isComplete: false);
                if (savedCp is not null && GetRemainingQueueCount(savedCp) > 0)
                    ShowRestoreBanner(savedCp);
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed && epoch == _scanEpoch)
                _options.ShowToast(UiText.Get("AI JSON 解析失败"), ex.Message);
        }
        finally
        {
            if (epoch == _scanEpoch)
            {
                EndScanUi();
                if (shouldStartCompQueue && !_isClosed)
                    StartBackgroundCompilationQueue();
            }
        }
    }

    private async void ExportReportButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_coordinator.Items.Count == 0) return;
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            string report = _coordinator.ExportAnalysisReportJson(isDryRunOverride: true);
            string? saved = await SaveJsonWithPickerAsync($"bilibili-dryrun-report-{DateTime.Now:yyyyMMdd-HHmm}.json", report);
            if (saved is not null && !_isClosed)
                _options.ShowToast(UiText.Get("已导出报告"), Path.GetFileName(saved));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed)
                _options.ShowToast(UiText.Get("导出失败"), ex.Message);
        }
    }

    private async Task<ContentDialogResult?> TryShowDialogAsync(ContentDialog dialog)
    {
        if (_isClosed || _isDialogOpen || Root.XamlRoot is null)
            return null;
        _isDialogOpen = true;
        try
        {
            dialog.XamlRoot = Root.XamlRoot;
            return await dialog.ShowAsync();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine($"BilibiliHarvestWindow dialog suppressed: {ex.GetType().Name}");
            return null;
        }
        finally
        {
            _isDialogOpen = false;
        }
    }

    private async void ExecuteActionsButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_isScanning || _isExecuting || _isDialogOpen || _coordinator.Items.Count == 0) return;
            var summary = _coordinator.BuildSummary(isDryRunOverride: false);
            if (summary.UniqueWorkshopIdsToSubscribe == 0 && summary.SelectedToCleanupVideoCount == 0)
            {
                _options.ShowToast(UiText.Get("没有待执行操作"), UiText.Get("请至少勾选一项要订阅的壁纸或要清理的视频。"));
                return;
            }

            var snapshot = _coordinator.Items;
            int wlCleanCount = snapshot.Count(i => i.ShouldCleanup && !i.CleanedInSession && i.CanCleanOnBilibili && i.Video.SourceKind == BilibiliSourceKind.WatchLater);
            int favCleanCount = snapshot.Count(i => i.ShouldCleanup && !i.CleanedInSession && i.CanCleanOnBilibili && i.Video.SourceKind == BilibiliSourceKind.FavoriteFolder);
            int fakeCleanCount = snapshot.Count(i => i.ShouldCleanup && !i.CleanedInSession && i.CanCleanOnBilibili && i.Bucket == BilibiliHarvestBucket.SuspectedFakeCloudOnly);
            int ownedCleanCount = snapshot.Count(i => i.ShouldCleanup && !i.CleanedInSession && i.CanCleanOnBilibili && i.Bucket == BilibiliHarvestBucket.AlreadyOwned);
            int cleanupWithoutSubscribeCount = snapshot.Count(i => i.ShouldCleanup && !i.CleanedInSession && i.CanCleanOnBilibili && !i.ShouldSubscribe);
            int keptCount = Math.Max(0, snapshot.Count - summary.SelectedToCleanupVideoCount);

            var dialogBody = new StackPanel { Spacing = 8 };
            dialogBody.Children.Add(new TextBlock
            {
                Text = UiText.Format($"将向 Steam 订阅 {summary.UniqueWorkshopIdsToSubscribe} 张不重复壁纸，并触发自动下载。"),
                TextWrapping = TextWrapping.Wrap
            });
            dialogBody.Children.Add(new TextBlock
            {
                Text = UiText.Format($"成功后将从 B 站移出 {summary.SelectedToCleanupVideoCount} 条视频（稍后再看 {wlCleanCount} 条 · 收藏夹 {favCleanCount} 条）。"),
                TextWrapping = TextWrapping.Wrap
            });
            if (cleanupWithoutSubscribeCount > 0)
            {
                dialogBody.Children.Add(new TextBlock
                {
                    Text = UiText.Format($"注意：有 {cleanupWithoutSubscribeCount} 条仅勾选了移出、未勾选订阅，将直接移出。"),
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = _dotPendingBrush
                });
            }
            if (fakeCleanCount > 0 || ownedCleanCount > 0)
            {
                dialogBody.Children.Add(new TextBlock
                {
                    Text = UiText.Format($"其中包含：已拥有 {ownedCleanCount} 条，非工坊来源 {fakeCleanCount} 条。"),
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = _dotPendingBrush
                });
            }
            dialogBody.Children.Add(new TextBlock
            {
                Text = UiText.Format($"其余 {keptCount} 条视频保持不变。已移出的视频记录在「历史」中。"),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = _textSecondaryBrush
            });

            var confirm = new ContentDialog
            {
                Title = UiText.Get("确认订阅并清理"),
                Content = dialogBody,
                PrimaryButtonText = UiText.Get("确认执行"),
                CloseButtonText = UiText.Get("取消"),
                DefaultButton = ContentDialogButton.Close
            };

            var answer = await TryShowDialogAsync(confirm);
            if (answer != ContentDialogResult.Primary || _isClosed || _isScanning || _isExecuting) return;

            UiSoundService.Shared.Play(UiSoundCue.Tap);
            ResetCandidateState();
            _isExecuting = true;
            ScanProgressBar.Visibility = Visibility.Visible;
            ScanProgressBar.IsIndeterminate = true;
            ProgressStatusText.Text = UiText.Get("正在订阅并清理所选视频…");
            SetScanControlsEnabled(false);
            ExecuteActionsButton.IsEnabled = false;
            ExportReportButton.IsEnabled = false;
            BatchActionsButton.IsEnabled = false;
            CancelScanButton.Visibility = Visibility.Collapsed;
            RefreshRealizedRowSelections();

            var progress = new Progress<string>(msg =>
            {
                if (!_isClosed) ProgressStatusText.Text = msg;
            });

            int subscribedCount = 0;
            bool refreshTriggered = false;

            try
            {
                var execResult = await _coordinator.ExecuteConfirmedActionsAsync(
                    new BilibiliExecutionOptions(
                        IsDryRun: false,
                        AllowCleanupWatchLater: true,
                        AllowCleanupFavorites: true,
                        AllowCleanupSuspectedFakeCloudOnly: fakeCleanCount > 0,
                        AllowCleanupAlreadyOwned: ownedCleanCount > 0,
                        TriggerSteamDownload: true),
                    progress,
                    _windowCts.Token,
                    onSubscribed: count => Interlocked.Add(ref subscribedCount, count));

                int subCount = Math.Max(
                    Volatile.Read(ref subscribedCount),
                    execResult.SubscribeResult.Succeeded
                        .Union(execResult.SubscribeResult.DownloadTriggered)
                        .Count());

                // Persist or auto-clear checkpoint immediately after execution (even if window closed mid-flight)
                UpdateCheckpointAfterExecution();

                // P0-2: ALWAYS trigger MainPage library refresh whenever subCount > 0, BEFORE checking _isClosed!
                Task? refreshTask = null;
                if (subCount > 0 && !refreshTriggered)
                {
                    refreshTriggered = true;
                    refreshTask = _options.OnSubscribedRefreshAsync(CancellationToken.None);
                }

                if (_isClosed) return;
                UiSoundService.Shared.Play(UiSoundCue.Confirm);

                string resultMsg = UiText.Format($"订阅成功 {subCount} 张 · 移出稍后再看 {execResult.CleanedWatchLaterCount} 条 · 移出收藏夹 {execResult.CleanedFavoriteCount} 条");
                if (execResult.CleanupFailedCount > 0)
                    resultMsg += " · " + UiText.Format($"移出失败 {execResult.CleanupFailedCount} 条");
                _options.ShowToast(UiText.Get("执行完成"), resultMsg);

                RefreshHistoryCountCache();
                var updated = _coordinator.BuildSummary(isDryRunOverride: true);
                _lastSummary = updated;
                UpdateTabCounts(updated);
                RenderActiveTab(rebindRealized: true);
                UpdateFooterSummary(updated);
                ProgressStatusText.Text = resultMsg;

                if (refreshTask is not null)
                    await refreshTask;
            }
            catch (OperationCanceledException) when (_windowCts.IsCancellationRequested || _isClosed)
            {
                UpdateCheckpointAfterExecution();
                if (Volatile.Read(ref subscribedCount) > 0 && !refreshTriggered)
                {
                    refreshTriggered = true;
                    _ = _options.OnSubscribedRefreshAsync(CancellationToken.None);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                UpdateCheckpointAfterExecution();
                if (Volatile.Read(ref subscribedCount) > 0 && !refreshTriggered)
                {
                    refreshTriggered = true;
                    _ = _options.OnSubscribedRefreshAsync(CancellationToken.None);
                }
                if (!_isClosed)
                    _options.ShowToast(UiText.Get("执行出错"), ex.Message);
            }
            finally
            {
                _isExecuting = false;
                _qualifying.Clear();
                if (_disposeDeferredUntilExecutionEnds)
                {
                    DisposeCoordinatorAndClients();
                }
                else if (!_isClosed)
                {
                    ScanProgressBar.IsIndeterminate = false;
                    ScanProgressBar.Visibility = Visibility.Collapsed;
                    SetScanControlsEnabled(true);
                    UpdateSourcePanelVisibility();
                    UpdateFooterSummary(_lastSummary);
                    RefreshRealizedRowSelections();
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed)
                _options.ShowToast(UiText.Get("执行出错"), ex.Message);
        }
    }

    private async Task<string?> SaveJsonWithPickerAsync(string suggestedName, string content)
    {
        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.Downloads,
            SuggestedFileName = Path.GetFileNameWithoutExtension(suggestedName)
        };
        picker.FileTypeChoices.Add("JSON", [".json"]);
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

        var file = await picker.PickSaveFileAsync();
        if (file is null) return null;
        await FileIO.WriteTextAsync(file, content, Windows.Storage.Streams.UnicodeEncoding.Utf8);
        return file.Path;
    }

    private static bool CopyTextToClipboard(string text)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(text ?? "");
            Clipboard.SetContent(package);
            Clipboard.Flush();
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine($"Clipboard copy skipped: {ex.GetType().Name}");
            return false;
        }
    }

    private void DisposeCoordinatorAndClients()
    {
        try { _coordinator.Clear(); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
        try { _coordinator.Dispose(); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
        try { _authors.Dispose(); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
        try { _apiClient.Dispose(); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
        try { _windowCts.Dispose(); } catch (ObjectDisposedException) { }
    }

    private void Window_Closed(object sender, WindowEventArgs args)
    {
        bool wasScanning = _isScanning;
        int completedCount = _coordinator.CurrentScanCompleted;
        int totalCount = _coordinator.CurrentScanTotal;

        _isClosed = true;
        try { _windowCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _voteHydrationCts?.Cancel(); _voteHydrationCts?.Dispose(); _voteHydrationCts = null; } catch (ObjectDisposedException) { }
        try { _excludedPreviewTimer?.Stop(); _excludedPreviewTimer = null; } catch (Exception) { }
        try { _voteScrollTimer?.Stop(); _voteScrollTimer = null; } catch (Exception) { }
        StopQrPolling();
        CancelBackgroundCompilationQueue();
        CancelScan();

        // Persist remembered scan sources/limit and checkpoint BEFORE _coordinator.Clear() so zero progress or edits are ever lost on close!
        try
        {
            PersistRememberedScanOptions();
            if (_coordinator.Items.Count > 0 || _coordinator.PendingVideoQueue.Count > 0)
                PersistCheckpointSync(isComplete: !wasScanning && _scanCompletedCleanly);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"BilibiliHarvestWindow checkpoint save on close skipped: {ex.GetType().Name}");
        }

        if (wasScanning && (completedCount > 0 || totalCount > 0))
        {
            int displayTotal = Math.Max(totalCount, completedCount);
            _options.ShowToast(
                UiText.Get("B 站扫描已暂停"),
                UiText.Format($"已保存进度（已完成 {completedCount}/{displayTotal} 条），下次打开可继续。"));
        }

        try { _tourController?.Dispose(); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
        _tourController = null;
        if (_tourChrome is not null)
        {
            try { _tourChrome.HintPill.SizeChanged -= TitleBarTourHost_SizeChanged; } catch (Exception ex) when (ex is not OutOfMemoryException) { }
            try { _tourChrome.Dispose(); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
            _tourChrome = null;
        }

        try { DisposeAllRealizedRows(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"BilibiliHarvestWindow row teardown warning: {ex.GetType().Name}");
        }

        try { QrCodeImage.Source = null; } catch (Exception ex) when (ex is not OutOfMemoryException) { }
        try { AccountAvatarImage.Source = null; } catch (Exception ex) when (ex is not OutOfMemoryException) { }
        Root.Loaded -= Root_Loaded;
        Root.SizeChanged -= Root_SizeChanged;
        Root.PreviewKeyDown -= Root_PreviewKeyDown;
        CardsScrollViewer.SizeChanged -= OnCardsScrollViewerSizeChanged;
        TitleBarTourHost.SizeChanged -= TitleBarTourHost_SizeChanged;
        BatchActionsFlyout.Opening -= OnBatchActionsFlyoutOpening;
        RestoreStatusFlyout.Opening -= OnRestoreStatusFlyoutOpening;
        ThemeService.Active.ThemeChanged -= OnThemeChanged;

        WindowMaterialHelper.Detach(this, ref _backdrop);

        if (_isExecuting)
        {
            _disposeDeferredUntilExecutionEnds = true;
        }
        else
        {
            DisposeCoordinatorAndClients();
        }
    }

    // ─── Incremental Checkpoint Persistence, Auto-Restore & Inline Resume Banner ──

    private static BilibiliTabKey PickBestInitialTab(BilibiliHarvestAnalysisSummary s)
    {
        if (s.HighConfidenceTotalCount > 0) return BilibiliTabKey.HighConfidence;
        if (s.AlreadyOwnedCount > 0) return BilibiliTabKey.AlreadyOwned;
        if (s.NeedsReviewCount > 0) return BilibiliTabKey.NeedsReview;
        if (s.SuspectedFakeCloudOnlyCount > 0) return BilibiliTabKey.SuspectedFakeCloudOnly;
        if (s.SuspectedCompilationCount > 0) return BilibiliTabKey.SuspectedCompilation;
        if (s.UnmatchedCount > 0) return BilibiliTabKey.Unmatched;
        return BilibiliTabKey.IgnoredNonWallpaper;
    }

    private void InitializeRestoreBanner()
    {
        // Restore status lives compactly in Row 0 (RestoreStatusButton + LegacySupplementButton)
        // keeping the top chrome at 3 rows / ~112 DIP (Astra 2.2 + Opus #437 #4).
    }

    private static int GetRemainingQueueCount(BilibiliHarvestCheckpoint cp)
    {
        if (cp.PendingVideoQueue.Length > 0)
        {
            var doneKeys = cp.AnalyzedItems.Select(x => x.Key);
            return BilibiliHarvestCoordinator.FilterRemainingVideos(cp.PendingVideoQueue, doneKeys).Length;
        }
        return Math.Max(0, cp.TotalQueuedVideos - cp.CompletedVideoCount);
    }

    private void ShowRestoreBanner(BilibiliHarvestCheckpoint cp)
    {
        _activeRestoredCheckpoint = cp;
        UpdateRestoreBannerVisuals(cp);
        RestoreStatusButton.Visibility = Visibility.Visible;
        UpdateSourcePanelVisibility();
    }

    private void HideRestoreBanner()
    {
        RestoreStatusButton.Visibility = Visibility.Collapsed;
        LegacySupplementButton.Visibility = Visibility.Collapsed;
        UpdateTitleBarPassthroughRects();
    }

    private void UpdateRestoreBannerVisuals(BilibiliHarvestCheckpoint cp)
    {
        int completed = Math.Max(cp.CompletedVideoCount, cp.AnalyzedItems.Length);
        int total = Math.Max(cp.TotalQueuedVideos, Math.Max(cp.PendingVideoQueue.Length, completed));
        int remaining = GetRemainingQueueCount(cp);
        bool incomplete = !cp.IsComplete && remaining > 0;

        if (incomplete)
        {
            RestoreStatusText.Text = UiText.Format($"未完成 {completed}/{total}");
            RestoreStatusText.Foreground = _dotPendingBrush;
            string incompleteTip = UiText.Format($"已恢复上次未完成的扫描进度（已完成 {completed}/{total} 条，剩余 {remaining} 条）");
            if (BilibiliHarvestCheckpointStore.NeedsCoverRescore(cp))
                incompleteTip = $"{incompleteTip}\n{UiText.Get("旧版封面算法可重算")}";
            ToolTipService.SetToolTip(RestoreStatusButton, incompleteTip);
        }
        else
        {
            string hhmm = cp.UpdatedUtc.ToLocalTime().ToString("HH:mm", CultureInfo.CurrentCulture);
            RestoreStatusText.Text = UiText.Format($"已恢复 {hhmm}");
            RestoreStatusText.Foreground = _textSecondaryBrush;
            string fullTime = cp.UpdatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);
            string restoredTip = UiText.Format($"已恢复上次扫描结果（{fullTime} · 共 {total} 条）");
            if (BilibiliHarvestCheckpointStore.NeedsCoverRescore(cp))
                restoredTip = $"{restoredTip}\n{UiText.Get("旧版封面算法可重算")}";
            ToolTipService.SetToolTip(RestoreStatusButton, restoredTip);
        }

        var legacyHint = BilibiliHarvestCheckpointStore.DetectLegacyThreeCandidateState(cp);
        bool showLegacy = legacyHint != LegacyCandidateHintKind.None && !_isScanning && !_isExecuting;
        LegacySupplementButton.Visibility = showLegacy ? Visibility.Visible : Visibility.Collapsed;
        if (showLegacy)
        {
            LegacySupplementLabel.Text = legacyHint == LegacyCandidateHintKind.ConfirmedLegacyThree
                ? UiText.Get("补充候选")
                : UiText.Get("检查更多候选");
            ToolTipService.SetToolTip(LegacySupplementButton, legacyHint == LegacyCandidateHintKind.ConfirmedLegacyThree
                ? UiText.Get("旧版扫描仅保留了前 3 项，点击补搜工坊候选至最多 10 项（不重拉 B 站）")
                : UiText.Get("这次扫描可能只保留了前 3 项，点击补搜更多工坊候选（不重拉 B 站）"));
        }
        UpdateTitleBarPassthroughRects();
    }

    private void OnRestoreStatusFlyoutOpening(object? sender, object e)
    {
        RestoreStatusFlyout.Items.Clear();
        var cp = _activeRestoredCheckpoint;
        bool busy = _isScanning || _isExecuting;

        if (cp is { IsComplete: false } && GetRemainingQueueCount(cp) > 0)
        {
            int remaining = GetRemainingQueueCount(cp);
            var resume = new MenuFlyoutItem
            {
                Text = UiText.Format($"继续扫描剩余 {remaining} 条"),
                Icon = new FontIcon { Glyph = "\uE768" },
                IsEnabled = !busy
            };
            resume.Click += async (_, _) =>
            {
                try { await ResumeFromCheckpointAsync(cp); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (!_isClosed) _options.ShowToast(UiText.Get("扫描出错"), ex.Message);
                }
            };
            RestoreStatusFlyout.Items.Add(resume);
        }

        if (_coordinator.Items.Count > 0)
        {
            bool needsRescore = BilibiliHarvestCheckpointStore.NeedsCoverRescore(cp);
            var rescore = new MenuFlyoutItem
            {
                Text = needsRescore
                    ? UiText.Get("重新计算封面（旧版算法可重算）")
                    : UiText.Get("重新计算封面"),
                Icon = new FontIcon { Glyph = "\uE91B" },
                IsEnabled = !busy
            };
            ToolTipService.SetToolTip(rescore, UiText.Get("使用新版封面匹配算法重算相似度（复用缓存封面，不重拉 B 站）"));
            rescore.Click += (_, _) => _ = RunRescoreCoversAsync();
            RestoreStatusFlyout.Items.Add(rescore);

            var supplement = new MenuFlyoutItem
            {
                Text = UiText.Get("补充工坊候选（3→10）"),
                Icon = new FontIcon { Glyph = "\uE721" },
                IsEnabled = !busy
            };
            supplement.Click += (_, _) => _ = RunSupplementCandidatesAsync();
            RestoreStatusFlyout.Items.Add(supplement);
        }

        if (_account is { IsLoggedIn: true } && _mode == HarvestMode.BuiltIn)
        {
            var rescan = new MenuFlyoutItem
            {
                Text = UiText.Get("重新扫描"),
                Icon = new FontIcon { Glyph = "\uE72C" },
                IsEnabled = !busy
            };
            rescan.Click += (s, args) => StartScanButton_Click(s, new RoutedEventArgs());
            RestoreStatusFlyout.Items.Add(rescan);
        }

        if (RestoreStatusFlyout.Items.Count > 0)
            RestoreStatusFlyout.Items.Add(new MenuFlyoutSeparator());

        var clear = new MenuFlyoutItem
        {
            Text = UiText.Get("清空结果"),
            Icon = new FontIcon { Glyph = "\uE74D" },
            IsEnabled = !busy
        };
        clear.Click += async (_, _) =>
        {
            try { await ConfirmAndClearResultsAsync(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!_isClosed) _options.ShowToast(UiText.Get("清空失败"), ex.Message);
            }
        };
        RestoreStatusFlyout.Items.Add(clear);
    }

    private void LegacySupplementButton_Click(object sender, RoutedEventArgs e) =>
        _ = RunSupplementCandidatesAsync();

    private async Task RunSupplementCandidatesAsync()
    {
        if (_isClosed || _isScanning || _isExecuting || _coordinator.Items.Count == 0)
            return;

        UiSoundService.Shared.Play(UiSoundCue.Tap);
        int epoch = BeginScanUi(preserveExisting: true);
        var scanToken = _scanCts!.Token;
        var progress = new Progress<string>(msg =>
        {
            if (!_isClosed && epoch == _scanEpoch)
            {
                _latestProgressMessage = msg;
                ProgressStatusText.Text = msg;
            }
        });

        try
        {
            var (updatedItems, addedCandidates) = await _coordinator.SupplementCandidatesAsync(
                BuildHarvestOptions(isDryRun: true),
                progress,
                onItemUpdated: item =>
                {
                    if (_isClosed || epoch != _scanEpoch) return;
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_isClosed || epoch != _scanEpoch) return;
                        foreach (var ctrl in _realizedControllers)
                        {
                            if (!ReferenceEquals(ctrl.BoundItem, item)) continue;
                            BindComparison(ctrl, item, CandidateBindMode.CacheOnly);
                            UpdateSelection(ctrl, item);
                        }
                    });
                },
                scanToken);

            if (_isClosed || epoch != _scanEpoch) return;
            _activeRestoredCheckpoint = PersistCheckpointSync(isComplete: _scanCompletedCleanly);
            if (_activeRestoredCheckpoint is not null)
                UpdateRestoreBannerVisuals(_activeRestoredCheckpoint);
            RenderActiveTab(rebindRealized: true);
            UpdateFooterSummary();
            TriggerImmediateViewportFetch();
            UiSoundService.Shared.Play(UiSoundCue.Confirm);
            ProgressStatusText.Text = updatedItems > 0
                ? UiText.Format($"已补充 {updatedItems} 条视频，新增 {addedCandidates} 个候选")
                : UiText.Get("未发现更多工坊候选");
            _options.ShowToast(UiText.Get("补充候选完成"), ProgressStatusText.Text);
        }
        catch (OperationCanceledException) when (scanToken.IsCancellationRequested || _isClosed)
        {
            if (!_isClosed && epoch == _scanEpoch)
                ProgressStatusText.Text = UiText.Get("已取消补充候选");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed && epoch == _scanEpoch)
                _options.ShowToast(UiText.Get("补充候选失败"), ex.Message);
        }
        finally
        {
            if (epoch == _scanEpoch)
                EndScanUi();
        }
    }

    private async Task RunRescoreCoversAsync()
    {
        if (_isClosed || _isScanning || _isExecuting || _coordinator.Items.Count == 0)
            return;

        UiSoundService.Shared.Play(UiSoundCue.Tap);
        bool wasComplete = _scanCompletedCleanly;
        var prevCheckpoint = _activeRestoredCheckpoint;
        int epoch = BeginScanUi(preserveExisting: true);
        var scanToken = _scanCts!.Token;
        var progress = new Progress<string>(msg =>
        {
            if (!_isClosed && epoch == _scanEpoch)
            {
                _latestProgressMessage = msg;
                ProgressStatusText.Text = msg;
            }
        });

        try
        {
            var (rescoredItems, updatedRankings) = await _coordinator.RescoreCoversAsync(
                progress,
                onItemUpdated: item =>
                {
                    if (_isClosed || epoch != _scanEpoch) return;
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_isClosed || epoch != _scanEpoch) return;
                        foreach (var ctrl in _realizedControllers)
                        {
                            if (!ReferenceEquals(ctrl.BoundItem, item)) continue;
                            BindComparison(ctrl, item, CandidateBindMode.CacheOnly);
                            UpdateSelection(ctrl, item);
                        }
                    });
                },
                scanToken);

            if (_isClosed || epoch != _scanEpoch) return;
            _scanCompletedCleanly = wasComplete;
            foreach (var item in _coordinator.Items)
            {
                if (item.SelectionIntent == CandidateSelectionIntent.Auto)
                    ApplyRowPolicy(item);
            }
            var summary = _coordinator.BuildSummary(isDryRunOverride: true);
            _lastSummary = summary;
            _activeRestoredCheckpoint = PersistCheckpointSync(isComplete: _scanCompletedCleanly);
            if (_activeRestoredCheckpoint is not null)
                ShowRestoreBanner(_activeRestoredCheckpoint);
            UpdateTabCounts(summary);
            RenderActiveTab(rebindRealized: true);
            UpdateFooterSummary(summary);
            TriggerImmediateViewportFetch();
            UiSoundService.Shared.Play(UiSoundCue.Confirm);
            ProgressStatusText.Text = rescoredItems > 0
                ? UiText.Format($"已重算 {rescoredItems} 条封面，更新排序 {updatedRankings} 条")
                : UiText.Get("未找到可用于重算的封面");
            _options.ShowToast(UiText.Get("封面重算完成"), ProgressStatusText.Text);
        }
        catch (OperationCanceledException) when (scanToken.IsCancellationRequested || _isClosed)
        {
            if (!_isClosed && epoch == _scanEpoch)
            {
                _scanCompletedCleanly = wasComplete;
                if (prevCheckpoint is not null)
                    ShowRestoreBanner(prevCheckpoint);
                ProgressStatusText.Text = UiText.Get("已取消封面重算");
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed && epoch == _scanEpoch)
            {
                _scanCompletedCleanly = wasComplete;
                if (prevCheckpoint is not null)
                    ShowRestoreBanner(prevCheckpoint);
                _options.ShowToast(UiText.Get("封面重算失败"), ex.Message);
            }
        }
        finally
        {
            if (epoch == _scanEpoch)
                EndScanUi();
        }
    }

    private async Task ConfirmAndClearResultsAsync()
    {
        if (_isClosed || _isScanning || _isExecuting || _isDialogOpen) return;
        var confirm = new ContentDialog
        {
            Title = UiText.Get("清空结果"),
            Content = new TextBlock
            {
                Text = UiText.Get("确定要清空当前扫描结果和进度吗？清空后需要重新扫描或导入。"),
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = UiText.Get("确认清空"),
            CloseButtonText = UiText.Get("取消"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await TryShowDialogAsync(confirm) != ContentDialogResult.Primary || _isClosed || _isScanning || _isExecuting)
            return;
        RestoreClearButton_Click(this, new RoutedEventArgs());
    }

    private async void RestorePrimaryButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_isScanning || _isExecuting) return;
            var cp = _activeRestoredCheckpoint;
            if (cp is null)
            {
                HideRestoreBanner();
                return;
            }

            int remaining = GetRemainingQueueCount(cp);
            if (!cp.IsComplete && remaining > 0)
            {
                await ResumeFromCheckpointAsync(cp);
                return;
            }

            if (_mode == HarvestMode.AiBridge || cp.Mode == BilibiliCheckpointMode.AiBridge)
            {
                UiSoundService.Shared.Play(UiSoundCue.Tap);
                _sourcePanelExpanded = true;
                UpdateSourcePanelVisibility();
                return;
            }

            StartScanButton_Click(sender, e);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed)
                _options.ShowToast(UiText.Get("扫描出错"), ex.Message);
        }
    }

    private void RestoreClearButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isScanning || _isExecuting) return;
        UiSoundService.Shared.Play(UiSoundCue.SoftBack);
        CancelBackgroundCompilationQueue();
        Interlocked.Increment(ref _checkpointWriteEpoch);
        _checkpointStore.Delete();
        _activeRestoredCheckpoint = null;
        _scanCompletedCleanly = false;
        HideRestoreBanner();

        _coordinator.Clear();
        ResetCandidateState();
        _activeCandidateIndex.Clear();
        _expandedFakeLinks.Clear();
        _expandedCompilations.Clear();
        _expandedSourceCandidates.Clear();
        _expandedSearchBars.Clear();
        ClearDisplayedRows();

        _sourcePanelExpanded = true;
        UpdateSourcePanelVisibility();
        UpdateSourceSummaryHeader();
        var emptySummary = _coordinator.BuildSummary(isDryRunOverride: true);
        _lastSummary = emptySummary;
        UpdateTabCounts(emptySummary);
        RenderActiveTab();
        UpdateFooterSummary(emptySummary);
        ProgressStatusText.Text = "";
    }

    private async Task ResumeFromCheckpointAsync(BilibiliHarvestCheckpoint checkpoint)
    {
        if (_isScanning || _isExecuting) return;
        var pendingQueue = _coordinator.PendingVideoQueue.Count > 0
            ? _coordinator.PendingVideoQueue
            : checkpoint.PendingVideoQueue;
        if (pendingQueue.Count == 0)
        {
            HideRestoreBanner();
            return;
        }

        UiSoundService.Shared.Play(UiSoundCue.Tap);
        CaptureCurrentFilterState();
        int epoch = BeginScanUi(preserveExisting: true);
        var progress = new Progress<string>(msg =>
        {
            if (!_isClosed && epoch == _scanEpoch)
            {
                _latestProgressMessage = msg;
                ProgressStatusText.Text = msg;
            }
        });

        var scanToken = _scanCts!.Token;
        bool shouldStartCompQueue = false;
        try
        {
            var summary = await _coordinator.ResumeScanAsync(
                pendingQueue,
                BuildHarvestOptions(isDryRun: true),
                progress,
                onItemUpdated: item => EnqueueScannedItem(item, epoch),
                scanToken);

            if (_isClosed || epoch != _scanEpoch) return;
            FlushPendingScanItems();
            _scanCompletedCleanly = true;
            shouldStartCompQueue = true;
            _lastSummary = summary;
            if (!_userSwitchedTab && _activeRows.Count == 0)
                _activeTab = PickBestInitialTab(summary);
            UiSoundService.Shared.Play(UiSoundCue.Confirm);
            UpdateTabVisuals();
            UpdateTabCounts(summary);
            RenderActiveTab(rebindRealized: true);
            UpdateFooterSummary(summary);
            ProgressStatusText.Text = UiText.Format($"扫描完成 · 共 {summary.TotalScanned} 条");
            PersistCheckpointSync(isComplete: true);
        }
        catch (OperationCanceledException) when (scanToken.IsCancellationRequested || _isClosed)
        {
            if (!_isClosed && epoch == _scanEpoch)
            {
                FlushPendingScanItems();
                _scanCompletedCleanly = false;
                var summary = _coordinator.BuildSummary(isDryRunOverride: true);
                _lastSummary = summary;
                UpdateTabCounts(summary);
                RenderActiveTab(rebindRealized: true);
                UpdateFooterSummary(summary);
                ProgressStatusText.Text = UiText.Format($"已取消扫描 · 已分析 {summary.TotalScanned} 条");
                var savedCp = PersistCheckpointSync(isComplete: false);
                if (savedCp is not null && GetRemainingQueueCount(savedCp) > 0)
                    ShowRestoreBanner(savedCp);
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed && epoch == _scanEpoch)
            {
                FlushPendingScanItems();
                _scanCompletedCleanly = false;
                var summary = _coordinator.BuildSummary(isDryRunOverride: true);
                _lastSummary = summary;
                UpdateTabCounts(summary);
                UpdateFooterSummary(summary);
                PersistCheckpointSync(isComplete: false);
                _options.ShowToast(UiText.Get("扫描出错"), ex.Message);
            }
        }
        finally
        {
            if (epoch == _scanEpoch)
            {
                EndScanUi();
                if (shouldStartCompQueue && !_isClosed)
                    StartBackgroundCompilationQueue();
            }
        }
    }

    private void TryRestoreBuiltInCheckpoint(long accountMid)
    {
        if (_isClosed || accountMid <= 0) return;
        var cp = _checkpointStore.LoadForAccount(accountMid);
        if (cp is null || (cp.AnalyzedItems.Length == 0 && cp.PendingVideoQueue.Length == 0))
            return;

        ApplyRestoredSourcesToUi(cp.SelectedSources);
        ApplyRestoredCheckpointToUi(cp);
    }

    private void ApplyRestoredSourcesToUi(BilibiliCheckpointSources sources)
    {
        if (_watchLaterCheck is not null)
            _watchLaterCheck.IsChecked = sources.IncludeWatchLater;

        if (_folderCheckBoxes.Count > 0)
        {
            var idSet = new HashSet<long>(sources.FavoriteFolderIds ?? []);
            foreach (var cb in _folderCheckBoxes)
            {
                if (cb.Tag is BilibiliFavoriteFolder folder)
                    cb.IsChecked = idSet.Contains(folder.MediaId);
            }
        }
        _lastSelectedSources = sources;
    }

    private void ApplyRestoredFilterStateToUi(BilibiliCheckpointFilterState filterState)
    {
        _suppressFilterEvents = true;
        try
        {
            if (MaxScanCombo.ItemsSource is MaxScanPreset[] maxPresets)
            {
                int matchedIdx = -1;
                for (int i = 0; i < maxPresets.Length; i++)
                {
                    if (maxPresets[i].Count == filterState.MaxVideosToScan)
                    {
                        matchedIdx = i;
                        break;
                    }
                }
                MaxScanCombo.SelectedIndex = matchedIdx;
                MaxScanCombo.Text = filterState.MaxVideosToScan <= 0
                    ? UiText.Get("不限")
                    : filterState.MaxVideosToScan.ToString(CultureInfo.InvariantCulture);
            }

            CoverOcrCheck.IsChecked = filterState.EnableCoverOcr;
        }
        finally
        {
            _suppressFilterEvents = false;
        }

        CaptureCurrentFilterState();
    }

    private void ApplyRestoredCheckpointToUi(BilibiliHarvestCheckpoint cp)
    {
        ApplyRestoredFilterStateToUi(cp.FilterState);
        if (cp.PreferencesSnapshot is null && (cp.FilterState.TypeTag is not null || cp.FilterState.MaxSizeBytes.HasValue))
        {
            var legacy = BilibiliCandidatePreferences.Default;
            foreach (var bucket in RankedBuckets)
            {
                var policy = legacy.GetPolicyForBucket(bucket);
                legacy = legacy.WithUpdatedPolicy(bucket, policy with
                {
                    AllowedTypes = cp.FilterState.TypeTag is { Length: > 0 } tag ? [tag] : policy.AllowedTypes,
                    SizeRules = BilibiliCandidatePolicy.AllWallpaperTypes.ToDictionary(t => t, _ => new CandidateSizeRule(null, cp.FilterState.MaxSizeBytes))
                });
            }
            cp = cp with { PreferencesSnapshot = legacy };
        }
        _coordinator.RestoreFromCheckpoint(cp);
        ResetCandidateState();
        foreach (var item in _coordinator.Items) ApplyRowPolicy(item);

        _activeCandidateIndex.Clear();
        foreach (var snap in cp.AnalyzedItems)
        {
            if (snap.ActiveCandidateIndex > 0)
                _activeCandidateIndex[snap.Key] = snap.ActiveCandidateIndex;
        }

        _scanCompletedCleanly = cp.IsComplete;
        var summary = _coordinator.BuildSummary(isDryRunOverride: true);
        _lastSummary = summary;

        var counts = BilibiliTabCounts.FromSummary(summary, _cachedHistoryCount);
        _activeTab = counts.Get(cp.ActiveTab) > 0 ? cp.ActiveTab : PickBestInitialTab(summary);
        _sourcePanelExpanded = false;

        UpdateSourcePanelVisibility();
        UpdateSourceSummaryHeader();
        UpdateTabVisuals();
        UpdateTabCounts(summary);
        RenderActiveTab();
        UpdateFooterSummary(summary);
        ShowRestoreBanner(cp);
        if (!_isScanning && !_isExecuting)
            StartBackgroundCompilationQueue();
    }

    private void CaptureCurrentFilterState()
    {
        _lastFilterState = new BilibiliCheckpointFilterState(
            TypeTag: null,
            MaxSizeBytes: null,
            MaxVideosToScan: ResolveMaxScanCount(),
            EnableCoverOcr: CoverOcrCheck.IsChecked == true);
    }

    private BilibiliHarvestCheckpoint? BuildCheckpointSnapshot(bool isComplete)
    {
        var mode = _mode == HarvestMode.AiBridge
            ? BilibiliCheckpointMode.AiBridge
            : BilibiliCheckpointMode.BuiltIn;
        long accountMid = mode == BilibiliCheckpointMode.AiBridge ? 0 : (_account?.Mid ?? 0);
        if (mode == BilibiliCheckpointMode.BuiltIn && accountMid <= 0)
            return null;

        var items = _coordinator.Items;
        var queue = _coordinator.PendingVideoQueue;
        if (items.Count == 0 && queue.Count == 0)
            return null;

        var analyzed = new BilibiliCheckpointItem[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            int activeIdx = _activeCandidateIndex.TryGetValue(item.Key, out int idx) ? idx : 0;
            analyzed[i] = BilibiliHarvestCheckpointStore.ToSnapshot(item, activeIdx);
        }

        var queueArr = queue as BilibiliVideoItem[] ?? queue.ToArray();
        int totalQueued = Math.Max(queueArr.Length, analyzed.Length);
        int remaining = queueArr.Length > 0
            ? BilibiliHarvestCoordinator.FilterRemainingVideos(queueArr, analyzed.Select(a => a.Key)).Length
            : Math.Max(0, totalQueued - analyzed.Length);
        bool effectiveComplete = isComplete && remaining == 0 && analyzed.Length > 0;

        return new BilibiliHarvestCheckpoint(
            Version: BilibiliHarvestCheckpointStore.CurrentVersion,
            AccountMid: accountMid,
            Mode: mode,
            UpdatedUtc: DateTimeOffset.UtcNow,
            IsComplete: effectiveComplete,
            TotalQueuedVideos: totalQueued,
            CompletedVideoCount: analyzed.Length,
            SelectedSources: _lastSelectedSources,
            FilterState: _lastFilterState,
            ActiveTab: _activeTab,
            PendingVideoQueue: queueArr,
            AnalyzedItems: analyzed,
            PreferencesSnapshot: _coordinator.ActivePreferences,
            CandidatePoolLimitAtScan: BilibiliHarvestCoordinator.MaxRetainedCandidatesPerVideo,
            CandidateDiscoveryVersion: BilibiliHarvestCheckpointStore.CurrentDiscoveryVersion,
            VisualScorerVersion: _coordinator.VisualScorerVersion,
            LegacyMigrationSource: _activeRestoredCheckpoint?.LegacyMigrationSource,
            LastSuccessfulScanUtc: effectiveComplete ? DateTimeOffset.UtcNow : _activeRestoredCheckpoint?.LastSuccessfulScanUtc);
    }

    private void ScheduleBackgroundCheckpointFlush(bool isComplete)
    {
        if (Interlocked.CompareExchange(ref _checkpointFlushInFlight, 1, 0) != 0)
            return;

        Interlocked.Exchange(ref _itemsSinceLastCheckpointFlush, 0);
        Volatile.Write(ref _lastCheckpointFlushTickMs, Environment.TickCount64);

        var snapshot = BuildCheckpointSnapshot(isComplete);
        if (snapshot is null)
        {
            Interlocked.Exchange(ref _checkpointFlushInFlight, 0);
            return;
        }

        long writeEpoch = Interlocked.Increment(ref _checkpointWriteEpoch);
        _ = Task.Run(() =>
        {
            try
            {
                _checkpointStore.Save(snapshot, () => Volatile.Read(ref _checkpointWriteEpoch) == writeEpoch);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Background Bilibili checkpoint flush skipped: {ex.GetType().Name}");
            }
            finally
            {
                Interlocked.Exchange(ref _checkpointFlushInFlight, 0);
            }
        });
    }

    private BilibiliHarvestCheckpoint? PersistCheckpointSync(bool isComplete)
    {
        Interlocked.Exchange(ref _itemsSinceLastCheckpointFlush, 0);
        Volatile.Write(ref _lastCheckpointFlushTickMs, Environment.TickCount64);

        var snapshot = BuildCheckpointSnapshot(isComplete);
        if (snapshot is null)
            return null;

        long writeEpoch = Interlocked.Increment(ref _checkpointWriteEpoch);
        try
        {
            _checkpointStore.Save(snapshot, () => Volatile.Read(ref _checkpointWriteEpoch) == writeEpoch);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Sync Bilibili checkpoint flush skipped: {ex.GetType().Name}");
        }
        return snapshot;
    }

    private void PersistCheckpointNowIfIdle()
    {
        if (_isClosed || _isScanning || _isExecuting) return;
        if (_coordinator.Items.Count == 0 && _coordinator.PendingVideoQueue.Count == 0) return;
        PersistCheckpointSync(_scanCompletedCleanly);
    }

    private void UpdateCheckpointAfterExecution()
    {
        var summary = _coordinator.BuildSummary(isDryRunOverride: false);
        bool allHandled = _scanCompletedCleanly
            && summary.UniqueWorkshopIdsToSubscribe == 0
            && summary.SelectedToCleanupVideoCount == 0
            && !_coordinator.Items.Any(i => i.Bucket == BilibiliHarvestBucket.HighConfidence && !i.SubscribedInSession && !i.CleanedInSession);

        if (allHandled)
        {
            Interlocked.Increment(ref _checkpointWriteEpoch);
            _checkpointStore.Delete();
            _activeRestoredCheckpoint = null;
            if (!_isClosed) HideRestoreBanner();
        }
        else
        {
            PersistCheckpointSync(_scanCompletedCleanly);
        }
    }
}
