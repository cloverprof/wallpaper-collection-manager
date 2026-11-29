using WallpaperDockWinUI.Classification;
using WallpaperDockWinUI.Services;

namespace WallpaperDockWinUI.Views;

public sealed record WallpaperGalleryEntry(WallpaperInfo? Wallpaper, FacetOption? Folder = null,
    IReadOnlyList<FacetOption>? SingleCategories = null)
{
    public string Name => Folder?.Name ?? Wallpaper?.DisplayName ?? UiText.Get("未命名壁纸");
    public string AccessibleName => Folder is { } folder ? UiText.Format($"{Name}，文件夹，{folder.CountLabel}") : Name;
}
