using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private async void SubscribeWorkshopButton_Click(object sender, RoutedEventArgs e)
    {
        if (_editingClassification || _batchOperationRunning || ViewModel.IsLoading || XamlRoot is not { } root) return;
        _editingClassification = true;
        bool openShareImport = false;
        try
        {
            WorkshopSubscribeDialog? dialog = null;
            try
            {
                var wallpaperService = App.Current.Services.GetService(typeof(IWallpaperService)) as IWallpaperService;
                dialog = new WorkshopSubscribeDialog(ViewModel, wallpaperService, root, () =>
                {
                    DispatcherQueue.TryEnqueue(() => UpdateUI());
                });
                await dialog.ShowAsync();
                openShareImport = dialog.RequestedSharePackImport;
                if (dialog.HasUnrefreshedDownloads && !ViewModel.IsLoading)
                {
                    try { await ViewModel.CheckNewSubscriptionsAsync(); }
                    catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Post-dialog refresh skipped: {ex.Message}"); }
                    UpdateUI();
                }
                else if (dialog.LibraryRefreshed)
                {
                    UpdateUI();
                }
            }
            finally
            {
                dialog?.CleanupOnClose();
                _editingClassification = false;
            }
            if (openShareImport)
                await OpenSharePackImportPickerAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Workshop subscribe dialog failed: {ex}");
        }
    }
}
