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
/// Fast incremental batch scanner for visual color tone, brightness, complexity, mood, and style.
/// Decodes each changed/unindexed wallpaper preview ONCE and runs both deterministic pixel statistics
/// and TinyCLIP mood/style classification in a single pass, persisting incrementally to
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

    private static VisualStyleEntry ToIndexEntry(
        VisualVibeClassification classification,
        long previewWriteTicks,
        long previewLength)
    {
        string[] moodIds = classification.Moods.Length == 0
            ? []
            : Array.ConvertAll(classification.Moods, m => m.Id);
        string[] styleIds = classification.StyleScales.Length == 0
            ? []
            : Array.ConvertAll(classification.StyleScales, s => s.Id);

        return new VisualStyleEntry
        {
            ColorTones = classification.Pixel.ColorTones,
            Brightness = classification.Pixel.Brightness,
            Complexity = classification.Pixel.Complexity,
            Moods = moodIds,
            StyleScales = styleIds,
            PreviewWriteTicks = previewWriteTicks,
            PreviewLength = previewLength,
            AnalyzerVersion = VisualStyleIndex.CurrentAnalyzerVersion,
            HasSemantic = classification.UsedSemanticModel
        };
    }
}
