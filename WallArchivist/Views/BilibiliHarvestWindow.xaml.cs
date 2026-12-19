using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Classification;
using WallArchivist.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;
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
/// Dual-mode Bilibili Wallpaper Harvester window:
///   1. Built-in Official Web QR Scan (DPAPI-protected session, gentle pacing, read-only dry-run default).
///   2. AI Browser Bridge Mode (copy prompt, export pending JSON, import AI JSON into same review pipeline).
/// Strictly enforces bounded cover decoding, Image.Source cleanup on tab switch/rescan/close,
/// and explicit confirmation before any Bilibili Watch Later / Favorite deletion.
/// </summary>
public sealed partial class BilibiliHarvestWindow : Window
{
    private enum HarvestMode
    {
        BuiltIn,
        AiBridge
    }

    private enum HarvestTab
    {
        HighConfidence,
        AlreadyOwned,
        NeedsReview,
        SuspectedFakeCloudOnly,
        SuspectedCompilation,
        Unmatched,
        IgnoredNonWallpaper,
        History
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
    private readonly List<Image> _renderedImages = [];
    private readonly List<InMemoryRandomAccessStream> _retainedStreams = [];
    private readonly HashSet<string> _expandedFakeLinks = new(StringComparer.Ordinal);

    private CheckBox? _watchLaterCheck;
    private BilibiliAccountInfo? _account;
    private IReadOnlyList<BilibiliFavoriteFolder> _folders = [];
    private HarvestMode _mode = HarvestMode.BuiltIn;
    private HarvestTab _activeTab = HarvestTab.HighConfidence;
    private BilibiliHarvestAnalysisSummary? _lastSummary;
    private int _visibleCardLimit = 60;

    private string? _activeQrKey;
    private DispatcherTimer? _qrPollTimer;
    private CancellationTokenSource? _qrCts;
    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _renderCts;
    private readonly CancellationTokenSource _windowCts = new();
    private readonly SolidColorBrush _transparentBrush = new(Colors.Transparent);
    private readonly Dictionary<Color, (SolidColorBrush Bg, SolidColorBrush Border, SolidColorBrush Fg)> _accentBrushes = new();
    private SystemBackdrop? _backdrop;
    private SolidColorBrush _cardBrush = new(Color.FromArgb(30, 255, 255, 255));
    private SolidColorBrush _cardSubtleBrush = new(Color.FromArgb(18, 255, 255, 255));
    private int _visibleHistoryLimit = 200;
    private long _lastLiveProgressTickMs;
    private int _liveProgressQueued;
    private bool _isScanning;
    private bool _isExecuting;
    private bool _isClosed;
    private bool _suppressFilterEvents;

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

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
        InitializeFilterPresets();
        ApplyLocalizedText();
        ApplyThemeResources();
        UpdateModeVisuals();
        RebuildTabs();
        RenderActiveTab();
        UpdateFooterSummary();

        ThemeService.Active.ThemeChanged += OnThemeChanged;
        Closed += Window_Closed;

        _ = InitializeSessionOrQrAsync();
    }

    private void ConfigureWindowChrome()
    {
        Title = UiText.Get("B 站收藏导入");
        WindowMaterialHelper.Sync(this, Root, ref _backdrop);

        var owner = App.Current.MainWindow;
        var ownerHwnd = WindowNative.GetWindowHandle(owner);
        var hwnd = WindowNative.GetWindowHandle(this);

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
        UpdateTitleBarCaptionColors();

        _ = SetWindowLongPtr(hwnd, -8, ownerHwnd);

        var display = DisplayArea.GetFromWindowId(owner.AppWindow.Id, DisplayAreaFallback.Nearest);
        var area = display.WorkArea;
        double scale = Math.Max(1.0, GetDpiForWindow(ownerHwnd) / 96.0);
        int width = Math.Clamp((int)Math.Round(1260 * scale), 920, Math.Max(920, area.Width - 56));
        int height = Math.Clamp((int)Math.Round(840 * scale), 620, Math.Max(620, area.Height - 56));
        int x = area.X + Math.Max(0, (area.Width - width) / 2);
        int y = area.Y + Math.Max(0, (area.Height - height) / 2);
        AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
    }

    private void UpdateTitleBarCaptionColors() =>
        WindowMaterialHelper.ApplyTitleBarColors(this, ThemeService.Brush("TextPrimaryBrush").Color);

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

        QrLoginHeading.Text = UiText.Get("使用 B 站手机客户端扫码登录");
        QrStatusText.Text = UiText.Get("正在生成登录二维码…");
        QrPrivacyHint.Text = UiText.Get("登录凭证仅加密保存在本地。");
        RefreshQrLabel.Text = UiText.Get("刷新二维码");

        SourceSelectionHint.Text = UiText.Get("选择要扫描的来源，扫描不会修改收藏内容。");
        RefreshSourcesLabel.Text = UiText.Get("刷新列表");
        LogoutLabel.Text = UiText.Get("退出登录");
        StartScanLabel.Text = UiText.Get("开始扫描");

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
        ExportReportLabel.Text = UiText.Get("导出报告");
        ExecuteActionsLabel.Text = UiText.Get("订阅并清理所选");

        AutomationProperties.SetName(BuiltInModeButton, BuiltInModeLabel.Text);
        AutomationProperties.SetName(AiBridgeModeButton, AiBridgeModeLabel.Text);
        AutomationProperties.SetName(ImportAiFileButton, UiText.Get("从文件导入 JSON"));
    }

    private void ApplyThemeResources()
    {
        var theme = ThemeService.Active;
        WindowMaterialHelper.Sync(this, Root, ref _backdrop);
        _cardBrush = WindowMaterialHelper.CreateCardBrush(theme, subtle: false);
        _cardSubtleBrush = WindowMaterialHelper.CreateCardBrush(theme, subtle: true);

        TopPanelCard.Background = _cardBrush;
        ModeSwitchContainer.Background = _cardSubtleBrush;
        QrLoginCard.Background = _cardSubtleBrush;
        AiStep1Card.Background = _cardSubtleBrush;
        AiStep2Card.Background = _cardSubtleBrush;
        AiStep3Card.Background = _cardSubtleBrush;
        ProgressBanner.Background = _cardBrush;
        SummaryBanner.Background = _cardBrush;
        TabContextBar.Background = _cardSubtleBrush;
        FooterCard.Background = _cardBrush;

        UpdateTitleBarCaptionColors();
        UpdateModeVisuals();
        UpdateTabVisuals();
        if (_coordinator.Items.Count > 0 || _activeTab == HarvestTab.History)
            RenderActiveTab();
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

    private void UpdateModeVisuals()
    {
        bool builtIn = _mode == HarvestMode.BuiltIn;
        BuiltInModeButton.IsChecked = builtIn;
        AiBridgeModeButton.IsChecked = !builtIn;

        var primary = ThemeService.Brush("PrimaryBrush");
        var sel = ThemeService.Brush("SelectionBrush");
        var text = ThemeService.Brush("TextPrimaryBrush");

        BuiltInModeButton.Background = builtIn ? sel : _transparentBrush;
        BuiltInModeButton.Foreground = builtIn ? primary : text;
        AiBridgeModeButton.Background = !builtIn ? sel : _transparentBrush;
        AiBridgeModeButton.Foreground = !builtIn ? primary : text;

        BuiltInModePanel.Visibility = builtIn ? Visibility.Visible : Visibility.Collapsed;
        AiBridgeModePanel.Visibility = !builtIn ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BuiltInModeButton_Click(object sender, RoutedEventArgs e)
    {
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _mode = HarvestMode.BuiltIn;
        UpdateModeVisuals();
        if (_account is not { IsLoggedIn: true } && _activeQrKey is null)
            _ = RefreshQrCodeAsync();
    }

    private void AiBridgeModeButton_Click(object sender, RoutedEventArgs e)
    {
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
        double multiplier = 1024d * 1024d; // Default custom number unit: MB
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
        UpdateSummaryAndFooter();
        if (_activeTab != HarvestTab.History && _coordinator.Items.Count > 0)
            RenderActiveTab();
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
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException or ObjectDisposedException)
            {
                System.Diagnostics.Debug.WriteLine($"Bilibili saved session validation skipped: {ex.GetType().Name}");
            }
        }

        if (!_isClosed && _mode == HarvestMode.BuiltIn)
            await RefreshQrCodeAsync();
    }

    private async void RefreshQrButton_Click(object sender, RoutedEventArgs e)
    {
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        await RefreshQrCodeAsync();
    }

    private async Task RefreshQrCodeAsync()
    {
        if (_isClosed) return;
        StopQrPolling();

        _qrCts = new CancellationTokenSource();
        var ct = _qrCts.Token;

        QrLoadingRing.IsActive = true;
        QrLoadingRing.Visibility = Visibility.Visible;
        RefreshQrButton.IsEnabled = false;
        SetQrStatus(UiText.Get("正在生成官方登录二维码…"));

        try
        {
            var result = await _apiClient.GenerateQrCodeAsync(ct);
            if (_isClosed || ct.IsCancellationRequested) return;

            RenderQrBitmap(result.QrMatrix);
            SetQrStatus(UiText.Get("等待扫码：请打开 B 站 App 扫一扫上方二维码"));
            StartQrPolling(result.QrcodeKey);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _isClosed) { }
        catch (Exception ex)
        {
            if (!_isClosed)
                SetQrStatus(UiText.Format($"获取二维码失败：{ex.Message}"));
        }
        finally
        {
            if (!_isClosed)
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
                    SetQrStatus(UiText.Get("等待扫码：请打开 B 站 App 扫一扫上方二维码"));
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
                    QrCodeImage.Source = null;
                    UiSoundService.Shared.Play(UiSoundCue.Confirm);
                    var info = await _apiClient.GetAccountInfoAsync(_windowCts.Token);
                    if (!_isClosed)
                        await OnLoginSucceededAsync(info);
                    break;
                default:
                    StopQrPolling();
                    SetQrStatus(UiText.Format($"登录状态异常：{poll.Message}"));
                    break;
            }
        }
        catch (OperationCanceledException) when (pollCt.IsCancellationRequested || _windowCts.IsCancellationRequested || _isClosed) { }
        catch (Exception ex)
        {
            if (!_isClosed)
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
        _account = info;
        QrLoginCard.Visibility = Visibility.Collapsed;
        LoggedInSourcePanel.Visibility = Visibility.Visible;
        AccountNicknameText.Text = string.IsNullOrWhiteSpace(info.Nickname) ? "Bilibili" : info.Nickname;
        AccountUidText.Text = $"UID {info.Mid}";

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
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        await LoadSourcesAsync();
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
            SourceSelectionHint.Text = UiText.Get("选择要扫描的来源，扫描不会修改收藏内容。");
        }
        catch (OperationCanceledException) when (_windowCts.IsCancellationRequested || _isClosed) { }
        catch (Exception ex)
        {
            if (!_isClosed)
                SourceSelectionHint.Text = UiText.Format($"读取收藏夹失败：{ex.Message}");
        }
        finally
        {
            if (!_isClosed) RefreshSourcesButton.IsEnabled = true;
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
        wrap.Children.Add(_watchLaterCheck);
        SourceChecklistHost.Children.Add(wrap);

        // Wrap favorite folders cleanly into rows of 4 for compact layout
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
            _folderCheckBoxes.Add(cb);
            currentRow.Children.Add(cb);
            col++;
        }
    }

    private void LogoutButton_Click(object sender, RoutedEventArgs e)
    {
        UiSoundService.Shared.Play(UiSoundCue.SoftBack);
        CancelScan();
        _apiClient.Logout();
        _account = null;
        _folders = [];
        AccountAvatarImage.Source = null;
        LoggedInSourcePanel.Visibility = Visibility.Collapsed;
        QrLoginCard.Visibility = Visibility.Visible;
        _ = RefreshQrCodeAsync();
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
        BeginScanUi();
        ClearRenderedImages();
        _activeCandidateIndex.Clear();
        _expandedFakeLinks.Clear();
        _visibleCardLimit = 60;

        var progress = new Progress<string>(msg =>
        {
            if (!_isClosed) ProgressStatusText.Text = msg;
        });

        var scanToken = _scanCts!.Token;
        try
        {
            var summary = await _coordinator.ScanSelectedSourcesAsync(
                includeWatchLater,
                selectedFolders,
                BuildHarvestOptions(isDryRun: true),
                progress,
                onItemUpdated: _ => ScheduleLiveScanProgressUpdate(
                    force: _coordinator.CurrentScanTotal > 0
                        && _coordinator.CurrentScanCompleted >= _coordinator.CurrentScanTotal),
                scanToken);

            if (_isClosed) return;
            _lastSummary = summary;
            _activeTab = PickBestInitialTab(summary);
            UiSoundService.Shared.Play(UiSoundCue.Confirm);
            RebuildKpiChips(summary);
            RebuildTabs();
            RenderActiveTab();
            UpdateFooterSummary();
        }
        catch (OperationCanceledException) when (scanToken.IsCancellationRequested || _isClosed)
        {
            if (!_isClosed)
            {
                ProgressStatusText.Text = UiText.Get("已取消扫描。");
                _lastSummary = _coordinator.BuildSummary(isDryRunOverride: true);
                RebuildKpiChips(_lastSummary);
                RebuildTabs();
                RenderActiveTab();
                UpdateFooterSummary();
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed)
                _options.ShowToast(UiText.Get("扫描出错"), ex.Message);
        }
        finally
        {
            EndScanUi();
        }
    }

    private HarvestTab PickBestInitialTab(BilibiliHarvestAnalysisSummary s)
    {
        if (s.HighConfidenceTotalCount > 0) return HarvestTab.HighConfidence;
        if (s.AlreadyOwnedCount > 0) return HarvestTab.AlreadyOwned;
        if (s.NeedsReviewCount > 0) return HarvestTab.NeedsReview;
        if (s.SuspectedFakeCloudOnlyCount > 0) return HarvestTab.SuspectedFakeCloudOnly;
        if (s.SuspectedCompilationCount > 0) return HarvestTab.SuspectedCompilation;
        if (s.UnmatchedCount > 0) return HarvestTab.Unmatched;
        return HarvestTab.IgnoredNonWallpaper;
    }

    private void BeginScanUi()
    {
        CancelScan();
        _scanCts = new CancellationTokenSource();
        _isScanning = true;
        Volatile.Write(ref _lastLiveProgressTickMs, 0);
        Interlocked.Exchange(ref _liveProgressQueued, 0);
        ProgressBanner.Visibility = Visibility.Visible;
        ProgressStatusText.Text = UiText.Get("正在准备扫描…");
        ProgressKpiText.Text = "";
        ProgressKpiText.Visibility = Visibility.Collapsed;
        ScanProgressBar.IsIndeterminate = true;
        ScanProgressBar.Minimum = 0;
        ScanProgressBar.Maximum = 100;
        ScanProgressBar.Value = 0;
        StartScanButton.IsEnabled = false;
        ImportAiClipboardButton.IsEnabled = false;
        ImportAiFileButton.IsEnabled = false;
        ExecuteActionsButton.IsEnabled = false;
        ExportReportButton.IsEnabled = false;
    }

    private void ScheduleLiveScanProgressUpdate(bool force = false)
    {
        if (_isClosed || !_isScanning) return;
        long now = Environment.TickCount64;
        if (!force && now - Volatile.Read(ref _lastLiveProgressTickMs) < 300)
            return;
        if (Interlocked.Exchange(ref _liveProgressQueued, 1) != 0 && !force)
            return;

        Volatile.Write(ref _lastLiveProgressTickMs, now);
        DispatcherQueue.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref _liveProgressQueued, 0);
            if (_isClosed || !_isScanning) return;
            ApplyLiveScanProgressUi();
        });
    }

    private void ApplyLiveScanProgressUi()
    {
        int total = _coordinator.CurrentScanTotal;
        int completed = _coordinator.CurrentScanCompleted;
        if (total > 0)
        {
            ScanProgressBar.IsIndeterminate = false;
            ScanProgressBar.Maximum = total;
            ScanProgressBar.Value = Math.Clamp(completed, 0, total);
        }

        var live = _coordinator.BuildSummary(isDryRunOverride: true);
        if (total > 0)
        {
            ProgressKpiText.Text = UiText.Format(
                $"已扫描 {completed}/{total} · 壁纸 {live.WallpaperVideosFound} · 已匹配 {live.HighConfidenceTotalCount} · 非工坊 {live.SuspectedFakeCloudOnlyCount} · 已忽略 {live.IgnoredNonWallpaperCount}");
            ProgressKpiText.Visibility = Visibility.Visible;
        }
        if (live.TotalScanned > 0)
            RebuildKpiChips(live);
    }

    private void EndScanUi()
    {
        _isScanning = false;
        if (_isClosed) return;
        ProgressBanner.Visibility = Visibility.Collapsed;
        ProgressKpiText.Visibility = Visibility.Collapsed;
        ScanProgressBar.IsIndeterminate = false;
        StartScanButton.IsEnabled = true;
        ImportAiClipboardButton.IsEnabled = true;
        ImportAiFileButton.IsEnabled = true;
        UpdateFooterSummary();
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
            await RunAiImportAsync(raw);
        }
        catch (Exception ex)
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
            if (file is null || _isClosed) return;
            string raw = await FileIO.ReadTextAsync(file, Windows.Storage.Streams.UnicodeEncoding.Utf8);
            await RunAiImportAsync(raw);
        }
        catch (Exception ex)
        {
            if (!_isClosed)
                _options.ShowToast(UiText.Get("读取文件失败"), ex.Message);
        }
    }

    private async Task RunAiImportAsync(string rawJson)
    {
        BeginScanUi();
        ClearRenderedImages();
        _activeCandidateIndex.Clear();
        _expandedFakeLinks.Clear();
        _visibleCardLimit = 60;

        var progress = new Progress<string>(msg =>
        {
            if (!_isClosed) ProgressStatusText.Text = msg;
        });

        var scanToken = _scanCts!.Token;
        try
        {
            var (importInfo, summary) = await _coordinator.ImportAiHarvestJsonAsync(
                rawJson,
                BuildHarvestOptions(isDryRun: true),
                progress,
                onItemUpdated: _ => ScheduleLiveScanProgressUpdate(
                    force: _coordinator.CurrentScanTotal > 0
                        && _coordinator.CurrentScanCompleted >= _coordinator.CurrentScanTotal),
                scanToken);

            if (_isClosed) return;
            _lastSummary = summary;
            _activeTab = PickBestInitialTab(summary);
            UiSoundService.Shared.Play(UiSoundCue.Confirm);
            RebuildKpiChips(summary);
            RebuildTabs();
            RenderActiveTab();
            UpdateFooterSummary();

            if (importInfo.Warnings.Length > 0)
                _options.ShowToast(UiText.Get("AI 结果已核验导入"), string.Join("；", importInfo.Warnings.Take(2)));
        }
        catch (OperationCanceledException) when (scanToken.IsCancellationRequested || _isClosed) { }
        catch (Exception ex)
        {
            if (!_isClosed)
                _options.ShowToast(UiText.Get("AI JSON 解析失败"), ex.Message);
        }
        finally
        {
            EndScanUi();
        }
    }

    private async void ExportReportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_coordinator.Items.Count == 0) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        string report = _coordinator.ExportAnalysisReportJson(isDryRunOverride: true);
        string? saved = await SaveJsonWithPickerAsync($"bilibili-dryrun-report-{DateTime.Now:yyyyMMdd-HHmm}.json", report);
        if (saved is not null && !_isClosed)
            _options.ShowToast(UiText.Get("已导出报告"), Path.GetFileName(saved));
    }

    private async void ExecuteActionsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isScanning || _isExecuting || _coordinator.Items.Count == 0) return;
        var summary = _coordinator.BuildSummary(isDryRunOverride: false);
        if (summary.UniqueWorkshopIdsToSubscribe == 0 && summary.SelectedToCleanupVideoCount == 0)
        {
            _options.ShowToast(UiText.Get("没有待执行操作"), UiText.Get("请至少勾选一项要订阅的壁纸或要清理的视频。"));
            return;
        }

        int wlCleanCount = _coordinator.Items.Count(i => i.ShouldCleanup && i.CanCleanOnBilibili && i.Video.SourceKind == BilibiliSourceKind.WatchLater);
        int favCleanCount = _coordinator.Items.Count(i => i.ShouldCleanup && i.CanCleanOnBilibili && i.Video.SourceKind == BilibiliSourceKind.FavoriteFolder);
        int fakeCleanCount = _coordinator.Items.Count(i => i.ShouldCleanup && i.CanCleanOnBilibili && i.Bucket == BilibiliHarvestBucket.SuspectedFakeCloudOnly);
        int ownedCleanCount = _coordinator.Items.Count(i => i.ShouldCleanup && i.CanCleanOnBilibili && i.Bucket == BilibiliHarvestBucket.AlreadyOwned);
        int keptCount = _coordinator.Items.Count - summary.SelectedToCleanupVideoCount;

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
        if (fakeCleanCount > 0 || ownedCleanCount > 0)
        {
            dialogBody.Children.Add(new TextBlock
            {
                Text = UiText.Format($"其中包含已勾选的：已入库视频 {ownedCleanCount} 条，非工坊来源 {fakeCleanCount} 条。"),
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 217, 119, 6))
            });
        }
        dialogBody.Children.Add(new TextBlock
        {
            Text = UiText.Format($"其余 {keptCount} 条视频保持不变。已移出的视频记录在「清理历史」中。"),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = ThemeService.Brush("TextSecondaryBrush")
        });

        var confirm = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = UiText.Get("确认订阅并清理"),
            Content = dialogBody,
            PrimaryButtonText = UiText.Get("确认执行"),
            CloseButtonText = UiText.Get("取消"),
            DefaultButton = ContentDialogButton.Close
        };

        var answer = await confirm.ShowAsync();
        if (answer != ContentDialogResult.Primary || _isClosed) return;

        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _isExecuting = true;
        ProgressBanner.Visibility = Visibility.Visible;
        ProgressStatusText.Text = UiText.Get("正在订阅并清理所选视频…");
        ProgressKpiText.Visibility = Visibility.Collapsed;
        ScanProgressBar.IsIndeterminate = true;
        ExecuteActionsButton.IsEnabled = false;
        ExportReportButton.IsEnabled = false;
        CancelScanButton.IsEnabled = false;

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
                CancellationToken.None);

            if (_isClosed) return;
            UiSoundService.Shared.Play(UiSoundCue.Confirm);

            int subCount = execResult.SubscribeResult.Succeeded.Count + execResult.SubscribeResult.DownloadTriggered.Count;
            string resultMsg = UiText.Format($"订阅成功 {subCount} 张 · 清理稍后再看 {execResult.CleanedWatchLaterCount} 条 · 清理收藏夹 {execResult.CleanedFavoriteCount} 条");
            if (execResult.CleanupFailedCount > 0)
                resultMsg += " · " + UiText.Format($"清理失败 {execResult.CleanupFailedCount} 条");
            _options.ShowToast(UiText.Get("执行完成"), resultMsg);

            RebuildTabs();
            RenderActiveTab();
            UpdateSummaryAndFooter();

            if (subCount > 0)
                await _options.OnSubscribedRefreshAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            if (!_isClosed)
                _options.ShowToast(UiText.Get("执行出错"), ex.Message);
        }
        finally
        {
            _isExecuting = false;
            if (!_isClosed)
            {
                ProgressBanner.Visibility = Visibility.Collapsed;
                CancelScanButton.IsEnabled = true;
                UpdateFooterSummary();
            }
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

    private static void CopyTextToClipboard(string text)
    {
        var package = new DataPackage();
        package.SetText(text ?? "");
        Clipboard.SetContent(package);
        Clipboard.Flush();
    }

    private void Window_Closed(object sender, WindowEventArgs args)
    {
        _isClosed = true;
        try { _windowCts.Cancel(); } catch (ObjectDisposedException) { }
        StopQrPolling();
        CancelScan();
        CancelRenderCts();
        ClearRenderedImages();
        QrCodeImage.Source = null;
        AccountAvatarImage.Source = null;
        ThemeService.Active.ThemeChanged -= OnThemeChanged;
        _coordinator.Clear();
        _apiClient.Dispose();
        _windowCts.Dispose();
    }
}
