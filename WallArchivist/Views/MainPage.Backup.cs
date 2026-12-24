using System.IO;
using WallArchivist.Services;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private sealed record RollbackSnapshotItem(string Kind, string Label, string? FilePath);

    private async void LibraryBackupExport_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsLoading || _editingClassification || _batchOperationRunning) return;
        _editingClassification = true;
        try
        {
            var picker = new FileSavePicker { SuggestedFileName = $"WallArchivist-backup-{DateTime.Now:yyyyMMdd}" };
            picker.FileTypeChoices.Add(UiText.Get("WallArchivist 配置备份"), [".json"]);
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Current.MainWindow));
            var file = await picker.PickSaveFileAsync();
            if (file is null) return;
            string rulesJson = ViewModel.PersonalClassificationRulesJson;
            await Task.Run(() => new LibraryBackupStore(LocalDataPaths.ProfileDirectory).Export(file.Path, rulesJson));
            ShowToastNotification(UiText.Get("已导出配置备份"), file.Name);
        }
        catch (Exception error) when (IsBatchError(error)) { ShowToastNotification(UiText.Get("导出备份失败"), error.Message); }
        finally { _editingClassification = false; }
    }

    private async void LibraryBackupRestore_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsLoading || _editingClassification || _workshopLookup is not null
            || _batchOperationRunning || XamlRoot is null) return;
        _editingClassification = true;
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".json");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Current.MainWindow));
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;
            await RestoreBackupFileWithPreviewAsync(file.Path);
        }
        catch (Exception error) when (IsBatchError(error)) { ShowToastNotification(UiText.Get("还原备份失败"), error.Message); }
        finally { _editingClassification = false; }
    }

    private async Task RestoreBackupFileWithPreviewAsync(string filePath)
    {
        if (XamlRoot is null) return;
        var backup = await Task.Run(() => LibraryBackupStore.Read(filePath));
        string details = UiText.Format($"将应用 {backup.CreatedAt.LocalDateTime:yyyy-MM-dd HH:mm} 的配置备份。应用会先备份当前设置。")
            + "\n\n" + LibraryBackupStore.Summarize(backup);
        var dialog = new ContentDialog
        {
            Title = UiText.Get("还原壁纸库配置"), XamlRoot = XamlRoot,
            Content = BatchDialogText(details),
            PrimaryButtonText = UiText.Get("还原配置"), CloseButtonText = UiText.Get("取消"), DefaultButton = ContentDialogButton.Close
        };
        FitBatchDialog(dialog);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        string rollback = await ViewModel.RestoreLibraryBackupAsync(backup);
        _folderPath.RestoreGroupings(ViewModel.ClassificationFolderGroupings);
        GoToClassificationFolder(0);
        ApplyThemeResources();
        _bilibiliHarvestWindow?.ReloadPresetsFromDisk();
        ShowToastNotification(UiText.Get("配置已还原"), UiText.Format($"更新前的备份已保存到 Backups 文件夹。{Path.GetFileName(rollback)}"));
        await RefreshSortSubscriptionTimesAsync();
    }

    private async void RollbackSnapshots_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsLoading || _editingClassification || _workshopLookup is not null
            || _batchOperationRunning || XamlRoot is null) return;
        _editingClassification = true;
        try
        {
            string profile = LocalDataPaths.ProfileDirectory;
            var items = new List<RollbackSnapshotItem>();

            void AddIfExists(string kind, string fileName, string title)
            {
                string full = Path.Combine(profile, fileName);
                if (!File.Exists(full)) return;
                var ts = File.GetLastWriteTime(full);
                items.Add(new RollbackSnapshotItem(kind, $"{title} · {ts:yyyy-MM-dd HH:mm}", full));
            }

            AddIfExists("rules", "classification.rules.json.previous", UiText.Get("上一版个人分类规则"));
            AddIfExists("manual", "classification.manual.json.previous", UiText.Get("上一版手动标签"));
            AddIfExists("community", "classification.community.json.previous", UiText.Get("上一版社区分类库"));

            var backupStore = new LibraryBackupStore(profile);
            foreach (string path in backupStore.ListAutoBackups())
            {
                var ts = File.GetLastWriteTime(path);
                items.Add(new RollbackSnapshotItem("auto-backup",
                    UiText.Format($"还原前自动备份 · {ts:yyyy-MM-dd HH:mm} ({Path.GetFileName(path)})"), path));
            }

            if (items.Count == 0)
            {
                ShowToastNotification(UiText.Get("回滚快照"), UiText.Get("目前没有可用的历史快照。每次修改规则、导入社区包或还原备份时会自动生成快照。"));
                return;
            }

            var list = new ListView
            {
                SelectionMode = ListViewSelectionMode.Single,
                MaxHeight = 280
            };
            foreach (var item in items)
                list.Items.Add(new ListViewItem { Content = item.Label, Tag = item });

            var dialog = new ContentDialog
            {
                Title = UiText.Get("回滚历史快照"),
                XamlRoot = XamlRoot,
                Content = new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        new TextBlock { Text = UiText.Get("选择要回滚的本地快照（回滚前会自动保留当前版本）："), TextWrapping = TextWrapping.Wrap },
                        list
                    }
                },
                PrimaryButtonText = UiText.Get("确认回滚"),
                CloseButtonText = UiText.Get("取消"),
                IsPrimaryButtonEnabled = false,
                DefaultButton = ContentDialogButton.Close
            };
            FitBatchDialog(dialog);
            list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedItem is ListViewItem;
            if (await dialog.ShowAsync() != ContentDialogResult.Primary
                || list.SelectedItem is not ListViewItem { Tag: RollbackSnapshotItem chosen })
                return;

            switch (chosen.Kind)
            {
                case "rules":
                    await ViewModel.RollbackPreviousPersonalRulesAsync();
                    GoToClassificationFolder(0);
                    ShowToastNotification(UiText.Get("回滚快照"), UiText.Get("已回滚到上一版个人分类规则。"));
                    break;
                case "manual":
                    await ViewModel.RollbackPreviousManualOverridesAsync();
                    UpdateUI();
                    ShowToastNotification(UiText.Get("回滚快照"), UiText.Get("已回滚到上一版手动标签。"));
                    break;
                case "community":
                    await ViewModel.RollbackPreviousCommunityPackAsync();
                    UpdateUI();
                    ShowToastNotification(UiText.Get("回滚快照"), UiText.Get("已回滚到上一版社区分类库。"));
                    break;
                case "auto-backup" when chosen.FilePath is { Length: > 0 }:
                    await RestoreBackupFileWithPreviewAsync(chosen.FilePath);
                    break;
            }
        }
        catch (Exception error) when (IsBatchError(error))
        {
            ShowToastNotification(UiText.Get("回滚失败"), error.Message);
        }
        finally { _editingClassification = false; }
    }
}
