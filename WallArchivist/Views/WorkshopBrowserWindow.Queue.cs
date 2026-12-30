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
    private sealed class QueueEntry : WorkshopQueueEntry
    {
        public ImageSource? StaticThumbnail { get; set; }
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
        if (entry is { State: WorkshopQueueEntryState.Downloading })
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
        IEnumerable<WorkshopBrowseItem> sourceItems =
            (_currentMode == WorkshopBrowseMode.MultiAuthor && _creatorViewMode == WorkshopCreatorViewMode.Folders)
                ? EnumerateVisibleFolderShelfItems()
                : _visibleItems;

        foreach (var bi in sourceItems)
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

    private static string FormatQueueSize(long bytes)
    {
        var size = MetricFormat.Size(bytes);
        return size.HasValue ? size.FullText : "0.0 MB";
    }

    private void UpdateSelectionSummary()
    {
        var budget = WorkshopBrowserQueueLogic.ComputeDiskBudget(_selectedItems.Values, _ratingFilter, _freeBytes);
        int count = budget.SelectedCount;
        long total = budget.TotalBytes;
        bool unknown = budget.HasUnknownSize;

        string estimate = total == 0 ? UiText.Get("大小待计算")
            : FormatQueueSize(total) + (unknown ? " +" : "");
        string summaryText = count == 0 ? "" : UiText.Format($"已选 {count} 项 · 预计 {estimate}");
        if (count > 0 && _freeBytes is { } freeBytes)
        {
            string freeStr = FormatQueueSize(freeBytes);
            summaryText = UiText.Format($"已选 {count} 项 · 约 {estimate} / 可用 {freeStr}");
        }
        SelectionSummaryText.Text = summaryText;

        // §2.3: ResultsHeader <=> SelectionHeader swap in place (same 36 DIP slot, zero shift).
        bool showSelection = count > 0;
        ResultsHeaderRow.Visibility = showSelection ? Visibility.Collapsed : Visibility.Visible;
        SelectionHeaderRow.Visibility = showSelection ? Visibility.Visible : Visibility.Collapsed;

        SubscribeSelectedButton.IsEnabled = count > 0;
        ToolTipService.SetToolTip(SubscribeSelectedButton, count > 0
            ? UiText.Get("订阅并让 Steam 开始下载已勾选的工坊作品。")
            : UiText.Get("请先勾选至少一项可订阅的工坊壁纸。"));
        ClearSelectionButton.IsEnabled = _selectedItems.Count > 0;
        ToolTipService.SetToolTip(ClearSelectionButton, _selectedItems.Count > 0
            ? UiText.Get("清空当前已勾选的所有工坊壁纸。")
            : UiText.Get("当前未勾选任何项。"));
        DiskBudgetBar.Visibility = count > 0 && _freeBytes.HasValue ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(BudgetHost, count > 0 ? summaryText : QueueDiskSpaceText.Text);
        if (_freeBytes is not { } free) return;

        double ratio = budget.UsageRatio;
        var tint = ratio >= 1 ? _dangerRedBrush : ratio >= 0.8 || unknown ? _warnAmberBrush : _safeGreenBrush;
        DiskBudgetBar.Foreground = tint;
        DiskBudgetBar.Value = Math.Clamp(ratio * 100, 0, 100);
        AutomationProperties.SetName(DiskBudgetBar, summaryText);
        if (budget.ExceedsFreeSpace)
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
            QueueDiskSpaceText.Text = "";
            QueueDiskSpaceText.Visibility = Visibility.Collapsed;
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
                    string free = FormatQueueSize(bytes);
                    QueueDiskSpaceText.Text = UiText.Format($"可用空间 {free}");
                    QueueDiskSpaceText.Visibility = Visibility.Visible;
                }
                else
                {
                    QueueDiskSpaceText.Text = "";
                    QueueDiskSpaceText.Visibility = Visibility.Collapsed;
                }
                if (_selectedItems.Count > 0)
                    UpdateSelectionSummary();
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

    private QueueEntry CreateQueueEntry(ulong id, string title, long estimatedBytes) => new()
    {
        Id = id,
        Title = title,
        EstimatedBytes = estimatedBytes,
        StaticThumbnail = TryGetStaticCardThumbnail(id)
    };

    private void EnqueueItems(IReadOnlyList<WorkshopBrowseItem> items, bool startImmediately)
    {
        int added = WorkshopBrowserQueueLogic.Enqueue(
            _queueEntries, _queueIdIndex, items, CreateQueueEntry, out string? firstTitle);
        if (added > 0)
        {
            foreach (var bi in items)
                _selectedItems.Remove(bi.Id);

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
                var pendingIds = WorkshopBrowserQueueLogic.TakeNextSubmissionBatch(
                    _queueEntries,
                    LiveWorkshopBrowserGateway.DefaultSubscribeChunkSize,
                    DateTimeOffset.UtcNow);
                if (pendingIds.Length == 0) break;

                var batchSet = pendingIds.ToHashSet();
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
                    bool hasActiveDownloads = WorkshopBrowserQueueLogic.ApplySubscribeResult(
                        _queueEntries, _queueIdIndex, batchSet, result, DateTimeOffset.UtcNow, CreateQueueEntry);
                    _consecutiveQueuePollFailures = 0;
                    if (!_queuePollTimer.IsEnabled && hasActiveDownloads)
                        _queuePollTimer.Start();
                }
                catch (OperationCanceledException) when (_isClosed || _windowCts.IsCancellationRequested) { return; }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (!_isClosed)
                    {
                        bool userCanceled = _windowCts.IsCancellationRequested && !batchTimeoutCts.IsCancellationRequested;
                        var diag = WorkshopDiagnostics.Classify(ex, hasUserApiKey: _hasSavedApiKey, isUserCanceled: userCanceled);
                        WorkshopBrowserQueueLogic.ApplySubscribeFailure(_queueEntries, batchSet, diag);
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
        var trackIds = WorkshopBrowserQueueLogic.GetTrackablePollIds(_queueEntries);
        if (trackIds.Length == 0)
        {
            _queuePollTimer.Stop();
            return;
        }

        _queuePollingInFlight = true;
        var now = DateTimeOffset.UtcNow;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var statuses = await _options.Gateway.GetDownloadStatusesAsync(trackIds, timeoutCts.Token);
            if (IsClosingOrHidden) return;
            _consecutiveQueuePollFailures = 0;
            var outcome = WorkshopBrowserQueueLogic.ApplyPollStatuses(_queueEntries, statuses, now);
            if (outcome.StalledCount > 0)
            {
                var stalledDiag = WorkshopDiagnostics.SteamDownloadStalled(outcome.StalledCount);
                ShowDiagnosticBanner(stalledDiag, UiText.Get("启动 Steam"), TriggerLaunchSteam);
            }
            else
            {
                HideDiagnosticBanner(WorkshopErrorCodes.SteamDownloadStalled);
            }
            if (outcome.AnyCompleted)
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
            var diag = WorkshopDiagnostics.Classify(ex);
            if (WorkshopBrowserQueueLogic.ApplyPollFailure(_queueEntries, diag, ref _consecutiveQueuePollFailures))
            {
                _queuePollTimer.Stop();
                if (diag.Code is WorkshopErrorCodes.SteamNotRunning or WorkshopErrorCodes.SteamNotLoggedIn)
                    ShowDiagnosticBanner(diag, UiText.Get("启动 Steam"), TriggerLaunchSteam);
                else
                    ShowDiagnosticBanner(diag, UiText.Get("重试"), () =>
                    {
                        HideDiagnosticBanner(diag.Code);
                        var resetAt = DateTimeOffset.UtcNow;
                        foreach (var entry in _queueEntries.Where(e => e.State is WorkshopQueueEntryState.Pending or WorkshopQueueEntryState.Downloading))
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
        int active = _queueEntries.Count(e => e.State is not WorkshopQueueEntryState.Installed);
        int downloading = _queueEntries.Count(e => e.State is WorkshopQueueEntryState.Subscribing or WorkshopQueueEntryState.Downloading or WorkshopQueueEntryState.Pending);
        int failed = _queueEntries.Count(e => e.State == WorkshopQueueEntryState.Failed || e.IsStalled);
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
        WorkshopBrowserQueueLogic.RetryFailedAndStalled(_queueEntries, DateTimeOffset.UtcNow);
        HideDiagnosticBanner(WorkshopErrorCodes.SteamDownloadStalled);
        RenderQueueList();
        _ = ProcessPendingQueueAsync();
    }

    private void QueueClearDoneButton_Click(object sender, RoutedEventArgs e)
    {
        WorkshopBrowserQueueLogic.ClearInstalled(_queueEntries, _queueIdIndex);
        UpdateQueueToggleText();
        RenderQueueList();
        RefreshRealizedCardStates();
    }

    private void RenderQueueList()
    {
        UpdateQueueToggleText();
        QueueEmptyHost.Visibility = _queueEntries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        bool hasFailed = _queueEntries.Any(q => q.State == WorkshopQueueEntryState.Failed || q.IsStalled);
        QueueRetryAllButton.IsEnabled = hasFailed;
        ToolTipService.SetToolTip(QueueRetryAllButton, hasFailed
            ? UiText.Get("重试下载队列中所有失败的订阅项。")
            : UiText.Get("当前下载队列没有失败项。"));
        QueueClearDoneButton.IsEnabled = _queueEntries.Any(q => q.State == WorkshopQueueEntryState.Installed);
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
        if (WorkshopBrowserQueueLogic.ShouldClearEntriesOnHide(_queueEntries))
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
