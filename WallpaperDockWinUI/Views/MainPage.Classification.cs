using System.IO;
using System.Net.Http;
using System.Text.Json;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using WallpaperDockWinUI.Classification;
using WallpaperDockWinUI.Services;
using WallpaperDockWinUI.ViewModels;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace WallpaperDockWinUI.Views;

public sealed partial class MainPage
{
    private sealed record FacetChoice(FacetKind Kind)
    {
        public override string ToString() => FacetName(Kind);
    }

    private sealed record DirectoryView(WallpaperGalleryEntry[] Entries, int FolderCount)
    {
        public int DirectWallpaperCount => Entries.Length - FolderCount;
    }

    private readonly ClassificationFolderPath _folderPath = new();
    private readonly FacetChoice[] _folderGroupings = Enum.GetValues<FacetKind>().Select(kind => new FacetChoice(kind)).ToArray();
    private CancellationTokenSource? _workshopLookup;
    private bool _editingClassification;
    private bool _showFolderWallpapers;
    private bool _updatingFolderNavigation;
    private bool _galleryRefreshQueued;

    private bool IsShowingClassificationFolders => ClassificationPanel.Visibility == Visibility.Visible
        && _folderPath.Grouping is not null && !_showFolderWallpapers && !_isBatchMode;

    internal static string FacetName(FacetKind kind) => kind switch
    {
        FacetKind.Work => "作品",
        FacetKind.Character => "角色",
        FacetKind.Author => "工坊作者",
        FacetKind.Type => "壁纸类型",
        FacetKind.Scenery => "景色主题",
        FacetKind.WorkshopTag => "工坊原标签",
        FacetKind.Preference => "原有喜好",
        FacetKind.TitleKeyword => "标题关键词",
        FacetKind.Custom => "自定义标签",
        _ => kind.ToString()
    };

    private void ClassificationToggle_Click(object sender, RoutedEventArgs e)
    {
        SetClassificationPanelOpen(((ToggleButton)sender).IsChecked == true);
    }

    private void SetClassificationPanelOpen(bool open)
    {
        ClassificationToggle.IsChecked = open;
        DockClassificationToggle.IsChecked = open;
        ClassificationPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        GoToClassificationFolder(0);
    }

    private void ClassificationKind_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingFolderNavigation || ClassificationKind.SelectedItem is not FacetChoice choice) return;
        if (!_folderPath.TrySetGrouping(choice.Kind))
        {
            UpdateClassificationNavigation();
            return;
        }
        try { ViewModel.SaveClassificationGrouping(_folderPath.Depth, choice.Kind); }
        catch (Exception ex) when (IsClassificationError(ex)) { ShowClassificationNotice($"分组方式保存失败。{ex.Message}"); }
        _showFolderWallpapers = false;
        UpdateClassificationNavigation();
        UpdateUI(resetScroll: true);
    }

    private void ClassificationFolderSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_updatingFolderNavigation && IsShowingClassificationFolders) UpdateUI(resetScroll: true);
    }

    private void OpenClassificationFolder(FacetOption folder)
    {
        if (IsShowingClassificationFolders && _folderPath.TryOpen(folder)) ApplyClassificationFolder();
    }

    private void ClassificationUp_Click(object sender, RoutedEventArgs e)
    {
        if (_folderPath.Depth > 0) GoToClassificationFolder(_folderPath.Depth - 1);
    }

    private void ClassificationBreadcrumb_ItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs e)
    {
        if (e.Index >= 0 && e.Index < _folderPath.Depth) GoToClassificationFolder(e.Index);
    }

    private void ClassificationShowWallpapers_Click(object sender, RoutedEventArgs e)
    {
        _showFolderWallpapers = !_showFolderWallpapers;
        UpdateUI(resetScroll: true);
    }

    private void ClassificationJumpToWallpapers_Click(object sender, RoutedEventArgs e)
    {
        var firstWallpaper = WallpaperList.Items.OfType<WallpaperGalleryEntry>().FirstOrDefault(entry => entry.Folder is null);
        if (firstWallpaper is not null) WallpaperList.ScrollIntoView(firstWallpaper, ScrollIntoViewAlignment.Leading);
    }

    private void ClassificationToolbar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool wide = e.NewSize.Width >= 580;
        ClassificationGroupingLabel.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetRow(ClassificationFolderSearch, wide ? 0 : 1);
        Grid.SetColumn(ClassificationFolderSearch, wide ? 1 : 0);
        Grid.SetColumnSpan(ClassificationFolderSearch, wide ? 1 : 3);
    }

    private void ClassificationNavigation_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => e.Handled = true;

    private void GoToClassificationFolder(int depth)
    {
        _folderPath.GoTo(depth);
        ApplyClassificationFolder();
    }

    private void ApplyClassificationFolder()
    {
        _showFolderWallpapers = false;
        ViewModel.SetClassificationFilters(_folderPath.Filters);
        UpdateClassificationNavigation();
        UpdateUI(resetScroll: true);
    }

    private void UpdateClassificationNavigation()
    {
        _updatingFolderNavigation = true;
        try
        {
            ClassificationBreadcrumb.ItemsSource = new[] { "壁纸库" }.Concat(_folderPath.Folders.Select(folder => folder.Name)).ToArray();
            var choices = _folderGroupings.Where(choice => _folderPath.CanGroupBy(choice.Kind)).ToArray();
            ClassificationKind.ItemsSource = choices;
            ClassificationKind.SelectedItem = choices.FirstOrDefault(choice => choice.Kind == _folderPath.Grouping);
            ClassificationFolderSearch.Text = "";
        }
        finally { _updatingFolderNavigation = false; }
    }

    private DirectoryView? RefreshClassificationBrowser()
    {
        var grouping = _folderPath.Grouping;
        var query = ClassificationFolderSearch.Text;
        bool showFolderViewToggle = grouping is not null;
        DirectoryView? directory = null;
        if (!ViewModel.IsLoading && IsShowingClassificationFolders && grouping is { } kind)
        {
            var scope = ViewModel.Wallpapers.Where(wallpaper => wallpaper.ProjectJsonPath is not null)
                .DistinctBy(wallpaper => wallpaper.ProjectJsonPath, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            bool IsInFolder(WallpaperInfo wallpaper, IReadOnlySet<FacetKey> keys) =>
                ViewModel.IsInClassificationFolder(wallpaper, kind, keys);
            var contents = new ClassificationFolderContents(ViewModel.ClassificationFolderOptions(kind, query, scope),
                _folderPath.Depth > 0 ? scope : null, IsInFolder);
            bool searching = !string.IsNullOrWhiteSpace(query);
            if (contents.Folders.Length > 0 || contents.Singles.Count > 0 || contents.HasFlattenedFolders || searching)
            {
                var byPath = scope.ToDictionary(wallpaper => wallpaper.ProjectJsonPath!, StringComparer.OrdinalIgnoreCase);
                var folderEntries = contents.Folders.Select(folder => new WallpaperGalleryEntry(
                    folder.CoverWallpaperKey is { } path ? byPath.GetValueOrDefault(path) : null, folder));
                var wallpaperEntries = contents.DirectWallpapers(ViewModel.Wallpapers, includeUngrouped: !searching, IsInFolder)
                    .Select(entry => new WallpaperGalleryEntry(entry.Wallpaper, SingleCategories: entry.SingleCategories));
                directory = new DirectoryView([.. folderEntries, .. wallpaperEntries], contents.Folders.Length);
            }
            else
                showFolderViewToggle = false;
        }

        bool canNavigate = !ViewModel.IsLoading && !_isBatchMode;
        ClassificationUp.IsEnabled = canNavigate && _folderPath.Depth > 0;
        ClassificationBreadcrumb.IsEnabled = canNavigate;
        ClassificationKind.IsEnabled = canNavigate && ClassificationKind.Items.Count > 0;
        ClassificationFolderSearch.Visibility = directory is not null ? Visibility.Visible : Visibility.Collapsed;
        ClassificationShowWallpapers.IsEnabled = canNavigate;
        ClassificationShowWallpapers.Visibility = showFolderViewToggle ? Visibility.Visible : Visibility.Collapsed;
        ClassificationShowWallpapers.Content = directory is not null ? "查看全部壁纸" : "返回分类";
        ClassificationRestoreHiddenAction.IsEnabled = canNavigate && ViewModel.HiddenClassificationFolders.Count > 0;
        bool canJump = directory is { FolderCount: > 0, DirectWallpaperCount: > 0 };
        ClassificationJumpToWallpapers.Visibility = canJump ? Visibility.Visible : Visibility.Collapsed;
        bool dock = App.Current.IsDockMode;
        if (canJump) ClassificationJumpToWallpapers.Content = dock
            ? $"本层 {directory!.DirectWallpaperCount:N0} 张" : $"本层 {directory!.DirectWallpaperCount:N0} 张壁纸";
        ClassificationSummary.Text = ViewModel.IsLoading
            ? "正在读取壁纸库…"
            : directory is { FolderCount: > 0 } ? $"{directory.FolderCount:N0} 个文件夹 · {(dock ? "" : "共 ")}{ViewModel.Wallpapers.Count:N0} 张"
            : directory is not null ? $"本层 {directory.DirectWallpaperCount:N0} 张 · 共 {ViewModel.Wallpapers.Count:N0} 张"
            : $"本层 {ViewModel.Wallpapers.Count:N0} 张壁纸";
        if (ClassificationNoticeText.Visibility == Visibility.Collapsed && ViewModel.ClassificationNotice is { } notice)
            ShowClassificationNotice(notice);
        return directory;
    }

    private void Gallery_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (_isBatchMode || e.OriginalSource is not DependencyObject source
            || FindParentOfType<GridViewItem>(source) is not { Content: WallpaperGalleryEntry entry } container)
            return;

        MenuFlyout menu;
        if (entry.Folder is { } folder)
        {
            menu = new MenuFlyout();
            var open = new MenuFlyoutItem { Text = "打开文件夹", Icon = new SymbolIcon(Symbol.Folder) };
            open.Click += (_, _) => OpenClassificationFolder(folder);
            menu.Items.Add(open);
            if (CreateFolderCoverAction([.. _folderPath.Filters, folder.Key], folder.Name) is { } resetCover)
                menu.Items.Add(resetCover);
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(CreateFolderAction(folder, includeName: false));
        }
        else if (entry.Wallpaper is { } wallpaper && container.ContentTemplateRoot is WallpaperItem card)
        {
            var coverAction = _folderPath.Depth == 0 ? null
                : CreateFolderCoverAction(_folderPath.Filters, _folderPath.Folders[^1].Name, wallpaper);
            menu = card.CreateWallpaperMenu(wallpaper, CreateSingletonActions(entry.SingleCategories), coverAction);
        }
        else return;

        if (menu.Items.Count == 0) return;
        if (e.TryGetPosition(container, out var position)) menu.ShowAt(container, position);
        else menu.ShowAt(container);
        e.Handled = true;
    }

    private MenuFlyoutItem? CreateFolderCoverAction(FacetKey[] path, string name, WallpaperInfo? wallpaper = null)
    {
        string? identity = wallpaper is null ? null : ClassificationFolderCover.IdentityOf(wallpaper);
        if (wallpaper is not null && (string.IsNullOrEmpty(wallpaper.PreviewPath) || identity is null)) return null;
        string? saved = ViewModel.ClassificationCoverFor(path);
        if (identity is null && saved is null) return null;

        bool reset = identity is null || string.Equals(identity, saved, StringComparison.OrdinalIgnoreCase);
        var action = new MenuFlyoutItem
        {
            Text = reset ? "恢复自动封面" : "设为本文件夹封面",
            Icon = new SymbolIcon(reset ? Symbol.Refresh : Symbol.Pictures)
        };
        action.Click += (_, _) =>
        {
            try
            {
                ViewModel.SetClassificationFolderCover(path, reset ? null : identity);
                if (wallpaper is null) UpdateUI();
                ShowClassificationNotice(reset ? $"已恢复「{name}」的自动封面。" : $"已设为「{name}」的封面。");
            }
            catch (Exception ex) when (IsClassificationError(ex)) { ShowClassificationNotice($"封面保存失败。{ex.Message}"); }
        };
        return action;
    }

    private void Gallery_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindParentOfType<GridViewItem>(source) is not null)
            e.Handled = true;
    }

    private MenuFlyoutItemBase? CreateSingletonActions(IReadOnlyList<FacetOption>? options)
    {
        if (options is not { Count: > 0 }) return null;
        if (options.Count == 1) return CreateFolderAction(options[0], includeName: true);
        var submenu = new MenuFlyoutSubItem { Text = "管理分类" };
        foreach (var option in options) submenu.Items.Add(CreateFolderAction(option, includeName: true));
        return submenu;
    }

    private MenuFlyoutItem CreateFolderAction(FacetOption option, bool includeName)
    {
        if (ViewModel.LocalManualGroup(option) is { } group)
        {
            var delete = new MenuFlyoutItem
            {
                Text = includeName ? $"删除分组「{group}」…" : "删除分组…",
                Icon = new SymbolIcon(Symbol.Delete)
            };
            delete.Click += async (_, _) => await DeleteManualGroupAsync(group);
            return delete;
        }

        var hide = new MenuFlyoutItem { Text = includeName ? $"隐藏「{option.Name}」" : "隐藏分类" };
        hide.Click += (_, _) =>
        {
            try
            {
                ViewModel.HideClassificationFolder(option);
                UpdateUI();
                ShowClassificationNotice($"已隐藏「{option.Name}」。可在「规则与数据」中恢复。");
            }
            catch (Exception ex) when (IsClassificationError(ex)) { ShowClassificationNotice($"隐藏失败。{ex.Message}"); }
        };
        return hide;
    }

    private async Task DeleteManualGroupAsync(string groupName)
    {
        if (_editingClassification || XamlRoot is null) return;
        _editingClassification = true;
        try
        {
            var dialog = new ContentDialog
            {
                Title = $"删除分组「{groupName}」？", XamlRoot = XamlRoot,
                Content = "这会移除分组，以及库中壁纸对它的分组标记。",
                PrimaryButtonText = "删除分组", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            ViewModel.DeleteGroup(groupName);
            int depth = Array.IndexOf(_folderPath.Filters, MainViewModel.ManualGroupKey(groupName));
            if (depth >= 0) GoToClassificationFolder(depth);
            else UpdateUI();
            ShowClassificationNotice($"已删除分组「{groupName}」。");
        }
        catch (Exception ex) when (IsClassificationError(ex)) { ShowClassificationNotice($"删除分组失败。{ex.Message}"); }
        finally { _editingClassification = false; }
    }

    private async void ClassificationRestoreHidden_Click(object sender, RoutedEventArgs e)
    {
        if (_editingClassification || ViewModel.HiddenClassificationFolders.Count == 0) return;
        _editingClassification = true;
        try
        {
            var list = new ListView { SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = 300 };
            foreach (var folder in ViewModel.HiddenClassificationFolders.OrderBy(folder => folder.Name, StringComparer.CurrentCulture))
                list.Items.Add(new ListViewItem { Content = $"{FacetName(folder.Key.Kind)} · {folder.Name}", Tag = folder.Key });

            var dialog = new ContentDialog
            {
                Title = "恢复隐藏的分类", Content = list, XamlRoot = XamlRoot,
                PrimaryButtonText = "恢复所选", CloseButtonText = "取消", IsPrimaryButtonEnabled = false
            };
            list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedItems.Count > 0;
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            ViewModel.RestoreClassificationFolders(list.SelectedItems.Cast<ListViewItem>().Select(item => (FacetKey)item.Tag));
            UpdateUI();
            ShowClassificationNotice("已恢复所选分类。");
        }
        catch (Exception ex) when (IsClassificationError(ex)) { ShowClassificationNotice($"恢复失败。{ex.Message}"); }
        finally { _editingClassification = false; }
    }

    private void ShowClassificationNotice(string message)
    {
        ClassificationNoticeText.Text = message;
        ClassificationNoticeText.Visibility = Visibility.Visible;
    }

    internal async Task RefreshClassificationOnOpenAsync()
    {
        if (_editingClassification || _workshopLookup is not null) return;
        var previousNotice = ViewModel.ClassificationNotice;
        try
        {
            if (!await ViewModel.RefreshClassificationRulesAsync()) return;
            if (ViewModel.ClassificationNotice is { } notice)
                ShowClassificationNotice(notice);
            else if (previousNotice is not null && ClassificationNoticeText.Text == previousNotice)
                ClassificationNoticeText.Visibility = Visibility.Collapsed;
            UpdateUI();
        }
        catch (Exception error) when (IsClassificationError(error))
        {
            ShowClassificationNotice($"无法重新读取分类规则。{error.Message}");
        }
    }

    private async void ClassificationEdit_Click(object sender, RoutedEventArgs e)
    {
        if (_editingClassification || _workshopLookup is not null || ViewModel.IsLoading) return;
        _editingClassification = true;
        try
        {
            var editor = new TextBox
            {
                Text = ViewModel.ClassificationRulesJson, AcceptsReturn = true, FontFamily = new("Consolas"),
                TextWrapping = TextWrapping.Wrap, Height = 300, Header = "分类规则 JSON"
            };
            var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var content = new StackPanel { Spacing = 8 };
            content.Children.Add(new TextBlock
            {
                Text = "作品下可以添加角色。名称与别名都能匹配，同一项目可归入多个标签。",
                TextWrapping = TextWrapping.Wrap
            });
            content.Children.Add(editor);
            content.Children.Add(feedback);
            var dialog = new ContentDialog
            {
                Title = "分类规则", XamlRoot = XamlRoot, Content = content,
                PrimaryButtonText = "保存并重新分类", CloseButtonText = "关闭"
            };
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                var deferral = args.GetDeferral();
                try { await ApplyImportedRulesAsync(editor.Text); }
                catch (Exception ex) when (IsClassificationError(ex))
                {
                    args.Cancel = true;
                    feedback.Text = ex.Message;
                }
                finally { deferral.Complete(); }
            };
            await dialog.ShowAsync();
        }
        finally { _editingClassification = false; }
    }

    private async void ClassificationImport_Click(object sender, RoutedEventArgs e)
    {
        if (_editingClassification || _workshopLookup is not null || ViewModel.IsLoading) return;
        _editingClassification = true;
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".json");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Current.MainWindow));
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;
            string json = await Task.Run(() => ClassificationStore.ReadRuleText(file.Path));
            var rules = await Task.Run(() => ClassificationRules.Parse(json));
            var dialog = new ContentDialog
            {
                Title = "应用导入规则", XamlRoot = XamlRoot,
                Content = $"文件含 {rules.Works?.Length ?? 0} 个作品、{rules.Scenery?.Length ?? 0} 个景色规则，"
                    + $"以及 {rules.Items?.Count ?? 0} 条指定归类。应用后会保留上一版规则备份。",
                PrimaryButtonText = "应用规则", CloseButtonText = "取消"
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary) await ApplyImportedRulesAsync(json);
        }
        catch (Exception ex) when (IsClassificationError(ex)) { ShowClassificationNotice($"导入失败。{ex.Message}"); }
        finally { _editingClassification = false; }
    }

    private async Task ApplyImportedRulesAsync(string json)
    {
        await ViewModel.ImportClassificationRulesAsync(json);
        GoToClassificationFolder(0);
        ShowClassificationNotice("规则已保存，壁纸已重新分类。");
    }

    private async void ClassificationExport_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsLoading) return;
        try
        {
            bool currentResults = false;
            if (ViewModel.Wallpapers.Count > 0 && ViewModel.Wallpapers.Count < ViewModel.LibraryCount)
            {
                var scope = new ContentDialog
                {
                    Title = "选择导出范围", XamlRoot = XamlRoot,
                    Content = $"当前范围有 {ViewModel.Wallpapers.Count:N0} 张壁纸。",
                    PrimaryButtonText = "导出当前结果", SecondaryButtonText = "导出全库", CloseButtonText = "取消"
                };
                var result = await scope.ShowAsync();
                if (result == ContentDialogResult.None) return;
                currentResults = result == ContentDialogResult.Primary;
            }
            var picker = new FileSavePicker { SuggestedFileName = "wallpaperdock-classification-input" };
            picker.FileTypeChoices.Add("分类数据", new List<string> { ".json" });
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Current.MainWindow));
            var file = await picker.PickSaveFileAsync();
            if (file is null) return;
            await ViewModel.ExportClassificationDataAsync(file.Path, currentResults);
            ShowClassificationNotice("已导出标题、作者、类型、工坊标签及当前规则。");
        }
        catch (Exception ex) when (IsClassificationError(ex)) { ShowClassificationNotice($"导出失败。{ex.Message}"); }
    }

    private async void ClassificationAuthors_Click(object sender, RoutedEventArgs e)
    {
        if (_workshopLookup is { } active)
        {
            active.Cancel();
            return;
        }
        if (_editingClassification || ViewModel.IsLoading || ViewModel.LibraryCount == 0) return;
        var direct = new CheckBox { Content = "直连 Steam（系统代理无法访问时）" };
        var currentResults = new CheckBox
        {
            Content = "只查询当前范围",
            IsEnabled = ViewModel.Wallpapers.Count > 0 && ViewModel.Wallpapers.Count < ViewModel.LibraryCount
        };
        var options = new StackPanel { Spacing = 8 };
        options.Children.Add(new TextBlock
        {
            Text = "向 Steam 查询工坊项目的上传者和标签。分类规则和喜好留在本机。",
            TextWrapping = TextWrapping.Wrap
        });
        options.Children.Add(currentResults);
        options.Children.Add(direct);
        var route = new ContentDialog
        {
            Title = "补全工坊作者", XamlRoot = XamlRoot, Content = options,
            PrimaryButtonText = "开始查询", CloseButtonText = "取消"
        };
        if (await route.ShowAsync() != ContentDialogResult.Primary) return;
        using var cancellation = new CancellationTokenSource();
        _workshopLookup = cancellation;
        ClassificationAuthorsAction.Text = "停止查询作者";
        ShowClassificationNotice("正在向 Steam 查询工坊作者…");
        try
        {
            var (known, named) = await ViewModel.RefreshWorkshopAuthorsAsync(
                new Progress<string>(message => ShowClassificationNotice(message)), cancellation.Token,
                direct.IsChecked == true, currentResults.IsChecked == true);
            ShowClassificationNotice($"识别到 {known:N0} 张的工坊作者，其中 {named:N0} 张显示作者名称。");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            ShowClassificationNotice("已停止查询。完成的部分已保存。");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or KeyNotFoundException
            or InvalidOperationException || IsClassificationError(ex))
        {
            ShowClassificationNotice("Steam 查询未完成。已取得的作者仍可筛选，可以稍后重试。");
        }
        finally
        {
            _workshopLookup = null;
            ClassificationAuthorsAction.Text = "从 Steam 补全工坊作者";
            UpdateUI();
        }
    }

    private static bool IsClassificationError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException
            or System.Runtime.InteropServices.COMException;
}
