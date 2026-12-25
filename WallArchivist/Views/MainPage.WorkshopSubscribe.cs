using System.IO;
using System.Runtime.InteropServices;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private WorkshopBrowserWindow? _workshopBrowserWindow;

    internal void ShutdownWorkshopBrowserWindow()
    {
        if (_workshopBrowserWindow is { } win)
        {
            _workshopBrowserWindow = null;
            try { win.Close(); }
            catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
        }
    }

    private void SubscribeWorkshopButton_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsLoading) return;

        if (_workshopBrowserWindow is { } existing)
        {
            WindowMaterialHelper.BringToFront(existing);
            return;
        }

        var wallpaperService = App.Current.Services.GetService(typeof(IWallpaperService)) as IWallpaperService;
        var steamLibraryService = App.Current.Services.GetService(typeof(ISteamLibraryService)) as ISteamLibraryService;
        var gateway = new LiveWorkshopBrowserGateway(
            engineExecutableProvider: () => wallpaperService?.GetWallpaperEnginePath(),
            isLocallyInstalled: id => ViewModel.FindInstalledWallpaperByWorkshopId(id) is not null,
            getCachedAuthorName: ownerId => ViewModel.CachedWorkshopAuthorName(ownerId),
            decodeImageBytesAsync: (encodedBytes, ct) => ScreenshotOcrService.DecodeImageBytesAsync(encodedBytes, ct));

        var options = new WorkshopBrowserWindowOptions
        {
            Gateway = gateway,
            PresetsStore = new WorkshopFilterPresetsStore(),
            InitialRatingFilter = ViewModel.GeneralSceneryOnly
                ? WallArchivist.Services.WallpaperRatingFilter.Everyone
                : WallArchivist.Services.WallpaperContentRatings.ToWorkshopFilter(ViewModel.AgeRatings),
            IsLocallyInstalled = id => ViewModel.FindInstalledWallpaperByWorkshopId(id) is not null,
            ResolveLocalProjectPath = id => ViewModel.FindInstalledWallpaperByWorkshopId(id)?.ProjectJsonPath,
            GetCachedAuthorName = ownerId => ViewModel.CachedWorkshopAuthorName(ownerId),
            SwitchWallpaper = path =>
            {
                if (wallpaperService is null || string.IsNullOrEmpty(path) || !File.Exists(path))
                {
                    var diag = WorkshopDiagnostics.WeNotInstalled();
                    ShowToastNotification(diag.Title, diag.FormatCompactLine());
                    return false;
                }
                if (wallpaperService is WallpaperEngineService weSvc && !weSvc.IsWallpaperEngineRunning())
                {
                    var diag = WorkshopDiagnostics.WeNotRunning();
                    ShowToastNotification(diag.Title, diag.FormatCompactLine());
                }
                wallpaperService.SwitchWallpaper(path);
                return true;
            },
            LaunchSteam = () =>
            {
                string? steamPath = steamLibraryService?.GetSteamPath();
                if (!WorkshopDiagnostics.TryLaunchSteam(steamPath))
                {
                    var diag = WorkshopDiagnostics.SteamNotRunning();
                    ShowToastNotification(diag.Title, diag.FormatCompactLine());
                }
            },
            LaunchWallpaperEngine = () =>
            {
                if (wallpaperService is WallpaperEngineService weSvc)
                {
                    if (!weSvc.TryOpenWallpaperEngineMainWindow(out var diag) && diag is not null)
                        ShowToastNotification(diag.Title, diag.FormatCompactLine());
                }
                else if (wallpaperService is not null)
                {
                    wallpaperService.OpenWallpaperEngineMainWindow();
                }
                else
                {
                    var diag = WorkshopDiagnostics.WeNotInstalled();
                    ShowToastNotification(diag.Title, diag.FormatCompactLine());
                }
            },
            RetryWebOnlyAsync = (query, ct) => WorkshopSubscriptions.BrowseWorkshopWebOnlyAsync(query, ct),
            OpenWallpaperLocation = WallpaperItem.OpenWallpaperLocation,
            OnBeforeSubscribe = ids =>
            {
                if (DispatcherQueue.HasThreadAccess)
                    ViewModel.UnmarkRemovedWorkshopIds(ids);
                else
                    DispatcherQueue.TryEnqueue(() => ViewModel.UnmarkRemovedWorkshopIds(ids));
            },
            OnLibraryRefreshRequestedAsync = async ct =>
            {
                if (ViewModel.IsLoading) return;
                try
                {
                    await ViewModel.CheckNewSubscriptionsAsync();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Post-workshop-browser refresh skipped: {ex.Message}");
                }
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!IsLoaded) return;
                    UpdateUI();
                });
            },
            ShowToast = (title, body) => DispatcherQueue.TryEnqueue(() =>
            {
                if (!IsLoaded) return;
                ShowToastNotification(title, body);
            }),
            IsLowMemoryMode = () => ThemeService.Active.Current.LowMemory,
            GetDownloadDriveRoot = () => ResolveWorkshopDownloadDriveRoot(steamLibraryService, wallpaperService),
            OpenSharePackImportAsync = async (hostRoot, hostWin) =>
            {
                await OpenSharePackImportPickerAsync(hostRoot, hostWin);
                _workshopBrowserWindow?.RefreshExternalLibraryState();
            },
            OpenScreenshotModeFallbackAsync = async (hostRoot, hostWin) =>
            {
                await OpenLegacyWorkshopSubscribeDialogAsync(startInScreenshotMode: true, hostXamlRoot: hostRoot, hostWindow: hostWin);
                _workshopBrowserWindow?.RefreshExternalLibraryState();
            }
        };

        var win = new WorkshopBrowserWindow(options);
        MemoryTrimHelper.RegisterWindowOpened();
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_workshopBrowserWindow, win))
                _workshopBrowserWindow = null;
            MemoryTrimHelper.RegisterWindowClosed(compactLoh: true);
        };
        _workshopBrowserWindow = win;
        win.Activate();
    }

    private static string? ResolveWorkshopDownloadDriveRoot(
        ISteamLibraryService? steamLibraryService,
        IWallpaperService? wallpaperService)
    {
        try
        {
            var libraries = steamLibraryService?.GetAllSteamLibraryPaths() ?? [];
            foreach (string lib in libraries)
            {
                if (string.IsNullOrWhiteSpace(lib)) continue;
                string workshopDir = Path.Combine(lib, "steamapps", "workshop", "content", "431960");
                if (Directory.Exists(workshopDir))
                    return workshopDir;
            }
            if (libraries.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p)) is { } firstLib)
                return firstLib;
            string? exe = wallpaperService?.GetWallpaperEnginePath();
            return string.IsNullOrWhiteSpace(exe) ? null : Path.GetPathRoot(exe);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task OpenLegacyWorkshopSubscribeDialogAsync(
        bool startInScreenshotMode,
        XamlRoot? hostXamlRoot = null,
        Window? hostWindow = null)
    {
        XamlRoot? targetRoot = hostXamlRoot ?? XamlRoot;
        if (_editingClassification || _batchOperationRunning || ViewModel.IsLoading || targetRoot is not { } root) return;
        Window targetWindow = hostWindow ?? App.Current.MainWindow;
        WindowMaterialHelper.BringToFront(targetWindow);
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
                }, startInScreenshotMode: startInScreenshotMode, ownerWindow: targetWindow);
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
                await OpenSharePackImportPickerAsync(hostXamlRoot, hostWindow);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Workshop subscribe dialog failed: {ex}");
        }
    }
}
