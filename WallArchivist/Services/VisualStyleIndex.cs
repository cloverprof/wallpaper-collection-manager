using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using WallArchivist.Classification;

namespace WallArchivist.Services;

[Flags]
internal enum VisualStyleFieldLock
{
    None = 0,
    ColorTones = 1 << 0,
    Brightness = 1 << 1,
    Complexity = 1 << 2,
    StyleScales = 1 << 3,
    All = ColorTones | Brightness | Complexity | StyleScales
}

internal sealed record VisualStyleEntry
{
    public string[] ColorTones { get; init; } = [];
    public string Brightness { get; init; } = "balanced";
    public string Complexity { get; init; } = "moderate";
    public string[] StyleScales { get; init; } = [];
    public long PreviewWriteTicks { get; init; }
    public long PreviewLength { get; init; }
    public int AnalyzerVersion { get; init; } = VisualStyleIndex.CurrentAnalyzerVersion;
    public bool HasSemantic { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public VisualStyleFieldLock LockedFields { get; init; }

    internal bool IsLocked(VisualStyleFieldLock field) => (LockedFields & field) != 0;

    internal VisualStyleEntry MergeScannedPreserveLocks(VisualStyleEntry scanned)
    {
        if (LockedFields == VisualStyleFieldLock.None) return scanned;
        return new VisualStyleEntry
        {
            ColorTones = IsLocked(VisualStyleFieldLock.ColorTones) ? ColorTones : scanned.ColorTones,
            Brightness = IsLocked(VisualStyleFieldLock.Brightness) ? Brightness : scanned.Brightness,
            Complexity = IsLocked(VisualStyleFieldLock.Complexity) ? Complexity : scanned.Complexity,
            StyleScales = IsLocked(VisualStyleFieldLock.StyleScales) ? StyleScales : scanned.StyleScales,
            PreviewWriteTicks = scanned.PreviewWriteTicks,
            PreviewLength = scanned.PreviewLength,
            AnalyzerVersion = scanned.AnalyzerVersion,
            HasSemantic = scanned.HasSemantic || IsLocked(VisualStyleFieldLock.StyleScales),
            LockedFields = LockedFields
        };
    }

    internal static VisualStyleEntry? ApplyPatch(VisualStyleEntry? existing, ItemVisualPatch patch)
    {
        if (!patch.HasAnyDimension)
        {
            if (existing is null) return null;
            if (patch.Lock == false)
            {
                bool hadLocks = existing.LockedFields != VisualStyleFieldLock.None;
                return existing with
                {
                    LockedFields = VisualStyleFieldLock.None,
                    AnalyzerVersion = hadLocks ? 0 : existing.AnalyzerVersion
                };
            }
            if (patch.Lock == true)
                return existing with { LockedFields = VisualStyleFieldLock.All };
            return existing;
        }

        bool lockProvided = patch.IsEffectiveLock;
        var baseEntry = existing ?? new VisualStyleEntry
        {
            ColorTones = [],
            Brightness = "balanced",
            Complexity = "moderate",
            StyleScales = [],
            PreviewWriteTicks = 0,
            PreviewLength = 0,
            AnalyzerVersion = 0,
            HasSemantic = false
        };

        var colorTones = baseEntry.ColorTones;
        var brightness = baseEntry.Brightness;
        var complexity = baseEntry.Complexity;
        var styleScales = baseEntry.StyleScales;
        var hasSemantic = baseEntry.HasSemantic;
        var analyzerVersion = baseEntry.AnalyzerVersion;
        var locks = baseEntry.LockedFields;
        bool unlockedAny = false;

        if (patch.ColorTones is not null)
        {
            colorTones = InternArray(FacetKind.ColorTone, patch.ColorTones);
            if (lockProvided) locks |= VisualStyleFieldLock.ColorTones;
            else if ((locks & VisualStyleFieldLock.ColorTones) != 0) { locks &= ~VisualStyleFieldLock.ColorTones; unlockedAny = true; }
        }
        if (patch.Brightness is not null)
        {
            brightness = VisualStyleTaxonomy.CanonicalId(FacetKind.Brightness, patch.Brightness);
            if (lockProvided) locks |= VisualStyleFieldLock.Brightness;
            else if ((locks & VisualStyleFieldLock.Brightness) != 0) { locks &= ~VisualStyleFieldLock.Brightness; unlockedAny = true; }
        }
        if (patch.Complexity is not null)
        {
            complexity = VisualStyleTaxonomy.CanonicalId(FacetKind.Complexity, patch.Complexity);
            if (lockProvided) locks |= VisualStyleFieldLock.Complexity;
            else if ((locks & VisualStyleFieldLock.Complexity) != 0) { locks &= ~VisualStyleFieldLock.Complexity; unlockedAny = true; }
        }
        if (patch.StyleScales is not null)
        {
            styleScales = InternArray(FacetKind.StyleScale, patch.StyleScales);
            if (lockProvided)
            {
                locks |= VisualStyleFieldLock.StyleScales;
                hasSemantic = true;
            }
            else if ((locks & VisualStyleFieldLock.StyleScales) != 0)
            {
                locks &= ~VisualStyleFieldLock.StyleScales;
                unlockedAny = true;
            }
        }

        if (unlockedAny)
            analyzerVersion = 0;

        return baseEntry with
        {
            ColorTones = colorTones,
            Brightness = brightness,
            Complexity = complexity,
            StyleScales = styleScales,
            HasSemantic = hasSemantic,
            AnalyzerVersion = analyzerVersion,
            LockedFields = locks
        };
    }

    internal bool ContentEquals(VisualStyleEntry other) =>
        LockedFields == other.LockedFields
        && AnalyzerVersion == other.AnalyzerVersion
        && HasSemantic == other.HasSemantic
        && PreviewWriteTicks == other.PreviewWriteTicks
        && PreviewLength == other.PreviewLength
        && string.Equals(Brightness, other.Brightness, StringComparison.Ordinal)
        && string.Equals(Complexity, other.Complexity, StringComparison.Ordinal)
        && ColorTones.SequenceEqual(other.ColorTones, StringComparer.Ordinal)
        && StyleScales.SequenceEqual(other.StyleScales, StringComparer.Ordinal);

    internal bool MatchesFacet(FacetKind kind, string rawValue, string normalizedValue) => kind switch
    {
        FacetKind.ColorTone => MatchesAny(ColorTones, kind, rawValue, normalizedValue),
        FacetKind.Brightness => VisualStyleTaxonomy.MatchesQuery(kind, Brightness, rawValue, normalizedValue),
        FacetKind.Complexity => VisualStyleTaxonomy.MatchesQuery(kind, Complexity, rawValue, normalizedValue),
        FacetKind.StyleScale => MatchesAny(StyleScales, kind, rawValue, normalizedValue),
        _ => false
    };

    private static bool MatchesAny(string[] ids, FacetKind kind, string rawValue, string normalizedValue)
    {
        if (ids.Length == 0)
            return VisualStyleTaxonomy.MatchesQuery(kind, VisualStyleTaxonomy.UnclassifiedId, rawValue, normalizedValue);
        for (int i = 0; i < ids.Length; i++)
        {
            if (VisualStyleTaxonomy.MatchesQuery(kind, ids[i], rawValue, normalizedValue))
                return true;
        }
        return false;
    }

    internal VisualStyleEntry InternCanonicalIds() => this with
    {
        ColorTones = InternArray(FacetKind.ColorTone, ColorTones),
        Brightness = VisualStyleTaxonomy.CanonicalId(FacetKind.Brightness, Brightness),
        Complexity = VisualStyleTaxonomy.CanonicalId(FacetKind.Complexity, Complexity),
        StyleScales = InternArray(FacetKind.StyleScale, StyleScales)
    };

    private static string[] InternArray(FacetKind kind, string[]? values)
    {
        if (values is null || values.Length == 0) return [];
        var result = new string[values.Length];
        for (int i = 0; i < values.Length; i++)
            result[i] = VisualStyleTaxonomy.CanonicalId(kind, values[i]);
        return result;
    }
}

internal sealed record VisualStyleIndexDocument
{
    public int Version { get; init; } = VisualStyleIndex.CurrentVersion;
    public Dictionary<string, VisualStyleEntry> Entries { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Dedicated, lightweight persistence store (<c>visual-style-index.json</c> in the profile/library folder)
/// for deterministic pixel tones/brightness/complexity and TinyCLIP style classifications.
/// Keyed by canonical wallpaper identity with preview file mtime+size stamps for O(1) incremental rescans.
/// Completely isolated from <c>classification.rules.json</c> and <c>classification.manual.json</c>.
/// </summary>
internal sealed class VisualStyleIndex
{
    internal const string FileName = "visual-style-index.json";
    internal const int CurrentVersion = 2;
    internal const int CurrentAnalyzerVersion = 2;
    private const int MaxIndexBytes = 16 * 1024 * 1024;

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    private readonly string _filePath;
    private readonly object _gate = new();
    private Dictionary<string, VisualStyleEntry> _entries;
    private IReadOnlyDictionary<string, VisualStyleEntry> _snapshot;
    private bool _loaded;

    internal VisualStyleIndex(string? profileDirectory = null, bool deferLoad = false)
    {
        string dir = string.IsNullOrWhiteSpace(profileDirectory) ? LocalDataPaths.ProfileDirectory : profileDirectory;
        _filePath = Path.Combine(dir, FileName);
        if (deferLoad)
        {
            _entries = new Dictionary<string, VisualStyleEntry>(StringComparer.OrdinalIgnoreCase);
            _snapshot = _entries;
            _loaded = false;
        }
        else
        {
            _entries = LoadFromDisk();
            _snapshot = _entries;
            _loaded = true;
        }
    }

    internal string FilePath => _filePath;
    internal bool IsLoaded => Volatile.Read(ref _loaded);

    internal void EnsureLoaded()
    {
        if (Volatile.Read(ref _loaded)) return;
        lock (_gate)
            EnsureLoadedLocked();
    }

    private void EnsureLoadedLocked()
    {
        if (_loaded) return;
        var loaded = LoadFromDisk();
        _entries = loaded;
        Volatile.Write(ref _snapshot, loaded);
        Volatile.Write(ref _loaded, true);
    }

    internal int Count
    {
        get
        {
            if (!Volatile.Read(ref _loaded)) EnsureLoaded();
            return Volatile.Read(ref _snapshot).Count;
        }
    }

    internal static string? KeyOf(WallpaperInfo wallpaper) =>
        ClassificationFolderCover.IdentityOf(wallpaper);

    internal static string? KeyOf(string? workshopId, string? projectJsonPath) =>
        !string.IsNullOrWhiteSpace(workshopId)
            ? $"workshop:{workshopId}"
            : string.IsNullOrWhiteSpace(projectJsonPath) ? null : projectJsonPath;

    internal bool TryGet(string? key, out VisualStyleEntry entry)
    {
        entry = default!;
        if (string.IsNullOrWhiteSpace(key)) return false;
        lock (_gate)
        {
            EnsureLoadedLocked();
            return _entries.TryGetValue(key, out entry!);
        }
    }

    internal bool TryGet(WallpaperInfo wallpaper, out VisualStyleEntry entry) =>
        TryGet(KeyOf(wallpaper), out entry);

    internal bool IsUpToDate(string? key, long previewWriteTicks, long previewLength, bool requireSemantic)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        lock (_gate)
        {
            EnsureLoadedLocked();
            if (!_entries.TryGetValue(key, out var existing)) return false;
            if (existing.AnalyzerVersion != CurrentAnalyzerVersion) return false;
            if (existing.PreviewWriteTicks != previewWriteTicks || existing.PreviewLength != previewLength) return false;
            if (requireSemantic && !existing.HasSemantic) return false;
            return true;
        }
    }

    /// <summary>
    /// Returns a lock-free, zero-allocation immutable snapshot of the current visual index.
    /// Safe for concurrent readers while background scans swap copy-on-write dictionaries atomically.
    /// </summary>
    internal IReadOnlyDictionary<string, VisualStyleEntry> Snapshot()
    {
        if (!Volatile.Read(ref _loaded)) EnsureLoaded();
        return Volatile.Read(ref _snapshot);
    }

    internal void UpsertBatch(IEnumerable<KeyValuePair<string, VisualStyleEntry>> batch, bool save = true)
    {
        lock (_gate)
        {
            EnsureLoadedLocked();
            Dictionary<string, VisualStyleEntry>? next = null;
            foreach (var (key, entry) in batch)
            {
                if (string.IsNullOrWhiteSpace(key) || entry is null) continue;
                var interned = entry.InternCanonicalIds();
                if (_entries.TryGetValue(key, out var existing) && existing.LockedFields != VisualStyleFieldLock.None)
                    interned = existing.MergeScannedPreserveLocks(interned);
                next ??= new Dictionary<string, VisualStyleEntry>(_entries, StringComparer.OrdinalIgnoreCase);
                next[key] = interned;
            }
            if (next is null) return;
            _entries = next;
            Volatile.Write(ref _snapshot, next);
            if (save) SaveLocked();
        }
    }

    internal int ApplyVisualOverrides(IEnumerable<KeyValuePair<string, ItemVisualPatch>> overrides, bool save = true)
    {
        int changed = 0;
        lock (_gate)
        {
            EnsureLoadedLocked();
            Dictionary<string, VisualStyleEntry>? next = null;
            foreach (var (key, patch) in overrides)
            {
                if (string.IsNullOrWhiteSpace(key) || patch is null) continue;
                patch.Validate(key);
                var map = next ?? _entries;
                map.TryGetValue(key, out var existing);
                var updated = VisualStyleEntry.ApplyPatch(existing, patch);
                if (updated is null) continue;
                if (existing is not null && existing.ContentEquals(updated)) continue;
                next ??= new Dictionary<string, VisualStyleEntry>(_entries, StringComparer.OrdinalIgnoreCase);
                next[key] = updated;
                changed++;
            }
            if (next is null) return 0;
            _entries = next;
            Volatile.Write(ref _snapshot, next);
            if (save) SaveLocked();
        }
        return changed;
    }

    internal void RestoreEntries(IEnumerable<KeyValuePair<string, VisualStyleEntry?>> snapshot, bool save = true)
    {
        lock (_gate)
        {
            EnsureLoadedLocked();
            Dictionary<string, VisualStyleEntry>? next = null;
            foreach (var (key, entry) in snapshot)
            {
                if (string.IsNullOrWhiteSpace(key)) continue;
                next ??= new Dictionary<string, VisualStyleEntry>(_entries, StringComparer.OrdinalIgnoreCase);
                if (entry is null) next.Remove(key);
                else next[key] = entry.InternCanonicalIds();
            }
            if (next is null) return;
            _entries = next;
            Volatile.Write(ref _snapshot, next);
            if (save) SaveLocked();
        }
    }

    internal int PruneOrphans(IReadOnlySet<string> activeKeys, bool save = true)
    {
        int removed = 0;
        lock (_gate)
        {
            EnsureLoadedLocked();
            Dictionary<string, VisualStyleEntry>? next = null;
            foreach (string key in _entries.Keys)
            {
                if (activeKeys.Contains(key)) continue;
                next ??= new Dictionary<string, VisualStyleEntry>(_entries, StringComparer.OrdinalIgnoreCase);
                if (next.Remove(key)) removed++;
            }
            if (removed == 0 || next is null) return 0;
            _entries = next;
            Volatile.Write(ref _snapshot, next);
            if (save) SaveLocked();
        }
        return removed;
    }

    internal void Clear()
    {
        lock (_gate)
        {
            EnsureLoadedLocked();
            if (_entries.Count == 0 && !File.Exists(_filePath)) return;
            var empty = new Dictionary<string, VisualStyleEntry>(StringComparer.OrdinalIgnoreCase);
            _entries = empty;
            Volatile.Write(ref _snapshot, empty);
            SaveLocked();
        }
    }

    internal void Reload()
    {
        var loaded = LoadFromDisk();
        lock (_gate)
        {
            _entries = loaded;
            Volatile.Write(ref _snapshot, loaded);
            Volatile.Write(ref _loaded, true);
        }
    }

    internal void Save()
    {
        lock (_gate)
        {
            EnsureLoadedLocked();
            SaveLocked();
        }
    }

    private void SaveLocked()
    {
        var doc = new VisualStyleIndexDocument { Version = CurrentVersion, Entries = _entries };
        string json = JsonSerializer.Serialize(doc, CompactJsonOptions);
        ClassificationStore.WriteAtomic(_filePath, json, keepBackup: true);
    }

    internal static byte[] MergeJsonBytes(byte[] localBytes, byte[] importedBytes)
    {
        var local = DeserializeEntries(localBytes);
        var imported = DeserializeEntries(importedBytes);
        if (local is null) return importedBytes;
        if (imported is null) return localBytes;

        var merged = new Dictionary<string, VisualStyleEntry>(local, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, imp) in imported)
        {
            if (!merged.TryGetValue(key, out var loc))
            {
                merged[key] = imp;
                continue;
            }
            merged[key] = MergeEntry(loc, imp);
        }

        var doc = new VisualStyleIndexDocument { Version = CurrentVersion, Entries = merged };
        return JsonSerializer.SerializeToUtf8Bytes(doc, CompactJsonOptions);
    }

    private static VisualStyleEntry MergeEntry(VisualStyleEntry local, VisualStyleEntry imported)
    {
        bool importedIsNewer = imported.AnalyzerVersion != local.AnalyzerVersion
            ? imported.AnalyzerVersion > local.AnalyzerVersion
            : imported.PreviewWriteTicks != local.PreviewWriteTicks
                ? imported.PreviewWriteTicks > local.PreviewWriteTicks
                : imported.HasSemantic && !local.HasSemantic;

        var newer = importedIsNewer ? imported : local;
        var unionLocks = local.LockedFields | imported.LockedFields;

        string[] colorTones = local.IsLocked(VisualStyleFieldLock.ColorTones) ? local.ColorTones
            : imported.IsLocked(VisualStyleFieldLock.ColorTones) ? imported.ColorTones
            : newer.ColorTones;
        string brightness = local.IsLocked(VisualStyleFieldLock.Brightness) ? local.Brightness
            : imported.IsLocked(VisualStyleFieldLock.Brightness) ? imported.Brightness
            : newer.Brightness;
        string complexity = local.IsLocked(VisualStyleFieldLock.Complexity) ? local.Complexity
            : imported.IsLocked(VisualStyleFieldLock.Complexity) ? imported.Complexity
            : newer.Complexity;
        string[] styleScales = local.IsLocked(VisualStyleFieldLock.StyleScales) ? local.StyleScales
            : imported.IsLocked(VisualStyleFieldLock.StyleScales) ? imported.StyleScales
            : newer.StyleScales;

        return new VisualStyleEntry
        {
            ColorTones = colorTones,
            Brightness = brightness,
            Complexity = complexity,
            StyleScales = styleScales,
            PreviewWriteTicks = newer.PreviewWriteTicks,
            PreviewLength = newer.PreviewLength,
            AnalyzerVersion = newer.AnalyzerVersion,
            HasSemantic = newer.HasSemantic || (unionLocks & VisualStyleFieldLock.StyleScales) != 0,
            LockedFields = unionLocks
        };
    }

    private static Dictionary<string, VisualStyleEntry>? DeserializeEntries(byte[] bytes)
    {
        if (bytes.Length == 0 || bytes.Length > MaxIndexBytes) return null;
        ReadOnlySpan<byte> span = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
            ? bytes.AsSpan(3)
            : bytes.AsSpan();
        try
        {
            var doc = JsonSerializer.Deserialize<VisualStyleIndexDocument>(span, CompactJsonOptions);
            if (doc is null || doc.Version != CurrentVersion || doc.Entries is null) return null;
            var interned = new Dictionary<string, VisualStyleEntry>(doc.Entries.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in doc.Entries)
            {
                if (string.IsNullOrWhiteSpace(k) || v is null) continue;
                interned[k] = v.InternCanonicalIds();
            }
            return interned;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            System.Diagnostics.Debug.WriteLine($"VisualStyleIndex merge parse skipped: {ex.Message}");
            return null;
        }
    }

    private Dictionary<string, VisualStyleEntry> LoadFromDisk() =>
        TryRead(_filePath)
        ?? TryRead(_filePath + ".previous")
        ?? new Dictionary<string, VisualStyleEntry>(StringComparer.OrdinalIgnoreCase);

    private static Dictionary<string, VisualStyleEntry>? TryRead(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length == 0 || stream.Length > MaxIndexBytes) return null;
            var doc = JsonSerializer.Deserialize<VisualStyleIndexDocument>(stream, CompactJsonOptions);
            if (doc is null || doc.Version != CurrentVersion || doc.Entries is null) return null;
            var interned = new Dictionary<string, VisualStyleEntry>(doc.Entries.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in doc.Entries)
            {
                if (string.IsNullOrWhiteSpace(k) || v is null) continue;
                interned[k] = v.InternCanonicalIds();
            }
            return interned;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            System.Diagnostics.Debug.WriteLine($"VisualStyleIndex read skipped ({path}): {ex.Message}");
            return null;
        }
    }
}
