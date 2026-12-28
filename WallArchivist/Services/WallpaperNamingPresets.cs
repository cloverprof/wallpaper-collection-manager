using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WallArchivist.Classification;

namespace WallArchivist.Services;

internal sealed record WallpaperNamingPersistedRule(
    WallpaperNamingMode Mode = WallpaperNamingMode.Prefix,
    FacetKind[]? Kinds = null,
    string Separator = " · ",
    bool RequireAllKinds = true,
    bool Overwrite = false,
    bool SkipTitleMatches = true,
    bool SkipAliasMatches = false)
{
    public static WallpaperNamingPersistedRule Default { get; } = new(
        Mode: WallpaperNamingMode.Prefix,
        Kinds: [FacetKind.Character],
        Separator: " · ",
        RequireAllKinds: true,
        Overwrite: false,
        SkipTitleMatches: true,
        SkipAliasMatches: false);

    public WallpaperNamingPersistedRule Normalize()
    {
        var mode = Enum.IsDefined(Mode) ? Mode : WallpaperNamingMode.Prefix;
        var kinds = (Kinds ?? [FacetKind.Character])
            .Where(static k => ClassificationFolderPath.IsActiveFacetKind(k))
            .Distinct()
            .ToArray();
        if (kinds.Length == 0)
            kinds = [FacetKind.Character];
        string sep = Separator ?? " · ";
        if (sep.Length > 16) sep = sep[..16];
        return new WallpaperNamingPersistedRule(mode, kinds, sep, RequireAllKinds, Overwrite, SkipTitleMatches, SkipAliasMatches);
    }

    public bool EqualsValue(WallpaperNamingPersistedRule? other)
    {
        if (other is null) return false;
        var a = Normalize();
        var b = other.Normalize();
        return a.Mode == b.Mode
            && string.Equals(a.Separator, b.Separator, StringComparison.Ordinal)
            && a.RequireAllKinds == b.RequireAllKinds
            && a.Overwrite == b.Overwrite
            && a.SkipTitleMatches == b.SkipTitleMatches
            && a.SkipAliasMatches == b.SkipAliasMatches
            && (a.Kinds ?? []).SequenceEqual(b.Kinds ?? []);
    }
}

internal sealed record WallpaperNamingPreset(
    string Id,
    string Name,
    WallpaperNamingPersistedRule Rule,
    DateTimeOffset UpdatedUtc);

internal sealed record WallpaperNamingPresetsDocument
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string? ActivePresetId { get; set; }
    public WallpaperNamingPersistedRule? LastRule { get; set; }
    public WallpaperNamingPreset[] Presets { get; set; } = [];
}

/// <summary>
/// Persists last-used batch rename parameters and named rename rule templates
/// inside <c>wallpaper-naming-presets.json</c>.
/// </summary>
internal sealed class WallpaperNamingPresetsStore
{
    internal const string FileName = "wallpaper-naming-presets.json";
    internal const int MaxPresets = 50;
    private const int MaxFileBytes = 512 * 1024;

    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _filePath;
    private readonly TimeProvider _timeProvider;
    private readonly object _gate = new();
    private WallpaperNamingPresetsDocument _document = new();

    public WallpaperNamingPresetsStore()
        : this(LocalDataPaths.ProfileDirectory, TimeProvider.System) { }

    public WallpaperNamingPresetsStore(string profileDirectory, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDirectory);
        _filePath = Path.Combine(Path.GetFullPath(profileDirectory), FileName);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string FilePath => _filePath;

    public WallpaperNamingPresetsDocument Load()
    {
        var loaded = TryRead(_filePath);
        var normalized = NormalizeDocument(loaded ?? new WallpaperNamingPresetsDocument());
        lock (_gate) _document = normalized;
        return normalized;
    }

    public WallpaperNamingPresetsDocument GetSnapshot()
    {
        lock (_gate) return _document;
    }

    public bool SaveLastRule(WallpaperNamingPersistedRule rule, string? activePresetId)
    {
        ArgumentNullException.ThrowIfNull(rule);
        lock (_gate)
        {
            _document = NormalizeDocument(_document with
            {
                LastRule = rule.Normalize(),
                ActivePresetId = string.IsNullOrWhiteSpace(activePresetId) ? null : activePresetId.Trim()
            });
        }
        return Save();
    }

    public WallpaperNamingPreset UpsertPreset(string rawName, WallpaperNamingPersistedRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        string name = PresetBarState.NormalizeName(rawName);
        if (name.Length == 0)
            throw new InvalidOperationException(UiText.Get("请输入预设名称。"));

        var now = _timeProvider.GetUtcNow();
        var normRule = rule.Normalize();
        WallpaperNamingPreset created;
        lock (_gate)
        {
            var list = _document.Presets.ToList();
            int idx = list.FindIndex(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            string id = idx >= 0 ? list[idx].Id : Guid.NewGuid().ToString("N");
            created = new WallpaperNamingPreset(id, name, normRule, now);
            if (idx >= 0) list[idx] = created;
            else list.Insert(0, created);
            if (list.Count > MaxPresets)
                list.RemoveRange(MaxPresets, list.Count - MaxPresets);

            _document = NormalizeDocument(_document with
            {
                Presets = list.ToArray(),
                ActivePresetId = created.Id,
                LastRule = normRule
            });
        }
        Save();
        return created;
    }

    public WallpaperNamingPreset? OverwritePreset(string idOrName, WallpaperNamingPersistedRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (string.IsNullOrWhiteSpace(idOrName)) return null;
        var now = _timeProvider.GetUtcNow();
        var normRule = rule.Normalize();
        WallpaperNamingPreset? updated = null;
        lock (_gate)
        {
            var list = _document.Presets.ToList();
            int idx = FindIndex(list, idOrName);
            if (idx < 0) return null;
            updated = list[idx] with { Rule = normRule, UpdatedUtc = now };
            list[idx] = updated;
            _document = NormalizeDocument(_document with
            {
                Presets = list.ToArray(),
                ActivePresetId = updated.Id,
                LastRule = normRule
            });
        }
        Save();
        return updated;
    }

    public WallpaperNamingPreset? RenamePreset(string idOrName, string rawNewName)
    {
        if (string.IsNullOrWhiteSpace(idOrName)) return null;
        string name = PresetBarState.NormalizeName(rawNewName);
        if (name.Length == 0)
            throw new InvalidOperationException(UiText.Get("请输入预设名称。"));

        var now = _timeProvider.GetUtcNow();
        WallpaperNamingPreset? updated = null;
        lock (_gate)
        {
            var list = _document.Presets.ToList();
            int idx = FindIndex(list, idOrName);
            if (idx < 0) return null;
            if (list.Where((_, i) => i != idx).Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(UiText.Get("已存在同名预设。"));
            updated = list[idx] with { Name = name, UpdatedUtc = now };
            list[idx] = updated;
            _document = NormalizeDocument(_document with { Presets = list.ToArray() });
        }
        Save();
        return updated;
    }

    public bool DeletePreset(string idOrName)
    {
        if (string.IsNullOrWhiteSpace(idOrName)) return false;
        bool removed;
        lock (_gate)
        {
            var list = _document.Presets
                .Where(p => !MatchesIdOrName(p, idOrName))
                .ToArray();
            removed = list.Length != _document.Presets.Length;
            if (removed)
            {
                bool activeDeleted = _document.Presets
                    .Any(p => MatchesIdOrName(p, idOrName)
                        && string.Equals(p.Id, _document.ActivePresetId, StringComparison.OrdinalIgnoreCase));
                _document = NormalizeDocument(_document with
                {
                    Presets = list,
                    ActivePresetId = activeDeleted ? null : _document.ActivePresetId
                });
            }
        }
        if (removed) Save();
        return removed;
    }

    public static byte[] MergeJsonBytes(byte[] localBytes, byte[] importedBytes)
    {
        var local = DeserializeSafe(localBytes);
        var imported = DeserializeSafe(importedBytes);
        if (local is null) return importedBytes;
        if (imported is null) return localBytes;

        var normLocal = NormalizeDocument(local);
        var normImp = NormalizeDocument(imported);
        var byId = new Dictionary<string, WallpaperNamingPreset>(StringComparer.OrdinalIgnoreCase);
        var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in normLocal.Presets)
        {
            byId[p.Id] = p;
            byName[p.Name] = p.Id;
        }
        foreach (var imp in normImp.Presets)
        {
            if (byId.TryGetValue(imp.Id, out var exId))
            {
                if (imp.UpdatedUtc > exId.UpdatedUtc) byId[imp.Id] = imp;
            }
            else if (byName.TryGetValue(imp.Name, out string? exKey) && byId.TryGetValue(exKey, out var exName))
            {
                if (imp.UpdatedUtc > exName.UpdatedUtc) byId[exKey] = imp with { Id = exKey };
            }
            else
            {
                byId[imp.Id] = imp;
                byName[imp.Name] = imp.Id;
            }
        }

        var merged = NormalizeDocument(normLocal with
        {
            LastRule = normLocal.LastRule ?? normImp.LastRule,
            Presets = byId.Values.OrderByDescending(static p => p.UpdatedUtc).Take(MaxPresets).ToArray()
        });
        return JsonSerializer.SerializeToUtf8Bytes(merged, AppStoresJsonContext.NamingPresets.WallpaperNamingPresetsDocument);
    }

    private bool Save()
    {
        lock (_gate)
        {
            var snap = NormalizeDocument(_document);
            _document = snap;
            string json = JsonSerializer.Serialize(snap, AppStoresJsonContext.NamingPresets.WallpaperNamingPresetsDocument);
            return TryWriteAtomic(_filePath, json);
        }
    }

    private static int FindIndex(List<WallpaperNamingPreset> list, string idOrName) =>
        list.FindIndex(p => MatchesIdOrName(p, idOrName));

    private static bool MatchesIdOrName(WallpaperNamingPreset p, string idOrName) =>
        string.Equals(p.Id, idOrName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(p.Name, idOrName, StringComparison.OrdinalIgnoreCase);

    private static WallpaperNamingPresetsDocument NormalizeDocument(WallpaperNamingPresetsDocument doc)
    {
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var presets = new List<WallpaperNamingPreset>();
        foreach (var item in doc.Presets ?? [])
        {
            if (item is null || item.Rule is null) continue;
            string name = PresetBarState.NormalizeName(item.Name);
            if (name.Length == 0 || !seenNames.Add(name)) continue;
            string id = string.IsNullOrWhiteSpace(item.Id) ? Guid.NewGuid().ToString("N") : item.Id.Trim();
            if (!seenIds.Add(id)) continue;
            presets.Add(item with { Id = id, Name = name, Rule = item.Rule.Normalize() });
            if (presets.Count >= MaxPresets) break;
        }

        string? activeId = string.IsNullOrWhiteSpace(doc.ActivePresetId) ? null : doc.ActivePresetId.Trim();
        if (activeId is not null && !presets.Any(p => string.Equals(p.Id, activeId, StringComparison.OrdinalIgnoreCase)))
            activeId = null;

        return new WallpaperNamingPresetsDocument
        {
            SchemaVersion = WallpaperNamingPresetsDocument.CurrentSchemaVersion,
            ActivePresetId = activeId,
            LastRule = doc.LastRule?.Normalize(),
            Presets = presets.ToArray()
        };
    }

    private static ReadOnlySpan<byte> StripUtf8Bom(byte[] bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
            ? bytes.AsSpan(3)
            : bytes.AsSpan();

    private static WallpaperNamingPresetsDocument? DeserializeSafe(byte[] bytes)
    {
        try
        {
            var doc = JsonSerializer.Deserialize(StripUtf8Bom(bytes), AppStoresJsonContext.NamingPresets.WallpaperNamingPresetsDocument);
            return doc is { SchemaVersion: WallpaperNamingPresetsDocument.CurrentSchemaVersion } ? doc : null;
        }
        catch (JsonException) { return null; }
    }

    private static WallpaperNamingPresetsDocument? TryRead(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.Length > MaxFileBytes) return null;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var parsed = JsonSerializer.Deserialize(fs, AppStoresJsonContext.NamingPresets.WallpaperNamingPresetsDocument);
            return parsed is { SchemaVersion: WallpaperNamingPresetsDocument.CurrentSchemaVersion } ? parsed : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine($"WallpaperNamingPresetsStore.Load fallback ({path}): {ex.Message}");
            return null;
        }
    }

    private static bool TryWriteAtomic(string path, string json)
    {
        string temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(temp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            System.Diagnostics.Debug.WriteLine($"WallpaperNamingPresetsStore write skipped ({path}): {ex.Message}");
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
