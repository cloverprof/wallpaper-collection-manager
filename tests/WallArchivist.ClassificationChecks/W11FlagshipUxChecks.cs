using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class W11FlagshipUxChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckSwitchHistoryCore(check);
        CheckW11SourceGuards(check);
        Console.WriteLine("W11 flagship UX checks passed.");
    }

    private static void CheckSwitchHistoryCore(Action<bool, string> check)
    {
        var history = new WallpaperSwitchHistory();
        check(history.BackCount == 0 && history.Current is null,
            "W11 F2: WallpaperSwitchHistory starts empty");

        // Seeding initial desktop wallpaper allows stepping back on the very first random click
        history.SeedCurrentIfEmpty(@"D:\ws\seed\project.json", -1, "Seed Wallpaper");
        history.RecordSwitch(@"D:\ws\w1\project.json", -1, "Wallpaper 1");
        check(history.BackCount == 1
            && history.PeekPrevious(_ => true)?.DisplayName == "Seed Wallpaper",
            "W11 F2: SeedCurrentIfEmpty enables stepping back after first switch");

        // Adjacent duplicate switch must NOT pollute back stack
        history.RecordSwitch(@"D:\ws\w1\project.json", -1, "Wallpaper 1");
        check(history.BackCount == 1,
            "W11 F2: Adjacent duplicate switch does not duplicate stack entry");

        // Bounded depth (20)
        for (int i = 2; i <= 25; i++)
            history.RecordSwitch($@"D:\ws\w{i}\project.json", 0, $"Wallpaper {i}");
        check(history.BackCount == WallpaperSwitchHistory.MaxDepth,
            "W11 F2: Back stack stays strictly bounded at MaxDepth=20");

        // Replay protection: popping previous and receiving the echo RecordSwitch must NOT re-push it
        int countBeforePop = history.BackCount;
        bool popped = history.TryPopPrevious(_ => true, out var target, out bool skipped);
        check(popped && !skipped && target.DisplayName == "Wallpaper 24" && history.BackCount == countBeforePop - 1,
            "W11 F2: TryPopPrevious returns most recent previous wallpaper");
        history.RecordSwitch(target.ProjectJsonPath, target.MonitorIndex, target.DisplayName);
        check(history.BackCount == countBeforePop - 1 && history.Current?.DisplayName == "Wallpaper 24",
            "W11 F2: Echo RecordSwitch during replay does not re-push onto stack");

        // Public Mode / missing file filtering skips disallowed items cleanly
        bool poppedSafe = history.TryPopPrevious(
            path => path.EndsWith(@"\w20\project.json", StringComparison.OrdinalIgnoreCase),
            out var safeTarget,
            out bool skippedSome);
        check(poppedSafe && skippedSome && safeTarget.DisplayName == "Wallpaper 20",
            "W11 F2: TryPopPrevious skips missing or Public-Mode-blocked entries until next safe match");

        bool poppedNone = history.TryPopPrevious(_ => false, out _, out bool skippedAll);
        check(!poppedNone && skippedAll && history.BackCount == 0,
            "W11 F2: TryPopPrevious reports skippedDisallowed=true when all remaining history is blocked");
    }

    private static void CheckW11SourceGuards(Action<bool, string> check)
    {
        string? repoRoot = FindRepoRoot();
        check(repoRoot is not null, "W11: Located repo root for flagship UX guards");
        if (repoRoot is null) return;

        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");

        string quickLook = File.ReadAllText(Path.Combine(viewsDir, "MainPage.QuickLook.cs"));
        check(quickLook.Contains("IsInteractiveInputOrControl", StringComparison.Ordinal)
            && quickLook.Contains("_isBatchMode", StringComparison.Ordinal)
            && quickLook.Contains("_tagOrganizer.IsActive", StringComparison.Ordinal)
            && quickLook.Contains("CloseQuickLookIfDisallowedByPublicMode", StringComparison.Ordinal)
            && quickLook.Contains("CloseQuickLookImmediate", StringComparison.Ordinal),
            "W11 F1: QuickLook guards text inputs, batch/organizer Space, Boss Key, and shutdown teardown");

        string ratings = File.ReadAllText(Path.Combine(viewsDir, "MainPage.RatingFilters.cs"));
        check(ratings.Contains("CloseQuickLookIfDisallowedByPublicMode();", StringComparison.Ordinal),
            "W11 F1: Public/Scenery mode closes non-Safe QuickLook immediately");

        string shell = File.ReadAllText(Path.Combine(viewsDir, "MainPage.Shell.cs"));
        check(shell.Contains("Key = VirtualKey.B, Modifiers = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift", StringComparison.Ordinal)
            && shell.Contains("if (CloseQuickLookIfOpen())", StringComparison.Ordinal)
            && shell.Contains("StepBackPreviousWallpaper", StringComparison.Ordinal),
            "W11 F2: Ctrl+Shift+B wired without Alt+Left conflict and Esc prioritizes closing QuickLook");

        string wsSub = File.ReadAllText(Path.Combine(viewsDir, "MainPage.WorkshopSubscribe.cs"));
        check(wsSub.Contains("_isDraggingGallery", StringComparison.Ordinal)
            && wsSub.Contains("IsTextInputControl", StringComparison.Ordinal)
            && wsSub.Contains("StandardDataFormats.Bitmap", StringComparison.Ordinal),
            "W11 F3: Main window Ctrl+V / image drop guards gallery drags and text input focus");

        string mainXaml = File.ReadAllText(Path.Combine(viewsDir, "MainPage.xaml"));
        check(mainXaml.Contains("x:Name=\"MainGrid\" AllowDrop=\"True\"", StringComparison.Ordinal),
            "W11 F3: MainGrid enables AllowDrop for external screenshot files");
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "WallArchivist", "WallArchivist.csproj")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }
}
