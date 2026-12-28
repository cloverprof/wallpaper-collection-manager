using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WallArchivist.Classification;

namespace WallArchivist.Services;

[JsonConverter(typeof(JsonStringEnumConverter<SessionWindowMode>))]
internal enum SessionWindowMode
{
    Dock = 0,
    Windowed = 1,
    Fullscreen = 2
}

[JsonConverter(typeof(JsonStringEnumConverter<SessionWorkspaceSection>))]
internal enum SessionWorkspaceSection
{
    Classification = 0,
    AllWallpapers = 1,
    WallpaperSets = 2,
    PendingReviews = 3,
    GeneralScenery = 4
}

internal sealed record SessionWindowBounds(int X, int Y, int Width, int Height)
{
    internal const int MinValidWidth = 360;
    internal const int MinValidHeight = 280;
    internal const int MinValidCoord = -30000;
    internal const int MaxValidCoord = 30000;

    [JsonIgnore]
    internal bool IsValid =>
        Width >= MinValidWidth
        && Height >= MinValidHeight
        && X > MinValidCoord && X < MaxValidCoord
        && Y > MinValidCoord && Y < MaxValidCoord;

    internal WindowPlacementMath.Bounds ToPlacementBounds() => new(X, Y, Width, Height);
}

internal sealed record SessionState
{
    internal const int CurrentSchemaVersion = 1;
    internal const int MaxWorkshopFavoriteIds = 10_000;
    internal const double MaxScrollOffset = 10_000_000d;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;

    // Window mode, normal windowed placement & sidebar pane state
    public SessionWindowMode WindowMode { get; set; } = SessionWindowMode.Dock;
    public SessionWindowBounds? WindowBounds { get; set; }
    public bool IsMaximized { get; set; }
    public bool? IsPaneOpen { get; set; }

    // Exact library location
    public SessionWorkspaceSection ActiveSection { get; set; } = SessionWorkspaceSection.Classification;
    public bool GeneralSceneryOnly { get; set; }
    public bool ClassificationOpen { get; set; } = true;
    public bool FoldersBeforeScenery { get; set; } = true;
    public string SearchBeforeSceneryMode { get; set; } = "";
    public SavedGalleryFolder[] ClassificationFolders { get; set; } = [];
    public Dictionary<int, FacetKind> ClassificationGroupings { get; set; } = [];
    public bool ShowAllInFolder { get; set; }
    public Guid? SelectedWallpaperSetId { get; set; }
    public string WallpaperSetSearchText { get; set; } = "";
    public int WallpaperSetSortIndex { get; set; }
    public double ScrollVerticalOffset { get; set; }

    // Active search, filter & sort state
    public string SearchText { get; set; } = "";
    public string ClassificationSearchText { get; set; } = "";
    public WallpaperRatingFilter AgeRatings { get; set; } = WallpaperRatingFilter.All;
    public int RatingFilterVersion { get; set; } = 0;
    public string SelectedCategory { get; set; } = "All";
    public bool MissingCharacterOnly { get; set; }
    public bool UnclassifiedOnly { get; set; }
    public bool ThemeCachedOnly { get; set; }
    public bool WorkshopFavoritesOnly { get; set; }
    public ulong[] WorkshopFavoriteIds { get; set; } = [];
    public GallerySortRule[] SortRules { get; set; } = [];
    public bool HasActiveViewSortOverride { get; set; }

    internal SessionState Normalize()
    {
        var normalizedMode = Enum.IsDefined(WindowMode) ? WindowMode : SessionWindowMode.Dock;
        var normalizedSection = Enum.IsDefined(ActiveSection) ? ActiveSection : SessionWorkspaceSection.Classification;
        var normalizedBounds = WindowBounds is { IsValid: true } validBounds ? validBounds : null;
        var normalizedRatings = WallpaperContentRatings.MigrateLegacyFilter(AgeRatings, RatingFilterVersion);

        var folders = NormalizeFolders(ClassificationFolders);
        var groupings = (ClassificationGroupings ?? [])
            .Where(pair => pair.Key >= 0 && ClassificationFolderPath.IsActiveFacetKind(pair.Value))
            .ToDictionary(pair => pair.Key, pair => pair.Value);

        double safeScroll = double.IsNaN(ScrollVerticalOffset) || double.IsInfinity(ScrollVerticalOffset) || ScrollVerticalOffset < 0
            ? 0
            : Math.Min(ScrollVerticalOffset, MaxScrollOffset);

        string safeCategory = string.IsNullOrWhiteSpace(SelectedCategory) ? "All" : SelectedCategory.Trim();
        ulong[] safeFavIds = WorkshopFavoritesOnly && WorkshopFavoriteIds is { Length: > 0 }
            ? WorkshopFavoriteIds.Where(id => id != 0).Distinct().Take(MaxWorkshopFavoriteIds).ToArray()
            : [];

        bool safeWorkshopFavOnly = WorkshopFavoritesOnly && safeFavIds.Length > 0;
        var normalizedSortRules = GallerySortRule.Normalize(SortRules);

        return this with
        {
            SchemaVersion = CurrentSchemaVersion,
            WindowMode = normalizedMode,
            WindowBounds = normalizedBounds,
            ActiveSection = normalizedSection,
            SearchBeforeSceneryMode = SearchBeforeSceneryMode ?? "",
            ClassificationFolders = folders,
            ClassificationGroupings = groupings,
            SelectedWallpaperSetId = SelectedWallpaperSetId == Guid.Empty ? null : SelectedWallpaperSetId,
            WallpaperSetSearchText = WallpaperSetSearchText ?? "",
            WallpaperSetSortIndex = Math.Clamp(WallpaperSetSortIndex, 0, 3),
            ScrollVerticalOffset = safeScroll,
            SearchText = SearchText ?? "",
            ClassificationSearchText = ClassificationSearchText ?? "",
            AgeRatings = normalizedRatings,
            RatingFilterVersion = WallpaperContentRatings.CurrentFilterVersion,
            SelectedCategory = safeCategory,
            WorkshopFavoritesOnly = safeWorkshopFavOnly,
            WorkshopFavoriteIds = safeFavIds,
            SortRules = normalizedSortRules,
            HasActiveViewSortOverride = HasActiveViewSortOverride
        };
    }

    private static SavedGalleryFolder[] NormalizeFolders(IEnumerable<SavedGalleryFolder>? raw)
    {
        if (raw is null) return [];
        var list = new List<SavedGalleryFolder>();
        var seenKinds = new HashSet<FacetKind>();
        foreach (var folder in raw)
        {
            if (folder is null || !ClassificationFolderPath.IsActiveFacetKind(folder.Key.Kind) || string.IsNullOrWhiteSpace(folder.Name))
                break;
            if (string.IsNullOrWhiteSpace(folder.Key.Id)
                && folder.Key.Kind is not (FacetKind.Work or FacetKind.Author or FacetKind.Type))
                break;
            if (!seenKinds.Add(folder.Key.Kind))
                break;
            list.Add(new SavedGalleryFolder(folder.Key, folder.Name.Trim()));
        }
        return list.ToArray();
    }

    /// <summary>
    /// Structural value comparison ignoring <see cref="UpdatedUtc"/> so <see cref="SessionStateStore.Flush"/>
    /// avoids redundant disk writes AND eliminates double JSON serialization.
    /// </summary>
    internal static bool ContentEquals(SessionState? a, SessionState? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;

        if (a.SchemaVersion != b.SchemaVersion
            || a.WindowMode != b.WindowMode
            || a.WindowBounds != b.WindowBounds
            || a.IsMaximized != b.IsMaximized
            || a.IsPaneOpen != b.IsPaneOpen
            || a.ActiveSection != b.ActiveSection
            || a.GeneralSceneryOnly != b.GeneralSceneryOnly
            || a.ClassificationOpen != b.ClassificationOpen
            || a.FoldersBeforeScenery != b.FoldersBeforeScenery
            || !string.Equals(a.SearchBeforeSceneryMode, b.SearchBeforeSceneryMode, StringComparison.Ordinal)
            || a.ShowAllInFolder != b.ShowAllInFolder
            || a.SelectedWallpaperSetId != b.SelectedWallpaperSetId
            || !string.Equals(a.WallpaperSetSearchText, b.WallpaperSetSearchText, StringComparison.Ordinal)
            || a.WallpaperSetSortIndex != b.WallpaperSetSortIndex
            || BitConverter.DoubleToInt64Bits(a.ScrollVerticalOffset) != BitConverter.DoubleToInt64Bits(b.ScrollVerticalOffset)
            || !string.Equals(a.SearchText, b.SearchText, StringComparison.Ordinal)
            || !string.Equals(a.ClassificationSearchText, b.ClassificationSearchText, StringComparison.Ordinal)
            || a.AgeRatings != b.AgeRatings
            || !string.Equals(a.SelectedCategory, b.SelectedCategory, StringComparison.Ordinal)
            || a.MissingCharacterOnly != b.MissingCharacterOnly
            || a.UnclassifiedOnly != b.UnclassifiedOnly
            || a.ThemeCachedOnly != b.ThemeCachedOnly
            || a.WorkshopFavoritesOnly != b.WorkshopFavoritesOnly
            || a.HasActiveViewSortOverride != b.HasActiveViewSortOverride)
        {
            return false;
        }

        if (!SequenceEquals(a.ClassificationFolders, b.ClassificationFolders))
            return false;
        if (!DictionaryEquals(a.ClassificationGroupings, b.ClassificationGroupings))
            return false;
        if (!SequenceEquals(a.WorkshopFavoriteIds, b.WorkshopFavoriteIds))
            return false;
        if (!SequenceEquals(a.SortRules, b.SortRules))
            return false;

        return true;
    }

    private static bool SequenceEquals<T>(T[]? a, T[]? b)
    {
        if (ReferenceEquals(a, b)) return true;
        int lenA = a?.Length ?? 0;
        int lenB = b?.Length ?? 0;
        if (lenA != lenB) return false;
        if (lenA == 0) return true;
        var comparer = EqualityComparer<T>.Default;
        for (int i = 0; i < lenA; i++)
        {
            if (!comparer.Equals(a![i], b![i]))
                return false;
        }
        return true;
    }

    private static bool DictionaryEquals(Dictionary<int, FacetKind>? a, Dictionary<int, FacetKind>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        int countA = a?.Count ?? 0;
        int countB = b?.Count ?? 0;
        if (countA != countB) return false;
        if (countA == 0) return true;
        foreach (var (k, v) in a!)
        {
            if (!b!.TryGetValue(k, out var other) || other != v)
                return false;
        }
        return true;
    }
}

/// <summary>
/// Persists and restores full desktop window & workspace session state across full process restarts.
/// Uses debounced writes during rapid interaction and atomic temp-file swap on flush/exit.
/// </summary>
public sealed class SessionStateStore : IDisposable
{
    internal const string FileName = "session-state.json";
    internal const int DefaultDebounceMs = 400;
    internal const int MaxFileBytes = 4 * 1024 * 1024;

    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _filePath;
    private readonly int _debounceMs;
    private readonly object _stateGate = new();
    private readonly object _ioGate = new();
    private readonly Timer _debounceTimer;

    private SessionState _current = new();
    private SessionState? _lastLoadedState;
    private bool _dirty;
    private SessionState? _lastWrittenState;
    private volatile bool _disposed;

    public SessionStateStore()
        : this(LocalDataPaths.ProfileDirectory, DefaultDebounceMs) { }

    internal SessionStateStore(string profileDirectory, int debounceMs = DefaultDebounceMs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDirectory);
        _filePath = Path.Combine(Path.GetFullPath(profileDirectory), FileName);
        _debounceMs = Math.Clamp(debounceMs, 10, 10_000);
        _debounceTimer = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
    }

    internal string FilePath => _filePath;

    internal SessionState? LastLoadedState
    {
        get
        {
            lock (_stateGate) return _lastLoadedState;
        }
    }

    internal SessionState CurrentState
    {
        get
        {
            lock (_stateGate) return _current;
        }
    }

    internal SessionState? Load()
    {
        var loaded = TryReadFromDisk(_filePath);
        lock (_stateGate)
        {
            _lastLoadedState = loaded;
            if (loaded is not null)
            {
                _current = loaded;
                _dirty = false;
                _lastWrittenState = loaded;
            }
            else
            {
                _current = new SessionState();
                _dirty = false;
                _lastWrittenState = null;
            }
        }
        return loaded;
    }

    internal void SaveImmediate(SessionState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var normalized = state.Normalize() with { UpdatedUtc = DateTimeOffset.UtcNow };
        lock (_stateGate)
        {
            if (_disposed) return;
            _current = normalized;
            _dirty = true;
            _debounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
        Flush();
    }

    internal void SeedInitialWindowState(
        SessionWindowMode mode,
        SessionWindowBounds? normalBounds,
        bool isMaximized)
    {
        lock (_stateGate)
        {
            if (_disposed) return;
            var safeMode = Enum.IsDefined(mode) ? mode : SessionWindowMode.Dock;
            var preservedBounds = normalBounds is { IsValid: true } valid ? valid : _current.WindowBounds;
            _current = _current with
            {
                SchemaVersion = SessionState.CurrentSchemaVersion,
                WindowMode = safeMode,
                WindowBounds = preservedBounds,
                IsMaximized = isMaximized
            };
        }
    }

    internal void UpdateWindowState(
        SessionWindowMode mode,
        SessionWindowBounds? normalBounds,
        bool isMaximized,
        bool immediate = false)
    {
        lock (_stateGate)
        {
            if (_disposed) return;
            var safeMode = Enum.IsDefined(mode) ? mode : SessionWindowMode.Dock;
            var preservedBounds = normalBounds is { IsValid: true } valid ? valid : _current.WindowBounds;
            _current = _current with
            {
                SchemaVersion = SessionState.CurrentSchemaVersion,
                UpdatedUtc = DateTimeOffset.UtcNow,
                WindowMode = safeMode,
                WindowBounds = preservedBounds,
                IsMaximized = isMaximized
            };
            _dirty = true;
            if (immediate)
                _debounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
            else
                _debounceTimer.Change(_debounceMs, Timeout.Infinite);
        }

        if (immediate) Flush();
    }

    internal void UpdateWorkspaceState(Func<SessionState, SessionState> updater, bool immediate = false)
    {
        ArgumentNullException.ThrowIfNull(updater);
        lock (_stateGate)
        {
            if (_disposed) return;
            var previousWindowMode = _current.WindowMode;
            var previousBounds = _current.WindowBounds;
            var previousMaximized = _current.IsMaximized;

            var updated = updater(_current).Normalize();
            _current = updated with
            {
                SchemaVersion = SessionState.CurrentSchemaVersion,
                UpdatedUtc = DateTimeOffset.UtcNow,
                WindowMode = previousWindowMode,
                WindowBounds = previousBounds,
                IsMaximized = previousMaximized
            };
            _dirty = true;
            if (immediate)
                _debounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
            else
                _debounceTimer.Change(_debounceMs, Timeout.Infinite);
        }

        if (immediate) Flush();
    }

    internal void Flush()
    {
        lock (_ioGate)
        {
            SessionState snapshot;
            lock (_stateGate)
            {
                if (!_dirty) return;
                if (!_disposed)
                    _debounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
                snapshot = _current;
                if (SessionState.ContentEquals(snapshot, _lastWrittenState) && File.Exists(_filePath))
                {
                    _dirty = false;
                    return;
                }
            }

            string json = JsonSerializer.Serialize(snapshot, AppStoresJsonContext.WebIndented.SessionState);
            if (TryWriteAtomicCore(_filePath, json))
            {
                lock (_stateGate)
                {
                    _lastWrittenState = snapshot;
                    if (ReferenceEquals(_current, snapshot))
                        _dirty = false;
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_stateGate)
        {
            if (_disposed) return;
            _debounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
        Flush();
        lock (_stateGate)
        {
            if (_disposed) return;
            _disposed = true;
            _debounceTimer.Dispose();
        }
    }

    /// <summary>
    /// Resolves initial launch window mode with explicit precedence:
    /// 1) Hard overrides (--force-dock / --force-windowed / --force-fullscreen) always win.
    /// 2) Valid persisted session-state.json WindowMode wins over default shortcut flags (e.g. --windowed).
    /// 3) First launch / fresh profile (saved == null) falls back to CLI flags (--fullscreen > --windowed > Dock).
    /// </summary>
    internal static SessionWindowMode ResolveLaunchWindowMode(string[]? args, SessionState? saved)
    {
        if (TryParseForceWindowMode(args, out var forced))
            return forced;

        if (saved is not null && Enum.IsDefined(saved.WindowMode))
            return saved.WindowMode;

        bool hasFullscreen = false;
        bool hasWindowed = false;
        if (args is not null)
        {
            foreach (string raw in args)
            {
                string token = NormalizeArgToken(raw);
                if (token.Equals("--fullscreen", StringComparison.OrdinalIgnoreCase)) hasFullscreen = true;
                else if (token.Equals("--windowed", StringComparison.OrdinalIgnoreCase)) hasWindowed = true;
            }
        }

        return hasFullscreen ? SessionWindowMode.Fullscreen
            : hasWindowed ? SessionWindowMode.Windowed
            : SessionWindowMode.Dock;
    }

    /// <summary>
    /// Resolves window mode on single-instance RedirectedActivation:
    /// keeps the running app's current mode unless an explicit --force-* flag is passed.
    /// </summary>
    internal static SessionWindowMode ResolveRedirectedWindowMode(string[]? args, SessionWindowMode currentMode)
    {
        if (TryParseForceWindowMode(args, out var forced))
            return forced;
        return Enum.IsDefined(currentMode) ? currentMode : SessionWindowMode.Dock;
    }

    internal static string[] SplitCommandLineArgs(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return [];
        var result = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < commandLine.Length; i++)
        {
            char c = commandLine[i];
            if (c == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }
            if (!inQuotes && char.IsWhiteSpace(c))
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }
                continue;
            }
            current.Append(c);
        }
        if (current.Length > 0) result.Add(current.ToString());
        return result.ToArray();
    }

    internal static (WindowPlacementMath.Bounds Relative, WindowPlacementMath.Bounds Virtual) ClampWindowBounds(
        SessionWindowBounds? saved,
        WindowPlacementMath.Bounds workArea,
        WindowPlacementMath.Bounds outerBounds,
        int defaultWidth,
        int defaultHeight)
    {
        WindowPlacementMath.Bounds? validated = saved is { IsValid: true } valid
            ? valid.ToPlacementBounds()
            : null;
        return WindowPlacementMath.Windowed(workArea, outerBounds, validated, defaultWidth, defaultHeight);
    }

    internal static SavedGalleryFolder[] ResolveValidFolderBreadcrumbs(
        IEnumerable<SavedGalleryFolder>? savedFolders,
        Func<FacetKey[], bool> folderExists,
        IReadOnlySet<FacetKey>? hiddenFolders = null)
    {
        ArgumentNullException.ThrowIfNull(folderExists);
        if (savedFolders is null) return [];

        var valid = new List<SavedGalleryFolder>();
        var seenKinds = new HashSet<FacetKind>();
        foreach (var folder in savedFolders)
        {
            if (folder is null || !ClassificationFolderPath.IsActiveFacetKind(folder.Key.Kind) || string.IsNullOrWhiteSpace(folder.Name))
                break;
            if (string.IsNullOrWhiteSpace(folder.Key.Id)
                && folder.Key.Kind is not (FacetKind.Work or FacetKind.Author or FacetKind.Type))
                break;
            if (!seenKinds.Add(folder.Key.Kind))
                break;
            if (hiddenFolders is not null && hiddenFolders.Contains(folder.Key))
                break;

            var candidatePath = valid.Select(f => f.Key).Append(folder.Key).ToArray();
            if (!folderExists(candidatePath))
                break;

            valid.Add(folder);
        }
        return valid.ToArray();
    }

    internal static double ClampScrollOffset(double savedOffset, double scrollableHeight)
    {
        if (double.IsNaN(savedOffset) || double.IsInfinity(savedOffset) || savedOffset <= 0)
            return 0;
        if (double.IsNaN(scrollableHeight) || double.IsInfinity(scrollableHeight) || scrollableHeight <= 0)
            return 0;
        return Math.Clamp(savedOffset, 0, scrollableHeight);
    }

    private static bool TryParseForceWindowMode(string[]? args, out SessionWindowMode mode)
    {
        mode = SessionWindowMode.Dock;
        if (args is null || args.Length == 0) return false;
        bool matched = false;
        foreach (string raw in args)
        {
            string token = NormalizeArgToken(raw);
            if (token.Equals("--force-dock", StringComparison.OrdinalIgnoreCase))
            {
                mode = SessionWindowMode.Dock;
                matched = true;
            }
            else if (token.Equals("--force-windowed", StringComparison.OrdinalIgnoreCase))
            {
                mode = SessionWindowMode.Windowed;
                matched = true;
            }
            else if (token.Equals("--force-fullscreen", StringComparison.OrdinalIgnoreCase))
            {
                mode = SessionWindowMode.Fullscreen;
                matched = true;
            }
        }
        return matched;
    }

    private static string NormalizeArgToken(string? raw) => (raw ?? "").Trim().Trim('"');

    private static SessionState? TryReadFromDisk(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.Length > MaxFileBytes)
                return null;

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var parsed = JsonSerializer.Deserialize(fs, AppStoresJsonContext.WebIndented.SessionState);
            if (parsed is null || parsed.SchemaVersion != SessionState.CurrentSchemaVersion)
                return null;

            return parsed.Normalize();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or NotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine($"SessionStateStore.Load fallback ({path}): {ex.Message}");
            return null;
        }
    }

    internal static string BuildAtomicTempPath(string path) =>
        $"{path}.{Guid.NewGuid():N}.tmp";

    private static bool TryWriteAtomicCore(string path, string json)
    {
        string tempPath = BuildAtomicTempPath(path);
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            System.Diagnostics.Debug.WriteLine($"SessionStateStore write skipped ({path}): {ex.Message}");
            return false;
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
