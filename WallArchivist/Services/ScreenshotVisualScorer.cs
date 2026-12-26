using System.Numerics;
using WallArchivist.Classification;

namespace WallArchivist.Services;

internal enum ScreenshotMatchConfidence
{
    None,
    Review,
    High
}

internal sealed class CoverVisualProfile
{
    public WallpaperVisualSignature? BaseSignature { get; }
    public float[] Luma16 { get; }
    public float[] Cb16 { get; }
    public float[] Cr16 { get; }
    public float[] InteriorHist64 { get; }
    public double ContentAspect { get; }
    public byte[] Luma32 { get; }

    public CoverVisualProfile(
        WallpaperVisualSignature? baseSignature,
        float[] luma16,
        float[] cb16,
        float[] cr16,
        float[] interiorHist64,
        double contentAspect,
        byte[] luma32)
    {
        BaseSignature = baseSignature;
        Luma16 = luma16;
        Cb16 = cb16;
        Cr16 = cr16;
        InteriorHist64 = interiorHist64;
        ContentAspect = contentAspect;
        Luma32 = luma32;
    }
}

internal sealed record VisualSimilarityMetrics(
    float Score,
    float WeightedNcc,
    float ChromaSimilarity,
    float HistogramSimilarity,
    float CropScore,
    bool PassedSimilarMatcher);

internal sealed record RankedCandidateResult(
    WorkshopRemoteItem Item,
    float CombinedScore,
    float TitleScore,
    float? VisualScore,
    bool IsExactIdMatch,
    bool HasTitleConflict,
    bool PassedSimilarMatcher,
    ScreenshotMatchConfidence Confidence,
    string EvidenceSummary)
{
    public bool IsCreatorMatched { get; init; }
    public bool? IsHighConfidenceEligible { get; init; }
    public bool IsAnimatedPreview { get; init; }
}

internal sealed record CandidateRankingOutcome(
    IReadOnlyList<RankedCandidateResult> Candidates,
    ulong? RecommendedCandidateId,
    ScreenshotMatchConfidence TopConfidence,
    string? ReviewNote);

internal static class ScreenshotVisualScorer
{
    private const int N16 = 16;
    private const int N32 = 32;

    // 16x16 spatial weight mask that down-weights Bilibili corner overlays
    // (top-right 4K HDR badge, bottom-left play count, bottom-right duration, and rounded outer corners)
    private static readonly float[] BadgeMaskWeights = BuildBadgeMaskWeights();

    public static CoverVisualProfile? CreateProfile(byte[] bgraPixels, int width, int height)
    {
        if (width < 12 || height < 12 || bgraPixels.Length < width * height * 4)
            return null;

        double rawAspect = width / (double)height;
        // Trim symmetric black/white letterbox or pillarbox bars (e.g., Steam CDN impolicy=Letterbox)
        DetectLetterbox(bgraPixels, width, height, out float ux0, out float uy0, out float ux1, out float uy1);
        float boxW = Math.Max(0.25f, ux1 - ux0);
        float boxH = Math.Max(0.25f, uy1 - uy0);
        double contentAspect = rawAspect * (boxW / boxH);

        // Build 32x32 BGRA buffer inside content box to reuse SimilarWallpaperMatcher cleanly
        var sample32Bgra = new byte[N32 * N32 * 4];
        var luma32 = new byte[N32 * N32];
        for (int y = 0; y < N32; y++)
        {
            float v = uy0 + (y + 0.5f) / N32 * boxH;
            for (int x = 0; x < N32; x++)
            {
                float u = ux0 + (x + 0.5f) / N32 * boxW;
                SampleBilinearBgra(bgraPixels, width, height, u, v, out float r, out float g, out float b, out float a);
                int idx = (y * N32 + x) * 4;
                sample32Bgra[idx] = (byte)Math.Clamp((int)MathF.Round(b), 0, 255);
                sample32Bgra[idx + 1] = (byte)Math.Clamp((int)MathF.Round(g), 0, 255);
                sample32Bgra[idx + 2] = (byte)Math.Clamp((int)MathF.Round(r), 0, 255);
                sample32Bgra[idx + 3] = (byte)Math.Clamp((int)MathF.Round(a), 0, 255);
                float af = a / 255f;
                luma32[y * N32 + x] = (byte)Math.Clamp((int)MathF.Round((0.299f * r + 0.587f * g + 0.114f * b) * af), 0, 255);
            }
        }

        var baseSig = SimilarWallpaperMatcher.CreateSignature(sample32Bgra, N32, N32, contentAspect);

        // 16x16 luma/chroma + 64-bin interior RGB histogram (robust to corner badges and frame animation)
        var luma16 = new float[N16 * N16];
        var cb16 = new float[N16 * N16];
        var cr16 = new float[N16 * N16];
        var hist = new float[64];
        float histTotal = 0f;

        for (int y = 0; y < N16; y++)
        {
            float v = uy0 + (y + 0.5f) / N16 * boxH;
            for (int x = 0; x < N16; x++)
            {
                float u = ux0 + (x + 0.5f) / N16 * boxW;
                SampleBilinearBgra(bgraPixels, width, height, u, v, out float r, out float g, out float b, out float a);
                float af = a / 255f;
                r *= af; g *= af; b *= af;
                int idx = y * N16 + x;
                luma16[idx] = 0.299f * r + 0.587f * g + 0.114f * b;
                cb16[idx] = -0.168736f * r - 0.331264f * g + 0.5f * b;
                cr16[idx] = 0.5f * r - 0.418688f * g - 0.081312f * b;

                float w = BadgeMaskWeights[idx];
                int br = Math.Clamp((int)(r / 64f), 0, 3);
                int bg = Math.Clamp((int)(g / 64f), 0, 3);
                int bb = Math.Clamp((int)(b / 64f), 0, 3);
                hist[(br << 4) | (bg << 2) | bb] += w;
                histTotal += w;
            }
        }

        if (histTotal > 0f)
        {
            for (int i = 0; i < hist.Length; i++) hist[i] /= histTotal;
        }

        return new CoverVisualProfile(baseSig, luma16, cb16, cr16, hist, contentAspect, luma32);
    }

    public static VisualSimilarityMetrics CompareCovers(CoverVisualProfile source, CoverVisualProfile candidate)
    {
        bool exactSimilar = source.BaseSignature is not null
            && candidate.BaseSignature is not null
            && SimilarWallpaperMatcher.IsSimilar(source.BaseSignature, candidate.BaseSignature);

        // 1. Badge-masked weighted Z-normalized luminance correlation on 16x16 grid
        float wNcc = ComputeWeightedNcc(source.Luma16, candidate.Luma16, BadgeMaskWeights);

        // 2. Badge-masked spatial chroma similarity (Cb/Cr L1 distance)
        float wChromaDist = ComputeWeightedChromaDist(source.Cb16, source.Cr16, candidate.Cb16, candidate.Cr16, BadgeMaskWeights);
        float chromaSim = Math.Clamp(1f - wChromaDist / 48f, 0f, 1f);

        // 3. Interior 64-bin color histogram intersection (handles dynamic wallpaper particle/hair motion)
        float histSim = 0f;
        for (int i = 0; i < 64; i++)
            histSim += MathF.Min(source.InteriorHist64[i], candidate.InteriorHist64[i]);

        // 4. Crop/aspect-ratio sub-window best score (handles 1:1 Workshop square vs 16:9 Bilibili cover, or zoom/pan crops)
        float cropScore = ComputeBestCropScore(source, candidate);

        // Guard against unrelated images that just happen to share a similar color tone
        float nccTerm = Math.Clamp((wNcc - 0.12f) / 0.82f, 0f, 1f);
        float fullFrameScore = 0.50f * nccTerm + 0.32f * chromaSim + 0.18f * histSim;
        if (wNcc < 0.30f)
            fullFrameScore *= Math.Clamp((wNcc + 0.25f) / 0.55f, 0.15f, 1f);

        float score = MathF.Max(fullFrameScore, cropScore);
        if (exactSimilar)
            score = MathF.Max(score, 0.90f);

        return new VisualSimilarityMetrics(
            Math.Clamp(score, 0f, 1f),
            wNcc,
            chromaSim,
            histSim,
            cropScore,
            exactSimilar);
    }

    public static float ComputeTitleSimilarity(string? queryTitle, string? candidateTitle)
    {
        string q = TextKey.Normalize(queryTitle ?? "");
        string c = TextKey.Normalize(candidateTitle ?? "");
        if (q.Length == 0 || c.Length == 0) return 0f;
        if (string.Equals(q, c, StringComparison.Ordinal)) return 1f;

        // Direct containment
        if (c.Contains(q, StringComparison.Ordinal))
        {
            float ratio = q.Length / (float)Math.Max(q.Length, c.Length);
            return 0.78f + 0.20f * ratio;
        }
        if (q.Contains(c, StringComparison.Ordinal) && c.Length >= 3)
        {
            float ratio = c.Length / (float)Math.Max(q.Length, c.Length);
            return 0.70f + 0.20f * ratio;
        }

        // Token overlap (handles multi-word English/CJK titles like "PROJECT NEON GEMINI" or "流萤 携漫天星光而来")
        var qTokens = q.Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct().ToArray();
        var cTokens = c.Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct().ToArray();
        float tokenOverlap = 0f;
        if (qTokens.Length > 0 && cTokens.Length > 0)
        {
            int hits = 0;
            foreach (string qt in qTokens)
            {
                if (c.Contains(qt, StringComparison.Ordinal)) hits++;
            }
            tokenOverlap = hits / (float)qTokens.Length;
        }

        // Character bigram Dice similarity (robust to slight OCR typos or punctuation differences)
        string qCompact = q.Replace(" ", "");
        string cCompact = c.Replace(" ", "");
        float dice = ComputeBigramDice(qCompact, cCompact);

        return Math.Clamp(MathF.Max(dice, 0.55f * tokenOverlap + 0.45f * dice), 0f, 0.96f);
    }

    public static float ComputeBestTitleSimilarity(
        string? primaryQuery,
        string? normalizedTitle,
        string? activeQuery,
        string? candidateTitle)
    {
        float best = ComputeTitleSimilarity(primaryQuery, candidateTitle);
        if (!string.IsNullOrWhiteSpace(normalizedTitle)
            && !string.Equals(normalizedTitle, primaryQuery, StringComparison.OrdinalIgnoreCase))
        {
            best = MathF.Max(best, ComputeTitleSimilarity(normalizedTitle, candidateTitle) * 0.95f);
        }
        if (!string.IsNullOrWhiteSpace(activeQuery)
            && !string.Equals(activeQuery, primaryQuery, StringComparison.OrdinalIgnoreCase))
        {
            best = MathF.Max(best, ComputeTitleSimilarity(activeQuery, candidateTitle) * 0.92f);
        }
        return best;
    }

    private static readonly HashSet<string> GenericAggregatorUpNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "每日动态壁纸推荐",
        "热门动态壁纸推荐",
        "热门动态壁纸",
        "每日动态壁纸",
        "电脑壁纸wallpaper",
        "Wallpaper Engine"
    };

    internal static bool MatchesCreatorAttribution(
        WorkshopRemoteItem item,
        string? bilibiliOwnerName,
        IReadOnlyList<string>? creatorHints,
        Func<ulong, string?>? getCreatorName = null)
    {
        var needles = new List<string>(4);
        void AddNeedle(string? raw)
        {
            string s = (raw ?? "").Trim();
            if (s.Length < 2 || GenericAggregatorUpNames.Contains(s)) return;
            string norm = TextKey.Normalize(s);
            if (norm.Length < 2) return;
            if (!needles.Contains(norm, StringComparer.OrdinalIgnoreCase))
                needles.Add(norm);
        }

        AddNeedle(bilibiliOwnerName);
        if (creatorHints is not null)
        {
            for (int i = 0; i < creatorHints.Count; i++)
                AddNeedle(creatorHints[i]);
        }
        if (needles.Count == 0) return false;

        string wsTitleNorm = TextKey.Normalize(item.Title ?? "");
        string wsDescNorm = TextKey.Normalize(item.CleanDescription ?? "");
        string? steamCreatorRaw = !string.IsNullOrWhiteSpace(item.CreatorName)
            ? item.CreatorName
            : (item.OwnerSteamId != 0 ? getCreatorName?.Invoke(item.OwnerSteamId) : null);
        string steamCreatorNorm = TextKey.Normalize(steamCreatorRaw ?? "");

        foreach (string needle in needles)
        {
            // 1. Direct Steam creator profile name match (e.g. "我有吉士先走了", "Ziyv梓雨", "炑月烟火")
            if (steamCreatorNorm.Length >= 2)
            {
                if (string.Equals(steamCreatorNorm, needle, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (needle.Length >= 3 && steamCreatorNorm.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (steamCreatorNorm.Length >= 3 && needle.Contains(steamCreatorNorm, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            // 2. Explicit creator attribution in Workshop title (e.g. "by b站 炑月烟火", "by春日限", "——Ziyv梓雨")
            if (wsTitleNorm.Length > 0 && needle.Length >= 2)
            {
                if (needle.Length >= 3 && wsTitleNorm.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (needle.Length == 2
                    && (wsTitleNorm.Contains($"by {needle}", StringComparison.OrdinalIgnoreCase)
                        || wsTitleNorm.Contains($"by{needle}", StringComparison.OrdinalIgnoreCase)
                        || wsTitleNorm.Contains($"作者 {needle}", StringComparison.OrdinalIgnoreCase)))
                    return true;
            }

            // 3. Explicit creator attribution in Workshop description
            if (wsDescNorm.Length > 0 && needle.Length >= 3
                && (wsDescNorm.Contains($"by {needle}", StringComparison.OrdinalIgnoreCase)
                    || wsDescNorm.Contains($"b站 {needle}", StringComparison.OrdinalIgnoreCase)
                    || wsDescNorm.Contains($"作者 {needle}", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    public static CandidateRankingOutcome RankCandidates(
        CleanedScreenshotTitle cleanedTitle,
        CoverVisualProfile? sourceCover,
        IReadOnlyList<WorkshopRemoteItem> rawCandidates,
        IReadOnlyDictionary<ulong, CoverVisualProfile?> candidateCovers,
        IReadOnlySet<ulong>? exactMatchedIds = null,
        string? bilibiliOwnerName = null,
        IReadOnlyList<string>? creatorHints = null,
        Func<ulong, string?>? getCreatorName = null) =>
        RankCandidatesCore(
            cleanedTitle,
            sourceCover,
            rawCandidates,
            candidateCovers,
            exactMatchedIds,
            bilibiliOwnerName,
            creatorHints,
            getCreatorName,
            precomputedEvidence: null);

    internal static CandidateRankingOutcome RankCandidatesWithEvidence(
        CleanedScreenshotTitle cleanedTitle,
        IReadOnlyList<WorkshopRemoteItem> rawCandidates,
        IReadOnlyDictionary<ulong, CoverMatchEvidence> precomputedEvidence,
        IReadOnlySet<ulong>? exactMatchedIds = null,
        string? bilibiliOwnerName = null,
        IReadOnlyList<string>? creatorHints = null,
        Func<ulong, string?>? getCreatorName = null) =>
        RankCandidatesCore(
            cleanedTitle,
            sourceCover: null,
            rawCandidates,
            candidateCovers: null,
            exactMatchedIds,
            bilibiliOwnerName,
            creatorHints,
            getCreatorName,
            precomputedEvidence);

    private static CandidateRankingOutcome RankCandidatesCore(
        CleanedScreenshotTitle cleanedTitle,
        CoverVisualProfile? sourceCover,
        IReadOnlyList<WorkshopRemoteItem> rawCandidates,
        IReadOnlyDictionary<ulong, CoverVisualProfile?>? candidateCovers,
        IReadOnlySet<ulong>? exactMatchedIds,
        string? bilibiliOwnerName,
        IReadOnlyList<string>? creatorHints,
        Func<ulong, string?>? getCreatorName,
        IReadOnlyDictionary<ulong, CoverMatchEvidence>? precomputedEvidence)
    {
        if (rawCandidates.Count == 0)
            return new([], null, ScreenshotMatchConfidence.None, "未找到匹配候选项，可修改搜索词后重搜");

        bool hasEvidenceHook = precomputedEvidence is not null;
        bool hasSourceCover = sourceCover is not null || hasEvidenceHook;
        string compareTitle = !string.IsNullOrWhiteSpace(cleanedTitle.CleanedQuery)
            ? cleanedTitle.CleanedQuery
            : cleanedTitle.NormalizedText;

        bool isShowcaseOrTruncated = cleanedTitle.Suitability is ScreenshotCardSuitability.ReviewShowcaseOrCollection
            or ScreenshotCardSuitability.TruncatedOrIncomplete;

        var scored = new List<RankedCandidateResult>(rawCandidates.Count);
        Dictionary<ulong, CoverMatchEvidence>? usedEvidence = hasEvidenceHook ? new Dictionary<ulong, CoverMatchEvidence>() : null;
        foreach (var item in rawCandidates)
        {
            bool isExactId = exactMatchedIds is not null && exactMatchedIds.Contains(item.Id);
            float titleScore = ComputeTitleSimilarity(compareTitle, item.Title);
            if (!string.IsNullOrWhiteSpace(cleanedTitle.NormalizedText))
                titleScore = MathF.Max(titleScore, ComputeTitleSimilarity(cleanedTitle.NormalizedText, item.Title) * 0.95f);

            VisualSimilarityMetrics? vis = null;
            float? visualScore = null;
            bool? isHighConfEligible = null;
            bool passedSimilar = false;
            bool isAnimatedPreview = false;
            if (precomputedEvidence is not null && precomputedEvidence.TryGetValue(item.Id, out var ev)
                && ev.Kind != CoverMatchKind.None)
            {
                visualScore = ev.VisualScore;
                isHighConfEligible = ev.IsHighConfidenceEligible;
                isAnimatedPreview = ev.IsAnimatedPreview;
                usedEvidence![item.Id] = ev;
            }
            else if (sourceCover is not null && candidateCovers is not null
                && candidateCovers.TryGetValue(item.Id, out var candProfile) && candProfile is not null)
            {
                vis = CompareCovers(sourceCover, candProfile);
                visualScore = vis.Score;
                passedSimilar = vis.PassedSimilarMatcher;
            }

            bool isCreatorMatched = (bilibiliOwnerName is not null || creatorHints is { Count: > 0 })
                && MatchesCreatorAttribution(item, bilibiliOwnerName, creatorHints, getCreatorName);

            bool titleConflict = isExactId
                && cleanedTitle.IdSource == ScreenshotIdSourceKind.OcrBareCandidate
                && compareTitle.Length >= 3
                && titleScore < 0.25f
                && (!visualScore.HasValue || visualScore.Value < 0.60f);

            float combined;
            if (isExactId && !titleConflict)
            {
                combined = visualScore.HasValue ? MathF.Max(0.92f, 0.50f + 0.50f * visualScore.Value) : 0.92f;
            }
            else if (visualScore.HasValue)
            {
                // Visual similarity dominates so identical titles with different artwork rank cleanly by cover
                combined = 0.65f * visualScore.Value + 0.35f * titleScore;
                if (passedSimilar) combined = MathF.Max(combined, 0.88f);
            }
            else
            {
                combined = titleScore * 0.85f;
            }

            // Creator/UP attribution boost: authentic author upload cleanly outranks low-sub reuploads
            if (isCreatorMatched && !isExactId && (titleScore >= 0.35f || (visualScore ?? 0f) >= 0.40f))
            {
                combined = MathF.Min(0.96f, MathF.Max(combined + 0.18f, 0.72f + 0.22f * titleScore));
            }

            // Gentle tie-breaker: prefer animated GIF previews when visual match is strong and title doesn't conflict.
            if (isAnimatedPreview && visualScore is >= 0.70f && !titleConflict)
            {
                combined = MathF.Min(1f, combined + 0.018f);
            }

            scored.Add(new RankedCandidateResult(
                item,
                combined,
                titleScore,
                visualScore,
                isExactId,
                titleConflict,
                passedSimilar,
                ScreenshotMatchConfidence.Review,
                "")
            {
                IsCreatorMatched = isCreatorMatched,
                IsHighConfidenceEligible = isHighConfEligible,
                IsAnimatedPreview = isAnimatedPreview
            });
        }

        // Sort highest score first; tie-break by visual score then subscriptions
        scored.Sort((a, b) =>
        {
            int cmp = b.CombinedScore.CompareTo(a.CombinedScore);
            if (cmp != 0) return cmp;
            cmp = (b.VisualScore ?? -1f).CompareTo(a.VisualScore ?? -1f);
            if (cmp != 0) return cmp;
            return b.Item.Subscriptions.CompareTo(a.Item.Subscriptions);
        });

        var top1 = scored[0];
        RankedCandidateResult? top2 = scored.Count > 1 ? scored[1] : null;
        float combinedMargin = top2 is null ? 1f : top1.CombinedScore - top2.CombinedScore;
        float visualMargin = (top1.VisualScore.HasValue && top2?.VisualScore is not null)
            ? top1.VisualScore.Value - top2.VisualScore.Value
            : (top1.VisualScore.HasValue && top2 is null ? 1f : 0f);

        // Decide confidence and evidence label for each candidate
        string? reviewNote = null;
        var finalized = new List<RankedCandidateResult>(scored.Count);
        for (int i = 0; i < scored.Count; i++)
        {
            var c = scored[i];
            var conf = ScreenshotMatchConfidence.Review;
            if (i == 0)
            {
                if (isShowcaseOrTruncated)
                {
                    conf = ScreenshotMatchConfidence.Review;
                    reviewNote = cleanedTitle.SuitabilityReason ?? UiText.Get("疑似合集或展示类视频，留空待确认");
                }
                else if (c.HasTitleConflict)
                {
                    conf = ScreenshotMatchConfidence.Review;
                    reviewNote = UiText.Get("OCR 提取的编号与截图标题差异较大，请人工核对封面");
                }
                else if (c.IsExactIdMatch && cleanedTitle.IdSource is ScreenshotIdSourceKind.ExplicitWorkshopUrl or ScreenshotIdSourceKind.ExplicitLabeledId)
                {
                    conf = ScreenshotMatchConfidence.High;
                }
                else if (c.IsExactIdMatch && !c.HasTitleConflict)
                {
                    conf = ScreenshotMatchConfidence.High;
                }
                else if (!hasSourceCover || !c.VisualScore.HasValue)
                {
                    conf = ScreenshotMatchConfidence.Review;
                    reviewNote = UiText.Get("缺少封面视觉比对，留空待确认");
                }
                else
                {
                    bool evidenceAllowsHighConf = usedEvidence is null
                        || !usedEvidence.TryGetValue(c.Item.Id, out var topEv)
                        || topEv.IsHighConfidenceEligible;

                    bool strongVisual = evidenceAllowsHighConf && (c.PassedSimilarMatcher
                        || (c.VisualScore.Value >= 0.72f && c.CombinedScore >= 0.66f)
                        || (c.VisualScore.Value >= 0.82f && c.CombinedScore >= 0.60f));
                    bool clearMargin = top2 is null
                        || combinedMargin >= 0.09f
                        || visualMargin >= 0.12f
                        || (c.PassedSimilarMatcher && !top2.PassedSimilarMatcher && visualMargin >= 0.06f);

                    if (strongVisual && clearMargin)
                    {
                        conf = ScreenshotMatchConfidence.High;
                    }
                    else if (!evidenceAllowsHighConf)
                    {
                        conf = ScreenshotMatchConfidence.Review;
                        reviewNote = UiText.Get("封面结构或原始亮度相关性不足，留空待人工核对");
                    }
                    else if (!clearMargin)
                    {
                        conf = ScreenshotMatchConfidence.Review;
                        reviewNote = UiText.Get("前两名候选封面或评分接近，请放大核对后手动选择");
                    }
                    else
                    {
                        conf = ScreenshotMatchConfidence.Review;
                        reviewNote = UiText.Get("封面或标题匹配置信度偏低，请人工核对");
                    }
                }
            }
            else
            {
                conf = ScreenshotMatchConfidence.Review;
            }

            string evidence = BuildEvidenceLabel(c, conf, i == 0 && top2 is not null && !isShowcaseOrTruncated && combinedMargin < 0.09f);
            finalized.Add(c with { Confidence = conf, EvidenceSummary = evidence });
        }

        ulong? recommendedId = finalized[0].Confidence == ScreenshotMatchConfidence.High
            ? finalized[0].Item.Id
            : null;

        return new CandidateRankingOutcome(finalized, recommendedId, finalized[0].Confidence, reviewNote);
    }

    private static string BuildEvidenceLabel(RankedCandidateResult c, ScreenshotMatchConfidence conf, bool closeRunnerUp)
    {
        var parts = new List<string>();
        if (c.IsExactIdMatch)
            parts.Add(c.HasTitleConflict ? UiText.Get("ID 命中（标题冲突）") : UiText.Get("工坊 ID 精确命中"));
        if (c.IsCreatorMatched)
            parts.Add(UiText.Get("作者核验"));
        if (c.VisualScore.HasValue)
        {
            int pct = Math.Clamp((int)MathF.Round(c.VisualScore.Value * 100f), 0, 100);
            parts.Add(UiText.Format($"封面 {pct}%"));
        }
        else
        {
            parts.Add(UiText.Get("无封面比对"));
        }

        if (c.TitleScore >= 0.75f) parts.Add(UiText.Get("标题强匹配"));
        else if (c.TitleScore >= 0.45f) parts.Add(UiText.Get("标题相关"));
        else if (c.TitleScore > 0f) parts.Add(UiText.Get("标题弱匹配"));

        if (conf == ScreenshotMatchConfidence.High) parts.Add(UiText.Get("高可信"));
        else if (closeRunnerUp) parts.Add(UiText.Get("候选接近"));

        return string.Join(" · ", parts);
    }

    private static float ComputeBestCropScore(CoverVisualProfile source, CoverVisualProfile candidate)
    {
        double aspectRatio = Math.Max(source.ContentAspect, candidate.ContentAspect)
            / Math.Max(0.1, Math.Min(source.ContentAspect, candidate.ContentAspect));
        if (aspectRatio > 2.2) return 0f;

        float best = 0f;
        // Evaluate sub-windows when aspect ratios differ (e.g. 16:9 Bilibili cover vs 1:1 Steam Workshop square preview)
        // or moderate zoom/crop differences (82% window)
        best = MathF.Max(best, EvaluateSubwindows(outer: source, inner: candidate, aspectRatio));
        best = MathF.Max(best, EvaluateSubwindows(outer: candidate, inner: source, aspectRatio));
        return best;
    }

    private static float EvaluateSubwindows(CoverVisualProfile outer, CoverVisualProfile inner, double aspectRatio)
    {
        const int n10 = 10;
        Span<float> innerLuma = stackalloc float[n10 * n10];
        Span<float> innerCb = stackalloc float[n10 * n10];
        Span<float> innerCr = stackalloc float[n10 * n10];
        for (int y = 0; y < n10; y++)
        {
            float v = (y + 0.5f) / n10;
            for (int x = 0; x < n10; x++)
            {
                float u = (x + 0.5f) / n10;
                int idx = y * n10 + x;
                innerLuma[idx] = SampleBilinearByte(inner.Luma32, N32, N32, u, v);
                innerCb[idx] = SampleBilinearFloat(inner.Cb16, N16, N16, u, v);
                innerCr[idx] = SampleBilinearFloat(inner.Cr16, N16, N16, u, v);
            }
        }

        float best = 0f;
        Span<float> outerLuma = stackalloc float[n10 * n10];
        Span<float> outerCb = stackalloc float[n10 * n10];
        Span<float> outerCr = stackalloc float[n10 * n10];

        if (aspectRatio > 1.08)
        {
            if (outer.ContentAspect > inner.ContentAspect)
            {
                float rw = (float)Math.Clamp(inner.ContentAspect / outer.ContentAspect, 0.45, 0.96);
                ReadOnlySpan<float> xs = [0.5f, 0.0f, 1.0f, 0.25f, 0.75f];
                foreach (float fx in xs)
                    best = MathF.Max(best, EvaluateSingleSubwindow(outer, innerLuma, innerCb, innerCr, outerLuma, outerCb, outerCr, fx * (1f - rw), 0.04f, rw, 0.92f));
            }
            else
            {
                float rh = (float)Math.Clamp(outer.ContentAspect / inner.ContentAspect, 0.45, 0.96);
                ReadOnlySpan<float> ys = [0.5f, 0.0f, 1.0f, 0.25f, 0.75f];
                foreach (float fy in ys)
                    best = MathF.Max(best, EvaluateSingleSubwindow(outer, innerLuma, innerCb, innerCr, outerLuma, outerCb, outerCr, 0.04f, fy * (1f - rh), 0.92f, rh));
            }
        }
        else
        {
            // Center/slight-pan 82% interior crop (naturally strips all 4 Bilibili corner badges!)
            ReadOnlySpan<float> offsets = [0.5f, 0.25f, 0.75f];
            foreach (float fy in offsets)
                foreach (float fx in offsets)
                    best = MathF.Max(best, EvaluateSingleSubwindow(outer, innerLuma, innerCb, innerCr, outerLuma, outerCb, outerCr, fx * 0.18f, fy * 0.18f, 0.82f, 0.82f));
        }

        return best;
    }

    private static float EvaluateSingleSubwindow(
        CoverVisualProfile outer,
        ReadOnlySpan<float> innerLuma,
        ReadOnlySpan<float> innerCb,
        ReadOnlySpan<float> innerCr,
        Span<float> outerLuma,
        Span<float> outerCb,
        Span<float> outerCr,
        float rx,
        float ry,
        float rw,
        float rh)
    {
        const int n10 = 10;
        for (int y = 0; y < n10; y++)
        {
            float v = ry + (y + 0.5f) / n10 * rh;
            for (int x = 0; x < n10; x++)
            {
                float u = rx + (x + 0.5f) / n10 * rw;
                int idx = y * n10 + x;
                outerLuma[idx] = SampleBilinearByte(outer.Luma32, N32, N32, u, v);
                outerCb[idx] = SampleBilinearFloat(outer.Cb16, N16, N16, u, v);
                outerCr[idx] = SampleBilinearFloat(outer.Cr16, N16, N16, u, v);
            }
        }
        float ncc = ComputeUnweightedNcc(outerLuma, innerLuma);
        if (ncc < 0.45f) return 0f;
        float chromaSum = 0f;
        for (int i = 0; i < n10 * n10; i++)
            chromaSum += MathF.Abs(outerCb[i] - innerCb[i]) + MathF.Abs(outerCr[i] - innerCr[i]);
        float chromaSim = Math.Clamp(1f - (chromaSum / (n10 * n10)) / 46f, 0f, 1f);
        float nccTerm = Math.Clamp((ncc - 0.18f) / 0.78f, 0f, 1f);
        return 0.58f * nccTerm + 0.36f * chromaSim;
    }

    private static float ComputeWeightedNcc(float[] a, float[] b, float[] w)
    {
        float wSum = 0f, meanA = 0f, meanB = 0f;
        for (int i = 0; i < a.Length; i++)
        {
            float wi = w[i];
            wSum += wi;
            meanA += wi * a[i];
            meanB += wi * b[i];
        }
        if (wSum <= 1e-4f) return 0f;
        meanA /= wSum;
        meanB /= wSum;

        float varA = 0f, varB = 0f, cov = 0f;
        for (int i = 0; i < a.Length; i++)
        {
            float wi = w[i];
            float da = a[i] - meanA;
            float db = b[i] - meanB;
            varA += wi * da * da;
            varB += wi * db * db;
            cov += wi * da * db;
        }
        float denom = MathF.Sqrt(varA * varB);
        return denom > 1e-4f ? Math.Clamp(cov / denom, -1f, 1f) : 0f;
    }

    private static float ComputeUnweightedNcc(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int n = a.Length;
        float meanA = 0f, meanB = 0f;
        for (int i = 0; i < n; i++) { meanA += a[i]; meanB += b[i]; }
        meanA /= n; meanB /= n;
        float varA = 0f, varB = 0f, cov = 0f;
        for (int i = 0; i < n; i++)
        {
            float da = a[i] - meanA;
            float db = b[i] - meanB;
            varA += da * da;
            varB += db * db;
            cov += da * db;
        }
        float denom = MathF.Sqrt(varA * varB);
        return denom > 1e-4f ? Math.Clamp(cov / denom, -1f, 1f) : 0f;
    }

    private static float ComputeWeightedChromaDist(float[] cbA, float[] crA, float[] cbB, float[] crB, float[] w)
    {
        float wSum = 0f, dist = 0f;
        for (int i = 0; i < cbA.Length; i++)
        {
            float wi = w[i];
            wSum += wi;
            dist += wi * (MathF.Abs(cbA[i] - cbB[i]) + MathF.Abs(crA[i] - crB[i]));
        }
        return wSum > 1e-4f ? dist / wSum : 100f;
    }

    private static float ComputeBigramDice(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return 0f;
        if (a.Length == 1 || b.Length == 1)
            return a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal) ? 0.6f : 0f;

        var counts = new Dictionary<int, int>();
        for (int i = 0; i < a.Length - 1; i++)
        {
            int key = (a[i] << 16) | a[i + 1];
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }
        int overlap = 0;
        for (int i = 0; i < b.Length - 1; i++)
        {
            int key = (b[i] << 16) | b[i + 1];
            if (counts.TryGetValue(key, out int rem) && rem > 0)
            {
                overlap++;
                counts[key] = rem - 1;
            }
        }
        return (2f * overlap) / ((a.Length - 1) + (b.Length - 1));
    }

    private static float[] BuildBadgeMaskWeights()
    {
        var w = new float[N16 * N16];
        for (int y = 0; y < N16; y++)
        {
            for (int x = 0; x < N16; x++)
            {
                float weight = 1.0f;
                // Outer 1-cell border (rounded corners / subtle frame edge)
                if (x == 0 || y == 0 || x == N16 - 1 || y == N16 - 1) weight = 0.35f;
                // Top-right 4K HDR / ULTRA HD badge zone
                if (y <= 3 && x >= 10) weight = 0.12f;
                // Bottom-left play count badge & gradient scrim
                if (y >= 13 && x <= 5) weight = 0.12f;
                // Bottom-right duration badge & gradient scrim
                if (y >= 13 && x >= 11) weight = 0.12f;
                w[y * N16 + x] = weight;
            }
        }
        return w;
    }

    private static void DetectLetterbox(byte[] bgra, int width, int height,
        out float ux0, out float uy0, out float ux1, out float uy1)
    {
        int maxTrimY = height / 4;
        int maxTrimX = width / 4;
        int top = 0, bottom = height - 1, left = 0, right = width - 1;

        bool IsSolidRow(int y)
        {
            float min = 255f, max = 0f, sum = 0f;
            int step = Math.Max(1, width / 64);
            int count = 0;
            int row = y * width;
            for (int x = 0; x < width; x += step)
            {
                int o = (row + x) * 4;
                float l = 0.114f * bgra[o] + 0.587f * bgra[o + 1] + 0.299f * bgra[o + 2];
                if (l < min) min = l;
                if (l > max) max = l;
                sum += l;
                count++;
            }
            float mean = count > 0 ? sum / count : 128f;
            return (max - min) <= 6f && (mean <= 10f || mean >= 246f);
        }

        bool IsSolidCol(int x)
        {
            float min = 255f, max = 0f, sum = 0f;
            int step = Math.Max(1, height / 64);
            int count = 0;
            for (int y = 0; y < height; y += step)
            {
                int o = (y * width + x) * 4;
                float l = 0.114f * bgra[o] + 0.587f * bgra[o + 1] + 0.299f * bgra[o + 2];
                if (l < min) min = l;
                if (l > max) max = l;
                sum += l;
                count++;
            }
            float mean = count > 0 ? sum / count : 128f;
            return (max - min) <= 6f && (mean <= 10f || mean >= 246f);
        }

        while (top < maxTrimY && IsSolidRow(top)) top++;
        while (bottom > height - 1 - maxTrimY && IsSolidRow(bottom)) bottom--;
        while (left < maxTrimX && IsSolidCol(left)) left++;
        while (right > width - 1 - maxTrimX && IsSolidCol(right)) right--;

        if (top == 0 || bottom == height - 1 || Math.Abs(top - (height - 1 - bottom)) > Math.Max(3, height / 30))
        {
            top = 0;
            bottom = height - 1;
        }
        if (left == 0 || right == width - 1 || Math.Abs(left - (width - 1 - right)) > Math.Max(3, width / 30))
        {
            left = 0;
            right = width - 1;
        }

        ux0 = left / (float)width;
        ux1 = (right + 1) / (float)width;
        uy0 = top / (float)height;
        uy1 = (bottom + 1) / (float)height;
    }

    private static float SampleBilinearByte(byte[] plane, int w, int h, float u, float v)
    {
        float fx = Math.Clamp(u * w - 0.5f, 0f, w - 1.0001f);
        float fy = Math.Clamp(v * h - 0.5f, 0f, h - 1.0001f);
        int x0 = (int)fx, y0 = (int)fy;
        int x1 = Math.Min(x0 + 1, w - 1), y1 = Math.Min(y0 + 1, h - 1);
        float tx = fx - x0, ty = fy - y0;
        float top = plane[y0 * w + x0] * (1f - tx) + plane[y0 * w + x1] * tx;
        float bot = plane[y1 * w + x0] * (1f - tx) + plane[y1 * w + x1] * tx;
        return top * (1f - ty) + bot * ty;
    }

    private static float SampleBilinearFloat(float[] plane, int w, int h, float u, float v)
    {
        float fx = Math.Clamp(u * w - 0.5f, 0f, w - 1.0001f);
        float fy = Math.Clamp(v * h - 0.5f, 0f, h - 1.0001f);
        int x0 = (int)fx, y0 = (int)fy;
        int x1 = Math.Min(x0 + 1, w - 1), y1 = Math.Min(y0 + 1, h - 1);
        float tx = fx - x0, ty = fy - y0;
        float top = plane[y0 * w + x0] * (1f - tx) + plane[y0 * w + x1] * tx;
        float bot = plane[y1 * w + x0] * (1f - tx) + plane[y1 * w + x1] * tx;
        return top * (1f - ty) + bot * ty;
    }

    private static void SampleBilinearBgra(byte[] bgra, int w, int h, float u, float v,
        out float r, out float g, out float b, out float a)
    {
        float fx = Math.Clamp(u * w - 0.5f, 0f, w - 1.0001f);
        float fy = Math.Clamp(v * h - 0.5f, 0f, h - 1.0001f);
        int x0 = (int)fx, y0 = (int)fy;
        int x1 = Math.Min(x0 + 1, w - 1), y1 = Math.Min(y0 + 1, h - 1);
        float tx = fx - x0, ty = fy - y0;
        float w00 = (1f - tx) * (1f - ty);
        float w10 = tx * (1f - ty);
        float w01 = (1f - tx) * ty;
        float w11 = tx * ty;
        int i00 = (y0 * w + x0) * 4;
        int i10 = (y0 * w + x1) * 4;
        int i01 = (y1 * w + x0) * 4;
        int i11 = (y1 * w + x1) * 4;
        b = bgra[i00] * w00 + bgra[i10] * w10 + bgra[i01] * w01 + bgra[i11] * w11;
        g = bgra[i00 + 1] * w00 + bgra[i10 + 1] * w10 + bgra[i01 + 1] * w01 + bgra[i11 + 1] * w11;
        r = bgra[i00 + 2] * w00 + bgra[i10 + 2] * w10 + bgra[i01 + 2] * w01 + bgra[i11 + 2] * w11;
        a = bgra[i00 + 3] * w00 + bgra[i10 + 3] * w10 + bgra[i01 + 3] * w01 + bgra[i11 + 3] * w11;
    }
}
