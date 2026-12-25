using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace WallArchivist.Services
{
    public class WallpaperInfo
    {
        public string? Title { get; set; }
        public string? PreviewPath { get; set; }
        public string? ProjectJsonPath { get; set; }
        public string? ThemeColor { get; set; }
        public string? Category { get; set; }
        public bool IsFavorite { get; set; }
        public string? WorkshopId { get; init; }
        public string? WallpaperType { get; init; }
        public string? ProjectAuthor { get; init; }
        public string[] WorkshopTags { get; init; } = [];
        internal WallpaperContentRating ProjectRating { get; init; }
        internal WallpaperContentRating WorkshopRating { get; set; }
        internal WallpaperContentRating RawWorkshopRating =>
            WallpaperContentRatings.Stricter(ProjectRating, WorkshopRating);
        internal ArchiveRating WorkshopMappedRating =>
            WallpaperContentRatings.ToArchiveRating(RawWorkshopRating);
        internal ArchiveRating? RefinedRating { get; set; }
        internal RatingSource? RatingSource { get; set; }
        internal ArchiveRating EffectiveArchiveRating =>
            WallpaperContentRatings.ResolveEffectiveRating(RawWorkshopRating, RefinedRating, RatingSource);
        internal RatingSource? EffectiveRatingSource =>
            WallpaperContentRatings.ResolveEffectiveRatingSource(RawWorkshopRating, RefinedRating, RatingSource);
        internal bool IsRatingRefined => EffectiveArchiveRating != WorkshopMappedRating;
        internal WallpaperContentRating EffectiveRating =>
            WallpaperContentRatings.ToWorkshopRating(EffectiveArchiveRating);

        // 新增元数据字段（UI / 本地设置）
        public string? Alias { get; set; }
        internal string? DisplayNameOverride { get; set; }
        internal string? CustomDisplayName => WallpaperMetadata.ResolveDisplayName(Alias, DisplayNameOverride);
        internal string OriginalDisplayName => string.IsNullOrWhiteSpace(Title) ? UiText.Get("未命名壁纸") : Title;
        [JsonIgnore]
        public string DisplayName => CustomDisplayName ?? OriginalDisplayName;
        [JsonIgnore]
        public bool IsR18
        {
            get => RefinedRating == ArchiveRating.Adult && RatingSource == Services.RatingSource.Manual;
            set
            {
                if (value)
                {
                    RefinedRating = ArchiveRating.Adult;
                    RatingSource = Services.RatingSource.Manual;
                }
                else if (RefinedRating == ArchiveRating.Adult && RatingSource == Services.RatingSource.Manual)
                {
                    RefinedRating = null;
                    RatingSource = null;
                }
            }
        }
        public bool IsApproved { get; init; }
        internal uint LocalCreatedUnix { get; init; }
        internal uint LocalModifiedUnix { get; init; }
        public List<string>? Groups { get; set; }
        internal long CachedDiskBytes { get; set; }

        public override string ToString()
        {
            return DisplayName;
        }

        public override bool Equals(object? obj)
        {
            if (obj is WallpaperInfo other)
            {
                // 使用 ProjectJsonPath 作为唯一标识来判断壁纸是否相同
                return string.Equals(this.ProjectJsonPath, other.ProjectJsonPath, StringComparison.OrdinalIgnoreCase);
            }
            return false;
        }

        public override int GetHashCode()
        {
            // 使用 ProjectJsonPath 的哈希码，确保相同 ProjectJsonPath 的壁纸具有相同的哈希码
            return ProjectJsonPath?.GetHashCode(StringComparison.OrdinalIgnoreCase) ?? 0;
        }
    }

    public class ProjectJson
    {
        public string? title { get; set; }
        public string? preview { get; set; }
        public General? general { get; set; }
        public JsonElement type { get; set; }
        public JsonElement tags { get; set; }
        public JsonElement author { get; set; }
        public JsonElement preset { get; set; }
        public JsonElement contentrating { get; set; }
        public JsonElement approved { get; set; }
    }

    public class General
    {
        public Subtheme? subtheme { get; set; }
    }

    public class Subtheme
    {
        public string? schemecolor { get; set; }
    }

    public interface IWallpaperService
    {
        List<WallpaperInfo> ScanWallpapers(string workshopPath,
            IReadOnlyDictionary<string, WallpaperInfo>? loadedProjects = null,
            WallpaperScanCache? scanCache = null);
        event Action<string>? WallpaperSwitched;
        event Action<string, int>? WallpaperSwitchedOnMonitor;
        void SwitchWallpaper(string projectJsonPath, int monitorIndex = -1);
        Task<bool> SwitchWallpaperAsync(string projectJsonPath, int monitorIndex = -1, string? propertiesJson = null, CancellationToken cancellationToken = default);
        Task<bool> ApplyWallpaperPropertiesAsync(string propertiesJson, int monitorIndex = -1, CancellationToken cancellationToken = default);
        Task<bool> SendControlCommandAsync(string command, int monitorIndex = -1, CancellationToken cancellationToken = default);
        string? GetWallpaperEnginePath();
        string? GetWallpaperEngineConfigPath();
        void OpenWallpaperEngineMainWindow();
        Task OpenWallpaperConfigurationAsync(WallpaperInfo wallpaper);
    }

    public class WallpaperEngineService : IWallpaperService
    {
        private readonly ISteamLibraryService _steamLibraryService;
        private readonly SemaphoreSlim _configurationGate = new(1, 1);
        private int _configurationRequest;

        public WallpaperEngineService(ISteamLibraryService steamLibraryService)
        {
            _steamLibraryService = steamLibraryService;
        }

        public string? GetWallpaperEnginePath()
        {
            List<string> libraryPaths = _steamLibraryService.GetAllSteamLibraryPaths();
            foreach (string libraryPath in libraryPaths)
            {
                string potentialPath32 = Path.Combine(libraryPath, "steamapps", "common", "wallpaper_engine", "wallpaper32.exe");
                string potentialPath64 = Path.Combine(libraryPath, "steamapps", "common", "wallpaper_engine", "wallpaper64.exe");

                if (File.Exists(potentialPath32))
                {
                    return potentialPath32;
                }
                else if (File.Exists(potentialPath64))
                {
                    return potentialPath64;
                }
            }
            return null;
        }

        public List<WallpaperInfo> ScanWallpapers(string workshopPath,
            IReadOnlyDictionary<string, WallpaperInfo>? loadedProjects = null,
            WallpaperScanCache? scanCache = null)
        {
            List<WallpaperInfo> wallpapers = new List<WallpaperInfo>();

            try
            {
                string[] subdirectories = Directory.GetDirectories(workshopPath);
                Array.Sort(subdirectories, StringComparer.OrdinalIgnoreCase);

                if (scanCache is null)
                {
                    foreach (string dir in subdirectories)
                    {
                        if (ScanWallpaperDirectory(dir, loadedProjects, scanCache: null) is { } wallpaper)
                            wallpapers.Add(wallpaper);
                    }
                    return wallpapers;
                }

                var slots = new WallpaperInfo?[subdirectories.Length];
                System.Threading.Tasks.Parallel.For(0, subdirectories.Length,
                    new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 8 },
                    index => slots[index] = ScanWallpaperDirectory(subdirectories[index], loadedProjects, scanCache));
                foreach (var wallpaper in slots)
                    if (wallpaper is not null) wallpapers.Add(wallpaper);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error scanning wallpapers: {ex.Message}");
            }

            return wallpapers;
        }

        private const int MaxProjectJsonBytes = 2 * 1024 * 1024;

        private static string? ResolveSafePreviewPath(string dir, string? relativePreview)
        {
            if (string.IsNullOrWhiteSpace(relativePreview)) return null;
            try
            {
                if (Path.IsPathRooted(relativePreview)) return null;
                string rootFull = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                string candidate = Path.GetFullPath(Path.Combine(dir, relativePreview));
                if (!candidate.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                    return null;
                return File.Exists(candidate) ? candidate : null;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"Ignoring unsafe or invalid preview path in {dir}: {ex.Message}");
                return null;
            }
        }

        private static WallpaperInfo? ScanWallpaperDirectory(string dir,
            IReadOnlyDictionary<string, WallpaperInfo>? loadedProjects, WallpaperScanCache? scanCache)
        {
            try
            {
                string projectJsonPath = Path.Combine(dir, "project.json");
                var projectFile = new FileInfo(projectJsonPath);
                if (!projectFile.Exists || projectFile.Length == 0 || projectFile.Length > MaxProjectJsonBytes) return null;

                if (loadedProjects?.TryGetValue(projectJsonPath, out var existing) == true)
                {
                    if (scanCache is not null && existing.CachedDiskBytes <= 0)
                        existing.CachedDiskBytes = WallArchivist.Classification.WallpaperDiskSize.MeasureWallpaperBytes(projectJsonPath);
                    return existing;
                }

                string? workshopIdText = ulong.TryParse(Path.GetFileName(dir), out var workshopId)
                    ? workshopId.ToString() : null;

                long projectWriteTicks = projectFile.LastWriteTimeUtc.Ticks;
                long projectLength = projectFile.Length;
                long dirWriteTicks = scanCache is not null ? Directory.GetLastWriteTimeUtc(dir).Ticks : 0;
                uint localCreatedUnix = ToUnixSeconds(projectFile.CreationTimeUtc);
                uint localModifiedUnix = ToUnixSeconds(projectFile.LastWriteTimeUtc);

                if (scanCache is not null && scanCache.TryGet(projectJsonPath, out var cached)
                    && cached.ProjectWriteTicks == projectWriteTicks
                    && cached.ProjectFileLength == projectLength
                    && (string.IsNullOrEmpty(cached.PreviewPath) || File.Exists(cached.PreviewPath)))
                {
                    long totalBytes = cached.DirectoryWriteTicks == dirWriteTicks && cached.TotalBytes > 0
                        ? cached.TotalBytes
                        : WallArchivist.Classification.WallpaperDiskSize.MeasureWallpaperBytes(projectJsonPath);
                    bool isApproved;
                    if (cached.IsApproved is { } cachedApproved)
                    {
                        isApproved = cachedApproved;
                    }
                    else
                    {
                        isApproved = ReadApprovedFlag(projectJsonPath, cached.WorkshopTags ?? []);
                    }
                    if (totalBytes != cached.TotalBytes || cached.DirectoryWriteTicks != dirWriteTicks || cached.IsApproved is null)
                        scanCache.Set(projectJsonPath, cached with { DirectoryWriteTicks = dirWriteTicks, TotalBytes = totalBytes, IsApproved = isApproved });

                    return new WallpaperInfo
                    {
                        Title = cached.Title,
                        PreviewPath = cached.PreviewPath,
                        ProjectJsonPath = projectJsonPath,
                        ThemeColor = cached.ThemeColor,
                        WorkshopId = workshopIdText,
                        WallpaperType = InternWallpaperType(cached.WallpaperType),
                        ProjectAuthor = cached.ProjectAuthor,
                        ProjectRating = (WallpaperContentRating)cached.ProjectRating,
                        WorkshopTags = InternWorkshopTags(cached.WorkshopTags),
                        CachedDiskBytes = totalBytes,
                        IsApproved = isApproved,
                        LocalCreatedUnix = localCreatedUnix,
                        LocalModifiedUnix = localModifiedUnix
                    };
                }

                ProjectJson? projectJson;
                using (var projectFs = new FileStream(projectJsonPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                    projectJson = JsonSerializer.Deserialize<ProjectJson>(projectFs);
                if (projectJson is null) return null;

                string[] workshopTags = InternWorkshopTags(projectJson.tags.ValueKind == JsonValueKind.Array
                    ? projectJson.tags.EnumerateArray().Where(tag => tag.ValueKind == JsonValueKind.String)
                        .Select(tag => tag.GetString()!).ToArray() : []);
                string? wallpaperType = InternWallpaperType(projectJson.type.ValueKind == JsonValueKind.String
                    ? projectJson.type.GetString()
                    : projectJson.preset.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                        ? null : "preset");
                string? projectAuthor = projectJson.author.ValueKind == JsonValueKind.String
                    ? projectJson.author.GetString() : null;
                var projectRating = WallpaperContentRatings.Parse(projectJson.contentrating.ValueKind == JsonValueKind.String
                    ? projectJson.contentrating.GetString() : null);

                string? previewPath = ResolveSafePreviewPath(dir, projectJson.preview);
                if (previewPath is null)
                {
                    foreach (string previewName in new[] { "preview.jpg", "preview.png", "preview.gif" })
                    {
                        previewPath = ResolveSafePreviewPath(dir, previewName);
                        if (previewPath is not null) break;
                    }
                }

                string? themeColor = projectJson.general?.subtheme?.schemecolor;
                bool isApprovedFresh = projectJson.approved.ValueKind == JsonValueKind.True
                    || workshopTags.Any(t => string.Equals(t, "Approved", StringComparison.OrdinalIgnoreCase));
                long diskBytes = scanCache is not null
                    ? WallArchivist.Classification.WallpaperDiskSize.MeasureWallpaperBytes(projectJsonPath)
                    : 0;

                if (scanCache is not null)
                {
                    scanCache.Set(projectJsonPath, new CachedWallpaperScan(
                        projectWriteTicks, projectLength, dirWriteTicks, diskBytes,
                        projectJson.title, previewPath, themeColor, wallpaperType,
                        projectAuthor, (int)projectRating, workshopTags, isApprovedFresh));
                }

                return new WallpaperInfo
                {
                    Title = projectJson.title,
                    PreviewPath = previewPath,
                    ProjectJsonPath = projectJsonPath,
                    ThemeColor = themeColor,
                    WorkshopId = workshopIdText,
                    WallpaperType = wallpaperType,
                    ProjectAuthor = projectAuthor,
                    ProjectRating = projectRating,
                    WorkshopTags = workshopTags,
                    CachedDiskBytes = diskBytes,
                    IsApproved = isApprovedFresh,
                    LocalCreatedUnix = localCreatedUnix,
                    LocalModifiedUnix = localModifiedUnix
                };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
            {
                Debug.WriteLine($"Error scanning wallpaper directory {dir}: {ex.Message}");
                return null;
            }
        }

        private static readonly ConcurrentDictionary<string, string> InternedTypes = new(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, string> InternedTags = new(StringComparer.Ordinal);

        internal static string? InternWallpaperType(string? value)
        {
            if (string.IsNullOrEmpty(value)) return value;
            return value switch
            {
                "scene" => "scene",
                "Scene" => "Scene",
                "video" => "video",
                "Video" => "Video",
                "web" => "web",
                "Web" => "Web",
                "application" => "application",
                "Application" => "Application",
                "preset" => "preset",
                _ => InternedTypes.TryGetValue(value, out var existing)
                    ? existing
                    : (InternedTypes.Count < 64 ? InternedTypes.GetOrAdd(value, value) : value)
            };
        }

        internal static string[] InternWorkshopTags(string[]? tags)
        {
            if (tags is null || tags.Length == 0) return [];
            for (int i = 0; i < tags.Length; i++)
            {
                string t = tags[i];
                if (string.IsNullOrEmpty(t)) continue;
                if (InternedTags.TryGetValue(t, out var existing))
                    tags[i] = existing;
                else if (InternedTags.Count < 512)
                    tags[i] = InternedTags.GetOrAdd(t, t);
            }
            return tags;
        }

        private static uint ToUnixSeconds(DateTime utcTime)
        {
            long seconds = new DateTimeOffset(DateTime.SpecifyKind(utcTime, DateTimeKind.Utc)).ToUnixTimeSeconds();
            return seconds <= 0 ? 0u : (uint)Math.Min(seconds, uint.MaxValue);
        }

        private static bool ReadApprovedFlag(string projectJsonPath, string[] tags)
        {
            if (tags.Any(t => string.Equals(t, "Approved", StringComparison.OrdinalIgnoreCase)))
                return true;
            try
            {
                using var fs = new FileStream(projectJsonPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                using var doc = JsonDocument.Parse(fs);
                return doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("approved", out var prop)
                    && prop.ValueKind == JsonValueKind.True;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Debug.WriteLine($"ReadApprovedFlag failed for {projectJsonPath}: {ex.Message}");
                return false;
            }
        }

        public string? GetWallpaperEngineConfigPath()
        {
            string? exe = GetWallpaperEnginePath();
            if (string.IsNullOrEmpty(exe)) return null;
            string? dir = Path.GetDirectoryName(exe);
            if (string.IsNullOrEmpty(dir)) return null;
            string cfg = Path.Combine(dir, "config.json");
            return File.Exists(cfg) ? cfg : null;
        }

        public event Action<string>? WallpaperSwitched;
        public event Action<string, int>? WallpaperSwitchedOnMonitor;

        public void SwitchWallpaper(string projectJsonPath, int monitorIndex = -1)
        {
            _ = SwitchWallpaperAsync(projectJsonPath, monitorIndex);
        }

        public async Task<bool> SwitchWallpaperAsync(
            string projectJsonPath,
            int monitorIndex = -1,
            string? propertiesJson = null,
            CancellationToken cancellationToken = default)
        {
            string? wallpaperEnginePath = GetWallpaperEnginePath();
            if (string.IsNullOrEmpty(wallpaperEnginePath))
            {
                Console.WriteLine("Error: Could not find Wallpaper Engine executable.");
                return false;
            }

            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = wallpaperEnginePath,
                    WorkingDirectory = Path.GetDirectoryName(wallpaperEnginePath)!,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                startInfo.ArgumentList.Add("-control");
                startInfo.ArgumentList.Add("openWallpaper");
                startInfo.ArgumentList.Add("-file");
                startInfo.ArgumentList.Add(projectJsonPath);
                startInfo.ArgumentList.Add("-properties");
                startInfo.ArgumentList.Add(string.IsNullOrWhiteSpace(propertiesJson)
                    ? "{\"audioFocus\":false}"
                    : $"RAW~({propertiesJson})~END");
                if (monitorIndex >= 0)
                {
                    startInfo.ArgumentList.Add("-monitor");
                    startInfo.ArgumentList.Add(monitorIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }

                using Process? process = Process.Start(startInfo);
                if (process is null)
                {
                    Debug.WriteLine("Error starting Wallpaper Engine process.");
                    return false;
                }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                try
                {
                    await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    Debug.WriteLine("Wallpaper Engine switch command timed out after 10s.");
                    return false;
                }

                if (process.ExitCode != 0)
                {
                    Debug.WriteLine($"Error switching wallpaper. Exit code: {process.ExitCode}");
                    return false;
                }

                WallpaperSwitched?.Invoke(projectJsonPath);
                WallpaperSwitchedOnMonitor?.Invoke(projectJsonPath, monitorIndex);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.WriteLine($"Error switching wallpaper: {ex.Message}");
                return false;
            }
        }

        public async Task<bool> ApplyWallpaperPropertiesAsync(
            string propertiesJson,
            int monitorIndex = -1,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(propertiesJson)) return false;
            string? wallpaperEnginePath = GetWallpaperEnginePath();
            if (string.IsNullOrEmpty(wallpaperEnginePath)) return false;

            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = wallpaperEnginePath,
                    WorkingDirectory = Path.GetDirectoryName(wallpaperEnginePath)!,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                startInfo.ArgumentList.Add("-control");
                startInfo.ArgumentList.Add("applyProperties");
                startInfo.ArgumentList.Add("-properties");
                startInfo.ArgumentList.Add($"RAW~({propertiesJson})~END");
                if (monitorIndex >= 0)
                {
                    startInfo.ArgumentList.Add("-monitor");
                    startInfo.ArgumentList.Add(monitorIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }

                using Process? process = Process.Start(startInfo);
                if (process is null) return false;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    Debug.WriteLine("Wallpaper Engine applyProperties timed out.");
                    return false;
                }
                return process.ExitCode == 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Debug.WriteLine($"ApplyWallpaperPropertiesAsync failed: {ex.Message}");
                return false;
            }
        }

        private static readonly HashSet<string> AllowedControlCommands = new(StringComparer.Ordinal)
        {
            "pause", "play", "stop", "mute", "unmute", "nextWallpaper", "closeWallpaper"
        };

        public async Task<bool> SendControlCommandAsync(
            string command,
            int monitorIndex = -1,
            CancellationToken cancellationToken = default)
        {
            if (!AllowedControlCommands.Contains(command))
                throw new ArgumentException($"Unsupported Wallpaper Engine control command: {command}", nameof(command));

            string? wallpaperEnginePath = GetWallpaperEnginePath();
            if (string.IsNullOrEmpty(wallpaperEnginePath)) return false;

            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = wallpaperEnginePath,
                    WorkingDirectory = Path.GetDirectoryName(wallpaperEnginePath)!,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                startInfo.ArgumentList.Add("-control");
                startInfo.ArgumentList.Add(command);
                if (monitorIndex >= 0 && command is "pause" or "play" or "stop" or "mute" or "unmute" or "closeWallpaper")
                {
                    startInfo.ArgumentList.Add("-monitor");
                    startInfo.ArgumentList.Add(monitorIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }

                using Process? process = Process.Start(startInfo);
                if (process is null) return false;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return false;
                }
                return process.ExitCode == 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Debug.WriteLine($"SendControlCommandAsync({command}) failed: {ex.Message}");
                return false;
            }
        }

        public async Task OpenWallpaperConfigurationAsync(WallpaperInfo wallpaper)
        {
            if (!File.Exists(wallpaper.ProjectJsonPath))
                throw new FileNotFoundException(UiText.Get("找不到这张壁纸的本地文件，请刷新壁纸库后重试。"));

            const string workshopPrefix = "workshop:";
            string reference = WorkshopWallpaperReference.ForWallpaper(wallpaper);
            if (!reference.StartsWith(workshopPrefix, StringComparison.Ordinal))
                throw new InvalidOperationException(UiText.Get("找不到这张壁纸的 Steam 工坊 ID。"));

            string executable = GetWallpaperEnginePath()
                ?? throw new WorkshopDiagnosticException(WorkshopDiagnostics.WeNotInstalled());

            int request = Interlocked.Increment(ref _configurationRequest);
            await _configurationGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (request != Volatile.Read(ref _configurationRequest)) return;

                IntPtr browser = GetWallpaperBrowserWindow();
                if (browser == IntPtr.Zero)
                {
                    using var startup = StartEngineProcess(executable);
                    var wait = Stopwatch.StartNew();
                    do
                    {
                        await Task.Delay(100).ConfigureAwait(false);
                        browser = GetWallpaperBrowserWindow();
                    }
                    while (browser == IntPtr.Zero && wait.Elapsed < TimeSpan.FromSeconds(10));

                    if (browser == IntPtr.Zero)
                        throw new WorkshopDiagnosticException(WorkshopDiagnostics.WeLaunchFailed("WallpaperUiWindowTimeout"));

                    // The native window appears before its wallpaper list can accept a selection.
                    await Task.Delay(1500).ConfigureAwait(false);
                }

                if (request != Volatile.Read(ref _configurationRequest) || GetWallpaperBrowserWindow() != browser) return;

                using var command = StartEngineProcess(executable, "-control", "revealWallpaper", "-id",
                    reference[workshopPrefix.Length..]);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    await command.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested)
                {
                    throw new WorkshopDiagnosticException(WorkshopDiagnostics.WeIpcTimeout());
                }
                if (command.ExitCode != 0)
                    throw new WorkshopDiagnosticException(WorkshopDiagnostics.WeIpcTimeout(command.ExitCode));
            }
            finally { _configurationGate.Release(); }
        }

        private static Process StartEngineProcess(string executable, params string[] arguments)
        {
            var startInfo = new ProcessStartInfo(executable)
            {
                WorkingDirectory = Path.GetDirectoryName(executable)!,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (string argument in arguments) startInfo.ArgumentList.Add(argument);
            try
            {
                return Process.Start(startInfo) ?? throw new WorkshopDiagnosticException(WorkshopDiagnostics.WeLaunchFailed("ProcessStartReturnedNull"));
            }
            catch (WorkshopDiagnosticException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                throw new WorkshopDiagnosticException(WorkshopDiagnostics.WeLaunchFailed(ex.GetType().Name), ex);
            }
        }

        private static IntPtr GetWallpaperBrowserWindow()
        {
            var processes = Process.GetProcessesByName("wallpaperui");
            try
            {
                return processes.FirstOrDefault(process => process.MainWindowTitle == "Wallpaper UI")?.MainWindowHandle
                    ?? IntPtr.Zero;
            }
            finally
            {
                foreach (var process in processes) process.Dispose();
            }
        }

        public bool IsWallpaperEngineRunning()
        {
            using var proc = GetRunningWallpaperProcess();
            return proc is not null;
        }

        public void OpenWallpaperEngineMainWindow() =>
            _ = TryOpenWallpaperEngineMainWindow(out _);

        internal bool TryOpenWallpaperEngineMainWindow(out WorkshopDiagnostic? diagnostic)
        {
            diagnostic = null;
            try
            {
                string? wallpaperEnginePath = GetWallpaperEnginePath();
                if (string.IsNullOrEmpty(wallpaperEnginePath) || !File.Exists(wallpaperEnginePath))
                {
                    diagnostic = WorkshopDiagnostics.WeNotInstalled();
                    return false;
                }

                // 1) 如果已经运行 -> 尝试唤回主窗口（更可靠）
                using var runningProcess = GetRunningWallpaperProcess();
                if (runningProcess != null)
                {
                    IntPtr hWnd = runningProcess.MainWindowHandle;
                    if (hWnd == IntPtr.Zero)
                        return TryStartProcessNormally(wallpaperEnginePath, out diagnostic);

                    if (IsIconic(hWnd))
                        ShowWindow(hWnd, SW_RESTORE);

                    BringWindowToFront(hWnd);
                    return true;
                }

                // 2) 未运行 -> 正常启动 exe
                return TryStartProcessNormally(wallpaperEnginePath, out diagnostic);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                diagnostic = WorkshopDiagnostics.WeLaunchFailed(ex.GetType().Name);
                return false;
            }
        }

        // ----------------- P/Invoke 用于将窗口带到前台 -----------------
        private const int SW_RESTORE = 9;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        // -----------------------------------------------------------------

        private Process? GetRunningWallpaperProcess()
        {
            foreach (string name in new[] { "wallpaper64", "wallpaper32" })
            {
                Process[] procs;
                try { procs = Process.GetProcessesByName(name); }
                catch (Exception ex)
                {
                    Debug.WriteLine($"检查 Wallpaper Engine ({name}) 进程失败: {ex.Message}");
                    continue;
                }
                Process? selected = null;
                foreach (var p in procs)
                {
                    if (selected is null)
                    {
                        selected = p;
                    }
                    else
                    {
                        p.Dispose();
                    }
                }
                if (selected is not null) return selected;
            }
            return null;
        }

        private bool TryStartProcessNormally(string wallpaperEnginePath, out WorkshopDiagnostic? diagnostic)
        {
            diagnostic = null;
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = wallpaperEnginePath,
                    Arguments = "",
                    UseShellExecute = true,
                    CreateNoWindow = false,
                    WorkingDirectory = Path.GetDirectoryName(wallpaperEnginePath) ?? Environment.CurrentDirectory
                };

                using Process? proc = Process.Start(startInfo);
                if (proc != null)
                    return true;

                diagnostic = WorkshopDiagnostics.WeLaunchFailed("ProcessStartReturnedNull");
                return false;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                diagnostic = WorkshopDiagnostics.WeLaunchFailed(ex.GetType().Name);
                return false;
            }
        }

        /// <summary>
        /// 尝试把窗口带到前台（安全方式，考虑线程输入 attach）
        /// </summary>
        private void BringWindowToFront(IntPtr hWnd)
        {
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == hWnd)
                    return;

                // 获取线程 id
                uint fgThread = GetWindowThreadProcessId(fg, out _);
                uint targetThread = GetWindowThreadProcessId(hWnd, out _);

                uint currentThread = GetCurrentThreadId();

                // attach 动作使 SetForegroundWindow 更有可能成功
                bool attached = false;
                try
                {
                    if (AttachThreadInput(currentThread, fgThread, true))
                    {
                        attached = true;
                    }
                    // 还原/显示窗口
                    if (IsIconic(hWnd))
                    {
                        ShowWindow(hWnd, SW_RESTORE);
                    }
                    SetForegroundWindow(hWnd);
                }
                finally
                {
                    if (attached)
                    {
                        AttachThreadInput(currentThread, fgThread, false);
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"尝试将窗口置前失败: {ex.Message}");
            }
        }
    }
}
