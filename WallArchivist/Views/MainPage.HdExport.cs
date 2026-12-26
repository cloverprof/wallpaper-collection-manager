using Microsoft.UI.Xaml.Controls;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private WallpaperHdExportWindow? _hdExportWindow;

    private MenuFlyoutItem CreateHdExportMenuItem(WallpaperInfo wallpaper)
    {
        var item = new MenuFlyoutItem
        {
            Text = UiText.Get("导出图像 / 解包素材…"),
            Icon = new FontIcon { Glyph = "\uE896" }
        };
        item.Click += (_, _) => OpenHdExportWindow(wallpaper);
        return item;
    }

    internal void OpenHdExportWindow(WallpaperInfo wallpaper)
    {
        if (wallpaper.ProjectJsonPath is not { Length: > 0 }) return;

        var wallpaperService = App.Current.Services.GetService(typeof(IWallpaperService)) as IWallpaperService;
        string? enginePath = wallpaperService?.GetWallpaperEnginePath();

        if (_hdExportWindow is { } existing && !existing.IsClosed)
        {
            existing.RebindWallpaper(wallpaper, enginePath);
            return;
        }

        ShutdownHdExportWindow();

        var window = new WallpaperHdExportWindow(wallpaper, enginePath);
        _hdExportWindow = window;
        MemoryTrimHelper.RegisterWindowOpened();
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_hdExportWindow, window))
                _hdExportWindow = null;
            if (!window.IsHidden)
                MemoryTrimHelper.RegisterWindowClosed(compactLoh: true);
        };
        window.Activate();
    }

    internal void ShutdownHdExportWindow()
    {
        if (_hdExportWindow is not { } win) return;
        _hdExportWindow = null;
        try { win.ForceClose(); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException) { }
    }
}
