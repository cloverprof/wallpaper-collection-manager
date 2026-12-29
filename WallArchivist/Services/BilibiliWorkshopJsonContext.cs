using System.Text.Json;
using System.Text.Json.Serialization;
using WallArchivist.Classification;

namespace WallArchivist.Services;

/// <summary>
/// Compile-time System.Text.Json metadata for Workshop stats/alias/thumbnail caches and
/// Bilibili session, preferences, harvest checkpoints, history, and AI export payloads.
/// Uses typed <see cref="JsonStringEnumConverter{TEnum}"/> exclusively (zero reflection converters).
/// </summary>
[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    WriteIndented = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(WorkshopSubscriptions.StatsCachePayload))]
[JsonSerializable(typeof(BilibiliHarvestHistoryStore.HistoryPayload))]
[JsonSerializable(typeof(BilibiliAiBridge.PendingExportPayload))]
[JsonSerializable(typeof(BilibiliAiBridge.AnalysisReportPayload))]
[JsonSerializable(typeof(BilibiliSessionData))]
[JsonSerializable(typeof(BilibiliCandidatePreferences))]
[JsonSerializable(typeof(BilibiliHarvestCheckpoint))]
internal sealed partial class BilibiliWorkshopJsonContext : JsonSerializerContext
{
    private static JsonSerializerOptions CreateCandidatePreferencesOptions() => new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters =
        {
            new JsonStringEnumConverter<CandidateSortMode>(),
            new JsonStringEnumConverter<CandidateTypePreference>()
        }
    };

    private static JsonSerializerOptions CreateHarvestCheckpointOptions() => new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters =
        {
            new JsonStringEnumConverter<BilibiliCheckpointMode>(),
            new JsonStringEnumConverter<BilibiliTabKey>(),
            new JsonStringEnumConverter<BilibiliSourceKind>(),
            new JsonStringEnumConverter<BilibiliVideoClassification>(),
            new JsonStringEnumConverter<BilibiliHarvestBucket>(),
            new JsonStringEnumConverter<BilibiliMatchTier>(),
            new JsonStringEnumConverter<WallpaperContentRating>(),
            new JsonStringEnumConverter<ScreenshotMatchConfidence>(),
            new JsonStringEnumConverter<CandidateSelectionIntent>(),
            new JsonStringEnumConverter<CleanupIntent>(),
            new JsonStringEnumConverter<CandidateMatchOrigin>(),
            new JsonStringEnumConverter<CandidateExclusionReasonKind>(),
            new JsonStringEnumConverter<AlternativeLookupState>(),
            new JsonStringEnumConverter<CandidateSortMode>(),
            new JsonStringEnumConverter<CandidateTypePreference>()
        }
    };

    internal static readonly BilibiliWorkshopJsonContext WebIndented = new(ClassificationJsonContext.CreateWebIndentedOptions());
    internal static readonly BilibiliWorkshopJsonContext WebCompact = new(new JsonSerializerOptions(JsonSerializerDefaults.Web));
    internal static readonly BilibiliWorkshopJsonContext CandidatePrefs = new(CreateCandidatePreferencesOptions());
    internal static readonly BilibiliWorkshopJsonContext HarvestCheckpoint = new(CreateHarvestCheckpointOptions());
}

/// <summary>
/// Compact camelCase source-generated context for workshop-thumbs/index.json (compiled UTF-8 fast path).
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    WriteIndented = false)]
[JsonSerializable(typeof(WorkshopThumbnailDiskCache.IndexPayload))]
internal sealed partial class WorkshopThumbnailIndexJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Compact exact-name source-generated context for Bangumi &amp; AniList HTTP request payloads.
/// </summary>
[JsonSourceGenerationOptions]
[JsonSerializable(typeof(WorkshopOnlineAliasClient.BangumiSubjectSearchRequest))]
[JsonSerializable(typeof(WorkshopOnlineAliasClient.BangumiCharacterSearchRequest))]
[JsonSerializable(typeof(WorkshopOnlineAliasClient.AniListGraphQlRequest))]
internal sealed partial class WorkshopApiRequestJsonContext : JsonSerializerContext
{
}
