using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using Windows.Storage.Streams;
using Windows.UI;

namespace WallArchivist.Views;

// Wallpaper themes paint the artwork across the whole sidebar, topped by a pane-tinted readability scrim
// that adapts to light/dark mode and to how bright the artwork is. Built-in scenes keep their small
// decorative strip at the bottom, faded through its own alpha so glass never shows a seam.
internal sealed class RailBackdrop
{
    private const float StripHeight = 192;
    private readonly FrameworkElement _host;
    private LoadedImageSurface? _surface;
    private IRandomAccessStream? _stream;
    private CompositionSurfaceBrush? _paint;
    private CompositionLinearGradientBrush? _ramp;
    private CompositionMaskBrush? _mask;
    private CompositionLinearGradientBrush? _scrimBrush;
    private ContainerVisual? _root;
    private SpriteVisual? _art;
    private SpriteVisual? _scrim;
    private string? _key;
    private bool _full;
    private (bool Translucent, bool Light, Color Tint, double Luma,
        WindowFinish Finish, int Surface,
        bool FollowWindow, bool RailTranslucent, int RailSurface, int RailArtOpacity,
        bool DarkInk, bool UseShadow)? _look;
    private float _x, _y;
    private int _loadGeneration;
    private bool _released;
    private (AppearanceSettings Prefs, bool Translucent)? _pendingLook;

    internal RailBackdrop(FrameworkElement host)
    {
        _host = host;
        host.SizeChanged += (_, _) => Layout();
        host.Unloaded += (_, _) => Release();
    }

    internal void Release()
    {
        _released = true;
        _loadGeneration++;
        try { ElementCompositionPreview.SetElementChildVisual(_host, null); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
        _root?.Children.RemoveAll();
        _art?.Dispose();
        _art = null;
        _scrim?.Dispose();
        _scrim = null;
        _root?.Dispose();
        _root = null;
        _scrimBrush?.Dispose();
        _scrimBrush = null;
        _mask?.Dispose();
        _mask = null;
        _ramp?.Dispose();
        _ramp = null;
        _paint?.Dispose();
        _paint = null;
        if (_surface is not null)
        {
            _surface.LoadCompleted -= Surface_LoadCompleted;
            try { _surface.Dispose(); }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
            _surface = null;
        }
        if (_stream is not null)
        {
            var stream = _stream;
            _stream = null;
            try { stream.Dispose(); }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException or IOException) { }
        }
        _key = null;
        _look = null;
        _pendingLook = null;
    }

    private void Surface_LoadCompleted(LoadedImageSurface sender, LoadedImageSourceLoadCompletedEventArgs args)
    {
        if (_released || !ReferenceEquals(sender, _surface)) return;
        sender.LoadCompleted -= Surface_LoadCompleted;
        // Release encoded image stream as soon as WIC finishes uploading to the GPU surface.
        if (_stream is not null)
        {
            var stream = _stream;
            _stream = null;
            try { stream.Dispose(); }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException or IOException) { }
        }
    }

    internal void Show(AppearanceSettings prefs, string? atlas, ThemeArtwork? draft, bool enabled, bool translucent = false)
    {
        if (App.Current.IsExiting) return;
        string? key = enabled && prefs.RailVisible ? prefs.Personal ? prefs.ArtworkId : atlas : null;
        if (key is null)
            draft?.ClearRailBytes();
        if (_key != key)
        {
            Release();
            _released = false;
            _key = key;
            if (key is null) return;
            _full = prefs.Personal;
            var maxSize = _full ? FullHeightDecodeSize(prefs.ArtworkAspect) : new Windows.Foundation.Size(512, 512);
            bool loaded = false;
            if (draft?.Id == key && draft.Png is { Length: > 0 } png)
            {
                _pendingLook = (prefs, translucent);
                _ = StartStreamFromBytesAsync(png, key, maxSize, prefs, translucent, _loadGeneration);
                return;
            }
            else if (draft?.Id == key && draft.TakeRailBytes() is { Length: > 0 } railBytes)
            {
                // Always stream transient desktop-follow frames instead of StartLoadFromUri so WinUI's
                // process-wide URI bitmap cache never pins an older WallpaperEngineOverride.jpg.
                _pendingLook = (prefs, translucent);
                _ = StartStreamFromBytesAsync(railBytes, key, maxSize, prefs, translucent, _loadGeneration);
                return;
            }
            else if (draft?.Id == key && (draft.EffectiveSourcePath ?? draft.ResolveCachedImagePath()) is { Length: > 0 } srcPath)
            {
                _pendingLook = (prefs, translucent);
                _ = StartStreamFromFileAsync(srcPath, key, maxSize, prefs, translucent, _loadGeneration);
                return;
            }
            else if (draft?.Id == key && draft.HasVideoSource)
            {
                _pendingLook = (prefs, translucent);
                _ = LoadVideoFrameFallbackAsync(draft, key, maxSize, prefs, translucent, _loadGeneration);
                return;
            }
            else
            {
                var file = prefs.Personal ? AppearanceSettings.ArtworkPath(LocalDataPaths.ProfileDirectory, key)
                    : Path.Combine(AppContext.BaseDirectory, "Assets", "Themes", key + ".png");
                loaded = TryStartFromUri(file, maxSize);
            }

            if (!loaded || _surface is null)
            {
                _key = null;
                return;
            }
            BuildVisualTree();
        }
        if (_paint is null)
        {
            if (_key is not null) _pendingLook = (prefs, translucent);
            return;
        }
        _pendingLook = null;
        ApplyLookAndLayout(prefs, translucent);
    }

    private void BuildVisualTree()
    {
        if (_surface is null) return;
        var compositor = ElementCompositionPreview.GetElementVisual(_host).Compositor;
        _paint = compositor.CreateSurfaceBrush(_surface);
        _paint.Stretch = CompositionStretch.UniformToFill;
        _root = compositor.CreateContainerVisual();
        _art = compositor.CreateSpriteVisual();
        if (_full)
        {
            _art.Brush = _paint;
            _scrimBrush = compositor.CreateLinearGradientBrush();
            _scrimBrush.StartPoint = new(.5f, 0);
            _scrimBrush.EndPoint = new(.5f, 1);
            _scrim = compositor.CreateSpriteVisual();
            _scrim.Brush = _scrimBrush;
        }
        else
        {
            _ramp = compositor.CreateLinearGradientBrush();
            _ramp.StartPoint = new(.5f, 0);
            _ramp.EndPoint = new(.5f, 1);
            _mask = compositor.CreateMaskBrush();
            _mask.Source = _paint;
            _mask.Mask = _ramp;
            _art.Brush = _mask;
        }
        _root.Children.InsertAtTop(_art);
        if (_scrim is not null) _root.Children.InsertAtTop(_scrim);
        ElementCompositionPreview.SetElementChildVisual(_host, _root);
    }

    private void ApplyLookAndLayout(AppearanceSettings prefs, bool translucent)
    {
        if (_paint is null) return;
        ApplyLook(prefs, translucent);
        _paint.HorizontalAlignmentRatio = _x = prefs.Personal ? prefs.RailX / 100f : .5f;
        _paint.VerticalAlignmentRatio = _y = prefs.Personal ? prefs.RailY / 100f : .5f;
        _paint.Scale = new(prefs.Personal ? prefs.RailZoom / 100f : 1);
        Layout();
    }

    private async Task LoadVideoFrameFallbackAsync(
        ThemeArtwork artwork,
        string key,
        Windows.Foundation.Size maxSize,
        AppearanceSettings prefs,
        bool translucent,
        int generation)
    {
        try
        {
            string? cachedPath = artwork.EffectiveSourcePath ?? artwork.ResolveCachedImagePath();
            byte[]? bytes = null;
            if (string.IsNullOrWhiteSpace(cachedPath))
                bytes = await artwork.ExtractVideoFrameBytesAsync();

            if (_released || generation != _loadGeneration || _key != key || !_host.IsLoaded || _host.XamlRoot is null || App.Current.IsExiting)
                return;

            if (!string.IsNullOrWhiteSpace(cachedPath))
                await StartStreamFromFileAsync(cachedPath, key, maxSize, prefs, translucent, generation);
            else if (bytes is { Length: > 0 })
                await StartStreamFromBytesAsync(bytes, key, maxSize, prefs, translucent, generation);
            else
                _key = null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"RailBackdrop video fallback skipped: {ex.Message}");
            if (generation == _loadGeneration && _key == key)
                _key = null;
        }
    }

    private Task StartStreamFromBytesAsync(
        byte[] bytes,
        string key,
        Windows.Foundation.Size maxSize,
        AppearanceSettings prefs,
        bool translucent,
        int generation) =>
        StartNativeStreamAsync(
            async () => await ThemeArtwork.ToNativeMemoryStreamAsync(bytes),
            key, maxSize, prefs, translucent, generation,
            sourceLabel: "memory stream",
            validateSize: false);

    private Task StartStreamFromFileAsync(
        string srcPath,
        string key,
        Windows.Foundation.Size maxSize,
        AppearanceSettings prefs,
        bool translucent,
        int generation) =>
        StartNativeStreamAsync(
            () => ThemeArtwork.OpenNativeReadStreamAsync(srcPath),
            key, maxSize, prefs, translucent, generation,
            sourceLabel: $"file '{srcPath}'",
            validateSize: true);

    private async Task StartNativeStreamAsync(
        Func<Task<IRandomAccessStream>> openStreamAsync,
        string key,
        Windows.Foundation.Size maxSize,
        AppearanceSettings prefs,
        bool translucent,
        int generation,
        string sourceLabel,
        bool validateSize)
    {
        IRandomAccessStream? stream = null;
        try
        {
            stream = await openStreamAsync();
            if (_released || generation != _loadGeneration || _key != key || App.Current.IsExiting)
                return;
            if (validateSize && !NativeImageStreamGuard.IsReadableSize(stream.Size))
            {
                _key = null;
                return;
            }
            if (!TryStartFromNativeStream(stream, maxSize))
            {
                _key = null;
                return;
            }
            stream = null;
            BuildVisualTree();
            var applied = _pendingLook ?? (prefs, translucent);
            _pendingLook = null;
            ApplyLookAndLayout(applied.Prefs, applied.Translucent);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"RailBackdrop {sourceLabel} load failed: {ex.Message}");
            if (!_released && generation == _loadGeneration && _key == key)
            {
                if (stream is null)
                    Release();
                else
                    _key = null;
            }
        }
        finally
        {
            stream?.Dispose();
        }
    }

    private bool TryStartFromNativeStream(IRandomAccessStream stream, Windows.Foundation.Size maxSize)
    {
        try
        {
            if (stream.Position != 0)
                stream.Seek(0);
            _stream = stream;
            _surface = LoadedImageSurface.StartLoadFromStream(stream, maxSize);
            _surface.LoadCompleted += Surface_LoadCompleted;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or COMException)
        {
            if (_surface is not null)
            {
                _surface.LoadCompleted -= Surface_LoadCompleted;
                _surface.Dispose();
                _surface = null;
            }
            _stream = null;
            System.Diagnostics.Debug.WriteLine($"RailBackdrop native stream load failed: {ex.Message}");
            return false;
        }
        catch
        {
            _stream = null;
            throw;
        }
    }

    private bool TryStartFromUri(string file, Windows.Foundation.Size maxSize)
    {
        try
        {
            _surface = LoadedImageSurface.StartLoadFromUri(new Uri(file), maxSize);
            return true;
        }
        catch (Exception ex) when (ex is UriFormatException or IOException or UnauthorizedAccessException or NotSupportedException or COMException)
        {
            _surface?.Dispose();
            _surface = null;
            System.Diagnostics.Debug.WriteLine($"RailBackdrop URI load failed for {file}: {ex.Message}");
            return false;
        }
    }

    // Decode just tall enough for the sidebar (window height at ~0.75× physical pixels capped at 1440×960;
    // the scrim hides any softness) instead of decoding full 4K artwork for a 200-DIP rail.
    private Windows.Foundation.Size FullHeightDecodeSize(double artworkAspect)
    {
        double scale = _host.XamlRoot?.RasterizationScale ?? 1;
        double height = Math.Max(_host.ActualHeight, _host.XamlRoot?.Size.Height ?? 0);
        if (height < 1) height = 900;
        double aspect = double.IsFinite(artworkAspect) ? Math.Clamp(artworkAspect, .2, 6) : 16d / 9;
        double pixels = Math.Clamp(height * scale * .75, 420, 960);
        double width = Math.Min(pixels * aspect, 1440);
        double resolvedHeight = Math.Min(width / aspect, 960);
        return new(Math.Ceiling(width), Math.Ceiling(resolvedHeight));
    }

    internal void RefreshLook(AppearanceSettings prefs, bool translucent)
    {
        if (_paint is null) return;
        ApplyLook(prefs, translucent);
    }

    private void ApplyLook(AppearanceSettings prefs, bool translucent)
    {
        var themes = ThemeService.Active;
        bool backdropAvailable = !themes.RailOverlayOpaque && (translucent || themes.RailBackdropActive);
        bool light = themes.Mode == ElementTheme.Light;
        var railReadability = themes.RailReadability;
        bool darkInk = railReadability.UseDarkInk;
        var normalized = prefs.Normalize();
        var rail = RailTransparencyMath.Compute(backdropAvailable, themes.Finish, normalized);
        var tint = themes.CanvasColor;
        double luma = ArtworkLuma(prefs.ArtworkTint);
        if (_full && themes.ShowScene && prefs.Personal)
        {
            // Match scrim direction to the chosen adaptive ink instead of slapping a muddy dark gray
            // overlay across bright white artwork (or washing out white text with a white scrim).
            // Never paint a pale-white scrim on a Dark Mode translucent sidebar — over a dark desktop
            // or IDE window that turns the glass rail into muddy beige-white fog.
            double regionPerceptual = Math.Clamp(themes.CurrentReadabilityStats.Rail.MeanLuma, 0d, 1d);
            luma = regionPerceptual <= 0.04045 ? regionPerceptual / 12.92 : Math.Pow((regionPerceptual + 0.055) / 1.055, 2.4);
            if (darkInk && !light && !rail.IsTranslucent)
                tint = Color.FromArgb(255, 244, 246, 250);
            else if (!darkInk && light)
                tint = Color.FromArgb(255, 18, 22, 30);
        }
        var look = (backdropAvailable, light, tint, luma, themes.Finish, normalized.Surface,
            normalized.RailFollowWindowMaterial, normalized.RailTranslucent, normalized.RailSurface, normalized.RailArtworkOpacity,
            darkInk, railReadability.UseShadow);
        if (_look == look) return;
        _look = look;
        var compositor = ElementCompositionPreview.GetElementVisual(_host).Compositor;
        if (_full)
        {
            if (_art is not null) _art.Opacity = rail.ArtOpacity;
            if (_scrimBrush is null) return;
            _scrimBrush.ColorStops.Clear();
            // When Zone 2 chose dark charcoal ink on calm bright white opaque artwork (zero shadow), keep
            // the scrim ultra-gentle so the white wallpaper stays crisp and unmuddied.
            double brightMin = light ? TextReadabilityMath.BrightZoneMinLuma : TextReadabilityMath.DarkModeBrightZoneMinLuma;
            bool calmBrightDarkInk = darkInk && !railReadability.UseShadow && !rail.IsTranslucent
                && themes.CurrentReadabilityStats.Rail.MeanLuma > brightMin;
            double scrimScale = calmBrightDarkInk ? Math.Min(rail.ScrimScale, 0.22) : rail.ScrimScale;
            bool scrimLight = _full && themes.ShowScene && prefs.Personal
                ? (darkInk && (light || !rail.IsTranslucent))
                : light;
            foreach (var (pos, alpha) in RailTransparencyMath.ScrimProfile(scrimLight, luma, rail.IsTranslucent, scrimScale))
                _scrimBrush.ColorStops.Add(compositor.CreateColorGradientStop(pos,
                    Color.FromArgb((byte)Math.Round(alpha * 255), tint.R, tint.G, tint.B)));
            return;
        }
        if (_ramp is null) return;
        _ramp.ColorStops.Clear();
        // Peak softly in the upper-middle visual window (above the bottom nav buttons) and ease off
        // behind "Wallpaper Engine" & "Settings" so labels stay crisp without muddy overlap.
        var stops = RailTransparencyMath.StripStops;
        for (int i = 0; i < stops.Length; i++)
            _ramp.ColorStops.Add(compositor.CreateColorGradientStop(stops[i], Color.FromArgb(rail.StripAlphas[i], 255, 255, 255)));
    }

    /// <summary>Artwork opacity under the scrim; glass finishes let more desktop through.</summary>
    internal static float ArtOpacity(bool translucent) =>
        RailTransparencyMath.Compute(translucent, translucent ? WindowFinish.Acrylic : WindowFinish.Solid, new AppearanceSettings()).ArtOpacity;

    /// <summary>Relative luminance (0..1) of the artwork's dominant tint; mid-grey when unknown.</summary>
    internal static double ArtworkLuma(string? hex) => RailTransparencyMath.ArtworkLuma(hex);

    /// <summary>
    /// Pane-tinted scrim alpha along the sidebar height. Denser behind the brand row at the top and the
    /// Wallpaper Engine / Settings buttons at the bottom, lighter mid-rail so the artwork reads clearly.
    /// Bright artwork under white (dark-mode) labels, or dark artwork under dark (light-mode) labels,
    /// pushes the scrim up so text keeps its contrast in both themes.
    /// </summary>
    internal static (float Offset, double Alpha)[] ScrimProfile(bool light, double artworkLuma, bool translucent)
    {
        var rail = RailTransparencyMath.Compute(translucent, translucent ? WindowFinish.Acrylic : WindowFinish.Solid, new AppearanceSettings());
        return RailTransparencyMath.ScrimProfile(light, artworkLuma, rail.IsTranslucent, rail.ScrimScale);
    }

    private void Layout()
    {
        if (_root is null || _art is null || _paint is null) return;
        float w = (float)_host.ActualWidth, h = (float)_host.ActualHeight;
        _root.Size = new(w, h);
        float artHeight = _full ? h : Math.Min(StripHeight, h);
        _art.Size = new(w, artHeight);
        _art.Offset = new(0, h - artHeight, 0);
        if (_scrim is not null) _scrim.Size = new(w, h);
        _paint.CenterPoint = _art.Size * new System.Numerics.Vector2(_x, _y);
    }
}
