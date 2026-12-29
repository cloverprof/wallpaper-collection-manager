using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WallArchivist.Services;
using static WallArchivist.Services.BilibiliCompareViewModel;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    private CancellationTokenSource? _executionCts;

    private void CancelExecution()
    {
        var cts = Volatile.Read(ref _executionCts);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private void UpdateExecutionBar()
    {
        if (_isClosed) return;
        var exec = _coordinator.GetExecutionSummary();
        var sp = exec.SpaceSummary;

        bool hasSubs = exec.PendingSubscriptionCount > 0;
        bool hasRemovals = exec.PendingRemovalVideoCount > 0;
        bool hasPending = hasSubs || hasRemovals;

        RailEmptySelectionText.Text = UiText.Get("尚未选择");
        RailEmptySelectionText.Visibility = hasPending ? Visibility.Collapsed : Visibility.Visible;
        RailExecutionActivePanel.Visibility = hasPending ? Visibility.Visible : Visibility.Collapsed;

        string countText;
        string sizeText;
        string breakdownText;
        string ctaLabel;
        if (hasSubs)
        {
            countText = UiText.Format($"待订阅 {exec.PendingSubscriptionCount:N0} 项");
            sizeText = FormatRailTotalSize(sp);
            breakdownText = FormatRailTypeBreakdown(sp.SceneCount, sp.VideoCount, sp.WebCount);
            ctaLabel = UiText.Get("开始订阅");
        }
        else if (hasRemovals)
        {
            countText = UiText.Format($"待移出 {exec.PendingRemovalVideoCount:N0} 条");
            sizeText = "";
            breakdownText = UiText.Format($"保留 {exec.KeptVideoCount:N0} 条");
            ctaLabel = UiText.Format($"移出{exec.PendingRemovalVideoCount}条视频");
        }
        else
        {
            countText = UiText.Get("尚未选择");
            sizeText = "";
            breakdownText = "";
            ctaLabel = UiText.Get("开始订阅");
        }

        FooterCountText.Text = countText;
        FooterSizeText.Text = sizeText;
        FooterBreakdownText.Text = breakdownText;
        ExecuteActionsLabel.Text = ctaLabel;

        var tipParts = new List<string>(3);
        if (hasSubs)
        {
            string fullSize = sp.HasUnknownSizes
                ? UiText.Format($"至少 {FormatFileSize(sp.KnownTotalBytes)}") + " · " + UiText.Format($"{sp.UnknownSizeCount}项大小未知")
                : FormatRailTotalSize(sp);
            tipParts.Add($"{countText} ({fullSize})");
        }
        tipParts.Add(UiText.Format($"待移出 {exec.PendingRemovalVideoCount:N0} 条") + " · " + UiText.Format($"保留 {exec.KeptVideoCount:N0} 条"));
        ToolTipService.SetToolTip(SpaceSummaryTrigger, string.Join("\n", tipParts));

        FooterUndoButton.Visibility = _coordinator.CanUndo ? Visibility.Visible : Visibility.Collapsed;
        FooterUndoButton.IsEnabled = _coordinator.CanUndo && !_isScanning && !_isExecuting;
        ExecuteActionsButton.IsEnabled = exec.CanExecute && !_isScanning && !_isExecuting;
        FooterChevronIcon.Glyph = _isSpaceDrawerOpen ? "\uE70D" : "\uE70E";

        // Floating pill fallback is allowed ONLY when the rail is collapsed at narrow width.
        bool showFloatingPill = IsRailCollapsedForNarrowWidth()
            && !_isInspectorOpen
            && WorkspaceBorder.Visibility == Visibility.Visible
            && hasPending;
        FloatingExecutionPill.Visibility = showFloatingPill ? Visibility.Visible : Visibility.Collapsed;
        if (showFloatingPill)
        {
            FloatingPillCountText.Text = countText;
            FloatingPillSizeText.Text = sizeText;
            FloatingPillSizeText.Visibility = string.IsNullOrEmpty(sizeText) ? Visibility.Collapsed : Visibility.Visible;
            FloatingPillExecuteLabel.Text = ctaLabel;
            FloatingPillExecuteButton.IsEnabled = exec.CanExecute && !_isScanning && !_isExecuting;
            ToolTipService.SetToolTip(FloatingPillSummaryButton, string.Join("\n", tipParts));
            CandidateScrollViewer.Padding = new Thickness(0, 4, 4, 64);
        }
        else
        {
            CandidateScrollViewer.Padding = new Thickness(0, 4, 4, 12);
        }
    }

    private void SpaceSummaryTrigger_Click(object sender, RoutedEventArgs e)
    {
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        ToggleSpaceDrawer();
    }

    private void FooterUndoButton_Click(object sender, RoutedEventArgs e) => ExecuteUndo();

    private void ExecuteActionsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isScanning || _isExecuting || _isDialogOpen || _coordinator.Items.Count == 0) return;
        var exec = _coordinator.GetExecutionSummary();
        if (!exec.CanExecute)
        {
            _options.ShowToast(UiText.Get("没有待执行操作"), UiText.Get("请至少勾选一项要订阅的壁纸或要清理的视频。"));
            return;
        }

        UiSoundService.Shared.Play(UiSoundCue.Tap);
        int initialTab = exec.PendingSubscriptionCount > 0 ? 0 : 1;
        OpenSpaceDrawer(initialTab);
    }

    private async Task RunConfirmedExecutionAsync(BilibiliExecutionPlanSnapshot planSnapshot)
    {
        if (_isClosed || _isHidden || _isScanning || _isExecuting) return;
        bool hasFakeClean = planSnapshot.HasFakeCloudCleanup;
        bool hasOwnedClean = planSnapshot.HasAlreadyOwnedCleanup;

        CancelRestoreBackfill();
        CancelLoadedCoverAutoScore();
        _isExecuting = true;
        var localCts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        var prevCts = Interlocked.Exchange(ref _executionCts, localCts);
        if (prevCts is not null)
        {
            try { prevCts.Cancel(); } catch (ObjectDisposedException) { }
        }

        ScanProgressBar.Visibility = Visibility.Visible;
        ScanProgressBar.IsIndeterminate = true;
        CancelScanButton.Visibility = Visibility.Visible;
        ProgressStatusText.Text = UiText.Get("正在订阅并清理所选视频…");
        SetScanControlsEnabled(false);
        UpdateExecutionBar();

        var progress = new Progress<string>(msg => { if (!_isClosed && !_isHidden && _isExecuting) ProgressStatusText.Text = msg; });
        int subscribedCount = 0;
        bool refreshTriggered = false;

        try
        {
            var execResult = await _coordinator.ExecuteConfirmedActionsAsync(
                new BilibiliExecutionOptions(
                    IsDryRun: false,
                    AllowCleanupWatchLater: true,
                    AllowCleanupFavorites: true,
                    AllowCleanupSuspectedFakeCloudOnly: hasFakeClean,
                    AllowCleanupAlreadyOwned: hasOwnedClean,
                    TriggerSteamDownload: true),
                planSnapshot,
                progress,
                localCts.Token,
                onSubscribed: count => Interlocked.Add(ref subscribedCount, count));

            int subCount = Math.Max(
                Volatile.Read(ref subscribedCount),
                execResult.SubscribeResult.Succeeded.Union(execResult.SubscribeResult.DownloadTriggered).Count());
            int subFailedCount = execResult.SubscribeResult.Unconfirmed.Union(execResult.SubscribeResult.NotAttempted).Count();
            ulong[] trackedIds = execResult.SubscribeResult.Succeeded
                .Union(execResult.SubscribeResult.DownloadTriggered)
                .ToArray();

            UpdateCheckpointAfterExecution();

            Task? refreshTask = null;
            if (subCount > 0 && !refreshTriggered)
            {
                refreshTriggered = true;
                refreshTask = _options.OnSubscribedRefreshAsync(CancellationToken.None);
            }

            if (_isClosed) return;
            RefreshHistoryCountCache();
            if (_isHidden)
            {
                _pendingRefreshOnShow = true;
                if (refreshTask is not null) await refreshTask;
                return;
            }

            if (trackedIds.Length > 0)
                StartTrackingSubscribedDownloads(trackedIds);
            UiSoundService.Shared.Play(UiSoundCue.Confirm);
            var parts = new List<string>
            {
                UiText.Format($"订阅成功 {subCount} 张"),
                UiText.Format($"移出稍后再看 {execResult.CleanedWatchLaterCount} 条"),
                UiText.Format($"移出收藏夹 {execResult.CleanedFavoriteCount} 条")
            };
            if (subFailedCount > 0)
                parts.Add(UiText.Format($"订阅失败 {subFailedCount} 张"));
            if (execResult.CleanupFailedCount > 0)
                parts.Add(UiText.Format($"移出失败 {execResult.CleanupFailedCount} 条"));
            if (execResult.SkippedCleanupCount > 0)
                parts.Add(UiText.Format($"跳过移出 {execResult.SkippedCleanupCount} 条"));
            string msg = string.Join(" · ", parts);
            _options.ShowToast(UiText.Get("已完成"), execResult.Errors.Length > 0 && execResult.CleanupFailedCount > 0 ? execResult.Errors[0] : msg);
            ProgressStatusText.Text = msg;

            RefreshAllViews(preserveSelection: true);
            if (refreshTask is not null) await refreshTask;
        }
        catch (OperationCanceledException) when (localCts.IsCancellationRequested || _windowCts.IsCancellationRequested || _isClosed)
        {
            UpdateCheckpointAfterExecution();
            if (!_isClosed) RefreshHistoryCountCache();
            if (Volatile.Read(ref subscribedCount) > 0 && !refreshTriggered)
                _ = _options.OnSubscribedRefreshAsync(CancellationToken.None);
            if (!_isClosed && !_isHidden)
                ProgressStatusText.Text = UiText.Get("已取消执行");
            else if (!_isClosed)
                _pendingRefreshOnShow = true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UpdateCheckpointAfterExecution();
            if (!_isClosed && !_isHidden) _options.ShowToast(UiText.Get("执行出错"), ex.Message);
            else if (!_isClosed) _pendingRefreshOnShow = true;
        }
        finally
        {
            _ = Interlocked.CompareExchange(ref _executionCts, null, localCts);
            _isExecuting = false;
            localCts.Dispose();

            if (_disposeDeferredUntilExecutionEnds)
            {
                DisposeCoordinatorAndClients();
            }
            else if (!_isClosed)
            {
                ScanProgressBar.IsIndeterminate = false;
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
                    RefreshAllViews(preserveSelection: true);
                }
            }
        }
    }
}
