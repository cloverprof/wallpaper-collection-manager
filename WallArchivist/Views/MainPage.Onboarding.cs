using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private InteractiveTourController? _mainTourController;
    private bool _onboardingDialogOpen;
    private bool _firstRunBannerActive;
    private bool _firstRunUserInteracted;
    private bool _firstRunHasVisualIndex;
    private bool _firstRunCompactMode;
    private string _firstRunFullText = "";
    private string _firstRunShortText = "";

    internal void DismissActiveTour()
    {
        if (_mainTourController?.IsActive == true)
            _mainTourController.Skip();
    }

    private void DisposeMainTourOnUnload()
    {
        if (_mainTourController is not null)
        {
            try { _mainTourController.Dispose(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Main tour dispose skipped: {ex.Message}");
            }
            _mainTourController = null;
        }
        _onboardingDialogOpen = false;
    }

    private bool IsFirstRunWelcomeBannerVisible() =>
        _firstRunBannerActive && FirstRunWelcomeBanner is { Visibility: Visibility.Visible };

    private void MarkFirstRunUserInteracted()
    {
        _firstRunUserInteracted = true;
    }

    private async Task TryShowFirstRunWelcomeAsync()
    {
        if (_onboardingDialogOpen || XamlRoot is null || !IsLoaded) return;
        bool claimed = await Task.Run(() => OnboardingState.TryClaimFirstRun(LocalDataPaths.ProfileDirectory));
        if (!claimed || !IsLoaded || XamlRoot is null) return;

        bool interacted = _firstRunUserInteracted
            || _folderPath.Depth > 0
            || !string.IsNullOrEmpty(SearchBox.Text)
            || !string.IsNullOrEmpty(ClassificationFolderSearch.Text)
            || WallpaperSetsToggle.IsChecked == true
            || _showingPendingReviews
            || ViewModel.GeneralSceneryOnly;

        var decision = OnboardingState.DecideFirstRunSurface(
            isFirstRunClaimed: true,
            isLoaded: !ViewModel.IsLoading,
            libraryCount: ViewModel.LibraryCount,
            hasUserInteracted: interacted);

        if (decision != FirstRunWelcomeKind.WelcomeWithLibrary)
            return;

        // Compute community match count once (LocalItemHitCount deduplicates by Workshop ID).
        int total = ViewModel.LibraryCount;
        var community = ViewModel.GetCommunityCatalogStatus();
        int hits = community.LocalItemHitCount;
        _firstRunHasVisualIndex = ViewModel.HasVisualStyleIndex;

        if (hits > 0)
        {
            _firstRunFullText = UiText.Format($"已找到 {total:N0} 张壁纸 · 社区分类匹配 {hits:N0} 项");
            _firstRunShortText = UiText.Format($"{total:N0} 张壁纸 · 匹配 {hits:N0} 项");
        }
        else if (community.Enabled)
        {
            _firstRunFullText = UiText.Format($"已找到 {total:N0} 张壁纸，可按作品或作者浏览。");
            _firstRunShortText = UiText.Format($"已找到 {total:N0} 张壁纸");
        }
        else
        {
            _firstRunFullText = UiText.Format($"已找到 {total:N0} 张壁纸。");
            _firstRunShortText = UiText.Format($"已找到 {total:N0} 张壁纸");
        }

        UpdateFirstRunVisualActionLabel();
        _firstRunBannerActive = true;
        FirstRunWelcomeBanner.Visibility = Visibility.Visible;
        UpdateFirstRunWelcomeLayout(Workspace.ActualWidth);
    }

    private void UpdateFirstRunVisualActionLabel()
    {
        if (FirstRunVisualActionButton is null) return;
        FirstRunVisualActionButton.Content = _firstRunHasVisualIndex
            ? UiText.Get("按视觉色调")
            : UiText.Get("扫描色调与氛围…");
    }

    private void DismissFirstRunWelcomeBanner()
    {
        if (!_firstRunBannerActive && FirstRunWelcomeBanner.Visibility != Visibility.Visible)
            return;
        _firstRunBannerActive = false;
        FirstRunWelcomeBanner.Visibility = Visibility.Collapsed;
        ShowDeferredCommunityUpdateBannerIfReady();
    }

    private void FirstRunWelcomeBanner_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (FirstRunWelcomeBanner.Visibility == Visibility.Visible)
            UpdateFirstRunWelcomeLayout(Workspace.ActualWidth > 0 ? Workspace.ActualWidth : e.NewSize.Width);
    }

    private void UpdateFirstRunWelcomeLayout(double availableWidth)
    {
        if (FirstRunWelcomeBanner is null || FirstRunWelcomeBanner.Visibility != Visibility.Visible)
            return;

        bool dock = App.Current.IsDockMode;
        double narrowBreak = UiText.IsEnglish ? 640 : 560;
        double mediumBreak = UiText.IsEnglish ? 860 : 760;
        bool narrow = availableWidth > 0 && availableWidth < narrowBreak;
        bool medium = !narrow && availableWidth > 0 && availableWidth < mediumBreak;
        _firstRunCompactMode = dock || narrow;

        FirstRunWelcomeText.Text = (dock || narrow || medium) ? _firstRunShortText : _firstRunFullText;
        FirstRunAppearanceButton.Visibility = (dock || narrow || medium) ? Visibility.Collapsed : Visibility.Visible;
        FirstRunVisualActionButton.Visibility = dock ? Visibility.Collapsed : Visibility.Visible;

        if (narrow && !dock)
        {
            Grid.SetRow(FirstRunWelcomeText, 0);
            Grid.SetColumn(FirstRunWelcomeText, 0);
            Grid.SetColumnSpan(FirstRunWelcomeText, 2);

            Grid.SetRow(FirstRunWelcomeActions, 1);
            Grid.SetColumn(FirstRunWelcomeActions, 0);
            Grid.SetColumnSpan(FirstRunWelcomeActions, 3);
            FirstRunWelcomeActions.HorizontalAlignment = HorizontalAlignment.Left;
        }
        else
        {
            Grid.SetRow(FirstRunWelcomeText, 0);
            Grid.SetColumn(FirstRunWelcomeText, 0);
            Grid.SetColumnSpan(FirstRunWelcomeText, 1);

            Grid.SetRow(FirstRunWelcomeActions, 0);
            Grid.SetColumn(FirstRunWelcomeActions, 1);
            Grid.SetColumnSpan(FirstRunWelcomeActions, 1);
            FirstRunWelcomeActions.HorizontalAlignment = HorizontalAlignment.Right;
        }
    }

    private async void FirstRunVisualAction_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_firstRunHasVisualIndex || ViewModel.HasVisualStyleIndex)
            {
                _firstRunHasVisualIndex = true;
                DismissFirstRunWelcomeBanner();
                if (WallpaperSetsToggle.IsChecked == true) SetWallpaperSetsOpen(false);
                SetClassificationPanelOpen(true);
                ApplyClassificationGrouping(FacetKind.ColorTone);
                return;
            }

            await OpenVisualVibeScanDialogAsync();
            if (ViewModel.HasVisualStyleIndex)
            {
                _firstRunHasVisualIndex = true;
                UpdateFirstRunVisualActionLabel();
                if (_firstRunCompactMode)
                    FirstRunVisualActionButton.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"First-run visual action failed: {ex}");
        }
    }

    private async void FirstRunAppearance_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await EditAppearanceAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"First-run appearance failed: {ex}");
        }
    }

    private async void FirstRunGuide_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            DismissFirstRunWelcomeBanner();
            await ShowOnboardingGuideAsync(isFirstRun: false, initialModuleIndex: 0);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"First-run guide failed: {ex}");
        }
    }

    private void FirstRunDismiss_Click(object sender, RoutedEventArgs e) =>
        DismissFirstRunWelcomeBanner();

    private async void OnboardingGuide_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await ShowOnboardingGuideAsync(isFirstRun: false, initialModuleIndex: 0);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Onboarding failed: {ex}");
        }
    }

    internal Task ShowOnboardingGuideAsync(bool isFirstRun, int initialModuleIndex = 0)
    {
        if (_onboardingDialogOpen || _mainTourController?.IsActive == true || XamlRoot is null || !IsLoaded)
            return Task.CompletedTask;

        DismissFirstRunWelcomeBanner();
        DismissRailHintImmediate();

        _onboardingDialogOpen = true;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        bool savedPaneOpen = Shell.IsPaneOpen;
        var savedDisplayMode = Shell.DisplayMode;
        bool touchedPane = false;

        void EnsureSidebarOpen()
        {
            if (!Shell.IsPaneOpen)
            {
                Shell.IsPaneOpen = true;
                touchedPane = true;
            }
        }

        void EnsureWorkspaceClear()
        {
            if (Shell.DisplayMode == SplitViewDisplayMode.Overlay && Shell.IsPaneOpen)
            {
                Shell.IsPaneOpen = false;
                touchedPane = true;
            }
        }

        void EnsureHeaderExpanded()
        {
            if (_headerCollapse.IsCollapsed)
                ExpandHeaderManually();
        }

        InteractiveTourStep[] steps =
        [
            new(
                Id: "folders",
                Title: UiText.Get("分类目录"),
                Body: UiText.Get("按作品、角色、景色或视觉色调自动归类壁纸，点击任意文件夹即可逐层浏览。"),
                ResolveTarget: () => FirstVisibleElement(ClassificationToggle, ClassificationKind, MenuButton),
                PreferredPlacement: TourPlacementSide.Right,
                OnBeforeEnter: EnsureSidebarOpen,
                SpotlightPadding: 6),
            new(
                Id: "search",
                Title: UiText.Get("搜索与语法"),
                Body: UiText.Get("直接搜名称或标签，也可点击右侧“?”按色调、氛围或大小组合筛选。"),
                ResolveTarget: () => FirstVisibleElement(SearchBox, CompactSearchButton),
                PreferredPlacement: TourPlacementSide.Bottom,
                OnBeforeEnter: () =>
                {
                    EnsureWorkspaceClear();
                    EnsureHeaderExpanded();
                },
                SpotlightPadding: TourSpotlightMath.DenseToolbarSpotlightPadding,
                ResolveHighlightTargets: () => [SearchBox, SearchSyntaxButton]),
            new(
                Id: "filters-random-sort",
                Title: UiText.Get("筛选、随机抽选与排序"),
                Body: UiText.Get("在这里切换分级过滤、打开随机抽选卡组，或按时间与体积重排列表。"),
                ResolveTarget: () => FirstVisibleElement(AgeRatingButton, RandomDeckButton, GallerySortButton, ToolbarOverflowButton),
                PreferredPlacement: TourPlacementSide.Bottom,
                OnBeforeEnter: () =>
                {
                    EnsureWorkspaceClear();
                    EnsureHeaderExpanded();
                },
                SpotlightPadding: TourSpotlightMath.DenseToolbarSpotlightPadding,
                ResolveHighlightTargets: () => ToolbarOverflowButton.Visibility == Visibility.Visible
                    ? [AgeRatingButton, RandomDeckButton, GallerySortButton, ToolbarOverflowButton]
                    : [AgeRatingButton, RandomDeckButton, GallerySortButton]),
            new(
                Id: "workshop-bilibili",
                Title: UiText.Get("创意工坊与 B 站导入"),
                Body: UiText.Get("支持从 B 站“稍后再看”与收藏夹批量比对找图，也支持截图或链接导入创意工坊壁纸。"),
                ResolveTarget: () => FirstVisibleElement(BilibiliHarvestButton, SubscribeWorkshopButton, MenuButton),
                PreferredPlacement: TourPlacementSide.Right,
                OnBeforeEnter: EnsureSidebarOpen,
                SpotlightPadding: 6,
                ResolveHighlightTargets: () => [SubscribeWorkshopButton, BilibiliHarvestButton]),
            new(
                Id: "appearance-config",
                Title: UiText.Get("主题外观与壁纸配置"),
                Body: UiText.Get("右上角切换壁纸主题、玻璃透明与文字可读性；左侧“壁纸配置”可直接微调构图与滤镜。"),
                ResolveTarget: () => FirstVisibleElement(AppearanceButton, WallpaperConfigButton),
                PreferredPlacement: TourPlacementSide.Bottom,
                OnBeforeEnter: EnsureWorkspaceClear,
                SpotlightPadding: 6)
        ];

        _mainTourController ??= new InteractiveTourController(
            MainGrid,
            tourId: InteractiveTourState.MainWindowTourId,
            profileDirectory: LocalDataPaths.ProfileDirectory);

        bool started = _mainTourController.Start(
            steps,
            startIndex: Math.Clamp(initialModuleIndex, 0, steps.Length - 1),
            onAfterEnd: () =>
            {
                if (touchedPane && Shell.DisplayMode == savedDisplayMode)
                    Shell.IsPaneOpen = savedPaneOpen;
                _onboardingDialogOpen = false;
                completion.TrySetResult();
            },
            isDockMode: App.Current.IsDockMode);

        if (!started)
        {
            if (touchedPane && Shell.DisplayMode == savedDisplayMode)
                Shell.IsPaneOpen = savedPaneOpen;
            _onboardingDialogOpen = false;
            completion.TrySetResult();
        }

        return completion.Task;
    }

    private static FrameworkElement? FirstVisibleElement(params FrameworkElement?[] candidates)
    {
        for (int i = 0; i < candidates.Length; i++)
        {
            if (candidates[i] is { Visibility: Visibility.Visible } element)
                return element;
        }
        return null;
    }
}
