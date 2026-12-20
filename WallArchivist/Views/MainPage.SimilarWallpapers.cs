using Microsoft.UI.Xaml.Automation;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private async void SimilarWallpapers_Click(object sender, RoutedEventArgs e)
    {
        if (_batchOperationRunning || ViewModel.IsLoading || XamlRoot is null) return;
        var scope = ViewModel.Wallpapers.ToArray();
        if (scope.Length < 2)
        {
            ShowToastNotification(UiText.Get("相似壁纸对比"), UiText.Get("当前筛选结果至少需要两张壁纸。"));
            return;
        }

        _batchOperationRunning = true;
        try
        {
            var ignored = SimilarIgnoreStore.Load(LocalDataPaths.ProfileDirectory);
            var result = await ShowBatchProgressAsync(UiText.Get("查找相似壁纸"), UiText.Format($"已检查 0 / {scope.Length:N0} 张"),
                (progress, cancellation) => SimilarWallpaperScanner.ScanAsync(scope,
                    new Progress<int>(done => progress.Report(UiText.Format($"已检查 {done:N0} / {scope.Length:N0} 张"))),
                    cancellation, ignored));
            if (result.Groups.Length == 0)
            {
                string extra = ignored.Count > 0 ? $"（{UiText.Format($"已忽略 {ignored.Count:N0} 对")}）" : "";
                ShowToastNotification(UiText.Get("相似壁纸对比"),
                    UiText.Format($"已比较 {result.Compared:N0} / {result.Total:N0} 张预览，未发现相似组。") + extra);
                return;
            }
            _batchOperationRunning = false;
            await ShowSimilarWallpapersAsync(result);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (IsBatchError(error)) { ShowToastNotification(UiText.Get("对比失败"), error.Message); }
        finally { _batchOperationRunning = false; }
    }

    private async Task ShowSimilarWallpapersAsync(SimilarWallpaperScan result)
    {
        var groups = result.Groups.Select(group => (Members: group.Members.ToList(), group.MatchSummary)).ToList();
        int ignoredPairCount = result.IgnoredPairCount;
        int currentIndex = 0;
        var images = App.Current.Services.GetService(typeof(IImageCacheService)) as IImageCacheService;
        var wallpaperService = App.Current.Services.GetService(typeof(IWallpaperService)) as IWallpaperService;
        var refLookup = ViewModel.BuildWallpaperReferenceLookup();

        while (groups.Count > 0 && XamlRoot is { } root)
        {
            currentIndex = Math.Clamp(currentIndex, 0, groups.Count - 1);
            WallpaperInfo? pendingUnsubscribe = null;
            bool ignoredCurrentGroup = false;
            int renderGeneration = 0;

            var choices = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = groups.Select((group, index) =>
                    $"{UiText.Format($"第 {index + 1:N0} 组 · {group.Members.Count:N0} 张")} · {FormatSimilarMatchSummary(group.MatchSummary)}").ToArray()
            };
            var prevButton = new Button { Content = UiText.Get("上一组"), Padding = new Thickness(10, 4, 10, 4) };
            var nextButton = new Button { Content = UiText.Get("下一组"), Padding = new Thickness(10, 4, 10, 4) };
            var ignoreButton = new Button { Content = UiText.Get("并非相似"), Padding = new Thickness(10, 4, 10, 4) };
            ToolTipService.SetToolTip(ignoreButton, UiText.Get("将当前分组标记为“并非相似”，之后扫描将不再归为一组。"));

            var navRow = new Grid { ColumnSpacing = 6 };
            navRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            navRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            navRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            navRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            navRow.Children.Add(choices);
            Grid.SetColumn(prevButton, 1);
            navRow.Children.Add(prevButton);
            Grid.SetColumn(nextButton, 2);
            navRow.Children.Add(nextButton);
            Grid.SetColumn(ignoreButton, 3);
            navRow.Children.Add(ignoreButton);

            var headerRow = new Grid { ColumnSpacing = 8 };
            headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var navHeader = new TextBlock
            {
                Text = UiText.Format($"已比较 {result.Compared:N0} / {result.Total:N0} 张预览 · 剩余 {groups.Count:N0} 组"),
                FontSize = 13,
                Opacity = 0.85,
                VerticalAlignment = VerticalAlignment.Center
            };
            headerRow.Children.Add(navHeader);

            var resetIgnoredButton = new HyperlinkButton
            {
                Content = UiText.Get("重置忽略"),
                FontSize = 12,
                Padding = new Thickness(4, 0, 4, 0),
                Foreground = ThemeService.Brush("PrimaryBrush"),
                Visibility = ignoredPairCount > 0 ? Visibility.Visible : Visibility.Collapsed
            };
            ToolTipService.SetToolTip(resetIgnoredButton, UiText.Get("清空所有已忽略的“并非相似”配对记录"));
            Grid.SetColumn(resetIgnoredButton, 1);
            headerRow.Children.Add(resetIgnoredButton);

            prevButton.Click += (_, _) =>
            {
                if (choices.SelectedIndex > 0) choices.SelectedIndex--;
            };
            nextButton.Click += (_, _) =>
            {
                if (choices.SelectedIndex + 1 < groups.Count) choices.SelectedIndex++;
            };

            var comparisons = new Grid { ColumnSpacing = 10, RowSpacing = 12 };
            comparisons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            comparisons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var body = new StackPanel { Spacing = 10 };
            body.Children.Add(headerRow);
            body.Children.Add(navRow);
            body.Children.Add(new ScrollViewer
            {
                Content = comparisons,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                MaxHeight = Math.Clamp(root.Size.Height - 230, 140, 500)
            });
            var dialog = new ContentDialog
            {
                Title = UiText.Get("相似壁纸对比"),
                XamlRoot = root,
                Content = body,
                CloseButtonText = UiText.Get("关闭")
            };
            FitBatchDialog(dialog);

            resetIgnoredButton.Click += (_, _) =>
            {
                SimilarIgnoreStore.Clear(LocalDataPaths.ProfileDirectory);
                ignoredPairCount = 0;
                resetIgnoredButton.Visibility = Visibility.Collapsed;
                ShowToastNotification(UiText.Get("相似壁纸对比"), UiText.Get("已清空忽略记录"));
            };

            ignoreButton.Click += (_, _) =>
            {
                if (currentIndex < 0 || currentIndex >= groups.Count) return;
                var refs = groups[currentIndex].Members.Select(m => WorkshopWallpaperReference.ForWallpaper(m.Wallpaper)).ToArray();
                ignoredPairCount = SimilarIgnoreStore.AddGroupPairs(LocalDataPaths.ProfileDirectory, refs);
                groups.RemoveAt(currentIndex);
                ignoredCurrentGroup = true;
                dialog.Hide();
            };

            choices.SelectionChanged += (_, _) =>
            {
                if (choices.SelectedIndex < 0) return;
                currentIndex = choices.SelectedIndex;
                prevButton.IsEnabled = currentIndex > 0;
                nextButton.IsEnabled = currentIndex + 1 < groups.Count;
                int myGeneration = ++renderGeneration;
                ReleaseSimilarCardImages(comparisons);
                comparisons.Children.Clear();
                comparisons.RowDefinitions.Clear();
                var group = groups[currentIndex].Members;
                var monitors = ViewModel.Monitors;

                for (int i = 0; i < group.Count; i++)
                {
                    if (i % 2 == 0) comparisons.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    var match = group[i];
                    var wallpaper = match.Wallpaper;
                    var preview = new Image
                    {
                        Source = images?.GetThumbnail(wallpaper.PreviewPath),
                        Height = root.Size.Width < 360 ? 104 : 148,
                        Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform
                    };
                    if (preview.Source is null && images is not null && !string.IsNullOrWhiteSpace(wallpaper.PreviewPath))
                    {
                        var targetImage = preview;
                        var previewPath = wallpaper.PreviewPath;
                        targetImage.Loaded += async (_, _) =>
                        {
                            try
                            {
                                if (targetImage.Source is null && myGeneration == renderGeneration)
                                {
                                    var bmp = await images.GetThumbnailAsync(previewPath);
                                    if (myGeneration == renderGeneration && targetImage.Source is null)
                                        targetImage.Source = bmp;
                                }
                            }
                            catch (Exception ex) when (ex is not OutOfMemoryException)
                            {
                                System.Diagnostics.Debug.WriteLine($"Similar preview load skipped: {ex.Message}");
                            }
                        };
                    }
                    var title = new TextBlock
                    {
                        Text = wallpaper.DisplayName,
                        TextWrapping = TextWrapping.Wrap,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxLines = 2
                    };
                    ToolTipService.SetToolTip(title, title.Text);

                    long bytes = match.FolderBytes ?? ViewModel.DiskSizeOf(wallpaper);
                    string sizeText = bytes > 0 ? WallpaperDiskSize.FormatCompact(bytes) : UiText.Get("大小未知");
                    var metaParts = new List<string>();
                    if (SimilarWallpaperTypeLabel(wallpaper.WallpaperType) is { Length: > 0 } typeLabel)
                        metaParts.Add(typeLabel);
                    if (match.PreviewWidth > 0 && match.PreviewHeight > 0)
                        metaParts.Add(FormatResolutionAndAspect(match.PreviewWidth, match.PreviewHeight));
                    metaParts.Add(sizeText);
                    if (wallpaper.IsFavorite) metaParts.Add(UiText.Get("已收藏"));

                    var refsList = ViewModels.MainViewModel.ReferencesForWallpaper(wallpaper, refLookup);

                    var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                    if (wallpaper.ProjectJsonPath is { Length: > 0 } projectPath)
                    {
                        if (monitors.Count > 1)
                        {
                            var applySplit = new SplitButton
                            {
                                Content = UiText.Get("设为壁纸"),
                                Padding = new Thickness(8, 3, 8, 3),
                                FontSize = 12
                            };
                            applySplit.Click += (_, _) => wallpaperService?.SwitchWallpaper(projectPath);
                            var monitorMenu = new MenuFlyout();
                            var allItem = new MenuFlyoutItem { Text = UiText.Get("应用到所有显示器") };
                            allItem.Click += (_, _) => wallpaperService?.SwitchWallpaper(projectPath);
                            monitorMenu.Items.Add(allItem);
                            monitorMenu.Items.Add(new MenuFlyoutSeparator());
                            for (int m = 0; m < monitors.Count; m++)
                            {
                                int monitorIdx = monitors[m].Index;
                                var mItem = new MenuFlyoutItem { Text = UiText.Format($"应用到显示器 {m + 1}") };
                                mItem.Click += (_, _) => wallpaperService?.SwitchWallpaper(projectPath, monitorIdx);
                                monitorMenu.Items.Add(mItem);
                            }
                            applySplit.Flyout = monitorMenu;
                            actions.Children.Add(applySplit);
                        }
                        else
                        {
                            var apply = new Button { Content = UiText.Get("设为壁纸"), Padding = new Thickness(8, 3, 8, 3), FontSize = 12 };
                            apply.Click += (_, _) => wallpaperService?.SwitchWallpaper(projectPath);
                            actions.Children.Add(apply);
                        }

                        var openDir = new Button { Content = UiText.Get("本地目录"), Padding = new Thickness(8, 3, 8, 3), FontSize = 12 };
                        openDir.Click += (_, _) => WallpaperItem.OpenWallpaperLocation(projectPath);
                        actions.Children.Add(openDir);
                    }

                    var links = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    if (WorkshopSubscriptions.IdOf(wallpaper) is var id && id != 0)
                    {
                        var workshop = new HyperlinkButton
                        {
                            Content = UiText.Get("工坊页面"),
                            Padding = new Thickness(0, 2, 0, 2),
                            FontSize = 12,
                            Foreground = ThemeService.Brush("PrimaryBrush"),
                            NavigateUri = new Uri($"https://steamcommunity.com/sharedfiles/filedetails/?id={id}")
                        };
                        ToolTipService.SetToolTip(workshop, UiText.Get("在浏览器里打开这张壁纸的 Steam 工坊页。"));
                        links.Children.Add(workshop);

                        var unsub = new Button { Content = UiText.Get("取消订阅…"), Padding = new Thickness(8, 3, 8, 3), FontSize = 12 };
                        ToolTipService.SetToolTip(unsub, UiText.Get("从当前 Steam 账号退订这张壁纸，完成后返回剩余相似组。"));
                        unsub.Click += (_, _) =>
                        {
                            pendingUnsubscribe = wallpaper;
                            dialog.Hide();
                        };
                        links.Children.Add(unsub);
                    }

                    var panel = new StackPanel { Spacing = 4 };
                    panel.Children.Add(preview);
                    panel.Children.Add(title);
                    panel.Children.Add(new TextBlock { Text = string.Join(" · ", metaParts), FontSize = 12, Opacity = 0.85 });
                    if (refsList.Length > 0)
                    {
                        string refSummary = string.Join("、", refsList.Take(3)) + (refsList.Length > 3 ? "…" : "");
                        var refText = new TextBlock
                        {
                            Text = UiText.Format($"已引用：{refSummary}"),
                            FontSize = 11,
                            Foreground = ThemeService.Brush("PrimaryBrush"),
                            TextTrimming = TextTrimming.CharacterEllipsis
                        };
                        ToolTipService.SetToolTip(refText, string.Join("\n", refsList));
                        panel.Children.Add(refText);
                    }
                    if (actions.Children.Count > 0) panel.Children.Add(actions);
                    if (links.Children.Count > 0) panel.Children.Add(links);
                    Grid.SetColumn(panel, i % 2);
                    Grid.SetRow(panel, i / 2);
                    comparisons.Children.Add(panel);
                }
            };
            choices.SelectedIndex = currentIndex;
            await dialog.ShowAsync();
            renderGeneration++;
            ReleaseSimilarCardImages(comparisons);
            comparisons.Children.Clear();

            if (ignoredCurrentGroup) continue;
            if (pendingUnsubscribe is null) break;

            var unsubRefs = ViewModels.MainViewModel.ReferencesForWallpaper(pendingUnsubscribe, refLookup);
            if (unsubRefs.Length > 0 && XamlRoot is { } confirmRoot)
            {
                var warnBody = new StackPanel { Spacing = 6 };
                warnBody.Children.Add(new TextBlock { Text = UiText.Get("这张壁纸正被以下列表引用："), TextWrapping = TextWrapping.Wrap });
                warnBody.Children.Add(new TextBlock
                {
                    Text = string.Join("\n", unsubRefs.Select(r => $"• {r}")),
                    TextWrapping = TextWrapping.Wrap,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                });
                warnBody.Children.Add(new TextBlock
                {
                    Text = UiText.Get("退订后这些列表中的条目将失效，确定继续退订吗？"),
                    TextWrapping = TextWrapping.Wrap,
                    Opacity = 0.85
                });
                var confirm = new ContentDialog
                {
                    XamlRoot = confirmRoot,
                    Title = UiText.Get("确认退订被引用的壁纸"),
                    Content = warnBody,
                    PrimaryButtonText = UiText.Get("继续退订"),
                    CloseButtonText = UiText.Get("取消"),
                    DefaultButton = ContentDialogButton.Close
                };
                FitBatchDialog(confirm);
                if (await confirm.ShowAsync() != ContentDialogResult.Primary) continue;
            }

            string? removedPath = pendingUnsubscribe.ProjectJsonPath;
            ulong removedId = WorkshopSubscriptions.IdOf(pendingUnsubscribe);
            await UnsubscribeWallpapersAsync([pendingUnsubscribe]);
            bool stillInLibrary = ViewModel.WallpaperSetLibrary.Any(w =>
                (removedPath is not null && string.Equals(w.ProjectJsonPath, removedPath, StringComparison.OrdinalIgnoreCase))
                || (removedId != 0 && WorkshopSubscriptions.IdOf(w) == removedId));
            if (!stillInLibrary)
            {
                foreach (var group in groups)
                {
                    group.Members.RemoveAll(item =>
                        (removedPath is not null && string.Equals(item.Wallpaper.ProjectJsonPath, removedPath, StringComparison.OrdinalIgnoreCase))
                        || (removedId != 0 && WorkshopSubscriptions.IdOf(item.Wallpaper) == removedId));
                }
                groups.RemoveAll(group => group.Members.Count < 2);
            }
        }

        App.ReclaimMemory(compactLoh: true, trimWorkingSet: false);
    }

    private static void ReleaseSimilarCardImages(Grid container)
    {
        foreach (var child in container.Children)
        {
            if (child is Panel panel)
            {
                foreach (var inner in panel.Children)
                {
                    if (inner is Image img) img.Source = null;
                }
            }
        }
    }

    private static string FormatSimilarMatchSummary(SimilarGroupMatchSummary summary) => summary switch
    {
        SimilarGroupMatchSummary.FullFrame => UiText.Get("整图相似"),
        SimilarGroupMatchSummary.CroppedOrFramed => UiText.Get("裁切或黑边相似"),
        SimilarGroupMatchSummary.Mixed => UiText.Get("混合匹配"),
        _ => ""
    };

    private static string FormatResolutionAndAspect(int width, int height)
    {
        if (width <= 0 || height <= 0) return "";
        double ratio = width / (double)height;
        string aspect = Math.Abs(ratio - 16.0 / 9.0) < 0.06 ? "16:9"
            : Math.Abs(ratio - 16.0 / 10.0) < 0.05 ? "16:10"
            : Math.Abs(ratio - 21.0 / 9.0) < 0.09 ? "21:9"
            : Math.Abs(ratio - 4.0 / 3.0) < 0.05 ? "4:3"
            : Math.Abs(ratio - 1.0) < 0.04 ? "1:1"
            : Math.Abs(ratio - 9.0 / 16.0) < 0.04 ? "9:16"
            : $"{ratio:0.##}:1";
        return $"{width}×{height} ({aspect})";
    }

    private static string SimilarWallpaperTypeLabel(string? type) => (type ?? "").Trim().ToLowerInvariant() switch
    {
        "scene" => UiText.Get("场景"),
        "video" => UiText.Get("视频"),
        "web" => UiText.Get("网页"),
        "application" => UiText.Get("应用程序"),
        "preset" => UiText.Get("预设"),
        "image" => UiText.Get("图片"),
        _ => ""
    };
}
