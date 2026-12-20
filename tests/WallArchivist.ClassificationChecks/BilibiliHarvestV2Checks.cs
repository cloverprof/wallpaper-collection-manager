using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class BilibiliHarvestV2Checks
{
    public static void Run(Action<bool, string> check)
    {
        RunHttpWorkshopZeroNativeInitChecks(check).GetAwaiter().GetResult();
        RunValveSsrAndCircuitBreakerChecks(check).GetAwaiter().GetResult();
        RunV2TitleCleanerAndAliasSafetyChecks(check);
        RunV2ZeroMissRecallChecks(check).GetAwaiter().GetResult();
        RunV2MatchingRecallAndCompilationChecks(check).GetAwaiter().GetResult();
        RunV2RichMetadataAndCheckpointChecks(check);
        RunR4RecallAndHandleBoundsChecks(check).GetAwaiter().GetResult();
        Console.WriteLine("Bilibili Harvest V2 engine checks passed.");
    }

    private static async Task RunHttpWorkshopZeroNativeInitChecks(Action<bool, string> check)
    {
        int browseRequests = 0;
        int detailsPosts = 0;
        int collectionPosts = 0;
        int inFlightBrowse = 0;
        int maxConcurrentBrowse = 0;

        string browseHtml = """
            <div class="workshopBrowsePagingInfo">Showing 1-2 of 42 entries</div>
            <div class="workshopItem">
              <a href="https://steamcommunity.com/sharedfiles/filedetails/?id=3850208941" data-publishedfileid="3850208941">
                <img class="workshopItemPreviewImage" src="https://images.steamusercontent.com/ugc/1/prev1/" />
              </a>
              <img class="fileRating" src="https://community.fastly.steamstatic.com/public/images/sharedfiles/5-star.png" />
              <div class="workshopItemTitle ellipsis">流萤-携漫天星光而来</div>
              <div class="workshopItemAuthorName ellipsis">by <a href="https://steamcommunity.com/id/fireflycreator">炑月烟火</a></div>
            </div>
            <div class="workshopItem">
              <a href="https://steamcommunity.com/sharedfiles/filedetails/?id=3854371604" data-publishedfileid="3854371604">
                <img class="workshopItemPreviewImage" src="https://images.steamusercontent.com/ugc/2/prev2/" />
              </a>
              <img class="fileRating" src="https://community.fastly.steamstatic.com/public/images/sharedfiles/not-yet.png" />
              <div class="workshopItemTitle ellipsis">【Live2d待机动画】天使旗帜by春日限</div>
              <div class="workshopItemAuthorName ellipsis">by <a href="https://steamcommunity.com/id/chunrixian">春日限</a></div>
            </div>
            """;

        using var handler = new DelegateHttpHandler(async req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("/workshop/browse/", StringComparison.OrdinalIgnoreCase))
            {
                int cur = Interlocked.Increment(ref inFlightBrowse);
                int prev;
                do { prev = Volatile.Read(ref maxConcurrentBrowse); }
                while (cur > prev && Interlocked.CompareExchange(ref maxConcurrentBrowse, cur, prev) != prev);
                Interlocked.Increment(ref browseRequests);
                await Task.Delay(35);
                Interlocked.Decrement(ref inFlightBrowse);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(browseHtml, Encoding.UTF8, "text/html")
                };
            }

            if (url.Contains("GetPublishedFileDetails/v1/", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref detailsPosts);
                string body = req.Content is not null ? await req.Content.ReadAsStringAsync() : "";
                var detailsList = new List<object>();

                if (body.Contains("3850208941", StringComparison.Ordinal))
                {
                    detailsList.Add(new
                    {
                        publishedfileid = "3850208941",
                        result = 1,
                        consumer_app_id = 431960,
                        creator = "76561198900000001",
                        title = "流萤-携漫天星光而来",
                        description = "[b]4K Scene[/b] by b站 炑月烟火",
                        file_size = "128450560",
                        filename = "firefly.pkg",
                        preview_url = "https://images.steamusercontent.com/ugc/1/prev1/",
                        time_created = 1730000000,
                        time_updated = 1735000000,
                        subscriptions = 24540,
                        favorited = 9102,
                        tags = new[]
                        {
                            new { tag = "Scene" },
                            new { tag = "3840 x 2160" },
                            new { tag = "Everyone" },
                            new { tag = "Customizable" },
                            new { tag = "Audio Responsive" },
                            new { tag = "Anime" }
                        }
                    });
                }
                if (body.Contains("3854371604", StringComparison.Ordinal))
                {
                    detailsList.Add(new
                    {
                        publishedfileid = "3854371604",
                        result = 1,
                        consumer_app_id = 431960,
                        creator = "76561198900000002",
                        title = "【Live2d待机动画】天使旗帜by春日限",
                        description = "Live2D interactive",
                        file_size = "45000000",
                        filename = "angel.pkg",
                        preview_url = "https://images.steamusercontent.com/ugc/2/prev2/",
                        time_created = 1731000000,
                        time_updated = 1736000000,
                        subscriptions = 24,
                        favorited = 12,
                        tags = new[]
                        {
                            new { tag = "Web" },
                            new { tag = "2560 x 1440" },
                            new { tag = "Questionable" },
                            new { tag = "Customizable" }
                        }
                    });
                }
                if (body.Contains("3999000100", StringComparison.Ordinal))
                {
                    detailsList.Add(new
                    {
                        publishedfileid = "3999000100",
                        result = 1,
                        consumer_app_id = 431960,
                        creator = "76561198900000003",
                        title = "精选壁纸合集",
                        description = "Collection",
                        file_size = "0",
                        filename = "",
                        preview_url = "",
                        time_created = 1731000000,
                        time_updated = 1736000000,
                        subscriptions = 0,
                        favorited = 0,
                        tags = Array.Empty<object>()
                    });
                }

                string json = JsonSerializer.Serialize(new { response = new { publishedfiledetails = detailsList } });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }

            if (url.Contains("GetCollectionDetails/v1/", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref collectionPosts);
                string json = """
                {
                  "response": {
                    "collectiondetails": [
                      {
                        "publishedfileid": "3999000100",
                        "result": 1,
                        "children": [
                          { "publishedfileid": "3850208941" },
                          { "publishedfileid": "3854371604" }
                        ]
                      }
                    ]
                  }
                }
                """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        WorkshopSubscriptions.ResetNativeInitCountForTesting();
        WorkshopSubscriptions.ResetHttpBrowseCircuitForTesting();
        WorkshopSubscriptions.HttpTestHandlerOverride = handler;
        try
        {
            // 1. Single HTTP search + browse HTML creator/star hydration + GetPublishedFileDetails metadata
            var searchPage = await WorkshopSubscriptions.SearchWorkshopAsync(
                executable: null,
                searchText: "流萤 携漫天星光而来",
                sort: WorkshopSearchSort.Relevance,
                requiredTypeTag: null,
                ratingFilter: WallpaperRatingFilter.All,
                page: 1,
                cancellation: CancellationToken.None);

            check(WorkshopSubscriptions.NativeInitCount == 0,
                $"V2 HTTP SearchWorkshopAsync triggers 0 SteamAPI_InitFlat calls (actual={WorkshopSubscriptions.NativeInitCount})");
            check(searchPage.TotalMatching == 42 && searchPage.Items.Count == 2,
                $"V2 HTTP browse parser extracts TotalMatching and both hydrated items (count={searchPage.Items.Count}, total={searchPage.TotalMatching})");

            var first = searchPage.Items[0];
            var second = searchPage.Items[1];
            check(first.Id == 3850208941UL
                && first.CreatorName == "炑月烟火"
                && first.Subscriptions == 24540UL
                && first.Favorites == 9102UL
                && first.HasSubscriptionCount == true
                && first.HasFavoriteCount == true
                && first.HasVoteCounts == false
                && first.StarRating == 5.0
                && first.AgeRatingCode == "G"
                && first.IsCustomizable
                && first.IsAudioResponsive
                && first.WallpaperType == "scene"
                && first.Resolution == "3840 x 2160"
                && first.FileSizeBytes == 128_450_560L
                && first.TimeUpdated == 1735000000L,
                "V2 HTTP hydration populates Author/CreatorName, Subscriptions, Favorites, StarRating, AgeRating, IsCustomizable, IsAudioResponsive, Resolution, Type, FileSizeBytes, TimeUpdated");

            check(second.Id == 3854371604UL
                && second.CreatorName == "春日限"
                && second.StarRating is null
                && second.AgeRatingCode == "PG13"
                && second.IsCustomizable
                && !second.IsAudioResponsive,
                "V2 HTTP hydration keeps not-yet.png as null StarRating (no fabricated stars) and parses PG13 + traits");

            check(SteamWorkshopCatalog.TryGetCachedAuthorName(76561198900000001UL, out var cachedName) && cachedName == "炑月烟火",
                "V2 HTTP search caches OwnerSteamId -> CreatorName in SteamWorkshopCatalog");

            // 2. Concurrent BatchSearchGroupedAsync (verifies concurrent browse + batched details + 0 native init!)
            var grouped = await WorkshopSubscriptions.BatchSearchGroupedAsync(
                executable: null,
                queries: ["q1", "q2", "q3", "q4", "q5", "q6"],
                maxPerQuery: 5,
                sort: WorkshopSearchSort.Relevance,
                requiredTypeTag: null,
                ratingFilter: WallpaperRatingFilter.All,
                progress: null,
                cancellation: CancellationToken.None);

            check(grouped.Count == 6 && maxConcurrentBrowse >= 2 && WorkshopSubscriptions.NativeInitCount == 0,
                $"V2 BatchSearchGroupedAsync runs concurrently over HTTP with 0 SteamAPI_InitFlat calls (maxInFlight={maxConcurrentBrowse}, nativeInits={WorkshopSubscriptions.NativeInitCount})");

            // 3. Collection expansion over HTTP (GetCollectionDetails/v1/ + batched GetPublishedFileDetails/v1/)
            var colLookup = await WorkshopSubscriptions.QueryItemsByIdsAsync(
                executable: null,
                ids: [3999000100UL],
                expandCollections: true,
                progress: null,
                cancellation: CancellationToken.None);

            check(colLookup.ExpandedCollections == 1
                && colLookup.Items.Count == 2
                && colLookup.Items.All(x => x.SourceHint == "精选壁纸合集")
                && collectionPosts == 1
                && WorkshopSubscriptions.NativeInitCount == 0,
                $"V2 HTTP QueryItemsByIdsAsync expands collections via GetCollectionDetails/v1/ with 0 SteamAPI_InitFlat calls (expanded={colLookup.ExpandedCollections}, items={colLookup.Items.Count})");
        }
        finally
        {
            WorkshopSubscriptions.HttpTestHandlerOverride = null;
            WorkshopSubscriptions.ResetHttpBrowseCircuitForTesting();
        }
    }

    private static async Task RunValveSsrAndCircuitBreakerChecks(Action<bool, string> check)
    {
        // 1. Modern Valve React SSR HTML (<script type="application/json" id="valve-ssr-data">)
        //    Must hydrate ALL WorkshopRemoteItem metadata + CreatorName in ONE GET with 0 GetPublishedFileDetails POSTs!
        string innerQueryData = JsonSerializer.Serialize(new
        {
            mutations = Array.Empty<object>(),
            queries = new object[]
            {
                new
                {
                    queryKey = new object[] { "workshop_browse", new { appid = 431960, browse_sort = "textsearch" } },
                    state = new
                    {
                        data = new
                        {
                            eresult = 1,
                            current_page = 1,
                            total_pages = 3,
                            total_count = 85389,
                            creator_player_link_details = new object[]
                            {
                                new { public_data = new { steamid = "76561198972712794", persona_name = "我有吉士先走了" } },
                                new { public_data = new { steamid = "76561198433229076", persona_name = "旧日的炑月烟火" } }
                            },
                            results = new object[]
                            {
                                new
                                {
                                    publishedfileid = "3807105125",
                                    creator = "76561198972712794",
                                    consumer_appid = 431960,
                                    file_type = 0,
                                    banned = false,
                                    preview_url = "https://images.steamusercontent.com/ugc/ssr1/prev/",
                                    title = "4k 结线之花",
                                    short_description = "4k 结线之花 全网同名作者璃落天",
                                    time_created = 1790226147,
                                    time_updated = 1790226147,
                                    file_size = "104828329",
                                    subscriptions = 7612,
                                    favorited = 518,
                                    star_rating = 4,
                                    total_votes = 80,
                                    tags = new[]
                                    {
                                        new { tag = "Video", display_name = "Video" },
                                        new { tag = "3840 x 2160", display_name = "3840 x 2160" },
                                        new { tag = "Everyone", display_name = "Everyone" }
                                    }
                                },
                                new
                                {
                                    publishedfileid = "3809770083",
                                    creator = "76561198433229076",
                                    consumer_appid = 431960,
                                    file_type = 0,
                                    banned = false,
                                    preview_url = "https://images.steamusercontent.com/ugc/ssr2/prev/",
                                    title = "爱弥斯｜Springtide 4k by b站 炑月烟火",
                                    short_description = "4K Scene",
                                    time_created = 1790613738,
                                    time_updated = 1790613738,
                                    file_size = "125383742",
                                    subscriptions = 17196,
                                    favorited = 1029,
                                    star_rating = -1,
                                    total_votes = 12,
                                    tags = new[]
                                    {
                                        new { tag = "Scene", display_name = "Scene" },
                                        new { tag = "Everyone", display_name = "Everyone" },
                                        new { tag = "Audio Responsive", display_name = "Audio Responsive" }
                                    }
                                },
                                new
                                {
                                    publishedfileid = "3999888777",
                                    creator = "76561198972712794",
                                    consumer_appid = 431960,
                                    file_type = 2, // collection -> must be filtered out
                                    banned = false,
                                    title = "Ignored Collection",
                                    file_size = "0",
                                    tags = Array.Empty<object>()
                                },
                                new
                                {
                                    publishedfileid = "3999888778",
                                    creator = "76561198972712794",
                                    consumer_appid = 431960,
                                    file_type = 0,
                                    banned = true, // banned -> must be filtered out
                                    title = "Banned Entry",
                                    file_size = "100",
                                    tags = Array.Empty<object>()
                                }
                            }
                        }
                    }
                }
            }
        });
        string ssrOuter = JsonSerializer.Serialize(new
        {
            route = "/workshop/browse",
            renderContext = new { queryData = innerQueryData }
        });
        string ssrHtml = $"<!DOCTYPE html><html><head></head><body><script type=\"application/json\" id=\"valve-ssr-data\" nonce=\"test\">{ssrOuter}</script></body></html>";

        string emptySsrQueryData = JsonSerializer.Serialize(new
        {
            mutations = Array.Empty<object>(),
            queries = new object[]
            {
                new
                {
                    queryKey = new object[] { "workshop_browse", new { appid = 431960 } },
                    state = new
                    {
                        data = new { eresult = 1, total_count = 0, results = Array.Empty<object>() }
                    }
                }
            }
        });
        string emptySsrHtml = $"<!DOCTYPE html><html><body><script type=\"application/json\" id=\"valve-ssr-data\">{JsonSerializer.Serialize(new { route = "/workshop/browse", renderContext = new { queryData = emptySsrQueryData } })}</script></body></html>";

        int detailsPosts = 0;
        using var ssrHandler = new DelegateHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("GetPublishedFileDetails/v1/", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref detailsPosts);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            }
            string html = url.Contains("zzznomatch", StringComparison.OrdinalIgnoreCase) ? emptySsrHtml : ssrHtml;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(html, Encoding.UTF8, "text/html")
            });
        });

        WorkshopSubscriptions.ResetNativeInitCountForTesting();
        WorkshopSubscriptions.ResetHttpBrowseCircuitForTesting();
        WorkshopSubscriptions.HttpTestHandlerOverride = ssrHandler;
        try
        {
            var page = await WorkshopSubscriptions.SearchWorkshopAsync(
                executable: null,
                searchText: "结线之花",
                sort: WorkshopSearchSort.Relevance,
                requiredTypeTag: null,
                ratingFilter: WallpaperRatingFilter.All,
                page: 1,
                cancellation: CancellationToken.None);

            check(detailsPosts == 0
                && WorkshopSubscriptions.NativeInitCount == 0
                && page.TotalMatching == 85389
                && page.Items.Count == 2
                && page.Items[0].Id == 3807105125UL
                && page.Items[0].CreatorName == "我有吉士先走了"
                && page.Items[0].StarRating == 4.0
                && page.Items[0].Subscriptions == 7612UL
                && page.Items[0].WallpaperType == "video"
                && page.Items[1].Id == 3809770083UL
                && page.Items[1].CreatorName == "旧日的炑月烟火"
                && page.Items[1].StarRating is null
                && page.Items[1].IsAudioResponsive,
                $"R4 Valve SSR parser hydrates complete items + CreatorName with 0 GetPublishedFileDetails POSTs and filters collections/banned (count={page.Items.Count}, detailsPosts={detailsPosts})");

            check(SteamWorkshopCatalog.TryGetCachedAuthorName(76561198972712794UL, out var ssrCreator) && ssrCreator == "我有吉士先走了",
                "R4 Valve SSR parser populates SteamWorkshopCatalog author cache automatically");

            var emptyPage = await WorkshopSubscriptions.SearchWorkshopAsync(
                executable: null,
                searchText: "zzznomatch",
                sort: WorkshopSearchSort.Relevance,
                requiredTypeTag: null,
                ratingFilter: WallpaperRatingFilter.All,
                page: 1,
                cancellation: CancellationToken.None);
            check(emptyPage.Items.Count == 0 && emptyPage.TotalMatching == 0 && !WorkshopSubscriptions.IsHttpBrowseCircuitOpen,
                "R4 genuine 0-result Valve SSR page returns empty cleanly without tripping HTTP circuit breaker");
        }
        finally
        {
            WorkshopSubscriptions.HttpTestHandlerOverride = null;
            WorkshopSubscriptions.ResetHttpBrowseCircuitForTesting();
        }

        // 2. Unrecognized HTML / Blocked HTTP -> Fail-Fast Circuit-Breaker -> Single Persistent BatchSearchParallel Fallback!
        int brokenHttpHits = 0;
        int nativeBatchCalls = 0;
        int nativeSingleCalls = 0;
        using var brokenHandler = new DelegateHttpHandler(_ =>
        {
            Interlocked.Increment(ref brokenHttpHits);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<!DOCTYPE html><html><body>Unexpected CDN error shell without SSR or workshopItem</body></html>", Encoding.UTF8, "text/html")
            });
        });

        WorkshopSubscriptions.ResetHttpBrowseCircuitForTesting();
        WorkshopSubscriptions.HttpTestHandlerOverride = brokenHandler;
        WorkshopSubscriptions.NativeBatchSearchTestOverride = (queries, maxPerQuery, sort, tag, rating, prog, ct) =>
        {
            Interlocked.Increment(ref nativeBatchCalls);
            var dict = new Dictionary<string, IReadOnlyList<WorkshopRemoteItem>>(StringComparer.OrdinalIgnoreCase);
            ulong nextId = 3890000001UL;
            foreach (string q in queries)
                dict[q] = [MakeItem(nextId++, $"Fallback {q}", creatorName: "NativeSteam")];
            return dict;
        };
        WorkshopSubscriptions.NativeSearchTestOverride = (query, sort, tag, rating, page, ct) =>
        {
            Interlocked.Increment(ref nativeSingleCalls);
            return new WorkshopSearchPage([MakeItem(3890009999UL, $"Single {query}")], 1, page);
        };
        try
        {
            string[] twentyQueries = Enumerable.Range(1, 20).Select(i => $"query_{i}").ToArray();
            var fallbackBatch = await WorkshopSubscriptions.BatchSearchGroupedAsync(
                executable: null,
                queries: twentyQueries,
                maxPerQuery: 5,
                sort: WorkshopSearchSort.Relevance,
                requiredTypeTag: null,
                ratingFilter: WallpaperRatingFilter.All,
                progress: null,
                cancellation: CancellationToken.None);

            check(brokenHttpHits == 1
                && WorkshopSubscriptions.IsHttpBrowseCircuitOpen
                && nativeBatchCalls == 1
                && fallbackBatch.Count == 20
                && fallbackBatch["query_1"].Count == 1
                && fallbackBatch["query_20"].Count == 1,
                $"R4 unrecognized HTML trips circuit on 1st probe (httpHits={brokenHttpHits}) and falls back to 1 single BatchSearchParallel for all 20 queries (nativeBatch={nativeBatchCalls})");

            // While circuit is open, subsequent SearchWorkshopAsync calls MUST make 0 HTTP requests!
            var followUp = await WorkshopSubscriptions.SearchWorkshopAsync(
                executable: null,
                searchText: "after_trip",
                sort: WorkshopSearchSort.Relevance,
                requiredTypeTag: null,
                ratingFilter: WallpaperRatingFilter.All,
                page: 1,
                cancellation: CancellationToken.None);
            check(brokenHttpHits == 1 && nativeSingleCalls == 1 && followUp.Items.Count == 1,
                $"R4 open circuit skips HTTP in 0ms on subsequent queries (httpHits={brokenHttpHits}, nativeSingle={nativeSingleCalls})");
        }
        finally
        {
            WorkshopSubscriptions.HttpTestHandlerOverride = null;
            WorkshopSubscriptions.NativeBatchSearchTestOverride = null;
            WorkshopSubscriptions.NativeSearchTestOverride = null;
            WorkshopSubscriptions.ResetHttpBrowseCircuitForTesting();
        }
    }

    private static async Task RunR4RecallAndHandleBoundsChecks(Action<bool, string> check)
    {
        // 1. Title cleaner strips '4K动态' and curly quotes “...” cleanly
        var clean4kDyn = BilibiliTitleCleaner.Clean("【鸣潮】守岸人 4K动态壁纸推荐，评论区自取~");
        var cleanQuotes = BilibiliTitleCleaner.Clean("【动态壁纸】“终焉，于此降临”");
        check(clean4kDyn.CleanedQuery == "鸣潮 守岸人" && !clean4kDyn.CleanedQuery.Contains("4K", StringComparison.OrdinalIgnoreCase),
            $"R4 title cleaner strips 4K动态 residue cleanly (got '{clean4kDyn.CleanedQuery}')");
        check(cleanQuotes.CleanedQuery == "终焉，于此降临",
            $"R4 title cleaner trims curly quotes cleanly (got '{cleanQuotes.CleanedQuery}')");

        // 2. Explicit Workshop search-hint extraction from UP replies
        var searchHints = BilibiliHarvestMatcher.ExtractWorkshopSearchHints(
            "置顶已发，小红车搜 终焉之律者 可以搜到",
            "已经上传小红车了，直接搜结线之花，steam名我有吉士先走了");
        check(searchHints.Contains("终焉之律者", StringComparer.Ordinal)
            && searchHints.Contains("结线之花", StringComparer.Ordinal),
            $"R4 ExtractWorkshopSearchHints extracts explicit Workshop search terms (got [{string.Join(", ", searchHints)}])");

        // 3. End-to-end Coordinator Stage-1 pre-batch + recall for Ziyv梓雨, 炑月烟火, 安和昴 × Supra, and 终焉之律者!
        var vZiyv = MakeVideo(601, "BV11WkWzAEYw", "【鸣潮】守岸人 4K动态壁纸推荐，评论区自取~",
            desc: "静态图评论区自取，动态图需上小红车，作者：Ziyv梓雨", ownerName: "LittleTurkey_", ownerMid: 6001);
        var vYanhuo = MakeVideo(602, "BV1cApB6NEA4", "爱弥斯｜Springtide 4k",
            desc: "p/小红车同名 炑月烟火 作品id 150809093", ownerName: "炑月烟火", ownerMid: 6002);
        var vKiana = MakeVideo(603, "BV1bCk6zWE2a", "【动态壁纸】“终焉，于此降临”",
            desc: "晚点发在小红车", ownerName: "断琪", ownerMid: 6003);

        var wsZiyv = MakeItem(3420909070UL, "【4K】「Wuthering Waves 鸣潮守岸人」——Ziyv梓雨【鸣潮】", creatorName: "Ziyv梓雨", subs: 5000);
        var wsYanhuo = MakeItem(3819066914UL, "爱弥斯｜Springtide 4k by b站 炑月烟火", creatorName: "旧日的炑月烟火", subs: 17196);
        var wsKiana = MakeItem(2949740400UL, "终焉之律者", creatorName: "KianaCreator", subs: 12000);

        var bili = new V2MockBilibiliClient(
            videos: [vZiyv, vYanhuo, vKiana],
            pinnedComments: new()
            {
                [603] = "置顶已发，小红车搜 终焉之律者 可以搜到"
            });

        var batchGw = new V2BatchMockWorkshopGateway(new(StringComparer.OrdinalIgnoreCase)
        {
            ["守岸人 Ziyv梓雨"] = [wsZiyv],
            ["爱弥斯 Springtide"] = [wsYanhuo],
            ["终焉之律者"] = [wsKiana]
        });

        using var coord = new BilibiliHarvestCoordinator(bili, batchGw);
        await coord.AnalyzeVideosAsync(
            [vZiyv, vYanhuo, vKiana],
            new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: true, EnableCoverOcrFallback: false),
            null, null, CancellationToken.None);

        var rZiyv = coord.Items.Single(x => x.Key == "BV11WkWzAEYw");
        var rYanhuo = coord.Items.Single(x => x.Key == "BV1cApB6NEA4");
        var rKiana = coord.Items.Single(x => x.Key == "BV1bCk6zWE2a");

        check(batchGw.BatchCallCount == 1,
            $"R4 Coordinator warms Stage-1 queries via 1 BatchSearchGroupedAsync call when gateway supports batching (calls={batchGw.BatchCallCount})");
        check(rZiyv.Bucket == BilibiliHarvestBucket.HighConfidence && rZiyv.SelectedWorkshopIds.SequenceEqual([wsZiyv.Id]),
            $"R4 recovers Ziyv梓雨 via cleaned title + creator hint (bucket={rZiyv.Bucket}, ids=[{string.Join(",", rZiyv.SelectedWorkshopIds)}])");
        check(rYanhuo.Bucket == BilibiliHarvestBucket.HighConfidence && rYanhuo.SelectedWorkshopIds.SequenceEqual([wsYanhuo.Id]),
            $"R4 recovers 炑月烟火 Springtide via creator attribution (bucket={rYanhuo.Bucket}, ids=[{string.Join(",", rYanhuo.SelectedWorkshopIds)}])");
        check(rKiana.Candidates.Any(c => c.Item.Id == wsKiana.Id),
            $"R4 recovers 终焉之律者 candidate via pinned search-hint extraction (cands={rKiana.Candidates.Count})");

        // 4. Handle & Connection Pool Bounds (BilibiliApiClient + WorkshopSubscriptions SocketsHttpHandler)
        using var biliHandler = BilibiliApiClient.CreateBoundedHttpHandler();
        using var wsHandler = WorkshopSubscriptions.CreateWorkshopHttpHandlerForConfig(useProxy: true);
        check(biliHandler.PooledConnectionIdleTimeout == TimeSpan.FromSeconds(15)
            && biliHandler.PooledConnectionLifetime == TimeSpan.FromMinutes(2)
            && biliHandler.MaxConnectionsPerServer <= 8
            && !biliHandler.EnableMultipleHttp2Connections,
            $"R4 BilibiliApiClient uses bounded SocketsHttpHandler (idle={biliHandler.PooledConnectionIdleTimeout.TotalSeconds}s, maxConn={biliHandler.MaxConnectionsPerServer})");
        check(wsHandler.PooledConnectionIdleTimeout == TimeSpan.FromSeconds(15)
            && wsHandler.PooledConnectionLifetime == TimeSpan.FromMinutes(2)
            && wsHandler.MaxConnectionsPerServer <= 8
            && !wsHandler.EnableMultipleHttp2Connections,
            $"R4 WorkshopSubscriptions uses bounded SocketsHttpHandler (idle={wsHandler.PooledConnectionIdleTimeout.TotalSeconds}s, maxConn={wsHandler.MaxConnectionsPerServer})");
    }

    private static void RunV2TitleCleanerAndAliasSafetyChecks(Action<bool, string> check)
    {
        // U+FE31 ︱ vertical dash stripping
        var c1 = BilibiliTitleCleaner.Clean("流萤-携漫天星光而来︱4K动态壁纸");
        check(c1.CleanedQuery == "流萤-携漫天星光而来" && !c1.CleanedQuery.Contains('\uFE31'),
            $"V2 cleaner strips U+FE31 ︱ cleanly (got '{c1.CleanedQuery}')");

        // 『』 and 「」 brackets stripping
        var c2 = BilibiliTitleCleaner.Clean("『Wallpaper Engine』夜色降临「4K动态壁纸」");
        check(c2.CleanedQuery == "夜色降临",
            $"V2 cleaner strips 『』 and 「」 noise brackets cleanly (got '{c2.CleanedQuery}')");

        // Mid-string Krea2/minimax/Topaz/4k60帧 stripping while preserving CJK spaces!
        var c3 = BilibiliTitleCleaner.Clean("来吧，甜蜜的死亡 明日香 动态壁纸 4k60帧【Krea2/minimax h3/Topaz 星光2.6】");
        check(c3.CleanedQuery == "来吧，甜蜜的死亡 明日香",
            $"V2 cleaner strips mid-string Krea2/minimax/Topaz/4k60帧 while preserving space (got '{c3.CleanedQuery}')");

        // 自制 + 动态壁纸 stripping
        var c4 = BilibiliTitleCleaner.Clean("结线之花 自制动态壁纸");
        check(c4.CleanedQuery == "结线之花",
            $"V2 cleaner strips 自制动态壁纸 cleanly (got '{c4.CleanedQuery}')");

        // Mixed bracket + vertical bar clause fallback preserving spaces
        var c5 = BilibiliTitleCleaner.Clean("【鸣潮动态壁纸】清宵｜枫落剑冢 ｜Wallpaper Engine");
        check(c5.CleanedQuery == "鸣潮 清宵 枫落剑冢"
            && c5.FallbackQueries.Contains("清宵 枫落剑冢", StringComparer.OrdinalIgnoreCase),
            $"V2 cleaner preserves CJK clause spacing and builds tail fallback (got '{c5.CleanedQuery}', fb=[{string.Join(", ", c5.FallbackQueries)}])");

        // Trailing CTA phrases
        var c6 = BilibiliTitleCleaner.Clean("星野夜景 适合当壁纸，原图放在评论区 评论区自取~");
        check(c6.CleanedQuery == "星野夜景",
            $"V2 cleaner strips trailing CTA phrases (got '{c6.CleanedQuery}')");

        // Tier-3 Alias safety: 二次元 must not emit '次元', and AI/Codex GEMINI must not match '双子座'
        var rules = ClassificationRules.Parse("""
        {
          "version": 1,
          "works": [
            {
              "id": "w1",
              "name": "二次元",
              "aliases": ["次元"],
              "characters": [
                { "id": "gem", "name": "双子座", "aliases": ["Gemini"] }
              ]
            }
          ]
        }
        """);
        var aliasesAi = BilibiliHarvestMatcher.BuildAliasExpandedQueries(
            "AGY-α Orbital Mirror Terrace | PROJECT AGY GEMINI 纯代码渲染",
            "AGY-α Orbital Mirror Terrace",
            ["二次元", "GEMINI"],
            rules);
        check(!aliasesAi.Contains("次元", StringComparer.OrdinalIgnoreCase)
            && !aliasesAi.Contains("双子座", StringComparer.OrdinalIgnoreCase),
            $"V2 alias filter blocks stop-alias '次元' and AI-context 'GEMINI'->'双子座' (got [{string.Join(", ", aliasesAi)}])");

        // Compact Bilibili cover URL uses @320w_180h.webp
        string compactCover = BilibiliApiClient.BuildCompactBiliCoverUrl(
            "https://i0.hdslb.com/bfs/archive/abc123.jpg",
            new Uri("https://i0.hdslb.com/bfs/archive/abc123.jpg"));
        check(compactCover == "https://i0.hdslb.com/bfs/archive/abc123.jpg@320w_180h.webp",
            $"V2 BuildCompactBiliCoverUrl uses @320w_180h.webp (got '{compactCover}')");
    }

    private static async Task RunV2ZeroMissRecallChecks(Action<bool, string> check)
    {
        // 1. New keywords: Live2D / 待机动画 / 动态立绘 / 桌面美化 / 视频壁纸 -> GenuineSingleWallpaper, while ASMR/mod stay Ignored!
        var live2d = MakeVideo(201, "BV1jQk8zMEmg", "【Live2d待机动画】天使旗帜", ownerName: "春日限", ownerMid: 5001, duration: 21, category: "原创音乐");
        var desktopBeautify = MakeVideo(202, "BV1desk00001", "极简赛博桌面美化分享", ownerName: "UP2", ownerMid: 5002, duration: 35);
        var videoWp = MakeVideo(203, "BV1vidwp0001", "星海视频壁纸 4K", ownerName: "UP3", ownerMid: 5003, duration: 20);
        var asmrNoise = MakeVideo(204, "BV1asmr00001", "ASMR Live2D 助眠耳语", ownerName: "UP4", ownerMid: 5004, duration: 120);
        var zomboidMod = MakeVideo(205, "BV1mod000001", "僵毁模组 Live2D 角色补丁", ownerName: "UP5", ownerMid: 5005, duration: 90);

        check(BilibiliHarvestMatcher.ClassifyVideoSource(live2d) == BilibiliVideoClassification.GenuineSingleWallpaper
            && BilibiliHarvestMatcher.ClassifyVideoSource(desktopBeautify) == BilibiliVideoClassification.GenuineSingleWallpaper
            && BilibiliHarvestMatcher.ClassifyVideoSource(videoWp) == BilibiliVideoClassification.GenuineSingleWallpaper
            && BilibiliHarvestMatcher.ClassifyVideoSource(asmrNoise) == BilibiliVideoClassification.IgnoredNonWallpaper
            && BilibiliHarvestMatcher.ClassifyVideoSource(zomboidMod) == BilibiliVideoClassification.IgnoredNonWallpaper,
            "V2 zero-miss keywords catch Live2D/待机动画/桌面美化/视频壁纸 while rejecting ASMR and game mods");

        // 2. Same-UP ownerMid boost (0ms) + Bounded Short-Video Tag Probe (promotes wallpaper tags, rejects Cosplay/漫画)
        var upStrongWp = MakeVideo(301, "BV14VCtzJEWq", "【4K动态壁纸】风入长空，花舞碧穹", desc: "https://steamcommunity.com/sharedfiles/filedetails/?id=3854801502", ownerName: "炑月烟火", ownerMid: 690616, duration: 30, category: "翻唱");
        var upMinimalTitle = MakeVideo(302, "BV1pqeJ6EE75", "Floral Reverie【爱弥斯 4K】", desc: "", ownerName: "炑月烟火", ownerMid: 690616, duration: 25, category: "翻唱");
        var upVlogNegative = MakeVideo(303, "BV1upvlog001", "日常外出 Vlog 记录", desc: "", ownerName: "炑月烟火", ownerMid: 690616, duration: 60, category: "日常");

        var probePositive = MakeVideo(304, "BV1ibsP6KE5r", "一点冷脸萌", desc: "-", ownerName: "Sheya", ownerMid: 700001, duration: 23, category: "MMD·3D");
        var probeCosplay = MakeVideo(305, "BV14ksp6gEDb", "远坂凛", desc: "", ownerName: "CoserA", ownerMid: 700002, duration: 18, category: "绘画");
        var probeManga = MakeVideo(306, "BV1HEWu6sE4a", "晓歌", desc: "", ownerName: "MangaB", ownerMid: 700003, duration: 20, category: "绘画");

        var ws1 = MakeItem(3854801502UL, "风入长空，花舞碧穹｜鸣潮清宵 by b站 炑月烟火", creatorName: "炑月烟火");
        var ws2 = MakeItem(3842364726UL, "鸣潮爱弥斯｜Floral Reverie 4k重置版 by b站 炑月烟火", creatorName: "炑月烟火");
        var ws3 = MakeItem(3842426598UL, "冷脸萌", creatorName: "Sheya");

        var bili = new V2MockBilibiliClient(
            videos: [upStrongWp, upMinimalTitle, upVlogNegative, probePositive, probeCosplay, probeManga],
            details: new()
            {
                ["BV1ibsP6KE5r"] = new BilibiliVideoDetail(304, "BV1ibsP6KE5r", "一点冷脸萌", "-", "", "MMD·3D", "Sheya", 700001, 23, ["动态壁纸", "壁纸", "阮梅"]),
                ["BV14ksp6gEDb"] = new BilibiliVideoDetail(305, "BV14ksp6gEDb", "远坂凛", "", "", "绘画", "CoserA", 700002, 18, ["Cosplay", "壁纸"]),
                ["BV1HEWu6sE4a"] = new BilibiliVideoDetail(306, "BV1HEWu6sE4a", "晓歌", "", "", "绘画", "MangaB", 700003, 20, ["漫画", "壁纸"])
            });
        var gw = new V2MockWorkshopGateway(
            idResponses: new() { [ws1.Id] = ws1 },
            searchResponses: new()
            {
                ["Floral Reverie 爱弥斯"] = [ws2],
                ["一点冷脸萌"] = [ws3]
            });

        using var coord = new BilibiliHarvestCoordinator(bili, gw);
        await coord.AnalyzeVideosAsync(
            [upStrongWp, upMinimalTitle, upVlogNegative, probePositive, probeCosplay, probeManga],
            new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: true, EnableCoverOcrFallback: false),
            null, null, CancellationToken.None);

        var rStrong = coord.Items.Single(x => x.Key == "BV14VCtzJEWq");
        var rBoosted = coord.Items.Single(x => x.Key == "BV1pqeJ6EE75");
        var rVlog = coord.Items.Single(x => x.Key == "BV1upvlog001");
        var rProbePos = coord.Items.Single(x => x.Key == "BV1ibsP6KE5r");
        var rProbeCos = coord.Items.Single(x => x.Key == "BV14ksp6gEDb");
        var rProbeManga = coord.Items.Single(x => x.Key == "BV1HEWu6sE4a");

        check(rStrong.Bucket == BilibiliHarvestBucket.HighConfidence
            && rBoosted.Bucket == BilibiliHarvestBucket.HighConfidence
            && rBoosted.SelectedWorkshopIds.SequenceEqual([ws2.Id])
            && rVlog.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper,
            $"V2 Same-UP ownerMid boost promotes BV1pqeJ6EE75 to HighConfidence via creator fusion while keeping Vlog ignored (boosted={rBoosted.Bucket}, vlog={rVlog.Bucket})");

        check(rProbePos.Bucket != BilibiliHarvestBucket.IgnoredNonWallpaper
            && rProbeCos.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper
            && rProbeManga.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper,
            $"V2 bounded short-video tag probe promotes 动态壁纸-tagged video while rejecting Cosplay & 漫画 (pos={rProbePos.Bucket}, cos={rProbeCos.Bucket}, manga={rProbeManga.Bucket})");
    }

    private static async Task RunV2MatchingRecallAndCompilationChecks(Action<bool, string> check)
    {
        // 1. Watch-Later 255-char description truncation trigger
        string truncatedDesc255 = new string('星', 255);
        var truncatedVideo = MakeVideo(401, "BV11MCyzoEbA", "【4K动态壁纸】Dual Sovereign of the Stars", desc: truncatedDesc255);
        check(BilibiliHarvestCoordinator.ShouldFetchVideoDetail(
                truncatedVideo,
                new DirectWorkshopIdExtraction([], [], false),
                new BilibiliFakeShareAssessment(false, [], [], null),
                new BilibiliHarvestOptions(FetchDetailsAndPinnedComments: true)),
            "V2 ShouldFetchVideoDetail returns true for WatchLater 255-char truncated description");

        // 2. Non-pinned UP self-reply extraction (BilibiliApiClient.ExtractPinnedCommentMessage)
        using var replyDoc = JsonDocument.Parse("""
        {
          "upper": { "mid": 888001, "top": { "content": { "message": "欢迎加群交流" } } },
          "replies": [
            { "mid": 999999, "member": { "mid": "999999" }, "content": { "message": "路人评论 3999999999 不应提取" } },
            { "mid": 888001, "member": { "mid": "888001" }, "content": { "message": "✦ Steam 创意工坊：https://steamcommunity.com/sharedfiles/filedetails/?id=3853321008" } },
            {
              "mid": 777777,
              "content": { "message": "求小红车名字" },
              "replies": [
                { "mid": 888001, "content": { "message": "已经上传小红车了，直接搜结线之花，steam名我有吉士先走了" } }
              ]
            }
          ]
        }
        """);
        string? extractedReplyText = BilibiliApiClient.ExtractPinnedCommentMessage(replyDoc.RootElement, ownerMid: 888001);
        check(extractedReplyText is not null
            && extractedReplyText.Contains("3853321008", StringComparison.Ordinal)
            && extractedReplyText.Contains("我有吉士先走了", StringComparison.Ordinal)
            && !extractedReplyText.Contains("路人评论", StringComparison.Ordinal),
            $"V2 ExtractPinnedCommentMessage extracts pinned + non-pinned UP self-replies & sub-replies while ignoring other users (got '{extractedReplyText}')");

        // 3. Parenthetical ID promotion on Workshop-context line
        var parenVideo = MakeVideo(402, "BV1C21CzfEDj", "【动态壁纸】牧濑红莉栖-三战余烬",
            desc: "壁纸Steam Wallpaper Engine创意工坊：[命运石之门]牧濑红莉栖 · 三战余烬-昼夜变化·音频响应——原创(3849239058)");
        var parenIds = BilibiliHarvestMatcher.ExtractDirectWorkshopIds(parenVideo);
        check(parenIds.HasExplicitId && parenIds.ExplicitIds.SequenceEqual([3849239058UL]),
            $"V2 parenthetical Workshop ID on Steam/WE line promotes to ExplicitIds (got [{string.Join(",", parenIds.ExplicitIds)}])");

        // 4. Hidden multi-wallpaper compilation detection (numbered list & XX篇) -> SuspectedCompilation (NOT SuspectedFakeCloudOnly!)
        var numberedComp = MakeVideo(403, "BV1gzyDzREXD", "『Wallpaper Engine』精选4K动态壁纸",
            desc: "壁纸分享 夸克网盘 https://pan.quark.cn/s/comp123\n1. 风起之时 发布：作者A\n2. 星河入梦 发布：作者B\n3. 落日余晖 发布：作者C\n4. 晨雾微光 发布：作者D");
        var chapterComp = MakeVideo(404, "BV1fWkbzqEkS", "【加藤惠】篇 4K动态壁纸展示",
            desc: "夸克网盘 https://pan.quark.cn/s/megumi123");
        var parsedList = BilibiliHarvestMatcher.ParseCompilationItemList(numberedComp.Description);
        check(parsedList.SequenceEqual(["风起之时", "星河入梦", "落日余晖", "晨雾微光"])
            && BilibiliHarvestMatcher.ClassifyVideoSource(numberedComp) == BilibiliVideoClassification.SuspectedCompilation
            && BilibiliHarvestMatcher.ClassifyVideoSource(chapterComp) == BilibiliVideoClassification.SuspectedCompilation,
            $"V2 detects numbered-list & XX篇 hidden compilations into SuspectedCompilation (parsed={parsedList.Length})");

        // 5. Obvious Quark-farm template skips wasted pinned comment fetch
        var quarkFarm = MakeVideo(405, "BV1farm00001", "寒宵破云︱4K动态壁纸",
            desc: "夸夸链接 https://pan.quark.cn/s/farm123 原图来源：网络",
            ownerName: "每日动态壁纸推荐", ownerMid: 990001, duration: 15);
        check(!BilibiliHarvestCoordinator.ShouldFetchPinnedComment(
                quarkFarm,
                new DirectWorkshopIdExtraction([], [], false),
                new BilibiliHarvestOptions(FetchDetailsAndPinnedComments: true)),
            "V2 skips wasted pinned comment fetch on obvious Quark-farm templates");

        // 6. End-to-end verification of Truncated 255-char URL recovery, UP self-reply creator fusion, and Hidden Compilation bucketing!
        var wsTruncated = MakeItem(3855425344UL, "Dual Sovereign of the Stars — Flagship", creatorName: "StarMaker");
        var wsSelfReplyAuthor = MakeItem(3807105125UL, "4k 结线之花", creatorName: "我有吉士先走了", subs: 7608);
        var wsReupload = MakeItem(3823819706UL, "结线之花", creatorName: "RandomReuploader", subs: 142);

        var creatorReplyVideo = MakeVideo(406, "BV1emhb6QEXR", "结线之花 自制动态壁纸",
            desc: "Wallpaper Engine", ownerName: "璃落天", ownerMid: 888002, duration: 28);

        var bili = new V2MockBilibiliClient(
            videos: [truncatedVideo, creatorReplyVideo, numberedComp],
            details: new()
            {
                ["BV11MCyzoEbA"] = new BilibiliVideoDetail(401, "BV11MCyzoEbA", truncatedVideo.Title,
                    truncatedDesc255 + "\nSteam: https://steamcommunity.com/sharedfiles/filedetails/?id=3855425344",
                    "", "单机游戏", "UP", 1001, 30, ["动态壁纸"])
            },
            pinnedComments: new()
            {
                [406] = "已经上传小红车了，直接搜结线之花，steam名我有吉士先走了"
            });

        var gw = new V2MockWorkshopGateway(
            idResponses: new() { [wsTruncated.Id] = wsTruncated },
            searchResponses: new()
            {
                ["结线之花"] = [wsReupload, wsSelfReplyAuthor]
            });

        using var coord = new BilibiliHarvestCoordinator(bili, gw);
        await coord.AnalyzeVideosAsync(
            [truncatedVideo, creatorReplyVideo, numberedComp],
            new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: true, EnableCoverOcrFallback: false),
            null, null, CancellationToken.None);

        var rTrunc = coord.Items.Single(x => x.Key == "BV11MCyzoEbA");
        var rCreator = coord.Items.Single(x => x.Key == "BV1emhb6QEXR");
        var rComp = coord.Items.Single(x => x.Key == "BV1gzyDzREXD");

        check(rTrunc.Bucket == BilibiliHarvestBucket.HighConfidence
            && rTrunc.MatchedTier == BilibiliMatchTier.Tier1DirectId
            && rTrunc.SelectedWorkshopIds.SequenceEqual([wsTruncated.Id])
            && !gw.SearchedQueries.Any(q => q.Contains("Dual Sovereign", StringComparison.OrdinalIgnoreCase)),
            $"V2 WatchLater 255-char truncation recovers exact Steam URL at Stage 0 without wasted search (bucket={rTrunc.Bucket}, searched=[{string.Join(", ", gw.SearchedQueries)}])");

        check(rCreator.Bucket == BilibiliHarvestBucket.HighConfidence
            && rCreator.Candidates.Count >= 1
            && rCreator.Candidates[0].Item.Id == wsSelfReplyAuthor.Id
            && rCreator.Candidates[0].IsCreatorMatched
            && rCreator.SelectedWorkshopIds.SequenceEqual([wsSelfReplyAuthor.Id]),
            $"V2 UP self-reply Steam creator attribution ('我有吉士先走了') outranks reupload and auto-promotes to HighConfidence (top1={rCreator.Candidates.FirstOrDefault()?.Item.Id}, bucket={rCreator.Bucket})");

        check(rComp.Bucket == BilibiliHarvestBucket.SuspectedCompilation
            && !rComp.ShouldCleanup
            && rComp.ParsedCompilationItems.Length == 4,
            $"V2 hidden numbered compilation lands in SuspectedCompilation with 4 parsed items & ShouldCleanup=false (bucket={rComp.Bucket}, items={rComp.ParsedCompilationItems.Length})");

        check(BilibiliCompareViewModel.ResolveCardTemplate(rComp) == BilibiliCardTemplateKind.Compilation,
            "Parsed collection titles can be expanded even without a resolved Workshop ID");
        var pair = new BilibiliHarvestItem
        {
            Key = "pair", Video = creatorReplyVideo, Bucket = BilibiliHarvestBucket.NeedsReview,
            Candidates = [rCreator.Candidates[0], rTrunc.Candidates[0]], ShouldCleanup = true
        };
        ulong first = pair.Candidates[0].Item.Id, second = pair.Candidates[1].Item.Id;
        check(coord.TryToggleCandidate(pair, first) && !coord.TryToggleCandidate(pair, 0)
            && !coord.TrySelectCandidate(pair, 42) && pair.SelectedWorkshopIds.SequenceEqual([first])
            && coord.TryToggleCandidate(pair, second) && pair.SelectedWorkshopIds.SequenceEqual([second])
            && coord.TryToggleCandidate(pair, second) && pair.SelectedWorkshopIds.Count == 0
            && !pair.ShouldSubscribe && pair.ShouldCleanup,
            "Candidate toggles preserve a prior valid choice on rejection and expose removal only on deselection");
        pair.DirectIds = new([first, second], [], false);
        check(coord.TryToggleCandidate(pair, second) && coord.TryToggleCandidate(pair, first)
            && pair.SelectedWorkshopIds.SequenceEqual([second, first]) && coord.TryToggleCandidate(pair, second)
            && pair.SelectedWorkshopIds.SequenceEqual([first]) && pair.ShouldSubscribe,
            "Collection choices toggle independently, including after returning to one selection");
        foreach (int width in new[] { 920, 959, 1080, 1131, 1180, 1280, 1440, 1600 })
        {
            for (int n = 2; n <= 6; n++)
            {
                var (top, columns, height) = BilibiliCompareViewModel.ComparisonLayout(width - 72, n);
                double cellWidth = (width - 72 - (top ? 0 : 216) + 8) / columns - 8;
                check(cellWidth >= 156 && (n == 6 || columns == n) && height is >= 78 and <= 126
                    && (width != 920 || n < 4 || top) && (width < 1280 || n > 5 || !top),
                    $"Comparison fits {n} candidates at {width} DIP");
            }
        }
    }

    private static void RunV2RichMetadataAndCheckpointChecks(Action<bool, string> check)
    {
        // 1. BilibiliCompareViewModel pure trait/count/vote helpers (honest rating, no fake stars!)
        var traits = BilibiliCompareViewModel.ResolveFunctionalTraits(["Anime", "Customizable", "audio  responsive", "Approved", "HDR", "Girl"]);
        check(traits.HasFlag(WorkshopTrait.Customizable)
            && traits.HasFlag(WorkshopTrait.AudioResponsive)
            && traits.HasFlag(WorkshopTrait.Approved)
            && traits.HasFlag(WorkshopTrait.Hdr)
            && !traits.HasFlag(WorkshopTrait.PuppetWarp),
            "V2 ResolveFunctionalTraits extracts whitelisted traits and ignores generic genre tags");

        check(BilibiliCompareViewModel.FormatCompactCount(0, hasCount: false, englishOverride: false) == "—"
            && BilibiliCompareViewModel.FormatCompactCount(0, hasCount: null, englishOverride: false) == "—"
            && BilibiliCompareViewModel.FormatCompactCount(0, hasCount: true, englishOverride: false) == "0"
            && BilibiliCompareViewModel.FormatCompactCount(24540, hasCount: true, englishOverride: false) == "2.5万"
            && BilibiliCompareViewModel.FormatCompactCount(24540, hasCount: true, englishOverride: true) == "24.5K",
            "V2 FormatCompactCount renders — on missing stats and compact ZH/EN numerals on valid stats");

        var unrated = BilibiliCompareViewModel.FormatVoteSummary(0, 0, hasVoteCounts: false, englishOverride: false);
        var fewVotes = BilibiliCompareViewModel.FormatVoteSummary(8, 1, hasVoteCounts: true, englishOverride: false);
        var manyVotes = BilibiliCompareViewModel.FormatVoteSummary(980, 20, hasVoteCounts: true, englishOverride: true);
        check(!unrated.IsRated && unrated.CompactText == "暂无评价"
            && fewVotes.IsRated && fewVotes.CompactText == "8/9"
            && manyVotes.IsRated && manyVotes.CompactText == "98% (1K)",
            $"V2 FormatVoteSummary honestly displays Unrated/ratio/percentage (unrated='{unrated.CompactText}', few='{fewVotes.CompactText}', many='{manyVotes.CompactText}')");

        // 2. CheckpointStore round-trip persistence of ALL rich V2 metadata fields!
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-bili-v2cp-");
        try
        {
            var store = new BilibiliHarvestCheckpointStore(tempDir.FullName);
            var richWs = MakeItem(3850208941UL, "流萤-携漫天星光而来", creatorName: "炑月烟火", subs: 24540) with
            {
                Favorites = 9102,
                HasSubscriptionCount = true,
                HasFavoriteCount = true,
                HasVoteCounts = true,
                VotesUp = 420,
                VotesDown = 8,
                StarRating = 5.0,
                Tags = ["Scene", "3840 x 2160", "Everyone", "Customizable", "Audio Responsive"]
            };

            var harvestItem = new BilibiliHarvestItem
            {
                Key = "BV1v2cp00001",
                Video = MakeVideo(501, "BV1v2cp00001", "流萤-携漫天星光而来︱4K动态壁纸"),
                SourceClassification = BilibiliVideoClassification.GenuineSingleWallpaper,
                Bucket = BilibiliHarvestBucket.HighConfidence,
                MatchedTier = BilibiliMatchTier.Tier2CleanedTitle,
                Candidates =
                [
                    new RankedCandidateResult(richWs, 0.94f, 0.96f, 0.88f, false, false, true, ScreenshotMatchConfidence.High, "作者核验 · 封面 88%")
                    {
                        IsCreatorMatched = true
                    }
                ],
                ParsedCompilationItems = ["条目A", "条目B", "条目C"],
                ShouldSubscribe = true
            };
            harvestItem.SelectedWorkshopIds.Add(richWs.Id);

            var cp = new BilibiliHarvestCheckpoint(
                Version: BilibiliHarvestCheckpointStore.CurrentVersion,
                AccountMid: 123456,
                Mode: BilibiliCheckpointMode.BuiltIn,
                UpdatedUtc: DateTimeOffset.UtcNow,
                IsComplete: true,
                TotalQueuedVideos: 1,
                CompletedVideoCount: 1,
                SelectedSources: new BilibiliCheckpointSources(true, [], []),
                FilterState: new BilibiliCheckpointFilterState(null, null, 0, true),
                ActiveTab: BilibiliTabKey.HighConfidence,
                PendingVideoQueue: [],
                AnalyzedItems: [BilibiliHarvestCheckpointStore.ToSnapshot(harvestItem)]);

            store.Save(cp);
            var loaded = store.LoadForAccount(123456);
            check(loaded is not null && loaded.AnalyzedItems.Length == 1,
                "V2 checkpoint saves and reloads cleanly");

            var restored = BilibiliHarvestCheckpointStore.FromSnapshot(loaded!.AnalyzedItems[0]);
            var rc = restored.Candidates[0];
            var ri = rc.Item;
            check(ri.CreatorName == "炑月烟火"
                && ri.Subscriptions == 24540UL
                && ri.Favorites == 9102UL
                && ri.HasSubscriptionCount == true
                && ri.HasFavoriteCount == true
                && ri.HasVoteCounts == true
                && ri.VotesUp == 420u && ri.VotesDown == 8u
                && ri.StarRating == 5.0
                && ri.IsCustomizable
                && ri.IsAudioResponsive
                && ri.AgeRatingCode == "G"
                && rc.IsCreatorMatched
                && restored.ParsedCompilationItems.SequenceEqual(["条目A", "条目B", "条目C"]),
                "V2 checkpoint persists & restores CreatorName, Subs, Favorites, Votes, StarRating, IsCustomizable, IsAudioResponsive, IsCreatorMatched, and ParsedCompilationItems");
        }
        finally
        {
            if (tempDir.Exists) tempDir.Delete(recursive: true);
        }
    }

    private static BilibiliVideoItem MakeVideo(
        long aid,
        string bvid,
        string title,
        string desc = "",
        string ownerName = "测试UP",
        long ownerMid = 10001,
        int duration = 30,
        string category = "单机游戏") =>
        new(aid, bvid, title, "", desc, null, [], category, ownerName, ownerMid, duration, BilibiliSourceKind.WatchLater, "稍后再看", null);

    private static WorkshopRemoteItem MakeItem(ulong id, string title, string? creatorName = null, ulong subs = 1000) =>
        new(id, title, "", 76561198900000099UL, 1730000000u, 1735000000u, 52_000_000L, 100u, 2u, 0.95f, subs, subs / 3,
            ["Scene", "3840 x 2160", "Everyone", "Customizable"], "https://steamusercontent.com/prev.jpg",
            WallpaperContentRating.Everyone, "scene", "3840 x 2160", null, false, false)
        {
            CreatorName = creatorName,
            HasSubscriptionCount = true,
            HasFavoriteCount = true,
            HasVoteCounts = true
        };

    private sealed class DelegateHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request);
    }

    private sealed class V2MockBilibiliClient(
        IReadOnlyList<BilibiliVideoItem> videos,
        Dictionary<string, BilibiliVideoDetail>? details = null,
        Dictionary<long, string>? pinnedComments = null) : IBilibiliApiClient
    {
        public bool HasSavedSession => true;
        public bool IsLoggedIn => true;
        public Task<BilibiliQrGenerateResult> GenerateQrCodeAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<BilibiliQrPollResult> PollQrCodeAsync(string qrcodeKey, CancellationToken ct) => throw new NotSupportedException();
        public void Logout() { }
        public Task<BilibiliAccountInfo> GetAccountInfoAsync(CancellationToken ct) =>
            Task.FromResult(new BilibiliAccountInfo(1, "Mock", "", true));
        public Task<IReadOnlyList<BilibiliVideoItem>> GetWatchLaterAsync(CancellationToken ct) => Task.FromResult(videos);
        public Task<IReadOnlyList<BilibiliFavoriteFolder>> GetFavoriteFoldersAsync(long mid, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<BilibiliFavoriteFolder>>([]);
        public Task<BilibiliFavoritePage> GetFavoriteFolderItemsAsync(long mediaId, int page, int pageSize, CancellationToken ct) =>
            Task.FromResult(new BilibiliFavoritePage([], false, 0));
        public Task<BilibiliVideoDetail?> GetVideoDetailAsync(string bvid, CancellationToken ct) =>
            Task.FromResult(details is not null && details.TryGetValue(bvid, out var d) ? d : null);
        public Task<string?> GetPinnedCommentTextAsync(long aid, CancellationToken ct) =>
            Task.FromResult(pinnedComments is not null && pinnedComments.TryGetValue(aid, out var p) ? p : null);
        public Task<string?> GetPinnedCommentTextAsync(long aid, long ownerMid, CancellationToken ct) =>
            GetPinnedCommentTextAsync(aid, ct);
        public Task<byte[]?> DownloadCoverBytesAsync(string coverUrl, CancellationToken ct) =>
            Task.FromResult<byte[]?>(null);
        public Task<BilibiliCleanupResult> RemoveFromWatchLaterAsync(long aid, CancellationToken ct) =>
            Task.FromResult(new BilibiliCleanupResult(true, 0, "OK"));
        public Task<BilibiliCleanupResult> RemoveFromFavoriteFolderAsync(long aid, long mediaId, CancellationToken ct) =>
            Task.FromResult(new BilibiliCleanupResult(true, 0, "OK"));
    }

    private sealed class V2MockWorkshopGateway(
        Dictionary<ulong, WorkshopRemoteItem> idResponses,
        Dictionary<string, IReadOnlyList<WorkshopRemoteItem>> searchResponses) : IWorkshopSearchGateway
    {
        private int _searchCalls;
        private readonly ConcurrentBag<string> _searchedQueries = [];
        public int SearchCallCount => Volatile.Read(ref _searchCalls);
        public string[] SearchedQueries => _searchedQueries.ToArray();

        public Task<WorkshopSearchPage> SearchAsync(
            string query, WorkshopSearchSort sort, string? requiredTypeTag, WallpaperRatingFilter ratingFilter, uint page, CancellationToken ct)
        {
            Interlocked.Increment(ref _searchCalls);
            _searchedQueries.Add(query);
            if (searchResponses.TryGetValue(query, out var exact))
                return Task.FromResult(new WorkshopSearchPage(exact, (uint)exact.Count, page));
            foreach (var (k, v) in searchResponses)
            {
                if (query.Contains(k, StringComparison.OrdinalIgnoreCase) || k.Contains(query, StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new WorkshopSearchPage(v, (uint)v.Count, page));
            }
            return Task.FromResult(new WorkshopSearchPage([], 0, page));
        }

        public Task<WorkshopDetailsLookupResult> QueryByIdsAsync(
            IReadOnlyList<ulong> ids, bool expandCollections, IProgress<string>? progress, CancellationToken ct)
        {
            var found = new List<WorkshopRemoteItem>();
            var missing = new List<ulong>();
            foreach (ulong id in ids)
            {
                if (idResponses.TryGetValue(id, out var item)) found.Add(item);
                else missing.Add(id);
            }
            return Task.FromResult(new WorkshopDetailsLookupResult(found, missing.ToArray(), 0));
        }

        public Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct) => Task.FromResult<byte[]?>(null);
        public Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] encodedBytes, CancellationToken ct) => Task.FromResult<DecodedImageBuffer?>(null);
        public Task<WorkshopSubscribeResult> SubscribeAsync(IReadOnlyList<ulong> ids, bool expandCollections, bool triggerDownload, IProgress<int>? progress, CancellationToken ct) =>
            Task.FromResult(new WorkshopSubscribeResult(new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>()));
        public bool IsLocallyInstalled(ulong workshopId) => false;
        public string? GetCachedAuthorName(ulong ownerSteamId) => null;
    }

    private sealed class V2BatchMockWorkshopGateway(
        Dictionary<string, IReadOnlyList<WorkshopRemoteItem>> searchResponses) : IWorkshopSearchGateway
    {
        private int _batchCalls;
        public int BatchCallCount => Volatile.Read(ref _batchCalls);

        public Task<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>> BatchSearchGroupedAsync(
            IReadOnlyList<string> queries,
            int maxPerQuery,
            WorkshopSearchSort sort,
            string? requiredTypeTag,
            WallpaperRatingFilter ratingFilter,
            IProgress<string>? progress,
            CancellationToken ct)
        {
            Interlocked.Increment(ref _batchCalls);
            var map = new Dictionary<string, IReadOnlyList<WorkshopRemoteItem>>(StringComparer.OrdinalIgnoreCase);
            foreach (string q in queries)
                map[q] = searchResponses.TryGetValue(q, out var list) ? list.Take(maxPerQuery).ToArray() : [];
            return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>>(map);
        }

        public Task<WorkshopSearchPage> SearchAsync(
            string query, WorkshopSearchSort sort, string? requiredTypeTag, WallpaperRatingFilter ratingFilter, uint page, CancellationToken ct)
        {
            var items = searchResponses.TryGetValue(query, out var list) ? list : [];
            return Task.FromResult(new WorkshopSearchPage(items, (uint)items.Count, page));
        }

        public Task<WorkshopDetailsLookupResult> QueryByIdsAsync(
            IReadOnlyList<ulong> ids, bool expandCollections, IProgress<string>? progress, CancellationToken ct) =>
            Task.FromResult(new WorkshopDetailsLookupResult([], ids.ToArray(), 0));

        public Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct) => Task.FromResult<byte[]?>(null);
        public Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] encodedBytes, CancellationToken ct) => Task.FromResult<DecodedImageBuffer?>(null);
        public Task<WorkshopSubscribeResult> SubscribeAsync(IReadOnlyList<ulong> ids, bool expandCollections, bool triggerDownload, IProgress<int>? progress, CancellationToken ct) =>
            Task.FromResult(new WorkshopSubscribeResult(new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>()));
        public bool IsLocallyInstalled(ulong workshopId) => false;
        public string? GetCachedAuthorName(ulong ownerSteamId) => null;
    }
}
