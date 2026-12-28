using System.Text.Json;
using System.Text.Json.Serialization;
using WallArchivist.Classification;

namespace WallArchivist.Services;

/// <summary>
/// Compile-time System.Text.Json metadata for app settings, theme cache/overrides/presets,
/// usage tracking, session state, library backups, personal data vault, and preset stores.
/// </summary>
[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    WriteIndented = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(AppearanceSettings))]
[JsonSerializable(typeof(ThemeCacheIndex))]
[JsonSerializable(typeof(Dictionary<string, WallpaperThemeOverride>))]
[JsonSerializable(typeof(PersistedUsageState))]
[JsonSerializable(typeof(ThemePresetDocument))]
[JsonSerializable(typeof(SessionState))]
[JsonSerializable(typeof(FollowedWallpaperSnapshot))]
[JsonSerializable(typeof(LibraryBackup))]
[JsonSerializable(typeof(LibraryBackupStore.PlaybackSettings))]
[JsonSerializable(typeof(Dictionary<string, string?>))]
[JsonSerializable(typeof(VaultManifest))]
[JsonSerializable(typeof(PersonalDataVaultService.BilibiliHarvestHistoryPayload))]
[JsonSerializable(typeof(PersonalDataVaultService.RandomDeckHistoryPayload))]
[JsonSerializable(typeof(WorkshopFilterPresetsDocument))]
[JsonSerializable(typeof(WallpaperHdExportPreferences))]
[JsonSerializable(typeof(WallpaperNamingPresetsDocument))]
[JsonSerializable(typeof(WallpaperFxStore.PersistedFxDocument))]
internal sealed partial class AppStoresJsonContext : JsonSerializerContext
{
    private static JsonSerializerOptions CreateCamelCaseIndentedOptions() => new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static JsonSerializerOptions CreateWebIndentedWithStringEnumsOptions() => new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters =
        {
            new JsonStringEnumConverter<ExportImageFormat>(),
            new JsonStringEnumConverter<ExportResolutionPreset>(),
            new JsonStringEnumConverter<WallpaperNamingMode>(),
            new JsonStringEnumConverter<FacetKind>()
        },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static readonly AppStoresJsonContext WebIndented = new(ClassificationJsonContext.CreateWebIndentedOptions());
    internal static readonly AppStoresJsonContext Vault = new(CreateCamelCaseIndentedOptions());
    internal static readonly AppStoresJsonContext FxStore = new(CreateCamelCaseIndentedOptions());
    internal static readonly AppStoresJsonContext HdExport = new(CreateWebIndentedWithStringEnumsOptions());
    internal static readonly AppStoresJsonContext NamingPresets = new(CreateWebIndentedWithStringEnumsOptions());
}

/// <summary>
/// Default PascalCase compact source-generated context for app-layer legacy sections (playback_config.json).
/// </summary>
[JsonSourceGenerationOptions]
[JsonSerializable(typeof(LibraryBackupStore.PlaybackSettings))]
internal sealed partial class AppStoresDefaultJsonContext : JsonSerializerContext
{
}
