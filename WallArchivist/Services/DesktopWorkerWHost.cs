using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace WallArchivist.Services;

/// <summary>
/// Pure-data display monitor geometry (no WinUI dependency so host logic is unit-testable).
/// </summary>
internal readonly record struct DesktopFxMonitorRect(
    int Index,
    int X,
    int Y,
    int Width,
    int Height,
    bool IsPrimary)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public long Area => Math.Max(0L, (long)Width * Height);
}

/// <summary>
/// Resolved Windows desktop layering target (supports both classic Win10/Win11 WorkerW
/// and Windows 11 24H2 raised-desktop Progman hierarchy).
/// </summary>
internal readonly record struct DesktopLayerTarget(
    nint ParentHwnd,
    nint InsertAfterHwnd,
    bool IsRaisedDesktop24H2,
    bool AttachedToDesktop);

/// <summary>
/// Snapshot of power, session, and fullscreen gaming guard signals.
/// </summary>
internal readonly record struct DesktopFxPowerSnapshot(
    bool IsLowMemory,
    bool IsWorkstationLocked,
    bool IsDisplayOff,
    bool IsUserBusyOrFullscreen,
    bool IsOccludedByForeground)
{
    public bool ShouldPause =>
        IsLowMemory
        || IsWorkstationLocked
        || IsDisplayOff
        || IsUserBusyOrFullscreen
        || IsOccludedByForeground;
}

internal enum DesktopFxRunMode
{
    Idle = 0,
    StaticSingleFrame = 1,
    Animated = 2
}

/// <summary>
/// Deterministic frame-pacing and occlusion math helpers (unit-tested directly in ClassificationChecks).
/// </summary>
internal static class DesktopFxPowerGate
{
    public const int AnimatedFrameIntervalMs = 33;      // ~30fps silky fog/dust/24fps grain (~1% GPU)
    public const int PausedRecheckIntervalMs = 1000;    // 1 Hz wake only while waiting for fullscreen app to exit
    public const int IdleTeardownDelayMs = 5000;        // Tear down idle D3D11 device + SwapChains after 5s with 0 active profiles
    public const int RenderRetryBaseIntervalMs = 250;   // Bounded backoff start after transient TDR / wake render failure
    public const int RenderRetryMaxIntervalMs = 5000;   // Bounded backoff cap (never INFINITE sleep on static failure)
    public const double OcclusionCoverageThreshold = 0.98;

    /// <summary>
    /// Computes bounded exponential backoff delay (250ms -&gt; 500ms -&gt; 1000ms -&gt; 2000ms -&gt; 4000ms -&gt; 5000ms)
    /// when D3D11/DXGI rendering fails transiently (e.g. TDR or display wake).
    /// </summary>
    public static int ComputeRenderRetryDelayMs(int consecutiveFailures)
    {
        if (consecutiveFailures <= 0)
            return RenderRetryBaseIntervalMs;

        int shift = Math.Min(consecutiveFailures - 1, 5);
        int delay = RenderRetryBaseIntervalMs << shift;
        return Math.Min(delay, RenderRetryMaxIntervalMs);
    }

    /// <summary>
    /// Computes the host loop wait duration. Never returns <paramref name="infiniteSentinel"/> when a render
    /// failed or a static slot still needs recovery after a device reset.
    /// </summary>
    public static uint ComputeHostWaitMs(
        bool anySlotAnimating,
        bool hasRenderer,
        bool anyActiveDesired,
        bool isLowMemory,
        long idleElapsedMs,
        bool anySlotWaitingOnPause,
        bool anyAnimatedDesired,
        bool isWorkstationLocked,
        bool isDisplayOff,
        bool anyRenderFailed,
        int consecutiveRenderFailures,
        uint infiniteSentinel = 0xFFFFFFFF)
    {
        if (anyRenderFailed && !isLowMemory && !isWorkstationLocked && !isDisplayOff)
            return (uint)ComputeRenderRetryDelayMs(consecutiveRenderFailures);

        if (anySlotAnimating)
            return (uint)AnimatedFrameIntervalMs;

        if (hasRenderer && !anyActiveDesired && !isLowMemory)
        {
            long remainingMs = Math.Max(50L, IdleTeardownDelayMs - idleElapsedMs);
            return (uint)Math.Min(remainingMs, IdleTeardownDelayMs);
        }

        if (anySlotWaitingOnPause || (anyAnimatedDesired && !anySlotAnimating && !isLowMemory && !isWorkstationLocked && !isDisplayOff))
            return (uint)PausedRecheckIntervalMs;

        return infiniteSentinel; // 0.0% CPU, 0.0% GPU when idle or static frame already painted!
    }

    /// <summary>
    /// Decides when the native D3D11/DirectComposition renderer should release all GPU surfaces and device resources.
    /// Low-memory mode tears down immediately; otherwise teardown triggers after <see cref="IdleTeardownDelayMs"/> with 0 active profiles.
    /// </summary>
    public static bool ShouldTeardownRenderer(bool hasActiveProfiles, bool isLowMemory, long idleElapsedMs)
    {
        if (isLowMemory)
            return true;
        return !hasActiveProfiles && idleElapsedMs >= IdleTeardownDelayMs;
    }

    public static DesktopFxRunMode EvaluateRunMode(WallpaperFxProfile? profile, DesktopFxPowerSnapshot power)
    {
        if (profile is null || !profile.IsActive || power.ShouldPause)
            return DesktopFxRunMode.Idle;

        return profile.HasAnimation
            ? DesktopFxRunMode.Animated
            : DesktopFxRunMode.StaticSingleFrame;
    }

    public static bool IsRectCoveringMonitor(
        int winLeft,
        int winTop,
        int winRight,
        int winBottom,
        DesktopFxMonitorRect monitor)
    {
        long monArea = monitor.Area;
        if (monArea <= 0) return false;

        int interLeft = Math.Max(winLeft, monitor.X);
        int interTop = Math.Max(winTop, monitor.Y);
        int interRight = Math.Min(winRight, monitor.Right);
        int interBottom = Math.Min(winBottom, monitor.Bottom);

        if (interRight <= interLeft || interBottom <= interTop)
            return false;

        long interArea = (long)(interRight - interLeft) * (interBottom - interTop);
        return (double)interArea / monArea >= OcclusionCoverageThreshold;
    }

    public static bool IsShellWindowClass(string? className)
    {
        if (string.IsNullOrWhiteSpace(className)) return false;
        return className.Equals("Progman", StringComparison.OrdinalIgnoreCase)
            || className.Equals("WorkerW", StringComparison.OrdinalIgnoreCase)
            || className.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase)
            || className.Equals("Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase)
            || className.Equals("NotifyIconOverflowWindow", StringComparison.OrdinalIgnoreCase)
            || className.Equals("TaskListThumbnailWnd", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsNotificationStatePaused(int qunsState) =>
        qunsState is 1 /* QUNS_NOT_PRESENT */
            or 2 /* QUNS_BUSY */
            or 3 /* QUNS_RUNNING_D3D_FULL_SCREEN */
            or 4 /* QUNS_PRESENTATION_MODE */;
}

/// <summary>
/// Manages per-monitor click-through DirectComposition overlay HWNDs safely layered
/// above Wallpaper Engine and strictly below SHELLDLL_DefView (desktop icons),
/// with a dedicated zero-waste Win32 STA message pump and automatic power/gaming pause.
/// </summary>
internal sealed class DesktopWorkerWHost : IDisposable
{
    private const string WindowClassName = "WallArchivistDesktopFxHostWindow";

    private const uint WS_CHILD = 0x40000000;
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_CLIPSIBLINGS = 0x04000000;
    private const uint WS_CLIPCHILDREN = 0x02000000;

    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_TRANSPARENT = 0x00000020;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint WS_EX_NOREDIRECTIONBITMAP = 0x00200000;

    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4;

    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;

    private static readonly nint HWND_TOP = 0;
    private static readonly nint HWND_BOTTOM = 1;

    private const uint WM_DESTROY = 0x0002;
    private const uint WM_ERASEBKGND = 0x0014;
    private const uint WM_MOUSEACTIVATE = 0x0021;
    private const uint WM_DISPLAYCHANGE = 0x007E;
    private const uint WM_NCHITTEST = 0x0084;
    private const uint WM_POWERBROADCAST = 0x0218;
    private const uint WM_WTSSESSION_CHANGE = 0x02B1;
    private const uint WM_QUIT = 0x0012;

    private const nint HTTRANSPARENT = -1;
    private const nint MA_NOACTIVATE = 3;

    private const uint PBT_POWERSETTINGCHANGE = 0x8013;
    private const uint DEVICE_NOTIFY_WINDOW_HANDLE = 0;
    private const uint NOTIFY_FOR_THIS_SESSION = 0;

    private const uint WTS_CONSOLE_CONNECT = 0x1;
    private const uint WTS_CONSOLE_DISCONNECT = 0x2;
    private const uint WTS_REMOTE_CONNECT = 0x3;
    private const uint WTS_REMOTE_DISCONNECT = 0x4;
    private const uint WTS_SESSION_LOCK = 0x7;
    private const uint WTS_SESSION_UNLOCK = 0x8;

    private const uint SMTO_NORMAL = 0x0000;
    private const uint PM_REMOVE = 0x0001;
    private const uint QS_ALLINPUT = 0x04FF;
    private const uint WAIT_OBJECT_0 = 0;
    private const uint INFINITE = 0xFFFFFFFF;

    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int DWMWA_CLOAKED = 14;

    private static Guid GUID_CONSOLE_DISPLAY_STATE = new("6FE69556-704A-47A0-8F24-C28D936FDA47");

    internal sealed class MonitorOverlaySlot
    {
        public DesktopFxMonitorRect Bounds;
        public nint Hwnd;
        public bool IsVisible;
        public bool StaticFrameRendered;
        public WallpaperFxProfile? LastRenderedProfile;
    }

    internal static bool InvalidateStaticSlotsOnDeviceReset(
        IEnumerable<MonitorOverlaySlot> slots,
        int currentDeviceGeneration,
        ref int lastObservedDeviceGeneration)
    {
        if (currentDeviceGeneration == lastObservedDeviceGeneration)
            return false;

        lastObservedDeviceGeneration = currentDeviceGeneration;
        foreach (var slot in slots)
        {
            slot.StaticFrameRendered = false;
            slot.LastRenderedProfile = null;
        }
        return true;
    }

    private readonly object _stateGate = new();
    private readonly Dictionary<int, WallpaperFxProfile> _desiredProfiles = new();
    private readonly AutoResetEvent _wakeEvent = new(false);
    private int _wakeOwners = 1;

    private Thread? _hostThread;
    private volatile bool _stopRequested;
    private volatile bool _disposed;
    private volatile bool _isLowMemory;
    private volatile bool _isWorkstationLocked;
    private volatile bool _isDisplayOff;
    private volatile bool _geometryDirty = true;
    private volatile bool _profilesDirty = true;
    private volatile uint _taskbarCreatedMsg;

    private WndProcDelegate? _wndProcKeepAlive;
    private bool _classRegistered;
    private nint _messageHwnd;
    private nint _powerNotifyHandle;
    private bool _wtsRegistered;
    private DesktopLayerTarget _layerTarget;
    private readonly Dictionary<int, MonitorOverlaySlot> _slots = new();
    private DesktopFxRenderer? _renderer;

    internal bool IsRunning => _hostThread is { IsAlive: true } && !_stopRequested && !_disposed;

    internal void SetLowMemoryMode(bool lowMemory)
    {
        if (_isLowMemory == lowMemory) return;
        _isLowMemory = lowMemory;
        _profilesDirty = true;

        if (!lowMemory && !_disposed)
        {
            bool hasAnyActive;
            lock (_stateGate) hasAnyActive = _desiredProfiles.Count > 0;
            if (hasAnyActive)
                EnsureStarted();
        }

        SignalWake();
    }

    internal void UpdateMonitorProfiles(IReadOnlyDictionary<int, WallpaperFxProfile> profiles)
    {
        if (_disposed) return;

        bool hasAnyActive = false;
        lock (_stateGate)
        {
            _desiredProfiles.Clear();
            foreach (var (monIdx, prof) in profiles)
            {
                if (monIdx < 0 || prof is null) continue;
                var clean = prof.CloneNormalized();
                if (clean.IsActive)
                {
                    _desiredProfiles[monIdx] = clean;
                    hasAnyActive = true;
                }
            }
            _profilesDirty = true;
        }

        // Zero-waste lazy start: only spin up the Win32/D3D11 host thread once an active profile exists.
        if (hasAnyActive && !_isLowMemory)
            EnsureStarted();

        SignalWake();
    }

    internal void RequestDesktopReattach()
    {
        _geometryDirty = true;
        SignalWake();
    }

    private void EnsureStarted()
    {
        lock (_stateGate)
        {
            if (_disposed || _stopRequested || _hostThread is { IsAlive: true })
                return;

            Interlocked.Increment(ref _wakeOwners);
            var thread = new Thread(HostThreadMain)
            {
                IsBackground = true,
                Name = "WallArchivist.DesktopFx"
            };
            try
            {
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                _hostThread = thread;
            }
            catch
            {
                _hostThread = null;
                ReleaseWakeOwner();
                throw;
            }
        }
    }

    private void SignalWake(bool allowWhenDisposing = false)
    {
        try
        {
            if (allowWhenDisposing || !_disposed)
                _wakeEvent.Set();
        }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _stopRequested = true;
        _disposed = true;

        SignalWake(allowWhenDisposing: true);

        Thread? thread;
        lock (_stateGate)
        {
            thread = _hostThread;
            _hostThread = null;
        }

        // Avoid Thread.Join on STA UI threads: CLR maps it to CoWaitForMultipleHandles,
        // which pumps CoreMessagingXP messages re-entrantly during WinUI shutdown.
        if (thread is { IsAlive: true } && Thread.CurrentThread.ManagedThreadId != thread.ManagedThreadId
            && Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
        {
            if (!thread.Join(TimeSpan.FromSeconds(2)))
                Debug.WriteLine("DesktopWorkerWHost thread did not exit within 2s timeout.");
        }

        ReleaseWakeOwner();
    }

    private void ReleaseWakeOwner()
    {
        if (Interlocked.Decrement(ref _wakeOwners) == 0)
            _wakeEvent.Dispose();
    }

    private void HostThreadMain()
    {
        bool wakeRefAdded = false;
        var wakeSafeHandle = _wakeEvent.SafeWaitHandle;
        try
        {
            wakeSafeHandle.DangerousAddRef(ref wakeRefAdded);
            _taskbarCreatedMsg = RegisterWindowMessage("TaskbarCreated");
            if (!RegisterOverlayWindowClass())
                return;

            CreateNotificationWindow();
            var clock = Stopwatch.StartNew();
            long lastActiveTickMs = clock.ElapsedMilliseconds;
            long lastPowerCheckMs = -10_000;
            bool cachedUserBusy = false;
            nint cachedFgHwnd = 0;
            RECT cachedFgRect = default;
            bool cachedFgValid = false;
            var snapshot = new Dictionary<int, WallpaperFxProfile>();
            nint[] wakeHandles = [wakeSafeHandle.DangerousGetHandle()];
            int lastObservedDeviceGeneration = 0;
            int consecutiveRenderFailures = 0;

            while (!_stopRequested)
            {
                DrainMessages();
                if (_stopRequested) break;

                if (_geometryDirty)
                {
                    _geometryDirty = false;
                    ReconcileMonitorsAndLayer();
                }

                if (_profilesDirty)
                {
                    lock (_stateGate)
                    {
                        snapshot.Clear();
                        foreach (var kv in _desiredProfiles)
                            snapshot[kv.Key] = kv.Value;
                        _profilesDirty = false;
                    }
                }

                bool anyActiveDesired = snapshot.Count > 0;
                bool anyAnimatedDesired = false;
                foreach (var p in snapshot.Values)
                {
                    if (p.HasAnimation) { anyAnimatedDesired = true; break; }
                }

                long nowMs = clock.ElapsedMilliseconds;
                if (anyActiveDesired && !_isLowMemory)
                    lastActiveTickMs = nowMs;

                if (anyActiveDesired && (nowMs - lastPowerCheckMs >= 450 || lastPowerCheckMs < 0))
                {
                    lastPowerCheckMs = nowMs;
                    cachedUserBusy = QuerySystemFullscreenOrBusy();
                    cachedFgValid = TryGetEffectiveForegroundRect(out cachedFgHwnd, out cachedFgRect);
                }

                bool anySlotAnimating = false;
                bool anySlotWaitingOnPause = false;
                bool anyRenderFailed = false;
                float timeSec = (float)clock.Elapsed.TotalSeconds;

                if (_renderer is null)
                {
                    lastObservedDeviceGeneration = 0;
                }
                else
                {
                    InvalidateStaticSlotsOnDeviceReset(_slots.Values, _renderer.DeviceGeneration, ref lastObservedDeviceGeneration);
                }

                foreach (var (monIdx, slot) in _slots)
                {
                    snapshot.TryGetValue(monIdx, out var profile);
                    bool occluded = false;
                    if (profile is { IsActive: true } && cachedFgValid && cachedFgHwnd != slot.Hwnd)
                    {
                        occluded = DesktopFxPowerGate.IsRectCoveringMonitor(
                            cachedFgRect.Left, cachedFgRect.Top, cachedFgRect.Right, cachedFgRect.Bottom, slot.Bounds);
                    }

                    var power = new DesktopFxPowerSnapshot(
                        IsLowMemory: _isLowMemory,
                        IsWorkstationLocked: _isWorkstationLocked,
                        IsDisplayOff: _isDisplayOff,
                        IsUserBusyOrFullscreen: cachedUserBusy,
                        IsOccludedByForeground: occluded);

                    var mode = DesktopFxPowerGate.EvaluateRunMode(profile, power);
                    if (mode == DesktopFxRunMode.Idle)
                    {
                        if (slot.IsVisible)
                            HideSlot(slot);

                        // Remember if an active profile is merely paused by fullscreen/occlusion so we recheck periodically.
                        if (profile is { IsActive: true } && !_isLowMemory && !_isWorkstationLocked && !_isDisplayOff
                            && (cachedUserBusy || occluded))
                        {
                            anySlotWaitingOnPause = true;
                        }
                        continue;
                    }

                    EnsureSlotVisible(slot);
                    _renderer ??= new DesktopFxRenderer();
                    InvalidateStaticSlotsOnDeviceReset(_slots.Values, _renderer.DeviceGeneration, ref lastObservedDeviceGeneration);

                    if (mode == DesktopFxRunMode.StaticSingleFrame)
                    {
                        bool needsRender = !slot.StaticFrameRendered || !profile!.Equals(slot.LastRenderedProfile);
                        if (needsRender)
                        {
                            if (_renderer.RenderFrame(slot.Hwnd, slot.Bounds.Width, slot.Bounds.Height, profile!, 0f))
                            {
                                slot.StaticFrameRendered = true;
                                slot.LastRenderedProfile = profile;
                            }
                            else
                            {
                                anyRenderFailed = true;
                            }
                        }
                    }
                    else // Animated
                    {
                        anySlotAnimating = true;
                        if (_renderer.RenderFrame(slot.Hwnd, slot.Bounds.Width, slot.Bounds.Height, profile!, timeSec))
                        {
                            slot.StaticFrameRendered = false;
                            slot.LastRenderedProfile = profile;
                        }
                        else
                        {
                            anyRenderFailed = true;
                        }
                    }
                }

                // If a later slot (e.g. animated monitor 2) hit TDR during this pass, all swapchains
                // were released; reset StaticFrameRendered across every slot and schedule bounded retry.
                if (_renderer is not null
                    && InvalidateStaticSlotsOnDeviceReset(_slots.Values, _renderer.DeviceGeneration, ref lastObservedDeviceGeneration)
                    && anyActiveDesired)
                {
                    anyRenderFailed = true;
                }

                if (anyRenderFailed)
                    consecutiveRenderFailures = Math.Min(consecutiveRenderFailures + 1, 10);
                else
                    consecutiveRenderFailures = 0;

                long idleElapsedMs = Math.Max(0L, nowMs - lastActiveTickMs);
                if (_renderer is not null
                    && DesktopFxPowerGate.ShouldTeardownRenderer(anyActiveDesired, _isLowMemory, idleElapsedMs))
                {
                    TeardownRendererResourcesOnHostThread();
                    lastObservedDeviceGeneration = 0;
                    consecutiveRenderFailures = 0;
                }

                if (_stopRequested) break;
                if (_profilesDirty || _geometryDirty) continue;

                uint waitMs = DesktopFxPowerGate.ComputeHostWaitMs(
                    anySlotAnimating: anySlotAnimating,
                    hasRenderer: _renderer is not null,
                    anyActiveDesired: anyActiveDesired,
                    isLowMemory: _isLowMemory,
                    idleElapsedMs: idleElapsedMs,
                    anySlotWaitingOnPause: anySlotWaitingOnPause,
                    anyAnimatedDesired: anyAnimatedDesired,
                    isWorkstationLocked: _isWorkstationLocked,
                    isDisplayOff: _isDisplayOff,
                    anyRenderFailed: anyRenderFailed,
                    consecutiveRenderFailures: consecutiveRenderFailures,
                    infiniteSentinel: INFINITE);

                _ = MsgWaitForMultipleObjects(1, wakeHandles, false, waitMs, QS_ALLINPUT);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine($"DesktopWorkerWHost fatal loop error: {ex}");
        }
        finally
        {
            TeardownAllOnHostThread();
            if (wakeRefAdded)
                wakeSafeHandle.DangerousRelease();
            ReleaseWakeOwner();
        }
    }

    private void DrainMessages()
    {
        while (PeekMessage(out var msg, 0, 0, 0, PM_REMOVE))
        {
            if (msg.message == WM_QUIT)
            {
                _stopRequested = true;
                return;
            }
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
    }

    private void ReconcileMonitorsAndLayer()
    {
        var monitors = EnumerateDesktopMonitors();
        var nextTarget = ResolveDesktopLayerTarget();
        bool parentChanged = nextTarget.ParentHwnd != _layerTarget.ParentHwnd
            || nextTarget.InsertAfterHwnd != _layerTarget.InsertAfterHwnd;
        _layerTarget = nextTarget;

        // Destroy slots for monitors that no longer exist
        var activeIndices = new HashSet<int>();
        foreach (var m in monitors) activeIndices.Add(m.Index);

        var toRemove = new List<int>();
        foreach (int idx in _slots.Keys)
        {
            if (!activeIndices.Contains(idx))
                toRemove.Add(idx);
        }
        foreach (int idx in toRemove)
        {
            if (_slots.Remove(idx, out var dead))
                DestroySlot(dead);
        }

        foreach (var mon in monitors)
        {
            if (mon.Width <= 0 || mon.Height <= 0) continue;

            if (!_slots.TryGetValue(mon.Index, out var slot) || slot.Hwnd == 0 || !IsWindow(slot.Hwnd) || parentChanged)
            {
                if (slot is not null)
                    DestroySlot(slot);

                nint hwnd = CreateOverlayHwnd(mon, _layerTarget);
                if (hwnd == 0) continue;

                _slots[mon.Index] = new MonitorOverlaySlot
                {
                    Bounds = mon,
                    Hwnd = hwnd,
                    IsVisible = false,
                    StaticFrameRendered = false,
                    LastRenderedProfile = null
                };
            }
            else if (slot.Bounds != mon)
            {
                slot.Bounds = mon;
                PositionOverlayHwnd(slot.Hwnd, mon, _layerTarget, show: slot.IsVisible);
                slot.StaticFrameRendered = false;
            }
        }
    }

    private void EnsureSlotVisible(MonitorOverlaySlot slot)
    {
        if (slot.Hwnd == 0 || !IsWindow(slot.Hwnd)) return;
        if (!slot.IsVisible)
        {
            PositionOverlayHwnd(slot.Hwnd, slot.Bounds, _layerTarget, show: true);
            ShowWindow(slot.Hwnd, SW_SHOWNOACTIVATE);
            slot.IsVisible = true;
            slot.StaticFrameRendered = false;
        }
    }

    private void HideSlot(MonitorOverlaySlot slot)
    {
        if (slot.Hwnd != 0)
        {
            _renderer?.ClearSurface(slot.Hwnd);
            if (IsWindow(slot.Hwnd))
                ShowWindow(slot.Hwnd, SW_HIDE);
        }
        slot.IsVisible = false;
        slot.StaticFrameRendered = false;
        slot.LastRenderedProfile = null;
    }

    private void DestroySlot(MonitorOverlaySlot slot)
    {
        if (slot.Hwnd != 0)
        {
            _renderer?.DestroySurface(slot.Hwnd);
            if (IsWindow(slot.Hwnd))
                DestroyWindow(slot.Hwnd);
            slot.Hwnd = 0;
        }
        slot.IsVisible = false;
    }

    private void TeardownRendererResourcesOnHostThread()
    {
        foreach (var slot in _slots.Values)
        {
            if (slot.Hwnd != 0)
            {
                _renderer?.DestroySurface(slot.Hwnd);
                if (slot.IsVisible && IsWindow(slot.Hwnd))
                    ShowWindow(slot.Hwnd, SW_HIDE);
            }
            slot.IsVisible = false;
            slot.StaticFrameRendered = false;
            slot.LastRenderedProfile = null;
        }

        _renderer?.Dispose();
        _renderer = null;
    }

    private void TeardownAllOnHostThread()
    {
        foreach (var slot in _slots.Values)
            DestroySlot(slot);
        _slots.Clear();

        _renderer?.Dispose();
        _renderer = null;

        if (_powerNotifyHandle != 0)
        {
            _ = UnregisterPowerSettingNotification(_powerNotifyHandle);
            _powerNotifyHandle = 0;
        }
        if (_wtsRegistered && _messageHwnd != 0)
        {
            _ = WTSUnRegisterSessionNotification(_messageHwnd);
            _wtsRegistered = false;
        }
        if (_messageHwnd != 0)
        {
            if (IsWindow(_messageHwnd))
                DestroyWindow(_messageHwnd);
            _messageHwnd = 0;
        }
        if (_classRegistered)
        {
            _ = UnregisterClass(WindowClassName, GetModuleHandle(null));
            _classRegistered = false;
        }
    }

    private bool RegisterOverlayWindowClass()
    {
        _wndProcKeepAlive = OverlayWndProc;
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            style = 0,
            lpfnWndProc = _wndProcKeepAlive,
            cbClsExtra = 0,
            cbWndExtra = 0,
            hInstance = GetModuleHandle(null),
            hIcon = 0,
            hCursor = 0,
            hbrBackground = 0,
            lpszMenuName = null,
            lpszClassName = WindowClassName,
            hIconSm = 0
        };

        ushort atom = RegisterClassEx(ref wc);
        if (atom != 0)
        {
            _classRegistered = true;
            return true;
        }

        // ERROR_CLASS_ALREADY_EXISTS = 1410
        return Marshal.GetLastWin32Error() == 1410;
    }

    private void CreateNotificationWindow()
    {
        _messageHwnd = CreateWindowEx(
            WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
            WindowClassName,
            "WallArchivistFxNotify",
            WS_POPUP,
            0, 0, 1, 1,
            0, 0, GetModuleHandle(null), 0);

        if (_messageHwnd == 0) return;

        _wtsRegistered = WTSRegisterSessionNotification(_messageHwnd, NOTIFY_FOR_THIS_SESSION);
        _powerNotifyHandle = RegisterPowerSettingNotification(_messageHwnd, ref GUID_CONSOLE_DISPLAY_STATE, DEVICE_NOTIFY_WINDOW_HANDLE);
    }

    private nint CreateOverlayHwnd(DesktopFxMonitorRect monitor, DesktopLayerTarget target)
    {
        uint exStyle = WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_NOREDIRECTIONBITMAP;
        nint hInst = GetModuleHandle(null);

        (int x, int y) = ToTargetCoordinates(monitor.X, monitor.Y, target.ParentHwnd);
        nint hwnd = 0;

        if (target.AttachedToDesktop && target.ParentHwnd != 0 && IsWindow(target.ParentHwnd))
        {
            hwnd = CreateWindowEx(
                exStyle,
                WindowClassName,
                "WallArchivistFxOverlay",
                WS_CHILD | WS_CLIPSIBLINGS | WS_CLIPCHILDREN,
                x, y, monitor.Width, monitor.Height,
                target.ParentHwnd,
                0,
                hInst,
                0);
        }

        // Safe fallback if desktop parent rejected child creation (e.g. elevated/sandboxed session)
        if (hwnd == 0)
        {
            hwnd = CreateWindowEx(
                exStyle,
                WindowClassName,
                "WallArchivistFxOverlay",
                WS_POPUP | WS_CLIPSIBLINGS | WS_CLIPCHILDREN,
                monitor.X, monitor.Y, monitor.Width, monitor.Height,
                0,
                0,
                hInst,
                0);
            if (hwnd != 0)
            {
                SetWindowPos(hwnd, HWND_BOTTOM, monitor.X, monitor.Y, monitor.Width, monitor.Height, SWP_NOACTIVATE);
            }
            return hwnd;
        }

        PositionOverlayHwnd(hwnd, monitor, target, show: false);
        return hwnd;
    }

    private static void PositionOverlayHwnd(nint hwnd, DesktopFxMonitorRect monitor, DesktopLayerTarget target, bool show)
    {
        if (hwnd == 0 || !IsWindow(hwnd)) return;

        bool attached = target.AttachedToDesktop && target.ParentHwnd != 0 && GetParent(hwnd) == target.ParentHwnd;
        (int x, int y) = attached
            ? ToTargetCoordinates(monitor.X, monitor.Y, target.ParentHwnd)
            : (monitor.X, monitor.Y);

        nint insertAfter = attached ? target.InsertAfterHwnd : HWND_BOTTOM;
        uint flags = SWP_NOACTIVATE | (show ? SWP_SHOWWINDOW : 0u);
        SetWindowPos(hwnd, insertAfter, x, y, monitor.Width, monitor.Height, flags);
    }

    private static (int X, int Y) ToTargetCoordinates(int screenX, int screenY, nint parentHwnd)
    {
        if (parentHwnd == 0) return (screenX, screenY);
        var pt = new POINT { X = screenX, Y = screenY };
        return ScreenToClient(parentHwnd, ref pt) ? (pt.X, pt.Y) : (screenX, screenY);
    }

    private nint OverlayWndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (_taskbarCreatedMsg != 0 && msg == _taskbarCreatedMsg)
        {
            _geometryDirty = true;
            SignalWake();
            return 0;
        }

        switch (msg)
        {
            case WM_NCHITTEST:
                return HTTRANSPARENT;

            case WM_MOUSEACTIVATE:
                return MA_NOACTIVATE;

            case WM_ERASEBKGND:
                return 1;

            case WM_DISPLAYCHANGE:
                _geometryDirty = true;
                SignalWake();
                return 0;

            case WM_WTSSESSION_CHANGE:
                uint reason = (uint)(wParam & 0xFFFF);
                if (reason is WTS_SESSION_LOCK or WTS_CONSOLE_DISCONNECT or WTS_REMOTE_DISCONNECT)
                {
                    _isWorkstationLocked = true;
                    SignalWake();
                }
                else if (reason is WTS_SESSION_UNLOCK or WTS_CONSOLE_CONNECT or WTS_REMOTE_CONNECT)
                {
                    _isWorkstationLocked = false;
                    SignalWake();
                }
                return 0;

            case WM_POWERBROADCAST:
                if ((uint)wParam == PBT_POWERSETTINGCHANGE && lParam != 0)
                {
                    var setting = Marshal.PtrToStructure<POWERBROADCAST_SETTING>(lParam);
                    if (setting.PowerSetting == GUID_CONSOLE_DISPLAY_STATE && setting.DataLength >= 4)
                    {
                        int displayState = Marshal.ReadInt32(lParam, Marshal.OffsetOf<POWERBROADCAST_SETTING>(nameof(POWERBROADCAST_SETTING.Data)).ToInt32());
                        // 0 = Off, 1 = On, 2 = Dimmed
                        bool off = displayState == 0;
                        if (_isDisplayOff != off)
                        {
                            _isDisplayOff = off;
                            SignalWake();
                        }
                    }
                }
                return 1;

            case WM_DESTROY:
                return 0;
        }

        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    /// <summary>
    /// Resolves the safe desktop layering target on BOTH Windows 10/Win11-23H2 (classic top-level WorkerW)
    /// and Windows 11 24H2+ (raised desktop where SHELLDLL_DefView &amp; WorkerW are direct children of Progman).
    /// Always positions our overlay strictly BELOW SHELLDLL_DefView and ABOVE Wallpaper Engine.
    /// </summary>
    internal static DesktopLayerTarget ResolveDesktopLayerTarget()
    {
        nint progman = FindWindow("Progman", null);
        if (progman == 0)
            return new DesktopLayerTarget(0, HWND_BOTTOM, IsRaisedDesktop24H2: false, AttachedToDesktop: false);

        // Canonical Explorer desktop split trigger (safe on both Win10 and Win11 24H2+)
        _ = SendMessageTimeout(progman, 0x052C, 0x0000000D, 0x00000001, SMTO_NORMAL, 1000, out _);

        // Case A: Windows 11 24H2+ raised desktop — SHELLDLL_DefView is a direct child of Progman
        nint progmanDefView = FindWindowEx(progman, 0, "SHELLDLL_DefView", null);
        if (progmanDefView != 0)
        {
            nint childWorkerW = FindWindowEx(progman, progmanDefView, "WorkerW", null);
            if (childWorkerW == 0)
                childWorkerW = FindWindowEx(progman, 0, "WorkerW", null);

            if (childWorkerW != 0 && !HasWallpaperEngineDirectChildAbove(progman, progmanDefView, childWorkerW))
            {
                return new DesktopLayerTarget(childWorkerW, HWND_TOP, IsRaisedDesktop24H2: true, AttachedToDesktop: true);
            }

            // Insert directly after SHELLDLL_DefView inside Progman (strictly below icons, above WE & WorkerW)
            return new DesktopLayerTarget(progman, progmanDefView, IsRaisedDesktop24H2: true, AttachedToDesktop: true);
        }

        // Case B: Classic Windows 10 / Windows 11 <= 23H2 — SHELLDLL_DefView is inside a top-level WorkerW,
        // and the wallpaper WorkerW is the next top-level WorkerW sibling directly behind it.
        nint classicWorkerW = 0;
        _ = EnumWindows((topHwnd, _) =>
        {
            if (FindWindowEx(topHwnd, 0, "SHELLDLL_DefView", null) != 0)
            {
                classicWorkerW = FindWindowEx(0, topHwnd, "WorkerW", null);
                return false;
            }
            return true;
        }, 0);

        if (classicWorkerW != 0)
            return new DesktopLayerTarget(classicWorkerW, HWND_TOP, IsRaisedDesktop24H2: false, AttachedToDesktop: true);

        return new DesktopLayerTarget(0, HWND_BOTTOM, IsRaisedDesktop24H2: false, AttachedToDesktop: false);
    }

    private static bool HasWallpaperEngineDirectChildAbove(nint progman, nint defView, nint childWorkerW)
    {
        nint cur = GetWindow(defView, 2 /* GW_HWNDNEXT */);
        int guard = 0;
        while (cur != 0 && cur != childWorkerW && guard++ < 32)
        {
            if (GetParent(cur) == progman && IsWindowVisible(cur))
            {
                string cls = ReadWindowClassName(cur);
                if (!cls.Equals("WorkerW", StringComparison.OrdinalIgnoreCase)
                    && !cls.Equals(WindowClassName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            cur = GetWindow(cur, 2 /* GW_HWNDNEXT */);
        }
        return false;
    }

    internal static List<DesktopFxMonitorRect> EnumerateDesktopMonitors()
    {
        var list = new List<DesktopFxMonitorRect>();
        int idx = 0;
        _ = EnumDisplayMonitors(0, 0, (hMon, _, _, _) =>
        {
            var info = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(hMon, ref info))
            {
                int w = info.rcMonitor.Right - info.rcMonitor.Left;
                int h = info.rcMonitor.Bottom - info.rcMonitor.Top;
                if (w > 0 && h > 0)
                {
                    bool isPrimary = (info.dwFlags & 1u /* MONITORINFOF_PRIMARY */) != 0;
                    list.Add(new DesktopFxMonitorRect(idx++, info.rcMonitor.Left, info.rcMonitor.Top, w, h, isPrimary));
                }
            }
            return true;
        }, 0);

        // Keep primary monitor first / consistent deterministic ordering (matches Monitor0 convention)
        list.Sort(static (a, b) =>
        {
            if (a.IsPrimary != b.IsPrimary) return a.IsPrimary ? -1 : 1;
            int cmpX = a.X.CompareTo(b.X);
            return cmpX != 0 ? cmpX : a.Y.CompareTo(b.Y);
        });
        for (int i = 0; i < list.Count; i++)
            list[i] = list[i] with { Index = i };

        return list;
    }

    private static bool QuerySystemFullscreenOrBusy()
    {
        try
        {
            int hr = SHQueryUserNotificationState(out int state);
            return hr == 0 && DesktopFxPowerGate.IsNotificationStatePaused(state);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    private static bool TryGetEffectiveForegroundRect(out nint fgHwnd, out RECT rect)
    {
        fgHwnd = GetForegroundWindow();
        rect = default;
        if (fgHwnd == 0 || !IsWindowVisible(fgHwnd) || IsIconic(fgHwnd))
            return false;

        string cls = ReadWindowClassName(fgHwnd);
        if (DesktopFxPowerGate.IsShellWindowClass(cls))
            return false;

        if (DwmGetWindowAttribute(fgHwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            return false;

        if (DwmGetWindowAttribute(fgHwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out rect, Marshal.SizeOf<RECT>()) == 0
            && rect.Right > rect.Left && rect.Bottom > rect.Top)
        {
            return true;
        }

        return GetWindowRect(fgHwnd, out rect) && rect.Right > rect.Left && rect.Bottom > rect.Top;
    }

    private static string ReadWindowClassName(nint hwnd)
    {
        var sb = new StringBuilder(128);
        int len = GetClassName(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString(0, len) : "";
    }

    // ----------------- Native Win32 Interop -----------------

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint WndProcDelegate(nint hWnd, uint msg, nint wParam, nint lParam);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool MonitorEnumProc(nint hMonitor, nint hdcMonitor, nint lprcMonitor, nint dwData);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public WndProcDelegate lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POWERBROADCAST_SETTING
    {
        public Guid PowerSetting;
        public uint DataLength;
        public byte Data;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterClass(string lpClassName, nint hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern nint GetParent(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint hWnd, uint uCmd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(nint hWnd, ref POINT lpPoint);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint DefWindowProc(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowEx(nint hWndParent, nint hWndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeout(
        nint hWnd, uint msg, nint wParam, nint lParam, uint fuFlags, uint uTimeout, out nint lpdwResult);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(nint hdc, nint lprcClip, MonitorEnumProc lpfnEnum, nint dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessage(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint DispatchMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern uint MsgWaitForMultipleObjects(uint nCount, nint[] pHandles, [MarshalAs(UnmanagedType.Bool)] bool bWaitAll, uint dwMilliseconds, uint dwWakeMask);

    [DllImport("user32.dll")]
    private static extern nint RegisterPowerSettingNotification(nint hRecipient, ref Guid powerSettingGuid, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterPowerSettingNotification(nint handle);

    [DllImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSRegisterSessionNotification(nint hWnd, uint dwFlags);

    [DllImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSUnRegisterSessionNotification(nint hWnd);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);
}
