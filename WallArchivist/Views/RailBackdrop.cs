using System.IO;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using Windows.Storage.Streams;
using Windows.UI;

namespace WallArchivist.Views;

// Fade the artwork itself. Painting over it with the pane's flat color leaves a seam on glass.
internal sealed class RailBackdrop
{
    private readonly FrameworkElement _host;
    private LoadedImageSurface? _surface;
    private IRandomAccessStream? _stream;
    private CompositionSurfaceBrush? _paint;
    private CompositionLinearGradientBrush? _ramp;
    private CompositionMaskBrush? _mask;
    private SpriteVisual? _sprite;
    private string? _key;
    private bool _translucent;
    private float _x, _y;

    internal RailBackdrop(FrameworkElement host)
    {
        _host = host;
        host.SizeChanged += (_, _) => Layout();
    }

    internal void Release()
    {
        ElementCompositionPreview.SetElementChildVisual(_host, null);
        _sprite?.Dispose();
        _sprite = null;
        _mask?.Dispose();
        _mask = null;
        _ramp?.Dispose();
        _ramp = null;
        _paint?.Dispose();
        _paint = null;
        if (_surface is not null)
        {
            _surface.LoadCompleted -= Surface_LoadCompleted;
            _surface.Dispose();
            _surface = null;
        }
        _stream?.Dispose();
        _stream = null;
        _key = null;
    }

    private void Surface_LoadCompleted(LoadedImageSurface sender, LoadedImageSourceLoadCompletedEventArgs args)
    {
        if (!ReferenceEquals(sender, _surface)) return;
        sender.LoadCompleted -= Surface_LoadCompleted;
        // Release encoded image stream as soon as WIC finishes uploading to the GPU surface.
        _stream?.Dispose();
        _stream = null;
    }

    internal void Show(AppearanceSettings prefs, string? atlas, ThemeArtwork? draft, bool enabled, bool translucent = false)
    {
        string? key = enabled && prefs.RailVisible ? prefs.Personal ? prefs.ArtworkId : atlas : null;
        if (key is null) draft?.ClearRailBytes();
        if (_key != key)
        {
            Release();
            _key = key;
            if (key is null) return;
            // RailArt is ~187-221x192 DIPs; 512px max is >2x retina while using ~5.5x less memory than 1200px.
            var maxSize = new Windows.Foundation.Size(512, 512);
            if (draft?.Id == key && draft.Png is { } png)
            {
                _stream = new MemoryStream(png, writable: false).AsRandomAccessStream();
                _surface = LoadedImageSurface.StartLoadFromStream(_stream, maxSize);
                _surface.LoadCompleted += Surface_LoadCompleted;
            }
            else if (draft?.Id == key && draft.TakeRailBytes() is { } railBytes)
            {
                // Always stream transient desktop-follow frames instead of StartLoadFromUri so WinUI's
                // process-wide URI bitmap cache never pins an older WallpaperEngineOverride.jpg.
                _stream = new MemoryStream(railBytes, writable: false).AsRandomAccessStream();
                _surface = LoadedImageSurface.StartLoadFromStream(_stream, maxSize);
                _surface.LoadCompleted += Surface_LoadCompleted;
            }
            else if (draft?.Id == key && draft.SourcePath is { } srcPath)
            {
                if (!TryStartStreamFromFile(srcPath, maxSize))
                {
                    _key = null;
                    return;
                }
            }
            else
            {
                var file = prefs.Personal ? AppearanceSettings.ArtworkPath(LocalDataPaths.ProfileDirectory, key)
                    : Path.Combine(AppContext.BaseDirectory, "Assets", "Themes", key + ".png");
                _surface = LoadedImageSurface.StartLoadFromUri(new Uri(file), maxSize);
            }
            var compositor = ElementCompositionPreview.GetElementVisual(_host).Compositor;
            _paint = compositor.CreateSurfaceBrush(_surface);
            _paint.Stretch = CompositionStretch.UniformToFill;
            _ramp = compositor.CreateLinearGradientBrush();
            _ramp.StartPoint = new(.5f, 0);
            _ramp.EndPoint = new(.5f, 1);
            ApplyRampStops(compositor, translucent);
            _mask = compositor.CreateMaskBrush();
            _mask.Source = _paint;
            _mask.Mask = _ramp;
            _sprite = compositor.CreateSpriteVisual();
            _sprite.Brush = _mask;
            ElementCompositionPreview.SetElementChildVisual(_host, _sprite);
        }
        else if (_ramp is not null && _translucent != translucent)
        {
            ApplyRampStops(ElementCompositionPreview.GetElementVisual(_host).Compositor, translucent);
        }
        if (_paint is null) return;
        _paint.HorizontalAlignmentRatio = _x = prefs.Personal ? prefs.RailX / 100f : .5f;
        _paint.VerticalAlignmentRatio = _y = prefs.Personal ? prefs.RailY / 100f : .5f;
        _paint.Scale = new(prefs.Personal ? prefs.RailZoom / 100f : 1);
        Layout();
    }

    private bool TryStartStreamFromFile(string srcPath, Windows.Foundation.Size maxSize)
    {
        FileStream? fileStream = null;
        try
        {
            fileStream = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fileStream.Length == 0 || fileStream.Length > 64 * 1024 * 1024)
            {
                fileStream.Dispose();
                return false;
            }
            // Stream directly from OS file buffer to WIC (zero managed LOH MemoryStream copy);
            // Surface_LoadCompleted disposes _stream as soon as GPU upload finishes.
            _stream = fileStream.AsRandomAccessStream();
            fileStream = null;
            _surface = LoadedImageSurface.StartLoadFromStream(_stream, maxSize);
            _surface.LoadCompleted += Surface_LoadCompleted;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            fileStream?.Dispose();
            _stream?.Dispose();
            _stream = null;
            System.Diagnostics.Debug.WriteLine($"RailBackdrop stream read failed for {srcPath}: {ex.Message}");
            return false;
        }
    }

    private void ApplyRampStops(Compositor compositor, bool translucent)
    {
        if (_ramp is null) return;
        _translucent = translucent;
        _ramp.ColorStops.Clear();
        // Peak softly in the upper-middle visual window (above the bottom nav buttons) and ease off
        // behind "Wallpaper Engine" & "Settings" so labels stay crisp without muddy overlap.
        (float Pos, byte Alpha)[] stops = translucent
            ? [(0f, 0), (.12f, 4), (.30f, 22), (.54f, 28), (.74f, 16), (.90f, 8), (1f, 4)]
            : [(0f, 0), (.12f, 6), (.30f, 32), (.54f, 42), (.74f, 24), (.90f, 12), (1f, 6)];
        foreach (var (pos, alpha) in stops)
            _ramp.ColorStops.Add(compositor.CreateColorGradientStop(pos, Color.FromArgb(alpha, 255, 255, 255)));
    }

    private void Layout()
    {
        if (_sprite is null || _paint is null) return;
        _sprite.Size = new((float)_host.ActualWidth, (float)_host.ActualHeight);
        _paint.CenterPoint = _sprite.Size * new System.Numerics.Vector2(_x, _y);
    }
}
