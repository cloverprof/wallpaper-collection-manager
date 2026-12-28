using System.Globalization;
using System.IO;
using System.Text.Json;
using WallArchivist.Services;

namespace WallArchivist.Classification;

// Explicit AI assignments already live in personal.Items. Remember only the additional
// dictionary matches and last known rating. Never retain a title, path or media here.
internal sealed class ClassificationHistory
{
    internal const string FileName = "classification.history.json";
    internal sealed record Row(WallpaperContentRating Rating, FacetKey[] Matches);
    internal sealed record Contribution(string Id, ClassificationTag[] Tags, bool ReplaceTitle);
    private readonly Dictionary<string, Row> _rows = new(StringComparer.Ordinal);
    private readonly HashSet<FacetKey> _definitions = [];
    internal bool StorageError { get; private set; }

    private static bool ValidId(string id) => ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture,
        out var n) && n > 0 && id == n.ToString(CultureInfo.InvariantCulture);

    private static IEnumerable<FacetKey> Keys(ItemLabels? item)
    {
        if (item is null) yield break;
        foreach (string work in item.WorkIds ?? []) yield return new(FacetKind.Work, work);
        foreach (var role in item.Characters ?? [])
        {
            yield return new(FacetKind.Work, role.WorkId);
            yield return new(FacetKind.Character, $"{role.WorkId}/{role.CharacterId}");
        }
        foreach (string scene in item.SceneryIds ?? []) yield return new(FacetKind.Scenery, scene);
    }

    internal static ClassificationHistory Refresh(string directory, ClassificationRules personal,
        ClassificationRules effective, ClassificationIndex index, IReadOnlyList<WallpaperInfo> installed,
        bool resetMatches = false)
    {
        var history = new ClassificationHistory();
        var path = Path.Combine(directory, FileName);
        bool dirty = false;
        foreach (var work in personal.Works ?? [])
        {
            history._definitions.Add(new(FacetKind.Work, work.Id));
            foreach (var role in work.Characters ?? [])
                history._definitions.Add(new(FacetKind.Character, $"{work.Id}/{role.Id}"));
        }
        foreach (var scene in personal.Scenery ?? [])
            history._definitions.Add(new(FacetKind.Scenery, scene.Id));

        try
        {
            if (File.Exists(path))
            {
                string raw = ClassificationStore.ReadRuleText(path);
                var saved = JsonSerializer.Deserialize(raw, DefaultCompactJsonContext.Default.DictionaryStringRow);
                if (saved is null || saved.Any(p => !ValidId(p.Key) || p.Value?.Matches is null
                    || !Enum.IsDefined(p.Value.Rating)
                    || p.Value.Matches.Any(m => !Enum.IsDefined(m.Kind) || string.IsNullOrWhiteSpace(m.Id))))
                    throw new JsonException("Invalid classification history schema.");
                foreach (var (id, row) in saved)
                {
                    var matches = resetMatches ? [] : row.Matches.Where(history._definitions.Contains).ToArray();
                    if (matches.Length != row.Matches.Length) dirty = true;
                    if (matches.Length != 0 || personal.Items?.ContainsKey(id) == true)
                        history._rows[id] = row with { Matches = matches };
                    else dirty = true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            // Leave an unreadable file in place for recovery. Direct assignments still work.
            System.Diagnostics.Debug.WriteLine($"Could not read classification history {path}: {ex.Message}");
            history.StorageError = true;
        }

        foreach (var wp in installed)
        {
            if (wp.WorkshopId is not { } id || !ValidId(id) || wp.ProjectJsonPath is not { } pathKey) continue;
            var assigned = personal.Items?.GetValueOrDefault(id);
            var current = effective.Items?.GetValueOrDefault(id);
            var previous = history._rows.GetValueOrDefault(id);
            if (previous is { Matches.Length: > 0 } && current?.ReplaceTitleWorksAndCharacters != true)
                index.RestoreHistory(pathKey, previous.Matches);

            // Do not freeze a community ID assignment as a private correction.
            var matches = index.GetAutomaticTags(pathKey).Select(t => t.Key)
                .Where(history._definitions.Contains).Except(Keys(current)).ToArray();
            if (matches.Length == 0 && !Keys(assigned).Any())
            {
                dirty |= history._rows.Remove(id);
                continue;
            }
            var rating = wp.EffectiveRating;
            if (previous is not null)
            {
                rating = WallpaperContentRatings.Stricter(previous.Rating, rating);
                if (previous.Rating == rating && previous.Matches.SequenceEqual(matches)) continue;
            }
            history._rows[id] = new(rating, matches);
            dirty = true;
        }

        // A missing personal file can be temporary during restore. Don't wipe an older
        // archive when only the bundled catalog could be loaded.
        if (dirty && !history.StorageError && (resetMatches || history._definitions.Count > 0))
        {
            try { ClassificationStore.WriteAtomic(path, JsonSerializer.Serialize(history._rows, DefaultCompactJsonContext.Default.DictionaryStringRow)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine($"Could not save classification history {path}: {ex.Message}");
                history.StorageError = true;
            }
        }
        return history;
    }

    internal void UpdateRating(string directory, WallpaperInfo wp)
    {
        if (wp.WorkshopId is not { } id || !_rows.TryGetValue(id, out var row) || row.Rating == wp.EffectiveRating)
            return;
        _rows[id] = row with { Rating = wp.EffectiveRating };
        if (StorageError) return;
        try { ClassificationStore.WriteAtomic(Path.Combine(directory, FileName), JsonSerializer.Serialize(_rows, DefaultCompactJsonContext.Default.DictionaryStringRow)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not update classification history rating: {ex.Message}");
            StorageError = true;
        }
    }

    internal Contribution[] Missing(ClassificationRules personal, ClassificationIndex index,
        IReadOnlyDictionary<string, WallpaperTagOverrides> overrides, IEnumerable<string> installedIds, bool excludeMature)
    {
        var installed = installedIds.ToHashSet(StringComparer.Ordinal);
        var result = new List<Contribution>();
        var ids = _rows.Keys.Union(personal.Items?.Keys.AsEnumerable() ?? [], StringComparer.Ordinal);
        foreach (var id in ids)
        {
            if (!ValidId(id) || installed.Contains(id)) continue;
            var row = _rows.GetValueOrDefault(id);
            // Legacy assignments can predate rating history. Never infer a safe rating for them.
            if (excludeMature && row?.Rating is not (WallpaperContentRating.Everyone or WallpaperContentRating.Questionable)) continue;
            var item = personal.Items?.GetValueOrDefault(id);
            var keys = Keys(item).ToHashSet();
            if (item?.ReplaceTitleWorksAndCharacters != true && row is not null)
                ClassificationIndex.AddHistoryKeys(keys, row.Matches);
            if (keys.Count == 0) continue;
            var edits = overrides.GetValueOrDefault("workshop:" + id);
            var tags = index.ResolveHistoryTags(keys, edits);
            if (tags.Length == 0) continue;
            bool replaceTitle = item?.ReplaceTitleWorksAndCharacters == true ||
                keys.Any(k => k.Kind is FacetKind.Work or FacetKind.Character && !tags.Any(t => t.Key == k));
            result.Add(new(id, tags, replaceTitle));
        }
        return result.ToArray();
    }
}
