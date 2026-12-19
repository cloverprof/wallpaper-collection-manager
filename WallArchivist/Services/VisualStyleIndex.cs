using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using WallArchivist.Classification;

namespace WallArchivist.Services;

internal sealed record VisualStyleEntry
{
    public string[] ColorTones { get; init; } = [];
    public string Brightness { get; init; } = "balanced";
    public string Complexity { get; init; } = "moderate";
    public string[] Moods { get; init; } = [];
    public string[] StyleScales { get; init; } = [];
    public long PreviewWriteTicks { get; init; }
    public long PreviewLength { get; init; }
    public int AnalyzerVersion { get; init; } = VisualStyleIndex.CurrentAnalyzerVersion;
    public bool HasSemantic { get; init; }

    internal bool MatchesFacet(FacetKind kind, string rawValue, string normalizedValue) => kind switch
    {
        FacetKind.ColorTone => MatchesAny(ColorTones, kind, rawValue, normalizedValue),
        FacetKind.Brightness => VisualStyleTaxonomy.MatchesQuery(kind, Brightness, rawValue, normalizedValue),
        FacetKind.Complexity => VisualStyleTaxonomy.MatchesQuery(kind, Complexity, rawValue, normalizedValue),
        FacetKind.Mood => MatchesAny(Moods, kind, rawValue, normalizedValue),
        FacetKind.StyleScale => MatchesAny(StyleScales, kind, rawValue, normalizedValue),
        _ => false
    };

    private static bool MatchesAny(string[] ids, FacetKind kind, string rawValue, string normalizedValue)
    {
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
        Moods = InternArray(FacetKind.Mood, Moods),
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
/// for deterministic pixel tones/brightness/complexity and TinyCLIP mood/style classifications.
/// Keyed by canonical wallpaper identity with preview file mtime+size stamps for O(1) incremental rescans.
/// Completely isolated from <c>classification.rules.json</c> and <c>classification.manual.json</c>.
/// </summary>
internal sealed class VisualStyleIndex
{
    internal const string FileName = "visual-style-index.json";
    internal const int CurrentVersion = 1;
    internal const int CurrentAnalyzerVersion = 1;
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

    internal VisualStyleIndex(string? profileDirectory = null)
    {
        string dir = string.IsNullOrWhiteSpace(profileDirectory) ? LocalDataPaths.ProfileDirectory : profileDirectory;
        _filePath = Path.Combine(dir, FileName);
        _entries = LoadFromDisk();
        _snapshot = _entries;
    }

    internal string FilePath => _filePath;

    internal int Count => Volatile.Read(ref _snapshot).Count;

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
            return _entries.TryGetValue(key, out entry!);
    }

    internal bool TryGet(WallpaperInfo wallpaper, out VisualStyleEntry entry) =>
        TryGet(KeyOf(wallpaper), out entry);

    internal bool IsUpToDate(string? key, long previewWriteTicks, long previewLength, bool requireSemantic)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        lock (_gate)
        {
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
    internal IReadOnlyDictionary<string, VisualStyleEntry> Snapshot() => Volatile.Read(ref _snapshot);

    internal void UpsertBatch(IEnumerable<KeyValuePair<string, VisualStyleEntry>> batch, bool save = true)
    {
        lock (_gate)
        {
            Dictionary<string, VisualStyleEntry>? next = null;
            foreach (var (key, entry) in batch)
            {
                if (string.IsNullOrWhiteSpace(key) || entry is null) continue;
                next ??= new Dictionary<string, VisualStyleEntry>(_entries, StringComparer.OrdinalIgnoreCase);
                next[key] = entry.InternCanonicalIds();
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
        }
    }

    internal void Save()
    {
        lock (_gate) SaveLocked();
    }

    private void SaveLocked()
    {
        var doc = new VisualStyleIndexDocument { Version = CurrentVersion, Entries = _entries };
        string json = JsonSerializer.Serialize(doc, CompactJsonOptions);
        ClassificationStore.WriteAtomic(_filePath, json, keepBackup: true);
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
