using System.IO;
using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ViewModels;

public partial class MainViewModel
{
    private ClassificationReviewQueue? _reviewQueue;
    private Dictionary<string, WallpaperInfo> _reviewLibrary = new(StringComparer.Ordinal);

    internal string? ClassificationReviewNotice { get; private set; }
    internal int PendingReviewCount => _reviewQueue?.Pending.Keys.Count(_reviewLibrary.ContainsKey) ?? 0;
    internal bool CanReviewClassification => CanEditWallpaperTags && _reviewQueue is not null
        && ClassificationReviewNotice is null;

    private int RefreshClassificationReviews(bool includeNewSubscriptions = false)
    {
        if (!_workshopSnapshotReady || _classificationIndex is not { } index) return 0;
        _reviewLibrary = _wallpapers.Where(wallpaper => wallpaper.ProjectJsonPath is not null
                && ClassificationReviewQueue.IsWorkshopId(wallpaper.WorkshopId))
            .DistinctBy(wallpaper => wallpaper.WorkshopId).ToDictionary(wallpaper => wallpaper.WorkshopId!, StringComparer.Ordinal);
        int added = 0;
        try
        {
            var saved = _reviewQueue ?? _classificationStore.ReadReviewQueue();
            var candidates = includeNewSubscriptions ? _reviewLibrary.Keys
                : saved?.Pending.Keys.Where(_reviewLibrary.ContainsKey) ?? [];
            var updated = saved is null ? ClassificationReviewQueue.Baseline(_reviewLibrary.Keys)
                : saved.Observe(candidates, id =>
                {
                    var wallpaper = _reviewLibrary[id];
                    var labels = index.GetTags(wallpaper.ProjectJsonPath!).Where(tag => ReviewLabel.IsReviewable(tag.Key))
                        .OrderBy(tag => tag.Key.Kind).ThenBy(tag => tag.Key.Id, StringComparer.Ordinal)
                        .Select(tag => new ReviewLabel(tag.Key.Kind, tag.Key.Id, tag.Name, tag.Evidence)).ToArray();
                    return (wallpaper.Title ?? "", labels);
                }, DateTimeOffset.UtcNow);
            if (!ReferenceEquals(saved, updated)) _classificationStore.SaveReviewQueue(updated);
            if (saved is not null) added = updated.Pending.Count - saved.Pending.Count;
            _reviewQueue = updated;
            ClassificationReviewNotice = null;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Debug.WriteLine(error);
            ClassificationReviewNotice = UiText.Get("无法读取或保存待确认记录。请检查资料库内的 Review/queue.json。");
        }
        OnPropertyChanged(nameof(PendingReviewCount));
        return added;
    }

    internal List<WallpaperInfo> VisiblePendingReviews()
    {
        var pending = _reviewQueue?.Pending;
        if (pending is null || pending.Count == 0) return [];
        var available = pending.Where(pair => _reviewLibrary.ContainsKey(pair.Key))
            .OrderByDescending(pair => pair.Value.DetectedAt)
            .Select(pair => _reviewLibrary[pair.Key]).Where(MatchesContentRating).ToList();
        return FilterByClassification(available, useFolderFilters: false);
    }

    internal string? ReviewRevisionOf(WallpaperInfo wallpaper) =>
        wallpaper.WorkshopId is { } id && _reviewLibrary.GetValueOrDefault(id) == wallpaper
            ? _reviewQueue?.Pending.GetValueOrDefault(id)?.Revision : null;

    internal void ConfirmWallpaperReview(WallpaperInfo wallpaper, string revision, IReadOnlySet<FacetKey> original,
        IReadOnlyDictionary<FacetKey, ClassificationTag> selected)
    {
        EnsureReviewAvailable();
        if (ReviewRevisionOf(wallpaper) != revision)
            throw new InvalidOperationException(UiText.Get("这张壁纸的标签已更新。请重新打开后确认。"));
        if (!original.SetEquals(selected.Keys)) SaveWallpaperTags(wallpaper, original, selected, reset: false);
        CompleteClassificationReviews([wallpaper.WorkshopId!]);
    }

    internal int ConfirmPendingReviewsBatch(IEnumerable<WallpaperInfo> wallpapers)
    {
        EnsureReviewAvailable();
        var pending = _reviewQueue?.Pending;
        if (pending is null || pending.Count == 0) return 0;
        var ids = wallpapers
            .Select(w => w.WorkshopId)
            .Where(id => id is { Length: > 0 } && pending.ContainsKey(id))
            .Distinct(StringComparer.Ordinal)
            .Cast<string>()
            .ToArray();
        if (ids.Length == 0) return 0;
        CompleteClassificationReviews(ids);
        return ids.Length;
    }

    private void EnsureReviewAvailable()
    {
        if (!CanReviewClassification)
            throw new InvalidOperationException(ClassificationReviewNotice ?? UiText.Get("待确认分类正在加载，请稍后重试。"));
    }

    private void CompleteClassificationReviews(IEnumerable<string> ids)
    {
        var updated = _reviewQueue!.Complete(ids);
        _classificationStore.SaveReviewQueue(updated);
        _reviewQueue = updated;
        OnPropertyChanged(nameof(PendingReviewCount));
    }
}
