using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace WallArchivist.Services;

/// <summary>
/// Thread-safe bounded LRU page cache with TTL expiration keyed by canonicalized query parameters.
/// TTL-expired pages stay in the LRU until capacity eviction or rating revocation so HTTP 429 / offline
/// fallback can serve previously visited safe pages immediately.
/// </summary>
internal sealed class WorkshopPageLruCache
{
    private sealed record CacheEntry(
        string Key,
        WallpaperRatingFilter QueryRatingFilter,
        WorkshopBrowsePage Page,
        DateTimeOffset StoredUtc);

    private readonly int _capacity;
    private readonly TimeSpan _ttl;
    private readonly TimeProvider _timeProvider;
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _map = new(StringComparer.Ordinal);
    private readonly LinkedList<CacheEntry> _lru = new();

    public WorkshopPageLruCache(int capacity = 24, TimeSpan? ttl = null, TimeProvider? timeProvider = null)
    {
        _capacity = Math.Max(1, capacity);
        _ttl = ttl is { TotalMilliseconds: > 0 } validTtl ? validTtl : TimeSpan.FromMinutes(5);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public int Count
    {
        get { lock (_gate) return _map.Count; }
    }

    public int Capacity => _capacity;

    public bool TryGet(WorkshopSearchQuery query, out WorkshopBrowsePage page, bool allowExpired = false)
    {
        string key = BuildCanonicalKey(query);
        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (!_map.TryGetValue(key, out var node))
            {
                page = null!;
                return false;
            }

            if (!allowExpired && now - node.Value.StoredUtc >= _ttl)
            {
                // Keep expired entries until LRU eviction or rating revocation so 429/offline fallback can reuse them.
                page = null!;
                return false;
            }

            _lru.Remove(node);
            _lru.AddLast(node);
            page = node.Value.Page;
            return true;
        }
    }

    public void Put(WorkshopSearchQuery query, WorkshopBrowsePage page)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(page);

        string key = BuildCanonicalKey(query);
        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                _lru.Remove(existing);
                _map.Remove(key);
            }

            while (_map.Count >= _capacity && _lru.First is { } oldest)
            {
                _lru.RemoveFirst();
                _map.Remove(oldest.Value.Key);
            }

            var node = _lru.AddLast(new CacheEntry(key, query.RatingFilter, page, now));
            _map[key] = node;
        }
    }

    /// <summary>
    /// Drops any cached pages whose rating mask permits a rating that was just revoked
    /// so back-navigation or offline fallback can never resurface hidden sensitive items.
    /// </summary>
    public int EvictDisallowedRatings(WallpaperRatingFilter allowedMask)
    {
        WallpaperRatingFilter disallowed = ~allowedMask & WallpaperRatingFilter.All;
        if (disallowed == WallpaperRatingFilter.None) return 0;

        int removed = 0;
        lock (_gate)
        {
            var node = _lru.First;
            while (node is not null)
            {
                var next = node.Next;
                if ((node.Value.QueryRatingFilter & disallowed) != 0)
                {
                    _lru.Remove(node);
                    _map.Remove(node.Value.Key);
                    removed++;
                }
                node = next;
            }
        }
        return removed;
    }

    public void Clear()
    {
        lock (_gate)
        {
            _map.Clear();
            _lru.Clear();
        }
    }

    public static string BuildCanonicalKey(WorkshopSearchQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var sb = new StringBuilder(256);
        sb.Append("m=").Append((int)query.Mode);
        sb.Append("|a=").Append(query.AuthorSteamId.ToString(CultureInfo.InvariantCulture));
        sb.Append("|c=").Append(query.CollectionId.ToString(CultureInfo.InvariantCulture));
        sb.Append("|p=").Append(query.NormalizedPage.ToString(CultureInfo.InvariantCulture));
        sb.Append("|cur=").Append(query.Cursor ?? "");
        sb.Append("|rps=").Append(query.RequestedPageSize.ToString(CultureInfo.InvariantCulture));
        sb.Append("|s=").Append((int)query.Sort);
        sb.Append("|td=").Append(query.ResolveEffectiveTrendDays().ToString(CultureInfo.InvariantCulture));
        sb.Append("|r=").Append(((int)query.RatingFilter).ToString(CultureInfo.InvariantCulture));
        sb.Append("|q=").Append((query.SearchText ?? "").Trim().ToLowerInvariant());
        AppendSortedList(sb, "|exw=", query.ExcludedTerms);
        AppendSortedList(sb, "|rt=", query.RequiredTags);
        AppendSortedTagGroups(sb, query.RequiredTagGroups);
        AppendSortedList(sb, "|et=", query.ExcludedTags);
        AppendSortedList(sb, "|cat=", query.Categories);
        AppendSortedList(sb, "|wt=", query.WallpaperTypes);

        if (query.Resolution is { IsEmpty: false } res)
        {
            AppendSortedList(sb, "|res=", res.Tags);
            AppendSortedList(sb, "|ar=", res.AspectRatios);
            sb.Append("|mw=").Append(res.MinWidth?.ToString(CultureInfo.InvariantCulture) ?? "");
            sb.Append("|mh=").Append(res.MinHeight?.ToString(CultureInfo.InvariantCulture) ?? "");
            sb.Append("|dyn=").Append(res.IncludeDynamic ? '1' : '0');
            sb.Append("|mm=").Append(res.IncludeMultiMonitor ? '1' : '0');
            sb.Append("|pt=").Append(res.IncludePortrait ? '1' : '0');
        }

        if (query.FileSize is { IsRestricted: true } fs)
        {
            sb.Append("|fmin=").Append(fs.MinBytes?.ToString(CultureInfo.InvariantCulture) ?? "");
            sb.Append("|fmax=").Append(fs.MaxBytes?.ToString(CultureInfo.InvariantCulture) ?? "");
        }

        if (query.CreatedRange is { IsRestricted: true } cr)
        {
            cr.ToUnixBounds(out uint ca, out uint cb);
            sb.Append("|ca=").Append(ca.ToString(CultureInfo.InvariantCulture));
            sb.Append("|cb=").Append(cb.ToString(CultureInfo.InvariantCulture));
        }

        if (query.UpdatedRange is { IsRestricted: true } ur)
        {
            ur.ToUnixBounds(out uint ua, out uint ub);
            sb.Append("|ua=").Append(ua.ToString(CultureInfo.InvariantCulture));
            sb.Append("|ub=").Append(ub.ToString(CultureInfo.InvariantCulture));
        }

        // Never store raw UserApiKey in cache keys; hash to isolate keys without leaking secrets.
        if (query.ApiKeyOptions is { IsEnabled: true } apiOpts)
        {
            byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(apiOpts.UserApiKey ?? ""));
            sb.Append("|key=").Append(Convert.ToHexString(digest.AsSpan(0, 8)));
        }

        return sb.ToString();
    }

    private static void AppendSortedList(StringBuilder sb, string prefix, IReadOnlyList<string>? values)
    {
        if (values is null || values.Count == 0) return;
        var norm = values
            .Where(static v => !string.IsNullOrWhiteSpace(v))
            .Select(static v => v.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static v => v, StringComparer.Ordinal)
            .ToArray();
        if (norm.Length == 0) return;
        sb.Append(prefix).Append(string.Join(',', norm));
    }

    private static void AppendSortedTagGroups(StringBuilder sb, IReadOnlyList<WorkshopTagGroup>? groups)
    {
        if (groups is null || groups.Count == 0) return;
        var normalizedGroups = groups
            .Where(static g => g is not null && !g.IsEmpty)
            .Select(static g => string.Join('|', g.GetNormalizedTags()
                .Select(static t => t.ToLowerInvariant())
                .OrderBy(static t => t, StringComparer.Ordinal)))
            .Where(static s => s.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static s => s, StringComparer.Ordinal)
            .ToArray();
        if (normalizedGroups.Length == 0) return;
        sb.Append("|tg=").Append(string.Join(';', normalizedGroups));
    }
}
