using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.UI;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private static readonly HashSet<string> DropImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif"
    };

    private WorkshopBrowserWindow? _workshopBrowserWindow;
    private readonly SecondaryMaximizeCoordinator _workshopMaximizeCoordinator = new();
    private (Grid Root, SolidColorBrush Scrim, SolidColorBrush Card)? _imageDropOverlay;

    private void InitializeMainImageDropAndPaste()
    {
        MainGrid.DragOver += MainGrid_ImageDragOver;
        MainGrid.DragLeave += MainGrid_ImageDragLeave;
        MainGrid.Drop += MainGrid_ImageDrop;
    }

    private void ReleaseMainImageDropAndPaste()
    {
        MainGrid.DragOver -= MainGrid_ImageDragOver;
        MainGrid.DragLeave -= MainGrid_ImageDragLeave;
        MainGrid.Drop -= MainGrid_ImageDrop;
        HideImageDropOverlay();
    }

    private void ShowImageDropOverlay()
    {
        if (_imageDropOverlay is null)
        {
            var scrim = new SolidColorBrush();
            var cardBackground = new SolidColorBrush();
            var card = new Border
            {
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(28, 20, 28, 20),
                BorderThickness = new Thickness(1.5),
                BorderBrush = ThemeService.Brush("PrimaryBrush"),
                Background = cardBackground,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new StackPanel
                {
                    Spacing = 8,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Children =
                    {
                        new FontIcon { Glyph = "\uEB9F", FontSize = 32, Foreground = ThemeService.Brush("PrimaryBrush"), HorizontalAlignment = HorizontalAlignment.Center },
                        new TextBlock
                        {
                            Text = UiText.Get("松开以从截图查找创意工坊壁纸"),
                            FontSize = 14,
                            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                            Foreground = ThemeService.Brush("TextPrimaryBrush")
                        }
                    }
                }
            };
            var overlay = new Grid
            {
                Background = scrim,
                IsHitTestVisible = false,
                Children = { card }
            };
            _imageDropOverlay = (overlay, scrim, cardBackground);
            ApplyImageDropTheme(ThemeService.Active);
            Canvas.SetZIndex(overlay, 940);
            MainGrid.Children.Add(overlay);
        }
    }

    private void ApplyImageDropTheme(ThemeService theme)
    {
        if (_imageDropOverlay is not { } overlay) return;
        var signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme, App.Current.MainWindow);
        var palette = WindowMaterialHelper.ComputeSurfacePalette(signature);
        byte scrimAlpha = palette.IsTranslucent && !palette.IsLight && !theme.IsHighContrast
            ? (byte)Math.Round(palette.Panel.A * 0.65)
            : (palette.IsLight ? (byte)0x66 : (byte)0x88);
        overlay.Root.RequestedTheme = theme.Mode;
        WindowMaterialHelper.SetBrushColor(overlay.Card, palette.Card);
        WindowMaterialHelper.SetBrushColor(overlay.Scrim, palette.IsLight
            ? Color.FromArgb(scrimAlpha, 0xEE, 0xF2, 0xF8)
            : Color.FromArgb(scrimAlpha, palette.Panel.R, palette.Panel.G, palette.Panel.B));
    }

    private void HideImageDropOverlay()
    {
        if (_imageDropOverlay is not { } overlay) return;
        MainGrid.Children.Remove(overlay.Root);
        _imageDropOverlay = null;
    }

    private void MainGrid_ImageDragOver(object sender, DragEventArgs e)
    {
        if (_isDraggingGallery || !CanTouchUi || !NoModalPopup() || ViewModel.IsLoading || IsQuickLookOpen)
            return;
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            return;

        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = UiText.Get("松开以从截图查找创意工坊壁纸");
        e.DragUIOverride.IsCaptionVisible = true;
        e.DragUIOverride.IsGlyphVisible = true;
        ShowImageDropOverlay();
    }

    private void MainGrid_ImageDragLeave(object sender, DragEventArgs e) => HideImageDropOverlay();

    private async void MainGrid_ImageDrop(object sender, DragEventArgs e)
    {
        HideImageDropOverlay();
        if (_isDraggingGallery || !CanTouchUi || !NoModalPopup() || ViewModel.IsLoading || IsQuickLookOpen)
            return;
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            return;

        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            if (!CanTouchUi) return;
            var imageFiles = items.OfType<StorageFile>()
                .Where(f => DropImageExtensions.Contains(Path.GetExtension(f.Name)))
                .Take(ScreenshotOcrService.MaxBatchImageFiles + 1)
                .ToArray();
            if (imageFiles.Length == 0)
            {
                ShowToastNotification(UiText.Get("从截图找壁纸"), UiText.Get("仅支持拖入图片文件以截图找壁纸"));
                return;
            }
            await OpenLegacyWorkshopSubscribeDialogAsync(startInScreenshotMode: true, initialImageFiles: imageFiles);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (CanTouchUi)
                ShowToastNotification(UiText.Get("读取图片失败"), ex.Message);
        }
    }

    private void TryHandleMainClipboardImagePaste(KeyRoutedEventArgs e)
    {
        if (!NoModalPopup() || ViewModel.IsLoading || _mainTourController?.IsActive == true || IsQuickLookOpen)
            return;
        if (XamlRoot is { } root && FocusManager.GetFocusedElement(root) is DependencyObject focused
            && IsTextInputControl(focused))
        {
            return;
        }

        try
        {
            var data = Clipboard.GetContent();
            if (data.Contains(StandardDataFormats.Bitmap))
            {
                e.Handled = true;
                _ = OpenLegacyWorkshopSubscribeDialogAsync(startInScreenshotMode: true, autoPasteClipboard: true);
                return;
            }
            if (data.Contains(StandardDataFormats.StorageItems))
            {
                _ = TryPasteClipboardImageFilesAsync(data);
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"MainGrid clipboard probe skipped: {ex.Message}");
        }
    }

    private async Task TryPasteClipboardImageFilesAsync(DataPackageView data)
    {
        try
        {
            var items = await data.GetStorageItemsAsync();
            if (!CanTouchUi || !NoModalPopup() || ViewModel.IsLoading) return;
            var imageFiles = items.OfType<StorageFile>()
                .Where(f => DropImageExtensions.Contains(Path.GetExtension(f.Name)))
                .Take(ScreenshotOcrService.MaxBatchImageFiles + 1)
                .ToArray();
            if (imageFiles.Length == 0) return;
            await OpenLegacyWorkshopSubscribeDialogAsync(startInScreenshotMode: true, initialImageFiles: imageFiles);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"MainGrid clipboard image files skipped: {ex.Message}");
        }
    }

    internal void ShutdownWorkshopBrowserWindow()
    {
        _workshopMaximizeCoordinator.Reset();
        if (_workshopBrowserWindow is { } win)
        {
            _workshopBrowserWindow = null;
            try { win.ForceClose(); }
            catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
        }
    }

    private void OnWorkshopMaximizedStateChanged(bool isMaximized)
    {
        if (_workshopBrowserWindow is not { } win || App.Current.IsDockMode)
            return;
        try
        {
            if (App.Current.MainWindow.AppWindow.Presenter is OverlappedPresenter mainPresenter)
            {
                bool mainCanMinimize = mainPresenter.State != OverlappedPresenterState.Minimized;
                if (_workshopMaximizeCoordinator.OnSecondaryMaximizedChanged(isMaximized, !win.IsHidden, mainCanMinimize))
                    mainPresenter.Minimize();
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
    }

    private void RestoreMainWindowAfterWorkshop()
    {
        try
        {
            if (App.Current.MainWindow.AppWindow.Presenter is OverlappedPresenter mainPresenter)
            {
                bool mainIsMinimized = mainPresenter.State == OverlappedPresenterState.Minimized;
                bool otherMaximizedVisible = _bilibiliHarvestWindow is { IsHidden: false };
                if (_workshopMaximizeCoordinator.OnSecondaryHiddenOrClosed(mainIsMinimized, otherMaximizedVisible))
                {
                    mainPresenter.Restore();
                    WindowMaterialHelper.BringToFront(App.Current.MainWindow);
                }
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
    }

    private void SubscribeWorkshopButton_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsLoading) return;

        var syncedRating = ViewModel.GeneralSceneryOnly
            ? WallArchivist.Services.WallpaperRatingFilter.Everyone
            : WallArchivist.Services.WallpaperContentRatings.ToWorkshopFilter(ViewModel.AgeRatings);

        if (_workshopBrowserWindow is { } existing)
        {
            existing.ShowAndRefresh(syncedRating);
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
            GetLocalCreators = () => ViewModel.EnumerateWorkshopCreators(),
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
                catch (Exception ex) when (ex is not OutOfMemoryException)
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
        win.MaximizedStateChanged += OnWorkshopMaximizedStateChanged;
        win.HiddenForReuse += RestoreMainWindowAfterWorkshop;
        win.Closed += (_, _) =>
        {
            win.MaximizedStateChanged -= OnWorkshopMaximizedStateChanged;
            win.HiddenForReuse -= RestoreMainWindowAfterWorkshop;
            if (ReferenceEquals(_workshopBrowserWindow, win))
                _workshopBrowserWindow = null;
            RestoreMainWindowAfterWorkshop();
            if (!win.IsHidden)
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
        Window? hostWindow = null,
        bool autoPasteClipboard = false,
        IReadOnlyList<StorageFile>? initialImageFiles = null)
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
                }, startInScreenshotMode: startInScreenshotMode, ownerWindow: targetWindow,
                   autoPasteOnOpen: autoPasteClipboard, initialImageFiles: initialImageFiles);
                await dialog.ShowAsync();
                openShareImport = dialog.RequestedSharePackImport;
                if (dialog.HasUnrefreshedDownloads && !ViewModel.IsLoading)
                {
                    try { await ViewModel.CheckNewSubscriptionsAsync(); }
                    catch (Exception ex) when (ex is not OutOfMemoryException) { System.Diagnostics.Debug.WriteLine($"Post-dialog refresh skipped: {ex.Message}"); }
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
