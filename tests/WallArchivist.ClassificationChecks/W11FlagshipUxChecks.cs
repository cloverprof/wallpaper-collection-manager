using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class W11FlagshipUxChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckSwitchHistoryCore(check);
        CheckW13MemoryOptimizationCore(check);
        CheckW11SourceGuards(check);
        Console.WriteLine("W11 flagship UX checks passed.");
    }

    private static void CheckW13MemoryOptimizationCore(Action<bool, string> check)
    {
        // W13.1 #2: AppearanceSettings normal CacheCapacity reduced from 128 -> 80
        var normal = new AppearanceSettings();
        var lowMem = normal with { LowMemory = true };
        check(normal.CacheCapacity == 80 && lowMem.CacheCapacity == 36,
            "W13.1: AppearanceSettings CacheCapacity is 80 (normal) and 36 (LowMemory)");

        // W13.1 #4: WallpaperType & WorkshopTags string interning deduplicates repeated strings
        string typeA = WallpaperEngineService.InternWallpaperType(new string("Scene".ToCharArray()))!;
        string typeB = WallpaperEngineService.InternWallpaperType(new string("Scene".ToCharArray()))!;
        check(ReferenceEquals(typeA, typeB),
            "W13.1: InternWallpaperType returns canonical reference for repeated WallpaperType");

        var tagsA = WallpaperEngineService.InternWorkshopTags([new string("Anime".ToCharArray()), new string("4K".ToCharArray())]);
        var tagsB = WallpaperEngineService.InternWorkshopTags([new string("Anime".ToCharArray()), new string("4K".ToCharArray())]);
        check(ReferenceEquals(tagsA[0], tagsB[0]) && ReferenceEquals(tagsA[1], tagsB[1]),
            "W13.1: InternWorkshopTags deduplicates repeated tag strings across wallpapers");
        check(ReferenceEquals(WallpaperEngineService.InternWorkshopTags(null), WallpaperEngineService.InternWorkshopTags([])),
            "W13.1: InternWorkshopTags shares singleton empty array");

        // W13.2 P0-#3: Bright/busy cover shadow boost (0.86 title / 0.92 meta) leaves dark covers untouched
        byte darkCalm = CardLayoutSpec.PackRegionLuma(0.15, 0.04);
        var (darkTitle, darkMeta) = CardLayoutSpec.ResolveCleanOverlayShadowOpacities(darkCalm);
        float baseDark = CardLayoutSpec.ResolveGlyphShadowOpacity(darkCalm);
        check(Math.Abs(darkTitle - baseDark) < 0.001f && Math.Abs(darkMeta - baseDark) < 0.001f,
            "W13.2: Dark calm covers keep standard CleanOverlay shadow opacity");

        byte whiteCalm = CardLayoutSpec.PackRegionLuma(0.85, 0.04);
        var (whiteTitle, whiteMeta) = CardLayoutSpec.ResolveCleanOverlayShadowOpacities(whiteCalm);
        check(Math.Abs(whiteTitle - 0.86f) < 0.001f && Math.Abs(whiteMeta - 0.92f) < 0.001f,
            "W13.2: Bright white covers (MeanLuma >= 0.72) boost CleanOverlay shadows to 0.86 / 0.92");

        CheckW15SteamOobeCore(check);
    }

    private static void CheckW15SteamOobeCore(Action<bool, string> check)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "wa-w15-steam-" + Guid.NewGuid().ToString("N"));
        string steamRoot = Path.Combine(tempRoot, "PortableSteam");
        string steamApps = Path.Combine(steamRoot, "steamapps");
        string workshop431960 = Path.Combine(steamApps, "workshop", "content", "431960");
        string weDir = Path.Combine(steamApps, "common", "wallpaper_engine");
        string randomDir = Path.Combine(tempRoot, "NotSteam");
        string profileDir = Path.Combine(tempRoot, "profile");
        Directory.CreateDirectory(workshop431960);
        Directory.CreateDirectory(weDir);
        Directory.CreateDirectory(randomDir);
        Directory.CreateDirectory(profileDir);
        try
        {
            check(string.Equals(SteamLibraryService.ResolveLibraryRootFromUserFolder(steamRoot), steamRoot, StringComparison.OrdinalIgnoreCase),
                "W15.1 OOBE-1: ResolveLibraryRootFromUserFolder accepts Steam root");
            check(string.Equals(SteamLibraryService.ResolveLibraryRootFromUserFolder(steamApps), steamRoot, StringComparison.OrdinalIgnoreCase),
                "W15.1 OOBE-1: ResolveLibraryRootFromUserFolder resolves steamapps -> Steam root");
            check(string.Equals(SteamLibraryService.ResolveLibraryRootFromUserFolder(workshop431960), steamRoot, StringComparison.OrdinalIgnoreCase),
                "W15.1 OOBE-1: ResolveLibraryRootFromUserFolder resolves workshop/content/431960 -> Steam root");
            check(string.Equals(SteamLibraryService.ResolveLibraryRootFromUserFolder(weDir), steamRoot, StringComparison.OrdinalIgnoreCase),
                "W15.1 OOBE-1: ResolveLibraryRootFromUserFolder resolves common/wallpaper_engine -> Steam root");
            check(SteamLibraryService.ResolveLibraryRootFromUserFolder(randomDir) is null,
                "W15.1 OOBE-1: ResolveLibraryRootFromUserFolder rejects unrelated folders");

            bool added = SteamLibraryService.TryAddCustomLibraryPath(workshop431960, out string? resolved, profileDir);
            var loaded = SteamLibraryService.LoadCustomLibraryPaths(profileDir);
            check(added
                && string.Equals(resolved, steamRoot, StringComparison.OrdinalIgnoreCase)
                && loaded.Count == 1
                && string.Equals(loaded[0], steamRoot, StringComparison.OrdinalIgnoreCase),
                "W15.1 OOBE-1: TryAddCustomLibraryPath persists normalized root atomically and reloads cleanly");

            // W16.1 P1: Drive root normalization MUST preserve trailing backslash ("D:\", never drive-relative "D:")
            check(string.Equals(SteamLibraryService.NormalizeLibraryRootPath(@"D:\"), @"D:\", StringComparison.OrdinalIgnoreCase)
                && string.Equals(SteamLibraryService.NormalizeLibraryRootPath(@"D:\\"), @"D:\", StringComparison.OrdinalIgnoreCase)
                && string.Equals(SteamLibraryService.NormalizeLibraryRootPath(@"D:\Steam\"), @"D:\Steam", StringComparison.OrdinalIgnoreCase),
                "W16.1 P1: NormalizeLibraryRootPath preserves drive root trailing backslash while trimming subdirs");

            // W16.1 P2: Malformed entry in custom-steam-paths.json must not discard remaining valid entries
            File.WriteAllText(
                Path.Combine(profileDir, SteamLibraryService.CustomSteamPathsFileName),
                System.Text.Json.JsonSerializer.Serialize(new[] { "bad\0path", steamRoot }));
            var resilient = SteamLibraryService.LoadCustomLibraryPaths(profileDir);
            check(resilient.Count == 1 && string.Equals(resilient[0], steamRoot, StringComparison.OrdinalIgnoreCase),
                "W16.1 P2: LoadCustomLibraryPaths skips invalid entries without dropping valid paths");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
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

        // W18.1 P1: Public Mode / General Scenery candidate filter locks playlists & Random Pick Deck
        var safeWp = new WallpaperInfo { Title = "Safe", ProjectRating = WallpaperContentRating.Everyone };
        var mildWp = new WallpaperInfo { Title = "Mild", ProjectRating = WallpaperContentRating.Questionable };
        var adultWp = new WallpaperInfo { Title = "Adult", ProjectRating = WallpaperContentRating.Mature };
        var unknownWp = new WallpaperInfo { Title = "Unknown", ProjectRating = WallpaperContentRating.Unknown };
        WallpaperInfo[] mix = [safeWp, mildWp, adultWp, unknownWp];

        var unrestricted = WallpaperSwitchHistory.FilterAllowedWallpapers(mix, publicSafeOnly: false);
        check(unrestricted.Length == 4,
            "W18.1: FilterAllowedWallpapers preserves all entries when Public Mode is off");

        var publicOnly = WallpaperSwitchHistory.FilterAllowedWallpapers(mix, publicSafeOnly: true);
        check(publicOnly.Length == 1 && ReferenceEquals(publicOnly[0], safeWp),
            "W18.1: FilterAllowedWallpapers strictly retains only Safe (Everyone) wallpapers in Public Mode");

        var sceneryOnly = WallpaperSwitchHistory.FilterAllowedWallpapers(mix, publicSafeOnly: true,
            sceneryPredicate: wp => ReferenceEquals(wp, safeWp));
        check(sceneryOnly.Length == 1 && ReferenceEquals(sceneryOnly[0], safeWp),
            "W18.1: FilterAllowedWallpapers applies scenery predicate when GeneralSceneryOnly is active");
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
        check(appxManifest.Contains("Version=\"1.3.0.0\"", StringComparison.Ordinal),
            "W13 W5: Package.appxmanifest Version aligned to 1.3.0.0");

        string biliCoord = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "BilibiliHarvestCoordinator.cs"));
        check(!biliCoord.Contains("catch { }", StringComparison.Ordinal),
            "W12.1 P2: BilibiliHarvestCoordinator has zero bare catch blocks");

        // W13.1 source guards
        string mainVm = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "ViewModels", "MainViewModel.cs"));
        check(mainVm.Contains("MemoryTrimHelper.ScheduleTrim(compactLoh: true, debounceMs: 4000, gentle: true)", StringComparison.Ordinal),
            "W13.1 #1: Cold-start LoadWallpapersAsync schedules gentle 4000ms post-startup MemoryTrimHelper pass");

        string memTrim = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "MemoryTrimHelper.cs"));
        check(memTrim.Contains("int debounceMs = 1500, bool gentle = false", StringComparison.Ordinal)
            && !memTrim.Contains("catch { }", StringComparison.Ordinal),
            "W13.1 #1: MemoryTrimHelper supports debounceMs + gentle mode with zero bare catch");

        string mainVmClass = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "ViewModels", "MainViewModel.Classification.cs"));
        check(mainVmClass.Contains("new List<WallpaperInfo>(source.Count)", StringComparison.Ordinal)
            && mainVmClass.Contains("GetWallpapersByPathLookup()", StringComparison.Ordinal)
            && !mainVmClass.Contains("scope.ToDictionary(wallpaper => wallpaper.ProjectJsonPath!", StringComparison.Ordinal),
            "W13.1 #3: FilterWallpapersCore pre-sizes list and ClassificationFolderOptions reuses cached byPath lookup");

        // W13.2 Astra UI polish guards
        string biliTheme = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Theme.cs"));
        string biliCell = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.CandidateCell.cs"));
        check(biliTheme.Contains("palette.Panel.A * 0.45", StringComparison.Ordinal)
            && biliTheme.Contains("palette.Panel.A * 0.65", StringComparison.Ordinal)
            && biliCell.Contains("ShadowBlurRadius: 2f", StringComparison.Ordinal)
            && biliCell.Contains("ShadowOpacity: 0.65f", StringComparison.Ordinal),
            "W13.2 P0-1: Bilibili candidate meta scales scrim with palette.Panel.A and adds 0.65 glyph shadow");

        check(!quickLook.Contains("Color.FromArgb(0xC2", StringComparison.Ordinal)
            && !quickLook.Contains("Color.FromArgb(0xE8", StringComparison.Ordinal)
            && !quickLook.Contains("Color.FromArgb(0x52", StringComparison.Ordinal)
            && quickLook.Contains("palette.Panel.A * 0.65", StringComparison.Ordinal),
            "W13.2 P0-2: QuickLook removes hardcoded dark fills and scales with darkLiveGlass palette");

        string mainXaml = File.ReadAllText(Path.Combine(viewsDir, "MainPage.xaml"));
        string glassStyles = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Styles", "GlassControls.xaml"));
        check(glassStyles.Contains("Opacity=\"0.94\"", StringComparison.Ordinal)
            && mainXaml.Contains("Padding=\"32,0,4,0\"", StringComparison.Ordinal),
            "W13.2 P1-5: Search placeholder raised to 0.94 opacity and SearchBox padding optically centered");

        string wsXaml = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.xaml"));
        check(wsXaml.Contains("ExploreStatusBar\" Grid.Row=\"4\" Height=\"40\"", StringComparison.Ordinal)
            && wsXaml.Contains("PageJumpInput\" Width=\"54\" Height=\"28\"", StringComparison.Ordinal),
            "W13.2 P1-6: Workshop bottom pagination bar upgraded to 40 DIP with 54x28 13px page input");

        string scrubber = File.ReadAllText(Path.Combine(viewsDir, "StudioScrubberBar.cs"));
        check(scrubber.Contains("Width = 1,", StringComparison.Ordinal)
            && scrubber.Contains("Height = 15,", StringComparison.Ordinal)
            && scrubber.Contains("- 0.5;", StringComparison.Ordinal),
            "W13.2 P2-8: StudioScrubberBar zero-tick refined to 1x15 DIP");

        // W14.1 long-tail race, allocation & shortcut guards
        string biliCmds = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Commands.cs"));
        string biliDl = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.DownloadTracker.cs"));
        check(biliCmds.Contains("RestoreDownloadProgressBannerIfActive();", StringComparison.Ordinal)
            && biliDl.Contains("private void RestoreDownloadProgressBannerIfActive()", StringComparison.Ordinal)
            && biliDl.Contains("if (!_isBatchLookupRunning && !_hasBatchLookupRetryBanner)", StringComparison.Ordinal),
            "W14.1 P1: BatchProgressBanner coordinates ownership between batch lookup and download tracker");

        string tagOrgVm = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "ViewModels", "MainViewModel.TagOrganizer.cs"));
        check(tagOrgVm.Contains("var effectiveBuffer = new List<ClassificationTag>(16);", StringComparison.Ordinal)
            && !tagOrgVm.Contains("index.GetTags(path).ToArray()", StringComparison.Ordinal)
            && !tagOrgVm.Contains("effective.Select(t => t.Key).ToHashSet()", StringComparison.Ordinal),
            "W14.1 P2: Bulk tag organizer reuses buffers with zero per-wallpaper ToArray/ToHashSet allocations");

        string biliNav = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Navigation.cs"));
        check(biliNav.Contains("VisualTreeHelper.GetOpenPopupsForXamlRoot(activeRoot).Count > 0", StringComparison.Ordinal)
            && biliNav.Contains("ComboBoxItem or MenuFlyoutItemBase", StringComparison.Ordinal),
            "W14.1 P2: Bilibili 1-9/X/Space shortcuts suppress misfires when ComboBox/MenuFlyout popups are open");

        // W15.1 OOBE source guards
        string steamSvc = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "SteamLibraryService.cs"));
        check(steamSvc.Contains(@"SOFTWARE\WOW6432Node\Valve\Steam", StringComparison.Ordinal)
            && steamSvc.Contains("LoadCustomLibraryPaths", StringComparison.Ordinal),
            "W15.1 OOBE-1: SteamLibraryService probes WOW6432Node and loads persisted custom Steam libraries");

        string mainPageCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.xaml.cs"));
        check(mainPageCs.Contains("PickCustomSteamFolderAsync", StringComparison.Ordinal)
            && mainPageCs.Contains("_pickingSteamFolder", StringComparison.Ordinal)
            && mainPageCs.Contains("!ViewModel.HasDetectedSteamLibrary", StringComparison.Ordinal)
            && mainXaml.Contains("EmptyText\" Grid.Row=\"4\" Visibility=\"Collapsed\" HorizontalAlignment=\"Center\" VerticalAlignment=\"Center\"\r\n                                    CornerRadius=\"12\" Padding=\"28,22\" MaxWidth=\"440\"\r\n                                    Background=\"{StaticResource GlassInputBgBrush}\"", StringComparison.Ordinal),
            "W15.1/W16.1 OOBE-1/3: MainPage distinguishes missing Steam with re-entrancy-guarded FolderPicker and GlassInputBgBrush");

        string biliXaml = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.xaml"));
        string biliAuth = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.AuthAndScan.cs"));
        check(biliXaml.Contains("EmptyStateQrButton", StringComparison.Ordinal)
            && biliXaml.Contains("EmptyStateAiButton", StringComparison.Ordinal)
            && biliAuth.Contains("EmptyStateQrButton_Click", StringComparison.Ordinal)
            && biliAuth.Contains("EmptyStateAiButton_Click", StringComparison.Ordinal),
            "W15.1 OOBE-2: BilibiliHarvestWindow EmptyStatePanel provides direct QR and JSON import buttons");

        string onboarding = File.ReadAllText(Path.Combine(viewsDir, "MainPage.Onboarding.cs"));
        string mainClass = File.ReadAllText(Path.Combine(viewsDir, "MainPage.Classification.cs"));
        check(onboarding.Contains("Space", StringComparison.Ordinal)
            && onboarding.Contains("Ctrl+Shift+B", StringComparison.Ordinal)
            && onboarding.Contains("Ctrl+V", StringComparison.Ordinal)
            && mainClass.Contains("RequestedTheme = ThemeService.Active.Mode,", StringComparison.Ordinal),
            "W15.1 OOBE-3: Onboarding highlights W11 shortcuts and AI export dialog sets RequestedTheme");

        // W18.1 Public Mode full-chain lockdown + AI-Developer-Guide sync guards
        check(mainVm.Contains("WallpaperSwitchHistory.FilterAllowedWallpapers(", StringComparison.Ordinal),
            "W18.1 P1-1: MainViewModel.PlayNextWallpaper filters timed playlist/slideshow by Public/Scenery mode");

        string ratingsSrc = File.ReadAllText(Path.Combine(viewsDir, "MainPage.RatingFilters.cs"));
        string randomDeckSrc = File.ReadAllText(Path.Combine(viewsDir, "MainPage.RandomDeck.cs"));
        check(ratingsSrc.Contains("_workshopBrowserWindow?.ResetToSafeEveryoneOnly();", StringComparison.Ordinal)
            && ratingsSrc.Contains("SyncOpenRandomDeckPool();", StringComparison.Ordinal)
            && randomDeckSrc.Contains("GetEntireLibrary = GetSafeAwareEntireLibraryForDeck,", StringComparison.Ordinal)
            && randomDeckSrc.Contains("WallpaperSwitchHistory.FilterAllowedWallpapers(", StringComparison.Ordinal),
            "W18.1 P1-2: ApplyPublicMode/Scenery locks WorkshopBrowserWindow and RandomPickDeckWindow");

        string devGuide = File.ReadAllText(Path.Combine(repoRoot, "docs", "AI-Developer-Guide.md"));
        check(devGuide.Contains("DownloadTracker", StringComparison.Ordinal)
            && devGuide.Contains("GlassControls.xaml", StringComparison.Ordinal)
            && devGuide.Contains("MainPage.QuickLook.cs", StringComparison.Ordinal)
            && devGuide.Contains("WallpaperSwitchHistory.cs", StringComparison.Ordinal)
            && devGuide.Contains("ShellOpenHelper.cs", StringComparison.Ordinal)
            && devGuide.Contains("MemoryTrimHelper.cs", StringComparison.Ordinal)
            && devGuide.Contains("ShortcutHelpDialog.cs", StringComparison.Ordinal)
            && devGuide.Contains("UsageStatsWindow.Health.cs", StringComparison.Ordinal),
            "W18.1 P1-3: docs/AI-Developer-Guide.md synced with W4-W17 modules & shortcuts");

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

        check(mainXaml.Contains("x:Name=\"MainGrid\" AllowDrop=\"True\"", StringComparison.Ordinal),
            "W11 F3: MainGrid enables AllowDrop for external screenshot files");

        // W13 W5 safety, privacy & version guards
        string csprojSrc = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "WallArchivist.csproj"));
        string issSrc = File.ReadAllText(Path.Combine(repoRoot, "installer", "WallArchivist.iss"));
        string vaultSrc = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "PersonalDataVaultService.cs"));
        check(csprojSrc.Contains("<Version>1.3.0</Version>", StringComparison.Ordinal)
            && issSrc.Contains("#define MyAppVersion \"1.3.0\"", StringComparison.Ordinal)
            && !vaultSrc.Contains("\"1.2.0\"", StringComparison.Ordinal),
            "W13 W5: Active app version bumped consistently to 1.3.0");

        string hdExportSrc = File.ReadAllText(Path.Combine(viewsDir, "WallpaperHdExportWindow.xaml.cs"));
        string hdUnpackSrc = File.ReadAllText(Path.Combine(viewsDir, "WallpaperHdExportWindow.Unpack.cs"));
        check(hdExportSrc.Contains("TryResetChildCts(ref _filmstripCts, out var ct)", StringComparison.Ordinal)
            && hdExportSrc.Contains("TryGetWindowToken(out var windowCt)", StringComparison.Ordinal)
            && (hdExportSrc.Contains("if (_isClosed || windowCt.IsCancellationRequested) return;\r\n            _ = BuildVideoFilmstripAsync", StringComparison.Ordinal)
                || hdExportSrc.Contains("if (_isClosed || windowCt.IsCancellationRequested) return;\n            _ = BuildVideoFilmstripAsync", StringComparison.Ordinal)),
            "W13 W5: WallpaperHdExportWindow guards BuildVideoFilmstripAsync and CTS lifetimes");
        check(hdUnpackSrc.Contains("TryGetOrCreateChildToken(ref _thumbCts, out var ct)", StringComparison.Ordinal)
            && !hdUnpackSrc.Contains("_windowCts.Token", StringComparison.Ordinal),
            "W13 W5: WallpaperHdExportWindow.Unpack avoids direct _windowCts.Token reads");

        string namingVmSrc = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "ViewModels", "MainViewModel.Naming.cs"));
        check(namingVmSrc.Contains("MatchesContentRating(wallpaper)", StringComparison.Ordinal),
            "W13 W5: WallpapersForNaming enforces active rating filter lock");

        string organizerSrc = File.ReadAllText(Path.Combine(viewsDir, "MainPage.TagOrganizer.cs"));
        check(organizerSrc.Contains("ClearWallpaperListSelectionSafely()", StringComparison.Ordinal)
            && organizerSrc.Contains("COMException", StringComparison.Ordinal),
            "W13 W5: MainPage.TagOrganizer guards WallpaperList.SelectedItems.Clear() against detach COMException");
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
