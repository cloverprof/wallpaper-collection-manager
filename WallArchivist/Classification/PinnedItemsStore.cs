using System.IO;
using System.Text;
using System.Text.Json;
using WallArchivist.Services;

namespace WallArchivist.Classification;

internal sealed record PinnedItemsPayload(int Version, Dictionary<string, List<string>> Scopes);

/// <summary>
/// Scoped, ordered multi-pin persistence stored at {ProfileDirectory}\pinned-items.json.
/// Each scope ("all", "facet:&lt;Kind&gt;", "path:&lt;Kind&gt;:&lt;Id&gt;/...", "set:&lt;SetId&gt;") keeps an
/// ordered list of pinned folders ("folder:...") and wallpapers (IdentityOf).
/// </summary>
internal sealed class PinnedItemsStore(string profileDirectory)
{
    internal const string FileName = "pinned-items.json";
    internal const string AllScopeKey = "all";
    internal const int CurrentVersion = 1;
    internal const int MaxFileBytes = 4 * 1024 * 1024;
    internal const int MaxScopes = 10_000;
    internal const int MaxItemsPerScope = 2_000;

    internal static readonly JsonSerializerOptions ReadJsonOptions = new() { PropertyNameCaseInsensitive = true };
    internal static readonly JsonSerializerOptions WriteJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object _gate = new();
    private readonly string _path = Path.Combine(
        !string.IsNullOrWhiteSpace(profileDirectory) ? profileDirectory : throw new ArgumentException("Profile directory is required.", nameof(profileDirectory)),
        FileName);
    private Dictionary<string, List<string>> _scopes = new(StringComparer.OrdinalIgnoreCase);

    internal static string FacetScope(FacetKind kind) => $"facet:{kind}";
    internal static string PathScope(IReadOnlyList<FacetKey> path) =>
        path.Count == 0 ? AllScopeKey : "path:" + string.Join('/', path.Select(static k => $"{k.Kind}:{k.Id}"));
    internal static string SetScope(Guid setId) => $"set:{setId:D}";
    internal static string FolderItemKey(FacetKey key) => $"folder:{key.Kind}:{key.Id}";
    internal static string SetFolderItemKey(Guid folderId) => $"folder:Set:{folderId:D}";
    internal static string? WallpaperItemKey(WallpaperInfo wallpaper) => ClassificationFolderCover.IdentityOf(wallpaper);
    internal static bool IsFolderItemKey(string key) => key.StartsWith("folder:", StringComparison.OrdinalIgnoreCase);

    internal void Load() => Reload();

    internal void Reload()
    {
        var loaded = ReadFromDisk(_path);
        lock (_gate) _scopes = loaded;
    }

    internal string[] GetPinned(string scope)
    {
        string normScope = NormalizeToken(scope, 512);
        if (normScope.Length == 0) return [];
        lock (_gate)
            return _scopes.TryGetValue(normScope, out var list) && list.Count > 0 ? [.. list] : [];
    }

    internal bool HasPins(string scope)
    {
        string normScope = NormalizeToken(scope, 512);
        if (normScope.Length == 0) return false;
        lock (_gate) return _scopes.TryGetValue(normScope, out var list) && list.Count > 0;
    }

    internal bool IsPinned(string scope, string? itemKey)
    {
        string normScope = NormalizeToken(scope, 512);
        string normKey = NormalizeToken(itemKey, 1024);
        if (normScope.Length == 0 || normKey.Length == 0) return false;
        lock (_gate)
            return _scopes.TryGetValue(normScope, out var list) && FindIndex(list, normKey) >= 0;
    }

    internal (int Index, int Count) SameKindPosition(string scope, string? itemKey)
    {
        string normScope = NormalizeToken(scope, 512);
        string normKey = NormalizeToken(itemKey, 1024);
        if (normScope.Length == 0 || normKey.Length == 0) return (-1, 0);
        bool targetIsFolder = IsFolderItemKey(normKey);
        lock (_gate)
        {
            if (!_scopes.TryGetValue(normScope, out var list) || list.Count == 0) return (-1, 0);
            int idx = -1, count = 0;
            foreach (string entry in list)
            {
                if (IsFolderItemKey(entry) != targetIsFolder) continue;
                if (StringComparer.OrdinalIgnoreCase.Equals(entry, normKey)) idx = count;
                count++;
            }
            return idx < 0 ? (-1, 0) : (idx, count);
        }
    }

    internal bool Pin(string scope, IEnumerable<string> keys)
    {
        string normScope = NormalizeToken(scope, 512);
        if (normScope.Length == 0 || keys is null) return false;
        lock (_gate)
        {
            if (!_scopes.TryGetValue(normScope, out var list))
            {
                if (_scopes.Count >= MaxScopes) return false;
                list = [];
            }

            List<string>? next = null;
            foreach (string raw in keys)
            {
                string key = NormalizeToken(raw, 1024);
                var active = next ?? list;
                if (key.Length == 0 || active.Count >= MaxItemsPerScope || FindIndex(active, key) >= 0) continue;
                next ??= [.. list];
                next.Add(key);
            }
            if (next is null) return false;
            CommitScopeLocked(normScope, next);
            return true;
        }
    }

    internal bool Unpin(string scope, IEnumerable<string> keys)
    {
        string normScope = NormalizeToken(scope, 512);
        if (normScope.Length == 0 || keys is null) return false;
        var targets = keys.Select(static k => NormalizeToken(k, 1024))
            .Where(static k => k.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (targets.Count == 0) return false;

        lock (_gate)
        {
            if (!_scopes.TryGetValue(normScope, out var list) || list.Count == 0) return false;
            var remaining = list.Where(entry => !targets.Contains(entry)).ToList();
            if (remaining.Count == list.Count) return false;
            CommitScopeLocked(normScope, remaining);
            return true;
        }
    }

    internal bool MoveToTop(string scope, string key) => MoveSameKind(scope, key, delta: int.MinValue);
    internal bool MoveUp(string scope, string key) => MoveSameKind(scope, key, delta: -1);
    internal bool MoveDown(string scope, string key) => MoveSameKind(scope, key, delta: 1);

    private bool MoveSameKind(string scope, string rawKey, int delta)
    {
        string normScope = NormalizeToken(scope, 512);
        string normKey = NormalizeToken(rawKey, 1024);
        if (normScope.Length == 0 || normKey.Length == 0) return false;
        bool isFolder = IsFolderItemKey(normKey);

        lock (_gate)
        {
            if (!_scopes.TryGetValue(normScope, out var list) || list.Count < 2) return false;
            var sameKindIndices = new List<int>();
            int posInKind = -1;
            for (int i = 0; i < list.Count; i++)
            {
                if (IsFolderItemKey(list[i]) != isFolder) continue;
                if (StringComparer.OrdinalIgnoreCase.Equals(list[i], normKey)) posInKind = sameKindIndices.Count;
                sameKindIndices.Add(i);
            }
            if (posInKind < 0 || sameKindIndices.Count < 2) return false;

            var next = new List<string>(list);
            if (delta == int.MinValue)
            {
                if (posInKind == 0) return false;
                string moving = next[sameKindIndices[posInKind]];
                for (int k = posInKind; k > 0; k--) next[sameKindIndices[k]] = next[sameKindIndices[k - 1]];
                next[sameKindIndices[0]] = moving;
            }
            else
            {
                int targetPos = posInKind + delta;
                if (targetPos < 0 || targetPos >= sameKindIndices.Count) return false;
                int fromIdx = sameKindIndices[posInKind], toIdx = sameKindIndices[targetPos];
                (next[fromIdx], next[toIdx]) = (next[toIdx], next[fromIdx]);
            }
            CommitScopeLocked(normScope, next);
            return true;
        }
    }

    internal bool Reorder(string scope, IEnumerable<string> orderedKeys)
    {
        string normScope = NormalizeToken(scope, 512);
        if (normScope.Length == 0 || orderedKeys is null) return false;
        var next = NormalizeList(orderedKeys);
        lock (_gate)
        {
            var current = _scopes.TryGetValue(normScope, out var list) ? list : [];
            if (current.Count == next.Count && current.SequenceEqual(next, StringComparer.OrdinalIgnoreCase)) return false;
            if (next.Count > 0 && !_scopes.ContainsKey(normScope) && _scopes.Count >= MaxScopes) return false;
            CommitScopeLocked(normScope, next);
            return true;
        }
    }

    internal string[] SnapshotScope(string scope) => GetPinned(scope);

    internal void RestoreScope(string scope, IReadOnlyList<string>? snapshot)
    {
        string normScope = NormalizeToken(scope, 512);
        if (normScope.Length == 0) return;
        var normalized = snapshot is null ? [] : NormalizeList(snapshot);
        lock (_gate) CommitScopeLocked(normScope, normalized);
    }

    internal T[] ApplyPinnedOrder<T>(string scope, T[] sortedItems, Func<T, string?> keySelector, Func<T, bool> isFolder)
    {
        if (sortedItems.Length < 2) return sortedItems;
        var pinned = GetPinned(scope);
        if (pinned.Length == 0) return sortedItems;

        var ranks = new Dictionary<string, int>(pinned.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < pinned.Length; i++) ranks.TryAdd(pinned[i], i);

        var pinnedFolders = new List<(int Rank, T Item)>();
        var unpinnedFolders = new List<T>();
        var pinnedWallpapers = new List<(int Rank, T Item)>();
        var unpinnedWallpapers = new List<T>();

        foreach (var item in sortedItems)
        {
            string? key = keySelector(item);
            bool folder = isFolder(item);
            if (!string.IsNullOrEmpty(key) && ranks.TryGetValue(key, out int rank))
            {
                if (folder) pinnedFolders.Add((rank, item));
                else pinnedWallpapers.Add((rank, item));
            }
            else
            {
                if (folder) unpinnedFolders.Add(item);
                else unpinnedWallpapers.Add(item);
            }
        }
        if (pinnedFolders.Count == 0 && pinnedWallpapers.Count == 0) return sortedItems;
        if (pinnedFolders.Count > 1) pinnedFolders.Sort(static (a, b) => a.Rank.CompareTo(b.Rank));
        if (pinnedWallpapers.Count > 1) pinnedWallpapers.Sort(static (a, b) => a.Rank.CompareTo(b.Rank));

        var result = new T[sortedItems.Length];
        int cursor = 0;
        foreach (var (_, item) in pinnedFolders) result[cursor++] = item;
        foreach (var item in unpinnedFolders) result[cursor++] = item;
        foreach (var (_, item) in pinnedWallpapers) result[cursor++] = item;
        foreach (var item in unpinnedWallpapers) result[cursor++] = item;
        return result;
    }

    internal static byte[] MergeJsonBytes(byte[] localBytes, byte[] importedBytes)
    {
        var local = ParseScopes(StripUtf8Bom(localBytes));
        var imported = ParseScopes(StripUtf8Bom(importedBytes));
        if (local.Count == 0 && imported.Count == 0)
            return localBytes.Length > 0 ? localBytes : importedBytes;

        foreach (var (scope, impList) in imported)
        {
            if (!local.TryGetValue(scope, out var locList))
            {
                if (local.Count >= MaxScopes) break;
                local[scope] = [.. impList];
                continue;
            }
            var seen = new HashSet<string>(locList, StringComparer.OrdinalIgnoreCase);
            foreach (string key in impList)
            {
                if (locList.Count >= MaxItemsPerScope) break;
                if (seen.Add(key)) locList.Add(key);
            }
        }
        return JsonSerializer.SerializeToUtf8Bytes(new PinnedItemsPayload(CurrentVersion, local), ClassificationJsonContext.PinnedWrite.PinnedItemsPayload);
    }

    private void CommitScopeLocked(string normScope, List<string>? next)
    {
        bool hadPrev = _scopes.TryGetValue(normScope, out var prev);
        if (next is { Count: > 0 }) _scopes[normScope] = next;
        else _scopes.Remove(normScope);
        try
        {
            SaveLocked();
        }
        catch
        {
            if (hadPrev && prev is not null) _scopes[normScope] = prev;
            else _scopes.Remove(normScope);
            throw;
        }
    }

    private void SaveLocked() =>
        ClassificationStore.WriteAtomic(_path, JsonSerializer.Serialize(new PinnedItemsPayload(CurrentVersion, _scopes), ClassificationJsonContext.PinnedWrite.PinnedItemsPayload), keepBackup: true);

    private static Dictionary<string, List<string>> ReadFromDisk(string path)
    {
        foreach (string candidate in new[] { path, path + ".previous" })
        {
            if (!File.Exists(candidate)) continue;
            try
            {
                var info = new FileInfo(candidate);
                if (info.Length <= 0 || info.Length > MaxFileBytes) continue;
                return ParseScopes(StripUtf8Bom(File.ReadAllBytes(candidate)), throwOnInvalid: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidDataException)
            {
                System.Diagnostics.Debug.WriteLine($"Could not read pinned items from {candidate}: {ex.Message}");
            }
        }
        return new(StringComparer.OrdinalIgnoreCase);
    }

    private static Dictionary<string, List<string>> ParseScopes(ReadOnlySpan<byte> utf8Bytes, bool throwOnInvalid = false)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (utf8Bytes.IsEmpty) return result;
        PinnedItemsPayload? payload;
        try { payload = JsonSerializer.Deserialize(utf8Bytes, ClassificationJsonContext.PinnedRead.PinnedItemsPayload); }
        catch (JsonException) { if (throwOnInvalid) throw; return result; }
        if (payload?.Scopes is null) return result;

        foreach (var (rawScope, rawList) in payload.Scopes)
        {
            if (result.Count >= MaxScopes) break;
            string scope = NormalizeToken(rawScope, 512);
            if (scope.Length == 0 || rawList is null) continue;
            var normalized = NormalizeList(rawList);
            if (normalized.Count == 0) continue;
            if (!result.TryGetValue(scope, out var existing)) result[scope] = normalized;
            else
            {
                var seen = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
                foreach (string key in normalized)
                {
                    if (existing.Count >= MaxItemsPerScope) break;
                    if (seen.Add(key)) existing.Add(key);
                }
            }
        }
        return result;
    }

    private static ReadOnlySpan<byte> StripUtf8Bom(byte[] bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? bytes.AsSpan(3) : bytes.AsSpan();

    private static List<string> NormalizeList(IEnumerable<string> rawKeys)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in rawKeys)
        {
            string key = NormalizeToken(raw, 1024);
            if (key.Length == 0 || !seen.Add(key)) continue;
            result.Add(key);
            if (result.Count >= MaxItemsPerScope) break;
        }
        return result;
    }

    private static string NormalizeToken(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        string trimmed = value.Trim();
        if (trimmed.Length == 0 || trimmed.Length > maxLen) return "";
        foreach (char c in trimmed)
            if (char.IsControl(c)) return "";
        return trimmed;
    }

    private static int FindIndex(List<string> list, string key)
    {
        for (int i = 0; i < list.Count; i++)
            if (StringComparer.OrdinalIgnoreCase.Equals(list[i], key)) return i;
        return -1;
    }
}
