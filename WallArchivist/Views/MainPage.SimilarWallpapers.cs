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
            var result = await ShowBatchProgressAsync(UiText.Get("查找相似壁纸"), UiText.Format($"已检查 0 / {scope.Length:N0} 张"),
                (progress, cancellation) => SimilarWallpaperScanner.ScanAsync(scope,
                    new Progress<int>(done => progress.Report(UiText.Format($"已检查 {done:N0} / {scope.Length:N0} 张"))), cancellation));
            if (result.Groups.Length == 0)
            {
                ShowToastNotification(UiText.Get("相似壁纸对比"), UiText.Format($"已比较 {result.Compared:N0} / {result.Total:N0} 张预览，未发现相似组。"));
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
        var groups = result.Groups.Select(group => group.ToList()).ToList();
        int currentIndex = 0;
        var images = App.Current.Services.GetService(typeof(IImageCacheService)) as IImageCacheService;
        var wallpaperService = App.Current.Services.GetService(typeof(IWallpaperService)) as IWallpaperService;

        while (groups.Count > 0 && XamlRoot is { } root)
        {
            currentIndex = Math.Clamp(currentIndex, 0, groups.Count - 1);
            WallpaperInfo? pendingUnsubscribe = null;
            int renderGeneration = 0;

            var choices = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = groups.Select((group, index) => UiText.Format($"第 {index + 1:N0} 组 · {group.Count:N0} 张")).ToArray()
            };
            var prevButton = new Button { Content = UiText.Get("上一组"), Padding = new Thickness(10, 4, 10, 4) };
            var nextButton = new Button { Content = UiText.Get("下一组"), Padding = new Thickness(10, 4, 10, 4) };
            var navRow = new Grid { ColumnSpacing = 6 };
            navRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            navRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            navRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            navRow.Children.Add(choices);
            Grid.SetColumn(prevButton, 1);
            navRow.Children.Add(prevButton);
            Grid.SetColumn(nextButton, 2);
            navRow.Children.Add(nextButton);
            var navHeader = new TextBlock
            {
                Text = UiText.Format($"已比较 {result.Compared:N0} / {result.Total:N0} 张预览 · 剩余 {groups.Count:N0} 组"),
                FontSize = 13,
                Opacity = 0.85
            };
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
            body.Children.Add(navHeader);
            body.Children.Add(navRow);
            body.Children.Add(new ScrollViewer
            {
                Content = comparisons, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                MaxHeight = Math.Clamp(root.Size.Height - 230, 140, 500)
            });
            var dialog = new ContentDialog
            {
                Title = UiText.Get("相似壁纸对比"), XamlRoot = root, Content = body, CloseButtonText = UiText.Get("关闭")
            };
            FitBatchDialog(dialog);

            choices.SelectionChanged += (_, _) =>
            {
                if (choices.SelectedIndex < 0) return;
                currentIndex = choices.SelectedIndex;
                prevButton.IsEnabled = currentIndex > 0;
                nextButton.IsEnabled = currentIndex + 1 < groups.Count;
                int myGeneration = ++renderGeneration;
                comparisons.Children.Clear();
                comparisons.RowDefinitions.Clear();
                var group = groups[currentIndex];
                for (int i = 0; i < group.Count; i++)
                {
                    if (i % 2 == 0) comparisons.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    var match = group[i];
                    var wallpaper = match.Wallpaper;
                    var preview = new Image
                    {
                        Source = images?.GetThumbnail(wallpaper.PreviewPath), Height = root.Size.Width < 360 ? 104 : 148,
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
                        TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 2
                    };
                    ToolTipService.SetToolTip(title, title.Text);

                    long bytes = match.FolderBytes ?? ViewModel.DiskSizeOf(wallpaper);
                    string sizeText = bytes > 0 ? WallpaperDiskSize.FormatCompact(bytes) : UiText.Get("大小未知");
                    var metaParts = new List<string>();
                    if (SimilarWallpaperTypeLabel(wallpaper.WallpaperType) is { Length: > 0 } typeLabel)
                        metaParts.Add(typeLabel);
                    metaParts.Add(sizeText);
                    if (wallpaper.IsFavorite) metaParts.Add(UiText.Get("已收藏"));

                    var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                    if (wallpaper.ProjectJsonPath is { Length: > 0 } projectPath)
                    {
                        var apply = new Button { Content = UiText.Get("设为壁纸"), Padding = new Thickness(8, 3, 8, 3), FontSize = 12 };
                        apply.Click += (_, _) => wallpaperService?.SwitchWallpaper(projectPath);
                        actions.Children.Add(apply);

                        var openDir = new Button { Content = UiText.Get("本地目录"), Padding = new Thickness(8, 3, 8, 3), FontSize = 12 };
                        openDir.Click += (_, _) => WallpaperItem.OpenWallpaperLocation(projectPath);
                        actions.Children.Add(openDir);
                    }

                    var links = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    if (WorkshopSubscriptions.IdOf(wallpaper) is var id && id != 0)
                    {
                        var workshop = new HyperlinkButton
                        {
                            Content = UiText.Get("工坊页面"), Padding = new Thickness(0, 2, 0, 2), FontSize = 12,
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
                    panel.Children.Add(new TextBlock { Text = string.Join(" · ", metaParts), FontSize = 12 });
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

            if (pendingUnsubscribe is null) break;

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
                    group.RemoveAll(item =>
                        (removedPath is not null && string.Equals(item.Wallpaper.ProjectJsonPath, removedPath, StringComparison.OrdinalIgnoreCase))
                        || (removedId != 0 && WorkshopSubscriptions.IdOf(item.Wallpaper) == removedId));
                }
                groups.RemoveAll(group => group.Count < 2);
            }
        }
    }

    private static string SimilarWallpaperTypeLabel(string? type) => (type ?? "").Trim().ToLowerInvariant() switch
    {
        "scene" => UiText.Get("场景"),
        "video" => UiText.Get("视频"),
        "web" => UiText.Get("网页"),
        "application" => UiText.Get("应用"),
        "preset" => UiText.Get("预设"),
        "image" => UiText.Get("图片"),
        _ => ""
    };
}
