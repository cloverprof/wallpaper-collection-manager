using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace WallArchivist.Views;

internal enum StudioRamp { Fill, Temperature, Tint, Hue, Saturation, Light, Dim, Contrast }

/// <summary>Render-only fill and playhead. The label and numeric cell stay on a dark ink plate
/// even at the yellow end of a ramp. Programmatic synchronization never raises Edited.</summary>
internal sealed class StudioScrubberBar : UserControl
{
    private readonly ScaleTransform _fill = new();
    private readonly TranslateTransform _cursor = new();
    private readonly TranslateTransform _zero = new();
    private readonly TextBlock _readout;
    private readonly Border _tick;
    private readonly Border _outline;
    private readonly Func<double, string> _format;
    private readonly double _step;
    private readonly double _reset;
    private double _value = double.NaN;
    private uint? _pointer;
    private double _lastX;
    private double _raw;
    private bool _fine;

    public event Action<double, bool>? Edited;
    public event Action<StudioScrubberBar, bool>? Scrubbing;
    public double Minimum { get; set; }
    public double Maximum { get; set; }
    public double Value
    {
        get => _value;
        set
        {
            double next = double.IsFinite(value) ? Math.Clamp(value, Minimum, Maximum) : _reset;
            if (next == _value) return;
            _value = next;
            _readout.Text = _format(next);
            AutomationProperties.SetItemStatus(this, _readout.Text);
            Paint();
        }
    }

    public StudioScrubberBar(string label, double min, double max, double step, double reset,
        Func<double, string> format, StudioRamp ramp = StudioRamp.Fill, string? hint = null)
    {
        Minimum = double.IsFinite(min) ? min : 0;
        Maximum = double.IsFinite(max) && max > Minimum ? max : Minimum;
        _step = double.IsFinite(step) && step > 0 ? step : 1;
        _reset = double.IsFinite(reset) ? Math.Clamp(reset, Minimum, Maximum) : Minimum;
        _format = format;
        IsTabStop = true;
        UseSystemFocusVisuals = true;
        ManipulationMode = ManipulationModes.None;
        AutomationProperties.SetName(this, label);
        string help = UiText.Get("按住 Shift 微调，双击恢复默认值。");
        ToolTipService.SetToolTip(this, hint is null ? help : hint + "\n" + help);

        var track = new Grid { MinHeight = 36, CornerRadius = new CornerRadius(7), Background = Ramp(ramp) };
        bool solid = ramp == StudioRamp.Fill;
        track.Children.Add(new Border
        {
            RenderTransform = _fill, Background = solid ? Gradient(0x247da8, 0x4fc9cb) : new SolidColorBrush(Colors.White),
            Opacity = solid ? .95 : .12
        });
        track.Children.Add(new Border
        {
            Background = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0), EndPoint = new Point(0, 1),
                GradientStops =
                {
                    new GradientStop { Offset = 0, Color = Color.FromArgb(190, 11, 17, 30) },
                    new GradientStop { Offset = .66, Color = Color.FromArgb(166, 11, 17, 30) },
                    new GradientStop { Offset = 1, Color = Color.FromArgb(0, 11, 17, 30) }
                }
            }
        });
        var row = new Grid { Padding = new Thickness(11, 4, 10, 9), ColumnSpacing = 5 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var white = new SolidColorBrush(Colors.White);
        row.Children.Add(new TextBlock
        {
            Text = label, FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = white,
            TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center
        });
        _readout = new TextBlock
        {
            FontFamily = new FontFamily("Consolas"), FontSize = 14, Foreground = white,
            TextAlignment = TextAlignment.Right, MinWidth = 57, MaxWidth = 110, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(_readout, 1);
        row.Children.Add(_readout);
        track.Children.Add(row);
        _tick = new Border
        {
            Width = 1, Height = 7, Background = white, Opacity = .7, RenderTransform = _zero,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom
        };
        track.Children.Add(_tick);
        track.Children.Add(new Border
        {
            Width = 6, Height = 12, CornerRadius = new CornerRadius(3), Background = white,
            BorderBrush = Ink(0x141d2b), BorderThickness = new Thickness(1), RenderTransform = _cursor,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom
        });
        _outline = new Border
        {
            CornerRadius = track.CornerRadius, BorderThickness = new Thickness(1), BorderBrush = white,
            Opacity = .19, OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(90) }
        };
        track.Children.Add(_outline);
        Content = track;
        Value = _reset;
        SizeChanged += (_, _) => Paint();
        PointerEntered += (_, _) => _outline.Opacity = _pointer.HasValue ? 1 : .55;
        PointerExited += (_, _) => { if (!_pointer.HasValue) _outline.Opacity = .19; };
        PointerPressed += Begin;
        PointerMoved += Move;
        PointerReleased += End;
        PointerCanceled += End;
        PointerCaptureLost += End;
        Unloaded += (_, _) => Cancel();
        DoubleTapped += (_, e) => { Reset(); e.Handled = true; };
        KeyDown += KeyPressed;
    }

    private void Paint()
    {
        double span = Maximum - Minimum;
        if (!(span > 0) || !double.IsFinite(span)) return;
        double fraction = Math.Clamp((_value - Minimum) / span, 0, 1);
        double neutral = Minimum < 0 && Maximum > 0 ? 0 : _reset;
        _fill.ScaleX = fraction;
        _cursor.X = 2 + fraction * Math.Max(0, ActualWidth - 10);
        _tick.Visibility = neutral > Minimum && neutral < Maximum ? Visibility.Visible : Visibility.Collapsed;
        _zero.X = (neutral - Minimum) / span * ActualWidth;
    }

    private void Begin(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        if (_pointer.HasValue || !point.Properties.IsLeftButtonPressed || !CapturePointer(e.Pointer)) return;
        _pointer = e.Pointer.PointerId;
        Focus(FocusState.Pointer);
        _outline.Opacity = 1;
        _lastX = point.Position.X;
        _raw = Value;
        _fine = (e.KeyModifiers & VirtualKeyModifiers.Shift) != 0;
        Scrubbing?.Invoke(this, true);
        if (!_fine) Seek(_lastX);
        e.Handled = true;
    }

    private void Move(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId != _pointer) return;
        Seek(e.GetCurrentPoint(this).Position.X);
        e.Handled = true;
    }

    private void Seek(double x)
    {
        bool fine = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        double unit = (Maximum - Minimum) / Math.Max(1, ActualWidth);
        _raw = Math.Clamp(fine || _fine ? _raw + (x - _lastX) * unit * (fine ? .1 : 1)
                                        : Minimum + x * unit, Minimum, Maximum);
        _fine |= fine;
        _lastX = x;
        Edit(_raw >= Maximum ? Maximum : Minimum + Math.Round((_raw - Minimum) / _step) * _step);
    }

    private void End(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId == _pointer) Cancel();
    }

    public void Cancel()
    {
        if (!_pointer.HasValue) return;
        _pointer = null;
        _outline.Opacity = .19;
        Scrubbing?.Invoke(this, false);
        ReleasePointerCaptures();
    }

    private void KeyPressed(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Left: case VirtualKey.Down: Edit(Value - _step); break;
            case VirtualKey.Right: case VirtualKey.Up: Edit(Value + _step); break;
            case VirtualKey.Home: Edit(Minimum); break;
            case VirtualKey.End: Edit(Maximum); break;
            case VirtualKey.Delete: Reset(); break;
            default: return;
        }
        e.Handled = true;
    }

    private void Edit(double value)
    {
        if (!double.IsFinite(value)) return;
        double previous = Value;
        Value = value;
        if (Value != previous) Edited?.Invoke(Value, false);
    }

    public void Reset()
    {
        Value = _reset;
        Edited?.Invoke(Value, true);
    }

    private static SolidColorBrush Ink(int rgb) => new(Rgb(rgb));
    private static Color Rgb(int rgb) => Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    private static Brush Ramp(StudioRamp ramp) => ramp switch
    {
        StudioRamp.Temperature => Gradient(0x458fff, 0xadbccc, 0xffad48),
        StudioRamp.Tint => Gradient(0x36d798, 0x97aeba, 0xff65c6),
        StudioRamp.Hue => Gradient(0xff525e, 0xffcf45, 0x47df82, 0x38dbee, 0x596eff, 0xeb58de, 0xff525e),
        StudioRamp.Saturation => Gradient(0x858997, 0xd87590, 0xff364d),
        StudioRamp.Light => Gradient(0x10152b, 0x959eb0, 0xfff1cf),
        StudioRamp.Dim => Gradient(0xffefca, 0x7c91c2, 0x141934),
        StudioRamp.Contrast => Gradient(0x868fa0, 0x313949, 0xfffaf1),
        _ => Ink(0x39455b)
    };

    internal static LinearGradientBrush Gradient(params int[] colors)
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, .5), EndPoint = new Point(1, .5) };
        for (int i = 0; i < colors.Length; i++)
            brush.GradientStops.Add(new GradientStop { Color = Rgb(colors[i]), Offset = i / (colors.Length - 1d) });
        return brush;
    }
}
