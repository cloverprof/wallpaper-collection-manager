using System.Runtime.InteropServices;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Documents;
using WallArchivist.Classification;
using WallArchivist.Controls;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private bool _themeCacheDialogOpen;

    private MenuFlyoutItem? CreateClearThemeCacheMenuItem(WallpaperInfo wallpaper)
    {
        string? key = WallpaperThemeKey.FromWallpaper(wallpaper);
        if (string.IsNullOrWhiteSpace(key)) return null;

        bool hasCache = ThemeCache.TryGetEntry(key, out var entry);
        bool hasOverride = ThemeOverrides.Contains(key);
        if (!hasCache && !hasOverride) return null;

        string label = hasCache && entry.HasImageFile
            ? UiText.Format($"清理主题缓存（{WallpaperDiskSize.FormatCompact(entry.ImageBytes)}）…")
            : UiText.Get("清理主题缓存…");
        var item = new MenuFlyoutItem
        {
            Text = label,
            Icon = new SymbolIcon(Symbol.Delete),
            IsEnabled = !_batchOperationRunning
        };
        ToolTipService.SetToolTip(item, UiText.Get("清理这张壁纸的主题跟随缓存，默认保留手动取景与配色设置。"));
        item.Click += async (_, _) =>
        {
            try { await ClearSelectedThemeCacheAsync([wallpaper]); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"ClearSelectedThemeCacheAsync menu error: {ex.Message}");
            }
        };
        return item;
    }

    private async void BatchClearThemeCacheButton_Click(object sender, RoutedEventArgs e)
    {
        try { await ClearSelectedThemeCacheAsync(ResolveSelectedBatchWallpapers()); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"BatchClearThemeCacheButton_Click error: {ex.Message}");
        }
    }

    private async Task ClearSelectedThemeCacheAsync(WallpaperInfo[] selected)
    {
        if (_batchOperationRunning || IsContentDialogOpen || XamlRoot is null || selected.Length == 0) return;

        var keys = selected
            .Select(WallpaperThemeKey.FromWallpaper)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (keys.Length == 0) return;

        var (matchedEntries, _, totalBytes) = ThemeCache.MeasureSelection(keys);
        int overrideCount = keys.Count(ThemeOverrides.Contains);

        if (matchedEntries == 0 && overrideCount == 0)
        {
            ShowToastNotification(UiText.Get("清理主题缓存"), UiText.Get("所选壁纸目前没有主题缓存或手动主题设置。"));
            return;
        }

        _batchOperationRunning = true;
        try
        {
            var content = new StackPanel { Spacing = 10 };
            string summary = matchedEntries > 0
                ? UiText.Format($"已选 {selected.Length:N0} 张壁纸中，命中 {matchedEntries:N0} 项主题缓存（可释放 {WallpaperDiskSize.FormatCompact(totalBytes)}）。")
                : UiText.Format($"已选 {selected.Length:N0} 张壁纸目前没有图片缓存，但有 {overrideCount:N0} 项手动取景/配色设置。");
            content.Children.Add(BatchDialogText(summary));
            content.Children.Add(new TextBlock
            {
                Text = UiText.Get("默认仅删除主题缓存，保留已保存的手动取景与配色设置。"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeService.Brush("TextSecondaryBrush")
            });

            CheckBox? resetOverridesCheck = null;
            if (overrideCount > 0)
            {
                resetOverridesCheck = new CheckBox
                {
                    Content = UiText.Format($"同时重置这些壁纸的手动取景/配色设置（{overrideCount:N0} 项）"),
                    IsChecked = false
                };
                content.Children.Add(resetOverridesCheck);
            }

            var dialog = new ContentDialog
            {
                Title = UiText.Get("清理主题缓存"),
                Content = content,
                XamlRoot = XamlRoot,
                PrimaryButtonText = UiText.Get("确认清理"),
                CloseButtonText = UiText.Get("取消"),
                DefaultButton = ContentDialogButton.Close,
                IsPrimaryButtonEnabled = matchedEntries > 0
            };
            FitBatchDialog(dialog);

            if (resetOverridesCheck is not null)
            {
                void SyncPrimary() => dialog.IsPrimaryButtonEnabled = matchedEntries > 0 || resetOverridesCheck.IsChecked == true;
                resetOverridesCheck.Checked += (_, _) => SyncPrimary();
                resetOverridesCheck.Unchecked += (_, _) => SyncPrimary();
            }

            if (await TryShowContentDialogAsync(dialog) != ContentDialogResult.Primary) return;

            var (removedCache, freedBytes) = ThemeCache.RemoveMany(keys);
            int removedOverrides = resetOverridesCheck?.IsChecked == true
                ? ThemeOverrides.RemoveMany(keys)
                : 0;

            ViewModel.RefreshFilters();
            UpdateUI();

            string toastMsg;
            if (removedCache > 0 && removedOverrides > 0)
            {
                toastMsg = UiText.Format($"已清理 {removedCache:N0} 项主题缓存（释放 {WallpaperDiskSize.FormatCompact(freedBytes)}），并重置 {removedOverrides:N0} 项手动主题设置。");
            }
            else if (removedCache > 0)
            {
                toastMsg = UiText.Format($"已清理 {removedCache:N0} 项主题缓存（释放 {WallpaperDiskSize.FormatCompact(freedBytes)}），手动取景/配色已保留。");
            }
            else
            {
                toastMsg = UiText.Format($"已重置 {removedOverrides:N0} 项壁纸手动取景/配色设置。");
            }
            ShowToastNotification(UiText.Get("清理主题缓存"), toastMsg);
        }
        catch (Exception error) when (IsBatchError(error))
        {
            ShowToastNotification(UiText.Get("清理失败"), error.Message);
        }
        finally
        {
            _batchOperationRunning = false;
        }
    }

    private void ActivateCachedWallpapersFilterInMainView()
    {
        CloseNavigation();
        if (WallpaperSetsToggle.IsChecked == true) SetWallpaperSetsOpen(false);
        if (_showingPendingReviews) SetPendingReviewsVisible(false);
        if (ViewModel.GeneralSceneryOnly) SetGeneralSceneryOnly(false);

        bool alreadyHas = _searchChips.ContainsActiveToken("is:cached")
            || _searchChips.ContainsActiveToken("is:已缓存")
            || _searchChips.ContainsActiveToken("状态:已缓存");
        if (!alreadyHas)
            AddCommittedSearchToken("is:cached", updateUi: true);
        else
            UpdateUI(resetScroll: true);
    }

    private async void ThemeCacheManager_Click(object sender, RoutedEventArgs e)
    {
        try { await ShowThemeCacheManagerDialogAsync(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"ThemeCacheManager_Click error: {ex.Message}");
        }
    }

    private async Task ShowThemeCacheManagerDialogAsync()
    {
        if (_themeCacheDialogOpen || _batchOperationRunning || _editingAppearance || IsContentDialogOpen || XamlRoot is not { } root)
            return;

        _themeCacheDialogOpen = true;
        bool filterInMainViewAfterClose = false;
        bool mutated = false;
        try
        {
            var libraryByKey = new Dictionary<string, WallpaperInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var wp in ViewModel.WallpaperSetLibrary)
            {
                if (WallpaperThemeKey.FromWallpaper(wp) is { Length: > 0 } k)
                    libraryByKey.TryAdd(k, wp);
            }
            var activeKeys = new HashSet<string>(libraryByKey.Keys, StringComparer.OrdinalIgnoreCase);

            var dialogBrushes = new GlassControlBrushes();
            UpdateDialogControlBrushes(dialogBrushes, ThemeService.Active);

            var summaryTitle = new TextBlock { FontSize = 13, LineHeight = 18, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            Typography.SetNumeralAlignment(summaryTitle, FontNumeralAlignment.Tabular);
            var breakdownText = new TextBlock
            {
                FontSize = 12,
                LineHeight = 17,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                Foreground = ThemeService.Brush("TextSecondaryBrush")
            };
            Typography.SetNumeralAlignment(breakdownText, FontNumeralAlignment.Tabular);

            int[] limitValues = [100, 250, 500, 1000, 0];
            var limitCombo = new ComboBox
            {
                ItemsSource = new[] { "100 MB", "250 MB", "500 MB", "1000 MB", UiText.Get("不限") },
                IsEditable = true,
                MinWidth = 122
            };
            ToolTipService.SetToolTip(limitCombo, UiText.Get("可选择预设或直接输入 MB 数值，0 或留空为不限。"));
            int currentLimit = ThemeService.Active.Current.ThemeCacheLimitMb;
            int initialLimitIdx = Array.IndexOf(limitValues, currentLimit);
            bool syncingLimit = true;
            if (initialLimitIdx >= 0)
                limitCombo.SelectedIndex = initialLimitIdx;
            else
                limitCombo.Text = currentLimit <= 0 ? UiText.Get("不限") : $"{currentLimit} MB";
            syncingLimit = false;

            var limitRow = new Grid { ColumnSpacing = 8 };
            limitRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            limitRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            limitRow.Children.Add(new TextBlock
            {
                Text = UiText.Get("缓存容量上限（超出时自动按 LRU 淘汰，优先保护已调主题的壁纸）"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            });
            Grid.SetColumn(limitCombo, 1);
            limitRow.Children.Add(limitCombo);

            var filterInMainBtn = new Button
            {
                Content = UiText.Get("在主界面筛选查看已缓存壁纸"),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            var cleanOrphansBtn = new Button
            {
                Content = UiText.Get("清理已退订孤立缓存"),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            var clearAllBtn = new Button
            {
                Content = UiText.Get("清空全部图片缓存"),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };

            var actionRow = new Grid { ColumnSpacing = 8 };
            actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            actionRow.Children.Add(cleanOrphansBtn);
            Grid.SetColumn(clearAllBtn, 1);
            actionRow.Children.Add(clearAllBtn);

            // Inline clear-all confirmation strip (avoids nesting a second ContentDialog in WinUI).
            var clearConfirmStrip = new Border
            {
                Visibility = Visibility.Collapsed,
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                BorderBrush = ThemeService.Brush("ErrorBrush"),
                Background = ThemeService.Brush("SurfaceBrush"),
                Padding = new Thickness(10, 8, 10, 8)
            };
            var clearConfirmText = new TextBlock
            {
                Text = UiText.Get("确定清空全部主题缓存？所有壁纸的手动取景/配色设置会完整保留。"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            };
            var confirmClearAllBtn = new Button { Content = UiText.Get("确认清空"), Padding = new Thickness(10, 4, 10, 4) };
            var cancelClearAllBtn = new Button { Content = UiText.Get("取消"), Padding = new Thickness(10, 4, 10, 4) };
            var confirmButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            confirmButtons.Children.Add(confirmClearAllBtn);
            confirmButtons.Children.Add(cancelClearAllBtn);
            var confirmStack = new StackPanel { Spacing = 6 };
            confirmStack.Children.Add(clearConfirmText);
            confirmStack.Children.Add(confirmButtons);
            clearConfirmStrip.Child = confirmStack;

            var sortStrip = new SegmentedIconStrip(
                [
                    new(UiText.Get("按大小降序")),
                    new(UiText.Get("按最近使用"))
                ],
                0,
                dialogBrushes,
                UiText.Get("排序方式"));
            sortStrip.MinWidth = 196;
            var listHeader = new Grid { ColumnSpacing = 8 };
            listHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            listHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            listHeader.Children.Add(new TextBlock
            {
                Text = UiText.Get("已缓存壁纸列表"),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            Grid.SetColumn(sortStrip, 1);
            listHeader.Children.Add(sortStrip);

            var itemsHost = new StackPanel { Spacing = 4 };
            var itemsScroll = new ScrollViewer
            {
                Content = itemsHost,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                MaxHeight = Math.Clamp(root.Size.Height - 420, 150, 290)
            };

            void RefreshView()
            {
                var stats = ThemeCache.GetStats(activeKeys);
                string totalSize = WallpaperDiskSize.FormatCompact(stats.TotalImageBytes);
                summaryTitle.Text = UiText.Format(
                    $"共 {stats.TotalEntries:N0} 项缓存（图片文件 {stats.ImageFileEntries:N0} · 仅元数据 {stats.MetadataOnlyEntries:N0}）· 占 {totalSize} · 已退订孤立 {stats.OrphanEntries:N0} · 手动取景 {ThemeOverrides.Count:N0}");

                if (stats.ByType.Count > 0)
                {
                    var parts = stats.ByType
                        .OrderByDescending(kv => kv.Value.Bytes)
                        .ThenByDescending(kv => kv.Value.Count)
                        .Select(kv => kv.Value.Bytes > 0
                            ? $"{HealthTypeLabel(kv.Key)} {kv.Value.Count:N0} ({WallpaperDiskSize.FormatCompact(kv.Value.Bytes)})"
                            : $"{HealthTypeLabel(kv.Key)} {kv.Value.Count:N0} (0 B)");
                    breakdownText.Text = string.Join(" · ", parts);
                    breakdownText.Visibility = Visibility.Visible;
                }
                else
                {
                    breakdownText.Visibility = Visibility.Collapsed;
                }

                cleanOrphansBtn.IsEnabled = stats.OrphanEntries > 0;
                clearAllBtn.IsEnabled = stats.TotalEntries > 0;
                filterInMainBtn.IsEnabled = stats.TotalEntries > 0;

                itemsHost.Children.Clear();
                var entries = ThemeCache.SnapshotEntries();
                if (entries.Count == 0)
                {
                    itemsHost.Children.Add(new TextBlock
                    {
                        Text = UiText.Get("当前没有主题缓存。开启「主题跟随桌面壁纸」并切换壁纸后会自动建立缓存。"),
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = ThemeService.Brush("TextSecondaryBrush")
                    });
                    return;
                }

                IEnumerable<ThemeCacheEntry> ordered = sortStrip.SelectedIndex == 1
                    ? entries.OrderByDescending(e => e.LastAccessedUtc).ThenByDescending(e => e.ImageBytes)
                    : entries.OrderByDescending(e => e.ImageBytes).ThenByDescending(e => e.LastAccessedUtc);

                foreach (var entry in ordered)
                {
                    string title = libraryByKey.TryGetValue(entry.Key, out var wp)
                        ? wp.DisplayName
                        : (!string.IsNullOrWhiteSpace(entry.DisplayTitle) ? entry.DisplayTitle : entry.Key);
                    bool isOrphan = !activeKeys.Contains(entry.Key);
                    bool isThemed = ThemeOverrides.Contains(entry.Key);

                    string sizePart = entry.HasImageFile
                        ? WallpaperDiskSize.FormatCompact(entry.ImageBytes)
                        : UiText.Get("0 B · 仅元数据");
                    string timePart = entry.LastAccessedUtc.ToLocalTime().ToString("MM-dd HH:mm");
                    var metaParts = new List<string>(5) { HealthTypeLabel(entry.WallpaperType), sizePart, timePart };
                    if (isThemed) metaParts.Add(UiText.Get("已调主题"));
                    if (isOrphan) metaParts.Add(UiText.Get("已退订"));

                    var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(0, 3, 0, 3) };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var info = new StackPanel { Spacing = 1 };
                    var titleBlock = new TextBlock
                    {
                        Text = title,
                        FontSize = 13,
                        MaxLines = 1,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    };
                    ToolTipService.SetToolTip(titleBlock, title);
                    info.Children.Add(titleBlock);
                    info.Children.Add(new TextBlock
                    {
                        Text = string.Join(" · ", metaParts),
                        FontSize = 12,
                        Foreground = ThemeService.Brush("TextSecondaryBrush"),
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });
                    row.Children.Add(info);

                    var deleteBtn = new Button
                    {
                        Content = UiText.Get("清理"),
                        FontSize = 12,
                        Padding = new Thickness(9, 3, 9, 3),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    string capturedKey = entry.Key;
                    AutomationProperties.SetName(deleteBtn, UiText.Format($"清理「{title}」的主题缓存"));
                    deleteBtn.Click += (_, _) =>
                    {
                        var (removed, _) = ThemeCache.Remove(capturedKey);
                        if (removed > 0)
                        {
                            mutated = true;
                            RefreshView();
                        }
                    };
                    Grid.SetColumn(deleteBtn, 1);
                    row.Children.Add(deleteBtn);
                    itemsHost.Children.Add(row);
                }
            }

            void ApplyThemeCacheLimit(int nextLimit)
            {
                nextLimit = nextLimit <= 0 ? 0 : Math.Clamp(nextLimit, 50, 4096);
                try
                {
                    string dir = LocalDataPaths.ProfileDirectory;
                    var themes = ThemeService.Active;
                    var disk = AppearanceSettings.Read(dir) with { ThemeCacheLimitMb = nextLimit };
                    disk.Save(dir);
                    themes.RecordPersisted(disk);
                    themes.Apply(themes.Current with { ThemeCacheLimitMb = nextLimit });
                    var (evicted, _) = ThemeCache.EnforceLimit(nextLimit, themes.FollowedWallpaperKey);
                    if (evicted > 0) mutated = true;
                    RefreshView();
                }
                catch (Exception ex) when (IsBatchError(ex))
                {
                    ShowToastNotification(UiText.Get("无法保存外观设置"), ex.Message);
                }
            }

            limitCombo.SelectionChanged += (_, _) =>
            {
                if (syncingLimit || limitCombo.SelectedIndex < 0 || limitCombo.SelectedIndex >= limitValues.Length) return;
                ApplyThemeCacheLimit(limitValues[limitCombo.SelectedIndex]);
            };

            limitCombo.TextSubmitted += (_, args) =>
            {
                string raw = (args.Text ?? "").Trim();
                if (string.IsNullOrEmpty(raw) || raw == "0"
                    || string.Equals(raw, "不限", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(raw, "Unlimited", StringComparison.OrdinalIgnoreCase))
                {
                    syncingLimit = true;
                    limitCombo.Text = UiText.Get("不限");
                    syncingLimit = false;
                    args.Handled = true;
                    ApplyThemeCacheLimit(0);
                    return;
                }

                string numPart = raw.EndsWith("MB", StringComparison.OrdinalIgnoreCase)
                    ? raw[..^2].Trim()
                    : raw;
                if (int.TryParse(numPart, out int parsedMb) && parsedMb >= 0)
                {
                    int clamped = parsedMb == 0 ? 0 : Math.Clamp(parsedMb, 50, 4096);
                    syncingLimit = true;
                    limitCombo.Text = clamped == 0 ? UiText.Get("不限") : $"{clamped} MB";
                    syncingLimit = false;
                    args.Handled = true;
                    ApplyThemeCacheLimit(clamped);
                    return;
                }

                args.Handled = true;
            };

            sortStrip.SelectionChanged += _ =>
            {
                UiSoundService.Shared.Play(UiSoundCue.Tap);
                RefreshView();
            };

            cleanOrphansBtn.Click += (_, _) =>
            {
                clearConfirmStrip.Visibility = Visibility.Collapsed;
                var (removed, freed) = ThemeCache.RemoveOrphans(activeKeys);
                if (removed > 0)
                {
                    mutated = true;
                    RefreshView();
                    ShowToastNotification(UiText.Get("已清理孤立缓存"),
                        UiText.Format($"已清理 {removed:N0} 项已退订壁纸的主题缓存（释放 {WallpaperDiskSize.FormatCompact(freed)}）。"));
                }
            };

            clearAllBtn.Click += (_, _) => clearConfirmStrip.Visibility = Visibility.Visible;
            cancelClearAllBtn.Click += (_, _) => clearConfirmStrip.Visibility = Visibility.Collapsed;
            confirmClearAllBtn.Click += (_, _) =>
            {
                clearConfirmStrip.Visibility = Visibility.Collapsed;
                var (removed, freed) = ThemeCache.ClearAll();
                if (removed > 0)
                {
                    mutated = true;
                    RefreshView();
                    ShowToastNotification(UiText.Get("已清空主题缓存"),
                        UiText.Format($"已清空 {removed:N0} 项主题缓存（释放 {WallpaperDiskSize.FormatCompact(freed)}），手动取景/配色已保留。"));
                }
            };

            var body = new StackPanel { Spacing = 10, MinWidth = Math.Min(460, Math.Max(280, root.Size.Width - 110)) };
            body.Children.Add(summaryTitle);
            body.Children.Add(breakdownText);
            body.Children.Add(limitRow);
            body.Children.Add(filterInMainBtn);
            body.Children.Add(actionRow);
            body.Children.Add(clearConfirmStrip);
            body.Children.Add(new Border { Height = 1, Background = ThemeService.Brush("BorderBrush") });
            body.Children.Add(listHeader);
            body.Children.Add(itemsScroll);

            var dialog = new ContentDialog
            {
                Title = UiText.Get("主题缓存管理"),
                XamlRoot = root,
                Content = body,
                CloseButtonText = UiText.Get("关闭"),
                DefaultButton = ContentDialogButton.Close
            };
            FitBatchDialog(dialog);

            filterInMainBtn.Click += (_, _) =>
            {
                filterInMainViewAfterClose = true;
                dialog.Hide();
            };

            RefreshView();
            await TryShowContentDialogAsync(dialog);
        }
        finally
        {
            _themeCacheDialogOpen = false;
        }

        if (mutated)
        {
            ViewModel.RefreshFilters();
            UpdateUI();
        }
        if (filterInMainViewAfterClose)
            ActivateCachedWallpapersFilterInMainView();
    }
}
