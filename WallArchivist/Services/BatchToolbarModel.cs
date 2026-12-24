using WallArchivist.Classification;

namespace WallArchivist.Services;

/// <summary>
/// Primary batch toolbar actions ordered from highest priority (never overflowed first)
/// to lowest priority (first to collapse into the "More" menu on narrow windows).
/// </summary>
internal enum BatchToolbarAction
{
    SelectAll = 0,
    Tags = 1,
    AddToPlaylist = 2,
    AddToGroup = 3,
    Hide = 4,
    Unsubscribe = 5,
    Favorites = 6
}

internal sealed record BatchSelectionSummary(
    int SelectedFolderCount,
    int SelectedWallpaperCount,
    int ExpandedWallpaperCount,
    int DirectExpandedWallpaperCount,
    int PinnedFolderCount,
    int WorkshopCount,
    long TotalBytes)
{
    public bool HasSelection => SelectedFolderCount > 0 || SelectedWallpaperCount > 0;
    public int ExpandedFromFoldersOnlyCount => Math.Max(0, ExpandedWallpaperCount - DirectExpandedWallpaperCount);
    public bool CanResetAutoCover => PinnedFolderCount > 0;
    public bool IsAllLocal => ExpandedWallpaperCount > 0 && WorkshopCount == 0;
    public bool CanUnsubscribe => WorkshopCount > 0;

    public string FormatHeader(bool workshopFavoriteFilterActive)
    {
        string selection = (SelectedFolderCount, SelectedWallpaperCount) switch
        {
            (0, 0) => UiText.Get("选择壁纸或文件夹"),
            (0, > 0) => UiText.Format($"已选 {SelectedWallpaperCount:N0} 张壁纸"),
            (> 0, 0) => UiText.Format($"已选 {SelectedFolderCount:N0} 个文件夹（共 {ExpandedWallpaperCount:N0} 张）"),
            _ => UiText.Format($"已选 {SelectedFolderCount:N0} 个文件夹 · {SelectedWallpaperCount:N0} 张壁纸（共 {ExpandedWallpaperCount:N0} 张）")
        };

        if (HasSelection && TotalBytes > 0)
            selection += UiText.Format($" · 合计 {WallpaperDiskSize.FormatCompact(TotalBytes)}");

        return workshopFavoriteFilterActive
            ? UiText.Format($"我的收藏 · {selection}")
            : selection;
    }

    public string? FormatUnsubscribeBreakdown()
    {
        if (SelectedFolderCount <= 0) return null;
        int fromFolders = ExpandedFromFoldersOnlyCount;
        int direct = DirectExpandedWallpaperCount;
        return direct > 0
            ? UiText.Format($"将作用于 {SelectedFolderCount:N0} 个文件夹内的 {fromFolders:N0} 张壁纸，另有 {direct:N0} 张单独选中的壁纸")
            : UiText.Format($"将作用于 {SelectedFolderCount:N0} 个文件夹内的 {fromFolders:N0} 张壁纸");
    }

    public static string FormatGroupToast(int addedCount, int folderCount, string groupName)
    {
        if (addedCount <= 0)
            return UiText.Format($"所选壁纸均已在分组「{groupName}」中。");
        return folderCount > 0
            ? UiText.Format($"已加入「{groupName}」{addedCount:N0} 张（含 {folderCount:N0} 个文件夹）")
            : UiText.Format($"已将 {addedCount:N0} 张壁纸添加到分组「{groupName}」。");
    }

    public static string FormatHideToast(int hiddenCount, int folderCount) =>
        folderCount > 0
            ? UiText.Format($"已隐藏 {hiddenCount:N0} 张（含 {folderCount:N0} 个文件夹）")
            : UiText.Format($"已隐藏 {hiddenCount:N0} 张壁纸。");

    public static string FormatResetCoverMenuText(int pinnedFolderCount) =>
        UiText.Format($"恢复自动封面（{pinnedFolderCount:N0} 个文件夹）");

    public static string FormatResetCoverToast(int resetCount, bool rotationActive) =>
        rotationActive
            ? UiText.Format($"已恢复 {resetCount:N0} 个文件夹的自动封面，并重新加入自动轮换。")
            : UiText.Format($"已恢复 {resetCount:N0} 个文件夹的自动封面。");
}

internal static class BatchToolbarLayout
{
    public static readonly BatchToolbarAction[] PriorityOrder =
    [
        BatchToolbarAction.SelectAll,
        BatchToolbarAction.Tags,
        BatchToolbarAction.AddToPlaylist,
        BatchToolbarAction.AddToGroup,
        BatchToolbarAction.Hide,
        BatchToolbarAction.Unsubscribe,
        BatchToolbarAction.Favorites
    ];

    /// <summary>
    /// Computes how many leading primary buttons fit on a single row alongside the trailing "More" button.
    /// Lower-priority items collapse into the overflow menu first so the toolbar never wraps to two lines.
    /// </summary>
    public static int ComputeVisiblePrimaryCount(
        double availableWidth,
        IReadOnlyList<double> buttonWidths,
        double moreButtonWidth,
        double spacing = 6,
        double moreGap = 8)
    {
        int total = buttonWidths.Count;
        if (total == 0) return 0;

        double reservedForMore = Math.Max(0, moreButtonWidth);
        double budget = availableWidth - reservedForMore;
        double used = 0;
        int visible = 0;

        for (int i = 0; i < total; i++)
        {
            double width = Math.Max(0, buttonWidths[i]);
            double gap = visible == 0 ? 0 : spacing;
            double nextUsed = used + gap + width;
            // Always leave breathing room between the last visible primary button and the "More" button.
            if (nextUsed + moreGap > budget)
                break;

            used = nextUsed;
            visible++;
        }

        return visible;
    }

    public static BatchToolbarAction[] ComputeOverflowActions(int visiblePrimaryCount)
    {
        int start = Math.Clamp(visiblePrimaryCount, 0, PriorityOrder.Length);
        if (start >= PriorityOrder.Length) return [];
        return PriorityOrder[start..];
    }

    public static bool ShouldShowResetAutoCover(BatchSelectionSummary summary) => summary.CanResetAutoCover;

    public static bool IsUnsubscribeEnabled(BatchSelectionSummary summary) => summary.HasSelection && summary.CanUnsubscribe;

    public static string GetUnsubscribeTooltip(BatchSelectionSummary summary) =>
        summary.IsAllLocal
            ? UiText.Get("所选均为本地壁纸")
            : UiText.Get("先核对所选壁纸，再从当前 Steam 账号取消工坊订阅。");

    public static bool IsSharePackExportEnabled(BatchSelectionSummary summary) => summary.HasSelection && summary.CanUnsubscribe;

    public static string GetSharePackExportTooltip(BatchSelectionSummary summary) =>
        summary.IsAllLocal
            ? UiText.Get("所选均为本地壁纸")
            : UiText.Get("将选中的工坊壁纸导出为分享包。");
}
