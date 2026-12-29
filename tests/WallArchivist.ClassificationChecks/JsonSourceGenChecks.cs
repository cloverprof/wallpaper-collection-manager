using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class JsonSourceGenChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckSourceGenTypeInfoResolution(check);
        CheckWireParityAndRoundTrip(check);
        CheckCaseInsensitivityMissingAndExtraFields(check);
        CheckColdAndHotBenchmarks(check);
        CheckProductionZeroReflectionGuards(check);
        Console.WriteLine("JsonSerializer source-generator checks passed.");
    }

    private static void CheckSourceGenTypeInfoResolution(Action<bool, string> check)
    {
        JsonTypeInfo[] migratedTypeInfos =
        [
            // ClassificationJsonContext & DefaultCompactJsonContext
            ClassificationJsonContext.WebIndented.OnboardingRecord,
            ClassificationJsonContext.WebIndented.WallpaperSharePack,
            ClassificationJsonContext.WebIndented.CommunitySubmissionEnvelope,
            ClassificationJsonContext.WebIndented.LegacyExportPayload,
            ClassificationJsonContext.WebCompact.CompactExportPayload,
            ClassificationJsonContext.WebCompact.ClassificationRules,
            DefaultCompactJsonContext.Default.ProjectJson,
            DefaultCompactJsonContext.Default.StringArray,
            DefaultCompactJsonContext.Indented.ListString,
            DefaultCompactJsonContext.Indented.IgnorePayload,
            DefaultCompactJsonContext.CaseInsensitive.IgnorePayload,
            // AppStoresJsonContext & AppStoresDefaultJsonContext
            AppStoresJsonContext.FxStore.WallpaperFxProfile,
            AppStoresDefaultJsonContext.Default.PlaybackConfig,
            AppStoresDefaultJsonContext.Indented.PlaybackConfig,
            AppStoresDefaultJsonContext.Default.PersistedPayload,
            AppStoresDefaultJsonContext.ConfigStore.PersistedState,
            // BilibiliWorkshopJsonContext & Workshop contexts
            BilibiliWorkshopJsonContext.WebIndented.StatsCachePayload,
            BilibiliWorkshopJsonContext.WebIndented.HistoryPayload,
            BilibiliWorkshopJsonContext.WebIndented.PendingExportPayload,
            BilibiliWorkshopJsonContext.WebIndented.AnalysisReportPayload,
            BilibiliWorkshopJsonContext.WebCompact.BilibiliSessionData,
            BilibiliWorkshopJsonContext.CandidatePrefs.BilibiliCandidatePreferences,
            BilibiliWorkshopJsonContext.HarvestCheckpoint.BilibiliHarvestCheckpoint,
            WorkshopThumbnailIndexJsonContext.Default.IndexPayload,
            WorkshopApiRequestJsonContext.Default.BangumiSubjectSearchRequest,
            WorkshopApiRequestJsonContext.Default.BangumiCharacterSearchRequest,
            WorkshopApiRequestJsonContext.Default.AniListGraphQlRequest
        ];

        bool allStrictlySourceGen = migratedTypeInfos.All(static ti =>
            ti.Options.TypeInfoResolver is JsonSerializerContext
            && ti.Options.TypeInfoResolverChain.Count == 1
            && ti.Options.TypeInfoResolverChain[0] is JsonSerializerContext);
        check(allStrictlySourceGen,
            $"JsonSourceGen: All {migratedTypeInfos.Length} newly migrated JsonTypeInfo instances resolve strictly from compile-time JsonSerializerContext");

        bool zeroReflectionEnumConverters =
            BilibiliWorkshopJsonContext.CandidatePrefs.Options.Converters.All(static c => c.GetType() != typeof(JsonStringEnumConverter))
            && BilibiliWorkshopJsonContext.HarvestCheckpoint.Options.Converters.All(static c => c.GetType() != typeof(JsonStringEnumConverter))
            && AppStoresJsonContext.HdExport.Options.Converters.All(static c => c.GetType() != typeof(JsonStringEnumConverter))
            && AppStoresJsonContext.NamingPresets.Options.Converters.All(static c => c.GetType() != typeof(JsonStringEnumConverter));
        check(zeroReflectionEnumConverters,
            "JsonSourceGen: All enum-converting contexts use typed JsonStringEnumConverter<TEnum> (zero reflection JsonStringEnumConverter)");
    }

    private static void CheckWireParityAndRoundTrip(Action<bool, string> check)
    {
        var refWebIndented = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        var refWebCompactRelaxed = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        var refWebPlain = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var refDefault = new JsonSerializerOptions();
        var refIndentedDefault = new JsonSerializerOptions { WriteIndented = true };
        var refConfigStore = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        var refCamelCompact = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false
        };
        var refBiliPrefs = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter() }
        };
        var refBiliCheckpoint = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter() }
        };

        var ts = new DateTimeOffset(2026, 12, 29, 10, 30, 0, TimeSpan.Zero);

        // 1. ProjectJson (Wallpaper Engine project.json hot path)
        const string sampleProjectJson = """
            {
              "title": "鸣潮 · 守岸人 4K",
              "preview": "preview.jpg",
              "type": "scene",
              "tags": ["Anime", "Approved", "Relaxing"],
              "author": "TestCreator",
              "contentrating": "Everyone",
              "approved": true,
              "general": { "subtheme": { "schemecolor": "0.1 0.2 0.3" } }
            }
            """;
        var pjSg = JsonSerializer.Deserialize(sampleProjectJson, DefaultCompactJsonContext.Default.ProjectJson);
        var pjRef = JsonSerializer.Deserialize<ProjectJson>(sampleProjectJson, refDefault);
        check(pjSg is not null && pjRef is not null
            && pjSg.title == pjRef.title
            && pjSg.preview == pjRef.preview
            && pjSg.type.GetString() == "scene"
            && pjSg.tags.GetArrayLength() == 3
            && pjSg.approved.ValueKind == JsonValueKind.True
            && pjSg.general?.subtheme?.schemecolor == "0.1 0.2 0.3",
            "JsonSourceGen Parity: ProjectJson deserializes identically to reflection");

        // 2. OnboardingRecord & SimilarIgnoreStore.IgnorePayload & Steam paths
        var onboarding = new OnboardingRecord(1, true, ts);
        check(JsonSerializer.Serialize(onboarding, ClassificationJsonContext.WebIndented.OnboardingRecord)
            == JsonSerializer.Serialize(onboarding, refWebIndented),
            "JsonSourceGen Parity: OnboardingRecord matches reflection byte-for-byte");

        var ignore = new SimilarIgnoreStore.IgnorePayload(1, ["workshop:100||workshop:200"]);
        string ignoreSg = JsonSerializer.Serialize(ignore, DefaultCompactJsonContext.Indented.IgnorePayload);
        string ignoreRef = JsonSerializer.Serialize(ignore, refIndentedDefault);
        var ignoreBack = JsonSerializer.Deserialize(ignoreSg, DefaultCompactJsonContext.CaseInsensitive.IgnorePayload);
        check(ignoreSg == ignoreRef && ignoreBack?.Pairs.SequenceEqual(ignore.Pairs) == true,
            "JsonSourceGen Parity: SimilarIgnoreStore.IgnorePayload matches reflection and round-trips");

        var steamPaths = new List<string> { @"D:\SteamLibrary", @"E:\壁纸库" };
        string steamSg = JsonSerializer.Serialize(steamPaths, DefaultCompactJsonContext.Indented.ListString);
        string steamRef = JsonSerializer.Serialize(steamPaths, refIndentedDefault);
        var steamBack = JsonSerializer.Deserialize(steamSg, DefaultCompactJsonContext.Default.StringArray);
        check(steamSg == steamRef && steamBack?.SequenceEqual(steamPaths) == true,
            "JsonSourceGen Parity: SteamLibraryService custom paths match reflection and round-trip");

        // 3. WallpaperSharePack & CommunitySubmissionEnvelope & ClassificationExchange
        var rules = new ClassificationRules(
            1,
            [new WorkRule("waves", "鸣潮", ["WuWa"], [new CharacterRule("shore", "守岸人", ["Shorekeeper"])])],
            [new NameRule("rain", "雨景", ["Rain"])],
            new Dictionary<string, ItemLabels> { ["1001"] = new(["waves"], [new CharacterReference("waves", "shore")], ["rain"], ["精选"]) });
        var sharePack = new WallpaperSharePack(
            WallpaperSharePack.CurrentFormat, 1, "精选分享包", "包含中文注释", ts,
            [new SharedWallpaperEntry("1001", "守岸人 4K", "守岸人", "scene", "Everyone", 123456, ["waves"], [new CharacterReference("waves", "shore")], ["rain"], ["精选"], null)],
            rules, null);
        check(sharePack.ToJson() == JsonSerializer.Serialize(sharePack, refWebIndented)
            && WallpaperSharePack.Parse(sharePack.ToJson()).Items.Length == 1,
            "JsonSourceGen Parity: WallpaperSharePack matches reflection byte-for-byte and round-trips");

        var subEnv = new CommunitySubmissionEnvelope(CommunitySubmissionEnvelope.CurrentFormat, ts, "tester", "notes", rules);
        check(CommunityClassification.SerializeCanonical(subEnv)
            == JsonSerializer.Serialize(subEnv, refWebIndented).Replace("\r\n", "\n", StringComparison.Ordinal),
            "JsonSourceGen Parity: CommunitySubmissionEnvelope canonical serialization matches reflection");

        string minSg = Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(rules, ClassificationJsonContext.WebCompact.ClassificationRules));
        string minRef = JsonSerializer.Serialize(rules, refWebCompactRelaxed);
        check(minSg == minRef,
            "JsonSourceGen Parity: CommunityClassification WebCompact ClassificationRules matches reflection byte-for-byte");

        var compactExport = new ClassificationExchange.CompactExportPayload(
            1, "wallarchivist-ai-compact-v1", "hint",
            new ClassificationExchange.CompactRuleCatalog(
                [new ClassificationExchange.CompactCatalogWork("waves", "鸣潮", ["WuWa"], [new ClassificationExchange.CompactCatalogCharacter("shore", "守岸人", null)])],
                [new ClassificationExchange.CompactCatalogScenery("rain", "雨景", ["Rain"])]),
            ["4k"],
            [new ClassificationExchange.CompactExportEntry("1001", "守岸人", "author", "scene", ["Anime"], ["waves"])]);
        check(JsonSerializer.Serialize(compactExport, ClassificationJsonContext.WebCompact.CompactExportPayload)
            == JsonSerializer.Serialize(compactExport, refWebCompactRelaxed),
            "JsonSourceGen Parity: ClassificationExchange.CompactExportPayload matches reflection byte-for-byte");

        // 4. PlaybackConfig, RandomPickDeckService.PersistedPayload, WallpaperConfigStore.PersistedState, WallpaperFxProfile
        var playback = new PlaybackConfig
        {
            CurrentPlayingPlaylist = "默认列表",
            PlayInterval = 180,
            PlayOrder = "Random",
            IsPlaying = true,
            TargetMonitorIndex = 1
        };
        string pbSg = JsonSerializer.Serialize(playback, AppStoresDefaultJsonContext.Indented.PlaybackConfig);
        string pbRef = JsonSerializer.Serialize(playback, refIndentedDefault);
        var pbBack = JsonSerializer.Deserialize(pbSg, AppStoresDefaultJsonContext.Default.PlaybackConfig);
        check(pbSg == pbRef && pbBack?.TargetMonitorIndex == 1 && pbBack.CurrentPlayingPlaylist == "默认列表",
            "JsonSourceGen Parity: PlaybackConfig matches reflection byte-for-byte and preserves TargetMonitorIndex");

        var deckPayload = new WallpaperUsageHistoryStore.PersistedPayload
        {
            Version = 1,
            Entries = new Dictionary<string, WallpaperUsageEntry>
            {
                ["workshop:1001"] = new() { LastAppliedUnixMs = 1700000000000, ApplyCount = 7 }
            }
        };
        string deckSg = JsonSerializer.Serialize(deckPayload, AppStoresDefaultJsonContext.Default.PersistedPayload);
        string deckRef = JsonSerializer.Serialize(deckPayload, refDefault);
        var deckBack = JsonSerializer.Deserialize(deckSg, AppStoresDefaultJsonContext.Default.PersistedPayload);
        check(deckSg == deckRef && deckBack?.Entries?["workshop:1001"].ApplyCount == 7,
            "JsonSourceGen Parity: WallpaperUsageHistoryStore.PersistedPayload matches reflection byte-for-byte");

        var cfgState = new WallpaperConfigStore.PersistedState
        {
            Version = 2,
            Preferences = new WallpaperConfigWindowPreferences { DisplayMode = WallpaperConfigDisplayMode.Sidebar, Opacity = 0.45 },
            PresetsByWallpaper = new Dictionary<string, List<WallpaperConfigStore.PersistedPreset>>
            {
                ["w:/1001/scene.pkg"] = [new WallpaperConfigStore.PersistedPreset { Name = "夜景", Properties = new JsonObject { ["bloom"] = true, ["rate"] = 1.5 }, UpdatedAt = ts }]
            },
            CachedValues = new Dictionary<string, Dictionary<string, JsonObject>>
            {
                ["w:/1001/scene.pkg"] = new() { ["Monitor0"] = new JsonObject { ["volume"] = 0.5 } }
            },
            FilterRecipes = [new WallpaperFilterRecipe { Id = "f1", Name = "鲜明", BaseLutId = "k23_b", LutStrength = 80, CreatedUtc = ts, UpdatedUtc = ts }]
        };
        string cfgSg = JsonSerializer.Serialize(cfgState, AppStoresDefaultJsonContext.ConfigStore.PersistedState);
        string cfgRef = JsonSerializer.Serialize(cfgState, refConfigStore);
        var cfgBack = JsonSerializer.Deserialize(cfgSg, AppStoresDefaultJsonContext.ConfigStore.PersistedState);
        check(cfgSg == cfgRef && cfgBack?.Preferences.DisplayMode == WallpaperConfigDisplayMode.Sidebar
            && cfgBack.PresetsByWallpaper["w:/1001/scene.pkg"][0].Properties["bloom"]?.GetValue<bool>() == true,
            "JsonSourceGen Parity: WallpaperConfigStore.PersistedState (with JsonObject) matches reflection byte-for-byte");

        var fxProfile = new WallpaperFxProfile { Enabled = true, Temperature = 15.0, VignetteStrength = 30.0 };
        var fxNodeSg = JsonSerializer.SerializeToNode(fxProfile, AppStoresJsonContext.FxStore.WallpaperFxProfile);
        var fxNodeRef = JsonSerializer.SerializeToNode(fxProfile, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var fxBack = JsonSerializer.Deserialize(fxNodeSg!.ToJsonString(), AppStoresJsonContext.FxStore.WallpaperFxProfile);
        check(JsonNode.DeepEquals(fxNodeSg, fxNodeRef) && fxBack?.Enabled == true && Math.Abs(fxBack.Temperature - 15.0) < 1e-6,
            "JsonSourceGen Parity: WallpaperFxProfile SerializeToNode & Deserialize match reflection");

        // 5. Workshop caches & online API request payloads
        var thumbPayload = new WorkshopThumbnailDiskCache.IndexPayload
        {
            Version = 1,
            Entries =
            [
                new WorkshopThumbnailDiskCache.EntryRecord
                {
                    Key = "1001_1700000000_256",
                    FileName = "1001_1700000000_256.img",
                    WorkshopId = 1001,
                    UpdatedUnix = 1700000000,
                    SizeTier = 256,
                    ByteLength = 42000,
                    CreatedUtcTicks = ts.UtcTicks,
                    LastAccessedUtcTicks = ts.UtcTicks
                }
            ]
        };
        string thumbSg = JsonSerializer.Serialize(thumbPayload, WorkshopThumbnailIndexJsonContext.Default.IndexPayload);
        string thumbRef = JsonSerializer.Serialize(thumbPayload, refCamelCompact);
        var thumbBack = JsonSerializer.Deserialize(thumbSg, WorkshopThumbnailIndexJsonContext.Default.IndexPayload);
        check(thumbSg == thumbRef && thumbBack?.Entries.Count == 1 && thumbBack.Entries[0].WorkshopId == 1001,
            "JsonSourceGen Parity: WorkshopThumbnailDiskCache.IndexPayload matches reflection byte-for-byte");

        var statsPayload = new WorkshopSubscriptions.StatsCachePayload(1, new Dictionary<string, WorkshopSubscribedStats>
        {
            ["1001"] = new(1700000000, 1690000000, 1700001000, 50000, 80000, 12000, 950, 50, 0.95f, true)
        });
        string statsSg = JsonSerializer.Serialize(statsPayload, BilibiliWorkshopJsonContext.WebIndented.StatsCachePayload);
        string statsRef = JsonSerializer.Serialize(statsPayload, refWebIndented);
        check(statsSg == statsRef && JsonSerializer.Deserialize(statsSg, BilibiliWorkshopJsonContext.WebIndented.StatsCachePayload)?.Entries["1001"].Subscribers == 50000,
            "JsonSourceGen Parity: WorkshopSubscriptions.StatsCachePayload matches reflection byte-for-byte");

        string bgmSubSg = JsonSerializer.Serialize(
            new WorkshopOnlineAliasClient.BangumiSubjectSearchRequest("鸣潮", "match", new WorkshopOnlineAliasClient.BangumiSubjectSearchFilter([2, 4])),
            WorkshopApiRequestJsonContext.Default.BangumiSubjectSearchRequest);
        string bgmSubRef = JsonSerializer.Serialize(new { keyword = "鸣潮", sort = "match", filter = new { type = new[] { 2, 4 } } });
        string bgmCharSg = JsonSerializer.Serialize(
            new WorkshopOnlineAliasClient.BangumiCharacterSearchRequest("守岸人"),
            WorkshopApiRequestJsonContext.Default.BangumiCharacterSearchRequest);
        string bgmCharRef = JsonSerializer.Serialize(new { keyword = "守岸人" });
        string aniSg = JsonSerializer.Serialize(
            new WorkshopOnlineAliasClient.AniListGraphQlRequest("query($search:String){}", new WorkshopOnlineAliasClient.AniListGraphQlVariables("Frieren")),
            WorkshopApiRequestJsonContext.Default.AniListGraphQlRequest);
        string aniRef = JsonSerializer.Serialize(new { query = "query($search:String){}", variables = new { search = "Frieren" } });
        check(bgmSubSg == bgmSubRef && bgmCharSg == bgmCharRef && aniSg == aniRef,
            "JsonSourceGen Parity: WorkshopOnlineAliasClient Bangumi & AniList request bodies match anonymous-type reflection byte-for-byte");

        // 6. BilibiliSessionData, BilibiliCandidatePreferences, BilibiliHarvestCheckpoint (all 15 enums!), HistoryPayload
        var session = new BilibiliSessionData("sess-token", "jct-token", "123456", ts);
        byte[] sessSg = JsonSerializer.SerializeToUtf8Bytes(session, BilibiliWorkshopJsonContext.WebCompact.BilibiliSessionData);
        byte[] sessRef = JsonSerializer.SerializeToUtf8Bytes(session, refWebPlain);
        check(sessSg.AsSpan().SequenceEqual(sessRef)
            && JsonSerializer.Deserialize(sessSg, BilibiliWorkshopJsonContext.WebCompact.BilibiliSessionData) == session,
            "JsonSourceGen Parity: BilibiliSessionData matches reflection UTF-8 byte-for-byte");

        var biliPrefs = new BilibiliCandidatePreferences(
            Version: 1,
            LinkTabs: true,
            DisplayLimit: 8,
            AutoCleanupOnSelect: false,
            HighConfidence: new BilibiliCandidatePolicy(
                CandidateSortMode.WilsonRating, CandidateTypePreference.Scene, 60, 1000, ["scene", "video"],
                new Dictionary<string, CandidateSizeRule> { ["video"] = new(1024, 50_000_000) },
                1440, PreferCraftedScenes: true, AutoSelectFirst: false),
            NeedsReview: BilibiliCandidatePolicy.DefaultNeedsReview,
            CustomPresets: [new BilibiliCandidateUserPreset("u1", "4K高质", BilibiliCandidatePolicy.DefaultHighConfidence, true, 5, false, ts)],
            ActivePresetId: "u1",
            LastScanOptions: new BilibiliRememberedScanOptions(true, [101, 202], 50, true));
        byte[] prefsSg = JsonSerializer.SerializeToUtf8Bytes(biliPrefs, BilibiliWorkshopJsonContext.CandidatePrefs.BilibiliCandidatePreferences);
        byte[] prefsRef = JsonSerializer.SerializeToUtf8Bytes(biliPrefs, refBiliPrefs);
        var prefsBack = JsonSerializer.Deserialize(prefsSg, BilibiliWorkshopJsonContext.CandidatePrefs.BilibiliCandidatePreferences);
        check(prefsSg.AsSpan().SequenceEqual(prefsRef)
            && Encoding.UTF8.GetString(prefsSg).Contains("\"WilsonRating\"", StringComparison.Ordinal)
            && prefsBack?.HighConfidence?.Sort == CandidateSortMode.WilsonRating
            && prefsBack.HighConfidence?.TypePreference == CandidateTypePreference.Scene,
            "JsonSourceGen Parity: BilibiliCandidatePreferences matches reflection byte-for-byte with typed string enum converters");

        var checkpoint = BuildRichSampleCheckpoint(itemCount: 3, ts);
        byte[] cpSg = JsonSerializer.SerializeToUtf8Bytes(checkpoint, BilibiliWorkshopJsonContext.HarvestCheckpoint.BilibiliHarvestCheckpoint);
        byte[] cpRef = JsonSerializer.SerializeToUtf8Bytes(checkpoint, refBiliCheckpoint);
        var cpBack = JsonSerializer.Deserialize(cpSg, BilibiliWorkshopJsonContext.HarvestCheckpoint.BilibiliHarvestCheckpoint);
        check(cpSg.AsSpan().SequenceEqual(cpRef)
            && cpBack is { Version: 3, Mode: BilibiliCheckpointMode.BuiltIn, ActiveTab: BilibiliTabKey.NeedsReview }
            && cpBack.AnalyzedItems.Length == 3
            && cpBack.AnalyzedItems[0].Candidates[0].Confidence == ScreenshotMatchConfidence.High
            && cpBack.AnalyzedItems[0].CandidateMatchOrigins?[100001] == CandidateMatchOrigin.TrustedDirectId
            && cpBack.AnalyzedItems[0].ManualSoftOverrides?[100001][0] == CandidateExclusionReasonKind.BelowMinResolution
            && cpBack.AnalyzedItems[0].CompilationEntries?[0].LookupState == AlternativeLookupState.Loaded,
            "JsonSourceGen Parity: BilibiliHarvestCheckpoint (all 15 enums & nested graphs) matches reflection UTF-8 byte-for-byte");

        var historyPayload = new BilibiliHarvestHistoryStore.HistoryPayload(1,
        [
            new BilibiliCleanupHistoryEntry(ts, "BV1xx411c7mD", 42, "https://www.bilibili.com/video/BV1xx411c7mD", "动态壁纸", "稍后再看", BilibiliSourceKind.WatchLater, null, [1001], "Cleaned")
        ]);
        string histSg = JsonSerializer.Serialize(historyPayload, BilibiliWorkshopJsonContext.WebIndented.HistoryPayload);
        string histRef = JsonSerializer.Serialize(historyPayload, refWebIndented);
        check(histSg == histRef && histSg.Contains("\"sourceKind\": 0", StringComparison.Ordinal),
            "JsonSourceGen Parity: BilibiliHarvestHistoryStore.HistoryPayload preserves legacy integer SourceKind byte-for-byte");
    }

    private static void CheckCaseInsensitivityMissingAndExtraFields(Action<bool, string> check)
    {
        // Case-insensitive + extra unknown fields + missing optional fields
        var ignore = JsonSerializer.Deserialize(
            """{"VERSION":1,"pairs":["workshop:1||workshop:2"],"extraField":true}""",
            DefaultCompactJsonContext.CaseInsensitive.IgnorePayload);
        check(ignore is { Version: 1, Pairs.Length: 1 },
            "JsonSourceGen Compat: SimilarIgnoreStore tolerates UPPERCASE keys and unknown fields");

        var cfg = JsonSerializer.Deserialize(
            """{"version":2,"preferences":{"displayMode":1,"opacity":0.55,"unknownNested":123},"futureSection":{}}""",
            AppStoresDefaultJsonContext.ConfigStore.PersistedState);
        check(cfg is { Version: 2, Preferences.DisplayMode: WallpaperConfigDisplayMode.Sidebar }
            && Math.Abs(cfg.Preferences.Opacity - 0.55) < 1e-6,
            "JsonSourceGen Compat: WallpaperConfigStore tolerates camelCase keys, missing collections, and extra fields");

        var prefs = JsonSerializer.Deserialize(
            """{"VERSION":1,"linkTabs":true,"displayLimit":8,"highConfidence":{"sort":"subscribers","typePreference":"video","allowedTypes":["video"],"sizeRules":{}},"unknownProp":"ok"}""",
            BilibiliWorkshopJsonContext.CandidatePrefs.BilibiliCandidatePreferences);
        check(prefs is { Version: 1, LinkTabs: true, HighConfidence.Sort: CandidateSortMode.Subscribers, HighConfidence.TypePreference: CandidateTypePreference.Video },
            "JsonSourceGen Compat: BilibiliCandidatePreferences tolerates case-insensitive keys, case-insensitive enum strings, missing & extra fields");

        var stats = JsonSerializer.Deserialize(
            """
            {
              // comment resilience
              "VERSION": 1,
              "entries": { "1001": { "subscribedUnix": 1700000000, "extra": 99 }, },
            }
            """,
            BilibiliWorkshopJsonContext.WebIndented.StatsCachePayload);
        check(stats is { Version: 1 } && stats.Entries["1001"].SubscribedUnix == 1700000000,
            "JsonSourceGen Compat: StatsCachePayload tolerates comments, trailing commas, case-insensitive keys, and missing/extra fields");

        var pb = JsonSerializer.Deserialize(
            """{"PlayInterval":600,"UnknownProp":"ignored"}""",
            AppStoresDefaultJsonContext.Default.PlaybackConfig);
        check(pb is { PlayInterval: 600, PlayOrder: "Sequential", TargetMonitorIndex: -1 },
            "JsonSourceGen Compat: PlaybackConfig preserves property defaults when fields are omitted and skips unknown fields");

        var project = JsonSerializer.Deserialize(
            """{"title":"Minimal","futureProp":[1,2,3]}""",
            DefaultCompactJsonContext.Default.ProjectJson);
        check(project is { title: "Minimal", preview: null, general: null } && project.tags.ValueKind == JsonValueKind.Undefined,
            "JsonSourceGen Compat: ProjectJson handles minimal files and unknown extra properties cleanly");
    }

    private static void CheckColdAndHotBenchmarks(Action<bool, string> check)
    {
        static (double Ms, long AllocBytes) Measure(int iterations, Action action)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < iterations; i++)
                action();
            sw.Stop();
            long after = GC.GetAllocatedBytesForCurrentThread();
            return (sw.Elapsed.TotalMilliseconds / iterations, (after - before) / iterations);
        }

        // 1. Cold first-type-resolution benchmark (fresh reflection options vs compile-time JsonTypeInfo)
        var ts = new DateTimeOffset(2026, 12, 29, 10, 30, 0, TimeSpan.Zero);
        var richCp = BuildRichSampleCheckpoint(itemCount: 100, ts);
        byte[] cpBytes = JsonSerializer.SerializeToUtf8Bytes(richCp, BilibiliWorkshopJsonContext.HarvestCheckpoint.BilibiliHarvestCheckpoint);
        byte[] projectBytes = Encoding.UTF8.GetBytes("""
            {"title":"鸣潮 · 守岸人 4K","preview":"preview.jpg","type":"scene","tags":["Anime","Approved","Relaxing","4K"],"author":"Creator","contentrating":"Everyone","approved":true,"general":{"subtheme":{"schemecolor":"0.1 0.2 0.3"}}}
            """);

        // Warm up source-gen JIT path once before cold comparison (reflection creates fresh JsonSerializerOptions to simulate cold metadata build).
        _ = JsonSerializer.Deserialize(projectBytes, DefaultCompactJsonContext.Default.ProjectJson);
        _ = JsonSerializer.Deserialize(cpBytes, BilibiliWorkshopJsonContext.HarvestCheckpoint.BilibiliHarvestCheckpoint);

        var coldProjectRef = Measure(1, () =>
        {
            var fresh = new JsonSerializerOptions
            {
                TypeInfoResolver = new DefaultJsonTypeInfoResolver()
            };
            _ = JsonSerializer.Deserialize<ProjectJson>(projectBytes, fresh);
        });
        var coldProjectSg = Measure(1, () =>
        {
            _ = JsonSerializer.Deserialize(projectBytes, DefaultCompactJsonContext.Default.ProjectJson);
        });

        var coldCpRef = Measure(1, () =>
        {
            var fresh = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                WriteIndented = false,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
                TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
                Converters = { new JsonStringEnumConverter() }
            };
            _ = JsonSerializer.Deserialize<BilibiliHarvestCheckpoint>(cpBytes, fresh);
        });
        var coldCpSg = Measure(1, () =>
        {
            _ = JsonSerializer.Deserialize(cpBytes, BilibiliWorkshopJsonContext.HarvestCheckpoint.BilibiliHarvestCheckpoint);
        });

        // 2. Hot-loop 1,000x ProjectJson deserialization (library cold scan workload)
        var sharedRefDefault = new JsonSerializerOptions();
        for (int i = 0; i < 20; i++)
        {
            _ = JsonSerializer.Deserialize<ProjectJson>(projectBytes, sharedRefDefault);
            _ = JsonSerializer.Deserialize(projectBytes, DefaultCompactJsonContext.Default.ProjectJson);
        }

        var hotProjectRef = Measure(5, () =>
        {
            for (int i = 0; i < 1000; i++)
                _ = JsonSerializer.Deserialize<ProjectJson>(projectBytes, sharedRefDefault);
        });
        var hotProjectSg = Measure(5, () =>
        {
            for (int i = 0; i < 1000; i++)
                _ = JsonSerializer.Deserialize(projectBytes, DefaultCompactJsonContext.Default.ProjectJson);
        });

        // 3. Hot-loop BilibiliHarvestCheckpoint (100 items) serialize & deserialize
        var sharedRefCp = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter() }
        };
        for (int i = 0; i < 4; i++)
        {
            _ = JsonSerializer.SerializeToUtf8Bytes(richCp, sharedRefCp);
            _ = JsonSerializer.SerializeToUtf8Bytes(richCp, BilibiliWorkshopJsonContext.HarvestCheckpoint.BilibiliHarvestCheckpoint);
            _ = JsonSerializer.Deserialize<BilibiliHarvestCheckpoint>(cpBytes, sharedRefCp);
            _ = JsonSerializer.Deserialize(cpBytes, BilibiliWorkshopJsonContext.HarvestCheckpoint.BilibiliHarvestCheckpoint);
        }

        var hotCpSerRef = Measure(6, () => _ = JsonSerializer.SerializeToUtf8Bytes(richCp, sharedRefCp));
        var hotCpSerSg = Measure(6, () => _ = JsonSerializer.SerializeToUtf8Bytes(richCp, BilibiliWorkshopJsonContext.HarvestCheckpoint.BilibiliHarvestCheckpoint));
        var hotCpDesRef = Measure(6, () => _ = JsonSerializer.Deserialize<BilibiliHarvestCheckpoint>(cpBytes, sharedRefCp));
        var hotCpDesSg = Measure(6, () => _ = JsonSerializer.Deserialize(cpBytes, BilibiliWorkshopJsonContext.HarvestCheckpoint.BilibiliHarvestCheckpoint));

        // 4. WallpaperDiskSize.MeasureWallpaperBytes zero-FileInfo allocation check
        string tempDir = Path.Combine(Path.GetTempPath(), $"wa_disksize_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string pjPath = Path.Combine(tempDir, "project.json");
            File.WriteAllText(pjPath, "{}");
            for (int i = 0; i < 40; i++)
                File.WriteAllBytes(Path.Combine(tempDir, $"asset_{i:D2}.bin"), new byte[128]);

            long expectedBytes = 2 + 40 * 128;
            // Warm up
            long warmed = WallpaperDiskSize.MeasureWallpaperBytes(pjPath);
            check(warmed == expectedBytes,
                $"DiskSize: MeasureWallpaperBytes returns exact byte sum ({warmed} == {expectedBytes})");

            var dirInfoBaseline = Measure(10, () =>
            {
                long sum = 0;
                var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (var f in new DirectoryInfo(tempDir).EnumerateFiles("*", opts))
                    sum += f.Length;
                if (sum != expectedBytes) throw new InvalidOperationException();
            });
            var fastEnum = Measure(10, () =>
            {
                long sum = WallpaperDiskSize.MeasureWallpaperBytes(pjPath);
                if (sum != expectedBytes) throw new InvalidOperationException();
            });

            Console.WriteLine($"  [JSON Bench] Cold ProjectJson     Des: ref={coldProjectRef.Ms:F2}ms/{coldProjectRef.AllocBytes:N0}B -> sg={coldProjectSg.Ms:F2}ms/{coldProjectSg.AllocBytes:N0}B");
            Console.WriteLine($"  [JSON Bench] Cold BiliCheckpoint  Des: ref={coldCpRef.Ms:F2}ms/{coldCpRef.AllocBytes:N0}B -> sg={coldCpSg.Ms:F2}ms/{coldCpSg.AllocBytes:N0}B");
            Console.WriteLine($"  [JSON Bench] Hot 1000x ProjectJsonDes: ref={hotProjectRef.Ms:F2}ms/{hotProjectRef.AllocBytes:N0}B -> sg={hotProjectSg.Ms:F2}ms/{hotProjectSg.AllocBytes:N0}B");
            Console.WriteLine($"  [JSON Bench] Hot BiliCP(100)      Ser: ref={hotCpSerRef.Ms:F2}ms/{hotCpSerRef.AllocBytes:N0}B -> sg={hotCpSerSg.Ms:F2}ms/{hotCpSerSg.AllocBytes:N0}B | Des: ref={hotCpDesRef.Ms:F2}ms/{hotCpDesRef.AllocBytes:N0}B -> sg={hotCpDesSg.Ms:F2}ms/{hotCpDesSg.AllocBytes:N0}B");
            Console.WriteLine($"  [DiskSize]   41-file folder measure:   DirectoryInfo={dirInfoBaseline.Ms:F2}ms/{dirInfoBaseline.AllocBytes:N0}B -> FileSystemEnumerable={fastEnum.Ms:F2}ms/{fastEnum.AllocBytes:N0}B");

            check(coldProjectSg.AllocBytes < coldProjectRef.AllocBytes / 2,
                $"JsonSourceGen Bench: Cold ProjectJson cuts allocations >50% ({coldProjectRef.AllocBytes:N0}B -> {coldProjectSg.AllocBytes:N0}B)");
            check(coldCpSg.AllocBytes < coldCpRef.AllocBytes,
                $"JsonSourceGen Bench: Cold BilibiliHarvestCheckpoint cuts allocations ({coldCpRef.AllocBytes:N0}B -> {coldCpSg.AllocBytes:N0}B)");
            check(fastEnum.AllocBytes < dirInfoBaseline.AllocBytes / 2,
                $"DiskSize Bench: FileSystemEnumerable cuts allocations >50% ({dirInfoBaseline.AllocBytes:N0}B -> {fastEnum.AllocBytes:N0}B)");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void CheckProductionZeroReflectionGuards(Action<bool, string> check)
    {
        string repoRoot = CheckTestHelpers.RequireRepoRoot();
        string appDir = Path.Combine(repoRoot, "WallArchivist");
        var reflectionEnumFiles = new List<string>();
        var unmigratedDeserializeCalls = new List<string>();

        foreach (string file in Directory.EnumerateFiles(appDir, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string rel = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            string content = File.ReadAllText(file);

            if (content.Contains("new JsonStringEnumConverter()", StringComparison.Ordinal))
                reflectionEnumFiles.Add(rel);

            // Allow only ClassificationStore.ReadJsonWithPreviousFallback<T> generic test-compat overload.
            if (rel != "WallArchivist/Classification/ClassificationStore.cs"
                && (content.Contains("JsonSerializer.Deserialize<", StringComparison.Ordinal)
                    || content.Contains(".Deserialize<", StringComparison.Ordinal)))
            {
                unmigratedDeserializeCalls.Add(rel);
            }
        }

        check(reflectionEnumFiles.Count == 0,
            $"JsonSourceGen Guard: Zero production files instantiate non-generic reflection JsonStringEnumConverter() (found: {string.Join(", ", reflectionEnumFiles)})");
        check(unmigratedDeserializeCalls.Count == 0,
            $"JsonSourceGen Guard: Zero production files call reflection generic Deserialize<T>() (found: {string.Join(", ", unmigratedDeserializeCalls)})");
    }

    private static BilibiliHarvestCheckpoint BuildRichSampleCheckpoint(int itemCount, DateTimeOffset ts)
    {
        var items = new BilibiliCheckpointItem[itemCount];
        for (int i = 0; i < itemCount; i++)
        {
            ulong wid = (ulong)(100001 + i);
            var remote = new WorkshopRemoteItem(
                Id: wid,
                Title: $"守岸人 4K 动态壁纸 #{i}",
                CleanDescription: "精修动态壁纸",
                OwnerSteamId: 76561198000000000UL + (ulong)i,
                CreatedUnix: 1700000000,
                UpdatedUnix: 1700001000,
                FileSizeBytes: 25_000_000,
                VotesUp: 800,
                VotesDown: 20,
                Score: 0.96f,
                Subscriptions: 45000,
                Favorites: 12000,
                Tags: ["Anime", "Scene", "4K"],
                PreviewUrl: "https://steamusercontent.example/thumb.jpg",
                Rating: WallpaperContentRating.Everyone,
                WallpaperType: "scene",
                Resolution: "3840x2160",
                SourceHint: "direct",
                IsSubscribedOnSteam: false,
                IsInstalledOnSteam: false)
            {
                CreatorName = "AuthorA",
                HasSubscriptionCount = true,
                HasFavoriteCount = true,
                HasVoteCounts = true,
                StarRating = 4.9
            };
            var cand = new RankedCandidateResult(
                Item: remote,
                CombinedScore: 0.92f,
                TitleScore: 0.88f,
                VisualScore: 0.94f,
                IsExactIdMatch: true,
                HasTitleConflict: false,
                PassedSimilarMatcher: true,
                Confidence: ScreenshotMatchConfidence.High,
                EvidenceSummary: "ID 精确命中 + 视觉高置信")
            {
                IsCreatorMatched = true,
                IsHighConfidenceEligible = true,
                IsAnimatedPreview = false
            };
            var video = new BilibiliVideoItem(
                Aid: 10000 + i,
                Bvid: $"BV1xx411c{i:D3}",
                Title: $"鸣潮 守岸人 4K 壁纸分享 #{i}",
                CoverUrl: "https://i0.hdslb.com/sample.jpg",
                Description: $"工坊 ID: {wid}",
                PinnedComment: "置顶自取",
                Tags: ["壁纸", "鸣潮"],
                CategoryName: "动画",
                OwnerName: "UP主",
                OwnerMid: 99999,
                DurationSeconds: 45,
                SourceKind: BilibiliSourceKind.WatchLater,
                SourceName: "稍后再看",
                FavoriteMediaId: null);
            items[i] = new BilibiliCheckpointItem(
                Key: $"wl:{video.Bvid}",
                Video: video,
                SourceClassification: BilibiliVideoClassification.GenuineSingleWallpaper,
                Bucket: BilibiliHarvestBucket.HighConfidence,
                MatchedTier: BilibiliMatchTier.Tier1DirectId,
                FakeShare: new BilibiliFakeShareAssessment(false, [], [], null),
                DirectIds: new DirectWorkshopIdExtraction([wid], [], true),
                CleanedTitle: new BilibiliCleanedTitle(video.Title, "鸣潮 守岸人", ["Shorekeeper"], ["4K"]),
                AliasQueriesUsed: ["Shorekeeper"],
                CoverOcrText: null,
                Candidates: [cand],
                SelectedWorkshopIds: [wid],
                AlreadyOwnedWorkshopIds: [],
                ShouldSubscribe: true,
                ShouldCleanup: true,
                StatusNote: "已匹配",
                ErrorMessage: null,
                SubscribedInSession: false,
                CleanedInSession: false,
                ActiveCandidateIndex: 0,
                ParsedCompilationItems: null,
                CompilationResolved: false,
                SelectionIntent: CandidateSelectionIntent.Auto,
                ManualWorkshopId: null,
                ActiveWorkshopId: wid,
                CleanupIntent: CleanupIntent.AfterSuccessfulSubscription,
                CleanupUserTouched: false,
                IsManualPickFilteredOut: false,
                CandidateMatchOrigins: new Dictionary<ulong, CandidateMatchOrigin> { [wid] = CandidateMatchOrigin.TrustedDirectId },
                ManualSoftOverrides: new Dictionary<ulong, CandidateExclusionReasonKind[]> { [wid] = [CandidateExclusionReasonKind.BelowMinResolution] },
                CompilationEntries: [new CompilationEntrySnapshot($"wl:{video.Bvid}#0:abcd1234", "合集条1", wid, false, AlternativeLookupState.Loaded, "守岸人", [cand])],
                CoverScorerVersion: 2,
                CoverCalibrationRevision: 1);
        }

        return new BilibiliHarvestCheckpoint(
            Version: BilibiliHarvestCheckpointStore.CurrentVersion,
            AccountMid: 123456,
            Mode: BilibiliCheckpointMode.BuiltIn,
            UpdatedUtc: ts,
            IsComplete: true,
            TotalQueuedVideos: itemCount,
            CompletedVideoCount: itemCount,
            SelectedSources: new BilibiliCheckpointSources(true, [101], ["默认收藏夹"]),
            FilterState: new BilibiliCheckpointFilterState("scene", 50_000_000, 100, true),
            ActiveTab: BilibiliTabKey.NeedsReview,
            PendingVideoQueue: [],
            AnalyzedItems: items,
            PreferencesSnapshot: BilibiliCandidatePreferences.Default,
            CandidatePoolLimitAtScan: 10,
            CandidateDiscoveryVersion: 2,
            VisualScorerVersion: 2,
            LegacyMigrationSource: null,
            LastSuccessfulScanUtc: ts,
            VisualCalibrationRevision: 1);
    }
}
