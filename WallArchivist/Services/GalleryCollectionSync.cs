using System.Collections.ObjectModel;

namespace WallArchivist.Services;

internal readonly record struct GalleryCollectionSyncResult(
    bool RequiresReset,
    int Removed,
    int Inserted,
    int Moved,
    int Replaced)
{
    public bool HasAnyChange => RequiresReset || Removed > 0 || Inserted > 0 || Moved > 0 || Replaced > 0;
}

/// <summary>
/// Incremental diff-sync helper for <see cref="ObservableCollection{T}"/> gallery views.
/// Preserves realized WinUI containers, cover textures, and scroll position across metadata refreshes,
/// pinning, small filter edits, and single-item changes, while cleanly falling back to a single
/// bulk reset when the delta is disjoint or exceeds <paramref name="maxIncrementalOps"/>.
/// </summary>
internal static class GalleryCollectionSync
{
    public const int DefaultMaxIncrementalOps = 96;

    public static GalleryCollectionSyncResult Sync<T, TStamp>(
        ObservableCollection<T> target,
        List<TStamp> targetStamps,
        IReadOnlyList<T> next,
        Func<T, string> getKey,
        Func<T, TStamp> captureStamp,
        int maxIncrementalOps = DefaultMaxIncrementalOps)
    {
        if (target.Count != targetStamps.Count)
            return new GalleryCollectionSyncResult(RequiresReset: true, 0, 0, 0, 0);

        int curCount = target.Count;
        int nextCount = next.Count;

        if (nextCount == 0)
        {
            if (curCount == 0)
                return new GalleryCollectionSyncResult(RequiresReset: false, 0, 0, 0, 0);
            target.Clear();
            targetStamps.Clear();
            return new GalleryCollectionSyncResult(RequiresReset: false, curCount, 0, 0, 0);
        }

        if (curCount == 0)
        {
            if (nextCount > maxIncrementalOps)
                return new GalleryCollectionSyncResult(RequiresReset: true, 0, nextCount, 0, 0);
            for (int i = 0; i < nextCount; i++)
            {
                T item = next[i];
                target.Add(item);
                targetStamps.Add(captureStamp(item));
            }
            return new GalleryCollectionSyncResult(RequiresReset: false, 0, nextCount, 0, 0);
        }

        var keyComparer = StringComparer.OrdinalIgnoreCase;
        var stampComparer = EqualityComparer<TStamp>.Default;

        // Fast path: identical count and identical key sequence (e.g. metadata refresh, disk-size fill,
        // rating edit, no-op UpdateUI). Zero structural WinUI notifications; replace only changed indices.
        if (curCount == nextCount)
        {
            bool sameOrder = true;
            for (int i = 0; i < curCount; i++)
            {
                if (!keyComparer.Equals(getKey(target[i]), getKey(next[i])))
                {
                    sameOrder = false;
                    break;
                }
            }

            if (sameOrder)
            {
                List<(int Index, TStamp Stamp)>? changed = null;
                for (int i = 0; i < curCount; i++)
                {
                    TStamp nextStamp = captureStamp(next[i]);
                    if (!stampComparer.Equals(targetStamps[i], nextStamp))
                    {
                        changed ??= [];
                        changed.Add((i, nextStamp));
                        if (changed.Count > maxIncrementalOps)
                            return new GalleryCollectionSyncResult(RequiresReset: true, 0, 0, 0, changed.Count);
                    }
                }

                if (changed is null)
                    return new GalleryCollectionSyncResult(RequiresReset: false, 0, 0, 0, 0);

                for (int k = 0; k < changed.Count; k++)
                {
                    var (idx, stamp) = changed[k];
                    target[idx] = next[idx];
                    targetStamps[idx] = stamp;
                }
                return new GalleryCollectionSyncResult(RequiresReset: false, 0, 0, 0, changed.Count);
            }
        }

        // Build unique key index for next list; duplicate keys fall back cleanly to bulk reset.
        var nextKeys = new string[nextCount];
        var nextKeyToIndex = new Dictionary<string, int>(nextCount, keyComparer);
        for (int i = 0; i < nextCount; i++)
        {
            string key = getKey(next[i]);
            nextKeys[i] = key;
            if (!nextKeyToIndex.TryAdd(key, i))
                return new GalleryCollectionSyncResult(RequiresReset: true, 0, 0, 0, 0);
        }

        // Build unique key array for current list and compute exact overlap + minimum move count via LIS.
        var currentKeys = new string[curCount];
        var currentKeySet = new HashSet<string>(curCount, keyComparer);
        var keptNextPositions = new List<int>(Math.Min(curCount, nextCount));
        var keptCurrentIndices = new List<int>(Math.Min(curCount, nextCount));
        for (int i = 0; i < curCount; i++)
        {
            string key = getKey(target[i]);
            currentKeys[i] = key;
            if (!currentKeySet.Add(key))
                return new GalleryCollectionSyncResult(RequiresReset: true, 0, 0, 0, 0);

            if (nextKeyToIndex.TryGetValue(key, out int nextIdx))
            {
                keptNextPositions.Add(nextIdx);
                keptCurrentIndices.Add(i);
            }
        }

        int keptCount = keptNextPositions.Count;
        if (keptCount == 0)
            return new GalleryCollectionSyncResult(RequiresReset: true, curCount, nextCount, 0, 0);

        int estimatedRemovals = curCount - keptCount;
        int estimatedInsertions = nextCount - keptCount;
        int estimatedMoves = keptCount - ComputeLisLength(keptNextPositions);
        if (estimatedRemovals + estimatedInsertions + estimatedMoves > maxIncrementalOps)
            return new GalleryCollectionSyncResult(RequiresReset: true, estimatedRemovals, estimatedInsertions, estimatedMoves, 0);

        // Compute stamps for next list and check total op budget including replaces before mutating target.
        var nextStamps = new TStamp[nextCount];
        for (int i = 0; i < nextCount; i++)
            nextStamps[i] = captureStamp(next[i]);

        int estimatedReplaces = 0;
        for (int k = 0; k < keptCount; k++)
        {
            int curIdx = keptCurrentIndices[k];
            int nextIdx = keptNextPositions[k];
            if (!stampComparer.Equals(targetStamps[curIdx], nextStamps[nextIdx]))
                estimatedReplaces++;
        }

        if (estimatedRemovals + estimatedInsertions + estimatedMoves + estimatedReplaces > maxIncrementalOps)
            return new GalleryCollectionSyncResult(RequiresReset: true, estimatedRemovals, estimatedInsertions, estimatedMoves, estimatedReplaces);

        // Execute bounded 2-phase incremental mutation on target + targetStamps.
        int removed = 0;
        int inserted = 0;
        int moved = 0;
        int replaced = 0;

        var activeKeys = new List<string>(currentKeys);
        for (int i = curCount - 1; i >= 0; i--)
        {
            if (!nextKeyToIndex.ContainsKey(activeKeys[i]))
            {
                target.RemoveAt(i);
                targetStamps.RemoveAt(i);
                activeKeys.RemoveAt(i);
                removed++;
            }
        }

        for (int i = 0; i < nextCount; i++)
        {
            string nk = nextKeys[i];
            if (i < target.Count && keyComparer.Equals(activeKeys[i], nk))
            {
                if (!stampComparer.Equals(targetStamps[i], nextStamps[i]))
                {
                    target[i] = next[i];
                    targetStamps[i] = nextStamps[i];
                    replaced++;
                }
                continue;
            }

            int existingIdx = -1;
            for (int j = i + 1; j < activeKeys.Count; j++)
            {
                if (keyComparer.Equals(activeKeys[j], nk))
                {
                    existingIdx = j;
                    break;
                }
            }

            if (existingIdx >= 0)
            {
                target.Move(existingIdx, i);
                TStamp movedStamp = targetStamps[existingIdx];
                targetStamps.RemoveAt(existingIdx);
                targetStamps.Insert(i, movedStamp);
                string movedKey = activeKeys[existingIdx];
                activeKeys.RemoveAt(existingIdx);
                activeKeys.Insert(i, movedKey);
                moved++;

                if (!stampComparer.Equals(targetStamps[i], nextStamps[i]))
                {
                    target[i] = next[i];
                    targetStamps[i] = nextStamps[i];
                    replaced++;
                }
            }
            else
            {
                target.Insert(i, next[i]);
                targetStamps.Insert(i, nextStamps[i]);
                activeKeys.Insert(i, nk);
                inserted++;
            }
        }

        return new GalleryCollectionSyncResult(RequiresReset: false, removed, inserted, moved, replaced);
    }

    private static int ComputeLisLength(List<int> values)
    {
        if (values.Count <= 1) return values.Count;
        var tails = new List<int>(Math.Min(values.Count, 32));
        for (int i = 0; i < values.Count; i++)
        {
            int v = values[i];
            int idx = tails.BinarySearch(v);
            if (idx < 0) idx = ~idx;
            if (idx == tails.Count)
                tails.Add(v);
            else
                tails[idx] = v;
        }
        return tails.Count;
    }
}
