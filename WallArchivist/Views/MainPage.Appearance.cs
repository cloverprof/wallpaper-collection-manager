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
        try
        {
            if (ReferenceEquals(sender, AppearanceButton))
            {
                ShowThemePresetsQuickFlyout(AppearanceButton);
                return;
            }
            await EditAppearanceAsync();
        }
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
            form.OnPresetDeleted = id =>
            {
                if (original.ActivePresetId == id)
                    original = original with { ActivePresetId = null };
            };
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
                            Scene = disk.Scene, ActivePresetId = disk.ActivePresetId,
                            ArtworkId = disk.ArtworkId, ArtworkTint = disk.ArtworkTint,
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
                _performanceTabActive = index == 2;
                UpdateRotationPreviewTimer(_performanceTabActive);
                _viewport.ChangeView(null, 0, null, true);
                if (index == 3) OpenIconPage();
                _viewport.DispatcherQueue?.TryEnqueue(() => { if (_viewport.IsLoaded) UpdateScrollFade(); });
            }
            var segItemStyle = Application.Current.Resources.TryGetValue("GlassSegmentItemStyle", out var segObj) ? segObj as Style : null;
            for (int i = 0; i < panels.Length; i++)
            {
                int index = i;
                tabs.ColumnDefinitions.Add(new ColumnDefinition());
                var tab = new ToggleButton { Content = UiText.Get(labels[i]), FontSize = narrow ? 12 : 13, MinWidth = 0, Padding = new Thickness(4, 5, 4, 5),
                    HorizontalAlignment = HorizontalAlignment.Stretch };
                if (segItemStyle is not null) tab.Style = segItemStyle;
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
            var tabsTrack = new Border { Child = tabs };
            if (Application.Current.Resources.TryGetValue("GlassSegmentedTrackStyle", out var trackObj) && trackObj is Style trackStyle)
                tabsTrack.Style = trackStyle;
            root.Children.Add(tabsTrack);
            root.Children.Add(viewportHost);
            Select(showIcon ? 3 : 0);
            return root;
        }

        private readonly Border _accent = new(), _background = new();
        private readonly ToggleSwitch _limited = new(), _rotate = new(), _compact = new();
        private readonly ToggleSwitch _mature = new(), _unknown = new(), _showRail = new(), _smartFaceFraming = new();
        private readonly ComboBox _mode = new(), _interval = new(), _rotationPattern = new(), _transitionMs = new(), _cacheLimit = new();
        private readonly StackPanel _rotationSubControls = new() { Spacing = 8 };
        private readonly Border _rotationPreviewBox = new() { Width = 48, Height = 36, CornerRadius = new CornerRadius(5), Padding = new Thickness(4) };
        private readonly Border[] _rotationPreviewDots = new Border[12];
        private readonly SolidColorBrush _rotationPreviewAccent = new();
        private static readonly int[] PreviewGridIndices = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];
        private Grid? _rotationGroupHeader;
        private DispatcherTimer? _rotationPreviewTimer;
        private CoverRotationPattern? _rotationPreviewPattern;
        private int[] _rotationPreviewDotSteps = new int[12];
        private int _rotationPreviewTick;
        private int _rotationPreviewTotalSteps = 15;
        private bool _performanceTabActive;
        private bool _previewReleased;
        private readonly Slider _ink = new() { Minimum = 0, Maximum = 100, StepFrequency = 5 };
        private readonly TextBlock _modeHint = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock _cacheSummary = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        private bool _syncing;
        private AppearanceSettings Current => themes.Current;

        internal void Build()
        {
            BuildMaterials();
            BuildPresetStrip();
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
            _rotate.OffContent = _rotate.OnContent = "";
            _rotate.MinWidth = 0;
            _rotate.Width = 54;
            string rotateTitle = UiText.Get("文件夹封面轮换");
            AutomationProperties.SetName(_rotate, rotateTitle);
            _rotate.Toggled += (_, _) =>
            {
                if (_syncing) return;
                UiSoundService.Shared.Play(UiSoundCue.Tap);
                Preview(Current with { RotateCovers = _rotate.IsOn });
            };
            _rotationGroupHeader = Row(new TextBlock
            {
                Text = rotateTitle,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            }, _rotate);
            _performance.Children.Add(_rotationGroupHeader);

            int[] seconds = [5, 8, 12, 20, 30, 60, 120, Current.IntervalSeconds];
            seconds = seconds.Distinct().Order().ToArray();
            _interval.ItemsSource = seconds.Select(s => UiText.Format($"{s} 秒")).ToArray();
            _interval.SelectionChanged += (_, _) =>
            {
                if (!_syncing && _interval.SelectedIndex >= 0)
                    Preview(Current with { IntervalSeconds = seconds[_interval.SelectedIndex] });
            };
            _syncing = true;
            _interval.SelectedIndex = Array.IndexOf(seconds, Current.IntervalSeconds);
            _syncing = false;
            var intervalPanel = new StackPanel { Spacing = 2 };
            intervalPanel.Children.Add(Row(new TextBlock { Text = UiText.Get("轮换周期"), TextWrapping = TextWrapping.Wrap }, _interval));
            intervalPanel.Children.Add(new TextBlock
            {
                Text = UiText.Get("每个文件夹封面大约多久换一次"),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeService.Brush("TextSecondaryBrush")
            });
            _rotationSubControls.Children.Add(intervalPanel);

            CoverRotationPattern[] patterns =
            [
                CoverRotationPattern.Random,
                CoverRotationPattern.RowWave,
                CoverRotationPattern.ColumnWave,
                CoverRotationPattern.DiagonalWave,
                CoverRotationPattern.Sequential,
                CoverRotationPattern.Checkerboard
            ];
            _rotationPattern.ItemsSource = new[]
            {
                UiText.Get("随机"),
                UiText.Get("按行波浪"),
                UiText.Get("按列波浪"),
                UiText.Get("对角线波浪"),
                UiText.Get("逐个依次"),
                UiText.Get("棋盘交错")
            };
            _rotationPattern.SelectionChanged += (_, _) =>
            {
                if (!_syncing && _rotationPattern.SelectedIndex >= 0)
                    Preview(Current with { CoverRotationPattern = patterns[_rotationPattern.SelectedIndex] });
            };
            _syncing = true;
            _rotationPattern.SelectedIndex = Math.Max(0, Array.IndexOf(patterns, Current.CoverRotationPattern));
            _syncing = false;
            BuildRotationPreviewMatrix();
            if (narrow)
            {
                _rotationPattern.HorizontalAlignment = HorizontalAlignment.Stretch;
                _rotationSubControls.Children.Add(Row(new TextBlock { Text = UiText.Get("轮换方式"), TextWrapping = TextWrapping.Wrap }, _rotationPreviewBox));
                _rotationSubControls.Children.Add(_rotationPattern);
            }
            else
            {
                var patternRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
                patternRight.Children.Add(_rotationPattern);
                patternRight.Children.Add(_rotationPreviewBox);
                _rotationSubControls.Children.Add(Row(new TextBlock { Text = UiText.Get("轮换方式"), TextWrapping = TextWrapping.Wrap }, patternRight));
            }

            int[] transitionOptions = [.. CoverRotationScheduler.TransitionDurationPresetsMs, Current.CoverTransitionMs];
            transitionOptions = transitionOptions.Distinct().Order().ToArray();
            _transitionMs.ItemsSource = transitionOptions.Select(FormatTransitionLabel).ToArray();
            _transitionMs.SelectionChanged += (_, _) =>
            {
                if (!_syncing && _transitionMs.SelectedIndex >= 0)
                    Preview(Current with { CoverTransitionMs = transitionOptions[_transitionMs.SelectedIndex] });
            };
            _syncing = true;
            _transitionMs.SelectedIndex = Array.IndexOf(transitionOptions, Current.CoverTransitionMs);
            _syncing = false;
            _rotationSubControls.Children.Add(Row(new TextBlock { Text = UiText.Get("过渡时长"), TextWrapping = TextWrapping.Wrap }, _transitionMs));

            _rotationSubControls.Children.Add(SwitchRow(_mature, UiText.Get("封面轮换允许敏感分级（大尺度 / R-18）"), value => Current with { RotateMature = value }));
            _rotationSubControls.Children.Add(SwitchRow(_unknown, UiText.Get("封面轮换允许分级未知"), value => Current with { RotateUnknown = value }));
            _rotationSubControls.Children.Add(new TextBlock
            {
                Text = UiText.Get("仅轮换画廊文件夹封面缩略图，不影响桌面壁纸。固定封面不参与轮换。"),
                TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Foreground = ThemeService.Brush("TextSecondaryBrush")
            });
            _performance.Children.Add(_rotationSubControls);
            _performance.Children.Add(new TextBlock
            {
                Text = UiText.Get("低占用模式或关闭动画时自动暂停"),
                TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Foreground = ThemeService.Brush("TextSecondaryBrush")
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

        private static string FormatTransitionLabel(int ms) => ms switch
        {
            300 => UiText.Get("0.3 秒（利落）"),
            500 => UiText.Get("0.5 秒"),
            800 => UiText.Get("0.8 秒"),
            1000 => UiText.Get("1.0 秒"),
            1500 => UiText.Get("1.5 秒（舒缓）"),
            _ => $"{ms} ms"
        };

        private void BuildRotationPreviewMatrix()
        {
            _rotationPreviewBox.BorderThickness = new Thickness(1);
            _rotationPreviewBox.BorderBrush = ThemeService.Brush("BorderBrush");
            var grid = new Grid { RowSpacing = 3, ColumnSpacing = 4, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            for (int c = 0; c < 4; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
            for (int r = 0; r < 3; r++) grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(6) });
            for (int i = 0; i < 12; i++)
            {
                var dot = new Border
                {
                    Width = 6,
                    Height = 6,
                    CornerRadius = new CornerRadius(3),
                    Background = _rotationPreviewAccent,
                    Opacity = 0.20
                };
                Grid.SetRow(dot, i / 4);
                Grid.SetColumn(dot, i % 4);
                _rotationPreviewDots[i] = dot;
                grid.Children.Add(dot);
            }
            _rotationPreviewBox.Child = grid;
            RebuildRotationPreviewSchedule(Current.CoverRotationPattern);
        }

        private void RebuildRotationPreviewSchedule(CoverRotationPattern pattern)
        {
            _rotationPreviewPattern = pattern;
            _rotationPreviewTick = 0;
            const int previewIntervalSeconds = 5;
            const int totalSteps = 15; // 15 * 160ms = 2.4s loop
            _rotationPreviewTotalSteps = totalSteps;
            var delays = CoverRotationScheduler.ComputeCycleDelays(PreviewGridIndices, columns: 4, pattern, previewIntervalSeconds);
            double scale = (totalSteps - 2) / (double)(previewIntervalSeconds * 1000);
            for (int i = 0; i < delays.Length && i < _rotationPreviewDotSteps.Length; i++)
                _rotationPreviewDotSteps[i] = Math.Clamp((int)Math.Round(delays[i].DelayMs * scale), 0, totalSteps - 1);
            StepRotationPreviewDots(advance: false);
        }

        private void StepRotationPreviewDots(bool advance)
        {
            int total = Math.Max(1, _rotationPreviewTotalSteps);
            int phase = _rotationPreviewTick % total;
            for (int i = 0; i < _rotationPreviewDots.Length; i++)
            {
                int age = (phase - _rotationPreviewDotSteps[i] + total) % total;
                _rotationPreviewDots[i].Opacity = age switch
                {
                    0 => 1.0,
                    1 => 0.62,
                    2 => 0.34,
                    _ => 0.16
                };
            }
            if (advance) _rotationPreviewTick = (phase + 1) % total;
        }

        private void RotationPreviewTimer_Tick(object? sender, object e)
        {
            if (_previewReleased || !_performanceTabActive || !Current.CanRotate || !themes.Animations)
            {
                _rotationPreviewTimer?.Stop();
                return;
            }
            StepRotationPreviewDots(advance: true);
        }

        private void UpdateRotationPreviewTimer(bool tabVisible)
        {
            bool shouldRun = !_previewReleased && tabVisible && Current.CanRotate && themes.Animations;
            if (!shouldRun)
            {
                _rotationPreviewTimer?.Stop();
                for (int i = 0; i < _rotationPreviewDots.Length; i++)
                    if (_rotationPreviewDots[i] is not null) _rotationPreviewDots[i].Opacity = 0.22;
                return;
            }
            if (_rotationPreviewPattern != Current.CoverRotationPattern)
                RebuildRotationPreviewSchedule(Current.CoverRotationPattern);
            if (_rotationPreviewTimer is null)
            {
                _rotationPreviewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
                _rotationPreviewTimer.Tick += RotationPreviewTimer_Tick;
            }
            if (!_rotationPreviewTimer.IsEnabled)
                _rotationPreviewTimer.Start();
        }

        internal void ReleasePreviews()
        {
            _previewReleased = true;
            if (_rotationPreviewTimer is { } timer)
            {
                timer.Stop();
                timer.Tick -= RotationPreviewTimer_Tick;
                _rotationPreviewTimer = null;
            }
            ReleasePresetPreviews();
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
                SyncPresetStrip();
                _mode.SelectedIndex = Current.Background is null ? (int)Current.Mode :
                    (int)(themes.Mode == ElementTheme.Light ? ThemePreference.Light : ThemePreference.Dark);
                SyncPersonal();
                SyncMaterials();
                SyncUiSounds();
                if (_accent.Background is SolidColorBrush accentBg) accentBg.Color = themes.AccentColor;
                else _accent.Background = new SolidColorBrush(themes.AccentColor);
                if (_background.Background is SolidColorBrush canvasBg) canvasBg.Color = themes.CanvasColor;
                else _background.Background = new SolidColorBrush(themes.CanvasColor);
                _follow.IsOn = Current.FollowWallpaper;
                _limited.IsOn = Current.LowMemory;
                bool rotationEnvEnabled = !Current.LowMemory && themes.Animations;
                bool rotationActive = Current.CanRotate && themes.Animations;
                _rotate.IsOn = Current.RotateCovers;
                _rotate.IsEnabled = rotationEnvEnabled;
                if (_rotationGroupHeader is not null) _rotationGroupHeader.Opacity = rotationEnvEnabled ? 1.0 : 0.45;
                _mature.IsOn = Current.RotateMature;
                _unknown.IsOn = Current.RotateUnknown;
                _unknown.IsEnabled = _mature.IsEnabled = _interval.IsEnabled = _rotationPattern.IsEnabled = _transitionMs.IsEnabled = rotationActive;
                _rotationSubControls.Opacity = rotationActive ? 1.0 : 0.45;
                _rotationPreviewAccent.Color = themes.AccentColor;
                if (_rotationPreviewPattern != Current.CoverRotationPattern)
                    RebuildRotationPreviewSchedule(Current.CoverRotationPattern);
                UpdateRotationPreviewTimer(_performanceTabActive);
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
                UiFlyouts.Decorate(new Flyout { Content = new ScrollViewer { Content = picker, MaxHeight = 450 } }).ShowAt(button);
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
