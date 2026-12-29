using System;
using System.Collections.Generic;
using WallArchivist.Classification;

namespace WallArchivist.Services;

/// <summary>
/// Local + pinned/recent + session creator directory with sub-millisecond ordinal scan
/// and explicit <=1-request Workshop page discovery (§3.3).
/// </summary>
internal sealed class WorkshopCreatorDirectory
{
    public const int DefaultQueryLimit = 20;
    public const int DefaultDiscoverLimit = 6;

    private readonly record struct CreatorEntry(
        WorkshopCreatorRef Ref,
        string NormalizedName,
        string SteamIdText);

    private CreatorEntry[] _entries = [];
    private long _lastSourceSignature = -1;

    public int EntryCount => _entries.Length;

    public void Clear()
    {
        _entries = [];
        _lastSourceSignature = -1;
    }

    /// <summary>
    /// Rebuilds the flat normalized index off the UI thread only when source counts/generations change.
    /// </summary>
    public bool RebuildIfChanged(
        IReadOnlyList<(ulong Id, string Name, int LocalCount)>? libraryCreators,
        IReadOnlyList<WorkshopCreatorRef>? pinnedCreators,
        IReadOnlyList<WorkshopCreatorRef>? recentCreators,
        IReadOnlyList<(ulong Id, string Name)>? sessionCreators,
        long bookGeneration = 0)
    {
        long sig = ComputeSourceSignature(libraryCreators, pinnedCreators, recentCreators, sessionCreators, bookGeneration);
        if (sig == _lastSourceSignature && _entries.Length > 0)
            return false;

        int estCap = (libraryCreators?.Count ?? 0)
            + (pinnedCreators?.Count ?? 0)
            + (recentCreators?.Count ?? 0)
            + Math.Min(sessionCreators?.Count ?? 0, 2048);

        var byId = new Dictionary<ulong, WorkshopCreatorRef>(Math.Max(16, estCap));

        void Merge(ulong id, string? name, WorkshopCreatorSource source, int localCount, DateTimeOffset? lastSeen)
        {
            if (id == 0) return;
            string cleanName = (name ?? "").Trim();
            if (byId.TryGetValue(id, out var existing))
            {
                string bestName = !string.IsNullOrWhiteSpace(existing.DisplayName)
                    ? existing.DisplayName
                    : cleanName;
                // Prefer pinned/library display name over stale empty name
                if (cleanName.Length > 0 && (source & (WorkshopCreatorSource.Pinned | WorkshopCreatorSource.Library)) != 0
                    && (existing.Sources & (WorkshopCreatorSource.Pinned | WorkshopCreatorSource.Library)) == 0)
                {
                    bestName = cleanName;
                }

                DateTimeOffset? bestSeen = existing.LastSeenUtc is { } a && lastSeen is { } b
                    ? (a > b ? a : b)
                    : (existing.LastSeenUtc ?? lastSeen);

                byId[id] = new WorkshopCreatorRef(
                    id,
                    bestName,
                    existing.Sources | source,
                    Math.Max(existing.LocalCount, localCount),
                    bestSeen);
            }
            else
            {
                byId[id] = new WorkshopCreatorRef(id, cleanName, source, localCount, lastSeen);
            }
        }

        if (pinnedCreators is not null)
        {
            for (int i = 0; i < pinnedCreators.Count; i++)
            {
                var p = pinnedCreators[i];
                Merge(p.SteamId64, p.DisplayName, WorkshopCreatorSource.Pinned, p.LocalCount, p.LastSeenUtc);
            }
        }

        if (libraryCreators is not null)
        {
            for (int i = 0; i < libraryCreators.Count; i++)
            {
                var (id, name, count) = libraryCreators[i];
                Merge(id, name, WorkshopCreatorSource.Library, count, null);
            }
        }

        if (recentCreators is not null)
        {
            for (int i = 0; i < recentCreators.Count; i++)
            {
                var r = recentCreators[i];
                Merge(r.SteamId64, r.DisplayName, WorkshopCreatorSource.Recent, r.LocalCount, r.LastSeenUtc);
            }
        }

        if (sessionCreators is not null)
        {
            for (int i = 0; i < sessionCreators.Count; i++)
            {
                var (id, name) = sessionCreators[i];
                Merge(id, name, WorkshopCreatorSource.Session, 0, null);
            }
        }

        var flat = new CreatorEntry[byId.Count];
        int idx = 0;
        foreach (var creator in byId.Values)
        {
            string norm = TextKey.Normalize(creator.DisplayName);
            string idText = creator.SteamId64.ToString(System.Globalization.CultureInfo.InvariantCulture);
            flat[idx++] = new CreatorEntry(creator, norm, idText);
        }

        _entries = flat;
        _lastSourceSignature = sig;
        return true;
    }

    public IReadOnlyList<WorkshopCreatorRef> Query(string? rawQuery, int limit = DefaultQueryLimit)
    {
        if (limit <= 0 || _entries.Length == 0) return [];

        string trimmed = (rawQuery ?? "").Trim();
        if (trimmed.Length == 0)
        {
            var all = new List<WorkshopCreatorRef>(_entries.Length);
            for (int i = 0; i < _entries.Length; i++)
                all.Add(_entries[i].Ref);
            all.Sort(CompareDefaultRank);
            if (all.Count > limit) all.RemoveRange(limit, all.Count - limit);
            return all;
        }

        string normQuery = TextKey.Normalize(trimmed);
        bool queryDigits = trimmed.Length >= 4 && IsAllDigits(trimmed);

        var scored = new List<(WorkshopCreatorRef Ref, int Score)>(Math.Min(limit * 2, _entries.Length));
        for (int i = 0; i < _entries.Length; i++)
        {
            ref readonly var entry = ref _entries[i];
            int score = ScoreMatch(entry.NormalizedName, normQuery);
            if (score == 0 && queryDigits && entry.SteamIdText.Contains(trimmed, StringComparison.Ordinal))
                score = entry.SteamIdText.Equals(trimmed, StringComparison.Ordinal) ? 100 : 60;
            if (score > 0)
                scored.Add((entry.Ref, score));
        }

        scored.Sort(static (a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : CompareDefaultRank(a.Ref, b.Ref);
        });

        int take = Math.Min(limit, scored.Count);
        var result = new WorkshopCreatorRef[take];
        for (int i = 0; i < take; i++) result[i] = scored[i].Ref;
        return result;
    }

    public bool TryGetById(ulong steamId64, out WorkshopCreatorRef creator)
    {
        for (int i = 0; i < _entries.Length; i++)
        {
            if (_entries[i].Ref.SteamId64 == steamId64)
            {
                creator = _entries[i].Ref;
                return true;
            }
        }
        creator = default!;
        return false;
    }

    /// <summary>
    /// Groups a Workshop browse page by owner and scores creators against <paramref name="query"/> (§3.3).
    /// Score: exact 100, prefix 70, contains 50, otherwise 10 * count only when count >= 2.
    /// </summary>
    public static IReadOnlyList<WorkshopCreatorDiscoveredHit> DiscoverFromPage(
        WorkshopBrowsePage page,
        string query,
        int limit = DefaultDiscoverLimit)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (page.Items.Count == 0 || limit <= 0) return [];

        string normQuery = TextKey.Normalize(query);
        var groups = new Dictionary<ulong, (string Name, List<ulong> ItemIds)>();

        for (int i = 0; i < page.Items.Count; i++)
        {
            var bi = page.Items[i];
            ulong ownerId = bi.OwnerSteamId;
            if (ownerId == 0) continue;

            string name = (bi.CreatorName ?? "").Trim();
            if (groups.TryGetValue(ownerId, out var g))
            {
                if (g.Name.Length == 0 && name.Length > 0)
                    g = (name, g.ItemIds);
                if (g.ItemIds.Count < 4) g.ItemIds.Add(bi.Id);
                groups[ownerId] = g;
            }
            else
            {
                groups[ownerId] = (name, new List<ulong>(4) { bi.Id });
            }
        }

        var hits = new List<WorkshopCreatorDiscoveredHit>(groups.Count);
        foreach (var (ownerId, group) in groups)
        {
            string displayName = group.Name.Length > 0
                ? group.Name
                : ownerId.ToString(System.Globalization.CultureInfo.InvariantCulture);

            int nameScore = normQuery.Length > 0
                ? ScoreMatch(TextKey.Normalize(group.Name), normQuery)
                : 0;

            int score = nameScore > 0
                ? nameScore
                : (group.ItemIds.Count >= 2 ? 10 * group.ItemIds.Count : 0);

            if (score > 0)
            {
                hits.Add(new WorkshopCreatorDiscoveredHit(
                    SteamId64: ownerId,
                    DisplayName: displayName,
                    MatchCount: group.ItemIds.Count,
                    Score: score,
                    SampleItemIds: group.ItemIds.ToArray()));
            }
        }

        hits.Sort(static (a, b) =>
        {
            int sc = b.Score.CompareTo(a.Score);
            if (sc != 0) return sc;
            int mc = b.MatchCount.CompareTo(a.MatchCount);
            if (mc != 0) return mc;
            return a.SteamId64.CompareTo(b.SteamId64);
        });

        if (hits.Count > limit)
            hits.RemoveRange(limit, hits.Count - limit);
        return hits;
    }

    internal static int ScoreMatch(string normalizedCandidate, string normalizedQuery)
    {
        if (normalizedCandidate.Length == 0 || normalizedQuery.Length == 0)
            return 0;
        if (string.Equals(normalizedCandidate, normalizedQuery, StringComparison.Ordinal))
            return 100;
        if (normalizedCandidate.StartsWith(normalizedQuery, StringComparison.Ordinal))
            return 70;
        if (normalizedCandidate.Contains(normalizedQuery, StringComparison.Ordinal))
            return 50;
        return 0;
    }

    private static int CompareDefaultRank(WorkshopCreatorRef a, WorkshopCreatorRef b)
    {
        bool aPinned = (a.Sources & WorkshopCreatorSource.Pinned) != 0;
        bool bPinned = (b.Sources & WorkshopCreatorSource.Pinned) != 0;
        if (aPinned != bPinned) return aPinned ? -1 : 1;

        bool aLib = (a.Sources & WorkshopCreatorSource.Library) != 0;
        bool bLib = (b.Sources & WorkshopCreatorSource.Library) != 0;
        if (aLib != bLib) return aLib ? -1 : 1;
        if (aLib && a.LocalCount != b.LocalCount) return b.LocalCount.CompareTo(a.LocalCount);

        bool aRecent = (a.Sources & WorkshopCreatorSource.Recent) != 0;
        bool bRecent = (b.Sources & WorkshopCreatorSource.Recent) != 0;
        if (aRecent != bRecent) return aRecent ? -1 : 1;
        if (aRecent)
        {
            var aTime = a.LastSeenUtc ?? DateTimeOffset.MinValue;
            var bTime = b.LastSeenUtc ?? DateTimeOffset.MinValue;
            int tCmp = bTime.CompareTo(aTime);
            if (tCmp != 0) return tCmp;
        }

        return string.Compare(a.SafeDisplayName, b.SafeDisplayName, StringComparison.OrdinalIgnoreCase);
    }

    private static long ComputeSourceSignature(
        IReadOnlyList<(ulong Id, string Name, int LocalCount)>? libraryCreators,
        IReadOnlyList<WorkshopCreatorRef>? pinnedCreators,
        IReadOnlyList<WorkshopCreatorRef>? recentCreators,
        IReadOnlyList<(ulong Id, string Name)>? sessionCreators,
        long bookGeneration)
    {
        var hc = new HashCode();
        hc.Add(bookGeneration);
        hc.Add(libraryCreators?.Count ?? 0);
        if (libraryCreators is not null)
        {
            for (int i = 0; i < libraryCreators.Count; i++)
            {
                var (id, name, count) = libraryCreators[i];
                hc.Add(id);
                hc.Add(count);
                hc.Add(name, StringComparer.Ordinal);
            }
        }
        hc.Add(pinnedCreators?.Count ?? 0);
        hc.Add(recentCreators?.Count ?? 0);
        hc.Add(sessionCreators?.Count ?? 0);
        if (sessionCreators is not null)
        {
            for (int i = 0; i < sessionCreators.Count; i++)
            {
                hc.Add(sessionCreators[i].Id);
                hc.Add(sessionCreators[i].Name, StringComparer.Ordinal);
            }
        }
        return hc.ToHashCode();
    }

    private static bool IsAllDigits(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            if (!char.IsAsciiDigit(s[i])) return false;
        }
        return true;
    }
}
