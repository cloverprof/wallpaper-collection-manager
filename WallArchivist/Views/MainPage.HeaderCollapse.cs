using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Hosting;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private readonly HeaderCollapseController _headerCollapse = new();
    private ScrollViewer? _attachedWallpaperScrollViewer;
    private DispatcherTimer? _headerCollapseLockoutTimer;
    private double _lastExpandedCategoryBarHeight = 48;
    private double _lastExpandedContextChromeHeight = 48;
    private double _lastExpandedFilterChromeHeight = 32;
    private double _lastObservedScrollOffset;
    private double _lastObservedScrollableHeight;
    private bool _headerCollapseWired;
    private bool _ageRatingFlyoutOpen;

    private void InitializeHeaderCollapse()
    {
        if (_headerCollapseWired) return;
        _headerCollapseWired = true;
        MastheadLeadingActions.SizeChanged += MastheadLeadingActions_SizeChanged;
        SearchBox.GotFocus += HeaderSearchInput_FocusChanged;
        SearchBox.LostFocus += HeaderSearchInput_FocusChanged;
        ClassificationFolderSearch.GotFocus += HeaderSearchInput_FocusChanged;
        ClassificationFolderSearch.LostFocus += HeaderSearchInput_FocusChanged;
        AgeRatingFlyout.Opened += AgeRatingFlyout_Opened;
        AgeRatingFlyout.Closed += AgeRatingFlyout_Closed;
        ClassificationKind.DropDownOpened += ClassificationKind_DropDownChanged;
        ClassificationKind.DropDownClosed += ClassificationKind_DropDownChanged;
    }

    private void ReleaseHeaderCollapse()
    {
        if (_headerCollapseLockoutTimer is not null)
        {
            _headerCollapseLockoutTimer.Stop();
            _headerCollapseLockoutTimer.Tick -= HeaderCollapseLockoutTimer_Tick;
            _headerCollapseLockoutTimer = null;
        }
        AttachWallpaperScrollViewer(null);
        if (_wallpaperSetsView is not null)
        {
            _wallpaperSetsView.ScrollOffsetChanged -= WallpaperSetsView_ScrollOffsetChanged;
            _wallpaperSetsView.ScrollResetRequested -= WallpaperSetsView_ScrollResetRequested;
        }
        if (!_headerCollapseWired) return;
        _headerCollapseWired = false;
        MastheadLeadingActions.SizeChanged -= MastheadLeadingActions_SizeChanged;
        SearchBox.GotFocus -= HeaderSearchInput_FocusChanged;
        SearchBox.LostFocus -= HeaderSearchInput_FocusChanged;
        ClassificationFolderSearch.GotFocus -= HeaderSearchInput_FocusChanged;
        ClassificationFolderSearch.LostFocus -= HeaderSearchInput_FocusChanged;
        AgeRatingFlyout.Opened -= AgeRatingFlyout_Opened;
        AgeRatingFlyout.Closed -= AgeRatingFlyout_Closed;
        ClassificationKind.DropDownOpened -= ClassificationKind_DropDownChanged;
        ClassificationKind.DropDownClosed -= ClassificationKind_DropDownChanged;
    }

    private void AttachWallpaperScrollViewer(ScrollViewer? scrollViewer)
    {
        if (ReferenceEquals(_attachedWallpaperScrollViewer, scrollViewer)) return;
        if (_attachedWallpaperScrollViewer is not null)
            _attachedWallpaperScrollViewer.ViewChanged -= WallpaperScrollViewer_ViewChanged;
        _attachedWallpaperScrollViewer = scrollViewer;
        if (_attachedWallpaperScrollViewer is not null)
            _attachedWallpaperScrollViewer.ViewChanged += WallpaperScrollViewer_ViewChanged;
    }

    private void MastheadLeadingActions_SizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateCaptionLayout();

    private void AgeRatingFlyout_Opened(object? sender, object e) => _ageRatingFlyoutOpen = true;

    private void AgeRatingFlyout_Closed(object? sender, object e)
    {
        _ageRatingFlyoutOpen = false;
        ReconcileCollapsedChromeAfterInteraction();
    }

    private void ClassificationKind_DropDownChanged(object? sender, object e) =>
        ReconcileCollapsedChromeAfterInteraction();

    private void HeaderSearchInput_FocusChanged(object sender, RoutedEventArgs e)
    {
        if (!_headerCollapse.IsCollapsed) return;
        // Defer one tick so focus moving to an adjacent button or flyout inside the same bar completes first.
        DispatcherQueue.TryEnqueue(ReconcileCollapsedChromeAfterInteraction);
    }

    private bool IsFocusInside(DependencyObject container)
    {
        if (XamlRoot is not { } root) return false;
        if (Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root) is not DependencyObject focused)
            return false;
        for (DependencyObject? current = focused; current is not null; current = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(current))
            if (ReferenceEquals(current, container)) return true;
        return false;
    }

    private bool IsSearchBoxFocused() =>
        SearchBox is not null && SearchBox.FocusState != FocusState.Unfocused;

    private bool IsFolderSearchFocused() =>
        ClassificationFolderSearch is not null && ClassificationFolderSearch.FocusState != FocusState.Unfocused;

    private bool KeepCategoryBarVisibleWhileCollapsed() =>
        IsSearchBoxFocused() || IsFocusInside(CategoryBar) || _isListening || _ageRatingFlyoutOpen;

    private bool KeepContextChromeVisibleWhileCollapsed() =>
        IsFolderSearchFocused() || IsFocusInside(LibraryContextChrome) || ClassificationKind.IsDropDownOpen;

    private bool HasBlockingHeaderInteraction() =>
        _isListening || _ageRatingFlyoutOpen || ClassificationKind.IsDropDownOpen
        || _editingAppearance || _editingSceneryShortcut;

    private void ReconcileCollapsedChromeAfterInteraction()
    {
        if (!_headerCollapse.IsCollapsed || ViewModel is null) return;
        bool wantCategoryHidden = WallpaperSetsToggle.IsChecked == true || !KeepCategoryBarVisibleWhileCollapsed();
        bool wantContextHidden = !KeepContextChromeVisibleWhileCollapsed();
        bool categoryWillHide = CategoryBar.Visibility == Visibility.Visible && wantCategoryHidden;
        bool contextWillHide = LibraryContextChrome.Visibility == Visibility.Visible && wantContextHidden;
        if (!categoryWillHide && !contextWillHide) return;

        // Avoid folding a previously held-open search bar if doing so would eliminate remaining scroll overflow.
        double extraDelta = (categoryWillHide ? _lastExpandedCategoryBarHeight : 0)
            + (contextWillHide ? _lastExpandedContextChromeHeight : 0);
        if (_attachedWallpaperScrollViewer is { } sv
            && sv.ScrollableHeight < extraDelta + HeaderCollapseController.DefaultExpandThreshold + 32)
        {
            ResetHeaderCollapse(refreshLayout: true);
            return;
        }
        UpdateToolbarLayout();
    }

    private void CacheExpandedHeaderHeights()
    {
        if (_headerCollapse.IsCollapsed) return;
        if (CategoryBar.Visibility == Visibility.Visible && CategoryBar.ActualHeight > 0)
            _lastExpandedCategoryBarHeight = CategoryBar.ActualHeight;
        if (LibraryContextChrome.Visibility == Visibility.Visible && LibraryContextChrome.ActualHeight > 0)
            _lastExpandedContextChromeHeight = LibraryContextChrome.ActualHeight;
        if (LibraryFilterChrome.Visibility == Visibility.Visible && ActiveFilterStrip.Visibility == Visibility.Visible && LibraryFilterChrome.ActualHeight > 0)
            _lastExpandedFilterChromeHeight = LibraryFilterChrome.ActualHeight;
    }

    private double EstimateCollapsibleHeaderDelta()
    {
        double width = Workspace.ActualWidth;
        bool dock = App.Current.IsDockMode;
        bool small = dock || width is > 0 and < 530;
        var themes = ThemeService.Active;
        var prefs = themes.Current;
        bool scene = themes.ShowScene;
        double expandedMasthead = ComputeExpandedMastheadHeight(width, small, scene, prefs);
        double collapsedMasthead = ComputeCollapsedMastheadHeight(small);
        double delta = Math.Max(0, expandedMasthead - collapsedMasthead);

        bool sets = WallpaperSetsToggle.IsChecked == true;
        if (sets) return delta;

        if (!KeepCategoryBarVisibleWhileCollapsed())
            delta += CategoryBar.Visibility == Visibility.Visible && CategoryBar.ActualHeight > 0
                ? CategoryBar.ActualHeight : _lastExpandedCategoryBarHeight;

        bool hasContextPanel = ClassificationPanel.Visibility == Visibility.Visible
            || PendingReviewPanel.Visibility == Visibility.Visible
            || SceneryModePanel.Visibility == Visibility.Visible;
        if (hasContextPanel && !KeepContextChromeVisibleWhileCollapsed())
            delta += LibraryContextChrome.Visibility == Visibility.Visible && LibraryContextChrome.ActualHeight > 0
                ? LibraryContextChrome.ActualHeight : _lastExpandedContextChromeHeight;

        if (ActiveFilterStrip.Visibility == Visibility.Visible)
            delta += LibraryFilterChrome.Visibility == Visibility.Visible && LibraryFilterChrome.ActualHeight > 0
                ? LibraryFilterChrome.ActualHeight : _lastExpandedFilterChromeHeight;

        return delta;
    }

    private static double ComputeExpandedMastheadHeight(double width, bool small, bool scene, AppearanceSettings prefs) =>
        !scene || prefs.CompactHeader ? (small ? 62 : 78)
        : small ? 94 : Math.Clamp(width * (prefs.Theme.Atlas == "Seasons" ? .138 : .16), 112, 196);

    private static double ComputeCollapsedMastheadHeight(bool small) => small ? 42 : 48;

    private void WallpaperScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (sender is not ScrollViewer sv || ViewModel is null || ViewModel.IsLoading) return;
        if (WallpaperSetsHost.Visibility == Visibility.Visible) return;
        HandleActiveScrollChanged(sv.VerticalOffset, sv.ScrollableHeight);
    }

    private void WallpaperSetsView_ScrollOffsetChanged(double verticalOffset, double scrollableHeight)
    {
        if (ViewModel is null || WallpaperSetsHost.Visibility != Visibility.Visible) return;
        HandleActiveScrollChanged(verticalOffset, scrollableHeight);
    }

    private void WallpaperSetsView_ScrollResetRequested()
    {
        if (WallpaperSetsHost.Visibility == Visibility.Visible)
            ResetHeaderCollapse(refreshLayout: true);
    }

    private void HandleActiveScrollChanged(double verticalOffset, double scrollableHeight)
    {
        _lastObservedScrollOffset = verticalOffset;
        _lastObservedScrollableHeight = scrollableHeight;
        long now = Environment.TickCount64;
        var result = _headerCollapse.Evaluate(
            verticalOffset,
            scrollableHeight,
            EstimateCollapsibleHeaderDelta(),
            now,
            HasBlockingHeaderInteraction());

        if (result.Changed)
        {
            StopHeaderCollapseLockoutTimer();
            ApplyHeaderCollapseTransition(result.IsCollapsed);
            return;
        }

        if (result.DeferredByLockout)
            ScheduleHeaderCollapseLockoutRecheck(_headerCollapse.LockoutRemainingMs(now));
    }

    private void ScheduleHeaderCollapseLockoutRecheck(long remainingMs)
    {
        if (_headerCollapseLockoutTimer is null)
        {
            _headerCollapseLockoutTimer = new DispatcherTimer();
            _headerCollapseLockoutTimer.Tick += HeaderCollapseLockoutTimer_Tick;
        }
        _headerCollapseLockoutTimer.Stop();
        _headerCollapseLockoutTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(16, remainingMs + 12));
        _headerCollapseLockoutTimer.Start();
    }

    private void StopHeaderCollapseLockoutTimer()
    {
        if (_headerCollapseLockoutTimer is null) return;
        _headerCollapseLockoutTimer.Stop();
    }

    private void HeaderCollapseLockoutTimer_Tick(object? sender, object e)
    {
        StopHeaderCollapseLockoutTimer();
        if (ViewModel is null || ViewModel.IsLoading) return;
        if (WallpaperSetsHost.Visibility == Visibility.Visible)
        {
            HandleActiveScrollChanged(_lastObservedScrollOffset, _lastObservedScrollableHeight);
        }
        else if (_attachedWallpaperScrollViewer is { } sv)
        {
            HandleActiveScrollChanged(sv.VerticalOffset, sv.ScrollableHeight);
        }
    }

    private void ApplyHeaderCollapseTransition(bool collapsed)
    {
        UpdateToolbarLayout();
        if (!collapsed && ClassificationPanel.Visibility == Visibility.Visible)
        {
            double folderWidth = ClassificationToolbar.ActualWidth > 0 ? ClassificationToolbar.ActualWidth : Workspace.ActualWidth;
            if (folderWidth > 0) UpdateFolderLayout(folderWidth);
        }
        PlayHeaderCollapseMicroMotion(collapsed);
    }

    private void PlayHeaderCollapseMicroMotion(bool collapsed)
    {
        if (!ThemeService.Active.Animations) return;
        AnimateHeaderElement(MastheadTitleGrid, fromOffsetY: collapsed ? 4f : -4f, fromOpacity: 0.72f, durationMs: 150);
        if (!collapsed)
        {
            if (CategoryBar.Visibility == Visibility.Visible)
                AnimateHeaderElement(CategoryBar, fromOffsetY: -6f, fromOpacity: 0.68f, durationMs: 165);
            if (LibraryContextChrome.Visibility == Visibility.Visible)
                AnimateHeaderElement(LibraryContextChrome, fromOffsetY: -6f, fromOpacity: 0.68f, durationMs: 165);
        }
    }

    private static void AnimateHeaderElement(UIElement target, float fromOffsetY, float fromOpacity, int durationMs)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(target, true);
        var visual = ElementCompositionPreview.GetElementVisual(target);
        var compositor = visual.Compositor;
        var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.3f, 1f));
        var duration = TimeSpan.FromMilliseconds(durationMs);

        var opacity = compositor.CreateScalarKeyFrameAnimation();
        opacity.InsertKeyFrame(0f, fromOpacity);
        opacity.InsertKeyFrame(1f, 1f, easing);
        opacity.Duration = duration;
        visual.StartAnimation("Opacity", opacity);

        var translate = compositor.CreateScalarKeyFrameAnimation();
        translate.InsertKeyFrame(0f, fromOffsetY);
        translate.InsertKeyFrame(1f, 0f, easing);
        translate.Duration = duration;
        visual.StartAnimation("Translation.Y", translate);
    }

    private void ExpandHeaderManually()
    {
        StopHeaderCollapseLockoutTimer();
        double currentOffset = WallpaperSetsHost.Visibility == Visibility.Visible
            ? _lastObservedScrollOffset
            : _attachedWallpaperScrollViewer?.VerticalOffset ?? 0;
        if (_headerCollapse.ExpandManually(currentOffset, Environment.TickCount64))
            ApplyHeaderCollapseTransition(collapsed: false);
    }

    private void ResetHeaderCollapse(bool refreshLayout = true)
    {
        StopHeaderCollapseLockoutTimer();
        _lastObservedScrollOffset = 0;
        _lastObservedScrollableHeight = 0;
        if (_headerCollapse.Reset() && refreshLayout)
            UpdateToolbarLayout();
    }

    private void CompactExpandButton_Click(object sender, RoutedEventArgs e) => ExpandHeaderManually();

    private void CompactSearchButton_Click(object sender, RoutedEventArgs e)
    {
        ExpandHeaderManually();
        if (SearchBox.Focus(FocusState.Programmatic))
        {
            SearchBox.SelectAll();
            return;
        }
        DispatcherQueue.TryEnqueue(() =>
        {
            if (SearchBox.Focus(FocusState.Programmatic))
                SearchBox.SelectAll();
        });
    }
}
