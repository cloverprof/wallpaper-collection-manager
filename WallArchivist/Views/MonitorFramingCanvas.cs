using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using WallArchivist.Services;
using Windows.Graphics.Imaging;
using Windows.System;
using Windows.UI;

namespace WallArchivist.Views;

/// <summary>
/// Interactive true-aspect-ratio monitor &amp; wallpaper framing canvas.
/// Supports direct 2D drag repositioning, mouse-wheel zoom, magnetic snap guides
/// (Top / Bottom / Taskbar edge / Left / Right / Center), taskbar indicator strip,
/// overflow ghost outline, and optional detected-face reticle overlay.
/// </summary>
internal sealed class MonitorFramingCanvas : Grid, IDisposable
{
    private const double StagePaddingX = 22.0;
    private const double StagePaddingY = 18.0;
    private const double DefaultSnapThreshold = 0.015;

    // Instance-owned brushes (never static DependencyObjects in WinUI 3)
    private readonly SolidColorBrush _stageBgBrush = new();
    private readonly SolidColorBrush _stageBorderBrush = new();
    private readonly SolidColorBrush _monitorBgBrush = new(Color.FromArgb(255, 8, 10, 14));
    private readonly SolidColorBrush _monitorBorderBrush = new();
    private readonly SolidColorBrush _monitorGapBorderBrush = new(Color.FromArgb(235, 245, 158, 11));
    private readonly SolidColorBrush _ghostFillBrush = new();
    private readonly SolidColorBrush _ghostStrokeBrush = new();
    private readonly SolidColorBrush _taskbarFillBrush = new();
    private readonly SolidColorBrush _taskbarStrokeBrush = new();
    private readonly SolidColorBrush _taskbarPipBrush = new();
    private readonly SolidColorBrush _accentBrush = new();
    private readonly SolidColorBrush _snapBadgeBgBrush = new();
    private readonly SolidColorBrush _snapBadgeFgBrush = new(Colors.White);
    private readonly SolidColorBrush _faceReticleStrokeBrush = new(Color.FromArgb(230, 250, 204, 21));
    private readonly SolidColorBrush _faceReticleFillBrush = new(Color.FromArgb(28, 250, 204, 21));
    private readonly SolidColorBrush _centerCrossBrush = new(Color.FromArgb(72, 255, 255, 255));
    private readonly SolidColorBrush _badgeOkBgBrush = new(Color.FromArgb(175, 22, 101, 52));
    private readonly SolidColorBrush _badgeOkFgBrush = new(Color.FromArgb(255, 187, 247, 208));
    private readonly SolidColorBrush _badgeWarnBgBrush = new(Color.FromArgb(190, 146, 64, 14));
    private readonly SolidColorBrush _badgeWarnFgBrush = new(Color.FromArgb(255, 254, 243, 199));

    private readonly Canvas _stageCanvas;
    private readonly RectangleGeometry _stageClipGeom = new();
    private readonly Rectangle _ghostRect;
    private readonly Border _monitorFrame;
    private readonly Canvas _monitorClipCanvas;
    private readonly RectangleGeometry _monitorClipGeom;
    private readonly Image _wallpaperImage;
    private readonly ScaleTransform _imageFlipScale;
    private readonly Rectangle _faceReticle;
    private readonly Border _taskbarStrip;
    private readonly StackPanel _taskbarPips;
    private readonly Line _workBoundaryLine;
    private readonly Line _centerGuideH;
    private readonly Line _centerGuideV;
    private readonly Line _snapLineX;
    private readonly Line _snapLineY;
    private readonly Border _snapBadge;
    private readonly TextBlock _snapBadgeText;
    private readonly Border _statusBadge;
    private readonly TextBlock _statusBadgeText;
    private readonly TextBlock _emptyPreviewHint;

    private MonitorGeometry _monitor = MonitorGeometry.Default16x10;
    private double _wallpaperAspect = 16.0 / 9.0;
    private WallpaperFramingState _state = WallpaperFramingState.Default;
    private DetectedFace? _detectedFace;
    private string? _loadedPreviewPath;
    private int _previewLoadGeneration;
    private CancellationTokenSource? _previewCts;
    private FramingSnapGuides _activeSnapGuides = FramingSnapGuides.None;
    private double? _activeSnapX;
    private double? _activeSnapY;

    // Cached monitor rect in _stageCanvas coordinates
    private double _monX;
    private double _monY;
    private double _monW = 240;
    private double _monH = 150;
    private (double W, double H, TaskbarEdge Edge, double T, double B, double L, double R) _lastTaskbarKey;

    // Direct-manipulation drag state
    private bool _isDragging;
    private uint _dragPointerId;
    private double _dragStartX;
    private double _dragStartY;
    private WallpaperFramingState _dragStartState;
    private bool _disposed;

    public event Action<WallpaperFramingState, bool>? FramingChanged;

    public MonitorGeometry CurrentMonitor => _monitor;
    public WallpaperFramingState CurrentState => _state;

    public MonitorFramingCanvas()
    {
        Height = 196;
        CornerRadius = new CornerRadius(8);
        BorderThickness = new Thickness(1);
        Background = _stageBgBrush;
        BorderBrush = _stageBorderBrush;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        IsTabStop = false;

        _stageCanvas = new Canvas
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Background = new SolidColorBrush(Colors.Transparent)
        };

        // Overflow ghost rectangle showing the portion of the wallpaper cropped outside the monitor bezel
        _ghostRect = new Rectangle
        {
            Fill = _ghostFillBrush,
            Stroke = _ghostStrokeBrush,
            StrokeThickness = 1,
            StrokeDashArray = new DoubleCollection { 3, 2 },
            IsHitTestVisible = false
        };
        _stageCanvas.Children.Add(_ghostRect);

        _monitorClipGeom = new RectangleGeometry();
        _monitorClipCanvas = new Canvas
        {
            Background = _monitorBgBrush,
            Clip = _monitorClipGeom,
            IsHitTestVisible = false
        };

        _imageFlipScale = new ScaleTransform { ScaleX = 1, ScaleY = 1 };
        _wallpaperImage = new Image
        {
            Stretch = Stretch.Fill,
            RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5),
            RenderTransform = _imageFlipScale
        };
        _monitorClipCanvas.Children.Add(_wallpaperImage);

        _emptyPreviewHint = new TextBlock
        {
            Text = UiText.Get("无预览图"),
            FontSize = 12,
            Opacity = 0.72,
            Foreground = new SolidColorBrush(Colors.White),
            IsHitTestVisible = false
        };
        _monitorClipCanvas.Children.Add(_emptyPreviewHint);

        // Subtle center crosshairs visible during active drag
        _centerGuideH = new Line
        {
            Stroke = _centerCrossBrush,
            StrokeThickness = 0.8,
            StrokeDashArray = new DoubleCollection { 2, 3 },
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        _centerGuideV = new Line
        {
            Stroke = _centerCrossBrush,
            StrokeThickness = 0.8,
            StrokeDashArray = new DoubleCollection { 2, 3 },
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        _monitorClipCanvas.Children.Add(_centerGuideH);
        _monitorClipCanvas.Children.Add(_centerGuideV);

        // Detected face reticle overlay
        _faceReticle = new Rectangle
        {
            Stroke = _faceReticleStrokeBrush,
            Fill = _faceReticleFillBrush,
            StrokeThickness = 1.4,
            RadiusX = 3,
            RadiusY = 3,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        _monitorClipCanvas.Children.Add(_faceReticle);

        // Subtle taskbar indicator strip rendered at the real taskbar edge
        _taskbarPips = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 3,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        for (int i = 0; i < 4; i++)
        {
            _taskbarPips.Children.Add(new Border
            {
                Width = 4,
                Height = 4,
                CornerRadius = new CornerRadius(1),
                Background = _taskbarPipBrush
            });
        }

        _taskbarStrip = new Border
        {
            Background = _taskbarFillBrush,
            BorderBrush = _taskbarStrokeBrush,
            BorderThickness = new Thickness(0, 1, 0, 0),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Child = _taskbarPips
        };
        _monitorClipCanvas.Children.Add(_taskbarStrip);

        _workBoundaryLine = new Line
        {
            Stroke = _taskbarStrokeBrush,
            StrokeThickness = 1,
            StrokeDashArray = new DoubleCollection { 3, 2 },
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        _monitorClipCanvas.Children.Add(_workBoundaryLine);

        // Magnetic snap guide lines
        _snapLineX = new Line
        {
            Stroke = _accentBrush,
            StrokeThickness = 1.6,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        _snapLineY = new Line
        {
            Stroke = _accentBrush,
            StrokeThickness = 1.6,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        _monitorClipCanvas.Children.Add(_snapLineX);
        _monitorClipCanvas.Children.Add(_snapLineY);

        _monitorFrame = new Border
        {
            BorderThickness = new Thickness(1.5),
            BorderBrush = _monitorBorderBrush,
            CornerRadius = new CornerRadius(3),
            Child = _monitorClipCanvas,
            IsHitTestVisible = false
        };
        _stageCanvas.Children.Add(_monitorFrame);

        // Compact status badge (gap warning / full cover)
        _statusBadgeText = new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold };
        _statusBadge = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            IsHitTestVisible = false,
            Child = _statusBadgeText
        };
        _stageCanvas.Children.Add(_statusBadge);

        // Floating snap indicator pill shown while dragging and snapped
        _snapBadgeText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = _snapBadgeFgBrush
        };
        _snapBadge = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            Background = _snapBadgeBgBrush,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Child = _snapBadgeText
        };
        _stageCanvas.Children.Add(_snapBadge);

        Children.Add(_stageCanvas);

        _stageCanvas.Clip = _stageClipGeom;
        // Clip outer stage so wide overflow ghosts never spill outside rounded border
        SizeChanged += (_, _) =>
        {
            UpdateStageClip();
            UpdateLayoutGeometry();
        };
        PointerPressed += OnCanvasPointerPressed;
        PointerMoved += OnCanvasPointerMoved;
        PointerReleased += OnCanvasPointerReleased;
        PointerCanceled += OnCanvasPointerReleased;
        PointerCaptureLost += OnCanvasPointerCaptureLost;
        PointerWheelChanged += OnCanvasPointerWheelChanged;
        DoubleTapped += OnCanvasDoubleTapped;

        ToolTipService.SetToolTip(this, UiText.Get("拖拽调整壁纸位置 · Ctrl + 滚轮缩放 · 双击满屏居中 · 按住 Alt 暂时关闭磁吸"));

        ApplyThemeBrushes();
        ThemeService.Active.ThemeChanged += OnThemeChanged;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ThemeService.Active.ThemeChanged -= OnThemeChanged;
        ClearPreview();
    }

    internal void ClearPreview()
    {
        _previewLoadGeneration++;
        try { _previewCts?.Cancel(); }
        catch (ObjectDisposedException) { }
        _previewCts?.Dispose();
        _previewCts = null;
        _wallpaperImage.Source = null;
        _loadedPreviewPath = null;
    }

    public void UpdateState(
        MonitorGeometry monitor,
        double wallpaperAspect,
        WallpaperFramingState state,
        string? previewPath = null,
        DetectedFace? detectedFace = null,
        bool updatePreviewIfNull = false)
    {
        if (_disposed) return;
        _monitor = monitor;
        _wallpaperAspect = double.IsFinite(wallpaperAspect) && wallpaperAspect > 0.05 && wallpaperAspect < 20.0
            ? wallpaperAspect
            : monitor.AspectRatio;
        _state = state.Clamped();
        _detectedFace = detectedFace;

        if (previewPath is not null || updatePreviewIfNull)
            LoadPreview(previewPath);

        UpdateLayoutGeometry();
    }

    public void SetDetectedFace(DetectedFace? face)
    {
        if (_disposed) return;
        _detectedFace = face;
        UpdateLayoutGeometry();
    }

    public void ApplyThemeBrushes()
    {
        var theme = ThemeService.Active;
        bool light = theme.Mode == ElementTheme.Light;
        var accent = theme.AccentColor;
        if (accent.A == 0) accent = Color.FromArgb(255, 59, 130, 246);

        _stageBgBrush.Color = light
            ? Color.FromArgb(140, 226, 232, 240)
            : Color.FromArgb(95, 10, 14, 22);
        _stageBorderBrush.Color = light
            ? Color.FromArgb(52, 15, 23, 42)
            : Color.FromArgb(38, 255, 255, 255);
        _monitorBorderBrush.Color = light
            ? Color.FromArgb(190, 51, 65, 85)
            : Color.FromArgb(140, 226, 232, 240);
        _ghostFillBrush.Color = Color.FromArgb(light ? (byte)32 : (byte)28, accent.R, accent.G, accent.B);
        _ghostStrokeBrush.Color = Color.FromArgb(light ? (byte)130 : (byte)115, accent.R, accent.G, accent.B);
        _taskbarFillBrush.Color = Color.FromArgb(150, 15, 23, 42);
        _taskbarStrokeBrush.Color = Color.FromArgb(170, 226, 232, 240);
        _taskbarPipBrush.Color = Color.FromArgb(190, 226, 232, 240);
        _accentBrush.Color = Color.FromArgb(245, accent.R, accent.G, accent.B);
        _snapBadgeBgBrush.Color = Color.FromArgb(230, accent.R, accent.G, accent.B);
        _snapBadgeFgBrush.Color = (0.299 * accent.R + 0.587 * accent.G + 0.114 * accent.B) > 165
            ? Color.FromArgb(255, 15, 23, 42)
            : Colors.White;
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (!_disposed) ApplyThemeBrushes();
    }

    private void UpdateStageClip()
    {
        double w = _stageCanvas.ActualWidth;
        double h = _stageCanvas.ActualHeight;
        if (w <= 0 || h <= 0) return;
        _stageClipGeom.Rect = new Windows.Foundation.Rect(0, 0, w, h);
    }

    private void LoadPreview(string? path)
    {
        string? normalized = string.IsNullOrWhiteSpace(path) ? null : path;
        if (string.Equals(_loadedPreviewPath, normalized, StringComparison.OrdinalIgnoreCase))
            return;

        _previewLoadGeneration++;
        try { _previewCts?.Cancel(); }
        catch (ObjectDisposedException) { }
        _previewCts?.Dispose();
        _previewCts = null;

        _loadedPreviewPath = normalized;
        if (normalized is null || !File.Exists(normalized))
        {
            _wallpaperImage.Source = null;
            _emptyPreviewHint.Visibility = Visibility.Visible;
            return;
        }

        if (normalized.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
        {
            _wallpaperImage.Source = null;
            _emptyPreviewHint.Visibility = Visibility.Visible;
            var cts = new CancellationTokenSource();
            _previewCts = cts;
            _ = LoadGifPreviewFirstFrameAsync(normalized, _previewLoadGeneration, cts.Token);
            return;
        }

        try
        {
            var fi = new FileInfo(normalized);
            if (!fi.Exists || !NativeImageStreamGuard.IsReadableSize((ulong)fi.Length, NativeImageStreamGuard.PreviewMaxImageBytes))
            {
                _wallpaperImage.Source = null;
                _emptyPreviewHint.Visibility = Visibility.Visible;
                return;
            }
            _wallpaperImage.Source = new BitmapImage
            {
                DecodePixelWidth = 640,
                DecodePixelType = DecodePixelType.Physical,
                CreateOptions = BitmapCreateOptions.IgnoreImageCache,
                UriSource = new Uri(normalized)
            };
            _emptyPreviewHint.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex) when (ex is UriFormatException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            _wallpaperImage.Source = null;
            _emptyPreviewHint.Visibility = Visibility.Visible;
        }
    }

    private async Task LoadGifPreviewFirstFrameAsync(string path, int generation, CancellationToken token)
    {
        try
        {
            const ulong maxGifBytes = 32UL * 1024 * 1024;
            var fi = new FileInfo(path);
            if (!fi.Exists || !NativeImageStreamGuard.IsReadableSize((ulong)fi.Length, maxGifBytes)) return;
            using var ras = await ThemeArtwork.OpenNativeReadStreamAsync(path, token);
            if (token.IsCancellationRequested || _disposed || generation != _previewLoadGeneration) return;
            if (!NativeImageStreamGuard.IsReadableSize(ras.Size, maxGifBytes)) return;
            var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.GifDecoderId, ras);
            if (token.IsCancellationRequested || _disposed || generation != _previewLoadGeneration) return;
            if (decoder.FrameCount == 0 || decoder.PixelWidth == 0 || decoder.PixelHeight == 0) return;

            uint scaledW = Math.Max(1u, Math.Min(640u, decoder.PixelWidth));
            uint scaledH = Math.Max(1u, (uint)Math.Round(decoder.PixelHeight * ((double)scaledW / decoder.PixelWidth)));
            var frame = await decoder.GetFrameAsync(0);
            if (token.IsCancellationRequested || _disposed || generation != _previewLoadGeneration) return;
            var pixels = await frame.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                new BitmapTransform { ScaledWidth = scaledW, ScaledHeight = scaledH, InterpolationMode = BitmapInterpolationMode.Fant },
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage);
            byte[] bgra = pixels.DetachPixelData();
            if (token.IsCancellationRequested || _disposed || generation != _previewLoadGeneration) return;

            var wb = new WriteableBitmap((int)scaledW, (int)scaledH);
            using (var stream = wb.PixelBuffer.AsStream())
                await stream.WriteAsync(bgra, 0, bgra.Length, token);
            wb.Invalidate();
            if (!token.IsCancellationRequested && !_disposed && generation == _previewLoadGeneration)
            {
                _wallpaperImage.Source = wb;
                _emptyPreviewHint.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException or COMException or ArgumentException or NotSupportedException)
        {
            if (!_disposed && generation == _previewLoadGeneration)
            {
                _wallpaperImage.Source = null;
                _emptyPreviewHint.Visibility = Visibility.Visible;
            }
        }
    }

    private void UpdateLayoutGeometry()
    {
        double stageW = _stageCanvas.ActualWidth;
        double stageH = _stageCanvas.ActualHeight;
        if (stageW < 40 || stageH < 40) return;

        double availW = Math.Max(24, stageW - StagePaddingX * 2);
        double availH = Math.Max(24, stageH - StagePaddingY * 2);
        double monAspect = _monitor.AspectRatio;

        if (availW / availH >= monAspect)
        {
            _monH = availH;
            _monW = _monH * monAspect;
        }
        else
        {
            _monW = availW;
            _monH = _monW / monAspect;
        }

        _monX = (stageW - _monW) * 0.5;
        _monY = (stageH - _monH) * 0.5;

        Canvas.SetLeft(_monitorFrame, _monX);
        Canvas.SetTop(_monitorFrame, _monY);
        _monitorFrame.Width = _monW;
        _monitorFrame.Height = _monH;

        double innerW = Math.Max(1, _monW - 3);
        double innerH = Math.Max(1, _monH - 3);
        _monitorClipCanvas.Width = innerW;
        _monitorClipCanvas.Height = innerH;
        _monitorClipGeom.Rect = new Windows.Foundation.Rect(0, 0, innerW, innerH);

        var layout = WallpaperFramingMath.ComputeLayout(_monitor, _wallpaperAspect, _state);
        var imgRect = layout.ImageRect;

        double pxLeft = imgRect.Left * innerW;
        double pxTop = imgRect.Top * innerH;
        double pxW = Math.Max(1, imgRect.Width * innerW);
        double pxH = Math.Max(1, imgRect.Height * innerH);

        // Wallpaper image inside clipped monitor
        Canvas.SetLeft(_wallpaperImage, pxLeft);
        Canvas.SetTop(_wallpaperImage, pxTop);
        _wallpaperImage.Width = pxW;
        _wallpaperImage.Height = pxH;
        _imageFlipScale.ScaleX = _state.FlipHorizontal ? -1.0 : 1.0;

        // Overflow ghost rectangle in stage coordinates
        Canvas.SetLeft(_ghostRect, _monX + 1.5 + pxLeft);
        Canvas.SetTop(_ghostRect, _monY + 1.5 + pxTop);
        _ghostRect.Width = pxW;
        _ghostRect.Height = pxH;
        bool hasOverflow = imgRect.Left < -0.002 || imgRect.Top < -0.002 || imgRect.Right > 1.002 || imgRect.Bottom > 1.002;
        _ghostRect.Visibility = hasOverflow ? Visibility.Visible : Visibility.Collapsed;

        // Empty preview hint centered in monitor
        if (_emptyPreviewHint.Visibility == Visibility.Visible)
        {
            Canvas.SetLeft(_emptyPreviewHint, Math.Max(0, (innerW - 44) * 0.5));
            Canvas.SetTop(_emptyPreviewHint, Math.Max(0, (innerH - 14) * 0.5));
        }

        // Center crosshairs during drag
        _centerGuideH.X1 = 0; _centerGuideH.X2 = innerW;
        _centerGuideH.Y1 = innerH * 0.5; _centerGuideH.Y2 = innerH * 0.5;
        _centerGuideV.X1 = innerW * 0.5; _centerGuideV.X2 = innerW * 0.5;
        _centerGuideV.Y1 = 0; _centerGuideV.Y2 = innerH;
        var guideVis = _isDragging ? Visibility.Visible : Visibility.Collapsed;
        _centerGuideH.Visibility = guideVis;
        _centerGuideV.Visibility = guideVis;

        // Face reticle mapped into monitor pixels
        if (_detectedFace is { } face)
        {
            double fx = _state.FlipHorizontal ? (1.0 - face.Right) : face.Left;
            double fw = face.Width;
            double fy = face.Top;
            double fh = face.Height;
            Canvas.SetLeft(_faceReticle, pxLeft + fx * pxW);
            Canvas.SetTop(_faceReticle, pxTop + fy * pxH);
            _faceReticle.Width = Math.Max(8, fw * pxW);
            _faceReticle.Height = Math.Max(8, fh * pxH);
            _faceReticle.Visibility = Visibility.Visible;
        }
        else
        {
            _faceReticle.Visibility = Visibility.Collapsed;
        }

        // Real-edge taskbar indicator strip
        UpdateTaskbarOverlay(innerW, innerH);

        // Gap warning border & compact badge
        bool hasGaps = layout.HasMonitorBlackGaps;
        _monitorFrame.BorderBrush = hasGaps ? _monitorGapBorderBrush : _monitorBorderBrush;
        _statusBadge.Background = hasGaps ? _badgeWarnBgBrush : _badgeOkBgBrush;
        _statusBadgeText.Foreground = hasGaps ? _badgeWarnFgBrush : _badgeOkFgBrush;
        _statusBadgeText.Text = hasGaps ? UiText.Get("有黑边") : UiText.Get("无黑边");
        Canvas.SetLeft(_statusBadge, Math.Max(4, _monX + 5));
        Canvas.SetTop(_statusBadge, Math.Max(3, _monY + 5));

        // Magnetic snap guide lines
        UpdateSnapOverlay(innerW, innerH);
    }

    private void UpdateTaskbarOverlay(double innerW, double innerH)
    {
        var edge = _monitor.TaskbarEdge;
        var key = (innerW, innerH, edge, _monitor.TaskbarTopFraction, _monitor.TaskbarBottomFraction,
            _monitor.TaskbarLeftFraction, _monitor.TaskbarRightFraction);
        if (_lastTaskbarKey == key) return;
        _lastTaskbarKey = key;

        if (edge == TaskbarEdge.None)
        {
            _taskbarStrip.Visibility = Visibility.Collapsed;
            _workBoundaryLine.Visibility = Visibility.Collapsed;
            return;
        }

        _taskbarStrip.Visibility = Visibility.Visible;
        _workBoundaryLine.Visibility = Visibility.Visible;

        switch (edge)
        {
            case TaskbarEdge.Bottom:
            {
                double h = Math.Max(4, _monitor.TaskbarBottomFraction * innerH);
                double y = innerH - h;
                _taskbarStrip.BorderThickness = new Thickness(0, 1, 0, 0);
                _taskbarPips.Orientation = Orientation.Horizontal;
                Canvas.SetLeft(_taskbarStrip, 0);
                Canvas.SetTop(_taskbarStrip, y);
                _taskbarStrip.Width = innerW;
                _taskbarStrip.Height = h;
                _workBoundaryLine.X1 = 0; _workBoundaryLine.X2 = innerW;
                _workBoundaryLine.Y1 = y; _workBoundaryLine.Y2 = y;
                break;
            }
            case TaskbarEdge.Top:
            {
                double h = Math.Max(4, _monitor.TaskbarTopFraction * innerH);
                _taskbarStrip.BorderThickness = new Thickness(0, 0, 0, 1);
                _taskbarPips.Orientation = Orientation.Horizontal;
                Canvas.SetLeft(_taskbarStrip, 0);
                Canvas.SetTop(_taskbarStrip, 0);
                _taskbarStrip.Width = innerW;
                _taskbarStrip.Height = h;
                _workBoundaryLine.X1 = 0; _workBoundaryLine.X2 = innerW;
                _workBoundaryLine.Y1 = h; _workBoundaryLine.Y2 = h;
                break;
            }
            case TaskbarEdge.Left:
            {
                double w = Math.Max(4, _monitor.TaskbarLeftFraction * innerW);
                _taskbarStrip.BorderThickness = new Thickness(0, 0, 1, 0);
                _taskbarPips.Orientation = Orientation.Vertical;
                Canvas.SetLeft(_taskbarStrip, 0);
                Canvas.SetTop(_taskbarStrip, 0);
                _taskbarStrip.Width = w;
                _taskbarStrip.Height = innerH;
                _workBoundaryLine.X1 = w; _workBoundaryLine.X2 = w;
                _workBoundaryLine.Y1 = 0; _workBoundaryLine.Y2 = innerH;
                break;
            }
            case TaskbarEdge.Right:
            {
                double w = Math.Max(4, _monitor.TaskbarRightFraction * innerW);
                double x = innerW - w;
                _taskbarStrip.BorderThickness = new Thickness(1, 0, 0, 0);
                _taskbarPips.Orientation = Orientation.Vertical;
                Canvas.SetLeft(_taskbarStrip, x);
                Canvas.SetTop(_taskbarStrip, 0);
                _taskbarStrip.Width = w;
                _taskbarStrip.Height = innerH;
                _workBoundaryLine.X1 = x; _workBoundaryLine.X2 = x;
                _workBoundaryLine.Y1 = 0; _workBoundaryLine.Y2 = innerH;
                break;
            }
        }
    }

    private void UpdateSnapOverlay(double innerW, double innerH)
    {
        if (!_isDragging || _activeSnapGuides == FramingSnapGuides.None)
        {
            _snapLineX.Visibility = Visibility.Collapsed;
            _snapLineY.Visibility = Visibility.Collapsed;
            _snapBadge.Visibility = Visibility.Collapsed;
            return;
        }

        if (_activeSnapX is { } sx)
        {
            double px = Math.Clamp(sx * innerW, 0.8, innerW - 0.8);
            _snapLineX.X1 = px; _snapLineX.X2 = px;
            _snapLineX.Y1 = 0; _snapLineX.Y2 = innerH;
            _snapLineX.Visibility = Visibility.Visible;
        }
        else
        {
            _snapLineX.Visibility = Visibility.Collapsed;
        }

        if (_activeSnapY is { } sy)
        {
            double py = Math.Clamp(sy * innerH, 0.8, innerH - 0.8);
            _snapLineY.X1 = 0; _snapLineY.X2 = innerW;
            _snapLineY.Y1 = py; _snapLineY.Y2 = py;
            _snapLineY.Visibility = Visibility.Visible;
        }
        else
        {
            _snapLineY.Visibility = Visibility.Collapsed;
        }

        _snapBadgeText.Text = FormatSnapLabel(_activeSnapGuides);
        _snapBadge.Visibility = Visibility.Visible;
        Canvas.SetLeft(_snapBadge, Math.Max(4, _monX + _monW - 74));
        Canvas.SetTop(_snapBadge, Math.Max(3, _monY + 5));
    }

    private static string FormatSnapLabel(FramingSnapGuides guides)
    {
        if (guides.HasFlag(FramingSnapGuides.TaskbarTopEdge)
            || guides.HasFlag(FramingSnapGuides.TaskbarBottomEdge)
            || guides.HasFlag(FramingSnapGuides.TaskbarLeftEdge)
            || guides.HasFlag(FramingSnapGuides.TaskbarRightEdge))
            return UiText.Get("吸附任务栏");
        if (guides.HasFlag(FramingSnapGuides.VerticalCenter) && guides.HasFlag(FramingSnapGuides.HorizontalCenter))
            return UiText.Get("居中吸附");
        if (guides.HasFlag(FramingSnapGuides.TopEdge)) return UiText.Get("吸附顶边");
        if (guides.HasFlag(FramingSnapGuides.BottomEdge)) return UiText.Get("吸附底边");
        if (guides.HasFlag(FramingSnapGuides.LeftEdge)) return UiText.Get("吸附左边");
        if (guides.HasFlag(FramingSnapGuides.RightEdge)) return UiText.Get("吸附右边");
        if (guides.HasFlag(FramingSnapGuides.VerticalCenter) || guides.HasFlag(FramingSnapGuides.WorkVerticalCenter))
            return UiText.Get("水平居中");
        if (guides.HasFlag(FramingSnapGuides.HorizontalCenter) || guides.HasFlag(FramingSnapGuides.WorkHorizontalCenter))
            return UiText.Get("垂直居中");
        return UiText.Get("已吸附");
    }

    private void OnCanvasPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(_stageCanvas);
        if (!pt.Properties.IsLeftButtonPressed) return;

        _isDragging = true;
        _dragPointerId = e.Pointer.PointerId;
        _dragStartX = pt.Position.X;
        _dragStartY = pt.Position.Y;
        _dragStartState = _state;
        _activeSnapGuides = FramingSnapGuides.None;
        _activeSnapX = null;
        _activeSnapY = null;

        CapturePointer(e.Pointer);
        UpdateLayoutGeometry();
        e.Handled = true;
    }

    private void OnCanvasPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging || e.Pointer.PointerId != _dragPointerId) return;
        var pt = e.GetCurrentPoint(_stageCanvas);
        double dx = pt.Position.X - _dragStartX;
        double dy = pt.Position.Y - _dragStartY;

        double deltaNormX = dx / Math.Max(1.0, _monW);
        double deltaNormY = dy / Math.Max(1.0, _monH);

        var dragged = WallpaperFramingMath.FromCanvasDrag(_monitor, _wallpaperAspect, _dragStartState, deltaNormX, deltaNormY);

        bool bypassSnap = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (!bypassSnap)
        {
            var snap = WallpaperFramingMath.ApplyMagneticSnap(_monitor, _wallpaperAspect, dragged, DefaultSnapThreshold);
            _state = snap.State;
            _activeSnapGuides = snap.Guides;
            _activeSnapX = snap.SnapLineX;
            _activeSnapY = snap.SnapLineY;
        }
        else
        {
            _state = dragged;
            _activeSnapGuides = FramingSnapGuides.None;
            _activeSnapX = null;
            _activeSnapY = null;
        }

        UpdateLayoutGeometry();
        FramingChanged?.Invoke(_state, false);
        e.Handled = true;
    }

    private void OnCanvasPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging || e.Pointer.PointerId != _dragPointerId) return;
        EndDrag(emitImmediate: true, e.Pointer);
        e.Handled = true;
    }

    private void OnCanvasPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_isDragging) EndDrag(emitImmediate: true, pointer: null);
    }

    private void EndDrag(bool emitImmediate, Pointer? pointer)
    {
        _isDragging = false;
        _activeSnapGuides = FramingSnapGuides.None;
        _activeSnapX = null;
        _activeSnapY = null;
        if (pointer is not null)
        {
            try { ReleasePointerCapture(pointer); }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        }
        UpdateLayoutGeometry();
        if (emitImmediate)
            FramingChanged?.Invoke(_state, true);
    }

    private void OnCanvasPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        // Require Ctrl for wheel zoom so plain mouse wheel scrolls the outer ScrollViewer cleanly.
        bool ctrl = e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control);
        if (!ctrl) return;

        var pt = e.GetCurrentPoint(_stageCanvas);
        int delta = pt.Properties.MouseWheelDelta;
        if (delta == 0) return;

        bool shift = e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift);
        double step = shift ? 0.5 : 2.5;
        double dz = (delta / 120.0) * step;

        _state = WallpaperFramingMath.NudgeZoom(_monitor, _wallpaperAspect, _state, dz);
        UpdateLayoutGeometry();
        FramingChanged?.Invoke(_state, false);
        e.Handled = true;
    }

    private void OnCanvasDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        var fit = WallpaperFramingMath.ComputeSmartFit(
            SmartFitMode.FillCenter, _monitor, _wallpaperAspect, flipHorizontal: _state.FlipHorizontal);
        _state = fit.State;
        UpdateLayoutGeometry();
        FramingChanged?.Invoke(_state, true);
        e.Handled = true;
    }
}
