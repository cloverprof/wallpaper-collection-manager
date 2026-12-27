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
        base.OnTargetConnected(target, root);
        // A cold start in live mode hasn't created the system queue that Acrylic
        // normally sets up. WinUI's DispatcherQueue owns its lifetime on this thread.
        Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().EnsureSystemDispatcherQueue();
        var compositor = s_sharedCompositor ??= new Windows.UI.Composition.Compositor();
        _brush?.Dispose();
        _brush = compositor.CreateColorBrush(Microsoft.UI.Colors.Transparent);
        target.SystemBackdrop = _brush;
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop target)
    {
        try { target.SystemBackdrop = null; }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
        try { _brush?.Dispose(); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
        _brush = null;
        base.OnTargetDisconnected(target);
    }
}

internal sealed class DesktopGlass
{
    private const string Module = "wall_glass.dll";
    internal static readonly bool Available = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
        && RuntimeInformation.ProcessArchitecture == Architecture.X64 && File.Exists(Path.Combine(AppContext.BaseDirectory, Module));
    private readonly DesktopGlassSessionState _state = new();
    private DispatcherTimer? _watch;
    internal event Action? Changed;
    internal bool Attached => _state.Attached;
    internal int Status => _state.ReportedStatus;

    internal bool Apply(
        Window window,
        AppearanceSettings settings,
        bool day,
        bool preserveProcessFreeze = false,
        SecondaryGlassLook? lookOverride = null,
        bool forceFreezeBehind = false)
    {
        if (!Available || _state.Failed) return false;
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
                return true;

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
                    StopWatch();
                    TryDetachNative(detachedWindow);
                    return false;
                }
            }
            if (!isNewWindow && !wasSuspended) return true;
            bool isForeground = GetForegroundWindow() == handle;
            EnsureWatchStarted(DesktopGlassWatchPolicy.ComputeIntervalMs(_state.Status, isForeground));
            return true;
        }
        catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            System.Diagnostics.Debug.WriteLine(e);
            Stop(true);
            return false;
        }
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
            StopWatch();
            TryDetachNative(detachedWindow);
            Changed?.Invoke();
            return;
        }
        SetWatchInterval(DesktopGlassWatchPolicy.ComputeIntervalMs(state, isForeground));
        if (handled && statusChanged)
            Changed?.Invoke();
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();

    /// <summary>
    /// Stops status polling while preserving the native rf-glass DComp/DXGI target on hidden or
    /// yielded windows. rf-glass automatically skips hidden/minimized/frozen windows and trims
    /// idle blur pyramids + capture sessions without SwapChain teardown/recreate handle leaks.
    /// </summary>
    internal void Suspend()
    {
        StopWatch();
        _state.Suspend();
    }

    internal void Stop(bool failed = false)
    {
        StopWatch();
        nint previousWindow = _state.Stop(failed);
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
