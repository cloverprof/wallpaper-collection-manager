using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private async void GalleryNamingButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (ViewModel.IsLoading || ViewModel.LibraryCount == 0) return;
            var library = ViewModel.WallpapersForNaming([]);
            var scopes = new List<WallpaperNamingScope>
            {
                new(UiText.Get("整个壁纸库"), library, UiText.Get("包括当前筛选之外的壁纸。"))
            };
            if (_folderPath.Depth > 0)
                scopes.Add(FolderNamingScope(_folderPath.Filters, UiText.Format($"当前文件夹 · {_folderPath.Folders[^1].Name}")));
            var filtered = ViewModel.Wallpapers.Where(wallpaper => wallpaper.ProjectJsonPath is { Length: > 0 }).ToArray();
            if (filtered.Length < library.Count)
                scopes.Add(new(UiText.Get("当前筛选结果"), filtered));
            if (_isBatchMode && ResolveSelectedBatchWallpapers() is { Length: > 0 } selected)
                scopes.Add(new(UiText.Get("已选壁纸"), selected));

            await ShowNamingDialogAsync(UiText.Get("前缀与显示名设置"), scopes, startInBatchTab: false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"GalleryNamingButton_Click error: {ex.Message}");
        }
    }

    internal async Task OpenBatchNamingForSelectionAsync()
    {
        if (ViewModel.IsLoading || !_isBatchMode) return;
        var selected = ResolveSelectedBatchWallpapers();
        if (selected.Length == 0) return;
        await ShowNamingDialogAsync(UiText.Get("批量改显示名"), [new(UiText.Get("已选壁纸"), selected)], startInBatchTab: true);
    }

    private MenuFlyoutItem CreateFolderNamingAction(FacetKey[] path, string name)
    {
        var item = new MenuFlyoutItem { Text = UiText.Get("批量改显示名…"), Icon = new SymbolIcon(Symbol.Rename) };
        ToolTipService.SetToolTip(item, UiText.Get("按标签为此分类及其子文件夹中的壁纸生成显示名。"));
        item.Click += async (_, _) =>
        {
            try { await ShowNamingDialogAsync(UiText.Get("批量改此文件夹的显示名"), [FolderNamingScope(path, name)], startInBatchTab: true); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Folder naming action error: {ex.Message}");
            }
        };
        return item;
    }

    private WallpaperNamingScope FolderNamingScope(IReadOnlyList<FacetKey> path, string name) =>
        new(name, ViewModel.WallpapersForNaming(path), UiText.Get("包括子文件夹，按完整目录范围应用。"));

    private MenuFlyoutItem CreateWallpaperNamingAction(WallpaperInfo wallpaper)
    {
        var item = new MenuFlyoutItem { Text = UiText.Get("编辑显示名称…"), Icon = new SymbolIcon(Symbol.Rename) };
        ToolTipService.SetToolTip(item, UiText.Get("更改这张壁纸在 WallArchivist 中显示的名称。"));
        item.Click += async (_, _) =>
        {
            try { await EditWallpaperNameAsync(wallpaper); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Wallpaper naming action error: {ex.Message}");
            }
        };
        return item;
    }

    private async Task ShowNamingDialogAsync(string title, IReadOnlyList<WallpaperNamingScope> scopes, bool startInBatchTab = true)
    {
        if (XamlRoot is not { } root || ViewModel.IsLoading || IsContentDialogOpen) return;
        try
        {
            var dialog = new WallpaperNamingDialog(ViewModel, root, title, scopes, startInBatchTab);
            FitBatchDialog(dialog);
            if (await TryShowContentDialogAsync(dialog) == ContentDialogResult.Primary)
            {
                if (dialog.SavedPrefixSettings)
                {
                    UpdateUI();
                    ShowToastNotification(UiText.Get("前缀显示规则已保存"), UiText.Get("壁纸列表已按新规则刷新。"));
                }
                else if (dialog.SavedCount > 0)
                    ShowToastNotification(UiText.Get("显示名称已保存"), UiText.Format($"已更新 {dialog.SavedCount:N0} 张壁纸。"));
            }
        }
        catch (Exception error) when (IsBatchError(error))
        {
            ShowToastNotification(UiText.Get("无法打开命名窗口"), error.Message);
        }
    }

    private async Task EditWallpaperNameAsync(WallpaperInfo wallpaper)
    {
        if (XamlRoot is not { } root || ViewModel.IsLoading || IsContentDialogOpen) return;
        var original = new TextBlock
        {
            Text = wallpaper.OriginalDisplayName, TextWrapping = TextWrapping.Wrap, MaxLines = 3,
            TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 13
        };
        ToolTipService.SetToolTip(original, original.Text);
        var name = new TextBox { Header = UiText.Get("显示名称"), Text = wallpaper.DisplayName, MinWidth = 0 };
        var restore = new Button { Content = UiText.Get("恢复原名"), IsEnabled = wallpaper.CustomDisplayName is not null };
        var generate = new HyperlinkButton { Content = UiText.Get("按标签生成…"), Padding = new Thickness(0, 4, 0, 4) };
        ToolTipService.SetToolTip(restore, UiText.Get("把原名填回输入框。保存后生效。"));
        ToolTipService.SetToolTip(generate, UiText.Get("选择用哪些标签生成这张壁纸的显示名称。"));
        var errorMessage = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        AutomationProperties.SetLiveSetting(errorMessage, AutomationLiveSetting.Assertive);
        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(new StackPanel { Spacing = 3, Children = { new TextBlock { Text = UiText.Get("原名") }, original } });
        body.Children.Add(name);
        body.Children.Add(restore);
        body.Children.Add(generate);
        body.Children.Add(errorMessage);

        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = UiText.Get("编辑显示名称"), Content = body,
            PrimaryButtonText = UiText.Get("保存"), CloseButtonText = UiText.Get("取消"), DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false
        };
        FitBatchDialog(dialog);
        bool generateName = false;

        string? ProposedName() =>
            name.Text.Trim() == wallpaper.OriginalDisplayName.Trim() ? null : name.Text.Trim();

        void UpdateSaveButton()
        {
            errorMessage.Visibility = Visibility.Collapsed;
            dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(name.Text)
                && ProposedName() != wallpaper.CustomDisplayName;
        }

        name.TextChanged += (_, _) => UpdateSaveButton();
        restore.Click += (_, _) =>
        {
            name.Text = wallpaper.OriginalDisplayName;
            UpdateSaveButton();
        };
        generate.Click += (_, _) =>
        {
            generateName = true;
            dialog.Hide();
        };
        dialog.Opened += (_, _) =>
        {
            name.Focus(FocusState.Programmatic);
            name.SelectAll();
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            try { ViewModel.SaveWallpaperNames([WallpaperNameChange.For(wallpaper, ProposedName())]); }
            catch (Exception error) when (IsBatchError(error))
            {
                args.Cancel = true;
                errorMessage.Text = UiText.Format($"保存失败。{error.Message}");
                errorMessage.Visibility = Visibility.Visible;
            }
        };

        try
        {
            if (await TryShowContentDialogAsync(dialog) == ContentDialogResult.Primary)
                ShowToastNotification(UiText.Get("显示名称已保存"), wallpaper.DisplayName);
            if (generateName)
                await ShowNamingDialogAsync(UiText.Get("按标签命名"), [new(wallpaper.DisplayName, [wallpaper])]);
        }
        catch (Exception error) when (IsBatchError(error))
        {
            ShowToastNotification(UiText.Get("无法打开命名窗口"), error.Message);
        }
    }
}
