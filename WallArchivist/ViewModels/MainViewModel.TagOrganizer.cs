using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ViewModels;

public partial class MainViewModel
{
    internal static string OrganizerIdentityOf(WallpaperInfo wallpaper) =>
        ClassificationFolderCover.IdentityOf(wallpaper) ?? wallpaper.ProjectJsonPath ?? "";

    internal bool WallpaperMatchesCurrentOrganizerScope(WallpaperInfo wallpaper)
    {
        if (wallpaper is null) return false;
        bool generalScenery = GeneralSceneryOnly;
        return FilterWallpapersCore(
            [wallpaper],
            useFolderFilters: !generalScenery,
            applyCategoryAndRating: true,
            generalSceneryOnly: generalScenery).Count > 0;
    }

    internal string[] GetOrganizerLabels(
        WallpaperInfo wallpaper,
        TagOrganizerDimension dimension,
        IReadOnlyDictionary<string, List<string>>? setNamesByKey = null)
    {
        switch (dimension)
        {
            case TagOrganizerDimension.Rating:
                return [RatingLabels.Name(wallpaper.EffectiveArchiveRating)];

            case TagOrganizerDimension.Style:
            {
                if (VisualStyleIndex.KeyOf(wallpaper) is { } vKey
                    && _visualStyleIndex.TryGet(vKey, out var entry)
                    && entry.StyleScales.Length > 0)
                {
                    var list = new List<string>(entry.StyleScales.Length);
                    foreach (string id in entry.StyleScales)
                    {
                        if (string.Equals(id, VisualStyleTaxonomy.UnclassifiedId, StringComparison.OrdinalIgnoreCase)) continue;
                        list.Add(VisualStyleTaxonomy.DisplayName(FacetKind.StyleScale, id));
                    }
                    return list.ToArray();
                }
                return [];
            }

            case TagOrganizerDimension.WorkCharacter:
            {
                if (wallpaper.ProjectJsonPath is not { Length: > 0 } path || _classificationIndex is null) return [];
                var tags = _classificationIndex.GetTags(path);
                var chars = tags.Where(t => t.Key.Kind == FacetKind.Character && t.Key.Id.Length > 0)
                    .Select(t => t.NameInWork ?? t.Name)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (chars.Length > 0) return chars;
                return tags.Where(t => t.Key.Kind == FacetKind.Work && t.Key.Id.Length > 0)
                    .Select(t => t.Name)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }

            case TagOrganizerDimension.Scenery:
                return FacetLabelsOf(wallpaper, FacetKind.Scenery);

            case TagOrganizerDimension.ObjectElement:
                return FacetLabelsOf(wallpaper, FacetKind.ObjectElement);

            case TagOrganizerDimension.CustomTag:
                return FacetLabelsOf(wallpaper, FacetKind.Custom);

            case TagOrganizerDimension.WallpaperSet:
            {
                string? key = ClassificationFolderCover.IdentityOf(wallpaper);
                if (string.IsNullOrWhiteSpace(key)) return [];
                if (setNamesByKey is not null)
                    return setNamesByKey.TryGetValue(key, out var cached) ? cached.ToArray() : [];
                return BuildManualSetNamesByWallpaperKey().TryGetValue(key, out var names) ? names.ToArray() : [];
            }

            default:
                return [];
        }
    }

    private string[] FacetLabelsOf(WallpaperInfo wallpaper, FacetKind kind)
    {
        if (wallpaper.ProjectJsonPath is not { Length: > 0 } path || _classificationIndex is null) return [];
        return _classificationIndex.GetTags(path)
            .Where(t => t.Key.Kind == kind && t.Key.Id.Length > 0)
            .Select(t => t.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    internal Dictionary<string, List<string>> BuildManualSetNamesByWallpaperKey()
    {
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var store = GetWallpaperSetsStore();
        foreach (var folder in store.ManualFolders.OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            foreach (var item in folder.Wallpapers)
            {
                if (!map.TryGetValue(item.Key, out var list))
                    map[item.Key] = list = [];
                if (!list.Contains(folder.Name, StringComparer.OrdinalIgnoreCase))
                    list.Add(folder.Name);
            }
        }
        return map;
    }

    internal bool WallpaperHasOrganizerValue(
        WallpaperInfo wallpaper,
        TagOrganizerValue value,
        IReadOnlyDictionary<Guid, HashSet<string>>? setMembersById = null)
    {
        switch (value.Dimension)
        {
            case TagOrganizerDimension.Rating:
                if (value.RatingFlags is { } flags)
                    return (flags & WallpaperContentRatings.ToFilterFlag(wallpaper.EffectiveArchiveRating)) != 0;
                return value.Rating is { } rating && wallpaper.EffectiveArchiveRating == rating;

            case TagOrganizerDimension.Style:
            {
                if (value.StyleId is not { Length: > 0 } styleId) return false;
                if (VisualStyleIndex.KeyOf(wallpaper) is not { } vKey
                    || !_visualStyleIndex.TryGet(vKey, out var entry))
                    return string.Equals(styleId, VisualStyleTaxonomy.UnclassifiedId, StringComparison.OrdinalIgnoreCase);
                return entry.StyleScales.Length == 0
                    ? string.Equals(styleId, VisualStyleTaxonomy.UnclassifiedId, StringComparison.OrdinalIgnoreCase)
                    : entry.StyleScales.Contains(styleId, StringComparer.OrdinalIgnoreCase);
            }

            case TagOrganizerDimension.WorkCharacter:
            case TagOrganizerDimension.Scenery:
            case TagOrganizerDimension.ObjectElement:
            case TagOrganizerDimension.CustomTag:
                return value.FacetKey is { } fk
                    && wallpaper.ProjectJsonPath is { Length: > 0 } path
                    && _classificationIndex?.GetTags(path).Any(t => t.Key == fk) == true;

            case TagOrganizerDimension.WallpaperSet:
            {
                if (value.SetId is not { } setId) return false;
                string? key = ClassificationFolderCover.IdentityOf(wallpaper);
                if (string.IsNullOrWhiteSpace(key)) return false;
                if (setMembersById is not null)
                    return setMembersById.TryGetValue(setId, out var members) && members.Contains(key);
                return GetWallpaperSetsStore().Find(setId)?.Wallpapers.Any(w =>
                    string.Equals(w.Key, key, StringComparison.OrdinalIgnoreCase)) == true;
            }

            default:
                return false;
        }
    }

    internal TagOrganizerValue[] GetOrganizerStyleCandidates(IReadOnlyList<WallpaperInfo> scope)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var snapshot = _visualStyleIndex.Snapshot();
        foreach (var wp in scope)
        {
            if (VisualStyleIndex.KeyOf(wp) is not { } vKey || !snapshot.TryGetValue(vKey, out var entry))
                continue;
            foreach (string id in entry.StyleScales)
            {
                if (string.Equals(id, VisualStyleTaxonomy.UnclassifiedId, StringComparison.OrdinalIgnoreCase)) continue;
                counts[id] = counts.GetValueOrDefault(id) + 1;
            }
        }

        return VisualStyleTaxonomy.StyleScales
            .Where(def => def.Id != VisualStyleTaxonomy.UnclassifiedId)
            .Select(def => new TagOrganizerValue(
                TagOrganizerDimension.Style,
                def.Id,
                UiText.Get(def.Name),
                StyleId: def.Id,
                Count: counts.GetValueOrDefault(def.Id)))
            .OrderByDescending(v => v.Count)
            .ThenBy(v => v.Label, StringComparer.CurrentCulture)
            .ToArray();
    }

    internal TagOrganizerValue[] GetOrganizerSceneryCandidates(IReadOnlyList<WallpaperInfo> scope)
    {
        var counts = new Dictionary<FacetKey, int>();
        var known = new Dictionary<FacetKey, ClassificationTag>();
        if (_classificationIndex is { } index)
        {
            foreach (var tag in index.EditableTags())
            {
                if (tag.Key.Kind == FacetKind.Scenery)
                    known[tag.Key] = tag;
            }
            foreach (var wp in scope)
            {
                if (wp.ProjectJsonPath is not { Length: > 0 } path) continue;
                foreach (var tag in index.GetTags(path))
                {
                    if (tag.Key.Kind != FacetKind.Scenery || tag.Key.Id.Length == 0) continue;
                    known.TryAdd(tag.Key, tag);
                    counts[tag.Key] = counts.GetValueOrDefault(tag.Key) + 1;
                }
            }
        }

        return known.Values
            .Select(tag => new TagOrganizerValue(
                TagOrganizerDimension.Scenery,
                tag.Key.Id,
                tag.Name,
                FacetKey: tag.Key,
                Count: counts.GetValueOrDefault(tag.Key)))
            .OrderByDescending(v => v.Count)
            .ThenBy(v => v.Label, StringComparer.CurrentCulture)
            .ToArray();
    }

    internal TagOrganizerValue[] GetOrganizerObjectElementCandidates(IReadOnlyList<WallpaperInfo> scope)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        if (_classificationIndex is { } index)
        {
            foreach (var wp in scope)
            {
                if (wp.ProjectJsonPath is not { Length: > 0 } path) continue;
                foreach (var tag in index.GetTags(path))
                {
                    if (tag.Key.Kind != FacetKind.ObjectElement || tag.Key.Id.Length == 0) continue;
                    counts[tag.Key.Id] = counts.GetValueOrDefault(tag.Key.Id) + 1;
                }
            }
        }

        return ObjectElementTaxonomy.Objects
            .Select(def => new TagOrganizerValue(
                TagOrganizerDimension.ObjectElement,
                def.Id,
                UiText.Get(def.Name),
                FacetKey: new FacetKey(FacetKind.ObjectElement, def.Id),
                Count: counts.GetValueOrDefault(def.Id)))
            .OrderByDescending(v => v.Count)
            .ThenBy(v => v.Label, StringComparer.CurrentCulture)
            .ToArray();
    }

    internal TagOrganizerValue[] GetOrganizerWorkCharacterCandidates(IReadOnlyList<WallpaperInfo> scope)
    {
        if (_classificationIndex is not { } index) return [];
        var counts = new Dictionary<FacetKey, int>();
        foreach (var wp in scope)
        {
            if (wp.ProjectJsonPath is not { Length: > 0 } path) continue;
            foreach (var tag in index.GetTags(path))
            {
                if (tag.Key.Kind is FacetKind.Character or FacetKind.Work && tag.Key.Id.Length > 0)
                    counts[tag.Key] = counts.GetValueOrDefault(tag.Key) + 1;
            }
        }

        var result = new List<TagOrganizerValue>();
        foreach (var tag in index.EditableTags())
        {
            if (tag.Key.Kind == FacetKind.Character)
            {
                var parent = WallpaperTagOverrides.ParentWork(tag.Key);
                string label = tag.Name;
                result.Add(new TagOrganizerValue(
                    TagOrganizerDimension.WorkCharacter,
                    $"char:{tag.Key.Id}",
                    label,
                    FacetKey: tag.Key,
                    ParentWorkKey: parent,
                    Count: counts.GetValueOrDefault(tag.Key)));
            }
            else if (tag.Key.Kind == FacetKind.Work)
            {
                result.Add(new TagOrganizerValue(
                    TagOrganizerDimension.WorkCharacter,
                    $"work:{tag.Key.Id}",
                    tag.Name,
                    FacetKey: tag.Key,
                    Count: counts.GetValueOrDefault(tag.Key)));
            }
        }
        return result
            .OrderByDescending(v => v.Count)
            .ThenBy(v => v.Label, StringComparer.CurrentCulture)
            .ToArray();
    }

    internal TagOrganizerValue[] GetOrganizerCustomTagCandidates(IReadOnlyList<WallpaperInfo> scope)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        if (_classificationIndex is { } index)
        {
            foreach (var tag in index.EditableTags())
            {
                if (tag.Key.Kind != FacetKind.Custom || tag.Key.Id.Length == 0) continue;
                string normId = TagOrganizerTaxonomy.CustomTagId(tag.Key.Id);
                if (normId.Length > 0) labels.TryAdd(normId, tag.Name);
            }
            foreach (var wp in scope)
            {
                if (wp.ProjectJsonPath is not { Length: > 0 } path) continue;
                foreach (var tag in index.GetTags(path))
                {
                    if (tag.Key.Kind != FacetKind.Custom || tag.Key.Id.Length == 0) continue;
                    string normId = TagOrganizerTaxonomy.CustomTagId(tag.Key.Id);
                    if (normId.Length == 0) continue;
                    labels.TryAdd(normId, tag.Name);
                    counts[normId] = counts.GetValueOrDefault(normId) + 1;
                }
            }
        }

        foreach (var group in TagOrganizerTaxonomy.StandardCustomTagGroups)
        {
            foreach (string std in group.Tags)
            {
                string normId = TagOrganizerTaxonomy.CustomTagId(std);
                if (normId.Length > 0) labels.TryAdd(normId, std);
            }
        }

        return labels
            .Select(pair => new TagOrganizerValue(
                TagOrganizerDimension.CustomTag,
                pair.Key,
                pair.Value,
                FacetKey: new FacetKey(FacetKind.Custom, pair.Key),
                Count: counts.GetValueOrDefault(pair.Key)))
            .OrderByDescending(v => v.Count)
            .ThenBy(v => v.Label, StringComparer.CurrentCulture)
            .ToArray();
    }

    /// <summary>
    /// Manual wallpaper sets only — smart filter sets cannot accept manual membership and are excluded.
    /// </summary>
    internal TagOrganizerValue[] GetOrganizerManualSetCandidates()
    {
        var store = GetWallpaperSetsStore();
        return store.ManualFolders
            .OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(f =>
            {
                string label = f.ParentId is { } pid && store.Find(pid) is { } parent
                    ? $"{parent.Name} › {f.Name}"
                    : f.Name;
                return new TagOrganizerValue(
                    TagOrganizerDimension.WallpaperSet,
                    $"set:{f.Id:N}",
                    label,
                    SetId: f.Id,
                    Count: f.Wallpapers.Length);
            })
            .ToArray();
    }

    internal int ApplyOrganizerStyleScale(
        IReadOnlyList<WallpaperInfo> targets,
        string styleId,
        bool add,
        bool recordUndo = true,
        bool refreshFilter = false)
    {
        if (targets.Count == 0 || string.IsNullOrWhiteSpace(styleId)) return 0;
        string canonical = VisualStyleTaxonomy.CanonicalId(FacetKind.StyleScale, styleId);
        var previousSnapshot = new List<KeyValuePair<string, VisualStyleEntry?>>(targets.Count);
        var patches = new List<KeyValuePair<string, ItemVisualPatch>>(targets.Count);
        var touched = new List<(WallpaperInfo Wallpaper, string Key)>(targets.Count);

        foreach (var wp in targets)
        {
            if (VisualStyleIndex.KeyOf(wp) is not { Length: > 0 } key) continue;
            bool existed = _visualStyleIndex.TryGet(key, out var existing);
            var current = existing?.StyleScales ?? [];
            string[] next;
            if (add)
            {
                if (canonical == VisualStyleTaxonomy.UnclassifiedId)
                    next = [VisualStyleTaxonomy.UnclassifiedId];
                else
                {
                    next = current
                        .Where(s => !string.Equals(s, VisualStyleTaxonomy.UnclassifiedId, StringComparison.OrdinalIgnoreCase))
                        .Append(canonical)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                }
                if (existed && existing is not null && existing.IsLocked(VisualStyleFieldLock.StyleScales) && current.SequenceEqual(next, StringComparer.OrdinalIgnoreCase))
                    continue;
            }
            else
            {
                if (!current.Contains(canonical, StringComparer.OrdinalIgnoreCase))
                    continue;
                next = current.Where(s => !string.Equals(s, canonical, StringComparison.OrdinalIgnoreCase)).ToArray();
            }

            previousSnapshot.Add(new KeyValuePair<string, VisualStyleEntry?>(key, existed ? existing : null));
            patches.Add(new KeyValuePair<string, ItemVisualPatch>(key, new ItemVisualPatch(StyleScales: next, Lock: true)));
            touched.Add((wp, key));
        }

        if (patches.Count == 0) return 0;
        _visualStyleIndex.ApplyVisualOverrides(patches, save: true);
        SyncVisualStyleTagsInIndex(touched);
        if (refreshFilter) FilterWallpapers(forceNotify: true);

        if (recordUndo)
        {
            var capturedPrev = previousSnapshot.ToArray();
            var capturedTouched = touched.ToArray();
            string label = VisualStyleTaxonomy.DisplayName(FacetKind.StyleScale, canonical);
            string desc = add
                ? UiText.Format($"设置画风「{label}」（{capturedTouched.Length:N0} 张）")
                : UiText.Format($"移除画风「{label}」（{capturedTouched.Length:N0} 张）");
            UndoManager.Push(desc, () =>
            {
                _visualStyleIndex.RestoreEntries(capturedPrev, save: true);
                SyncVisualStyleTagsInIndex(capturedTouched);
                FilterWallpapers(forceNotify: true);
            });
        }
        return patches.Count;
    }

    private void SyncVisualStyleTagsInIndex(IEnumerable<(WallpaperInfo Wallpaper, string Key)> touched)
    {
        if (_classificationIndex is not { } index) return;
        foreach (var (wp, key) in touched)
        {
            if (wp.ProjectJsonPath is not { Length: > 0 } path) continue;
            bool hasEntry = _visualStyleIndex.TryGet(key, out var entry);
            index.UpdateVisualStyleTags(path, hasEntry ? entry : null);
        }
    }

    internal int ApplyOrganizerTagMutation(
        IReadOnlyList<WallpaperInfo> targets,
        TagOrganizerValue value,
        bool add,
        bool recordUndo = true,
        bool refreshFilter = false)
    {
        if (!_tagOverridesReadable)
            throw new InvalidDataException(UiText.Get("无法读取手动标签文件。"));
        if (!CanEditWallpaperTags || _classificationIndex is not { } index || targets.Count == 0 || value.FacetKey is not { } fk)
            return 0;

        var tagsToAdd = new List<ClassificationTag>(2);
        if (add)
        {
            var editable = index.EditableTags().ToDictionary(t => t.Key);
            var primary = editable.GetValueOrDefault(fk) ?? new ClassificationTag(fk, value.Label, "手动添加");
            tagsToAdd.Add(primary);
            if (fk.Kind == FacetKind.Character && WallpaperTagOverrides.ParentWork(fk) is { } parentWork)
            {
                if (editable.TryGetValue(parentWork, out var parentTag))
                    tagsToAdd.Add(parentTag);
                else
                    tagsToAdd.Add(new ClassificationTag(parentWork, parentWork.Id, "手动添加"));
            }
        }

        var changes = new Dictionary<string, WallpaperTagOverrides>(StringComparer.OrdinalIgnoreCase);
        var effectiveBuffer = new List<ClassificationTag>(16);
        var nextBuffer = new List<ClassificationTag>(18);
        foreach (var wp in targets)
        {
            if (ClassificationFolderCover.IdentityOf(wp) is not { } identity || wp.ProjectJsonPath is not { } path)
                continue;
            effectiveBuffer.Clear();
            foreach (var tag in index.GetTags(path))
                effectiveBuffer.Add(tag);
            if (add)
            {
                bool allPresent = true;
                for (int i = 0; i < tagsToAdd.Count; i++)
                {
                    var key = tagsToAdd[i].Key;
                    bool found = false;
                    for (int j = 0; j < effectiveBuffer.Count; j++)
                    {
                        if (effectiveBuffer[j].Key == key)
                        {
                            found = true;
                            break;
                        }
                    }
                    if (!found)
                    {
                        allPresent = false;
                        break;
                    }
                }
                if (allPresent) continue;

                nextBuffer.Clear();
                nextBuffer.AddRange(effectiveBuffer);
                nextBuffer.AddRange(tagsToAdd);
                changes[identity] = WallpaperTagOverrides.FromSelection(
                    index.GetAutomaticTags(path),
                    _wallpaperTagOverrides.GetValueOrDefault(identity),
                    nextBuffer);
            }
            else
            {
                nextBuffer.Clear();
                for (int j = 0; j < effectiveBuffer.Count; j++)
                {
                    var tag = effectiveBuffer[j];
                    if (tag.Key != fk
                        && !(tag.Key.Kind == FacetKind.Character && WallpaperTagOverrides.ParentWork(tag.Key) == fk))
                    {
                        nextBuffer.Add(tag);
                    }
                }
                if (nextBuffer.Count == effectiveBuffer.Count) continue;
                changes[identity] = WallpaperTagOverrides.FromSelection(
                    index.GetAutomaticTags(path),
                    _wallpaperTagOverrides.GetValueOrDefault(identity),
                    nextBuffer);
            }
        }

        if (changes.Count == 0) return 0;
        string? undoDesc = recordUndo
            ? (add
                ? UiText.Format($"添加标签「{value.Label}」（{changes.Count:N0} 张）")
                : UiText.Format($"移除标签「{value.Label}」（{changes.Count:N0} 张）"))
            : null;
        SaveWallpaperTagChanges(index, changes, undoDesc);
        if (refreshFilter) FilterWallpapers(forceNotify: true);
        return changes.Count;
    }

    internal int ApplyOrganizerWallpaperSetMutation(
        IReadOnlyList<WallpaperInfo> targets,
        Guid setId,
        string setLabel,
        bool add,
        bool recordUndo = true)
    {
        if (targets.Count == 0) return 0;
        var store = GetWallpaperSetsStore();
        var folder = store.Find(setId);
        if (folder is null || folder.Kind != WallpaperSetKind.Manual) return 0;

        var existingKeys = folder.Wallpapers.Select(w => w.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (add)
        {
            var toAdd = targets
                .Select(w => (Key: ClassificationFolderCover.IdentityOf(w), Title: w.DisplayName))
                .Where(x => !string.IsNullOrWhiteSpace(x.Key) && !existingKeys.Contains(x.Key!))
                .DistinctBy(x => x.Key!, StringComparer.OrdinalIgnoreCase)
                .Select(x => new WallpaperSetItem(x.Key!, x.Title))
                .ToArray();
            if (toAdd.Length == 0) return 0;
            int added = store.AddWallpapers(setId, toAdd);
            if (added > 0 && recordUndo)
            {
                var keysToUndo = toAdd.Select(x => x.Key).ToArray();
                UndoManager.Push(
                    UiText.Format($"加入壁纸集「{setLabel}」（{added:N0} 张）"),
                    () => GetWallpaperSetsStore().RemoveWallpapers(setId, keysToUndo),
                    UndoEffects.WallpaperSets);
            }
            return added;
        }
        else
        {
            var toRemove = targets
                .Select(w => (Key: ClassificationFolderCover.IdentityOf(w), Title: w.DisplayName))
                .Where(x => !string.IsNullOrWhiteSpace(x.Key) && existingKeys.Contains(x.Key!))
                .DistinctBy(x => x.Key!, StringComparer.OrdinalIgnoreCase)
                .Select(x => new WallpaperSetItem(x.Key!, x.Title))
                .ToArray();
            if (toRemove.Length == 0) return 0;
            int removed = store.RemoveWallpapers(setId, toRemove.Select(x => x.Key));
            if (removed > 0 && recordUndo)
            {
                var restoreItems = toRemove;
                UndoManager.Push(
                    UiText.Format($"移出壁纸集「{setLabel}」（{removed:N0} 张）"),
                    () => GetWallpaperSetsStore().AddWallpapers(setId, restoreItems),
                    UndoEffects.WallpaperSets);
            }
            return removed;
        }
    }
}
