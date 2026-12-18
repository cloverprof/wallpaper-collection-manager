using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Classification;
using WallArchivist.Services;
using WallArchivist.ViewModels;

namespace WallArchivist.Views;

public sealed partial class WallpaperItem : UserControl
{
    public static readonly DependencyProperty EntryProperty = DependencyProperty.Register(
        nameof(Entry), typeof(WallpaperGalleryEntry), typeof(WallpaperItem),
        new PropertyMetadata(null, (item, _) => ((WallpaperItem)item).UpdateEntry()));

    private readonly IImageCacheService? _imageCache;
    private bool _hovered;
    private int _coverIndex;
    private int _previewGeneration;
    private CancellationTokenSource? _previewCts;
    internal WallpaperInfo? Cover { get; private set; }

    public WallpaperGalleryEntry? Entry
    {
        get => (WallpaperGalleryEntry?)GetValue(EntryProperty);
        set => SetValue(EntryProperty, value);
    }

    public WallpaperItem()
    {
        InitializeComponent();
        _imageCache = App.Current.Services.GetService(typeof(IImageCacheService)) as IImageCacheService;

        Unloaded += (_, _) =>
        {
            CancelPendingPreview();
            ClearHover();
        };
    }

    internal void CancelPendingPreview()
    {
        _previewGeneration++;
        if (_previewCts is { } cts)
        {
            _previewCts = null;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private void CancelPreviewLoad() => CancelPendingPreview();

    internal void SetHovered(bool hovered)
    {
        _hovered = hovered;
        Tile.BorderBrush = ThemeService.Brush(hovered ? "PrimaryBrush" : "BorderBrush");
    }

    private void ClearHover()
    {
        SetHovered(false);
    }

    private void UpdateEntry()
    {
        ClearHover();
        var entry = Entry;
        Cover = entry?.Wallpaper;
        _coverIndex = -1;
        if (entry?.Covers is { } images)
            for (int i = 0; i < images.Count; i++)
                if (images[i] == Cover) { _coverIndex = i; break; }
        bool isFolder = entry?.Folder is not null;
        TitleText.Text = entry?.Name ?? "";
        FolderCountText.Text = entry?.Folder?.CountLabel ?? "";
        FolderCountText.Visibility = FolderIcon.Visibility = isFolder ? Visibility.Visible : Visibility.Collapsed;
        PreviewPlaceholder.Symbol = isFolder ? Symbol.Folder : Symbol.Pictures;
        R18Badge.Visibility = entry?.Wallpaper?.EffectiveRating == WallpaperContentRating.Mature ? Visibility.Visible : Visibility.Collapsed;
        bool hasSize = !string.IsNullOrEmpty(entry?.SizeBadge);
        SizeBadgeText.Text = entry?.SizeBadge ?? "";
        SizeBadge.Visibility = hasSize ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(this, entry?.AccessibleName ?? "");
        ApplyAppearance();
    }

    internal void ApplyAppearance()
    {
        var prefs = ThemeService.Active.Current;
        int radius = prefs.Theme.Radius;
        Tile.CornerRadius = new CornerRadius(radius);
        Art.CornerRadius = new CornerRadius(radius - 1, radius - 1, 0, 0);
        PreviewImage.Stretch = prefs.FillPreviews ? Microsoft.UI.Xaml.Media.Stretch.UniformToFill : Microsoft.UI.Xaml.Media.Stretch.Uniform;
        if (!prefs.CanRotate || !ThemeService.Active.Animations)
        {
            Cover = Entry?.Wallpaper;
            R18Badge.Visibility = Cover?.EffectiveRating == WallpaperContentRating.Mature ? Visibility.Visible : Visibility.Collapsed;
            _coverIndex = 0;
        }
        RefreshPreview();
    }

    internal async void AdvanceCover()
    {
        if (_hovered || Entry?.Covers is not { Count: > 1 } covers || _imageCache is null || _imageCache.IsPaused) return;
        try
        {
            var entry = Entry;
            for (int i = 0; i < covers.Count; i++)
            {
                _coverIndex = (_coverIndex + 1) % covers.Count;
                var next = covers[_coverIndex];
                if (next == Cover || string.IsNullOrWhiteSpace(next.PreviewPath)) continue;
                var source = _imageCache.GetThumbnail(next.PreviewPath);
                if (source is null)
                {
                    CancelPreviewLoad();
                    int generation = _previewGeneration;
                    using var cts = new CancellationTokenSource();
                    _previewCts = cts;
                    try
                    {
                        source = await _imageCache.GetThumbnailAsync(next.PreviewPath, cts.Token);
                    }
                    finally
                    {
                        if (ReferenceEquals(_previewCts, cts)) _previewCts = null;
                    }
                    if (generation != _previewGeneration || _hovered || !ReferenceEquals(Entry, entry)) return;
                }
                if (source is null) continue;
                Cover = next;
                R18Badge.Visibility = next.EffectiveRating == WallpaperContentRating.Mature ? Visibility.Visible : Visibility.Collapsed;
                PreviewPlaceholder.Visibility = Visibility.Collapsed;
                PreviewImage.Source = source;
                var fade = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(PreviewImage).Compositor.CreateScalarKeyFrameAnimation();
                fade.InsertKeyFrame(0, .7f);
                fade.InsertKeyFrame(1, 1f);
                fade.Duration = TimeSpan.FromMilliseconds(260);
                Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(PreviewImage).StartAnimation("Opacity", fade);
                return;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Cover rotation skipped: {error.Message}");
        }
    }

    internal void RefreshPreview()
    {
        CancelPreviewLoad();
        string? path = Cover?.PreviewPath;
        if (_imageCache is null || _imageCache.IsPaused || string.IsNullOrWhiteSpace(path))
        {
            PreviewImage.Source = null;
            PreviewPlaceholder.Visibility = Visibility.Visible;
            return;
        }
        var thumbnail = _imageCache.GetThumbnail(path);
        if (thumbnail is not null)
        {
            PreviewPlaceholder.Visibility = Visibility.Collapsed;
            PreviewImage.Source = thumbnail;
            return;
        }
        PreviewImage.Source = null;
        PreviewPlaceholder.Visibility = Visibility.Visible;
        if (Path.GetExtension(path).Equals(".gif", StringComparison.OrdinalIgnoreCase))
        {
            int generation = _previewGeneration;
            var cts = new CancellationTokenSource();
            _previewCts = cts;
            _ = LoadAsyncPreviewAsync(path, generation, cts);
        }
    }

    private async Task LoadAsyncPreviewAsync(string path, int generation, CancellationTokenSource cts)
    {
        try
        {
            if (_imageCache is null) return;
            var thumbnail = await _imageCache.GetThumbnailAsync(path, cts.Token);
            if (!IsLoaded || generation != _previewGeneration || cts.IsCancellationRequested || _imageCache.IsPaused) return;
            if (thumbnail is not null)
            {
                PreviewImage.Source = thumbnail;
                PreviewPlaceholder.Visibility = Visibility.Collapsed;
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_previewCts, cts)) _previewCts = null;
            try { cts.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    private void PreviewImage_Failed(object sender, ExceptionRoutedEventArgs e) => PreviewPlaceholder.Visibility = Visibility.Visible;
    private void PreviewImage_Opened(object sender, RoutedEventArgs e) => PreviewPlaceholder.Visibility = Visibility.Collapsed;

    internal MenuFlyout CreateWallpaperMenu(WallpaperInfo wallpaper, MenuFlyoutItemBase? classificationAction,
        MenuFlyoutItem? coverAction, MenuFlyoutItem? unsubscribeAction, MenuFlyoutItem namingAction,
        MenuFlyoutSubItem? playlistAction = null)
    {
        var services = App.Current.Services;
        var favorites = services.GetService(typeof(IFavoritesService)) as IFavoritesService;
        var viewModel = services.GetService(typeof(MainViewModel)) as MainViewModel;
        var wallpaperService = services.GetService(typeof(IWallpaperService)) as IWallpaperService;
        var menu = new MenuFlyout();
        if (wallpaper.ProjectJsonPath is not { Length: > 0 } projectPath) return menu;

        viewModel?.LoadMonitors();
        var monitors = viewModel?.Monitors;
        if (monitors is { Count: > 1 })
        {
            var screens = new MenuFlyoutSubItem { Text = UiText.Get("设置到屏幕") };
            var allMonitors = new MenuFlyoutItem { Text = UiText.Get("应用到所有显示器") };
            allMonitors.Click += (_, _) => wallpaperService?.SwitchWallpaper(projectPath, -1);
            screens.Items.Add(allMonitors);
            screens.Items.Add(new MenuFlyoutSeparator());
            foreach (var monitor in monitors)
            {
                string label = string.IsNullOrWhiteSpace(monitor.Name)
                    ? UiText.Format($"应用到显示器 {monitor.Index + 1}")
                    : UiText.Format($"屏幕 {monitor.Index + 1} · {monitor.Name}");
                var apply = new MenuFlyoutItem { Text = label };
                int monitorIndex = monitor.Index;
                apply.Click += (_, _) => wallpaperService?.SwitchWallpaper(projectPath, monitorIndex);
                screens.Items.Add(apply);
            }
            menu.Items.Add(screens);
        }
        else
        {
            var apply = new MenuFlyoutItem { Text = UiText.Get("设为壁纸") };
            apply.Click += (_, _) => wallpaperService?.SwitchWallpaper(projectPath);
            menu.Items.Add(apply);
        }
        var configure = new MenuFlyoutItem { Text = UiText.Get("配置此壁纸…"), IsEnabled = wallpaperService is not null };
        configure.Click += async (_, _) =>
        {
            if (App.Current.MainWindow.Content is Frame { Content: MainPage page })
            {
                await page.OpenWallpaperConfigAsync(wallpaper);
                return;
            }
            if (wallpaperService is null) return;
            try { await wallpaperService.OpenWallpaperConfigurationAsync(wallpaper); }
            catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception or UnauthorizedAccessException)
            {
                ShowToast(UiText.Get("无法打开壁纸配置"), error.Message);
            }
        };
        menu.Items.Add(configure);

        var files = new MenuFlyoutSubItem { Text = UiText.Get("文件与工坊"), Icon = new SymbolIcon(Symbol.Folder) };
        var openFolder = new MenuFlyoutItem { Text = UiText.Get("打开本地文件夹"), Icon = new SymbolIcon(Symbol.Folder) };
        ToolTipService.SetToolTip(openFolder, UiText.Get("在文件资源管理器中定位这张壁纸的文件。"));
        openFolder.Click += (_, _) => OpenWallpaperLocation(projectPath);
        files.Items.Add(openFolder);

        if (WorkshopSubscriptions.IdOf(wallpaper) is var workshopId && workshopId != 0)
        {
            var openWorkshop = new MenuFlyoutItem { Text = UiText.Get("打开工坊页面"), Icon = new SymbolIcon(Symbol.Globe) };
            ToolTipService.SetToolTip(openWorkshop, UiText.Get("在浏览器里打开这张壁纸的 Steam 工坊页。"));
            openWorkshop.Click += async (_, _) =>
            {
                try { await Windows.System.Launcher.LaunchUriAsync(new Uri($"https://steamcommunity.com/sharedfiles/filedetails/?id={workshopId}")); }
                catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception or UnauthorizedAccessException)
                {
                    ShowToast(UiText.Get("无法打开工坊页面"), error.Message);
                }
            };
            files.Items.Add(openWorkshop);
        }

        files.Items.Add(new MenuFlyoutSeparator());
        var delete = new MenuFlyoutItem { Text = UiText.Get("永久删除本地文件…"), Icon = new SymbolIcon(Symbol.Delete) };
        delete.Click += async (_, _) => await DeleteWallpaperAsync(projectPath, viewModel);
        files.Items.Add(delete);
        menu.Items.Add(files);
        if (coverAction is not null) menu.Items.Add(coverAction);
        menu.Items.Add(CreateClassificationMenu(wallpaper, viewModel?.ClassificationTags(wallpaper) ?? []));
        if (viewModel?.CanEditWallpaperTags == true)
        {
            var edit = new MenuFlyoutItem { Text = UiText.Get("编辑标签…") };
            ToolTipService.SetToolTip(edit, UiText.Get("给这张壁纸添加或移除标签。"));
            edit.Click += async (_, _) =>
            {
                if (XamlRoot is { } root) await new ClassificationTagEditor(viewModel, wallpaper, root).ShowAsync();
            };
            menu.Items.Add(edit);
        }
        if (classificationAction is not null) menu.Items.Add(classificationAction);
        menu.Items.Add(new MenuFlyoutSeparator());

        menu.Items.Add(namingAction);
        if (playlistAction is not null) menu.Items.Add(playlistAction);

        var groups = new MenuFlyoutSubItem { Text = UiText.Get("加入分组"), MaxHeight = 380 };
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
        var addGroup = new MenuFlyoutItem { Text = UiText.Get("新增分组…") };
        addGroup.Click += async (_, _) => await ShowNewGroupDialogAsync(wallpaper, favorites, viewModel);
        groups.Items.Add(addGroup);
        menu.Items.Add(groups);

        var rating = new ToggleMenuFlyoutItem { Text = UiText.Get("手动标记为 R18"), IsChecked = wallpaper.IsR18 };
        rating.Click += (_, _) =>
        {
            wallpaper.IsR18 = rating.IsChecked;
            favorites?.SetR18(projectPath, wallpaper.IsR18);
            viewModel?.UpdateHistoryRating(wallpaper);
            if (ReferenceEquals(Entry?.Wallpaper, wallpaper)) UpdateEntry();
            viewModel?.RefreshFilters();
        };
        menu.Items.Add(rating);

        if (unsubscribeAction is not null)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(unsubscribeAction);
        }
        return menu;
    }

    private MenuFlyoutSubItem CreateClassificationMenu(WallpaperInfo wallpaper, IReadOnlyList<ClassificationTag> tags)
    {
        var submenu = new MenuFlyoutSubItem { Text = UiText.Get("查看标签"), MaxHeight = 380 };
        ToolTipService.SetToolTip(submenu, UiText.Get("查看这张壁纸的分类标签及其依据。"));
        if (tags.Count == 0)
        {
            submenu.Items.Add(new MenuFlyoutItem { Text = UiText.Get("暂无标签"), IsEnabled = false });
            return submenu;
        }

        if (tags.Count > 1)
        {
            var all = new MenuFlyoutItem { Text = UiText.Get("全部标签与依据…") };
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
            if (item.Text != label) { AutomationProperties.SetName(item, label); ToolTipService.SetToolTip(item, label); }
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
            Title = wallpaper.DisplayName,
            Content = new ScrollViewer { MaxHeight = 360, Content = list },
            XamlRoot = root,
            CloseButtonText = UiText.Get("关闭"),
            DefaultButton = ContentDialogButton.Close
        };
        await dialog.ShowAsync();
    }

    private async Task ShowNewGroupDialogAsync(WallpaperInfo wallpaper, IFavoritesService? favorites, MainViewModel? viewModel)
    {
        if (favorites is null || viewModel is null) return;
        var existing = favorites.GetAllGroups().Select(NormalizeGroupName).ToHashSet(StringComparer.InvariantCultureIgnoreCase);
        var dialog = new InputDialog
        {
            TitleText = UiText.Get("新增分组"), Input = "", RequireNonEmpty = true,
            Validator = text => NormalizeGroupName(text) is { Length: > 0 } name
                ? (string.Equals(name, "All", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "Favorites", StringComparison.OrdinalIgnoreCase)
                    || existing.Contains(name))
                    ? UiText.Get("分组已存在") : null
                : UiText.Get("名称不能为空")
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
            ShowToast(UiText.Get("无法打开输入框"), error.Message);
            return false;
        }
    }

    internal static string NormalizeGroupName(string? value)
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
            Title = UiText.Get("删除本地壁纸文件"), Content = new TextBlock
            {
                Text = UiText.Get("这会永久删除这张壁纸的整个本地文件夹。") + "\n\n" + Path.GetDirectoryName(projectPath)
                    + "\n\n" + UiText.Get("已保存的 AI 分类会保留。重新下载同一工坊 ID 时自动恢复。"),
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = UiText.Get("删除"), CloseButtonText = UiText.Get("取消"), DefaultButton = ContentDialogButton.Close, XamlRoot = XamlRoot
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            var directory = Path.GetDirectoryName(projectPath);
            if (directory is null || !Directory.Exists(directory))
            {
                ShowToast(UiText.Get("删除失败"), UiText.Get("找不到该壁纸的本地文件夹。"));
                return;
            }
            Directory.Delete(directory, recursive: true);
            if (viewModel is not null) await viewModel.RefreshWallpapers();
            ShowToast(UiText.Get("已删除"), UiText.Get("已删除本地壁纸文件。"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowToast(UiText.Get("删除失败"), error.Message);
        }
    }

    internal static void OpenWallpaperLocation(string? projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath)) return;
        try
        {
            string? target = File.Exists(projectPath) ? projectPath : Path.GetDirectoryName(projectPath);
            if (string.IsNullOrWhiteSpace(target)) return;
            var startInfo = File.Exists(target)
                ? new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{target}\"") { UseShellExecute = true }
                : new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{target}\"") { UseShellExecute = true };
            System.Diagnostics.Process.Start(startInfo);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception or UnauthorizedAccessException)
        {
            ShowToast(UiText.Get("无法打开本地文件夹"), error.Message);
        }
    }

    private static void ShowToast(string title, string message)
    {
        var toast = new ToastNotificationWindow(title, message);
        toast.ShowWithoutActivation();
    }
}
