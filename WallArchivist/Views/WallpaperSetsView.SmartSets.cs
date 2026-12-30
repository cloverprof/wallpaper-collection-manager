using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using WallArchivist.Classification;
using WallArchivist.Services;
using WallArchivist.ViewModels;

namespace WallArchivist.Views;

public sealed class WallpaperSetItemTemplateSelector : DataTemplateSelector
{
    public DataTemplate? SectionHeaderTemplate { get; set; }
    public DataTemplate? RowTemplate { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) =>
        item is WallpaperSetRow { IsSectionHeader: true } ? SectionHeaderTemplate : RowTemplate;

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) =>
        SelectTemplateCore(item);
}

public sealed class WallpaperSetContainerStyleSelector : StyleSelector
{
    public Style? SectionHeaderStyle { get; set; }
    public Style? RowStyle { get; set; }

    protected override Style? SelectStyleCore(object item, DependencyObject container) =>
        item is WallpaperSetRow { IsSectionHeader: true } ? SectionHeaderStyle : RowStyle;
}

public sealed class WallpaperSetRow
{
    internal static WallpaperSetRow SectionHeader(string title) => new(title);

    private WallpaperSetRow(string sectionTitle)
    {
        IsSectionHeader = true;
        Title = sectionTitle;
        Detail = "";
        CollagePaths = [];
        ShortcutHint = "";
    }

    internal WallpaperSetRow(
        WallpaperSetFolder folder,
        string detail,
        string[]? collagePaths = null,
        string? shortcutHint = null,
        bool isPinned = false)
    {
        Folder = folder;
        Title = folder.Name;
        Detail = detail;
        CollagePaths = collagePaths ?? [];
        ShortcutHint = shortcutHint ?? "";
        IsPinned = isPinned;
    }

    internal WallpaperSetRow(WallpaperSetItem item, WallpaperInfo? wallpaper, string? detail = null, bool isPinned = false)
    {
        Item = item;
        Wallpaper = wallpaper;
        Title = wallpaper is null ? item.Title : MainViewModel.WallpaperSetTitle(wallpaper);
        Detail = wallpaper is null ? UiText.Get("壁纸暂不可用") : (detail ?? "");
        CollagePaths = [];
        ShortcutHint = "";
        IsPinned = isPinned;
    }

    public bool IsSectionHeader { get; }
    public bool IsPinned { get; }
    public Visibility PinGlyphVisibility => IsPinned ? Visibility.Visible : Visibility.Collapsed;
    internal WallpaperSetFolder? Folder { get; }
    internal WallpaperSetItem? Item { get; }
    internal WallpaperInfo? Wallpaper { get; }
    internal string[] CollagePaths { get; }
    public bool IsSmartSet => Folder?.Kind == WallpaperSetKind.SmartFilter;
    public string SetGlyph => IsSmartSet ? "\uE71C" : "\uE8B7";
    public Visibility SetGlyphVisibility => Folder is not null ? Visibility.Visible : Visibility.Collapsed;
    public string FallbackGlyph => Folder is null ? "\uEB9F" : (IsSmartSet ? "\uE71C" : "\uE8B7");
    public double ThumbnailBoxSize => 40;
    public Visibility FolderCollageVisibility => Folder is not null && CollagePaths.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SingleThumbnailVisibility => Folder is null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FallbackIconVisibility => Folder is not null && CollagePaths.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
    public string Title { get; }
    public string Detail { get; }
    public Visibility DetailVisibility => Detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string ShortcutHint { get; }
    public Visibility ShortcutHintVisibility => ShortcutHint.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string MenuName => UiText.Get("管理 ") + Title;
    public override string ToString() => Title;
}

public sealed partial class WallpaperSetsView
{
    private void EnsureStoreLoaded()
    {
        _store.Load();
        try
        {
            _store.MigrateSavedViews(_model.SavedGalleryViews);
        }
        catch (Exception ex) when (IsSetError(ex))
        {
            System.Diagnostics.Debug.WriteLine($"Legacy saved views migration skipped: {ex.Message}");
        }
        _loaded = true;
    }

    internal void OpenManualFolder(Guid folderId)
    {
        if (_busy) return;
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
                return;
            }
        }
        if (_store.Find(folderId) is not { Kind: WallpaperSetKind.Manual }) return;
        _folderId = folderId;
        SetDirectorySearch.Text = "";
        ShowPage(Page.Directory);
        RefreshLibrary();
    }

    private WallpaperSetRow[] BuildUnifiedRootRows(string query, bool includeSectionHeaders)
    {
        var ordered = _store.OrderedUnifiedEntries();
        var shortcutSlots = new Dictionary<Guid, string>();
        for (int i = 0; i < ordered.Length && i < 9; i++)
            shortcutSlots[ordered[i].Id] = $"Ctrl+{i + 1}";

        bool MatchesQuery(WallpaperSetFolder entry)
        {
            if (query.Length == 0) return true;
            if (entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
            if (entry.Kind == WallpaperSetKind.SmartFilter && entry.SmartQuery is { } sq)
                return sq.ToSearchQuery().Contains(query, StringComparison.OrdinalIgnoreCase);
            return false;
        }

        WallpaperSetRow ToRow(WallpaperSetFolder entry, bool showShortcut)
        {
            string? hint = showShortcut ? shortcutSlots.GetValueOrDefault(entry.Id) : null;
            if (entry.Kind == WallpaperSetKind.SmartFilter && entry.SmartQuery is { } sq)
            {
                var matches = _model.EvaluateSmartSet(sq, respectCurrentAgeRatings: true);
                var collage = ExtractCollagePaths(matches);
                string detail = FormatSmartSetSubtitle(matches.Length, sq.SortRules);
                return new WallpaperSetRow(entry, detail, collage, hint);
            }

            int visibleCount = _store.WallpapersIn([entry.Id])
                .DistinctBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
                .Count(item => !_library.TryGetValue(item.Key, out var wp) || _model.MatchesContentRating(wp));
            var manualCollage = ResolveFolderCollagePaths(entry.Id);
            return new WallpaperSetRow(entry, UiText.Format($"{visibleCount:N0} 张"), manualCollage, hint);
        }

        var pinned = ordered.Where(f => f.Pinned && MatchesQuery(f)).Select(f => ToRow(f, showShortcut: true)).ToArray();
        var manual = ordered.Where(f => !f.Pinned && f.Kind == WallpaperSetKind.Manual && MatchesQuery(f))
            .Select(f => ToRow(f, showShortcut: false)).ToArray();
        var smart = ordered.Where(f => !f.Pinned && f.Kind == WallpaperSetKind.SmartFilter && MatchesQuery(f))
            .Select(f => ToRow(f, showShortcut: false)).ToArray();

        var rows = new List<WallpaperSetRow>(pinned.Length + manual.Length + smart.Length + 3);
        if (pinned.Length > 0)
        {
            if (includeSectionHeaders) rows.Add(WallpaperSetRow.SectionHeader(UiText.Get("置顶")));
            rows.AddRange(pinned);
        }
        if (manual.Length > 0)
        {
            if (includeSectionHeaders) rows.Add(WallpaperSetRow.SectionHeader(UiText.Get("手动集")));
            rows.AddRange(manual);
        }
        if (smart.Length > 0)
        {
            if (includeSectionHeaders) rows.Add(WallpaperSetRow.SectionHeader(UiText.Get("智能集")));
            rows.AddRange(smart);
        }
        return rows.ToArray();
    }

    private static string FormatSmartSetSubtitle(int count, GallerySortRule[]? sortRules)
    {
        if (sortRules is { Length: > 0 })
        {
            string sortName = MainPage.ShortSortFieldName(sortRules[0].Field);
            return UiText.Format($"智能 · {count:N0} 张 · 按{sortName}");
        }
        if (sortRules is [])
            return UiText.Format($"智能 · {count:N0} 张 · 默认顺序");
        return UiText.Format($"智能 · {count:N0} 张");
    }

    private static string[] ExtractCollagePaths(IEnumerable<WallpaperInfo> wallpapers)
    {
        var paths = new List<string>(4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var wallpaper in wallpapers)
        {
            if (string.IsNullOrWhiteSpace(wallpaper.PreviewPath)) continue;
            if (!seen.Add(wallpaper.PreviewPath)) continue;
            paths.Add(wallpaper.PreviewPath);
            if (paths.Count == 4) break;
        }
        return [.. paths];
    }

    private WallpaperInfo[] EvaluatePlayableForFolderOrSmart(WallpaperSetFolder folder)
    {
        if (folder.Kind == WallpaperSetKind.SmartFilter && folder.SmartQuery is { } sq)
            return _model.EvaluateSmartSet(sq, respectCurrentAgeRatings: true);
        return ResolvePlayableWallpapersForScope(folder.Id, null);
    }

    private void FreezeSmartSet(WallpaperSetFolder smartSet)
    {
        if (smartSet.Kind != WallpaperSetKind.SmartFilter || smartSet.SmartQuery is not { } sq) return;
        var items = _model.EvaluateSmartSet(sq, respectCurrentAgeRatings: true)
            .Select(MainViewModel.ToWallpaperSetItem)
            .Where(item => !string.IsNullOrWhiteSpace(item.Key))
            .ToArray();
        string copyName = UiText.Format($"{smartSet.Name}（手动）");
        ChangeDirectory(() =>
        {
            var frozen = _store.FreezeSmartSetToManual(smartSet.Id, copyName, items);
            _onSetsChanged?.Invoke();
            SetStatus(UiText.Format($"已复制为手动集「{frozen.Name}」。"));
        });
    }

    private void TogglePinSet(WallpaperSetFolder folder)
    {
        if (folder.ParentId is not null) return;
        ChangeDirectory(() =>
        {
            _store.TogglePin(folder.Id);
            _onSetsChanged?.Invoke();
        });
    }

    private void PopulateSmartSetMenuItems(MenuFlyout menu, WallpaperSetFolder folder)
    {
        if (_onApplySmartSet is not null)
        {
            var editQuery = new MenuFlyoutItem
            {
                Text = UiText.Get("在主画廊编辑条件"),
                Icon = new FontIcon { Glyph = "\uE71C" }
            };
            ToolTipService.SetToolTip(editQuery, UiText.Get("打开此智能集的筛选条件，在主画廊修改后可原位更新。"));
            editQuery.Click += async (_, _) =>
            {
                try { await _onApplySmartSet(folder); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    System.Diagnostics.Debug.WriteLine($"Edit smart set conditions failed: {ex.Message}");
                }
            };
            menu.Items.Add(editQuery);
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        var rename = new MenuFlyoutItem { Text = UiText.Get("重命名"), Icon = new FontIcon { Glyph = "\uE8AC" } };
        rename.Click += async (_, _) =>
        {
            try
            {
                var name = await AskNameAsync(UiText.Get("重命名"), null, folder);
                if (name is not null)
                    ChangeDirectory(() =>
                    {
                        _store.RenameFolder(folder.Id, name);
                        _onSetsChanged?.Invoke();
                    });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Rename smart set failed: {ex.Message}");
            }
        };
        menu.Items.Add(rename);

        var pin = new MenuFlyoutItem
        {
            Text = folder.Pinned ? UiText.Get("取消置顶") : UiText.Get("置顶"),
            Icon = new FontIcon { Glyph = folder.Pinned ? "\uE77A" : "\uE718" }
        };
        pin.Click += (_, _) => TogglePinSet(folder);
        menu.Items.Add(pin);

        var freeze = new MenuFlyoutItem
        {
            Text = UiText.Get("复制为手动集"),
            Icon = new FontIcon { Glyph = "\uE8C8" }
        };
        freeze.Click += (_, _) => FreezeSmartSet(folder);
        menu.Items.Add(freeze);

        menu.Items.Add(new MenuFlyoutSeparator());

        var remove = new MenuFlyoutItem { Text = UiText.Get("删除"), Icon = new SymbolIcon(Symbol.Delete) };
        remove.Click += async (_, _) =>
        {
            try { await RemoveFolderAsync(folder); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Remove smart set failed: {ex.Message}");
            }
        };
        menu.Items.Add(remove);
    }

    private void SectionHeaderText_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBlock tb)
            tb.Foreground = _setSecondaryMetaBrush;
    }

    private WallpaperSetRow[] SelectedSetRows() =>
        SetDirectoryList.SelectedItems.OfType<WallpaperSetRow>().Where(static r => !r.IsSectionHeader).ToArray();

    private void UpdateMultiSelectBarState()
    {
        if (SelectSetRowsButton.IsChecked != true) return;
        var selectedRows = SelectedSetRows();
        int count = selectedRows.Length;
        bool inManualFolder = _folderId.HasValue;
        bool allSelectedAreSmart = !inManualFolder && count > 0
            && selectedRows.All(static r => r.Folder?.Kind == WallpaperSetKind.SmartFilter);

        if (allSelectedAreSmart)
        {
            // Smart sets are filter-driven: expose only "Copy as manual set" and "Add to playlist".
            SelectAllSetRowsButton.Visibility = Visibility.Collapsed;
            FreezeSelectedSmartSetsButton.Visibility = Visibility.Visible;
            FreezeSelectedSmartSetsButton.IsEnabled = true;
            AddSelectedToPlaylistButton.IsEnabled = true;
            ManualSetMultiActionsRow.Visibility = Visibility.Collapsed;
            SetPlaylistSelectionText.Text = UiText.Format($"已选 {count:N0} 个智能集");
            return;
        }

        SelectAllSetRowsButton.Visibility = Visibility.Visible;
        SelectAllSetRowsButton.Content = count > 0 && count == SetDirectoryList.Items.Count
            ? UiText.Get("清空选择")
            : UiText.Get("全选");
        FreezeSelectedSmartSetsButton.Visibility = Visibility.Collapsed;
        FreezeSelectedSmartSetsButton.IsEnabled = false;
        AddSelectedToPlaylistButton.IsEnabled = count > 0;

        if (inManualFolder)
        {
            ManualSetMultiActionsRow.Visibility = Visibility.Visible;
            bool hasMoveTarget = count > 0 && ResolveBulkMoveTargets(_folderId!.Value, selectedRows).Length > 0;
            MoveSelectedSetRowsButton.IsEnabled = hasMoveTarget;
            ToolTipService.SetToolTip(MoveSelectedSetRowsButton,
                count > 0 && !hasMoveTarget
                    ? UiText.Get("先在这个壁纸集中新建其他文件夹。")
                    : UiText.Get("把所选项目移到其他手动集或文件夹。"));
            RemoveSelectedFromSetButton.IsEnabled = count > 0;
            SetPlaylistSelectionText.Text = count == 0
                ? UiText.Get("选择要整理或加入播放列表的项目")
                : UiText.Format($"已选 {count:N0} 项");
        }
        else
        {
            ManualSetMultiActionsRow.Visibility = Visibility.Collapsed;
            SetPlaylistSelectionText.Text = count == 0
                ? UiText.Get("选择要加入播放列表的项目")
                : UiText.Format($"已选 {count:N0} 项");
        }
    }

    private MoveTarget[] ResolveBulkMoveTargets(Guid fromId, WallpaperSetRow[] selectedRows)
    {
        var folders = selectedRows.Select(static r => r.Folder).OfType<WallpaperSetFolder>().ToArray();
        if (folders.Length > 0)
        {
            HashSet<Guid>? common = null;
            foreach (var folder in folders)
            {
                var allowed = _store.MoveTargets(fromId, folder.Id).Select(static f => f.Id).ToHashSet();
                if (common is null) common = allowed;
                else common.IntersectWith(allowed);
            }
            if (common is null || common.Count == 0) return [];
            return common.Select(id => new MoveTarget(id, string.Join(" › ", _store.PathTo(id).Select(static n => n.Name))))
                .OrderBy(static t => t.Label, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }

        Guid currentRoot = _store.PathTo(fromId)[0].Id;
        var sameSet = new List<MoveTarget>();
        var otherSets = new List<MoveTarget>();
        foreach (var folder in _store.ManualFolders)
        {
            if (folder.Id == fromId) continue;
            var path = _store.PathTo(folder.Id);
            var target = new MoveTarget(folder.Id, string.Join(" › ", path.Select(static n => n.Name)));
            if (path[0].Id == currentRoot) sameSet.Add(target);
            else otherSets.Add(target);
        }
        return sameSet.OrderBy(static t => t.Label, StringComparer.CurrentCultureIgnoreCase)
            .Concat(otherSets.OrderBy(static t => t.Label, StringComparer.CurrentCultureIgnoreCase))
            .ToArray();
    }

    private void MoveSelectedSetRows_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || !_loaded || _folderId is not { } fromId || sender is not FrameworkElement anchor) return;
        var selectedRows = SelectedSetRows();
        if (selectedRows.Length == 0) return;

        var targets = ResolveBulkMoveTargets(fromId, selectedRows);
        if (targets.Length == 0)
        {
            SetStatus(UiText.Get("先在这个壁纸集中新建其他文件夹。"));
            return;
        }

        var folderIds = selectedRows.Select(static r => r.Folder?.Id).OfType<Guid>().ToArray();
        var itemKeys = selectedRows.Select(static r => r.Item?.Key).OfType<string>().ToArray();
        Guid currentRoot = _store.PathTo(fromId)[0].Id;

        var menu = UiFlyouts.CreateMenu(FlyoutPlacementMode.BottomEdgeAlignedLeft);
        bool addedOtherSetSeparator = false;
        bool hasSameSet = false;
        foreach (var target in targets)
        {
            bool isOtherSet = _store.PathTo(target.Id)[0].Id != currentRoot;
            if (!isOtherSet) hasSameSet = true;
            if (isOtherSet && hasSameSet && !addedOtherSetSeparator)
            {
                menu.Items.Add(new MenuFlyoutSeparator());
                addedOtherSetSeparator = true;
            }
            var item = new MenuFlyoutItem
            {
                Text = target.Label,
                Icon = new SymbolIcon(Symbol.Folder)
            };
            Guid destinationId = target.Id;
            string destinationLabel = target.Label;
            item.Click += (_, _) =>
            {
                int moved = 0;
                ChangeDirectory(() =>
                {
                    moved = _store.MoveItemsAndFolders(fromId, destinationId, folderIds, itemKeys);
                    _onSetsChanged?.Invoke();
                });
                if (moved > 0) SetStatus(UiText.Format($"已移到「{destinationLabel}」（{moved:N0} 项）。"));
            };
            menu.Items.Add(item);
        }
        menu.ShowAt(anchor);
    }

    private async void RemoveSelectedFromSet_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || !_loaded || _isDisposed || _isUnloaded || App.Current.IsExiting || Visibility != Visibility.Visible
            || _folderId is not { } fromId)
            return;
        var selectedRows = SelectedSetRows();
        if (selectedRows.Length == 0) return;

        var folderIds = selectedRows.Select(static r => r.Folder?.Id).OfType<Guid>().ToArray();
        var itemKeys = selectedRows.Select(static r => r.Item?.Key).OfType<string>().ToArray();

        try
        {
            if (folderIds.Length > 0)
            {
                string body = itemKeys.Length > 0
                    ? UiText.Format($"将移除 {itemKeys.Length:N0} 张壁纸引用，并删除 {folderIds.Length:N0} 个子文件夹及其引用。")
                    : UiText.Format($"将删除选中的 {folderIds.Length:N0} 个子文件夹及其引用。");
                var bodyText = new TextBlock
                {
                    Text = body,
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 21,
                    IsTextSelectionEnabled = true
                };
                Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(bodyText, FontNumeralAlignment.Tabular);
                var dialog = SetDialog(UiText.Get("移出此集"),
                    bodyText,
                    UiText.Get("移除"), ContentDialogButton.Close);
                if (await TryShowSetDialogAsync(dialog) != ContentDialogResult.Primary) return;
                if (_isDisposed || _isUnloaded || App.Current.IsExiting || Visibility != Visibility.Visible
                    || !_loaded || _folderId != fromId)
                    return;
            }

            int removedItems = 0;
            ChangeDirectory(() =>
            {
                if (itemKeys.Length > 0)
                    removedItems = _store.RemoveWallpapers(fromId, itemKeys);
                foreach (var fid in folderIds)
                    _store.RemoveFolder(fid);
                _onSetsChanged?.Invoke();
            });
            int totalRemoved = removedItems + folderIds.Length;
            if (totalRemoved > 0 && !_isDisposed && !_isUnloaded && !App.Current.IsExiting)
                SetStatus(UiText.Format($"已移出 {totalRemoved:N0} 项。"));
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            System.Diagnostics.Debug.WriteLine($"RemoveSelectedFromSet_Click skipped after unload/close: {ex.Message}");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"RemoveSelectedFromSet_Click failed: {ex.Message}");
            if (!_isDisposed && !_isUnloaded && !App.Current.IsExiting)
                SetStatus(UiText.Format($"无法保存壁纸集。{ex.Message}"));
        }
    }

    private void FreezeSelectedSmartSets_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || !_loaded) return;
        var smartSets = SelectedSetRows()
            .Select(static r => r.Folder)
            .OfType<WallpaperSetFolder>()
            .Where(static f => f.Kind == WallpaperSetKind.SmartFilter && f.SmartQuery is not null)
            .ToArray();
        if (smartSets.Length == 0) return;

        int frozen = 0;
        ChangeDirectory(() =>
        {
            foreach (var smart in smartSets)
            {
                var items = _model.EvaluateSmartSet(smart.SmartQuery!, respectCurrentAgeRatings: true)
                    .Select(MainViewModel.ToWallpaperSetItem)
                    .Where(static item => !string.IsNullOrWhiteSpace(item.Key))
                    .ToArray();
                string copyName = UiText.Format($"{smart.Name}（手动）");
                _store.FreezeSmartSetToManual(smart.Id, copyName, items);
                frozen++;
            }
            _onSetsChanged?.Invoke();
        });
        if (frozen > 0) SetStatus(UiText.Format($"已复制 {frozen:N0} 个智能集为手动集。"));
    }
}
