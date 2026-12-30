using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace WallArchivist.Services;

internal readonly record struct VisualObjectScanProgress(
    int Completed,
    int Total,
    int Scanned,
    int SkippedUpToDate,
    int MatchedItems);

internal sealed record VisualObjectScanReport(
    int TotalWallpapers,
    int ScannedCount,
    int SkippedUpToDateCount,
    int SkippedUnreadableCount,
    int MatchedItemsCount,
    int IndexedTotalCount,
    long ElapsedMilliseconds,
    bool Canceled);

/// <summary>
/// Incremental zero-LOH batch scanner for offline <see cref="Classification.FacetKind.ObjectElement"/> detection
/// backed by TinyCLIP-ViT-8M 5-crop embeddings and <see cref="VisualObjectIndex"/>.
/// Never modifies <c>classification.rules.json</c> or manual overrides.
/// </summary>
internal static class VisualObjectScanner
{
    private const int FlushInterval = 50;
    internal const int FiveCropDecodeMaxSide = 384;

    internal static (int TotalWithPreview, int AlreadyIndexed, int PendingCount) CountScanStatus(
        IReadOnlyList<VisualVibeCandidate> candidates,
        VisualObjectIndex index,
        CommunityObjectPack? communityObjects = null)
    {
        int totalWithPreview = candidates.Count;
        int alreadyIndexed = 0;

        for (int i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            if (communityObjects is { Count: > 0 } && communityObjects.Contains(c.IdentityKey))
            {
                alreadyIndexed++;
                continue;
            }
            var stamp = DesktopWallpaperResolver.ReadFileStamp(c.PreviewPath);
            if (stamp.Exists && index.IsUpToDate(c.IdentityKey, stamp.WriteTicks, stamp.Length))
                alreadyIndexed++;
        }

        return (totalWithPreview, alreadyIndexed, Math.Max(0, totalWithPreview - alreadyIndexed));
    }

    internal static async Task<VisualObjectScanReport> ScanWithWicAsync(
        IReadOnlyList<VisualVibeCandidate> candidates,
        VisualObjectIndex index,
        LocalObjectClassifier classifier,
        bool forceRescan = false,
        IProgress<VisualObjectScanProgress>? progress = null,
        CancellationToken cancellationToken = default,
        CommunityObjectPack? communityObjects = null)
    {
        var sw = Stopwatch.StartNew();

        int completed = 0;
        int scanned = 0;
        int skippedUpToDate = 0;
        int skippedUnreadable = 0;
        int matchedItems = 0;
        bool canceled = false;

        var workItems = new List<(VisualVibeCandidate Candidate, long WriteTicks, long Length)>(candidates.Count);

        for (int i = 0; i < candidates.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                canceled = true;
                break;
            }

            var candidate = candidates[i];
            if (string.IsNullOrWhiteSpace(candidate.IdentityKey)
                || string.IsNullOrWhiteSpace(candidate.PreviewPath))
            {
                completed++;
                skippedUnreadable++;
                continue;
            }

            var stamp = DesktopWallpaperResolver.ReadFileStamp(candidate.PreviewPath);
            if (!stamp.Exists)
            {
                completed++;
                skippedUnreadable++;
                continue;
            }

            if (!forceRescan
                && ((communityObjects is { Count: > 0 } && communityObjects.Contains(candidate.IdentityKey))
                    || index.IsUpToDate(candidate.IdentityKey, stamp.WriteTicks, stamp.Length)))
            {
                completed++;
                skippedUpToDate++;
            }
            else
            {
                workItems.Add((candidate, stamp.WriteTicks, stamp.Length));
            }
        }

        if (completed > 0)
            progress?.Report(new VisualObjectScanProgress(completed, candidates.Count, scanned, skippedUpToDate, matchedItems));

        var pendingBatch = new List<KeyValuePair<string, VisualObjectEntry>>(FlushInterval);
        object batchLock = new();

        try
        {
            if (!canceled && workItems.Count > 0 && classifier.IsAvailable)
            {
                await WicVisualFrameDecoder.RunBoundedFullFramePipelineAsync(
                    workItems,
                    static item => item.Candidate.PreviewPath,
                    maxSide: FiveCropDecodeMaxSide,
                    onDecoded: (item, bgra, w, h) =>
                    {
                        var result = classifier.ClassifyBgraFiveCrop(bgra, w, h);
                        string[] ids = result.Accepted.Length == 0
                            ? []
                            : Array.ConvertAll(result.Accepted, static m => m.ObjectId);
                        var entry = new VisualObjectEntry
                        {
                            ObjectIds = ids,
                            PreviewWriteTicks = item.WriteTicks,
                            PreviewLength = item.Length,
                            AnalyzerVersion = VisualObjectIndex.CurrentAnalyzerVersion,
                            Source = "tinyclip-5crop"
                        };

                        int curCompleted, curScanned, curMatched;
                        lock (batchLock)
                        {
                            pendingBatch.Add(new(item.Candidate.IdentityKey, entry));
                            scanned++;
                            completed++;
                            if (ids.Length > 0) matchedItems++;
                            curCompleted = completed;
                            curScanned = scanned;
                            curMatched = matchedItems;
                            if (pendingBatch.Count >= FlushInterval)
                            {
                                index.UpsertBatch(pendingBatch, save: true);
                                pendingBatch.Clear();
                            }
                        }

                        if (curCompleted == candidates.Count || (curCompleted & 3) == 0)
                            progress?.Report(new VisualObjectScanProgress(curCompleted, candidates.Count, curScanned, skippedUpToDate, curMatched));
                    },
                    onSkipped: _ =>
                    {
                        int curCompleted, curScanned, curMatched;
                        lock (batchLock)
                        {
                            skippedUnreadable++;
                            completed++;
                            curCompleted = completed;
                            curScanned = scanned;
                            curMatched = matchedItems;
                        }
                        if (curCompleted == candidates.Count || (curCompleted & 3) == 0)
                            progress?.Report(new VisualObjectScanProgress(curCompleted, candidates.Count, curScanned, skippedUpToDate, curMatched));
                    },
                    cancellationToken: cancellationToken,
                    maxBuffered: 4).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or InvalidDataException)
        {
            Debug.WriteLine($"VisualObjectScanner aborted cleanly: {ex.Message}");
        }
        finally
        {
            lock (batchLock)
            {
                if (pendingBatch.Count > 0)
                {
                    try { index.UpsertBatch(pendingBatch, save: true); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Debug.WriteLine($"VisualObjectScanner final flush failed: {ex.Message}");
                    }
                    pendingBatch.Clear();
                }
            }
        }

        sw.Stop();
        // Count unique covered items (local VisualObjectIndex union candidate gold-pack entries)
        // without adding read-only CommunityObjectPack entries into VisualObjectIndex.
        var localSnapshot = index.Snapshot();
        int indexedTotal = localSnapshot.Count;
        if (communityObjects is { Count: > 0 })
        {
            HashSet<string>? seenCommunity = null;
            for (int i = 0; i < candidates.Count; i++)
            {
                string key = candidates[i].IdentityKey;
                if (string.IsNullOrWhiteSpace(key)
                    || localSnapshot.ContainsKey(key)
                    || !communityObjects.Contains(key))
                    continue;
                seenCommunity ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (seenCommunity.Add(key))
                    indexedTotal++;
            }
        }
        progress?.Report(new VisualObjectScanProgress(completed, candidates.Count, scanned, skippedUpToDate, matchedItems));
        return new VisualObjectScanReport(
            candidates.Count,
            scanned,
            skippedUpToDate,
            skippedUnreadable,
            matchedItems,
            indexedTotal,
            sw.ElapsedMilliseconds,
            canceled);
    }
}
