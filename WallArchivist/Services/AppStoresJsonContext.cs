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
[JsonSerializable(typeof(WorkshopCreatorBookDocument))]
[JsonSerializable(typeof(WallpaperHdExportPreferences))]
[JsonSerializable(typeof(WallpaperNamingPresetsDocument))]
[JsonSerializable(typeof(WallpaperFxStore.PersistedFxDocument))]
[JsonSerializable(typeof(WallpaperFxProfile))]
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
/// Persisted playback configuration (playback_config.json) shared between MainViewModel and regression tests.
/// </summary>
internal sealed class PlaybackConfig
{
    public string? CurrentPlayingPlaylist { get; set; }
    public int PlayInterval { get; set; } = 300;
    public string PlayOrder { get; set; } = "Sequential";
    public bool IsPlaying { get; set; } = false;
    public int TargetMonitorIndex { get; set; } = -1;
}

/// <summary>
/// Default PascalCase source-generated context for app-layer stores
/// (playback_config.json, random-deck-history.json, wallpaper-config.json).
/// </summary>
[JsonSourceGenerationOptions]
[JsonSerializable(typeof(LibraryBackupStore.PlaybackSettings))]
[JsonSerializable(typeof(PlaybackConfig))]
[JsonSerializable(typeof(WallpaperUsageHistoryStore.PersistedPayload))]
[JsonSerializable(typeof(WallpaperConfigStore.PersistedState))]
internal sealed partial class AppStoresDefaultJsonContext : JsonSerializerContext
{
    internal static readonly AppStoresDefaultJsonContext Indented = new(new JsonSerializerOptions
    {
        WriteIndented = true
    });

    internal static readonly AppStoresDefaultJsonContext ConfigStore = new(new JsonSerializerOptions
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });
}
