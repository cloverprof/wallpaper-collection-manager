using System.IO;
using System.Runtime.InteropServices;
using WallArchivist.Classification;
using WallArchivist.Services;
using Windows.Graphics.Imaging;

namespace WallArchivist.ViewModels;

public enum LocalVisualScanScope
{
    UnclassifiedMissingScenery,
    AllMissingScenery,
    FilteredMissingScenery
}

internal readonly record struct LocalVisualCandidateCounts(
    int UnclassifiedMissingScenery,
    int AllMissingScenery,
    int FilteredMissingScenery);

internal readonly record struct LocalVisualScanProgress(
    int Completed,
    int Total,
    int Matched);

internal sealed record LocalVisualScanReport(
    int ScannedCount,
    int SkippedUnreadableCount,
    int SuppressedByAnchorCount,
    IReadOnlyList<LocalVisualSuggestion> Suggestions,
    IReadOnlyDictionary<string, string> SceneryDisplayNames,
    long ElapsedMilliseconds);

public partial class MainViewModel
{
    internal int VisualStyleIndexedCount => _visualStyleIndex.Count;

    internal Task<(int TotalWithPreview, int AlreadyIndexed, int PendingCount)> CountVisualVibeStatusAsync()
    {
        // Snapshot UI-owned _wallpapers on the calling thread before touching disk stamps in Task.Run.
        var candidates = CollectVisualVibeCandidates();
        bool requireSemantic = VisualVibeClassifier.Shared.IsSemanticAvailable;
        return Task.Run(() => VisualVibeScanner.CountScanStatus(candidates, _visualStyleIndex, requireSemantic));
    }

    internal async Task<VisualVibeScanReport> ScanVisualVibeAsync(
        bool forceRescan,
        IProgress<VisualVibeScanProgress>? progress,
        CancellationToken cancellationToken)
    {
        var candidates = CollectVisualVibeCandidates();

        var report = await Task.Run(() => VisualVibeScanner.ScanAsync(
            candidates,
            _visualStyleIndex,
            VisualVibeClassifier.Shared,
            (previewPath, token) => DecodePreviewForVisualScanAsync(previewPath, token),
            forceRescan,
            progress,
            cancellationToken), cancellationToken);

        if (report.ScannedCount > 0 || forceRescan)
        {
            await WithClassificationUpdateAsync(async () =>
            {
                await RebuildClassificationAsync(_classificationRules, _workshopCache);
                FilterWallpapers(forceNotify: true);
            });
        }

        return report;
    }

    private List<VisualVibeCandidate> CollectVisualVibeCandidates()
    {
        var candidates = new List<VisualVibeCandidate>(_wallpapers.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var wp in _wallpapers)
        {
            string? key = VisualStyleIndex.KeyOf(wp);
            if (string.IsNullOrWhiteSpace(key) || !seen.Add(key)) continue;
            if (string.IsNullOrWhiteSpace(wp.PreviewPath)) continue;
            candidates.Add(new VisualVibeCandidate(key, wp.PreviewPath));
        }
        return candidates;
    }

    internal LocalVisualCandidateCounts CountLocalVisualCandidates()
    {
        int unclassified = 0, allMissing = 0, filteredMissing = 0;
        var filteredSet = new HashSet<string>(
            Wallpapers.Where(w => w.ProjectJsonPath is not null).Select(w => w.ProjectJsonPath!),
            StringComparer.OrdinalIgnoreCase);

        foreach (var wp in _wallpapers)
        {
            if (!IsEligibleForLocalVisualScenery(wp)) continue;
            allMissing++;
            if (IsUnconfirmedWork(wp)) unclassified++;
            if (wp.ProjectJsonPath is not null && filteredSet.Contains(wp.ProjectJsonPath))
                filteredMissing++;
        }

        return new LocalVisualCandidateCounts(unclassified, allMissing, filteredMissing);
    }

    internal async Task<LocalVisualScanReport> ScanLocalVisualSceneryAsync(
        LocalVisualScanScope scope,
        IProgress<LocalVisualScanProgress>? progress,
        CancellationToken cancellationToken)
    {
        var candidates = CollectLocalVisualCandidates(scope);
        var sceneryNames = (_classificationRules.Scenery ?? [])
            .ToDictionary(s => s.Id, s => s.Name, StringComparer.Ordinal);
        var validScenery = new HashSet<string>(sceneryNames.Keys, StringComparer.Ordinal);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var suggestions = new List<LocalVisualSuggestion>();
        int skippedUnreadable = 0;
        int suppressedByAnchor = 0;
        int completed = 0;

        await Task.Run(async () =>
        {
            var classifier = LocalVisualClassifier.Shared;
            foreach (var wp in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                completed++;

                try
                {
                    if (string.IsNullOrWhiteSpace(wp.PreviewPath) || !File.Exists(wp.PreviewPath))
                    {
                        skippedUnreadable++;
                        continue;
                    }

                    var decoded = await DecodePreviewForVisualScanAsync(wp.PreviewPath, cancellationToken).ConfigureAwait(false);
                    if (decoded is null)
                    {
                        skippedUnreadable++;
                        continue;
                    }

                    var (w, h, bgra) = decoded.Value;
                    var result = classifier.ClassifyBgra(bgra, w, h);
                    if (result.SuppressedByAnchor)
                        suppressedByAnchor++;

                    if (result.Accepted.Count > 0)
                    {
                        var validMatches = result.Accepted
                            .Where(m => validScenery.Contains(m.SceneryId))
                            .ToArray();
                        if (validMatches.Length > 0 && wp.WorkshopId is { Length: > 0 } wid && wp.ProjectJsonPath is { Length: > 0 } projPath)
                        {
                            string clue = LocalVisualClassifier.FormatEvidenceClue(validMatches, sceneryNames);
                            suggestions.Add(new LocalVisualSuggestion(
                                wid,
                                projPath,
                                wp.DisplayName,
                                validMatches.Select(m => m.SceneryId).ToArray(),
                                validMatches,
                                clue));
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or InvalidDataException)
                {
                    skippedUnreadable++;
                    System.Diagnostics.Debug.WriteLine($"Local visual scan skipped {wp.WorkshopId}: {ex.Message}");
                }

                if (completed == candidates.Count || (completed & 3) == 0)
                    progress?.Report(new LocalVisualScanProgress(completed, candidates.Count, suggestions.Count));
            }
        }, cancellationToken).ConfigureAwait(false);

        sw.Stop();
        progress?.Report(new LocalVisualScanProgress(completed, candidates.Count, suggestions.Count));
        return new LocalVisualScanReport(
            completed,
            skippedUnreadable,
            suppressedByAnchor,
            suggestions,
            sceneryNames,
            sw.ElapsedMilliseconds);
    }

    internal async Task<LocalVisualMergeDecision> ApplyLocalVisualSuggestionsAsync(
        IReadOnlyList<LocalVisualSuggestion> selectedSuggestions)
    {
        var decision = await Task.Run(() => LocalVisualClassifier.BuildNonDestructivePatch(
            selectedSuggestions,
            _classificationRules,
            _personalRules,
            _classificationIndex,
            _wallpaperTagOverrides));

        if (decision.IncludedCount > 0)
            await MergeClassificationRulesAsync(decision.PatchJson);

        return decision;
    }

    private List<WallpaperInfo> CollectLocalVisualCandidates(LocalVisualScanScope scope)
    {
        HashSet<string>? filteredSet = scope == LocalVisualScanScope.FilteredMissingScenery
            ? new HashSet<string>(
                Wallpapers.Where(w => w.ProjectJsonPath is not null).Select(w => w.ProjectJsonPath!),
                StringComparer.OrdinalIgnoreCase)
            : null;

        var result = new List<WallpaperInfo>();
        foreach (var wp in _wallpapers)
        {
            if (!IsEligibleForLocalVisualScenery(wp)) continue;
            if (scope == LocalVisualScanScope.UnclassifiedMissingScenery && !IsUnconfirmedWork(wp))
                continue;
            if (filteredSet is not null && (wp.ProjectJsonPath is null || !filteredSet.Contains(wp.ProjectJsonPath)))
                continue;
            result.Add(wp);
        }
        return result;
    }

    private bool IsEligibleForLocalVisualScenery(WallpaperInfo wp)
    {
        if (string.IsNullOrWhiteSpace(wp.WorkshopId)
            || !ulong.TryParse(wp.WorkshopId, out ulong wid) || wid == 0
            || string.IsNullOrWhiteSpace(wp.ProjectJsonPath)
            || string.IsNullOrWhiteSpace(wp.PreviewPath))
            return false;

        // Skip if already has any scenery tag from titles/community/personal rules.
        if (_classificationIndex is { } index
            && index.GetTags(wp.ProjectJsonPath).Any(t => t.Key.Kind == FacetKind.Scenery))
            return false;

        // Skip if user already added manual scenery overrides for this wallpaper.
        string identityKey = $"workshop:{wid}";
        if (_wallpaperTagOverrides.TryGetValue(identityKey, out var manual)
            && manual.Added.Any(t => t.Key.Kind == FacetKind.Scenery))
            return false;

        return true;
    }

    private static async Task<(int Width, int Height, byte[] Bgra)?> DecodePreviewForVisualScanAsync(string previewPath, CancellationToken cancellationToken = default)
    {
        using var stream = await ThemeArtwork.OpenNativeReadStreamAsync(previewPath, cancellationToken).ConfigureAwait(false);
        if (!NativeImageStreamGuard.IsReadableSize(stream.Size, NativeImageStreamGuard.PreviewMaxImageBytes)) return null;
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellationToken).ConfigureAwait(false);
        var frame = await decoder.GetFrameAsync(0).AsTask(cancellationToken).ConfigureAwait(false);
        uint ow = frame.OrientedPixelWidth, oh = frame.OrientedPixelHeight;
        if (ow < 16 || oh < 16) return null;

        // Scale shortest edge directly to 224px and center-crop inside WIC so DetachPixelData()
        // allocates a single compact 224x224 frame (~200 KB vs ~590 KB) and triggers the 1:1 fast path.
        const uint target = 224u;
        uint minRaw = Math.Min(frame.PixelWidth, frame.PixelHeight);
        double scale = (double)target / Math.Max(1u, minRaw);
        uint sw = Math.Max(target, (uint)Math.Round(frame.PixelWidth * scale));
        uint sh = Math.Max(target, (uint)Math.Round(frame.PixelHeight * scale));
        // BitmapTransform.Bounds operates in post-EXIF-orientation coordinates, while ScaledWidth/Height
        // operate in unrotated pixel coordinates.
        bool rotated = frame.OrientedPixelWidth != frame.PixelWidth;
        uint orientedSw = rotated ? sh : sw;
        uint orientedSh = rotated ? sw : sh;
        uint ox = orientedSw > target ? (orientedSw - target) / 2 : 0;
        uint oy = orientedSh > target ? (orientedSh - target) / 2 : 0;

        var transform = new BitmapTransform
        {
            ScaledWidth = sw,
            ScaledHeight = sh,
            InterpolationMode = BitmapInterpolationMode.Linear,
            Bounds = new BitmapBounds { X = ox, Y = oy, Width = target, Height = target }
        };
        var px = await frame.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Ignore,
            transform,
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.ColorManageToSRgb);
        return ((int)target, (int)target, px.DetachPixelData());
    }
}
