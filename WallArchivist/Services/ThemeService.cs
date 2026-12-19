using Microsoft.UI.Windowing;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace WallArchivist.Services;

public interface IThemeService : IDisposable
{
    void ApplyThemeTo(FrameworkElement root);
    void SetPreference(ThemePreference pref);
    ThemePreference GetPreference();
}

public sealed class ThemeService : IThemeService
{
    private readonly UISettings _ui = new();
    private readonly AccessibilitySettings _accessibility = new();
    private FrameworkElement? _root;
    internal AppearanceSettings Persisted { get; private set; }
    internal AppearanceSettings Current { get; private set; }
    internal static ThemeService Active => (ThemeService)App.Current.Services.GetService(typeof(IThemeService))!;
    internal event EventHandler? ThemeChanged;
    internal bool Animations => !Current.LowMemory && _ui.AnimationsEnabled && !_accessibility.HighContrast;
    internal bool ShowScene => !Current.LowMemory && !_accessibility.HighContrast && Current.Theme.Atlas is not null;
    internal ElementTheme Mode { get; private set; }
    internal Color CanvasColor { get; private set; }
    internal Color AccentColor { get; private set; }
    internal WindowFinish Finish { get; private set; }
    internal bool Translucent => Finish != WindowFinish.Solid;
    internal bool RailBackdropActive { get; private set; }
    internal bool RailTranslucent => RailTransparencyMath.IsRailTranslucent(Translucent || RailBackdropActive, Finish, Current);
    private SystemBackdrop? _backdrop;
    internal DesktopGlass Glass { get; } = new();
    private bool _hidden;
    private bool _ready;

    internal void StartBackdrop()
    {
        _ready = true;
        if (Current.Finish != WindowFinish.Solid || (!Current.RailFollowWindowMaterial && Current.RailTranslucent))
            Apply(Current);
    }

    internal void PauseGlass(bool pause)
    {
        if (_hidden == pause) return;
        _hidden = pause;
        if (pause) Glass.Stop();
        else if (Current.Finish == WindowFinish.Glass && Current.RealtimeGlass) Refresh();
    }

    private void GlassChanged()
    {
        Refresh();
    }

    private void ApplyFinish(bool highContrast, bool day)
    {
        if (_root is null || !_ready) return;
        var window = App.Current.MainWindow;
        var finish = highContrast || Current.LowMemory || !_ui.AdvancedEffectsEnabled ? WindowFinish.Solid : Current.Finish;
        bool railOnlyBackdrop = false;
        try
        {
            if (finish == WindowFinish.Mica && !MicaController.IsSupported()) finish = WindowFinish.Solid;
            bool live = finish == WindowFinish.Glass && Current.RealtimeGlass && !_hidden;
            if (!live) Glass.Stop();
            else
            {
                // Keep acrylic under the window until the first glass frame is presented.
                // In particular, an entirely covered window need not have a frame yet.
                live = Glass.Apply(window, Current, day) && Glass.Status > 0;
            }
            if (!live && (finish is WindowFinish.Acrylic or WindowFinish.Glass or WindowFinish.Blur) &&
                !DesktopAcrylicController.IsSupported()) finish = WindowFinish.Solid;
            railOnlyBackdrop = finish == WindowFinish.Solid
                && !highContrast && !Current.LowMemory && _ui.AdvancedEffectsEnabled
                && !Current.RailFollowWindowMaterial && Current.RailTranslucent
                && DesktopAcrylicController.IsSupported();
            SystemBackdrop? next = finish switch
            {
                WindowFinish.Solid when railOnlyBackdrop => _backdrop as FrostedBackdrop ?? new FrostedBackdrop(),
                WindowFinish.Solid => null,
                WindowFinish.Glass when live => _backdrop as GlassUnderlay ?? new GlassUnderlay(),
                WindowFinish.Mica => _backdrop as MicaBackdrop ?? new MicaBackdrop(),
                _ => _backdrop as FrostedBackdrop ?? new FrostedBackdrop()
            };
            if (next is FrostedBackdrop acrylic) acrylic.Configure(Current, CanvasColor, day);
            if (!ReferenceEquals(_backdrop, next)) window.SystemBackdrop = next;
            _backdrop = next;
            Finish = finish;
            RailBackdropActive = railOnlyBackdrop;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(e);
            Glass.Stop(true);
            Finish = WindowFinish.Solid;
            RailBackdropActive = false;
            _backdrop = window.SystemBackdrop = null;
        }
    }

    // Only the selected scene and the editor share an image. A cancelled draft never reaches disk.
    internal ThemeArtwork? Draft { get; set; }
    internal ThemeArtwork? Followed { get; set; }
    internal string? FollowedWallpaperKey { get; set; }
    internal ThemePalette? DesktopPalette { get; set; }
    private string? _loadedId;
    private Microsoft.UI.Xaml.Media.Imaging.BitmapImage? _art;
    internal Microsoft.UI.Xaml.Media.Imaging.BitmapImage Artwork(string id)
    {
        if (Draft?.Id == id) return Draft.Image;
        if (Followed?.Id == id) return Followed.Image;
        if (_art is not null && _loadedId == id) return _art;
        _loadedId = id;
        return _art = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage
        {
            AutoPlay = false,
            DecodePixelWidth = (int)ThemeArtwork.MaxDisplayWidth,
            DecodePixelType = Microsoft.UI.Xaml.Media.Imaging.DecodePixelType.Physical,
            CreateOptions = Microsoft.UI.Xaml.Media.Imaging.BitmapCreateOptions.IgnoreImageCache,
            UriSource = new Uri(AppearanceSettings.ArtworkPath(LocalDataPaths.ProfileDirectory, id))
        };
    }

    internal void ReleaseArtworkCache()
    {
        _art = null;
        _loadedId = null;
    }

    internal void RecordPersisted(AppearanceSettings settings) => Persisted = settings.Normalize();

    internal void SetAutoCheckUpdates(bool enabled)
    {
        string directory = LocalDataPaths.ProfileDirectory;
        var toDisk = AppearanceSettings.Read(directory) with { AutoCheckUpdates = enabled };
        toDisk.Save(directory);
        Persisted = toDisk.Normalize();
        Current = Current with { AutoCheckUpdates = enabled };
    }

    public ThemeService()
    {
        Persisted = Current = AppearanceSettings.Read(LocalDataPaths.ProfileDirectory);
        UiSoundService.Shared.Configure(Current);
        Glass.Changed += GlassChanged;
        _ui.ColorValuesChanged += ColorsChanged;
        _ui.AdvancedEffectsEnabledChanged += EffectsChanged;
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)) _ui.AnimationsEnabledChanged += MotionChanged;
    }

    public void ApplyThemeTo(FrameworkElement root)
    {
        _root = root;
        Apply(Current);
    }

    public ThemePreference GetPreference() => Current.Mode;
    public void SetPreference(ThemePreference pref) => Apply(Current with { Mode = pref, Background = null });

    private void ColorsChanged(UISettings sender, object args) => Refresh();
    private void EffectsChanged(UISettings sender, object args) => Refresh();
    private void MotionChanged(UISettings sender, object args) => Refresh();
    private void Refresh() => _root?.DispatcherQueue.TryEnqueue(() => Apply(Current));

    internal static SolidColorBrush Brush(string key) => (SolidColorBrush)App.Current.Resources[key];
    internal static Color Parse(string hex)
    {
        int rgb = Convert.ToInt32(hex, 16);
        return Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    }

    private static Color Mix(Color a, Color b, double amount)
    {
        byte Blend(byte from, byte to) => (byte)Math.Round(from + (to - from) * amount);
        return Color.FromArgb(255, Blend(a.R, b.R), Blend(a.G, b.G), Blend(a.B, b.B));
    }

    private static double Luminance(Color color)
    {
        static double Channel(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        return 0.2126 * Channel(color.R / 255d) + 0.7152 * Channel(color.G / 255d) + 0.0722 * Channel(color.B / 255d);
    }

    private static Color Readable(Color color, Color background, Color ink, double target)
    {
        double b = Luminance(background);
        for (int i = 0; i <= 20; i++)
        {
            Color sample = Mix(color, ink, i / 20d);
            double s = Luminance(sample);
            if ((Math.Max(s, b) + .05) / (Math.Min(s, b) + .05) >= target) return sample;
        }
        return ink;
    }

    private static Color ToColor(RgbColor rgb) => Color.FromArgb(255, rgb.R, rgb.G, rgb.B);

    internal void Apply(AppearanceSettings settings)
    {
        Current = settings.Normalize();
        UiSoundService.Shared.Configure(Current);
        var theme = Current.Theme;
        bool highContrast = _accessibility.HighContrast;
        Color system = _ui.GetColorValue(UIColorType.Background);
        bool day = Current.Mode == ThemePreference.Light ||
            (Current.Mode == ThemePreference.FollowSystem && Luminance(system) > .5);
        if (!Current.Personal || !ShowScene || _loadedId != Current.ArtworkId) _art = null;
        ThemePalette? activePalette = Current.LowMemory && Current.FollowWallpaper && DesktopPalette is { } desktop ? desktop
            : Current.Personal && Draft is { Palette: { } draftPalette } && Draft.Id == Current.ArtworkId ? draftPalette
            : Current.Personal && Followed is { Palette: { } followedPalette } && Followed.Id == Current.ArtworkId ? followedPalette
            : null;
        Color canvas;
        Color accent;
        if (activePalette is not null)
        {
            var (synthesizedCanvas, synthesizedAccent) = ThemeVisualAnalyzer.SynthesizeColors(activePalette, day);
            canvas = ToColor(synthesizedCanvas);
            accent = ToColor(synthesizedAccent);
        }
        else if (Current.Personal && Current.ArtworkTint is { } hex)
        {
            var (synthesizedCanvas, synthesizedAccent) = ThemeVisualAnalyzer.SynthesizeFromHex(hex, Current.ArtworkAccent, day);
            canvas = ToColor(synthesizedCanvas);
            accent = ToColor(synthesizedAccent);
        }
        else
        {
            canvas = Parse(day ? theme.Day : theme.Night);
            accent = Parse(day ? theme.DayAccent : theme.NightAccent);
        }
        CanvasColor = highContrast ? system : Current.Background is { } background ? Parse(background) : canvas;
        day = Luminance(CanvasColor) > .179;
        Mode = day ? ElementTheme.Light : ElementTheme.Dark;
        if (_root is not null) _root.RequestedTheme = Mode;
        var ink = highContrast ? _ui.GetColorValue(UIColorType.Foreground) : day ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White;
        var fg = highContrast ? ink : Readable(Mix(ink, CanvasColor, .07), CanvasColor, ink, 7);
        var muted = highContrast ? ink : Readable(Mix(ink, CanvasColor, .31), CanvasColor, ink, 4.9);
        var surface = highContrast ? CanvasColor : Mix(CanvasColor, day ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black, .17);
        if (!highContrast && Luminance(CanvasColor) < .08) surface = Mix(CanvasColor, ink, .067);
        if (!highContrast && Luminance(CanvasColor) > .70) surface = Mix(CanvasColor, Microsoft.UI.Colors.White, .74);
        AccentColor = highContrast ? _ui.UIElementColor(UIElementType.Highlight) : Current.Accent is { } custom ? Parse(custom) : accent;
        var accentInk = highContrast ? _ui.UIElementColor(UIElementType.HighlightText)
            : Luminance(AccentColor) > .179 ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White;
        var accentText = Readable(AccentColor, surface, ink, 4.5);
        var line = highContrast ? ink : Color.FromArgb(32, ink.R, ink.G, ink.B);
        var side = highContrast ? CanvasColor : Mix(CanvasColor, surface, .55);
        void Paint(Color color, params string[] keys)
        {
            foreach (var key in keys) Brush(key).Color = color;
        }

        ApplyFinish(highContrast, day);
        Paint(CanvasColor, "BackgroundBrush");
        Paint(surface, "SurfaceBrush", "ContentDialogTopOverlay", "FlyoutPresenterBackground", "MenuFlyoutPresenterBackground", "ToolTipBackground");
        Paint(side, "SideBrush", "ContentDialogBackground");
        if (Translucent)
        {
            byte alpha = (byte)((Finish == WindowFinish.Glass ? 131 : 171) + Current.Surface * .78);
            Paint(Color.FromArgb(alpha, surface.R, surface.G, surface.B), "SurfaceBrush");
        }
        Paint(fg, "TextPrimaryBrush", "WallpaperTitleBrush", "ToolTipForeground");
        Paint(muted, "TextSecondaryBrush");
        Paint(line, "BorderBrush", "ContentDialogBorderBrush");
        Paint(accentText, "PrimaryBrush");
        Paint(Mix(side, accentText, day ? .13 : .17), "SelectionBrush");
        Paint(Luminance(accentText) > .179 ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White, "PrimaryActionForegroundBrush");
        Paint(AccentColor, "AccentFillColorDefaultBrush");
        Paint(Mix(AccentColor, accentInk == Microsoft.UI.Colors.Black ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black, .10), "AccentFillColorSecondaryBrush");
        Paint(Mix(AccentColor, accentInk == Microsoft.UI.Colors.Black ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black, .17), "AccentFillColorTertiaryBrush");
        Paint(accentInk, "TextOnAccentFillColorPrimaryBrush", "TextOnAccentFillColorSecondaryBrush");
        Paint(Readable(Parse(day ? "B12235" : "FF9C93"), surface, ink, 4.5), "ErrorBrush");
        UpdateCaption();
        ThemeChanged?.Invoke(this, EventArgs.Empty);
    }

    internal void UpdateCaption()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported() || App.Current.IsDockMode ||
            App.Current.MainWindow.AppWindow.Presenter is not OverlappedPresenter) return;
        var title = App.Current.MainWindow.AppWindow.TitleBar;
        // Let the same glass and wallpaper reach the native hover and snap buttons.
        bool extended = App.Current.MainWindow.ExtendsContentIntoTitleBar;
        var bg = extended ? Microsoft.UI.Colors.Transparent : Brush("SideBrush").Color;
        var fg = extended && ShowScene ? Microsoft.UI.Colors.White : Brush("TextPrimaryBrush").Color;
        title.BackgroundColor = title.ButtonBackgroundColor = title.InactiveBackgroundColor = title.ButtonInactiveBackgroundColor = bg;
        title.ForegroundColor = title.ButtonForegroundColor = title.ButtonHoverForegroundColor = title.ButtonPressedForegroundColor = fg;
        title.InactiveForegroundColor = title.ButtonInactiveForegroundColor = Color.FromArgb(196, fg.R, fg.G, fg.B);
        title.ButtonHoverBackgroundColor = Color.FromArgb(40, fg.R, fg.G, fg.B);
        title.ButtonPressedBackgroundColor = Color.FromArgb(66, fg.R, fg.G, fg.B);
    }

    public void Dispose()
    {
        Glass.Changed -= GlassChanged;
        Glass.Stop();
        _ui.ColorValuesChanged -= ColorsChanged;
        _ui.AdvancedEffectsEnabledChanged -= EffectsChanged;
        _backdrop = null;
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)) _ui.AnimationsEnabledChanged -= MotionChanged;
        _root = null;
    }
}
