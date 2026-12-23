using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class WorkshopBackendChecks
{
    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    public static void Run(Action<bool, string> check) =>
        RunAsync(check).GetAwaiter().GetResult();

    private static async Task RunAsync(Action<bool, string> check)
    {
        RunFacetCatalogChecks(check);
        RunUrlBuilderAndEnumChecks(check);
        RunNativePlanChecks(check);
        await RunSsrCollectionsAuthorAndPaginationChecks(check);
        await RunRateLimitChallengeAndFallbackChecks(check);
        await RunStickyChannelFailoverChecks(check);
        await RunWebApiAndDpapiVaultChecks(check);
        await RunGatewayDetailAndIsolationChecks(check);
    }

    private static void RunFacetCatalogChecks(Action<bool, string> check)
    {
        check(WorkshopFacetCatalog.Types.Count == 5
            && WorkshopFacetCatalog.Ratings.Count == 3
            && WorkshopFacetCatalog.Genres.Count >= 20
            && WorkshopFacetCatalog.Resolutions.Any(r => r.Tag == "1280 x 720")
            && WorkshopFacetCatalog.Resolutions.Any(r => r.Tag == "1920 x 1080")
            && WorkshopFacetCatalog.Resolutions.Any(r => r.Tag == "2560 x 1440")
            && WorkshopFacetCatalog.Resolutions.Any(r => r.Tag == "3840 x 2160")
            && WorkshopFacetCatalog.Resolutions.Any(r => r.Tag == "Ultrawide 3440 x 1440")
            && WorkshopFacetCatalog.Resolutions.Any(r => r.Tag == "Dual Monitor")
            && WorkshopFacetCatalog.Resolutions.Any(r => r.Tag == "Triple Monitor")
            && WorkshopFacetCatalog.Resolutions.Any(r => r.Tag == "Portrait")
            && WorkshopFacetCatalog.Resolutions.Any(r => r.Tag == "Dynamic resolution")
            && WorkshopFacetCatalog.Traits.Any(t => t.Tag == "Audio Responsive")
            && WorkshopFacetCatalog.Traits.Any(t => t.Tag == "Customizable")
            && WorkshopFacetCatalog.Traits.Any(t => t.Tag == "Approved")
            && WorkshopFacetCatalog.Traits.Any(t => t.Tag == "HDR")
            && WorkshopFacetCatalog.Traits.Any(t => t.Tag == "Media Integration"),
            "WorkshopFacetCatalog covers official types, ratings, 20+ genres, resolutions, and traits");

        check(WorkshopFacetCatalog.GetDisplayName("Scene", preferChinese: true) == "场景"
            && WorkshopFacetCatalog.GetDisplayName("Scene", preferChinese: false) == "Scene"
            && WorkshopFacetCatalog.TryGetByTag("1920x1080", out var fhd) && fhd?.Tag == "1920 x 1080"
            && WorkshopFacetCatalog.TryGetByTag("Ultrawide", out var uw) && uw?.AspectRatio == "21:9"
            && WorkshopFacetCatalog.GetDisplayName("UnknownCustomTag", preferChinese: true) == "UnknownCustomTag",
            "WorkshopFacetCatalog bilingual lookup normalizes resolution spacing and aliases");

        var rec1080 = WorkshopFacetCatalog.RecommendResolutionTagsForMonitor(1920, 1080);
        var rec2k = WorkshopFacetCatalog.RecommendResolutionTagsForMonitor(2560, 1440);
        var rec4k = WorkshopFacetCatalog.RecommendResolutionTagsForMonitor(3840, 2160);
        var recUw = WorkshopFacetCatalog.RecommendResolutionTagsForMonitor(3440, 1440);
        var dualFilter = WorkshopFacetCatalog.BuildMonitorResolutionFilter(5120, 1440);
        var portraitFilter = WorkshopFacetCatalog.BuildMonitorResolutionFilter(1080, 1920);
        var emptyRec = WorkshopFacetCatalog.RecommendResolutionTagsForMonitor(0, 0);

        check(rec1080.SequenceEqual(["1920 x 1080", "Dynamic resolution"])
            && rec2k.SequenceEqual(["2560 x 1440", "Dynamic resolution"])
            && rec4k.SequenceEqual(["3840 x 2160", "Dynamic resolution"])
            && recUw.SequenceEqual(["Ultrawide 3440 x 1440", "Dynamic resolution"])
            && dualFilter.IncludeMultiMonitor && dualFilter.AspectRatios.SequenceEqual(["32:9"])
            && dualFilter.Tags.Contains("Dual 5120 x 1440") && dualFilter.Tags.Contains("Dual Monitor")
            && portraitFilter.IncludePortrait && portraitFilter.AspectRatios.SequenceEqual(["9:16"])
            && portraitFilter.Tags.Contains("Portrait 1080 x 1920") && portraitFilter.Tags.Contains("Portrait")
            && emptyRec.SequenceEqual(["Dynamic resolution"]),
            "WorkshopFacetCatalog recommends accurate resolution tags and aspect filters for monitor dimensions");
    }

    private static void RunUrlBuilderAndEnumChecks(Action<bool, string> check)
    {
        // Lock Steamworks EUGCQuery vs Web API EPublishedFileQueryType collision invariants.
        check((int)SteamUgcQueryType.RankedByTotalUniqueSubscriptions == 12
            && (int)SteamWebApiQueryType.RankedByTotalUniqueSubscriptions == 9
            && (int)SteamUgcQueryType.RankedByTextSearch == 11
            && (int)SteamWebApiQueryType.RankedByTextSearch == 12
            && (int)SteamUgcQueryType.RankedByLastUpdatedDate == 19
            && (int)SteamWebApiQueryType.RankedByLastUpdatedDate == 21
            && (int)SteamWebApiQueryType.RankedByInappropriateContentRating == 19,
            "SteamUgcQueryType and SteamWebApiQueryType maintain isolated official integer mappings");

        check(WorkshopSubscriptions.NativeMatchingTypeCollections == 3
            && WorkshopSsrParser.WorkshopFileTypeCollection == 2
            && WorkshopWebApiClient.WebApiMatchingFileTypeCollections == 1,
            "Collection type constants stay isolated (Native Matching=3, FileType=2, WebAPI Matching=1)");

        var multiQuery = new WorkshopSearchQuery
        {
            SearchText = "cyber",
            ExcludedTerms = ["blur", "low fps"],
            WallpaperTypes = ["Scene", "Video"],
            RequiredTags = ["Audio Responsive"],
            Categories = ["Anime"],
            ExcludedTags = ["Horror"],
            RequiredTagGroups = [new(["HDR", "Customizable"])],
            RatingFilter = WallpaperRatingFilter.Everyone,
            Sort = WorkshopBrowseSort.MostFavorited,
            TrendDays = 30,
            Page = 2
        };
        string ssrUrl = WorkshopSsrParser.BuildBrowseUrl(multiQuery, out var reasons, out string? notice);
        check(ssrUrl.Contains("section=readytouseitems", StringComparison.Ordinal)
            && ssrUrl.Contains("browsesort=mostfavorited", StringComparison.Ordinal)
            && ssrUrl.Contains("actualsort=mostfavorited", StringComparison.Ordinal)
            && ssrUrl.Contains("p=2&numperpage=30", StringComparison.Ordinal)
            && ssrUrl.Contains("days=30", StringComparison.Ordinal)
            && ssrUrl.Contains("searchtext=cyber%20-blur%20-%22low%20fps%22", StringComparison.Ordinal)
            && ssrUrl.Contains("requiredtags[]=Audio%20Responsive", StringComparison.Ordinal)
            && ssrUrl.Contains("requiredtags[]=Anime", StringComparison.Ordinal)
            && !ssrUrl.Contains("requiredtags[]=Scene", StringComparison.Ordinal)
            && ssrUrl.Contains("excludedtags[]=Horror", StringComparison.Ordinal)
            && ssrUrl.Contains("excludedtags[]=Questionable", StringComparison.Ordinal)
            && ssrUrl.Contains("excludedtags[]=Mature", StringComparison.Ordinal)
            && reasons.HasFlag(WorkshopDowngradeReason.TagGroupsOrUnsupported)
            && !string.IsNullOrWhiteSpace(notice),
            $"SSR BuildBrowseUrl forwards multi-tags, exclusions, negative terms, days, mostfavorited, and flags OR downgrade ({ssrUrl})");

        string colUrl = WorkshopSsrParser.BuildBrowseUrl(
            new WorkshopSearchQuery { Mode = WorkshopBrowseMode.Collections, Sort = WorkshopBrowseSort.TrendingMonth, Page = 1 },
            out _, out _);
        check(colUrl.Contains("section=collections", StringComparison.Ordinal)
            && colUrl.Contains("browsesort=trend", StringComparison.Ordinal)
            && colUrl.Contains("days=30", StringComparison.Ordinal),
            "SSR BuildBrowseUrl emits section=collections and trend days for collections mode");

        string authorUrl = WorkshopSsrParser.BuildBrowseUrl(
            new WorkshopSearchQuery { Mode = WorkshopBrowseMode.AuthorPublished, AuthorSteamId = 76561198972712794UL, Page = 3 },
            out _, out _);
        check(authorUrl.Contains("/profiles/76561198972712794/myworkshopfiles/?appid=431960&browsefilter=myfiles", StringComparison.Ordinal)
            && authorUrl.Contains("p=3&numperpage=30", StringComparison.Ordinal),
            "SSR BuildBrowseUrl emits /myworkshopfiles/?appid=431960&browsefilter=myfiles for author mode");

        // 30 vs 50 pagination math checks (fixes historical premature Next Page disable bug).
        check(WorkshopPagination.ComputeTotalPages(42u, WorkshopPagination.HttpSsrPageSize) == 2u
            && WorkshopPagination.CanGoNext(1u, WorkshopPagination.HttpSsrPageSize, 42u)
            && !WorkshopPagination.CanGoNext(2u, WorkshopPagination.HttpSsrPageSize, 42u)
            && WorkshopPagination.ComputeTotalPages(42u, WorkshopPagination.NativeSteamPageSize) == 1u
            && !WorkshopPagination.CanGoNext(1u, WorkshopPagination.NativeSteamPageSize, 42u)
            && WorkshopPagination.CanGoNext(5u, 25u, 120u, nextCursor: "cursor-next"),
            "Pagination math accurately distinguishes HTTP SSR (30), Native (50), and Web API cursor pages");
    }

    private static void RunNativePlanChecks(Action<bool, string> check)
    {
        var createdAfter = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var updatedBefore = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

        var plan = WorkshopSubscriptions.BuildNativeRequestPlan(new WorkshopSearchQuery
        {
            SearchText = "rain",
            WallpaperTypes = ["Scene", "Video"],
            RequiredTags = ["Anime"],
            RequiredTagGroups = [new(["HDR", "Customizable"])],
            ExcludedTags = ["Horror"],
            RatingFilter = WallpaperRatingFilter.Everyone,
            CreatedRange = new WorkshopDateRange(AfterUtc: createdAfter),
            UpdatedRange = new WorkshopDateRange(BeforeUtc: updatedBefore),
            Sort = WorkshopBrowseSort.MostFavorited,
            IncludeAdditionalPreviews = true,
            IncludeLongDescription = true,
            IncludeChildren = true
        });

        check(plan.QueryType == SteamUgcQueryType.RankedByTotalUniqueSubscriptions
            && (int)plan.QueryType == 12
            && plan.MatchingUgcType == WorkshopSubscriptions.NativeMatchingTypeItems
            && plan.RequiredTags.SequenceEqual(["Anime"])
            && plan.RequiredTagGroups.Length == 2
            && plan.RequiredTagGroups[0].SequenceEqual(["Scene", "Video"])
            && plan.RequiredTagGroups[1].SequenceEqual(["HDR", "Customizable"])
            && plan.ExcludedTags.Contains("Horror")
            && plan.ExcludedTags.Contains("Questionable")
            && plan.ExcludedTags.Contains("Mature")
            && plan.CreatedAfterUnix == (uint)createdAfter.ToUnixTimeSeconds()
            && plan.UpdatedBeforeUnix == (uint)updatedBefore.ToUnixTimeSeconds()
            && plan.ReturnAdditionalPreviews && plan.ReturnLongDescription && plan.ReturnChildren
            && plan.DowngradeReasons.HasFlag(WorkshopDowngradeReason.MostFavoritedUnavailable),
            "Native query plan builds OR tag groups, date bounds, preview/longDesc/children flags, and honest MostFavorited downgrade");

        var colPlan = WorkshopSubscriptions.BuildNativeRequestPlan(new WorkshopSearchQuery
        {
            Mode = WorkshopBrowseMode.Collections,
            Sort = WorkshopBrowseSort.LastUpdated
        });
        check(colPlan.MatchingUgcType == 3
            && colPlan.AllowCollectionsInOutput
            && colPlan.QueryType == SteamUgcQueryType.RankedByLastUpdatedDate
            && (int)colPlan.QueryType == 19,
            "Native collections plan uses MatchingType=3 and LastUpdated=19");

        var authorPlan = WorkshopSubscriptions.BuildNativeRequestPlan(new WorkshopSearchQuery
        {
            Mode = WorkshopBrowseMode.AuthorPublished,
            AuthorSteamId = 76561198972712794UL,
            Sort = WorkshopBrowseSort.TopRated
        });
        check(authorPlan.AccountId32 == 1012447066u
            && authorPlan.UserListType == WorkshopSubscriptions.NativeUserUgcListPublished
            && authorPlan.UserListSortOrder == WorkshopSubscriptions.NativeUserSortVoteScoreDesc,
            "Native author plan converts SteamID64 to AccountID32 and uses Published=0 with VoteScoreDesc sort");
    }

    private static async Task RunSsrCollectionsAuthorAndPaginationChecks(Action<bool, string> check)
    {
        string? lastRequestedUrl = null;
        string ssrCollectionsHtml = BuildSsrHtml(
            queryKeyName: "workshop_browse",
            echoedSort: "trend",
            totalCount: 42,
            results:
            [
                new
                {
                    publishedfileid = "3900000001",
                    creator = "76561198972712794",
                    consumer_appid = 431960,
                    file_type = 2,
                    banned = false,
                    title = "Best 4K Collection",
                    short_description = "Curated pack",
                    file_size = "0",
                    subscriptions = 1200,
                    favorited = 450,
                    num_children = 14,
                    children = new[] { new { publishedfileid = "3900000101" }, new { publishedfileid = "3900000102" } },
                    tags = new[] { new { tag = "Everyone" } }
                },
                new
                {
                    publishedfileid = "3900000002",
                    creator = "76561198433229076",
                    consumer_appid = 431960,
                    file_type = 0,
                    banned = false,
                    title = "Higher Fav Item",
                    short_description = "Scene item",
                    file_size = "5000000",
                    subscriptions = 500,
                    favorited = 999,
                    previews = new object[]
                    {
                        new { preview_type = 0, url = "https://images.steamusercontent.com/ugc/prev1/" },
                        new { preview_type = 1, youtubevideoid = "dQw4w9WgXcQ" }
                    },
                    tags = new[] { new { tag = "Scene" }, new { tag = "Everyone" } }
                }
            ]);

        string ssrHonoredFavHtml = BuildSsrHtml(
            queryKeyName: "workshop_browse",
            echoedSort: "mostfavorited",
            totalCount: 2,
            results:
            [
                new
                {
                    publishedfileid = "3900000010",
                    creator = "76561198972712794",
                    consumer_appid = 431960,
                    file_type = 0,
                    title = "Fav First",
                    file_size = "1000",
                    subscriptions = 100,
                    favorited = 900,
                    tags = new[] { new { tag = "Everyone" } }
                }
            ]);

        string legacyAuthorHtml = """
            <html><body>
              <div class="workshopBrowsePagingInfo">Showing 1-1 of 1 entries</div>
              <div class="workshopItem">
                <a data-publishedfileid="3900000050" href="https://steamcommunity.com/sharedfiles/filedetails/?id=3900000050"></a>
                <img class="workshopItemPreviewImage" src="https://images.steamusercontent.com/ugc/a/prev/" />
                <div class="workshopItemTitle">Author Work One</div>
                <div class="workshopItemAuthorName">by <a href="https://steamcommunity.com/profiles/76561198972712794">TestAuthor</a></div>
              </div>
            </body></html>
            """;

        using var handler = new StubHttpHandler((req, _) =>
        {
            string url = req.RequestUri!.ToString();
            lastRequestedUrl = url;

            if (url.Contains("GetPublishedFileDetails/v1/", StringComparison.OrdinalIgnoreCase))
            {
                string details = """
                    { "response": { "publishedfiledetails": [
                      { "publishedfileid": "3900000050", "result": 1, "consumer_app_id": 431960, "title": "Author Work One",
                        "creator": "76561198972712794", "file_size": "2048", "subscriptions": 300, "favorited": 120,
                        "tags": [ { "tag": "Scene" }, { "tag": "Everyone" } ] }
                    ] } }
                    """;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(details, Encoding.UTF8, "application/json")
                });
            }

            if (url.Contains("/myworkshopfiles/", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(legacyAuthorHtml, Encoding.UTF8, "text/html") });

            if (url.Contains("honored=1", StringComparison.OrdinalIgnoreCase) || url.Contains("searchtext=honored", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ssrHonoredFavHtml, Encoding.UTF8, "text/html") });

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ssrCollectionsHtml, Encoding.UTF8, "text/html") });
        });

        var gateway = new LiveWorkshopBrowserGateway(
            engineExecutable: null,
            isLocallyInstalled: _ => false,
            getCachedAuthorName: _ => null,
            backendHandlers: new WorkshopBrowserBackendHandlers { HttpHandlerOverride = handler });

        WorkshopSubscriptions.ResetHttpBrowseCircuitForTesting();
        try
        {
            // Collections mode preserves file_type == 2, CreatorName, NumChildren, ChildIds, and SSR PageSize = 30.
            var colPage = await gateway.BrowseCollectionsAsync(
                new WorkshopSearchQuery { RatingFilter = WallpaperRatingFilter.Everyone, Page = 1 },
                CancellationToken.None);
            check(colPage.BackendSource == WorkshopSearchBackend.HttpSsr
                && colPage.PageSize == WorkshopPagination.HttpSsrPageSize
                && colPage.TotalMatching == 42
                && colPage.TotalPages == 2
                && colPage.HasNextPage
                && colPage.Items.Count == 2
                && colPage.Items[0].IsCollection
                && colPage.Items[0].NumChildren == 14
                && colPage.Items[0].ChildIds?.Count == 2
                && colPage.Items[0].CreatorName == "AuthorAlpha"
                && colPage.Items[1].Previews.Count == 2
                && colPage.Items[1].Previews[1].Kind == WorkshopPreviewKind.YouTubeVideo,
                "Collections SSR preserves file_type==2, CreatorName, children, previews, and PageSize=30 with HasNextPage=true for 42 matches");

            // Items mode skips file_type == 2 and verifies MostFavorited downgrade sorting when SSR echoes 'trend'.
            var favDowngradePage = await gateway.BrowseAsync(
                new WorkshopSearchQuery { Sort = WorkshopBrowseSort.MostFavorited, RatingFilter = WallpaperRatingFilter.Everyone, Page = 1 },
                CancellationToken.None);
            check(favDowngradePage.Items.Count == 1
                && favDowngradePage.Items[0].Id == 3900000002UL
                && favDowngradePage.DowngradeReasons.HasFlag(WorkshopDowngradeReason.MostFavoritedUnavailable)
                && !string.IsNullOrWhiteSpace(favDowngradePage.DowngradeNotice),
                "Items SSR skips file_type==2 and flags MostFavorited downgrade when SSR does not echo mostfavorited");

            // When SSR echoes mostfavorited, no MostFavoritedUnavailable downgrade is emitted.
            var favHonoredPage = await gateway.BrowseAsync(
                new WorkshopSearchQuery { SearchText = "honored", Sort = WorkshopBrowseSort.MostFavorited, RatingFilter = WallpaperRatingFilter.Everyone, Page = 1 },
                CancellationToken.None);
            check(!favHonoredPage.DowngradeReasons.HasFlag(WorkshopDowngradeReason.MostFavoritedUnavailable)
                && favHonoredPage.Items.Count == 1,
                "Items SSR clears MostFavorited downgrade when SSR explicitly echoes mostfavorited");

            // AuthorPublished mode routes to /myworkshopfiles/ and hydrates legacy DOM cards.
            var authorPage = await gateway.GetAuthorPublishedAsync(
                76561198972712794UL,
                new WorkshopSearchQuery { RatingFilter = WallpaperRatingFilter.Everyone },
                CancellationToken.None);
            check(authorPage.BackendSource == WorkshopSearchBackend.HttpSsr
                && authorPage.Items.Count == 1
                && authorPage.Items[0].Id == 3900000050UL
                && authorPage.Items[0].CreatorName == "TestAuthor"
                && (lastRequestedUrl?.Contains("GetPublishedFileDetails", StringComparison.OrdinalIgnoreCase) == true),
                "AuthorPublished mode fetches /myworkshopfiles/ legacy DOM and hydrates CreatorName via details API");
        }
        finally
        {
            WorkshopSubscriptions.ResetHttpBrowseCircuitForTesting();
        }
    }

    private static async Task RunRateLimitChallengeAndFallbackChecks(Action<bool, string> check)
    {
        long fakeTickMs = 10_000;
        WorkshopSubscriptions.ClockTickMsOverrideForTesting = () => fakeTickMs;
        WorkshopSubscriptions.ResetHttpBrowseCircuitForTesting();
        try
        {
            // 1. HTTP 429 with Retry-After: 120 -> circuit open for 120s and falls back to native with real PageSize=50.
            using var rateLimitHandler = new StubHttpHandler((_, _) =>
            {
                var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                resp.Headers.Add("Retry-After", "120");
                return Task.FromResult(resp);
            });

            var gateway429 = new LiveWorkshopBrowserGateway(
                engineExecutable: null,
                isLocallyInstalled: _ => false,
                getCachedAuthorName: _ => null,
                backendHandlers: new WorkshopBrowserBackendHandlers
                {
                    HttpHandlerOverride = rateLimitHandler,
                    NativeBrowseOverride = (q, _) => new WorkshopBrowsePage(
                        [],
                        TotalMatching: 42,
                        Page: q.NormalizedPage,
                        PageSize: WorkshopPagination.NativeSteamPageSize,
                        BackendSource: WorkshopSearchBackend.NativeSteamUgc)
                });

            var page429 = await gateway429.BrowseAsync(new WorkshopSearchQuery { SearchText = "test" }, CancellationToken.None);
            check(WorkshopSubscriptions.IsHttpRateLimited
                && WorkshopSubscriptions.IsHttpBrowseCircuitOpen
                && WorkshopSubscriptions.HttpBrowseCircuitRemainingMs == 120_000
                && page429.BackendSource == WorkshopSearchBackend.NativeSteamUgc
                && page429.PageSize == 50u
                && page429.TotalPages == 1u
                && page429.DowngradeReasons.HasFlag(WorkshopDowngradeReason.HttpCircuitFallbackToNative),
                "HTTP 429 Retry-After: 120 backs off for 120s and falls back cleanly to NativeSteamUgc (PageSize=50)");

            // Default Retry-After parsing when header is omitted -> 60s.
            using var plain429 = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            check(WorkshopSsrParser.ParseRetryAfter(plain429) == TimeSpan.FromSeconds(60),
                "ParseRetryAfter defaults to 60s when Retry-After header is absent");

            // 2. Challenge/CAPTCHA page immediately trips circuit and falls back to native (never bypassed).
            WorkshopSubscriptions.ResetHttpBrowseCircuitForTesting();
            using var challengeHandler = new StubHttpHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html><head><title>Just a moment...</title></head><body>cf-browser-verification verify you are human</body></html>", Encoding.UTF8, "text/html")
                }));

            var gatewayChallenge = new LiveWorkshopBrowserGateway(
                engineExecutable: null,
                isLocallyInstalled: _ => false,
                getCachedAuthorName: _ => null,
                backendHandlers: new WorkshopBrowserBackendHandlers
                {
                    HttpHandlerOverride = challengeHandler,
                    NativeBrowseOverride = (q, _) => new WorkshopBrowsePage(
                        [],
                        TotalMatching: 10,
                        Page: q.NormalizedPage,
                        PageSize: WorkshopPagination.NativeSteamPageSize,
                        BackendSource: WorkshopSearchBackend.NativeSteamUgc)
                });

            var pageChallenge = await gatewayChallenge.BrowseAsync(new WorkshopSearchQuery { SearchText = "cat" }, CancellationToken.None);
            check(WorkshopSubscriptions.IsHttpBrowseCircuitOpen
                && pageChallenge.BackendSource == WorkshopSearchBackend.NativeSteamUgc
                && pageChallenge.DowngradeReasons.HasFlag(WorkshopDowngradeReason.HttpCircuitFallbackToNative),
                "Anti-bot/CAPTCHA challenge page trips circuit immediately and falls back to native ISteamUGC");
        }
        finally
        {
            WorkshopSubscriptions.ClockTickMsOverrideForTesting = null;
            WorkshopSubscriptions.ResetHttpBrowseCircuitForTesting();
        }
    }

    private static async Task RunStickyChannelFailoverChecks(Action<bool, string> check)
    {
        using var sampleHandler = WorkshopSubscriptions.CreateWorkshopHttpHandlerForConfig(useProxy: true);
        check(sampleHandler.ConnectTimeout == TimeSpan.FromSeconds(4),
            $"Workshop HTTP cold-start ConnectTimeout is 4s (actual={sampleHandler.ConnectTimeout})");

        long fakeTickMs = 1_000;
        var attempts = new List<string>();
        string okSsr = BuildSsrHtml("workshop_browse", "trend", 0, []);

        WorkshopSubscriptions.ClockTickMsOverrideForTesting = () => fakeTickMs;
        WorkshopSubscriptions.ShouldAttemptDirectFallbackOverrideForTesting = () => true;
        WorkshopSubscriptions.HttpClientFactoryOverrideForTesting = useProxy =>
        {
            string label = useProxy ? "proxy" : "direct";
            var h = new StubHttpHandler((_, _) =>
            {
                attempts.Add(label);
                if (useProxy)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(okSsr, Encoding.UTF8, "text/html")
                });
            });
            return new HttpClient(h, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(8) };
        };
        WorkshopSubscriptions.ResetHttpBrowseCircuitForTesting();
        try
        {
            // First call: proxy fails (502) -> direct succeeds -> direct becomes sticky for 5 minutes.
            _ = await WorkshopSubscriptions.BrowseWorkshopHttpAsync(new WorkshopSearchQuery(), CancellationToken.None);
            check(attempts.SequenceEqual(["proxy", "direct"]) && WorkshopSubscriptions.IsDirectChannelPreferred,
                "Proxy failure falls back to Direct and remembers Direct as sticky preferred channel");

            // Second call within 5 minutes: goes straight to direct (0 proxy retries!).
            attempts.Clear();
            fakeTickMs += 60_000;
            _ = await WorkshopSubscriptions.BrowseWorkshopHttpAsync(new WorkshopSearchQuery(), CancellationToken.None);
            check(attempts.SequenceEqual(["direct"]),
                "Subsequent call within 5-minute sticky window tries Direct first without waiting on broken proxy");

            // After 5 minutes expire: probes proxy first again, then falls back to direct.
            attempts.Clear();
            fakeTickMs += 300_001;
            check(!WorkshopSubscriptions.IsDirectChannelPreferred,
                "Sticky Direct preference expires after 5 minutes");
            _ = await WorkshopSubscriptions.BrowseWorkshopHttpAsync(new WorkshopSearchQuery(), CancellationToken.None);
            check(attempts.SequenceEqual(["proxy", "direct"]),
                "After sticky window expires, proxy is probed first before falling back to direct");
        }
        finally
        {
            WorkshopSubscriptions.HttpClientFactoryOverrideForTesting = null;
            WorkshopSubscriptions.ShouldAttemptDirectFallbackOverrideForTesting = null;
            WorkshopSubscriptions.ClockTickMsOverrideForTesting = null;
            WorkshopSubscriptions.ResetHttpBrowseCircuitForTesting();
        }
    }

    private static async Task RunWebApiAndDpapiVaultChecks(Action<bool, string> check)
    {
        const string fakeKey = "TEST_FAKE_USER_KEY_DO_NOT_USE_1234";
        var keyOpts = new WorkshopApiKeyOptions(WorkshopApiKeyMode.UserProvidedOptional, fakeKey);

        check(!keyOpts.ToString().Contains(fakeKey, StringComparison.Ordinal)
            && !JsonSerializer.Serialize(new WorkshopSearchQuery { ApiKeyOptions = keyOpts }).Contains(fakeKey, StringComparison.Ordinal),
            "WorkshopApiKeyOptions redacts secret in ToString() and omits it from JSON serialization");

        var uri = WorkshopWebApiClient.BuildQueryFilesUri(
            new WorkshopSearchQuery
            {
                SearchText = "stars",
                Sort = WorkshopBrowseSort.MostSubscribed,
                Mode = WorkshopBrowseMode.Collections,
                RequestedPageSize = 25,
                Cursor = "*",
                IncludeAdditionalPreviews = true,
                IncludeChildren = true,
                ApiKeyOptions = keyOpts
            },
            out var apiQueryType,
            out uint effSize,
            out _,
            out _);

        string uriStr = uri.ToString();
        check(apiQueryType == SteamWebApiQueryType.RankedByTotalUniqueSubscriptions
            && (int)apiQueryType == 9
            && effSize == 25u
            && uriStr.Contains("query_type=9", StringComparison.Ordinal)
            && uriStr.Contains("filetype=1", StringComparison.Ordinal)
            && uriStr.Contains("numperpage=25", StringComparison.Ordinal)
            && uriStr.Contains("cursor=*", StringComparison.Ordinal)
            && uriStr.Contains("return_previews=1", StringComparison.Ordinal)
            && uriStr.Contains("return_children=1", StringComparison.Ordinal),
            "Web API QueryFiles/v1 URI maps MostSubscribed=9, Collections filetype=1, custom page size, and cursor=*");

        // Cursor deep pagination + non-leaking error handling.
        string webApiJson = """
            {
              "response": {
                "total": 120,
                "next_cursor": "AoIIP+cursor2==",
                "publishedfiledetails": [
                  {
                    "publishedfileid": "3910000001",
                    "result": 1,
                    "consumer_appid": 431960,
                    "file_type": 0,
                    "title": "Deep Paged Item",
                    "short_description": "Hi",
                    "creator": "76561198972712794",
                    "time_created": 1700000000,
                    "time_updated": 1700001000,
                    "file_size": "12345",
                    "subscriptions": 400,
                    "favorited": 80,
                    "vote_data": { "votes_up": 90, "votes_down": 10, "score": 0.9 },
                    "tags": [ { "tag": "Scene" }, { "tag": "Everyone" } ],
                    "previews": [ { "preview_type": 0, "url": "https://images.steamusercontent.com/ugc/p/" } ],
                    "children": [ { "publishedfileid": "3910000099" } ]
                  }
                ]
              }
            }
            """;

        string? capturedCursor = null;
        using var apiHandler = new StubHttpHandler((req, _) =>
        {
            capturedCursor = req.RequestUri!.Query;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(webApiJson, Encoding.UTF8, "application/json")
            });
        });

        var gw = new LiveWorkshopBrowserGateway(
            engineExecutable: null,
            isLocallyInstalled: _ => false,
            getCachedAuthorName: _ => null,
            backendHandlers: new WorkshopBrowserBackendHandlers { HttpHandlerOverride = apiHandler });

        var apiPage = await gw.BrowseAsync(new WorkshopSearchQuery
        {
            SearchText = "stars",
            Sort = WorkshopBrowseSort.LastUpdated,
            RequestedPageSize = 25,
            Cursor = "AoIIP+cursor1==",
            RatingFilter = WallpaperRatingFilter.Everyone,
            IncludeAdditionalPreviews = true,
            ApiKeyOptions = keyOpts
        }, CancellationToken.None);

        check(apiPage.BackendSource == WorkshopSearchBackend.UserWebApi
            && apiPage.PageSize == 25u
            && apiPage.NextCursor == "AoIIP+cursor2=="
            && apiPage.HasNextPage
            && apiPage.Items.Count == 1
            && apiPage.Items[0].Item.VotesUp == 90u
            && apiPage.Items[0].Item.HasVoteCounts == true
            && apiPage.Items[0].Previews.Count == 1
            && apiPage.Items[0].ChildIds?.SequenceEqual([3910000099UL]) == true
            && capturedCursor?.Contains("query_type=21", StringComparison.Ordinal) == true
            && capturedCursor.Contains("cursor=AoIIP%2Bcursor1%3D%3D", StringComparison.Ordinal),
            "Web API QueryFiles/v1 parses cursor pagination, LastUpdated=21, vote_data, previews, and children");

        // Error messages must never leak the user's API key.
        string? errMessage = null;
        try
        {
            await WorkshopWebApiClient.QueryFilesAsync(
                new WorkshopSearchQuery { ApiKeyOptions = keyOpts },
                (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)),
                CancellationToken.None);
        }
        catch (HttpRequestException ex)
        {
            errMessage = ex.Message;
        }
        check(errMessage is not null && !errMessage.Contains(fakeKey, StringComparison.Ordinal),
            "Web API error messages never leak user API key");

        // DPAPI round-trip (encrypts at rest on Windows; no plaintext on disk).
        if (OperatingSystem.IsWindows())
        {
            var tempDir = Directory.CreateTempSubdirectory("wallarchivist-apikey-vault-");
            try
            {
                WorkshopApiKeyVault.SaveApiKey(tempDir.FullName, fakeKey);
                byte[] onDisk = File.ReadAllBytes(WorkshopApiKeyVault.GetVaultPath(tempDir.FullName));
                string onDiskText = Encoding.UTF8.GetString(onDisk);
                check(WorkshopApiKeyVault.HasSavedApiKey(tempDir.FullName)
                    && !onDiskText.Contains(fakeKey, StringComparison.Ordinal)
                    && WorkshopApiKeyVault.LoadApiKey(tempDir.FullName) == fakeKey,
                    "WorkshopApiKeyVault encrypts API key with Windows DPAPI and round-trips cleanly");

                WorkshopApiKeyVault.ClearApiKey(tempDir.FullName);
                check(!WorkshopApiKeyVault.HasSavedApiKey(tempDir.FullName)
                    && WorkshopApiKeyVault.LoadApiKey(tempDir.FullName) is null,
                    "WorkshopApiKeyVault.ClearApiKey deletes encrypted key cleanly");
            }
            finally
            {
                if (tempDir.Exists) tempDir.Delete(recursive: true);
            }
        }
    }

    private static async Task RunGatewayDetailAndIsolationChecks(Action<bool, string> check)
    {
        var enrichedDetail = WorkshopBrowseItem.FromRemoteItem(
            new WorkshopRemoteItem(
                Id: 3920000001UL,
                Title: "Rich Item",
                CleanDescription: "Short",
                OwnerSteamId: 76561198972712794UL,
                CreatedUnix: 1700000000,
                UpdatedUnix: 1700002000,
                FileSizeBytes: 5000,
                VotesUp: 50,
                VotesDown: 2,
                Score: 0.96f,
                Subscriptions: 1000,
                Favorites: 300,
                Tags: ["Scene", "Everyone"],
                PreviewUrl: "https://images.steamusercontent.com/ugc/main/",
                Rating: WallpaperContentRating.Everyone,
                WallpaperType: "scene",
                Resolution: "3840 x 2160",
                SourceHint: null,
                IsSubscribedOnSteam: false,
                IsInstalledOnSteam: false),
            creatorNameOverride: "AuthorAlpha",
            additionalPreviews: [new("https://www.youtube.com/watch?v=abc123", "abc123", WorkshopPreviewKind.YouTubeVideo)],
            longDescription: "Full BBCode long description text.");

        using var colHandler = new StubHttpHandler(async (req, ct) =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("GetCollectionDetails/v1/", StringComparison.OrdinalIgnoreCase))
            {
                const string colJson = """{ "response": { "collectiondetails": [ { "publishedfileid": "3920000100", "result": 1, "children": [ { "publishedfileid": "3920000101" }, { "publishedfileid": "3920000102" } ] } ] } }""";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(colJson, Encoding.UTF8, "application/json")
                };
            }

            string body = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);
            var rows = new List<string>();
            if (body.Contains("3920000100", StringComparison.Ordinal))
                rows.Add("""{ "publishedfileid": "3920000100", "result": 1, "consumer_app_id": 431960, "title": "My Collection", "file_size": "0", "tags": [ { "tag": "Everyone" } ] }""");
            if (body.Contains("3920000101", StringComparison.Ordinal))
                rows.Add("""{ "publishedfileid": "3920000101", "result": 1, "consumer_app_id": 431960, "title": "G Kid", "file_size": "100", "tags": [ { "tag": "Scene" }, { "tag": "Everyone" } ] }""");
            if (body.Contains("3920000102", StringComparison.Ordinal))
                rows.Add("""{ "publishedfileid": "3920000102", "result": 1, "consumer_app_id": 431960, "title": "R18 Kid", "file_size": "200", "tags": [ { "tag": "Scene" }, { "tag": "Mature" } ] }""");

            string json = $$"""{ "response": { "publishedfiledetails": [ {{string.Join(",", rows)}} ] } }""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        var gateway = new LiveWorkshopBrowserGateway(
            engineExecutable: null,
            isLocallyInstalled: _ => false,
            getCachedAuthorName: _ => null,
            backendHandlers: new WorkshopBrowserBackendHandlers
            {
                HttpHandlerOverride = colHandler,
                NativeItemDetailOverride = (id, prev, longDesc, _, _) =>
                    id == 3920000001UL && prev && longDesc ? enrichedDetail : null
            });

        var detail = await gateway.GetItemDetailAsync(3920000001UL, true, true, false, CancellationToken.None);
        var childrenGOnly = await gateway.GetCollectionChildrenAsync(3920000100UL, 1u, WallpaperRatingFilter.Everyone, CancellationToken.None);

        check(gateway.Capabilities.SupportsCollections
            && gateway.Capabilities.SupportsAuthorPublished
            && gateway.Capabilities.SupportsTagGroupsOr
            && gateway.Capabilities.SupportsDateRanges
            && gateway.Capabilities.SupportsAdditionalPreviews
            && gateway.Capabilities.SupportsLongDescription
            && gateway.Capabilities.SupportsCursorPagination
            && !gateway.Capabilities.SupportsMostFavoritedNative
            && detail?.LongDescription == "Full BBCode long description text."
            && detail.Previews.Count == 1
            && childrenGOnly.BackendSource == WorkshopSearchBackend.HttpDetailsApi
            && childrenGOnly.Items.Count == 1
            && childrenGOnly.Items[0].Id == 3920000101UL
            && childrenGOnly.IsClientFiltered,
            "LiveWorkshopBrowserGateway exposes full capabilities, enriched item details, and rating-filtered collection children");

        // Verify terminal empty QueryFiles/v1 page clears next_cursor
        using var emptyStream = new MemoryStream(Encoding.UTF8.GetBytes("""{ "response": { "total": 0, "next_cursor": "cursor-should-clear", "publishedfiledetails": [] } }"""));
        var emptyPage = await WorkshopWebApiClient.ParseQueryFilesResponseAsync(
            emptyStream,
            new WorkshopSearchQuery { Cursor = "*" },
            50u,
            WorkshopDowngradeReason.None,
            null,
            CancellationToken.None);
        check(emptyPage.NextCursor is null && emptyPage.Items.Count == 0,
            "ParseQueryFilesResponseAsync clears next_cursor on terminal empty page (rawCount == 0)");
    }

    private static string BuildSsrHtml(string queryKeyName, string echoedSort, uint totalCount, object[] results)
    {
        string inner = JsonSerializer.Serialize(new
        {
            mutations = Array.Empty<object>(),
            queries = new object[]
            {
                new
                {
                    queryKey = new object[] { queryKeyName, new { appid = 431960, browse_sort = echoedSort } },
                    state = new
                    {
                        data = new
                        {
                            eresult = 1,
                            total_count = totalCount,
                            creator_player_link_details = new object[]
                            {
                                new { public_data = new { steamid = "76561198972712794", persona_name = "AuthorAlpha" } },
                                new { public_data = new { steamid = "76561198433229076", persona_name = "AuthorBeta" } }
                            },
                            results
                        }
                    }
                }
            }
        });
        string outer = JsonSerializer.Serialize(new
        {
            route = "/workshop/browse",
            renderContext = new { queryData = inner }
        });
        return $"<!DOCTYPE html><html><body><script type=\"application/json\" id=\"valve-ssr-data\">{outer}</script></body></html>";
    }
}
