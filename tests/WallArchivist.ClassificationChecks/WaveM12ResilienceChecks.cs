using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class WaveM12ResilienceChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckDesktopFxDeviceLossAndTdrRecovery(check);
        CheckBilibiliExecutionFatalShortCircuitAndCancel(check).GetAwaiter().GetResult();
        CheckOnlineAliasGraphQlNullSafetyAndFallbacks(check).GetAwaiter().GetResult();
        CheckBilibiliWindowLifecycleAndReentrancyGuards(check);
        Console.WriteLine("Wave M12 DXGI/TDR, Bilibili execution & GraphQL null-safety checks passed (4 suites).");
    }

    // -------------------------------------------------------------------------
    // Bugs #1 & #2: DXGI device-lost null-pointer guard + static slot TDR reset
    // + bounded backoff retry (never INFINITE sleep on static FX render failure)
    // -------------------------------------------------------------------------
    private static void CheckDesktopFxDeviceLossAndTdrRecovery(Action<bool, string> check)
    {
        using var renderer = new DesktopFxRenderer();
        bool initOk = renderer.EnsureDevice(out string? initErr);
        check(initOk && renderer.IsInitialized && renderer.HasActiveDeviceHandles,
            $"M12 #1: DesktopFxRenderer initializes D3D11/DComp device cleanly (err={initErr ?? "none"})");

        int genBeforeLoss = renderer.DeviceGeneration;

        // Non-device-loss HRESULT must NOT drop the device or bump generation
        renderer.HandlePotentialDeviceLoss(unchecked((int)0x80070057)); // E_INVALIDARG
        check(renderer.IsInitialized && renderer.HasActiveDeviceHandles && renderer.DeviceGeneration == genBeforeLoss,
            "M12 #1: Non-device-loss HRESULT preserves active device and DeviceGeneration");

        // All 3 DXGI device-loss codes must cleanly release handles, bump DeviceGeneration,
        // guard EnsureSurface without AccessViolationException, and allow clean rebuild.
        int[] deviceLossCodes =
        [
            DesktopFxRenderer.DXGI_ERROR_DEVICE_REMOVED,
            DesktopFxRenderer.DXGI_ERROR_DEVICE_RESET,
            DesktopFxRenderer.DXGI_ERROR_DEVICE_HUNG
        ];

        int expectedGen = genBeforeLoss;
        foreach (int hr in deviceLossCodes)
        {
            renderer.HandlePotentialDeviceLoss(hr);
            expectedGen++;
            check(!renderer.IsInitialized
                && !renderer.HasActiveDeviceHandles
                && renderer.DeviceGeneration == expectedGen,
                $"M12 #1: HandlePotentialDeviceLoss(0x{hr:X8}) releases handles and increments DeviceGeneration to {expectedGen}");

            // Without the null-handle guard, calling EnsureSurface here would invoke
            // ComCall.DxgiCreateSwapChainForComposition(0, 0, ...) -> Marshal.ReadIntPtr(0) -> AV crash!
            bool surfaceOk = renderer.TryEnsureSurface(0x1234, 960, 540, 1920, 1080);
            check(!surfaceOk,
                $"M12 #1: EnsureSurface returns false safely after device loss 0x{hr:X8} instead of null COM dereference");

            bool rebuilt = renderer.EnsureDevice(out string? rebuildErr);
            check(rebuilt && renderer.IsInitialized && renderer.HasActiveDeviceHandles,
                $"M12 #1: EnsureDevice cleanly rebuilds D3D11/DComp after 0x{hr:X8} (err={rebuildErr ?? "none"})");
        }

        // Bug #2A: Multi-monitor TDR resets StaticFrameRendered = false across all slots
        var staticProfile = new WallpaperFxProfile { Enabled = true, Temperature = 18, StaticFogDensity = 25 };
        var slotStatic = new DesktopWorkerWHost.MonitorOverlaySlot
        {
            Bounds = new DesktopFxMonitorRect(0, 0, 0, 1920, 1080, true),
            Hwnd = 1001,
            IsVisible = true,
            StaticFrameRendered = true,
            LastRenderedProfile = staticProfile
        };
        var slotAnimated = new DesktopWorkerWHost.MonitorOverlaySlot
        {
            Bounds = new DesktopFxMonitorRect(1, 1920, 0, 1920, 1080, false),
            Hwnd = 1002,
            IsVisible = true,
            StaticFrameRendered = false,
            LastRenderedProfile = new WallpaperFxProfile { Enabled = true, DynamicFogDensity = 30 }
        };
        var allSlots = new[] { slotStatic, slotAnimated };

        int lastGen = 1;
        bool unchanged = DesktopWorkerWHost.InvalidateStaticSlotsOnDeviceReset(allSlots, currentDeviceGeneration: 1, ref lastGen);
        check(!unchanged && slotStatic.StaticFrameRendered && slotStatic.LastRenderedProfile is not null,
            "M12 #2: Same DeviceGeneration preserves StaticFrameRendered=true (0% GPU steady state)");

        bool invalidated = DesktopWorkerWHost.InvalidateStaticSlotsOnDeviceReset(allSlots, currentDeviceGeneration: 2, ref lastGen);
        check(invalidated
            && lastGen == 2
            && !slotStatic.StaticFrameRendered
            && slotStatic.LastRenderedProfile is null
            && !slotAnimated.StaticFrameRendered
            && slotAnimated.LastRenderedProfile is null,
            "M12 #2: DeviceGeneration increment resets StaticFrameRendered=false across every monitor slot");

        // Bug #2B: Bounded exponential backoff on static FX failure (never INFINITE sleep!)
        int[] backoff = Enumerable.Range(1, 7).Select(DesktopFxPowerGate.ComputeRenderRetryDelayMs).ToArray();
        check(backoff.SequenceEqual([250, 500, 1000, 2000, 4000, 5000, 5000]),
            $"M12 #2: Render retry backoff is bounded 250ms..5000ms (got: {string.Join(",", backoff)})");

        const uint infinite = 0xFFFFFFFF;
        uint staticFailWait1 = DesktopFxPowerGate.ComputeHostWaitMs(
            anySlotAnimating: false, hasRenderer: true, anyActiveDesired: true,
            isLowMemory: false, idleElapsedMs: 0, anySlotWaitingOnPause: false,
            anyAnimatedDesired: false, isWorkstationLocked: false, isDisplayOff: false,
            anyRenderFailed: true, consecutiveRenderFailures: 1, infiniteSentinel: infinite);
        uint staticFailWait6 = DesktopFxPowerGate.ComputeHostWaitMs(
            anySlotAnimating: false, hasRenderer: true, anyActiveDesired: true,
            isLowMemory: false, idleElapsedMs: 0, anySlotWaitingOnPause: false,
            anyAnimatedDesired: false, isWorkstationLocked: false, isDisplayOff: false,
            anyRenderFailed: true, consecutiveRenderFailures: 6, infiniteSentinel: infinite);
        uint staticHealthyWait = DesktopFxPowerGate.ComputeHostWaitMs(
            anySlotAnimating: false, hasRenderer: true, anyActiveDesired: true,
            isLowMemory: false, idleElapsedMs: 0, anySlotWaitingOnPause: false,
            anyAnimatedDesired: false, isWorkstationLocked: false, isDisplayOff: false,
            anyRenderFailed: false, consecutiveRenderFailures: 0, infiniteSentinel: infinite);
        uint displayOffWait = DesktopFxPowerGate.ComputeHostWaitMs(
            anySlotAnimating: false, hasRenderer: true, anyActiveDesired: true,
            isLowMemory: false, idleElapsedMs: 0, anySlotWaitingOnPause: false,
            anyAnimatedDesired: false, isWorkstationLocked: false, isDisplayOff: true,
            anyRenderFailed: true, consecutiveRenderFailures: 1, infiniteSentinel: infinite);
        uint animFailWait = DesktopFxPowerGate.ComputeHostWaitMs(
            anySlotAnimating: true, hasRenderer: true, anyActiveDesired: true,
            isLowMemory: false, idleElapsedMs: 0, anySlotWaitingOnPause: false,
            anyAnimatedDesired: true, isWorkstationLocked: false, isDisplayOff: false,
            anyRenderFailed: true, consecutiveRenderFailures: 2, infiniteSentinel: infinite);

        check(staticFailWait1 == 250
            && staticFailWait6 == 5000
            && staticFailWait1 != infinite
            && staticHealthyWait == infinite
            && displayOffWait == infinite
            && animFailWait == 500,
            $"M12 #2: Static FX failure retries with bounded backoff (w1={staticFailWait1}, w6={staticFailWait6}, animFail={animFailWait}) while healthy static/display-off sleep INFINITE");
    }

    // -------------------------------------------------------------------------
    // Bug #3: Bilibili execution short-circuits on -101/-111/412/-412/-352
    // (1 call instead of 2N) + flushes prior history + honors CancellationToken
    // -------------------------------------------------------------------------
    private static async Task CheckBilibiliExecutionFatalShortCircuitAndCancel(Action<bool, string> check)
    {
        int[] fatalCodes = [-101, -111, 412, -412, -352];
        check(fatalCodes.All(BilibiliHarvestCoordinator.IsFatalCleanupCode)
            && !BilibiliHarvestCoordinator.IsFatalCleanupCode(0)
            && !BilibiliHarvestCoordinator.IsFatalCleanupCode(-500)
            && BilibiliHarvestCoordinator.IsAuthExpiredCleanupCode(-101)
            && BilibiliHarvestCoordinator.IsAuthExpiredCleanupCode(-111)
            && !BilibiliHarvestCoordinator.IsAuthExpiredCleanupCode(-412),
            "M12 #3: Fatal auth/WAF cleanup code classification covers -101, -111, 412, -412, -352");

        // 3A: Every fatal code aborts on the VERY FIRST call (1 call instead of 2*5 = 10!)
        foreach (int fatalCode in fatalCodes)
        {
            var tempDir = Directory.CreateTempSubdirectory($"wallarchivist-m12-bili-{Math.Abs(fatalCode)}-");
            try
            {
                var items = Enumerable.Range(1, 5).Select(i => MakeCleanupReadyItem(2000 + i)).ToArray();
                int removeCalls = 0;
                var bili = new StubBilibiliApiClient([], (aid, _) =>
                {
                    Interlocked.Increment(ref removeCalls);
                    return Task.FromResult(new BilibiliCleanupResult(false, fatalCode, $"fatal {fatalCode}"));
                });
                var ws = new StubWorkshopGateway([]);
                var history = new BilibiliHarvestHistoryStore(tempDir.FullName);

                using var coord = new BilibiliHarvestCoordinator(bili, ws, historyStore: history)
                {
                    CleanupCallSpacing = TimeSpan.Zero,
                    CleanupRetryBackoff = TimeSpan.Zero,
                    EnableNativeVoteHydration = false
                };
                coord.RestoreFromCheckpoint(MakeCheckpoint(items));

                var result = await coord.ExecuteConfirmedActionsAsync(
                    new BilibiliExecutionOptions(
                        IsDryRun: false,
                        AllowCleanupWatchLater: true,
                        AllowCleanupFavorites: true,
                        AllowCleanupSuspectedFakeCloudOnly: true,
                        AllowCleanupAlreadyOwned: true),
                    progress: null,
                    CancellationToken.None);

                check(removeCalls == 1
                    && result.CleanupFailedCount == 1
                    && result.SkippedCleanupCount == 4
                    && result.CleanedWatchLaterCount == 0
                    && result.Errors.Length == 1
                    && result.Errors[0].Contains(fatalCode.ToString(), StringComparison.Ordinal),
                    $"M12 #3: Fatal code {fatalCode} short-circuits in 1 call (not 2N=10), skips remaining 4 items, records explicit abort error (calls={removeCalls}, skipped={result.SkippedCleanupCount})");
            }
            finally
            {
                tempDir.Delete(recursive: true);
            }
        }

        // 3B: Mid-batch fatal code (-111 on item #2) flushes item #1 history in finally and skips #3..#5
        {
            var tempDir = Directory.CreateTempSubdirectory("wallarchivist-m12-bili-mid-");
            try
            {
                var items = Enumerable.Range(1, 5).Select(i => MakeCleanupReadyItem(3000 + i)).ToArray();
                int removeCalls = 0;
                var bili = new StubBilibiliApiClient([], (aid, _) =>
                {
                    int n = Interlocked.Increment(ref removeCalls);
                    return Task.FromResult(n == 1
                        ? new BilibiliCleanupResult(true, 0, "ok")
                        : new BilibiliCleanupResult(false, -111, "csrf expired"));
                });
                var ws = new StubWorkshopGateway([]);
                var history = new BilibiliHarvestHistoryStore(tempDir.FullName);

                using var coord = new BilibiliHarvestCoordinator(bili, ws, historyStore: history)
                {
                    CleanupCallSpacing = TimeSpan.Zero,
                    CleanupRetryBackoff = TimeSpan.Zero,
                    EnableNativeVoteHydration = false
                };
                coord.RestoreFromCheckpoint(MakeCheckpoint(items));

                var res = await coord.ExecuteConfirmedActionsAsync(
                    new BilibiliExecutionOptions(IsDryRun: false, AllowCleanupWatchLater: true, AllowCleanupFavorites: true, AllowCleanupAlreadyOwned: true),
                    progress: null, CancellationToken.None);

                check(removeCalls == 2
                    && res.CleanedWatchLaterCount == 1
                    && res.CleanupFailedCount == 1
                    && res.SkippedCleanupCount == 3
                    && history.LoadEntries().Count == 1,
                    $"M12 #3: Mid-batch -111 stops at 2 calls, skips 3 remaining, and flushes prior 1 history entry (calls={removeCalls}, history={history.LoadEntries().Count})");
            }
            finally
            {
                tempDir.Delete(recursive: true);
            }
        }

        // 3C: CancellationToken stops mid-batch immediately and still flushes already-cleaned history in finally
        {
            var tempDir = Directory.CreateTempSubdirectory("wallarchivist-m12-bili-cancel-");
            try
            {
                var items = Enumerable.Range(1, 5).Select(i => MakeCleanupReadyItem(4000 + i)).ToArray();
                using var cts = new CancellationTokenSource();
                int removeCalls = 0;
                var bili = new StubBilibiliApiClient([], (aid, token) =>
                {
                    int n = Interlocked.Increment(ref removeCalls);
                    if (n == 2)
                    {
                        cts.Cancel();
                        token.ThrowIfCancellationRequested();
                    }
                    return Task.FromResult(new BilibiliCleanupResult(true, 0, "ok"));
                });
                var ws = new StubWorkshopGateway([]);
                var history = new BilibiliHarvestHistoryStore(tempDir.FullName);

                using var coord = new BilibiliHarvestCoordinator(bili, ws, historyStore: history)
                {
                    CleanupCallSpacing = TimeSpan.Zero,
                    CleanupRetryBackoff = TimeSpan.Zero,
                    EnableNativeVoteHydration = false
                };
                coord.RestoreFromCheckpoint(MakeCheckpoint(items));

                bool cancelled = false;
                try
                {
                    _ = await coord.ExecuteConfirmedActionsAsync(
                        new BilibiliExecutionOptions(IsDryRun: false, AllowCleanupWatchLater: true, AllowCleanupFavorites: true, AllowCleanupAlreadyOwned: true),
                        progress: null, cts.Token);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }

                check(cancelled && removeCalls == 2 && history.LoadEntries().Count == 1,
                    $"M12 #3: CancellationToken stops batch cleanup immediately (calls={removeCalls}) and preserves prior 1 history entry (history={history.LoadEntries().Count})");
            }
            finally
            {
                tempDir.Delete(recursive: true);
            }
        }

        // 3D: Non-fatal transient error (-500) still performs its single retry and succeeds on retry
        {
            var tempDir = Directory.CreateTempSubdirectory("wallarchivist-m12-bili-transient-");
            try
            {
                var items = new[] { MakeCleanupReadyItem(5001), MakeCleanupReadyItem(5002) };
                int removeCalls = 0;
                var bili = new StubBilibiliApiClient([], (aid, _) =>
                {
                    int n = Interlocked.Increment(ref removeCalls);
                    return Task.FromResult(n == 1
                        ? new BilibiliCleanupResult(false, -500, "transient server error")
                        : new BilibiliCleanupResult(true, 0, "ok"));
                });
                var ws = new StubWorkshopGateway([]);
                var history = new BilibiliHarvestHistoryStore(tempDir.FullName);

                using var coord = new BilibiliHarvestCoordinator(bili, ws, historyStore: history)
                {
                    CleanupCallSpacing = TimeSpan.Zero,
                    CleanupRetryBackoff = TimeSpan.Zero,
                    EnableNativeVoteHydration = false
                };
                coord.RestoreFromCheckpoint(MakeCheckpoint(items));

                var res = await coord.ExecuteConfirmedActionsAsync(
                    new BilibiliExecutionOptions(IsDryRun: false, AllowCleanupWatchLater: true, AllowCleanupFavorites: true, AllowCleanupAlreadyOwned: true),
                    progress: null, CancellationToken.None);

                check(removeCalls == 3 && res.CleanedWatchLaterCount == 2 && res.CleanupFailedCount == 0,
                    $"M12 #3: Transient non-fatal error (-500) still retries once and continues batch (calls={removeCalls}, cleaned={res.CleanedWatchLaterCount})");
            }
            finally
            {
                tempDir.Delete(recursive: true);
            }
        }
    }

    // -------------------------------------------------------------------------
    // Bug #4: WorkshopOnlineAliasClient GraphQL null / non-object / non-array safety
    // across every parser path + Bangumi bridge & Kana fallback preservation
    // -------------------------------------------------------------------------
    private static async Task CheckOnlineAliasGraphQlNullSafetyAndFallbacks(Action<bool, string> check)
    {
        // 4A: Direct parser adversarial payloads (nulls, arrays, primitives, partial GraphQL errors)
        string[] adversarialAniListPayloads =
        [
            "null",
            "[]",
            "\"oops\"",
            """{"data":null,"errors":[{"message":"Internal error"}]}""",
            """{"data":{"works":null,"chars":null},"errors":[{"message":"Partial error"}]}""",
            """{"data":{"works":{"media":null},"chars":{"characters":null}}}""",
            """{"data":{"works":{"media":[null,123,"str"]},"chars":{"characters":[null,false]}}}""",
            """{"data":{"works":{"media":[{"id":"not-an-int","title":null,"synonyms":null,"characters":null}]},"chars":{"characters":[{"name":null,"media":null}]}}}""",
            """{"data":{"works":{"media":[{"id":99999999999999,"title":{"english":null,"romaji":null,"native":null},"synonyms":[null,42],"characters":{"edges":[null,{"node":null},{"node":{"name":null}},{"node":{"name":{"full":null,"native":null,"alternative":[null,123]}}}]}}]},"chars":{"characters":[{"name":{"full":null,"native":null,"alternative":null},"media":{"nodes":[null,{"title":null}]}}]}}}"""
        ];

        bool anyAniListThrew = false;
        foreach (string json in adversarialAniListPayloads)
        {
            using var doc = JsonDocument.Parse(json);
            try
            {
                _ = WorkshopOnlineAliasClient.ParseAniListResponse(doc.RootElement, "Frieren", "frieren");
            }
            catch (Exception)
            {
                anyAniListThrew = true;
            }
        }
        check(!anyAniListThrew,
            $"M12 #4: ParseAniListResponse tolerates all {adversarialAniListPayloads.Length} GraphQL null/non-object/partial-error payloads without throwing");

        // Mixed null + valid siblings must still extract the valid work & character cleanly
        const string mixedNullAndValidAniList = """
        {
          "data": {
            "works": {
              "media": [
                null,
                {
                  "id": 154587,
                  "title": { "english": "Frieren: Beyond Journey's End", "romaji": "Sousou no Frieren", "native": "葬送のフリーレン" },
                  "synonyms": [null, "葬送的芙莉莲"],
                  "characters": {
                    "edges": [
                      null,
                      { "node": null },
                      { "node": { "name": null } },
                      { "node": { "name": { "full": "Frieren", "native": "フリーレン", "alternative": [null, "芙莉莲"] } } }
                    ]
                  }
                }
              ]
            },
            "chars": null
          },
          "errors": [{ "message": "chars resolver failed" }]
        }
        """;
        using (var doc = JsonDocument.Parse(mixedNullAndValidAniList))
        {
            var parsed = WorkshopOnlineAliasClient.ParseAniListResponse(doc.RootElement, "Frieren", "frieren");
            check(parsed is not null
                && parsed.IsWorkMatch
                && parsed.RelatedCharacters.Count == 1
                && parsed.RelatedCharacters[0].DisplayName == "Frieren"
                && parsed.Aliases.Any(a => a.DisplayText == "葬送のフリーレン"),
                "M12 #4: ParseAniListResponse skips null edges/nodes/siblings and still parses valid work & character data");
        }

        // Bangumi parsers with null / non-object / non-array payloads
        bool anyBangumiThrew = false;
        try
        {
            foreach (string bad in new[] { "null", "[]", """{"data":null}""", """{"data":[null,42,{"id":null,"name":null,"name_cn":null}]}""" })
            {
                using var doc = JsonDocument.Parse(bad);
                _ = WorkshopOnlineAliasClient.TryParseTopBangumiSubject(doc.RootElement, "frieren", out _, out _, out _, out _);
                _ = WorkshopOnlineAliasClient.TryParseTopBangumiCharacterId(doc.RootElement, out _, out _);
                var chars = new List<WorkshopWorkCharacterSummary>();
                WorkshopOnlineAliasClient.ParseBangumiSubjectCharacters(doc.RootElement, 1, chars, new HashSet<string>(StringComparer.Ordinal));
                var aliases = new List<string>();
                WorkshopOnlineAliasClient.ExtractBangumiCharacterInfoboxAliases(doc.RootElement, aliases);
            }

            using var mixedSubjChars = JsonDocument.Parse("""[null, 123, {"id":"bad","name":null,"relation":"主角"}, {"id":42,"name":"フリーレン","relation":"主角"}]""");
            var charOut = new List<WorkshopWorkCharacterSummary>();
            WorkshopOnlineAliasClient.ParseBangumiSubjectCharacters(mixedSubjChars.RootElement, 99, charOut, new HashSet<string>(StringComparer.Ordinal));

            using var mixedInfobox = JsonDocument.Parse("""{"name":"フリーレン","infobox":[null,123,{"key":"别名","value":null},{"key":"别名","value":[null,{"v":"芙莉莲"}]}]}""");
            var infoboxOut = new List<string>();
            WorkshopOnlineAliasClient.ExtractBangumiCharacterInfoboxAliases(mixedInfobox.RootElement, infoboxOut);

            check(charOut.Count == 1 && charOut[0].DisplayName == "フリーレン"
                && infoboxOut.Contains("芙莉莲", StringComparer.Ordinal),
                "M12 #4: Bangumi parsers skip null/non-object entries while preserving valid subjects, characters, and infobox aliases");
        }
        catch (Exception)
        {
            anyBangumiThrew = true;
        }
        check(!anyBangumiThrew, "M12 #4: All Bangumi JSON parsers tolerate null/non-object/non-array payloads with zero exceptions");

        // 4B: End-to-end LookupAsync tests:
        // (1) AniList partial-error null -> negative-cached cleanly (no throw, 2nd call hits cache)
        // (2) Bangumi -> AniList bridge gets null GraphQL -> preserves valid Bangumi subject + characters!
        // (3) Kana query gets AniList null GraphQL -> falls back cleanly to Bangumi!
        int aniCalls = 0;
        int bgmCalls = 0;
        using var mockHttp = new HttpClient(new StubHttpHandler((req, _) =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("graphql.anilist.co", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref aniCalls);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":{"works":null,"chars":null},"errors":[{"message":"Backend partial null"}]}""", Encoding.UTF8, "application/json")
                });
            }

            Interlocked.Increment(ref bgmCalls);
            if (url.Contains("/v0/search/subjects", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"id":400602,"name":"葬送のフリーレン","name_cn":"葬送的芙莉莲"}]}""", Encoding.UTF8, "application/json")
                });
            }
            if (url.Contains("/v0/subjects/400602/characters", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""[{"id":1001,"name":"フリーレン","relation":"主角"}]""", Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }));

        using var client = new WorkshopOnlineAliasClient(
            httpClientOverride: mockHttp,
            bangumiMinSpacing: TimeSpan.Zero);

        // (1) Latin query hits AniList null partial-error -> returns Empty, negative-caches
        var latin1 = await client.LookupAsync("UnknownNullWork");
        int aniAfterFirst = aniCalls;
        var latin2 = await client.LookupAsync("UnknownNullWork");
        check(!latin1.HasSuggestions && !latin2.HasSuggestions && aniAfterFirst == 1 && aniCalls == 1 && client.CachedCount == 1,
            $"M12 #4: AniList GraphQL null partial-error returns Empty cleanly and populates negative cache (calls={aniCalls}, cached={client.CachedCount})");

        // (2) Han query -> Bangumi succeeds -> AniList bridge returns null -> Bangumi work & characters preserved!
        var hanRes = await client.LookupAsync("葬送的芙莉莲");
        check(hanRes.HasSuggestions
            && hanRes.IsWorkMatch
            && hanRes.Source == WorkshopAliasSource.Bangumi
            && hanRes.Aliases.Any(a => a.DisplayText == "葬送のフリーレン")
            && hanRes.RelatedCharacters.Any(c => c.DisplayName == "フリーレン"),
            "M12 #4: Bangumi -> AniList bridge null GraphQL response does NOT abort valid Bangumi work & character result");

        // (3) Kana query -> AniList returns null -> falls back to Bangumi cleanly!
        var kanaRes = await client.LookupAsync("葬送のフリーレン");
        check(kanaRes.HasSuggestions
            && kanaRes.Source == WorkshopAliasSource.Bangumi
            && kanaRes.Aliases.Any(a => a.DisplayText == "葬送的芙莉莲"),
            "M12 #4: Kana query falls back cleanly to Bangumi when AniList returns GraphQL null fields");
    }

    // -------------------------------------------------------------------------
    // Bugs #3B & #5: BilibiliHarvestWindow execution cancel, retryBtn re-entrancy
    // + atomic CTS swap, and hidden-window scan/refresh deferral invariants
    // -------------------------------------------------------------------------
    private static void CheckBilibiliWindowLifecycleAndReentrancyGuards(Action<bool, string> check)
    {
        var repo = CheckTestHelpers.FindRepoDirectory("WallArchivist", "Views", "BilibiliHarvestWindow.Commands.cs");
        check(repo is not null, "M12 #5: Locate BilibiliHarvestWindow source files");
        if (repo is null) return;

        string viewsDir = Path.Combine(repo.FullName, "WallArchivist", "Views");
        string commandsCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Commands.cs"));
        string authScanCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.AuthAndScan.cs"));
        string execBarCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.ExecutionBar.cs"));
        string xamlCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.xaml.cs"));

        // Bug #5A: retryBtn re-entrancy guard + atomic CTS swap without disposing another call's CTS
        check(commandsCs.Contains("if (_isClosed || _isHidden || _isScanning || _isExecuting || _isBatchLookupRunning) return;", StringComparison.Ordinal)
            && commandsCs.Contains("retryBtn.IsEnabled = false;", StringComparison.Ordinal)
            && commandsCs.Contains("Interlocked.Exchange(ref _batchLookupCts, localCts)", StringComparison.Ordinal)
            && commandsCs.Contains("Interlocked.CompareExchange(ref _batchLookupCts, null, localCts)", StringComparison.Ordinal)
            && commandsCs.Contains("localCts.Dispose();", StringComparison.Ordinal),
            "M12 #5A: retryBtn guards _isBatchLookupRunning/disables on click and RunBatchLookupAsync uses atomic localCts ownership");

        // Bug #5B: Hidden-window scan catch/finally & RefreshAllViews defer UI refresh until ShowAndRefresh()
        check(authScanCs.Contains("if (_isHidden)\r\n                {\r\n                    _pendingRefreshOnShow = true;\r\n                }", StringComparison.Ordinal)
            || authScanCs.Contains("if (_isHidden)\n                {\n                    _pendingRefreshOnShow = true;\n                }", StringComparison.Ordinal),
            "M12 #5B: RunScanCoreAsync defers refresh via _pendingRefreshOnShow instead of calling RefreshAllViews while hidden");

        check(xamlCs.Contains("if (_isHidden)\r\n        {\r\n            _pendingRefreshOnShow = true;\r\n            return;\r\n        }", StringComparison.Ordinal)
            || xamlCs.Contains("if (_isHidden)\n        {\n            _pendingRefreshOnShow = true;\n            return;\n        }", StringComparison.Ordinal),
            "M12 #5B: RefreshAllViews enforces defense-in-depth _isHidden deferral");

        check(xamlCs.Contains("bool needsDeferredRefresh = _pendingRefreshOnShow;", StringComparison.Ordinal)
            && xamlCs.Contains("if (needsDeferredRefresh)", StringComparison.Ordinal),
            "M12 #5B: ShowAndRefresh flushes deferred refresh cleanly when window is re-shown");

        // Bug #3B: Execution cancellation wired cleanly to CancelScanButton and HideForReuse
        check(execBarCs.Contains("private CancellationTokenSource? _executionCts;", StringComparison.Ordinal)
            && execBarCs.Contains("private void CancelExecution()", StringComparison.Ordinal)
            && execBarCs.Contains("localCts.Token", StringComparison.Ordinal)
            && execBarCs.Contains("CancelScanButton.Visibility = Visibility.Visible;", StringComparison.Ordinal)
            && (authScanCs.Contains("if (_isExecuting)\r\n            CancelExecution();", StringComparison.Ordinal)
                || authScanCs.Contains("if (_isExecuting)\n            CancelExecution();", StringComparison.Ordinal)),
            "M12 #3B: ExecutionBar wires per-execution _executionCts & CancelScanButton cleanly");

        check(xamlCs.Contains("CancelExecution();", StringComparison.Ordinal),
            "M12 #3B: HideForReuse/Close invoke CancelExecution() so cleanup loops never keep running blindly after window closes");
    }

    private static BilibiliHarvestItem MakeCleanupReadyItem(int aid)
    {
        string bvid = $"BV1m12test{aid:D4}";
        return new BilibiliHarvestItem
        {
            Key = bvid,
            Video = new BilibiliVideoItem(
                Aid: aid,
                Bvid: bvid,
                Title: $"测试壁纸 {aid}",
                CoverUrl: "",
                Description: "",
                PinnedComment: null,
                Tags: ["壁纸"],
                CategoryName: "动画",
                OwnerName: "Tester",
                OwnerMid: 12345,
                DurationSeconds: 20,
                SourceKind: BilibiliSourceKind.WatchLater,
                SourceName: "稍后再看",
                FavoriteMediaId: null),
            Bucket = BilibiliHarvestBucket.AlreadyOwned,
            ShouldCleanup = true,
            CleanupIntent = CleanupIntent.ExplicitRemoval,
            AlreadyOwnedWorkshopIds = [4100000000UL + (ulong)aid]
        };
    }

    private static BilibiliHarvestCheckpoint MakeCheckpoint(BilibiliHarvestItem[] items) =>
        new(BilibiliHarvestCheckpointStore.CurrentVersion,
            10001,
            BilibiliCheckpointMode.BuiltIn,
            DateTimeOffset.UtcNow,
            true,
            items.Length,
            items.Length,
            new BilibiliCheckpointSources(true, [], []),
            new BilibiliCheckpointFilterState(null, null, 0, false),
            BilibiliTabKey.AlreadyOwned,
            [],
            items.Select(i => BilibiliHarvestCheckpointStore.ToSnapshot(i, 0)).ToArray());

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private sealed class StubBilibiliApiClient(
        IReadOnlyList<BilibiliVideoItem> watchLater,
        Func<long, CancellationToken, Task<BilibiliCleanupResult>> onRemoveWatchLater) : IBilibiliApiClient
    {
        public bool HasSavedSession => true;
        public bool IsLoggedIn => true;
        public Task<BilibiliQrGenerateResult> GenerateQrCodeAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<BilibiliQrPollResult> PollQrCodeAsync(string qrcodeKey, CancellationToken ct) => throw new NotImplementedException();
        public void Logout() { }
        public Task<BilibiliAccountInfo> GetAccountInfoAsync(CancellationToken ct) => Task.FromResult(new BilibiliAccountInfo(1, "u", "", true));
        public Task<IReadOnlyList<BilibiliVideoItem>> GetWatchLaterAsync(CancellationToken ct) => Task.FromResult(watchLater);
        public Task<IReadOnlyList<BilibiliFavoriteFolder>> GetFavoriteFoldersAsync(long mid, CancellationToken ct) => Task.FromResult<IReadOnlyList<BilibiliFavoriteFolder>>([]);
        public Task<BilibiliFavoritePage> GetFavoriteFolderItemsAsync(long mediaId, int page, int pageSize, CancellationToken ct) =>
            Task.FromResult(new BilibiliFavoritePage([], false, 0));
        public Task<BilibiliVideoDetail?> GetVideoDetailAsync(string bvid, CancellationToken ct) => Task.FromResult<BilibiliVideoDetail?>(null);
        public Task<string?> GetPinnedCommentTextAsync(long aid, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<byte[]?> DownloadCoverBytesAsync(string coverUrl, CancellationToken ct) => Task.FromResult<byte[]?>(null);
        public Task<BilibiliCleanupResult> RemoveFromWatchLaterAsync(long aid, CancellationToken ct) => onRemoveWatchLater(aid, ct);
        public Task<BilibiliCleanupResult> RemoveFromFavoriteFolderAsync(long aid, long mediaId, CancellationToken ct) => onRemoveWatchLater(aid, ct);
    }

    private sealed class StubWorkshopGateway(IEnumerable<ulong> ownedIds) : IWorkshopSearchGateway
    {
        private readonly HashSet<ulong> _owned = [.. ownedIds];

        public WorkshopGatewayCapabilities Capabilities => new();

        public bool IsLocallyInstalled(ulong workshopId) => _owned.Contains(workshopId);
        public string? GetCachedAuthorName(ulong ownerSteamId) => null;

        public Task<WorkshopSearchPage> SearchAsync(string query, WorkshopSearchSort sort, string? requiredTypeTag, WallpaperRatingFilter ratingFilter, uint page, CancellationToken ct) =>
            Task.FromResult(new WorkshopSearchPage([], 0, 1));

        public Task<WorkshopDetailsLookupResult> QueryByIdsAsync(IReadOnlyList<ulong> ids, bool expandCollections, IProgress<string>? progress, CancellationToken ct)
        {
            var found = new List<WorkshopRemoteItem>(ids.Count);
            foreach (ulong id in ids)
            {
                found.Add(new WorkshopRemoteItem(
                    Id: id,
                    Title: $"Owned Wallpaper {id}",
                    CleanDescription: "",
                    OwnerSteamId: 76561198000000000UL,
                    CreatedUnix: 1700000000,
                    UpdatedUnix: 1700000000,
                    FileSizeBytes: 1024,
                    VotesUp: 100,
                    VotesDown: 1,
                    Score: 0.95f,
                    Subscriptions: 1000,
                    Favorites: 500,
                    Tags: ["Anime"],
                    PreviewUrl: "",
                    Rating: WallpaperContentRating.Everyone,
                    WallpaperType: "Scene",
                    Resolution: "1920 x 1080",
                    SourceHint: "stub",
                    IsSubscribedOnSteam: _owned.Contains(id),
                    IsInstalledOnSteam: _owned.Contains(id)));
            }
            return Task.FromResult(new WorkshopDetailsLookupResult(found, [], 0));
        }

        public Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct) => Task.FromResult<byte[]?>(null);
        public Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] encodedBytes, CancellationToken ct) => Task.FromResult<DecodedImageBuffer?>(null);

        public Task<WorkshopSubscribeResult> SubscribeAsync(IReadOnlyList<ulong> ids, bool expandCollections, bool triggerDownload, IProgress<int>? progress, CancellationToken ct) =>
            Task.FromResult(new WorkshopSubscribeResult(new HashSet<ulong>(), new HashSet<ulong>(ids), new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>()));
    }
}
