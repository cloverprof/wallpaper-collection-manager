using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Classification;
using WallArchivist.Services;
using WallArchivist.ViewModels;

namespace WallArchivist.Views;

public sealed partial class WallpaperSetsView : UserControl
{
    private enum Page { Directory, Pick, ImportSource, ImportRules }

    private sealed record MoveTarget(Guid Id, string Label);

    private WallpaperSetStore _store => _model.GetWallpaperSetsStore();
    private readonly MainViewModel _model;
    private readonly Action<WallpaperInfo, FrameworkElement> _applyWallpaper;
    private readonly Action<IList<MenuFlyoutItemBase>, PlaylistSelection> _populatePlaylistTargets;
    private readonly Func<WallpaperSetFolder, Task>? _exportSharePack;
    private readonly Action? _onRatingsChanged;
    private readonly Action<WallpaperInfo[], string>? _onRandomFromSet;
    private readonly Action<string, WallpaperInfo[], int, string>? _onStartSetSlideshow;
    private readonly Func<WallpaperSetFolder, Task>? _onApplySmartSet;
    private readonly Action? _onSetsChanged;
    private readonly Action<string, string>? _onUndoableToast;
    private readonly Action<string, string>? _onErrorToast;
    private readonly IImageCacheService? _imageCache;
    private readonly HashSet<string> _picked = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, WallpaperInfo> _library = new(StringComparer.OrdinalIgnoreCase);
    private Page _page;
    private Guid? _folderId;
    private bool _loaded;
    private bool _isUnloaded;
    private bool _isDisposed;
    private bool _updatingPicker;
    private bool _syncingRatingChecks;
    private bool _busy;
    private bool _pendingReloadFromDisk;
    private bool _restoringSessionState;
    private double? _pendingRestoredScrollOffset;
    private int _pendingScrollRestoreAttempts;
    private bool _pendingScrollRestoreWired;
    private bool _applyingRestoredScroll;
    private ScrollViewer? _directoryScrollViewer;
    private ScrollViewer? _pickerScrollViewer;
    private ScrollViewer? _sourceScrollViewer;
    private ScrollViewer? _rulesScrollViewer;
    private InteractiveTourController? _tourController;
    private TourEntryChrome? _tourChrome;
    private bool _tourThemeSubscribed;
    private bool _tourHintRequested;
    private bool? _isFilterBarStacked;

    internal event Action<double, double>? ScrollOffsetChanged;
    internal event Action? ScrollResetRequested;
    internal event Action? SessionStateChanged;

    internal Guid? CurrentFolderId => _folderId;
    internal string CurrentSearchText => SetDirectorySearch?.Text ?? "";
    internal int CurrentSortIndex => SetSortMode is { SelectedIndex: >= 0 } combo ? Math.Clamp(combo.SelectedIndex, 0, 3) : 0;
    internal double CurrentScrollOffset => _directoryScrollViewer?.VerticalOffset ?? 0;

    internal WallpaperSetsView(MainViewModel model, Action<WallpaperInfo, FrameworkElement> applyWallpaper,
        Action<IList<MenuFlyoutItemBase>, PlaylistSelection> populatePlaylistTargets,
        Func<WallpaperSetFolder, Task>? exportSharePack = null,
        Action? onRatingsChanged = null,
        Action<WallpaperInfo[], string>? onRandomFromSet = null,
        Action<string, WallpaperInfo[], int, string>? onStartSetSlideshow = null,
        Func<WallpaperSetFolder, Task>? onApplySmartSet = null,
        Action? onSetsChanged = null,
        Action<string, string>? onUndoableToast = null,
        Action<string, string>? onErrorToast = null)
    {
        _model = model;
        _applyWallpaper = applyWallpaper;
        _populatePlaylistTargets = populatePlaylistTargets;
        _exportSharePack = exportSharePack;
        _onRatingsChanged = onRatingsChanged;
        _onRandomFromSet = onRandomFromSet;
        _onStartSetSlideshow = onStartSetSlideshow;
        _onApplySmartSet = onApplySmartSet;
        _onSetsChanged = onSetsChanged;
        _onUndoableToast = onUndoableToast;
        _onErrorToast = onErrorToast;
        _imageCache = App.Current.Services.GetService(typeof(IImageCacheService)) as IImageCacheService;
        InitializeComponent();
        SetSortMode.ItemsSource = new[]
        {
            UiText.Get("默认顺序"),
            UiText.Get("名称 A→Z"),
            UiText.Get("体积从大到小"),
            UiText.Get("订阅时间最新")
        };
        SetSortMode.SelectedIndex = 0;
        ApplySetsChromeTheme();
        EnsureTourInitialized();
        Loaded += WallpaperSetsView_Loaded;
        Unloaded += WallpaperSetsView_Unloaded;
        SetDirectoryList.Loaded += ListScrollHost_Loaded;
        SetWallpaperPicker.Loaded += ListScrollHost_Loaded;
        SetSourceList.Loaded += ListScrollHost_Loaded;
    }

    private void WallpaperSetsView_Loaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = false;
        if (_isDisposed || App.Current.IsExiting) return;
        RatingLabels.ModeChanged -= OnRatingModeChanged;
        RatingLabels.ModeChanged += OnRatingModeChanged;
        RefreshSetRatingControls();
        ApplyEmptyCardTheme();
        EnsureScrollViewersAttached();
        EnsureTourInitialized();
        if (_tourHintRequested && Visibility == Visibility.Visible)
            _tourChrome?.ScheduleFirstVisitHintIfUnseen();
    }

    private void WallpaperSetsView_Unloaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = true;
        _setsTextShadowHelper?.Clear();
        RatingLabels.ModeChanged -= OnRatingModeChanged;
        CancelPendingSessionScrollRestore();
        DetachAllScrollViewers();
        DetachTour();
    }

    internal void ClearResourcesForShutdown()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _isUnloaded = true;
        _setsTextShadowHelper?.Dispose();
        _setsTextShadowHelper = null;
        RatingLabels.ModeChanged -= OnRatingModeChanged;
        CancelPendingSessionScrollRestore();
        DetachAllScrollViewers();
        DetachTour();
        ReviewSetVisuals.ClearImagesInTree(SetDirectoryList.ItemsPanelRoot);
        ReviewSetVisuals.ClearImagesInTree(SetWallpaperPicker.ItemsPanelRoot);
        SetDirectoryList.ItemsSource = null;
        SetWallpaperPicker.ItemsSource = null;
        SetSourceList.ItemsSource = null;
        _library.Clear();
    }

    private void EnsureTourInitialized()
    {
        _tourController ??= new InteractiveTourController(
            SetsRootGrid,
            tourId: "wallpaper-sets",
            profileDirectory: LocalDataPaths.ProfileDirectory,
            options: new InteractiveTourOptions(CaptionTopClearance: 8.0));

        if (_tourChrome is null)
        {
            bool compact = SetsRootGrid.ActualWidth > 0 && SetsRootGrid.ActualWidth < 400;
            _tourChrome = TourChromeHelper.CreateEntry(
                "wallpaper-sets",
                LocalDataPaths.ProfileDirectory,
                StartWallpaperSetsTour,
                interactionDismissScope: SetsRootGrid,
                compact: compact);
            SyncTourChromeHost();
            ToolTipService.SetToolTip(AddSelectedToPlaylistButton, UiText.Get("壁纸集仅在 WA 内分组；此操作会同步写入 Wallpaper Engine 播放列表。"));
        }

        if (!_tourThemeSubscribed)
        {
            _tourThemeSubscribed = true;
            ThemeService.Active.ThemeChanged += OnTourThemeChanged;
        }
    }

    private void DetachTour()
    {
        if (_tourThemeSubscribed)
        {
            _tourThemeSubscribed = false;
            ThemeService.Active.ThemeChanged -= OnTourThemeChanged;
        }
        _tourController?.Dispose();
        _tourController = null;
        _tourChrome?.Dispose();
        _tourChrome = null;
        SetsTourChromeHost.Child = null;
        SetsToolbarTourHost.Child = null;
    }

    private void SyncTourChromeHost()
    {
        if (_tourChrome is null) return;
        bool useBreadcrumbHost = SetsBreadcrumbRow.Visibility == Visibility.Visible;
        if (useBreadcrumbHost)
        {
            if (SetsToolbarTourHost.Child is not null)
                SetsToolbarTourHost.Child = null;
            SetsToolbarTourHost.Visibility = Visibility.Collapsed;
            if (!ReferenceEquals(SetsTourChromeHost.Child, _tourChrome.Root))
                SetsTourChromeHost.Child = _tourChrome.Root;
        }
        else
        {
            if (SetsTourChromeHost.Child is not null)
                SetsTourChromeHost.Child = null;
            SetsToolbarTourHost.Visibility = Visibility.Visible;
            if (!ReferenceEquals(SetsToolbarTourHost.Child, _tourChrome.Root))
                SetsToolbarTourHost.Child = _tourChrome.Root;
        }
    }

    private void OnTourThemeChanged(object? sender, EventArgs e)
    {
        if (_isDisposed || _isUnloaded || App.Current.IsExiting) return;
        if (DispatcherQueue is { HasThreadAccess: false } queue)
        {
            queue.TryEnqueue(() => OnTourThemeChanged(sender, e));
            return;
        }
        ApplyEmptyCardTheme();
        _tourChrome?.UpdateTheme(ThemeService.Brush("TextPrimaryBrush").Color, ThemeService.Brush("PrimaryBrush"));
    }

    private void SetsRootGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        _tourChrome?.UpdateCompactMode(e.NewSize.Width > 0 && e.NewSize.Width < 400);
    }

    private void StartWallpaperSetsTour()
    {
        if (_busy || !IsLoaded) return;
        EnsureTourInitialized();
        if (_tourController is null) return;

        InteractiveTourStep[] steps =
        [
            new(
                Id: "new-set",
                Title: UiText.Get("新建壁纸集"),
                Body: UiText.Get("把喜欢的壁纸放在一起，方便以后查找，也支持创建多级子文件夹。"),
                ResolveTarget: () => NewSetButton.Visibility == Visibility.Visible
                    ? NewSetButton
                    : DirectoryEmptyActionButton.Visibility == Visibility.Visible
                        ? DirectoryEmptyActionButton
                        : (FrameworkElement)FolderActions,
                PreferredPlacement: TourPlacementSide.Bottom,
                OnBeforeEnter: () =>
                {
                    if (_page != Page.Directory)
                        ShowPage(Page.Directory);
                },
                SpotlightPadding: 6),
            new(
                Id: "set-list",
                Title: UiText.Get("管理壁纸集内容"),
                Body: UiText.Get("点击壁纸集进入整理，右键项目可移动、重命名、导出分享包或加入播放列表。"),
                ResolveTarget: () =>
                    (SetDirectoryList.Items.Count > 0 ? SetDirectoryList.ContainerFromIndex(0) as FrameworkElement : null)
                    ?? (DirectoryEmptyCard.Visibility == Visibility.Visible ? DirectoryEmptyCard : (FrameworkElement)SetDirectoryList),
                PreferredPlacement: TourPlacementSide.Bottom,
                SpotlightPadding: 6),
            new(
                Id: "import-export",
                Title: UiText.Get("导入分类与导出分享"),
                Body: UiText.Get("进入壁纸集后可一键导入分类目录，右键壁纸集可导出分享包，也能多选加入播放列表。"),
                ResolveTarget: () => FolderActions.Visibility == Visibility.Visible && ChooseImportButton.Visibility == Visibility.Visible
                    ? ChooseImportButton
                    : SelectSetRowsButton,
                PreferredPlacement: TourPlacementSide.Bottom,
                SpotlightPadding: TourSpotlightMath.DenseToolbarSpotlightPadding)
        ];

        _tourController.Start(steps, isDockMode: App.Current.IsDockMode);
    }

    private void ListScrollHost_Loaded(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, SetDirectoryList))
            ReplaceScrollViewer(ref _directoryScrollViewer, FindChildScrollViewer(SetDirectoryList));
        else if (ReferenceEquals(sender, SetWallpaperPicker))
            ReplaceScrollViewer(ref _pickerScrollViewer, FindChildScrollViewer(SetWallpaperPicker));
        else if (ReferenceEquals(sender, SetSourceList))
            ReplaceScrollViewer(ref _sourceScrollViewer, FindChildScrollViewer(SetSourceList));
    }

    private void EnsureScrollViewersAttached()
    {
        if (_directoryScrollViewer is null)
            ReplaceScrollViewer(ref _directoryScrollViewer, FindChildScrollViewer(SetDirectoryList));
        if (_pickerScrollViewer is null)
            ReplaceScrollViewer(ref _pickerScrollViewer, FindChildScrollViewer(SetWallpaperPicker));
        if (_sourceScrollViewer is null)
            ReplaceScrollViewer(ref _sourceScrollViewer, FindChildScrollViewer(SetSourceList));
        if (_rulesScrollViewer is null)
            ReplaceScrollViewer(ref _rulesScrollViewer, ImportRulesScrollViewer);
    }

    private void ReplaceScrollViewer(ref ScrollViewer? slot, ScrollViewer? next)
    {
        if (ReferenceEquals(slot, next)) return;
        if (slot is not null)
            slot.ViewChanged -= ChildScrollViewer_ViewChanged;
        slot = next;
        if (slot is not null)
            slot.ViewChanged += ChildScrollViewer_ViewChanged;
    }

    private void DetachAllScrollViewers()
    {
        ReplaceScrollViewer(ref _directoryScrollViewer, null);
        ReplaceScrollViewer(ref _pickerScrollViewer, null);
        ReplaceScrollViewer(ref _sourceScrollViewer, null);
        ReplaceScrollViewer(ref _rulesScrollViewer, null);
    }

    private void ChildScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (sender is not ScrollViewer sv || Visibility != Visibility.Visible) return;
        if (!IsScrollViewerOnActivePage(sv)) return;
        if (!_applyingRestoredScroll && _pendingRestoredScrollOffset is { } target && ReferenceEquals(sv, _directoryScrollViewer))
        {
            if (sv.VerticalOffset > 0 && Math.Abs(sv.VerticalOffset - target) > 2.0)
                CancelPendingSessionScrollRestore();
        }
        ScrollOffsetChanged?.Invoke(sv.VerticalOffset, sv.ScrollableHeight);
    }

    private bool IsScrollViewerOnActivePage(ScrollViewer sv) => _page switch
    {
        Page.Directory => DirectoryPanel.Visibility == Visibility.Visible && ReferenceEquals(sv, _directoryScrollViewer),
        Page.Pick => PickerPanel.Visibility == Visibility.Visible && ReferenceEquals(sv, _pickerScrollViewer),
        Page.ImportSource => ImportSourcePanel.Visibility == Visibility.Visible && ReferenceEquals(sv, _sourceScrollViewer),
        Page.ImportRules => ImportRulesPanel.Visibility == Visibility.Visible && ReferenceEquals(sv, _rulesScrollViewer),
        _ => false
    };

    private static ScrollViewer? FindChildScrollViewer(DependencyObject parent)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ScrollViewer sv) return sv;
            var nested = FindChildScrollViewer(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private void ResetActivePageScroll()
    {
        ScrollViewer? active = _page switch
        {
            Page.Directory => _directoryScrollViewer,
            Page.Pick => _pickerScrollViewer,
            Page.ImportSource => _sourceScrollViewer,
            Page.ImportRules => _rulesScrollViewer,
            _ => null
        };
        if (active is { VerticalOffset: > 0 })
            active.ChangeView(null, 0, null, disableAnimation: true);
        ScrollResetRequested?.Invoke();
    }

    internal bool FocusSearchBox()
    {
        if (_page == Page.Pick)
        {
            if (SetPickerSearch.Focus(FocusState.Keyboard)) { SetPickerSearch.SelectAll(); return true; }
            return false;
        }
        if (_page == Page.Directory)
        {
            if (SetDirectorySearch.Focus(FocusState.Keyboard)) { SetDirectorySearch.SelectAll(); return true; }
        }
        return false;
    }

    internal void ReloadFromDisk()
    {
        if (_busy)
        {
            _pendingReloadFromDisk = true;
            return;
        }
        _pendingReloadFromDisk = false;
        Guid? previousFolderId = _folderId;
        _loaded = false;
        _picked.Clear();
        _sourcePath.Clear();
        _importRules.Clear();
        string? loadError = null;
        try
        {
            EnsureStoreLoaded();
        }
        catch (Exception error) when (IsSetError(error))
        {
            loadError = UiText.Format($"无法读取壁纸集。{error.Message}");
        }
        _folderId = loadError is null ? _store.ResolveDirectory(previousFolderId) : null;
        ShowPage(Page.Directory, loadError);
        RefreshLibrary();
    }

    internal void OnHidden()
    {
        _tourController?.Skip();
        _tourChrome?.DismissHint(markSeen: false);
        if (_busy) return;
        SetDirectoryList.ItemsSource = null;
        SetWallpaperPicker.ItemsSource = null;
        _library.Clear();
        _library.TrimExcess();
    }

    internal void TryRestoreSessionState(Guid? folderId, string? searchText, int sortIndex, double scrollOffset)
    {
        _restoringSessionState = true;
        try
        {
            CancelPendingSessionScrollRestore();
            if (!_loaded)
            {
                try
                {
                    EnsureStoreLoaded();
                    SetStatus(null);
                }
                catch (Exception error) when (IsSetError(error))
                {
                    SetStatus(UiText.Format($"无法读取壁纸集。{error.Message}"));
                }
            }

            _folderId = folderId is { } id && _store.Find(id) is { Kind: WallpaperSetKind.Manual } ? id : null;
            _page = Page.Directory;
            DirectoryPanel.Visibility = Visibility.Visible;
            PickerPanel.Visibility = Visibility.Collapsed;
            ImportSourcePanel.Visibility = Visibility.Collapsed;
            ImportRulesPanel.Visibility = Visibility.Collapsed;
            SetDirectorySearch.Text = searchText ?? "";
            int maxSort = Math.Max(0, SetSortMode.Items.Count - 1);
            SetSortMode.SelectedIndex = Math.Clamp(sortIndex, 0, maxSort);
            RefreshNavigation();
            RefreshLibrary();
            EnsureScrollViewersAttached();
            if (scrollOffset > 0)
                BeginOneShotDirectoryScrollRestore(scrollOffset);
        }
        finally
        {
            _restoringSessionState = false;
        }
    }

    private void BeginOneShotDirectoryScrollRestore(double offset)
    {
        _pendingRestoredScrollOffset = offset;
        _pendingScrollRestoreAttempts = 0;
        if (!_pendingScrollRestoreWired)
        {
            _pendingScrollRestoreWired = true;
            SetDirectoryList.LayoutUpdated += DirectoryList_LayoutUpdatedForSessionScroll;
        }
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, TryApplyPendingDirectoryScroll);
    }

    private void DirectoryList_LayoutUpdatedForSessionScroll(object? sender, object e) =>
        TryApplyPendingDirectoryScroll();

    private void TryApplyPendingDirectoryScroll()
    {
        if (_isDisposed || _isUnloaded || App.Current.IsExiting)
        {
            CancelPendingSessionScrollRestore();
            return;
        }
        if (_pendingRestoredScrollOffset is not { } target) return;
        if (Visibility != Visibility.Visible || _page != Page.Directory)
        {
            CancelPendingSessionScrollRestore();
            return;
        }
        EnsureScrollViewersAttached();
        if (_directoryScrollViewer is not { } sv) return;
        _pendingScrollRestoreAttempts++;
        if (sv.ScrollableHeight <= 0 && _pendingScrollRestoreAttempts < 4)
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
            SetDirectoryList.LayoutUpdated -= DirectoryList_LayoutUpdatedForSessionScroll;
        }
    }

    internal void Open()
    {
        if (!_loaded)
        {
            try
            {
                EnsureStoreLoaded();
                SetStatus(null);
            }
            catch (Exception error) when (IsSetError(error))
            {
                SetStatus(UiText.Format($"无法读取壁纸集。{error.Message}"));
            }
        }
        RefreshNavigation();
        RefreshLibrary();
        EnsureTourInitialized();
        _tourHintRequested = true;
        if (IsLoaded)
            _tourChrome?.ScheduleFirstVisitHintIfUnseen();
    }

    internal void RefreshDirectoryIfOpen()
    {
        if (!_isDisposed && !_isUnloaded && _page == Page.Directory && _loaded)
            RefreshDirectory();
    }

    internal void RefreshLibrary()
    {
        if (_busy) return;
        _library.Clear();
        foreach (var wallpaper in _model.WallpaperSetLibrary)
        {
            if (ClassificationFolderCover.IdentityOf(wallpaper) is { Length: > 0 } key)
                _library.TryAdd(key, wallpaper);
        }
        if (_page == Page.Pick)
        {
            _picked.IntersectWith(_library.Keys);
            RefreshPicker();
        }
        if (_page == Page.Directory)
        {
            RefreshSetRatingControls();
            RefreshDirectory();
        }
    }

    private void OnRatingModeChanged() => RefreshRatingLabels();

    internal void RefreshRatingLabels()
    {
        if (_isDisposed || _isUnloaded || App.Current.IsExiting) return;
        RefreshSetRatingControls();
        if (_page == Page.Directory && _loaded)
            RefreshDirectory();
        else if (_page == Page.Pick && _loaded)
            RefreshPicker();
    }

    private void RefreshSetRatingControls()
    {
        _syncingRatingChecks = true;
        try
        {
            var ratings = _model.AgeRatings;
            var tiers = RatingLabels.Tiers;
            SetNsfwRating.Visibility = RatingLabels.IsWeNative ? Visibility.Collapsed : Visibility.Visible;
            for (int i = 0; i < tiers.Count; i++)
            {
                var tier = tiers[i];
                var box = ResolveSetRatingCheckBox(tier.Flags);
                box.Visibility = Visibility.Visible;
                box.Content = tier.Label;
                box.IsChecked = RatingLabels.IsTierChecked(ratings, tier);
            }
            SetRatingButton.Content = ratings == WallpaperRatingFilter.All
                ? UiText.Get("筛选")
                : RatingLabels.FormatFilterSummary(ratings);
        }
        finally { _syncingRatingChecks = false; }
    }

    private CheckBox ResolveSetRatingCheckBox(WallpaperRatingFilter flags)
    {
        if (flags == WallpaperRatingFilter.Everyone) return SetEveryoneRating;
        if (flags == WallpaperRatingFilter.Questionable) return SetGuidanceRating;
        if (flags == WallpaperRatingFilter.Nsfw) return SetNsfwRating;
        if ((flags & WallpaperRatingFilter.Mature) != 0) return SetMatureRating;
        return SetUnknownRating;
    }

    private void SetRating_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingRatingChecks) return;
        var next = WallpaperRatingFilter.None;
        var tiers = RatingLabels.Tiers;
        for (int i = 0; i < tiers.Count; i++)
        {
            var tier = tiers[i];
            if (ResolveSetRatingCheckBox(tier.Flags).IsChecked == true)
                next |= tier.Flags;
        }
        _model.AgeRatings = next;
        RefreshSetRatingControls();
        RefreshDirectory();
        _onRatingsChanged?.Invoke();
    }

    private void SetDirectorySearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_restoringSessionState) return;
        CancelPendingSessionScrollRestore();
        if (_page == Page.Directory) RefreshDirectory();
        SessionStateChanged?.Invoke();
    }

    private void SetSortMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_restoringSessionState) return;
        CancelPendingSessionScrollRestore();
        if (_page == Page.Directory && _loaded) RefreshDirectory();
        SessionStateChanged?.Invoke();
    }

    private WallpaperInfo[] ResolvePlayableWallpapersForScope(Guid? folderId, string? query)
    {
        IEnumerable<WallpaperSetItem> items = folderId is { } id
            ? _store.WallpapersIn([id])
            : _store.WallpapersIn(_store.Children(null).Select(f => f.Id));
        var resolved = items
            .DistinctBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
            .Select(item => _library.GetValueOrDefault(item.Key))
            .OfType<WallpaperInfo>()
            .Where(wp => _model.MatchesContentRating(wp));
        string trimmed = (query ?? "").Trim();
        if (trimmed.Length > 0)
            resolved = _model.SearchWallpaperSetLibrary(resolved, trimmed);
        return resolved.ToArray();
    }

    private string CurrentScopeLabel() =>
        _folderId is { } id ? _store.Get(id).Name : UiText.Get("壁纸集");

    private void SetRandomButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _onRandomFromSet is null) return;
        var scope = ResolvePlayableWallpapersForScope(_folderId, SetDirectorySearch.Text);
        _onRandomFromSet(scope, CurrentScopeLabel());
    }

    private void SetRandomButton_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (_busy || sender is not FrameworkElement anchor) return;
        var scope = ResolvePlayableWallpapersForScope(_folderId, SetDirectorySearch.Text);
        var menu = UiFlyouts.CreateMenu(Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight);
        AddSetPlaybackItems(menu, CurrentScopeLabel(), scope, compact: false);
        menu.ShowAt(anchor);
        e.Handled = true;
    }

    private void AddSetPlaybackItems(MenuFlyout menu, string scopeName, WallpaperInfo[] scope, bool compact)
    {
        var randomItem = new MenuFlyoutItem
        {
            Text = UiText.Get("集内随机换一张"),
            Icon = new FontIcon { Glyph = "\uE8B1" },
            IsEnabled = compact || scope.Length > 0 && _onRandomFromSet is not null
        };
        randomItem.Click += (_, _) => _onRandomFromSet?.Invoke(scope, scopeName);
        menu.Items.Add(randomItem);

        var playSub = new MenuFlyoutSubItem
        {
            Text = UiText.Get("直接播此壁纸集"),
            Icon = new SymbolIcon(Symbol.Play),
            IsEnabled = compact || scope.Length > 0 && _onStartSetSlideshow is not null
        };
        AddInterval(300, UiText.Get("每 5 分钟 · 随机"));
        AddInterval(600, UiText.Get("每 10 分钟 · 随机"));
        if (!compact) AddInterval(900, UiText.Get("每 15 分钟 · 随机"));
        AddInterval(1800, UiText.Get("每 30 分钟 · 随机"));
        if (!compact) AddInterval(3600, UiText.Get("每 1 小时 · 随机"));
        AddInterval(300, UiText.Get("每 5 分钟 · 顺序"), "Sequential");
        menu.Items.Add(playSub);

        void AddInterval(int seconds, string label, string order = "Random")
        {
            var item = new MenuFlyoutItem { Text = label };
            item.Click += (_, _) => _onStartSetSlideshow?.Invoke(scopeName, scope, seconds, order);
            playSub.Items.Add(item);
        }
    }

    private void ShowPage(Page page, string? status = null)
    {
        if (SelectSetRowsButton.IsChecked == true) SetPlaylistSelectionMode(false);
        _page = page;
        DirectoryPanel.Visibility = page == Page.Directory ? Visibility.Visible : Visibility.Collapsed;
        PickerPanel.Visibility = page == Page.Pick ? Visibility.Visible : Visibility.Collapsed;
        ImportSourcePanel.Visibility = page == Page.ImportSource ? Visibility.Visible : Visibility.Collapsed;
        ImportRulesPanel.Visibility = page == Page.ImportRules ? Visibility.Visible : Visibility.Collapsed;
        SetStatus(status);
        RefreshNavigation();
        UpdateSetsBottomScrimVisibility();
        if (page == Page.Directory) RefreshDirectory();
        EnsureScrollViewersAttached();
        CancelPendingSessionScrollRestore();
        ResetActivePageScroll();
        if (!_restoringSessionState)
            SessionStateChanged?.Invoke();
    }

    private void RefreshNavigation()
    {
        var path = _folderId is { } id ? _store.PathTo(id) : [];
        bool showBreadcrumbRow = path.Length > 0 || _page != Page.Directory;
        IEnumerable<string> labels = new[] { UiText.Get("壁纸集") }.Concat(path.Select(folder => folder.Name));
        labels = _page switch
        {
            Page.Pick => labels.Append(UiText.Get("添加壁纸")),
            Page.ImportSource or Page.ImportRules => labels.Append(UiText.Get("导入文件夹")),
            _ => labels
        };
        SetBreadcrumb.ItemsSource = labels.ToArray();
        SetsBreadcrumbRow.Visibility = showBreadcrumbRow ? Visibility.Visible : Visibility.Collapsed;
        SetBackButton.Visibility = showBreadcrumbRow ? Visibility.Visible : Visibility.Collapsed;
        SyncTourChromeHost();
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        switch (_page)
        {
            case Page.Pick:
                _picked.Clear();
                ShowPage(Page.Directory);
                break;
            case Page.ImportRules:
                ShowPage(Page.ImportSource);
                break;
            case Page.ImportSource when _sourcePath.Count > 0:
                var last = _sourcePath[^1].Folder;
                _sourcePath.RemoveAt(_sourcePath.Count - 1);
                ShowSourceLevel(last.Key.Kind, clearSearch: true);
                break;
            case Page.ImportSource:
                ShowPage(Page.Directory);
                break;
            default:
                if (_folderId is { } id)
                {
                    _folderId = _store.Get(id).ParentId;
                    ShowPage(Page.Directory);
                    _onSetsChanged?.Invoke();
                }
                else
                {
                    ShowPage(Page.Directory);
                }
                break;
        }
    }

    private void Breadcrumb_ItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs e)
    {
        if (_busy || sender.ItemsSource is not string[] labels || e.Index == labels.Length - 1) return;
        var path = _folderId is { } id ? _store.PathTo(id) : [];
        Guid? nextFolder = e.Index == 0 ? null : path[e.Index - 1].Id;
        bool folderChanged = nextFolder != _folderId;
        _folderId = nextFolder;
        _picked.Clear();
        ShowPage(Page.Directory);
        if (folderChanged) _onSetsChanged?.Invoke();
    }

    private void RefreshDirectory()
    {
        bool inFolder = _folderId.HasValue;
        NewSetButton.IsEnabled = _loaded;
        FolderActions.Visibility = inFolder ? Visibility.Visible : Visibility.Collapsed;
        PickWallpapersButton.IsEnabled = ChooseImportButton.IsEnabled = !_model.IsLoading && _library.Count > 0;
        RefreshSetRatingControls();

        string query = SetDirectorySearch.Text?.Trim() ?? "";
        int sortIndex = SetSortMode.SelectedIndex;
        WallpaperSetRow[] rows;
        int itemCount = 0;

        if (!inFolder)
        {
            rows = _loaded ? BuildUnifiedRootRows(query, includeSectionHeaders: SelectSetRowsButton.IsChecked != true) : [];
        }
        else
        {
            string setPinScope = PinnedItemsStore.SetScope(_folderId!.Value);
            var setPinnedSet = new HashSet<string>(_model.GetPinnedKeys(setPinScope), StringComparer.OrdinalIgnoreCase);

            var rawFolders = _store.Children(_folderId);
            if (query.Length > 0)
                rawFolders = rawFolders.Where(folder => folder.Name.Contains(query, StringComparison.OrdinalIgnoreCase));

            var orderedFolders = rawFolders.OrderBy(folder => folder.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            if (setPinnedSet.Count > 0 && orderedFolders.Length > 1)
                orderedFolders = _model.OrderWithScopedPins(setPinScope, orderedFolders, static f => PinnedItemsStore.SetFolderItemKey(f.Id), static _ => true);
            var folders = orderedFolders.Select(folder =>
            {
                int visibleCount = _store.WallpapersIn([folder.Id])
                    .DistinctBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
                    .Count(item => !_library.TryGetValue(item.Key, out var wp) || _model.MatchesContentRating(wp));
                var collage = ResolveFolderCollagePaths(folder.Id);
                bool pinned = setPinnedSet.Contains(PinnedItemsStore.SetFolderItemKey(folder.Id));
                return new WallpaperSetRow(folder, UiText.Format($"{visibleCount:N0} 张"), collage, isPinned: pinned);
            });

            var items = _folderId is { } id ? _store.Get(id).Wallpapers : [];
            itemCount = items.Length;
            var resolvedWallpapers = items.Select(item =>
            {
                var wp = _library.GetValueOrDefault(item.Key);
                string? detail = null;
                if (wp is not null)
                {
                    long bytes = _model.DiskSizeOf(wp);
                    if (bytes > 0) detail = WallpaperDiskSize.FormatCompact(bytes);
                }
                bool pinned = setPinnedSet.Contains(item.Key);
                return new WallpaperSetRow(item, wp, detail, isPinned: pinned);
            }).Where(row => row.Wallpaper is null || _model.MatchesContentRating(row.Wallpaper));

            if (query.Length > 0)
            {
                var matchedWpSet = _model.SearchWallpaperSetLibrary(
                    resolvedWallpapers.Select(r => r.Wallpaper).OfType<WallpaperInfo>(), query).ToHashSet();
                resolvedWallpapers = resolvedWallpapers.Where(row =>
                    row.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || (row.Wallpaper is not null && matchedWpSet.Contains(row.Wallpaper)));
            }

            IEnumerable<WallpaperSetRow> sortedWallpapers = sortIndex switch
            {
                1 => resolvedWallpapers.OrderBy(row => row.Title, StringComparer.CurrentCultureIgnoreCase),
                2 => resolvedWallpapers.OrderByDescending(row => row.Wallpaper is { } w ? _model.DiskSizeOf(w) : -1L)
                                       .ThenBy(row => row.Title, StringComparer.CurrentCultureIgnoreCase),
                3 => resolvedWallpapers.OrderByDescending(row => row.Wallpaper is { } w ? _model.SubscriptionTimeOf(w) : 0u)
                                       .ThenBy(row => row.Title, StringComparer.CurrentCultureIgnoreCase),
                _ => resolvedWallpapers
            };
            var wallpaperArray = sortedWallpapers.ToArray();
            if (setPinnedSet.Count > 0 && wallpaperArray.Length > 1)
                wallpaperArray = _model.OrderWithScopedPins(setPinScope, wallpaperArray, static r => r.Item?.Key, static _ => false);

            rows = folders.Concat(wallpaperArray).ToArray();
        }
        SetDirectoryList.ItemsSource = rows;
        SelectSetRowsButton.IsEnabled = rows.Any(r => !r.IsSectionHeader);
        SetRandomButton.IsEnabled = ResolvePlayableWallpapersForScope(_folderId, query).Length > 0;
        if (!rows.Any(r => !r.IsSectionHeader) && SelectSetRowsButton.IsChecked == true) SetPlaylistSelectionMode(false);
        string emptyText = !_loaded ? ""
            : query.Length > 0 ? UiText.Get("没有匹配当前搜索或分级的项目。")
            : !inFolder ? UiText.Get("新建一个壁纸集来整理壁纸。")
            : itemCount > 0 ? UiText.Get("当前内容分级没有可显示的壁纸。") : UiText.Get("添加壁纸，或导入一个分类文件夹。");
        DirectoryEmpty.Text = emptyText;
        DirectoryEmptyIcon.Glyph = query.Length > 0 ? "\uE721" : !inFolder ? "\uE8F1" : "\uE8B7";
        bool hasAnyRootSets = _loaded && !inFolder && _store.OrderedUnifiedEntries().Length > 0;
        bool showEmptyCreateCta = !inFolder && rows.Length == 0 && query.Length == 0 && _loaded;
        DirectoryEmptyActionButton.Visibility = showEmptyCreateCta ? Visibility.Visible : Visibility.Collapsed;
        // Hide toolbar "+ 新建" when the sets list is empty so only the empty-state CTA shows.
        NewSetButton.Visibility = !inFolder && hasAnyRootSets && !showEmptyCreateCta
            ? Visibility.Visible : Visibility.Collapsed;
        ApplyEmptyCardTheme();
        DirectoryEmptyCard.Visibility = rows.Length == 0 && emptyText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void Directory_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (_busy || SelectSetRowsButton.IsChecked == true || e.ClickedItem is not WallpaperSetRow row || row.IsSectionHeader) return;
        if (row.Folder is { Kind: WallpaperSetKind.SmartFilter } smartSet)
        {
            if (_onApplySmartSet is not null)
            {
                try { await _onApplySmartSet(smartSet); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    SetStatus(UiText.Format($"无法打开智能集。{ex.Message}"));
                }
            }
            return;
        }
        if (row.Folder is { } folder)
        {
            _folderId = folder.Id;
            SetDirectorySearch.Text = "";
            ShowPage(Page.Directory);
            _onSetsChanged?.Invoke();
        }
        else if (row.Wallpaper is { } wallpaper)
        {
            var anchor = SetDirectoryList.ContainerFromItem(row) as FrameworkElement ?? SetDirectoryList;
            _applyWallpaper(wallpaper, anchor);
        }
        else
        {
            SetStatus(UiText.Get("这张壁纸暂不可用。它会在壁纸重新出现在库中时恢复显示。"));
        }
    }

    private void DirectoryPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double width = e.NewSize.Width;
        bool compact = UiText.IsEnglish && width < 450;
        PickWallpapersButton.Content = compact ? UiText.Get("添加") : UiText.Get("添加壁纸");
        ChooseImportButton.Content = compact ? UiText.Get("导入") : UiText.Get("导入分类");
        SelectSetRowsButton.Content = compact ? UiText.Get("选中") : UiText.Get("多选");

        bool dockTight = width > 0 && width < 400;
        NewSetButtonLabel.Visibility = dockTight ? Visibility.Collapsed : Visibility.Visible;
        NewSetButton.MinWidth = dockTight ? 32 : 56;
        NewSetButton.Width = dockTight ? 32 : double.NaN;
        NewSetButton.Padding = dockTight ? new Thickness(0) : new Thickness(10, 0, 10, 0);
        SetSortMode.MinWidth = dockTight ? 76 : 96;

        double stackBreakpoint = UiText.IsEnglish ? 640 : 560;
        bool stacked = width > 0 && width < stackBreakpoint;
        if (_isFilterBarStacked == stacked) return;
        _isFilterBarStacked = stacked;

        if (stacked)
        {
            SetFilterBar.RowSpacing = 6;
            Grid.SetRow(SetDirectorySearchBorder, 0);
            Grid.SetColumn(SetDirectorySearchBorder, 0);
            Grid.SetColumnSpan(SetDirectorySearchBorder, 7);

            Grid.SetRow(SetSortMode, 1);
            Grid.SetColumn(SetSortMode, 0);
            SetSortMode.HorizontalAlignment = HorizontalAlignment.Stretch;
            Grid.SetRow(SetRatingButton, 1);
            Grid.SetColumn(SetRatingButton, 1);
            Grid.SetRow(SetRandomButton, 1);
            Grid.SetColumn(SetRandomButton, 2);
            Grid.SetRow(SelectSetRowsButton, 1);
            Grid.SetColumn(SelectSetRowsButton, 3);
            Grid.SetRow(NewSetButton, 1);
            Grid.SetColumn(NewSetButton, 4);
            Grid.SetRow(SetsToolbarTourHost, 1);
            Grid.SetColumn(SetsToolbarTourHost, 5);
        }
        else
        {
            SetFilterBar.RowSpacing = 0;
            Grid.SetRow(SetDirectorySearchBorder, 0);
            Grid.SetColumn(SetDirectorySearchBorder, 0);
            Grid.SetColumnSpan(SetDirectorySearchBorder, 1);

            Grid.SetRow(SetSortMode, 0);
            Grid.SetColumn(SetSortMode, 1);
            SetSortMode.HorizontalAlignment = HorizontalAlignment.Left;
            Grid.SetRow(SetRatingButton, 0);
            Grid.SetColumn(SetRatingButton, 2);
            Grid.SetRow(SetRandomButton, 0);
            Grid.SetColumn(SetRandomButton, 3);
            Grid.SetRow(SelectSetRowsButton, 0);
            Grid.SetColumn(SelectSetRowsButton, 4);
            Grid.SetRow(NewSetButton, 0);
            Grid.SetColumn(NewSetButton, 5);
            Grid.SetRow(SetsToolbarTourHost, 0);
            Grid.SetColumn(SetsToolbarTourHost, 6);
        }
    }

    private async void NewSet_Click(object sender, RoutedEventArgs e)
    {
        try { await NewFolderAsync(null); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"NewSet_Click failed: {ex.Message}");
        }
    }

    private async void NewFolder_Click(object sender, RoutedEventArgs e)
    {
        try { await NewFolderAsync(_folderId); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"NewFolder_Click failed: {ex.Message}");
        }
    }

    private async Task NewFolderAsync(Guid? parent)
    {
        if (_busy || !_loaded || XamlRoot is null) return;
        string? name = await AskNameAsync(parent is null ? UiText.Get("新建壁纸集") : UiText.Get("新建文件夹"), parent);
        if (name is null) return;
        ChangeDirectory(() =>
        {
            Guid id = _store.CreateFolder(parent, name);
            if (parent is null) _folderId = id;
            _onSetsChanged?.Invoke();
        });
    }

    private void RowMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: WallpaperSetRow row } anchor) ShowRowMenu(row, anchor);
    }

    private void Row_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: WallpaperSetRow row } anchor)
        {
            e.Handled = true;
            ShowRowMenu(row, anchor);
        }
    }

    private void ShowRowMenu(WallpaperSetRow row, FrameworkElement anchor)
    {
        if (_busy || row.IsSectionHeader) return;
        var menu = UiFlyouts.CreateMenu();
        var addToPlaylist = new MenuFlyoutSubItem { Text = UiText.Get("加入播放列表"), Icon = new SymbolIcon(Symbol.Add) };
        _populatePlaylistTargets(addToPlaylist.Items, ResolvePlaylistSelection([row]));
        menu.Items.Add(addToPlaylist);
        if (row.Folder is { } folder)
        {
            var folderPlayScope = EvaluatePlayableForFolderOrSmart(folder);
            if (folderPlayScope.Length > 0 && (_onRandomFromSet is not null || _onStartSetSlideshow is not null))
            {
                AddSetPlaybackItems(menu, folder.Name, folderPlayScope, compact: true);
                menu.Items.Add(new MenuFlyoutSeparator());
            }
            if (folder.Kind == WallpaperSetKind.SmartFilter)
            {
                PopulateSmartSetMenuItems(menu, folder);
                menu.ShowAt(anchor);
                return;
            }
            if (_exportSharePack is not null)
            {
                var share = new MenuFlyoutItem { Text = UiText.Get("导出为壁纸分享包…"), Icon = new SymbolIcon(Symbol.Share) };
                ToolTipService.SetToolTip(share, UiText.Get("将此壁纸集及其子文件夹结构导出为分享包。"));
                share.Click += async (_, _) =>
                {
                    if (_busy) return;
                    try { await _exportSharePack(folder); }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        System.Diagnostics.Debug.WriteLine($"Export share pack from set failed: {ex.Message}");
                    }
                };
                menu.Items.Add(share);
            }
            var rename = new MenuFlyoutItem { Text = UiText.Get("重命名"), Icon = new FontIcon { Glyph = "\uE8AC" } };
            ToolTipService.SetToolTip(rename, UiText.Get("更改此壁纸集或文件夹的名称。"));
            rename.Click += async (_, _) =>
            {
                try
                {
                    var name = await AskNameAsync(UiText.Get("重命名"), folder.ParentId, folder);
                    if (name is not null)
                        ChangeDirectory(() =>
                        {
                            _store.RenameFolder(folder.Id, name);
                            _onSetsChanged?.Invoke();
                        });
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    System.Diagnostics.Debug.WriteLine($"Rename set folder failed: {ex.Message}");
                }
            };
            menu.Items.Add(rename);
            if (folder.ParentId is null)
            {
                var pin = new MenuFlyoutItem
                {
                    Text = folder.Pinned ? UiText.Get("取消置顶") : UiText.Get("置顶"),
                    Icon = new FontIcon { Glyph = folder.Pinned ? "\uE77A" : "\uE718" }
                };
                pin.Click += (_, _) => TogglePinSet(folder);
                menu.Items.Add(pin);
            }
            if (folder.ParentId is { } parent)
            {
                menu.Items.Add(MainPage.CreateScopedPinMenuItem(
                    _model,
                    PinnedItemsStore.SetScope(parent),
                    PinnedItemsStore.SetFolderItemKey(folder.Id),
                    folder.Name,
                    afterChange: RefreshDirectory,
                    showUndoToast: (title, msg) => _onUndoableToast?.Invoke(title, msg),
                    showErrorToast: (title, msg) => _onErrorToast?.Invoke(title, msg)));
                menu.Items.Add(MoveAction(row, parent));
            }
            var remove = new MenuFlyoutItem
            {
                Text = folder.ParentId is null ? UiText.Get("删除壁纸集") : UiText.Get("删除文件夹"),
                Icon = new SymbolIcon(Symbol.Delete)
            };
            ToolTipService.SetToolTip(remove, UiText.Get("删除此目录及其子文件夹和壁纸引用。"));
            remove.Click += async (_, _) =>
            {
                try { await RemoveFolderAsync(folder); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    System.Diagnostics.Debug.WriteLine($"Remove set folder failed: {ex.Message}");
                }
            };
            menu.Items.Add(remove);
        }
        else if (_folderId is { } id && row.Item is { } item)
        {
            menu.Items.Add(MainPage.CreateScopedPinMenuItem(
                _model,
                PinnedItemsStore.SetScope(id),
                item.Key,
                row.Title,
                afterChange: RefreshDirectory,
                showUndoToast: (title, msg) => _onUndoableToast?.Invoke(title, msg),
                showErrorToast: (title, msg) => _onErrorToast?.Invoke(title, msg)));
            menu.Items.Add(MoveAction(row, id));
            var remove = new MenuFlyoutItem { Text = UiText.Get("移出此文件夹"), Icon = new SymbolIcon(Symbol.Remove) };
            ToolTipService.SetToolTip(remove, UiText.Get("从当前壁纸集移除这张壁纸的引用。"));
            remove.Click += (_, _) =>
            {
                string beforeJson = _store.SnapshotJson();
                string undoDesc = UiText.Format($"移出壁纸「{row.Title}」");
                ChangeDirectory(() =>
                {
                    _store.RemoveWallpaper(id, item.Key);
                    _onSetsChanged?.Invoke();
                    _model.UndoManager.Push(
                        undoDesc,
                        () => _store.RestoreFromJson(beforeJson),
                        UndoEffects.WallpaperSets);
                    _onUndoableToast?.Invoke(UiText.Get("已移出文件夹"), undoDesc);
                });
            };
            menu.Items.Add(remove);
        }
        menu.ShowAt(anchor);
    }

    private void SelectSetRows_Click(object sender, RoutedEventArgs e) =>
        SetPlaylistSelectionMode(SelectSetRowsButton.IsChecked == true);

    private void SetPlaylistSelectionMode(bool selecting)
    {
        SelectSetRowsButton.IsChecked = selecting;
        SetPlaylistActions.Visibility = selecting ? Visibility.Visible : Visibility.Collapsed;
        SetDirectoryList.IsItemClickEnabled = !selecting;
        SetDirectoryList.SelectionMode = selecting ? ListViewSelectionMode.Multiple : ListViewSelectionMode.None;
        if (_page == Page.Directory && !_folderId.HasValue) RefreshDirectory();
        UpdateMultiSelectBarState();
    }

    private void SetDirectorySelection_Changed(object sender, SelectionChangedEventArgs e) => UpdateMultiSelectBarState();

    private void SelectAllSetRows_Click(object sender, RoutedEventArgs e)
    {
        if (SetDirectoryList.SelectedItems.Count == SetDirectoryList.Items.Count) SetDirectoryList.SelectedItems.Clear();
        else SetDirectoryList.SelectAll();
    }

    private void AddSelectedToPlaylist_Click(object sender, RoutedEventArgs e)
    {
        var selected = SetDirectoryList.SelectedItems.ToHashSet();
        var rows = SetDirectoryList.Items.OfType<WallpaperSetRow>().Where(selected.Contains);
        var menu = UiFlyouts.CreateMenu();
        _populatePlaylistTargets(menu.Items, ResolvePlaylistSelection(rows));
        menu.ShowAt(AddSelectedToPlaylistButton);
    }

    private PlaylistSelection ResolvePlaylistSelection(IEnumerable<WallpaperSetRow> rows)
    {
        var selected = rows.Where(r => !r.IsSectionHeader).ToArray();
        var manualFolders = selected.Select(row => row.Folder).OfType<WallpaperSetFolder>()
            .Where(f => f.Kind == WallpaperSetKind.Manual).Select(f => f.Id);
        var items = _store.WallpapersIn(manualFolders).Concat(selected.Select(row => row.Item).OfType<WallpaperSetItem>());
        var matches = items.DistinctBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
            .Select(item => _library.GetValueOrDefault(item.Key)).ToList();
        foreach (var smart in selected.Select(row => row.Folder).OfType<WallpaperSetFolder>()
            .Where(f => f.Kind == WallpaperSetKind.SmartFilter && f.SmartQuery is not null))
        {
            matches.AddRange(_model.EvaluateSmartSet(smart.SmartQuery!, respectCurrentAgeRatings: true));
        }
        var found = matches.OfType<WallpaperInfo>().DistinctBy(w => w.ProjectJsonPath, StringComparer.OrdinalIgnoreCase).ToArray();
        return new(found, matches.Count(wallpaper => wallpaper is null));
    }

    private MenuFlyoutItem MoveAction(WallpaperSetRow row, Guid from)
    {
        var move = new MenuFlyoutItem { Text = UiText.Get("移到文件夹…"), Icon = new SymbolIcon(Symbol.MoveToFolder) };
        ToolTipService.SetToolTip(move, UiText.Get("选择目标文件夹，移动当前项目。"));
        move.Click += async (_, _) =>
        {
            try { await MoveAsync(row, from); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Move set item failed: {ex.Message}");
            }
        };
        return move;
    }

    private async Task MoveAsync(WallpaperSetRow row, Guid from)
    {
        if (_busy || !_loaded || XamlRoot is null) return;
        var targets = _store.MoveTargets(from, row.Folder?.Id)
            .Select(folder => new MoveTarget(folder.Id, string.Join(" › ", _store.PathTo(folder.Id).Select(node => node.Name))))
            .OrderBy(target => target.Label, StringComparer.CurrentCultureIgnoreCase).ToArray();
        if (targets.Length == 0)
        {
            SetStatus(UiText.Get("先在这个壁纸集中新建其他文件夹。"));
            return;
        }
        var chooser = new ComboBox
        {
            Header = UiText.Get("目标位置"), ItemsSource = targets, DisplayMemberPath = nameof(MoveTarget.Label),
            HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0
        };
        var dialog = SetDialog(UiText.Get("移到文件夹"), chooser, UiText.Get("移动"));
        dialog.IsPrimaryButtonEnabled = false;
        chooser.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = chooser.SelectedItem is MoveTarget;
        if (await TryShowSetDialogAsync(dialog) != ContentDialogResult.Primary || chooser.SelectedItem is not MoveTarget target) return;
        if (row.Folder is { } folder) ChangeDirectory(() =>
        {
            _store.MoveFolder(folder.Id, target.Id);
            _onSetsChanged?.Invoke();
        });
        else if (row.Item is { } item) ChangeDirectory(() =>
        {
            _store.MoveWallpaper(from, target.Id, item.Key);
            _onSetsChanged?.Invoke();
        });
    }

    private async Task RemoveFolderAsync(WallpaperSetFolder folder)
    {
        if (_busy || !_loaded || XamlRoot is null) return;
        bool isSmart = folder.Kind == WallpaperSetKind.SmartFilter;
        string title = isSmart ? UiText.Get("删除智能集") : (folder.ParentId is null ? UiText.Get("删除壁纸集") : UiText.Get("删除文件夹"));
        string body = isSmart
            ? UiText.Format($"将删除智能集「{folder.Name}」，不会影响壁纸文件。")
            : UiText.Format($"将删除「{folder.Name}」及其中的子文件夹和壁纸引用。");
        var dialog = SetDialog(title,
            new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap, LineHeight = 21, IsTextSelectionEnabled = true },
            UiText.Get("删除"), ContentDialogButton.Close);
        if (await TryShowSetDialogAsync(dialog) == ContentDialogResult.Primary)
        {
            string beforeJson = _store.SnapshotJson();
            string undoDesc = isSmart
                ? UiText.Format($"删除智能集「{folder.Name}」")
                : (folder.ParentId is null
                    ? UiText.Format($"删除壁纸集「{folder.Name}」")
                    : UiText.Format($"删除文件夹「{folder.Name}」"));
            ChangeDirectory(() =>
            {
                _store.RemoveFolder(folder.Id);
                _onSetsChanged?.Invoke();
                _model.UndoManager.Push(
                    undoDesc,
                    () => _store.RestoreFromJson(beforeJson),
                    UndoEffects.WallpaperSets);
                _onUndoableToast?.Invoke(UiText.Get("已删除"), undoDesc);
            });
        }
    }

    private async Task<string?> AskNameAsync(string title, Guid? parent, WallpaperSetFolder? folder = null)
    {
        if (_busy || !_loaded || XamlRoot is null) return null;
        var input = new TextBox { Header = UiText.Get("名称"), Text = folder?.Name ?? "", MaxLength = SmartSetQuery.MaxNameLength };
        var error = new TextBlock { Text = UiText.Get("这一层已有同名项目。"), Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap, LineHeight = 21 };
        var content = new StackPanel { Spacing = 6, Children = { input, error } };
        var dialog = SetDialog(title, content, folder is null ? UiText.Get("创建") : UiText.Get("保存"));
        void Validate()
        {
            bool duplicate = _store.NameInUse(parent, input.Text, folder?.Id);
            error.Visibility = duplicate ? Visibility.Visible : Visibility.Collapsed;
            dialog.IsPrimaryButtonEnabled = !duplicate && !string.IsNullOrWhiteSpace(input.Text);
        }
        input.TextChanged += (_, _) => Validate();
        dialog.Opened += (_, _) =>
        {
            input.Focus(FocusState.Programmatic);
            input.SelectAll();
        };
        Validate();
        return await TryShowSetDialogAsync(dialog) == ContentDialogResult.Primary ? input.Text.Trim() : null;
    }

    private async Task<ContentDialogResult?> TryShowSetDialogAsync(ContentDialog dialog)
    {
        if (_busy || XamlRoot is null) return null;
        _busy = true;
        ContentDialogResult? result = null;
        bool reloadedDuringDialog = false;
        try
        {
            result = await dialog.ShowAsync();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine($"WallpaperSetsView dialog skipped: {ex.Message}");
        }
        finally
        {
            _busy = false;
            if (_pendingReloadFromDisk)
            {
                _pendingReloadFromDisk = false;
                reloadedDuringDialog = true;
                if (!_isDisposed && !_isUnloaded && !App.Current.IsExiting)
                    ReloadFromDisk();
            }
        }
        return reloadedDuringDialog ? null : result;
    }

    private ContentDialog SetDialog(string title, FrameworkElement content, string primary,
        ContentDialogButton defaultButton = ContentDialogButton.Primary)
    {
        var dialog = new ContentDialog
        {
            Title = title, Content = content, XamlRoot = XamlRoot, PrimaryButtonText = primary,
            CloseButtonText = UiText.Get("取消"), DefaultButton = defaultButton,
            RequestedTheme = ThemeService.Active.Mode
        };
        if (XamlRoot is { } root && root.Size.Width < 360)
        {
            dialog.Resources["ContentDialogMinWidth"] = Math.Max(210, root.Size.Width - 12);
            dialog.Resources["ContentDialogPadding"] = new Thickness(12);
        }
        return dialog;
    }

    private void ChangeDirectory(Action change, string? status = null)
    {
        try
        {
            change();
            ShowPage(Page.Directory, status);
        }
        catch (Exception error) when (IsSetError(error))
        {
            SetStatus(UiText.Format($"无法保存壁纸集。{error.Message}"));
        }
    }

    private void PickWallpapers_Click(object sender, RoutedEventArgs e)
    {
        if (_folderId is null || _model.IsLoading) return;
        _picked.Clear();
        SetPickerSearch.Text = "";
        ShowPage(Page.Pick);
        RefreshPicker();
        SetPickerSearch.Focus(FocusState.Programmatic);
    }

    private void PickerSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_page == Page.Pick) RefreshPicker();
    }

    private void RefreshPicker()
    {
        if (_folderId is not { } id) return;
        var existing = _store.Get(id).Wallpapers.Select(item => item.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = _library.Where(pair => !existing.Contains(pair.Key) && _model.MatchesContentRating(pair.Value))
            .Select(pair => pair.Value);
        var rows = _model.SearchWallpaperSetLibrary(candidates, SetPickerSearch.Text)
            .Select(wallpaper => new WallpaperSetRow(MainViewModel.ToWallpaperSetItem(wallpaper), wallpaper)).ToArray();

        _updatingPicker = true;
        try
        {
            SetWallpaperPicker.ItemsSource = rows;
            int start = 0;
            while (start < rows.Length)
            {
                if (!_picked.Contains(rows[start].Item!.Key))
                {
                    start++;
                    continue;
                }
                int end = start + 1;
                while (end < rows.Length && _picked.Contains(rows[end].Item!.Key)) end++;
                SetWallpaperPicker.SelectRange(new Microsoft.UI.Xaml.Data.ItemIndexRange(start, (uint)(end - start)));
                start = end;
            }
        }
        finally { _updatingPicker = false; }
        PickerEmpty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        PickerEmpty.Text = SetPickerSearch.Text.Trim().Length == 0 ? UiText.Get("当前没有可加入的壁纸。") : UiText.Get("没有匹配的壁纸。");
        UpdatePickerActions();
    }

    private void Picker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingPicker) return;
        foreach (var row in e.RemovedItems.OfType<WallpaperSetRow>()) _picked.Remove(row.Item!.Key);
        foreach (var row in e.AddedItems.OfType<WallpaperSetRow>()) _picked.Add(row.Item!.Key);
        UpdatePickerActions();
    }

    private void SelectPickerResults_Click(object sender, RoutedEventArgs e)
    {
        if (SetWallpaperPicker.SelectedItems.Count == SetWallpaperPicker.Items.Count)
            SetWallpaperPicker.SelectedItems.Clear();
        else
            SetWallpaperPicker.SelectAll();
    }

    private void UpdatePickerActions()
    {
        if (_page != Page.Pick) return;
        PickedCount.Text = UiText.Format($"已选 {_picked.Count:N0} 张");
        AddPickedButton.Content = _picked.Count == 0 ? UiText.Get("加入当前文件夹") : UiText.Format($"加入 {_picked.Count:N0} 张");
        AddPickedButton.IsEnabled = _picked.Count > 0;
        SelectPickerResultsButton.IsEnabled = SetWallpaperPicker.Items.Count > 0;
        bool allSelected = SetWallpaperPicker.Items.Count > 0
            && SetWallpaperPicker.SelectedItems.Count == SetWallpaperPicker.Items.Count;
        SelectPickerResultsButton.Content = allSelected ? UiText.Get("清除结果选择") : UiText.Get("全选结果");
        ToolTipService.SetToolTip(SelectPickerResultsButton,
            allSelected ? UiText.Get("取消选中当前搜索结果里的壁纸。") : UiText.Get("选中当前搜索结果里的全部壁纸。"));
    }

    private void AddPicked_Click(object sender, RoutedEventArgs e)
    {
        if (_folderId is not { } id || _picked.Count == 0) return;
        try
        {
            int count = _store.AddWallpapers(id, _picked.Select(key => _library.GetValueOrDefault(key))
                .OfType<WallpaperInfo>().Select(MainViewModel.ToWallpaperSetItem));
            _picked.Clear();
            _onSetsChanged?.Invoke();
            ShowPage(Page.Directory, UiText.Format($"已加入 {count:N0} 张壁纸。"));
        }
        catch (Exception error) when (IsSetError(error))
        {
            SetStatus(UiText.Format($"无法加入壁纸。{error.Message}"));
        }
    }

    private void SetStatus(string? text)
    {
        SetStatusText.Text = text ?? "";
        SetStatusText.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateSetsBottomScrimVisibility();
    }

    private void Sets_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => e.Handled = true;

    private static bool IsSetError(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or InvalidDataException;
}
