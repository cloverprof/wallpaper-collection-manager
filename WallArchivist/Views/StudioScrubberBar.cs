using System.Globalization;
using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace WallArchivist.Views;

internal enum StudioRamp { Fill, Temperature, Tint, Hue, Saturation, Light, Dim, Contrast }

/// <summary>
/// Lightroom / Capture One style precision scrubber bar.
/// Two-row transparent glass layout: label + embedded reset + click-to-type Consolas readout over a 3.5px precision track
/// with bipolar neutral fill, restrained low-glare color ramps, 1.5x7 neutral tick, and 11x11 circular thumb.
/// Programmatic Value synchronization never raises Edited.
/// </summary>
internal sealed class StudioScrubberBar : UserControl
{
    private const double TrackInset = 6.5;
    private const double ThumbSize = 11.0;
    private const double ThumbAnchorSize = 17.0;
    private static readonly FontFamily InlineMonoFont = new("Cascadia Mono, Consolas, Microsoft YaHei UI");

    private readonly TranslateTransform _fillOffset = new();
    private readonly TranslateTransform _cursor = new();
    private readonly TranslateTransform _zero = new();

    private readonly SolidColorBrush _hoverBgBrush = new();
    private readonly SolidColorBrush _readoutHoverBgBrush = new(Colors.Transparent);
    private readonly SolidColorBrush _trackBgBrush = new();
    private readonly SolidColorBrush _trackBorderBrush = new();
    private readonly SolidColorBrush _tickBrush = new();
    private readonly SolidColorBrush _thumbFillBrush = new();
    private readonly SolidColorBrush _thumbBorderBrush = new();
    private readonly SolidColorBrush _thumbGlowBrush = new();
    private readonly SolidColorBrush _resetFgBrush = new();

    private readonly Grid _trackCanvas;
    private readonly Border _hoverSurface;
    private readonly TextBlock _labelText;
    private readonly Button _resetButton;
    private readonly FontIcon _resetIcon;
    private readonly Grid _readoutContainer;
    private readonly Border _readoutHost;
    private readonly TextBlock _readout;
    private readonly Border? _fillBar;
    private readonly Border _tick;
    private readonly Border _thumb;
    private readonly Border _thumbGlow;
    private readonly Func<double, string> _format;
    private readonly double _step;
    private readonly double _reset;

    private TextBox? _inlineEditor;
    private double _minimum;
    private double _maximum;
    private double _value = double.NaN;
    private uint? _pointer;
    private double _lastX;
    private double _raw;
    private bool _fine;
    private bool _hovered;
    private bool _readoutHovered;
    private bool _editingValue;
    private bool _showResetButton = true;
    private bool _themeSubscribed;

    public event Action<double, bool>? Edited;
    public event Action<StudioScrubberBar, bool>? Scrubbing;
    public event Action<StudioScrubberBar>? ResetRequested;

    public double Minimum
    {
        get => _minimum;
        set
        {
            if (!double.IsFinite(value) || value == _minimum) return;
            _minimum = value;
            Paint();
        }
    }

    public double Maximum
    {
        get => _maximum;
        set
        {
            if (!double.IsFinite(value) || value == _maximum) return;
            _maximum = value;
            Paint();
        }
    }

    public bool ShowResetButton
    {
        get => _showResetButton;
        set
        {
            if (_showResetButton == value) return;
            _showResetButton = value;
            UpdateResetButtonVisibility();
        }
    }

    public bool AllowOutOfRangeInput { get; set; }

    public double Value
    {
        get => _value;
        set
        {
            double clamped = double.IsFinite(value) ? Math.Clamp(value, _minimum, _maximum) : _reset;
            if (clamped == _value) return;
            _value = clamped;
            _readout.Text = _format(clamped);
            AutomationProperties.SetItemStatus(this, _readout.Text);
            UpdateResetButtonVisibility();
            Paint();
        }
    }

    public StudioScrubberBar(string label, double min, double max, double step, double reset,
        Func<double, string> format, StudioRamp ramp = StudioRamp.Fill, string? hint = null)
    {
        _minimum = double.IsFinite(min) ? min : 0;
        _maximum = double.IsFinite(max) && max > _minimum ? max : _minimum;
        _step = double.IsFinite(step) && step > 0 ? step : 1;
        _reset = double.IsFinite(reset) ? Math.Clamp(reset, _minimum, _maximum) : _minimum;
        _format = format;

        IsTabStop = true;
        UseSystemFocusVisuals = true;
        ManipulationMode = ManipulationModes.None;
        AutomationProperties.SetName(this, label);
        string help = UiText.Get("按住 Shift 微调，双击恢复默认值。");
        ToolTipService.SetToolTip(this, hint is null ? help : hint + "\n" + help);

        var root = new Grid
        {
            MinHeight = 36,
            Padding = new Thickness(4, 2, 4, 2),
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Colors.Transparent)
        };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(16) });

        _hoverSurface = new Border
        {
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(-4, -2, -4, -2),
            Background = _hoverBgBrush,
            Opacity = 0,
            IsHitTestVisible = false,
            OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(90) }
        };
        Grid.SetRowSpan(_hoverSurface, 2);
        root.Children.Add(_hoverSurface);

        // Row 0: Label (left) + Embedded micro reset (18x18) + Click-to-type Consolas readout (right)
        var headerRow = new Grid { ColumnSpacing = 4, MinHeight = 18 };
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _labelText = new TextBlock
        {
            Text = label,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        headerRow.Children.Add(_labelText);

        _resetIcon = new FontIcon
        {
            Glyph = "\uE7A7",
            FontSize = 10,
            Foreground = _resetFgBrush
        };
        _resetButton = new Button
        {
            Width = 18,
            Height = 18,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Content = _resetIcon
        };
        string resetTip = UiText.Get("恢复此项默认值");
        ToolTipService.SetToolTip(_resetButton, resetTip);
        AutomationProperties.SetName(_resetButton, resetTip);
        _resetButton.Click += (_, _) =>
        {
            Cancel();
            CloseInlineEdit(commit: false);
            if (ResetRequested is not null) ResetRequested.Invoke(this);
            else Reset();
        };
        Grid.SetColumn(_resetButton, 1);
        headerRow.Children.Add(_resetButton);

        _readoutContainer = new Grid { VerticalAlignment = VerticalAlignment.Center };
        _readout = new TextBlock
        {
            FontSize = 12,
            Opacity = 0.88,
            TextAlignment = TextAlignment.Right,
            MinWidth = 44,
            MaxWidth = 110,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(_readout, FontNumeralAlignment.Tabular);
        _readoutHost = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(4, 0, 3, 0),
            Background = _readoutHoverBgBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Child = _readout
        };
        ToolTipService.SetToolTip(_readoutHost, UiText.Get("单击输入精确数值"));
        _readoutHost.PointerEntered += (_, _) =>
        {
            _readoutHovered = true;
            ApplyReadoutHoverBrush();
        };
        _readoutHost.PointerExited += (_, _) =>
        {
            _readoutHovered = false;
            ApplyReadoutHoverBrush();
        };
        _readoutHost.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(_readoutHost).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            BeginInlineEdit();
        };
        _readoutContainer.Children.Add(_readoutHost);
        Grid.SetColumn(_readoutContainer, 2);
        headerRow.Children.Add(_readoutContainer);
        root.Children.Add(headerRow);

        // Row 1: 16 DIP generous hit-zone hosting the 3.5px precision track, neutral tick, and 11x11 thumb
        _trackCanvas = new Grid
        {
            Height = 16,
            Background = new SolidColorBrush(Colors.Transparent)
        };

        var trackVisual = new Border
        {
            Height = 3.5,
            CornerRadius = new CornerRadius(1.75),
            Margin = new Thickness(TrackInset, 0, TrackInset, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Background = ramp == StudioRamp.Fill ? _trackBgBrush : Ramp(ramp),
            BorderBrush = ramp == StudioRamp.Fill ? null : _trackBorderBrush,
            BorderThickness = ramp == StudioRamp.Fill ? new Thickness(0) : new Thickness(0.5)
        };
        _trackCanvas.Children.Add(trackVisual);

        if (ramp == StudioRamp.Fill)
        {
            var fillHost = new Grid
            {
                Height = 3.5,
                Margin = new Thickness(TrackInset, 0, TrackInset, 0),
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
            _fillBar = new Border
            {
                Height = 3.5,
                Width = 0,
                CornerRadius = new CornerRadius(1.75),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                RenderTransform = _fillOffset
            };
            fillHost.Children.Add(_fillBar);
            _trackCanvas.Children.Add(fillHost);
        }

        _tick = new Border
        {
            Width = 1,
            Height = 15,
            CornerRadius = new CornerRadius(0.5),
            Background = _tickBrush,
            RenderTransform = _zero,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        _trackCanvas.Children.Add(_tick);

        var thumbAnchor = new Grid
        {
            Width = ThumbAnchorSize,
            Height = ThumbAnchorSize,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransform = _cursor,
            IsHitTestVisible = false
        };
        _thumbGlow = new Border
        {
            Width = ThumbAnchorSize,
            Height = ThumbAnchorSize,
            CornerRadius = new CornerRadius(ThumbAnchorSize / 2.0),
            Background = _thumbGlowBrush,
            Opacity = 0,
            OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(95) }
        };
        _thumb = new Border
        {
            Width = ThumbSize,
            Height = ThumbSize,
            CornerRadius = new CornerRadius(ThumbSize / 2.0),
            Background = _thumbFillBrush,
            BorderBrush = _thumbBorderBrush,
            BorderThickness = new Thickness(1.5),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            CenterPoint = new Vector3((float)(ThumbSize / 2.0), (float)(ThumbSize / 2.0), 0f),
            ScaleTransition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(95) }
        };
        thumbAnchor.Children.Add(_thumbGlow);
        thumbAnchor.Children.Add(_thumb);
        _trackCanvas.Children.Add(thumbAnchor);

        Grid.SetRow(_trackCanvas, 1);
        root.Children.Add(_trackCanvas);

        Content = root;
        ApplyTheme();
        Value = _reset;

        _trackCanvas.SizeChanged += (_, _) => Paint();
        PointerEntered += (_, _) => { _hovered = true; UpdateVisualState(); };
        PointerExited += (_, _) => { _hovered = false; UpdateVisualState(); };
        PointerPressed += Begin;
        PointerMoved += Move;
        PointerReleased += End;
        PointerCanceled += End;
        PointerCaptureLost += End;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        DoubleTapped += (_, e) =>
        {
            if (_editingValue || IsInsideInteractiveChild(e.OriginalSource as DependencyObject)) return;
            Reset();
            e.Handled = true;
        };
        KeyDown += KeyPressed;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_themeSubscribed)
        {
            ThemeService.Active.ThemeChanged += OnThemeChanged;
            _themeSubscribed = true;
        }
        ApplyTheme();
        Paint();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        Cancel();
        CloseInlineEdit(commit: false);
        if (_themeSubscribed)
        {
            ThemeService.Active.ThemeChanged -= OnThemeChanged;
            _themeSubscribed = false;
        }
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (DispatcherQueue is { } dq && !dq.HasThreadAccess)
        {
            dq.TryEnqueue(ApplyTheme);
            return;
        }
        ApplyTheme();
    }

    private void ApplyTheme()
    {
        var theme = ThemeService.Active;
        bool light = theme.Mode == ElementTheme.Light;
        var textPrimary = ThemeService.Brush("TextPrimaryBrush");
        var primaryBrush = ThemeService.Brush("PrimaryBrush");
        var accent = theme.AccentColor;
        if (accent.A == 0 && primaryBrush.Color.A > 0) accent = primaryBrush.Color;
        if (accent.A == 0) accent = textPrimary.Color;

        _labelText.Foreground = textPrimary;
        _readout.Foreground = textPrimary;
        if (_fillBar is not null) _fillBar.Background = primaryBrush;

        _resetFgBrush.Color = light
            ? Color.FromArgb(185, 51, 65, 85)
            : Color.FromArgb(190, 203, 213, 225);
        _hoverBgBrush.Color = light
            ? Color.FromArgb(14, 15, 23, 42)
            : Color.FromArgb(18, 255, 255, 255);
        _trackBgBrush.Color = light
            ? Color.FromArgb(38, 15, 23, 42)
            : Color.FromArgb(46, 255, 255, 255);
        _trackBorderBrush.Color = light
            ? Color.FromArgb(48, 15, 23, 42)
            : Color.FromArgb(30, 255, 255, 255);
        _tickBrush.Color = light
            ? Color.FromArgb(115, 15, 23, 42)
            : Color.FromArgb(120, 255, 255, 255);
        _thumbFillBrush.Color = light
            ? Color.FromArgb(255, 255, 255, 255)
            : Color.FromArgb(255, 248, 250, 252);
        _thumbGlowBrush.Color = accent;

        ApplyReadoutHoverBrush();
        UpdateVisualState();
    }

    private void ApplyReadoutHoverBrush()
    {
        if (!_readoutHovered)
        {
            _readoutHoverBgBrush.Color = Colors.Transparent;
            return;
        }
        bool light = ThemeService.Active.Mode == ElementTheme.Light;
        _readoutHoverBgBrush.Color = light
            ? Color.FromArgb(22, 15, 23, 42)
            : Color.FromArgb(28, 255, 255, 255);
    }

    private void UpdateVisualState()
    {
        bool active = _pointer.HasValue;
        bool hot = active || _hovered;
        bool light = ThemeService.Active.Mode == ElementTheme.Light;
        var accent = ThemeService.Active.AccentColor;
        if (accent.A == 0) accent = ThemeService.Brush("PrimaryBrush").Color;

        _hoverSurface.Opacity = active ? 1.0 : (_hovered ? 0.72 : 0.0);
        _thumb.Scale = hot ? new Vector3(1.2f, 1.2f, 1f) : Vector3.One;
        _thumbGlow.Opacity = active ? 0.30 : (_hovered ? 0.16 : 0.0);
        _thumbBorderBrush.Color = active
            ? accent
            : light
                ? (_hovered ? accent : Color.FromArgb(145, 30, 41, 59))
                : (_hovered ? Color.FromArgb(215, accent.R, accent.G, accent.B) : Color.FromArgb(140, 12, 18, 28));
    }

    private void UpdateResetButtonVisibility()
    {
        double tolerance = Math.Min(1e-4, _step * 0.25);
        bool modified = _showResetButton && double.IsFinite(_value) && Math.Abs(_value - _reset) > tolerance;
        _resetButton.Visibility = modified ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Paint()
    {
        double span = _maximum - _minimum;
        double canvasWidth = _trackCanvas.ActualWidth;
        if (!(span > 0) || !double.IsFinite(span) || canvasWidth <= 0) return;

        double trackWidth = Math.Max(0, canvasWidth - TrackInset * 2.0);
        double fraction = Math.Clamp((_value - _minimum) / span, 0, 1);
        double neutral = _minimum < 0 && _maximum > 0 ? 0 : _reset;

        if (_fillBar is not null)
        {
            double startFrac;
            double endFrac;
            if (_minimum < 0 && _maximum > 0)
            {
                double zeroFrac = Math.Clamp((0 - _minimum) / span, 0, 1);
                startFrac = Math.Min(zeroFrac, fraction);
                endFrac = Math.Max(zeroFrac, fraction);
            }
            else
            {
                startFrac = 0;
                endFrac = fraction;
            }
            _fillOffset.X = startFrac * trackWidth;
            _fillBar.Width = Math.Max(0, (endFrac - startFrac) * trackWidth);
        }

        double centerX = TrackInset + fraction * trackWidth;
        _cursor.X = centerX - ThumbAnchorSize / 2.0;

        bool showTick = neutral > _minimum && neutral < _maximum;
        _tick.Visibility = showTick ? Visibility.Visible : Visibility.Collapsed;
        if (showTick)
        {
            double neutralFrac = Math.Clamp((neutral - _minimum) / span, 0, 1);
            _zero.X = TrackInset + neutralFrac * trackWidth - 0.5;
        }
    }

    private bool IsInsideInteractiveChild(DependencyObject? source)
    {
        var current = source;
        while (current is not null && !ReferenceEquals(current, this))
        {
            if (ReferenceEquals(current, _resetButton)
                || ReferenceEquals(current, _readoutHost)
                || (_inlineEditor is not null && ReferenceEquals(current, _inlineEditor)))
            {
                return true;
            }
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private void BeginInlineEdit()
    {
        if (_pointer.HasValue || _editingValue) return;
        _editingValue = true;

        if (_inlineEditor is null)
        {
            _inlineEditor = new TextBox
            {
                Style = Application.Current.Resources.TryGetValue("GlassCompactTextBoxStyle", out var styleObj) ? styleObj as Style : null,
                FontFamily = InlineMonoFont,
                FontSize = 12,
                TextAlignment = TextAlignment.Right,
                MinWidth = 54,
                MaxWidth = 88,
                Height = 22,
                MinHeight = 22,
                Padding = new Thickness(5, 0, 5, 0),
                CornerRadius = new CornerRadius(4),
                VerticalAlignment = VerticalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            _inlineEditor.KeyDown += (_, e) =>
            {
                if (e.Key == VirtualKey.Enter)
                {
                    e.Handled = true;
                    CloseInlineEdit(commit: true);
                    Focus(FocusState.Programmatic);
                }
                else if (e.Key == VirtualKey.Escape)
                {
                    e.Handled = true;
                    CloseInlineEdit(commit: false);
                    Focus(FocusState.Programmatic);
                }
            };
            _inlineEditor.LostFocus += (_, _) =>
            {
                // Cancel (instead of committing a partial value) when focus was lost due to window deactivation / Alt-Tab.
                if (_editingValue) CloseInlineEdit(commit: GetActiveWindow() != 0);
            };
            _readoutContainer.Children.Add(_inlineEditor);
        }

        _readoutHost.Visibility = Visibility.Collapsed;
        _inlineEditor.Visibility = Visibility.Visible;
        _inlineEditor.Text = FormatEditableNumber(_value);
        _inlineEditor.Focus(FocusState.Programmatic);
        _inlineEditor.SelectAll();
    }

    private void CloseInlineEdit(bool commit)
    {
        if (!_editingValue) return;
        _editingValue = false;

        string? rawText = _inlineEditor?.Text;
        if (_inlineEditor is not null)
            _inlineEditor.Visibility = Visibility.Collapsed;
        _readoutHost.Visibility = Visibility.Visible;

        if (!commit || string.IsNullOrWhiteSpace(rawText)) return;
        string cleaned = rawText.Trim()
            .Replace("px", "", StringComparison.OrdinalIgnoreCase)
            .TrimEnd('%', '°', ' ')
            .Replace('−', '-')
            .Replace('－', '-');
        if (!double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
            && !double.TryParse(cleaned, NumberStyles.Float, CultureInfo.CurrentCulture, out parsed))
        {
            return;
        }
        if (!double.IsFinite(parsed)) return;

        if (AllowOutOfRangeInput)
        {
            if (parsed < _minimum) _minimum = parsed;
            if (parsed > _maximum) _maximum = parsed;
        }
        else
        {
            parsed = Math.Clamp(parsed, _minimum, _maximum);
        }

        Edit(parsed, immediate: true);
    }

    private string FormatEditableNumber(double val)
    {
        if (!double.IsFinite(val)) return "0";
        double rounded = Math.Abs(val) < 1e-9 ? 0 : Math.Round(val, 4);
        return rounded.ToString("0.####", CultureInfo.InvariantCulture);
    }

    private void Begin(object sender, PointerRoutedEventArgs e)
    {
        if (_editingValue || IsInsideInteractiveChild(e.OriginalSource as DependencyObject)) return;
        var point = e.GetCurrentPoint(_trackCanvas);
        if (_pointer.HasValue || !point.Properties.IsLeftButtonPressed || !CapturePointer(e.Pointer)) return;
        _pointer = e.Pointer.PointerId;
        Focus(FocusState.Pointer);
        UpdateVisualState();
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
        Seek(e.GetCurrentPoint(_trackCanvas).Position.X);
        e.Handled = true;
    }

    private void Seek(double x)
    {
        bool fine = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        double trackWidth = Math.Max(1.0, _trackCanvas.ActualWidth - TrackInset * 2.0);
        double unit = (_maximum - _minimum) / trackWidth;
        double clampedX = Math.Clamp(x - TrackInset, 0, trackWidth);
        _raw = Math.Clamp(fine || _fine ? _raw + (x - _lastX) * unit * (fine ? .1 : 1)
                                        : _minimum + clampedX * unit, _minimum, _maximum);
        _fine |= fine;
        _lastX = x;
        double snapped = _raw >= _maximum ? _maximum : _minimum + Math.Round((_raw - _minimum) / _step) * _step;
        Edit(snapped, immediate: false);
    }

    private void End(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId == _pointer) Cancel();
    }

    public void Cancel()
    {
        if (!_pointer.HasValue) return;
        _pointer = null;
        UpdateVisualState();
        Scrubbing?.Invoke(this, false);
        ReleasePointerCaptures();
    }

    private void KeyPressed(object sender, KeyRoutedEventArgs e)
    {
        if (_editingValue) return;
        switch (e.Key)
        {
            case VirtualKey.Left: case VirtualKey.Down: Edit(Value - _step, immediate: false); break;
            case VirtualKey.Right: case VirtualKey.Up: Edit(Value + _step, immediate: false); break;
            case VirtualKey.Home: Edit(_minimum, immediate: true); break;
            case VirtualKey.End: Edit(_maximum, immediate: true); break;
            case VirtualKey.Delete: Reset(); break;
            default: return;
        }
        e.Handled = true;
    }

    private void Edit(double value, bool immediate)
    {
        if (!double.IsFinite(value)) return;
        double previous = Value;
        Value = value;
        if (Value != previous) Edited?.Invoke(Value, immediate);
    }

    public void Reset()
    {
        Value = _reset;
        Edited?.Invoke(Value, true);
    }

    private static Color Rgb(int rgb) => Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    // Restrained, low-glare precision color gamut bands for 3.5px tracks
    private static Brush Ramp(StudioRamp ramp) => ramp switch
    {
        StudioRamp.Temperature => Gradient(0x5B8FD9, 0x94A0B0, 0xE5A456),
        StudioRamp.Tint => Gradient(0x4AB892, 0x94A0B0, 0xD96BA8),
        StudioRamp.Hue => Gradient(0xD95B66, 0xD9B44A, 0x56B87A, 0x49B0C9, 0x687AD9, 0xC462BA, 0xD95B66),
        StudioRamp.Saturation => Gradient(0x7B8290, 0xBD6B82, 0xD9485C),
        StudioRamp.Light => Gradient(0x232938, 0x848D9E, 0xEDE2C8),
        StudioRamp.Dim => Gradient(0xEDE2C8, 0x6E7FA8, 0x1E2438),
        StudioRamp.Contrast => Gradient(0x7E8694, 0x384152, 0xE8EBF2),
        _ => new SolidColorBrush(Rgb(0x475569))
    };

    internal static LinearGradientBrush Gradient(params int[] colors)
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, .5), EndPoint = new Point(1, .5) };
        for (int i = 0; i < colors.Length; i++)
            brush.GradientStops.Add(new GradientStop { Color = Rgb(colors[i]), Offset = i / (colors.Length - 1d) });
        return brush;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint GetActiveWindow();
}
