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

    private sealed class PersistedPayload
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
            var payload = JsonSerializer.Deserialize<PersistedPayload>(stream);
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
            string json = JsonSerializer.Serialize(payload);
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
        foreach (int supported in SupportedBatchSizes)
        {
            if (supported == batchSize) return supported;
        }
        return DefaultBatchSize;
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
        for (int pick = 0; pick < remainingToTake; pick++)
        {
            double totalWeight = 0;
            for (int i = 0; i < bucket.Count; i++)
                totalWeight += ComputeWeight(bucket[i], unplayedFirst, now);

            double roll = Math.Clamp(nextDouble(), 0.0, 0.999999999) * totalWeight;
            double acc = 0;
            int selectedIndex = bucket.Count - 1;
            for (int i = 0; i < bucket.Count; i++)
            {
                acc += ComputeWeight(bucket[i], unplayedFirst, now);
                if (roll < acc)
                {
                    selectedIndex = i;
                    break;
                }
            }

            var chosen = bucket[selectedIndex];
            bucket.RemoveAt(selectedIndex);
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

    public void Reset(
        IReadOnlyList<WallpaperInfo> pool,
        bool unplayedFirst = false,
        Func<double>? nextDouble = null,
        DateTimeOffset? now = null) =>
        Start(pool, unplayedFirst, nextDouble, now);
}
