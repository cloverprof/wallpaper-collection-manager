using System.Collections.ObjectModel;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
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
        public QueueItemState State { get; set; } = QueueItemState.Queued;
        public ulong BytesDownloaded { get; set; }
        public ulong BytesTotal { get; set; }
        public string? ErrorText { get; set; }
        public double ProgressPercent => BytesTotal > 0 ? Math.Clamp(BytesDownloaded * 100.0 / BytesTotal, 0, 100) : 0;
    }

    private readonly ObservableCollection<QueueEntry> _queueEntries = [];
    private readonly Dictionary<ulong, QueueEntry> _queueIdIndex = [];
    private long? _freeBytes;
    private readonly DispatcherTimer _queuePollTimer = new() { Interval = TimeSpan.FromMilliseconds(1200) };
    private readonly DispatcherTimer _refreshDebounceTimer = new() { Interval = TimeSpan.FromMilliseconds(2000) };
    private bool _queueExpanded;
    private bool _queueSubmitInFlight;
    private bool _queuePollingInFlight;

    private void InitializeQueueAndModes()
    {
        QueueListHost.ItemTemplate = new QueueRowFactory(this);
        QueueListHost.ItemsSource = _queueEntries;
        _queuePollTimer.Tick += async (_, _) => await PollQueueDownloadsAsync();
        _refreshDebounceTimer.Tick += async (_, _) =>
        {
            _refreshDebounceTimer.Stop();
            if (_isClosed || AutoRefreshCheck.IsChecked != true) return;
            if (_options.OnLibraryRefreshRequestedAsync is { } refresh)
            {
                try { await refresh(_windowCts.Token); }
                catch (OperationCanceledException) { }
            }
            RefreshRealizedCardStates();
        };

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

    private void SelectAllEligibleButton_Click(object sender, RoutedEventArgs e)
    {
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        foreach (var bi in _visibleItems)
        {
            bool installed = _options.IsLocallyInstalled?.Invoke(bi.Id) == true || bi.Item.IsInstalledOnSteam;
            bool queued = IsItemQueuedOrSubscribed(bi.Id) || bi.Item.IsSubscribedOnSteam;
            if (!installed && !queued && _ratingFilter.Allows(bi.Item.Rating))
                _selectedIds.Add(bi.Id);
        }
        RefreshRealizedCardStates();
        UpdateSelectionSummary();
    }

    private void ClearSelectionButton_Click(object sender, RoutedEventArgs e)
    {
        _selectedIds.Clear();
        RefreshRealizedCardStates();
        UpdateSelectionSummary();
    }

    private void UpdateSelectionSummary()
    {
        int count = 0;
        long total = 0;
        bool unknown = false;
        foreach (var item in _visibleItems)
        {
            if (!_selectedIds.Contains(item.Id)) continue;
            count++;
            long size = item.Item.FileSizeBytes;
            unknown |= size <= 0;
            if (size > 0) total += Math.Min(size, long.MaxValue - total);
        }
        string estimate = total == 0 ? UiText.Get("大小待计算")
            : WallpaperDiskSize.FormatCompact(total) + (unknown ? " +" : "");
        SelectionSummaryText.Text = count == 0 ? "" : UiText.Format($"已选 {count} 项 · 预计 {estimate}");
        SelectionSummaryText.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectionSummaryText.FontWeight = count > 0 ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        SubscribeSelectedButton.IsEnabled = count > 0;
        SubscribeSelectedButton.Opacity = count > 0 ? 1.0 : 0.62;
        ClearSelectionButton.IsEnabled = _selectedIds.Count > 0;
        ClearSelectionButton.Visibility = _selectedIds.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        DiskBudgetBar.Visibility = count > 0 && _freeBytes.HasValue ? Visibility.Visible : Visibility.Collapsed;
        double width = Root.ActualWidth;
        DiskSpaceText.Visibility = width == 0 || (count > 0 ? width >= 1100 : width >= 860)
            ? Visibility.Visible
            : Visibility.Collapsed;
        ToolTipService.SetToolTip(BudgetHost, count > 0 && !string.IsNullOrEmpty(DiskSpaceText.Text)
            ? $"{SelectionSummaryText.Text} · {DiskSpaceText.Text}"
            : (count > 0 ? SelectionSummaryText.Text : DiskSpaceText.Text));
        if (_freeBytes is not { } free) return;

        double ratio = free == 0 ? 1 : (double)total / free;
        var tint = ratio >= 1 ? _dangerRedBrush : ratio >= 0.8 || unknown ? _warnAmberBrush : _safeGreenBrush;
        DiskBudgetBar.Foreground = tint;
        DiskSpaceText.Foreground = count > 0 ? tint : _textSecondaryBrush;
        DiskBudgetBar.Value = Math.Clamp(ratio * 100, 0, 100);
        AutomationProperties.SetName(DiskBudgetBar, $"{SelectionSummaryText.Text} · {DiskSpaceText.Text}");
    }

    private void UpdateDiskSpaceSummary()
    {
        _freeBytes = null;
        DiskSpaceText.Text = "";
        try
        {
            string? root = _options.GetDownloadDriveRoot?.Invoke();
            if (string.IsNullOrWhiteSpace(root)) return;
            var drive = new DriveInfo(root);
            if (!drive.IsReady) return;
            long available = drive.AvailableFreeSpace;
            _freeBytes = available;
            string free = WallpaperDiskSize.FormatCompact(available);
            DiskSpaceText.Text = UiText.Format($"可用空间 {free}");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { }
    }

    private void SubscribeSelectedButton_Click(object sender, RoutedEventArgs e)
    {
        var items = _visibleItems.Where(i => _selectedIds.Contains(i.Id)).ToList();
        if (items.Count == 0) return;
        _selectedIds.Clear();
        EnqueueItems(items, startImmediately: true);
        RefreshRealizedCardStates();
        UpdateSelectionSummary();
    }

    private void EnqueueItems(IReadOnlyList<WorkshopBrowseItem> items, bool startImmediately)
    {
        int added = 0;
        foreach (var bi in items)
        {
            if (bi.Id == 0 || _queueIdIndex.ContainsKey(bi.Id)) continue;
            var entry = new QueueEntry
            {
                Id = bi.Id,
                Title = string.IsNullOrWhiteSpace(bi.Title) ? $"#{bi.Id}" : bi.Title,
                EstimatedBytes = Math.Max(0, bi.Item.FileSizeBytes)
            };
            _queueIdIndex.Add(bi.Id, entry);
            _queueEntries.Add(entry);
            _selectedIds.Remove(bi.Id);
            added++;
        }
        if (added > 0)
        {
            UpdateSelectionSummary();
            RefreshRealizedCardStates();
            RenderQueueList();
            if (!_queueExpanded)
            {
                _queueExpanded = true;
                UpdateQueueDrawerVisibility();
            }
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
                foreach (var e in _queueEntries)
                {
                    if (batchSet.Contains(e.Id) && e.State == QueueItemState.Queued)
                        e.State = QueueItemState.Subscribing;
                }
                RenderQueueList();

                try
                {
                    _options.OnBeforeSubscribe?.Invoke(pendingIds);
                    var result = await _options.Gateway.SubscribeChunkedAsync(
                        pendingIds,
                        expandCollections: true,
                        triggerDownload: true,
                        chunkSize: LiveWorkshopBrowserGateway.DefaultSubscribeChunkSize,
                        progress: null,
                        _windowCts.Token);

                    if (_isClosed) return;
                    foreach (var entry in _queueEntries)
                    {
                        if (!batchSet.Contains(entry.Id)) continue;
                        if (result.Succeeded.Contains(entry.Id) || result.AlreadySubscribed.Contains(entry.Id))
                            entry.State = QueueItemState.Pending;
                        else if (result.ExpandedCollections > 0
                            && !result.Unconfirmed.Contains(entry.Id)
                            && !result.NotAttempted.Contains(entry.Id))
                        {
                            // Expanded collection container IDs return child IDs rather than the container itself.
                            entry.State = QueueItemState.Installed;
                        }
                        else if (result.Unconfirmed.Contains(entry.Id) || result.NotAttempted.Contains(entry.Id))
                        {
                            entry.State = QueueItemState.Failed;
                            entry.ErrorText = UiText.Get("Steam 未确认订阅");
                        }
                    }
                    if (!_queuePollTimer.IsEnabled)
                        _queuePollTimer.Start();
                }
                catch (OperationCanceledException) when (_isClosed || _windowCts.IsCancellationRequested) { return; }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (!_isClosed)
                    {
                        foreach (var entry in _queueEntries.Where(e => batchSet.Contains(e.Id) && e.State == QueueItemState.Subscribing))
                        {
                            entry.State = QueueItemState.Failed;
                            entry.ErrorText = FormatFriendlyError(ex);
                        }
                    }
                }

                if (!_isClosed)
                {
                    RenderQueueList();
                    RefreshRealizedCardStates();
                }
            }
        }
        finally
        {
            _queueSubmitInFlight = false;
            if (!_isClosed)
            {
                RenderQueueList();
                RefreshRealizedCardStates();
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
        try
        {
            var statuses = await _options.Gateway.GetDownloadStatusesAsync(trackIds, _windowCts.Token);
            if (_isClosed) return;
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
                }
                else if (st.IsDownloading)
                {
                    entry.State = QueueItemState.Downloading;
                }
                else if (st.IsDownloadPending || st.IsSubscribed)
                {
                    entry.State = QueueItemState.Pending;
                }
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
            System.Diagnostics.Debug.WriteLine($"Workshop queue poll warning: {ex.GetType().Name}");
        }
        finally
        {
            _queuePollingInFlight = false;
        }
    }

    private void ToggleQueueButton_Click(object sender, RoutedEventArgs e)
    {
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _queueExpanded = !_queueExpanded;
        UpdateQueueDrawerVisibility();
    }

    private void UpdateQueueDrawerVisibility()
    {
        AnimateQueueDrawer();
        if (_queueExpanded) RenderQueueList();
        ToggleQueueChevron.Glyph = _queueExpanded ? "\uE70D" : "\uE70E";
    }

    private void UpdateQueueToggleText()
    {
        int active = _queueEntries.Count(e => e.State != QueueItemState.Installed);
        ToggleQueueLabel.Text = active > 0
            ? UiText.Format($"队列 ({active})")
            : UiText.Get("队列");
    }

    private void QueueRetryAllButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (var entry in _queueEntries.Where(q => q.State == QueueItemState.Failed))
        {
            entry.State = QueueItemState.Queued;
            entry.ErrorText = null;
        }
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
        QueueEmpty.Visibility = _queueEntries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        QueueRetryAllButton.IsEnabled = _queueEntries.Any(q => q.State == QueueItemState.Failed);
        QueueClearDoneButton.IsEnabled = _queueEntries.Any(q => q.State == QueueItemState.Installed);
        if (_activeDetailItem is { } detail && _detailDrawerOpen) UpdateDetailActions(detail);
        if (!_queueExpanded) return;
        foreach (var row in _queueRows)
            if (row.Root.IsLoaded) UpdateQueueRow(row);
    }

    private void StopQueuePolling()
    {
        _queuePollTimer.Stop();
        _refreshDebounceTimer.Stop();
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
            _options.ShowToast?.Invoke(UiText.Get("导入文件失败"), FormatFriendlyError(ex));
        }
    }

    private async void ImportSharePackButton_Click(object sender, RoutedEventArgs e)
    {
        if (_options.OpenSharePackImportAsync is { } handler)
            await handler();
    }

    private void ClearLinksButton_Click(object sender, RoutedEventArgs e) =>
        BatchLinksInput.Text = "";

    private async void ParseLinksToGalleryButton_Click(object sender, RoutedEventArgs e)
    {
        var parsed = WorkshopSubscriptions.ParseWorkshopIds(BatchLinksInput.Text);
        if (parsed.Ids.Length == 0 || _isClosed) return;

        SwitchTab(WorkshopBrowserTab.Explore);
        SetSearchBusy(true);
        try
        {
            var lookup = await _options.Gateway.QueryByIdsAsync(parsed.Ids, expandCollections: true, progress: null, _windowCts.Token);
            if (_isClosed) return;
            _rawPageItems = lookup.Items.Select(static i => WorkshopBrowseItem.FromRemoteItem(i)).ToList();
            _currentPageData = new WorkshopBrowsePage(
                _rawPageItems,
                (uint)_rawPageItems.Count,
                1u,
                (uint)Math.Max(_rawPageItems.Count, 1),
                BackendSource: WorkshopSearchBackend.HttpDetailsApi);
            RebuildVisibleItems();
            UpdateStatusAndPagination(_currentPageData);
        }
        catch (OperationCanceledException) when (_isClosed || _windowCts.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed) _options.ShowToast?.Invoke(UiText.Get("解析链接失败"), FormatFriendlyError(ex));
        }
        finally
        {
            if (!_isClosed) SetSearchBusy(false);
        }
    }

    private void QueueLinksDirectButton_Click(object sender, RoutedEventArgs e)
    {
        var parsed = WorkshopSubscriptions.ParseWorkshopIds(BatchLinksInput.Text);
        if (parsed.Ids.Length == 0) return;
        var stubs = parsed.Ids.Select(id => new WorkshopBrowseItem(
            new WorkshopRemoteItem(
                id, $"#{id}", "", 0, 0, 0, 0, 0, 0, 0, 0, 0, [], "",
                WallpaperContentRating.Everyone, null, null, null, false, false))).ToArray();
        EnqueueItems(stubs, startImmediately: true);
    }

    private async void OpenScreenshotLegacyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_options.OpenScreenshotModeFallbackAsync is { } handler)
            await handler();
    }
}
