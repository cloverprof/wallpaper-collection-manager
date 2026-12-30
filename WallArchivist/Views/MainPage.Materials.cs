using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using WallArchivist.Controls;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private readonly List<(CompositionSurfaceBrush Brush, SpriteVisual Sprite)> _rims = [];
    private CompositionVisualSurface? _rimLeftSurface;
    private CompositionVisualSurface? _rimRightSurface;
    private ContainerVisual? _rimRoot;
    private int _bend;
    private Vector2 _lastRimSize;
    private int _lastRimBend = -1;
    private CompositionVisualSurface? _bannerSurface;
    private CompositionSurfaceBrush? _bannerSourceBrush;
    private CompositionLinearGradientBrush? _bannerGradient;
    private CompositionMaskBrush? _bannerMask;
    private SpriteVisual? _bannerVisual;
    private bool _glassCaption;
    private bool? _lastBannerBlend;
    private Vector2 _lastBannerSize;
    private SolidColorBrush? _mainGridTintBrush;
    private LinearGradientBrush? _paneGlazeBrush;
    private LinearGradientBrush? _glassTrimBgBrush;
    private LinearGradientBrush? _searchGlassBorderBrush;
    private LinearGradientBrush? _washTailBrush;
    private LinearGradientBrush? _horizonBrush;
    private LinearGradientBrush? _lightToolbarScrimBrush;

    private static LinearGradientBrush UpdateGlaze(
        ref LinearGradientBrush? cached,
        Color color,
        bool diagonal,
        params (double Offset, int Alpha)[] stops)
    {
        if (cached is null || cached.GradientStops.Count != stops.Length)
        {
            cached = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(diagonal ? 1 : 0, 1) };
            for (int i = 0; i < stops.Length; i++)
            {
                var (offset, alpha) = stops[i];
                cached.GradientStops.Add(new GradientStop { Offset = offset, Color = Color.FromArgb((byte)alpha, color.R, color.G, color.B) });
            }
            return cached;
        }
        var end = new Windows.Foundation.Point(diagonal ? 1 : 0, 1);
        if (cached.EndPoint != end) cached.EndPoint = end;
        for (int i = 0; i < stops.Length; i++)
        {
            var (offset, alpha) = stops[i];
            var stop = cached.GradientStops[i];
            var nextColor = Color.FromArgb((byte)alpha, color.R, color.G, color.B);
            if (stop.Offset != offset) stop.Offset = offset;
            if (stop.Color != nextColor) stop.Color = nextColor;
        }
        return cached;
    }

    private static LinearGradientBrush UpdateFolderWashTail(ref LinearGradientBrush? cached, Color bg, double scrimAlpha, bool light)
    {
        if (scrimAlpha <= 0.001)
            return light
                ? UpdateGlaze(ref cached, bg, false, (0, 214), (.36, 158), (.74, 72), (1, 0))
                : UpdateGlaze(ref cached, bg, false, (0, 112), (.32, 50), (.74, 9), (1, 0));

        var bgRgb = new RgbColor(bg.R, bg.G, bg.B);
        var stops = FolderChromeReadabilityMath.ComputeScrimStops(scrimAlpha);
        ReadOnlySpan<byte> bgAlphas = [112, 64, 8, 0];
        if (cached is null || cached.GradientStops.Count != stops.Length)
        {
            cached = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(0, 1) };
            for (int i = 0; i < stops.Length; i++)
            {
                var c = FolderChromeReadabilityMath.CompositeWashColor(bgRgb, bgAlphas[i], stops[i].Alpha);
                cached.GradientStops.Add(new GradientStop { Offset = stops[i].Offset, Color = Color.FromArgb(c.A, c.R, c.G, c.B) });
            }
            return cached;
        }

        var end = new Windows.Foundation.Point(0, 1);
        if (cached.EndPoint != end) cached.EndPoint = end;
        for (int i = 0; i < stops.Length; i++)
        {
            var c = FolderChromeReadabilityMath.CompositeWashColor(bgRgb, bgAlphas[i], stops[i].Alpha);
            var stop = cached.GradientStops[i];
            var nextColor = Color.FromArgb(c.A, c.R, c.G, c.B);
            if (stop.Offset != stops[i].Offset) stop.Offset = stops[i].Offset;
            if (stop.Color != nextColor) stop.Color = nextColor;
        }
        return cached;
    }

    private void RefreshFolderChromeWash(ThemeService theme)
    {
        if (WashTail is null) return;
        if (!theme.Translucent)
        {
            WashTail.Background = null;
            return;
        }

        double scrimAlpha = ClassificationPanel?.Visibility == Visibility.Visible
            ? theme.FolderChromeReadability.ScrimAlpha
            : 0.0;
        WashTail.Background = UpdateFolderWashTail(ref _washTailBrush, theme.CanvasColor, scrimAlpha, theme.Mode == ElementTheme.Light);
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
        _lastBannerBlend = null;
        _lastBannerSize = default;
        if (_rimRoot is not null)
        {
            ElementCompositionPreview.SetElementChildVisual(GlassLens, null);
            _rimRoot.Children.RemoveAll();
            foreach (var (brush, sprite) in _rims) { sprite.Dispose(); brush.Dispose(); }
            _rimLeftSurface?.Dispose();
            _rimRightSurface?.Dispose();
            _rimLeftSurface = null;
            _rimRightSurface = null;
            _rimRoot.Dispose();
            _rimRoot = null;
            _rims.Clear();
        }
        _lastRimSize = default;
        _lastRimBend = -1;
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
        bool light = theme.Mode == ElementTheme.Light;
        bool liveGlass = theme.Glass.Attached;
        int opacity = liveGlass
            ? (int)Math.Round(settings.Surface * 2.55)
            : body + (int)((248 - body) * settings.Surface / 100d);
        if (light) opacity = Math.Max(liveGlass ? 198 : 178, opacity);
        if (theme.Translucent)
        {
            var tintColor = Color.FromArgb((byte)opacity, bg.R, bg.G, bg.B);
            if (_mainGridTintBrush is null) _mainGridTintBrush = new SolidColorBrush(tintColor);
            else _mainGridTintBrush.Color = tintColor;
            MainGrid.Background = _mainGridTintBrush;
        }
        else MainGrid.Background = null;
        bool inline = Shell.DisplayMode != SplitViewDisplayMode.Overlay;
        bool overlayChanged = theme.SetRailOverlayOpaque(!inline);
        var rail = RailTransparencyMath.Compute(inline && (theme.Translucent || theme.RailBackdropActive), theme.Finish, settings);
        bool railOnlyGlass = !theme.Translucent && theme.RailBackdropActive && rail.IsTranslucent && inline;
        if (!theme.Translucent && !railOnlyGlass) MainGrid.Background = ThemeService.Brush("BackgroundBrush");
        if (Shell.Content is Panel contentPanel)
            contentPanel.Background = railOnlyGlass ? ThemeService.Brush("BackgroundBrush") : null;
        int paneTop = rail.PaneAlphaTop, paneMid = rail.PaneAlphaMid, paneBottom = rail.PaneAlphaBottom;
        if (rail.IsTranslucent && light)
        {
            int lightPaneFloor = liveGlass ? 202 : 186;
            paneTop = Math.Max(paneTop, lightPaneFloor + 6);
            paneMid = Math.Max(paneMid, lightPaneFloor);
            paneBottom = Math.Max(paneBottom, lightPaneFloor + 8);
        }
        else if (rail.IsTranslucent && !light && !theme.IsHighContrast && settings.RailFollowWindowMaterial)
        {
            // Protective dark-glass glaze prevents bright wallpaper highlights from washing out left-rail nav labels.
            paneTop = Math.Max(paneTop, liveGlass ? 58 : 48);
            paneMid = Math.Max(paneMid, liveGlass ? 46 : 40);
            paneBottom = Math.Max(paneBottom, liveGlass ? 50 : 42);
        }
        Shell.PaneBackground = !inline || !rail.IsTranslucent
            ? ThemeService.Brush("SideBrush")
            : UpdateGlaze(ref _paneGlazeBrush, side, true, (0, paneTop), (.52, paneMid), (1, paneBottom));
        if (overlayChanged && _railArt is not null && theme.ShowScene)
            _railArt.RefreshLook(settings, theme.Translucent);
        _bend = glass && !theme.Glass.Attached && theme.ShowScene ? settings.Refraction : 0;
        int sheen = 24 + settings.Refraction;
        GlassTrim.Visibility = glass && !App.Current.IsDockMode ? Visibility.Visible : Visibility.Collapsed;
        SyncGlassControlBrushes(theme, light, liveGlass, settings.Surface);
        if (glass)
        {
            var white = Microsoft.UI.Colors.White;
            GlassTrim.Background = UpdateGlaze(ref _glassTrimBgBrush, white, true, (0, sheen / 5), (.28, 0), (.67, 0), (1, sheen / 12));
            if (!_searchBoxFocused)
                SearchBar.BorderBrush = UpdateGlaze(ref _searchGlassBorderBrush, white, true, (0, sheen), (.42, 27), (1, sheen / 2));
        }
        else if (!_searchBoxFocused)
        {
            SearchBar.BorderBrush = LookupGlassBrush("GlassInputBorderBrush") ?? ThemeService.Brush("BorderBrush");
        }
        // Extend the bottom of the horizontal image into the translucent part of the window.
        bool extended = App.Current.MainWindow.ExtendsContentIntoTitleBar;
        bool sidebarDocked = WallpaperConfigSidebarHost?.Visibility == Visibility.Visible;
        CaptionShade.Visibility = extended && theme.ShowScene && !_headerCollapse.IsCollapsed && !sidebarDocked
            ? Visibility.Visible : Visibility.Collapsed;
        bool showLightToolbarScrim = light && theme.ShowScene && !theme.IsHighContrast;
        if (LightToolbarScrim is not null)
        {
            if (showLightToolbarScrim)
            {
                LightToolbarScrim.Background = UpdateGlaze(
                    ref _lightToolbarScrimBrush,
                    Microsoft.UI.Colors.White,
                    diagonal: false,
                    (0.0, 0x73), (0.65, 0x2E), (1.0, 0));
                LightToolbarScrim.Visibility = Visibility.Visible;
            }
            else
            {
                LightToolbarScrim.Visibility = Visibility.Collapsed;
            }
        }
        RefreshFolderChromeWash(theme);
        if (theme.Translucent)
        {
            Horizon.Background = light
                ? UpdateGlaze(ref _horizonBrush, bg, false, (0, 0), (.35, 138), (.65, 208), (1, 228))
                : UpdateGlaze(ref _horizonBrush, bg, false, (0, 0), (.42, 61), (.68, 96), (1, 112));
        }
        LayoutBanner();
        LayoutRims();
        ApplyNowPlayingTheme(theme);
    }

    private bool _searchBoxFocused;

    private static SolidColorBrush? LookupGlassBrush(string key) =>
        Application.Current.Resources.TryGetValue(key, out object? val) ? val as SolidColorBrush : null;

    private static void SetGlassBrushColor(string key, Color color)
    {
        if (LookupGlassBrush(key) is { } brush && brush.Color != color)
            brush.Color = color;
    }

    private static Color ToColor(ArgbColor color) => Color.FromArgb(color.A, color.R, color.G, color.B);

    private static void SetGlassGradientStops(string key, Color top, Color bottom)
    {
        if (Application.Current.Resources.TryGetValue(key, out object? val)
            && val is LinearGradientBrush gradient
            && gradient.GradientStops.Count >= 2)
        {
            if (gradient.GradientStops[0].Color != top)
                gradient.GradientStops[0].Color = top;
            if (gradient.GradientStops[1].Color != bottom)
                gradient.GradientStops[1].Color = bottom;
        }
    }

    private static void ApplyPrimaryCtaTokens(GlassPrimaryCtaTokens cta)
    {
        SetGlassBrushColor("GlassPrimaryBgBrush", ToColor(cta.Background));
        SetGlassBrushColor("GlassPrimaryHoverBgBrush", ToColor(cta.HoverBackground));
        SetGlassBrushColor("GlassPrimaryPressedBgBrush", ToColor(cta.PressedBackground));
        SetGlassGradientStops("GlassPrimaryBorderBrush", ToColor(cta.RimTop), ToColor(cta.RimBottom));
        SetGlassBrushColor("GlassPrimaryFgBrush", ToColor(cta.Foreground));
    }

    private static Color BlendColor(Color from, Color to, double amount, byte? alpha = null)
    {
        double t = Math.Clamp(amount, 0.0, 1.0);
        byte a = alpha ?? (byte)Math.Round(from.A + (to.A - from.A) * t);
        byte r = (byte)Math.Round(from.R + (to.R - from.R) * t);
        byte g = (byte)Math.Round(from.G + (to.G - from.G) * t);
        byte b = (byte)Math.Round(from.B + (to.B - from.B) * t);
        return Color.FromArgb(a, r, g, b);
    }

    private static void SyncGlassControlBrushes(ThemeService theme, bool light, bool liveGlass, int surface)
    {
        var selectionColor = ThemeService.Brush("SelectionBrush").Color;

        if (theme.IsHighContrast)
        {
            var winBg = ThemeService.Brush("BackgroundBrush").Color;
            var textFg = ThemeService.Brush("TextPrimaryBrush").Color;
            var accentHc = ThemeService.Brush("PrimaryBrush").Color;
            var hcHighlight = theme.AccentColor.A > 0 ? theme.AccentColor : ThemeService.Brush("AccentFillColorDefaultBrush").Color;
            var hcHighlightText = ThemeService.Brush("TextOnAccentFillColorPrimaryBrush").Color;

            SetGlassBrushColor("SelectionHoverBrush", BlendColor(selectionColor, hcHighlight, 0.22));
            SetGlassBrushColor("SelectionPressedBrush", BlendColor(selectionColor, hcHighlight, 0.36));
            SetGlassBrushColor("GlassToolbarBgBrush", Color.FromArgb(0, 0, 0, 0));
            SetGlassBrushColor("GlassToolbarHoverBgBrush", Color.FromArgb(64, accentHc.R, accentHc.G, accentHc.B));
            SetGlassBrushColor("GlassToolbarPressedBgBrush", Color.FromArgb(96, accentHc.R, accentHc.G, accentHc.B));
            SetGlassBrushColor("GlassToolbarActiveBgBrush", Color.FromArgb(72, accentHc.R, accentHc.G, accentHc.B));
            SetGlassBrushColor("GlassToolbarActiveHoverBgBrush", Color.FromArgb(104, accentHc.R, accentHc.G, accentHc.B));
            SetGlassBrushColor("GlassToolbarActivePressedBgBrush", Color.FromArgb(136, accentHc.R, accentHc.G, accentHc.B));
            SetGlassBrushColor("GlassToolbarActiveBorderBrush", textFg);
            ApplyPrimaryCtaTokens(GlassControlTokens.ComputePrimaryCta(
                isLight: light,
                isTranslucent: theme.Translucent,
                accent: WindowMaterialHelper.ToArgb(hcHighlight),
                isHighContrast: true,
                accentInk: WindowMaterialHelper.ToArgb(hcHighlightText),
                hcBg: WindowMaterialHelper.ToArgb(winBg),
                hcFg: WindowMaterialHelper.ToArgb(textFg),
                hcAccent: WindowMaterialHelper.ToArgb(hcHighlight)));
            SetGlassBrushColor("GlassInputBgBrush", winBg);
            SetGlassBrushColor("GlassInputBorderBrush", textFg);
            SetGlassBrushColor("GlassSegmentTrackBgBrush", winBg);
            SetGlassBrushColor("GlassSeparatorBrush", textFg);
            return;
        }

        var accent = theme.AccentColor;
        if (accent.A == 0) accent = ThemeService.Brush("PrimaryBrush").Color;
        var surfaceColor = ThemeService.Brush("SurfaceBrush").Color;
        var accentInk = ThemeService.Brush("TextOnAccentFillColorPrimaryBrush").Color;

        SetGlassBrushColor("GlassToolbarBgBrush", Color.FromArgb(0, 0, 0, 0));
        ApplyPrimaryCtaTokens(GlassControlTokens.ComputePrimaryCta(
            isLight: light,
            isTranslucent: theme.Translucent,
            accent: WindowMaterialHelper.ToArgb(accent),
            accentInk: WindowMaterialHelper.ToArgb(accentInk)));
        if (light)
        {
            SetGlassBrushColor("SelectionHoverBrush", BlendColor(selectionColor, accent, 0.09));
            SetGlassBrushColor("SelectionPressedBrush", BlendColor(selectionColor, accent, 0.17));
            SetGlassBrushColor("GlassToolbarHoverBgBrush", Color.FromArgb(0x0E, 0, 0, 0));
            SetGlassBrushColor("GlassToolbarPressedBgBrush", Color.FromArgb(0x16, 0, 0, 0));
            SetGlassBrushColor("GlassToolbarActiveBgBrush", Color.FromArgb(0x29, accent.R, accent.G, accent.B));
            SetGlassBrushColor("GlassToolbarActiveHoverBgBrush", Color.FromArgb(0x38, accent.R, accent.G, accent.B));
            SetGlassBrushColor("GlassToolbarActivePressedBgBrush", Color.FromArgb(0x46, accent.R, accent.G, accent.B));
            SetGlassBrushColor("GlassToolbarActiveBorderBrush", Color.FromArgb(0x7A, accent.R, accent.G, accent.B));
            SetGlassBrushColor("GlassInputBgBrush", theme.Translucent ? Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF) : surfaceColor);
            SetGlassBrushColor("GlassInputBorderBrush", Color.FromArgb(0x22, 0, 0, 0));
            SetGlassBrushColor("GlassSegmentTrackBgBrush", Color.FromArgb(0x10, 0, 0, 0));
            SetGlassBrushColor("GlassSeparatorBrush", Color.FromArgb(0x1A, 0, 0, 0));
        }
        else
        {
            bool pureDarkGlass = theme.Translucent && liveGlass;
            byte inputAlpha = pureDarkGlass
                ? (byte)Math.Clamp((int)Math.Round(46 + surface * 1.64), 46, 210)
                : surfaceColor.A;
            Color inputColor = pureDarkGlass
                ? Color.FromArgb(inputAlpha, 0x08, 0x0D, 0x16)
                : surfaceColor;
            Color trackColor = pureDarkGlass
                ? Color.FromArgb((byte)Math.Clamp((int)Math.Round(36 + surface * 1.2), 36, 156), 0x08, 0x0D, 0x16)
                : Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF);

            SetGlassBrushColor("SelectionHoverBrush", BlendColor(selectionColor, accent, 0.10));
            SetGlassBrushColor("SelectionPressedBrush", BlendColor(selectionColor, accent, 0.18));
            SetGlassBrushColor("GlassToolbarHoverBgBrush", Color.FromArgb(pureDarkGlass ? (byte)0x18 : (byte)0x14, 0xFF, 0xFF, 0xFF));
            SetGlassBrushColor("GlassToolbarPressedBgBrush", Color.FromArgb(pureDarkGlass ? (byte)0x24 : (byte)0x1E, 0xFF, 0xFF, 0xFF));
            SetGlassBrushColor("GlassToolbarActiveBgBrush", Color.FromArgb(pureDarkGlass ? (byte)0x38 : (byte)0x33, accent.R, accent.G, accent.B));
            SetGlassBrushColor("GlassToolbarActiveHoverBgBrush", Color.FromArgb(pureDarkGlass ? (byte)0x4C : (byte)0x46, accent.R, accent.G, accent.B));
            SetGlassBrushColor("GlassToolbarActivePressedBgBrush", Color.FromArgb(pureDarkGlass ? (byte)0x5E : (byte)0x58, accent.R, accent.G, accent.B));
            SetGlassBrushColor("GlassToolbarActiveBorderBrush", Color.FromArgb(pureDarkGlass ? (byte)0x94 : (byte)0x8C, accent.R, accent.G, accent.B));
            SetGlassBrushColor("GlassInputBgBrush", inputColor);
            SetGlassBrushColor("GlassInputBorderBrush", Color.FromArgb(pureDarkGlass ? (byte)0x3E : (byte)0x28, 0xFF, 0xFF, 0xFF));
            SetGlassBrushColor("GlassSegmentTrackBgBrush", trackColor);
            SetGlassBrushColor("GlassSeparatorBrush", Color.FromArgb(pureDarkGlass ? (byte)0x24 : (byte)0x1F, 0xFF, 0xFF, 0xFF));
        }
    }

    // Tight top fade (0..0.14) keeps upper-band faces crisp while melting smoothly into the titlebar;
    // sharp full-clarity window spans ~0.14..0.62 before fading gently into the gallery below.
    internal static readonly (float Position, byte Alpha)[] BannerBlendCaptionStops =
    [
        (0.00f, 110),
        (0.06f, 196),
        (0.14f, 250),
        (0.42f, 255),
        (0.62f, 240),
        (0.78f, 125),
        (0.94f, 9),
        (1.00f, 0)
    ];

    internal static readonly (float Position, byte Alpha)[] BannerBlendStandardStops =
    [
        (0.00f, 255),
        (0.42f, 255),
        (0.62f, 240),
        (0.78f, 125),
        (0.94f, 9),
        (1.00f, 0)
    ];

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
            _lastBannerSize = default;
        }
        // Zero XAML opacity culls the source subtree before Composition can sample it.
        if (_lastBannerBlend != blend)
        {
            ElementCompositionPreview.GetElementVisual(BannerLayer).Opacity = blend ? 0 : 1;
            _lastBannerBlend = blend;
        }
        if (!blend) return;
        if (_bannerVisual is null)
        {
            _glassCaption = caption;
            _lastBannerSize = default;
            var source = ElementCompositionPreview.GetElementVisual(BannerSource);
            var compositor = source.Compositor;
            _bannerSurface = compositor.CreateVisualSurface();
            _bannerSurface.SourceVisual = source;
            _bannerGradient = compositor.CreateLinearGradientBrush();
            _bannerGradient.StartPoint = new(.5f, 0);
            _bannerGradient.EndPoint = new(.5f, 1);
            var stops = caption ? BannerBlendCaptionStops : BannerBlendStandardStops;
            for (int i = 0; i < stops.Length; i++)
            {
                _bannerGradient.ColorStops.Add(
                    compositor.CreateColorGradientStop(stops[i].Position, Color.FromArgb(stops[i].Alpha, 255, 255, 255)));
            }
            _bannerSourceBrush = compositor.CreateSurfaceBrush(_bannerSurface);
            _bannerMask = compositor.CreateMaskBrush();
            _bannerMask.Source = _bannerSourceBrush;
            _bannerMask.Mask = _bannerGradient;
            _bannerVisual = compositor.CreateSpriteVisual();
            _bannerVisual.Brush = _bannerMask;
            ElementCompositionPreview.SetElementChildVisual(BannerBlend, _bannerVisual);
        }
        var size = new Vector2((float)BannerSource.ActualWidth, (float)BannerSource.ActualHeight);
        if (size.X > 0 && size.Y > 0 && size != _lastBannerSize)
        {
            _bannerSurface!.SourceSize = _bannerVisual.Size = size;
            _lastBannerSize = size;
        }
    }

    // Use 2 shared edge VisualSurfaces (left & right strips of ArtHost) sampled across 6 refracted bands
    // per side via brush Offset/Scale, avoiding 12 separate offscreen DComp render targets.
    private void LayoutRims()
    {
        if (_bend == 0)
        {
            _lastRimSize = default;
            _lastRimBend = 0;
            if (_rimRoot is null) return;
            ElementCompositionPreview.SetElementChildVisual(GlassLens, null);
            _rimRoot.Children.RemoveAll();
            foreach (var (brush, sprite) in _rims) { sprite.Dispose(); brush.Dispose(); }
            _rimLeftSurface?.Dispose();
            _rimRightSurface?.Dispose();
            _rimLeftSurface = null;
            _rimRightSurface = null;
            _rimRoot.Dispose();
            _rimRoot = null;
            _rims.Clear();
            return;
        }
        var size = new Vector2((float)ArtHost.ActualWidth, (float)ArtHost.ActualHeight);
        if (size.X < 80 || size.Y < 30) return;
        if (_rimRoot is not null && _lastRimBend == _bend && _lastRimSize == size)
            return;
        const int bands = 6;
        if (_rimRoot is null)
        {
            var source = ElementCompositionPreview.GetElementVisual(ArtHost);
            var compositor = source.Compositor;
            _rimRoot = compositor.CreateContainerVisual();
            ElementCompositionPreview.SetElementChildVisual(GlassLens, _rimRoot);
            _rimLeftSurface = compositor.CreateVisualSurface();
            _rimLeftSurface.SourceVisual = source;
            _rimRightSurface = compositor.CreateVisualSurface();
            _rimRightSurface.SourceVisual = source;
            for (int i = 0; i < 2 * bands; i++)
            {
                var brush = compositor.CreateSurfaceBrush(i >= bands ? _rimRightSurface : _rimLeftSurface);
                brush.Stretch = CompositionStretch.None;
                brush.HorizontalAlignmentRatio = 0f;
                brush.VerticalAlignmentRatio = 0f;
                var pane = compositor.CreateSpriteVisual();
                pane.Brush = brush;
                _rimRoot.Children.InsertAtTop(pane);
                _rims.Add((brush, pane));
            }
        }
        float wide = 3 + 11 * _bend / 100f;
        float width = wide / bands;
        // Max horizontal source reach across all 6 bands is wide * 1.32 + width <= wide * 1.5; pad to 2.5× wide.
        float stripW = MathF.Min(size.X, MathF.Ceiling(wide * 2.5f));
        float rightOriginX = MathF.Max(0f, size.X - stripW);
        _rimLeftSurface!.SourceOffset = Vector2.Zero;
        _rimLeftSurface.SourceSize = new(stripW, size.Y);
        _rimRightSurface!.SourceOffset = new(rightOriginX, 0f);
        _rimRightSurface.SourceSize = new(stripW, size.Y);

        for (int i = 0; i < _rims.Count; i++)
        {
            var (brush, sprite) = _rims[i];
            float x = width * (i % bands);
            float distance = 1 - x / wide;
            float shift = distance * distance * wide * 1.32f;
            bool right = i >= bands;
            float srcX = right ? size.X - x - shift - width - rightOriginX : x + shift;
            float srcY = shift * .45f;
            float scaleY = size.Y / MathF.Max(1f, size.Y - shift);
            brush.Scale = new(1f, scaleY);
            brush.Offset = new(-srcX, -srcY * scaleY);
            sprite.Size = new(width, size.Y);
            sprite.Offset = new(right ? size.X - x - width : x, 0, 0);
            sprite.Opacity = .88f * distance;
        }
        _lastRimSize = size;
        _lastRimBend = _bend;
    }

    private sealed partial class AppearanceEditor
    {
        private readonly StackPanel _materials = new() { Spacing = 8, Margin = new Thickness(0, 0, 12, 0) };
        private readonly List<(WindowFinish Finish, Button Button)> _finishes = [];
        private readonly List<(StudioScrubberBar Bar, Func<AppearanceSettings, int> Get)> _mixers = [];
        private ToggleTileCard _live = null!, _freeze = null!, _mainOnlyGlass = null!;
        private ToggleTileGrid _liveToggleGrid = null!, _liveOptionsToggleGrid = null!;
        private readonly TextBlock _finishHint = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, LineHeight = 17 };
        private Button _resetMaterials = null!;
        private SegmentedIconStrip _railModeStrip = null!;
        private StackPanel _railCustomPanel = null!;
        private ToggleTileCard _railTranslucent = null!;
        private StudioScrubberBar _railSurfaceBar = null!, _railArtBar = null!;
        private readonly TextBlock _railHint = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, LineHeight = 17 };
        private SegmentedIconStrip _readabilityStrip = null!;
        private readonly TextBlock _readabilityHint = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, LineHeight = 17 };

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

            _live = CreateToggleTile(UiText.Get("实时桌面折射"), defaultValue: false, initialValue: Current.RealtimeGlass,
                value => Current with { RealtimeGlass = value }, spanTwoColumns: true);
            _live.IsEnabled = DesktopGlass.Available;
            _liveToggleGrid = BuildToggleGrid(_live);
            _materials.Children.Add(_liveToggleGrid);
            themes.Glass.Changed += SyncGlassMessage;
            dialog.Closed += (_, _) => themes.Glass.Changed -= SyncGlassMessage;
            _finishHint.Foreground = ThemeService.Brush("TextSecondaryBrush");
            _materials.Children.Add(_finishHint);

            void Mixer(string label, int defaultValue, Func<AppearanceSettings, int> get, Func<int, AppearanceSettings> apply, StudioRamp ramp = StudioRamp.Fill)
            {
                var bar = new StudioScrubberBar(
                    UiText.Get(label),
                    0, 100, 1, defaultValue,
                    v => $"{(int)Math.Round(v)}%",
                    ramp,
                    brushes: _glassBrushes);
                bar.Edited += (v, _) => Preview(apply((int)Math.Round(v)));
                _mixers.Add((bar, get));
                _materials.Children.Add(bar);
            }
            Mixer("表面不透明度", 38, p => p.Surface, v => Current with { Surface = v });
            Mixer("背景染色", 45, p => p.Tint, v => Current with { Tint = v });
            Mixer("磨砂强度", 31, p => p.Frost, v => Current with { Frost = v });
            Mixer("边缘折射", 69, p => p.Refraction, v => Current with { Refraction = v });
            Mixer("饱和度", 62, p => p.Saturation, v => Current with { Saturation = v });

            _freeze = CreateToggleTile(UiText.Get("后台冻结玻璃"), defaultValue: true, initialValue: Current.FreezeBehind,
                value => Current with { FreezeBehind = value });
            _mainOnlyGlass = CreateToggleTile(UiText.Get("仅主窗启用实时折射"), defaultValue: false, initialValue: Current.MainWindowOnlyLiveGlass,
                value => Current with { MainWindowOnlyLiveGlass = value });
            _liveOptionsToggleGrid = BuildToggleGrid(_freeze, _mainOnlyGlass);
            _materials.Children.Add(_liveOptionsToggleGrid);

            _resetMaterials = new Button { Content = UiText.Get("恢复材质参数"), HorizontalAlignment = HorizontalAlignment.Stretch };
            _resetMaterials.Click += (_, _) => Preview(Current with { Surface = 38, Tint = 45, Frost = 31, Refraction = 69, Saturation = 62 });
            _materials.Children.Add(_resetMaterials);
            BuildRailMaterials();
        }

        private void BuildRailMaterials()
        {
            _materials.Children.Add(new Border { Height = 1, Background = ThemeService.Brush("BorderBrush"), Margin = new Thickness(0, 8, 0, 2) });
            _materials.Children.Add(new TextBlock
            {
                Text = UiText.Get("侧栏透明与配图"),
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            });

            _railModeStrip = new SegmentedIconStrip(
                [
                    new(UiText.Get("跟随整体窗口")),
                    new(UiText.Get("单独调整侧栏"))
                ],
                Current.RailFollowWindowMaterial ? 0 : 1,
                _glassBrushes,
                UiText.Get("侧栏透明与配图"));
            _railModeStrip.SelectionChanged += index =>
            {
                UiSoundService.Shared.Play(UiSoundCue.Tap);
                Preview(Current with { RailFollowWindowMaterial = index == 0 });
            };
            _materials.Children.Add(_railModeStrip);

            _railCustomPanel = new StackPanel { Spacing = 8 };
            _railTranslucent = CreateToggleTile(UiText.Get("侧栏透明效果"), defaultValue: true, initialValue: Current.RailTranslucent,
                value => Current with { RailTranslucent = value }, spanTwoColumns: true);
            _railCustomPanel.Children.Add(BuildToggleGrid(_railTranslucent));

            _railSurfaceBar = new StudioScrubberBar(
                UiText.Get("侧栏底板不透明度"),
                0, 100, 1, 35,
                v => $"{(int)Math.Round(v)}%",
                StudioRamp.Fill,
                brushes: _glassBrushes);
            _railSurfaceBar.Edited += (v, _) => Preview(Current with { RailSurface = (int)Math.Round(v) });

            _railArtBar = new StudioScrubberBar(
                UiText.Get("侧栏图片不透明度"),
                0, 100, 1, 45,
                v => $"{(int)Math.Round(v)}%",
                StudioRamp.Fill,
                brushes: _glassBrushes);
            _railArtBar.Edited += (v, _) => Preview(Current with { RailArtworkOpacity = (int)Math.Round(v) });

            _railCustomPanel.Children.Add(_railSurfaceBar);
            _railCustomPanel.Children.Add(_railArtBar);
            _materials.Children.Add(_railCustomPanel);

            _railHint.Foreground = ThemeService.Brush("TextSecondaryBrush");
            _materials.Children.Add(_railHint);
            BuildTextReadability();
        }

        private void BuildTextReadability()
        {
            _materials.Children.Add(new Border { Height = 1, Background = ThemeService.Brush("BorderBrush"), Margin = new Thickness(0, 8, 0, 2) });
            _materials.Children.Add(new TextBlock
            {
                Text = UiText.Get("文字可读性保护"),
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            });

            TextReadabilityMode[] modes = [TextReadabilityMode.Auto, TextReadabilityMode.AlwaysShadow, TextReadabilityMode.Off];
            _readabilityStrip = new SegmentedIconStrip(
                [
                    new(UiText.Get("自动")),
                    new(UiText.Get("始终加阴影")),
                    new(UiText.IsEnglish ? "Off" : UiText.Get("关闭"))
                ],
                Array.IndexOf(modes, Current.TextReadability) is var idx and >= 0 ? idx : 0,
                _glassBrushes,
                UiText.Get("文字可读性保护"));
            _readabilityStrip.SelectionChanged += index =>
            {
                if (index >= 0 && index < modes.Length)
                {
                    UiSoundService.Shared.Play(UiSoundCue.Tap);
                    Preview(Current with { TextReadability = modes[index] });
                }
            };
            _materials.Children.Add(_readabilityStrip);

            _readabilityHint.Foreground = ThemeService.Brush("TextSecondaryBrush");
            _materials.Children.Add(_readabilityHint);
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
                button.CornerRadius = new CornerRadius(8);
                button.BorderBrush = selected ? _glassBrushes.BorderHover : _glassBrushes.Border;
                button.Background = selected ? _glassBrushes.CardOn : _glassBrushes.Card;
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
            _mainOnlyGlass.IsOn = Current.MainWindowOnlyLiveGlass;
            _live.Visibility = Current.Finish == WindowFinish.Glass ? Visibility.Visible : Visibility.Collapsed;
            _liveToggleGrid.SyncVisibilityFromChildren();
            var liveOptionsVisibility = Current.Finish == WindowFinish.Glass && Current.RealtimeGlass && DesktopGlass.Available
                ? Visibility.Visible : Visibility.Collapsed;
            _freeze.Visibility = liveOptionsVisibility;
            _mainOnlyGlass.Visibility = liveOptionsVisibility;
            _liveOptionsToggleGrid.SyncVisibilityFromChildren();
            SyncGlassMessage();
            for (int i = 0; i < _mixers.Count; i++)
            {
                var (bar, get) = _mixers[i];
                bar.Visibility = Current.Finish == WindowFinish.Solid || (i > 0 && Current.Finish == WindowFinish.Mica)
                    || (i >= 3 && Current.Finish != WindowFinish.Glass) || (i == 4 && (!Current.RealtimeGlass || !DesktopGlass.Available)) ? Visibility.Collapsed : Visibility.Visible;
                bar.Value = get(Current);
            }
            _resetMaterials.Visibility = Current.Finish == WindowFinish.Solid ? Visibility.Collapsed : Visibility.Visible;
            SyncRailMaterials();
        }

        private void SyncRailMaterials()
        {
            bool follow = Current.RailFollowWindowMaterial;
            _railModeStrip.SelectedIndex = follow ? 0 : 1;
            _railCustomPanel.Visibility = follow ? Visibility.Collapsed : Visibility.Visible;
            _railTranslucent.IsOn = Current.RailTranslucent;
            _railSurfaceBar.Value = Current.RailSurface;
            _railSurfaceBar.IsEnabled = Current.RailTranslucent;
            _railArtBar.Value = Current.RailArtworkOpacity;
            string hint = follow
                ? themes.Translucent
                    ? "侧栏透明效果跟随当前窗口设置。"
                    : Current.Finish == WindowFinish.Solid && !Current.LowMemory
                        ? "当前窗口为纯色，侧栏保持不透明。可切换为“单独调整侧栏”单独开启。"
                        : "低占用模式或系统设置已禁用透明效果，侧栏保持不透明。"
                : Current.RailTranslucent
                    ? !themes.RailTranslucent
                        ? "低占用模式或系统设置已禁用透明效果，侧栏保持不透明。"
                        : themes.RailBackdropActive
                            ? "仅侧栏启用模糊透明，主内容区保持纯色。"
                            : "可独立调整侧栏底板透光与配图不透明度。"
                    : "侧栏底板使用纯色，配图不透明度仍可调整。";
            _railHint.Text = UiText.Get(hint);
            SyncTextReadability();
        }

        private void SyncTextReadability()
        {
            var mode = Current.TextReadability;
            _readabilityStrip.SelectedIndex = mode switch
            {
                TextReadabilityMode.AlwaysShadow => 1,
                TextReadabilityMode.Off => 2,
                _ => 0
            };

            string hint = themes.IsHighContrast
                ? "高对比度模式下不创建文字阴影，保持系统对比字色。"
                : Current.LowMemory
                    ? "低占用模式下不创建文字阴影，仅保留高对比字色。"
                    : mode switch
                    {
                        TextReadabilityMode.AlwaysShadow => "始终为横幅与侧栏文字添加柔和阴影，并自动选择高对比字色。",
                        TextReadabilityMode.Off => "不添加文字阴影，保持当前主题默认字色。",
                        _ => "自动调整文字颜色，必要时添加柔和阴影。"
                    };
            _readabilityHint.Text = UiText.Get(hint);
        }
    }
}
