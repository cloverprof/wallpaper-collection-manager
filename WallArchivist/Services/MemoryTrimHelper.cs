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

    internal static void ScheduleTrim(bool compactLoh = true, Action? preTrimCleanup = null, int debounceMs = 1500)
    {
        CancellationToken token;
        lock (Gate)
        {
            if (preTrimCleanup is not null)
                PendingCleanups.Add(preTrimCleanup);
            _pendingCompactLoh |= compactLoh;
            try { _pendingCts?.Cancel(); } catch { }
            try { _pendingCts?.Dispose(); } catch { }
            _pendingCts = new CancellationTokenSource();
            token = _pendingCts.Token;
        }

        _ = RunDebouncedTrimAsync(token, Math.Max(0, debounceMs));
    }

    private static void CancelPending()
    {
        lock (Gate)
        {
            try { _pendingCts?.Cancel(); } catch { }
            try { _pendingCts?.Dispose(); } catch { }
            _pendingCts = null;
            _pendingCompactLoh = false;
            PendingCleanups.Clear();
        }
    }

    private static async Task RunDebouncedTrimAsync(CancellationToken token, int debounceMs)
    {
        try
        {
            if (debounceMs > 0)
                await Task.Delay(debounceMs, token).ConfigureAwait(false);
            if (token.IsCancellationRequested || Volatile.Read(ref _activeHeavyWindows) > 0)
                return;

            Action[] cleanups;
            bool compactLoh;
            lock (Gate)
            {
                if (token.IsCancellationRequested || Volatile.Read(ref _activeHeavyWindows) > 0)
                    return;
                cleanups = PendingCleanups.Count > 0 ? PendingCleanups.ToArray() : [];
                PendingCleanups.Clear();
                compactLoh = _pendingCompactLoh;
                _pendingCompactLoh = false;
            }

            foreach (var cleanup in cleanups)
                SafeInvoke(cleanup);

            if (compactLoh)
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: compactLoh);

            await Task.Delay(600, token).ConfigureAwait(false);
            if (token.IsCancellationRequested || Volatile.Read(ref _activeHeavyWindows) > 0)
                return;

            GC.WaitForPendingFinalizers();
            if (compactLoh)
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false, compacting: compactLoh);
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
