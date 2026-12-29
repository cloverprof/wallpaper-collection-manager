using System.Collections.Concurrent;

namespace WallArchivist.Services;

internal sealed partial class BilibiliHarvestCoordinator
{
    private BilibiliHarvestItem FinalizeHarvestItem(
        BilibiliHarvestItem item,
        BilibiliVideoClassification finalClass,
        IReadOnlyList<WorkshopRemoteItem> directResolvedExplicitItems,
        BilibiliFakeShareAssessment fakeAssessment,
        IReadOnlyList<RankedCandidateResult> rankedCandidates,
        BilibiliHarvestOptions options,
        ref int timedOutSteps,
        IReadOnlySet<ulong>? trustedDirectIds = null,
        IReadOnlySet<ulong>? aiProvidedIds = null,
        IReadOnlySet<ulong>? contextualBarePromotedIds = null)
    {
        int requestedCap = options.MaxCandidatesPerVideo <= 0
            ? MaxRetainedCandidatesPerVideo
            : Math.Clamp(options.MaxCandidatesPerVideo, 3, MaxRetainedCandidatesPerVideo);
        int candidateCap = Math.Max(requestedCap, directResolvedExplicitItems.Count);
        item.Candidates = rankedCandidates.Take(candidateCap).ToArray();
        item.CoverScorerVersion = BilibiliCoverMatcher.MatcherVersion;
        item.CoverCalibrationRevision = BilibiliCoverMatcher.CalibrationRevision;

        item.Bucket = BilibiliHarvestMatcher.ClassifyHarvestBucket(
            finalClass, directResolvedExplicitItems, fakeAssessment, rankedCandidates, IsOwned, item.CleanedTitle.CleanedQuery);

        item.CandidateMatchOrigins = BuildMatchOriginMap(
            item.Candidates, trustedDirectIds, aiProvidedIds, contextualBarePromotedIds,
            isCompilation: item.Bucket == BilibiliHarvestBucket.SuspectedCompilation);

        ApplyDefaultSelections(item, directResolvedExplicitItems);
        if (Volatile.Read(ref timedOutSteps) > 0 && item.Bucket is BilibiliHarvestBucket.Unmatched or BilibiliHarvestBucket.NeedsReview)
        {
            string existingNote = item.StatusNote;
            item.StatusNote = string.IsNullOrWhiteSpace(existingNote)
                ? UiText.Get("部分网络请求超时，已跳过继续扫描")
                : UiText.Format($"{existingNote}（部分网络请求超时）");
        }
        return item;
    }

    private static Dictionary<ulong, CandidateMatchOrigin> BuildMatchOriginMap(
        IReadOnlyList<RankedCandidateResult> candidates,
        IReadOnlySet<ulong>? trustedDirectIds,
        IReadOnlySet<ulong>? aiProvidedIds,
        IReadOnlySet<ulong>? contextualBarePromotedIds,
        bool isCompilation)
    {
        var map = new Dictionary<ulong, CandidateMatchOrigin>(candidates.Count);
        for (int i = 0; i < candidates.Count; i++)
        {
            ulong id = candidates[i].Item.Id;
            CandidateMatchOrigin origin;
            if (trustedDirectIds is not null && trustedDirectIds.Contains(id)) origin = CandidateMatchOrigin.TrustedDirectId;
            else if (aiProvidedIds is not null && aiProvidedIds.Contains(id)) origin = CandidateMatchOrigin.AiProvidedId;
            else if (contextualBarePromotedIds is not null && contextualBarePromotedIds.Contains(id)) origin = CandidateMatchOrigin.ContextualBareId;
            else if (isCompilation) origin = CandidateMatchOrigin.CompilationItem;
            else origin = CandidateMatchOrigin.SearchMatch;
            map[id] = origin;
        }
        return map;
    }

    private void ApplyDefaultSelections(
        BilibiliHarvestItem item,
        IReadOnlyList<WorkshopRemoteItem> directResolvedExplicitItems)
    {
        item.SelectedWorkshopIds.Clear();
        item.ShouldSubscribe = false;
        item.ShouldCleanup = false;
        item.SelectionIntent = CandidateSelectionIntent.Auto;
        item.ManualWorkshopId = null;
        item.IsManualPickFilteredOut = false;
        item.CleanupIntent = CleanupIntent.None;
        item.CleanupUserTouched = false;

        switch (item.Bucket)
        {
            case BilibiliHarvestBucket.HighConfidence:
            {
                if (directResolvedExplicitItems.Count > 0)
                {
                    var ownedIds = new List<ulong>();
                    foreach (var w in directResolvedExplicitItems)
                    {
                        if (IsOwned(w)) { ownedIds.Add(w.Id); continue; }
                        if (_activeFilter.Allows(w)) item.SelectedWorkshopIds.Add(w.Id);
                    }
                    item.AlreadyOwnedWorkshopIds = ownedIds.ToArray();
                    item.ShouldSubscribe = item.SelectedWorkshopIds.Count > 0;
                    bool allDirectAccountedFor = item.SelectedWorkshopIds.Count + ownedIds.Count == directResolvedExplicitItems.Count;
                    item.ShouldCleanup = _activePreferences.AutoCleanupOnSelect
                        && item.CanCleanOnBilibili && !item.CleanedInSession
                        && item.SelectedWorkshopIds.Count > 0 && allDirectAccountedFor;
                    item.CleanupIntent = item.ShouldCleanup ? CleanupIntent.AfterSuccessfulSubscription : CleanupIntent.None;
                    int directCount = directResolvedExplicitItems.Count;
                    int selectedCount = item.SelectedWorkshopIds.Count;
                    int ownedCount = ownedIds.Count;
                    item.StatusNote = directCount > 1
                        ? UiText.Format($"直出 {directCount} 个工坊 ID（待订阅 {selectedCount}，已入库 {ownedCount}）")
                        : UiText.Get("工坊 ID 精确命中（100% 可信）");
                }
                else if (item.Candidates.Count > 0)
                {
                    var top = item.Candidates[0];
                    if (!IsOwned(top.Item) && _activeFilter.Allows(top.Item))
                    {
                        item.SelectedWorkshopIds.Add(top.Item.Id);
                        item.ShouldSubscribe = true;
                        item.ShouldCleanup = _activePreferences.AutoCleanupOnSelect && item.CanCleanOnBilibili && !item.CleanedInSession;
                        item.CleanupIntent = item.ShouldCleanup ? CleanupIntent.AfterSuccessfulSubscription : CleanupIntent.None;
                    }
                    int pct = Math.Clamp((int)MathF.Round((top.VisualScore ?? 0f) * 100f), 0, 100);
                    item.StatusNote = top.IsCreatorMatched
                        ? UiText.Get("作者信息与标题核验命中")
                        : item.MatchedTier == BilibiliMatchTier.Tier3AliasRecall
                            ? UiText.Format($"跨语言别名召回 + 封面视觉 {pct}% 命中")
                            : UiText.Format($"封面视觉 {pct}% 高可信命中");
                }
                break;
            }
            case BilibiliHarvestBucket.AlreadyOwned:
            {
                if (directResolvedExplicitItems.Count > 0)
                {
                    item.AlreadyOwnedWorkshopIds = directResolvedExplicitItems.Select(x => x.Id).ToArray();
                }
                else if (item.Candidates.Count > 0)
                {
                    var ownedHighIds = CollectHighConfidenceOwnedIds(item.Candidates, IsOwned);
                    if (ownedHighIds.Length > 0)
                        item.AlreadyOwnedWorkshopIds = ownedHighIds;
                    else if (IsOwned(item.Candidates[0].Item))
                        item.AlreadyOwnedWorkshopIds = [item.Candidates[0].Item.Id];
                }
                if (_activePreferences.AutoCleanupOnSelect && item.CanCleanOnBilibili && !item.CleanedInSession)
                {
                    item.ShouldCleanup = true;
                    item.CleanupIntent = CleanupIntent.ExplicitRemoval;
                }
                item.StatusNote = UiText.Get("壁纸已在本地库中，无需重复订阅（可按需勾选清理视频）");
                break;
            }
            case BilibiliHarvestBucket.SuspectedFakeCloudOnly:
            {
                string? fakeReason = item.FakeShare.Reason;
                item.StatusNote = fakeReason is not null
                    ? UiText.Format($"仅检测到网盘链接（{fakeReason}），未自动订阅")
                    : UiText.Get("未提供工坊 ID，仅检测到网盘链接，未自动订阅");
                if (_activePreferences.AutoCleanupOnSelect && item.CanCleanOnBilibili && !item.CleanedInSession)
                {
                    item.ShouldCleanup = true;
                    item.CleanupIntent = CleanupIntent.ExplicitRemoval;
                }
                break;
            }
            case BilibiliHarvestBucket.NeedsReview:
                int revPct = item.Candidates.Count > 0 ? Math.Clamp((int)MathF.Round((item.Candidates[0].VisualScore ?? 0f) * 100f), 0, 100) : 0;
                item.StatusNote = item.Candidates.Count > 1
                    ? UiText.Format($"封面相似度 {revPct}%（待人工确认，共 {item.Candidates.Count} 个候选）")
                    : UiText.Format($"封面相似度 {revPct}%（待人工确认）");
                break;
            case BilibiliHarvestBucket.SuspectedCompilation:
            {
                int parsedCount = item.ParsedCompilationItems.Length;
                bool isEmptyCompilation = parsedCount == 0 && item.Candidates.Count == 0;
                if (isEmptyCompilation && _activePreferences.AutoCleanupOnSelect && item.CanCleanOnBilibili && !item.CleanedInSession)
                {
                    item.ShouldCleanup = true;
                    item.CleanupIntent = CleanupIntent.ExplicitRemoval;
                }
                item.StatusNote = parsedCount >= 3
                    ? UiText.Format($"检测到 {parsedCount} 个合集条目（未列出工坊 ID），已默认取消自动清理以防误删")
                    : UiText.Get("疑似多壁纸合集/盘点且未列出多条工坊 ID，已默认取消自动清理以防误删");
                break;
            }
            case BilibiliHarvestBucket.Unmatched:
            {
                string? nonSteamNote = BilibiliHarvestMatcher.DetectExplicitNonSteamPlatformNote(item.Video);
                item.StatusNote = nonSteamNote ?? (item.Candidates.Count > 0
                    ? UiText.Get("候选封面相似度偏低，建议手动改词重搜或导出给 AI 助手")
                    : UiText.Get("创意工坊未找到匹配条目，可手动改词重搜或导出给 AI 助手"));
                if (_activePreferences.AutoCleanupOnSelect && item.CanCleanOnBilibili && !item.CleanedInSession)
                {
                    item.ShouldCleanup = true;
                    item.CleanupIntent = CleanupIntent.ExplicitRemoval;
                }
                break;
            }
            case BilibiliHarvestBucket.IgnoredNonWallpaper:
                item.StatusNote = UiText.Get("普通非壁纸视频，已自动忽略且永不清理");
                break;
        }

        item.ActiveWorkshopId = item.SelectedWorkshopIds.Count > 0
            ? item.SelectedWorkshopIds[0]
            : item.Candidates.FirstOrDefault()?.Item.Id;
    }

    internal static ulong[] CollectHighConfidenceOwnedIds(
        IReadOnlyList<RankedCandidateResult> candidates,
        Func<WorkshopRemoteItem, bool> isOwned)
    {
        if (candidates.Count == 0) return [];
        int limit = Math.Min(5, candidates.Count);
        float bestVisual = 0f;
        for (int i = 0; i < limit; i++)
        {
            if (candidates[i].VisualScore is { } v && v > bestVisual)
                bestVisual = v;
        }
        if (bestVisual < 0.85f) return [];

        List<ulong>? ids = null;
        for (int i = 0; i < limit; i++)
        {
            var c = candidates[i];
            if (isOwned(c.Item)
                && !c.HasTitleConflict
                && c.IsHighConfidenceEligible != false
                && c.VisualScore is >= 0.85f
                && c.VisualScore.Value >= bestVisual - 0.05f)
            {
                ids ??= new List<ulong>(2);
                if (!ids.Contains(c.Item.Id))
                    ids.Add(c.Item.Id);
            }
        }
        return ids is null ? [] : ids.ToArray();
    }

    private async Task<DecodedImageBuffer?> DownloadAndDecodeBiliCoverAsync(
        BilibiliHarvestItem item, CancellationToken ct, Action? onTimeout = null)
    {
        if (string.IsNullOrWhiteSpace(item.Video.CoverUrl)) return null;
        string cacheKey = $"bili:{item.Video.CoverUrl}";
        byte[]? bytes;
        if (!_imageByteCache.TryGet(cacheKey, out bytes))
        {
            try
            {
                using var stepCts = CreateStepTimeoutCts(ct);
                bytes = await _biliClient.DownloadCoverBytesAsync(item.Video.CoverUrl, stepCts.Token);
                if (bytes is { Length: > 0 }) _imageByteCache.Set(cacheKey, bytes);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException) { onTimeout?.Invoke(); return null; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
        }
        if (bytes is not { Length: > 0 }) return null;
        try
        {
            using var decodeCts = CreateStepTimeoutCts(ct);
            return await _workshopGateway.DecodeImageBytesAsync(bytes, decodeCts.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (ex is OperationCanceledException or TimeoutException) onTimeout?.Invoke();
            return null;
        }
    }

    private async Task<CoverFeatureProfile?> ExtractFeatureProfileFromBytesAsync(
        byte[] bytes, CancellationToken ct, Action? onTimeout = null)
    {
        if (bytes is not { Length: > 0 and <= BilibiliCoverFeatures.MaxEncodedImageBytes }) return null;
        CoverFeatureProfile? profile = BilibiliCoverMatcher.ExtractFromImageBytes(bytes);
        if (profile is not null) return profile;
        try
        {
            using var decodeCts = CreateStepTimeoutCts(ct);
            var decoded = await _workshopGateway.DecodeImageBytesAsync(bytes, decodeCts.Token);
            if (decoded is not null) profile = BilibiliCoverMatcher.Extract(decoded.BgraPixels, decoded.Width, decoded.Height);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException) { onTimeout?.Invoke(); return null; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
        return profile;
    }

    private async Task<CoverFeatureProfile?> LoadBiliCoverFeatureAsync(
        BilibiliHarvestItem item, bool allowNetworkFetch, CancellationToken ct, Action? onTimeout = null)
    {
        if (string.IsNullOrWhiteSpace(item.Video.CoverUrl)) return null;
        string cacheKey = $"bili:{item.Video.CoverUrl}";
        if (_coverFeatureCache.TryGet(cacheKey, out var cachedFeature) && cachedFeature is not null) return cachedFeature;
        byte[]? bytes;
        if (!TryGetPreviewFallbackCoverBytes(item.Video.CoverUrl, out bytes) || bytes is not { Length: > 0 })
        {
            if (!allowNetworkFetch) return null;
            try
            {
                bytes = await BilibiliImagePipeline.Shared.RunOnChannelAsync(
                    ImageDownloadChannel.Bilibili,
                    ImageFetchPriority.P3,
                    async slotCt =>
                    {
                        using var stepCts = CreateStepTimeoutCts(slotCt);
                        return await _biliClient.DownloadCoverBytesAsync(item.Video.CoverUrl, stepCts.Token);
                    },
                    ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException) { onTimeout?.Invoke(); return null; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
        }
        if (bytes is not { Length: > 0 }) return null;
        var profile = await ExtractFeatureProfileFromBytesAsync(bytes, ct, onTimeout);
        if (profile is not null)
        {
            // Verify-before-cache: only persist raw bytes to cache AFTER feature extraction/decode succeeds!
            if (bytes.Length <= BilibiliCoverFeatures.MaxEncodedImageBytes)
                _imageByteCache.Set(cacheKey, bytes);
            _coverFeatureCache.Set(cacheKey, profile);
        }
        return profile;
    }

    private Dictionary<ulong, CoverMatchEvidence> ComputeCoverEvidence(
        CoverFeatureProfile? sourceFeature,
        IReadOnlyDictionary<ulong, CoverFeatureProfile> candidateFeatures,
        string? sourceCoverUrl = null)
    {
        if (sourceFeature is null || candidateFeatures.Count == 0) return [];
        byte[]? srcBytes = null;
        if (!string.IsNullOrWhiteSpace(sourceCoverUrl) && BilibiliCoverSemanticVerifier.Enabled && BilibiliCoverSemanticVerifier.IsAvailable)
            TryGetPreviewFallbackCoverBytes(sourceCoverUrl, out srcBytes);

        var evidence = new Dictionary<ulong, CoverMatchEvidence>(candidateFeatures.Count);
        foreach (var (id, candFeature) in candidateFeatures)
        {
            var pixel = BilibiliCoverMatcher.Compare(sourceFeature, candFeature);
            if (srcBytes is { Length: > 0 } && BilibiliCoverSemanticVerifier.ShouldVerify(pixel))
            {
                if (TryGetCachedPreviewBytes(id, out var candBytes) && candBytes is { Length: > 0 })
                {
                    pixel = BilibiliCoverSemanticVerifier.RefineWithSemantic(
                        pixel, srcBytes, candBytes,
                        sourceCacheKey: sourceCoverUrl,
                        candidateCacheKey: $"ws:{id}");
                }
            }
            evidence[id] = pixel;
        }
        return evidence;
    }

    private bool IsExplicitMatchOrCollectionChild(ulong candidateId, IReadOnlyList<ulong> explicitIds)
    {
        for (int i = 0; i < explicitIds.Count; i++)
        {
            ulong eid = explicitIds[i];
            if (eid == candidateId) return true;
            if (_collectionChildrenCache.TryGetValue(eid, out var kids) && kids.Contains(candidateId)) return true;
        }
        return false;
    }

    private async Task<Dictionary<ulong, CoverFeatureProfile>> LoadCachedCandidateFeaturesAsync(
        CoverFeatureProfile? sourceFeature,
        IReadOnlyList<WorkshopRemoteItem> candidates,
        CancellationToken ct)
    {
        var result = new Dictionary<ulong, CoverFeatureProfile>();
        if (sourceFeature is null || candidates.Count == 0) return result;

        for (int i = 0; i < candidates.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var cand = candidates[i];
            if (cand.Id == 0 || result.ContainsKey(cand.Id)) continue;

            string featureKey = new CoverFeatureCacheKey(cand.Id, cand.UpdatedUnix).ToCacheString();
            if (_coverFeatureCache.TryGet(featureKey, out var cached) && cached is not null)
            {
                result[cand.Id] = cached;
                continue;
            }

            if (!TryGetCachedPreviewBytes(cand.Id, out var bytes) || bytes is not { Length: > 0 })
                continue;

            var prof = await ExtractFeatureProfileFromBytesAsync(bytes, ct);
            if (prof is not null)
            {
                _coverFeatureCache.Set(featureKey, prof);
                result[cand.Id] = prof;
            }
        }
        return result;
    }

    private async Task<Dictionary<ulong, CoverFeatureProfile>> LoadCandidateFeaturesParallelAsync(
        CoverFeatureProfile? sourceFeature, IReadOnlyList<WorkshopRemoteItem> candidates,
        CancellationToken ct, Action? onTimeout = null, int maxParallelism = 4)
    {
        var result = new ConcurrentDictionary<ulong, CoverFeatureProfile>();
        if (sourceFeature is null || candidates.Count == 0) return [];

        await Parallel.ForEachAsync(candidates, new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(maxParallelism, 1, 4),
            CancellationToken = ct
        }, async (cand, token) =>
        {
            string featureKey = new CoverFeatureCacheKey(cand.Id, cand.UpdatedUnix).ToCacheString();
            if (_coverFeatureCache.TryGet(featureKey, out var cached) && cached is not null) { result[cand.Id] = cached; return; }
            if (Volatile.Read(ref _disposed) != 0) { token.ThrowIfCancellationRequested(); return; }

            bool acquired = false;
            try { await _previewGate.WaitAsync(token); acquired = true; }
            catch (ObjectDisposedException) { token.ThrowIfCancellationRequested(); return; }
            try
            {
                if (_coverFeatureCache.TryGet(featureKey, out var cached2) && cached2 is not null) { result[cand.Id] = cached2; return; }
                byte[]? bytes;
                bool fetchedFromNetwork = false;
                if ((!_imageByteCache.TryGet($"ws:{cand.Id}", out bytes) || bytes is not { Length: > 0 })
                    && (!_imageByteCache.TryGet($"card:{cand.Id}", out bytes) || bytes is not { Length: > 0 }))
                {
                    if (string.IsNullOrWhiteSpace(cand.PreviewUrl)) return;
                    string resizedUrl = WorkshopSubscriptions.BuildCardPreviewUrl(cand.PreviewUrl, 512);
                    string firstUrl = string.IsNullOrEmpty(resizedUrl) ? cand.PreviewUrl : resizedUrl;
                    bytes = await BilibiliImagePipeline.Shared.RunOnChannelAsync(
                        ImageDownloadChannel.Steam,
                        ImageFetchPriority.P3,
                        async slotCt =>
                        {
                            using var stepCts = CreatePreviewTimeoutCts(slotCt);
                            var b = await _workshopGateway.DownloadPreviewBytesAsync(firstUrl, stepCts.Token);
                            if (b is { Length: > 0 }) return b;
                            // Automatic 512 -> original PreviewUrl fallback during scan too!
                            if (!string.Equals(firstUrl, cand.PreviewUrl, StringComparison.OrdinalIgnoreCase))
                            {
                                using var origCts = CreatePreviewTimeoutCts(slotCt);
                                return await _workshopGateway.DownloadPreviewBytesAsync(cand.PreviewUrl, origCts.Token);
                            }
                            return null;
                        },
                        token);
                    fetchedFromNetwork = bytes is { Length: > 0 };
                }
                if (bytes is not { Length: > 0 }) return;
                var prof = await ExtractFeatureProfileFromBytesAsync(bytes, token, onTimeout);
                if (prof is null && fetchedFromNetwork && !string.IsNullOrWhiteSpace(cand.PreviewUrl))
                {
                    // Resized payload failed decode -> try original PreviewUrl cleanly.
                    byte[]? origBytes = await BilibiliImagePipeline.Shared.RunOnChannelAsync(
                        ImageDownloadChannel.Steam,
                        ImageFetchPriority.P3,
                        async slotCt =>
                        {
                            using var fallbackCts = CreatePreviewTimeoutCts(slotCt);
                            return await _workshopGateway.DownloadPreviewBytesAsync(cand.PreviewUrl, fallbackCts.Token);
                        },
                        token);
                    if (origBytes is { Length: > 0 })
                    {
                        prof = await ExtractFeatureProfileFromBytesAsync(origBytes, token, onTimeout);
                        if (prof is not null) bytes = origBytes;
                    }
                }
                if (prof is not null)
                {
                    // Verify-before-cache: only cache bytes after decode/feature extraction succeeded!
                    if (bytes.Length <= BilibiliCoverFeatures.MaxEncodedImageBytes)
                        _imageByteCache.Set($"ws:{cand.Id}", bytes);
                    _coverFeatureCache.Set(featureKey, prof);
                    result[cand.Id] = prof;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException) { onTimeout?.Invoke(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
            finally
            {
                if (acquired) { try { _previewGate.Release(); } catch (ObjectDisposedException) { } }
            }
        });

        return new Dictionary<ulong, CoverFeatureProfile>(result);
    }
}
