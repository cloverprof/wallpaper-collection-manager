using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class WaveM14TrayAndRelayChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckTrayIconSubclassAndPopupGuards(check);
        CheckWallpaperEngineRelayTimeoutCleanup(check).GetAwaiter().GetResult();
        Console.WriteLine("Wave M14 TrayIconService subclass & WE revealWallpaper relay cleanup checks passed.");
    }

    private static void CheckTrayIconSubclassAndPopupGuards(Action<bool, string> check)
    {
        var repo = CheckTestHelpers.FindRepoDirectory("WallArchivist", "Services", "TrayIconService.cs");
        check(repo is not null, "M14 P1-1: Located repo root for TrayIconService & WindowChrome");
        if (repo is null) return;

        string trayCs = File.ReadAllText(Path.Combine(repo.FullName, "WallArchivist", "Services", "TrayIconService.cs"));
        string chromeCs = File.ReadAllText(Path.Combine(repo.FullName, "WallArchivist", "Services", "WindowChrome.cs"));

        // 1. Safe comctl32 subclassing with zero raw SetWindowLongPtr(GWL_WNDPROC) / CallWindowProc
        check(trayCs.Contains("[DllImport(\"comctl32.dll\")]", StringComparison.Ordinal)
            && trayCs.Contains("SetWindowSubclass(", StringComparison.Ordinal)
            && trayCs.Contains("RemoveWindowSubclass(", StringComparison.Ordinal)
            && trayCs.Contains("DefSubclassProc(", StringComparison.Ordinal)
            && trayCs.Contains("WM_NCDESTROY", StringComparison.Ordinal),
            "M14 P1-1: TrayIconService uses comctl32 SetWindowSubclass/RemoveWindowSubclass/DefSubclassProc and cleans up on WM_NCDESTROY");

        check(!trayCs.Contains("SetWindowLongPtr", StringComparison.Ordinal)
            && !trayCs.Contains("GWL_WNDPROC", StringComparison.Ordinal)
            && !trayCs.Contains("CallWindowProc", StringComparison.Ordinal),
            "M14 P1-1: TrayIconService has 0 raw SetWindowLongPtr(GWL_WNDPROC) / CallWindowProc calls");

        // 2. Distinct uIdSubclass from WindowChrome.cs so chains never collide
        var chromeIdMatch = Regex.Match(chromeCs, @"private const nuint Id\s*=\s*0x([0-9A-Fa-f_]+);");
        var trayIdMatch = Regex.Match(trayCs, @"private const nuint SubclassId\s*=\s*0x([0-9A-Fa-f_]+);");
        bool parsedBothIds = chromeIdMatch.Success && trayIdMatch.Success
            && ulong.TryParse(chromeIdMatch.Groups[1].Value.Replace("_", "", StringComparison.Ordinal), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong chromeId)
            && ulong.TryParse(trayIdMatch.Groups[1].Value.Replace("_", "", StringComparison.Ordinal), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong trayId)
            && chromeId != trayId;
        check(parsedBothIds,
            "M14 P1-1: TrayIconService SubclassId is distinct from WindowChrome.Id");

        // 3. Deferred ShowContextMenu + reentrancy / shutdown guards + try/finally DestroyMenu
        check(trayCs.Contains("_window?.DispatcherQueue.TryEnqueue(ShowContextMenu);", StringComparison.Ordinal)
            && trayCs.Contains("if (_disposed || _menuOpen || _windowHandle == IntPtr.Zero || App.Current.IsExiting)", StringComparison.Ordinal)
            && trayCs.Contains("if (result == 0 || _disposed || App.Current.IsExiting)", StringComparison.Ordinal),
            "M14 P1-1: ShowContextMenu is deferred out of WndProc, guards _disposed/_menuOpen/IsExiting before & after TrackPopupMenu");

        bool destroyMenuInFinally = Regex.IsMatch(
            trayCs,
            @"TrackPopupMenu\([\s\S]*?\}\s*finally\s*\{\s*DestroyMenu\(hMenu\);\s*\}",
            RegexOptions.CultureInvariant);
        check(destroyMenuInFinally,
            "M14 P1-1: TrackPopupMenu is wrapped in try/finally { DestroyMenu(hMenu); } so HMENU never leaks");

        bool disposeDismissesMenu = trayCs.Contains("WM_CANCELMODE", StringComparison.Ordinal)
            && Regex.IsMatch(trayCs, @"if\s*\(!_disposed\)\s*\{\s*_disposed\s*=\s*true;", RegexOptions.CultureInvariant)
            && trayCs.Contains("RemoveWindowSubclassSafe();", StringComparison.Ordinal);
        check(disposeDismissesMenu,
            "M14 P1-1: Dispose marks _disposed before teardown, posts WM_CANCELMODE if popup is open, and removes subclass cleanly");
    }

    private static async Task CheckWallpaperEngineRelayTimeoutCleanup(Action<bool, string> check)
    {
        // 1. Source-level invariants: revealWallpaper uses WaitForRelayExitOrKillAsync with Kill(entireProcessTree: false)
        var repo = CheckTestHelpers.FindRepoDirectory("WallArchivist", "Services", "WallpaperEngineService.cs");
        check(repo is not null, "M14 P1-2: Located WallpaperEngineService.cs");
        if (repo is not null)
        {
            string weCs = File.ReadAllText(Path.Combine(repo.FullName, "WallArchivist", "Services", "WallpaperEngineService.cs"));
            check(weCs.Contains("await WaitForRelayExitOrKillAsync(command, TimeSpan.FromSeconds(5)).ConfigureAwait(false);", StringComparison.Ordinal)
                && weCs.Contains("command.Kill(entireProcessTree: false);", StringComparison.Ordinal)
                && weCs.Contains("catch (InvalidOperationException)", StringComparison.Ordinal),
                "M14 P1-2: OpenWallpaperConfigurationAsync delegates revealWallpaper timeout to WaitForRelayExitOrKillAsync with Kill(entireProcessTree: false)");
        }

        // 2. Runtime check: Hung relay process hits timeout -> throws WeIpcTimeout AND terminates the orphan process
        string systemDir = Environment.SystemDirectory;
        string pingExe = Path.Combine(systemDir, "ping.exe");
        string cmdExe = Path.Combine(systemDir, "cmd.exe");

        using (var hungRelay = Process.Start(new ProcessStartInfo(pingExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "-n", "30", "127.0.0.1" }
        })!)
        {
            bool threwTimeout = false;
            try
            {
                await WallpaperEngineService.WaitForRelayExitOrKillAsync(hungRelay, TimeSpan.FromMilliseconds(150)).ConfigureAwait(false);
            }
            catch (WorkshopDiagnosticException ex)
            {
                threwTimeout = ex.Diagnostic.Code == WorkshopDiagnostics.WeIpcTimeout().Code;
            }

            bool exitedAfterKill = hungRelay.WaitForExit(3000) && hungRelay.HasExited;
            check(threwTimeout && exitedAfterKill,
                $"M14 P1-2: Timed-out relay throws WeIpcTimeout and kills hung process cleanly (threw={threwTimeout}, exited={exitedAfterKill})");
        }

        // 3. Runtime check: Fast exit code 0 succeeds cleanly without killing
        using (var okRelay = Process.Start(new ProcessStartInfo(cmdExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "/c", "exit", "0" }
        })!)
        {
            await WallpaperEngineService.WaitForRelayExitOrKillAsync(okRelay, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            check(okRelay.HasExited && okRelay.ExitCode == 0,
                "M14 P1-2: Relay exiting with code 0 completes cleanly");

            // Calling TryTerminateTimedOutRelay on an already-exited process must not throw InvalidOperationException
            bool threwOnExited = false;
            try
            {
                WallpaperEngineService.TryTerminateTimedOutRelay(okRelay);
            }
            catch (Exception)
            {
                threwOnExited = true;
            }
            check(!threwOnExited,
                "M14 P1-2: TryTerminateTimedOutRelay ignores already-exited process safely");
        }

        // 4. Runtime check: Fast non-zero exit code surfaces WeIpcTimeout(exitCode)
        using (var failedRelay = Process.Start(new ProcessStartInfo(cmdExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "/c", "exit", "7" }
        })!)
        {
            bool threwNonZero = false;
            try
            {
                await WallpaperEngineService.WaitForRelayExitOrKillAsync(failedRelay, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (WorkshopDiagnosticException ex)
            {
                threwNonZero = ex.Diagnostic.Code == WorkshopDiagnostics.WeIpcTimeout(7).Code
                    && (ex.Diagnostic.TechnicalDetail?.Contains("7", StringComparison.Ordinal) ?? false);
            }
            check(threwNonZero,
                "M14 P1-2: Non-zero relay exit code throws WorkshopDiagnosticException with exit code detail");
        }
    }
}
