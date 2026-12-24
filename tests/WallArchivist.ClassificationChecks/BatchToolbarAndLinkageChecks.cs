using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class BatchToolbarAndLinkageChecks
{
    public static void Run(Action<bool, string> check)
    {
        RunBatchCoverResetChecks(check);
        RunMergeCoverMigrationChecks(check);
        RunBatchSummaryAndOverflowChecks(check);
        RunWallpaperSetBatchOpsChecks(check);
        RunSourceLinkageGuards(check);
    }

    private static void RunBatchCoverResetChecks(Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wallarchivist-batch-cover-");
        try
        {
            var waves = new FacetKey(FacetKind.Work, "waves");
            var genshin = new FacetKey(FacetKind.Work, "genshin");
            var hsr = new FacetKey(FacetKind.Work, "hsr");
            var author = new FacetKey(FacetKind.Author, "a1");

            var initial = new ClassificationDirectorySettings(
                new() { [0] = FacetKind.Work },
                [],
                [
                    new([waves], "workshop:1"),
                    new([genshin], "workshop:2"),
                    new([hsr], "workshop:3"),
                    new([author, waves], "workshop:4")
                ]);

            var store = new ClassificationStore(temp.FullName, "unused.json");
            store.SaveDirectorySettings(initial);

            // Clearing paths that have no custom cover reports 0 and skips rewriting the file.
            var (unchanged, zeroRemoved) = initial.WithCoversCleared([[new FacetKey(FacetKind.Work, "missing")]]);
            check(zeroRemoved == 0 && ReferenceEquals(unchanged, initial),
                "WithCoversCleared returns original settings and 0 when no selected folder has a custom cover");

            // Clearing multiple covers removes all matching entries in a single update while preserving other scopes.
            var (afterBatch, removed) = initial.WithCoversCleared([[waves], [genshin]]);
            check(removed == 2
                && afterBatch.CoverFor([waves]) is null
                && afterBatch.CoverFor([genshin]) is null
                && afterBatch.CoverFor([hsr]) == "workshop:3"
                && afterBatch.CoverFor([author, waves]) == "workshop:4",
                "WithCoversCleared clears all targeted folder covers in one pass and keeps unrelated scopes intact");

            string dirPath = Path.Combine(temp.FullName, "classification.directory.json");
            store.SaveDirectorySettings(afterBatch);
            var reloaded = store.ReadDirectorySettings();
            check(reloaded.Covers.Length == 2
                && reloaded.CoverFor([waves]) is null
                && reloaded.CoverFor([genshin]) is null
                && reloaded.CoverFor([hsr]) == "workshop:3"
                && reloaded.CoverFor([author, waves]) == "workshop:4",
                "Single-write batch cover reset persists atomically and preserves unrelated scopes");

            // Also verify ResetClassificationFolderCovers calls SaveDirectorySettings exactly once and skips disk writes when 0 matched.
            string vmClassPath = Path.Combine(NativeImageStreamGuardChecks.FindProductionSourceRoot(), "ViewModels", "MainViewModel.Classification.cs");
            string vmClass = File.ReadAllText(vmClassPath);
            int resetIdx = vmClass.IndexOf("internal int ResetClassificationFolderCovers(", StringComparison.Ordinal);
            check(resetIdx >= 0, "MainViewModel.Classification.cs defines ResetClassificationFolderCovers");
            string resetSlice = vmClass.Substring(resetIdx, Math.Min(360, vmClass.Length - resetIdx));
            int saveCalls = resetSlice.Split("SaveDirectorySettings(").Length - 1;
            check(saveCalls == 1 && resetSlice.Contains("if (removed == 0) return 0;", StringComparison.Ordinal),
                "ResetClassificationFolderCovers writes disk at most once and skips writes when nothing matched");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void RunMergeCoverMigrationChecks(Action<bool, string> check)
    {
        var src = new FacetKey(FacetKind.Work, "old-work");
        var dst = new FacetKey(FacetKind.Work, "new-work");
        var other = new FacetKey(FacetKind.Work, "other");
        var author = new FacetKey(FacetKind.Author, "creator");
        var srcChar = new FacetKey(FacetKind.Character, "old-work/alice");
        var dstChar = new FacetKey(FacetKind.Character, "new-work/alice");

        // 1. Target has no cover -> source cover migrates to target (both root and nested) and child character remaps.
        var settings1 = new ClassificationDirectorySettings([], [],
        [
            new([src], "workshop:10"),
            new([author, src], "workshop:11"),
            new([src, srcChar], "workshop:12"),
            new([other], "workshop:99")
        ]);
        var (merged1, changed1) = settings1.WithMergedCategoryCovers(src, dst);
        var after1 = settings1 with { Covers = merged1 };
        check(changed1
            && after1.CoverFor([src]) is null
            && after1.CoverFor([dst]) == "workshop:10"
            && after1.CoverFor([author, dst]) == "workshop:11"
            && after1.CoverFor([dst, dstChar]) == "workshop:12"
            && after1.CoverFor([other]) == "workshop:99",
            "Merging categories migrates source covers (root, nested, child character) to target when target has none");

        // 2. Target already has a cover -> existing target cover wins and source cover is dropped.
        var settings2 = new ClassificationDirectorySettings([], [],
        [
            new([src], "workshop:10"),
            new([dst], "workshop:20"),
            new([author, src], "workshop:11"),
            new([author, dst], "workshop:21")
        ]);
        var (merged2, changed2) = settings2.WithMergedCategoryCovers(src, dst);
        var after2 = settings2 with { Covers = merged2 };
        check(changed2
            && after2.Covers.Length == 2
            && after2.CoverFor([dst]) == "workshop:20"
            && after2.CoverFor([author, dst]) == "workshop:21",
            "Merging categories keeps target's existing cover when both source and target define one");

        // 3. Unrelated covers are untouched with changed=false.
        var settings3 = new ClassificationDirectorySettings([], [], [new([other], "workshop:99")]);
        var (merged3, changed3) = settings3.WithMergedCategoryCovers(src, dst);
        check(!changed3 && ReferenceEquals(merged3, settings3.Covers),
            "Merging unrelated categories leaves covers untouched");
    }

    private static void RunBatchSummaryAndOverflowChecks(Action<bool, string> check)
    {
        var empty = new BatchSelectionSummary(0, 0, 0, 0, 0, 0, 0);
        check(empty.FormatHeader(false) == UiText.Get("选择壁纸或文件夹")
            && !BatchToolbarLayout.ShouldShowResetAutoCover(empty)
            && !BatchToolbarLayout.IsUnsubscribeEnabled(empty)
            && !BatchToolbarLayout.IsSharePackExportEnabled(empty),
            "Empty batch selection disables actions and hides reset auto cover");

        var mixed = new BatchSelectionSummary(
            SelectedFolderCount: 2,
            SelectedWallpaperCount: 5,
            ExpandedWallpaperCount: 42,
            DirectExpandedWallpaperCount: 5,
            PinnedFolderCount: 1,
            WorkshopCount: 10,
            TotalBytes: 0);
        check(mixed.FormatHeader(false) == "已选 2 个文件夹 · 5 张壁纸（共 42 张）"
            && mixed.FormatUnsubscribeBreakdown() == "将作用于 2 个文件夹内的 37 张壁纸，另有 5 张单独选中的壁纸"
            && BatchSelectionSummary.FormatHideToast(42, 2) == "已隐藏 42 张（含 2 个文件夹）"
            && BatchSelectionSummary.FormatGroupToast(42, 2, "Fav") == "已加入「Fav」42 张（含 2 个文件夹）"
            && BatchToolbarLayout.ShouldShowResetAutoCover(mixed)
            && BatchToolbarLayout.IsUnsubscribeEnabled(mixed)
            && BatchToolbarLayout.IsSharePackExportEnabled(mixed),
            "Mixed folder+wallpaper batch summary formats header, unsubscribe breakdown, and undo toasts accurately");

        var allLocal = new BatchSelectionSummary(0, 3, 3, 3, 0, 0, 0);
        check(allLocal.IsAllLocal
            && !BatchToolbarLayout.IsUnsubscribeEnabled(allLocal)
            && BatchToolbarLayout.GetUnsubscribeTooltip(allLocal) == UiText.Get("所选均为本地壁纸")
            && !BatchToolbarLayout.IsSharePackExportEnabled(allLocal)
            && !BatchToolbarLayout.ShouldShowResetAutoCover(allLocal),
            "All-local selection disables unsubscribe and share pack export with local-only tooltip");

        var foldersNoPinned = new BatchSelectionSummary(2, 0, 12, 0, 0, 12, 0);
        check(!BatchToolbarLayout.ShouldShowResetAutoCover(foldersNoPinned)
            && foldersNoPinned.FormatHeader(false) == "已选 2 个文件夹（共 12 张）"
            && foldersNoPinned.FormatUnsubscribeBreakdown() == "将作用于 2 个文件夹内的 12 张壁纸",
            "Folder-only selection without custom covers hides reset auto cover and formats breakdown cleanly");

        // Overflow priority rules: 7 primary slots ordered SelectAll..Favorites, lower priority collapses first.
        double[] widths = [60, 80, 96, 80, 80, 84, 80]; // sum + 6*6 spacing = 596
        double moreWidth = 72;
        int full = BatchToolbarLayout.ComputeVisiblePrimaryCount(700, widths, moreWidth, spacing: 6, moreGap: 8);
        check(full == 7 && BatchToolbarLayout.ComputeOverflowActions(full).Length == 0,
            "Wide batch toolbar shows all 7 primary buttons with zero overflow");

        int dropOne = BatchToolbarLayout.ComputeVisiblePrimaryCount(620, widths, moreWidth, spacing: 6, moreGap: 8);
        check(dropOne == 6 && BatchToolbarLayout.ComputeOverflowActions(dropOne).SequenceEqual([BatchToolbarAction.Favorites]),
            "Narrowing batch toolbar overflows Favorites first");

        int dropThree = BatchToolbarLayout.ComputeVisiblePrimaryCount(430, widths, moreWidth, spacing: 6, moreGap: 8);
        check(dropThree == 4 && BatchToolbarLayout.ComputeOverflowActions(dropThree)
            .SequenceEqual([BatchToolbarAction.Hide, BatchToolbarAction.Unsubscribe, BatchToolbarAction.Favorites]),
            "Further narrowing overflows Hide, Unsubscribe, Favorites in priority order");

        int tiny = BatchToolbarLayout.ComputeVisiblePrimaryCount(100, widths, moreWidth, spacing: 6, moreGap: 8);
        check(tiny == 0 && BatchToolbarLayout.ComputeOverflowActions(tiny).Length == 7,
            "Ultra-narrow batch toolbar overflows all 7 primary actions without wrapping");
    }

    private static void RunWallpaperSetBatchOpsChecks(Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wallarchivist-sets-batch-");
        try
        {
            var store = new WallpaperSetStore(temp.FullName);
            store.Load();
            Guid setA = store.CreateFolder(null, "SetA");
            Guid setB = store.CreateFolder(null, "SetB");
            Guid sub1 = store.CreateFolder(setA, "Sub1");
            Guid sub2 = store.CreateFolder(setA, "Sub2");
            Guid nested = store.CreateFolder(sub1, "Nested");
            store.CreateFolder(sub2, "Nested"); // Intentional name collision test.

            var w1 = new WallpaperSetItem("workshop:1", "One");
            var w2 = new WallpaperSetItem("workshop:2", "Two");
            var w3 = new WallpaperSetItem("workshop:3", "Three");
            store.AddWallpapers(setA, [w1, w2, w3]);
            store.AddWallpapers(setB, [w2]); // Already present in target set for dedup.

            // Batch move wallpapers across two manual root sets with dedup in one write.
            int movedAcross = store.MoveWallpapers(setA, setB, [w1.Key, w2.Key]);
            check(movedAcross == 2
                && store.Get(setA).Wallpapers.Select(static x => x.Key).SequenceEqual([w3.Key])
                && store.Get(setB).Wallpapers.Select(static x => x.Key).ToHashSet().SetEquals([w1.Key, w2.Key]),
                "MoveWallpapers moves multiple items across manual sets atomically with deduplication");

            // Batch remove multiple wallpapers in one write.
            store.AddWallpapers(setA, [w1]);
            int removed = store.RemoveWallpapers(setA, [w1.Key, w3.Key, "workshop:missing"]);
            check(removed == 2 && store.Get(setA).Wallpapers.Length == 0,
                "RemoveWallpapers removes multiple references atomically and ignores missing keys");

            // Combined MoveItemsAndFolders deduplicates colliding child folder names.
            store.AddWallpapers(setA, [w1]);
            int combinedMoved = store.MoveItemsAndFolders(setA, sub2, [nested], [w1.Key]);
            check(combinedMoved == 2
                && store.Get(nested).ParentId == sub2
                && store.Get(nested).Name == "Nested (2)"
                && store.Get(sub2).Wallpapers.Any(static x => x.Key == "workshop:1")
                && store.Get(setA).Wallpapers.Length == 0,
                "MoveItemsAndFolders moves folders and wallpapers together while deduplicating folder names");

            // Illegal cross-set folder move throws without partial mutation.
            store.AddWallpapers(setA, [w3]);
            bool rejected = false;
            try { store.MoveItemsAndFolders(setA, setB, [sub1], [w3.Key]); }
            catch (InvalidOperationException) { rejected = true; }
            check(rejected
                && store.Get(sub1).ParentId == setA
                && store.Get(setA).Wallpapers.Any(static x => x.Key == "workshop:3"),
                "MoveItemsAndFolders rejects invalid cross-set folder moves without partial writes");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void RunSourceLinkageGuards(Action<bool, string> check)
    {
        string appDir = NativeImageStreamGuardChecks.FindProductionSourceRoot();
        string wpConfig = File.ReadAllText(Path.Combine(appDir, "Views", "MainPage.WallpaperConfig.cs"));
        string naming = File.ReadAllText(Path.Combine(appDir, "Views", "MainPage.Naming.cs"));
        string batchActions = File.ReadAllText(Path.Combine(appDir, "Views", "MainPage.BatchActions.cs"));
        string batchToolbar = File.ReadAllText(Path.Combine(appDir, "Views", "MainPage.BatchToolbar.cs"));

        check(wpConfig.Contains("ResolveSelectedBatchWallpapers()", StringComparison.Ordinal)
            && !wpConfig.Contains("SelectedGalleryWallpapers()", StringComparison.Ordinal)
            && naming.Contains("ResolveSelectedBatchWallpapers()", StringComparison.Ordinal)
            && !naming.Contains("SelectedGalleryWallpapers()", StringComparison.Ordinal),
            "WallpaperConfig and Naming read expanded folder selection via ResolveSelectedBatchWallpapers()");

        check(!batchActions.Contains("清理主题缓存…", StringComparison.Ordinal)
            && batchToolbar.Contains("清理主题缓存…", StringComparison.Ordinal)
            && batchToolbar.Contains("ShouldShowResetAutoCover", StringComparison.Ordinal),
            "Clear theme cache lives exclusively in More overflow menu alongside conditional reset auto cover");
    }
}
