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

    private WallpaperInfo[] ResolveSelectedBatchWallpapers()
    {
        var selected = WallpaperList.SelectedItems.ToHashSet();
        var entries = WallpaperList.Items.OfType<WallpaperGalleryEntry>().Where(selected.Contains);
        return ResolveGalleryPlaylistSelection(entries).Wallpapers;
    }

    private void BatchAddTagsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_batchOperationRunning || XamlRoot is null || sender is not FrameworkElement anchor) return;
        var selected = ResolveSelectedBatchWallpapers();
        if (selected.Length == 0) return;

        var menu = UiFlyouts.CreateMenu();

        if (_showingPendingReviews && ViewModel.CanReviewClassification)
        {
            int pendingCount = selected.Count(w => ViewModel.ReviewRevisionOf(w) is not null);
            if (pendingCount > 0)
            {
                var confirmPending = new MenuFlyoutItem
                {
                    Text = UiText.Format($"确认所选待确认标签（{pendingCount:N0}）"),
                    Icon = new SymbolIcon(Symbol.Accept)
                };
                confirmPending.Click += (_, _) =>
                {
                    try
                    {
                        int confirmed = ViewModel.ConfirmPendingReviewsBatch(selected);
                        if (confirmed > 0)
                        {
                            UiSoundService.Shared.Play(UiSoundCue.Confirm);
                            UpdateUI();
                            ShowToastNotification(UiText.Get("已确认待确认标签"), UiText.Format($"已按当前结果确认 {confirmed:N0} 张壁纸。"));
                        }
                    }
                    catch (Exception error) when (IsClassificationError(error) || error is InvalidOperationException)
                    {
                        UiSoundService.Shared.Play(UiSoundCue.SoftBack);
                        ShowToastNotification(UiText.Get("确认批量通过"), error.Message);
                    }
                };
                menu.Items.Add(confirmPending);
                menu.Items.Add(new MenuFlyoutSeparator());
            }
        }

        var addTags = new MenuFlyoutItem
        {
            Text = UiText.Get("批量补标签"),
            Icon = new SymbolIcon(Symbol.Add),
            IsEnabled = ViewModel.CanEditWallpaperTags
        };
        ToolTipService.SetToolTip(addTags, UiText.Get("给选中的壁纸加上同一组标签。"));
        addTags.Click += async (_, _) =>
        {
            try { await RunBatchAddTagsAsync(selected); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ShowToastNotification(UiText.Get("批量补标签失败"), ex.Message);
            }
        };
        menu.Items.Add(addTags);

        var removeTags = new MenuFlyoutItem
        {
            Text = UiText.Get("批量移除标签…"),
            Icon = new SymbolIcon(Symbol.Remove),
            IsEnabled = ViewModel.CanEditWallpaperTags
        };
        ToolTipService.SetToolTip(removeTags, UiText.Get("从选中的壁纸中批量移除指定标签。"));
        removeTags.Click += async (_, _) =>
        {
            try { await RunBatchRemoveTagsAsync(selected); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ShowToastNotification(UiText.Get("批量移除标签失败"), ex.Message);
            }
        };
        menu.Items.Add(removeTags);

        int overrideCount = selected.Count(ViewModel.HasWallpaperTagOverrides);
        var clearOverrides = new MenuFlyoutItem
        {
            Text = UiText.Format($"清除手动标签覆盖（{overrideCount:N0}）"),
            Icon = new SymbolIcon(Symbol.Undo),
            IsEnabled = ViewModel.CanEditWallpaperTags && overrideCount > 0
        };
        ToolTipService.SetToolTip(clearOverrides, UiText.Get("把所选壁纸恢复为规则自动匹配的标签（Ctrl+Z 可撤销）。"));
        clearOverrides.Click += (_, _) => RunBatchClearOverrides(selected);
        menu.Items.Add(clearOverrides);

        menu.Items.Add(new MenuFlyoutSeparator());

        var markR18 = new MenuFlyoutItem { Text = UiText.Get("批量标记为 R18") };
        markR18.Click += (_, _) => RunBatchR18(selected, isR18: true);
        menu.Items.Add(markR18);

        var unmarkR18 = new MenuFlyoutItem { Text = UiText.Get("批量取消 R18 标记") };
        unmarkR18.Click += (_, _) => RunBatchR18(selected, isR18: false);
        menu.Items.Add(unmarkR18);

        menu.Items.Add(new MenuFlyoutSeparator());

        var setsMenu = new MenuFlyoutSubItem { Text = UiText.Get("加入壁纸集"), Icon = new FontIcon { Glyph = "\uE8B9" }, MaxHeight = 360 };
        PopulateWallpaperSetTargets(setsMenu.Items, selected);
        menu.Items.Add(setsMenu);

        menu.Items.Add(new MenuFlyoutSeparator());

        var clearCache = new MenuFlyoutItem
        {
            Text = UiText.Get("清理主题缓存…"),
            Icon = new SymbolIcon(Symbol.Delete)
        };
        ToolTipService.SetToolTip(clearCache, UiText.Get("清理所选壁纸的主题跟随缓存，默认保留手动取景与配色设置。"));
        clearCache.Click += async (_, _) =>
        {
            try { await ClearSelectedThemeCacheAsync(selected); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ShowToastNotification(UiText.Get("错误"), ex.Message);
            }
        };
        menu.Items.Add(clearCache);

        menu.ShowAt(anchor);
    }

    private async Task RunBatchAddTagsAsync(WallpaperInfo[] selected)
    {
        if (_batchOperationRunning || !ViewModel.CanEditWallpaperTags || XamlRoot is null) return;
        _batchOperationRunning = true;
        try
        {
            var editor = new ClassificationTagEditor(ViewModel, selected, XamlRoot);
            await editor.ShowAsync();
            if (editor.AddedToCount > 0)
            {
                UiSoundService.Shared.Play(UiSoundCue.Confirm);
                UpdateUI();
                ShowToastNotification(UiText.Get("已补标签"), UiText.Format($"已为 {editor.AddedToCount:N0} 张壁纸添加标签（Ctrl+Z 可撤销）。"));
            }
        }
        catch (Exception error) when (IsBatchError(error))
        {
            UiSoundService.Shared.Play(UiSoundCue.SoftBack);
            ShowToastNotification(UiText.Get("批量补标签失败"), error.Message);
        }
        finally { _batchOperationRunning = false; }
    }

    private async Task RunBatchRemoveTagsAsync(WallpaperInfo[] selected)
    {
        if (_batchOperationRunning || !ViewModel.CanEditWallpaperTags || XamlRoot is null) return;
        var present = ViewModel.EditableTagsInSelection(selected);
        if (present.Length == 0)
        {
            UiSoundService.Shared.Play(UiSoundCue.SoftBack);
            ShowToastNotification(UiText.Get("批量移除标签"), UiText.Get("所选壁纸目前没有可移除的标签。"));
            return;
        }

        _batchOperationRunning = true;
        try
        {
            var list = new ListView { SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = 300 };
            foreach (var (tag, count) in present)
            {
                list.Items.Add(new ListViewItem
                {
                    Content = $"{FacetName(tag.Key.Kind)} · {tag.Name} ({count:N0})",
                    Tag = tag.Key
                });
            }

            var dialog = new ContentDialog
            {
                Title = UiText.Get("批量移除标签"),
                XamlRoot = XamlRoot,
                Content = new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        new TextBlock { Text = UiText.Format($"勾选要从 {selected.Length:N0} 张壁纸中移除的标签（Ctrl+Z 可撤销）："), TextWrapping = TextWrapping.Wrap },
                        list
                    }
                },
                PrimaryButtonText = UiText.Get("移除所选标签"),
                CloseButtonText = UiText.Get("取消"),
                IsPrimaryButtonEnabled = false,
                DefaultButton = ContentDialogButton.Close
            };
            FitBatchDialog(dialog);
            list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedItems.Count > 0;
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            var keys = list.SelectedItems.OfType<ListViewItem>().Select(item => (FacetKey)item.Tag).ToArray();
            int updated = ViewModel.RemoveWallpaperTags(selected, keys);
            if (updated > 0)
            {
                UiSoundService.Shared.Play(UiSoundCue.Confirm);
                UpdateUI();
                ShowToastNotification(UiText.Get("已移除标签"), UiText.Format($"已更新 {updated:N0} 张壁纸（Ctrl+Z 可撤销）。"));
            }
        }
        catch (Exception error) when (IsBatchError(error))
        {
            UiSoundService.Shared.Play(UiSoundCue.SoftBack);
            ShowToastNotification(UiText.Get("批量移除标签失败"), error.Message);
        }
        finally { _batchOperationRunning = false; }
    }

    private void RunBatchClearOverrides(WallpaperInfo[] selected)
    {
        try
        {
            int cleared = ViewModel.ClearWallpaperTagOverrides(selected);
            if (cleared > 0)
            {
                UiSoundService.Shared.Play(UiSoundCue.Confirm);
                UpdateUI();
                ShowToastNotification(UiText.Get("已恢复自动标签"), UiText.Format($"已清除 {cleared:N0} 张壁纸的手动标签覆盖（Ctrl+Z 可撤销）。"));
            }
        }
        catch (Exception error) when (IsBatchError(error))
        {
            UiSoundService.Shared.Play(UiSoundCue.SoftBack);
            ShowToastNotification(UiText.Get("清除失败"), error.Message);
        }
    }

    private void RunBatchR18(WallpaperInfo[] selected, bool isR18)
    {
        try
        {
            int updated = ViewModel.SetWallpapersR18(selected, isR18);
            if (updated > 0)
            {
                UiSoundService.Shared.Play(UiSoundCue.Confirm);
                UpdateUI();
                ShowToastNotification(UiText.Get("分级已更新"),
                    isR18 ? UiText.Format($"已将 {updated:N0} 张壁纸标记为 R18（Ctrl+Z 可撤销）。")
                          : UiText.Format($"已取消 {updated:N0} 张壁纸的 R18 标记（Ctrl+Z 可撤销）。"));
            }
        }
        catch (Exception error) when (IsBatchError(error))
        {
            UiSoundService.Shared.Play(UiSoundCue.SoftBack);
            ShowToastNotification(UiText.Get("错误"), error.Message);
        }
    }

    private void PopulateWallpaperSetTargets(IList<MenuFlyoutItemBase> items, WallpaperInfo[] selected)
    {
        try
        {
            var store = new WallpaperSetStore(LocalDataPaths.ProfileDirectory);
            store.Load();
            var roots = store.Children(null).OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            foreach (var root in roots)
            {
                var rootItem = new MenuFlyoutItem { Text = root.Name };
                Guid targetId = root.Id;
                string targetName = root.Name;
                rootItem.Click += (_, _) => AddWallpapersToSetFolder(targetId, targetName, selected);
                items.Add(rootItem);
                foreach (var child in store.Children(root.Id).OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase))
                {
                    var childItem = new MenuFlyoutItem { Text = $"  └ {child.Name}" };
                    Guid childId = child.Id;
                    string childName = $"{root.Name} / {child.Name}";
                    childItem.Click += (_, _) => AddWallpapersToSetFolder(childId, childName, selected);
                    items.Add(childItem);
                }
            }
            if (items.Count > 0) items.Add(new MenuFlyoutSeparator());
            var createSet = new MenuFlyoutItem { Text = UiText.Get("新建壁纸集…") };
            createSet.Click += async (_, _) =>
            {
                if (_batchOperationRunning || XamlRoot is null) return;
                try
                {
                    var dlg = new InputDialog { TitleText = UiText.Get("新建壁纸集"), RequireNonEmpty = true };
                    if (!await dlg.ShowCenteredAsync()) return;
                    string name = dlg.Input?.Trim() ?? "";
                    if (name.Length == 0) return;
                    var freshStore = new WallpaperSetStore(LocalDataPaths.ProfileDirectory);
                    freshStore.Load();
                    Guid newId = freshStore.CreateFolder(null, name);
                    AddWallpapersToSetFolder(newId, name, selected, freshStore);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    ShowToastNotification(UiText.Get("加入壁纸集失败"), ex.Message);
                }
            };
            items.Add(createSet);
        }
        catch (Exception ex) when (IsBatchError(ex))
        {
            items.Add(new MenuFlyoutItem { Text = ex.Message, IsEnabled = false });
        }
    }

    private void AddWallpapersToSetFolder(Guid folderId, string folderName, WallpaperInfo[] selected, WallpaperSetStore? loadedStore = null)
    {
        try
        {
            var store = loadedStore;
            if (store is null)
            {
                store = new WallpaperSetStore(LocalDataPaths.ProfileDirectory);
                store.Load();
            }
            var setItems = selected
                .Select(w => (Key: ClassificationFolderCover.IdentityOf(w), Title: w.DisplayName))
                .Where(x => !string.IsNullOrWhiteSpace(x.Key))
                .Select(x => new WallpaperSetItem(x.Key!, x.Title))
                .ToArray();
            int added = store.AddWallpapers(folderId, setItems);
            _wallpaperSetsView?.ReloadFromDisk();
            ShowToastNotification(UiText.Get("壁纸集"),
                added > 0 ? UiText.Format($"已向壁纸集「{folderName}」加入 {added:N0} 张壁纸。")
                          : UiText.Format($"所选壁纸均已在「{folderName}」中。"));
        }
        catch (Exception ex) when (IsBatchError(ex))
        {
            ShowToastNotification(UiText.Get("加入壁纸集失败"), ex.Message);
        }
    }

    private void AddToPlaylistButton_Click(object sender, RoutedEventArgs e)
    {
        if (_batchOperationRunning || sender is not FrameworkElement anchor) return;
        var selected = WallpaperList.SelectedItems.ToHashSet();
        var entries = WallpaperList.Items.OfType<WallpaperGalleryEntry>().Where(selected.Contains);
        var menu = UiFlyouts.CreateMenu();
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
                target.Click += async (_, _) =>
                {
                    try { await AddToEnginePlaylistAsync(store, playlist.Name, false, selection); }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        ShowToastNotification(UiText.Get("Wallpaper Engine 列表保存失败"), ex.Message);
                    }
                };
                engineMenu.Items.Add(target);
            }
            var create = new MenuFlyoutItem { Text = UiText.Get("新建本机播放列表…") };
            create.Click += async (_, _) =>
            {
                try
                {
                    string? name = await AskPlaylistNameAsync();
                    if (name is not null) await AddToEnginePlaylistAsync(store, name, true, selection);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    ShowToastNotification(UiText.Get("Wallpaper Engine 列表保存失败"), ex.Message);
                }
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
            try
            {
                string? name = await AskPlaylistNameAsync();
                if (name is not null) AddToDockPlaylist(name, true, selection);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ShowToastNotification(UiText.Get("播放列表保存失败"), ex.Message);
            }
        };
        if (dockMenu.Items.Count > 0) dockMenu.Items.Add(new MenuFlyoutSeparator());
        dockMenu.Items.Add(createDock);
        items.Add(dockMenu);
    }

    private async Task<string?> AskPlaylistNameAsync()
    {
        if (XamlRoot is null) return null;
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
        bool engineRunning = store.IsRunning();
        if (engineRunning && XamlRoot is null) return;
        _batchOperationRunning = true;
        try
        {
            var result = await (engineRunning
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

    private async void BatchUnsubscribeButton_Click(object sender, RoutedEventArgs e)
    {
        try { await UnsubscribeWallpapersAsync(ResolveSelectedBatchWallpapers()); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowToastNotification(UiText.Get("取消订阅未完成"), WorkshopErrorMessage(ex));
        }
    }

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
        action.Click += async (_, _) =>
        {
            try { await UnsubscribeWallpapersAsync([wallpaper]); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ShowToastNotification(UiText.Get("取消订阅未完成"), WorkshopErrorMessage(ex));
            }
        };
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
        if (XamlRoot is null)
            return await operation(new Progress<string>(_ => { }), CancellationToken.None);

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
        Windows.Foundation.IAsyncOperation<ContentDialogResult>? showing = null;
        try
        {
            showing = dialog.ShowAsync();
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // Another ContentDialog is already open; run the operation without crashing.
            showing = null;
        }
        var progress = new Progress<string>(status =>
        {
            if (!cancellation.IsCancellationRequested && !finished) text.Text = status;
        });
        try { return await operation(progress, cancellation.Token); }
        finally
        {
            finished = true;
            if (showing is not null)
            {
                try { dialog.Hide(); }
                catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException) { }
                try { await showing; }
                catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or OperationCanceledException) { }
            }
        }
    }

    private static TextBlock BatchDialogText(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, MaxLines = 11, TextTrimming = TextTrimming.CharacterEllipsis
    };

    private void FitBatchDialog(ContentDialog dialog)
    {
        dialog.RequestedTheme = ThemeService.Active.Mode;
        if (XamlRoot is null || XamlRoot.Size.Width >= 360) return;
        dialog.Resources["ContentDialogMinWidth"] = Math.Max(210, XamlRoot.Size.Width - 12);
        dialog.Resources["ContentDialogPadding"] = new Thickness(12);
    }

    private static string WorkshopErrorMessage(Exception error) => error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
        ? UiText.Get("无法加载 Wallpaper Engine 的 Steam 接口。请在 Steam 中验证 Wallpaper Engine 文件。")
        : error.Message;

    private static bool IsBatchError(Exception error) => error is IOException or UnauthorizedAccessException or TimeoutException
        or InvalidOperationException or InvalidDataException or JsonException or DllNotFoundException or EntryPointNotFoundException
        or BadImageFormatException or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException;
}
