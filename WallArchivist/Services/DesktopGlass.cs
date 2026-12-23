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
    private Windows.UI.Composition.Compositor? _compositor;

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop target, XamlRoot root)
    {
        base.OnTargetConnected(target, root);
        // A cold start in live mode hasn't created the system queue that Acrylic
        // normally sets up. WinUI's DispatcherQueue owns its lifetime on this thread.
        Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().EnsureSystemDispatcherQueue();
        _compositor = new Windows.UI.Composition.Compositor();
        target.SystemBackdrop = _compositor.CreateColorBrush(Microsoft.UI.Colors.Transparent);
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop target)
    {
        target.SystemBackdrop = null;
        _compositor?.Dispose();
        _compositor = null;
        base.OnTargetDisconnected(target);
    }
}

internal sealed class DesktopGlass
{
    private const string Module = "wall_glass.dll";
    internal static readonly bool Available = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
        && RuntimeInformation.ProcessArchitecture == Architecture.X64 && File.Exists(Path.Combine(AppContext.BaseDirectory, Module));
    private nint _window;
    private DispatcherTimer? _watch;
    private int _status;
    private bool _failed;
    private int _checks;
    private (nint Hwnd, int Dark, int Frost, int Tint, int Bend, int Saturation, int Freeze)? _lastApplied;
    internal event Action? Changed;
    internal bool Attached => _window != 0 && !_failed && _status > 0;
    internal int Status => _failed ? -1 : _status;

    internal bool Apply(
        Window window,
        AppearanceSettings settings,
        bool day,
        bool preserveProcessFreeze = false,
        SecondaryGlassLook? lookOverride = null)
    {
        if (!Available || _failed) return false;
        var handle = WindowNative.GetWindowHandle(window);
        try
        {
            int dark = day ? 0 : 1;
            int frost = lookOverride?.Frost ?? settings.Frost;
            int tint = lookOverride?.Tint ?? settings.Tint;
            int bend = lookOverride?.Refraction ?? settings.Refraction;
            int saturation = lookOverride?.Saturation ?? settings.Saturation;
            int freeze = settings.FreezeBehind && (_status > 0 || preserveProcessFreeze) ? 1 : 0;
            var key = (handle, dark, frost, tint, bend, saturation, freeze);

            // Skip redundant wa_glass_apply calls on ThemeChanged/Sync storms: rf-glass's
            // set_dark unconditionally marks the window stale and forces a full GPU blur + readback.
            if (_window == handle && _lastApplied == key)
                return true;

            if (wa_glass_apply(handle, dark, frost, tint, bend, saturation, freeze) < 0)
            {
                Stop(true);
                return false;
            }
            _lastApplied = key;
            if (_window == handle) return true;
            _window = handle;
            _checks = 0;
            _status = 0;
            if (_watch is null)
            {
                _watch = new DispatcherTimer();
                _watch.Tick += (_, _) => Check();
            }
            _watch.Interval = TimeSpan.FromMilliseconds(400);
            _watch.Start();
            return true;
        }
        catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            System.Diagnostics.Debug.WriteLine(e);
            Stop(true);
            return false;
        }
    }

    private void Check()
    {
        if (_window == 0) return;
        int state = wa_glass_status(_window);
        // rf-glass parks capture while fully covered. Only count timeouts while
        // the user can actually see this window in the foreground.
        if (state < 0 || (state == 0 && GetForegroundWindow() == _window && ++_checks > 22))
        {
            Stop(true);
            Changed?.Invoke();
            return;
        }
        if (_status == state)
        {
            if (state == 0) _watch!.Interval = TimeSpan.FromMilliseconds(GetForegroundWindow() == _window ? 400 : 1600);
            return;
        }
        _status = state;
        _checks = 0;
        _watch!.Interval = TimeSpan.FromMilliseconds(state == 0 ? 400 : 2400);
        Changed?.Invoke();
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();

    internal void Stop(bool failed = false)
    {
        _watch?.Stop();
        if (_window != 0)
        {
            try { wa_glass_detach(_window); }
            catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
            {
                System.Diagnostics.Debug.WriteLine(e);
            }
        }
        _window = 0;
        _status = 0;
        _failed = failed;
        _lastApplied = null;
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
