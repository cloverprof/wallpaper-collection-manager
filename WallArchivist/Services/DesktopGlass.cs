using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;

namespace WallArchivist.Services;

// rf-glass puts its DComp target behind WinUI. A transparent system backdrop allows
// the two targets to be composited without capturing the XAML window inside itself.
internal sealed class GlassUnderlay : SystemBackdrop
{
    [ThreadStatic]
    private static Windows.UI.Composition.Compositor? s_sharedCompositor;
    private Windows.UI.Composition.CompositionColorBrush? _brush;

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop target, XamlRoot root)
    {
        if (target is null || root is null) return;
        base.OnTargetConnected(target, root);
        // A cold start in live mode hasn't created the system queue that Acrylic
        // normally sets up. WinUI's DispatcherQueue owns its lifetime on this thread.
        Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().EnsureSystemDispatcherQueue();
        var compositor = s_sharedCompositor ??= new Windows.UI.Composition.Compositor();
        _brush?.Dispose();
        _brush = compositor.CreateColorBrush(Microsoft.UI.Colors.Transparent);
        target.SystemBackdrop = _brush;
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(
        ICompositionSupportsSystemBackdrop target,
        XamlRoot xamlRoot)
    {
        // Intentional no-op (do not call base): GlassUnderlay paints a constant transparent brush
        // behind wall_glass.dll and needs no SystemBackdropConfiguration updates. In WinAppSDK 1.8,
        // flipping RequestedTheme while a Flyout is open can invoke this callback with a transient
        // or detached target, causing SystemBackdrop's base implementation to throw E_INVALIDARG ("target").
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop target)
    {
        if (target is not null)
        {
            try { target.SystemBackdrop = null; }
            catch (Exception ex) when (ex is ArgumentException or COMException or InvalidOperationException or ObjectDisposedException) { }
        }
        try { _brush?.Dispose(); }
        catch (Exception ex) when (ex is ArgumentException or COMException or InvalidOperationException or ObjectDisposedException) { }
        _brush = null;
        if (target is not null)
        {
            try { base.OnTargetDisconnected(target); }
            catch (Exception ex) when (ex is ArgumentException or COMException or InvalidOperationException or ObjectDisposedException) { }
        }
    }
}

internal sealed class DesktopGlass
{
    private const string Module = "wall_glass.dll";
    internal static readonly bool Available = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
        && RuntimeInformation.ProcessArchitecture == Architecture.X64 && File.Exists(Path.Combine(AppContext.BaseDirectory, Module));
    private readonly DesktopGlassSessionState _state = new();
    private readonly DesktopGlassRestoreExclusionGuard _restoreGuard = new();
    private DispatcherTimer? _watch;
    private DispatcherTimer? _restoreGuardTimer;
    private bool _windowActive = true;
    private bool _lastAnimationsEnabled = true;
    internal event Action? Changed;
    internal bool Attached => _state.Attached;
    internal bool WatchParked => _state.WatchParked;
    internal int Status => _state.ReportedStatus;

    internal bool Apply(
        Window window,
        AppearanceSettings settings,
        bool day,
        bool preserveProcessFreeze = false,
        SecondaryGlassLook? lookOverride = null,
        bool forceFreezeBehind = false,
        bool animationsEnabled = true)
    {
        if (!Available || _state.Failed) return false;
        _lastAnimationsEnabled = animationsEnabled;
        var handle = WindowNative.GetWindowHandle(window);
        try
        {
            var key = DesktopGlassApplyKey.Create(
                handle,
                day,
                lookOverride?.Frost ?? settings.Frost,
                lookOverride?.Tint ?? settings.Tint,
                lookOverride?.Refraction ?? settings.Refraction,
                lookOverride?.Saturation ?? settings.Saturation,
                settings.FreezeBehind || forceFreezeBehind,
                _state.Status,
                preserveProcessFreeze || forceFreezeBehind);

            // Skip redundant wa_glass_apply calls on ThemeChanged/Sync storms: rf-glass's
            // set_dark unconditionally marks the window stale and forces a full GPU blur + readback.
            if (_state.ShouldSkipApply(key))
            {
                if (IsWindowVisible(handle) && !IsIconic(handle))
                    LiveGlassOverlayExclusion.SetGlassHostActive(handle, active: true);
                if (_restoreGuard.IsArmed && !_restoreGuard.ReleasePending && IsWindowVisible(handle) && !IsIconic(handle))
                    HandleRestoreGuardOnResume(handle, wa_glass_status(handle), animationsEnabled);
                return true;
            }

            if (wa_glass_apply(handle, key.Dark, key.Frost, key.Tint, key.Bend, key.Saturation, key.Freeze) < 0)
            {
                Stop(true);
                return false;
            }
            _state.RecordApplySuccess(key, out bool isNewWindow, out bool wasSuspended);
            if (!isNewWindow && wasSuspended)
            {
                int nativeStatus = wa_glass_status(handle);
                if (!_state.SyncNativeStatusOnResume(nativeStatus, out nint detachedWindow))
                {
                    ClearRestoreGuardNow();
                    StopWatch();
                    LiveGlassOverlayExclusion.SetGlassHostActive(detachedWindow, active: false);
                    TryDetachNative(detachedWindow);
                    return false;
                }
                HandleRestoreGuardOnResume(handle, _state.Status, animationsEnabled);
            }
            else if (_restoreGuard.IsArmed && !_restoreGuard.ReleasePending && IsWindowVisible(handle) && !IsIconic(handle))
            {
                HandleRestoreGuardOnResume(handle, wa_glass_status(handle), animationsEnabled);
            }
            LiveGlassOverlayExclusion.SetGlassHostActive(handle, active: true);
            bool isForeground = GetForegroundWindow() == handle;
            _windowActive = isForeground;
            if (!isNewWindow && !wasSuspended)
            {
                if (_watch is null && !ShouldParkCurrentWatch(handle, _state.Status, isForeground))
                    EnsureWatchStarted(DesktopGlassWatchPolicy.ComputeIntervalMs(_state.Status, isForeground));
                return true;
            }
            if (ShouldParkCurrentWatch(handle, _state.Status, isForeground))
            {
                StopWatch();
                _state.ParkWatch();
            }
            else
            {
                EnsureWatchStarted(DesktopGlassWatchPolicy.ComputeIntervalMs(_state.Status, isForeground));
            }
            return true;
        }
        catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            System.Diagnostics.Debug.WriteLine(e);
            Stop(true);
            return false;
        }
    }

    internal void InvalidateAppliedCache() => _state.InvalidateAppliedCache();

    /// <summary>
    /// Parks steady-state polling when the window loses focus, is occluded, or yields to a
    /// focused sibling glass window, and wakes immediately on reactivation with a read-only
    /// <c>wa_glass_status</c> check (zero GPU re-blur).
    /// </summary>
    internal void SetWindowActive(bool active, bool hasFocusedSibling = false)
    {
        _windowActive = active;
        nint window = _state.Window;
        if (window == 0 || _state.Failed || _state.Suspended) return;

        if (!active)
        {
            if (ShouldParkCurrentWatch(window, _state.Status, isActive: false, hasFocusedSibling))
            {
                StopWatch();
                _state.ParkWatch();
            }
            else if (_watch is not null)
            {
                SetWatchInterval(DesktopGlassWatchPolicy.ComputeIntervalMs(_state.Status, isForeground: false));
            }
            return;
        }

        if (_state.WatchParked)
        {
            int state = wa_glass_status(window);
            bool handled = _state.ResumeWatch(state, out bool statusChanged, out bool failedNow, out nint detachedWindow);
            if (failedNow)
            {
                ClearRestoreGuardNow();
                StopWatch();
                LiveGlassOverlayExclusion.SetGlassHostActive(detachedWindow, active: false);
                TryDetachNative(detachedWindow);
                Changed?.Invoke();
                return;
            }
            if (IsWindowVisible(window) && !IsIconic(window))
            {
                LiveGlassOverlayExclusion.SetGlassHostActive(window, active: true);
                if (_restoreGuard.IsArmed && !_restoreGuard.ReleasePending)
                    HandleRestoreGuardOnResume(window, state, _lastAnimationsEnabled);
            }
            EnsureWatchStarted(DesktopGlassWatchPolicy.ComputeIntervalMs(_state.Status, isForeground: true));
            if (handled && statusChanged)
                Changed?.Invoke();
            return;
        }

        if (IsWindowVisible(window) && !IsIconic(window))
        {
            LiveGlassOverlayExclusion.SetGlassHostActive(window, active: true);
            if (_restoreGuard.IsArmed && !_restoreGuard.ReleasePending)
                HandleRestoreGuardOnResume(window, wa_glass_status(window), _lastAnimationsEnabled);
        }

        EnsureWatchStarted(DesktopGlassWatchPolicy.ComputeIntervalMs(_state.Status, isForeground: true));
    }

    private void EnsureWatchStarted(int intervalMs)
    {
        if (_watch is null)
        {
            _watch = new DispatcherTimer();
            _watch.Tick += OnWatchTick;
        }
        SetWatchInterval(intervalMs);
        if (!_watch.IsEnabled)
            _watch.Start();
    }

    private void SetWatchInterval(int intervalMs)
    {
        if (_watch is null) return;
        var desired = TimeSpan.FromMilliseconds(intervalMs);
        // Assigning DispatcherTimer.Interval unconditionally resets WinUI's timer even when equal.
        if (_watch.Interval != desired)
            _watch.Interval = desired;
    }

    private void OnWatchTick(object? sender, object e) => Check();

    private void StopWatch()
    {
        if (_watch is null) return;
        _watch.Stop();
        _watch.Tick -= OnWatchTick;
        _watch = null;
    }

    private void Check()
    {
        nint window = _state.Window;
        if (window == 0) return;
        int state = wa_glass_status(window);
        // rf-glass parks capture while fully covered. Only count timeouts while
        // the user can actually see this window in the foreground.
        bool isForeground = GetForegroundWindow() == window;
        bool handled = _state.RecordCheck(state, isForeground, out bool statusChanged, out bool failedNow, out nint detachedWindow);
        if (failedNow)
        {
            ClearRestoreGuardNow();
            StopWatch();
            LiveGlassOverlayExclusion.SetGlassHostActive(detachedWindow, active: false);
            TryDetachNative(detachedWindow);
            Changed?.Invoke();
            return;
        }
        bool isActive = isForeground || _windowActive;
        if (ShouldParkCurrentWatch(window, state, isActive))
        {
            StopWatch();
            _state.ParkWatch();
        }
        else
        {
            SetWatchInterval(DesktopGlassWatchPolicy.ComputeIntervalMs(state, isForeground));
        }
        if (handled && statusChanged)
            Changed?.Invoke();
    }

    private static bool ShouldParkCurrentWatch(nint hwnd, int status, bool isActive, bool hasFocusedSibling = false)
    {
        bool minimizedOrHidden = hwnd == 0 || !IsWindowVisible(hwnd) || IsIconic(hwnd);
        bool occluded = !isActive && !minimizedOrHidden && IsFullyOccludedByForeground(hwnd);
        return DesktopGlassWatchPolicy.ShouldParkTimer(status, isActive, minimizedOrHidden, occluded, hasFocusedSibling);
    }

    private static bool IsFullyOccludedByForeground(nint hwnd)
    {
        nint fg = GetForegroundWindow();
        if (fg == 0 || fg == hwnd || !IsWindowVisible(fg) || IsIconic(fg))
            return false;
        nint exStyle = GetWindowLongPtr(fg, GwlExStyle);
        const long WsExTransparent = 0x00000020L;
        const long WsExLayered = 0x00080000L;
        if ((exStyle & (WsExTransparent | WsExLayered)) != 0)
            return false;
        if (!GetWindowRect(hwnd, out var targetRect) || !GetWindowRect(fg, out var fgRect))
            return false;
        return DesktopGlassOcclusionMath.IsFullyOccluded(
            new WindowBoundsRect(targetRect.Left, targetRect.Top, targetRect.Right, targetRect.Bottom),
            new WindowBoundsRect(fgRect.Left, fgRect.Top, fgRect.Right, fgRect.Bottom));
    }

    private const int GwlExStyle = -20;
    private const uint WdaNone = 0x00000000;
    private const uint WdaExcludeFromCapture = 0x00000011;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(nint hWnd);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(nint hWnd);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(nint hWnd, out NativeRect lpRect);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint hWnd, int nIndex);
    [DllImport("user32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowDisplayAffinity(nint hWnd, uint dwAffinity);

    /// <summary>
    /// Arms temporary <c>WDA_EXCLUDEFROMCAPTURE</c> while a <c>CaptureMode::Session</c> window is
    /// minimized or hidden so DWM's restore-from-minimize transition visual cannot self-capture
    /// the window's own live glass SwapChain. Never touches <c>CaptureMode::Affinity</c> windows.
    /// </summary>
    internal void ArmRestoreExclusionGuard()
    {
        nint window = _state.Window;
        if (window == 0) return;
        LiveGlassOverlayExclusion.SetGlassHostActive(window, active: false);
        if (_restoreGuard.IsArmed)
        {
            StopRestoreGuardTimer();
            _restoreGuard.OnSuspend();
        }
        if (!Available || _state.Failed) return;
        int liveStatus;
        try { liveStatus = wa_glass_status(window); }
        catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            return;
        }
        if (_restoreGuard.Arm(window, liveStatus) == RestoreExclusionGuardAction.SetExcludeFromCapture)
        {
            StopRestoreGuardTimer();
            TrySetDisplayAffinity(window, WdaExcludeFromCapture);
        }
    }

    /// <summary>
    /// Ensures an armed restore-exclusion guard schedules its post-animation <c>WDA_NONE</c> release
    /// when a window becomes visible without taking focus (e.g. Win+D restore or restore while
    /// yielded to a foreground secondary window).
    /// </summary>
    internal void ReleaseRestoreGuardIfVisible(bool animationsEnabled)
    {
        _lastAnimationsEnabled = animationsEnabled;
        nint activeWindow = _state.Window;
        if (activeWindow != 0 && !_state.Failed && IsWindowVisible(activeWindow) && !IsIconic(activeWindow))
            LiveGlassOverlayExclusion.SetGlassHostActive(activeWindow, active: true);
        if (!_restoreGuard.IsArmed || _restoreGuard.ReleasePending) return;
        nint window = activeWindow != 0 ? activeWindow : _restoreGuard.ArmedHwnd;
        if (window == 0 || !IsWindowVisible(window) || IsIconic(window)) return;
        int liveStatus = -1;
        if (Available && !_state.Failed)
        {
            try { liveStatus = wa_glass_status(window); }
            catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
            {
                liveStatus = -1;
            }
        }
        HandleRestoreGuardOnResume(window, liveStatus, animationsEnabled);
    }

    private void HandleRestoreGuardOnResume(nint handle, int nativeStatus, bool animationsEnabled)
    {
        if (!_restoreGuard.IsArmed) return;
        switch (_restoreGuard.OnResumed(handle, nativeStatus, animationsEnabled, out int delayMs, out nint hwndToClear))
        {
            case RestoreExclusionGuardAction.ScheduleRelease:
                ScheduleRestoreGuardRelease(delayMs);
                break;
            case RestoreExclusionGuardAction.ClearAffinityNow:
                StopRestoreGuardTimer();
                TrySetDisplayAffinity(hwndToClear, WdaNone);
                break;
            case RestoreExclusionGuardAction.AbandonWithoutClearing:
                StopRestoreGuardTimer();
                break;
        }
    }

    private void ScheduleRestoreGuardRelease(int delayMs)
    {
        if (_restoreGuardTimer is null)
        {
            _restoreGuardTimer = new DispatcherTimer();
            _restoreGuardTimer.Tick += OnRestoreGuardTick;
        }
        else
        {
            _restoreGuardTimer.Stop();
        }
        _restoreGuardTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(16, delayMs));
        _restoreGuardTimer.Start();
    }

    private void OnRestoreGuardTick(object? sender, object e)
    {
        StopRestoreGuardTimer();
        nint armed = _restoreGuard.ArmedHwnd;
        if (armed == 0) return;
        int liveStatus = -1;
        if (Available)
        {
            try { liveStatus = wa_glass_status(armed); }
            catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
            {
                liveStatus = -1;
            }
        }
        if (_restoreGuard.OnReleaseTimerElapsed(liveStatus, out nint hwndToClear) == RestoreExclusionGuardAction.ClearAffinityNow)
            TrySetDisplayAffinity(hwndToClear, WdaNone);
    }

    private void StopRestoreGuardTimer()
    {
        if (_restoreGuardTimer is null) return;
        _restoreGuardTimer.Stop();
        _restoreGuardTimer.Tick -= OnRestoreGuardTick;
        _restoreGuardTimer = null;
    }

    private void ClearRestoreGuardNow()
    {
        StopRestoreGuardTimer();
        nint armed = _restoreGuard.OnStop();
        if (armed != 0)
            TrySetDisplayAffinity(armed, WdaNone);
    }

    private static void TrySetDisplayAffinity(nint hwnd, uint affinity)
    {
        if (hwnd == 0) return;
        try { _ = SetWindowDisplayAffinity(hwnd, affinity); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    /// <summary>
    /// Stops status polling while preserving the native rf-glass DComp/DXGI target on hidden or
    /// yielded windows. rf-glass automatically skips hidden/minimized/frozen windows and trims
    /// idle blur pyramids + capture sessions without SwapChain teardown/recreate handle leaks.
    /// Does not cancel an in-flight restore-guard release timer so non-hide secondary-window yields
    /// still release temporary <c>WDA_EXCLUDEFROMCAPTURE</c> cleanly.
    /// </summary>
    internal void Suspend()
    {
        StopWatch();
        _state.Suspend();
    }

    internal void Stop(bool failed = false)
    {
        StopWatch();
        ClearRestoreGuardNow();
        nint previousWindow = _state.Stop(failed);
        LiveGlassOverlayExclusion.SetGlassHostActive(previousWindow, active: false);
        TryDetachNative(previousWindow);
    }

    private static void TryDetachNative(nint hwnd)
    {
        if (hwnd == 0) return;
        try { wa_glass_detach(hwnd); }
        catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            System.Diagnostics.Debug.WriteLine(e);
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int wa_glass_apply(nint hwnd, int dark, int frost, int tint, int bend, int saturation, int freeze);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int wa_glass_status(nint hwnd);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void wa_glass_detach(nint hwnd);
}
