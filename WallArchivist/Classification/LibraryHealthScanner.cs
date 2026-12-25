using System.IO;
using System.Text.Json;
using WallArchivist.Services;

namespace WallArchivist.Classification;

internal enum OrphanRecordSource
{
    ManualTagOverride,
    Metadata,
    Favorite,
    PlaylistItem,
    ThemeOverride
}

internal sealed record HealthIssueItem(
    string Title,
    string Detail,
    string? LocalPath,
    string? WorkshopId);

internal sealed record OrphanConfigRecord(
    OrphanRecordSource Source,
    string Key,
    string Label,
    string? PlaylistName = null);

internal sealed record LargeWallpaperEntry(
    string Title,
    string WallpaperType,
    long Bytes,
    string? ProjectJsonPath,
    string? WorkshopId);

internal sealed record TypeStorageBreakdown(
    string WallpaperType,
    int Count,
    long Bytes);

internal sealed record LibraryHealthReport(
    int TotalWallpapers,
    long TotalLibraryBytes,
    int WorkshopRootCount,
    bool WallpaperEngineDetected,
    HealthIssueItem[] CorruptProjects,
    HealthIssueItem[] MissingPreviews,
    OrphanConfigRecord[] OrphanedRecords,
    LargeWallpaperEntry[] LargestWallpapers,
    TypeStorageBreakdown[] SizeByType);

internal static class LibraryHealthScanner
{
    private const long MaxProjectJsonBytes = 2L * 1024 * 1024;

    public static LibraryHealthReport Scan(
        IReadOnlyList<WallpaperInfo> loadedWallpapers,
        IReadOnlyList<string> workshopRoots,
        string profileDirectory,
        IReadOnlyDictionary<string, WallpaperTagOverrides> manualOverrides,
        IReadOnlyDictionary<string, long> knownDiskSizes,
        string? wallpaperEngineExe,
        CancellationToken cancellation = default)
    {
        var activePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var activeRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var activeIdentities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var activeThemeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var wp in loadedWallpapers)
        {
            if (wp.ProjectJsonPath is { Length: > 0 } p)
            {
                activePaths.Add(p);
                try { activePaths.Add(Path.GetFullPath(p)); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    System.Diagnostics.Debug.WriteLine($"LibraryHealthScanner skipped non-canonical path '{p}': {ex.Message}");
                }
            }
            string wsRef = WorkshopWallpaperReference.ForWallpaper(wp);
            if (!string.IsNullOrWhiteSpace(wsRef)) activeRefs.Add(wsRef);
            if (ClassificationFolderCover.IdentityOf(wp) is { Length: > 0 } id) activeIdentities.Add(id);
            if (WallpaperThemeKey.FromWallpaper(wp) is { Length: > 0 } themeKey) activeThemeKeys.Add(themeKey);
        }

        bool IsActive(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return false;
            if (activePaths.Contains(key) || activeRefs.Contains(key) || activeIdentities.Contains(key) || activeThemeKeys.Contains(key))
                return true;
            string wsRef = WorkshopWallpaperReference.ForPath(key);
            if (activeRefs.Contains(wsRef) || activeIdentities.Contains(wsRef)) return true;
            return WallpaperThemeKey.FromPath(key) is { Length: > 0 } tk && activeThemeKeys.Contains(tk);
        }

        // 1. Scan workshop roots for missing / corrupt project.json (strictly read-only)
        var corrupt = new List<HealthIssueItem>();
        var scannedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int validRoots = 0;
        foreach (string root in workshopRoots)
        {
            cancellation.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            validRoots++;
            IEnumerable<string> subdirs;
            try { subdirs = Directory.EnumerateDirectories(root); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            foreach (string dir in subdirs)
            {
                cancellation.ThrowIfCancellationRequested();
                string fullDir;
                try { fullDir = Path.GetFullPath(dir); }
                catch { continue; }
                if (!scannedDirs.Add(fullDir)) continue;

                string folderName = Path.GetFileName(fullDir);
                string? workshopId = ClassificationReviewQueue.IsWorkshopId(folderName) ? folderName : null;
                string projectPath = Path.Combine(fullDir, "project.json");
                if (!File.Exists(projectPath))
                {
                    corrupt.Add(new HealthIssueItem(folderName, UiText.Get("缺少 project.json"), fullDir, workshopId));
                    continue;
                }
                try
                {
                    var info = new FileInfo(projectPath);
                    if (info.Length == 0)
                    {
                        corrupt.Add(new HealthIssueItem(folderName, UiText.Get("project.json 为空（0 字节）"), projectPath, workshopId));
                        continue;
                    }
                    if (info.Length > MaxProjectJsonBytes)
                    {
                        corrupt.Add(new HealthIssueItem(folderName, UiText.Get("project.json 超过 2 MB 上限"), projectPath, workshopId));
                        continue;
                    }
                    using var stream = new FileStream(projectPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var doc = JsonDocument.Parse(stream);
                    if (doc.RootElement.ValueKind != JsonValueKind.Object)
                        corrupt.Add(new HealthIssueItem(folderName, UiText.Get("project.json 根节点不是有效对象"), projectPath, workshopId));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    corrupt.Add(new HealthIssueItem(folderName, UiText.Format($"project.json 无法解析：{ex.Message}"), projectPath, workshopId));
                }
            }
        }

        // 2. Missing previews & disk size breakdown
        var missingPreviews = new List<HealthIssueItem>();
        var sizedList = new List<LargeWallpaperEntry>(loadedWallpapers.Count);
        var byType = new Dictionary<string, (int Count, long Bytes)>(StringComparer.OrdinalIgnoreCase);
        long totalBytes = 0;

        foreach (var wp in loadedWallpapers)
        {
            cancellation.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(wp.PreviewPath) || !File.Exists(wp.PreviewPath))
            {
                missingPreviews.Add(new HealthIssueItem(
                    wp.DisplayName,
                    string.IsNullOrWhiteSpace(wp.PreviewPath) ? UiText.Get("未声明预览图") : UiText.Get("预览图文件不存在"),
                    wp.ProjectJsonPath,
                    wp.WorkshopId));
            }

            long bytes = wp.ProjectJsonPath is { Length: > 0 } p && knownDiskSizes.TryGetValue(p, out var known) && known > 0
                ? known
                : wp.CachedDiskBytes;
            if (bytes <= 0 && wp.ProjectJsonPath is { Length: > 0 } p2)
                bytes = WallpaperDiskSize.MeasureWallpaperBytes(p2);
            if (bytes > 0) totalBytes += bytes;

            string type = string.IsNullOrWhiteSpace(wp.WallpaperType) ? "other" : wp.WallpaperType.Trim().ToLowerInvariant();
            byType[type] = byType.TryGetValue(type, out var acc) ? (acc.Count + 1, acc.Bytes + Math.Max(0, bytes)) : (1, Math.Max(0, bytes));

            if (bytes > 0)
                sizedList.Add(new LargeWallpaperEntry(wp.DisplayName, type, bytes, wp.ProjectJsonPath, wp.WorkshopId));
        }

        var largest = sizedList.OrderByDescending(x => x.Bytes).Take(20).ToArray();
        var breakdown = byType
            .Select(pair => new TypeStorageBreakdown(pair.Key, pair.Value.Count, pair.Value.Bytes))
            .OrderByDescending(x => x.Bytes)
            .ThenByDescending(x => x.Count)
            .ToArray();

        // 3. Orphaned local config records (strictly read-only inspection)
        var orphans = new List<OrphanConfigRecord>();
        foreach (var (identity, _) in manualOverrides)
        {
            if (!IsActive(identity))
                orphans.Add(new OrphanConfigRecord(OrphanRecordSource.ManualTagOverride, identity, UiText.Format($"手动标签 · {identity}")));
        }

        if (Directory.Exists(profileDirectory))
        {
            var favService = new FavoritesService(profileDirectory);
            foreach (var (key, meta) in favService.GetAllMetadataMap())
            {
                if (!IsActive(key))
                {
                    string hint = meta.DisplayNameOverride ?? meta.Alias ?? key;
                    orphans.Add(new OrphanConfigRecord(OrphanRecordSource.Metadata, key, UiText.Format($"壁纸元数据 · {hint}")));
                }
            }
            foreach (string favKey in favService.GetFavorites())
            {
                if (!IsActive(favKey))
                    orphans.Add(new OrphanConfigRecord(OrphanRecordSource.Favorite, favKey, UiText.Format($"本地收藏 · {favKey}")));
            }

            foreach (var (themeKey, _) in WallpaperThemeOverrideStore.ReadFileOrEmpty(profileDirectory))
            {
                if (!IsActive(themeKey))
                    orphans.Add(new OrphanConfigRecord(OrphanRecordSource.ThemeOverride, themeKey, UiText.Format($"壁纸主题设置 · {themeKey}")));
            }

            string playlistContentsPath = Path.Combine(profileDirectory, "playlist_contents.json");
            if (File.Exists(playlistContentsPath))
            {
                try
                {
                    using var plFs = File.OpenRead(playlistContentsPath);
                    var contents = JsonSerializer.Deserialize<Dictionary<string, List<WallpaperInfo>>>(plFs);
                    if (contents is not null)
                    {
                        foreach (var (plName, items) in contents)
                        {
                            if (items is null) continue;
                            foreach (var item in items)
                            {
                                string key = item.ProjectJsonPath ?? WorkshopWallpaperReference.ForWallpaper(item);
                                if (!IsActive(key))
                                {
                                    string label = string.IsNullOrWhiteSpace(item.Title) ? key : item.Title;
                                    orphans.Add(new OrphanConfigRecord(OrphanRecordSource.PlaylistItem, key,
                                        UiText.Format($"播放列表「{plName}」· {label}"), plName));
                                }
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    System.Diagnostics.Debug.WriteLine($"Health scan skipped playlist_contents.json: {ex.Message}");
                }
            }
        }

        return new LibraryHealthReport(
            loadedWallpapers.Count,
            totalBytes,
            validRoots,
            !string.IsNullOrWhiteSpace(wallpaperEngineExe) && File.Exists(wallpaperEngineExe),
            corrupt.OrderBy(c => c.Title, StringComparer.OrdinalIgnoreCase).ToArray(),
            missingPreviews.OrderBy(m => m.Title, StringComparer.OrdinalIgnoreCase).ToArray(),
            orphans.ToArray(),
            largest,
            breakdown);
    }

    /// <summary>
    /// Safely removes ONLY user-selected orphaned JSON config records in the profile directory.
    /// Creates .previous backups via WriteAtomic and NEVER touches wallpaper files on disk.
    /// </summary>
    public static int CleanupOrphanRecords(string profileDirectory, IReadOnlyList<OrphanConfigRecord> selected)
    {
        if (selected.Count == 0 || !Directory.Exists(profileDirectory)) return 0;
        int removed = 0;

        var manualKeys = selected.Where(r => r.Source == OrphanRecordSource.ManualTagOverride)
            .Select(r => r.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (manualKeys.Count > 0)
        {
            string manualPath = Path.Combine(profileDirectory, "classification.manual.json");
            if (File.Exists(manualPath))
            {
                var records = DeserializeFile<Dictionary<string, WallpaperTagOverrides>>(
                    manualPath, ClassificationRules.JsonOptions);
                if (records is not null)
                {
                    int before = records.Count;
                    var kept = records.Where(p => !manualKeys.Contains(p.Key))
                        .ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
                    int diff = before - kept.Count;
                    if (diff > 0)
                    {
                        ClassificationStore.WriteAtomic(manualPath, JsonSerializer.Serialize(kept, ClassificationRules.JsonOptions), keepBackup: true);
                        removed += diff;
                    }
                }
            }
        }

        var metaKeys = selected.Where(r => r.Source == OrphanRecordSource.Metadata)
            .Select(r => r.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (metaKeys.Count > 0)
        {
            string metaPath = Path.Combine(profileDirectory, "metadata.json");
            if (File.Exists(metaPath))
            {
                var meta = DeserializeFile<Dictionary<string, WallpaperMetadata>>(metaPath);
                if (meta is not null)
                {
                    int before = meta.Count;
                    var kept = meta.Where(p => !metaKeys.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value);
                    int diff = before - kept.Count;
                    if (diff > 0)
                    {
                        ClassificationStore.WriteAtomic(metaPath, JsonSerializer.Serialize(kept), keepBackup: true);
                        removed += diff;
                    }
                }
            }
        }

        var favKeys = selected.Where(r => r.Source == OrphanRecordSource.Favorite)
            .Select(r => r.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (favKeys.Count > 0)
        {
            string favPath = Path.Combine(profileDirectory, "favorites.json");
            if (File.Exists(favPath))
            {
                var favs = DeserializeFile<List<string>>(favPath);
                if (favs is not null)
                {
                    int diff = favs.RemoveAll(favKeys.Contains);
                    if (diff > 0)
                    {
                        ClassificationStore.WriteAtomic(favPath, JsonSerializer.Serialize(favs), keepBackup: true);
                        removed += diff;
                    }
                }
            }
        }

        var playlistTargets = selected.Where(r => r.Source == OrphanRecordSource.PlaylistItem).ToArray();
        if (playlistTargets.Length > 0)
        {
            string plPath = Path.Combine(profileDirectory, "playlist_contents.json");
            if (File.Exists(plPath))
            {
                var contents = DeserializeFile<Dictionary<string, List<WallpaperInfo>>>(plPath);
                if (contents is not null)
                {
                    int diff = 0;
                    foreach (var group in playlistTargets.GroupBy(t => t.PlaylistName ?? "", StringComparer.Ordinal))
                    {
                        if (!contents.TryGetValue(group.Key, out var items) || items is null) continue;
                        var keys = group.Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                        diff += items.RemoveAll(item =>
                            keys.Contains(item.ProjectJsonPath ?? "")
                            || keys.Contains(WorkshopWallpaperReference.ForWallpaper(item)));
                    }
                    if (diff > 0)
                    {
                        ClassificationStore.WriteAtomic(plPath, JsonSerializer.Serialize(contents), keepBackup: true);
                        removed += diff;
                    }
                }
            }
        }

        var themeKeys = selected.Where(r => r.Source == OrphanRecordSource.ThemeOverride)
            .Select(r => r.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (themeKeys.Count > 0)
        {
            string themePath = Path.Combine(profileDirectory, WallpaperThemeOverrideStore.FileName);
            if (File.Exists(themePath))
            {
                var records = WallpaperThemeOverrideStore.ReadFileOrEmpty(profileDirectory);
                int before = records.Count;
                var kept = records.Where(p => !themeKeys.Contains(p.Key))
                    .ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
                int diff = before - kept.Count;
                if (diff > 0)
                {
                    ClassificationStore.WriteAtomic(themePath, JsonSerializer.Serialize(kept, ClassificationRules.JsonOptions), keepBackup: true);
                    removed += diff;
                }
            }
        }

        return removed;
    }

    private static T? DeserializeFile<T>(string path, JsonSerializerOptions? options = null)
    {
        using var fs = File.OpenRead(path);
        return JsonSerializer.Deserialize<T>(fs, options);
    }
}
