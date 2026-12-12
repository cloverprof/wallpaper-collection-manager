using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using WallArchivist.Services;
using Windows.UI;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private readonly SceneBackdrop _scene = new();
    private RailBackdrop? _railArt;
    private readonly DispatcherTimer _coverTimer = new();
    private string _folderSummary = "", _compactSummary = "";
    private bool _previewsPaused;
    private (bool Active, bool Mature, bool Unknown) _rotationPolicy;
    private int _coverIndex;
    private string? _lastScene;
    private bool _lastFill;

    private void Shell_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (Shell is null || ViewModel is null) return;
        UpdateRail(e.NewSize.Width);
    }

    private void UpdateRail(double width)
    {
        bool inline = width >= (UiText.IsEnglish ? 948 : 855) && !App.Current.IsDockMode;
        var next = inline ? SplitViewDisplayMode.Inline : SplitViewDisplayMode.Overlay;
        if (Shell.DisplayMode != next)
        {
            Shell.DisplayMode = next;
            Shell.IsPaneOpen = inline;
            if (IsLoaded) PaintWindow(ThemeService.Active);
        }
        Shell.OpenPaneLength = UiText.IsEnglish ? 221 : 187;
        MenuButton.Visibility = inline ? Visibility.Collapsed : Visibility.Visible;
        UpdateToolbarLayout();
    }

    private readonly KeyboardAccelerator _searchShortcut = new() { Key = VirtualKey.F, Modifiers = VirtualKeyModifiers.Control };
    private readonly KeyboardAccelerator _upShortcut = new() { Key = VirtualKey.Up, Modifiers = VirtualKeyModifiers.Menu };

    private void InitializeBrowsingKeys()
    {
        bool Available() => !_editingAppearance && !_editingSceneryShortcut && !_batchOperationRunning &&
            WallpaperSetsToggle.IsChecked != true && XamlRoot is { } root &&
            !VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(p => p.Child is not ToolTip);
        _searchShortcut.Invoked += (_, args) =>
        {
            if (!Available()) return;
            CloseNavigation();
            if (SearchBox.Focus(FocusState.Keyboard)) { SearchBox.SelectAll(); args.Handled = true; }
        };
        _upShortcut.Invoked += (_, args) =>
        {
            if (!Available() || !ClassificationUp.IsEnabled || _folderPath.Depth == 0 ||
                ClassificationPanel.Visibility != Visibility.Visible) return;
            CloseNavigation();
            GoToClassificationFolder(_folderPath.Depth - 1);
            args.Handled = true;
        };
        MainGrid.KeyboardAccelerators.Add(_searchShortcut);
        MainGrid.KeyboardAccelerators.Add(_upShortcut);
        UpdateBrowsingKeys();
    }

    private void UpdateBrowsingKeys()
    {
        // A key assigned explicitly to scenery mode takes precedence over navigation.
        bool Free(KeyboardAccelerator key) => _sceneryAccelerator is null ||
            key.Key != _sceneryAccelerator.Key || key.Modifiers != _sceneryAccelerator.Modifiers;
        _searchShortcut.IsEnabled = Free(_searchShortcut);
        _upShortcut.IsEnabled = Free(_upShortcut);
        ToolTipService.SetToolTip(SearchBox, UiText.Get("搜索壁纸名称或标签") + (_searchShortcut.IsEnabled ? "  Ctrl+F" : ""));
        ToolTipService.SetToolTip(ClassificationUp, UiText.Get("返回上一级") + (_upShortcut.IsEnabled ? "  Alt+↑" : ""));
    }

    private void MenuButton_Click(object sender, RoutedEventArgs e) => Shell.IsPaneOpen = !Shell.IsPaneOpen;
    private void CloseNavigation()
    {
        if (Shell.DisplayMode == SplitViewDisplayMode.Overlay) Shell.IsPaneOpen = false;
    }

    private void AllWallpapersTab_Click(object sender, RoutedEventArgs e) => OpenLibrary(false);

    private void OpenLibrary(bool folders)
    {
        CloseNavigation();
        if (WallpaperSetsToggle.IsChecked == true) SetWallpaperSetsOpen(false);
        if (_isBatchMode) SetBatchMode(false);
        SetPendingReviewsVisible(false);
        if (ViewModel.GeneralSceneryOnly) SetGeneralSceneryOnly(false);
        SetClassificationPanelOpen(folders);
    }

    private void UpdateHeading()
    {
        bool narrow = Workspace.ActualWidth is > 0 and < 580;
        bool sets = WallpaperSetsToggle.IsChecked == true;
        bool folders = ClassificationPanel.Visibility == Visibility.Visible;
        bool scenery = ViewModel.GeneralSceneryOnly;
        bool filtered = ViewModel.AgeRatings != WallpaperRatingFilter.All || ViewModel.MissingCharacterOnly;
        string filter = scenery ? UiText.Get("风景") : UiText.Get("筛选");
        AgeRatingButton.Content = !scenery && filtered ? filter + " •" : filter;
        AgeRatingButton.Foreground = ThemeService.Brush(scenery || filtered ? "PrimaryBrush" : "TextPrimaryBrush");
        bool browsing = !sets && !_showingPendingReviews && !scenery;
        ClassificationToggle.IsChecked = browsing && folders;
        AllWallpapersTab.IsChecked = browsing && !folders;
        LibraryHeading.Text = sets ? UiText.Get("壁纸集")
            : _showingPendingReviews ? UiText.Get("待确认标签")
            : scenery ? UiText.Get("大众级风景")
            : folders ? _folderPath.Folders.LastOrDefault()?.Name ?? UiText.Get("壁纸库")
            : UiText.Get("全部壁纸");
        LibraryCaption.Text = sets ? UiText.Get("手动整理的收藏")
            : _showingPendingReviews ? UiText.Format($"{ViewModel.PendingReviewCount:N0} 张待确认")
            : scenery || !folders ? UiText.Format($"{ViewModel.Wallpapers.Count:N0} 张壁纸")
            : narrow ? _compactSummary : _folderSummary;
        ToolTipService.SetToolTip(LibraryHeading, LibraryHeading.Text);
        ToolTipService.SetToolTip(LibraryCaption, browsing && folders ? _folderSummary : LibraryCaption.Text);
    }

    private void UpdateToolbarLayout()
    {
        if (ViewModel is null || CategoryBar is null) return;
        double width = Workspace.ActualWidth;
        bool dock = App.Current.IsDockMode;
        bool small = dock || width is > 0 and < 530;
        bool compact = small || width is > 0 and < 660 && UiText.IsEnglish;
        bool sets = WallpaperSetsToggle.IsChecked == true;
        bool scenery = ViewModel.GeneralSceneryOnly;
        var themes = ThemeService.Active;
        var prefs = themes.Current;
        bool scene = themes.ShowScene;
        int inset = small ? 12 : 20;
        Masthead.Height = !scene || prefs.CompactHeader ? (small ? 62 : 78) :
            small ? 94 : Math.Clamp(width * (prefs.Theme.Atlas == "Seasons" ? .138 : .16), 112, 196);
        Sky.Height = Masthead.Height + 58;
        Sky.Visibility = scene ? Visibility.Visible : Visibility.Collapsed;
        WashTail.Margin = new Thickness(0, Sky.Height, 0, 0);
        WashTail.Visibility = scene && themes.Translucent ? Visibility.Visible : Visibility.Collapsed;
        Masthead.Padding = new Thickness(inset, small ? 10 : 14, inset, 10);
        Masthead.ColumnSpacing = small ? 7 : 10;
        WindowActions.Spacing = small ? 4 : 6;
        WindowActions.VerticalAlignment = small || !scene || prefs.CompactHeader ? VerticalAlignment.Center : VerticalAlignment.Top;
        LibraryHeading.FontSize = small ? 19 : scene && !prefs.CompactHeader ? 30 : 23;
        LibraryCaption.FontSize = small ? 11 : 13;
        ThemeName.Visibility = small ? Visibility.Collapsed : Visibility.Visible;
        AppearanceButton.Padding = small ? new Thickness(0) : new Thickness(11, 0, 11, 0);
        CloseSidebarButton.Visibility = dock ? Visibility.Visible : Visibility.Collapsed;
        CategoryBar.Padding = new Thickness(inset, 4, inset, 8);
        CategoryBar.ColumnSpacing = small ? 4 : 8;
        CategoryBar.Visibility = sets ? Visibility.Collapsed : Visibility.Visible;
        BrowseOptions.Spacing = small ? 3 : 6;
        MissingCharacterToggle.Visibility = scenery || _showingPendingReviews ? Visibility.Collapsed : Visibility.Visible;
        PendingReviewButton.Visibility = WallpaperSetsToggle.Visibility = scenery ? Visibility.Collapsed : Visibility.Visible;
        GalleryViewsButton.Visibility = sets || scenery ? Visibility.Collapsed : Visibility.Visible;
        BatchOperationsButton.Visibility = scenery ? Visibility.Collapsed : Visibility.Visible;
        GalleryNamingButton.Visibility = scenery ? Visibility.Collapsed : Visibility.Visible;
        if (!_isListening) SearchBox.PlaceholderText = SearchPlaceholder();
        SetCompactCommand(GallerySortButton, GallerySortLabel, compact);
        SetCompactCommand(BatchOperationsButton, BatchOperationsLabel, compact);
        ClassificationPanel.Margin = new Thickness(inset, 0, inset, 5);
        PendingReviewPanel.Margin = SceneryModePanel.Margin = ClassificationPanel.Margin;
        WallpaperList.Padding = new Thickness(inset - 6, 1, inset - 12, 14);
        UpdateHeading();
        UpdateBatchToolbarLayout(width);
        UpdateCoverTimer();
    }

    private int _directCount;
    private void UpdateJumpLabel(double width)
    {
        if (_directCount > 0) ClassificationJumpToWallpapers.Content = width < 610
            ? UiText.Format($"单张 {_directCount:N0}") : UiText.Format($"跳到单张壁纸 · {_directCount:N0}");
    }

    private void UpdateFolderLayout(double width)
    {
        UpdateJumpLabel(width);
        bool inside = _folderPath.Depth > 0;
        bool limited = width < (UiText.IsEnglish ? 740 : 610);
        RootLocation.Visibility = !inside && !limited ? Visibility.Visible : Visibility.Collapsed;
        bool stacked = inside && width < (UiText.IsEnglish ? 850 : 740);
        FolderLocation.Visibility = inside ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetRow(ClassificationControls, stacked ? 1 : 0);
        Grid.SetColumn(ClassificationControls, !stacked && (inside || !limited) ? 2 : 0);
        Grid.SetColumnSpan(ClassificationControls, stacked ? 3 : 1);
        ClassificationControls.Margin = stacked ? new Thickness(0, 5, 0, 0) : new Thickness(0);
        ClassificationFolderSearch.Width = limited || stacked ? double.NaN : Math.Clamp(width * .21, 150, 245);
        ClassificationFolderSearch.PlaceholderText = width < 470 ? UiText.Get("搜文件夹") : UiText.Get("搜索本层分类");
        ClassificationKind.MaxWidth = width < 470 ? 114 : 185;
        UpdateClassificationViewCaption();
        if (!inside) ClassificationShowWallpapers.Visibility = Visibility.Collapsed;
    }

    private void AppearanceChanged(object? sender, EventArgs e) => ApplyThemeResources();

    private void ApplyThemeResources()
    {
        var themes = ThemeService.Active;
        var prefs = themes.Current;
        bool scene = themes.ShowScene;
        var personal = scene && prefs.Personal && prefs.ArtworkId is { } id ? themes.Artwork(id) : null;
        _scene.Show(scene ? prefs.Theme : null, prefs.Texture, personal, personal is null ? null : prefs);
        var bg = themes.CanvasColor;
        var fade = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(0, 1) };
        foreach (var (position, opacity) in new[] { (0d, 0), (.42, 126), (.64, 222), (1d, 255) })
            fade.GradientStops.Add(new GradientStop { Offset = position, Color = Color.FromArgb((byte)opacity, bg.R, bg.G, bg.B) });
        Horizon.Background = fade;
        PaintWindow(themes);
        var art = scene ? prefs.Scene switch
        {
            "city" => "Grate", "camp" => "Fabric", "prism" => "Flare", "gilt" => "Gold", _ => null
        } : null;
        (_railArt ??= new RailBackdrop(RailArt)).Show(prefs, art, themes.Draft, scene);
        ThemeName.Text = prefs.LowMemory ? UiText.Get("低占用") : prefs.Theme.Name;
        LibraryHeading.FontFamily = new FontFamily(prefs.Scene is "sakura" or "gilt" or "gothic" ? "Georgia, SimSun" : "Segoe UI Variable Display, Microsoft YaHei UI");
        LibraryCaption.FontFamily = new FontFamily(prefs.Scene == "city" ? "Cascadia Mono, Microsoft YaHei UI" : "Segoe UI Variable Text, Microsoft YaHei UI");
        LibraryHeading.Foreground = scene ? new SolidColorBrush(Microsoft.UI.Colors.White) : ThemeService.Brush("TextPrimaryBrush");
        LibraryCaption.Foreground = scene ? new SolidColorBrush(Color.FromArgb(239, 240, 249, 255)) : ThemeService.Brush("TextSecondaryBrush");
        var cache = (IImageCacheService)App.Current.Services.GetService(typeof(IImageCacheService))!;
        bool resized = cache.SetLowMemory(prefs.LowMemory);
        if (WallpaperList.ItemsPanelRoot is ItemsWrapGrid items) items.CacheLength = prefs.LowMemory ? .4 : 2;
        if (!themes.Animations) StopInertia();
        var policy = (prefs.CanRotate && themes.Animations, prefs.RotateMature, prefs.RotateUnknown);
        if (_rotationPolicy != policy && IsLoaded && WallpaperList.Items.Count > 0) UpdateUI();
        _rotationPolicy = policy;
        if (resized || _lastScene != prefs.Scene || _lastFill != prefs.FillPreviews) RefreshRealizedCards();
        _lastScene = prefs.Scene;
        _lastFill = prefs.FillPreviews;
        UpdateToolbarLayout();
    }
}
