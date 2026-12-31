using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using Windows.UI;

namespace WallArchivist.Views;

/// <summary>
/// One-stop material manager for standalone secondary windows.
/// Applies the user's active window finish (including per-HWND wall_glass.dll DComp realtime liquid glass
/// with automatic FrostedBackdrop fallback during startup, failure, Low-Memory, or High-Contrast modes)
/// and provides a unified translucent surface palette so secondary windows match MainPage seamlessly.
/// </summary>
internal static class WindowMaterialHelper
{
    private sealed class WindowMaterialCache
    {
        public WindowMaterialSignature? LastSignature;
        public SolidColorBrush? OwnedRootBrush;
        public Color? LastTitleBarForeground;
        public DesktopGlass? LiveGlass;
        public Action? LiveGlassChangedHandler;
        public Action? OnLiveGlassStateChanged;
        public Action? MainLookAppliedHandler;
        public Windows.Foundation.TypedEventHandler<object, WindowActivatedEventArgs>? ActivatedHandler;
        public Windows.Foundation.TypedEventHandler<AppWindow, AppWindowChangedEventArgs>? AppWindowChangedHandler;
        public FrostedBackdrop? CachedFrosted;
        public GlassUnderlay? CachedUnderlay;
        public bool BorderDisabled;
        public bool IsDetached;
        public bool IsSuspended;
        public bool IsActive = true;
        public bool LiveGlassEnabled = true;
        public bool LookInvalidatedByMain;
        public int VisibilitySyncQueued;
        public nint Hwnd;
    }

    private static readonly ConditionalWeakTable<Window, WindowMaterialCache> WindowCaches = new();
    private static readonly object SharedIconLock = new();
    private static readonly Dictionary<string, (nint Small, nint Big)> SharedIcons = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SecondaryLiveGlassCoordinator ActiveLiveGlassSecondaryWindows = new();
    private static readonly Dictionary<nint, WeakReference<Window>> TrackedSecondaryWindows = new();
    private static readonly List<nint> DownclockScratchHwnds = [];

    private const ushort VtEmpty = 0;
    private const ushort VtLpWStr = 31;
    private static readonly Guid IidPropertyStore = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
    private static readonly PropertyKey AppUserModelIdKey = new()
    {
        FormatId = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"),
        PropertyId = 5
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public uint PropertyId;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public nint Ptr;
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PropertyKey pkey);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant pv);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant pv);
        [PreserveSig] int Commit();
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(
        nint hwnd,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IPropertyStore propertyStore);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);

    /// <summary>
    /// Assigns or clears an explicit taskbar AppUserModelID on a standalone secondary window so it
    /// gets independent taskbar identity and never drags or collapses MainWindow via Win32 owner binding.
    /// Pass <c>null</c> during permanent close to release the per-HWND shell property cleanly.
    /// </summary>
    internal static void ApplyWindowAppUserModelId(nint hwnd, string? appUserModelId)
    {
        if (hwnd == 0) return;
        IPropertyStore? store = null;
        PropVariant pv = default;
        try
        {
            var iid = IidPropertyStore;
            if (SHGetPropertyStoreForWindow(hwnd, ref iid, out store) < 0 || store is null)
                return;

            if (string.IsNullOrEmpty(appUserModelId))
            {
                pv.Vt = VtEmpty;
            }
            else
            {
                pv.Vt = VtLpWStr;
                pv.Ptr = Marshal.StringToCoTaskMemUni(appUserModelId);
            }

            var key = AppUserModelIdKey;
            if (store.SetValue(ref key, ref pv) >= 0)
                _ = store.Commit();
        }
        catch (Exception ex) when (ex is COMException or DllNotFoundException or EntryPointNotFoundException)
        {
            // Non-fatal fallback: window remains usable under the default process taskbar group.
        }
        finally
        {
            try { _ = PropVariantClear(ref pv); }
            catch (Exception ex) when (ex is COMException or DllNotFoundException) { }
            if (store is not null)
                _ = Marshal.ReleaseComObject(store);
        }
    }

    private const uint WmSetIcon = 0x0080;
    private const nuint IconSmall = 0;
    private const nuint IconBig = 1;
    private const uint ImageIcon = 1;
    private const uint LrLoadFromFile = 0x0010;
    private const int SmCxIcon = 11;
    private const int SmCyIcon = 12;
    private const int SmCxSmIcon = 49;
    private const int SmCySmIcon = 50;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint LoadImageW(nint hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);

    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);

    /// <summary>
    /// Applies a process-cached Win32 HICON via WM_SETICON instead of AppWindow.SetIcon(path),
    /// which leaks ~30 GDI objects per created/closed secondary Window in Windows App SDK 1.8.
    /// Ownership of the cached HICON handles stays with WindowMaterialHelper for the process lifetime.
    /// </summary>
    internal static void ApplySharedIcon(Window window, string iconPath)
    {
        if (string.IsNullOrWhiteSpace(iconPath))
            return;
        try
        {
            nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            if (hwnd == 0) return;

            uint dpi = GetDpiForWindow(hwnd);
            if (dpi == 0) dpi = 96u;
            int smallCx = Math.Max(16, GetSystemMetricsForDpi(SmCxSmIcon, dpi));
            int smallCy = Math.Max(16, GetSystemMetricsForDpi(SmCySmIcon, dpi));
            int bigCx = Math.Max(32, GetSystemMetricsForDpi(SmCxIcon, dpi));
            int bigCy = Math.Max(32, GetSystemMetricsForDpi(SmCyIcon, dpi));
            string cacheKey = $"{iconPath}|{smallCx}x{smallCy}|{bigCx}x{bigCy}";

            (nint Small, nint Big) handles;
            lock (SharedIconLock)
            {
                if (!SharedIcons.TryGetValue(cacheKey, out handles))
                {
                    nint small = LoadImageW(0, iconPath, ImageIcon, smallCx, smallCy, LrLoadFromFile);
                    nint big = LoadImageW(0, iconPath, ImageIcon, bigCx, bigCy, LrLoadFromFile);
                    handles = (small, big);
                    if (small != 0 || big != 0)
                        SharedIcons[cacheKey] = handles;
                }
            }

            if (handles.Small != 0)
                _ = SendMessageW(hwnd, WmSetIcon, IconSmall, handles.Small);
            if (handles.Big != 0)
                _ = SendMessageW(hwnd, WmSetIcon, IconBig, handles.Big);
        }
        catch (Exception ex) when (ex is System.IO.IOException or ArgumentException or COMException or InvalidOperationException) { }
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    private static void PruneDeadSecondaryGlassOwners()
    {
        ActiveLiveGlassSecondaryWindows.Prune(IsWindow);
        if (TrackedSecondaryWindows.Count == 0) return;
        List<nint>? dead = null;
        foreach (var (hwnd, weakWin) in TrackedSecondaryWindows)
        {
            if (hwnd == 0 || !IsWindow(hwnd) || !weakWin.TryGetTarget(out _))
                (dead ??= []).Add(hwnd);
        }
        if (dead is not null)
        {
            for (int i = 0; i < dead.Count; i++)
                TrackedSecondaryWindows.Remove(dead[i]);
        }
    }

    private static void DownclockOtherSecondaryWindows(nint focusedHwnd)
    {
        if (focusedHwnd == 0) return;
        if (ActiveLiveGlassSecondaryWindows.CopyOtherVisibleHwnds(focusedHwnd, DownclockScratchHwnds) == 0)
            return;

        for (int i = 0; i < DownclockScratchHwnds.Count; i++)
        {
            nint otherHwnd = DownclockScratchHwnds[i];
            if (!TrackedSecondaryWindows.TryGetValue(otherHwnd, out var weakWin)
                || !weakWin.TryGetTarget(out var otherWin)
                || !WindowCaches.TryGetValue(otherWin, out var otherCache)
                || otherCache.IsDetached)
            {
                continue;
            }
            otherCache.IsActive = false;
            otherCache.LiveGlass?.SetWindowActive(false, hasFocusedSibling: true);
        }
        DownclockScratchHwnds.Clear();
    }

    private static bool RegisterActiveLiveGlassSecondary(nint hwnd, Window window, bool isFocused)
    {
        if (hwnd == 0) return false;
        TrackedSecondaryWindows[hwnd] = new WeakReference<Window>(window);
        if (isFocused)
        {
            ActiveLiveGlassSecondaryWindows.SetFocus(hwnd, true);
            DownclockOtherSecondaryWindows(hwnd);
        }
        if (ActiveLiveGlassSecondaryWindows.Contains(hwnd)) return true;
        PruneDeadSecondaryGlassOwners();
        bool registered = ActiveLiveGlassSecondaryWindows.RegisterVisible(hwnd, isFocused);
        if (registered && isFocused)
            DownclockOtherSecondaryWindows(hwnd);
        return registered;
    }

    private static void SyncMainWindowGlassYield(ThemeService? theme = null)
    {
        PruneDeadSecondaryGlassOwners();
        try
        {
            (theme ?? ThemeService.Active).SetSecondaryLiveGlassYield(
                ActiveLiveGlassSecondaryWindows.ShouldYieldMainWindow,
                ActiveLiveGlassSecondaryWindows.HasVisibleSecondary);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or NullReferenceException) { }
    }

    private static bool UnregisterActiveLiveGlassSecondary(nint hwnd, bool removeTracking = false)
    {
        if (hwnd == 0) return false;
        if (removeTracking)
            TrackedSecondaryWindows.Remove(hwnd);
        bool removed = ActiveLiveGlassSecondaryWindows.Unregister(hwnd);
        PruneDeadSecondaryGlassOwners();
        return removed;
    }

    /// <summary>
    /// Resolves a quantized perceptual sRGB luma estimate (0..1) from the active main-window
    /// artwork/theme readability sampler so secondary windows boost translucent glaze opacity
    /// automatically over bright wallpapers without spurious brush rebuilds.
    /// </summary>
    internal static double? ResolveBackdropLuma(ThemeService theme)
    {
        if (!theme.ShowScene || theme.SuppressFollowArtwork || theme.IsHighContrast || theme.Current.LowMemory)
            return null;

        var stats = theme.CurrentReadabilityStats;
        double mean = 0.45 * stats.BannerTitle.MeanLuma
            + 0.35 * stats.BannerCaption.MeanLuma
            + 0.20 * stats.Rail.MeanLuma;
        if (!double.IsFinite(mean))
            return null;
        return Math.Round(Math.Clamp(mean, 0d, 1d) * 20d) / 20d;
    }

    /// <summary>
    /// Evaluates the main window's shared 3-zone TextReadabilityMath policy for a secondary window,
    /// honoring AppearanceSettings.TextReadability (Auto / AlwaysShadow / Off), HighContrast, and LowMemory.
    /// </summary>
    internal static TextReadabilityDecision ComputeSecondaryReadability(
        ThemeService theme,
        SecondaryGlassSurfacePalette palette)
    {
        double? rawLuma = ResolveBackdropLuma(theme);
        double backing = rawLuma ?? (palette.IsLight ? 0.85 : 0.45);
        double glazeLuma = palette.IsLight ? 0.96 : 0.08;
        double glazeAlpha = palette.Panel.A / 255d;
        var effective = TextReadabilityMath.CompositeOver(
            new RegionVisualStats(backing, palette.IsTranslucent ? 0.20 : 0.04),
            glazeLuma,
            glazeAlpha);
        bool lowOpacity = palette.IsTranslucent
            && (theme.Current.Surface < 30 || theme.Current.Tint < 20);

        return TextReadabilityMath.Evaluate(
            theme.Current.TextReadability,
            effective,
            defaultUseDarkInk: palette.IsLight,
            isLowOpacityTranslucent: lowOpacity,
            highContrast: theme.IsHighContrast,
            lowMemory: theme.Current.LowMemory,
            preferWhiteOnDarkGlass: !palette.IsLight,
            darkMode: !palette.IsLight,
            preferDarkOnLight: palette.IsLight);
    }

    /// <summary>
    /// Applies or clears GPU Composition text drop shadows on a secondary window using
    /// the shared TextShadowHelper and the active TextReadabilityDecision.
    /// </summary>
    internal static void ApplyReadabilityTextShadows(
        ref TextShadowHelper? helper,
        Grid hostParent,
        string hostName,
        TextReadabilityDecision decision,
        IReadOnlyList<TextBlock> targets,
        ScrollViewer? scrollViewer = null,
        IReadOnlyList<TextBlock>? scrolledTargets = null,
        int insertIndex = 0)
    {
        if (!decision.UseShadow)
        {
            helper?.Clear();
            return;
        }

        if (helper is null)
        {
            var host = TextShadowHelper.EnsureBehindHost(hostParent, hostName, insertIndex: insertIndex);
            helper = new TextShadowHelper(host, scrollViewer);
        }
        helper.Apply(decision, targets, scrolledTargets);
    }

    /// <summary>
    /// Updates a reusable adaptive edge scrim brush for header/footer chrome over translucent
    /// glass so text retains strong contrast against bright wallpaper highlights.
    /// </summary>
    internal static Brush? UpdateAdaptiveTextScrimBrush(
        ref LinearGradientBrush? cached,
        SecondaryGlassSurfacePalette palette,
        bool bottomToTop = false)
    {
        if (!palette.IsTranslucent)
            return null;

        byte peak = palette.IsLight ? (byte)56 : (byte)96;
        byte mid = palette.IsLight ? (byte)24 : (byte)42;
        byte r = palette.IsLight ? (byte)248 : (byte)10;
        byte g = palette.IsLight ? (byte)250 : (byte)14;
        byte b = palette.IsLight ? (byte)253 : (byte)22;
        var start = bottomToTop ? new Windows.Foundation.Point(0, 1) : new Windows.Foundation.Point(0, 0);
        var end = bottomToTop ? new Windows.Foundation.Point(0, 0) : new Windows.Foundation.Point(0, 1);

        if (cached is null || cached.GradientStops.Count != 3)
        {
            cached = new LinearGradientBrush { StartPoint = start, EndPoint = end };
            cached.GradientStops.Add(new GradientStop { Offset = 0.0, Color = Color.FromArgb(peak, r, g, b) });
            cached.GradientStops.Add(new GradientStop { Offset = 0.55, Color = Color.FromArgb(mid, r, g, b) });
            cached.GradientStops.Add(new GradientStop { Offset = 1.0, Color = Color.FromArgb(0, r, g, b) });
            return cached;
        }

        if (cached.StartPoint != start) cached.StartPoint = start;
        if (cached.EndPoint != end) cached.EndPoint = end;
        SetGradientStopColor(cached.GradientStops[0], Color.FromArgb(peak, r, g, b));
        SetGradientStopColor(cached.GradientStops[1], Color.FromArgb(mid, r, g, b));
        SetGradientStopColor(cached.GradientStops[2], Color.FromArgb(0, r, g, b));
        return cached;
    }

    private static void SetGradientStopColor(GradientStop stop, Color color)
    {
        if (stop.Color != color)
            stop.Color = color;
    }

    internal static ArgbColor ToArgb(Color color) => new(color.A, color.R, color.G, color.B);

    internal static Color ToWinUiColor(ArgbColor color) => Color.FromArgb(color.A, color.R, color.G, color.B);

    internal static void SetBrushColor(SolidColorBrush brush, Color color)
    {
        if (brush.Color != color)
            brush.Color = color;
    }

    internal static void SetBrushColor(SolidColorBrush brush, ArgbColor color) =>
        SetBrushColor(brush, ToWinUiColor(color));

    internal static bool IsLiveGlassAttached(Window? window) =>
        window is not null
        && WindowCaches.TryGetValue(window, out var cache)
        && cache.LiveGlass is { Attached: true };

    internal static WindowMaterialSignature CaptureMaterialSignature(ThemeService theme, Window? window = null) => new(
        IsLight: theme.Mode == ElementTheme.Light,
        Finish: theme.Finish,
        Translucent: theme.Translucent,
        CanvasColor: ToArgb(theme.CanvasColor),
        Surface: theme.Current.Surface,
        Frost: theme.Current.Frost,
        Tint: theme.Current.Tint,
        LiveGlassAttached: IsLiveGlassAttached(window),
        BackdropLuma: ResolveBackdropLuma(theme),
        Refraction: theme.Current.Refraction,
        Saturation: theme.Current.Saturation,
        LiveGlassRequested: theme.Current.RealtimeGlass && !theme.Current.MainWindowOnlyLiveGlass);

    internal static SecondaryThemeSignature CaptureSecondaryThemeSignature(ThemeService theme, Window? window = null) => new(
        Material: CaptureMaterialSignature(theme, window),
        PrimaryColor: ToArgb(ThemeService.Brush("PrimaryBrush").Color),
        SurfaceColor: ToArgb(ThemeService.Brush("SurfaceBrush").Color),
        SideColor: ToArgb(ThemeService.Brush("SideBrush").Color),
        TextPrimaryColor: ToArgb(ThemeService.Brush("TextPrimaryBrush").Color),
        TextSecondaryColor: ToArgb(ThemeService.Brush("TextSecondaryBrush").Color),
        BorderColor: ToArgb(ThemeService.Brush("BorderBrush").Color),
        SelectionColor: ToArgb(ThemeService.Brush("SelectionBrush").Color));

    internal static SecondaryGlassSurfacePalette ComputeSurfacePalette(SecondaryThemeSignature signature) =>
        SecondaryGlassSurfacePalette.Compute(signature);

    /// <summary>
    /// Updates a cached diagonal specular glass rim border brush in-place (zero allocation after first call).
    /// Returns the solid hairline fallback when translucency is disabled.
    /// </summary>
    internal static Brush UpdateGlassRimBrush(
        ref LinearGradientBrush? cached,
        bool translucent,
        bool light,
        SolidColorBrush opaqueFallback)
    {
        if (!translucent)
            return opaqueFallback;

        byte top = light ? (byte)175 : (byte)76;
        byte mid = light ? (byte)72 : (byte)26;
        byte bottom = light ? (byte)128 : (byte)48;

        if (cached is null || cached.GradientStops.Count != 3)
        {
            cached = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0),
                EndPoint = new Windows.Foundation.Point(1, 1)
            };
            cached.GradientStops.Add(new GradientStop { Offset = 0.0, Color = Color.FromArgb(top, 255, 255, 255) });
            cached.GradientStops.Add(new GradientStop { Offset = 0.45, Color = Color.FromArgb(mid, 255, 255, 255) });
            cached.GradientStops.Add(new GradientStop { Offset = 1.0, Color = Color.FromArgb(bottom, 255, 255, 255) });
            return cached;
        }

        SetGradientStopColor(cached.GradientStops[0], Color.FromArgb(top, 255, 255, 255));
        SetGradientStopColor(cached.GradientStops[1], Color.FromArgb(mid, 255, 255, 255));
        SetGradientStopColor(cached.GradientStops[2], Color.FromArgb(bottom, 255, 255, 255));
        return cached;
    }

    /// <summary>
    /// Synchronizes a standalone secondary window's DWM backdrop and optional per-HWND wall_glass.dll
    /// DComp realtime liquid glass layer. Call <see cref="SuspendForHide"/> on reusable HideForReuse
    /// paths (zero DComp/DXGI teardown+recreate churn) and <see cref="Detach"/> on permanent Closed.
    /// </summary>
    internal static void Sync(
        Window window,
        Panel root,
        ref SystemBackdrop? backdrop,
        Action? onLiveGlassChanged = null,
        bool enableLiveGlass = true)
    {
        var theme = ThemeService.Active;
        var cache = WindowCaches.GetOrCreateValue(window);
        cache.IsDetached = false;
        cache.IsSuspended = false;
        cache.LiveGlassEnabled = enableLiveGlass;
        if (!cache.BorderDisabled)
        {
            WindowChrome.DisableBorder(window);
            cache.BorderDisabled = true;
        }
        if (onLiveGlassChanged is not null)
            cache.OnLiveGlassStateChanged = onLiveGlassChanged;

        bool light = theme.Mode == ElementTheme.Light;
        var finish = theme.Finish;
        nint hwnd = cache.Hwnd != 0 ? cache.Hwnd : WinRT.Interop.WindowNative.GetWindowHandle(window);
        cache.Hwnd = hwnd;
        EnsureLifecycleHooks(window, root, cache);

        bool isMinimizedOrHidden = IsMinimizedOrHidden(window, hwnd);
        bool isForeground = hwnd != 0 && GetForegroundWindow() == hwnd;
        if (isForeground)
            cache.IsActive = true;

        bool wantsLiveGlass = enableLiveGlass
            && finish == WindowFinish.Glass
            && theme.Translucent
            && theme.Current.RealtimeGlass
            && !theme.Current.MainWindowOnlyLiveGlass
            && DesktopGlass.Available;

        bool live = false;
        DesktopGlass? glassToStopAfterBackdropSwap = null;
        if (wantsLiveGlass && !isMinimizedOrHidden && RegisterActiveLiveGlassSecondary(hwnd, window, isFocused: cache.IsActive))
        {
            var glass = EnsureLiveGlass(window, root, cache);
            if (!DesktopGlassWatchPolicy.ShouldApplySecondaryLookInSync(cache.IsActive, glass.Attached))
            {
                // Already attached & unfocused (e.g. MainWindow is foreground during ThemeChanged):
                // never clobber rf-glass's process-global LookParams from an unfocused secondary window.
                // Defer secondary LookParams resync until Activated and keep its watcher parked.
                cache.LookInvalidatedByMain = true;
                glass.InvalidateAppliedCache();
                glass.SetWindowActive(false, hasFocusedSibling: ActiveLiveGlassSecondaryWindows.HasFocusedSibling(hwnd));
                glass.ReleaseRestoreGuardIfVisible(theme.Animations);
                SyncMainWindowGlassYield(theme);
                live = glass.Status > 0;
            }
            else
            {
                var secondaryLook = SecondaryGlassLook.Compute(theme.Current, light);
                // Attach/resume secondary first with freeze-when-behind enabled so rf-glass keeps the
                // D3D11 device warm and automatically freezes covered/behind MainWindow without
                // destroying or recreating MainWindow's SwapChain/DComp target.
                bool applied = glass.Apply(
                    window,
                    theme.Current,
                    light,
                    preserveProcessFreeze: true,
                    lookOverride: secondaryLook,
                    forceFreezeBehind: true,
                    animationsEnabled: theme.Animations);
                if (applied)
                {
                    cache.LookInvalidatedByMain = false;
                    if (!cache.IsActive)
                    {
                        theme.NotifySecondaryGlassLookApplied();
                        glass.SetWindowActive(false, hasFocusedSibling: ActiveLiveGlassSecondaryWindows.HasFocusedSibling(hwnd));
                    }
                    SyncMainWindowGlassYield(theme);
                    live = glass.Status > 0;
                }
                else
                {
                    UnregisterActiveLiveGlassSecondary(hwnd);
                    SyncMainWindowGlassYield(theme);
                }
            }
        }
        else if (wantsLiveGlass && isMinimizedOrHidden)
        {
            cache.IsSuspended = true;
            cache.LiveGlass?.Suspend();
            cache.LiveGlass?.ArmRestoreExclusionGuard();
            UnregisterActiveLiveGlassSecondary(hwnd);
            SyncMainWindowGlassYield(theme);
            live = cache.LiveGlass is { Status: > 0 };
        }
        else
        {
            if (cache.LiveGlass is { } existingGlass)
                glassToStopAfterBackdropSwap = existingGlass;
            UnregisterActiveLiveGlassSecondary(hwnd);
            SyncMainWindowGlassYield(theme);
        }

        var signature = CaptureMaterialSignature(theme, window);
        if (cache.LastSignature == signature
            && glassToStopAfterBackdropSwap is null
            && ReferenceEquals(window.SystemBackdrop, backdrop)
            && root.RequestedTheme == theme.Mode
            && cache.OwnedRootBrush is not null
            && ReferenceEquals(root.Background, cache.OwnedRootBrush))
        {
            return;
        }

        if (root.RequestedTheme != theme.Mode)
            root.RequestedTheme = theme.Mode;

        SystemBackdrop? next = null;
        try
        {
            if (finish == WindowFinish.Glass && live)
            {
                // Live wall_glass.dll draws its own DComp target behind WinUI; use transparent underlay
                // so it never composites an opaque acrylic slab over the refracted desktop.
                next = backdrop as GlassUnderlay ?? (cache.CachedUnderlay ??= new GlassUnderlay());
            }
            else if (finish == WindowFinish.Mica && MicaController.IsSupported())
            {
                next = backdrop as MicaBackdrop ?? new MicaBackdrop();
            }
            else if (finish is WindowFinish.Acrylic or WindowFinish.Glass or WindowFinish.Blur)
            {
                if (DesktopAcrylicController.IsSupported())
                {
                    var frosted = backdrop as FrostedBackdrop ?? (cache.CachedFrosted ??= new FrostedBackdrop());
                    frosted.Configure(theme.Current, theme.CanvasColor, light);
                    next = frosted;
                }
                else
                {
                    finish = WindowFinish.Solid;
                }
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            if (live)
            {
                cache.LiveGlass?.Stop(true);
                live = false;
            }
            try
            {
                if (finish is WindowFinish.Acrylic or WindowFinish.Glass or WindowFinish.Blur
                    && DesktopAcrylicController.IsSupported())
                {
                    var frosted = backdrop as FrostedBackdrop ?? (cache.CachedFrosted ??= new FrostedBackdrop());
                    frosted.Configure(theme.Current, theme.CanvasColor, light);
                    next = frosted;
                }
                else
                {
                    next = null;
                    finish = WindowFinish.Solid;
                }
            }
            catch (Exception fallbackEx) when (fallbackEx is COMException or InvalidOperationException)
            {
                next = null;
                finish = WindowFinish.Solid;
            }
        }

        if (!ReferenceEquals(backdrop, next) || !ReferenceEquals(window.SystemBackdrop, next))
        {
            try { window.SystemBackdrop = next; }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
                cache.LiveGlass?.Stop(true);
                next = null;
                finish = WindowFinish.Solid;
                live = false;
            }
            backdrop = next;
        }

        // Swap to FrostedBackdrop / Solid BEFORE stopping native DComp glass so transitioning
        // out of live glass (e.g. enabling MainWindowOnlyLiveGlass) never flashes a black frame.
        glassToStopAfterBackdropSwap?.Stop();

        signature = signature with { LiveGlassAttached = live };
        var targetColor = ToWinUiColor(signature.ComputeRootBackgroundColor(finish, liveGlassAttached: live));
        if (cache.OwnedRootBrush is { } owned && ReferenceEquals(root.Background, owned))
        {
            SetBrushColor(owned, targetColor);
        }
        else
        {
            var brush = new SolidColorBrush(targetColor);
            cache.OwnedRootBrush = brush;
            root.Background = brush;
        }

        cache.LastSignature = signature;
    }

    private static bool IsDesktopAcrylicSupportedSafe()
    {
        try { return DesktopAcrylicController.IsSupported(); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or DllNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// Synchronizes a transient floating overlay window (e.g. <see cref="ToastNotificationWindow"/>)
    /// with a clean neutral frosted dark/light surface instead of <c>artworkTint</c>-derived
    /// <c>CanvasColor</c> or live <c>wall_glass.dll</c> capture.
    /// </summary>
    internal static void SyncNeutralOverlay(Window window, Panel root, ref SystemBackdrop? backdrop)
    {
        var theme = ThemeService.Active;
        var cache = WindowCaches.GetOrCreateValue(window);
        cache.IsDetached = false;
        cache.IsSuspended = false;
        cache.LiveGlassEnabled = false;
        if (!cache.BorderDisabled)
        {
            WindowChrome.DisableBorder(window);
            cache.BorderDisabled = true;
        }

        nint hwnd = cache.Hwnd != 0 ? cache.Hwnd : WinRT.Interop.WindowNative.GetWindowHandle(window);
        cache.Hwnd = hwnd;

        bool light = theme.Mode == ElementTheme.Light;
        bool highContrast = theme.IsHighContrast;
        bool translucent = theme.Translucent && !highContrast && !theme.Current.LowMemory;
        bool acrylicSupported = translucent && IsDesktopAcrylicSupportedSafe();
        var hcBg = ToArgb(ThemeService.Brush("BackgroundBrush").Color);

        var style = ToastSurfaceStyle.Compute(
            isLight: light,
            translucent: translucent,
            highContrast: highContrast,
            acrylicSupported: acrylicSupported,
            frost: theme.Current.Frost,
            tint: theme.Current.Tint,
            highContrastBackground: hcBg);

        if (root.RequestedTheme != theme.Mode)
            root.RequestedTheme = theme.Mode;

        SystemBackdrop? next = null;
        if (style.UseFrostedBackdrop)
        {
            try
            {
                var frosted = backdrop as FrostedBackdrop ?? (cache.CachedFrosted ??= new FrostedBackdrop());
                var neutralPrefs = theme.Current with
                {
                    Finish = style.BackdropFinish,
                    Frost = style.BackdropFrost,
                    Tint = style.BackdropTint
                };
                frosted.Configure(neutralPrefs, ToWinUiColor(style.BackdropBaseColor), light);
                next = frosted;
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
                next = null;
                style = ToastSurfaceStyle.Compute(
                    isLight: light,
                    translucent: false,
                    highContrast: highContrast,
                    acrylicSupported: false,
                    frost: theme.Current.Frost,
                    tint: theme.Current.Tint,
                    highContrastBackground: hcBg);
            }
        }

        if (!ReferenceEquals(backdrop, next) || !ReferenceEquals(window.SystemBackdrop, next))
        {
            try { window.SystemBackdrop = next; }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
                next = null;
                style = ToastSurfaceStyle.Compute(
                    isLight: light,
                    translucent: false,
                    highContrast: highContrast,
                    acrylicSupported: false,
                    frost: theme.Current.Frost,
                    tint: theme.Current.Tint,
                    highContrastBackground: hcBg);
            }
            backdrop = next;
        }

        var targetColor = ToWinUiColor(style.RootBackgroundColor);
        if (cache.OwnedRootBrush is { } owned && ReferenceEquals(root.Background, owned))
        {
            SetBrushColor(owned, targetColor);
        }
        else
        {
            var brush = new SolidColorBrush(targetColor);
            cache.OwnedRootBrush = brush;
            root.Background = brush;
        }
    }

    private static DesktopGlass EnsureLiveGlass(Window window, Panel root, WindowMaterialCache cache)
    {
        if (cache.LiveGlass is { } existing)
            return existing;

        var glass = new DesktopGlass();
        var weakWindow = new WeakReference<Window>(window);
        var weakRoot = new WeakReference<Panel>(root);
        var weakCache = new WeakReference<WindowMaterialCache>(cache);

        Action handler = () =>
        {
            if (!weakWindow.TryGetTarget(out var w)
                || !weakRoot.TryGetTarget(out var r)
                || !weakCache.TryGetTarget(out var c)
                || c.IsDetached
                || c.IsSuspended)
            {
                return;
            }

            var dispatcher = r.DispatcherQueue;
            if (dispatcher is null)
                return;

            dispatcher.TryEnqueue(() =>
            {
                if (c.IsDetached || c.IsSuspended || !weakWindow.TryGetTarget(out var targetWin) || !weakRoot.TryGetTarget(out var targetRoot))
                    return;

                try
                {
                    // Clear cached signature so both Sync and the window's theme handler observe the new live-glass state.
                    c.LastSignature = null;
                    if (c.LiveGlass is { Attached: false, Status: < 0 })
                    {
                        UnregisterActiveLiveGlassSecondary(c.Hwnd);
                        SyncMainWindowGlassYield();
                    }
                    if (c.OnLiveGlassStateChanged is { } callback)
                    {
                        callback();
                    }
                    else
                    {
                        SystemBackdrop? current = targetWin.SystemBackdrop;
                        Sync(targetWin, targetRoot, ref current);
                    }
                }
                catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
            });
        };

        glass.Changed += handler;
        cache.LiveGlass = glass;
        cache.LiveGlassChangedHandler = handler;

        if (cache.MainLookAppliedHandler is null)
        {
            Action mainLookHandler = () =>
            {
                if (!weakCache.TryGetTarget(out var c) || c.IsDetached) return;
                c.LookInvalidatedByMain = true;
                c.LiveGlass?.InvalidateAppliedCache();
            };
            ThemeService.Active.MainGlassLookApplied += mainLookHandler;
            cache.MainLookAppliedHandler = mainLookHandler;
        }

        return glass;
    }

    private static bool IsMinimizedOrHidden(Window window, nint hwnd)
    {
        try
        {
            if (window.AppWindow is { } appWindow)
            {
                if (!appWindow.IsVisible)
                    return true;
                if (appWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized })
                    return true;
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
        return hwnd != 0 && IsIconic(hwnd);
    }

    private static void EnsureLifecycleHooks(Window window, Panel root, WindowMaterialCache cache)
    {
        var weakWindow = new WeakReference<Window>(window);
        var weakRoot = new WeakReference<Panel>(root);
        var weakCache = new WeakReference<WindowMaterialCache>(cache);

        if (cache.ActivatedHandler is null)
        {
            Windows.Foundation.TypedEventHandler<object, WindowActivatedEventArgs> onActivated = (_, args) =>
            {
                if (!weakCache.TryGetTarget(out var c) || c.IsDetached
                    || !weakWindow.TryGetTarget(out var w) || !weakRoot.TryGetTarget(out var r))
                    return;

                bool active = args.WindowActivationState != WindowActivationState.Deactivated;
                c.IsActive = active;
                nint hwnd = c.Hwnd;
                if (hwnd == 0) return;

                if (!active)
                {
                    ActiveLiveGlassSecondaryWindows.SetFocus(hwnd, isFocused: false);
                    c.LiveGlass?.SetWindowActive(false, hasFocusedSibling: ActiveLiveGlassSecondaryWindows.HasFocusedSibling(hwnd));
                    SyncMainWindowGlassYield();
                    return;
                }

                if (c.IsSuspended || IsMinimizedOrHidden(w, hwnd))
                    return;

                var theme = ThemeService.Active;
                bool wantsLive = c.LiveGlassEnabled
                    && theme.Finish == WindowFinish.Glass
                    && theme.Translucent
                    && theme.Current.RealtimeGlass
                    && !theme.Current.MainWindowOnlyLiveGlass
                    && DesktopGlass.Available;
                if (!wantsLive)
                    return;

                if (c.LookInvalidatedByMain || c.LiveGlass is null || !c.LiveGlass.Attached)
                {
                    var g = EnsureLiveGlass(w, r, c);
                    bool light = theme.Mode == ElementTheme.Light;
                    var secondaryLook = SecondaryGlassLook.Compute(theme.Current, light);
                    if (g.Apply(w, theme.Current, light, preserveProcessFreeze: true, lookOverride: secondaryLook, forceFreezeBehind: true, animationsEnabled: theme.Animations))
                    {
                        c.LookInvalidatedByMain = false;
                        RegisterActiveLiveGlassSecondary(hwnd, w, isFocused: true);
                    }
                    else
                    {
                        UnregisterActiveLiveGlassSecondary(hwnd);
                    }
                }
                else
                {
                    // Returning focus from an external app or sibling window: read-only status sync with zero GPU re-blur.
                    RegisterActiveLiveGlassSecondary(hwnd, w, isFocused: true);
                    c.LiveGlass.SetWindowActive(true);
                    if (!c.LiveGlass.Attached && c.LiveGlass.Status < 0)
                        UnregisterActiveLiveGlassSecondary(hwnd);
                }
                SyncMainWindowGlassYield(theme);
            };
            window.Activated += onActivated;
            cache.ActivatedHandler = onActivated;
        }

        if (cache.AppWindowChangedHandler is null)
        {
            try
            {
                if (window.AppWindow is { } appWindow)
                {
                    Windows.Foundation.TypedEventHandler<AppWindow, AppWindowChangedEventArgs> onChanged = (sender, args) =>
                    {
                        if (!args.DidVisibilityChange && !args.DidPresenterChange) return;
                        if (!weakCache.TryGetTarget(out var c) || c.IsDetached
                            || !weakWindow.TryGetTarget(out var w) || !weakRoot.TryGetTarget(out var r))
                            return;

                        // Coalesce minimize/restore/hide transitions onto the UI dispatcher so rapid
                        // Maximize <-> Restore <-> Minimize bursts never re-enter WinRT AppWindow.Changed
                        // synchronously during WM_SIZE / SC_MINIMIZE / SC_RESTORE.
                        if (Interlocked.Exchange(ref c.VisibilitySyncQueued, 1) != 0)
                            return;

                        bool enqueued = false;
                        try
                        {
                            var dispatcher = r.DispatcherQueue;
                            if (dispatcher is not null)
                            {
                                enqueued = dispatcher.TryEnqueue(() =>
                                {
                                    Interlocked.Exchange(ref c.VisibilitySyncQueued, 0);
                                    if (c.IsDetached
                                        || !weakWindow.TryGetTarget(out var targetWin)
                                        || !weakRoot.TryGetTarget(out var targetRoot))
                                    {
                                        return;
                                    }

                                    try
                                    {
                                        bool minimizedOrHidden = IsMinimizedOrHidden(targetWin, c.Hwnd);
                                        if (minimizedOrHidden)
                                        {
                                            if (!c.IsSuspended)
                                                SuspendForHide(targetWin);
                                        }
                                        else if (c.IsSuspended && c.LiveGlassEnabled)
                                        {
                                            bool wasLive = c.LiveGlass is { Attached: true };
                                            c.IsSuspended = false;
                                            c.LastSignature = null;
                                            SystemBackdrop? current = targetWin.SystemBackdrop;
                                            Sync(targetWin, targetRoot, ref current, enableLiveGlass: c.LiveGlassEnabled);
                                            bool nowLive = c.LiveGlass is { Attached: true };
                                            if (wasLive != nowLive && c.OnLiveGlassStateChanged is { } callback)
                                                callback();
                                        }
                                    }
                                    catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
                                });
                            }
                        }
                        catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException)
                        {
                            enqueued = false;
                        }

                        if (!enqueued)
                            Interlocked.Exchange(ref c.VisibilitySyncQueued, 0);
                    };
                    appWindow.Changed += onChanged;
                    cache.AppWindowChangedHandler = onChanged;
                }
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
        }
    }

    /// <summary>
    /// Non-destructively suspends a reusable secondary window's glass watcher and releases MainWindow's
    /// live-glass yield when hiding via AppWindow.Hide(). Keeps SystemBackdrop and native rf-glass
    /// DComp/DXGI targets warm so show/hide reuse cycles do not leak Composition/Mutant/ALPC/Section
    /// handles (rf-glass automatically skips hidden HWNDs and trims idle capture sessions/pyramids).
    /// Always call <see cref="Detach"/> on permanent window Closed.
    /// </summary>
    internal static void SuspendForHide(Window window)
    {
        nint hwnd = 0;
        if (WindowCaches.TryGetValue(window, out var cache))
        {
            hwnd = cache.Hwnd;
            cache.IsSuspended = true;
            cache.IsActive = false;
            cache.LiveGlass?.Suspend();
            cache.LiveGlass?.ArmRestoreExclusionGuard();
        }

        if (hwnd == 0)
        {
            try { hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window); }
            catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
        }
        UnregisterActiveLiveGlassSecondary(hwnd);
        SyncMainWindowGlassYield();
    }

    /// <summary>
    /// Safely detaches this secondary window's wall_glass.dll DComp target and clears SystemBackdrop.
    /// Call on permanent window Closed (never on HideForReuse). Never affects MainWindow or any other attached window.
    /// </summary>
    internal static void Detach(Window window, ref SystemBackdrop? backdrop)
    {
        // Detach SystemBackdrop BEFORE stopping wall_glass.dll so GlassUnderlay never loses its native target mid-frame.
        try { window.SystemBackdrop = null; }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
        backdrop = null;

        nint hwnd = 0;
        if (WindowCaches.TryGetValue(window, out var cache))
        {
            hwnd = cache.Hwnd;
            cache.IsDetached = true;
            cache.IsSuspended = true;
            cache.IsActive = false;
            cache.OnLiveGlassStateChanged = null;
            if (cache.ActivatedHandler is { } actHandler)
            {
                try { window.Activated -= actHandler; }
                catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
                cache.ActivatedHandler = null;
            }
            if (cache.AppWindowChangedHandler is { } changedHandler)
            {
                try
                {
                    if (window.AppWindow is { } appWindow)
                        appWindow.Changed -= changedHandler;
                }
                catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
                cache.AppWindowChangedHandler = null;
            }
            if (cache.MainLookAppliedHandler is { } mainLookHandler)
            {
                try { ThemeService.Active.MainGlassLookApplied -= mainLookHandler; }
                catch (Exception ex) when (ex is COMException or InvalidOperationException or NullReferenceException) { }
                cache.MainLookAppliedHandler = null;
            }
            if (cache.LiveGlass is { } glass)
            {
                if (cache.LiveGlassChangedHandler is { } handler)
                    glass.Changed -= handler;
                glass.Stop();
            }
            cache.LiveGlass = null;
            cache.LiveGlassChangedHandler = null;
            cache.CachedFrosted = null;
            cache.CachedUnderlay = null;
            cache.OwnedRootBrush = null;
            cache.LastSignature = null;
            cache.LastTitleBarForeground = null;
            cache.Hwnd = 0;
            WindowCaches.Remove(window);
        }

        if (hwnd == 0)
        {
            try { hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window); }
            catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
        }
        UnregisterActiveLiveGlassSecondary(hwnd, removeTracking: true);
        SyncMainWindowGlassYield();
    }

    internal static SolidColorBrush CreateCardBrush(ThemeService theme, bool subtle = false)
    {
        var signature = CaptureSecondaryThemeSignature(theme);
        var palette = ComputeSurfacePalette(signature);
        return new SolidColorBrush(ToWinUiColor(subtle ? palette.PanelSubtle : palette.Card));
    }

    internal static void ApplyTitleBarColors(Window window, Color foreground)
    {
        try
        {
            if (!AppWindowTitleBar.IsCustomizationSupported()) return;
            var cache = WindowCaches.GetOrCreateValue(window);
            if (cache.LastTitleBarForeground == foreground) return;

            var bar = window.AppWindow.TitleBar;
            bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = Colors.Transparent;
            bar.ButtonForegroundColor = foreground;
            bar.ButtonHoverForegroundColor = foreground;
            bar.ButtonPressedForegroundColor = foreground;
            bar.ButtonHoverBackgroundColor = Color.FromArgb(34, foreground.R, foreground.G, foreground.B);
            bar.ButtonPressedBackgroundColor = Color.FromArgb(56, foreground.R, foreground.G, foreground.B);
            cache.LastTitleBarForeground = foreground;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
    }

    /// <summary>
    /// Clears custom title-bar passthrough regions and restores default title-bar state while the HWND
    /// is still live. Call from AppWindow.Closing (when !args.Cancel), never from Window.Closed;
    /// mutating TitleBar or setting Content = null during Window.Closed can trigger WinUI 0xc000027b.
    /// </summary>
    internal static void ClearTitleBarSafely(Window window)
    {
        try
        {
            if (window.AppWindow is { } appWindow)
            {
                InputNonClientPointerSource.GetForWindowId(appWindow.Id)
                    .SetRegionRects(NonClientRegionKind.Passthrough, []);
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException) { }

        try { window.SetTitleBar(null); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException) { }

        try { window.ExtendsContentIntoTitleBar = false; }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException) { }

        try
        {
            if (AppWindowTitleBar.IsCustomizationSupported())
                window.AppWindow.TitleBar.ResetToDefault();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException) { }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);

    private const int GwlExStyle = -20;
    private const nint WsExNoActivate = 0x08000000;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const int SwShowNoActivate = 4;
    private const int SwRestore = 9;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr64(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr64(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    /// <summary>
    /// Shows a window without activating it or stealing foreground focus (used by isolated smoke launches).
    /// Applies WS_EX_NOACTIVATE so even WinUI 3 UIA peers (e.g. TextBox ValuePattern) cannot pull OS focus.
    /// </summary>
    internal static void ShowNoActivate(Window? window)
    {
        if (window is null) return;
        nint hwnd = 0;
        try { hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { }

        if (hwnd != 0)
        {
            nint exStyle = GetWindowLongPtr64(hwnd, GwlExStyle);
            if ((exStyle & WsExNoActivate) == 0)
            {
                _ = SetWindowLongPtr64(hwnd, GwlExStyle, exStyle | WsExNoActivate);
                _ = SetWindowPos(hwnd, 0, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
            }
        }

        try
        {
            if (window.AppWindow is { } appWindow)
                appWindow.Show(activateWindow: false);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { }

        if (hwnd != 0)
            _ = ShowWindow(hwnd, SwShowNoActivate);
    }

    /// <summary>
    /// Reliably restores (if minimized), activates, and brings a WinUI Window to the top of the Z-order.
    /// Avoids the WinUI Window.Activate() pitfall where minimized or occluded windows remain behind the caller.
    /// Respects <see cref="SmokeLaunchOptions.NoFocusSteal"/> so isolated UI tests never steal focus.
    /// </summary>
    internal static void BringToFront(Window? window)
    {
        if (window is null) return;
        if (SmokeLaunchOptions.Current.NoFocusSteal)
        {
            ShowNoActivate(window);
            return;
        }
        try
        {
            if (window.AppWindow?.Presenter is OverlappedPresenter presenter
                && presenter.State == OverlappedPresenterState.Minimized)
            {
                presenter.Restore();
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { }

        nint hwnd = 0;
        try { hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { }

        if (hwnd != 0)
        {
            if (IsIconic(hwnd))
                _ = ShowWindow(hwnd, SwRestore);
        }

        try { window.Activate(); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { }

        if (hwnd != 0)
        {
            _ = BringWindowToTop(hwnd);
            _ = SetForegroundWindow(hwnd);
        }
    }

    internal static void PositionSecondaryWindow(
        Window secondary,
        Window? owner,
        int preferredWidthDip,
        int preferredHeightDip,
        int minWidthDip,
        int minHeightDip)
    {
        try
        {
            var referenceWindow = owner ?? secondary;
            var display = DisplayArea.GetFromWindowId(referenceWindow.AppWindow.Id, DisplayAreaFallback.Nearest);
            var work = display.WorkArea;
            var workBounds = new WindowPlacementMath.Bounds(work.X, work.Y, work.Width, work.Height);

            nint dpiHwnd = WinRT.Interop.WindowNative.GetWindowHandle(referenceWindow);
            uint dpi = dpiHwnd != 0 ? GetDpiForWindow(dpiHwnd) : 96u;
            double scale = Math.Max(1.0, (dpi > 0 ? dpi : 96u) / 96.0);

            WindowPlacementMath.Bounds? ownerBounds = null;
            if (owner is not null)
            {
                var pos = owner.AppWindow.Position;
                var size = owner.AppWindow.Size;
                if (size.Width > 0 && size.Height > 0)
                    ownerBounds = new WindowPlacementMath.Bounds(pos.X, pos.Y, size.Width, size.Height);
            }

            var placed = WindowPlacementMath.SecondaryWindow(
                workBounds,
                ownerBounds,
                preferredWidth: (int)Math.Round(preferredWidthDip * scale),
                preferredHeight: (int)Math.Round(preferredHeightDip * scale),
                minWidth: (int)Math.Round(minWidthDip * scale),
                minHeight: (int)Math.Round(minHeightDip * scale),
                cascadeX: (int)Math.Round(44 * scale),
                cascadeY: (int)Math.Round(36 * scale));

            secondary.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(placed.X, placed.Y, placed.Width, placed.Height));
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            secondary.AppWindow.Resize(new Windows.Graphics.SizeInt32(preferredWidthDip, preferredHeightDip));
        }
    }
}
