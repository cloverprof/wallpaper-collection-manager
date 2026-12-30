using System.Text.Json;
using System.Text.Json.Serialization;
using WallArchivist.Services;

namespace WallArchivist.Classification;

/// <summary>
/// Compile-time System.Text.Json metadata for classification, rules, sets, pins, tour, and scan-cache DTOs.
/// Shared across WallArchivist, WallArchivist.ClassificationChecks, and WallArchivist.CommunityCli.
/// </summary>
[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    WriteIndented = true,
    ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ClassificationRules))]
[JsonSerializable(typeof(Dictionary<string, WallpaperTagOverrides>))]
[JsonSerializable(typeof(ClassificationReviewQueue))]
[JsonSerializable(typeof(WorkshopCache))]
[JsonSerializable(typeof(ClassificationDirectorySettings))]
[JsonSerializable(typeof(SavedGalleryView[]))]
[JsonSerializable(typeof(CommunityPackManifest))]
[JsonSerializable(typeof(CommunityLocalState))]
[JsonSerializable(typeof(WallpaperSetStore.Document))]
[JsonSerializable(typeof(InteractiveTourStateRecord))]
[JsonSerializable(typeof(PinnedItemsPayload))]
[JsonSerializable(typeof(WallpaperScanCache.CachePayload))]
[JsonSerializable(typeof(WallpaperScanCache.CacheWritePayload))]
[JsonSerializable(typeof(OnboardingRecord))]
[JsonSerializable(typeof(WallpaperSharePack))]
[JsonSerializable(typeof(CommunitySubmissionEnvelope))]
[JsonSerializable(typeof(ClassificationExchange.LegacyExportPayload))]
[JsonSerializable(typeof(ClassificationExchange.CompactExportPayload))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, WallpaperMetadata>))]
[JsonSerializable(typeof(Dictionary<string, List<WallpaperInfo>>))]
internal sealed partial class ClassificationJsonContext : JsonSerializerContext
{
    internal static JsonSerializerOptions CreateWebIndentedOptions() => new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static JsonSerializerOptions CreateWebCompactOptions() => new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static readonly ClassificationJsonContext WebIndented = new(CreateWebIndentedOptions());
    internal static readonly ClassificationJsonContext WebCompact = new(CreateWebCompactOptions());
    internal static readonly ClassificationJsonContext PinnedRead = new(new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true
    });
    internal static readonly ClassificationJsonContext PinnedWrite = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });
}

/// <summary>
/// Compact camelCase source-generated context for visual-style-index.json (up to 16 MB).
/// Matches VisualStyleIndex.CompactJsonOptions with no custom encoder so STJ uses compiled UTF-8 fast paths.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(VisualStyleIndexDocument))]
[JsonSerializable(typeof(VisualStyleEntry))]
[JsonSerializable(typeof(VisualObjectIndexDocument))]
[JsonSerializable(typeof(VisualObjectEntry))]
[JsonSerializable(typeof(CommunityObjectPackDocument))]
internal sealed partial class VisualStyleJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Default PascalCase compact source-generated context for legacy store files and Wallpaper Engine project.json
/// (project.json, custom_steam_paths.json, similar.ignored.json, favorites.json, groups.json,
/// categories.json, metadata.json, classification.history.json, playlists.json, playlist_contents.json).
/// </summary>
[JsonSourceGenerationOptions]
[JsonSerializable(typeof(ProjectJson))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, WallpaperMetadata>))]
[JsonSerializable(typeof(Dictionary<string, ClassificationHistory.Row>))]
[JsonSerializable(typeof(Dictionary<string, List<WallpaperInfo>>))]
[JsonSerializable(typeof(SimilarIgnoreStore.IgnorePayload))]
internal sealed partial class DefaultCompactJsonContext : JsonSerializerContext
{
    internal static readonly DefaultCompactJsonContext Indented = new(new JsonSerializerOptions
    {
        WriteIndented = true
    });

    internal static readonly DefaultCompactJsonContext CaseInsensitive = new(new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true
    });
}
