using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class W17PersistenceRecoveryChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckPlaylistPersistenceRecovery(check);
        CheckWallpaperSetStoreCorruptionRecovery(check);
        CheckClassificationStoreRecoveryAndWriteAtomic(check);
        CheckW17SourceGuards(check);
        Console.WriteLine("W17 persistence recovery checks passed.");
    }

    private static void CheckPlaylistPersistenceRecovery(Action<bool, string> check)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "wa-w17-playlists-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string playlistsPath = Path.Combine(tempDir, "playlists.json");
            string contentsPath = Path.Combine(tempDir, "playlist_contents.json");

            // Write initial valid data and a second update so .previous backups are created
            var initialNames = new List<string> { "Night Chill", "Anime 4K" };
            var updatedNames = new List<string> { "Night Chill", "Anime 4K", "Rainy" };
            ClassificationStore.WriteAtomic(playlistsPath, JsonSerializer.Serialize(initialNames), keepBackup: true);
            ClassificationStore.WriteAtomic(playlistsPath, JsonSerializer.Serialize(updatedNames), keepBackup: true);
            check(File.Exists(playlistsPath + ".previous"),
                "W17 Playlist: WriteAtomic(keepBackup: true) produces playlists.json.previous");

            var initialContents = new Dictionary<string, List<WallpaperInfo>>
            {
                ["Night Chill"] = [new WallpaperInfo { Title = "Gaze", ProjectJsonPath = @"D:\ws\100\project.json" }]
            };
            var updatedContents = new Dictionary<string, List<WallpaperInfo>>
            {
                ["Night Chill"] =
                [
                    new WallpaperInfo { Title = "Gaze", ProjectJsonPath = @"D:\ws\100\project.json" },
                    new WallpaperInfo { Title = "Rain", ProjectJsonPath = @"D:\ws\200\project.json" }
                ]
            };
            ClassificationStore.WriteAtomic(contentsPath, JsonSerializer.Serialize(initialContents), keepBackup: true);
            ClassificationStore.WriteAtomic(contentsPath, JsonSerializer.Serialize(updatedContents), keepBackup: true);

            // Corrupt primary files: 0-byte playlists.json + truncated playlist_contents.json
            File.WriteAllBytes(playlistsPath, []);
            File.WriteAllText(contentsPath, "{\"Night Chill\": [{\"Title\": \"broken");

            var recoveredNames = ClassificationStore.ReadJsonWithPreviousFallback<List<string>>(playlistsPath);
            var recoveredContents = ClassificationStore.ReadJsonWithPreviousFallback<Dictionary<string, List<WallpaperInfo>>>(contentsPath);
            check(recoveredNames is not null && recoveredNames.SequenceEqual(initialNames),
                "W17 Playlist: 0-byte playlists.json recovers cleanly from .previous");
            check(recoveredContents is not null
                && recoveredContents.TryGetValue("Night Chill", out var items)
                && items.Count == 1
                && items[0].Title == "Gaze",
                "W17 Playlist: truncated playlist_contents.json recovers cleanly from .previous");

            string playback = Path.Combine(tempDir, "playback.json");
            ClassificationStore.WriteAtomic(playback, """{"PlayInterval":120}""", keepBackup: true);
            ClassificationStore.WriteAtomic(playback, """{"PlayInterval":300}""", keepBackup: true);
            int? Interval() => ClassificationStore.ReadJsonWithPreviousFallback<Dictionary<string, int>>(playback)?["PlayInterval"];
            check(Interval() == 300, "Playback prefers a valid primary");
            File.WriteAllText(playback, "{");
            check(Interval() == 120, "Playback recovers truncated JSON from .previous");
            File.Delete(playback);
            check(Interval() == 120, "Playback recovers missing JSON from .previous");

            // Subsequent save keeps recovered entries intact
            recoveredNames!.Add("Fresh");
            ClassificationStore.WriteAtomic(playlistsPath, JsonSerializer.Serialize(recoveredNames), keepBackup: true);
            var afterSave = ClassificationStore.ReadJsonWithPreviousFallback<List<string>>(playlistsPath);
            check(afterSave is not null && afterSave.SequenceEqual(["Night Chill", "Anime 4K", "Fresh"]),
                "W17 Playlist: Saving after recovery preserves recovered playlists");

            // Both primary and .previous corrupted -> returns null cleanly without throwing
            File.WriteAllText(playlistsPath, "{broken");
            File.WriteAllBytes(playlistsPath + ".previous", []);
            var doubleCorrupt = ClassificationStore.ReadJsonWithPreviousFallback<List<string>>(playlistsPath);
            check(doubleCorrupt is null,
                "W17 Playlist: Double corruption degrades safely to null without throwing");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void CheckWallpaperSetStoreCorruptionRecovery(Action<bool, string> check)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "wa-w17-sets-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new WallpaperSetStore(tempDir);
            Guid manualId = store.CreateFolder(null, "My Manual Set");
            store.AddWallpapers(manualId, [new WallpaperSetItem("workshop:101", "Sunset")]);
            Guid smartId = store.CreateSmartSet("Safe Scenery", new SmartSetQuery(
                Folders: [],
                Groupings: new Dictionary<int, FacetKind> { [0] = FacetKind.Scenery },
                CommittedTokens: ["rain", "4k"],
                FolderSearch: "",
                ClassificationOpen: true,
                ShowWallpapers: true,
                AgeRatings: WallpaperRatingFilter.Everyone,
                MissingCharacterOnly: false,
                UnclassifiedOnly: false,
                ThemeCachedOnly: false,
                WorkshopFavoriteFilter: false,
                WorkshopFavoriteIds: null,
                SortRules: null)).Id;
            // Trigger one more mutation so .previous holds both manualId + smartId
            store.AddWallpapers(manualId, [new WallpaperSetItem("workshop:202", "Dawn")]);

            string primaryPath = Path.Combine(tempDir, WallpaperSetStore.FileName);
            string backupPath = primaryPath + ".previous";
            check(File.Exists(backupPath),
                "W17 Sets: WallpaperSetStore.Save writes .previous backup");

            // Case 1: 0-byte primary
            File.WriteAllBytes(primaryPath, []);
            var rZero = new WallpaperSetStore(tempDir);
            rZero.Load();
            check(rZero.Find(manualId)?.Wallpapers.Length == 1
                && rZero.Find(smartId)?.SmartQuery?.CommittedTokens.SequenceEqual(["rain", "4k"]) == true
                && rZero.Find(smartId)?.SmartQuery?.AgeRatings == WallpaperRatingFilter.Everyone,
                "W17 Sets: 0-byte wallpaper-sets.json recovers manual folder and smart set from .previous");

            // Case 2: truncated JSON primary
            File.WriteAllText(primaryPath, "{\"version\":2,\"folders\":[{\"id\":\"broken");
            var rTrunc = new WallpaperSetStore(tempDir);
            rTrunc.Load();
            check(rTrunc.Find(manualId) is not null && rTrunc.Find(smartId) is not null,
                "W17 Sets: truncated wallpaper-sets.json recovers from .previous");

            // Case 3: invalid version primary
            File.WriteAllText(primaryPath, "{\"version\":999,\"folders\":[]}");
            var rVer = new WallpaperSetStore(tempDir);
            rVer.Load();
            check(rVer.Find(manualId) is not null && rVer.Find(smartId) is not null,
                "W17 Sets: unsupported version wallpaper-sets.json recovers from .previous");

            // Case 4: double corruption degrades safely to empty without throwing
            File.WriteAllText(primaryPath, "{bad");
            File.WriteAllBytes(backupPath, []);
            var rBoth = new WallpaperSetStore(tempDir);
            rBoth.Load();
            check(rBoth.AllFolders.Count == 0 && !rBoth.SavedViewsMigrated,
                "W17 Sets: Double corruption degrades cleanly to empty store without throwing");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void CheckClassificationStoreRecoveryAndWriteAtomic(Action<bool, string> check)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "wa-w17-classstore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new ClassificationStore(tempDir, Path.Combine(tempDir, "defaults.json"));

            // 1. Review queue .previous backup & recovery
            string rev1 = Guid.NewGuid().ToString("N");
            string rev2 = Guid.NewGuid().ToString("N");
            var q1 = new ClassificationReviewQueue(
                1,
                ["11"],
                new Dictionary<string, PendingClassificationReview>(StringComparer.Ordinal)
                {
                    ["11"] = new("Item 11", DateTimeOffset.UtcNow, rev1, [])
                });
            var q2 = new ClassificationReviewQueue(
                1,
                ["11", "22"],
                new Dictionary<string, PendingClassificationReview>(StringComparer.Ordinal)
                {
                    ["11"] = new("Item 11", DateTimeOffset.UtcNow, rev1, []),
                    ["22"] = new("Item 22", DateTimeOffset.UtcNow, rev2, [])
                });
            store.SaveReviewQueue(q1);
            store.SaveReviewQueue(q2);
            string reviewPath = Path.Combine(tempDir, "Review", "queue.json");
            check(File.Exists(reviewPath + ".previous"),
                "W17 ClassificationStore: SaveReviewQueue writes .previous backup");

            File.WriteAllText(reviewPath, "{truncated");
            var recoveredQueue = store.ReadReviewQueue();
            check(recoveredQueue is not null
                && recoveredQueue.Pending.Count == 1
                && recoveredQueue.Pending.TryGetValue("11", out var rev11)
                && rev11.Title == "Item 11",
                "W17 ClassificationStore: ReadReviewQueue recovers from .previous when primary is truncated");

            // 2. Directory settings .previous backup & recovery
            var d1 = new ClassificationDirectorySettings(
                new Dictionary<int, FacetKind> { [0] = FacetKind.Work },
                [new HiddenClassificationFolder(new FacetKey(FacetKind.Work, "demo"), "Demo")],
                []);
            var d2 = new ClassificationDirectorySettings(
                new Dictionary<int, FacetKind> { [0] = FacetKind.Character },
                [],
                []);
            store.SaveDirectorySettings(d1);
            store.SaveDirectorySettings(d2);
            string dirSettingsPath = Path.Combine(tempDir, "classification.directory.json");
            check(File.Exists(dirSettingsPath + ".previous"),
                "W17 ClassificationStore: SaveDirectorySettings writes .previous backup");

            File.WriteAllBytes(dirSettingsPath, []);
            var recoveredSettings = store.ReadDirectorySettings();
            check(recoveredSettings.Groupings.TryGetValue(0, out var g0) && g0 == FacetKind.Work
                && recoveredSettings.HiddenFolders.Length == 1
                && recoveredSettings.HiddenFolders[0].Key.Id == "demo",
                "W17 ClassificationStore: ReadDirectorySettings recovers from .previous when primary is 0 bytes");

            // 3. Read-only .previous overwrite succeeds and leaves zero temp files
            string targetFile = Path.Combine(tempDir, "atomic-ro-test.json");
            ClassificationStore.WriteAtomic(targetFile, "{\"step\":1}", keepBackup: true);
            ClassificationStore.WriteAtomic(targetFile, "{\"step\":2}", keepBackup: true);
            string roBackup = targetFile + ".previous";
            File.SetAttributes(roBackup, File.GetAttributes(roBackup) | FileAttributes.ReadOnly);
            try
            {
                ClassificationStore.WriteAtomic(targetFile, "{\"step\":3}", keepBackup: true);
                check(File.ReadAllText(targetFile) == "{\"step\":3}"
                    && File.ReadAllText(roBackup) == "{\"step\":2}"
                    && Directory.GetFiles(tempDir, "*.tmp").Length == 0,
                    "W17 WriteAtomic: Overwrites read-only .previous backup cleanly and leaves zero temp files");
            }
            finally
            {
                if (File.Exists(roBackup))
                    File.SetAttributes(roBackup, FileAttributes.Normal);
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void CheckW17SourceGuards(Action<bool, string> check)
    {
        string? repoRoot = FindRepoRoot();
        check(repoRoot is not null, "W17: Located repo root for persistence recovery guards");
        if (repoRoot is null) return;

        string mainVm = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "ViewModels", "MainViewModel.cs"));
        check(mainVm.Contains("ReadJsonWithPreviousFallback(", StringComparison.Ordinal)
            && mainVm.Contains("_playlistsFilePath", StringComparison.Ordinal)
            && mainVm.Contains("DefaultCompactJsonContext.Default.ListString", StringComparison.Ordinal)
            && mainVm.Contains("_playlistContentsFilePath", StringComparison.Ordinal)
            && mainVm.Contains("DefaultCompactJsonContext.Default.DictionaryStringListWallpaperInfo", StringComparison.Ordinal),
            "W17 P1: MainViewModel loads playlists & contents via .previous fallback helper");

        check(mainVm.Contains("_playbackConfigFilePath", StringComparison.Ordinal)
            && mainVm.Contains("AppStoresDefaultJsonContext.Default.PlaybackConfig", StringComparison.Ordinal)
            && mainVm.Contains("JsonSerializer.Serialize(next, Classification.DefaultCompactJsonContext.Default.DictionaryStringListWallpaperInfo)", StringComparison.Ordinal)
            && mainVm.Contains("JsonSerializer.Serialize(names, Classification.DefaultCompactJsonContext.Default.ListString)", StringComparison.Ordinal),
            "Playback and both playlist append writes use the backup policy");

        string classStore = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Classification", "ClassificationStore.cs"));
        check(classStore.Contains("if (File.Exists(temporary)) File.Delete(temporary);", StringComparison.Ordinal)
            && classStore.Contains("Could not clean up temporary file", StringComparison.Ordinal),
            "W17 P2: ClassificationStore.WriteAtomic guards temp cleanup in finally");
    }

    private static string? FindRepoRoot() => CheckTestHelpers.FindRepoRoot();
}
