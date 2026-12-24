using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WallArchivist.Services;

internal sealed record WallpaperHdExportPreferences
{
    public const int CurrentVersion = 1;

    public int Version { get; init; } = CurrentVersion;
    public string? LastExportDirectory { get; init; }
    public string? LastUnpackDirectory { get; init; }
    public ExportImageFormat ImageFormat { get; init; } = ExportImageFormat.Png;
    public ExportResolutionPreset ResolutionPreset { get; init; } = ExportResolutionPreset.Original;
    public int CustomWidth { get; init; } = 2560;
    public int CustomHeight { get; init; } = 1440;
    public bool ConvertTexToPng { get; init; } = true;
    public string UnpackFilter { get; init; } = "All";

    public WallpaperHdExportPreferences Normalize()
    {
        string filter = UnpackFilter switch
        {
            "All" or "Visual" or "Audio" or "Video" => UnpackFilter,
            _ => "All"
        };
        int w = CustomWidth is > 0 and <= WallpaperHdExporter.MaxCustomDimension ? CustomWidth : 2560;
        int h = CustomHeight is > 0 and <= WallpaperHdExporter.MaxCustomDimension ? CustomHeight : 1440;
        return new WallpaperHdExportPreferences
        {
            Version = CurrentVersion,
            LastExportDirectory = SanitizeDirectory(LastExportDirectory),
            LastUnpackDirectory = SanitizeDirectory(LastUnpackDirectory),
            ImageFormat = Enum.IsDefined(ImageFormat) ? ImageFormat : ExportImageFormat.Png,
            ResolutionPreset = Enum.IsDefined(ResolutionPreset) ? ResolutionPreset : ExportResolutionPreset.Original,
            CustomWidth = w,
            CustomHeight = h,
            ConvertTexToPng = ConvertTexToPng,
            UnpackFilter = filter
        };
    }

    private static string? SanitizeDirectory(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim();
        if (trimmed.Length > 512 || trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return null;
        return trimmed;
    }
}

/// <summary>
/// Persists last-used HD export and PKG unpack settings (directory, format, resolution, TEX conversion, filter)
/// inside <c>hd-export-preferences.json</c>.
/// </summary>
internal sealed class WallpaperHdExportPreferencesStore
{
    internal const string FileName = "hd-export-preferences.json";
    private const int MaxFileBytes = 64 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _filePath;
    private readonly object _gate = new();

    public WallpaperHdExportPreferencesStore()
        : this(LocalDataPaths.ProfileDirectory) { }

    public WallpaperHdExportPreferencesStore(string profileDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDirectory);
        _filePath = Path.Combine(Path.GetFullPath(profileDirectory), FileName);
    }

    public string FilePath => _filePath;

    public WallpaperHdExportPreferences Load()
    {
        lock (_gate)
        {
            try
            {
                var info = new FileInfo(_filePath);
                if (!info.Exists || info.Length == 0 || info.Length > MaxFileBytes)
                    return new WallpaperHdExportPreferences();
                using var fs = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var parsed = JsonSerializer.Deserialize<WallpaperHdExportPreferences>(fs, JsonOptions);
                if (parsed is null || parsed.Version != WallpaperHdExportPreferences.CurrentVersion)
                    return new WallpaperHdExportPreferences();
                return parsed.Normalize();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
            {
                System.Diagnostics.Debug.WriteLine($"WallpaperHdExportPreferencesStore.Load fallback ({_filePath}): {ex.Message}");
                return new WallpaperHdExportPreferences();
            }
        }
    }

    public bool Save(WallpaperHdExportPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var norm = preferences.Normalize();
        string json = JsonSerializer.Serialize(norm, JsonOptions);
        string temp = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        lock (_gate)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(temp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(temp, _filePath, overwrite: true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                System.Diagnostics.Debug.WriteLine($"WallpaperHdExportPreferencesStore write skipped ({_filePath}): {ex.Message}");
                return false;
            }
            finally
            {
                if (File.Exists(temp))
                {
                    try { File.Delete(temp); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }
    }

    private static ReadOnlySpan<byte> StripUtf8Bom(byte[] bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
            ? bytes.AsSpan(3)
            : bytes.AsSpan();

    public static byte[] MergeJsonBytes(byte[] localBytes, byte[] importedBytes)
    {
        try
        {
            var local = JsonSerializer.Deserialize<WallpaperHdExportPreferences>(StripUtf8Bom(localBytes), JsonOptions)?.Normalize();
            var imported = JsonSerializer.Deserialize<WallpaperHdExportPreferences>(StripUtf8Bom(importedBytes), JsonOptions)?.Normalize();
            if (local is null) return importedBytes;
            if (imported is null) return localBytes;

            var merged = local with
            {
                LastExportDirectory = string.IsNullOrWhiteSpace(local.LastExportDirectory)
                    ? imported.LastExportDirectory
                    : local.LastExportDirectory,
                LastUnpackDirectory = string.IsNullOrWhiteSpace(local.LastUnpackDirectory)
                    ? imported.LastUnpackDirectory
                    : local.LastUnpackDirectory
            };
            return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(merged.Normalize(), JsonOptions));
        }
        catch (JsonException)
        {
            return localBytes.Length > 0 ? localBytes : importedBytes;
        }
    }
}
