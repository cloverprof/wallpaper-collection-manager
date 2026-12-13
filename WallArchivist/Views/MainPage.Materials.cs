using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private readonly List<(CompositionVisualSurface Surface, CompositionSurfaceBrush Brush, SpriteVisual Sprite)> _rims = [];
    private ContainerVisual? _rimRoot;
    private int _bend;
    private CompositionVisualSurface? _bannerSurface;
    private CompositionSurfaceBrush? _bannerSourceBrush;
    private CompositionLinearGradientBrush? _bannerGradient;
    private CompositionMaskBrush? _bannerMask;
    private SpriteVisual? _bannerVisual;
    private bool _glassCaption;

    private static LinearGradientBrush Glaze(Color color, bool diagonal, params (double Offset, int Alpha)[] stops)
    {
        var brush = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(diagonal ? 1 : 0, 1) };
        foreach (var (offset, alpha) in stops)
            brush.GradientStops.Add(new GradientStop { Offset = offset, Color = Color.FromArgb((byte)alpha, color.R, color.G, color.B) });
        return brush;
    }

    internal void ReleaseBackdropComposition()
    {
        if (_bannerVisual is not null)
        {
            ElementCompositionPreview.SetElementChildVisual(BannerBlend, null);
            _bannerVisual.Dispose();
            _bannerMask?.Dispose();
            _bannerGradient?.Dispose();
            _bannerSourceBrush?.Dispose();
            _bannerSurface?.Dispose();
            _bannerVisual = null;
            _bannerMask = null;
            _bannerGradient = null;
            _bannerSourceBrush = null;
            _bannerSurface = null;
        }
        if (_rimRoot is not null)
        {
            ElementCompositionPreview.SetElementChildVisual(GlassLens, null);
            _rimRoot.Children.RemoveAll();
            foreach (var (surface, brush, sprite) in _rims) { sprite.Dispose(); brush.Dispose(); surface.Dispose(); }
            _rimRoot.Dispose();
            _rimRoot = null;
            _rims.Clear();
        }
    }

    private void PaintWindow(ThemeService theme)
    {
        var settings = theme.Current;
        bool glass = theme.Finish == WindowFinish.Glass;
        var bg = theme.CanvasColor;
        var side = ThemeService.Brush("SideBrush").Color;
        int body = theme.Finish switch
        {
            WindowFinish.Blur => 75,
            WindowFinish.Glass => 58,
            _ => 92
        };
        int opacity = body + (int)((248 - body) * settings.Surface / 100d);
        if (theme.Mode == ElementTheme.Light) opacity = Math.Max(134, opacity);
        if (theme.Glass.Attached) opacity = (int)Math.Round(settings.Surface * 2.55);
        MainGrid.Background = !theme.Translucent ? ThemeService.Brush("BackgroundBrush") :
            new SolidColorBrush(Color.FromArgb((byte)opacity, bg.R, bg.G, bg.B));
        Shell.PaneBackground = !theme.Translucent || Shell.DisplayMode == SplitViewDisplayMode.Overlay
            ? ThemeService.Brush("SideBrush")
            : Glaze(side, true, (0, glass ? 91 : 136), (.52, glass ? 48 : 114), (1, glass ? 104 : 139));
        _bend = glass && !theme.Glass.Attached && theme.ShowScene ? settings.Refraction : 0;
        int sheen = 24 + settings.Refraction;
        GlassTrim.Visibility = glass && !App.Current.IsDockMode ? Visibility.Visible : Visibility.Collapsed;
        if (glass)
        {
            var white = Microsoft.UI.Colors.White;
            GlassTrim.BorderBrush = Glaze(white, true, (0,sheen), (.34,16), (.58,6), (.86,sheen / 2), (1,sheen));
            GlassTrim.Background = Glaze(white, true, (0,sheen / 5), (.28,0), (.67,0), (1,sheen / 12));
            SearchBox.BorderBrush = Glaze(white, true, (0,sheen), (.42,27), (1,sheen / 2));
        }
        else SearchBox.BorderBrush = ThemeService.Brush("BorderBrush");
        // Extend the bottom of the horizontal image into the translucent part of the window.
        bool extended = App.Current.MainWindow.ExtendsContentIntoTitleBar;
        CaptionShade.Visibility = extended && theme.ShowScene ? Visibility.Visible : Visibility.Collapsed;
        WashTail.Background = theme.Translucent ? Glaze(bg, false, (0,112), (.32,50), (.74,9), (1,0)) : null;
        if (theme.Translucent)
            Horizon.Background = Glaze(bg, false, (0,0), (.42,61), (.68,96), (1,112));
        LayoutBanner();
        LayoutRims();
    }

    // Mask the composed scene, including its grain and refraction. The top and bottom
    // reveal the real window material instead of fading to an opaque background color.
    private void LayoutBanner()
    {
        var theme = ThemeService.Active;
        bool blend = theme.ShowScene && theme.Translucent;
        bool caption = App.Current.MainWindow.ExtendsContentIntoTitleBar;
        if (_bannerVisual is not null && (!blend || caption != _glassCaption))
        {
            ElementCompositionPreview.SetElementChildVisual(BannerBlend, null);
            _bannerVisual.Dispose();
            _bannerMask?.Dispose();
            _bannerGradient?.Dispose();
            _bannerSourceBrush?.Dispose();
            _bannerSurface?.Dispose();
            _bannerVisual = null;
            _bannerMask = null;
            _bannerGradient = null;
            _bannerSourceBrush = null;
            _bannerSurface = null;
        }
        // Zero XAML opacity culls the source subtree before Composition can sample it.
        ElementCompositionPreview.GetElementVisual(BannerLayer).Opacity = blend ? 0 : 1;
        if (!blend) return;
        if (_bannerVisual is null)
        {
            _glassCaption = caption;
            var source = ElementCompositionPreview.GetElementVisual(BannerSource);
            var compositor = source.Compositor;
            _bannerSurface = compositor.CreateVisualSurface();
            _bannerSurface.SourceVisual = source;
            _bannerGradient = compositor.CreateLinearGradientBrush();
            _bannerGradient.StartPoint = new(.5f, 0);
            _bannerGradient.EndPoint = new(.5f, 1);
            void Stop(float position, byte alpha) => _bannerGradient.ColorStops.Add(
                compositor.CreateColorGradientStop(position, Color.FromArgb(alpha, 255, 255, 255)));
            Stop(0, caption ? (byte)48 : (byte)255);
            if (caption) { Stop(.10f, 100); Stop(.29f, 246); }
            Stop(.45f, 255);
            Stop(.61f, 239);
            Stop(.77f, 125);
            Stop(.94f, 9);
            Stop(1, 0);
            _bannerSourceBrush = compositor.CreateSurfaceBrush(_bannerSurface);
            _bannerMask = compositor.CreateMaskBrush();
            _bannerMask.Source = _bannerSourceBrush;
            _bannerMask.Mask = _bannerGradient;
            _bannerVisual = compositor.CreateSpriteVisual();
            _bannerVisual.Brush = _bannerMask;
            ElementCompositionPreview.SetElementChildVisual(BannerBlend, _bannerVisual);
        }
        var size = new Vector2((float)BannerSource.ActualWidth, (float)BannerSource.ActualHeight);
        if (size.X > 0 && size.Y > 0) _bannerSurface!.SourceSize = _bannerVisual.Size = size;
    }

    // Use adjacent strips of the app's own wallpaper as the curved, refracting edge.
    // DWM handles the desktop behind the window. No desktop readback or per-frame CPU work.
    private void LayoutRims()
    {
        if (_bend == 0)
        {
            if (_rimRoot is null) return;
            ElementCompositionPreview.SetElementChildVisual(GlassLens, null);
            _rimRoot.Children.RemoveAll();
            foreach (var (surface, brush, sprite) in _rims) { sprite.Dispose(); brush.Dispose(); surface.Dispose(); }
            _rimRoot.Dispose();
            _rimRoot = null;
            _rims.Clear();
            return;
        }
        var size = new Vector2((float)ArtHost.ActualWidth, (float)ArtHost.ActualHeight);
        if (size.X < 80 || size.Y < 30) return;
        const int bands = 6;
        if (_rimRoot is null)
        {
            var source = ElementCompositionPreview.GetElementVisual(ArtHost);
            var compositor = source.Compositor;
            _rimRoot = compositor.CreateContainerVisual();
            ElementCompositionPreview.SetElementChildVisual(GlassLens, _rimRoot);
            for (int i = 0; i < 2 * bands; i++)
            {
                var sample = compositor.CreateVisualSurface();
                sample.SourceVisual = source;
                var brush = compositor.CreateSurfaceBrush(sample);
                var pane = compositor.CreateSpriteVisual();
                pane.Brush = brush;
                _rimRoot.Children.InsertAtTop(pane);
                _rims.Add((sample, brush, pane));
            }
        }
        float wide = 3 + 11 * _bend / 100f;
        float width = wide / bands;
        for (int i = 0; i < _rims.Count; i++)
        {
            var (surface, _, sprite) = _rims[i];
            float x = width * (i % bands);
            float distance = 1 - x / wide;
            float shift = distance * distance * wide * 1.32f;
            bool right = i >= bands;
            surface.SourceOffset = new(right ? size.X - x - shift - width : x + shift, shift * .45f);
            surface.SourceSize = new(width, size.Y - shift);
            sprite.Size = new(width, size.Y);
            sprite.Offset = new(right ? size.X - x - width : x, 0, 0);
            sprite.Opacity = .88f * distance;
        }
    }

    private sealed partial class AppearanceEditor
    {
        private readonly StackPanel _materials = new() { Spacing = 7, Margin = new Thickness(0, 0, 12, 0) };
        private readonly List<(WindowFinish Finish, Button Button)> _finishes = [];
        private readonly List<(FrameworkElement Row, Slider Slider, Func<AppearanceSettings, int> Get)> _mixers = [];
        private readonly ToggleSwitch _live = new() { OffContent = "", OnContent = "", MinWidth = 0, Width = 54 };
        private readonly ToggleSwitch _freeze = new() { OffContent = "", OnContent = "", MinWidth = 0, Width = 54 };
        private Grid _liveRow = null!, _freezeRow = null!;
        private readonly TextBlock _finishHint = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };

        private void BuildMaterials()
        {
            var choices = new Grid { ColumnSpacing = 7, RowSpacing = 7 };
            choices.ColumnDefinitions.Add(new ColumnDefinition());
            choices.ColumnDefinitions.Add(new ColumnDefinition());
            for (int row = 0; row < 3; row++) choices.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var presets = new[] {
                (WindowFinish.Glass, "液态玻璃", "\uE91B"), (WindowFinish.Acrylic, "亚克力", "\uE8B6"),
                (WindowFinish.Blur, "柔焦模糊", "\uE7B3"), (WindowFinish.Mica, "云母", "\uE81E"),
                (WindowFinish.Solid, "纯色", "\uE739")
            };
            foreach (var (style, label, glyph) in presets)
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = narrow ? 5 : 9 };
                line.Children.Add(new FontIcon { Glyph = glyph, FontSize = 15 });
                line.Children.Add(new TextBlock { Text = UiText.Get(label), FontSize = narrow ? 12 : 14 });
                var tile = new Button { Content = line, Height = narrow ? 36 : 38, Padding = new Thickness(3),
                    BorderThickness = new Thickness(1.5), HorizontalAlignment = HorizontalAlignment.Stretch };
                AutomationProperties.SetName(tile, UiText.Get(label));
                tile.Click += (_, _) => Preview(Current with { Finish = style });
                Grid.SetRow(tile, _finishes.Count / 2);
                Grid.SetColumn(tile, _finishes.Count % 2);
                if (style == WindowFinish.Solid) Grid.SetColumnSpan(tile, 2);
                _finishes.Add((style, tile));
                choices.Children.Add(tile);
            }
            _materials.Children.Add(choices);
            AutomationProperties.SetName(_live, UiText.Get("RustyFiles 实时折射"));
            _live.IsEnabled = DesktopGlass.Available;
            _live.Toggled += (_, _) => Preview(Current with { RealtimeGlass = _live.IsOn });
            _materials.Children.Add(_liveRow = Row(new TextBlock { Text = UiText.Get("RustyFiles 实时折射"), TextWrapping = TextWrapping.Wrap }, _live));
            themes.Glass.Changed += SyncGlassMessage;
            dialog.Closed += (_, _) => themes.Glass.Changed -= SyncGlassMessage;
            _finishHint.Foreground = ThemeService.Brush("TextSecondaryBrush");
            _materials.Children.Add(_finishHint);
            void Mixer(string label, Func<AppearanceSettings, int> get, Func<int, AppearanceSettings> apply)
            {
                var slider = new Slider { Minimum = 0, Maximum = 100, StepFrequency = 1, HorizontalAlignment = HorizontalAlignment.Stretch };
                AutomationProperties.SetName(slider, UiText.Get(label));
                var value = new NumberBox
                {
                    Minimum = 0, Maximum = 100, Value = 0, MinWidth = 0, Width = narrow ? 54 : 62,
                    SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden
                };
                AutomationProperties.SetName(value, UiText.Get(label));
                var row = new Grid { ColumnSpacing = narrow ? 4 : 10 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(narrow ? 79 : 112) });
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(new TextBlock { Text = UiText.Get(label), VerticalAlignment = VerticalAlignment.Center,
                    FontSize = narrow ? 12 : 14, TextWrapping = TextWrapping.Wrap });
                slider.ValueChanged += (_, _) =>
                {
                    int n = (int)Math.Round(slider.Value);
                    value.Value = n;
                    Preview(apply(n));
                };
                value.ValueChanged += (_, args) =>
                {
                    int n = double.IsFinite(args.NewValue) ? (int)Math.Round(args.NewValue) : (int)slider.Value;
                    slider.Value = n;
                    if (value.Value != n) value.Value = n;
                };
                Grid.SetColumn(slider, 1);
                Grid.SetColumn(value, 2);
                row.Children.Add(slider);
                row.Children.Add(value);
                _mixers.Add((row,slider,get));
                _materials.Children.Add(row);
            }
            Mixer("表面不透明度", p => p.Surface, v => Current with { Surface = v });
            Mixer("背景染色", p => p.Tint, v => Current with { Tint = v });
            Mixer("磨砂强度", p => p.Frost, v => Current with { Frost = v });
            Mixer("边缘折射", p => p.Refraction, v => Current with { Refraction = v });
            Mixer("饱和度", p => p.Saturation, v => Current with { Saturation = v });
            AutomationProperties.SetName(_freeze, UiText.Get("后台冻结玻璃"));
            _freeze.Toggled += (_, _) => Preview(Current with { FreezeBehind = _freeze.IsOn });
            _materials.Children.Add(_freezeRow = Row(new TextBlock { Text = UiText.Get("后台冻结玻璃"), TextWrapping = TextWrapping.Wrap }, _freeze));
            var reset = new Button { Content = UiText.Get("恢复材质参数"), HorizontalAlignment = HorizontalAlignment.Stretch };
            reset.Click += (_, _) => Preview(Current with { Surface = 38, Tint = 45, Frost = 31, Refraction = 69, Saturation = 62 });
            _materials.Children.Add(reset);
        }

        private void SyncGlassMessage()
        {
            if (Current.Finish != WindowFinish.Glass || !themes.Translucent) return;
            var text = !DesktopGlass.Available ? "实时模块不可用，使用系统模糊和横幅折射。"
                : !Current.RealtimeGlass ? "默认只折射横幅。开启实时折射会在本机采集屏幕，可能让本窗口在截图或共享中不可见。"
                : themes.Glass.Status switch
                {
                    1 => "实时折射已启用。仅在本机使用屏幕画面，不保存或上传。",
                    2 => "实时折射已启用。本机采集模式会让窗口在截图和共享中不可见。",
                    -1 => "无法启动实时折射，已切换到系统模糊和横幅折射。",
                    _ => "正在启动实时折射…"
                };
            _finishHint.Text = UiText.Get(text);
        }

        private void SyncMaterials()
        {
            foreach (var (style, button) in _finishes)
            {
                bool selected = style == Current.Finish;
                button.BorderBrush = ThemeService.Brush(selected ? "PrimaryBrush" : "BorderBrush");
                button.Background = ThemeService.Brush(selected ? "SelectionBrush" : "BackgroundBrush");
                AutomationProperties.SetItemStatus(button, selected ? UiText.Get("已选择") : "");
            }
            string hint = Current.Finish != WindowFinish.Solid && !themes.Translucent
                ? "当前使用纯色。请关闭低占用模式，确认系统允许透明效果和所选材质。"
                : Current.Finish switch {
                    WindowFinish.Acrylic => "亚克力在桌面模糊上叠加主题色，适合保留文字对比度。",
                    WindowFinish.Blur => "柔焦模糊减少染色，透出窗口背后的色彩。",
                    WindowFinish.Glass => "液态玻璃结合系统模糊、边缘高光和横幅折射。仅折射应用内的画面。",
                    WindowFinish.Mica => "云母跟随 Windows 桌面壁纸的颜色。",
                    _ => "纯色背景不使用透明效果。低占用模式会自动使用纯色。"
                };
            _finishHint.Text = UiText.Get(hint);
            _live.IsOn = Current.RealtimeGlass;
            _freeze.IsOn = Current.FreezeBehind;
            _liveRow.Visibility = Current.Finish == WindowFinish.Glass ? Visibility.Visible : Visibility.Collapsed;
            _freezeRow.Visibility = Current.Finish == WindowFinish.Glass && Current.RealtimeGlass && DesktopGlass.Available
                ? Visibility.Visible : Visibility.Collapsed;
            SyncGlassMessage();
            for (int i = 0; i < _mixers.Count; i++)
            {
                var (row, slider, get) = _mixers[i];
                row.Visibility = Current.Finish == WindowFinish.Solid || (i > 0 && Current.Finish == WindowFinish.Mica)
                    || (i >= 3 && Current.Finish != WindowFinish.Glass) || (i == 4 && (!Current.RealtimeGlass || !DesktopGlass.Available)) ? Visibility.Collapsed : Visibility.Visible;
                slider.Value = get(Current);
            }
            _materials.Children.Last().Visibility = Current.Finish == WindowFinish.Solid ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}
