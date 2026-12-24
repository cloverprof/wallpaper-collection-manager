using System.IO;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ViewModels;

internal sealed record CommunityCatalogStatus(
    bool Enabled,
    string VersionLabel,
    string SourceLabel,
    int WorkCount,
    int CharacterCount,
    int SceneryCount,
    int ItemCount,
    int LocalItemHitCount,
    bool HasDownloadedPack);

internal sealed record CommunityOnlineSyncOutcome(
    bool Updated,
    string Version,
    int WorkCount,
    int CharacterCount,
    int SceneryCount,
    int ItemCount,
    int LocalItemHitCount);

internal sealed record CommunityClipboardInspection(
    ClassificationRules Rules,
    CommunitySanitizeResult Report,
    bool RecommendMerge,
    string SourceKindLabel,
    string VersionLabel);

public partial class MainViewModel
{
    internal CommunityCatalogStatus GetCommunityCatalogStatus()
    {
        var stats = CommunityClassification.CountStats(_communityRules);
        var communityItems = _communityRules.Items;
        int localHits = 0;
        if (_communityState.Enabled && communityItems is { Count: > 0 })
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var wp in _wallpapers)
            {
                if (wp.WorkshopId is { Length: > 0 } id && seen.Add(id) && communityItems.ContainsKey(id))
                    localHits++;
            }
        }

        string versionLabel = !string.IsNullOrWhiteSpace(_communityState.InstalledVersion)
            ? _communityState.InstalledVersion!
            : UiText.Get("随包内置底包");
        string sourceLabel = _communityState.Source switch
        {
            "online" => UiText.Get("在线热更"),
            "file" => UiText.Get("本地文件导入"),
            "clipboard" => UiText.Get("剪贴板 / 短码导入"),
            _ => UiText.Get("随包内置")
        };

        return new CommunityCatalogStatus(
            _communityState.Enabled,
            versionLabel,
            sourceLabel,
            stats.Works,
            stats.Characters,
            stats.Scenery,
            stats.Items,
            localHits,
            _hasDownloadedCommunityPack);
    }

    internal async Task SetCommunityCatalogEnabledAsync(bool enabled)
    {
        if (_communityState.Enabled == enabled) return;
        await WithClassificationUpdateAsync(async () =>
        {
            var updatedState = _communityState with { Enabled = enabled };
            await Task.Run(() => _classificationStore.SaveCommunityState(updatedState));
            var reloaded = await Task.Run(_classificationStore.ReadCommunityLayer);
            _communityRules = reloaded.Rules;
            _communityState = reloaded.State;
            _communitySha256 = reloaded.Sha256;
            _hasDownloadedCommunityPack = reloaded.HasDownloadedPack;
            var effective = CommunityClassification.Combine(_communityRules, _personalRules, _communityState);
            await RebuildClassificationAsync(effective, _workshopCache);
            FilterWallpapers();
        });
    }

    internal async Task<CommunityPackManifest?> CheckCommunityUpdateManifestSilentlyAsync(CancellationToken cancellationToken)
    {
        if (!_communityState.Enabled) return null;
        string checkedSha = _communitySha256;
        string? checkedVersion = _communityState.InstalledVersion;
        DateTimeOffset? checkedUpdatedAt = _communityState.UpdatedAt;
        var manifest = await CommunityClassification.CheckManifestOnlyAsync(
            checkedSha, cancellationToken, currentVersion: checkedVersion, currentUpdatedAt: checkedUpdatedAt);
        return _communityState.Enabled && _communitySha256 == checkedSha ? manifest : null;
    }


    internal async Task<CommunityOnlineSyncOutcome> CheckAndUpdateCommunityCatalogAsync(
        bool forceDirect,
        CancellationToken cancellationToken)
    {
        var result = await CommunityClassification.CheckAndDownloadAsync(
            _communitySha256, forceDirect, cancellationToken,
            currentVersion: _communityState.InstalledVersion, currentUpdatedAt: _communityState.UpdatedAt);
        if (result.Updated && result.PackJson is not null)
        {
            await WithClassificationUpdateAsync(async () =>
            {
                var nextState = _communityState with
                {
                    Enabled = true,
                    InstalledVersion = result.Manifest.Version,
                    InstalledRevision = result.Manifest.Revision,
                    UpdatedAt = result.Manifest.UpdatedAt,
                    Sha256 = result.Manifest.Sha256,
                    Source = "online"
                };
                string sha = await Task.Run(() => _classificationStore.SaveCommunityPack(result.PackJson, nextState));
                var parsed = await Task.Run(() => ClassificationRules.Parse(result.PackJson));
                _communityRules = parsed;
                _communityState = nextState with { Sha256 = sha };
                _communitySha256 = sha;
                _hasDownloadedCommunityPack = true;
                var effective = CommunityClassification.Combine(_communityRules, _personalRules, _communityState);
                await RebuildClassificationAsync(effective, _workshopCache);
                ClassificationNotice = null;
                FilterWallpapers();
            });
        }

        var status = GetCommunityCatalogStatus();
        return new CommunityOnlineSyncOutcome(
            result.Updated,
            result.Updated ? result.Manifest.Version : status.VersionLabel,
            status.WorkCount,
            status.CharacterCount,
            status.SceneryCount,
            status.ItemCount,
            status.LocalItemHitCount);
    }

    internal async Task<CommunityClipboardInspection> InspectCommunityFileAsync(string filePath)
    {
        string raw = await Task.Run(() => CommunityClassification.ReadCommunityFileText(filePath));
        var (sanitized, recommendMerge) = await Task.Run(() => CommunityClassification.InspectImport(raw, _communityRules));
        int existingCount = _communityRules.Items?.Count ?? 0;
        int incomingCount = sanitized.Rules.Items?.Count ?? 0;
        if (existingCount > 0 && incomingCount > 0 && incomingCount < existingCount / 2)
            recommendMerge = true;
        return new CommunityClipboardInspection(
            sanitized.Rules, sanitized, recommendMerge,
            UiText.Get("本地社区包"), Path.GetFileName(filePath));
    }

    internal ClassificationImpactDiff PreviewCommunityImpact(ClassificationRules incomingRules, bool mergeIntoExisting)
    {
        var nextCommunity = mergeIntoExisting
            ? CommunityClassification.MergeDeltaIntoCommunity(_communityRules, incomingRules)
            : incomingRules;
        var nextState = _communityState with { Enabled = true };
        var nextEffective = CommunityClassification.Combine(nextCommunity, _personalRules, nextState);
        var wallpapers = _wallpapers.Where(w => w.ProjectJsonPath is not null).ToArray();
        var inputs = wallpapers.Select(w => IndexInput(w, _workshopCache)).ToArray();
        var byPath = wallpapers.ToDictionary(w => w.ProjectJsonPath!, StringComparer.OrdinalIgnoreCase);
        return ClassificationDiffPreview.ComputeImpact(
            inputs, _classificationRules, nextEffective, _wallpaperTagOverrides,
            input => byPath.TryGetValue(input.Key, out var wp) ? ClassificationFolderCover.IdentityOf(wp) : null);
    }

    internal async Task<CommunityCatalogStatus> RollbackPreviousCommunityPackAsync()
    {
        string prevPath = Path.Combine(LocalDataPaths.ProfileDirectory, "classification.community.json.previous");
        if (!File.Exists(prevPath))
            throw new FileNotFoundException(UiText.Get("找不到上一版社区库快照。"));
        string raw = await Task.Run(() => CommunityClassification.ReadCommunityFileText(prevPath));
        var rules = await Task.Run(() => ClassificationRules.Parse(raw));
        return await ApplyCommunityCatalogRulesAsync(rules, mergeIntoExisting: false, $"rollback-{DateTime.Now:yyyyMMdd-HHmm}", "rollback");
    }

    internal async Task<(CommunitySanitizeResult Report, CommunityCatalogStatus Status, bool Merged)> ImportCommunityCatalogFileAsync(string filePath)
    {
        string raw = await Task.Run(() => CommunityClassification.ReadCommunityFileText(filePath));
        var (sanitized, merge) = await Task.Run(() => CommunityClassification.InspectImport(raw, _communityRules));
        var status = await ApplyCommunityCatalogRulesAsync(sanitized.Rules, merge, Path.GetFileName(filePath), "file");
        return (sanitized, status, merge);
    }

    internal async Task<CommunityClipboardInspection> InspectCommunityClipboardAsync(
        string rawText,
        bool forceDirect,
        CancellationToken cancellationToken)
    {
        bool hasCompactCode = CommunityClassification.TryExtractCompactCode(rawText, out _, out bool compactIsDelta);
        string payloadText = rawText;
        string sourceKind = UiText.Get("剪贴板 JSON");
        string versionLabel = $"clipboard-{DateTime.Now:yyyyMMdd-HHmm}";

        if (hasCompactCode)
        {
            sourceKind = compactIsDelta ? UiText.Get("评论区增量短码") : UiText.Get("评论区全量短码");
        }
        else if (CommunityClassification.TryExtractDirectUrl(rawText, out string url))
        {
            var downloaded = await CommunityClassification.DownloadCommunityPayloadFromUrlAsync(url, forceDirect, cancellationToken);
            payloadText = downloaded.RawText;
            sourceKind = UiText.Get("直链社区包");
            versionLabel = downloaded.SourceLabel;
        }

        var (sanitized, recommendMerge) = await Task.Run(() =>
            CommunityClassification.InspectImport(payloadText, _communityRules), cancellationToken);

        if (!hasCompactCode && sourceKind == UiText.Get("剪贴板 JSON"))
        {
            int existingCount = _communityRules.Items?.Count ?? 0;
            int incomingCount = sanitized.Rules.Items?.Count ?? 0;
            if (existingCount > 0 && incomingCount > 0 && incomingCount < existingCount / 2)
                recommendMerge = true;
        }

        return new CommunityClipboardInspection(sanitized.Rules, sanitized, recommendMerge, sourceKind, versionLabel);
    }

    internal async Task<CommunityCatalogStatus> ApplyCommunityCatalogRulesAsync(
        ClassificationRules incomingRules,
        bool mergeIntoExisting,
        string versionLabel,
        string sourceCode)
    {
        await WithClassificationUpdateAsync(async () =>
        {
            var finalRules = mergeIntoExisting
                ? await Task.Run(() => CommunityClassification.MergeDeltaIntoCommunity(_communityRules, incomingRules))
                : incomingRules;
            string canonical = CommunityClassification.SerializeCanonical(finalRules);
            var nextState = _communityState with
            {
                Enabled = true,
                InstalledVersion = versionLabel,
                InstalledRevision = 0,
                UpdatedAt = DateTimeOffset.UtcNow,
                Source = sourceCode
            };
            string sha = await Task.Run(() => _classificationStore.SaveCommunityPack(canonical, nextState));
            _communityRules = finalRules;
            _communityState = nextState with { Sha256 = sha };
            _communitySha256 = sha;
            _hasDownloadedCommunityPack = true;
            var effective = CommunityClassification.Combine(_communityRules, _personalRules, _communityState);
            await RebuildClassificationAsync(effective, _workshopCache);
            ClassificationNotice = null;
            FilterWallpapers();
        });

        return GetCommunityCatalogStatus();
    }

    internal async Task<CommunityCatalogStatus> ResetCommunityCatalogToBundledAsync()
    {
        await WithClassificationUpdateAsync(async () =>
        {
            await Task.Run(_classificationStore.ResetCommunityToBundled);
            var reloaded = await Task.Run(_classificationStore.ReadCommunityLayer);
            _communityRules = reloaded.Rules;
            _communityState = reloaded.State;
            _communitySha256 = reloaded.Sha256;
            _hasDownloadedCommunityPack = reloaded.HasDownloadedPack;
            var effective = CommunityClassification.Combine(_communityRules, _personalRules, _communityState);
            await RebuildClassificationAsync(effective, _workshopCache);
            ClassificationNotice = null;
            FilterWallpapers();
        });
        return GetCommunityCatalogStatus();
    }

    internal bool HistoryStorageError => _history.StorageError;
    internal void UpdateHistoryRating(WallpaperInfo wp) => _history.UpdateRating(LocalDataPaths.ProfileDirectory, wp);

    internal ClassificationHistory.Contribution[] PastContributions(bool excludeMature)
    {
        if (_classificationIndex is null) return [];
        var installed = _wallpapers.Select(w => w.WorkshopId).OfType<string>().Concat(_temporarilyHiddenIds);
        return _history.Missing(_personalRules, _classificationIndex, _wallpaperTagOverrides, installed, excludeMature);
    }

    internal (string Json, CommunitySanitizeResult Report, int CandidateWallpaperCount) BuildCommunityContribution(
        bool currentFilteredOnly,
        bool excludeMature,
        string? contributor,
        string? note,
        IReadOnlyList<ClassificationHistory.Contribution> history)
    {
        if (!_tagOverridesReadable)
            throw new InvalidOperationException(UiText.Get("手动标签不可读，已暂停贡献包导出。请检查 classification.manual.json。"));
        if (_classificationIndex is null)
            throw new InvalidOperationException(UiText.Get("分类索引尚未就绪，请稍后重试。"));

        IReadOnlyList<WallpaperInfo> scope = currentFilteredOnly ? Wallpapers : _wallpapers;
        var activeCommunity = _communityState.Enabled ? _communityRules : null;
        return CommunityClassification.ExportContributionFromLibrary(
            scope,
            excludeMature,
            _classificationRules,
            _classificationIndex,
            activeCommunity,
            contributor,
            note,
            currentFilteredOnly ? null : history);
    }
}
