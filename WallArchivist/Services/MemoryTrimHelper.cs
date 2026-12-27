using System;
using System.Collections.Generic;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace WallArchivist.Services;

/// <summary>
/// Debounced memory reclamation helper triggered when heavy secondary windows close.
/// Compacts LOH and trims idle process working-set pages only after all tracked heavy
/// windows have closed and stayed closed past the debounce window.
/// </summary>
internal static class MemoryTrimHelper
{
    public const int ForegroundTrimGraceMs = 15_000;
    public const int InteractiveReclaimCooldownMs = 15_000;

    private static readonly object Gate = new();
    private static CancellationTokenSource? _pendingCts;
    private static int _activeHeavyWindows;
    private static bool _pendingCompactLoh;
    private static bool _pendingGentleOnly = true;
    private static readonly List<Action> PendingCleanups = [];
    private static int _mainWindowBackgroundIdle;
    private static int _lowMemoryMode;
    private static long _lastForegroundActivityTickMs = Environment.TickCount64;
    private static long _lastInteractiveReclaimTickMs;

    internal static int ActiveHeavyWindowCount => Math.Max(0, Volatile.Read(ref _activeHeavyWindows));
    internal static bool IsMainWindowBackgroundIdle => Volatile.Read(ref _mainWindowBackgroundIdle) != 0;

    internal static void SetMainWindowBackgroundIdle(bool isBackgroundIdle)
    {
        Volatile.Write(ref _mainWindowBackgroundIdle, isBackgroundIdle ? 1 : 0);
        if (!isBackgroundIdle)
            NotifyForegroundActivity();
    }

    internal static void SetLowMemoryMode(bool lowMemory) =>
        Volatile.Write(ref _lowMemoryMode, lowMemory ? 1 : 0);

    internal static void NotifyForegroundActivity() =>
        Volatile.Write(ref _lastForegroundActivityTickMs, Environment.TickCount64);

    /// <summary>
    /// Decides whether trimming the OS process working set is safe without causing foreground
    /// page-fault stalls when the user is actively interacting with the main gallery.
    /// </summary>
    internal static bool ShouldTrimWorkingSet(
        bool isBackgroundIdle,
        bool lowMemoryMode,
        bool allowForegroundIdleTrim,
        long nowTickMs,
        long lastForegroundActivityTickMs,
        int foregroundGraceMs = ForegroundTrimGraceMs)
    {
        if (isBackgroundIdle || lowMemoryMode)
            return true;
        if (!allowForegroundIdleTrim)
            return false;
        return (nowTickMs - lastForegroundActivityTickMs) >= foregroundGraceMs;
    }

    internal static bool ShouldSkipInteractiveReclaim(
        long nowTickMs,
        long lastReclaimTickMs,
        int minIntervalMs = InteractiveReclaimCooldownMs) =>
        lastReclaimTickMs > 0 && (nowTickMs - lastReclaimTickMs) < minIntervalMs;

    internal static bool TryClaimInteractiveReclaimSlot(int minIntervalMs = InteractiveReclaimCooldownMs)
    {
        long now = Environment.TickCount64;
        long previous = Volatile.Read(ref _lastInteractiveReclaimTickMs);
        if (ShouldSkipInteractiveReclaim(now, previous, minIntervalMs))
            return false;
        return Interlocked.CompareExchange(ref _lastInteractiveReclaimTickMs, now, previous) == previous;
    }

    private static bool ShouldTrimWorkingSetNow(bool allowForegroundIdleTrim) =>
        ShouldTrimWorkingSet(
            isBackgroundIdle: Volatile.Read(ref _mainWindowBackgroundIdle) != 0,
            lowMemoryMode: Volatile.Read(ref _lowMemoryMode) != 0,
            allowForegroundIdleTrim: allowForegroundIdleTrim,
            nowTickMs: Environment.TickCount64,
            lastForegroundActivityTickMs: Volatile.Read(ref _lastForegroundActivityTickMs));

    internal static void RegisterWindowOpened()
    {
        Interlocked.Increment(ref _activeHeavyWindows);
        NotifyForegroundActivity();
        CancelPending();
    }

    internal static void RegisterWindowClosed(bool compactLoh = true, Action? preTrimCleanup = null)
    {
        int remaining = Interlocked.Decrement(ref _activeHeavyWindows);
        if (remaining < 0)
        {
            Interlocked.Exchange(ref _activeHeavyWindows, 0);
            remaining = 0;
        }
        if (remaining == 0)
            ScheduleTrim(compactLoh, preTrimCleanup);
        else if (preTrimCleanup is not null)
            SafeInvoke(preTrimCleanup);
    }

    internal static void ScheduleTrim(bool compactLoh = true, Action? preTrimCleanup = null, int debounceMs = 1500, bool gentle = false)
    {
        CancellationToken token;
        lock (Gate)
        {
            if (preTrimCleanup is not null)
                PendingCleanups.Add(preTrimCleanup);
            _pendingCompactLoh |= compactLoh;
            if (!gentle)
                _pendingGentleOnly = false;
            try { _pendingCts?.Cancel(); } catch (ObjectDisposedException) { }
            try { _pendingCts?.Dispose(); } catch (ObjectDisposedException) { }
            _pendingCts = new CancellationTokenSource();
            token = _pendingCts.Token;
        }

        _ = RunDebouncedTrimAsync(token, Math.Max(0, debounceMs));
    }

    private static void CancelPending()
    {
        lock (Gate)
        {
            try { _pendingCts?.Cancel(); } catch (ObjectDisposedException) { }
            try { _pendingCts?.Dispose(); } catch (ObjectDisposedException) { }
            _pendingCts = null;
            _pendingCompactLoh = false;
            _pendingGentleOnly = true;
            PendingCleanups.Clear();
        }
    }

    private static async Task RunDebouncedTrimAsync(CancellationToken token, int delayMs)
    {
        try
        {
            if (delayMs > 0)
                await Task.Delay(delayMs, token).ConfigureAwait(false);
            if (token.IsCancellationRequested || Volatile.Read(ref _activeHeavyWindows) > 0)
                return;

            Action[] cleanups;
            bool compactLoh;
            bool gentleOnly;
            lock (Gate)
            {
                if (token.IsCancellationRequested || Volatile.Read(ref _activeHeavyWindows) > 0)
                    return;
                cleanups = PendingCleanups.Count > 0 ? PendingCleanups.ToArray() : [];
                PendingCleanups.Clear();
                compactLoh = _pendingCompactLoh;
                _pendingCompactLoh = false;
                gentleOnly = _pendingGentleOnly;
                _pendingGentleOnly = true;
            }

            foreach (var cleanup in cleanups)
                SafeInvoke(cleanup);

            // Gentle foreground passes (cold-start settle, TagOrganizer exit) stay non-blocking
            // and never page out the active foreground working set.
            if (gentleOnly)
            {
                if (compactLoh)
                    GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false, compacting: compactLoh);
                if (!ShouldTrimWorkingSetNow(allowForegroundIdleTrim: false))
                    return;
            }
            else
            {
                // Stage 1a: non-blocking background Gen2 first so returning from a closed secondary window
                // never stalls the UI thread immediately at debounce expiry.
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false, compacting: false);
            }

            await Task.Delay(600, token).ConfigureAwait(false);
            if (token.IsCancellationRequested || Volatile.Read(ref _activeHeavyWindows) > 0)
                return;

            GC.WaitForPendingFinalizers();
            if (compactLoh)
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            // Blocking pass ensures LOH compaction and finalized WinRT/COM RCW cleanup finish
            // cleanly; only trim OS working set when background-idle or in LowMemory mode.
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: true, compacting: compactLoh);
            if (ShouldTrimWorkingSetNow(allowForegroundIdleTrim: false))
                _ = SetProcessWorkingSetSizeEx(GetCurrentProcess(), new nint(-1), new nint(-1), 0);

            // Secondary settle trim catches pages/WinRT RCWs touched while WinUI/DComp/disk-cache finalize after hide;
            // RegisterWindowOpened() cancels this immediately if the user opens another window.
            await Task.Delay(3500, token).ConfigureAwait(false);
            if (token.IsCancellationRequested || Volatile.Read(ref _activeHeavyWindows) > 0)
                return;

            GC.WaitForPendingFinalizers();
            if (!gentleOnly)
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
            else
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false, compacting: false);
            if (ShouldTrimWorkingSetNow(allowForegroundIdleTrim: false))
                _ = SetProcessWorkingSetSizeEx(GetCurrentProcess(), new nint(-1), new nint(-1), 0);

            // Idle settle trim (~20s after last heavy window closed) reclaims late-finalizing COM/WinRT RCWs
            // and trims idle working-set page re-faults only once the user is genuinely idle or hidden.
            await Task.Delay(14000, token).ConfigureAwait(false);
            if (token.IsCancellationRequested || Volatile.Read(ref _activeHeavyWindows) > 0)
                return;

            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false, compacting: false);
            if (ShouldTrimWorkingSetNow(allowForegroundIdleTrim: true))
                _ = SetProcessWorkingSetSizeEx(GetCurrentProcess(), new nint(-1), new nint(-1), 0);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"MemoryTrimHelper trim skipped: {ex.Message}");
        }
    }

    private static void SafeInvoke(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"MemoryTrimHelper cleanup skipped: {ex.Message}");
        }
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSizeEx(nint hProcess, nint dwMinimumWorkingSetSize, nint dwMaximumWorkingSetSize, uint flags);
}
