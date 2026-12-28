using System;
using System.Diagnostics;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using WallArchivist.Services;
using Windows.System;
using Windows.UI.Core;

namespace WallArchivist.Controls;

/// <summary>
/// Unified drag-dodge / live-peek contract for continuous Studio V2 controls (§1.5).
/// </summary>
internal interface IScrubSource
{
    event Action<FrameworkElement, bool>? Scrubbing;
    void Cancel();
}

internal enum ScrubClickBehavior
{
    JumpToPosition,
    EnterTypeEdit
}

/// <summary>
/// Shared pointer &amp; keyboard gesture handler for StudioScrubberBar and NumericScrubPill (§2.1).
/// Zero heap allocations per pointer move.
/// </summary>
internal sealed class ScrubGesture
{
    private const long ClickMaxDurationMs = 250;

    // InputSystemCursor is not a DependencyObject; safe to cache once per shape.
    private static InputSystemCursor? s_sizeWestEastCursor;
    private static InputSystemCursor? s_crossCursor;

    public static InputSystemCursor SizeWestEastCursor =>
        s_sizeWestEastCursor ??= InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);

    public static InputSystemCursor CrossCursor =>
        s_crossCursor ??= InputSystemCursor.Create(InputSystemCursorShape.Cross);

    private readonly FrameworkElement _host;
    private readonly Func<FrameworkElement> _trackProvider;
    private readonly ScrubClickBehavior _clickBehavior;
    private readonly Func<double> _getMin;
    private readonly Func<double> _getMax;
    private readonly Func<double> _getStep;
    private readonly Func<double> _getReset;
    private readonly Func<double> _getValue;
    private readonly Action<double> _setQuietValue;
    private readonly Action<double, bool> _onValueEdited;
    private readonly Action<bool> _onScrubbingChanged;
    private readonly Action? _onTypeEditRequested;
    private readonly Func<DependencyObject?, bool>? _isExcludedSource;
    private readonly Func<double, bool, double>? _postSnapTransform;
    private readonly Func<bool>? _isEditingInline;

    private DispatcherTimer? _deferredTypeEditTimer;
    private uint? _pointerId;
    private bool _isDragging;
    private double _pressX;
    private double _lastX;
    private double _preDragValue;
    private double _rawValue;
    private long _pressTimestamp;

    public bool IsDragging => _isDragging;
    public bool IsCaptured => _pointerId.HasValue;

    public ScrubGesture(
        FrameworkElement host,
        Func<FrameworkElement> trackProvider,
        ScrubClickBehavior clickBehavior,
        Func<double> getMin,
        Func<double> getMax,
        Func<double> getStep,
        Func<double> getReset,
        Func<double> getValue,
        Action<double> setQuietValue,
        Action<double, bool> onValueEdited,
        Action<bool> onScrubbingChanged,
        Action? onTypeEditRequested = null,
        Func<DependencyObject?, bool>? isExcludedSource = null,
        Func<double, bool, double>? postSnapTransform = null,
        Func<bool>? isEditingInline = null)
    {
        _host = host;
        _trackProvider = trackProvider;
        _clickBehavior = clickBehavior;
        _getMin = getMin;
        _getMax = getMax;
        _getStep = getStep;
        _getReset = getReset;
        _getValue = getValue;
        _setQuietValue = setQuietValue;
        _onValueEdited = onValueEdited;
        _onScrubbingChanged = onScrubbingChanged;
        _onTypeEditRequested = onTypeEditRequested;
        _isExcludedSource = isExcludedSource;
        _postSnapTransform = postSnapTransform;
        _isEditingInline = isEditingInline;
    }

    public void Attach()
    {
        _host.PointerPressed += OnPointerPressed;
        _host.PointerMoved += OnPointerMoved;
        _host.PointerReleased += OnPointerReleased;
        _host.PointerCanceled += OnPointerCanceled;
        _host.PointerCaptureLost += OnPointerCaptureLost;
        _host.PointerWheelChanged += OnPointerWheelChanged;
        _host.DoubleTapped += OnDoubleTapped;
        _host.KeyDown += OnKeyDown;
    }

    public void Cancel()
    {
        CancelPendingTypeEdit();
        if (!_pointerId.HasValue) return;
        bool wasDragging = _isDragging;
        double restore = _preDragValue;
        _pointerId = null;
        _isDragging = false;
        _host.ReleasePointerCaptures();
        if (wasDragging)
        {
            _setQuietValue(restore);
            _onScrubbingChanged(false);
        }
    }

    private void CancelPendingTypeEdit()
    {
        _deferredTypeEditTimer?.Stop();
    }

    private void ScheduleDeferredTypeEdit()
    {
        if (_onTypeEditRequested is null) return;
        if (_deferredTypeEditTimer is null)
        {
            _deferredTypeEditTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(240) };
            _deferredTypeEditTimer.Tick += OnDeferredTypeEditTick;
        }
        _deferredTypeEditTimer.Stop();
        _deferredTypeEditTimer.Start();
    }

    private void OnDeferredTypeEditTick(object? sender, object e)
    {
        _deferredTypeEditTimer?.Stop();
        if (_pointerId.HasValue || _isDragging || _isEditingInline?.Invoke() == true) return;
        _onTypeEditRequested?.Invoke();
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        CancelPendingTypeEdit();
        if (_isEditingInline?.Invoke() == true) return;
        if (_isExcludedSource?.Invoke(e.OriginalSource as DependencyObject) == true) return;

        var track = _trackProvider();
        var point = e.GetCurrentPoint(track);
        if (_pointerId.HasValue || !point.Properties.IsLeftButtonPressed || !_host.CapturePointer(e.Pointer))
            return;

        _pointerId = e.Pointer.PointerId;
        _isDragging = false;
        _pressX = point.Position.X;
        _lastX = _pressX;
        _preDragValue = _getValue();
        _rawValue = _preDragValue;
        _pressTimestamp = Stopwatch.GetTimestamp();
        _host.Focus(FocusState.Pointer);
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId != _pointerId) return;

        var track = _trackProvider();
        double x = e.GetCurrentPoint(track).Position.X;

        if (!_isDragging)
        {
            if (Math.Abs(x - _pressX) < ScrubMath.DragThresholdDip)
            {
                e.Handled = true;
                return;
            }
            _isDragging = true;
            _lastX = _pressX;
            _onScrubbingChanged(true);
        }

        double width = Math.Max(1.0, track.ActualWidth);
        double min = _getMin();
        double max = _getMax();
        double step = _getStep();
        bool fine = IsKeyDown(VirtualKey.Shift);
        bool alt = IsKeyDown(VirtualKey.Menu);

        _rawValue = ScrubMath.ApplyRelativeDrag(_rawValue, x - _lastX, width, min, max, fine);
        _lastX = x;

        double snapped = Snap(_rawValue, min, max, step, alt);
        EmitIfChanged(snapped, isCommit: false);
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId != _pointerId) return;

        bool wasDragging = _isDragging;
        double releaseX = e.GetCurrentPoint(_trackProvider()).Position.X;
        _pointerId = null;
        _isDragging = false;
        _host.ReleasePointerCapture(e.Pointer);

        if (wasDragging)
        {
            _onScrubbingChanged(false);
            double finalVal = _getValue();
            if (finalVal != _preDragValue)
                _onValueEdited(finalVal, true);
            e.Handled = true;
            return;
        }

        double elapsedMs = Stopwatch.GetElapsedTime(_pressTimestamp).TotalMilliseconds;
        if (elapsedMs < ClickMaxDurationMs)
        {
            if (_clickBehavior == ScrubClickBehavior.EnterTypeEdit)
            {
                // Defer type-edit past double-click window so a second click cleanly triggers DoubleTapped reset.
                ScheduleDeferredTypeEdit();
            }
            else
            {
                var track = _trackProvider();
                double width = Math.Max(1.0, track.ActualWidth);
                double min = _getMin();
                double max = _getMax();
                double step = _getStep();
                double frac = Math.Clamp(releaseX / width, 0.0, 1.0);
                double target = min + frac * (max - min);
                double snapped = Snap(target, min, max, step, IsKeyDown(VirtualKey.Menu));
                EmitIfChanged(snapped, isCommit: true);
            }
        }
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

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_isEditingInline?.Invoke() == true) return;
        // Wheel NEVER edits values unless Ctrl is held (never hijacks page scroll).
        if ((e.KeyModifiers & VirtualKeyModifiers.Control) == 0) return;

        int delta = e.GetCurrentPoint(_host).Properties.MouseWheelDelta;
        if (delta == 0) return;
        double step = _getStep();
        double min = _getMin();
        double max = _getMax();
        double next = Snap(_getValue() + (delta > 0 ? step : -step), min, max, step, IsKeyDown(VirtualKey.Menu));
        EmitIfChanged(next, isCommit: true);
        e.Handled = true;
    }

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        CancelPendingTypeEdit();
        if (_isEditingInline?.Invoke() == true) return;
        if (_isExcludedSource?.Invoke(e.OriginalSource as DependencyObject) == true) return;
        Cancel();
        double reset = _getReset();
        _setQuietValue(reset);
        _onValueEdited(reset, true);
        e.Handled = true;
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_isEditingInline?.Invoke() == true) return;

        if (e.Key == VirtualKey.Escape && _pointerId.HasValue)
        {
            Cancel();
            e.Handled = true;
            return;
        }

        double min = _getMin();
        double max = _getMax();
        double step = _getStep();
        bool alt = IsKeyDown(VirtualKey.Menu);

        switch (e.Key)
        {
            case VirtualKey.Left:
                EmitIfChanged(Snap(_getValue() - step, min, max, step, alt), isCommit: true);
                break;
            case VirtualKey.Right:
                EmitIfChanged(Snap(_getValue() + step, min, max, step, alt), isCommit: true);
                break;
            case VirtualKey.PageUp:
                EmitIfChanged(Snap(_getValue() + step * 10.0, min, max, step, alt), isCommit: true);
                break;
            case VirtualKey.PageDown:
                EmitIfChanged(Snap(_getValue() - step * 10.0, min, max, step, alt), isCommit: true);
                break;
            case VirtualKey.Home:
                EmitIfChanged(min, isCommit: true);
                break;
            case VirtualKey.End:
                EmitIfChanged(max, isCommit: true);
                break;
            case VirtualKey.Delete:
            case VirtualKey.Back:
            {
                double reset = _getReset();
                _setQuietValue(reset);
                _onValueEdited(reset, true);
                break;
            }
            case VirtualKey.F2:
            case VirtualKey.Enter:
                if (_onTypeEditRequested is null) return;
                _onTypeEditRequested.Invoke();
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private double Snap(double raw, double min, double max, double step, bool alt)
    {
        double snapped = ScrubMath.SnapToStep(raw, min, max, step);
        if (_postSnapTransform is not null)
            snapped = Math.Clamp(_postSnapTransform(snapped, alt), min, max);
        return snapped;
    }

    private void EmitIfChanged(double next, bool isCommit)
    {
        if (!double.IsFinite(next)) return;
        double prev = _getValue();
        _setQuietValue(next);
        if (_getValue() != prev || isCommit)
            _onValueEdited(_getValue(), isCommit);
    }

    private static bool IsKeyDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
}
