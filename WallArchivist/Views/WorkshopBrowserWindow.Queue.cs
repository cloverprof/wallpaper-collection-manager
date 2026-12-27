using System.Collections.ObjectModel;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Classification;
using WallArchivist.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
    private enum QueueItemState
    {
        Queued,
        Subscribing,
        Downloading,
        Pending,
        Installed,
        Failed
    }

    private sealed class QueueEntry
    {
        public required ulong Id { get; init; }
        public required string Title { get; init; }
        public required long EstimatedBytes { get; init; }
        public ImageSource? StaticThumbnail { get; set; }
        public QueueItemState State { get; set; } = QueueItemState.Queued;
        public ulong BytesDownloaded { get; set; }
        public ulong BytesTotal { get; set; }
        public string? ErrorCode { get; set; }
        public string? ErrorText { get; set; }
        public DateTimeOffset? ActiveSinceUtc { get; set; }
        public DateTimeOffset LastProgressUtc { get; set; } = DateTimeOffset.UtcNow;
        public ulong LastObservedBytes { get; set; }
        public bool IsStalled { get; set; }
        public double ProgressPercent => BytesTotal > 0 ? Math.Clamp(BytesDownloaded * 100.0 / BytesTotal, 0, 100) : 0;
    }

    private readonly ObservableCollection<QueueEntry> _queueEntries = [];
    private readonly Dictionary<ulong, QueueEntry> _queueIdIndex = [];
    private long? _freeBytes;
    private readonly DispatcherTimer _queuePollTimer = new() { Interval = TimeSpan.FromMilliseconds(1200) };
    private readonly DispatcherTimer _refreshDebounceTimer = new() { Interval = TimeSpan.FromMilliseconds(2000) };
    private bool _queuePopoverOpen;
    private bool _queueSubmitInFlight;
    private bool _queuePollingInFlight;
    private int _consecutiveQueuePollFailures;

    private void InitializeQueueAndModes()
    {
        UiFlyouts.Decorate(QueueFlyout);
        UiFlyouts.Decorate(SettingsFlyout);
        UiFlyouts.Decorate(RatingSafetyFlyout);

        QueueFlyout.Opening += (_, _) =>
        {
            _queuePopoverOpen = true;
            RenderQueueList();
        };
        QueueFlyout.Closed += (_, _) => _queuePopoverOpen = false;

        QueueListHost.ItemTemplate = new QueueRowFactory(this);
        QueueListHost.ItemsSource = _queueEntries;
        _queuePollTimer.Tick += OnQueuePollTimerTick;
        _refreshDebounceTimer.Tick += OnRefreshDebounceTimerTick;

        if (_options.EmbeddedScreenshotView is { } embedded)
        {
            ScreenshotPlaceholderPanel.Visibility = Visibility.Collapsed;
            ScreenshotHostGrid.Children.Add(embedded);
        }
        UpdateBatchLinksCount();
    }

    private bool IsItemDownloading(ulong id, out double percent)
    {
        percent = 0;
        _queueIdIndex.TryGetValue(id, out var entry);
        if (entry is { State: QueueItemState.Downloading })
        {
            percent = entry.ProgressPercent;
            return true;
        }
        return false;
    }

    private bool IsItemQueuedOrSubscribed(ulong id) =>
        _queueIdIndex.ContainsKey(id);

    private ImageSource? TryGetStaticCardThumbnail(ulong id)
    {
        foreach (var holder in _realizedCards)
        {
            if (holder.BoundItem?.Id == id && holder.BoundPreview is { IsAnimatedGif: false, IsDisposed: false } p)
                return p.Source;
        }
        return null;
    }

    private void SelectAllEligibleButton_Click(object sender, RoutedEventArgs e)
    {
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        foreach (var bi in _visibleItems)
        {
            bool installed = _options.IsLocallyInstalled?.Invoke(bi.Id) == true || bi.Item.IsInstalledOnSteam;
            bool queued = IsItemQueuedOrSubscribed(bi.Id) || bi.Item.IsSubscribedOnSteam;
            if (!installed && !queued && _ratingFilter.Allows(bi.Item.Rating) && CanPreview(bi.Item.Rating))
                _selectedItems[bi.Id] = bi;
        }
        RefreshRealizedCardStates();
        UpdateSelectionSummary();
    }

    private void ClearSelectionButton_Click(object sender, RoutedEventArgs e)
    {
        _selectedItems.Clear();
        RefreshRealizedCardStates();
        UpdateSelectionSummary();
    }

    private void UpdateSelectionSummary()
    {
        int count = 0;
        long total = 0;
        bool unknown = false;
        foreach (var item in _selectedItems.Values)
        {
            if (!_ratingFilter.Allows(item.Item.Rating)) continue;
            count++;
            long size = item.Item.FileSizeBytes;
            unknown |= size <= 0;
            if (size > 0) total += Math.Min(size, long.MaxValue - total);
        }

        string estimate = total == 0 ? UiText.Get("大小待计算")
            : WallpaperDiskSize.FormatCompact(total) + (unknown ? " +" : "");
        string summaryText = count == 0 ? "" : UiText.Format($"已选 {count} 项 · 预计 {estimate}");
        if (count > 0 && _freeBytes is { } freeBytes)
        {
            string freeStr = WallpaperDiskSize.FormatCompact(freeBytes);
            summaryText = UiText.Format($"已选 {count} 项 · 预计 {estimate}（剩余 {freeStr}）");
        }
        SelectionSummaryText.Text = summaryText;

        bool wasVisible = FloatingSelectionBar.Visibility == Visibility.Visible;
        bool showBar = count > 0;
        FloatingSelectionBar.Visibility = showBar ? Visibility.Visible : Visibility.Collapsed;
        if (showBar && !wasVisible) SlideIn(FloatingSelectionBar, 0, 14);

        SubscribeSelectedButton.IsEnabled = count > 0;
        ToolTipService.SetToolTip(SubscribeSelectedButton, count > 0
            ? UiText.Get("订阅并让 Steam 开始下载已勾选的工坊作品。")
            : UiText.Get("请先勾选至少一项可订阅的工坊壁纸。"));
        ClearSelectionButton.IsEnabled = _selectedItems.Count > 0;
        ToolTipService.SetToolTip(ClearSelectionButton, _selectedItems.Count > 0
            ? UiText.Get("清空当前已勾选的所有工坊壁纸。")
            : UiText.Get("当前未勾选任何项。"));
        DiskBudgetBar.Visibility = count > 0 && _freeBytes.HasValue ? Visibility.Visible : Visibility.Collapsed;
        UpdateDockLayout(Root.ActualWidth);
        ToolTipService.SetToolTip(BudgetHost, count > 0 ? summaryText : DiskSpaceText.Text);
        if (_freeBytes is not { } free) return;

        double ratio = free == 0 ? 1 : (double)total / free;
        var tint = ratio >= 1 ? _dangerRedBrush : ratio >= 0.8 || unknown ? _warnAmberBrush : _safeGreenBrush;
        DiskBudgetBar.Foreground = tint;
        DiskSpaceText.Foreground = count > 0 ? tint : _textSecondaryBrush;
        DiskBudgetBar.Value = Math.Clamp(ratio * 100, 0, 100);
        AutomationProperties.SetName(DiskBudgetBar, summaryText);
        if (count > 0 && total > free)
        {
            ShowDiagnosticBanner(WorkshopDiagnostics.DiskSpaceLow(total, free));
        }
        else
        {
            HideDiagnosticBanner(WorkshopErrorCodes.DiskFull);
        }
    }

    private int _diskSpaceProbeEpoch;

    private void UpdateDiskSpaceSummary()
    {
        int epoch = Interlocked.Increment(ref _diskSpaceProbeEpoch);
        int hideEpoch = Volatile.Read(ref _hideEpoch);
        string? root;
        try
        {
            root = _options.GetDownloadDriveRoot?.Invoke();
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            root = null;
        }

        if (string.IsNullOrWhiteSpace(root))
        {
            _freeBytes = null;
            DiskSpaceText.Text = "";
            return;
        }

        var dispatcher = DispatcherQueue;
        _ = Task.Run(() =>
        {
            long? available = null;
            try
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady)
                    available = drive.AvailableFreeSpace;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
            {
                available = null;
            }

            if (_isClosed || Volatile.Read(ref _diskSpaceProbeEpoch) != epoch || Volatile.Read(ref _hideEpoch) != hideEpoch)
                return;

            dispatcher.TryEnqueue(() =>
            {
                if (IsClosingOrHidden || Volatile.Read(ref _diskSpaceProbeEpoch) != epoch || Volatile.Read(ref _hideEpoch) != hideEpoch)
                    return;
                _freeBytes = available;
                if (available is { } bytes)
                {
                    string free = WallpaperDiskSize.FormatCompact(bytes);
                    DiskSpaceText.Text = UiText.Format($"可用空间 {free}");
                }
                else
                {
                    DiskSpaceText.Text = "";
                }
                UpdateDockLayout(Root.ActualWidth);
            });
        });
    }

    private void SubscribeSelectedButton_Click(object sender, RoutedEventArgs e)
    {
        var items = _selectedItems.Values.Where(i => _ratingFilter.Allows(i.Item.Rating)).ToList();
        if (items.Count == 0) return;
        _selectedItems.Clear();
        EnqueueItems(items, startImmediately: true);
        RefreshRealizedCardStates();
        UpdateSelectionSummary();
    }

    private void EnqueueItems(IReadOnlyList<WorkshopBrowseItem> items, bool startImmediately)
    {
        int added = 0;
        string? firstTitle = null;
        foreach (var bi in items)
        {
            if (bi.Id == 0 || _queueIdIndex.ContainsKey(bi.Id)) continue;
            string title = string.IsNullOrWhiteSpace(bi.Title) ? $"#{bi.Id}" : bi.Title;
            firstTitle ??= title;
            var entry = new QueueEntry
            {
                Id = bi.Id,
                Title = title,
                EstimatedBytes = Math.Max(0, bi.Item.FileSizeBytes),
                StaticThumbnail = TryGetStaticCardThumbnail(bi.Id)
            };
            _queueIdIndex.Add(bi.Id, entry);
            _queueEntries.Add(entry);
            _selectedItems.Remove(bi.Id);
            added++;
        }
        if (added > 0)
        {
            // Never auto-open a full-width drawer: update the compact top-bar popover badge, pulse softly, and show lightweight feedback.
            UpdateSelectionSummary();
            RefreshRealizedCardStates();
            RenderQueueList();
            PulseElement(QueuePopoverButton);
            string toastBody = added == 1 && firstTitle is not null
                ? firstTitle
                : UiText.Format($"共 {added} 项，点击顶栏下载图标查看进度");
            _options.ShowToast?.Invoke(UiText.Get("已加入下载队列"), toastBody);
        }
        if (startImmediately)
            _ = ProcessPendingQueueAsync();
    }

    private async Task ProcessPendingQueueAsync()
    {
        if (_queueSubmitInFlight || _isClosed) return;
        _queueSubmitInFlight = true;
        try
        {
            while (!_isClosed && !_windowCts.IsCancellationRequested)
            {
                var pendingIds = _queueEntries
                    .Where(e => e.State == QueueItemState.Queued)
                    .Select(e => e.Id)
                    .ToArray();
                if (pendingIds.Length == 0) break;

                var batchSet = pendingIds.ToHashSet();
                var now = DateTimeOffset.UtcNow;
                foreach (var e in _queueEntries)
                {
                    if (batchSet.Contains(e.Id) && e.State == QueueItemState.Queued)
                    {
                        e.State = QueueItemState.Subscribing;
                        e.ErrorCode = null;
                        e.ErrorText = null;
                        e.IsStalled = false;
                        e.ActiveSinceUtc = now;
                        e.LastProgressUtc = now;
                    }
                }
                RenderQueueList();

                using var batchTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
                batchTimeoutCts.CancelAfter(TimeSpan.FromSeconds(35));
                try
                {
                    _options.OnBeforeSubscribe?.Invoke(pendingIds);
                    var result = await _options.Gateway.SubscribeChunkedAsync(
                        pendingIds,
                        expandCollections: true,
                        triggerDownload: true,
                        chunkSize: LiveWorkshopBrowserGateway.DefaultSubscribeChunkSize,
                        progress: null,
                        batchTimeoutCts.Token);

                    if (_isClosed) return;
                    foreach (var entry in _queueEntries)
                    {
                        if (!batchSet.Contains(entry.Id)) continue;
                        if (result.Succeeded.Contains(entry.Id) || result.AlreadySubscribed.Contains(entry.Id))
                        {
                            entry.State = QueueItemState.Pending;
                            entry.ActiveSinceUtc = DateTimeOffset.UtcNow;
                            entry.LastProgressUtc = DateTimeOffset.UtcNow;
                            entry.IsStalled = false;
                        }
                        else if (result.ExpandedCollections > 0
                            && !result.Unconfirmed.Contains(entry.Id)
                            && !result.NotAttempted.Contains(entry.Id))
                        {
                            entry.State = QueueItemState.Installed;
                            entry.IsStalled = false;
                        }
                        else if (result.Unconfirmed.Contains(entry.Id) || result.NotAttempted.Contains(entry.Id))
                        {
                            var unconf = WorkshopDiagnostics.SteamInitFailed("UnconfirmedSubscription");
                            entry.State = QueueItemState.Failed;
                            entry.ErrorCode = unconf.Code;
                            entry.ErrorText = UiText.Format($"[{unconf.Code}] Steam 未确认订阅，请检查 Steam 在线状态。");
                        }
                        else if (entry.State == QueueItemState.Subscribing)
                        {
                            var missing = WorkshopDiagnostics.SteamInitFailed("MissingSubscriptionAck");
                            entry.State = QueueItemState.Failed;
                            entry.ErrorCode = missing.Code;
                            entry.ErrorText = UiText.Format($"[{missing.Code}] 未收到 Steam 订阅回执，请重试。");
                        }
                    }
                    _consecutiveQueuePollFailures = 0;
                    if (!_queuePollTimer.IsEnabled && _queueEntries.Any(e => e.State is QueueItemState.Pending or QueueItemState.Downloading))
                        _queuePollTimer.Start();
                }
                catch (OperationCanceledException) when (_isClosed || _windowCts.IsCancellationRequested) { return; }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (!_isClosed)
                    {
                        bool userCanceled = _windowCts.IsCancellationRequested && !batchTimeoutCts.IsCancellationRequested;
                        var diag = WorkshopDiagnostics.Classify(ex, hasUserApiKey: _hasSavedApiKey, isUserCanceled: userCanceled);
                        foreach (var entry in _queueEntries.Where(e => batchSet.Contains(e.Id) && e.State == QueueItemState.Subscribing))
                        {
                            entry.State = QueueItemState.Failed;
                            entry.ErrorCode = diag.Code;
                            entry.ErrorText = diag.FormatCompactLine();
                        }
                        if (diag.Code is WorkshopErrorCodes.SteamNotRunning or WorkshopErrorCodes.SteamNotLoggedIn)
                            ShowDiagnosticBanner(diag, UiText.Get("启动 Steam"), TriggerLaunchSteam);
                        else
                            ShowDiagnosticBanner(diag, UiText.Get("重试失败项"), () => QueueRetryAllButton_Click(this, new RoutedEventArgs()));
                    }
                }

                if (!IsClosingOrHidden)
                {
                    RenderQueueList();
                    RefreshRealizedCardStates();
                }
            }
        }
        finally
        {
            _queueSubmitInFlight = false;
            if (!IsClosingOrHidden)
            {
                try
                {
                    RenderQueueList();
                    RefreshRealizedCardStates();
                }
                catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
            }
        }
    }

    private async Task PollQueueDownloadsAsync()
    {
        if (_isClosed || _queuePollingInFlight) return;
        var trackIds = _queueEntries
            .Where(e => e.State is QueueItemState.Pending or QueueItemState.Downloading)
            .Select(e => e.Id)
            .ToArray();
        if (trackIds.Length == 0)
        {
            _queuePollTimer.Stop();
            return;
        }

        _queuePollingInFlight = true;
        bool anyCompleted = false;
        int stalledCount = 0;
        var now = DateTimeOffset.UtcNow;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var statuses = await _options.Gateway.GetDownloadStatusesAsync(trackIds, timeoutCts.Token);
            if (IsClosingOrHidden) return;
            _consecutiveQueuePollFailures = 0;
            foreach (var entry in _queueEntries)
            {
                if (!statuses.TryGetValue(entry.Id, out var st)) continue;
                entry.BytesDownloaded = st.BytesDownloaded;
                entry.BytesTotal = st.BytesTotal;
                if (st.IsInstalled && !st.IsDownloading)
                {
                    if (entry.State != QueueItemState.Installed)
                        anyCompleted = true;
                    entry.State = QueueItemState.Installed;
                    entry.IsStalled = false;
                    entry.ErrorCode = null;
                    entry.ErrorText = null;
                }
                else if (st.IsDownloading)
                {
                    entry.State = QueueItemState.Downloading;
                    if (st.BytesDownloaded > entry.LastObservedBytes)
                    {
                        entry.LastObservedBytes = st.BytesDownloaded;
                        entry.LastProgressUtc = now;
                        entry.IsStalled = false;
                        entry.ErrorCode = null;
                        entry.ErrorText = null;
                    }
                    else
                    {
                        var threshold = st.BytesTotal == 0 ? TimeSpan.FromSeconds(45) : TimeSpan.FromSeconds(60);
                        if ((now - entry.LastProgressUtc) >= threshold)
                        {
                            entry.IsStalled = true;
                            entry.ErrorCode = WorkshopErrorCodes.SteamDownloadStalled;
                            entry.ErrorText = WorkshopDiagnostics.SteamDownloadStalled(1).FormatCompactLine();
                            stalledCount++;
                        }
                    }
                }
                else if (st.IsDownloadPending || st.IsSubscribed)
                {
                    entry.State = QueueItemState.Pending;
                    if ((now - entry.LastProgressUtc) >= TimeSpan.FromSeconds(45))
                    {
                        entry.IsStalled = true;
                        entry.ErrorCode = WorkshopErrorCodes.SteamDownloadStalled;
                        entry.ErrorText = WorkshopDiagnostics.SteamDownloadStalled(1).FormatCompactLine();
                        stalledCount++;
                    }
                }
            }
            if (stalledCount > 0)
            {
                var stalledDiag = WorkshopDiagnostics.SteamDownloadStalled(stalledCount);
                ShowDiagnosticBanner(stalledDiag, UiText.Get("启动 Steam"), TriggerLaunchSteam);
            }
            else
            {
                HideDiagnosticBanner(WorkshopErrorCodes.SteamDownloadStalled);
            }
            if (anyCompleted)
            {
                UpdateDiskSpaceSummary();
                UpdateSelectionSummary();
                _refreshDebounceTimer.Stop();
                _refreshDebounceTimer.Start();
            }
            RenderQueueList();
            RefreshRealizedCardStates();
        }
        catch (OperationCanceledException) when (_isClosed || _windowCts.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _consecutiveQueuePollFailures++;
            var diag = WorkshopDiagnostics.Classify(ex);
            bool fatal = diag.Code is WorkshopErrorCodes.SteamNotRunning
                or WorkshopErrorCodes.SteamNotLoggedIn
                or WorkshopErrorCodes.WeNotInstalled
                or WorkshopErrorCodes.DiskFull;
            if (fatal || _consecutiveQueuePollFailures >= 3)
            {
                _queuePollTimer.Stop();
                foreach (var entry in _queueEntries.Where(e => e.State is QueueItemState.Pending or QueueItemState.Downloading))
                {
                    entry.IsStalled = true;
                    entry.ErrorCode = diag.Code;
                    entry.ErrorText = diag.FormatCompactLine();
                }
                if (diag.Code is WorkshopErrorCodes.SteamNotRunning or WorkshopErrorCodes.SteamNotLoggedIn)
                    ShowDiagnosticBanner(diag, UiText.Get("启动 Steam"), TriggerLaunchSteam);
                else
                    ShowDiagnosticBanner(diag, UiText.Get("重试"), () =>
                    {
                        HideDiagnosticBanner(diag.Code);
                        var resetAt = DateTimeOffset.UtcNow;
                        foreach (var entry in _queueEntries.Where(e => e.State is QueueItemState.Pending or QueueItemState.Downloading))
                        {
                            entry.IsStalled = false;
                            entry.ErrorCode = null;
                            entry.ErrorText = null;
                            entry.LastProgressUtc = resetAt;
                        }
                        _consecutiveQueuePollFailures = 0;
                        RenderQueueList();
                        _queuePollTimer.Start();
                        _ = PollQueueDownloadsAsync();
                    });
                RenderQueueList();
            }
            System.Diagnostics.Debug.WriteLine($"Workshop queue poll warning ({diag.Code}): {ex.GetType().Name}");
        }
        finally
        {
            _queuePollingInFlight = false;
        }
    }

    private void UpdateQueueToggleText()
    {
        int active = _queueEntries.Count(e => e.State is not QueueItemState.Installed);
        int downloading = _queueEntries.Count(e => e.State is QueueItemState.Subscribing or QueueItemState.Downloading or QueueItemState.Pending);
        int failed = _queueEntries.Count(e => e.State == QueueItemState.Failed || e.IsStalled);
        int total = _queueEntries.Count;

        if (active > 0)
        {
            QueueCountText.Text = active > 99 ? "99+" : active.ToString();
            QueueCountBadge.Background = failed > 0 && downloading == 0 ? _dangerRedBrush : _accentBrush;
            QueueCountBadge.Visibility = Visibility.Visible;
            QueueActiveDot.Visibility = downloading > 0 ? Visibility.Visible : Visibility.Collapsed;
            QueueHeaderStatusText.Text = UiText.Format($"· {active} 进行中");
            NameAction(QueuePopoverButton, UiText.Format($"下载队列（{active} 进行中）"));
        }
        else
        {
            QueueCountBadge.Visibility = Visibility.Collapsed;
            QueueActiveDot.Visibility = Visibility.Collapsed;
            QueueHeaderStatusText.Text = total > 0 ? UiText.Format($"· {total} 已完成") : "";
            NameAction(QueuePopoverButton, UiText.Get("下载队列"));
        }
        UpdateTitleBarPassthroughRects();
    }

    private void QueueRetryAllButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (var entry in _queueEntries.Where(q => q.State == QueueItemState.Failed || q.IsStalled))
        {
            entry.State = QueueItemState.Queued;
            entry.IsStalled = false;
            entry.ErrorCode = null;
            entry.ErrorText = null;
            entry.LastProgressUtc = DateTimeOffset.UtcNow;
        }
        HideDiagnosticBanner(WorkshopErrorCodes.SteamDownloadStalled);
        RenderQueueList();
        _ = ProcessPendingQueueAsync();
    }

    private void QueueClearDoneButton_Click(object sender, RoutedEventArgs e)
    {
        for (int i = _queueEntries.Count - 1; i >= 0; i--)
        {
            if (_queueEntries[i].State == QueueItemState.Installed)
            {
                _queueIdIndex.Remove(_queueEntries[i].Id);
                _queueEntries.RemoveAt(i);
            }
        }
        UpdateQueueToggleText();
        RenderQueueList();
        RefreshRealizedCardStates();
    }

    private void RenderQueueList()
    {
        UpdateQueueToggleText();
        QueueEmptyHost.Visibility = _queueEntries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        bool hasFailed = _queueEntries.Any(q => q.State == QueueItemState.Failed || q.IsStalled);
        QueueRetryAllButton.IsEnabled = hasFailed;
        ToolTipService.SetToolTip(QueueRetryAllButton, hasFailed
            ? UiText.Get("重试下载队列中所有失败的订阅项。")
            : UiText.Get("当前下载队列没有失败项。"));
        QueueClearDoneButton.IsEnabled = _queueEntries.Any(q => q.State == QueueItemState.Installed);
        if (_activeDetailItem is { } detail && _detailDrawerOpen) UpdateDetailActions(detail);
        if (!_queuePopoverOpen) return;
        foreach (var row in _queueRows)
            if (row.Root.IsLoaded) UpdateQueueRow(row);
    }

    private async void OnQueuePollTimerTick(object? sender, object e)
    {
        if (_isClosed || _isHidden) { _queuePollTimer.Stop(); return; }
        await PollQueueDownloadsAsync();
    }

    private async void OnRefreshDebounceTimerTick(object? sender, object e)
    {
        _refreshDebounceTimer.Stop();
        if (_isClosed || _isHidden || AutoRefreshCheck.IsChecked != true) return;
        try
        {
            if (_options.OnLibraryRefreshRequestedAsync is { } refresh)
            {
                try { await refresh(_windowCts.Token); }
                catch (OperationCanceledException) { return; }
            }
            if (_isClosed || _isHidden) return;
            RefreshRealizedCardStates();
            RenderQueueList();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"WorkshopBrowserWindow.OnRefreshDebounceTimerTick failed: {ex.Message}");
        }
    }

    private void ClearQueueResourcesForHide()
    {
        _queuePollTimer.Stop();
        _refreshDebounceTimer.Stop();
        foreach (var entry in _queueEntries)
            entry.StaticThumbnail = null;
        bool hasActive = _queueEntries.Any(e => e.State is QueueItemState.Queued or QueueItemState.Subscribing or QueueItemState.Downloading or QueueItemState.Pending);
        if (!hasActive)
        {
            _queueEntries.Clear();
            _queueIdIndex.Clear();
        }
        QueueListHost.ItemsSource = null;
        _queueRows.Clear();
    }

    private void StopQueuePolling()
    {
        _queuePollTimer.Stop();
        _queuePollTimer.Tick -= OnQueuePollTimerTick;
        _refreshDebounceTimer.Stop();
        _refreshDebounceTimer.Tick -= OnRefreshDebounceTimerTick;
        foreach (var entry in _queueEntries)
            entry.StaticThumbnail = null;
        _queueEntries.Clear();
        _queueIdIndex.Clear();
        QueueListHost.ItemsSource = null;
        _queueRows.Clear();
    }

    // ─── Batch Links & Collections Mode ─────────────────────────────────────────

    private void BatchLinksInput_TextChanged(object sender, TextChangedEventArgs e) =>
        UpdateBatchLinksCount();

    private void UpdateBatchLinksCount()
    {
        var parsed = WorkshopSubscriptions.ParseWorkshopIds(BatchLinksInput.Text);
        int count = parsed.Ids.Length;
        BatchLinksCountText.Text = count > 0
            ? UiText.Format($"已识别 {count} 个工坊 ID")
            : UiText.Get("未识别到工坊 ID");
        ParseLinksToGalleryButton.IsEnabled = count > 0;
        QueueLinksDirectButton.IsEnabled = count > 0;
    }

    private async void PasteLinksButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var data = Clipboard.GetContent();
            if (!data.Contains(StandardDataFormats.Text)) return;
            string text = await data.GetTextAsync();
            if (_isClosed || string.IsNullOrWhiteSpace(text)) return;
            BatchLinksInput.Text = string.IsNullOrWhiteSpace(BatchLinksInput.Text)
                ? text
                : BatchLinksInput.Text + "\n" + text;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Paste links skipped: {ex.GetType().Name}");
        }
    }

    private async void ImportLinksFileButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker();
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            picker.FileTypeFilter.Add(".txt");
            picker.FileTypeFilter.Add(".md");
            picker.FileTypeFilter.Add(".csv");
            var file = await picker.PickSingleFileAsync();
            if (file is null || _isClosed) return;
            string content = await File.ReadAllTextAsync(file.Path);
            BatchLinksInput.Text = string.IsNullOrWhiteSpace(BatchLinksInput.Text)
                ? content
                : BatchLinksInput.Text + "\n" + content;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed) _options.ShowToast?.Invoke(UiText.Get("导入文件失败"), FormatFriendlyError(ex));
        }
    }

    private async void ImportSharePackButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed || _options.OpenSharePackImportAsync is not { } handler) return;
        try { await handler(Root.XamlRoot, this); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed) _options.ShowToast?.Invoke(UiText.Get("导入文件失败"), FormatFriendlyError(ex));
        }
    }

    private void ClearLinksButton_Click(object sender, RoutedEventArgs e) =>
        BatchLinksInput.Text = "";

    private async void ParseLinksToGalleryButton_Click(object sender, RoutedEventArgs e)
    {
        var parsed = WorkshopSubscriptions.ParseWorkshopIds(BatchLinksInput.Text);
        if (parsed.Ids.Length == 0 || IsClosingOrHidden) return;
        int hideEpoch = Volatile.Read(ref _hideEpoch);

        SwitchTab(WorkshopBrowserTab.Explore);
        ResetCoverFailureTracking();
        ClearErrorEmptyState();
        SetSearchBusy(true);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            var lookup = await _options.Gateway.QueryByIdsAsync(parsed.Ids, expandCollections: true, progress: null, timeoutCts.Token);
            if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch) return;
            _rawPageItems = lookup.Items.Select(static i => WorkshopBrowseItem.FromRemoteItem(i)).ToList();
            _currentPageData = new WorkshopBrowsePage(
                _rawPageItems,
                (uint)_rawPageItems.Count,
                1u,
                (uint)Math.Max(_rawPageItems.Count, 1),
                BackendSource: WorkshopSearchBackend.HttpDetailsApi);
            if (_rawPageItems.Count == 0 && lookup.UnavailableIds.Length > 0)
            {
                ClearVisibleItems();
                ShowErrorEmptyState(
                    WorkshopDiagnostics.NotFound(lookup.UnavailableIds.Length),
                    () => { ParseLinksToGalleryButton_Click(this, new RoutedEventArgs()); return Task.CompletedTask; });
                return;
            }
            RebuildVisibleItems();
            UpdateStatusAndPagination(_currentPageData);
        }
        catch (OperationCanceledException) when (IsClosingOrHidden || _windowCts.IsCancellationRequested) { }
        catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex) && IsClosingOrHidden) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!IsClosingOrHidden && Volatile.Read(ref _hideEpoch) == hideEpoch)
            {
                bool userCanceled = _windowCts.IsCancellationRequested && !timeoutCts.IsCancellationRequested;
                var diag = WorkshopDiagnostics.Classify(ex, hasUserApiKey: _hasSavedApiKey, isUserCanceled: userCanceled);
                ClearVisibleItems();
                ShowErrorEmptyState(
                    diag,
                    () => { ParseLinksToGalleryButton_Click(this, new RoutedEventArgs()); return Task.CompletedTask; });
                _options.ShowToast?.Invoke(UiText.Get("解析链接失败"), diag.FormatCompactLine());
            }
        }
        finally
        {
            if (!IsClosingOrHidden && Volatile.Read(ref _hideEpoch) == hideEpoch)
            {
                try { SetSearchBusy(false); }
                catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
            }
        }
    }

    private void QueueLinksDirectButton_Click(object sender, RoutedEventArgs e)
    {
        var parsed = WorkshopSubscriptions.ParseWorkshopIds(BatchLinksInput.Text);
        if (parsed.Ids.Length == 0) return;
        var stubs = parsed.Ids.Select(id => new WorkshopBrowseItem(
            new WorkshopRemoteItem(
                id, $"#{id}", "", 0, 0, 0, 0, 0, 0, 0, 0, 0, [], "",
                WallpaperContentRating.Unknown, null, null, null, false, false))).ToArray();
        EnqueueItems(stubs, startImmediately: true);
    }

    private async void OpenScreenshotLegacyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed || _options.OpenScreenshotModeFallbackAsync is not { } handler) return;
        try { await handler(Root.XamlRoot, this); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed) _options.ShowToast?.Invoke(UiText.Get("操作失败"), FormatFriendlyError(ex));
        }
    }
}
