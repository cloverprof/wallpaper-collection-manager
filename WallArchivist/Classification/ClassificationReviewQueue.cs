using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using WallArchivist.Services;

namespace WallArchivist.Classification;

internal sealed record ReviewLabel(
    [property: JsonConverter(typeof(JsonStringEnumConverter<FacetKind>))] FacetKind Kind,
    string Id, string Name, string Evidence)
{
    public static bool IsReviewable(FacetKey key) => !string.IsNullOrWhiteSpace(key.Id)
        && key.Kind is FacetKind.Work or FacetKind.Character or FacetKind.Scenery or FacetKind.Custom;
}

internal sealed record PendingRatingSuggestion(
    [property: JsonConverter(typeof(JsonStringEnumConverter<ArchiveRating>))] ArchiveRating ProposedRating,
    [property: JsonConverter(typeof(JsonStringEnumConverter<ArchiveRating>))] ArchiveRating WorkshopMappedRating,
    string Basis,
    string Reason,
    bool IsManualConflict = false);

internal sealed record PendingClassificationReview(
    string Title,
    DateTimeOffset DetectedAt,
    string Revision,
    ReviewLabel[] Labels,
    PendingRatingSuggestion? RatingSuggestion = null);

internal sealed record ClassificationReviewQueue(int Version, HashSet<string> KnownWorkshopIds,
    Dictionary<string, PendingClassificationReview> Pending)
{
    public const int CurrentVersion = 1;

    public static ClassificationReviewQueue Baseline(IEnumerable<string> workshopIds) =>
        new(CurrentVersion, workshopIds.ToHashSet(StringComparer.Ordinal), new(StringComparer.Ordinal));

    public ClassificationReviewQueue Observe(IEnumerable<string> workshopIds,
        Func<string, (string Title, ReviewLabel[] Labels)> propose, DateTimeOffset now)
    {
        Dictionary<string, PendingClassificationReview>? updated = null;
        HashSet<string>? seen = null;
        foreach (string id in workshopIds.Distinct(StringComparer.Ordinal))
        {
            bool isNew = !KnownWorkshopIds.Contains(id);
            var previous = Pending.GetValueOrDefault(id);
            if (!isNew && previous is null) continue;

            var (title, labels) = propose(id);
            if (previous is not null && previous.Title == title && previous.Labels.SequenceEqual(labels)) continue;

            (updated ??= new(Pending, StringComparer.Ordinal))[id] =
                new(title, previous?.DetectedAt ?? now, Guid.NewGuid().ToString("N"), labels, previous?.RatingSuggestion);
            if (isNew) (seen ??= new(KnownWorkshopIds, StringComparer.Ordinal)).Add(id);
        }
        return updated is null ? this : this with { KnownWorkshopIds = seen ?? KnownWorkshopIds, Pending = updated };
    }

    public ClassificationReviewQueue EnqueueRatingSuggestions(
        IEnumerable<(string WorkshopId, string Title, ReviewLabel[] Labels, PendingRatingSuggestion Suggestion)> suggestions,
        DateTimeOffset now)
    {
        Dictionary<string, PendingClassificationReview>? updated = null;
        HashSet<string>? seen = null;
        foreach (var (id, title, labels, suggestion) in suggestions)
        {
            if (!IsWorkshopId(id)) continue;
            var previous = (updated ?? Pending).GetValueOrDefault(id);
            if (previous is not null && previous.RatingSuggestion == suggestion) continue;
            (updated ??= new(Pending, StringComparer.Ordinal))[id] = new(
                string.IsNullOrWhiteSpace(title) ? (previous?.Title ?? id) : title,
                previous?.DetectedAt ?? now,
                Guid.NewGuid().ToString("N"),
                previous?.Labels ?? labels,
                suggestion);
            if (!KnownWorkshopIds.Contains(id))
                (seen ??= new(KnownWorkshopIds, StringComparer.Ordinal)).Add(id);
        }
        return updated is null ? this : this with { KnownWorkshopIds = seen ?? KnownWorkshopIds, Pending = updated };
    }

    public ClassificationReviewQueue Complete(IEnumerable<string> ids)
    {
        var pending = new Dictionary<string, PendingClassificationReview>(Pending, StringComparer.Ordinal);
        foreach (string id in ids) pending.Remove(id);
        return this with { Pending = pending };
    }

    public static ClassificationReviewQueue Read(Stream input)
    {
        var queue = JsonSerializer.Deserialize(input, ClassificationJsonContext.WebIndented.ClassificationReviewQueue);
        if (queue is not { Version: CurrentVersion, KnownWorkshopIds: not null, Pending: not null }
            || queue.KnownWorkshopIds.Any(id => !IsWorkshopId(id))
            || queue.Pending.Any(pair => !queue.KnownWorkshopIds.Contains(pair.Key)
                || pair.Value is not { Title: not null, Labels: not null }
                || !Guid.TryParseExact(pair.Value.Revision, "N", out _)
                || pair.Value.Labels.Any(label => label is null
                    || !ReviewLabel.IsReviewable(new FacetKey(label.Kind, label.Id))
                    || string.IsNullOrWhiteSpace(label.Name) || label.Evidence is null)
                || (pair.Value.RatingSuggestion is { } rs
                    && (!Enum.IsDefined(rs.ProposedRating) || rs.ProposedRating == ArchiveRating.Unknown
                        || !Enum.IsDefined(rs.WorkshopMappedRating) || string.IsNullOrWhiteSpace(rs.Reason)))))
            throw new InvalidDataException("待确认分类记录格式不正确。");
        return queue;
    }

    internal static bool IsWorkshopId(string? id) =>
        ulong.TryParse(id, out ulong value) && value != 0 && value.ToString() == id;
}
