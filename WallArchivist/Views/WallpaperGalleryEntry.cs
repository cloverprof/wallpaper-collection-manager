using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed record WallpaperGalleryEntry(WallpaperInfo? Wallpaper, FacetOption? Folder = null,
    IReadOnlyList<FacetOption>? SingleCategories = null, string? DisplayTitle = null,
    string? DiskSizeLabel = null, string? SortBadge = null,
    IReadOnlyList<WallpaperInfo>? Covers = null)
{
    public string Name => Folder?.Name ?? DisplayTitle ?? Wallpaper?.DisplayName ?? UiText.Get("未命名壁纸");
    public string AccessibleName
    {
        get
        {
            string metrics = string.IsNullOrEmpty(DiskSizeLabel)
                ? (SortBadge ?? "")
                : (string.IsNullOrEmpty(SortBadge) ? DiskSizeLabel : $"{DiskSizeLabel}，{SortBadge}");
            return Folder is { } folder
                ? (string.IsNullOrEmpty(metrics)
                    ? UiText.Format($"{Name}，文件夹，{folder.CountLabel}")
                    : UiText.Format($"{Name}，文件夹，{folder.CountLabel}，{metrics}"))
                : (string.IsNullOrEmpty(metrics) ? Name : $"{Name}，{metrics}");
        }
    }
}
