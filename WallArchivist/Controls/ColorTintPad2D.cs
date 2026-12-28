using System;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;

namespace WallArchivist.Controls;

/// <summary>
/// Flagship 2-D perceptual Color Temperature × Tint pad (§2.6).
/// Full width x 120 DIP, radius 10, 3 owned wash layers, center crosshair + 4-DIP neutral ring,
/// 16/18/20 DIP puck with white inner stroke + dark outer ring, soft-snap to (0,0) within 4 DIP,
/// Shift = 0.1x relative fine drag, double-click reset, arrow keys, zero allocations per pointer move.
/// </summary>
internal sealed class ColorTintPad2D : UserControl, IScrubSource
{
    private const double PadHeight = 120.0;
    private const double PuckRest = 16.0;
    private const double PuckHover = 18.0;
    private const double PuckPressed = 20.0;

    private readonly GlassControlBrushes _brushes;
    private readonly Border _surface;
    private readonly Grid _stage;
    private readonly LinearGradientBrush _tempWashBrush;
    private readonly LinearGradientBrush _tintWashBrush;
    private readonly SolidColorBrush _crosshairBrush = new(Color.FromArgb(40, 255, 255, 255));
    private readonly SolidColorBrush _puckInnerStroke = new(Colors.White);
    private readonly SolidColorBrush _puckOuterStroke = new(Color.FromArgb(90, 0, 0, 0));
    private readonly Border _puckOuter;
    private readonly Border _puckInner;
    private readonly TranslateTransform _puckOffset = new();

    private double _temp;
    private double _tint;
    private double _rawTemp;
    private double _rawTint;
    private double _preDragTemp;
    private double _preDragTint;
    private double _lastX;
    private double _lastY;
    private uint? _pointerId;
    private bool _hovered;

    public event Action<double, double, bool>? Edited;
    public event Action<FrameworkElement, bool>? Scrubbing;

    public double Temperature => _temp;
    public double Tint => _tint;

    public ColorTintPad2D(GlassControlBrushes brushes)
    {
        _brushes = brushes;

        Height = PadHeight;
        MinHeight = PadHeight;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        IsTabStop = true;
        UseSystemFocusVisuals = true;
        ManipulationMode = ManipulationModes.None;
        ProtectedCursor = ScrubGesture.CrossCursor;
        AutomationProperties.SetName(this, UiText.Get("色温与色调"));

        // Layer 2: Horizontal cool (#4A7BFF) -> transparent -> warm (#FFB347)
        _tempWashBrush = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
        _tempWashBrush.GradientStops.Add(new GradientStop { Offset = 0.0, Color = Color.FromArgb(110, 0x4A, 0x7B, 0xFF) });
        _tempWashBrush.GradientStops.Add(new GradientStop { Offset = 0.5, Color = Color.FromArgb(0, 0x80, 0x80, 0x80) });
        _tempWashBrush.GradientStops.Add(new GradientStop { Offset = 1.0, Color = Color.FromArgb(110, 0xFF, 0xB3, 0x47) });

        // Layer 3: Vertical magenta (#FF5FB0, top = +tint) -> transparent -> green (#4CD98A, bottom)
        _tintWashBrush = new LinearGradientBrush { StartPoint = new Point(0.5, 0), EndPoint = new Point(0.5, 1) };
        _tintWashBrush.GradientStops.Add(new GradientStop { Offset = 0.0, Color = Color.FromArgb(80, 0xFF, 0x5F, 0xB0) });
        _tintWashBrush.GradientStops.Add(new GradientStop { Offset = 0.5, Color = Color.FromArgb(0, 0x80, 0x80, 0x80) });
        _tintWashBrush.GradientStops.Add(new GradientStop { Offset = 1.0, Color = Color.FromArgb(80, 0x4C, 0xD9, 0x8A) });

        _stage = new Grid { Background = _brushes.Card };
        _stage.Children.Add(new Border { Background = _tempWashBrush, IsHitTestVisible = false });
        _stage.Children.Add(new Border { Background = _tintWashBrush, IsHitTestVisible = false });

        // Crosshair (1px lines through center) + 4-DIP neutral ring
        _stage.Children.Add(new Border
        {
            Height = 1,
            Background = _crosshairBrush,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        });
        _stage.Children.Add(new Border
        {
            Width = 1,
            Background = _crosshairBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = false
        });
        _stage.Children.Add(new Border
        {
            Width = 6,
            Height = 6,
            CornerRadius = new CornerRadius(3),
            BorderThickness = new Thickness(1),
            BorderBrush = _crosshairBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        });

        // Puck: 16-DIP circle (2px white stroke, transparent fill) + outer 1px black A=90 ring
        _puckInner = new Border
        {
            Width = PuckRest,
            Height = PuckRest,
            CornerRadius = new CornerRadius(PuckRest / 2.0),
            BorderThickness = new Thickness(2),
            BorderBrush = _puckInnerStroke,
            Background = _brushes.Transparent,
            IsHitTestVisible = false
        };
        _puckOuter = new Border
        {
            Width = PuckRest + 2,
            Height = PuckRest + 2,
            CornerRadius = new CornerRadius((PuckRest + 2) / 2.0),
            BorderThickness = new Thickness(1),
            BorderBrush = _puckOuterStroke,
            Background = _brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            RenderTransform = _puckOffset,
            IsHitTestVisible = false,
            Child = _puckInner
        };
        _stage.Children.Add(_puckOuter);

        _surface = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            BorderBrush = _brushes.Border,
            Child = _stage
        };
        Content = _surface;

        UpdateAutomationStatus();

        _stage.SizeChanged += (_, _) => PositionPuck();
        PointerEntered += (_, _) => { _hovered = true; UpdateChromeState(); };
        PointerExited += (_, _) => { _hovered = false; UpdateChromeState(); };
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCanceled += OnPointerCanceled;
        PointerCaptureLost += OnPointerCaptureLost;
        DoubleTapped += OnDoubleTapped;
        KeyDown += OnKeyDown;
        Unloaded += (_, _) => Cancel();
    }

    /// <summary>
    /// Quietly synchronizes Temperature and Tint without raising <see cref="Edited"/>.
    /// </summary>
    public void SetValues(double temp, double tint)
    {
        double clampedTemp = double.IsFinite(temp) ? Math.Clamp(Math.Round(temp), ColorTintPadMath.MinValue, ColorTintPadMath.MaxValue) : 0.0;
        double clampedTint = double.IsFinite(tint) ? Math.Clamp(Math.Round(tint), ColorTintPadMath.MinValue, ColorTintPadMath.MaxValue) : 0.0;
        if (clampedTemp == _temp && clampedTint == _tint) return;
        _temp = clampedTemp;
        _tint = clampedTint;
        PositionPuck();
        if (!_pointerId.HasValue)
            UpdateAutomationStatus();
    }

    /// <summary>
    /// Updates wash alphas and crosshair color in-place for dark / light / high-contrast themes.
    /// </summary>
    public void SyncTheme(SecondaryGlassSurfacePalette palette, bool isHighContrast = false)
    {
        byte tempA = isHighContrast ? (byte)0 : (palette.IsLight ? (byte)132 : (byte)120);
        byte tintA = isHighContrast ? (byte)0 : (palette.IsLight ? (byte)98 : (byte)88);

        _tempWashBrush.GradientStops[0].Color = Color.FromArgb(tempA, 0x4A, 0x7B, 0xFF);
        _tempWashBrush.GradientStops[2].Color = Color.FromArgb(tempA, 0xFF, 0xB3, 0x47);
        _tintWashBrush.GradientStops[0].Color = Color.FromArgb(tintA, 0xFF, 0x5F, 0xB0);
        _tintWashBrush.GradientStops[2].Color = Color.FromArgb(tintA, 0x4C, 0xD9, 0x8A);

        if (isHighContrast)
        {
            var tp = palette.TextPrimary;
            _crosshairBrush.Color = Color.FromArgb(180, tp.R, tp.G, tp.B);
            _puckInnerStroke.Color = Color.FromArgb(255, tp.R, tp.G, tp.B);
            _puckOuterStroke.Color = Color.FromArgb(255, palette.Panel.R, palette.Panel.G, palette.Panel.B);
        }
        else if (palette.IsLight)
        {
            // Light glass: crisp dark crosshair & dark reticle with white halo for high contrast on light washes.
            _crosshairBrush.Color = Color.FromArgb(90, 15, 23, 42);
            _puckInnerStroke.Color = Color.FromArgb(255, 24, 34, 48);
            _puckOuterStroke.Color = Color.FromArgb(235, 255, 255, 255);
        }
        else
        {
            _crosshairBrush.Color = Color.FromArgb(65, 255, 255, 255);
            _puckInnerStroke.Color = Colors.White;
            _puckOuterStroke.Color = Color.FromArgb(160, 0, 0, 0);
        }
    }

    public void Cancel()
    {
        if (!_pointerId.HasValue) return;
        _pointerId = null;
        ReleasePointerCaptures();
        _temp = _preDragTemp;
        _tint = _preDragTint;
        PositionPuck();
        UpdateChromeState();
        UpdateAutomationStatus();
        Scrubbing?.Invoke(this, false);
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(_stage);
        if (_pointerId.HasValue || !pt.Properties.IsLeftButtonPressed || !CapturePointer(e.Pointer))
            return;

        _pointerId = e.Pointer.PointerId;
        _preDragTemp = _temp;
        _preDragTint = _tint;
        _lastX = pt.Position.X;
        _lastY = pt.Position.Y;
        Focus(FocusState.Pointer);
        UpdateChromeState();
        Scrubbing?.Invoke(this, true);

        bool shift = IsKeyDown(VirtualKey.Shift);
        if (shift)
        {
            _rawTemp = _temp;
            _rawTint = _tint;
        }
        else
        {
            var (t, ti) = ColorTintPadMath.PositionToTempTint(_lastX, _lastY, _stage.ActualWidth, _stage.ActualHeight);
            _rawTemp = t;
            _rawTint = ti;
            ApplyEdit(t, ti, isCommit: false);
        }
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId != _pointerId) return;
        var pos = e.GetCurrentPoint(_stage).Position;
        double w = _stage.ActualWidth;
        double h = _stage.ActualHeight;
        if (w <= 0 || h <= 0) return;

        bool shift = IsKeyDown(VirtualKey.Shift);
        double nextTemp;
        double nextTint;
        if (shift)
        {
            (_rawTemp, _rawTint) = ColorTintPadMath.ApplyRelativeFineDrag(
                _rawTemp, _rawTint, pos.X - _lastX, pos.Y - _lastY, w, h);
            nextTemp = Math.Round(_rawTemp);
            nextTint = Math.Round(_rawTint);
        }
        else
        {
            (nextTemp, nextTint) = ColorTintPadMath.PositionToTempTint(pos.X, pos.Y, w, h);
            _rawTemp = nextTemp;
            _rawTint = nextTint;
        }
        _lastX = pos.X;
        _lastY = pos.Y;

        ApplyEdit(nextTemp, nextTint, isCommit: false);
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId != _pointerId) return;
        _pointerId = null;
        ReleasePointerCapture(e.Pointer);
        UpdateChromeState();
        UpdateAutomationStatus();
        Scrubbing?.Invoke(this, false);
        if (_temp != _preDragTemp || _tint != _preDragTint)
            Edited?.Invoke(_temp, _tint, true);
        e.Handled = true;
    }

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId == _pointerId) Cancel();
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId == _pointerId) Cancel();
    }

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        Cancel();
        _temp = 0.0;
        _tint = 0.0;
        PositionPuck();
        UpdateAutomationStatus();
        Edited?.Invoke(0.0, 0.0, true);
        e.Handled = true;
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && _pointerId.HasValue)
        {
            Cancel();
            e.Handled = true;
            return;
        }

        double delta = IsKeyDown(VirtualKey.Shift) ? 10.0 : 1.0;
        double nextTemp = _temp;
        double nextTint = _tint;
        switch (e.Key)
        {
            case VirtualKey.Left: nextTemp = Math.Clamp(_temp - delta, ColorTintPadMath.MinValue, ColorTintPadMath.MaxValue); break;
            case VirtualKey.Right: nextTemp = Math.Clamp(_temp + delta, ColorTintPadMath.MinValue, ColorTintPadMath.MaxValue); break;
            case VirtualKey.Up: nextTint = Math.Clamp(_tint + delta, ColorTintPadMath.MinValue, ColorTintPadMath.MaxValue); break;
            case VirtualKey.Down: nextTint = Math.Clamp(_tint - delta, ColorTintPadMath.MinValue, ColorTintPadMath.MaxValue); break;
            case VirtualKey.Delete:
            case VirtualKey.Back:
                nextTemp = 0.0;
                nextTint = 0.0;
                break;
            default:
                return;
        }

        ApplyEdit(nextTemp, nextTint, isCommit: true);
        UpdateAutomationStatus();
        e.Handled = true;
    }

    private void ApplyEdit(double temp, double tint, bool isCommit)
    {
        if (temp == 0) temp = 0.0;
        if (tint == 0) tint = 0.0;
        bool changed = temp != _temp || tint != _tint;
        _temp = temp;
        _tint = tint;
        if (changed) PositionPuck();
        if (changed || isCommit)
            Edited?.Invoke(_temp, _tint, isCommit);
    }

    private void UpdateChromeState()
    {
        bool pressed = _pointerId.HasValue;
        _surface.BorderBrush = pressed || _hovered ? _brushes.BorderHover : _brushes.Border;
        double puckSize = pressed ? PuckPressed : (_hovered ? PuckHover : PuckRest);
        if (_puckInner.Width != puckSize)
        {
            _puckInner.Width = puckSize;
            _puckInner.Height = puckSize;
            _puckInner.CornerRadius = new CornerRadius(puckSize / 2.0);
            double outerSize = puckSize + 2.0;
            _puckOuter.Width = outerSize;
            _puckOuter.Height = outerSize;
            _puckOuter.CornerRadius = new CornerRadius(outerSize / 2.0);
            PositionPuck();
        }
    }

    private void PositionPuck()
    {
        double w = _stage.ActualWidth;
        double h = _stage.ActualHeight;
        if (w <= 0 || h <= 0) return;
        double cx = ColorTintPadMath.TempToX(_temp, w);
        double cy = ColorTintPadMath.TintToY(_tint, h);
        double half = _puckOuter.Width * 0.5;
        _puckOffset.X = cx - half;
        _puckOffset.Y = cy - half;
    }

    private void UpdateAutomationStatus()
    {
        string tempStr = _temp > 0 ? $"+{_temp:0}" : $"{_temp:0}";
        string tintStr = _tint > 0 ? $"+{_tint:0}" : $"{_tint:0}";
        AutomationProperties.SetItemStatus(this, UiText.Format($"色温 {tempStr}，色调 {tintStr}"));
    }

    private static bool IsKeyDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
}
