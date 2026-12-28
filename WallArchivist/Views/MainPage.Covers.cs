using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private readonly List<(int GridIndex, WallpaperItem Card, WallpaperGalleryEntry Entry)> _rotatingCoverTargets = [];
    private readonly List<int> _rotatingGridIndices = [];
    private readonly List<int> _distinctWaveDelays = [];
    private readonly Dictionary<int, (int Total, int Seen)> _waveBuckets = [];
    private readonly List<(Microsoft.UI.Dispatching.DispatcherQueueTimer Timer, Windows.Foundation.TypedEventHandler<Microsoft.UI.Dispatching.DispatcherQueueTimer, object> Handler)> _coverStaggerTimers = [];
    private readonly List<(FacetKey Key, int CoverCount, string? PreviewPath)> _lastCoverEntries = [];
    private int _lastScheduledCoverColumns;
    private (bool CanRun, int IntervalSeconds, CoverRotationPattern Pattern, int TransitionMs) _lastCoverPolicy;
    private (double Width, double LeftPad, double RightPad, CardDensity Density, CardAspectRatio Aspect, CardInfoLayout Layout, int TitleLines, bool HasFolders, bool LowMemory, double Scale, int Columns) _cachedGridColumns;
    private bool _coversThemeSubscribed;
    private bool _coverCycleNeedsFullWait;

    private void ConfigureCoverTimer()
    {
        WallpaperList.ContainerContentChanging += PrepareCard;
        _coverTimer.Tick += (_, _) => RotateVisibleCovers();
        App.Current.MainWindow.AppWindow.Changed += WindowVisibilityChanged;
        Loaded += (_, _) =>
        {
            if (!_coversThemeSubscribed)
            {
                ThemeService.Active.ThemeChanged += Covers_ThemeChanged;
                _coversThemeSubscribed = true;
            }
            _lastCoverPolicy = ReadCoverPolicy();
            UpdateCoverTimer();
        };
        Unloaded += (_, _) =>
        {
            if (_coversThemeSubscribed)
            {
                ThemeService.Active.ThemeChanged -= Covers_ThemeChanged;
                _coversThemeSubscribed = false;
            }
            StopCoverTimers();
        };
    }

    private static (bool CanRun, int IntervalSeconds, CoverRotationPattern Pattern, int TransitionMs) ReadCoverPolicy()
    {
        var prefs = ThemeService.Active.Current;
        return (prefs.CanRotate && ThemeService.Active.Animations,
            prefs.IntervalSeconds,
            prefs.CoverRotationPattern,
            prefs.CoverTransitionMs);
    }

    private void Covers_ThemeChanged(object? sender, EventArgs e)
    {
        if (!CanTouchUi || !IsLoaded) return;
        var nextPolicy = ReadCoverPolicy();
        if (nextPolicy == _lastCoverPolicy) return;
        bool scheduleChanged = nextPolicy.CanRun != _lastCoverPolicy.CanRun
            || nextPolicy.IntervalSeconds != _lastCoverPolicy.IntervalSeconds
            || nextPolicy.Pattern != _lastCoverPolicy.Pattern;
        _lastCoverPolicy = nextPolicy;
        if (!scheduleChanged) return;
        _coverIndex = 0;
        _coverCycleNeedsFullWait = false;
        StopCoverTimers();
        UpdateCoverTimer();
    }

    private int GetCachedGridColumns(AppearanceSettings prefs)
    {
        double width = WallpaperList.ActualWidth;
        if (width <= 0) return 1;
        double leftPad = WallpaperList.Padding.Left;
        double rightPad = WallpaperList.Padding.Right;
        double scale = XamlRoot?.RasterizationScale ?? 1.0;
        var cached = _cachedGridColumns;
        if (cached.Columns > 0
            && cached.Width == width
            && cached.LeftPad == leftPad
            && cached.RightPad == rightPad
            && cached.Density == prefs.CardDensity
            && cached.Aspect == prefs.CardAspectRatio
            && cached.Layout == prefs.CardInfoLayout
            && cached.TitleLines == prefs.CardTitleLines
            && cached.HasFolders == _galleryHasFolders
            && cached.LowMemory == prefs.LowMemory
            && cached.Scale == scale)
        {
            return cached.Columns;
        }

        int columns = CardLayoutSpec.ComputeGridMetrics(
            width,
            leftPad,
            rightPad,
            GalleryScrollbarWidth,
            prefs,
            scale,
            hasFolders: _galleryHasFolders).Columns;
        columns = Math.Max(1, columns);
        _cachedGridColumns = (width, leftPad, rightPad, prefs.CardDensity, prefs.CardAspectRatio,
            prefs.CardInfoLayout, prefs.CardTitleLines, _galleryHasFolders, prefs.LowMemory, scale, columns);
        return columns;
    }

    private bool IsGridIndexVisible(int gridIndex) =>
        WallpaperList.ItemsPanelRoot is ItemsWrapGrid grid
        && grid.FirstVisibleIndex >= 0
        && gridIndex >= grid.FirstVisibleIndex
        && gridIndex <= grid.LastVisibleIndex;

    private void ClearCoverStaggerTimers()
    {
        for (int i = _coverStaggerTimers.Count - 1; i >= 0; i--)
        {
            var (timer, handler) = _coverStaggerTimers[i];
            timer.Tick -= handler;
            timer.Stop();
        }
        _coverStaggerTimers.Clear();
    }

    private void StopCoverTimers()
    {
        _coverTimer.Stop();
        _coverCycleNeedsFullWait = false;
        _lastScheduledCoverColumns = 0;
        _lastCoverEntries.Clear();
        ClearCoverStaggerTimers();
    }

    private void NotifyCoverEntriesChanged(IReadOnlyList<WallpaperGalleryEntry> entries)
    {
        int folderCount = 0;
        bool changed = false;
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].Folder is not { } folder) continue;
            int coverCount = entries[i].Covers?.Count ?? 0;
            string? preview = entries[i].Wallpaper?.PreviewPath;
            if (!changed && folderCount < _lastCoverEntries.Count)
            {
                var prev = _lastCoverEntries[folderCount];
                if (prev.Key != folder.Key
                    || prev.CoverCount != coverCount
                    || !string.Equals(prev.PreviewPath, preview, StringComparison.OrdinalIgnoreCase))
                {
                    changed = true;
                }
            }
            else if (folderCount >= _lastCoverEntries.Count)
            {
                changed = true;
            }
            folderCount++;
        }
        if (folderCount != _lastCoverEntries.Count)
            changed = true;
        if (!changed) return;

        _lastCoverEntries.Clear();
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].Folder is not { } folder) continue;
            _lastCoverEntries.Add((folder.Key, entries[i].Covers?.Count ?? 0, entries[i].Wallpaper?.PreviewPath));
        }
        _coverCycleNeedsFullWait = false;
        ClearCoverStaggerTimers();
    }

    private void PrepareCard(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        var tile = args.ItemContainer;
        if (tile is null) return;
        tile.PointerEntered -= EnterTile;
        tile.PointerExited -= ExitTile;
        tile.GotFocus -= FocusTile;
        tile.LostFocus -= UnfocusTile;
        if (args.InRecycleQueue || args.Item is not WallpaperGalleryEntry entry)
        {
            if (tile.ContentTemplateRoot is WallpaperItem recycled)
            {
                recycled.SetSelected(false);
                recycled.SetLocateHighlighted(false);
                recycled.SetOrganizerDisplay(null);
                recycled.ClearDisplayedImages();
            }
            ToolTipService.SetToolTip(tile, null);
            return;
        }

        if (tile.ContentTemplateRoot is WallpaperItem boundCard)
        {
            boundCard.SetGalleryHasFolders(_galleryHasFolders);
            boundCard.SetSelected(tile.IsSelected);
            boundCard.SetLocateHighlighted(IsLocateHighlighted(entry));
            boundCard.SetOrganizerDisplay(BuildOrganizerCardDisplay(entry, isBrushHovered: false));
        }

        string tip = entry.Name;
        if (entry.Folder is { } folder) tip += "\n" + folder.CountLabel;
        else if (entry.Wallpaper is { } wallpaper && !string.IsNullOrWhiteSpace(wallpaper.Title) &&
                 !tip.Equals(wallpaper.Title, StringComparison.Ordinal))
            tip += "\n" + UiText.Get("原名") + " · " + wallpaper.Title;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(tile, tip);
        if (ToolTipService.GetToolTip(tile) is ToolTip { Content: TextBlock existingText })
            existingText.Text = tip;
        else
            ToolTipService.SetToolTip(tile, new ToolTip
            {
                MaxWidth = 462,
                Content = new TextBlock { Text = tip, TextWrapping = TextWrapping.Wrap, MaxWidth = 432 }
            });
        tile.PointerEntered += EnterTile;
        tile.PointerExited += ExitTile;
        tile.GotFocus += FocusTile;
        tile.LostFocus += UnfocusTile;
        if (tile.ContentTemplateRoot is WallpaperItem card && ReferenceEquals(card.Entry, entry) && !card.HasDisplayedCover)
            card.RefreshPreview();
    }

    private void EnterTile(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is GridViewItem { Content: WallpaperGalleryEntry entry, ContentTemplateRoot: WallpaperItem card })
        {
            TrackHoveredGalleryEntry(entry, entered: true);
            card.SetHovered(true);
            if (_tagOrganizer.IsActive)
                card.SetOrganizerDisplay(BuildOrganizerCardDisplay(entry, isBrushHovered: IsOrganizerBrushHoverEligible(entry)));
        }
    }

    private void ExitTile(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is GridViewItem { Content: WallpaperGalleryEntry entry, ContentTemplateRoot: WallpaperItem card })
        {
            TrackHoveredGalleryEntry(entry, entered: false);
            card.SetHovered(false);
            if (_tagOrganizer.IsActive)
                card.SetOrganizerDisplay(BuildOrganizerCardDisplay(entry, isBrushHovered: false));
        }
    }

    private static void FocusTile(object sender, RoutedEventArgs e)
    {
        if (sender is GridViewItem { ContentTemplateRoot: WallpaperItem card }) card.SetFocused(true);
    }

    private static void UnfocusTile(object sender, RoutedEventArgs e)
    {
        if (sender is GridViewItem { ContentTemplateRoot: WallpaperItem card }) card.SetFocused(false);
    }

    private void WindowVisibilityChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidVisibilityChange || args.DidPresenterChange || args.DidSizeChange)
            UpdateCoverTimer();
    }

    private bool CanRunCovers()
    {
        if (!CanTouchUi || !IsLoaded || _previewsPaused || ViewModel.IsLoading || _isBatchMode || _tagOrganizer.IsActive ||
            _showingPendingReviews || !IsShowingClassificationFolders ||
            WallpaperSetsToggle.IsChecked == true ||
            !ThemeService.Active.Current.CanRotate || !ThemeService.Active.Animations)
            return false;
        try
        {
            var window = App.Current.MainWindow?.AppWindow;
            return window is not null && window.IsVisible &&
                window.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized };
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ObjectDisposedException)
        {
            return false;
        }
    }

    private void UpdateCoverTimer()
    {
        if (!CanRunCovers())
        {
            StopCoverTimers();
            return;
        }
        var prefs = ThemeService.Active.Current;
        _lastCoverPolicy = ReadCoverPolicy();
        if (prefs.CoverRotationPattern != CoverRotationPattern.Random)
        {
            int columns = GetCachedGridColumns(prefs);
            if (_lastScheduledCoverColumns > 0 && _lastScheduledCoverColumns != columns)
            {
                ClearCoverStaggerTimers();
                _coverCycleNeedsFullWait = false;
            }
            _lastScheduledCoverColumns = columns;
        }
        else
        {
            _lastScheduledCoverColumns = 0;
        }
        int totalMs = Math.Clamp(prefs.IntervalSeconds, 5, 120) * 1000;
        int desiredMs = prefs.CoverRotationPattern == CoverRotationPattern.Random
            ? CoverRotationScheduler.ComputeTickPlan(prefs.IntervalSeconds, visibleRotatingCount: 0).IntervalMs
            : _coverCycleNeedsFullWait
                ? totalMs
                : Math.Clamp(totalMs / 4, CoverRotationScheduler.DefaultMinIntervalMs, 2000);
        var interval = TimeSpan.FromMilliseconds(desiredMs);
        if (_coverTimer.Interval != interval)
        {
            _coverTimer.Stop();
            _coverTimer.Interval = interval;
        }
        if (!_coverTimer.IsEnabled) _coverTimer.Start();
    }

    private void ScheduleStaggeredCoverAdvance(int gridIndex, WallpaperItem card, WallpaperGalleryEntry entry, int delayMs)
    {
        if (delayMs <= 0)
        {
            card.AdvanceCover();
            return;
        }
        var timer = DispatcherQueue.CreateTimer();
        timer.IsRepeating = false;
        timer.Interval = TimeSpan.FromMilliseconds(delayMs);
        Windows.Foundation.TypedEventHandler<Microsoft.UI.Dispatching.DispatcherQueueTimer, object>? onTick = null;
        onTick = (sender, _) =>
        {
            sender.Tick -= onTick;
            sender.Stop();
            for (int k = _coverStaggerTimers.Count - 1; k >= 0; k--)
            {
                if (ReferenceEquals(_coverStaggerTimers[k].Timer, sender))
                    _coverStaggerTimers.RemoveAt(k);
            }
            if (CanRunCovers() && card.IsLoaded && ReferenceEquals(card.Entry, entry) && IsGridIndexVisible(gridIndex))
                card.AdvanceCover();
        };
        _coverStaggerTimers.Add((timer, onTick));
        timer.Tick += onTick;
        timer.Start();
    }

    private void RotateVisibleCovers()
    {
        if (!CanRunCovers()) { StopCoverTimers(); return; }
        var prefs = ThemeService.Active.Current;
        int totalMs = Math.Clamp(prefs.IntervalSeconds, 5, 120) * 1000;
        if (_isGridPointerPressed || _isDraggingGallery || _inertiaTimer is not null ||
            XamlRoot is null || VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot).Any(p => p.Child is not ToolTip) ||
            WallpaperList.ItemsPanelRoot is not ItemsWrapGrid grid || grid.FirstVisibleIndex < 0)
        {
            ClearCoverStaggerTimers();
            if (prefs.CoverRotationPattern != CoverRotationPattern.Random && _coverCycleNeedsFullWait)
            {
                _coverCycleNeedsFullWait = false;
                _coverTimer.Interval = TimeSpan.FromMilliseconds(Math.Min(1000, Math.Max(CoverRotationScheduler.DefaultMinIntervalMs, totalMs / 4)));
            }
            return;
        }

        _rotatingCoverTargets.Clear();
        _rotatingGridIndices.Clear();
        for (int index = grid.FirstVisibleIndex; index <= grid.LastVisibleIndex && index < WallpaperList.Items.Count; index++)
        {
            if (WallpaperList.ContainerFromIndex(index) is GridViewItem { ContentTemplateRoot: WallpaperItem item }
                && item.Entry is { Covers: { Count: > 1 } } entry)
            {
                _rotatingCoverTargets.Add((index, item, entry));
                _rotatingGridIndices.Add(index);
            }
        }

        int count = _rotatingCoverTargets.Count;
        if (prefs.CoverRotationPattern == CoverRotationPattern.Random)
        {
            var plan = CoverRotationScheduler.ComputeTickPlan(prefs.IntervalSeconds, count);
            var desiredInterval = TimeSpan.FromMilliseconds(plan.IntervalMs);
            if (_coverTimer.Interval != desiredInterval) _coverTimer.Interval = desiredInterval;
            if (count == 0)
            {
                ClearCoverStaggerTimers();
                _rotatingCoverTargets.Clear();
                _rotatingGridIndices.Clear();
                return;
            }

            int slot = CoverRotationScheduler.PermuteSlot(_coverIndex, plan.BatchCount);
            _coverIndex = (_coverIndex + 1) % plan.BatchCount;

            try
            {
                int fired = 0;
                for (int i = 0; i < count; i++)
                {
                    if (i % plan.BatchCount != slot) continue;
                    var (gridIndex, card, entry) = _rotatingCoverTargets[i];
                    int delayMs = CoverRotationScheduler.ComputeMicroStaggerMs(fired, plan.CardsPerTick);
                    fired++;
                    ScheduleStaggeredCoverAdvance(gridIndex, card, entry, delayMs);
                }
            }
            finally
            {
                _rotatingCoverTargets.Clear();
                _rotatingGridIndices.Clear();
            }
            return;
        }

        if (count == 0)
        {
            ClearCoverStaggerTimers();
            _coverCycleNeedsFullWait = false;
            var idleInterval = TimeSpan.FromMilliseconds(CoverRotationScheduler.ComputeTickPlan(prefs.IntervalSeconds, 0).IntervalMs);
            if (_coverTimer.Interval != idleInterval) _coverTimer.Interval = idleInterval;
            _rotatingCoverTargets.Clear();
            _rotatingGridIndices.Clear();
            return;
        }

        try
        {
            ClearCoverStaggerTimers();
            int columns = GetCachedGridColumns(prefs);
            var delays = CoverRotationScheduler.ComputeCycleDelays(
                _rotatingGridIndices, columns, prefs.CoverRotationPattern, prefs.IntervalSeconds);

            _waveBuckets.Clear();
            _distinctWaveDelays.Clear();
            for (int i = 0; i < delays.Length; i++)
            {
                int waveOrder = delays[i].WaveOrder;
                _waveBuckets[waveOrder] = _waveBuckets.TryGetValue(waveOrder, out var bucket)
                    ? (bucket.Total + 1, 0)
                    : (1, 0);
                int delay = delays[i].DelayMs;
                if (!_distinctWaveDelays.Contains(delay))
                    _distinctWaveDelays.Add(delay);
            }
            _distinctWaveDelays.Sort();
            int minWaveGapMs = int.MaxValue;
            for (int i = 1; i < _distinctWaveDelays.Count; i++)
            {
                int gap = _distinctWaveDelays[i] - _distinctWaveDelays[i - 1];
                if (gap > 0 && gap < minWaveGapMs) minWaveGapMs = gap;
            }

            // Spread cards sharing the same wave smoothly without overlapping the next wave.
            int intraWaveSpreadMs = minWaveGapMs == int.MaxValue
                ? 180
                : Math.Min(180, Math.Max(0, minWaveGapMs / 3));

            var cycleInterval = TimeSpan.FromMilliseconds(totalMs);
            if (_coverTimer.Interval != cycleInterval)
            {
                _coverTimer.Stop();
                _coverTimer.Interval = cycleInterval;
                _coverTimer.Start();
            }
            _coverCycleNeedsFullWait = true;

            for (int i = 0; i < count; i++)
            {
                var (gridIndex, card, entry) = _rotatingCoverTargets[i];
                var planDelay = delays[i];
                var bucket = _waveBuckets[planDelay.WaveOrder];
                int microMs = CoverRotationScheduler.ComputeMicroStaggerMs(bucket.Seen, bucket.Total, intraWaveSpreadMs);
                _waveBuckets[planDelay.WaveOrder] = (bucket.Total, bucket.Seen + 1);
                int finalDelayMs = Math.Min(totalMs - 50, planDelay.DelayMs + microMs);
                ScheduleStaggeredCoverAdvance(gridIndex, card, entry, finalDelayMs);
            }
        }
        finally
        {
            _distinctWaveDelays.Clear();
            _waveBuckets.Clear();
            _rotatingCoverTargets.Clear();
            _rotatingGridIndices.Clear();
        }
    }
}
