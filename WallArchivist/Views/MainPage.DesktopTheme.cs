using System.IO;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private static string ThemesDirectory => DesktopThemePaths.ThemesDirectory;
    private static string DesktopImage => DesktopThemePaths.DefaultOverrideImagePath;
    private static string DesktopAnchor => DesktopThemePaths.AnchorPath(LocalDataPaths.ProfileDirectory);

    private readonly List<FileSystemWatcher> _desktopWatchers = [];
    private readonly DispatcherTimer _desktopDelay = new();
    private readonly DispatcherTimer _desktopHeartbeat = new() { Interval = TimeSpan.FromSeconds(3) };
    private WallpaperEnginePlaylists? _engineSettings;
    private IWallpaperService? _engine;
    private DesktopFileStamp _seenOverride;
    private DesktopFileStamp _knownStaleOverride;
    private DesktopFileStamp _seenConfig;
    private long _seenThemesDirTicks;
    private string? _seenSelection;
    private string? _appliedSourceDir;
    private string? _hintedProjectPath;
    private string[] _activeFiles = [];
    private int _desktopRevision;
    private int _desktopEnqueuePending;
    private bool _following, _readingDesktop, _configuringDesktop, _forceDesktop, _needsOverride;
    private bool _pendingOverrideUpgrade, _adoptInitialSelection, _windowHooked, _desktopUnloadHooked, _desktopActive = true;

    private readonly SemaphoreSlim _cacheWriteGate = new(1, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _inflightCacheKeys = new(StringComparer.OrdinalIgnoreCase);

    private WallpaperThemeOverrideStore ThemeOverrides =>
        (WallpaperThemeOverrideStore)App.Current.Services.GetService(typeof(WallpaperThemeOverrideStore))!;
    private WallpaperThemeCacheStore ThemeCache =>
        (WallpaperThemeCacheStore)App.Current.Services.GetService(typeof(WallpaperThemeCacheStore))!;
    private WallpaperUsageTracker? UsageTracker =>
        App.Current.Services.GetService(typeof(WallpaperUsageTracker)) as WallpaperUsageTracker;

    private string? ResolveWallpaperDisplayTitle(string? wallpaperKey)
    {
        if (string.IsNullOrWhiteSpace(wallpaperKey) || ViewModel is null) return null;
        if (wallpaperKey.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase))
        {
            string wid = wallpaperKey["workshop:".Length..];
            foreach (var wp in ViewModel.WallpaperSetLibrary)
            {
                if (string.Equals(wp.WorkshopId, wid, StringComparison.Ordinal))
                    return wp.DisplayName;
            }
            return null;
        }
        foreach (var wp in ViewModel.WallpaperSetLibrary)
        {
            if (wp.WorkshopId is null && string.Equals(WallpaperThemeKey.FromPath(wp.ProjectJsonPath), wallpaperKey, StringComparison.OrdinalIgnoreCase))
                return wp.DisplayName;
        }
        return null;
    }

    private void QueueThemeCacheWrite(
        string wallpaperKey,
        string wallpaperType,
        string? sourceFilePath,
        string? encodeFromFilePath,
        byte[]? encodeFromBytes,
        ThemePalette palette,
        ThemeFraming framing,
        int width,
        int height,
        double aspect,
        int limitMb,
        int? videoFramePercent = null,
        string? displayTitle = null,
        ThemeArtwork? targetArtwork = null,
        bool sourceAlreadyBoundedJpeg = false)
    {
        if (!CanTouchUi || !_inflightCacheKeys.TryAdd(wallpaperKey, 0)) return;
        var cache = ThemeCache;
        string normType = WallpaperThemeCacheStore.NormalizeType(wallpaperType);
        _ = Task.Run(async () =>
        {
            string? tempFile = null;
            bool gateHeld = false;
            try
            {
                await _cacheWriteGate.WaitAsync().ConfigureAwait(false);
                gateHeld = true;
                if (normType == "image")
                {
                    if (!string.IsNullOrWhiteSpace(sourceFilePath))
                        cache.PutImageMetadata(wallpaperKey, sourceFilePath, width, height, aspect, palette, framing, displayTitle);
                    return;
                }

                tempFile = cache.CreateTempFilePath();
                (int outW, int outH) dims;
                if (encodeFromBytes is { Length: > 0 } && sourceAlreadyBoundedJpeg && width > 0 && height > 0)
                {
                    await File.WriteAllBytesAsync(tempFile, encodeFromBytes).ConfigureAwait(false);
                    dims = (width, height);
                }
                else if (encodeFromBytes is { Length: > 0 })
                    dims = await ThemeArtwork.EncodeCacheJpegFromBytesAsync(encodeFromBytes, tempFile).ConfigureAwait(false);
                else if (!string.IsNullOrWhiteSpace(encodeFromFilePath))
                    dims = await ThemeArtwork.EncodeCacheJpegFromFileAsync(encodeFromFilePath, tempFile).ConfigureAwait(false);
                else
                {
                    try { File.Delete(tempFile); } catch { }
                    return;
                }

                double outAspect = dims.outH > 0 ? (double)dims.outW / dims.outH : aspect;
                var cachedEntry = cache.PutImageFromTempFile(wallpaperKey, normType, tempFile, dims.outW, dims.outH, outAspect,
                    palette, framing, limitMb, sourceFilePath, videoFramePercent, displayTitle);
                tempFile = null;
                if (cachedEntry is not null && cache.ResolveImagePath(cachedEntry) is { Length: > 0 } cachedImgPath)
                {
                    targetArtwork?.AttachCachedSourcePath(cachedImgPath);
                    FollowedWallpaperSnapshotStore.UpdateCachedImagePath(
                        LocalDataPaths.ProfileDirectory, wallpaperKey, cachedImgPath,
                        dims.outW, dims.outH, outAspect);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Theme cache write skipped for {wallpaperKey}: {ex.Message}");
                if (tempFile is not null)
                {
                    try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
                }
            }
            finally
            {
                if (gateHeld) _cacheWriteGate.Release();
                _inflightCacheKeys.TryRemove(wallpaperKey, out _);
            }
        });
    }

    private static DesktopFileStamp ReadCurrentOverride() =>
        DesktopWallpaperResolver.ReadLatestOverrideStamp(ThemesDirectory, DesktopImage);

    private static void RememberManualTheme(long overrideTicks, string? selectionSignature)
    {
        // Remember the desktop state when the user explicitly chose a manual theme.
        // Auto-followed frames stay in memory only so playlists never accumulate PNGs on disk.
        try
        {
            FollowedWallpaperSnapshotStore.Delete(LocalDataPaths.ProfileDirectory);
            var anchor = new ManualThemeAnchor(overrideTicks, selectionSignature);
            ClassificationStore.WriteAtomic(DesktopAnchor, anchor.Format());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine(e);
        }
    }

    private static void ClearManualAnchor()
    {
        try
        {
            if (File.Exists(DesktopAnchor)) File.Delete(DesktopAnchor);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine(e);
        }
    }

    private static (long OverrideTicks, string? SelectionSignature) ReadManualAnchor()
    {
        var anchor = ManualThemeAnchor.Read(DesktopAnchor);
        return (anchor.OverrideTicks, anchor.SelectionSignature);
    }

    private void StartFollowingWallpaper()
    {
        if (_following || !ThemeService.Active.Current.FollowWallpaper) return;
        _engineSettings = null;
        _following = true;
        _desktopDelay.Tick += DesktopDelay_Tick;
        _desktopHeartbeat.Tick += DesktopHeartbeat_Tick;
        if (!_windowHooked)
        {
            App.Current.MainWindow.Activated += MainWindow_DesktopFollowActivated;
            _windowHooked = true;
        }
        if (!_desktopUnloadHooked)
        {
            Unloaded += MainPage_DesktopFollowUnloaded;
            _desktopUnloadHooked = true;
        }
        _engine = App.Current.Services.GetService(typeof(IWallpaperService)) as IWallpaperService;
        if (_engine is not null) _engine.WallpaperSwitched += WallpaperSwitched;
        try
        {
            _engineSettings = new WallpaperEnginePlaylists(_engine?.GetWallpaperEnginePath());
            WatchDirectory(Path.GetDirectoryName(_engineSettings.ConfigPath)!, "config.json*");
            WatchDirectory(ThemesDirectory, "WallpaperEngineOverride*.jpg");

            var currentOverride = ReadCurrentOverride();
            var themes = ThemeService.Active;
            bool hydratedFromSnapshot = themes.StartupFollowState == StartupFollowKind.UseSnapshot
                && themes.StartupFollowDecision is not null;
            bool pendingSuppress = themes.SuppressFollowArtwork;

            if (hydratedFromSnapshot && themes.StartupFollowDecision is { } snap)
            {
                _seenOverride = snap.MatchedOverride.Exists ? snap.MatchedOverride : currentOverride;
                _knownStaleOverride = snap.NeedsOverrideUpgrade ? _seenOverride : default;
                _pendingOverrideUpgrade = snap.NeedsOverrideUpgrade;
                _seenSelection = snap.SelectionSignature;
                _seenConfig = DesktopWallpaperResolver.ReadFileStamp(_engineSettings.ConfigPath);
            }
            else if (pendingSuppress)
            {
                // Cold-start needs a live desktop wallpaper right away without flashing stale art.
                // Preserve any known stale override stamp so we never mistake an old WallpaperEngineOverride.jpg
                // from a previous wallpaper for a fresh frame of the current wallpaper.
                var stale = themes.StartupFollowDecision?.StaleOverride ?? default;
                _seenOverride = stale.Exists ? stale : default;
                _knownStaleOverride = stale.Exists ? stale : default;
                _seenSelection = null;
                _forceDesktop = true;
            }
            else
            {
                var (savedTicks, savedSelection) = ReadManualAnchor();
                if (savedTicks > 0 || savedSelection is not null)
                {
                    _seenOverride = savedTicks > 0 && savedTicks == currentOverride.WriteTicks
                        ? currentOverride
                        : new DesktopFileStamp(DesktopImage, savedTicks, savedTicks > 0 ? 1 : 0);
                    _seenSelection = savedSelection;
                    // Legacy v0.7.0 anchors stored only override ticks; if the override hasn't moved,
                    // adopt the current config.json selection on first read so manual themes aren't overwritten.
                    _adoptInitialSelection = savedTicks > 0 && savedSelection is null && savedTicks == currentOverride.WriteTicks;
                }
                else if (File.Exists(Path.Combine(LocalDataPaths.ProfileDirectory, AppearanceSettings.FileName)))
                {
                    string? currentSel = null;
                    try { currentSel = _engineSettings.DesktopState().Signature; }
                    catch (Exception ex) when (ex is not OutOfMemoryException) { System.Diagnostics.Debug.WriteLine(ex); }
                    _seenOverride = currentOverride;
                    _seenSelection = currentSel;
                    RememberManualTheme(currentOverride.WriteTicks, currentSel);
                }
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(e);
        }
        if (_desktopActive) _desktopHeartbeat.Start();
        QueueDesktopRead(ThemeService.Active.SuppressFollowArtwork ? 0 : 180);
    }

    internal void StopFollowingWallpaper()
    {
        _following = false;
        ++_desktopRevision;
        Interlocked.Exchange(ref _desktopEnqueuePending, 0);
        _desktopDelay.Stop();
        _desktopDelay.Tick -= DesktopDelay_Tick;
        _desktopHeartbeat.Stop();
        _desktopHeartbeat.Tick -= DesktopHeartbeat_Tick;
        if (_windowHooked)
        {
            try { App.Current.MainWindow.Activated -= MainWindow_DesktopFollowActivated; }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ObjectDisposedException) { }
            _windowHooked = false;
        }
        if (_desktopUnloadHooked)
        {
            Unloaded -= MainPage_DesktopFollowUnloaded;
            _desktopUnloadHooked = false;
        }
        if (_engine is not null) _engine.WallpaperSwitched -= WallpaperSwitched;
        foreach (var watcher in _desktopWatchers) watcher.Dispose();
        _desktopWatchers.Clear();
        _seenSelection = null;
        _appliedSourceDir = null;
        _hintedProjectPath = null;
        _activeFiles = [];
        _seenConfig = default;
        _knownStaleOverride = default;
        _seenThemesDirTicks = 0;
        _pendingOverrideUpgrade = false;
        _adoptInitialSelection = false;
        _forceDesktop = false;
        FollowNotice.IsOpen = false;
    }

    internal void SetDesktopFollowActive(bool active)
    {
        _desktopActive = active;
        if (!_following) return;
        if (active)
        {
            if (!_desktopHeartbeat.IsEnabled) _desktopHeartbeat.Start();
            CheckDesktopChangesLightweight();
        }
        else
        {
            _desktopHeartbeat.Stop();
        }
    }

    private void MainWindow_DesktopFollowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (!_following || args.WindowActivationState == WindowActivationState.Deactivated) return;
        CheckDesktopChangesLightweight();
    }

    private void MainPage_DesktopFollowUnloaded(object sender, RoutedEventArgs e) => StopFollowingWallpaper();

    private void DesktopHeartbeat_Tick(object? sender, object e) => CheckDesktopChangesLightweight();

    // Super-lightweight stat-only guard (avoids directory enumeration on idle ticks; only enumerates
    // wildcard override files if ThemesDirectory itself was modified) so missed watcher events never stick.
    private void CheckDesktopChangesLightweight()
    {
        if (!_following || _readingDesktop || _editingAppearance || _configuringDesktop || _desktopDelay.IsEnabled)
            return;
        long dirTicks = 0;
        try { dirTicks = Directory.GetLastWriteTimeUtc(ThemesDirectory).Ticks; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var latestOverride = dirTicks != _seenThemesDirTicks
            ? ReadCurrentOverride()
            : DesktopWallpaperResolver.ReadFileStamp(_seenOverride.Exists ? _seenOverride.Path : DesktopImage);
        var latestConfig = _engineSettings is not null
            ? DesktopWallpaperResolver.ReadFileStamp(_engineSettings.ConfigPath)
            : default;
        bool overrideMoved = latestOverride.Exists &&
            (latestOverride.WriteTicks != _seenOverride.WriteTicks || latestOverride.Length != _seenOverride.Length);
        bool configMoved = latestConfig.Exists &&
            (latestConfig.WriteTicks != _seenConfig.WriteTicks || latestConfig.Length != _seenConfig.Length);
        if (overrideMoved || configMoved || _hintedProjectPath is not null)
            QueueDesktopRead(80);
        else
            _seenThemesDirTicks = dirTicks;
    }

    private void WatchDirectory(string directory, string filter)
    {
        if (!Directory.Exists(directory)) return;
        var queue = DispatcherQueue;
        var watcher = new FileSystemWatcher(directory, filter)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime
        };
        watcher.Changed += Changed;
        watcher.Created += Changed;
        watcher.Renamed += Changed;
        watcher.Error += (_, args) =>
        {
            System.Diagnostics.Debug.WriteLine($"Desktop watcher error ({directory}\\{filter}): {args.GetException()?.Message}");
            CoalescedSchedule(400);
        };
        _desktopWatchers.Add(watcher);
        watcher.EnableRaisingEvents = true;

        void Changed(object sender, FileSystemEventArgs args) => CoalescedSchedule(140);

        void CoalescedSchedule(int delayMs)
        {
            if (Interlocked.Exchange(ref _desktopEnqueuePending, 1) != 0) return;
            if (!queue.TryEnqueue(() =>
            {
                Interlocked.Exchange(ref _desktopEnqueuePending, 0);
                if (!CanTouchUi || !_following) return;
                QueueDesktopRead(delayMs);
            }))
            {
                Interlocked.Exchange(ref _desktopEnqueuePending, 0);
            }
        }
    }

    private void WallpaperSwitched(string projectJsonPath) => DispatcherQueue.TryEnqueue(() =>
    {
        if (!CanTouchUi || !_following) return;
        string? switchedDir = Path.GetDirectoryName(projectJsonPath);
        bool sameActive = !string.IsNullOrEmpty(switchedDir) && _activeFiles.Any(file =>
            StringComparer.OrdinalIgnoreCase.Equals(Path.GetDirectoryName(file.Replace('/', Path.DirectorySeparatorChar)), switchedDir));
        var latestOverride = ReadCurrentOverride();
        if (sameActive && !_pendingOverrideUpgrade && latestOverride.Exists &&
            latestOverride.WriteTicks == _seenOverride.WriteTicks && latestOverride.Length == _seenOverride.Length)
            return;
        _hintedProjectPath = projectJsonPath;
        QueueDesktopRead(120);
    });

    private void QueueDesktopRead(int delay)
    {
        if (!_following) return;
        ++_desktopRevision;
        _desktopDelay.Stop();
        if (_editingAppearance || _configuringDesktop) return;
        _desktopDelay.Interval = TimeSpan.FromMilliseconds(delay);
        _desktopDelay.Start();
    }

    private void ResumeWallpaperFollow(bool saved, AppearanceSettings original, bool themeEdited)
    {
        var prefs = ThemeService.Active.Current;
        if (!prefs.FollowWallpaper)
        {
            StopFollowingWallpaper();
            return;
        }
        bool toggledFollowOn = !original.FollowWallpaper;
        bool toggledLowMemory = original.LowMemory != prefs.LowMemory;
        bool manualChoice = saved && themeEdited && !toggledFollowOn;
        bool resume = toggledFollowOn || (toggledLowMemory && !manualChoice);
        if (saved && !resume)
        {
            _hintedProjectPath = null;
            _pendingOverrideUpgrade = false;
            if (themeEdited)
            {
                _seenOverride = ReadCurrentOverride();
                RememberManualTheme(_seenOverride.WriteTicks, _seenSelection);
            }
        }
        if (!_following) StartFollowingWallpaper();
        _forceDesktop |= resume;
        QueueDesktopRead(140);
    }

    private async void DesktopDelay_Tick(object? sender, object e)
    {
        _desktopDelay.Stop();
        if (!_following || _editingAppearance || _configuringDesktop) return;
        if (_readingDesktop) { QueueDesktopRead(220); return; }
        _readingDesktop = true;
        int revision = _desktopRevision;
        bool Valid() => CanTouchUi && _following && !_editingAppearance && !_configuringDesktop && revision == _desktopRevision;
        try
        {
            if (_engineSettings is null)
            {
                ThemeService.Active.ClearPendingFollowArtwork(applyIfChanged: true);
                ShowFollowProblem(UiText.Get("未找到 Wallpaper Engine，请确认它已通过 Steam 安装。"), false);
                return;
            }
            var configStamp = DesktopWallpaperResolver.ReadFileStamp(_engineSettings.ConfigPath);
            var state = await Task.Run(_engineSettings.DesktopState);
            if (!Valid()) return;

            var latestOverride = ReadCurrentOverride();
            string? hintedProject = _hintedProjectPath;

            if (_adoptInitialSelection)
            {
                _adoptInitialSelection = false;
                if (_seenSelection is null && state.Signature is not null)
                    _seenSelection = state.Signature;
            }

            bool selectionChanged = state.Signature is not null &&
                !StringComparer.OrdinalIgnoreCase.Equals(_seenSelection, state.Signature);
            bool hintedSwitch = hintedProject is not null;
            // On a cold forced sync with no prior _seenOverride baseline, an already-present override file
            // is not a live "change" event; DesktopFollowSourcePolicy evaluates its freshness against configStamp.
            bool overrideChanged = latestOverride.Exists
                && !(!_seenOverride.Exists && _forceDesktop)
                && (latestOverride.WriteTicks != _seenOverride.WriteTicks || latestOverride.Length != _seenOverride.Length);

            _activeFiles = state.Files;
            NotifyNowPlayingDesktopSignature(state.Signature, hintedProject);

            // Keep usage tracker synchronized immediately when WE config.json changes externally.
            string? observedFile = hintedProject ?? state.Files.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(observedFile))
            {
                string? observedKey = WallpaperUsageKey.Normalize(observedFile);
                string? observedTitle = ResolveWallpaperDisplayTitle(observedKey);
                UsageTracker?.ObserveExternalDesktopWallpaper(observedFile, observedTitle, "Monitor0");
            }

            // Show the one-click setup hint only when WE's "Override wallpaper image" is off,
            // while still applying immediate local image/video/preview themes below.
            if (!state.Enabled)
                ShowFollowProblem(UiText.Get("需要开启 WE 的「覆盖壁纸图像」。配置将更新 Windows 桌面背景，锁屏不变。"), true);

            // If config.json just caught up to the exact wallpaper already applied from WallpaperSwitched,
            // record the signature without decoding the same preview twice.
            if (selectionChanged && !overrideChanged && !hintedSwitch && !_forceDesktop &&
                _appliedSourceDir is not null && state.Files.Length > 0 &&
                StringComparer.OrdinalIgnoreCase.Equals(
                    Path.GetDirectoryName(state.Files[0].Replace('/', Path.DirectorySeparatorChar)), _appliedSourceDir))
            {
                _seenConfig = configStamp;
                _seenSelection = state.Signature;
                return;
            }

            if (!_forceDesktop && !selectionChanged && !hintedSwitch && !overrideChanged)
            {
                _seenConfig = configStamp;
                ThemeService.Active.ClearPendingFollowArtwork(applyIfChanged: true);
                return;
            }

            // Resolve the active wallpaper source & canonical key first so Layer A (manual overrides)
            // and Layer B (type-aware theme cache) can short-circuit slow WE override / video decoding.
            string? targetFile = hintedProject ?? state.Files.FirstOrDefault();
            var source = await Task.Run(() => DesktopWallpaperResolver.ResolveActiveSource(targetFile));
            if (!Valid()) return;
            string? wallpaperKey = source is not null
                ? WallpaperThemeKey.FromDirectory(source.Directory)
                : WallpaperThemeKey.FromPath(targetFile);
            string resolvedType = WallpaperThemeCacheStore.NormalizeType(source?.WallpaperType);
            if (resolvedType == "other")
            {
                if (source?.DirectImagePath is not null) resolvedType = "image";
                else if (source?.VideoPath is not null) resolvedType = "video";
            }

            var manualOverride = wallpaperKey is not null ? ThemeOverrides.Get(wallpaperKey) : null;
            int videoPercent = manualOverride?.VideoFramePercent ?? 15;
            var themes = ThemeService.Active;
            bool low = themes.Current.LowMemory;
            bool smartFaces = themes.Current.SmartFaceFraming;
            int cacheLimitMb = themes.Current.ThemeCacheLimitMb;
            string? displayTitle = ResolveWallpaperDisplayTitle(wallpaperKey);

            // If a delayed WallpaperEngineOverride*.jpg arrived for the exact wallpaper already applied
            // cleanly from direct image or video/scene cache (and not awaiting an HD upgrade),
            // simply acknowledge the override stamp without clobbering custom video frames or re-decoding.
            if (overrideChanged && !selectionChanged && !hintedSwitch && !_forceDesktop && !_pendingOverrideUpgrade
                && wallpaperKey is not null
                && string.Equals(wallpaperKey, themes.FollowedWallpaperKey, StringComparison.OrdinalIgnoreCase)
                && (resolvedType == "image" || (resolvedType == "video" && manualOverride?.VideoFramePercent is not null)))
            {
                _seenConfig = configStamp;
                _seenOverride = latestOverride;
                return;
            }

            bool useOverride = DesktopFollowSourcePolicy.ShouldUseOverrideImage(
                resolvedType,
                hasDirectImage: source?.DirectImagePath is not null,
                hasVideo: source?.VideoPath is not null,
                hasScenePackage: source?.ScenePackagePath is not null,
                selectionChanged: selectionChanged,
                hintedSwitch: hintedSwitch,
                overrideChanged: overrideChanged,
                forceDesktop: _forceDesktop,
                latestOverride: latestOverride,
                configStamp: configStamp,
                knownStaleOverride: _knownStaleOverride);

            ThemeArtwork? artwork = null;
            ThemePalette? palette = null;
            string? resolvedSourceDir = source?.Directory;
            bool needsUpgrade = false;
            bool allowOverrideUpgrade = false;
            bool cacheHit = false;
            byte[]? encodedBytesForCache = null;

            // 1. Check Layer B cache first whenever switching wallpaper or doing a forced sync,
            //    and even on non-upgrade override ticks if the user pinned a custom video frame percent
            //    or if a scene.pkg wallpaper's override JPEG predates config.json.
            bool overrideOlderThanSceneConfig = source?.ScenePackagePath is not null
                && DesktopFollowSourcePolicy.IsOverrideOlderThanConfig(latestOverride, configStamp);
            bool preferCache = !overrideChanged || overrideOlderThanSceneConfig
                || (resolvedType == "video" && manualOverride?.VideoFramePercent is not null)
                || resolvedType == "image";
            if (preferCache && wallpaperKey is not null
                && ThemeCache.TryGetValid(wallpaperKey, source, resolvedType == "video" ? videoPercent : null,
                    out var cachedEntry, out var cachedImgPath))
            {
                if (low)
                {
                    palette = cachedEntry.Palette;
                    cacheHit = true;
                }
                else
                {
                    string? loadPath = cachedImgPath ?? source?.DirectImagePath ?? cachedEntry.SourceFilePath;
                    if (!string.IsNullOrWhiteSpace(loadPath))
                    {
                        try
                        {
                            artwork = await ThemeArtwork.ImportFromCachedMetadataAsync(
                                loadPath, cachedEntry.Palette, cachedEntry.Framing, cachedEntry.Aspect,
                                cachedEntry.Width, cachedEntry.Height);
                            cacheHit = true;
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            System.Diagnostics.Debug.WriteLine($"Theme cache read fallback for {wallpaperKey}: {ex.Message}");
                        }
                    }
                }

                if (cacheHit)
                {
                    ThemeCache.Touch(wallpaperKey);
                    useOverride = false;
                    needsUpgrade = false;
                }
            }

            if (!cacheHit)
            {
                if (useOverride)
                {
                    if (low) palette = await ThemeArtwork.ReadPaletteAsync(latestOverride.Path, state.MonitorCount);
                    else artwork = await ThemeArtwork.ImportTransientAsync(latestOverride.Path, state.MonitorCount, smartFaces);
                }
                else
                {
                    if (source?.DirectImagePath is { } directImage)
                    {
                        if (low) palette = await ThemeArtwork.ReadPaletteAsync(directImage, monitorCount: 1);
                        else artwork = await ThemeArtwork.ImportTransientAsync(directImage, monitorCount: 1, smartFaceFraming: smartFaces);
                    }
                    else if (source?.VideoPath is { } videoPath)
                    {
                        try
                        {
                            var (vidArt, vidBytes) = await ThemeArtwork.ImportVideoFrameWithBytesAsync(videoPath, percent: videoPercent, smartFaceFraming: smartFaces);
                            encodedBytesForCache = vidBytes;
                            if (low)
                            {
                                palette = vidArt.Palette;
                                vidArt.ClearRailBytes();
                            }
                            else
                            {
                                artwork = vidArt;
                            }
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            System.Diagnostics.Debug.WriteLine($"Direct video frame fallback failed: {ex.Message}");
                        }
                    }
                    else if (source?.ScenePackagePath is { } scenePkgPath)
                    {
                        try
                        {
                            var sceneFrame = await Task.Run(() =>
                                ScenePkgArtworkExtractor.TryExtractPrimaryArtwork(scenePkgPath, maxEdge: 2048));
                            if (!Valid()) return;
                            if (sceneFrame is not null)
                            {
                                if (low)
                                {
                                    palette = ThemeArtwork.ReadPaletteFromBgra(sceneFrame, monitorCount: 1);
                                }
                                else
                                {
                                    var (sceneArt, sceneJpeg) = await ThemeArtwork.ImportTransientBgraAsync(
                                        sceneFrame, monitorCount: 1, smartFaceFraming: smartFaces);
                                    artwork = sceneArt;
                                    encodedBytesForCache = sceneJpeg;
                                }
                                // Scene.pkg extraction is crisp HD artwork and persists cleanly across restarts;
                                // still allow a genuinely NEWER WallpaperEngineOverride.jpg to upgrade it if WE exports one.
                                allowOverrideUpgrade = true;
                            }
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            System.Diagnostics.Debug.WriteLine($"Direct scene.pkg artwork extraction skipped: {ex.Message}");
                        }
                    }

                    if (artwork is null && palette is null && source?.PreviewPath is { } previewPath)
                    {
                        if (low) palette = await ThemeArtwork.ReadPaletteAsync(previewPath, monitorCount: 1);
                        else artwork = await ThemeArtwork.ImportTransientAsync(previewPath, monitorCount: 1, smartFaceFraming: smartFaces);
                        // Scene/web previews (especially 200px GIFs) upgrade seamlessly once WE exports full-res JPEG.
                        needsUpgrade = true;
                        allowOverrideUpgrade = true;
                    }

                    if (artwork is null && palette is null && source?.SchemeColorHex is { } schemeHex)
                    {
                        palette = new ThemePalette(schemeHex, null, IsNeutral: false);
                        needsUpgrade = true;
                        allowOverrideUpgrade = true;
                    }

                    // Final fallback: only use override image when it is NOT proven stale from an earlier wallpaper.
                    bool overrideProvenStale = DesktopFollowSourcePolicy.IsKnownStaleOverride(latestOverride, _knownStaleOverride)
                        || overrideOlderThanSceneConfig
                        || ((selectionChanged || hintedSwitch) && !overrideChanged);
                    if (artwork is null && palette is null && latestOverride.Exists && !overrideProvenStale)
                    {
                        useOverride = true;
                        if (low) palette = await ThemeArtwork.ReadPaletteAsync(latestOverride.Path, state.MonitorCount);
                        else artwork = await ThemeArtwork.ImportTransientAsync(latestOverride.Path, state.MonitorCount, smartFaces);
                    }
                }
            }

            if (!Valid()) return;
            if (artwork is null && palette is null)
            {
                themes.ClearPendingFollowArtwork(applyIfChanged: true);
                return;
            }

            if (artwork is not null && wallpaperKey is not null)
                artwork.SetCacheWallpaperKey(wallpaperKey);

            var resolvedPalette = artwork?.Palette ?? palette;
            var persisted = themes.Persisted;
            ThemeFraming snapshotFraming = artwork?.Framing ?? ThemeFraming.Default;
            if (artwork is not null)
            {
                var next = themes.Current with
                {
                    Scene = SceneTheme.CustomId,
                    ArtworkId = artwork.Id,
                    ArtworkTint = artwork.Tint,
                    ArtworkAccent = artwork.Palette?.AccentHex,
                    ArtworkAspect = artwork.Aspect,
                    FocusX = snapshotFraming.FocusX,
                    FocusY = snapshotFraming.FocusY,
                    Zoom = snapshotFraming.Zoom,
                    RailX = snapshotFraming.RailX,
                    RailY = snapshotFraming.RailY,
                    RailZoom = snapshotFraming.RailZoom,
                    Accent = null,
                    Background = null,
                    Mode = persisted.Mode,
                    Shade = persisted.Shade,
                    Pattern = persisted.Pattern,
                    Texture = persisted.Texture
                };
                if (manualOverride is not null)
                    next = manualOverride.ApplyTo(next, snapshotFraming);
                themes.ApplyFollowResolved(next, artwork, wallpaperKey, resolvedPalette);
            }
            else
            {
                var next = themes.Current with
                {
                    Accent = manualOverride?.Accent,
                    Background = manualOverride?.Background,
                    Mode = manualOverride?.Mode ?? persisted.Mode
                };
                themes.ApplyFollowResolved(next, null, wallpaperKey, resolvedPalette);
            }

            // Persist lightweight snapshot metadata (zero extra pixel bytes) so the next cold start
            // hydrates this exact wallpaper immediately on frame 1 without reverting to an old wallpaper
            // or mistaking a stale WallpaperEngineOverride.jpg for a fresh frame.
            if (resolvedPalette is not null)
            {
                string? snapshotImgPath = artwork?.EffectiveSourcePath ?? artwork?.ResolveCachedImagePath();
                bool imageIsOverride = useOverride && !cacheHit;
                if (imageIsOverride && string.IsNullOrWhiteSpace(snapshotImgPath) && latestOverride.Exists)
                    snapshotImgPath = latestOverride.Path;
                var imgStamp = !string.IsNullOrWhiteSpace(snapshotImgPath)
                    ? DesktopWallpaperResolver.ReadFileStamp(snapshotImgPath)
                    : default;
                var snapshot = new FollowedWallpaperSnapshot
                {
                    WallpaperKey = wallpaperKey,
                    ConfigPath = _engineSettings.ConfigPath,
                    SelectionSignature = state.Signature,
                    OverridePath = latestOverride.Exists ? latestOverride.Path : null,
                    OverrideWriteTicks = latestOverride.WriteTicks,
                    OverrideLength = latestOverride.Length,
                    ImagePath = imgStamp.Exists ? snapshotImgPath : null,
                    ImageWriteTicks = imgStamp.WriteTicks,
                    ImageLength = imgStamp.Length,
                    ImageIsOverride = imageIsOverride,
                    IsProvisionalPreview = needsUpgrade,
                    WallpaperType = resolvedType,
                    VideoFramePercent = resolvedType == "video" ? videoPercent : null,
                    PaletteTintHex = resolvedPalette.TintHex,
                    PaletteAccentHex = resolvedPalette.AccentHex,
                    PaletteIsNeutral = resolvedPalette.IsNeutral,
                    FocusX = snapshotFraming.FocusX,
                    FocusY = snapshotFraming.FocusY,
                    Zoom = snapshotFraming.Zoom,
                    RailX = snapshotFraming.RailX,
                    RailY = snapshotFraming.RailY,
                    RailZoom = snapshotFraming.RailZoom,
                    Aspect = artwork?.Aspect ?? 16d / 9,
                    SourceWidth = artwork?.SourceWidth ?? 0,
                    SourceHeight = artwork?.SourceHeight ?? 0,
                    UpdatedUtc = DateTimeOffset.UtcNow
                };
                ClearManualAnchor();
                FollowedWallpaperSnapshotStore.Save(LocalDataPaths.ProfileDirectory, snapshot);
            }

            // Populate Layer B cache in the background on a fresh high-res miss (never cache blurry previews).
            if (!cacheHit && wallpaperKey is not null && !needsUpgrade && artwork is not null)
            {
                var artPalette = artwork.Palette ?? new ThemePalette(artwork.Tint, null, IsNeutral: false);
                var artFraming = artwork.Framing ?? ThemeFraming.Default;
                if (resolvedType == "image" && source?.DirectImagePath is { } imgSrc)
                {
                    QueueThemeCacheWrite(wallpaperKey, "image", imgSrc, null, null,
                        artPalette, artFraming, artwork.SourceWidth, artwork.SourceHeight, artwork.Aspect,
                        cacheLimitMb, displayTitle: displayTitle);
                }
                else if (resolvedType == "video" && encodedBytesForCache is { Length: > 0 })
                {
                    QueueThemeCacheWrite(wallpaperKey, "video", source?.VideoPath, null, encodedBytesForCache,
                        artPalette, artFraming, artwork.SourceWidth, artwork.SourceHeight, artwork.Aspect,
                        cacheLimitMb, videoFramePercent: videoPercent, displayTitle: displayTitle, targetArtwork: artwork);
                }
                else if (encodedBytesForCache is { Length: > 0 })
                {
                    string? projectFile = source is not null ? Path.Combine(source.Directory, "project.json") : null;
                    QueueThemeCacheWrite(wallpaperKey, resolvedType == "other" ? "scene" : resolvedType,
                        projectFile, null, encodedBytesForCache,
                        artPalette, artFraming, artwork.SourceWidth, artwork.SourceHeight, artwork.Aspect,
                        cacheLimitMb, displayTitle: displayTitle, targetArtwork: artwork, sourceAlreadyBoundedJpeg: true);
                }
                else if (useOverride && latestOverride.Exists)
                {
                    string? projectFile = source is not null ? Path.Combine(source.Directory, "project.json") : null;
                    QueueThemeCacheWrite(wallpaperKey, resolvedType == "other" ? "scene" : resolvedType,
                        projectFile, latestOverride.Path, null,
                        artPalette, artFraming, artwork.SourceWidth, artwork.SourceHeight, artwork.Aspect,
                        cacheLimitMb, videoFramePercent: resolvedType == "video" ? videoPercent : null, displayTitle: displayTitle, targetArtwork: artwork);
                }
            }
            encodedBytesForCache = null;

            _seenConfig = configStamp;
            if (ReferenceEquals(_hintedProjectPath, hintedProject))
                _hintedProjectPath = null;

            if (useOverride)
            {
                _seenOverride = latestOverride;
                _knownStaleOverride = default;
                _pendingOverrideUpgrade = false;
                _appliedSourceDir = null;
            }
            else
            {
                if (latestOverride.Exists)
                {
                    _seenOverride = latestOverride;
                    if (selectionChanged || hintedSwitch || allowOverrideUpgrade || needsUpgrade)
                        _knownStaleOverride = latestOverride;
                }
                _pendingOverrideUpgrade = allowOverrideUpgrade || needsUpgrade;
                _appliedSourceDir = resolvedSourceDir;
            }
            if (state.Signature is not null) _seenSelection = state.Signature;
            _forceDesktop = false;
            if (state.Enabled) FollowNotice.IsOpen = false;

            // If a newer override arrived while we were decoding, pick it up right away.
            var afterOverride = ReadCurrentOverride();
            if (afterOverride.Exists &&
                (afterOverride.WriteTicks != latestOverride.WriteTicks || afterOverride.Length != latestOverride.Length))
            {
                QueueDesktopRead(120);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(error);
            if (Valid())
            {
                ThemeService.Active.ClearPendingFollowArtwork(applyIfChanged: true);
                ShowFollowProblem(UiText.Get("读取 WE 画面失败，已保留当前主题。请检查「覆盖壁纸图像」后重试。"), false);
            }
        }
        finally { _readingDesktop = false; }
    }

    private void ShowFollowProblem(string text, bool configure)
    {
        _needsOverride = configure;
        FollowNotice.Severity = InfoBarSeverity.Warning;
        FollowNotice.Title = UiText.Get("主题未跟随桌面");
        FollowNotice.Message = text;
        FollowFixButton.Content = configure ? UiText.Get("开启并重启 WE") : UiText.Get("重新检测");
        FollowNotice.IsOpen = true;
    }

    private async void FollowFix_Click(object sender, RoutedEventArgs e)
    {
        if (_configuringDesktop || !_following) return;
        if (!_needsOverride || _engineSettings is null)
        {
            if (_engineSettings is null) { StopFollowingWallpaper(); StartFollowingWallpaper(); }
            _forceDesktop = true;
            QueueDesktopRead(80);
            return;
        }
        _configuringDesktop = true;
        FollowFixButton.IsEnabled = false;
        ++_desktopRevision;
        try
        {
            var store = _engineSettings;
            FollowNotice.Severity = InfoBarSeverity.Informational;
            FollowNotice.Title = UiText.Get("正在配置 Wallpaper Engine");
            FollowNotice.Message = UiText.Get("只开启「覆盖壁纸图像」，保留锁屏和播放列表设置。");
            await Task.Run(() => EngineDesktopSetup.EnableAsync(store));
            if (!_following) return;
            _forceDesktop = true;
            FollowNotice.Title = UiText.Get("已开启「覆盖壁纸图像」");
            FollowNotice.Message = UiText.Get("等待 WE 输出新画面。也可以切换一次壁纸。");
            _needsOverride = false;
            FollowFixButton.Content = UiText.Get("重新检测");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(error);
            if (_following) ShowFollowProblem(UiText.Get("无法自动配置。请保存编辑内容，从托盘退出 WE 后重试，或在 WE 设置中开启「覆盖壁纸图像」。"), true);
        }
        finally
        {
            FollowFixButton.IsEnabled = true;
            _configuringDesktop = false;
            if (!_needsOverride) QueueDesktopRead(300);
        }
    }
}
