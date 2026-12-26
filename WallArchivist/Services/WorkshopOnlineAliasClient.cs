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
internal sealed class WorkshopOnlineAliasClient : IDisposable
{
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
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException or IOException)
        {
            System.Diagnostics.Debug.WriteLine($"WorkshopOnlineAliasClient silent fallback for '{trimmed}': {ex.Message}");
            return WorkshopAliasResolution.Empty(trimmed);
        }
        finally
        {
            if (acquired) _concurrencyGate.Release();
        }
    }

    private async Task<WorkshopAliasResolution?> LookupViaBangumiWithBridgeAsync(
        string rawQuery,
        string normalizedQuery,
        CancellationToken ct)
    {
        if (IsBangumiCircuitOpen)
            return null;

        // 1. Try Subject (Anime [2] + Game [4]) search first.
        string subjectBody = JsonSerializer.Serialize(new
        {
            keyword = rawQuery,
            sort = "match",
            filter = new { type = new[] { 2, 4 } }
        });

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

        string charSearchBody = JsonSerializer.Serialize(new { keyword = rawQuery });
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

        string payload = JsonSerializer.Serialize(new
        {
            query = AniListCombinedQuery,
            variables = new { search = rawQuery }
        });

        using var doc = await SendAniListGraphQlAsync(payload, ct).ConfigureAwait(false);
        if (doc is null)
            return null;

        return ParseAniListResponse(doc.RootElement, rawQuery, normalizedQuery);
    }

    internal static WorkshopAliasResolution? ParseAniListResponse(
        JsonElement root,
        string rawQuery,
        string normalizedQuery)
    {
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return null;

        var workAliasCandidates = new List<string>(MaxAliasesPerResult);
        var workChars = new List<WorkshopWorkCharacterSummary>(MaxCharactersPerResult);
        string? workDisplay = null;
        string? workId = null;
        bool workExact = false;

        if (data.TryGetProperty("works", out var worksPage)
            && worksPage.TryGetProperty("media", out var mediaArr)
            && mediaArr.ValueKind == JsonValueKind.Array
            && mediaArr.GetArrayLength() > 0)
        {
            var topMedia = mediaArr[0];
            if (topMedia.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number)
                workId = $"anilist:{idEl.GetInt32()}";

            if (topMedia.TryGetProperty("title", out var titleObj) && titleObj.ValueKind == JsonValueKind.Object)
            {
                string? english = GetOptionalString(titleObj, "english");
                string? romaji = GetOptionalString(titleObj, "romaji");
                string? native = GetOptionalString(titleObj, "native");
                workDisplay = english ?? romaji ?? native;
                AddIfPresent(workAliasCandidates, english);
                AddIfPresent(workAliasCandidates, romaji);
                AddIfPresent(workAliasCandidates, native);
            }

            if (topMedia.TryGetProperty("synonyms", out var synArr) && synArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var syn in synArr.EnumerateArray())
                {
                    if (syn.ValueKind == JsonValueKind.String)
                        AddIfPresent(workAliasCandidates, syn.GetString());
                }
            }

            workExact = workAliasCandidates.Any(a => string.Equals(TextKey.Normalize(a), normalizedQuery, StringComparison.Ordinal));

            if (topMedia.TryGetProperty("characters", out var charsConn)
                && charsConn.TryGetProperty("edges", out var edges)
                && edges.ValueKind == JsonValueKind.Array)
            {
                var seenChars = new HashSet<string>(StringComparer.Ordinal);
                int idx = 0;
                foreach (var edge in edges.EnumerateArray())
                {
                    if (workChars.Count >= MaxCharactersPerResult) break;
                    if (!edge.TryGetProperty("node", out var node)
                        || !node.TryGetProperty("name", out var nameObj)
                        || nameObj.ValueKind != JsonValueKind.Object)
                        continue;

                    string? full = GetOptionalString(nameObj, "full");
                    string? native = GetOptionalString(nameObj, "native");
                    string? primary = full ?? native;
                    if (string.IsNullOrWhiteSpace(primary)) continue;

                    string key = TextKey.Normalize(primary);
                    if (key.Length == 0 || !seenChars.Add(key)) continue;

                    var cAliases = new List<string>(4);
                    AddIfPresent(cAliases, native);
                    AddIfPresent(cAliases, full);
                    if (nameObj.TryGetProperty("alternative", out var altArr) && altArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var alt in altArr.EnumerateArray())
                        {
                            if (alt.ValueKind == JsonValueKind.String)
                                AddIfPresent(cAliases, alt.GetString());
                        }
                    }

                    string[] dedupedCharAliases = BuildAliasTerms(key, cAliases, WorkshopAliasSource.AniList, 6)
                        .Select(static t => t.DisplayText)
                        .ToArray();

                    workChars.Add(new WorkshopWorkCharacterSummary(
                        CharacterId: $"{workId ?? "anilist"}/c{idx}",
                        DisplayName: primary,
                        Aliases: dedupedCharAliases,
                        Popularity: 500 - idx * 10,
                        Source: WorkshopAliasSource.AniList));
                    idx++;
                }
            }
        }

        // Direct character matches from the same GraphQL roundtrip.
        var charAliasCandidates = new List<string>(MaxAliasesPerResult);
        bool charExact = false;
        string? inferredWorkTitle = null;

        if (data.TryGetProperty("chars", out var charsPage)
            && charsPage.TryGetProperty("characters", out var charsArr)
            && charsArr.ValueKind == JsonValueKind.Array
            && charsArr.GetArrayLength() > 0)
        {
            var topChar = charsArr[0];
            if (topChar.TryGetProperty("name", out var nameObj) && nameObj.ValueKind == JsonValueKind.Object)
            {
                AddIfPresent(charAliasCandidates, GetOptionalString(nameObj, "full"));
                AddIfPresent(charAliasCandidates, GetOptionalString(nameObj, "native"));
                if (nameObj.TryGetProperty("alternative", out var altArr) && altArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var alt in altArr.EnumerateArray())
                    {
                        if (alt.ValueKind == JsonValueKind.String)
                            AddIfPresent(charAliasCandidates, alt.GetString());
                    }
                }
            }
            charExact = charAliasCandidates.Any(a => string.Equals(TextKey.Normalize(a), normalizedQuery, StringComparison.Ordinal));

            if (topChar.TryGetProperty("media", out var charMedia)
                && charMedia.TryGetProperty("nodes", out var mediaNodes)
                && mediaNodes.ValueKind == JsonValueKind.Array
                && mediaNodes.GetArrayLength() > 0
                && mediaNodes[0].TryGetProperty("title", out var mTitle))
            {
                inferredWorkTitle = GetOptionalString(mTitle, "english")
                    ?? GetOptionalString(mTitle, "romaji")
                    ?? GetOptionalString(mTitle, "native");
            }
        }

        bool preferCharacter = charAliasCandidates.Count > 0 && (charExact && !workExact || workAliasCandidates.Count == 0);
        if (preferCharacter)
        {
            var terms = BuildAliasTerms(normalizedQuery, charAliasCandidates, WorkshopAliasSource.AniList, MaxAliasesPerResult);
            if (terms.Count == 0) return null;

            WorkshopWorkSummary? inferredWork = !string.IsNullOrWhiteSpace(inferredWorkTitle)
                ? new WorkshopWorkSummary("anilist:inferred", inferredWorkTitle, [], 100, WorkshopAliasSource.AniList)
                : null;

            return new WorkshopAliasResolution(
                RawQuery: rawQuery,
                NormalizedQuery: normalizedQuery,
                IsExactMatch: charExact,
                IsWorkMatch: false,
                Source: WorkshopAliasSource.AniList,
                Aliases: terms,
                MultiSearchTerms: WorkshopAliasIndex.SelectMultiSearchTerms(rawQuery, terms.Select(static t => t.DisplayText)),
                MatchedWork: inferredWork,
                RelatedCharacters: []);
        }

        if (workAliasCandidates.Count > 0 || workChars.Count > 0)
        {
            var terms = BuildAliasTerms(normalizedQuery, workAliasCandidates, WorkshopAliasSource.AniList, MaxAliasesPerResult);
            if (terms.Count == 0 && workChars.Count == 0) return null;

            WorkshopWorkSummary? summary = !string.IsNullOrWhiteSpace(workDisplay)
                ? new WorkshopWorkSummary(
                    workId ?? "anilist:work",
                    workDisplay,
                    terms.Select(static t => t.DisplayText).Take(6).ToArray(),
                    500,
                    WorkshopAliasSource.AniList)
                : null;

            return new WorkshopAliasResolution(
                RawQuery: rawQuery,
                NormalizedQuery: normalizedQuery,
                IsExactMatch: workExact,
                IsWorkMatch: true,
                Source: WorkshopAliasSource.AniList,
                Aliases: terms,
                MultiSearchTerms: WorkshopAliasIndex.SelectMultiSearchTerms(rawQuery, terms.Select(static t => t.DisplayText)),
                MatchedWork: summary,
                RelatedCharacters: workChars);
        }

        return null;
    }

    private async Task<JsonDocument?> SendBangumiJsonAsync(
        HttpMethod method,
        string url,
        string? jsonBody,
        CancellationToken ct)
    {
        if (IsBangumiCircuitOpen) return null;

        // Enforce polite >= 500ms spacing between Bangumi calls.
        if (_bangumiMinSpacing > TimeSpan.Zero)
        {
            await _bangumiPaceGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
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
            finally
            {
                _bangumiPaceGate.Release();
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

    private static async Task<JsonDocument?> ReadBoundedJsonDocumentAsync(HttpContent content, CancellationToken ct)
    {
        if (content.Headers.ContentLength is > MaxResponseBytes)
            return null;

        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream(capacity: 4096);
        byte[] chunk = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            int total = 0;
            while (true)
            {
                int read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), ct).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
                if (total > MaxResponseBytes)
                    return null;
                ms.Write(chunk, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }

        if (ms.Length == 0) return null;
        ms.Position = 0;
        return await JsonDocument.ParseAsync(ms, cancellationToken: ct).ConfigureAwait(false);
    }

    private static bool TryParseTopBangumiSubject(
        JsonElement root,
        string normalizedQuery,
        out int subjectId,
        out string name,
        out string nameCn,
        out bool exactMatch)
    {
        subjectId = 0;
        name = "";
        nameCn = "";
        exactMatch = false;

        if (!root.TryGetProperty("data", out var dataArr)
            || dataArr.ValueKind != JsonValueKind.Array
            || dataArr.GetArrayLength() == 0)
            return false;

        // Prefer an exact normalized match among top 3 subjects; otherwise take the #1 ranked hit.
        JsonElement? best = null;
        foreach (var item in dataArr.EnumerateArray())
        {
            string n = GetOptionalString(item, "name") ?? "";
            string nCn = GetOptionalString(item, "name_cn") ?? "";
            bool isExact = string.Equals(TextKey.Normalize(n), normalizedQuery, StringComparison.Ordinal)
                || string.Equals(TextKey.Normalize(nCn), normalizedQuery, StringComparison.Ordinal);

            if (best is null || isExact)
            {
                best = item;
                if (isExact)
                {
                    exactMatch = true;
                    break;
                }
            }
        }

        if (best is not { } chosen) return false;
        subjectId = chosen.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt32() : 0;
        name = GetOptionalString(chosen, "name") ?? "";
        nameCn = GetOptionalString(chosen, "name_cn") ?? "";
        return subjectId > 0 || name.Length > 0 || nameCn.Length > 0;
    }

    private static void ParseBangumiSubjectCharacters(
        JsonElement root,
        int subjectId,
        List<WorkshopWorkCharacterSummary> output,
        HashSet<string> seenKeys)
    {
        if (root.ValueKind != JsonValueKind.Array) return;
        int idx = 0;
        foreach (var item in root.EnumerateArray())
        {
            if (output.Count >= MaxCharactersPerResult) break;
            string relation = GetOptionalString(item, "relation") ?? "";
            if (relation.Length > 0
                && !string.Equals(relation, "主角", StringComparison.Ordinal)
                && !string.Equals(relation, "配角", StringComparison.Ordinal))
            {
                continue;
            }

            string? name = GetOptionalString(item, "name");
            if (string.IsNullOrWhiteSpace(name)) continue;

            string key = TextKey.Normalize(name);
            if (key.Length == 0 || !seenKeys.Add(key)) continue;

            int cid = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt32() : idx;
            int pop = string.Equals(relation, "主角", StringComparison.Ordinal) ? 900 - idx * 5 : 600 - idx * 5;
            output.Add(new WorkshopWorkCharacterSummary(
                CharacterId: $"bgm:{subjectId}/{cid}",
                DisplayName: name.Trim(),
                Aliases: [],
                Popularity: pop,
                Source: WorkshopAliasSource.Bangumi));
            idx++;
        }
    }

    private static bool TryParseTopBangumiCharacterId(JsonElement root, out int charId, out string name)
    {
        charId = 0;
        name = "";
        if (!root.TryGetProperty("data", out var dataArr)
            || dataArr.ValueKind != JsonValueKind.Array
            || dataArr.GetArrayLength() == 0)
            return false;

        var first = dataArr[0];
        charId = first.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt32() : 0;
        name = GetOptionalString(first, "name") ?? "";
        return charId > 0;
    }

    internal static void ExtractBangumiCharacterInfoboxAliases(JsonElement root, List<string> target)
    {
        AddIfPresent(target, GetOptionalString(root, "name"));
        if (!root.TryGetProperty("infobox", out var infobox) || infobox.ValueKind != JsonValueKind.Array)
            return;

        foreach (var entry in infobox.EnumerateArray())
        {
            string key = GetOptionalString(entry, "key") ?? "";
            if (!entry.TryGetProperty("value", out var val)) continue;

            if (string.Equals(key, "简体中文名", StringComparison.Ordinal))
            {
                if (val.ValueKind == JsonValueKind.String)
                    AddIfPresent(target, val.GetString());
            }
            else if (string.Equals(key, "别名", StringComparison.Ordinal))
            {
                if (val.ValueKind == JsonValueKind.String)
                {
                    AddIfPresent(target, val.GetString());
                }
                else if (val.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in val.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                            AddIfPresent(target, item.GetString());
                        else if (item.ValueKind == JsonValueKind.Object)
                            AddIfPresent(target, GetOptionalString(item, "v"));
                    }
                }
            }
        }
    }

    private static List<WorkshopAliasTerm> BuildAliasTerms(
        string normalizedQuery,
        IEnumerable<string> rawCandidates,
        WorkshopAliasSource source,
        int limit)
    {
        var results = new List<WorkshopAliasTerm>(limit);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (normalizedQuery.Length > 0)
            seen.Add(normalizedQuery);

        foreach (string raw in rawCandidates)
        {
            if (results.Count >= limit) break;
            string? cleaned = WorkshopAliasIndex.CleanSearchAlias(raw);
            if (cleaned is null) continue;
            string key = TextKey.Normalize(cleaned);
            if (key.Length == 0 || !seen.Add(key)) continue;
            results.Add(new WorkshopAliasTerm(cleaned, key, source, WorkshopAliasIndex.ClassifyScript(cleaned)));
        }

        return results;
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

    private static string? GetOptionalString(JsonElement obj, string propName)
    {
        if (obj.ValueKind == JsonValueKind.Object
            && obj.TryGetProperty(propName, out var el)
            && el.ValueKind == JsonValueKind.String)
        {
            string? s = el.GetString();
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        }
        return null;
    }

    private static void AddIfPresent(List<string> target, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            target.Add(value.Trim());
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
        _concurrencyGate.Dispose();
        _bangumiPaceGate.Dispose();
        if (_ownsClient)
            _httpClient.Dispose();
    }
}
