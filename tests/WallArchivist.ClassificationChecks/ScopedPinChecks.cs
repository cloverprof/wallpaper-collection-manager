using System.Text;
using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class ScopedPinChecks
{
    private sealed record TestEntry(string Key, bool IsFolder, string Name, int Metric);

    public static void Run(Action<bool, string> check)
    {
        var tempRoot = Directory.CreateTempSubdirectory("wallarchivist-scoped-pin-");
        try
        {
            TestScopeIsolationAndPersistence(tempRoot.FullName, check);
            TestOrderingPreservesUserOrderAcrossSortsAndFilters(tempRoot.FullName, check);
            TestSameKindMovesAndBoundaries(tempRoot.FullName, check);
            TestBatchPinAndUndoRoundTrip(tempRoot.FullName, check);
            TestRecoveryFromCorruptPrimary(tempRoot.FullName, check);
            TestSaveFailureRollsBackMemoryState(tempRoot.FullName, check);
            TestVaultReplaceAndSmartMerge(tempRoot.FullName, check);
            TestSourceGuards(check);
        }
        finally
        {
            try { tempRoot.Delete(recursive: true); } catch { }
        }
    }

    private static void TestScopeIsolationAndPersistence(string root, Action<bool, string> check)
    {
        string dir = Path.Combine(root, "isolation");
        Directory.CreateDirectory(dir);
        var store = new PinnedItemsStore(dir);

        string allScope = PinnedItemsStore.AllScopeKey;
        string workRoot = PinnedItemsStore.FacetScope(FacetKind.Work);
        string styleRoot = PinnedItemsStore.FacetScope(FacetKind.StyleScale);
        string subPath = PinnedItemsStore.PathScope([new FacetKey(FacetKind.Work, "waves")]);
        string charPath = PinnedItemsStore.PathScope([new FacetKey(FacetKind.Work, "waves"), new FacetKey(FacetKind.Character, "waves/shore")]);
        var setId = Guid.NewGuid();
        string setScope = PinnedItemsStore.SetScope(setId);

        string fWaves = PinnedItemsStore.FolderItemKey(new FacetKey(FacetKind.Work, "waves"));
        string fGenshin = PinnedItemsStore.FolderItemKey(new FacetKey(FacetKind.Work, "genshin"));
        string w1 = PinnedItemsStore.WallpaperItemKey(new WallpaperInfo { WorkshopId = "101" })!;
        string w2 = PinnedItemsStore.WallpaperItemKey(new WallpaperInfo { WorkshopId = "102" })!;

        check(w1 == "workshop:101" && fWaves == "folder:Work:waves",
            "ScopedPin item key formats match spec");
        check(allScope == "all"
              && workRoot == "facet:Work"
              && styleRoot == "facet:StyleScale"
              && subPath == "path:Work:waves"
              && charPath == "path:Work:waves/Character:waves/shore"
              && setScope == $"set:{setId:D}",
            "ScopedPin scope keys isolate all, facet root, nested paths, and sets");

        check(store.Pin(workRoot, [fWaves]), "Pin folder in facet:Work");
        check(store.Pin(styleRoot, [fGenshin]), "Pin folder in facet:StyleScale");
        check(store.Pin(allScope, [w1]), "Pin wallpaper in all");
        check(store.Pin(subPath, [w2]), "Pin wallpaper in path:Work:waves");
        check(store.Pin(setScope, [w1, w2]), "Pin wallpapers in set scope");

        check(store.IsPinned(workRoot, fWaves) && !store.IsPinned(styleRoot, fWaves),
            "ScopedPin isolates facet:Work pins from facet:StyleScale");
        check(store.IsPinned(allScope, w1) && !store.IsPinned(subPath, w1) && store.IsPinned(subPath, w2),
            "ScopedPin isolates all pins from subfolder path pins");
        check(store.IsPinned(setScope, w1) && store.IsPinned(setScope, w2) && !store.IsPinned(charPath, w1),
            "ScopedPin isolates set pins from nested character path pins");

        string jsonPath = Path.Combine(dir, PinnedItemsStore.FileName);
        check(File.Exists(jsonPath), "PinnedItemsStore persists pinned-items.json atomically");
        using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
        check(doc.RootElement.GetProperty("version").GetInt32() == 1
              && doc.RootElement.GetProperty("scopes").ValueKind == JsonValueKind.Object,
            "pinned-items.json contains version: 1 and scopes object");

        var reopened = new PinnedItemsStore(dir);
        reopened.Load();
        check(reopened.GetPinned(workRoot).SequenceEqual([fWaves])
              && reopened.GetPinned(setScope).SequenceEqual([w1, w2]),
            "PinnedItemsStore reloads exact scoped pins and order from disk");
    }

    private static void TestOrderingPreservesUserOrderAcrossSortsAndFilters(string root, Action<bool, string> check)
    {
        string dir = Path.Combine(root, "ordering");
        Directory.CreateDirectory(dir);
        var store = new PinnedItemsStore(dir);
        string scope = PinnedItemsStore.FacetScope(FacetKind.Work);

        // Pin folders [fC, fA] and wallpapers [w3, w1]
        store.Pin(scope, ["folder:Work:c", "workshop:3", "folder:Work:a", "workshop:1"]);

        TestEntry[] raw =
        [
            new("folder:Work:a", true, "Alpha", 10),
            new("folder:Work:b", true, "Beta", 50),
            new("folder:Work:c", true, "Gamma", 5),
            new("folder:Work:d", true, "Delta", 99),
            new("workshop:1", false, "W1", 2),
            new("workshop:2", false, "W2", 80),
            new("workshop:3", false, "W3", 1),
            new("workshop:4", false, "W4", 40)
        ];

        // Sort ascending by Name (ordinary sort).
        var byNameAsc = raw.OrderBy(e => e.IsFolder ? 0 : 1).ThenBy(e => e.Name).ToArray();
        var orderedAsc = store.ApplyPinnedOrder(scope, byNameAsc, e => e.Key, e => e.IsFolder);
        check(orderedAsc.Select(e => e.Key).SequenceEqual([
                "folder:Work:c", "folder:Work:a", "folder:Work:b", "folder:Work:d",
                "workshop:3", "workshop:1", "workshop:2", "workshop:4"
              ]),
            "Pinned folders and wallpapers keep exact pin order while unpinned stay sorted by Name ASC");

        // Sort descending by Metric (different ordinary sort must NOT disrupt pin order).
        var byMetricDesc = raw.OrderBy(e => e.IsFolder ? 0 : 1).ThenByDescending(e => e.Metric).ToArray();
        var orderedDesc = store.ApplyPinnedOrder(scope, byMetricDesc, e => e.Key, e => e.IsFolder);
        check(orderedDesc.Select(e => e.Key).SequenceEqual([
                "folder:Work:c", "folder:Work:a", "folder:Work:d", "folder:Work:b",
                "workshop:3", "workshop:1", "workshop:2", "workshop:4"
              ]),
            "Pinned order is unaffected by Metric DESC sort while unpinned re-sort normally");

        // Search filter temporarily hides folder:Work:c and workshop:3; remaining pinned items stay ahead.
        var filtered = byMetricDesc.Where(e => e.Key is not ("folder:Work:c" or "workshop:3")).ToArray();
        var orderedFiltered = store.ApplyPinnedOrder(scope, filtered, e => e.Key, e => e.IsFolder);
        check(orderedFiltered.Select(e => e.Key).SequenceEqual([
                "folder:Work:a", "folder:Work:d", "folder:Work:b",
                "workshop:1", "workshop:2", "workshop:4"
              ]),
            "Hidden pinned items drop cleanly during search/filter");

        // Clearing filter restores exact original pin order.
        var restored = store.ApplyPinnedOrder(scope, byMetricDesc, e => e.Key, e => e.IsFolder);
        check(restored.Select(e => e.Key).SequenceEqual(orderedDesc.Select(e => e.Key)),
            "Clearing filter restores hidden pinned items to their original pinned slots");

        // Empty scope fast-path returns exact same array instance.
        check(ReferenceEquals(byNameAsc, store.ApplyPinnedOrder("facet:Rating", byNameAsc, e => e.Key, e => e.IsFolder)),
            "Empty pin scope uses zero-allocation fast path");
    }

    private static void TestSameKindMovesAndBoundaries(string root, Action<bool, string> check)
    {
        string dir = Path.Combine(root, "moves");
        Directory.CreateDirectory(dir);
        var store = new PinnedItemsStore(dir);
        string scope = PinnedItemsStore.AllScopeKey;

        store.Pin(scope, ["folder:Work:1", "workshop:10", "folder:Work:2", "workshop:20", "folder:Work:3"]);

        check(store.SameKindPosition(scope, "folder:Work:1") == (0, 3)
              && store.SameKindPosition(scope, "folder:Work:2") == (1, 3)
              && store.SameKindPosition(scope, "folder:Work:3") == (2, 3)
              && store.SameKindPosition(scope, "workshop:10") == (0, 2)
              && store.SameKindPosition(scope, "workshop:20") == (1, 2)
              && store.SameKindPosition(scope, "workshop:999") == (-1, 0),
            "SameKindPosition computes folder and wallpaper ranks independently");

        // Boundaries no-op cleanly.
        check(!store.MoveUp(scope, "folder:Work:1") && !store.MoveToTop(scope, "folder:Work:1")
              && !store.MoveDown(scope, "folder:Work:3") && !store.MoveUp(scope, "workshop:10")
              && !store.MoveDown(scope, "workshop:20"),
            "MoveUp/MoveToTop/MoveDown reject out-of-bounds moves");

        // MoveUp swaps with previous same-kind entry without disturbing wallpapers.
        check(store.MoveUp(scope, "folder:Work:2"), "MoveUp folder 2");
        check(store.GetPinned(scope).Where(PinnedItemsStore.IsFolderItemKey)
                .SequenceEqual(["folder:Work:2", "folder:Work:1", "folder:Work:3"])
              && store.GetPinned(scope).Where(k => !PinnedItemsStore.IsFolderItemKey(k))
                .SequenceEqual(["workshop:10", "workshop:20"]),
            "MoveUp reorders only within same kind (folders) and preserves wallpaper order");

        // MoveDown swaps with next same-kind entry.
        check(store.MoveDown(scope, "folder:Work:2"), "MoveDown folder 2");
        check(store.GetPinned(scope).Where(PinnedItemsStore.IsFolderItemKey)
                .SequenceEqual(["folder:Work:1", "folder:Work:2", "folder:Work:3"]),
            "MoveDown restores folder order");

        // MoveToTop jumps folder 3 to front of folders while leaving wallpapers untouched.
        check(store.MoveToTop(scope, "folder:Work:3"), "MoveToTop folder 3");
        check(store.GetPinned(scope).Where(PinnedItemsStore.IsFolderItemKey)
                .SequenceEqual(["folder:Work:3", "folder:Work:1", "folder:Work:2"])
              && store.GetPinned(scope).Where(k => !PinnedItemsStore.IsFolderItemKey(k))
                .SequenceEqual(["workshop:10", "workshop:20"]),
            "MoveToTop shifts target to index 0 within same kind");

        // Reorder replaces cleanly and deduplicates.
        check(store.Reorder(scope, ["workshop:20", "folder:Work:2", "WORKSHOP:20", "workshop:10"]),
            "Reorder deduplicates case-insensitively");
        check(store.GetPinned(scope).SequenceEqual(["workshop:20", "folder:Work:2", "workshop:10"]),
            "Reorder persists exact supplied order");
    }

    private static void TestBatchPinAndUndoRoundTrip(string root, Action<bool, string> check)
    {
        string dir = Path.Combine(root, "undo");
        Directory.CreateDirectory(dir);
        var store = new PinnedItemsStore(dir);
        var undo = new LibraryUndoManager();
        string scope = PinnedItemsStore.PathScope([new FacetKey(FacetKind.Work, "arknights")]);

        // Initial single pin
        var s0 = store.SnapshotScope(scope);
        store.Pin(scope, ["workshop:1"]);
        undo.Push("Pin 1", () => store.RestoreScope(scope, s0), UndoEffects.GridStructure);

        // Batch pin (mixed folder + wallpapers, with duplicate workshop:1 ignored)
        var s1 = store.SnapshotScope(scope);
        check(store.Pin(scope, ["folder:Character:arknights/amiya", "workshop:1", "workshop:2"]),
            "Batch pin adds new items while skipping existing duplicates");
        undo.Push("Batch pin", () => store.RestoreScope(scope, s1), UndoEffects.GridStructure);

        // Reorder top
        var s2 = store.SnapshotScope(scope);
        check(store.MoveToTop(scope, "workshop:2"), "Move workshop:2 to top");
        undo.Push("Move top", () => store.RestoreScope(scope, s2), UndoEffects.GridStructure);
        check(store.GetPinned(scope).SequenceEqual(["workshop:2", "folder:Character:arknights/amiya", "workshop:1"]),
            "State before undo matches expected order");

        // Undo 1: MoveToTop
        check(undo.TryUndo(out _, out var eff1) && eff1 == UndoEffects.GridStructure
              && store.GetPinned(scope).SequenceEqual(["workshop:1", "folder:Character:arknights/amiya", "workshop:2"]),
            "Undo MoveToTop restores exact previous order with GridStructure effect");

        // Undo 2: Batch pin
        check(undo.TryUndo(out _, out var eff2) && eff2 == UndoEffects.GridStructure
              && store.GetPinned(scope).SequenceEqual(["workshop:1"]),
            "Undo batch pin removes all batch-added items in one step");

        // Undo 3: Initial pin (clears scope entry completely)
        check(undo.TryUndo(out _, out var eff3) && eff3 == UndoEffects.GridStructure
              && store.GetPinned(scope).Length == 0,
            "Undo initial pin leaves scope empty");

        // Batch unpin & undo
        store.Pin(scope, ["workshop:1", "workshop:2", "workshop:3"]);
        var sBeforeUnpin = store.SnapshotScope(scope);
        check(store.Unpin(scope, ["workshop:1", "workshop:3"]), "Batch unpin removes selected items");
        undo.Push("Batch unpin", () => store.RestoreScope(scope, sBeforeUnpin), UndoEffects.GridStructure);
        check(store.GetPinned(scope).SequenceEqual(["workshop:2"]), "Only workshop:2 remains after batch unpin");
        check(undo.TryUndo(out _, out _) && store.GetPinned(scope).SequenceEqual(["workshop:1", "workshop:2", "workshop:3"]),
            "Undo batch unpin restores original pinned order exactly");
    }

    private static void TestRecoveryFromCorruptPrimary(string root, Action<bool, string> check)
    {
        string dir = Path.Combine(root, "recover");
        Directory.CreateDirectory(dir);
        var store = new PinnedItemsStore(dir);
        store.Pin("all", ["workshop:1"]);
        store.Pin("all", ["workshop:2"]); // Creates .previous with ["workshop:1"]
        File.WriteAllText(Path.Combine(dir, PinnedItemsStore.FileName), "{not valid json");

        store.Reload();
        check(store.GetPinned("all").SequenceEqual(["workshop:1"]),
            "PinnedItemsStore recovers from .previous when primary JSON is corrupted");
    }

    private static void TestSaveFailureRollsBackMemoryState(string root, Action<bool, string> check)
    {
        string dir = Path.Combine(root, "save-fail");
        Directory.CreateDirectory(dir);
        string jsonPath = Path.Combine(dir, PinnedItemsStore.FileName);
        var store = new PinnedItemsStore(dir);
        check(store.Pin("all", ["workshop:1"]), "Seed initial pin before blocking save path");

        // Replace target file with a directory of the same name to force an IO failure on SaveLocked().
        File.Delete(jsonPath);
        Directory.CreateDirectory(jsonPath);
        try
        {
            static bool ThrowsIo(Action action)
            {
                try { action(); return false; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
            }

            check(ThrowsIo(() => store.Pin("all", ["workshop:2"]))
                  && store.GetPinned("all").SequenceEqual(["workshop:1"]),
                "Failed Pin() throws and rolls back in-memory scope state");
            check(ThrowsIo(() => store.Pin("facet:Work", ["folder:Work:a"]))
                  && store.GetPinned("facet:Work").Length == 0,
                "Failed Pin() on a new scope leaves no ghost entry in memory");
            check(ThrowsIo(() => store.Unpin("all", ["workshop:1"]))
                  && store.GetPinned("all").SequenceEqual(["workshop:1"]),
                "Failed Unpin() throws and preserves existing pins in memory");
            check(ThrowsIo(() => store.Reorder("all", ["workshop:3"]))
                  && store.GetPinned("all").SequenceEqual(["workshop:1"]),
                "Failed Reorder() throws and rolls back in-memory order");
            check(ThrowsIo(() => store.RestoreScope("all", []))
                  && store.GetPinned("all").SequenceEqual(["workshop:1"]),
                "Failed RestoreScope() throws and preserves previous pins in memory");
        }
        finally
        {
            if (Directory.Exists(jsonPath)) Directory.Delete(jsonPath, recursive: true);
        }
    }

    private static void TestVaultReplaceAndSmartMerge(string root, Action<bool, string> check)
    {
        string pcA = Path.Combine(root, "pcA");
        string pcB = Path.Combine(root, "pcB");
        Directory.CreateDirectory(pcA);
        Directory.CreateDirectory(pcB);

        var storeA = new PinnedItemsStore(pcA);
        storeA.Pin("all", ["workshop:1", "workshop:2"]);
        storeA.Pin("facet:Work", ["folder:Work:waves"]);

        var storeB = new PinnedItemsStore(pcB);
        storeB.Pin("all", ["workshop:2", "workshop:3", "workshop:4"]);
        storeB.Pin("facet:StyleScale", ["folder:StyleScale:anime-fresh"]);

        using var vault = new PersonalDataVaultService(pcA, Path.Combine(root, "auto"));
        string zipA = Path.Combine(root, "pcA" + PersonalDataVaultService.BackupExtension);
        string zipB = Path.Combine(root, "pcB" + PersonalDataVaultService.BackupExtension);
        _ = vault.ExportBackupPackage(pcA, zipA);
        _ = vault.ExportBackupPackage(pcB, zipB);

        // Smart Merge B into A: keeps A's order first and appends new unique keys from B.
        _ = vault.ImportBackupPackage(zipB, pcA, VaultImportMode.Merge);
        storeA.Reload();
        check(storeA.GetPinned("all").SequenceEqual(["workshop:1", "workshop:2", "workshop:3", "workshop:4"])
              && storeA.GetPinned("facet:Work").SequenceEqual(["folder:Work:waves"])
              && storeA.GetPinned("facet:StyleScale").SequenceEqual(["folder:StyleScale:anime-fresh"]),
            "Vault Smart Merge preserves local pin order and appends deduplicated imported pins");

        // Replace A with B: exact replacement and reload.
        _ = vault.ImportBackupPackage(zipB, pcA, VaultImportMode.Replace);
        storeA.Reload();
        check(storeA.GetPinned("all").SequenceEqual(["workshop:2", "workshop:3", "workshop:4"])
              && storeA.GetPinned("facet:Work").Length == 0
              && storeA.GetPinned("facet:StyleScale").SequenceEqual(["folder:StyleScale:anime-fresh"]),
            "Vault Replace import restores exact pinned-items.json state after Reload()");

        // Verify direct BOM-safe MergeJsonBytes
        byte[] bomLocal = Encoding.UTF8.GetPreamble().Concat(
            Encoding.UTF8.GetBytes("""{"version":1,"scopes":{"all":["workshop:10"]}}""")).ToArray();
        byte[] imp = Encoding.UTF8.GetBytes("""{"version":1,"scopes":{"all":["WORKSHOP:10","workshop:11"]}}""");
        var mergedBytes = PinnedItemsStore.MergeJsonBytes(bomLocal, imp);
        using var mergedDoc = JsonDocument.Parse(mergedBytes);
        var arr = mergedDoc.RootElement.GetProperty("scopes").GetProperty("all").EnumerateArray().Select(e => e.GetString()).ToArray();
        check(arr.SequenceEqual(["workshop:10", "workshop:11"]),
            "PinnedItemsStore.MergeJsonBytes handles UTF-8 BOM and case-insensitive dedup");
    }

    private static void TestSourceGuards(Action<bool, string> check)
    {
        string appDir = NativeImageStreamGuardChecks.FindProductionSourceRoot();
        string[] filesToCheck =
        [
            "Classification/PinnedItemsStore.cs",
            "ViewModels/MainViewModel.Classification.cs",
            "ViewModels/MainViewModel.Backup.cs",
            "Views/MainPage.Classification.cs",
            "Views/MainPage.BatchToolbar.cs",
            "Views/MainPage.Sorting.cs",
            "Views/MainPage.SavedViews.cs",
            "Views/WallpaperItem.Layout.cs",
            "Views/WallpaperItem.GlyphShadow.cs",
            "Views/WallpaperSetsView.xaml.cs",
            "Views/WallpaperSetsView.SmartSets.cs"
        ];
        foreach (string rel in filesToCheck)
        {
            string full = Path.Combine(appDir, rel.Replace('/', Path.DirectorySeparatorChar));
            string code = NativeImageStreamGuardChecks.StripCommentsAndStrings(File.ReadAllText(full));
            check(!code.Contains(".AsRandomAccessStream(", StringComparison.Ordinal),
                $"Zero .AsRandomAccessStream( in {rel}");
        }
    }
}
