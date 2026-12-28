using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    private CancellationTokenSource? _downloadTrackCts;
    private ulong[] _remainingDownloadIds = [];
    private BilibiliDownloadProgressSnapshot? _lastDownloadSnapshot;
    private bool _downloadBannerDismissed;
    private bool _isRetryingDownload;
    private Grid? _dlBannerRow;
    private TextBlock? _dlBannerText;
    private Button? _dlRetryBtn;
    private Button? _dlOpenSteamBtn;

    private void StopDownloadTracking()
    {
        if (_downloadTrackCts is not null)
        {
            try { _downloadTrackCts.Cancel(); } catch (ObjectDisposedException) { }
            _downloadTrackCts.Dispose();
            _downloadTrackCts = null;
        }
        _remainingDownloadIds = [];
        _lastDownloadSnapshot = null;
    }

    private void RestoreDownloadProgressBannerIfActive()
    {
        if (_isClosed || _isBatchLookupRunning || _hasBatchLookupRetryBanner || _downloadBannerDismissed)
            return;
        if (_lastDownloadSnapshot is { } snap && _remainingDownloadIds.Length > 0)
            RenderDownloadProgressBanner(snap);
    }

    private void StartTrackingSubscribedDownloads(IReadOnlyCollection<ulong> workshopIds)
    {
        if (_isClosed || workshopIds is null || workshopIds.Count == 0)
            return;

        ulong[] ids = workshopIds.Where(id => id != 0).Distinct().ToArray();
        if (ids.Length == 0)
            return;

        StopDownloadTracking();
        _remainingDownloadIds = ids;
        _downloadBannerDismissed = false;
        _downloadTrackCts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        var ct = _downloadTrackCts.Token;

        _ = PollDownloadProgressAsync(ids, ct);
    }

    private async Task PollDownloadProgressAsync(ulong[] ids, CancellationToken ct)
    {
        int prevInstalled = 0;
        ulong prevBytes = 0;
        long lastProgressTickMs = Environment.TickCount64;
        bool completionRefreshFired = false;

        try
        {
            while (!ct.IsCancellationRequested && !_isClosed && !_isHidden)
            {
                IReadOnlyDictionary<ulong, WorkshopDownloadStatus> statuses;
                bool pollSucceeded = false;
                try
                {
                    statuses = await WorkshopSubscriptions.GetDownloadStatusesAsync(executable: null, ids, ct);
                    pollSucceeded = true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception)
                {
                    statuses = new Dictionary<ulong, WorkshopDownloadStatus>();
                }

                if (_isClosed || _isHidden || ct.IsCancellationRequested)
                    break;

                if (!pollSucceeded)
                {
                    // Never count failed status polls toward the 25s stall alert.
                    lastProgressTickMs = Environment.TickCount64;
                    await Task.Delay(TimeSpan.FromMilliseconds(2500), ct);
                    continue;
                }

                long now = Environment.TickCount64;
                var eval = BilibiliDownloadProgressTracker.Evaluate(
                    ids,
                    statuses,
                    prevInstalled,
                    prevBytes,
                    TimeSpan.FromMilliseconds(Math.Max(0, now - lastProgressTickMs)));

                if (eval.ProgressAdvanced)
                {
                    prevInstalled = eval.InstalledCount;
                    prevBytes = eval.TotalBytesDownloaded;
                    lastProgressTickMs = now;
                }
                _remainingDownloadIds = eval.RemainingIds;
                _lastDownloadSnapshot = eval.IsComplete ? null : eval;

                bool canUpdateBanner = !_isBatchLookupRunning && !_hasBatchLookupRetryBanner && !_downloadBannerDismissed;
                if (canUpdateBanner)
                    RenderDownloadProgressBanner(eval);

                if (eval.IsComplete)
                {
                    if (!canUpdateBanner && !_isClosed)
                        _options.ShowToast(UiText.Get("已完成"), UiText.Format($"Steam 下载完成：全部 {eval.TotalCount} 张已入库"));

                    if (!completionRefreshFired)
                    {
                        completionRefreshFired = true;
                        try
                        {
                            await _options.OnSubscribedRefreshAsync(CancellationToken.None);
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            System.Diagnostics.Debug.WriteLine($"Post-download refresh failed: {ex.GetType().Name}");
                        }
                    }
                    break;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(2500), ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void EnsureDownloadBannerControls()
    {
        if (_dlBannerRow is not null) return;

        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var msg = new TextBlock
        {
            FontSize = 13,
            IsTextSelectionEnabled = true,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var retryBtn = new Button
        {
            Content = UiText.Get("重新触发下载"),
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Foreground = _dotPendingBrush,
            Background = _transparentBrush,
            BorderBrush = _dotPendingBrush,
            BorderThickness = new Thickness(1)
        };
        retryBtn.Click += async (_, _) =>
        {
            if (_isClosed || _isRetryingDownload || _isScanning || _isExecuting) return;
            ulong[] rem = _remainingDownloadIds;
            if (rem.Length == 0) return;
            _isRetryingDownload = true;
            retryBtn.IsEnabled = false;
            try
            {
                await WorkshopSubscriptions.SubscribeAsync(executable: null, rem, expandCollections: false, triggerDownload: true, progress: null, _windowCts.Token);
                if (!_isClosed)
                    StartTrackingSubscribedDownloads(rem);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!_isClosed) _options.ShowToast(UiText.Get("执行出错"), ex.Message);
            }
            finally
            {
                _isRetryingDownload = false;
                if (!_isClosed)
                    retryBtn.IsEnabled = !_isScanning && !_isExecuting;
            }
        };

        var openSteamBtn = new Button
        {
            Content = UiText.Get("打开 Steam"),
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        openSteamBtn.Click += (_, _) => _ = Windows.System.Launcher.LaunchUriAsync(new Uri("steam://open/downloads"));

        var dismissBtn = new Button
        {
            Content = new FontIcon { Glyph = "\uE711", FontSize = 12 },
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            Background = _transparentBrush,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center
        };
        dismissBtn.Click += (_, _) =>
        {
            _downloadBannerDismissed = true;
            if (!_isBatchLookupRunning && !_hasBatchLookupRetryBanner)
                BatchProgressBanner.Visibility = Visibility.Collapsed;
        };

        Grid.SetColumn(msg, 0);
        Grid.SetColumn(retryBtn, 1);
        Grid.SetColumn(openSteamBtn, 2);
        Grid.SetColumn(dismissBtn, 3);
        row.Children.Add(msg);
        row.Children.Add(retryBtn);
        row.Children.Add(openSteamBtn);
        row.Children.Add(dismissBtn);

        _dlBannerRow = row;
        _dlBannerText = msg;
        _dlRetryBtn = retryBtn;
        _dlOpenSteamBtn = openSteamBtn;
    }

    private void RenderDownloadProgressBanner(BilibiliDownloadProgressSnapshot eval)
    {
        if (_isClosed || _isBatchLookupRunning || _hasBatchLookupRetryBanner)
            return;

        EnsureDownloadBannerControls();
        if (!ReferenceEquals(BatchProgressBanner.Child, _dlBannerRow))
            BatchProgressBanner.Child = _dlBannerRow;

        if (eval.IsComplete)
        {
            BatchProgressBanner.Background = _selectedTintBrush;
            BatchProgressBanner.BorderBrush = _dotExactBrush;
            _dlBannerText!.Foreground = _textPrimaryBrush;
            _dlBannerText.Text = UiText.Format($"Steam 下载完成：全部 {eval.TotalCount} 张已入库");
        }
        else if (eval.IsStalled)
        {
            BatchProgressBanner.Background = _dupAlertTintBrush;
            BatchProgressBanner.BorderBrush = _dotPendingBrush;
            _dlBannerText!.Foreground = _dotPendingBrush;
            _dlBannerText.Text = UiText.Format($"Steam 下载暂无进展：已下载 {eval.InstalledCount}/{eval.TotalCount} · 等待中 {eval.PendingCount}（可能被限速或暂停）");
        }
        else
        {
            BatchProgressBanner.Background = _selectedTintBrush;
            BatchProgressBanner.BorderBrush = _tabAccentLineBrush;
            _dlBannerText!.Foreground = _textPrimaryBrush;
            _dlBannerText.Text = UiText.Format($"Steam 下载中：已下载 {eval.InstalledCount}/{eval.TotalCount} · 下载中 {eval.DownloadingCount} · 等待中 {eval.PendingCount}");
        }

        _dlRetryBtn!.Visibility = eval.IsStalled && _remainingDownloadIds.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _dlRetryBtn.IsEnabled = !_isRetryingDownload && !_isScanning && !_isExecuting;
        _dlOpenSteamBtn!.Visibility = eval.IsComplete ? Visibility.Collapsed : Visibility.Visible;
        BatchProgressBanner.Visibility = Visibility.Visible;
    }
}
