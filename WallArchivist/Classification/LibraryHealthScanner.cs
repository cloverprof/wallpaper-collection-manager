using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Enumeration;
using System.Text.Json;
using WallArchivist.Services;

namespace WallArchivist.Classification;

internal readonly record struct LibraryHealthScanProgress(int Completed, int Total);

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
        CancellationToken cancellation = default,
        IProgress<LibraryHealthScanProgress>? progress = null)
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

        // 1. Collect deduplicated workshop subdirectories first so progress has an exact denominator
        var scannedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dirList = new List<string>();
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
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
                if (scannedDirs.Add(fullDir))
                    dirList.Add(fullDir);
            }
        }

        int totalSteps = dirList.Count + loadedWallpapers.Count;
        int completedSteps = 0;
        long lastReportTick = 0;
        int stepQuantum = Math.Max(1, totalSteps / 40);

        void ReportProgress(bool force = false)
        {
            if (progress is null || totalSteps <= 0) return;
            int done = Math.Min(Volatile.Read(ref completedSteps), totalSteps);
            if (force)
            {
                progress.Report(new LibraryHealthScanProgress(done, totalSteps));
                return;
            }
            if (done % stepQuantum != 0) return;
            long now = Environment.TickCount64;
            long prev = Volatile.Read(ref lastReportTick);
            if (now - prev >= 50 && Interlocked.CompareExchange(ref lastReportTick, now, prev) == prev)
                progress.Report(new LibraryHealthScanProgress(done, totalSteps));
        }

        ReportProgress(force: true);

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8),
            CancellationToken = cancellation
        };

        // 1b. Validate project.json in parallel (single FileStream open per folder + zero-DOM Utf8JsonReader)
        var corrupt = new ConcurrentBag<HealthIssueItem>();
        Parallel.ForEach(dirList, parallelOptions, fullDir =>
        {
            cancellation.ThrowIfCancellationRequested();
            string folderName = Path.GetFileName(fullDir);
            string? workshopId = ClassificationReviewQueue.IsWorkshopId(folderName) ? folderName : null;
            string projectPath = Path.Combine(fullDir, "project.json");
            if (TryValidateProjectJson(projectPath, out string? errorDetail, out string? issuePath))
            {
                // Valid project.json
            }
            else if (errorDetail is not null)
            {
                corrupt.Add(new HealthIssueItem(folderName, errorDetail, issuePath ?? fullDir, workshopId));
            }
            Interlocked.Increment(ref completedSteps);
            ReportProgress();
        });

        // 2. Missing previews & disk size breakdown in parallel (zero-FileInfo FileSystemEnumerable fallback)
        var missingPreviews = new List<HealthIssueItem>();
        var sizedList = new List<LargeWallpaperEntry>(loadedWallpapers.Count);
        var byType = new Dictionary<string, (int Count, long Bytes)>(StringComparer.OrdinalIgnoreCase);
        long totalBytes = 0;
        object mergeLock = new();

        Parallel.ForEach(
            loadedWallpapers,
            parallelOptions,
            () => (
                Missing: new List<HealthIssueItem>(),
                Sized: new List<LargeWallpaperEntry>(),
                ByType: new Dictionary<string, (int Count, long Bytes)>(StringComparer.OrdinalIgnoreCase),
                Bytes: 0L),
            (wp, _, local) =>
            {
                cancellation.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(wp.PreviewPath) || !File.Exists(wp.PreviewPath))
                {
                    local.Missing.Add(new HealthIssueItem(
                        wp.DisplayName,
                        string.IsNullOrWhiteSpace(wp.PreviewPath) ? UiText.Get("未声明预览图") : UiText.Get("预览图文件不存在"),
                        wp.ProjectJsonPath,
                        wp.WorkshopId));
                }

                long bytes = wp.ProjectJsonPath is { Length: > 0 } p && knownDiskSizes.TryGetValue(p, out var known) && known > 0
                    ? known
                    : wp.CachedDiskBytes;
                if (bytes <= 0 && wp.ProjectJsonPath is { Length: > 0 } p2)
                    bytes = MeasureWallpaperBytesFast(p2, cancellation);
                if (bytes > 0) local.Bytes += bytes;

                string type = string.IsNullOrWhiteSpace(wp.WallpaperType) ? "other" : wp.WallpaperType.Trim().ToLowerInvariant();
                local.ByType[type] = local.ByType.TryGetValue(type, out var acc)
                    ? (acc.Count + 1, acc.Bytes + Math.Max(0, bytes))
                    : (1, Math.Max(0, bytes));

                if (bytes > 0)
                    local.Sized.Add(new LargeWallpaperEntry(wp.DisplayName, type, bytes, wp.ProjectJsonPath, wp.WorkshopId));

                Interlocked.Increment(ref completedSteps);
                ReportProgress();
                return local;
            },
            local =>
            {
                lock (mergeLock)
                {
                    if (local.Missing.Count > 0) missingPreviews.AddRange(local.Missing);
                    if (local.Sized.Count > 0) sizedList.AddRange(local.Sized);
                    totalBytes += local.Bytes;
                    foreach (var (type, stats) in local.ByType)
                    {
                        byType[type] = byType.TryGetValue(type, out var acc)
                            ? (acc.Count + stats.Count, acc.Bytes + stats.Bytes)
                            : stats;
                    }
                }
            });

        ReportProgress(force: true);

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
                    var contents = JsonSerializer.Deserialize(plFs, DefaultCompactJsonContext.Default.DictionaryStringListWallpaperInfo);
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
                var records = DeserializeFile(manualPath, ClassificationJsonContext.WebIndented.DictionaryStringWallpaperTagOverrides);
                if (records is not null)
                {
                    int before = records.Count;
                    var kept = records.Where(p => !manualKeys.Contains(p.Key))
                        .ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
                    int diff = before - kept.Count;
                    if (diff > 0)
                    {
                        ClassificationStore.WriteAtomic(manualPath, JsonSerializer.Serialize(kept, ClassificationJsonContext.WebIndented.DictionaryStringWallpaperTagOverrides), keepBackup: true);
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
                var meta = DeserializeFile(metaPath, DefaultCompactJsonContext.Default.DictionaryStringWallpaperMetadata);
                if (meta is not null)
                {
                    int before = meta.Count;
                    var kept = meta.Where(p => !metaKeys.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value);
                    int diff = before - kept.Count;
                    if (diff > 0)
                    {
                        ClassificationStore.WriteAtomic(metaPath, JsonSerializer.Serialize(kept, DefaultCompactJsonContext.Default.DictionaryStringWallpaperMetadata), keepBackup: true);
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
                var favs = DeserializeFile(favPath, DefaultCompactJsonContext.Default.ListString);
                if (favs is not null)
                {
                    int diff = favs.RemoveAll(favKeys.Contains);
                    if (diff > 0)
                    {
                        ClassificationStore.WriteAtomic(favPath, JsonSerializer.Serialize(favs, DefaultCompactJsonContext.Default.ListString), keepBackup: true);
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
                var contents = DeserializeFile(plPath, DefaultCompactJsonContext.Default.DictionaryStringListWallpaperInfo);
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
                        ClassificationStore.WriteAtomic(plPath, JsonSerializer.Serialize(contents, DefaultCompactJsonContext.Default.DictionaryStringListWallpaperInfo), keepBackup: true);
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
                    ClassificationStore.WriteAtomic(themePath, JsonSerializer.Serialize(kept, AppStoresJsonContext.WebIndented.DictionaryStringWallpaperThemeOverride), keepBackup: true);
                    removed += diff;
                }
            }
        }

        return removed;
    }

    private static bool TryValidateProjectJson(string projectPath, out string? errorDetail, out string? issuePath)
    {
        errorDetail = null;
        issuePath = projectPath;
        byte[]? rented = null;
        try
        {
            using var stream = new FileStream(
                projectPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                FileOptions.SequentialScan);
            long length = stream.Length;
            if (length == 0)
            {
                errorDetail = UiText.Get("project.json 为空（0 字节）");
                return false;
            }
            if (length > MaxProjectJsonBytes)
            {
                errorDetail = UiText.Get("project.json 超过 2 MB 上限");
                return false;
            }

            int expected = (int)length;
            rented = ArrayPool<byte>.Shared.Rent(expected);
            int offset = 0;
            while (offset < expected)
            {
                int read = stream.Read(rented, offset, expected - offset);
                if (read == 0) break;
                offset += read;
            }
            if (offset == 0)
            {
                errorDetail = UiText.Get("project.json 为空（0 字节）");
                return false;
            }

            ReadOnlySpan<byte> span = rented.AsSpan(0, offset);
            if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
                span = span[3..];

            var reader = new Utf8JsonReader(span);
            if (!reader.Read())
                throw new JsonException("Empty JSON");
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                errorDetail = UiText.Get("project.json 根节点不是有效对象");
                return false;
            }
            while (reader.Read()) { }
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            issuePath = Path.GetDirectoryName(projectPath);
            errorDetail = UiText.Get("缺少 project.json");
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            errorDetail = UiText.Format($"project.json 无法解析：{ex.Message}");
            return false;
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static long MeasureWallpaperBytesFast(string projectJsonPath, CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(projectJsonPath) || !File.Exists(projectJsonPath)) return 0;
        string? directory = Path.GetDirectoryName(projectJsonPath);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return 0;

        try
        {
            long total = 0;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            var entries = new FileSystemEnumerable<long>(
                directory,
                (ref FileSystemEntry entry) => entry.Length,
                options)
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory
            };
            int seen = 0;
            foreach (long len in entries)
            {
                if ((++seen & 0xFF) == 0)
                    cancellation.ThrowIfCancellationRequested();
                if (len > 0) total += len;
            }
            return total;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static T? DeserializeFile<T>(string path, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> jsonTypeInfo)
    {
        using var fs = File.OpenRead(path);
        return JsonSerializer.Deserialize(fs, jsonTypeInfo);
    }
}
