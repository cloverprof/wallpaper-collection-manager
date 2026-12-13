using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using WallArchivist.Classification;
using WallArchivist.Services;

internal static class ChaosHardeningChecks
{
    public static void Run(Action<bool, string> check)
    {
        var root = Directory.CreateTempSubdirectory("wallarchivist-chaos-");
        try
        {
            CheckCorruptedJsonStores(root, check);
            CheckWorkshopDirectoryChaos(root, check);
            CheckMultiDpiAndNegativeMonitorPlacement(check);
            CheckEngineConfigLockAndMalformedState(root, check);
            CheckCommunityOfflineAndFallback(root, check);
            Console.WriteLine("Chaos hardening checks passed (5 suites).");
        }
        finally
        {
            ClearReadOnlyRecursive(root);
            if (root.Exists) root.Delete(recursive: true);
        }
    }

    private static void CheckCorruptedJsonStores(DirectoryInfo root, Action<bool, string> check)
    {
        var dir = root.CreateSubdirectory("corrupt-json");
        string defaultsPath = Path.Combine(dir.FullName, "defaults.json");
        File.WriteAllText(defaultsPath, """{"version":1,"works":[{"id":"fallback","name":"Fallback"}],"scenery":[]}""");

        // 1. classification.rules.json: 0-byte, truncated, invalid UTF-8/syntax
        var store = new ClassificationStore(dir.FullName, defaultsPath);
        string rulesPath = Path.Combine(dir.FullName, "classification.rules.json");
        foreach (string payload in new[] { "", "{ \"version\": 1, \"works\": [", "\0\0\0not-json" })
        {
            File.WriteAllText(rulesPath, payload);
            var loaded = store.ReadRules();
            check(!loaded.IsLocal && loaded.Rules.Works?.Any(w => w.Id == "fallback") == true
                && !string.IsNullOrWhiteSpace(loaded.Notice),
                $"Corrupted rules JSON ({payload.Length} chars) falls back to bundled defaults");
        }

        // 2. classification.history.json: 0-byte, truncated, invalid FacetKind -> preserves damaged file & sets StorageError
        var personal = new ClassificationRules(1, [new WorkRule("w1", "W1", null, null)], [], null);
        var idx = new ClassificationIndex([], personal);
        string histPath = Path.Combine(dir.FullName, ClassificationHistory.FileName);
        foreach (string badHist in new[]
        {
            "",
            "{\"123\":{\"Rating\":1,\"Matches\":[",
            "{\"123\":{\"Rating\":1,\"Matches\":[{\"Kind\":999,\"Id\":\"w1\"}]}}"
        })
        {
            File.WriteAllText(histPath, badHist);
            var history = ClassificationHistory.Refresh(dir.FullName, personal, personal, idx, []);
            check(history.StorageError && File.ReadAllText(histPath) == badHist,
                "Damaged history JSON flags StorageError and leaves original file untouched");
        }
        File.Delete(histPath);

        // 3. appearance.json: 0-byte, truncated, wrong root, null, oversized -> returns safe defaults without crashing
        var appDir = root.CreateSubdirectory("appearance-chaos");
        string appPath = Path.Combine(appDir.FullName, AppearanceSettings.FileName);
        foreach (string badApp in new[] { "", "{\"Scene\":\"sak", "[]", "null", "\0\0\0" })
        {
            File.WriteAllText(appPath, badApp);
            var fallbackApp = AppearanceSettings.Read(appDir.FullName);
            check(fallbackApp.Scene == SceneTheme.DefaultId && !fallbackApp.LowMemory,
                $"Damaged appearance.json ({badApp.Length} chars) falls back safely to defaults");
        }
        // Oversized (>1 MB) appearance.json rejected safely
        File.WriteAllText(appPath, new string(' ', 1_100_000));
        check(AppearanceSettings.Read(appDir.FullName).Scene == SceneTheme.DefaultId,
            "Oversized appearance.json rejected cleanly");

        // 4. Review/queue.json: 0-byte and truncated return null without crashing
        string reviewDir = Path.Combine(dir.FullName, "Review");
        Directory.CreateDirectory(reviewDir);
        string queuePath = Path.Combine(reviewDir, "queue.json");
        foreach (string badQueue in new[] { "", "{ \"pending\": [" })
        {
            File.WriteAllText(queuePath, badQueue);
            check(store.ReadReviewQueue() is null, "Damaged Review/queue.json returns null safely");
        }

        // 5. FavoritesService: atomic backups + refuses to clobber unrecoverably damaged user files
        var favDir = root.CreateSubdirectory("favorites-chaos");
        var fav = new FavoritesService(favDir.FullName);
        fav.AddFavorite("workshop:1001");
        fav.AddFavorite("workshop:1002");
        string favFile = Path.Combine(favDir.FullName, "favorites.json");
        check(File.Exists(favFile + ".previous"), "FavoritesService writes atomic .previous backup");

        // Corrupt primary -> recovers from .previous
        File.WriteAllText(favFile, "{truncated");
        check(fav.GetFavorites().Contains("workshop:1001"), "Corrupted favorites.json recovers from .previous");

        // Corrupt BOTH primary and .previous -> AddFavorite must NOT overwrite damaged primary
        File.WriteAllText(favFile, "CORRUPT_USER_DATA");
        File.WriteAllText(favFile + ".previous", "ALSO_CORRUPT");
        fav.AddFavorite("workshop:9999");
        check(File.ReadAllText(favFile) == "CORRUPT_USER_DATA",
            "Unrecoverably corrupted favorites.json is NOT clobbered by AddFavorite");

        // Read-only .previous backup must not break WriteAtomic
        string roTest = Path.Combine(favDir.FullName, "ro-target.json");
        File.WriteAllText(roTest, "{\"ok\":1}");
        File.WriteAllText(roTest + ".previous", "{\"ok\":0}");
        File.SetAttributes(roTest + ".previous", FileAttributes.ReadOnly);
        ClassificationStore.WriteAtomic(roTest, "{\"ok\":2}", keepBackup: true);
        check(File.ReadAllText(roTest) == "{\"ok\":2}", "WriteAtomic handles read-only .previous backup");
    }

    private static void CheckWorkshopDirectoryChaos(DirectoryInfo root, Action<bool, string> check)
    {
        var scanner = new WallpaperEngineService(new SteamLibraryService());

        // 1. Missing workshop path returns empty without throwing
        var missingResult = scanner.ScanWallpapers(Path.Combine(root.FullName, "does-not-exist-workshop"));
        check(missingResult.Count == 0, "Missing workshop directory returns empty list");

        // 2. Workshop with valid, corrupted, 0-byte, Unicode, path-traversal preview, broken symlink, and long-path subdirs
        var workshop = root.CreateSubdirectory("workshop-chaos");

        // Valid Unicode + emoji + quotes + read-only project.json
        var unicodeDir = workshop.CreateSubdirectory("100001");
        string unicodePreview = Path.Combine(unicodeDir.FullName, "预览 🌌✨ café.png");
        File.WriteAllBytes(unicodePreview, [0x89, 0x50, 0x4E, 0x47]);
        string unicodeProject = Path.Combine(unicodeDir.FullName, "project.json");
        File.WriteAllText(unicodeProject, JsonSerializer.Serialize(new
        {
            title = "星空 \"引用\" — 志摩凛 🌌✨ e\u0301",
            preview = "预览 🌌✨ café.png",
            type = "scene"
        }));
        File.SetAttributes(unicodeProject, FileAttributes.ReadOnly);

        // Path traversal attempt in project.json preview
        string outsideSecret = Path.Combine(workshop.FullName, "outside-secret.png");
        File.WriteAllBytes(outsideSecret, [0x89, 0x50, 0x4E, 0x47]);
        var traversalDir = workshop.CreateSubdirectory("100002");
        File.WriteAllText(Path.Combine(traversalDir.FullName, "project.json"),
            """{"title":"Traversal Test","preview":"..\\outside-secret.png","type":"video"}""");

        // 0-byte and malformed project.json dirs
        var zeroDir = workshop.CreateSubdirectory("100003");
        File.WriteAllText(Path.Combine(zeroDir.FullName, "project.json"), "");
        var badJsonDir = workshop.CreateSubdirectory("100004");
        File.WriteAllText(Path.Combine(badJsonDir.FullName, "project.json"), "{invalid json");

        // Broken symlink / dangling junction (best-effort if OS permits)
        string brokenLink = Path.Combine(workshop.FullName, "100005");
        try { Directory.CreateSymbolicLink(brokenLink, Path.Combine(root.FullName, "nonexistent-target-dir")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Non-elevated without DevMode */ }

        // Long directory name (>200 chars segment / deep path >260 total)
        string longName = "long_" + new string('a', 140);
        var longOuter = workshop.CreateSubdirectory(longName);
        File.WriteAllText(Path.Combine(longOuter.FullName, "project.json"),
            """{"title":"Long Path OK","type":"scene"}""");

        var cachePath = Path.Combine(root.FullName, "scan-cache.json");
        var cache = WallpaperScanCache.Load(cachePath);
        var scanned = scanner.ScanWallpapers(workshop.FullName, null, cache);

        var unicodeItem = scanned.FirstOrDefault(w => w.WorkshopId == "100001");
        var traversalItem = scanned.FirstOrDefault(w => w.WorkshopId == "100002");
        var longItem = scanned.FirstOrDefault(w => w.Title == "Long Path OK");

        check(unicodeItem is not null && unicodeItem.PreviewPath == unicodePreview
            && unicodeItem.Title!.Contains("🌌✨"),
            "Unicode/emoji/read-only wallpaper scans cleanly");
        check(traversalItem is not null && traversalItem.PreviewPath is null,
            "Path traversal in project.json preview is rejected");
        check(longItem is not null, "Long-path wallpaper scans cleanly");
        check(scanned.Count == 3, $"Invalid/broken subdirs skipped without aborting valid scan (got {scanned.Count})");
    }

    private static void CheckMultiDpiAndNegativeMonitorPlacement(Action<bool, string> check)
    {
        // Simulate 100% (1920x1080), 125% (1536x864), 150% (1280x720), 175% (1097x617)
        // across negative-X, negative-Y, portrait, and left/top/right taskbar offsets
        var cases = new (string Name, WindowPlacementMath.Bounds Outer, WindowPlacementMath.Bounds Work, WindowPlacementMath.Bounds? Saved)[]
        {
            ("100% primary bottom taskbar", new(0, 0, 1920, 1080), new(0, 0, 1920, 1040), null),
            ("125% left negative monitor, left taskbar", new(-1920, 0, 1920, 1080), new(-1848, 0, 1848, 1080), new(-2200, 100, 1200, 800)),
            ("150% top-left negative monitor, top taskbar", new(-1280, -720, 1280, 720), new(-1280, -672, 1280, 672), new(-1200, -720, 1400, 900)),
            ("175% compact monitor, oversized saved bounds", new(2560, -140, 1097, 617), new(2560, -140, 1097, 577), new(9999, 9999, 2000, 1500)),
            ("Portrait vertical secondary monitor", new(-1080, -400, 1080, 1920), new(-1080, -400, 1080, 1880), new(-1080, 1500, 1176, 816)),
            ("Corrupted non-positive saved size", new(0, 0, 1920, 1080), new(0, 0, 1920, 1040), new(100, 100, -50, 0)),
        };

        foreach (var (name, outer, work, saved) in cases)
        {
            var (rel, global) = WindowPlacementMath.Windowed(work, outer, saved, 1176, 816);
            check(rel.Width > 0 && rel.Height > 0 && rel.Width <= work.Width && rel.Height <= work.Height,
                $"Windowed size valid and bounded ({name})");
            check(global.X >= work.X && global.Y >= work.Y
                && global.X + global.Width <= work.X + work.Width
                && global.Y + global.Height <= work.Y + work.Height,
                $"Windowed global rect stays strictly inside WorkArea ({name})");
            check(global.X == rel.X + outer.X && global.Y == rel.Y + outer.Y,
                $"Windowed relative + outer == global without double offset ({name})");

            var dock = WindowPlacementMath.DockRelative(work, outer, 360);
            int dockGlobalX = dock.X + outer.X;
            int dockGlobalY = dock.Y + outer.Y;
            check(dock.Width > 0 && dock.Width <= work.Width && dock.Height == work.Height
                && dockGlobalX >= work.X && dockGlobalX + dock.Width == work.X + work.Width
                && dockGlobalY == work.Y,
                $"Dock relative placement hugs right edge of WorkArea ({name})");
        }
    }

    private static void CheckEngineConfigLockAndMalformedState(DirectoryInfo root, Action<bool, string> check)
    {
        // 1. Missing WE executable rejected cleanly
        bool missingRejected = false;
        try { _ = new WallpaperEnginePlaylists(Path.Combine(root.FullName, "no-we.exe")); }
        catch (InvalidOperationException) { missingRejected = true; }
        check(missingRejected, "Missing Wallpaper Engine executable throws clean InvalidOperationException");

        var weDir = root.CreateSubdirectory("we-chaos");
        string exe = Path.Combine(weDir.FullName, "wallpaper64.exe");
        string cfgPath = Path.Combine(weDir.FullName, "config.json");
        File.WriteAllBytes(exe, []);

        // 2. Malformed non-boolean overridewallpaper does not crash DesktopState()
        var malformed = new JsonObject
        {
            [Environment.UserName] = new JsonObject
            {
                ["general"] = new JsonObject
                {
                    ["user"] = new JsonObject { ["overridewallpaper"] = "not-a-bool" },
                    ["wallpaperconfig"] = new JsonObject
                    {
                        ["selectedwallpapers"] = new JsonObject
                        {
                            ["Monitor0"] = new JsonObject { ["file"] = "D:/wp/a.mp4" }
                        }
                    }
                }
            }
        };
        File.WriteAllText(cfgPath, malformed.ToJsonString());
        var store = new WallpaperEnginePlaylists(exe);
        check(!store.IsRunning(), "Fake WE exe in temp dir reports IsRunning() == false");
        var state = store.DesktopState();
        check(!state.Enabled && state.MonitorCount == 1 && state.Files[0] == "D:/wp/a.mp4",
            "Malformed non-boolean overridewallpaper is safely read as disabled");

        // 3. Cross-thread Mutex contention raises TimeoutException without corrupting config.json
        string beforeLock = File.ReadAllText(cfgPath);
        using var acquired = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var holder = new Thread(() =>
        {
            using var mutex = new Mutex(false, store.WriteMutexName);
            mutex.WaitOne();
            try
            {
                acquired.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            }
            finally { mutex.ReleaseMutex(); }
        });
        holder.Start();
        check(acquired.Wait(TimeSpan.FromSeconds(2)), "Contention thread acquired WE config mutex");
        bool timedOut = false;
        try { store.EnableDesktopWallpaper(TimeSpan.FromMilliseconds(150)); }
        catch (TimeoutException) { timedOut = true; }
        finally
        {
            release.Set();
            holder.Join(TimeSpan.FromSeconds(2));
        }
        check(timedOut && File.ReadAllText(cfgPath) == beforeLock,
            "WE config mutex contention throws TimeoutException and leaves config intact");

        // 4. Shared concurrent write handle doesn't fail ReadGeneral
        using (var writer = new FileStream(cfgPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            var duringShare = store.DesktopState();
            check(duringShare.MonitorCount == 1, "Reading WE config succeeds under FileShare.ReadWrite");
        }
    }

    private static void CheckCommunityOfflineAndFallback(DirectoryInfo root, Action<bool, string> check)
    {
        // 1. Offline unreachable local port -> CheckManifestOnlyAsync returns null; CheckAndDownloadAsync throws clean error
        string[] offlineUrl = ["http://127.0.0.1:1/manifest.json"];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var manifest = CommunityClassification.CheckManifestOnlyAsync(null, cts.Token, offlineUrl).GetAwaiter().GetResult();
        check(manifest is null, "Offline community manifest check returns null cleanly");

        bool downloadFailed = false;
        try { _ = CommunityClassification.CheckAndDownloadAsync(null, forceDirect: true, cts.Token, offlineUrl).GetAwaiter().GetResult(); }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or TaskCanceledException) { downloadFailed = true; }
        check(downloadFailed, "Offline community download throws clean exception");

        // 2. Pack URI safety: reject file:// and https -> http downgrade
        bool fileBlocked = false;
        try { _ = CommunityClassification.ResolveSafePackUri("https://example.com/manifest.json", "file:///C:/Windows/win.ini"); }
        catch (InvalidDataException) { fileBlocked = true; }
        check(fileBlocked, "Community manifest packFile rejects file:// scheme");

        bool downgradeBlocked = false;
        try { _ = CommunityClassification.ResolveSafePackUri("https://example.com/manifest.json", "http://evil.example/pack.json"); }
        catch (InvalidDataException) { downgradeBlocked = true; }
        check(downgradeBlocked, "Community manifest packFile rejects https -> http downgrade");

        // 3. Corrupted community cache -> recovers from .previous, then falls back to bundled defaults
        var commDir = root.CreateSubdirectory("community-chaos");
        string bundled = Path.Combine(commDir.FullName, "bundled.json");
        File.WriteAllText(bundled, """{"version":1,"works":[{"id":"bundled-w","name":"Bundled"}],"scenery":[]}""");
        var store = new ClassificationStore(commDir.FullName, bundled);
        string validPack1 = """{"version":1,"works":[{"id":"prev-w","name":"Previous"}],"scenery":[]}""";
        string validPack2 = """{"version":1,"works":[{"id":"curr-w","name":"Current"}],"scenery":[]}""";
        store.SaveCommunityPack(validPack1, new CommunityLocalState { Enabled = true });
        store.SaveCommunityPack(validPack2, new CommunityLocalState { Enabled = true });

        string commFile = Path.Combine(commDir.FullName, "classification.community.json");
        File.WriteAllText(commFile, "{broken-community-pack");
        var recoveredPrev = store.ReadCommunityLayer();
        check(recoveredPrev.HasDownloadedPack && recoveredPrev.Rules.Works?.Any(w => w.Id == "prev-w") == true,
            "Corrupted community pack recovers from .previous cache");

        File.WriteAllText(commFile + ".previous", "");
        var fellBackBundled = store.ReadCommunityLayer();
        check(!fellBackBundled.HasDownloadedPack && fellBackBundled.Rules.Works?.Any(w => w.Id == "bundled-w") == true,
            "Double-corrupted community pack falls back cleanly to bundled baseline");

        // 4. Empty pack rejected by SaveCommunityPack without overwriting valid cache
        bool emptyRejected = false;
        try { store.SaveCommunityPack("""{"version":1,"works":[],"scenery":[]}""", new CommunityLocalState()); }
        catch (InvalidDataException) { emptyRejected = true; }
        check(emptyRejected, "Empty community pack is rejected");

        // 5. Malformed non-numeric workshop ID fails closed; valid duplicate work/alias IDs deduplicate cleanly
        var malformedSubmission = """
        {
          "version": 1,
          "works": [{"id": "dup-work", "name": "DupWork"}],
          "scenery": [],
          "items": { "not-a-number": {"workIds": ["dup-work"]} }
        }
        """;
        var rejectedMalformed = CommunityClassification.SanitizeAndValidate(malformedSubmission);
        check(rejectedMalformed.HasErrors && (rejectedMalformed.Rules.Items?.Count ?? 0) == 0,
            "Community sanitizer rejects invalid non-numeric workshop IDs (fail-closed)");

        var duplicateSubmission = """
        {
          "version": 1,
          "works": [
            {"id": "dup-work", "name": "DupWork", "aliases": ["DupWork", "DupWork", "  "]},
            {"id": "dup-work", "name": "DupWork", "aliases": ["Alias2"]}
          ],
          "scenery": [],
          "items": {
            "1234567890": {"workIds": ["dup-work", "dup-work"]}
          }
        }
        """;
        var sanitizedDup = CommunityClassification.SanitizeAndValidate(duplicateSubmission);
        check(!sanitizedDup.HasErrors && sanitizedDup.Rules.Works?.Length == 1
            && sanitizedDup.Rules.Items?.ContainsKey("1234567890") == true
            && sanitizedDup.Rules.Items["1234567890"].WorkIds?.Length == 1,
            "Community sanitizer deduplicates repeated works, aliases, and workIds cleanly");
    }

    private static void ClearReadOnlyRecursive(DirectoryInfo dir)
    {
        if (!dir.Exists) return;
        foreach (var file in dir.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            try
            {
                if ((file.Attributes & FileAttributes.ReadOnly) != 0)
                    file.Attributes &= ~FileAttributes.ReadOnly;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
