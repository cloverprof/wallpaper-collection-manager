using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class SearchChipsAndCommunityVersionChecks
{
    public static void Run(Action<bool, string> check)
    {
        TestSearchChipCommitDedupeAndDecoupledDraft(check);
        TestSearchChipQuotedMultiWordAndChineseSyntax(check);
        TestSearchChipToggleRemoveAndRestore(check);
        TestSearchChipFilterIntegration(check);
        TestCommunityVersionStrictlyNewer(check);
        TestClassificationStoreReadsBundledManifest(check);
        TestManifestCheckBlocksDowngradeOverHttp(check);
    }

    private static void TestSearchChipCommitDedupeAndDecoupledDraft(Action<bool, string> check)
    {
        var state = new SearchChipState();
        check(!state.HasCommitted && !state.HasAny && state.EffectiveQuery == "",
            "SearchChipState starts empty");

        // Live preview before Enter
        state.SetDraft("原神");
        check(!state.HasCommitted && state.HasAny && state.EffectiveQuery == "原神",
            "Uncommitted draft participates in EffectiveQuery without becoming a committed chip");

        // Press Enter -> commits chip & clears draft
        var (changed, draftCleared) = state.CommitDraft();
        check(changed && draftCleared && state.DraftText == "" && state.CommittedTokens.Count == 1
            && state.CommittedTokens[0] == "原神" && state.EffectiveQuery == "原神",
            "CommitDraft turns draft into a committed chip and clears draft");

        // Type second draft, edit it, backspace it, clear it -> committed chip MUST remain!
        state.SetDraft("芙宁娜");
        check(state.EffectiveQuery == "原神 芙宁娜",
            "Live draft overlays committed chips in EffectiveQuery");
        state.SetDraft("芙");
        check(state.CommittedTokens.SequenceEqual(["原神"]) && state.EffectiveQuery == "原神 芙",
            "Editing draft never removes committed chips");
        state.ClearDraft();
        check(state.CommittedTokens.SequenceEqual(["原神"]) && state.EffectiveQuery == "原神",
            "Clearing draft (×, Backspace, Esc) never removes committed chips");

        // Duplicate commit (case/quote insensitive) is ignored while draft still clears
        state.SetDraft("原神");
        var dup = state.CommitDraft();
        check(!dup.ChipsChanged && dup.DraftCleared && state.DraftText == ""
            && state.CommittedTokens.SequenceEqual(["原神"]),
            "Duplicate keyword does not add duplicate chip, yet still clears draft");

        state.SetDraft("TYPE:VIDEO");
        state.CommitDraft();
        state.SetDraft("type:video");
        var dupCase = state.CommitDraft();
        check(!dupCase.ChipsChanged && dupCase.DraftCleared
            && state.CommittedTokens.Count == 2,
            "Duplicate ASCII syntax token dedupes case-insensitively");

        // Polarity differs: -原神 is distinct from 原神
        state.SetDraft("-原神");
        var negCommit = state.CommitDraft();
        check(negCommit.ChipsChanged && state.CommittedTokens.Count == 3
            && state.CommittedTokens[2] == "-原神",
            "Negated token keeps distinct polarity from positive token");

        // Blank draft commit clears whitespace without adding ghost chip
        state.SetDraft("   ");
        var wsCommit = state.CommitDraft();
        check(!wsCommit.ChipsChanged && wsCommit.DraftCleared && state.DraftText == ""
            && state.CommittedTokens.Count == 3,
            "Whitespace-only draft clears without adding a chip");

        // Empty-value prefix token like work: does not create a dead chip
        state.SetDraft("work:");
        var emptyPrefix = state.CommitDraft();
        check(!emptyPrefix.ChipsChanged && emptyPrefix.DraftCleared && state.CommittedTokens.Count == 3,
            "Empty-value field prefix does not commit a dead chip");
    }

    private static void TestSearchChipQuotedMultiWordAndChineseSyntax(Action<bool, string> check)
    {
        var state = new SearchChipState();
        state.SetDraft("鸣潮 -横屏 \"Raiden Shogun\" char:\"Hu Tao\" 作品:原神 类型:视频 -类型:网页");
        var (changed, _) = state.CommitDraft();
        check(changed && state.CommittedTokens.Count == 7,
            "Multi-token input splits into independent removable chips while preserving quoted phrases");
        check(state.CommittedTokens[0] == "鸣潮"
            && state.CommittedTokens[1] == "-横屏"
            && state.CommittedTokens[2] == "\"Raiden Shogun\""
            && state.CommittedTokens[3] == "char:\"Hu Tao\""
            && state.CommittedTokens[4] == "作品:原神"
            && state.CommittedTokens[5] == "类型:视频"
            && state.CommittedTokens[6] == "-类型:网页",
            "Quoted phrases, exclusions, and Chinese field prefixes stay intact");

        // Unclosed quote closes cleanly on tokenize so round-trip never splits it
        var unclosed = SearchChipState.SplitInputTokens("\"Star Rail");
        check(unclosed.Count == 1 && unclosed[0] == "\"Star Rail\"",
            "Unclosed quote is closed cleanly to preserve single-chip round-trip");

        // FormatDisplayValue unquotes and reports negation
        check(SearchChipState.FormatDisplayValue("-横屏", out bool neg1) == "横屏" && neg1,
            "Negated chip formats as exclusion without leading minus");
        check(SearchChipState.FormatDisplayValue("\"Raiden Shogun\"", out bool neg2) == "Raiden Shogun" && !neg2,
            "Quoted phrase chip strips surrounding quotes for display");
        check(SearchChipState.FormatDisplayValue("char:\"Hu Tao\"", out bool neg3) == "char:Hu Tao" && !neg3,
            "Quoted field chip strips value quotes for display");

        // Verify all Chinese chips used by the ? help flyout parse into valid non-empty queries
        string[] helpTokens =
        [
            "类型:视频", "类型:场景", "类型:网页", "大小:<50m", "大小:>100m",
            "状态:未分类", "状态:收藏", "状态:手动", "状态:已缓存", "状态:已调主题",
            "-r18", "-类型:网页",
            "色调:蓝", "色调:多彩", "色调:黑白", "明暗:暗色", "繁简:简洁", "繁简:丰富",
            "画风:二次元", "画风:写实"
        ];
        foreach (string tok in helpTokens)
        {
            check(!WallpaperSearchQuery.Parse(tok).IsEmpty, $"Help chip token parses cleanly: {tok}");
        }
    }

    private static void TestSearchChipToggleRemoveAndRestore(Action<bool, string> check)
    {
        var state = new SearchChipState();
        state.AddCommitted("原神 鸣潮");
        state.SetDraft("星铁");

        // Removing one committed chip preserves other committed chips AND draft
        check(state.RemoveToken("原神")
            && state.CommittedTokens.SequenceEqual(["鸣潮"])
            && state.DraftText == "星铁"
            && state.EffectiveQuery == "鸣潮 星铁",
            "Removing a single chip preserves remaining chips and live draft");

        // Toggling a syntax chip adds to committed without wiping draft
        check(state.ToggleChipToken("类型:视频")
            && state.CommittedTokens.SequenceEqual(["鸣潮", "类型:视频"])
            && state.DraftText == "星铁",
            "Toggling a syntax chip commits it cleanly without touching draft");

        // Toggling an active uncommitted draft token removes it from draft
        check(state.ContainsActiveToken("星铁")
            && state.ToggleChipToken("星铁")
            && state.DraftText == ""
            && state.CommittedTokens.SequenceEqual(["鸣潮", "类型:视频"]),
            "Toggling a token currently in draft removes it from draft");

        // Saved view / session round-trip restores all tokens as independent chips and clears draft
        string saved = state.EffectiveQuery;
        var restored = new SearchChipState();
        restored.LoadFromCombined(saved);
        check(restored.DraftText == "" && restored.CommittedTokens.SequenceEqual(["鸣潮", "类型:视频"]),
            "LoadFromCombined restores saved view tokens as independent chips");

        // ReplaceWithSingle keeps multi-word wallpaper name as a single chip
        restored.ReplaceWithSingle("My Rainy Night");
        check(restored.CommittedTokens.Count == 1
            && restored.CommittedTokens[0] == "\"My Rainy Night\""
            && restored.DraftText == "",
            "ReplaceWithSingle wraps multi-word titles as one chip");

        // ClearAll wipes both committed chips and draft
        restored.SetDraft("temp");
        restored.ClearAll();
        check(!restored.HasCommitted && !restored.HasAny && restored.EffectiveQuery == "",
            "ClearAll removes both committed chips and uncommitted draft");
    }

    private static void TestSearchChipFilterIntegration(Action<bool, string> check)
    {
        var rules = ClassificationRules.Parse("""
        {
          "version": 1,
          "works": [{ "id": "genshin", "name": "原神", "characters": [{ "id": "furina", "name": "芙宁娜" }] }],
          "scenery": [{ "id": "rain", "name": "雨景" }]
        }
        """);
        var inputs = new[]
        {
            new ClassificationInput("p1", "101", "原神 芙宁娜 横屏", null, "Video", [], [], null, null),
            new ClassificationInput("p2", "102", "原神 芙宁娜 雨景", null, "Video", [], [], null, null),
            new ClassificationInput("p3", "103", "原神 雨景", null, "Scene", [], [], null, null)
        };
        var index = new ClassificationIndex(inputs, rules);
        WallpaperSearchContext MakeCtx(string path, string title, string type) =>
            new(new WallpaperInfo { ProjectJsonPath = path, Title = title, WallpaperType = type },
                index, [], s => s, false, false, false, 10 * 1024 * 1024);

        var wps = new[]
        {
            MakeCtx("p1", "原神 芙宁娜 横屏", "Video"),
            MakeCtx("p2", "原神 芙宁娜 雨景", "Video"),
            MakeCtx("p3", "原神 雨景", "Scene")
        };

        var chips = new SearchChipState();
        chips.SetDraft("原神");
        chips.CommitDraft();
        chips.SetDraft("-横屏");
        chips.CommitDraft();
        chips.SetDraft("芙宁娜"); // live uncommitted draft

        var combined = WallpaperSearchQuery.Parse(chips.EffectiveQuery);
        var hits = wps.Where(c => combined.Matches(c)).Select(c => c.Wallpaper.ProjectJsonPath).ToArray();
        check(hits.SequenceEqual(["p2"]),
            "Combined committed chips + live draft filter accurately");

        // Clearing draft broadens back to committed chips only (does not lose 原神 or -横屏)
        chips.ClearDraft();
        var afterClearDraft = WallpaperSearchQuery.Parse(chips.EffectiveQuery);
        var hitsAfter = wps.Where(c => afterClearDraft.Matches(c)).Select(c => c.Wallpaper.ProjectJsonPath).ToArray();
        check(hitsAfter.SequenceEqual(["p2", "p3"]),
            "Clearing draft retains committed chips filter");
    }

    private static void TestCommunityVersionStrictlyNewer(Action<bool, string> check)
    {
        var baseTime = new DateTimeOffset(2026, 12, 23, 15, 19, 8, TimeSpan.Zero);
        CommunityPackManifest MakeManifest(string version, string sha, DateTimeOffset updatedAt) =>
            new(CommunityPackManifest.CurrentFormat, version, 1, updatedAt, "community-classification.json", sha, 10, 20, 5, 100);

        var olderRemote = MakeManifest("2026.12.12.1", "OLD_SHA", baseTime.AddDays(-11));
        var sameVerSameSha = MakeManifest("2026.12.23.2", "LOCAL_SHA", baseTime);
        var sameVerOlderTime = MakeManifest("2026.12.23.2", "DIFF_SHA", baseTime.AddHours(-1));
        var sameVerNewerTime = MakeManifest("2026.12.23.2", "DIFF_SHA", baseTime.AddHours(2));
        var newerPatch10 = MakeManifest("2026.12.23.10", "NEW_SHA", baseTime.AddHours(1));
        var newerDate = MakeManifest("2026.12.24.1", "NEW_SHA2", baseTime.AddDays(1));

        check(!CommunityVersionComparer.IsStrictlyNewer(olderRemote, "LOCAL_SHA", "2026.12.23.2", baseTime),
            "Older remote 2026.12.12.1 never triggers update over local 2026.12.23.2");
        check(!CommunityVersionComparer.IsStrictlyNewer(sameVerSameSha, "LOCAL_SHA", "2026.12.23.2", baseTime),
            "Identical SHA never triggers update");
        check(!CommunityVersionComparer.IsStrictlyNewer(sameVerOlderTime, "LOCAL_SHA", "2026.12.23.2", baseTime),
            "Same version with older timestamp never triggers update");
        check(CommunityVersionComparer.IsStrictlyNewer(sameVerNewerTime, "LOCAL_SHA", "2026.12.23.2", baseTime),
            "Same version with strictly newer timestamp triggers update");
        check(CommunityVersionComparer.IsStrictlyNewer(newerPatch10, "LOCAL_SHA", "2026.12.23.2", baseTime),
            "Numeric version compare treats 2026.12.23.10 as newer than 2026.12.23.2");
        check(CommunityVersionComparer.IsStrictlyNewer(newerDate, "LOCAL_SHA", "2026.12.23.2", baseTime),
            "Newer date version triggers update");
        check(CommunityVersionComparer.IsStrictlyNewer(olderRemote, "LOCAL_SHA", null, null),
            "Legacy SHA-only caller without version/timestamp preserves SHA mismatch behavior");
        check(!CommunityVersionComparer.IsStrictlyNewer(olderRemote, "LOCAL_SHA", "custom-local.json", baseTime),
            "Non-numeric local label falls back to UpdatedAt and blocks older remote");
        check(CommunityVersionComparer.IsStrictlyNewer(newerDate, "LOCAL_SHA", "custom-local.json", baseTime),
            "Non-numeric local label allows strictly newer UpdatedAt");
    }

    private static void TestClassificationStoreReadsBundledManifest(Action<bool, string> check)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"wa-bundled-manifest-{Guid.NewGuid():N}");
        string profileDir = Path.Combine(tempRoot, "profile");
        string assetsDir = Path.Combine(tempRoot, "assets");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(assetsDir);
        try
        {
            const string rulesJson = """{ "version": 1, "works": [{ "id": "w1", "name": "作品一" }], "scenery": [] }""";
            string rulesPath = Path.Combine(assetsDir, "ClassificationRules.json");
            File.WriteAllText(rulesPath, rulesJson, Encoding.UTF8);

            var manifest = new CommunityPackManifest(
                CommunityPackManifest.CurrentFormat,
                "2026.12.23.2",
                2,
                new DateTimeOffset(2026, 12, 23, 15, 19, 8, TimeSpan.Zero),
                "community-classification.json",
                CommunityClassification.ComputeSha256(rulesJson),
                1, 0, 0, 0);
            File.WriteAllText(
                Path.Combine(assetsDir, "CommunityManifest.json"),
                JsonSerializer.Serialize(manifest, ClassificationRules.JsonOptions),
                Encoding.UTF8);

            var store = new ClassificationStore(profileDir, rulesPath);
            var loaded = store.ReadCommunityLayer();
            check(!loaded.HasDownloadedPack
                && loaded.State.Source == "bundled"
                && loaded.State.InstalledVersion == "2026.12.23.2"
                && loaded.State.InstalledRevision == 2
                && loaded.State.UpdatedAt == manifest.UpdatedAt,
                "ClassificationStore populates bundled community version and timestamp from sibling CommunityManifest.json");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void TestManifestCheckBlocksDowngradeOverHttp(Action<bool, string> check)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string url = $"http://127.0.0.1:{port}/manifest.json";

        var oldManifest = new CommunityPackManifest(
            CommunityPackManifest.CurrentFormat,
            "2026.12.12.1",
            1,
            new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero),
            "community-classification.json",
            "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
            100, 500, 20, 1200);
        string body = JsonSerializer.Serialize(oldManifest, ClassificationRules.JsonOptions);
        byte[] bodyBytes = Encoding.UTF8.GetBytes(body);

        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(serverCts.Token); }
                catch { break; }

                using (client)
                await using (var stream = client.GetStream())
                {
                    byte[] reqBuf = new byte[1024];
                    _ = await stream.ReadAsync(reqBuf, serverCts.Token);
                    string header = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
                    byte[] headerBytes = Encoding.ASCII.GetBytes(header);
                    await stream.WriteAsync(headerBytes, serverCts.Token);
                    await stream.WriteAsync(bodyBytes, serverCts.Token);
                    await stream.FlushAsync(serverCts.Token);
                }
            }
        });

        try
        {
            var localTime = new DateTimeOffset(2026, 12, 23, 15, 19, 8, TimeSpan.Zero);
            var silentResult = CommunityClassification.CheckManifestOnlyAsync(
                "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB",
                CancellationToken.None,
                [url],
                currentVersion: "2026.12.23.2",
                currentUpdatedAt: localTime).GetAwaiter().GetResult();
            check(silentResult is null,
                "CheckManifestOnlyAsync suppresses older remote manifest even when SHA-256 differs");

            var downloadResult = CommunityClassification.CheckAndDownloadAsync(
                "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB",
                forceDirect: true,
                CancellationToken.None,
                [url],
                currentVersion: "2026.12.23.2",
                currentUpdatedAt: localTime).GetAwaiter().GetResult();
            check(!downloadResult.Updated && downloadResult.PackJson is null,
                "CheckAndDownloadAsync refuses to download/downgrade when remote version is older than local");

            var upgradeCheck = CommunityClassification.CheckManifestOnlyAsync(
                "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB",
                CancellationToken.None,
                [url],
                currentVersion: "2026.12.10.1",
                currentUpdatedAt: localTime.AddDays(-20)).GetAwaiter().GetResult();
            check(upgradeCheck is not null && upgradeCheck.Version == "2026.12.12.1",
                "CheckManifestOnlyAsync still reports remote manifest when remote is strictly newer than local");
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { serverTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
        }
    }
}
