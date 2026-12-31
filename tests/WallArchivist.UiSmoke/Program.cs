using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Conditions;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;

namespace WallArchivist.UiSmoke;

/// <summary>
/// Zero-focus-steal, zero-clipboard-mutation WinUI 3 UI regression smoke runner built on MIT FlaUI.UIA3.
/// Never calls SendKeys, SendInput, keybd_event, mouse_event, SetForegroundWindow, or Clipboard setters.
/// Launches WallArchivist against an isolated temp --profile using --smoke-screenshot &lt;png&gt;.
/// </summary>
internal static class Program
{
    private const string DefaultLibrarySource = @"D:\AAA_Ddesk\games\WallArchivist\Library";
    private const uint WmClose = 0x0010;
    private const uint PwRenderFullContent = 0x00000002;

    private static readonly string[] CopiedProfileFiles =
    [
        "appearance.json",
        "onboarding.state.json",
        "tour.state.json",
        "session-state.json",
        "followed-theme.json",
        "theme-b1ec633d958d49839f5c2cdd5f2fd531.png",
        "groups.json",
        "classification.directory.json",
        "metadata.json",
        "workshop.scan-cache.json",
        "classification.workshop.json",
        "classification.rules.json"
    ];

    private sealed record SmokeOptions(string ExePath, string LibraryDir, string? ShotsDir);
    private sealed record PassConfig(string Label, int Mode, string Language, bool TestReopen);
    private sealed record WinSnapshot(nint Hwnd, string Title, int Width, int Height);

    [STAThread]
    private static int Main(string[] args)
    {
        NativeWin32.SetProcessDPIAware();
        try
        {
            var opts = ParseArgs(args);
            if (!File.Exists(opts.ExePath))
                throw new FileNotFoundException($"WallArchivist executable not found: {opts.ExePath}");

            if (Process.GetProcessesByName("WallArchivist") is { Length: > 0 } existing)
            {
                string pids = string.Join(", ", existing.Select(p => p.Id));
                throw new InvalidOperationException($"WallArchivist is already running (PID: {pids}). Refusing to interfere.");
            }

            if (opts.ShotsDir is not null)
                Directory.CreateDirectory(opts.ShotsDir);

            string tempProfile = Path.Combine(Path.GetTempPath(), $"wa-ui-smoke-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempProfile);
            uint clipboardSeqBefore = NativeWin32.GetClipboardSequenceNumber();

            try
            {
                SeedTempProfile(opts.LibraryDir, tempProfile);
                string samplePng = Path.Combine(tempProfile, "sample-screenshot.png");
                CreateSyntheticScreenshot(samplePng);

                PassConfig[] passes =
                [
                    new("dark_zh", Mode: 2, Language: "zh-CN", TestReopen: true),
                    new("light_zh", Mode: 1, Language: "zh-CN", TestReopen: false),
                    new("dark_en", Mode: 2, Language: "en-US", TestReopen: false)
                ];

                using var automation = new UIA3Automation();
                foreach (var pass in passes)
                    RunPass(automation, opts, tempProfile, samplePng, pass);

                uint clipboardSeqAfter = NativeWin32.GetClipboardSequenceNumber();
                if (clipboardSeqAfter != clipboardSeqBefore)
                    throw new InvalidOperationException($"Global clipboard sequence changed during smoke test ({clipboardSeqBefore} -> {clipboardSeqAfter})!");

                Console.WriteLine($"=== ALL {passes.Length} FLAUI UIA3 SMOKE PASSES PASSED (0 clipboard changes, 0 focus steals, 0 crashes) ===");
                return 0;
            }
            finally
            {
                try
                {
                    if (Directory.Exists(tempProfile))
                        Directory.Delete(tempProfile, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Console.WriteLine($"Cleanup note: {ex.Message}");
                }

                int remaining = Process.GetProcessesByName("WallArchivist").Length;
                Console.WriteLine($"Remaining WallArchivist processes: {remaining}");
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"UI SMOKE FAILED: {ex.Message}");
            return 1;
        }
    }

    private static SmokeOptions ParseArgs(string[] args)
    {
        string? exe = null;
        string library = DefaultLibrarySource;
        string? shots = null;

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--exe", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                exe = Path.GetFullPath(args[++i]);
            else if (args[i].Equals("--library", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                library = Path.GetFullPath(args[++i]);
            else if (args[i].Equals("--shots", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                shots = Path.GetFullPath(args[++i]);
        }

        if (string.IsNullOrWhiteSpace(exe))
            throw new ArgumentException("Usage: WallArchivist.UiSmoke --exe <WallArchivist.exe> [--library <dir>] [--shots <dir>]");

        return new SmokeOptions(exe, library, shots);
    }

    private static void SeedTempProfile(string librarySrc, string tempProfile)
    {
        if (!Directory.Exists(librarySrc))
            throw new DirectoryNotFoundException($"Library source directory not found: {librarySrc}");

        foreach (string fileName in CopiedProfileFiles)
        {
            string src = Path.Combine(librarySrc, fileName);
            if (File.Exists(src))
                File.Copy(src, Path.Combine(tempProfile, fileName), overwrite: true);
        }

        // Ensure appearance.json exists even if source library lacks one
        string appearancePath = Path.Combine(tempProfile, "appearance.json");
        if (!File.Exists(appearancePath))
            File.WriteAllText(appearancePath, "{}", new UTF8Encoding(false));
    }

    private static void ConfigureProfile(string tempProfile, int mode, string language)
    {
        string appearancePath = Path.Combine(tempProfile, "appearance.json");
        var obj = JsonNode.Parse(File.ReadAllText(appearancePath, Encoding.UTF8))?.AsObject() ?? new JsonObject();
        obj["mode"] = mode;
        obj["autoBackupEnabled"] = false;
        obj["autoCheckUpdates"] = false;
        obj["closeBehavior"] = "Exit";
        File.WriteAllText(
            appearancePath,
            obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));

        File.WriteAllText(Path.Combine(tempProfile, "language.txt"), language, new UTF8Encoding(false));
    }

    private static void RunPass(
        UIA3Automation automation,
        SmokeOptions opts,
        string tempProfile,
        string samplePng,
        PassConfig pass)
    {
        Console.WriteLine($"=== PASS: {pass.Label} (mode={pass.Mode}, lang={pass.Language}, reopen={pass.TestReopen}) ===");
        ConfigureProfile(tempProfile, pass.Mode, pass.Language);

        // Delete any old crash logs before this pass
        foreach (string log in Directory.GetFiles(tempProfile, "*crash*.log"))
            File.Delete(log);

        var startInfo = new ProcessStartInfo(opts.ExePath)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(opts.ExePath) ?? Environment.CurrentDirectory
        };
        startInfo.ArgumentList.Add("--profile");
        startInfo.ArgumentList.Add(tempProfile);
        startInfo.ArgumentList.Add("--smoke-screenshot");
        startInfo.ArgumentList.Add(samplePng);

        using var proc = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to launch {opts.ExePath}");

        int focusStealHits = 0;
        string phase = "launch";
        nint lastLoggedFg = 0;
        using var watchCts = new CancellationTokenSource();
        var watchTask = Task.Run(async () =>
        {
            while (!watchCts.IsCancellationRequested)
            {
                nint fg = NativeWin32.GetForegroundWindow();
                if (fg != 0)
                {
                    NativeWin32.GetWindowThreadProcessId(fg, out uint fgPid);
                    if (fgPid == (uint)proc.Id)
                    {
                        Interlocked.Increment(ref focusStealHits);
                        if (fg != lastLoggedFg)
                        {
                            lastLoggedFg = fg;
                            var sb = new StringBuilder(256);
                            _ = NativeWin32.GetWindowText(fg, sb, sb.Capacity);
                            Console.WriteLine($"  [FG-WATCH] WallArchivist gained focus during phase='{Volatile.Read(ref phase)}' title='{sb}' hwnd=0x{fg:X}");
                        }
                    }
                }
                try { await Task.Delay(50, watchCts.Token); }
                catch (OperationCanceledException) { break; }
            }
        });

        try
        {
            // Both MainWindow and WorkshopBrowserWindow (opened via --smoke-screenshot) must appear cleanly.
            var initialWins = WaitForVisibleWindows(proc.Id, minCount: 2, timeout: TimeSpan.FromSeconds(30));
            if (initialWins.Count < 2)
                throw new TimeoutException($"Expected 2 visible windows (Main + WorkshopBrowser) in {pass.Label}, saw {initialWins.Count}.");

            var mainWin = initialWins.OrderByDescending(w => w.Width * w.Height).First();
            var wsWin = initialWins.First(w => w.Hwnd != mainWin.Hwnd);
            // WorkshopBrowserWindow might be larger than a docked MainWindow, so identify MainWindow by AutomationId/title.
            foreach (var w in initialWins)
            {
                if (string.Equals(w.Title, "WallArchivist", StringComparison.OrdinalIgnoreCase))
                    mainWin = w;
                else
                    wsWin = w;
            }
            if (wsWin.Hwnd == mainWin.Hwnd)
                wsWin = initialWins.First(w => w.Hwnd != mainWin.Hwnd);

            Console.WriteLine($"  MainWindow: '{mainWin.Title}' ({mainWin.Width}x{mainWin.Height})");
            Console.WriteLine($"  WorkshopBrowserWindow: '{wsWin.Title}' ({wsWin.Width}x{wsWin.Height})");

            // Wait for local screenshot OCR/card detection to produce card #1-1 via UIA3 AutomationId (TextBox peer, zero clipboard!)
            var wsRoot = automation.FromHandle(wsWin.Hwnd);
            var cf = automation.ConditionFactory;
            var queryEl = WaitForElement(wsRoot, cf.ByAutomationId("WsScreenshotCardQuery_1_1"), TimeSpan.FromSeconds(15));
            if (queryEl is null)
            {
                if (opts.ShotsDir is not null)
                    CapturePrintWindow(wsWin.Hwnd, Path.Combine(opts.ShotsDir, $"{pass.Label}_debug_missing_card.png"));
                DumpAutomationSummary(wsRoot);
                throw new TimeoutException($"Screenshot card query box WsScreenshotCardQuery_1_1 did not appear in {pass.Label}.");
            }

            var statusEl = wsRoot.FindFirstDescendant(cf.ByAutomationId("WsScreenshotStatusText"));
            string statusText = statusEl?.Name ?? "";
            Console.WriteLine($"  Status: {statusText}");

            // Interact via pure UIA3 ValuePattern & TogglePattern on dark_zh
            if (pass.TestReopen)
            {
                Volatile.Write(ref phase, "value-pattern");
                if (!queryEl.Patterns.Value.IsSupported)
                    throw new InvalidOperationException("WsScreenshotCardQuery_1_1 does not support ValuePattern.");
                queryEl.Patterns.Value.Pattern.SetValue("Starlight City Rain");
                string roundTrip = queryEl.Patterns.Value.Pattern.Value.Value;
                if (!string.Equals(roundTrip, "Starlight City Rain", StringComparison.Ordinal))
                    throw new InvalidOperationException($"ValuePattern round-trip mismatch: '{roundTrip}'.");
                Console.WriteLine($"  UIA3 ValuePattern verified: '{roundTrip}'");

                Volatile.Write(ref phase, "toggle-pattern");
                var sceneCheck = WaitForElement(wsRoot, cf.ByAutomationId("WsScreenshotTypeSceneCheck"), TimeSpan.FromSeconds(5))
                    ?? throw new InvalidOperationException("Missing WsScreenshotTypeSceneCheck.");
                if (!sceneCheck.Patterns.Toggle.IsSupported)
                    throw new InvalidOperationException("WsScreenshotTypeSceneCheck does not support TogglePattern.");
                var beforeToggle = sceneCheck.Patterns.Toggle.Pattern.ToggleState.Value;
                sceneCheck.Patterns.Toggle.Pattern.Toggle();
                var afterToggle = sceneCheck.Patterns.Toggle.Pattern.ToggleState.Value;
                if (beforeToggle == afterToggle)
                    throw new InvalidOperationException("TogglePattern did not change WsScreenshotTypeSceneCheck state.");
                sceneCheck.Patterns.Toggle.Pattern.Toggle();
                Console.WriteLine($"  UIA3 TogglePattern verified: {beforeToggle} -> {afterToggle} -> {sceneCheck.Patterns.Toggle.Pattern.ToggleState.Value}");
            }

            Thread.Sleep(500);
            proc.Refresh();
            Console.WriteLine($"  Resources: WS={Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1)} MB, Handles={proc.HandleCount}, Responding={proc.Responding}");
            if (!proc.Responding)
                throw new InvalidOperationException($"Process stopped responding in {pass.Label}.");

            if (opts.ShotsDir is not null)
            {
                string shot1 = Path.Combine(opts.ShotsDir, $"{pass.Label}_01.png");
                CapturePrintWindow(wsWin.Hwnd, shot1);
                Console.WriteLine($"  Saved: {shot1}");
            }

            if (pass.TestReopen)
            {
                Volatile.Write(ref phase, "clear-button");
                // Verify Clear button via InvokePattern
                var clearBtn = WaitForElement(wsRoot, cf.ByAutomationId("WsScreenshotClearButton"), TimeSpan.FromSeconds(5))
                    ?? throw new InvalidOperationException("Missing WsScreenshotClearButton.");
                InvokeOrToggle(clearBtn, "WsScreenshotClearButton");
                if (!WaitForCondition(() => wsRoot.FindFirstDescendant(cf.ByAutomationId("WsScreenshotCardQuery_1_1")) is null
                        && clearBtn.IsEnabled == false, TimeSpan.FromSeconds(8)))
                    throw new TimeoutException("Expected screenshot cards cleared and Clear button disabled after Invoke Clear.");
                Console.WriteLine("  UIA3 InvokePattern Clear verified (0 cards, Clear disabled).");

                Volatile.Write(ref phase, "hide-for-reuse");
                // Trigger HideForReuse via WM_CLOSE
                NativeWin32.PostMessage(wsWin.Hwnd, WmClose, 0, 0);
                var afterHide = WaitForVisibleWindowCount(proc.Id, expectedCount: 1, TimeSpan.FromSeconds(8));
                Console.WriteLine($"  After HideForReuse visible windows: {afterHide.Count}");
                if (afterHide.Count != 1)
                    throw new InvalidOperationException($"Expected 1 visible window after HideForReuse, got {afterHide.Count}.");

                Volatile.Write(ref phase, "reopen");
                // Reopen WorkshopBrowserWindow via UIA3 InvokePattern on MainWindow SubscribeWorkshopButton
                var mainRoot = automation.FromHandle(mainWin.Hwnd);
                var wsButton = WaitForElement(mainRoot, cf.ByAutomationId("SubscribeWorkshopButton"), TimeSpan.FromSeconds(8))
                    ?? throw new InvalidOperationException("Could not find SubscribeWorkshopButton on MainWindow.");
                InvokeOrToggle(wsButton, "SubscribeWorkshopButton");

                var reopenedWins = WaitForVisibleWindows(proc.Id, minCount: 2, TimeSpan.FromSeconds(10));
                if (reopenedWins.Count < 2)
                    throw new TimeoutException("WorkshopBrowserWindow failed to reopen after HideForReuse!");
                var wsReopen = reopenedWins.First(w => w.Hwnd != mainWin.Hwnd);
                Console.WriteLine($"  Reopened WorkshopBrowserWindow: '{wsReopen.Title}' ({wsReopen.Width}x{wsReopen.Height})");

                Volatile.Write(ref phase, "reopen-switch-tab");
                // Switch to Screenshot tab via UIA3 and verify clean state (0 stale cards, Clear disabled)
                var wsReopenRoot = automation.FromHandle(wsReopen.Hwnd);
                var shotTabBtn = WaitForElement(wsReopenRoot, cf.ByAutomationId("ScreenshotModeButton"), TimeSpan.FromSeconds(8))
                    ?? throw new InvalidOperationException("Could not find ScreenshotModeButton on reopened window.");
                InvokeOrToggle(shotTabBtn, "ScreenshotModeButton");

                var reopenedClear = WaitForElement(wsReopenRoot, cf.ByAutomationId("WsScreenshotClearButton"), TimeSpan.FromSeconds(8))
                    ?? throw new TimeoutException("Expected WsScreenshotClearButton on reopened Screenshot tab.");
                if (reopenedClear.IsEnabled)
                    throw new InvalidOperationException("Expected WsScreenshotClearButton disabled on reopened clean state.");
                if (wsReopenRoot.FindFirstDescendant(cf.ByAutomationId("WsScreenshotCardQuery_1_1")) is not null)
                    throw new InvalidOperationException("Stale card WsScreenshotCardQuery_1_1 persisted across HideForReuse!");

                Thread.Sleep(600);
                if (opts.ShotsDir is not null)
                {
                    string shot2 = Path.Combine(opts.ShotsDir, $"{pass.Label}_02_reopen.png");
                    CapturePrintWindow(wsReopen.Hwnd, shot2);
                    Console.WriteLine($"  Saved: {shot2}");
                }
                Console.WriteLine("  HideForReuse reopen verified clean (0 stale cards).");
            }

            Volatile.Write(ref phase, "closing");
            // Clean exit via WM_CLOSE on MainWindow
            NativeWin32.PostMessage(mainWin.Hwnd, WmClose, 0, 0);
            if (!proc.WaitForExit(12000))
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(3000);
                throw new TimeoutException($"WallArchivist did not exit cleanly within 12s in {pass.Label}.");
            }
            Console.WriteLine($"  Clean exit: ExitCode={proc.ExitCode}");
            if (proc.ExitCode != 0)
                throw new InvalidOperationException($"Non-zero ExitCode={proc.ExitCode} in {pass.Label}.");
        }
        finally
        {
            watchCts.Cancel();
            try { watchTask.Wait(2000); } catch (AggregateException) { }
            if (!proc.HasExited)
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(3000);
                }
                catch (InvalidOperationException) { }
            }
        }

        if (focusStealHits > 0)
            throw new InvalidOperationException($"Focus steal detected in {pass.Label}: WallArchivist became foreground window {focusStealHits} sample(s)!");

        string[] crashLogs = Directory.GetFiles(tempProfile, "*crash*.log");
        if (crashLogs.Length > 0)
            throw new InvalidOperationException($"Crash log detected in {pass.Label}: {string.Join(", ", crashLogs)}");
    }

    private static void InvokeOrToggle(AutomationElement el, string name)
    {
        if (el.Patterns.Invoke.IsSupported)
        {
            el.Patterns.Invoke.Pattern.Invoke();
            return;
        }
        if (el.Patterns.Toggle.IsSupported)
        {
            el.Patterns.Toggle.Pattern.Toggle();
            return;
        }
        throw new InvalidOperationException($"Element '{name}' supports neither InvokePattern nor TogglePattern.");
    }

    private static bool WaitForCondition(Func<bool> predicate, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            try
            {
                if (predicate())
                    return true;
            }
            catch (COMException) { }
            Thread.Sleep(200);
        }
        return false;
    }

    private static void DumpAutomationSummary(AutomationElement root)
    {
        try
        {
            var items = root.FindAllDescendants().Take(40);
            Console.WriteLine("  --- UIA3 descendants snapshot (first 40) ---");
            foreach (var el in items)
            {
                try { Console.WriteLine($"    [{el.ControlType}] Aid='{el.AutomationId}' Name='{el.Name}'"); }
                catch (COMException) { }
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            Console.WriteLine($"  UIA3 dump skipped: {ex.Message}");
        }
    }

    private static AutomationElement? WaitForElement(AutomationElement root, ConditionBase condition, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            try
            {
                var found = root.FindFirstDescendant(condition);
                if (found is not null)
                    return found;
            }
            catch (COMException) { }
            Thread.Sleep(200);
        }
        return null;
    }

    private static List<WinSnapshot> WaitForVisibleWindows(int pid, int minCount, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            var wins = GetVisibleWindows(pid);
            if (wins.Count >= minCount) return wins;
            Thread.Sleep(250);
        }
        return GetVisibleWindows(pid);
    }

    private static List<WinSnapshot> WaitForVisibleWindowCount(int pid, int expectedCount, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            var wins = GetVisibleWindows(pid);
            if (wins.Count == expectedCount) return wins;
            Thread.Sleep(200);
        }
        return GetVisibleWindows(pid);
    }

    private static List<WinSnapshot> GetVisibleWindows(int pid)
    {
        var list = new List<WinSnapshot>();
        NativeWin32.EnumWindows((hWnd, _) =>
        {
            NativeWin32.GetWindowThreadProcessId(hWnd, out uint wpid);
            if (wpid != (uint)pid || !NativeWin32.IsWindowVisible(hWnd))
                return true;
            if (!NativeWin32.GetWindowRect(hWnd, out var r))
                return true;
            int w = r.Right - r.Left;
            int h = r.Bottom - r.Top;
            if (w < 200 || h < 150)
                return true;
            var sb = new StringBuilder(512);
            _ = NativeWin32.GetWindowText(hWnd, sb, sb.Capacity);
            list.Add(new WinSnapshot(hWnd, sb.ToString(), w, h));
            return true;
        }, 0);
        return list;
    }

    private static void CapturePrintWindow(nint hwnd, string outPng)
    {
        if (!NativeWin32.GetWindowRect(hwnd, out var r))
            throw new InvalidOperationException($"GetWindowRect failed for HWND {hwnd}.");
        int w = Math.Max(1, r.Right - r.Left);
        int h = Math.Max(1, r.Bottom - r.Top);
        using var bmp = new Bitmap(w, h);
        using (var g = Graphics.FromImage(bmp))
        {
            nint hdc = g.GetHdc();
            try { NativeWin32.PrintWindow(hwnd, hdc, PwRenderFullContent); }
            finally { g.ReleaseHdc(hdc); }
        }
        bmp.Save(outPng, ImageFormat.Png);
    }

    private static void CreateSyntheticScreenshot(string outPath)
    {
        using var bmp = new Bitmap(1280, 720);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.FromArgb(255, 22, 26, 36));

        var cards = new[]
        {
            (X: 60, Y: 80, W: 540, H: 460, C1: Color.FromArgb(255, 42, 82, 152), C2: Color.FromArgb(255, 118, 75, 162), Title: "Starlight City Rain 4K"),
            (X: 660, Y: 80, W: 540, H: 460, C1: Color.FromArgb(255, 24, 110, 120), C2: Color.FromArgb(255, 210, 120, 70), Title: "Sakura Night Train Scene")
        };

        using var fontTitle = new Font("Segoe UI", 22, FontStyle.Bold);
        using var fontSub = new Font("Segoe UI", 14, FontStyle.Regular);
        using var subBrush = new SolidBrush(Color.FromArgb(255, 210, 220, 235));
        using var cardBg = new SolidBrush(Color.FromArgb(255, 34, 40, 54));

        foreach (var c in cards)
        {
            g.FillRectangle(cardBg, c.X, c.Y, c.W, c.H);
            var imgRect = new Rectangle(c.X + 16, c.Y + 16, c.W - 32, 340);
            using var grad = new LinearGradientBrush(imgRect, c.C1, c.C2, 45f);
            g.FillRectangle(grad, imgRect);
            g.FillEllipse(Brushes.LemonChiffon, c.X + 370, c.Y + 54, 76, 76);
            Point[] pts =
            [
                new(c.X + 16, c.Y + 356),
                new(c.X + 170, c.Y + 190),
                new(c.X + 330, c.Y + 290),
                new(c.X + 460, c.Y + 160),
                new(c.X + c.W - 16, c.Y + 356)
            ];
            g.FillPolygon(Brushes.MidnightBlue, pts);
            g.DrawString(c.Title, fontTitle, Brushes.White, c.X + 20, c.Y + 372);
            g.DrawString("Wallpaper Engine 3840x2160", fontSub, subBrush, c.X + 20, c.Y + 414);
        }

        bmp.Save(outPath, ImageFormat.Png);
    }

    private static class NativeWin32
    {
        public delegate bool EnumWindowsProc(nint hWnd, nint lParam);

        [StructLayout(LayoutKind.Sequential)]
        public struct Rect
        {
            public int Left, Top, Right, Bottom;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindowVisible(nint hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowText(nint hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowRect(nint hWnd, out Rect lpRect);

        [DllImport("user32.dll")]
        public static extern nint GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern uint GetClipboardSequenceNumber();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PostMessage(nint hWnd, uint msg, nint wParam, nint lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PrintWindow(nint hWnd, nint hdcBlt, uint nFlags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetProcessDPIAware();
    }
}
