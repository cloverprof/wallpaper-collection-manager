using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.ComponentModel;
using WallArchivist.Classification;

namespace WallArchivist.Services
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
        void SetR18Batch(IEnumerable<string> projectJsonPaths, bool isR18);
        void SetRefinedRatingBatch(IEnumerable<(string ProjectJsonPath, ArchiveRating? Rating, RatingSource? Source)> changes);
        List<string>? GetGroups(string projectJsonPath);
        void AddGroupToWallpaper(string projectJsonPath, string groupName);
        void AddGroupToWallpapers(IEnumerable<string> projectJsonPaths, string groupName);
        void RemoveGroupFromWallpaper(string projectJsonPath, string groupName);
        void RemoveGroupFromWallpapers(IEnumerable<string> projectJsonPaths, string groupName);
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

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        [JsonConverter(typeof(JsonStringEnumConverter<ArchiveRating>))]
        public ArchiveRating? RefinedRating { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        [JsonConverter(typeof(JsonStringEnumConverter<RatingSource>))]
        public RatingSource? RatingSource { get; init; }

        internal string? CustomDisplayName => ResolveDisplayName(Alias, DisplayNameOverride);

        internal static string? ResolveDisplayName(string? legacyAlias, string? displayNameOverride)
        {
            string? name = displayNameOverride ?? legacyAlias;
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }

        internal WallpaperMetadata WithDisplayName(string? name) =>
            this with { DisplayNameOverride = name ?? (string.IsNullOrWhiteSpace(Alias) ? null : "") };

        internal (ArchiveRating? Rating, RatingSource? Source) ResolveRefinedRating()
        {
            if (RefinedRating is { } r && r != ArchiveRating.Unknown && Enum.IsDefined(r))
                return (r, RatingSource is { } s && Enum.IsDefined(s) ? s : Services.RatingSource.Manual);
            if (IsR18)
                return (ArchiveRating.Adult, Services.RatingSource.Manual);
            return (null, null);
        }

        internal WallpaperMetadata NormalizeLegacy()
        {
            if (IsR18 && RefinedRating is null)
                return this with { IsR18 = false, RefinedRating = ArchiveRating.Adult, RatingSource = Services.RatingSource.Manual };
            return this;
        }

        internal WallpaperMetadata WithRefinedRating(ArchiveRating? rating, RatingSource? source) =>
            rating is { } r && r != ArchiveRating.Unknown && Enum.IsDefined(r)
                ? this with { IsR18 = false, RefinedRating = r, RatingSource = source is { } s && Enum.IsDefined(s) ? s : Services.RatingSource.Manual }
                : this with { IsR18 = false, RefinedRating = null, RatingSource = null };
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

        public FavoritesService() : this(LocalDataPaths.ProfileDirectory) { }

        internal FavoritesService(string appFolderPath)
        {
            Directory.CreateDirectory(appFolderPath);

            _favoritesFilePath = Path.Combine(appFolderPath, "favorites.json");
            _categoriesFilePath = Path.Combine(appFolderPath, "categories.json");
            _metadataFilePath = Path.Combine(appFolderPath, "metadata.json");
            _groupsFilePath = Path.Combine(appFolderPath, "groups.json");
        }

        private const int MaxStoreBytes = 8 * 1024 * 1024;

        private static string ReadBoundedText(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > MaxStoreBytes) throw new InvalidDataException("配置文件体积超出上限。");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        private static bool IsReadFailure(Exception error) =>
            error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException;

        private static T ReadJsonWithFallback<T>(string path, Func<T> createDefault, bool throwOnUnrecoverableCorruption)
            where T : class
        {
            if (!File.Exists(path)) return createDefault();
            try
            {
                string json = ReadBoundedText(path);
                return JsonSerializer.Deserialize<T>(json) ?? throw new InvalidDataException($"JSON root null: {path}");
            }
            catch (Exception error) when (IsReadFailure(error))
            {
                string backup = path + ".previous";
                if (File.Exists(backup))
                {
                    try
                    {
                        string backupJson = ReadBoundedText(backup);
                        if (JsonSerializer.Deserialize<T>(backupJson) is { } recovered)
                        {
                            System.Diagnostics.Debug.WriteLine($"Recovered {Path.GetFileName(path)} from backup after error: {error.Message}");
                            return recovered;
                        }
                    }
                    catch (Exception backupError) when (IsReadFailure(backupError))
                    {
                        System.Diagnostics.Debug.WriteLine($"Backup recovery failed for {backup}: {backupError.Message}");
                    }
                }
                System.Diagnostics.Debug.WriteLine($"Failed to read {Path.GetFileName(path)}: {error.Message}");
                if (throwOnUnrecoverableCorruption) throw;
                return createDefault();
            }
        }

        private Dictionary<string, WallpaperMetadata> ReadMetadata()
        {
            try
            {
                var metadata = ReadJsonWithFallback<Dictionary<string, WallpaperMetadata>>(
                    _metadataFilePath, () => new Dictionary<string, WallpaperMetadata>(StringComparer.OrdinalIgnoreCase), throwOnUnrecoverableCorruption: true);
                if (metadata.Values.Any(item => item is null))
                    throw new InvalidDataException("壁纸元数据格式有误。");
                var normalized = new Dictionary<string, WallpaperMetadata>(StringComparer.OrdinalIgnoreCase);
                foreach (var (k, v) in metadata) normalized[k] = v.NormalizeLegacy();
                return normalized;
            }
            catch (FileNotFoundException) { return new Dictionary<string, WallpaperMetadata>(StringComparer.OrdinalIgnoreCase); }
        }

        private Dictionary<string, WallpaperMetadata> LoadAllMetadata()
        {
            lock (_metadataLock)
            {
                try { return ReadMetadata(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
                {
                    Console.WriteLine($"Error reading metadata: {error.Message}");
                    return new Dictionary<string, WallpaperMetadata>(StringComparer.OrdinalIgnoreCase);
                }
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
            catch (Exception ex) when (IsReadFailure(ex))
            {
                System.Diagnostics.Debug.WriteLine($"FavoritesService.GetAlias failed: {ex.Message}");
            }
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
                }, keepBackup: true);
                OnDataChanged("metadata");
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                System.Diagnostics.Debug.WriteLine($"FavoritesService.SetAlias failed: {ex.Message}");
            }
        }

        public IReadOnlyDictionary<string, WallpaperMetadata> SetDisplayNames(
            IReadOnlyDictionary<string, (string? Previous, string? Name)> changes)
        {
            if (changes.Count == 0)
            {
                lock (_metadataLock) return ReadMetadata();
            }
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
                if (dict.TryGetValue(projectJsonPath, out var meta))
                {
                    var (rating, source) = meta.ResolveRefinedRating();
                    return rating == ArchiveRating.Adult && source == Services.RatingSource.Manual;
                }
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                System.Diagnostics.Debug.WriteLine($"FavoritesService.IsR18 failed: {ex.Message}");
            }
            return false;
        }

        public void SetR18(string projectJsonPath, bool isR18)
        {
            SetR18Batch([projectJsonPath], isR18);
        }

        public void SetR18Batch(IEnumerable<string> projectJsonPaths, bool isR18)
        {
            SetRefinedRatingBatch(projectJsonPaths.Select(p =>
                (p, isR18 ? (ArchiveRating?)ArchiveRating.Adult : null, isR18 ? (RatingSource?)Services.RatingSource.Manual : null)));
        }

        public void SetRefinedRatingBatch(IEnumerable<(string ProjectJsonPath, ArchiveRating? Rating, RatingSource? Source)> changes)
        {
            if (UpdateMetadata(dict =>
            {
                bool changed = false;
                foreach (var (projectJsonPath, rating, source) in changes)
                {
                    if (string.IsNullOrWhiteSpace(projectJsonPath)) continue;
                    var key = WorkshopWallpaperReference.ExistingKey(dict, projectJsonPath);
                    var existing = dict.GetValueOrDefault(key) ?? EmptyMetadata;
                    var updated = existing.WithRefinedRating(rating, source);
                    if (updated == existing) continue;
                    dict[key] = updated;
                    changed = true;
                }
                return changed;
            }, keepBackup: true) is not null)
                OnDataChanged("metadata");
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
            catch (Exception ex) when (IsReadFailure(ex))
            {
                System.Diagnostics.Debug.WriteLine($"FavoritesService.GetGroups failed: {ex.Message}");
            }
            return null;
        }

        public void AddGroupToWallpaper(string projectJsonPath, string groupName) =>
            AddGroupToWallpapers([projectJsonPath], groupName);

        public void AddGroupToWallpapers(IEnumerable<string> projectJsonPaths, string groupName)
        {
            if (string.IsNullOrWhiteSpace(groupName)) return;
            try
            {
                if (UpdateMetadata(dict =>
                {
                    bool changed = false;
                    foreach (var projectJsonPath in projectJsonPaths)
                    {
                        if (string.IsNullOrWhiteSpace(projectJsonPath)) continue;
                        var key = WorkshopWallpaperReference.ExistingKey(dict, projectJsonPath);
                        var existing = dict.GetValueOrDefault(key) ?? EmptyMetadata;
                        var groups = existing.Groups is not null ? new List<string>(existing.Groups) : [];
                        if (groups.Contains(groupName)) continue;
                        groups.Add(groupName);
                        dict[key] = existing with { Groups = groups };
                        changed = true;
                    }
                    return changed;
                }, keepBackup: true) is not null)
                    OnDataChanged("metadata");
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                System.Diagnostics.Debug.WriteLine($"FavoritesService.AddGroupToWallpapers failed: {ex.Message}");
            }
        }

        public void RemoveGroupFromWallpaper(string projectJsonPath, string groupName) =>
            RemoveGroupFromWallpapers([projectJsonPath], groupName);

        public void RemoveGroupFromWallpapers(IEnumerable<string> projectJsonPaths, string groupName)
        {
            if (string.IsNullOrWhiteSpace(groupName)) return;
            try
            {
                if (UpdateMetadata(dict =>
                {
                    bool changed = false;
                    foreach (var projectJsonPath in projectJsonPaths)
                    {
                        if (string.IsNullOrWhiteSpace(projectJsonPath)) continue;
                        var key = WorkshopWallpaperReference.ExistingKey(dict, projectJsonPath);
                        if (!dict.TryGetValue(key, out var existing) || existing.Groups is not { } existingGroups) continue;
                        var groups = new List<string>(existingGroups);
                        if (!groups.Remove(groupName)) continue;
                        dict[key] = existing with { Groups = groups.Count > 0 ? groups : null };
                        changed = true;
                    }
                    return changed;
                }, keepBackup: true) is not null)
                    OnDataChanged("metadata");
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                System.Diagnostics.Debug.WriteLine($"FavoritesService.RemoveGroupFromWallpapers failed: {ex.Message}");
            }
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
                }, keepBackup: true) is not null)
                    OnDataChanged("metadata");
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                System.Diagnostics.Debug.WriteLine($"FavoritesService.ClearGroupsFromWallpaper failed: {ex.Message}");
            }
        }

        private List<string> LoadGroups(bool strict = false) =>
            ReadJsonWithFallback<List<string>>(_groupsFilePath, () => new List<string>(), strict);

        private bool SaveGroups(List<string> groups)
        {
            try
            {
                ClassificationStore.WriteAtomic(_groupsFilePath, JsonSerializer.Serialize(groups), keepBackup: true);
                return true;
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                System.Diagnostics.Debug.WriteLine($"Error saving groups: {ex.Message}");
                return false;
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
                var groups = LoadGroups(strict: true);
                if (!groups.Contains(groupName))
                {
                    groups.Add(groupName);
                    if (SaveGroups(groups))
                        OnDataChanged("groups");
                }
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                System.Diagnostics.Debug.WriteLine($"Error adding group: {ex.Message}");
            }
        }

        public void RemoveGroup(string groupName)
        {
            var groups = LoadGroups(strict: true);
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
            }, keepBackup: true) is not null;

            if (removedGroup) ClassificationStore.WriteAtomic(_groupsFilePath, JsonSerializer.Serialize(groups), keepBackup: true);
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

                var groups = LoadGroups(strict: true);
                if (groups.Contains(oldGroupName))
                {
                    // 从分组列表中移除旧名称并添加新名称
                    groups.Remove(oldGroupName);
                    if (!groups.Contains(newGroupName))
                    {
                        groups.Add(newGroupName);
                    }
                    if (!SaveGroups(groups))
                        return;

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
                    }, keepBackup: true);

                    OnDataChanged("groups");
                }
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                System.Diagnostics.Debug.WriteLine($"Error renaming group: {ex.Message}");
            }
        }

        // 批量加载方法：单次磁盘读取后内存查找，避免在循环中反复重读 JSON
        public HashSet<string> GetFavoritesSet() =>
            new HashSet<string>(ReadJsonWithFallback<List<string>>(_favoritesFilePath, () => new List<string>(), throwOnUnrecoverableCorruption: false), StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, string> GetAllCategoryMap()
        {
            var raw = ReadJsonWithFallback<Dictionary<string, string>>(_categoriesFilePath, () => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), throwOnUnrecoverableCorruption: false);
            var normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in raw) normalized[k] = v;
            return normalized;
        }

        public Dictionary<string, WallpaperMetadata> GetAllMetadataMap()
        {
            return LoadAllMetadata();
        }

        public List<string> GetFavorites() =>
            ReadJsonWithFallback<List<string>>(_favoritesFilePath, () => new List<string>(), throwOnUnrecoverableCorruption: false);

        public void AddFavorite(string projectJsonPath)
        {
            try
            {
                List<string> favorites = ReadJsonWithFallback<List<string>>(_favoritesFilePath, () => new List<string>(), throwOnUnrecoverableCorruption: true);
                if (!favorites.Contains(projectJsonPath) && !favorites.Contains(WorkshopWallpaperReference.ForPath(projectJsonPath)))
                {
                    favorites.Add(projectJsonPath);
                    if (SaveFavorites(favorites))
                        OnDataChanged("favorites");
                }
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                System.Diagnostics.Debug.WriteLine($"Error adding favorite: {ex.Message}");
            }
        }

        public void RemoveFavorite(string projectJsonPath)
        {
            try
            {
                List<string> favorites = ReadJsonWithFallback<List<string>>(_favoritesFilePath, () => new List<string>(), throwOnUnrecoverableCorruption: true);
                string reference = WorkshopWallpaperReference.ForPath(projectJsonPath);
                if (favorites.RemoveAll(item => item == projectJsonPath || item == reference) > 0)
                {
                    if (SaveFavorites(favorites))
                        OnDataChanged("favorites");
                }
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                System.Diagnostics.Debug.WriteLine($"Error removing favorite: {ex.Message}");
            }
        }

        public bool IsFavorite(string projectJsonPath)
        {
            try
            {
                List<string> favorites = GetFavorites();
                return favorites.Contains(projectJsonPath) || favorites.Contains(WorkshopWallpaperReference.ForPath(projectJsonPath));
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                System.Diagnostics.Debug.WriteLine($"Error checking favorite: {ex.Message}");
                return false;
            }
        }

        public List<string> GetCategories()
        {
            var categoriesData = GetAllCategoryMap();
            return new List<string>(categoriesData.Values.Distinct());
        }

        public string GetCategory(string projectJsonPath)
        {
            var categoriesData = GetAllCategoryMap();
            if (categoriesData.TryGetValue(
                    WorkshopWallpaperReference.ExistingKey(categoriesData, projectJsonPath), out var category))
            {
                return category;
            }
            return "All";
        }

        public void SetCategory(string projectJsonPath, string category)
        {
            try
            {
                var raw = ReadJsonWithFallback<Dictionary<string, string>>(
                    _categoriesFilePath, () => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), throwOnUnrecoverableCorruption: true);
                var categoriesData = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (k, v) in raw) categoriesData[k] = v;
                categoriesData[WorkshopWallpaperReference.ExistingKey(categoriesData, projectJsonPath)] = category;
                if (SaveCategories(categoriesData))
                    OnDataChanged("categories");
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                System.Diagnostics.Debug.WriteLine($"Error setting category: {ex.Message}");
            }
        }

        private bool SaveFavorites(List<string> favorites)
        {
            try
            {
                ClassificationStore.WriteAtomic(_favoritesFilePath, JsonSerializer.Serialize(favorites), keepBackup: true);
                return true;
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                System.Diagnostics.Debug.WriteLine($"Error saving favorites: {ex.Message}");
                return false;
            }
        }

        private bool SaveCategories(Dictionary<string, string> categoriesData)
        {
            try
            {
                ClassificationStore.WriteAtomic(_categoriesFilePath, JsonSerializer.Serialize(categoriesData), keepBackup: true);
                return true;
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                System.Diagnostics.Debug.WriteLine($"Error saving categories: {ex.Message}");
                return false;
            }
        }
    }
}
