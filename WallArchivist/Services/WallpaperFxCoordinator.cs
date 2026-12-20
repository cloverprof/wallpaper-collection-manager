using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace WallArchivist.Services;

/// <summary>
/// Singleton coordinator bridging <see cref="WallpaperFxStore"/>, active Wallpaper Engine per-monitor state,
/// Studio V2 live slider preview, and <see cref="DesktopWorkerWHost"/> GPU rendering.
/// Strictly read-only on Wallpaper Engine's <c>config.json</c> (stamp-checked for zero steady-state I/O).
/// </summary>
public sealed class WallpaperFxCoordinator : IDisposable
{
    private const int ConfigPollIntervalMs = 2000;
    private const int MaxEngineConfigBytes = 16 * 1024 * 1024;

    private readonly WallpaperFxStore _store;
    private readonly IWallpaperService? _wallpaperService;
    private readonly DesktopWorkerWHost? _host;
    private readonly Action<IReadOnlyDictionary<int, WallpaperFxProfile>>? _testSink;

    private readonly object _gate = new();
    private readonly Dictionary<int, string> _activeWallpaperByMonitor = new();
    private readonly Dictionary<int, WallpaperFxProfile> _livePreviewByMonitor = new();
    private readonly Dictionary<int, WallpaperFxProfile> _lastPublishedByMonitor = new();

    private Timer? _configPollTimer;
    private string? _cachedEngineConfigPath;
    private long _lastConfigWriteTicks;
    private long _lastConfigLength;
    private bool _started;
    private bool _lowMemory;
    private bool _disposed;

    public WallpaperFxStore Store => _store;

    public bool IsStarted
    {
        get
        {
            lock (_gate) return _started && !_disposed;
        }
    }

    internal bool IsConfigPollTimerActive
    {
        get
        {
            lock (_gate) return _configPollTimer is not null;
        }
    }

    public event EventHandler? EffectiveProfilesChanged;

    public WallpaperFxCoordinator(WallpaperFxStore store, IWallpaperService? wallpaperService = null)
        : this(store, wallpaperService, createNativeHost: true, testSink: null)
    {
    }

    internal WallpaperFxCoordinator(
        WallpaperFxStore store,
        IWallpaperService? wallpaperService,
        bool createNativeHost,
        Action<IReadOnlyDictionary<int, WallpaperFxProfile>>? testSink)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _wallpaperService = wallpaperService;
        _host = createNativeHost ? new DesktopWorkerWHost() : null;
        _testSink = testSink;
    }

    public void Start()
    {
        bool shouldPublish;
        lock (_gate)
        {
            if (_disposed || _started) return;
            _started = true;
            _lastConfigWriteTicks = 0;
            _lastConfigLength = 0;

            if (_wallpaperService is not null)
                _wallpaperService.WallpaperSwitchedOnMonitor += OnServiceWallpaperSwitchedOnMonitor;
            _store.Changed += OnStoreChanged;

            _ = UpdateConfigPollTimerLocked(pollImmediatelyIfStarted: true);
            shouldPublish = true;
        }

        if (shouldPublish)
            PublishEffectiveProfiles(forceNotify: true);
    }

    public void Stop()
    {
        Timer? timerToDispose;
        lock (_gate)
        {
            if (!_started) return;
            _started = false;

            if (_wallpaperService is not null)
                _wallpaperService.WallpaperSwitchedOnMonitor -= OnServiceWallpaperSwitchedOnMonitor;
            _store.Changed -= OnStoreChanged;

            timerToDispose = _configPollTimer;
            _configPollTimer = null;
            _livePreviewByMonitor.Clear();
            _lastPublishedByMonitor.Clear();
        }

        timerToDispose?.Dispose();
        var empty = new Dictionary<int, WallpaperFxProfile>();
        _host?.UpdateMonitorProfiles(empty);
        _testSink?.Invoke(empty);
    }

    public void SetLowMemoryMode(bool lowMemory)
    {
        lock (_gate)
        {
            if (_disposed || _lowMemory == lowMemory) return;
            _lowMemory = lowMemory;
        }
        _host?.SetLowMemoryMode(lowMemory);
    }

    public string? GetActiveWallpaperKey(int monitorIndex)
    {
        if (monitorIndex < 0) return null;
        lock (_gate)
            return _activeWallpaperByMonitor.TryGetValue(monitorIndex, out var key) ? key : null;
    }

    public WallpaperFxProfile GetSavedProfile(string? wallpaperFileKey) =>
        _store.GetProfile(wallpaperFileKey);

    public WallpaperFxProfile GetEffectiveProfile(int monitorIndex)
    {
        if (monitorIndex < 0) return WallpaperFxProfile.CreateDefault();
        lock (_gate)
        {
            if (_livePreviewByMonitor.TryGetValue(monitorIndex, out var preview))
                return preview.CloneNormalized();

            if (_activeWallpaperByMonitor.TryGetValue(monitorIndex, out var activeKey))
                return _store.GetProfile(activeKey);
        }
        return WallpaperFxProfile.CreateDefault();
    }

    /// <summary>
    /// Updates the live desktop overlay immediately while dragging sliders in Studio V2
    /// without persisting to disk until <see cref="SaveAndApply"/> is called.
    /// </summary>
    public void SetLivePreview(int monitorIndex, WallpaperFxProfile? profile)
    {
        if (monitorIndex < 0) return;

        bool publishNeeded = false;
        Timer? timerToDispose = null;
        lock (_gate)
        {
            if (_disposed) return;
            if (profile is null)
            {
                publishNeeded = _livePreviewByMonitor.Remove(monitorIndex);
            }
            else
            {
                var clean = profile.CloneNormalized();
                if (!_livePreviewByMonitor.TryGetValue(monitorIndex, out var existing) || !clean.Equals(existing))
                {
                    _livePreviewByMonitor[monitorIndex] = clean;
                    publishNeeded = true;
                }
            }
            timerToDispose = UpdateConfigPollTimerLocked(pollImmediatelyIfStarted: false);
        }

        timerToDispose?.Dispose();
        if (publishNeeded)
            PublishEffectiveProfiles();
    }

    /// <summary>
    /// Clears any transient live preview on <paramref name="monitorIndex"/> and reverts to its saved profile.
    /// </summary>
    public void ClearLivePreview(int monitorIndex)
    {
        if (monitorIndex < 0) return;

        bool removed;
        Timer? timerToDispose;
        lock (_gate)
        {
            if (_disposed) return;
            removed = _livePreviewByMonitor.Remove(monitorIndex);
            timerToDispose = UpdateConfigPollTimerLocked(pollImmediatelyIfStarted: false);
        }

        timerToDispose?.Dispose();
        if (removed)
            PublishEffectiveProfiles();
    }

    public void ClearAllLivePreviews()
    {
        bool hadAny;
        Timer? timerToDispose;
        lock (_gate)
        {
            if (_disposed) return;
            hadAny = _livePreviewByMonitor.Count > 0;
            _livePreviewByMonitor.Clear();
            timerToDispose = UpdateConfigPollTimerLocked(pollImmediatelyIfStarted: false);
        }

        timerToDispose?.Dispose();
        if (hadAny)
            PublishEffectiveProfiles();
    }

    /// <summary>
    /// Persists <paramref name="profile"/> for <paramref name="wallpaperFileKey"/>, optionally clears transient preview
    /// on <paramref name="monitorIndex"/>, and refreshes active monitors displaying that wallpaper.
    /// </summary>
    public void SaveAndApply(string wallpaperFileKey, int monitorIndex, WallpaperFxProfile profile, bool clearLivePreview = true)
    {
        if (_disposed) return;
        string key = WallpaperFxStore.NormalizeWallpaperKey(wallpaperFileKey);
        if (key.Length == 0) return;

        _store.SetProfile(key, profile);

        Timer? timerToDispose;
        lock (_gate)
        {
            if (monitorIndex >= 0)
            {
                if (clearLivePreview)
                    _livePreviewByMonitor.Remove(monitorIndex);
                if (!_activeWallpaperByMonitor.ContainsKey(monitorIndex))
                    _activeWallpaperByMonitor[monitorIndex] = key;
            }
            timerToDispose = UpdateConfigPollTimerLocked(pollImmediatelyIfStarted: true);
        }

        timerToDispose?.Dispose();
        PublishEffectiveProfiles(forceNotify: true);
    }

    /// <summary>
    /// Batch-applies <paramref name="profile"/> across all normalized keys in one atomic store write
    /// and immediately refreshes any currently active monitors.
    /// </summary>
    public int BatchApplyAndRefresh(IEnumerable<string> wallpaperFileKeys, WallpaperFxProfile? profile)
    {
        if (_disposed) return 0;
        int updated = _store.ApplyToKeys(wallpaperFileKeys, profile);
        Timer? timerToDispose;
        lock (_gate)
            timerToDispose = UpdateConfigPollTimerLocked(pollImmediatelyIfStarted: true);
        timerToDispose?.Dispose();
        if (updated > 0)
            PublishEffectiveProfiles(forceNotify: true);
        return updated;
    }

    public void NotifyWallpaperSwitched(string projectJsonOrFilePath, int monitorIndex = -1)
    {
        if (_disposed || string.IsNullOrWhiteSpace(projectJsonOrFilePath)) return;
        string normalized = WallpaperFxStore.NormalizeWallpaperKey(projectJsonOrFilePath);
        if (normalized.Length == 0) return;

        bool changed = false;
        lock (_gate)
        {
            if (monitorIndex >= 0)
            {
                if (!_activeWallpaperByMonitor.TryGetValue(monitorIndex, out var prev)
                    || !StringComparer.OrdinalIgnoreCase.Equals(prev, normalized))
                {
                    _activeWallpaperByMonitor[monitorIndex] = normalized;
                    changed = true;
                }
            }
            else
            {
                if (_activeWallpaperByMonitor.Count == 0)
                {
                    _activeWallpaperByMonitor[0] = normalized;
                    changed = true;
                }
                else
                {
                    // Update Monitor0 (and refresh from WE config.json next tick for multi-monitor)
                    if (!_activeWallpaperByMonitor.TryGetValue(0, out var prev)
                        || !StringComparer.OrdinalIgnoreCase.Equals(prev, normalized))
                    {
                        _activeWallpaperByMonitor[0] = normalized;
                        changed = true;
                    }
                }
            }

            // Force next config poll to reconcile exact per-monitor assignments from WE
            _lastConfigWriteTicks = 0;
            _lastConfigLength = 0;
        }

        if (changed)
            PublishEffectiveProfiles();
    }

    /// <summary>
    /// Updates active monitor wallpaper keys directly (useful for explicit sync and deterministic unit testing).
    /// </summary>
    internal void ApplyActiveMonitorWallpapers(IReadOnlyDictionary<int, string> activeByMonitor)
    {
        bool changed = false;
        lock (_gate)
        {
            if (_disposed) return;

            if (_activeWallpaperByMonitor.Count != activeByMonitor.Count)
            {
                changed = true;
            }
            else
            {
                foreach (var (idx, key) in activeByMonitor)
                {
                    string norm = WallpaperFxStore.NormalizeWallpaperKey(key);
                    if (!_activeWallpaperByMonitor.TryGetValue(idx, out var existing)
                        || !StringComparer.OrdinalIgnoreCase.Equals(existing, norm))
                    {
                        changed = true;
                        break;
                    }
                }
            }

            if (changed)
            {
                _activeWallpaperByMonitor.Clear();
                foreach (var (idx, key) in activeByMonitor)
                {
                    if (idx < 0) continue;
                    string norm = WallpaperFxStore.NormalizeWallpaperKey(key);
                    if (norm.Length > 0)
                        _activeWallpaperByMonitor[idx] = norm;
                }
            }
        }

        if (changed)
            PublishEffectiveProfiles();
    }

    public void RefreshFromDesktopConfig() => PollEngineConfigSafe();

    /// <summary>
    /// Reloads persisted profiles from disk (e.g. after Data Vault restore/merge),
    /// reconciles the lazy config poll timer, and force-refreshes active desktop overlays.
    /// </summary>
    public void ReloadStoreAndRefresh()
    {
        if (_disposed) return;
        _store.ReloadFromDisk();

        Timer? timerToDispose;
        bool shouldPollNow;
        lock (_gate)
        {
            if (_disposed) return;
            _lastConfigWriteTicks = 0;
            _lastConfigLength = 0;
            timerToDispose = UpdateConfigPollTimerLocked(pollImmediatelyIfStarted: false);
            shouldPollNow = _started && (_store.Count > 0 || _livePreviewByMonitor.Count > 0);
        }

        timerToDispose?.Dispose();
        if (shouldPollNow)
            PollEngineConfigSafe();
        PublishEffectiveProfiles(forceNotify: true);
    }

    public void Dispose()
    {
        if (_disposed) return;
        Stop();
        lock (_gate)
            _disposed = true;
        _host?.Dispose();
    }

    private void OnServiceWallpaperSwitchedOnMonitor(string projectJsonPath, int monitorIndex) =>
        NotifyWallpaperSwitched(projectJsonPath, monitorIndex);

    private void OnStoreChanged(object? sender, EventArgs e)
    {
        Timer? timerToDispose;
        lock (_gate)
        {
            if (_disposed) return;
            timerToDispose = UpdateConfigPollTimerLocked(pollImmediatelyIfStarted: true);
        }
        timerToDispose?.Dispose();
    }

    private Timer? UpdateConfigPollTimerLocked(bool pollImmediatelyIfStarted)
    {
        bool shouldPoll = _started
            && !_disposed
            && _wallpaperService is not null
            && (_store.Count > 0 || _livePreviewByMonitor.Count > 0);

        if (shouldPoll)
        {
            if (_configPollTimer is null)
            {
                _configPollTimer = new Timer(
                    _ => PollEngineConfigSafe(),
                    null,
                    pollImmediatelyIfStarted ? 0 : ConfigPollIntervalMs,
                    ConfigPollIntervalMs);
            }
            return null;
        }

        Timer? existing = _configPollTimer;
        _configPollTimer = null;
        return existing;
    }

    private void PollEngineConfigSafe()
    {
        if (_disposed || _wallpaperService is null) return;
        try
        {
            string? cfgPath = _cachedEngineConfigPath;
            if (string.IsNullOrWhiteSpace(cfgPath) || !File.Exists(cfgPath))
            {
                cfgPath = _wallpaperService.GetWallpaperEngineConfigPath();
                _cachedEngineConfigPath = cfgPath;
            }
            if (string.IsNullOrWhiteSpace(cfgPath)) return;

            var stamp = DesktopWallpaperResolver.ReadFileStamp(cfgPath);
            if (!stamp.Exists) return;

            lock (_gate)
            {
                if (stamp.WriteTicks == _lastConfigWriteTicks && stamp.Length == _lastConfigLength)
                    return;
                _lastConfigWriteTicks = stamp.WriteTicks;
                _lastConfigLength = stamp.Length;
            }

            if (stamp.Length > MaxEngineConfigBytes) return;

            var parsed = ReadSelectedWallpapersByMonitor(cfgPath);
            if (parsed.Count > 0)
                ApplyActiveMonitorWallpapers(parsed);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine($"WallpaperFxCoordinator config poll skipped: {ex.Message}");
        }
    }

    internal static Dictionary<int, string> ReadSelectedWallpapersByMonitor(string configPath)
    {
        var result = new Dictionary<int, string>();
        if (string.IsNullOrWhiteSpace(configPath) || !File.Exists(configPath))
            return result;

        try
        {
            using var fs = new FileStream(configPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length == 0 || fs.Length > MaxEngineConfigBytes) return result;
            using var doc = JsonDocument.Parse(fs);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return result;

            // Find current user section or first user profile object containing "general.wallpaperconfig.selectedwallpapers"
            if (TryReadProfileSelectedWallpapers(root, Environment.UserName, result) && result.Count > 0)
                return result;

            foreach (var prop in root.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Object
                    && TryExtractSelectedWallpapers(prop.Value, result)
                    && result.Count > 0)
                {
                    return result;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Debug.WriteLine($"ReadSelectedWallpapersByMonitor skipped: {ex.Message}");
        }

        return result;
    }

    private static bool TryReadProfileSelectedWallpapers(JsonElement root, string userName, Dictionary<int, string> target)
    {
        foreach (var prop in root.EnumerateObject())
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(prop.Name, userName) && prop.Value.ValueKind == JsonValueKind.Object)
                return TryExtractSelectedWallpapers(prop.Value, target);
        }
        return false;
    }

    private static bool TryExtractSelectedWallpapers(JsonElement profileObj, Dictionary<int, string> target)
    {
        if (!profileObj.TryGetProperty("general", out var general) || general.ValueKind != JsonValueKind.Object)
            return false;
        if (!general.TryGetProperty("wallpaperconfig", out var wpCfg) || wpCfg.ValueKind != JsonValueKind.Object)
            return false;
        if (!wpCfg.TryGetProperty("selectedwallpapers", out var selected) || selected.ValueKind != JsonValueKind.Object)
            return false;

        foreach (var mon in selected.EnumerateObject())
        {
            if (!TryParseMonitorIndex(mon.Name, out int monIdx)) continue;
            if (mon.Value.ValueKind != JsonValueKind.Object) continue;
            if (mon.Value.TryGetProperty("file", out var fileEl) && fileEl.ValueKind == JsonValueKind.String)
            {
                string? rawFile = fileEl.GetString();
                if (!string.IsNullOrWhiteSpace(rawFile))
                    target[monIdx] = WallpaperFxStore.NormalizeWallpaperKey(rawFile);
            }
        }
        return target.Count > 0;
    }

    internal static bool TryParseMonitorIndex(string? monitorKey, out int monitorIndex)
    {
        monitorIndex = -1;
        if (string.IsNullOrWhiteSpace(monitorKey)) return false;
        ReadOnlySpan<char> span = monitorKey.AsSpan().Trim();
        if (span.StartsWith("Monitor", StringComparison.OrdinalIgnoreCase))
            span = span["Monitor".Length..];
        return int.TryParse(span, NumberStyles.Integer, CultureInfo.InvariantCulture, out monitorIndex) && monitorIndex >= 0;
    }

    private void PublishEffectiveProfiles(bool forceNotify = false)
    {
        Dictionary<int, WallpaperFxProfile> effective;
        bool changed;

        lock (_gate)
        {
            if (_disposed || !_started) return;

            effective = new Dictionary<int, WallpaperFxProfile>();
            var monitorIndices = new HashSet<int>();
            foreach (int m in _activeWallpaperByMonitor.Keys) monitorIndices.Add(m);
            foreach (int m in _livePreviewByMonitor.Keys) monitorIndices.Add(m);

            foreach (int monIdx in monitorIndices)
            {
                WallpaperFxProfile profile;
                if (_livePreviewByMonitor.TryGetValue(monIdx, out var preview))
                    profile = preview.CloneNormalized();
                else if (_activeWallpaperByMonitor.TryGetValue(monIdx, out var activeKey))
                    profile = _store.GetProfile(activeKey);
                else
                    continue;

                if (profile.IsActive)
                    effective[monIdx] = profile;
            }

            changed = forceNotify || !ProfileMapsEqual(_lastPublishedByMonitor, effective);
            if (changed)
            {
                _lastPublishedByMonitor.Clear();
                foreach (var (k, v) in effective)
                    _lastPublishedByMonitor[k] = v;
            }
        }

        if (!changed) return;

        _host?.UpdateMonitorProfiles(effective);
        _testSink?.Invoke(effective);
        EffectiveProfilesChanged?.Invoke(this, EventArgs.Empty);
    }

    private static bool ProfileMapsEqual(
        Dictionary<int, WallpaperFxProfile> a,
        Dictionary<int, WallpaperFxProfile> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var (k, v) in a)
        {
            if (!b.TryGetValue(k, out var other) || !v.Equals(other))
                return false;
        }
        return true;
    }
}
