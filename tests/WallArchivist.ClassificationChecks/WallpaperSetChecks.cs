using System.IO;
using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

internal static class WallpaperSetChecks
{
    internal static void Run(string profile, Action<bool, string> check)
    {
        RunLegacyManualTreeChecks(profile, check);
        RunV2MigrationAndSmartSetChecks(check);
        RunWaveERegressionChecks(check);
    }

    private static void RunLegacyManualTreeChecks(string profile, Action<bool, string> check)
    {
        var store = new WallpaperSetStore(profile);
        store.Load();
        var set = store.CreateFolder(null, "Test");
        var separate = store.CreateFolder(null, "Separate");
        var custom = store.CreateFolder(set, "Custom");
        var first = new WallpaperSetItem("workshop:12", "First");
        var second = new WallpaperSetItem("workshop:34", "Second");
        check(store.AddWallpapers(set, [first, first, second]) == 2 && store.AddWallpapers(set, [first]) == 0,
            "Batch add deduplicates wallpaper references in the destination");

        var import = new WallpaperSetImport("Series", [first], [new("Character", [second], [])]);
        var imported = store.ImportFolder(set, import);
        var importedAgain = store.ImportFolder(set, import);
        var character = store.Children(imported.Id).Single();
        check(importedAgain.Name == "Series (2)" && character.Wallpapers.SequenceEqual([second]),
            "Whole-folder imports retain all levels and preserve an existing same-named folder");

        check(!store.MoveTargets(set, imported.Id).Any(folder => folder.Id == character.Id || folder.Id == separate),
            "Folder movement excludes its own descendants and other sets");
        store.MoveFolder(imported.Id, custom);
        store.RenameFolder(character.Id, "Renamed");
        store.MoveWallpaper(set, imported.Id, first.Key);
        var reloaded = new WallpaperSetStore(profile);
        reloaded.Load();
        check(reloaded.PathTo(character.Id).Select(folder => folder.Name).SequenceEqual(["Test", "Custom", "Series", "Renamed"])
            && reloaded.Get(set).Wallpapers.SequenceEqual([second]) && reloaded.Get(imported.Id).Wallpapers.SequenceEqual([first]),
            "Moves and renames persist and moving a duplicate leaves one destination reference");
        check(reloaded.WallpapersIn([set, imported.Id]).SequenceEqual([second, first, second, first, second]),
            "Selecting a whole wallpaper set includes descendants without visiting a selected branch twice");
        reloaded.RemoveFolder(custom);
        check(!reloaded.Children(set).Any(folder => folder.Id == custom) && reloaded.Children(set).Single().Id == importedAgain.Id,
            "Removing a branch leaves sibling folders and their references intact");
    }

    private static void RunV2MigrationAndSmartSetChecks(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-sets-v2-");
        try
        {
            string dir = tempDir.FullName;
            string setsPath = Path.Combine(dir, WallpaperSetStore.FileName);

            // 1. V1 wallpaper-sets.json loads cleanly with Kind=Manual, Pinned=false, SmartQuery=null
            Guid existingManualId = Guid.NewGuid();
            string v1Json = JsonSerializer.Serialize(new
            {
                version = 1,
                folders = new[]
                {
                    new
                    {
                        id = existingManualId,
                        parentId = (Guid?)null,
                        name = "Genshin",
                        wallpapers = new[] { new { key = "workshop:101", title = "Raiden" } }
                    }
                }
            }, ClassificationRules.JsonOptions);
            File.WriteAllText(setsPath, v1Json);

            var store = new WallpaperSetStore(dir);
            store.Load();
            check(!store.SavedViewsMigrated
                  && store.ManualFolders.Count() == 1
                  && store.Get(existingManualId).Kind == WallpaperSetKind.Manual
                  && !store.Get(existingManualId).Pinned
                  && store.Get(existingManualId).SmartQuery is null,
                "V1 wallpaper-sets.json loads cleanly into V2 store as Manual unpinned set");

            // 2. Lossless migration of legacy SavedGalleryView entries (name collision deduplication + null vs empty sort)
            var legacyViews = new[]
            {
                new SavedGalleryView(
                    "Genshin",
                    [new SavedGalleryFolder(new FacetKey(FacetKind.Work, "genshin"), "原神")],
                    new Dictionary<int, FacetKind> { [0] = FacetKind.Work },
                    0,
                    false,
                    "type:video -r18",
                    "",
                    true,
                    true,
                    [], // explicit empty array = default order
                    WallpaperRatingFilter.Everyone,
                    UnclassifiedOnly: false,
                    Pinned: true,
                    ThemeCachedOnly: true),
                new SavedGalleryView(
                    "NullSort",
                    [],
                    [],
                    0,
                    true,
                    "tone:blue",
                    "foo",
                    false,
                    false,
                    null!, // omitted/null sortRules
                    WallpaperRatingFilter.All,
                    UnclassifiedOnly: true,
                    Pinned: false,
                    ThemeCachedOnly: false)
            };

            int migratedCount = store.MigrateSavedViews(legacyViews);
            check(migratedCount == 2 && store.SavedViewsMigrated,
                "MigrateSavedViews migrates all legacy views into V2 SmartFilter entries");

            var reloaded = new WallpaperSetStore(dir);
            reloaded.Load();
            var migratedGenshin = reloaded.SmartSets.Single(s => s.Name.StartsWith("Genshin", StringComparison.Ordinal));
            var migratedNull = reloaded.SmartSets.Single(s => s.Name == "NullSort");
            check(migratedGenshin.Name == "Genshin (2)"
                  && migratedGenshin.Pinned
                  && migratedGenshin.SmartQuery is { } gq
                  && gq.CommittedTokens.SequenceEqual(["type:video", "-r18"])
                  && gq.SortRules is { Length: 0 } // exact empty array preserved, NOT null!
                  && gq.ThemeCachedOnly
                  && gq.AgeRatings == WallpaperRatingFilter.Everyone,
                "Migrated smart set deduplicates colliding manual name, preserves Pinned, CommittedTokens, and empty SortRules[]");

            check(migratedNull.SmartQuery is { } nq
                  && nq.SortRules is null // null preserved, distinct from []!
                  && nq.MissingCharacterOnly
                  && nq.UnclassifiedOnly
                  && nq.CommittedTokens.SequenceEqual(["tone:blue"]),
                "Migrated smart set preserves null SortRules distinct from empty array");

            // Deleting migrated smart sets must NOT resurrect them on re-migration
            reloaded.RemoveFolder(migratedNull.Id);
            check(reloaded.MigrateSavedViews(legacyViews) == 0 && reloaded.SmartSets.Count() == 1,
                "SavedViewsMigrated flag makes migration idempotent and prevents resurrecting deleted sets");

            // 3. CommittedTokens isolation from live SearchChipState draft
            var chips = new SearchChipState();
            chips.AddCommitted("type:video");
            chips.SetDraft("uncommitted draft text");
            var isolatedQuery = SmartSetQuery.Normalize(new SmartSetQuery(
                [], [], chips.CommittedTokens.ToArray(), "", false, false,
                WallpaperRatingFilter.All, false, false, false,
                WorkshopFavoriteFilter: true, WorkshopFavoriteIds: [9001UL, 9002UL, 9001UL], SortRules: null));
            check(isolatedQuery.CommittedTokens.SequenceEqual(["type:video"])
                  && !isolatedQuery.ToSearchQuery().Contains("uncommitted", StringComparison.Ordinal)
                  && isolatedQuery.WorkshopFavoriteFilter
                  && isolatedQuery.WorkshopFavoriteIds is [9001UL, 9002UL],
                "SmartSetQuery isolates committed chips from live draft and deduplicates WorkshopFavoriteIds");

            // 4. SortRules null vs [] vs [...] JSON round-trip & ContentEquals
            var qNull = isolatedQuery with { SortRules = null };
            var qEmpty = isolatedQuery with { SortRules = [] };
            var qSub = isolatedQuery with { SortRules = [new GallerySortRule(GallerySortField.WorkshopSubscribers, Descending: true)] };
            check(!qNull.ContentEquals(qEmpty) && !qEmpty.ContentEquals(qSub) && qEmpty.ContentEquals(isolatedQuery with { SortRules = [] }),
                "SmartSetQuery.ContentEquals distinguishes null vs [] vs non-empty SortRules");

            var createdNull = reloaded.CreateSmartSet("SortNull", qNull, pinned: false);
            var createdEmpty = reloaded.CreateSmartSet("SortEmpty", qEmpty, pinned: true);
            var createdSub = reloaded.CreateSmartSet("SortSub", qSub, pinned: false);
            string rawV2 = File.ReadAllText(setsPath);
            check(rawV2.Contains("\"version\": 2", StringComparison.Ordinal)
                  && rawV2.Contains("\"sortRules\": []", StringComparison.Ordinal),
                "V2 wallpaper-sets.json writes version 2 and explicit empty sortRules array");

            var verifyStore = new WallpaperSetStore(dir);
            verifyStore.Load();
            check(verifyStore.Get(createdNull.Id).SmartQuery!.SortRules is null
                  && verifyStore.Get(createdEmpty.Id).SmartQuery!.SortRules is { Length: 0 }
                  && verifyStore.Get(createdSub.Id).SmartQuery!.SortRules is [{ Field: GallerySortField.WorkshopSubscribers, Descending: true }],
                "Reloading V2 wallpaper-sets.json preserves null vs [] vs non-empty SortRules");

            // 5. OrderedUnifiedEntries: Pinned -> Manual -> SmartFilter
            var unified = verifyStore.OrderedUnifiedEntries();
            int lastPinnedIdx = Array.FindLastIndex(unified, f => f.Pinned);
            int firstManualIdx = Array.FindIndex(unified, f => !f.Pinned && f.Kind == WallpaperSetKind.Manual);
            int firstSmartIdx = Array.FindIndex(unified, f => !f.Pinned && f.Kind == WallpaperSetKind.SmartFilter);
            check(lastPinnedIdx < firstManualIdx && firstManualIdx < firstSmartIdx,
                "OrderedUnifiedEntries orders Pinned -> Manual -> SmartFilter");

            // 6. TogglePin & manual Children exclusion
            check(verifyStore.Children(null).All(f => f.Kind == WallpaperSetKind.Manual),
                "Children(null) returns Manual folders only, excluding SmartFilter entries");
            check(verifyStore.TogglePin(existingManualId) && verifyStore.Get(existingManualId).Pinned,
                "TogglePin pins top-level manual wallpaper sets");

            // 7. Random reroll helper guarantees a distinct seed even if RNG collides
            var randomRules = new[] { new GallerySortRule(GallerySortField.Random, Descending: false) };
            check(SmartSetQuery.HasRandomSort(randomRules)
                  && !SmartSetQuery.HasRandomSort([])
                  && !SmartSetQuery.HasRandomSort(null)
                  && SmartSetRandomSeed.Next(42, (_, _) => 42) != 42,
                "Random sort detection and SmartSetRandomSeed.Next always reroll to a distinct seed");

            // 8. FreezeSmartSetToManual copies snapshot into new Manual root without altering smart set
            var frozen = verifyStore.FreezeSmartSetToManual(createdSub.Id, "Frozen",
                [new WallpaperSetItem("workshop:555", "One"), new WallpaperSetItem("workshop:555", "Dup"), new WallpaperSetItem("workshop:777", "Two")]);
            check(frozen.Kind == WallpaperSetKind.Manual
                  && frozen.ParentId is null
                  && frozen.Wallpapers.Length == 2
                  && verifyStore.Get(createdSub.Id).Kind == WallpaperSetKind.SmartFilter,
                "FreezeSmartSetToManual creates deduplicated Manual root set and leaves SmartFilter intact");

            // 9. Default smart set name generation
            string autoName = SmartSetQuery.BuildDefaultName(
                qSub with
                {
                    ClassificationOpen = true,
                    Folders = [new SavedGalleryFolder(new FacetKey(FacetKind.Work, "genshin"), "原神")],
                    CommittedTokens = ["type:视频"],
                    WorkshopFavoriteFilter = false,
                    WorkshopFavoriteIds = null
                },
                f => f == GallerySortField.WorkshopSubscribers ? "订阅" : f.ToString(),
                _ => "G",
                "Smart Set");
            check(autoName == "原神 · 视频 · 按订阅",
                $"SmartSetQuery.BuildDefaultName generates concise name (got: {autoName})");

            // 10. MergeDocumentsJson preserves V2 SmartFilter + null vs [] SortRules + V1 Manual tree
            string dirB = Path.Combine(dir, "pc-b");
            Directory.CreateDirectory(dirB);
            var storeB = new WallpaperSetStore(dirB);
            storeB.Load();
            storeB.CreateSmartSet("RemoteEmpty", qEmpty, pinned: false);
            storeB.CreateSmartSet("SortNull", qNull, pinned: true); // collides by name -> OR Pinned
            var mergedBytes = WallpaperSetStore.MergeDocumentsJson(
                File.ReadAllBytes(setsPath),
                File.ReadAllBytes(Path.Combine(dirB, WallpaperSetStore.FileName)));
            string dirMerged = Path.Combine(dir, "merged");
            Directory.CreateDirectory(dirMerged);
            File.WriteAllBytes(Path.Combine(dirMerged, WallpaperSetStore.FileName), mergedBytes);
            var mergedStore = new WallpaperSetStore(dirMerged);
            mergedStore.Load();
            check(mergedStore.SavedViewsMigrated
                  && mergedStore.SmartSets.Any(s => s.Name == "RemoteEmpty" && s.SmartQuery!.SortRules is { Length: 0 })
                  && mergedStore.SmartSets.Single(s => s.Name == "SortNull").Pinned,
                "MergeDocumentsJson merges V2 smart sets, ORs Pinned on match, and preserves empty SortRules[]");

            // 10b. Importing a SmartFilter whose Guid collides with a local Manual child folder must never mutate or pin the child folder
            var collidingChildId = verifyStore.CreateFolder(existingManualId, "ChildManual");
            string collidingRemoteJson = JsonSerializer.Serialize(new
            {
                version = 2,
                folders = new[]
                {
                    new
                    {
                        id = collidingChildId,
                        parentId = (Guid?)null,
                        name = "RemoteSmartCollision",
                        wallpapers = Array.Empty<object>(),
                        kind = (int)WallpaperSetKind.SmartFilter,
                        pinned = true,
                        smartQuery = qNull
                    }
                }
            }, ClassificationRules.JsonOptions);
            byte[] collidedMerged = WallpaperSetStore.MergeDocumentsJson(
                File.ReadAllBytes(setsPath),
                System.Text.Encoding.UTF8.GetBytes(collidingRemoteJson));
            string dirCollided = Path.Combine(dir, "collided");
            Directory.CreateDirectory(dirCollided);
            File.WriteAllBytes(Path.Combine(dirCollided, WallpaperSetStore.FileName), collidedMerged);
            var collidedStore = new WallpaperSetStore(dirCollided);
            collidedStore.Load();
            var intactChild = collidedStore.Get(collidingChildId);
            check(intactChild.Kind == WallpaperSetKind.Manual
                  && intactChild.ParentId == existingManualId
                  && !intactChild.Pinned
                  && collidedStore.SmartSets.Any(s => s.Name == "RemoteSmartCollision" && s.Id != collidingChildId && s.Pinned),
                "MergeDocumentsJson keeps local Manual child unpinned and remaps colliding SmartFilter Guid");

            // 11. Vault CountEntries distinguishes Manual vs SmartFilter counts
            using var doc = JsonDocument.Parse(mergedBytes);
            var (manualCnt, smartCnt) = WallpaperSetStore.CountEntries(doc.RootElement);
            check(manualCnt == 2 && smartCnt >= 4,
                $"CountEntries splits Manual ({manualCnt}) and SmartFilter ({smartCnt}) accurately");

            // 12. SessionState preserves HasActiveViewSortOverride for empty SortRules[]
            var sessionWithEmptyOverride = new SessionState
            {
                SortRules = [],
                HasActiveViewSortOverride = true
            }.Normalize();
            check(sessionWithEmptyOverride.HasActiveViewSortOverride && sessionWithEmptyOverride.SortRules.Length == 0,
                "SessionState.Normalize preserves HasActiveViewSortOverride when SortRules is explicit empty []");

            // 13. LibraryBackupStore includes optional V2 wallpaper-sets.json section
            string backupFile = Path.Combine(dir, "backup-v2.json");
            var backupStore = new LibraryBackupStore(dir);
            backupStore.Export(backupFile, """{"version":1,"works":[],"scenery":[]}""");
            var readBackup = LibraryBackupStore.Read(backupFile);
            string summary = LibraryBackupStore.Summarize(readBackup);
            check(readBackup.Files.ContainsKey(WallpaperSetStore.FileName)
                  && summary.Contains("壁纸集", StringComparison.Ordinal)
                  && summary.Contains("智能集", StringComparison.Ordinal),
                "LibraryBackupStore exports, reads, and summarizes V2 wallpaper-sets.json");
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch { }
        }
    }

    private static void RunWaveERegressionChecks(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-sets-wavee-");
        try
        {
            // 1. Single authoritative store keeps manual additions and smart set updates intact (no stale overwrite).
            var store = new WallpaperSetStore(tempDir.FullName);
            store.Load();
            var rootSet = store.CreateFolder(null, "Favorites");
            var subFolder = store.CreateFolder(rootSet, "Night");
            var smart = store.CreateSmartSet("Videos", SmartSetQuery.Normalize(new SmartSetQuery(
                [], [], ["type:video"], "", false, false,
                WallpaperRatingFilter.All, false, false, false, false, null, null)), pinned: true);
            var extraSet = store.CreateFolder(null, "ImportedPack");
            store.AddWallpapers(subFolder, [new WallpaperSetItem("workshop:901", "City")]);
            store.UpdateSmartSetQuery(smart.Id, smart.SmartQuery! with { UnclassifiedOnly = true });

            var diskCheck = new WallpaperSetStore(tempDir.FullName);
            diskCheck.Load();
            check(diskCheck.Find(extraSet) is not null
                  && diskCheck.Find(subFolder) is { Kind: WallpaperSetKind.Manual }
                  && diskCheck.Get(subFolder).Wallpapers.Any(w => w.Key == "workshop:901")
                  && diskCheck.Get(smart.Id).SmartQuery?.UnclassifiedOnly == true,
                "Wave E: shared WallpaperSetStore keeps added sets/wallpapers intact after smart set update");

            // 2. Subdirectory preservation contract on reload: existing Manual subdir survives, deleted/smart falls back to null.
            Guid? ResolveReload(WallpaperSetStore s, Guid? prev) =>
                prev is { } id && s.Find(id) is { Kind: WallpaperSetKind.Manual } ? id : null;
            check(ResolveReload(diskCheck, subFolder) == subFolder
                  && ResolveReload(diskCheck, smart.Id) is null
                  && ResolveReload(diskCheck, Guid.NewGuid()) is null,
                "Wave E: reload retains existing Manual subdirectory and falls back to root for missing/smart IDs");

            // 3. Ctrl+1..9 shortcut mapping: pinned entries only (< 9 must never spill into unpinned manual/smart sets).
            var ordered = diskCheck.OrderedUnifiedEntries();
            var pinnedOnly = ordered.Where(entry => entry.Pinned).ToArray();
            check(pinnedOnly.Length == 1
                  && pinnedOnly[0].Id == smart.Id
                  && diskCheck.PinnedEntries.Select(e => e.Id).SequenceEqual(pinnedOnly.Select(e => e.Id))
                  && ordered.Length > pinnedOnly.Length,
                "Wave E: PinnedEntries strictly matches pinned prefix of OrderedUnifiedEntries (no unpinned spill)");

            // 4. Static source guards across Wave E fixed files.
            string appDir = WallArchivist.ClassificationChecks.NativeImageStreamGuardChecks.FindProductionSourceRoot();
            var extraStoreNews = Directory.EnumerateFiles(appDir, "*.cs", SearchOption.AllDirectories)
                .Select(path => (Rel: Path.GetRelativePath(appDir, path).Replace('\\', '/'), Text: File.ReadAllText(path)))
                .Where(f => !f.Rel.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                            && !f.Rel.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
                            && !f.Rel.Equals("ViewModels/MainViewModel.WallpaperSets.cs", StringComparison.OrdinalIgnoreCase))
                .Where(f => WallArchivist.ClassificationChecks.NativeImageStreamGuardChecks
                    .StripCommentsAndStrings(f.Text).Contains("new WallpaperSetStore(", StringComparison.Ordinal))
                .Select(f => f.Rel)
                .ToArray();
            check(extraStoreNews.Length == 0,
                extraStoreNews.Length == 0
                    ? "Wave E: zero bypass 'new WallpaperSetStore(' calls outside MainViewModel.WallpaperSets.cs"
                    : "Wave E bypass WallpaperSetStore allocations found: " + string.Join(", ", extraStoreNews));

            string savedViewsCs = File.ReadAllText(Path.Combine(appDir, "Views", "MainPage.SavedViews.cs"));
            int shortcutIdx = savedViewsCs.IndexOf("ApplySavedViewByShortcutIndexAsync", StringComparison.Ordinal);
            string shortcutBody = shortcutIdx >= 0 ? savedViewsCs.Substring(shortcutIdx, Math.Min(420, savedViewsCs.Length - shortcutIdx)) : "";
            int menuIdx = savedViewsCs.IndexOf("BuildUnifiedSetContextMenu", StringComparison.Ordinal);
            string menuBody = menuIdx >= 0 ? savedViewsCs.Substring(menuIdx, Math.Min(300, savedViewsCs.Length - menuIdx)) : "";
            check(shortcutBody.Contains(".Where(entry => entry.Pinned)", StringComparison.Ordinal)
                  && !menuBody.Contains("var store = ViewModel.GetWallpaperSetsStore()", StringComparison.Ordinal),
                "Wave E: Ctrl+1..9 filters Pinned only and BuildUnifiedSetContextMenu does not capture stale store");

            string setsViewCs = File.ReadAllText(Path.Combine(appDir, "Views", "WallpaperSetsView.xaml.cs"));
            int reloadIdx = setsViewCs.IndexOf("internal void ReloadFromDisk()", StringComparison.Ordinal);
            string reloadBody = reloadIdx >= 0 ? setsViewCs.Substring(reloadIdx, Math.Min(900, setsViewCs.Length - reloadIdx)) : "";
            check(reloadBody.Contains("previousFolderId", StringComparison.Ordinal)
                  && reloadBody.Contains("_store.Find(id) is { Kind: WallpaperSetKind.Manual }", StringComparison.Ordinal)
                  && !reloadBody.Contains("_folderId = null;", StringComparison.Ordinal),
                "Wave E: WallpaperSetsView.ReloadFromDisk preserves existing Manual subdirectory");

            string backupCs = File.ReadAllText(Path.Combine(appDir, "ViewModels", "MainViewModel.Backup.cs"));
            int reloadCalls = System.Text.RegularExpressions.Regex.Matches(backupCs, @"ThemeService\.Active\.PresetStore\.Reload\(\)").Count;
            check(reloadCalls == 2,
                $"Wave E: MainViewModel.Backup.cs reloads PresetStore in both restore paths (actual={reloadCalls})");
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch { }
        }
    }
}
