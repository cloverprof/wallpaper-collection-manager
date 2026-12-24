using WallArchivist.Classification;

namespace WallArchivist.Services;

internal sealed record ItemRatingPatch(string WorkshopId, ArchiveRating Rating, string Basis);

internal sealed record RatingPatchTarget(
    string WorkshopId,
    string ProjectJsonPath,
    string Title,
    WallpaperContentRating RawWorkshopRating,
    ArchiveRating? ExistingRefinedRating,
    RatingSource? ExistingSource);

internal sealed record DirectRatingChange(
    string WorkshopId,
    string ProjectJsonPath,
    ArchiveRating Rating,
    RatingSource Source);

internal sealed record RejectedCoverDowngrade(
    string WorkshopId,
    ArchiveRating WorkshopMappedRating,
    ArchiveRating ProposedRating);

internal sealed record PendingRatingChange(
    string WorkshopId,
    string Title,
    PendingRatingSuggestion Suggestion);

internal sealed record RatingPatchPlan(
    DirectRatingChange[] ApplyDirect,
    RejectedCoverDowngrade[] RejectedCoverDowngrades,
    PendingRatingChange[] PendingDowngrades,
    PendingRatingChange[] PendingManualConflicts,
    int SkippedUnchanged)
{
    public bool HasActionableChanges =>
        ApplyDirect.Length > 0 || PendingDowngrades.Length > 0 || PendingManualConflicts.Length > 0;

    public int TotalPendingCount => PendingDowngrades.Length + PendingManualConflicts.Length;
}

internal static class ArchiveRatingPatchPlanner
{
    /// <summary>
    /// Evaluates AI patch rating proposals against strict safety invariants:
    /// 1) Never overwrites <see cref="RatingSource.Manual"/>; stricter suggestions enter pending review.
    /// 2) Cover-only downgrades relative to the Workshop rating are rejected immediately.
    /// 3) Full-media downgrades never auto-apply; they enter pending review for explicit user approval.
    /// 4) Tightening or filling Unknown applies directly as <see cref="RatingSource.AiPatch"/>.
    /// </summary>
    internal static RatingPatchPlan Evaluate(
        IReadOnlyList<ItemRatingPatch> patches,
        Func<string, RatingPatchTarget?> findTarget,
        RatingSource source = RatingSource.AiPatch)
    {
        var applyDirect = new List<DirectRatingChange>();
        var rejectedCover = new List<RejectedCoverDowngrade>();
        var pendingDowngrades = new List<PendingRatingChange>();
        var pendingManualConflicts = new List<PendingRatingChange>();
        int skipped = 0;

        foreach (var patch in patches)
        {
            var target = findTarget(patch.WorkshopId);
            if (target is null)
            {
                skipped++;
                continue;
            }

            if (target.ExistingSource == RatingSource.Manual && target.ExistingRefinedRating is { } manualRating)
            {
                if (patch.Rating > manualRating)
                {
                    string reason = patch.Basis == "full"
                        ? UiText.Get("完整画面建议收严（保留手动分级）")
                        : UiText.Get("封面建议收严（保留手动分级）");
                    pendingManualConflicts.Add(new PendingRatingChange(
                        target.WorkshopId,
                        target.Title,
                        new PendingRatingSuggestion(patch.Rating, manualRating, patch.Basis, reason, IsManualConflict: true)));
                }
                else
                {
                    skipped++;
                }
                continue;
            }

            var mapped = WallpaperContentRatings.ToArchiveRating(target.RawWorkshopRating);
            if (patch.Rating < mapped)
            {
                if (source == RatingSource.LocalVision || patch.Basis != "full")
                {
                    rejectedCover.Add(new RejectedCoverDowngrade(target.WorkshopId, mapped, patch.Rating));
                }
                else
                {
                    string reason = UiText.Format($"工坊原标 {WallpaperContentRatings.WorkshopRawName(target.RawWorkshopRating)} · 完整画面建议调整为 {WallpaperContentRatings.DisplayName(patch.Rating)}");
                    pendingDowngrades.Add(new PendingRatingChange(
                        target.WorkshopId,
                        target.Title,
                        new PendingRatingSuggestion(patch.Rating, mapped, "full", reason, IsManualConflict: false)));
                }
                continue;
            }

            if (patch.Rating == mapped && target.ExistingSource is null)
            {
                skipped++;
                continue;
            }

            if (target.ExistingRefinedRating == patch.Rating && target.ExistingSource == source)
            {
                skipped++;
                continue;
            }

            applyDirect.Add(new DirectRatingChange(target.WorkshopId, target.ProjectJsonPath, patch.Rating, source));
        }

        return new RatingPatchPlan(
            applyDirect.ToArray(),
            rejectedCover.ToArray(),
            pendingDowngrades.ToArray(),
            pendingManualConflicts.ToArray(),
            skipped);
    }
}
