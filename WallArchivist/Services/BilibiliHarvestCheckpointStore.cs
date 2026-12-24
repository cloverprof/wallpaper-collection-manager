using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using WallArchivist.Classification;

namespace WallArchivist.Services;

internal enum BilibiliCheckpointMode
{
    BuiltIn,
    AiBridge
}

internal sealed record BilibiliCheckpointSources(
    bool IncludeWatchLater,
    long[] FavoriteFolderIds,
    string[] FavoriteFolderTitles);

internal sealed record BilibiliCheckpointFilterState(
    string? TypeTag,
    long? MaxSizeBytes,
    int MaxVideosToScan,
    bool EnableCoverOcr);

internal sealed record BilibiliCheckpointSaveResult(
    bool Succeeded,
    long PayloadBytes,
    string? FailureReason = null);

internal enum LegacyCandidateHintKind
{
    None,
    ConfirmedLegacyThree,
    SuspectedLegacyThree
}

/// <summary>
/// Serialized snapshot of an analyzed Bilibili harvest item (Checkpoint V3).
/// Stores metadata, scores, raw candidate pool (up to 10 normal; uncapped for multi-ID compilations),
/// per-candidate MatchOrigin, manual soft-override reasons, user selection/cleanup intents, and active
/// preview Workshop ID — NEVER raw cover bytes, decoded images, derived sort arrays, or login cookies.
/// </summary>
internal sealed record BilibiliCheckpointItem(
    string Key,
    BilibiliVideoItem Video,
    BilibiliVideoClassification SourceClassification,
    BilibiliHarvestBucket Bucket,
    BilibiliMatchTier MatchedTier,
    BilibiliFakeShareAssessment FakeShare,
    DirectWorkshopIdExtraction DirectIds,
    BilibiliCleanedTitle CleanedTitle,
    string[] AliasQueriesUsed,
    string? CoverOcrText,
    RankedCandidateResult[] Candidates,
    ulong[] SelectedWorkshopIds,
    ulong[] AlreadyOwnedWorkshopIds,
    bool ShouldSubscribe,
    bool ShouldCleanup,
    string StatusNote,
    string? ErrorMessage,
    bool SubscribedInSession,
    bool CleanedInSession,
    int ActiveCandidateIndex,
    string[]? ParsedCompilationItems = null,
    bool CompilationResolved = false,
    CandidateSelectionIntent SelectionIntent = CandidateSelectionIntent.Auto,
    ulong? ManualWorkshopId = null,
    ulong? ActiveWorkshopId = null,
    CleanupIntent CleanupIntent = CleanupIntent.None,
    bool CleanupUserTouched = false,
    bool IsManualPickFilteredOut = false,
    Dictionary<ulong, CandidateMatchOrigin>? CandidateMatchOrigins = null,
    Dictionary<ulong, CandidateExclusionReasonKind[]>? ManualSoftOverrides = null,
    CompilationEntrySnapshot[]? CompilationEntries = null,
    int? CoverScorerVersion = null,
    int? CoverCalibrationRevision = null);

internal sealed record BilibiliHarvestCheckpoint(
    int Version,
    long AccountMid,
    BilibiliCheckpointMode Mode,
    DateTimeOffset UpdatedUtc,
    bool IsComplete,
    int TotalQueuedVideos,
    int CompletedVideoCount,
    BilibiliCheckpointSources SelectedSources,
    BilibiliCheckpointFilterState FilterState,
    BilibiliTabKey ActiveTab,
    BilibiliVideoItem[] PendingVideoQueue,
    BilibiliCheckpointItem[] AnalyzedItems,
    BilibiliCandidatePreferences? PreferencesSnapshot = null,
    int? CandidatePoolLimitAtScan = null,
    int? CandidateDiscoveryVersion = null,
    int? VisualScorerVersion = null,
    string? LegacyMigrationSource = null,
    DateTimeOffset? LastSuccessfulScanUtc = null,
    int? VisualCalibrationRevision = null);

/// <summary>
/// Atomic local checkpoint store (bilibili-harvest-checkpoint.json) enabling zero-loss reopen and
/// mid-scan resume for Bilibili Harvest. Supports seamless V1/V2 -> V3 migration, legacy 3-candidate
/// detection, candidate bloat trimming, and explicit oversize/write-failure reporting while preserving
/// the last valid file on disk. Strictly scoped to non-secret AccountMid (0 for AI JSON mode) and
/// guaranteed to NEVER persist cookies, session credentials, or raw cover image bytes.
/// </summary>
internal sealed class BilibiliHarvestCheckpointStore
{
    public const string FileName = "bilibili-harvest-checkpoint.json";
    public const int MinSupportedVersion = 1;
    public const int CurrentVersion = 3;
    public const int CurrentDiscoveryVersion = 2;
    public const int CurrentVisualScorerVersion = BilibiliCoverMatcher.MatcherVersion;
    public const int CurrentVisualCalibrationRevision = BilibiliCoverMatcher.CalibrationRevision;
    public const long MaxFileBytes = 12L * 1024 * 1024;

    private static readonly Regex ResolutionTagKeepPattern = new(
        @"^\d{3,5}\s*[xX×]\s*\d{3,5}$",
        RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _ioLock = new();

    public string CheckpointFilePath { get; }
    public string? LastSaveWarning { get; private set; }

    public BilibiliHarvestCheckpointStore(string? profileDirectory = null)
    {
        string dir = string.IsNullOrWhiteSpace(profileDirectory)
            ? LocalDataPaths.ProfileDirectory
            : profileDirectory;
        CheckpointFilePath = Path.Combine(dir, FileName);
    }

    public bool Exists => File.Exists(CheckpointFilePath);

    public void Save(BilibiliHarvestCheckpoint checkpoint, Func<bool>? shouldWrite = null) =>
        _ = TrySave(checkpoint, shouldWrite);

    public BilibiliCheckpointSaveResult TrySave(BilibiliHarvestCheckpoint checkpoint, Func<bool>? shouldWrite = null)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        if (shouldWrite is not null && !shouldWrite())
            return new BilibiliCheckpointSaveResult(false, 0, "Write cancelled by caller guard.");

        var normalized = NormalizeForSave(checkpoint, stripCompilationExtraCandidates: false);
        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(normalized, JsonOptions);
        if (utf8.Length > MaxFileBytes)
        {
            var compacted = NormalizeForSave(checkpoint, stripCompilationExtraCandidates: true);
            byte[] compactedUtf8 = JsonSerializer.SerializeToUtf8Bytes(compacted, JsonOptions);
            if (compactedUtf8.Length <= MaxFileBytes)
            {
                utf8 = compactedUtf8;
            }
            else
            {
                string warning = UiText.Format(
                    $"扫描缓存体积 ({BilibiliCompareViewModel.FormatFileSize(compactedUtf8.Length)}) 超过上限 ({BilibiliCompareViewModel.FormatFileSize(MaxFileBytes)})，已保留上一份有效进度。");
                LastSaveWarning = warning;
                System.Diagnostics.Debug.WriteLine($"Bilibili checkpoint skipped: payload {compactedUtf8.Length} bytes exceeds {MaxFileBytes} byte limit.");
                return new BilibiliCheckpointSaveResult(false, compactedUtf8.Length, warning);
            }
        }

        lock (_ioLock)
        {
            if (shouldWrite is not null && !shouldWrite())
                return new BilibiliCheckpointSaveResult(false, utf8.Length, "Write cancelled by caller guard.");

            string tempPath = CheckpointFilePath + ".tmp";
            try
            {
                string? dir = Path.GetDirectoryName(CheckpointFilePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                File.WriteAllBytes(tempPath, utf8);
                File.Move(tempPath, CheckpointFilePath, overwrite: true);
                LastSaveWarning = null;
                return new BilibiliCheckpointSaveResult(true, utf8.Length);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch { }

                string warning = UiText.Format($"保存扫描进度失败（{ex.Message}），已保留上一份有效进度。");
                LastSaveWarning = warning;
                System.Diagnostics.Debug.WriteLine($"Failed saving Bilibili checkpoint: {ex.GetType().Name}");
                return new BilibiliCheckpointSaveResult(false, utf8.Length, warning);
            }
        }
    }

    public BilibiliHarvestCheckpoint? Load()
    {
        lock (_ioLock)
        {
            if (!File.Exists(CheckpointFilePath))
                return null;

            try
            {
                var info = new FileInfo(CheckpointFilePath);
                if (info.Length <= 0 || info.Length > MaxFileBytes)
                    return null;

                using var fs = new FileStream(
                    CheckpointFilePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read | FileShare.Delete);

                var cp = JsonSerializer.Deserialize<BilibiliHarvestCheckpoint>(fs, JsonOptions);
                if (cp is null || cp.Version < MinSupportedVersion || cp.Version > CurrentVersion)
                    return null;

                var hydrated = cp with
                {
                    SelectedSources = cp.SelectedSources ?? new BilibiliCheckpointSources(true, [], []),
                    FilterState = cp.FilterState ?? new BilibiliCheckpointFilterState(null, null, 0, true),
                    PendingVideoQueue = cp.PendingVideoQueue ?? [],
                    AnalyzedItems = cp.AnalyzedItems ?? [],
                    PreferencesSnapshot = cp.PreferencesSnapshot?.Normalize()
                };

                return hydrated.Version switch
                {
                    1 => MigrateV2ToV3(MigrateV1ToV2(hydrated), legacySource: "V1"),
                    2 => MigrateV2ToV3(hydrated, legacySource: hydrated.LegacyMigrationSource ?? "V2"),
                    _ => hydrated
                };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
            {
                System.Diagnostics.Debug.WriteLine($"Failed loading Bilibili checkpoint: {ex.GetType().Name}");
                return null;
            }
        }
    }

    public BilibiliHarvestCheckpoint? LoadForAccount(long accountMid)
    {
        var cp = Load();
        if (cp is null)
            return null;

        if (accountMid == 0)
            return cp.Mode == BilibiliCheckpointMode.AiBridge && cp.AccountMid == 0 ? cp : null;

        if (accountMid > 0)
            return cp.Mode == BilibiliCheckpointMode.BuiltIn && cp.AccountMid == accountMid ? cp : null;

        return null;
    }

    public void Delete()
    {
        lock (_ioLock)
        {
            try
            {
                if (File.Exists(CheckpointFilePath))
                    File.Delete(CheckpointFilePath);
                string tempPath = CheckpointFilePath + ".tmp";
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine($"Failed deleting Bilibili checkpoint: {ex.GetType().Name}");
            }
        }
    }

    /// <summary>
    /// Seamless V1 -> V2 migration: converts ActiveCandidateIndex to ActiveWorkshopId,
    /// conservatively restores existing selections as ManualPick and empty selections as ManualNone
    /// (never silently re-subscribing on restore!), reconstructs CleanupIntent, and infers per-candidate MatchOrigin.
    /// </summary>
    internal static BilibiliHarvestCheckpoint MigrateV1ToV2(BilibiliHarvestCheckpoint v1)
    {
        ArgumentNullException.ThrowIfNull(v1);
        var migratedItems = new BilibiliCheckpointItem[v1.AnalyzedItems.Length];
        for (int i = 0; i < v1.AnalyzedItems.Length; i++)
        {
            var snap = v1.AnalyzedItems[i];
            var cands = snap.Candidates ?? [];
            int clampedIdx = cands.Length == 0
                ? 0
                : Math.Clamp(snap.ActiveCandidateIndex, 0, cands.Length - 1);
            ulong? activeWsId = cands.Length > 0 ? cands[clampedIdx].Item.Id : null;

            bool hasExistingSelection = snap.ShouldSubscribe && snap.SelectedWorkshopIds is { Length: > 0 };
            var selectionIntent = hasExistingSelection
                ? CandidateSelectionIntent.ManualPick
                : CandidateSelectionIntent.ManualNone;
            ulong? manualWsId = hasExistingSelection ? snap.SelectedWorkshopIds[0] : null;

            CleanupIntent cleanupIntent;
            if (!snap.ShouldCleanup)
            {
                cleanupIntent = CleanupIntent.None;
            }
            else if (hasExistingSelection)
            {
                cleanupIntent = CleanupIntent.AfterSuccessfulSubscription;
            }
            else
            {
                cleanupIntent = CleanupIntent.ExplicitRemoval;
            }

            var origins = InferMatchOrigins(snap, cands);

            migratedItems[i] = snap with
            {
                ActiveCandidateIndex = clampedIdx,
                ActiveWorkshopId = snap.ActiveWorkshopId ?? activeWsId,
                SelectionIntent = selectionIntent,
                ManualWorkshopId = manualWsId,
                CleanupIntent = cleanupIntent,
                CleanupUserTouched = cleanupIntent == CleanupIntent.ExplicitRemoval,
                IsManualPickFilteredOut = false,
                CandidateMatchOrigins = origins.Count > 0 ? origins : null
            };
        }

        return v1 with
        {
            Version = 2,
            AnalyzedItems = migratedItems,
            LegacyMigrationSource = "V1"
        };
    }

    internal static BilibiliHarvestCheckpoint MigrateV2ToV3(BilibiliHarvestCheckpoint v2, string legacySource)
    {
        ArgumentNullException.ThrowIfNull(v2);
        return v2 with
        {
            Version = CurrentVersion,
            LegacyMigrationSource = v2.LegacyMigrationSource ?? legacySource,
            LastSuccessfulScanUtc = v2.LastSuccessfulScanUtc ?? (v2.IsComplete ? v2.UpdatedUtc : null)
        };
    }

    internal static bool NeedsCoverRescore(BilibiliHarvestCheckpoint? cp) =>
        cp is not null
        && cp.AnalyzedItems.Length > 0
        && (cp.VisualScorerVersion ?? 1) < CurrentVisualScorerVersion;

    internal static bool NeedsCalibrationRescore(BilibiliHarvestCheckpoint? cp) =>
        NeedsCoverRescore(cp)
        || (cp is not null
            && cp.AnalyzedItems.Length > 0
            && (cp.VisualCalibrationRevision ?? 0) < CurrentVisualCalibrationRevision);

    /// <summary>
    /// Detects legacy 3-candidate snapshots without falsely flagging a fresh V3 scan that
    /// legitimately happened to return 3 matches for a query (Astra Section 4.11).
    /// </summary>
    internal static LegacyCandidateHintKind DetectLegacyThreeCandidateState(BilibiliHarvestCheckpoint? cp)
    {
        if (cp is null || cp.AnalyzedItems.Length == 0)
            return LegacyCandidateHintKind.None;

        if (cp.CandidatePoolLimitAtScan is <= 3)
            return LegacyCandidateHintKind.ConfirmedLegacyThree;

        if (cp.CandidatePoolLimitAtScan is >= BilibiliHarvestCoordinator.MaxRetainedCandidatesPerVideo)
            return LegacyCandidateHintKind.None;

        int nonCompilationMulti = 0;
        int exactlyThree = 0;
        for (int i = 0; i < cp.AnalyzedItems.Length; i++)
        {
            var it = cp.AnalyzedItems[i];
            if (it.Bucket is BilibiliHarvestBucket.SuspectedCompilation or BilibiliHarvestBucket.IgnoredNonWallpaper)
                continue;
            if ((it.DirectIds?.ExplicitIds.Length ?? 0) >= 2 || (it.ParsedCompilationItems?.Length ?? 0) > 0)
                continue;
            int count = it.Candidates?.Length ?? 0;
            if (count >= 2)
            {
                nonCompilationMulti++;
                if (count == 3) exactlyThree++;
            }
        }

        if (nonCompilationMulti == 0)
            return LegacyCandidateHintKind.None;

        if (exactlyThree == nonCompilationMulti && nonCompilationMulti >= 2)
        {
            return string.Equals(cp.LegacyMigrationSource, "V1", StringComparison.OrdinalIgnoreCase)
                ? LegacyCandidateHintKind.ConfirmedLegacyThree
                : LegacyCandidateHintKind.SuspectedLegacyThree;
        }
        return LegacyCandidateHintKind.None;
    }

    public static BilibiliCheckpointItem ToSnapshot(BilibiliHarvestItem item, int activeCandidateIndex = 0)
    {
        ArgumentNullException.ThrowIfNull(item);

        bool preserveAllCandidates = IsCompilationOrMultiDirectItem(item);
        int retainLimit = preserveAllCandidates
            ? item.Candidates.Count
            : Math.Min(item.Candidates.Count, BilibiliHarvestCoordinator.MaxRetainedCandidatesPerVideo);

        var trimmedCandidates = new RankedCandidateResult[retainLimit];
        for (int i = 0; i < retainLimit; i++)
            trimmedCandidates[i] = CompactCandidateForCheckpoint(item.Candidates[i]);

        int clampedIdx = trimmedCandidates.Length == 0
            ? 0
            : Math.Clamp(activeCandidateIndex, 0, trimmedCandidates.Length - 1);

        ulong? activeWorkshopId = item.ActiveWorkshopId;
        if (activeWorkshopId.HasValue && !trimmedCandidates.Any(c => c.Item.Id == activeWorkshopId.Value))
            activeWorkshopId = null;
        if (!activeWorkshopId.HasValue && trimmedCandidates.Length > 0)
            activeWorkshopId = trimmedCandidates[clampedIdx].Item.Id;
        else if (activeWorkshopId.HasValue && trimmedCandidates.Length > 0)
        {
            int idxById = Array.FindIndex(trimmedCandidates, c => c.Item.Id == activeWorkshopId.Value);
            if (idxById >= 0)
                clampedIdx = idxById;
        }

        Dictionary<ulong, CandidateMatchOrigin>? origins = null;
        if (trimmedCandidates.Length > 0)
        {
            origins = new Dictionary<ulong, CandidateMatchOrigin>(trimmedCandidates.Length);
            for (int i = 0; i < trimmedCandidates.Length; i++)
            {
                var c = trimmedCandidates[i];
                origins[c.Item.Id] = item.GetCandidateMatchOrigin(c);
            }
        }

        return new BilibiliCheckpointItem(
            Key: item.Key,
            Video: item.Video,
            SourceClassification: item.SourceClassification,
            Bucket: item.Bucket,
            MatchedTier: item.MatchedTier,
            FakeShare: item.FakeShare,
            DirectIds: item.DirectIds,
            CleanedTitle: item.CleanedTitle,
            AliasQueriesUsed: item.AliasQueriesUsed ?? [],
            CoverOcrText: item.CoverOcrText,
            Candidates: trimmedCandidates,
            SelectedWorkshopIds: item.SelectedWorkshopIds.ToArray(),
            AlreadyOwnedWorkshopIds: item.AlreadyOwnedWorkshopIds ?? [],
            ShouldSubscribe: item.ShouldSubscribe,
            ShouldCleanup: item.ShouldCleanup,
            StatusNote: item.StatusNote ?? "",
            ErrorMessage: item.ErrorMessage,
            SubscribedInSession: item.SubscribedInSession,
            CleanedInSession: item.CleanedInSession,
            ActiveCandidateIndex: clampedIdx,
            ParsedCompilationItems: item.ParsedCompilationItems is { Length: > 0 } ? item.ParsedCompilationItems : null,
            CompilationResolved: item.CompilationResolved,
            SelectionIntent: item.SelectionIntent,
            ManualWorkshopId: item.ManualWorkshopId,
            ActiveWorkshopId: activeWorkshopId,
            CleanupIntent: item.CleanupIntent,
            CleanupUserTouched: item.CleanupUserTouched,
            IsManualPickFilteredOut: item.IsManualPickFilteredOut,
            CandidateMatchOrigins: origins,
            ManualSoftOverrides: item.ManualSoftOverrides is { Count: > 0 }
                ? new Dictionary<ulong, CandidateExclusionReasonKind[]>(item.ManualSoftOverrides)
                : null,
            CompilationEntries: item.CompilationEntries is { Count: > 0 }
                ? BilibiliCompilationAlternatives.CompactSnapshots(item.CompilationEntries.ToArray(), stripCandidates: false)
                : null,
            CoverScorerVersion: item.CoverScorerVersion,
            CoverCalibrationRevision: item.CoverCalibrationRevision);
    }

    public static BilibiliHarvestItem FromSnapshot(BilibiliCheckpointItem snap)
    {
        ArgumentNullException.ThrowIfNull(snap);

        var video = snap.Video;
        string key = !string.IsNullOrWhiteSpace(snap.Key)
            ? snap.Key
            : (!string.IsNullOrWhiteSpace(video.Bvid) ? video.Bvid : $"av{video.Aid}");

        var cands = snap.Candidates ?? [];
        ulong? activeWsId = snap.ActiveWorkshopId;
        if (!activeWsId.HasValue && cands.Length > 0)
        {
            int idx = Math.Clamp(snap.ActiveCandidateIndex, 0, cands.Length - 1);
            activeWsId = cands[idx].Item.Id;
        }

        var origins = snap.CandidateMatchOrigins is { Count: > 0 }
            ? new Dictionary<ulong, CandidateMatchOrigin>(snap.CandidateMatchOrigins)
            : InferMatchOrigins(snap, cands);

        var item = new BilibiliHarvestItem
        {
            Key = key,
            Video = video,
            SourceClassification = snap.SourceClassification,
            Bucket = snap.Bucket,
            MatchedTier = snap.MatchedTier,
            FakeShare = snap.FakeShare ?? new BilibiliFakeShareAssessment(false, [], [], null),
            DirectIds = snap.DirectIds ?? new DirectWorkshopIdExtraction([], [], false),
            CleanedTitle = snap.CleanedTitle ?? new BilibiliCleanedTitle(video.Title ?? "", video.Title ?? "", [], []),
            AliasQueriesUsed = snap.AliasQueriesUsed ?? [],
            CoverOcrText = snap.CoverOcrText,
            Candidates = cands,
            AlreadyOwnedWorkshopIds = snap.AlreadyOwnedWorkshopIds ?? [],
            ShouldSubscribe = snap.ShouldSubscribe,
            ShouldCleanup = snap.ShouldCleanup,
            StatusNote = snap.StatusNote ?? "",
            ErrorMessage = snap.ErrorMessage,
            SubscribedInSession = snap.SubscribedInSession,
            CleanedInSession = snap.CleanedInSession,
            ParsedCompilationItems = snap.ParsedCompilationItems ?? [],
            CompilationResolved = snap.CompilationResolved
                || (snap.Bucket == BilibiliHarvestBucket.SuspectedCompilation && cands.Length > 0),
            SelectionIntent = snap.SelectionIntent,
            ManualWorkshopId = snap.ManualWorkshopId,
            ActiveWorkshopId = activeWsId,
            CleanupIntent = snap.CleanupIntent,
            CleanupUserTouched = snap.CleanupUserTouched,
            IsManualPickFilteredOut = snap.IsManualPickFilteredOut,
            CandidateMatchOrigins = origins,
            ManualSoftOverrides = snap.ManualSoftOverrides is { Count: > 0 }
                ? new Dictionary<ulong, CandidateExclusionReasonKind[]>(snap.ManualSoftOverrides)
                : [],
            CompilationEntries = snap.CompilationEntries is { Length: > 0 }
                ? snap.CompilationEntries.Select(BilibiliCompilationAlternatives.FromSnapshot).ToArray()
                : null,
            CoverScorerVersion = snap.CoverScorerVersion,
            CoverCalibrationRevision = snap.CoverCalibrationRevision
        };

        if (snap.SelectedWorkshopIds is { Length: > 0 })
        {
            foreach (ulong id in snap.SelectedWorkshopIds)
            {
                if (id > 0 && !item.SelectedWorkshopIds.Contains(id))
                    item.SelectedWorkshopIds.Add(id);
            }
        }

        return item;
    }

    private static BilibiliHarvestCheckpoint NormalizeForSave(
        BilibiliHarvestCheckpoint checkpoint,
        bool stripCompilationExtraCandidates = false)
    {
        var rawItems = checkpoint.AnalyzedItems ?? [];
        var compactedItems = new BilibiliCheckpointItem[rawItems.Length];
        for (int i = 0; i < rawItems.Length; i++)
        {
            var snap = rawItems[i];
            var cands = snap.Candidates ?? [];
            bool preserveAll = snap.Bucket == BilibiliHarvestBucket.SuspectedCompilation
                || (snap.DirectIds?.ExplicitIds.Length ?? 0) >= 2
                || (snap.ParsedCompilationItems?.Length ?? 0) > 0;
            int cap = preserveAll
                ? cands.Length
                : Math.Min(cands.Length, BilibiliHarvestCoordinator.MaxRetainedCandidatesPerVideo);

            var compactedCands = new RankedCandidateResult[cap];
            for (int j = 0; j < cap; j++)
                compactedCands[j] = CompactCandidateForCheckpoint(cands[j]);

            int clampedIdx = compactedCands.Length == 0
                ? 0
                : Math.Clamp(snap.ActiveCandidateIndex, 0, compactedCands.Length - 1);
            ulong? activeWsId = snap.ActiveWorkshopId;
            if (!activeWsId.HasValue && compactedCands.Length > 0)
                activeWsId = compactedCands[clampedIdx].Item.Id;

            CompilationEntrySnapshot[]? compactedEntries = null;
            if (snap.CompilationEntries is { Length: > 0 } rawEntries)
            {
                compactedEntries = new CompilationEntrySnapshot[rawEntries.Length];
                for (int e = 0; e < rawEntries.Length; e++)
                {
                    var entry = rawEntries[e];
                    RankedCandidateResult[]? retained = null;
                    if (!stripCompilationExtraCandidates && entry.RetainedCandidates is { Length: > 0 } rc)
                        retained = rc.Take(2).Select(CompactCandidateForCheckpoint).ToArray();
                    compactedEntries[e] = entry with
                    {
                        LookupState = entry.LookupState == AlternativeLookupState.LookingUp
                            ? AlternativeLookupState.NotLookedUp
                            : entry.LookupState,
                        RetainedCandidates = retained
                    };
                }
            }

            compactedItems[i] = snap with
            {
                Candidates = compactedCands,
                ActiveCandidateIndex = clampedIdx,
                ActiveWorkshopId = activeWsId,
                CompilationEntries = compactedEntries
            };
        }

        return checkpoint with
        {
            Version = CurrentVersion,
            AccountMid = checkpoint.Mode == BilibiliCheckpointMode.AiBridge ? 0 : Math.Max(0, checkpoint.AccountMid),
            SelectedSources = checkpoint.SelectedSources ?? new BilibiliCheckpointSources(true, [], []),
            FilterState = checkpoint.FilterState ?? new BilibiliCheckpointFilterState(null, null, 0, true),
            PendingVideoQueue = checkpoint.PendingVideoQueue ?? [],
            AnalyzedItems = compactedItems,
            PreferencesSnapshot = checkpoint.PreferencesSnapshot?.Normalize(),
            CandidatePoolLimitAtScan = checkpoint.CandidatePoolLimitAtScan,
            CandidateDiscoveryVersion = checkpoint.CandidateDiscoveryVersion,
            VisualScorerVersion = checkpoint.VisualScorerVersion,
            VisualCalibrationRevision = checkpoint.VisualCalibrationRevision,
            LegacyMigrationSource = checkpoint.LegacyMigrationSource,
            LastSuccessfulScanUtc = checkpoint.LastSuccessfulScanUtc ?? (checkpoint.IsComplete ? checkpoint.UpdatedUtc : null)
        };
    }

    private static bool IsCompilationOrMultiDirectItem(BilibiliHarvestItem item) =>
        item.Bucket == BilibiliHarvestBucket.SuspectedCompilation
        || item.DirectIds.ExplicitIds.Length >= 2
        || item.ParsedCompilationItems.Length > 0;

    internal static RankedCandidateResult CompactCandidateForCheckpoint(RankedCandidateResult rc)
    {
        var ws = rc.Item;
        string[] compactedTags = CompactWorkshopTags(ws.Tags);
        var compactedWs = ws with
        {
            CleanDescription = "",
            Tags = compactedTags
        };
        return rc with { Item = compactedWs };
    }

    private static string[] CompactWorkshopTags(string[]? tags)
    {
        if (tags is not { Length: > 0 })
            return [];

        var kept = new List<string>(Math.Min(tags.Length, 8));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < tags.Length; i++)
        {
            string tag = (tags[i] ?? "").Trim();
            if (tag.Length == 0 || !IsEssentialCheckpointTag(tag))
                continue;
            if (seen.Add(tag))
                kept.Add(tag);
        }
        return kept.ToArray();
    }

    private static bool IsEssentialCheckpointTag(string tag)
    {
        string lower = tag.ToLowerInvariant();
        if (lower is "scene" or "video" or "web" or "application" or "preset"
            or "everyone" or "questionable" or "mature"
            or "customizable" or "audio responsive" or "approved"
            or "media integration" or "hdr" or "puppet warp"
            or "corsair icue" or "razer chroma"
            or "4k" or "2k" or "8k" or "1080p" or "720p" or "1440p" or "2160p"
            or "dynamic" or "dynamic resolution" or "dual monitor" or "triple monitor"
            or "portrait" or "ultrawide" or "standard" or "other resolution")
        {
            return true;
        }
        return ResolutionTagKeepPattern.IsMatch(tag);
    }

    private static Dictionary<ulong, CandidateMatchOrigin> InferMatchOrigins(
        BilibiliCheckpointItem snap,
        RankedCandidateResult[] candidates)
    {
        var map = new Dictionary<ulong, CandidateMatchOrigin>(candidates.Length);
        var explicitSet = new HashSet<ulong>(snap.DirectIds?.ExplicitIds ?? []);
        var bareSet = new HashSet<ulong>(snap.DirectIds?.ContextualBareIds ?? []);

        for (int i = 0; i < candidates.Length; i++)
        {
            var c = candidates[i];
            CandidateMatchOrigin origin;
            if (c.IsExactIdMatch)
            {
                if (snap.MatchedTier == BilibiliMatchTier.AiHint)
                    origin = CandidateMatchOrigin.AiProvidedId;
                else if (bareSet.Contains(c.Item.Id) && !explicitSet.Contains(c.Item.Id))
                    origin = CandidateMatchOrigin.ContextualBareId;
                else
                    origin = CandidateMatchOrigin.TrustedDirectId;
            }
            else if (snap.Bucket == BilibiliHarvestBucket.SuspectedCompilation)
            {
                origin = CandidateMatchOrigin.CompilationItem;
            }
            else
            {
                origin = CandidateMatchOrigin.SearchMatch;
            }
            map[c.Item.Id] = origin;
        }
        return map;
    }
}
