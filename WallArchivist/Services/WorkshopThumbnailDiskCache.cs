using System.IO;
using System.Text.Json;
using WallArchivist.Classification;

namespace WallArchivist.Services;

/// <summary>
/// Independent on-disk LRU cache exclusively for verified Steam Workshop preview thumbnails.
/// - Stored under Profile/cache/workshop-thumbs (never written to Classification History, checkpoints, or Git).
/// - NEVER stores Bilibili private covers.
/// - Invalidated automatically by UpdatedUnix (14-day TTL for known UpdatedUnix, 24-hour TTL when UpdatedUnix == 0).
/// - Budget: 256 MiB normal / 96 MiB low-memory mode; evicts LRU down to 80% when exceeded.
/// </summary>
internal sealed class WorkshopThumbnailDiskCache : IDisposable
{
    internal const string SubFolderName = "workshop-thumbs";
    internal const string IndexFileName = "index.json";
    public const long NormalMaxBytes = 256L * 1024 * 1024;
    public const long LowMemoryMaxBytes = 96L * 1024 * 1024;
    public const int MaxEntryBytes = 4 * 1024 * 1024;
    public static readonly TimeSpan KnownVersionTtl = TimeSpan.FromDays(14);
    public static readonly TimeSpan UnknownVersionTtl = TimeSpan.FromHours(24);

    private sealed class EntryRecord
    {
        public string Key { get; set; } = "";
        public string FileName { get; set; } = "";
        public ulong WorkshopId { get; set; }
        public ulong UpdatedUnix { get; set; }
        public int SizeTier { get; set; }
        public long ByteLength { get; set; }
        public long CreatedUtcTicks { get; set; }
        public long LastAccessedUtcTicks { get; set; }
    }

    private sealed class IndexPayload
    {
        public int Version { get; set; } = 1;
        public List<EntryRecord> Entries { get; set; } = [];
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly string _cacheDir;
    private readonly string _indexPath;
    private readonly object _sync = new();
    private readonly Dictionary<string, EntryRecord> _entries = new(StringComparer.Ordinal);
    private readonly Timer _flushTimer;
    private long _totalBytes;
    private long _maxBytes;
    private bool _dirty;
    private bool _disposed;

    public long MaxBytes => Volatile.Read(ref _maxBytes);
    public long TotalBytes { get { lock (_sync) return _totalBytes; } }
    public int EntryCount { get { lock (_sync) return _entries.Count; } }
    internal string CacheDirectory => _cacheDir;

    public WorkshopThumbnailDiskCache(bool lowMemory = false)
        : this(Path.Combine(LocalDataPaths.ProfileDirectory, "cache", SubFolderName), lowMemory)
    {
    }

    internal WorkshopThumbnailDiskCache(string cacheDirectory, bool lowMemory = false)
    {
        _cacheDir = cacheDirectory;
        _indexPath = Path.Combine(_cacheDir, IndexFileName);
        _maxBytes = lowMemory ? LowMemoryMaxBytes : NormalMaxBytes;
        LoadIndexSafe();
        _flushTimer = new Timer(_ => FlushIndexSafe(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public void SetLowMemory(bool lowMemory)
    {
        long budget = lowMemory ? LowMemoryMaxBytes : NormalMaxBytes;
        Interlocked.Exchange(ref _maxBytes, budget);
        lock (_sync)
        {
            if (EvictIfNeededLocked())
                ScheduleFlushLocked();
        }
    }

    public static string BuildKey(ulong workshopId, ulong updatedUnix, int sizeTier) =>
        $"{workshopId}_{updatedUnix}_{sizeTier}";

    public bool TryGet(ulong workshopId, ulong updatedUnix, int sizeTier, out byte[]? bytes)
    {
        bytes = null;
        if (workshopId == 0 || Volatile.Read(ref _disposed))
            return false;

        string key = BuildKey(workshopId, updatedUnix, sizeTier);
        string? filePath = null;
        DateTimeOffset now = DateTimeOffset.UtcNow;

        lock (_sync)
        {
            if (!_entries.TryGetValue(key, out var rec))
                return false;

            TimeSpan ttl = rec.UpdatedUnix > 0 ? KnownVersionTtl : UnknownVersionTtl;
            if (now.UtcTicks - rec.CreatedUtcTicks > ttl.Ticks)
            {
                RemoveEntryLocked(rec);
                ScheduleFlushLocked();
                return false;
            }

            filePath = Path.Combine(_cacheDir, rec.FileName);
            rec.LastAccessedUtcTicks = now.UtcTicks;
            _dirty = true;
            ScheduleFlushLocked();
        }

        try
        {
            if (filePath is null || !File.Exists(filePath))
            {
                lock (_sync)
                {
                    if (_entries.TryGetValue(key, out var missing))
                    {
                        RemoveEntryLocked(missing);
                        ScheduleFlushLocked();
                    }
                }
                return false;
            }

            byte[] data = File.ReadAllBytes(filePath);
            if (data.Length == 0 || data.Length > MaxEntryBytes || !WorkshopPreviewFormatHelper.IsValidImageHeader(data))
            {
                Invalidate(workshopId, updatedUnix, sizeTier);
                return false;
            }
            bytes = data;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Stores verified Steam thumbnail bytes atomically. Call ONLY after decode verification succeeds!
    /// </summary>
    public bool TryPut(ulong workshopId, ulong updatedUnix, int sizeTier, byte[] verifiedBytes)
    {
        if (workshopId == 0
            || verifiedBytes is not { Length: > 0 and <= MaxEntryBytes }
            || Volatile.Read(ref _disposed)
            || !WorkshopPreviewFormatHelper.IsValidImageHeader(verifiedBytes))
        {
            return false;
        }

        string key = BuildKey(workshopId, updatedUnix, sizeTier);
        string fileName = $"{key}.img";
        string finalPath = Path.Combine(_cacheDir, fileName);
        string tempPath = Path.Combine(_cacheDir, $"{key}.{Guid.NewGuid():N}.tmp");

        try
        {
            Directory.CreateDirectory(_cacheDir);
            File.WriteAllBytes(tempPath, verifiedBytes);
            File.Move(tempPath, finalPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDeleteFileQuietly(tempPath);
            return false;
        }

        long nowTicks = DateTimeOffset.UtcNow.UtcTicks;
        lock (_sync)
        {
            if (_disposed) return false;

            // Remove stale entries for the same workshopId + sizeTier with older UpdatedUnix.
            if (updatedUnix > 0)
            {
                var stale = _entries.Values
                    .Where(e => e.WorkshopId == workshopId && e.SizeTier == sizeTier && e.UpdatedUnix != updatedUnix)
                    .ToArray();
                foreach (var old in stale)
                    RemoveEntryLocked(old);
            }

            if (_entries.TryGetValue(key, out var existing))
            {
                _totalBytes = Math.Max(0, _totalBytes - existing.ByteLength);
                existing.ByteLength = verifiedBytes.Length;
                existing.CreatedUtcTicks = nowTicks;
                existing.LastAccessedUtcTicks = nowTicks;
                _totalBytes += verifiedBytes.Length;
            }
            else
            {
                var rec = new EntryRecord
                {
                    Key = key,
                    FileName = fileName,
                    WorkshopId = workshopId,
                    UpdatedUnix = updatedUnix,
                    SizeTier = sizeTier,
                    ByteLength = verifiedBytes.Length,
                    CreatedUtcTicks = nowTicks,
                    LastAccessedUtcTicks = nowTicks
                };
                _entries[key] = rec;
                _totalBytes += verifiedBytes.Length;
            }

            EvictIfNeededLocked();
            _dirty = true;
            ScheduleFlushLocked();
        }
        return true;
    }

    public void Invalidate(ulong workshopId, ulong updatedUnix, int sizeTier)
    {
        string key = BuildKey(workshopId, updatedUnix, sizeTier);
        lock (_sync)
        {
            if (_entries.TryGetValue(key, out var rec))
            {
                RemoveEntryLocked(rec);
                ScheduleFlushLocked();
            }
        }
    }

    public void FlushNow() => FlushIndexSafe();

    public void Dispose()
    {
        if (Volatile.Read(ref _disposed)) return;
        Volatile.Write(ref _disposed, true);
        try { _flushTimer.Dispose(); } catch (ObjectDisposedException) { }
        FlushIndexSafe();
    }

    private void LoadIndexSafe()
    {
        try
        {
            if (!File.Exists(_indexPath))
                return;
            IndexPayload? payload;
            using (var fs = new FileStream(_indexPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                payload = JsonSerializer.Deserialize<IndexPayload>(fs, JsonOpts);
            if (payload?.Entries is not { Count: > 0 })
                return;

            long nowTicks = DateTimeOffset.UtcNow.UtcTicks;
            lock (_sync)
            {
                foreach (var rec in payload.Entries)
                {
                    if (string.IsNullOrWhiteSpace(rec.Key) || string.IsNullOrWhiteSpace(rec.FileName))
                        continue;
                    TimeSpan ttl = rec.UpdatedUnix > 0 ? KnownVersionTtl : UnknownVersionTtl;
                    string fullPath = Path.Combine(_cacheDir, rec.FileName);
                    if (nowTicks - rec.CreatedUtcTicks > ttl.Ticks || !File.Exists(fullPath))
                    {
                        TryDeleteFileQuietly(fullPath);
                        _dirty = true;
                        continue;
                    }
                    _entries[rec.Key] = rec;
                    _totalBytes += Math.Max(0, rec.ByteLength);
                }
                if (EvictIfNeededLocked())
                    _dirty = true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Corrupt index degrades cleanly to empty cache.
        }
    }

    private bool EvictIfNeededLocked()
    {
        long budget = Volatile.Read(ref _maxBytes);
        if (_totalBytes <= budget)
            return false;

        long targetBytes = (long)(budget * 0.80);
        var ordered = _entries.Values
            .OrderBy(e => e.LastAccessedUtcTicks)
            .ToArray();

        bool removedAny = false;
        foreach (var rec in ordered)
        {
            if (_totalBytes <= targetBytes)
                break;
            RemoveEntryLocked(rec);
            removedAny = true;
        }
        return removedAny;
    }

    private void RemoveEntryLocked(EntryRecord rec)
    {
        if (_entries.Remove(rec.Key))
        {
            _totalBytes = Math.Max(0, _totalBytes - rec.ByteLength);
            TryDeleteFileQuietly(Path.Combine(_cacheDir, rec.FileName));
            _dirty = true;
        }
    }

    private void ScheduleFlushLocked()
    {
        if (_disposed) return;
        try { _flushTimer.Change(1500, Timeout.Infinite); }
        catch (ObjectDisposedException) { }
    }

    private void FlushIndexSafe()
    {
        IndexPayload? payload;
        lock (_sync)
        {
            if (!_dirty) return;
            _dirty = false;
            payload = new IndexPayload
            {
                Version = 1,
                Entries = _entries.Values.ToList()
            };
        }

        string tempPath = _indexPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(_cacheDir);
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 8192))
                JsonSerializer.Serialize(fs, payload, JsonOpts);
            File.Move(tempPath, _indexPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDeleteFileQuietly(tempPath);
            lock (_sync)
                _dirty = true;
        }
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
