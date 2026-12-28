using System;
using System.Globalization;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Controls;
using WallArchivist.Services;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace WallArchivist.Views;

internal enum StudioRamp { Fill, Temperature, Tint, Hue, Saturation, Light, Dim, Contrast }

/// <summary>
/// Studio V2 tactile filled-pill scrubber bar (§2.3).
/// Restyled in place: 32 DIP full-width radius-8 pill with clipped bipolar fill or semantic ramp wash,
/// 1x15 neutral tick, inside-left label, hover-only 16x16 reset glyph in reserved column (zero reflow),
/// click-to-type tabular readout, shared ScrubGesture, and zero per-frame allocations.
/// Programmatic Value synchronization never raises Edited.
/// </summary>
internal sealed class StudioScrubberBar : UserControl, IScrubSource
{
    private const double PillHeight = 32.0;

    private readonly GlassControlBrushes _brushes;
    private readonly bool _ownsBrushes;
    private readonly bool _isSemanticRamp;

    private readonly TranslateTransform _fillOffset = new();
    private readonly TranslateTransform _zero = new();
    private readonly TranslateTransform _valueLineOffset = new();

    private readonly Border _surface;
    private readonly Grid _trackCanvas;
    private readonly Border? _fillBar;
    private readonly Border? _valueLine;
    private readonly Border _tick;
    private readonly TextBlock _labelText;
    private readonly Button _resetButton;
    private readonly FontIcon _resetIcon;
    private readonly Grid _readoutContainer;
    private readonly Border _readoutHost;
    private readonly TextBlock _readout;
    private readonly Func<double, string> _format;
    private readonly double _step;
    private readonly double _reset;
    private readonly ScrubGesture _gesture;

    private TextBox? _inlineEditor;
    private double _minimum;
    private double _maximum;
    private double _value = double.NaN;
    private double _lastFormattedValue = double.NaN;
    private bool _hovered;
    private bool _editingValue;
    private bool _showResetButton = true;
    private bool _themeSubscribed;

    public event Action<double, bool>? Edited;
    public event Action<StudioScrubberBar, bool>? Scrubbing;
    public event Action<StudioScrubberBar>? ResetRequested;

    private event Action<FrameworkElement, bool>? _scrubSourceEvent;
    event Action<FrameworkElement, bool>? IScrubSource.Scrubbing
    {
        add => _scrubSourceEvent += value;
        remove => _scrubSourceEvent -= value;
    }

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
            UpdateVisualState();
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
            if (_value != _lastFormattedValue)
            {
                _lastFormattedValue = _value;
                string formatted = _format(clamped);
                _readout.Text = formatted;
                if (!_gesture.IsDragging)
                    AutomationProperties.SetItemStatus(this, formatted);
            }
            UpdateVisualState();
            Paint();
        }
    }

    public StudioScrubberBar(string label, double min, double max, double step, double reset,
        Func<double, string> format, StudioRamp ramp = StudioRamp.Fill, string? hint = null,
        GlassControlBrushes? brushes = null)
    {
        _minimum = double.IsFinite(min) ? min : 0;
        _maximum = double.IsFinite(max) && max > _minimum ? max : _minimum;
        _step = double.IsFinite(step) && step > 0 ? step : 1;
        _reset = double.IsFinite(reset) ? Math.Clamp(reset, _minimum, _maximum) : _minimum;
        _format = format;
        _isSemanticRamp = ramp is not (StudioRamp.Fill or StudioRamp.Dim);

        if (brushes is not null)
        {
            _brushes = brushes;
            _ownsBrushes = false;
        }
        else
        {
            _brushes = new GlassControlBrushes();
            _ownsBrushes = true;
        }

        Height = PillHeight;
        MinHeight = PillHeight;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        IsTabStop = true;
        UseSystemFocusVisuals = true;
        ManipulationMode = ManipulationModes.None;
        ProtectedCursor = ScrubGesture.SizeWestEastCursor;
        AutomationProperties.SetName(this, label);
        string help = UiText.Get("按住 Shift 微调，双击恢复默认值。");
        ToolTipService.SetToolTip(this, hint is null ? help : hint + "\n" + help);

        _trackCanvas = new Grid { Background = _brushes.Transparent };

        // Always draw clean proportional value fill matching sibling rows; semantic ramps add a crisp 3-DIP bottom spectrum ribbon.
        _fillBar = new Border
        {
            Width = 0,
            Background = _brushes.AccentFill,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,
            RenderTransform = _fillOffset,
            IsHitTestVisible = false
        };
        _trackCanvas.Children.Add(_fillBar);

        if (_isSemanticRamp)
        {
            _trackCanvas.Children.Add(new Border
            {
                Height = 3,
                Background = Ramp(ramp),
                Opacity = 0.85,
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                IsHitTestVisible = false
            });
            _valueLine = new Border
            {
                Width = 2,
                Height = 7,
                CornerRadius = new CornerRadius(1),
                Background = _brushes.Knob,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                RenderTransform = _valueLineOffset,
                IsHitTestVisible = false
            };
            _trackCanvas.Children.Add(_valueLine);
        }

        // 1x15 centered neutral tick (shown when bipolar: min < reset < max)
        _tick = new Border
        {
            Width = 1,
            Height = 15,
            CornerRadius = new CornerRadius(0.5),
            Background = _brushes.Tick,
            RenderTransform = _zero,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        _trackCanvas.Children.Add(_tick);

        // Foreground row: label left (12 DIP inset), reserved 18 DIP reset slot, tabular readout right
        var contentRow = new Grid
        {
            Padding = new Thickness(12, 0, 10, 0),
            ColumnSpacing = 4,
            VerticalAlignment = VerticalAlignment.Center
        };
        contentRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        contentRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) }); // reserved slot, zero reflow
        contentRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _labelText = new TextBlock
        {
            Text = label,
            FontSize = 13,
            LineHeight = 18,
            FontWeight = FontWeights.Normal,
            Foreground = _brushes.TextPrimary,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        contentRow.Children.Add(_labelText);

        _resetIcon = new FontIcon
        {
            Glyph = "\uE7A7",
            FontSize = 10,
            Foreground = _brushes.TextSecondary
        };
        _resetButton = new Button
        {
            Width = 16,
            Height = 16,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Background = _brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Center,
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
        contentRow.Children.Add(_resetButton);

        _readoutContainer = new Grid { VerticalAlignment = VerticalAlignment.Center };
        _readout = new TextBlock
        {
            FontSize = 13,
            LineHeight = 18,
            FontWeight = FontWeights.Normal,
            Foreground = _brushes.TextPrimary,
            TextAlignment = TextAlignment.Right,
            MinWidth = 40,
            MaxWidth = 110,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(_readout, FontNumeralAlignment.Tabular);
        _readoutHost = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(4, 1, 2, 1),
            Background = _brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center,
            Child = _readout
        };
        ToolTipService.SetToolTip(_readoutHost, UiText.Get("单击输入精确数值"));
        _readoutHost.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(_readoutHost).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            BeginInlineEdit();
        };
        _readoutContainer.Children.Add(_readoutHost);
        Grid.SetColumn(_readoutContainer, 2);
        contentRow.Children.Add(_readoutContainer);
        _trackCanvas.Children.Add(contentRow);

        _surface = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Background = _brushes.Card,
            BorderBrush = _brushes.Border,
            Child = _trackCanvas
        };
        Content = _surface;

        _gesture = new ScrubGesture(
            host: this,
            trackProvider: () => _trackCanvas,
            clickBehavior: ScrubClickBehavior.JumpToPosition,
            getMin: () => _minimum,
            getMax: () => _maximum,
            getStep: () => _step,
            getReset: () => _reset,
            getValue: () => _value,
            setQuietValue: v => Value = v,
            onValueEdited: HandleGestureEdited,
            onScrubbingChanged: HandleScrubbingChanged,
            onTypeEditRequested: BeginInlineEdit,
            isExcludedSource: IsInsideInteractiveChild,
            isEditingInline: () => _editingValue);
        _gesture.Attach();

        if (_ownsBrushes)
            ApplyFallbackTheme();
        Value = _reset;

        _trackCanvas.SizeChanged += (_, _) => Paint();
        PointerEntered += (_, _) => { _hovered = true; UpdateVisualState(); };
        PointerExited += (_, _) => { _hovered = false; UpdateVisualState(); };
        IsEnabledChanged += (_, _) =>
        {
            Opacity = IsEnabled ? 1.0 : 0.45;
            if (!IsEnabled)
            {
                Cancel();
                CloseInlineEdit(commit: false);
            }
        };
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_ownsBrushes && !_themeSubscribed)
        {
            ThemeService.Active.ThemeChanged += OnThemeChanged;
            _themeSubscribed = true;
            ApplyFallbackTheme();
        }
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
            dq.TryEnqueue(ApplyFallbackTheme);
            return;
        }
        ApplyFallbackTheme();
    }

    private void ApplyFallbackTheme()
    {
        if (!_ownsBrushes) return;
        var theme = ThemeService.Active;
        var sig = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme);
        var palette = SecondaryGlassSurfacePalette.Compute(sig);
        var accent = theme.AccentColor;
        if (accent.A == 0) accent = ThemeService.Brush("PrimaryBrush").Color;
        if (accent.A == 0) accent = ThemeService.Brush("TextPrimaryBrush").Color;
        _brushes.Update(
            palette,
            accent,
            theme.IsHighContrast,
            ThemeService.Brush("BackgroundBrush").Color,
            ThemeService.Brush("TextPrimaryBrush").Color,
            ThemeService.Brush("PrimaryBrush").Color);
        UpdateVisualState();
    }

    private bool IsModified()
    {
        double tolerance = Math.Min(1e-4, _step * 0.25);
        return double.IsFinite(_value) && Math.Abs(_value - _reset) > tolerance;
    }

    private void UpdateVisualState()
    {
        bool dragging = _gesture.IsDragging;
        bool modified = IsModified();
        _surface.BorderBrush = dragging || _hovered || _editingValue ? _brushes.BorderHover : _brushes.Border;
        _surface.Background = dragging ? _brushes.CardPressed : (_hovered ? _brushes.CardHover : _brushes.Card);
        if (_fillBar is not null)
            _fillBar.Background = dragging ? _brushes.AccentFillPressed : _brushes.AccentFill;
        _readout.Foreground = modified ? _brushes.Accent : _brushes.TextPrimary;
        // Hover-only reset glyph when modified (reserved 18-DIP slot prevents any reflow).
        _resetButton.Visibility = _showResetButton && modified && _hovered && !_editingValue && !dragging
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void Paint()
    {
        double span = _maximum - _minimum;
        double trackWidth = _trackCanvas.ActualWidth;
        if (!(span > 0) || !double.IsFinite(span) || trackWidth <= 0 || !double.IsFinite(_value)) return;

        var (startFrac, endFrac, showTick, tickFrac) = ScrubMath.ComputeFillSpan(_minimum, _maximum, _reset, _value);

        if (_fillBar is not null)
        {
            _fillOffset.X = startFrac * trackWidth;
            _fillBar.Width = Math.Max(0.0, (endFrac - startFrac) * trackWidth);
        }

        if (_valueLine is not null)
        {
            double valFrac = Math.Clamp((_value - _minimum) / span, 0.0, 1.0);
            _valueLineOffset.X = Math.Clamp(valFrac * trackWidth - 1.0, 0.0, Math.Max(0.0, trackWidth - 2.0));
        }

        _tick.Visibility = showTick ? Visibility.Visible : Visibility.Collapsed;
        if (showTick)
            _zero.X = tickFrac * trackWidth - 0.5;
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
        if (_gesture.IsDragging || _editingValue) return;
        _editingValue = true;

        if (_inlineEditor is null)
        {
            _inlineEditor = new TextBox
            {
                Style = Application.Current.Resources.TryGetValue("GlassCompactTextBoxStyle", out var styleObj) ? styleObj as Style : null,
                FontSize = 13,
                TextAlignment = TextAlignment.Right,
                MinWidth = 56,
                MaxWidth = 96,
                Height = 28,
                MinHeight = 28,
                Padding = new Thickness(6, 0, 6, 0),
                CornerRadius = new CornerRadius(5),
                VerticalAlignment = VerticalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            Typography.SetNumeralAlignment(_inlineEditor, FontNumeralAlignment.Tabular);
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
                if (_editingValue) CloseInlineEdit(commit: false);
            };
            _readoutContainer.Children.Add(_inlineEditor);
        }

        _readoutHost.Visibility = Visibility.Collapsed;
        _inlineEditor.Visibility = Visibility.Visible;
        _inlineEditor.Text = FormatEditableNumber(_value);
        UpdateVisualState();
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
        UpdateVisualState();

        if (!commit || !ScrubMath.TryParseNumericInput(rawText, out double parsed))
            return;

        if (AllowOutOfRangeInput)
        {
            if (parsed < _minimum) _minimum = parsed;
            if (parsed > _maximum) _maximum = parsed;
        }
        else
        {
            parsed = Math.Clamp(parsed, _minimum, _maximum);
        }

        double prev = _value;
        Value = parsed;
        if (_value != prev)
        {
            AutomationProperties.SetItemStatus(this, _readout.Text);
            Edited?.Invoke(_value, true);
        }
    }

    private static string FormatEditableNumber(double val)
    {
        if (!double.IsFinite(val)) return "0";
        double rounded = Math.Abs(val) < 1e-9 ? 0 : Math.Round(val, 4);
        return rounded.ToString("0.####", CultureInfo.InvariantCulture);
    }

    private void HandleGestureEdited(double value, bool isCommit)
    {
        if (isCommit)
            AutomationProperties.SetItemStatus(this, _readout.Text);
        Edited?.Invoke(value, isCommit);
    }

    private void HandleScrubbingChanged(bool started)
    {
        UpdateVisualState();
        if (!started)
            AutomationProperties.SetItemStatus(this, _readout.Text);
        Scrubbing?.Invoke(this, started);
        _scrubSourceEvent?.Invoke(this, started);
    }

    public void Cancel() => _gesture.Cancel();

    public void Reset()
    {
        Value = _reset;
        AutomationProperties.SetItemStatus(this, _readout.Text);
        Edited?.Invoke(Value, true);
    }

    private static Color Rgb(int rgb) => Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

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
}
