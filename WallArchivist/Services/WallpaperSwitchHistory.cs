using System;
using System.Collections.Generic;

namespace WallArchivist.Services;

public readonly record struct WallpaperSwitchEntry(
    string ProjectJsonPath,
    int MonitorIndex,
    string DisplayName);

/// <summary>
/// Bounded thread-safe history stack (depth 20) tracking applied wallpapers so users can step back
/// to the previous wallpaper via Ctrl+Shift+B, toast action, Random SplitButton, or system tray.
/// </summary>
public sealed class WallpaperSwitchHistory
{
    public const int MaxDepth = 20;

    private readonly object _gate = new();
    private readonly LinkedList<WallpaperSwitchEntry> _backStack = new();
    private WallpaperSwitchEntry? _current;
    private string? _pendingReplayPath;
    private WallpaperSwitchEntry? _pendingReplayEntry;
    private WallpaperSwitchEntry? _pendingReplayPreviousCurrent;

    public int BackCount
    {
        get
        {
            lock (_gate) return _backStack.Count;
        }
    }

    public WallpaperSwitchEntry? Current
    {
        get
        {
            lock (_gate) return _current;
        }
    }

    public void SeedCurrentIfEmpty(string? projectJsonPath, int monitorIndex, string? displayName)
    {
        string path = (projectJsonPath ?? "").Trim();
        if (path.Length == 0) return;
        lock (_gate)
        {
            if (_current is null)
                _current = new WallpaperSwitchEntry(path, monitorIndex, NormalizeName(displayName, path));
        }
    }

    public void RecordSwitch(string? projectJsonPath, int monitorIndex, string? displayName)
    {
        string path = (projectJsonPath ?? "").Trim();
        if (path.Length == 0) return;
        string name = NormalizeName(displayName, path);

        lock (_gate)
        {
            if (_pendingReplayPath is not null
                && string.Equals(_pendingReplayPath, path, StringComparison.OrdinalIgnoreCase))
            {
                _pendingReplayPath = null;
                _pendingReplayEntry = null;
                _pendingReplayPreviousCurrent = null;
                _current = new WallpaperSwitchEntry(path, monitorIndex, name);
                return;
            }
            _pendingReplayPath = null;
            _pendingReplayEntry = null;
            _pendingReplayPreviousCurrent = null;

            if (_current is { } prev)
            {
                if (string.Equals(prev.ProjectJsonPath, path, StringComparison.OrdinalIgnoreCase))
                {
                    _current = new WallpaperSwitchEntry(path, monitorIndex, name);
                    return;
                }

                // Avoid pushing adjacent duplicate of top entry
                if (_backStack.Last is null
                    || !string.Equals(_backStack.Last.Value.ProjectJsonPath, prev.ProjectJsonPath, StringComparison.OrdinalIgnoreCase))
                {
                    _backStack.AddLast(prev);
                    while (_backStack.Count > MaxDepth)
                        _backStack.RemoveFirst();
                }
            }

            _current = new WallpaperSwitchEntry(path, monitorIndex, name);
        }
    }

    public WallpaperSwitchEntry? PeekPrevious(Func<string, bool> isAllowedAndExists)
    {
        ArgumentNullException.ThrowIfNull(isAllowedAndExists);
        lock (_gate)
        {
            for (var node = _backStack.Last; node is not null; node = node.Previous)
            {
                if (isAllowedAndExists(node.Value.ProjectJsonPath))
                    return node.Value;
            }
            return null;
        }
    }

    public bool TryPopPrevious(
        Func<string, bool> isAllowedAndExists,
        out WallpaperSwitchEntry target,
        out bool skippedDisallowed)
    {
        ArgumentNullException.ThrowIfNull(isAllowedAndExists);
        skippedDisallowed = false;
        lock (_gate)
        {
            while (_backStack.Last is { } node)
            {
                var candidate = node.Value;
                _backStack.RemoveLast();
                if (!isAllowedAndExists(candidate.ProjectJsonPath))
                {
                    skippedDisallowed = true;
                    continue;
                }

                _pendingReplayPreviousCurrent = _current;
                _pendingReplayEntry = candidate;
                _pendingReplayPath = candidate.ProjectJsonPath;
                _current = candidate;
                target = candidate;
                return true;
            }

            target = default;
            return false;
        }
    }

    public void CancelPendingReplay(string? projectJsonPath = null, bool restoreEntry = true)
    {
        lock (_gate)
        {
            if (_pendingReplayPath is null) return;
            if (!string.IsNullOrWhiteSpace(projectJsonPath)
                && !string.Equals(_pendingReplayPath, projectJsonPath.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (restoreEntry && _pendingReplayEntry is { } failedTarget)
            {
                if (_backStack.Last is null
                    || !string.Equals(_backStack.Last.Value.ProjectJsonPath, failedTarget.ProjectJsonPath, StringComparison.OrdinalIgnoreCase))
                {
                    _backStack.AddLast(failedTarget);
                    while (_backStack.Count > MaxDepth)
                        _backStack.RemoveFirst();
                }
                _current = _pendingReplayPreviousCurrent;
            }

            _pendingReplayPath = null;
            _pendingReplayEntry = null;
            _pendingReplayPreviousCurrent = null;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _backStack.Clear();
            _current = null;
            _pendingReplayPath = null;
            _pendingReplayEntry = null;
            _pendingReplayPreviousCurrent = null;
        }
    }

    private static string NormalizeName(string? displayName, string path)
    {
        if (!string.IsNullOrWhiteSpace(displayName)) return displayName.Trim();
        return System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path) ?? path);
    }

    /// <summary>
    /// Filters wallpaper candidates for Public Mode (Everyone / Safe only) and optional General Scenery mode,
    /// ensuring timed playlists, slideshows, and Random Pick Deck never surface non-Safe entries while locked.
    /// </summary>
    internal static WallpaperInfo[] FilterAllowedWallpapers(
        IReadOnlyList<WallpaperInfo> source,
        bool publicSafeOnly,
        Func<WallpaperInfo, bool>? sceneryPredicate = null)
    {
        if (source is null || source.Count == 0) return [];
        if (!publicSafeOnly && sceneryPredicate is null)
            return source is WallpaperInfo[] arr ? arr : [.. source];

        var filtered = new List<WallpaperInfo>(source.Count);
        for (int i = 0; i < source.Count; i++)
        {
            var wp = source[i];
            if (wp is null) continue;
            if (sceneryPredicate is not null)
            {
                if (!sceneryPredicate(wp)) continue;
            }
            else if (publicSafeOnly && wp.EffectiveArchiveRating != ArchiveRating.Safe)
            {
                continue;
            }
            filtered.Add(wp);
        }
        return filtered.ToArray();
    }
}
