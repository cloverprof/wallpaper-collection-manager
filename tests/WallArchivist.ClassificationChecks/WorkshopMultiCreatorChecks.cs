using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

/// <summary>
/// Comprehensive pure-.NET regression checks for Workshop v15 (P0 + P2):
/// G2 SquareGridMath, A1 identity parser, A4 fan-out & pacing, A5 alias budget trimming,
/// A6 native LibraryScan & continue-scan, A7 mid-flight 429 partial preservation,
/// private profile SSR detection, WorkshopResultMerge, directory scoring/discover,
/// client filter, creator book store, and preset round-trip persistence.
/// </summary>
internal static class WorkshopMultiCreatorChecks
{
    public static void Run(Action<bool, string> check)
    {
        RunSquareGridMathChecks(check);
        RunIdentityParserChecks(check);
        RunProfileXmlParserChecks(check);
        RunDirectoryAndDiscoverChecks(check);
        RunQueryPlannerChecks(check);
        RunClientFilterChecks(check);
        RunResultMergeChecks(check);
        RunPrivateProfileSsrChecks(check);
        RunCoordinatorMockChecksAsync(check).GetAwaiter().GetResult();
        RunPersistenceChecks(check);
        RunBlindReviewP1RegressionChecks(check);
    }

    private static void RunSquareGridMathChecks(Action<bool, string> check)
    {
        int[] counts = [0, 1, 29, 30, 31, 150];
        double[] offsets = [-100.0, 0.0, 50.0, 260.0, 1200.0, 99999.0];
        const double itemH = 256.0;
        const double gap = 10.0;
        const double stride = itemH + gap;

        for (int cols = 1; cols <= 7; cols++)
        {
            foreach (int count in counts)
            {
                double extent = SquareGridMath.ComputeExtentHeight(count, cols, itemH, gap);
                if (count == 0)
                    check(extent == 0.0, $"G2 SquareGridMath extent=0 for count=0 cols={cols}");
                else
                    check(extent >= itemH, $"G2 SquareGridMath positive extent for count={count} cols={cols}");

                foreach (double top in offsets)
                {
                    bool has = SquareGridMath.ComputeRange(top, 800.0, stride, cols, count, out int first, out int last);
                    if (count == 0 || top >= extent + stride)
                    {
                        if (count == 0)
                            check(!has && first == -1 && last == -1, $"G2 empty range for count=0 cols={cols}");
                        continue;
                    }
                    if (has)
                    {
                        check(first >= 0 && first % cols == 0, $"G2 first%cols==0 (cols={cols}, count={count}, top={top}, first={first})");
                        check(last >= first && last <= count - 1, $"G2 contiguous bounded range [{first},{last}] <= {count - 1}");
                    }
                }
            }
        }
    }

    private static void RunIdentityParserChecks(Action<bool, string> check)
    {
        var parsed = WorkshopCreatorInputParser.Parse(
            "76561198012345678, [U:1:12345], STEAM_0:1:500, https://steamcommunity.com/profiles/76561198099999999/myworkshopfiles/, https://steamcommunity.com/id/my_vanity_99/, https://steamcommunity.com/sharedfiles/filedetails/?id=3123456789, bareVanity, 新岛真不真");

        check(parsed.Length == 8, $"A1 parser extracts all 8 distinct inputs (got {parsed.Length})");
        check(parsed[0].Kind == WorkshopCreatorInputKind.SteamId64 && parsed[0].SteamId64 == 76561198012345678UL, "A1 SteamID64");
        check(parsed[1].Kind == WorkshopCreatorInputKind.SteamId64 && parsed[1].SteamId64 == WorkshopCreatorInputParser.SteamId64Base + 12345UL, "A1 Steam3 [U:1:n]");
        check(parsed[2].Kind == WorkshopCreatorInputKind.SteamId64 && parsed[2].SteamId64 == WorkshopCreatorInputParser.SteamId64Base + 1001UL, "A1 legacy STEAM_0:1:500");
        check(parsed[3].Kind == WorkshopCreatorInputKind.ProfileUrl && parsed[3].SteamId64 == 76561198099999999UL, "A1 /profiles/ URL");
        check(parsed[4].Kind == WorkshopCreatorInputKind.VanityUrl && parsed[4].Vanity == "my_vanity_99", "A1 /id/ vanity URL");
        check(parsed[5].Kind == WorkshopCreatorInputKind.ItemOwnerLookup && parsed[5].WorkshopItemId == 3123456789UL, "A1 item URL -> owner lookup");
        check(parsed[6].Kind == WorkshopCreatorInputKind.MaybeVanity && parsed[6].Vanity == "bareVanity", "A1 bare vanity marked MaybeVanity");
        check(parsed[7].Kind == WorkshopCreatorInputKind.FreeTextName && parsed[7].RawToken == "新岛真不真", "A1 CJK free-text name");

        var spaceIds = WorkshopCreatorInputParser.Parse("76561198012345678 76561198012345679");
        check(spaceIds.Length == 2 && spaceIds[0].SteamId64 == 76561198012345678UL && spaceIds[1].SteamId64 == 76561198012345679UL,
            "A1 space-separated SteamID64 list parses cleanly");

        check(WorkshopCreatorInputParser.TryDetectProfileUrl("https://steamcommunity.com/id/yoki/", out var profUrl)
            && profUrl.Kind == WorkshopCreatorInputKind.VanityUrl && profUrl.Vanity == "yoki",
            "A1 TryDetectProfileUrl recognizes vanity URL");
    }

    private static void RunProfileXmlParserChecks(Action<bool, string> check)
    {
        const string okXml = """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <profile>
              <steamID64>76561198012345678</steamID64>
              <steamID><![CDATA[新岛真不真]]></steamID>
              <privacyState>public</privacyState>
            </profile>
            """;
        var ok = SteamWorkshopCatalog.ParseProfileXml(okXml);
        check(ok.Status == WorkshopProfileStatus.Ok && ok.SteamId64 == 76561198012345678UL && ok.Persona == "新岛真不真",
            "Profile XML parser extracts public persona + ID64");

        const string privXml = """
            <profile>
              <steamID64>76561198012345679</steamID64>
              <steamID><![CDATA[abi toads]]></steamID>
              <privacyState>friendsonly</privacyState>
            </profile>
            """;
        var priv = SteamWorkshopCatalog.ParseProfileXml(privXml);
        check(priv.Status == WorkshopProfileStatus.Private && priv.SteamId64 == 76561198012345679UL && priv.Persona == "abi toads",
            "Profile XML parser flags private profile while keeping resolved ID64 + persona");

        var notFound = SteamWorkshopCatalog.ParseProfileXml("<response><error>The specified profile could not be found.</error></response>");
        check(notFound.Status == WorkshopProfileStatus.NotFound, "Profile XML parser detects NotFound");

        var htmlChallenge = SteamWorkshopCatalog.ParseProfileXml("<!DOCTYPE html><html><body>Just a moment...</body></html>");
        check(htmlChallenge.Status == WorkshopProfileStatus.Transient, "Profile XML parser flags HTML challenge as Transient");

        // Truncated >64KB profile XML (cut off inside trailing <groups>) still resolves cleanly via streaming XmlReader.
        string truncatedLongXml = okXml.Replace("</profile>", "<groups>" + new string('x', 5000));
        var truncatedRes = SteamWorkshopCatalog.ParseProfileXml(truncatedLongXml);
        check(truncatedRes.Status == WorkshopProfileStatus.Ok && truncatedRes.SteamId64 == 76561198012345678UL && truncatedRes.Persona == "新岛真不真",
            "Streaming profile XML parser resolves even when trailing XML is truncated at 64KB cap");
    }

    private static void RunDirectoryAndDiscoverChecks(Action<bool, string> check)
    {
        var dir = new WorkshopCreatorDirectory();
        var lib = new (ulong, string, int)[]
        {
            (76561198000000001UL, "新岛真不真", 12),
            (76561198000000002UL, "abi toads", 4)
        };
        var pinned = new[] { new WorkshopCreatorRef(76561198000000003UL, "abi_pinned", WorkshopCreatorSource.Pinned) };
        var recent = new[] { new WorkshopCreatorRef(76561198000000004UL, "BEE_WELL", WorkshopCreatorSource.Recent, LastSeenUtc: DateTimeOffset.UtcNow) };
        var session = new (ulong, string)[] { (76561198000000005UL, "abi_session") };

        dir.RebuildIfChanged(lib, pinned, recent, session, bookGeneration: 1);
        check(dir.EntryCount == 5, "Directory merges all 4 sources without duplicates");

        // Refreshed author name with identical counts must trigger rebuild (content-sensitive signature).
        var libRefreshed = new (ulong, string, int)[]
        {
            (76561198000000001UL, "新岛真不真_Renamed", 12),
            (76561198000000002UL, "abi toads", 4)
        };
        bool rebuilt = dir.RebuildIfChanged(libRefreshed, pinned, recent, session, bookGeneration: 1);
        check(rebuilt && dir.TryGetById(76561198000000001UL, out var renamedRef) && renamedRef.DisplayName == "新岛真不真_Renamed",
            "Directory rebuild signature detects refreshed names even when source entry counts are unchanged");

        var hits = dir.Query("abi");
        check(hits.Count == 3 && hits[0].SteamId64 == 76561198000000003UL && hits[1].SteamId64 == 76561198000000002UL,
            "Directory ranks Pinned > Library > Session on equal match tier");

        var page = new WorkshopBrowsePage(
            [
                MakeItem(1, "Item A", 76561198000000010UL, "yoki"),
                MakeItem(2, "Item B", 76561198000000011UL, "other"),
                MakeItem(3, "Item C", 76561198000000011UL, "other"),
                MakeItem(4, "Item D", 76561198000000012UL, "single_unrelated")
            ],
            4u, 1u, 30u);
        var discovered = WorkshopCreatorDirectory.DiscoverFromPage(page, "yoki");
        check(discovered.Count == 2
            && discovered[0].SteamId64 == 76561198000000010UL && discovered[0].Score == 100
            && discovered[1].SteamId64 == 76561198000000011UL && discovered[1].Score == 20,
            "DiscoverFromPage scores exact name 100, excludes 1-item unrelated owner, scores 2-item owner 20");
    }

    private static void RunQueryPlannerChecks(Action<bool, string> check)
    {
        var authors5 = Enumerable.Range(1, 5)
            .Select(i => new WorkshopCreatorRef(76561198000000100UL + (ulong)i, $"Author{i}"))
            .ToArray();

        // A5: 5 authors + 3-term multi-alias -> trimmed to floor(6/5)=1 term, <= 6 requests
        var q = new WorkshopSearchQuery { SearchText = "原神", Sort = WorkshopBrowseSort.TrendingWeek, Page = 1 };
        var planTrim = WorkshopCreatorQueryPlanner.BuildPlan(
            authors5, q, ["原神", "Genshin Impact", "げんしん"], useMultiAlias: true,
            workScope: false, workScopeTerms: null, nativeOnly: false);

        check(planTrim.Strategy == WorkshopCreatorFetchStrategy.ServerText, "A5 ServerText strategy selected");
        check(planTrim.SubQueries.Count == 5 && planTrim.SubQueries.Count <= WorkshopCreatorQueryPlanner.ServerTextRequestBudget,
            "A5 5 authors * 1 trimmed term = 5 <= 6 requests");
        check(planTrim.AliasesWereTrimmed && planTrim.EffectiveServerTerms.Count == 1 && planTrim.DroppedAliasTerms.Count == 2,
            "A5 alias trimming drops 2 terms and keeps primary keyword");
        check(planTrim.TrendSortCoerced && planTrim.EffectiveSort == WorkshopBrowseSort.MostRecent,
            "Planner coerces TrendingWeek to MostRecent in creator scope");

        // 2 authors + 3-term multi-alias -> 2 * 3 = 6 <= 6 (not trimmed)
        var planExact6 = WorkshopCreatorQueryPlanner.BuildPlan(
            authors5[..2], q, ["原神", "Genshin Impact", "げんしん"], useMultiAlias: true,
            workScope: false, workScopeTerms: null, nativeOnly: false);
        check(!planExact6.AliasesWereTrimmed && planExact6.SubQueries.Count == 6,
            "2 authors * 3 aliases = 6 fits exact ServerText budget without trimming");

        // Skip exhausted authors on page 3
        var knownPages = new Dictionary<ulong, uint> { [authors5[0].SteamId64] = 1u, [authors5[1].SteamId64] = 5u };
        var planSkip = WorkshopCreatorQueryPlanner.BuildPlan(
            authors5[..2], q with { Page = 3u }, null, false, false, null, false, knownPages);
        check(planSkip.SubQueries.Count == 1 && planSkip.SubQueries[0].AuthorSteamId == authors5[1].SteamId64,
            "Planner skips authors whose known page count is below requested page");

        // A6: nativeOnly -> LibraryScan DOP 1
        var planNative = WorkshopCreatorQueryPlanner.BuildPlan(
            authors5[..3], q, null, false, false, null, nativeOnly: true);
        check(planNative.Strategy == WorkshopCreatorFetchStrategy.LibraryScan && planNative.MaxDegreeOfParallelism == 1,
            "A6 nativeOnly switches to LibraryScan with DOP 1");

        // WorkScope -> LibraryScan with work + character terms
        var planWork = WorkshopCreatorQueryPlanner.BuildPlan(
            authors5[..2], q, null, false, workScope: true, workScopeTerms: ["原神", "Genshin", "胡桃", "Hu Tao"], nativeOnly: false);
        check(planWork.Strategy == WorkshopCreatorFetchStrategy.LibraryScan && planWork.ClientMatchTerms.Count == 4,
            "WorkScope switches to LibraryScan with expanded OR terms");
    }

    private static void RunClientFilterChecks(Action<bool, string> check)
    {
        var items = new[]
        {
            MakeItem(10, "胡桃 4K Dynamic", 76561198000000001UL, "A", WallpaperContentRating.Everyone, ["Scene", "3840 x 2160", "Anime"]),
            MakeItem(11, "胡桃 NSFW", 76561198000000001UL, "A", WallpaperContentRating.Mature, ["Scene", "3840 x 2160", "Mature"]),
            MakeItem(12, "雷电将军 Video", 76561198000000001UL, "A", WallpaperContentRating.Everyone, ["Video", "1920 x 1080", "Anime"], desc: "contains bannedword"),
            MakeItem(13, "Hu Tao Wallpaper", 76561198000000001UL, "A", WallpaperContentRating.Everyone, ["Scene", "3840 x 2160"])
        };

        var query = new WorkshopSearchQuery
        {
            RatingFilter = WallpaperRatingFilter.Everyone,
            ExcludedTerms = ["bannedword"],
            WallpaperTypes = ["Scene"]
        };
        var compiled = WorkshopCreatorClientFilter.Compile(query, ["胡桃", "Hu Tao"], verifyMatchTerms: true);
        var kept = WorkshopCreatorClientFilter.FilterPage(items, compiled);

        check(kept.Count == 2 && kept[0].Id == 10 && kept[1].Id == 13,
            "Client filter enforces G-only rating, Scene type, excluded terms, and normalized OR match terms");
    }

    private static void RunResultMergeChecks(Action<bool, string> check)
    {
        var b1 = new[] { MakeItem(1, "A1", 101, "A"), MakeItem(2, "A2", 101, "A"), MakeItem(3, "A3", 101, "A") };
        var b2 = new[] { MakeItem(4, "B1", 102, "B"), MakeItem(5, "B2", 102, "B") };
        var interleaved = WorkshopResultMerge.RoundRobinInterleave([b1, b2]);
        check(interleaved.Select(i => i.Id).SequenceEqual([1UL, 4UL, 2UL, 5UL, 3UL]),
            "WorkshopResultMerge round-robin interleaves fairly across authors");
    }

    private static void RunPrivateProfileSsrChecks(Action<bool, string> check)
    {
        const string privateHtml = "<div class=\"profile_private_info\">This profile is private.</div>";
        check(WorkshopSsrParser.IsPrivateProfileHtml(privateHtml), "IsPrivateProfileHtml detects private Steam profile HTML");

        var parsed = WorkshopSsrParser.ParseBrowseHtml(privateHtml);
        check(parsed.IsRecognizedSteamPage && parsed.Cards.Count == 0
            && parsed.EchoedBrowseSort == WorkshopSsrParser.PrivateProfileEchoSentinel,
            "ParseBrowseHtml flags private profile without throwing parse error");

        var reasons = WorkshopDowngradeReason.None;
        string? notice = null;
        WorkshopSsrParser.ApplyMostFavoritedVerification(WorkshopBrowseSort.MostRecent, parsed.EchoedBrowseSort, [], ref reasons, ref notice);
        check((reasons & WorkshopDowngradeReason.AuthorPrivateProfile) != 0,
            "ApplyMostFavoritedVerification propagates AuthorPrivateProfile flag");
    }

    private static async Task RunCoordinatorMockChecksAsync(Action<bool, string> check)
    {
        var authors3 = new[]
        {
            new WorkshopCreatorRef(76561198000000201UL, "Creator1"),
            new WorkshopCreatorRef(76561198000000202UL, "Creator2"),
            new WorkshopCreatorRef(76561198000000203UL, "Creator3")
        };

        // A4: 3 authors + keyword -> exactly 3 requests, DOP <= 2, >= 40ms stagger (scaled spacing for fast deterministic test), exact total Σ
        var mockA4 = new MockCreatorGateway((authorId, q, _) =>
        {
            uint total = authorId == authors3[0].SteamId64 ? 40u : authorId == authors3[1].SteamId64 ? 25u : 10u;
            var item = MakeItem(authorId % 1000 * 10 + q.Page, $"Work {authorId}", authorId, null);
            return Task.FromResult(new WorkshopBrowsePage([item], total, q.Page, 30u, BackendSource: WorkshopSearchBackend.HttpSsr));
        });
        var coordA4 = new WorkshopMultiCreatorSearchCoordinator(
            mockA4,
            isHttpRateLimited: () => false,
            isHttpCircuitOpen: () => false,
            minDispatchSpacing: TimeSpan.FromMilliseconds(45));

        var resA4 = await coordA4.SearchAsync(authors3, new WorkshopSearchQuery { SearchText = "cyberpunk", Sort = WorkshopBrowseSort.Relevance, Page = 1 });
        check(resA4.RequestsIssued == 3 && mockA4.MaxObservedConcurrency <= 2,
            $"A4 issued exactly 3 requests with DOP<=2 (issued={resA4.RequestsIssued}, maxDop={mockA4.MaxObservedConcurrency})");
        check(resA4.TotalIsExact && resA4.Combined.TotalMatching == 75u,
            $"A4 exact total sum = 40+25+10 = 75 (got {resA4.Combined.TotalMatching})");
        check(WorkshopMultiCreatorSearchCoordinator.ComputeMaxAuthorPages(resA4) == 2u,
            "A4 max author pages = ceil(40/30) = 2");
        check(mockA4.DispatchTicksMs.Count == 3
            && (mockA4.DispatchTicksMs[2] - mockA4.DispatchTicksMs[0]) >= 70,
            "A4 pacing enforces dispatch stagger across sub-queries");

        // Cache hit: second call issues 0 requests (A8)
        var resA4Cached = await coordA4.SearchAsync(authors3, new WorkshopSearchQuery { SearchText = "cyberpunk", Sort = WorkshopBrowseSort.Relevance, Page = 1 });
        check(resA4Cached.RequestsIssued == 0 && resA4Cached.Combined.Items.Count == 3,
            "A8 page cache serves identical query with 0 network requests");

        // A7: Mid-flight 429 on 2nd sub-query -> finished slice kept, pending marked RateLimited, zero auto-retry
        int callCountA7 = 0;
        var mockA7 = new MockCreatorGateway(async (authorId, q, ct) =>
        {
            int n = Interlocked.Increment(ref callCountA7);
            if (n == 1)
                return new WorkshopBrowsePage([MakeItem(501, "OkItem", authorId, null)], 12u, 1u, 30u, BackendSource: WorkshopSearchBackend.HttpSsr);
            await Task.Delay(10, ct);
            throw new WorkshopHttpRateLimitException(TimeSpan.FromSeconds(45));
        });
        var coordA7 = new WorkshopMultiCreatorSearchCoordinator(
            mockA7,
            isHttpRateLimited: () => false,
            isHttpCircuitOpen: () => false,
            minDispatchSpacing: TimeSpan.Zero);
        var resA7 = await coordA7.SearchAsync(authors3, new WorkshopSearchQuery { SearchText = "test", Page = 1 });
        check(resA7.Slices.Count == 3
            && resA7.Slices.Any(s => s.State == WorkshopCreatorSliceState.Ok && s.Items.Count == 1)
            && resA7.Slices.Any(s => s.State == WorkshopCreatorSliceState.RateLimited && s.RetryAfter is { TotalSeconds: >= 30 }),
            "A7 preserves finished slices and marks 429/pending slices as RateLimited with RetryAfter");
        check(callCountA7 <= 3, "A7 never auto-retries after HTTP 429");

        // A6: Native circuit open -> LibraryScan DOP 1 + ContinueLibraryScanAsync <= 8 requests
        int nativeCalls = 0;
        var mockA6 = new MockCreatorGateway((authorId, q, _) =>
        {
            Interlocked.Increment(ref nativeCalls);
            // Only page 2 has a matching item "target"
            var title = q.Page == 2 ? $"target match {authorId}" : $"other {q.Page}";
            return Task.FromResult(new WorkshopBrowsePage(
                [MakeItem(authorId % 100 * 100 + q.Page, title, authorId, null)],
                TotalMatching: 200u,
                Page: q.Page,
                PageSize: 50u,
                BackendSource: WorkshopSearchBackend.NativeSteamUgc));
        });
        var coordA6 = new WorkshopMultiCreatorSearchCoordinator(
            mockA6,
            isHttpRateLimited: () => false,
            isHttpCircuitOpen: () => true,
            minDispatchSpacing: TimeSpan.Zero);
        var resA6 = await coordA6.SearchAsync(authors3[..2], new WorkshopSearchQuery { SearchText = "target", Page = 1 });
        check(resA6.Plan.Strategy == WorkshopCreatorFetchStrategy.LibraryScan
            && resA6.Plan.MaxDegreeOfParallelism == 1
            && mockA6.MaxObservedConcurrency == 1
            && resA6.RequestsIssued <= WorkshopCreatorQueryPlanner.LibraryScanRequestBudget
            && resA6.Combined.Items.Count == 2,
            $"A6 LibraryScan finds client-filtered matches within <=8 requests at DOP=1 (issued={resA6.RequestsIssued}, matched={resA6.Combined.Items.Count})");

        // P1-5: HTTP(30/page) -> Native(50/page) flip mid-LibraryScan resumes by item offset (never skips items 61..100).
        bool circuitOpenFlip = false;
        int flipReq = 0;
        var flip429Mock = new MockCreatorGateway((authorId, q, _) =>
        {
            int call = Interlocked.Increment(ref flipReq);
            if (!circuitOpenFlip && call == 3)
            {
                // Page 1 (1..30) and Page 2 (31..60) succeeded on HTTP SSR; Page 3 trips 429 -> flip to Native (50/page).
                circuitOpenFlip = true;
                throw new WorkshopHttpRateLimitException(TimeSpan.FromSeconds(1));
            }
            uint pageSize = circuitOpenFlip ? WorkshopPagination.NativeSteamPageSize : WorkshopPagination.HttpSsrPageSize;
            var backend = circuitOpenFlip ? WorkshopSearchBackend.NativeSteamUgc : WorkshopSearchBackend.HttpSsr;
            uint start = (q.Page - 1u) * pageSize + 1u;
            var items = new List<WorkshopBrowseItem>((int)pageSize);
            for (uint idx = start; idx < start + pageSize && idx <= 120u; idx++)
            {
                string title = idx == 75 ? "rare_target_75" : $"filler_{idx}";
                items.Add(MakeItem(20_000UL + idx, title, authorId, "FlipCreator"));
            }
            return Task.FromResult(new WorkshopBrowsePage(items, TotalMatching: 120u, Page: q.Page, PageSize: pageSize, BackendSource: backend));
        });
        var coordFlip429 = new WorkshopMultiCreatorSearchCoordinator(
            flip429Mock,
            isHttpRateLimited: () => false,
            isHttpCircuitOpen: () => circuitOpenFlip,
            minDispatchSpacing: TimeSpan.Zero);

        var scan1 = await coordFlip429.SearchAsync(
            [authors3[0]],
            new WorkshopSearchQuery { SearchText = "rare_target_75", Page = 1 },
            workScope: true,
            workScopeTerms: ["rare_target_75"]);
        check(scan1.Slices[0].NextScanOffset == 60u && scan1.Slices[0].State == WorkshopCreatorSliceState.RateLimited,
            $"P1-5 scan1 stops at offset 60 on HTTP 429 (offset={scan1.Slices[0].NextScanOffset}, state={scan1.Slices[0].State})");

        var scan2 = await coordFlip429.ContinueLibraryScanAsync(scan1, new WorkshopSearchQuery { SearchText = "rare_target_75", Page = 1 });
        check(scan2.Slices[0].State == WorkshopCreatorSliceState.Ok
            && scan2.Combined.Items.Any(i => i.Id == 20_075UL),
            "P1-5 ContinueLibraryScanAsync after HTTP->Native flip resumes at item offset 60 (native page 2: 51..100), finds item #75, and clears RateLimited state");

        // P2: InvalidateAuthor refetches only the invalidated author; others hit cache (1 network call instead of 3).
        coordA4.InvalidateAuthor(authors3[1].SteamId64);
        var resSingleRetry = await coordA4.SearchAsync(authors3, new WorkshopSearchQuery { SearchText = "cyberpunk", Sort = WorkshopBrowseSort.Relevance, Page = 1 });
        check(resSingleRetry.RequestsIssued == 1,
            $"P2 InvalidateAuthor refetches only 1 author instead of all 3 (issued={resSingleRetry.RequestsIssued})");

        // P2: Skipped exhausted author stays Empty (not RateLimited) and retains knownAuthorTotals.
        var knownPagesMap = new Dictionary<ulong, uint> { [authors3[0].SteamId64] = 1u };
        var knownTotalsMap = new Dictionary<ulong, uint> { [authors3[0].SteamId64] = 15u };
        var resSkip = await coordA4.SearchAsync(
            authors3[..2],
            new WorkshopSearchQuery { SearchText = "cyberpunk", Sort = WorkshopBrowseSort.Relevance, Page = 2 },
            knownAuthorMaxPages: knownPagesMap,
            knownAuthorTotals: knownTotalsMap);
        check(resSkip.Slices[0].State == WorkshopCreatorSliceState.Empty && resSkip.Slices[0].AuthorTotal == 15u,
            "P2 skipped exhausted author stays Empty and preserves known AuthorTotal");
    }

    private static void RunBlindReviewP1RegressionChecks(Action<bool, string> check)
    {
        var repoRoot = CheckTestHelpers.FindRepoDirectory("WallArchivist", "Views", "WorkshopBrowserWindow.xaml");
        check(repoRoot is not null, "Locate repo root for Workshop v15 P1 regression checks");
        if (repoRoot is null) return;

        string viewsDir = Path.Combine(repoRoot.FullName, "WallArchivist", "Views");
        string xaml = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.xaml"));
        string xamlCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.xaml.cs"));
        string visualsCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Visuals.cs"));
        string navCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Navigation.cs"));
        string queueCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Queue.cs"));
        string creatorsCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Creators.cs"));
        string pickerCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.CreatorPicker.cs"));
        string shelvesCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.CreatorShelves.cs"));
        string ratingCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Rating.cs"));

        // P1-1: Folder view clears stale _visibleItems & SelectAll uses visible shelf items.
        check(creatorsCs.Contains("ClearVisibleItems();", StringComparison.Ordinal)
            && queueCs.Contains("EnumerateVisibleFolderShelfItems()", StringComparison.Ordinal),
            "P1-1: Folder view clears stale _visibleItems and SelectAll selects from visible folder shelves");

        // P1-2: ResolveGalleryAvailableWidth handles collapsed CardsRepeater in folder view.
        check(visualsCs.Contains("private double ResolveGalleryAvailableWidth()", StringComparison.Ordinal)
            && xamlCs.Contains("ResolveGalleryAvailableWidth()", StringComparison.Ordinal)
            && shelvesCs.Contains("ResolveGalleryAvailableWidth()", StringComparison.Ordinal)
            && xaml.Contains("x:Name=\"CreatorShelvesScroll\"", StringComparison.Ordinal)
            && xaml.Contains("SizeChanged=\"CardsRepeater_SizeChanged\"", StringComparison.Ordinal),
            "P1-2: Grid layout uses ResolveGalleryAvailableWidth() across Root_Loaded, ScheduleLayoutSync, shelves, and resize");

        // P1-3: OpenAuthorView(Y) with 1 scoped author X does not load X under Y's header.
        check(navCs.Contains("if (effectiveMode == WorkshopBrowseMode.AuthorPublished && singleAuthorId != 0)", StringComparison.Ordinal)
            && navCs.Contains("if (_scopedCreators.Count == 1 && _scopedCreators[0].SteamId64 != authorSteamId)", StringComparison.Ordinal),
            "P1-3: BuildCurrentQuery preserves explicit AuthorPublished target and OpenAuthorView replaces mismatched single scope");

        // P1-4: CreatorPicker keeps resolve spinner/error state in _pickerResolveStates across rebuilds.
        check(pickerCs.Contains("_pickerResolveStates[stateKey] = (true, null);", StringComparison.Ordinal)
            && pickerCs.Contains("_pickerResolveStates[stateKey] = (false, UiText.Get(\"未找到\"));", StringComparison.Ordinal)
            && !pickerCs.Contains("holder.RowSurface.Opacity = fullAndUnselected ? 0.45", StringComparison.Ordinal),
            "P1-4 & UX: CreatorPicker preserves resolve spinner/error state across RefreshCreatorPickerRows and avoids 0.45 glass text opacity");

        // P1-UX & P2: WE native copy, hit targets >= 30 DIP, hide teardown order.
        check(!xamlCs.Contains("仅看全年龄", StringComparison.Ordinal)
            && !ratingCs.Contains("公共场合模式（仅全年龄）", StringComparison.Ordinal)
            && !xaml.Contains("CreatorScopeClearButton\" Width=\"28\"", StringComparison.Ordinal)
            && !xaml.Contains("PasteHintActionButton\" Height=\"26\"", StringComparison.Ordinal)
            && shelvesCs.IndexOf("CreatorShelvesRepeater.ItemsSource = null;", StringComparison.Ordinal)
               < shelvesCs.IndexOf("_creatorShelfFactory?.Clear();", StringComparison.Ordinal),
            "P1-UX & P2: WE-native copy, >=30 DIP hit targets, and ClearCreatorShelvesForHide detaches ItemsSource before clearing pool");
    }

    private static void RunPersistenceChecks(Action<bool, string> check)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "wa-creator-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using (var book = new WorkshopCreatorBookStore(tempDir))
            {
                book.SetPinned(76561198000000301UL, "PinnedOne", true);
                book.RecordRecent(76561198000000302UL, "RecentTwo");
                book.Flush();
            }
            using (var reloaded = new WorkshopCreatorBookStore(tempDir))
            {
                var doc = reloaded.Load();
                check(doc.Pinned.Length == 1 && doc.Pinned[0].Id == 76561198000000301UL && doc.Pinned[0].Name == "PinnedOne",
                    "CreatorBookStore persists and reloads pinned creators via AppStoresJsonContext");
                check(doc.Recent.Length == 1 && doc.Recent[0].Id == 76561198000000302UL,
                    "CreatorBookStore persists and reloads recent creators");
            }

            // Preset persistence round-trip with AuthorSteamIds + CreatorView
            var presetStore = new WorkshopFilterPresetsStore(tempDir);
            var q = new WorkshopSearchQuery
            {
                Mode = WorkshopBrowseMode.MultiAuthor,
                AuthorSteamIds = [76561198000000301UL, 76561198000000302UL],
                RatingFilter = WallpaperRatingFilter.Everyone | WallpaperRatingFilter.Mature
            };
            presetStore.UpsertPreset("我的画师", q, creatorView: WorkshopCreatorViewMode.Combined);
            presetStore.SaveLastBrowseState(
                WorkshopBrowseSort.MostRecent, [], [], true, null,
                [76561198000000301UL], WorkshopCreatorViewMode.Folders);

            var presetReload = new WorkshopFilterPresetsStore(tempDir).Load();
            check(presetReload.Presets.Length == 1
                && presetReload.Presets[0].Query.AuthorSteamIds.SequenceEqual([76561198000000301UL, 76561198000000302UL])
                && presetReload.Presets[0].Query.CreatorView == WorkshopCreatorViewMode.Combined
                && (presetReload.Presets[0].Query.RatingFilter & WallpaperRatingFilter.Mature) == 0,
                "A12 Presets round-trip AuthorSteamIds + CreatorView while stripping Mature (R-18)");
            check(presetReload.LastBrowseState?.AuthorSteamIds?.SequenceEqual([76561198000000301UL]) == true,
                "LastBrowseState persists creator scope");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static WorkshopBrowseItem MakeItem(
        ulong id,
        string title,
        ulong ownerId,
        string? creatorName,
        WallpaperContentRating rating = WallpaperContentRating.Everyone,
        string[]? tags = null,
        string desc = "")
    {
        var remote = new WorkshopRemoteItem(
            Id: id,
            Title: title,
            CleanDescription: desc,
            OwnerSteamId: ownerId,
            CreatedUnix: 1700000000u + (uint)id,
            UpdatedUnix: 1700000000u + (uint)id,
            FileSizeBytes: 1024 * 1024,
            VotesUp: 10,
            VotesDown: 1,
            Score: 0.9f,
            Subscriptions: 100,
            Favorites: 50,
            Tags: tags ?? ["Scene"],
            PreviewUrl: "https://example.invalid/thumb.jpg",
            Rating: rating,
            WallpaperType: tags is { Length: > 0 } ? tags[0] : "Scene",
            Resolution: tags is { Length: > 1 } ? tags[1] : null,
            SourceHint: null,
            IsSubscribedOnSteam: false,
            IsInstalledOnSteam: false)
        {
            CreatorName = creatorName
        };
        return WorkshopBrowseItem.FromRemoteItem(remote, creatorNameOverride: creatorName);
    }

    private sealed class MockCreatorGateway(
        Func<ulong, WorkshopSearchQuery, CancellationToken, Task<WorkshopBrowsePage>> onAuthorPublished) : IWorkshopBrowserGateway
    {
        private int _active;
        public int MaxObservedConcurrency { get; private set; }
        public List<long> DispatchTicksMs { get; } = [];

        public WorkshopGatewayCapabilities Capabilities { get; } = new(SupportsAuthorPublished: true);

        public async Task<WorkshopBrowsePage> GetAuthorPublishedAsync(ulong authorSteamId, WorkshopSearchQuery query, CancellationToken ct)
        {
            int cur = Interlocked.Increment(ref _active);
            lock (DispatchTicksMs)
            {
                if (cur > MaxObservedConcurrency) MaxObservedConcurrency = cur;
                DispatchTicksMs.Add(Environment.TickCount64);
            }
            try
            {
                return await onAuthorPublished(authorSteamId, query, ct).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        public Task<WorkshopBrowsePage> BrowseAsync(WorkshopSearchQuery query, CancellationToken ct) =>
            Task.FromResult(new WorkshopBrowsePage([], 0u, 1u, 30u));
        public Task<WorkshopBrowsePage> BrowseCollectionsAsync(WorkshopSearchQuery query, CancellationToken ct) =>
            Task.FromResult(new WorkshopBrowsePage([], 0u, 1u, 30u));
        public Task<WorkshopBrowsePage> GetCollectionChildrenAsync(ulong collectionId, uint page, WallpaperRatingFilter ratingFilter, CancellationToken ct) =>
            Task.FromResult(new WorkshopBrowsePage([], 0u, 1u, 30u));
        public Task<WorkshopBrowseItem?> GetItemDetailAsync(ulong workshopId, bool includeAdditionalPreviews, bool includeLongDescription, bool includeChildren, CancellationToken ct) =>
            Task.FromResult<WorkshopBrowseItem?>(null);
        public Task<IReadOnlyDictionary<ulong, WorkshopDownloadStatus>> GetDownloadStatusesAsync(IReadOnlyList<ulong> ids, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<ulong, WorkshopDownloadStatus>>(new Dictionary<ulong, WorkshopDownloadStatus>());
        public Task<WorkshopSubscribeResult> SubscribeChunkedAsync(IReadOnlyList<ulong> ids, bool expandCollections, bool triggerDownload, int chunkSize, IProgress<int>? progress, CancellationToken ct) =>
            Task.FromResult(new WorkshopSubscribeResult(new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>()));
        public Task<WorkshopUnsubscribeResult> UnsubscribeAsync(IReadOnlyList<ulong> ids, IProgress<int>? progress, CancellationToken ct) =>
            Task.FromResult(new WorkshopUnsubscribeResult(new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>()));
        public Task<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>> BatchSearchGroupedAsync(IReadOnlyList<string> queries, int maxPerQuery, WorkshopSearchSort sort, string? requiredTypeTag, WallpaperRatingFilter ratingFilter, IProgress<string>? progress, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>>(new Dictionary<string, IReadOnlyList<WorkshopRemoteItem>>());
        public Task<WorkshopSearchPage> SearchAsync(string query, WorkshopSearchSort sort, string? requiredTypeTag, WallpaperRatingFilter ratingFilter, uint page, CancellationToken ct) =>
            Task.FromResult(new WorkshopSearchPage([], 0u, 1u));
        public Task<WorkshopDetailsLookupResult> QueryByIdsAsync(IReadOnlyList<ulong> ids, bool expandCollections, IProgress<string>? progress, CancellationToken ct) =>
            Task.FromResult(new WorkshopDetailsLookupResult([], [], 0));
        public Task<WorkshopSubscribeResult> SubscribeAsync(IReadOnlyList<ulong> ids, bool expandCollections, bool triggerDownload, IProgress<int>? progress, CancellationToken ct) =>
            Task.FromResult(new WorkshopSubscribeResult(new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>()));
        public Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct) => Task.FromResult<byte[]?>(null);
        public Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] encodedBytes, CancellationToken ct) => Task.FromResult<DecodedImageBuffer?>(null);
        public string? GetCachedAuthorName(ulong ownerSteamId) => null;
        public bool IsLocallyInstalled(ulong workshopId) => false;
    }
}
