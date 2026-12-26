using System.IO;
using System.Runtime.InteropServices;
using WallArchivist.Classification;
using WallArchivist.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private async void SharePackExport_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await OpenSharePackExportAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"SharePackExport_Click failed: {ex.Message}");
        }
    }

    private async void SharePackImport_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await OpenSharePackImportPickerAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"SharePackImport_Click failed: {ex.Message}");
        }
    }

    private async void SharePackPasteImport_Click(object sender, RoutedEventArgs e)
    {
        if (_editingClassification || _batchOperationRunning || ViewModel.IsLoading || XamlRoot is null) return;
        try
        {
            var data = Clipboard.GetContent();
            if (!data.Contains(StandardDataFormats.Text))
            {
                ShowToastNotification(UiText.Get("导入壁纸分享包"), UiText.Get("剪贴板中没有文本内容。"));
                return;
            }
            string rawText = await data.GetTextAsync();
            if (!WallpaperSharePack.LooksLikeSharePack(rawText))
            {
                ShowToastNotification(UiText.Get("导入壁纸分享包"), UiText.Get("剪贴板中的文本不是有效的 WallArchivist 壁纸分享包。"));
                return;
            }
            await OpenSharePackImportFromTextAsync(rawText);
        }
        catch (Exception ex) when (IsClassificationError(ex) || ex is COMException or InvalidOperationException)
        {
            ShowToastNotification(UiText.Get("导入分享包失败"), ex.Message);
        }
    }

    internal async Task OpenSharePackExportAsync(
        IReadOnlyList<WallpaperInfo>? explicitWallpapers = null,
        string? explicitTitle = null,
        WallpaperSetImport? explicitSetTree = null)
    {
        if (_editingClassification || _batchOperationRunning || ViewModel.IsLoading || XamlRoot is not { } root) return;
        _editingClassification = true;
        try
        {
            var scopes = ViewModel.GetSharePackScopes(explicitWallpapers, explicitTitle, explicitSetTree);
            if (scopes.Count == 0)
            {
                ShowToastNotification(UiText.Get("导出壁纸分享包"), UiText.Get("当前壁纸库中没有可导出的工坊壁纸。"));
                return;
            }
            var dialog = new WallpaperShareExportDialog(ViewModel, scopes, root);
            if (await TryShowContentDialogAsync(dialog) is null) return;
            if (!string.IsNullOrEmpty(dialog.ResultToastTitle) && !string.IsNullOrEmpty(dialog.ResultToastMessage))
                ShowToastNotification(dialog.ResultToastTitle, dialog.ResultToastMessage);
        }
        finally
        {
            _editingClassification = false;
        }
    }

    internal async Task OpenSharePackImportPickerAsync(XamlRoot? hostXamlRoot = null, Window? hostWindow = null)
    {
        XamlRoot? targetRoot = hostXamlRoot ?? XamlRoot;
        if (_editingClassification || _batchOperationRunning || ViewModel.IsLoading || targetRoot is null) return;
        Window targetWindow = hostWindow ?? App.Current.MainWindow;
        WindowMaterialHelper.BringToFront(targetWindow);
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".json");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(targetWindow));
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            var info = new FileInfo(file.Path);
            if (info.Length > WallpaperSharePack.MaxSharePackBytes)
            {
                ShowToastNotification(UiText.Get("导入分享包失败"), UiText.Get("分享包文件不得大于 16 MB。"));
                return;
            }
            string rawText = await File.ReadAllTextAsync(file.Path);
            await OpenSharePackImportFromTextAsync(rawText, hostXamlRoot, hostWindow);
        }
        catch (Exception ex) when (IsClassificationError(ex) || ex is COMException or InvalidOperationException)
        {
            ShowToastNotification(UiText.Get("导入分享包失败"), ex.Message);
        }
    }

    internal async Task OpenSharePackImportFromTextAsync(string rawText, XamlRoot? hostXamlRoot = null, Window? hostWindow = null)
    {
        XamlRoot? targetRoot = hostXamlRoot ?? XamlRoot;
        if (_editingClassification || _batchOperationRunning || ViewModel.IsLoading || targetRoot is not { } root) return;
        if (hostWindow is not null)
            WindowMaterialHelper.BringToFront(hostWindow);
        _editingClassification = true;
        try
        {
            var pack = await Task.Run(() => WallpaperSharePack.Parse(rawText));
            var wallpaperService = App.Current.Services.GetService(typeof(IWallpaperService)) as IWallpaperService;
            var dialog = new WallpaperShareImportDialog(
                ViewModel,
                wallpaperService,
                pack,
                root,
                onLibraryUpdated: () => DispatcherQueue.TryEnqueue(() =>
                {
                    if (!CanTouchUi) return;
                    UpdateUI();
                }),
                onWallpaperSetsUpdated: () => DispatcherQueue.TryEnqueue(() =>
                {
                    if (!CanTouchUi) return;
                    _wallpaperSetsView?.ReloadFromDisk();
                    RefreshPinnedSavedViews(force: true);
                }));

            await dialog.ShowAsync();
            if (dialog.HasUnrefreshedDownloads && !ViewModel.IsLoading)
            {
                try { await ViewModel.CheckNewSubscriptionsAsync(); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Post-share refresh skipped: {ex.Message}"); }
                UpdateUI();
                _wallpaperSetsView?.ReloadFromDisk();
                RefreshPinnedSavedViews(force: true);
            }
            else if (dialog.LibraryRefreshed)
            {
                UpdateUI();
            }
        }
        catch (Exception ex) when (IsClassificationError(ex) || ex is COMException or InvalidOperationException)
        {
            ShowToastNotification(UiText.Get("导入分享包失败"), ex.Message);
        }
        finally
        {
            _editingClassification = false;
        }
    }

    private async Task ExportWallpaperSetFolderAsSharePackAsync(WallpaperSetFolder folder)
    {
        try
        {
            var store = ViewModel.GetWallpaperSetsStore();
            var subtree = store.ExportSubtree(folder.Id);
            var byIdentity = ViewModel.WallpaperSetLibrary
                .Select(w => (Key: ClassificationFolderCover.IdentityOf(w), Wallpaper: w))
                .Where(p => !string.IsNullOrEmpty(p.Key))
                .DistinctBy(p => p.Key!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(p => p.Key!, p => p.Wallpaper, StringComparer.OrdinalIgnoreCase);

            var members = store.WallpapersIn([folder.Id])
                .Select(item => byIdentity.GetValueOrDefault(item.Key))
                .OfType<WallpaperInfo>()
                .DistinctBy(w => w.ProjectJsonPath, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (members.Length == 0)
            {
                ShowToastNotification(UiText.Get("导出壁纸分享包"), UiText.Get("这个壁纸集文件夹中没有本地可用的工坊壁纸。"));
                return;
            }
            await OpenSharePackExportAsync(members, folder.Name, subtree);
        }
        catch (Exception ex) when (IsClassificationError(ex) || ex is InvalidOperationException)
        {
            ShowToastNotification(UiText.Get("导出壁纸分享包"), ex.Message);
        }
    }
}
