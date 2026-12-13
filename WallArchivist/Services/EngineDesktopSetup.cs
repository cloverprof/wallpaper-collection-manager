using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace WallArchivist.Services;

// Called only by the explicit configuration button. Never force-terminate a renderer
// or close an editor. The Engine otherwise overwrites config.json on shutdown.
internal static class EngineDesktopSetup
{
    internal static async Task EnableAsync(WallpaperEnginePlaylists store)
    {
        if (store.DesktopWallpaper().Enabled) return;
        string? restart = null;
        if (store.IsRunning())
        {
            string directory = Path.GetDirectoryName(store.ConfigPath)!;
            nint tray = FindWindow("WPETrayWindow", null);
            if (tray == 0 || GetWindowThreadProcessId(tray, out uint pid) == 0) throw new InvalidOperationException();
            using var engine = Process.GetProcessById((int)pid);
            string path = TryGetProcessPath(engine, out bool denied) ?? throw new InvalidOperationException();
            if (denied || !new[] { "wallpaper32.exe", "wallpaper64.exe" }.Any(name =>
                StringComparer.OrdinalIgnoreCase.Equals(Path.Combine(directory, name), path)))
                throw new InvalidOperationException();
            foreach (string name in new[] { "wallpaperui", "ui32", "ui64" })
            {
                var editors = Process.GetProcessesByName(name);
                try
                {
                    foreach (var editor in editors)
                    {
                        string? editorPath = TryGetProcessPath(editor, out bool editorDenied);
                        if (editorDenied || editorPath?.StartsWith(directory + Path.DirectorySeparatorChar,
                            StringComparison.OrdinalIgnoreCase) == true)
                            throw new InvalidOperationException();
                    }
                }
                finally { foreach (var editor in editors) editor.Dispose(); }
            }
            if (!PostMessage(tray, 0x0010 /* WM_CLOSE */, 0, 0)) throw new InvalidOperationException();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await engine.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            await store.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            restart = path;
        }
        try
        {
            store.EnableDesktopWallpaper();
            if (!store.DesktopWallpaper().Enabled) throw new InvalidDataException();
        }
        finally
        {
            if (restart is not null && !store.IsRunning())
            {
                using var process = Process.Start(new ProcessStartInfo(restart)
                {
                    WorkingDirectory = Path.GetDirectoryName(restart)!,
                    UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                    ArgumentList = { "-silent" }
                });
            }
        }
    }

    private static string? TryGetProcessPath(Process process, out bool accessDenied)
    {
        accessDenied = false;
        try { return process.MainModule?.FileName; }
        catch (InvalidOperationException) { return null; }
        catch (Win32Exception) { accessDenied = true; return null; }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindow(string type, string? name);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint window, uint message, nuint wp, nint lp);
}
