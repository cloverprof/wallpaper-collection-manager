using Microsoft.UI.Xaml.Controls.Primitives;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private readonly record struct BatchToolbarSlot(
        BatchToolbarAction Action,
        FrameworkElement Container,
        Button Button);

    private Grid? _batchToolbar;
    private StackPanel? _batchPrimaryStrip;
    private Button? _batchMoreButton;
    private Button? _batchSelectAllButton;
    private Button? _batchTagsButton;
    private Button? _batchGroupButton;
    private Button? _batchHideButton;
    private Button? _batchUnsubscribeButton;
    private FrameworkElement? _batchUnsubscribeHost;
    private TextBlock? _batchSelectionCount;
    private BatchToolbarSlot[] _batchSlots = [];
    private double[] _batchSlotWidths = [];
    private double _batchMoreWidth;
    private double _lastBatchToolbarWidth;
    private int _batchOverflowStartIndex = BatchToolbarLayout.PriorityOrder.Length;

    private WallpaperGalleryEntry[] SelectedGalleryEntries()
    {
        var selected = WallpaperList.SelectedItems.ToHashSet();
        return WallpaperList.Items.OfType<WallpaperGalleryEntry>().Where(selected.Contains).ToArray();
    }

    private BatchSelectionSummary ComputeBatchSelectionSummary(out WallpaperGalleryEntry[] entries, out WallpaperInfo[] expanded, out FacetKey[][] pinnedFolderPaths)
    {
        entries = SelectedGalleryEntries();
        expanded = ResolveGalleryPlaylistSelection(entries).Wallpapers;
        int folderCount = 0;
        int directWallpaperCount = 0;
        var directWallpapers = new HashSet<WallpaperInfo>();
        var pinned = new List<FacetKey[]>();
        FacetKey[] parentPath = _folderPath.Filters;

        foreach (var entry in entries)
        {
            if (entry.Folder is { } folder)
            {
                folderCount++;
                FacetKey[] folderPath = [.. parentPath, folder.Key];
                if (ViewModel.ClassificationCoverFor(folderPath) is not null)
                    pinned.Add(folderPath);
            }
            else if (entry.Wallpaper is { } wallpaper)
            {
                directWallpaperCount++;
                directWallpapers.Add(wallpaper);
            }
        }

        int directExpandedCount = expanded.Count(directWallpapers.Contains);
        int workshopCount = expanded
            .Select(WorkshopSubscriptions.IdOf)
            .Where(static id => id != 0)
            .Distinct()
            .Count();
        long totalBytes = expanded.Length > 0 ? ViewModel.TotalDiskSizeOf(expanded) : 0;
        pinnedFolderPaths = pinned.ToArray();
        return new BatchSelectionSummary(
            folderCount,
            directWallpaperCount,
            expanded.Length,
            directExpandedCount,
            pinnedFolderPaths.Length,
            workshopCount,
            totalBytes);
    }

    private void ShowBatchToolbar()
    {
        if (_batchToolbar == null && _batchToolbarContainer != null)
        {
            _batchPrimaryStrip = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center
            };

            _batchSelectAllButton = CreateBatchButton(UiText.Get("全选"), UiText.Get("选中当前显示的壁纸和文件夹。"), SelectAllButton_Click);
            _batchTagsButton = CreateBatchButton(UiText.Get("批量标签…"), UiText.Get("批量添加或移除标签、清除覆盖、设置分级或加入壁纸集。"), BatchAddTagsButton_Click);
            _addToPlaylistButton = CreateBatchButton(UiText.Get("加入播放列表"), UiText.Get("把选中的壁纸和文件夹里的壁纸加入播放列表。"), AddToPlaylistButton_Click);
            _batchGroupButton = CreateBatchButton(UiText.Get("加入分组"), UiText.Get("选择本地分组，整理所选壁纸及文件夹内壁纸。"), AddToGroupButton_Click);
            _batchHideButton = CreateBatchButton(UiText.Get("暂时隐藏"), UiText.Get("暂时移走所选壁纸及文件夹内壁纸，可撤销或重载壁纸库恢复。"), BatchHideButton_Click);
            _batchUnsubscribeButton = CreateBatchButton(UiText.Get("取消订阅…"), UiText.Get("先核对所选壁纸，再从当前 Steam 账号取消工坊订阅。"), BatchUnsubscribeButton_Click);
            _workshopFavoritesButton = CreateBatchButton(UiText.Get("我的收藏"), UiText.Get("筛选 Wallpaper Engine 收藏，或批量更改所选壁纸的收藏状态。"), WorkshopFavoritesButton_Click);

            // Transparent wrapper lets disabled "取消订阅…" still show hover ToolTip ("所选均为本地壁纸").
            _batchUnsubscribeHost = new Border
            {
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
                Child = _batchUnsubscribeButton
            };

            _batchSlots =
            [
                new(BatchToolbarAction.SelectAll, _batchSelectAllButton, _batchSelectAllButton),
                new(BatchToolbarAction.Tags, _batchTagsButton, _batchTagsButton),
                new(BatchToolbarAction.AddToPlaylist, _addToPlaylistButton, _addToPlaylistButton),
                new(BatchToolbarAction.AddToGroup, _batchGroupButton, _batchGroupButton),
                new(BatchToolbarAction.Hide, _batchHideButton, _batchHideButton),
                new(BatchToolbarAction.Unsubscribe, _batchUnsubscribeHost, _batchUnsubscribeButton),
                new(BatchToolbarAction.Favorites, _workshopFavoritesButton, _workshopFavoritesButton)
            ];

            foreach (var slot in _batchSlots)
                _batchPrimaryStrip.Children.Add(slot.Container);

            _batchMoreButton = CreateBatchButton(UiText.Get("更多"), UiText.Get("更多批量操作与溢出项。"), BatchMoreButton_Click);
            var moreLabel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center
            };
            moreLabel.Children.Add(new TextBlock { Text = UiText.Get("更多"), VerticalAlignment = VerticalAlignment.Center });
            moreLabel.Children.Add(new FontIcon { Glyph = "\uE70D", FontSize = 10, VerticalAlignment = VerticalAlignment.Center });
            _batchMoreButton.Content = moreLabel;
            _batchMoreButton.VerticalAlignment = VerticalAlignment.Center;

            _batchToolbar = new Grid { ColumnSpacing = 8 };
            _batchToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _batchToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _batchToolbar.Children.Add(_batchPrimaryStrip);
            Grid.SetColumn(_batchMoreButton, 1);
            _batchToolbar.Children.Add(_batchMoreButton);

            _batchSelectionCount = new TextBlock
            {
                FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            };
            var toolbarContent = new StackPanel { Spacing = 6 };
            toolbarContent.Children.Add(_batchSelectionCount);
            toolbarContent.Children.Add(_batchToolbar);

            var toolbar = new Border
            {
                Margin = new Thickness(16, 0, 16, 8),
                Padding = new Thickness(12, 8, 12, 10),
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                Background = LookupGlassBrush("GlassInputBgBrush") ?? ThemeService.Brush("SurfaceBrush"),
                BorderBrush = LookupGlassBrush("GlassInputBorderBrush") ?? ThemeService.Brush("BorderBrush"),
                Child = toolbarContent
            };
            _batchToolbarContainer.Children.Clear();
            _batchToolbarContainer.Children.Add(toolbar);
            WallpaperList.SelectionChanged += (_, _) =>
            {
                SyncRealizedSelectionState();
                if (!_restoringBatchSelection) UpdateBatchToolbarState();
            };

            MeasureBatchToolbarSlots();
            _lastBatchToolbarWidth = Workspace.ActualWidth > 0 ? Workspace.ActualWidth : CategoryBar.ActualWidth;
            UpdateBatchToolbarState();
            UpdateBatchToolbarLayout(_lastBatchToolbarWidth);
            _batchToolbarContainer.Visibility = Visibility.Visible;
        }
        else if (_batchToolbar != null && _batchToolbarContainer != null)
        {
            _batchToolbar.Visibility = Visibility.Visible;
            _batchToolbarContainer.Visibility = Visibility.Visible;
            UpdateBatchToolbarState();
            UpdateBatchToolbarLayout(_lastBatchToolbarWidth > 0 ? _lastBatchToolbarWidth : (Workspace.ActualWidth > 0 ? Workspace.ActualWidth : CategoryBar.ActualWidth));
        }
    }

    private void MeasureBatchToolbarSlots()
    {
        if (_batchSlots.Length == 0 || _batchMoreButton is null) return;
        var infinite = new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity);
        _batchSlotWidths = new double[_batchSlots.Length];
        for (int i = 0; i < _batchSlots.Length; i++)
        {
            var el = _batchSlots[i].Container;
            var prev = el.Visibility;
            el.Visibility = Visibility.Visible;
            el.Measure(infinite);
            _batchSlotWidths[i] = Math.Ceiling(el.DesiredSize.Width);
            el.Visibility = prev;
        }

        _batchMoreButton.Measure(infinite);
        _batchMoreWidth = Math.Ceiling(_batchMoreButton.DesiredSize.Width);
    }

    private void UpdateBatchToolbarLayout(double width)
    {
        if (_batchToolbar is null || _batchSlots.Length == 0) return;
        _lastBatchToolbarWidth = width;
        if (_batchSlotWidths.Length != _batchSlots.Length || _batchMoreWidth <= 0)
            MeasureBatchToolbarSlots();

        // Subtract container outer horizontal margin (16+16), border padding (12+12), border stroke (1+1).
        double innerWidth = Math.Max(0, width - 58);
        int visibleCount = BatchToolbarLayout.ComputeVisiblePrimaryCount(innerWidth, _batchSlotWidths, _batchMoreWidth, spacing: 6, moreGap: 8);
        _batchOverflowStartIndex = visibleCount;

        for (int i = 0; i < _batchSlots.Length; i++)
            _batchSlots[i].Container.Visibility = i < visibleCount ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateBatchToolbarState()
    {
        if (!_isBatchMode || _batchToolbar is null || _batchSelectionCount is null) return;

        var summary = ComputeBatchSelectionSummary(out _, out _, out _);
        int totalSelected = WallpaperList.SelectedItems.Count;
        bool allSelected = totalSelected > 0 && totalSelected == WallpaperList.Items.Count;

        _batchSelectionCount.Text = summary.FormatHeader(ViewModel.WorkshopFavoriteFilter is not null);
        ToolTipService.SetToolTip(_batchSelectionCount, _batchSelectionCount.Text);

        if (_batchSelectAllButton is not null)
        {
            string nextLabel = allSelected ? UiText.Get("清空选择") : UiText.Get("全选");
            bool labelChanged = !string.Equals(_batchSelectAllButton.Content as string, nextLabel, StringComparison.Ordinal);
            _batchSelectAllButton.Content = nextLabel;
            ToolTipService.SetToolTip(_batchSelectAllButton, allSelected ? UiText.Get("取消当前批量选择。") : UiText.Get("选中当前显示的壁纸和文件夹。"));
            _batchSelectAllButton.IsEnabled = WallpaperList.Items.Count > 0;
            if (labelChanged && _batchSlotWidths.Length > 0)
            {
                _batchSelectAllButton.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                _batchSlotWidths[0] = Math.Ceiling(_batchSelectAllButton.DesiredSize.Width);
                if (_lastBatchToolbarWidth > 0) UpdateBatchToolbarLayout(_lastBatchToolbarWidth);
            }
        }

        if (_batchTagsButton is not null) _batchTagsButton.IsEnabled = summary.HasSelection;
        if (_addToPlaylistButton is not null) _addToPlaylistButton.IsEnabled = summary.HasSelection;
        if (_batchGroupButton is not null) _batchGroupButton.IsEnabled = summary.HasSelection;
        if (_batchHideButton is not null) _batchHideButton.IsEnabled = summary.HasSelection;
        if (_batchUnsubscribeButton is not null)
        {
            _batchUnsubscribeButton.IsEnabled = BatchToolbarLayout.IsUnsubscribeEnabled(summary);
            string tip = BatchToolbarLayout.GetUnsubscribeTooltip(summary);
            ToolTipService.SetToolTip(_batchUnsubscribeButton, tip);
            if (_batchUnsubscribeHost is not null)
                ToolTipService.SetToolTip(_batchUnsubscribeHost, tip);
        }
        if (_workshopFavoritesButton is not null) _workshopFavoritesButton.IsEnabled = !ViewModel.IsLoading;
    }

    private void BatchMoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (_batchOperationRunning || XamlRoot is null || sender is not FrameworkElement anchor) return;

        var summary = ComputeBatchSelectionSummary(out var entries, out var expanded, out var pinnedFolderPaths);
        var menu = UiFlyouts.CreateMenu(FlyoutPlacementMode.BottomEdgeAlignedRight);

        var overflow = BatchToolbarLayout.ComputeOverflowActions(_batchOverflowStartIndex);
        if (overflow.Length > 0)
        {
            foreach (var action in overflow)
                AddOverflowActionMenuItem(menu.Items, action, entries, expanded, summary, anchor);
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        // Fixed upper section: rename, wallpaper config, export share pack.
        var renameItem = new MenuFlyoutItem
        {
            Text = UiText.Get("批量改名…"),
            Icon = new SymbolIcon(Symbol.Rename),
            IsEnabled = summary.HasSelection
        };
        ToolTipService.SetToolTip(renameItem, UiText.Get("按标签为所选壁纸及文件夹内壁纸批量生成显示名。"));
        renameItem.Click += async (_, _) =>
        {
            try { await OpenBatchNamingForSelectionAsync(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ShowToastNotification(UiText.Get("无法打开命名窗口"), ex.Message);
            }
        };
        menu.Items.Add(renameItem);

        menu.Items.Add(ArchiveRatingMenus.CreateSubmenu(
            expanded,
            ViewModel,
            XamlRoot,
            onChanged: () => UpdateUI(),
            showToast: (title, msg, actionText, action) =>
            {
                if (actionText is not null && action is not null) ShowToastNotification(title, msg, actionText, action);
                else ShowToastNotification(title, msg);
            },
            findHostPage: () => this));

        var configItem = new MenuFlyoutItem
        {
            Text = UiText.Get("壁纸配置…"),
            Icon = new FontIcon { Glyph = "\uE9E9" },
            IsEnabled = summary.HasSelection && expanded.Length > 0
        };
        ToolTipService.SetToolTip(configItem, UiText.Get("打开壁纸配置面板并作用到所选壁纸。"));
        configItem.Click += async (_, _) =>
        {
            try { await OpenBatchWallpaperConfigAsync(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ShowToastNotification(UiText.Get("错误"), ex.Message);
            }
        };
        menu.Items.Add(configItem);

        var exportShareItem = new MenuFlyoutItem
        {
            Text = UiText.Get("导出分享包…"),
            Icon = new SymbolIcon(Symbol.Share),
            IsEnabled = BatchToolbarLayout.IsSharePackExportEnabled(summary)
        };
        ToolTipService.SetToolTip(exportShareItem, BatchToolbarLayout.GetSharePackExportTooltip(summary));
        exportShareItem.Click += async (_, _) =>
        {
            try
            {
                var workshopOnly = expanded.Where(static w => WorkshopSubscriptions.IdOf(w) != 0).ToArray();
                if (workshopOnly.Length == 0)
                {
                    ShowToastNotification(UiText.Get("导出壁纸分享包"), UiText.Get("所选均为本地壁纸"));
                    return;
                }
                await OpenSharePackExportAsync(workshopOnly, UiText.Get("已选壁纸"));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ShowToastNotification(UiText.Get("导出失败"), ex.Message);
            }
        };
        menu.Items.Add(exportShareItem);

        menu.Items.Add(new MenuFlyoutSeparator());

        // Scoped multi-pin batch actions for selected folders and/or wallpapers.
        if (summary.HasSelection && CurrentGalleryPinScope() is { } batchPinScope)
        {
            var selectedKeys = entries.Select(EntryPinItemKey)
                .Where(static k => !string.IsNullOrEmpty(k))
                .Select(static k => k!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var unpinnedKeys = selectedKeys.Where(k => !ViewModel.IsItemPinned(batchPinScope, k)).ToArray();
            var pinnedKeys = selectedKeys.Where(k => ViewModel.IsItemPinned(batchPinScope, k)).ToArray();

            if (unpinnedKeys.Length > 0)
            {
                var pinBatchItem = new MenuFlyoutItem
                {
                    Text = UiText.Get("在此层置顶"),
                    Icon = new FontIcon { Glyph = "\uE718" }
                };
                ToolTipService.SetToolTip(pinBatchItem, UiText.Get("将所选文件夹或壁纸按当前选择顺序固定在当前层级最前。"));
                pinBatchItem.Click += (_, _) => RunBatchPinItems(batchPinScope, unpinnedKeys, pin: true);
                menu.Items.Add(pinBatchItem);
            }

            if (pinnedKeys.Length > 0)
            {
                var unpinBatchItem = new MenuFlyoutItem
                {
                    Text = UiText.Get("取消此层置顶"),
                    Icon = new FontIcon { Glyph = "\uE77A" }
                };
                ToolTipService.SetToolTip(unpinBatchItem, UiText.Get("取消所选项目在当前层级的置顶状态。"));
                unpinBatchItem.Click += (_, _) => RunBatchPinItems(batchPinScope, pinnedKeys, pin: false);
                menu.Items.Add(unpinBatchItem);
            }

            if (unpinnedKeys.Length > 0 || pinnedKeys.Length > 0)
                menu.Items.Add(new MenuFlyoutSeparator());
        }

        // Conditional lower section: reset auto cover only appears when at least 1 selected folder has a custom cover.
        if (BatchToolbarLayout.ShouldShowResetAutoCover(summary))
        {
            var resetCoverItem = new MenuFlyoutItem
            {
                Text = BatchSelectionSummary.FormatResetCoverMenuText(summary.PinnedFolderCount),
                Icon = new SymbolIcon(Symbol.Refresh)
            };
            ToolTipService.SetToolTip(resetCoverItem, UiText.Get("清除所选文件夹的自定义封面，恢复自动选择与封面轮换。"));
            var pathsSnapshot = pinnedFolderPaths;
            resetCoverItem.Click += (_, _) => RunBatchResetFolderCovers(pathsSnapshot);
            menu.Items.Add(resetCoverItem);
        }

        // Single authoritative entry point for clearing theme cache in batch mode.
        var clearCacheItem = new MenuFlyoutItem
        {
            Text = UiText.Get("清理主题缓存…"),
            Icon = new SymbolIcon(Symbol.Delete),
            IsEnabled = summary.HasSelection && expanded.Length > 0
        };
        ToolTipService.SetToolTip(clearCacheItem, UiText.Get("清理所选壁纸（含文件夹内壁纸）的主题跟随缓存，默认保留手动取景/配色。"));
        clearCacheItem.Click += async (_, _) =>
        {
            try { await ClearSelectedThemeCacheAsync(expanded); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ShowToastNotification(UiText.Get("错误"), ex.Message);
            }
        };
        menu.Items.Add(clearCacheItem);

        menu.ShowAt(anchor);
    }

    private void AddOverflowActionMenuItem(
        IList<MenuFlyoutItemBase> items,
        BatchToolbarAction action,
        WallpaperGalleryEntry[] entries,
        WallpaperInfo[] expanded,
        BatchSelectionSummary summary,
        FrameworkElement anchor)
    {
        switch (action)
        {
            case BatchToolbarAction.SelectAll:
            {
                bool allSelected = WallpaperList.SelectedItems.Count > 0 && WallpaperList.SelectedItems.Count == WallpaperList.Items.Count;
                var selectAll = new MenuFlyoutItem
                {
                    Text = allSelected ? UiText.Get("清空选择") : UiText.Get("全选"),
                    Icon = new SymbolIcon(allSelected ? Symbol.ClearSelection : Symbol.SelectAll),
                    IsEnabled = WallpaperList.Items.Count > 0
                };
                selectAll.Click += (_, _) => SelectAllButton_Click(anchor, new RoutedEventArgs());
                items.Add(selectAll);
                break;
            }
            case BatchToolbarAction.Tags:
            {
                var tags = new MenuFlyoutItem
                {
                    Text = UiText.Get("批量标签…"),
                    Icon = new SymbolIcon(Symbol.Tag),
                    IsEnabled = summary.HasSelection
                };
                tags.Click += (_, _) => DispatcherQueue.TryEnqueue(() => BatchAddTagsButton_Click(anchor, new RoutedEventArgs()));
                items.Add(tags);
                break;
            }
            case BatchToolbarAction.AddToPlaylist:
            {
                var playlistSub = new MenuFlyoutSubItem
                {
                    Text = UiText.Get("加入播放列表"),
                    Icon = new SymbolIcon(Symbol.Add),
                    IsEnabled = summary.HasSelection
                };
                PopulatePlaylistTargets(playlistSub.Items, new PlaylistSelection(expanded));
                items.Add(playlistSub);
                break;
            }
            case BatchToolbarAction.AddToGroup:
            {
                var groupSub = new MenuFlyoutSubItem
                {
                    Text = UiText.Get("加入分组"),
                    Icon = new SymbolIcon(Symbol.Folder),
                    IsEnabled = summary.HasSelection && !_editingClassification
                };
                PopulateAddToGroupMenuItems(groupSub.Items);
                items.Add(groupSub);
                break;
            }
            case BatchToolbarAction.Hide:
            {
                var hide = new MenuFlyoutItem
                {
                    Text = UiText.Get("暂时隐藏"),
                    Icon = new FontIcon { Glyph = "\uED1A" },
                    IsEnabled = summary.HasSelection
                };
                hide.Click += (_, _) => BatchHideButton_Click(anchor, new RoutedEventArgs());
                items.Add(hide);
                break;
            }
            case BatchToolbarAction.Unsubscribe:
            {
                var unsub = new MenuFlyoutItem
                {
                    Text = UiText.Get("取消订阅…"),
                    Icon = new SymbolIcon(Symbol.Remove),
                    IsEnabled = BatchToolbarLayout.IsUnsubscribeEnabled(summary)
                };
                ToolTipService.SetToolTip(unsub, BatchToolbarLayout.GetUnsubscribeTooltip(summary));
                unsub.Click += (_, _) => BatchUnsubscribeButton_Click(anchor, new RoutedEventArgs());
                items.Add(unsub);
                break;
            }
            case BatchToolbarAction.Favorites:
            {
                var favs = new MenuFlyoutItem
                {
                    Text = UiText.Get("我的收藏"),
                    Icon = new SymbolIcon(Symbol.OutlineStar),
                    IsEnabled = !ViewModel.IsLoading
                };
                favs.Click += (_, _) => DispatcherQueue.TryEnqueue(() => WorkshopFavoritesButton_Click(anchor, new RoutedEventArgs()));
                items.Add(favs);
                break;
            }
        }
    }

    private void RunBatchPinItems(string scope, string[] keys, bool pin)
    {
        if (keys.Length == 0) return;
        try
        {
            string description = pin
                ? UiText.Format($"在此层置顶 {keys.Length:N0} 项")
                : UiText.Format($"取消此层置顶 {keys.Length:N0} 项");
            bool changed = pin
                ? ViewModel.PinItemsInScope(scope, keys, description)
                : ViewModel.UnpinItemsInScope(scope, keys, description);
            if (!changed) return;
            UiSoundService.Shared.Play(pin ? UiSoundCue.Confirm : UiSoundCue.SoftBack);
            UpdateUI();
            ShowBatchUndoToast(
                pin ? UiText.Get("已在此层置顶") : UiText.Get("已取消此层置顶"),
                pin
                    ? UiText.Format($"已置顶 {keys.Length:N0} 项（Ctrl+Z 可撤销）。")
                    : UiText.Format($"已取消 {keys.Length:N0} 项的置顶（Ctrl+Z 可撤销）。"));
        }
        catch (Exception ex) when (IsClassificationError(ex) || IsBatchError(ex))
        {
            UiSoundService.Shared.Play(UiSoundCue.SoftBack);
            ShowToastNotification(UiText.Get("置顶保存失败"), ex.Message);
        }
    }

    private void RunBatchResetFolderCovers(FacetKey[][] paths)
    {
        try
        {
            int reset = ViewModel.ResetClassificationFolderCovers(paths);
            if (reset <= 0) return;

            UiSoundService.Shared.Play(UiSoundCue.Confirm);
            UpdateUI();
            bool rotationActive = ThemeService.Active.Current.CanRotate && ThemeService.Active.Animations;
            string message = BatchSelectionSummary.FormatResetCoverToast(reset, rotationActive);
            long? undoToken = ViewModel.UndoManager.PeekToken;
            ShowClassificationNotice(message, undoToken: undoToken, showToast: false);
            if (undoToken is { } token)
            {
                ShowToastNotification(UiText.Get("已恢复自动封面"), message, UiText.Get("撤销"), () =>
                {
                    if (ViewModel.UndoManager.MatchesTop(token))
                        PerformUndo();
                });
            }
            else
            {
                ShowToastNotification(UiText.Get("已恢复自动封面"), message);
            }
        }
        catch (Exception ex) when (IsClassificationError(ex) || IsBatchError(ex))
        {
            UiSoundService.Shared.Play(UiSoundCue.SoftBack);
            ShowToastNotification(UiText.Get("错误"), UiText.Format($"封面保存失败。{ex.Message}"));
        }
    }

    private void HideBatchToolbar()
    {
        if (_batchToolbar != null)
            _batchToolbar.Visibility = Visibility.Collapsed;
        if (_batchToolbarContainer != null)
            _batchToolbarContainer.Visibility = Visibility.Collapsed;
    }

    private Button CreateBatchButton(string text, string description, RoutedEventHandler clickHandler)
    {
        var button = new Button
        {
            Content = text,
            Height = 30,
            Padding = new Thickness(9, 0, 9, 0),
            CornerRadius = new CornerRadius(6)
        };
        if (Application.Current.Resources.TryGetValue("GlassGhostButtonStyle", out object? styleObj) && styleObj is Style ghostStyle)
            button.Style = ghostStyle;
        button.Click += clickHandler;
        ToolTipService.SetToolTip(button, description);
        return button;
    }

    private void AddToGroupButton_Click(object sender, RoutedEventArgs e)
    {
        if (_batchOperationRunning || _editingClassification) return;
        try
        {
            if (_wallpaperList != null && _wallpaperList.SelectedItems.Count > 0)
            {
                var groupMenu = UiFlyouts.CreateMenu();
                PopulateAddToGroupMenuItems(groupMenu.Items);
                groupMenu.ShowAt(sender as FrameworkElement);
            }
            else
            {
                ShowToastNotification(UiText.Get("提示"), UiText.Get("请先选择要添加到分组的壁纸"));
            }
        }
        catch (Exception ex)
        {
            ShowToastNotification(UiText.Get("错误"), UiText.Format($"批量添加分组失败: {ex.Message}"));
        }
    }

    private void PopulateAddToGroupMenuItems(IList<MenuFlyoutItemBase> items)
    {
        var vm = ViewModel;
        var favorites = App.Current.Services.GetService(typeof(IFavoritesService)) as IFavoritesService;
        var existingGroups = (favorites?.GetAllGroups() ?? vm.Groups)
            .Where(g => !string.Equals(g, "All", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(g, "Favorites", StringComparison.OrdinalIgnoreCase))
            .OrderBy(g => g, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

        foreach (var group in existingGroups)
        {
            var groupItem = new MenuFlyoutItem { Text = group };
            groupItem.Click += (_, _) => AddSelectedWallpapersToGroup(group);
            items.Add(groupItem);
        }

        if (items.Count > 0) items.Add(new MenuFlyoutSeparator());

        var newGroupItem = new MenuFlyoutItem { Text = UiText.Get("新建分组") };
        newGroupItem.Click += async (_, _) =>
        {
            if (_batchOperationRunning || _editingClassification || XamlRoot is null) return;
            _batchOperationRunning = true;
            try
            {
                var normalizedExisting = existingGroups.Select(WallpaperItem.NormalizeGroupName)
                    .ToHashSet(StringComparer.InvariantCultureIgnoreCase);
                var dlg = new InputDialog
                {
                    TitleText = UiText.Get("新建分组"),
                    Input = string.Empty,
                    RequireNonEmpty = true,
                    Validator = text =>
                    {
                        string normalized = WallpaperItem.NormalizeGroupName(text);
                        if (normalized.Length == 0) return UiText.Get("名称不能为空");
                        if (string.Equals(normalized, "All", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(normalized, "Favorites", StringComparison.OrdinalIgnoreCase)
                            || normalizedExisting.Contains(normalized))
                            return UiText.Get("分组已存在");
                        return null;
                    }
                };

                if (await dlg.ShowCenteredAsync())
                {
                    string groupName = WallpaperItem.NormalizeGroupName(dlg.Input);
                    if (groupName.Length > 0)
                    {
                        vm.AddGroup(groupName);
                        AddSelectedWallpapersToGroup(groupName);
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ShowToastNotification(UiText.Get("错误"), UiText.Format($"批量添加分组失败: {ex.Message}"));
            }
            finally
            {
                _batchOperationRunning = false;
            }
        };
        items.Add(newGroupItem);
    }

    private void AddSelectedWallpapersToGroup(string groupName)
    {
        try
        {
            if (_wallpaperList == null || _wallpaperList.SelectedItems.Count == 0) return;
            var summary = ComputeBatchSelectionSummary(out _, out var selected, out _);
            if (selected.Length == 0) return;

            int added = ViewModel.AddWallpapersToGroup(selected, groupName);
            ViewModel.RefreshGroupsAndFilter();
            string message = BatchSelectionSummary.FormatGroupToast(added, summary.SelectedFolderCount, groupName);
            long? undoToken = ViewModel.UndoManager.PeekToken;
            if (added > 0 && undoToken is { } token)
            {
                ShowToastNotification(UiText.Get("成功"), message, UiText.Get("撤销"), () =>
                {
                    if (ViewModel.UndoManager.MatchesTop(token))
                        PerformUndo();
                });
            }
            else
            {
                ShowToastNotification(UiText.Get("成功"), message);
            }
        }
        catch (Exception ex)
        {
            ShowToastNotification(UiText.Get("错误"), UiText.Format($"添加到分组失败: {ex.Message}"));
        }
    }

    private void BatchHideButton_Click(object sender, RoutedEventArgs e)
    {
        if (_batchOperationRunning) return;
        var summary = ComputeBatchSelectionSummary(out _, out var selected, out _);
        if (selected.Length == 0)
        {
            ShowToastNotification(UiText.Get("提示"), UiText.Get("请先选择要隐藏的壁纸。"));
            return;
        }

        try
        {
            WallpaperList.SelectedItems.Clear();
            int count = ViewModel.RemoveWallpapers(selected, temporaryHide: true);
            UpdateUI();
            if (count <= 0) return;

            string message = BatchSelectionSummary.FormatHideToast(count, summary.SelectedFolderCount);
            long? undoToken = ViewModel.UndoManager.PeekToken;
            if (undoToken is { } token)
            {
                ShowToastNotification(UiText.Get("已隐藏"), message, UiText.Get("撤销"), () =>
                {
                    if (ViewModel.UndoManager.MatchesTop(token))
                        PerformUndo();
                });
            }
            else
            {
                ShowToastNotification(UiText.Get("已隐藏"), message);
            }
        }
        catch (Exception error)
        {
            ShowToastNotification(UiText.Get("错误"), UiText.Format($"批量隐藏失败。{error.Message}"));
        }
    }

    private void SelectAllButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_wallpaperList == null) return;
            if (_wallpaperList.SelectedItems.Count == _wallpaperList.Items.Count)
                _wallpaperList.SelectedItems.Clear();
            else
                _wallpaperList.SelectAll();
        }
        catch (Exception ex)
        {
            ShowToastNotification(UiText.Get("错误"), UiText.Format($"全选失败: {ex.Message}"));
        }
    }
}
