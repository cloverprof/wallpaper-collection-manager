using WallpaperDockWinUI.Services;

namespace WallpaperDockWinUI.Views;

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
            await ShowSimilarWallpapersAsync(result);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (IsBatchError(error)) { ShowToastNotification(UiText.Get("对比失败"), error.Message); }
        finally { _batchOperationRunning = false; }
    }

    private async Task ShowSimilarWallpapersAsync(SimilarWallpaperScan result)
    {
        var choices = new ComboBox
        {
            Header = UiText.Format($"已比较 {result.Compared:N0} / {result.Total:N0} 张预览"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = result.Groups.Select((group, index) => UiText.Format($"第 {index + 1:N0} 组 · {group.Length:N0} 张")).ToArray()
        };
        var comparisons = new Grid { ColumnSpacing = 10, RowSpacing = 12 };
        comparisons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        comparisons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var images = App.Current.Services.GetService(typeof(IImageCacheService)) as IImageCacheService;
        choices.SelectionChanged += (_, _) =>
        {
            if (choices.SelectedIndex < 0) return;
            comparisons.Children.Clear();
            comparisons.RowDefinitions.Clear();
            var group = result.Groups[choices.SelectedIndex];
            for (int i = 0; i < group.Length; i++)
            {
                if (i % 2 == 0) comparisons.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var match = group[i];
                var wallpaper = match.Wallpaper;
                var preview = new Image
                {
                    Source = images?.GetThumbnail(wallpaper.PreviewPath), Height = XamlRoot.Size.Width < 360 ? 104 : 148,
                    Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform
                };
                preview.ImageOpened += async (_, _) =>
                {
                    if (images is null || preview.Source is not Microsoft.UI.Xaml.Media.Imaging.BitmapImage firstFrame) return;
                    var fallback = await images.GetGifFallbackAsync(firstFrame);
                    if (fallback is not null && ReferenceEquals(preview.Source, firstFrame)) preview.Source = fallback;
                };
                var title = new TextBlock
                {
                    Text = wallpaper.Alias ?? wallpaper.Title ?? UiText.Get("未命名壁纸"),
                    TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 2
                };
                ToolTipService.SetToolTip(title, title.Text);
                var panel = new StackPanel { Spacing = 4 };
                panel.Children.Add(preview);
                panel.Children.Add(title);
                panel.Children.Add(new TextBlock { Text = FormatFolderSize(match.FolderBytes), FontSize = 12 });
                if (WorkshopSubscriptions.IdOf(wallpaper) is var id && id != 0)
                {
                    var workshop = new HyperlinkButton
                    {
                        Content = UiText.Get("工坊页面"), Padding = new Thickness(0, 4, 0, 4),
                        NavigateUri = new Uri($"https://steamcommunity.com/sharedfiles/filedetails/?id={id}")
                    };
                    ToolTipService.SetToolTip(workshop, UiText.Get("在浏览器里打开这张壁纸的 Steam 工坊页。"));
                    panel.Children.Add(workshop);
                }
                Grid.SetColumn(panel, i % 2);
                Grid.SetRow(panel, i / 2);
                comparisons.Children.Add(panel);
            }
        };
        choices.SelectedIndex = 0;
        var body = new StackPanel { Spacing = 12 };
        body.Children.Add(choices);
        body.Children.Add(new ScrollViewer
        {
            Content = comparisons, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = Math.Clamp(XamlRoot.Size.Height - 220, 140, 480)
        });
        var dialog = new ContentDialog
        {
            Title = UiText.Get("相似壁纸对比"), XamlRoot = XamlRoot, Content = body, CloseButtonText = UiText.Get("关闭")
        };
        FitBatchDialog(dialog);
        await dialog.ShowAsync();
    }

    private static string FormatFolderSize(long? size) => size switch
    {
        null => UiText.Get("大小未知"),
        >= 1_000_000_000 => $"{size.Value / 1_000_000_000d:0.##} GB",
        >= 1_000_000 => $"{size.Value / 1_000_000d:0.##} MB",
        >= 1_000 => $"{size.Value / 1_000d:0.##} KB",
        _ => $"{size.Value:N0} B"
    };
}
