using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private bool _applyingSavedGalleryView;
    private string _lastPinnedViewsSignature = "";

    private SavedGalleryView CaptureCurrentGalleryView(string name, bool pinned = false) =>
        new(name,
            _folderPath.Folders.Select(folder => new SavedGalleryFolder(folder.Key, folder.Name)).ToArray(),
            new Dictionary<int, FacetKind>(_folderPath.Groupings),
            (int)ViewModel.R18Mode,
            ViewModel.MissingCharacterOnly,
            SearchBox.Text,
            ClassificationFolderSearch.Text,
            ClassificationPanel.Visibility == Visibility.Visible,
            _showFolderWallpapers,
            ViewModel.GallerySortRules.ToArray(),
            ViewModel.AgeRatings,
            ViewModel.UnclassifiedOnly,
            pinned,
            ViewModel.ThemeCachedOnly);

    private void GalleryViewsButton_Click(object sender, RoutedEventArgs e)
    {
        var list = new StackPanel { Spacing = 4 };
        var scroll = new ScrollViewer { Content = list, MaxHeight = 280 };
        var save = new Button { Content = UiText.Get("保存当前视图"), HorizontalAlignment = HorizontalAlignment.Stretch };
        var panel = new StackPanel { MinWidth = 248, MaxWidth = 330, Spacing = 8 };
        var flyout = new Flyout { Content = panel };

        void RebuildFlyoutList()
        {
            list.Children.Clear();
            var ordered = ViewModel.OrderedSavedGalleryViews();
            for (int i = 0; i < ordered.Length; i++)
            {
                var saved = ordered[i];
                int? slot = i < 9 ? i + 1 : null;
                var row = new Grid { ColumnSpacing = 4 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var applyContent = new Grid { ColumnSpacing = 6 };
                applyContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                applyContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var nameText = new TextBlock
                {
                    Text = saved.Name,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                };
                applyContent.Children.Add(nameText);
                if (slot is { } num)
                {
                    var keyHint = new TextBlock
                    {
                        Text = $"Ctrl+{num}",
                        FontSize = 11,
                        Opacity = 0.65,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Grid.SetColumn(keyHint, 1);
                    applyContent.Children.Add(keyHint);
                }

                var apply = new Button
                {
                    Content = applyContent,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch
                };
                ToolTipService.SetToolTip(apply, BuildSavedViewTooltip(saved, slot));
                apply.Click += async (_, _) =>
                {
                    try
                    {
                        flyout.Hide();
                        CloseNavigation();
                        await ApplySavedGalleryViewAsync(saved);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        ShowToastNotification(UiText.Get("打开视图失败"), ex.Message);
                    }
                };

                var pin = new Button
                {
                    Width = 30,
                    Padding = new Thickness(0),
                    Content = new FontIcon
                    {
                        Glyph = saved.Pinned ? "\uE77A" : "\uE718",
                        FontSize = 13,
                        Foreground = saved.Pinned ? ThemeService.Brush("PrimaryBrush") : ThemeService.Brush("TextSecondaryBrush")
                    }
                };
                string pinLabel = saved.Pinned ? UiText.Get("取消侧栏置顶") : UiText.Get("置顶到侧栏");
                AutomationProperties.SetName(pin, pinLabel);
                ToolTipService.SetToolTip(pin, pinLabel);
                pin.Click += (_, _) =>
                {
                    try
                    {
                        ViewModel.TogglePinGalleryView(saved.Name);
                        RefreshPinnedSavedViews(force: true);
                        RebuildFlyoutList();
                    }
                    catch (Exception error) when (IsBatchError(error))
                    {
                        ShowToastNotification(UiText.Get("更新视图失败"), error.Message);
                    }
                };

                var more = new Button
                {
                    Width = 30,
                    Padding = new Thickness(0),
                    Content = new FontIcon { Glyph = "\uE712", FontSize = 13 }
                };
                string moreLabel = UiText.Get("视图选项");
                AutomationProperties.SetName(more, moreLabel);
                ToolTipService.SetToolTip(more, moreLabel);
                more.Flyout = BuildSavedViewActionsMenu(saved, flyout, RebuildFlyoutList);

                row.Children.Add(apply);
                Grid.SetColumn(pin, 1);
                row.Children.Add(pin);
                Grid.SetColumn(more, 2);
                row.Children.Add(more);
                list.Children.Add(row);
            }

            bool hasItems = list.Children.Count > 0;
            if (hasItems && !panel.Children.Contains(scroll))
                panel.Children.Insert(0, scroll);
            else if (!hasItems && panel.Children.Contains(scroll))
                panel.Children.Remove(scroll);
        }

        save.Click += async (_, _) =>
        {
            try
            {
                flyout.Hide();
                await SaveCurrentGalleryViewAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ShowToastNotification(UiText.Get("保存视图失败"), ex.Message);
            }
        };

        panel.Children.Add(save);
        RebuildFlyoutList();
        DismissRailHintImmediate();
        flyout.Placement = FlyoutPlacementMode.RightEdgeAlignedTop;
        flyout.ShowAt(GalleryViewsButton);
    }

    private MenuFlyout BuildSavedViewActionsMenu(SavedGalleryView saved, Flyout? parentFlyout, Action? onChanged)
    {
        var menu = new MenuFlyout();

        var overwrite = new MenuFlyoutItem
        {
            Text = UiText.Get("用当前状态覆盖更新"),
            Icon = new FontIcon { Glyph = "\uE74E" },
            IsEnabled = !ViewModel.IsLoading && !_isBatchMode && !ViewModel.GeneralSceneryOnly
        };
        overwrite.Click += (_, _) =>
        {
            parentFlyout?.Hide();
            try
            {
                var updated = CaptureCurrentGalleryView(saved.Name, saved.Pinned);
                ViewModel.UpdateGalleryView(saved.Name, updated);
                RefreshPinnedSavedViews(force: true);
                ShowToastNotification(UiText.Get("已更新视图"), saved.Name);
            }
            catch (Exception error) when (IsBatchError(error))
            {
                ShowToastNotification(UiText.Get("更新视图失败"), error.Message);
            }
        };
        menu.Items.Add(overwrite);

        var rename = new MenuFlyoutItem
        {
            Text = UiText.Get("重命名…"),
            Icon = new FontIcon { Glyph = "\uE8AC" }
        };
        rename.Click += async (_, _) =>
        {
            try
            {
                parentFlyout?.Hide();
                await RenameSavedGalleryViewAsync(saved);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ShowToastNotification(UiText.Get("重命名视图失败"), ex.Message);
            }
        };
        menu.Items.Add(rename);

        var togglePin = new MenuFlyoutItem
        {
            Text = saved.Pinned ? UiText.Get("取消侧栏置顶") : UiText.Get("置顶到侧栏"),
            Icon = new FontIcon { Glyph = saved.Pinned ? "\uE77A" : "\uE718" }
        };
        togglePin.Click += (_, _) =>
        {
            try
            {
                ViewModel.TogglePinGalleryView(saved.Name);
                RefreshPinnedSavedViews(force: true);
                onChanged?.Invoke();
            }
            catch (Exception error) when (IsBatchError(error))
            {
                ShowToastNotification(UiText.Get("更新视图失败"), error.Message);
            }
        };
        menu.Items.Add(togglePin);

        menu.Items.Add(new MenuFlyoutSeparator());

        var delete = new MenuFlyoutItem
        {
            Text = UiText.Get("删除"),
            Icon = new SymbolIcon(Symbol.Delete)
        };
        string removeLabel = UiText.Format($"删除视图「{saved.Name}」");
        AutomationProperties.SetName(delete, removeLabel);
        ToolTipService.SetToolTip(delete, removeLabel);
        delete.Click += (_, _) =>
        {
            try
            {
                ViewModel.RemoveGalleryView(saved.Name);
                RefreshPinnedSavedViews(force: true);
                onChanged?.Invoke();
            }
            catch (Exception error) when (IsBatchError(error))
            {
                ShowToastNotification(UiText.Get("删除视图失败"), error.Message);
            }
        };
        menu.Items.Add(delete);

        return menu;
    }

    private void RefreshPinnedSavedViews(bool force = false)
    {
        if (PinnedSavedViewsPanel is null || ViewModel is null) return;
        bool allowed = WallpaperSetsToggle.IsChecked != true && !ViewModel.GeneralSceneryOnly;
        var ordered = allowed ? ViewModel.OrderedSavedGalleryViews() : [];
        var pinned = ordered.Where(v => v.Pinned).ToArray();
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

        string sig = $"{(UiText.IsEnglish ? 1 : 0)}|{ThemeService.Active.Current.Theme.Id}|"
            + string.Join("|", pinned.Select(v => $"{v.Name}:{v.SearchText}:{(int)v.GetAgeRatings()}:{v.SortRules.Length}"));
        PinnedSavedViewsPanel.Visibility = Visibility.Visible;
        if (!force && sig == _lastPinnedViewsSignature) return;
        _lastPinnedViewsSignature = sig;

        DetachPinnedRailHints();
        PinnedSavedViewsPanel.Children.Clear();
        for (int i = 0; i < pinned.Length; i++)
        {
            var saved = pinned[i];
            int? slot = i < 9 ? i + 1 : null;
            var content = new Grid { ColumnSpacing = 6 };
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            content.Children.Add(new FontIcon
            {
                Glyph = "\uE718",
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = ThemeService.Brush("PrimaryBrush")
            });
            var title = new TextBlock
            {
                Text = saved.Name,
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = ThemeService.Brush("TextPrimaryBrush")
            };
            Grid.SetColumn(title, 1);
            content.Children.Add(title);

            if (slot is { } num)
            {
                var badge = new TextBlock
                {
                    Text = $"^{num}",
                    FontSize = 10,
                    Opacity = 0.6,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = ThemeService.Brush("TextSecondaryBrush")
                };
                Grid.SetColumn(badge, 2);
                content.Children.Add(badge);
            }

            var btn = new Button
            {
                Content = content,
                Height = 30,
                Padding = new Thickness(8, 0, 8, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = SharedTransparentBrush,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(6)
            };
            RegisterPinnedRailHint(btn, saved.Name, BuildSavedViewTooltip(saved, slot));
            AutomationProperties.SetName(btn, saved.Name);
            btn.Click += async (_, _) =>
            {
                try
                {
                    CloseNavigation();
                    await ApplySavedGalleryViewAsync(saved);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    ShowToastNotification(UiText.Get("打开视图失败"), ex.Message);
                }
            };
            btn.ContextRequested += (s, args) =>
            {
                args.Handled = true;
                var menu = BuildSavedViewActionsMenu(saved, null, null);
                if (args.TryGetPosition(s, out var pos))
                    menu.ShowAt(s, pos);
                else if (s is FrameworkElement fe)
                    menu.ShowAt(fe);
            };
            PinnedSavedViewsPanel.Children.Add(btn);
        }
    }

    private async Task RenameSavedGalleryViewAsync(SavedGalleryView saved)
    {
        if (XamlRoot is null) return;
        try
        {
            var input = new InputDialog
            {
                TitleText = UiText.Get("重命名视图"),
                Input = saved.Name,
                RequireNonEmpty = true,
                Validator = name => name.Length > 60 ? UiText.Get("名称最多 60 个字符。")
                    : ViewModel.SavedGalleryViews.Any(v =>
                        !string.Equals(v.Name, saved.Name, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase))
                        ? UiText.Get("已有这个名称的视图。") : null
            };
            if (!await input.ShowCenteredAsync()) return;
            string trimmed = input.Input.Trim();
            if (string.Equals(trimmed, saved.Name, StringComparison.Ordinal)) return;
            ViewModel.RenameGalleryView(saved.Name, trimmed);
            RefreshPinnedSavedViews(force: true);
            ShowToastNotification(UiText.Get("已重命名视图"), trimmed);
        }
        catch (Exception error) when (IsBatchError(error))
        {
            ShowToastNotification(UiText.Get("重命名视图失败"), error.Message);
        }
    }

    private async Task SaveCurrentGalleryViewAsync()
    {
        if (ViewModel.IsLoading || _isBatchMode || ViewModel.GeneralSceneryOnly || XamlRoot is null) return;
        try
        {
            var input = new InputDialog
            {
                TitleText = UiText.Get("保存当前视图"),
                RequireNonEmpty = true,
                Validator = name => name.Length > 60 ? UiText.Get("名称最多 60 个字符。")
                    : ViewModel.SavedGalleryViews.Any(view => string.Equals(view.Name, name, StringComparison.OrdinalIgnoreCase))
                        ? UiText.Get("已有这个名称的视图。") : null
            };
            if (!await input.ShowCenteredAsync()) return;

            var view = CaptureCurrentGalleryView(input.Input.Trim(), pinned: false);
            ViewModel.SaveGalleryView(view);
            RefreshPinnedSavedViews(force: true);
            ShowToastNotification(UiText.Get("已保存视图"), view.Name);
        }
        catch (Exception error) when (IsBatchError(error)) { ShowToastNotification(UiText.Get("保存视图失败"), error.Message); }
    }

    private async Task ApplySavedViewByShortcutIndexAsync(int zeroBasedIndex)
    {
        if (zeroBasedIndex < 0) return;
        var ordered = ViewModel.OrderedSavedGalleryViews();
        if (zeroBasedIndex >= ordered.Length) return;
        var target = ordered[zeroBasedIndex];
        CloseNavigation();
        if (await ApplySavedGalleryViewAsync(target))
            ShowToastNotification(UiText.Get("已切换视图"), target.Name);
    }

    private async Task<bool> ApplySavedGalleryViewAsync(SavedGalleryView view)
    {
        if (ViewModel.IsLoading || _isBatchMode || ViewModel.GeneralSceneryOnly || _applyingSavedGalleryView) return false;
        _applyingSavedGalleryView = true;
        bool applied = false;
        try
        {
            if (_showingPendingReviews) SetPendingReviewsVisible(false);
            if (WallpaperSetsToggle.IsChecked == true) SetWallpaperSetsOpen(false);
            // Clear WE Favorites filter so saved views do not silently intersect with it or flatten folders.
            ViewModel.SetWorkshopFavoriteFilter(null);
            if (WorkshopFavoritesToggle is not null)
                WorkshopFavoritesToggle.IsChecked = false;
            // Apply saved view sort as session override without overwriting user's global default sort on disk.
            ViewModel.SetActiveViewSortOverride(view.SortRules);
            _folderPath.RestoreGroupings(view.Groupings);
            var validFolders = view.ClassificationOpen ? ResolveRestorableClassificationFolders(view.Folders) : [];
            _folderPath.RestoreFolders(validFolders);
            ViewModel.SetClassificationFilters(_folderPath.Filters);

            ViewModel.AgeRatings = view.GetAgeRatings();
            RefreshAgeRatingFilters();
            MissingCharacterToggle.IsChecked = view.MissingCharacterOnly;
            ViewModel.MissingCharacterOnly = view.MissingCharacterOnly;
            UnclassifiedOnlyToggle.IsChecked = view.UnclassifiedOnly;
            ViewModel.UnclassifiedOnly = view.UnclassifiedOnly;
            ThemeCachedOnlyToggle.IsChecked = view.ThemeCachedOnly;
            ViewModel.ThemeCachedOnly = view.ThemeCachedOnly;
            _searchDebounceTimer?.Stop();
            SearchBox.Text = view.SearchText;
            ViewModel.SearchText = view.SearchText;
            ClassificationToggle.IsChecked = view.ClassificationOpen;
            ClassificationPanel.Visibility = view.ClassificationOpen ? Visibility.Visible : Visibility.Collapsed;
            _showFolderWallpapers = view.ShowWallpapers && _folderPath.Depth > 0;
            RecordFolderHistory();
            UpdateClassificationNavigation();
            ClassificationFolderSearch.Text = view.FolderSearch;
            UpdateToolbarLayout();
            UpdateUI(resetScroll: true);
            applied = true;
        }
        catch (Exception error) when (IsBatchError(error)) { ShowToastNotification(UiText.Get("打开视图失败"), error.Message); }
        finally { _applyingSavedGalleryView = false; }

        if (applied)
        {
            try { await RefreshSortSubscriptionTimesAsync(); }
            catch (Exception error) when (IsBatchError(error))
            {
                System.Diagnostics.Debug.WriteLine($"Saved view sort subscription refresh skipped: {error.Message}");
            }
        }
        return applied;
    }

    private static string BuildSavedViewTooltip(SavedGalleryView view, int? shortcutSlot)
    {
        var lines = new List<string>(6) { view.Name };
        if (shortcutSlot is { } slot)
            lines.Add(UiText.Format($"快捷键：Ctrl+{slot}"));

        string path = !view.ClassificationOpen
            ? UiText.Get("平铺视图")
            : view.Folders.Length == 0
                ? UiText.Get("目录根层")
                : string.Join(" / ", view.Folders.Select(f => f.Name));
        lines.Add(UiText.Format($"路径：{path}"));

        var ratings = view.GetAgeRatings();
        if (ratings != WallpaperRatingFilter.All)
            lines.Add(UiText.Format($"分级：{FormatCompactRatings(ratings)}"));
        if (!string.IsNullOrWhiteSpace(view.SearchText))
            lines.Add(UiText.Format($"搜索：{view.SearchText.Trim()}"));
        if (view.UnclassifiedOnly)
            lines.Add(UiText.Get("未归类作品"));
        if (view.MissingCharacterOnly)
            lines.Add(UiText.Get("缺角色"));
        if (view.ThemeCachedOnly)
            lines.Add(UiText.Get("仅有主题缓存"));
        if (view.SortRules.Length > 0)
        {
            var first = view.SortRules[0];
            string arrow = first.Field == GallerySortField.Random ? "" : (first.Descending ? " ↓" : " ↑");
            string extra = view.SortRules.Length > 1 ? $" +{view.SortRules.Length - 1}" : "";
            lines.Add(UiText.Format($"排序：{$"{ShortSortFieldName(first.Field)}{arrow}{extra}"}"));
        }
        return string.Join("\n", lines);
    }
}
