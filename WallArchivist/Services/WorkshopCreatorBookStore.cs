using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace WallArchivist.Services;

internal sealed record WorkshopCreatorBookEntry(
    [property: JsonPropertyName("id")] ulong Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("seenUtc")] DateTimeOffset? SeenUtc = null);

internal sealed record WorkshopCreatorBookDocument
{
    public const int CurrentVersion = 1;

    [JsonPropertyName("v")]
    public int Version { get; set; } = CurrentVersion;

    [JsonPropertyName("pinned")]
    public WorkshopCreatorBookEntry[] Pinned { get; set; } = [];

    [JsonPropertyName("recent")]
    public WorkshopCreatorBookEntry[] Recent { get; set; } = [];
}

/// <summary>
/// Persists public pinned (&lt;=16) and recently viewed (&lt;=32) Steam Workshop creators
/// in <c>{ProfileDirectory}/workshop-creator-book.json</c> with atomic 2 s debounced off-UI writes (§3.7).
/// Stores only public SteamID64 + public persona names (zero titles, zero local paths).
/// </summary>
internal sealed class WorkshopCreatorBookStore : IDisposable
{
    public const string FileName = "workshop-creator-book.json";
    public const int MaxPinned = 16;
    public const int MaxRecent = 32;
    public const int MaxFileBytes = 512 * 1024;
    private static readonly TimeSpan SaveDebounce = TimeSpan.FromSeconds(2);

    private readonly string _filePath;
    private readonly TimeProvider _timeProvider;
    private readonly object _gate = new();
    private Timer? _debounceTimer;
    private WorkshopCreatorBookDocument _doc = new();
    private bool _loaded;
    private bool _dirty;
    private bool _disposed;
    private long _generation;

    public long Generation => Volatile.Read(ref _generation);

    public WorkshopCreatorBookStore(string? profileDirectory = null, TimeProvider? timeProvider = null)
    {
        string dir = string.IsNullOrWhiteSpace(profileDirectory)
            ? LocalDataPaths.ProfileDirectory
            : profileDirectory;
        _filePath = Path.Combine(dir, FileName);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public WorkshopCreatorBookDocument Load()
    {
        lock (_gate)
        {
            if (!_loaded)
            {
                _doc = Normalize(TryReadAtomic(_filePath) ?? new WorkshopCreatorBookDocument());
                _loaded = true;
            }
            return _doc;
        }
    }

    public WorkshopCreatorRef[] GetPinnedRefs()
    {
        var doc = Load();
        var list = new WorkshopCreatorRef[doc.Pinned.Length];
        for (int i = 0; i < doc.Pinned.Length; i++)
        {
            var e = doc.Pinned[i];
            list[i] = new WorkshopCreatorRef(e.Id, e.Name, WorkshopCreatorSource.Pinned);
        }
        return list;
    }

    public WorkshopCreatorRef[] GetRecentRefs()
    {
        var doc = Load();
        var list = new WorkshopCreatorRef[doc.Recent.Length];
        for (int i = 0; i < doc.Recent.Length; i++)
        {
            var e = doc.Recent[i];
            list[i] = new WorkshopCreatorRef(e.Id, e.Name, WorkshopCreatorSource.Recent, LastSeenUtc: e.SeenUtc);
        }
        return list;
    }

    public bool IsPinned(ulong steamId64)
    {
        if (steamId64 == 0) return false;
        var doc = Load();
        for (int i = 0; i < doc.Pinned.Length; i++)
        {
            if (doc.Pinned[i].Id == steamId64) return true;
        }
        return false;
    }

    public void SetPinned(ulong steamId64, string? displayName, bool pinned)
    {
        if (steamId64 == 0) return;
        string cleanName = SanitizeName(displayName, steamId64);
        lock (_gate)
        {
            EnsureLoadedLocked();
            var list = new List<WorkshopCreatorBookEntry>(_doc.Pinned.Length + 1);
            for (int i = 0; i < _doc.Pinned.Length; i++)
            {
                if (_doc.Pinned[i].Id != steamId64)
                    list.Add(_doc.Pinned[i]);
            }
            if (pinned)
            {
                list.Insert(0, new WorkshopCreatorBookEntry(steamId64, cleanName));
                if (list.Count > MaxPinned)
                    list.RemoveRange(MaxPinned, list.Count - MaxPinned);
            }
            _doc = _doc with { Pinned = list.ToArray() };
            MarkDirtyLocked();
        }
    }

    public void RecordRecent(ulong steamId64, string? displayName)
    {
        if (steamId64 == 0) return;
        string cleanName = SanitizeName(displayName, steamId64);
        var now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            EnsureLoadedLocked();
            var list = new List<WorkshopCreatorBookEntry>(_doc.Recent.Length + 1)
            {
                new(steamId64, cleanName, now)
            };
            for (int i = 0; i < _doc.Recent.Length && list.Count < MaxRecent; i++)
            {
                if (_doc.Recent[i].Id != steamId64)
                    list.Add(_doc.Recent[i]);
            }

            // Also refresh name on pinned entry if it was previously an ID placeholder.
            var pinned = _doc.Pinned;
            for (int i = 0; i < pinned.Length; i++)
            {
                if (pinned[i].Id == steamId64 && !string.Equals(pinned[i].Name, cleanName, StringComparison.Ordinal))
                {
                    var copy = (WorkshopCreatorBookEntry[])pinned.Clone();
                    copy[i] = copy[i] with { Name = cleanName };
                    pinned = copy;
                    break;
                }
            }

            _doc = _doc with { Pinned = pinned, Recent = list.ToArray() };
            MarkDirtyLocked();
        }
    }

    public void Flush()
    {
        WorkshopCreatorBookDocument? snapshot = null;
        lock (_gate)
        {
            _debounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            if (_dirty)
            {
                snapshot = _doc;
                _dirty = false;
            }
        }
        if (snapshot is not null)
            TryWriteAtomic(_filePath, snapshot);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _debounceTimer?.Dispose();
            _debounceTimer = null;
        }
        Flush();
    }

    private void EnsureLoadedLocked()
    {
        if (!_loaded)
        {
            _doc = Normalize(TryReadAtomic(_filePath) ?? new WorkshopCreatorBookDocument());
            _loaded = true;
        }
    }

    private void MarkDirtyLocked()
    {
        _dirty = true;
        Interlocked.Increment(ref _generation);
        if (_disposed) return;
        _debounceTimer ??= new Timer(OnDebounceTick, null, Timeout.Infinite, Timeout.Infinite);
        _debounceTimer.Change(SaveDebounce, Timeout.InfiniteTimeSpan);
    }

    private void OnDebounceTick(object? state)
    {
        try { Flush(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"WorkshopCreatorBookStore save skipped: {ex.Message}");
        }
    }

    private static string SanitizeName(string? name, ulong id)
    {
        string trimmed = (name ?? "").Trim();
        if (trimmed.Length == 0)
            return id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return trimmed.Length > 120 ? trimmed[..120] : trimmed;
    }

    private static WorkshopCreatorBookDocument Normalize(WorkshopCreatorBookDocument doc)
    {
        static WorkshopCreatorBookEntry[] Clean(WorkshopCreatorBookEntry[]? raw, int cap, bool keepSeen)
        {
            if (raw is null || raw.Length == 0) return [];
            var result = new List<WorkshopCreatorBookEntry>(Math.Min(raw.Length, cap));
            var seen = new HashSet<ulong>();
            for (int i = 0; i < raw.Length && result.Count < cap; i++)
            {
                var item = raw[i];
                if (item is null || item.Id == 0 || !seen.Add(item.Id)) continue;
                result.Add(new WorkshopCreatorBookEntry(
                    item.Id,
                    SanitizeName(item.Name, item.Id),
                    keepSeen ? item.SeenUtc : null));
            }
            return result.ToArray();
        }

        return new WorkshopCreatorBookDocument
        {
            Version = WorkshopCreatorBookDocument.CurrentVersion,
            Pinned = Clean(doc.Pinned, MaxPinned, keepSeen: false),
            Recent = Clean(doc.Recent, MaxRecent, keepSeen: true)
        };
    }

    private static WorkshopCreatorBookDocument? TryReadAtomic(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.Length > MaxFileBytes)
                return null;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var parsed = JsonSerializer.Deserialize(fs, AppStoresJsonContext.WebIndented.WorkshopCreatorBookDocument);
            if (parsed is null || parsed.Version != WorkshopCreatorBookDocument.CurrentVersion)
                return null;
            return parsed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or NotSupportedException)
        {
            return null;
        }
    }

    private static void TryWriteAtomic(string path, WorkshopCreatorBookDocument doc)
    {
        string tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(doc, AppStoresJsonContext.WebIndented.WorkshopCreatorBookDocument);
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            System.Diagnostics.Debug.WriteLine($"WorkshopCreatorBookStore write failed ({path}): {ex.Message}");
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
