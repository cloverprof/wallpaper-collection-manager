using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Controls;
using WallArchivist.Services;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    /// <summary>Live sidebar size (the backdrop spans the whole rail) used to lock the cropper's aspect.</summary>
    internal Windows.Foundation.Size RailCropSize => RailArt.ActualWidth >= 1 && RailArt.ActualHeight >= 1
        ? new(RailArt.ActualWidth, RailArt.ActualHeight)
        : new(Shell.OpenPaneLength, Math.Max(600, ActualHeight));

    /// <summary>Live top-banner artwork size; falls back to a typical masthead when the scene is hidden.</summary>
    internal Windows.Foundation.Size BannerCropSize => ArtHost.ActualWidth >= 1 && ArtHost.ActualHeight >= 1
        ? new(ArtHost.ActualWidth, ArtHost.ActualHeight)
        : new(Math.Max(640, Workspace.ActualWidth), 190);

    private async void ArtworkPreview_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is not Image image || App.Current.Services.GetService(typeof(IImageCacheService)) is not IImageCacheService cache)
            return;
        if (!CanTouchUi || args.NewValue is not WallpaperInfo wallpaper || string.IsNullOrWhiteSpace(wallpaper.PreviewPath))
        {
            image.Source = null;
            return;
        }
        var immediate = cache.GetThumbnail(wallpaper.PreviewPath);
        image.Source = immediate;
        if (immediate is null && System.IO.Path.GetExtension(wallpaper.PreviewPath).Equals(".gif", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var loaded = await cache.GetThumbnailAsync(wallpaper.PreviewPath);
                if (CanTouchUi && image.IsLoaded && ReferenceEquals(image.DataContext, wallpaper) && !cache.IsPaused)
                    image.Source = loaded;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Theme preview GIF load skipped: {ex.Message}");
            }
        }
    }

    private sealed partial class AppearanceEditor
    {
        private readonly StackPanel _personal = new() { Spacing = 8 };
        private readonly TextBlock _notice = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, LineHeight = 17, IsTextSelectionEnabled = true, Visibility = Visibility.Collapsed };
        private readonly Button _recall = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
        private SegmentedIconStrip? _targetStrip;
        private SegmentedIconStrip? _patternStrip;
        private SceneBackdrop? _sample;
        private bool _rail;
        private StudioScrubberBar? _shadeBar;
        private readonly Grid _framing = new() { CornerRadius = new CornerRadius(8) };
        private readonly TextBlock _frameLabel = new() { FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.White), Margin = new Thickness(12) };
        private readonly Border _frameVeil = new();
        private readonly Border _frameBlendVeil = new() { IsHitTestVisible = false };
        private LinearGradientBrush? _frameBlendBrush;
        private (bool Caption, byte R, byte G, byte B)? _frameBlendKey;
        private MainPage? _page;
        private double _railAspect = 187d / 820;
        private double _bannerAspect = ThemeVisualAnalyzer.TypicalBannerAspect;
        private CropFraming? _bannerAuto, _railAuto;
        /// <summary>Runs the dialog's save pipeline and closes it (wired by EditAppearanceAsync).</summary>
        internal Func<Task>? Commit { get; set; }
        internal bool BannerFramingIsAuto => _bannerAuto is { } a &&
            Current.FocusX == a.FocusX && Current.FocusY == a.FocusY && Current.Zoom == a.Zoom;
        internal bool RailFramingIsAuto => _railAuto is { } a &&
            Current.RailX == a.FocusX && Current.RailY == a.FocusY && Current.RailZoom == a.Zoom;
        private AppearanceSettings Frame => !_rail ? Current :
            Current with { FocusX = Current.RailX, FocusY = Current.RailY, Zoom = Current.RailZoom, Pattern = 0, Shade = 0 };

        private AppearanceSettings Framed(int x, int y, int zoom) => _rail
            ? Current with { RailX = x, RailY = y, RailZoom = zoom, RailVisible = true }
            : Current with { FocusX = x, FocusY = y, Zoom = zoom };

        private readonly List<(StudioScrubberBar Input, Func<AppearanceSettings, int> Read)> _controls = [];
        private bool _busy;
        private readonly TextBlock _sourceInfo = new() { FontSize = 12, LineHeight = 17, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        private readonly TextBlock _overrideStatus = new() { FontSize = 12, LineHeight = 17, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Visibility = Visibility.Collapsed };
        private readonly Button _nextFrame = new() { Content = UiText.Get("换一帧"), Visibility = Visibility.Collapsed };
        private readonly Button _resetWallpaperOverride = new() { Content = UiText.Get("重置此壁纸手动取景/配色"), HorizontalAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed };
        private WallpaperInfo? _chosen;
        private string? _followedWallpaperKey;
        private int _percent = 15;
        private bool _inResetOverride;
        private Microsoft.UI.Xaml.Media.Imaging.BitmapImage? _watchedSourceImage;
        private RoutedEventHandler? _sourceOpenedHandler;
        private ExceptionRoutedEventHandler? _sourceFailedHandler;
        internal WallpaperInfo? ChosenWallpaper => _chosen;
        internal AppearanceSettings OverrideBaseline { get; private set; } = new();
        internal WallpaperThemeOverride? ExistingOverride { get; private set; }
        internal int VideoFramePercent => _percent;
        internal bool VideoFrameChanged { get; private set; }
        internal bool ColorsResetClicked { get; private set; }
        internal bool ResetOverrideRequested { get; private set; }
        internal bool OpenCacheManagerAfterClose { get; private set; }
        internal bool FilterCachedAfterClose { get; private set; }
        internal string? ActiveWallpaperKey => !Current.Personal ? null
            : _chosen is not null ? WallpaperThemeKey.FromWallpaper(_chosen)
            : (themes.Draft is null && themes.Followed is { } f && Current.ArtworkId == f.Id ? _followedWallpaperKey : null);

        private ToggleTileCard? _follow;
        private static string Shortcut => UiText.Get("也可以在主界面右键单张壁纸，选「用作应用主题…」。");

        private static TextBlock Hint(string text) => new()
        {
            Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = ThemeService.Brush("TextSecondaryBrush")
        };

        internal void BuildPersonal(MainPage page)
        {
            _page = page;
            var railSize = page.RailCropSize;
            _railAspect = railSize.Width / railSize.Height;
            var bannerSize = page.BannerCropSize;
            _bannerAspect = bannerSize.Width >= 1 && bannerSize.Height >= 1
                ? bannerSize.Width / bannerSize.Height
                : ThemeVisualAnalyzer.TypicalBannerAspect;
            _followedWallpaperKey = themes.Followed is not null && Current.Personal && Current.ArtworkId == themes.Followed.Id
                ? themes.FollowedWallpaperKey : null;
            OverrideBaseline = Current;
            var overridesStore = (WallpaperThemeOverrideStore)App.Current.Services.GetService(typeof(WallpaperThemeOverrideStore))!;
            ExistingOverride = _followedWallpaperKey is not null ? overridesStore.Get(_followedWallpaperKey) : null;
            if (ExistingOverride?.VideoFramePercent is { } savedPct) _percent = savedPct;

            var library = new Button { Content = UiText.Get("从壁纸库选"), HorizontalAlignment = HorizontalAlignment.Stretch };
            var file = new Button { Content = UiText.Get("本地图片…"), HorizontalAlignment = HorizontalAlignment.Stretch };
            file.Click += async (_, _) => await LoadImageAsync(null);
            library.Click += (_, _) => ShowLibrary(page, library);
            ToolTipService.SetToolTip(library, Shortcut);
            AutomationProperties.SetHelpText(library, Shortcut);
            _recall.Content = UiText.Get("使用上次的自选壁纸");
            _recall.Click += (_, _) => Preview(Current with { Scene = SceneTheme.CustomId, Background = null, Accent = null });
            _notice.Foreground = ThemeService.Brush("ErrorBrush");
            var choices = new Grid { ColumnSpacing = 9 };
            choices.ColumnDefinitions.Add(new ColumnDefinition());
            choices.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(file, 1);
            choices.Children.Add(library);
            choices.Children.Add(file);
            var source = new StackPanel { Spacing = 6 };
            _follow = CreateToggleTile(UiText.Get("主题跟随桌面壁纸"), defaultValue: true, initialValue: Current.FollowWallpaper,
                value => Current with { FollowWallpaper = value }, spanTwoColumns: true);
            string how = UiText.Get("切换壁纸时更新横幅、左栏和配色。需在 WE 开启「覆盖壁纸图像」。");
            AutomationProperties.SetHelpText(_follow, how);
            source.Children.Add(BuildToggleGrid(_follow));
            source.Children.Add(Hint(how));
            choices.Margin = new Thickness(0, 4, 0, 0);
            source.Children.Add(choices);
            source.Children.Add(Hint(Shortcut));
            column.Children.Insert(0, source);
            column.Children.Insert(1, _notice);
            column.Children.Insert(2, _recall);
            column.Children.Insert(3, _personal);
            Typography.SetNumeralAlignment(_sourceInfo, FontNumeralAlignment.Tabular);
            _targetStrip = new SegmentedIconStrip(
                [
                    new(UiText.Get("顶部横幅")),
                    new(UiText.Get("左栏配图"))
                ],
                0,
                _glassBrushes,
                $"{UiText.Get("顶部横幅")} / {UiText.Get("左栏配图")}");
            _sample = new SceneBackdrop();
            _framing.Background = ThemeService.Brush("SideBrush");
            _framing.Children.Add(_sample);
            _framing.Children.Add(_frameVeil);
            _framing.Children.Add(_frameBlendVeil);
            _framing.Children.Add(_frameLabel);
            EnableFraming(_framing);
            void Target(bool rail)
            {
                _rail = rail;
                if (_targetStrip is not null) _targetStrip.SelectedIndex = rail ? 1 : 0;
                double previewWidth = double.IsFinite(column.Width) && column.Width > 0 ? column.Width : (narrow ? 280 : 426);
                double bannerHeight = Math.Clamp(
                    previewWidth / Math.Clamp(_bannerAspect, 2.5, 11.0),
                    44,
                    narrow ? 92 : 112);
                _framing.Height = rail ? (narrow ? 190 : 236) : bannerHeight;
                // The sidebar artwork spans the whole rail now, so the preview keeps the live rail aspect.
                _framing.Width = rail ? Math.Max(36, _framing.Height * _railAspect) : double.NaN;
                _frameLabel.Text = rail ? UiText.Get("设置") : UiText.Get("壁纸库");
                _frameLabel.FontSize = rail ? 11 : Math.Clamp(bannerHeight * 0.24, 13, 18);
                _frameLabel.Margin = rail ? new Thickness(6) : new Thickness(12, 0, 12, Math.Round(bannerHeight * 0.16));
                _frameLabel.Foreground = rail ? ThemeService.Brush("TextPrimaryBrush") : new SolidColorBrush(Microsoft.UI.Colors.White);
                _frameLabel.VerticalAlignment = rail ? VerticalAlignment.Bottom : VerticalAlignment.Center;
                var shade = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = rail ? new(0, 1) : new(.76, 0) };
                if (rail)
                {
                    var tint = themes.CanvasColor;
                    foreach (var (offset, alpha) in RailBackdrop.ScrimProfile(themes.Mode == ElementTheme.Light,
                        RailBackdrop.ArtworkLuma(Current.ArtworkTint), themes.Translucent))
                        shade.GradientStops.Add(new GradientStop
                        {
                            Offset = offset, Color = Windows.UI.Color.FromArgb((byte)Math.Round(alpha * 255), tint.R, tint.G, tint.B)
                        });
                }
                else
                {
                    shade.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(180, 5, 10, 18) });
                    shade.GradientStops.Add(new GradientStop { Color = Microsoft.UI.Colors.Transparent, Offset = 1 });
                }
                _frameVeil.Background = shade;
                SyncBannerBlendPreview();
                Preview(Current);
            }
            _targetStrip.SelectionChanged += index =>
            {
                UiSoundService.Shared.Play(UiSoundCue.Tap);
                Target(index == 1);
            };
            _personal.Children.Add(_targetStrip);
            _personal.Children.Add(_framing);
            var cropLabel = UiText.Get("调整取景 / 自定义裁剪…");
            var crop = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Style = (Style)Application.Current.Resources["GlassPrimaryButtonStyle"],
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 8,
                    Children = { new FontIcon { Glyph = "\uE7A8", FontSize = 14 }, new TextBlock { Text = cropLabel } }
                }
            };
            string cropHelp = UiText.Get("在完整原图上分别框选侧栏背景与顶栏横幅，实时预览可读性。");
            AutomationProperties.SetName(crop, cropLabel);
            AutomationProperties.SetHelpText(crop, cropHelp);
            ToolTipService.SetToolTip(crop, cropHelp);
            crop.Click += async (_, _) => await OpenCropperAsync();
            _personal.Children.Add(crop);
            var help = new TextBlock
            {
                Text = UiText.Get("拖动小预览微调、滚轮缩放；或打开大窗口在完整原图上精确裁剪。保存静态图和配色，低占用时只用配色。"),
                TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = ThemeService.Brush("TextSecondaryBrush")
            };
            _personal.Children.Add(Row(_sourceInfo, _nextFrame));
            _nextFrame.Click += async (_, _) => { if (_chosen is { } item) await LoadImageAsync(item, true); };
            _personal.Children.Add(help);
            _shadeBar = AddControl(UiText.Get("压暗背景"), 0, 80, 12, p => p.Shade, v => Current with { Shade = v }, StudioRamp.Dim);
            _patternStrip = new SegmentedIconStrip(
                [
                    new(UiText.Get("原图")),
                    new(UiText.Get("胶片颗粒")),
                    new(UiText.Get("斜向网点")),
                    new(UiText.Get("黑点与青雾"))
                ],
                Math.Clamp(Current.Pattern, 0, 3),
                _glassBrushes,
                UiText.Get("画面质感"));
            _patternStrip.SelectionChanged += index =>
            {
                UiSoundService.Shared.Play(UiSoundCue.Tap);
                Preview(Current with { Pattern = index });
            };
            var reset = new Button { Content = UiText.Get("重置取景"), HorizontalAlignment = HorizontalAlignment.Stretch };
            reset.Click += (_, _) => Preview(_rail ? Framed(50, 50, 100) : Current with { Zoom = 100, FocusX = 50, FocusY = 50, Shade = 12, Pattern = 1 });
            _personal.Children.Add(_patternStrip);
            _personal.Children.Add(reset);
            _overrideStatus.Foreground = ThemeService.Brush("TextSecondaryBrush");
            _personal.Children.Add(_overrideStatus);
            _resetWallpaperOverride.Click += (_, _) =>
            {
                _inResetOverride = true;
                try
                {
                    ResetOverrideRequested = true;
                    ExistingOverride = null;
                    VideoFrameChanged = false;
                    ColorsResetClicked = false;
                    var autoFraming = (themes.Draft ?? themes.Followed)?.Framing ?? ThemeFraming.Default;
                    var persisted = themes.Persisted;
                    Preview(Current with
                    {
                        FocusX = autoFraming.FocusX,
                        FocusY = autoFraming.FocusY,
                        Zoom = autoFraming.Zoom,
                        RailX = autoFraming.RailX,
                        RailY = autoFraming.RailY,
                        RailZoom = autoFraming.RailZoom,
                        Accent = null,
                        Background = null,
                        Mode = persisted.Mode,
                        Shade = persisted.Shade,
                        Pattern = persisted.Pattern,
                        Texture = persisted.Texture
                    });
                }
                finally { _inResetOverride = false; }
            };
            _personal.Children.Add(_resetWallpaperOverride);
            dialog.Closing += (_, args) => args.Cancel = _busy;
            dialog.Closed += (_, _) => DetachSourceImageWatch();
            Target(false);
        }

        private void DetachSourceImageWatch()
        {
            if (_watchedSourceImage is { } image)
            {
                if (_sourceOpenedHandler is not null) image.ImageOpened -= _sourceOpenedHandler;
                if (_sourceFailedHandler is not null) image.ImageFailed -= _sourceFailedHandler;
                _watchedSourceImage = null;
                _sourceOpenedHandler = null;
                _sourceFailedHandler = null;
            }
        }

        private void EnableFraming(Grid preview)
        {
            uint? pointer = null;
            Windows.Foundation.Point origin = default;
            int startX = 0, startY = 0;
            (double Width, double Height) Size(int zoom)
            {
                double width = Math.Max(preview.ActualWidth, preview.ActualHeight * Current.ArtworkAspect) * zoom / 100d;
                return (width, width / Current.ArtworkAspect);
            }
            static int Focus(double origin, double offset, double excess) => excess <= .1
                ? 50 : Math.Clamp((int)Math.Round(origin - 100 * offset / excess), 0, 100);
            preview.PointerPressed += (_, e) =>
            {
                var point = e.GetCurrentPoint(preview);
                if (pointer.HasValue || !point.Properties.IsLeftButtonPressed || !preview.CapturePointer(e.Pointer)) return;
                pointer = e.Pointer.PointerId;
                origin = point.Position;
                (startX, startY) = (Frame.FocusX, Frame.FocusY);
                e.Handled = true;
            };
            preview.PointerMoved += (_, e) =>
            {
                if (pointer != e.Pointer.PointerId) return;
                var pos = e.GetCurrentPoint(preview).Position;
                var size = Size(Frame.Zoom);
                Preview(Framed(Focus(startX, pos.X - origin.X, size.Width - preview.ActualWidth),
                    Focus(startY, pos.Y - origin.Y, size.Height - preview.ActualHeight), Frame.Zoom));
                e.Handled = true;
            };
            preview.PointerReleased += (_, e) =>
            {
                if (pointer == e.Pointer.PointerId) preview.ReleasePointerCapture(e.Pointer);
            };
            preview.PointerCaptureLost += (_, _) => pointer = null;
            preview.PointerWheelChanged += (_, e) =>
            {
                var point = e.GetCurrentPoint(preview);
                int zoom = Math.Clamp(Frame.Zoom + Math.Sign(point.Properties.MouseWheelDelta) * 8, 100, 250);
                if (zoom == Frame.Zoom) return;
                var before = Size(Frame.Zoom);
                var after = Size(zoom);
                double factor = (double)zoom / Frame.Zoom;
                int Center(int old, double mouse, double viewport, double from, double to)
                {
                    double next = (mouse + (from - viewport) * old / 100) * factor - mouse;
                    return Focus(0, -next, to - viewport);
                }
                Preview(Framed(Center(Frame.FocusX, point.Position.X, preview.ActualWidth, before.Width, after.Width),
                    Center(Frame.FocusY, point.Position.Y, preview.ActualHeight, before.Height, after.Height), zoom));
                e.Handled = true;
            };
        }

        private StudioScrubberBar AddControl(
            string label,
            int min,
            int max,
            int defaultValue,
            Func<AppearanceSettings, int> read,
            Func<int, AppearanceSettings> apply,
            StudioRamp ramp = StudioRamp.Fill)
        {
            var bar = new StudioScrubberBar(
                label,
                min,
                max,
                1,
                defaultValue,
                v => $"{(int)Math.Round(v)}%",
                ramp,
                brushes: _glassBrushes);
            bar.Edited += (v, _) => Preview(apply((int)Math.Round(v)));
            _controls.Add((bar, read));
            _personal.Children.Add(bar);
            return bar;
        }

        private void SyncBannerBlendPreview()
        {
            if (_rail || !themes.Translucent)
            {
                _frameBlendVeil.Background = null;
                _frameBlendVeil.Visibility = Visibility.Collapsed;
                return;
            }
            bool caption = App.Current.MainWindow.ExtendsContentIntoTitleBar;
            var tint = themes.CanvasColor;
            var key = (caption, tint.R, tint.G, tint.B);
            if (_frameBlendBrush is null || _frameBlendKey != key)
            {
                var stops = caption ? BannerBlendCaptionStops : BannerBlendStandardStops;
                _frameBlendBrush ??= new LinearGradientBrush { StartPoint = new(0.5, 0), EndPoint = new(0.5, 1) };
                if (_frameBlendBrush.GradientStops.Count != stops.Length)
                {
                    _frameBlendBrush.GradientStops.Clear();
                    for (int i = 0; i < stops.Length; i++)
                        _frameBlendBrush.GradientStops.Add(new GradientStop());
                }
                for (int i = 0; i < stops.Length; i++)
                {
                    var stop = _frameBlendBrush.GradientStops[i];
                    stop.Offset = stops[i].Position;
                    stop.Color = Windows.UI.Color.FromArgb((byte)(255 - stops[i].Alpha), tint.R, tint.G, tint.B);
                }
                _frameBlendKey = key;
            }
            if (!ReferenceEquals(_frameBlendVeil.Background, _frameBlendBrush))
                _frameBlendVeil.Background = _frameBlendBrush;
            _frameBlendVeil.Visibility = Visibility.Visible;
        }

        private void SyncPersonal()
        {
            if (_sample is null) return;
            _recall.Visibility = !Current.Personal && Current.ArtworkId is not null ? Visibility.Visible : Visibility.Collapsed;
            _personal.Visibility = Current.Personal ? Visibility.Visible : Visibility.Collapsed;
            if (Current.Personal && Current.ArtworkId is { } id)
            {
                var source = themes.Artwork(id);
                _sample.Show(Current.Theme, Current.Texture, source, Frame);
                SyncBannerBlendPreview();
                if (_sourceInfo.Text.Length == 0)
                {
                    void Label()
                    {
                        if (Current.ArtworkId == id)
                            _sourceInfo.Text = UiText.Get("已保存的静态画面") + $" · {source.PixelWidth} × {source.PixelHeight}";
                    }
                    _sourceInfo.Text = UiText.Get("已保存的静态画面");
                    if (source.PixelWidth > 0) Label();
                    else
                    {
                        DetachSourceImageWatch();
                        _watchedSourceImage = source;
                        _sourceOpenedHandler = (_, _) =>
                        {
                            DetachSourceImageWatch();
                            Label();
                        };
                        _sourceFailedHandler = (_, _) => DetachSourceImageWatch();
                        source.ImageOpened += _sourceOpenedHandler;
                        source.ImageFailed += _sourceFailedHandler;
                    }
                }
                foreach (var (input, read) in _controls) input.Value = read(Frame);
                if (_shadeBar is not null) _shadeBar.Visibility = _rail ? Visibility.Collapsed : Visibility.Visible;
                if (_patternStrip is not null)
                {
                    _patternStrip.Visibility = _rail ? Visibility.Collapsed : Visibility.Visible;
                    _patternStrip.SelectedIndex = Current.Pattern;
                }
                string? activeKey = ActiveWallpaperKey;
                bool hasUnsavedOverrideEdit = activeKey is not null &&
                    (Current.FocusX != OverrideBaseline.FocusX || Current.FocusY != OverrideBaseline.FocusY || Current.Zoom != OverrideBaseline.Zoom ||
                     Current.RailX != OverrideBaseline.RailX || Current.RailY != OverrideBaseline.RailY || Current.RailZoom != OverrideBaseline.RailZoom ||
                     Current.Accent != OverrideBaseline.Accent || Current.Background != OverrideBaseline.Background ||
                     Current.Shade != OverrideBaseline.Shade || Current.Pattern != OverrideBaseline.Pattern || Current.Texture != OverrideBaseline.Texture ||
                     VideoFrameChanged);
                bool showOverrideReset = activeKey is not null && (ExistingOverride is not null || hasUnsavedOverrideEdit || ResetOverrideRequested);
                _resetWallpaperOverride.Visibility = showOverrideReset ? Visibility.Visible : Visibility.Collapsed;
                _resetWallpaperOverride.IsEnabled = !ResetOverrideRequested;
                if (ResetOverrideRequested)
                {
                    _overrideStatus.Text = UiText.Get("已恢复此壁纸自动取景与配色，点击「保存」生效。");
                    _overrideStatus.Visibility = Visibility.Visible;
                }
                else if (ExistingOverride is not null)
                {
                    _overrideStatus.Text = UiText.Get("此壁纸已保存手动取景/配色，切换后再次切回自动恢复。");
                    _overrideStatus.Visibility = Visibility.Visible;
                }
                else
                {
                    _overrideStatus.Visibility = Visibility.Collapsed;
                }
            }
            else
            {
                DetachSourceImageWatch();
                _sample.Show(null);
                _resetWallpaperOverride.Visibility = Visibility.Collapsed;
                _overrideStatus.Visibility = Visibility.Collapsed;
            }
        }

        internal async Task LoadImageAsync(WallpaperInfo? item, bool advance = false)
        {
            if (_busy) return;
            _busy = true;
            dialog.IsPrimaryButtonEnabled = false;
            _notice.Visibility = Visibility.Collapsed;
            try
            {
                column.IsHitTestVisible = false;
                ThemeArtwork? imported = null;
                bool video = string.Equals(item?.WallpaperType, "video", StringComparison.OrdinalIgnoreCase);
                string? itemKey = item is not null ? WallpaperThemeKey.FromWallpaper(item) : null;
                var overridesStore = (WallpaperThemeOverrideStore)App.Current.Services.GetService(typeof(WallpaperThemeOverrideStore))!;
                var cacheStore = (WallpaperThemeCacheStore)App.Current.Services.GetService(typeof(WallpaperThemeCacheStore))!;
                var savedOverride = !advance && itemKey is not null ? overridesStore.Get(itemKey) : null;
                int percent = advance ? (_percent + 20) % 100 : (savedOverride?.VideoFramePercent ?? 15);
                bool loadedFromCache = false;
                if (item is null)
                {
                    var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
                    foreach (var ext in new[] { ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".jfif", ".tif", ".tiff" })
                        picker.FileTypeFilter.Add(ext);
                    InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Current.MainWindow));
                    if (await picker.PickSingleFileAsync() is not { } file) return;
                    imported = await ThemeArtwork.ImportAsync(file.Path, Current.SmartFaceFraming);
                }
                else
                {
                    if (!advance && itemKey is not null)
                    {
                        var src = await Task.Run(() => DesktopWallpaperResolver.ResolveActiveSource(item.ProjectJsonPath));
                        if (cacheStore.TryGetValid(itemKey, src, video ? percent : null, out var cachedEntry, out var cachedImgPath))
                        {
                            string? loadPath = cachedImgPath ?? src?.DirectImagePath ?? cachedEntry.SourceFilePath;
                            if (!string.IsNullOrWhiteSpace(loadPath))
                            {
                                try
                                {
                                    imported = await ThemeArtwork.ImportFromCachedMetadataAsync(
                                        loadPath, cachedEntry.Palette, cachedEntry.Framing, cachedEntry.Aspect,
                                        cachedEntry.Width, cachedEntry.Height);
                                    cacheStore.Touch(itemKey);
                                    loadedFromCache = true;
                                }
                                catch (Exception ex) when (ex is not OutOfMemoryException)
                                {
                                    System.Diagnostics.Debug.WriteLine($"PersonalTheme cache fallback: {ex.Message}");
                                }
                            }
                        }
                    }

                    if (imported is null)
                    {
                        _notice.Text = video ? UiText.Get("正在从原视频提取画面…") : UiText.Get("正在用 Wallpaper Engine 渲染画面，可能有声音…");
                        _notice.Foreground = ThemeService.Brush("PrimaryBrush");
                        _notice.Visibility = Visibility.Visible;
                        var service = (IWallpaperService?)App.Current.Services.GetService(typeof(IWallpaperService));
                        imported = await WallpaperFrameSource.ReadAsync(item, percent, service?.GetWallpaperEnginePath(), Current.SmartFaceFraming);
                        _notice.Visibility = Visibility.Collapsed;
                    }
                }
                _percent = percent;
                _chosen = item;
                if (!advance)
                {
                    ExistingOverride = savedOverride;
                    ResetOverrideRequested = false;
                    ColorsResetClicked = false;
                    VideoFrameChanged = false;
                }
                else
                {
                    VideoFrameChanged = true;
                    ResetOverrideRequested = false;
                }
                _sourceInfo.Text = (loadedFromCache ? UiText.Get("已命中主题缓存")
                    : imported.FromEngine ? UiText.Get("引擎渲染")
                    : video ? UiText.Get("原视频截帧") : UiText.Get("本地原图")) +
                    $" · {imported.Image.PixelWidth} × {imported.Image.PixelHeight}";
                _nextFrame.Visibility = item is null ? Visibility.Collapsed : Visibility.Visible;
                themes.Draft = imported;
                var framing = imported.Framing ?? ThemeFraming.Default;
                var persisted = themes.Persisted;
                var autoState = Current with
                {
                    Scene = SceneTheme.CustomId,
                    ArtworkId = imported.Id,
                    ArtworkTint = imported.Tint,
                    ArtworkAccent = imported.Palette?.AccentHex,
                    ArtworkAspect = imported.Aspect,
                    Accent = null,
                    Background = null,
                    Mode = persisted.Mode,
                    Shade = persisted.Shade,
                    Pattern = persisted.Pattern,
                    Texture = persisted.Texture,
                    FocusX = framing.FocusX,
                    FocusY = framing.FocusY,
                    Zoom = framing.Zoom,
                    RailX = framing.RailX,
                    RailY = framing.RailY,
                    RailZoom = framing.RailZoom
                };
                if (!advance)
                {
                    OverrideBaseline = autoState;
                    var initialPreview = savedOverride is not null ? savedOverride.ApplyTo(autoState, framing) : autoState;
                    Preview(initialPreview);
                }
                else
                {
                    Preview(Current with
                    {
                        Scene = SceneTheme.CustomId,
                        ArtworkId = imported.Id,
                        ArtworkTint = imported.Tint,
                        ArtworkAccent = imported.Palette?.AccentHex,
                        ArtworkAspect = imported.Aspect
                    });
                }
                _tabScrollOffsets[0] = 0;
                _viewport.ChangeView(null, 0, null, true);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine(error);
                _notice.Foreground = ThemeService.Brush("ErrorBrush");
                _notice.Text = item is null ? UiText.Get("无法读取本地图片，请换一张图片。")
                    : UiText.Get("未能提取本体。请确认已下载并启动 Wallpaper Engine，或选择本地原图。");
                _notice.Visibility = Visibility.Visible;
            }
            finally { _busy = false; column.IsHitTestVisible = true; dialog.IsPrimaryButtonEnabled = true; }
        }

        private void ShowLibrary(MainPage page, Button anchor)
        {
            var choices = page.ViewModel.Wallpapers.Where(w => !string.IsNullOrWhiteSpace(w.ProjectJsonPath)
                && !string.Equals(w.WallpaperType, "preset", StringComparison.OrdinalIgnoreCase)).ToArray();
            var flyout = UiFlyouts.Decorate(new Flyout());
            var search = new TextBox { PlaceholderText = UiText.Get("在当前结果中搜索壁纸") };
            var empty = new TextBlock { Text = UiText.Get("当前范围没有可提取的壁纸"), TextWrapping = TextWrapping.Wrap };
            var list = new ListView
            {
                ItemsSource = choices, MaxHeight = Math.Clamp(page.ActualHeight - 305, 130, 326),
                ItemTemplate = (DataTemplate)page.Resources["ThemeWallpaperRow"],
                IsItemClickEnabled = true, SelectionMode = ListViewSelectionMode.None
            };
            void Filter()
            {
                string q = search.Text.Trim();
                list.ItemsSource = q.Length == 0 ? choices : choices.Where(w =>
                    w.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    w.OriginalDisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    w.WorkshopId?.Contains(q, StringComparison.OrdinalIgnoreCase) == true).ToArray();
                empty.Visibility = list.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            search.TextChanged += (_, _) => Filter();
            Filter();
            list.ItemClick += async (_, args) =>
            {
                if (args.ClickedItem is not WallpaperInfo wallpaper) return;
                flyout.Hide();
                await LoadImageAsync(wallpaper);
            };
            var stack = new StackPanel { Width = narrow ? Math.Max(185, column.Width - 20) : 362, Spacing = 8 };
            stack.Children.Add(new TextBlock
            {
                Text = Shortcut, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            stack.Children.Add(Hint(UiText.Get("从壁纸本体提取高清画面。场景和网页会短暂运行，可能有声音。")));
            stack.Children.Add(search);
            stack.Children.Add(list);
            stack.Children.Add(empty);
            flyout.Content = stack;
            flyout.ShowAt(anchor);
        }

        /// <summary>
        /// Opens the large visual cropper on the full artwork. Apply & save writes the new banner and
        /// sidebar framing to the live theme, then commits the dialog (appearance.json + Layer A override).
        /// </summary>
        internal async Task<bool> OpenCropperAsync()
        {
            if (_busy || _page is null || !Current.Personal || Current.ArtworkId is not { } id) return false;
            _busy = true;
            dialog.IsPrimaryButtonEnabled = false;
            ThemeCropResult? result = null;
            try
            {
                var art = themes.Draft?.Id == id ? themes.Draft : themes.Followed?.Id == id ? themes.Followed : null;
                var auto = art?.Framing ?? ThemeFraming.Default;
                var image = themes.Artwork(id);
                int width = art is { SourceWidth: > 0 } ? art.SourceWidth : image.PixelWidth;
                int height = art is { SourceHeight: > 0 } ? art.SourceHeight : image.PixelHeight;
                string? label = _chosen?.DisplayName ?? (_followedWallpaperKey is not null ? UiText.Get("当前桌面壁纸") : null);
                var request = new ThemeCropRequest(image, Current.ArtworkAspect, width, height,
                    _page.RailCropSize, _page.BannerCropSize,
                    new CropFraming(Current.FocusX, Current.FocusY, Current.Zoom),
                    new CropFraming(Current.RailX, Current.RailY, Current.RailZoom),
                    new CropFraming(auto.FocusX, auto.FocusY, auto.Zoom),
                    new CropFraming(auto.RailX, auto.RailY, auto.RailZoom),
                    _rail, Current.ArtworkTint, label);
                result = await new ThemeCropperDialog(request).ShowAsync();
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Theme cropper failed: {error}");
                _notice.Foreground = ThemeService.Brush("ErrorBrush");
                _notice.Text = UiText.Get("无法打开裁剪窗口") + " · " + error.Message;
                _notice.Visibility = Visibility.Visible;
            }
            finally
            {
                _busy = false;
                dialog.IsPrimaryButtonEnabled = true;
            }
            if (result is null) return false;
            _bannerAuto = result.BannerIsAuto ? result.Banner : null;
            _railAuto = result.RailIsAuto ? result.Rail : null;
            Preview(Current with
            {
                FocusX = result.Banner.FocusX, FocusY = result.Banner.FocusY, Zoom = result.Banner.Zoom,
                RailX = result.Rail.FocusX, RailY = result.Rail.FocusY, RailZoom = result.Rail.Zoom, RailVisible = true
            });
            if (Commit is { } commit) await commit();
            return true;
        }
    }
}
