using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using WallArchivist.Classification;

namespace WallArchivist.Services;

/// <summary>
/// Free, zero-API-key live alias &amp; Work -&gt; Character expansion client backed by
/// Bangumi API v0 (<c>api.bgm.tv</c>) and AniList GraphQL (<c>graphql.anilist.co</c>).
/// Enforces strict memory, latency, and rate-limit guardrails:
/// <list type="bullet">
///   <item><description>Single process-wide <c>static readonly Lazy&lt;HttpClient&gt;</c> (never disposed per window).</description></item>
///   <item><description>Bounded thread-safe LRU + TTL cache (<c>&lt;= 256</c> entries; 30m positive / 5m negative TTL).</description></item>
///   <item><description>Hard 3.5s request timeout, 256 KB streaming response cap, and silent per-provider circuit breakers.</description></item>
/// </list>
/// </summary>
internal sealed partial class WorkshopOnlineAliasClient : IDisposable
{
    private const int PooledJsonChunkSize = 16 * 1024; // Strictly below 85,000 B LOH threshold.
    internal const int MaxCacheCapacity = 256;
    internal const int DefaultCacheCapacity = 256;
    internal const int MaxResponseBytes = 256 * 1024;
    internal const int MaxAliasesPerResult = 8;
    internal const int MaxCharactersPerResult = 12;

    internal static readonly TimeSpan DefaultPositiveTtl = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan DefaultNegativeTtl = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromMilliseconds(3500);
    internal static readonly TimeSpan DefaultBangumiMinSpacing = TimeSpan.FromMilliseconds(500);
    internal static readonly TimeSpan ProviderCooldownDuration = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan AniListSoftCooldownDuration = TimeSpan.FromSeconds(30);

    private const string BangumiBaseUrl = "https://api.bgm.tv";
    private const string AniListGraphQlUrl = "https://graphql.anilist.co";

    private const string AniListCombinedQuery = """
        query ($search: String!) {
          works: Page(page: 1, perPage: 2) {
            media(search: $search, sort: [SEARCH_MATCH, FAVOURITES_DESC]) {
              id
              title { romaji english native }
              synonyms
              characters(sort: [ROLE, FAVOURITES_DESC], page: 1, perPage: 10) {
                edges {
                  role
                  node { name { full native alternative } }
                }
              }
            }
          }
          chars: Page(page: 1, perPage: 3) {
            characters(search: $search, sort: [SEARCH_MATCH, FAVOURITES_DESC]) {
              id
              name { full native alternative }
              media(sort: [FAVOURITES_DESC], page: 1, perPage: 1) {
                nodes { title { romaji english native } synonyms }
              }
            }
          }
        }
        """;

    private static readonly Lazy<HttpClient> SharedHttpClient =
        new(CreateDefaultHttpClient, LazyThreadSafetyMode.ExecutionAndPublication);

    private sealed record CacheEntry(
        string Key,
        WorkshopAliasResolution Value,
        DateTimeOffset ExpiresUtc);

    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _positiveTtl;
    private readonly TimeSpan _negativeTtl;
    private readonly TimeSpan _bangumiMinSpacing;
    private readonly int _cacheCapacity;

    private readonly object _cacheGate = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _cacheMap = new(StringComparer.Ordinal);
    private readonly LinkedList<CacheEntry> _cacheLru = new();

    private readonly SemaphoreSlim _concurrencyGate = new(2, 2);
    private readonly SemaphoreSlim _bangumiPaceGate = new(1, 1);

    private long _lastBangumiRequestUtcTicks;
    private long _bangumiCooldownUntilUtcTicks;
    private long _anilistCooldownUntilUtcTicks;
    private int _bangumiConsecutiveFailures;
    private int _anilistConsecutiveFailures;
    private volatile bool _disposed;

    public WorkshopOnlineAliasClient(
        HttpClient? httpClientOverride = null,
        TimeProvider? timeProvider = null,
        int cacheCapacity = DefaultCacheCapacity,
        TimeSpan? positiveTtl = null,
        TimeSpan? negativeTtl = null,
        TimeSpan? bangumiMinSpacing = null)
    {
        if (httpClientOverride is not null)
        {
            _httpClient = httpClientOverride;
            _ownsClient = false;
        }
        else
        {
            _httpClient = SharedHttpClient.Value;
            _ownsClient = false;
        }

        _timeProvider = timeProvider ?? TimeProvider.System;
        _cacheCapacity = Math.Clamp(cacheCapacity, 1, MaxCacheCapacity);
        _positiveTtl = positiveTtl is { TotalMilliseconds: > 0 } p ? p : DefaultPositiveTtl;
        _negativeTtl = negativeTtl is { TotalMilliseconds: > 0 } n ? n : DefaultNegativeTtl;
        _bangumiMinSpacing = bangumiMinSpacing ?? DefaultBangumiMinSpacing;
    }

    public int CacheCapacity => _cacheCapacity;

    public int CachedCount
    {
        get { lock (_cacheGate) return _cacheMap.Count; }
    }

    public bool IsBangumiCircuitOpen =>
        Volatile.Read(ref _bangumiCooldownUntilUtcTicks) > _timeProvider.GetUtcNow().UtcTicks;

    public bool IsAniListCircuitOpen =>
        Volatile.Read(ref _anilistCooldownUntilUtcTicks) > _timeProvider.GetUtcNow().UtcTicks;

    public void ClearCache()
    {
        lock (_cacheGate)
        {
            _cacheMap.Clear();
            _cacheLru.Clear();
        }
    }

    public void ResetCircuitsForTests()
    {
        Interlocked.Exchange(ref _bangumiCooldownUntilUtcTicks, 0);
        Interlocked.Exchange(ref _anilistCooldownUntilUtcTicks, 0);
        Interlocked.Exchange(ref _bangumiConsecutiveFailures, 0);
        Interlocked.Exchange(ref _anilistConsecutiveFailures, 0);
    }

    /// <summary>
    /// Looks up multilingual aliases and Work -&gt; Character suggestions from Bangumi (CJK) and/or AniList (Latin/JP).
    /// Network, timeout, and HTTP 429 failures are absorbed silently so the Workshop gallery is never disrupted.
    /// </summary>
    public async Task<WorkshopAliasResolution> LookupAsync(
        string? rawQuery,
        CancellationToken ct = default)
    {
        string trimmed = (rawQuery ?? "").Trim();
        if (_disposed || trimmed.Length < 2)
            return WorkshopAliasResolution.Empty(trimmed);

        if (WorkshopSubscriptions.ParseWorkshopIds(trimmed).Ids.Length > 0)
            return WorkshopAliasResolution.Empty(trimmed);

        string normalized = TextKey.Normalize(trimmed);
        if (normalized.Length < 2)
            return WorkshopAliasResolution.Empty(trimmed);

        if (TryGetCached(normalized, out var cached))
            return cached;

        bool acquired = false;
        try
        {
            await _concurrencyGate.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;

            // Double-check cache after acquiring gate.
            if (TryGetCached(normalized, out cached))
                return cached;

            var script = WorkshopAliasIndex.ClassifyScript(trimmed);
            WorkshopAliasResolution? resolved = null;

            if (script == WorkshopAliasScript.Han)
            {
                resolved = await LookupViaBangumiWithBridgeAsync(trimmed, normalized, ct).ConfigureAwait(false);
                if (resolved is null || !resolved.HasSuggestions)
                {
                    var fallback = await LookupViaAniListAsync(trimmed, normalized, ct).ConfigureAwait(false);
                    if (fallback is { HasSuggestions: true })
                        resolved = fallback;
                }
            }
            else
            {
                resolved = await LookupViaAniListAsync(trimmed, normalized, ct).ConfigureAwait(false);
                if ((resolved is null || !resolved.HasSuggestions) && script == WorkshopAliasScript.Kana)
                {
                    var fallback = await LookupViaBangumiWithBridgeAsync(trimmed, normalized, ct).ConfigureAwait(false);
                    if (fallback is { HasSuggestions: true })
                        resolved = fallback;
                }
            }

            var finalResult = resolved ?? WorkshopAliasResolution.Empty(trimmed, WorkshopAliasSource.Bangumi);
            PutCached(normalized, finalResult, finalResult.HasSuggestions ? _positiveTtl : _negativeTtl);
            return finalResult;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            return WorkshopAliasResolution.Empty(trimmed);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException or InvalidOperationException or IOException)
        {
            System.Diagnostics.Debug.WriteLine($"WorkshopOnlineAliasClient silent fallback for '{trimmed}': {ex.Message}");
            return WorkshopAliasResolution.Empty(trimmed);
        }
        finally
        {
            if (acquired)
            {
                try { _concurrencyGate.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    internal sealed record BangumiSubjectSearchFilter(int[] type);
    internal sealed record BangumiSubjectSearchRequest(string keyword, string sort, BangumiSubjectSearchFilter filter);
    internal sealed record BangumiCharacterSearchRequest(string keyword);
    internal sealed record AniListGraphQlVariables(string search);
    internal sealed record AniListGraphQlRequest(string query, AniListGraphQlVariables variables);

    private static readonly int[] BangumiSubjectFilterTypes = [2, 4];

    private async Task<WorkshopAliasResolution?> LookupViaBangumiWithBridgeAsync(
        string rawQuery,
        string normalizedQuery,
        CancellationToken ct)
    {
        if (IsBangumiCircuitOpen)
            return null;

        // 1. Try Subject (Anime [2] + Game [4]) search first.
        string subjectBody = JsonSerializer.Serialize(
            new BangumiSubjectSearchRequest(rawQuery, "match", new BangumiSubjectSearchFilter(BangumiSubjectFilterTypes)),
            WorkshopApiRequestJsonContext.Default.BangumiSubjectSearchRequest);

        using var subjectDoc = await SendBangumiJsonAsync(
            HttpMethod.Post,
            $"{BangumiBaseUrl}/v0/search/subjects?limit=3",
            subjectBody,
            ct).ConfigureAwait(false);

        if (subjectDoc is not null
            && TryParseTopBangumiSubject(subjectDoc.RootElement, normalizedQuery, out int subjectId, out string subjName, out string subjNameCn, out bool exactSubject))
        {
            var aliasCandidates = new List<string>(MaxAliasesPerResult);
            if (!string.IsNullOrWhiteSpace(subjNameCn)) aliasCandidates.Add(subjNameCn);
            if (!string.IsNullOrWhiteSpace(subjName)) aliasCandidates.Add(subjName);

            var characters = new List<WorkshopWorkCharacterSummary>(MaxCharactersPerResult);
            var seenCharKeys = new HashSet<string>(StringComparer.Ordinal);

            // Fetch subject characters (1 lightweight GET).
            if (!IsBangumiCircuitOpen && subjectId > 0)
            {
                using var charsDoc = await SendBangumiJsonAsync(
                    HttpMethod.Get,
                    $"{BangumiBaseUrl}/v0/subjects/{subjectId}/characters",
                    null,
                    ct).ConfigureAwait(false);

                if (charsDoc is not null)
                    ParseBangumiSubjectCharacters(charsDoc.RootElement, subjectId, characters, seenCharKeys);
            }

            // 1-Shot Bangumi -> AniList Bridge using the native JP/EN work title (adds EN/Romaji + char aliases in 1 call).
            WorkshopAliasSource source = WorkshopAliasSource.Bangumi;
            if (!string.IsNullOrWhiteSpace(subjName) && !IsAniListCircuitOpen)
            {
                var bridge = await LookupViaAniListAsync(subjName, TextKey.Normalize(subjName), ct).ConfigureAwait(false);
                if (bridge is { HasSuggestions: true })
                {
                    source = WorkshopAliasSource.Merged;
                    foreach (var a in bridge.Aliases)
                        aliasCandidates.Add(a.DisplayText);
                    if (bridge.MatchedWork is not null)
                    {
                        aliasCandidates.Add(bridge.MatchedWork.DisplayName);
                        aliasCandidates.AddRange(bridge.MatchedWork.Aliases);
                    }
                    foreach (var bc in bridge.RelatedCharacters)
                    {
                        if (characters.Count >= MaxCharactersPerResult) break;
                        string bk = TextKey.Normalize(bc.DisplayName);
                        if (bk.Length > 0 && seenCharKeys.Add(bk))
                            characters.Add(bc);
                    }
                }
            }

            // If subject matched strongly or yielded characters/aliases, return Work resolution.
            if (exactSubject || characters.Count > 0 || aliasCandidates.Count >= 2)
            {
                var terms = BuildAliasTerms(normalizedQuery, aliasCandidates, source, MaxAliasesPerResult);
                string workDisplay = !string.IsNullOrWhiteSpace(subjNameCn) ? subjNameCn : subjName;
                var workSummary = new WorkshopWorkSummary(
                    WorkId: $"bgm:{subjectId}",
                    DisplayName: workDisplay,
                    Aliases: terms.Select(static t => t.DisplayText).Take(6).ToArray(),
                    Popularity: 1000,
                    Source: source);

                return new WorkshopAliasResolution(
                    RawQuery: rawQuery,
                    NormalizedQuery: normalizedQuery,
                    IsExactMatch: exactSubject,
                    IsWorkMatch: true,
                    Source: source,
                    Aliases: terms,
                    MultiSearchTerms: WorkshopAliasIndex.SelectMultiSearchTerms(rawQuery, terms.Select(static t => t.DisplayText)),
                    MatchedWork: workSummary,
                    RelatedCharacters: characters.Take(MaxCharactersPerResult).ToArray());
            }
        }

        // 2. Character search fallback on Bangumi (2 calls max: search + top character infobox).
        if (IsBangumiCircuitOpen)
            return null;

        string charSearchBody = JsonSerializer.Serialize(
            new BangumiCharacterSearchRequest(rawQuery),
            WorkshopApiRequestJsonContext.Default.BangumiCharacterSearchRequest);
        using var charSearchDoc = await SendBangumiJsonAsync(
            HttpMethod.Post,
            $"{BangumiBaseUrl}/v0/search/characters?limit=3",
            charSearchBody,
            ct).ConfigureAwait(false);

        if (charSearchDoc is null
            || !TryParseTopBangumiCharacterId(charSearchDoc.RootElement, out int charId, out string charName))
        {
            return null;
        }

        var charAliases = new List<string>(MaxAliasesPerResult);
        if (!string.IsNullOrWhiteSpace(charName))
            charAliases.Add(charName);

        if (!IsBangumiCircuitOpen && charId > 0)
        {
            using var charDetailDoc = await SendBangumiJsonAsync(
                HttpMethod.Get,
                $"{BangumiBaseUrl}/v0/characters/{charId}",
                null,
                ct).ConfigureAwait(false);

            if (charDetailDoc is not null)
                ExtractBangumiCharacterInfoboxAliases(charDetailDoc.RootElement, charAliases);
        }

        var charTerms = BuildAliasTerms(normalizedQuery, charAliases, WorkshopAliasSource.Bangumi, MaxAliasesPerResult);
        if (charTerms.Count == 0)
            return null;

        return new WorkshopAliasResolution(
            RawQuery: rawQuery,
            NormalizedQuery: normalizedQuery,
            IsExactMatch: true,
            IsWorkMatch: false,
            Source: WorkshopAliasSource.Bangumi,
            Aliases: charTerms,
            MultiSearchTerms: WorkshopAliasIndex.SelectMultiSearchTerms(rawQuery, charTerms.Select(static t => t.DisplayText)),
            MatchedWork: null,
            RelatedCharacters: []);
    }

    private async Task<WorkshopAliasResolution?> LookupViaAniListAsync(
        string rawQuery,
        string normalizedQuery,
        CancellationToken ct)
    {
        if (IsAniListCircuitOpen)
            return null;

        string payload = JsonSerializer.Serialize(
            new AniListGraphQlRequest(AniListCombinedQuery, new AniListGraphQlVariables(rawQuery)),
            WorkshopApiRequestJsonContext.Default.AniListGraphQlRequest);

        using var doc = await SendAniListGraphQlAsync(payload, ct).ConfigureAwait(false);
        if (doc is null)
            return null;

        return ParseAniListResponse(doc.RootElement, rawQuery, normalizedQuery);
    }

    private async Task<JsonDocument?> SendBangumiJsonAsync(
        HttpMethod method,
        string url,
        string? jsonBody,
        CancellationToken ct)
    {
        if (IsBangumiCircuitOpen || _disposed) return null;

        // Enforce polite >= 500ms spacing between Bangumi calls.
        if (_bangumiMinSpacing > TimeSpan.Zero)
        {
            bool paceAcquired = false;
            try
            {
                await _bangumiPaceGate.WaitAsync(ct).ConfigureAwait(false);
                paceAcquired = true;
                long nowTicks = _timeProvider.GetUtcNow().UtcTicks;
                long lastTicks = Volatile.Read(ref _lastBangumiRequestUtcTicks);
                long minTicks = _bangumiMinSpacing.Ticks;
                if (lastTicks > 0 && nowTicks - lastTicks < minTicks)
                {
                    var delay = TimeSpan.FromTicks(minTicks - (nowTicks - lastTicks));
                    await Task.Delay(delay, _timeProvider, ct).ConfigureAwait(false);
                }
                Interlocked.Exchange(ref _lastBangumiRequestUtcTicks, _timeProvider.GetUtcNow().UtcTicks);
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
            finally
            {
                if (paceAcquired)
                {
                    try { _bangumiPaceGate.Release(); }
                    catch (ObjectDisposedException) { }
                }
            }
        }

        using var req = new HttpRequestMessage(method, url);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.UserAgent.TryParseAdd(BuildUserAgent());
        if (jsonBody is not null)
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts.CancelAfter(DefaultRequestTimeout);

            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                TripBangumiCircuit(ProviderCooldownDuration);
                return null;
            }
            if (!resp.IsSuccessStatusCode)
            {
                if ((int)resp.StatusCode >= 500)
                    RecordBangumiFailure();
                return null;
            }

            Interlocked.Exchange(ref _bangumiConsecutiveFailures, 0);
            return await ReadBoundedJsonDocumentAsync(resp.Content, linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            RecordBangumiFailure();
            return null;
        }
    }

    private async Task<JsonDocument?> SendAniListGraphQlAsync(string jsonBody, CancellationToken ct)
    {
        if (IsAniListCircuitOpen) return null;

        using var req = new HttpRequestMessage(HttpMethod.Post, AniListGraphQlUrl);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.UserAgent.TryParseAdd(BuildUserAgent());
        req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts.CancelAfter(DefaultRequestTimeout);

            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token).ConfigureAwait(false);

            // Proactive AniList rate-limit header inspection.
            if (resp.Headers.TryGetValues("X-RateLimit-Remaining", out var remValues))
            {
                foreach (string v in remValues)
                {
                    if (int.TryParse(v, out int remaining) && remaining < 5)
                    {
                        TripAniListCircuit(AniListSoftCooldownDuration);
                        break;
                    }
                }
            }

            if (resp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                TripAniListCircuit(ProviderCooldownDuration);
                return null;
            }
            if (!resp.IsSuccessStatusCode)
            {
                if ((int)resp.StatusCode >= 500)
                    RecordAniListFailure();
                return null;
            }

            Interlocked.Exchange(ref _anilistConsecutiveFailures, 0);
            return await ReadBoundedJsonDocumentAsync(resp.Content, linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            RecordAniListFailure();
            return null;
        }
    }

    private sealed class PooledByteSegment : ReadOnlySequenceSegment<byte>
    {
        public byte[] RentedBuffer { get; }

        public PooledByteSegment(byte[] rentedBuffer, int length)
        {
            RentedBuffer = rentedBuffer;
            Memory = rentedBuffer.AsMemory(0, length);
        }

        public PooledByteSegment Append(byte[] rentedBuffer, int length)
        {
            var next = new PooledByteSegment(rentedBuffer, length)
            {
                RunningIndex = RunningIndex + Memory.Length
            };
            Next = next;
            return next;
        }
    }

    private static async Task<JsonDocument?> ReadBoundedJsonDocumentAsync(HttpContent content, CancellationToken ct)
    {
        if (content.Headers.ContentLength is > MaxResponseBytes)
            return null;

        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        PooledByteSegment? first = null;
        PooledByteSegment? last = null;
        byte[]? current = null;
        int currentFilled = 0;
        int total = 0;

        try
        {
            while (true)
            {
                if (current is null)
                {
                    current = ArrayPool<byte>.Shared.Rent(PooledJsonChunkSize);
                    currentFilled = 0;
                }

                int capacity = Math.Min(PooledJsonChunkSize, current.Length);
                int read = await stream.ReadAsync(current.AsMemory(currentFilled, capacity - currentFilled), ct).ConfigureAwait(false);
                if (read == 0) break;

                total += read;
                if (total > MaxResponseBytes)
                    return null;

                currentFilled += read;
                if (currentFilled == capacity)
                {
                    if (first is null)
                        first = last = new PooledByteSegment(current, currentFilled);
                    else
                        last = last!.Append(current, currentFilled);
                    current = null;
                    currentFilled = 0;
                }
            }

            if (current is not null && currentFilled > 0)
            {
                if (first is null)
                    first = last = new PooledByteSegment(current, currentFilled);
                else
                    last = last!.Append(current, currentFilled);
                current = null;
            }

            if (total == 0 || first is null || last is null)
                return null;

            var sequence = new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
            return JsonDocument.Parse(sequence);
        }
        finally
        {
            if (current is not null)
                ArrayPool<byte>.Shared.Return(current);
            for (var seg = first; seg is not null; seg = seg.Next as PooledByteSegment)
                ArrayPool<byte>.Shared.Return(seg.RentedBuffer);
        }
    }

    private bool TryGetCached(string normalizedKey, out WorkshopAliasResolution value)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_cacheGate)
        {
            if (!_cacheMap.TryGetValue(normalizedKey, out var node))
            {
                value = null!;
                return false;
            }

            if (now >= node.Value.ExpiresUtc)
            {
                _cacheLru.Remove(node);
                _cacheMap.Remove(normalizedKey);
                value = null!;
                return false;
            }

            // Touch LRU tail.
            _cacheLru.Remove(node);
            _cacheLru.AddLast(node);
            value = node.Value.Value;
            return true;
        }
    }

    private void PutCached(string normalizedKey, WorkshopAliasResolution value, TimeSpan ttl)
    {
        DateTimeOffset expires = _timeProvider.GetUtcNow().Add(ttl);
        lock (_cacheGate)
        {
            if (_cacheMap.TryGetValue(normalizedKey, out var existing))
            {
                _cacheLru.Remove(existing);
                _cacheMap.Remove(normalizedKey);
            }

            while (_cacheMap.Count >= _cacheCapacity && _cacheLru.First is { } oldest)
            {
                _cacheLru.RemoveFirst();
                _cacheMap.Remove(oldest.Value.Key);
            }

            var node = _cacheLru.AddLast(new CacheEntry(normalizedKey, value, expires));
            _cacheMap[normalizedKey] = node;
        }
    }

    private void RecordBangumiFailure()
    {
        if (Interlocked.Increment(ref _bangumiConsecutiveFailures) >= 2)
            TripBangumiCircuit(ProviderCooldownDuration);
    }

    private void TripBangumiCircuit(TimeSpan duration)
    {
        long until = _timeProvider.GetUtcNow().Add(duration).UtcTicks;
        Interlocked.Exchange(ref _bangumiCooldownUntilUtcTicks, until);
    }

    private void RecordAniListFailure()
    {
        if (Interlocked.Increment(ref _anilistConsecutiveFailures) >= 2)
            TripAniListCircuit(ProviderCooldownDuration);
    }

    private void TripAniListCircuit(TimeSpan duration)
    {
        long until = _timeProvider.GetUtcNow().Add(duration).UtcTicks;
        Interlocked.Exchange(ref _anilistCooldownUntilUtcTicks, until);
    }

    private static string BuildUserAgent()
    {
        string ver = string.IsNullOrWhiteSpace(AppIdentity.Version) ? "1.3.0" : AppIdentity.Version;
        return $"{AppIdentity.Name}/{ver} (https://github.com/cloverprof/WallArchivist)";
    }

    private static HttpClient CreateDefaultHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 2,
            AutomaticDecompression = DecompressionMethods.All,
            UseProxy = true
        };
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = DefaultRequestTimeout
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ClearCache();
        try { _concurrencyGate.Dispose(); } catch (ObjectDisposedException) { }
        try { _bangumiPaceGate.Dispose(); } catch (ObjectDisposedException) { }
        if (_ownsClient)
            _httpClient.Dispose();
    }
}
