namespace WallArchivist.Services;

internal readonly record struct HeaderCollapseResult(bool IsCollapsed, bool Changed, bool DeferredByLockout);

/// <summary>
/// Pure scroll-driven header collapse state machine with hysteresis, short-content
/// anti-oscillation guard, post-transition layout lockout, and manual-expand pin.
/// </summary>
internal sealed class HeaderCollapseController
{
    public const double DefaultCollapseThreshold = 72.0;
    public const double DefaultExpandThreshold = 16.0;
    public const double DefaultMinPostCollapseScrollableMargin = 64.0;
    public const long DefaultTransitionLockoutMs = 220;
    public const double DefaultManualExpandRelapseDelta = 80.0;

    private readonly double _collapseThreshold;
    private readonly double _expandThreshold;
    private readonly double _minPostCollapseScrollableMargin;
    private readonly long _transitionLockoutMs;
    private readonly double _manualExpandRelapseDelta;

    private bool _isCollapsed;
    private bool _isManuallyExpanded;
    private double _manualExpandAnchorOffset;
    private long _lockoutUntilMs;

    public HeaderCollapseController(
        double collapseThreshold = DefaultCollapseThreshold,
        double expandThreshold = DefaultExpandThreshold,
        double minPostCollapseScrollableMargin = DefaultMinPostCollapseScrollableMargin,
        long transitionLockoutMs = DefaultTransitionLockoutMs,
        double manualExpandRelapseDelta = DefaultManualExpandRelapseDelta)
    {
        if (!double.IsFinite(expandThreshold) || expandThreshold < 0
            || !double.IsFinite(collapseThreshold) || collapseThreshold <= expandThreshold)
            throw new ArgumentOutOfRangeException(nameof(collapseThreshold), "Collapse threshold must exceed non-negative expand threshold.");
        if (!double.IsFinite(minPostCollapseScrollableMargin) || minPostCollapseScrollableMargin < 0)
            throw new ArgumentOutOfRangeException(nameof(minPostCollapseScrollableMargin));
        if (transitionLockoutMs < 0)
            throw new ArgumentOutOfRangeException(nameof(transitionLockoutMs));
        if (!double.IsFinite(manualExpandRelapseDelta) || manualExpandRelapseDelta <= 0)
            throw new ArgumentOutOfRangeException(nameof(manualExpandRelapseDelta));

        _collapseThreshold = collapseThreshold;
        _expandThreshold = expandThreshold;
        _minPostCollapseScrollableMargin = minPostCollapseScrollableMargin;
        _transitionLockoutMs = transitionLockoutMs;
        _manualExpandRelapseDelta = manualExpandRelapseDelta;
    }

    public bool IsCollapsed => _isCollapsed;
    public bool IsManuallyExpanded => _isManuallyExpanded;
    public double CollapseThreshold => _collapseThreshold;
    public double ExpandThreshold => _expandThreshold;

    public long LockoutRemainingMs(long nowMs) =>
        nowMs < _lockoutUntilMs ? _lockoutUntilMs - nowMs : 0;

    /// <summary>
    /// Minimum expanded-state ScrollableHeight required before collapsing so that
    /// shrinking the top chrome by <paramref name="collapsibleHeightDelta"/> never clamps
    /// the ScrollViewer back into or near the expand threshold.
    /// </summary>
    public double RequiredScrollableHeightToCollapse(double collapsibleHeightDelta)
    {
        double delta = SanitizeNonNegative(collapsibleHeightDelta);
        double minPostCollapseOverflow = Math.Max(_collapseThreshold, _expandThreshold + _minPostCollapseScrollableMargin);
        return delta + minPostCollapseOverflow;
    }

    public HeaderCollapseResult Evaluate(
        double verticalOffset,
        double scrollableHeight,
        double collapsibleHeightDelta,
        long nowMs,
        bool blockCollapse = false)
    {
        double offset = SanitizeNonNegative(verticalOffset);
        double scrollable = SanitizeNonNegative(scrollableHeight);
        double delta = SanitizeNonNegative(collapsibleHeightDelta);

        if (nowMs < _lockoutUntilMs)
        {
            bool deferred = WouldTransitionWithoutLockout(offset, scrollable, delta, blockCollapse);
            return new HeaderCollapseResult(_isCollapsed, Changed: false, DeferredByLockout: deferred);
        }

        if (_isCollapsed)
        {
            if (offset <= _expandThreshold || scrollable <= 0)
            {
                _isCollapsed = false;
                _isManuallyExpanded = false;
                _manualExpandAnchorOffset = 0;
                _lockoutUntilMs = nowMs + _transitionLockoutMs;
                return new HeaderCollapseResult(IsCollapsed: false, Changed: true, DeferredByLockout: false);
            }

            return new HeaderCollapseResult(IsCollapsed: true, Changed: false, DeferredByLockout: false);
        }

        if (_isManuallyExpanded)
        {
            if (offset <= _expandThreshold)
            {
                _isManuallyExpanded = false;
                _manualExpandAnchorOffset = 0;
                return new HeaderCollapseResult(IsCollapsed: false, Changed: false, DeferredByLockout: false);
            }

            if (offset < _manualExpandAnchorOffset)
            {
                _manualExpandAnchorOffset = offset;
                return new HeaderCollapseResult(IsCollapsed: false, Changed: false, DeferredByLockout: false);
            }

            if (offset < _manualExpandAnchorOffset + _manualExpandRelapseDelta)
                return new HeaderCollapseResult(IsCollapsed: false, Changed: false, DeferredByLockout: false);

            _isManuallyExpanded = false;
            _manualExpandAnchorOffset = 0;
        }

        if (blockCollapse || delta <= 0)
            return new HeaderCollapseResult(IsCollapsed: false, Changed: false, DeferredByLockout: false);

        if (offset >= _collapseThreshold && scrollable >= RequiredScrollableHeightToCollapse(delta))
        {
            _isCollapsed = true;
            _lockoutUntilMs = nowMs + _transitionLockoutMs;
            return new HeaderCollapseResult(IsCollapsed: true, Changed: true, DeferredByLockout: false);
        }

        return new HeaderCollapseResult(IsCollapsed: false, Changed: false, DeferredByLockout: false);
    }

    public bool ExpandManually(double currentVerticalOffset, long nowMs)
    {
        double offset = SanitizeNonNegative(currentVerticalOffset);
        bool wasCollapsed = _isCollapsed;
        _isCollapsed = false;
        _isManuallyExpanded = offset > _expandThreshold;
        _manualExpandAnchorOffset = _isManuallyExpanded ? offset : 0;
        _lockoutUntilMs = nowMs + _transitionLockoutMs;
        return wasCollapsed;
    }

    public bool Reset()
    {
        bool wasCollapsed = _isCollapsed;
        _isCollapsed = false;
        _isManuallyExpanded = false;
        _manualExpandAnchorOffset = 0;
        _lockoutUntilMs = 0;
        return wasCollapsed;
    }

    private bool WouldTransitionWithoutLockout(double offset, double scrollable, double delta, bool blockCollapse)
    {
        if (_isCollapsed)
            return offset <= _expandThreshold || scrollable <= 0;

        if (blockCollapse || delta <= 0)
            return false;

        if (_isManuallyExpanded && offset < _manualExpandAnchorOffset + _manualExpandRelapseDelta)
            return false;

        return offset >= _collapseThreshold && scrollable >= RequiredScrollableHeightToCollapse(delta);
    }

    private static double SanitizeNonNegative(double value) =>
        double.IsFinite(value) && value > 0 ? value : 0;
}
