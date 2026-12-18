using System.Globalization;
using System.IO;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private static readonly string ThemesDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Microsoft", "Windows", "Themes");
    private static readonly string DesktopImage = Path.Combine(ThemesDirectory, "WallpaperEngineOverride.jpg");
    private static string DesktopAnchor => Path.Combine(LocalDataPaths.ProfileDirectory, "desktop-theme.anchor");

    private readonly List<FileSystemWatcher> _desktopWatchers = [];
    private readonly DispatcherTimer _desktopDelay = new();
    private readonly DispatcherTimer _desktopHeartbeat = new() { Interval = TimeSpan.FromSeconds(3) };
    private WallpaperEnginePlaylists? _engineSettings;
    private IWallpaperService? _engine;
    private DesktopFileStamp _seenOverride;
    private DesktopFileStamp _seenConfig;
    private long _seenThemesDirTicks;
    private string? _seenSelection;
    private string? _appliedSourceDir;
    private string? _hintedProjectPath;
    private string[] _activeFiles = [];
    private int _desktopRevision;
    private int _desktopEnqueuePending;
    private bool _following, _readingDesktop, _configuringDesktop, _forceDesktop, _needsOverride;
    private bool _pendingOverrideUpgrade, _adoptInitialSelection, _windowHooked, _desktopActive = true;

    private static DesktopFileStamp ReadCurrentOverride() =>
        DesktopWallpaperResolver.ReadLatestOverrideStamp(ThemesDirectory, DesktopImage);

    private static void RememberManualTheme(long overrideTicks, string? selectionSignature)
    {
        // Remember the desktop state when the user explicitly chose a manual theme.
        // Auto-followed frames stay in memory only so playlists never accumulate PNGs on disk.
        try
        {
            string payload = string.IsNullOrEmpty(selectionSignature)
                ? overrideTicks.ToString(CultureInfo.InvariantCulture)
                : $"{overrideTicks.ToString(CultureInfo.InvariantCulture)}\n{selectionSignature}";
            ClassificationStore.WriteAtomic(DesktopAnchor, payload);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine(e);
        }
    }

    private static (long OverrideTicks, string? SelectionSignature) ReadManualAnchor()
    {
        try
        {
            if (!File.Exists(DesktopAnchor)) return (0, null);
            string text = File.ReadAllText(DesktopAnchor);
            int newline = text.IndexOf('\n');
            if (newline < 0)
            {
                return long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long ticks)
                    ? (ticks, null) : (0, null);
            }
            string first = text[..newline].Trim();
            string rest = text[(newline + 1)..].Trim();
            long parsed = long.TryParse(first, NumberStyles.Integer, CultureInfo.InvariantCulture, out long t) ? t : 0;
            return (parsed, string.IsNullOrEmpty(rest) ? null : rest);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (0, null);
        }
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
        _engine = App.Current.Services.GetService(typeof(IWallpaperService)) as IWallpaperService;
        if (_engine is not null) _engine.WallpaperSwitched += WallpaperSwitched;
        try
        {
            _engineSettings = new WallpaperEnginePlaylists(_engine?.GetWallpaperEnginePath());
            WatchDirectory(Path.GetDirectoryName(_engineSettings.ConfigPath)!, "config.json*");
            WatchDirectory(ThemesDirectory, "WallpaperEngineOverride*.jpg");

            var currentOverride = ReadCurrentOverride();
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
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(e);
        }
        if (_desktopActive) _desktopHeartbeat.Start();
        QueueDesktopRead(180);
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
            App.Current.MainWindow.Activated -= MainWindow_DesktopFollowActivated;
            _windowHooked = false;
        }
        if (_engine is not null) _engine.WallpaperSwitched -= WallpaperSwitched;
        foreach (var watcher in _desktopWatchers) watcher.Dispose();
        _desktopWatchers.Clear();
        _seenSelection = null;
        _appliedSourceDir = null;
        _hintedProjectPath = null;
        _activeFiles = [];
        _seenConfig = default;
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
                QueueDesktopRead(delayMs);
            }))
            {
                Interlocked.Exchange(ref _desktopEnqueuePending, 0);
            }
        }
    }

    private void WallpaperSwitched(string projectJsonPath) => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_following) return;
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
        bool Valid() => _following && !_editingAppearance && !_configuringDesktop && revision == _desktopRevision;
        try
        {
            if (_engineSettings is null)
            {
                ShowFollowProblem(UiText.Get("未找到 Wallpaper Engine，请确认它已通过 Steam 安装。"), false);
                return;
            }
            var configStamp = DesktopWallpaperResolver.ReadFileStamp(_engineSettings.ConfigPath);
            var state = await Task.Run(_engineSettings.DesktopState);
            if (!Valid()) return;
            _seenConfig = configStamp;

            var latestOverride = ReadCurrentOverride();
            string? hintedProject = _hintedProjectPath;
            _hintedProjectPath = null;

            if (_adoptInitialSelection)
            {
                _adoptInitialSelection = false;
                if (_seenSelection is null && state.Signature is not null)
                    _seenSelection = state.Signature;
            }

            bool selectionChanged = state.Signature is not null &&
                !StringComparer.OrdinalIgnoreCase.Equals(_seenSelection, state.Signature);
            bool hintedSwitch = hintedProject is not null;
            bool overrideChanged = latestOverride.Exists &&
                (latestOverride.WriteTicks != _seenOverride.WriteTicks || latestOverride.Length != _seenOverride.Length);

            _activeFiles = state.Files;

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
                _seenSelection = state.Signature;
                return;
            }

            if (!_forceDesktop && !selectionChanged && !hintedSwitch && !overrideChanged)
                return;

            // Decide the fastest high-quality source:
            // 1. If a fresh WallpaperEngineOverride*.jpg just arrived (and wasn't overtaken by an even
            //    newer switch), use it directly for full-res live-rendered accuracy.
            // 2. If the wallpaper just switched (via WallArchivist or WE config.json) BEFORE WE flushed
            //    a new override JPEG, resolve the wallpaper's own image/video/preview immediately (<150ms)
            //    and silently hot-upgrade when WallpaperEngineOverride*.jpg later arrives.
            bool switchedBeforeOverride = (selectionChanged || hintedSwitch) && !overrideChanged;
            bool useOverride = latestOverride.Exists && (overrideChanged || (!switchedBeforeOverride && _forceDesktop));

            var themes = ThemeService.Active;
            bool low = themes.Current.LowMemory;
            ThemeArtwork? artwork = null;
            ThemePalette? palette = null;
            string? resolvedSourceDir = null;
            bool needsUpgrade = false;

            if (useOverride)
            {
                if (low) palette = await ThemeArtwork.ReadPaletteAsync(latestOverride.Path, state.MonitorCount);
                else artwork = await ThemeArtwork.ImportTransientAsync(latestOverride.Path, state.MonitorCount);
            }
            else
            {
                string? targetFile = hintedProject ?? state.Files.FirstOrDefault();
                var source = await Task.Run(() => DesktopWallpaperResolver.ResolveActiveSource(targetFile));
                if (!Valid()) return;
                resolvedSourceDir = source?.Directory;

                if (source?.DirectImagePath is { } directImage)
                {
                    if (low) palette = await ThemeArtwork.ReadPaletteAsync(directImage, monitorCount: 1);
                    else artwork = await ThemeArtwork.ImportTransientAsync(directImage, monitorCount: 1);
                }
                else if (source?.VideoPath is { } videoPath)
                {
                    try
                    {
                        artwork = await ThemeArtwork.ImportVideoFrameTransientAsync(videoPath, percent: 15);
                        if (low)
                        {
                            palette = artwork.Palette;
                            artwork = null;
                        }
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        System.Diagnostics.Debug.WriteLine($"Direct video frame fallback failed: {ex.Message}");
                    }
                }

                if (artwork is null && palette is null && source?.PreviewPath is { } previewPath)
                {
                    if (low) palette = await ThemeArtwork.ReadPaletteAsync(previewPath, monitorCount: 1);
                    else artwork = await ThemeArtwork.ImportTransientAsync(previewPath, monitorCount: 1);
                    // Scene/web previews (especially 192px GIFs) upgrade seamlessly once WE exports full-res JPEG.
                    needsUpgrade = true;
                }

                if (artwork is null && palette is null && source?.SchemeColorHex is { } schemeHex)
                {
                    palette = new ThemePalette(schemeHex, null, IsNeutral: false);
                    needsUpgrade = true;
                }

                // Final fallback: if source couldn't be resolved directly but an override image exists, use it.
                if (artwork is null && palette is null && latestOverride.Exists)
                {
                    if (low) palette = await ThemeArtwork.ReadPaletteAsync(latestOverride.Path, state.MonitorCount);
                    else artwork = await ThemeArtwork.ImportTransientAsync(latestOverride.Path, state.MonitorCount);
                }
            }

            if (!Valid()) return;
            if (artwork is null && palette is null) return;

            themes.DesktopPalette = artwork?.Palette ?? palette;
            themes.Followed = artwork;
            if (artwork is not null)
            {
                var framing = artwork.Framing ?? ThemeFraming.Default;
                themes.Apply(themes.Current with
                {
                    Scene = SceneTheme.CustomId,
                    ArtworkId = artwork.Id,
                    ArtworkTint = artwork.Tint,
                    ArtworkAccent = artwork.Palette?.AccentHex,
                    ArtworkAspect = artwork.Aspect,
                    FocusX = framing.FocusX,
                    FocusY = framing.FocusY,
                    Zoom = framing.Zoom,
                    RailX = framing.RailX,
                    RailY = framing.RailY,
                    RailZoom = framing.RailZoom,
                    Accent = null,
                    Background = null
                });
            }
            else
            {
                themes.Apply(themes.Current with { Accent = null, Background = null });
            }

            if (useOverride)
            {
                _seenOverride = latestOverride;
                _pendingOverrideUpgrade = false;
                _appliedSourceDir = null;
            }
            else
            {
                _pendingOverrideUpgrade = needsUpgrade;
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
            if (Valid()) ShowFollowProblem(UiText.Get("读取 WE 画面失败，已保留当前主题。请检查「覆盖壁纸图像」后重试。"), false);
        }
        finally { _readingDesktop = false; }
    }

    private void ShowFollowProblem(string text, bool configure)
    {
        _needsOverride = configure;
        FollowNotice.Severity = InfoBarSeverity.Warning;
        FollowNotice.Title = UiText.Get("主题未跟随桌面");
        FollowNotice.Message = text;
        FollowFixButton.Content = configure ? UiText.Get("一键配置并重启 WE") : UiText.Get("重新检测");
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
