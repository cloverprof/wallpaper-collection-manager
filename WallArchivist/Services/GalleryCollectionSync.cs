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
        var nextKeyToIndex = new Dictionary<string, int>(nextCount, keyComparer);
        for (int i = 0; i < nextCount; i++)
        {
            string key = getKey(next[i]);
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
        var (lisLength, inLis) = ComputeLisMembership(keptNextPositions);
        int estimatedMoves = keptCount - lisLength;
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

        // Execute bounded LIS-guided incremental mutation on target + targetStamps:
        // Phase 1: Remove deleted items (reverse order to keep indices stable).
        // Phase 2: Move ONLY non-LIS surviving items into their sorted position relative to anchored
        //          (LIS + already-placed) items, guaranteeing at most (keptCount - lisLength) Move ops.
        // Phase 3: Insert new items and replace items whose visual stamp changed.
        int removed = 0;
        int inserted = 0;
        int moved = 0;
        int replaced = 0;

        for (int i = curCount - 1; i >= 0; i--)
        {
            if (!nextKeyToIndex.ContainsKey(currentKeys[i]))
            {
                target.RemoveAt(i);
                targetStamps.RemoveAt(i);
                removed++;
            }
        }

        var activeNextIdx = new List<int>(nextCount);
        activeNextIdx.AddRange(keptNextPositions);

        if (estimatedMoves > 0)
        {
            var isPlaced = new List<bool>(keptCount);
            var unplacedTargets = new List<int>(estimatedMoves);
            for (int k = 0; k < keptCount; k++)
            {
                bool anchored = inLis[k];
                isPlaced.Add(anchored);
                if (!anchored)
                    unplacedTargets.Add(keptNextPositions[k]);
            }

            for (int u = 0; u < unplacedTargets.Count; u++)
            {
                int targetNextIdx = unplacedTargets[u];
                int curIdx = activeNextIdx.IndexOf(targetNextIdx);
                if (curIdx < 0) continue;

                // All anchored items are in strictly increasing targetNextIdx order; find the first
                // anchored item whose target index is greater than targetNextIdx.
                int destAnchorIdx = activeNextIdx.Count;
                for (int j = 0; j < activeNextIdx.Count; j++)
                {
                    if (isPlaced[j] && activeNextIdx[j] > targetNextIdx)
                    {
                        destAnchorIdx = j;
                        break;
                    }
                }

                int newIndex = curIdx < destAnchorIdx ? destAnchorIdx - 1 : destAnchorIdx;
                if (newIndex != curIdx)
                {
                    target.Move(curIdx, newIndex);

                    TStamp movedStamp = targetStamps[curIdx];
                    targetStamps.RemoveAt(curIdx);
                    targetStamps.Insert(newIndex, movedStamp);

                    activeNextIdx.RemoveAt(curIdx);
                    activeNextIdx.Insert(newIndex, targetNextIdx);

                    isPlaced.RemoveAt(curIdx);
                    isPlaced.Insert(newIndex, true);
                    moved++;
                }
                else
                {
                    isPlaced[curIdx] = true;
                }
            }
        }

        for (int i = 0; i < nextCount; i++)
        {
            if (i < activeNextIdx.Count && activeNextIdx[i] == i)
            {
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
                activeNextIdx.Insert(i, i);
                inserted++;
            }
        }

        return new GalleryCollectionSyncResult(RequiresReset: false, removed, inserted, moved, replaced);
    }

    private static (int Length, bool[] InLis) ComputeLisMembership(List<int> values)
    {
        int n = values.Count;
        var inLis = new bool[n];
        if (n == 0) return (0, inLis);
        if (n == 1)
        {
            inLis[0] = true;
            return (1, inLis);
        }

        var tailValues = new List<int>(Math.Min(n, 32));
        var tailIndices = new List<int>(Math.Min(n, 32));
        var prev = new int[n];

        for (int i = 0; i < n; i++)
        {
            int v = values[i];
            int pos = tailValues.BinarySearch(v);
            if (pos < 0) pos = ~pos;
            prev[i] = pos > 0 ? tailIndices[pos - 1] : -1;
            if (pos == tailValues.Count)
            {
                tailValues.Add(v);
                tailIndices.Add(i);
            }
            else
            {
                tailValues[pos] = v;
                tailIndices[pos] = i;
            }
        }

        for (int cur = tailIndices[^1]; cur >= 0; cur = prev[cur])
            inLis[cur] = true;

        return (tailValues.Count, inLis);
    }
}
