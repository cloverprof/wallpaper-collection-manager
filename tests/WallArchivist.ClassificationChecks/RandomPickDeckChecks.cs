using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class RandomPickDeckChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckBatchSizesAndNormalization(check);
        CheckSmallPoolsAndDeduplication(check);
        CheckPinPreservationAndNoDuplicates(check);
        CheckBatchShrinkWithPins(check);
        CheckAntiRepeatRingAndWraparound(check);
        CheckUnplayedFirstWeightingBias(check);
        CheckUsageHistoryStorePersistenceAndSafety(check);
        CheckQuickPk8And4BracketProgression(check);
        CheckQuickPkSmallPoolsAndSkipReset(check);
        CheckCustomPoolBuilderFiltering(check);
        CheckPruneSlotsOutsidePool(check);
        CheckQuickPkPoolConsistencyAndClear(check);
    }

    private static List<WallpaperInfo> MakePool(int count, string prefix = "C:\\Workshop\\Item")
    {
        var list = new List<WallpaperInfo>(count);
        for (int i = 0; i < count; i++)
        {
            list.Add(new WallpaperInfo
            {
                Title = $"Wallpaper {i}",
                ProjectJsonPath = $"{prefix}{i}\\project.json",
                PreviewPath = $"{prefix}{i}\\preview.jpg",
                WallpaperType = i % 3 == 0 ? "video" : i % 3 == 1 ? "scene" : "web"
            });
        }
        return list;
    }

    private static Func<double> SeededRng(int seed)
    {
        var rng = new Random(seed);
        return () => rng.NextDouble();
    }

    private static void CheckBatchSizesAndNormalization(Action<bool, string> check)
    {
        var pool = MakePool(50);
        var rng = SeededRng(101);

        foreach (int size in new[] { 3, 6, 9, 12 })
        {
            var service = new RandomPickDeckService();
            var slots = service.DrawInitial(pool, size, nextDouble: rng);
            check(slots.Count == size, $"Deck draw returns exact batch size {size}");
            check(slots.Select(s => s.Wallpaper.ProjectJsonPath).Distinct(StringComparer.OrdinalIgnoreCase).Count() == size,
                $"Deck draw of {size} contains zero duplicates");
            check(slots.Select(s => s.Index).SequenceEqual(Enumerable.Range(0, size)),
                $"Deck draw of {size} assigns contiguous slot indices");
        }

        check(RandomPickDeckService.NormalizeBatchSize(0) == RandomPickDeckService.DefaultBatchSize,
            "Zero batch size falls back to default 6");
        check(RandomPickDeckService.NormalizeBatchSize(5) == 5,
            "Custom batch size 5 is preserved");
        check(RandomPickDeckService.NormalizeBatchSize(24) == 24,
            "Custom batch size 24 is preserved");
        check(RandomPickDeckService.NormalizeBatchSize(999) == RandomPickDeckService.MaxBatchSize,
            "Oversized batch size clamps cleanly to MaxBatchSize");
        check(RandomPickDeckService.NormalizeBatchSize(9) == 9,
            "Supported batch size 9 is preserved");
    }

    private static void CheckSmallPoolsAndDeduplication(Action<bool, string> check)
    {
        var service = new RandomPickDeckService();
        var rng = SeededRng(202);

        foreach (int poolSize in new[] { 0, 1, 2, 5 })
        {
            var pool = MakePool(poolSize);
            var slots = service.DrawInitial(pool, batchSize: 6, nextDouble: rng);
            int expected = Math.Min(poolSize, 6);
            check(slots.Count == expected, $"Small pool of {poolSize} with batch 6 returns {expected} slots");
            check(slots.Select(s => s.Wallpaper.ProjectJsonPath).Distinct(StringComparer.OrdinalIgnoreCase).Count() == expected,
                $"Small pool of {poolSize} has zero duplicates");
        }

        // Duplicate entries (differing by slash/case) and invalid entries must be deduplicated cleanly.
        var messyPool = new List<WallpaperInfo>
        {
            new() { Title = "Dup A", ProjectJsonPath = "C:/Workshop/1/project.json" },
            new() { Title = "Dup A2", ProjectJsonPath = "c:\\workshop\\1\\project.json" },
            new() { Title = "Empty Path", ProjectJsonPath = "" },
            new() { Title = "Null Path", ProjectJsonPath = null },
            new() { Title = "Valid B", ProjectJsonPath = "C:\\Workshop\\2\\project.json" }
        };
        var deduped = service.DrawInitial(messyPool, batchSize: 6, nextDouble: rng);
        check(deduped.Count == 2, "Messy pool with duplicates and blank paths yields exactly 2 unique slots");
    }

    private static void CheckPinPreservationAndNoDuplicates(Action<bool, string> check)
    {
        var pool = MakePool(30);
        var rng = SeededRng(303);
        var service = new RandomPickDeckService();

        var initial = service.DrawInitial(pool, batchSize: 6, nextDouble: rng).ToList();
        var pinnedSlot1 = initial[1].Wallpaper.ProjectJsonPath!;
        var pinnedSlot4 = initial[4].Wallpaper.ProjectJsonPath!;

        check(service.TogglePin(1) && service.TogglePin(4), "Toggling pins on slots 1 and 4 enables them");
        check(service.PinnedCount == 2, "PinnedCount accurately reports 2 pinned cards");

        var afterReroll = service.RerollUnpinned(pool, batchSize: 6, nextDouble: rng).ToList();
        check(afterReroll.Count == 6, "Reroll preserves batch size 6");
        check(afterReroll[1].IsPinned && string.Equals(afterReroll[1].Wallpaper.ProjectJsonPath, pinnedSlot1, StringComparison.OrdinalIgnoreCase),
            "Pinned slot 1 stays in exact index 1 after reroll");
        check(afterReroll[4].IsPinned && string.Equals(afterReroll[4].Wallpaper.ProjectJsonPath, pinnedSlot4, StringComparison.OrdinalIgnoreCase),
            "Pinned slot 4 stays in exact index 4 after reroll");

        var initialUnpinned = new[] { 0, 2, 3, 5 }.Select(i => initial[i].Wallpaper.ProjectJsonPath!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rerolledUnpinned = new[] { 0, 2, 3, 5 }.Select(i => afterReroll[i].Wallpaper.ProjectJsonPath!).ToArray();
        check(rerolledUnpinned.All(p => !initialUnpinned.Contains(p)),
            "Reroll replaces all unpinned slots with fresh wallpapers when pool is ample");
        check(afterReroll.Select(s => s.Wallpaper.ProjectJsonPath).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 6,
            "Rerolled batch with pins contains zero duplicates");

        check(!service.TogglePin(1) && service.PinnedCount == 1, "Toggling slot 1 again unpins it");
    }

    private static void CheckBatchShrinkWithPins(Action<bool, string> check)
    {
        var pool = MakePool(20);
        var rng = SeededRng(404);
        var service = new RandomPickDeckService();

        var initial = service.DrawInitial(pool, batchSize: 9, nextDouble: rng).ToList();
        var pinnedPath = initial[8].Wallpaper.ProjectJsonPath!;
        service.SetPinned(8, true);

        var shrunk = service.RerollUnpinned(pool, batchSize: 3, nextDouble: rng).ToList();
        check(shrunk.Count == 3, "Shrinking batch from 9 to 3 returns 3 slots");
        check(shrunk.Any(s => s.IsPinned && string.Equals(s.Wallpaper.ProjectJsonPath, pinnedPath, StringComparison.OrdinalIgnoreCase)),
            "Shrinking batch compacts overflow pinned card into remaining slots instead of losing it");
        check(shrunk.Select(s => s.Wallpaper.ProjectJsonPath).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 3,
            "Shrunk batch with compacted pin has zero duplicates");
    }

    private static void CheckAntiRepeatRingAndWraparound(Action<bool, string> check)
    {
        var pool = MakePool(12);
        var rng = SeededRng(505);
        var service = new RandomPickDeckService(historyCapacity: 64);

        var draw1 = service.DrawInitial(pool, batchSize: 6, nextDouble: rng)
            .Select(s => s.Wallpaper.ProjectJsonPath!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var draw2 = service.RerollUnpinned(pool, batchSize: 6, nextDouble: rng)
            .Select(s => s.Wallpaper.ProjectJsonPath!).ToHashSet(StringComparer.OrdinalIgnoreCase);

        check(draw1.Count == 6 && draw2.Count == 6 && !draw1.Overlaps(draw2),
            "First two draws of 6 from a 12-item pool cover all 12 items with zero overlap");

        // Third draw exhausts the ring and must wrap around cleanly without duplicates or recycling draw2.
        var draw3 = service.RerollUnpinned(pool, batchSize: 6, nextDouble: rng)
            .Select(s => s.Wallpaper.ProjectJsonPath!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        check(draw3.Count == 6 && !draw3.Overlaps(draw2),
            "Third draw after ring exhaustion wraps around without repeating immediately preceding batch");

        // Tighter ring exhaustion: pool of 8, batch of 6 (only 2 fresh + 4 wrapped).
        var smallPool = MakePool(8);
        var smallService = new RandomPickDeckService(historyCapacity: 64);
        var s1 = smallService.DrawInitial(smallPool, batchSize: 6, nextDouble: rng)
            .Select(s => s.Wallpaper.ProjectJsonPath!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var s2 = smallService.RerollUnpinned(smallPool, batchSize: 6, nextDouble: rng)
            .Select(s => s.Wallpaper.ProjectJsonPath!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var union = new HashSet<string>(s1, StringComparer.OrdinalIgnoreCase);
        union.UnionWith(s2);
        check(s2.Count == 6 && union.Count == 8,
            "Partial ring exhaustion (pool 8, batch 6) guarantees all unseen items are drawn first with no duplicates");
    }

    private static void CheckUnplayedFirstWeightingBias(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-deck-bias-");
        try
        {
            var store = new WallpaperUsageHistoryStore(tempDir.FullName);
            var now = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
            var pool = MakePool(20);

            // Mark first 10 as recently/heavily played, leave last 10 never played.
            for (int i = 0; i < 10; i++)
            {
                for (int c = 0; c < 5; c++)
                    store.RecordApplied(pool[i].ProjectJsonPath, now.AddHours(-2), persist: false);
            }
            store.Save();

            var service = new RandomPickDeckService(store, historyCapacity: 0);
            double unplayedWeight = service.ComputeWeight(pool[15], unplayedFirst: true, now);
            double recentWeight = service.ComputeWeight(pool[0], unplayedFirst: true, now);
            check(unplayedWeight > recentWeight * 20,
                $"Unplayed wallpaper weight ({unplayedWeight:F2}) vastly exceeds recently heavily-used weight ({recentWeight:F2})");
            check(service.ComputeWeight(pool[15], unplayedFirst: false, now) == 1.0
                  && service.ComputeWeight(pool[0], unplayedFirst: false, now) == 1.0,
                "Uniform weighting applies when Unplayed First is disabled");

            var rng = SeededRng(606);
            int unplayedPicked = 0;
            int totalPicked = 0;
            for (int trial = 0; trial < 200; trial++)
            {
                var batch = service.DrawInitial(pool, batchSize: 3, unplayedFirst: true, nextDouble: rng, now: now);
                foreach (var slot in batch)
                {
                    totalPicked++;
                    if (service.IsNeverApplied(slot.Wallpaper)) unplayedPicked++;
                }
            }
            double ratio = unplayedPicked / (double)totalPicked;
            check(ratio >= 0.85,
                $"Unplayed First mode strongly biases selection toward unplayed wallpapers (ratio={ratio:P1})");
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private static void CheckUsageHistoryStorePersistenceAndSafety(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-deck-store-");
        try
        {
            var store = new WallpaperUsageHistoryStore(tempDir.FullName);
            var t1 = new DateTimeOffset(2026, 11, 1, 8, 30, 0, TimeSpan.Zero);
            var t2 = t1.AddDays(5);

            store.RecordApplied("C:/Workshop/42/project.json", t1);
            store.RecordApplied("c:\\workshop\\42\\project.json", t2);

            var reloaded = new WallpaperUsageHistoryStore(tempDir.FullName);
            check(reloaded.Count == 1, "Normalized keys coalesce case and slash variants into one record");
            check(reloaded.GetApplyCount("C:\\Workshop\\42\\project.json") == 2, "Apply count persists across reloads");
            check(reloaded.GetLastAppliedUnixMs("C:\\Workshop\\42\\project.json") == t2.ToUnixTimeMilliseconds(),
                "Latest apply timestamp persists across reloads");

            // Corrupt file degrades gracefully instead of throwing.
            File.WriteAllText(store.FilePath, "{ not valid json !!!");
            var corruptStore = new WallpaperUsageHistoryStore(tempDir.FullName);
            check(corruptStore.Count == 0 && corruptStore.GetApplyCount("C:\\Workshop\\42\\project.json") == 0,
                "Corrupt history JSON degrades gracefully to empty store");
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private static void CheckQuickPk8And4BracketProgression(Action<bool, string> check)
    {
        var rng = SeededRng(707);

        // 8-card bracket -> 4 QF + 2 SF + 1 Final = 7 matches
        var pool8 = MakePool(16);
        var pk8 = new QuickPkSession(new RandomPickDeckService());
        pk8.Start(pool8, nextDouble: rng);
        check(pk8.BracketSize == 8 && pk8.TotalMatchesInBracket == 7 && pk8.RoundMatchCount == 4,
            "8-card PK bracket initializes with 4 quarterfinal matches");

        int picks = 0;
        var seenPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (!pk8.IsComplete)
        {
            check(pk8.CurrentLeft is not null && pk8.CurrentRight is not null,
                $"PK8 match {picks + 1} has valid left and right contenders");
            check(!string.Equals(pk8.CurrentLeft!.ProjectJsonPath, pk8.CurrentRight!.ProjectJsonPath, StringComparison.OrdinalIgnoreCase),
                $"PK8 match {picks + 1} pits two distinct wallpapers");
            if (picks == 0) check(pk8.RoundMatchIndex == 1 && pk8.RoundMatchCount == 4, "PK8 starts at round 1/4");
            if (picks == 4) check(pk8.RoundMatchCount == 2 && pk8.RoundMatchIndex == 1, "PK8 advances to semifinals 1/2");
            if (picks == 6) check(pk8.RoundMatchCount == 1 && pk8.RoundMatchIndex == 1, "PK8 advances to final 1/1");

            seenPairs.Add($"{pk8.CurrentLeft.ProjectJsonPath}|{pk8.CurrentRight.ProjectJsonPath}");
            bool chose = picks % 2 == 0 ? pk8.ChooseLeft() : pk8.ChooseRight();
            check(chose, $"PK8 match {picks + 1} advances cleanly");
            picks++;
        }

        check(picks == 7 && seenPairs.Count == 7 && pk8.TotalMatchesPlayed == 7 && pk8.Winner is not null && pk8.RunnerUp is not null,
            "8-card PK bracket crowns champion and runner-up in exactly 7 unique matchups");
        check(!string.Equals(pk8.Winner!.ProjectJsonPath, pk8.RunnerUp!.ProjectJsonPath, StringComparison.OrdinalIgnoreCase),
            "Champion and runner-up are distinct wallpapers");

        // 4-card bracket when pool size is 6 (< 8)
        var pool6 = MakePool(6);
        var pk4 = new QuickPkSession(new RandomPickDeckService());
        pk4.Start(pool6, nextDouble: rng);
        check(pk4.BracketSize == 4 && pk4.TotalMatchesInBracket == 3 && pk4.RoundMatchCount == 2,
            "Pool of 6 creates a crisp 4-card PK bracket (3 matches)");

        int picks4 = 0;
        while (!pk4.IsComplete)
        {
            pk4.ChooseLeft();
            picks4++;
        }
        check(picks4 == 3 && pk4.Winner is not null && pk4.RunnerUp is not null,
            "4-card PK bracket crowns champion and runner-up in exactly 3 picks");
    }

    private static void CheckQuickPkSmallPoolsAndSkipReset(Action<bool, string> check)
    {
        var rng = SeededRng(808);

        // Pool of 0
        var pk0 = new QuickPkSession();
        pk0.Start(MakePool(0), nextDouble: rng);
        check(pk0.IsEmpty && pk0.BracketSize == 0 && !pk0.ChooseLeft(),
            "Empty pool produces empty PK session safely");

        // Pool of 1 -> immediate champion
        var pk1 = new QuickPkSession();
        pk1.Start(MakePool(1), nextDouble: rng);
        check(pk1.BracketSize == 1 && pk1.IsComplete && pk1.Winner is not null,
            "Single-wallpaper pool crowns immediate winner");

        // Pool of 2 -> 1 match final
        var pk2 = new QuickPkSession();
        pk2.Start(MakePool(2), nextDouble: rng);
        check(pk2.BracketSize == 2 && pk2.RoundMatchCount == 1 && pk2.ChooseRight() && pk2.IsComplete,
            "Two-wallpaper pool plays single final match to completion");

        // SkipMatch swaps active pair with fresh contenders from larger pool
        var largePool = MakePool(20);
        var pkSkip = new QuickPkSession(new RandomPickDeckService());
        pkSkip.Start(largePool, nextDouble: rng);
        string oldLeft = pkSkip.CurrentLeft!.ProjectJsonPath!;
        string oldRight = pkSkip.CurrentRight!.ProjectJsonPath!;
        check(pkSkip.SkipMatch(largePool, nextDouble: rng), "SkipMatch succeeds when spare contenders exist");
        check(!string.Equals(pkSkip.CurrentLeft!.ProjectJsonPath, oldLeft, StringComparison.OrdinalIgnoreCase)
              && !string.Equals(pkSkip.CurrentRight!.ProjectJsonPath, oldRight, StringComparison.OrdinalIgnoreCase),
            "SkipMatch replaces both contenders with fresh candidates");

        // SkipMatch returns false gracefully when pool has no spare wallpapers beyond the bracket
        var exactPool = MakePool(8);
        var pkExact = new QuickPkSession(new RandomPickDeckService());
        pkExact.Start(exactPool, nextDouble: rng);
        check(!pkExact.SkipMatch(exactPool, nextDouble: rng),
            "SkipMatch returns false cleanly when no spare wallpapers remain");

        // Reset starts a fresh incomplete bracket
        while (!pkExact.IsComplete) pkExact.ChooseLeft();
        pkExact.Reset(exactPool, nextDouble: rng);
        check(!pkExact.IsComplete && pkExact.TotalMatchesPlayed == 0 && pkExact.BracketSize == 8,
            "Reset restarts PK bracket cleanly at match 1");
    }

    private static void CheckCustomPoolBuilderFiltering(Action<bool, string> check)
    {
        const string rulesJson = """
        {
          "version": 1,
          "works": [
            { "id": "waves", "name": "鸣潮", "aliases": ["WuWa"], "characters": [
              { "id": "phrolova", "name": "弗洛洛", "aliases": ["Phrolova"] },
              { "id": "shore", "name": "守岸人", "aliases": ["Shorekeeper"] }
            ] },
            { "id": "pgr", "name": "战双帕弥什", "aliases": ["PGR"], "characters": [
              { "id": "lucia", "name": "露西亚", "aliases": ["Lucia"] }
            ] },
            { "id": "genshin", "name": "原神", "aliases": ["Genshin"], "characters": [
              { "id": "hutao", "name": "胡桃", "aliases": ["Hu Tao"] }
            ] }
          ],
          "scenery": []
        }
        """;
        var rules = ClassificationRules.Parse(rulesJson);

        var w1 = new WallpaperInfo { Title = "WuWa Phrolova Blue", WorkshopId = "101", ProjectJsonPath = "C:\\W\\101\\project.json", Groups = ["Favorites"] };
        var w2 = new WallpaperInfo { Title = "WuWa Shorekeeper Bright", WorkshopId = "102", ProjectJsonPath = "C:\\W\\102\\project.json", Groups = ["Chill"] };
        var w3 = new WallpaperInfo { Title = "PGR Lucia Epic", WorkshopId = "103", ProjectJsonPath = "C:\\W\\103\\project.json", Groups = ["Favorites"] };
        var w4 = new WallpaperInfo { Title = "Genshin Hu Tao Night", WorkshopId = "104", ProjectJsonPath = "C:\\W\\104\\project.json", Groups = ["Cozy"] };
        var w5 = new WallpaperInfo { Title = "Unscanned Original", WorkshopId = "105", ProjectJsonPath = "C:\\W\\105\\project.json" };
        var library = new List<WallpaperInfo> { w1, w2, w3, w4, w5 };
        var mainFiltered = new List<WallpaperInfo> { w4 };

        var inputs = library.Select(w => new ClassificationInput(
            Key: w.ProjectJsonPath!,
            WorkshopId: w.WorkshopId,
            Title: w.Title ?? "",
            Alias: null,
            Type: "Scene",
            WorkshopTags: [],
            Preferences: [],
            AuthorId: "author-1",
            AuthorName: "Author")).ToArray();
        var index = new ClassificationIndex(inputs, rules);

        var visualStyles = new Dictionary<string, VisualStyleEntry>(StringComparer.OrdinalIgnoreCase)
        {
            ["workshop:101"] = new() { ColorTones = ["blue"], Brightness = "dark", Complexity = "intricate", StyleScales = ["grand-epic"], HasSemantic = true },
            ["workshop:102"] = new() { ColorTones = ["cyan"], Brightness = "bright", Complexity = "minimal", StyleScales = ["anime-fresh"], HasSemantic = true },
            ["workshop:103"] = new() { ColorTones = ["blue"], Brightness = "dark", Complexity = "intricate", StyleScales = ["grand-epic"], HasSemantic = true },
            ["workshop:104"] = new() { ColorTones = ["red"], Brightness = "dark", Complexity = "moderate", StyleScales = [], HasSemantic = true }
        };

        var sets = new List<(string Id, string Name, HashSet<string> MemberKeys)>
        {
            ("set-a", "精选A", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "workshop:101", "workshop:104" }),
            ("set-b", "精选B", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "workshop:102" })
        };
        var setMap = sets.ToDictionary(s => s.Id, s => s.MemberKeys, StringComparer.OrdinalIgnoreCase);

        // Catalog counts
        var catalog = RandomPickDeckPoolFilter.BuildCatalog(library, index, visualStyles, sets);
        check(catalog.HasVisualStyleData && catalog.VisualStyleIndexedCount == 4,
            "Pool catalog detects 4 visually indexed wallpapers");
        check(catalog.Works.First(w => w.Id == "waves").Count == 2 && catalog.Works.First(w => w.Id == "pgr").Count == 1,
            "Pool catalog computes accurate work counts");
        check(catalog.Styles.First(s => s.Id == VisualStyleTaxonomy.UnclassifiedId).Count == 1,
            "Pool catalog maps empty StyleScales to unclassified count");
        check(catalog.Sets.First(s => s.Id == "set-a").Count == 2 && catalog.Sets.First(s => s.Id == "set-b").Count == 1,
            "Pool catalog computes accurate wallpaper set member counts");

        // Base modes
        var filter = new RandomPickDeckPoolFilter { BaseMode = DeckPoolBaseMode.CurrentMainFilter };
        check(filter.Evaluate(mainFiltered, library, index, visualStyles, setMap).Count == 1,
            "CurrentMainFilter mode returns exact main filter snapshot");

        filter.BaseMode = DeckPoolBaseMode.EntireLibrary;
        check(filter.Evaluate(mainFiltered, library, index, visualStyles, setMap).Count == 5,
            "EntireLibrary mode returns entire deduplicated library");

        filter.BaseMode = DeckPoolBaseMode.CustomPool;
        check(filter.Evaluate(mainFiltered, library, index, visualStyles, setMap).Count == 5,
            "Empty CustomPool falls back cleanly to entire library");

        // Multi-work OR
        filter.SelectedWorks.Add("waves");
        filter.SelectedWorks.Add("pgr");
        var workOr = filter.Evaluate(mainFiltered, library, index, visualStyles, setMap);
        check(workOr.Count == 3 && !workOr.Contains(w4) && !workOr.Contains(w5),
            "Multi-work selection unions (OR) wallpapers from WuWa and PGR");

        // Work + Style AND (default cross-dimension intersection)
        filter.SelectedStyles.Add("grand-epic");
        var workAndStyle = filter.Evaluate(mainFiltered, library, index, visualStyles, setMap);
        check(workAndStyle.Count == 2 && workAndStyle.Contains(w1) && workAndStyle.Contains(w3),
            "Cross-dimension AND combines (WuWa OR PGR) AND grand-epic cleanly");

        // Tone + Brightness + Style combination
        filter.ClearSelections();
        filter.SelectedTones.Add("blue");
        filter.SelectedBrightness.Add("dark");
        filter.SelectedStyles.Add("grand-epic");
        var vibeCombo = filter.Evaluate(mainFiltered, library, index, visualStyles, setMap);
        check(vibeCombo.Count == 2 && vibeCombo.Contains(w1) && vibeCombo.Contains(w3),
            "Tone + Brightness + Style combination isolates blue dark grand-epic wallpapers");

        // Multi-set OR
        filter.ClearSelections();
        filter.SelectedSets.Add("set-a");
        filter.SelectedSets.Add("set-b");
        var setOr = filter.Evaluate(mainFiltered, library, index, visualStyles, setMap);
        check(setOr.Count == 3 && setOr.Contains(w1) && setOr.Contains(w2) && setOr.Contains(w4),
            "Multi-set selection unions wallpapers across selected sets");

        // Union-All mode (OR across dimensions)
        filter.ClearSelections();
        filter.UnionAllDimensions = true;
        filter.SelectedCharacters.Add("genshin/hutao");
        filter.SelectedGroups.Add("Chill");
        var unionAll = filter.Evaluate(mainFiltered, library, index, visualStyles, setMap);
        check(unionAll.Count == 2 && unionAll.Contains(w2) && unionAll.Contains(w4),
            "UnionAllDimensions mode matches wallpapers hitting ANY selected dimension");

        // Empty StyleScales matches unclassified style chip
        filter.ClearSelections();
        filter.UnionAllDimensions = false;
        filter.SelectedStyles.Add(VisualStyleTaxonomy.UnclassifiedId);
        var unclassifiedStyle = filter.Evaluate(mainFiltered, library, index, visualStyles, setMap);
        check(unclassifiedStyle.Count == 1 && unclassifiedStyle.Contains(w4),
            "Unclassified style filter matches scanned wallpapers with empty StyleScales");

        // Visual-unscanned catalog safety
        var emptyVisualCatalog = RandomPickDeckPoolFilter.BuildCatalog(library, index, visualStyles: null, wallpaperSets: null);
        check(!emptyVisualCatalog.HasVisualStyleData && emptyVisualCatalog.VisualStyleIndexedCount == 0
              && emptyVisualCatalog.Styles.Count == VisualStyleTaxonomy.StyleScales.Length,
            "Catalog without visual style index reports HasVisualStyleData=false while preserving full style taxonomy");
    }

    private static void CheckPruneSlotsOutsidePool(Action<bool, string> check)
    {
        var poolA = MakePool(6, "C:\\Pool\\A");
        var service = new RandomPickDeckService();
        service.DrawInitial(poolA, batchSize: 6, nextDouble: SeededRng(909));
        var keptPin = service.Slots[0].Wallpaper;
        var droppedPin = service.Slots[1].Wallpaper;
        service.SetPinned(0, true);
        service.SetPinned(1, true);

        // New pool keeps keptPin, drops droppedPin, adds fresh items
        var poolB = new List<WallpaperInfo> { keptPin };
        poolB.AddRange(MakePool(5, "C:\\Pool\\B"));

        int pruned = service.PruneSlotsOutsidePool(poolB);
        check(pruned == 1, "PruneSlotsOutsidePool reports 1 removed pinned card");
        var after = service.RerollUnpinned(poolB, batchSize: 6, nextDouble: SeededRng(910));
        check(after.Count == 6
              && after.Any(s => s.IsPinned && s.Wallpaper.ProjectJsonPath == keptPin.ProjectJsonPath)
              && after.All(s => s.Wallpaper.ProjectJsonPath != droppedPin.ProjectJsonPath),
            "Rerolling after pool switch keeps matching pinned card and excludes dropped card");
    }

    private static void CheckQuickPkPoolConsistencyAndClear(Action<bool, string> check)
    {
        var poolA = MakePool(8, "C:\\Pool\\PkA");
        var poolB = MakePool(8, "C:\\Pool\\PkB");
        var pk = new QuickPkSession(new RandomPickDeckService());

        check(!pk.IsConsistentWithPool(poolA), "Empty PK session is not consistent with a pool");
        pk.Start(poolA, nextDouble: SeededRng(911));
        check(pk.IsConsistentWithPool(poolA), "Active PK bracket is consistent with its source pool");
        check(!pk.IsConsistentWithPool(poolB), "P1-23: Active PK bracket detects stale contenders when pool changes");

        pk.Clear();
        check(pk.IsEmpty && pk.BracketSize == 0 && pk.CurrentLeft is null && pk.Winner is null,
            "P1-23: QuickPkSession.Clear resets bracket cleanly on empty pool");
    }
}
