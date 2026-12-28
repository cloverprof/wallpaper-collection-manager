using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Controls;
using WallArchivist.Services;
using Windows.ApplicationModel.DataTransfer;

namespace WallArchivist.Views;

internal static class WallpaperClipboardHelper
{
    internal static bool TryCopyText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        try
        {
            var pkg = new DataPackage();
            pkg.SetText(text);
            Clipboard.SetContent(pkg);
            Clipboard.Flush();
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"Clipboard copy failed: {ex.Message}");
            return false;
        }
    }

    internal static bool TryCopyWallpaper(WallpaperInfo wallpaper, WallpaperCopyKind kind, out string? copiedText)
    {
        copiedText = WallpaperCopyFormatter.FormatCopyText(wallpaper, kind, UiText.IsEnglish);
        return TryCopyText(copiedText);
    }

    internal static bool TryCopyWallpaper(
        string? title,
        string? workshopId,
        WallpaperCopyKind kind,
        out string? copiedText,
        string? projectJsonPath = null)
    {
        copiedText = WallpaperCopyFormatter.FormatCopyText(title, workshopId, kind, UiText.IsEnglish, projectJsonPath);
        return TryCopyText(copiedText);
    }

    internal static void InsertCopyMenuItems(
        MenuFlyout menu,
        WallpaperInfo wallpaper,
        int insertIndex,
        Action<string, string>? onCopied)
    {
        string? workshopId = WallpaperCopyFormatter.ExtractNumericWorkshopId(wallpaper);
        int idx = Math.Clamp(insertIndex, 0, menu.Items.Count);

        var primaryCopy = new MenuFlyoutItem
        {
            Text = workshopId is not null
                ? UiText.Get("复制壁纸名 + 工坊号")
                : UiText.Get("复制壁纸名"),
            Icon = new FontIcon { Glyph = "\uE8C8" }
        };
        primaryCopy.Click += (_, _) =>
        {
            if (TryCopyWallpaper(wallpaper, WallpaperCopyKind.TitleAndWorkshopId, out string? text) && text is not null)
            {
                UiSoundService.Shared.Play(UiSoundCue.Tap);
                onCopied?.Invoke(UiText.Get("已复制"), text);
            }
        };
        menu.Items.Insert(idx++, primaryCopy);

        if (workshopId is not null)
        {
            var moreCopy = new MenuFlyoutSubItem
            {
                Text = UiText.Get("更多复制选项"),
                Icon = new FontIcon { Glyph = "\uE8C8" }
            };

            var copyTitleOnly = new MenuFlyoutItem { Text = UiText.Get("仅复制壁纸名") };
            copyTitleOnly.Click += (_, _) =>
            {
                if (TryCopyWallpaper(wallpaper, WallpaperCopyKind.TitleOnly, out string? text) && text is not null)
                {
                    UiSoundService.Shared.Play(UiSoundCue.Tap);
                    onCopied?.Invoke(UiText.Get("已复制壁纸名"), text);
                }
            };
            moreCopy.Items.Add(copyTitleOnly);

            var copyIdOnly = new MenuFlyoutItem { Text = UiText.Format($"仅复制工坊号 ({workshopId})") };
            copyIdOnly.Click += (_, _) =>
            {
                if (TryCopyWallpaper(wallpaper, WallpaperCopyKind.WorkshopIdOnly, out string? text) && text is not null)
                {
                    UiSoundService.Shared.Play(UiSoundCue.Tap);
                    onCopied?.Invoke(UiText.Get("已复制工坊号"), text);
                }
            };
            moreCopy.Items.Add(copyIdOnly);

            menu.Items.Insert(idx, moreCopy);
        }
    }
}
