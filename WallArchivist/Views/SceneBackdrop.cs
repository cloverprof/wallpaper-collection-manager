using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Services;
using Windows.Foundation;

namespace WallArchivist.Views;

// Artwork is an unmodified strip atlas. A single bitmap backs all the swatches from the same sheet.
internal sealed class SceneBackdrop : Grid
{
    private const int PeriodicTilePixels = 240; // 6 × 40 px exact halftone period; divides cleanly across 100/125/150/200/300% DPI.
    private const int FogMaxWidth = 960;
    private const int FogMaxHeight = 240;

    private readonly Canvas _viewport = new();
    private readonly RectangleGeometry _viewportClip = new();
    private readonly RectangleGeometry _inkTilesClip = new();
    private readonly Image _art = new() { Stretch = Stretch.Fill };
    private readonly Image _ink = new() { Stretch = Stretch.Fill };
    private readonly Canvas _inkTiles = new() { UseLayoutRounding = false };
    private readonly List<Image> _tilePool = [];
    private WriteableBitmap? _tileBitmap;
    private readonly bool _swatch;
    private SceneTheme? _theme;
    private AppearanceSettings? _custom;
    private readonly Border _shade = new() { Background = new SolidColorBrush(Microsoft.UI.Colors.Black), Opacity = 0 };
    private double _strength;
    private readonly List<Layer> _panels = [];
    private ContainerVisual? _collage;

    private sealed record Layer(
        LoadedImageSurface Image,
        CompositionSurfaceBrush Paint,
        CompositionLinearGradientBrush? Ramp,
        CompositionMaskBrush? Mask,
        SpriteVisual Visual,
        float Left,
        float Right)
    {
        internal void Dispose()
        {
            Visual.Dispose();
            Mask?.Dispose();
            Ramp?.Dispose();
            Paint.Dispose();
            Image.Dispose();
        }
    }

    private (string? Id, int Width, int Height) _rendered;
    private readonly DispatcherTimer _resize = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private XamlRoot? _root;
    private bool _suspended;
    private bool _layersDisposedOnUnload;

    internal SceneBackdrop(bool swatch = false)
    {
        _swatch = swatch;
        IsHitTestVisible = false;
        _viewport.Children.Add(_art);
        Children.Add(_viewport);
        if (!swatch) { Children.Add(_ink); Children.Add(_inkTiles); Children.Add(_shade); }
        SizeChanged += (_, _) => LayoutArt();
        if (!swatch)
        {
            Loaded += (_, _) =>
            {
                if (XamlRoot is { } root)
                {
                    if (_root is not null) _root.Changed -= RootChanged;
                    _root = root;
                    _root.Changed += RootChanged;
                }
                if (_layersDisposedOnUnload && !_suspended && !App.Current.IsExiting && _theme is { } theme)
                {
                    _layersDisposedOnUnload = false;
                    Show(theme, (int)Math.Round(_strength * 100), _art.Source as BitmapImage, _custom);
                    return;
                }
                LayoutArt();
            };
            Unloaded += (_, _) =>
            {
                if (_root is not null) _root.Changed -= RootChanged;
                _root = null;
                _resize.Stop();
                ClearInkVisuals();
                if (_panels.Count > 0) _layersDisposedOnUnload = true;
                DisposeLayers();
            };
            _resize.Tick += (_, _) => { _resize.Stop(); RenderInk(); };
        }
    }

    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => LayoutArt();

    internal static BitmapImage Load(string atlas, int width) => new()
    {
        DecodePixelWidth = width,
        DecodePixelType = DecodePixelType.Physical,
        CreateOptions = BitmapCreateOptions.IgnoreImageCache,
        AutoPlay = false,
        UriSource = new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "Themes", atlas + ".png"))
    };

    private void DisposeLayers()
    {
        _collage?.Children.RemoveAll();
        foreach (var layer in _panels) layer.Dispose();
        _panels.Clear();
        if (_collage is not null)
        {
            try { ElementCompositionPreview.SetElementChildVisual(_viewport, null); }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
            _collage.Dispose();
            _collage = null;
        }
    }

    private void ClearInkVisuals()
    {
        _ink.Source = null;
        _tileBitmap = null;
        for (int i = 0; i < _tilePool.Count; i++)
        {
            _tilePool[i].Source = null;
            _tilePool[i].Visibility = Visibility.Collapsed;
        }
        _rendered = default;
    }

    internal void ClearResources()
    {
        _resize.Stop();
        _art.Source = null;
        ClearInkVisuals();
        _theme = null;
        _custom = null;
        _layersDisposedOnUnload = false;
        DisposeLayers();
    }

    internal void SetSuspended(bool suspended)
    {
        if (_suspended == suspended) return;
        _suspended = suspended;
        if (suspended) ClearResources();
    }

    internal void Show(SceneTheme? theme, int texture = 0, BitmapImage? thumbnail = null, AppearanceSettings? custom = null)
    {
        if (_suspended || App.Current.IsExiting) return;
        _layersDisposedOnUnload = false;
        _custom = custom;
        _shade.Opacity = custom?.Shade / 100d ?? 0;
        if (custom?.Ink == "none") texture = 0;
        if (_theme?.Atlas != theme?.Atlas || (_art.Source is null && _panels.Count == 0))
        {
            _art.Source = null;
            DisposeLayers();
            if (theme?.Atlas is string atlas)
            {
                if (custom is not null || _swatch)
                    _art.Source = thumbnail ?? Load(atlas, 1536);
                else
                {
                    // Use soft masks to carry the original mist across the skyline. The railing and
                    // see-through grating occupy only the near edge. Keep the lake below the ridge.
                    switch (theme.Id)
                    {
                        case "city":
                            AddLayer("Tokyo", 0, .60f, 0, fill: true);
                            AddLayer("Horizon", 0, .60f, .65f, fill: true, sky: true);
                            AddLayer("Towers", .22f, .71f, .65f);
                            AddLayer("Lights", .40f, .815f, .53f);
                            AddLayer("Rail", .66f, .98f, .40f);
                            AddLayer("Grate", .86f, 1f, .38f);
                            break;
                        case "camp":
                            AddLayer("Beacon", 0, .47f, 0);
                            AddLayer("Moor", .34f, .89f, .26f, fill: true);
                            AddLayer("Lamp", .71f, 1f, .32f);
                            break;
                        case "prism":
                            AddLayer("Prism", 0, .77f, 0);
                            AddLayer("Facet", .65f, 1f, .32f);
                            break;
                        case "gilt":
                            AddLayer("Dust", 0, .53f, 0);
                            AddLayer("Orbit", .32f, 1f, .27f);
                            break;
                    }
                }
            }
        }
        if (custom is not null && _art.Source != thumbnail) _art.Source = thumbnail;
        _theme = theme;
        _strength = texture / 100d;
        _ink.Opacity = _strength;
        _inkTiles.Opacity = _strength;
        if (_strength == 0 || theme?.Atlas is null || _rendered.Id != (custom?.Ink ?? theme.Id))
        {
            _resize.Stop();
            ClearInkVisuals();
        }
        LayoutArt();
    }

    private void AddLayer(string name, float left, float right, float feather, bool fill = false, bool sky = false)
    {
        LoadedImageSurface? source = null;
        CompositionSurfaceBrush? paint = null;
        CompositionLinearGradientBrush? ramp = null;
        CompositionMaskBrush? mask = null;
        SpriteVisual? visual = null;
        try
        {
            var compositor = ElementCompositionPreview.GetElementVisual(_viewport).Compositor;
            if (_collage is null)
            {
                _collage = compositor.CreateContainerVisual();
                ElementCompositionPreview.SetElementChildVisual(_viewport, _collage);
            }
            var file = new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "Themes", name + ".png"));
            double scale = _root?.RasterizationScale ?? XamlRoot?.RasterizationScale ?? 1.0;
            double maxH = ActualHeight > 1 ? Math.Clamp(Math.Ceiling(ActualHeight * scale), 180, 360) : 360;
            double maxW = Math.Clamp(Math.Ceiling(maxH * 3.0), 640, 1280);
            source = LoadedImageSurface.StartLoadFromUri(file, new Size(maxW, maxH));
            paint = compositor.CreateSurfaceBrush(source);
            paint.Stretch = fill ? CompositionStretch.Fill : CompositionStretch.UniformToFill;
            paint.VerticalAlignmentRatio = name switch { "Towers" => .89f, "Prism" => .68f, "Moor" => .7f, _ => .53f };
            visual = compositor.CreateSpriteVisual();
            if (feather > 0)
            {
                ramp = compositor.CreateLinearGradientBrush();
                ramp.StartPoint = new(0, .5f);
                ramp.EndPoint = new(1, .5f);
                if (sky)
                {
                    ramp.StartPoint = new(.5f, .63f);
                    ramp.EndPoint = new(.5f, 0);
                }
                ramp.ColorStops.Add(compositor.CreateColorGradientStop(0, Microsoft.UI.Colors.Transparent));
                ramp.ColorStops.Add(compositor.CreateColorGradientStop(feather, Microsoft.UI.Colors.White));
                mask = compositor.CreateMaskBrush();
                mask.Source = paint;
                mask.Mask = ramp;
                visual.Brush = mask;
            }
            else visual.Brush = paint;
            _collage.Children.InsertAtTop(visual);
            _panels.Add(new Layer(source, paint, ramp, mask, visual, left, right));
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or IOException or UriFormatException)
        {
            visual?.Dispose();
            mask?.Dispose();
            ramp?.Dispose();
            paint?.Dispose();
            source?.Dispose();
            System.Diagnostics.Debug.WriteLine($"SceneBackdrop layer '{name}' skipped: {ex.Message}");
        }
    }

    private void LayoutArt()
    {
        if (_suspended || App.Current.IsExiting || _theme?.Atlas is null || ActualWidth < 1 || ActualHeight < 1) return;
        double w = ActualWidth, h = ActualHeight;
        var bounds = new Rect(0, 0, w, h);
        _viewportClip.Rect = bounds;
        if (!ReferenceEquals(_viewport.Clip, _viewportClip)) _viewport.Clip = _viewportClip;
        if (!_swatch)
        {
            _inkTilesClip.Rect = bounds;
            if (!ReferenceEquals(_inkTiles.Clip, _inkTilesClip)) _inkTiles.Clip = _inkTilesClip;
        }
        if (_panels.Count > 0)
        {
            foreach (var layer in _panels)
            {
                layer.Visual.Offset = new((float)w * layer.Left, 0, 0);
                layer.Visual.Size = new((float)w * (layer.Right - layer.Left), (float)h);
            }
        }
        else if (_custom is { } custom)
        {
            double width = Math.Max(w, h * custom.ArtworkAspect) * custom.Zoom / 100d;
            double height = width / custom.ArtworkAspect;
            _art.Width = width;
            _art.Height = height;
            Canvas.SetLeft(_art, (w - width) * custom.FocusX / 100);
            Canvas.SetTop(_art, (h - height) * custom.FocusY / 100);
        }
        else
        {
            int rows = 1;
            double aspect = _theme.Id switch { "city" => 1.78, "camp" => 1.20, "prism" => 2.08, "gilt" => 3.39, _ => 1.5 };
            double slice = Math.Max(h + 4, w / aspect);
            double width = slice * aspect;
            _art.Width = width;
            _art.Height = slice * rows;
            Canvas.SetLeft(_art, (w - width) * .69);
            Canvas.SetTop(_art, -_theme.Row * slice + (h - slice) * .52);
        }
        if (_swatch || _strength == 0) return;
        _resize.Stop();
        _resize.Start();
    }

    private void RenderInk()
    {
        if (_suspended || App.Current.IsExiting || _root is null || _strength == 0 || _theme?.Atlas is null) return;
        double scale = _root.RasterizationScale;
        double dipW = ActualWidth;
        double dipH = ActualHeight;
        int physW = (int)Math.Round(dipW * scale);
        int physH = (int)Math.Round(dipH * scale);
        string ink = _custom?.Ink ?? _theme.Id;
        if (physW < 1 || physH < 1 || dipW < 1 || dipH < 1) return;

        if (ink == "city")
        {
            // "city" includes a non-periodic directional fog gradient alongside grain; render at 0.5×
            // physical pixels bounded to 960×240 (~900 KB max vs 16 MB full-viewport) and stretch cleanly.
            for (int i = 0; i < _tilePool.Count; i++)
            {
                _tilePool[i].Source = null;
                _tilePool[i].Visibility = Visibility.Collapsed;
            }
            _tileBitmap = null;

            int w = Math.Clamp((physW + 1) / 2, 1, FogMaxWidth);
            int h = Math.Clamp((physH + 1) / 2, 1, FogMaxHeight);
            if (_rendered == (ink, w, h) && _ink.Source is not null) return;
            var bitmap = new WriteableBitmap(w, h);
            using (var stream = bitmap.PixelBuffer.AsStream()) DrawTexture(stream, w, h, ink);
            bitmap.Invalidate();
            _ink.Source = bitmap;
            _rendered = (ink, w, h);
            return;
        }

        // All other scenes use a 40-px periodic halftone screen + stochastic grain/flecks.
        // Render one 240×240 tile (~230 KB vs 16 MB) and repeat across the header with pooled Image elements.
        _ink.Source = null;
        if (_tileBitmap is null || _rendered.Id != ink || _rendered.Width != PeriodicTilePixels || _rendered.Height != PeriodicTilePixels)
        {
            var tile = new WriteableBitmap(PeriodicTilePixels, PeriodicTilePixels);
            using (var stream = tile.PixelBuffer.AsStream()) DrawTexture(stream, PeriodicTilePixels, PeriodicTilePixels, ink);
            tile.Invalidate();
            _tileBitmap = tile;
            _rendered = (ink, PeriodicTilePixels, PeriodicTilePixels);
        }

        double tileDip = PeriodicTilePixels / Math.Max(0.5, scale);
        int cols = Math.Max(1, (int)Math.Ceiling(dipW / tileDip));
        int rows = Math.Max(1, (int)Math.Ceiling(dipH / tileDip));
        int needed = Math.Min(cols * rows, 64);

        while (_tilePool.Count < needed)
        {
            var img = new Image { Stretch = Stretch.Fill, IsHitTestVisible = false };
            _tilePool.Add(img);
            _inkTiles.Children.Add(img);
        }

        int idx = 0;
        for (int r = 0; r < rows && idx < needed; r++)
        {
            double top = r * tileDip;
            for (int c = 0; c < cols && idx < needed; c++)
            {
                var img = _tilePool[idx++];
                img.Width = tileDip;
                img.Height = tileDip;
                Canvas.SetLeft(img, c * tileDip);
                Canvas.SetTop(img, top);
                if (!ReferenceEquals(img.Source, _tileBitmap)) img.Source = _tileBitmap;
                img.Visibility = Visibility.Visible;
            }
        }
        for (int i = idx; i < _tilePool.Count; i++)
        {
            _tilePool[i].Source = null;
            _tilePool[i].Visibility = Visibility.Collapsed;
        }
    }

    private static readonly double[] TextureWave = Enumerable.Range(0, 40)
        .Select(i => Math.Cos(i * Math.Tau * 7 / 40)).ToArray();

    private static void DrawTexture(Stream target, int w, int h, string scene)
    {
        // 7 repeats per 40 px on both diagonals. Unlike the city grain, the woven dots are periodic.
        var (screen, grain, flecks) = scene switch
        {
            "grain" => (0, 19, 16), "camp" => (16, 4, 12), "city" => (0, 25, 52),
            "gilt" => (4, 19, 55), "prism" => (0, 6, 85), _ => (0, 0, 0)
        };
        var wave = TextureWave;
        var random = new Random(731);
        int rowBytes = w * 4;
        var row = ArrayPool<byte>.Shared.Rent(rowBytes);
        try
        {
            for (int y = 0; y < h; y++)
            {
                double dy = (double)y / h;
                double haze = scene == "city" ? Math.Exp(-Math.Pow((dy - .47) * 4.5, 2)) : 0;
                for (int x = 0; x < w; x++)
                {
                    int n = random.Next();
                    int tone = (int)(wave[x % 40] * wave[y % 40] * 2 * screen) + (n % (grain * 2 + 1)) - grain;
                    if (((n >> 8) & 16383) < flecks) tone = scene == "city" ? -105 : 130;
                    int light = Math.Max(0, tone);
                    double fog = haze * Math.Max(0, 1 - (double)x / w * 1.13);
                    int mist = (int)(fog * 115);
                    int i = x * 4;
                    // Premultiplied BGRA: the city fog thins toward the sharp foreground railing.
                    row[i] = (byte)Math.Min(255, light + mist);
                    row[i + 1] = (byte)Math.Min(255, light + mist * .93);
                    row[i + 2] = (byte)Math.Min(255, (scene == "gilt" ? light : light * .92) + mist * .12);
                    row[i + 3] = (byte)Math.Min(255, Math.Abs(tone) + mist);
                }
                target.Write(row, 0, rowBytes);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(row);
        }
    }
}
