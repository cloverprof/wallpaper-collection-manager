using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed record WallpaperGalleryEntry(WallpaperInfo? Wallpaper, FacetOption? Folder = null,
    IReadOnlyList<FacetOption>? SingleCategories = null, string? DisplayTitle = null, string? SizeBadge = null,
    IReadOnlyList<WallpaperInfo>? Covers = null)
{
    public string Name => Folder?.Name ?? DisplayTitle ?? Wallpaper?.DisplayName ?? UiText.Get("未命名壁纸");
    public string AccessibleName => Folder is { } folder
        ? (string.IsNullOrEmpty(SizeBadge) ? UiText.Format($"{Name}，文件夹，{folder.CountLabel}") : UiText.Format($"{Name}，文件夹，{folder.CountLabel}，{SizeBadge}"))
        : (string.IsNullOrEmpty(SizeBadge) ? Name : $"{Name}，{SizeBadge}");
}
