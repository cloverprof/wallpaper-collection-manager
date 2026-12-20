using Microsoft.UI.Dispatching;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private SessionStateStore? _sessionStateStore;
    private bool _sessionRestored;
    private bool _restoringSession;
    private long _shellPaneCallbackToken;
    private ScrollViewer? _sessionObservedScrollViewer;
    private double? _pendingRestoredScrollOffset;
    private int _pendingScrollRestoreAttempts;
    private bool _pendingScrollRestoreWired;
    private bool _applyingRestoredScroll;
    private long _lastSetsScrollSaveTickMs;

    private void InitializeSessionPersistence()
    {
        _sessionStateStore = App.Current.Services.GetService(typeof(SessionStateStore)) as SessionStateStore;
        if (Shell is not null)
            _shellPaneCallbackToken = Shell.RegisterPropertyChangedCallback(SplitView.IsPaneOpenProperty, OnShellPaneOpenChanged);
    }

    private void ReleaseSessionPersistence()
    {
        CancelPendingSessionScrollRestore();
        AttachSessionScrollViewer(null);
        if (_wallpaperSetsView is not null)
        {
            _wallpaperSetsView.SessionStateChanged -= OnWallpaperSetsSessionChanged;
            _wallpaperSetsView.ScrollOffsetChanged -= OnWallpaperSetsScrollChanged;
        }
        if (_shellPaneCallbackToken != 0 && Shell is not null)
        {
            Shell.UnregisterPropertyChangedCallback(SplitView.IsPaneOpenProperty, _shellPaneCallbackToken);
            _shellPaneCallbackToken = 0;
        }
    }

    private void OnShellPaneOpenChanged(DependencyObject sender, DependencyProperty dp)
    {
        if (!_sessionRestored || _restoringSession || Shell is null) return;
        if (Shell.DisplayMode == SplitViewDisplayMode.Inline)
            ScheduleSessionWorkspaceSave();
    }

    private void OnWallpaperSetsSessionChanged() => ScheduleSessionWorkspaceSave();

    private void OnWallpaperSetsScrollChanged(double verticalOffset, double scrollableHeight)
    {
        long now = Environment.TickCount64;
        if (now - _lastSetsScrollSaveTickMs < 250) return;
        _lastSetsScrollSaveTickMs = now;
        ScheduleSessionWorkspaceSave();
    }

    private void AttachSessionScrollViewer(ScrollViewer? scrollViewer)
    {
        if (ReferenceEquals(_sessionObservedScrollViewer, scrollViewer)) return;
        if (_sessionObservedScrollViewer is not null)
            _sessionObservedScrollViewer.ViewChanged -= SessionScrollViewer_ViewChanged;
        _sessionObservedScrollViewer = scrollViewer;
        if (_sessionObservedScrollViewer is not null)
            _sessionObservedScrollViewer.ViewChanged += SessionScrollViewer_ViewChanged;
    }

    private void SessionScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (sender is not ScrollViewer sv || ViewModel is null || ViewModel.IsLoading) return;
        if (WallpaperSetsHost.Visibility == Visibility.Visible) return;

        if (!_applyingRestoredScroll && _pendingRestoredScrollOffset is { } target)
        {
            // User scrolled manually before the one-shot restore settled — stop trying to override scroll.
            if (Math.Abs(sv.VerticalOffset - target) > 2.0 && sv.VerticalOffset > 0)
                CancelPendingSessionScrollRestore();
        }

        if (_sessionRestored && !_restoringSession && !_applyingRestoredScroll && !e.IsIntermediate)
            ScheduleSessionWorkspaceSave();
    }

    private void RestoreSessionAfterLibraryLoad()
    {
        var saved = _sessionStateStore?.LastLoadedState;
        if (saved is null)
        {
            _folderPath.RestoreGroupings(ViewModel.ClassificationFolderGroupings);
            SetClassificationPanelOpen(true);
            _sessionRestored = true;
            ScheduleSessionWorkspaceSave();
            return;
        }

        _restoringSession = true;
        _applyingSavedGalleryView = true;
        try
        {
            // 1. Sidebar pane state (applicable in Inline mode)
            if (saved.IsPaneOpen is { } paneOpen && Shell.DisplayMode == SplitViewDisplayMode.Inline)
                Shell.IsPaneOpen = paneOpen;

            // 2. Sort rules (preserve Saved View sort overrides without clobbering global default sort)
            if (saved.HasActiveViewSortOverride && saved.SortRules.Length > 0)
                ViewModel.SetActiveViewSortOverride(saved.SortRules);
            else if (saved.SortRules.Length > 0 && !ViewModel.GallerySortRules.SequenceEqual(saved.SortRules))
                ViewModel.SetActiveViewSortOverride(saved.SortRules);

            // 3. All active filter flags & reset retired legacy SelectedCategory
            ViewModel.SelectedCategory = "All";

            ViewModel.AgeRatings = saved.AgeRatings;
            RefreshAgeRatingFilters();

            MissingCharacterToggle.IsChecked = saved.MissingCharacterOnly;
            ViewModel.MissingCharacterOnly = saved.MissingCharacterOnly;

            UnclassifiedOnlyToggle.IsChecked = saved.UnclassifiedOnly;
            ViewModel.UnclassifiedOnly = saved.UnclassifiedOnly;

            ThemeCachedOnlyToggle.IsChecked = saved.ThemeCachedOnly;
            ViewModel.ThemeCachedOnly = saved.ThemeCachedOnly;

            if (saved.WorkshopFavoritesOnly && saved.WorkshopFavoriteIds.Length > 0)
            {
                ViewModel.SetWorkshopFavoriteFilter(saved.WorkshopFavoriteIds.ToHashSet());
                WorkshopFavoritesToggle.IsChecked = true;
            }
            else
            {
                ViewModel.SetWorkshopFavoriteFilter(null);
                WorkshopFavoritesToggle.IsChecked = false;
            }

            _searchDebounceTimer?.Stop();
            SearchBox.Text = saved.SearchText;
            ViewModel.SearchText = saved.SearchText;

            // 4. Classification groupings + validated folder breadcrumbs (graceful parent/root fallback)
            var targetSection = saved.GeneralSceneryOnly
                ? SessionWorkspaceSection.GeneralScenery
                : saved.ActiveSection;

            var groupings = saved.ClassificationGroupings.Count > 0
                ? saved.ClassificationGroupings
                : ViewModel.ClassificationFolderGroupings;
            _folderPath.RestoreGroupings(groupings);

            if (targetSection == SessionWorkspaceSection.AllWallpapers)
            {
                _folderPath.GoTo(0);
                ViewModel.SetClassificationFilters([]);
                _showFolderWallpapers = false;
            }
            else
            {
                var validFolders = ResolveRestorableClassificationFolders(saved.ClassificationFolders);
                _folderPath.RestoreFolders(validFolders);
                ViewModel.SetClassificationFilters(_folderPath.Filters);
                _showFolderWallpapers = saved.ShowAllInFolder && _folderPath.Depth > 0;
            }
            _foldersBeforeScenery = saved.FoldersBeforeScenery;
            _searchBeforeSceneryMode = saved.SearchBeforeSceneryMode;
            _classificationOpenBeforeReview = saved.ClassificationOpen;

            // 5. Active section
            switch (targetSection)
            {
                case SessionWorkspaceSection.GeneralScenery:
                    ViewModel.GeneralSceneryOnly = true;
                    ClassificationToggle.IsChecked = false;
                    ClassificationPanel.Visibility = Visibility.Collapsed;
                    PendingReviewButton.IsChecked = false;
                    PendingReviewPanel.Visibility = Visibility.Collapsed;
                    _showingPendingReviews = false;
                    SceneryModePanel.Visibility = Visibility.Visible;
                    RefreshAgeRatingFilters();
                    UpdateClassificationNavigation();
                    break;

                case SessionWorkspaceSection.PendingReviews:
                    ViewModel.GeneralSceneryOnly = false;
                    SceneryModePanel.Visibility = Visibility.Collapsed;
                    ClassificationToggle.IsChecked = false;
                    ClassificationPanel.Visibility = Visibility.Collapsed;
                    _showingPendingReviews = true;
                    PendingReviewButton.IsChecked = true;
                    PendingReviewPanel.Visibility = Visibility.Visible;
                    UpdateClassificationNavigation();
                    break;

                case SessionWorkspaceSection.WallpaperSets:
                    ViewModel.GeneralSceneryOnly = false;
                    SceneryModePanel.Visibility = Visibility.Collapsed;
                    _showingPendingReviews = false;
                    PendingReviewButton.IsChecked = false;
                    PendingReviewPanel.Visibility = Visibility.Collapsed;
                    ClassificationToggle.IsChecked = saved.ClassificationOpen;
                    ClassificationPanel.Visibility = saved.ClassificationOpen ? Visibility.Visible : Visibility.Collapsed;
                    UpdateClassificationNavigation();
                    ClassificationFolderSearch.Text = saved.ClassificationSearchText;
                    SetWallpaperSetsOpen(true);
                    _wallpaperSetsView?.TryRestoreSessionState(
                        saved.SelectedWallpaperSetId,
                        saved.WallpaperSetSearchText,
                        saved.WallpaperSetSortIndex,
                        saved.ScrollVerticalOffset);
                    break;

                case SessionWorkspaceSection.AllWallpapers:
                    ViewModel.GeneralSceneryOnly = false;
                    SceneryModePanel.Visibility = Visibility.Collapsed;
                    _showingPendingReviews = false;
                    PendingReviewButton.IsChecked = false;
                    PendingReviewPanel.Visibility = Visibility.Collapsed;
                    ClassificationToggle.IsChecked = false;
                    ClassificationPanel.Visibility = Visibility.Collapsed;
                    UpdateClassificationNavigation();
                    break;

                default:
                    ViewModel.GeneralSceneryOnly = false;
                    SceneryModePanel.Visibility = Visibility.Collapsed;
                    _showingPendingReviews = false;
                    PendingReviewButton.IsChecked = false;
                    PendingReviewPanel.Visibility = Visibility.Collapsed;
                    ClassificationToggle.IsChecked = true;
                    ClassificationPanel.Visibility = Visibility.Visible;
                    UpdateClassificationNavigation();
                    ClassificationFolderSearch.Text = saved.ClassificationSearchText;
                    break;
            }

            RecordFolderHistory();
            UpdateToolbarLayout();
            UpdateUI(resetScroll: false);

            // 6. One-shot clamped gallery scroll restore (after layout settles, never fights manual scroll)
            if (targetSection != SessionWorkspaceSection.WallpaperSets && saved.ScrollVerticalOffset > 0)
                BeginOneShotGalleryScrollRestore(saved.ScrollVerticalOffset);
        }
        finally
        {
            _applyingSavedGalleryView = false;
            _restoringSession = false;
            _sessionRestored = true;
        }
    }

    private void BeginOneShotGalleryScrollRestore(double offset)
    {
        _pendingRestoredScrollOffset = offset;
        _pendingScrollRestoreAttempts = 0;
        if (!_pendingScrollRestoreWired)
        {
            _pendingScrollRestoreWired = true;
            WallpaperList.LayoutUpdated += WallpaperList_LayoutUpdatedForSessionScroll;
        }
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, TryApplyPendingGalleryScroll);
    }

    private void WallpaperList_LayoutUpdatedForSessionScroll(object? sender, object e) =>
        TryApplyPendingGalleryScroll();

    private void TryApplyPendingGalleryScroll()
    {
        if (_pendingRestoredScrollOffset is not { } target) return;
        if (ViewModel is null || ViewModel.IsLoading || WallpaperSetsHost.Visibility == Visibility.Visible)
        {
            CancelPendingSessionScrollRestore();
            return;
        }
        if (WallpaperList.Items.Count == 0)
        {
            CancelPendingSessionScrollRestore();
            return;
        }

        _wallpaperScrollViewer ??= FindScrollViewer(WallpaperList);
        AttachSessionScrollViewer(_wallpaperScrollViewer);
        if (_wallpaperScrollViewer is not { } sv) return;

        _pendingScrollRestoreAttempts++;
        if (sv.ScrollableHeight <= 0 && _pendingScrollRestoreAttempts < 5)
            return;

        double clamped = SessionStateStore.ClampScrollOffset(target, sv.ScrollableHeight);
        CancelPendingSessionScrollRestore();
        if (clamped <= 0) return;

        _applyingRestoredScroll = true;
        try { sv.ChangeView(null, clamped, null, disableAnimation: true); }
        finally { _applyingRestoredScroll = false; }
    }

    private void CancelPendingSessionScrollRestore()
    {
        _pendingRestoredScrollOffset = null;
        _pendingScrollRestoreAttempts = 0;
        if (_pendingScrollRestoreWired)
        {
            _pendingScrollRestoreWired = false;
            WallpaperList.LayoutUpdated -= WallpaperList_LayoutUpdatedForSessionScroll;
        }
    }

    private SessionWorkspaceSection ResolveCurrentWorkspaceSection()
    {
        if (WallpaperSetsToggle.IsChecked == true) return SessionWorkspaceSection.WallpaperSets;
        if (ViewModel.GeneralSceneryOnly) return SessionWorkspaceSection.GeneralScenery;
        if (_showingPendingReviews) return SessionWorkspaceSection.PendingReviews;
        return ClassificationPanel.Visibility == Visibility.Visible
            ? SessionWorkspaceSection.Classification
            : SessionWorkspaceSection.AllWallpapers;
    }

    private void ScheduleSessionWorkspaceSave() => CaptureWorkspaceState(immediate: false);

    internal void CaptureSessionStateImmediate() => CaptureWorkspaceState(immediate: true);

    private void CaptureWorkspaceState(bool immediate)
    {
        if (!_sessionRestored || _restoringSession || ViewModel is null || ViewModel.IsLoading || _sessionStateStore is null)
            return;

        var section = ResolveCurrentWorkspaceSection();
        bool classificationOpen = _showingPendingReviews
            ? _classificationOpenBeforeReview
            : ViewModel.GeneralSceneryOnly
                ? _foldersBeforeScenery
                : ClassificationPanel.Visibility == Visibility.Visible;

        var folders = _folderPath.Folders
            .Select(folder => new SavedGalleryFolder(folder.Key, folder.Name))
            .ToArray();
        var groupings = new Dictionary<int, FacetKind>(_folderPath.Groupings);
        var sortRules = ViewModel.GallerySortRules.ToArray();
        bool hasViewSortOverride = ViewModel.HasActiveViewSortOverride;
        bool hasWorkshopFavs = ViewModel.WorkshopFavoriteFilter is not null;
        ulong[] workshopFavIds = ViewModel.WorkshopFavoriteFilter is { } favs
            ? favs.Take(SessionState.MaxWorkshopFavoriteIds).ToArray()
            : [];

        double scrollOffset = section == SessionWorkspaceSection.WallpaperSets
            ? (_wallpaperSetsView?.CurrentScrollOffset ?? 0)
            : (_wallpaperScrollViewer?.VerticalOffset ?? 0);

        bool? paneOpenSnapshot = Shell?.DisplayMode == SplitViewDisplayMode.Inline
            ? Shell.IsPaneOpen
            : null;

        Guid? setFolderId = _wallpaperSetsView?.CurrentFolderId;
        string? setSearch = _wallpaperSetsView?.CurrentSearchText;
        int? setSort = _wallpaperSetsView?.CurrentSortIndex;
        bool hasSetsView = _wallpaperSetsView is not null;

        string searchText = SearchBox?.Text ?? ViewModel.SearchText ?? "";
        string folderSearchText = ClassificationFolderSearch?.Text ?? "";
        string selectedCategory = ViewModel.SelectedCategory ?? "All";

        _sessionStateStore.UpdateWorkspaceState(prev => prev with
        {
            IsPaneOpen = paneOpenSnapshot ?? prev.IsPaneOpen,
            ActiveSection = section,
            GeneralSceneryOnly = ViewModel.GeneralSceneryOnly,
            ClassificationOpen = classificationOpen,
            FoldersBeforeScenery = _foldersBeforeScenery,
            SearchBeforeSceneryMode = _searchBeforeSceneryMode ?? "",
            ClassificationFolders = folders,
            ClassificationGroupings = groupings,
            ShowAllInFolder = _showFolderWallpapers,
            SelectedWallpaperSetId = hasSetsView ? setFolderId : prev.SelectedWallpaperSetId,
            WallpaperSetSearchText = hasSetsView ? (setSearch ?? "") : prev.WallpaperSetSearchText,
            WallpaperSetSortIndex = hasSetsView ? (setSort ?? 0) : prev.WallpaperSetSortIndex,
            ScrollVerticalOffset = scrollOffset,
            SearchText = searchText,
            ClassificationSearchText = folderSearchText,
            AgeRatings = ViewModel.AgeRatings,
            SelectedCategory = selectedCategory,
            MissingCharacterOnly = ViewModel.MissingCharacterOnly,
            UnclassifiedOnly = ViewModel.UnclassifiedOnly,
            ThemeCachedOnly = ViewModel.ThemeCachedOnly,
            WorkshopFavoritesOnly = hasWorkshopFavs,
            WorkshopFavoriteIds = workshopFavIds,
            SortRules = sortRules,
            HasActiveViewSortOverride = hasViewSortOverride
        }, immediate: immediate);
    }
}
