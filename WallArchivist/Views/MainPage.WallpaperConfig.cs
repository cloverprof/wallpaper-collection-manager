using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using Windows.UI;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private WallpaperConfigPanel? _wallpaperConfigPanel;
    private WallpaperConfigWindow? _wallpaperConfigWindow;
    private WallpaperConfigStore? _wallpaperConfigStore;
    private IWallpaperService? _configWallpaperService;
    private WallpaperInfo? _lastConfiguredWallpaper;
    private bool _wallpaperConfigOpen;
    private bool _isSidebarResizing;
    private double _sidebarResizeStartX;
    private double _sidebarResizeStartWidth;

    private void InitializeWallpaperConfigHooks()
    {
        _configWallpaperService = App.Current.Services.GetService(typeof(IWallpaperService)) as IWallpaperService;
        if (_configWallpaperService is not null)
            _configWallpaperService.WallpaperSwitched += OnEngineWallpaperSwitchedForConfig;
        if (ConfigSidebarSplitter is not null)
            ConfigSidebarSplitter.PointerCaptureLost += ConfigSidebarSplitter_PointerCaptureLost;
        UpdateWallpaperConfigRailState();
    }

    private void ReleaseWallpaperConfigHooks()
    {
        if (_configWallpaperService is not null)
            _configWallpaperService.WallpaperSwitched -= OnEngineWallpaperSwitchedForConfig;
        if (ConfigSidebarSplitter is not null)
            ConfigSidebarSplitter.PointerCaptureLost -= ConfigSidebarSplitter_PointerCaptureLost;
    }

    internal void ShutdownWallpaperConfigWindow()
    {
        _wallpaperConfigWindow?.Shutdown();
        _wallpaperConfigWindow = null;
        _wallpaperConfigPanel?.Dispose();
        _wallpaperConfigPanel = null;
        _wallpaperConfigOpen = false;
        UpdateWallpaperConfigRailState();
    }

    private bool ShouldFallbackConfigToFloating() =>
        App.Current.IsDockMode || (ActualWidth > 0 && ActualWidth < 680);

    private bool IsWallpaperConfigFloating() =>
        _wallpaperConfigOpen
            ? WallpaperConfigSidebarHost?.Visibility != Visibility.Visible
            : ShouldFallbackConfigToFloating() || ConfigStore.GetPreferences().DisplayMode == WallpaperConfigDisplayMode.Floating;

    internal void UpdateWallpaperConfigRailState()
    {
        if (WallpaperConfigTrailingIcon is null || WallpaperConfigLeftIcon is null) return;
        bool floating = IsWallpaperConfigFloating();
        // DockRight (E90D) for docked right panel, OpenInNewWindow (E8A7) for floating window.
        WallpaperConfigTrailingIcon.Text = floating ? "\uE8A7" : "\uE90D";
        WallpaperConfigTrailingIcon.FontSize = 12;

        var themes = ThemeService.Active;
        UpdateTrailingIconForeground(WallpaperConfigTrailingIcon, themes);
        UpdateWallpaperConfigLeftIconForeground(themes, floating);
    }

    private WallpaperConfigStore ConfigStore =>
        _wallpaperConfigStore ??= (WallpaperConfigStore)(App.Current.Services.GetService(typeof(WallpaperConfigStore))
            ?? new WallpaperConfigStore());

    // Always create a panel scoped to its current host Window so WinUI XamlRoot/Island is never moved cross-window.
    private WallpaperConfigPanel CreateFreshConfigPanel(bool isFloatingMode, Func<Window?> hostProvider)
    {
        _wallpaperConfigPanel?.Dispose();

        var wallpaperService = (IWallpaperService)(App.Current.Services.GetService(typeof(IWallpaperService))
            ?? throw new InvalidOperationException("IWallpaperService missing"));
        var monitorService = (IMonitorService)(App.Current.Services.GetService(typeof(IMonitorService))
            ?? throw new InvalidOperationException("IMonitorService missing"));

        var panel = new WallpaperConfigPanel(wallpaperService, monitorService, ConfigStore, ViewModel)
        {
            FilteredWallpapersProvider = () => ViewModel.Wallpapers.ToArray(),
            SelectedWallpapersProvider = () => ResolveSelectedBatchWallpapers()
        };
        panel.SetHostContext(isFloatingMode, hostProvider);
        panel.SetSidebarDockAvailable(!ShouldFallbackConfigToFloating());
        panel.SyncPreferencesToUi(ConfigStore.GetPreferences());
        panel.RefreshMonitors();
        panel.DockModeToggleRequested += ToggleWallpaperConfigDockMode;
        panel.CloseRequested += CloseWallpaperConfig;
        panel.OpacityChanged += opacity => _wallpaperConfigWindow?.SetOpacity(opacity);
        panel.AlwaysOnTopChanged += enabled => _wallpaperConfigWindow?.SetAlwaysOnTop(enabled);
        panel.FollowSelectionChanged += enabled =>
        {
            var prefs = ConfigStore.GetPreferences();
            prefs.FollowSelection = enabled;
            ConfigStore.SavePreferences(prefs);
        };

        _wallpaperConfigPanel = panel;
        return panel;
    }

    private WallpaperConfigWindow EnsureWallpaperConfigWindow()
    {
        if (_wallpaperConfigWindow is not null) return _wallpaperConfigWindow;
        var win = new WallpaperConfigWindow(ConfigStore);
        win.HiddenByUser += () =>
        {
            if (WallpaperConfigSidebarHost?.Visibility != Visibility.Visible)
            {
                _wallpaperConfigOpen = false;
                UpdateWallpaperConfigRailState();
            }
        };
        _wallpaperConfigWindow = win;
        return win;
    }

    internal async Task OpenWallpaperConfigAsync(WallpaperInfo wallpaper, int? monitorIndex = null)
    {
        _lastConfiguredWallpaper = wallpaper;
        var prefs = ConfigStore.GetPreferences();
        _wallpaperConfigOpen = true;

        var panel = prefs.DisplayMode == WallpaperConfigDisplayMode.Sidebar
            ? ShowConfigInSidebar(prefs.SidebarWidth)
            : ShowConfigInFloatingWindow();

        await panel.LoadWallpaperAsync(wallpaper, monitorIndex);
    }

    internal async Task OpenBatchWallpaperConfigAsync()
    {
        var selected = ResolveSelectedBatchWallpapers();
        if (selected.Length == 0) return;
        await OpenWallpaperConfigAsync(selected[0]);
    }

    private async void WallpaperConfigButton_Click(object sender, RoutedEventArgs e)
    {
        CloseNavigation();
        try { await OpenCurrentWallpaperConfigAsync(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"OpenCurrentWallpaperConfigAsync error: {ex.Message}");
        }
    }

    internal async Task OpenCurrentWallpaperConfigAsync()
    {
        var wallpaperService = App.Current.Services.GetService(typeof(IWallpaperService)) as IWallpaperService;
        string? configPath = wallpaperService?.GetWallpaperEngineConfigPath();
        string? activeFile = WallpaperConfigStore.ReadActiveWallpaperFile(configPath, 0);

        WallpaperInfo? matched = FindWallpaperByEngineFile(activeFile)
            ?? _lastConfiguredWallpaper
            ?? ViewModel.AllWallpapersSnapshot.FirstOrDefault(w => !string.IsNullOrWhiteSpace(w.ProjectJsonPath) && File.Exists(w.ProjectJsonPath));

        if (matched is not null)
        {
            await OpenWallpaperConfigAsync(matched, 0);
            return;
        }

        var prefs = ConfigStore.GetPreferences();
        _wallpaperConfigOpen = true;
        if (prefs.DisplayMode == WallpaperConfigDisplayMode.Sidebar)
            ShowConfigInSidebar(prefs.SidebarWidth);
        else
            ShowConfigInFloatingWindow();
    }

    private WallpaperInfo? FindWallpaperByEngineFile(string? engineFile)
    {
        if (string.IsNullOrWhiteSpace(engineFile)) return null;
        string norm = WallpaperConfigSchema.NormalizeFileKey(engineFile);
        string? activeDir = Path.GetDirectoryName(norm.Replace('/', Path.DirectorySeparatorChar));

        foreach (var w in ViewModel.AllWallpapersSnapshot)
        {
            if (string.IsNullOrWhiteSpace(w.ProjectJsonPath)) continue;
            string? dir = Path.GetDirectoryName(w.ProjectJsonPath);
            if (activeDir is not null && dir is not null
                && string.Equals(Path.TrimEndingDirectorySeparator(dir), Path.TrimEndingDirectorySeparator(activeDir), StringComparison.OrdinalIgnoreCase))
            {
                return w;
            }
        }

        if (activeDir is not null)
        {
            string projectJson = Path.Combine(activeDir, "project.json");
            if (File.Exists(projectJson))
                return new WallpaperInfo { Title = Path.GetFileName(activeDir), ProjectJsonPath = projectJson };
        }
        return null;
    }

    private async void ToggleWallpaperConfigDockMode()
    {
        try
        {
            var currentWallpaper = _wallpaperConfigPanel?.CurrentWallpaper ?? _lastConfiguredWallpaper;
            var prefs = ConfigStore.GetPreferences();
            bool currentlyInSidebar = WallpaperConfigSidebarHost?.Visibility == Visibility.Visible;
            if (!currentlyInSidebar && ShouldFallbackConfigToFloating())
            {
                _wallpaperConfigPanel?.SetSidebarDockAvailable(false);
                return;
            }
            prefs.DisplayMode = currentlyInSidebar
                ? WallpaperConfigDisplayMode.Floating
                : WallpaperConfigDisplayMode.Sidebar;
            ConfigStore.SavePreferences(prefs);

            var panel = prefs.DisplayMode == WallpaperConfigDisplayMode.Sidebar
                ? ShowConfigInSidebar(prefs.SidebarWidth)
                : ShowConfigInFloatingWindow();

            if (currentWallpaper is not null)
                await panel.LoadWallpaperAsync(currentWallpaper);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"ToggleWallpaperConfigDockMode error: {ex.Message}");
        }
    }

    private WallpaperConfigPanel ShowConfigInSidebar(int sidebarWidth)
    {
        // Auto-fallback to floating window in Dock mode or narrow widths (<680 DIP) without overwriting persisted DisplayMode.
        if (ShouldFallbackConfigToFloating())
            return ShowConfigInFloatingWindow();

        if (_wallpaperConfigWindow is not null)
        {
            _wallpaperConfigWindow.DetachPanel();
            _wallpaperConfigWindow.HideWindow();
        }

        bool reuse = _wallpaperConfigPanel is not null && ReferenceEquals(WallpaperConfigSidebarContent.Child, _wallpaperConfigPanel);
        var panel = reuse ? _wallpaperConfigPanel! : CreateFreshConfigPanel(isFloatingMode: false, () => App.Current.MainWindow);
        if (!reuse) WallpaperConfigSidebarContent.Child = panel;

        WallpaperConfigSidebarHost.Width = Math.Clamp(sidebarWidth, 300, 560);
        WallpaperConfigSidebarHost.Visibility = Visibility.Visible;
        panel.SetSidebarDockAvailable(true);
        UpdateWallpaperConfigRailState();
        UpdateSidebarGlassBrush();
        UpdateSidebarCaptionPadding();
        UpdateToolbarLayout();
        SyncTitleBarCaptionForActiveSurface();
        return panel;
    }

    internal void HandleWallpaperConfigAfterWindowModeChange()
    {
        if (WallpaperConfigSidebarHost is null) return;
        bool fallbackToFloating = ShouldFallbackConfigToFloating();
        _wallpaperConfigPanel?.SetSidebarDockAvailable(!fallbackToFloating);
        if (_wallpaperConfigOpen && WallpaperConfigSidebarHost.Visibility == Visibility.Visible)
        {
            if (fallbackToFloating)
            {
                var currentWallpaper = _wallpaperConfigPanel?.CurrentWallpaper ?? _lastConfiguredWallpaper;
                var panel = ShowConfigInFloatingWindow();
                if (currentWallpaper is not null)
                    _ = panel.LoadWallpaperAsync(currentWallpaper);
                return;
            }
            UpdateSidebarGlassBrush();
            UpdateSidebarCaptionPadding();
            DispatcherQueue.TryEnqueue(() => { if (CanTouchUi) SyncTitleBarCaptionForActiveSurface(); });
        }
        else if (WallpaperConfigSidebarHost.Visibility == Visibility.Visible)
        {
            UpdateSidebarCaptionPadding();
            DispatcherQueue.TryEnqueue(() => { if (CanTouchUi) SyncTitleBarCaptionForActiveSurface(); });
        }
        UpdateWallpaperConfigRailState();
    }

    private WallpaperConfigPanel ShowConfigInFloatingWindow()
    {
        bool wasInSidebar = WallpaperConfigSidebarContent.Child is not null;
        WallpaperConfigSidebarContent.Child = null;
        WallpaperConfigSidebarHost.Visibility = Visibility.Collapsed;

        var win = EnsureWallpaperConfigWindow();
        bool reuse = !wasInSidebar && _wallpaperConfigPanel is not null && win.HasAttachedPanel(_wallpaperConfigPanel);
        var panel = reuse ? _wallpaperConfigPanel! : CreateFreshConfigPanel(isFloatingMode: true, () => _wallpaperConfigWindow);
        panel.SetSidebarDockAvailable(!ShouldFallbackConfigToFloating());
        if (!reuse) win.AttachPanel(panel);

        win.ShowAndFocus();
        UpdateWallpaperConfigRailState();
        if (wasInSidebar)
        {
            UpdateToolbarLayout();
            ThemeService.Active.UpdateCaption();
            SyncTitleBarCaptionForActiveSurface();
        }
        return panel;
    }

    private void CloseWallpaperConfig()
    {
        bool wasInSidebar = WallpaperConfigSidebarHost?.Visibility == Visibility.Visible;
        _wallpaperConfigOpen = false;
        if (WallpaperConfigSidebarContent is not null)
            WallpaperConfigSidebarContent.Child = null;
        if (WallpaperConfigSidebarHost is not null)
            WallpaperConfigSidebarHost.Visibility = Visibility.Collapsed;

        // Keep the floating panel attached across hide/show cycles so StudioV2 doesn't rebuild
        // its entire XAML/tour/DComp subtree on every open (still disposed on ShutdownWallpaperConfigWindow).
        bool keepFloatingPanel = !wasInSidebar
            && _wallpaperConfigWindow is not null
            && _wallpaperConfigPanel is not null
            && _wallpaperConfigWindow.HasAttachedPanel(_wallpaperConfigPanel);
        if (keepFloatingPanel)
        {
            _wallpaperConfigWindow!.HideWindow();
        }
        else
        {
            _wallpaperConfigWindow?.DetachPanel();
            _wallpaperConfigWindow?.HideWindow();
            _wallpaperConfigPanel?.Dispose();
            _wallpaperConfigPanel = null;
        }
        UpdateWallpaperConfigRailState();
        if (wasInSidebar)
        {
            UpdateToolbarLayout();
            ThemeService.Active.UpdateCaption();
            SyncTitleBarCaptionForActiveSurface();
        }
    }

    private void OnEngineWallpaperSwitchedForConfig(string projectJsonPath)
    {
        if (!_wallpaperConfigOpen || _wallpaperConfigPanel is null) return;
        if (!ConfigStore.GetPreferences().FollowSelection) return;

        DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                if (!CanTouchUi || !_wallpaperConfigOpen || _wallpaperConfigPanel is null) return;
                var matched = ViewModel.AllWallpapersSnapshot.FirstOrDefault(w =>
                    string.Equals(w.ProjectJsonPath, projectJsonPath, StringComparison.OrdinalIgnoreCase));
                if (matched is not null && !Equals(_wallpaperConfigPanel.CurrentWallpaper, matched))
                {
                    _lastConfiguredWallpaper = matched;
                    await _wallpaperConfigPanel.LoadWallpaperAsync(matched);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"FollowSelection load error: {ex.Message}");
            }
        });
    }

    private void UpdateSidebarCaptionPadding()
    {
        if (WallpaperConfigSidebarContent is null) return;
        bool hasCaptionButtons = App.Current.MainWindow.ExtendsContentIntoTitleBar && !App.Current.IsDockMode;
        WallpaperConfigSidebarContent.Padding = new Thickness(0, hasCaptionButtons ? 44 : 0, 0, 0);
    }

    private void UpdateSidebarGlassBrush()
    {
        if (WallpaperConfigSidebarHost is null) return;
        var theme = ThemeService.Active;
        if (theme.IsHighContrast || !theme.Translucent)
        {
            WallpaperConfigSidebarHost.Background = ThemeService.Brush("SideBrush");
            return;
        }

        var signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme, App.Current.MainWindow);
        var palette = WindowMaterialHelper.ComputeSurfacePalette(signature);
        Color target = !palette.IsLight && (signature.Material.LiveGlassAttached || palette.Panel.A == 0)
            ? WindowMaterialHelper.ToWinUiColor(palette.Panel)
            : palette.IsLight
                ? Color.FromArgb(Math.Clamp(palette.Panel.A, (byte)160, (byte)232), 244, 246, 250)
                : WindowMaterialHelper.ToWinUiColor(palette.Panel);
        if (WallpaperConfigSidebarHost.Background is SolidColorBrush existing && !ReferenceEquals(existing, ThemeService.Brush("SideBrush")))
            existing.Color = target;
        else
            WallpaperConfigSidebarHost.Background = new SolidColorBrush(target);
    }

    private void ConfigSidebarSplitter_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _isSidebarResizing = true;
        _sidebarResizeStartX = e.GetCurrentPoint(this).Position.X;
        _sidebarResizeStartWidth = WallpaperConfigSidebarHost.ActualWidth;
        ConfigSidebarSplitter.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void ConfigSidebarSplitter_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isSidebarResizing) return;
        double delta = _sidebarResizeStartX - e.GetCurrentPoint(this).Position.X;
        WallpaperConfigSidebarHost.Width = Math.Clamp(_sidebarResizeStartWidth + delta, 300, 560);
        e.Handled = true;
    }

    private void ConfigSidebarSplitter_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isSidebarResizing) return;
        _isSidebarResizing = false;
        try { ConfigSidebarSplitter.ReleasePointerCapture(e.Pointer); }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        PersistSidebarWidth();
        e.Handled = true;
    }

    private void ConfigSidebarSplitter_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_isSidebarResizing) return;
        _isSidebarResizing = false;
        PersistSidebarWidth();
    }

    private void PersistSidebarWidth()
    {
        if (WallpaperConfigSidebarHost is null || WallpaperConfigSidebarHost.ActualWidth < 200) return;
        var prefs = ConfigStore.GetPreferences();
        prefs.SidebarWidth = (int)Math.Round(WallpaperConfigSidebarHost.ActualWidth);
        ConfigStore.SavePreferences(prefs);
    }
}
