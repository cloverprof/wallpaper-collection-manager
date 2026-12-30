using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Classification;
using WallArchivist.Services;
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
/// Bilibili Wallpaper Harvester Workbench V3:
/// Full-width Master-Detail window with fixed 9-slot gentle-arc wheel, zero-pagination responsive
/// right single-video workspace, bounded decoded bitmap cache, Space quick-compare overlay,
/// per-entry compilation version switcher, and largest-first pending-space drawer.
/// </summary>
public sealed partial class BilibiliHarvestWindow : Window
{
    private enum HarvestMode { BuiltIn, AiBridge }

    private sealed record MaxScanPreset(int Count, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly BilibiliHarvestWindowOptions _options;
    private readonly BilibiliApiClient _apiClient;
    private readonly BilibiliHarvestCoordinator _coordinator;
    private readonly BilibiliHarvestCheckpointStore _checkpointStore;
    private readonly WorkshopAuthorResolver _authors;
    private readonly CancellationTokenSource _windowCts = new();

    private BilibiliTabKey _activeTab = BilibiliTabKey.HighConfidence;
    private BilibiliHarvestAnalysisSummary? _lastSummary;
    private BilibiliHarvestCheckpoint? _activeRestoredCheckpoint;
    private BilibiliCheckpointSources _lastSelectedSources = new(true, [], []);
    private BilibiliCheckpointSources? _activeScannedSources;
    private BilibiliCheckpointFilterState _lastFilterState = new(null, null, 0, true);
    private HarvestMode _mode = HarvestMode.BuiltIn;
    private int _cachedHistoryCount;
    private bool _sourcePanelExpanded = true;
    private bool _userSwitchedTab;
    private bool _scanCompletedCleanly;
    private bool _isScanning;
    private bool _isExecuting;
    private bool _isDialogOpen;
    private bool _disposeDeferredUntilExecutionEnds;
    private bool _isClosed;
    private bool _isHidden;
    private bool _pendingRefreshOnShow;
    private bool _allowRealClose;
    private bool _suppressFilterEvents;

    internal bool IsHidden => _isHidden;
    internal event Action? HiddenForReuse;
    private int _layoutSyncQueued;
    private bool _narrowRailAutoCollapsed;
    private bool _narrowRailUserPinnedOpen;
    private BilibiliV3WindowMetrics _currentMetrics = BilibiliComparisonLayout.ComputeV3WindowMetrics(1600, 900);

    private bool IsRailCollapsedForNarrowWidth() => _narrowRailAutoCollapsed && !_narrowRailUserPinnedOpen;

    private void NarrowRailToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_narrowRailAutoCollapsed) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _narrowRailUserPinnedOpen = !_narrowRailUserPinnedOpen;
        ApplyWindowMetrics(force: true);
    }

    private InteractiveTourController? _tourController;
    private TourEntryChrome? _tourChrome;

    private const string TaskbarAppUserModelId = "WallArchivist.BilibiliHarvest";
    private const ushort VtEmpty = 0;
    private const ushort VtLpWStr = 31;
    private static readonly Guid IidPropertyStore = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
    private static readonly PropertyKey AppUserModelIdKey = new()
    {
        FormatId = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"),
        PropertyId = 5
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public uint PropertyId;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public nint Ptr;
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PropertyKey pkey);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant pv);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant pv);
        [PreserveSig] int Commit();
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(
        nint hwnd,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IPropertyStore propertyStore);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);

    private static void ApplyWindowAppUserModelId(nint hwnd, string? appUserModelId)
    {
        if (hwnd == 0) return;
        IPropertyStore? store = null;
        PropVariant pv = default;
        try
        {
            var iid = IidPropertyStore;
            if (SHGetPropertyStoreForWindow(hwnd, ref iid, out store) < 0 || store is null)
                return;

            if (string.IsNullOrEmpty(appUserModelId))
            {
                pv.Vt = VtEmpty;
            }
            else
            {
                pv.Vt = VtLpWStr;
                pv.Ptr = Marshal.StringToCoTaskMemUni(appUserModelId);
            }

            var key = AppUserModelIdKey;
            if (store.SetValue(ref key, ref pv) >= 0)
                _ = store.Commit();
        }
        catch (Exception ex) when (ex is COMException or DllNotFoundException or EntryPointNotFoundException)
        {
            // Non-fatal fallback: window remains usable under the default process taskbar group.
        }
        finally
        {
            try { _ = PropVariantClear(ref pv); }
            catch (Exception ex) when (ex is COMException or DllNotFoundException) { }
            if (store is not null)
                _ = Marshal.ReleaseComObject(store);
        }
    }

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
        InitializeImagePipeline();
        InitializeRestoreBanner();
        InitializeFilterPresets();
        InitializeNavigation();
        InitializeWheel();
        InitializeWorkspace();
        InitializeCandidateToolbar();
        InitializeInspector();
        InitializeSpaceDrawer();
        InitializeMenus();
        ApplyLocalizedText();
        ApplyThemeResources();
        RefreshHistoryCountCache();
        UpdateSourcePanelVisibility();
        UpdateSourceSummaryHeader();
        UpdateModeVisuals();
        RefreshAllViews();

        Root.PreviewKeyDown += Root_PreviewKeyDown;
        Root.Loaded += Root_Loaded;
        Root.SizeChanged += Root_SizeChanged;
        WheelRoot.SizeChanged += OnWheelRootSizeChanged;
        CandidateScrollViewer.SizeChanged += OnCandidateViewportSizeChanged;
        TitleBarTourHost.SizeChanged += TitleBarTourHost_SizeChanged;
        ThemeService.Active.ThemeChanged += OnThemeChanged;
        AppWindow.Closing += OnAppWindowClosing;
        Closed += Window_Closed;

        _ = InitializeSessionOrQrAsync();
    }

    private void ConfigureWindowChrome()
    {
        Title = UiText.Get("B 站收藏导入");
        var owner = App.Current.MainWindow;
        var hwnd = WindowNative.GetWindowHandle(this);

        var presenter = OverlappedPresenter.Create();
        presenter.IsMinimizable = true;
        presenter.IsMaximizable = true;
        presenter.IsResizable = true;
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = true;

        WindowMaterialHelper.ApplySharedIcon(this, App.AppIconPath);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarArea);
        // Separate taskbar identity without Win32 owner binding so both windows minimize/restore independently.
        ApplyWindowAppUserModelId(hwnd, TaskbarAppUserModelId);

        WindowMaterialHelper.PositionSecondaryWindow(
            this, owner,
            preferredWidthDip: 1600, preferredHeightDip: 900,
            minWidthDip: 960, minHeightDip: 640);
        presenter.Maximize();
    }

    private void InitializeInteractiveTour()
    {
        _tourController = new InteractiveTourController(
            Root,
            tourId: "bilibili-import",
            profileDirectory: LocalDataPaths.ProfileDirectory,
            options: new InteractiveTourOptions(CaptionTopClearance: 48.0));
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
        if (_isClosed || _isHidden) return;
        ApplyWindowMetrics(force: true);
        UpdateTitleBarPassthroughRects();
        _tourChrome?.ScheduleFirstVisitHintIfUnseen();
    }

    private void TitleBarTourHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isClosed || _isHidden) return;
        UpdateTitleBarPassthroughRects();
    }

    private void Root_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isClosed || _isHidden) return;
        ScheduleLayoutSync();
    }

    private void ScheduleLayoutSync()
    {
        if (_isClosed || _isHidden || Interlocked.Exchange(ref _layoutSyncQueued, 1) != 0)
            return;
        bool queued = false;
        try
        {
            queued = DispatcherQueue.TryEnqueue(() =>
            {
                Interlocked.Exchange(ref _layoutSyncQueued, 0);
                if (_isClosed || _isHidden) return;
                try
                {
                    ApplyWindowMetrics(force: false);
                    UpdateTitleBarPassthroughRects();
                }
                catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
            });
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException)
        {
            queued = false;
        }
        if (!queued)
            Interlocked.Exchange(ref _layoutSyncQueued, 0);
    }

    private void ApplyWindowMetrics(bool force)
    {
        double w = Root.ActualWidth > 0 ? Root.ActualWidth : 1600;
        double h = Root.ActualHeight > 0 ? Root.ActualHeight : 900;
        bool narrow = BilibiliComparisonLayout.ShouldCollapseRailAtWidth(w);
        bool narrowChanged = narrow != _narrowRailAutoCollapsed;
        _narrowRailAutoCollapsed = narrow;
        if (!narrow) _narrowRailUserPinnedOpen = false;
        bool railCollapsed = IsRailCollapsedForNarrowWidth();

        var next = BilibiliComparisonLayout.ComputeV3WindowMetrics(w, h);
        bool railChanged = force || narrowChanged || Math.Abs(next.RailWidth - _currentMetrics.RailWidth) >= 1.0;
        bool sizeChanged = force
            || narrowChanged
            || Math.Abs(next.WorkspaceWidth - _currentMetrics.WorkspaceWidth) >= 2.0
            || Math.Abs(next.AvailableHeight - _currentMetrics.AvailableHeight) >= 2.0;
        _currentMetrics = next;

        if (railChanged)
        {
            RailColumn.Width = railCollapsed ? new GridLength(0) : new GridLength(next.RailWidth);
            BodyGapColumn.Width = railCollapsed ? new GridLength(0) : new GridLength(BilibiliComparisonLayout.V3RailWorkspaceGap);
            NarrowRailToggleButton.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
            UpdateProgressiveChromeVisibility();
            UpdateBucketLabelDensity(next.RailWidth < 345);
            UpdateWheelSlotGeometry();
            UpdateExecutionBar();
            UpdateTitleBarPassthroughRects();
        }
        if (sizeChanged)
        {
            UpdateSourceHeaderMetrics(next);
            UpdateSourceOverlayBounds();
            ArrangeCandidateGrid(force: false);
            UpdateSpaceDrawerBounds();
            if (_isInspectorOpen) UpdateInspectorLayout();
        }
    }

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
                CompactRescanButton,
                CancelScanButton
            };
            if (NarrowRailToggleButton.Visibility == Visibility.Visible)
                interactive.Add(NarrowRailToggleButton);
            if (_tourChrome is not null)
                interactive.Add(_tourChrome.Root);
            var rects = TourChromeHelper.ComputePassthroughRects(
                Root, Root.XamlRoot.RasterizationScale, interactive.ToArray());
            nonClient.SetRegionRects(NonClientRegionKind.Passthrough, rects);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException) { }
    }

    private void StartInteractiveTour()
    {
        if (_isClosed || _tourController is null) return;
        _tourChrome?.DismissHint(markSeen: true);
        var steps = new InteractiveTourStep[]
        {
            new("bili-source", UiText.Get("选择扫描来源"), UiText.Get("扫码后勾选稍后再看或收藏夹，扫描只读不删。"), () => ToggleSourcePanelButton),
            new("bili-wheel", UiText.Get("滚轮切换视频"), UiText.Get("用滚轮或上下方向键切换左侧视频，右侧始终只展示当前视频。"), () => LeftRailBorder.Visibility == Visibility.Visible ? WheelRoot : TopSummaryBar),
            new("bili-compare", UiText.Get("按空格放大对比"), UiText.Get("按空格快速放大比较原封面与工坊候选，再按空格或 Esc 返回。"), () => WorkspaceBorder.Visibility == Visibility.Visible ? WorkspaceToolbarHost : EmptyStatePanel),
            new("bili-execute", UiText.Get("查看并执行"), UiText.Get("点击底部总体积可展开明细清单，确认后订阅并移出。"), () => LeftRailBorder.Visibility == Visibility.Visible ? RailExecutionDock : TopPanelCard)
        };
        _tourController.Start(steps);
    }

    private void InitializeMenus()
    {
        var restoreMenu = UiFlyouts.CreateMenu();
        restoreMenu.Opening += OnRestoreStatusFlyoutOpening;
        RestoreStatusButton.Flyout = restoreMenu;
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
        OnboardingSkeletonCaption.Text = UiText.Get("扫码后这里会列出收藏夹封面");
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
        RailEmptySelectionText.Text = UiText.Get("尚未选择");
        ExecuteActionsLabel.Text = UiText.Get("开始订阅");
        FloatingPillExecuteLabel.Text = UiText.Get("开始订阅");
        RailSearchBox.PlaceholderText = UiText.Get("搜索本组视频");
        ToolTipService.SetToolTip(FooterUndoButton, UiText.Get("撤销上一步操作 (Ctrl+Z)"));
        AutomationProperties.SetName(FooterUndoButton, UiText.Get("撤销"));
        ToolTipService.SetToolTip(ToggleSourcePanelButton, UiText.Get("展开或收起来源与扫描设置"));
        ToolTipService.SetToolTip(CloseSourceDrawerButton, UiText.Get("关闭来源设置"));
        ToolTipService.SetToolTip(BuiltInModeButton, UiText.Get("扫码登录 B 站并直接扫描稍后再看或收藏夹。"));
        ToolTipService.SetToolTip(AiBridgeModeButton, UiText.Get("免登录导出待分析清单，配合外部 AI 返回结果导入。"));
        AutomationProperties.SetName(BuiltInModeButton, BuiltInModeLabel.Text);
        AutomationProperties.SetName(AiBridgeModeButton, AiBridgeModeLabel.Text);
        AutomationProperties.SetName(ImportAiFileButton, UiText.Get("从文件导入 JSON"));
        AutomationProperties.SetName(ToggleSourcePanelButton, UiText.Get("展开或收起来源设置"));
        string narrowRailTip = UiText.Get("展开或收起左侧视频列表");
        ToolTipService.SetToolTip(NarrowRailToggleButton, narrowRailTip);
        AutomationProperties.SetName(NarrowRailToggleButton, narrowRailTip);
        UpdateBucketLabels();
    }

    private bool HasActiveWorkbenchContent() =>
        _coordinator.Items.Count > 0
        || _isScanning
        || _activeRestoredCheckpoint is not null
        || _cachedHistoryCount > 0
        || _activeTab == BilibiliTabKey.History;

    private void UpdateProgressiveChromeVisibility()
    {
        bool show = HasActiveWorkbenchContent();
        var railVis = show && !_isInspectorOpen && !IsRailCollapsedForNarrowWidth() ? Visibility.Visible : Visibility.Collapsed;
        var wsVis = show && !_isInspectorOpen ? Visibility.Visible : Visibility.Collapsed;
        var emptyVis = show ? Visibility.Collapsed : Visibility.Visible;
        if (LeftRailBorder.Visibility != railVis) LeftRailBorder.Visibility = railVis;
        if (WorkspaceBorder.Visibility != wsVis) WorkspaceBorder.Visibility = wsVis;
        if (EmptyStatePanel.Visibility != emptyVis) EmptyStatePanel.Visibility = emptyVis;
        if (!show)
        {
            FloatingExecutionPill.Visibility = Visibility.Collapsed;
            EmptyStateTitle.Text = UiText.Get("暂无扫描结果");
            EmptyStateSubtitle.Text = UiText.Get("扫码登录后选择来源开始扫描，或切换到“JSON 导入”。");
            EmptyStateQrButton.Content = UiText.Get("扫码登录 / 选择来源");
            EmptyStateAiButton.Content = UiText.Get("免登录 JSON 导入");
        }
        UpdateSourceOverlayBounds();
    }

    private void RefreshAllViews(bool preserveSelection = true)
    {
        if (_isClosed) return;
        if (_isHidden)
        {
            _pendingRefreshOnShow = true;
            return;
        }

        var summary = _coordinator.BuildSummary(isDryRunOverride: true);
        _lastSummary = summary;
        UpdateProgressiveChromeVisibility();
        UpdateBucketCounts(summary);
        RebuildCurrentBucketList(preserveSelection);
        UpdateExecutionBar();
        if (_isSpaceDrawerOpen) RefreshSpaceDrawerItems();
    }

    private async Task<ContentDialogResult?> TryShowDialogAsync(ContentDialog dialog)
    {
        if (_isClosed || _isDialogOpen || Root.XamlRoot is null) return null;
        _isDialogOpen = true;
        try
        {
            dialog.XamlRoot = Root.XamlRoot;
            dialog.RequestedTheme = Root.ActualTheme;
            return await dialog.ShowAsync();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            _isDialogOpen = false;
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

    internal void ShowAndRefresh()
    {
        if (_isClosed) return;
        if (!_isHidden)
        {
            WindowMaterialHelper.BringToFront(this);
            return;
        }

        _isHidden = false;
        bool needsDeferredRefresh = _pendingRefreshOnShow;
        _pendingRefreshOnShow = false;
        MemoryTrimHelper.RegisterWindowOpened();
        ApplyThemeResources();
        if (needsDeferredRefresh)
        {
            if (_activeRestoredCheckpoint is { IsComplete: false })
                ShowRestoreBanner(_activeRestoredCheckpoint);
            else if (_activeRestoredCheckpoint is not null)
                UpdateRestoreBannerVisuals(_activeRestoredCheckpoint);
            UpdateBucketVisuals();
            RefreshAllViews(preserveSelection: true);
            UpdateSourceSummaryHeader();
            UpdateSourcePanelVisibility();
            UpdateExecutionBar();
        }
        else if (_coordinator.Items.Count > 0)
            RebuildCurrentBucketList(preserveSelection: true);
        else if (_account is not { IsLoggedIn: true })
            _ = InitializeSessionOrQrAsync();
        if (_account is { IsLoggedIn: true } acc && AccountAvatarImage.Source is null && !string.IsNullOrWhiteSpace(acc.AvatarUrl))
            _ = LoadAccountAvatarAsync(acc.AvatarUrl);
        AppWindow.Show();
        WindowMaterialHelper.BringToFront(this);
    }

    private void HideForReuse()
    {
        if (_isClosed || _isHidden) return;
        bool wasScanning = _isScanning;
        int completedCount = _coordinator.CurrentScanCompleted;
        int totalCount = _coordinator.CurrentScanTotal;

        _isHidden = true;
        StopQrPolling();
        CancelExecution();
        CancelBackgroundCompilationQueue();
        CancelBatchLookup();
        CancelRescore();
        CancelRestoreBackfill();
        CancelLoadedCoverAutoScore();
        CancelScan();
        StopDownloadTracking();
        _authors.CancelPending();
        StopPulseTimerForHide();
        StopImageTimersForHide();
        StopWheelTimersForHide();
        ClearWheelSlotImagesForHide();
        _chromeTextShadowHelper?.Clear();
        ClearDrawerThumbs();
        _wsSourceCover?.ClearAll();
        CloseInspector();
        ReleaseActiveCards();
        ReleaseCompilationSlots();
        DetachActiveCandidateGridHandlers();
        ClearDecodedImagesForHide();

        try
        {
            PersistRememberedScanOptionsCore(ignoreClosed: true);
            if (_coordinator.Items.Count > 0 || _coordinator.PendingVideoQueue.Count > 0)
                PersistCheckpointSync(isComplete: !wasScanning && _scanCompletedCleanly);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }

        if (wasScanning && (completedCount > 0 || totalCount > 0))
        {
            int displayTotal = Math.Max(totalCount, completedCount);
            _options.ShowToast(
                UiText.Get("B 站扫描已暂停"),
                UiText.Format($"已保存进度（已完成 {completedCount}/{displayTotal} 条），下次打开可继续。"));
        }

        try { QrCodeImage.Source = null; } catch (Exception) { }
        try { AccountAvatarImage.Source = null; } catch (Exception) { }
        WindowMaterialHelper.SuspendForHide(this);
        _lastThemeSignature = null;
        try { AppWindow.Hide(); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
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

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (args.Cancel) return;
        if (!_allowRealClose)
        {
            args.Cancel = true;
            HideForReuse();
            return;
        }
        try { PersistRememberedScanOptionsCore(ignoreClosed: true); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        _isClosed = true;
        ClearCachedQr();
        StopQrPolling();
        CancelExecution();
        CancelBackgroundCompilationQueue();
        CancelBatchLookup();
        CancelRescore();
        CancelRestoreBackfill();
        CancelLoadedCoverAutoScore();
        CancelScan();
        StopDownloadTracking();
        _authors.CancelPending();
        ApplyWindowAppUserModelId(WindowNative.GetWindowHandle(this), null);
        WindowMaterialHelper.ClearTitleBarSafely(this);
    }

    private void Window_Closed(object sender, WindowEventArgs args)
    {
        bool wasScanning = _isScanning;
        int completedCount = _coordinator.CurrentScanCompleted;
        int totalCount = _coordinator.CurrentScanTotal;

        _isClosed = true;
        Closed -= Window_Closed;
        HiddenForReuse = null;
        try { _windowCts.Cancel(); } catch (ObjectDisposedException) { }
        StopQrPolling();
        CancelExecution();
        CancelBackgroundCompilationQueue();
        CancelBatchLookup();
        CancelRescore();
        CancelRestoreBackfill();
        DisposeLoadedCoverAutoScore();
        CancelScan();
        StopDownloadTracking();
        DisposePulseTimer();
        ClearDrawerThumbs();
        _wsSourceCover?.ClearAll();
        DisposeWheel();
        DisposeInspector();
        try { _chromeTextShadowHelper?.Dispose(); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
        _chromeTextShadowHelper = null;
        ReleaseActiveCards();
        ReleaseCompilationSlots();
        foreach (var card in _cardPool)
        {
            card.Dispose();
            ReleaseImageSlot(card.Cover);
        }
        _cardPool.Clear();
        DisposeImagePipeline();
        DisposeVoteHydration();

        try
        {
            PersistRememberedScanOptionsCore(ignoreClosed: true);
            if (_coordinator.Items.Count > 0 || _coordinator.PendingVideoQueue.Count > 0)
                PersistCheckpointSync(isComplete: !wasScanning && _scanCompletedCleanly);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }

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
            try { _tourChrome.HintPill.SizeChanged -= TitleBarTourHost_SizeChanged; } catch (Exception) { }
            try { _tourChrome.Dispose(); } catch (Exception) { }
            _tourChrome = null;
        }

        try { QrCodeImage.Source = null; } catch (Exception) { }
        try { AccountAvatarImage.Source = null; } catch (Exception) { }
        Root.Loaded -= Root_Loaded;
        Root.SizeChanged -= Root_SizeChanged;
        Root.PreviewKeyDown -= Root_PreviewKeyDown;
        WheelRoot.SizeChanged -= OnWheelRootSizeChanged;
        CandidateScrollViewer.SizeChanged -= OnCandidateViewportSizeChanged;
        TitleBarTourHost.SizeChanged -= TitleBarTourHost_SizeChanged;
        ThemeService.Active.ThemeChanged -= OnThemeChanged;
        if (RestoreStatusButton.Flyout is MenuFlyout rf)
            rf.Opening -= OnRestoreStatusFlyoutOpening;
        if (_candidatePresetBar is not null)
        {
            _candidatePresetBar.PresetSelected -= OnBilibiliPresetSelected;
            _candidatePresetBar.SaveRequested -= OnBilibiliPresetSave;
            _candidatePresetBar.SaveAsRequested -= OnBilibiliPresetSaveAs;
            _candidatePresetBar.RenameRequested -= OnBilibiliPresetRename;
            _candidatePresetBar.OverwriteRequested -= OnBilibiliPresetOverwrite;
            _candidatePresetBar.DeleteRequested -= OnBilibiliPresetDelete;
        }

        AppWindow.Closing -= OnAppWindowClosing;
        WindowMaterialHelper.Detach(this, ref _backdrop);
        if (_isExecuting) _disposeDeferredUntilExecutionEnds = true;
        else DisposeCoordinatorAndClients();
    }
}
