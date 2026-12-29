using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WallArchivist.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    private CancellationTokenSource? _batchLookupCts;
    private int _batchLookupEpoch;
    private bool _isBatchLookupRunning;
    private bool _hasBatchLookupRetryBanner;
    private string[] _lastFailedLookupKeys = [];

    private void CancelBatchLookup()
    {
        var cts = Volatile.Read(ref _batchLookupCts);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private void DisposeVoteHydration() { }

    private static bool IsCleanupBatchTab(BilibiliTabKey tab) =>
        tab is BilibiliTabKey.AlreadyOwned or BilibiliTabKey.SuspectedFakeCloudOnly or BilibiliTabKey.Unmatched;

    private void BatchSelectGroupButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed || _isScanning || _isExecuting || _activeTab == BilibiliTabKey.History) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        var scope = new WorkbenchScope(_activeTab, _railSearchQuery);
        if (IsCleanupBatchTab(_activeTab))
            _coordinator.BatchSetCleanup(scope, shouldCleanup: true);
        else
            _coordinator.SelectRecommended(scope);
        RefreshVisibleWheelStates();
        if (CurrentItem is { } cur) BindWorkspaceForItem(cur);
        UpdateExecutionBar();
        PersistCheckpointNowIfIdle();
    }

    private void BatchDeselectGroupButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed || _isScanning || _isExecuting || _activeTab == BilibiliTabKey.History) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        var scope = new WorkbenchScope(_activeTab, _railSearchQuery);
        if (IsCleanupBatchTab(_activeTab))
            _coordinator.BatchSetCleanup(scope, shouldCleanup: false);
        else
            _coordinator.DeselectAll(scope);
        RefreshVisibleWheelStates();
        if (CurrentItem is { } cur) BindWorkspaceForItem(cur);
        UpdateExecutionBar();
        PersistCheckpointNowIfIdle();
    }

    private void BatchLookupGroupButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed || _isHidden || _isScanning || _isExecuting || _isBatchLookupRunning || _activeTab == BilibiliTabKey.History) return;
        _ = RunBatchLookupAsync(new WorkbenchScope(_activeTab, _railSearchQuery));
    }

    private async Task RunBatchLookupAsync(WorkbenchScope scope)
    {
        if (_isClosed || _isHidden || _isScanning || _isExecuting || _isBatchLookupRunning) return;
        CancelRestoreBackfill();
        CancelLoadedCoverAutoScore();
        _isBatchLookupRunning = true;
        _hasBatchLookupRetryBanner = false;
        int runId = Interlocked.Increment(ref _batchLookupEpoch);
        var localCts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        var previousCts = Interlocked.Exchange(ref _batchLookupCts, localCts);
        if (previousCts is not null)
        {
            try { previousCts.Cancel(); } catch (ObjectDisposedException) { }
        }
        var ct = localCts.Token;
        UpdateBatchButtonLabels();

        var statusText = new TextBlock { FontSize = 13, Foreground = _textPrimaryBrush, IsTextSelectionEnabled = true, VerticalAlignment = VerticalAlignment.Center };
        var cancelBtn = new Button
        {
            Content = UiText.Get("取消"),
            Height = 30,
            MinWidth = 56,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        cancelBtn.Click += (_, _) => CancelBatchLookup();
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(cancelBtn, 1);
        row.Children.Add(statusText);
        row.Children.Add(cancelBtn);
        BatchProgressBanner.Background = _selectedTintBrush;
        BatchProgressBanner.BorderBrush = _tabAccentLineBrush;
        BatchProgressBanner.Child = row;
        BatchProgressBanner.Visibility = Visibility.Visible;
        statusText.Text = UiText.Format($"正在查找 {0}/{_currentBucketItems.Length}");

        var progress = new Progress<WorkbenchLookupProgress>(p =>
        {
            if (_isClosed || _isHidden || !_isBatchLookupRunning || runId != Volatile.Read(ref _batchLookupEpoch)) return;
            statusText.Text = UiText.Format($"正在查找 {p.Completed}/{p.Total}");
        });

        try
        {
            var res = await _coordinator.LookupCandidatesAsync(scope, progress, ct);
            if (_isClosed || runId != Volatile.Read(ref _batchLookupEpoch)) return;
            _lastFailedLookupKeys = res.FailedItemKeys;
            PersistCheckpointNowIfIdle();
            if (_isHidden)
            {
                _pendingRefreshOnShow = true;
                return;
            }
            RefreshAllViews(preserveSelection: true);

            if (res.Failed > 0)
            {
                var retryRow = new Grid { ColumnSpacing = 10 };
                retryRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                retryRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                retryRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var msg = new TextBlock { Text = $"{UiText.Get("已完成")} · {res.Succeeded}/{res.Requested}", FontSize = 13, Foreground = _textPrimaryBrush, IsTextSelectionEnabled = true, VerticalAlignment = VerticalAlignment.Center };
                var retryBtn = new Button
                {
                    Content = UiText.Get("重试失败项"),
                    Height = 30,
                    Padding = new Thickness(12, 0, 12, 0),
                    CornerRadius = new CornerRadius(6),
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center
                };
                var originTab = scope.Tab;
                retryBtn.Click += (_, _) =>
                {
                    if (_isClosed || _isHidden || _isScanning || _isExecuting || _isBatchLookupRunning) return;
                    retryBtn.IsEnabled = false;
                    _ = RunBatchLookupAsync(new WorkbenchScope(originTab, ItemKeys: _lastFailedLookupKeys));
                };
                var dismiss = new Button
                {
                    Content = new FontIcon { Glyph = "\uE711", FontSize = 12 },
                    Width = 30,
                    Height = 30,
                    Padding = new Thickness(0),
                    Background = _transparentBrush,
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(6)
                };
                dismiss.Click += (_, _) =>
                {
                    _hasBatchLookupRetryBanner = false;
                    BatchProgressBanner.Visibility = Visibility.Collapsed;
                    RestoreDownloadProgressBannerIfActive();
                };
                Grid.SetColumn(retryBtn, 1); Grid.SetColumn(dismiss, 2);
                retryRow.Children.Add(msg); retryRow.Children.Add(retryBtn); retryRow.Children.Add(dismiss);
                _hasBatchLookupRetryBanner = true;
                BatchProgressBanner.Child = retryRow;
            }
            else
            {
                _hasBatchLookupRetryBanner = false;
                BatchProgressBanner.Visibility = Visibility.Collapsed;
                _options.ShowToast(UiText.Get("已完成"), $"{res.Succeeded}/{res.Requested}");
            }
        }
        catch (OperationCanceledException)
        {
            if (runId == Volatile.Read(ref _batchLookupEpoch))
            {
                _hasBatchLookupRetryBanner = false;
                if (!_isClosed) BatchProgressBanner.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (runId == Volatile.Read(ref _batchLookupEpoch))
            {
                _hasBatchLookupRetryBanner = false;
                if (!_isClosed)
                {
                    BatchProgressBanner.Visibility = Visibility.Collapsed;
                    if (!_isHidden) _options.ShowToast(UiText.Get("查找失败"), ex.Message);
                }
            }
        }
        finally
        {
            bool isCurrentOwner = ReferenceEquals(
                Interlocked.CompareExchange(ref _batchLookupCts, null, localCts),
                localCts);
            if (isCurrentOwner || runId == Volatile.Read(ref _batchLookupEpoch))
                _isBatchLookupRunning = false;
            localCts.Dispose();
            if (!_isClosed && !_isHidden)
            {
                UpdateBatchButtonLabels();
                RestoreDownloadProgressBannerIfActive();
            }
            else if (!_isClosed)
            {
                _pendingRefreshOnShow = true;
            }
        }
    }

    private async Task RunFindMoreForCurrentItemAsync()
    {
        if (_isClosed || _isScanning || _isExecuting || CurrentItem is not { } item) return;
        string q = !string.IsNullOrWhiteSpace(_wsSearchBox.Text) ? _wsSearchBox.Text.Trim() : item.CleanedTitle.CleanedQuery;
        if (string.IsNullOrWhiteSpace(q)) q = item.Video.Title;
        await ExecuteManualReSearchAsync(item, q);
    }

    private async Task RunWorkspaceManualSearchAsync()
    {
        if (_isClosed || _isScanning || _isExecuting || CurrentItem is not { } item) return;
        string q = _wsSearchBox.Text?.Trim() ?? "";
        if (q.Length == 0) return;
        await ExecuteManualReSearchAsync(item, q);
    }

    private async Task ExecuteManualReSearchAsync(BilibiliHarvestItem item, string query)
    {
        CancelRestoreBackfill();
        CancelLoadedCoverAutoScore();
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _wsSearchBtn.IsEnabled = false;
        _tbFindMoreBtn.IsEnabled = false;
        try
        {
            await _coordinator.ReSearchItemAsync(item, query, BuildHarvestOptions(isDryRun: true), _windowCts.Token);
            if (_isClosed) return;
            ApplyRowPolicy(item);
            RefreshAllViews(preserveSelection: true);
            PersistCheckpointNowIfIdle();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed) _options.ShowToast(UiText.Get("查找失败"), ex.Message);
        }
        finally
        {
            if (!_isClosed)
            {
                _wsSearchBtn.IsEnabled = true;
                _tbFindMoreBtn.IsEnabled = true;
            }
        }
    }

    private bool ExecuteUndo()
    {
        if (_isClosed || _isScanning || _isExecuting) return false;
        var res = _coordinator.UndoLastOperation();
        if (!res.Succeeded) return false;
        UiSoundService.Shared.Play(UiSoundCue.SoftBack);
        RefreshAllViews(preserveSelection: true);
        PersistCheckpointNowIfIdle();
        return true;
    }

    private void PopulateWorkspaceMoreMenu(BilibiliHarvestItem item, MenuFlyout flyout)
    {
        flyout.Items.Clear();

        var findMore = new MenuFlyoutItem
        {
            Text = UiText.Get("多找几个工坊版本"),
            Icon = new FontIcon { Glyph = "\uE721" },
            IsEnabled = !_isScanning && !_isExecuting
        };
        findMore.Click += (_, _) => _ = RunFindMoreForCurrentItemAsync();
        flyout.Items.Add(findMore);

        var openBili = new MenuFlyoutItem
        {
            Text = UiText.Get("打开视频"),
            Icon = new FontIcon { Glyph = "\uE8A7" }
        };
        openBili.Click += (_, _) => _ = LaunchUrlSafeAsync(item.Video.VideoUrl);
        flyout.Items.Add(openBili);

        if (item.SelectedWorkshopIds.Count > 0)
        {
            ulong wsId = item.SelectedWorkshopIds[0];
            var openWs = new MenuFlyoutItem
            {
                Text = UiText.Get("打开工坊页面"),
                Icon = new FontIcon { Glyph = "\uE8A7" }
            };
            openWs.Click += (_, _) => _ = LaunchUrlSafeAsync($"https://steamcommunity.com/sharedfiles/filedetails/?id={wsId}");
            flyout.Items.Add(openWs);
        }

        if (_activeTab != BilibiliTabKey.History && _activeTab != BilibiliTabKey.IgnoredNonWallpaper && _currentBucketItems.Length > 0)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            bool cleanupMode = IsCleanupBatchTab(_activeTab);
            var batchSelect = new MenuFlyoutItem
            {
                Text = cleanupMode ? UiText.Get("全选移出") : UiText.Get("全选本组"),
                Icon = new FontIcon { Glyph = "\uE762" },
                IsEnabled = !_isScanning && !_isExecuting && !_isBatchLookupRunning
            };
            batchSelect.Click += (_, _) => BatchSelectGroupButton_Click(batchSelect, new RoutedEventArgs());
            flyout.Items.Add(batchSelect);

            var batchDeselect = new MenuFlyoutItem
            {
                Text = cleanupMode ? UiText.Get("全不移出") : UiText.Get("全不选"),
                Icon = new FontIcon { Glyph = "\uE8E6" },
                IsEnabled = !_isScanning && !_isExecuting && !_isBatchLookupRunning
            };
            batchDeselect.Click += (_, _) => BatchDeselectGroupButton_Click(batchDeselect, new RoutedEventArgs());
            flyout.Items.Add(batchDeselect);
        }

        if (_coordinator.Items.Count > 0)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            var exportReport = new MenuFlyoutItem
            {
                Text = UiText.Get("导出报告"),
                Icon = new FontIcon { Glyph = "\uE9F9" },
                IsEnabled = !_isScanning && !_isExecuting
            };
            exportReport.Click += (_, _) => ExportReportButton_Click(exportReport, new RoutedEventArgs());
            flyout.Items.Add(exportReport);
        }

        if (_activeTab is BilibiliTabKey.Unmatched or BilibiliTabKey.NeedsReview)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            var exportAi = new MenuFlyoutItem
            {
                Text = UiText.Get("2. 导出待分析清单"),
                Icon = new FontIcon { Glyph = "\uEDE1" }
            };
            exportAi.Click += (_, _) => ExportPendingJsonButton_Click(exportAi, new RoutedEventArgs());
            flyout.Items.Add(exportAi);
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
            if (!_isClosed) _options.ShowToast(UiText.Get("导出失败"), ex.Message);
        }
    }

    private async Task ConfirmAndClearHistoryAsync()
    {
        if (_cachedHistoryCount == 0 || _isScanning || _isExecuting || _isDialogOpen) return;
        var dialog = new ContentDialog
        {
            Title = UiText.Get("清空历史"),
            Content = new TextBlock { Text = UiText.Format($"确定要清空全部 {_cachedHistoryCount} 条移出历史吗？此操作无法撤销。"), TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = UiText.Get("确认清空"),
            CloseButtonText = UiText.Get("取消"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await TryShowDialogAsync(dialog) != ContentDialogResult.Primary || _isClosed) return;
        UiSoundService.Shared.Play(UiSoundCue.SoftBack);
        _coordinator.HistoryStore.ClearHistory();
        RefreshHistoryCountCache();
        RefreshAllViews(preserveSelection: false);
    }

    private void RefreshHistoryCountCache()
    {
        try { _cachedHistoryCount = _coordinator.HistoryStore.LoadEntries().Count; }
        catch (Exception) { _cachedHistoryCount = 0; }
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
            return false;
        }
    }

    private static BilibiliHarvestBucket? MapTabToBucket(BilibiliTabKey tab) => tab switch
    {
        BilibiliTabKey.HighConfidence => BilibiliHarvestBucket.HighConfidence,
        BilibiliTabKey.AlreadyOwned => BilibiliHarvestBucket.AlreadyOwned,
        BilibiliTabKey.NeedsReview => BilibiliHarvestBucket.NeedsReview,
        BilibiliTabKey.SuspectedFakeCloudOnly => BilibiliHarvestBucket.SuspectedFakeCloudOnly,
        BilibiliTabKey.SuspectedCompilation => BilibiliHarvestBucket.SuspectedCompilation,
        BilibiliTabKey.Unmatched => BilibiliHarvestBucket.Unmatched,
        BilibiliTabKey.IgnoredNonWallpaper => BilibiliHarvestBucket.IgnoredNonWallpaper,
        _ => null
    };
}
