using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static partial class WorkshopAliasChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckLazyZeroColdStartAndTrimReload(check);
        CheckOfflinePackRealAssetLookupAndZeroLohHotPath(check);
        CheckLocalRulesOverlayAndWorkToCharacterExpansion(check);
        CheckScriptDiverseMultiSearchSelection(check);
        CheckSearchV2(check);
        CheckOnlineClientSharedHttpClientAndBoundedLruTtl(check);
        CheckOnlineClientBangumiAndAniListParsingAndBridge(check);
        CheckOnlineClientRateLimitAndOversizeSafety(check);
        CheckMultiAliasCoordinatorRrfAndMetricMerge(check);
        CheckMultiAliasCoordinatorRatingAndCircuitAnd429Guards(check);
        CheckAliasUiWiringAndMemoryGateGuards(check);
        Console.WriteLine("Workshop alias index, online expansion, UI wiring & multi-alias search checks passed.");
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public FakeTimeProvider(DateTimeOffset startUtc) => _utcNow = startUtc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private sealed class MockHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;
        public int CallCount;
        public List<string> ObservedUserAgents { get; } = [];
        public List<string> RequestedUrls { get; } = [];

        public MockHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) =>
            _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref CallCount);
            lock (ObservedUserAgents)
            {
                ObservedUserAgents.Add(request.Headers.UserAgent.ToString());
                RequestedUrls.Add(request.RequestUri?.ToString() ?? "");
            }
            return _handler(request, cancellationToken);
        }
    }

    private sealed class MockBrowserGateway : IWorkshopBrowserGateway
    {
        private readonly Func<WorkshopSearchQuery, CancellationToken, Task<WorkshopBrowsePage>> _browseAsync;
        public int BrowseCallCount;
        public int MaxObservedConcurrency;
        private int _inFlight;
        public List<WorkshopSearchQuery> RecordedQueries { get; } = [];

        public MockBrowserGateway(Func<WorkshopSearchQuery, CancellationToken, Task<WorkshopBrowsePage>> browseAsync) =>
            _browseAsync = browseAsync;

        public WorkshopGatewayCapabilities Capabilities => new();

        public async Task<WorkshopBrowsePage> BrowseAsync(WorkshopSearchQuery query, CancellationToken ct)
        {
            Interlocked.Increment(ref BrowseCallCount);
            int cur = Interlocked.Increment(ref _inFlight);
            while (true)
            {
                int prev = Volatile.Read(ref MaxObservedConcurrency);
                if (cur <= prev || Interlocked.CompareExchange(ref MaxObservedConcurrency, cur, prev) == prev)
                    break;
            }
            lock (RecordedQueries) RecordedQueries.Add(query);
            try
            {
                return await _browseAsync(query, ct).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        public Task<WorkshopBrowsePage> BrowseCollectionsAsync(WorkshopSearchQuery query, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<WorkshopBrowsePage> GetCollectionChildrenAsync(ulong collectionId, uint page, WallpaperRatingFilter ratingFilter, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<WorkshopBrowsePage> GetAuthorPublishedAsync(ulong authorSteamId, WorkshopSearchQuery query, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<WorkshopBrowseItem?> GetItemDetailAsync(ulong workshopId, bool includeAdditionalPreviews, bool includeLongDescription, bool includeChildren, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<IReadOnlyDictionary<ulong, WorkshopDownloadStatus>> GetDownloadStatusesAsync(IReadOnlyList<ulong> ids, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<WorkshopSubscribeResult> SubscribeChunkedAsync(IReadOnlyList<ulong> ids, bool expandCollections, bool triggerDownload, int chunkSize, IProgress<int>? progress, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<WorkshopUnsubscribeResult> UnsubscribeAsync(IReadOnlyList<ulong> ids, IProgress<int>? progress, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>> BatchSearchGroupedAsync(IReadOnlyList<string> queries, int maxPerQuery, WorkshopSearchSort sort, string? requiredTypeTag, WallpaperRatingFilter ratingFilter, IProgress<string>? progress, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<WorkshopSearchPage> SearchAsync(string query, WorkshopSearchSort sort, string? requiredTypeTag, WallpaperRatingFilter ratingFilter, uint page, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<WorkshopDetailsLookupResult> QueryByIdsAsync(IReadOnlyList<ulong> ids, bool expandCollections, IProgress<string>? progress, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] encodedBytes, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<WorkshopSubscribeResult> SubscribeAsync(IReadOnlyList<ulong> ids, bool expandCollections, bool triggerDownload, IProgress<int>? progress, CancellationToken ct) =>
            throw new NotImplementedException();
        public bool IsLocallyInstalled(ulong workshopId) => false;
        public string? GetCachedAuthorName(ulong ownerSteamId) => null;
    }

    private static MemoryStream BuildCompressedPackStream(string json)
    {
        var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(json);
            gz.Write(utf8, 0, utf8.Length);
        }
        ms.Position = 0;
        return ms;
    }

    private static WorkshopBrowseItem MakeItem(
        ulong id,
        string title,
        ulong subs = 100,
        ulong favs = 50,
        float score = 0.9f,
        uint votesUp = 100,
        uint createdUnix = 1_700_000_000,
        uint updatedUnix = 1_700_000_100,
        WallpaperContentRating rating = WallpaperContentRating.Everyone,
        string previewUrl = "https://steamusercontent.example/preview.jpg",
        string? creator = "Author",
        string[]? tags = null)
    {
        var remote = new WorkshopRemoteItem(
            Id: id,
            Title: title,
            CleanDescription: "desc",
            OwnerSteamId: 76561198000000000UL + id,
            CreatedUnix: createdUnix,
            UpdatedUnix: updatedUnix,
            FileSizeBytes: 1024,
            VotesUp: votesUp,
            VotesDown: 5,
            Score: score,
            Subscriptions: subs,
            Favorites: favs,
            Tags: tags ?? ["Anime"],
            PreviewUrl: previewUrl,
            Rating: rating,
            WallpaperType: "Scene",
            Resolution: "1920 x 1080",
            SourceHint: "test",
            IsSubscribedOnSteam: false,
            IsInstalledOnSteam: false)
        {
            CreatorName = creator
        };
        return WorkshopBrowseItem.FromRemoteItem(remote);
    }

    private static void CheckLazyZeroColdStartAndTrimReload(Action<bool, string> check)
    {
        // Verify process-wide Shared singleton is strictly Lazy<T> and not instantiated at cold startup.
        check(!WorkshopAliasIndex.IsSharedCreated,
            "AliasIndex Lazy: WorkshopAliasIndex.Shared is not eagerly constructed during startup");

        int streamOpens = 0;
        const string samplePack = """
        {
          "v": 1,
          "w": [
            { "id": "sousou_no_frieren", "n": "葬送的芙莉莲", "a": ["Frieren: Beyond Journey's End", "葬送のフリーレン", "Sousou no Frieren"], "p": 95000 }
          ],
          "c": [
            { "w": "sousou_no_frieren", "n": "芙莉莲", "a": ["Frieren", "フリーレン"], "p": 82000 },
            { "w": "sousou_no_frieren", "n": "菲伦", "a": ["Fern", "フェルン"], "p": 54000 }
          ]
        }
        """;

        var index = new WorkshopAliasIndex(
            customPackStreamFactory: () =>
            {
                streamOpens++;
                return BuildCompressedPackStream(samplePack);
            });

        check(!index.IsOfflinePackLoaded && streamOpens == 0,
            "AliasIndex Lazy: Constructor performs zero I/O and leaves offline pack unloaded");

        // Workshop URL/ID input short-circuits before touching the offline pack.
        var urlRes = index.Resolve("https://steamcommunity.com/sharedfiles/filedetails/?id=3123456789");
        check(!urlRes.HasSuggestions && !index.IsOfflinePackLoaded && streamOpens == 0,
            "AliasIndex Lazy: Pasted Workshop URLs short-circuit with zero pack load");

        var res = index.Resolve("葬送的芙莉蓮"); // Traditional Chinese input folds via TextKey.Normalize
        check(index.IsOfflinePackLoaded && streamOpens == 1 && res.IsExactMatch && res.IsWorkMatch,
            "AliasIndex Lazy: First real search lazily loads pack and resolves Traditional Chinese work name");
        check(res.RelatedCharacters.Count == 2
            && res.RelatedCharacters[0].DisplayName == "芙莉莲"
            && res.RelatedCharacters[1].DisplayName == "菲伦",
            "AliasIndex Work->Char: Related characters are ordered by popularity descending");

        index.TrimMemory(releaseOfflinePack: true);
        check(!index.IsOfflinePackLoaded,
            "AliasIndex TrimMemory: releaseOfflinePack evicts compiled offline pack cleanly");

        var afterReload = index.Resolve("フリーレン");
        check(index.IsOfflinePackLoaded && streamOpens == 2
            && afterReload.IsExactMatch
            && afterReload.Aliases.Any(a => a.DisplayText == "芙莉莲")
            && afterReload.Aliases.Any(a => a.DisplayText == "Frieren"),
            "AliasIndex Reload: Reloads transparently after TrimMemory and resolves JP Kana -> CN/EN");
    }

    private static void CheckOfflinePackRealAssetLookupAndZeroLohHotPath(Action<bool, string> check)
    {
        string packPath = Path.Combine(AppContext.BaseDirectory, "Assets", "WorkshopAliasPack.json.gz");
        check(File.Exists(packPath), $"AliasPack Asset: Bundled pack exists at {packPath}");
        if (!File.Exists(packPath)) return;

        long fileBytes = new FileInfo(packPath).Length;
        check(fileBytes is > 50_000 and < 500_000,
            $"AliasPack Asset: Compressed size ({fileBytes:N0} B) stays cleanly within compact desktop budget");

        var index = new WorkshopAliasIndex(packFilePath: packPath);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long heapBefore = GC.GetTotalMemory(forceFullCollection: true);

        var frierenWork = index.Resolve("葬送的芙莉莲");
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long heapAfter = GC.GetTotalMemory(forceFullCollection: true);
        long residentBytes = Math.Max(0, heapAfter - heapBefore);
        GC.KeepAlive(index);

        check(index.OfflineWorkCount >= 1000 && index.OfflineCharacterCount >= 4000,
            $"AliasPack Asset: Stream-loaded {index.OfflineWorkCount:N0} works and {index.OfflineCharacterCount:N0} characters (resident ~{residentBytes / 1024.0:F0} KB)");
        Console.WriteLine($"  [AliasPack] Resident heap: {residentBytes / (1024.0 * 1024.0):F2} MB ({residentBytes:N0} B) for {index.OfflineWorkCount:N0} works / {index.OfflineCharacterCount:N0} chars");
        check(residentBytes < 4L * 1024 * 1024,
            $"AliasPack MemoryGate §4A: Compact PostingIndex resident heap ({residentBytes / (1024.0 * 1024.0):F2} MB) stays strictly under 4.0 MB");
        check(frierenWork.IsExactMatch && frierenWork.IsWorkMatch
            && frierenWork.Aliases.Any(a => a.Script == WorkshopAliasScript.Latin)
            && frierenWork.Aliases.Any(a => a.Script == WorkshopAliasScript.Kana)
            && frierenWork.RelatedCharacters.Count >= 5,
            "AliasPack Real Lookup: 葬送的芙莉莲 resolves CN/EN/JP aliases + linked characters");

        var genshin = index.Resolve("原神");
        check(genshin.IsExactMatch && genshin.IsWorkMatch
            && genshin.Aliases.Any(a => a.DisplayText.Contains("Genshin", StringComparison.OrdinalIgnoreCase))
            && genshin.RelatedCharacters.Count >= 10,
            "AliasPack Real Lookup: 原神 resolves Genshin Impact + popular characters");

        var twoB = index.Resolve("2B");
        check(twoB.IsExactMatch && twoB.Aliases.Any(a => a.DisplayText.Contains("Yorha", StringComparison.OrdinalIgnoreCase)),
            "AliasPack Real Lookup: Whitelisted short nickname 2B resolves YoRHa alias");

        // Measure per-lookup allocation budget on warm index to guard G5-LOH (< 85 KB per lookup).
        _ = index.Resolve("鸣潮");
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10; i++)
        {
            _ = index.Resolve("葬送的芙莉莲");
            _ = index.Resolve("雷电将军");
            _ = index.Resolve("原神");
        }
        long avgAllocPerLookup = (GC.GetAllocatedBytesForCurrentThread() - allocBefore) / 30;
        check(avgAllocPerLookup < 24_000,
            $"AliasPack G5-LOH: Average warm lookup allocates only {avgAllocPerLookup:N0} B (< 24 KB, strictly zero LOH)");
    }

    private static void CheckLocalRulesOverlayAndWorkToCharacterExpansion(Action<bool, string> check)
    {
        const string localJson = """
        {
          "version": 1,
          "works": [
            {
              "id": "genshin",
              "name": "原神",
              "aliases": ["Genshin Impact", "原"],
              "characters": [
                { "id": "raiden", "name": "雷电将军", "aliases": ["Raiden Shogun", "雷電将軍", "阿影", "影宝"] },
                { "id": "furina", "name": "芙宁娜", "aliases": ["Furina", "フリーナ"] }
              ]
            }
          ]
        }
        """;
        const string offlineJson = """
        {
          "v": 1,
          "w": [
            { "id": "genshin_impact", "n": "原神", "a": ["Genshin Impact", "原神インパクト"], "p": 300000 }
          ],
          "c": [
            { "w": "genshin_impact", "n": "甘雨", "a": ["Ganyu", "甘雨(原神)"], "p": 45000 },
            { "w": "genshin_impact", "n": "雷电将军", "a": ["Raiden Shogun", "Baal"], "p": 40000 }
          ]
        }
        """;

        var rules = ClassificationRules.Parse(localJson);
        var index = new WorkshopAliasIndex(
            localRulesProvider: () => rules,
            customPackStreamFactory: () => BuildCompressedPackStream(offlineJson));

        // Traditional Chinese character query matches local nickname + offline alias merged cleanly.
        var raiden = index.Resolve("雷電將軍");
        check(raiden.IsExactMatch && raiden.Source == WorkshopAliasSource.Merged
            && raiden.Aliases.Any(a => a.DisplayText == "Raiden Shogun")
            && raiden.Aliases.Any(a => a.DisplayText == "阿影")
            && raiden.Aliases.Any(a => a.DisplayText == "Baal"),
            "AliasIndex Overlay: Merges local curated nicknames with offline pack aliases on Traditional Chinese query");

        // Work query surfaces local curated characters FIRST, then merges offline pack characters without duplicates.
        var genshin = index.Resolve("原神");
        check(genshin.IsWorkMatch
            && genshin.RelatedCharacters.Count == 3
            && genshin.RelatedCharacters[0].DisplayName == "雷电将军"
            && genshin.RelatedCharacters[1].DisplayName == "芙宁娜"
            && genshin.RelatedCharacters[2].DisplayName == "甘雨"
            && genshin.Aliases.Any(a => a.DisplayText == "原神インパクト"),
            "AliasIndex Work->Char Overlay: Local characters rank first and deduplicate cleanly against offline pack");
    }

    private static void CheckScriptDiverseMultiSearchSelection(Action<bool, string> check)
    {
        var terms = WorkshopAliasIndex.SelectMultiSearchTerms(
            "芙莉莲",
            ["芙莉莲R18", "4K壁纸", "frieren_(sousou_no_frieren)", "フリーレン", "葬送的芙莉莲", "a", "Frieren"],
            maxTerms: 3);

        check(terms.Length == 3
            && terms[0] == "芙莉莲"
            && string.Equals(terms[1], "frieren", StringComparison.OrdinalIgnoreCase)
            && terms[2] == "フリーレン",
            $"SelectMultiSearchTerms: Picks script-diverse [CN, Latin, Kana] while stripping noisy/paren tokens ({string.Join(" | ", terms)})");

        var capCheck = WorkshopAliasIndex.SelectMultiSearchTerms(
            "2B",
            ["YoRHa No.2 Type B", "2B小姐姐", "トゥービー", "NieR 2B", "Extra 5", "Extra 6"],
            maxTerms: 10);
        check(capCheck.Length == WorkshopMultiAliasSearchCoordinator.MaxParallelAliases,
            "SelectMultiSearchTerms: Hard-caps fan-out terms at MaxParallelAliases (4)");
    }

    private static void CheckOnlineClientSharedHttpClientAndBoundedLruTtl(Action<bool, string> check)
    {
        // Verify shared static Lazy<HttpClient> reuse across open/close cycles (matches W46 check pattern).
        var httpField = typeof(WorkshopOnlineAliasClient).GetField("_httpClient", BindingFlags.Instance | BindingFlags.NonPublic);
        var ownsField = typeof(WorkshopOnlineAliasClient).GetField("_ownsClient", BindingFlags.Instance | BindingFlags.NonPublic);
        check(httpField is not null && ownsField is not null,
            "OnlineAliasClient HttpClient: Located _httpClient and _ownsClient fields");
        if (httpField is null || ownsField is null) return;

        object? firstClient;
        bool firstOwns;
        using (var c1 = new WorkshopOnlineAliasClient())
        {
            firstClient = httpField.GetValue(c1);
            firstOwns = (bool)ownsField.GetValue(c1)!;
        }
        object? secondClient;
        using (var c2 = new WorkshopOnlineAliasClient())
        {
            secondClient = httpField.GetValue(c2);
        }
        check(!firstOwns && firstClient is not null && ReferenceEquals(firstClient, secondClient),
            "OnlineAliasClient HttpClient: Reuses shared static Lazy<HttpClient> across instances without disposing it");

        // Verify bounded LRU eviction + TTL expiry + ClearCache().
        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 12, 26, 8, 0, 0, TimeSpan.Zero));
        var mockHandler = new MockHttpHandler((req, _) =>
        {
            string body = """
            {
              "data": {
                "works": { "media": [] },
                "chars": {
                  "characters": [
                    { "id": 1, "name": { "full": "Test Character", "native": "テスト", "alternative": ["TestChar"] } }
                  ]
                }
              }
            }
            """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        });

        using var httpClient = new HttpClient(mockHandler);
        using var client = new WorkshopOnlineAliasClient(
            httpClientOverride: httpClient,
            timeProvider: fakeTime,
            cacheCapacity: 3,
            positiveTtl: TimeSpan.FromMinutes(10),
            negativeTtl: TimeSpan.FromMinutes(2),
            bangumiMinSpacing: TimeSpan.Zero);

        _ = client.LookupAsync("alpha").GetAwaiter().GetResult();
        _ = client.LookupAsync("bravo").GetAwaiter().GetResult();
        _ = client.LookupAsync("charlie").GetAwaiter().GetResult();
        int callsAfter3 = mockHandler.CallCount;
        // Touch "alpha" so "bravo" becomes LRU oldest
        _ = client.LookupAsync("alpha").GetAwaiter().GetResult();
        check(mockHandler.CallCount == callsAfter3 && client.CachedCount == 3,
            "OnlineAliasClient Cache: Cache hit avoids HTTP request and stays at capacity 3");

        // Overflow insert evicts "bravo", keeping capacity strictly bounded <= 3
        _ = client.LookupAsync("delta").GetAwaiter().GetResult();
        check(client.CachedCount == 3,
            "OnlineAliasClient Cache: Overflow insert strictly enforces Count <= Capacity");

        // Advance past TTL -> next lookup re-fetches
        fakeTime.Advance(TimeSpan.FromMinutes(11));
        int callsBeforeExpiry = mockHandler.CallCount;
        _ = client.LookupAsync("alpha").GetAwaiter().GetResult();
        check(mockHandler.CallCount == callsBeforeExpiry + 1,
            "OnlineAliasClient Cache: Entries expire cleanly after TTL");

        client.ClearCache();
        check(client.CachedCount == 0,
            "OnlineAliasClient Cache: ClearCache() empties all cached entries");

        // Capacity cap check (> 256 clamps to 256)
        using var capped = new WorkshopOnlineAliasClient(httpClientOverride: httpClient, cacheCapacity: 999);
        check(capped.CacheCapacity == WorkshopOnlineAliasClient.MaxCacheCapacity,
            "OnlineAliasClient Cache: Capacity is hard-capped at 256");
    }

    private static void CheckOnlineClientBangumiAndAniListParsingAndBridge(Action<bool, string> check)
    {
        var mockHandler = new MockHttpHandler((req, _) =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("/v0/search/subjects"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                    { "data": [ { "id": 400602, "name": "葬送のフリーレン", "name_cn": "葬送的芙莉莲" } ] }
                    """, Encoding.UTF8, "application/json")
                });
            }
            if (url.Contains("/v0/subjects/400602/characters"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                    [
                      { "id": 1001, "name": "フリーレン", "relation": "主角" },
                      { "id": 1002, "name": "フェルン", "relation": "主角" },
                      { "id": 1003, "name": "客串路人", "relation": "客串" }
                    ]
                    """, Encoding.UTF8, "application/json")
                });
            }
            if (url.Contains("graphql.anilist.co"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                    {
                      "data": {
                        "works": {
                          "media": [
                            {
                              "id": 154587,
                              "title": { "romaji": "Sousou no Frieren", "english": "Frieren: Beyond Journey's End", "native": "葬送のフリーレン" },
                              "synonyms": ["Frieren"],
                              "characters": {
                                "edges": [
                                  { "role": "MAIN", "node": { "name": { "full": "Frieren", "native": "フリーレン", "alternative": ["芙莉莲"] } } },
                                  { "role": "MAIN", "node": { "name": { "full": "Stark", "native": "シュタルク", "alternative": [] } } }
                                ]
                              }
                            }
                          ]
                        },
                        "chars": { "characters": [] }
                      }
                    }
                    """, Encoding.UTF8, "application/json")
                });
            }
            if (url.Contains("/v0/search/characters"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{ "data": [ { "id": 777, "name": "雷電将軍" } ] }""", Encoding.UTF8, "application/json")
                });
            }
            if (url.Contains("/v0/characters/777"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                    {
                      "id": 777,
                      "name": "雷電将軍",
                      "infobox": [
                        { "key": "简体中文名", "value": "雷电将军" },
                        { "key": "别名", "value": [ { "k": "英文名", "v": "Raiden Shogun" }, { "v": "巴尔泽布" } ] }
                      ]
                    }
                    """, Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var httpClient = new HttpClient(mockHandler);
        using var client = new WorkshopOnlineAliasClient(
            httpClientOverride: httpClient,
            bangumiMinSpacing: TimeSpan.Zero);

        // CJK Work query triggers Bangumi Subject -> Characters -> 1-Shot AniList Bridge (3 HTTP calls total, NOT 12!)
        var bridged = client.LookupAsync("葬送的芙莉莲").GetAwaiter().GetResult();
        check(bridged.IsWorkMatch
            && bridged.Source == WorkshopAliasSource.Merged
            && bridged.Aliases.Any(a => a.DisplayText == "葬送のフリーレン")
            && bridged.Aliases.Any(a => a.DisplayText.Contains("Frieren", StringComparison.OrdinalIgnoreCase))
            && bridged.RelatedCharacters.Any(c => c.DisplayName == "フリーレン")
            && bridged.RelatedCharacters.Any(c => c.DisplayName == "Stark")
            && !bridged.RelatedCharacters.Any(c => c.DisplayName == "客串路人")
            && mockHandler.CallCount == 3,
            "OnlineAliasClient Bridge: Bangumi CJK work + 1-shot AniList bridge resolves cross-script aliases & characters in 3 calls");
        check(mockHandler.ObservedUserAgents.All(ua => ua.Contains("WallArchivist/", StringComparison.Ordinal)),
            "OnlineAliasClient UA: Sends mandatory WallArchivist User-Agent header on every request");

        // Test Bangumi character infobox parsing (subject search returns empty -> character search + infobox).
        var charHandler = new MockHttpHandler((req, _) =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("/v0/search/subjects"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":[]}""", Encoding.UTF8, "application/json") });
            if (url.Contains("/v0/search/characters"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":[{"id":777,"name":"雷電将軍"}]}""", Encoding.UTF8, "application/json") });
            if (url.Contains("/v0/characters/777"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                    {
                      "id": 777,
                      "name": "雷電将軍",
                      "infobox": [
                        { "key": "简体中文名", "value": "雷电将军" },
                        { "key": "别名", "value": [ { "k": "EN", "v": "Raiden Shogun" }, { "v": "影宝" } ] }
                      ]
                    }
                    """, Encoding.UTF8, "application/json")
                });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        using var charHttp = new HttpClient(charHandler);
        using var charClient = new WorkshopOnlineAliasClient(httpClientOverride: charHttp, bangumiMinSpacing: TimeSpan.Zero);
        var charRes = charClient.LookupAsync("雷电将军").GetAwaiter().GetResult();
        check(!charRes.IsWorkMatch && charRes.Source == WorkshopAliasSource.Bangumi
            && charRes.Aliases.Any(a => a.DisplayText == "Raiden Shogun")
            && charRes.Aliases.Any(a => a.DisplayText == "影宝"),
            "OnlineAliasClient Bangumi Infobox: Extracts 简体中文名 and 别名 array entries cleanly");
    }

    private static void CheckOnlineClientRateLimitAndOversizeSafety(Action<bool, string> check)
    {
        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 12, 26, 9, 0, 0, TimeSpan.Zero));
        var rateLimitHandler = new MockHttpHandler((req, _) =>
        {
            if (req.RequestUri!.Host.Contains("anilist"))
            {
                var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                return Task.FromResult(resp);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
        });
        using var rlHttp = new HttpClient(rateLimitHandler);
        using var rlClient = new WorkshopOnlineAliasClient(httpClientOverride: rlHttp, timeProvider: fakeTime, bangumiMinSpacing: TimeSpan.Zero);

        var r1 = rlClient.LookupAsync("Frieren").GetAwaiter().GetResult();
        check(!r1.HasSuggestions && rlClient.IsAniListCircuitOpen,
            "OnlineAliasClient 429: Silently absorbs HTTP 429 and opens AniList circuit breaker");

        int callsAfter429 = rateLimitHandler.CallCount;
        _ = rlClient.LookupAsync("Fern").GetAwaiter().GetResult();
        check(rateLimitHandler.CallCount == callsAfter429,
            "OnlineAliasClient Circuit: Skips AniList network calls while cooldown is active");

        // Advance past 60s cooldown -> circuit closes cleanly.
        fakeTime.Advance(TimeSpan.FromSeconds(65));
        check(!rlClient.IsAniListCircuitOpen,
            "OnlineAliasClient Circuit: Cooldown expires after 60s");

        // Oversize (> 256 KB) payload is safely rejected without throwing.
        var hugeHandler = new MockHttpHandler((_, _) =>
        {
            string huge = new string('a', WorkshopOnlineAliasClient.MaxResponseBytes + 1024);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(huge, Encoding.UTF8, "application/json")
            });
        });
        using var hugeHttp = new HttpClient(hugeHandler);
        using var hugeClient = new WorkshopOnlineAliasClient(httpClientOverride: hugeHttp, bangumiMinSpacing: TimeSpan.Zero);
        var hugeRes = hugeClient.LookupAsync("OversizeTest").GetAwaiter().GetResult();
        check(!hugeRes.HasSuggestions,
            "OnlineAliasClient Payload Cap: Rejects >256 KB rogue responses silently");

        // Large valid multi-chunk JSON (~140 KB, >85 KB LOH threshold) parses cleanly via pooled SOH ReadOnlySequence<byte>.
        var padding = new string('x', 135 * 1024);
        string largeValidJson = $$"""
        {
          "data": {
            "works": {
              "media": [
                {
                  "id": 999,
                  "title": { "romaji": "ChunkedWork", "english": "Chunked Work", "native": "チャンク作品" },
                  "synonyms": ["{{padding}}"],
                  "characters": { "edges": [] }
                }
              ]
            },
            "chars": { "characters": [] }
          }
        }
        """;
        var largeHandler = new MockHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(largeValidJson, Encoding.UTF8, "application/json")
        }));
        using var largeHttp = new HttpClient(largeHandler);
        using var largeClient = new WorkshopOnlineAliasClient(httpClientOverride: largeHttp, bangumiMinSpacing: TimeSpan.Zero);
        var largeRes = largeClient.LookupAsync("ChunkedWork").GetAwaiter().GetResult();
        check(largeRes.IsWorkMatch && largeRes.Aliases.Any(a => a.DisplayText == "チャンク作品"),
            "OnlineAliasClient PooledSequence: Parses >85 KB multi-segment JSON cleanly via SOH ArrayPool segments");

        // Concurrent Dispose() while LookupAsync is in-flight absorbs ObjectDisposedException cleanly.
        var inFlightGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResp = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeHandler = new MockHttpHandler(async (_, ct) =>
        {
            inFlightGate.TrySetResult(true);
            await releaseResp.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        });
        using var disposeHttp = new HttpClient(disposeHandler);
        var racingClient = new WorkshopOnlineAliasClient(httpClientOverride: disposeHttp, bangumiMinSpacing: TimeSpan.Zero);
        var racingTask = racingClient.LookupAsync("RaceQuery");
        inFlightGate.Task.Wait(TimeSpan.FromSeconds(2));
        racingClient.Dispose();
        releaseResp.TrySetResult(true);
        var raceResult = racingTask.GetAwaiter().GetResult();
        check(!raceResult.HasSuggestions,
            "OnlineAliasClient DisposeSafety: Concurrent Dispose() during in-flight LookupAsync completes without ObjectDisposedException");
    }

    private static void CheckMultiAliasCoordinatorRrfAndMetricMerge(Action<bool, string> check)
    {
        var pagesByTerm = new Dictionary<string, WorkshopBrowsePage>(StringComparer.OrdinalIgnoreCase)
        {
            ["芙莉莲"] = new WorkshopBrowsePage(
                Items:
                [
                    MakeItem(101, "Frieren Shared", subs: 500, favs: 200, score: 0.92f, createdUnix: 100, updatedUnix: 300, previewUrl: "", creator: null, tags: ["Anime"]),
                    MakeItem(102, "CN Only Top", subs: 9000, favs: 100, score: 0.99f, createdUnix: 300, updatedUnix: 100)
                ],
                TotalMatching: 80,
                Page: 1,
                PageSize: 30,
                NextCursor: "cur-cn-2",
                BackendSource: WorkshopSearchBackend.HttpSsr),
            ["Frieren"] = new WorkshopBrowsePage(
                Items:
                [
                    MakeItem(101, "Frieren Shared Hydrated", subs: 500, favs: 200, score: 0.92f, createdUnix: 100, updatedUnix: 300, previewUrl: "https://cdn/101.jpg", creator: "RichAuthor", tags: ["Anime", "4K", "Scene"]),
                    MakeItem(103, "EN Only Top", subs: 3000, favs: 9000, score: 0.85f, createdUnix: 200, updatedUnix: 500)
                ],
                TotalMatching: 120,
                Page: 1,
                PageSize: 30,
                NextCursor: "cur-en-2",
                BackendSource: WorkshopSearchBackend.HttpSsr),
            ["フリーレン"] = new WorkshopBrowsePage(
                Items:
                [
                    MakeItem(101, "Frieren Shared JP", subs: 500, favs: 200, score: 0.92f, createdUnix: 100, updatedUnix: 300),
                    MakeItem(104, "JP Only", subs: 1000, favs: 400, score: 0.95f, createdUnix: 500, updatedUnix: 200)
                ],
                TotalMatching: 40,
                Page: 1,
                PageSize: 30,
                BackendSource: WorkshopSearchBackend.HttpSsr)
        };

        var gateway = new MockBrowserGateway((q, _) =>
            Task.FromResult(pagesByTerm.TryGetValue(q.SearchText, out var p)
                ? p
                : new WorkshopBrowsePage([], 0, q.NormalizedPage, 30, BackendSource: WorkshopSearchBackend.HttpSsr)));

        var coordinator = new WorkshopMultiAliasSearchCoordinator(
            gateway,
            isHttpRateLimited: () => false,
            isHttpCircuitOpen: () => false);

        // 1. Relevance RRF: item 101 appears in all 3 aliases -> ranks #1, keeps richer hydrated record, records all 3 matched aliases.
        //    Item 102 (primary query weight 1.2) outranks item 103 & 104 (alias weight 1.0) at equal rank #2.
        var relResult = coordinator.SearchAsync(
            new WorkshopSearchQuery { SearchText = "芙莉莲", Sort = WorkshopBrowseSort.Relevance, Page = 1 },
            ["芙莉莲", "Frieren", "フリーレン", "Extra4", "Extra5"], // 5th term must be capped at 4
            cursorsByAlias: new Dictionary<string, string> { ["Frieren"] = "cur-en-1" }).GetAwaiter().GetResult();

        check(relResult.ExecutedTerms.Count == 4,
            "MultiAlias Fan-Out: Hard-caps executed terms to MaxParallelAliases (4)");
        check(relResult.Page.Items.Count == 4
            && relResult.Page.Items[0].Id == 101
            && relResult.Page.Items[0].CreatorName == "RichAuthor"
            && relResult.Page.Items[1].Id == 102
            && relResult.MatchedAliasesByItemId[101].Length == 3,
            "MultiAlias RRF: Deduplicates by ID, keeps richer record, ranks multi-alias hit #1 and primary query #2");
        check(relResult.NextCursorsByAlias is not null
            && relResult.NextCursorsByAlias["芙莉莲"] == "cur-cn-2"
            && relResult.NextCursorsByAlias["Frieren"] == "cur-en-2"
            && gateway.RecordedQueries.Any(q => q.SearchText == "Frieren" && q.Cursor == "cur-en-1"),
            "MultiAlias Cursors: Forwards per-alias cursor and collects NextCursorsByAlias");

        // 2. Metric sorts: MostSubscribed, MostFavorited, TopRated, MostRecent, LastUpdated
        var subRes = coordinator.SearchAsync(
            new WorkshopSearchQuery { SearchText = "芙莉莲", Sort = WorkshopBrowseSort.MostSubscribed },
            ["芙莉莲", "Frieren", "フリーレン"]).GetAwaiter().GetResult();
        check(subRes.Page.Items[0].Id == 102 && subRes.Page.Items[1].Id == 103,
            "MultiAlias Sort: MostSubscribed orders by Subscriptions descending");

        var favRes = coordinator.SearchAsync(
            new WorkshopSearchQuery { SearchText = "芙莉莲", Sort = WorkshopBrowseSort.MostFavorited },
            ["芙莉莲", "Frieren", "フリーレン"]).GetAwaiter().GetResult();
        check(favRes.Page.Items[0].Id == 103,
            "MultiAlias Sort: MostFavorited orders by Favorites descending");

        var ratedRes = coordinator.SearchAsync(
            new WorkshopSearchQuery { SearchText = "芙莉莲", Sort = WorkshopBrowseSort.TopRated },
            ["芙莉莲", "Frieren", "フリーレン"]).GetAwaiter().GetResult();
        check(ratedRes.Page.Items[0].Id == 102 && ratedRes.Page.Items[1].Id == 104,
            "MultiAlias Sort: TopRated orders by Score descending");

        var recentRes = coordinator.SearchAsync(
            new WorkshopSearchQuery { SearchText = "芙莉莲", Sort = WorkshopBrowseSort.MostRecent },
            ["芙莉莲", "Frieren", "フリーレン"]).GetAwaiter().GetResult();
        check(recentRes.Page.Items[0].Id == 104,
            "MultiAlias Sort: MostRecent orders by CreatedUnix descending");

        var updatedRes = coordinator.SearchAsync(
            new WorkshopSearchQuery { SearchText = "芙莉莲", Sort = WorkshopBrowseSort.LastUpdated },
            ["芙莉莲", "Frieren", "フリーレン"]).GetAwaiter().GetResult();
        check(updatedRes.Page.Items[0].Id == 103,
            "MultiAlias Sort: LastUpdated orders by UpdatedUnix descending");
    }

    private static void CheckMultiAliasCoordinatorRatingAndCircuitAnd429Guards(Action<bool, string> check)
    {
        // 1. G-only cold-start RatingFilter enforcement (never leak Mature/Questionable items)
        var ratingGateway = new MockBrowserGateway((q, _) => Task.FromResult(new WorkshopBrowsePage(
            Items:
            [
                MakeItem(201, "Safe Item", rating: WallpaperContentRating.Everyone),
                MakeItem(202, "Mature Leak", rating: WallpaperContentRating.Mature),
                MakeItem(203, "Questionable Leak", rating: WallpaperContentRating.Questionable)
            ],
            TotalMatching: 3,
            Page: 1,
            PageSize: 30,
            BackendSource: WorkshopSearchBackend.HttpSsr)));
        var ratingCoord = new WorkshopMultiAliasSearchCoordinator(ratingGateway, () => false, () => false);
        var safeOnly = ratingCoord.SearchAsync(
            new WorkshopSearchQuery { SearchText = "芙莉莲", RatingFilter = WallpaperRatingFilter.Everyone },
            ["芙莉莲", "Frieren"]).GetAwaiter().GetResult();
        check(safeOnly.Page.Items.Count == 1 && safeOnly.Page.Items[0].Id == 201,
            "MultiAlias Safety: Enforces WallpaperRatingFilter on merged items with zero Mature/Questionable leak");

        // 2. Partial failure resilience (1 of 3 sub-queries fails with transient error -> returns surviving 2)
        var partialGateway = new MockBrowserGateway((q, _) =>
        {
            if (q.SearchText == "Frieren")
                return Task.FromException<WorkshopBrowsePage>(new HttpRequestException("Transient 503"));
            return Task.FromResult(new WorkshopBrowsePage(
                Items: [MakeItem(q.SearchText == "芙莉莲" ? 301UL : 302UL, q.SearchText)],
                TotalMatching: 1,
                Page: 1,
                PageSize: 30,
                BackendSource: WorkshopSearchBackend.HttpSsr));
        });
        var partialCoord = new WorkshopMultiAliasSearchCoordinator(partialGateway, () => false, () => false);
        var partialRes = partialCoord.SearchAsync(
            new WorkshopSearchQuery { SearchText = "芙莉莲" },
            ["芙莉莲", "Frieren", "フリーレン"]).GetAwaiter().GetResult();
        check(partialRes.Page.Items.Count == 2
            && partialRes.FailedTerms.Count == 1
            && partialRes.FailedTerms[0] == "Frieren"
            && !string.IsNullOrWhiteSpace(partialRes.Page.DowngradeNotice),
            "MultiAlias Partial Failure: Survives non-429 sub-query failure and reports FailedTerms + DowngradeNotice");

        // 3. Pre-existing rate-limit downgrades immediately to 1 term (no fan-out)
        var rlPreGateway = new MockBrowserGateway((q, _) => Task.FromResult(new WorkshopBrowsePage(
            Items: [MakeItem(401, q.SearchText)],
            TotalMatching: 1,
            Page: 1,
            PageSize: 30,
            BackendSource: WorkshopSearchBackend.HttpSsr)));
        var rlPreCoord = new WorkshopMultiAliasSearchCoordinator(rlPreGateway, isHttpRateLimited: () => true, isHttpCircuitOpen: () => false);
        var rlPreRes = rlPreCoord.SearchAsync(
            new WorkshopSearchQuery { SearchText = "芙莉莲" },
            ["芙莉莲", "Frieren", "フリーレン"]).GetAwaiter().GetResult();
        check(rlPreRes.WasDowngradedForRateLimit && rlPreRes.ExecutedTerms.Count == 1 && rlPreGateway.BrowseCallCount == 1,
            "MultiAlias Pre-RateLimit: Downgrades to single-term query when WorkshopSubscriptions.IsHttpRateLimited");

        // 4. Native Steam circuit open clamps to <= 2 sequential terms (MaxObservedConcurrency == 1)
        var nativeGateway = new MockBrowserGateway(async (q, ct) =>
        {
            await Task.Delay(25, ct).ConfigureAwait(false);
            return new WorkshopBrowsePage(
                Items: [MakeItem(q.SearchText == "芙莉莲" ? 501UL : 502UL, q.SearchText)],
                TotalMatching: 1,
                Page: 1,
                PageSize: 50,
                BackendSource: WorkshopSearchBackend.NativeSteamUgc);
        });
        var nativeCoord = new WorkshopMultiAliasSearchCoordinator(nativeGateway, isHttpRateLimited: () => false, isHttpCircuitOpen: () => true);
        var nativeRes = nativeCoord.SearchAsync(
            new WorkshopSearchQuery { SearchText = "芙莉莲" },
            ["芙莉莲", "Frieren", "フリーレン"]).GetAwaiter().GetResult();
        check(nativeRes.WasDowngradedForNativeCircuit
            && nativeRes.ExecutedTerms.Count == 2
            && nativeGateway.BrowseCallCount == 2
            && nativeGateway.MaxObservedConcurrency == 1,
            "MultiAlias Native Circuit: Clamps to 2 sequential sub-queries when ISteamUGC fallback circuit is open");

        // 5. Mid-flight HTTP 429 cancels sibling sub-queries immediately and propagates WorkshopHttpRateLimitException
        var siblingCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var midFlight429Gateway = new MockBrowserGateway(async (q, ct) =>
        {
            if (q.SearchText == "Frieren")
                throw new WorkshopHttpRateLimitException(TimeSpan.FromSeconds(45));
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                return new WorkshopBrowsePage([], 0, 1, 30);
            }
            catch (OperationCanceledException)
            {
                siblingCancelled.TrySetResult(true);
                throw;
            }
        });
        var mid429Coord = new WorkshopMultiAliasSearchCoordinator(midFlight429Gateway, () => false, () => false);
        bool caught429 = false;
        try
        {
            _ = mid429Coord.SearchAsync(
                new WorkshopSearchQuery { SearchText = "芙莉莲" },
                ["芙莉莲", "Frieren", "フリーレン"]).GetAwaiter().GetResult();
        }
        catch (WorkshopHttpRateLimitException ex)
        {
            caught429 = ex.RetryAfter == TimeSpan.FromSeconds(45);
        }
        check(caught429 && siblingCancelled.Task.Wait(TimeSpan.FromSeconds(2)),
            "MultiAlias Mid-Flight 429: Immediately cancels sibling sub-queries and propagates WorkshopHttpRateLimitException");
    }

    private static void CheckAliasUiWiringAndMemoryGateGuards(Action<bool, string> check)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WallArchivist", "WallArchivist.csproj")))
            dir = dir.Parent;
        check(dir is not null, "AliasUI Guard: Located repository root");
        if (dir is null) return;

        string viewsDir = Path.Combine(dir.FullName, "WallArchivist", "Views");
        string wsXaml = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.xaml"));
        string wsXamlCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.xaml.cs"));
        string wsNavCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Navigation.cs"));
        string wsAliasesPath = Path.Combine(viewsDir, "WorkshopBrowserWindow.Aliases.cs");
        string wsCardsPath = Path.Combine(viewsDir, "WorkshopBrowserWindow.Cards.cs");

        check(File.Exists(wsAliasesPath), "AliasUI Wiring: WorkshopBrowserWindow.Aliases.cs exists");
        if (!File.Exists(wsAliasesPath)) return;
        string wsAliasesCs = File.ReadAllText(wsAliasesPath);

        // 1. Collapsible SmartAliasStrip (0 DIP / Collapsed when idle) + GlassPillToggleStyle + Work->Character overflow flyout + EmptyState rescue + Settings opt-out toggle.
        check(wsXaml.Contains("x:Name=\"SmartAliasStrip\"", StringComparison.Ordinal)
            && wsXaml.Contains("BorderThickness=\"1\" Visibility=\"Collapsed\"", StringComparison.Ordinal)
            && wsXaml.Contains("x:Name=\"MultiAliasToggleButton\"", StringComparison.Ordinal)
            && wsXaml.Contains("Style=\"{StaticResource GlassPillToggleStyle}\"", StringComparison.Ordinal)
            && wsXaml.Contains("x:Name=\"WorkCharactersOverflowFlyout\"", StringComparison.Ordinal)
            && wsXaml.Contains("x:Name=\"EmptyAliasRescueCard\"", StringComparison.Ordinal)
            && wsXaml.Contains("x:Name=\"EmptyAliasMultiSearchButton\"", StringComparison.Ordinal)
            && wsXaml.Contains("Style=\"{StaticResource GlassPrimaryButtonStyle}\"", StringComparison.Ordinal)
            && wsXaml.Contains("x:Name=\"SettingsOnlineAliasCheck\"", StringComparison.Ordinal),
            "AliasUI XAML: SmartAliasStrip, GlassPillToggleStyle, Work->Character overflow flyout, EmptyState rescue & Settings opt-out toggle are wired");

        // 2. Navigation search hook, multi-alias coordinator dispatch, and zero-hit empty-state rescue hook.
        check(wsNavCs.Contains("OnSearchTextChangedForAliases(", StringComparison.Ordinal)
            && wsNavCs.Contains("TryGetActiveMultiAliasTerms(", StringComparison.Ordinal)
            && wsNavCs.Contains("ExecuteMultiAliasBrowseAsync(", StringComparison.Ordinal)
            && wsNavCs.Contains("ApplyMultiAliasStatusSummary(", StringComparison.Ordinal)
            && wsNavCs.Contains("UpdateEmptyStateAliasRescue();", StringComparison.Ordinal)
            && wsNavCs.Contains("ClearEmptyStateAliasRescue();", StringComparison.Ordinal),
            "AliasUI Navigation: Search text resolution, multi-alias search coordinator dispatch & empty-state zero-hit rescue are wired");

        // 3. Strict memory/soak hygiene per v13-memory-gate.md:
        //    - HideForReuse + Window_Closed cancel CTS, unsubscribe timer, clear chip visual trees, and call TrimMemory()
        //    - Zero per-chip AcrylicBrush / ThemeShadow / DropShadow / SolidColorBrush allocations in Aliases.cs
        //    - Zero new HttpClient() in Aliases.cs
        //    - Cards.cs stays under 1,000-line ceiling and untouched by alias logic
        int cardsLines = File.ReadAllLines(wsCardsPath).Length;
        int aliasesLines = File.ReadAllLines(wsAliasesPath).Length;
        string servicesDir = Path.Combine(dir.FullName, "WallArchivist", "Services");
        int onlineClientLines = File.ReadAllLines(Path.Combine(servicesDir, "WorkshopOnlineAliasClient.cs")).Length;
        int onlineParsersLines = File.ReadAllLines(Path.Combine(servicesDir, "WorkshopOnlineAliasClient.Parsers.cs")).Length;
        check(cardsLines < 1000 && aliasesLines < 1000 && onlineClientLines < 1000 && onlineParsersLines < 1000,
            $"AliasUI FileCeiling: Cards.cs ({cardsLines}), Aliases.cs ({aliasesLines}), OnlineClient.cs ({onlineClientLines}), Parsers.cs ({onlineParsersLines}) all < 1,000 lines");

        check(wsXamlCs.Contains("CleanupAliasesForHide();", StringComparison.Ordinal)
            && wsXamlCs.Contains("DisposeAliasesOnClose();", StringComparison.Ordinal)
            && wsAliasesCs.Contains("_onlineAliasDebounceTimer.Tick -= OnOnlineAliasDebounceTick;", StringComparison.Ordinal)
            && wsAliasesCs.Contains("btn.Click -= OnAliasChipButtonClick;", StringComparison.Ordinal)
            && wsAliasesCs.Contains("btn.Tag = null;", StringComparison.Ordinal)
            && wsAliasesCs.Contains("TrimMemory(releaseOfflinePack:", StringComparison.Ordinal)
            && wsAliasesCs.Contains("AliasChipsHost.Children.Clear();", StringComparison.Ordinal)
            && wsAliasesCs.Contains("WorkCharacterChipsHost.Children.Clear();", StringComparison.Ordinal)
            && wsAliasesCs.Contains("EmptyAliasRescueChipsHost.Children.Clear();", StringComparison.Ordinal)
            && wsAliasesCs.Contains("_onlineAliasClient?.ClearCache();", StringComparison.Ordinal)
            && wsAliasesCs.Contains("_onlineAliasClient?.Dispose();", StringComparison.Ordinal),
            "AliasUI MemoryGate: HideForReuse & Window_Closed cancel CTS, unsubscribe debounce & chip Click handlers, clear chip trees & invoke TrimMemory()");

        check(!wsAliasesCs.Contains("AcrylicBrush", StringComparison.Ordinal)
            && !wsAliasesCs.Contains("ThemeShadow", StringComparison.Ordinal)
            && !wsAliasesCs.Contains("DropShadow", StringComparison.Ordinal)
            && !wsAliasesCs.Contains("new SolidColorBrush", StringComparison.Ordinal)
            && !wsAliasesCs.Contains("new HttpClient", StringComparison.Ordinal),
            "AliasUI MemoryGate: Zero AcrylicBrush, shadows, per-chip SolidColorBrush, or HttpClient allocations in Aliases.cs");
    }
}
