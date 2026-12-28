using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using WallArchivist.Classification;

namespace WallArchivist.Services;

public enum UsageSwitchSource
{
    App = 0,
    External = 1,
    Random = 2
}

public enum ConsoleDisplayState
{
    Off = 0,
    On = 1,
    Dimmed = 2
}

public enum UsageRankBy
{
    Composite = 0,
    ActiveScreen = 1,
    CalendarSpan = 2,
    Switches = 3
}

/// <summary>
/// Stable identity resolver for usage tracking.
/// Prefers Steam Workshop ID ("workshop:{id}") so moving/reinstalling Steam libraries preserves history,
/// falling back to a normalized directory/relative key for local non-Workshop wallpapers.
/// </summary>
internal static class WallpaperUsageKey
{
    internal static string? Normalize(string? rawKeyOrPath, string? workshopId = null)
    {
        if (!string.IsNullOrWhiteSpace(workshopId))
        {
            string trimmedId = workshopId.Trim();
            if (trimmedId.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase))
                trimmedId = trimmedId["workshop:".Length..].Trim();
            if (ulong.TryParse(trimmedId, out ulong parsedId) && parsedId != 0)
                return $"workshop:{parsedId}";
        }

        if (string.IsNullOrWhiteSpace(rawKeyOrPath)) return null;
        string trimmed = rawKeyOrPath.Trim();

        if (trimmed.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase))
        {
            string idPart = trimmed["workshop:".Length..].Trim();
            return ulong.TryParse(idPart, out ulong parsed) && parsed != 0 ? $"workshop:{parsed}" : null;
        }

        if (trimmed.StartsWith("local:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("unavailable:", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        // Preserve pure relative keys (e.g., cross-PC relative paths without drive letters) cleanly.
        if (!Path.IsPathRooted(trimmed))
        {
            string rel = trimmed.Replace('\\', '/').Trim('/');
            if (TryExtractWorkshopIdFromSegments(rel, out ulong relWorkshopId))
                return $"workshop:{relWorkshopId}";
            if (rel.EndsWith("/project.json", StringComparison.OrdinalIgnoreCase))
                rel = rel[..^"/project.json".Length];
            return string.IsNullOrWhiteSpace(rel) ? null : $"local:{rel}";
        }

        return WallpaperThemeKey.FromPath(trimmed);
    }

    internal static string? FromWallpaper(WallpaperInfo? wallpaper)
    {
        if (wallpaper is null) return null;
        return Normalize(wallpaper.ProjectJsonPath, wallpaper.WorkshopId)
            ?? WallpaperThemeKey.FromWallpaper(wallpaper);
    }

    internal static string? ExtractWorkshopId(string? canonicalKey)
    {
        if (string.IsNullOrWhiteSpace(canonicalKey)) return null;
        if (!canonicalKey.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase)) return null;
        string id = canonicalKey["workshop:".Length..].Trim();
        return ulong.TryParse(id, out ulong parsed) && parsed != 0 ? parsed.ToString() : null;
    }

    private static bool TryExtractWorkshopIdFromSegments(string normalizedSlashPath, out ulong workshopId)
    {
        workshopId = 0;
        var parts = normalizedSlashPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        int end = parts.Length;
        if (end > 0 && parts[end - 1].Equals("project.json", StringComparison.OrdinalIgnoreCase))
            end--;
        if (end >= 4
            && parts[end - 2] == "431960"
            && parts[end - 3].Equals("content", StringComparison.OrdinalIgnoreCase)
            && parts[end - 4].Equals("workshop", StringComparison.OrdinalIgnoreCase)
            && ulong.TryParse(parts[end - 1], out ulong id) && id != 0)
        {
            workshopId = id;
            return true;
        }
        return false;
    }
}

internal sealed record WallpaperUsageRecord
{
    public string WallpaperKey { get; set; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TitleSnapshot { get; set; }

    public int SwitchCount { get; set; }
    public long ActiveScreenSeconds { get; set; }
    public long CalendarSpanSeconds { get; set; }
    public long LongestStreakSeconds { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? FirstUsedUtc { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? LastUsedUtc { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter<UsageSwitchSource>))]
    public UsageSwitchSource LastSource { get; set; } = UsageSwitchSource.App;

    internal WallpaperUsageRecord Normalize(string canonicalKey) => this with
    {
        WallpaperKey = canonicalKey,
        TitleSnapshot = string.IsNullOrWhiteSpace(TitleSnapshot) ? null : TitleSnapshot.Trim(),
        SwitchCount = Math.Max(0, SwitchCount),
        ActiveScreenSeconds = Math.Max(0, ActiveScreenSeconds),
        CalendarSpanSeconds = Math.Max(0, CalendarSpanSeconds),
        LongestStreakSeconds = Math.Max(0, LongestStreakSeconds),
        LastSource = Enum.IsDefined(LastSource) ? LastSource : UsageSwitchSource.App
    };
}

internal sealed record ActiveWallpaperSession
{
    public string WallpaperKey { get; set; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TitleSnapshot { get; set; }

    public string Monitor { get; set; } = "Monitor0";
    public DateTimeOffset StartUtc { get; set; }
    public DateTimeOffset LastSeenUtc { get; set; }
    public long AccumulatedActiveSeconds { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter<UsageSwitchSource>))]
    public UsageSwitchSource Source { get; set; } = UsageSwitchSource.App;
}

internal sealed record WallpaperUsageSession
{
    public string WallpaperKey { get; set; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TitleSnapshot { get; set; }

    public string Monitor { get; set; } = "Monitor0";
    public DateTimeOffset StartUtc { get; set; }
    public DateTimeOffset EndUtc { get; set; }
    public long CalendarSpanSeconds { get; set; }
    public long ActiveScreenSeconds { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter<UsageSwitchSource>))]
    public UsageSwitchSource Source { get; set; } = UsageSwitchSource.App;
}

internal sealed record PersistedUsageState
{
    public int Version { get; set; } = 1;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ActiveWallpaperSession? ActiveSession { get; set; }

    public Dictionary<string, WallpaperUsageRecord> Records { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<WallpaperUsageSession> RecentSessions { get; set; } = [];
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

internal sealed record UsageTrackingStatus(
    bool IsSessionLocked,
    bool IsPowerSuspended,
    ConsoleDisplayState DisplayState,
    bool IsActivelyViewing,
    bool SystemHooksRegistered,
    string? ActiveWallpaperKey,
    long CurrentStreakSeconds,
    long CurrentSessionActiveSeconds);

internal sealed record WallpaperUsageRankItem(
    string WallpaperKey,
    string Title,
    WallpaperInfo? Wallpaper,
    int SwitchCount,
    long ActiveScreenSeconds,
    long CalendarSpanSeconds,
    long LongestStreakSeconds,
    double CompositeScore,
    DateTimeOffset? FirstUsedUtc,
    DateTimeOffset? LastUsedUtc,
    bool IsCurrentlyActive,
    long CurrentStreakSeconds,
    string[] Works,
    string[] Characters);

internal sealed record FacetUsageSummary(
    FacetKey Key,
    string Name,
    int WallpaperCount,
    int TotalSwitchCount,
    long TotalActiveScreenSeconds,
    long TotalCalendarSpanSeconds,
    long LongestStreakSeconds,
    double CompositeScore,
    string? TopWallpaperKey,
    string? TopWallpaperTitle);

internal sealed record WallpaperUsageInsights(
    long TotalActiveScreenSeconds,
    long TotalCalendarSpanSeconds,
    int TotalSwitches,
    int DistinctUsedCount,
    int LibraryTotalCount,
    int NeverUsedCount,
    IReadOnlyList<WallpaperInfo> NeverUsedWallpapers,
    string? CurrentActiveWallpaperKey,
    string? CurrentActiveTitle,
    WallpaperInfo? CurrentActiveWallpaper,
    long CurrentStreakSeconds,
    long CurrentSessionActiveSeconds,
    DateTimeOffset? CurrentSessionStartUtc,
    bool IsCurrentlyViewing,
    string? LongestStreakWallpaperKey,
    string? LongestStreakTitle,
    long LongestStreakSeconds,
    IReadOnlyList<WallpaperUsageRankItem> RankedWallpapers,
    IReadOnlyList<FacetUsageSummary> FavoriteWorks,
    IReadOnlyList<FacetUsageSummary> FavoriteCharacters,
    IReadOnlyList<WallpaperUsageSession> RecentSessions,
    DateTimeOffset GeneratedAtUtc)
{
    internal IReadOnlyList<WallpaperUsageRankItem> GetRanked(UsageRankBy rankBy) =>
        WallpaperUsageTracker.SortRankItems(RankedWallpapers, rankBy);
}

/// <summary>
/// Dual-clock wallpaper usage tracking engine:
/// - ActiveScreenSeconds accumulates ONLY while the machine is unlocked, awake, AND display is ON.
/// - CalendarSpanSeconds & LongestStreakSeconds measure exact wall-clock spans surviving reboots & multi-day gaps.
/// - Persisted atomically to usage-stats.json with .previous crash recovery.
/// </summary>
public sealed class WallpaperUsageTracker : IDisposable
{
    internal const string FileName = "usage-stats.json";
    internal const int MaxRecentSessions = 250;
    internal const int DefaultTickIntervalSeconds = 30;
    internal const int DefaultFlushIntervalSeconds = 300;
    private const int MaxStoreBytes = 16 * 1024 * 1024;
    private static readonly TimeSpan PendingSourceTtl = TimeSpan.FromSeconds(15);

    private readonly string _filePath;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly bool _useSyntheticClock;
    private readonly int _tickIntervalSeconds;
    private readonly double _maxActiveStepSeconds;
    private readonly int _flushIntervalSeconds;
    private readonly object _gate = new();
    private readonly Timer? _tickTimer;
    private readonly Win32UsageSystemMonitor? _systemMonitor;

    private Dictionary<string, WallpaperUsageRecord> _records;
    private List<WallpaperUsageSession> _recentSessions;
    private ActiveWallpaperSession? _activeSession;
    private DateTimeOffset _lastActiveCheckpointUtc;
    private long _lastActiveMonotonicMs;
    private DateTimeOffset _lastFlushUtc;
    private double _activeSecondCarry;

    private bool _isSessionLocked;
    private bool _isPowerSuspended;
    private ConsoleDisplayState _displayState = ConsoleDisplayState.On;

    private string? _pendingSourceKey;
    private UsageSwitchSource _pendingSourceValue;
    private DateTimeOffset _pendingSourceExpiresUtc;

    private Func<(string? File, string? Monitor)>? _desktopProbe;
    private bool _needsStartupReconcile;
    private bool _dirty;
    private volatile bool _disposing;
    private bool _disposed;

    internal event EventHandler? Changed;
    internal string FilePath => _filePath;

    public WallpaperUsageTracker() : this(LocalDataPaths.ProfileDirectory, waitForSystemHooksReady: false) { }

    internal WallpaperUsageTracker(
        string profileDirectory,
        Func<DateTimeOffset>? utcNow = null,
        bool enableSystemHooks = true,
        bool enableBackgroundTimer = true,
        int tickIntervalSeconds = DefaultTickIntervalSeconds,
        int flushIntervalSeconds = DefaultFlushIntervalSeconds,
        Func<(string? File, string? Monitor)>? desktopProbe = null,
        double? maxActiveStepSeconds = null,
        bool waitForSystemHooksReady = true)
    {
        _filePath = Path.Combine(profileDirectory, FileName);
        _useSyntheticClock = utcNow is not null;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _tickIntervalSeconds = Math.Max(1, tickIntervalSeconds);
        _maxActiveStepSeconds = maxActiveStepSeconds.HasValue
            ? Math.Max(1.0, maxActiveStepSeconds.Value)
            : (enableBackgroundTimer ? Math.Max(60.0, _tickIntervalSeconds * 2.0) : double.PositiveInfinity);
        _flushIntervalSeconds = Math.Max(1, flushIntervalSeconds);
        _desktopProbe = desktopProbe;

        var loaded = ReadStateOrEmpty(_filePath);
        _records = new Dictionary<string, WallpaperUsageRecord>(loaded.Records, StringComparer.OrdinalIgnoreCase);
        _recentSessions = TrimRecentSessions(loaded.RecentSessions);
        _activeSession = loaded.ActiveSession;
        _needsStartupReconcile = _activeSession is not null;

        var now = _utcNow();
        _lastActiveCheckpointUtc = now;
        _lastActiveMonotonicMs = Environment.TickCount64;
        _lastFlushUtc = now;

        if (enableSystemHooks && OperatingSystem.IsWindows())
        {
            _systemMonitor = Win32UsageSystemMonitor.TryStart(
                locked => OnSessionLockChanged(locked),
                suspended => OnPowerSuspendChanged(suspended),
                displayState => OnDisplayStateChanged(displayState),
                waitForReady: waitForSystemHooksReady);
        }

        if (enableBackgroundTimer)
        {
            int intervalMs = Math.Max(1000, tickIntervalSeconds * 1000);
            _tickTimer = new Timer(_ =>
            {
                if (_disposing) return;
                try { Tick(); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Debug.WriteLine($"WallpaperUsageTracker tick error: {ex.Message}");
                }
            }, null, intervalMs, intervalMs);
        }
    }

    internal bool IsActivelyViewing
    {
        get
        {
            lock (_gate)
                return IsActivelyViewingLocked();
        }
    }

    internal void SetDesktopProbe(Func<(string? File, string? Monitor)>? probe)
    {
        lock (_gate)
            _desktopProbe = probe;
    }

    internal UsageTrackingStatus GetStatus()
    {
        lock (_gate)
        {
            var now = _utcNow();
            AdvanceActiveClockLocked(now);
            long streak = _activeSession is { } active
                ? Math.Max(0L, (long)Math.Floor((now - active.StartUtc).TotalSeconds))
                : 0L;
            return new UsageTrackingStatus(
                _isSessionLocked,
                _isPowerSuspended,
                _displayState,
                IsActivelyViewingLocked(),
                _systemMonitor?.IsRegistered == true,
                _activeSession?.WallpaperKey,
                streak,
                _activeSession?.AccumulatedActiveSeconds ?? 0L);
        }
    }

    internal void MarkPendingSwitchSource(string? wallpaperKeyOrPath, UsageSwitchSource source)
    {
        string? canonical = WallpaperUsageKey.Normalize(wallpaperKeyOrPath);
        if (string.IsNullOrWhiteSpace(canonical)) return;
        lock (_gate)
        {
            _pendingSourceKey = canonical;
            _pendingSourceValue = source;
            _pendingSourceExpiresUtc = _utcNow() + PendingSourceTtl;
        }
    }

    internal void UpdateTitleSnapshot(string? wallpaperKeyOrPath, string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return;
        string? canonical = WallpaperUsageKey.Normalize(wallpaperKeyOrPath);
        if (string.IsNullOrWhiteSpace(canonical)) return;
        string cleanTitle = title.Trim();
        lock (_gate)
        {
            if (_disposed) return;
            if (_activeSession is not null
                && StringComparer.OrdinalIgnoreCase.Equals(_activeSession.WallpaperKey, canonical)
                && !string.Equals(_activeSession.TitleSnapshot, cleanTitle, StringComparison.Ordinal))
            {
                _activeSession = _activeSession with { TitleSnapshot = cleanTitle };
                _dirty = true;
            }
            if (_records.TryGetValue(canonical, out var rec)
                && !string.Equals(rec.TitleSnapshot, cleanTitle, StringComparison.Ordinal))
            {
                _records[canonical] = rec with { TitleSnapshot = cleanTitle };
                _dirty = true;
            }
        }
    }

    /// <summary>
    /// Reconciles persisted active session on startup against the actual desktop wallpaper currently running.
    /// - If same wallpaper: seamlessly resumes from original StartUtc (wall-clock gap counts toward calendar span,
    ///   NOT toward active-screen time while PC/app was closed).
    /// - If different wallpaper: conservatively finalizes the old session at LastSeenUtc and opens the new session.
    /// </summary>
    internal void ReconcileDesktopState(
        string? currentWallpaperKeyOrPath,
        string? titleSnapshot = null,
        string monitor = "Monitor0")
    {
        string? canonical = WallpaperUsageKey.Normalize(currentWallpaperKeyOrPath);
        string? cleanTitle = string.IsNullOrWhiteSpace(titleSnapshot) ? null : titleSnapshot.Trim();
        string normMonitor = string.IsNullOrWhiteSpace(monitor) ? "Monitor0" : monitor.Trim();
        bool changed = false;

        lock (_gate)
        {
            if (_disposed) return;
            _needsStartupReconcile = false;
            var now = _utcNow();
            _lastActiveCheckpointUtc = now;
            _lastActiveMonotonicMs = Environment.TickCount64;
            _activeSecondCarry = 0;

            if (string.IsNullOrWhiteSpace(canonical))
                return;

            if (_activeSession is { } open)
            {
                if (StringComparer.OrdinalIgnoreCase.Equals(open.WallpaperKey, canonical))
                {
                    // Seamless reboot/restart continuity: keep original StartUtc and AccumulatedActiveSeconds.
                    DateTimeOffset safeLastSeen = now >= open.LastSeenUtc ? now : open.LastSeenUtc;
                    _activeSession = open with
                    {
                        LastSeenUtc = safeLastSeen,
                        TitleSnapshot = cleanTitle ?? open.TitleSnapshot,
                        Monitor = string.IsNullOrWhiteSpace(open.Monitor) ? normMonitor : open.Monitor
                    };
                    if (_records.TryGetValue(canonical, out var existing))
                    {
                        _records[canonical] = existing with
                        {
                            TitleSnapshot = cleanTitle ?? existing.TitleSnapshot,
                            FirstUsedUtc = existing.FirstUsedUtc ?? open.StartUtc
                        };
                    }
                    else
                    {
                        _records[canonical] = new WallpaperUsageRecord
                        {
                            WallpaperKey = canonical,
                            TitleSnapshot = cleanTitle ?? open.TitleSnapshot,
                            SwitchCount = 1,
                            FirstUsedUtc = open.StartUtc,
                            LastUsedUtc = safeLastSeen,
                            LastSource = open.Source
                        };
                    }
                    _dirty = true;
                    SaveLocked(now);
                    changed = true;
                }
                else
                {
                    // Desktop changed while WallArchivist was closed: finalize old session conservatively.
                    DateTimeOffset conservativeEnd = open.LastSeenUtc >= open.StartUtc
                        ? (open.LastSeenUtc <= now ? open.LastSeenUtc : now)
                        : now;
                    FinalizeSessionLocked(open, conservativeEnd);
                    StartNewSessionLocked(canonical, cleanTitle, UsageSwitchSource.External, normMonitor, now);
                    SaveLocked(now);
                    changed = true;
                }
            }
            else
            {
                StartNewSessionLocked(canonical, cleanTitle, UsageSwitchSource.External, normMonitor, now);
                SaveLocked(now);
                changed = true;
            }
        }

        if (changed) RaiseChangedSafe();
    }

    internal void ObserveExternalDesktopWallpaper(
        string? wallpaperKeyOrPath,
        string? titleSnapshot = null,
        string monitor = "Monitor0")
    {
        bool shouldReconcile;
        lock (_gate)
            shouldReconcile = _needsStartupReconcile;
        if (shouldReconcile)
        {
            ReconcileDesktopState(wallpaperKeyOrPath, titleSnapshot, monitor);
            return;
        }
        RecordWallpaperSwitch(wallpaperKeyOrPath, titleSnapshot, UsageSwitchSource.External, monitor);
    }

    internal void RecordWallpaperSwitch(
        string? wallpaperKeyOrPath,
        string? titleSnapshot = null,
        UsageSwitchSource source = UsageSwitchSource.App,
        string monitor = "Monitor0")
    {
        string? canonical = WallpaperUsageKey.Normalize(wallpaperKeyOrPath);
        if (string.IsNullOrWhiteSpace(canonical)) return;
        string? cleanTitle = string.IsNullOrWhiteSpace(titleSnapshot) ? null : titleSnapshot.Trim();
        string normMonitor = string.IsNullOrWhiteSpace(monitor) ? "Monitor0" : monitor.Trim();
        bool changed = false;

        lock (_gate)
        {
            if (_disposed) return;
            bool wasNeedsReconcile = _needsStartupReconcile;
            var now = _utcNow();
            AdvanceActiveClockLocked(now);

            UsageSwitchSource effectiveSource = source;
            if (source == UsageSwitchSource.App
                && _pendingSourceKey is not null
                && now <= _pendingSourceExpiresUtc
                && StringComparer.OrdinalIgnoreCase.Equals(_pendingSourceKey, canonical))
            {
                effectiveSource = _pendingSourceValue;
                _pendingSourceKey = null;
            }

            if (_activeSession is { } open
                && StringComparer.OrdinalIgnoreCase.Equals(open.WallpaperKey, canonical))
            {
                // Same wallpaper is already active: preserve ongoing streak and avoid double-counting
                // external config.json echoes after an in-app switch.
                _needsStartupReconcile = false;
                _activeSession = open with
                {
                    LastSeenUtc = now >= open.LastSeenUtc ? now : open.LastSeenUtc,
                    TitleSnapshot = cleanTitle ?? open.TitleSnapshot
                };
                if (cleanTitle is not null && _records.TryGetValue(canonical, out var rec))
                    _records[canonical] = rec with { TitleSnapshot = cleanTitle };
                _dirty = true;
                return;
            }

            if (_activeSession is { } previous)
            {
                DateTimeOffset endUtc = wasNeedsReconcile && previous.LastSeenUtc >= previous.StartUtc && previous.LastSeenUtc <= now
                    ? previous.LastSeenUtc
                    : now;
                FinalizeSessionLocked(previous, endUtc);
            }
            _needsStartupReconcile = false;

            StartNewSessionLocked(canonical, cleanTitle, effectiveSource, normMonitor, now);
            SaveLocked(now);
            changed = true;
        }

        if (changed) RaiseChangedSafe();
    }

    internal void OnSessionLockChanged(bool isLocked)
    {
        if (_disposing) return;
        bool flushed = false;
        lock (_gate)
        {
            if (_disposed || _isSessionLocked == isLocked) return;
            var now = _utcNow();
            AdvanceActiveClockLocked(now);
            _isSessionLocked = isLocked;
            if (_activeSession is not null)
                _activeSession = _activeSession with { LastSeenUtc = now >= _activeSession.LastSeenUtc ? now : _activeSession.LastSeenUtc };
            if (isLocked && _dirty)
            {
                SaveLocked(now);
                flushed = true;
            }
        }
        if (flushed) RaiseChangedSafe();
    }

    internal void OnPowerSuspendChanged(bool isSuspended)
    {
        if (_disposing) return;
        bool flushed = false;
        lock (_gate)
        {
            if (_disposed || _isPowerSuspended == isSuspended) return;
            var now = _utcNow();
            AdvanceActiveClockLocked(now);
            _isPowerSuspended = isSuspended;
            if (_activeSession is not null)
                _activeSession = _activeSession with { LastSeenUtc = now >= _activeSession.LastSeenUtc ? now : _activeSession.LastSeenUtc };
            if (isSuspended)
            {
                SaveLocked(now);
                flushed = true;
            }
        }
        if (flushed) RaiseChangedSafe();
    }

    internal void OnDisplayStateChanged(ConsoleDisplayState state)
    {
        if (_disposing) return;
        if (!Enum.IsDefined(state)) state = ConsoleDisplayState.On;
        bool flushed = false;
        lock (_gate)
        {
            if (_disposed || _displayState == state) return;
            var now = _utcNow();
            AdvanceActiveClockLocked(now);
            _displayState = state;
            if (_activeSession is not null)
                _activeSession = _activeSession with { LastSeenUtc = now >= _activeSession.LastSeenUtc ? now : _activeSession.LastSeenUtc };
            if (state == ConsoleDisplayState.Off && _dirty)
            {
                SaveLocked(now);
                flushed = true;
            }
        }
        if (flushed) RaiseChangedSafe();
    }

    internal void Tick()
    {
        if (_disposing) return;
        Func<(string? File, string? Monitor)>? probe;
        bool flushed = false;
        lock (_gate)
        {
            if (_disposed) return;
            var now = _utcNow();
            AdvanceActiveClockLocked(now);
            probe = _desktopProbe;
            if (now < _lastFlushUtc)
                _lastFlushUtc = now;
            if (_dirty && (now - _lastFlushUtc).TotalSeconds >= _flushIntervalSeconds)
            {
                SaveLocked(now);
                flushed = true;
            }
        }

        if (probe is not null && !_disposing)
        {
            try
            {
                var (file, monitor) = probe();
                if (!string.IsNullOrWhiteSpace(file))
                    ObserveExternalDesktopWallpaper(file, titleSnapshot: null, monitor: monitor ?? "Monitor0");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Debug.WriteLine($"WallpaperUsageTracker desktop probe warning: {ex.Message}");
            }
        }

        if (flushed) RaiseChangedSafe();
    }

    internal void Flush()
    {
        lock (_gate)
        {
            if (_disposed) return;
            var now = _utcNow();
            AdvanceActiveClockLocked(now);
            if (_activeSession is not null)
                _activeSession = _activeSession with { LastSeenUtc = now >= _activeSession.LastSeenUtc ? now : _activeSession.LastSeenUtc };
            SaveLocked(now);
        }
    }

    internal void Reload()
    {
        var loaded = ReadStateOrEmpty(_filePath);
        lock (_gate)
        {
            if (_disposed) return;
            var now = _utcNow();
            _records = new Dictionary<string, WallpaperUsageRecord>(loaded.Records, StringComparer.OrdinalIgnoreCase);
            _recentSessions = TrimRecentSessions(loaded.RecentSessions);
            _activeSession = loaded.ActiveSession;
            _needsStartupReconcile = _activeSession is not null;
            _lastActiveCheckpointUtc = now;
            _lastActiveMonotonicMs = Environment.TickCount64;
            _lastFlushUtc = now;
            _activeSecondCarry = 0;
            _dirty = false;
        }
        RaiseChangedSafe();
    }

    internal PersistedUsageState GetLiveStateSnapshot()
    {
        lock (_gate)
        {
            var now = _utcNow();
            AdvanceActiveClockLocked(now);
            return BuildPersistedStateLocked(now);
        }
    }

    internal WallpaperUsageInsights BuildInsights(
        IReadOnlyList<WallpaperInfo>? library = null,
        ClassificationIndex? classificationIndex = null,
        UsageRankBy rankBy = UsageRankBy.Composite)
    {
        PersistedUsageState snapshot;
        DateTimeOffset now;
        bool viewing;

        lock (_gate)
        {
            now = _utcNow();
            AdvanceActiveClockLocked(now);
            viewing = IsActivelyViewingLocked();
            snapshot = BuildPersistedStateLocked(now);
        }

        // Map canonical key -> WallpaperInfo for library join & never-used computation
        var libraryByKey = new Dictionary<string, WallpaperInfo>(StringComparer.OrdinalIgnoreCase);
        if (library is not null)
        {
            foreach (var wp in library)
            {
                string? key = WallpaperUsageKey.FromWallpaper(wp);
                if (!string.IsNullOrWhiteSpace(key))
                    libraryByKey.TryAdd(key, wp);
            }
        }

        // Merge finalized records + live active session into effective totals without mutating stored state
        var effectiveRecords = new Dictionary<string, (WallpaperUsageRecord Rec, bool IsActive, long LiveStreak, long LiveActive)>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var (key, rec) in snapshot.Records)
            effectiveRecords[key] = (rec, false, 0L, 0L);

        string? currentKey = null;
        string? currentTitle = null;
        WallpaperInfo? currentWallpaper = null;
        long currentStreak = 0L;
        long currentSessionActive = 0L;
        DateTimeOffset? currentStart = null;

        if (snapshot.ActiveSession is { } active && !string.IsNullOrWhiteSpace(active.WallpaperKey))
        {
            currentKey = active.WallpaperKey;
            currentStart = active.StartUtc;
            currentStreak = Math.Max(0L, (long)Math.Floor((now - active.StartUtc).TotalSeconds));
            currentSessionActive = Math.Max(0L, active.AccumulatedActiveSeconds);
            libraryByKey.TryGetValue(currentKey, out currentWallpaper);

            if (effectiveRecords.TryGetValue(currentKey, out var existing))
            {
                var updated = existing.Rec with
                {
                    TitleSnapshot = currentWallpaper?.DisplayName ?? active.TitleSnapshot ?? existing.Rec.TitleSnapshot,
                    ActiveScreenSeconds = existing.Rec.ActiveScreenSeconds + currentSessionActive,
                    CalendarSpanSeconds = existing.Rec.CalendarSpanSeconds + currentStreak,
                    LongestStreakSeconds = Math.Max(existing.Rec.LongestStreakSeconds, currentStreak),
                    FirstUsedUtc = existing.Rec.FirstUsedUtc ?? active.StartUtc,
                    LastUsedUtc = now
                };
                effectiveRecords[currentKey] = (updated, true, currentStreak, currentSessionActive);
                currentTitle = updated.TitleSnapshot ?? currentKey;
            }
            else
            {
                var synthetic = new WallpaperUsageRecord
                {
                    WallpaperKey = currentKey,
                    TitleSnapshot = currentWallpaper?.DisplayName ?? active.TitleSnapshot,
                    SwitchCount = 1,
                    ActiveScreenSeconds = currentSessionActive,
                    CalendarSpanSeconds = currentStreak,
                    LongestStreakSeconds = currentStreak,
                    FirstUsedUtc = active.StartUtc,
                    LastUsedUtc = now,
                    LastSource = active.Source
                };
                effectiveRecords[currentKey] = (synthetic, true, currentStreak, currentSessionActive);
                currentTitle = synthetic.TitleSnapshot ?? currentKey;
            }
        }

        // Compute normalization denominators for Composite Favorite Score
        long maxActive = 1, maxSpan = 1;
        int maxSwitches = 1;
        long totalActive = 0, totalSpan = 0;
        int totalSwitches = 0, distinctUsed = 0;
        string? longestKey = null, longestTitle = null;
        long longestStreak = 0;

        foreach (var (_, (rec, _, _, _)) in effectiveRecords)
        {
            if (rec.SwitchCount <= 0 && rec.ActiveScreenSeconds <= 0 && rec.CalendarSpanSeconds <= 0)
                continue;
            distinctUsed++;
            totalActive += rec.ActiveScreenSeconds;
            totalSpan += rec.CalendarSpanSeconds;
            totalSwitches += rec.SwitchCount;
            if (rec.ActiveScreenSeconds > maxActive) maxActive = rec.ActiveScreenSeconds;
            if (rec.CalendarSpanSeconds > maxSpan) maxSpan = rec.CalendarSpanSeconds;
            if (rec.SwitchCount > maxSwitches) maxSwitches = rec.SwitchCount;
            if (rec.LongestStreakSeconds > longestStreak)
            {
                longestStreak = rec.LongestStreakSeconds;
                longestKey = rec.WallpaperKey;
                libraryByKey.TryGetValue(rec.WallpaperKey, out var lwp);
                longestTitle = lwp?.DisplayName ?? rec.TitleSnapshot ?? rec.WallpaperKey;
            }
        }

        var rankItems = new List<WallpaperUsageRankItem>(distinctUsed);
        var workBuckets = new Dictionary<FacetKey, FacetAccumulator>();
        var characterBuckets = new Dictionary<FacetKey, FacetAccumulator>();

        foreach (var (key, (rec, isActive, liveStreak, _)) in effectiveRecords)
        {
            if (rec.SwitchCount <= 0 && rec.ActiveScreenSeconds <= 0 && rec.CalendarSpanSeconds <= 0)
                continue;

            libraryByKey.TryGetValue(key, out var wp);
            string displayTitle = wp?.DisplayName ?? rec.TitleSnapshot ?? key;
            double composite = ComputeCompositeScore(
                rec.ActiveScreenSeconds, rec.CalendarSpanSeconds, rec.SwitchCount,
                maxActive, maxSpan, maxSwitches);

            var works = new List<string>();
            var characters = new List<string>();

            if (classificationIndex is not null)
            {
                var tags = ResolveClassificationTags(classificationIndex, key, wp);
                foreach (var tag in tags)
                {
                    if (tag.Key.Kind == FacetKind.Work && !string.IsNullOrEmpty(tag.Key.Id))
                    {
                        works.Add(tag.Name);
                        AccumulateFacet(workBuckets, tag.Key, tag.Name, key, displayTitle, rec);
                    }
                    else if (tag.Key.Kind == FacetKind.Character && !string.IsNullOrEmpty(tag.Key.Id))
                    {
                        characters.Add(tag.Name);
                        AccumulateFacet(characterBuckets, tag.Key, tag.Name, key, displayTitle, rec);
                    }
                }
            }

            rankItems.Add(new WallpaperUsageRankItem(
                key,
                displayTitle,
                wp,
                rec.SwitchCount,
                rec.ActiveScreenSeconds,
                rec.CalendarSpanSeconds,
                rec.LongestStreakSeconds,
                composite,
                rec.FirstUsedUtc,
                rec.LastUsedUtc,
                isActive,
                liveStreak,
                works.Distinct(StringComparer.Ordinal).ToArray(),
                characters.Distinct(StringComparer.Ordinal).ToArray()));
        }

        var sortedItems = SortRankItems(rankItems, rankBy);
        var favoriteWorks = BuildFacetSummaries(workBuckets);
        var favoriteCharacters = BuildFacetSummaries(characterBuckets);

        // Compute never-used wallpapers from library
        var neverUsed = new List<WallpaperInfo>();
        foreach (var (key, wp) in libraryByKey)
        {
            if (!effectiveRecords.TryGetValue(key, out var entry)
                || (entry.Rec.SwitchCount <= 0 && entry.Rec.ActiveScreenSeconds <= 0 && entry.Rec.CalendarSpanSeconds <= 0))
            {
                neverUsed.Add(wp);
            }
        }

        // Newest sessions first for UI display
        var recentNewestFirst = snapshot.RecentSessions
            .OrderByDescending(s => s.EndUtc)
            .ThenByDescending(s => s.StartUtc)
            .ToArray();

        return new WallpaperUsageInsights(
            TotalActiveScreenSeconds: totalActive,
            TotalCalendarSpanSeconds: totalSpan,
            TotalSwitches: totalSwitches,
            DistinctUsedCount: distinctUsed,
            LibraryTotalCount: libraryByKey.Count,
            NeverUsedCount: neverUsed.Count,
            NeverUsedWallpapers: neverUsed,
            CurrentActiveWallpaperKey: currentKey,
            CurrentActiveTitle: currentTitle,
            CurrentActiveWallpaper: currentWallpaper,
            CurrentStreakSeconds: currentStreak,
            CurrentSessionActiveSeconds: currentSessionActive,
            CurrentSessionStartUtc: currentStart,
            IsCurrentlyViewing: viewing,
            LongestStreakWallpaperKey: longestKey,
            LongestStreakTitle: longestTitle,
            LongestStreakSeconds: longestStreak,
            RankedWallpapers: sortedItems,
            FavoriteWorks: favoriteWorks,
            FavoriteCharacters: favoriteCharacters,
            RecentSessions: recentNewestFirst,
            GeneratedAtUtc: now);
    }

    internal static IReadOnlyList<WallpaperUsageRankItem> SortRankItems(
        IEnumerable<WallpaperUsageRankItem> items,
        UsageRankBy rankBy)
    {
        return (rankBy switch
        {
            UsageRankBy.ActiveScreen => items
                .OrderByDescending(i => i.ActiveScreenSeconds)
                .ThenByDescending(i => i.CalendarSpanSeconds)
                .ThenByDescending(i => i.SwitchCount),
            UsageRankBy.CalendarSpan => items
                .OrderByDescending(i => i.CalendarSpanSeconds)
                .ThenByDescending(i => i.ActiveScreenSeconds)
                .ThenByDescending(i => i.SwitchCount),
            UsageRankBy.Switches => items
                .OrderByDescending(i => i.SwitchCount)
                .ThenByDescending(i => i.ActiveScreenSeconds)
                .ThenByDescending(i => i.CalendarSpanSeconds),
            _ => items
                .OrderByDescending(i => i.CompositeScore)
                .ThenByDescending(i => i.ActiveScreenSeconds)
                .ThenByDescending(i => i.CalendarSpanSeconds)
                .ThenByDescending(i => i.SwitchCount)
        }).ThenBy(i => i.WallpaperKey, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>
    /// Smart cross-PC merge of two persisted usage states:
    /// - Normalizes keys (Workshop IDs match seamlessly across drive changes).
    /// - Deduplicates identical StartUtc sessions so overlapping backups never double-count.
    /// - Sums distinct non-overlapping sessions cleanly.
    /// </summary>
    internal static PersistedUsageState MergePersistedStates(PersistedUsageState local, PersistedUsageState imported)
    {
        var normLocal = NormalizeState(local);
        var normImported = NormalizeState(imported);

        // Prepare imported finalized records; if imported had an open session distinct from local's active session,
        // convert that imported active session into a finalized delta so cross-PC progress isn't lost.
        var impRecords = new Dictionary<string, WallpaperUsageRecord>(normImported.Records, StringComparer.OrdinalIgnoreCase);
        var impSessions = new List<WallpaperUsageSession>(normImported.RecentSessions);
        ActiveWallpaperSession? mergedActive = normLocal.ActiveSession;

        if (normImported.ActiveSession is { } impActive)
        {
            if (mergedActive is not null
                && StringComparer.OrdinalIgnoreCase.Equals(mergedActive.WallpaperKey, impActive.WallpaperKey)
                && Math.Abs((mergedActive.StartUtc - impActive.StartUtc).TotalSeconds) <= 2)
            {
                // Same ongoing session: keep the fuller progress without double counting.
                mergedActive = mergedActive with
                {
                    StartUtc = mergedActive.StartUtc <= impActive.StartUtc ? mergedActive.StartUtc : impActive.StartUtc,
                    LastSeenUtc = mergedActive.LastSeenUtc >= impActive.LastSeenUtc ? mergedActive.LastSeenUtc : impActive.LastSeenUtc,
                    AccumulatedActiveSeconds = Math.Max(mergedActive.AccumulatedActiveSeconds, impActive.AccumulatedActiveSeconds),
                    TitleSnapshot = mergedActive.TitleSnapshot ?? impActive.TitleSnapshot
                };
            }
            else if (mergedActive is null)
            {
                mergedActive = impActive;
            }
            else
            {
                // Imported active session belongs to another PC/time: fold it into imported completed records/sessions
                // unless local already recorded a session with the same (WallpaperKey, StartUtc).
                bool alreadyInLocal = normLocal.RecentSessions.Any(s =>
                    StringComparer.OrdinalIgnoreCase.Equals(s.WallpaperKey, impActive.WallpaperKey)
                    && Math.Abs((s.StartUtc - impActive.StartUtc).TotalSeconds) <= 2);
                if (!alreadyInLocal)
                {
                    DateTimeOffset endUtc = impActive.LastSeenUtc >= impActive.StartUtc ? impActive.LastSeenUtc : impActive.StartUtc;
                    long span = Math.Max(0L, (long)Math.Floor((endUtc - impActive.StartUtc).TotalSeconds));
                    long activeSec = Math.Max(0L, impActive.AccumulatedActiveSeconds);
                    if (span < activeSec) span = activeSec;

                    impSessions.Add(new WallpaperUsageSession
                    {
                        WallpaperKey = impActive.WallpaperKey,
                        TitleSnapshot = impActive.TitleSnapshot,
                        Monitor = impActive.Monitor,
                        StartUtc = impActive.StartUtc,
                        EndUtc = endUtc,
                        CalendarSpanSeconds = span,
                        ActiveScreenSeconds = activeSec,
                        Source = impActive.Source
                    });

                    impRecords.TryGetValue(impActive.WallpaperKey, out var baseRec);
                    impRecords[impActive.WallpaperKey] = new WallpaperUsageRecord
                    {
                        WallpaperKey = impActive.WallpaperKey,
                        TitleSnapshot = impActive.TitleSnapshot ?? baseRec?.TitleSnapshot,
                        SwitchCount = Math.Max(1, baseRec?.SwitchCount ?? 1),
                        ActiveScreenSeconds = (baseRec?.ActiveScreenSeconds ?? 0) + activeSec,
                        CalendarSpanSeconds = (baseRec?.CalendarSpanSeconds ?? 0) + span,
                        LongestStreakSeconds = Math.Max(baseRec?.LongestStreakSeconds ?? 0, span),
                        FirstUsedUtc = MinUtc(baseRec?.FirstUsedUtc, impActive.StartUtc),
                        LastUsedUtc = MaxUtc(baseRec?.LastUsedUtc, endUtc),
                        LastSource = impActive.Source
                    };
                }
            }
        }

        // Index sessions by (CanonicalKey, StartUnixSeconds) to find exact duplicates vs distinct sessions
        var localSessionMap = new Dictionary<(string Key, long StartSec), WallpaperUsageSession>(SessionKeyComparer.Instance);
        foreach (var s in normLocal.RecentSessions)
        {
            var sk = (s.WallpaperKey, s.StartUtc.ToUnixTimeSeconds());
            if (!localSessionMap.TryGetValue(sk, out var prev) || s.ActiveScreenSeconds > prev.ActiveScreenSeconds || s.CalendarSpanSeconds > prev.CalendarSpanSeconds)
                localSessionMap[sk] = s;
        }

        var localInBufferByWallpaper = new Dictionary<string, (int Count, long Span, long Active)>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in localSessionMap.Values)
        {
            localInBufferByWallpaper.TryGetValue(s.WallpaperKey, out var cur);
            localInBufferByWallpaper[s.WallpaperKey] = (cur.Count + 1, cur.Span + s.CalendarSpanSeconds, cur.Active + s.ActiveScreenSeconds);
        }

        var impSessionMap = new Dictionary<(string Key, long StartSec), WallpaperUsageSession>(SessionKeyComparer.Instance);
        foreach (var s in impSessions)
        {
            var sk = (s.WallpaperKey, s.StartUtc.ToUnixTimeSeconds());
            if (!impSessionMap.TryGetValue(sk, out var prev) || s.ActiveScreenSeconds > prev.ActiveScreenSeconds || s.CalendarSpanSeconds > prev.CalendarSpanSeconds)
                impSessionMap[sk] = s;
        }

        var impInBufferByWallpaper = new Dictionary<string, (int Count, long Span, long Active)>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in impSessionMap.Values)
        {
            impInBufferByWallpaper.TryGetValue(s.WallpaperKey, out var cur);
            impInBufferByWallpaper[s.WallpaperKey] = (cur.Count + 1, cur.Span + s.CalendarSpanSeconds, cur.Active + s.ActiveScreenSeconds);
        }

        var mergedSessionMap = new Dictionary<(string Key, long StartSec), WallpaperUsageSession>(localSessionMap, SessionKeyComparer.Instance);
        var overlapByWallpaper = new Dictionary<string, (int Count, long Span, long Active)>(StringComparer.OrdinalIgnoreCase);

        foreach (var (sk, s) in impSessionMap)
        {
            if (localSessionMap.TryGetValue(sk, out var localMatch))
            {
                long dupSpan = Math.Min(localMatch.CalendarSpanSeconds, s.CalendarSpanSeconds);
                long dupActive = Math.Min(localMatch.ActiveScreenSeconds, s.ActiveScreenSeconds);
                overlapByWallpaper.TryGetValue(s.WallpaperKey, out var cur);
                overlapByWallpaper[s.WallpaperKey] = (cur.Count + 1, cur.Span + dupSpan, cur.Active + dupActive);

                // Keep the fuller session metadata in merged RecentSessions
                mergedSessionMap[sk] = localMatch with
                {
                    TitleSnapshot = localMatch.TitleSnapshot ?? s.TitleSnapshot,
                    EndUtc = localMatch.EndUtc >= s.EndUtc ? localMatch.EndUtc : s.EndUtc,
                    CalendarSpanSeconds = Math.Max(localMatch.CalendarSpanSeconds, s.CalendarSpanSeconds),
                    ActiveScreenSeconds = Math.Max(localMatch.ActiveScreenSeconds, s.ActiveScreenSeconds)
                };
            }
            else
            {
                mergedSessionMap[sk] = s;
            }
        }

        var mergedInBufferByWallpaper = new Dictionary<string, (int Count, long Span, long Active)>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in mergedSessionMap.Values)
        {
            mergedInBufferByWallpaper.TryGetValue(s.WallpaperKey, out var cur);
            mergedInBufferByWallpaper[s.WallpaperKey] = (cur.Count + 1, cur.Span + s.CalendarSpanSeconds, cur.Active + s.ActiveScreenSeconds);
        }

        // Merge per-wallpaper records
        var mergedRecords = new Dictionary<string, WallpaperUsageRecord>(StringComparer.OrdinalIgnoreCase);
        var allKeys = new HashSet<string>(normLocal.Records.Keys, StringComparer.OrdinalIgnoreCase);
        allKeys.UnionWith(impRecords.Keys);

        static bool HasSameFirstUsedLineage(WallpaperUsageRecord a, WallpaperUsageRecord b) =>
            a.FirstUsedUtc is { } fa && b.FirstUsedUtc is { } fb
            && Math.Abs((fa - fb).TotalSeconds) <= 1.0;

        static bool IsCoveredAncestor(
            WallpaperUsageRecord older,
            WallpaperUsageRecord newer,
            (int Count, long Span, long Active) newerPreBufferHistory,
            (int Count, long Span, long Active) sharedInBuffer)
        {
            if (!HasSameFirstUsedLineage(older, newer))
                return false;
            if (older.LastUsedUtc is { } oldLast && newer.LastUsedUtc is { } newLast && oldLast > newLast)
                return false;
            if (older.SwitchCount > newer.SwitchCount
                || older.ActiveScreenSeconds > newer.ActiveScreenSeconds
                || older.CalendarSpanSeconds > newer.CalendarSpanSeconds
                || older.LongestStreakSeconds > newer.LongestStreakSeconds)
                return false;

            // Every switch/second in `older` must fit within `newer`'s pre-buffer history plus shared in-buffer sessions;
            // this distinguishes true ancestor snapshots (rolled out of the 250-session ring buffer) from diverged
            // cross-PC branches that hold distinct in-buffer sessions.
            return older.SwitchCount <= newerPreBufferHistory.Count + sharedInBuffer.Count
                && older.ActiveScreenSeconds <= newerPreBufferHistory.Active + sharedInBuffer.Active
                && older.CalendarSpanSeconds <= newerPreBufferHistory.Span + sharedInBuffer.Span;
        }

        foreach (string key in allKeys)
        {
            bool hasLocal = normLocal.Records.TryGetValue(key, out var loc);
            bool hasImp = impRecords.TryGetValue(key, out var imp);

            if (hasLocal && !hasImp)
            {
                mergedRecords[key] = loc!;
                continue;
            }
            if (!hasLocal && hasImp)
            {
                mergedRecords[key] = imp!;
                continue;
            }

            // Both local and imported have records for this wallpaper
            var l = loc!;
            var r = imp!;
            overlapByWallpaper.TryGetValue(key, out var overlap);
            localInBufferByWallpaper.TryGetValue(key, out var localBuf);
            impInBufferByWallpaper.TryGetValue(key, out var impBuf);
            mergedInBufferByWallpaper.TryGetValue(key, out var mergedBuf);

            var localHist = (
                Count: Math.Max(0, l.SwitchCount - localBuf.Count),
                Span: Math.Max(0L, l.CalendarSpanSeconds - localBuf.Span),
                Active: Math.Max(0L, l.ActiveScreenSeconds - localBuf.Active));
            var impHist = (
                Count: Math.Max(0, r.SwitchCount - impBuf.Count),
                Span: Math.Max(0L, r.CalendarSpanSeconds - impBuf.Span),
                Active: Math.Max(0L, r.ActiveScreenSeconds - impBuf.Active));

            // Detect exact snapshot re-import or ancestor-subset snapshot even when sessions rolled out of the 250 ring buffer
            bool identicalSnapshot = overlap.Count == 0
                && l.SwitchCount == r.SwitchCount
                && l.ActiveScreenSeconds == r.ActiveScreenSeconds
                && l.CalendarSpanSeconds == r.CalendarSpanSeconds
                && l.LongestStreakSeconds == r.LongestStreakSeconds
                && l.FirstUsedUtc == r.FirstUsedUtc
                && l.LastUsedUtc == r.LastUsedUtc;

            bool ancestorSubset = IsCoveredAncestor(r, l, localHist, overlap)
                || IsCoveredAncestor(l, r, impHist, overlap);

            int mergedSwitches;
            long mergedActiveSec;
            long mergedSpanSec;

            if (identicalSnapshot || ancestorSubset)
            {
                mergedSwitches = Math.Max(l.SwitchCount, r.SwitchCount);
                mergedActiveSec = Math.Max(l.ActiveScreenSeconds, r.ActiveScreenSeconds);
                mergedSpanSec = Math.Max(l.CalendarSpanSeconds, r.CalendarSpanSeconds);
            }
            else if (HasSameFirstUsedLineage(l, r) && (localHist.Count > 0 || impHist.Count > 0))
            {
                // Same lineage with rolled-out history and diverged recent sessions:
                // deduplicate shared pre-buffer history via Math.Max, then add deduplicated in-buffer sessions.
                int histSwitches = Math.Max(localHist.Count, impHist.Count);
                long histActive = Math.Max(localHist.Active, impHist.Active);
                long histSpan = Math.Max(localHist.Span, impHist.Span);

                mergedSwitches = Math.Max(Math.Max(l.SwitchCount, r.SwitchCount), histSwitches + mergedBuf.Count);
                mergedActiveSec = Math.Max(Math.Max(l.ActiveScreenSeconds, r.ActiveScreenSeconds), histActive + mergedBuf.Active);
                mergedSpanSec = Math.Max(Math.Max(l.CalendarSpanSeconds, r.CalendarSpanSeconds), histSpan + mergedBuf.Span);
            }
            else
            {
                mergedSwitches = Math.Max(Math.Max(l.SwitchCount, r.SwitchCount), l.SwitchCount + r.SwitchCount - overlap.Count);
                mergedActiveSec = Math.Max(Math.Max(l.ActiveScreenSeconds, r.ActiveScreenSeconds), l.ActiveScreenSeconds + r.ActiveScreenSeconds - overlap.Active);
                mergedSpanSec = Math.Max(Math.Max(l.CalendarSpanSeconds, r.CalendarSpanSeconds), l.CalendarSpanSeconds + r.CalendarSpanSeconds - overlap.Span);
            }

            bool impNewer = (r.LastUsedUtc ?? DateTimeOffset.MinValue) > (l.LastUsedUtc ?? DateTimeOffset.MinValue);
            mergedRecords[key] = new WallpaperUsageRecord
            {
                WallpaperKey = key,
                TitleSnapshot = impNewer ? (r.TitleSnapshot ?? l.TitleSnapshot) : (l.TitleSnapshot ?? r.TitleSnapshot),
                SwitchCount = mergedSwitches,
                ActiveScreenSeconds = mergedActiveSec,
                CalendarSpanSeconds = mergedSpanSec,
                LongestStreakSeconds = Math.Max(l.LongestStreakSeconds, r.LongestStreakSeconds),
                FirstUsedUtc = MinUtc(l.FirstUsedUtc, r.FirstUsedUtc),
                LastUsedUtc = MaxUtc(l.LastUsedUtc, r.LastUsedUtc),
                LastSource = impNewer ? r.LastSource : l.LastSource
            };
        }

        var mergedSessions = TrimRecentSessions(mergedSessionMap.Values);
        return new PersistedUsageState
        {
            Version = 1,
            ActiveSession = mergedActive,
            Records = mergedRecords,
            RecentSessions = mergedSessions,
            UpdatedUtc = DateTimeOffset.UtcNow
        };
    }

    internal static PersistedUsageState? TryReadPersistedState(string filePath)
    {
        if (TryReadSingleFile(filePath, out var state)) return state;
        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposing = true;

        // Release native hooks and timer OUTSIDE _gate to eliminate any chance of shutdown deadlock.
        _systemMonitor?.Dispose();
        _tickTimer?.Dispose();

        lock (_gate)
        {
            if (_disposed) return;
            try
            {
                var now = _utcNow();
                AdvanceActiveClockLocked(now);
                if (_activeSession is not null)
                    _activeSession = _activeSession with { LastSeenUtc = now >= _activeSession.LastSeenUtc ? now : _activeSession.LastSeenUtc };
                if (_dirty || _activeSession is not null)
                    SaveLocked(now);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"WallpaperUsageTracker final flush failed: {ex.Message}");
            }
            finally
            {
                _disposed = true;
            }
        }
    }

    private bool IsActivelyViewingLocked() =>
        !_isSessionLocked && !_isPowerSuspended && _displayState != ConsoleDisplayState.Off;

    private void AdvanceActiveClockLocked(DateTimeOffset now)
    {
        double wallElapsed = (now - _lastActiveCheckpointUtc).TotalSeconds;
        _lastActiveCheckpointUtc = now;

        double elapsed;
        if (!_useSyntheticClock)
        {
            long monoNow = Environment.TickCount64;
            elapsed = Math.Max(0.0, (monoNow - _lastActiveMonotonicMs) / 1000.0);
            _lastActiveMonotonicMs = monoNow;
        }
        else
        {
            elapsed = wallElapsed;
        }

        if (_activeSession is null || elapsed <= 0 || !double.IsFinite(elapsed))
            return;

        if (!IsActivelyViewingLocked())
            return;

        // Clamp single-step delta so missed Modern Standby suspend events or NTP jumps never inflate active time.
        if (elapsed > _maxActiveStepSeconds)
            elapsed = _maxActiveStepSeconds;

        _activeSecondCarry += elapsed;
        long wholeSeconds = (long)Math.Floor(_activeSecondCarry);
        if (wholeSeconds <= 0) return;

        _activeSecondCarry -= wholeSeconds;
        _activeSession = _activeSession with
        {
            AccumulatedActiveSeconds = _activeSession.AccumulatedActiveSeconds + wholeSeconds,
            LastSeenUtc = now >= _activeSession.LastSeenUtc ? now : _activeSession.LastSeenUtc
        };
        _dirty = true;
    }

    private void FinalizeSessionLocked(ActiveWallpaperSession session, DateTimeOffset endUtc)
    {
        DateTimeOffset safeEnd = endUtc >= session.StartUtc ? endUtc : session.StartUtc;
        long spanSeconds = Math.Max(0L, (long)Math.Floor((safeEnd - session.StartUtc).TotalSeconds));
        long activeSeconds = Math.Max(0L, session.AccumulatedActiveSeconds);
        if (spanSeconds < activeSeconds) spanSeconds = activeSeconds;

        _records.TryGetValue(session.WallpaperKey, out var existing);
        var updated = new WallpaperUsageRecord
        {
            WallpaperKey = session.WallpaperKey,
            TitleSnapshot = session.TitleSnapshot ?? existing?.TitleSnapshot,
            SwitchCount = Math.Max(1, existing?.SwitchCount ?? 1),
            ActiveScreenSeconds = (existing?.ActiveScreenSeconds ?? 0L) + activeSeconds,
            CalendarSpanSeconds = (existing?.CalendarSpanSeconds ?? 0L) + spanSeconds,
            LongestStreakSeconds = Math.Max(existing?.LongestStreakSeconds ?? 0L, spanSeconds),
            FirstUsedUtc = MinUtc(existing?.FirstUsedUtc, session.StartUtc),
            LastUsedUtc = MaxUtc(existing?.LastUsedUtc, safeEnd),
            LastSource = existing?.LastSource ?? session.Source
        };
        _records[session.WallpaperKey] = updated;

        _recentSessions.Add(new WallpaperUsageSession
        {
            WallpaperKey = session.WallpaperKey,
            TitleSnapshot = session.TitleSnapshot ?? existing?.TitleSnapshot,
            Monitor = session.Monitor,
            StartUtc = session.StartUtc,
            EndUtc = safeEnd,
            CalendarSpanSeconds = spanSeconds,
            ActiveScreenSeconds = activeSeconds,
            Source = session.Source
        });

        if (_recentSessions.Count > MaxRecentSessions)
            _recentSessions.RemoveRange(0, _recentSessions.Count - MaxRecentSessions);

        _activeSession = null;
        _activeSecondCarry = 0;
        _dirty = true;
    }

    private void StartNewSessionLocked(
        string canonicalKey,
        string? titleSnapshot,
        UsageSwitchSource source,
        string monitor,
        DateTimeOffset now)
    {
        _records.TryGetValue(canonicalKey, out var existing);
        string? resolvedTitle = titleSnapshot ?? existing?.TitleSnapshot;

        _records[canonicalKey] = new WallpaperUsageRecord
        {
            WallpaperKey = canonicalKey,
            TitleSnapshot = resolvedTitle,
            SwitchCount = (existing?.SwitchCount ?? 0) + 1,
            ActiveScreenSeconds = existing?.ActiveScreenSeconds ?? 0L,
            CalendarSpanSeconds = existing?.CalendarSpanSeconds ?? 0L,
            LongestStreakSeconds = existing?.LongestStreakSeconds ?? 0L,
            FirstUsedUtc = existing?.FirstUsedUtc ?? now,
            LastUsedUtc = now,
            LastSource = source
        };

        _activeSession = new ActiveWallpaperSession
        {
            WallpaperKey = canonicalKey,
            TitleSnapshot = resolvedTitle,
            Monitor = monitor,
            StartUtc = now,
            LastSeenUtc = now,
            AccumulatedActiveSeconds = 0,
            Source = source
        };
        _lastActiveCheckpointUtc = now;
        _activeSecondCarry = 0;
        _dirty = true;
    }

    private PersistedUsageState BuildPersistedStateLocked(DateTimeOffset now) => new()
    {
        Version = 1,
        ActiveSession = _activeSession,
        Records = new Dictionary<string, WallpaperUsageRecord>(_records, StringComparer.OrdinalIgnoreCase),
        RecentSessions = new List<WallpaperUsageSession>(_recentSessions),
        UpdatedUtc = now
    };

    private void SaveLocked(DateTimeOffset now)
    {
        try
        {
            var payload = BuildPersistedStateLocked(now);
            string json = JsonSerializer.Serialize(payload, AppStoresJsonContext.WebIndented.PersistedUsageState);
            ClassificationStore.WriteAtomic(_filePath, json, keepBackup: true);
            _lastFlushUtc = now;
            _dirty = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"Could not persist usage stats to {_filePath}: {ex.Message}");
        }
    }

    private void RaiseChangedSafe()
    {
        try { Changed?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine($"WallpaperUsageTracker Changed listener error: {ex.Message}");
        }
    }

    private static PersistedUsageState ReadStateOrEmpty(string path)
    {
        if (TryReadSingleFile(path, out var state)) return state;
        string backup = path + ".previous";
        if (File.Exists(backup) && TryReadSingleFile(backup, out var recovered)) return recovered;
        return new PersistedUsageState();
    }

    private static bool TryReadSingleFile(string path, out PersistedUsageState state)
    {
        state = new PersistedUsageState();
        if (!File.Exists(path)) return false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length == 0 || stream.Length > MaxStoreBytes) return false;
            var raw = JsonSerializer.Deserialize(stream, AppStoresJsonContext.WebIndented.PersistedUsageState);
            if (raw is null || raw.Version != 1) return false;
            state = NormalizeState(raw);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            Debug.WriteLine($"Could not read usage stats {path}: {ex.Message}");
            return false;
        }
    }

    private static PersistedUsageState NormalizeState(PersistedUsageState raw)
    {
        var records = new Dictionary<string, WallpaperUsageRecord>(StringComparer.OrdinalIgnoreCase);
        if (raw.Records is not null)
        {
            foreach (var (rawKey, rec) in raw.Records)
            {
                if (rec is null) continue;
                string? canonical = WallpaperUsageKey.Normalize(string.IsNullOrWhiteSpace(rec.WallpaperKey) ? rawKey : rec.WallpaperKey);
                if (string.IsNullOrWhiteSpace(canonical)) continue;
                var normalized = rec.Normalize(canonical);
                if (records.TryGetValue(canonical, out var existing))
                {
                    records[canonical] = new WallpaperUsageRecord
                    {
                        WallpaperKey = canonical,
                        TitleSnapshot = normalized.TitleSnapshot ?? existing.TitleSnapshot,
                        SwitchCount = existing.SwitchCount + normalized.SwitchCount,
                        ActiveScreenSeconds = existing.ActiveScreenSeconds + normalized.ActiveScreenSeconds,
                        CalendarSpanSeconds = existing.CalendarSpanSeconds + normalized.CalendarSpanSeconds,
                        LongestStreakSeconds = Math.Max(existing.LongestStreakSeconds, normalized.LongestStreakSeconds),
                        FirstUsedUtc = MinUtc(existing.FirstUsedUtc, normalized.FirstUsedUtc),
                        LastUsedUtc = MaxUtc(existing.LastUsedUtc, normalized.LastUsedUtc),
                        LastSource = normalized.LastSource
                    };
                }
                else
                {
                    records[canonical] = normalized;
                }
            }
        }

        ActiveWallpaperSession? active = null;
        if (raw.ActiveSession is { } rawActive)
        {
            string? canonical = WallpaperUsageKey.Normalize(rawActive.WallpaperKey);
            if (!string.IsNullOrWhiteSpace(canonical) && rawActive.StartUtc != default)
            {
                DateTimeOffset lastSeen = rawActive.LastSeenUtc >= rawActive.StartUtc ? rawActive.LastSeenUtc : rawActive.StartUtc;
                active = rawActive with
                {
                    WallpaperKey = canonical,
                    TitleSnapshot = string.IsNullOrWhiteSpace(rawActive.TitleSnapshot) ? null : rawActive.TitleSnapshot.Trim(),
                    Monitor = string.IsNullOrWhiteSpace(rawActive.Monitor) ? "Monitor0" : rawActive.Monitor.Trim(),
                    LastSeenUtc = lastSeen,
                    AccumulatedActiveSeconds = Math.Max(0L, rawActive.AccumulatedActiveSeconds),
                    Source = Enum.IsDefined(rawActive.Source) ? rawActive.Source : UsageSwitchSource.App
                };
            }
        }

        var normalizedSessions = new List<WallpaperUsageSession>();
        if (raw.RecentSessions is not null)
        {
            foreach (var s in raw.RecentSessions)
            {
                if (s is null || s.StartUtc == default) continue;
                string? canonical = WallpaperUsageKey.Normalize(s.WallpaperKey);
                if (string.IsNullOrWhiteSpace(canonical)) continue;
                DateTimeOffset endUtc = s.EndUtc >= s.StartUtc ? s.EndUtc : s.StartUtc;
                long span = Math.Max(0L, s.CalendarSpanSeconds);
                long activeSec = Math.Max(0L, s.ActiveScreenSeconds);
                normalizedSessions.Add(s with
                {
                    WallpaperKey = canonical,
                    TitleSnapshot = string.IsNullOrWhiteSpace(s.TitleSnapshot) ? null : s.TitleSnapshot.Trim(),
                    Monitor = string.IsNullOrWhiteSpace(s.Monitor) ? "Monitor0" : s.Monitor.Trim(),
                    EndUtc = endUtc,
                    CalendarSpanSeconds = span,
                    ActiveScreenSeconds = activeSec,
                    Source = Enum.IsDefined(s.Source) ? s.Source : UsageSwitchSource.App
                });
            }
        }

        return new PersistedUsageState
        {
            Version = 1,
            ActiveSession = active,
            Records = records,
            RecentSessions = TrimRecentSessions(normalizedSessions),
            UpdatedUtc = raw.UpdatedUtc == default ? DateTimeOffset.UtcNow : raw.UpdatedUtc
        };
    }

    private static List<WallpaperUsageSession> TrimRecentSessions(IEnumerable<WallpaperUsageSession> sessions)
    {
        var list = sessions
            .OrderBy(s => s.StartUtc)
            .ThenBy(s => s.EndUtc)
            .ToList();
        if (list.Count > MaxRecentSessions)
            list.RemoveRange(0, list.Count - MaxRecentSessions);
        return list;
    }

    private static double ComputeCompositeScore(
        long activeSeconds,
        long spanSeconds,
        int switches,
        long maxActive,
        long maxSpan,
        int maxSwitches)
    {
        double a = maxActive > 0 ? activeSeconds / (double)maxActive : 0;
        double c = maxSpan > 0 ? spanSeconds / (double)maxSpan : 0;
        double s = maxSwitches > 0 ? switches / (double)maxSwitches : 0;
        return Math.Round((0.50 * a + 0.30 * c + 0.20 * s) * 100.0, 2);
    }

    private static IEnumerable<ClassificationTag> ResolveClassificationTags(
        ClassificationIndex index,
        string canonicalKey,
        WallpaperInfo? wp)
    {
        if (wp?.ProjectJsonPath is { Length: > 0 } path)
        {
            var byPath = index.GetTags(path);
            if (byPath.Any()) return byPath;
        }
        var byCanonical = index.GetTags(canonicalKey);
        if (byCanonical.Any()) return byCanonical;
        if (WallpaperUsageKey.ExtractWorkshopId(canonicalKey) is { } wid)
        {
            var byWid = index.GetTags(wid);
            if (byWid.Any()) return byWid;
        }
        return [];
    }

    private static void AccumulateFacet(
        Dictionary<FacetKey, FacetAccumulator> buckets,
        FacetKey key,
        string name,
        string wallpaperKey,
        string wallpaperTitle,
        WallpaperUsageRecord rec)
    {
        if (!buckets.TryGetValue(key, out var acc))
        {
            acc = new FacetAccumulator(key, name);
            buckets[key] = acc;
        }
        acc.Add(wallpaperKey, wallpaperTitle, rec);
    }

    private static IReadOnlyList<FacetUsageSummary> BuildFacetSummaries(Dictionary<FacetKey, FacetAccumulator> buckets)
    {
        if (buckets.Count == 0) return [];
        long maxActive = Math.Max(1L, buckets.Values.Max(b => b.TotalActiveScreenSeconds));
        long maxSpan = Math.Max(1L, buckets.Values.Max(b => b.TotalCalendarSpanSeconds));
        int maxSwitches = Math.Max(1, buckets.Values.Max(b => b.TotalSwitchCount));

        return buckets.Values
            .Select(b => new FacetUsageSummary(
                b.Key,
                b.Name,
                b.WallpaperKeys.Count,
                b.TotalSwitchCount,
                b.TotalActiveScreenSeconds,
                b.TotalCalendarSpanSeconds,
                b.LongestStreakSeconds,
                ComputeCompositeScore(b.TotalActiveScreenSeconds, b.TotalCalendarSpanSeconds, b.TotalSwitchCount, maxActive, maxSpan, maxSwitches),
                b.TopWallpaperKey,
                b.TopWallpaperTitle))
            .OrderByDescending(s => s.CompositeScore)
            .ThenByDescending(s => s.TotalActiveScreenSeconds)
            .ThenByDescending(s => s.TotalCalendarSpanSeconds)
            .ThenByDescending(s => s.TotalSwitchCount)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static DateTimeOffset? MinUtc(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null ? b : b is null ? a : (a <= b ? a : b);

    private static DateTimeOffset? MaxUtc(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null ? b : b is null ? a : (a >= b ? a : b);

    private sealed class FacetAccumulator(FacetKey key, string name)
    {
        public FacetKey Key { get; } = key;
        public string Name { get; } = name;
        public HashSet<string> WallpaperKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int TotalSwitchCount { get; private set; }
        public long TotalActiveScreenSeconds { get; private set; }
        public long TotalCalendarSpanSeconds { get; private set; }
        public long LongestStreakSeconds { get; private set; }
        public string? TopWallpaperKey { get; private set; }
        public string? TopWallpaperTitle { get; private set; }
        private long _topScoreMetric = -1;

        public void Add(string wallpaperKey, string wallpaperTitle, WallpaperUsageRecord rec)
        {
            if (!WallpaperKeys.Add(wallpaperKey)) return;
            TotalSwitchCount += rec.SwitchCount;
            TotalActiveScreenSeconds += rec.ActiveScreenSeconds;
            TotalCalendarSpanSeconds += rec.CalendarSpanSeconds;
            if (rec.LongestStreakSeconds > LongestStreakSeconds)
                LongestStreakSeconds = rec.LongestStreakSeconds;

            long metric = rec.ActiveScreenSeconds * 2 + rec.CalendarSpanSeconds + rec.SwitchCount * 60L;
            if (metric > _topScoreMetric)
            {
                _topScoreMetric = metric;
                TopWallpaperKey = wallpaperKey;
                TopWallpaperTitle = wallpaperTitle;
            }
        }
    }

    private sealed class SessionKeyComparer : IEqualityComparer<(string Key, long StartSec)>
    {
        public static readonly SessionKeyComparer Instance = new();
        public bool Equals((string Key, long StartSec) x, (string Key, long StartSec) y) =>
            x.StartSec == y.StartSec && StringComparer.OrdinalIgnoreCase.Equals(x.Key, y.Key);
        public int GetHashCode((string Key, long StartSec) obj) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Key), obj.StartSec);
    }

    /// <summary>
    /// Dedicated lightweight hidden Win32 top-level window listening to:
    /// - Session Lock/Unlock (WTSRegisterSessionNotification / WM_WTSSESSION_CHANGE)
    /// - Power Suspend/Resume (WM_POWERBROADCAST PBT_APMSUSPEND / PBT_APMRESUME*)
    /// - Monitor On/Off/Dimmed (RegisterPowerSettingNotification / GUID_CONSOLE_DISPLAY_STATE)
    /// Safe fallback: returns null if registration fails in restricted/headless environments.
    /// </summary>
    private sealed class Win32UsageSystemMonitor : IDisposable
    {
        private const uint WM_DESTROY = 0x0002;
        private const uint WM_CLOSE = 0x0010;
        private const uint WM_POWERBROADCAST = 0x0218;
        private const uint WM_WTSSESSION_CHANGE = 0x02B1;

        private const int WTS_CONSOLE_CONNECT = 0x1;
        private const int WTS_CONSOLE_DISCONNECT = 0x2;
        private const int WTS_REMOTE_CONNECT = 0x3;
        private const int WTS_REMOTE_DISCONNECT = 0x4;
        private const int WTS_SESSION_LOCK = 0x7;
        private const int WTS_SESSION_UNLOCK = 0x8;

        private const int PBT_APMSUSPEND = 0x0004;
        private const int PBT_APMRESUMESUSPEND = 0x0007;
        private const int PBT_APMRESUMEAUTOMATIC = 0x0012;
        private const int PBT_POWERSETTINGCHANGE = 0x8013;

        private const uint NOTIFY_FOR_THIS_SESSION = 0;
        private const uint DEVICE_NOTIFY_WINDOW_HANDLE = 0;
        private static readonly Guid GuidConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");

        private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        private readonly Action<bool> _onSessionLock;
        private readonly Action<bool> _onPowerSuspend;
        private readonly Action<ConsoleDisplayState> _onDisplayState;
        private readonly string _className;
        private readonly WndProcDelegate _wndProc;
        private readonly Thread _thread;
        private readonly ManualResetEventSlim _ready = new(false);
        private int _readyOwners = 2;

        private IntPtr _hwnd;
        private IntPtr _hPowerNotify;
        private bool _wtsRegistered;
        private volatile bool _disposed;

        internal bool IsRegistered => Volatile.Read(ref _hwnd) != IntPtr.Zero && (_hPowerNotify != IntPtr.Zero || _wtsRegistered);

        private Win32UsageSystemMonitor(
            Action<bool> onSessionLock,
            Action<bool> onPowerSuspend,
            Action<ConsoleDisplayState> onDisplayState,
            bool waitForReady)
        {
            _onSessionLock = onSessionLock;
            _onPowerSuspend = onPowerSuspend;
            _onDisplayState = onDisplayState;
            _className = $"WallArchivistUsageMonitor_{Guid.NewGuid():N}";
            _wndProc = WndProc;
            _thread = new Thread(RunMessageLoop)
            {
                IsBackground = true,
                Name = "WallArchivist.UsagePowerMonitor"
            };
            _thread.Start();
            if (waitForReady)
                _ready.Wait(TimeSpan.FromSeconds(2));
        }

        internal static Win32UsageSystemMonitor? TryStart(
            Action<bool> onSessionLock,
            Action<bool> onPowerSuspend,
            Action<ConsoleDisplayState> onDisplayState,
            bool waitForReady = true)
        {
            try
            {
                var monitor = new Win32UsageSystemMonitor(onSessionLock, onPowerSuspend, onDisplayState, waitForReady);
                if (waitForReady && Volatile.Read(ref monitor._hwnd) == IntPtr.Zero)
                {
                    monitor.Dispose();
                    return null;
                }
                return monitor;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Debug.WriteLine($"Win32UsageSystemMonitor unavailable, using safe fallback: {ex.Message}");
                return null;
            }
        }

        private void SignalReadySafe()
        {
            if (Volatile.Read(ref _readyOwners) <= 0) return;
            if (!_disposed)
            {
                try { _ready.Set(); }
                catch (ObjectDisposedException) { }
            }
        }

        private void ReleaseReadyOwner()
        {
            if (Interlocked.Decrement(ref _readyOwners) == 0)
                _ready.Dispose();
        }

        private void RunMessageLoop()
        {
            IntPtr hInstance = GetModuleHandle(null);
            ushort atom = 0;
            try
            {
                var wc = new WNDCLASSEX
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                    hInstance = hInstance,
                    lpszClassName = _className
                };
                atom = RegisterClassEx(ref wc);
                if (atom == 0)
                {
                    SignalReadySafe();
                    return;
                }

                // Regular top-level hidden window (not HWND_MESSAGE) so WM_POWERBROADCAST & WTS events arrive.
                IntPtr createdHwnd = CreateWindowEx(0, _className, "", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
                if (createdHwnd == IntPtr.Zero)
                {
                    SignalReadySafe();
                    return;
                }
                Interlocked.Exchange(ref _hwnd, createdHwnd);
                if (_disposed)
                {
                    Volatile.Write(ref _hwnd, IntPtr.Zero);
                    DestroyWindow(createdHwnd);
                    SignalReadySafe();
                    return;
                }

                try
                {
                    _wtsRegistered = WTSRegisterSessionNotification(_hwnd, NOTIFY_FOR_THIS_SESSION);
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
                {
                    Debug.WriteLine($"WTSRegisterSessionNotification unavailable: {ex.Message}");
                }

                try
                {
                    Guid guid = GuidConsoleDisplayState;
                    _hPowerNotify = RegisterPowerSettingNotification(_hwnd, ref guid, DEVICE_NOTIFY_WINDOW_HANDLE);
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
                {
                    Debug.WriteLine($"RegisterPowerSettingNotification unavailable: {ex.Message}");
                }

                SignalReadySafe();

                while (GetMessage(out MSG msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Debug.WriteLine($"Win32UsageSystemMonitor loop error: {ex.Message}");
                SignalReadySafe();
            }
            finally
            {
                UnregisterNotificationsOnWindowThread();
                Volatile.Write(ref _hwnd, IntPtr.Zero);
                if (atom != 0)
                    UnregisterClass(_className, hInstance);
                ReleaseReadyOwner();
                GC.KeepAlive(_wndProc);
            }
        }

        private void UnregisterNotificationsOnWindowThread()
        {
            if (_hPowerNotify != IntPtr.Zero)
            {
                try { UnregisterPowerSettingNotification(_hPowerNotify); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { Debug.WriteLine(ex.Message); }
                _hPowerNotify = IntPtr.Zero;
            }
            if (_wtsRegistered && _hwnd != IntPtr.Zero)
            {
                try { WTSUnRegisterSessionNotification(_hwnd); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { Debug.WriteLine(ex.Message); }
                _wtsRegistered = false;
            }
        }

        private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                switch (msg)
                {
                    case WM_WTSSESSION_CHANGE:
                        int reason = unchecked((int)wParam.ToInt64());
                        if (reason is WTS_SESSION_LOCK or WTS_CONSOLE_DISCONNECT or WTS_REMOTE_DISCONNECT)
                            _onSessionLock(true);
                        else if (reason is WTS_SESSION_UNLOCK or WTS_CONSOLE_CONNECT or WTS_REMOTE_CONNECT)
                            _onSessionLock(false);
                        break;

                    case WM_POWERBROADCAST:
                        int powerEvent = unchecked((int)wParam.ToInt64());
                        if (powerEvent == PBT_APMSUSPEND)
                            _onPowerSuspend(true);
                        else if (powerEvent is PBT_APMRESUMESUSPEND or PBT_APMRESUMEAUTOMATIC)
                            _onPowerSuspend(false);
                        else if (powerEvent == PBT_POWERSETTINGCHANGE && lParam != IntPtr.Zero)
                            HandlePowerSettingChange(lParam);
                        break;

                    case WM_CLOSE:
                        UnregisterNotificationsOnWindowThread();
                        DestroyWindow(hWnd);
                        return IntPtr.Zero;

                    case WM_DESTROY:
                        UnregisterNotificationsOnWindowThread();
                        PostQuitMessage(0);
                        return IntPtr.Zero;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Debug.WriteLine($"Win32UsageSystemMonitor WndProc error: {ex.Message}");
            }

            return DefWindowProc(hWnd, msg, wParam, lParam);
        }

        private void HandlePowerSettingChange(IntPtr lParam)
        {
            // POWERBROADCAST_SETTING layout: Guid PowerSetting (0..15), DWORD DataLength (16..19), BYTE Data[1] (20..)
            Span<byte> guidBytes = stackalloc byte[16];
            for (int i = 0; i < 16; i++)
                guidBytes[i] = Marshal.ReadByte(lParam, i);
            var settingGuid = new Guid(guidBytes);
            if (settingGuid != GuidConsoleDisplayState) return;

            int dataLength = Marshal.ReadInt32(lParam, 16);
            if (dataLength < 4) return;
            int value = Marshal.ReadInt32(lParam, 20);
            var state = value switch
            {
                0 => ConsoleDisplayState.Off,
                2 => ConsoleDisplayState.Dimmed,
                _ => ConsoleDisplayState.On
            };
            _onDisplayState(state);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Thread.MemoryBarrier();
            IntPtr hwnd = Volatile.Read(ref _hwnd);
            if (hwnd != IntPtr.Zero)
                PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            // Avoid Thread.Join on STA UI threads: CLR maps it to CoWaitForMultipleHandles,
            // which pumps CoreMessagingXP messages re-entrantly during WinUI shutdown.
            if (_thread.IsAlive && Thread.CurrentThread != _thread
                && Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            {
                _thread.Join(TimeSpan.FromMilliseconds(800));
            }
            ReleaseReadyOwner();
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEX
        {
            public uint cbSize;
            public uint style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            [MarshalAs(UnmanagedType.LPWStr)] public string? lpszMenuName;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int ptX;
            public int ptY;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string? lpModuleName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnregisterClass(string lpClassName, IntPtr hInstance);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowEx(
            uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
            int x, int y, int nWidth, int nHeight,
            IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr DefWindowProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern void PostQuitMessage(int nExitCode);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid PowerSettingGuid, uint Flags);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnregisterPowerSettingNotification(IntPtr Handle);

        [DllImport("wtsapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WTSRegisterSessionNotification(IntPtr hWnd, uint dwFlags);

        [DllImport("wtsapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WTSUnRegisterSessionNotification(IntPtr hWnd);
    }
}
