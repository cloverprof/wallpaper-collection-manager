using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    private readonly List<CheckBox> _folderCheckBoxes = [];
    private CheckBox? _watchLaterCheck;
    private BilibiliAccountInfo? _account;
    private IReadOnlyList<BilibiliFavoriteFolder> _folders = [];
    private string? _activeQrKey;
    private string? _cachedQrKey;
    private QrCodeMatrix? _cachedQrMatrix;
    private long _cachedQrCreatedTickMs;
    private const long CachedQrReuseTtlMs = 120_000;
    private int _qrRequestEpoch;
    private DispatcherTimer? _qrPollTimer;
    private CancellationTokenSource? _qrCts;
    private CancellationTokenSource? _scanCts;
    private int _scanEpoch;
    private readonly BilibiliCompilationPriorityQueue _compilationQueue = new();
    private CancellationTokenSource? _compilationQueueCts;
    private bool _isCompilationQueueRunning;
    private long _lastLiveRefreshTickMs;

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
                if (MaxScanCombo.SelectedItem is MaxScanPreset p)
                {
                    _suppressFilterEvents = true;
                    MaxScanCombo.Text = p.Label;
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
        finally { _suppressFilterEvents = false; }
        ApplyRememberedScanOptionsToUi();
        CaptureCurrentFilterState();
    }

    private int _sourceChecklistColumns = 3;

    private void ToggleSourcePanelButton_Click(object sender, RoutedEventArgs e)
    {
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _sourcePanelExpanded = !_sourcePanelExpanded;
        if (_sourcePanelExpanded)
        {
            CloseSpaceDrawer();
            UpdateSourceOverlayBounds();
        }
        UpdateSourcePanelVisibility();
    }

    private void EmptyStateQrButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isScanning || _isExecuting) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _mode = HarvestMode.BuiltIn;
        UpdateModeVisuals();
        _sourcePanelExpanded = true;
        CloseSpaceDrawer();
        UpdateSourceOverlayBounds();
        UpdateSourcePanelVisibility();
        if (_account is not { IsLoggedIn: true } && _activeQrKey is null) _ = RefreshQrCodeAsync();
    }

    private void EmptyStateAiButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isScanning || _isExecuting) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _mode = HarvestMode.AiBridge;
        StopQrPolling();
        UpdateModeVisuals();
        _sourcePanelExpanded = true;
        CloseSpaceDrawer();
        UpdateSourceOverlayBounds();
        UpdateSourcePanelVisibility();
    }

    private void SourceDrawerBackdrop_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        if (!_sourcePanelExpanded) return;
        _sourcePanelExpanded = false;
        UpdateSourcePanelVisibility();
    }

    internal readonly record struct OnboardingOverlayMetrics(
        double CardWidth,
        double QrSize,
        double TopMargin,
        double SkeletonGridWidth,
        double SkeletonCardHeight);

    internal static OnboardingOverlayMetrics ComputeCenteredOnboardingMetrics(
        double availableWidth,
        double availableHeight,
        bool showSkeleton)
    {
        double availW = availableWidth > 0 ? availableWidth : 1280.0;
        double availH = availableHeight > 0 ? availableHeight : 800.0;
        double cardW = Math.Clamp(availW - 32.0, 320.0, 720.0);
        double contentH = Math.Max(320.0, availH - 48.0);
        double qrSize = (contentH >= 640.0 && cardW >= 540.0) ? 200.0 : 160.0;
        double estCardH = qrSize + 150.0;

        double skeletonGridW = cardW;
        double skeletonCardH = Math.Round(Math.Max(64.0, (cardW - 24.0) / 3.0) * 9.0 / 16.0);
        double totalStackH = estCardH;

        if (showSkeleton)
        {
            const double skeletonOverhead = 20.0 + 28.0 + 12.0;
            double maxTwoRows = Math.Max(112.0, availH - 64.0 - 20.0 - estCardH - skeletonOverhead);
            if (skeletonCardH * 2.0 > maxTwoRows)
            {
                skeletonCardH = Math.Max(56.0, Math.Floor(maxTwoRows / 2.0));
                double scaledColW = Math.Round(skeletonCardH * 16.0 / 9.0);
                skeletonGridW = Math.Min(cardW, scaledColW * 3.0 + 24.0);
            }
            totalStackH = estCardH + skeletonOverhead + skeletonCardH * 2.0;
        }

        // Center the unauth login card horizontally and near 38% of window height, clamped below the 48 DIP titlebar.
        double desiredTop = Math.Round(availH * 0.38 - estCardH * 0.5);
        double maxTop = Math.Max(64.0, availH - totalStackH - 20.0);
        double topMargin = Math.Clamp(desiredTop, 64.0, maxTop);

        return new OnboardingOverlayMetrics(cardW, qrSize, topMargin, skeletonGridW, skeletonCardH);
    }

    private bool IsCenteredOnboardingOverlay() =>
        _sourcePanelExpanded
        && !HasActiveWorkbenchContent()
        && _account is not { IsLoggedIn: true };

    private bool ShouldShowOnboardingSkeleton() =>
        IsCenteredOnboardingOverlay()
        && _mode == HarvestMode.BuiltIn;

    private void UpdateSourceOverlayBounds()
    {
        if (_isClosed) return;
        double availW = _currentMetrics.AvailableWidth > 0 ? _currentMetrics.AvailableWidth : 1280;
        double availH = _currentMetrics.AvailableHeight > 0 ? _currentMetrics.AvailableHeight : 800;

        bool centeredOnboarding = IsCenteredOnboardingOverlay();
        bool showSkeleton = ShouldShowOnboardingSkeleton();
        var skeletonVis = showSkeleton ? Visibility.Visible : Visibility.Collapsed;
        if (OnboardingSkeletonSection.Visibility != skeletonVis)
            OnboardingSkeletonSection.Visibility = skeletonVis;

        if (centeredOnboarding)
        {
            var m = ComputeCenteredOnboardingMetrics(availW, availH, showSkeleton);
            SourceOverlayStack.HorizontalAlignment = HorizontalAlignment.Center;
            SourceOverlayStack.Margin = new Thickness(16, m.TopMargin, 16, 16);
            TopPanelCard.MaxWidth = 720.0;
            TopPanelCard.Width = m.CardWidth;
            TopPanelCard.MaxHeight = Math.Max(320.0, availH - m.TopMargin - 16.0);
            QrCodeFrame.Width = m.QrSize;
            QrCodeFrame.Height = m.QrSize;
            if (showSkeleton)
            {
                OnboardingSkeletonSection.Width = m.CardWidth;
                OnboardingSkeletonGrid.Width = m.SkeletonGridWidth;
                var cards = GetOnboardingSkeletonCards();
                for (int i = 0; i < cards.Length; i++)
                    cards[i].Height = m.SkeletonCardHeight;
            }
            return;
        }

        double overlayW = Math.Clamp(availW - 32.0, 320.0, 780.0);
        if (availW >= 672.0) overlayW = Math.Clamp(overlayW, 640.0, 780.0);
        double maxH = Math.Min(640.0, Math.Max(320.0, (availH - 48.0) * 0.75));
        SourceOverlayStack.HorizontalAlignment = HorizontalAlignment.Left;
        SourceOverlayStack.Margin = new Thickness(16, 52, 16, 16);
        TopPanelCard.MaxWidth = 780.0;
        TopPanelCard.Width = overlayW;
        TopPanelCard.MaxHeight = maxH;
        QrCodeFrame.Width = 160.0;
        QrCodeFrame.Height = 160.0;
        SourceChecklistScroll.MaxHeight = Math.Clamp(maxH - 210.0, 192.0, 360.0);

        int desiredCols = overlayW >= 680.0 ? 3 : 2;
        if (desiredCols != _sourceChecklistColumns && _watchLaterCheck is not null)
        {
            _sourceChecklistColumns = desiredCols;
            ArrangeSourceChecklistGrid();
        }
    }

    private void UpdateSourcePanelVisibility()
    {
        SourceDrawerHost.Visibility = _sourcePanelExpanded ? Visibility.Visible : Visibility.Collapsed;
        SourceFooterBar.Visibility = _mode == HarvestMode.BuiltIn && _account is { IsLoggedIn: true }
            ? Visibility.Visible
            : Visibility.Collapsed;
        ToggleSourceChevron.Glyph = _sourcePanelExpanded ? "\uE70E" : "\uE70D";
        UpdateSourceOverlayBounds();
        bool checkpointMatchesSources = _activeRestoredCheckpoint is not null
            && (_mode == HarvestMode.AiBridge
                || BilibiliCompareViewModel.AreSameSourceScope(_lastSelectedSources, _activeRestoredCheckpoint.SelectedSources));
        bool hasResume = checkpointMatchesSources
            && _activeRestoredCheckpoint is { IsComplete: false } cp
            && GetRemainingQueueCount(cp) > 0;
        bool show = !_sourcePanelExpanded && !_isScanning && !_isExecuting
            && (_account is { IsLoggedIn: true } || _mode == HarvestMode.AiBridge || hasResume);
        CompactRescanButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            CompactRescanLabel.Text = hasResume ? UiText.Get("继续扫描") : UiText.Get("重新扫描");
            CompactRescanButton.Style = (Style)Application.Current.Resources[hasResume ? "GlassPrimaryButtonStyle" : "GlassGhostButtonStyle"];
            RefreshTopBarButtonContrast();
        }
        UpdateOverlayBodyVisibility();
        UpdateTitleBarPassthroughRects();
    }

    private void UpdateSourceSummaryHeader()
    {
        bool includeWl = _watchLaterCheck?.IsChecked ?? true;
        var selected = _folderCheckBoxes.Where(cb => cb.IsChecked == true && cb.Tag is BilibiliFavoriteFolder)
            .Select(cb => (BilibiliFavoriteFolder)cb.Tag).ToArray();
        _lastSelectedSources = new BilibiliCheckpointSources(includeWl, selected.Select(f => f.MediaId).ToArray(), selected.Select(f => f.Title).ToArray());

        string summary;
        if (_mode == HarvestMode.AiBridge) summary = UiText.Get("JSON 导入");
        else if (_account is not { IsLoggedIn: true }) summary = UiText.Get("未登录 B 站");
        else
        {
            var pill = BilibiliCompareViewModel.FormatSourceSummaryPill(
                _lastSelectedSources,
                _activeScannedSources,
                _coordinator.CurrentScanTotal);
            summary = pill.PillText;
        }
        SourceSummaryText.Text = summary;
        SourceStatusDot.Fill = _account is { IsLoggedIn: true } || _mode == HarvestMode.AiBridge ? _dotExactBrush : _dotPendingBrush;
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
        if (_watchLaterCheck is not null) _watchLaterCheck.IsEnabled = enabled;
        foreach (var cb in _folderCheckBoxes) cb.IsEnabled = enabled;
        ApplyScanningTooltips(!enabled && _isScanning);
        UpdateBatchButtonLabels();
    }

    private void ApplyScanningTooltips(bool scanningLocked)
    {
        string? lockTip = scanningLocked ? UiText.Get("正在扫描，完成后可用（或点右上角取消）") : null;
        ToolTipService.SetToolTip(ExecuteActionsButton, lockTip);
        if (_tbBatchLookupBtn is not null)
            ToolTipService.SetToolTip(_tbBatchLookupBtn, lockTip ?? UiText.Get("批量查找"));
        if (_compLookupAltsBtn is not null)
            ToolTipService.SetToolTip(_compLookupAltsBtn, lockTip ?? UiText.Get("为当前合集各条目批量查找更多工坊备选版本。"));
        if (_wsCleanupCheck is not null)
            ToolTipService.SetToolTip(_wsCleanupCheck, lockTip);
        if (_wsSkipButton is not null)
            ToolTipService.SetToolTip(_wsSkipButton, lockTip ?? UiText.Get("取消订阅并保留在当前视频列表，不会移出或自动跳下一条。"));
        if (_tbFindMoreBtn is not null)
            ToolTipService.SetToolTip(_tbFindMoreBtn, lockTip ?? UiText.Get("仅针对当前视频重新搜索并合并更多工坊候选。"));
        if (_tbRescoreItemBtn is not null)
            ToolTipService.SetToolTip(_tbRescoreItemBtn, lockTip ?? UiText.Get("仅重新下载并比对当前视频的候选封面。"));
    }

    private void UpdateModeVisuals()
    {
        bool builtIn = _mode == HarvestMode.BuiltIn;
        BuiltInModeButton.IsChecked = builtIn;
        AiBridgeModeButton.IsChecked = !builtIn;
        BuiltInModeButton.Background = builtIn ? _tabActiveBgBrush : _transparentBrush;
        BuiltInModeButton.Foreground = builtIn ? _tabAccentLineBrush : _textPrimaryBrush;
        AiBridgeModeButton.Background = !builtIn ? _tabActiveBgBrush : _transparentBrush;
        AiBridgeModeButton.Foreground = !builtIn ? _tabAccentLineBrush : _textPrimaryBrush;
        BuiltInModePanel.Visibility = builtIn ? Visibility.Visible : Visibility.Collapsed;
        AiBridgeModePanel.Visibility = !builtIn ? Visibility.Visible : Visibility.Collapsed;
        SourceFooterBar.Visibility = builtIn && _account is { IsLoggedIn: true } ? Visibility.Visible : Visibility.Collapsed;
        UpdateSourceOverlayBounds();
        UpdateSourceSummaryHeader();
    }

    private void BuiltInModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isScanning || _isExecuting) return;
        _mode = HarvestMode.BuiltIn;
        UpdateModeVisuals();
        if (_account is not { IsLoggedIn: true } && _activeQrKey is null) _ = RefreshQrCodeAsync();
    }

    private void AiBridgeModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isScanning || _isExecuting) return;
        _mode = HarvestMode.AiBridge;
        StopQrPolling();
        UpdateModeVisuals();
    }

    private int ResolveMaxScanCount()
    {
        string raw = MaxScanCombo.Text?.Trim() ?? "";
        if (TryParseMaxScanText(raw, out int parsed)) return parsed;
        return MaxScanCombo.SelectedItem is MaxScanPreset p ? p.Count : 0;
    }

    private static bool TryParseMaxScanText(string raw, out int count)
    {
        count = 0;
        if (string.IsNullOrWhiteSpace(raw) || raw.Equals("不限", StringComparison.OrdinalIgnoreCase) || raw.Equals("Unlimited", StringComparison.OrdinalIgnoreCase))
            return true;
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out count) && count >= 0;
    }

    private BilibiliHarvestOptions BuildHarvestOptions(bool isDryRun = true) => new(
        IsDryRun: isDryRun,
        FetchDetailsAndPinnedComments: true,
        EnableCoverOcrFallback: CoverOcrCheck.IsChecked == true,
        MaxCandidatesPerVideo: BilibiliHarvestCoordinator.MaxRetainedCandidatesPerVideo,
        MaxVideosToScan: ResolveMaxScanCount());

    private void MaxScanCombo_TextSubmitted(ComboBox sender, ComboBoxTextSubmittedEventArgs args)
    {
        if (!TryParseMaxScanText(args.Text?.Trim() ?? "", out int count)) { args.Handled = true; return; }
        _suppressFilterEvents = true;
        sender.SelectedIndex = -1;
        sender.Text = count <= 0 ? UiText.Get("不限") : count.ToString(CultureInfo.InvariantCulture);
        _suppressFilterEvents = false;
        args.Handled = true;
        CaptureCurrentFilterState();
        PersistRememberedScanOptions();
    }

    private async Task InitializeSessionOrQrAsync()
    {
        if (_isClosed || _isHidden) return;
        int epoch = Volatile.Read(ref _qrRequestEpoch);
        var initialCp = _checkpointStore.Load();
        if (!_isClosed && !_isHidden && initialCp is { Mode: BilibiliCheckpointMode.AiBridge } aiCp && (aiCp.AnalyzedItems.Length > 0 || aiCp.PendingVideoQueue.Length > 0))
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
                if (_isClosed || _isHidden || epoch != Volatile.Read(ref _qrRequestEpoch)) return;
                if (info.IsLoggedIn) { await OnLoginSucceededAsync(info); return; }
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException or ObjectDisposedException or JsonException) { }
        }
        if (!_isClosed && !_isHidden && epoch == Volatile.Read(ref _qrRequestEpoch) && _mode == HarvestMode.BuiltIn)
        {
            if (TryResumeCachedQr())
                return;
            await RefreshQrCodeAsync();
        }
    }

    private void ClearCachedQr()
    {
        _cachedQrKey = null;
        _cachedQrMatrix = null;
        _cachedQrCreatedTickMs = 0;
    }

    private bool TryResumeCachedQr()
    {
        if (_isClosed || _isHidden
            || string.IsNullOrWhiteSpace(_cachedQrKey)
            || _cachedQrMatrix is null
            || (Environment.TickCount64 - _cachedQrCreatedTickMs) >= CachedQrReuseTtlMs)
        {
            return false;
        }
        byte[] pixels = _cachedQrMatrix.RenderBgraPixels(8, 3, out int w, out int h);
        var wb = new WriteableBitmap(w, h);
        using (var stream = wb.PixelBuffer.AsStream()) stream.Write(pixels, 0, pixels.Length);
        wb.Invalidate();
        QrCodeImage.Source = wb;
        QrLoadingRing.IsActive = false;
        QrLoadingRing.Visibility = Visibility.Collapsed;
        RefreshQrButton.IsEnabled = true;
        SetQrStatus(UiText.Get("等待扫码"));
        StartQrPolling(_cachedQrKey);
        return true;
    }

    private async void RefreshQrButton_Click(object sender, RoutedEventArgs e)
    {
        ClearCachedQr();
        try { await RefreshQrCodeAsync(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { SetQrStatus(ex.Message); }
    }

    private async Task RefreshQrCodeAsync()
    {
        if (_isClosed || _isHidden) return;
        StopQrPolling();
        int epoch = Interlocked.Increment(ref _qrRequestEpoch);
        _qrCts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        QrLoadingRing.IsActive = true;
        QrLoadingRing.Visibility = Visibility.Visible;
        RefreshQrButton.IsEnabled = false;
        try
        {
            var res = await _apiClient.GenerateQrCodeAsync(_qrCts.Token);
            if (_isClosed || _isHidden || epoch != Volatile.Read(ref _qrRequestEpoch)) return;
            _cachedQrKey = res.QrcodeKey;
            _cachedQrMatrix = res.QrMatrix;
            _cachedQrCreatedTickMs = Environment.TickCount64;
            byte[] pixels = res.QrMatrix.RenderBgraPixels(8, 3, out int w, out int h);
            var wb = new WriteableBitmap(w, h);
            using (var stream = wb.PixelBuffer.AsStream()) stream.Write(pixels, 0, pixels.Length);
            wb.Invalidate();
            QrCodeImage.Source = wb;
            SetQrStatus(UiText.Get("等待扫码"));
            StartQrPolling(res.QrcodeKey, invalidateEpoch: false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) { SetQrStatus(ex.Message); }
        finally
        {
            if (!_isClosed && !_isHidden && epoch == Volatile.Read(ref _qrRequestEpoch))
            {
                QrLoadingRing.IsActive = false;
                QrLoadingRing.Visibility = Visibility.Collapsed;
                RefreshQrButton.IsEnabled = true;
            }
        }
    }

    private void StartQrPolling(string key, bool invalidateEpoch = true)
    {
        if (_isClosed || _isHidden) return;
        StopQrPollingCore(invalidateEpoch);
        _activeQrKey = key;
        _qrCts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        _qrPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1800) };
        _qrPollTimer.Tick += OnQrPollTick;
        _qrPollTimer.Start();
    }

    private void StopQrPolling() => StopQrPollingCore(invalidateEpoch: true);

    private void StopQrPollingCore(bool invalidateEpoch)
    {
        if (invalidateEpoch)
        {
            Interlocked.Increment(ref _qrRequestEpoch);
            if (!_isClosed)
            {
                QrLoadingRing.IsActive = false;
                QrLoadingRing.Visibility = Visibility.Collapsed;
                RefreshQrButton.IsEnabled = true;
            }
        }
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
        if (_isClosed || _isHidden || string.IsNullOrWhiteSpace(_activeQrKey)) { StopQrPolling(); return; }
        string key = _activeQrKey;
        _qrPollTimer?.Stop();
        try
        {
            var poll = await _apiClient.PollQrCodeAsync(key, _qrCts?.Token ?? CancellationToken.None);
            if (_isClosed || _isHidden || _activeQrKey != key) return;
            if (poll.State == BilibiliQrPollState.Waiting) { SetQrStatus(UiText.Get("等待扫码")); _qrPollTimer?.Start(); }
            else if (poll.State == BilibiliQrPollState.Scanned) { SetQrStatus(UiText.Get("已扫码，请在手机端确认登录…")); _qrPollTimer?.Start(); }
            else if (poll.State == BilibiliQrPollState.Expired) { ClearCachedQr(); StopQrPolling(); SetQrStatus(UiText.Get("二维码已过期，请点击「刷新二维码」重试。")); }
            else if (poll.State == BilibiliQrPollState.Success)
            {
                ClearCachedQr();
                StopQrPolling();
                QrCodeImage.Source = null;
                var info = await _apiClient.GetAccountInfoAsync(_windowCts.Token);
                if (!_isClosed && !_isHidden && info.IsLoggedIn) await OnLoginSucceededAsync(info);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (!_isClosed && !_isHidden && _activeQrKey == key) _qrPollTimer?.Start(); }
    }

    private void SetQrStatus(string text) { if (!_isClosed) QrStatusText.Text = text; }

    private async Task OnLoginSucceededAsync(BilibiliAccountInfo info)
    {
        StopQrPolling();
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

    private async Task LoadAccountAvatarAsync(string url)
    {
        if (_isClosed || _isHidden || string.IsNullOrWhiteSpace(url)) return;
        try
        {
            byte[]? bytes = await _apiClient.DownloadCoverBytesAsync(url, _windowCts.Token);
            if (_isClosed || _isHidden || bytes is not { Length: > 0 }) return;
            using var ras = await ThemeArtwork.ToNativeMemoryStreamAsync(bytes);
            if (_isClosed || _isHidden) return;
            var bmp = new BitmapImage { DecodePixelWidth = 64, DecodePixelType = DecodePixelType.Physical };
            await bmp.SetSourceAsync(ras);
            if (!_isClosed && !_isHidden) AccountAvatarImage.Source = bmp;
        }
        catch (Exception) { }
    }

    private async void RefreshSourcesButton_Click(object sender, RoutedEventArgs e) => await LoadSourcesAsync();

    private async Task LoadSourcesAsync()
    {
        if (_isClosed || _account is not { IsLoggedIn: true }) return;
        RefreshSourcesButton.IsEnabled = false;
        try
        {
            _folders = await _apiClient.GetFavoriteFoldersAsync(_account.Mid, _windowCts.Token);
            if (_isClosed) return;
            BuildSourceChecklist();
            UpdateSourceSummaryHeader();
        }
        catch (Exception) { if (_watchLaterCheck is null) { _folders = []; BuildSourceChecklist(); } }
        finally { if (!_isClosed && !_isScanning) RefreshSourcesButton.IsEnabled = true; }
    }

    private void BuildSourceChecklist()
    {
        SourceChecklistHost.Children.Clear();
        SourceChecklistHost.RowDefinitions.Clear();
        SourceChecklistHost.ColumnDefinitions.Clear();
        _folderCheckBoxes.Clear();
        bool hasSaved = TryApplyRememberedSourcesToChecklist(out bool wl, out var fids);

        _watchLaterCheck = CreateSourceChecklistItem(UiText.Get("稍后再看"), UiText.Get("稍后再看"), hasSaved ? wl : true, tag: null);
        _watchLaterCheck.Click += (_, _) => { UpdateSourceSummaryHeader(); UpdateSourcePanelVisibility(); PersistRememberedScanOptions(); };

        foreach (var f in _folders)
        {
            string label = $"{f.Title} ({f.MediaCount})";
            var cb = CreateSourceChecklistItem(label, label, hasSaved && fids.Contains(f.MediaId), tag: f);
            cb.Click += (_, _) => { UpdateSourceSummaryHeader(); UpdateSourcePanelVisibility(); PersistRememberedScanOptions(); };
            _folderCheckBoxes.Add(cb);
        }

        ArrangeSourceChecklistGrid();
    }

    private CheckBox CreateSourceChecklistItem(string text, string tooltip, bool isChecked, object? tag)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 13,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        var cb = new CheckBox
        {
            Content = label,
            IsChecked = isChecked,
            MinWidth = 0,
            Height = 36,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(8, 0, 4, 0),
            Tag = tag
        };
        ToolTipService.SetToolTip(cb, tooltip);
        return cb;
    }

    private void ArrangeSourceChecklistGrid()
    {
        SourceChecklistHost.Children.Clear();
        SourceChecklistHost.RowDefinitions.Clear();
        SourceChecklistHost.ColumnDefinitions.Clear();
        if (_watchLaterCheck is null) return;

        int cols = Math.Clamp(_sourceChecklistColumns, 2, 3);
        for (int c = 0; c < cols; c++)
            SourceChecklistHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var allBoxes = new List<CheckBox>(1 + _folderCheckBoxes.Count) { _watchLaterCheck };
        allBoxes.AddRange(_folderCheckBoxes);

        int rows = (int)Math.Ceiling(allBoxes.Count / (double)cols);
        for (int r = 0; r < rows; r++)
            SourceChecklistHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(36) });

        for (int i = 0; i < allBoxes.Count; i++)
        {
            var cb = allBoxes[i];
            Grid.SetRow(cb, i / cols);
            Grid.SetColumn(cb, i % cols);
            SourceChecklistHost.Children.Add(cb);
        }
    }

    private void LogoutButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isScanning || _isExecuting) return;
        ClearCachedQr();
        CancelRestoreBackfill();
        CancelLoadedCoverAutoScore();
        CancelScan();
        if (_checkpointStore.Load() is { Mode: BilibiliCheckpointMode.BuiltIn }) { Interlocked.Increment(ref _checkpointWriteEpoch); _checkpointStore.Delete(); }
        _activeRestoredCheckpoint = null;
        _activeScannedSources = null;
        HideRestoreBanner();
        _coordinator.Clear();
        _apiClient.Logout();
        _account = null;
        _folders = [];
        AccountAvatarImage.Source = null;
        LoggedInSourcePanel.Visibility = Visibility.Collapsed;
        QrLoginCard.Visibility = Visibility.Visible;
        _sourcePanelExpanded = true;
        UpdateSourceSummaryHeader();
        UpdateSourcePanelVisibility();
        RefreshAllViews(preserveSelection: false);
        _ = RefreshQrCodeAsync();
    }

    private void CompactRescanButton_Click(object sender, RoutedEventArgs e)
    {
        bool canResume = _activeRestoredCheckpoint is { IsComplete: false } cp
            && GetRemainingQueueCount(cp) > 0
            && (_mode == HarvestMode.AiBridge
                || BilibiliCompareViewModel.AreSameSourceScope(_lastSelectedSources, cp.SelectedSources));
        if (canResume && _activeRestoredCheckpoint is { } resumeCp) _ = ResumeFromCheckpointAsync(resumeCp);
        else if (_mode == HarvestMode.AiBridge) { _sourcePanelExpanded = true; UpdateSourcePanelVisibility(); }
        else StartScanButton_Click(sender, e);
    }

    private async void StartScanButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isScanning || _isExecuting || _account is not { IsLoggedIn: true }) return;
        bool wl = _watchLaterCheck?.IsChecked == true;
        var folders = _folderCheckBoxes.Where(cb => cb.IsChecked == true && cb.Tag is BilibiliFavoriteFolder).Select(cb => (BilibiliFavoriteFolder)cb.Tag).ToArray();
        if (!wl && folders.Length == 0) { _options.ShowToast(UiText.Get("请选择扫描来源"), UiText.Get("至少勾选「稍后再看」或一个收藏夹。")); return; }
        UpdateSourceSummaryHeader();
        var scanOptions = BuildHarvestOptions();
        await RunScanCoreAsync((progress, ct) => _coordinator.ScanSelectedSourcesAsync(
            wl, folders, scanOptions, progress, item => OnLiveScanItem(item), ct, _ =>
            {
                if (!_isClosed)
                    DispatcherQueue.TryEnqueue(() => { if (!_isClosed && _isScanning) UpdateSourceSummaryHeader(); });
                ScheduleBackgroundCheckpointFlush(false);
            }),
            preserveExisting: false);
    }

    private async Task ResumeFromCheckpointAsync(BilibiliHarvestCheckpoint cp)
    {
        var q = _coordinator.PendingVideoQueue.Count > 0 ? _coordinator.PendingVideoQueue : cp.PendingVideoQueue;
        if (q.Count == 0) return;
        var scanOptions = BuildHarvestOptions();
        await RunScanCoreAsync((progress, ct) => _coordinator.ResumeScanAsync(
            q, scanOptions, progress, item => OnLiveScanItem(item), ct),
            preserveExisting: true);
    }

    private async Task RunScanCoreAsync(Func<IProgress<string>, CancellationToken, Task<BilibiliHarvestAnalysisSummary>> run, bool preserveExisting)
    {
        CancelRestoreBackfill();
        CancelLoadedCoverAutoScore();
        CancelScan();
        _scanCts = new CancellationTokenSource();
        int runId = Interlocked.Increment(ref _scanEpoch);
        _isScanning = true;
        _scanCompletedCleanly = false;
        _sourcePanelExpanded = false;
        if (!preserveExisting)
        {
            _coordinator.ResetScanStateForNewScan();
            _activeScannedSources = _mode == HarvestMode.BuiltIn ? _lastSelectedSources : null;
            _activeRestoredCheckpoint = null;
            HideRestoreBanner();
        }
        else
        {
            _activeScannedSources ??= _mode == HarvestMode.BuiltIn ? _activeRestoredCheckpoint?.SelectedSources : null;
        }
        UpdateSourceSummaryHeader();
        UpdateSourcePanelVisibility();
        ScanProgressBar.Visibility = Visibility.Visible;
        ScanProgressBar.IsIndeterminate = true;
        CancelScanButton.Visibility = Visibility.Visible;
        SetScanControlsEnabled(false);

        var progress = new Progress<string>(m =>
        {
            // Strict RunId + _isScanning guard so late Progress callbacks NEVER overwrite completed/paused text.
            if (!_isClosed && _isScanning && runId == _scanEpoch)
                ProgressStatusText.Text = m;
        });

        bool shouldStartCompQueue = false;
        try
        {
            var summary = await run(progress, _scanCts.Token);
            if (_isClosed || runId != _scanEpoch) return;

            // Fixed completion order:
            // 1. Mark scan finished BEFORE refreshing UI controls & launching background compilation queue.
            _isScanning = false;
            _scanCompletedCleanly = true;
            ScanProgressBar.Visibility = Visibility.Collapsed;
            CancelScanButton.Visibility = Visibility.Collapsed;
            SetScanControlsEnabled(true);

            ProgressStatusText.Text = UiText.Format($"扫描完成 · {summary.TotalScanned} 条，找到 {summary.WallpaperVideosFound} 条壁纸视频");
            if (!_userSwitchedTab) _activeTab = PickBestInitialTab(summary);

            // 2. Persist final checkpoint & update _activeRestoredCheckpoint so stale "未完成 323/326" disappears immediately.
            _activeRestoredCheckpoint = PersistCheckpointSync(isComplete: true);
            if (_isHidden)
            {
                _pendingRefreshOnShow = true;
            }
            else
            {
                if (_activeRestoredCheckpoint is not null)
                    UpdateRestoreBannerVisuals(_activeRestoredCheckpoint);
                else
                    HideRestoreBanner();

                UpdateBucketVisuals();
                RefreshAllViews(preserveSelection: preserveExisting);
                UpdateSourceSummaryHeader();
                UpdateSourcePanelVisibility();
                UpdateExecutionBar();
                shouldStartCompQueue = true;
            }
        }
        catch (OperationCanceledException)
        {
            if (!_isClosed && runId == _scanEpoch)
            {
                _isScanning = false;
                int done = _coordinator.CurrentScanCompleted;
                int total = Math.Max(_coordinator.CurrentScanTotal, done);
                ProgressStatusText.Text = total > 0 ? UiText.Format($"已暂停 · {done}/{total}") : "";
                _activeRestoredCheckpoint = PersistCheckpointSync(isComplete: false);
                ScanProgressBar.Visibility = Visibility.Collapsed;
                CancelScanButton.Visibility = Visibility.Collapsed;
                SetScanControlsEnabled(true);
                if (_isHidden)
                {
                    _pendingRefreshOnShow = true;
                }
                else
                {
                    if (_activeRestoredCheckpoint is not null)
                        ShowRestoreBanner(_activeRestoredCheckpoint);
                    RefreshAllViews(true);
                    UpdateSourceSummaryHeader();
                    UpdateSourcePanelVisibility();
                    UpdateExecutionBar();
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed && runId == _scanEpoch)
            {
                _isScanning = false;
                ProgressStatusText.Text = "";
                ScanProgressBar.Visibility = Visibility.Collapsed;
                CancelScanButton.Visibility = Visibility.Collapsed;
                SetScanControlsEnabled(true);
                if (_isHidden)
                {
                    _pendingRefreshOnShow = true;
                }
                else
                {
                    UpdateSourceSummaryHeader();
                    UpdateSourcePanelVisibility();
                    UpdateExecutionBar();
                    _options.ShowToast(UiText.Get("扫描出错"), ex.Message);
                }
            }
        }
        finally
        {
            if (runId == _scanEpoch && _isScanning)
            {
                _isScanning = false;
                if (!_isClosed)
                {
                    ScanProgressBar.Visibility = Visibility.Collapsed;
                    CancelScanButton.Visibility = Visibility.Collapsed;
                    SetScanControlsEnabled(true);
                    if (_isHidden)
                    {
                        _pendingRefreshOnShow = true;
                    }
                    else
                    {
                        UpdateSourcePanelVisibility();
                        UpdateExecutionBar();
                    }
                }
            }
        }

        // 3. Launch background compilation queue ONLY AFTER _isScanning == false so it is never short-circuited!
        if (shouldStartCompQueue && !_isClosed && !_isHidden && runId == _scanEpoch)
            StartBackgroundCompilationQueue();
    }

    private void OnLiveScanItem(BilibiliHarvestItem item)
    {
        if (_isClosed) return;
        ApplyRowPolicy(item);
        long now = Environment.TickCount64;
        int sinceFlush = Interlocked.Increment(ref _itemsSinceLastCheckpointFlush);
        if (sinceFlush >= CheckpointFlushItemInterval
            || now - Volatile.Read(ref _lastCheckpointFlushTickMs) >= CheckpointFlushTimeIntervalMs)
        {
            ScheduleBackgroundCheckpointFlush(isComplete: false);
        }
        if (_isHidden) return;
        if (now - Volatile.Read(ref _lastLiveRefreshTickMs) < 350) return;
        Volatile.Write(ref _lastLiveRefreshTickMs, now);
        DispatcherQueue.TryEnqueue(() => { if (!_isClosed && !_isHidden && _isScanning) RefreshAllViews(preserveSelection: true); });
    }

    private void CancelScanButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isExecuting)
            CancelExecution();
        if (_isScanning)
            CancelScan();
    }

    private void CancelScan()
    {
        CancelBackgroundCompilationQueue();
        if (_scanCts is not null) { try { _scanCts.Cancel(); } catch (ObjectDisposedException) { } _scanCts.Dispose(); _scanCts = null; }
    }

    private void CancelBackgroundCompilationQueue()
    {
        _compilationQueue.Clear();
        _isCompilationQueueRunning = false;
        if (_compilationQueueCts is not null) { try { _compilationQueueCts.Cancel(); } catch (ObjectDisposedException) { } _compilationQueueCts.Dispose(); _compilationQueueCts = null; }
    }

    private void StartBackgroundCompilationQueue()
    {
        if (_isClosed || _isScanning || _isCompilationQueueRunning) return;
        string[] unresolved = _coordinator.GetUnresolvedCompilationKeys();
        if (unresolved.Length == 0) return;
        // Construct immutable options on UI thread BEFORE entering Task.Run (never touch WinUI controls off-thread!).
        var queueOptions = BuildHarvestOptions();
        _compilationQueue.EnqueueRange(unresolved);
        _isCompilationQueueRunning = true;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        _compilationQueueCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await _coordinator.RunBackgroundCompilationQueueAsync(_compilationQueue, queueOptions, (item, state) =>
                {
                    if (state == CompilationResolveState.Resolved)
                        DispatcherQueue.TryEnqueue(() => { if (!_isClosed && !_isHidden && ReferenceEquals(CurrentItem, item)) BindWorkspaceForItem(item); });
                }, cts.Token);
            }
            catch (OperationCanceledException) { }
            finally { if (ReferenceEquals(_compilationQueueCts, cts)) { _compilationQueueCts = null; _isCompilationQueueRunning = false; cts.Dispose(); } }
        });
    }

    private void CopyAiPromptButton_Click(object sender, RoutedEventArgs e)
    {
        CopyTextToClipboard(BilibiliAiBridge.GenerateAiAgentPrompt());
        _options.ShowToast(UiText.Get("已复制提示词"), UiText.Get("可粘贴给外部浏览器或 AI 工具。"));
    }

    private async void ExportPendingJsonButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed) return;
        var btn = sender as Button;
        if (btn is not null) btn.IsEnabled = false;
        try
        {
            var pending = _coordinator.GetPendingVideosForAiExport();
            if (pending.Count == 0) pending = _coordinator.Items.Select(i => i.Video).ToArray();
            if (pending.Count == 0) return;
            string? saved = await SaveJsonWithPickerAsync($"bilibili-pending-{DateTime.Now:yyyyMMdd-HHmm}.json", BilibiliAiBridge.ExportPendingForAiJson(pending));
            if (saved is not null && !_isClosed)
            {
                CopyTextToClipboard(BilibiliAiBridge.GenerateAiAgentPrompt(saved));
                _options.ShowToast(UiText.Get("已导出并复制提示词"), System.IO.Path.GetFileName(saved));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed)
                _options.ShowToast(UiText.Get("导出失败"), ex.Message);
        }
        finally
        {
            if (!_isClosed && btn is not null) btn.IsEnabled = true;
        }
    }

    private async void ImportAiClipboardButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed || _isScanning || _isExecuting) return;
        var btn = sender as Button;
        if (btn is not null) btn.IsEnabled = false;
        try
        {
            var data = Clipboard.GetContent();
            if (!data.Contains(StandardDataFormats.Text))
            {
                _options.ShowToast(UiText.Get("导入失败"), UiText.Get("剪贴板中没有文本内容。"));
                return;
            }
            string raw = await data.GetTextAsync();
            if (_isClosed || _isScanning || _isExecuting) return;
            await RunAiImportAsync(raw);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed)
                _options.ShowToast(UiText.Get("读取剪贴板失败"), ex.Message);
        }
        finally
        {
            if (!_isClosed && btn is not null) btn.IsEnabled = true;
        }
    }

    private async void ImportAiFileButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed || _isScanning || _isExecuting) return;
        var btn = sender as Button;
        if (btn is not null) btn.IsEnabled = false;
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
                _options.ShowToast(UiText.Get("导入文件失败"), ex.Message);
        }
        finally
        {
            if (!_isClosed && btn is not null) btn.IsEnabled = true;
        }
    }

    private async Task RunAiImportAsync(string rawJson)
    {
        var importOptions = BuildHarvestOptions();
        await RunScanCoreAsync(async (progress, ct) =>
        {
            var (_, summary) = await _coordinator.ImportAiHarvestJsonAsync(rawJson, importOptions, progress, item => OnLiveScanItem(item), ct);
            return summary;
        }, preserveExisting: false);
    }

    private void ApplyRestoredSourcesToUi(BilibiliCheckpointSources sources)
    {
        if (_watchLaterCheck is not null) _watchLaterCheck.IsChecked = sources.IncludeWatchLater;
        if (_folderCheckBoxes.Count > 0)
        {
            var idSet = new HashSet<long>(sources.FavoriteFolderIds ?? []);
            foreach (var cb in _folderCheckBoxes)
                if (cb.Tag is BilibiliFavoriteFolder f) cb.IsChecked = idSet.Contains(f.MediaId);
        }
        _lastSelectedSources = sources;
    }

    private void ApplyRestoredFilterStateToUi(BilibiliCheckpointFilterState fs)
    {
        _suppressFilterEvents = true;
        try
        {
            MaxScanCombo.Text = fs.MaxVideosToScan <= 0 ? UiText.Get("不限") : fs.MaxVideosToScan.ToString(CultureInfo.InvariantCulture);
            CoverOcrCheck.IsChecked = fs.EnableCoverOcr;
        }
        finally { _suppressFilterEvents = false; }
        CaptureCurrentFilterState();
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
}
