using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace WallArchivist.Services;

internal readonly record struct VisualVibeCandidate(
    string IdentityKey,
    string PreviewPath);

internal readonly record struct VisualVibeScanProgress(
    int Completed,
    int Total,
    int Scanned,
    int SkippedUpToDate);

internal sealed record VisualVibeScanReport(
    int TotalWallpapers,
    int ScannedCount,
    int SkippedUpToDateCount,
    int SkippedUnreadableCount,
    int IndexedTotalCount,
    bool UsedSemanticModel,
    long ElapsedMilliseconds,
    bool Canceled);

internal delegate Task<(int Width, int Height, byte[] Bgra)?> VisualFrameDecoder(
    string previewPath,
    CancellationToken cancellationToken);

/// <summary>
/// Fast incremental batch scanner for visual color tone, brightness, complexity, and style.
/// Decodes each changed/unindexed wallpaper preview ONCE and runs both deterministic pixel statistics
/// and TinyCLIP style classification in a single pass, persisting incrementally to
/// <see cref="VisualStyleIndex"/>.
/// </summary>
internal static class VisualVibeScanner
{
    private const int FlushInterval = 100;

    internal static (int TotalWithPreview, int AlreadyIndexed, int PendingCount) CountScanStatus(
        IReadOnlyList<VisualVibeCandidate> candidates,
        VisualStyleIndex index,
        bool requireSemantic)
    {
        int totalWithPreview = candidates.Count;
        int alreadyIndexed = 0;

        for (int i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            var stamp = DesktopWallpaperResolver.ReadFileStamp(c.PreviewPath);
            if (stamp.Exists && index.IsUpToDate(c.IdentityKey, stamp.WriteTicks, stamp.Length, requireSemantic))
                alreadyIndexed++;
        }

        return (totalWithPreview, alreadyIndexed, Math.Max(0, totalWithPreview - alreadyIndexed));
    }

    internal static async Task<VisualVibeScanReport> ScanAsync(
        IReadOnlyList<VisualVibeCandidate> candidates,
        VisualStyleIndex index,
        VisualVibeClassifier classifier,
        VisualFrameDecoder frameDecoder,
        bool forceRescan = false,
        IProgress<VisualVibeScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        bool requireSemantic = classifier.IsSemanticAvailable;

        int completed = 0;
        int scanned = 0;
        int skippedUpToDate = 0;
        int skippedUnreadable = 0;
        bool usedSemanticAny = false;
        bool canceled = false;

        var pendingBatch = new List<KeyValuePair<string, VisualStyleEntry>>(FlushInterval);

        try
        {
            foreach (var candidate in candidates)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    canceled = true;
                    break;
                }

                completed++;

                try
                {
                    if (string.IsNullOrWhiteSpace(candidate.IdentityKey)
                        || string.IsNullOrWhiteSpace(candidate.PreviewPath))
                    {
                        skippedUnreadable++;
                        continue;
                    }

                    var stamp = DesktopWallpaperResolver.ReadFileStamp(candidate.PreviewPath);
                    if (!stamp.Exists)
                    {
                        skippedUnreadable++;
                        continue;
                    }

                    if (!forceRescan && index.IsUpToDate(candidate.IdentityKey, stamp.WriteTicks, stamp.Length, requireSemantic))
                    {
                        skippedUpToDate++;
                    }
                    else
                    {
                        var decoded = await frameDecoder(candidate.PreviewPath, cancellationToken).ConfigureAwait(false);
                        if (decoded is null)
                        {
                            skippedUnreadable++;
                        }
                        else
                        {
                            var (w, h, bgra) = decoded.Value;
                            var result = classifier.AnalyzeBgra(bgra, w, h);
                            if (result.UsedSemanticModel) usedSemanticAny = true;

                            var entry = ToIndexEntry(result, stamp.WriteTicks, stamp.Length);
                            pendingBatch.Add(new(candidate.IdentityKey, entry));
                            scanned++;

                            if (pendingBatch.Count >= FlushInterval)
                            {
                                index.UpsertBatch(pendingBatch, save: true);
                                pendingBatch.Clear();
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    canceled = true;
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or InvalidDataException)
                {
                    skippedUnreadable++;
                    Debug.WriteLine($"VisualVibeScanner skipped {candidate.IdentityKey}: {ex.Message}");
                }

                if (completed == candidates.Count || (completed & 3) == 0)
                    progress?.Report(new VisualVibeScanProgress(completed, candidates.Count, scanned, skippedUpToDate));
            }
        }
        finally
        {
            // Persist any completed work even if the user canceled mid-scan so rescans resume seamlessly.
            if (pendingBatch.Count > 0)
            {
                try { index.UpsertBatch(pendingBatch, save: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Debug.WriteLine($"VisualVibeScanner final flush failed: {ex.Message}");
                }
            }
        }

        sw.Stop();
        progress?.Report(new VisualVibeScanProgress(completed, candidates.Count, scanned, skippedUpToDate));
        return new VisualVibeScanReport(
            candidates.Count,
            scanned,
            skippedUpToDate,
            skippedUnreadable,
            index.Count,
            usedSemanticAny || requireSemantic,
            sw.ElapsedMilliseconds,
            canceled);
    }

    /// <summary>
    /// High-throughput zero-LOH incremental scan backed by native WIC COM (<see cref="WicVisualFrameDecoder"/>).
    /// Runs 2..8 parallel workers with thread-local WIC sessions + reused 224x224 buffers when pixel-only,
    /// or bounded parallel WIC pre-decoding feeding serialized TinyCLIP inference when semantic scoring is enabled.
    /// </summary>
    internal static async Task<VisualVibeScanReport> ScanWithWicAsync(
        IReadOnlyList<VisualVibeCandidate> candidates,
        VisualStyleIndex index,
        VisualVibeClassifier classifier,
        bool forceRescan = false,
        IProgress<VisualVibeScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        bool requireSemantic = classifier.IsSemanticAvailable;

        int completed = 0;
        int scanned = 0;
        int skippedUpToDate = 0;
        int skippedUnreadable = 0;
        bool usedSemanticAny = false;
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

            if (!forceRescan && index.IsUpToDate(candidate.IdentityKey, stamp.WriteTicks, stamp.Length, requireSemantic))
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
            progress?.Report(new VisualVibeScanProgress(completed, candidates.Count, scanned, skippedUpToDate));

        var pendingBatch = new List<KeyValuePair<string, VisualStyleEntry>>(FlushInterval);
        object batchLock = new();

        void RecordDecoded(VisualVibeCandidate candidate, long writeTicks, long length, VisualVibeClassification result)
        {
            if (result.UsedSemanticModel) usedSemanticAny = true;
            var entry = ToIndexEntry(result, writeTicks, length);
            int curCompleted;
            int curScanned;
            lock (batchLock)
            {
                pendingBatch.Add(new(candidate.IdentityKey, entry));
                scanned++;
                completed++;
                curCompleted = completed;
                curScanned = scanned;
                if (pendingBatch.Count >= FlushInterval)
                {
                    index.UpsertBatch(pendingBatch, save: true);
                    pendingBatch.Clear();
                }
            }
            if (curCompleted == candidates.Count || (curCompleted & 3) == 0)
                progress?.Report(new VisualVibeScanProgress(curCompleted, candidates.Count, curScanned, skippedUpToDate));
        }

        void RecordUnreadable()
        {
            int curCompleted;
            int curScanned;
            lock (batchLock)
            {
                skippedUnreadable++;
                completed++;
                curCompleted = completed;
                curScanned = scanned;
            }
            if (curCompleted == candidates.Count || (curCompleted & 3) == 0)
                progress?.Report(new VisualVibeScanProgress(curCompleted, candidates.Count, curScanned, skippedUpToDate));
        }

        try
        {
            if (!canceled && workItems.Count > 0)
            {
                if (!requireSemantic)
                {
                    // Pure CPU pixel-only mode: 2..8 parallel workers, each reusing ONE WIC factory & ONE 224x224 buffer.
                    int workers = Math.Min(Math.Clamp(Environment.ProcessorCount, 2, 8), workItems.Count);
                    var options = new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = cancellationToken };

                    Parallel.ForEach(
                        Partitioner.Create(0, workItems.Count, Math.Max(1, workItems.Count / (workers * 4))),
                        options,
                        () => (Session: new WicVisualFrameDecoder.DecodeSession(), Buffer: new byte[WicVisualFrameDecoder.FrameByteLength]),
                        (range, _, state) =>
                        {
                            for (int idx = range.Item1; idx < range.Item2; idx++)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                var item = workItems[idx];
                                if (!state.Session.TryDecodeCenterCrop224(item.Candidate.PreviewPath, state.Buffer))
                                {
                                    RecordUnreadable();
                                    continue;
                                }
                                var result = classifier.AnalyzeBgra(state.Buffer.AsSpan(0, WicVisualFrameDecoder.FrameByteLength),
                                    WicVisualFrameDecoder.TargetDimension, WicVisualFrameDecoder.TargetDimension);
                                RecordDecoded(item.Candidate, item.WriteTicks, item.Length, result);
                            }
                            return state;
                        },
                        state => state.Session.Dispose());
                }
                else
                {
                    // Semantic TinyCLIP mode: bounded parallel WIC pre-decode into ArrayPool buffers -> serialized ONNX inference.
                    await WicVisualFrameDecoder.RunBoundedPipelineAsync(
                        workItems,
                        static item => item.Candidate.PreviewPath,
                        onDecoded: (item, bgra, w, h) =>
                        {
                            var result = classifier.AnalyzeBgra(bgra, w, h);
                            RecordDecoded(item.Candidate, item.WriteTicks, item.Length, result);
                        },
                        onSkipped: _ => RecordUnreadable(),
                        cancellationToken: cancellationToken,
                        maxBuffered: 6).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            canceled = true;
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
                        Debug.WriteLine($"VisualVibeScanner final flush failed: {ex.Message}");
                    }
                    pendingBatch.Clear();
                }
            }
        }

        sw.Stop();
        progress?.Report(new VisualVibeScanProgress(completed, candidates.Count, scanned, skippedUpToDate));
        return new VisualVibeScanReport(
            candidates.Count,
            scanned,
            skippedUpToDate,
            skippedUnreadable,
            index.Count,
            usedSemanticAny || requireSemantic,
            sw.ElapsedMilliseconds,
            canceled);
    }

    private static VisualStyleEntry ToIndexEntry(
        VisualVibeClassification classification,
        long previewWriteTicks,
        long previewLength)
    {
        string[] styleIds = classification.StyleScales.Length == 0
            ? []
            : Array.ConvertAll(classification.StyleScales, s => s.Id);

        return new VisualStyleEntry
        {
            ColorTones = classification.Pixel.ColorTones,
            Brightness = classification.Pixel.Brightness,
            Complexity = classification.Pixel.Complexity,
            StyleScales = styleIds,
            PreviewWriteTicks = previewWriteTicks,
            PreviewLength = previewLength,
            AnalyzerVersion = VisualStyleIndex.CurrentAnalyzerVersion,
            HasSemantic = classification.UsedSemanticModel
        };
    }
}
