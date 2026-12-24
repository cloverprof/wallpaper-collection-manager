using System;

namespace WallArchivist.Services;

internal enum CoverLayerSlot
{
    Primary = 0,
    Secondary = 1
}

internal enum CoverTransitionKind
{
    None = 0,
    SnapReset = 1,
    InstantSwap = 2,
    StagePending = 3,
    StartCrossfade = 4,
    CompleteCrossfade = 5
}

internal readonly record struct CoverTransitionDecision(
    CoverTransitionKind Kind,
    int Generation,
    CoverLayerSlot TargetLayer,
    CoverLayerSlot? ClearLayer,
    string? ItemIdentity,
    string? CoverKey,
    bool PreserveCurrent);

/// <summary>
/// Pure state machine governing double-buffered folder cover crossfades.
/// Keeps only one live bitmap at rest, prevents crossfades across recycled
/// containers, ignores stale/out-of-order decodes, and preserves the current
/// frame on decode failure.
/// </summary>
internal sealed class CoverCrossfadeStateMachine
{
    public const int DefaultCrossfadeDurationMs = 300;
    public const int MinCrossfadeDurationMs = 200;
    public const int MaxCrossfadeDurationMs = 2000;
    public const int CrossfadeDurationMs = DefaultCrossfadeDurationMs;
    public const float EaseOutX1 = 0.22f;
    public const float EaseOutY1 = 0.0f;
    public const float EaseOutX2 = 0.18f;
    public const float EaseOutY2 = 1.0f;

    public string? BoundItemIdentity { get; private set; }
    public CoverLayerSlot ActiveLayer { get; private set; } = CoverLayerSlot.Primary;
    public CoverLayerSlot StandbyLayer => ActiveLayer == CoverLayerSlot.Primary
        ? CoverLayerSlot.Secondary
        : CoverLayerSlot.Primary;
    public string? ActiveCoverKey { get; private set; }
    public bool HasDisplayedCover { get; private set; }
    public int Generation { get; private set; }
    public int PendingGeneration { get; private set; }
    public string? PendingCoverKey { get; private set; }
    public bool IsAnimating { get; private set; }

    public bool IsSameDisplayed(string? itemIdentity, string? coverKey) =>
        HasDisplayedCover
        && !string.IsNullOrWhiteSpace(coverKey)
        && string.Equals(BoundItemIdentity, itemIdentity, StringComparison.Ordinal)
        && string.Equals(ActiveCoverKey, coverKey, StringComparison.OrdinalIgnoreCase);

    public CoverTransitionDecision BindItem(string? itemIdentity, string? initialCoverKey, bool hasSource)
    {
        bool sameItem = string.Equals(BoundItemIdentity, itemIdentity, StringComparison.Ordinal);
        string? normalizedKey = hasSource && !string.IsNullOrWhiteSpace(initialCoverKey) ? initialCoverKey : null;

        if (sameItem)
        {
            if (!hasSource || normalizedKey is null)
            {
                if (!HasDisplayedCover && PendingGeneration == 0 && !IsAnimating)
                    return new(CoverTransitionKind.None, Generation, ActiveLayer, null, BoundItemIdentity, null, PreserveCurrent: false);

                Generation++;
                ClearPending();
                ActiveLayer = CoverLayerSlot.Primary;
                ActiveCoverKey = null;
                HasDisplayedCover = false;
                return new(CoverTransitionKind.SnapReset, Generation, CoverLayerSlot.Primary, CoverLayerSlot.Secondary,
                    BoundItemIdentity, null, PreserveCurrent: false);
            }

            if (HasDisplayedCover && string.Equals(ActiveCoverKey, normalizedKey, StringComparison.OrdinalIgnoreCase))
            {
                // Same item, same cover already visible — leave live frame untouched,
                // but cancel any in-flight/pending crossfade so an ItemsSource refresh mid-crossfade
                // never leaves IsAnimating stuck true or a stale standby layer on screen.
                if (PendingGeneration != 0 || IsAnimating)
                {
                    var clearLayer = StandbyLayer;
                    Generation++;
                    ClearPending();
                    return new(CoverTransitionKind.None, Generation, ActiveLayer, clearLayer,
                        BoundItemIdentity, ActiveCoverKey, PreserveCurrent: true);
                }
                return new(CoverTransitionKind.None, Generation, ActiveLayer, null, BoundItemIdentity, ActiveCoverKey, PreserveCurrent: true);
            }
        }

        // Different item (container recycle), initial mount, or explicit cover reset:
        // cancel any pending/in-flight crossfade and snap cleanly onto Primary.
        Generation++;
        ClearPending();
        BoundItemIdentity = itemIdentity;
        ActiveLayer = CoverLayerSlot.Primary;
        ActiveCoverKey = normalizedKey;
        HasDisplayedCover = hasSource && normalizedKey is not null;

        return new(CoverTransitionKind.SnapReset, Generation, CoverLayerSlot.Primary, CoverLayerSlot.Secondary,
            BoundItemIdentity, ActiveCoverKey, PreserveCurrent: false);
    }

    public CoverTransitionDecision RequestRotation(string? itemIdentity, string? nextCoverKey,
        bool animationsEnabled, bool alreadyDecoded)
    {
        if (string.IsNullOrWhiteSpace(itemIdentity) || string.IsNullOrWhiteSpace(nextCoverKey))
            return NoneDecision();

        // Never crossfade from one recycled folder/item into another.
        if (!string.Equals(BoundItemIdentity, itemIdentity, StringComparison.Ordinal))
            return NoneDecision();

        if (HasDisplayedCover && string.Equals(ActiveCoverKey, nextCoverKey, StringComparison.OrdinalIgnoreCase))
            return NoneDecision();

        // When animations are disabled (or there is no visible cover yet to fade over),
        // swap directly onto the active layer with zero blank frame.
        if (!animationsEnabled || !HasDisplayedCover)
        {
            Generation++;
            ClearPending();
            ActiveCoverKey = nextCoverKey;
            HasDisplayedCover = true;
            return new(CoverTransitionKind.InstantSwap, Generation, ActiveLayer, StandbyLayer,
                BoundItemIdentity, ActiveCoverKey, PreserveCurrent: false);
        }

        // Stage incoming cover on the standby layer while active stays at Opacity = 1.
        Generation++;
        PendingGeneration = Generation;
        PendingCoverKey = nextCoverKey;

        if (alreadyDecoded)
        {
            IsAnimating = true;
            return new(CoverTransitionKind.StartCrossfade, PendingGeneration, StandbyLayer, null,
                BoundItemIdentity, PendingCoverKey, PreserveCurrent: true);
        }

        IsAnimating = false;
        return new(CoverTransitionKind.StagePending, PendingGeneration, StandbyLayer, null,
            BoundItemIdentity, PendingCoverKey, PreserveCurrent: true);
    }

    public CoverTransitionDecision NotifyStandbyOpened(int generation)
    {
        if (generation == 0 || generation != PendingGeneration || IsAnimating || PendingCoverKey is null)
            return NoneDecision();

        IsAnimating = true;
        return new(CoverTransitionKind.StartCrossfade, generation, StandbyLayer, null,
            BoundItemIdentity, PendingCoverKey, PreserveCurrent: true);
    }

    public CoverTransitionDecision NotifyStandbyFailed(int generation)
    {
        if (generation == 0 || generation != PendingGeneration)
            return NoneDecision();

        var clearLayer = StandbyLayer;
        Generation++;
        ClearPending();
        // Preserve the currently displayed cover instead of flashing black/placeholder.
        return new(CoverTransitionKind.None, Generation, ActiveLayer, clearLayer,
            BoundItemIdentity, ActiveCoverKey, PreserveCurrent: HasDisplayedCover);
    }

    public CoverTransitionDecision NotifyCrossfadeCompleted(int generation)
    {
        if (generation == 0 || generation != PendingGeneration || !IsAnimating || PendingCoverKey is null)
            return NoneDecision();

        var oldActive = ActiveLayer;
        ActiveLayer = StandbyLayer;
        ActiveCoverKey = PendingCoverKey;
        HasDisplayedCover = true;
        ClearPending();
        Generation++;

        return new(CoverTransitionKind.CompleteCrossfade, Generation, ActiveLayer, oldActive,
            BoundItemIdentity, ActiveCoverKey, PreserveCurrent: true);
    }

    public CoverLayerSlot? CancelPending()
    {
        CoverLayerSlot? clearLayer = PendingGeneration != 0 || IsAnimating ? StandbyLayer : null;
        Generation++;
        ClearPending();
        return clearLayer;
    }

    private void ClearPending()
    {
        PendingGeneration = 0;
        PendingCoverKey = null;
        IsAnimating = false;
    }

    private CoverTransitionDecision NoneDecision() =>
        new(CoverTransitionKind.None, Generation, ActiveLayer, null, BoundItemIdentity, ActiveCoverKey, PreserveCurrent: HasDisplayedCover);
}

internal readonly record struct CoverRotationTickPlan(int IntervalMs, int BatchCount, int CardsPerTick);
internal readonly record struct CoverWaveCardDelay(int GridIndex, int Row, int Column, int WaveOrder, int DelayMs);

/// <summary>
/// Spreads folder cover rotations across the configured interval using either
/// coprime-strided random slots or grid-aware wave/sequential/checkerboard schedules
/// so visible folders do not hit disk/WIC simultaneously on the same timer tick.
/// </summary>
internal static class CoverRotationScheduler
{
    public const int DefaultMinIntervalMs = 450;
    public const int MaxWaveSweepMs = 6000;
    public const double WaveSweepFraction = 0.40;
    public static readonly int[] TransitionDurationPresetsMs = [300, 500, 800, 1000, 1500];

    public static int ComputeWaveSweepMs(int intervalSeconds)
    {
        int totalMs = Math.Clamp(intervalSeconds, 5, 120) * 1000;
        return (int)Math.Round(Math.Min(totalMs * WaveSweepFraction, MaxWaveSweepMs));
    }

    public static CoverWaveCardDelay[] ComputeCycleDelays(
        IReadOnlyList<int> visibleGridIndices,
        int columns,
        CoverRotationPattern pattern,
        int intervalSeconds)
    {
        if (visibleGridIndices is null || visibleGridIndices.Count == 0)
            return [];

        int safeCols = Math.Max(1, columns);
        int totalMs = Math.Clamp(intervalSeconds, 5, 120) * 1000;
        int count = visibleGridIndices.Count;

        var ordered = new int[count];
        for (int i = 0; i < count; i++)
            ordered[i] = Math.Max(0, visibleGridIndices[i]);
        Array.Sort(ordered);

        var result = new CoverWaveCardDelay[count];
        switch (pattern)
        {
            case CoverRotationPattern.RowWave:
            case CoverRotationPattern.ColumnWave:
            case CoverRotationPattern.DiagonalWave:
            {
                int minWave = int.MaxValue;
                int maxWave = int.MinValue;
                var waves = new int[count];
                for (int i = 0; i < count; i++)
                {
                    int row = ordered[i] / safeCols;
                    int col = ordered[i] % safeCols;
                    int wave = pattern switch
                    {
                        CoverRotationPattern.RowWave => row,
                        CoverRotationPattern.ColumnWave => col,
                        _ => row + col
                    };
                    waves[i] = wave;
                    if (wave < minWave) minWave = wave;
                    if (wave > maxWave) maxWave = wave;
                }

                int span = maxWave - minWave;
                int sweepMs = ComputeWaveSweepMs(intervalSeconds);
                double stepMs = span <= 0 ? 0.0 : sweepMs / (double)span;
                for (int i = 0; i < count; i++)
                {
                    int row = ordered[i] / safeCols;
                    int col = ordered[i] % safeCols;
                    int waveOrder = waves[i] - minWave;
                    int delayMs = span <= 0 ? 0 : (int)Math.Round(waveOrder * stepMs);
                    result[i] = new CoverWaveCardDelay(ordered[i], row, col, waveOrder, delayMs);
                }
                return result;
            }

            case CoverRotationPattern.Sequential:
            {
                double stepMs = totalMs / (double)count;
                for (int i = 0; i < count; i++)
                {
                    int row = ordered[i] / safeCols;
                    int col = ordered[i] % safeCols;
                    result[i] = new CoverWaveCardDelay(ordered[i], row, col, i, (int)Math.Round(i * stepMs));
                }
                return result;
            }

            case CoverRotationPattern.Checkerboard:
            {
                int halfMs = totalMs / 2;
                for (int i = 0; i < count; i++)
                {
                    int row = ordered[i] / safeCols;
                    int col = ordered[i] % safeCols;
                    int group = (row + col) & 1;
                    result[i] = new CoverWaveCardDelay(ordered[i], row, col, group, group == 0 ? 0 : halfMs);
                }
                return result;
            }

            default:
            {
                var plan = ComputeTickPlan(intervalSeconds, count);
                for (int i = 0; i < count; i++)
                {
                    int row = ordered[i] / safeCols;
                    int col = ordered[i] % safeCols;
                    int slot = PermuteSlot(i % plan.BatchCount, plan.BatchCount);
                    int delayMs = Math.Min(totalMs - 1, slot * plan.IntervalMs);
                    result[i] = new CoverWaveCardDelay(ordered[i], row, col, slot, delayMs);
                }
                return result;
            }
        }
    }

    public static CoverRotationTickPlan ComputeTickPlan(int intervalSeconds, int visibleRotatingCount,
        int minIntervalMs = DefaultMinIntervalMs)
    {
        int clampedSeconds = Math.Clamp(intervalSeconds, 5, 120);
        int totalMs = clampedSeconds * 1000;
        int floorMs = Math.Max(100, minIntervalMs);

        if (visibleRotatingCount <= 0)
            return new(Math.Max(floorMs, totalMs / 4), BatchCount: 4, CardsPerTick: 1);

        if (visibleRotatingCount == 1)
            return new(totalMs, BatchCount: 1, CardsPerTick: 1);

        int idealIntervalMs = totalMs / visibleRotatingCount;
        if (idealIntervalMs >= floorMs)
            return new(idealIntervalMs, BatchCount: visibleRotatingCount, CardsPerTick: 1);

        int maxSlots = Math.Max(4, totalMs / floorMs);
        int cardsPerTick = (visibleRotatingCount + maxSlots - 1) / maxSlots;
        return new(Math.Max(floorMs, totalMs / maxSlots), BatchCount: maxSlots, CardsPerTick: cardsPerTick);
    }

    /// <summary>
    /// Maps a sequential tick counter to a coprime-strided slot in [0, batchCount)
    /// so every slot is visited once per cycle without sweeping left-to-right.
    /// </summary>
    public static int PermuteSlot(int tickIndex, int batchCount)
    {
        if (batchCount <= 1) return 0;
        int normalizedTick = ((tickIndex % batchCount) + batchCount) % batchCount;
        if (batchCount <= 2) return normalizedTick;

        int stride = ChooseCoprimeStride(batchCount);
        return (int)(((long)normalizedTick * stride) % batchCount);
    }

    public static int ComputeMicroStaggerMs(int orderInBatch, int totalInBatch, int maxSpreadMs = 240)
    {
        if (totalInBatch <= 1 || orderInBatch <= 0 || maxSpreadMs <= 0) return 0;
        int clampedOrder = Math.Min(orderInBatch, totalInBatch - 1);
        return (int)Math.Round(clampedOrder * (maxSpreadMs / (double)(totalInBatch - 1)));
    }

    private static int ChooseCoprimeStride(int count)
    {
        // Target near golden-ratio conjugate (~0.382) so consecutive ticks jump across the grid.
        int target = Math.Max(2, (int)Math.Round(count * 0.381966));
        for (int delta = 0; delta < count; delta++)
        {
            int candidate = target + delta;
            if (candidate > 1 && candidate < count && Gcd(candidate, count) == 1)
                return candidate;
            candidate = target - delta;
            if (candidate > 1 && candidate < count && Gcd(candidate, count) == 1)
                return candidate;
        }
        return 1;
    }

    private static int Gcd(int a, int b)
    {
        while (b != 0)
        {
            int t = a % b;
            a = b;
            b = t;
        }
        return Math.Abs(a);
    }
}
