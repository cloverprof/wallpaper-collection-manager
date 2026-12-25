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

        // W12.1 P1-3: Failed replay clears _pendingReplayPath & restores entry so next switch is not dropped
        var replayHist = new WallpaperSwitchHistory();
        replayHist.SeedCurrentIfEmpty(@"D:\ws\a\project.json", 0, "A");
        replayHist.RecordSwitch(@"D:\ws\b\project.json", 0, "B");
        check(replayHist.TryPopPrevious(_ => true, out var failedTarget, out _)
            && failedTarget.DisplayName == "A"
            && replayHist.BackCount == 0,
            "W12.1 P1-3: TryPopPrevious arms replay target A");
        replayHist.CancelPendingReplay(failedTarget.ProjectJsonPath, restoreEntry: true);
        check(replayHist.BackCount == 1
            && replayHist.Current?.DisplayName == "B"
            && replayHist.PeekPrevious(_ => true)?.DisplayName == "A",
            "W12.1 P1-3: CancelPendingReplay restores back stack and current desktop entry");
        // Subsequent legitimate switch to A must push B onto back stack (pending replay was cleared)
        replayHist.RecordSwitch(@"D:\ws\a\project.json", 0, "A");
        check(replayHist.Current?.DisplayName == "A"
            && replayHist.PeekPrevious(_ => true)?.DisplayName == "B",
            "W12.1 P1-3: Legitimate switch to A after cancelled replay records B in history");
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
        check(quickLook.Contains("QuickLookMaxStreamBytes", StringComparison.Ordinal)
            && quickLook.Contains("QuickLookMaxAnimatedGifBytes", StringComparison.Ordinal)
            && quickLook.Contains("stream.Size > QuickLookMaxStreamBytes", StringComparison.Ordinal)
            && quickLook.Contains("DecodePixelWidth = isGif", StringComparison.Ordinal),
            "W11.2 P1-1: QuickLook caps stream size (64 MB), animated GIF size (16 MB), and GIF DecodePixelWidth");
        check(quickLook.Contains("BindQuickLookWallpaper(nextWp, entries, nextIdx);", StringComparison.Ordinal)
            && !quickLook.Contains("WallpaperList.Items\n            .OfType<WallpaperGalleryEntry>()", StringComparison.Ordinal),
            "W11.2 P1-3: QuickLook step reuses resolved gallery entries without double scan");
        check(quickLook.Contains("ThemeService.Active.ThemeChanged += OnQuickLookThemeChanged;", StringComparison.Ordinal)
            && quickLook.Contains("ThemeService.Active.ThemeChanged -= OnQuickLookThemeChanged;", StringComparison.Ordinal)
            && quickLook.Contains("ApplyQuickLookThemeBrushes()", StringComparison.Ordinal),
            "W11.2 P1-4: QuickLook subscribes to ThemeChanged while open and unsubscribes on close");
        check(!quickLook.Contains("catch { }", StringComparison.Ordinal)
            && quickLook.Contains("HealthTypeLabel(wallpaper.WallpaperType)", StringComparison.Ordinal),
            "W11.2 P2: QuickLook avoids bare catch and localizes WallpaperType");
        check(quickLook.Contains("MainGrid.SizeChanged += OnQuickLookHostSizeChanged;", StringComparison.Ordinal)
            && quickLook.Contains("MainGrid.SizeChanged -= OnQuickLookHostSizeChanged;", StringComparison.Ordinal)
            && quickLook.Contains("if (TryApplyGalleryWallpaperImmediately(wp,", StringComparison.Ordinal),
            "W12.1 P1-1/P1-2: QuickLook resizes responsively on SizeChanged and avoids premature multi-monitor toast");

        string shellSrc = File.ReadAllText(Path.Combine(viewsDir, "MainPage.Shell.cs"));
        check(shellSrc.Contains("await _switchHistoryService.SwitchWallpaperAsync(", StringComparison.Ordinal)
            && shellSrc.Contains("_switchHistory.CancelPendingReplay(", StringComparison.Ordinal),
            "W12.1 P1-3: StepBackPreviousWallpaper awaits SwitchWallpaperAsync and cancels pending replay on failure");

        string appxManifest = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Package.appxmanifest"));
        check(appxManifest.Contains("Version=\"1.2.0.0\"", StringComparison.Ordinal),
            "W12.1 P2: Package.appxmanifest Version aligned to 1.2.0.0");

        string biliCoord = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "BilibiliHarvestCoordinator.cs"));
        check(!biliCoord.Contains("catch { }", StringComparison.Ordinal),
            "W12.1 P2: BilibiliHarvestCoordinator has zero bare catch blocks");

        string screenshotSvc = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "ScreenshotOcrService.cs"));
        check(screenshotSvc.Contains("MaxBatchImageFiles = 16", StringComparison.Ordinal)
            && screenshotSvc.Contains("MaxImageFileBytes = 32L * 1024 * 1024", StringComparison.Ordinal)
            && screenshotSvc.Contains("info.Length > MaxImageFileBytes", StringComparison.Ordinal)
            && screenshotSvc.Contains("stream.Size > (ulong)MaxImageFileBytes", StringComparison.Ordinal),
            "W11.2 P1-2: ScreenshotOcrService enforces 16-file batch cap and 32 MB file/stream size cap");

        string screenshotDlg = File.ReadAllText(Path.Combine(viewsDir, "WorkshopSubscribeDialog.Screenshot.cs"));
        check(screenshotDlg.Contains("ScreenshotOcrService.MaxBatchImageFiles", StringComparison.Ordinal)
            && screenshotDlg.Contains("ScreenshotOcrService.MaxImageFileBytes", StringComparison.Ordinal)
            && screenshotDlg.Contains("_dialogLifetimeCts.Token", StringComparison.Ordinal)
            && !screenshotDlg.Contains("DecodeImageFileAsync(file.Path, CancellationToken.None)", StringComparison.Ordinal)
            && !screenshotDlg.Contains("DecodeImageStreamAsync(stream, CancellationToken.None)", StringComparison.Ordinal),
            "W11.2 P1-2: WorkshopSubscribeDialog.Screenshot enforces batch/size caps and dialog lifetime CancellationToken");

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
