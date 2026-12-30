using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using WallArchivist.Classification;

namespace WallArchivist.Services;

internal sealed record VisualObjectEntry
{
    public string[] ObjectIds { get; set; } = [];
    public long PreviewWriteTicks { get; set; }
    public long PreviewLength { get; set; }
    public int AnalyzerVersion { get; set; } = VisualObjectIndex.CurrentAnalyzerVersion;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Locked { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Source { get; set; }

    internal VisualObjectEntry MergeScannedPreserveLocks(VisualObjectEntry scanned)
    {
        if (!Locked) return scanned;
        return new VisualObjectEntry
        {
            ObjectIds = ObjectIds,
            PreviewWriteTicks = scanned.PreviewWriteTicks,
            PreviewLength = scanned.PreviewLength,
            AnalyzerVersion = scanned.AnalyzerVersion,
            Locked = true,
            Source = Source ?? scanned.Source
        };
    }

    internal bool MatchesQuery(string rawValue, string normalizedValue)
    {
        for (int i = 0; i < ObjectIds.Length; i++)
        {
            if (ObjectElementTaxonomy.MatchesQuery(ObjectIds[i], rawValue, normalizedValue))
                return true;
        }
        return false;
    }

    internal VisualObjectEntry InternCanonicalIds()
    {
        if (ObjectIds is null || ObjectIds.Length == 0)
            return this with { ObjectIds = [] };

        var filtered = new List<string>(ObjectIds.Length);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < ObjectIds.Length; i++)
        {
            if (ObjectElementTaxonomy.TryGet(ObjectIds[i], out var def) && seen.Add(def.Id))
                filtered.Add(def.Id);
        }
        return this with { ObjectIds = filtered.Count == 0 ? [] : filtered.ToArray() };
    }
}

internal sealed record VisualObjectIndexDocument
{
    public int Version { get; set; } = VisualObjectIndex.CurrentVersion;
    public Dictionary<string, VisualObjectEntry> Entries { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Dedicated local persistence store (<c>visual-object-index.json</c> in the profile/library folder)
/// for offline TinyCLIP-ViT-8M 5-crop iconic <see cref="FacetKind.ObjectElement"/> predictions.
/// Mirrors <see cref="VisualStyleIndex"/> so <c>community-classification.json</c> v1 remains 100%
/// backward-compatible and manual user overrides in <c>classification.manual.json</c> always take precedence.
/// </summary>
internal sealed class VisualObjectIndex
{
    internal const string FileName = "visual-object-index.json";
    internal const int CurrentVersion = 1;
    internal const int CurrentAnalyzerVersion = 1;
    private const int MaxIndexBytes = 16 * 1024 * 1024;

    private readonly string _filePath;
    private readonly object _gate = new();
    private Dictionary<string, VisualObjectEntry> _entries;
    private IReadOnlyDictionary<string, VisualObjectEntry> _snapshot;
    private bool _loaded;

    internal VisualObjectIndex(string? profileDirectory = null, bool deferLoad = false)
    {
        string dir = string.IsNullOrWhiteSpace(profileDirectory) ? LocalDataPaths.ProfileDirectory : profileDirectory;
        _filePath = Path.Combine(dir, FileName);
        if (deferLoad)
        {
            _entries = new Dictionary<string, VisualObjectEntry>(StringComparer.OrdinalIgnoreCase);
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

    internal bool TryGet(string? key, out VisualObjectEntry entry)
    {
        entry = default!;
        if (string.IsNullOrWhiteSpace(key)) return false;
        lock (_gate)
        {
            EnsureLoadedLocked();
            return _entries.TryGetValue(key, out entry!);
        }
    }

    internal bool TryGet(WallpaperInfo wallpaper, out VisualObjectEntry entry) =>
        TryGet(VisualStyleIndex.KeyOf(wallpaper), out entry);

    internal bool IsUpToDate(string? key, long previewWriteTicks, long previewLength)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        lock (_gate)
        {
            EnsureLoadedLocked();
            if (!_entries.TryGetValue(key, out var existing)) return false;
            if (existing.AnalyzerVersion != CurrentAnalyzerVersion) return false;
            return existing.PreviewWriteTicks == previewWriteTicks && existing.PreviewLength == previewLength;
        }
    }

    internal IReadOnlyDictionary<string, VisualObjectEntry> Snapshot()
    {
        if (!Volatile.Read(ref _loaded)) EnsureLoaded();
        return Volatile.Read(ref _snapshot);
    }

    internal void UpsertBatch(IEnumerable<KeyValuePair<string, VisualObjectEntry>> batch, bool save = true)
    {
        lock (_gate)
        {
            EnsureLoadedLocked();
            Dictionary<string, VisualObjectEntry>? next = null;
            foreach (var (key, entry) in batch)
            {
                if (string.IsNullOrWhiteSpace(key) || entry is null) continue;
                var interned = entry.InternCanonicalIds();
                if (_entries.TryGetValue(key, out var existing) && existing.Locked)
                    interned = existing.MergeScannedPreserveLocks(interned);
                next ??= new Dictionary<string, VisualObjectEntry>(_entries, StringComparer.OrdinalIgnoreCase);
                next[key] = interned;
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
            Dictionary<string, VisualObjectEntry>? next = null;
            foreach (string key in _entries.Keys)
            {
                if (activeKeys.Contains(key)) continue;
                next ??= new Dictionary<string, VisualObjectEntry>(_entries, StringComparer.OrdinalIgnoreCase);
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
            var empty = new Dictionary<string, VisualObjectEntry>(StringComparer.OrdinalIgnoreCase);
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
        var doc = new VisualObjectIndexDocument { Version = CurrentVersion, Entries = _entries };
        string json = JsonSerializer.Serialize(doc, VisualStyleJsonContext.Default.VisualObjectIndexDocument);
        ClassificationStore.WriteAtomic(_filePath, json, keepBackup: true);
    }

    internal static byte[] MergeJsonBytes(byte[] localBytes, byte[] importedBytes)
    {
        var local = DeserializeEntries(localBytes);
        var imported = DeserializeEntries(importedBytes);
        if (local is null) return importedBytes;
        if (imported is null) return localBytes;

        var merged = new Dictionary<string, VisualObjectEntry>(local, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, imp) in imported)
        {
            if (!merged.TryGetValue(key, out var loc))
            {
                merged[key] = imp;
                continue;
            }
            merged[key] = MergeEntry(loc, imp);
        }

        var doc = new VisualObjectIndexDocument { Version = CurrentVersion, Entries = merged };
        return JsonSerializer.SerializeToUtf8Bytes(doc, VisualStyleJsonContext.Default.VisualObjectIndexDocument);
    }

    private static VisualObjectEntry MergeEntry(VisualObjectEntry local, VisualObjectEntry imported)
    {
        bool importedIsNewer = imported.AnalyzerVersion != local.AnalyzerVersion
            ? imported.AnalyzerVersion > local.AnalyzerVersion
            : imported.PreviewWriteTicks != local.PreviewWriteTicks
                ? imported.PreviewWriteTicks > local.PreviewWriteTicks
                : imported.ObjectIds.Length > 0 && local.ObjectIds.Length == 0;

        var newer = importedIsNewer ? imported : local;
        bool locked = local.Locked || imported.Locked;
        string[] objectIds = local.Locked ? local.ObjectIds
            : imported.Locked ? imported.ObjectIds
            : newer.ObjectIds;
        string? source = local.Locked ? (local.Source ?? newer.Source)
            : imported.Locked ? (imported.Source ?? newer.Source)
            : (newer.Source ?? local.Source ?? imported.Source);

        return new VisualObjectEntry
        {
            ObjectIds = objectIds,
            PreviewWriteTicks = newer.PreviewWriteTicks,
            PreviewLength = newer.PreviewLength,
            AnalyzerVersion = newer.AnalyzerVersion,
            Locked = locked,
            Source = source
        };
    }

    private static Dictionary<string, VisualObjectEntry>? DeserializeEntries(byte[] bytes)
    {
        if (bytes.Length == 0 || bytes.Length > MaxIndexBytes) return null;
        ReadOnlySpan<byte> span = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
            ? bytes.AsSpan(3)
            : bytes.AsSpan();
        try
        {
            var doc = JsonSerializer.Deserialize(span, VisualStyleJsonContext.Default.VisualObjectIndexDocument);
            if (doc is null || doc.Version != CurrentVersion || doc.Entries is null) return null;
            var interned = new Dictionary<string, VisualObjectEntry>(doc.Entries.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in doc.Entries)
            {
                if (string.IsNullOrWhiteSpace(k) || v is null) continue;
                interned[k] = v.InternCanonicalIds();
            }
            return interned;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            System.Diagnostics.Debug.WriteLine($"VisualObjectIndex merge parse skipped: {ex.Message}");
            return null;
        }
    }

    private Dictionary<string, VisualObjectEntry> LoadFromDisk() =>
        TryRead(_filePath)
        ?? TryRead(_filePath + ".previous")
        ?? new Dictionary<string, VisualObjectEntry>(StringComparer.OrdinalIgnoreCase);

    private static Dictionary<string, VisualObjectEntry>? TryRead(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length == 0 || stream.Length > MaxIndexBytes) return null;
            var doc = JsonSerializer.Deserialize(stream, VisualStyleJsonContext.Default.VisualObjectIndexDocument);
            if (doc is null || doc.Version != CurrentVersion || doc.Entries is null) return null;
            var interned = new Dictionary<string, VisualObjectEntry>(doc.Entries.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in doc.Entries)
            {
                if (string.IsNullOrWhiteSpace(k) || v is null) continue;
                interned[k] = v.InternCanonicalIds();
            }
            return interned;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            System.Diagnostics.Debug.WriteLine($"VisualObjectIndex read skipped ({path}): {ex.Message}");
            return null;
        }
    }
}
