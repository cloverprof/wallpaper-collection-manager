using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class WaveM8SearchAndDpiChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckKanaAndFullwidthNormalization(check);
        CheckImeFullwidthOperators(check);
        CheckLocalNormalizedRecallAndZeroAlloc(check);
        CheckMissingAcgAndPinyinAliases(check);
        CheckInputDialogSecondaryMonitorCentering(check);
        CheckAutoHideMixedDpiScaling(check);
        CheckBilibiliWafHtmlResilience(check);
        CheckSessionStateAtomicTempIsolation(check);
        Console.WriteLine("Wave M8 Search v2.1 & Multi-DPI/WAF reliability checks passed.");
    }

    private static void CheckKanaAndFullwidthNormalization(Action<bool, string> check)
    {
        check(TextKey.Normalize("フリーレン") == TextKey.Normalize("ふりーれん")
            && TextKey.Normalize("ミク") == TextKey.Normalize("みく"),
            "TextKey.Normalize folds Katakana to Hiragana symmetrically");
        check(TextKey.CompactKey(TextKey.Normalize("Ｒｅ：Ｚｅｒｏ")) == "rezero"
            && TextKey.Normalize("Ｆｒｉｅｒｅｎ") == "frieren",
            "TextKey.Normalize folds fullwidth ASCII and punctuation");

        var index = WorkshopAliasIndex.Shared;
        var frierenHira = index.Resolve("ふりーれん");
        check(frierenHira.IsExactMatch
            && frierenHira.Aliases.Any(a => a.DisplayText == "芙莉莲")
            && frierenHira.Aliases.Any(a => a.DisplayText == "Frieren"),
            "WorkshopAliasIndex resolves Hiragana query ふりーれん to 芙莉莲 / Frieren");

        var mikuHira = index.Resolve("みく");
        check(mikuHira.IsExactMatch
            && mikuHira.Aliases.Any(a => a.DisplayText == "初音未来"),
            "WorkshopAliasIndex resolves Hiragana query みく to 初音未来");

        var rezeroFw = index.Resolve("Ｒｅ：Ｚｅｒｏ");
        check(rezeroFw.IsExactMatch
            && rezeroFw.Aliases.Any(a => a.DisplayText == "Re:Zero"),
            "WorkshopAliasIndex resolves fullwidth Ｒｅ：Ｚｅｒｏ to Re:Zero");
    }

    private static void CheckImeFullwidthOperators(Action<bool, string> check)
    {
        var pipeBranches = SearchSyntax.Branches("芙莉莲｜菲伦");
        check(pipeBranches.Count == 2 && pipeBranches[0][0] == "芙莉莲" && pipeBranches[1][0] == "菲伦",
            "SearchSyntax splits fullwidth pipe ｜ into OR branches");

        var listBranches = SearchSyntax.Branches("原神、星铁；鸣潮");
        check(listBranches.Count == 3
            && listBranches[0][0] == "原神"
            && listBranches[1][0] == "星铁"
            && listBranches[2][0] == "鸣潮",
            "SearchSyntax splits Chinese ideographic comma 、 and fullwidth semicolon ；");

        var quotedBranches = SearchSyntax.Branches("「night ｜ sky」 －4k");
        check(quotedBranches.Count == 1
            && quotedBranches[0].Length == 2
            && quotedBranches[0][0] == "\"night ｜ sky\""
            && quotedBranches[0][1] == "-4k",
            "SearchSyntax keeps fullwidth ｜ literal inside 「」 quotes and normalizes fullwidth －");

        var smartQuoted = SearchSyntax.Branches("“Hatsune Miku” 4K －nsfw");
        check(smartQuoted.Count == 1
            && smartQuoted[0].SequenceEqual(["\"Hatsune Miku\"", "4K", "-nsfw"]),
            "SearchSyntax normalizes Chinese smart quotes “” and fullwidth －");

        var index = WorkshopAliasIndex.Shared;
        var expanded = index.Resolve("“Hatsune Miku” 4K －nsfw");
        check(expanded.MultiSearchTerms.Contains("\"初音未来\" 4K -nsfw")
            && expanded.MultiSearchTerms.Contains("\"初音ミク\" 4K -nsfw"),
            "WorkshopAliasIndex expands Chinese IME quoted phrases with fullwidth negation");

        var parsed = WorkshopInputParser.ParseSearchTerms("芙莉莲 －4k －“night sky” 「Hatsune Miku」");
        check(parsed.PositiveQuery == "芙莉莲 \"Hatsune Miku\""
            && parsed.ExcludedTerms.SequenceEqual(["4k", "night sky"]),
            "WorkshopInputParser handles fullwidth － and “”/「」 quotes");

        var chips = new SearchChipState();
        chips.CommitText("「Hatsune Miku」 －4k");
        check(chips.CommittedTokens.SequenceEqual(["\"Hatsune Miku\"", "-4k"]),
            "SearchChipState normalizes IME fullwidth quotes and minus on commit");
    }

    private static void CheckLocalNormalizedRecallAndZeroAlloc(Action<bool, string> check)
    {
        var rules = ClassificationRules.Parse(File.ReadAllText("WallArchivist/Assets/ClassificationRules.json"));
        var item = new WallpaperInfo { Title = "鳴潮 · 雷電將軍", ProjectJsonPath = "untagged", WallpaperType = "scene" };
        var empty = new ClassificationIndex([], rules);
        var ctx = new WallpaperSearchContext(item, empty, ["Group A"], static s => s, false, false, false, 4096);

        bool MatchRaw(string q) => WallpaperSearchQuery.Parse(q, rules, expandAliases: false).Matches(ctx);
        bool MatchExpanded(string q) => WallpaperSearchQuery.Parse(q, rules, expandAliases: true).Matches(ctx);

        check(MatchRaw("鸣潮") && MatchRaw("雷电将军") && MatchRaw("鳴潮") && !MatchRaw("原神"),
            "Local title search matches Traditional Han titles with Simplified queries without alias expansion");

        item.Title = "Ｆｒｉｅｒｅｎ · フリーレン 4K";
        check(MatchRaw("frieren") && MatchRaw("ふりーれん") && MatchExpanded("芙莉莲") && !MatchRaw("ふりーれん －4k"),
            "Local title search matches Fullwidth Latin and Katakana titles with ASCII/Hiragana and fullwidth negation");

        item.Title = "Ｒｅ：Ｚｅｒｏ Rem";
        check(MatchRaw("rezero") && MatchRaw("re:zero") && MatchRaw("Ｒｅ：Ｚｅｒｏ"),
            "Local title search matches compact key rezero against fullwidth punctuated Ｒｅ：Ｚｅｒｏ");

        item.Title = "Re:Zero Starting Life";
        check(MatchRaw("rezero") && MatchRaw("Re:Zero"),
            "Local title search matches compact key rezero against ASCII punctuated Re:Zero");

        item.Title = "ＢＡ 4K";
        check(MatchExpanded("蔚蓝档案"), "Fullwidth short acronym ＢＡ matches word boundary");
        item.Title = "Background";
        check(!MatchExpanded("蔚蓝档案"), "Short acronym still rejects mid-word match");

        item.Title = "Hatsune Miku";
        check(MatchExpanded("芙宁娜｜初音") && !MatchExpanded("芙宁娜｜菲伦")
            && MatchExpanded("“Hatsune Miku”") && MatchExpanded("「Hatsune Miku」"),
            "Local search honors fullwidth ｜ OR and “”/「」 quotes");

        // Verify 0 B allocation on the local hot path across Traditional Han, Katakana, and Fullwidth titles.
        item.Title = "鳴潮 · 雷電將軍 Ｆｒｉｅｒｅｎ フリーレン";
        var hotQuery = WallpaperSearchQuery.Parse("鸣潮 雷电将军 ふりーれん frieren", rules, expandAliases: false);
        for (int i = 0; i < 64; i++) hotQuery.Matches(ctx);
        long before = GC.GetAllocatedBytesForCurrentThread();
        int hits = 0;
        for (int i = 0; i < 1000; i++)
            if (hotQuery.Matches(ctx)) hits++;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        check(hits == 1000 && allocated == 0,
            $"Local normalized hot path (Trad Han + Kana + Fullwidth): {hits} hits, {allocated} B allocated");
    }

    private static void CheckMissingAcgAndPinyinAliases(Action<bool, string> check)
    {
        var index = WorkshopAliasIndex.Shared;
        foreach (var (query, expected) in new (string, string)[]
        {
            ("fn", "芙宁娜"),
            ("FN", "Furina"),
            ("星铁", "Honkai: Star Rail"),
            ("胜利女神", "NIKKE"),
            ("妮姬", "勝利の女神"),
            ("我推的孩子", "Oshi no Ko"),
            ("推しの子", "我推的孩子"),
            ("黑神话", "Black Myth: Wukong"),
            ("败犬女主", "Make Heroine ga Oo Sugiru!"),
            ("重返未来1999", "Reverse: 1999"),
            ("赛博朋克2077", "Cyberpunk 2077"),
            ("P5", "女神异闻录5"),
            ("p5", "Persona 5"),
            ("Apex", "Apex Legends"),
        })
        {
            var res = index.Resolve(query);
            check(res.IsExactMatch && res.Aliases.Any(a => a.DisplayText == expected),
                $"AliasPack M8 recall: {query} -> {expected}");
        }

        // Verify short Latin aliases fn/p5 respect word boundaries in local search.
        var rules = ClassificationRules.Parse(File.ReadAllText("WallArchivist/Assets/ClassificationRules.json"));
        var item = new WallpaperInfo { Title = "info mp5 wallpaper", ProjectJsonPath = "untagged" };
        var ctx = new WallpaperSearchContext(item, new ClassificationIndex([], rules), [], static s => s, false, false, false, 1024);
        check(!WallpaperSearchQuery.Parse("fn", rules).Matches(ctx)
            && !WallpaperSearchQuery.Parse("p5", rules).Matches(ctx),
            "Short aliases fn and p5 do not falsely match substrings like info / mp5");
        item.Title = "FN Furina 4K";
        check(WallpaperSearchQuery.Parse("fn", rules).Matches(ctx),
            "Short alias fn matches whole-word FN and Furina titles");
    }

    private static void CheckInputDialogSecondaryMonitorCentering(Action<bool, string> check)
    {
        // Primary monitor: outer=(0,0,1920,1080), work=(0,0,1920,1040)
        var primary = WindowPlacementMath.CenteredRelative(
            new(0, 0, 1920, 1040), new(0, 0, 1920, 1080), 420, 200);
        check(primary == new WindowPlacementMath.Bounds(750, 420, 420, 200),
            $"InputDialog primary centering: {primary}");

        // Secondary monitor on right: outer=(1920,0,2560,1440), work=(1920,0,2560,1400)
        // Relative coords must NOT include outer.X (1920) a second time!
        var rightOuter = new WindowPlacementMath.Bounds(1920, 0, 2560, 1440);
        var rightWork = new WindowPlacementMath.Bounds(1920, 0, 2560, 1400);
        var rightRel = WindowPlacementMath.CenteredRelative(rightWork, rightOuter, 630, 300);
        check(rightRel == new WindowPlacementMath.Bounds(965, 550, 630, 300)
            && rightOuter.X + rightRel.X == 2885
            && rightOuter.X + rightRel.X + rightRel.Width <= rightWork.X + rightWork.Width,
            $"InputDialog right-monitor centering avoids double OuterBounds offset: rel={rightRel}");

        // Secondary monitor on left (negative coordinates) with left taskbar:
        var leftOuter = new WindowPlacementMath.Bounds(-1920, 0, 1920, 1080);
        var leftWork = new WindowPlacementMath.Bounds(-1860, 0, 1860, 1080);
        var leftRel = WindowPlacementMath.CenteredRelative(leftWork, leftOuter, 420, 200);
        int leftGlobalX = leftOuter.X + leftRel.X;
        check(leftRel == new WindowPlacementMath.Bounds(780, 440, 420, 200)
            && leftGlobalX == -1140
            && leftGlobalX >= leftWork.X
            && leftGlobalX + leftRel.Width <= leftWork.X + leftWork.Width,
            $"InputDialog left-monitor negative-coord centering: rel={leftRel}, globalX={leftGlobalX}");

        // Oversized dialog clamps cleanly to work area.
        var clamped = WindowPlacementMath.CenteredRelative(
            new(1920, 0, 800, 600), new(1920, 0, 800, 600), 1200, 900);
        check(clamped == new WindowPlacementMath.Bounds(0, 0, 800, 600),
            "InputDialog oversized dimensions clamp cleanly inside work area");

        var repo = CheckTestHelpers.FindRepoDirectory("WallArchivist", "Views", "InputDialog.xaml.cs");
        check(repo is not null, "Locate InputDialog.xaml.cs for placement guard");
        if (repo is not null)
        {
            string source = File.ReadAllText(Path.Combine(repo.FullName, "WallArchivist", "Views", "InputDialog.xaml.cs"));
            check(source.Contains("WindowPlacementMath.CenteredRelative", StringComparison.Ordinal)
                && source.Contains("display.OuterBounds", StringComparison.Ordinal),
                "InputDialog.xaml.cs routes MoveAndResize through WindowPlacementMath.CenteredRelative(workArea, outerBounds)");
        }
    }

    private static void CheckAutoHideMixedDpiScaling(Action<bool, string> check)
    {
        // Dock initialized at 150% DPI (144) with 540 physical pixels -> 360 DIPs
        double dips = WindowPlacementMath.PixelsToDips(540, 144u);
        check(Math.Abs(dips - 360.0) < 0.001, $"PixelsToDips(540, 144) == {dips}");

        // Moving to 100% (96 DPI), 125% (120 DPI), 200% (192 DPI) rescales cleanly without drift
        check(WindowPlacementMath.ScaleDockWidth(dips, 96u, 1920) == 360
            && WindowPlacementMath.ScaleDockWidth(dips, 120u, 1920) == 450
            && WindowPlacementMath.ScaleDockWidth(dips, 192u, 3840) == 720,
            "AutoHideService mixed-DPI dock width rescales accurately across 100%/125%/150%/200% monitors");

        // Narrow work area clamps dock width safely
        check(WindowPlacementMath.ScaleDockWidth(dips, 192u, 600) == 600,
            "ScaleDockWidth clamps to narrow monitor work area");

        // Zero DPI fallback avoids NaN / division by zero
        check(Math.Abs(WindowPlacementMath.PixelsToDips(360, 0u) - 360.0) < 0.001
            && WindowPlacementMath.ScaleDockWidth(360.0, 0u, 1920) == 360
            && WindowPlacementMath.ScaleEdgeWidth(8, 0u) == 8,
            "Zero DPI gracefully falls back to 96 DPI");

        // Edge trigger width scales linearly with monitor DPI
        check(WindowPlacementMath.ScaleEdgeWidth(8, 96u) == 8
            && WindowPlacementMath.ScaleEdgeWidth(8, 144u) == 12
            && WindowPlacementMath.ScaleEdgeWidth(8, 192u) == 16,
            "AutoHideService edge hover strip scales cleanly across mixed DPI");

        var repo = CheckTestHelpers.FindRepoDirectory("WallArchivist", "Services", "AutoHideService.cs");
        check(repo is not null, "Locate AutoHideService.cs for GetDpiForMonitor guard");
        if (repo is not null)
        {
            string source = File.ReadAllText(Path.Combine(repo.FullName, "WallArchivist", "Services", "AutoHideService.cs"));
            check(source.Contains("GetDpiForMonitor", StringComparison.Ordinal)
                && source.Contains("_dockWidthDips", StringComparison.Ordinal)
                && source.Contains("WindowPlacementMath.ScaleDockWidth", StringComparison.Ordinal),
                "AutoHideService queries GetDpiForMonitor and rescales _dockWidth from DIPs");
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private static void CheckBilibiliWafHtmlResilience(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-bili-waf-");
        try
        {
            // Seed a valid DPAPI session so authenticated endpoints can be exercised offline.
            var sessionStore = new BilibiliSessionStore(tempDir.FullName);
            sessionStore.Save(new BilibiliSessionData("sess", "jct", "12345", DateTimeOffset.UtcNow));

            const string wafHtml = "<!DOCTYPE html><html><head><title>412 Precondition Failed</title></head><body>WAF Blocked</body></html>";
            HttpResponseMessage Html200() => new(HttpStatusCode.OK)
            {
                Content = new StringContent(wafHtml, Encoding.UTF8, "text/html")
            };

            using var handler = new StubHttpHandler(_ => Html200());
            using var client = new BilibiliApiClient(tempDir.FullName, handler, TimeSpan.Zero);

            // 1. GetVideoDetailAsync degrades cleanly to null (no JsonException)
            var detail = client.GetVideoDetailAsync("BV1xx411c7mD", CancellationToken.None).GetAwaiter().GetResult();
            check(detail is null, "BilibiliApiClient.GetVideoDetailAsync returns null on HTML WAF response");

            // 2. PollQrCodeAsync degrades cleanly to Error result (no JsonException)
            var poll = client.PollQrCodeAsync("fake-qr-key", CancellationToken.None).GetAwaiter().GetResult();
            check(poll.State == BilibiliQrPollState.Error,
                "BilibiliApiClient.PollQrCodeAsync returns Error state on HTML WAF response");

            // 3. GetPinnedCommentTextAsync degrades cleanly to null
            var pinned = client.GetPinnedCommentTextAsync(123456, 0, CancellationToken.None).GetAwaiter().GetResult();
            check(pinned is null, "BilibiliApiClient.GetPinnedCommentTextAsync returns null on HTML WAF response");

            // 4. Cleanup endpoints return failed BilibiliCleanupResult (no JsonException)
            var cleanup = client.RemoveFromWatchLaterAsync(123456, CancellationToken.None).GetAwaiter().GetResult();
            check(!cleanup.Success, "BilibiliApiClient.RemoveFromWatchLaterAsync degrades cleanly on HTML WAF response");

            // 5. Throwing endpoints throw clean InvalidOperationException / HttpRequestException — NEVER JsonException!
            static bool ThrowsTypedNotJson(Func<Task> action, out Exception? caught)
            {
                try
                {
                    action().GetAwaiter().GetResult();
                    caught = null;
                    return false;
                }
                catch (JsonException ex)
                {
                    caught = ex;
                    return false;
                }
                catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException)
                {
                    caught = ex;
                    return true;
                }
            }

            check(ThrowsTypedNotJson(() => client.GenerateQrCodeAsync(CancellationToken.None), out var qrEx),
                $"GenerateQrCodeAsync throws typed error instead of JsonException ({qrEx?.GetType().Name})");
            check(ThrowsTypedNotJson(() => client.GetAccountInfoAsync(CancellationToken.None), out var navEx),
                $"GetAccountInfoAsync throws typed error instead of JsonException ({navEx?.GetType().Name})");
            check(ThrowsTypedNotJson(() => client.GetWatchLaterAsync(CancellationToken.None), out var wlEx),
                $"GetWatchLaterAsync throws typed error instead of JsonException ({wlEx?.GetType().Name})");
            check(ThrowsTypedNotJson(() => client.GetFavoriteFoldersAsync(12345, CancellationToken.None), out var ffEx),
                $"GetFavoriteFoldersAsync throws typed error instead of JsonException ({ffEx?.GetType().Name})");
            check(ThrowsTypedNotJson(() => client.GetFavoriteFolderItemsAsync(999, 1, 20, CancellationToken.None), out var fiEx),
                $"GetFavoriteFolderItemsAsync throws typed error instead of JsonException ({fiEx?.GetType().Name})");

            // 6. Non-object JSON (e.g. array/string) and oversized declared Content-Length also degrade cleanly
            using var nonObjHandler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("\"blocked\"", Encoding.UTF8, "application/json")
            });
            using var nonObjClient = new BilibiliApiClient(tempDir.FullName, nonObjHandler, TimeSpan.Zero);
            check(nonObjClient.GetVideoDetailAsync("BV1xx411c7mD", CancellationToken.None).GetAwaiter().GetResult() is null
                && nonObjClient.PollQrCodeAsync("fake-qr-key", CancellationToken.None).GetAwaiter().GetResult().State == BilibiliQrPollState.Error,
                "BilibiliApiClient guards non-object JSON payloads cleanly");

            using var oversizeHandler = new StubHttpHandler(_ =>
            {
                var content = new StringContent("{}", Encoding.UTF8, "application/json");
                content.Headers.ContentLength = 10L * 1024 * 1024;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            });
            using var oversizeClient = new BilibiliApiClient(tempDir.FullName, oversizeHandler, TimeSpan.Zero);
            check(oversizeClient.GetVideoDetailAsync("BV1xx411c7mD", CancellationToken.None).GetAwaiter().GetResult() is null,
                "BilibiliApiClient rejects >4 MB API response payloads cleanly");
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch { }
        }
    }

    private static void CheckSessionStateAtomicTempIsolation(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-session-atomic-");
        try
        {
            string targetPath = Path.Combine(tempDir.FullName, SessionStateStore.FileName);
            string tmp1 = SessionStateStore.BuildAtomicTempPath(targetPath);
            string tmp2 = SessionStateStore.BuildAtomicTempPath(targetPath);
            check(tmp1 != tmp2
                && tmp1.EndsWith(".tmp", StringComparison.Ordinal)
                && tmp2.EndsWith(".tmp", StringComparison.Ordinal)
                && tmp1 != targetPath + ".tmp"
                && Path.GetDirectoryName(tmp1) == tempDir.FullName,
                "SessionStateStore.BuildAtomicTempPath generates unique GUID .tmp paths in the same directory");

            // Concurrent writes across multiple stores must never leave lingering *.tmp files or corrupt JSON.
            var tasks = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
            {
                using var store = new SessionStateStore(tempDir.FullName, debounceMs: 50);
                for (int i = 0; i < 6; i++)
                {
                    store.SaveImmediate(new SessionState
                    {
                        WindowMode = (worker + i) % 2 == 0 ? SessionWindowMode.Dock : SessionWindowMode.Windowed,
                        SearchText = $"worker-{worker}-iter-{i}",
                        ScrollVerticalOffset = worker * 100 + i
                    });
                }
            })).ToArray();
            Task.WaitAll(tasks);

            string[] lingeringTemps = Directory.GetFiles(tempDir.FullName, "*.tmp");
            using var reader = new SessionStateStore(tempDir.FullName);
            var loaded = reader.Load();
            check(lingeringTemps.Length == 0 && loaded is not null && loaded.SearchText.StartsWith("worker-", StringComparison.Ordinal),
                $"Concurrent SessionStateStore atomic writes leave 0 lingering .tmp files and valid JSON (temps={lingeringTemps.Length})");
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch { }
        }
    }
}
