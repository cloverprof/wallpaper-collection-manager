using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using WallArchivist.Classification;

namespace WallArchivist.Services;

/// <summary>
/// Lightweight persisted record of how recently and how often a wallpaper was applied.
/// Stored as a tiny bounded JSON file in the active WallArchivist profile directory.
/// </summary>
public sealed class WallpaperUsageEntry
{
    [JsonPropertyName("last")]
    public long LastAppliedUnixMs { get; set; }

    [JsonPropertyName("count")]
    public int ApplyCount { get; set; }
}

/// <summary>
/// Thread-safe, backward-compatible store for wallpaper apply timestamps and counts.
/// Never throws on missing/corrupt/oversized files; degrades cleanly to an empty map.
/// </summary>
public sealed class WallpaperUsageHistoryStore
{
    public const string FileName = "random-deck-history.json";
    private const int MaxEntries = 10_000;
    private const int MaxFileBytes = 4 * 1024 * 1024;
    private const int CurrentVersion = 1;

    internal sealed class PersistedPayload
    {
        [JsonPropertyName("version")]
        public int Version { get; set; } = CurrentVersion;

        [JsonPropertyName("entries")]
        public Dictionary<string, WallpaperUsageEntry>? Entries { get; set; }
    }

    private readonly object _gate = new();
    private readonly string _filePath;
    private readonly Dictionary<string, WallpaperUsageEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private bool _loaded;

    public WallpaperUsageHistoryStore() : this(LocalDataPaths.ProfileDirectory) { }

    public WallpaperUsageHistoryStore(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
            throw new ArgumentException("Profile directory must not be empty.", nameof(directoryPath));
        _filePath = Path.Combine(directoryPath, FileName);
    }

    public string FilePath => _filePath;

    public static string NormalizeKey(string? projectJsonPath) =>
        string.IsNullOrWhiteSpace(projectJsonPath) ? "" : projectJsonPath.Trim().Replace('/', '\\');

    public void EnsureLoaded()
    {
        lock (_gate)
        {
            if (_loaded) return;
            _loaded = true;
            LoadUnlocked();
        }
    }

    public void RecordApplied(string? projectJsonPath, DateTimeOffset? appliedAt = null, bool persist = true)
    {
        string key = NormalizeKey(projectJsonPath);
        if (key.Length == 0) return;
        long unixMs = (appliedAt ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds();

        lock (_gate)
        {
            if (!_loaded)
            {
                _loaded = true;
                LoadUnlocked();
            }

            if (_entries.TryGetValue(key, out var existing))
            {
                existing.LastAppliedUnixMs = Math.Max(existing.LastAppliedUnixMs, unixMs);
                existing.ApplyCount = Math.Min(int.MaxValue - 1, existing.ApplyCount + 1);
            }
            else
            {
                _entries[key] = new WallpaperUsageEntry
                {
                    LastAppliedUnixMs = unixMs,
                    ApplyCount = 1
                };
            }

            TrimIfNeededUnlocked();
            if (persist) SaveUnlocked();
        }
    }

    public bool TryGetEntry(string? projectJsonPath, out WallpaperUsageEntry entry)
    {
        string key = NormalizeKey(projectJsonPath);
        if (key.Length == 0)
        {
            entry = new WallpaperUsageEntry();
            return false;
        }

        lock (_gate)
        {
            if (!_loaded)
            {
                _loaded = true;
                LoadUnlocked();
            }

            if (_entries.TryGetValue(key, out var stored))
            {
                entry = new WallpaperUsageEntry
                {
                    LastAppliedUnixMs = stored.LastAppliedUnixMs,
                    ApplyCount = stored.ApplyCount
                };
                return true;
            }
        }

        entry = new WallpaperUsageEntry();
        return false;
    }

    public long GetLastAppliedUnixMs(string? projectJsonPath) =>
        TryGetEntry(projectJsonPath, out var entry) ? entry.LastAppliedUnixMs : 0;

    public int GetApplyCount(string? projectJsonPath) =>
        TryGetEntry(projectJsonPath, out var entry) ? entry.ApplyCount : 0;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                if (!_loaded)
                {
                    _loaded = true;
                    LoadUnlocked();
                }
                return _entries.Count;
            }
        }
    }

    public IReadOnlyDictionary<string, WallpaperUsageEntry> Snapshot()
    {
        lock (_gate)
        {
            if (!_loaded)
            {
                _loaded = true;
                LoadUnlocked();
            }
            return _entries.ToDictionary(
                pair => pair.Key,
                pair => new WallpaperUsageEntry
                {
                    LastAppliedUnixMs = pair.Value.LastAppliedUnixMs,
                    ApplyCount = pair.Value.ApplyCount
                },
                StringComparer.OrdinalIgnoreCase);
        }
    }

    public void Save()
    {
        lock (_gate)
        {
            if (!_loaded)
            {
                _loaded = true;
                LoadUnlocked();
            }
            SaveUnlocked();
        }
    }

    private void LoadUnlocked()
    {
        _entries.Clear();
        try
        {
            if (!File.Exists(_filePath)) return;
            using var stream = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is <= 0 or > MaxFileBytes) return;
            var payload = JsonSerializer.Deserialize(stream, AppStoresDefaultJsonContext.Default.PersistedPayload);
            if (payload?.Entries is not { Count: > 0 } loaded) return;

            foreach (var (rawKey, rawValue) in loaded)
            {
                string key = NormalizeKey(rawKey);
                if (key.Length == 0 || rawValue is null) continue;
                _entries[key] = new WallpaperUsageEntry
                {
                    LastAppliedUnixMs = Math.Max(0, rawValue.LastAppliedUnixMs),
                    ApplyCount = Math.Max(0, rawValue.ApplyCount)
                };
            }
            TrimIfNeededUnlocked();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or NotSupportedException)
        {
            // Backward-compatible graceful degradation for missing/corrupt history files.
            _entries.Clear();
        }
    }

    private void SaveUnlocked()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var payload = new PersistedPayload
            {
                Version = CurrentVersion,
                Entries = _entries
            };
            string json = JsonSerializer.Serialize(payload, AppStoresDefaultJsonContext.Default.PersistedPayload);
            ClassificationStore.WriteAtomic(_filePath, json);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not persist random deck history: {error.Message}");
        }
    }

    private void TrimIfNeededUnlocked()
    {
        if (_entries.Count <= MaxEntries) return;
        // Evict the most stale entries? Actually keep the most recently applied entries
        // so "recently played" stays accurate when trimming at 10,000 items.
        var toRemove = _entries
            .OrderBy(pair => pair.Value.LastAppliedUnixMs)
            .ThenBy(pair => pair.Value.ApplyCount)
            .Take(_entries.Count - MaxEntries)
            .Select(pair => pair.Key)
            .ToArray();
        foreach (string key in toRemove) _entries.Remove(key);
    }
}

/// <summary>
/// Single slot inside a Random Pick Deck batch.
/// </summary>
public sealed record DeckSlot(int Index, WallpaperInfo Wallpaper, bool IsPinned);

/// <summary>
/// Pure selection engine for the Random Pick Deck ("壁纸盲盒 / 随机抽卡精选").
/// Supports batch sizes 3/6/9/12, exact-slot pin preservation across rerolls,
/// zero-duplicate batches, anti-repeat session history ring with wraparound,
/// and "Unplayed First (冷门优先)" weighted sampling.
/// </summary>
public sealed class RandomPickDeckService
{
    public static readonly int[] SupportedBatchSizes = [3, 6, 9, 12];
    public const int MinBatchSize = 1;
    public const int MaxBatchSize = 48;
    public const int DefaultBatchSize = 6;
    public const int DefaultHistoryCapacity = 256;

    private readonly WallpaperUsageHistoryStore? _usageHistory;
    private readonly int _historyCapacity;
    private readonly Queue<string> _recentRing = new();
    private readonly HashSet<string> _recentSet = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<DeckSlot> _slots = [];

    public RandomPickDeckService(WallpaperUsageHistoryStore? usageHistory = null, int historyCapacity = DefaultHistoryCapacity)
    {
        _usageHistory = usageHistory;
        _historyCapacity = Math.Max(0, historyCapacity);
    }

    public WallpaperUsageHistoryStore? UsageHistory => _usageHistory;
    public IReadOnlyList<DeckSlot> Slots => _slots;
    public int RecentHistoryCount => _recentSet.Count;
    public int PinnedCount => _slots.Count(s => s.IsPinned);

    public static int NormalizeBatchSize(int batchSize)
    {
        if (batchSize <= 0) return DefaultBatchSize;
        return Math.Clamp(batchSize, MinBatchSize, MaxBatchSize);
    }

    public static List<WallpaperInfo> DeduplicatePool(IReadOnlyList<WallpaperInfo> pool)
    {
        if (pool is null || pool.Count == 0) return [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unique = new List<WallpaperInfo>(pool.Count);
        foreach (var item in pool)
        {
            if (item is null) continue;
            string key = WallpaperUsageHistoryStore.NormalizeKey(item.ProjectJsonPath);
            if (key.Length == 0) continue;
            if (seen.Add(key)) unique.Add(item);
        }
        return unique;
    }

    /// <summary>
    /// Clears current slots and pins and draws a fresh batch of up to <paramref name="batchSize"/> wallpapers.
    /// </summary>
    public IReadOnlyList<DeckSlot> DrawInitial(
        IReadOnlyList<WallpaperInfo> pool,
        int batchSize = DefaultBatchSize,
        bool unplayedFirst = false,
        Func<double>? nextDouble = null,
        DateTimeOffset? now = null)
    {
        _slots.Clear();
        return RerollUnpinned(pool, batchSize, unplayedFirst, nextDouble, now);
    }

    /// <summary>
    /// Keeps every pinned card in its exact slot index (compacting only if the batch size shrunk below
    /// the pinned count or a pinned slot index exceeds the new target count) and draws fresh,
    /// non-duplicate replacements for every unpinned slot.
    /// </summary>
    public IReadOnlyList<DeckSlot> RerollUnpinned(
        IReadOnlyList<WallpaperInfo> pool,
        int batchSize = DefaultBatchSize,
        bool unplayedFirst = false,
        Func<double>? nextDouble = null,
        DateTimeOffset? now = null)
    {
        int targetSize = Math.Max(0, batchSize);
        var uniquePool = DeduplicatePool(pool);
        int finalCount = Math.Min(targetSize, uniquePool.Count);
        if (finalCount == 0)
        {
            _slots.Clear();
            return _slots;
        }

        var poolByKey = new Dictionary<string, WallpaperInfo>(uniquePool.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var item in uniquePool)
            poolByKey[WallpaperUsageHistoryStore.NormalizeKey(item.ProjectJsonPath)] = item;

        // Gather currently pinned cards that still exist in the pool (or preserve them in place even if filtered?
        // Only keep pinned cards whose key is valid and deduplicate).
        var placed = new DeckSlot?[finalCount];
        var usedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var overflowPinned = new List<DeckSlot>();

        foreach (var slot in _slots)
        {
            if (!slot.IsPinned) continue;
            string key = WallpaperUsageHistoryStore.NormalizeKey(slot.Wallpaper.ProjectJsonPath);
            if (key.Length == 0 || !usedKeys.Add(key)) continue;

            // If pool still contains the pinned wallpaper, refresh the object reference; otherwise keep the pinned card alive.
            var wallpaper = poolByKey.TryGetValue(key, out var refreshed) ? refreshed : slot.Wallpaper;
            if (slot.Index >= 0 && slot.Index < finalCount && placed[slot.Index] is null)
            {
                placed[slot.Index] = new DeckSlot(slot.Index, wallpaper, IsPinned: true);
            }
            else
            {
                overflowPinned.Add(new DeckSlot(-1, wallpaper, IsPinned: true));
            }
        }

        // If batch size shrunk or pool changed, place any overflow pinned items into remaining slots (up to finalCount).
        if (overflowPinned.Count > 0)
        {
            int overflowIdx = 0;
            for (int i = 0; i < finalCount && overflowIdx < overflowPinned.Count; i++)
            {
                if (placed[i] is not null) continue;
                placed[i] = new DeckSlot(i, overflowPinned[overflowIdx++].Wallpaper, IsPinned: true);
            }
        }

        int needed = 0;
        for (int i = 0; i < finalCount; i++)
        {
            if (placed[i] is null) needed++;
        }

        if (needed > 0)
        {
            // Also avoid repeating the cards that were just shown in unpinned slots if pool has enough alternatives.
            var previousUnpinnedKeys = _slots
                .Where(s => !s.IsPinned)
                .Select(s => WallpaperUsageHistoryStore.NormalizeKey(s.Wallpaper.ProjectJsonPath))
                .Where(k => k.Length > 0)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var drawn = DrawWithoutDuplicates(
                uniquePool,
                needed,
                usedKeys,
                previousUnpinnedKeys,
                unplayedFirst,
                nextDouble,
                now ?? DateTimeOffset.UtcNow);

            int drawIdx = 0;
            for (int i = 0; i < finalCount && drawIdx < drawn.Count; i++)
            {
                if (placed[i] is null)
                {
                    placed[i] = new DeckSlot(i, drawn[drawIdx++], IsPinned: false);
                }
            }
        }

        _slots.Clear();
        for (int i = 0; i < finalCount; i++)
        {
            if (placed[i] is { } slot) _slots.Add(slot);
        }
        return _slots;
    }

    public bool TogglePin(int slotIndex)
    {
        for (int i = 0; i < _slots.Count; i++)
        {
            if (_slots[i].Index != slotIndex) continue;
            bool next = !_slots[i].IsPinned;
            _slots[i] = _slots[i] with { IsPinned = next };
            return next;
        }
        return false;
    }

    public void SetPinned(int slotIndex, bool pinned)
    {
        for (int i = 0; i < _slots.Count; i++)
        {
            if (_slots[i].Index != slotIndex) continue;
            _slots[i] = _slots[i] with { IsPinned = pinned };
            return;
        }
    }

    public void ClearPins()
    {
        for (int i = 0; i < _slots.Count; i++)
        {
            if (_slots[i].IsPinned)
                _slots[i] = _slots[i] with { IsPinned = false };
        }
    }

    /// <summary>
    /// Drops pins (and clears unpinned slots) whose wallpapers are no longer inside <paramref name="pool"/>.
    /// Returns the number of pinned cards that were removed because they fell outside the new pool.
    /// </summary>
    public int PruneSlotsOutsidePool(IReadOnlyList<WallpaperInfo> pool)
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var wp in pool)
        {
            string key = WallpaperUsageHistoryStore.NormalizeKey(wp?.ProjectJsonPath);
            if (key.Length > 0) allowed.Add(key);
        }

        int prunedPins = 0;
        for (int i = _slots.Count - 1; i >= 0; i--)
        {
            string key = WallpaperUsageHistoryStore.NormalizeKey(_slots[i].Wallpaper.ProjectJsonPath);
            if (allowed.Contains(key)) continue;
            if (_slots[i].IsPinned) prunedPins++;
            _slots.RemoveAt(i);
        }
        return prunedPins;
    }

    public void ClearHistory()
    {
        _recentRing.Clear();
        _recentSet.Clear();
    }

    public bool IsNeverApplied(WallpaperInfo wallpaper) =>
        _usageHistory is null || _usageHistory.GetLastAppliedUnixMs(wallpaper.ProjectJsonPath) == 0;

    public double ComputeWeight(WallpaperInfo wallpaper, bool unplayedFirst, DateTimeOffset now)
    {
        if (!unplayedFirst || _usageHistory is null) return 1.0;

        if (!_usageHistory.TryGetEntry(wallpaper.ProjectJsonPath, out var entry) || entry.LastAppliedUnixMs <= 0)
        {
            return 10.0;
        }

        double ageDays = Math.Max(0, (now.ToUnixTimeMilliseconds() - entry.LastAppliedUnixMs) / 86_400_000.0);
        double recencyWeight = ageDays switch
        {
            >= 90 => 6.0,
            >= 30 => 3.5,
            >= 7 => 1.8,
            >= 1 => 0.7,
            _ => 0.2
        };
        double frequencyDamping = 1.0 + 0.15 * Math.Min(entry.ApplyCount, 20);
        return Math.Max(0.05, recencyWeight / frequencyDamping);
    }

    /// <summary>
    /// Draws up to <paramref name="count"/> unique wallpapers from <paramref name="uniquePool"/>,
    /// avoiding <paramref name="excludedKeys"/> and honoring the anti-repeat history ring with graceful wraparound.
    /// </summary>
    internal List<WallpaperInfo> DrawWithoutDuplicates(
        IReadOnlyList<WallpaperInfo> uniquePool,
        int count,
        HashSet<string> excludedKeys,
        HashSet<string>? softAvoidKeys,
        bool unplayedFirst,
        Func<double>? nextDouble,
        DateTimeOffset now)
    {
        var results = new List<WallpaperInfo>(count);
        if (count <= 0 || uniquePool.Count == 0) return results;

        var rng = nextDouble ?? (() => Random.Shared.NextDouble());

        // Partition available candidates into fresh (not in recent ring) and recycled.
        var fresh = new List<WallpaperInfo>();
        var softAvoidFresh = new List<WallpaperInfo>();
        var recycled = new List<WallpaperInfo>();
        var softAvoidRecycled = new List<WallpaperInfo>();

        foreach (var item in uniquePool)
        {
            string key = WallpaperUsageHistoryStore.NormalizeKey(item.ProjectJsonPath);
            if (key.Length == 0 || excludedKeys.Contains(key)) continue;

            bool isRecent = _recentSet.Contains(key);
            bool isSoftAvoid = softAvoidKeys is not null && softAvoidKeys.Contains(key);

            if (!isRecent && !isSoftAvoid) fresh.Add(item);
            else if (!isRecent) softAvoidFresh.Add(item);
            else if (!isSoftAvoid) recycled.Add(item);
            else softAvoidRecycled.Add(item);
        }

        // First fill from truly fresh candidates.
        TakeWeighted(fresh, count - results.Count, results, excludedKeys, unplayedFirst, rng, now);

        // Next wrap the history ring if we still need more cards.
        if (results.Count < count)
        {
            TakeWeighted(softAvoidFresh, count - results.Count, results, excludedKeys, unplayedFirst, rng, now);
        }

        if (results.Count < count)
        {
            // History ring exhausted for this pool: reset ring while keeping the cards we are placing now.
            ClearHistory();
            TakeWeighted(recycled, count - results.Count, results, excludedKeys, unplayedFirst, rng, now);
        }

        if (results.Count < count)
        {
            TakeWeighted(softAvoidRecycled, count - results.Count, results, excludedKeys, unplayedFirst, rng, now);
        }

        foreach (var item in results)
        {
            RecordRecent(WallpaperUsageHistoryStore.NormalizeKey(item.ProjectJsonPath));
        }

        return results;
    }

    private void TakeWeighted(
        List<WallpaperInfo> bucket,
        int takeCount,
        List<WallpaperInfo> destination,
        HashSet<string> excludedKeys,
        bool unplayedFirst,
        Func<double> nextDouble,
        DateTimeOffset now)
    {
        if (takeCount <= 0 || bucket.Count == 0) return;

        int remainingToTake = Math.Min(takeCount, bucket.Count);
        int remaining = bucket.Count;
        var weights = new double[remaining];
        double totalWeight = 0;
        for (int i = 0; i < remaining; i++)
        {
            double w = ComputeWeight(bucket[i], unplayedFirst, now);
            weights[i] = w;
            totalWeight += w;
        }

        for (int pick = 0; pick < remainingToTake; pick++)
        {
            double roll = Math.Clamp(nextDouble(), 0.0, 0.999999999) * totalWeight;
            double acc = 0;
            int selectedIndex = remaining - 1;
            for (int i = 0; i < remaining; i++)
            {
                acc += weights[i];
                if (roll < acc)
                {
                    selectedIndex = i;
                    break;
                }
            }

            var chosen = bucket[selectedIndex];
            totalWeight -= weights[selectedIndex];
            bucket.RemoveAt(selectedIndex);
            remaining--;
            if (selectedIndex < remaining)
                Array.Copy(weights, selectedIndex + 1, weights, selectedIndex, remaining - selectedIndex);
            if (totalWeight <= 0 && remaining > 0)
            {
                totalWeight = 0;
                for (int i = 0; i < remaining; i++)
                    totalWeight += weights[i];
            }

            string key = WallpaperUsageHistoryStore.NormalizeKey(chosen.ProjectJsonPath);
            if (excludedKeys.Add(key))
            {
                destination.Add(chosen);
            }
        }
    }

    private void RecordRecent(string normalizedKey)
    {
        if (_historyCapacity <= 0 || normalizedKey.Length == 0) return;
        if (!_recentSet.Add(normalizedKey)) return;
        _recentRing.Enqueue(normalizedKey);
        while (_recentRing.Count > _historyCapacity)
        {
            string oldest = _recentRing.Dequeue();
            _recentSet.Remove(oldest);
        }
    }
}

/// <summary>
/// Single-elimination 1v1 Quick PK tournament ("二选一决胜").
/// Automatically picks a bracket of 8 (or 4 when pool &lt; 8, 2 when pool &lt; 4, 1 when pool == 1).
/// </summary>
public sealed class QuickPkSession
{
    private readonly RandomPickDeckService _deckService;
    private readonly List<WallpaperInfo> _currentRound = [];
    private readonly List<WallpaperInfo> _nextRound = [];
    private readonly HashSet<string> _bracketKeys = new(StringComparer.OrdinalIgnoreCase);

    private int _matchOffset;
    private int _totalMatchesPlayed;
    private WallpaperInfo? _winner;
    private WallpaperInfo? _runnerUp;

    public QuickPkSession(RandomPickDeckService? deckService = null)
    {
        _deckService = deckService ?? new RandomPickDeckService();
    }

    public int BracketSize { get; private set; }
    public bool IsEmpty => BracketSize == 0;
    public bool IsComplete => _winner is not null;
    public WallpaperInfo? Winner => _winner;
    public WallpaperInfo? RunnerUp => _runnerUp;
    public int TotalMatchesPlayed => _totalMatchesPlayed;
    public int TotalMatchesInBracket => BracketSize > 1 ? BracketSize - 1 : 0;

    public int RoundContenderCount => IsComplete ? 1 : _currentRound.Count;
    public int RoundMatchCount => IsComplete ? 0 : _currentRound.Count / 2;
    public int RoundMatchIndex => IsComplete || RoundMatchCount == 0 ? 0 : (_matchOffset / 2) + 1;

    public WallpaperInfo? CurrentLeft =>
        !IsComplete && _matchOffset + 1 < _currentRound.Count ? _currentRound[_matchOffset] : null;

    public WallpaperInfo? CurrentRight =>
        !IsComplete && _matchOffset + 1 < _currentRound.Count ? _currentRound[_matchOffset + 1] : null;

    public string RoundName => IsComplete
        ? UiText.Get("冠军")
        : RoundContenderCount switch
        {
            >= 8 => UiText.Get("8强"),
            4 => UiText.Get("半决赛"),
            2 => UiText.Get("决赛"),
            _ => UiText.Format($"{RoundContenderCount}强")
        };

    public string ProgressLabel => IsComplete
        ? UiText.Get("决胜完成")
        : UiText.Format($"{RoundName} · 第 {RoundMatchIndex}/{RoundMatchCount} 场");

    public static int ResolveBracketSize(int uniquePoolCount) => uniquePoolCount switch
    {
        >= 8 => 8,
        >= 4 => 4,
        >= 2 => 2,
        1 => 1,
        _ => 0
    };

    public void Start(
        IReadOnlyList<WallpaperInfo> pool,
        bool unplayedFirst = false,
        Func<double>? nextDouble = null,
        DateTimeOffset? now = null)
    {
        _currentRound.Clear();
        _nextRound.Clear();
        _bracketKeys.Clear();
        _matchOffset = 0;
        _totalMatchesPlayed = 0;
        _winner = null;
        _runnerUp = null;

        var uniquePool = RandomPickDeckService.DeduplicatePool(pool);
        BracketSize = ResolveBracketSize(uniquePool.Count);
        if (BracketSize == 0) return;

        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var drawn = _deckService.DrawWithoutDuplicates(
            uniquePool,
            BracketSize,
            excluded,
            softAvoidKeys: null,
            unplayedFirst,
            nextDouble,
            now ?? DateTimeOffset.UtcNow);

        foreach (var item in drawn)
        {
            _currentRound.Add(item);
            _bracketKeys.Add(WallpaperUsageHistoryStore.NormalizeKey(item.ProjectJsonPath));
        }

        if (_currentRound.Count == 1)
        {
            _winner = _currentRound[0];
        }
    }

    public bool ChooseLeft() => Advance(pickLeft: true);
    public bool ChooseRight() => Advance(pickLeft: false);

    private bool Advance(bool pickLeft)
    {
        if (IsComplete || _matchOffset + 1 >= _currentRound.Count) return false;

        var chosen = pickLeft ? _currentRound[_matchOffset] : _currentRound[_matchOffset + 1];
        var defeated = pickLeft ? _currentRound[_matchOffset + 1] : _currentRound[_matchOffset];

        _totalMatchesPlayed++;
        _nextRound.Add(chosen);
        _matchOffset += 2;

        if (_matchOffset >= _currentRound.Count)
        {
            if (_nextRound.Count == 1)
            {
                _winner = _nextRound[0];
                _runnerUp = defeated;
                _currentRound.Clear();
                _nextRound.Clear();
            }
            else
            {
                _currentRound.Clear();
                _currentRound.AddRange(_nextRound);
                _nextRound.Clear();
                _matchOffset = 0;
            }
        }

        return true;
    }

    /// <summary>
    /// Replaces the current pair with fresh contenders not already active in this bracket.
    /// Returns true if at least one contender was swapped.
    /// </summary>
    public bool SkipMatch(
        IReadOnlyList<WallpaperInfo> pool,
        bool unplayedFirst = false,
        Func<double>? nextDouble = null,
        DateTimeOffset? now = null)
    {
        if (IsComplete || _matchOffset + 1 >= _currentRound.Count) return false;

        var uniquePool = RandomPickDeckService.DeduplicatePool(pool);
        var currentLeft = _currentRound[_matchOffset];
        var currentRight = _currentRound[_matchOffset + 1];
        string leftKey = WallpaperUsageHistoryStore.NormalizeKey(currentLeft.ProjectJsonPath);
        string rightKey = WallpaperUsageHistoryStore.NormalizeKey(currentRight.ProjectJsonPath);

        // Exclude everything currently in the bracket so the replacement pair introduces fresh options.
        var excluded = new HashSet<string>(_bracketKeys, StringComparer.OrdinalIgnoreCase);
        var replacements = _deckService.DrawWithoutDuplicates(
            uniquePool,
            2,
            excluded,
            softAvoidKeys: null,
            unplayedFirst,
            nextDouble,
            now ?? DateTimeOffset.UtcNow);

        if (replacements.Count == 2)
        {
            _bracketKeys.Remove(leftKey);
            _bracketKeys.Remove(rightKey);
            _currentRound[_matchOffset] = replacements[0];
            _currentRound[_matchOffset + 1] = replacements[1];
            _bracketKeys.Add(WallpaperUsageHistoryStore.NormalizeKey(replacements[0].ProjectJsonPath));
            _bracketKeys.Add(WallpaperUsageHistoryStore.NormalizeKey(replacements[1].ProjectJsonPath));
            return true;
        }

        if (replacements.Count == 1)
        {
            _bracketKeys.Remove(rightKey);
            _currentRound[_matchOffset + 1] = replacements[0];
            _bracketKeys.Add(WallpaperUsageHistoryStore.NormalizeKey(replacements[0].ProjectJsonPath));
            return true;
        }

        // Pool is completely exhausted; swap left/right positions only? Better return false to signal no fresh pair exists.
        return false;
    }

    public void Clear()
    {
        _currentRound.Clear();
        _nextRound.Clear();
        _bracketKeys.Clear();
        BracketSize = 0;
        _matchOffset = 0;
        _totalMatchesPlayed = 0;
        _winner = null;
        _runnerUp = null;
    }

    public bool IsConsistentWithPool(IReadOnlyList<WallpaperInfo> pool)
    {
        if (IsEmpty) return false;
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (pool is not null)
        {
            foreach (var wp in pool)
            {
                string key = WallpaperUsageHistoryStore.NormalizeKey(wp?.ProjectJsonPath);
                if (key.Length > 0) allowed.Add(key);
            }
        }
        if (allowed.Count == 0) return false;

        if (_winner is not null)
        {
            string winKey = WallpaperUsageHistoryStore.NormalizeKey(_winner.ProjectJsonPath);
            if (winKey.Length == 0 || !allowed.Contains(winKey)) return false;
        }
        foreach (string key in _bracketKeys)
        {
            if (!allowed.Contains(key)) return false;
        }
        return _bracketKeys.Count > 0;
    }

    public void Reset(
        IReadOnlyList<WallpaperInfo> pool,
        bool unplayedFirst = false,
        Func<double>? nextDouble = null,
        DateTimeOffset? now = null) =>
        Start(pool, unplayedFirst, nextDouble, now);
}

/// <summary>
/// Base scope mode for the Random Pick Deck pool builder.
/// </summary>
public enum DeckPoolBaseMode
{
    CurrentMainFilter = 0,
    EntireLibrary = 1,
    CustomPool = 2
}

/// <summary>
/// Selectable facet chip descriptor inside the custom pool builder catalog.
/// </summary>
public sealed record DeckPoolFacetItem(string Id, string Label, int Count);

/// <summary>
/// Precomputed catalog of multi-select pool options and counts across all supported dimensions.
/// </summary>
public sealed record DeckPoolCatalog(
    IReadOnlyList<DeckPoolFacetItem> Works,
    IReadOnlyList<DeckPoolFacetItem> Characters,
    IReadOnlyList<DeckPoolFacetItem> Sets,
    IReadOnlyList<DeckPoolFacetItem> Groups,
    IReadOnlyList<DeckPoolFacetItem> Tones,
    IReadOnlyList<DeckPoolFacetItem> Brightness,
    IReadOnlyList<DeckPoolFacetItem> Complexity,
    IReadOnlyList<DeckPoolFacetItem> Styles,
    bool HasVisualStyleData,
    int VisualStyleIndexedCount);

/// <summary>
/// Multi-scope custom pool filter for the Random Pick Deck &amp; Quick PK selector.
/// Default semantics: OR within each dimension, AND across non-empty dimensions.
/// When <see cref="UnionAllDimensions"/> is true: OR across all selected dimensions.
/// </summary>
internal sealed class RandomPickDeckPoolFilter
{
    public DeckPoolBaseMode BaseMode { get; set; } = DeckPoolBaseMode.CurrentMainFilter;
    public bool UnionAllDimensions { get; set; }

    public HashSet<string> SelectedWorks { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> SelectedCharacters { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> SelectedSets { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> SelectedGroups { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> SelectedTones { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> SelectedBrightness { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> SelectedComplexity { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> SelectedStyles { get; } = new(StringComparer.OrdinalIgnoreCase);

    public int TotalSelectedCount =>
        SelectedWorks.Count + SelectedCharacters.Count + SelectedSets.Count + SelectedGroups.Count
        + SelectedTones.Count + SelectedBrightness.Count + SelectedComplexity.Count
        + SelectedStyles.Count;

    public bool HasAnyCustomSelection => TotalSelectedCount > 0;

    public int VisualSelectedCount =>
        SelectedTones.Count + SelectedBrightness.Count + SelectedComplexity.Count
        + SelectedStyles.Count;

    public int SetsAndGroupsSelectedCount => SelectedSets.Count + SelectedGroups.Count;

    public void ClearSelections()
    {
        SelectedWorks.Clear();
        SelectedCharacters.Clear();
        SelectedSets.Clear();
        SelectedGroups.Clear();
        SelectedTones.Clear();
        SelectedBrightness.Clear();
        SelectedComplexity.Clear();
        SelectedStyles.Clear();
    }

    public static bool ToggleSetValue(HashSet<string> set, string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        if (set.Remove(id)) return false;
        set.Add(id);
        return true;
    }

    /// <summary>
    /// Resolves the active candidate pool given the main filter snapshot, entire library snapshot,
    /// and optional classification/visual-style/wallpaper-set indices.
    /// </summary>
    public List<WallpaperInfo> Evaluate(
        IReadOnlyList<WallpaperInfo> mainFilterPool,
        IReadOnlyList<WallpaperInfo> entireLibrary,
        ClassificationIndex? classificationIndex,
        IReadOnlyDictionary<string, VisualStyleEntry>? visualStyles,
        IReadOnlyDictionary<string, HashSet<string>>? setMembersById)
    {
        if (BaseMode == DeckPoolBaseMode.CurrentMainFilter)
            return RandomPickDeckService.DeduplicatePool(mainFilterPool);

        var library = RandomPickDeckService.DeduplicatePool(entireLibrary);
        if (BaseMode == DeckPoolBaseMode.EntireLibrary || !HasAnyCustomSelection)
            return library;

        // Precompute union of selected wallpaper sets once for O(1) membership checks.
        HashSet<string>? allowedSetMembers = null;
        if (SelectedSets.Count > 0)
        {
            allowedSetMembers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (setMembersById is not null)
            {
                foreach (string setId in SelectedSets)
                {
                    if (setMembersById.TryGetValue(setId, out var members))
                        allowedSetMembers.UnionWith(members);
                }
            }
        }

        bool useWorks = SelectedWorks.Count > 0;
        bool useChars = SelectedCharacters.Count > 0;
        bool useSets = SelectedSets.Count > 0;
        bool useGroups = SelectedGroups.Count > 0;
        bool useTones = SelectedTones.Count > 0;
        bool useBright = SelectedBrightness.Count > 0;
        bool useComplex = SelectedComplexity.Count > 0;
        bool useStyles = SelectedStyles.Count > 0;
        bool unionAll = UnionAllDimensions;

        var result = new List<WallpaperInfo>();
        for (int i = 0; i < library.Count; i++)
        {
            var wp = library[i];
            string? path = wp.ProjectJsonPath;
            string? identity = (useSets || useTones || useBright || useComplex || useStyles)
                ? ClassificationFolderCover.IdentityOf(wp)
                : null;

            VisualStyleEntry? styleEntry = null;
            if ((useTones || useBright || useComplex || useStyles)
                && visualStyles is not null && identity is not null)
            {
                visualStyles.TryGetValue(identity, out styleEntry);
            }

            bool matched = EvaluateSingle(
                wp, path, identity, styleEntry,
                classificationIndex, allowedSetMembers,
                useWorks, useChars, useSets, useGroups,
                useTones, useBright, useComplex, useStyles,
                unionAll);

            if (matched) result.Add(wp);
        }

        return result;
    }

    private bool EvaluateSingle(
        WallpaperInfo wp,
        string? path,
        string? identity,
        VisualStyleEntry? styleEntry,
        ClassificationIndex? classificationIndex,
        HashSet<string>? allowedSetMembers,
        bool useWorks, bool useChars, bool useSets, bool useGroups,
        bool useTones, bool useBright, bool useComplex, bool useStyles,
        bool unionAll)
    {
        bool anyHit = false;

        if (useWorks || useChars)
        {
            bool workHit = false;
            bool charHit = false;
            if (classificationIndex is not null && !string.IsNullOrEmpty(path))
            {
                foreach (var tag in classificationIndex.GetTags(path))
                {
                    if (useWorks && !workHit && tag.Key.Kind == FacetKind.Work && tag.Key.Id.Length > 0
                        && SelectedWorks.Contains(tag.Key.Id))
                    {
                        workHit = true;
                    }
                    else if (useChars && !charHit && tag.Key.Kind == FacetKind.Character && tag.Key.Id.Length > 0
                        && SelectedCharacters.Contains(tag.Key.Id))
                    {
                        charHit = true;
                    }
                    if ((!useWorks || workHit) && (!useChars || charHit)) break;
                }
            }
            if (useWorks)
            {
                if (!unionAll && !workHit) return false;
                if (workHit) anyHit = true;
            }
            if (useChars)
            {
                if (!unionAll && !charHit) return false;
                if (charHit) anyHit = true;
            }
        }

        if (useSets)
        {
            bool hit = allowedSetMembers is not null && identity is not null && allowedSetMembers.Contains(identity);
            if (!unionAll && !hit) return false;
            if (hit) anyHit = true;
        }

        if (useGroups)
        {
            bool hit = false;
            if (wp.Groups is { Count: > 0 } groups)
            {
                for (int g = 0; g < groups.Count; g++)
                {
                    string name = groups[g]?.Trim() ?? "";
                    if (name.Length > 0 && SelectedGroups.Contains(name))
                    {
                        hit = true;
                        break;
                    }
                }
            }
            if (!unionAll && !hit) return false;
            if (hit) anyHit = true;
        }

        if (useTones)
        {
            bool hit = styleEntry is not null && ContainsOrFallback(styleEntry.ColorTones, SelectedTones, VisualStyleTaxonomy.UnclassifiedId);
            if (!unionAll && !hit) return false;
            if (hit) anyHit = true;
        }

        if (useBright)
        {
            bool hit = styleEntry is not null && SelectedBrightness.Contains(styleEntry.Brightness);
            if (!unionAll && !hit) return false;
            if (hit) anyHit = true;
        }

        if (useComplex)
        {
            bool hit = styleEntry is not null && SelectedComplexity.Contains(styleEntry.Complexity);
            if (!unionAll && !hit) return false;
            if (hit) anyHit = true;
        }

        if (useStyles)
        {
            bool hit = styleEntry is not null && ContainsOrFallback(styleEntry.StyleScales, SelectedStyles, VisualStyleTaxonomy.UnclassifiedId);
            if (!unionAll && !hit) return false;
            if (hit) anyHit = true;
        }

        return unionAll ? anyHit : true;
    }

    private static bool ContainsOrFallback(string[]? values, HashSet<string> selected, string fallbackId)
    {
        if (values is null || values.Length == 0)
            return selected.Contains(fallbackId);
        for (int i = 0; i < values.Length; i++)
        {
            if (selected.Contains(values[i])) return true;
        }
        return false;
    }

    /// <summary>
    /// Builds a fast, sorted facet catalog with exact match counts from the current library snapshot.
    /// </summary>
    public static DeckPoolCatalog BuildCatalog(
        IReadOnlyList<WallpaperInfo> entireLibrary,
        ClassificationIndex? classificationIndex,
        IReadOnlyDictionary<string, VisualStyleEntry>? visualStyles,
        IReadOnlyList<(string Id, string Name, HashSet<string> MemberKeys)>? wallpaperSets)
    {
        var library = RandomPickDeckService.DeduplicatePool(entireLibrary);
        var workCounts = new Dictionary<string, (string Name, int Count)>(StringComparer.OrdinalIgnoreCase);
        var charCounts = new Dictionary<string, (string Name, int Count)>(StringComparer.OrdinalIgnoreCase);
        var groupCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var toneCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var brightCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var complexCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var styleCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        int visualMatched = 0;
        var libraryIdentities = wallpaperSets is { Count: > 0 }
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : null;
        var seenWork = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenChar = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool needIdentity = libraryIdentities is not null || visualStyles is { Count: > 0 };

        for (int i = 0; i < library.Count; i++)
        {
            var wp = library[i];
            string? identity = needIdentity ? ClassificationFolderCover.IdentityOf(wp) : null;
            if (libraryIdentities is not null && identity is { Length: > 0 })
                libraryIdentities.Add(identity);

            if (classificationIndex is not null && wp.ProjectJsonPath is { Length: > 0 } path)
            {
                seenWork.Clear();
                seenChar.Clear();
                foreach (var tag in classificationIndex.GetTags(path))
                {
                    if (tag.Key.Kind == FacetKind.Work && tag.Key.Id.Length > 0 && seenWork.Add(tag.Key.Id))
                    {
                        workCounts[tag.Key.Id] = workCounts.TryGetValue(tag.Key.Id, out var prev)
                            ? (prev.Name, prev.Count + 1)
                            : (tag.Name, 1);
                    }
                    else if (tag.Key.Kind == FacetKind.Character && tag.Key.Id.Length > 0 && seenChar.Add(tag.Key.Id))
                    {
                        charCounts[tag.Key.Id] = charCounts.TryGetValue(tag.Key.Id, out var prev)
                            ? (prev.Name, prev.Count + 1)
                            : (tag.Name, 1);
                    }
                }
            }

            if (wp.Groups is { Count: > 0 } groups)
            {
                seenGroups.Clear();
                for (int g = 0; g < groups.Count; g++)
                {
                    string name = groups[g]?.Trim() ?? "";
                    if (name.Length > 0 && seenGroups.Add(name))
                        groupCounts[name] = groupCounts.TryGetValue(name, out int prev) ? prev + 1 : 1;
                }
            }

            if (visualStyles is { Count: > 0 }
                && identity is { Length: > 0 }
                && visualStyles.TryGetValue(identity, out var entry))
            {
                visualMatched++;
                if (entry.ColorTones.Length == 0)
                    IncrementSingle(toneCounts, VisualStyleTaxonomy.UnclassifiedId);
                else
                    IncrementAll(toneCounts, entry.ColorTones);
                IncrementSingle(brightCounts, entry.Brightness);
                IncrementSingle(complexCounts, entry.Complexity);
                if (entry.StyleScales.Length == 0)
                    IncrementSingle(styleCounts, VisualStyleTaxonomy.UnclassifiedId);
                else
                    IncrementAll(styleCounts, entry.StyleScales);
            }
        }

        var works = workCounts
            .Select(p => new DeckPoolFacetItem(p.Key, p.Value.Name, p.Value.Count))
            .OrderByDescending(x => x.Count).ThenBy(x => x.Label, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

        var chars = charCounts
            .Select(p => new DeckPoolFacetItem(p.Key, p.Value.Name, p.Value.Count))
            .OrderByDescending(x => x.Count).ThenBy(x => x.Label, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

        var sets = new List<DeckPoolFacetItem>();
        if (wallpaperSets is { Count: > 0 } && libraryIdentities is not null)
        {
            foreach (var (id, name, members) in wallpaperSets)
            {
                int count = 0;
                foreach (string m in members)
                    if (libraryIdentities.Contains(m)) count++;
                if (count > 0) sets.Add(new DeckPoolFacetItem(id, name, count));
            }
            sets.Sort((a, b) =>
            {
                int cmp = b.Count.CompareTo(a.Count);
                return cmp != 0 ? cmp : StringComparer.CurrentCultureIgnoreCase.Compare(a.Label, b.Label);
            });
        }

        var groupsList = groupCounts
            .Select(p => new DeckPoolFacetItem(p.Key, p.Key, p.Value))
            .OrderByDescending(x => x.Count).ThenBy(x => x.Label, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

        return new DeckPoolCatalog(
            Works: works,
            Characters: chars,
            Sets: sets,
            Groups: groupsList,
            Tones: BuildVisualItems(VisualStyleTaxonomy.ColorTones, toneCounts),
            Brightness: BuildVisualItems(VisualStyleTaxonomy.BrightnessLevels, brightCounts),
            Complexity: BuildVisualItems(VisualStyleTaxonomy.ComplexityLevels, complexCounts),
            Styles: BuildVisualItems(VisualStyleTaxonomy.StyleScales, styleCounts),
            HasVisualStyleData: visualMatched > 0,
            VisualStyleIndexedCount: visualMatched);
    }

    private static DeckPoolFacetItem[] BuildVisualItems(VisualCategoryDef[] defs, Dictionary<string, int> counts)
    {
        var items = new DeckPoolFacetItem[defs.Length];
        for (int i = 0; i < defs.Length; i++)
        {
            var def = defs[i];
            int count = counts.TryGetValue(def.Id, out int c) ? c : 0;
            items[i] = new DeckPoolFacetItem(def.Id, UiText.Get(def.Name), count);
        }
        return items;
    }

    private static void IncrementSingle(Dictionary<string, int> counts, string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        counts[id] = counts.TryGetValue(id, out int prev) ? prev + 1 : 1;
    }

    private static void IncrementAll(Dictionary<string, int> counts, string[]? ids)
    {
        if (ids is null || ids.Length == 0) return;
        for (int i = 0; i < ids.Length; i++)
        {
            string id = ids[i];
            if (string.IsNullOrWhiteSpace(id)) continue;
            counts[id] = counts.TryGetValue(id, out int prev) ? prev + 1 : 1;
        }
    }
}
