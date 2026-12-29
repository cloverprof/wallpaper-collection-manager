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

        FooterCountText.Text = UiText.Format($"待订阅 {exec.PendingSubscriptionCount:N0} 项");
        FooterBreakdownText.Text = UiText.Format($"场景 {sp.SceneCount:N0} · 视频 {sp.VideoCount:N0} · 网页 {sp.WebCount:N0}");

        if (sp.UniqueItemCount == 0)
            FooterSizeText.Text = UiText.Format($"共 {"0 MB"}");
        else if (sp.HasUnknownSizes)
            FooterSizeText.Text = UiText.Format($"至少 {FormatFileSize(sp.KnownTotalBytes)}") + " · " + UiText.Format($"{sp.UnknownSizeCount}项大小未知");
        else
            FooterSizeText.Text = UiText.Format($"共 {FormatFileSize(sp.KnownTotalBytes)}");

        // 3 DIP proportional segment bar driven strictly by known byte shares.
        if (sp.KnownTotalBytes > 0)
        {
            double s = Math.Max(0, sp.SceneShare);
            double v = Math.Max(0, sp.VideoShare);
            double w = Math.Max(0, sp.WebShare);
            double o = Math.Max(0, sp.UnknownTypeShare);
            double rest = Math.Max(0, 1.0 - s - v - w - o);
            FooterColScene.Width = new GridLength(s, GridUnitType.Star);
            FooterColVideo.Width = new GridLength(v, GridUnitType.Star);
            FooterColWeb.Width = new GridLength(w, GridUnitType.Star);
            FooterColOther.Width = new GridLength(o, GridUnitType.Star);
            FooterColRest.Width = new GridLength(rest, GridUnitType.Star);
            ToolTipService.SetToolTip(SpaceSummaryTrigger,
                $"{UiText.Get("场景")} {sp.SceneCount} ({s:P0}) · {UiText.Get("视频")} {sp.VideoCount} ({v:P0}) · {UiText.Get("网页")} {sp.WebCount} ({w:P0})");
        }
        else
        {
            FooterColScene.Width = new GridLength(0, GridUnitType.Star);
            FooterColVideo.Width = new GridLength(0, GridUnitType.Star);
            FooterColWeb.Width = new GridLength(0, GridUnitType.Star);
            FooterColOther.Width = new GridLength(0, GridUnitType.Star);
            FooterColRest.Width = new GridLength(1, GridUnitType.Star);
            ToolTipService.SetToolTip(SpaceSummaryTrigger, null);
        }

        FooterRemovalText.Text = UiText.Format($"待移出 {exec.PendingRemovalVideoCount:N0} 条") + " · " + UiText.Format($"保留 {exec.KeptVideoCount:N0} 条");
        FooterUndoButton.Visibility = _coordinator.CanUndo ? Visibility.Visible : Visibility.Collapsed;
        FooterUndoButton.IsEnabled = _coordinator.CanUndo && !_isScanning && !_isExecuting;
        FooterExportButton.IsEnabled = _coordinator.Items.Count > 0 && !_isScanning && !_isExecuting;
        ExecuteActionsButton.IsEnabled = exec.CanExecute && !_isScanning && !_isExecuting;
        FooterChevronIcon.Glyph = _isSpaceDrawerOpen ? "\uE70D" : "\uE70E";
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
