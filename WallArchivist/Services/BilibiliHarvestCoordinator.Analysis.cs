using System.Collections.Concurrent;
using WallArchivist.Classification;

namespace WallArchivist.Services;

internal sealed partial class BilibiliHarvestCoordinator
{
    private static BilibiliHarvestItem CreateIgnoredHarvestItem(BilibiliVideoItem video)
    {
        string rawTitle = video.Title ?? "";
        return new BilibiliHarvestItem
        {
            Key = !string.IsNullOrWhiteSpace(video.Bvid) ? video.Bvid : $"av{video.Aid}",
            Video = video,
            SourceClassification = BilibiliVideoClassification.IgnoredNonWallpaper,
            Bucket = BilibiliHarvestBucket.IgnoredNonWallpaper,
            CleanedTitle = new BilibiliCleanedTitle(rawTitle, rawTitle, [], []),
            StatusNote = UiText.Get("普通非壁纸视频，已自动忽略且永不清理")
        };
    }

    private static DirectWorkshopIdExtraction MergeAiDirectIds(
        DirectWorkshopIdExtraction extracted,
        BilibiliAiHarvestEntry? aiHint)
    {
        if (aiHint is not { WorkshopIds.Length: > 0 })
            return extracted;
        var mergedExplicit = extracted.ExplicitIds.Concat(aiHint.WorkshopIds).Distinct().ToArray();
        return new DirectWorkshopIdExtraction(mergedExplicit, extracted.ContextualBareIds, HasExplicitId: true);
    }

    private static BilibiliFakeShareAssessment MergeAiFakeShare(
        BilibiliFakeShareAssessment detected,
        BilibiliAiHarvestEntry? aiHint)
    {
        if (aiHint is null || (!aiHint.IsFakeShare && aiHint.CloudLinks.Length == 0))
            return detected;
        var mergedLinks = detected.CloudLinks.Concat(aiHint.CloudLinks).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var mergedKws = detected.MatchedKeywords.ToList();
        if (aiHint.IsFakeShare && mergedKws.Count == 0 && mergedLinks.Length == 0)
            mergedKws.Add(UiText.Get("AI 标记为第三方来源"));
        return new BilibiliFakeShareAssessment(
            HasCloudBait: true,
            CloudLinks: mergedLinks,
            MatchedKeywords: mergedKws.ToArray(),
            Reason: detected.Reason ?? UiText.Get("AI 检测到网盘引流或非创意工坊分享"));
    }

    internal static bool IsObviousQuarkFarmTemplate(BilibiliVideoItem video)
    {
        ArgumentNullException.ThrowIfNull(video);
        string desc = video.Description ?? "";
        if (!desc.Contains("pan.quark.cn", StringComparison.OrdinalIgnoreCase))
            return false;
        bool hasFarmPhrase = desc.Contains("夸夸", StringComparison.Ordinal)
            || desc.Contains("原图来源：", StringComparison.Ordinal)
            || desc.Contains("原图来源:", StringComparison.Ordinal);
        if (!hasFarmPhrase)
            return false;

        string owner = (video.OwnerName ?? "").Trim();
        bool isKnownFarmAccount = owner is "每日动态壁纸推荐" or "热门动态壁纸推荐" or "热门动态壁纸" or "每日动态壁纸";
        return isKnownFarmAccount || (video.DurationSeconds is > 0 and <= 25);
    }

    internal static bool ShouldFetchVideoDetail(
        BilibiliVideoItem video,
        DirectWorkshopIdExtraction directIds,
        BilibiliFakeShareAssessment fakeAssessment,
        BilibiliHarvestOptions options)
    {
        if (!options.FetchDetailsAndPinnedComments || string.IsNullOrWhiteSpace(video.Bvid))
            return false;
        if (directIds.HasExplicitId)
            return false;

        int descLen = (video.Description ?? "").Trim().Length;
        if (video.SourceKind == BilibiliSourceKind.WatchLater && descLen >= 240)
            return true;
        if (fakeAssessment.HasCloudBait && fakeAssessment.CloudLinks.Length > 0 && directIds.AllIds.Length == 0)
            return false;
        if (video.SourceKind == BilibiliSourceKind.WatchLater)
            return descLen < 20;
        return true;
    }

    internal static bool IsHighConfidenceFakeShare(
        BilibiliVideoItem video,
        BilibiliFakeShareAssessment fakeAssessment)
    {
        ArgumentNullException.ThrowIfNull(video);
        ArgumentNullException.ThrowIfNull(fakeAssessment);
        if (IsObviousQuarkFarmTemplate(video))
            return true;
        return fakeAssessment.HasCloudBait && fakeAssessment.CloudLinks.Length > 0;
    }

    internal static bool ShouldSkipVisualScoringForFakeShare(
        BilibiliVideoItem video,
        BilibiliFakeShareAssessment fakeAssessment,
        string? primaryQuery,
        string? normalizedTitle,
        string? activeQueryTerm,
        IReadOnlyList<WorkshopRemoteItem> candidates,
        string? bilibiliOwnerName = null,
        IReadOnlyList<string>? creatorHints = null,
        Func<ulong, string?>? getCreatorName = null)
    {
        if (!IsHighConfidenceFakeShare(video, fakeAssessment))
            return false;
        if (candidates.Count == 0)
            return true;

        for (int i = 0; i < candidates.Count; i++)
        {
            var cand = candidates[i];
            if ((bilibiliOwnerName is not null || creatorHints is { Count: > 0 })
                && ScreenshotVisualScorer.MatchesCreatorAttribution(cand, bilibiliOwnerName, creatorHints, getCreatorName))
            {
                return false;
            }
            float titleSim = ScreenshotVisualScorer.ComputeBestTitleSimilarity(
                primaryQuery, normalizedTitle, activeQueryTerm, cand.Title);
            if (titleSim >= FakeShareVisualSkipTitleThreshold)
                return false;
        }
        return true;
    }

    internal static IReadOnlyList<WorkshopRemoteItem> SelectCandidatesForVisualScoring(
        IReadOnlyList<WorkshopRemoteItem> collected,
        IReadOnlyDictionary<ulong, CoverFeatureProfile> alreadyLoadedIds,
        string? primaryQuery,
        string? normalizedTitle,
        string? activeQueryTerm,
        string? bilibiliOwnerName,
        IReadOnlyList<string>? creatorHints,
        Func<ulong, string?>? getCreatorName,
        int maxVisualCandidates = MaxVisualCandidatesPerVideo,
        int alreadyScoredCount = 0,
        int maxTotalVisualBudget = MaxTotalVisualDownloadsPerVideo,
        IReadOnlySet<ulong>? skipIds = null)
    {
        if (collected.Count == 0 || maxVisualCandidates <= 0)
            return [];
        int remainingBudget = Math.Max(0, maxTotalVisualBudget - alreadyScoredCount);
        if (remainingBudget == 0)
            return [];

        var ranked = new List<(WorkshopRemoteItem Item, float Score, int Index)>(collected.Count);
        for (int i = 0; i < collected.Count; i++)
        {
            var cand = collected[i];
            if (alreadyLoadedIds.ContainsKey(cand.Id))
                continue;
            if (skipIds is not null && skipIds.Contains(cand.Id))
                continue;

            float titleSim = ScreenshotVisualScorer.ComputeBestTitleSimilarity(
                primaryQuery, normalizedTitle, activeQueryTerm, cand.Title);
            bool creatorMatched = (bilibiliOwnerName is not null || creatorHints is { Count: > 0 })
                && ScreenshotVisualScorer.MatchesCreatorAttribution(cand, bilibiliOwnerName, creatorHints, getCreatorName);
            float rankBonus = 0.05f * MathF.Max(0f, 1f - i / 10f);
            float score = titleSim + (creatorMatched ? 0.35f : 0f) + rankBonus;
            ranked.Add((cand, score, i));
        }

        if (ranked.Count == 0)
            return [];

        ranked.Sort((a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            if (cmp != 0) return cmp;
            cmp = b.Item.Subscriptions.CompareTo(a.Item.Subscriptions);
            if (cmp != 0) return cmp;
            return a.Index.CompareTo(b.Index);
        });

        int pickLimit = Math.Min(Math.Min(maxVisualCandidates, remainingBudget), ranked.Count);
        var selected = new List<WorkshopRemoteItem>(pickLimit);
        for (int i = 0; i < pickLimit; i++)
            selected.Add(ranked[i].Item);
        return selected;
    }

    internal static bool ShouldFetchPinnedComment(
        BilibiliVideoItem video,
        DirectWorkshopIdExtraction directIds,
        BilibiliHarvestOptions options,
        bool isReplyRateLimited = false)
    {
        if (isReplyRateLimited || !options.FetchDetailsAndPinnedComments || video.Aid <= 0 || !string.IsNullOrWhiteSpace(video.PinnedComment))
            return false;
        if (directIds.HasExplicitId)
            return false;
        if (IsObviousQuarkFarmTemplate(video))
            return false;
        return true;
    }

    private static bool IsShortCleanTitle(string cleanedQuery)
    {
        string s = (cleanedQuery ?? "").Trim();
        return s.Length is >= 2 and <= 14
            && s.IndexOfAny([' ', '\t', '-', '_', '/', '|', '·', '—']) < 0;
    }

    private async Task<BilibiliHarvestItem> AnalyzeSingleVideoAsync(
        BilibiliVideoItem initialVideo,
        BilibiliAiHarvestEntry? aiHint,
        BilibiliHarvestOptions options,
        CancellationToken ct,
        PreclassifiedVideo? preclassified = null)
    {
        var item = new BilibiliHarvestItem
        {
            Key = !string.IsNullOrWhiteSpace(initialVideo.Bvid) ? initialVideo.Bvid : $"av{initialVideo.Aid}",
            Video = initialVideo
        };

        int timedOutSteps = 0;
        void RecordStepTimeout() => Interlocked.Increment(ref timedOutSteps);

        try
        {
            var prelimClass = aiHint is not null
                ? BilibiliVideoClassification.GenuineSingleWallpaper
                : (preclassified?.PrelimClass ?? BilibiliHarvestMatcher.ClassifyVideoSource(initialVideo));

            if (prelimClass == BilibiliVideoClassification.IgnoredNonWallpaper)
                return CreateIgnoredHarvestItem(initialVideo);

            var enriched = initialVideo;
            var directIds = MergeAiDirectIds(
                preclassified?.InitialDirectIds ?? BilibiliHarvestMatcher.ExtractDirectWorkshopIds(enriched),
                aiHint);
            item.DirectIds = directIds;

            var fakeAssessment = MergeAiFakeShare(
                preclassified?.InitialFake ?? BilibiliHarvestMatcher.DetectFakeOrCloudShare(enriched),
                aiHint);
            item.FakeShare = fakeAssessment;

            bool detailFetchedInStage0 = false;
            if (options.FetchDetailsAndPinnedComments
                && !directIds.HasExplicitId
                && enriched.SourceKind == BilibiliSourceKind.WatchLater
                && !string.IsNullOrWhiteSpace(enriched.Bvid)
                && (enriched.Description ?? "").Trim().Length >= 240)
            {
                detailFetchedInStage0 = true;
                try
                {
                    using var detailCts = CreateStepTimeoutCts(ct);
                    var detail = await _biliClient.GetVideoDetailAsync(enriched.Bvid, detailCts.Token);
                    if (detail is not null)
                    {
                        enriched = MergeVideoDetail(enriched, detail);
                        item.Video = enriched;
                        directIds = MergeAiDirectIds(BilibiliHarvestMatcher.ExtractDirectWorkshopIds(enriched), aiHint);
                        item.DirectIds = directIds;
                        fakeAssessment = MergeAiFakeShare(BilibiliHarvestMatcher.DetectFakeOrCloudShare(enriched), aiHint);
                        item.FakeShare = fakeAssessment;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
                {
                    RecordStepTimeout();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Truncated detail pre-fetch skipped for {enriched.Bvid}: {ex.GetType().Name}");
                }
            }

            var finalClass = aiHint is not null
                ? (BilibiliHarvestMatcher.ClassifyVideoSource(enriched) == BilibiliVideoClassification.SuspectedCompilation && directIds.ExplicitIds.Length < 2
                    ? BilibiliVideoClassification.SuspectedCompilation
                    : BilibiliVideoClassification.GenuineSingleWallpaper)
                : (detailFetchedInStage0 ? BilibiliHarvestMatcher.ClassifyVideoSource(enriched) : prelimClass);
            if (finalClass == BilibiliVideoClassification.IgnoredNonWallpaper && preclassified is not null)
                finalClass = prelimClass;
            item.SourceClassification = finalClass;
            if (finalClass == BilibiliVideoClassification.SuspectedCompilation)
                item.ParsedCompilationItems = BilibiliHarvestMatcher.ParseCompilationItemList(enriched.Description, enriched.PinnedComment);

            var cleaned = BilibiliTitleCleaner.Clean(enriched.Title);
            item.CleanedTitle = cleaned;

            var creatorHints = BilibiliHarvestMatcher.ExtractCreatorHints(enriched.Description, enriched.PinnedComment);
            var searchHints = BilibiliHarvestMatcher.ExtractWorkshopSearchHints(enriched.Description, enriched.PinnedComment);

            var collected = new List<WorkshopRemoteItem>();
            var collectedIds = new HashSet<ulong>();
            var explicitResolvedIds = new HashSet<ulong>();
            var trustedDirectIds = new HashSet<ulong>();
            var aiProvidedIds = new HashSet<ulong>();
            var contextualBarePromotedIds = new HashSet<ulong>();
            var aiHintIdSet = aiHint is { WorkshopIds.Length: > 0 } ? new HashSet<ulong>(aiHint.WorkshopIds) : null;
            var directResolvedExplicitItems = new List<WorkshopRemoteItem>();
            var triedQueries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queriedDirectIds = new HashSet<ulong>();

            DecodedImageBuffer? decodedCover = null;
            CoverFeatureProfile? coverFeature = null;
            bool coverLoadAttempted = false;

            async Task EnsureCoverFeatureLoadedAsync()
            {
                if (coverLoadAttempted) return;
                coverLoadAttempted = true;
                coverFeature = await LoadBiliCoverFeatureAsync(item, allowNetworkFetch: true, ct, RecordStepTimeout);
            }

            CandidateRankingOutcome ranking = new([], null, ScreenshotMatchConfidence.None, null);
            var candFeatures = new Dictionary<ulong, CoverFeatureProfile>();
            var attemptedVisualIds = new HashSet<ulong>();
            var baseTitleAnalysis = ScreenshotTitleCleaner.Analyze(cleaned.CleanedQuery);
            int visualDownloadsUsed = 0;

            string? ResolveCreatorName(ulong ownerSteamId) =>
                ownerSteamId == 0
                    ? null
                    : (_workshopGateway.GetCachedAuthorName(ownerSteamId)
                       ?? (SteamWorkshopCatalog.TryGetCachedAuthorName(ownerSteamId, out var cached) ? cached : null));

            void HydrateCachedCandidateFeatures(IReadOnlyList<WorkshopRemoteItem> pool)
            {
                for (int i = 0; i < pool.Count; i++)
                {
                    var cand = pool[i];
                    if (candFeatures.ContainsKey(cand.Id)) continue;
                    string featureKey = new CoverFeatureCacheKey(cand.Id, cand.UpdatedUnix).ToCacheString();
                    if (_coverFeatureCache.TryGet(featureKey, out var cachedProf) && cachedProf is not null)
                        candFeatures[cand.Id] = cachedProf;
                }
            }

            async Task ReRankAsync(
                bool requireVisualScoring,
                string? activeQueryTerm = null,
                int maxCandidatesThisPass = MaxVisualCandidatesPerPass,
                IReadOnlyList<WorkshopRemoteItem>? scoringPoolOverride = null)
            {
                if (collected.Count == 0) return;
                bool effectiveVisual = requireVisualScoring;
                if (effectiveVisual && ShouldSkipVisualScoringForFakeShare(
                        enriched, fakeAssessment, cleaned.CleanedQuery, baseTitleAnalysis.NormalizedText,
                        activeQueryTerm, collected, enriched.OwnerName, creatorHints, ResolveCreatorName))
                {
                    effectiveVisual = false;
                }

                if (effectiveVisual)
                {
                    var scoringPool = scoringPoolOverride ?? collected;
                    HydrateCachedCandidateFeatures(collected);

                    var toScore = SelectCandidatesForVisualScoring(
                        scoringPool, candFeatures, cleaned.CleanedQuery, baseTitleAnalysis.NormalizedText,
                        activeQueryTerm, enriched.OwnerName, creatorHints, ResolveCreatorName,
                        maxCandidatesThisPass, visualDownloadsUsed, MaxTotalVisualDownloadsPerVideo,
                        skipIds: attemptedVisualIds);

                    if (toScore.Count > 0 || coverFeature is null)
                    {
                        await EnsureCoverFeatureLoadedAsync();
                        if (coverFeature is not null && toScore.Count > 0)
                        {
                            int networkCost = 0;
                            for (int i = 0; i < toScore.Count; i++)
                            {
                                ulong cid = toScore[i].Id;
                                attemptedVisualIds.Add(cid);
                                if (!TryGetCachedPreviewBytes(cid, out var cachedBytes) || cachedBytes is not { Length: > 0 })
                                    networkCost++;
                            }
                            visualDownloadsUsed += networkCost;
                            var loaded = await LoadCandidateFeaturesParallelAsync(coverFeature, toScore, ct, RecordStepTimeout);
                            foreach (var (id, prof) in loaded) candFeatures[id] = prof;
                        }
                    }
                }
                var evidence = effectiveVisual && coverFeature is not null
                    ? ComputeCoverEvidence(coverFeature, candFeatures, enriched.CoverUrl)
                    : new Dictionary<ulong, CoverMatchEvidence>();
                ranking = ScreenshotVisualScorer.RankCandidatesWithEvidence(
                    baseTitleAnalysis, collected, evidence, explicitResolvedIds,
                    bilibiliOwnerName: enriched.OwnerName, creatorHints: creatorHints, getCreatorName: ResolveCreatorName);
            }

            async Task EnsureTopRetainedCandidatesScoredAsync()
            {
                if (directResolvedExplicitItems.Count > 0 || ranking.Candidates.Count == 0)
                    return;
                if (ShouldSkipVisualScoringForFakeShare(
                        enriched, fakeAssessment, cleaned.CleanedQuery, baseTitleAnalysis.NormalizedText,
                        null, collected, enriched.OwnerName, creatorHints, ResolveCreatorName))
                {
                    return;
                }

                int requestedCap = options.MaxCandidatesPerVideo <= 0
                    ? MaxRetainedCandidatesPerVideo
                    : Math.Clamp(options.MaxCandidatesPerVideo, 3, MaxRetainedCandidatesPerVideo);
                int topCount = Math.Min(requestedCap, ranking.Candidates.Count);
                List<WorkshopRemoteItem>? unscoredTop = null;
                for (int i = 0; i < topCount; i++)
                {
                    var rc = ranking.Candidates[i];
                    if (!rc.VisualScore.HasValue && !attemptedVisualIds.Contains(rc.Item.Id))
                    {
                        unscoredTop ??= new List<WorkshopRemoteItem>(topCount);
                        unscoredTop.Add(rc.Item);
                    }
                }
                if (unscoredTop is { Count: > 0 })
                {
                    await ReRankAsync(
                        requireVisualScoring: true,
                        maxCandidatesThisPass: Math.Max(MaxVisualCandidatesPerVideo, unscoredTop.Count),
                        scoringPoolOverride: unscoredTop);
                }
            }

            float BestVisual() => ranking.Candidates.Count > 0 ? (ranking.Candidates[0].VisualScore ?? 0f) : 0f;
            bool TopAllowsHighConf() => ranking.Candidates.Count > 0 && ranking.Candidates[0].IsHighConfidenceEligible != false;

            void TryPromoteValidatedContextualBareIds(DirectWorkshopIdExtraction extraction)
            {
                if (directResolvedExplicitItems.Count > 0 || extraction.ContextualBareIds.Length == 0 || ranking.Candidates.Count == 0)
                    return;
                var bareSet = new HashSet<ulong>(extraction.ContextualBareIds);
                bool promotedAny = false;
                foreach (var ranked in ranking.Candidates)
                {
                    if (!bareSet.Contains(ranked.Item.Id) || !IsWallpaperEngineItem(ranked.Item)) continue;
                    if (ranked.TitleScore >= ContextualBareIdPromotionThreshold
                        || (ranked.VisualScore ?? 0f) >= ContextualBareIdPromotionThreshold
                        || ranked.IsCreatorMatched)
                    {
                        explicitResolvedIds.Add(ranked.Item.Id);
                        contextualBarePromotedIds.Add(ranked.Item.Id);
                        if (!directResolvedExplicitItems.Any(x => x.Id == ranked.Item.Id))
                            directResolvedExplicitItems.Add(ranked.Item);
                        promotedAny = true;
                    }
                }
                if (promotedAny)
                {
                    var mergedExplicit = item.DirectIds.ExplicitIds.Concat(explicitResolvedIds).Distinct().ToArray();
                    item.DirectIds = new DirectWorkshopIdExtraction(mergedExplicit, item.DirectIds.ContextualBareIds, HasExplicitId: true);
                    item.MatchedTier = BilibiliMatchTier.Tier1DirectId;
                }
            }

            async Task<bool> ResolveDirectIdsAsync(DirectWorkshopIdExtraction extraction)
            {
                ulong[] pendingIds = extraction.AllIds.Where(id => id > 0 && queriedDirectIds.Add(id)).ToArray();
                ulong[] toLookup = pendingIds.Length > 0 ? pendingIds : extraction.AllIds;
                bool timedOut = false;
                if (toLookup.Length > 0)
                {
                    var foundById = await QueryIdsWithCacheAsync(toLookup, expandCollections: true, ct, onTimeout: () => { timedOut = true; RecordStepTimeout(); });
                    foreach (var w in foundById)
                    {
                        if (collectedIds.Add(w.Id)) collected.Add(w);
                        if (IsExplicitMatchOrCollectionChild(w.Id, extraction.ExplicitIds))
                        {
                            explicitResolvedIds.Add(w.Id);
                            bool fromAiHint = aiHintIdSet is not null && IsExplicitMatchOrCollectionChild(w.Id, aiHint!.WorkshopIds);
                            if (fromAiHint) aiProvidedIds.Add(w.Id);
                            else trustedDirectIds.Add(w.Id);
                            if (!directResolvedExplicitItems.Any(x => x.Id == w.Id))
                                directResolvedExplicitItems.Add(w);
                        }
                    }
                    if (explicitResolvedIds.Any(id => !item.DirectIds.ExplicitIds.Contains(id)))
                    {
                        var mergedExplicit = item.DirectIds.ExplicitIds.Concat(explicitResolvedIds).Distinct().ToArray();
                        item.DirectIds = new DirectWorkshopIdExtraction(mergedExplicit, item.DirectIds.ContextualBareIds, HasExplicitId: true);
                    }
                }

                if (directResolvedExplicitItems.Count > 0)
                {
                    item.MatchedTier = aiHint is { WorkshopIds.Length: > 0 } ? BilibiliMatchTier.AiHint : BilibiliMatchTier.Tier1DirectId;
                    return false;
                }

                if (aiHint is null && !timedOut && extraction.ExplicitIds.Length > 0
                    && !BilibiliHarvestMatcher.HasWallpaperKeywordContext(enriched)
                    && extraction.ExplicitIds.All(id => _nonWallpaperAppIds.ContainsKey(id) || (_idCache.TryGetValue(id, out var cachedItem) && cachedItem is null)))
                {
                    item.SourceClassification = BilibiliVideoClassification.IgnoredNonWallpaper;
                    item.Bucket = BilibiliHarvestBucket.IgnoredNonWallpaper;
                    item.StatusNote = UiText.Get("Steam 创意工坊条目不属于 Wallpaper Engine，已自动忽略");
                    return true;
                }
                return false;
            }

            if (directIds.AllIds.Length > 0)
            {
                bool ignoredAsNonWe = await ResolveDirectIdsAsync(directIds);
                if (ignoredAsNonWe) return item;
            }

            if (directResolvedExplicitItems.Count > 0)
            {
                await ReRankAsync(requireVisualScoring: false);
                return FinalizeHarvestItem(item, finalClass, directResolvedExplicitItems, fakeAssessment,
                    directResolvedExplicitItems.Count > 0
                        ? PruneUncomparedNoiseWhenDirectFound(ranking.Candidates, trustedDirectIds, aiProvidedIds)
                        : ranking.Candidates,
                    options, ref timedOutSteps, trustedDirectIds, aiProvidedIds, contextualBarePromotedIds);
            }

            if (collected.Count > 0)
            {
                await ReRankAsync(requireVisualScoring: true);
                TryPromoteValidatedContextualBareIds(directIds);
                if (directResolvedExplicitItems.Count > 0)
                {
                    await ReRankAsync(requireVisualScoring: false);
                    return FinalizeHarvestItem(item, finalClass, directResolvedExplicitItems, fakeAssessment,
                        directResolvedExplicitItems.Count > 0
                            ? PruneUncomparedNoiseWhenDirectFound(ranking.Candidates, trustedDirectIds, aiProvidedIds)
                            : ranking.Candidates,
                        options, ref timedOutSteps, trustedDirectIds, aiProvidedIds, contextualBarePromotedIds);
                }
            }

            if (finalClass != BilibiliVideoClassification.SuspectedCompilation)
            {
                var stage1Queries = new List<string>(6);
                if (aiHint is { CandidateTitles.Length: > 0 }) stage1Queries.AddRange(aiHint.CandidateTitles);
                if (!string.IsNullOrWhiteSpace(cleaned.CleanedQuery)) stage1Queries.Add(cleaned.CleanedQuery);
                if (creatorHints.Length > 0 && !string.IsNullOrWhiteSpace(cleaned.CleanedQuery))
                    stage1Queries.Add($"{cleaned.FallbackQueries.FirstOrDefault() ?? cleaned.CleanedQuery} {creatorHints[0]}");
                foreach (string sh in searchHints.Take(1)) stage1Queries.Add(sh);
                stage1Queries.AddRange(cleaned.FallbackQueries.Take(1));

                int stage1Executed = 0;
                int maxStage1Queries = (creatorHints.Length > 0 || searchHints.Length > 0) ? 3 : 2;
                foreach (string q in stage1Queries)
                {
                    if (stage1Executed >= maxStage1Queries) break;
                    string term = (q ?? "").Trim();
                    if (term.Length < 2 || !triedQueries.Add(term)) continue;
                    stage1Executed++;

                    var hits = await SearchWithCacheAsync(term, options.Sort, requiredTypeTag: null, options.RatingFilter, ct, RecordStepTimeout);
                    int added = 0;
                    foreach (var w in hits.Take(12))
                    {
                        if (collectedIds.Add(w.Id)) { collected.Add(w); added++; }
                    }

                    if (added > 0)
                    {
                        await ReRankAsync(requireVisualScoring: true, activeQueryTerm: term);
                        if ((TopAllowsHighConf() && BestVisual() >= Tier2EarlyStopVisualThreshold)
                            || BilibiliHarvestMatcher.IsVisualHighConfidence(ranking.Candidates, cleaned.CleanedQuery))
                        {
                            item.MatchedTier = aiHint is { CandidateTitles.Length: > 0 } && aiHint.CandidateTitles.Contains(term, StringComparer.OrdinalIgnoreCase)
                                ? BilibiliMatchTier.AiHint
                                : BilibiliMatchTier.Tier2CleanedTitle;
                            break;
                        }
                    }
                }

                if (item.MatchedTier == BilibiliMatchTier.None && ranking.Candidates.Count > 0)
                    item.MatchedTier = BilibiliMatchTier.Tier2CleanedTitle;

                if (BilibiliHarvestMatcher.IsVisualHighConfidence(ranking.Candidates, cleaned.CleanedQuery))
                    return FinalizeHarvestItem(item, finalClass, directResolvedExplicitItems, fakeAssessment,
                        directResolvedExplicitItems.Count > 0
                            ? PruneUncomparedNoiseWhenDirectFound(ranking.Candidates, trustedDirectIds, aiProvidedIds)
                            : ranking.Candidates,
                        options, ref timedOutSteps, trustedDirectIds, aiProvidedIds, contextualBarePromotedIds);
            }

            bool enrichedChanged = false;
            if (!detailFetchedInStage0 && ShouldFetchVideoDetail(enriched, directIds, fakeAssessment, options))
            {
                try
                {
                    using var detailCts = CreateStepTimeoutCts(ct);
                    var detail = await _biliClient.GetVideoDetailAsync(enriched.Bvid, detailCts.Token);
                    if (detail is not null) { enriched = MergeVideoDetail(enriched, detail); enrichedChanged = true; }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is OperationCanceledException or TimeoutException) { RecordStepTimeout(); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Video detail enrichment skipped for {enriched.Bvid}: {ex.GetType().Name}"); }
            }

            if (enrichedChanged)
            {
                directIds = MergeAiDirectIds(BilibiliHarvestMatcher.ExtractDirectWorkshopIds(enriched), aiHint);
                item.DirectIds = directIds;
            }

            if (ShouldFetchPinnedComment(enriched, directIds, options, isReplyRateLimited: _biliClient.IsReplyRateLimited))
            {
                try
                {
                    using var pinnedCts = CreateReplyTimeoutCts(ct);
                    string? pinned = await _biliClient.GetPinnedCommentTextAsync(enriched.Aid, enriched.OwnerMid, pinnedCts.Token);
                    if (!string.IsNullOrWhiteSpace(pinned)) { enriched = enriched with { PinnedComment = pinned }; enrichedChanged = true; }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is OperationCanceledException or TimeoutException) { RecordStepTimeout(); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Pinned comment fetch skipped for aid={enriched.Aid}: {ex.GetType().Name}"); }
            }

            if (enrichedChanged)
            {
                item.Video = enriched;
                directIds = MergeAiDirectIds(BilibiliHarvestMatcher.ExtractDirectWorkshopIds(enriched), aiHint);
                item.DirectIds = directIds;
                fakeAssessment = MergeAiFakeShare(BilibiliHarvestMatcher.DetectFakeOrCloudShare(enriched), aiHint);
                item.FakeShare = fakeAssessment;

                string[] updatedCreatorHints = BilibiliHarvestMatcher.ExtractCreatorHints(enriched.Description, enriched.PinnedComment);
                bool hasNewCreatorHint = updatedCreatorHints.Length > creatorHints.Length
                    || updatedCreatorHints.Any(h => !creatorHints.Contains(h, StringComparer.OrdinalIgnoreCase));
                creatorHints = updatedCreatorHints;

                string[] updatedSearchHints = BilibiliHarvestMatcher.ExtractWorkshopSearchHints(enriched.Description, enriched.PinnedComment);
                string[] newSearchHints = updatedSearchHints.Where(h => !searchHints.Contains(h, StringComparer.OrdinalIgnoreCase) && !triedQueries.Contains(h)).ToArray();
                searchHints = updatedSearchHints;

                finalClass = aiHint is not null
                    ? (BilibiliHarvestMatcher.ClassifyVideoSource(enriched) == BilibiliVideoClassification.SuspectedCompilation && directIds.ExplicitIds.Length < 2
                        ? BilibiliVideoClassification.SuspectedCompilation
                        : BilibiliVideoClassification.GenuineSingleWallpaper)
                    : BilibiliHarvestMatcher.ClassifyVideoSource(enriched);
                if (finalClass == BilibiliVideoClassification.IgnoredNonWallpaper && preclassified is not null)
                    finalClass = prelimClass;
                item.SourceClassification = finalClass;
                if (finalClass == BilibiliVideoClassification.SuspectedCompilation)
                    item.ParsedCompilationItems = BilibiliHarvestMatcher.ParseCompilationItemList(enriched.Description, enriched.PinnedComment);

                if (finalClass == BilibiliVideoClassification.IgnoredNonWallpaper)
                {
                    item.Bucket = BilibiliHarvestBucket.IgnoredNonWallpaper;
                    item.StatusNote = UiText.Get("普通非壁纸视频，已自动忽略且永不清理");
                    return item;
                }

                if (directIds.AllIds.Length > 0)
                {
                    bool ignoredAsNonWe = await ResolveDirectIdsAsync(directIds);
                    if (ignoredAsNonWe) return item;
                    if (directResolvedExplicitItems.Count > 0)
                    {
                        await ReRankAsync(requireVisualScoring: false);
                        var prunedForDirect = PruneUncomparedNoiseWhenDirectFound(ranking.Candidates, trustedDirectIds, aiProvidedIds);
                        return FinalizeHarvestItem(item, finalClass, directResolvedExplicitItems, fakeAssessment, prunedForDirect, options, ref timedOutSteps, trustedDirectIds, aiProvidedIds, contextualBarePromotedIds);
                    }
                    if (collected.Count > 0)
                    {
                        await ReRankAsync(requireVisualScoring: true);
                        TryPromoteValidatedContextualBareIds(directIds);
                        if (directResolvedExplicitItems.Count > 0)
                        {
                            await ReRankAsync(requireVisualScoring: false);
                            var prunedForDirect = PruneUncomparedNoiseWhenDirectFound(ranking.Candidates, trustedDirectIds, aiProvidedIds);
                            return FinalizeHarvestItem(item, finalClass, directResolvedExplicitItems, fakeAssessment, prunedForDirect, options, ref timedOutSteps, trustedDirectIds, aiProvidedIds, contextualBarePromotedIds);
                        }
                    }
                }

                if (hasNewCreatorHint && finalClass != BilibiliVideoClassification.SuspectedCompilation)
                {
                    if (collected.Count > 0)
                    {
                        await ReRankAsync(requireVisualScoring: true);
                        if (BilibiliHarvestMatcher.IsVisualHighConfidence(ranking.Candidates, cleaned.CleanedQuery))
                            return FinalizeHarvestItem(item, finalClass, directResolvedExplicitItems, fakeAssessment,
                                directResolvedExplicitItems.Count > 0
                                    ? PruneUncomparedNoiseWhenDirectFound(ranking.Candidates, trustedDirectIds, aiProvidedIds)
                                    : ranking.Candidates,
                                options, ref timedOutSteps, trustedDirectIds, aiProvidedIds, contextualBarePromotedIds);
                    }

                    string hintQuery = !string.IsNullOrWhiteSpace(cleaned.CleanedQuery) ? $"{cleaned.CleanedQuery} {creatorHints[0]}" : creatorHints[0];
                    if (triedQueries.Add(hintQuery))
                    {
                        var hits = await SearchWithCacheAsync(hintQuery, options.Sort, requiredTypeTag: null, options.RatingFilter, ct, RecordStepTimeout);
                        int added = 0;
                        foreach (var w in hits.Take(12)) { if (collectedIds.Add(w.Id)) { collected.Add(w); added++; } }
                        if (added > 0)
                        {
                            await ReRankAsync(requireVisualScoring: true, activeQueryTerm: hintQuery);
                            if (item.MatchedTier == BilibiliMatchTier.None) item.MatchedTier = BilibiliMatchTier.Tier2CleanedTitle;
                            if (BilibiliHarvestMatcher.IsVisualHighConfidence(ranking.Candidates, cleaned.CleanedQuery))
                                return FinalizeHarvestItem(item, finalClass, directResolvedExplicitItems, fakeAssessment,
                                    directResolvedExplicitItems.Count > 0
                                        ? PruneUncomparedNoiseWhenDirectFound(ranking.Candidates, trustedDirectIds, aiProvidedIds)
                                        : ranking.Candidates,
                                    options, ref timedOutSteps, trustedDirectIds, aiProvidedIds, contextualBarePromotedIds);
                        }
                    }
                }

                if (newSearchHints.Length > 0 && finalClass != BilibiliVideoClassification.SuspectedCompilation)
                {
                    foreach (string sh in newSearchHints.Take(2))
                    {
                        if (!triedQueries.Add(sh)) continue;
                        var hits = await SearchWithCacheAsync(sh, options.Sort, requiredTypeTag: null, options.RatingFilter, ct, RecordStepTimeout);
                        int added = 0;
                        foreach (var w in hits.Take(12)) { if (collectedIds.Add(w.Id)) { collected.Add(w); added++; } }
                        if (added > 0)
                        {
                            await ReRankAsync(requireVisualScoring: true, activeQueryTerm: sh);
                            if (item.MatchedTier == BilibiliMatchTier.None) item.MatchedTier = BilibiliMatchTier.Tier2CleanedTitle;
                            if (BilibiliHarvestMatcher.IsVisualHighConfidence(ranking.Candidates, cleaned.CleanedQuery))
                                return FinalizeHarvestItem(item, finalClass, directResolvedExplicitItems, fakeAssessment,
                                    directResolvedExplicitItems.Count > 0
                                        ? PruneUncomparedNoiseWhenDirectFound(ranking.Candidates, trustedDirectIds, aiProvidedIds)
                                        : ranking.Candidates,
                                    options, ref timedOutSteps, trustedDirectIds, aiProvidedIds, contextualBarePromotedIds);
                        }
                    }
                }
            }

            bool skipAliasForCloudLowRelevance = IsHighConfidenceFakeShare(enriched, fakeAssessment)
                && ShouldSkipVisualScoringForFakeShare(enriched, fakeAssessment, cleaned.CleanedQuery, baseTitleAnalysis.NormalizedText, null, collected, enriched.OwnerName, creatorHints, ResolveCreatorName);
            bool skipAliasForShortCleanHit = collected.Count > 0 && BestVisual() >= BilibiliHarvestMatcher.NeedsReviewVisualThreshold && IsShortCleanTitle(cleaned.CleanedQuery);

            if (directResolvedExplicitItems.Count == 0 && finalClass != BilibiliVideoClassification.SuspectedCompilation
                && !skipAliasForCloudLowRelevance && !skipAliasForShortCleanHit
                && (!TopAllowsHighConf() || BestVisual() < Tier3SkipVisualThreshold))
            {
                string[] aliasQueries = BilibiliHarvestMatcher.BuildAliasExpandedQueries(
                    enriched.Title, cleaned.CleanedQuery, enriched.Tags, _rules, triedQueries, maxQueries: 2);
                var usedAliases = new List<string>(aliasQueries.Length);
                float beforeAliasBest = BestVisual();
                foreach (string aq in aliasQueries)
                {
                    if (!triedQueries.Add(aq)) continue;
                    usedAliases.Add(aq);
                    var hits = await SearchWithCacheAsync(aq, options.Sort, requiredTypeTag: null, options.RatingFilter, ct, RecordStepTimeout);
                    int added = 0;
                    foreach (var w in hits.Take(12)) { if (collectedIds.Add(w.Id)) { collected.Add(w); added++; } }
                    if (added > 0)
                    {
                        await ReRankAsync(requireVisualScoring: true, activeQueryTerm: aq);
                        if (BestVisual() > beforeAliasBest + 0.03f) item.MatchedTier = BilibiliMatchTier.Tier3AliasRecall;
                        if (BilibiliHarvestMatcher.IsVisualHighConfidence(ranking.Candidates, cleaned.CleanedQuery)) break;
                    }
                }
                item.AliasQueriesUsed = usedAliases.ToArray();
            }

            if (options.EnableCoverOcrFallback && _coverOcrAsync is not null && directResolvedExplicitItems.Count == 0
                && finalClass != BilibiliVideoClassification.SuspectedCompilation && !fakeAssessment.HasCloudBait
                && collected.Count == 0 && BestVisual() < Tier4OcrTriggerMaxVisual)
            {
                decodedCover ??= await DownloadAndDecodeBiliCoverAsync(item, ct, RecordStepTimeout);
                if (decodedCover is not null)
                {
                    string? ocrText = null;
                    bool ocrAcquired = false;
                    try
                    {
                        if (Volatile.Read(ref _disposed) == 0)
                        {
                            await _ocrGate.WaitAsync(ct);
                            ocrAcquired = true;
                            using var ocrCts = CreateStepTimeoutCts(ct);
                            ocrText = await _coverOcrAsync(decodedCover, ocrCts.Token);
                        }
                    }
                    catch (ObjectDisposedException) { ct.ThrowIfCancellationRequested(); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex) when (ex is OperationCanceledException or TimeoutException) { RecordStepTimeout(); }
                    catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Cover OCR skipped for {item.Key}: {ex.GetType().Name}"); }
                    finally
                    {
                        if (ocrAcquired) { try { _ocrGate.Release(); } catch (ObjectDisposedException) { } }
                    }

                    if (!string.IsNullOrWhiteSpace(ocrText))
                    {
                        item.CoverOcrText = ocrText.Trim();
                        float beforeOcrBest = BestVisual();
                        bool addedAny = false;
                        var ocrIds = BilibiliHarvestMatcher.ExtractDirectWorkshopIdsFromTexts(ocrText);
                        if (ocrIds.AllIds.Length > 0)
                        {
                            var found = await QueryIdsWithCacheAsync(ocrIds.AllIds, expandCollections: true, ct, RecordStepTimeout);
                            var ocrExplicitResolved = new List<ulong>();
                            foreach (var w in found)
                            {
                                if (collectedIds.Add(w.Id)) { collected.Add(w); addedAny = true; }
                                if (IsExplicitMatchOrCollectionChild(w.Id, ocrIds.ExplicitIds))
                                {
                                    explicitResolvedIds.Add(w.Id);
                                    trustedDirectIds.Add(w.Id);
                                    ocrExplicitResolved.Add(w.Id);
                                    if (!directResolvedExplicitItems.Any(x => x.Id == w.Id))
                                        directResolvedExplicitItems.Add(w);
                                }
                            }
                            if (ocrExplicitResolved.Count > 0)
                            {
                                var mergedExplicit = item.DirectIds.ExplicitIds.Concat(ocrExplicitResolved).Distinct().ToArray();
                                item.DirectIds = new DirectWorkshopIdExtraction(mergedExplicit, item.DirectIds.ContextualBareIds, HasExplicitId: true);
                            }
                        }

                        if (directResolvedExplicitItems.Count == 0)
                        {
                            var ocrCleaned = BilibiliTitleCleaner.Clean(ocrText);
                            if (ocrCleaned.CleanedQuery.Length >= 2 && triedQueries.Add(ocrCleaned.CleanedQuery))
                            {
                                var hits = await SearchWithCacheAsync(ocrCleaned.CleanedQuery, options.Sort, requiredTypeTag: null, options.RatingFilter, ct, RecordStepTimeout);
                                foreach (var w in hits.Take(12)) { if (collectedIds.Add(w.Id)) { collected.Add(w); addedAny = true; } }
                            }
                        }

                        if (addedAny)
                        {
                            await ReRankAsync(requireVisualScoring: directResolvedExplicitItems.Count == 0);
                            if (directResolvedExplicitItems.Count > 0 || BestVisual() > beforeOcrBest + 0.03f)
                                item.MatchedTier = BilibiliMatchTier.Tier4CoverOcr;
                        }
                    }
                }
            }

            await EnsureTopRetainedCandidatesScoredAsync();

            return FinalizeHarvestItem(item, finalClass, directResolvedExplicitItems, fakeAssessment,
                directResolvedExplicitItems.Count > 0
                    ? PruneUncomparedNoiseWhenDirectFound(ranking.Candidates, trustedDirectIds, aiProvidedIds)
                    : ranking.Candidates,
                options, ref timedOutSteps, trustedDirectIds, aiProvidedIds, contextualBarePromotedIds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            item.ErrorMessage = UiText.Get("网络请求超时");
            item.Bucket = BilibiliHarvestBucket.Unmatched;
            item.StatusNote = UiText.Get("部分网络请求超时，已跳过继续扫描");
            item.ShouldSubscribe = false;
            item.ShouldCleanup = false;
            return item;
        }
        catch (Exception ex)
        {
            item.ErrorMessage = ex.Message;
            item.Bucket = BilibiliHarvestBucket.Unmatched;
            item.StatusNote = UiText.Format($"分析时出错：{ex.Message}");
            item.ShouldSubscribe = false;
            item.ShouldCleanup = false;
            return item;
        }
    }

    private static IReadOnlyList<RankedCandidateResult> PruneUncomparedNoiseWhenDirectFound(
        IReadOnlyList<RankedCandidateResult> candidates,
        IReadOnlySet<ulong> trustedDirectIds,
        IReadOnlySet<ulong> aiProvidedIds)
    {
        if (candidates.Count <= 1) return candidates;
        var filtered = new List<RankedCandidateResult>(candidates.Count);
        for (int i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            if (c.IsExactIdMatch
                || trustedDirectIds.Contains(c.Item.Id)
                || aiProvidedIds.Contains(c.Item.Id)
                || (c.VisualScore.HasValue && c.VisualScore.Value >= 0.45f))
            {
                filtered.Add(c);
            }
        }
        return filtered.Count > 0 ? filtered : candidates;
    }

    private static BilibiliVideoItem MergeVideoDetail(BilibiliVideoItem source, BilibiliVideoDetail detail) =>
        source with
        {
            Aid = detail.Aid > 0 ? detail.Aid : source.Aid,
            Title = !string.IsNullOrWhiteSpace(detail.Title) ? detail.Title : source.Title,
            CoverUrl = !string.IsNullOrWhiteSpace(detail.CoverUrl) ? detail.CoverUrl : source.CoverUrl,
            Description = !string.IsNullOrWhiteSpace(detail.Description) ? detail.Description : source.Description,
            CategoryName = !string.IsNullOrWhiteSpace(detail.CategoryName) ? detail.CategoryName : source.CategoryName,
            OwnerName = !string.IsNullOrWhiteSpace(detail.OwnerName) ? detail.OwnerName : source.OwnerName,
            OwnerMid = detail.OwnerMid > 0 ? detail.OwnerMid : source.OwnerMid,
            DurationSeconds = detail.DurationSeconds > 0 ? detail.DurationSeconds : source.DurationSeconds,
            Tags = detail.Tags.Length > 0 ? detail.Tags : source.Tags
        };

}
