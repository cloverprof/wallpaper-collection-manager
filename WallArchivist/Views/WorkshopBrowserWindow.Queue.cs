using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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

    private readonly List<QueueEntry> _queueEntries = [];
    private readonly HashSet<ulong> _queueIdIndex = [];
    private readonly DispatcherTimer _queuePollTimer = new() { Interval = TimeSpan.FromMilliseconds(1200) };
    private readonly DispatcherTimer _refreshDebounceTimer = new() { Interval = TimeSpan.FromMilliseconds(2000) };
    private bool _queueExpanded;
    private bool _queueSubmitInFlight;
    private bool _queuePollingInFlight;

    private void InitializeQueueAndModes()
    {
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
        var entry = _queueEntries.FirstOrDefault(e => e.Id == id);
        if (entry is { State: QueueItemState.Downloading })
        {
            percent = entry.ProgressPercent;
            return true;
        }
        return false;
    }

    private bool IsItemQueuedOrSubscribed(ulong id) =>
        _queueIdIndex.Contains(id);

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
        int count = _selectedIds.Count;
        if (count == 0)
        {
            SelectionSummaryText.Text = UiText.Get("未勾选壁纸");
            SubscribeSelectedButton.IsEnabled = false;
            return;
        }
        long totalBytes = _visibleItems.Where(i => _selectedIds.Contains(i.Id)).Sum(i => Math.Max(0L, i.Item.FileSizeBytes));
        string sizeText = totalBytes > 0 ? WallpaperDiskSize.FormatCompact(totalBytes) : UiText.Get("大小待计算");
        SelectionSummaryText.Text = UiText.Format($"已选 {count} 项 · 预计 {sizeText}");
        SubscribeSelectedButton.IsEnabled = true;
    }

    private void UpdateDiskSpaceSummary()
    {
        try
        {
            string? targetRoot = _options.GetDownloadDriveRoot?.Invoke();
            if (string.IsNullOrWhiteSpace(targetRoot))
                targetRoot = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            if (string.IsNullOrWhiteSpace(targetRoot))
            {
                DiskSpaceText.Text = "";
                return;
            }
            var drive = new DriveInfo(targetRoot);
            if (drive.IsReady)
            {
                string free = WallpaperDiskSize.FormatCompact(drive.AvailableFreeSpace);
                DiskSpaceText.Text = UiText.Format($"可用空间 {free}");
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            DiskSpaceText.Text = "";
        }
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
            if (bi.Id == 0 || !_queueIdIndex.Add(bi.Id)) continue;
            _queueEntries.Add(new QueueEntry
            {
                Id = bi.Id,
                Title = string.IsNullOrWhiteSpace(bi.Title) ? $"#{bi.Id}" : bi.Title,
                EstimatedBytes = Math.Max(0, bi.Item.FileSizeBytes)
            });
            added++;
        }
        if (added > 0)
        {
            UpdateQueueToggleText();
            RenderQueueList();
            if (!_queueExpanded && added > 0)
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
        QueueDrawerPanel.Visibility = _queueExpanded ? Visibility.Visible : Visibility.Collapsed;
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
        QueueListHost.Children.Clear();
        if (_queueEntries.Count == 0)
        {
            QueueListHost.Children.Add(new TextBlock
            {
                Text = UiText.Get("当前没有下载任务"),
                FontSize = 11.5,
                Foreground = _textSecondaryBrush,
                Margin = new Thickness(4, 6, 4, 6)
            });
            return;
        }

        for (int i = 0; i < _queueEntries.Count; i++)
        {
            int idx = i;
            var entry = _queueEntries[i];
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            string stateLabel = entry.State switch
            {
                QueueItemState.Queued => UiText.Get("排队中"),
                QueueItemState.Subscribing => UiText.Get("提交订阅"),
                QueueItemState.Downloading => UiText.Format($"下载中 {(int)Math.Round(entry.ProgressPercent)}%"),
                QueueItemState.Pending => UiText.Get("等待下载"),
                QueueItemState.Installed => UiText.Get("已入库"),
                _ => UiText.Get("失败")
            };

            row.Children.Add(new TextBlock
            {
                Text = $"{entry.Title}  ·  {stateLabel}",
                FontSize = 11.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = entry.State == QueueItemState.Failed ? _dangerRedBrush : _textPrimaryBrush
            });

            var bar = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = entry.State == QueueItemState.Installed ? 100 : entry.ProgressPercent,
                IsIndeterminate = entry.State == QueueItemState.Subscribing,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(bar, 1);
            row.Children.Add(bar);

            var moveOrRetryBtn = new Button
            {
                Content = entry.State == QueueItemState.Failed ? "↻" : "↑",
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(5),
                FontSize = 11.5,
                Background = _transparentBrush,
                BorderThickness = new Thickness(0),
                IsEnabled = entry.State == QueueItemState.Failed || (idx > 0 && entry.State == QueueItemState.Queued)
            };
            moveOrRetryBtn.Click += (_, _) =>
            {
                if (entry.State == QueueItemState.Failed)
                {
                    entry.State = QueueItemState.Queued;
                    entry.ErrorText = null;
                    _ = ProcessPendingQueueAsync();
                }
                else if (idx > 0)
                {
                    _queueEntries.RemoveAt(idx);
                    _queueEntries.Insert(idx - 1, entry);
                }
                RenderQueueList();
            };
            Grid.SetColumn(moveOrRetryBtn, 2);
            row.Children.Add(moveOrRetryBtn);

            var removeBtn = new Button
            {
                Content = "×",
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(5),
                FontSize = 12,
                Background = _transparentBrush,
                BorderThickness = new Thickness(0)
            };
            removeBtn.Click += (_, _) =>
            {
                _queueIdIndex.Remove(entry.Id);
                _queueEntries.Remove(entry);
                RenderQueueList();
                RefreshRealizedCardStates();
            };
            Grid.SetColumn(removeBtn, 3);
            row.Children.Add(removeBtn);

            QueueListHost.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(6),
                Background = _panelSubtleBrush,
                Padding = new Thickness(8, 4, 4, 4),
                Child = row
            });
        }
    }

    private void StopQueuePolling()
    {
        _queuePollTimer.Stop();
        _refreshDebounceTimer.Stop();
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
