using System.Security.Cryptography;
using System.Text;

namespace WallArchivist.Services;

internal enum AlternativeLookupState
{
    NotLookedUp,
    LookingUp,
    Loaded,
    Failed,
    Empty
}

/// <summary>
/// Per-entry model inside a multi-wallpaper compilation video (Astra Section 04.2).
/// Never uses the whole compilation cover to compute visual similarity for individual entries.
/// </summary>
internal sealed record CompilationEntry(
    string EntryId,
    string RawTitle,
    IReadOnlyList<RankedCandidateResult> Candidates,
    ulong? SelectedWorkshopId,
    bool IsExplicitlySkipped,
    AlternativeLookupState LookupState)
{
    public string? CleanedQuery { get; init; }
}

/// <summary>
/// Compact checkpoint snapshot for a compilation entry. Only persists entry identity, selected version,
/// status, and the selected/primary candidate summary so 299-item checkpoints stay strictly under 12 MiB.
/// </summary>
internal sealed record CompilationEntrySnapshot(
    string EntryId,
    string RawTitle,
    ulong? SelectedWorkshopId,
    bool IsExplicitlySkipped,
    AlternativeLookupState LookupState,
    string? CleanedQuery = null,
    RankedCandidateResult[]? RetainedCandidates = null);

/// <summary>
/// Pure helper &amp; bounded in-memory alternative-candidate cache for compilation entries.
/// </summary>
internal static class BilibiliCompilationAlternatives
{
    public const int MaxAlternativesPerEntry = 5;
    public const int MaxCachedEntries = 256;

    public static string BuildEntryId(string itemKey, int entryIndex, string? rawTitle)
    {
        string safeKey = string.IsNullOrWhiteSpace(itemKey) ? "unknown" : itemKey.Trim();
        string normTitle = NormalizeTitleKey(rawTitle);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normTitle));
        string shortHash = Convert.ToHexStringLower(hash.AsSpan(0, 4));
        return $"{safeKey}#{entryIndex}:{shortHash}";
    }

    public static string NormalizeTitleKey(string? rawTitle)
    {
        string s = (rawTitle ?? "").Trim().ToLowerInvariant();
        if (s.Length == 0) return "";
        var sb = new StringBuilder(s.Length);
        bool lastSpace = false;
        foreach (char c in s)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!lastSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    lastSpace = true;
                }
            }
            else
            {
                sb.Append(c);
                lastSpace = false;
            }
        }
        return sb.ToString().Trim();
    }

    /// <summary>
    /// Synthesizes compilation entries from existing legacy flat fields without mutating selections
    /// or issuing any network requests.
    /// </summary>
    public static CompilationEntry[] SynthesizeEntries(BilibiliHarvestItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.ParsedCompilationItems is { Length: > 0 })
        {
            int count = Math.Min(item.ParsedCompilationItems.Length, BilibiliHarvestCoordinator.MaxCompilationItemsPerVideo);
            var entries = new List<CompilationEntry>(count);
            var assignedWsIds = new HashSet<ulong>();

            for (int i = 0; i < count; i++)
            {
                string raw = (item.ParsedCompilationItems[i] ?? "").Trim();
                if (raw.Length < 2) continue;

                string entryId = BuildEntryId(item.Key, i, raw);
                string cleaned = BilibiliTitleCleaner.Clean(raw).CleanedQuery;
                RankedCandidateResult? matched = FindBestMatchingCandidateForTitle(raw, cleaned, item.Candidates, assignedWsIds);

                RankedCandidateResult[] cands = matched is not null
                    ? [matched with { VisualScore = null }]
                    : [];
                ulong? selectedId = matched is not null && item.SelectedWorkshopIds.Contains(matched.Item.Id)
                    ? matched.Item.Id
                    : null;

                if (matched is not null)
                    assignedWsIds.Add(matched.Item.Id);

                entries.Add(new CompilationEntry(
                    EntryId: entryId,
                    RawTitle: raw,
                    Candidates: cands,
                    SelectedWorkshopId: selectedId,
                    IsExplicitlySkipped: false,
                    LookupState: AlternativeLookupState.NotLookedUp)
                {
                    CleanedQuery = cleaned.Length >= 2 ? cleaned : raw
                });
            }

            if (entries.Count > 0)
                return entries.ToArray();
        }

        // Direct multi-ID compilation fallback: one entry per candidate.
        if (item.Candidates.Count > 0)
        {
            var entries = new CompilationEntry[item.Candidates.Count];
            for (int i = 0; i < item.Candidates.Count; i++)
            {
                var rc = item.Candidates[i];
                string title = rc.Item.Title ?? "";
                string entryId = BuildEntryId(item.Key, i, title);
                ulong? selectedId = item.SelectedWorkshopIds.Contains(rc.Item.Id) ? rc.Item.Id : null;
                entries[i] = new CompilationEntry(
                    EntryId: entryId,
                    RawTitle: title,
                    Candidates: [rc],
                    SelectedWorkshopId: selectedId,
                    IsExplicitlySkipped: false,
                    LookupState: AlternativeLookupState.NotLookedUp)
                {
                    CleanedQuery = BilibiliTitleCleaner.Clean(title).CleanedQuery
                };
            }
            return entries;
        }

        return [];
    }

    public static RankedCandidateResult[] RankAlternatives(
        string rawTitle,
        string query,
        IReadOnlyList<WorkshopRemoteItem> rawHits,
        RankedCandidateResult? existingPrimary,
        int maxCount = MaxAlternativesPerEntry)
    {
        int cap = Math.Clamp(maxCount, 1, MaxAlternativesPerEntry);
        var seen = new HashSet<ulong>();
        var list = new List<RankedCandidateResult>(cap);

        if (existingPrimary is not null && seen.Add(existingPrimary.Item.Id))
            list.Add(existingPrimary with { VisualScore = null });

        var titleAnalysis = ScreenshotTitleCleaner.Analyze(query);
        var scored = new List<(WorkshopRemoteItem Item, float TitleSim, float TotalScore)>(rawHits.Count);
        for (int i = 0; i < rawHits.Count; i++)
        {
            var cand = rawHits[i];
            if (cand.Id == 0 || seen.Contains(cand.Id))
                continue;
            float sim = ScreenshotVisualScorer.ComputeBestTitleSimilarity(query, titleAnalysis.NormalizedText, rawTitle, cand.Title);
            float rankBonus = 0.08f * MathF.Max(0f, 1f - i / 8f);
            float popBonus = MathF.Log10(cand.Subscriptions + 1f) * 0.01f;
            scored.Add((cand, sim, sim * 0.85f + rankBonus + popBonus));
        }

        scored.Sort((a, b) =>
        {
            int cmp = b.TotalScore.CompareTo(a.TotalScore);
            if (cmp != 0) return cmp;
            cmp = b.Item.Subscriptions.CompareTo(a.Item.Subscriptions);
            if (cmp != 0) return cmp;
            return a.Item.Id.CompareTo(b.Item.Id);
        });

        for (int i = 0; i < scored.Count && list.Count < cap; i++)
        {
            var hit = scored[i];
            if (!seen.Add(hit.Item.Id)) continue;
            list.Add(new RankedCandidateResult(
                Item: hit.Item,
                CombinedScore: hit.TitleSim,
                TitleScore: hit.TitleSim,
                // Never fabricate visual similarity from a multi-wallpaper compilation cover!
                VisualScore: null,
                IsExactIdMatch: false,
                HasTitleConflict: false,
                PassedSimilarMatcher: hit.TitleSim >= 0.45f,
                Confidence: hit.TitleSim >= 0.65f ? ScreenshotMatchConfidence.High : ScreenshotMatchConfidence.Review,
                EvidenceSummary: ""));
        }

        return list.ToArray();
    }

    public static CompilationEntrySnapshot ToSnapshot(CompilationEntry entry, bool includeCandidates = true)
    {
        ArgumentNullException.ThrowIfNull(entry);
        RankedCandidateResult[]? retained = null;
        if (includeCandidates && entry.Candidates.Count > 0)
        {
            // Keep selected candidate plus up to 1 primary candidate in checkpoint; extra alternatives live in evictable cache.
            var picked = new List<RankedCandidateResult>(2);
            if (entry.SelectedWorkshopId is { } selId)
            {
                var sel = entry.Candidates.FirstOrDefault(c => c.Item.Id == selId);
                if (sel is not null)
                    picked.Add(BilibiliHarvestCheckpointStore.CompactCandidateForCheckpoint(sel));
            }
            var first = entry.Candidates[0];
            if (picked.All(p => p.Item.Id != first.Item.Id))
                picked.Add(BilibiliHarvestCheckpointStore.CompactCandidateForCheckpoint(first));
            retained = picked.ToArray();
        }

        return new CompilationEntrySnapshot(
            EntryId: entry.EntryId,
            RawTitle: entry.RawTitle,
            SelectedWorkshopId: entry.SelectedWorkshopId,
            IsExplicitlySkipped: entry.IsExplicitlySkipped,
            LookupState: entry.LookupState == AlternativeLookupState.LookingUp
                ? AlternativeLookupState.NotLookedUp
                : entry.LookupState,
            CleanedQuery: entry.CleanedQuery,
            RetainedCandidates: retained);
    }

    public static CompilationEntry FromSnapshot(CompilationEntrySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return new CompilationEntry(
            EntryId: snapshot.EntryId,
            RawTitle: snapshot.RawTitle,
            Candidates: snapshot.RetainedCandidates ?? [],
            SelectedWorkshopId: snapshot.SelectedWorkshopId,
            IsExplicitlySkipped: snapshot.IsExplicitlySkipped,
            LookupState: snapshot.LookupState)
        {
            CleanedQuery = snapshot.CleanedQuery
        };
    }

    public static CompilationEntrySnapshot[] CompactSnapshots(CompilationEntry[] snapshots, bool stripCandidates)
    {
        var result = new CompilationEntrySnapshot[snapshots.Length];
        for (int i = 0; i < snapshots.Length; i++)
            result[i] = ToSnapshot(snapshots[i], includeCandidates: !stripCandidates);
        return result;
    }

    private static RankedCandidateResult? FindBestMatchingCandidateForTitle(
        string rawTitle,
        string cleanedQuery,
        IReadOnlyList<RankedCandidateResult> candidates,
        HashSet<ulong> excludedIds)
    {
        RankedCandidateResult? best = null;
        float bestSim = -1f;
        var analysis = ScreenshotTitleCleaner.Analyze(cleanedQuery.Length >= 2 ? cleanedQuery : rawTitle);

        for (int i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            if (excludedIds.Contains(c.Item.Id)) continue;
            // Exact evidence summary match produced by ResolveCompilationItemAsync takes precedence.
            if (!string.IsNullOrEmpty(c.EvidenceSummary)
                && c.EvidenceSummary.Contains(rawTitle, StringComparison.OrdinalIgnoreCase))
            {
                return c;
            }
            float sim = ScreenshotVisualScorer.ComputeBestTitleSimilarity(
                cleanedQuery, analysis.NormalizedText, rawTitle, c.Item.Title);
            if (sim > bestSim)
            {
                bestSim = sim;
                best = c;
            }
        }

        return bestSim >= 0.25f ? best : null;
    }
}

/// <summary>
/// Bounded LRU cache for per-entry compilation alternative candidates so checkpoints stay small
/// while version-switcher popovers remain instant during a session.
/// </summary>
internal sealed class BilibiliCompilationAlternativeCache(int maxEntries = BilibiliCompilationAlternatives.MaxCachedEntries)
{
    private readonly object _sync = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, RankedCandidateResult[] Items)>> _map = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, RankedCandidateResult[] Items)> _lru = new();
    private readonly int _maxEntries = Math.Max(1, maxEntries);

    public int Count { get { lock (_sync) return _map.Count; } }

    public bool TryGet(string entryId, out RankedCandidateResult[]? items)
    {
        if (string.IsNullOrWhiteSpace(entryId))
        {
            items = null;
            return false;
        }
        lock (_sync)
        {
            if (_map.TryGetValue(entryId, out var node))
            {
                if (!ReferenceEquals(_lru.First, node))
                {
                    _lru.Remove(node);
                    _lru.AddFirst(node);
                }
                items = node.Value.Items;
                return true;
            }
            items = null;
            return false;
        }
    }

    public void Set(string entryId, RankedCandidateResult[] items)
    {
        if (string.IsNullOrWhiteSpace(entryId)) return;
        lock (_sync)
        {
            if (_map.TryGetValue(entryId, out var existing))
            {
                existing.Value = (entryId, items);
                if (!ReferenceEquals(_lru.First, existing))
                {
                    _lru.Remove(existing);
                    _lru.AddFirst(existing);
                }
            }
            else
            {
                var node = new LinkedListNode<(string, RankedCandidateResult[])>((entryId, items));
                _lru.AddFirst(node);
                _map[entryId] = node;
            }

            while (_map.Count > _maxEntries)
            {
                var tail = _lru.Last;
                if (tail is null) break;
                _lru.RemoveLast();
                _map.Remove(tail.Value.Key);
            }
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _map.Clear();
            _lru.Clear();
        }
    }
}
