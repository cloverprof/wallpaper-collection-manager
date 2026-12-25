using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class BilibiliCandidateRankerChecks
{
    public static void Run(Action<bool, string> check)
    {
        RunAsync(check).GetAwaiter().GetResult();
    }

    public static async Task RunAsync(Action<bool, string> check)
    {
        RunFireflyThreeCandidateMathChecks(check);
        RunSceneVsVideoAndCraftedSceneChecks(check);
        RunVisualCoreNoChainingAndThresholdChecks(check);
        RunEdgeStatesAndUnknownMetadataChecks(check);
        RunMatchOriginAndOwnershipChecks(check);
        RunWilsonRatingChecks(check);
        RunPresetsAndPreferencesStoreChecks(check);
        RunManualPickManualNoneAndZeroEligibleChecks(check);
        RunFullBucketBatchAndUndoChecks(check);
        await RunAutoCleanupAndP0ExecutionSafetyChecksAsync(check);
        await RunPoolExpansionAllTypeRecallAndRoundRobinChecksAsync(check);
        RunCheckpointV1ToV2MigrationAndBloatChecks(check);
        RunPreviewUrlAndCompareViewModelHelperChecks(check);
        Console.WriteLine("Bilibili candidate ranker & policy checks passed.");
    }

    private static void RunFireflyThreeCandidateMathChecks(Action<bool, string> check)
    {
        // Astra Section 2.4 worked example:
        // Cand 1: 73% visual, 765 subs, 2K, 11.8 MB  -> Q ≈ 13.54 (Rank #2)
        // Cand 2: 75% visual, 191 subs, 4K, 62.1 MB  -> Q ≈ 13.13 (Rank #3)
        // Cand 3: 73% visual, 1023 subs, 4K, 62.1 MB -> Q ≈ 16.04 (Rank #1)
        const long mb62_1 = 65_116_569L; // ~62.1 MiB
        const long mb11_8 = 12_373_196L; // ~11.8 MiB

        var c1 = MakeRanked(MakeWs(101, "流萤 2K", "video", "2560 x 1440", mb11_8, subs: 765, hasVotes: false), visual: 0.73f, combined: 0.76f);
        var c2 = MakeRanked(MakeWs(102, "流萤 4K 低订阅", "video", "3840 x 2160", mb62_1, subs: 191, hasVotes: false), visual: 0.75f, combined: 0.77f);
        var c3 = MakeRanked(MakeWs(103, "流萤 4K 高订阅", "video", "3840 x 2160", mb62_1, subs: 1023, hasVotes: false), visual: 0.73f, combined: 0.75f);

        var item = MakeHarvestItem("BV1firefly01", BilibiliHarvestBucket.NeedsReview, [c1, c2, c3]);
        var policy = BilibiliCandidatePolicy.DefaultNeedsReview;

        var eval = BilibiliCandidateRanker.Evaluate(item, policy);
        check(eval.Eligible.Length == 3
            && eval.Excluded.Length == 0
            && eval.Eligible[0].Item.Id == 103
            && eval.Eligible[1].Item.Id == 101
            && eval.Eligible[2].Item.Id == 102
            && eval.RecommendedId == 103,
            $"Firefly 3-candidate Recommended ranks Cand3(#103) > Cand1(#101) > Cand2(#102) (order=[{string.Join(",", eval.Eligible.Select(c => c.Item.Id))}])");

        double q3 = eval.ScoreBreakdowns[103].TotalScore;
        double q1 = eval.ScoreBreakdowns[101].TotalScore;
        double q2 = eval.ScoreBreakdowns[102].TotalScore;
        check(Math.Abs(q3 - 16.0412) < 0.01
            && Math.Abs(q1 - 13.5369) < 0.01
            && Math.Abs(q2 - 13.1332) < 0.01
            && eval.ScoreBreakdowns[103].InVisualCore
            && eval.ScoreBreakdowns[101].InVisualCore
            && eval.ScoreBreakdowns[102].InVisualCore,
            $"Firefly Q math matches Astra spec to 0.01 (Q3={q3:F2}, Q1={q1:F2}, Q2={q2:F2})");

        check(eval.Reasons.Length >= 2 && !string.IsNullOrWhiteSpace(BilibiliCompareViewModel.FormatRankReasonsTooltip(eval)),
            $"Firefly winner emits concise rank reasons (reasons=[{string.Join(" | ", eval.Reasons.Select(r => r.Text))}])");

        // Explicit sort modes on the exact same 3 candidates (Astra Section 2.4 table)
        check(BilibiliCandidateRanker.Evaluate(item, policy with { Sort = CandidateSortMode.Subscribers }).RecommendedId == 103,
            "Firefly Subscribers sort selects Cand 3 (1,023 subs)");
        check(BilibiliCandidateRanker.Evaluate(item, policy with { Sort = CandidateSortMode.CoverSimilarity }).RecommendedId == 102,
            "Firefly CoverSimilarity sort selects Cand 2 (75% visual)");
        check(BilibiliCandidateRanker.Evaluate(item, policy with { Sort = CandidateSortMode.SizeAscending }).RecommendedId == 101,
            "Firefly SizeAscending sort selects Cand 1 (11.8 MB)");
        check(BilibiliCandidateRanker.Evaluate(item, policy with { Sort = CandidateSortMode.SizeDescending }).RecommendedId == 103,
            "Firefly SizeDescending sort breaks 62.1 MB tie by Q -> selects Cand 3 over Cand 2");
    }

    private static void RunSceneVsVideoAndCraftedSceneChecks(Action<bool, string> check)
    {
        // Astra Section 2.5 worked example
        var scene4k = MakeRanked(
            MakeWs(201, "Scene 4K", "scene", "3840 x 2160", 30L * 1024 * 1024, subs: 250, hasVotes: false, tags: ["Scene", "3840 x 2160", "Customizable"]),
            visual: 0.78f);
        var video4k = MakeRanked(
            MakeWs(202, "Video 4K", "video", "3840 x 2160", 350L * 1024 * 1024, subs: 413, hasVotes: false, tags: ["Video", "3840 x 2160"]),
            visual: 0.78f);

        var item = MakeHarvestItem("BV1sv01", BilibiliHarvestBucket.HighConfidence, [scene4k, video4k]);
        var basePolicy = BilibiliCandidatePolicy.DefaultHighConfidence;

        var evalBal = BilibiliCandidateRanker.Evaluate(item, basePolicy);
        double qScene = evalBal.ScoreBreakdowns[201].TotalScore;
        double qVideo = evalBal.ScoreBreakdowns[202].TotalScore;
        check(evalBal.RecommendedId == 201
            && Math.Abs(qScene - 16.5987) < 0.01
            && Math.Abs(qVideo - 14.4680) < 0.01,
            $"Scene vs Video balanced: Scene ({qScene:F2}) beats Video ({qVideo:F2})");

        check(BilibiliCandidateRanker.Evaluate(item, basePolicy with { TypePreference = CandidateTypePreference.Scene }).RecommendedId == 201,
            "Scene vs Video PreferScene selects Scene");
        check(BilibiliCandidateRanker.Evaluate(item, basePolicy with { TypePreference = CandidateTypePreference.Video }).RecommendedId == 202,
            "Scene vs Video PreferVideo selects Video");
        check(BilibiliCandidateRanker.Evaluate(item, basePolicy with { Sort = CandidateSortMode.Subscribers }).RecommendedId == 202,
            "Scene vs Video Subscribers selects Video (413 > 250)");
        check(BilibiliCandidateRanker.Evaluate(item, basePolicy with { Sort = CandidateSortMode.SizeAscending }).RecommendedId == 201,
            "Scene vs Video SizeAscending selects Scene (30 MB < 350 MB)");

        var videoCap200 = basePolicy with
        {
            SizeRules = new Dictionary<string, CandidateSizeRule>(StringComparer.OrdinalIgnoreCase)
            {
                ["video"] = new(null, 200L * 1024 * 1024)
            }
        };
        var evalCap = BilibiliCandidateRanker.Evaluate(item, videoCap200);
        check(evalCap.RecommendedId == 201
            && evalCap.Excluded.Length == 1
            && evalCap.Excluded[0].PrimaryReason == CandidateExclusionReasonKind.AboveMaxSize,
            "Scene vs Video max 200MB Video excludes 350MB Video with AboveMaxSize and picks Scene");

        // Dynamic resolution must NEVER be treated as 4K!
        var sceneDyn = MakeRanked(
            MakeWs(203, "Scene Dynamic", "scene", "Dynamic", 30L * 1024 * 1024, subs: 250, hasVotes: false, tags: ["Scene", "Dynamic", "Customizable"]),
            visual: 0.78f);
        var dynItem = MakeHarvestItem("BV1sv02", BilibiliHarvestBucket.HighConfidence, [sceneDyn, video4k]);
        var evalDyn = BilibiliCandidateRanker.Evaluate(dynItem, basePolicy);
        check(evalDyn.RecommendedId == 202
            && Math.Abs(evalDyn.ScoreBreakdowns[203].TotalScore - 12.5987) < 0.01
            && evalDyn.ScoreBreakdowns[203].ResolutionScore == 0.0,
            $"Dynamic resolution Scene gets R=0 (Q={evalDyn.ScoreBreakdowns[203].TotalScore:F2}) so verified 4K Video wins");

        // Micro-scene penalty D: disabled by default, enabled only under PreferCraftedScenes, exempts Customizable & AudioResponsive & unknown size
        var tinyPlain = MakeRanked(MakeWs(210, "Tiny Plain Scene", "scene", "3840 x 2160", 1L * 1024 * 1024, subs: 300, hasVotes: false, tags: ["Scene", "3840 x 2160"]), visual: 0.80f);
        var tinyAudio = MakeRanked(MakeWs(211, "Tiny Audio Scene", "scene", "3840 x 2160", 1L * 1024 * 1024, subs: 300, hasVotes: false, tags: ["Scene", "3840 x 2160", "Audio Responsive"]), visual: 0.80f);
        var tinyUnknown = MakeRanked(MakeWs(212, "Tiny Unknown Size", "scene", "3840 x 2160", 0L, subs: 300, hasVotes: false, tags: ["Scene", "3840 x 2160"]), visual: 0.80f);
        var microItem = MakeHarvestItem("BV1micro", BilibiliHarvestBucket.HighConfidence, [tinyPlain, tinyAudio, tinyUnknown]);

        var defaultMicroEval = BilibiliCandidateRanker.Evaluate(microItem, basePolicy);
        check(defaultMicroEval.ScoreBreakdowns[210].MicroScenePenalty == 0.0,
            "Default balanced policy never applies micro-scene penalty");

        var craftedPolicy = basePolicy.ApplyPreset(CandidatePolicyPreset.QualityScene, BilibiliHarvestBucket.HighConfidence);
        var craftedEval = BilibiliCandidateRanker.Evaluate(microItem, craftedPolicy);
        check(Math.Abs(craftedEval.ScoreBreakdowns[210].MicroScenePenalty - 1.2) < 0.01
            && craftedEval.ScoreBreakdowns[211].MicroScenePenalty == 0.0
            && craftedEval.ScoreBreakdowns[212].MicroScenePenalty == 0.0
            && craftedEval.Eligible[^1].Item.Id == 210,
            $"PreferCraftedScenes applies D=1.2 to 1MB plain scene while exempting AudioResponsive and unknown size");
    }

    private static void RunVisualCoreNoChainingAndThresholdChecks(Action<bool, string> check)
    {
        // Astra Section 2.3: 80%, 77%, 74% -> Vmax=80%, core=[76%, 80%] -> 74% MUST NOT chain into core!
        var v80 = MakeRanked(MakeWs(301, "Match 80", "scene", "1920 x 1080", 20_000_000, subs: 100, hasVotes: false), visual: 0.80f);
        var v77 = MakeRanked(MakeWs(302, "Match 77", "scene", "3840 x 2160", 20_000_000, subs: 500, hasVotes: false), visual: 0.77f);
        var v74 = MakeRanked(MakeWs(303, "Match 74 MegaSubs", "scene", "3840 x 2160", 20_000_000, subs: 500_000, hasVotes: false), visual: 0.74f);
        var item = MakeHarvestItem("BV1core01", BilibiliHarvestBucket.HighConfidence, [v80, v77, v74]);

        var eval = BilibiliCandidateRanker.Evaluate(item, BilibiliCandidatePolicy.DefaultHighConfidence);
        check(eval.ScoreBreakdowns[301].InVisualCore
            && eval.ScoreBreakdowns[302].InVisualCore
            && !eval.ScoreBreakdowns[303].InVisualCore
            && eval.Eligible[0].Item.Id == 302
            && eval.Eligible[1].Item.Id == 301
            && eval.Eligible[2].Item.Id == 303,
            $"Visual core anchored strictly to Vmax=80% (no chaining!): 77% beats 80% inside core, 74% (500k subs) stays outside core");

        // Same-character high-sub wrong wallpaper rejected by visual gate + 59.6% exact threshold check
        var wrongMega = MakeRanked(MakeWs(304, "Wrong Firefly 50k", "scene", "3840 x 2160", 30_000_000, subs: 50_000, hasVotes: false), visual: 0.45f);
        var nearMiss = MakeRanked(MakeWs(305, "Near Miss 59.6%", "scene", "3840 x 2160", 30_000_000, subs: 10_000, hasVotes: false), visual: 0.596f);
        var exactPass70 = MakeRanked(MakeWs(306, "Exact 70%", "scene", "3840 x 2160", 30_000_000, subs: 500, hasVotes: false), visual: 0.70f);
        var gateItem = MakeHarvestItem("BV1gate01", BilibiliHarvestBucket.HighConfidence, [wrongMega, nearMiss, exactPass70]);

        var eval60 = BilibiliCandidateRanker.Evaluate(gateItem, BilibiliCandidatePolicy.DefaultHighConfidence with { MinVisualPercent = 60 });
        var exNear = eval60.Excluded.Single(e => e.Candidate.Item.Id == 305);
        check(eval60.Eligible.Length == 1
            && eval60.RecommendedId == 306
            && eval60.Excluded.Any(e => e.Candidate.Item.Id == 304 && e.PrimaryReason == CandidateExclusionReasonKind.BelowMinVisual)
            && exNear.PrimaryReason == CandidateExclusionReasonKind.BelowMinVisual
            && exNear.SummaryText.Contains("59.6%", StringComparison.Ordinal),
            $"Wrong high-sub cover (45%) & 59.6% near-miss rejected by 60% gate with 1-decimal text ('{exNear.SummaryText}')");

        // Exact 0.70f MUST pass 70% gate (IEEE-754 float precision safety check!)
        var eval70 = BilibiliCandidateRanker.Evaluate(gateItem, BilibiliCandidatePolicy.DefaultNeedsReview with { MinVisualPercent = 70 });
        check(eval70.Eligible.Length == 1 && eval70.RecommendedId == 306,
            "Exact 0.70f visual score passes 70% MinVisualPercent gate without IEEE-754 precision drop");
    }

    private static void RunEdgeStatesAndUnknownMetadataChecks(Action<bool, string> check)
    {
        // 3 independent states: VisualScore == null, VisualScore == 0f, HasTitleConflict == true
        var nullVis = MakeRanked(MakeWs(401, "Null Visual", "scene", "3840 x 2160", 20_000_000, subs: 5000, hasVotes: false), visual: null);
        var zeroVis = MakeRanked(MakeWs(402, "Zero Visual", "scene", "3840 x 2160", 20_000_000, subs: 5000, hasVotes: false), visual: 0f);
        var titleConf = MakeRanked(MakeWs(403, "Title Conflict", "scene", "3840 x 2160", 20_000_000, subs: 9999, hasVotes: false), visual: 0.95f, hasTitleConflict: true);
        var edgeItem = MakeHarvestItem("BV1edge01", BilibiliHarvestBucket.NeedsReview, [nullVis, zeroVis, titleConf]);

        // With MinVisualPercent = 60 -> all 3 excluded with 3 DISTINCT PrimaryReasons!
        var eval60 = BilibiliCandidateRanker.Evaluate(edgeItem, BilibiliCandidatePolicy.DefaultHighConfidence);
        check(eval60.Eligible.Length == 0
            && eval60.RecommendedId is null
            && eval60.Excluded.Single(e => e.Candidate.Item.Id == 401).PrimaryReason == CandidateExclusionReasonKind.UnverifiedCover
            && eval60.Excluded.Single(e => e.Candidate.Item.Id == 402).PrimaryReason == CandidateExclusionReasonKind.BelowMinVisual
            && eval60.Excluded.Single(e => e.Candidate.Item.Id == 403).PrimaryReason == CandidateExclusionReasonKind.TitleConflict,
            "VisualScore=null (UnverifiedCover), VisualScore=0 (BelowMinVisual), and TitleConflict produce 3 independent states");

        // With MinVisualPercent = 0 -> ONLY VisualScore=0f becomes eligible; null and TitleConflict STILL never auto-select!
        var eval0 = BilibiliCandidateRanker.Evaluate(edgeItem, BilibiliCandidatePolicy.DefaultHighConfidence with { MinVisualPercent = 0 });
        check(eval0.Eligible.Length == 1
            && eval0.Eligible[0].Item.Id == 402
            && eval0.RecommendedId == 402
            && eval0.Excluded.Single(e => e.Candidate.Item.Id == 401).PrimaryReason == CandidateExclusionReasonKind.UnverifiedCover
            && eval0.Excluded.Single(e => e.Candidate.Item.Id == 403).PrimaryReason == CandidateExclusionReasonKind.TitleConflict,
            "At MinVisualPercent=0: real 0% passes, while VisualScore=null and TitleConflict STILL never auto-select");

        // Unknown subs / size / type / resolution: pass when gate inactive, fail closed ONLY when gate active!
        var unknownMeta = MakeRanked(
            new WorkshopRemoteItem(410, "Unknown Meta", "", 1, 0, 0, FileSizeBytes: 0, 0, 0, 0, Subscriptions: 0, Favorites: 0,
                Tags: [], PreviewUrl: "", WallpaperContentRating.Unknown, WallpaperType: null, Resolution: null, SourceHint: null, false, false)
            {
                HasSubscriptionCount = false,
                HasVoteCounts = false
            },
            visual: 0.85f);
        var unkItem = MakeHarvestItem("BV1unk01", BilibiliHarvestBucket.HighConfidence, [unknownMeta]);

        var passAllOpen = BilibiliCandidateRanker.Evaluate(unkItem, BilibiliCandidatePolicy.DefaultHighConfidence);
        check(passAllOpen.Eligible.Length == 1 && passAllOpen.RecommendedId == 410,
            "Unknown subs/size/type/resolution pass when corresponding gates are inactive");

        var failSubs = BilibiliCandidateRanker.Evaluate(unkItem, BilibiliCandidatePolicy.DefaultHighConfidence with { MinSubscribers = 100 });
        check(failSubs.Eligible.Length == 0 && failSubs.Excluded[0].PrimaryReason == CandidateExclusionReasonKind.UnknownSubscribers,
            "Unknown subscribers fails closed with UnknownSubscribers when MinSubscribers gate is active");

        var failType = BilibiliCandidateRanker.Evaluate(unkItem, BilibiliCandidatePolicy.DefaultHighConfidence with { AllowedTypes = ["scene"] });
        check(failType.Eligible.Length == 0 && failType.Excluded[0].PrimaryReason == CandidateExclusionReasonKind.UnknownType,
            "Unknown type fails closed with UnknownType when AllowedTypes gate is active");

        var failRes = BilibiliCandidateRanker.Evaluate(unkItem, BilibiliCandidatePolicy.DefaultHighConfidence with { MinResolutionHeight = 2160 });
        check(failRes.Eligible.Length == 0 && failRes.Excluded[0].PrimaryReason == CandidateExclusionReasonKind.UnknownResolution,
            "Unknown resolution fails closed with UnknownResolution when MinResolutionHeight gate is active");

        var knownSceneUnknownSize = MakeRanked(MakeWs(411, "Scene Unknown Size", "scene", "3840 x 2160", 0L, subs: 500, hasVotes: false), visual: 0.85f);
        var unkSizeItem = MakeHarvestItem("BV1unk02", BilibiliHarvestBucket.HighConfidence, [knownSceneUnknownSize]);
        var failSize = BilibiliCandidateRanker.Evaluate(unkSizeItem, BilibiliCandidatePolicy.DefaultHighConfidence with
        {
            SizeRules = new Dictionary<string, CandidateSizeRule>(StringComparer.OrdinalIgnoreCase) { ["scene"] = new(null, 50L * 1024 * 1024) }
        });
        check(failSize.Eligible.Length == 0 && failSize.Excluded[0].PrimaryReason == CandidateExclusionReasonKind.UnknownSize,
            "Unknown file size fails closed with UnknownSize when type size rule is active");
    }

    private static void RunMatchOriginAndOwnershipChecks(Action<bool, string> check)
    {
        var trustedDirect = MakeRanked(MakeWs(501, "Trusted Direct", "scene", "3840 x 2160", 25_000_000, subs: 80, hasVotes: false), visual: null, isExactId: true);
        var aiId = MakeRanked(MakeWs(502, "AI Provided", "scene", "3840 x 2160", 25_000_000, subs: 5000, hasVotes: false), visual: null, isExactId: true);
        var bareId = MakeRanked(MakeWs(503, "Bare Promoted", "scene", "3840 x 2160", 25_000_000, subs: 5000, hasVotes: false), visual: 0.50f, isExactId: true);
        var searchHit = MakeRanked(MakeWs(504, "Search Hit", "scene", "3840 x 2160", 25_000_000, subs: 9000, hasVotes: false), visual: 0.90f);

        var item = MakeHarvestItem("BV1orig01", BilibiliHarvestBucket.HighConfidence, [trustedDirect, aiId, bareId, searchHit]);
        item.CandidateMatchOrigins = new Dictionary<ulong, CandidateMatchOrigin>
        {
            [501] = CandidateMatchOrigin.TrustedDirectId,
            [502] = CandidateMatchOrigin.AiProvidedId,
            [503] = CandidateMatchOrigin.ContextualBareId,
            [504] = CandidateMatchOrigin.SearchMatch
        };

        var eval = BilibiliCandidateRanker.Evaluate(item, BilibiliCandidatePolicy.DefaultHighConfidence);
        check(eval.Eligible.Length == 2
            && eval.Eligible[0].Item.Id == 501
            && eval.Eligible[1].Item.Id == 504
            && eval.RecommendedId == 501
            && eval.Excluded.Single(e => e.Candidate.Item.Id == 502).PrimaryReason == CandidateExclusionReasonKind.UnverifiedCover
            && eval.Excluded.Single(e => e.Candidate.Item.Id == 503).PrimaryReason == CandidateExclusionReasonKind.BelowMinVisual,
            "TrustedDirectId bypasses visual gate & pins first; AiProvidedId and ContextualBareId do NOT inherit visual bypass");

        // TrustedDirectId MUST STILL honor user's type/size/subscriber gates!
        var videoOnly = BilibiliCandidatePolicy.DefaultHighConfidence with { AllowedTypes = ["video"] };
        var evalTypeGate = BilibiliCandidateRanker.Evaluate(item, videoOnly);
        check(evalTypeGate.Eligible.Length == 0
            && evalTypeGate.Excluded.Single(e => e.Candidate.Item.Id == 501).PrimaryReason == CandidateExclusionReasonKind.TypeNotAllowed,
            "TrustedDirectId still honors user AllowedTypes gate");

        var minSubs500 = BilibiliCandidatePolicy.DefaultHighConfidence with { MinSubscribers = 500 };
        var evalSubsGate = BilibiliCandidateRanker.Evaluate(item, minSubs500);
        check(evalSubsGate.RecommendedId == 504
            && evalSubsGate.Excluded.Single(e => e.Candidate.Item.Id == 501).PrimaryReason == CandidateExclusionReasonKind.BelowMinSubscribers,
            "TrustedDirectId still honors user MinSubscribers gate");

        // Owned and Subscribed candidates remain viewable in Excluded and do NOT compete for RecommendedId
        var ownedSet = new HashSet<ulong> { 501 };
        var subbedSet = new HashSet<ulong> { 504 };
        var evalOwned = BilibiliCandidateRanker.Evaluate(item, BilibiliCandidatePolicy.DefaultHighConfidence, ownedSet, subbedSet);
        check(evalOwned.Eligible.Length == 0
            && evalOwned.RecommendedId is null
            && evalOwned.Excluded.Single(e => e.Candidate.Item.Id == 501).PrimaryReason == CandidateExclusionReasonKind.AlreadyOwned
            && evalOwned.Excluded.Single(e => e.Candidate.Item.Id == 504).PrimaryReason == CandidateExclusionReasonKind.AlreadySubscribed,
            "Owned and Subscribed candidates stay viewable in Excluded and do not compete for new subscription");
    }

    private static void RunWilsonRatingChecks(Action<bool, string> check)
    {
        var tinyPerfect = MakeRanked(MakeWs(601, "2/2 Perfect", "scene", "3840 x 2160", 20_000_000, subs: 100, votesUp: 2, votesDown: 0, hasVotes: true), visual: 0.80f);
        var solidHigh = MakeRanked(MakeWs(602, "240/250 Solid", "scene", "3840 x 2160", 20_000_000, subs: 100, votesUp: 240, votesDown: 10, hasVotes: true), visual: 0.80f);
        var unratedMega = MakeRanked(MakeWs(603, "Unrated 50k", "scene", "3840 x 2160", 20_000_000, subs: 50_000, hasVotes: false), visual: 0.80f);

        var item = MakeHarvestItem("BV1wilson", BilibiliHarvestBucket.HighConfidence, [tinyPerfect, solidHigh, unratedMega]);
        var wilsonPolicy = BilibiliCandidatePolicy.DefaultHighConfidence with { Sort = CandidateSortMode.WilsonRating };

        var eval = BilibiliCandidateRanker.Evaluate(item, wilsonPolicy);
        check(eval.Eligible.Select(c => c.Item.Id).SequenceEqual([602UL, 601UL, 603UL])
            && eval.ScoreBreakdowns[602].WilsonLowerBound > eval.ScoreBreakdowns[601].WilsonLowerBound
            && eval.ScoreBreakdowns[603].WilsonLowerBound is null,
            $"WilsonRating ranks 240/250 > 2/2 > unrated (order=[{string.Join(",", eval.Eligible.Select(c => c.Item.Id))}])");

        // All unrated -> falls back cleanly to Recommended!
        var u1 = MakeRanked(MakeWs(611, "Unrated Low", "scene", "1920 x 1080", 20_000_000, subs: 50, hasVotes: false), visual: 0.80f);
        var u2 = MakeRanked(MakeWs(612, "Unrated High", "scene", "3840 x 2160", 20_000_000, subs: 5000, hasVotes: false), visual: 0.80f);
        var allUnratedItem = MakeHarvestItem("BV1wilson2", BilibiliHarvestBucket.HighConfidence, [u1, u2]);
        var fallbackEval = BilibiliCandidateRanker.Evaluate(allUnratedItem, wilsonPolicy);
        check(fallbackEval.RecommendedId == 612,
            "WilsonRating falls back to Recommended order when all eligible candidates are unrated");
    }

    private static void RunPresetsAndPreferencesStoreChecks(Action<bool, string> check)
    {
        var customReview = BilibiliCandidatePolicy.DefaultNeedsReview with { MinVisualPercent = 78 };

        // Balanced restores bucket default (55 for HighConfidence / NeedsReview in V2.1)
        var balancedReview = customReview.ApplyPreset(CandidatePolicyPreset.Balanced, BilibiliHarvestBucket.NeedsReview);
        var balancedHigh = customReview.ApplyPreset(CandidatePolicyPreset.Balanced, BilibiliHarvestBucket.HighConfidence);
        check(balancedReview.MinVisualPercent == BilibiliCandidatePolicy.DefaultNeedsReviewMinVisualPercent
            && balancedHigh.MinVisualPercent == BilibiliCandidatePolicy.DefaultHighConfidenceMinVisualPercent
            && balancedReview.DetectPreset(BilibiliHarvestBucket.NeedsReview) == CandidatePolicyPreset.Balanced,
            "Balanced preset restores bucket default MinVisualPercent (55)");

        // Last 3 presets PRESERVE user's current MinVisualPercent (78)!
        var qScene = customReview.ApplyPreset(CandidatePolicyPreset.QualityScene, BilibiliHarvestBucket.NeedsReview);
        var uhdVideo = customReview.ApplyPreset(CandidatePolicyPreset.Uhd4KVideo, BilibiliHarvestBucket.NeedsReview);
        var compact = customReview.ApplyPreset(CandidatePolicyPreset.CompactStorage, BilibiliHarvestBucket.NeedsReview);
        check(qScene.MinVisualPercent == 78 && qScene.TypePreference == CandidateTypePreference.Scene && qScene.PreferCraftedScenes && qScene.AllowedTypes.Length == 4
            && qScene.DetectPreset(BilibiliHarvestBucket.NeedsReview) == CandidatePolicyPreset.QualityScene,
            "QualityScene preset preserves MinVisualPercent=78, prefers Scene, enables PreferCraftedScenes, and keeps all types");

        check(uhdVideo.MinVisualPercent == 78 && uhdVideo.AllowedTypes.SequenceEqual(["video"]) && uhdVideo.MinResolutionHeight == 2160
            && uhdVideo.DetectPreset(BilibiliHarvestBucket.NeedsReview) == CandidatePolicyPreset.Uhd4KVideo,
            "Uhd4KVideo preset preserves MinVisualPercent=78, requires Video + verified 2160p (4K)");

        // Verify 1080p video is excluded under Uhd4KVideo preset!
        var vid1080 = MakeRanked(MakeWs(701, "Video 1080p", "video", "1920 x 1080", 40_000_000, subs: 5000, hasVotes: false), visual: 0.90f);
        var vid4k = MakeRanked(MakeWs(702, "Video 4K", "video", "3840 x 2160", 120_000_000, subs: 300, hasVotes: false), visual: 0.85f);
        var uhdEval = BilibiliCandidateRanker.Evaluate(MakeHarvestItem("BV1uhd", BilibiliHarvestBucket.NeedsReview, [vid1080, vid4k]), uhdVideo);
        check(uhdEval.RecommendedId == 702
            && uhdEval.Excluded.Single(e => e.Candidate.Item.Id == 701).PrimaryReason == CandidateExclusionReasonKind.BelowMinResolution,
            "Uhd4KVideo preset excludes 1080p video and selects verified 4K video");

        check(compact.MinVisualPercent == 78
            && compact.SizeRules["scene"].MaxBytes == 30L * 1024 * 1024
            && compact.SizeRules["video"].MaxBytes == 50L * 1024 * 1024
            && compact.SizeRules["web"].MaxBytes == 30L * 1024 * 1024
            && compact.SizeRules["application"].MaxBytes == 30L * 1024 * 1024
            && compact.DetectPreset(BilibiliHarvestBucket.NeedsReview) == CandidatePolicyPreset.CompactStorage,
            "CompactStorage preset preserves MinVisualPercent=78 and enforces 30/50/30/30 MB limits");

        // Preferences store atomic JSON round-trip + AutoCleanupOnSelect default true
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-bili-prefs-");
        try
        {
            var store = new BilibiliCandidatePreferencesStore(tempDir.FullName);
            var def = store.Load();
            check(def.AutoCleanupOnSelect
                && !def.LinkTabs
                && def.DisplayLimit == 5
                && def.EffectiveHighConfidence.MinVisualPercent == BilibiliCandidatePolicy.DefaultHighConfidenceMinVisualPercent
                && def.EffectiveNeedsReview.MinVisualPercent == BilibiliCandidatePolicy.DefaultNeedsReviewMinVisualPercent,
                "PreferencesStore defaults: AutoCleanupOnSelect=true, LinkTabs=false, DisplayLimit=5, MinVisual 55");

            var customized = def with
            {
                LinkTabs = true,
                DisplayLimit = 10,
                AutoCleanupOnSelect = false,
                HighConfidence = compact,
                NeedsReview = qScene
            };
            store.Save(customized);
            check(store.Exists && !File.Exists(store.PreferencesFilePath + ".tmp"),
                "PreferencesStore writes bilibili-candidate-preferences.json atomically");

            var reloaded = store.Load();
            check(reloaded.LinkTabs
                && reloaded.DisplayLimit == 10
                && !reloaded.AutoCleanupOnSelect
                && reloaded.EffectiveHighConfidence.EqualsValue(compact)
                && reloaded.GetPolicyForBucket(BilibiliHarvestBucket.NeedsReview).EqualsValue(compact),
                "PreferencesStore round-trips all fields and LinkTabs shares HighConfidence policy");

            // Legacy JSON omitting autoCleanupOnSelect must default AutoCleanupOnSelect to true!
            File.WriteAllText(store.PreferencesFilePath, """{"version":1,"linkTabs":false,"displayLimit":8}""", Encoding.UTF8);
            var legacyLoaded = store.Load();
            check(legacyLoaded.AutoCleanupOnSelect && legacyLoaded.DisplayLimit == 8,
                "PreferencesStore defaults omitted autoCleanupOnSelect to true");

            // Corrupt JSON falls back cleanly to Default
            File.WriteAllText(store.PreferencesFilePath, "{bad json", Encoding.UTF8);
            check(store.Load().AutoCleanupOnSelect && store.Load().DisplayLimit == 5,
                "PreferencesStore tolerates corrupt JSON cleanly");
        }
        finally
        {
            if (tempDir.Exists) tempDir.Delete(recursive: true);
        }
    }

    private static void RunManualPickManualNoneAndZeroEligibleChecks(Action<bool, string> check)
    {
        // Build item with 10 candidates
        var cands = new List<RankedCandidateResult>(10);
        for (int i = 1; i <= 10; i++)
        {
            ulong id = 8000UL + (ulong)i;
            long size = (long)i * 20L * 1024 * 1024;
            ulong subs = (ulong)(11 - i) * 1000UL;
            cands.Add(MakeRanked(MakeWs(id, $"Cand #{i}", i == 7 ? "video" : "scene", "3840 x 2160", size, subs: subs, hasVotes: false), visual: 0.78f));
        }

        var item = MakeHarvestItem("BV1man7", BilibiliHarvestBucket.NeedsReview, cands.ToArray());
        var zeroEligibleItem = MakeHarvestItem("BV1zero", BilibiliHarvestBucket.NeedsReview, [
            MakeRanked(MakeWs(8901, "Mid Visual", "scene", "3840 x 2160", 20_000_000, subs: 500, hasVotes: false), visual: 0.75f)
        ]);
        var manualNoneItem = MakeHarvestItem("BV1none", BilibiliHarvestBucket.NeedsReview, [
            MakeRanked(MakeWs(8902, "Good Visual", "scene", "3840 x 2160", 20_000_000, subs: 500, hasVotes: false), visual: 0.85f)
        ]);

        using var coord = CreateMockCoordinator([item, zeroEligibleItem, manualNoneItem]);
        item = coord.Items[0];
        zeroEligibleItem = coord.Items[1];
        manualNoneItem = coord.Items[2];

        // 1. Manual pick candidate #7 survives across sort mode changes!
        check(coord.TrySelectCandidate(item, 8007UL, autoCleanupOnSelect: true)
            && item.SelectionIntent == CandidateSelectionIntent.ManualPick
            && item.ManualWorkshopId == 8007UL
            && item.SelectedWorkshopIds.SequenceEqual([8007UL])
            && item.ShouldCleanup
            && item.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription,
            "Manual pick #7 sets ManualPick, ManualWorkshopId=8007, and AfterSuccessfulSubscription cleanup");

        foreach (var sortMode in new[] { CandidateSortMode.Recommended, CandidateSortMode.Subscribers, CandidateSortMode.SizeAscending, CandidateSortMode.CoverSimilarity })
        {
            coord.ApplyPolicyToBucket(BilibiliHarvestBucket.NeedsReview, BilibiliCandidatePolicy.DefaultNeedsReview with { Sort = sortMode });
            check(item.SelectedWorkshopIds.SequenceEqual([8007UL]) && item.SelectionIntent == CandidateSelectionIntent.ManualPick,
                $"Manual pick #7 survives sort change to {sortMode}");
        }

        // 2. Tightening filter so #7 (video) is excluded -> pauses subscription WITHOUT swapping to #1, clears AfterSuccessfulSubscription, restores when relaxed!
        var sceneOnly = BilibiliCandidatePolicy.DefaultNeedsReview with { AllowedTypes = ["scene"] };
        coord.ApplyPolicyToBucket(BilibiliHarvestBucket.NeedsReview, sceneOnly);
        check(!item.ShouldSubscribe
            && item.SelectedWorkshopIds.Count == 0
            && item.SelectionIntent == CandidateSelectionIntent.ManualPick
            && item.ManualWorkshopId == 8007UL
            && item.IsManualPickFilteredOut
            && !item.ShouldCleanup
            && item.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription,
            "Filtered-out manual pick #7 pauses subscription & execution while preserving ManualWorkshopId and original AfterSuccessfulSubscription intent");

        coord.ApplyPolicyToBucket(BilibiliHarvestBucket.NeedsReview, BilibiliCandidatePolicy.DefaultNeedsReview);
        check(item.ShouldSubscribe
            && item.SelectedWorkshopIds.SequenceEqual([8007UL])
            && !item.IsManualPickFilteredOut
            && item.ShouldCleanup
            && item.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription,
            "Relaxing filter restores paused manual pick #7 automatically");

        // 3. Manual cancel (ManualNone) persists across threshold and sort changes (NEVER silently re-checked!)
        //    V3 Astra Section 06.2: cancelling last selection keeps removal checked as ExplicitRemoval.
        coord.TrySelectCandidate(manualNoneItem, 8902UL, autoCleanupOnSelect: true);
        coord.TrySelectCandidate(manualNoneItem, null);
        check(manualNoneItem.SelectionIntent == CandidateSelectionIntent.ManualNone
            && !manualNoneItem.ShouldSubscribe
            && manualNoneItem.ShouldCleanup
            && manualNoneItem.CleanupIntent == CleanupIntent.ExplicitRemoval,
            "Manual cancel sets ManualNone and transitions AfterSuccessfulSubscription to ExplicitRemoval");

        coord.ApplyPolicyToBucket(BilibiliHarvestBucket.NeedsReview, BilibiliCandidatePolicy.DefaultNeedsReview with { MinVisualPercent = 50, Sort = CandidateSortMode.Subscribers });
        check(manualNoneItem.SelectionIntent == CandidateSelectionIntent.ManualNone
            && !manualNoneItem.ShouldSubscribe
            && manualNoneItem.SelectedWorkshopIds.Count == 0,
            "ManualNone stays unselected after changing threshold and sort");

        // 4. 0-eligible candidates -> NEVER re-buckets item (stays NeedsReview!), clears subscribe & cleanup
        coord.ApplyPolicyToBucket(BilibiliHarvestBucket.NeedsReview, BilibiliCandidatePolicy.DefaultNeedsReview with { MinVisualPercent = 80 });
        check(zeroEligibleItem.Bucket == BilibiliHarvestBucket.NeedsReview
            && !zeroEligibleItem.ShouldSubscribe
            && zeroEligibleItem.SelectedWorkshopIds.Count == 0
            && !zeroEligibleItem.ShouldCleanup,
            "0-eligible candidates never re-bucket NeedsReview item to Unmatched and clear auto-subscribe/cleanup");
    }

    private static void RunFullBucketBatchAndUndoChecks(Action<bool, string> check)
    {
        // 100 items in NeedsReview:
        // - Items 0..79 (80 items): eligible (visual 80%), mapping to 40 unique Workshop IDs (2 videos per ID -> deduplication!)
        // - Items 80..99 (20 items): ineligible (visual 55% < 70%)
        // - Item 0 has ManualPick on alt ID; Item 1 has ManualNone; Item 2 has ExplicitRemoval
        var items = new List<BilibiliHarvestItem>(100);
        for (int i = 0; i < 100; i++)
        {
            ulong primaryId = 90000UL + (ulong)(i % 40);
            ulong altId = 95000UL + (ulong)i;
            float vis = i < 80 ? 0.80f : 0.40f;
            var cPrimary = MakeRanked(MakeWs(primaryId, $"Batch Primary {i}", "scene", "3840 x 2160", 25_000_000, subs: 2000, hasVotes: false), visual: vis);
            var cAlt = MakeRanked(MakeWs(altId, $"Batch Alt {i}", "scene", "1920 x 1080", 25_000_000, subs: 100, hasVotes: false), visual: vis);
            items.Add(MakeHarvestItem($"BV1batch{i:D3}", BilibiliHarvestBucket.NeedsReview, [cAlt, cPrimary]));
        }

        using var coord = CreateMockCoordinator(items);
        coord.TrySelectCandidate(items[0], 95000UL, autoCleanupOnSelect: false);
        coord.TrySelectCandidate(items[1], null);
        coord.SetItemCleanup(items[2], true);

        var batchRes = coord.BatchSelectFirstInBucket(BilibiliHarvestBucket.NeedsReview, BilibiliCandidatePolicy.DefaultNeedsReview, autoCleanupOnSelect: true);
        check(batchRes.TotalItemsInBucket == 100
            && batchRes.EligibleItemCount == 80
            && batchRes.SelectedVideoCount == 80
            && batchRes.UniqueWorkshopIdCount == 40
            && batchRes.IneligibleItemCount == 20
            && items[0].SelectedWorkshopIds.SequenceEqual([90000UL])
            && items[1].SelectedWorkshopIds.SequenceEqual([90001UL])
            && items[79].SelectedWorkshopIds.SequenceEqual([90039UL])
            && !items[80].ShouldSubscribe
            && items[2].CleanupIntent == CleanupIntent.ExplicitRemoval,
            $"100-item BatchSelectFirstInBucket selects all 80 eligible (40 unique IDs), overrides manual locks, preserves ExplicitRemoval");

        // 1-click Undo restores exact pre-batch state across all 100 items!
        int restoredCount = coord.RestoreBucketSelectionSnapshot(batchRes.UndoSnapshot);
        check(restoredCount == 100
            && items[0].SelectionIntent == CandidateSelectionIntent.ManualPick
            && items[0].SelectedWorkshopIds.SequenceEqual([95000UL])
            && items[1].SelectionIntent == CandidateSelectionIntent.ManualNone
            && !items[1].ShouldSubscribe
            && !items[79].ShouldSubscribe,
            "1-click Undo restores exact prior state for all 100 items");

        // BatchClearSubscriptionsInBucket preserves removal intent (AfterSuccessfulSubscription -> ExplicitRemoval)
        coord.BatchSelectFirstInBucket(BilibiliHarvestBucket.NeedsReview, BilibiliCandidatePolicy.DefaultNeedsReview, autoCleanupOnSelect: true);
        var clearRes = coord.BatchClearSubscriptionsInBucket(BilibiliHarvestBucket.NeedsReview);
        check(clearRes.SelectedVideoCount == 0
            && items.All(i => !i.ShouldSubscribe && i.SelectionIntent == CandidateSelectionIntent.ManualNone)
            && items[0].ShouldCleanup
            && items[0].CleanupIntent == CleanupIntent.ExplicitRemoval
            && items[2].ShouldCleanup
            && items[2].CleanupIntent == CleanupIntent.ExplicitRemoval,
            "BatchClearSubscriptionsInBucket unselects all 100 while preserving removal intents as ExplicitRemoval");

        // BatchResetAutoInBucket clears locks and recomputes
        var resetRes = coord.BatchResetAutoInBucket(BilibiliHarvestBucket.NeedsReview, BilibiliCandidatePolicy.DefaultNeedsReview, autoCleanupOnSelect: true);
        check(resetRes.SelectedVideoCount == 80 && resetRes.UniqueWorkshopIdCount == 40
            && items.All(i => i.SelectionIntent == CandidateSelectionIntent.Auto),
            "BatchResetAutoInBucket clears all manual locks and recomputes 80 eligible / 40 unique");
    }

    private static async Task RunAutoCleanupAndP0ExecutionSafetyChecksAsync(Action<bool, string> check)
    {
        var c1 = MakeRanked(MakeWs(11001, "Valid 1", "scene", "3840 x 2160", 20_000_000, subs: 1000, hasVotes: false), visual: 0.85f);
        var c2 = MakeRanked(MakeWs(11002, "Valid 2", "scene", "3840 x 2160", 20_000_000, subs: 500, hasVotes: false), visual: 0.84f);

        // 1. Non-fighting AutoCleanupOnSelect: user turning cleanup OFF is never overridden by later candidate picks!
        var nonFightItem = MakeHarvestItem("BV1nofight", BilibiliHarvestBucket.NeedsReview, [c1, c2]);
        using var coordNf = CreateMockCoordinator([nonFightItem]);
        nonFightItem = coordNf.Items[0];
        coordNf.TrySelectCandidate(nonFightItem, 11001UL, autoCleanupOnSelect: true);
        check(nonFightItem.ShouldCleanup && nonFightItem.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription,
            "AutoCleanupOnSelect=true enables AfterSuccessfulSubscription cleanup on pick");

        coordNf.SetItemCleanup(nonFightItem, false);
        check(!nonFightItem.ShouldCleanup && nonFightItem.CleanupUserTouched && nonFightItem.CleanupIntent == CleanupIntent.ExplicitKeep,
            "User explicitly unchecking cleanup sets CleanupUserTouched=true and CleanupIntent=ExplicitKeep");

        coordNf.TrySelectCandidate(nonFightItem, 11002UL, autoCleanupOnSelect: true);
        check(!nonFightItem.ShouldCleanup && nonFightItem.CleanupIntent == CleanupIntent.ExplicitKeep,
            "Selecting another candidate NEVER fights user who explicitly unchecked cleanup");

        // 2. P0 line 2013: unselecting last subscription clears AfterSuccessfulSubscription cleanup;
        //    AND even if AfterSuccessfulSubscription somehow remains on an unconfirmed/failed subscription, execution MUST NOT delete Bilibili video!
        var subFailItem = MakeHarvestItem("BV1subfail", BilibiliHarvestBucket.HighConfidence, [c1]);
        subFailItem.SelectedWorkshopIds.Add(11001UL);
        subFailItem.ShouldSubscribe = true;
        subFailItem.ShouldCleanup = true;
        subFailItem.CleanupIntent = CleanupIntent.AfterSuccessfulSubscription;

        // Stale residual Workshop ID (not in item.Candidates!) -> P0 lines 1849 & 1930 MUST reject!
        var staleIdItem = MakeHarvestItem("BV1stale", BilibiliHarvestBucket.HighConfidence, [c1]);
        staleIdItem.SelectedWorkshopIds.Add(999999999UL); // NOT in Candidates!
        staleIdItem.ShouldSubscribe = true;
        staleIdItem.ShouldCleanup = true;
        staleIdItem.CleanupIntent = CleanupIntent.AfterSuccessfulSubscription;

        // Unselected item that still had stale CleanupIntent.AfterSuccessfulSubscription (defense-in-depth P0!)
        var orphanCleanupItem = MakeHarvestItem("BV1orphan", BilibiliHarvestBucket.HighConfidence, [c1]);
        orphanCleanupItem.ShouldSubscribe = false;
        orphanCleanupItem.ShouldCleanup = true;
        orphanCleanupItem.CleanupIntent = CleanupIntent.AfterSuccessfulSubscription;

        // ExplicitRemoval item (user deliberately checked independent removal) -> allowed to clean
        var explicitCleanItem = MakeHarvestItem("BV1explicit", BilibiliHarvestBucket.AlreadyOwned, [c1]);
        explicitCleanItem.ShouldSubscribe = false;
        explicitCleanItem.ShouldCleanup = true;
        explicitCleanItem.CleanupIntent = CleanupIntent.ExplicitRemoval;

        var removedAids = new List<long>();
        var subscribedRequests = new List<ulong>();
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-bili-p0-");
        try
        {
            var bili = new TrackingMockBilibiliClient(removedAids);
            var gw = new TrackingMockWorkshopGateway(
                subscribedRequests,
                failSubscribeIds: new HashSet<ulong> { 11001UL });
            using var coord = CreateMockCoordinator([subFailItem, staleIdItem, orphanCleanupItem, explicitCleanItem], bili, gw, tempDir.FullName);

            var summary = coord.BuildSummary(isDryRunOverride: false);
            check(summary.UniqueWorkshopIdsToSubscribe == 1 && summary.SelectedToSubscribeVideoCount == 1,
                $"P0-1849 BuildSummary rejects stale Workshop ID 999999999 not in Candidates (unique={summary.UniqueWorkshopIdsToSubscribe}, videos={summary.SelectedToSubscribeVideoCount})");

            var exec = await coord.ExecuteConfirmedActionsAsync(
                new BilibiliExecutionOptions(IsDryRun: false, AllowCleanupAlreadyOwned: true),
                progress: null,
                CancellationToken.None);

            check(!subscribedRequests.Contains(999999999UL)
                && subscribedRequests.SequenceEqual([11001UL])
                && !removedAids.Contains(subFailItem.Video.Aid)
                && !removedAids.Contains(staleIdItem.Video.Aid)
                && !removedAids.Contains(orphanCleanupItem.Video.Aid)
                && removedAids.SequenceEqual([explicitCleanItem.Video.Aid])
                && exec.CleanedWatchLaterCount == 1
                && exec.SkippedCleanupCount == 3,
                $"P0-1930/2013 rejects stale ID, skips AfterSuccessfulSubscription cleanup on failed/orphan subscribe, and only cleans ExplicitRemoval (removed=[{string.Join(",", removedAids)}], skipped={exec.SkippedCleanupCount})");
        }
        finally
        {
            if (tempDir.Exists) tempDir.Delete(recursive: true);
        }
    }

    private static async Task RunPoolExpansionAllTypeRecallAndRoundRobinChecksAsync(Action<bool, string> check)
    {
        // 1. Recall ALL wallpaper types during ordinary Steam search (requiredTypeTag == null!) + retain 10 candidates
        var mixedHits = new List<WorkshopRemoteItem>(12);
        for (int i = 1; i <= 12; i++)
        {
            string type = (i % 3) switch { 0 => "web", 1 => "scene", _ => "video" };
            mixedHits.Add(MakeWs(12000UL + (ulong)i, $"星空幻想 #{i}", type, "3840 x 2160", 20_000_000, subs: (ulong)(i * 100), hasVotes: false));
        }

        var observedTypeTags = new ConcurrentBag<string?>();
        int searchCalls = 0;
        var gw = new PoolTestWorkshopGateway(mixedHits, observedTypeTags, () => Interlocked.Increment(ref searchCalls));
        var bili = new TrackingMockBilibiliClient([]);
        var video = MakeVideo(5001, "BV1pool10", "【4K动态壁纸】星空幻想");

        using var coord = new BilibiliHarvestCoordinator(bili, gw);
        coord.SetCandidateFilter(new WorkshopCandidateFilter(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Scene" }, null));

        await coord.AnalyzeVideosAsync(
            [video],
            new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: false, EnableCoverOcrFallback: false),
            null, null, CancellationToken.None);

        var scanned = coord.Items.Single();
        int callsAfterScan = Volatile.Read(ref searchCalls);
        check(scanned.Candidates.Count == 10
            && observedTypeTags.All(t => t is null)
            && scanned.Candidates.Any(c => string.Equals(c.Item.WallpaperType, "scene", StringComparison.OrdinalIgnoreCase))
            && scanned.Candidates.Any(c => string.Equals(c.Item.WallpaperType, "video", StringComparison.OrdinalIgnoreCase))
            && scanned.Candidates.Any(c => string.Equals(c.Item.WallpaperType, "web", StringComparison.OrdinalIgnoreCase)),
            $"Ordinary Steam search passes requiredTypeTag=null, recalls Scene/Video/Web together, and retains 10 candidates (count={scanned.Candidates.Count})");

        // Switching Scene/Video/Web locally triggers ZERO network calls!
        _ = coord.EvaluateItem(scanned, BilibiliCandidatePolicy.DefaultNeedsReview with { MinVisualPercent = 0, AllowedTypes = ["video"] });
        _ = coord.EvaluateItem(scanned, BilibiliCandidatePolicy.DefaultNeedsReview with { MinVisualPercent = 0, AllowedTypes = ["web"] });
        _ = coord.EvaluateItem(scanned, BilibiliCandidatePolicy.DefaultNeedsReview with { MinVisualPercent = 0, AllowedTypes = ["scene"] });
        check(Volatile.Read(ref searchCalls) == callsAfterScan,
            "Switching Scene/Video/Web policy locally triggers 0 additional Steam network calls");

        // 2. Multi-ID compilation with 14 explicit IDs MUST NOT be truncated to 10!
        var directMap = new Dictionary<ulong, WorkshopRemoteItem>();
        var idTokens = new List<string>(14);
        for (int i = 1; i <= 14; i++)
        {
            ulong id = 3980000000UL + (ulong)i;
            directMap[id] = MakeWs(id, $"合集第{i}张", "scene", "3840 x 2160", 15_000_000, subs: 500, hasVotes: false);
            idTokens.Add($"https://steamcommunity.com/sharedfiles/filedetails/?id={id}");
        }
        var compVideo = MakeVideo(5002, "BV1comp14", "【4K动态壁纸】14张精品壁纸合集", desc: string.Join("\n", idTokens));
        var gwComp = new PoolTestWorkshopGateway([], new ConcurrentBag<string?>(), () => { }, directMap);
        using var coordComp = new BilibiliHarvestCoordinator(bili, gwComp);
        await coordComp.AnalyzeVideosAsync(
            [compVideo],
            new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: false, EnableCoverOcrFallback: false),
            null, null, CancellationToken.None);

        var compItem = coordComp.Items.Single();
        check(compItem.Candidates.Count == 14
            && compItem.DirectIds.ExplicitIds.Length == 14
            && compItem.Candidates.All(c => compItem.GetCandidateMatchOrigin(c) == CandidateMatchOrigin.TrustedDirectId),
            $"Multi-ID compilation with 14 explicit IDs preserves all 14 candidates without truncating to 10 (got {compItem.Candidates.Count})");

        // Verify ApplyPolicyToBucket & BatchSelectFirstInBucket preserve all 14 multi-ID direct selections without collapsing to 1!
        coordComp.ApplyPolicyToBucket(BilibiliHarvestBucket.HighConfidence, BilibiliCandidatePolicy.DefaultHighConfidence with { Sort = CandidateSortMode.Subscribers });
        check(compItem.SelectedWorkshopIds.Count == 14 && compItem.ShouldSubscribe,
            $"ApplyPolicyToBucket preserves all 14 multi-ID direct compilation selections (got {compItem.SelectedWorkshopIds.Count})");

        coordComp.BatchSelectFirstInBucket(BilibiliHarvestBucket.HighConfidence, BilibiliCandidatePolicy.DefaultHighConfidence);
        check(compItem.SelectedWorkshopIds.Count == 14 && compItem.ShouldSubscribe,
            $"BatchSelectFirstInBucket preserves all 14 multi-ID direct compilation selections (got {compItem.SelectedWorkshopIds.Count})");

        // Verify ManualPick multi-ID toggle survives ApplyPolicyToBucket
        coordComp.TryToggleCandidate(compItem, 3980000014UL); // unselect 14th -> 13 remain
        coordComp.ApplyPolicyToBucket(BilibiliHarvestBucket.HighConfidence, BilibiliCandidatePolicy.DefaultHighConfidence with { Sort = CandidateSortMode.SizeAscending });
        check(compItem.SelectionIntent == CandidateSelectionIntent.ManualPick && compItem.SelectedWorkshopIds.Count == 13,
            $"ManualPick multi-ID compilation retains 13 toggled selections across policy sort change (got {compItem.SelectedWorkshopIds.Count})");

        // Verify AutoCleanupOnSelect == false is honored during scan default selections
        using var coordNoAutoClean = new BilibiliHarvestCoordinator(bili, gwComp);
        coordNoAutoClean.SetCandidatePreferences(BilibiliCandidatePreferences.Default with { AutoCleanupOnSelect = false });
        await coordNoAutoClean.AnalyzeVideosAsync(
            [compVideo],
            new BilibiliHarvestOptions(IsDryRun: true, FetchDetailsAndPinnedComments: false, EnableCoverOcrFallback: false),
            null, null, CancellationToken.None);
        var noAutoItem = coordNoAutoClean.Items.Single();
        check(noAutoItem.ShouldSubscribe && !noAutoItem.ShouldCleanup && noAutoItem.CleanupIntent == CleanupIntent.None,
            "AutoCleanupOnSelect=false prevents auto-checking cleanup during scan default selections");

        // Verify Checkpoint V2 round-trip ALSO preserves all 14 compilation candidates!
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-bili-comp14-");
        try
        {
            var store = new BilibiliHarvestCheckpointStore(tempDir.FullName);
            var cp = new BilibiliHarvestCheckpoint(
                BilibiliHarvestCheckpointStore.CurrentVersion,
                12345L,
                BilibiliCheckpointMode.BuiltIn,
                DateTimeOffset.UtcNow,
                true, 1, 1,
                new BilibiliCheckpointSources(true, [], []),
                new BilibiliCheckpointFilterState(null, null, 0, false),
                BilibiliTabKey.HighConfidence,
                [],
                [BilibiliHarvestCheckpointStore.ToSnapshot(compItem)]);
            var saveRes = store.TrySave(cp);
            var loaded = store.LoadForAccount(12345L);
            check(saveRes.Succeeded && loaded is not null && loaded.AnalyzedItems[0].Candidates.Length == 14,
                "Checkpoint V2 preserves all 14 multi-ID compilation candidates without truncation");
        }
        finally
        {
            if (tempDir.Exists) tempDir.Delete(recursive: true);
        }

        // 3. Round-robin vote hydration across 20 videos x 10 candidates with 50-ID budget
        var rrItems = new List<BilibiliHarvestItem>(20);
        for (int v = 0; v < 20; v++)
        {
            var cList = new RankedCandidateResult[10];
            for (int r = 0; r < 10; r++)
            {
                ulong id = (ulong)(v * 100 + r + 1);
                cList[r] = MakeRanked(MakeWs(id, $"V{v}R{r}", "scene", "3840 x 2160", 10_000_000, subs: 100, hasVotes: false), visual: 0.80f);
            }
            rrItems.Add(MakeHarvestItem($"BV1rr{v:D2}", BilibiliHarvestBucket.HighConfidence, cList));
        }

        ulong[] rrIds = BilibiliHarvestCoordinator.CollectRoundRobinVoteHydrationIds(rrItems, budget: 50);
        check(rrIds.Length == 50
            && rrIds[0] == 1UL         // Video 0, Rank 0
            && rrIds[19] == 1901UL     // Video 19, Rank 0
            && rrIds[20] == 2UL        // Video 0, Rank 1
            && rrIds[39] == 1902UL     // Video 19, Rank 1
            && rrIds[40] == 3UL        // Video 0, Rank 2
            && rrIds[49] == 903UL,     // Video 9, Rank 2
            $"Round-robin vote hydration allocates rank 0 across all 20 videos, then rank 1 across all 20, then rank 2 (first=[{rrIds[0]},{rrIds[19]},{rrIds[20]},{rrIds[39]},{rrIds[40]},{rrIds[49]}])");
    }

    private static void RunCheckpointV1ToV2MigrationAndBloatChecks(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-bili-v1v2-");
        try
        {
            var store = new BilibiliHarvestCheckpointStore(tempDir.FullName);

            var ws0 = MakeWs(20001, "V1 Cand 0", "scene", "3840 x 2160", 20_000_000, subs: 500, hasVotes: true,
                tags: ["Scene", "3840 x 2160", "Everyone", "Customizable", "Anime", "Girl", "Blue Hair", "2D"]) with
            {
                CleanDescription = new string('D', 2000)
            };
            var ws1 = MakeWs(20002, "V1 Cand 1", "video", "2560 x 1440", 40_000_000, subs: 800, hasVotes: false);
            var ws2 = MakeWs(20003, "V1 Cand 2", "web", "1920 x 1080", 10_000_000, subs: 200, hasVotes: false);

            var v1Selected = new BilibiliCheckpointItem(
                Key: "BV1v1sel",
                Video: MakeVideo(6001, "BV1v1sel", "V1 Selected Video"),
                SourceClassification: BilibiliVideoClassification.GenuineSingleWallpaper,
                Bucket: BilibiliHarvestBucket.HighConfidence,
                MatchedTier: BilibiliMatchTier.Tier2CleanedTitle,
                FakeShare: new(false, [], [], null),
                DirectIds: new([], [], false),
                CleanedTitle: new("V1 Selected Video", "V1 Selected Video", [], []),
                AliasQueriesUsed: [],
                CoverOcrText: null,
                Candidates: [MakeRanked(ws0, 0.85f), MakeRanked(ws1, 0.80f), MakeRanked(ws2, 0.78f)],
                SelectedWorkshopIds: [ws1.Id],
                AlreadyOwnedWorkshopIds: [],
                ShouldSubscribe: true,
                ShouldCleanup: true,
                StatusNote: "",
                ErrorMessage: null,
                SubscribedInSession: false,
                CleanedInSession: false,
                ActiveCandidateIndex: 2);

            var v1Unselected = v1Selected with
            {
                Key = "BV1v1unsel",
                Video = MakeVideo(6002, "BV1v1unsel", "V1 Unselected Video"),
                Bucket = BilibiliHarvestBucket.NeedsReview,
                SelectedWorkshopIds = [],
                ShouldSubscribe = false,
                ShouldCleanup = false,
                ActiveCandidateIndex = 1
            };

            // Write raw V1 JSON directly to disk (simulating pre-R6 checkpoint!)
            var v1Payload = new
            {
                version = 1,
                accountMid = 77777L,
                mode = "BuiltIn",
                updatedUtc = DateTimeOffset.UtcNow,
                isComplete = true,
                totalQueuedVideos = 2,
                completedVideoCount = 2,
                selectedSources = new { includeWatchLater = true, favoriteFolderIds = Array.Empty<long>(), favoriteFolderTitles = Array.Empty<string>() },
                filterState = new { typeTag = (string?)null, maxSizeBytes = (long?)null, maxVideosToScan = 0, enableCoverOcr = true },
                activeTab = "HighConfidence",
                pendingVideoQueue = Array.Empty<object>(),
                analyzedItems = new[] { v1Selected, v1Unselected }
            };
            var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
            };
            File.WriteAllText(store.CheckpointFilePath, JsonSerializer.Serialize(v1Payload, jsonOpts), Encoding.UTF8);

            var migrated = store.LoadForAccount(77777L);
            check(migrated is not null
                && migrated.Version == BilibiliHarvestCheckpointStore.CurrentVersion
                && migrated.AnalyzedItems.Length == 2,
                "CheckpointStore seamlessly loads & migrates V1 JSON to V2");

            var mSel = BilibiliHarvestCheckpointStore.FromSnapshot(migrated!.AnalyzedItems[0]);
            var mUnsel = BilibiliHarvestCheckpointStore.FromSnapshot(migrated.AnalyzedItems[1]);

            check(mSel.ActiveWorkshopId == ws2.Id
                && mSel.SelectionIntent == CandidateSelectionIntent.ManualPick
                && mSel.ManualWorkshopId == ws1.Id
                && mSel.ShouldSubscribe
                && mSel.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription
                && mUnsel.ActiveWorkshopId == ws1.Id
                && mUnsel.SelectionIntent == CandidateSelectionIntent.ManualNone
                && mUnsel.ManualWorkshopId is null
                && !mUnsel.ShouldSubscribe
                && mUnsel.CleanupIntent == CleanupIntent.None,
                "V1->V2 migration converts ActiveCandidateIndex->ActiveWorkshopId, restores selected as ManualPick and unselected as ManualNone");

            // Restoring migrated V1 checkpoint and applying policy MUST NOT silently re-subscribe the unselected V1 item!
            using var coord = CreateMockCoordinator([]);
            coord.RestoreFromCheckpoint(migrated);
            coord.ApplyPolicyToBucket(BilibiliHarvestBucket.NeedsReview, BilibiliCandidatePolicy.DefaultNeedsReview);
            var restoredUnsel = coord.Items.Single(x => x.Key == "BV1v1unsel");
            check(!restoredUnsel.ShouldSubscribe && restoredUnsel.SelectionIntent == CandidateSelectionIntent.ManualNone,
                "V1->V2 restore never silently re-subscribes previously unselected items");

            // Bloat trimming check on V2 save: strips CleanDescription & generic genre tags while keeping essential tags!
            var prefsSnap = BilibiliCandidatePreferences.Default with { DisplayLimit = 8, AutoCleanupOnSelect = false };
            var v2ToSave = migrated with { PreferencesSnapshot = prefsSnap };
            var saveOk = store.TrySave(v2ToSave);
            var v2Loaded = store.LoadForAccount(77777L);
            var compactedWs0 = v2Loaded!.AnalyzedItems[0].Candidates[0].Item;
            check(saveOk.Succeeded
                && string.IsNullOrEmpty(compactedWs0.CleanDescription)
                && compactedWs0.IsCustomizable
                && compactedWs0.Tags.Contains("Scene", StringComparer.OrdinalIgnoreCase)
                && compactedWs0.Tags.Contains("3840 x 2160", StringComparer.OrdinalIgnoreCase)
                && !compactedWs0.Tags.Contains("Blue Hair", StringComparer.OrdinalIgnoreCase)
                && v2Loaded.PreferencesSnapshot is { DisplayLimit: 8, AutoCleanupOnSelect: false },
                "Checkpoint V2 trims CleanDescription & genre tag bloat while preserving functional traits and PreferencesSnapshot");

            // Oversize payload (> 12 MiB) reports cleanly via TrySave + LastSaveWarning and preserves previous valid file on disk!
            string prevContent = File.ReadAllText(store.CheckpointFilePath, Encoding.UTF8);
            var hugeNote = new string('X', 200_000);
            var hugeItems = Enumerable.Range(0, 80)
                .Select(i => v1Selected with { Key = $"BV1huge{i:D3}", StatusNote = hugeNote })
                .ToArray();
            var hugeCp = v2ToSave with { AnalyzedItems = hugeItems };
            var overRes = store.TrySave(hugeCp);
            check(!overRes.Succeeded
                && overRes.PayloadBytes > BilibiliHarvestCheckpointStore.MaxFileBytes
                && !string.IsNullOrWhiteSpace(overRes.FailureReason)
                && !string.IsNullOrWhiteSpace(store.LastSaveWarning)
                && File.ReadAllText(store.CheckpointFilePath, Encoding.UTF8) == prevContent,
                $"Oversized checkpoint (>12 MiB) reports explicit failure warning and preserves previous valid file on disk");
        }
        finally
        {
            if (tempDir.Exists) tempDir.Delete(recursive: true);
        }
    }

    private static void RunPreviewUrlAndCompareViewModelHelperChecks(Action<bool, string> check)
    {
        string rawUgc = "https://images.steamusercontent.com/ugc/123456/ABCDEF/";
        string cardUrl = WorkshopSubscriptions.BuildCardPreviewUrl(rawUgc);
        check(cardUrl == $"{rawUgc}?imw=512&imh=512&ima=fit"
            && !cardUrl.Contains("Letterbox", StringComparison.OrdinalIgnoreCase)
            && WorkshopSubscriptions.BuildCardPreviewUrl(cardUrl) == cardUrl
            && WorkshopSubscriptions.BuildCardPreviewUrl("https://example.com/a.jpg") == "https://example.com/a.jpg",
            $"BuildCardPreviewUrl produces crisp 512px fit URL without impolicy=Letterbox (got '{cardUrl}')");

        using var coordinator = CreateMockCoordinator([]);
        coordinator.CachePreviewBytes(123, [1]);
        check(!coordinator.TryGetCardPreview(123, out _), "A scoring thumbnail cannot satisfy a 512px card request");
        coordinator.CacheCardPreview(123, [2]);
        check(coordinator.TryGetCachedPreviewBytes(123, out var preview) && preview is [2],
            "Card and inspector prefer the clean display thumbnail");

        var row = MakeHarvestItem("BVpolicy", BilibiliHarvestBucket.NeedsReview, [
            MakeRanked(MakeWs(123, "A", "scene", "3840 x 2160", 5000000, 500), .90f),
            MakeRanked(MakeWs(124, "B", "video", "3840 x 2160", 5000000, 100), .75f)]);
        check(coordinator.ApplyActivePolicy(row) && row.SelectedWorkshopIds is [123]
            && row.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription,
            "Incremental review results select the top candidate and link removal");
        row.SubscribedInSession = true;
        row.AlreadyOwnedWorkshopIds = [123];
        check(coordinator.ApplyActivePolicy(row) && row.SelectedWorkshopIds is [123] && row.SubscribedInSession,
            "Re-ranking cannot replace a successful subscription during cleanup retry");

        // Responsive slots breakpoint (Astra Section 4.1: >= 3*248+16 = 760 -> 3, else 2)
        check(BilibiliCompareViewModel.ResolveResponsiveCandidateSlots(760) == 3
            && BilibiliCompareViewModel.ResolveResponsiveCandidateSlots(759) == 2
            && BilibiliCompareViewModel.FormatCandidatePageRange(0, 3, 10) == "1–3 / 10"
            && BilibiliCompareViewModel.FormatCandidatePageRange(9, 3, 10) == "10 / 10"
            && BilibiliCompareViewModel.FormatVisualScoreNearThreshold(0.596f, 60) == "59.6%"
            && BilibiliCompareViewModel.FormatVisualScoreNearThreshold(0.75f, 60) == "75%"
            && !string.IsNullOrEmpty(BilibiliCompareViewModel.FormatVisualScoreNearThreshold(null, 60)),
            "BilibiliCompareViewModel slot breakpoints, page range, and near-threshold formatting match Astra spec");
    }

    // --- Helpers & Mocks (0 live HTTP!) ---

    private static BilibiliVideoItem MakeVideo(long aid, string bvid, string title, string desc = "") =>
        new(aid, bvid, title, "", desc, null, [], "单机游戏", "测试UP", 10001, 30, BilibiliSourceKind.WatchLater, "稍后再看", null);

    private static WorkshopRemoteItem MakeWs(
        ulong id,
        string title,
        string? type,
        string? resolution,
        long sizeBytes,
        ulong subs,
        uint votesUp = 0,
        uint votesDown = 0,
        bool hasVotes = false,
        string[]? tags = null) =>
        new(
            Id: id,
            Title: title,
            CleanDescription: "",
            OwnerSteamId: 76561198900000001UL,
            CreatedUnix: 1730000000u,
            UpdatedUnix: 1735000000u,
            FileSizeBytes: sizeBytes,
            VotesUp: votesUp,
            VotesDown: votesDown,
            Score: votesUp + votesDown > 0 ? votesUp / (float)(votesUp + votesDown) : 0f,
            Subscriptions: subs,
            Favorites: subs / 3,
            Tags: tags ?? (type is not null && resolution is not null ? [type, resolution, "Everyone"] : []),
            PreviewUrl: $"https://images.steamusercontent.com/ugc/{id}/PREV/",
            Rating: WallpaperContentRating.Everyone,
            WallpaperType: type,
            Resolution: resolution,
            SourceHint: null,
            IsSubscribedOnSteam: false,
            IsInstalledOnSteam: false)
        {
            HasSubscriptionCount = true,
            HasFavoriteCount = true,
            HasVoteCounts = hasVotes
        };

    private static RankedCandidateResult MakeRanked(
        WorkshopRemoteItem item,
        float? visual,
        float combined = 0.80f,
        bool isExactId = false,
        bool hasTitleConflict = false,
        bool isCreatorMatched = false) =>
        new(item, combined, 0.80f, visual, isExactId, hasTitleConflict, (visual ?? 0f) >= 0.70f,
            ScreenshotMatchConfidence.Review, "")
        {
            IsCreatorMatched = isCreatorMatched
        };

    private static BilibiliHarvestItem MakeHarvestItem(
        string key,
        BilibiliHarvestBucket bucket,
        RankedCandidateResult[] candidates)
    {
        long aid = Math.Abs(key.GetHashCode()) % 100_000 + 10_000;
        return new BilibiliHarvestItem
        {
            Key = key,
            Video = MakeVideo(aid, key, $"视频 {key}"),
            SourceClassification = BilibiliVideoClassification.GenuineSingleWallpaper,
            Bucket = bucket,
            MatchedTier = BilibiliMatchTier.Tier2CleanedTitle,
            Candidates = candidates
        };
    }

    private static BilibiliHarvestCoordinator CreateMockCoordinator(
        IReadOnlyList<BilibiliHarvestItem> seedItems,
        IBilibiliApiClient? bili = null,
        IWorkshopSearchGateway? gw = null,
        string? historyDir = null)
    {
        var coord = new BilibiliHarvestCoordinator(
            bili ?? new TrackingMockBilibiliClient([]),
            gw ?? new TrackingMockWorkshopGateway([]),
            historyStore: historyDir is not null ? new BilibiliHarvestHistoryStore(historyDir) : null);

        if (seedItems.Count > 0)
        {
            var cp = new BilibiliHarvestCheckpoint(
                BilibiliHarvestCheckpointStore.CurrentVersion,
                1L,
                BilibiliCheckpointMode.BuiltIn,
                DateTimeOffset.UtcNow,
                true,
                seedItems.Count,
                seedItems.Count,
                new BilibiliCheckpointSources(true, [], []),
                new BilibiliCheckpointFilterState(null, null, 0, false),
                BilibiliTabKey.NeedsReview,
                [],
                seedItems.Select(i => BilibiliHarvestCheckpointStore.ToSnapshot(i)).ToArray());
            coord.RestoreFromCheckpoint(cp);

            // Re-point caller references? Note: RestoreFromCheckpoint clones via FromSnapshot.
            // To let callers assert directly on seedItems or coord.Items, copy references via reflection-free lookup:
            // Actually sync caller seedItems list isn't needed if callers inspect coord.Items — wait: some tests mutate seedItems directly!
            // Let's make sure seedItems[i] references match coord.Items[i] when passed in a List!
            if (seedItems is IList<BilibiliHarvestItem> mutableList && !mutableList.IsReadOnly)
            {
                var hydrated = coord.Items;
                for (int i = 0; i < hydrated.Count && i < mutableList.Count; i++)
                    mutableList[i] = hydrated[i];
            }
        }

        return coord;
    }

    private sealed class TrackingMockBilibiliClient(List<long> removedWatchLaterAids) : IBilibiliApiClient
    {
        public bool HasSavedSession => true;
        public bool IsLoggedIn => true;
        public Task<BilibiliQrGenerateResult> GenerateQrCodeAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<BilibiliQrPollResult> PollQrCodeAsync(string qrcodeKey, CancellationToken ct) => throw new NotSupportedException();
        public void Logout() { }
        public Task<BilibiliAccountInfo> GetAccountInfoAsync(CancellationToken ct) => Task.FromResult(new BilibiliAccountInfo(1, "Mock", "", true));
        public Task<IReadOnlyList<BilibiliVideoItem>> GetWatchLaterAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<BilibiliVideoItem>>([]);
        public Task<IReadOnlyList<BilibiliFavoriteFolder>> GetFavoriteFoldersAsync(long mid, CancellationToken ct) => Task.FromResult<IReadOnlyList<BilibiliFavoriteFolder>>([]);
        public Task<BilibiliFavoritePage> GetFavoriteFolderItemsAsync(long mediaId, int page, int pageSize, CancellationToken ct) => Task.FromResult(new BilibiliFavoritePage([], false, 0));
        public Task<BilibiliVideoDetail?> GetVideoDetailAsync(string bvid, CancellationToken ct) => Task.FromResult<BilibiliVideoDetail?>(null);
        public Task<string?> GetPinnedCommentTextAsync(long aid, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<string?> GetPinnedCommentTextAsync(long aid, long ownerMid, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<byte[]?> DownloadCoverBytesAsync(string coverUrl, CancellationToken ct) => Task.FromResult<byte[]?>(null);
        public Task<BilibiliCleanupResult> RemoveFromWatchLaterAsync(long aid, CancellationToken ct)
        {
            removedWatchLaterAids.Add(aid);
            return Task.FromResult(new BilibiliCleanupResult(true, 0, "OK"));
        }
        public Task<BilibiliCleanupResult> RemoveFromFavoriteFolderAsync(long aid, long mediaId, CancellationToken ct) =>
            Task.FromResult(new BilibiliCleanupResult(true, 0, "OK"));
    }

    private sealed class TrackingMockWorkshopGateway(
        List<ulong> subscribedIds,
        HashSet<ulong>? failSubscribeIds = null) : IWorkshopSearchGateway
    {
        public Task<WorkshopSearchPage> SearchAsync(
            string query, WorkshopSearchSort sort, string? requiredTypeTag, WallpaperRatingFilter ratingFilter, uint page, CancellationToken ct) =>
            Task.FromResult(new WorkshopSearchPage([], 0, page));

        public Task<WorkshopDetailsLookupResult> QueryByIdsAsync(
            IReadOnlyList<ulong> ids, bool expandCollections, IProgress<string>? progress, CancellationToken ct) =>
            Task.FromResult(new WorkshopDetailsLookupResult([], ids.ToArray(), 0));

        public Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct) => Task.FromResult<byte[]?>(null);
        public Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] encodedBytes, CancellationToken ct) => Task.FromResult<DecodedImageBuffer?>(null);

        public Task<WorkshopSubscribeResult> SubscribeAsync(
            IReadOnlyList<ulong> ids, bool expandCollections, bool triggerDownload, IProgress<int>? progress, CancellationToken ct)
        {
            var succeeded = new HashSet<ulong>();
            var unconfirmed = new HashSet<ulong>();
            foreach (ulong id in ids)
            {
                subscribedIds.Add(id);
                if (failSubscribeIds is not null && failSubscribeIds.Contains(id))
                    unconfirmed.Add(id);
                else
                    succeeded.Add(id);
            }
            return Task.FromResult(new WorkshopSubscribeResult(succeeded, new HashSet<ulong>(), succeeded, unconfirmed, new HashSet<ulong>()));
        }

        public bool IsLocallyInstalled(ulong workshopId) => false;
        public string? GetCachedAuthorName(ulong ownerSteamId) => null;
    }

    private sealed class PoolTestWorkshopGateway(
        IReadOnlyList<WorkshopRemoteItem> searchHits,
        ConcurrentBag<string?> observedTypeTags,
        Action onSearch,
        Dictionary<ulong, WorkshopRemoteItem>? directMap = null) : IWorkshopSearchGateway
    {
        public Task<WorkshopSearchPage> SearchAsync(
            string query, WorkshopSearchSort sort, string? requiredTypeTag, WallpaperRatingFilter ratingFilter, uint page, CancellationToken ct)
        {
            onSearch();
            observedTypeTags.Add(requiredTypeTag);
            return Task.FromResult(new WorkshopSearchPage(searchHits, (uint)searchHits.Count, page));
        }

        public Task<WorkshopDetailsLookupResult> QueryByIdsAsync(
            IReadOnlyList<ulong> ids, bool expandCollections, IProgress<string>? progress, CancellationToken ct)
        {
            var found = new List<WorkshopRemoteItem>();
            var missing = new List<ulong>();
            foreach (ulong id in ids)
            {
                if (directMap is not null && directMap.TryGetValue(id, out var it)) found.Add(it);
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
}
