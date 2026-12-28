using System;
using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using Windows.System;

namespace WallArchivist.Controls;

/// <summary>
/// Compact 28 DIP tactile numeric scrub pill (§2.4).
/// Drag = relative scrub (Shift = 0.1x), click = inline type-edit, double-click = reset.
/// Always placed in 2-col pairs or 3-col triplets. Zero allocations per pointer move.
/// </summary>
internal sealed class NumericScrubPill : UserControl, IScrubSource
{
    private const double ProgressInset = 6.0;

    private readonly GlassControlBrushes _brushes;
    private readonly Border _surface;
    private readonly Grid _trackGrid;
    private readonly Grid _progressHost;
    private readonly Border _progressFill;
    private readonly TranslateTransform _progressOffset = new();
    private readonly Border _neutralTick;
    private readonly TranslateTransform _tickOffset = new();
    private readonly TextBlock _labelText;
    private readonly TextBlock _valueText;
    private readonly Grid _contentRow;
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
    private bool _editingInline;

    public event Action<double, bool>? Edited;
    public event Action<FrameworkElement, bool>? Scrubbing;

    public bool AllowOutOfRangeInput { get; set; }

    public double Minimum
    {
        get => _minimum;
        set
        {
            if (!double.IsFinite(value) || value == _minimum) return;
            _minimum = value;
            UpdateProgressGeometry();
        }
    }

    public double Maximum
    {
        get => _maximum;
        set
        {
            if (!double.IsFinite(value) || value == _maximum) return;
            _maximum = value;
            UpdateProgressGeometry();
        }
    }

    /// <summary>
    /// Quiet setter: never raises <see cref="Edited"/>.
    /// </summary>
    public double Value
    {
        get => _value;
        set
        {
            double clamped = double.IsFinite(value) ? Math.Clamp(value, _minimum, _maximum) : _reset;
            if (clamped == _value) return;
            _value = clamped;
            SyncReadout(updateAutomationStatus: !_gesture.IsDragging);
            UpdateProgressGeometry();
            UpdateChromeState();
        }
    }

    public NumericScrubPill(
        string label,
        double min,
        double max,
        double step,
        double reset,
        Func<double, string> format,
        GlassControlBrushes brushes,
        string? tooltip = null,
        Func<double, bool, double>? postSnapTransform = null)
    {
        _brushes = brushes;
        _minimum = double.IsFinite(min) ? min : 0.0;
        _maximum = double.IsFinite(max) && max > _minimum ? max : _minimum + 1.0;
        _step = double.IsFinite(step) && step > 0 ? step : 1.0;
        _reset = double.IsFinite(reset) ? Math.Clamp(reset, _minimum, _maximum) : _minimum;
        _format = format;

        Height = 28;
        MinHeight = 28;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        IsTabStop = true;
        UseSystemFocusVisuals = true;
        ManipulationMode = ManipulationModes.None;
        ProtectedCursor = ScrubGesture.SizeWestEastCursor;
        AutomationProperties.SetName(this, label);
        if (!string.IsNullOrWhiteSpace(tooltip))
            ToolTipService.SetToolTip(this, tooltip);

        _trackGrid = new Grid { Background = _brushes.Transparent };

        _contentRow = new Grid
        {
            Padding = new Thickness(8, 0, 8, 2),
            ColumnSpacing = 4,
            VerticalAlignment = VerticalAlignment.Center
        };
        _contentRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _contentRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _labelText = new TextBlock
        {
            Text = label,
            FontSize = 12,
            LineHeight = 17,
            FontWeight = FontWeights.Normal,
            Foreground = _brushes.TextSecondary,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        _contentRow.Children.Add(_labelText);

        _valueText = new TextBlock
        {
            FontSize = 13,
            LineHeight = 18,
            FontWeight = FontWeights.Normal,
            Foreground = _brushes.TextPrimary,
            TextAlignment = TextAlignment.Right,
            TextTrimming = TextTrimming.Clip,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        Typography.SetNumeralAlignment(_valueText, FontNumeralAlignment.Tabular);
        Grid.SetColumn(_valueText, 1);
        _contentRow.Children.Add(_valueText);

        _trackGrid.Children.Add(_contentRow);

        // 2-DIP progress line inset 6 DIP at bottom
        _progressHost = new Grid
        {
            Height = 2,
            Margin = new Thickness(ProgressInset, 0, ProgressInset, 2),
            VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false
        };
        _progressFill = new Border
        {
            Height = 2,
            Width = 0,
            CornerRadius = new CornerRadius(1),
            Background = _brushes.AccentFill,
            HorizontalAlignment = HorizontalAlignment.Left,
            RenderTransform = _progressOffset
        };
        _neutralTick = new Border
        {
            Width = 1,
            Height = 4,
            Background = _brushes.Tick,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransform = _tickOffset,
            Visibility = Visibility.Collapsed
        };
        _progressHost.Children.Add(_progressFill);
        _progressHost.Children.Add(_neutralTick);
        _trackGrid.Children.Add(_progressHost);

        _surface = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Background = _brushes.Card,
            BorderBrush = _brushes.Border,
            Child = _trackGrid
        };
        Content = _surface;

        _gesture = new ScrubGesture(
            host: this,
            trackProvider: () => _trackGrid,
            clickBehavior: ScrubClickBehavior.EnterTypeEdit,
            getMin: () => _minimum,
            getMax: () => _maximum,
            getStep: () => _step,
            getReset: () => _reset,
            getValue: () => _value,
            setQuietValue: v => Value = v,
            onValueEdited: HandleGestureEdited,
            onScrubbingChanged: HandleScrubbingChanged,
            onTypeEditRequested: BeginInlineEdit,
            isExcludedSource: IsInsideInlineEditor,
            postSnapTransform: postSnapTransform,
            isEditingInline: () => _editingInline);
        _gesture.Attach();

        Value = _reset;

        _trackGrid.SizeChanged += (_, _) => UpdateProgressGeometry();
        PointerEntered += (_, _) => { _hovered = true; UpdateChromeState(); };
        PointerExited += (_, _) => { _hovered = false; UpdateChromeState(); };
        Unloaded += (_, _) =>
        {
            Cancel();
            CloseInlineEdit(commit: false);
        };
    }

    public void Cancel() => _gesture.Cancel();

    private void HandleGestureEdited(double value, bool isCommit)
    {
        if (isCommit)
            AutomationProperties.SetItemStatus(this, _valueText.Text);
        Edited?.Invoke(value, isCommit);
    }

    private void HandleScrubbingChanged(bool started)
    {
        UpdateChromeState();
        if (!started)
            AutomationProperties.SetItemStatus(this, _valueText.Text);
        Scrubbing?.Invoke(this, started);
    }

    private void SyncReadout(bool updateAutomationStatus)
    {
        if (_value == _lastFormattedValue) return;
        _lastFormattedValue = _value;
        string formatted = _format(_value);
        _valueText.Text = formatted;
        if (updateAutomationStatus)
            AutomationProperties.SetItemStatus(this, formatted);
    }

    private bool IsModified()
    {
        double tolerance = Math.Min(1e-4, _step * 0.25);
        return double.IsFinite(_value) && Math.Abs(_value - _reset) > tolerance;
    }

    private void UpdateChromeState()
    {
        bool dragging = _gesture.IsDragging;
        _surface.BorderBrush = dragging || _hovered || _editingInline ? _brushes.BorderHover : _brushes.Border;
        _surface.Background = dragging ? _brushes.CardPressed : (_hovered ? _brushes.CardHover : _brushes.Card);
        _progressFill.Background = dragging ? _brushes.AccentFillPressed : _brushes.AccentFill;
        _valueText.Foreground = IsModified() ? _brushes.Accent : _brushes.TextPrimary;
    }

    private void UpdateProgressGeometry()
    {
        double width = Math.Max(0.0, _trackGrid.ActualWidth - ProgressInset * 2.0);
        if (width <= 0.0 || !double.IsFinite(_value)) return;

        var (startFrac, endFrac, showTick, tickFrac) = ScrubMath.ComputeFillSpan(_minimum, _maximum, _reset, _value);
        _progressOffset.X = startFrac * width;
        _progressFill.Width = Math.Max(0.0, (endFrac - startFrac) * width);
        _neutralTick.Visibility = showTick ? Visibility.Visible : Visibility.Collapsed;
        if (showTick)
            _tickOffset.X = tickFrac * width - 0.5;
    }

    private bool IsInsideInlineEditor(DependencyObject? source)
    {
        if (_inlineEditor is null) return false;
        var cur = source;
        while (cur is not null && !ReferenceEquals(cur, this))
        {
            if (ReferenceEquals(cur, _inlineEditor)) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void BeginInlineEdit()
    {
        if (_gesture.IsDragging || _editingInline) return;
        _editingInline = true;

        if (_inlineEditor is null)
        {
            _inlineEditor = new TextBox
            {
                Style = Application.Current.Resources.TryGetValue("GlassCompactTextBoxStyle", out var styleObj) ? styleObj as Style : null,
                FontSize = 13,
                TextAlignment = TextAlignment.Right,
                Height = 24,
                MinHeight = 24,
                Padding = new Thickness(6, 0, 6, 0),
                Margin = new Thickness(2, 1, 2, 1),
                CornerRadius = new CornerRadius(5),
                HorizontalAlignment = HorizontalAlignment.Stretch,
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
                if (_editingInline) CloseInlineEdit(commit: false);
            };
            _trackGrid.Children.Add(_inlineEditor);
        }

        _contentRow.Visibility = Visibility.Collapsed;
        _progressHost.Visibility = Visibility.Collapsed;
        _inlineEditor.Visibility = Visibility.Visible;
        _inlineEditor.Text = FormatEditable(_value);
        UpdateChromeState();
        _inlineEditor.Focus(FocusState.Programmatic);
        _inlineEditor.SelectAll();
    }

    private void CloseInlineEdit(bool commit)
    {
        if (!_editingInline) return;
        _editingInline = false;

        string? rawText = _inlineEditor?.Text;
        if (_inlineEditor is not null)
            _inlineEditor.Visibility = Visibility.Collapsed;
        _contentRow.Visibility = Visibility.Visible;
        _progressHost.Visibility = Visibility.Visible;
        UpdateChromeState();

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
            AutomationProperties.SetItemStatus(this, _valueText.Text);
            Edited?.Invoke(_value, true);
        }
    }

    private static string FormatEditable(double val)
    {
        if (!double.IsFinite(val)) return "0";
        double rounded = Math.Abs(val) < 1e-9 ? 0.0 : Math.Round(val, 4);
        return rounded.ToString("0.####", CultureInfo.InvariantCulture);
    }
}
