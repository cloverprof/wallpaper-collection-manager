using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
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

/// <summary>
/// Serialized snapshot of an analyzed Bilibili harvest item.
/// Stores metadata, scores, candidate rankings, user selections, and active candidate preview index only —
/// NEVER raw cover bytes and NEVER login cookies.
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
    bool CompilationResolved = false);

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
    BilibiliCheckpointItem[] AnalyzedItems);

/// <summary>
/// Atomic local checkpoint store (bilibili-harvest-checkpoint.json) enabling zero-loss reopen and
/// mid-scan resume for Bilibili Harvest. Strictly scoped to non-secret AccountMid (0 for AI JSON mode)
/// and guaranteed to NEVER persist cookies, session credentials, or raw cover image bytes.
/// </summary>
internal sealed class BilibiliHarvestCheckpointStore
{
    public const string FileName = "bilibili-harvest-checkpoint.json";
    public const int CurrentVersion = 1;
    public const long MaxFileBytes = 12L * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _ioLock = new();

    public string CheckpointFilePath { get; }

    public BilibiliHarvestCheckpointStore(string? profileDirectory = null)
    {
        string dir = string.IsNullOrWhiteSpace(profileDirectory)
            ? LocalDataPaths.ProfileDirectory
            : profileDirectory;
        CheckpointFilePath = Path.Combine(dir, FileName);
    }

    public bool Exists => File.Exists(CheckpointFilePath);

    public void Save(BilibiliHarvestCheckpoint checkpoint, Func<bool>? shouldWrite = null)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        if (shouldWrite is not null && !shouldWrite())
            return;

        var normalized = checkpoint with
        {
            Version = CurrentVersion,
            AccountMid = checkpoint.Mode == BilibiliCheckpointMode.AiBridge ? 0 : Math.Max(0, checkpoint.AccountMid),
            SelectedSources = checkpoint.SelectedSources ?? new BilibiliCheckpointSources(true, [], []),
            FilterState = checkpoint.FilterState ?? new BilibiliCheckpointFilterState(null, null, 0, true),
            PendingVideoQueue = checkpoint.PendingVideoQueue ?? [],
            AnalyzedItems = checkpoint.AnalyzedItems ?? []
        };

        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(normalized, JsonOptions);
        if (utf8.Length > MaxFileBytes)
        {
            System.Diagnostics.Debug.WriteLine($"Bilibili checkpoint skipped: payload {utf8.Length} bytes exceeds {MaxFileBytes} byte limit.");
            return;
        }

        lock (_ioLock)
        {
            if (shouldWrite is not null && !shouldWrite())
                return;

            string? dir = Path.GetDirectoryName(CheckpointFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string tempPath = CheckpointFilePath + ".tmp";
            File.WriteAllBytes(tempPath, utf8);
            File.Move(tempPath, CheckpointFilePath, overwrite: true);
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
                if (cp is null || cp.Version != CurrentVersion)
                    return null;

                return cp with
                {
                    SelectedSources = cp.SelectedSources ?? new BilibiliCheckpointSources(true, [], []),
                    FilterState = cp.FilterState ?? new BilibiliCheckpointFilterState(null, null, 0, true),
                    PendingVideoQueue = cp.PendingVideoQueue ?? [],
                    AnalyzedItems = cp.AnalyzedItems ?? []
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

    public static BilibiliCheckpointItem ToSnapshot(BilibiliHarvestItem item, int activeCandidateIndex = 0)
    {
        ArgumentNullException.ThrowIfNull(item);
        int clampedIdx = item.Candidates.Count == 0
            ? 0
            : Math.Clamp(activeCandidateIndex, 0, item.Candidates.Count - 1);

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
            Candidates: item.Candidates as RankedCandidateResult[] ?? item.Candidates.ToArray(),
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
            CompilationResolved: item.CompilationResolved);
    }

    public static BilibiliHarvestItem FromSnapshot(BilibiliCheckpointItem snap)
    {
        ArgumentNullException.ThrowIfNull(snap);

        var video = snap.Video;
        string key = !string.IsNullOrWhiteSpace(snap.Key)
            ? snap.Key
            : (!string.IsNullOrWhiteSpace(video.Bvid) ? video.Bvid : $"av{video.Aid}");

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
            Candidates = snap.Candidates ?? [],
            AlreadyOwnedWorkshopIds = snap.AlreadyOwnedWorkshopIds ?? [],
            ShouldSubscribe = snap.ShouldSubscribe,
            ShouldCleanup = snap.ShouldCleanup,
            StatusNote = snap.StatusNote ?? "",
            ErrorMessage = snap.ErrorMessage,
            SubscribedInSession = snap.SubscribedInSession,
            CleanedInSession = snap.CleanedInSession,
            ParsedCompilationItems = snap.ParsedCompilationItems ?? [],
            CompilationResolved = snap.CompilationResolved
                || (snap.Bucket == BilibiliHarvestBucket.SuspectedCompilation && snap.Candidates is { Length: > 0 })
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
}
