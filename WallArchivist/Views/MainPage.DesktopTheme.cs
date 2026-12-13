using System.IO;
using System.Globalization;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    // Only the image exported by WE. Never read a monitor, Windows' transcoded
    // wallpaper, the lock screen, a preview thumbnail or a private project file.
    private static readonly string DesktopImage = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Microsoft", "Windows", "Themes", "WallpaperEngineOverride.jpg");
    private static string DesktopAnchor => Path.Combine(LocalDataPaths.ProfileDirectory, "desktop-theme.anchor");
    private readonly List<FileSystemWatcher> _desktopWatchers = [];
    private readonly DispatcherTimer _desktopDelay = new();
    private WallpaperEnginePlaylists? _engineSettings;
    private IWallpaperService? _engine;
    private long _seenStamp;
    private long _awaitingImage, _lastFrameAt;
    private string? _selectedFile;
    private string[] _activeFiles = [];
    private int _desktopRevision;
    private int _desktopEnqueuePending;
    private bool _following, _readingDesktop, _configuringDesktop, _forceDesktop, _needsOverride;

    private static long DesktopImageStamp()
    {
        try
        {
            var file = new FileInfo(DesktopImage);
            return file.Exists && file.Length > 0 ? file.LastWriteTimeUtc.Ticks : 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    private static void RememberManualTheme(long stamp)
    {
        // Remember the desktop at the time the user chose their own theme. Automatic
        // changes are in memory only, so a playlist cannot fill the profile with PNGs.
        try { ClassificationStore.WriteAtomic(DesktopAnchor, stamp.ToString(CultureInfo.InvariantCulture)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { System.Diagnostics.Debug.WriteLine(e); }
    }

    private void StartFollowingWallpaper()
    {
        if (_following || !ThemeService.Active.Current.FollowWallpaper) return;
        _engineSettings = null;
        _following = true;
        _desktopDelay.Tick += DesktopDelay_Tick;
        _engine = App.Current.Services.GetService(typeof(IWallpaperService)) as IWallpaperService;
        if (_engine is not null) _engine.WallpaperSwitched += WallpaperSwitched;
        try
        {
            _engineSettings = new WallpaperEnginePlaylists(_engine?.GetWallpaperEnginePath());
            Watch(_engineSettings.ConfigPath);
            Watch(DesktopImage);
            var stamp = DesktopImageStamp();
            if (File.Exists(DesktopAnchor) && long.TryParse(File.ReadAllText(DesktopAnchor), out long saved))
                _seenStamp = saved;
            else if (File.Exists(Path.Combine(LocalDataPaths.ProfileDirectory, AppearanceSettings.FileName)))
                RememberManualTheme(_seenStamp = stamp);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { System.Diagnostics.Debug.WriteLine(e); }
        QueueDesktopRead(450);
    }

    internal void StopFollowingWallpaper()
    {
        _following = false;
        ++_desktopRevision;
        Interlocked.Exchange(ref _desktopEnqueuePending, 0);
        _desktopDelay.Stop();
        _desktopDelay.Tick -= DesktopDelay_Tick;
        if (_engine is not null) _engine.WallpaperSwitched -= WallpaperSwitched;
        foreach (var watcher in _desktopWatchers) watcher.Dispose();
        _desktopWatchers.Clear();
        _selectedFile = null;
        _activeFiles = [];
        _awaitingImage = _lastFrameAt = 0;
        _forceDesktop = false;
        FollowNotice.IsOpen = false;
    }

    private void Watch(string path)
    {
        if (!Directory.Exists(Path.GetDirectoryName(path))) return;
        var queue = DispatcherQueue;
        var watcher = new FileSystemWatcher(Path.GetDirectoryName(path)!, Path.GetFileName(path))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName
        };
        watcher.Changed += Changed;
        watcher.Created += Changed;
        watcher.Renamed += Changed;
        watcher.Deleted += Changed;
        watcher.Error += (_, args) =>
        {
            System.Diagnostics.Debug.WriteLine($"Desktop watcher error ({path}): {args.GetException()?.Message}");
            CoalescedSchedule(800);
        };
        _desktopWatchers.Add(watcher);
        watcher.EnableRaisingEvents = true;

        void Changed(object sender, FileSystemEventArgs args) => CoalescedSchedule(480);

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
        if (sameActive && _seenStamp != 0 && DesktopImageStamp() == _seenStamp) return;
        _awaitingImage = Environment.TickCount64 + 15000;
        QueueDesktopRead(750);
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
            _awaitingImage = 0;
            if (themeEdited) RememberManualTheme(_seenStamp = DesktopImageStamp());
        }
        if (!_following) StartFollowingWallpaper();
        _forceDesktop |= resume;
        QueueDesktopRead(250);
    }

    private async void DesktopDelay_Tick(object? sender, object e)
    {
        _desktopDelay.Stop();
        if (!_following || _editingAppearance || _configuringDesktop) return;
        if (_readingDesktop) { QueueDesktopRead(500); return; }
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
            var state = await Task.Run(_engineSettings.DesktopState);
            if (!Valid()) return;
            if (!state.Enabled)
            {
                ShowFollowProblem(UiText.Get("需要开启 WE 的「覆盖壁纸图像」。配置将更新 Windows 桌面背景，锁屏不变。"), true);
                return;
            }
            long stamp = DesktopImageStamp();
            bool freshFrameJustArrived = _lastFrameAt > 0 && Environment.TickCount64 - _lastFrameAt <= 5000 &&
                stamp != 0 && Math.Abs(DateTime.UtcNow.Ticks - stamp) <= TimeSpan.FromSeconds(8).Ticks;
            // The JPEG and selection are independent writes and may arrive in either order.
            if (state.Signature is not null && _selectedFile is not null && !freshFrameJustArrived &&
                !StringComparer.OrdinalIgnoreCase.Equals(_selectedFile, state.Signature))
                _awaitingImage = Environment.TickCount64 + 15000;
            _selectedFile = state.Signature;
            _activeFiles = state.Files;
            if (!_forceDesktop && stamp != 0 && stamp == _seenStamp && _awaitingImage == 0) return;
            if (stamp == 0 || (_awaitingImage > 0 && stamp == _seenStamp))
            {
                // WE writes its JPEG after the transition. Wait for a new file instead
                // of applying the previous wallpaper to the new selection.
                if (_awaitingImage > Environment.TickCount64) { QueueDesktopRead(1000); return; }
                _awaitingImage = 0;
                ShowFollowProblem(UiText.Get("WE 还没有生成新画面。请切换一次壁纸，或检查「覆盖壁纸图像」。"), false);
                return;
            }

            var themes = ThemeService.Active;
            bool low = themes.Current.LowMemory;
            var artwork = low ? null : await ThemeArtwork.ImportTransientAsync(DesktopImage);
            string tint = artwork?.Tint ?? await ThemeArtwork.ReadTintAsync(DesktopImage);
            if (!Valid()) return;
            if (DesktopImageStamp() != stamp) { QueueDesktopRead(500); return; }
            themes.DesktopTint = tint;
            themes.Followed = artwork;
            if (artwork is not null)
            {
                int focusX = state.MonitorCount >= 2 && artwork.Aspect > 2.6 && themes.Current.FocusX == 50
                    ? 25 : themes.Current.FocusX;
                themes.Apply(themes.Current with
                {
                    Scene = SceneTheme.CustomId, ArtworkId = artwork.Id, ArtworkTint = artwork.Tint,
                    ArtworkAspect = artwork.Aspect, FocusX = focusX, Accent = null, Background = null
                });
            }
            else themes.Apply(themes.Current with { Accent = null, Background = null });
            _seenStamp = stamp;
            _lastFrameAt = Environment.TickCount64;
            _awaitingImage = 0;
            _forceDesktop = false;
            FollowNotice.IsOpen = false;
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
            QueueDesktopRead(100);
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
            _awaitingImage = Environment.TickCount64 + 15000;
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
            if (!_needsOverride) QueueDesktopRead(650);
        }
    }
}
