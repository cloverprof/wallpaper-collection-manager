using System.Globalization;
using Microsoft.UI.Xaml.Controls.Primitives;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private static readonly StringComparer GalleryNameComparer =
        StringComparer.Create(CultureInfo.GetCultureInfo("zh-CN"), ignoreCase: true);
    private bool _readingSortSubscriptionTimes;
    private bool _readingSortDiskSizes;
    private DateTimeOffset _subscriptionTimesReadAt;

    private void GallerySortButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null || ViewModel.IsLoading) return;

        var editor = new GallerySortEditor(ViewModel.GallerySortRules)
        {
            Width = Math.Clamp(XamlRoot.Size.Width - 36, 160, 320)
        };
        var presenter = new Style(typeof(FlyoutPresenter));
        presenter.Setters.Add(new Setter(FlyoutPresenter.PaddingProperty, new Thickness(12)));
        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
            Content = editor,
            FlyoutPresenterStyle = presenter
        };
        editor.ApplyButton.Click += async (_, _) =>
        {
            try
            {
                ViewModel.SaveGallerySortRules(editor.Rules);
                flyout.Hide();
                UpdateUI(resetScroll: true);
                await RefreshSortSubscriptionTimesAsync();
            }
            catch (Exception error) when (IsBatchError(error))
            {
                ShowToastNotification(UiText.Get("排序保存失败"), error.Message);
            }
        };
        flyout.ShowAt(GallerySortButton);
    }

    private WallpaperGalleryEntry[] SortGalleryEntries(WallpaperGalleryEntry[] entries)
    {
        var rules = ViewModel.GallerySortRules;
        if (entries.Length < 2 || rules.Count == 0) return entries;

        // Keep the folder section before the direct wallpaper section.
        var sorted = entries.OrderBy(entry => entry.Folder is null);
        foreach (var rule in rules)
        {
            sorted = rule.Field switch
            {
                GallerySortField.WallpaperCount => rule.Descending
                    ? sorted.ThenByDescending(entry => entry.Folder?.Count ?? 1)
                    : sorted.ThenBy(entry => entry.Folder?.Count ?? 1),
                GallerySortField.Name => rule.Descending
                    ? sorted.ThenByDescending(entry => entry.Name, GalleryNameComparer)
                    : sorted.ThenBy(entry => entry.Name, GalleryNameComparer),
                GallerySortField.SubscriptionTime =>
                    sorted.ThenBy(EntrySubscriptionTime, SubscriptionTimeComparer(rule.Descending)),
                GallerySortField.DiskSize =>
                    sorted.ThenBy(EntryDiskSize, DiskSizeComparer(rule.Descending)),
                _ => sorted
            };
        }
        return sorted.ToArray();
    }

    private uint EntrySubscriptionTime(WallpaperGalleryEntry entry)
    {
        if (entry.Folder is { } folder) return folder.LatestSubscriptionTime;
        return entry.Wallpaper is { } wallpaper ? ViewModel.SubscriptionTimeOf(wallpaper) : 0;
    }

    private long EntryDiskSize(WallpaperGalleryEntry entry)
    {
        if (entry.Folder is { } folder) return folder.TotalBytes;
        return entry.Wallpaper is { } wallpaper ? ViewModel.DiskSizeOf(wallpaper) : 0;
    }

    private static IComparer<uint> SubscriptionTimeComparer(bool descending) =>
        Comparer<uint>.Create((left, right) =>
        {
            if (left == right) return 0;
            if (left == 0) return 1;
            if (right == 0) return -1;
            return descending ? right.CompareTo(left) : left.CompareTo(right);
        });

    private static IComparer<long> DiskSizeComparer(bool descending) =>
        Comparer<long>.Create((left, right) =>
        {
            if (left == right) return 0;
            if (left <= 0) return 1;
            if (right <= 0) return -1;
            return descending ? right.CompareTo(left) : left.CompareTo(right);
        });

    private async Task RefreshSortDiskSizesAsync()
    {
        if (_readingSortDiskSizes || !ViewModel.HasUnmeasuredDiskSizes) return;

        _readingSortDiskSizes = true;
        GallerySortIcon.Visibility = Visibility.Collapsed;
        GallerySortProgress.Visibility = Visibility.Visible;
        GallerySortProgress.IsActive = true;
        var description = ToolTipService.GetToolTip(GallerySortButton);
        ToolTipService.SetToolTip(GallerySortButton, UiText.Get("正在统计壁纸占用大小"));
        try
        {
            bool updated = await ViewModel.RefreshDiskSizesAsync();
            if (updated && ViewModel.SortsByDiskSize) UpdateUI();
        }
        finally
        {
            _readingSortDiskSizes = false;
            if (!_readingSortSubscriptionTimes)
            {
                GallerySortProgress.IsActive = false;
                GallerySortProgress.Visibility = Visibility.Collapsed;
                GallerySortIcon.Visibility = Visibility.Visible;
            }
            ToolTipService.SetToolTip(GallerySortButton, description);
        }
    }

    private async Task RefreshSortSubscriptionTimesAsync()
    {
        await RefreshSortDiskSizesAsync();
        if (_readingSortSubscriptionTimes || !ViewModel.SortsBySubscriptionTime
            || DateTimeOffset.UtcNow - _subscriptionTimesReadAt < TimeSpan.FromMinutes(2)) return;

        _readingSortSubscriptionTimes = true;
        GallerySortIcon.Visibility = Visibility.Collapsed;
        GallerySortProgress.Visibility = Visibility.Visible;
        GallerySortProgress.IsActive = true;
        var description = ToolTipService.GetToolTip(GallerySortButton);
        ToolTipService.SetToolTip(GallerySortButton, UiText.Get("正在读取 Steam 订阅时间"));
        try
        {
            var times = await WorkshopSubscriptions.ReadSubscriptionTimesAsync(WallpaperEngineExecutable());
            ViewModel.SetSubscriptionTimes(times);
            _subscriptionTimesReadAt = DateTimeOffset.UtcNow;
            if (ViewModel.SortsBySubscriptionTime) UpdateUI();
        }
        catch (Exception error) when (IsBatchError(error) || error is TimeoutException)
        {
            if (ViewModel.SortsBySubscriptionTime)
                ShowToastNotification(UiText.Get("订阅时间暂不可用"), UiText.Get("确认 Steam 已登录后，可以重新应用排序。"));
        }
        finally
        {
            _readingSortSubscriptionTimes = false;
            GallerySortProgress.IsActive = false;
            GallerySortProgress.Visibility = Visibility.Collapsed;
            GallerySortIcon.Visibility = Visibility.Visible;
            ToolTipService.SetToolTip(GallerySortButton, description);
        }
    }
}
