using System.IO;
using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

internal sealed record PlaylistSelection(WallpaperInfo[] Wallpapers, int Unavailable = 0);

public sealed partial class MainPage
{
    private bool _batchOperationRunning;
    private Button? _addToPlaylistButton;

    private string? WallpaperEngineExecutable() =>
        (App.Current.Services.GetService(typeof(IWallpaperService)) as IWallpaperService)?.GetWallpaperEnginePath();

    private async void BatchAddTagsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_batchOperationRunning || !ViewModel.CanEditWallpaperTags || XamlRoot is null) return;
        var selected = SelectedGalleryWallpapers().ToArray();
        if (selected.Length == 0) return;

        _batchOperationRunning = true;
        try
        {
            var editor = new ClassificationTagEditor(ViewModel, selected, XamlRoot);
            await editor.ShowAsync();
            if (editor.AddedToCount > 0)
            {
                UpdateUI();
                ShowToastNotification(UiText.Get("已补标签"), UiText.Format($"已为 {editor.AddedToCount:N0} 张壁纸添加标签。"));
            }
        }
        finally { _batchOperationRunning = false; }
    }

    private void AddToPlaylistButton_Click(object sender, RoutedEventArgs e)
    {
        if (_batchOperationRunning || sender is not FrameworkElement anchor) return;
        var selected = WallpaperList.SelectedItems.ToHashSet();
        var entries = WallpaperList.Items.OfType<WallpaperGalleryEntry>().Where(selected.Contains);
        var menu = new MenuFlyout();
        PopulatePlaylistTargets(menu.Items, ResolveGalleryPlaylistSelection(entries));
        menu.ShowAt(anchor);
    }

    private PlaylistSelection ResolveGalleryPlaylistSelection(IEnumerable<WallpaperGalleryEntry> entries)
    {
        var selected = entries.ToArray();
        var folders = selected.Select(entry => entry.Folder?.Key).OfType<FacetKey>().ToHashSet();
        var wallpapers = selected.Where(entry => entry.Folder is null).Select(entry => entry.Wallpaper).OfType<WallpaperInfo>();
        if (folders.Count > 0 && _folderPath.Grouping is { } grouping)
            wallpapers = wallpapers.Concat(ViewModel.Wallpapers.Where(wallpaper =>
                ViewModel.IsInClassificationFolder(wallpaper, grouping, folders)));
        return new(wallpapers.DistinctBy(wallpaper => wallpaper.ProjectJsonPath, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private void PopulatePlaylistTargets(IList<MenuFlyoutItemBase> items, PlaylistSelection selection)
    {
        if (selection.Wallpapers.Length == 0)
        {
            items.Add(new MenuFlyoutItem { Text = UiText.Get("所选项目中没有可加入的壁纸"), IsEnabled = false });
            return;
        }
        var engineMenu = new MenuFlyoutSubItem { Text = "Wallpaper Engine", MaxHeight = 360 };
        try
        {
            var store = new WallpaperEnginePlaylists(WallpaperEngineExecutable());
            foreach (var playlist in store.ReadPlaylists())
            {
                var target = new MenuFlyoutItem
                {
                    Text = playlist.CloudManaged ? UiText.Format($"{playlist.Name}（Steam 云同步）") : playlist.Name,
                    IsEnabled = !playlist.CloudManaged
                };
                target.Click += async (_, _) => await AddToEnginePlaylistAsync(store, playlist.Name, false, selection);
                engineMenu.Items.Add(target);
            }
            var create = new MenuFlyoutItem { Text = UiText.Get("新建本机播放列表…") };
            create.Click += async (_, _) =>
            {
                string? name = await AskPlaylistNameAsync();
                if (name is not null) await AddToEnginePlaylistAsync(store, name, true, selection);
            };
            if (engineMenu.Items.Count > 0) engineMenu.Items.Add(new MenuFlyoutSeparator());
            engineMenu.Items.Add(create);
        }
        catch (Exception error) when (IsBatchError(error))
        {
            engineMenu.Items.Add(new MenuFlyoutItem { Text = UiText.Get("无法读取列表，请先打开 Wallpaper Engine"), IsEnabled = false });
        }
        items.Add(engineMenu);

        var dockMenu = new MenuFlyoutSubItem { Text = AppIdentity.Name, MaxHeight = 360 };
        foreach (string playlist in ViewModel.Playlists)
        {
            var target = new MenuFlyoutItem { Text = playlist };
            target.Click += (_, _) => AddToDockPlaylist(playlist, false, selection);
            dockMenu.Items.Add(target);
        }
        var createDock = new MenuFlyoutItem { Text = UiText.Get("新建播放列表…") };
        createDock.Click += async (_, _) =>
        {
            string? name = await AskPlaylistNameAsync();
            if (name is not null) AddToDockPlaylist(name, true, selection);
        };
        if (dockMenu.Items.Count > 0) dockMenu.Items.Add(new MenuFlyoutSeparator());
        dockMenu.Items.Add(createDock);
        items.Add(dockMenu);
    }

    private async Task<string?> AskPlaylistNameAsync()
    {
        var dialog = new InputDialog { TitleText = UiText.Get("新建播放列表"), RequireNonEmpty = true };
        return await dialog.ShowCenteredAsync() ? dialog.Input?.Trim() : null;
    }

    private void AddToDockPlaylist(string name, bool create, PlaylistSelection selection)
    {
        try
        {
            var result = ViewModel.AddWallpapersToPlaylist(name, selection.Wallpapers, create);
            ShowPlaylistResult(name, result.Added, result.AlreadyPresent, selection.Unavailable);
        }
        catch (Exception error) when (IsBatchError(error))
        {
            ShowToastNotification(UiText.Get("播放列表保存失败"), error.Message);
        }
    }

    private async Task AddToEnginePlaylistAsync(WallpaperEnginePlaylists store, string name, bool create, PlaylistSelection selection)
    {
        if (_batchOperationRunning) return;
        _batchOperationRunning = true;
        try
        {
            var result = await (store.IsRunning()
                ? ShowBatchProgressAsync(UiText.Get("加入 Wallpaper Engine 播放列表"),
                    UiText.Format($"请从系统托盘退出 Wallpaper Engine。退出后会将可用壁纸加入「{name}」。"),
                    (_, cancellation) => Task.Run(async () =>
                    {
                        await store.WaitForExitAsync(cancellation);
                        return store.Add(name, create, selection.Wallpapers);
                    }, cancellation))
                : Task.Run(() => store.Add(name, create, selection.Wallpapers)));
            ShowPlaylistResult(name, result.Added, result.AlreadyPresent, result.Unavailable + selection.Unavailable);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (IsBatchError(error))
        {
            ShowToastNotification(UiText.Get("Wallpaper Engine 列表保存失败"), error.Message);
        }
        finally { _batchOperationRunning = false; }
    }

    private void ShowPlaylistResult(string name, int added, int duplicates, int unavailable)
    {
        var message = new List<string> { UiText.Format($"已向「{name}」加入 {added:N0} 张。") };
        if (duplicates > 0) message.Add(UiText.Format($"{duplicates:N0} 张已经在列表中。"));
        if (unavailable > 0) message.Add(UiText.Format($"{unavailable:N0} 张找不到可播放的壁纸文件。"));
        ShowToastNotification(UiText.Get("播放列表"), string.Concat(message));
    }

    private async void BatchUnsubscribeButton_Click(object sender, RoutedEventArgs e) =>
        await UnsubscribeWallpapersAsync(SelectedGalleryWallpapers());

    private MenuFlyoutItem? CreateUnsubscribeAction(WallpaperInfo wallpaper)
    {
        if (WorkshopSubscriptions.IdOf(wallpaper) == 0) return null;

        var action = new MenuFlyoutItem
        {
            Text = UiText.Get("取消订阅"),
            Icon = new SymbolIcon(Symbol.Remove),
            IsEnabled = !_batchOperationRunning
        };
        ToolTipService.SetToolTip(action, UiText.Get("确认后从当前 Steam 账号取消这张壁纸的工坊订阅。"));
        action.Click += async (_, _) => await UnsubscribeWallpapersAsync([wallpaper]);
        return action;
    }

    private async Task UnsubscribeWallpapersAsync(IEnumerable<WallpaperInfo> wallpapers)
    {
        if (_batchOperationRunning || XamlRoot is null) return;
        var candidates = wallpapers.Select(wallpaper => (Wallpaper: wallpaper, Id: WorkshopSubscriptions.IdOf(wallpaper)))
            .Where(item => item.Id != 0).ToArray();
        var selected = candidates.DistinctBy(item => item.Id).ToArray();
        if (selected.Length == 0)
        {
            ShowToastNotification(UiText.Get("取消订阅"), UiText.Get("所选壁纸没有可取消的 Steam 工坊订阅。"));
            return;
        }

        _batchOperationRunning = true;
        try
        {
            string preview = string.Join("\n", selected.Take(4).Select(item => item.Wallpaper.ToString()));
            if (selected.Length > 4) preview += UiText.Format($"\n另有 {selected.Length - 4:N0} 张");
            string details = UiText.Format($"将从当前 Steam 账号取消下列 {selected.Length:N0} 项订阅。对应下载由 Steam 清理。\n\n{preview}");
            details += "\n\n" + UiText.Get("已保存的 AI 分类会保留。重新下载同一工坊 ID 时自动恢复。");
            var confirm = new ContentDialog
            {
                Title = UiText.Get("取消 Steam 工坊订阅"), Content = BatchDialogText(details), XamlRoot = XamlRoot,
                PrimaryButtonText = UiText.Get("取消订阅"), CloseButtonText = UiText.Get("返回"), DefaultButton = ContentDialogButton.Close
            };
            FitBatchDialog(confirm);
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

            var ids = selected.Select(item => item.Id).ToArray();
            string? engine = WallpaperEngineExecutable();
            var result = await ShowBatchProgressAsync(UiText.Get("正在取消工坊订阅"), UiText.Format($"已处理 0 / {ids.Length:N0} 项"),
                (report, cancellation) => WorkshopSubscriptions.UnsubscribeAsync(engine, ids,
                    new Progress<int>(count => report.Report(UiText.Format($"已处理 {count:N0} / {ids.Length:N0} 项"))), cancellation));
            var unsubscribed = candidates.Where(item => result.Succeeded.Contains(item.Id)).Select(item => item.Wallpaper);
            if (ViewModel.RemoveWallpapers(unsubscribed) > 0) UpdateUI();

            var counts = new List<string> { UiText.Format($"Steam 已确认取消 {result.Succeeded.Count:N0} 项。") };
            if (result.AlreadyAbsent.Count > 0) counts.Add(UiText.Format($"{result.AlreadyAbsent.Count:N0} 项原本未订阅。"));
            if (result.Unconfirmed.Count > 0) counts.Add(UiText.Format($"{result.Unconfirmed.Count:N0} 项未收到 Steam 的成功确认。"));
            if (result.NotAttempted.Count > 0) counts.Add(UiText.Format($"{result.NotAttempted.Count:N0} 项未提交。"));
            ShowToastNotification(UiText.Get("取消订阅结果"), string.Concat(counts));
        }
        catch (Exception error) when (IsBatchError(error))
        {
            ShowToastNotification(UiText.Get("取消订阅未完成"), WorkshopErrorMessage(error));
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
            Title = title, Content = text, XamlRoot = XamlRoot, CloseButtonText = UiText.Get("停止")
        };
        FitBatchDialog(dialog);
        bool finished = false;
        dialog.Closing += (_, args) =>
        {
            if (finished) return;
            args.Cancel = true;
            cancellation.Cancel();
            text.Text = UiText.Get("正在结束当前操作…");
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
        dialog.RequestedTheme = ThemeService.Active.Mode;
        if (XamlRoot.Size.Width >= 360) return;
        dialog.Resources["ContentDialogMinWidth"] = Math.Max(210, XamlRoot.Size.Width - 12);
        dialog.Resources["ContentDialogPadding"] = new Thickness(12);
    }

    private static string WorkshopErrorMessage(Exception error) => error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
        ? UiText.Get("无法加载 Wallpaper Engine 的 Steam 接口。请在 Steam 中验证 Wallpaper Engine 文件。")
        : error.Message;

    private static bool IsBatchError(Exception error) => error is IOException or UnauthorizedAccessException or TimeoutException
        or InvalidOperationException or InvalidDataException or JsonException or DllNotFoundException or EntryPointNotFoundException
        or BadImageFormatException or System.ComponentModel.Win32Exception;
}
