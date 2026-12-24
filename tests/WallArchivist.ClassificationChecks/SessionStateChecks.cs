using System.IO;
using System.Text;
using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class SessionStateChecks
{
    public static void Run(Action<bool, string> check)
    {
        var root = Directory.CreateTempSubdirectory("wallarchivist-session-state-");
        try
        {
            TestFullJsonRoundTripAndAtomicSave(root.FullName, check);
            TestDebouncedWritesAndSyncFlush(root.FullName, check);
            TestCorruptAndInvalidSchemaFallback(root.FullName, check);
            TestResolveLaunchWindowModeMatrix(check);
            TestResolveRedirectedWindowModeAndArgSplit(check);
            TestPartialUpdatesPreserveCrossSubsystemState(root.FullName, check);
            TestBoundsClampingAndIconicRejection(check);
            TestMissingFolderBreadcrumbFallback(check);
            TestScrollOffsetClamping(check);
            TestPersonalDataVaultIncludesSessionState(root.FullName, check);
            TestStartupRegistrationCommandLine(check);
        }
        finally
        {
            try { root.Delete(recursive: true); } catch { }
        }
    }

    private static void TestFullJsonRoundTripAndAtomicSave(string root, Action<bool, string> check)
    {
        string profile = Path.Combine(root, "roundtrip");
        Directory.CreateDirectory(profile);

        Guid setId = Guid.Parse("7d5c3b1e-42a0-48c5-9a21-6c5f9b8d2f11");
        var original = new SessionState
        {
            WindowMode = SessionWindowMode.Dock,
            WindowBounds = new SessionWindowBounds(140, 90, 1280, 820),
            IsMaximized = true,
            IsPaneOpen = false,
            ActiveSection = SessionWorkspaceSection.Classification,
            GeneralSceneryOnly = false,
            ClassificationOpen = true,
            FoldersBeforeScenery = true,
            SearchBeforeSceneryMode = "type:scene",
            ClassificationFolders =
            [
                new SavedGalleryFolder(new FacetKey(FacetKind.Work, "arknights"), "明日方舟"),
                new SavedGalleryFolder(new FacetKey(FacetKind.Character, "arknights/amiya"), "阿米娅"),
                new SavedGalleryFolder(new FacetKey(FacetKind.ColorTone, "cool-blue"), "冷蓝")
            ],
            ClassificationGroupings = new Dictionary<int, FacetKind>
            {
                [0] = FacetKind.Work,
                [1] = FacetKind.Character,
                [2] = FacetKind.StyleScale
            },
            ShowAllInFolder = true,
            SelectedWallpaperSetId = setId,
            WallpaperSetSearchText = "rain",
            WallpaperSetSortIndex = 2,
            ScrollVerticalOffset = 642.5,
            SearchText = "type:video tone:blue mood:chill style:anime is:cached",
            ClassificationSearchText = "阿米",
            AgeRatings = WallpaperRatingFilter.Everyone | WallpaperRatingFilter.Questionable,
            SelectedCategory = "Favorites",
            MissingCharacterOnly = true,
            UnclassifiedOnly = false,
            ThemeCachedOnly = true,
            WorkshopFavoritesOnly = true,
            WorkshopFavoriteIds = [1001UL, 2002UL, 3003UL],
            SortRules =
            [
                new GallerySortRule(GallerySortField.DiskSize, Descending: true),
                new GallerySortRule(GallerySortField.Name, Descending: false)
            ],
            HasActiveViewSortOverride = true
        };

        using (var writer = new SessionStateStore(profile, debounceMs: 50))
        {
            writer.SaveImmediate(original);
            check(File.Exists(writer.FilePath), "SessionStateStore writes session-state.json");
            check(!File.Exists(writer.FilePath + ".tmp"), "Atomic save leaves no lingering .tmp file");

            string raw = File.ReadAllText(writer.FilePath, Encoding.UTF8);
            check(raw.Contains("明日方舟", StringComparison.Ordinal) && raw.Contains("\"windowMode\": \"Dock\"", StringComparison.Ordinal),
                "session-state.json uses readable UTF-8 and enum names");
        }

        using (var reader = new SessionStateStore(profile, debounceMs: 50))
        {
            var loaded = reader.Load();
            check(loaded is not null, "SessionStateStore loads saved session-state.json cleanly");
            check(loaded!.SchemaVersion == SessionState.CurrentSchemaVersion
                  && loaded.WindowMode == SessionWindowMode.Dock
                  && loaded.WindowBounds == new SessionWindowBounds(140, 90, 1280, 820)
                  && loaded.IsMaximized
                  && loaded.IsPaneOpen == false,
                "Window mode, bounds, maximized, and pane state round-trip intact");

            check(loaded.ActiveSection == SessionWorkspaceSection.Classification
                  && !loaded.GeneralSceneryOnly
                  && loaded.ClassificationOpen
                  && loaded.FoldersBeforeScenery
                  && loaded.SearchBeforeSceneryMode == "type:scene"
                  && loaded.ClassificationFolders.Length == 3
                  && loaded.ClassificationFolders[0] == new SavedGalleryFolder(new FacetKey(FacetKind.Work, "arknights"), "明日方舟")
                  && loaded.ClassificationFolders[1] == new SavedGalleryFolder(new FacetKey(FacetKind.Character, "arknights/amiya"), "阿米娅")
                  && loaded.ClassificationFolders[2] == new SavedGalleryFolder(new FacetKey(FacetKind.ColorTone, "cool-blue"), "冷蓝")
                  && loaded.ClassificationGroupings[2] == FacetKind.StyleScale
                  && loaded.ShowAllInFolder
                  && loaded.SelectedWallpaperSetId == setId
                  && loaded.WallpaperSetSearchText == "rain"
                  && loaded.WallpaperSetSortIndex == 2
                  && Math.Abs(loaded.ScrollVerticalOffset - 642.5) < 0.001,
                "Exact library location, breadcrumbs, groupings, wallpaper set ID, and scroll offset round-trip intact");

            check(loaded.SearchText == "type:video tone:blue mood:chill style:anime is:cached"
                  && loaded.ClassificationSearchText == "阿米"
                  && loaded.AgeRatings == (WallpaperRatingFilter.Everyone | WallpaperRatingFilter.Questionable)
                  && loaded.SelectedCategory == "Favorites"
                  && loaded.MissingCharacterOnly
                  && !loaded.UnclassifiedOnly
                  && loaded.ThemeCachedOnly
                  && loaded.WorkshopFavoritesOnly
                  && loaded.WorkshopFavoriteIds.SequenceEqual([1001UL, 2002UL, 3003UL])
                  && loaded.SortRules.Length == 2
                  && loaded.SortRules[0] == new GallerySortRule(GallerySortField.DiskSize, true)
                  && loaded.HasActiveViewSortOverride,
                "All search syntax, rating flags, toggles, workshop favorites, and sort rules round-trip intact");
        }
    }

    private static void TestDebouncedWritesAndSyncFlush(string root, Action<bool, string> check)
    {
        string profile = Path.Combine(root, "debounce");
        Directory.CreateDirectory(profile);

        using var store = new SessionStateStore(profile, debounceMs: 120);
        for (int i = 1; i <= 15; i++)
        {
            int step = i;
            store.UpdateWorkspaceState(s => s with
            {
                SearchText = $"query-{step}",
                ScrollVerticalOffset = step * 40.0
            }, immediate: false);
        }

        // Synchronous flush persists final coalesced state immediately without waiting for timer
        store.Flush();

        using var verify = new SessionStateStore(profile, debounceMs: 50);
        var loaded = verify.Load();
        check(loaded is not null && loaded.SearchText == "query-15" && Math.Abs(loaded.ScrollVerticalOffset - 600.0) < 0.001,
            "Rapid debounced updates coalesce and Flush writes the latest state synchronously");

        // Verify background timer also flushes automatically after debounce window
        store.UpdateWorkspaceState(s => s with { SearchText = "after-debounce" }, immediate: false);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        SessionState? debouncedLoaded = null;
        while (sw.ElapsedMilliseconds < 1500)
        {
            debouncedLoaded = verify.Load();
            if (debouncedLoaded?.SearchText == "after-debounce") break;
            Thread.Sleep(25);
        }
        check(debouncedLoaded?.SearchText == "after-debounce",
            "Debounced timer persists mutations to disk after the debounce interval");
    }

    private static void TestCorruptAndInvalidSchemaFallback(string root, Action<bool, string> check)
    {
        string profile = Path.Combine(root, "corrupt");
        Directory.CreateDirectory(profile);

        using var store = new SessionStateStore(profile);
        check(store.Load() is null, "Missing session-state.json returns null cleanly");

        File.WriteAllText(store.FilePath, "{ truncated-json");
        check(store.Load() is null, "Corrupt/truncated JSON falls back to null without throwing");

        File.WriteAllText(store.FilePath, """{"schemaVersion":99,"windowMode":"Windowed"}""");
        check(store.Load() is null, "Unsupported future schemaVersion falls back to null");

        File.WriteAllText(store.FilePath, "");
        check(store.Load() is null, "Empty 0-byte file falls back to null");

        // Invalid enum values / negative scroll / tiny bounds sanitize cleanly instead of crashing
        File.WriteAllText(store.FilePath, """
        {
          "schemaVersion": 1,
          "windowMode": 999,
          "windowBounds": { "x": -32000, "y": -32000, "width": 160, "height": 28 },
          "activeSection": 777,
          "scrollVerticalOffset": -50,
          "wallpaperSetSortIndex": 99,
          "ageRatings": 999999,
          "selectedCategory": "   "
        }
        """);
        var sanitized = store.Load();
        check(sanitized is not null
              && sanitized.WindowMode == SessionWindowMode.Dock
              && sanitized.WindowBounds is null
              && sanitized.ActiveSection == SessionWorkspaceSection.Classification
              && sanitized.ScrollVerticalOffset == 0
              && sanitized.WallpaperSetSortIndex == 3
              && sanitized.AgeRatings == WallpaperRatingFilter.All
              && sanitized.SelectedCategory == "All",
            "Out-of-range fields and Win32 iconic bounds normalize safely on load");
    }

    private static void TestResolveLaunchWindowModeMatrix(Action<bool, string> check)
    {
        var savedDock = new SessionState { WindowMode = SessionWindowMode.Dock };
        var savedWindowed = new SessionState { WindowMode = SessionWindowMode.Windowed };
        var savedFullscreen = new SessionState { WindowMode = SessionWindowMode.Fullscreen };

        // Start Menu shortcut passes `--windowed --profile "..."`: MUST honor saved Dock / Windowed / Fullscreen!
        string[] shortcutArgs = ["WallArchivist.exe", "--windowed", "--profile", @"D:\AAA_Ddesk\games\WallArchivist\Library"];
        check(SessionStateStore.ResolveLaunchWindowMode(shortcutArgs, savedDock) == SessionWindowMode.Dock,
            "Start Menu --windowed shortcut honors persisted Dock mode");
        check(SessionStateStore.ResolveLaunchWindowMode(shortcutArgs, savedWindowed) == SessionWindowMode.Windowed,
            "Start Menu --windowed shortcut honors persisted Windowed mode");
        check(SessionStateStore.ResolveLaunchWindowMode(shortcutArgs, savedFullscreen) == SessionWindowMode.Fullscreen,
            "Start Menu --windowed shortcut honors persisted Fullscreen mode");

        // Fresh profile / first launch (saved == null): fall back to CLI flags
        check(SessionStateStore.ResolveLaunchWindowMode(["--windowed", "--profile", "C:\\Temp"], null) == SessionWindowMode.Windowed,
            "Fresh profile with --windowed starts in Windowed mode");
        check(SessionStateStore.ResolveLaunchWindowMode(["--fullscreen"], null) == SessionWindowMode.Fullscreen,
            "Fresh profile with --fullscreen starts in Fullscreen mode");
        check(SessionStateStore.ResolveLaunchWindowMode(["--windowed", "--fullscreen"], null) == SessionWindowMode.Fullscreen,
            "Fresh profile with both --windowed and --fullscreen prefers Fullscreen");
        check(SessionStateStore.ResolveLaunchWindowMode([], null) == SessionWindowMode.Dock,
            "Fresh profile with no flags defaults to Dock mode");

        // Explicit --force-* hard overrides ALWAYS win over saved state AND shortcut flags
        check(SessionStateStore.ResolveLaunchWindowMode(["--windowed", "--force-dock"], savedWindowed) == SessionWindowMode.Dock,
            "--force-dock overrides saved Windowed mode and --windowed flag");
        check(SessionStateStore.ResolveLaunchWindowMode(["--force-windowed"], savedDock) == SessionWindowMode.Windowed,
            "--force-windowed overrides saved Dock mode");
        check(SessionStateStore.ResolveLaunchWindowMode(["--windowed", "--force-fullscreen"], savedDock) == SessionWindowMode.Fullscreen,
            "--force-fullscreen overrides saved Dock mode and --windowed flag");
    }

    private static void TestResolveRedirectedWindowModeAndArgSplit(Action<bool, string> check)
    {
        var parsed = SessionStateStore.SplitCommandLineArgs("--windowed --profile \"D:\\My Games\\WallArchivist Library\"");
        check(parsed.SequenceEqual(["--windowed", "--profile", @"D:\My Games\WallArchivist Library"]),
            "SplitCommandLineArgs parses quoted profile paths with spaces cleanly");

        // Already running in Dock: Start Menu shortcut (--windowed) keeps Dock instead of clobbering it!
        check(SessionStateStore.ResolveRedirectedWindowMode(parsed, SessionWindowMode.Dock) == SessionWindowMode.Dock,
            "RedirectedActivation with --windowed shortcut keeps current Dock mode");
        check(SessionStateStore.ResolveRedirectedWindowMode(parsed, SessionWindowMode.Windowed) == SessionWindowMode.Windowed,
            "RedirectedActivation keeps current Windowed mode");
        check(SessionStateStore.ResolveRedirectedWindowMode(parsed, SessionWindowMode.Fullscreen) == SessionWindowMode.Fullscreen,
            "RedirectedActivation keeps current Fullscreen mode");

        // Explicit --force-* on RedirectedActivation switches mode as requested
        check(SessionStateStore.ResolveRedirectedWindowMode(["--force-windowed"], SessionWindowMode.Dock) == SessionWindowMode.Windowed,
            "RedirectedActivation honors --force-windowed");
        check(SessionStateStore.ResolveRedirectedWindowMode(["--force-dock"], SessionWindowMode.Windowed) == SessionWindowMode.Dock,
            "RedirectedActivation honors --force-dock");
        check(SessionStateStore.ResolveRedirectedWindowMode(["--force-fullscreen"], SessionWindowMode.Dock) == SessionWindowMode.Fullscreen,
            "RedirectedActivation honors --force-fullscreen");
    }

    private static void TestPartialUpdatesPreserveCrossSubsystemState(string root, Action<bool, string> check)
    {
        string profile = Path.Combine(root, "cross-preserve");
        Directory.CreateDirectory(profile);

        using (var seed = new SessionStateStore(profile, debounceMs: 50))
        {
            seed.SaveImmediate(new SessionState
            {
                WindowMode = SessionWindowMode.Dock,
                WindowBounds = new SessionWindowBounds(200, 120, 1180, 800),
                IsMaximized = false,
                ActiveSection = SessionWorkspaceSection.Classification,
                ClassificationFolders = [new SavedGalleryFolder(new FacetKey(FacetKind.Work, "genshin"), "原神")],
                SearchText = "hu tao",
                ScrollVerticalOffset = 320
            });
        }

        // Simulate App startup updating window mode BEFORE MainPage finishes loading/restoring:
        // saved workspace folders, search text, and scroll offset MUST remain untouched!
        using (var appRun = new SessionStateStore(profile, debounceMs: 50))
        {
            _ = appRun.Load();
            appRun.UpdateWindowState(SessionWindowMode.Windowed, new SessionWindowBounds(300, 150, 1300, 860), isMaximized: true, immediate: true);
        }

        using (var verify = new SessionStateStore(profile, debounceMs: 50))
        {
            var loaded = verify.Load();
            check(loaded is not null
                  && loaded.WindowMode == SessionWindowMode.Windowed
                  && loaded.WindowBounds == new SessionWindowBounds(300, 150, 1300, 860)
                  && loaded.IsMaximized
                  && loaded.ClassificationFolders.Length == 1
                  && loaded.ClassificationFolders[0].Name == "原神"
                  && loaded.SearchText == "hu tao"
                  && Math.Abs(loaded.ScrollVerticalOffset - 320) < 0.001,
                "Window state updates before MainPage restore preserve persisted workspace location and filters");

            // And switching to Dock with null bounds preserves last normal Windowed bounds!
            verify.UpdateWindowState(SessionWindowMode.Dock, null, isMaximized: true, immediate: true);
            verify.UpdateWorkspaceState(s => s with { SearchText = "furina" }, immediate: true);
        }

        using (var verify2 = new SessionStateStore(profile, debounceMs: 50))
        {
            var loaded = verify2.Load();
            check(loaded is not null
                  && loaded.WindowMode == SessionWindowMode.Dock
                  && loaded.WindowBounds == new SessionWindowBounds(300, 150, 1300, 860)
                  && loaded.IsMaximized
                  && loaded.SearchText == "furina",
                "Workspace updates preserve window mode/bounds and Dock mode retains last normal Windowed bounds");
        }
    }

    private static void TestBoundsClampingAndIconicRejection(Action<bool, string> check)
    {
        var workArea = new WindowPlacementMath.Bounds(0, 0, 1920, 1040);
        var outerBounds = new WindowPlacementMath.Bounds(0, 0, 1920, 1080);

        // Disconnected second monitor on the right (X=2560) clamps cleanly inside primary monitor
        var (_, clampedDisconnected) = SessionStateStore.ClampWindowBounds(
            new SessionWindowBounds(2560, 100, 1200, 800),
            workArea, outerBounds, 1176, 816);
        check(clampedDisconnected.X >= 0
              && clampedDisconnected.X + clampedDisconnected.Width <= workArea.Width
              && clampedDisconnected.Y >= 0
              && clampedDisconnected.Y + clampedDisconnected.Height <= workArea.Height
              && clampedDisconnected.Width == 1200 && clampedDisconnected.Height == 800,
            "Bounds from a disconnected monitor clamp cleanly onto the active display work area");

        // Oversized saved window on smaller DPI/laptop display clamps dimensions to work area
        var smallWork = new WindowPlacementMath.Bounds(0, 0, 1366, 728);
        var (_, clampedOversize) = SessionStateStore.ClampWindowBounds(
            new SessionWindowBounds(100, 100, 2560, 1440),
            smallWork, smallWork, 1176, 816);
        check(clampedOversize.Width == 1366 && clampedOversize.Height == 728
              && clampedOversize.X == 0 && clampedOversize.Y == 0,
            "Oversized bounds after resolution/DPI shrink clamp to monitor work area");

        // Win32 minimized iconic coordinates (-32000, -32000, 160, 28) are rejected and replaced by centered defaults
        var (_, recoveredFromIconic) = SessionStateStore.ClampWindowBounds(
            new SessionWindowBounds(-32000, -32000, 160, 28),
            workArea, outerBounds, 1176, 816);
        check(recoveredFromIconic.Width == 1176 && recoveredFromIconic.Height == 816
              && recoveredFromIconic.X == (1920 - 1176) / 2
              && recoveredFromIconic.Y == (1040 - 816) / 2,
            "Invalid Win32 iconic bounds fall back to centered default window size");
    }

    private static void TestMissingFolderBreadcrumbFallback(Action<bool, string> check)
    {
        var work = new SavedGalleryFolder(new FacetKey(FacetKind.Work, "arknights"), "明日方舟");
        var character = new SavedGalleryFolder(new FacetKey(FacetKind.Character, "arknights/amiya"), "阿米娅");
        var tone = new SavedGalleryFolder(new FacetKey(FacetKind.ColorTone, "cool-blue"), "冷蓝");
        var dupWork = new SavedGalleryFolder(new FacetKey(FacetKind.Work, "genshin"), "原神");

        // All 3 exist -> full breadcrumb preserved
        var allValid = SessionStateStore.ResolveValidFolderBreadcrumbs(
            [work, character, tone],
            path => path.Length <= 3);
        check(allValid.Length == 3 && allValid[2].Key == tone.Key,
            "Existing multi-level breadcrumbs restore completely");

        // Leaf folder deleted -> climbs cleanly to nearest existing parent (明日方舟 > 阿米娅)
        var climbOne = SessionStateStore.ResolveValidFolderBreadcrumbs(
            [work, character, tone],
            path => !path.Any(k => k == tone.Key));
        check(climbOne.Length == 2 && climbOne[^1].Key == character.Key,
            "Missing leaf folder climbs cleanly to nearest existing parent folder");

        // Middle character deleted -> climbs to work (明日方舟)
        var climbTwo = SessionStateStore.ResolveValidFolderBreadcrumbs(
            [work, character, tone],
            path => path.Length == 1 && path[0] == work.Key);
        check(climbTwo.Length == 1 && climbTwo[0].Key == work.Key,
            "Missing character folder climbs cleanly to parent work folder");

        // Root work deleted -> climbs all the way to root ([])
        var climbRoot = SessionStateStore.ResolveValidFolderBreadcrumbs(
            [work, character],
            _ => false);
        check(climbRoot.Length == 0,
            "Missing root work folder falls back cleanly to classification root");

        // Hidden folder stops climbing before the hidden segment
        var hiddenSet = new HashSet<FacetKey> { character.Key };
        var climbHidden = SessionStateStore.ResolveValidFolderBreadcrumbs(
            [work, character],
            _ => true,
            hiddenSet);
        check(climbHidden.Length == 1 && climbHidden[0].Key == work.Key,
            "Hidden saved folder stops cleanly at its visible parent");

        // Duplicate FacetKind stops before duplicate
        var dupBlocked = SessionStateStore.ResolveValidFolderBreadcrumbs(
            [work, dupWork],
            _ => true);
        check(dupBlocked.Length == 1 && dupBlocked[0].Key == work.Key,
            "Duplicate FacetKind in saved breadcrumbs is safely truncated");
    }

    private static void TestScrollOffsetClamping(Action<bool, string> check)
    {
        check(SessionStateStore.ClampScrollOffset(-10, 500) == 0, "Negative scroll offset clamps to 0");
        check(SessionStateStore.ClampScrollOffset(double.NaN, 500) == 0, "NaN scroll offset clamps to 0");
        check(SessionStateStore.ClampScrollOffset(double.PositiveInfinity, 500) == 0, "Infinite scroll offset clamps to 0");
        check(SessionStateStore.ClampScrollOffset(800, 500) == 500, "Oversized scroll offset clamps to ScrollableHeight");
        check(SessionStateStore.ClampScrollOffset(240, 0) == 0, "Scroll offset clamps to 0 when content is not scrollable");
        check(SessionStateStore.ClampScrollOffset(240, 500) == 240, "In-range scroll offset is preserved exactly");
    }

    private static void TestPersonalDataVaultIncludesSessionState(string root, Action<bool, string> check)
    {
        check(PersonalDataVaultService.IsCuratedPayloadFile(SessionStateStore.FileName),
            "PersonalDataVaultService curates session-state.json for auto-backup and migration");

        string sourceProfile = Path.Combine(root, "vault-src");
        string destProfile = Path.Combine(root, "vault-dst");
        string zipPath = Path.Combine(root, "session-migration" + PersonalDataVaultService.BackupExtension);
        Directory.CreateDirectory(sourceProfile);
        Directory.CreateDirectory(destProfile);

        // Profile with ONLY session-state.json must NOT count as meaningful personal data (anti-clobber guard)
        using (var store = new SessionStateStore(sourceProfile))
        {
            store.SaveImmediate(new SessionState
            {
                WindowMode = SessionWindowMode.Windowed,
                SearchText = "vault-roundtrip",
                ClassificationFolders = [new SavedGalleryFolder(new FacetKey(FacetKind.Work, "waves"), "鸣潮")]
            });
        }
        using var vault = new PersonalDataVaultService(sourceProfile, Path.Combine(root, "auto-backup"));
        check(!vault.HasMeaningfulPersonalData(sourceProfile),
            "session-state.json alone does not trip auto-backup meaningful-data anti-clobber guard");

        // Add favorites so profile has meaningful data, then export & import into fresh destination profile
        File.WriteAllText(Path.Combine(sourceProfile, "favorites.json"), """["workshop:12345"]""");
        var manifest = vault.ExportBackupPackage(sourceProfile, zipPath);
        check(manifest.Files.Any(f => string.Equals(f.RelativePath, SessionStateStore.FileName, StringComparison.OrdinalIgnoreCase)),
            "Vault backup package includes session-state.json");

        _ = vault.ImportBackupPackage(zipPath, destProfile, VaultImportMode.Merge);
        using var migratedStore = new SessionStateStore(destProfile);
        var migrated = migratedStore.Load();
        check(migrated is not null
              && migrated.WindowMode == SessionWindowMode.Windowed
              && migrated.SearchText == "vault-roundtrip"
              && migrated.ClassificationFolders.Length == 1
              && migrated.ClassificationFolders[0].Name == "鸣潮",
            "Cross-PC vault migration restores session-state.json cleanly into destination profile");

        // Verify PersonalDataVaultService auto-flushes debounced SessionStateStore before export
        string flushProfile = Path.Combine(root, "vault-flush-src");
        Directory.CreateDirectory(flushProfile);
        File.WriteAllText(Path.Combine(flushProfile, "favorites.json"), """["workshop:777"]""");
        using var liveSession = new SessionStateStore(flushProfile, debounceMs: 5000);
        liveSession.UpdateWorkspaceState(s => s with { SearchText = "pending-debounced-flush" }, immediate: false);
        check(!File.Exists(liveSession.FilePath), "Debounced session write is still buffered in memory before vault export");

        using var flushVault = new PersonalDataVaultService(
            flushProfile,
            Path.Combine(root, "vault-flush-auto"),
            sessionStateStore: liveSession);
        string flushZip = Path.Combine(root, "flushed" + PersonalDataVaultService.BackupExtension);
        var flushManifest = flushVault.ExportBackupPackage(flushProfile, flushZip);
        check(File.Exists(liveSession.FilePath)
              && flushManifest.Files.Any(f => f.RelativePath.Equals(SessionStateStore.FileName, StringComparison.OrdinalIgnoreCase)),
            "PersonalDataVaultService automatically flushes live SessionStateStore before export");

        // Verify SessionState.ContentEquals ignores UpdatedUtc while detecting real field differences
        var baseState = new SessionState { SearchText = "abc", SortRules = [new GallerySortRule(GallerySortField.Name, false)] };
        var sameContent = baseState with { UpdatedUtc = baseState.UpdatedUtc.AddMinutes(5) };
        var diffContent = baseState with { SearchText = "xyz" };
        check(SessionState.ContentEquals(baseState, sameContent) && !SessionState.ContentEquals(baseState, diffContent),
            "SessionState.ContentEquals structurally diffs state ignoring UpdatedUtc without double JSON serialization");
    }

    private static void TestStartupRegistrationCommandLine(Action<bool, string> check)
    {
        string cmd = StartupRegistration.BuildCommandLine(
            @"C:\Program Files\WallArchivist\WallArchivist.exe",
            @"D:\My Wallpapers\Profile Data\");
        check(cmd == "\"C:\\Program Files\\WallArchivist\\WallArchivist.exe\" --profile \"D:\\My Wallpapers\\Profile Data\" --tray-start",
            "StartupRegistration builds properly quoted silent tray-start command line");

        var parsed = SessionStateStore.SplitCommandLineArgs(cmd);
        check(StartupRegistration.IsTrayStartRequested(parsed)
              && !StartupRegistration.IsTrayStartRequested(["--windowed", "--profile", @"D:\Data"]),
            "StartupRegistration detects --tray-start flag cleanly");
    }
}
