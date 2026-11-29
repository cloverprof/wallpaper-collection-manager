using WallpaperDockWinUI.Services;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace WallpaperDockWinUI.Views;

public sealed partial class MainPage
{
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
            var store = new LibraryBackupStore(LocalDataPaths.ProfileDirectory);
            store.Export(file.Path, ViewModel.ClassificationRulesJson);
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
            var backup = await Task.Run(() => LibraryBackupStore.Read(file.Path));
            var dialog = new ContentDialog
            {
                Title = UiText.Get("还原壁纸库配置"), XamlRoot = XamlRoot,
                Content = BatchDialogText(UiText.Format($"将应用 {backup.CreatedAt.LocalDateTime:yyyy-MM-dd HH:mm} 的配置备份。应用会先备份当前设置。")),
                PrimaryButtonText = UiText.Get("还原配置"), CloseButtonText = UiText.Get("取消"), DefaultButton = ContentDialogButton.Close
            };
            FitBatchDialog(dialog);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            string rollback = await ViewModel.RestoreLibraryBackupAsync(backup);
            _folderPath.RestoreGroupings(ViewModel.ClassificationFolderGroupings);
            GoToClassificationFolder(0);
            ShowToastNotification(UiText.Get("配置已还原"), UiText.Format($"更新前的备份已保存到 Backups 文件夹。{System.IO.Path.GetFileName(rollback)}"));
            await RefreshSortSubscriptionTimesAsync();
        }
        catch (Exception error) when (IsBatchError(error)) { ShowToastNotification(UiText.Get("还原备份失败"), error.Message); }
        finally { _editingClassification = false; }
    }
}
