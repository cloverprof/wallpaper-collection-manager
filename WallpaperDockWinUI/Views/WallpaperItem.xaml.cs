using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media.Imaging;
using WallpaperDockWinUI.Classification;
using WallpaperDockWinUI.Services;
using WallpaperDockWinUI.ViewModels;

namespace WallpaperDockWinUI.Views;

public sealed partial class WallpaperItem : UserControl
{
    public static readonly DependencyProperty EntryProperty = DependencyProperty.Register(
        nameof(Entry), typeof(WallpaperGalleryEntry), typeof(WallpaperItem),
        new PropertyMetadata(null, (item, _) => ((WallpaperItem)item).UpdateEntry()));

    private readonly IImageCacheService? _imageCache;

    public WallpaperGalleryEntry? Entry
    {
        get => (WallpaperGalleryEntry?)GetValue(EntryProperty);
        set => SetValue(EntryProperty, value);
    }

    public WallpaperItem()
    {
        InitializeComponent();
        _imageCache = App.Current.Services.GetService(typeof(IImageCacheService)) as IImageCacheService;
    }

    private void UpdateEntry()
    {
        var entry = Entry;
        bool isFolder = entry?.Folder is not null;
        TitleText.Text = entry?.Name ?? "";
        FolderCountText.Text = entry?.Folder?.CountLabel ?? "";
        FolderCountText.Visibility = FolderIcon.Visibility = isFolder ? Visibility.Visible : Visibility.Collapsed;
        PreviewPlaceholder.Symbol = isFolder ? Symbol.Folder : Symbol.Pictures;
        R18Badge.Visibility = entry?.Wallpaper?.EffectiveRating == WallpaperContentRating.Mature ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(this, entry?.AccessibleName ?? "");
        RefreshPreview();
    }

    internal void RefreshPreview()
    {
        var thumbnail = _imageCache?.GetThumbnail(Entry?.Wallpaper?.PreviewPath);
        PreviewPlaceholder.Visibility = thumbnail is null ? Visibility.Visible : Visibility.Collapsed;
        PreviewImage.Source = thumbnail;
    }

    private void PreviewImage_Failed(object sender, ExceptionRoutedEventArgs e) => PreviewPlaceholder.Visibility = Visibility.Visible;
    private async void PreviewImage_Opened(object sender, RoutedEventArgs e)
    {
        PreviewPlaceholder.Visibility = Visibility.Collapsed;
        if (_imageCache is null || PreviewImage.Source is not BitmapImage firstFrame) return;
        var entry = Entry;
        var replacement = await _imageCache.GetGifFallbackAsync(firstFrame);
        if (replacement is not null && ReferenceEquals(Entry, entry) && ReferenceEquals(PreviewImage.Source, firstFrame))
            PreviewImage.Source = replacement;
    }

    internal MenuFlyout CreateWallpaperMenu(WallpaperInfo wallpaper, MenuFlyoutItemBase? classificationAction, MenuFlyoutItem? coverAction)
    {
        var services = App.Current.Services;
        var favorites = services.GetService(typeof(IFavoritesService)) as IFavoritesService;
        var viewModel = services.GetService(typeof(MainViewModel)) as MainViewModel;
        var wallpaperService = services.GetService(typeof(IWallpaperService)) as IWallpaperService;
        var menu = new MenuFlyout();
        if (wallpaper.ProjectJsonPath is not { Length: > 0 } projectPath) return menu;

        var monitors = viewModel?.Monitors;
        if (monitors is { Count: > 1 })
        {
            var screens = new MenuFlyoutSubItem { Text = "设置到屏幕" };
            foreach (var monitor in monitors)
            {
                var apply = new MenuFlyoutItem { Text = $"屏幕 {monitor.Index + 1} · {monitor.Name}" };
                apply.Click += (_, _) => wallpaperService?.SwitchWallpaper(projectPath, monitor.Index);
                screens.Items.Add(apply);
            }
            menu.Items.Add(screens);
        }
        else
        {
            var apply = new MenuFlyoutItem { Text = "设为壁纸" };
            apply.Click += (_, _) => wallpaperService?.SwitchWallpaper(projectPath);
            menu.Items.Add(apply);
        }

        if (coverAction is not null) menu.Items.Add(coverAction);
        menu.Items.Add(CreateClassificationMenu(wallpaper, viewModel?.ClassificationTags(wallpaper) ?? []));
        if (viewModel?.CanEditWallpaperTags == true)
        {
            var edit = new MenuFlyoutItem { Text = "编辑标签…" };
            edit.Click += async (_, _) =>
            {
                if (XamlRoot is { } root) await new ClassificationTagEditor(viewModel, wallpaper, root).ShowAsync();
            };
            menu.Items.Add(edit);
        }
        if (classificationAction is not null) menu.Items.Add(classificationAction);
        menu.Items.Add(new MenuFlyoutSeparator());

        var rename = new MenuFlyoutItem { Text = "重命名…" };
        rename.Click += async (_, _) => await ShowRenameDialogAsync(wallpaper, projectPath, favorites, viewModel);
        menu.Items.Add(rename);

        var groups = new MenuFlyoutSubItem { Text = "加入分组", MaxHeight = 380 };
        foreach (var group in favorites?.GetAllGroups() ?? [])
        {
            var member = new ToggleMenuFlyoutItem { Text = group, IsChecked = wallpaper.Groups?.Contains(group) == true };
            member.Click += (_, _) =>
            {
                if (member.IsChecked) viewModel?.AddWallpaperToGroup(wallpaper, group);
                else
                {
                    wallpaper.Groups?.Remove(group);
                    if (wallpaper.Groups?.Count == 0) wallpaper.Groups = null;
                    favorites?.RemoveGroupFromWallpaper(projectPath, group);
                }
                viewModel?.RefreshGroupsAndFilter();
            };
            groups.Items.Add(member);
        }
        if (groups.Items.Count > 0) groups.Items.Add(new MenuFlyoutSeparator());
        var addGroup = new MenuFlyoutItem { Text = "新增分组…" };
        addGroup.Click += async (_, _) => await ShowNewGroupDialogAsync(wallpaper, favorites, viewModel);
        groups.Items.Add(addGroup);
        menu.Items.Add(groups);

        var rating = new ToggleMenuFlyoutItem { Text = "手动标记为 R18", IsChecked = wallpaper.IsR18 };
        rating.Click += (_, _) =>
        {
            wallpaper.IsR18 = rating.IsChecked;
            favorites?.SetR18(projectPath, wallpaper.IsR18);
            if (ReferenceEquals(Entry?.Wallpaper, wallpaper)) UpdateEntry();
            viewModel?.RefreshFilters();
        };
        menu.Items.Add(rating);

        menu.Items.Add(new MenuFlyoutSeparator());
        var delete = new MenuFlyoutItem { Text = "删除本地文件…", Icon = new SymbolIcon(Symbol.Delete) };
        delete.Click += async (_, _) => await DeleteWallpaperAsync(projectPath, viewModel);
        menu.Items.Add(delete);
        return menu;
    }

    private MenuFlyoutSubItem CreateClassificationMenu(WallpaperInfo wallpaper, IReadOnlyList<ClassificationTag> tags)
    {
        var submenu = new MenuFlyoutSubItem { Text = "查看标签", MaxHeight = 380 };
        if (tags.Count == 0)
        {
            submenu.Items.Add(new MenuFlyoutItem { Text = "暂无标签", IsEnabled = false });
            return submenu;
        }

        if (tags.Count > 1)
        {
            var all = new MenuFlyoutItem { Text = "全部标签与依据…" };
            all.Click += async (_, _) => await ShowClassificationAsync(wallpaper, tags);
            submenu.Items.Add(all);
            submenu.Items.Add(new MenuFlyoutSeparator());
        }

        foreach (var tag in tags)
        {
            string label = $"{MainPage.FacetName(tag.Key.Kind)} · {tag.Name}";
            var text = new StringInfo(label);
            var item = new MenuFlyoutItem
            {
                Text = text.LengthInTextElements > 26 ? text.SubstringByTextElements(0, 26) + "…" : label
            };
            if (item.Text != label) AutomationProperties.SetName(item, label);
            item.Click += async (_, _) => await ShowClassificationAsync(wallpaper, [tag]);
            submenu.Items.Add(item);
        }
        return submenu;
    }

    private async Task ShowClassificationAsync(WallpaperInfo wallpaper, IReadOnlyList<ClassificationTag> tags)
    {
        if (XamlRoot is not { } root) return;
        var lines = tags.Select(tag => $"{MainPage.FacetName(tag.Key.Kind)} · {tag.Name}\n{tag.Evidence}");
        var list = new TextBlock { Text = string.Join("\n\n", lines), TextWrapping = TextWrapping.Wrap };
        var dialog = new ContentDialog
        {
            Title = wallpaper.Alias ?? wallpaper.Title ?? "壁纸标签",
            Content = new ScrollViewer { MaxHeight = 360, Content = list },
            XamlRoot = root,
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close
        };
        await dialog.ShowAsync();
    }

    private async Task ShowRenameDialogAsync(WallpaperInfo wallpaper, string projectPath,
        IFavoritesService? favorites, MainViewModel? viewModel)
    {
        var dialog = new InputDialog
        {
            TitleText = "重命名", Input = wallpaper.Alias ?? wallpaper.Title ?? "", RequireNonEmpty = true
        };
        if (!await ShowInputDialogAsync(dialog)) return;

        wallpaper.Alias = string.IsNullOrWhiteSpace(dialog.Input) ? null : dialog.Input.Trim();
        favorites?.SetAlias(projectPath, wallpaper.Alias);
        if (ReferenceEquals(Entry?.Wallpaper, wallpaper)) UpdateEntry();
        viewModel?.RefreshFilters();
    }

    private async Task ShowNewGroupDialogAsync(WallpaperInfo wallpaper, IFavoritesService? favorites, MainViewModel? viewModel)
    {
        if (favorites is null || viewModel is null) return;
        var existing = favorites.GetAllGroups().Select(NormalizeGroupName).ToHashSet(StringComparer.InvariantCultureIgnoreCase);
        var dialog = new InputDialog
        {
            TitleText = "新增分组", Input = "", RequireNonEmpty = true,
            Validator = text => NormalizeGroupName(text) is { Length: > 0 } name
                ? existing.Contains(name) ? "分组已存在" : null
                : "名称不能为空"
        };
        if (!await ShowInputDialogAsync(dialog)) return;

        var group = NormalizeGroupName(dialog.Input);
        viewModel.AddGroup(group);
        viewModel.AddWallpaperToGroup(wallpaper, group);
        viewModel.RefreshGroupsAndFilter();
    }

    private static async Task<bool> ShowInputDialogAsync(InputDialog dialog)
    {
        try { return await dialog.ShowCenteredAsync(); }
        catch (Exception error)
        {
            ShowToast("无法打开输入框", error.Message);
            return false;
        }
    }

    private static string NormalizeGroupName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        string name = Regex.Replace(value.Trim(), "\\s+", " ");
        try { return name.Normalize(NormalizationForm.FormKC); }
        catch (ArgumentException) { return name; }
    }

    private async Task DeleteWallpaperAsync(string projectPath, MainViewModel? viewModel)
    {
        if (XamlRoot is null) return;
        var dialog = new ContentDialog
        {
            Title = "删除本地壁纸文件", Content = "这会永久删除这张壁纸的整个本地文件夹。",
            PrimaryButtonText = "删除", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close, XamlRoot = XamlRoot
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            var directory = Path.GetDirectoryName(projectPath);
            if (directory is null || !Directory.Exists(directory))
            {
                ShowToast("删除失败", "找不到该壁纸的本地文件夹。");
                return;
            }
            Directory.Delete(directory, recursive: true);
            if (viewModel is not null) await viewModel.RefreshWallpapers();
            ShowToast("已删除", "已删除本地壁纸文件。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowToast("删除失败", error.Message);
        }
    }

    private static void ShowToast(string title, string message)
    {
        var toast = new ToastNotificationWindow(title, message);
        toast.Activate();
        toast.ShowWithoutActivation();
    }
}
