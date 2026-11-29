using System.IO;
using System.Text.Json;
using WallpaperDockWinUI.Services;

namespace WallpaperDockWinUI.Views;

public sealed partial class MainPage
{
    private bool _batchOperationRunning;

    private string? WallpaperEngineExecutable() =>
        (App.Current.Services.GetService(typeof(IWallpaperService)) as IWallpaperService)?.GetWallpaperEnginePath();

    private void AddToPlaylistButton_Click(object sender, RoutedEventArgs e)
    {
        if (_batchOperationRunning || sender is not FrameworkElement anchor) return;
        var selected = SelectedGalleryWallpapers().ToArray();
        if (selected.Length == 0) return;

        var menu = new MenuFlyout();
        var engineMenu = new MenuFlyoutSubItem { Text = "Wallpaper Engine", MaxHeight = 360 };
        try
        {
            var store = new WallpaperEnginePlaylists(WallpaperEngineExecutable());
            foreach (var playlist in store.ReadPlaylists())
            {
                var target = new MenuFlyoutItem
                {
                    Text = playlist.CloudManaged ? $"{playlist.Name}（Steam 云同步）" : playlist.Name,
                    IsEnabled = !playlist.CloudManaged
                };
                target.Click += async (_, _) => await AddToEnginePlaylistAsync(store, playlist.Name, false, selected);
                engineMenu.Items.Add(target);
            }
            var create = new MenuFlyoutItem { Text = "新建本机播放列表…" };
            create.Click += async (_, _) =>
            {
                string? name = await AskPlaylistNameAsync();
                if (name is not null) await AddToEnginePlaylistAsync(store, name, true, selected);
            };
            if (engineMenu.Items.Count > 0) engineMenu.Items.Add(new MenuFlyoutSeparator());
            engineMenu.Items.Add(create);
        }
        catch (Exception error) when (IsBatchError(error))
        {
            engineMenu.Items.Add(new MenuFlyoutItem { Text = "无法读取列表，请先打开 Wallpaper Engine", IsEnabled = false });
        }
        menu.Items.Add(engineMenu);

        var dockMenu = new MenuFlyoutSubItem { Text = AppIdentity.Name, MaxHeight = 360 };
        foreach (string playlist in ViewModel.Playlists)
        {
            var target = new MenuFlyoutItem { Text = playlist };
            target.Click += (_, _) => AddToDockPlaylist(playlist, false, selected);
            dockMenu.Items.Add(target);
        }
        var createDock = new MenuFlyoutItem { Text = "新建播放列表…" };
        createDock.Click += async (_, _) =>
        {
            string? name = await AskPlaylistNameAsync();
            if (name is not null) AddToDockPlaylist(name, true, selected);
        };
        if (dockMenu.Items.Count > 0) dockMenu.Items.Add(new MenuFlyoutSeparator());
        dockMenu.Items.Add(createDock);
        menu.Items.Add(dockMenu);
        menu.ShowAt(anchor);
    }

    private async Task<string?> AskPlaylistNameAsync()
    {
        var dialog = new InputDialog { TitleText = "新建播放列表", RequireNonEmpty = true };
        return await dialog.ShowCenteredAsync() ? dialog.Input?.Trim() : null;
    }

    private void AddToDockPlaylist(string name, bool create, WallpaperInfo[] selected)
    {
        try
        {
            var result = ViewModel.AddWallpapersToPlaylist(name, selected, create);
            ShowPlaylistResult(name, result.Added, result.AlreadyPresent, 0);
        }
        catch (Exception error) when (IsBatchError(error))
        {
            ShowToastNotification("播放列表保存失败", error.Message);
        }
    }

    private async Task AddToEnginePlaylistAsync(WallpaperEnginePlaylists store, string name, bool create, WallpaperInfo[] selected)
    {
        if (_batchOperationRunning) return;
        _batchOperationRunning = true;
        try
        {
            var result = await (store.IsRunning()
                ? ShowBatchProgressAsync("加入 Wallpaper Engine 播放列表",
                    $"请从系统托盘退出 Wallpaper Engine。退出后会将可用壁纸加入「{name}」。",
                    (_, cancellation) => Task.Run(async () =>
                    {
                        while (store.IsRunning()) await Task.Delay(350, cancellation);
                        cancellation.ThrowIfCancellationRequested();
                        return store.Add(name, create, selected);
                    }, cancellation))
                : Task.Run(() => store.Add(name, create, selected)));
            ShowPlaylistResult(name, result.Added, result.AlreadyPresent, result.Unavailable);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (IsBatchError(error))
        {
            ShowToastNotification("Wallpaper Engine 列表保存失败", error.Message);
        }
        finally { _batchOperationRunning = false; }
    }

    private void ShowPlaylistResult(string name, int added, int duplicates, int unavailable)
    {
        var message = new List<string> { $"已向「{name}」加入 {added:N0} 张。" };
        if (duplicates > 0) message.Add($"{duplicates:N0} 张已经在列表中。");
        if (unavailable > 0) message.Add($"{unavailable:N0} 张找不到可播放的壁纸文件。");
        ShowToastNotification("播放列表", string.Concat(message));
    }

    private async void BatchUnsubscribeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_batchOperationRunning || XamlRoot is null) return;
        var selected = SelectedGalleryWallpapers().Select(wallpaper => (Wallpaper: wallpaper, Id: WorkshopSubscriptions.IdOf(wallpaper)))
            .Where(item => item.Id != 0).DistinctBy(item => item.Id).ToArray();
        if (selected.Length == 0)
        {
            ShowToastNotification("取消订阅", "所选壁纸没有可取消的 Steam 工坊订阅。");
            return;
        }

        _batchOperationRunning = true;
        try
        {
            string preview = string.Join("\n", selected.Take(4).Select(item => item.Wallpaper.ToString()));
            if (selected.Length > 4) preview += $"\n另有 {selected.Length - 4:N0} 张";
            string details = $"将从当前 Steam 账号取消下列 {selected.Length:N0} 项订阅。对应下载由 Steam 清理。\n\n{preview}";
            var confirm = new ContentDialog
            {
                Title = "取消 Steam 工坊订阅", Content = BatchDialogText(details), XamlRoot = XamlRoot,
                PrimaryButtonText = "取消订阅", CloseButtonText = "返回", DefaultButton = ContentDialogButton.Close
            };
            FitBatchDialog(confirm);
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

            var ids = selected.Select(item => item.Id).ToArray();
            string? engine = WallpaperEngineExecutable();
            var result = await ShowBatchProgressAsync("正在取消工坊订阅", $"已处理 0 / {ids.Length:N0} 项",
                (report, cancellation) => WorkshopSubscriptions.UnsubscribeAsync(engine, ids,
                    new Progress<int>(count => report.Report($"已处理 {count:N0} / {ids.Length:N0} 项")), cancellation));
            var success = SelectedGalleryWallpapers().Where(wallpaper => result.Succeeded.Contains(WorkshopSubscriptions.IdOf(wallpaper)))
                .Concat(selected.Where(item => result.Succeeded.Contains(item.Id)).Select(item => item.Wallpaper));
            ViewModel.RemoveWallpapers(success);

            var counts = new List<string> { $"Steam 已确认取消 {result.Succeeded.Count:N0} 项。" };
            if (result.AlreadyAbsent.Count > 0) counts.Add($"{result.AlreadyAbsent.Count:N0} 项原本未订阅。");
            if (result.Unconfirmed.Count > 0) counts.Add($"{result.Unconfirmed.Count:N0} 项未收到 Steam 的成功确认。");
            if (result.NotAttempted.Count > 0) counts.Add($"{result.NotAttempted.Count:N0} 项未提交。");
            ShowToastNotification("取消订阅结果", string.Concat(counts));
        }
        catch (Exception error) when (IsBatchError(error))
        {
            ShowToastNotification("取消订阅未完成", error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
                ? "无法加载 Wallpaper Engine 的 Steam 接口。请在 Steam 中验证 Wallpaper Engine 文件。"
                : error.Message);
        }
        finally { _batchOperationRunning = false; }
    }

    private async Task<T> ShowBatchProgressAsync<T>(string title, string message,
        Func<IProgress<string>, CancellationToken, Task<T>> operation)
    {
        using var cancellation = new CancellationTokenSource();
        var text = BatchDialogText(message);
        var dialog = new ContentDialog
        {
            Title = title, Content = text, XamlRoot = XamlRoot, CloseButtonText = "停止"
        };
        FitBatchDialog(dialog);
        bool finished = false;
        dialog.Closing += (_, args) =>
        {
            if (finished) return;
            args.Cancel = true;
            cancellation.Cancel();
            text.Text = "正在结束当前操作…";
        };
        var showing = dialog.ShowAsync();
        var progress = new Progress<string>(status =>
        {
            if (!cancellation.IsCancellationRequested && !finished) text.Text = status;
        });
        try { return await operation(progress, cancellation.Token); }
        finally
        {
            finished = true;
            dialog.Hide();
            await showing;
        }
    }

    private static TextBlock BatchDialogText(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, MaxLines = 11, TextTrimming = TextTrimming.CharacterEllipsis
    };

    private void FitBatchDialog(ContentDialog dialog)
    {
        if (XamlRoot.Size.Width >= 360) return;
        dialog.Resources["ContentDialogMinWidth"] = Math.Max(210, XamlRoot.Size.Width - 12);
        dialog.Resources["ContentDialogPadding"] = new Thickness(12);
    }

    private static bool IsBatchError(Exception error) => error is IOException or UnauthorizedAccessException
        or InvalidOperationException or InvalidDataException or JsonException or DllNotFoundException or EntryPointNotFoundException
        or BadImageFormatException or System.ComponentModel.Win32Exception;
}
