using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private Button? _workshopFavoritesButton;

    private void WorkshopFavoritesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_batchOperationRunning || ViewModel.IsLoading || sender is not FrameworkElement anchor) return;

        var selected = ResolveSelectedBatchWallpapers().Select(WorkshopSubscriptions.IdOf).ToArray();
        var ids = selected.Where(id => id != 0).Distinct().ToArray();
        int local = selected.Count(id => id == 0);
        bool filterActive = ViewModel.WorkshopFavoriteFilter is not null;

        var menu = UiFlyouts.CreateMenu();
        var filter = new ToggleMenuFlyoutItem { Text = UiText.Get("只看 Wallpaper Engine 收藏"), IsChecked = filterActive };
        ToolTipService.SetToolTip(filter, filterActive ? UiText.Get("取消按 Wallpaper Engine 收藏筛选。")
            : UiText.Get("用当前 Steam 账号的 Wallpaper Engine 收藏筛选壁纸。"));
        filter.Click += async (_, _) =>
        {
            if (filterActive)
            {
                ViewModel.SetWorkshopFavoriteFilter(null);
                UpdateUI(resetScroll: true);
            }
            else await LoadWorkshopFavoritesAsync();
        };
        menu.Items.Add(filter);
        if (filterActive)
        {
            var refresh = new MenuFlyoutItem { Text = UiText.Get("刷新我的收藏") };
            ToolTipService.SetToolTip(refresh, UiText.Get("重新读取当前 Steam 账号的收藏。"));
            refresh.Click += async (_, _) => await LoadWorkshopFavoritesAsync();
            menu.Items.Add(refresh);
        }

        menu.Items.Add(new MenuFlyoutSeparator());
        var add = new MenuFlyoutItem { Text = UiText.Get("加入我的收藏"), IsEnabled = ids.Length > 0 };
        ToolTipService.SetToolTip(add, UiText.Get("将选中的工坊壁纸加入 Wallpaper Engine 收藏。"));
        add.Click += async (_, _) => await EditWorkshopFavoritesAsync(ids, local, favorite: true);
        var remove = new MenuFlyoutItem { Text = UiText.Get("从我的收藏移除…"), IsEnabled = ids.Length > 0 };
        ToolTipService.SetToolTip(remove, UiText.Get("先核对已选壁纸，再移除 Wallpaper Engine 收藏标记。"));
        remove.Click += async (_, _) => await EditWorkshopFavoritesAsync(ids, local, favorite: false);
        menu.Items.Add(add);
        menu.Items.Add(remove);
        menu.ShowAt(anchor);
    }

    private async Task LoadWorkshopFavoritesAsync(bool requireBatchMode = true)
    {
        if (_batchOperationRunning || XamlRoot is null) return;
        _batchOperationRunning = true;
        try
        {
            string? executable = WallpaperEngineExecutable();
            var favorites = await ShowBatchProgressAsync(UiText.Get("我的收藏"), UiText.Get("正在从 Steam 读取 Wallpaper Engine 收藏…"),
                (_, cancellation) => WorkshopSubscriptions.ReadFavoritesAsync(executable, cancellation));
            if (requireBatchMode && !_isBatchMode) return;
            ViewModel.SetWorkshopFavoriteFilter(favorites);
            UpdateUI(resetScroll: true);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (IsBatchError(error))
        {
            ShowToastNotification(UiText.Get("无法读取我的收藏"), WorkshopErrorMessage(error));
        }
        finally { _batchOperationRunning = false; }
    }

    private async Task EditWorkshopFavoritesAsync(ulong[] ids, int local, bool favorite)
    {
        if (_batchOperationRunning || ids.Length == 0 || XamlRoot is null) return;

        string removeTitle = UiText.Get("从我的收藏移除");
        string title = favorite ? UiText.Get("加入我的收藏") : removeTitle;
        _batchOperationRunning = true;
        try
        {
            if (!favorite)
            {
                string message = UiText.Format($"从当前 Steam 账号的 Wallpaper Engine 收藏中移除 {ids.Length:N0} 项。");
                if (local > 0) message += UiText.Format($"\n\n将跳过 {local:N0} 张本地壁纸。");
                var confirm = new ContentDialog
                {
                    Title = removeTitle, Content = BatchDialogText(message), XamlRoot = XamlRoot,
                    PrimaryButtonText = UiText.Get("移除收藏"), CloseButtonText = UiText.Get("返回"), DefaultButton = ContentDialogButton.Close
                };
                FitBatchDialog(confirm);
                if (await TryShowContentDialogAsync(confirm) != ContentDialogResult.Primary) return;
            }

            string? executable = WallpaperEngineExecutable();
            var result = await ShowBatchProgressAsync(title, UiText.Format($"已处理 0 / {ids.Length:N0} 项"),
                (report, cancellation) => WorkshopSubscriptions.SetFavoritesAsync(executable, ids, favorite,
                    new Progress<int>(count => report.Report(UiText.Format($"已处理 {count:N0} / {ids.Length:N0} 项"))), cancellation));

            if (ViewModel.WorkshopFavoriteFilter is { } active && result.Succeeded.Count > 0)
            {
                var updated = active.ToHashSet();
                if (favorite) updated.UnionWith(result.Succeeded);
                else updated.ExceptWith(result.Succeeded);
                ViewModel.SetWorkshopFavoriteFilter(updated);
                UpdateUI();
            }

            string action = favorite ? UiText.Get("加入") : UiText.Get("移除");
            var status = new List<string> { UiText.Format($"Steam 已确认{action} {result.Succeeded.Count:N0} 项。") };
            if (local > 0) status.Add(UiText.Format($"已跳过 {local:N0} 张本地壁纸。"));
            if (result.Unconfirmed > 0) status.Add(UiText.Format($"{result.Unconfirmed:N0} 项未获确认，可刷新收藏后重试。"));
            if (result.NotAttempted > 0) status.Add(UiText.Format($"{result.NotAttempted:N0} 项未提交。"));
            ShowToastNotification(UiText.Get("我的收藏"), string.Concat(status));
        }
        catch (Exception error) when (IsBatchError(error))
        {
            ShowToastNotification(UiText.Get("无法编辑我的收藏"), WorkshopErrorMessage(error));
        }
        finally { _batchOperationRunning = false; }
    }
}
