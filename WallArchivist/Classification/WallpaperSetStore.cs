using WallArchivist.Services;
using System.IO;
using System.Text;
using System.Text.Json;

namespace WallArchivist.Classification;

internal sealed record WallpaperSetItem(string Key, string Title);

internal sealed record WallpaperSetFolder(
    Guid Id,
    Guid? ParentId,
    string Name,
    WallpaperSetItem[] Wallpapers,
    WallpaperSetKind Kind = WallpaperSetKind.Manual,
    bool Pinned = false,
    SmartSetQuery? SmartQuery = null);

internal sealed record WallpaperSetImport(string Name, WallpaperSetItem[] Wallpapers, WallpaperSetImport[] Children);

internal sealed class WallpaperSetStore(string directory)
{
    internal const string FileName = "wallpaper-sets.json";
    internal const int CurrentVersion = 2;

    internal sealed record Document(
        int Version,
        WallpaperSetFolder[] Folders,
        bool SavedViewsMigrated = false);

    private sealed class ParentNameComparer : IEqualityComparer<(Guid? ParentId, string Name)>
    {
        public static readonly ParentNameComparer Instance = new();
        public bool Equals((Guid? ParentId, string Name) x, (Guid? ParentId, string Name) y) =>
            x.ParentId == y.ParentId && StringComparer.OrdinalIgnoreCase.Equals(x.Name, y.Name);
        public int GetHashCode((Guid? ParentId, string Name) obj) =>
            HashCode.Combine(obj.ParentId, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name));
    }

    private static readonly StringComparer NameComparer = StringComparer.OrdinalIgnoreCase;
    private readonly string _path = Path.Combine(directory, FileName);
    private Dictionary<Guid, WallpaperSetFolder> _folders = [];
    private bool _savedViewsMigrated;

    public IReadOnlyCollection<WallpaperSetFolder> AllFolders => _folders.Values;
    public bool SavedViewsMigrated => _savedViewsMigrated;
    public IEnumerable<WallpaperSetFolder> ManualFolders => _folders.Values.Where(folder => folder.Kind == WallpaperSetKind.Manual);
    public IEnumerable<WallpaperSetFolder> SmartSets => _folders.Values.Where(folder => folder.Kind == WallpaperSetKind.SmartFilter);
    public IEnumerable<WallpaperSetFolder> PinnedEntries =>
        _folders.Values.Where(folder => folder.ParentId is null && folder.Pinned)
            .OrderBy(folder => folder.Name, NameComparer);

    public WallpaperSetFolder[] OrderedUnifiedEntries()
    {
        var roots = _folders.Values.Where(folder => folder.ParentId is null).ToArray();
        var pinned = roots.Where(f => f.Pinned).OrderBy(f => f.Name, NameComparer);
        var manual = roots.Where(f => !f.Pinned && f.Kind == WallpaperSetKind.Manual).OrderBy(f => f.Name, NameComparer);
        var smart = roots.Where(f => !f.Pinned && f.Kind == WallpaperSetKind.SmartFilter).OrderBy(f => f.Name, NameComparer);
        return pinned.Concat(manual).Concat(smart).ToArray();
    }

    public void Load()
    {
        string backupPath = _path + ".previous";
        ReadOnlySpan<string> candidates = [_path, backupPath];
        for (int i = 0; i < candidates.Length; i++)
        {
            string candidate = candidates[i];
            try
            {
                using var fs = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (fs.Length == 0)
                    throw new InvalidDataException(UiText.Get("壁纸集文件为空。"));
                var (folders, migrated) = ParseAndValidate(fs);
                _folders = folders;
                _savedViewsMigrated = migrated;
                if (i == 1)
                    System.Diagnostics.Debug.WriteLine($"Recovered wallpaper sets {_path} from .previous backup.");
                return;
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                continue;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                System.Diagnostics.Debug.WriteLine($"Could not read wallpaper sets {candidate}: {error.Message}");
            }
        }

        _folders = [];
        _savedViewsMigrated = false;
    }

    internal string SnapshotJson() =>
        JsonSerializer.Serialize(new Document(CurrentVersion, _folders.Values.ToArray(), _savedViewsMigrated), ClassificationJsonContext.WebIndented.Document);

    internal void RestoreFromJson(string json)
    {
        var (folders, migrated) = ParseAndValidate(json);
        bool prevMigrated = _savedViewsMigrated;
        _savedViewsMigrated = migrated;
        try
        {
            Save(folders);
        }
        catch
        {
            _savedViewsMigrated = prevMigrated;
            throw;
        }
    }

    private static (Dictionary<Guid, WallpaperSetFolder> Folders, bool SavedViewsMigrated) ParseAndValidate(Stream utf8Stream)
    {
        Document document;
        try
        {
            document = JsonSerializer.Deserialize(utf8Stream, ClassificationJsonContext.WebIndented.Document)
                ?? throw new InvalidDataException(UiText.Get("壁纸集文件为空。"));
        }
        catch (JsonException error)
        {
            throw new InvalidDataException(UiText.Get("壁纸集文件的格式无法读取。"), error);
        }
        return ValidateDocument(document);
    }

    private static (Dictionary<Guid, WallpaperSetFolder> Folders, bool SavedViewsMigrated) ParseAndValidate(string json)
    {
        Document document;
        try
        {
            document = JsonSerializer.Deserialize(json, ClassificationJsonContext.WebIndented.Document)
                ?? throw new InvalidDataException(UiText.Get("壁纸集文件为空。"));
        }
        catch (JsonException error)
        {
            throw new InvalidDataException(UiText.Get("壁纸集文件的格式无法读取。"), error);
        }
        return ValidateDocument(document);
    }

    private static (Dictionary<Guid, WallpaperSetFolder> Folders, bool SavedViewsMigrated) ValidateDocument(Document document)
    {

        if (document.Version is not (1 or CurrentVersion) || document.Folders is null)
            throw new InvalidDataException(UiText.Get("壁纸集文件的格式无法读取。"));

        bool isV1 = document.Version == 1;
        var folders = new Dictionary<Guid, WallpaperSetFolder>();
        foreach (var rawFolder in document.Folders)
        {
            if (rawFolder is null || rawFolder.Id == Guid.Empty || string.IsNullOrWhiteSpace(rawFolder.Name) ||
                rawFolder.Wallpapers is null)
                throw new InvalidDataException(UiText.Get("壁纸集文件包含无效的文件夹或壁纸。"));

            var kind = isV1 ? WallpaperSetKind.Manual : rawFolder.Kind;
            if (!Enum.IsDefined(kind))
                throw new InvalidDataException(UiText.Get("壁纸集文件包含无效的文件夹或壁纸。"));

            if (kind == WallpaperSetKind.SmartFilter)
            {
                if (rawFolder.ParentId is not null || rawFolder.SmartQuery is null)
                    throw new InvalidDataException(UiText.Get("壁纸集文件包含无效的文件夹或壁纸。"));
                var normalizedSmart = rawFolder with
                {
                    Name = rawFolder.Name.Trim(),
                    Wallpapers = [],
                    Kind = WallpaperSetKind.SmartFilter,
                    SmartQuery = SmartSetQuery.Normalize(rawFolder.SmartQuery)
                };
                if (!folders.TryAdd(normalizedSmart.Id, normalizedSmart))
                    throw new InvalidDataException(UiText.Get("壁纸集文件包含无效的文件夹或壁纸。"));
            }
            else
            {
                if (rawFolder.Wallpapers.Any(item => item is null || string.IsNullOrWhiteSpace(item.Key) || item.Title is null) ||
                    rawFolder.Wallpapers.Select(item => item.Key).Distinct(NameComparer).Count() != rawFolder.Wallpapers.Length)
                    throw new InvalidDataException(UiText.Get("壁纸集文件包含无效的文件夹或壁纸。"));
                var normalizedManual = rawFolder with
                {
                    Name = rawFolder.Name.Trim(),
                    Kind = WallpaperSetKind.Manual,
                    Pinned = !isV1 && rawFolder.ParentId is null && rawFolder.Pinned,
                    SmartQuery = null
                };
                if (!folders.TryAdd(normalizedManual.Id, normalizedManual))
                    throw new InvalidDataException(UiText.Get("壁纸集文件包含无效的文件夹或壁纸。"));
            }
        }

        foreach (var siblings in folders.Values.GroupBy(folder => folder.ParentId))
        {
            if (siblings.Select(folder => folder.Name).Distinct(NameComparer).Count() != siblings.Count())
                throw new InvalidDataException(UiText.Get("同一层级有重名的壁纸集或文件夹。"));
        }

        foreach (var folder in folders.Values)
        {
            var identity = folder.Id;
            int depth = 0;
            while (folders.TryGetValue(identity, out var node) && node.ParentId is { } parent)
            {
                if (++depth == folders.Count || !folders.TryGetValue(parent, out var parentNode)
                    || parentNode.Kind != WallpaperSetKind.Manual)
                    throw new InvalidDataException(UiText.Get("壁纸集的文件夹层级有误。"));
                identity = parent;
            }
        }

        return (folders, !isV1 && document.SavedViewsMigrated);
    }

    public int MigrateSavedViews(IEnumerable<SavedGalleryView>? legacyViews)
    {
        if (_savedViewsMigrated) return 0;

        var candidates = (legacyViews ?? [])
            .OfType<SavedGalleryView>()
            .Where(view => !string.IsNullOrWhiteSpace(view.Name) && view.Name.Trim().Length <= SmartSetQuery.MaxNameLength)
            .DistinctBy(view => view.Name.Trim(), NameComparer)
            .ToArray();

        if (candidates.Length == 0)
        {
            _savedViewsMigrated = true;
            return 0;
        }

        var updated = CopyFolders();
        var rootNames = updated.Values.Where(f => f.ParentId is null).Select(f => f.Name).ToHashSet(NameComparer);
        int migrated = 0;

        foreach (var view in candidates)
        {
            var query = SmartSetQuery.FromSavedView(view);
            string name = SmartSetQuery.DeduplicateName(view.Name, n => rootNames.Contains(n));
            rootNames.Add(name);
            var smart = new WallpaperSetFolder(
                Guid.NewGuid(),
                null,
                name,
                [],
                WallpaperSetKind.SmartFilter,
                view.Pinned,
                query);
            updated.Add(smart.Id, smart);
            migrated++;
        }

        _savedViewsMigrated = true;
        Save(updated);
        return migrated;
    }

    public WallpaperSetFolder Get(Guid id) => _folders.TryGetValue(id, out var folder)
        ? folder : throw new InvalidOperationException(UiText.Get("这个文件夹已不存在。"));

    public WallpaperSetFolder? Find(Guid id) => _folders.GetValueOrDefault(id);

    internal Guid? ResolveDirectory(Guid? folderId) =>
        folderId is { } id && Find(id) is { Kind: WallpaperSetKind.Manual } ? id : null;

    /// <summary>Returns Manual child folders only (excluding SmartFilter root entries).</summary>
    public IEnumerable<WallpaperSetFolder> Children(Guid? parentId) =>
        _folders.Values.Where(folder => folder.ParentId == parentId && folder.Kind == WallpaperSetKind.Manual);

    public IEnumerable<WallpaperSetItem> WallpapersIn(IEnumerable<Guid> folderIds)
    {
        var children = _folders.Values
            .Where(folder => folder.Kind == WallpaperSetKind.Manual)
            .ToLookup(folder => folder.ParentId);
        var pending = new Stack<WallpaperSetFolder>(folderIds.Select(Get).Reverse());
        var visited = new HashSet<Guid>();
        while (pending.TryPop(out var folder))
        {
            if (folder.Kind != WallpaperSetKind.Manual || !visited.Add(folder.Id)) continue;
            foreach (var item in folder.Wallpapers) yield return item;
            foreach (var child in children[folder.Id].OrderByDescending(child => child.Name, NameComparer))
                pending.Push(child);
        }
    }

    public WallpaperSetFolder[] PathTo(Guid id)
    {
        var path = new Stack<WallpaperSetFolder>();
        var folder = Get(id);
        path.Push(folder);
        while (folder.ParentId is { } parent)
        {
            folder = Get(parent);
            path.Push(folder);
        }
        return path.ToArray();
    }

    public IEnumerable<WallpaperSetFolder> MoveTargets(Guid fromId, Guid? movingFolderId)
    {
        Guid root = PathTo(fromId)[0].Id;
        foreach (var folder in _folders.Values)
        {
            if (folder.Kind != WallpaperSetKind.Manual || folder.Id == fromId) continue;
            var path = PathTo(folder.Id);
            if (path[0].Id == root && path.All(node => node.Id != movingFolderId)) yield return folder;
        }
    }

    public bool NameInUse(Guid? parentId, string name, Guid? editing = null) =>
        _folders.Values.Any(folder =>
            folder.ParentId == parentId
            && folder.Id != editing
            && NameComparer.Equals(folder.Name, name.Trim()));

    public Guid CreateFolder(Guid? parentId, string name, bool pinned = false)
    {
        if (parentId is { } parent && Get(parent).Kind != WallpaperSetKind.Manual)
            throw new InvalidOperationException(UiText.Get("智能集不能包含子文件夹。"));
        name = CheckName(parentId, name);
        var folder = new WallpaperSetFolder(
            Guid.NewGuid(), parentId, name, [], WallpaperSetKind.Manual, parentId is null && pinned, null);
        var updated = CopyFolders();
        updated.Add(folder.Id, folder);
        Save(updated);
        return folder.Id;
    }

    public WallpaperSetFolder CreateSmartSet(string name, SmartSetQuery query, bool pinned = false)
    {
        name = CheckName(null, name);
        var normalizedQuery = SmartSetQuery.Normalize(query);
        var smart = new WallpaperSetFolder(
            Guid.NewGuid(), null, name, [], WallpaperSetKind.SmartFilter, pinned, normalizedQuery);
        var updated = CopyFolders();
        updated.Add(smart.Id, smart);
        Save(updated);
        return smart;
    }

    public void UpdateSmartSetQuery(Guid id, SmartSetQuery query)
    {
        var existing = Get(id);
        if (existing.Kind != WallpaperSetKind.SmartFilter)
            throw new InvalidOperationException(UiText.Get("只有智能集可以更新筛选条件。"));
        var normalizedQuery = SmartSetQuery.Normalize(query);
        if (existing.SmartQuery?.ContentEquals(normalizedQuery) == true) return;
        var updated = CopyFolders();
        updated[id] = existing with { SmartQuery = normalizedQuery };
        Save(updated);
    }

    public bool TogglePin(Guid id)
    {
        var existing = Get(id);
        if (existing.ParentId is not null)
            throw new InvalidOperationException(UiText.Get("只有顶层壁纸集或智能集可以置顶。"));
        bool next = !existing.Pinned;
        var updated = CopyFolders();
        updated[id] = existing with { Pinned = next };
        Save(updated);
        return next;
    }

    public WallpaperSetFolder FreezeSmartSetToManual(Guid smartSetId, string manualName, IEnumerable<WallpaperSetItem> snapshotItems)
    {
        var smart = Get(smartSetId);
        if (smart.Kind != WallpaperSetKind.SmartFilter)
            throw new InvalidOperationException(UiText.Get("请选择一个智能集。"));

        var items = snapshotItems
            .Where(item => item is not null && !string.IsNullOrWhiteSpace(item.Key))
            .Select(item => item with { Title = item.Title ?? "" })
            .DistinctBy(item => item.Key, NameComparer)
            .ToArray();

        var updated = CopyFolders();
        var rootNames = updated.Values.Where(f => f.ParentId is null).Select(f => f.Name).ToHashSet(NameComparer);
        string uniqueName = SmartSetQuery.DeduplicateName(manualName, n => rootNames.Contains(n));
        var frozen = new WallpaperSetFolder(Guid.NewGuid(), null, uniqueName, items, WallpaperSetKind.Manual, false, null);
        updated.Add(frozen.Id, frozen);
        Save(updated);
        return frozen;
    }

    public void RenameFolder(Guid id, string name)
    {
        var folder = Get(id);
        name = CheckName(folder.ParentId, name, id);
        if (folder.Name == name) return;
        var updated = CopyFolders();
        updated[id] = folder with { Name = name };
        Save(updated);
    }

    public void RemoveFolder(Guid id)
    {
        _ = Get(id);
        var updated = _folders.Values.Where(folder => PathTo(folder.Id).All(node => node.Id != id))
            .ToDictionary(folder => folder.Id);
        Save(updated);
    }

    public int AddWallpapers(Guid id, IEnumerable<WallpaperSetItem> wallpapers)
    {
        var folder = GetManual(id);
        var combined = folder.Wallpapers.Concat(wallpapers).DistinctBy(item => item.Key, NameComparer).ToArray();
        int added = combined.Length - folder.Wallpapers.Length;
        if (added == 0) return 0;
        var updated = CopyFolders();
        updated[id] = folder with { Wallpapers = combined };
        Save(updated);
        return added;
    }

    public void RemoveWallpaper(Guid id, string key)
    {
        var folder = GetManual(id);
        var retained = folder.Wallpapers.Where(item => !NameComparer.Equals(item.Key, key)).ToArray();
        if (retained.Length == folder.Wallpapers.Length) return;
        var updated = CopyFolders();
        updated[id] = folder with { Wallpapers = retained };
        Save(updated);
    }

    public int RemoveWallpapers(Guid id, IEnumerable<string> keys)
    {
        var folder = GetManual(id);
        var targets = keys.Where(static k => !string.IsNullOrWhiteSpace(k)).ToHashSet(NameComparer);
        if (targets.Count == 0) return 0;
        var retained = folder.Wallpapers.Where(item => !targets.Contains(item.Key)).ToArray();
        int removed = folder.Wallpapers.Length - retained.Length;
        if (removed == 0) return 0;
        var updated = CopyFolders();
        updated[id] = folder with { Wallpapers = retained };
        Save(updated);
        return removed;
    }

    public void MoveFolder(Guid id, Guid destination)
    {
        var folder = GetManual(id);
        _ = GetManual(destination);
        if (folder.ParentId is not { } parent)
            throw new InvalidOperationException(UiText.Get("请选择壁纸集里的文件夹。"));
        CheckMove(parent, destination, id);
        _ = CheckName(destination, folder.Name);
        var updated = CopyFolders();
        updated[id] = folder with { ParentId = destination };
        Save(updated);
    }

    public void MoveWallpaper(Guid fromId, Guid destination, string key)
    {
        var origin = GetManual(fromId);
        var target = GetManual(destination);
        CheckMove(fromId, destination);
        var item = origin.Wallpapers.FirstOrDefault(item => NameComparer.Equals(item.Key, key))
            ?? throw new InvalidOperationException(UiText.Get("这张壁纸已从该文件夹移除。"));
        var updated = CopyFolders();
        updated[fromId] = origin with { Wallpapers = origin.Wallpapers.Where(item => !NameComparer.Equals(item.Key, key)).ToArray() };
        updated[destination] = target with { Wallpapers = target.Wallpapers.Append(item).DistinctBy(item => item.Key, NameComparer).ToArray() };
        Save(updated);
    }

    public int MoveWallpapers(Guid fromId, Guid destination, IEnumerable<string> keys)
    {
        if (fromId == destination) return 0;
        var origin = GetManual(fromId);
        var target = GetManual(destination);
        var targetKeys = keys.Where(static k => !string.IsNullOrWhiteSpace(k)).ToHashSet(NameComparer);
        if (targetKeys.Count == 0) return 0;

        var moving = origin.Wallpapers.Where(item => targetKeys.Contains(item.Key)).ToArray();
        if (moving.Length == 0) return 0;

        var retained = origin.Wallpapers.Where(item => !targetKeys.Contains(item.Key)).ToArray();
        var merged = target.Wallpapers.Concat(moving).DistinctBy(item => item.Key, NameComparer).ToArray();
        var updated = CopyFolders();
        updated[fromId] = origin with { Wallpapers = retained };
        updated[destination] = target with { Wallpapers = merged };
        Save(updated);
        return moving.Length;
    }

    public int MoveItemsAndFolders(Guid fromId, Guid destination, IEnumerable<Guid> folderIds, IEnumerable<string> itemKeys)
    {
        if (fromId == destination) return 0;
        var origin = GetManual(fromId);
        var target = GetManual(destination);
        var foldersToMove = folderIds.Distinct().ToArray();
        var keysToMove = itemKeys.Where(static k => !string.IsNullOrWhiteSpace(k)).ToHashSet(NameComparer);
        if (foldersToMove.Length == 0 && keysToMove.Count == 0) return 0;

        var updated = CopyFolders();
        var siblingNames = updated.Values
            .Where(f => f.ParentId == destination && f.Kind == WallpaperSetKind.Manual)
            .Select(f => f.Name)
            .ToHashSet(NameComparer);

        int movedCount = 0;
        foreach (var folderId in foldersToMove)
        {
            var folder = GetManual(folderId);
            if (folder.ParentId is not { } parent)
                throw new InvalidOperationException(UiText.Get("请选择壁纸集里的文件夹。"));
            CheckMove(parent, destination, folderId);
            string uniqueName = SmartSetQuery.DeduplicateName(folder.Name, n => siblingNames.Contains(n));
            siblingNames.Add(uniqueName);
            updated[folderId] = folder with { ParentId = destination, Name = uniqueName };
            movedCount++;
        }

        if (keysToMove.Count > 0)
        {
            var moving = origin.Wallpapers.Where(item => keysToMove.Contains(item.Key)).ToArray();
            if (moving.Length > 0)
            {
                updated[fromId] = origin with { Wallpapers = origin.Wallpapers.Where(item => !keysToMove.Contains(item.Key)).ToArray() };
                updated[destination] = target with { Wallpapers = target.Wallpapers.Concat(moving).DistinctBy(item => item.Key, NameComparer).ToArray() };
                movedCount += moving.Length;
            }
        }

        if (movedCount > 0)
            Save(updated);
        return movedCount;
    }

    public WallpaperSetFolder? ImportFolderAfterOptionalReload(
        Guid destination,
        WallpaperSetImport source,
        bool reloadFromDiskFirst)
    {
        if (reloadFromDiskFirst)
        {
            Load();
            if (Find(destination) is not { Kind: WallpaperSetKind.Manual })
                return null;
        }
        return ImportFolder(destination, source);
    }

    public WallpaperSetFolder ImportFolder(Guid destination, WallpaperSetImport source)
    {
        _ = GetManual(destination);
        var updated = CopyFolders();
        var names = Children(destination).Select(folder => folder.Name).ToHashSet(NameComparer);
        var added = Add(destination, source, names);
        Save(updated);
        return added;

        WallpaperSetFolder Add(Guid parentId, WallpaperSetImport branch, HashSet<string> siblingNames)
        {
            var name = branch.Name;
            for (int suffix = 2; !siblingNames.Add(name); suffix++) name = $"{branch.Name} ({suffix})";
            var folder = new WallpaperSetFolder(Guid.NewGuid(), parentId, name, branch.Wallpapers);
            updated.Add(folder.Id, folder);
            var childNames = new HashSet<string>(NameComparer);
            foreach (var child in branch.Children) Add(folder.Id, child, childNames);
            return folder;
        }
    }

    public WallpaperSetFolder ImportRootSet(WallpaperSetImport source)
    {
        var updated = CopyFolders();
        var rootNames = updated.Values.Where(f => f.ParentId is null).Select(folder => folder.Name).ToHashSet(NameComparer);
        string baseName = string.IsNullOrWhiteSpace(source.Name) ? UiText.Get("分享壁纸集") : source.Name.Trim();
        string rootName = baseName;
        for (int suffix = 2; !rootNames.Add(rootName); suffix++) rootName = $"{baseName} ({suffix})";

        var root = new WallpaperSetFolder(Guid.NewGuid(), null, rootName, source.Wallpapers);
        updated.Add(root.Id, root);
        var childNames = new HashSet<string>(NameComparer);
        foreach (var child in source.Children) AddChild(root.Id, child, childNames);
        Save(updated);
        return root;

        void AddChild(Guid parentId, WallpaperSetImport branch, HashSet<string> siblingNames)
        {
            string branchBase = string.IsNullOrWhiteSpace(branch.Name) ? UiText.Get("子文件夹") : branch.Name.Trim();
            string name = branchBase;
            for (int suffix = 2; !siblingNames.Add(name); suffix++) name = $"{branchBase} ({suffix})";
            var folder = new WallpaperSetFolder(Guid.NewGuid(), parentId, name, branch.Wallpapers);
            updated.Add(folder.Id, folder);
            var nextNames = new HashSet<string>(NameComparer);
            foreach (var grandChild in branch.Children) AddChild(folder.Id, grandChild, nextNames);
        }
    }

    public WallpaperSetImport ExportSubtree(Guid folderId)
    {
        var folder = GetManual(folderId);
        var children = Children(folderId)
            .OrderBy(child => child.Name, NameComparer)
            .Select(child => ExportSubtree(child.Id))
            .ToArray();
        return new(folder.Name, folder.Wallpapers, children);
    }

    internal static JsonElement NormalizeDocumentJson(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            || (value.ValueKind == JsonValueKind.Object && !value.EnumerateObject().Any()))
        {
            return JsonSerializer.SerializeToElement(new Document(CurrentVersion, [], false), ClassificationJsonContext.WebIndented.Document);
        }
        var (folders, migrated) = ParseAndValidate(value.GetRawText());
        return JsonSerializer.SerializeToElement(new Document(CurrentVersion, folders.Values.ToArray(), migrated), ClassificationJsonContext.WebIndented.Document);
    }

    internal static (int ManualCount, int SmartCount) CountEntries(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("folders", out var foldersEl)
            || foldersEl.ValueKind != JsonValueKind.Array)
            return (0, 0);

        int manual = 0, smart = 0;
        foreach (var entry in foldersEl.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            bool isSmart = false;
            if (entry.TryGetProperty("kind", out var kindEl))
            {
                if (kindEl.ValueKind == JsonValueKind.Number && kindEl.TryGetInt32(out int kindNum))
                    isSmart = kindNum == (int)WallpaperSetKind.SmartFilter;
                else if (kindEl.ValueKind == JsonValueKind.String)
                    isSmart = string.Equals(kindEl.GetString(), nameof(WallpaperSetKind.SmartFilter), StringComparison.OrdinalIgnoreCase);
            }
            if (isSmart) smart++;
            else manual++;
        }
        return (manual, smart);
    }

    internal static byte[] MergeDocumentsJson(byte[] localBytes, byte[] importedBytes)
    {
        var localDoc = JsonSerializer.Deserialize(localBytes, ClassificationJsonContext.WebIndented.Document);
        var impDoc = JsonSerializer.Deserialize(importedBytes, ClassificationJsonContext.WebIndented.Document);
        if (localDoc?.Folders is null) return importedBytes;
        if (impDoc?.Folders is null) return localBytes;

        var byId = new Dictionary<Guid, WallpaperSetFolder>();
        var byParentAndName = new Dictionary<(Guid? ParentId, string Name), Guid>(ParentNameComparer.Instance);
        bool localIsV1 = localDoc.Version == 1;
        bool impIsV1 = impDoc.Version == 1;

        foreach (var raw in localDoc.Folders)
        {
            if (raw is null || raw.Id == Guid.Empty || string.IsNullOrWhiteSpace(raw.Name)) continue;
            var folder = NormalizeForMerge(raw, localIsV1);
            if (folder is null) continue;
            byId[folder.Id] = folder;
            byParentAndName[(folder.ParentId, folder.Name)] = folder.Id;
        }

        // Merge manual folders topologically (roots first, then children) so parent remaps propagate cleanly.
        var remainingManual = impDoc.Folders
            .Where(f => f is not null && f.Id != Guid.Empty && !string.IsNullOrWhiteSpace(f.Name))
            .Select(f => NormalizeForMerge(f, impIsV1))
            .Where(f => f is not null && f.Kind == WallpaperSetKind.Manual)
            .Cast<WallpaperSetFolder>()
            .ToList();

        var idRemap = new Dictionary<Guid, Guid>();
        MergeManualPass(remainingManual, byId, byParentAndName, idRemap);

        if (remainingManual.Count > 0)
        {
            var remainingIds = remainingManual.Select(f => f.Id).ToHashSet();
            for (int i = 0; i < remainingManual.Count; i++)
            {
                var orphan = remainingManual[i];
                if (orphan.ParentId is { } pid && !byId.ContainsKey(pid) && !remainingIds.Contains(pid))
                    remainingManual[i] = orphan with { ParentId = null };
            }
            MergeManualPass(remainingManual, byId, byParentAndName, idRemap);

            foreach (var cyclic in remainingManual)
            {
                if (byId.ContainsKey(cyclic.Id)) continue;
                var detached = cyclic with
                {
                    ParentId = null,
                    Name = SmartSetQuery.DeduplicateName(cyclic.Name, n => byParentAndName.ContainsKey((null, n))),
                    Wallpapers = UnionSetItems([], cyclic.Wallpapers)
                };
                byId[detached.Id] = detached;
                byParentAndName[(null, detached.Name)] = detached.Id;
            }
        }

        // Merge smart sets at root without colliding with manual set names.
        foreach (var raw in impDoc.Folders)
        {
            if (raw is null || raw.Id == Guid.Empty || string.IsNullOrWhiteSpace(raw.Name)) continue;
            var imp = NormalizeForMerge(raw, impIsV1);
            if (imp is null || imp.Kind != WallpaperSetKind.SmartFilter) continue;

            if (byId.TryGetValue(imp.Id, out var existingById) && existingById.Kind == WallpaperSetKind.SmartFilter)
            {
                byId[imp.Id] = existingById with { Pinned = existingById.Pinned || imp.Pinned };
            }
            else if (byParentAndName.TryGetValue((null, imp.Name), out var existingRootId)
                && byId.TryGetValue(existingRootId, out var existingRoot)
                && existingRoot.Kind == WallpaperSetKind.SmartFilter)
            {
                byId[existingRootId] = existingRoot with { Pinned = existingRoot.Pinned || imp.Pinned };
            }
            else
            {
                Guid targetId = byId.ContainsKey(imp.Id) ? Guid.NewGuid() : imp.Id;
                string uniqueName = SmartSetQuery.DeduplicateName(imp.Name, n => byParentAndName.ContainsKey((null, n)));
                var added = imp with { Id = targetId, Name = uniqueName };
                byId[added.Id] = added;
                byParentAndName[(null, added.Name)] = added.Id;
            }
        }

        bool savedViewsMigrated = !localIsV1 && localDoc.SavedViewsMigrated;
        var mergedDoc = new Document(CurrentVersion, byId.Values.ToArray(), savedViewsMigrated);
        return JsonSerializer.SerializeToUtf8Bytes(mergedDoc, ClassificationJsonContext.WebIndented.Document);
    }

    private static WallpaperSetFolder? NormalizeForMerge(WallpaperSetFolder raw, bool isV1)
    {
        var kind = isV1 ? WallpaperSetKind.Manual : raw.Kind;
        if (kind == WallpaperSetKind.SmartFilter)
        {
            if (raw.SmartQuery is null) return null;
            return raw with
            {
                ParentId = null,
                Name = raw.Name.Trim(),
                Wallpapers = [],
                Kind = WallpaperSetKind.SmartFilter,
                SmartQuery = SmartSetQuery.Normalize(raw.SmartQuery)
            };
        }
        return raw with
        {
            Name = raw.Name.Trim(),
            Kind = WallpaperSetKind.Manual,
            Pinned = !isV1 && raw.ParentId is null && raw.Pinned,
            SmartQuery = null,
            Wallpapers = UnionSetItems([], raw.Wallpapers)
        };
    }

    private static void MergeManualPass(
        List<WallpaperSetFolder> remaining,
        Dictionary<Guid, WallpaperSetFolder> byId,
        Dictionary<(Guid? ParentId, string Name), Guid> byParentAndName,
        Dictionary<Guid, Guid> idRemap)
    {
        bool progress = true;
        while (remaining.Count > 0 && progress)
        {
            progress = false;
            for (int i = remaining.Count - 1; i >= 0; i--)
            {
                var imp = remaining[i];
                Guid? mappedParent = imp.ParentId is { } pid
                    ? (idRemap.TryGetValue(pid, out var rp) ? rp : pid)
                    : null;
                if (mappedParent is { } parent && (!byId.TryGetValue(parent, out var pNode) || pNode.Kind != WallpaperSetKind.Manual))
                    continue;

                if (byId.TryGetValue(imp.Id, out var existingById) && existingById.Kind == WallpaperSetKind.Manual)
                {
                    byId[imp.Id] = existingById with
                    {
                        Pinned = existingById.Pinned || (existingById.ParentId is null && imp.Pinned),
                        Wallpapers = UnionSetItems(existingById.Wallpapers, imp.Wallpapers)
                    };
                    idRemap[imp.Id] = imp.Id;
                }
                else if (byParentAndName.TryGetValue((mappedParent, imp.Name), out var siblingId)
                    && byId.TryGetValue(siblingId, out var existingSibling)
                    && existingSibling.Kind == WallpaperSetKind.Manual)
                {
                    byId[siblingId] = existingSibling with
                    {
                        Pinned = existingSibling.Pinned || (existingSibling.ParentId is null && imp.Pinned),
                        Wallpapers = UnionSetItems(existingSibling.Wallpapers, imp.Wallpapers)
                    };
                    idRemap[imp.Id] = siblingId;
                }
                else
                {
                    string name = SmartSetQuery.DeduplicateName(imp.Name, n => byParentAndName.ContainsKey((mappedParent, n)));
                    var added = imp with
                    {
                        ParentId = mappedParent,
                        Name = name,
                        Pinned = mappedParent is null && imp.Pinned,
                        Wallpapers = UnionSetItems([], imp.Wallpapers)
                    };
                    byId[added.Id] = added;
                    byParentAndName[(added.ParentId, added.Name)] = added.Id;
                    idRemap[imp.Id] = added.Id;
                }

                remaining.RemoveAt(i);
                progress = true;
            }
        }
    }

    private static WallpaperSetItem[] UnionSetItems(WallpaperSetItem[]? local, WallpaperSetItem[]? imported)
    {
        var map = new Dictionary<string, WallpaperSetItem>(NameComparer);
        foreach (var item in local ?? [])
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Key)) continue;
            string canonical = WallpaperUsageKey.Normalize(item.Key) ?? item.Key.Trim();
            map[canonical] = item with { Key = canonical };
        }
        foreach (var item in imported ?? [])
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Key)) continue;
            string canonical = WallpaperUsageKey.Normalize(item.Key) ?? item.Key.Trim();
            if (!map.TryGetValue(canonical, out var existing) || string.IsNullOrWhiteSpace(existing.Title))
                map[canonical] = item with { Key = canonical };
        }
        return map.Values.ToArray();
    }

    private WallpaperSetFolder GetManual(Guid id)
    {
        var folder = Get(id);
        if (folder.Kind != WallpaperSetKind.Manual)
            throw new InvalidOperationException(UiText.Get("智能集不能执行此操作，请先复制为手动集。"));
        return folder;
    }

    private string CheckName(Guid? parentId, string name, Guid? editing = null)
    {
        name = name.Trim();
        if (name.Length == 0) throw new InvalidOperationException(UiText.Get("请输入名称。"));
        if (name.Length > SmartSetQuery.MaxNameLength) throw new InvalidOperationException(UiText.Get("名称最多 60 个字符。"));
        if (NameInUse(parentId, name, editing)) throw new InvalidOperationException(UiText.Get("这一层已有同名项目。"));
        return name;
    }

    private void CheckMove(Guid fromId, Guid destination, Guid? movingFolder = null)
    {
        var path = PathTo(destination);
        if (fromId == destination || PathTo(fromId)[0].Id != path[0].Id || path.Any(folder => folder.Id == movingFolder))
            throw new InvalidOperationException(UiText.Get("请选择同一个壁纸集内的其他文件夹。"));
    }

    private Dictionary<Guid, WallpaperSetFolder> CopyFolders() => new(_folders);

    private void Save(Dictionary<Guid, WallpaperSetFolder> updated)
    {
        var contents = new Document(CurrentVersion, updated.Values.ToArray(), _savedViewsMigrated);
        ClassificationStore.WriteAtomic(_path, JsonSerializer.Serialize(contents, ClassificationJsonContext.WebIndented.Document),
            keepBackup: true);
        _folders = updated;
    }
}
