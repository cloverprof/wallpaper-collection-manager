using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    private CancellationTokenSource? _rescoreCts;
    private bool _isRescoring;
    private bool _rescoreBannerDismissed;
    private CancellationTokenSource? _restoreBackfillCts;
    private int _restoreBackfillEpoch;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _loadedCoverScoreTimer;
    private CancellationTokenSource? _loadedCoverScoreCts;
    private int _loadedCoverScoreEpoch;
    private string? _pendingLoadedCoverScoreItemKey;
    private bool _suppressAutoScoreSchedule;
    private int _itemsSinceLastCheckpointFlush;
    private long _lastCheckpointFlushTickMs;
    private int _checkpointFlushInFlight;
    private long _checkpointWriteEpoch;
    private const int CheckpointFlushItemInterval = 10;
    private const long CheckpointFlushTimeIntervalMs = 5000;

    private void InitializeRestoreBanner() { }

    private void CancelRescore()
    {
        if (_rescoreCts is not null)
        {
            try { _rescoreCts.Cancel(); } catch (ObjectDisposedException) { }
            _rescoreCts.Dispose();
            _rescoreCts = null;
        }
        _isRescoring = false;
    }

    private void CancelRestoreBackfill()
    {
        Interlocked.Increment(ref _restoreBackfillEpoch);
        var cts = Interlocked.Exchange(ref _restoreBackfillCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private void CancelLoadedCoverAutoScore()
    {
        Interlocked.Increment(ref _loadedCoverScoreEpoch);
        _pendingLoadedCoverScoreItemKey = null;
        _loadedCoverScoreTimer?.Stop();
        var cts = Interlocked.Exchange(ref _loadedCoverScoreCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private void DisposeLoadedCoverAutoScore()
    {
        CancelLoadedCoverAutoScore();
        if (_loadedCoverScoreTimer is not null)
        {
            _loadedCoverScoreTimer.Stop();
            _loadedCoverScoreTimer.Tick -= OnLoadedCoverScoreTimerTick;
            _loadedCoverScoreTimer = null;
        }
    }

    private void StartRestoreUncomparedBackfill()
    {
        if (_isClosed || _isHidden || _isScanning || _isExecuting || _isRescoring || _isBatchLookupRunning)
            return;
        if (_coordinator.CountUncomparedNonDirectTargets() == 0)
            return;

        CancelRestoreBackfill();
        int runId = Interlocked.Increment(ref _restoreBackfillEpoch);
        var localCts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        var prev = Interlocked.Exchange(ref _restoreBackfillCts, localCts);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch (ObjectDisposedException) { }
        }

        string? currentKey = CurrentItem?.Key;
        BilibiliTabKey activeTab = _activeTab;
        var ct = localCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                int computedCount = await _coordinator.ComputeBackfillUncomparedEvidenceAsync(
                    prioritizedItemKey: currentKey,
                    prioritizedTab: activeTab,
                    onEvidenceReady: computed =>
                    {
                        if (_isClosed || _isHidden || ct.IsCancellationRequested || runId != Volatile.Read(ref _restoreBackfillEpoch))
                            return;
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            if (_isClosed || _isHidden || _isScanning || _isExecuting || _isRescoring || _isBatchLookupRunning
                                || ct.IsCancellationRequested || runId != Volatile.Read(ref _restoreBackfillEpoch))
                            {
                                return;
                            }
                            var commitRes = _coordinator.CommitComputedVisualEvidence(computed);
                            if (commitRes.NewlyScoredCount > 0)
                                ApplyAutoScoredItemOnUiThread(computed.Item);
                        });
                    },
                    ct);

                if (computedCount > 0 && !_isClosed && !ct.IsCancellationRequested && runId == Volatile.Read(ref _restoreBackfillEpoch))
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_isClosed || _isScanning || _isExecuting || _isRescoring || _isBatchLookupRunning
                            || runId != Volatile.Read(ref _restoreBackfillEpoch))
                        {
                            return;
                        }
                        ScheduleBackgroundCheckpointFlush(isComplete: _scanCompletedCleanly);
                    });
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Restore cover backfill skipped: {ex.GetType().Name}");
            }
            finally
            {
                _ = Interlocked.CompareExchange(ref _restoreBackfillCts, null, localCts);
                try { localCts.Dispose(); } catch (ObjectDisposedException) { }
            }
        });
    }

    private void ScheduleLoadedCoverAutoScore(BilibiliHarvestItem item)
    {
        if (_isClosed || _isHidden || _isScanning || _isExecuting || _isRescoring || _isBatchLookupRunning || _suppressAutoScoreSchedule)
            return;
        if (!BilibiliHarvestCoordinator.HasUncomparedNonDirectCandidate(item))
            return;

        _pendingLoadedCoverScoreItemKey = item.Key;
        if (_loadedCoverScoreTimer is null)
        {
            _loadedCoverScoreTimer = DispatcherQueue.CreateTimer();
            _loadedCoverScoreTimer.IsRepeating = false;
            _loadedCoverScoreTimer.Interval = TimeSpan.FromMilliseconds(120);
            _loadedCoverScoreTimer.Tick += OnLoadedCoverScoreTimerTick;
        }
        _loadedCoverScoreTimer.Stop();
        _loadedCoverScoreTimer.Start();
    }

    private void OnLoadedCoverScoreTimerTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (_isClosed || _isHidden || _isScanning || _isExecuting || _isRescoring || _isBatchLookupRunning)
            return;
        string? itemKey = _pendingLoadedCoverScoreItemKey;
        _pendingLoadedCoverScoreItemKey = null;
        if (string.IsNullOrWhiteSpace(itemKey))
            return;
        var item = CurrentItem;
        if (item is null || !string.Equals(item.Key, itemKey, StringComparison.Ordinal))
            return;
        if (!BilibiliHarvestCoordinator.HasUncomparedNonDirectCandidate(item))
            return;

        int runId = Interlocked.Increment(ref _loadedCoverScoreEpoch);
        var localCts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        var prev = Interlocked.Exchange(ref _loadedCoverScoreCts, localCts);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch (ObjectDisposedException) { }
        }
        var ct = localCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                var computed = await _coordinator.ComputeUncomparedEvidenceFromLoadedCoversAsync(item, ct);
                if (computed is null || _isClosed || _isHidden || ct.IsCancellationRequested
                    || runId != Volatile.Read(ref _loadedCoverScoreEpoch))
                {
                    return;
                }
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isClosed || _isHidden || _isScanning || _isExecuting || _isRescoring || _isBatchLookupRunning
                        || ct.IsCancellationRequested || runId != Volatile.Read(ref _loadedCoverScoreEpoch))
                    {
                        return;
                    }
                    var commitRes = _coordinator.CommitComputedVisualEvidence(computed);
                    if (commitRes.NewlyScoredCount > 0)
                        ApplyAutoScoredItemOnUiThread(computed.Item);
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Loaded-cover auto-score skipped: {ex.GetType().Name}");
            }
            finally
            {
                _ = Interlocked.CompareExchange(ref _loadedCoverScoreCts, null, localCts);
                try { localCts.Dispose(); } catch (ObjectDisposedException) { }
            }
        });
    }

    private void ApplyAutoScoredItemOnUiThread(BilibiliHarvestItem item)
    {
        if (_isClosed || _isHidden) return;
        ApplyRowPolicy(item);
        var summary = _coordinator.BuildSummary(isDryRunOverride: true);
        _lastSummary = summary;
        UpdateBucketCounts(summary);
        UpdateExecutionBar();
        RefreshVisibleWheelStates();
        if (_isSpaceDrawerOpen) RefreshSpaceDrawerItems();

        if (ReferenceEquals(CurrentItem, item))
        {
            bool prevSuppress = _suppressAutoScoreSchedule;
            _suppressAutoScoreSchedule = true;
            try
            {
                BindWorkspaceForItem(item);
            }
            finally
            {
                _suppressAutoScoreSchedule = prevSuppress;
            }
        }
        else if (BilibiliHarvestSpaceStats.MapBucketToTab(item.Bucket) == _activeTab
            && Array.IndexOf(_currentBucketItems, item) < 0)
        {
            RebuildCurrentBucketList(preserveSelection: true);
        }

        ScheduleBackgroundCheckpointFlush(isComplete: _scanCompletedCleanly);
    }

    private static int GetRemainingQueueCount(BilibiliHarvestCheckpoint cp)
    {
        if (cp.PendingVideoQueue.Length > 0)
        {
            var doneKeys = cp.AnalyzedItems.Select(x => x.Key);
            return BilibiliHarvestCoordinator.FilterRemainingVideos(cp.PendingVideoQueue, doneKeys).Length;
        }
        return Math.Max(0, cp.TotalQueuedVideos - cp.CompletedVideoCount);
    }

    private void ShowRestoreBanner(BilibiliHarvestCheckpoint cp)
    {
        _activeRestoredCheckpoint = cp;
        UpdateRestoreBannerVisuals(cp);
        RestoreStatusButton.Visibility = Visibility.Visible;
        UpdateSourcePanelVisibility();
    }

    private void HideRestoreBanner()
    {
        RestoreStatusButton.Visibility = Visibility.Collapsed;
        RescoreBannerHost.Visibility = Visibility.Collapsed;
        UpdateTitleBarPassthroughRects();
    }

    private void UpdateRestoreBannerVisuals(BilibiliHarvestCheckpoint cp)
    {
        int completed = Math.Max(cp.CompletedVideoCount, cp.AnalyzedItems.Length);
        int total = Math.Max(cp.TotalQueuedVideos, Math.Max(cp.PendingVideoQueue.Length, completed));
        int remaining = GetRemainingQueueCount(cp);
        bool incomplete = !cp.IsComplete && remaining > 0;

        if (incomplete)
        {
            RestoreStatusText.Text = UiText.Format($"未完成 {completed}/{total}");
            RestoreStatusText.Foreground = _dotPendingBrush;
        }
        else
        {
            string hhmm = cp.UpdatedUtc.ToLocalTime().ToString("HH:mm", CultureInfo.CurrentCulture);
            RestoreStatusText.Text = UiText.Format($"已恢复上次进度 · {hhmm}");
            RestoreStatusText.Foreground = _textSecondaryBrush;
        }

        // One-time V1/older cover-recognition banner (NEVER auto-fires network requests!).
        bool needsRescore = (BilibiliHarvestCheckpointStore.NeedsCoverRescore(cp)
            || BilibiliHarvestCheckpointStore.NeedsCalibrationRescore(cp))
            && _coordinator.CountOutdatedRescoreTargets() > 0;
        if (needsRescore && !_rescoreBannerDismissed && !_isRescoring)
            ShowRescorePromptBanner();
        else if (!_isRescoring)
            RescoreBannerHost.Visibility = Visibility.Collapsed;

        UpdateTitleBarPassthroughRects();
    }

    private void ShowRescorePromptBanner()
    {
        RescoreBannerHost.Background = _selectedTintBrush;
        RescoreBannerHost.BorderBrush = _tabAccentLineBrush;
        RescoreBannerHost.Visibility = Visibility.Visible;

        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        row.Children.Add(new FontIcon { Glyph = "\uE946", FontSize = 14, Foreground = _tabAccentLineBrush, VerticalAlignment = VerticalAlignment.Center });
        var txt = new TextBlock
        {
            Text = UiText.Get("上次使用了旧版封面识别") + " · " + UiText.Get("新版更适合识别裁切和缩放后的图片"),
            FontSize = 13,
            Foreground = _textPrimaryBrush,
            IsTextSelectionEnabled = true,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var runBtn = new Button
        {
            Content = UiText.Get("用新版算法重算封面"),
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Foreground = _tabAccentLineBrush,
            Background = _transparentBrush,
            BorderBrush = _tabAccentLineBrush,
            BorderThickness = new Thickness(1)
        };
        ToolTipService.SetToolTip(runBtn, UiText.Get("将下载缺失的封面图片"));
        runBtn.Click += (_, _) => _ = RunRescoreCoversAsync();

        var dismissBtn = new Button
        {
            Content = new FontIcon { Glyph = "\uE711", FontSize = 12 },
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            Background = _transparentBrush,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(6)
        };
        dismissBtn.Click += (_, _) =>
        {
            _rescoreBannerDismissed = true;
            RescoreBannerHost.Visibility = Visibility.Collapsed;
        };

        Grid.SetColumn(txt, 1); Grid.SetColumn(runBtn, 2); Grid.SetColumn(dismissBtn, 3);
        row.Children.Add(txt); row.Children.Add(runBtn); row.Children.Add(dismissBtn);
        RescoreBannerHost.Child = row;
    }

    private void OnRestoreStatusFlyoutOpening(object? sender, object e)
    {
        if (RestoreStatusButton.Flyout is not MenuFlyout flyout) return;
        flyout.Items.Clear();
        var cp = _activeRestoredCheckpoint;
        bool busy = _isScanning || _isExecuting;

        if (cp is { IsComplete: false } && GetRemainingQueueCount(cp) > 0)
        {
            var resume = new MenuFlyoutItem
            {
                Text = UiText.Format($"继续扫描剩余 {GetRemainingQueueCount(cp)} 条"),
                Icon = new FontIcon { Glyph = "\uE768" },
                IsEnabled = !busy
            };
            resume.Click += (_, _) => _ = ResumeFromCheckpointAsync(cp);
            flyout.Items.Add(resume);
        }

        if (_coordinator.Items.Count > 0)
        {
            int uncomparedCount = _coordinator.CountUncomparedCoverTargets();
            if (uncomparedCount > 0)
            {
                var rescoreMissing = new MenuFlyoutItem
                {
                    Text = UiText.Format($"补算未比对封面 ({uncomparedCount})"),
                    Icon = new FontIcon { Glyph = "\uE91B" },
                    IsEnabled = !busy && !_isRescoring
                };
                rescoreMissing.Click += (_, _) => _ = RunRescoreUncomparedCoversAsync();
                flyout.Items.Add(rescoreMissing);
            }

            var rescoreAll = new MenuFlyoutItem
            {
                Text = UiText.Get("全部重新比对封面"),
                Icon = new FontIcon { Glyph = "\uE91B" },
                IsEnabled = !busy && !_isRescoring
            };
            rescoreAll.Click += (_, _) => _ = RunRescoreCoversAsync(onlyOutdated: false);
            flyout.Items.Add(rescoreAll);
        }

        if (_account is { IsLoggedIn: true } && _mode == HarvestMode.BuiltIn)
        {
            var rescan = new MenuFlyoutItem
            {
                Text = UiText.Get("重新扫描"),
                Icon = new FontIcon { Glyph = "\uE72C" },
                IsEnabled = !busy
            };
            rescan.Click += (s, _) => StartScanButton_Click(s, new RoutedEventArgs());
            flyout.Items.Add(rescan);
        }

        if (flyout.Items.Count > 0) flyout.Items.Add(new MenuFlyoutSeparator());
        var clear = new MenuFlyoutItem
        {
            Text = UiText.Get("清空结果"),
            Icon = new FontIcon { Glyph = "\uE74D" },
            IsEnabled = !busy
        };
        clear.Click += (_, _) => _ = ConfirmAndClearResultsAsync();
        flyout.Items.Add(clear);
    }

    private Task RunRescoreCoversAsync(bool onlyOutdated = true)
    {
        int initialTargets = onlyOutdated
            ? _coordinator.CountOutdatedRescoreTargets()
            : _coordinator.CountEligibleRescoreTargets();
        return RunRescoreCoversCoreAsync(
            (progress, ct) => _coordinator.RescoreCoversAsync(progress, ct, onlyOutdated),
            initialTargets);
    }

    private Task RunRescoreUncomparedCoversAsync()
    {
        int initialTargets = _coordinator.CountUncomparedCoverTargets();
        return RunRescoreCoversCoreAsync(
            (progress, ct) => _coordinator.RescoreUncomparedCoversAsync(progress, ct),
            initialTargets);
    }

    private async Task RunRescoreCoversCoreAsync(
        Func<IProgress<WorkbenchRescoreProgress>, CancellationToken, Task<WorkbenchRescoreResult>> runner,
        int initialTargets)
    {
        if (_isClosed || _isRescoring || _isScanning || _isExecuting || _coordinator.Items.Count == 0)
            return;

        CancelRestoreBackfill();
        CancelLoadedCoverAutoScore();
        _isRescoring = true;
        _rescoreBannerDismissed = false;
        _rescoreCts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        var ct = _rescoreCts.Token;

        var statusText = new TextBlock { FontSize = 13, Foreground = _textPrimaryBrush, IsTextSelectionEnabled = true, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var browseBtn = new Button
        {
            Content = UiText.Get("继续浏览"),
            Height = 30,
            MinWidth = 76,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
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
        cancelBtn.Click += (_, _) => CancelRescore();

        var bar = new Grid { ColumnSpacing = 10 };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(browseBtn, 1); Grid.SetColumn(cancelBtn, 2);
        bar.Children.Add(statusText); bar.Children.Add(browseBtn); bar.Children.Add(cancelBtn);
        RescoreBannerHost.Child = bar;
        RescoreBannerHost.Visibility = Visibility.Visible;
        statusText.Text = UiText.Format($"正在重新比较封面 {0}/{initialTargets}");

        int lastFlushedCompleted = 0;
        var progress = new Progress<WorkbenchRescoreProgress>(p =>
        {
            if (_isClosed || !_isRescoring) return;
            statusText.Text = UiText.Format($"正在重新比较封面 {p.Completed}/{p.Total}");
            if (p.Completed - lastFlushedCompleted >= 10)
            {
                lastFlushedCompleted = p.Completed;
                ScheduleBackgroundCheckpointFlush(isComplete: _scanCompletedCleanly);
            }
        });

        try
        {
            var result = await runner(progress, ct);
            if (_isClosed) return;
            _isRescoring = false;
            _rescoreBannerDismissed = true;
            _activeRestoredCheckpoint = PersistCheckpointSync(isComplete: _scanCompletedCleanly);
            RefreshAllViews(preserveSelection: true);
            UiSoundService.Shared.Play(UiSoundCue.Confirm);
            string summaryMsg = result.FailedItems > 0
                ? UiText.Get("重算完成") + " · " + UiText.Format($"{result.FailedItems}张封面未能重新比较")
                : UiText.Get("重算完成");
            _options.ShowToast(UiText.Get("重算完成"), summaryMsg);
            RescoreBannerHost.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
            _isRescoring = false;
            if (!_isClosed)
            {
                _activeRestoredCheckpoint = PersistCheckpointSync(isComplete: _scanCompletedCleanly);
                RefreshAllViews(preserveSelection: true);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed) _options.ShowToast(UiText.Get("封面重算失败"), ex.Message);
        }
        finally
        {
            _isRescoring = false;
            _rescoreCts?.Dispose();
            _rescoreCts = null;
            if (!_isClosed && _activeRestoredCheckpoint is not null)
                UpdateRestoreBannerVisuals(_activeRestoredCheckpoint);
        }
    }

    private async Task ConfirmAndClearResultsAsync()
    {
        if (_isClosed || _isScanning || _isExecuting || _isDialogOpen) return;
        var confirm = new ContentDialog
        {
            Title = UiText.Get("清空结果"),
            Content = new TextBlock { Text = UiText.Get("确定要清空当前扫描结果和进度吗？清空后需要重新扫描或导入。"), TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = UiText.Get("确认清空"),
            CloseButtonText = UiText.Get("取消"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await TryShowDialogAsync(confirm) != ContentDialogResult.Primary || _isClosed) return;
        Interlocked.Increment(ref _checkpointWriteEpoch);
        CancelRestoreBackfill();
        CancelLoadedCoverAutoScore();
        StopDownloadTracking();
        _checkpointStore.Delete();
        _activeRestoredCheckpoint = null;
        _activeScannedSources = null;
        _scanCompletedCleanly = false;
        HideRestoreBanner();
        _coordinator.Clear();
        _lastKeyPerTab.Clear();
        _sourcePanelExpanded = true;
        UpdateSourcePanelVisibility();
        UpdateSourceSummaryHeader();
        RefreshAllViews(preserveSelection: false);
    }

    private void TryRestoreBuiltInCheckpoint(long accountMid)
    {
        if (_isClosed || accountMid <= 0) return;
        var cp = _checkpointStore.LoadForAccount(accountMid);
        if (cp is null || (cp.AnalyzedItems.Length == 0 && cp.PendingVideoQueue.Length == 0)) return;
        ApplyRestoredSourcesToUi(cp.SelectedSources);
        ApplyRestoredCheckpointToUi(cp);
    }

    private void ApplyRestoredCheckpointToUi(BilibiliHarvestCheckpoint cp)
    {
        ApplyRestoredFilterStateToUi(cp.FilterState);
        _coordinator.RestoreFromCheckpoint(cp);
        _coordinator.ReconcileRestoredAutoItems();
        _activeScannedSources = cp.Mode == BilibiliCheckpointMode.BuiltIn ? cp.SelectedSources : null;
        _rescoreBannerDismissed = false;
        _scanCompletedCleanly = cp.IsComplete;
        var summary = _coordinator.BuildSummary(isDryRunOverride: true);
        _lastSummary = summary;
        var counts = BilibiliTabCounts.FromSummary(summary, _cachedHistoryCount);
        _activeTab = counts.Get(cp.ActiveTab) > 0 ? cp.ActiveTab : PickBestInitialTab(summary);
        _sourcePanelExpanded = false;
        UpdateSourceSummaryHeader();
        UpdateSourcePanelVisibility();
        UpdateBucketVisuals();
        RefreshAllViews(preserveSelection: false);
        ShowRestoreBanner(cp);
        if (!_isScanning && !_isExecuting)
        {
            StartBackgroundCompilationQueue();
            StartRestoreUncomparedBackfill();
        }
    }

    private void CaptureCurrentFilterState()
    {
        _lastFilterState = new BilibiliCheckpointFilterState(
            TypeTag: null,
            MaxSizeBytes: null,
            MaxVideosToScan: ResolveMaxScanCount(),
            EnableCoverOcr: CoverOcrCheck.IsChecked == true);
    }

    private BilibiliHarvestCheckpoint? BuildCheckpointSnapshot(bool isComplete)
    {
        var mode = _mode == HarvestMode.AiBridge ? BilibiliCheckpointMode.AiBridge : BilibiliCheckpointMode.BuiltIn;
        long accountMid = mode == BilibiliCheckpointMode.AiBridge ? 0 : (_account?.Mid ?? 0);
        if (mode == BilibiliCheckpointMode.BuiltIn && accountMid <= 0) return null;
        var items = _coordinator.Items;
        var queue = _coordinator.PendingVideoQueue;
        if (items.Count == 0 && queue.Count == 0) return null;

        var analyzed = new BilibiliCheckpointItem[items.Count];
        for (int i = 0; i < items.Count; i++)
            analyzed[i] = BilibiliHarvestCheckpointStore.ToSnapshot(items[i], 0);

        var queueArr = queue as BilibiliVideoItem[] ?? queue.ToArray();
        int totalQueued = Math.Max(queueArr.Length, analyzed.Length);
        int remaining = queueArr.Length > 0
            ? BilibiliHarvestCoordinator.FilterRemainingVideos(queueArr, analyzed.Select(a => a.Key)).Length
            : Math.Max(0, totalQueued - analyzed.Length);
        // When a scan finishes naturally (isComplete == true), treat it as complete even if some
        // entries were skipped/deduplicated so the header never gets stuck on fake "未完成 323/326".
        bool effectiveComplete = isComplete
            ? analyzed.Length > 0 || queueArr.Length == 0
            : false;
        if (effectiveComplete && remaining > 0)
            queueArr = analyzed.Select(a => a.Video).ToArray();

        return new BilibiliHarvestCheckpoint(
            Version: BilibiliHarvestCheckpointStore.CurrentVersion,
            AccountMid: accountMid,
            Mode: mode,
            UpdatedUtc: DateTimeOffset.UtcNow,
            IsComplete: effectiveComplete,
            TotalQueuedVideos: totalQueued,
            CompletedVideoCount: analyzed.Length,
            SelectedSources: _activeScannedSources ?? _lastSelectedSources,
            FilterState: _lastFilterState,
            ActiveTab: _activeTab,
            PendingVideoQueue: queueArr,
            AnalyzedItems: analyzed,
            PreferencesSnapshot: _coordinator.ActivePreferences,
            CandidatePoolLimitAtScan: BilibiliHarvestCoordinator.MaxRetainedCandidatesPerVideo,
            CandidateDiscoveryVersion: BilibiliHarvestCheckpointStore.CurrentDiscoveryVersion,
            VisualScorerVersion: _coordinator.VisualScorerVersion,
            LegacyMigrationSource: _activeRestoredCheckpoint?.LegacyMigrationSource,
            LastSuccessfulScanUtc: effectiveComplete ? DateTimeOffset.UtcNow : _activeRestoredCheckpoint?.LastSuccessfulScanUtc,
            VisualCalibrationRevision: _coordinator.VisualCalibrationRevision);
    }

    private void ScheduleBackgroundCheckpointFlush(bool isComplete)
    {
        if (Interlocked.CompareExchange(ref _checkpointFlushInFlight, 1, 0) != 0) return;
        Interlocked.Exchange(ref _itemsSinceLastCheckpointFlush, 0);
        Volatile.Write(ref _lastCheckpointFlushTickMs, Environment.TickCount64);
        var snapshot = BuildCheckpointSnapshot(isComplete);
        if (snapshot is null) { Interlocked.Exchange(ref _checkpointFlushInFlight, 0); return; }
        long writeEpoch = Interlocked.Increment(ref _checkpointWriteEpoch);
        _ = Task.Run(() =>
        {
            try { _checkpointStore.Save(snapshot, () => Volatile.Read(ref _checkpointWriteEpoch) == writeEpoch); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
            finally { Interlocked.Exchange(ref _checkpointFlushInFlight, 0); }
        });
    }

    private BilibiliHarvestCheckpoint? PersistCheckpointSync(bool isComplete)
    {
        Interlocked.Exchange(ref _itemsSinceLastCheckpointFlush, 0);
        Volatile.Write(ref _lastCheckpointFlushTickMs, Environment.TickCount64);
        var snapshot = BuildCheckpointSnapshot(isComplete);
        if (snapshot is null) return null;
        long writeEpoch = Interlocked.Increment(ref _checkpointWriteEpoch);
        try
        {
            var saveRes = _checkpointStore.TrySave(snapshot, () => Volatile.Read(ref _checkpointWriteEpoch) == writeEpoch);
            if (!saveRes.Succeeded && !string.IsNullOrWhiteSpace(saveRes.FailureReason))
                System.Diagnostics.Debug.WriteLine($"Bilibili checkpoint save failed: {saveRes.FailureReason}");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        return snapshot;
    }

    private void PersistCheckpointNowIfIdle()
    {
        if (_isClosed || _isScanning || _isExecuting) return;
        if (_coordinator.Items.Count == 0 && _coordinator.PendingVideoQueue.Count == 0) return;
        PersistCheckpointSync(_scanCompletedCleanly);
    }

    private void UpdateCheckpointAfterExecution()
    {
        var summary = _coordinator.BuildSummary(isDryRunOverride: false);
        bool allHandled = _scanCompletedCleanly
            && summary.UniqueWorkshopIdsToSubscribe == 0
            && summary.SelectedToCleanupVideoCount == 0
            && !_coordinator.Items.Any(i => i.Bucket == BilibiliHarvestBucket.HighConfidence && !i.SubscribedInSession && !i.CleanedInSession);
        if (allHandled)
        {
            Interlocked.Increment(ref _checkpointWriteEpoch);
            _checkpointStore.Delete();
            _activeRestoredCheckpoint = null;
            if (!_isClosed) HideRestoreBanner();
        }
        else
        {
            PersistCheckpointSync(_scanCompletedCleanly);
        }
    }
}
