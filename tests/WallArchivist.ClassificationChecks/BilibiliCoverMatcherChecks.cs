using System.Diagnostics;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class BilibiliCoverMatcherChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckWeightAndBudgetConstants(check);
        CheckFeatureProfileSizeAndCache(check);
        CheckEncodingBorderTrimming(check);
        CheckTransparencyHandling(check);
        CheckIdenticalAndBidirectionalCrops(check);
        CheckWatermarksAndBadges(check);
        CheckExposureAndColorTemperatureShifts(check);
        CheckHardNegativesAndGuards(check);
        CheckWicImageBytesDecoding(check);
        CheckScorerEvidenceHook(check);
        CheckCpuLatencyBudget(check);

        Console.WriteLine("Bilibili cover matcher V2 checks passed.");
    }

    private static void CheckWeightAndBudgetConstants(Action<bool, string> check)
    {
        float weightSum = BilibiliCoverMatcher.WeightLuma
            + BilibiliCoverMatcher.WeightGradient
            + BilibiliCoverMatcher.WeightSpatial
            + BilibiliCoverMatcher.WeightChroma;
        check(MathF.Abs(weightSum - 1.0f) < 1e-6f,
            $"CoverMatcher V2 base weights sum strictly to 1.0 (got {weightSum:F6})");
        check(BilibiliCoverFeatureCache.DefaultMaxBytes == 10 * 1024 * 1024
            && BilibiliCoverFeatureCache.DefaultMaxEntries == 512,
            "Feature LRU defaults match 10 MiB / 512 entry hard caps");
    }

    private static void CheckFeatureProfileSizeAndCache(Action<bool, string> check)
    {
        // Worst-case 1:1 opaque and partially transparent profiles must both fit within 20 KiB.
        byte[] sqOpaque = RenderDetailedAnimeScene(256, 256, seed: 11);
        var profSq = BilibiliCoverMatcher.Extract(sqOpaque, 256, 256);
        check(profSq is not null && profSq.AlphaHalf is null
            && profSq.EstimatedByteSize <= BilibiliCoverFeatures.MaxBytesPerProfile,
            $"1:1 opaque feature profile stays <= 20 KiB with no alpha plane ({profSq?.EstimatedByteSize} B)");

        byte[] sqAlpha = (byte[])sqOpaque.Clone();
        for (int y = 0; y < 256; y++)
            for (int x = 0; x < 16; x++)
                sqAlpha[(y * 256 + x) * 4 + 3] = 0;
        var profAlpha = BilibiliCoverMatcher.Extract(sqAlpha, 256, 256);
        check(profAlpha is not null && profAlpha.AlphaHalf is not null
            && profAlpha.EstimatedByteSize <= BilibiliCoverFeatures.MaxBytesPerProfile,
            $"1:1 transparent feature profile stays <= 20 KiB ({profAlpha?.EstimatedByteSize} B)");

        byte[] wide = RenderDetailedAnimeScene(320, 180, seed: 11);
        var profWide = BilibiliCoverMatcher.Extract(wide, 320, 180);
        check(profWide is not null && profWide.W0 == 96 && profWide.H0 == 54
            && profWide.W1 == 48 && profWide.W2 == 24
            && profWide.CW == 48 && profWide.CH == 27
            && profWide.EstimatedByteSize <= BilibiliCoverFeatures.MaxBytesPerProfile,
            $"16:9 pyramid uses 96/48/24px luma and half-res chroma ({profWide?.EstimatedByteSize} B)");

        // Hard entry cap eviction check.
        var cache = new BilibiliCoverFeatureCache(maxBytes: 1024 * 1024, maxEntries: 3);
        for (ulong id = 1; id <= 5; id++)
            cache.Set(new CoverFeatureCacheKey(id, 1000 + (long)id), profWide);
        check(cache.Count == 3
            && !cache.TryGet(new CoverFeatureCacheKey(1, 1001), out _)
            && cache.TryGet(new CoverFeatureCacheKey(5, 1005), out _),
            "Feature LRU enforces max entry cap and evicts least-recently-used keys");

        // Hard byte cap eviction check.
        int oneSize = profSq!.EstimatedByteSize;
        var byteCache = new BilibiliCoverFeatureCache(maxBytes: oneSize * 2 + 10, maxEntries: 50);
        byteCache.Set(new CoverFeatureCacheKey(1, 1), profSq);
        byteCache.Set(new CoverFeatureCacheKey(2, 2), profSq);
        byteCache.Set(new CoverFeatureCacheKey(3, 3), profSq);
        check(byteCache.Count == 2 && byteCache.TotalBytes <= byteCache.MaxBytes,
            $"Feature LRU enforces hard byte cap ({byteCache.TotalBytes} <= {byteCache.MaxBytes})");

        // Cache key includes WorkshopId + UpdatedUnix + FeatureVersion.
        var k1 = new CoverFeatureCacheKey(123, 1700, 2);
        var k2 = new CoverFeatureCacheKey(123, 1701, 2);
        var k3 = new CoverFeatureCacheKey(123, 1700, 3);
        check(k1.ToCacheString() != k2.ToCacheString() && k1.ToCacheString() != k3.ToCacheString(),
            "Feature cache key isolates WorkshopId, UpdatedUnix, and FeatureVersion");
    }

    private static void CheckEncodingBorderTrimming(Action<bool, string> check)
    {
        byte[] art = RenderDetailedAnimeScene(320, 180, seed: 21);

        // Symmetric encoding black bars (top/bottom 24px each) should be safely trimmed.
        byte[] blackBar = AddBorder(art, 320, 180, padX: 0, padY: 24, r: 4, g: 4, b: 4);
        var rectBlack = BilibiliCoverFeatures.DetectEncodingBorders(blackBar, 320, 228, out bool trimmedBlack);
        check(trimmedBlack && MathF.Abs(rectBlack.Height - (180f / 228f)) < 0.03f,
            $"Symmetric encoding black bars are trimmed cleanly (box={rectBlack})");

        var evBlack = BilibiliCoverMatcher.Compare(
            BilibiliCoverMatcher.Extract(art, 320, 180),
            BilibiliCoverMatcher.Extract(blackBar, 320, 228));
        check(evBlack.VisualScore >= 0.94f && evBlack.IsHighConfidenceEligible,
            $"Letterboxed black-bar cover matches clean original >=94% (got {evBlack.VisualScore:P1})");

        // White-background illustration with soft pale edges must NOT be cropped!
        byte[] whiteArt = RenderWhiteBackgroundIllustration(256, 256);
        var rectWhiteArt = BilibiliCoverFeatures.DetectEncodingBorders(whiteArt, 256, 256, out bool trimmedWhiteArt);
        check(!trimmedWhiteArt && rectWhiteArt == CoverRegionRect.Full,
            $"White-background illustration retains full frame without accidental cropping (trimmed={trimmedWhiteArt}, box={rectWhiteArt})");

        // Genuine symmetric white letterbox bars around dark/colored artwork with sharp edge ARE trimmed.
        byte[] whiteBar = AddBorder(art, 320, 180, padX: 0, padY: 24, r: 252, g: 252, b: 252);
        var rectWhiteBar = BilibiliCoverFeatures.DetectEncodingBorders(whiteBar, 320, 228, out bool trimmedWhiteBar);
        check(trimmedWhiteBar && MathF.Abs(rectWhiteBar.Height - (180f / 228f)) < 0.03f,
            $"Sharp symmetric white letterbox bars are trimmed (box={rectWhiteBar})");
    }

    private static void CheckTransparencyHandling(Action<bool, string> check)
    {
        byte[] baseImg = RenderDetailedAnimeScene(240, 180, seed: 33);
        byte[] withTransparentMargin = AddBorder(baseImg, 240, 180, padX: 20, padY: 16, r: 0, g: 0, b: 0, alpha: 0);
        var ev = BilibiliCoverMatcher.Compare(
            BilibiliCoverMatcher.Extract(baseImg, 240, 180),
            BilibiliCoverMatcher.Extract(withTransparentMargin, 280, 212));
        check(ev.VisualScore >= 0.85f && ev.IsHighConfidenceEligible,
            $"Transparent padding is masked out instead of treated as black pixels (got {ev.VisualScore:P1})");
    }

    private static void CheckIdenticalAndBidirectionalCrops(Action<bool, string> check)
    {
        // Master full artwork 480x480 (1:1).
        byte[] master = RenderDetailedAnimeScene(480, 480, seed: 42);
        var profMaster = BilibiliCoverMatcher.Extract(master, 480, 480)!;

        // 1. Identical match must exceed the old 94% cap (target >= 98%).
        var selfEv = BilibiliCoverMatcher.Compare(profMaster, profMaster);
        check(selfEv.VisualScore >= 0.98f
            && selfEv.Kind == CoverMatchKind.FullOverlap
            && selfEv.IsHighConfidenceEligible,
            $"Identical cover reaches >=98% with no 94% artificial cap (got {selfEv.VisualScore:P2})");

        // 2. Right-side 1:1 square crop from 16:9 Bilibili cover (models Shorekeeper #1 / #2!).
        byte[] bili16x9 = RenderDetailedAnimeScene(480, 270, seed: 55);
        byte[] rightSquare = CropBgra(bili16x9, 480, 270, 210, 0, 270, 270);
        var evRight = BilibiliCoverMatcher.Compare(
            BilibiliCoverMatcher.Extract(bili16x9, 480, 270),
            BilibiliCoverMatcher.Extract(rightSquare, 270, 270));
        check(evRight.VisualScore >= 0.90f
            && evRight.CandidateCoverage >= 0.90f
            && evRight.SourceRegion.X > 0.35f
            && evRight.IsHighConfidenceEligible,
            $"Right-side 1:1 crop from 16:9 scores >=90% and recovers region (score={evRight.VisualScore:P1}, srcX={evRight.SourceRegion.X:F2}, cB={evRight.CandidateCoverage:F2})");

        // 3. Bidirectional partial overlap where Workshop square extends ABOVE and BELOW Bilibili 16:9 (models Angel Flag!).
        byte[] biliBand = CropBgra(master, 480, 480, 40, 120, 400, 225);       // 16:9 slice in center of master
        byte[] wsExtended = CropBgra(master, 480, 480, 90, 40, 310, 310);      // 1:1 extends past top & bottom of biliBand!
        var evBidir = BilibiliCoverMatcher.Compare(
            BilibiliCoverMatcher.Extract(biliBand, 400, 225),
            BilibiliCoverMatcher.Extract(wsExtended, 310, 310));
        check(evBidir.VisualScore >= 0.85f
            && evBidir.Kind == CoverMatchKind.PartialOverlap
            && evBidir.SourceCoverage >= 0.62f
            && evBidir.CandidateCoverage >= 0.62f
            && evBidir.CandidateCoverage < 0.90f
            && evBidir.IsHighConfidenceEligible,
            $"Bidirectional top/bottom overhang overlap scores >=85% (score={evBidir.VisualScore:P1}, cA={evBidir.SourceCoverage:F2}, cB={evBidir.CandidateCoverage:F2})");

        // 4. Reverse aspect: 1:1 Bilibili crop vs full-width 16:9 Workshop cover.
        byte[] ws16x9 = CropBgra(master, 480, 480, 0, 105, 480, 270);
        var evRev = BilibiliCoverMatcher.Compare(profMaster, BilibiliCoverMatcher.Extract(ws16x9, 480, 270));
        check(evRev.VisualScore >= 0.88f && evRev.IsHighConfidenceEligible,
            $"Full-width 16:9 slice inside 1:1 master matches >=88% (got {evRev.VisualScore:P1})");

        // 5. Shifted pan + zoom (Workshop cropped 82% shifted top-left, Bilibili cropped 88% shifted bottom-right).
        byte[] panSrc = CropBgra(master, 480, 480, 56, 56, 424, 424);
        byte[] panCand = CropBgra(master, 480, 480, 0, 0, 396, 396);
        var evPan = BilibiliCoverMatcher.Compare(
            BilibiliCoverMatcher.Extract(panSrc, 424, 424),
            BilibiliCoverMatcher.Extract(panCand, 396, 396));
        check(evPan.VisualScore >= 0.85f && evPan.IsHighConfidenceEligible,
            $"Shifted multi-scale pan overlap matches >=85% (got {evPan.VisualScore:P1})");
    }

    private static void CheckWatermarksAndBadges(Action<bool, string> check)
    {
        byte[] bili16x9 = RenderDetailedAnimeScene(480, 270, seed: 77);
        byte[] biliBadged = (byte[])bili16x9.Clone();
        // Top-right bright yellow "4K HDR" corner badge on Bilibili cover.
        FillRect(biliBadged, 480, 270, 395, 10, 74, 38, 250, 220, 60);
        // Bottom-left / bottom-right play & duration badges.
        FillRect(biliBadged, 480, 270, 12, 236, 70, 24, 15, 15, 18);
        FillRect(biliBadged, 480, 270, 405, 236, 62, 24, 15, 15, 18);

        // Workshop right-side crop contains the exact top-right badge area!
        byte[] rightSquare = CropBgra(bili16x9, 480, 270, 210, 0, 270, 270);
        var evCorner = BilibiliCoverMatcher.Compare(
            BilibiliCoverMatcher.Extract(biliBadged, 480, 270),
            BilibiliCoverMatcher.Extract(rightSquare, 270, 270));
        check(evCorner.VisualScore >= 0.88f && evCorner.IsHighConfidenceEligible,
            $"Corner 4K HDR/duration badges mapped into overlap stay >=88% (got {evCorner.VisualScore:P1})");

        // Center-right high-contrast "LIVE2D" text-like watermark on source covering ~7% of area.
        byte[] biliText = (byte[])bili16x9.Clone();
        DrawSimulatedTextWatermark(biliText, 480, 270, 250, 130, 130, 36);
        var evText = BilibiliCoverMatcher.Compare(
            BilibiliCoverMatcher.Extract(biliText, 480, 270),
            BilibiliCoverMatcher.Extract(rightSquare, 270, 270));
        check(evText.VisualScore >= 0.80f && evText.IsHighConfidenceEligible,
            $"Mid-frame LIVE2D-like watermark suppressed by Huber cap stays >=80% (got {evText.VisualScore:P1})");
    }

    private static void CheckExposureAndColorTemperatureShifts(Action<bool, string> check)
    {
        byte[] src = RenderDetailedAnimeScene(320, 180, seed: 88);
        byte[] shifted = ApplyExposureAndColorTemp(src, 320, 180, gain: 1.18f, bias: 22f, rShift: 18f, bShift: -20f);
        var ev = BilibiliCoverMatcher.Compare(
            BilibiliCoverMatcher.Extract(src, 320, 180),
            BilibiliCoverMatcher.Extract(shifted, 320, 180));
        check(ev.VisualScore >= 0.90f && ev.IsHighConfidenceEligible,
            $"Exposure + warm color-temp shift matches >=90% (got {ev.VisualScore:P1}, C={ev.ChromaAgreement:F2})");
    }

    private static void CheckHardNegativesAndGuards(Action<bool, string> check)
    {
        // 1. Same color palette & global dark-to-light gradient, totally different foreground composition (models Shorekeeper #3!).
        byte[] refA = RenderDetailedAnimeScene(320, 180, seed: 101);
        byte[] sameToneDiffComp = RenderSameToneDifferentComposition(320, 320, seed: 101);
        var evHard = BilibiliCoverMatcher.Compare(
            BilibiliCoverMatcher.Extract(refA, 320, 180),
            BilibiliCoverMatcher.Extract(sameToneDiffComp, 320, 320));
        check(evHard.VisualScore <= 0.59f && !evHard.IsHighConfidenceEligible,
            $"Same-tone different-composition negative is blocked (score={evHard.VisualScore:P1}, g={evHard.GradientAgreement:F2}, P={evHard.SpatialSupport:F2}, kind={evHard.Kind})");

        // 2. Completely distinct scenes.
        byte[] otherScene = RenderDetailedAnimeScene(320, 320, seed: 999);
        var evDiff = BilibiliCoverMatcher.Compare(
            BilibiliCoverMatcher.Extract(refA, 320, 180),
            BilibiliCoverMatcher.Extract(otherScene, 320, 320));
        check(evDiff.VisualScore <= 0.45f && !evDiff.IsHighConfidenceEligible,
            $"Unrelated scene scores <=45% (got {evDiff.VisualScore:P1}, kind={evDiff.Kind})");

        // 3. Low-texture solid/flat gradient frames must be flagged InsufficientTexture and never auto-match.
        byte[] flat1 = RenderSolid(240, 180, 40, 60, 80);
        byte[] flat2 = RenderSolid(240, 240, 42, 62, 82);
        var evFlat = BilibiliCoverMatcher.Compare(
            BilibiliCoverMatcher.Extract(flat1, 240, 180),
            BilibiliCoverMatcher.Extract(flat2, 240, 240));
        check(evFlat.Kind == CoverMatchKind.InsufficientTexture
            && !evFlat.IsHighConfidenceEligible
            && evFlat.VisualScore <= BilibiliCoverMatcher.InsufficientTextureScoreCap,
            $"Flat low-texture covers return InsufficientTexture (got {evFlat.Kind}, score={evFlat.VisualScore:P1})");

        // 4. Direct guard verification on ScoreAlignment (V3 smooth penalties, strict high-conf guards):
        //    - gradient < 0.15 => smooth penalty (no hard 55% cap), RejectedLowStructure, high-conf blocked
        //    - spatial support < 0.35 => smooth penalty (no hard 59% cap), RejectedLowStructure, high-conf blocked
        //    - raw luma < 0.35 => high-confidence forbidden even if robust luma is 0.99!
        var prof = BilibiliCoverMatcher.Extract(refA, 320, 180)!;
        var dummyTr = new BilibiliCoverAlignment.OverlapTransform(1f, 0f, 0f, 1f, 1f, CoverRegionRect.Full, CoverRegionRect.Full);

        var lowGradEv = BilibiliCoverMatcher.ScoreAlignment(prof, prof, new BilibiliCoverAlignment.WindowEvaluation(
            dummyTr, 0.90f, 0.95f, 0.94f, 0.10f, 2f, 0.80f, 12, 4, 40f, 40f, 12f, 12f, 0f));
        check(lowGradEv.VisualScore < 0.65f && lowGradEv.Kind == CoverMatchKind.RejectedLowStructure && !lowGradEv.IsHighConfidenceEligible,
            $"Low-gradient guard applies smooth penalty and blocks high-confidence (got {lowGradEv.VisualScore:P1})");

        var lowSupportEv = BilibiliCoverMatcher.ScoreAlignment(prof, prof, new BilibiliCoverAlignment.WindowEvaluation(
            dummyTr, 0.90f, 0.95f, 0.94f, 0.80f, 2f, 0.30f, 12, 4, 40f, 40f, 12f, 12f, 0f));
        check(lowSupportEv.VisualScore > 0.59f && lowSupportEv.Kind == CoverMatchKind.RejectedLowStructure && !lowSupportEv.IsHighConfidenceEligible,
            $"Low spatial-support guard removes 59% hard cliff while blocking high-confidence (got {lowSupportEv.VisualScore:P1})");

        var lowRawEv = BilibiliCoverMatcher.ScoreAlignment(prof, prof, new BilibiliCoverAlignment.WindowEvaluation(
            dummyTr, 0.30f, 0.99f, 0.82f, 0.70f, 4f, 0.80f, 10, 4, 40f, 40f, 12f, 12f, 0f));
        check(!lowRawEv.IsHighConfidenceEligible,
            $"Raw luma < 0.35 forbids high-confidence match (eligible={lowRawEv.IsHighConfidenceEligible}, reason={lowRawEv.GuardReason})");

        var lowQuadEv = BilibiliCoverMatcher.ScoreAlignment(prof, prof, new BilibiliCoverAlignment.WindowEvaluation(
            dummyTr, 0.90f, 0.95f, 0.94f, 0.85f, 2f, 0.90f, 5, 2, 40f, 40f, 12f, 12f, 0f));
        check(!lowQuadEv.IsHighConfidenceEligible,
            $"<6 valid blocks / <3 quadrants forbids high-confidence match (reason={lowQuadEv.GuardReason})");
    }

    private static void CheckWicImageBytesDecoding(Action<bool, string> check)
    {
        // Encode a 24-bit uncompressed BMP in memory (zero System.Drawing dependency!) and verify WIC CompareImageBytes.
        byte[] src = RenderDetailedAnimeScene(160, 90, seed: 123);
        byte[] crop = CropBgra(src, 160, 90, 70, 0, 90, 90);
        byte[] srcBmp = CheckTestHelpers.EncodeBmp24(src, 160, 90);
        byte[] cropBmp = CheckTestHelpers.EncodeBmp24(crop, 90, 90);

        var ev = BilibiliCoverMatcher.CompareImageBytes(srcBmp, cropBmp);
        check(ev.VisualScore >= 0.90f && ev.IsHighConfidenceEligible,
            $"CompareImageBytes via pure-.NET WIC decoder matches 16:9 vs right 1:1 crop (score={ev.VisualScore:P1})");

        // Invalid bytes return CoverMatchKind.None safely without throwing.
        var badEv = BilibiliCoverMatcher.CompareImageBytes([1, 2, 3, 4], cropBmp);
        check(badEv.Kind == CoverMatchKind.None && badEv.VisualScore == 0f,
            "CompareImageBytes safely returns None on corrupt image bytes");
    }

    private static void CheckScorerEvidenceHook(Action<bool, string> check)
    {
        var title = ScreenshotTitleCleaner.Analyze("测试壁纸");
        var items = new[]
        {
            MakeItem(1, "测试壁纸", 100),
            MakeItem(2, "测试壁纸", 50)
        };

        var evidence = new Dictionary<ulong, CoverMatchEvidence>
        {
            [1] = new CoverMatchEvidence(0.62f, 0.70f, 0.65f, 0.70f, 0.65f, 0.70f, 0.90f,
                CoverRegionRect.Full, CoverRegionRect.Full, CoverMatchKind.PartialOverlap, null)
            { IsHighConfidenceEligible = false, GuardReason = "low-raw-luma" },
            [2] = new CoverMatchEvidence(0.95f, 0.96f, 0.94f, 0.95f, 0.95f, 0.95f, 0.95f,
                CoverRegionRect.Full, CoverRegionRect.Full, CoverMatchKind.FullOverlap, null)
            { IsHighConfidenceEligible = true }
        };

        var outcome = ScreenshotVisualScorer.RankCandidatesWithEvidence(title, items, evidence);
        check(outcome.Candidates[0].Item.Id == 2
            && outcome.Candidates[0].VisualScore == 0.95f
            && outcome.Candidates[0].Confidence == ScreenshotMatchConfidence.High
            && outcome.RecommendedCandidateId == 2,
            "RankCandidatesWithEvidence ranks by injected V2 evidence");

        // Close runner-up keeps Confidence=Review even when top candidate is eligible.
        var closeEvidence = new Dictionary<ulong, CoverMatchEvidence>
        {
            [1] = evidence[1] with { VisualScore = 0.88f, IsHighConfidenceEligible = true, GuardReason = null },
            [2] = evidence[2]
        };
        var closeOutcome = ScreenshotVisualScorer.RankCandidatesWithEvidence(title, items, closeEvidence);
        check(closeOutcome.Candidates[0].Item.Id == 2
            && closeOutcome.Candidates[0].Confidence == ScreenshotMatchConfidence.Review,
            "RankCandidatesWithEvidence keeps Review when runner-up margin is small");

        // Guarded evidence (IsHighConfidenceEligible = false) must NOT be auto-promoted to High.
        var guardedOnly = new Dictionary<ulong, CoverMatchEvidence>
        {
            [1] = evidence[1]
        };
        var guardedOutcome = ScreenshotVisualScorer.RankCandidatesWithEvidence(title, [items[0]], guardedOnly);
        check(guardedOutcome.Candidates[0].Confidence == ScreenshotMatchConfidence.Review
            && guardedOutcome.RecommendedCandidateId is null,
            "RankCandidatesWithEvidence respects IsHighConfidenceEligible=false guard");
    }

    private static void CheckCpuLatencyBudget(Action<bool, string> check)
    {
        byte[] src = RenderDetailedAnimeScene(320, 180, seed: 201);
        byte[] cand = CropBgra(src, 320, 180, 140, 0, 180, 180);
        var pSrc = BilibiliCoverMatcher.Extract(src, 320, 180)!;
        var pCand = BilibiliCoverMatcher.Extract(cand, 180, 180)!;

        // Warm up Tier-1 JIT + Stopwatch so timing reflects steady-state runtime.
        var sw = new Stopwatch();
        for (int w = 0; w < 50; w++)
        {
            sw.Restart();
            _ = BilibiliCoverMatcher.Compare(pSrc, pCand);
            sw.Stop();
        }

        const int runs = 40;
        const int maxBursts = 3;
        var times = new double[runs];
        double bestMinMs = double.MaxValue;
        double bestMedian = double.MaxValue;
        double bestP95 = double.MaxValue;
        long maxAllocPerPair = 0;
        bool passedLatency = false;
        int burstsUsed = 0;

        for (int burst = 0; burst < maxBursts; burst++)
        {
            burstsUsed = burst + 1;
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < runs; i++)
            {
                sw.Restart();
                _ = BilibiliCoverMatcher.Compare(pSrc, pCand);
                sw.Stop();
                times[i] = sw.Elapsed.TotalMilliseconds;
            }
            long allocPerPair = (GC.GetAllocatedBytesForCurrentThread() - allocBefore) / runs;
            if (allocPerPair > maxAllocPerPair)
                maxAllocPerPair = allocPerPair;

            Array.Sort(times);
            double minMs = times[0];
            double median = times[runs / 2];
            double p95 = times[Math.Min(runs - 1, (int)Math.Ceiling(runs * 0.95) - 1)];

            bool burstPassed = minMs <= 10.0 && median <= 10.0 && p95 <= 35.0;
            if ((burstPassed && !passedLatency) || (burstPassed == passedLatency && median < bestMedian))
            {
                passedLatency = burstPassed;
                bestMinMs = minMs;
                bestMedian = median;
                bestP95 = p95;
            }

            if (burstPassed)
                break;

            if (burst + 1 < maxBursts)
                Thread.Sleep(25);
        }

        // Enforce <= 10 ms min & median and near-zero steady-state allocations using best-of-3 bursts
        // so transient OS/parallel-build CPU spikes don't flake while real regressions still fail.
        check(passedLatency,
            $"CoverMatcher V2 single-pair CPU min/median <= 10 ms (min={bestMinMs:F2} ms, median={bestMedian:F2} ms, p95={bestP95:F2} ms, alloc={maxAllocPerPair} B/pair, bursts={burstsUsed}/{maxBursts})");
        check(maxAllocPerPair <= 64,
            $"CoverMatcher V2 Compare allocates near-zero bytes per pair in steady state (got {maxAllocPerPair} B/pair)");
        Console.WriteLine($"CoverMatcher V2 timing: min={bestMinMs:F2} ms, median={bestMedian:F2} ms, p95={bestP95:F2} ms, alloc={maxAllocPerPair} B/pair (bursts={burstsUsed}/{maxBursts})");
    }

    // ─── Deterministic synthetic artwork helpers ───

    private static byte[] RenderDetailedAnimeScene(int w, int h, int seed)
    {
        var bgra = new byte[w * h * 4];
        var rng = new Random(seed * 7919 + 13);

        // Soft diagonal sky/backdrop gradient.
        float r0 = 60 + rng.Next(120), g0 = 70 + rng.Next(120), b0 = 100 + rng.Next(130);
        float r1 = 150 + rng.Next(90), g1 = 140 + rng.Next(90), b1 = 170 + rng.Next(80);
        for (int y = 0; y < h; y++)
        {
            float fy = y / (float)h;
            for (int x = 0; x < w; x++)
            {
                float fx = x / (float)w;
                float t = 0.55f * fy + 0.45f * fx;
                int o = (y * w + x) * 4;
                bgra[o] = ClampByte(b0 + (b1 - b0) * t);
                bgra[o + 1] = ClampByte(g0 + (g1 - g0) * t);
                bgra[o + 2] = ClampByte(r0 + (r1 - r0) * t);
                bgra[o + 3] = 255;
            }
        }

        // Crisp multi-scale geometric silhouettes, ellipses, hair-like ribbons & eye-like contrasts across all quadrants.
        for (int i = 0; i < 26; i++)
        {
            float cx = (float)rng.NextDouble() * w;
            float cy = (float)rng.NextDouble() * h;
            float rx = (0.04f + (float)rng.NextDouble() * 0.14f) * w;
            float ry = (0.04f + (float)rng.NextDouble() * 0.18f) * h;
            byte cr = (byte)rng.Next(20, 240);
            byte cg = (byte)rng.Next(20, 240);
            byte cb = (byte)rng.Next(20, 240);
            float alpha = 0.65f + (float)rng.NextDouble() * 0.35f;

            int x0 = Math.Max(0, (int)(cx - rx));
            int x1 = Math.Min(w - 1, (int)(cx + rx));
            int y0 = Math.Max(0, (int)(cy - ry));
            int y1 = Math.Min(h - 1, (int)(cy + ry));
            for (int y = y0; y <= y1; y++)
            {
                float dy = (y - cy) / ry;
                for (int x = x0; x <= x1; x++)
                {
                    float dx = (x - cx) / rx;
                    float d2 = dx * dx + dy * dy;
                    if (d2 > 1f) continue;
                    float a = d2 < 0.72f ? alpha : alpha * (1f - (d2 - 0.72f) / 0.28f);
                    int o = (y * w + x) * 4;
                    bgra[o] = ClampByte(bgra[o] * (1f - a) + cb * a);
                    bgra[o + 1] = ClampByte(bgra[o + 1] * (1f - a) + cg * a);
                    bgra[o + 2] = ClampByte(bgra[o + 2] * (1f - a) + cr * a);
                }
            }
        }

        // Sharp diagonal line accents across all 4 quadrants.
        for (int i = 0; i < 14; i++)
        {
            float sx = (float)rng.NextDouble() * w;
            float sy = (float)rng.NextDouble() * h;
            float ang = (float)rng.NextDouble() * MathF.PI;
            float len = 0.18f * MathF.Min(w, h) + (float)rng.NextDouble() * 0.25f * MathF.Max(w, h);
            byte lr = (byte)rng.Next(20, 245);
            byte lg = (byte)rng.Next(20, 245);
            byte lb = (byte)rng.Next(20, 245);
            int thick = Math.Max(2, Math.Min(w, h) / 60);
            for (float t = 0; t <= len; t += 1f)
            {
                int px = (int)(sx + MathF.Cos(ang) * t);
                int py = (int)(sy + MathF.Sin(ang) * t);
                if (px < 0 || py < 0 || px >= w || py >= h) continue;
                FillRect(bgra, w, h, Math.Max(0, px - thick / 2), Math.Max(0, py - thick / 2), thick, thick, lr, lg, lb);
            }
        }

        return bgra;
    }

    private static byte[] RenderSameToneDifferentComposition(int w, int h, int seed)
    {
        var bgra = new byte[w * h * 4];
        var rng = new Random(seed * 7919 + 13);
        float r0 = 60 + rng.Next(120), g0 = 70 + rng.Next(120), b0 = 100 + rng.Next(130);
        float r1 = 150 + rng.Next(90), g1 = 140 + rng.Next(90), b1 = 170 + rng.Next(80);
        for (int y = 0; y < h; y++)
        {
            float fy = y / (float)h;
            for (int x = 0; x < w; x++)
            {
                float fx = x / (float)w;
                float t = 0.55f * fy + 0.45f * fx;
                int o = (y * w + x) * 4;
                bgra[o] = ClampByte(b0 + (b1 - b0) * t);
                bgra[o + 1] = ClampByte(g0 + (g1 - g0) * t);
                bgra[o + 2] = ClampByte(r0 + (r1 - r0) * t);
                bgra[o + 3] = 255;
            }
        }

        // Completely different structural layout (different seed) using same color family.
        var rng2 = new Random(seed * 1301 + 505);
        for (int i = 0; i < 22; i++)
        {
            int rx = rng2.Next(w);
            int ry = rng2.Next(h);
            int rw = rng2.Next(18, w / 4);
            int rh = rng2.Next(18, h / 4);
            byte cr = ClampByte((r0 + r1) * 0.5f + rng2.Next(-45, 45));
            byte cg = ClampByte((g0 + g1) * 0.5f + rng2.Next(-45, 45));
            byte cb = ClampByte((b0 + b1) * 0.5f + rng2.Next(-45, 45));
            FillRect(bgra, w, h, rx, ry, rw, rh, cr, cg, cb);
        }
        return bgra;
    }

    private static byte[] RenderWhiteBackgroundIllustration(int w, int h)
    {
        var bgra = RenderSolid(w, h, 253, 253, 253);
        // Centered character silhouette softly surrounded by white canvas (must NOT be mistaken for letterbox bars).
        float cx = w * 0.5f, cy = h * 0.52f;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                float dx = (x - cx) / (w * 0.24f);
                float dy = (y - cy) / (h * 0.34f);
                float d = dx * dx + dy * dy;
                if (d < 1f)
                {
                    float soft = MathF.Min(1f, (1f - d) * 1.4f);
                    int o = (y * w + x) * 4;
                    bgra[o] = ClampByte(253 * (1f - soft) + 180 * soft);
                    bgra[o + 1] = ClampByte(253 * (1f - soft) + 165 * soft);
                    bgra[o + 2] = ClampByte(253 * (1f - soft) + 150 * soft);
                }
            }
        }
        return bgra;
    }

    private static byte[] RenderSolid(int w, int h, byte r, byte g, byte b)
    {
        var bgra = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            int o = i * 4;
            bgra[o] = b; bgra[o + 1] = g; bgra[o + 2] = r; bgra[o + 3] = 255;
        }
        return bgra;
    }

    private static byte[] CropBgra(byte[] src, int sw, int sh, int x0, int y0, int cw, int ch)
    {
        var dst = new byte[cw * ch * 4];
        for (int y = 0; y < ch; y++)
        {
            int sy = Math.Clamp(y0 + y, 0, sh - 1);
            int srcOff = (sy * sw + x0) * 4;
            int dstOff = y * cw * 4;
            Buffer.BlockCopy(src, srcOff, dst, dstOff, cw * 4);
        }
        return dst;
    }

    private static byte[] AddBorder(byte[] src, int sw, int sh, int padX, int padY, byte r, byte g, byte b, byte alpha = 255)
    {
        int dw = sw + padX * 2;
        int dh = sh + padY * 2;
        var dst = new byte[dw * dh * 4];
        for (int i = 0; i < dw * dh; i++)
        {
            int o = i * 4;
            dst[o] = b; dst[o + 1] = g; dst[o + 2] = r; dst[o + 3] = alpha;
        }
        for (int y = 0; y < sh; y++)
            Buffer.BlockCopy(src, y * sw * 4, dst, ((y + padY) * dw + padX) * 4, sw * 4);
        return dst;
    }

    private static void FillRect(byte[] bgra, int w, int h, int x0, int y0, int rw, int rh, byte r, byte g, byte b)
    {
        int ex = Math.Min(w, x0 + rw);
        int ey = Math.Min(h, y0 + rh);
        for (int y = Math.Max(0, y0); y < ey; y++)
            for (int x = Math.Max(0, x0); x < ex; x++)
            {
                int o = (y * w + x) * 4;
                bgra[o] = b; bgra[o + 1] = g; bgra[o + 2] = r; bgra[o + 3] = 255;
            }
    }

    private static void DrawSimulatedTextWatermark(byte[] bgra, int w, int h, int x0, int y0, int rw, int rh)
    {
        for (int i = 0; i < 6; i++)
            FillRect(bgra, w, h, x0 + i * (rw / 6), y0, Math.Max(4, rw / 12), rh, 252, 252, 252);
        FillRect(bgra, w, h, x0, y0 + rh / 2 - 2, rw, 5, 250, 250, 250);
    }

    private static byte[] ApplyExposureAndColorTemp(byte[] src, int w, int h, float gain, float bias, float rShift, float bShift)
    {
        var dst = new byte[src.Length];
        for (int i = 0; i < w * h; i++)
        {
            int o = i * 4;
            dst[o] = ClampByte(src[o] * gain + bias + bShift);
            dst[o + 1] = ClampByte(src[o + 1] * gain + bias);
            dst[o + 2] = ClampByte(src[o + 2] * gain + bias + rShift);
            dst[o + 3] = src[o + 3];
        }
        return dst;
    }

    private static WorkshopRemoteItem MakeItem(ulong id, string title, ulong subs) =>
        new(
            Id: id,
            Title: title,
            CleanDescription: "",
            OwnerSteamId: 0,
            CreatedUnix: 0,
            UpdatedUnix: 0,
            FileSizeBytes: 0,
            VotesUp: 0,
            VotesDown: 0,
            Score: 0f,
            Subscriptions: subs,
            Favorites: 0,
            Tags: [],
            PreviewUrl: "",
            Rating: WallpaperContentRating.Everyone,
            WallpaperType: "scene",
            Resolution: null,
            SourceHint: null,
            IsSubscribedOnSteam: false,
            IsInstalledOnSteam: false);

    private static byte ClampByte(float v) => (byte)Math.Clamp((int)MathF.Round(v), 0, 255);
}
