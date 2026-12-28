using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using WallArchivist.Classification;

namespace WallArchivist.Services;

internal enum WallpaperConfigDisplayMode
{
    Floating = 0,
    Sidebar = 1
}

internal sealed class WallpaperConfigWindowPreferences
{
    public const double DefaultSurfaceOpacity = 0.40;
    public const double LegacyDefaultSurfaceOpacity = 0.78;

    public WallpaperConfigDisplayMode DisplayMode { get; set; } = WallpaperConfigDisplayMode.Floating;
    public double Opacity { get; set; } = DefaultSurfaceOpacity;
    // Valid surface range is 0..1 (default 0.40 for translucent liquid glass).
    [System.Text.Json.Serialization.JsonIgnore]
    public double SurfaceOpacity => double.IsFinite(Opacity) && Opacity is >= 0.0 and <= 1.0
        ? Opacity
        : DefaultSurfaceOpacity;
    public bool AutoCollapse { get; set; } = false;
    public bool AlwaysOnTop { get; set; } = true;
    public bool FollowSelection { get; set; } = true;
    public int WindowX { get; set; } = int.MinValue;
    public int WindowY { get; set; } = int.MinValue;
    public int WindowWidth { get; set; } = 424;
    public int WindowHeight { get; set; } = 780;
    public int SidebarWidth { get; set; } = 360;
}

internal sealed class WallpaperPropertyPreset
{
    public required string Name { get; set; }
    public Dictionary<string, JsonNode?> Properties { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool IsFromEngine { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

[Flags]
internal enum WallpaperConfigModuleMask
{
    None = 0,
    ColorAndFilter = 1 << 0,
    AlignmentAndZoom = 1 << 1,
    PlaybackAndAudio = 1 << 2,
    ParallaxAndMisc = 1 << 3,
    AllGeneral = ColorAndFilter | AlignmentAndZoom | PlaybackAndAudio | ParallaxAndMisc
}

internal enum WallpaperBatchTargetScope
{
    CurrentFilteredList = 0,
    CurrentSelection = 1,
    AspectRatioBucket = 2,
    EntireLibrary = 3
}

internal sealed class WallpaperBatchRequest
{
    public required WallpaperBatchTargetScope Scope { get; init; }
    public required WallpaperConfigModuleMask ModuleMask { get; init; }
    public required IReadOnlyDictionary<string, JsonNode?> SourceProperties { get; init; }
    public WallpaperAspectBucket TargetAspectBucket { get; init; } = WallpaperAspectBucket.Unknown;
    public IReadOnlyList<WallpaperInfo>? FilteredWallpapers { get; init; }
    public IReadOnlyList<WallpaperInfo>? SelectedWallpapers { get; init; }
    public IReadOnlyList<WallpaperInfo>? AllLibraryWallpapers { get; init; }
    public bool IncludeCurrentWallpaper { get; init; } = true;
    public string? ExcludeProjectJsonPath { get; init; }
    public int MonitorCount { get; init; } = 1;
    public int? SpecificMonitorIndex { get; init; }
}

internal sealed record WallpaperBatchTargetItem(
    WallpaperInfo Wallpaper,
    string WallpaperFileKey,
    WallpaperAspectInfo? AspectInfo = null);

internal sealed record WallpaperBatchDryRunPreview(
    WallpaperBatchTargetScope Scope,
    WallpaperConfigModuleMask ModuleMask,
    IReadOnlyList<WallpaperBatchTargetItem> Targets,
    IReadOnlyDictionary<string, JsonNode?> EffectivePropertiesToWrite,
    int SkippedMissingFiles,
    int SkippedNonMatchingAspect,
    int MonitorSlotsPerWallpaper)
{
    public int TargetWallpaperCount => Targets.Count;
    public int TotalPropertyWriteCount => Targets.Count * EffectivePropertiesToWrite.Count * MonitorSlotsPerWallpaper;
}

internal sealed record WallpaperBatchApplyResult(
    int UpdatedWallpapers,
    int UpdatedMonitorEntries,
    IReadOnlyList<string> AppliedPropertyKeys,
    string? BackupPath,
    bool Cancelled);

internal sealed class WallpaperConfigStore
{
    private const int MaxConfigBytes = 16 * 1024 * 1024;

    private static readonly JsonSerializerOptions StoreJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private sealed class PersistedState
    {
        public const int CurrentVersion = 2;
        public int Version { get; set; } = CurrentVersion;
        public WallpaperConfigWindowPreferences Preferences { get; set; } = new();
        public Dictionary<string, List<PersistedPreset>> PresetsByWallpaper { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Dictionary<string, JsonObject>> CachedValues { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<WallpaperFilterRecipe> FilterRecipes { get; set; } = [];
    }

    private sealed class PersistedPreset
    {
        public string Name { get; set; } = "";
        public JsonObject Properties { get; set; } = new();
        public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    }

    // Compact mtime+length cached read-only snapshot of WE config.json (avoids re-parsing 70KB+ JSON on every lookup).
    private sealed class EngineConfigSnapshot
    {
        public required string Path { get; init; }
        public required long WriteTicks { get; init; }
        public required long Length { get; init; }
        public required Dictionary<string, string> ActiveByMonitor { get; init; }
        public required Dictionary<string, Dictionary<string, Dictionary<string, JsonNode?>>> PropertiesByFile { get; init; }
        public required Dictionary<string, List<WallpaperPropertyPreset>> PresetsByFile { get; init; }
    }

    private static readonly object SnapshotGate = new();
    private static EngineConfigSnapshot? _cachedEngineSnapshot;

    private readonly string _storePath;
    private readonly object _gate = new();
    private PersistedState _state;

    public WallpaperConfigStore(string? profileDirectory = null)
    {
        string dir = string.IsNullOrWhiteSpace(profileDirectory) ? LocalDataPaths.ProfileDirectory : profileDirectory;
        _storePath = Path.Combine(dir, "wallpaper-config.json");
        _state = LoadState(_storePath);
    }

    public void ReloadFromDisk()
    {
        lock (_gate)
            _state = LoadState(_storePath);
        lock (SnapshotGate)
            _cachedEngineSnapshot = null;
    }

    public WallpaperConfigWindowPreferences GetPreferences()
    {
        lock (_gate)
        {
            var p = _state.Preferences;
            return new WallpaperConfigWindowPreferences
            {
                DisplayMode = p.DisplayMode,
                Opacity = double.IsFinite(p.Opacity)
                    ? Math.Clamp(p.Opacity, 0.0, 1.0)
                    : WallpaperConfigWindowPreferences.DefaultSurfaceOpacity,
                AutoCollapse = p.AutoCollapse,
                AlwaysOnTop = p.AlwaysOnTop,
                FollowSelection = p.FollowSelection,
                WindowX = p.WindowX,
                WindowY = p.WindowY,
                WindowWidth = Math.Clamp(p.WindowWidth, 300, 1200),
                WindowHeight = Math.Clamp(p.WindowHeight, 360, 1400),
                SidebarWidth = Math.Clamp(p.SidebarWidth, 300, 560)
            };
        }
    }

    public void SavePreferences(WallpaperConfigWindowPreferences prefs)
    {
        lock (_gate)
        {
            _state.Version = PersistedState.CurrentVersion;
            _state.Preferences = new WallpaperConfigWindowPreferences
            {
                DisplayMode = prefs.DisplayMode,
                Opacity = double.IsFinite(prefs.Opacity)
                    ? Math.Clamp(prefs.Opacity, 0.0, 1.0)
                    : WallpaperConfigWindowPreferences.DefaultSurfaceOpacity,
                AutoCollapse = prefs.AutoCollapse,
                AlwaysOnTop = prefs.AlwaysOnTop,
                FollowSelection = prefs.FollowSelection,
                WindowX = prefs.WindowX,
                WindowY = prefs.WindowY,
                WindowWidth = Math.Clamp(prefs.WindowWidth, 300, 1200),
                WindowHeight = Math.Clamp(prefs.WindowHeight, 360, 1400),
                SidebarWidth = Math.Clamp(prefs.SidebarWidth, 300, 560)
            };
            SaveStateLocked();
        }
    }

    public Dictionary<string, JsonNode?> LoadEffectiveValues(
        WallpaperConfigDocument document,
        int monitorIndex,
        string? engineConfigPath)
    {
        var values = document.CreateDefaultValues();
        string monitorKey = MonitorKey(monitorIndex);

        if (GetEngineSnapshot(engineConfigPath) is { } snap
            && snap.PropertiesByFile.TryGetValue(document.WallpaperFileKey, out var perMon))
        {
            if (!perMon.TryGetValue(monitorKey, out var engineProps))
                perMon.TryGetValue("Monitor0", out engineProps);
            if (engineProps is not null)
            {
                foreach (var (k, v) in engineProps)
                    values[k] = v?.DeepClone();
            }
        }

        lock (_gate)
        {
            if (_state.CachedValues.TryGetValue(document.WallpaperFileKey, out var cachedMon)
                && cachedMon.TryGetValue(monitorKey, out var savedObj))
            {
                foreach (var (k, v) in savedObj)
                    if (v is not null) values[k] = v.DeepClone();
            }
        }

        return values;
    }

    public void RememberValues(
        string wallpaperFileKey,
        int monitorIndex,
        IReadOnlyDictionary<string, JsonNode?> values,
        IReadOnlyDictionary<string, JsonNode?>? defaults = null,
        string? engineConfigPath = null)
    {
        string key = WallpaperConfigSchema.NormalizeFileKey(wallpaperFileKey);
        string monitorKey = MonitorKey(monitorIndex);

        // Diff against the effective baseline (defaults overlaid by WE config.json) so resetting a property
        // back to default when WE config.json holds a different value persists as an explicit override.
        Dictionary<string, JsonNode?>? baseline = null;
        if (defaults is not null)
        {
            baseline = new Dictionary<string, JsonNode?>(defaults, StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(engineConfigPath)
                && GetEngineSnapshot(engineConfigPath) is { } snap
                && snap.PropertiesByFile.TryGetValue(key, out var perMon))
            {
                if (!perMon.TryGetValue(monitorKey, out var engineProps))
                    perMon.TryGetValue("Monitor0", out engineProps);
                if (engineProps is not null)
                {
                    foreach (var (ek, ev) in engineProps)
                        baseline[ek] = ev;
                }
            }
        }

        // Store only values that differ from effective baseline when defaults are provided (shrinks state file & memory >70%).
        var obj = new JsonObject();
        foreach (var (k, v) in values)
        {
            if (v is null) continue;
            if (baseline is not null && baseline.TryGetValue(k, out var baseVal)
                && string.Equals(WallpaperConditionEvaluator.NodeToKeyString(v), WallpaperConditionEvaluator.NodeToKeyString(baseVal), StringComparison.OrdinalIgnoreCase))
                continue;
            obj[k] = v.DeepClone();
        }

        lock (_gate)
        {
            if (obj.Count == 0)
            {
                if (_state.CachedValues.TryGetValue(key, out var existing) && existing.Remove(monitorKey))
                {
                    if (existing.Count == 0) _state.CachedValues.Remove(key);
                    SaveStateLocked();
                }
                return;
            }

            if (!_state.CachedValues.TryGetValue(key, out var perMonitor))
            {
                perMonitor = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
                _state.CachedValues[key] = perMonitor;
            }
            perMonitor[monitorKey] = obj;
            SaveStateLocked();
        }
    }

    public void ClearRememberedValues(string wallpaperFileKey, int monitorIndex)
    {
        string key = WallpaperConfigSchema.NormalizeFileKey(wallpaperFileKey);
        string monitorKey = MonitorKey(monitorIndex);
        lock (_gate)
        {
            if (_state.CachedValues.TryGetValue(key, out var perMonitor) && perMonitor.Remove(monitorKey))
            {
                if (perMonitor.Count == 0) _state.CachedValues.Remove(key);
                SaveStateLocked();
            }
        }
    }

    public IReadOnlyList<WallpaperPropertyPreset> ListPresets(string wallpaperFileKey, string? engineConfigPath)
    {
        string key = WallpaperConfigSchema.NormalizeFileKey(wallpaperFileKey);
        var list = new List<WallpaperPropertyPreset>();
        var localNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        lock (_gate)
        {
            if (_state.PresetsByWallpaper.TryGetValue(key, out var localPresets))
            {
                foreach (var p in localPresets)
                {
                    var props = new Dictionary<string, JsonNode?>(p.Properties.Count, StringComparer.OrdinalIgnoreCase);
                    foreach (var (pk, pv) in p.Properties)
                        if (pv is not null) props[pk] = pv.DeepClone();
                    list.Add(new WallpaperPropertyPreset
                    {
                        Name = p.Name,
                        Properties = props,
                        IsFromEngine = false,
                        UpdatedAt = p.UpdatedAt
                    });
                    localNames.Add(p.Name);
                }
            }
        }

        if (GetEngineSnapshot(engineConfigPath) is { } snap
            && snap.PresetsByFile.TryGetValue(key, out var enginePresets))
        {
            foreach (var ep in enginePresets)
            {
                if (!localNames.Contains(ep.Name))
                    list.Add(ep);
            }
        }

        return list.OrderBy(p => p.IsFromEngine ? 1 : 0)
            .ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    public void SaveLocalPreset(string wallpaperFileKey, string presetName, IReadOnlyDictionary<string, JsonNode?> values)
    {
        string trimmed = presetName.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            throw new InvalidOperationException(UiText.Get("请输入预设名称。"));

        string key = WallpaperConfigSchema.NormalizeFileKey(wallpaperFileKey);
        var obj = new JsonObject();
        foreach (var (k, v) in values)
            if (v is not null) obj[k] = v.DeepClone();

        lock (_gate)
        {
            if (!_state.PresetsByWallpaper.TryGetValue(key, out var presets))
            {
                presets = [];
                _state.PresetsByWallpaper[key] = presets;
            }
            var existing = presets.FirstOrDefault(p => string.Equals(p.Name, trimmed, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                existing.Name = trimmed;
                existing.Properties = obj;
                existing.UpdatedAt = DateTimeOffset.UtcNow;
            }
            else
            {
                presets.Add(new PersistedPreset
                {
                    Name = trimmed,
                    Properties = obj,
                    UpdatedAt = DateTimeOffset.UtcNow
                });
            }
            SaveStateLocked();
        }
    }

    public bool RenameLocalPreset(string wallpaperFileKey, string oldName, string newName)
    {
        string trimmedNew = PresetBarState.NormalizeName(newName);
        if (trimmedNew.Length == 0)
            throw new InvalidOperationException(UiText.Get("请输入预设名称。"));

        string key = WallpaperConfigSchema.NormalizeFileKey(wallpaperFileKey);
        lock (_gate)
        {
            if (!_state.PresetsByWallpaper.TryGetValue(key, out var presets)) return false;
            var existing = presets.FirstOrDefault(p => string.Equals(p.Name, oldName, StringComparison.OrdinalIgnoreCase));
            if (existing is null) return false;
            if (presets.Any(p => !ReferenceEquals(p, existing) && string.Equals(p.Name, trimmedNew, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(UiText.Get("已存在同名预设。"));

            existing.Name = trimmedNew;
            existing.UpdatedAt = DateTimeOffset.UtcNow;
            SaveStateLocked();
            return true;
        }
    }

    public bool DeleteLocalPreset(string wallpaperFileKey, string presetName)
    {
        string key = WallpaperConfigSchema.NormalizeFileKey(wallpaperFileKey);
        lock (_gate)
        {
            if (!_state.PresetsByWallpaper.TryGetValue(key, out var presets)) return false;
            int removed = presets.RemoveAll(p => string.Equals(p.Name, presetName, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                if (presets.Count == 0) _state.PresetsByWallpaper.Remove(key);
                SaveStateLocked();
                return true;
            }
            return false;
        }
    }

    // ----------------- Named Custom Filter Recipes CRUD -----------------

    public IReadOnlyList<WallpaperFilterRecipe> ListFilterRecipes()
    {
        lock (_gate)
        {
            if (_state.FilterRecipes is not { Count: > 0 })
                return [];

            return _state.FilterRecipes
                .Select(r => r.CloneNormalized())
                .OrderByDescending(r => r.UpdatedUtc)
                .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }
    }

    public WallpaperFilterRecipe SaveFilterRecipe(WallpaperFilterRecipe recipe)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        var normalized = recipe.CloneNormalized();
        if (string.IsNullOrWhiteSpace(normalized.Name))
            throw new InvalidOperationException(UiText.Get("请输入预设名称。"));

        var now = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            _state.FilterRecipes ??= [];
            int byId = _state.FilterRecipes.FindIndex(r =>
                string.Equals(r.Id, normalized.Id, StringComparison.OrdinalIgnoreCase));
            int byName = _state.FilterRecipes.FindIndex(r =>
                string.Equals(r.Name, normalized.Name, StringComparison.OrdinalIgnoreCase));

            if (byId >= 0)
            {
                if (byName >= 0 && byName != byId)
                    throw new InvalidOperationException(UiText.Format($"已存在同名自定义滤镜“{normalized.Name}”，请使用其他名称。"));

                var prev = _state.FilterRecipes[byId];
                normalized.Id = string.IsNullOrWhiteSpace(prev.Id) ? normalized.Id : prev.Id;
                normalized.CreatedUtc = prev.CreatedUtc == default ? now : prev.CreatedUtc;
                normalized.UpdatedUtc = now;
                _state.FilterRecipes[byId] = normalized;
            }
            else if (byName >= 0)
            {
                var prev = _state.FilterRecipes[byName];
                normalized.Id = string.IsNullOrWhiteSpace(prev.Id) ? normalized.Id : prev.Id;
                normalized.CreatedUtc = prev.CreatedUtc == default ? now : prev.CreatedUtc;
                normalized.UpdatedUtc = now;
                _state.FilterRecipes[byName] = normalized;
            }
            else
            {
                normalized.CreatedUtc = normalized.CreatedUtc == default ? now : normalized.CreatedUtc;
                normalized.UpdatedUtc = now;
                _state.FilterRecipes.Add(normalized);
            }

            SaveStateLocked();
            return normalized.CloneNormalized();
        }
    }

    public bool DeleteFilterRecipe(string idOrName)
    {
        if (string.IsNullOrWhiteSpace(idOrName)) return false;
        string trimmed = idOrName.Trim();
        lock (_gate)
        {
            if (_state.FilterRecipes is not { Count: > 0 }) return false;
            int removed = _state.FilterRecipes.RemoveAll(r =>
                string.Equals(r.Id, trimmed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(r.Name, trimmed, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                SaveStateLocked();
                return true;
            }
            return false;
        }
    }

    public Dictionary<string, JsonNode?> ApplyFilterRecipeToConfig(
        WallpaperFilterRecipe recipe,
        IDictionary<string, JsonNode?> targetValues) =>
        WallpaperColorFilters.ApplyToConfig(recipe, targetValues);

    // ----------------- Modular & Scoped Batch Preset Engine -----------------

    private static readonly string[] ColorAndFilterKeys =
        ["wec_e", "wec_brs", "wec_con", "wec_sa", "wec_hue", "wcc_v", "wcc_amt"];

    private static readonly string[] AlignmentAndZoomKeys =
        ["alignment", "alignmentposition", "alignmentx", "alignmenty", "alignmentz", "alignmentfliph"];

    private static readonly string[] PlaybackAndAudioKeys =
        ["volume", "rate", "audiorecording"];

    private static readonly string[] ParallaxAndMiscKeys =
        ["cameraparallax"];

    public static IReadOnlyList<string> GetKeysForModuleMask(WallpaperConfigModuleMask mask)
    {
        if (mask == WallpaperConfigModuleMask.None) return [];
        var list = new List<string>(17);
        if (mask.HasFlag(WallpaperConfigModuleMask.ColorAndFilter)) list.AddRange(ColorAndFilterKeys);
        if (mask.HasFlag(WallpaperConfigModuleMask.AlignmentAndZoom)) list.AddRange(AlignmentAndZoomKeys);
        if (mask.HasFlag(WallpaperConfigModuleMask.PlaybackAndAudio)) list.AddRange(PlaybackAndAudioKeys);
        if (mask.HasFlag(WallpaperConfigModuleMask.ParallaxAndMisc)) list.AddRange(ParallaxAndMiscKeys);
        return list;
    }

    public static Dictionary<string, JsonNode?> ExtractModuleProperties(
        IReadOnlyDictionary<string, JsonNode?> sourceValues,
        WallpaperConfigModuleMask mask)
    {
        var result = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase);
        if (sourceValues is null || mask == WallpaperConfigModuleMask.None) return result;

        foreach (string key in GetKeysForModuleMask(mask))
        {
            if (sourceValues.TryGetValue(key, out var val) && val is not null)
                result[key] = val.DeepClone();
        }
        return result;
    }

    public static WallpaperBatchDryRunPreview BuildBatchDryRunPreview(
        WallpaperBatchRequest request,
        WallpaperAspectClassifier? aspectClassifier = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<WallpaperInfo> candidates = request.Scope switch
        {
            WallpaperBatchTargetScope.CurrentFilteredList => request.FilteredWallpapers ?? [],
            WallpaperBatchTargetScope.CurrentSelection => request.SelectedWallpapers ?? [],
            WallpaperBatchTargetScope.AspectRatioBucket => request.AllLibraryWallpapers ?? request.FilteredWallpapers ?? [],
            WallpaperBatchTargetScope.EntireLibrary => request.AllLibraryWallpapers ?? [],
            _ => []
        };

        var effectiveProps = ExtractModuleProperties(request.SourceProperties, request.ModuleMask);
        var targets = new List<WallpaperBatchTargetItem>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? excludePath = !request.IncludeCurrentWallpaper && !string.IsNullOrWhiteSpace(request.ExcludeProjectJsonPath)
            ? Path.GetFullPath(request.ExcludeProjectJsonPath)
            : null;
        var classifier = aspectClassifier ?? WallpaperAspectClassifier.Shared;

        int skippedMissing = 0;
        int skippedAspect = 0;

        foreach (var wp in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(wp.ProjectJsonPath) || !File.Exists(wp.ProjectJsonPath))
            {
                skippedMissing++;
                continue;
            }

            if (excludePath is not null
                && string.Equals(Path.GetFullPath(wp.ProjectJsonPath), excludePath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            WallpaperAspectInfo? aspectInfo = null;
            if (request.Scope == WallpaperBatchTargetScope.AspectRatioBucket)
            {
                var classified = classifier.Classify(wp);
                if (classified.Bucket != request.TargetAspectBucket)
                {
                    skippedAspect++;
                    continue;
                }
                aspectInfo = classified;
            }

            string? fileKey = TryResolveWallpaperFileKeyFast(wp.ProjectJsonPath);
            if (string.IsNullOrWhiteSpace(fileKey))
            {
                skippedMissing++;
                continue;
            }

            if (seenKeys.Add(fileKey))
                targets.Add(new WallpaperBatchTargetItem(wp, fileKey, aspectInfo));
        }

        int monitorSlots = request.SpecificMonitorIndex is >= 0 ? 1 : Math.Max(1, request.MonitorCount);
        return new WallpaperBatchDryRunPreview(
            request.Scope,
            request.ModuleMask,
            targets,
            effectiveProps,
            skippedMissing,
            skippedAspect,
            monitorSlots);
    }

    internal static int ApplyBatchToEngineJson(
        JsonObject wprops,
        WallpaperBatchDryRunPreview preview,
        int? specificMonitorIndex = null,
        int monitorCount = 1,
        CancellationToken cancellationToken = default)
    {
        if (preview.Targets.Count == 0 || preview.EffectivePropertiesToWrite.Count == 0)
            return 0;

        int updatedMonitors = 0;
        int monTotal = Math.Max(1, monitorCount);

        foreach (var target in preview.Targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string targetNorm = WallpaperConfigSchema.NormalizeFileKey(target.WallpaperFileKey);

            if (specificMonitorIndex is { } monIdx and >= 0)
            {
                MergeMonitorProperties(wprops, targetNorm, MonitorKey(monIdx), preview.EffectivePropertiesToWrite);
                updatedMonitors++;
            }
            else
            {
                for (int m = 0; m < monTotal; m++)
                {
                    MergeMonitorProperties(wprops, targetNorm, MonitorKey(m), preview.EffectivePropertiesToWrite);
                    updatedMonitors++;
                }
            }
        }

        return updatedMonitors;
    }

    /// <summary>
    /// Applies a modular, scoped batch update directly to an isolated WE config.json file with atomic backup.
    /// Ideal for offline sync when WE is closed and for unit tests without touching the live WE process.
    /// </summary>
    public Task<WallpaperBatchApplyResult> ApplyBatchToConfigFileAsync(
        string configPath,
        WallpaperBatchRequest request,
        WallpaperAspectClassifier? aspectClassifier = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        ArgumentNullException.ThrowIfNull(request);

        return Task.Run(() =>
        {
            var preview = BuildBatchDryRunPreview(request, aspectClassifier, cancellationToken);
            if (preview.TargetWallpaperCount == 0 || preview.EffectivePropertiesToWrite.Count == 0)
            {
                return new WallpaperBatchApplyResult(
                    UpdatedWallpapers: 0,
                    UpdatedMonitorEntries: 0,
                    AppliedPropertyKeys: preview.EffectivePropertiesToWrite.Keys.ToArray(),
                    BackupPath: null,
                    Cancelled: false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var (root, profile) = ReadMutableEngineProfile(configPath);
            if (root is null || profile is null)
                throw new InvalidDataException(UiText.Get("Wallpaper Engine 配置格式无法识别。"));

            var wprops = EnsureObject(profile, "wproperties");
            int updatedMonitors = ApplyBatchToEngineJson(
                wprops, preview, request.SpecificMonitorIndex, request.MonitorCount, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            string serialized = root.ToJsonString(ClassificationRules.JsonOptions);
            ClassificationStore.WriteAtomic(configPath, serialized, keepBackup: true);
            lock (SnapshotGate) { _cachedEngineSnapshot = null; }

            UpdateLocalCacheForBatch(preview, request.SpecificMonitorIndex, request.MonitorCount);

            string backupPath = configPath + ".previous";
            return new WallpaperBatchApplyResult(
                UpdatedWallpapers: preview.TargetWallpaperCount,
                UpdatedMonitorEntries: updatedMonitors,
                AppliedPropertyKeys: preview.EffectivePropertiesToWrite.Keys.ToArray(),
                BackupPath: File.Exists(backupPath) ? backupPath : null,
                Cancelled: false);
        }, cancellationToken);
    }

    /// <summary>
    /// Modular, scoped batch-apply into live Wallpaper Engine config.json (safe shutdown, mutex, atomic backup, silent restart).
    /// </summary>
    public async Task<WallpaperBatchApplyResult> ApplyBatchToWallpaperEngineAsync(
        string engineExecutable,
        WallpaperBatchRequest request,
        string? currentWallpaperFileKey = null,
        int currentMonitorIndex = 0,
        IReadOnlyDictionary<string, JsonNode?>? currentValues = null,
        WallpaperAspectClassifier? aspectClassifier = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(engineExecutable);
        ArgumentNullException.ThrowIfNull(request);

        var preview = await Task.Run(
            () => BuildBatchDryRunPreview(request, aspectClassifier, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        if (preview.TargetWallpaperCount == 0 || preview.EffectivePropertiesToWrite.Count == 0)
        {
            return new WallpaperBatchApplyResult(
                UpdatedWallpapers: 0,
                UpdatedMonitorEntries: 0,
                AppliedPropertyKeys: preview.EffectivePropertiesToWrite.Keys.ToArray(),
                BackupPath: null,
                Cancelled: false);
        }

        var playlists = new WallpaperEnginePlaylists(engineExecutable);
        string configPath = playlists.ConfigPath;

        string? restartExe = playlists.IsRunning()
            ? await GracefullyCloseEngineForWriteAsync(playlists, cancellationToken).ConfigureAwait(false)
            : null;

        try
        {
            using var mutex = new Mutex(false, playlists.WriteMutexName);
            bool acquired = false;
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromSeconds(5));
                if (!acquired)
                    throw new TimeoutException(UiText.Get("另一个操作正在保存 Wallpaper Engine 配置，请稍后重试。"));
            }
            catch (AbandonedMutexException) { acquired = true; }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (playlists.IsRunning())
                    throw new InvalidOperationException(UiText.Get("Wallpaper Engine 仍在运行，请退出后重试。"));

                var (root, profile) = ReadMutableEngineProfile(configPath);
                if (root is null || profile is null)
                    throw new InvalidDataException(UiText.Get("Wallpaper Engine 配置格式无法识别。"));

                var wprops = EnsureObject(profile, "wproperties");
                if (request.IncludeCurrentWallpaper
                    && !string.IsNullOrWhiteSpace(currentWallpaperFileKey)
                    && currentValues is { Count: > 0 })
                {
                    string normCurrent = WallpaperConfigSchema.NormalizeFileKey(currentWallpaperFileKey);
                    bool currentIsInBatch = preview.Targets.Any(t =>
                        string.Equals(WallpaperConfigSchema.NormalizeFileKey(t.WallpaperFileKey), normCurrent, StringComparison.OrdinalIgnoreCase));
                    if (currentIsInBatch)
                    {
                        WriteMonitorProperties(
                            wprops,
                            normCurrent,
                            MonitorKey(currentMonitorIndex),
                            currentValues);
                    }
                }

                int updatedMonitors = ApplyBatchToEngineJson(
                    wprops, preview, request.SpecificMonitorIndex, request.MonitorCount, cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();
                string serialized = root.ToJsonString(ClassificationRules.JsonOptions);
                if (playlists.IsRunning())
                    throw new InvalidOperationException(UiText.Get("Wallpaper Engine 已重新打开，请退出后重试。"));

                ClassificationStore.WriteAtomic(configPath, serialized, keepBackup: true);
                lock (SnapshotGate) { _cachedEngineSnapshot = null; }

                UpdateLocalCacheForBatch(preview, request.SpecificMonitorIndex, request.MonitorCount);

                string backupPath = configPath + ".previous";
                return new WallpaperBatchApplyResult(
                    UpdatedWallpapers: preview.TargetWallpaperCount,
                    UpdatedMonitorEntries: updatedMonitors,
                    AppliedPropertyKeys: preview.EffectivePropertiesToWrite.Keys.ToArray(),
                    BackupPath: File.Exists(backupPath) ? backupPath : null,
                    Cancelled: false);
            }
            finally
            {
                if (acquired) mutex.ReleaseMutex();
            }
        }
        finally
        {
            if (restartExe is not null && !playlists.IsRunning())
            {
                using var process = Process.Start(new ProcessStartInfo(restartExe)
                {
                    WorkingDirectory = Path.GetDirectoryName(restartExe)!,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    ArgumentList = { "-silent" }
                });
            }
        }
    }

    private void UpdateLocalCacheForBatch(
        WallpaperBatchDryRunPreview preview,
        int? specificMonitorIndex,
        int monitorCount)
    {
        if (preview.Targets.Count == 0 || preview.EffectivePropertiesToWrite.Count == 0) return;

        int monTotal = Math.Max(1, monitorCount);
        lock (_gate)
        {
            bool changed = false;
            foreach (var target in preview.Targets)
            {
                string key = WallpaperConfigSchema.NormalizeFileKey(target.WallpaperFileKey);
                if (!_state.CachedValues.TryGetValue(key, out var perMonitor)) continue;

                if (specificMonitorIndex is { } monIdx and >= 0)
                {
                    string monKey = MonitorKey(monIdx);
                    if (perMonitor.TryGetValue(monKey, out var cachedObj))
                    {
                        foreach (var (pk, pv) in preview.EffectivePropertiesToWrite)
                            if (pv is not null) cachedObj[pk] = pv.DeepClone();
                        changed = true;
                    }
                }
                else
                {
                    for (int m = 0; m < monTotal; m++)
                    {
                        string monKey = MonitorKey(m);
                        if (perMonitor.TryGetValue(monKey, out var cachedObj))
                        {
                            foreach (var (pk, pv) in preview.EffectivePropertiesToWrite)
                                if (pv is not null) cachedObj[pk] = pv.DeepClone();
                            changed = true;
                        }
                    }
                }
            }

            if (changed) SaveStateLocked();
        }
    }

    private static string? TryResolveWallpaperFileKeyFast(string projectJsonPath)
    {
        try
        {
            string fullPath = Path.GetFullPath(projectJsonPath);
            string dir = Path.GetDirectoryName(fullPath)!;
            using var stream = File.OpenRead(fullPath);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;

            string rawType = doc.RootElement.TryGetProperty("type", out var tp) && tp.ValueKind == JsonValueKind.String
                ? tp.GetString()?.Trim().ToLowerInvariant() ?? ""
                : "";
            if (string.IsNullOrEmpty(rawType))
                rawType = doc.RootElement.TryGetProperty("preset", out _) ? "preset" : "scene";

            return WallpaperConfigSchema.ResolveWallpaperFileKey(fullPath, dir, doc.RootElement, rawType);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public static string? ReadActiveWallpaperFile(string? engineConfigPath, int monitorIndex)
    {
        if (GetEngineSnapshot(engineConfigPath) is not { } snap) return null;
        string monKey = MonitorKey(monitorIndex);
        if (snap.ActiveByMonitor.TryGetValue(monKey, out var active)) return active;
        return snap.ActiveByMonitor.Values.FirstOrDefault();
    }

    public async Task SyncToWallpaperEngineAsync(
        string engineExecutable,
        string wallpaperFileKey,
        int monitorIndex,
        IReadOnlyDictionary<string, JsonNode?> currentValues,
        IReadOnlyList<WallpaperPropertyPreset>? presetsToSync = null,
        IReadOnlyList<string>? applyToAllFileKeys = null,
        IReadOnlyDictionary<string, JsonNode?>? applyToAllProperties = null,
        int monitorCount = 1,
        CancellationToken cancellationToken = default)
    {
        var playlists = new WallpaperEnginePlaylists(engineExecutable);
        string configPath = playlists.ConfigPath;
        string normalizedKey = WallpaperConfigSchema.NormalizeFileKey(wallpaperFileKey);
        string monKey = MonitorKey(monitorIndex);

        string? restartExe = playlists.IsRunning()
            ? await GracefullyCloseEngineForWriteAsync(playlists, cancellationToken).ConfigureAwait(false)
            : null;

        try
        {
            using var mutex = new Mutex(false, playlists.WriteMutexName);
            bool acquired = false;
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromSeconds(5));
                if (!acquired)
                    throw new TimeoutException(UiText.Get("另一个操作正在保存 Wallpaper Engine 配置，请稍后重试。"));
            }
            catch (AbandonedMutexException) { acquired = true; }

            try
            {
                if (playlists.IsRunning())
                    throw new InvalidOperationException(UiText.Get("Wallpaper Engine 仍在运行，请退出后重试。"));

                var (root, profile) = ReadMutableEngineProfile(configPath);
                if (root is null || profile is null)
                    throw new InvalidDataException(UiText.Get("Wallpaper Engine 配置格式无法识别。"));

                var wprops = EnsureObject(profile, "wproperties");
                WriteMonitorProperties(wprops, normalizedKey, monKey, currentValues);

                if (presetsToSync is { Count: > 0 })
                {
                    var general = EnsureObject(profile, "general");
                    var wpresets = EnsureObject(general, "wpresets");
                    MergePresetsIntoEngine(wpresets, normalizedKey, presetsToSync);
                }

                if (applyToAllFileKeys is { Count: > 0 } && applyToAllProperties is { Count: > 0 })
                {
                    int monTotal = Math.Max(1, monitorCount);
                    foreach (string targetFile in applyToAllFileKeys)
                    {
                        string targetNorm = WallpaperConfigSchema.NormalizeFileKey(targetFile);
                        for (int m = 0; m < monTotal; m++)
                            MergeMonitorProperties(wprops, targetNorm, MonitorKey(m), applyToAllProperties);
                    }
                }

                string serialized = root.ToJsonString(ClassificationRules.JsonOptions);
                if (playlists.IsRunning())
                    throw new InvalidOperationException(UiText.Get("Wallpaper Engine 已重新打开，请退出后重试。"));

                ClassificationStore.WriteAtomic(configPath, serialized, keepBackup: true);
                lock (SnapshotGate) { _cachedEngineSnapshot = null; }
            }
            finally
            {
                if (acquired) mutex.ReleaseMutex();
            }
        }
        finally
        {
            if (restartExe is not null && !playlists.IsRunning())
            {
                using var process = Process.Start(new ProcessStartInfo(restartExe)
                {
                    WorkingDirectory = Path.GetDirectoryName(restartExe)!,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    ArgumentList = { "-silent" }
                });
            }
        }
    }

    internal static void WriteMonitorProperties(
        JsonObject wprops,
        string normalizedKey,
        string monitorKey,
        IReadOnlyDictionary<string, JsonNode?> values)
    {
        var fileObj = EnsureFileKeyObject(wprops, normalizedKey);
        var monObj = new JsonObject();
        foreach (var (k, v) in values)
            if (v is not null) monObj[k] = v.DeepClone();
        RemovePropertyIgnoreCase(fileObj, monitorKey);
        fileObj[monitorKey] = monObj;
    }

    internal static void MergeMonitorProperties(
        JsonObject wprops,
        string normalizedKey,
        string monitorKey,
        IReadOnlyDictionary<string, JsonNode?> values)
    {
        var fileObj = EnsureFileKeyObject(wprops, normalizedKey);
        var monObj = FindPropertyIgnoreCase(fileObj, monitorKey) as JsonObject;
        if (monObj is null)
        {
            monObj = new JsonObject();
            RemovePropertyIgnoreCase(fileObj, monitorKey);
            fileObj[monitorKey] = monObj;
        }
        foreach (var (k, v) in values)
            if (v is not null) monObj[k] = v.DeepClone();
    }

    internal static void MergePresetsIntoEngine(
        JsonObject wpresets,
        string normalizedKey,
        IReadOnlyList<WallpaperPropertyPreset> presets)
    {
        var fileObj = EnsureFileKeyObject(wpresets, normalizedKey);
        var arr = fileObj["presets"] as JsonArray;
        if (arr is null)
        {
            arr = new JsonArray();
            fileObj["presets"] = arr;
        }

        foreach (var preset in presets.Where(p => !p.IsFromEngine))
        {
            var propsObj = new JsonObject();
            foreach (var (k, v) in preset.Properties)
                if (v is not null) propsObj[k] = v.DeepClone();

            var existing = arr.OfType<JsonObject>()
                .FirstOrDefault(o => o["name"] is JsonValue nv && nv.TryGetValue<string>(out var n)
                    && string.Equals(n, preset.Name, StringComparison.OrdinalIgnoreCase));

            if (existing is not null)
            {
                existing["name"] = preset.Name;
                existing["properties"] = propsObj;
            }
            else
            {
                arr.Add(new JsonObject { ["name"] = preset.Name, ["properties"] = propsObj });
            }
        }
    }

    private static EngineConfigSnapshot? GetEngineSnapshot(string? engineConfigPath)
    {
        if (string.IsNullOrWhiteSpace(engineConfigPath)) return null;
        try
        {
            var info = new FileInfo(engineConfigPath);
            if (!info.Exists || info.Length == 0 || info.Length > MaxConfigBytes) return null;
            long ticks = info.LastWriteTimeUtc.Ticks;
            long length = info.Length;

            lock (SnapshotGate)
            {
                if (_cachedEngineSnapshot is { } cached
                    && string.Equals(cached.Path, engineConfigPath, StringComparison.OrdinalIgnoreCase)
                    && cached.WriteTicks == ticks && cached.Length == length)
                {
                    return cached;
                }
            }

            var parsed = ParseEngineSnapshot(engineConfigPath, ticks, length);
            if (parsed is not null)
            {
                lock (SnapshotGate) { _cachedEngineSnapshot = parsed; }
            }
            return parsed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            Debug.WriteLine($"GetEngineSnapshot failed: {ex.Message}");
            return null;
        }
    }

    private static EngineConfigSnapshot? ParseEngineSnapshot(string path, long ticks, long length)
    {
        using var stream = OpenSharedReadWithRetry(path);
        using var doc = JsonDocument.Parse(stream);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;

        JsonElement profile = default;
        bool foundProfile = false;
        foreach (var entry in doc.RootElement.EnumerateObject())
        {
            if (entry.Name.Equals(Environment.UserName, StringComparison.OrdinalIgnoreCase)
                && entry.Value.ValueKind == JsonValueKind.Object)
            {
                profile = entry.Value;
                foundProfile = true;
                break;
            }
        }
        if (!foundProfile) return null;

        var activeByMon = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var propsByFile = new Dictionary<string, Dictionary<string, Dictionary<string, JsonNode?>>>(StringComparer.OrdinalIgnoreCase);
        var presetsByFile = new Dictionary<string, List<WallpaperPropertyPreset>>(StringComparer.OrdinalIgnoreCase);

        if (profile.TryGetProperty("general", out var general) && general.ValueKind == JsonValueKind.Object)
        {
            if (general.TryGetProperty("wallpaperconfig", out var wpCfg) && wpCfg.ValueKind == JsonValueKind.Object
                && wpCfg.TryGetProperty("selectedwallpapers", out var selected) && selected.ValueKind == JsonValueKind.Object)
            {
                foreach (var mon in selected.EnumerateObject())
                {
                    if (mon.Value.ValueKind == JsonValueKind.Object
                        && mon.Value.TryGetProperty("file", out var f) && f.ValueKind == JsonValueKind.String
                        && f.GetString() is { Length: > 0 } filePath)
                    {
                        activeByMon[mon.Name] = WallpaperConfigSchema.NormalizeFileKey(filePath);
                    }
                }
            }

            if (general.TryGetProperty("wpresets", out var wpresets) && wpresets.ValueKind == JsonValueKind.Object)
            {
                foreach (var fileEntry in wpresets.EnumerateObject())
                {
                    if (fileEntry.Value.ValueKind != JsonValueKind.Object
                        || !fileEntry.Value.TryGetProperty("presets", out var arr) || arr.ValueKind != JsonValueKind.Array)
                        continue;

                    var list = new List<WallpaperPropertyPreset>();
                    foreach (var item in arr.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        if (!item.TryGetProperty("name", out var nElem) || nElem.ValueKind != JsonValueKind.String) continue;
                        string? name = nElem.GetString();
                        if (string.IsNullOrWhiteSpace(name)) continue;

                        var pMap = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase);
                        if (item.TryGetProperty("properties", out var po) && po.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var kv in po.EnumerateObject())
                                pMap[kv.Name] = WallpaperConfigSchema.ToJsonNode(kv.Value);
                        }
                        list.Add(new WallpaperPropertyPreset { Name = name, Properties = pMap, IsFromEngine = true });
                    }
                    if (list.Count > 0)
                        presetsByFile[WallpaperConfigSchema.NormalizeFileKey(fileEntry.Name)] = list;
                }
            }
        }

        if (profile.TryGetProperty("wproperties", out var wprops) && wprops.ValueKind == JsonValueKind.Object)
        {
            foreach (var fileEntry in wprops.EnumerateObject())
            {
                if (fileEntry.Value.ValueKind != JsonValueKind.Object) continue;
                var monMap = new Dictionary<string, Dictionary<string, JsonNode?>>(StringComparer.OrdinalIgnoreCase);
                foreach (var monEntry in fileEntry.Value.EnumerateObject())
                {
                    if (monEntry.Value.ValueKind != JsonValueKind.Object) continue;
                    var kvMap = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase);
                    foreach (var prop in monEntry.Value.EnumerateObject())
                        kvMap[prop.Name] = WallpaperConfigSchema.ToJsonNode(prop.Value);
                    monMap[monEntry.Name] = kvMap;
                }
                if (monMap.Count > 0)
                    propsByFile[WallpaperConfigSchema.NormalizeFileKey(fileEntry.Name)] = monMap;
            }
        }

        return new EngineConfigSnapshot
        {
            Path = path,
            WriteTicks = ticks,
            Length = length,
            ActiveByMonitor = activeByMon,
            PropertiesByFile = propsByFile,
            PresetsByFile = presetsByFile
        };
    }

    private static FileStream OpenSharedReadWithRetry(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (IOException) when (attempt < 3)
            {
                Thread.Sleep(40);
            }
        }
    }

    private static (JsonObject? Root, JsonObject? Profile) ReadMutableEngineProfile(string configPath)
    {
        using var stream = OpenSharedReadWithRetry(configPath);
        if (stream.Length == 0 || stream.Length > MaxConfigBytes)
            throw new InvalidDataException("Wallpaper Engine config.json size out of range.");
        if (JsonNode.Parse(stream) is not JsonObject root) return (null, null);
        var profile = root.FirstOrDefault(e => e.Key.Equals(Environment.UserName, StringComparison.OrdinalIgnoreCase)).Value as JsonObject;
        return (root, profile);
    }

    private static async Task<string> GracefullyCloseEngineForWriteAsync(WallpaperEnginePlaylists playlists, CancellationToken cancellationToken)
    {
        string directory = Path.GetDirectoryName(playlists.ConfigPath)!;
        nint tray = FindWindow("WPETrayWindow", null);
        if (tray == 0 || GetWindowThreadProcessId(tray, out uint pid) == 0)
            throw new InvalidOperationException(UiText.Get("无法安全关闭 Wallpaper Engine，请先从托盘手动退出后再同步。"));

        using var engine = Process.GetProcessById((int)pid);
        string? path = TryGetProcessPath(engine, out bool denied);
        if (denied || path is null || !new[] { "wallpaper32.exe", "wallpaper64.exe" }.Any(name =>
            StringComparer.OrdinalIgnoreCase.Equals(Path.Combine(directory, name), path)))
            throw new InvalidOperationException(UiText.Get("无法安全关闭 Wallpaper Engine，请先从托盘手动退出后再同步。"));

        foreach (string name in new[] { "wallpaperui", "ui32", "ui64" })
        {
            var editors = Process.GetProcessesByName(name);
            try
            {
                foreach (var editor in editors)
                {
                    string? editorPath = TryGetProcessPath(editor, out bool editorDenied);
                    if (editorDenied || editorPath?.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) == true)
                        throw new InvalidOperationException(UiText.Get("请先关闭 Wallpaper Engine 主界面或编辑器窗口后再同步。"));
                }
            }
            finally { foreach (var editor in editors) editor.Dispose(); }
        }

        if (!PostMessage(tray, 0x0010 /* WM_CLOSE */, 0, 0))
            throw new InvalidOperationException(UiText.Get("无法向 Wallpaper Engine 发送关闭指令。"));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await engine.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        await playlists.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        return path;
    }

    private static string? TryGetProcessPath(Process process, out bool accessDenied)
    {
        accessDenied = false;
        try { return process.MainModule?.FileName; }
        catch (InvalidOperationException) { return null; }
        catch (Win32Exception) { accessDenied = true; return null; }
    }

    private static JsonObject EnsureObject(JsonObject parent, string key)
    {
        if (parent[key] is JsonObject obj) return obj;
        var created = new JsonObject();
        parent[key] = created;
        return created;
    }

    private static JsonObject? FindFileKeyObject(JsonObject container, string wallpaperFileKey)
    {
        string normalized = WallpaperConfigSchema.NormalizeFileKey(wallpaperFileKey);
        foreach (var (k, v) in container)
            if (v is JsonObject obj && string.Equals(WallpaperConfigSchema.NormalizeFileKey(k), normalized, StringComparison.OrdinalIgnoreCase))
                return obj;
        return null;
    }

    private static JsonObject EnsureFileKeyObject(JsonObject container, string normalizedKey)
    {
        if (FindFileKeyObject(container, normalizedKey) is { } existing) return existing;
        var created = new JsonObject();
        container[normalizedKey] = created;
        return created;
    }

    private static JsonNode? FindPropertyIgnoreCase(JsonObject obj, string key)
    {
        if (obj.TryGetPropertyValue(key, out var direct)) return direct;
        foreach (var (k, v) in obj)
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) return v;
        return null;
    }

    private static void RemovePropertyIgnoreCase(JsonObject obj, string key)
    {
        string? existingKey = obj.Select(kv => kv.Key).FirstOrDefault(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
        if (existingKey is not null) obj.Remove(existingKey);
    }

    internal static string MonitorKey(int monitorIndex) => $"Monitor{Math.Max(0, monitorIndex)}";

    private static PersistedState LoadState(string path)
    {
        var parsed = ClassificationStore.ReadJsonWithPreviousFallback<PersistedState>(path, StoreJsonOptions);
        if (parsed is null) return new PersistedState();

        // Re-wrap deserialized dictionaries with case-insensitive comparers and null-coalesce all collections.
        var prefs = parsed.Preferences ?? new WallpaperConfigWindowPreferences();
        // One-time migration from legacy v1 default 0.78 -> translucent 0.40; keep any other user-chosen value.
        if (parsed.Version < PersistedState.CurrentVersion
            && double.IsFinite(prefs.Opacity)
            && Math.Abs(prefs.Opacity - WallpaperConfigWindowPreferences.LegacyDefaultSurfaceOpacity) < 1e-6)
        {
            prefs.Opacity = WallpaperConfigWindowPreferences.DefaultSurfaceOpacity;
        }
        var normalized = new PersistedState
        {
            Version = PersistedState.CurrentVersion,
            Preferences = prefs,
            PresetsByWallpaper = new Dictionary<string, List<PersistedPreset>>(StringComparer.OrdinalIgnoreCase),
            CachedValues = new Dictionary<string, Dictionary<string, JsonObject>>(StringComparer.OrdinalIgnoreCase),
            FilterRecipes = []
        };

        if (parsed.PresetsByWallpaper is not null)
        {
            foreach (var (rawKey, rawList) in parsed.PresetsByWallpaper)
            {
                if (string.IsNullOrWhiteSpace(rawKey) || rawList is null) continue;
                string key = WallpaperConfigSchema.NormalizeFileKey(rawKey);
                if (!normalized.PresetsByWallpaper.TryGetValue(key, out var list))
                {
                    list = [];
                    normalized.PresetsByWallpaper[key] = list;
                }
                foreach (var p in rawList)
                {
                    if (p is null || string.IsNullOrWhiteSpace(p.Name)) continue;
                    p.Properties ??= new JsonObject();
                    list.Add(p);
                }
            }
        }

        if (parsed.CachedValues is not null)
        {
            foreach (var (rawKey, rawMonMap) in parsed.CachedValues)
            {
                if (string.IsNullOrWhiteSpace(rawKey) || rawMonMap is null) continue;
                string key = WallpaperConfigSchema.NormalizeFileKey(rawKey);
                if (!normalized.CachedValues.TryGetValue(key, out var monMap))
                {
                    monMap = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
                    normalized.CachedValues[key] = monMap;
                }
                foreach (var (monKey, obj) in rawMonMap)
                {
                    if (string.IsNullOrWhiteSpace(monKey) || obj is null) continue;
                    monMap[monKey] = obj;
                }
            }
        }

        if (parsed.FilterRecipes is not null)
        {
            foreach (var recipe in parsed.FilterRecipes)
            {
                if (recipe is not null && !string.IsNullOrWhiteSpace(recipe.Name))
                    normalized.FilterRecipes.Add(recipe.CloneNormalized());
            }
        }

        return normalized;
    }

    private void SaveStateLocked()
    {
        try
        {
            ClassificationStore.WriteAtomic(_storePath, JsonSerializer.Serialize(_state, StoreJsonOptions), keepBackup: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"Failed to save wallpaper-config.json: {ex.Message}");
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindow(string type, string? name);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint window, uint message, nuint wp, nint lp);
}
