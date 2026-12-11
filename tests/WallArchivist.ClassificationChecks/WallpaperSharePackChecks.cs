using WallArchivist.Classification;
using WallArchivist.Services;

internal static class WallpaperSharePackChecks
{
    public static void Run(Action<bool, string> check)
    {
        var senderRules = ClassificationRules.Parse("""
        {
          "version": 1,
          "works": [
            {
              "id": "wuthering-waves",
              "name": "鸣潮",
              "aliases": ["WuWa"],
              "characters": [
                { "id": "jinhsi", "name": "今汐", "aliases": ["Jinhsi"] }
              ]
            },
            {
              "id": "azur-lane",
              "name": "碧蓝航线",
              "aliases": ["Azur Lane"],
              "characters": [
                { "id": "new-jersey", "name": "新泽西", "aliases": ["New Jersey"] }
              ]
            },
            {
              "id": "unused-work",
              "name": "未导出的作品",
              "aliases": ["Unused"]
            }
          ],
          "scenery": [
            { "id": "night", "name": "夜景", "aliases": ["Night"] }
          ]
        }
        """);

        var wp1 = new WallpaperInfo
        {
            WorkshopId = "3100000001",
            Title = "WuWa Jinhsi Night",
            DisplayNameOverride = "鸣潮 今汐 · 夜景精修",
            ProjectJsonPath = @"X:\workshop\3100000001\project.json",
            WallpaperType = "scene",
            ProjectRating = WallpaperContentRating.Everyone,
            CachedDiskBytes = 50_000_000
        };
        var wp2 = new WallpaperInfo
        {
            WorkshopId = "3100000002",
            Title = "Azur Lane New Jersey 4K",
            ProjectJsonPath = @"X:\workshop\3100000002\project.json",
            WallpaperType = "video",
            ProjectRating = WallpaperContentRating.Everyone,
            CachedDiskBytes = 120_000_000
        };
        var wp3R18 = new WallpaperInfo
        {
            WorkshopId = "3100000003",
            Title = "Azur Lane R18 Private",
            ProjectJsonPath = @"X:\workshop\3100000003\project.json",
            WallpaperType = "video",
            ProjectRating = WallpaperContentRating.Mature,
            CachedDiskBytes = 200_000_000
        };

        var senderInputs = new[]
        {
            new ClassificationInput(wp1.ProjectJsonPath!, wp1.WorkshopId, wp1.Title!, null, wp1.WallpaperType, [], [], null, null),
            new ClassificationInput(wp2.ProjectJsonPath!, wp2.WorkshopId, wp2.Title!, null, wp2.WallpaperType, [], [], null, null),
            new ClassificationInput(wp3R18.ProjectJsonPath!, wp3R18.WorkshopId, wp3R18.Title!, null, wp3R18.WallpaperType, [], [], null, null)
        };
        var senderIndex = new ClassificationIndex(senderInputs, senderRules);

        // Simulate sender manual override on wp2: removed false automatic azur-lane match, added manual-only custom tag & manual-only work
        var manualWork = new ClassificationTag(new(FacetKind.Work, "手工作品"), "手工原创", "手动添加");
        var manualCustom = new ClassificationTag(new(FacetKind.Custom, "办公低亮度"), "办公低亮度", "手动添加");
        var wp2Auto = senderIndex.GetAutomaticTags(wp2.ProjectJsonPath!).ToArray();
        var wp2Manual = WallpaperTagOverrides.FromSelection(wp2Auto, null, [manualWork, manualCustom]);
        senderIndex.ApplyTagOverrides(wp2.ProjectJsonPath!, wp2Manual);

        // Export ONLY Everyone (G) wallpapers (wp3R18 excluded) with a WallpaperSet tree containing all 3
        var rawSet = new WallpaperSetImport("好友精选", [
            new("workshop:3100000001", wp1.Title!),
            new("workshop:3100000003", wp3R18.Title!)
        ], [
            new("子夹", [new("workshop:3100000002", wp2.Title!)], [])
        ]);

        var pack = WallpaperSharePack.Create(
            "大众级精选",
            "无 R-18 办公壁纸",
            [wp1, wp2],
            senderRules,
            senderIndex,
            w => w.CachedDiskBytes,
            includeRules: true,
            includeCustomNames: true,
            wallpaperSetTree: rawSet);

        string json = pack.ToJson();
        check(WallpaperSharePack.LooksLikeSharePack(json), "LooksLikeSharePack detects serialized share pack");
        var parsed = WallpaperSharePack.Parse("```json\n" + json + "\n```");

        check(parsed.Items.Length == 2
            && parsed.Items.All(i => i.WorkshopId != "3100000003")
            && parsed.Rules!.Works!.All(w => w.Id != "unused-work"),
            "Share pack omits excluded R-18 items and prunes unreferenced works");
        check(parsed.WallpaperSet is not null
            && parsed.WallpaperSet.Wallpapers.All(w => w.Key != "workshop:3100000003")
            && parsed.WallpaperSet.Children.Single().Wallpapers.Single().Key == "workshop:3100000002",
            "Share pack prunes excluded wallpapers out of embedded WallpaperSet hierarchy");

        var item2 = parsed.Items.Single(i => i.WorkshopId == "3100000002");
        check(item2.ReplaceTitleMatches == true
            && item2.CustomTags!.Contains("办公低亮度")
            && item2.WorkIds is { Length: 1 },
            "Share pack preserves manual tag override removal (ReplaceTitleMatches) and manual-only work/custom tags");

        // Recipient selective import: recipient already has an unrelated work rule ("genshin")
        var recipientBase = ClassificationRules.Parse("""
        {
          "version": 1,
          "works": [
            { "id": "genshin", "name": "原神", "aliases": ["Genshin"] }
          ]
        }
        """);

        var groups = parsed.SummarizeWorkGroups(new HashSet<ulong> { 3100000001UL }, WallpaperRatingFilter.All);
        check(groups.Length == 2
            && groups.Single(g => g.WorkId == "wuthering-waves").InstalledCount == 1,
            "SummarizeWorkGroups computes per-work counts and installed counts");

        // Import both items into recipient's rules via MergeWithPatch
        var selectedIds = new HashSet<ulong> { 3100000001UL, 3100000002UL };
        string? patchJson = parsed.BuildRulesPatchJsonForSelection(selectedIds);
        check(!string.IsNullOrEmpty(patchJson), "BuildRulesPatchJsonForSelection produces valid delta JSON");

        var (recipientMerged, _) = recipientBase.MergeWithPatch(patchJson!);
        check(recipientMerged.Works!.Any(w => w.Id == "genshin")
            && recipientMerged.Works!.Any(w => w.Id == "wuthering-waves"),
            "Share pack merge preserves recipient's existing rules while adding shared works");

        var recipientIndex = new ClassificationIndex(senderInputs.Take(2), recipientMerged);
        var replicatedWp1Tags = recipientIndex.GetTags(wp1.ProjectJsonPath!).ToArray();
        var replicatedWp2Tags = recipientIndex.GetTags(wp2.ProjectJsonPath!).ToArray();
        check(replicatedWp1Tags.Any(t => t.Key == new FacetKey(FacetKind.Work, "wuthering-waves"))
            && replicatedWp1Tags.Any(t => t.Key == new FacetKey(FacetKind.Character, "wuthering-waves/jinhsi"))
            && replicatedWp1Tags.Any(t => t.Key == new FacetKey(FacetKind.Scenery, "night")),
            "Recipient replicates Work, Character, and Scenery classifications for wp1");
        check(replicatedWp2Tags.All(t => t.Key != new FacetKey(FacetKind.Work, "azur-lane"))
            && replicatedWp2Tags.Any(t => t.Key.Kind == FacetKind.Custom && t.Name == "办公低亮度")
            && replicatedWp2Tags.Any(t => t.Key.Kind == FacetKind.Work && t.Name == "手工原创"),
            "Recipient replicates sender's manual override removal and manual-only tags for wp2 without false title match");

        // Test WallpaperSetStore.ImportRootSet name deduplication
        string tmpDir = Path.Combine(Path.GetTempPath(), "wallarchivist-share-set-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmpDir);
            var store = new WallpaperSetStore(tmpDir);
            var tree = parsed.BuildWallpaperSetForSelection(selectedIds, "大众级精选");
            check(tree is not null, "BuildWallpaperSetForSelection builds pruned tree");
            var first = store.ImportRootSet(tree!);
            var second = store.ImportRootSet(tree!);
            check(first.Name == "大众级精选" && second.Name == "大众级精选 (2)",
                "WallpaperSetStore.ImportRootSet creates root set and deduplicates duplicate names");
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }

        string txtList = parsed.BuildReadableLinkListText();
        check(txtList.Contains("https://steamcommunity.com/sharedfiles/filedetails/?id=3100000001", StringComparison.Ordinal)
            && txtList.Contains("鸣潮", StringComparison.Ordinal),
            "BuildReadableLinkListText formats readable Workshop links grouped by work");
    }
}
