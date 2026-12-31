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
        private CancellationTokenSource? _dockIdleReleaseCts;

        private AppInstance? _instance;
        private SessionWindowMode? _windowMode;
        private RectInt32? _normalWindowBounds;
        private bool _windowedMaximized;
        private bool _switchingWindowMode;
        private bool _cleanedUp;
        private bool _exiting;
        private bool _quiescedForExit;
        private bool _closePromptOpen;
        private bool _backdropDeferred;
        private bool _desktopFxPaused;
        private bool _usageAndVaultInitialized;

        internal bool IsExiting => _exiting || _cleanedUp;

        internal event EventHandler? WindowModeChanging;
        internal event EventHandler? WindowModeChanged;
        internal void OpenWindowedMode() => SetWindowMode(SessionWindowMode.Windowed);
        internal void OpenDockMode() => SetWindowMode(SessionWindowMode.Dock);
        internal bool IsDockEnabled => IsDockMode && _autoHideService?.IsRunning == true;
        internal bool IsDesktopFxPaused => _desktopFxPaused;
        internal CloseBehavior CurrentCloseBehavior => ThemeService.Active.Persisted.CloseBehavior;

        internal void ToggleDockMode()
        {
            if (_cleanedUp) return;
            if (IsDockEnabled) OpenWindowedMode();
            else OpenDockMode();
        }

        internal void ToggleMainWindowVisibility()
        {
            if (_cleanedUp) return;
            bool isVisible = false;
            try
            {
                var appWindow = window?.AppWindow;
                if (appWindow is not null)
                {
                    bool minimized = appWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };
                    isVisible = appWindow.IsVisible && !minimized;
                }
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
                isVisible = false;
            }

            if (isVisible)
            {
                FlushSessionState();
                MinimizeMainWindowToTray();
            }
            else
            {
                var target = _windowMode ?? SessionWindowMode.Windowed;
                SetWindowMode(target, activate: true, persistChange: false);
            }
        }

        internal void MinimizeMainWindowToTray()
        {
            if (_cleanedUp) return;
            if (IsDockMode)
            {
                ParkDock();
            }
            else
            {
                try { window?.AppWindow?.Hide(); }
                catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
                SetDockPreviewsPaused(true);
            }
        }

        internal void SaveCloseBehavior(CloseBehavior behavior)
        {
            var safe = Enum.IsDefined(behavior) ? behavior : CloseBehavior.AskOnce;
            var updated = AppearanceSettings.PersistCloseBehavior(LocalDataPaths.ProfileDirectory, safe);
            var themes = ThemeService.Active;
            themes.RecordPersisted(updated);
            if (themes.Current.CloseBehavior != updated.CloseBehavior)
                themes.Apply(themes.Current with { CloseBehavior = updated.CloseBehavior });
        }

        internal bool ToggleDesktopFxPaused()
        {
            if (_cleanedUp) return _desktopFxPaused;
            InitializeUsageAndVaultHooks();
            if (_fxCoordinator is null) return _desktopFxPaused;
            if (_desktopFxPaused)
            {
                _desktopFxPaused = false;
                _fxCoordinator.Start();
            }
            else
            {
                _desktopFxPaused = true;
                _fxCoordinator.Stop();
            }
            return _desktopFxPaused;
        }

        internal void PickRandomWallpaperFromTray()
        {
            if (_cleanedUp) return;
            if (window?.Content is Frame { Content: MainPage page })
            {
                page.PickRandomWallpaperFromTray();
                return;
            }

            var vm = Services.GetService<MainViewModel>();
            if (vm is null) return;
            _ = PickRandomWallpaperHeadlessAsync(vm);
        }

        internal bool CanStepBackWallpaperFromTray() =>
            !_cleanedUp && window?.Content is Frame { Content: MainPage page } && page.CanStepBackWallpaper;

        internal void StepBackWallpaperFromTray()
        {
            if (_cleanedUp) return;
            if (window?.Content is Frame { Content: MainPage page })
                page.StepBackPreviousWallpaper();
        }

        internal bool IsPublicModeActiveFromTray()
        {
            if (_cleanedUp) return false;
            if (window?.Content is Frame { Content: MainPage page })
                return page.IsPublicModeActive;
            var vm = Services.GetService(typeof(MainViewModel)) as MainViewModel;
            return vm is not null && (vm.GeneralSceneryOnly || vm.AgeRatings == WallpaperRatingFilter.Everyone);
        }

        internal void TogglePublicModeFromTray()
        {
            if (_cleanedUp) return;
            if (window?.Content is Frame { Content: MainPage page })
            {
                page.TogglePublicMode(showToast: true);
                return;
            }
            if (Services.GetService(typeof(MainViewModel)) is MainViewModel vm && !vm.IsLoading && !vm.GeneralSceneryOnly)
            {
                vm.AgeRatings = vm.AgeRatings == WallpaperRatingFilter.Everyone
                    ? WallpaperRatingFilter.All
                    : WallpaperRatingFilter.Everyone;
            }
        }

        private async Task PickRandomWallpaperHeadlessAsync(MainViewModel vm)
        {
            try
            {
                var pool = vm.GetWallpapersSnapshot();
                if (pool.Length == 0 && !vm.IsLoading)
                {
                    await vm.LoadWallpapersAsync();
                    pool = vm.GetWallpapersSnapshot();
                }
                if (_cleanedUp || pool.Length == 0) return;
                _ = vm.PickRandomWallpaper(pool);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Tray random wallpaper failed: {ex.Message}");
            }
        }

        internal void RequestExit(bool deferExit = false)
        {
            if (_exiting) return;
            QuiesceForExit();
            if (deferExit && window?.DispatcherQueue is { } queue
                && queue.TryEnqueue(DispatcherQueuePriority.High, FinalizeDeferredExit))
                return;
            FinalizeDeferredExit();
        }

        private void FinalizeDeferredExit()
        {
            Cleanup();
            Exit();
        }

        private void QuiesceForExit()
        {
            if (_quiescedForExit) return;
            // Flush session state BEFORE MainPage teardown clears ItemsSource and child view state.
            try { FlushSessionState(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"QuiesceForExit flush skipped: {ex.Message}");
            }
            _quiescedForExit = true;
            _exiting = true;

            static void SafeStep(string step, Action action)
            {
                try { action(); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    System.Diagnostics.Debug.WriteLine($"Quiesce step '{step}' skipped: {ex.Message}");
                }
            }

            SafeStep("AppWindow.Unsubscribe", () =>
            {
                if (window?.AppWindow is { } appWindow)
                {
                    appWindow.Changed -= AppWindowChanged;
                    appWindow.Closing -= MainWindowClosing;
                }
            });
            SafeStep("AppInstance.Unregister", () =>
            {
                if (_instance is { IsCurrent: true })
                {
                    _instance.Activated -= RedirectedActivation;
                    _instance.UnregisterKey();
                }
            });
            SafeStep("AutoHideService", () => _autoHideService?.Stop());
            SafeStep("DockMemoryReleaseTimer", () =>
            {
                _dockMemoryReleaseTimer?.Stop();
                CancelDockIdleRelease();
            });
            SafeStep("MainPage.BeginShutdown", () =>
            {
                if (window?.Content is Frame { Content: MainPage page })
                    page.BeginShutdown(appExiting: true);
            });
            SafeStep("ImageCacheService.Shutdown", () => Services.GetService<IImageCacheService>()?.Shutdown());
            SafeStep("ThemeService.PrepareShutdown", () => ThemeService.Active.PrepareShutdown());
        }

        internal void CloseDockMode()
        {
            if (IsDockEnabled) ParkDock();
        }

        private void ParkDock()
        {
            _autoHideService?.Stop();
            try { window?.AppWindow?.Hide(); }
            catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
            SetDockPreviewsPaused(true);
        }

        private bool _previewsPaused;

        private void CancelDockIdleRelease()
        {
            var cts = Interlocked.Exchange(ref _dockIdleReleaseCts, null);
            if (cts is null) return;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            try { cts.Dispose(); } catch (ObjectDisposedException) { }
        }

        internal static void ReclaimMemory(bool compactLoh, bool trimWorkingSet, Func<bool>? shouldContinue = null)
        {
            if (shouldContinue is not null && !shouldContinue()) return;

            // Interactive foreground callers (trimWorkingSet: false) use a single cooldown-guarded
            // non-blocking Optimized pass so returning from dialogs or resizing never triggers STW stalls.
            if (!trimWorkingSet)
            {
                if (!MemoryTrimHelper.TryClaimInteractiveReclaimSlot()) return;
                if (compactLoh)
                    System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false, compacting: compactLoh);
                return;
            }

            // Deep background-idle callers (trimWorkingSet: true) abort immediately if the window wakes up
            // so EmptyWorkingSet never faults out an active foreground window.
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false, compacting: false);
            if (shouldContinue is not null && !shouldContinue()) return;
            GC.WaitForPendingFinalizers();
            if (shouldContinue is not null && !shouldContinue()) return;
            if (compactLoh)
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: true, compacting: compactLoh);
            if (shouldContinue is not null && !shouldContinue()) return;
            _ = EmptyWorkingSet(GetCurrentProcess());
        }

        private void SetDockPreviewsPaused(bool paused) => SetDockPreviewsPaused(paused, evictImmediately: false);

        private void SetDockPreviewsPaused(bool paused, bool evictImmediately)
        {
            _previewsPaused = paused;
            MemoryTrimHelper.SetMainWindowBackgroundIdle(paused);
            if (window is null) return;
            if (!paused && _backdropDeferred)
            {
                _backdropDeferred = false;
                window.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
                {
                    if (!_cleanedUp && !_exiting) ThemeService.Active.StartBackdrop();
                });
            }
            if (window.Content is Frame { Content: MainPage page })
            {
                page.SetWallpaperPreviewsPaused(paused);
                if (paused && evictImmediately)
                    page.EvictHiddenVisualCaches(includeBackdropArt: false);
                ThemeService.Active.PauseGlass(paused);
            }
            _dockMemoryReleaseTimer?.Stop();
            CancelDockIdleRelease();
            if (!paused) return;
            if (_dockMemoryReleaseTimer is null)
            {
                _dockMemoryReleaseTimer = window.DispatcherQueue.CreateTimer();
                _dockMemoryReleaseTimer.IsRepeating = false;
                _dockMemoryReleaseTimer.Interval = TimeSpan.FromMilliseconds(2500);
                // Stage 1 (2.5s hidden): release transient ONNX/sound caches + gentle non-blocking GC (no WS trim)
                // so quick hide/restore wakes instantaneously with zero page-fault stutter or backdrop holes.
                // Stage 2 (deep background idle: 18s normal / 8s LowMemory): evict decoded gallery thumbnails
                // (plus banner/rail art only in LowMemory), then full LOH compaction + WS trim, canceled
                // immediately if the user brings the window back.
                _dockMemoryReleaseTimer.Tick += (_, _) =>
                {
                    if (!_previewsPaused || _cleanedUp || _exiting) return;
                    CancelDockIdleRelease();
                    var idleCts = new CancellationTokenSource();
                    _dockIdleReleaseCts = idleCts;
                    var token = idleCts.Token;
                    int deepIdleDelayMs = ThemeService.Active.Current.LowMemory ? 5500 : 15500;
                    var dispatcher = window?.DispatcherQueue;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            if (token.IsCancellationRequested || !_previewsPaused || _cleanedUp || _exiting) return;
                            LocalVisionModels.UnloadAllSharedSessions();
                            UiSoundService.Shared.ReleaseResourcesImmediate();
                            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false, compacting: false);

                            await Task.Delay(deepIdleDelayMs, token).ConfigureAwait(false);
                            if (token.IsCancellationRequested || !_previewsPaused || _cleanedUp || _exiting) return;

                            await EvictHiddenVisualCachesOnUiThreadAsync(dispatcher, token).ConfigureAwait(false);
                            if (token.IsCancellationRequested || !_previewsPaused || _cleanedUp || _exiting) return;

                            ReclaimMemory(
                                compactLoh: true,
                                trimWorkingSet: true,
                                shouldContinue: () => !token.IsCancellationRequested && _previewsPaused && !_cleanedUp && !_exiting);
                        }
                        catch (OperationCanceledException) { }
                    }, token);
                };
            }
            _dockMemoryReleaseTimer.Start();
        }

        private async Task EvictHiddenVisualCachesOnUiThreadAsync(
            Microsoft.UI.Dispatching.DispatcherQueue? dispatcher,
            CancellationToken token)
        {
            if (dispatcher is null || token.IsCancellationRequested || !_previewsPaused || _cleanedUp || _exiting
                || MemoryTrimHelper.ActiveHeavyWindowCount > 0)
            {
                return;
            }

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var reg = token.Register(static state => ((TaskCompletionSource)state!).TrySetCanceled(), tcs);
            bool enqueued;
            try
            {
                enqueued = dispatcher.TryEnqueue(() =>
                {
                    try
                    {
                        if (!token.IsCancellationRequested && _previewsPaused && !_cleanedUp && !_exiting
                            && MemoryTrimHelper.ActiveHeavyWindowCount == 0
                            && window?.Content is Frame { Content: MainPage page })
                        {
                            page.EvictHiddenVisualCaches(includeBackdropArt: ThemeService.Active.Current.LowMemory);
                        }
                    }
                    finally
                    {
                        tcs.TrySetResult();
                    }
                });
            }
            catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
            if (!enqueued) return;
            await tcs.Task.ConfigureAwait(false);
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
            try
            {
                string[] args = Environment.GetCommandLineArgs();
                bool trayStart = StartupRegistration.IsTrayStartRequested(args);

                string profilePath = Path.TrimEndingDirectorySeparator(LocalDataPaths.ProfileDirectory).ToUpperInvariant();
                string profileKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profilePath)));
                _instance = AppInstance.FindOrRegisterForKey(profileKey);
                if (!_instance.IsCurrent)
                {
                    try
                    {
                        if (!SmokeLaunchOptions.Current.NoFocusSteal)
                            AllowSetForegroundWindow(_instance.ProcessId);
                        await _instance.RedirectActivationToAsync(AppInstance.GetCurrent().GetActivatedEventArgs());
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        DiagnosticsExporter.WriteBoundedCrashLog("App.RedirectActivationToAsync", ex, overrideLogPath: ResolveCrashLogPath());
                        System.Diagnostics.Debug.WriteLine($"Single-instance redirect failed: {ex.Message}");
                    }
                    Exit();
                    return;
                }

                foreach (var text in UiText.XamlResources()) Resources[text.Key] = text.Value;
                window ??= new Window();
                window.Closed += (_, _) => Cleanup();
                window.Activated += MainWindow_Activated;
                window.AppWindow.Closing += MainWindowClosing;
                window.AppWindow.Changed += AppWindowChanged;
                _instance.Activated += RedirectedActivation;
                ApplyIcon(ThemeService.Active.Current.Icon);

                _autoHideService = Services.GetRequiredService<IAutoHideService>();
                _trayIconService = Services.GetRequiredService<ITrayIconService>();
                _sessionStateStore = Services.GetRequiredService<SessionStateStore>();
                _trayIconService.Initialize(window);
                MemoryTrimHelper.SetLowMemoryMode(ThemeService.Active.Current.LowMemory);

                var savedSession = _sessionStateStore.Load();
                if (savedSession?.WindowBounds is { IsValid: true } savedBounds)
                    _normalWindowBounds = new RectInt32(savedBounds.X, savedBounds.Y, savedBounds.Width, savedBounds.Height);
                _windowedMaximized = savedSession?.IsMaximized == true;
                var launchMode = SessionStateStore.ResolveLaunchWindowMode(args, savedSession);
                SetWindowMode(launchMode, activate: false, persistChange: false, deferMaximize: trayStart);
                if (savedSession is null)
                    _sessionStateStore.SeedInitialWindowState(launchMode, CurrentNormalBounds(), _windowedMaximized);

                _trayIconService.Show();

                if (window.Content is not Frame rootFrame)
                {
                    rootFrame = new Frame();
                    rootFrame.NavigationFailed += OnNavigationFailed;
                    window.Content = rootFrame;
                }

                // Only resolve theme override/cache stores before first paint when desktop follow is enabled.
                bool followWallpaper = ThemeService.Active.Persisted.FollowWallpaper;
                ThemeService.Active.PrepareStartupFollow(
                    followWallpaper ? Services.GetService<IWallpaperService>() : null,
                    followWallpaper ? Services.GetService<WallpaperThemeOverrideStore>() : null,
                    followWallpaper ? Services.GetService<WallpaperThemeCacheStore>() : null);
                Services.GetService<IThemeService>()?.ApplyThemeTo(rootFrame);
                _ = rootFrame.Navigate(typeof(MainPage), e.Arguments);
                window.AppWindow.Title = window.Title;

                if (trayStart)
                {
                    _backdropDeferred = true;
                    try { window.AppWindow.Hide(); }
                    catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
                    SetDockPreviewsPaused(true, evictImmediately: true);
                    window.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
                    {
                        if (!_cleanedUp && !_exiting)
                        {
                            InitializeUsageAndVaultHooks();
                            if (!_desktopFxPaused) _fxCoordinator?.Start();
                        }
                    });
                }
                else
                {
                    if (SmokeLaunchOptions.Current.NoFocusSteal)
                        WallArchivist.Views.WindowMaterialHelper.ShowNoActivate(window);
                    else
                        window.Activate();
                    // WinUI needs a connected root before attaching the desktop composition target;
                    // deferring usage/vault/FX hooks past Activate() keeps first paint free of background store I/O.
                    window.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
                    {
                        if (!_cleanedUp && !_exiting)
                        {
                            ThemeService.Active.StartBackdrop();
                            InitializeUsageAndVaultHooks();
                            if (!_desktopFxPaused) _fxCoordinator?.Start();
                        }
                    });
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                DiagnosticsExporter.WriteBoundedCrashLog("App.OnLaunched", ex, overrideLogPath: ResolveCrashLogPath());
                System.Diagnostics.Debug.WriteLine($"OnLaunched failed: {ex}");
                try { Cleanup(); } catch { }
                Exit();
            }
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
            if (_cleanedUp || _exiting) return;
            args.Cancel = true;

            switch (CurrentCloseBehavior)
            {
                case CloseBehavior.Exit:
                    // Defer Exit() one dispatcher turn after synchronously quiescing XAML images/CTSs/glass
                    // so AppWindow.Closing unwinds cleanly without re-entrant teardown inside WM_CLOSE.
                    RequestExit(deferExit: true);
                    return;
                case CloseBehavior.MinimizeToTray:
                    FlushSessionState();
                    MinimizeMainWindowToTray();
                    return;
                default:
                    _ = PromptFirstCloseBehaviorAsync();
                    return;
            }
        }

        private async Task PromptFirstCloseBehaviorAsync()
        {
            if (_cleanedUp || _exiting || _closePromptOpen) return;
            if (window?.Content is not FrameworkElement { XamlRoot: { } xamlRoot })
            {
                FlushSessionState();
                MinimizeMainWindowToTray();
                return;
            }

            var hostPage = (window?.Content as Frame)?.Content as MainPage;
            bool hasOpenDialog = (hostPage?.IsContentDialogOpen == true)
                || Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot)
                    .Any(p => p.IsOpen && p.Child is ContentDialog);
            if (hasOpenDialog)
            {
                try { window?.Activate(); }
                catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
                hostPage?.ShowToastNotification(
                    UiText.Get("关闭窗口时"),
                    UiText.Get("请先关闭当前弹窗，再关闭主窗口。"));
                return;
            }

            _closePromptOpen = true;
            try
            {
                var body = new StackPanel { Spacing = 10, MaxWidth = 420 };
                body.Children.Add(new TextBlock
                {
                    Text = UiText.Get("选择点击主窗口关闭按钮时的默认行为（仅询问这一次）："),
                    TextWrapping = TextWrapping.Wrap
                });

                static Border BuildOptionInfoRow(string title, string subtitle, bool recommended)
                {
                    var rowStack = new StackPanel { Spacing = 2 };
                    rowStack.Children.Add(new TextBlock
                    {
                        Text = title,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        TextWrapping = TextWrapping.Wrap
                    });
                    rowStack.Children.Add(new TextBlock
                    {
                        Text = subtitle,
                        FontSize = 12,
                        Foreground = ThemeService.Brush("TextSecondaryBrush"),
                        TextWrapping = TextWrapping.Wrap
                    });
                    return new Border
                    {
                        Padding = new Thickness(10, 2, 0, 2),
                        BorderBrush = ThemeService.Brush(recommended ? "PrimaryBrush" : "BorderBrush"),
                        BorderThickness = new Thickness(2, 0, 0, 0),
                        Child = rowStack
                    };
                }

                body.Children.Add(BuildOptionInfoRow(
                    UiText.Get("最小化到系统托盘（推荐）"),
                    UiText.Get("保持贴边唤醒、桌面滤镜与使用时长统计运行。"),
                    recommended: true));
                body.Children.Add(BuildOptionInfoRow(
                    UiText.Get("直接退出程序"),
                    UiText.Get("完全关闭后台进程。"),
                    recommended: false));
                body.Children.Add(new TextBlock
                {
                    Text = UiText.Get("之后可随时在「设置 → 关闭窗口时」修改。"),
                    FontSize = 12,
                    Foreground = ThemeService.Brush("TextSecondaryBrush"),
                    TextWrapping = TextWrapping.Wrap
                });

                var dialog = new ContentDialog
                {
                    Title = UiText.Get("关闭窗口时"),
                    XamlRoot = xamlRoot,
                    RequestedTheme = ThemeService.Active.Mode,
                    Content = body,
                    PrimaryButtonText = UiText.Get("最小化到托盘"),
                    SecondaryButtonText = UiText.Get("直接退出程序"),
                    CloseButtonText = UiText.Get("取消"),
                    DefaultButton = ContentDialogButton.Primary
                };
                if (xamlRoot.Size.Width < 360)
                {
                    dialog.Resources["ContentDialogMinWidth"] = Math.Max(210, xamlRoot.Size.Width - 12);
                    dialog.Resources["ContentDialogPadding"] = new Thickness(12);
                }

                ContentDialogResult? result = hostPage is not null
                    ? await hostPage.TryShowContentDialogAsync(dialog)
                    : await dialog.ShowAsync();
                if (_cleanedUp || _exiting || result is null) return;

                if (result == ContentDialogResult.Primary)
                {
                    try { SaveCloseBehavior(CloseBehavior.MinimizeToTray); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        System.Diagnostics.Debug.WriteLine($"SaveCloseBehavior(MinimizeToTray) skipped: {ex.Message}");
                    }
                    FlushSessionState();
                    MinimizeMainWindowToTray();
                }
                else if (result == ContentDialogResult.Secondary)
                {
                    try { SaveCloseBehavior(CloseBehavior.Exit); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        System.Diagnostics.Debug.WriteLine($"SaveCloseBehavior(Exit) skipped: {ex.Message}");
                    }
                    RequestExit();
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"First-close prompt skipped: {ex.Message}");
            }
            finally
            {
                _closePromptOpen = false;
            }
        }

        private void RedirectedActivation(object? sender, AppActivationArguments activation)
        {
            if (_cleanedUp) return;
            if (activation.Data is not Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs launch) return;
            string[] redirectArgs = SessionStateStore.SplitCommandLineArgs(launch.Arguments);
            window?.DispatcherQueue.TryEnqueue(() =>
            {
                if (_cleanedUp || _exiting) return;
                var targetMode = SessionStateStore.ResolveRedirectedWindowMode(
                    redirectArgs,
                    _windowMode ?? SessionWindowMode.Dock);
                SetWindowMode(targetMode);
            });
        }

        private void SetWindowMode(SessionWindowMode mode, bool activate = true, bool persistChange = true, bool deferMaximize = false)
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
                            ConfigureWindowAsWindowed(deferMaximize);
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
            if (mode == SessionWindowMode.Windowed && _windowedMaximized
                && window.AppWindow.Presenter is OverlappedPresenter maxPresenter
                && maxPresenter.State != OverlappedPresenterState.Maximized)
                maxPresenter.Maximize();
            window.Activate();
            if (_backdropDeferred)
            {
                _backdropDeferred = false;
                window.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
                {
                    if (!_cleanedUp && !_exiting) ThemeService.Active.StartBackdrop();
                });
            }
            if (window.Content is Frame { Content: MainPage page })
            {
                page.SetDesktopFollowActive(true);
                _ = page.RefreshClassificationOnOpenAsync();
            }
        }

        private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
        {
            if (_cleanedUp || _exiting) return;
            ThemeService.Active.SetMainWindowActive(args.WindowActivationState != WindowActivationState.Deactivated);
        }

        private void AppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
        {
            if (!_switchingWindowMode && !_cleanedUp && window.Content is Frame { Content: MainPage page } &&
                (args.DidPresenterChange || args.DidSizeChange || args.DidVisibilityChange))
            {
                bool inactive = !sender.IsVisible || sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };
                ThemeService.Active.PauseGlass(inactive);
                page.SetDesktopFollowActive(!inactive);
                // When MainWindow is auto-minimized behind an active secondary workbench (e.g. BilibiliHarvest),
                // keep MainPage's decoded gallery cache warm so closing the secondary window doesn't trigger a
                // full gallery teardown/re-decode WIC handle spike.
                bool deferCacheEviction = inactive && MemoryTrimHelper.ActiveHeavyWindowCount > 0;
                if (!IsDockMode && !deferCacheEviction && inactive != _previewsPaused)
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

        private void ConfigureWindowAsWindowed(bool deferMaximize = false)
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
            WindowChrome.DisableBorder(window);
            if (presenter is { State: not OverlappedPresenterState.Restored }) presenter.Restore();
            window.AppWindow.IsShownInSwitchers = true;
            window.Title = AppIdentity.Name;
            window.AppWindow.MoveAndResize(new RectInt32(relative.X, relative.Y, relative.Width, relative.Height), area);
            _normalWindowBounds = new RectInt32(global.X, global.Y, global.Width, global.Height);
            if (_windowedMaximized && !deferMaximize) presenter?.Maximize();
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
            QuiesceForExit();
            _cleanedUp = true;

            static void SafeTeardown(string step, Action action)
            {
                try { action(); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    System.Diagnostics.Debug.WriteLine($"Cleanup step '{step}' skipped: {ex.Message}");
                }
            }

            SafeTeardown("SessionStateStore", () => _sessionStateStore?.Dispose());
            SafeTeardown("WindowChrome.Reset", () =>
            {
                if (_windowMode == SessionWindowMode.Dock && window is not null)
                    WindowChrome.SetFrameless(window, false);
            });
            SafeTeardown("TrayIconService", () => _trayIconService?.Dispose());

            // 修复：ThemeService 实现了 IDisposable（订阅了 UISettings.ColorValuesChanged），
            // 但 Cleanup 从未调用其 Dispose，导致系统主题变化回调在应用退出后仍被持有。
            IThemeService? themeService = null;
            AppearanceSettings backupPrefs = AppearanceSettings.CreateFreshInstallDefault();
            SafeTeardown("ThemeService.CapturePrefs", () =>
            {
                themeService = Services.GetService<IThemeService>();
                backupPrefs = ThemeService.Active.Persisted;
            });
            SafeTeardown("UsageAndVault", () => ShutdownUsageAndVaultHooks(backupPrefs));
            SafeTeardown("ThemeService.Dispose", () => themeService?.Dispose());
            SafeTeardown("WallpaperThemeCacheStore", () => Services.GetService<WallpaperThemeCacheStore>()?.Dispose());
            SafeTeardown("LocalVisionModels", LocalVisionModels.UnloadAllSharedSessions);
            SafeTeardown("UiSoundService", () => UiSoundService.Shared.Dispose());
        }

        private void InitializeUsageAndVaultHooks()
        {
            if (_usageAndVaultInitialized || _cleanedUp || _exiting) return;
            _usageAndVaultInitialized = true;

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
                bool lowMemory = ThemeService.Active.Current.LowMemory;
                _fxCoordinator.SetLowMemoryMode(lowMemory);
                MemoryTrimHelper.SetLowMemoryMode(lowMemory);
                ThemeService.Active.ThemeChanged += OnThemeChangedForDesktopFx;
            }
        }

        private void OnThemeChangedForDesktopFx(object? sender, EventArgs e)
        {
            if (_cleanedUp) return;
            bool lowMemory = ThemeService.Active.Current.LowMemory;
            MemoryTrimHelper.SetLowMemoryMode(lowMemory);
            _fxCoordinator?.SetLowMemoryMode(lowMemory);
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
                    foreach (var wp in vm.GetWallpapersSnapshot())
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

        private static string? ResolveCrashLogPath()
        {
            try
            {
                string[] args = Environment.GetCommandLineArgs();
                int idx = Array.FindIndex(args, a => a.Equals("--profile", StringComparison.OrdinalIgnoreCase));
                if (idx >= 0 && idx + 1 < args.Length
                    && !string.IsNullOrWhiteSpace(args[idx + 1])
                    && !args[idx + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    return Path.Combine(LocalDataPaths.ProfileDirectory, DiagnosticsExporter.CrashLogFileName);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
            return null;
        }

        private void App_UnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
        {
            DiagnosticsExporter.WriteBoundedCrashLog("App.UnhandledException", e.Exception, e.Message, overrideLogPath: ResolveCrashLogPath());
        }

        private void CurrentDomain_UnhandledException(object sender, System.UnhandledExceptionEventArgs e)
        {
            var ex = e.ExceptionObject as Exception;
            DiagnosticsExporter.WriteBoundedCrashLog("AppDomain.UnhandledException", ex, ex is null ? e.ExceptionObject?.ToString() : null, overrideLogPath: ResolveCrashLogPath());
        }

        private void TaskScheduler_UnobservedTaskException(object? sender, System.Threading.Tasks.UnobservedTaskExceptionEventArgs e)
        {
            DiagnosticsExporter.WriteBoundedCrashLog("TaskScheduler.UnobservedTaskException", e.Exception, overrideLogPath: ResolveCrashLogPath());
        }
    }
}
