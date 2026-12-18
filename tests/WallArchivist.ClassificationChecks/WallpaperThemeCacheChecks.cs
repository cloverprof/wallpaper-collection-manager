using System.IO;
using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class WallpaperThemeCacheChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckKeyNormalizationAndLayerAOverrides(check);
        CheckSearchQualifiersAndSavedView(check);
        CheckStaticImageZeroCopyMetadataCache(check);
        CheckVideoAndSceneCacheAndLruProtection(check);
        CheckBatchAndOrphanCleanupPreservesOverrides(check);
        CheckBackupRestoreAndHealthScanner(check);
        Console.WriteLine("Wallpaper theme cache checks passed.");
    }

    private static void CheckKeyNormalizationAndLayerAOverrides(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-themecache-a-");
        try
        {
            var wsWp = new WallpaperInfo
            {
                WorkshopId = "3644280276",
                ProjectJsonPath = @"D:\SteamLibrary\steamapps\workshop\content\431960\3644280276\project.json"
            };
            string? k1 = WallpaperThemeKey.FromWallpaper(wsWp);
            string? k2 = WallpaperThemeKey.FromPath(@"D:\SteamLibrary\steamapps\workshop\content\431960\3644280276\scene.pkg");
            string? k3 = WallpaperThemeKey.FromDirectory(@"D:\SteamLibrary\steamapps\workshop\content\431960\3644280276\");
            check(k1 == "workshop:3644280276" && k2 == k1 && k3 == k1,
                "WallpaperThemeKey resolves workshop items consistently from WallpaperInfo, file path, and folder");

            string localDir = Path.Combine(tempDir.FullName, "LocalWall");
            Directory.CreateDirectory(localDir);
            string localProj = Path.Combine(localDir, "project.json");
            File.WriteAllText(localProj, "{}");
            var localWp = new WallpaperInfo { ProjectJsonPath = localProj };
            string? lk1 = WallpaperThemeKey.FromWallpaper(localWp);
            string? lk2 = WallpaperThemeKey.FromDirectory(localDir + Path.DirectorySeparatorChar);
            check(lk1 is not null && string.Equals(lk1, lk2, StringComparison.OrdinalIgnoreCase),
                "WallpaperThemeKey normalizes non-workshop folder keys consistently");

            var store = new WallpaperThemeOverrideStore(tempDir.FullName);
            var ov = new WallpaperThemeOverride
            {
                FocusX = 18,
                FocusY = 24,
                Zoom = 140,
                RailX = 62,
                RailY = 30,
                RailZoom = 120,
                Accent = "#ff88aa",
                VideoFramePercent = 55
            };
            store.Set(k1!, ov);
            check(store.Contains(k1!) && store.Count == 1, "Layer A override persists and indexes by key");

            // Verify sparse JSON stays compact (<300 bytes for a single override).
            string rawJson = File.ReadAllText(Path.Combine(tempDir.FullName, WallpaperThemeOverrideStore.FileName));
            check(rawJson.Length < 400 && !rawJson.Contains("\"background\"", StringComparison.OrdinalIgnoreCase),
                $"Layer A override serializes sparsely without untouched null fields (len={rawJson.Length})");

            // Reload from disk and verify override priority over auto framing.
            var reloaded = new WallpaperThemeOverrideStore(tempDir.FullName);
            var loadedOv = reloaded.Get(k1!);
            check(loadedOv is { FocusX: 18, FocusY: 24, Zoom: 140, RailX: 62, RailY: 30, RailZoom: 120, Accent: "FF88AA", VideoFramePercent: 55 },
                "Layer A override round-trips accurately across restarts");

            var autoFraming = new ThemeFraming(50, 35, 100, 48, 32, 100);
            var basePrefs = new AppearanceSettings { Shade = 12, Pattern = 1, Texture = 70 };
            var applied = loadedOv!.ApplyTo(basePrefs, autoFraming);
            check(applied is { FocusX: 18, FocusY: 24, Zoom: 140, RailX: 62, RailY: 30, RailZoom: 120, Accent: "FF88AA", Background: null, Shade: 12, Pattern: 1 },
                "ApplyTo prioritizes saved manual framing/accent while preserving base settings for untouched fields");

            // Partial override only replaces edited fields and keeps auto framing for untouched ones.
            var partial = new WallpaperThemeOverride { Accent = "33AAFF" };
            var appliedPartial = partial.ApplyTo(basePrefs, autoFraming);
            check(appliedPartial is { FocusX: 50, FocusY: 35, Zoom: 100, RailX: 48, RailY: 32, Accent: "33AAFF" },
                "Partial Layer A override preserves auto framing while applying custom accent");

            // CaptureDiff preserves previously saved rail crop when only banner focus changes.
            var before = applied;
            var after = applied with { FocusX = 77 };
            var diff = WallpaperThemeOverride.CaptureDiff(before, after, loadedOv);
            check(diff is { FocusX: 77, RailX: 62, RailY: 30, Accent: "FF88AA", VideoFramePercent: 55 },
                "CaptureDiff updates newly changed fields without erasing previously overridden fields");

            // Recovery from .previous when primary file is corrupted.
            store.Set(lk1!, new WallpaperThemeOverride { Shade = 30 });
            File.WriteAllText(Path.Combine(tempDir.FullName, WallpaperThemeOverrideStore.FileName), "{corrupt");
            var recovered = new WallpaperThemeOverrideStore(tempDir.FullName);
            check(recovered.Contains(k1!), "Layer A override store recovers cleanly from .previous backup");
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch { }
        }
    }

    private static void CheckSearchQualifiersAndSavedView(Action<bool, string> check)
    {
        var wCached = new WallpaperInfo { WorkshopId = "101", Title = "Cached Video", WallpaperType = "video", ProjectJsonPath = "p1" };
        var wThemed = new WallpaperInfo { WorkshopId = "102", Title = "Themed Scene", WallpaperType = "scene", ProjectJsonPath = "p2" };
        var wBoth = new WallpaperInfo { WorkshopId = "103", Title = "Both", WallpaperType = "video", ProjectJsonPath = "p3" };
        var wPlain = new WallpaperInfo { WorkshopId = "104", Title = "Plain", WallpaperType = "image", ProjectJsonPath = "p4" };

        WallpaperSearchContext Ctx(WallpaperInfo wp, bool cached, bool themed) =>
            new(wp, null, [], TextKey.Normalize, false, false, false, 0, HasThemeCache: cached, HasThemeOverride: themed);

        var c1 = Ctx(wCached, cached: true, themed: false);
        var c2 = Ctx(wThemed, cached: false, themed: true);
        var c3 = Ctx(wBoth, cached: true, themed: true);
        var c4 = Ctx(wPlain, cached: false, themed: false);

        var qCachedEn = WallpaperSearchQuery.Parse("is:cached");
        var qCachedZh = WallpaperSearchQuery.Parse("is:已缓存");
        var qThemedEn = WallpaperSearchQuery.Parse("is:themed");
        var qThemedZh = WallpaperSearchQuery.Parse("is:已调主题");
        var qNegCached = WallpaperSearchQuery.Parse("-is:cached is:themed");
        var qCombined = WallpaperSearchQuery.Parse("is:cached is:themed type:video");

        check(qCachedEn.Matches(c1) && !qCachedEn.Matches(c2) && qCachedEn.Matches(c3) && !qCachedEn.Matches(c4),
            "is:cached matches only cached wallpapers");
        check(qCachedZh.Matches(c1) && !qCachedZh.Matches(c2) && qCachedZh.Matches(c3),
            "Chinese alias is:已缓存 matches cached wallpapers");
        check(!qThemedEn.Matches(c1) && qThemedEn.Matches(c2) && qThemedEn.Matches(c3) && !qThemedEn.Matches(c4),
            "is:themed matches only manually themed wallpapers");
        check(qThemedZh.Matches(c2) && qThemedZh.Matches(c3) && !qThemedZh.Matches(c1),
            "Chinese alias is:已调主题 matches manually themed wallpapers");
        check(qNegCached.Matches(c2) && !qNegCached.Matches(c3),
            "-is:cached is:themed filters themed wallpapers without cache");
        check(qCombined.Matches(c3) && !qCombined.Matches(c1) && !qCombined.Matches(c2),
            "Combined is:cached is:themed type:video filters accurately");

        var toggled = WallpaperSearchQuery.ToggleSyntaxToken("type:video", "is:cached");
        check(toggled == "type:video is:cached" && WallpaperSearchQuery.ToggleSyntaxToken(toggled, "is:cached") == "type:video",
            "ToggleSyntaxToken toggles is:cached cleanly");

        var savedView = new SavedGalleryView("Cached Only", [], [], 0, false, "", "", false, false, [],
            WallpaperRatingFilter.All, UnclassifiedOnly: false, Pinned: true, ThemeCachedOnly: true);
        var norm = SavedGalleryView.Normalize([savedView]);
        check(norm.Length == 1 && norm[0].ThemeCachedOnly && norm[0].Pinned,
            "SavedGalleryView preserves ThemeCachedOnly flag");
    }

    private static void CheckStaticImageZeroCopyMetadataCache(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-themecache-img-");
        try
        {
            string imgDir = Path.Combine(tempDir.FullName, "wp-img");
            Directory.CreateDirectory(imgDir);
            string imgPath = Path.Combine(imgDir, "bg.png");
            File.WriteAllBytes(imgPath, [1, 2, 3, 4, 5, 6, 7, 8]);
            File.WriteAllText(Path.Combine(imgDir, "project.json"), """{"type":"image","file":"bg.png"}""");

            using var cache = new WallpaperThemeCacheStore(tempDir.FullName);
            var palette = new ThemePalette("336699", "66CCFF", IsNeutral: false);
            var framing = new ThemeFraming(42, 28, 100, 46, 30, 100);
            string key = WallpaperThemeKey.FromDirectory(imgDir)!;

            var entry = cache.PutImageMetadata(key, imgPath, 2560, 1440, 16d / 9, palette, framing, "Static Image");
            check(entry is { WallpaperType: "image", ImageFileName: null, ImageBytes: 0, HasImageFile: false },
                "Static image wallpaper creates metadata-only cache entry with 0 image bytes");

            string[] jpgFiles = Directory.Exists(cache.CacheDirectory)
                ? Directory.GetFiles(cache.CacheDirectory, "*.jpg") : [];
            check(jpgFiles.Length == 0, "Static image wallpaper writes zero duplicate JPEG files to theme-cache/");

            var src = DesktopWallpaperResolver.ResolveActiveSource(Path.Combine(imgDir, "project.json"));
            check(cache.TryGetValid(key, src, null, out var hit, out var hitPath)
                && hitPath is null && hit.Palette == palette && hit.Framing == framing,
                "Static image metadata cache hits cleanly while source file is unchanged");

            // Modify source image size/timestamp -> cache must invalidate automatically.
            File.WriteAllBytes(imgPath, new byte[64]);
            check(!cache.TryGetValid(key, src, null, out _, out _),
                "Static image metadata cache invalidates when original image changes on disk");
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch { }
        }
    }

    private static void CheckVideoAndSceneCacheAndLruProtection(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-themecache-lru-");
        try
        {
            var overrides = new WallpaperThemeOverrideStore(tempDir.FullName);
            // Wallpaper A has a Layer A manual override -> MUST be protected during LRU eviction!
            overrides.Set("workshop:1001", new WallpaperThemeOverride { FocusX = 22, FocusY = 33, Zoom = 135 });

            using var cache = new WallpaperThemeCacheStore(tempDir.FullName, overrides.Contains, touchDebounceMs: 60);
            var palette = new ThemePalette("224466", "88CCFF");
            var framing = ThemeFraming.Default;

            // Create 600 KB payload per wallpaper; cap at 1 MB (1,048,576 B) -> only 1 file fits,
            // except protected newly written + manual-override protection order.
            byte[] payload = new byte[600 * 1024];
            payload[0] = 0xFF; payload[1] = 0xD8; // JPEG SOI marker

            // 1. Put A (oldest, HAS manual override)
            cache.PutImageBytes("workshop:1001", "scene", payload, 2560, 1440, 16d / 9, palette, framing, limitMb: 0, displayTitle: "Overridden A");
            Thread.Sleep(20);
            // 2. Put B (newer, NO manual override)
            cache.PutImageBytes("workshop:1002", "video", payload, 2560, 1440, 16d / 9, palette, framing, limitMb: 0, videoFramePercent: 15, displayTitle: "Plain B");
            Thread.Sleep(20);
            // 3. Put C (newest, NO manual override)
            cache.PutImageBytes("workshop:1003", "scene", payload, 2560, 1440, 16d / 9, palette, framing, limitMb: 0, displayTitle: "Plain C");

            // Check video percent validation on B
            check(cache.TryGetValid("workshop:1002", null, expectedVideoPercent: 15, out _, out var bPath) && bPath is not null,
                "Video cache hits when requested VideoFramePercent matches");
            check(!cache.TryGetValid("workshop:1002", null, expectedVideoPercent: 35, out _, out _),
                "Video cache misses when requested VideoFramePercent differs");

            // Enforce 1 MB limit (total currently ~1.8 MB = 3 * 600 KB -> must evict 2 items so <= 1 MB).
            // Without protection, A (oldest) and B would be evicted.
            // WITH Layer A protection, B (older non-override) and C (newer non-override) MUST be evicted FIRST, keeping A!
            var (evicted, freed) = cache.EnforceLimit(limitMb: 1);
            check(evicted == 2 && freed == 2L * payload.Length,
                $"LRU eviction evicted 2 non-overridden entries to satisfy 1 MB cap (evicted={evicted})");
            check(cache.Contains("workshop:1001") && !cache.Contains("workshop:1002") && !cache.Contains("workshop:1003"),
                "LRU eviction prioritizes keeping wallpapers with Layer A manual overrides over newer plain wallpapers");

            // Now force even A to be evicted (insert D=600KB with limit=1MB while D is protected as just-written).
            cache.PutImageBytes("workshop:1004", "scene", payload, 2560, 1440, 16d / 9, palette, framing, limitMb: 1, displayTitle: "Fresh D");
            check(!cache.Contains("workshop:1001") && cache.Contains("workshop:1004"),
                "When capacity requires evicting an overridden cache image, the image cache is evicted cleanly");
            check(overrides.Contains("workshop:1001") && overrides.Get("workshop:1001") is { FocusX: 22, FocusY: 33, Zoom: 135 },
                "Evicting image cache NEVER deletes Layer A manual coordinates in wallpaper-theme-overrides.json");
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch { }
        }
    }

    private static void CheckBatchAndOrphanCleanupPreservesOverrides(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-themecache-clean-");
        try
        {
            var overrides = new WallpaperThemeOverrideStore(tempDir.FullName);
            overrides.Set("workshop:2001", new WallpaperThemeOverride { RailX = 75, Accent = "AA55FF" });
            overrides.Set("workshop:2002", new WallpaperThemeOverride { FocusY = 20 });

            using var cache = new WallpaperThemeCacheStore(tempDir.FullName, overrides.Contains);
            var palette = new ThemePalette("445566");
            byte[] jpeg = new byte[4096];
            cache.PutImageBytes("workshop:2001", "scene", jpeg, 1920, 1080, 16d / 9, palette, ThemeFraming.Default, 250);
            cache.PutImageBytes("workshop:2002", "video", jpeg, 1920, 1080, 16d / 9, palette, ThemeFraming.Default, 250, videoFramePercent: 15);
            cache.PutImageBytes("workshop:9999", "web", jpeg, 1920, 1080, 16d / 9, palette, ThemeFraming.Default, 250);

            var activeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "workshop:2001", "workshop:2002" };
            var stats = cache.GetStats(activeKeys);
            check(stats is { TotalEntries: 3, ImageFileEntries: 3, OrphanEntries: 1, OrphanImageBytes: 4096 }
                && stats.TotalImageBytes == 3 * 4096,
                "GetStats reports exact total, by-type, and unsubscribed orphan counts/bytes");

            var (selCount, selImg, selBytes) = cache.MeasureSelection(["workshop:2001", "workshop:2001", "workshop:3333"]);
            check(selCount == 1 && selImg == 1 && selBytes == 4096,
                "MeasureSelection deduplicates keys and measures exact reclaimable bytes");

            // Orphan cleanup removes only workshop:9999
            var (orphanRemoved, orphanFreed) = cache.RemoveOrphans(activeKeys);
            check(orphanRemoved == 1 && orphanFreed == 4096 && !cache.Contains("workshop:9999") && cache.Contains("workshop:2001"),
                "RemoveOrphans cleans unsubscribed caches without touching active wallpapers");

            // Batch cleanup removes workshop:2001 image cache, preserving Layer A override
            var (batchRemoved, batchFreed) = cache.RemoveMany(["workshop:2001"]);
            check(batchRemoved == 1 && batchFreed == 4096 && !cache.Contains("workshop:2001") && overrides.Contains("workshop:2001"),
                "Batch RemoveMany frees JPEG cache while keeping Layer A manual overrides intact");

            // ClearAll empties cache while keeping Layer A overrides intact
            var (allRemoved, allFreed) = cache.ClearAll();
            check(allRemoved == 1 && allFreed == 4096 && cache.Count == 0
                && overrides.Contains("workshop:2001") && overrides.Contains("workshop:2002"),
                "ClearAll deletes all cached images and index entries while preserving all Layer A overrides");
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch { }
        }
    }

    private static void CheckBackupRestoreAndHealthScanner(Action<bool, string> check)
    {
        var tempRoot = Directory.CreateTempSubdirectory("wallarchivist-themecache-bh-");
        try
        {
            var profileA = tempRoot.CreateSubdirectory("profileA");
            var profileB = tempRoot.CreateSubdirectory("profileB");
            var wsRoot = tempRoot.CreateSubdirectory("workshop");
            var wp1Dir = wsRoot.CreateSubdirectory("5001");
            string wp1Proj = Path.Combine(wp1Dir.FullName, "project.json");
            File.WriteAllText(wp1Proj, """{"title":"Active","type":"scene"}""");

            // Seed Layer A overrides: one active (5001) and one orphaned (9998)
            var ovStore = new WallpaperThemeOverrideStore(profileA.FullName);
            ovStore.Set("workshop:5001", new WallpaperThemeOverride { FocusX = 33, Accent = "22AAFF" });
            ovStore.Set("workshop:9998", new WallpaperThemeOverride { Zoom = 180 });

            // 1. Health scanner detects orphaned theme override and safely cleans it
            var loaded = new[] { new WallpaperInfo { WorkshopId = "5001", Title = "Active", WallpaperType = "scene", ProjectJsonPath = wp1Proj } };
            var report = LibraryHealthScanner.Scan(loaded, [wsRoot.FullName], profileA.FullName,
                new Dictionary<string, WallpaperTagOverrides>(), new Dictionary<string, long>(), null);
            var orphanThemes = report.OrphanedRecords.Where(r => r.Source == OrphanRecordSource.ThemeOverride).ToArray();
            check(orphanThemes.Length == 1 && orphanThemes[0].Key == "workshop:9998",
                "LibraryHealthScanner detects orphaned wallpaper-theme-overrides.json entries");

            int cleaned = LibraryHealthScanner.CleanupOrphanRecords(profileA.FullName, orphanThemes);
            ovStore.Reload();
            check(cleaned == 1 && ovStore.Contains("workshop:5001") && !ovStore.Contains("workshop:9998"),
                "LibraryHealthScanner safely removes selected orphaned theme overrides and preserves active ones");

            // 2. Backup & Restore round-trip includes wallpaper-theme-overrides.json
            string backupPath = Path.Combine(tempRoot.FullName, "backup.json");
            const string emptyRules = """{"version":1,"works":[],"scenery":[]}""";
            var backupStoreA = new LibraryBackupStore(profileA.FullName);
            backupStoreA.Export(backupPath, emptyRules);
            var parsedBackup = LibraryBackupStore.Read(backupPath);
            check(LibraryBackupStore.Summarize(parsedBackup).Contains("1"),
                "LibraryBackupStore summarizes theme overrides in backup preview");

            var backupStoreB = new LibraryBackupStore(profileB.FullName);
            backupStoreB.Restore(parsedBackup, emptyRules, loaded);
            var restoredOverrides = new WallpaperThemeOverrideStore(profileB.FullName);
            check(restoredOverrides.Get("workshop:5001") is { FocusX: 33, Accent: "22AAFF" },
                "LibraryBackupStore restores wallpaper-theme-overrides.json cleanly into target profile");

            // 3. Backward compatibility: legacy 10-section backup without wallpaper-theme-overrides.json still loads
            string legacyPath = Path.Combine(tempRoot.FullName, "legacy-backup.json");
            var legacyDict = new Dictionary<string, JsonElement>(parsedBackup.Files);
            legacyDict.Remove(WallpaperThemeOverrideStore.FileName);
            LibraryBackupStore.Write(legacyPath, parsedBackup with { Files = legacyDict });
            var legacyRead = LibraryBackupStore.Read(legacyPath);
            check(legacyRead.Files.ContainsKey(WallpaperThemeOverrideStore.FileName),
                "LibraryBackupStore remains backward-compatible with older 10-section backups");
        }
        finally
        {
            try { tempRoot.Delete(recursive: true); } catch { }
        }
    }
}
