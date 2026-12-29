using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using WallArchivist.ViewModels;

namespace WallArchivist.Views;

internal static class ArchiveRatingMenus
{
    internal static MainPage? FindMainPage(DependencyObject? start)
    {
        for (var current = start; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is MainPage page)
                return page;
        }
        return null;
    }
    internal static MenuFlyoutSubItem CreateSubmenu(
        WallpaperInfo[] targets,
        MainViewModel? viewModel,
        XamlRoot? root,
        Action? onChanged = null,
        Action<string, string, string?, Action?>? showToast = null,
        Func<MainPage?>? findHostPage = null)
    {
        bool isBatch = targets.Length > 1;
        bool hasTargets = targets.Length > 0 && viewModel is not null;

        var submenu = new MenuFlyoutSubItem
        {
            Text = UiText.Get("设置分级"),
            Icon = new FontIcon { Glyph = "\uE8F1" },
            IsEnabled = hasTargets
        };

        var tiers = RatingLabels.AssignTiers;
        string groupName = isBatch ? "ArchiveRatingBatch" : "ArchiveRatingSingle";
        for (int i = 0; i < tiers.Count; i++)
        {
            var tier = tiers[i];
            bool isChecked = targets.Length > 0 && targets.All(w => RatingLabels.MatchesTier(w.EffectiveArchiveRating, tier));
            var item = new RadioMenuFlyoutItem
            {
                Text = tier.Label,
                GroupName = groupName,
                IsChecked = isChecked,
                IsEnabled = hasTargets
            };
            item.Click += async (_, _) =>
            {
                if (viewModel is null) return;
                await ApplyManualRatingTierAsync(targets, tier, viewModel, root, onChanged, showToast, findHostPage);
            };
            submenu.Items.Add(item);
        }

        submenu.Items.Add(new MenuFlyoutSeparator());

        bool anyRefined = targets.Any(w => w.RefinedRating is not null || w.IsR18);
        string restoreText = !isBatch && targets.Length == 1
            ? UiText.Format($"恢复工坊原分级（{WallpaperContentRatings.WorkshopRawName(targets[0].RawWorkshopRating)}）")
            : UiText.Get("恢复工坊原分级");
        var restoreItem = new MenuFlyoutItem
        {
            Text = restoreText,
            Icon = new SymbolIcon(Symbol.Undo),
            IsEnabled = hasTargets && anyRefined
        };
        restoreItem.Click += async (_, _) =>
        {
            if (viewModel is null) return;
            await ApplyManualRatingAsync(targets, null, viewModel, root, onChanged, showToast, findHostPage);
        };
        submenu.Items.Add(restoreItem);
        return submenu;
    }

    internal static Task<int> ApplyManualRatingTierAsync(
        WallpaperInfo[] targets,
        RatingTier tier,
        MainViewModel viewModel,
        XamlRoot? root,
        Action? onChanged = null,
        Action<string, string, string?, Action?>? showToast = null,
        Func<MainPage?>? findHostPage = null) =>
        ApplyManualRatingCoreAsync(targets, tier, null, viewModel, root, onChanged, showToast, findHostPage);

    internal static Task<int> ApplyManualRatingAsync(
        WallpaperInfo[] targets,
        ArchiveRating? targetRating,
        MainViewModel viewModel,
        XamlRoot? root,
        Action? onChanged = null,
        Action<string, string, string?, Action?>? showToast = null,
        Func<MainPage?>? findHostPage = null) =>
        ApplyManualRatingCoreAsync(targets, null, targetRating, viewModel, root, onChanged, showToast, findHostPage);

    private static async Task<int> ApplyManualRatingCoreAsync(
        WallpaperInfo[] targets,
        RatingTier? targetTier,
        ArchiveRating? targetRating,
        MainViewModel viewModel,
        XamlRoot? root,
        Action? onChanged,
        Action<string, string, string?, Action?>? showToast,
        Func<MainPage?>? findHostPage)
    {
        if (targets.Length == 0) return 0;
        try
        {
            ArchiveRating? effectiveTarget = targetTier is { } t ? t.AssignAs : targetRating;
            string? targetLabel = targetTier is { } tl ? tl.Label : (targetRating is { } r ? RatingLabels.Name(r) : null);
            if (effectiveTarget is { } rating && rating < ArchiveRating.Adult && targetLabel is not null)
            {
                int matureCount = targets.Count(w => w.RawWorkshopRating == WallpaperContentRating.Mature);
                if (matureCount > 0 && root is not null)
                {
                    string body = matureCount == 1
                        ? UiText.Format($"将把 1 张创意工坊原标 Mature 的壁纸下调为「{targetLabel}」，确定继续吗？")
                        : UiText.Format($"本次操作涉及 {matureCount:N0} 张创意工坊原标 Mature 的壁纸，将下调为「{targetLabel}」，确定继续吗？");
                    var confirm = new ContentDialog
                    {
                        Title = UiText.Get("将覆盖创意工坊的 Mature 标记"),
                        Content = new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap },
                        XamlRoot = root,
                        RequestedTheme = ThemeService.Active.Mode,
                        PrimaryButtonText = UiText.Get("确定"),
                        CloseButtonText = UiText.Get("取消"),
                        DefaultButton = ContentDialogButton.Close
                    };
                    if (await confirm.ShowAsync() != ContentDialogResult.Primary)
                        return 0;
                }
            }

            int updated = targetTier is { } chosenTier
                ? viewModel.SetWallpapersArchiveRatingTier(targets, chosenTier, RatingSource.Manual, recordUndo: true)
                : viewModel.SetWallpapersArchiveRating(
                    targets,
                    targetRating,
                    targetRating is null ? null : RatingSource.Manual,
                    recordUndo: true);
            if (updated <= 0) return 0;

            UiSoundService.Shared.Play(UiSoundCue.Confirm);
            onChanged?.Invoke();

            long? undoToken = viewModel.UndoManager.PeekToken;
            string message = targetLabel is not null
                ? UiText.Format($"已将 {updated:N0} 张壁纸设为「{targetLabel}」。")
                : UiText.Format($"已恢复 {updated:N0} 张壁纸的工坊原分级。");

            var host = findHostPage?.Invoke();
            Action? undoAction = undoToken is { } token
                ? () =>
                {
                    if (!viewModel.UndoManager.MatchesTop(token)) return;
                    if (host is not null) host.InvokeUndoFromToast();
                    else
                    {
                        viewModel.UndoManager.TryUndo(out _);
                        onChanged?.Invoke();
                    }
                }
                : null;

            if (showToast is not null)
            {
                showToast(UiText.Get("分级已更新"), message, undoAction is null ? null : UiText.Get("撤销"), undoAction);
            }
            else if (host is not null)
            {
                if (undoAction is not null)
                    host.ShowToastNotification(UiText.Get("分级已更新"), message, UiText.Get("撤销"), undoAction);
                else
                    host.ShowToastNotification(UiText.Get("分级已更新"), message);
            }
            return updated;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UiSoundService.Shared.Play(UiSoundCue.SoftBack);
            if (showToast is not null)
                showToast(UiText.Get("错误"), ex.Message, null, null);
            else
                findHostPage?.Invoke()?.ShowToastNotification(UiText.Get("错误"), ex.Message);
            return 0;
        }
    }
}
