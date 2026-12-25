using System.IO;
using System.Net.Http;
using System.Text.Json;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using WallArchivist.Classification;
using WallArchivist.Services;
using WallArchivist.ViewModels;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private sealed record FacetChoice(FacetKind Kind)
    {
        public override string ToString() => UiText.Format($"按{FacetName(Kind)}");
    }

    private sealed record DirectoryView(WallpaperGalleryEntry[] Entries, int FolderCount)
    {
        public int DirectWallpaperCount => Entries.Length - FolderCount;
    }

    private readonly ClassificationFolderPath _folderPath = new();
    private readonly List<SavedGalleryFolder[]> _folderHistory = [];
    private int _folderHistoryIndex = -1;
    private bool _navigatingHistory;
    private bool _canNavigateFolderBack => _folderHistoryIndex > 0;
    private bool _canNavigateFolderForward => _folderHistoryIndex >= 0 && _folderHistoryIndex + 1 < _folderHistory.Count;
    private readonly FacetChoice[] _folderGroupings =
        ClassificationFolderPath.RegularDimensions
            .Concat(ClassificationFolderPath.VisualDimensions)
            .Select(kind => new FacetChoice(kind))
            .ToArray();
    private CancellationTokenSource? _workshopLookup;
    private bool _editingClassification;
    private bool _showFolderWallpapers;
    private bool _updatingFolderNavigation;
    private bool _galleryRefreshQueued;

    private bool IsShowingClassificationFolders => ClassificationPanel.Visibility == Visibility.Visible
        && _folderPath.Grouping is not null && !_showFolderWallpapers && ViewModel.WorkshopFavoriteFilter is null;

    private (WallpaperDisplayContext Context, IReadOnlyList<FacetKey> Filters) CurrentDisplayPrefixContext(bool hasDirectoryView)
    {
        bool inClassification = !_showingPendingReviews && !ViewModel.GeneralSceneryOnly
            && ClassificationPanel.Visibility == Visibility.Visible;
        if (!inClassification)
            return (WallpaperDisplayContext.FlatView, []);
        var filters = _folderPath.Filters;
        if (filters.Any(filter => filter.Kind == FacetKind.Character))
            return (WallpaperDisplayContext.InsideCharacterFolder, filters);
        if (filters.Length > 0)
            return (WallpaperDisplayContext.WorkSingle, filters);
        return hasDirectoryView && !_showFolderWallpapers
            ? (WallpaperDisplayContext.RootSingle, filters)
            : (WallpaperDisplayContext.FlatView, []);
    }

    internal static string FacetName(FacetKind kind) => kind switch
    {
        FacetKind.Work => UiText.Get("作品"),
        FacetKind.Character => UiText.Get("角色"),
        FacetKind.Author => UiText.Get("工坊作者"),
        FacetKind.Type => UiText.Get("壁纸类型"),
        FacetKind.Scenery => UiText.Get("景色主题"),
        FacetKind.WorkshopTag => UiText.Get("工坊原标签"),
        FacetKind.Preference => UiText.Get("原有喜好"),
        FacetKind.TitleKeyword => UiText.Get("标题关键词"),
        FacetKind.Custom => UiText.Get("自定义标签"),
        FacetKind.ColorTone => UiText.Get("视觉色调"),
        FacetKind.Brightness => UiText.Get("明暗度"),
        FacetKind.Complexity => UiText.Get("画面繁简"),
        FacetKind.StyleScale => UiText.Get("画风"),
        FacetKind.Rating => UiText.Get("分级"),
        _ => kind.ToString()
    };

    private void ClassificationToggle_Click(object sender, RoutedEventArgs e)
    {
        OpenLibrary(true);
    }

    private void MissingCharacterToggle_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.MissingCharacterOnly = MissingCharacterToggle.IsChecked == true;
        UpdateUI(resetScroll: true);
    }

    private void UnclassifiedOnlyToggle_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.UnclassifiedOnly = UnclassifiedOnlyToggle.IsChecked == true;
        UpdateUI(resetScroll: true);
    }

    private void ThemeCachedOnlyToggle_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ThemeCachedOnly = ThemeCachedOnlyToggle.IsChecked == true;
        UpdateUI(resetScroll: true);
    }

    private async void WorkshopFavoritesToggle_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            bool wantOn = WorkshopFavoritesToggle.IsChecked == true;
            AgeRatingFlyout.Hide();
            if (!wantOn)
            {
                ViewModel.SetWorkshopFavoriteFilter(null);
                UpdateUI(resetScroll: true);
                return;
            }
            await LoadWorkshopFavoritesAsync(requireBatchMode: false);
            WorkshopFavoritesToggle.IsChecked = ViewModel.WorkshopFavoriteFilter is not null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"WorkshopFavoritesToggle_Click failed: {ex.Message}");
            ShowToastNotification(UiText.Get("无法读取我的收藏"), ex.Message);
        }
    }

    private void SetClassificationPanelOpen(bool open)
    {
        ClassificationToggle.IsChecked = open;
        ClassificationPanel.Visibility = open && !ViewModel.GeneralSceneryOnly ? Visibility.Visible : Visibility.Collapsed;
        var themes = ThemeService.Active;
        RefreshFolderChromeWash(themes);
        ApplyFolderChromeReadability(themes);
        GoToClassificationFolder(0);
    }

    private static string ShortDimensionLabel(FacetKind kind) => kind switch
    {
        FacetKind.ColorTone => UiText.Get("色调"),
        FacetKind.Brightness => UiText.Get("明暗"),
        _ => FacetName(kind)
    };

    private void ClassificationKindFlyout_Opening(object sender, object e)
    {
        PopulateDimensionColumn(ClassificationRegularColumn, UiText.Get("常规维度"), ClassificationFolderPath.RegularDimensions);
        PopulateDimensionColumn(ClassificationVisualColumn, UiText.Get("视觉维度"), ClassificationFolderPath.VisualDimensions);
    }

    private void PopulateDimensionColumn(StackPanel column, string heading, IReadOnlyList<FacetKind> kinds)
    {
        column.Children.Clear();
        var secondary = ThemeService.Brush("TextSecondaryBrush");
        var primaryText = ThemeService.Brush("TextPrimaryBrush");
        var accent = ThemeService.Brush("PrimaryBrush");
        var selectionBg = ThemeService.Brush("SelectionBrush");
        var transparent = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
        var current = _folderPath.Grouping;

        column.Children.Add(new TextBlock
        {
            Text = heading,
            FontSize = 11.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = secondary,
            Margin = new Thickness(8, 2, 8, 4)
        });

        foreach (var kind in kinds)
        {
            bool selected = current == kind;
            bool enabled = _folderPath.CanGroupBy(kind);
            var row = new Grid { ColumnSpacing = 6 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var bar = new Border
            {
                Width = 3,
                Height = 14,
                CornerRadius = new CornerRadius(2),
                Background = selected ? accent : transparent,
                VerticalAlignment = VerticalAlignment.Center
            };
            var label = new TextBlock
            {
                Text = ShortDimensionLabel(kind),
                FontSize = 12.5,
                FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                Foreground = selected ? accent : primaryText,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(label, 1);
            row.Children.Add(bar);
            row.Children.Add(label);

            if (selected)
            {
                var check = new FontIcon
                {
                    Glyph = "\uE73E",
                    FontSize = 11,
                    Foreground = accent,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(check, 2);
                row.Children.Add(check);
            }

            var btn = new Button
            {
                Content = row,
                Height = 30,
                Padding = new Thickness(6, 0, 8, 0),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = selected ? selectionBg : transparent,
                IsEnabled = enabled,
                Opacity = enabled ? 1.0 : 0.42
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(btn, UiText.Format($"按{FacetName(kind)}"));
            var captured = kind;
            btn.Click += (_, _) =>
            {
                ClassificationKindFlyout.Hide();
                if (_updatingFolderNavigation || _folderPath.Grouping == captured) return;
                ApplyClassificationGrouping(captured);
            };
            column.Children.Add(btn);
        }
    }

    private void ApplyClassificationGrouping(FacetKind kind)
    {
        if (!_folderPath.TrySetGrouping(kind))
        {
            UpdateClassificationNavigation();
            return;
        }
        try { ViewModel.SaveClassificationGrouping(_folderPath.Depth, kind); }
        catch (Exception ex) when (IsClassificationError(ex)) { ShowClassificationNotice(UiText.Format($"分组方式保存失败。{ex.Message}")); }
        _showFolderWallpapers = false;
        if (_tagOrganizer.IsActive) _tagOrganizer.ClearPendingRemovals();
        UpdateClassificationNavigation();
        UpdateUI(resetScroll: true);
    }

    private void ClassificationFolderSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_updatingFolderNavigation && !_applyingSavedGalleryView && IsShowingClassificationFolders)
            UpdateUI(resetScroll: true);
    }

    private void OpenClassificationFolder(FacetOption folder)
    {
        if (IsShowingClassificationFolders && _folderPath.TryOpen(folder))
        {
            MarkFirstRunUserInteracted();
            if (_tagOrganizer.IsActive) _tagOrganizer.ClearPendingRemovals();
            ApplyClassificationFolder();
        }
    }

    private void ClassificationUp_Click(object sender, RoutedEventArgs e)
    {
        if (_folderPath.Depth > 0) GoToClassificationFolder(_folderPath.Depth - 1);
    }

    private void ClassificationBreadcrumb_ItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs e)
    {
        if (e.Index >= 0 && e.Index < _folderPath.Depth) GoToClassificationFolder(e.Index);
    }

    private void ClassificationShowWallpapers_Click(object sender, RoutedEventArgs e)
    {
        _showFolderWallpapers = !_showFolderWallpapers;
        if (_tagOrganizer.IsActive) _tagOrganizer.ClearPendingRemovals();
        UpdateUI(resetScroll: true);
    }

    private void ClassificationJumpToWallpapers_Click(object sender, RoutedEventArgs e)
    {
        var firstWallpaper = WallpaperList.Items.OfType<WallpaperGalleryEntry>().FirstOrDefault(entry => entry.Folder is null);
        if (firstWallpaper is not null) WallpaperList.ScrollIntoView(firstWallpaper, ScrollIntoViewAlignment.Leading);
    }

    private void ClassificationToolbar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double width = e.NewSize.Width;
        if (width <= 0 || width == e.PreviousSize.Width) return;
        UpdateFolderLayout(width);
    }

    private void UpdateClassificationViewCaption()
    {
        bool showingFolders = ClassificationFolderSearch.Visibility == Visibility.Visible;
        string caption = showingFolders ? UiText.Get("本类壁纸") : UiText.Get("返回分类");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ClassificationShowWallpapers, caption);
        ClassificationShowWallpapers.Content = ClassificationToolbar.ActualWidth is > 0 and < 430 && UiText.IsEnglish
            ? (showingFolders ? "Items" : "Folders") : caption;
    }

    private void ClassificationNavigation_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => e.Handled = true;

    private void GoToClassificationFolder(int depth)
    {
        if (_tagOrganizer.IsActive) _tagOrganizer.ClearPendingRemovals();
        _folderPath.GoTo(depth);
        ApplyClassificationFolder();
    }

    internal SavedGalleryFolder[] ResolveRestorableClassificationFolders(IEnumerable<SavedGalleryFolder>? savedFolders)
    {
        var savedList = savedFolders as IReadOnlyCollection<SavedGalleryFolder> ?? savedFolders?.ToArray();
        var hidden = ViewModel.HiddenClassificationFolders.Select(h => h.Key).ToHashSet();
        if (!ViewModel.ShowTopicWorksInWorkView && savedList is not null)
        {
            foreach (var folder in savedList)
            {
                if (folder is not null && ClassificationDirectorySettings.IsGenericTopicWork(folder.Key))
                    hidden.Add(folder.Key);
            }
        }
        var validated = SessionStateStore.ResolveValidFolderBreadcrumbs(
            savedList,
            path => ViewModel.AllLibraryWallpapersInFolder(path).Length > 0,
            hidden);

        if (validated.Length == 0 || ViewModel.CurrentClassificationIndex is not { } index)
            return validated;

        // Refresh breadcrumb display names in case a work or character was renamed since last session.
        var refreshed = new SavedGalleryFolder[validated.Length];
        var tagNames = index.EditableTags().ToDictionary(tag => tag.Key, tag => tag.NameInWork ?? tag.Name);
        for (int i = 0; i < validated.Length; i++)
        {
            var folder = validated[i];
            string displayName = tagNames.TryGetValue(folder.Key, out var liveName) && !string.IsNullOrWhiteSpace(liveName)
                ? liveName
                : folder.Name;
            refreshed[i] = new SavedGalleryFolder(folder.Key, displayName);
        }
        return refreshed;
    }

    private void ApplyClassificationFolder()
    {
        _showFolderWallpapers = false;
        RecordFolderHistory();
        ViewModel.SetClassificationFilters(_folderPath.Filters);
        UpdateClassificationNavigation();
        UpdateUI(resetScroll: true);
    }

    private void RecordFolderHistory()
    {
        if (_navigatingHistory) return;
        var snapshot = _folderPath.Folders.Select(f => new SavedGalleryFolder(f.Key, f.Name)).ToArray();
        if (_folderHistoryIndex >= 0 && _folderHistoryIndex < _folderHistory.Count
            && _folderHistory[_folderHistoryIndex].SequenceEqual(snapshot))
            return;
        if (_folderHistoryIndex + 1 < _folderHistory.Count)
            _folderHistory.RemoveRange(_folderHistoryIndex + 1, _folderHistory.Count - _folderHistoryIndex - 1);
        _folderHistory.Add(snapshot);
        if (_folderHistory.Count > 32)
            _folderHistory.RemoveAt(0);
        _folderHistoryIndex = _folderHistory.Count - 1;
    }

    private void NavigateFolderHistory(int delta)
    {
        int next = _folderHistoryIndex + delta;
        if (next < 0 || next >= _folderHistory.Count) return;

        var current = _folderPath.Folders.Select(f => new SavedGalleryFolder(f.Key, f.Name)).ToArray();
        SavedGalleryFolder[]? target = null;
        int targetIndex = next;
        while (next >= 0 && next < _folderHistory.Count)
        {
            var validated = ResolveRestorableClassificationFolders(_folderHistory[next]);
            _folderHistory[next] = validated;
            target = validated;
            targetIndex = next;
            if (!validated.SequenceEqual(current)) break;
            next += delta;
        }
        if (target is null) return;

        _navigatingHistory = true;
        try
        {
            _folderHistoryIndex = targetIndex;
            _folderPath.RestoreFolders(target);
            ApplyClassificationFolder();
        }
        finally { _navigatingHistory = false; }
    }

    private void UpdateClassificationNavigation()
    {
        _updatingFolderNavigation = true;
        try
        {
            ClassificationBreadcrumb.ItemsSource = new[] { UiText.Get("壁纸库") }.Concat(_folderPath.Folders.Select(folder => folder.Name)).ToArray();
            var grouping = _folderPath.Grouping;
            ClassificationKindLabel.Text = grouping is { } active
                ? UiText.Format($"按{FacetName(active)}")
                : UiText.Get("分组方式");
            ClassificationFolderSearch.Text = "";
        }
        finally { _updatingFolderNavigation = false; }
    }

    private DirectoryView? RefreshClassificationBrowser()
    {
        ToolTipService.SetToolTip(MissingCharacterToggle, ViewModel.MissingCharacterOnly
            ? UiText.Get("关闭角色标签筛选，显示当前范围内的所有壁纸。")
            : UiText.Get("筛出已有作品标签、缺少角色标签的壁纸。进入作品文件夹后，只检查该作品的角色。"));
        var grouping = _folderPath.Grouping;
        var query = ClassificationFolderSearch.Text;
        bool showFolderViewToggle = grouping is not null;
        DirectoryView? directory = null;
        if (!ViewModel.IsLoading && IsShowingClassificationFolders && grouping is { } kind)
        {
            var scope = ViewModel.Wallpapers.Where(wallpaper => wallpaper.ProjectJsonPath is not null)
                .DistinctBy(wallpaper => wallpaper.ProjectJsonPath, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            bool IsInFolder(WallpaperInfo wallpaper, IReadOnlySet<FacetKey> keys) =>
                ViewModel.IsInClassificationFolder(wallpaper, kind, keys);
            var covers = ThemeService.Active.Current.CanRotate && ThemeService.Active.Animations ? new FolderCoverRotation(ThemeService.Active.Current) : null;
            var visibleOptions = ClassificationDirectorySettings.ApplyTopicWorkView(
                ViewModel.ClassificationFolderOptions(kind, query, scope, rotation: covers),
                kind, ViewModel.ShowTopicWorksInWorkView);
            var contents = new ClassificationFolderContents(visibleOptions,
                _folderPath.Depth > 0 ? scope : null, IsInFolder);
            bool searching = !string.IsNullOrWhiteSpace(query);
            if (VisualStyleTaxonomy.IsVisualFacet(kind) && ViewModel.VisualStyleIndexedCount == 0)
            {
                directory = new DirectoryView([], 0);
            }
            else if (contents.Folders.Length > 0 || contents.Singles.Count > 0 || contents.HasFlattenedFolders || searching)
            {
                var byPath = scope.ToDictionary(wallpaper => wallpaper.ProjectJsonPath!, StringComparer.OrdinalIgnoreCase);
                var folderEntries = contents.Folders.Select(folder => new WallpaperGalleryEntry(
                    folder.CoverWallpaperKey is { } path ? byPath.GetValueOrDefault(path) : null, folder,
                    DiskSizeLabel: ViewModel.FormatFolderDiskSizeLabel(folder),
                    SortBadge: ViewModel.FormatFolderSortBadge(folder),
                    Covers: covers?.For(folder.Key)));
                var (prefixContext, prefixFilters) = CurrentDisplayPrefixContext(hasDirectoryView: true);
                var uniformTags = ViewModel.UniformClassificationTags(scope);
                var folderNames = _folderPath.Folders.Select(folder => folder.Name).ToArray();
                var wallpaperEntries = contents.DirectWallpapers(ViewModel.Wallpapers, includeUngrouped: !searching, IsInFolder)
                    .Select(entry => new WallpaperGalleryEntry(entry.Wallpaper, SingleCategories: entry.SingleCategories,
                        DisplayTitle: ViewModel.FormatGalleryWallpaperTitle(entry.Wallpaper, prefixContext, prefixFilters, uniformTags, folderNames),
                        DiskSizeLabel: ViewModel.FormatWallpaperDiskSizeLabel(entry.Wallpaper),
                        SortBadge: ViewModel.FormatWallpaperSizeBadge(entry.Wallpaper)));
                directory = new DirectoryView([.. folderEntries, .. wallpaperEntries], contents.Folders.Length);
            }
            else
                showFolderViewToggle = false;
        }

        bool canNavigate = !ViewModel.IsLoading && !_isBatchMode;
        ClassificationUp.IsEnabled = canNavigate && _folderPath.Depth > 0;
        ClassificationBreadcrumb.IsEnabled = canNavigate;
        ClassificationKind.IsEnabled = canNavigate && _folderGroupings.Any(choice => _folderPath.CanGroupBy(choice.Kind));
        ClassificationFolderSearch.Visibility = directory is not null ? Visibility.Visible : Visibility.Collapsed;
        ClassificationAttachedDivider.Visibility = ClassificationFolderSearch.Visibility;
        UpdateFolderLayout(ClassificationToolbar.ActualWidth);
        ClassificationShowWallpapers.IsEnabled = !ViewModel.IsLoading && ViewModel.WorkshopFavoriteFilter is null;
        ClassificationShowWallpapers.Visibility = _folderPath.Depth > 0 && showFolderViewToggle ? Visibility.Visible : Visibility.Collapsed;
        UpdateClassificationViewCaption();
        ToolTipService.SetToolTip(ClassificationShowWallpapers, directory is not null
            ? UiText.Get("直接浏览当前范围的所有壁纸，包括子分类里的壁纸。") : UiText.Get("按当前分组方式返回分类文件夹。"));
        ClassificationRestoreHiddenAction.IsEnabled = canNavigate && ViewModel.HiddenClassificationFolders.Count > 0;
        ClassificationShowTopicWorksAction.IsChecked = ViewModel.ShowTopicWorksInWorkView;
        ClassificationShowTopicWorksAction.IsEnabled = canNavigate;
        FolderTotal.Text = directory is { FolderCount: > 0 } ? directory.FolderCount.ToString("N0") : "";
        bool canJump = directory is { FolderCount: > 0, DirectWallpaperCount: > 0 };
        ClassificationJumpToWallpapers.Visibility = canJump ? Visibility.Visible : Visibility.Collapsed;
        _directCount = canJump ? directory!.DirectWallpaperCount : 0;
        UpdateJumpLabel(ClassificationToolbar.ActualWidth);
        long scopeBytes = ViewModel.IsLoading ? 0 : ViewModel.TotalDiskSizeOf(ViewModel.Wallpapers);
        string sizeSuffix = scopeBytes > 0 ? $" · {WallpaperDiskSize.FormatCompact(scopeBytes)}" : "";
        _folderSummary = ViewModel.IsLoading
            ? UiText.Get("正在读取壁纸库…")
            : directory is { FolderCount: > 0 } ? UiText.Format($"{directory.FolderCount:N0} 个文件夹 · 共 {ViewModel.Wallpapers.Count:N0} 张") + sizeSuffix
            : directory is not null ? UiText.Format($"本层 {directory.DirectWallpaperCount:N0} 张 · 共 {ViewModel.Wallpapers.Count:N0} 张") + sizeSuffix
            : UiText.Format($"本层 {ViewModel.Wallpapers.Count:N0} 张壁纸") + sizeSuffix;
        _compactSummary = ViewModel.IsLoading ? UiText.Get("正在读取…")
            : UiText.Format($"{ViewModel.Wallpapers.Count:N0} 张") + sizeSuffix;
        // Collapsed sticky header: count only; folder totals and disk size stay in the tooltip.
        _collapsedSummary = ViewModel.IsLoading ? UiText.Get("正在读取…")
            : UiText.Format($"{ViewModel.Wallpapers.Count:N0} 张");
        ToolTipService.SetToolTip(LibraryCaption, _folderSummary);
        if (ClassificationNoticeRow.Visibility == Visibility.Collapsed && ViewModel.ClassificationNotice is { } notice)
            ShowClassificationNotice(notice);
        return directory;
    }

    private void Gallery_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (_isBatchMode || _tagOrganizer.IsActive || e.OriginalSource is not DependencyObject source
            || FindParentOfType<GridViewItem>(source) is not { Content: WallpaperGalleryEntry entry } container)
            return;

        MenuFlyout menu;
        if (entry.Folder is { } folder)
        {
            menu = UiFlyouts.CreateMenu();
            var open = new MenuFlyoutItem { Text = UiText.Get("打开文件夹"), Icon = new SymbolIcon(Symbol.Folder) };
            open.Click += (_, _) => OpenClassificationFolder(folder);
            menu.Items.Add(open);
            if (CurrentGalleryPinScope() is { } folderPinScope)
            {
                menu.Items.Add(CreateScopedPinMenuItem(
                    ViewModel,
                    folderPinScope,
                    PinnedItemsStore.FolderItemKey(folder.Key),
                    folder.Name,
                    afterChange: () => UpdateUI(),
                    showUndoToast: ShowBatchUndoToast,
                    showErrorToast: (title, msg) => ShowToastNotification(title, msg)));
            }
            var addToPlaylist = new MenuFlyoutSubItem { Text = UiText.Get("加入播放列表"), Icon = new SymbolIcon(Symbol.Add) };
            PopulatePlaylistTargets(addToPlaylist.Items, ResolveGalleryPlaylistSelection([entry]));
            menu.Items.Add(addToPlaylist);
            var parentPath = _folderPath.Filters;
            menu.Items.Add(CreateFolderNamingAction([.. parentPath, folder.Key], folder.Name));
            var exportShareFolder = new MenuFlyoutItem { Text = UiText.Get("导出此分类为分享包…"), Icon = new SymbolIcon(Symbol.Share) };
            ToolTipService.SetToolTip(exportShareFolder, UiText.Get("将此文件夹内的壁纸及分类规则导出为分享包。"));
            FacetKey[] folderScopePath = [.. parentPath, folder.Key];
            exportShareFolder.Click += async (_, _) =>
            {
                try
                {
                    var members = ViewModel.AllLibraryWallpapersInFolder(folderScopePath);
                    await OpenSharePackExportAsync(members, folder.Name);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    ShowToastNotification(UiText.Get("导出失败"), ex.Message);
                }
            };
            menu.Items.Add(exportShareFolder);
            if (ClassificationRules.CanEditCategory(folder.Key))
            {
                var renameFolder = new MenuFlyoutItem { Text = UiText.Get("重命名此分类…"), Icon = new SymbolIcon(Symbol.Edit) };
                ToolTipService.SetToolTip(renameFolder, UiText.Get("修改这个作品或角色文件夹的名称并保存到分类规则。"));
                renameFolder.Click += async (_, _) =>
                {
                    try { await RenameClassificationFolderAsync(folder); }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        ShowClassificationNotice(UiText.Format($"重命名分类失败。{ex.Message}"));
                    }
                };
                menu.Items.Add(renameFolder);

                var mergeFolder = new MenuFlyoutItem { Text = UiText.Get("合并到其他分类…"), Icon = new SymbolIcon(Symbol.Switch) };
                ToolTipService.SetToolTip(mergeFolder, UiText.Get("把这个文件夹里的壁纸和别名合并到另一个同级分类中。"));
                mergeFolder.Click += async (_, _) =>
                {
                    try { await MergeClassificationFolderAsync(folder); }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        ShowClassificationNotice(UiText.Format($"合并分类失败。{ex.Message}"));
                    }
                };
                menu.Items.Add(mergeFolder);
            }
            if (parentPath.Length > 0 && ((container.ContentTemplateRoot as WallpaperItem)?.Cover ?? entry.Wallpaper) is { } cover
                && CreateFolderCoverAction(parentPath, _folderPath.Folders[^1].Name, cover, setParentCover: true) is { } parentCover)
                menu.Items.Add(parentCover);
            if (CreateFolderCoverAction([.. parentPath, folder.Key], folder.Name) is { } resetCover)
                menu.Items.Add(resetCover);
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(CreateFolderAction(folder, includeName: false));
        }
        else if (entry.Wallpaper is { } wallpaper && container.ContentTemplateRoot is WallpaperItem card)
        {
            var coverAction = _showingPendingReviews || _folderPath.Depth == 0 ? null
                : CreateFolderCoverAction(_folderPath.Filters, _folderPath.Folders[^1].Name, wallpaper);
            var playlistSubmenu = new MenuFlyoutSubItem { Text = UiText.Get("加入播放列表"), Icon = new SymbolIcon(Symbol.Add) };
            PopulatePlaylistTargets(playlistSubmenu.Items, new PlaylistSelection([wallpaper]));
            menu = card.CreateWallpaperMenu(wallpaper, CreateSingletonActions(entry.SingleCategories),
                coverAction, CreateUnsubscribeAction(wallpaper), CreateWallpaperNamingAction(wallpaper), playlistSubmenu);
            if (wallpaper.ProjectJsonPath is { Length: > 0 })
            {
                var theme = new MenuFlyoutItem { Text = UiText.Get("用作应用主题…"), Icon = new FontIcon { Glyph = "\uE790" } };
                ToolTipService.SetToolTip(theme, UiText.Get("从壁纸本体提取高清画面。场景和网页会短暂运行，可能有声音。"));
                theme.Click += async (_, _) =>
                {
                    try { await EditAppearanceAsync(wallpaper); }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        System.Diagnostics.Debug.WriteLine($"EditAppearanceAsync failed: {ex.Message}");
                    }
                };
                int insertAt = Math.Min(1, menu.Items.Count);
                menu.Items.Insert(insertAt, theme);
                var crop = new MenuFlyoutItem { Text = UiText.Get("裁剪为应用主题…"), Icon = new FontIcon { Glyph = "\uE7A8" } };
                ToolTipService.SetToolTip(crop, UiText.Get("打开大窗口，在完整原图上分别裁剪侧栏背景与顶栏横幅。"));
                crop.Click += async (_, _) =>
                {
                    try { await EditAppearanceAsync(wallpaper, openCropper: true); }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        System.Diagnostics.Debug.WriteLine($"EditAppearanceAsync(cropper) failed: {ex.Message}");
                    }
                };
                menu.Items.Insert(++insertAt, crop);

                if (CreateClearThemeCacheMenuItem(wallpaper) is { } clearCacheItem)
                    menu.Items.Insert(++insertAt, clearCacheItem);

                menu.Items.Insert(insertAt + 1, CreateHdExportMenuItem(wallpaper));
            }
            if (CurrentGalleryPinScope() is { } wallPinScope && PinnedItemsStore.WallpaperItemKey(wallpaper) is { } wallPinKey)
            {
                var pinItem = CreateScopedPinMenuItem(
                    ViewModel,
                    wallPinScope,
                    wallPinKey,
                    entry.Name,
                    afterChange: () => UpdateUI(),
                    showUndoToast: ShowBatchUndoToast,
                    showErrorToast: (title, msg) => ShowToastNotification(title, msg));
                int pinInsertAt = menu.Items.Count;
                for (int i = 0; i < menu.Items.Count; i++)
                {
                    if (menu.Items[i] is MenuFlyoutSeparator)
                    {
                        pinInsertAt = i;
                        break;
                    }
                }
                menu.Items.Insert(pinInsertAt, pinItem);
            }
            if (_showingPendingReviews)
            {
                var review = new MenuFlyoutItem { Text = UiText.Get("确认标签…"), IsEnabled = ViewModel.CanReviewClassification };
                ToolTipService.SetToolTip(review, UiText.Get("查看分类依据，修改或确认这张壁纸的标签。"));
                review.Click += async (_, _) =>
                {
                    try { await OpenWallpaperReviewAsync(wallpaper); }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        System.Diagnostics.Debug.WriteLine($"OpenWallpaperReviewAsync failed: {ex.Message}");
                    }
                };
                menu.Items.Insert(0, review);
            }
        }
        else return;

        if (menu.Items.Count == 0) return;
        if (e.TryGetPosition(container, out var position)) menu.ShowAt(container, position);
        else menu.ShowAt(container);
        e.Handled = true;
    }

    private MenuFlyoutItem? CreateFolderCoverAction(FacetKey[] path, string name, WallpaperInfo? wallpaper = null,
        bool setParentCover = false)
    {
        string? identity = wallpaper is null ? null : ClassificationFolderCover.IdentityOf(wallpaper);
        if (wallpaper is not null && (string.IsNullOrEmpty(wallpaper.PreviewPath) || identity is null)) return null;
        string? saved = ViewModel.ClassificationCoverFor(path);
        if (identity is null && saved is null) return null;

        bool sameCover = string.Equals(identity, saved, StringComparison.OrdinalIgnoreCase);
        bool reset = identity is null || (sameCover && !setParentCover);
        var action = new MenuFlyoutItem
        {
            Text = reset ? UiText.Get("恢复自动封面") : UiText.Get("设为本文件夹封面"),
            Icon = new SymbolIcon(reset ? Symbol.Refresh : Symbol.Pictures)
        };
        if (setParentCover)
        {
            action.Text = sameCover ? UiText.Format($"已设为「{name}」封面") : UiText.Format($"设为「{name}」封面");
            action.IsEnabled = !sameCover;
        }
        ToolTipService.SetToolTip(action, reset ? UiText.Format($"让「{name}」重新自动选择封面。") : UiText.Format($"在「{name}」的封面上显示这张预览图。"));
        action.Click += (_, _) =>
        {
            try
            {
                if (!ViewModel.SetClassificationFolderCover(path, reset ? null : identity, name)) return;
                if (wallpaper is null) UpdateUI();
                ShowClassificationNotice(
                    reset ? UiText.Format($"已恢复「{name}」的自动封面。") : UiText.Format($"已设为「{name}」的封面。"),
                    undoToken: ViewModel.UndoManager.PeekToken);
            }
            catch (Exception ex) when (IsClassificationError(ex)) { ShowClassificationNotice(UiText.Format($"封面保存失败。{ex.Message}")); }
        };
        return action;
    }

    internal static MenuFlyoutItemBase CreateScopedPinMenuItem(
        MainViewModel viewModel,
        string scope,
        string itemKey,
        string label,
        Action afterChange,
        Action<string, string> showUndoToast,
        Action<string, string> showErrorToast)
    {
        var (index, count) = viewModel.PinnedSameKindPosition(scope, itemKey);
        if (index < 0)
        {
            var pinItem = new MenuFlyoutItem
            {
                Text = UiText.Get("在此层置顶"),
                Icon = new FontIcon { Glyph = "\uE718" }
            };
            pinItem.Click += (_, _) =>
            {
                try
                {
                    if (!viewModel.PinItemsInScope(scope, [itemKey], UiText.Format($"在此层置顶「{label}」"))) return;
                    UiSoundService.Shared.Play(UiSoundCue.Confirm);
                    afterChange();
                    showUndoToast(UiText.Get("已在此层置顶"), label);
                }
                catch (Exception ex) when (IsClassificationError(ex))
                {
                    UiSoundService.Shared.Play(UiSoundCue.SoftBack);
                    showErrorToast(UiText.Get("置顶保存失败"), ex.Message);
                }
            };
            return pinItem;
        }

        MenuFlyoutItem CreateUnpinItem()
        {
            var unpinItem = new MenuFlyoutItem
            {
                Text = UiText.Get("取消此层置顶"),
                Icon = new FontIcon { Glyph = "\uE77A" }
            };
            unpinItem.Click += (_, _) =>
            {
                try
                {
                    if (!viewModel.UnpinItemsInScope(scope, [itemKey], UiText.Format($"取消置顶「{label}」"))) return;
                    UiSoundService.Shared.Play(UiSoundCue.SoftBack);
                    afterChange();
                    showUndoToast(UiText.Get("已取消此层置顶"), label);
                }
                catch (Exception ex) when (IsClassificationError(ex))
                {
                    UiSoundService.Shared.Play(UiSoundCue.SoftBack);
                    showErrorToast(UiText.Get("置顶保存失败"), ex.Message);
                }
            };
            return unpinItem;
        }

        if (count <= 1)
            return CreateUnpinItem();

        var orderMenu = new MenuFlyoutSubItem
        {
            Text = UiText.Get("置顶顺序"),
            Icon = new FontIcon { Glyph = "\uE718" }
        };

        var moveTop = new MenuFlyoutItem
        {
            Text = UiText.Get("移到最前"),
            Icon = new FontIcon { Glyph = "\uE74A" },
            IsEnabled = index > 0
        };
        moveTop.Click += (_, _) =>
        {
            try
            {
                if (!viewModel.MovePinnedItemToTop(scope, itemKey, label)) return;
                UiSoundService.Shared.Play(UiSoundCue.Confirm);
                afterChange();
                showUndoToast(UiText.Get("已调整置顶顺序"), UiText.Format($"已将「{label}」移到最前。"));
            }
            catch (Exception ex) when (IsClassificationError(ex))
            {
                UiSoundService.Shared.Play(UiSoundCue.SoftBack);
                showErrorToast(UiText.Get("置顶保存失败"), ex.Message);
            }
        };

        var moveUp = new MenuFlyoutItem
        {
            Text = UiText.Get("上移一位"),
            Icon = new FontIcon { Glyph = "\uE70E" },
            IsEnabled = index > 0
        };
        moveUp.Click += (_, _) =>
        {
            try
            {
                if (!viewModel.MovePinnedItemUp(scope, itemKey, label)) return;
                UiSoundService.Shared.Play(UiSoundCue.Confirm);
                afterChange();
                showUndoToast(UiText.Get("已调整置顶顺序"), UiText.Format($"已上移「{label}」。"));
            }
            catch (Exception ex) when (IsClassificationError(ex))
            {
                UiSoundService.Shared.Play(UiSoundCue.SoftBack);
                showErrorToast(UiText.Get("置顶保存失败"), ex.Message);
            }
        };

        var moveDown = new MenuFlyoutItem
        {
            Text = UiText.Get("下移一位"),
            Icon = new FontIcon { Glyph = "\uE70D" },
            IsEnabled = index < count - 1
        };
        moveDown.Click += (_, _) =>
        {
            try
            {
                if (!viewModel.MovePinnedItemDown(scope, itemKey, label)) return;
                UiSoundService.Shared.Play(UiSoundCue.Confirm);
                afterChange();
                showUndoToast(UiText.Get("已调整置顶顺序"), UiText.Format($"已下移「{label}」。"));
            }
            catch (Exception ex) when (IsClassificationError(ex))
            {
                UiSoundService.Shared.Play(UiSoundCue.SoftBack);
                showErrorToast(UiText.Get("置顶保存失败"), ex.Message);
            }
        };

        orderMenu.Items.Add(moveTop);
        orderMenu.Items.Add(moveUp);
        orderMenu.Items.Add(moveDown);
        orderMenu.Items.Add(new MenuFlyoutSeparator());
        orderMenu.Items.Add(CreateUnpinItem());
        return orderMenu;
    }

    private void Gallery_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindParentOfType<GridViewItem>(source) is not null)
            e.Handled = true;
    }

    private MenuFlyoutItemBase? CreateSingletonActions(IReadOnlyList<FacetOption>? options)
    {
        if (options is not { Count: > 0 }) return null;
        if (options.Count == 1) return CreateFolderAction(options[0], includeName: true);
        var submenu = new MenuFlyoutSubItem { Text = UiText.Get("管理分类") };
        foreach (var option in options) submenu.Items.Add(CreateFolderAction(option, includeName: true));
        return submenu;
    }

    private MenuFlyoutItem CreateFolderAction(FacetOption option, bool includeName)
    {
        if (ViewModel.LocalManualGroup(option) is { } group)
        {
            var delete = new MenuFlyoutItem
            {
                Text = includeName ? UiText.Format($"删除分组「{group}」…") : UiText.Get("删除分组…"),
                Icon = new SymbolIcon(Symbol.Delete)
            };
            delete.Click += async (_, _) =>
            {
                try { await DeleteManualGroupAsync(group); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    ShowClassificationNotice(UiText.Format($"删除分组失败。{ex.Message}"));
                }
            };
            return delete;
        }

        var hide = new MenuFlyoutItem { Text = includeName ? UiText.Format($"隐藏「{option.Name}」") : UiText.Get("隐藏分类") };
        hide.Click += (_, _) =>
        {
            try
            {
                if (!ViewModel.HideClassificationFolder(option)) return;
                UpdateUI();
                ShowClassificationNotice(
                    UiText.Format($"已隐藏「{option.Name}」。可在「规则与数据」中恢复。"),
                    undoToken: ViewModel.UndoManager.PeekToken);
            }
            catch (Exception ex) when (IsClassificationError(ex)) { ShowClassificationNotice(UiText.Format($"隐藏失败。{ex.Message}")); }
        };
        return hide;
    }

    private async Task DeleteManualGroupAsync(string groupName)
    {
        if (_editingClassification || XamlRoot is null) return;
        _editingClassification = true;
        try
        {
            var dialog = new ContentDialog
            {
                Title = UiText.Format($"删除分组「{groupName}」？"), XamlRoot = XamlRoot,
                Content = UiText.Get("这会移除分组，以及库中壁纸对它的分组标记。"),
                PrimaryButtonText = UiText.Get("删除分组"), CloseButtonText = UiText.Get("取消"), DefaultButton = ContentDialogButton.Close
            };
            FitBatchDialog(dialog);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            ViewModel.DeleteGroup(groupName);
            int depth = Array.IndexOf(_folderPath.Filters, MainViewModel.ManualGroupKey(groupName));
            if (depth >= 0) GoToClassificationFolder(depth);
            else UpdateUI();
            ShowClassificationNotice(UiText.Format($"已删除分组「{groupName}」。"));
        }
        catch (Exception ex) when (IsClassificationError(ex)) { ShowClassificationNotice(UiText.Format($"删除分组失败。{ex.Message}")); }
        finally { _editingClassification = false; }
    }

    private void ClassificationShowTopicWorks_Click(object sender, RoutedEventArgs e)
    {
        bool show = ClassificationShowTopicWorksAction.IsChecked;
        bool previous = ViewModel.ShowTopicWorksInWorkView;
        try
        {
            ViewModel.SetShowTopicWorksInWorkView(show);
        }
        catch (Exception ex) when (IsClassificationError(ex))
        {
            ClassificationShowTopicWorksAction.IsChecked = previous;
            ShowClassificationNotice(UiText.Format($"显示设置保存失败。{ex.Message}"));
            return;
        }

        if (!show)
        {
            int topicDepth = TopicWorkDepth(_folderPath.Folders);
            if (topicDepth >= 0)
            {
                GoToClassificationFolder(topicDepth);
                return;
            }
        }
        if (_tagOrganizer.IsActive) _tagOrganizer.ClearPendingRemovals();
        UpdateUI(resetScroll: true);
    }

    private static int TopicWorkDepth(IReadOnlyList<FacetOption> folders)
    {
        for (int i = 0; i < folders.Count; i++)
        {
            if (ClassificationDirectorySettings.IsGenericTopicWork(folders[i].Key))
                return i;
        }
        return -1;
    }

    private async void ClassificationRestoreHidden_Click(object sender, RoutedEventArgs e)
    {
        if (_editingClassification || ViewModel.HiddenClassificationFolders.Count == 0 || XamlRoot is null) return;
        _editingClassification = true;
        try
        {
            var list = new ListView { SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = 300 };
            foreach (var folder in ViewModel.HiddenClassificationFolders.OrderBy(folder => folder.Name, StringComparer.CurrentCulture))
                list.Items.Add(new ListViewItem { Content = $"{FacetName(folder.Key.Kind)} · {folder.Name}", Tag = folder.Key });

            var dialog = new ContentDialog
            {
                Title = UiText.Get("恢复隐藏的分类"), Content = list, XamlRoot = XamlRoot,
                PrimaryButtonText = UiText.Get("恢复所选"), CloseButtonText = UiText.Get("取消"), IsPrimaryButtonEnabled = false
            };
            FitBatchDialog(dialog);
            list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedItems.Count > 0;
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            if (ViewModel.RestoreClassificationFolders(list.SelectedItems.Cast<ListViewItem>().Select(item => (FacetKey)item.Tag)) > 0)
            {
                UpdateUI();
                ShowClassificationNotice(UiText.Get("已恢复所选分类。"), undoToken: ViewModel.UndoManager.PeekToken);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { ShowClassificationNotice(UiText.Format($"恢复失败。{ex.Message}")); }
        finally { _editingClassification = false; }
    }

    private long? _classificationNoticeUndoToken;

    private void ShowClassificationNotice(string message, long? undoToken = null, bool showToast = true)
    {
        _classificationNoticeUndoToken = undoToken;
        ClassificationNoticeText.Text = message;
        ClassificationNoticeRow.Visibility = Visibility.Visible;
        SyncClassificationNoticeUndoButton();
        if (showToast && (ClassificationPanel.Visibility != Visibility.Visible || WallpaperSetsHost.Visibility == Visibility.Visible))
            ShowToastNotification(UiText.Get("规则与数据"), message);
    }

    private void ClearClassificationNotice()
    {
        _classificationNoticeUndoToken = null;
        ClassificationNoticeRow.Visibility = Visibility.Collapsed;
        ClassificationNoticeUndoButton.Visibility = Visibility.Collapsed;
        ClassificationNoticeUndoButton.IsEnabled = false;
    }

    private void SyncClassificationNoticeUndoButton()
    {
        if (ClassificationNoticeUndoButton is null) return;
        bool show = _classificationNoticeUndoToken is { } token
            && !ViewModel.IsLoading
            && ViewModel.UndoManager.MatchesTop(token);
        if (!show) _classificationNoticeUndoToken = null;
        ClassificationNoticeUndoButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ClassificationNoticeUndoButton.IsEnabled = show;
    }

    private void ClassificationNoticeUndo_Click(object sender, RoutedEventArgs e)
    {
        if (_classificationNoticeUndoToken is not { } token || !ViewModel.UndoManager.MatchesTop(token))
        {
            SyncClassificationNoticeUndoButton();
            return;
        }
        PerformUndo();
    }

    internal async Task RefreshClassificationOnOpenAsync()
    {
        if (_editingClassification || _workshopLookup is not null) return;
        var previousNotice = ViewModel.ClassificationNotice;
        try
        {
            if (!await ViewModel.RefreshClassificationRulesAsync()) return;
            if (ViewModel.ClassificationNotice is { } notice)
                ShowClassificationNotice(notice);
            else if (previousNotice is not null && ClassificationNoticeText.Text == previousNotice)
                ClearClassificationNotice();
            UpdateUI();
        }
        catch (Exception error) when (IsClassificationError(error))
        {
            ShowClassificationNotice(UiText.Format($"无法重新读取分类规则。{error.Message}"));
        }
    }

    private async void ClassificationEdit_Click(object sender, RoutedEventArgs e)
    {
        if (_editingClassification || _workshopLookup is not null || ViewModel.IsLoading || XamlRoot is null) return;
        _editingClassification = true;
        try
        {
            var editor = new TextBox
            {
                Text = ViewModel.PersonalClassificationRulesJson, AcceptsReturn = true, FontFamily = new("Consolas"),
                TextWrapping = TextWrapping.Wrap, Height = 300, Header = UiText.Get("本地个人分类规则 JSON")
            };
            var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var content = new StackPanel { Spacing = 8 };
            content.Children.Add(new TextBlock
            {
                Text = UiText.Get("此处编辑本地个人规则（classification.rules.json），会优先覆盖底层的只读社区分类库。作品下可以添加角色，名称与别名都能匹配。"),
                TextWrapping = TextWrapping.Wrap
            });
            content.Children.Add(editor);
            content.Children.Add(feedback);
            var dialog = new ContentDialog
            {
                Title = UiText.Get("分类规则"), XamlRoot = XamlRoot, Content = content,
                PrimaryButtonText = UiText.Get("保存并重新分类"), CloseButtonText = UiText.Get("关闭")
            };
            FitBatchDialog(dialog);
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                var deferral = args.GetDeferral();
                try { await ApplyImportedRulesAsync(editor.Text); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    args.Cancel = true;
                    feedback.Text = ex.Message;
                }
                finally { deferral.Complete(); }
            };
            await dialog.ShowAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowClassificationNotice(UiText.Format($"无法打开分类规则。{ex.Message}"));
        }
        finally { _editingClassification = false; }
    }

    private async void ClassificationImport_Click(object sender, RoutedEventArgs e)
    {
        if (_editingClassification || _workshopLookup is not null || ViewModel.IsLoading || XamlRoot is null) return;
        _editingClassification = true;
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".json");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Current.MainWindow));
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;
            string json = await Task.Run(() => ClassificationStore.ReadRuleText(file.Path));
            if (WallpaperSharePack.LooksLikeSharePack(json))
            {
                _editingClassification = false;
                await OpenSharePackImportFromTextAsync(json);
                return;
            }
            var patchSummary = await Task.Run(() => ViewModel.PreviewRulePatch(json));
            var impact = await Task.Run(() => ViewModel.PreviewPersonalRuleImpact(json, fullReplace: false));

            ClassificationRules? fullRules = null;
            try { fullRules = await Task.Run(() => ClassificationRules.Parse(json)); }
            catch (Exception ex) when (IsClassificationError(ex))
            {
                System.Diagnostics.Debug.WriteLine($"Import payload is patch-only (not full rules): {ex.Message}");
            }

            string summaryText = FormatPatchSummary(patchSummary) + "\n\n" + impact.FormatReadableSummary();
            if (fullRules is not null)
                summaryText += "\n\n" + UiText.Format($"（完整文件内容：共 {fullRules.Works?.Length ?? 0} 个作品、{fullRules.Scenery?.Length ?? 0} 个景色、{fullRules.Items?.Count ?? 0} 条单张归类）");

            var dialog = new ContentDialog
            {
                Title = UiText.Get("应用导入规则"),
                XamlRoot = XamlRoot,
                Content = new ScrollViewer
                {
                    MaxHeight = 360,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Content = new TextBlock { Text = summaryText, TextWrapping = TextWrapping.Wrap }
                },
                PrimaryButtonText = UiText.Get("增量合并（推荐）"),
                SecondaryButtonText = fullRules is not null ? UiText.Get("全量替换") : null,
                CloseButtonText = UiText.Get("取消"),
                DefaultButton = ContentDialogButton.Primary
            };
            FitBatchDialog(dialog);
            var choice = await dialog.ShowAsync();
            if (choice == ContentDialogResult.Primary)
                await ApplyMergedRulesAsync(json);
            else if (choice == ContentDialogResult.Secondary && fullRules is not null)
            {
                var replaceImpact = await Task.Run(() => ViewModel.PreviewPersonalRuleImpact(json, fullReplace: true));
                var confirm = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = UiText.Get("全量替换"),
                    Content = new ScrollViewer
                    {
                        MaxHeight = 340,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                        Content = new TextBlock
                        {
                            Text = UiText.Get("这会用导入文件替换所有个人自动规则，文件里未列出的旧规则将被移除。手动标签和社区库会保留。")
                                + "\n\n" + replaceImpact.FormatReadableSummary(),
                            TextWrapping = TextWrapping.Wrap
                        }
                    },
                    PrimaryButtonText = UiText.Get("全量替换"),
                    CloseButtonText = UiText.Get("取消"),
                    DefaultButton = ContentDialogButton.Close
                };
                FitBatchDialog(confirm);
                if (await confirm.ShowAsync() == ContentDialogResult.Primary)
                    await ApplyImportedRulesAsync(json);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { ShowClassificationNotice(UiText.Format($"导入失败。{ex.Message}")); }
        finally { _editingClassification = false; }
    }

    private async void ClassificationPasteMerge_Click(object sender, RoutedEventArgs e)
    {
        if (_editingClassification || _workshopLookup is not null || ViewModel.IsLoading || XamlRoot is null) return;
        _editingClassification = true;
        try
        {
            var content = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
            if (!content.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text))
            {
                ShowClassificationNotice(UiText.Get("剪贴板中没有文本。请先复制 AI 输出的 JSON。"));
                return;
            }
            string rawText = await content.GetTextAsync();
            if (string.IsNullOrWhiteSpace(rawText))
            {
                ShowClassificationNotice(UiText.Get("剪贴板中没有文本。请先复制 AI 输出的 JSON。"));
                return;
            }
            if (WallpaperSharePack.LooksLikeSharePack(rawText))
            {
                _editingClassification = false;
                await OpenSharePackImportFromTextAsync(rawText);
                return;
            }
            var patchSummary = await Task.Run(() => ViewModel.PreviewRulePatch(rawText));
            var impact = await Task.Run(() => ViewModel.PreviewPersonalRuleImpact(rawText, fullReplace: false));
            var dialog = new ContentDialog
            {
                Title = UiText.Get("合并剪贴板中的 AI 规则"),
                XamlRoot = XamlRoot,
                Content = new ScrollViewer
                {
                    MaxHeight = 360,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Content = new TextBlock
                    {
                        Text = FormatPatchSummary(patchSummary) + "\n\n" + impact.FormatReadableSummary(),
                        TextWrapping = TextWrapping.Wrap
                    }
                },
                PrimaryButtonText = UiText.Get("合并应用"),
                CloseButtonText = UiText.Get("取消"),
                DefaultButton = ContentDialogButton.Primary
            };
            FitBatchDialog(dialog);
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                await ApplyMergedRulesAsync(rawText);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowClassificationNotice(UiText.Format($"合并失败。{ex.Message}"));
        }
        finally { _editingClassification = false; }
    }

    private static string FormatPatchSummary(PatchMergeSummary summary)
    {
        string text = UiText.Format($"将增量合并：新增作品 {summary.AddedWorks:N0} 个、扩充作品 {summary.UpdatedWorks:N0} 个、新增角色 {summary.AddedCharacters:N0} 个、新增景色 {summary.AddedScenery:N0} 个、更新单张归类 {summary.UpsertedItems:N0} 条。未提及的旧规则与手动标签都会保留，并自动备份上一版。");
        if (summary.VisualOverrides > 0)
            text += "\n" + UiText.Format($"（含视觉分类纠偏/解锁 {summary.VisualOverrides:N0} 条，将写入 visual-style-index.json）");
        if (summary.RatingOverrides > 0)
            text += "\n" + UiText.Format($"（含精细分级建议 {summary.RatingOverrides:N0} 条）");
        if (summary.RejectedCoverDowngrades > 0)
            text += "\n" + UiText.Format($"已拒绝 {summary.RejectedCoverDowngrades:N0} 条仅凭封面的降级");
        if (summary.PendingRatingReviews > 0)
            text += "\n" + UiText.Format($"（另有 {summary.PendingRatingReviews:N0} 条分级建议将进入「待确认标签」由你确认）");
        if (summary.SkippedGenericAliases > 0)
            text += "\n" + UiText.Format($"（已自动过滤 {summary.SkippedGenericAliases:N0} 个泛词别名）");
        return text;
    }

    private async Task ApplyMergedRulesAsync(string rawText)
    {
        var summary = await ViewModel.MergeClassificationRulesAsync(rawText);
        UpdateUI();
        string notice = summary.VisualOverrides > 0
            ? UiText.Format($"已增量合并：+{summary.AddedWorks:N0} 作品、+{summary.AddedCharacters:N0} 角色、{summary.UpsertedItems:N0} 条归类、{summary.VisualOverrides:N0} 条视觉纠偏，壁纸已重新分类。")
            : UiText.Format($"已增量合并：+{summary.AddedWorks:N0} 作品、+{summary.AddedCharacters:N0} 角色、{summary.UpsertedItems:N0} 条归类，壁纸已重新分类。");
        if (summary.RejectedCoverDowngrades > 0)
            notice += " " + UiText.Format($"已拒绝 {summary.RejectedCoverDowngrades:N0} 条仅凭封面的降级。");
        if (summary.PendingRatingReviews > 0)
            notice += " " + UiText.Format($"另有 {summary.PendingRatingReviews:N0} 条分级建议已加入待确认。");
        ShowClassificationNotice(notice);
    }

    private async Task ApplyImportedRulesAsync(string json)
    {
        await ViewModel.ImportClassificationRulesAsync(json);
        GoToClassificationFolder(0);
        ShowClassificationNotice(UiText.Get("规则已保存，壁纸已重新分类。"));
    }

    private async void ClassificationOpenTutorial_Click(object sender, RoutedEventArgs e)
    {
        try { await OpenAiTutorialAsync(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowClassificationNotice(UiText.Format($"无法打开教程文件。{ex.Message}"));
        }
    }

    private async void ClassificationProtocol_Click(object sender, RoutedEventArgs e)
    {
        try { await OpenGuideAsync("AI-Classification.md"); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowClassificationNotice(UiText.Format($"无法打开教程文件。{ex.Message}"));
        }
    }

    private Task OpenAiTutorialAsync() => OpenGuideAsync("AI-Classification-Tutorial.md");

    private Task OpenUserGuideAsync() => OpenGuideAsync(UiText.IsEnglish ? "User-Guide.en.md" : "User-Guide.md");

    private async Task OpenGuideAsync(string fileName)
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, fileName);
            if (File.Exists(path))
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
                }
                catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 1155)
                {
                    var editor = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe"));
                    editor.ArgumentList.Add(path);
                    System.Diagnostics.Process.Start(editor);
                }
                return;
            }
            if (!await Windows.System.Launcher.LaunchUriAsync(
                new Uri($"https://github.com/cloverprof/wallpaper-collection-manager/blob/main/docs/{fileName}")))
                ShowClassificationNotice(UiText.Get("无法打开指南，请在程序目录查看。"));
        }
        catch (Exception ex) when (IsClassificationError(ex) || ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ShowClassificationNotice(UiText.Format($"无法打开教程文件。{ex.Message}"));
        }
    }

    private static void OpenExportDestination(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (Directory.Exists(path))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{path}\"")
                {
                    UseShellExecute = true
                });
                return;
            }
            WallpaperItem.OpenWallpaperLocation(path);
        }
        catch (Exception ex) when (IsClassificationError(ex) || ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine($"OpenExportDestination failed ({path}): {ex.Message}");
        }
    }

    private async void ClassificationExport_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsLoading || XamlRoot is null) return;
        try
        {
            bool hasFilter = ViewModel.Wallpapers.Count > 0 && ViewModel.Wallpapers.Count < ViewModel.LibraryCount;
            var (unconfirmedCount, missingCharCount) = ViewModel.CountAiExportCandidates();

            var scopeOptions = new List<(AiExportScope Scope, string Label)>();
            if (hasFilter)
                scopeOptions.Add((AiExportScope.CurrentFiltered, UiText.Format($"当前筛选结果（{ViewModel.Wallpapers.Count:N0} 张，推荐）")));
            if (unconfirmedCount > 0)
                scopeOptions.Add((AiExportScope.UnconfirmedWorksOnly, UiText.Format($"仅未确认作品（{unconfirmedCount:N0} 张）")));
            if (missingCharCount > 0)
                scopeOptions.Add((AiExportScope.MissingCharactersInKnownWorks, UiText.Format($"已知作品但缺角色（{missingCharCount:N0} 张）")));
            scopeOptions.Add((AiExportScope.EntireLibrary, UiText.Format($"整个壁纸库（{ViewModel.LibraryCount:N0} 张）")));

            var scopeBox = new ComboBox
            {
                Header = UiText.Get("导出范围"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = scopeOptions.Select(o => o.Label).ToArray(),
                SelectedIndex = 0
            };
            var formatBox = new ComboBox
            {
                Header = UiText.Get("导出格式（按你的 AI 选择）"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = new[]
                {
                    UiText.Get("紧凑 JSON（推荐）"),
                    UiText.Get("网页聊天分批包（每批最多 75 条）"),
                    UiText.Get("完整 JSON（含全库规则和单张归类）")
                },
                SelectedIndex = 0
            };
            var sheetsCheck = new CheckBox
            {
                Content = UiText.Get("另存 20 格预览拼图和看图提示词"),
                IsChecked = false
            };
            var openFolderCheck = new CheckBox
            {
                Content = UiText.Get("导出完成后打开所在文件夹"),
                IsChecked = true
            };
            var tutorialLink = new HyperlinkButton
            {
                Content = UiText.Get("查看 AI 分类上手教程"),
                Foreground = ThemeService.Brush("PrimaryBrush"),
                Padding = new Thickness(0, 2, 0, 0)
            };
            tutorialLink.Click += async (_, _) =>
            {
                try { await OpenAiTutorialAsync(); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    ShowClassificationNotice(UiText.Format($"无法打开教程文件。{ex.Message}"));
                }
            };

            var body = new StackPanel { Spacing = 10 };
            body.Children.Add(scopeBox);
            body.Children.Add(new TextBlock
            {
                Text = UiText.Get("只有「当前筛选结果」沿用筛选。其他范围会跨分级查找。分享前请检查图片和私人标签。"),
                FontSize = 12, Opacity = 0.85, TextWrapping = TextWrapping.Wrap
            });
            body.Children.Add(formatBox);
            body.Children.Add(sheetsCheck);
            body.Children.Add(openFolderCheck);
            body.Children.Add(tutorialLink);

            var optionsDialog = new ContentDialog
            {
                Title = UiText.Get("导出 AI 分类数据"),
                XamlRoot = XamlRoot,
                Content = body,
                PrimaryButtonText = UiText.Get("下一步"),
                CloseButtonText = UiText.Get("取消"),
                DefaultButton = ContentDialogButton.Primary
            };
            FitBatchDialog(optionsDialog);
            if (await optionsDialog.ShowAsync() != ContentDialogResult.Primary) return;

            var scope = scopeOptions[Math.Clamp(scopeBox.SelectedIndex, 0, scopeOptions.Count - 1)].Scope;
            var format = formatBox.SelectedIndex switch
            {
                1 => AiExportFormat.ChatBatches,
                2 => AiExportFormat.FullLegacyJson,
                _ => AiExportFormat.CompactJson
            };
            bool exportSheets = sheetsCheck.IsChecked == true;
            bool openAfterExport = openFolderCheck.IsChecked == true;

            var picker = new FileSavePicker { SuggestedFileName = "wallarchivist-classification-input" };
            picker.FileTypeChoices.Add(UiText.Get("分类数据"), new List<string> { ".json" });
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Current.MainWindow));
            var file = await picker.PickSaveFileAsync();
            if (file is null) return;

            MainViewModel.AiExportSummary summary;
            if (exportSheets)
            {
                summary = await ShowBatchProgressAsync(
                    UiText.Get("导出 AI 分类数据"),
                    UiText.Get("正在写入数据与预览拼图…"),
                    (progress, token) => ViewModel.ExportClassificationDataAsync(file.Path, scope, format, exportSheets, progress, token));
            }
            else
            {
                summary = await ViewModel.ExportClassificationDataAsync(file.Path, scope, format, exportSheets);
            }

            if (openAfterExport)
                OpenExportDestination(summary.CompanionFolder ?? summary.ExportPath);

            string notice = (summary.BatchFiles, summary.ContactSheets) switch
            {
                (> 0, > 0) => UiText.Format($"已导出 {summary.EntryCount:N0} 条（含 {summary.BatchFiles:N0} 个分批提示包与 {summary.ContactSheets:N0} 张 20 格预览拼图）。"),
                (> 0, 0) => UiText.Format($"已导出 {summary.EntryCount:N0} 条（含 {summary.BatchFiles:N0} 个聊天框分批提示包，直接复制给 AI 后点「从剪贴板合并」）。"),
                (0, > 0) => UiText.Format($"已导出 {summary.EntryCount:N0} 条及 {summary.ContactSheets:N0} 张 20 格编号预览拼图。"),
                _ => UiText.Format($"已导出 {summary.EntryCount:N0} 条 AI 分类数据。")
            };
            ShowClassificationNotice(notice);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) { ShowClassificationNotice(UiText.Format($"导出失败。{ex.Message}")); }
    }

    private async void ClassificationAuthors_Click(object sender, RoutedEventArgs e)
    {
        if (_workshopLookup is { } active)
        {
            active.Cancel();
            return;
        }
        if (_editingClassification || ViewModel.IsLoading || ViewModel.LibraryCount == 0 || XamlRoot is null) return;

        bool directSelected = false;
        bool currentResultsSelected = false;
        _editingClassification = true;
        try
        {
            var direct = new CheckBox { Content = UiText.Get("直连 Steam（系统代理无法访问时）") };
            var currentResults = new CheckBox
            {
                Content = UiText.Get("只查询当前范围"),
                IsEnabled = ViewModel.Wallpapers.Count > 0 && ViewModel.Wallpapers.Count < ViewModel.LibraryCount
            };
            var options = new StackPanel { Spacing = 8 };
            options.Children.Add(new TextBlock
            {
                Text = UiText.Get("向 Steam 查询工坊项目的上传者和标签。分类规则和喜好留在本机。"),
                TextWrapping = TextWrapping.Wrap
            });
            options.Children.Add(currentResults);
            options.Children.Add(direct);
            var route = new ContentDialog
            {
                Title = UiText.Get("补全工坊作者"), XamlRoot = XamlRoot, Content = options,
                PrimaryButtonText = UiText.Get("开始查询"), CloseButtonText = UiText.Get("取消")
            };
            FitBatchDialog(route);
            if (await route.ShowAsync() != ContentDialogResult.Primary) return;
            directSelected = direct.IsChecked == true;
            currentResultsSelected = currentResults.IsChecked == true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowClassificationNotice(UiText.Get("Steam 查询未完成。已取得的作者仍可筛选，可以稍后重试。"));
            System.Diagnostics.Debug.WriteLine($"ClassificationAuthors dialog failed: {ex.Message}");
            return;
        }
        finally { _editingClassification = false; }

        using var cancellation = new CancellationTokenSource();
        _workshopLookup = cancellation;
        ClassificationAuthorsAction.Text = UiText.Get("停止查询作者");
        ShowClassificationNotice(UiText.Get("正在向 Steam 查询工坊作者…"));
        try
        {
            var (known, named) = await ViewModel.RefreshWorkshopAuthorsAsync(
                new Progress<string>(message => ShowClassificationNotice(message)), cancellation.Token,
                directSelected, currentResultsSelected);
            ShowClassificationNotice(UiText.Format($"识别到 {known:N0} 张的工坊作者，其中 {named:N0} 张显示作者名称。"));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            ShowClassificationNotice(UiText.Get("已停止查询。完成的部分已保存。"));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowClassificationNotice(UiText.Get("Steam 查询未完成。已取得的作者仍可筛选，可以稍后重试。"));
        }
        finally
        {
            _workshopLookup = null;
            ClassificationAuthorsAction.Text = UiText.Get("从 Steam 补全作者与标签…");
            UpdateUI();
        }
    }

    private async Task RenameClassificationFolderAsync(FacetOption folder)
    {
        if (_editingClassification || ViewModel.IsLoading || XamlRoot is not { } root) return;
        _editingClassification = true;
        try
        {
            string shortName = folder.Key.Kind == FacetKind.Character && folder.Name.Contains('›')
                ? folder.Name.Split('›')[^1].Trim()
                : folder.Name.Trim();
            var nameBox = new TextBox
            {
                Header = UiText.Format($"新名称（原名称：{shortName}）"),
                Text = shortName,
                MaxLength = 200
            };
            bool isPlaceholder = folder.Key.Id.Contains("/visual-", StringComparison.OrdinalIgnoreCase)
                || folder.Key.Id.StartsWith("topic-", StringComparison.OrdinalIgnoreCase);
            var keepAlias = new CheckBox
            {
                Content = UiText.Get("将原名称保留为匹配别名"),
                IsChecked = !isPlaceholder
            };
            var errorText = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            var body = new StackPanel { Spacing = 10 };
            body.Children.Add(nameBox);
            body.Children.Add(keepAlias);
            body.Children.Add(errorText);

            var dialog = new ContentDialog
            {
                Title = UiText.Get("重命名此分类"),
                XamlRoot = root,
                Content = body,
                PrimaryButtonText = UiText.Get("保存"),
                CloseButtonText = UiText.Get("取消"),
                DefaultButton = ContentDialogButton.Primary,
                IsPrimaryButtonEnabled = false
            };
            FitBatchDialog(dialog);

            void UpdateEnabled()
            {
                errorText.Visibility = Visibility.Collapsed;
                string proposed = nameBox.Text.Trim();
                dialog.IsPrimaryButtonEnabled = proposed.Length > 0
                    && !string.Equals(proposed, shortName, StringComparison.Ordinal);
            }

            nameBox.TextChanged += (_, _) => UpdateEnabled();
            dialog.Opened += (_, _) =>
            {
                nameBox.Focus(FocusState.Programmatic);
                nameBox.SelectAll();
            };

            string? savedName = null;
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                var deferral = args.GetDeferral();
                try
                {
                    string targetName = nameBox.Text.Trim();
                    await ViewModel.RenameClassificationCategoryAsync(folder.Key, targetName, keepAlias.IsChecked == true);
                    savedName = targetName;
                }
                catch (Exception ex) when (ex is InvalidOperationException || IsClassificationError(ex))
                {
                    args.Cancel = true;
                    errorText.Text = ex.Message;
                    errorText.Visibility = Visibility.Visible;
                }
                finally { deferral.Complete(); }
            };

            if (await dialog.ShowAsync() == ContentDialogResult.Primary && savedName is not null)
            {
                UpdateUI();
                ShowToastNotification(UiText.Get("分类已重命名"), UiText.Format($"{shortName} → {savedName}"));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowClassificationNotice(UiText.Format($"重命名分类失败。{ex.Message}"));
        }
        finally { _editingClassification = false; }
    }

    private async Task MergeClassificationFolderAsync(FacetOption folder)
    {
        if (_editingClassification || ViewModel.IsLoading || XamlRoot is not { } root) return;
        _editingClassification = true;
        try
        {
            var scope = ViewModel.Wallpapers.Where(w => w.ProjectJsonPath is not null)
                .DistinctBy(w => w.ProjectJsonPath, StringComparer.OrdinalIgnoreCase).ToArray();
            var sourceParentWork = folder.Key.Kind == FacetKind.Character ? WallpaperTagOverrides.ParentWork(folder.Key) : null;
            var allTargets = ViewModel.ClassificationFolderOptions(folder.Key.Kind, "", scope)
                .Where(opt => ClassificationRules.CanEditCategory(opt.Key) && opt.Key != folder.Key
                    && (sourceParentWork is null || WallpaperTagOverrides.ParentWork(opt.Key) == sourceParentWork))
                .OrderByDescending(opt => opt.Count).ThenBy(opt => opt.Name, GalleryNameComparer)
                .ToArray();

            if (allTargets.Length == 0)
            {
                ShowToastNotification(UiText.Get("合并分类"), UiText.Get("当前层级没有可合并的其他同类分类。"));
                return;
            }

            var filterBox = new TextBox
            {
                Header = UiText.Format($"将“{folder.Name}”（{folder.Count:N0} 张）合并到"),
                PlaceholderText = UiText.Get("输入关键词筛选目标分类")
            };
            var targetList = new ListView
            {
                MaxHeight = 240,
                SelectionMode = ListViewSelectionMode.Single,
                ItemsSource = allTargets
            };
            bool isPlaceholder = folder.Key.Id.Contains("/visual-", StringComparison.OrdinalIgnoreCase)
                || folder.Key.Id.StartsWith("topic-", StringComparison.OrdinalIgnoreCase);
            var keepAlias = new CheckBox
            {
                Content = UiText.Get("将原名称并入目标分类的匹配别名"),
                IsChecked = !isPlaceholder
            };
            var errorText = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            var body = new StackPanel { Spacing = 10 };
            body.Children.Add(filterBox);
            body.Children.Add(targetList);
            body.Children.Add(keepAlias);
            body.Children.Add(errorText);

            var dialog = new ContentDialog
            {
                Title = UiText.Get("合并到其他分类"),
                XamlRoot = root,
                Content = body,
                PrimaryButtonText = UiText.Get("确认合并"),
                CloseButtonText = UiText.Get("取消"),
                DefaultButton = ContentDialogButton.Close,
                IsPrimaryButtonEnabled = false
            };
            FitBatchDialog(dialog);

            filterBox.TextChanged += (_, _) =>
            {
                string q = TextKey.Normalize(filterBox.Text);
                targetList.ItemsSource = q.Length == 0
                    ? allTargets
                    : allTargets.Where(opt => TextKey.Normalize(opt.Name).Contains(q, StringComparison.Ordinal)
                        || opt.Key.Id.Contains(q, StringComparison.OrdinalIgnoreCase)).ToArray();
                dialog.IsPrimaryButtonEnabled = targetList.SelectedItem is FacetOption;
            };
            targetList.SelectionChanged += (_, _) =>
            {
                errorText.Visibility = Visibility.Collapsed;
                dialog.IsPrimaryButtonEnabled = targetList.SelectedItem is FacetOption;
            };

            FacetOption? mergedInto = null;
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                if (targetList.SelectedItem is not FacetOption chosen)
                {
                    args.Cancel = true;
                    return;
                }
                var deferral = args.GetDeferral();
                try
                {
                    await ViewModel.MergeClassificationCategoryAsync(folder.Key, chosen.Key, keepAlias.IsChecked == true);
                    mergedInto = chosen;
                }
                catch (Exception ex) when (ex is InvalidOperationException || IsClassificationError(ex))
                {
                    args.Cancel = true;
                    errorText.Text = ex.Message;
                    errorText.Visibility = Visibility.Visible;
                }
                finally { deferral.Complete(); }
            };

            if (await dialog.ShowAsync() == ContentDialogResult.Primary && mergedInto is not null)
            {
                UpdateUI();
                ShowToastNotification(UiText.Get("分类已合并"), UiText.Format($"{folder.Name} → {mergedInto.Name}"));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowClassificationNotice(UiText.Format($"合并分类失败。{ex.Message}"));
        }
        finally { _editingClassification = false; }
    }

    private static bool IsClassificationError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException
            or System.Runtime.InteropServices.COMException;
}
