using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private void ConfigureCoverTimer()
    {
        WallpaperList.ContainerContentChanging += PrepareCard;
        _coverTimer.Tick += (_, _) => RotateVisibleCovers();
        App.Current.MainWindow.AppWindow.Changed += WindowVisibilityChanged;
        Loaded += (_, _) => UpdateCoverTimer();
        Unloaded += (_, _) => _coverTimer.Stop();
    }

    private static void PrepareCard(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        var tile = args.ItemContainer;
        if (tile is null) return;
        tile.PointerEntered -= EnterTile;
        tile.PointerExited -= ExitTile;
        if (args.InRecycleQueue || args.Item is not WallpaperGalleryEntry entry)
        {
            if (tile.ContentTemplateRoot is WallpaperItem recycled) recycled.CancelPendingPreview();
            ToolTipService.SetToolTip(tile, null);
            return;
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
    }

    private static void EnterTile(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is GridViewItem { ContentTemplateRoot: WallpaperItem card }) card.SetHovered(true);
    }

    private static void ExitTile(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is GridViewItem { ContentTemplateRoot: WallpaperItem card }) card.SetHovered(false);
    }

    private void WindowVisibilityChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidVisibilityChange || args.DidPresenterChange || args.DidSizeChange)
            UpdateCoverTimer();
    }

    private bool CanRunCovers()
    {
        var window = App.Current.MainWindow.AppWindow;
        return IsLoaded && !_previewsPaused && !ViewModel.IsLoading && !_isBatchMode &&
            !_showingPendingReviews && IsShowingClassificationFolders &&
            WallpaperSetsToggle.IsChecked != true && window.IsVisible &&
            window.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized } &&
            ThemeService.Active.Current.CanRotate && ThemeService.Active.Animations;
    }

    private void UpdateCoverTimer()
    {
        if (!CanRunCovers())
        {
            _coverTimer.Stop();
            return;
        }
        // Stagger in up to four batches. A wall of simultaneous transitions obscures recognition.
        var interval = TimeSpan.FromSeconds(ThemeService.Active.Current.IntervalSeconds / 4d);
        if (_coverTimer.Interval != interval) _coverTimer.Interval = interval;
        if (!_coverTimer.IsEnabled) _coverTimer.Start();
    }

    private void RotateVisibleCovers()
    {
        if (!CanRunCovers()) { _coverTimer.Stop(); return; }
        if (_isGridPointerPressed || _isDraggingGallery || _inertiaTimer is not null ||
            XamlRoot is null || VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot).Any(p => p.Child is not ToolTip) ||
            WallpaperList.ItemsPanelRoot is not ItemsWrapGrid grid || grid.FirstVisibleIndex < 0) return;

        _coverIndex = (_coverIndex + 1) % 4;
        for (int index = grid.FirstVisibleIndex; index <= grid.LastVisibleIndex && index < WallpaperList.Items.Count; index++)
        {
            if (index % 4 == _coverIndex && WallpaperList.ContainerFromIndex(index) is GridViewItem { ContentTemplateRoot: WallpaperItem item })
                item.AdvanceCover();
        }
    }
}
