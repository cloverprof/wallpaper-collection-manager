using Microsoft.UI.Dispatching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Windows.AppLifecycle;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Windowing;
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using WallArchivist.Services;
using WallArchivist.ViewModels;
using Windows.Graphics;

namespace WallArchivist
{
    /// <summary>
    /// Provides application-specific behavior to supplement the default Application class.
    /// </summary>
    public partial class App : Application
    {
        private Window window = Window.Current;
        private IAutoHideService? _autoHideService;
        private ITrayIconService? _trayIconService;
        private IWallpaperService? _usageWallpaperService;
        private WallpaperUsageTracker? _usageTracker;
        private PersonalDataVaultService? _dataVault;
        private WallpaperThemeOverrideStore? _themeOverrideStore;
        private WallpaperFxCoordinator? _fxCoordinator;
        private SessionStateStore? _sessionStateStore;
        private DispatcherQueueTimer? _dockMemoryReleaseTimer;

        private AppInstance? _instance;
        private SessionWindowMode? _windowMode;
        private RectInt32? _normalWindowBounds;
        private bool _windowedMaximized;
        private bool _switchingWindowMode;
        private bool _cleanedUp;

        internal event EventHandler? WindowModeChanging;
        internal event EventHandler? WindowModeChanged;
        internal void OpenWindowedMode() => SetWindowMode(SessionWindowMode.Windowed);
        internal void OpenDockMode() => SetWindowMode(SessionWindowMode.Dock);
        internal bool IsDockEnabled => IsDockMode && _autoHideService?.IsRunning == true;

        internal void CloseDockMode()
        {
            if (IsDockEnabled) ParkDock();
        }

        private void ParkDock()
        {
            _autoHideService?.Stop();
            window.AppWindow.Hide();
            SetDockPreviewsPaused(true);
        }

        private bool _previewsPaused;

        internal static void ReclaimMemory(bool compactLoh, bool trimWorkingSet)
        {
            if (compactLoh)
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: compactLoh);
            GC.WaitForPendingFinalizers();
            if (compactLoh)
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: compactLoh);
            if (trimWorkingSet) _ = EmptyWorkingSet(GetCurrentProcess());
        }

        private void SetDockPreviewsPaused(bool paused)
        {
            _previewsPaused = paused;
            if (window.Content is Frame { Content: MainPage page })
            {
                page.SetWallpaperPreviewsPaused(paused);
                ThemeService.Active.PauseGlass(paused);
            }
            _dockMemoryReleaseTimer?.Stop();
            if (!paused) return;
            if (_dockMemoryReleaseTimer is null)
            {
                _dockMemoryReleaseTimer = window.DispatcherQueue.CreateTimer();
                _dockMemoryReleaseTimer.IsRepeating = false;
                _dockMemoryReleaseTimer.Interval = TimeSpan.FromSeconds(2);
                // Reclaim finalized native WIC/D2D/DComp RCWs and compact LOH before trimming working set.
                _dockMemoryReleaseTimer.Tick += (_, _) =>
                {
                    if (_previewsPaused && !_cleanedUp)
                        _ = Task.Run(() =>
                        {
                            LocalVisionModels.UnloadAllSharedSessions();
                            UiSoundService.Shared.ReleaseResourcesImmediate();
                            ReclaimMemory(compactLoh: true, trimWorkingSet: true);
                        });
                };
            }
            _dockMemoryReleaseTimer.Start();
        }

        public void ToggleWindowMode() => SetWindowMode(IsDockMode ? SessionWindowMode.Fullscreen : SessionWindowMode.Dock);

        /// <summary>
        /// Gets the current <see cref="App"/> instance in use
        /// </summary>
        public static new App Current => (App)Application.Current;

        /// <summary>
        /// Gets the <see cref="IServiceProvider"/> instance to resolve application services.
        /// </summary>
        public IServiceProvider Services { get; }

        /// <summary>
        /// Gets the main window instance
        /// </summary>
        public Window MainWindow => window;
        internal bool IsDockMode => _windowMode is null or SessionWindowMode.Dock;
        internal static string DefaultIcon(string extension) =>
            Path.Combine(AppContext.BaseDirectory, "Assets", "Icons", "WallArchivist" + extension);
        internal static string AppIconPath { get; private set; } = DefaultIcon(".ico");
        internal static string BrandImagePath { get; private set; } = DefaultIcon(".png");

        internal void ApplyIcon(IconCrop? icon)
        {
            string directory = LocalDataPaths.ProfileDirectory;
            try
            {
                string path = icon?.PathIn(directory, ".ico") ?? DefaultIcon(".ico");
                window.AppWindow.SetIcon(path);
                AppIconPath = path;
                BrandImagePath = icon?.PathIn(directory, ".png") ?? DefaultIcon(".png");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                if (icon is not null) { ApplyIcon(null); return; }
                AppIconPath = DefaultIcon(".ico");
                BrandImagePath = DefaultIcon(".png");
            }
            _trayIconService?.RefreshIcon();
        }

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AllowSetForegroundWindow(uint processId);

        /// <summary>
        /// Initializes the singleton application object.  This is the first line of authored code
        /// executed, and as such is the logical equivalent of main() or WinMain().
        /// </summary>
        public App()
        {
            UiText.Initialize();
            this.InitializeComponent();
            Services = ConfigureServices();

            // Global exception capture for diagnosing startup crashes
            this.UnhandledException += App_UnhandledException;
            AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
            TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;
        }

        /// <summary>
        /// Configures the services for the application.
        /// </summary>
        private static IServiceProvider ConfigureServices() 
        {
            var services = new ServiceCollection();

            // Register services
            services.AddSingleton<ISteamLibraryService, SteamLibraryService>();
            services.AddSingleton<IWallpaperService, WallpaperEngineService>();
            services.AddSingleton<WallpaperConfigStore>();
            services.AddSingleton<WallpaperFxStore>();
            services.AddSingleton<WallpaperFxCoordinator>();
            services.AddSingleton<IAutoHideService, AutoHideService>();
            services.AddSingleton<IImageCacheService, ImageCacheService>();
            services.AddSingleton<IMonitorService, MonitorService>();
            services.AddSingleton<IColorService, ColorService>();
            services.AddSingleton<WallpaperThemeOverrideStore>();
            services.AddSingleton<WallpaperThemeCacheStore>();
            services.AddSingleton<WallpaperUsageTracker>();
            services.AddSingleton<PersonalDataVaultService>();
            services.AddSingleton<SessionStateStore>();
            services.AddSingleton<IThemeService, ThemeService>();
            services.AddSingleton<IFavoritesService, FavoritesService>();
            services.AddSingleton<ITrayIconService, TrayIconService>();

            // Register view models
            services.AddSingleton<MainViewModel>();

            return services.BuildServiceProvider();
        }

        /// <summary>
        /// Invoked when the application is launched normally by the end user.  Other entry points
        /// will be used such as when the application is launched to open a specific file.
        /// </summary>
        /// <param name="e">Details about the launch request and process.</param>
        protected override async void OnLaunched(LaunchActivatedEventArgs e)
        {
            string[] args = Environment.GetCommandLineArgs();

            string profilePath = Path.TrimEndingDirectorySeparator(LocalDataPaths.ProfileDirectory).ToUpperInvariant();
            string profileKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profilePath)));
            _instance = AppInstance.FindOrRegisterForKey(profileKey);
            if (!_instance.IsCurrent)
            {
                AllowSetForegroundWindow(_instance.ProcessId);
                await _instance.RedirectActivationToAsync(AppInstance.GetCurrent().GetActivatedEventArgs());
                Exit();
                return;
            }

            foreach (var text in UiText.XamlResources()) Resources[text.Key] = text.Value;
            window ??= new Window();
            window.Closed += (_, _) => Cleanup();
            window.AppWindow.Closing += MainWindowClosing;
            window.AppWindow.Changed += AppWindowChanged;
            _instance.Activated += RedirectedActivation;
            ApplyIcon(ThemeService.Active.Current.Icon);

            _autoHideService = Services.GetRequiredService<IAutoHideService>();
            _trayIconService = Services.GetRequiredService<ITrayIconService>();
            _sessionStateStore = Services.GetRequiredService<SessionStateStore>();
            _trayIconService.Initialize(window);
            InitializeUsageAndVaultHooks();

            var savedSession = _sessionStateStore.Load();
            if (savedSession?.WindowBounds is { IsValid: true } savedBounds)
                _normalWindowBounds = new RectInt32(savedBounds.X, savedBounds.Y, savedBounds.Width, savedBounds.Height);
            _windowedMaximized = savedSession?.IsMaximized == true;
            var launchMode = SessionStateStore.ResolveLaunchWindowMode(args, savedSession);
            SetWindowMode(launchMode, activate: false, persistChange: false);
            if (savedSession is null)
                _sessionStateStore.SeedInitialWindowState(launchMode, CurrentNormalBounds(), _windowedMaximized);

            _trayIconService.Show();

            if (window.Content is not Frame rootFrame)
            {
                rootFrame = new Frame();
                rootFrame.NavigationFailed += OnNavigationFailed;
                window.Content = rootFrame;
            }

            Services.GetService<IThemeService>()?.ApplyThemeTo(rootFrame);
            _ = rootFrame.Navigate(typeof(MainPage), e.Arguments);
            window.Activate();
            window.AppWindow.Title = window.Title;
            // WinUI needs a connected root before attaching the desktop composition target.
            window.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (!_cleanedUp)
                {
                    ThemeService.Active.StartBackdrop();
                    _fxCoordinator?.Start();
                }
            });
        }

        internal void ChangeLanguage(bool english)
        {
            if (UiText.IsEnglish == english) return;
            FlushSessionState();
            UiText.SavePreference(english);
            try
            {
                string profile = Path.TrimEndingDirectorySeparator(LocalDataPaths.ProfileDirectory);
                if (profile.EndsWith('\\')) profile += "\\";
                string mode = _windowMode switch
                {
                    SessionWindowMode.Windowed => " --windowed",
                    SessionWindowMode.Fullscreen => " --fullscreen",
                    _ => ""
                };
                var failure = AppInstance.Restart($"--profile \"{profile}\"{mode}");
                throw new InvalidOperationException(UiText.Format($"无法重新打开应用。{failure}"));
            }
            catch
            {
                UiText.SavePreference(UiText.IsEnglish);
                throw;
            }
        }

        private void MainWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
        {
            if (_cleanedUp) return;
            FlushSessionState();
            args.Cancel = true;
            if (IsDockMode) ParkDock();
            else
            {
                sender.Hide();
                SetDockPreviewsPaused(true);
            }
        }

        private void RedirectedActivation(object? sender, AppActivationArguments activation)
        {
            if (activation.Data is not Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs launch) return;
            string[] redirectArgs = SessionStateStore.SplitCommandLineArgs(launch.Arguments);
            window.DispatcherQueue.TryEnqueue(() =>
            {
                var targetMode = SessionStateStore.ResolveRedirectedWindowMode(
                    redirectArgs,
                    _windowMode ?? SessionWindowMode.Dock);
                SetWindowMode(targetMode);
            });
        }

        private void SetWindowMode(SessionWindowMode mode, bool activate = true, bool persistChange = true)
        {
            bool changed = _windowMode != mode;
            if (changed || mode == SessionWindowMode.Dock)
            {
                RememberWindowPlacement(scheduleSave: false);
                if (changed) WindowModeChanging?.Invoke(this, EventArgs.Empty);
                _switchingWindowMode = true;
                try
                {
                    _autoHideService?.Stop();
                    if (_windowMode == SessionWindowMode.Windowed && mode != SessionWindowMode.Windowed && window.ExtendsContentIntoTitleBar)
                    {
                        window.SetTitleBar(null);
                        window.ExtendsContentIntoTitleBar = false;
                        window.AppWindow.TitleBar.ResetToDefault();
                    }
                    if (_windowMode == SessionWindowMode.Dock && mode != SessionWindowMode.Dock) WindowChrome.SetFrameless(window, false);
                    if (mode != SessionWindowMode.Dock && _windowMode == SessionWindowMode.Dock
                        && window.AppWindow.Presenter is OverlappedPresenter dockPresenter)
                        dockPresenter.IsAlwaysOnTop = false;
                    switch (mode)
                    {
                        case SessionWindowMode.Dock:
                            ConfigureWindowAsDock();
                            _autoHideService?.Initialize(window, SetDockPreviewsPaused);
                            _autoHideService?.Start();
                            break;
                        case SessionWindowMode.Windowed:
                            ConfigureWindowAsWindowed();
                            break;
                        case SessionWindowMode.Fullscreen:
                            window.AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
                            window.AppWindow.IsShownInSwitchers = false;
                            window.Title = UiText.Format($"{AppIdentity.Name} · 全屏模式");
                            break;
                    }
                    _windowMode = mode;
                }
                finally { _switchingWindowMode = false; }
                if (changed)
                {
                    if (persistChange)
                        _sessionStateStore?.UpdateWindowState(mode, CurrentNormalBounds(), _windowedMaximized, immediate: true);
                    WindowModeChanged?.Invoke(this, EventArgs.Empty);
                }
            }
            if (!activate) return;
            SetDockPreviewsPaused(false);
            if (window.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
                presenter.Restore();
            window.AppWindow.Show();
            window.Activate();
            if (window.Content is Frame { Content: MainPage page })
            {
                page.SetDesktopFollowActive(true);
                _ = page.RefreshClassificationOnOpenAsync();
            }
        }

        private void AppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
        {
            if (!_switchingWindowMode && !_cleanedUp && window.Content is Frame { Content: MainPage page } &&
                (args.DidPresenterChange || args.DidSizeChange || args.DidVisibilityChange))
            {
                bool inactive = !sender.IsVisible || sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };
                ThemeService.Active.PauseGlass(inactive);
                page.SetDesktopFollowActive(!inactive);
                if (!IsDockMode && inactive != _previewsPaused)
                    SetDockPreviewsPaused(inactive);
            }
            if (!_switchingWindowMode && (args.DidPositionChange || args.DidSizeChange || args.DidPresenterChange))
                RememberWindowPlacement(scheduleSave: true);
        }

        private SessionWindowBounds? CurrentNormalBounds() =>
            _normalWindowBounds is { } b ? new SessionWindowBounds(b.X, b.Y, b.Width, b.Height) : null;

        private void RememberWindowPlacement(bool scheduleSave = false)
        {
            if (_cleanedUp) return;
            AppWindow? appWindow;
            try { appWindow = window?.AppWindow; }
            catch (Exception ex) when (ex is COMException or InvalidOperationException) { return; }
            if (appWindow is null || _windowMode != SessionWindowMode.Windowed
                || appWindow.Presenter is not OverlappedPresenter presenter
                || presenter.State == OverlappedPresenterState.Minimized)
                return;
            bool nextMaximized = presenter.State == OverlappedPresenterState.Maximized;
            _windowedMaximized = nextMaximized;
            if (!nextMaximized)
            {
                var position = appWindow.Position;
                var size = appWindow.Size;
                var candidate = new SessionWindowBounds(position.X, position.Y, size.Width, size.Height);
                if (candidate.IsValid)
                    _normalWindowBounds = new RectInt32(position.X, position.Y, size.Width, size.Height);
            }
            if (scheduleSave)
                _sessionStateStore?.UpdateWindowState(SessionWindowMode.Windowed, CurrentNormalBounds(), _windowedMaximized, immediate: false);
        }

        internal void FlushSessionState()
        {
            if (_sessionStateStore is null) return;
            try
            {
                RememberWindowPlacement(scheduleSave: false);
                if (window?.Content is Frame { Content: MainPage page })
                    page.CaptureSessionStateImmediate();
                if (_windowMode is { } mode)
                    _sessionStateStore.UpdateWindowState(mode, CurrentNormalBounds(), _windowedMaximized, immediate: false);
                _sessionStateStore.Flush();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"FlushSessionState skipped: {ex.Message}");
            }
        }

        private double WindowScale()
        {
            uint dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(window));
            return dpi > 0 ? dpi / 96.0 : 1.0;
        }

        private void ConfigureWindowAsDock()
        {
            var area = DisplayArea.GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Nearest);
            var screen = area.WorkArea;
            var origin = area.OuterBounds;
            var dock = WindowPlacementMath.DockRelative(
                new(screen.X, screen.Y, screen.Width, screen.Height),
                new(origin.X, origin.Y, origin.Width, origin.Height),
                (int)Math.Round(360 * WindowScale()));
            var presenter = OverlappedPresenter.Create();
            presenter.IsMinimizable = false;
            presenter.IsMaximizable = false;
            presenter.IsResizable = false;
            presenter.IsAlwaysOnTop = true;
            presenter.SetBorderAndTitleBar(false, false);
            window.AppWindow.SetPresenter(presenter);
            WindowChrome.SetFrameless(window, true);
            window.AppWindow.MoveAndResize(new RectInt32(dock.X, dock.Y, dock.Width, dock.Height), area);
            window.AppWindow.IsShownInSwitchers = false;
            window.Title = UiText.Format($"{AppIdentity.Name} · 分类侧栏");
        }

        private void ConfigureWindowAsWindowed()
        {
            var area = _normalWindowBounds is { } saved
                ? DisplayArea.GetFromRect(saved, DisplayAreaFallback.Nearest)
                : DisplayArea.GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Nearest);
            var screen = area.WorkArea;
            var origin = area.OuterBounds;
            double scale = WindowScale();
            var (relative, global) = SessionStateStore.ClampWindowBounds(
                CurrentNormalBounds(),
                new(screen.X, screen.Y, screen.Width, screen.Height),
                new(origin.X, origin.Y, origin.Width, origin.Height),
                (int)Math.Round(1176 * scale),
                (int)Math.Round(816 * scale));
            window.AppWindow.SetPresenter(AppWindowPresenterKind.Default);
            var presenter = window.AppWindow.Presenter as OverlappedPresenter;
            presenter?.SetBorderAndTitleBar(true, true);
            if (AppWindowTitleBar.IsCustomizationSupported())
            {
                window.ExtendsContentIntoTitleBar = true;
                window.AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
            }
            if (presenter is { State: not OverlappedPresenterState.Restored }) presenter.Restore();
            window.AppWindow.IsShownInSwitchers = true;
            window.Title = AppIdentity.Name;
            window.AppWindow.MoveAndResize(new RectInt32(relative.X, relative.Y, relative.Width, relative.Height), area);
            _normalWindowBounds = new RectInt32(global.X, global.Y, global.Width, global.Height);
            if (_windowedMaximized) presenter?.Maximize();
        }

        /// <summary>
        /// Invoked when Navigation to a certain page fails
        /// </summary>
        /// <param name="sender">The Frame which failed navigation</param>
        /// <param name="e">Details about the navigation failure</param>
        void OnNavigationFailed(object sender, NavigationFailedEventArgs e)
        {
            throw new Exception("Failed to load Page " + e.SourcePageType.FullName);
        }

        /// <summary>
        /// Clean up resources when the application exits
        /// </summary>
        public void Cleanup()
        {
            if (_cleanedUp) return;
            FlushSessionState();
            _cleanedUp = true;
            _sessionStateStore?.Dispose();
            window.AppWindow.Changed -= AppWindowChanged;
            if (_instance is { IsCurrent: true })
            {
                _instance.Activated -= RedirectedActivation;
                _instance.UnregisterKey();
            }
            // Stop auto-hide service
            _autoHideService?.Stop();
            _dockMemoryReleaseTimer?.Stop();

            // Clean up tray icon service
            if (window.Content is Frame { Content: MainPage page })
            {
                page.StopFollowingWallpaper();
                page.ShutdownWallpaperConfigWindow();
                page.ShutdownRandomDeckWindow();
            }
            if (_windowMode == SessionWindowMode.Dock) WindowChrome.SetFrameless(window, false);
            _trayIconService?.Dispose();

            // 修复：ThemeService 实现了 IDisposable（订阅了 UISettings.ColorValuesChanged），
            // 但 Cleanup 从未调用其 Dispose，导致系统主题变化回调在应用退出后仍被持有。
            var themeService = Services.GetService<IThemeService>();
            var backupPrefs = ThemeService.Active.Persisted;
            ShutdownUsageAndVaultHooks(backupPrefs);
            themeService?.Dispose();
            var themeCache = Services.GetService<WallpaperThemeCacheStore>();
            themeCache?.Dispose();
            LocalVisionModels.UnloadAllSharedSessions();
            UiSoundService.Shared.Dispose();
        }

        private void InitializeUsageAndVaultHooks()
        {
            _usageWallpaperService = Services.GetService<IWallpaperService>();
            _usageTracker = Services.GetService<WallpaperUsageTracker>();
            _dataVault = Services.GetService<PersonalDataVaultService>();
            _themeOverrideStore = Services.GetService<WallpaperThemeOverrideStore>();
            _fxCoordinator = Services.GetService<WallpaperFxCoordinator>();

            if (_usageTracker is not null && _usageWallpaperService is not null)
            {
                _usageWallpaperService.WallpaperSwitched += OnWallpaperSwitchedForUsage;
                _usageTracker.SetDesktopProbe(CreateLightweightEngineDesktopProbe(_usageWallpaperService));
                _ = Task.Run(() => ReconcileUsageOnStartup(_usageWallpaperService, _usageTracker));
            }
            if (_usageTracker is not null)
                _usageTracker.Changed += OnPersonalDataChangedForAutoBackup;
            if (_themeOverrideStore is not null)
                _themeOverrideStore.Changed += OnPersonalDataChangedForAutoBackup;
            if (_fxCoordinator is not null)
            {
                _fxCoordinator.Store.Changed += OnPersonalDataChangedForAutoBackup;
                _fxCoordinator.SetLowMemoryMode(ThemeService.Active.Current.LowMemory);
                ThemeService.Active.ThemeChanged += OnThemeChangedForDesktopFx;
            }
        }

        private void OnThemeChangedForDesktopFx(object? sender, EventArgs e)
        {
            if (_cleanedUp || _fxCoordinator is null) return;
            _fxCoordinator.SetLowMemoryMode(ThemeService.Active.Current.LowMemory);
        }

        private void ShutdownUsageAndVaultHooks(AppearanceSettings backupPrefs)
        {
            if (_usageWallpaperService is not null)
                _usageWallpaperService.WallpaperSwitched -= OnWallpaperSwitchedForUsage;
            if (_usageTracker is not null)
            {
                _usageTracker.Changed -= OnPersonalDataChangedForAutoBackup;
                _usageTracker.SetDesktopProbe(null);
                _usageTracker.Dispose();
            }
            if (_themeOverrideStore is not null)
                _themeOverrideStore.Changed -= OnPersonalDataChangedForAutoBackup;
            if (_fxCoordinator is not null)
            {
                _fxCoordinator.Store.Changed -= OnPersonalDataChangedForAutoBackup;
                ThemeService.Active.ThemeChanged -= OnThemeChangedForDesktopFx;
                _fxCoordinator.Dispose();
                _fxCoordinator = null;
            }
            if (_dataVault is not null)
            {
                try
                {
                    _ = _dataVault.RunAutoBackup(
                        enabled: backupPrefs.AutoBackupEnabled,
                        extraBackupFolder: backupPrefs.ExtraBackupFolder,
                        force: false,
                        allowEmptyProfile: false,
                        ignoreInterval: true);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    System.Diagnostics.Debug.WriteLine($"Shutdown auto-backup skipped: {ex.Message}");
                }
                _dataVault.Dispose();
            }
        }

        private void OnWallpaperSwitchedForUsage(string projectJsonPath)
        {
            if (_cleanedUp || _usageTracker is null) return;
            string? title = ResolveWallpaperTitleSnapshot(projectJsonPath);
            _usageTracker.RecordWallpaperSwitch(projectJsonPath, title, UsageSwitchSource.App);
        }

        private void OnPersonalDataChangedForAutoBackup(object? sender, EventArgs e)
        {
            if (_cleanedUp || _dataVault is null) return;
            var prefs = ThemeService.Active.Persisted;
            if (!prefs.AutoBackupEnabled) return;
            _dataVault.RequestDebouncedAutoBackup(prefs.AutoBackupEnabled, prefs.ExtraBackupFolder);
        }

        private string? ResolveWallpaperTitleSnapshot(string? projectJsonPath)
        {
            if (string.IsNullOrWhiteSpace(projectJsonPath)) return null;
            try
            {
                var vm = Services.GetService<MainViewModel>();
                string? targetKey = WallpaperUsageKey.Normalize(projectJsonPath);
                if (vm is not null && targetKey is not null)
                {
                    foreach (var wp in vm.WallpaperSetLibrary)
                    {
                        if (StringComparer.OrdinalIgnoreCase.Equals(WallpaperUsageKey.FromWallpaper(wp), targetKey))
                            return wp.DisplayName;
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Usage title lookup skipped: {ex.Message}");
            }
            return null;
        }

        private static Func<(string? File, string? Monitor)> CreateLightweightEngineDesktopProbe(IWallpaperService wallpaperService)
        {
            long lastTicks = 0;
            long lastLength = 0;
            string? cachedConfigPath = null;
            WallpaperEnginePlaylists? playlists = null;

            return () =>
            {
                try
                {
                    if (cachedConfigPath is null)
                    {
                        string? exe = wallpaperService.GetWallpaperEnginePath();
                        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)) return (null, null);
                        playlists = new WallpaperEnginePlaylists(exe);
                        cachedConfigPath = playlists.ConfigPath;
                    }
                    var stamp = DesktopWallpaperResolver.ReadFileStamp(cachedConfigPath);
                    if (!stamp.Exists) return (null, null);
                    if (stamp.WriteTicks == lastTicks && stamp.Length == lastLength)
                        return (null, null);

                    lastTicks = stamp.WriteTicks;
                    lastLength = stamp.Length;
                    var (_, selection) = playlists!.DesktopWallpaper();
                    return string.IsNullOrWhiteSpace(selection) ? (null, null) : (selection, "Monitor0");
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    System.Diagnostics.Debug.WriteLine($"Desktop usage probe skipped: {ex.Message}");
                    return (null, null);
                }
            };
        }

        private void ReconcileUsageOnStartup(IWallpaperService wallpaperService, WallpaperUsageTracker tracker)
        {
            if (_cleanedUp) return;
            try
            {
                string? exe = wallpaperService.GetWallpaperEnginePath();
                if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)) return;
                var playlists = new WallpaperEnginePlaylists(exe);
                var (_, selection) = playlists.DesktopWallpaper();
                if (!string.IsNullOrWhiteSpace(selection))
                    tracker.ReconcileDesktopState(selection, ResolveWallpaperTitleSnapshot(selection), "Monitor0");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Startup usage reconciliation skipped: {ex.Message}");
            }
        }

        [DllImport("kernel32.dll")]
        private static extern nint GetCurrentProcess();

        [DllImport("kernel32.dll", EntryPoint = "K32EmptyWorkingSet")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EmptyWorkingSet(nint process);

        private void App_UnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
        {
            DiagnosticsExporter.WriteBoundedCrashLog("App.UnhandledException", e.Exception, e.Message);
        }

        private void CurrentDomain_UnhandledException(object sender, System.UnhandledExceptionEventArgs e)
        {
            var ex = e.ExceptionObject as Exception;
            DiagnosticsExporter.WriteBoundedCrashLog("AppDomain.UnhandledException", ex, ex is null ? e.ExceptionObject?.ToString() : null);
        }

        private void TaskScheduler_UnobservedTaskException(object? sender, System.Threading.Tasks.UnobservedTaskExceptionEventArgs e)
        {
            DiagnosticsExporter.WriteBoundedCrashLog("TaskScheduler.UnobservedTaskException", e.Exception);
        }
    }
}
