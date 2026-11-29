using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.ComponentModel;
using WallpaperDockWinUI.Classification;

namespace WallpaperDockWinUI.Services
{
    public interface IFavoritesService
    {
        // 事件定义
        event EventHandler<DataChangedEventArgs>? DataChanged;

        List<string> GetFavorites();
        void AddFavorite(string projectJsonPath);
        void RemoveFavorite(string projectJsonPath);
        bool IsFavorite(string projectJsonPath);
        List<string> GetCategories();
        string GetCategory(string projectJsonPath);
        void SetCategory(string projectJsonPath, string category);

        // 元数据操作
        string? GetAlias(string projectJsonPath);
        void SetAlias(string projectJsonPath, string? alias);
        IReadOnlyDictionary<string, WallpaperMetadata> SetDisplayNames(IReadOnlyDictionary<string, (string? Previous, string? Name)> changes);
        bool IsR18(string projectJsonPath);
        void SetR18(string projectJsonPath, bool isR18);
        List<string>? GetGroups(string projectJsonPath);
        void AddGroupToWallpaper(string projectJsonPath, string groupName);
        void RemoveGroupFromWallpaper(string projectJsonPath, string groupName);
        void ClearGroupsFromWallpaper(string projectJsonPath);
        List<string> GetAllGroups();
        void AddGroup(string groupName);
        void RemoveGroup(string groupName);
        void RenameGroup(string oldGroupName, string newGroupName);

        // 批量加载：避免在循环中逐项调用 Get*() 时反复重读同一份 JSON 文件
        // （例：加载 1000 张壁纸时，原本会触发 5 * 1000 = 5000 次磁盘读取）
        HashSet<string> GetFavoritesSet();
        Dictionary<string, string> GetAllCategoryMap();
        Dictionary<string, WallpaperMetadata> GetAllMetadataMap();
    }

    // 数据变更事件参数类
    public class DataChangedEventArgs : EventArgs
    {
        public string? DataType { get; }

        public DataChangedEventArgs(string? dataType = null)
        {
            DataType = dataType;
        }
    }

    // 元数据记录：Alias/R18 标记/分组列表。提升为顶级 public record
    // 以便 IFavoritesService 的批量加载接口能直接返回该类型。
    public record WallpaperMetadata(string? Alias, bool IsR18, List<string>? Groups)
    {
        // An empty override restores the original title while retaining the legacy classification hint.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? DisplayNameOverride { get; init; }

        internal string? CustomDisplayName => ResolveDisplayName(Alias, DisplayNameOverride);

        internal static string? ResolveDisplayName(string? legacyAlias, string? displayNameOverride)
        {
            string? name = displayNameOverride ?? legacyAlias;
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }

        internal WallpaperMetadata WithDisplayName(string? name) =>
            this with { DisplayNameOverride = name ?? (string.IsNullOrWhiteSpace(Alias) ? null : "") };
    }

    public class FavoritesService : IFavoritesService
    {
        private readonly string _favoritesFilePath;
        private readonly string _categoriesFilePath;
        private readonly string _metadataFilePath;
        private readonly string _groupsFilePath;
        private readonly object _metadataLock = new();
        private static readonly WallpaperMetadata EmptyMetadata = new(null, false, null);

        // 实现 DataChanged 事件
        public event EventHandler<DataChangedEventArgs>? DataChanged;

        // 触发数据变更事件的辅助方法
        protected virtual void OnDataChanged(string? dataType = null)
        {
            DataChanged?.Invoke(this, new DataChangedEventArgs(dataType));
        }

        public FavoritesService()
        {
            string appFolderPath = LocalDataPaths.ProfileDirectory;
            Directory.CreateDirectory(appFolderPath);

            _favoritesFilePath = Path.Combine(appFolderPath, "favorites.json");
            _categoriesFilePath = Path.Combine(appFolderPath, "categories.json");
            _metadataFilePath = Path.Combine(appFolderPath, "metadata.json");
            _groupsFilePath = Path.Combine(appFolderPath, "groups.json");
        }

        private Dictionary<string, WallpaperMetadata> ReadMetadata()
        {
            try
            {
                using var stream = new FileStream(_metadataFilePath, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete);
                var metadata = JsonSerializer.Deserialize<Dictionary<string, WallpaperMetadata>>(stream);
                if (metadata is null || metadata.Values.Any(item => item is null))
                    throw new InvalidDataException("壁纸元数据格式有误。");
                return metadata;
            }
            catch (FileNotFoundException) { return []; }
        }

        private Dictionary<string, WallpaperMetadata> LoadAllMetadata()
        {
            try { return ReadMetadata(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            {
                Console.WriteLine($"Error reading metadata: {error.Message}");
                return [];
            }
        }

        private Dictionary<string, WallpaperMetadata>? UpdateMetadata(
            Func<Dictionary<string, WallpaperMetadata>, bool> update, bool keepBackup = false)
        {
            lock (_metadataLock)
            {
                var metadata = ReadMetadata();
                if (!update(metadata)) return null;
                ClassificationStore.WriteAtomic(_metadataFilePath, JsonSerializer.Serialize(metadata), keepBackup);
                return metadata;
            }
        }

        public string? GetAlias(string projectJsonPath)
        {
            try
            {
                var dict = LoadAllMetadata();
                projectJsonPath = WorkshopWallpaperReference.ExistingKey(dict, projectJsonPath);
                if (dict.ContainsKey(projectJsonPath))
                    return dict[projectJsonPath].CustomDisplayName;
            }
            catch { }
            return null;
        }

        public void SetAlias(string projectJsonPath, string? alias)
        {
            try
            {
                UpdateMetadata(dict =>
                {
                    var key = WorkshopWallpaperReference.ExistingKey(dict, projectJsonPath);
                    var existing = dict.GetValueOrDefault(key) ?? EmptyMetadata;
                    dict[key] = existing with { Alias = alias, DisplayNameOverride = null };
                    return true;
                });
                OnDataChanged("metadata");
            }
            catch { }
        }

        public IReadOnlyDictionary<string, WallpaperMetadata> SetDisplayNames(
            IReadOnlyDictionary<string, (string? Previous, string? Name)> changes)
        {
            if (changes.Count == 0) return ReadMetadata();
            return UpdateMetadata(metadata =>
            {
                var updates = new Dictionary<string, WallpaperMetadata>();
                foreach (var (path, change) in changes)
                {
                    var key = WorkshopWallpaperReference.ExistingKey(metadata, path);
                    var existing = metadata.GetValueOrDefault(key) ?? EmptyMetadata;
                    if (existing.CustomDisplayName != change.Previous)
                        throw new InvalidOperationException("预览后有壁纸名称发生变化。请重新读取壁纸库再预览。");
                    var updated = existing.WithDisplayName(change.Name);
                    if (!updates.TryAdd(key, updated) && updates[key] != updated)
                        throw new InvalidOperationException("同一张工坊壁纸在多个位置有不同的命名结果。请选择其中一个位置再应用。");
                }
                foreach (var (key, updated) in updates) metadata[key] = updated;
                return true;
            }, keepBackup: true)!;
        }

        public bool IsR18(string projectJsonPath)
        {
            try
            {
                var dict = LoadAllMetadata();
                projectJsonPath = WorkshopWallpaperReference.ExistingKey(dict, projectJsonPath);
                if (dict.ContainsKey(projectJsonPath))
                    return dict[projectJsonPath].IsR18;
            }
            catch { }
            return false;
        }

        public void SetR18(string projectJsonPath, bool isR18)
        {
            try
            {
                UpdateMetadata(dict =>
                {
                    var key = WorkshopWallpaperReference.ExistingKey(dict, projectJsonPath);
                    var existing = dict.GetValueOrDefault(key) ?? EmptyMetadata;
                    dict[key] = existing with { IsR18 = isR18 };
                    return true;
                });
                OnDataChanged("metadata");
            }
            catch { }
        }

        public List<string>? GetGroups(string projectJsonPath)
        {
            try
            {
                var dict = LoadAllMetadata();
                projectJsonPath = WorkshopWallpaperReference.ExistingKey(dict, projectJsonPath);
                if (dict.ContainsKey(projectJsonPath))
                    return dict[projectJsonPath].Groups;
            }
            catch { }
            return null;
        }

        public void AddGroupToWallpaper(string projectJsonPath, string groupName)
        {
            try
            {
                if (UpdateMetadata(dict =>
                {
                    var key = WorkshopWallpaperReference.ExistingKey(dict, projectJsonPath);
                    var existing = dict.GetValueOrDefault(key) ?? EmptyMetadata;
                    var groups = existing.Groups ?? [];
                    if (groups.Contains(groupName)) return false;
                    groups.Add(groupName);
                    dict[key] = existing with { Groups = groups };
                    return true;
                }) is not null)
                    OnDataChanged("metadata");
            }
            catch { }
        }

        public void RemoveGroupFromWallpaper(string projectJsonPath, string groupName)
        {
            try
            {
                if (UpdateMetadata(dict =>
                {
                    var key = WorkshopWallpaperReference.ExistingKey(dict, projectJsonPath);
                    if (!dict.TryGetValue(key, out var existing) || existing.Groups is not { } groups
                        || !groups.Remove(groupName)) return false;
                    dict[key] = existing with { Groups = groups.Count > 0 ? groups : null };
                    return true;
                }) is not null)
                    OnDataChanged("metadata");
            }
            catch { }
        }

        public void ClearGroupsFromWallpaper(string projectJsonPath)
        {
            try
            {
                if (UpdateMetadata(dict =>
                {
                    var key = WorkshopWallpaperReference.ExistingKey(dict, projectJsonPath);
                    if (!dict.TryGetValue(key, out var existing)) return false;
                    dict[key] = existing with { Groups = null };
                    return true;
                }) is not null)
                    OnDataChanged("metadata");
            }
            catch { }
        }

        private List<string> LoadGroups()
        {
            try
            {
                if (File.Exists(_groupsFilePath))
                {
                    string json = File.ReadAllText(_groupsFilePath);
                    var groups = JsonSerializer.Deserialize<List<string>>(json);
                    return groups ?? new List<string>();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error reading groups: {ex.Message}");
            }
            return new List<string>();
        }

        private void SaveGroups(List<string> groups)
        {
            try
            {
                string json = JsonSerializer.Serialize(groups);
                File.WriteAllText(_groupsFilePath, json);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error saving groups: {ex.Message}");
            }
        }

        public List<string> GetAllGroups()
        {
            return LoadGroups();
        }

        public void AddGroup(string groupName)
        {
            try
            {
                var groups = LoadGroups();
                if (!groups.Contains(groupName))
                {
                    groups.Add(groupName);
                    SaveGroups(groups);
                    OnDataChanged("groups");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error adding group: {ex.Message}");
            }
        }

        public void RemoveGroup(string groupName)
        {
            var groups = File.Exists(_groupsFilePath)
                ? JsonSerializer.Deserialize<List<string>>(File.ReadAllText(_groupsFilePath)) ?? [] : [];
            bool removedGroup = groups.RemoveAll(group => group == groupName) > 0;
            bool removedAssignments = UpdateMetadata(metadata =>
            {
                bool changed = false;
                foreach (var key in metadata.Keys.ToArray())
                {
                    var wallpaper = metadata[key];
                    if (wallpaper.Groups is not { } assigned || assigned.RemoveAll(group => group == groupName) == 0) continue;
                    if (assigned.Count == 0) metadata[key] = wallpaper with { Groups = null };
                    changed = true;
                }
                return changed;
            }) is not null;

            if (removedGroup) ClassificationStore.WriteAtomic(_groupsFilePath, JsonSerializer.Serialize(groups));
            if (removedAssignments || removedGroup) OnDataChanged("groups");
        }

        public void RenameGroup(string oldGroupName, string newGroupName)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(oldGroupName) || string.IsNullOrWhiteSpace(newGroupName))
                    return;

                if (oldGroupName == newGroupName)
                    return;

                var groups = LoadGroups();
                if (groups.Contains(oldGroupName))
                {
                    // 从分组列表中移除旧名称并添加新名称
                    groups.Remove(oldGroupName);
                    if (!groups.Contains(newGroupName))
                    {
                        groups.Add(newGroupName);
                    }
                    SaveGroups(groups);

                    // 更新所有使用该分组的壁纸的分组信息
                    UpdateMetadata(metadata =>
                    {
                        bool changed = false;
                        foreach (var key in metadata.Keys.ToArray())
                        {
                            var wallpaper = metadata[key];
                            if (wallpaper.Groups is not { } assigned || !assigned.Remove(oldGroupName)) continue;
                            if (!assigned.Contains(newGroupName)) assigned.Add(newGroupName);
                            changed = true;
                        }
                        return changed;
                    });

                    OnDataChanged("groups");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error renaming group: {ex.Message}");
            }
        }

        // 批量加载方法：单次磁盘读取后内存查找，避免在循环中反复重读 JSON
        public HashSet<string> GetFavoritesSet()
        {
            try
            {
                if (File.Exists(_favoritesFilePath))
                {
                    string json = File.ReadAllText(_favoritesFilePath);
                    var list = JsonSerializer.Deserialize<List<string>>(json);
                    return list != null ? new HashSet<string>(list) : new HashSet<string>();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error reading favorites: {ex.Message}");
            }
            return new HashSet<string>();
        }

        public Dictionary<string, string> GetAllCategoryMap()
        {
            try
            {
                if (File.Exists(_categoriesFilePath))
                {
                    string json = File.ReadAllText(_categoriesFilePath);
                    return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new Dictionary<string, string>();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error reading categories: {ex.Message}");
            }
            return new Dictionary<string, string>();
        }

        public Dictionary<string, WallpaperMetadata> GetAllMetadataMap()
        {
            return LoadAllMetadata();
        }

        public List<string> GetFavorites()
        {
            try
            {
                if (File.Exists(_favoritesFilePath))
                {
                    string json = File.ReadAllText(_favoritesFilePath);
                    return JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error reading favorites: {ex.Message}");
            }
            return new List<string>();
        }

        public void AddFavorite(string projectJsonPath)
        {
            try
            {
                List<string> favorites = GetFavorites();
                if (!favorites.Contains(projectJsonPath) && !favorites.Contains(WorkshopWallpaperReference.ForPath(projectJsonPath)))
                {
                    favorites.Add(projectJsonPath);
                    SaveFavorites(favorites);
                    OnDataChanged("favorites");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error adding favorite: {ex.Message}");
            }
        }

        public void RemoveFavorite(string projectJsonPath)
        {
            try
            {
                List<string> favorites = GetFavorites();
                string reference = WorkshopWallpaperReference.ForPath(projectJsonPath);
                if (favorites.RemoveAll(item => item == projectJsonPath || item == reference) > 0)
                {
                    SaveFavorites(favorites);
                    OnDataChanged("favorites");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error removing favorite: {ex.Message}");
            }
        }

        public bool IsFavorite(string projectJsonPath)
        {
            try
            {
                List<string> favorites = GetFavorites();
                return favorites.Contains(projectJsonPath) || favorites.Contains(WorkshopWallpaperReference.ForPath(projectJsonPath));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error checking favorite: {ex.Message}");
                return false;
            }
        }

        public List<string> GetCategories()
        {
            try
            {
                if (File.Exists(_categoriesFilePath))
                {
                    string json = File.ReadAllText(_categoriesFilePath);
                    var categoriesData = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                    if (categoriesData != null)
                    {
                        return new List<string>(categoriesData.Values.Distinct());
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error reading categories: {ex.Message}");
            }
            return new List<string>();
        }

        public string GetCategory(string projectJsonPath)
        {
            try
            {
                if (File.Exists(_categoriesFilePath))
                {
                    string json = File.ReadAllText(_categoriesFilePath);
                    var categoriesData = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                    if (categoriesData is not null && categoriesData.TryGetValue(
                            WorkshopWallpaperReference.ExistingKey(categoriesData, projectJsonPath), out var category))
                    {
                        return category;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error getting category: {ex.Message}");
            }
            return "All";
        }

        public void SetCategory(string projectJsonPath, string category)
        {
            try
            {
                var categoriesData = new Dictionary<string, string>();
                if (File.Exists(_categoriesFilePath))
                {
                    string json = File.ReadAllText(_categoriesFilePath);
                    categoriesData = JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new Dictionary<string, string>();
                }

                categoriesData[WorkshopWallpaperReference.ExistingKey(categoriesData, projectJsonPath)] = category;
                SaveCategories(categoriesData);
                OnDataChanged("categories");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error setting category: {ex.Message}");
            }
        }

        private void SaveFavorites(List<string> favorites)
        {
            try
            {
                string json = JsonSerializer.Serialize(favorites);
                File.WriteAllText(_favoritesFilePath, json);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error saving favorites: {ex.Message}");
            }
        }

        private void SaveCategories(Dictionary<string, string> categoriesData)
        {
            try
            {
                string json = JsonSerializer.Serialize(categoriesData);
                File.WriteAllText(_categoriesFilePath, json);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error saving categories: {ex.Message}");
            }
        }
    }
}
