using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private readonly List<WallpaperItem> _rotatingCoverCards = [];
    private readonly List<(Microsoft.UI.Dispatching.DispatcherQueueTimer Timer, Windows.Foundation.TypedEventHandler<Microsoft.UI.Dispatching.DispatcherQueueTimer, object> Handler)> _coverStaggerTimers = [];

    private void ConfigureCoverTimer()
    {
        WallpaperList.ContainerContentChanging += PrepareCard;
        _coverTimer.Tick += (_, _) => RotateVisibleCovers();
        App.Current.MainWindow.AppWindow.Changed += WindowVisibilityChanged;
        Loaded += (_, _) => UpdateCoverTimer();
        Unloaded += (_, _) => StopCoverTimers();
    }

    private void StopCoverTimers()
    {
        _coverTimer.Stop();
        for (int i = _coverStaggerTimers.Count - 1; i >= 0; i--)
        {
            var (timer, handler) = _coverStaggerTimers[i];
            timer.Tick -= handler;
            timer.Stop();
        }
        _coverStaggerTimers.Clear();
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
                recycled.ClearDisplayedImages();
            }
            ToolTipService.SetToolTip(tile, null);
            return;
        }

        if (tile.ContentTemplateRoot is WallpaperItem boundCard)
        {
            boundCard.SetGalleryHasFolders(_galleryHasFolders);
            boundCard.SetSelected(tile.IsSelected);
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

    private static void EnterTile(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is GridViewItem { ContentTemplateRoot: WallpaperItem card }) card.SetHovered(true);
    }

    private static void ExitTile(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is GridViewItem { ContentTemplateRoot: WallpaperItem card }) card.SetHovered(false);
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
        if (!CanTouchUi || !IsLoaded || _previewsPaused || ViewModel.IsLoading || _isBatchMode ||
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
        var plan = CoverRotationScheduler.ComputeTickPlan(ThemeService.Active.Current.IntervalSeconds, visibleRotatingCount: 0);
        var interval = TimeSpan.FromMilliseconds(plan.IntervalMs);
        if (_coverTimer.Interval != interval) _coverTimer.Interval = interval;
        if (!_coverTimer.IsEnabled) _coverTimer.Start();
    }

    private void RotateVisibleCovers()
    {
        if (!CanRunCovers()) { _coverTimer.Stop(); return; }
        if (_isGridPointerPressed || _isDraggingGallery || _inertiaTimer is not null ||
            XamlRoot is null || VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot).Any(p => p.Child is not ToolTip) ||
            WallpaperList.ItemsPanelRoot is not ItemsWrapGrid grid || grid.FirstVisibleIndex < 0) return;

        _rotatingCoverCards.Clear();
        for (int index = grid.FirstVisibleIndex; index <= grid.LastVisibleIndex && index < WallpaperList.Items.Count; index++)
        {
            if (WallpaperList.ContainerFromIndex(index) is GridViewItem { ContentTemplateRoot: WallpaperItem item }
                && item.Entry?.Covers is { Count: > 1 })
            {
                _rotatingCoverCards.Add(item);
            }
        }

        int count = _rotatingCoverCards.Count;
        var plan = CoverRotationScheduler.ComputeTickPlan(ThemeService.Active.Current.IntervalSeconds, count);
        var desiredInterval = TimeSpan.FromMilliseconds(plan.IntervalMs);
        if (_coverTimer.Interval != desiredInterval) _coverTimer.Interval = desiredInterval;
        if (count == 0) return;

        int slot = CoverRotationScheduler.PermuteSlot(_coverIndex, plan.BatchCount);
        _coverIndex = (_coverIndex + 1) % plan.BatchCount;

        try
        {
            int fired = 0;
            for (int i = 0; i < count; i++)
            {
                if (i % plan.BatchCount != slot) continue;
                var card = _rotatingCoverCards[i];
                int delayMs = CoverRotationScheduler.ComputeMicroStaggerMs(fired, plan.CardsPerTick);
                fired++;
                if (delayMs <= 0)
                {
                    card.AdvanceCover();
                }
                else
                {
                    var captured = card;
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
                        if (CanRunCovers() && captured.IsLoaded) captured.AdvanceCover();
                    };
                    _coverStaggerTimers.Add((timer, onTick));
                    timer.Tick += onTick;
                    timer.Start();
                }
            }
        }
        finally
        {
            _rotatingCoverCards.Clear();
        }
    }
}
