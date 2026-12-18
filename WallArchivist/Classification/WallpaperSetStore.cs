using WallArchivist.Services;
using System.IO;
using System.Text.Json;

namespace WallArchivist.Classification;

internal sealed record WallpaperSetItem(string Key, string Title);

internal sealed record WallpaperSetFolder(Guid Id, Guid? ParentId, string Name, WallpaperSetItem[] Wallpapers);

internal sealed record WallpaperSetImport(string Name, WallpaperSetItem[] Wallpapers, WallpaperSetImport[] Children);

internal sealed class WallpaperSetStore(string directory)
{
    internal const string FileName = "wallpaper-sets.json";

    private sealed record Document(int Version, WallpaperSetFolder[] Folders);

    private static readonly StringComparer NameComparer = StringComparer.OrdinalIgnoreCase;
    private readonly string _path = Path.Combine(directory, FileName);
    private Dictionary<Guid, WallpaperSetFolder> _folders = [];
    public IReadOnlyCollection<WallpaperSetFolder> AllFolders => _folders.Values;

    public void Load()
    {
        Document document;
        try
        {
            using var stream = File.OpenRead(_path);
            document = JsonSerializer.Deserialize<Document>(stream, ClassificationRules.JsonOptions)
                ?? throw new InvalidDataException(UiText.Get("壁纸集文件为空。"));
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            _folders = [];
            return;
        }

        if (document.Version != 1 || document.Folders is null)
            throw new InvalidDataException(UiText.Get("壁纸集文件的格式无法读取。"));

        var folders = new Dictionary<Guid, WallpaperSetFolder>();
        foreach (var folder in document.Folders)
        {
            if (folder is null || folder.Id == Guid.Empty || string.IsNullOrWhiteSpace(folder.Name) ||
                folder.Wallpapers is null || !folders.TryAdd(folder.Id, folder) ||
                folder.Wallpapers.Any(item => item is null || string.IsNullOrWhiteSpace(item.Key) || item.Title is null) ||
                folder.Wallpapers.Select(item => item.Key).Distinct(NameComparer).Count() != folder.Wallpapers.Length)
                throw new InvalidDataException(UiText.Get("壁纸集文件包含无效的文件夹或壁纸。"));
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
                if (++depth == folders.Count || !folders.ContainsKey(parent))
                    throw new InvalidDataException(UiText.Get("壁纸集的文件夹层级有误。"));
                identity = parent;
            }
        }
        _folders = folders;
    }

    public WallpaperSetFolder Get(Guid id) => _folders.TryGetValue(id, out var folder)
        ? folder : throw new InvalidOperationException(UiText.Get("这个文件夹已不存在。"));

    public IEnumerable<WallpaperSetFolder> Children(Guid? parentId) =>
        _folders.Values.Where(folder => folder.ParentId == parentId);

    public IEnumerable<WallpaperSetItem> WallpapersIn(IEnumerable<Guid> folderIds)
    {
        var children = _folders.Values.ToLookup(folder => folder.ParentId);
        var pending = new Stack<WallpaperSetFolder>(folderIds.Select(Get).Reverse());
        var visited = new HashSet<Guid>();
        while (pending.TryPop(out var folder))
        {
            if (!visited.Add(folder.Id)) continue;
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
            if (folder.Id == fromId) continue;
            var path = PathTo(folder.Id);
            if (path[0].Id == root && path.All(node => node.Id != movingFolderId)) yield return folder;
        }
    }

    public bool NameInUse(Guid? parentId, string name, Guid? editing = null) =>
        Children(parentId).Any(folder => folder.Id != editing && NameComparer.Equals(folder.Name, name.Trim()));

    public Guid CreateFolder(Guid? parentId, string name)
    {
        if (parentId is { } parent) _ = Get(parent);
        name = CheckName(parentId, name);
        var folder = new WallpaperSetFolder(Guid.NewGuid(), parentId, name, []);
        var updated = CopyFolders();
        updated.Add(folder.Id, folder);
        Save(updated);
        return folder.Id;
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
        var folder = Get(id);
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
        var folder = Get(id);
        var retained = folder.Wallpapers.Where(item => !NameComparer.Equals(item.Key, key)).ToArray();
        if (retained.Length == folder.Wallpapers.Length) return;
        var updated = CopyFolders();
        updated[id] = folder with { Wallpapers = retained };
        Save(updated);
    }

    public void MoveFolder(Guid id, Guid destination)
    {
        var folder = Get(id);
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
        CheckMove(fromId, destination);
        var origin = Get(fromId);
        var target = Get(destination);
        var item = origin.Wallpapers.FirstOrDefault(item => NameComparer.Equals(item.Key, key))
            ?? throw new InvalidOperationException(UiText.Get("这张壁纸已从该文件夹移除。"));
        var updated = CopyFolders();
        updated[fromId] = origin with { Wallpapers = origin.Wallpapers.Where(item => !NameComparer.Equals(item.Key, key)).ToArray() };
        updated[destination] = target with { Wallpapers = target.Wallpapers.Append(item).DistinctBy(item => item.Key, NameComparer).ToArray() };
        Save(updated);
    }

    public WallpaperSetFolder ImportFolder(Guid destination, WallpaperSetImport source)
    {
        _ = Get(destination);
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
        var rootNames = Children(null).Select(folder => folder.Name).ToHashSet(NameComparer);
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
        var folder = Get(folderId);
        var children = Children(folderId)
            .OrderBy(child => child.Name, NameComparer)
            .Select(child => ExportSubtree(child.Id))
            .ToArray();
        return new(folder.Name, folder.Wallpapers, children);
    }

    private string CheckName(Guid? parentId, string name, Guid? editing = null)
    {
        name = name.Trim();
        if (name.Length == 0) throw new InvalidOperationException(UiText.Get("请输入名称。"));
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
        var contents = new Document(1, updated.Values.ToArray());
        ClassificationStore.WriteAtomic(_path, JsonSerializer.Serialize(contents, ClassificationRules.JsonOptions),
            keepBackup: true);
        _folders = updated;
    }
}
