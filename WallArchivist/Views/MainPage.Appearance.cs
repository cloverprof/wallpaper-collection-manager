using System.IO;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Services;
using Windows.UI;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private bool _editingAppearance;

    private async void AppearanceButton_Click(object sender, RoutedEventArgs e)
    {
        try { await EditAppearanceAsync(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"AppearanceButton_Click error: {ex.Message}");
        }
    }

    private async Task EditAppearanceAsync(WallpaperInfo? initialImage = null, bool showIcon = false, bool openCropper = false)
    {
        if (_editingAppearance || IsContentDialogOpen || XamlRoot is null) return;
        CloseNavigation();
        _editingAppearance = true;
        var themes = ThemeService.Active;
        themes.ClearPendingFollowArtwork(applyIfChanged: true);
        var original = themes.Current;
        bool saved = false, themeEdited = false;
        bool openCacheManager = false, filterCached = false;
        AppearanceEditor? form = null;
        try
        {
            double targetWidth = UiText.IsEnglish ? 468 : 426;
            double contentWidth = Math.Clamp(XamlRoot.Size.Width - 102, 206, targetWidth);
            bool narrow = contentWidth < 360;
            var column = new StackPanel { Spacing = 9, Width = contentWidth, Margin = new Thickness(0, 0, 12, 0) };
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot, Title = UiText.Get("外观与性能"), RequestedTheme = themes.Mode,
                PrimaryButtonText = UiText.Get("保存"), CloseButtonText = UiText.Get("取消"), DefaultButton = ContentDialogButton.Primary
            };
            dialog.Resources["ContentDialogMaxWidth"] = Math.Max(548, contentWidth + 84);
            form = new AppearanceEditor(column, dialog, themes, narrow);
            form.Build();
            form.BuildPersonal(this);
            if (initialImage is not null || openCropper) dialog.Opened += async (_, _) =>
            {
                try
                {
                    if (initialImage is not null) await form.LoadImageAsync(initialImage);
                    // Right-click "Crop as app theme…" jumps straight into the large visual cropper.
                    if (openCropper && (initialImage is null || ReferenceEquals(form.ChosenWallpaper, initialImage)))
                        await form.OpenCropperAsync();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    System.Diagnostics.Debug.WriteLine($"Appearance dialog opened action failed: {ex.Message}");
                }
            };
            var error = new TextBlock { Foreground = ThemeService.Brush("ErrorBrush"), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            dialog.Content = form.Sections(Math.Max(146, XamlRoot.Size.Height - 282), error, showIcon);
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                if (form.Busy) { args.Cancel = true; return; }
                var pending = args.GetDeferral();
                try { if (!await SaveAsync()) args.Cancel = true; }
                finally { pending.Complete(); }
            };
            // "Apply & save" in the visual cropper commits through the exact same pipeline, then closes.
            form.Commit = async () => { if (await SaveAsync()) dialog.Hide(); };

            async Task<bool> SaveAsync()
            {
                string directory = LocalDataPaths.ProfileDirectory;
                IconCrop? staged = null;
                form.SetSaving(true);
                try
                {
                    var next = themes.Current;
                    if (form.IconChanged)
                    {
                        staged = await form.StageIconAsync(directory);
                        next = next with { Icon = staged };
                    }
                    bool edited = next.Scene != original.Scene || next.ArtworkId != original.ArtworkId ||
                        next.Accent != original.Accent || next.Background != original.Background ||
                        next.FocusX != original.FocusX || next.FocusY != original.FocusY || next.Zoom != original.Zoom ||
                        next.RailX != original.RailX || next.RailY != original.RailY || next.RailZoom != original.RailZoom ||
                        next.Shade != original.Shade || next.Pattern != original.Pattern ||
                        next.Texture != original.Texture || next.Mode != original.Mode;
                    string? activeWallpaperKey = form.ActiveWallpaperKey;
                    bool editingFollowedWallpaper = themes.Draft is null && themes.Followed is { } followed &&
                        next.ArtworkId == followed.Id && next.FollowWallpaper;

                    // Persist Layer A per-wallpaper manual override across both desktop-follow and right-click flows.
                    if (activeWallpaperKey is not null)
                    {
                        if (form.ResetOverrideRequested)
                        {
                            ThemeOverrides.Remove(activeWallpaperKey);
                        }
                        else if (next.Personal && (edited || form.VideoFrameChanged || form.ColorsResetClicked))
                        {
                            var captured = WallpaperThemeOverride.CaptureDiff(
                                form.OverrideBaseline,
                                next,
                                form.ExistingOverride,
                                form.VideoFramePercent,
                                form.VideoFrameChanged,
                                form.ColorsResetClicked);
                            // "Reset to auto" in the cropper drops that target's framing so it follows smart framing again.
                            captured = captured?.WithoutFraming(form.BannerFramingIsAuto, form.RailFramingIsAuto);
                            if (captured is not null) ThemeOverrides.Set(activeWallpaperKey, captured);
                            else ThemeOverrides.Remove(activeWallpaperKey);
                        }
                    }

                    // Populate Layer B cache when a library wallpaper was explicitly framed in PersonalTheme.
                    if (form.ChosenWallpaper is { } chosenItem && activeWallpaperKey is not null && themes.Draft is { } draft)
                    {
                        var artPalette = draft.Palette ?? new ThemePalette(draft.Tint, null, IsNeutral: false);
                        var artFraming = draft.Framing ?? ThemeFraming.Default;
                        string type = WallpaperThemeCacheStore.NormalizeType(chosenItem.WallpaperType);
                        var src = DesktopWallpaperResolver.ResolveActiveSource(chosenItem.ProjectJsonPath);
                        if (type == "image" && src?.DirectImagePath is { } imgPath)
                        {
                            QueueThemeCacheWrite(activeWallpaperKey, "image", imgPath, null, null,
                                artPalette, artFraming, draft.SourceWidth, draft.SourceHeight, draft.Aspect,
                                next.ThemeCacheLimitMb, displayTitle: chosenItem.DisplayName);
                        }
                        else if (draft.Png is { Length: > 0 })
                        {
                            string? srcFile = type == "video" ? src?.VideoPath : chosenItem.ProjectJsonPath;
                            QueueThemeCacheWrite(activeWallpaperKey, type == "other" ? "scene" : type, srcFile, null, draft.Png,
                                artPalette, artFraming, draft.SourceWidth, draft.SourceHeight, draft.Aspect,
                                next.ThemeCacheLimitMb, videoFramePercent: type == "video" ? form.VideoFramePercent : null,
                                displayTitle: chosenItem.DisplayName);
                        }
                    }

                    if (next.ThemeCacheLimitMb != original.ThemeCacheLimitMb)
                        ThemeCache.EnforceLimit(next.ThemeCacheLimitMb, themes.FollowedWallpaperKey);

                    if (editingFollowedWallpaper)
                    {
                        var disk = AppearanceSettings.Read(directory);
                        var toDisk = next with
                        {
                            Scene = disk.Scene, ArtworkId = disk.ArtworkId, ArtworkTint = disk.ArtworkTint,
                            ArtworkAccent = disk.ArtworkAccent,
                            ArtworkAspect = disk.ArtworkAspect, FocusX = disk.FocusX, FocusY = disk.FocusY,
                            Zoom = disk.Zoom, RailX = disk.RailX, RailY = disk.RailY, RailZoom = disk.RailZoom,
                            Shade = disk.Shade, Pattern = disk.Pattern, Texture = disk.Texture,
                            Mode = disk.Mode, Accent = disk.Accent, Background = disk.Background
                        };
                        toDisk.Save(directory);
                        themes.RecordPersisted(toDisk);
                        saved = true;
                        themeEdited = false;
                        if (next.LowMemory)
                        {
                            themes.Followed = null;
                            themes.FollowedWallpaperKey = null;
                            themes.Apply(toDisk);
                        }
                        else
                        {
                            if (form.VideoFrameChanged)
                                FollowedWallpaperSnapshotStore.Delete(directory);
                            themes.DesktopPalette = null;
                            themes.Apply(next);
                        }
                    }
                    else
                    {
                        var picture = themes.Draft ?? themes.Followed;
                        if (picture is not null && next.ArtworkId == picture.Id)
                            await picture.SaveAsync(directory, next, AppearanceSettings.Read(directory).ArtworkId);
                        else next.Save(directory);
                        themes.RecordPersisted(next);
                        saved = true;
                        themeEdited = edited;
                        themes.Followed = null;
                        themes.FollowedWallpaperKey = null;
                        if (!next.FollowWallpaper || !next.LowMemory) themes.DesktopPalette = null;
                        themes.Apply(next);
                    }
                    if (form.IconChanged)
                    {
                        App.Current.ApplyIcon(next.Icon);
                        BrandMark.Source = new BitmapImage
                        {
                            DecodePixelWidth = 96,
                            DecodePixelType = DecodePixelType.Physical,
                            UriSource = new Uri(App.BrandImagePath)
                        };
                        AppIconArtwork.Discard(original.Icon, directory);
                    }
                    UiSoundService.Shared.Play(UiSoundCue.Confirm);
                    return true;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (!saved) AppIconArtwork.Discard(staged, directory);
                    error.Text = UiText.Get("无法保存外观设置") + " · " + ex.Message;
                    error.Visibility = Visibility.Visible;
                    error.StartBringIntoView();
                    UiSoundService.Shared.Play(UiSoundCue.SoftBack);
                    return false;
                }
                finally { form.SetSaving(false); }
            }
            dialog.Closed += (_, _) => form.ReleasePreviews();
            await TryShowContentDialogAsync(dialog);
            openCacheManager = form.OpenCacheManagerAfterClose;
            filterCached = form.FilterCachedAfterClose;
        }
        finally
        {
            form?.DetachGlassSubscription();
            form?.ReleasePreviews();
            _editingAppearance = false;
            themes.Draft = null;
            if (!saved)
            {
                themes.Apply(original);
                UiSoundService.Shared.Play(UiSoundCue.SoftBack);
            }
            ResumeWallpaperFollow(saved, original, themeEdited);
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (!CanTouchUi || App.Current.IsExiting) return;
                _ = Task.Run(() =>
                {
                    if (!App.Current.IsExiting)
                        App.ReclaimMemory(compactLoh: true, trimWorkingSet: false);
                });
            });
        }

        if (openCacheManager)
            await ShowThemeCacheManagerDialogAsync();
        else if (filterCached)
            ActivateCachedWallpapersFilterInMainView();
    }

    private sealed partial class AppearanceEditor(StackPanel column, ContentDialog dialog, ThemeService themes, bool narrow)
    {
        private readonly StackPanel _performance = new() { Spacing = 10, Margin = new Thickness(0, 0, 12, 0), Visibility = Visibility.Collapsed };
        private readonly ScrollViewer _viewport = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        private Action? _syncScrollFade;

        internal void DetachGlassSubscription() => themes.Glass.Changed -= SyncGlassMessage;

        internal FrameworkElement Sections(double height, TextBlock error, bool showIcon)
        {
            var root = new StackPanel { Spacing = 11 };
            var tabs = new Grid { ColumnSpacing = 5, Width = column.Width, HorizontalAlignment = HorizontalAlignment.Left };
            var panels = new[] { column, _materials, _performance, _iconPage };
            var labels = narrow ? new[] { "外观", "材质", "性能", "图标" } : new[] { "主题与配色", "窗口材质", "轮播与性能", "应用图标" };
            var pages = new StackPanel { Padding = new Thickness(0, 0, 0, 8) };
            var buttons = new List<ToggleButton>();
            var bottomFadeBrush = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0),
                EndPoint = new Windows.Foundation.Point(0, 1)
            };
            bottomFadeBrush.GradientStops.Add(new GradientStop { Offset = 0.0 });
            bottomFadeBrush.GradientStops.Add(new GradientStop { Offset = 1.0 });
            var bottomFade = new Border
            {
                Height = 24,
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = bottomFadeBrush,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed
            };
            Color lastFadeBg = default;
            void UpdateScrollFade()
            {
                bool hasMore = _viewport.ScrollableHeight > 2 && _viewport.VerticalOffset < _viewport.ScrollableHeight - 2;
                if (hasMore)
                {
                    var bg = ThemeService.Brush("ContentDialogBackground").Color;
                    if (bg != lastFadeBg)
                    {
                        lastFadeBg = bg;
                        bottomFadeBrush.GradientStops[0].Color = Color.FromArgb(0, bg.R, bg.G, bg.B);
                        bottomFadeBrush.GradientStops[1].Color = Color.FromArgb(230, bg.R, bg.G, bg.B);
                    }
                }
                bottomFade.Visibility = hasMore ? Visibility.Visible : Visibility.Collapsed;
            }
            _syncScrollFade = UpdateScrollFade;
            void Select(int index)
            {
                for (int j = 0; j < panels.Length; j++)
                {
                    buttons[j].IsChecked = j == index;
                    panels[j].Visibility = j == index ? Visibility.Visible : Visibility.Collapsed;
                }
                _viewport.ChangeView(null, 0, null, true);
                if (index == 3) OpenIconPage();
                _viewport.DispatcherQueue?.TryEnqueue(UpdateScrollFade);
            }
            for (int i = 0; i < panels.Length; i++)
            {
                int index = i;
                tabs.ColumnDefinitions.Add(new ColumnDefinition());
                var tab = new ToggleButton { Content = UiText.Get(labels[i]), FontSize = narrow ? 12 : 14, MinWidth = 0, Padding = new Thickness(3, 5, 3, 5),
                    HorizontalAlignment = HorizontalAlignment.Stretch };
                tab.Click += (_, _) =>
                {
                    UiSoundService.Shared.Play(UiSoundCue.Tap);
                    Select(index);
                };
                Grid.SetColumn(tab, index);
                buttons.Add(tab);
                tabs.Children.Add(tab);
                panels[i].Width = column.Width;
                pages.Children.Add(panels[i]);
            }
            pages.Children.Add(error);
            _viewport.Height = Math.Min(height, 555);
            _viewport.Content = pages;
            _viewport.ViewChanged += (_, _) => UpdateScrollFade();
            _viewport.SizeChanged += (_, _) => UpdateScrollFade();
            pages.SizeChanged += (_, _) => UpdateScrollFade();
            var viewportHost = new Grid();
            viewportHost.Children.Add(_viewport);
            viewportHost.Children.Add(bottomFade);
            root.Children.Add(tabs);
            root.Children.Add(viewportHost);
            Select(showIcon ? 3 : 0);
            return root;
        }

        private readonly Dictionary<string, Button> _swatches = [];
        private readonly List<SceneBackdrop> _swatchPreviews = [];
        private readonly Border _accent = new(), _background = new();
        private readonly ToggleSwitch _limited = new(), _rotate = new(), _compact = new();
        private readonly ToggleSwitch _mature = new(), _unknown = new(), _showRail = new(), _smartFaceFraming = new();
        private readonly ComboBox _mode = new(), _interval = new(), _cacheLimit = new();
        private readonly Slider _ink = new() { Minimum = 0, Maximum = 100, StepFrequency = 5 };
        private readonly TextBlock _modeHint = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock _cacheSummary = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        private bool _syncing;
        private AppearanceSettings Current => themes.Current;

        internal void Build()
        {
            BuildMaterials();
            var tiles = new Grid { ColumnSpacing = 7, RowSpacing = 7 };
            var sheets = new Dictionary<string, BitmapImage>();
            for (int i = 0; i < 3; i++)
            {
                tiles.ColumnDefinitions.Add(new ColumnDefinition());
                tiles.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }
            int index = 0;
            foreach (var scene in SceneTheme.All)
            {
                var content = new Grid { CornerRadius = new CornerRadius(6), Background = new SolidColorBrush(ThemeService.Parse(scene.Night)) };
                if (scene.Atlas is { } atlas)
                {
                    if (!sheets.TryGetValue(atlas, out var sheet)) sheets[atlas] = sheet = SceneBackdrop.Load(atlas, 448);
                    var preview = new SceneBackdrop(true);
                    preview.Show(scene, thumbnail: sheet);
                    _swatchPreviews.Add(preview);
                    content.Children.Add(preview);
                }
                else
                {
                    content.Children.Add(new Border { Background = new SolidColorBrush(Microsoft.UI.Colors.White), HorizontalAlignment = HorizontalAlignment.Right, Width = narrow ? 30 : 60 });
                }
                content.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(183, 6, 12, 20)), VerticalAlignment = VerticalAlignment.Bottom, Padding = new Thickness(3),
                    Child = new TextBlock { Text = scene.Name, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
                        FontSize = 12, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap }
                });
                var button = new Button
                {
                    Padding = new Thickness(1), BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(9),
                    Content = content, Height = narrow ? 64 : 75, HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch
                };
                AutomationProperties.SetName(button, scene.Name);
                button.Click += (_, _) =>
                {
                    UiSoundService.Shared.Play(UiSoundCue.Tap);
                    Preview(Current with { Scene = scene.Id, Accent = null, Background = null });
                };
                Grid.SetRow(button, index / 3);
                Grid.SetColumn(button, index++ % 3);
                tiles.Children.Add(button);
                _swatches.Add(scene.Id, button);
            }
            column.Children.Add(tiles);
            _mode.ItemsSource = new[] { UiText.Get("跟随系统"), UiText.Get("浅色"), UiText.Get("深色") };
            _mode.SelectionChanged += (_, _) =>
            {
                if (_mode.SelectedIndex >= 0) Preview(Current with { Mode = (ThemePreference)_mode.SelectedIndex, Background = null });
            };
            var reset = new Button { Content = UiText.Get("恢复配色") };
            reset.Click += (_, _) =>
            {
                ColorsResetClicked = true;
                Preview(Current with { Accent = null, Background = null, Mode = ThemePreference.FollowSystem });
            };
            AddRow(_mode, reset);
            var accent = ColorButton(UiText.Get("主题色"), _accent, true);
            var background = ColorButton(UiText.Get("背景色"), _background, false);
            AddRow(accent, background);
            AddSwitch(_limited, UiText.Get("低占用模式"), value => Current with { LowMemory = value });
            _modeHint.Foreground = ThemeService.Brush("TextSecondaryBrush");
            _modeHint.Text = UiText.Get("关闭场景、纹理、封面轮播和过渡动画，缩小缩略图缓存。退出后恢复原设置。");
            _performance.Children.Add(_modeHint);
            _performance.Children.Add(new Border { Height = 1, Background = ThemeService.Brush("BorderBrush") });
            AddSwitch(_rotate, UiText.Get("文件夹封面轮播"), value => Current with { RotateCovers = value });
            int[] seconds = [5, 8, 12, 20, 30, 60, 120, Current.IntervalSeconds];
            seconds = seconds.Distinct().Order().ToArray();
            _interval.ItemsSource = seconds.Select(s => UiText.Format($"{s} 秒")).ToArray();
            _interval.SelectionChanged += (_, _) =>
            {
                if (_interval.SelectedIndex >= 0) Preview(Current with { IntervalSeconds = seconds[_interval.SelectedIndex] });
            };
            _syncing = true;
            _interval.SelectedIndex = Array.IndexOf(seconds, Current.IntervalSeconds);
            _syncing = false;
            _performance.Children.Add(Row(new TextBlock { Text = UiText.Get("轮换间隔") }, _interval));
            AddSwitch(_mature, UiText.Get("轮播允许限制级（R-18）"), value => Current with { RotateMature = value });
            AddSwitch(_unknown, UiText.Get("轮播允许分级未知"), value => Current with { RotateUnknown = value });
            _performance.Children.Add(new TextBlock
            {
                Text = UiText.Get("只轮播当前筛选内的壁纸。固定封面不参与轮播。"),
                TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = ThemeService.Brush("TextSecondaryBrush")
            });
            _performance.Children.Add(new Border { Height = 1, Background = ThemeService.Brush("BorderBrush") });
            BuildCardCustomization();
            _performance.Children.Add(new Border { Height = 1, Background = ThemeService.Brush("BorderBrush") });
            AddSwitch(_showRail, UiText.Get("显示左栏配图"), value => Current with { RailVisible = value });
            AddSwitch(_compact, UiText.Get("紧凑页眉"), value => Current with { CompactHeader = value });
            AddSwitch(_smartFaceFraming, UiText.Get("人脸自动取景（横幅与左栏）"), value => Current with { SmartFaceFraming = value });
            _performance.Children.Add(new TextBlock
            {
                Text = UiText.Get("首次生成主题缓存时用内置离线视觉模型定位动漫或真人面部，避免横幅与左栏切头；空闲自动释放内存。"),
                TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = ThemeService.Brush("TextSecondaryBrush")
            });

            BuildUiSounds();

            _performance.Children.Add(new Border { Height = 1, Background = ThemeService.Brush("BorderBrush") });
            _performance.Children.Add(new TextBlock
            {
                Text = UiText.Get("主题跟随缓存"),
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            });
            _cacheSummary.Foreground = ThemeService.Brush("TextSecondaryBrush");
            var cacheStore = (WallpaperThemeCacheStore)App.Current.Services.GetService(typeof(WallpaperThemeCacheStore))!;
            var overrideStore = (WallpaperThemeOverrideStore)App.Current.Services.GetService(typeof(WallpaperThemeOverrideStore))!;
            var cacheStats = cacheStore.GetStats();
            string cacheSizeText = WallArchivist.Classification.WallpaperDiskSize.FormatCompact(cacheStats.TotalImageBytes);
            _cacheSummary.Text = UiText.Format($"已缓存 {cacheStats.TotalEntries:N0} 张（图片占 {cacheSizeText}），已保留 {overrideStore.Count:N0} 张壁纸的手动取景/配色。");
            _performance.Children.Add(_cacheSummary);

            int[] cacheLimits = [100, 250, 500, 0];
            _cacheLimit.ItemsSource = new[] { "100 MB", "250 MB", "500 MB", UiText.Get("不限") };
            int limitIdx = Array.IndexOf(cacheLimits, Current.ThemeCacheLimitMb);
            _syncing = true;
            _cacheLimit.SelectedIndex = limitIdx >= 0 ? limitIdx : 1;
            _syncing = false;
            _cacheLimit.SelectionChanged += (_, _) =>
            {
                if (_cacheLimit.SelectedIndex >= 0 && _cacheLimit.SelectedIndex < cacheLimits.Length)
                    Preview(Current with { ThemeCacheLimitMb = cacheLimits[_cacheLimit.SelectedIndex] });
            };
            _performance.Children.Add(Row(new TextBlock { Text = UiText.Get("缓存容量上限"), VerticalAlignment = VerticalAlignment.Center }, _cacheLimit));

            var openCacheMgr = new Button { Content = UiText.Get("管理主题缓存…"), HorizontalAlignment = HorizontalAlignment.Stretch };
            openCacheMgr.Click += (_, _) =>
            {
                OpenCacheManagerAfterClose = true;
                dialog.Hide();
            };
            var viewCachedBtn = new Button { Content = UiText.Get("在主界面查看已缓存"), HorizontalAlignment = HorizontalAlignment.Stretch };
            viewCachedBtn.Click += (_, _) =>
            {
                FilterCachedAfterClose = true;
                dialog.Hide();
            };
            _performance.Children.Add(Row(openCacheMgr, viewCachedBtn));

            _ink.Header = UiText.Get("网点与颗粒强度");
            _ink.ValueChanged += (_, _) => Preview(Current with { Texture = (int)_ink.Value });
            column.Children.Add(_ink);
            Preview(Current);
        }

        internal void ReleasePreviews()
        {
            foreach (var preview in _swatchPreviews) preview.ClearResources();
            _swatchPreviews.Clear();
            _sample?.ClearResources();
        }

        private void Preview(AppearanceSettings next)
        {
            if (_syncing) return;
            _syncing = true;
            try
            {
                if (next != Current)
                {
                    if (!_inResetOverride && ResetOverrideRequested) ResetOverrideRequested = false;
                    themes.Apply(next);
                }
                dialog.RequestedTheme = themes.Mode;
                foreach (var (key, button) in _swatches)
                {
                    bool selected = key == Current.Scene;
                    button.BorderBrush = ThemeService.Brush(selected ? "PrimaryBrush" : "BorderBrush");
                    AutomationProperties.SetItemStatus(button, selected ? UiText.Get("已选择") : "");
                }
                _mode.SelectedIndex = Current.Background is null ? (int)Current.Mode :
                    (int)(themes.Mode == ElementTheme.Light ? ThemePreference.Light : ThemePreference.Dark);
                SyncPersonal();
                SyncMaterials();
                SyncUiSounds();
                _accent.Background = new SolidColorBrush(themes.AccentColor);
                _background.Background = new SolidColorBrush(themes.CanvasColor);
                _follow.IsOn = Current.FollowWallpaper;
                _limited.IsOn = Current.LowMemory;
                _rotate.IsOn = Current.RotateCovers;
                _rotate.IsEnabled = themes.Animations;
                _mature.IsOn = Current.RotateMature;
                _unknown.IsOn = Current.RotateUnknown;
                _unknown.IsEnabled = _mature.IsEnabled = _interval.IsEnabled = Current.CanRotate && themes.Animations;
                SyncCardCustomization();
                _showRail.IsOn = Current.RailVisible;
                _showRail.IsEnabled = themes.ShowScene;
                _compact.IsOn = Current.CompactHeader;
                _compact.IsEnabled = themes.ShowScene;
                _smartFaceFraming.IsOn = Current.SmartFaceFraming;
                _smartFaceFraming.IsEnabled = !Current.LowMemory;
                _ink.IsEnabled = themes.ShowScene && Current.Ink != "none";
                _ink.Value = Current.Texture;
                _syncScrollFade?.Invoke();
            }
            finally { _syncing = false; }
        }

        private Button ColorButton(string label, Border sample, bool accent)
        {
            sample.Width = sample.Height = 18;
            sample.CornerRadius = new CornerRadius(9);
            sample.BorderThickness = new Thickness(1);
            sample.BorderBrush = ThemeService.Brush("BorderBrush");
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            content.Children.Add(sample);
            content.Children.Add(new TextBlock { Text = label });
            var button = new Button { Content = content, HorizontalAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(button, label);
            button.Click += (_, _) =>
            {
                var picker = new ColorPicker { IsAlphaEnabled = false, Color = accent ? themes.AccentColor : themes.CanvasColor,
                    IsColorChannelTextInputVisible = false, IsColorSliderVisible = true, IsHexInputVisible = true, MaxWidth = narrow ? 250 : 300 };
                picker.ColorChanged += (_, args) =>
                {
                    var color = args.NewColor;
                    string value = $"{color.R:X2}{color.G:X2}{color.B:X2}";
                    Preview(accent ? Current with { Accent = value } : Current with { Background = value });
                };
                new Flyout { Content = new ScrollViewer { Content = picker, MaxHeight = 450 } }.ShowAt(button);
            };
            return button;
        }

        private Grid SwitchRow(ToggleSwitch toggle, string label, Func<bool, AppearanceSettings> change)
        {
            toggle.OffContent = toggle.OnContent = "";
            toggle.MinWidth = 0;
            toggle.Width = 54;
            AutomationProperties.SetName(toggle, label);
            toggle.Toggled += (_, _) =>
            {
                if (!_syncing) UiSoundService.Shared.Play(UiSoundCue.Tap);
                Preview(change(toggle.IsOn));
            };
            return Row(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }, toggle);
        }

        private void AddSwitch(ToggleSwitch toggle, string label, Func<bool, AppearanceSettings> change) =>
            _performance.Children.Add(SwitchRow(toggle, label, change));

        private void AddRow(FrameworkElement left, FrameworkElement right) => column.Children.Add(Row(left, right));

        private static Grid Row(FrameworkElement left, FrameworkElement right)
        {
            var line = new Grid { ColumnSpacing = 9 };
            line.ColumnDefinitions.Add(new ColumnDefinition());
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = right is ButtonBase && left is ButtonBase ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            left.VerticalAlignment = right.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(right, 1);
            line.Children.Add(left);
            line.Children.Add(right);
            return line;
        }
    }
}
