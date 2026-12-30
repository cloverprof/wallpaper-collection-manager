using System.Runtime.InteropServices;

namespace WallArchivist.Services;

/// <summary>
/// Eliminates the 60 FPS hall-of-mirrors optical capture feedback loop between <c>wall_glass.dll</c>
/// live-glass windows and separate top-level floating overlays owned by this process
/// (<c>ToastNotificationWindow</c> and WinUI 3 <c>Xaml_WindowedPopupClass</c> popups:
/// <c>MenuFlyout</c>, cascading submenus, <c>Flyout</c>, <c>ComboBox</c>, <c>ToolTip</c>,
/// <c>TeachingTip</c>).
/// <para>
/// While at least one live-glass window is actively capturing the desktop, installs a process-scoped
/// out-of-context <c>SetWinEventHook</c> (<c>EVENT_OBJECT_CREATE..EVENT_OBJECT_SHOW</c>) on our PID
/// and applies <c>WDA_EXCLUDEFROMCAPTURE</c> to matching floating overlays. When all live-glass
/// hosts deactivate (Solid/Acrylic/Blur/Mica/LowMemory/HighContrast, minimize/hide, or shutdown),
/// unhooks cleanly and restores <c>WDA_NONE</c> on all still-open overlays.
/// </para>
/// </summary>
internal static class LiveGlassOverlayExclusion
{
    private const uint WdaNone = 0x00000000;
    private const uint WdaExcludeFromCapture = 0x00000011;
    private const uint EventObjectCreate = 0x8000;
    private const uint EventObjectDestroy = 0x8001;
    private const uint EventObjectShow = 0x8002;
    private const uint WinEventOutOfContext = 0x0000;
    private const int ObjIdWindow = 0;
    private const int ChildIdSelf = 0;
    private const int GwlStyle = -16;
    private const long WsChild = 0x40000000L;
    private const uint GaRoot = 2;

    private delegate void WinEventDelegate(
        nint hWinEventHook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    private static readonly object SyncLock = new();
    private static readonly LiveGlassOverlayExclusionState State = new();
    private static readonly uint CurrentPid = (uint)Environment.ProcessId;
    private static readonly WinEventDelegate WinEventCallback = OnWinEvent;
    private static readonly EnumWindowsProc ThreadEnumCallback = OnEnumThreadWindow;

    [ThreadStatic]
    private static char[]? s_classNameBuffer;

    private static nint s_winEventHook;

    internal static bool IsLiveGlassActive
    {
        get
        {
            lock (SyncLock)
                return State.IsLiveGlassActive;
        }
    }

    internal static void SetGlassHostActive(nint hostHwnd, bool active)
    {
        if (hostHwnd == 0)
            return;

        lock (SyncLock)
        {
            if (active ? State.IsActiveGlassHost(hostHwnd) : !State.IsActiveGlassHost(hostHwnd))
                return;
        }

        var toExclude = new List<nint>();
        var toRestore = new List<nint>();
        bool becameActive;
        bool becameInactive;
        nint hookToRemove = 0;

        lock (SyncLock)
        {
            State.SetGlassHostActive(
                hostHwnd,
                active,
                out becameActive,
                out becameInactive,
                toExclude,
                toRestore);

            if (!active && !becameInactive && State.IsLiveGlassActive)
            {
                if (State.PruneDeadWindows(IsWindow, toRestore))
                    becameInactive = true;
            }

            if (becameInactive)
            {
                hookToRemove = s_winEventHook;
                s_winEventHook = 0;
            }
        }

        if (becameActive)
            EnsureWinEventHookInstalled();

        for (int i = 0; i < toExclude.Count; i++)
            ApplyExcludeOrRollback(toExclude[i]);

        if (becameActive)
            SyncProcessPopups();

        if (becameInactive)
        {
            if (hookToRemove != 0)
                TryUnhookWinEvent(hookToRemove);
            RestoreAffinityList(toRestore);
        }
    }

    internal static void RegisterOverlayWindow(nint overlayHwnd)
    {
        if (overlayHwnd == 0)
            return;

        bool shouldApply;
        lock (SyncLock)
            shouldApply = State.RegisterOverlay(overlayHwnd);

        if (shouldApply)
            ApplyExcludeOrRollback(overlayHwnd);
    }

    internal static void SyncOverlayWindow(nint overlayHwnd)
    {
        if (overlayHwnd == 0)
            return;

        bool shouldApply;
        lock (SyncLock)
            shouldApply = State.SyncRegisteredOverlay(overlayHwnd);

        if (shouldApply)
            ApplyExcludeOrRollback(overlayHwnd);
    }

    internal static void UnregisterOverlayWindow(nint overlayHwnd)
    {
        if (overlayHwnd == 0)
            return;

        // Intentionally do not reset WDA_NONE on a closing overlay HWND so its final fade/close
        // frame cannot leak into an active live-glass capture session.
        lock (SyncLock)
            _ = State.UnregisterOverlay(overlayHwnd);
    }

    internal static void SyncProcessPopups()
    {
        if (!IsLiveGlassActive)
            return;

        try
        {
            uint tid = GetCurrentThreadId();
            if (tid != 0)
                _ = EnumThreadWindows(tid, ThreadEnumCallback, 0);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    private static void EnsureWinEventHookInstalled()
    {
        lock (SyncLock)
        {
            if (!State.IsLiveGlassActive || s_winEventHook != 0)
                return;
        }

        nint hook = 0;
        try
        {
            hook = SetWinEventHook(
                EventObjectCreate,
                EventObjectShow,
                0,
                WinEventCallback,
                CurrentPid,
                0,
                WinEventOutOfContext);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return;
        }

        if (hook == 0)
            return;

        bool keepHook = false;
        lock (SyncLock)
        {
            if (State.IsLiveGlassActive && s_winEventHook == 0)
            {
                s_winEventHook = hook;
                keepHook = true;
            }
        }

        if (!keepHook)
            TryUnhookWinEvent(hook);
    }

    private static void OnWinEvent(
        nint hWinEventHook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (hwnd == 0 || idObject != ObjIdWindow || idChild != ChildIdSelf)
            return;

        if (eventType == EventObjectDestroy)
        {
            bool wasActiveHost;
            lock (SyncLock)
            {
                wasActiveHost = State.IsActiveGlassHost(hwnd);
                State.OnWindowDestroyed(hwnd);
            }
            if (wasActiveHost)
                SetGlassHostActive(hwnd, active: false);
            return;
        }

        if (eventType != EventObjectCreate && eventType != EventObjectShow)
            return;

        InspectAndExcludeIfOverlay(hwnd);
    }

    private static bool OnEnumThreadWindow(nint hwnd, nint lParam)
    {
        InspectAndExcludeIfOverlay(hwnd);
        return true;
    }

    private static void InspectAndExcludeIfOverlay(nint hwnd)
    {
        if (hwnd == 0)
            return;

        lock (SyncLock)
        {
            if (!State.IsLiveGlassActive || State.IsExcluded(hwnd) || State.IsActiveGlassHost(hwnd))
                return;
        }

        if (GetWindowThreadProcessId(hwnd, out uint ownerPid) == 0 || ownerPid != CurrentPid)
            return;

        bool isChild = (GetWindowLongPtr(hwnd, GwlStyle) & WsChild) != 0;
        if (isChild || GetAncestor(hwnd, GaRoot) != hwnd)
            return;

        var buffer = s_classNameBuffer ??= new char[64];
        int len = GetClassNameW(hwnd, buffer, buffer.Length);
        ReadOnlySpan<char> className = len > 0 ? buffer.AsSpan(0, len) : ReadOnlySpan<char>.Empty;

        bool shouldApply;
        lock (SyncLock)
            shouldApply = State.TryTrackPopupCandidate(hwnd, ownerPid, CurrentPid, isChild, className);

        if (shouldApply)
            ApplyExcludeOrRollback(hwnd);
    }

    private static void ApplyExcludeOrRollback(nint hwnd)
    {
        if (hwnd == 0)
            return;

        bool applied = false;
        try
        {
            if (IsWindow(hwnd))
                applied = SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            applied = false;
        }

        if (!applied)
        {
            lock (SyncLock)
                State.RollbackExcluded(hwnd);
        }
    }

    private static void RestoreAffinityList(List<nint> hwnds)
    {
        for (int i = 0; i < hwnds.Count; i++)
        {
            nint hwnd = hwnds[i];
            if (hwnd == 0)
                continue;
            try
            {
                if (IsWindow(hwnd))
                    _ = SetWindowDisplayAffinity(hwnd, WdaNone);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        }
    }

    private static void TryUnhookWinEvent(nint hook)
    {
        if (hook == 0)
            return;
        try { _ = UnhookWinEvent(hook); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint hwnd, uint gaFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hWnd, [Out] char[] lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumThreadWindows(uint dwThreadId, EnumWindowsProc lpfn, nint lParam);

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(
        uint eventMin,
        uint eventMax,
        nint hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(nint hWinEventHook);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(nint hWnd, uint dwAffinity);
}
