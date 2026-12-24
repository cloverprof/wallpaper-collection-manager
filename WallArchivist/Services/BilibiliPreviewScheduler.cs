namespace WallArchivist.Services;

internal enum PreviewPriority
{
    VisibleEligible = 0,
    VisibleExcluded = 1,
    Prefetch = 2
}

/// <summary>
/// Pure 3-tier preview priority and viewport Steam vote-hydration budget tracker
/// (Opus #437 #6 + Astra 3.5). Prevents retry storms when Steam is unavailable and caps
/// on-scroll native vote hydration at 20 IDs/batch and 100 IDs per window session.
/// </summary>
internal sealed class BilibiliVoteHydrationBudget
{
    public const int DefaultBatchLimit = 20;
    public const int DefaultSessionLimit = 100;

    private readonly int _batchLimit;
    private readonly int _sessionLimit;
    private readonly HashSet<ulong> _attemptedIds = [];
    private bool _steamUnavailable;

    public BilibiliVoteHydrationBudget(
        int batchLimit = DefaultBatchLimit,
        int sessionLimit = DefaultSessionLimit)
    {
        _batchLimit = Math.Max(1, batchLimit);
        _sessionLimit = Math.Max(0, sessionLimit);
    }

    public int AttemptedCount => _attemptedIds.Count;
    public int RemainingBudget => _steamUnavailable ? 0 : Math.Max(0, _sessionLimit - _attemptedIds.Count);
    public bool IsSteamUnavailable => _steamUnavailable;

    public void MarkSteamUnavailable() => _steamUnavailable = true;

    public void Reset()
    {
        _attemptedIds.Clear();
        _steamUnavailable = false;
    }

    public ulong[] DequeueBatch(IEnumerable<ulong> visibleMissingIds)
    {
        if (_steamUnavailable || _attemptedIds.Count >= _sessionLimit)
            return [];

        int remaining = _sessionLimit - _attemptedIds.Count;
        int cap = Math.Min(_batchLimit, remaining);
        var batch = new List<ulong>(Math.Min(cap, 8));

        foreach (ulong id in visibleMissingIds)
        {
            if (id == 0) continue;
            if (_attemptedIds.Add(id))
            {
                batch.Add(id);
                if (batch.Count >= cap)
                    break;
            }
        }

        return batch.ToArray();
    }
}

internal static class BilibiliPreviewScheduler
{
    public const int ExcludedDelayMs = 100;
    public const int ScrollVoteDebounceMs = 300;

    public static PreviewPriority ClassifyPriority(
        bool inViewport,
        bool isEligible,
        int totalEligibleInRow)
    {
        if (!inViewport)
            return PreviewPriority.Prefetch;
        // Promote excluded candidates to immediate P0/P1 when the entire row has 0 eligible items.
        if (isEligible || totalEligibleInRow == 0)
            return PreviewPriority.VisibleEligible;
        return PreviewPriority.VisibleExcluded;
    }
}
