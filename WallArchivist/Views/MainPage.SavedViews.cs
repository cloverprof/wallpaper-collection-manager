using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using WallArchivist.Classification;
using WallArchivist.Services;
using WallArchivist.ViewModels;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private const int MaxVisiblePinnedItems = 6;

    private bool _applyingSavedGalleryView;
    private Guid? _activeSmartSetId;
    private string _lastPinnedViewsSignature = "";
    private string _lastSmartSetSaveHostSignature = "";

    private SmartSetQuery CaptureCurrentSmartSetQuery()
    {
        bool hasWorkshopFav = ViewModel.WorkshopFavoriteFilter is not null;
        ulong[]? workshopFavIds = hasWorkshopFav
            ? ViewModel.WorkshopFavoriteFilter!.Take(SmartSetQuery.MaxFavoriteIds).ToArray()
            : null;

        // Preserve null (do not override global sort) vs [] (explicit default order) vs [...].
        GallerySortRule[]? sortRules = ViewModel.GallerySortRules.Count > 0
            ? ViewModel.GallerySortRules.ToArray()
            : (ViewModel.HasActiveViewSortOverride ? [] : null);

        return SmartSetQuery.Normalize(new SmartSetQuery(
            _folderPath.Folders.Select(folder => new SavedGalleryFolder(folder.Key, folder.Name)).ToArray(),
            new Dictionary<int, FacetKind>(_folderPath.Groupings),
            _searchChips.CommittedTokens.ToArray(),
            ClassificationFolderSearch.Text ?? "",
            ClassificationPanel.Visibility == Visibility.Visible,
            _showFolderWallpapers,
            ViewModel.AgeRatings,
            ViewModel.MissingCharacterOnly,
            ViewModel.UnclassifiedOnly,
            ViewModel.ThemeCachedOnly,
            hasWorkshopFav,
            workshopFavIds,
            sortRules));
    }

    private bool TryGetModifiedActiveSmartSet(out WallpaperSetFolder? activeSet, out SmartSetQuery currentQuery)
    {
        activeSet = null;
        currentQuery = CaptureCurrentSmartSetQuery();
        if (_activeSmartSetId is not { } id) return false;
        var found = ViewModel.GetWallpaperSetsStore().Find(id);
        if (found is not { Kind: WallpaperSetKind.SmartFilter, SmartQuery: { } baseline })
        {
            _activeSmartSetId = null;
            return false;
        }
        activeSet = found;
        return !currentQuery.ContentEquals(baseline);
    }

    internal string? ActiveSmartSetScopeOrNull()
    {
        if (_activeSmartSetId is not { } id) return null;
        var found = ViewModel.GetWallpaperSetsStore().Find(id);
        if (found is not { Kind: WallpaperSetKind.SmartFilter, SmartQuery: { } baseline })
        {
            _activeSmartSetId = null;
            return null;
        }
        bool sameOpen = (ClassificationPanel.Visibility == Visibility.Visible) == baseline.ClassificationOpen;
        bool sameFolders = _folderPath.Folders.Select(static f => f.Key)
            .SequenceEqual(baseline.Folders.Select(static f => f.Key));
        FacetKind? baselineGrouping = baseline.Groupings.TryGetValue(baseline.Folders.Length, out var bg)
            ? bg
            : (baseline.Folders.Length == 0 ? FacetKind.Work
                : baseline.Folders[^1].Key.Kind == FacetKind.Work ? FacetKind.Character : null);
        bool sameGrouping = !baseline.ClassificationOpen || _folderPath.Grouping == baselineGrouping;
        return sameOpen && sameFolders && sameGrouping ? PinnedItemsStore.SetScope(id) : null;
    }

    private void UpdateSmartSetSaveHost(bool canSave)
    {
        if (SmartSetSaveHost is null || ViewModel is null) return;
        if (!canSave || ViewModel.IsLoading || _isBatchMode || ViewModel.GeneralSceneryOnly)
        {
            if (SmartSetSaveHost.Visibility != Visibility.Collapsed)
                SmartSetSaveHost.Visibility = Visibility.Collapsed;
            if (_lastSmartSetSaveHostSignature.Length > 0)
            {
                _lastSmartSetSaveHostSignature = "";
                SmartSetSaveHost.Children.Clear();
            }
            return;
        }

        bool isModified = TryGetModifiedActiveSmartSet(out var activeSet, out _);
        string activeName = activeSet?.Name ?? "";
        string sig = $"{(UiText.IsEnglish ? 1 : 0)}|{ThemeService.Active.Current.Theme.Id}|{(isModified ? 1 : 0)}|{activeSet?.Id}|{activeName}";
        SmartSetSaveHost.Visibility = Visibility.Visible;
        if (sig == _lastSmartSetSaveHostSignature) return;
        _lastSmartSetSaveHostSignature = sig;

        SmartSetSaveHost.Children.Clear();
        if (isModified && activeSet is not null)
        {
            string updateLabel = UiText.Format($"更新「{activeSet.Name}」");
            var updateBtn = new Button
            {
                Content = new TextBlock
                {
                    Text = updateLabel,
                    FontSize = 12,
                    MaxWidth = 170,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Foreground = ThemeService.Brush("PrimaryBrush")
                },
                Height = 26,
                Padding = new Thickness(8, 0, 4, 0),
                Background = SharedTransparentBrush,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(6)
            };
            ToolTipService.SetToolTip(updateBtn, UiText.Get("将当前筛选与排序保存回这个智能集"));
            AutomationProperties.SetName(updateBtn, updateLabel);
            var capturedSet = activeSet;
            updateBtn.Click += (_, _) => UpdateActiveSmartSetInPlace(capturedSet);

            var moreBtn = new Button
            {
                Height = 26,
                Width = 22,
                Padding = new Thickness(0),
                Background = SharedTransparentBrush,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(6),
                Content = new FontIcon
                {
                    Glyph = "\uE70D",
                    FontSize = 9,
                    Foreground = ThemeService.Brush("PrimaryBrush")
                }
            };
            string moreLabel = UiText.Get("更多智能集保存选项");
            ToolTipService.SetToolTip(moreBtn, moreLabel);
            AutomationProperties.SetName(moreBtn, moreLabel);
            moreBtn.Click += (_, _) =>
            {
                var menu = UiFlyouts.CreateMenu(FlyoutPlacementMode.BottomEdgeAlignedRight);
                var saveAsNew = new MenuFlyoutItem
                {
                    Text = UiText.Get("另存为新集"),
                    Icon = new FontIcon { Glyph = "\uE792" }
                };
                saveAsNew.Click += (_, _) => ShowSaveSmartSetFlyout(updateBtn);
                menu.Items.Add(saveAsNew);
                menu.ShowAt(moreBtn);
            };

            SmartSetSaveHost.Children.Add(updateBtn);
            SmartSetSaveHost.Children.Add(moreBtn);
            return;
        }

        var saveBtn = new Button
        {
            Content = UiText.Get("保存为智能集"),
            Height = 26,
            Padding = new Thickness(8, 0, 8, 0),
            FontSize = 12,
            Background = SharedTransparentBrush,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            Foreground = ThemeService.Brush("PrimaryBrush")
        };
        ToolTipService.SetToolTip(saveBtn, UiText.Get("将当前筛选、搜索标签与排序保存为动态智能集"));
        AutomationProperties.SetName(saveBtn, UiText.Get("保存为智能集"));
        saveBtn.Click += (_, _) => ShowSaveSmartSetFlyout(saveBtn);
        SmartSetSaveHost.Children.Add(saveBtn);
    }

    private void UpdateActiveSmartSetInPlace(WallpaperSetFolder activeSet)
    {
        try
        {
            var query = CaptureCurrentSmartSetQuery();
            var store = ViewModel.GetWallpaperSetsStore();
            store.UpdateSmartSetQuery(activeSet.Id, query);
            _activeSmartSetId = activeSet.Id;
            _wallpaperSetsView?.ReloadFromDisk();
            RefreshPinnedSavedViews(force: true);
            _lastSmartSetSaveHostSignature = "";
            UpdateActiveFilterStrip();
            UiSoundService.Shared.Play(UiSoundCue.SoftBack);
            ShowToastNotification(UiText.Get("已更新智能集"), activeSet.Name);
        }
        catch (Exception error) when (IsBatchError(error))
        {
            ShowToastNotification(UiText.Get("更新智能集失败"), error.Message);
        }
    }

    private void ShowSaveSmartSetFlyout(FrameworkElement anchor)
    {
        if (ViewModel.IsLoading || _isBatchMode || ViewModel.GeneralSceneryOnly || XamlRoot is null) return;

        var store = ViewModel.GetWallpaperSetsStore();
        var query = CaptureCurrentSmartSetQuery();
        string defaultBase = SmartSetQuery.BuildDefaultName(
            query,
            ShortSortFieldName,
            FormatCompactRatings,
            UiText.Get("新建智能集"));
        string suggestedName = SmartSetQuery.DeduplicateName(defaultBase, n => store.NameInUse(null, n));

        var nameBox = new TextBox
        {
            Header = UiText.Get("名称"),
            Text = suggestedName,
            MaxLength = SmartSetQuery.MaxNameLength,
            PlaceholderText = UiText.Get("输入智能集名称")
        };
        var errorBrush = Application.Current.Resources.TryGetValue("SystemFillColorCriticalBrush", out var critObj)
            && critObj is Microsoft.UI.Xaml.Media.Brush critBrush
            ? critBrush
            : ThemeService.Brush("TextSecondaryBrush");
        var errorText = new TextBlock
        {
            FontSize = 12,
            Foreground = errorBrush,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };
        var pinCheck = new CheckBox
        {
            Content = UiText.Get("置顶"),
            IsChecked = false,
            MinWidth = 0
        };
        var saveButton = new Button
        {
            Content = UiText.Get("保存"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Style = Application.Current.Resources.TryGetValue("GlassPrimaryButtonStyle", out var styleObj) && styleObj is Style st ? st : null
        };

        var panel = new StackPanel { MinWidth = 260, MaxWidth = 340, Spacing = 10 };
        panel.Children.Add(nameBox);
        panel.Children.Add(errorText);
        panel.Children.Add(pinCheck);
        panel.Children.Add(saveButton);

        var flyout = UiFlyouts.Decorate(new Flyout
        {
            Content = panel,
            Placement = FlyoutPlacementMode.BottomEdgeAlignedRight
        });

        string? ValidateName()
        {
            string trimmed = nameBox.Text.Trim();
            if (trimmed.Length == 0) return UiText.Get("请输入名称。");
            if (trimmed.Length > SmartSetQuery.MaxNameLength) return UiText.Get("名称最多 60 个字符。");
            if (store.NameInUse(null, trimmed)) return UiText.Get("这一层已有同名项目。");
            return null;
        }

        void RefreshValidation()
        {
            string? msg = ValidateName();
            errorText.Text = msg ?? "";
            errorText.Visibility = msg is null ? Visibility.Collapsed : Visibility.Visible;
            saveButton.IsEnabled = msg is null;
        }

        void CommitSave()
        {
            if (ValidateName() is not null)
            {
                RefreshValidation();
                return;
            }
            try
            {
                var created = store.CreateSmartSet(nameBox.Text.Trim(), query, pinCheck.IsChecked == true);
                _activeSmartSetId = created.Id;
                flyout.Hide();
                _wallpaperSetsView?.ReloadFromDisk();
                RefreshPinnedSavedViews(force: true);
                _lastSmartSetSaveHostSignature = "";
                UpdateActiveFilterStrip();
                ShowToastNotification(UiText.Get("已保存智能集"), created.Name);
            }
            catch (Exception error) when (IsBatchError(error))
            {
                errorText.Text = error.Message;
                errorText.Visibility = Visibility.Visible;
            }
        }

        nameBox.TextChanged += (_, _) => RefreshValidation();
        nameBox.KeyDown += (_, args) =>
        {
            if (args.Key == Windows.System.VirtualKey.Enter)
            {
                args.Handled = true;
                CommitSave();
            }
        };
        saveButton.Click += (_, _) => CommitSave();
        flyout.Opened += (_, _) =>
        {
            nameBox.Focus(FocusState.Programmatic);
            nameBox.SelectAll();
        };

        RefreshValidation();
        flyout.ShowAt(anchor);
    }

    private void OnUnifiedSetsChangedFromView()
    {
        ViewModel.GetWallpaperSetsStore(reload: true);
        if (_activeSmartSetId is { } id && ViewModel.GetWallpaperSetsStore().Find(id) is null)
        {
            _activeSmartSetId = null;
        }
        RefreshPinnedSavedViews(force: true);
        _lastSmartSetSaveHostSignature = "";
        InvalidateFilterStrip();
    }

    private void RefreshPinnedSavedViews(bool force = false)
    {
        if (PinnedSavedViewsPanel is null || ViewModel is null) return;
        bool allowed = !ViewModel.GeneralSceneryOnly;
        var pinned = allowed
            ? ViewModel.OrderedUnifiedWallpaperSets().Where(entry => entry.Pinned).ToArray()
            : [];
        if (pinned.Length == 0)
        {
            if (PinnedSavedViewsPanel.Visibility != Visibility.Collapsed)
                PinnedSavedViewsPanel.Visibility = Visibility.Collapsed;
            if (_lastPinnedViewsSignature.Length > 0)
            {
                _lastPinnedViewsSignature = "";
                DetachPinnedRailHints();
                PinnedSavedViewsPanel.Children.Clear();
            }
            return;
        }

        bool setsOpen = WallpaperSetsToggle.IsChecked == true;
        Guid? activeManualId = setsOpen ? _wallpaperSetsView?.CurrentFolderId : null;
        Guid? activeSmartId = !setsOpen ? _activeSmartSetId : null;

        string sig = $"{(UiText.IsEnglish ? 1 : 0)}|{ThemeService.Active.Current.Theme.Id}|{setsOpen}|{activeManualId}|{activeSmartId}|"
            + string.Join("|", pinned.Select(v => $"{v.Id}:{(int)v.Kind}:{v.Name}"));
        PinnedSavedViewsPanel.Visibility = Visibility.Visible;
        if (!force && sig == _lastPinnedViewsSignature) return;
        _lastPinnedViewsSignature = sig;

        DetachPinnedRailHints();
        PinnedSavedViewsPanel.Children.Clear();

        int visibleCount = Math.Min(MaxVisiblePinnedItems, pinned.Length);
        var railCaptionBrush = ResolveRailCaptionBrush(ThemeService.Active);
        for (int i = 0; i < visibleCount; i++)
        {
            var entry = pinned[i];
            int slot = i + 1;
            bool isActive = entry.Kind == WallpaperSetKind.SmartFilter
                ? activeSmartId == entry.Id
                : activeManualId == entry.Id;

            var row = new Grid { ColumnSpacing = 4 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var title = new TextBlock
            {
                Text = entry.Name,
                FontSize = 13,
                FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = isActive ? ThemeService.Brush("PrimaryBrush") : railCaptionBrush
            };
            row.Children.Add(title);

            var badge = new TextBlock
            {
                Text = $"^{slot}",
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = railCaptionBrush
            };
            Grid.SetColumn(badge, 1);
            row.Children.Add(badge);

            var underline = new Border
            {
                Height = 2,
                CornerRadius = new CornerRadius(1),
                Margin = new Thickness(0, 2, 0, 0),
                Background = isActive ? ThemeService.Brush("PrimaryBrush") : SharedTransparentBrush
            };

            var stack = new StackPanel { Spacing = 0 };
            stack.Children.Add(row);
            stack.Children.Add(underline);

            var btn = new Button
            {
                Content = stack,
                Padding = new Thickness(4, 3, 4, 2),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = SharedTransparentBrush,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0)
            };
            RegisterPinnedRailHint(btn, entry.Name, BuildUnifiedSetTooltip(entry, slot));
            AutomationProperties.SetName(btn, entry.Name);
            btn.Click += async (_, _) => await ActivateUnifiedSetAsync(entry);
            btn.ContextRequested += (s, args) =>
            {
                args.Handled = true;
                var menu = BuildUnifiedSetContextMenu(entry);
                if (args.TryGetPosition(s, out var pos))
                    menu.ShowAt(s, pos);
                else if (s is FrameworkElement fe)
                    menu.ShowAt(fe);
            };
            PinnedSavedViewsPanel.Children.Add(btn);
        }

        if (pinned.Length > MaxVisiblePinnedItems)
        {
            var overflowBtn = new Button
            {
                Content = new TextBlock
                {
                    Text = "…",
                    FontSize = 13,
                    Foreground = railCaptionBrush
                },
                Padding = new Thickness(4, 2, 4, 2),
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = SharedTransparentBrush,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0)
            };
            string overflowLabel = UiText.Get("更多置顶壁纸集");
            AutomationProperties.SetName(overflowBtn, overflowLabel);
            ToolTipService.SetToolTip(overflowBtn, overflowLabel);
            overflowBtn.Click += (_, _) =>
            {
                var menu = UiFlyouts.CreateMenu(FlyoutPlacementMode.RightEdgeAlignedTop);
                for (int i = MaxVisiblePinnedItems; i < pinned.Length; i++)
                {
                    var itemEntry = pinned[i];
                    int? slot = i < 9 ? i + 1 : null;
                    string label = slot is { } num ? $"{itemEntry.Name}  (Ctrl+{num})" : itemEntry.Name;
                    var menuItem = new MenuFlyoutItem
                    {
                        Text = label,
                        Icon = new FontIcon
                        {
                            Glyph = itemEntry.Kind == WallpaperSetKind.SmartFilter ? "\uE71C" : "\uE8B7",
                            FontSize = 12
                        }
                    };
                    menuItem.Click += async (_, _) => await ActivateUnifiedSetAsync(itemEntry);
                    menu.Items.Add(menuItem);
                }
                menu.ShowAt(overflowBtn);
            };
            PinnedSavedViewsPanel.Children.Add(overflowBtn);
        }
    }

    private MenuFlyout BuildUnifiedSetContextMenu(WallpaperSetFolder entry)
    {
        var menu = UiFlyouts.CreateMenu();

        var rename = new MenuFlyoutItem
        {
            Text = UiText.Get("重命名"),
            Icon = new FontIcon { Glyph = "\uE8AC" }
        };
        rename.Click += async (_, _) =>
        {
            try
            {
                await RenameUnifiedSetAsync(entry);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ShowToastNotification(UiText.Get("重命名失败"), ex.Message);
            }
        };
        menu.Items.Add(rename);

        var togglePin = new MenuFlyoutItem
        {
            Text = entry.Pinned ? UiText.Get("取消置顶") : UiText.Get("置顶"),
            Icon = new FontIcon { Glyph = entry.Pinned ? "\uE77A" : "\uE718" }
        };
        togglePin.Click += (_, _) =>
        {
            try
            {
                ViewModel.GetWallpaperSetsStore().TogglePin(entry.Id);
                _wallpaperSetsView?.ReloadFromDisk();
                RefreshPinnedSavedViews(force: true);
            }
            catch (Exception error) when (IsBatchError(error))
            {
                ShowToastNotification(UiText.Get("更新失败"), error.Message);
            }
        };
        menu.Items.Add(togglePin);

        if (entry.Kind == WallpaperSetKind.SmartFilter && entry.SmartQuery is { } smartQuery)
        {
            var freeze = new MenuFlyoutItem
            {
                Text = UiText.Get("复制为手动集"),
                Icon = new FontIcon { Glyph = "\uE8C8" }
            };
            freeze.Click += (_, _) =>
            {
                try
                {
                    var items = ViewModel.EvaluateSmartSet(smartQuery, respectCurrentAgeRatings: true)
                        .Select(MainViewModel.ToWallpaperSetItem)
                        .Where(item => !string.IsNullOrWhiteSpace(item.Key))
                        .ToArray();
                    string copyName = UiText.Format($"{entry.Name}（手动）");
                    var created = ViewModel.GetWallpaperSetsStore().FreezeSmartSetToManual(entry.Id, copyName, items);
                    _wallpaperSetsView?.ReloadFromDisk();
                    RefreshPinnedSavedViews(force: true);
                    ShowToastNotification(UiText.Get("已复制为手动集"), created.Name);
                }
                catch (Exception error) when (IsBatchError(error))
                {
                    ShowToastNotification(UiText.Get("复制失败"), error.Message);
                }
            };
            menu.Items.Add(freeze);
        }

        menu.Items.Add(new MenuFlyoutSeparator());

        var delete = new MenuFlyoutItem
        {
            Text = UiText.Get("删除"),
            Icon = new SymbolIcon(Symbol.Delete)
        };
        delete.Click += (_, _) =>
        {
            try
            {
                ViewModel.GetWallpaperSetsStore().RemoveFolder(entry.Id);
                if (_activeSmartSetId == entry.Id)
                {
                    _activeSmartSetId = null;
                }
                _wallpaperSetsView?.ReloadFromDisk();
                RefreshPinnedSavedViews(force: true);
                _lastSmartSetSaveHostSignature = "";
                InvalidateFilterStrip();
            }
            catch (Exception error) when (IsBatchError(error))
            {
                ShowToastNotification(UiText.Get("删除失败"), error.Message);
            }
        };
        menu.Items.Add(delete);

        return menu;
    }

    private async Task RenameUnifiedSetAsync(WallpaperSetFolder entry)
    {
        if (XamlRoot is null) return;
        var store = ViewModel.GetWallpaperSetsStore();
        var input = new InputDialog
        {
            TitleText = UiText.Get("重命名"),
            Input = entry.Name,
            RequireNonEmpty = true,
            Validator = name => name.Length > SmartSetQuery.MaxNameLength ? UiText.Get("名称最多 60 个字符。")
                : store.NameInUse(entry.ParentId, name, entry.Id)
                    ? UiText.Get("这一层已有同名项目。") : null
        };
        if (!await input.ShowCenteredAsync()) return;
        string trimmed = input.Input.Trim();
        if (string.Equals(trimmed, entry.Name, StringComparison.Ordinal)) return;
        store.RenameFolder(entry.Id, trimmed);
        _wallpaperSetsView?.ReloadFromDisk();
        RefreshPinnedSavedViews(force: true);
        _lastSmartSetSaveHostSignature = "";
        InvalidateFilterStrip();
        ShowToastNotification(UiText.Get("已重命名"), trimmed);
    }

    private async Task ActivateUnifiedSetAsync(WallpaperSetFolder entry)
    {
        try
        {
            CloseNavigation();
            if (entry.Kind == WallpaperSetKind.SmartFilter)
            {
                await ApplySmartSetAsync(entry);
            }
            else
            {
                OpenManualSetFolder(entry.Id);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowToastNotification(UiText.Get("打开壁纸集失败"), ex.Message);
        }
    }

    private void OpenManualSetFolder(Guid folderId)
    {
        if (WallpaperSetsToggle.IsChecked != true)
            SetWallpaperSetsOpen(true);
        _wallpaperSetsView?.OpenManualFolder(folderId);
        RefreshPinnedSavedViews(force: true);
    }

    private async Task ApplySmartSetFromSetsViewAsync(WallpaperSetFolder smartSet)
    {
        if (await ApplySmartSetAsync(smartSet))
            ShowToastNotification(UiText.Get("已切换智能集"), smartSet.Name);
    }

    private async Task ApplySavedViewByShortcutIndexAsync(int zeroBasedIndex)
    {
        if (zeroBasedIndex < 0 || ViewModel.GeneralSceneryOnly) return;
        var pinned = ViewModel.OrderedUnifiedWallpaperSets().Where(entry => entry.Pinned).ToArray();
        if (zeroBasedIndex >= pinned.Length) return;
        var target = pinned[zeroBasedIndex];
        CloseNavigation();
        if (target.Kind == WallpaperSetKind.SmartFilter)
        {
            if (await ApplySmartSetAsync(target))
                ShowToastNotification(UiText.Get("已切换智能集"), target.Name);
        }
        else
        {
            OpenManualSetFolder(target.Id);
            ShowToastNotification(UiText.Get("已打开壁纸集"), target.Name);
        }
    }

    private async Task<bool> ApplySmartSetAsync(WallpaperSetFolder set)
    {
        if (set.Kind != WallpaperSetKind.SmartFilter || set.SmartQuery is not { } rawQuery) return false;
        if (ViewModel.IsLoading || _isBatchMode || ViewModel.GeneralSceneryOnly || _applyingSavedGalleryView) return false;

        var query = SmartSetQuery.Normalize(rawQuery);
        _applyingSavedGalleryView = true;
        bool applied = false;
        try
        {
            if (_showingPendingReviews) SetPendingReviewsVisible(false);
            if (WallpaperSetsToggle.IsChecked == true) SetWallpaperSetsOpen(false);

            if (query.WorkshopFavoriteFilter)
            {
                ViewModel.SetWorkshopFavoriteFilter((query.WorkshopFavoriteIds ?? []).ToHashSet());
                if (WorkshopFavoritesToggle is not null)
                    WorkshopFavoritesToggle.IsChecked = true;
            }
            else
            {
                ViewModel.SetWorkshopFavoriteFilter(null);
                if (WorkshopFavoritesToggle is not null)
                    WorkshopFavoritesToggle.IsChecked = false;
            }

            // Preserves null (inherit global sort) vs [] (explicit default order) and rerolls Random seed.
            ViewModel.SetActiveViewSortOverride(query.SortRules, rerollRandom: true);
            _folderPath.RestoreGroupings(query.Groupings);
            var validFolders = query.ClassificationOpen ? ResolveRestorableClassificationFolders(query.Folders) : [];
            _folderPath.RestoreFolders(validFolders);
            ViewModel.SetClassificationFilters(_folderPath.Filters);

            ViewModel.AgeRatings = query.AgeRatings;
            RefreshAgeRatingFilters();
            MissingCharacterToggle.IsChecked = query.MissingCharacterOnly;
            ViewModel.MissingCharacterOnly = query.MissingCharacterOnly;
            UnclassifiedOnlyToggle.IsChecked = query.UnclassifiedOnly;
            ViewModel.UnclassifiedOnly = query.UnclassifiedOnly;
            ThemeCachedOnlyToggle.IsChecked = query.ThemeCachedOnly;
            ViewModel.ThemeCachedOnly = query.ThemeCachedOnly;

            // Restore strictly CommittedTokens without polluting SearchBox draft.
            RestoreSearchStateFromCombined(query.ToSearchQuery(), updateUi: false);
            ClassificationToggle.IsChecked = query.ClassificationOpen;
            ClassificationPanel.Visibility = query.ClassificationOpen ? Visibility.Visible : Visibility.Collapsed;
            _showFolderWallpapers = query.ShowWallpapers && _folderPath.Depth > 0;
            _activeSmartSetId = set.Id;

            RecordFolderHistory();
            UpdateClassificationNavigation();
            ClassificationFolderSearch.Text = query.FolderSearch;
            UpdateToolbarLayout();
            _lastSmartSetSaveHostSignature = "";
            UpdateUI(resetScroll: true);
            RefreshPinnedSavedViews(force: true);
            applied = true;
        }
        catch (Exception error) when (IsBatchError(error))
        {
            ShowToastNotification(UiText.Get("打开智能集失败"), error.Message);
        }
        finally
        {
            _applyingSavedGalleryView = false;
        }

        if (applied)
        {
            try { await RefreshSortSubscriptionTimesAsync(); }
            catch (Exception error) when (IsBatchError(error))
            {
                System.Diagnostics.Debug.WriteLine($"Smart set sort subscription refresh skipped: {error.Message}");
            }
        }
        return applied;
    }

    private static string BuildUnifiedSetTooltip(WallpaperSetFolder entry, int? shortcutSlot)
    {
        var lines = new List<string>(6) { entry.Name };
        if (shortcutSlot is { } slot)
            lines.Add(UiText.Format($"快捷键：Ctrl+{slot}"));

        if (entry.Kind == WallpaperSetKind.Manual)
        {
            lines.Add(UiText.Get("手动壁纸集"));
            return string.Join("\n", lines);
        }

        if (entry.SmartQuery is not { } query) return string.Join("\n", lines);
        string path = !query.ClassificationOpen
            ? UiText.Get("平铺视图")
            : query.Folders.Length == 0
                ? UiText.Get("目录根层")
                : string.Join(" / ", query.Folders.Select(f => f.Name));
        lines.Add(UiText.Format($"路径：{path}"));

        if (query.AgeRatings != WallpaperRatingFilter.All)
            lines.Add(UiText.Format($"分级：{FormatCompactRatings(query.AgeRatings)}"));
        if (query.CommittedTokens.Length > 0)
            lines.Add(UiText.Format($"搜索：{query.ToSearchQuery()}"));
        if (query.WorkshopFavoriteFilter)
            lines.Add(UiText.Get("WE 收藏"));
        if (query.UnclassifiedOnly)
            lines.Add(UiText.Get("未归类作品"));
        if (query.MissingCharacterOnly)
            lines.Add(UiText.Get("缺角色"));
        if (query.ThemeCachedOnly)
            lines.Add(UiText.Get("仅有主题缓存"));
        if (query.SortRules is { Length: > 0 } rules)
        {
            var first = rules[0];
            string arrow = first.Field == GallerySortField.Random ? "" : (first.Descending ? " ↓" : " ↑");
            string extra = rules.Length > 1 ? $" +{rules.Length - 1}" : "";
            lines.Add(UiText.Format($"排序：{$"{ShortSortFieldName(first.Field)}{arrow}{extra}"}"));
        }
        else if (query.SortRules is [])
        {
            lines.Add(UiText.Get("排序：默认顺序"));
        }
        return string.Join("\n", lines);
    }
}
