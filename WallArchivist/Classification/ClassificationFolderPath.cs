using WallArchivist.Services;

namespace WallArchivist.Classification;

internal sealed class ClassificationFolderPath
{
    internal static readonly FacetKind[] RegularDimensions =
    [
        FacetKind.Work,
        FacetKind.Character,
        FacetKind.Author,
        FacetKind.Type,
        FacetKind.Scenery,
        FacetKind.WorkshopTag,
        FacetKind.Preference,
        FacetKind.TitleKeyword,
        FacetKind.Custom,
        FacetKind.Rating
    ];

    internal static readonly FacetKind[] VisualDimensions =
    [
        FacetKind.ColorTone,
        FacetKind.Brightness,
        FacetKind.Complexity,
        FacetKind.StyleScale,
        FacetKind.ObjectElement
    ];

    internal static bool IsActiveFacetKind(FacetKind kind) => Enum.IsDefined(kind) && kind != FacetKind.Mood;

    private readonly List<FacetOption> _folders = [];
    private readonly Dictionary<int, FacetKind> _groupingByDepth = [];

    public IReadOnlyList<FacetOption> Folders => _folders;
    public IReadOnlyDictionary<int, FacetKind> Groupings => _groupingByDepth;
    public int Depth => _folders.Count;
    public FacetKey[] Filters => _folders.Select(folder => folder.Key).ToArray();

    public FacetKind? Grouping => _groupingByDepth.TryGetValue(Depth, out var kind) && CanGroupBy(kind) ? kind
        : Depth == 0 ? FacetKind.Work
        : _folders[^1].Key.Kind == FacetKind.Work && CanGroupBy(FacetKind.Character) ? FacetKind.Character
        : null;

    public bool CanGroupBy(FacetKind kind) => IsActiveFacetKind(kind) && _folders.All(folder => folder.Key.Kind != kind);

    public bool TrySetGrouping(FacetKind kind)
    {
        if (!CanGroupBy(kind)) return false;
        _groupingByDepth[Depth] = kind;
        return true;
    }

    public void RestoreGroupings(IReadOnlyDictionary<int, FacetKind> groupings)
    {
        _groupingByDepth.Clear();
        foreach (var (depth, kind) in groupings) _groupingByDepth[depth] = kind;
    }

    public void ResetGroupingsForStandardHierarchy(FacetKind depth0, FacetKind? depth1 = null)
    {
        _groupingByDepth.Clear();
        if (IsActiveFacetKind(depth0))
            _groupingByDepth[0] = depth0;
        if (depth1 is { } d1 && IsActiveFacetKind(d1))
            _groupingByDepth[1] = d1;
    }

    public bool TryOpen(FacetOption folder)
    {
        if (folder.Count < 2 || folder.Key.Kind != Grouping) return false;
        _folders.Add(folder);
        return true;
    }

    public void RestoreFolders(IEnumerable<SavedGalleryFolder> folders)
    {
        _folders.Clear();
        foreach (var folder in folders)
        {
            if (!CanGroupBy(folder.Key.Kind)) break;
            _folders.Add(new(folder.Key, folder.Name, 0));
        }
    }

    public void GoTo(int depth) => _folders.RemoveRange(depth, Depth - depth);
}

internal sealed class ClassificationFolderContents
{
    private readonly HashSet<FacetKey> _flattened = [];

    public ClassificationFolderContents(IReadOnlyList<FacetOption> options,
        IReadOnlyList<WallpaperInfo>? parentScope = null,
        Func<WallpaperInfo, IReadOnlySet<FacetKey>, bool>? isInFolder = null)
    {
        var folders = options.Where(option => option.Count > 1).ToArray();
        if (parentScope is not null && isInFolder is not null)
        {
            _flattened.UnionWith(folders.Where(folder => folder.Count == parentScope.Count).Select(folder => folder.Key));
            foreach (var sameCount in folders.Where(folder => folder.Count < parentScope.Count)
                .GroupBy(folder => folder.Count).Where(group => group.Skip(1).Any()))
            {
                foreach (var sameMembers in sameCount.GroupBy(folder => MemberSignature(folder, parentScope, isInFolder))
                    .Where(group => group.Skip(1).Any()))
                    _flattened.UnionWith(sameMembers.Select(folder => folder.Key));
            }
        }

        Folders = folders.Where(folder => !_flattened.Contains(folder.Key)).ToArray();
        Singles = options.Where(option => option.Count == 1 && option.CoverWallpaperKey is not null)
            .GroupBy(option => option.CoverWallpaperKey!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
    }

    public FacetOption[] Folders { get; }
    public IReadOnlyDictionary<string, FacetOption[]> Singles { get; }
    public bool HasFlattenedFolders => _flattened.Count > 0;

    private static string MemberSignature(FacetOption folder, IReadOnlyList<WallpaperInfo> scope,
        Func<WallpaperInfo, IReadOnlySet<FacetKey>, bool> isInFolder)
    {
        var key = new HashSet<FacetKey> { folder.Key };
        var members = Enumerable.Range(0, scope.Count).Where(index => isInFolder(scope[index], key));
        return string.Join(',', members);
    }

    public IEnumerable<(WallpaperInfo Wallpaper, FacetOption[]? SingleCategories)> DirectWallpapers(
        IEnumerable<WallpaperInfo> wallpapers, bool includeUngrouped,
        Func<WallpaperInfo, IReadOnlySet<FacetKey>, bool> isInFolder)
    {
        var folderKeys = Folders.Select(folder => folder.Key).ToHashSet();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var wallpaper in wallpapers)
        {
            var path = wallpaper.ProjectJsonPath;
            if (path is not null && !seen.Add(path)) continue;
            if (path is not null && Singles.TryGetValue(path, out var categories))
                yield return (wallpaper, categories);
            else if ((includeUngrouped || HasFlattenedFolders && isInFolder(wallpaper, _flattened))
                && (folderKeys.Count == 0 || !isInFolder(wallpaper, folderKeys)))
                yield return (wallpaper, null);
        }
    }
}

internal sealed record HiddenClassificationFolder(FacetKey Key, string Name);

internal sealed record ClassificationFolderCover(FacetKey[] Path, string WallpaperIdentity)
{
    public bool IsChildOf(IReadOnlyList<FacetKey> parent) =>
        Path.Length == parent.Count + 1 && Path.Take(parent.Count).SequenceEqual(parent);

    public static string? IdentityOf(WallpaperInfo wallpaper) => wallpaper.WorkshopId is { } id
        ? $"workshop:{id}" : wallpaper.ProjectJsonPath;

    public static int PriorityOf(WallpaperInfo wallpaper, string? preferredIdentity = null)
    {
        if (string.IsNullOrEmpty(wallpaper.PreviewPath)) return int.MaxValue;
        if (preferredIdentity is not null && string.Equals(IdentityOf(wallpaper), preferredIdentity, StringComparison.OrdinalIgnoreCase))
            return -1;
        return wallpaper.EffectiveArchiveRating switch
        {
            ArchiveRating.Safe => 0,
            ArchiveRating.Mild => 1,
            ArchiveRating.Nsfw => 3,
            ArchiveRating.Adult => 4,
            _ => 2
        };
    }
}

internal sealed record ClassificationDirectorySettings(Dictionary<int, FacetKind> Groupings,
    HiddenClassificationFolder[] HiddenFolders, ClassificationFolderCover[] Covers)
{
    public const string GenericTopicWorkIdPrefix = "topic-";

    public GallerySortRule[] SortRules { get; set; } = [];
    public SavedGalleryView[] SavedViews { get; set; } = [];
    public SceneryShortcut? SceneryShortcut { get; set; }
    public WallpaperDisplayPrefixSettings DisplayPrefixes { get; set; } = WallpaperDisplayPrefixSettings.Default;
    public bool ShowTopicWorksInWorkView { get; set; } = true;

    public static bool IsGenericTopicWorkId(string? id) =>
        !string.IsNullOrEmpty(id) && id.StartsWith(GenericTopicWorkIdPrefix, StringComparison.OrdinalIgnoreCase);

    public static bool IsGenericTopicWork(FacetKey key) =>
        key.Kind == FacetKind.Work && IsGenericTopicWorkId(key.Id);

    public static int WorkFolderSortBucket(FacetKey? folderKey) =>
        folderKey is null ? 2 : IsGenericTopicWork(folderKey.Value) ? 1 : 0;

    public static IReadOnlyList<FacetOption> ApplyTopicWorkView(
        IReadOnlyList<FacetOption> options, FacetKind kind, bool showTopicWorks)
    {
        if (kind != FacetKind.Work || options.Count == 0) return options;
        if (!showTopicWorks)
            return options.Where(option => !IsGenericTopicWork(option.Key)).ToArray();
        return options.Any(option => IsGenericTopicWork(option.Key))
            ? options.OrderBy(option => IsGenericTopicWork(option.Key)).ToArray()
            : options;
    }

    public string? CoverFor(IReadOnlyList<FacetKey> path) =>
        Covers.LastOrDefault(cover => cover.Path.SequenceEqual(path))?.WallpaperIdentity;

    public ClassificationDirectorySettings WithCover(FacetKey[] path, string? identity)
    {
        var remaining = Covers.Where(cover => !cover.Path.SequenceEqual(path));
        return this with { Covers = identity is null ? remaining.ToArray() : [.. remaining, new(path, identity)] };
    }

    public (ClassificationDirectorySettings Settings, int RemovedCount) WithCoversCleared(IEnumerable<FacetKey[]> paths)
    {
        var (updated, removed) = ClearCoversWithSnapshot(paths);
        return (updated, removed.Length);
    }

    public (ClassificationDirectorySettings Settings, ClassificationFolderCover[] Removed) ClearCoversWithSnapshot(IEnumerable<FacetKey[]> paths)
    {
        var targets = paths.Where(static path => path is { Length: > 0 }).ToArray();
        if (targets.Length == 0 || Covers.Length == 0)
            return (this, []);

        var remaining = new List<ClassificationFolderCover>(Covers.Length);
        var removed = new List<ClassificationFolderCover>();
        foreach (var cover in Covers)
        {
            if (targets.Any(target => cover.Path.SequenceEqual(target)))
                removed.Add(new ClassificationFolderCover(cover.Path.ToArray(), cover.WallpaperIdentity));
            else
                remaining.Add(cover);
        }

        return removed.Count == 0
            ? (this, [])
            : (this with { Covers = remaining.ToArray() }, removed.ToArray());
    }

    public ClassificationDirectorySettings WithCoversRestored(IEnumerable<ClassificationFolderCover> restored)
    {
        var entries = restored
            .Where(static cover => cover.Path is { Length: > 0 } && !string.IsNullOrEmpty(cover.WallpaperIdentity))
            .Select(static cover => new ClassificationFolderCover(cover.Path.ToArray(), cover.WallpaperIdentity))
            .ToArray();
        if (entries.Length == 0)
            return this;

        var remaining = Covers
            .Where(existing => !entries.Any(entry => existing.Path.SequenceEqual(entry.Path)))
            .ToList();
        foreach (var entry in entries)
        {
            int existingIdx = remaining.FindIndex(item => item.Path.SequenceEqual(entry.Path));
            if (existingIdx >= 0) remaining[existingIdx] = entry;
            else remaining.Add(entry);
        }
        return this with { Covers = remaining.ToArray() };
    }

    public (ClassificationFolderCover[] Covers, bool Changed) WithMergedCategoryCovers(FacetKey source, FacetKey target)
    {
        if (Covers.Length == 0 || source == target)
            return (Covers, false);

        bool touchesWorkChildren = source.Kind == FacetKind.Work && target.Kind == FacetKind.Work;

        bool IsAffected(FacetKey key) =>
            key == source || (touchesWorkChildren && key.Kind == FacetKind.Character && WallpaperTagOverrides.ParentWork(key) == source);

        FacetKey MapKey(FacetKey key)
        {
            if (key == source) return target;
            if (touchesWorkChildren && key.Kind == FacetKind.Character && WallpaperTagOverrides.ParentWork(key) == source)
            {
                int slash = key.Id.IndexOf('/');
                string charSuffix = slash >= 0 ? key.Id[(slash + 1)..] : key.Id;
                return new FacetKey(FacetKind.Character, $"{target.Id}/{charSuffix}");
            }
            return key;
        }

        var result = new List<ClassificationFolderCover>(Covers.Length);
        var affected = new List<ClassificationFolderCover>();
        foreach (var cover in Covers)
        {
            if (cover.Path.Any(IsAffected))
                affected.Add(cover);
            else
                result.Add(cover);
        }

        if (affected.Count == 0)
            return (Covers, false);

        // Existing target covers always take precedence over migrated source covers.
        foreach (var cover in affected)
        {
            var mappedPath = new List<FacetKey>(cover.Path.Length);
            bool duplicateDimension = false;
            foreach (var segment in cover.Path)
            {
                var mapped = MapKey(segment);
                if (mappedPath.Contains(mapped))
                {
                    duplicateDimension = true;
                    break;
                }
                mappedPath.Add(mapped);
            }
            if (duplicateDimension) continue;
            var candidate = mappedPath.ToArray();
            if (!result.Any(existing => existing.Path.SequenceEqual(candidate)))
                result.Add(new ClassificationFolderCover(candidate, cover.WallpaperIdentity));
        }

        return (result.ToArray(), true);
    }
}
