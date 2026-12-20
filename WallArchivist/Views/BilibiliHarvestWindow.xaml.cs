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
///   - Virtualized ItemsRepeater + StackLayout with per-row image lifecycle and in-place candidate flipping.
///   - Built-in Official Web QR Scan (DPAPI-protected session) and AI JSON Bridge modes preserved intact.
/// </summary>
public sealed partial class BilibiliHarvestWindow : Window
{
    private enum HarvestMode
    {
        BuiltIn,
        AiBridge
    }

    private sealed record TypePreset(string? Tag, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record SizePreset(long? MaxBytes, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record MaxScanPreset(int Count, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly BilibiliHarvestWindowOptions _options;
    private readonly BilibiliApiClient _apiClient;
    private readonly BilibiliHarvestCoordinator _coordinator;
    private readonly List<CheckBox> _folderCheckBoxes = [];
    private readonly Dictionary<string, int> _activeCandidateIndex = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedFakeLinks = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedCompilations = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedSourceCandidates = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedSearchBars = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedHistoryIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _displayedRowKeys = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<BilibiliHarvestItem> _pendingScanItems = new();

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
    private readonly CancellationTokenSource _windowCts = new();
    private InteractiveTourController? _tourController;
    private TourEntryChrome? _tourChrome;
    private readonly SolidColorBrush _transparentBrush = new(Colors.Transparent);
    private readonly SolidColorBrush _whiteBrush = new(Colors.White);
    private SystemBackdrop? _backdrop;
    private SecondaryThemeSignature? _lastThemeSignature;
    private bool _themeBindingsInitialized;

    // Theme-resolved owned brushes (Astra Section 2.6) — mutated in-place on genuine theme changes
    // so realized rows and XAML chrome never trigger brush detachment or allocation churn.
    private readonly SolidColorBrush _panelBrush = new(Color.FromArgb(204, 20, 27, 38));
    private readonly SolidColorBrush _panelSubtleBrush = new(Color.FromArgb(18, 255, 255, 255));
    private readonly SolidColorBrush _cardBrush = new(Color.FromArgb(204, 20, 27, 38));
    private readonly SolidColorBrush _specStripBrush = new(Color.FromArgb(230, 36, 48, 64));
    private readonly SolidColorBrush _coverFallbackBrush = new(Color.FromArgb(255, 22, 28, 36));
    private readonly SolidColorBrush _badgeOverlayBrush = new(Color.FromArgb(176, 0, 0, 0));
    private readonly SolidColorBrush _textPrimaryBrush = new(Color.FromArgb(255, 245, 247, 251));
    private readonly SolidColorBrush _textSecondaryBrush = new(Color.FromArgb(255, 212, 220, 231));
    private readonly SolidColorBrush _borderHairlineBrush = new(Color.FromArgb(38, 255, 255, 255));
    private readonly SolidColorBrush _tabActiveBgBrush = new(Color.FromArgb(28, 255, 255, 255));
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
        _coordinator = new BilibiliHarvestCoordinator(
            _apiClient,
            _options.Gateway,
            _options.GetRules(),
            _options.CoverOcrAsync,
            new BilibiliHarvestHistoryStore(LocalDataPaths.ProfileDirectory));

        InitializeComponent();
        ConfigureWindowChrome();
        InitializeInteractiveTour();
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

        BatchActionsFlyout.Opening += OnBatchActionsFlyoutOpening;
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
            preferredWidthDip: 1180, preferredHeightDip: 780,
            minWidthDip: 920, minHeightDip: 620);

        _currentCoverSize = BilibiliCompareViewModel.ResolveCoverSize(1180);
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
        if (_isClosed || _tourChrome is null || !Root.IsLoaded || Root.XamlRoot is null)
            return;
        try
        {
            var nonClient = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            var rects = TourChromeHelper.ComputePassthroughRects(
                Root,
                Root.XamlRoot.RasterizationScale,
                _tourChrome.Root);
            nonClient.SetRegionRects(NonClientRegionKind.Passthrough, rects);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        {
            // Ignore transient window teardown or DPI transition errors
        }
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
                Title: UiText.Get("分桶核对结果"),
                Body: UiText.Get("点击任意封面可双图放大对比，翻候选只切换预览。"),
                ResolveTarget: () => TabBarBorder),
            new(
                Id: "bili-execute",
                Title: UiText.Get("确认执行操作"),
                Body: UiText.Get("核对勾选后点击这里，订阅壁纸并移出对应视频。"),
                ResolveTarget: () => ExecuteActionsButton)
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

    private void Root_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isClosed) return;
        UpdateTitleBarPassthroughRects();
        var next = BilibiliCompareViewModel.ResolveCoverSize(e.NewSize.Width);
        if (Math.Abs(next.Width - _currentCoverSize.Width) < 0.5
            && Math.Abs(next.Height - _currentCoverSize.Height) < 0.5)
            return;

        _currentCoverSize = next;
        UpdateRealizedCoverSizes(next);
    }

    private void UpdateTitleBarCaptionColors() =>
        WindowMaterialHelper.ApplyTitleBarColors(this, _textPrimaryBrush.Color);

    private void InitializeFilterPresets()
    {
        _suppressFilterEvents = true;
        try
        {
            TypeFilterCombo.ItemsSource = new[]
            {
                new TypePreset(null, UiText.Get("全部类型")),
                new TypePreset("Scene", UiText.Get("场景 (Scene)")),
                new TypePreset("Video", UiText.Get("视频 (Video)")),
                new TypePreset("Web", UiText.Get("网页 (Web)")),
                new TypePreset("Application", UiText.Get("应用 (App)"))
            };
            TypeFilterCombo.SelectedIndex = 0;

            SizeCapCombo.ItemsSource = new[]
            {
                new SizePreset(null, UiText.Get("不限")),
                new SizePreset(50L * 1024 * 1024, "50 MB"),
                new SizePreset(100L * 1024 * 1024, "100 MB"),
                new SizePreset(200L * 1024 * 1024, "200 MB"),
                new SizePreset(500L * 1024 * 1024, "500 MB"),
                new SizePreset(1024L * 1024 * 1024, "1 GB")
            };
            SizeCapCombo.SelectedIndex = 0;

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
            };
        }
        finally
        {
            _suppressFilterEvents = false;
        }
    }

    private void ApplyLocalizedText()
    {
        WindowTitleText.Text = UiText.Get("B 站收藏导入");

        BuiltInModeLabel.Text = UiText.Get("扫码导入");
        AiBridgeModeLabel.Text = UiText.Get("JSON 导入");

        FilterTypeLabel.Text = UiText.Get("类型");
        FilterSizeLabel.Text = UiText.Get("体积");
        MaxScanLabel.Text = UiText.Get("上限");
        CoverOcrCheck.Content = UiText.Get("识别封面文字");
        ToolTipService.SetToolTip(CoverOcrCheck, UiText.Get("标题无匹配时，识别封面中的工坊 ID 或文字。"));
        ToolTipService.SetToolTip(SizeCapCombo, UiText.Get("可选择预设或直接输入 MB 数值，0 或留空为不限。"));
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

        AutomationProperties.SetName(BuiltInModeButton, BuiltInModeLabel.Text);
        AutomationProperties.SetName(AiBridgeModeButton, AiBridgeModeLabel.Text);
        AutomationProperties.SetName(ImportAiFileButton, UiText.Get("从文件导入 JSON"));
        AutomationProperties.SetName(ToggleSourcePanelButton, UiText.Get("展开或收起来源设置"));
        AutomationProperties.SetName(BatchActionsButton, BatchActionsLabel.Text);
    }

    private static void SetBrushColor(SolidColorBrush brush, Color color)
    {
        if (brush.Color != color)
            brush.Color = color;
    }

    private void ApplyThemeResources()
    {
        var theme = ThemeService.Active;
        var signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme);
        if (_lastThemeSignature == signature)
            return;

        _lastThemeSignature = signature;
        bool light = signature.Material.IsLight;
        bool translucent = signature.Material.Translucent && signature.Material.Finish != WindowFinish.Solid;
        WindowMaterialHelper.Sync(this, Root, ref _backdrop);

        if (!translucent)
        {
            SetBrushColor(_panelBrush, WindowMaterialHelper.ToWinUiColor(signature.SurfaceColor));
            SetBrushColor(_panelSubtleBrush, WindowMaterialHelper.ToWinUiColor(signature.SideColor));
            SetBrushColor(_cardBrush, WindowMaterialHelper.ToWinUiColor(signature.SurfaceColor));
            SetBrushColor(_specStripBrush, WindowMaterialHelper.ToWinUiColor(signature.SideColor));
            SetBrushColor(_coverFallbackBrush, WindowMaterialHelper.ToWinUiColor(signature.SideColor));
            SetBrushColor(_textPrimaryBrush, WindowMaterialHelper.ToWinUiColor(signature.TextPrimaryColor));
            SetBrushColor(_textSecondaryBrush, WindowMaterialHelper.ToWinUiColor(signature.TextSecondaryColor));
            SetBrushColor(_borderHairlineBrush, WindowMaterialHelper.ToWinUiColor(signature.BorderColor));
            SetBrushColor(_tabActiveBgBrush, WindowMaterialHelper.ToWinUiColor(signature.SelectionColor));
        }
        else if (light)
        {
            SetBrushColor(_panelBrush, Color.FromArgb(230, 247, 249, 252));
            SetBrushColor(_panelSubtleBrush, Color.FromArgb(196, 236, 241, 247));
            SetBrushColor(_cardBrush, Color.FromArgb(235, 247, 249, 252));
            SetBrushColor(_specStripBrush, Color.FromArgb(242, 230, 236, 244));
            SetBrushColor(_coverFallbackBrush, Color.FromArgb(255, 224, 230, 238));
            SetBrushColor(_textPrimaryBrush, Color.FromArgb(255, 20, 27, 38));
            SetBrushColor(_textSecondaryBrush, Color.FromArgb(255, 59, 72, 90));
            SetBrushColor(_borderHairlineBrush, Color.FromArgb(36, 20, 27, 38));
            SetBrushColor(_tabActiveBgBrush, Color.FromArgb(30, 20, 27, 38));
        }
        else
        {
            // Dark glass values from Astra Section 2.6
            SetBrushColor(_panelBrush, Color.FromArgb(204, 20, 27, 38));
            SetBrushColor(_panelSubtleBrush, Color.FromArgb(18, 255, 255, 255));
            SetBrushColor(_cardBrush, Color.FromArgb(204, 20, 27, 38));
            SetBrushColor(_specStripBrush, Color.FromArgb(230, 36, 48, 64));
            SetBrushColor(_coverFallbackBrush, Color.FromArgb(255, 22, 28, 36));
            SetBrushColor(_textPrimaryBrush, Color.FromArgb(255, 245, 247, 251));
            SetBrushColor(_textSecondaryBrush, Color.FromArgb(255, 212, 220, 231));
            SetBrushColor(_borderHairlineBrush, Color.FromArgb(38, 255, 255, 255));
            SetBrushColor(_tabActiveBgBrush, Color.FromArgb(28, 255, 255, 255));
        }

        SetBrushColor(_tabAccentLineBrush, WindowMaterialHelper.ToWinUiColor(signature.PrimaryColor));
        SetBrushColor(_dotExactBrush, light ? Color.FromArgb(255, 22, 163, 74) : Color.FromArgb(255, 101, 215, 164));
        SetBrushColor(_dotPendingBrush, light ? Color.FromArgb(255, 217, 119, 6) : Color.FromArgb(255, 255, 198, 107));
        SetBrushColor(_dotConflictBrush, light ? Color.FromArgb(255, 220, 38, 38) : Color.FromArgb(255, 255, 137, 137));

        if (!_themeBindingsInitialized)
        {
            _themeBindingsInitialized = true;
            WindowTitleText.Foreground = _textPrimaryBrush;
            TopPanelCard.Background = _panelBrush;
            TopPanelCard.BorderBrush = _borderHairlineBrush;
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
            FooterCard.BorderBrush = _borderHairlineBrush;

            SourceSummaryText.Foreground = _textPrimaryBrush;
            ToggleSourceChevron.Foreground = _textSecondaryBrush;
            ProgressStatusText.Foreground = _textSecondaryBrush;
            FilterTypeLabel.Foreground = _textSecondaryBrush;
            FilterSizeLabel.Foreground = _textSecondaryBrush;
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
        }

        UpdateTitleBarCaptionColors();
        _tourChrome?.UpdateTheme(_textPrimaryBrush.Color, _tabAccentLineBrush);
        UpdateModeVisuals();
        UpdateTabVisuals();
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
        SourceDetailPanel.Visibility = _sourcePanelExpanded ? Visibility.Visible : Visibility.Collapsed;
        ToggleSourceChevron.Glyph = _sourcePanelExpanded ? "\uE70E" : "\uE70D";
        CompactRescanButton.Visibility = !_sourcePanelExpanded && !_isScanning && !_isExecuting && _account is { IsLoggedIn: true }
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdateSourceSummaryHeader()
    {
        bool includeWatchLater = _watchLaterCheck?.IsChecked ?? true;
        var selectedFolders = _folderCheckBoxes
            .Where(cb => cb.IsChecked == true && cb.Tag is BilibiliFavoriteFolder)
            .Select(cb => ((BilibiliFavoriteFolder)cb.Tag).Title)
            .ToArray();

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
            summary = raw.Summary == "未选择来源" ? UiText.Get("未选择来源") : raw.Summary;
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
        TypeFilterCombo.IsEnabled = enabled;
        SizeCapCombo.IsEnabled = enabled;
        MaxScanCombo.IsEnabled = enabled;
        CoverOcrCheck.IsEnabled = enabled;
        RefreshSourcesButton.IsEnabled = enabled;
        LogoutButton.IsEnabled = enabled;
        StartScanButton.IsEnabled = enabled;
        ImportAiClipboardButton.IsEnabled = enabled;
        ImportAiFileButton.IsEnabled = enabled;
        CompactRescanButton.IsEnabled = enabled;
        if (_watchLaterCheck is not null) _watchLaterCheck.IsEnabled = enabled;
        foreach (var cb in _folderCheckBoxes)
            cb.IsEnabled = enabled;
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

    private long? ResolveSizeCapBytes()
    {
        string raw = SizeCapCombo.Text?.Trim() ?? "";
        if (TryParseSizeCapText(raw, out long? parsed))
            return parsed;
        if (SizeCapCombo.SelectedItem is SizePreset preset)
            return preset.MaxBytes;
        return null;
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

    private static bool TryParseSizeCapText(string raw, out long? maxBytes)
    {
        maxBytes = null;
        if (string.IsNullOrWhiteSpace(raw)
            || string.Equals(raw, "0", StringComparison.Ordinal)
            || string.Equals(raw, "不限", StringComparison.OrdinalIgnoreCase)
            || string.Equals(raw, "不限体积", StringComparison.OrdinalIgnoreCase)
            || string.Equals(raw, "Unlimited", StringComparison.OrdinalIgnoreCase))
        {
            maxBytes = null;
            return true;
        }

        string cleaned = raw.Replace("≤", "", StringComparison.Ordinal).Replace("<=", "", StringComparison.Ordinal).Trim();
        double multiplier = 1024d * 1024d;
        if (cleaned.EndsWith("GB", StringComparison.OrdinalIgnoreCase))
        {
            multiplier = 1024d * 1024d * 1024d;
            cleaned = cleaned[..^2].Trim();
        }
        else if (cleaned.EndsWith("MB", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned[..^2].Trim();
        }
        else if (cleaned.EndsWith("KB", StringComparison.OrdinalIgnoreCase))
        {
            multiplier = 1024d;
            cleaned = cleaned[..^2].Trim();
        }

        if (double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out double num) && num >= 0)
        {
            maxBytes = num == 0 ? null : (long)Math.Round(num * multiplier);
            return true;
        }
        return false;
    }

    private WorkshopCandidateFilter BuildActiveCandidateFilter()
    {
        var type = (TypeFilterCombo.SelectedItem as TypePreset)?.Tag;
        var maxBytes = ResolveSizeCapBytes();
        HashSet<string>? types = string.IsNullOrWhiteSpace(type)
            ? null
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase) { type };
        return new WorkshopCandidateFilter(types, maxBytes);
    }

    private BilibiliHarvestOptions BuildHarvestOptions(bool isDryRun = true)
    {
        int maxScan = ResolveMaxScanCount();
        return new BilibiliHarvestOptions(
            IsDryRun: isDryRun,
            FetchDetailsAndPinnedComments: true,
            EnableCoverOcrFallback: CoverOcrCheck.IsChecked == true,
            MaxCandidatesPerVideo: 3,
            MaxVideosToScan: maxScan,
            Sort: WorkshopSearchSort.Relevance,
            RatingFilter: WallpaperRatingFilter.All,
            CandidateFilter: BuildActiveCandidateFilter());
    }

    private void FilterPreset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressFilterEvents || _isClosed) return;
        if (ReferenceEquals(sender, SizeCapCombo) && SizeCapCombo.SelectedItem is SizePreset preset)
        {
            _suppressFilterEvents = true;
            SizeCapCombo.Text = preset.Label;
            _suppressFilterEvents = false;
        }
        ApplyActiveCandidateFilter();
    }

    private void SizeCapCombo_TextSubmitted(ComboBox sender, ComboBoxTextSubmittedEventArgs args)
    {
        if (_isClosed) return;
        if (!TryParseSizeCapText(args.Text?.Trim() ?? "", out long? maxBytes))
        {
            args.Handled = true;
            return;
        }
        _suppressFilterEvents = true;
        sender.SelectedIndex = -1;
        sender.Text = maxBytes is null ? UiText.Get("不限") : FormatSizeCapLabel(maxBytes.Value);
        _suppressFilterEvents = false;
        args.Handled = true;
        ApplyActiveCandidateFilter();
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
    }

    private static string FormatSizeCapLabel(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024 && bytes % (1024L * 1024 * 1024) == 0)
            return $"{bytes / (1024L * 1024 * 1024)} GB";
        return $"{Math.Max(1L, (long)Math.Round(bytes / (1024d * 1024d)))} MB";
    }

    private void ApplyActiveCandidateFilter()
    {
        _coordinator.SetCandidateFilter(BuildActiveCandidateFilter());
        var summary = _coordinator.BuildSummary(isDryRunOverride: true);
        _lastSummary = summary;
        UpdateTabCounts(summary);
        UpdateFooterSummary(summary);
        RefreshRealizedRowSelections();
    }

    private async Task InitializeSessionOrQrAsync()
    {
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
    }

    private async Task LoadAccountAvatarAsync(string avatarUrl)
    {
        if (_isClosed || string.IsNullOrWhiteSpace(avatarUrl)) return;
        try
        {
            byte[]? bytes = await _apiClient.DownloadCoverBytesAsync(avatarUrl, _windowCts.Token);
            if (_isClosed || bytes is not { Length: > 0 }) return;
            using var ms = new MemoryStream(bytes, writable: false);
            using var ras = ms.AsRandomAccessStream();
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

        var wrap = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        _watchLaterCheck = new CheckBox
        {
            Content = UiText.Get("稍后再看"),
            IsChecked = true,
            MinWidth = 0,
            FontSize = 12.5
        };
        _watchLaterCheck.Click += (_, _) => UpdateSourceSummaryHeader();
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
                IsChecked = looksWallpaper,
                MinWidth = 0,
                FontSize = 12,
                Tag = folder
            };
            cb.Click += (_, _) => UpdateSourceSummaryHeader();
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

    private void CompactRescanButton_Click(object sender, RoutedEventArgs e) =>
        StartScanButton_Click(sender, e);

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
        int epoch = BeginScanUi();
        var progress = new Progress<string>(msg =>
        {
            if (!_isClosed && epoch == _scanEpoch)
            {
                _latestProgressMessage = msg;
                ProgressStatusText.Text = msg;
            }
        });

        var scanToken = _scanCts!.Token;
        try
        {
            var summary = await _coordinator.ScanSelectedSourcesAsync(
                includeWatchLater,
                selectedFolders,
                BuildHarvestOptions(isDryRun: true),
                progress,
                onItemUpdated: item => EnqueueScannedItem(item, epoch),
                scanToken);

            if (_isClosed || epoch != _scanEpoch) return;
            FlushPendingScanItems();
            _lastSummary = summary;
            if (!_userSwitchedTab)
                _activeTab = PickBestInitialTab(summary);
            UiSoundService.Shared.Play(UiSoundCue.Confirm);
            UpdateTabVisuals();
            UpdateTabCounts(summary);
            RenderActiveTab();
            UpdateFooterSummary(summary);
            ProgressStatusText.Text = UiText.Format($"扫描完成 · 共 {summary.TotalScanned} 条");
        }
        catch (OperationCanceledException) when (scanToken.IsCancellationRequested || _isClosed)
        {
            if (!_isClosed && epoch == _scanEpoch)
            {
                FlushPendingScanItems();
                var summary = _coordinator.BuildSummary(isDryRunOverride: true);
                _lastSummary = summary;
                UpdateTabCounts(summary);
                RenderActiveTab();
                UpdateFooterSummary(summary);
                ProgressStatusText.Text = UiText.Format($"已取消扫描 · 已分析 {summary.TotalScanned} 条");
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed && epoch == _scanEpoch)
            {
                FlushPendingScanItems();
                var summary = _coordinator.BuildSummary(isDryRunOverride: true);
                _lastSummary = summary;
                UpdateTabCounts(summary);
                UpdateFooterSummary(summary);
                _options.ShowToast(UiText.Get("扫描出错"), ex.Message);
            }
        }
        finally
        {
            if (epoch == _scanEpoch)
                EndScanUi();
        }
    }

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

    private int BeginScanUi()
    {
        CancelScan();
        _scanCts = new CancellationTokenSource();
        int epoch = Interlocked.Increment(ref _scanEpoch);
        _isScanning = true;
        _userSwitchedTab = false;
        Volatile.Write(ref _lastLiveProgressTickMs, 0);
        Interlocked.Exchange(ref _liveProgressQueued, 0);

        while (_pendingScanItems.TryDequeue(out _)) { }
        _activeCandidateIndex.Clear();
        _expandedFakeLinks.Clear();
        _expandedCompilations.Clear();
        _expandedSourceCandidates.Clear();
        _expandedSearchBars.Clear();
        ClearDisplayedRows();
        EmptyStateTitle.Text = UiText.Get("正在扫描…");
        EmptyStateSubtitle.Text = UiText.Get("该分类下暂未发现条目，扫描结果会实时追加到这里。");

        // Auto-collapse source details when scan starts so 5-6 cards are visible immediately
        _sourcePanelExpanded = false;
        UpdateSourcePanelVisibility();

        _latestProgressMessage = UiText.Get("正在准备扫描…");
        ProgressStatusText.Text = _latestProgressMessage;
        ScanProgressBar.Visibility = Visibility.Visible;
        ScanProgressBar.IsIndeterminate = true;
        ScanProgressBar.Minimum = 0;
        ScanProgressBar.Maximum = 100;
        ScanProgressBar.Value = 0;
        CancelScanButton.Visibility = Visibility.Visible;
        CancelScanButton.IsEnabled = true;

        var emptySummary = new BilibiliHarvestAnalysisSummary(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, true);
        _lastSummary = emptySummary;
        UpdateTabCounts(emptySummary);
        UpdateFooterSummary(emptySummary);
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
        _pendingScanItems.Enqueue(item);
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
        if (_scanCts is not null)
        {
            try { _scanCts.Cancel(); } catch (ObjectDisposedException) { }
            _scanCts.Dispose();
            _scanCts = null;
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
        int epoch = BeginScanUi();
        var progress = new Progress<string>(msg =>
        {
            if (!_isClosed && epoch == _scanEpoch)
            {
                _latestProgressMessage = msg;
                ProgressStatusText.Text = msg;
            }
        });

        var scanToken = _scanCts!.Token;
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
            _lastSummary = summary;
            if (!_userSwitchedTab)
                _activeTab = PickBestInitialTab(summary);
            UiSoundService.Shared.Play(UiSoundCue.Confirm);
            UpdateTabVisuals();
            UpdateTabCounts(summary);
            RenderActiveTab();
            UpdateFooterSummary(summary);
            ProgressStatusText.Text = UiText.Format($"导入完成 · 共 {summary.TotalScanned} 条");

            if (importInfo.Warnings.Length > 0)
                _options.ShowToast(UiText.Get("AI 结果已核验导入"), string.Join("；", importInfo.Warnings.Take(2)));
        }
        catch (OperationCanceledException) when (scanToken.IsCancellationRequested || _isClosed)
        {
            if (!_isClosed && epoch == _scanEpoch)
            {
                FlushPendingScanItems();
                var summary = _coordinator.BuildSummary(isDryRunOverride: true);
                _lastSummary = summary;
                UpdateTabCounts(summary);
                RenderActiveTab();
                UpdateFooterSummary(summary);
                ProgressStatusText.Text = UiText.Format($"已取消导入 · 已分析 {summary.TotalScanned} 条");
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
                EndScanUi();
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
                    _windowCts.Token);

                if (_isClosed) return;
                UiSoundService.Shared.Play(UiSoundCue.Confirm);

                int subCount = execResult.SubscribeResult.Succeeded
                    .Union(execResult.SubscribeResult.DownloadTriggered)
                    .Count();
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

                if (subCount > 0)
                    await _options.OnSubscribedRefreshAsync(CancellationToken.None);
            }
            catch (OperationCanceledException) when (_windowCts.IsCancellationRequested || _isClosed) { }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!_isClosed)
                    _options.ShowToast(UiText.Get("执行出错"), ex.Message);
            }
            finally
            {
                _isExecuting = false;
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
        try { _apiClient.Dispose(); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
        try { _windowCts.Dispose(); } catch (ObjectDisposedException) { }
    }

    private void Window_Closed(object sender, WindowEventArgs args)
    {
        _isClosed = true;
        try { _windowCts.Cancel(); } catch (ObjectDisposedException) { }
        StopQrPolling();
        CancelScan();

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
        TitleBarTourHost.SizeChanged -= TitleBarTourHost_SizeChanged;
        BatchActionsFlyout.Opening -= OnBatchActionsFlyoutOpening;
        ThemeService.Active.ThemeChanged -= OnThemeChanged;

        if (_isExecuting)
        {
            _disposeDeferredUntilExecutionEnds = true;
        }
        else
        {
            DisposeCoordinatorAndClients();
        }
    }
}
