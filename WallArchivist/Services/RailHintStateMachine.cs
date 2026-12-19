namespace WallArchivist.Services;

internal enum RailHintPhase
{
    Idle,
    WaitingToShow,
    Visible,
    WaitingToHide
}

internal enum RailHintCommandKind
{
    None,
    Schedule,
    Show,
    Hide
}

internal readonly record struct RailHintTransition(
    RailHintCommandKind Command,
    string? TargetId = null,
    int DelayMs = 0,
    bool IsWarmSwap = false);

internal readonly record struct RailHintPlacement(
    bool Visible,
    double X,
    double Y,
    double MaxWidth);

/// <summary>
/// Clock-injected state machine for the shared sidebar hover explanation card.
/// Guarantees crisp 160ms cold open, 45ms warm swap, 95ms exit grace, 450ms warm window,
/// zero flicker on rapid sweeps, and stale-tick safety.
/// </summary>
internal sealed class RailHintStateMachine
{
    public const int ColdDelayMs = 160;
    public const int WarmDelayMs = 45;
    public const int ExitDelayMs = 95;
    public const int WarmWindowMs = 450;
    public const double RailGapDip = 8;
    public const double ViewportMarginDip = 8;
    public const double MinAvailableWidthDip = 168;

    private long _dueAtMs;
    private long _warmUntilMs;

    public RailHintPhase Phase { get; private set; } = RailHintPhase.Idle;
    public string? CandidateId { get; private set; }
    public string? ShownForId { get; private set; }

    public RailHintTransition OnPointerEnter(string targetId, long nowMs)
    {
        if (string.IsNullOrEmpty(targetId))
            return OnDismissImmediate();

        // Already showing this exact target.
        if (Phase == RailHintPhase.Visible && string.Equals(ShownForId, targetId, StringComparison.Ordinal))
        {
            CandidateId = targetId;
            return default;
        }

        // Returning to the currently displayed card during the exit grace window cancels hiding.
        if (Phase == RailHintPhase.WaitingToHide && string.Equals(ShownForId, targetId, StringComparison.Ordinal))
        {
            CandidateId = targetId;
            Phase = RailHintPhase.Visible;
            _dueAtMs = 0;
            return default;
        }

        bool isWarm = ShownForId is not null
            || Phase is RailHintPhase.Visible or RailHintPhase.WaitingToHide
            || nowMs <= _warmUntilMs;
        int delayMs = isWarm ? WarmDelayMs : ColdDelayMs;
        CandidateId = targetId;
        Phase = RailHintPhase.WaitingToShow;
        _dueAtMs = nowMs + delayMs;
        return new RailHintTransition(RailHintCommandKind.Schedule, targetId, delayMs, isWarm);
    }

    public RailHintTransition OnPointerExit(string targetId, long nowMs)
    {
        // Ignore stale exit events from a button we already moved past.
        if (!string.Equals(CandidateId, targetId, StringComparison.Ordinal))
            return default;

        CandidateId = null;

        if (Phase == RailHintPhase.WaitingToShow)
        {
            // Never showed: cancel cleanly.
            // If we were already showing a previous card, keep it visible until grace expires.
            if (ShownForId is not null)
            {
                Phase = RailHintPhase.WaitingToHide;
                _dueAtMs = nowMs + ExitDelayMs;
                return new RailHintTransition(RailHintCommandKind.Schedule, ShownForId, ExitDelayMs);
            }

            Phase = RailHintPhase.Idle;
            _dueAtMs = 0;
            return new RailHintTransition(RailHintCommandKind.Hide);
        }

        if (Phase == RailHintPhase.Visible)
        {
            Phase = RailHintPhase.WaitingToHide;
            _dueAtMs = nowMs + ExitDelayMs;
            return new RailHintTransition(RailHintCommandKind.Schedule, ShownForId, ExitDelayMs);
        }

        return default;
    }

    public RailHintTransition OnTick(long nowMs)
    {
        if (Phase is RailHintPhase.Idle or RailHintPhase.Visible)
            return default;

        // Guard against early timer wakeups so a stale tick never fires prematurely.
        long remaining = _dueAtMs - nowMs;
        if (remaining > 0)
            return new RailHintTransition(RailHintCommandKind.Schedule, CandidateId ?? ShownForId, (int)remaining);

        if (Phase == RailHintPhase.WaitingToShow)
        {
            if (CandidateId is null)
            {
                Phase = RailHintPhase.Idle;
                ShownForId = null;
                _dueAtMs = 0;
                return new RailHintTransition(RailHintCommandKind.Hide);
            }

            bool isWarmSwap = ShownForId is not null;
            ShownForId = CandidateId;
            Phase = RailHintPhase.Visible;
            _dueAtMs = 0;
            return new RailHintTransition(RailHintCommandKind.Show, ShownForId, IsWarmSwap: isWarmSwap);
        }

        // WaitingToHide elapsed: hide and open the warm re-entry window.
        Phase = RailHintPhase.Idle;
        ShownForId = null;
        CandidateId = null;
        _dueAtMs = 0;
        _warmUntilMs = nowMs + WarmWindowMs;
        return new RailHintTransition(RailHintCommandKind.Hide);
    }

    public RailHintTransition OnDismissImmediate()
    {
        bool hadState = Phase != RailHintPhase.Idle || ShownForId is not null || CandidateId is not null;
        Phase = RailHintPhase.Idle;
        CandidateId = null;
        ShownForId = null;
        _dueAtMs = 0;
        _warmUntilMs = 0;
        return hadState ? new RailHintTransition(RailHintCommandKind.Hide) : default;
    }

    /// <summary>
    /// Computes the DIP position of the shared hover card beside the sidebar rail.
    /// Clamps cleanly within the viewport and hides when horizontal room drops below 168 DIP.
    /// </summary>
    public static RailHintPlacement ComputePlacement(
        double paneRight,
        double targetTop,
        double targetHeight,
        double cardWidth,
        double cardHeight,
        double hostWidth,
        double hostHeight,
        double preferredMaxWidth)
    {
        double x = paneRight + RailGapDip;
        double availableWidth = hostWidth - x - ViewportMarginDip;
        if (availableWidth < MinAvailableWidthDip || hostHeight <= ViewportMarginDip * 2)
            return new RailHintPlacement(false, 0, 0, 0);

        double maxWidth = Math.Min(preferredMaxWidth, availableWidth);
        double clampedCardWidth = Math.Min(cardWidth, maxWidth);
        double maxX = Math.Max(ViewportMarginDip, hostWidth - clampedCardWidth - ViewportMarginDip);
        if (x > maxX) x = maxX;

        double centeredY = targetTop + (targetHeight - cardHeight) * 0.5;
        double maxY = Math.Max(ViewportMarginDip, hostHeight - cardHeight - ViewportMarginDip);
        double y = Math.Clamp(centeredY, ViewportMarginDip, maxY);

        return new RailHintPlacement(true, x, y, maxWidth);
    }
}
