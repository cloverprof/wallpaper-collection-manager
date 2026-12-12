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
    private SpriteVisual? _sprite;
    private string? _key;
    private float _x, _y;

    internal RailBackdrop(FrameworkElement host)
    {
        _host = host;
        host.SizeChanged += (_, _) => Layout();
    }

    internal void Show(AppearanceSettings prefs, string? atlas, ThemeArtwork? draft, bool enabled)
    {
        string? key = enabled && prefs.RailVisible ? prefs.Personal ? prefs.ArtworkId : atlas : null;
        if (_key != key)
        {
            ElementCompositionPreview.SetElementChildVisual(_host, null);
            _sprite?.Dispose();
            _sprite = null;
            _paint?.Dispose();
            _paint = null;
            _surface?.Dispose();
            _stream?.Dispose();
            _stream = null;
            _surface = null;
            _key = key;
            if (key is null) return;
            var maxSize = new Windows.Foundation.Size(1200, 1200);
            if (draft?.Id == key)
            {
                _stream = new MemoryStream(draft.Png, writable: false).AsRandomAccessStream();
                _surface = LoadedImageSurface.StartLoadFromStream(_stream, maxSize);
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
            var ramp = compositor.CreateLinearGradientBrush();
            ramp.StartPoint = new(.5f, 0);
            ramp.EndPoint = new(.5f, 1);
            foreach (var (pos, opacity) in new (float, byte)[] { (0,0), (.1f,1), (.32f,20), (.64f,69), (.8f,84), (1,53) })
                ramp.ColorStops.Add(compositor.CreateColorGradientStop(pos, Color.FromArgb(opacity, 255, 255, 255)));
            var mask = compositor.CreateMaskBrush();
            mask.Source = _paint;
            mask.Mask = ramp;
            _sprite = compositor.CreateSpriteVisual();
            _sprite.Brush = mask;
            ElementCompositionPreview.SetElementChildVisual(_host, _sprite);
        }
        if (_paint is null) return;
        _paint.HorizontalAlignmentRatio = _x = prefs.Personal ? prefs.RailX / 100f : .5f;
        _paint.VerticalAlignmentRatio = _y = prefs.Personal ? prefs.RailY / 100f : .5f;
        _paint.Scale = new(prefs.Personal ? prefs.RailZoom / 100f : 1);
        Layout();
    }

    private void Layout()
    {
        if (_sprite is null || _paint is null) return;
        _sprite.Size = new((float)_host.ActualWidth, (float)_host.ActualHeight);
        _paint.CenterPoint = _sprite.Size * new System.Numerics.Vector2(_x, _y);
    }
}
