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
    private static readonly object Gate = new();
    private static CancellationTokenSource? _pendingCts;
    private static int _activeHeavyWindows;
    private static bool _pendingCompactLoh;
    private static bool _pendingGentleOnly = true;
    private static readonly List<Action> PendingCleanups = [];

    internal static int ActiveHeavyWindowCount => Math.Max(0, Volatile.Read(ref _activeHeavyWindows));

    internal static void RegisterWindowOpened()
    {
        Interlocked.Increment(ref _activeHeavyWindows);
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

            if (compactLoh)
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, gentleOnly ? GCCollectionMode.Optimized : GCCollectionMode.Forced, blocking: !gentleOnly, compacting: compactLoh);

            await Task.Delay(600, token).ConfigureAwait(false);
            if (token.IsCancellationRequested || Volatile.Read(ref _activeHeavyWindows) > 0)
                return;

            GC.WaitForPendingFinalizers();
            if (compactLoh)
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            // Blocking pass ensures LOH compaction and finalized WinRT/COM RCW cleanup finish
            // BEFORE trimming the working set so background GC does not immediately re-fault heap pages.
            GC.Collect(GC.MaxGeneration, gentleOnly ? GCCollectionMode.Optimized : GCCollectionMode.Forced, blocking: true, compacting: compactLoh);
            _ = SetProcessWorkingSetSizeEx(GetCurrentProcess(), new nint(-1), new nint(-1), 0);

            // Secondary settle trim catches pages touched while WinUI/DComp/disk-cache finalize after hide;
            // RegisterWindowOpened() cancels this immediately if the user opens another window.
            await Task.Delay(3500, token).ConfigureAwait(false);
            if (token.IsCancellationRequested || Volatile.Read(ref _activeHeavyWindows) > 0)
                return;

            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, gentleOnly ? GCCollectionMode.Optimized : GCCollectionMode.Forced, blocking: true, compacting: false);
            if (!gentleOnly)
            {
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
            }
            _ = SetProcessWorkingSetSizeEx(GetCurrentProcess(), new nint(-1), new nint(-1), 0);

            // Idle settle trim (~20s after last heavy window closed) reclaims late-finalizing COM/WinRT RCWs
            // and trims idle working-set page re-faults (cancelled immediately on RegisterWindowOpened).
            await Task.Delay(14000, token).ConfigureAwait(false);
            if (token.IsCancellationRequested || Volatile.Read(ref _activeHeavyWindows) > 0)
                return;

            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: true, compacting: false);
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
