using System.Globalization;
using System.Text;
using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class TopicWorkToggleChecks
{
    private static readonly StringComparer ZhNameComparer =
        StringComparer.Create(CultureInfo.GetCultureInfo("zh-CN"), ignoreCase: true);

    public static void Run(Action<bool, string> check)
    {
        var repoRoot = LocateRepoRoot();
        check(repoRoot is not null, "Locate repository root for topic-work toggle checks");
        if (repoRoot is null) return;

        RunTopicIdChecks(repoRoot, check);
        RunPersistenceAndBackupChecks(check);
        RunViewFilterAndTagSearchIsolationChecks(check);
        RunSortBucketOrderingChecks(check);
        RunSourceAndLocalizationGuards(repoRoot, check);
    }

    private static void RunTopicIdChecks(DirectoryInfo repoRoot, Action<bool, string> check)
    {
        check(!ClassificationDirectorySettings.IsGenericTopicWorkId(null)
            && !ClassificationDirectorySettings.IsGenericTopicWorkId("")
            && !ClassificationDirectorySettings.IsGenericTopicWorkId("genshin")
            && !ClassificationDirectorySettings.IsGenericTopicWorkId("my-topic-game")
            && ClassificationDirectorySettings.IsGenericTopicWorkId("topic-landscape")
            && ClassificationDirectorySettings.IsGenericTopicWorkId("TOPIC-Anime-Characters"),
            "IsGenericTopicWorkId matches topic-* prefix case-insensitively and rejects non-matching IDs");

        check(ClassificationDirectorySettings.IsGenericTopicWork(new(FacetKind.Work, "topic-landscape"))
            && !ClassificationDirectorySettings.IsGenericTopicWork(new(FacetKind.Scenery, "topic-landscape"))
            && !ClassificationDirectorySettings.IsGenericTopicWork(new(FacetKind.Character, "topic-landscape/hero"))
            && !ClassificationDirectorySettings.IsGenericTopicWork(new(FacetKind.Work, "azur-lane")),
            "IsGenericTopicWork only matches Work facet keys with topic-* IDs");

        check(ClassificationDirectorySettings.WorkFolderSortBucket(new(FacetKind.Work, "azur-lane")) == 0
            && ClassificationDirectorySettings.WorkFolderSortBucket(new(FacetKind.Scenery, "topic-landscape")) == 0
            && ClassificationDirectorySettings.WorkFolderSortBucket(new(FacetKind.Work, "topic-landscape")) == 1
            && ClassificationDirectorySettings.WorkFolderSortBucket(null) == 2,
            "WorkFolderSortBucket places specific works and non-work folders before topic-* and direct wallpapers last");

        string rulesPath = Path.Combine(repoRoot.FullName, "WallArchivist", "Assets", "ClassificationRules.json");
        var rules = ClassificationRules.Parse(ClassificationStore.ReadRuleText(rulesPath));
        var topicWorks = (rules.Works ?? [])
            .Where(w => ClassificationDirectorySettings.IsGenericTopicWorkId(w.Id))
            .Select(w => w.Id)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();
        string[] expected =
        [
            "topic-animals-objects",
            "topic-anime-characters",
            "topic-city-architecture",
            "topic-desktop-tools",
            "topic-landscape",
            "topic-real-world",
            "topic-space-scifi"
        ];
        check(topicWorks.SequenceEqual(expected, StringComparer.Ordinal),
            $"IsGenericTopicWorkId matches all 7 shipped topic-* works (found {topicWorks.Length})");
    }

    private static void RunPersistenceAndBackupChecks(Action<bool, string> check)
    {
        var defaults = new ClassificationDirectorySettings([], [], []);
        check(defaults.ShowTopicWorksInWorkView,
            "ShowTopicWorksInWorkView defaults to true");

        var legacy = JsonSerializer.Deserialize<ClassificationDirectorySettings>(
            """{"groupings":{},"hiddenFolders":[],"covers":[]}""",
            ClassificationRules.JsonOptions);
        check(legacy is not null
            && legacy.ShowTopicWorksInWorkView
            && ClassificationStore.NormalizeDirectorySettings(legacy).ShowTopicWorksInWorkView,
            "Legacy classification.directory.json without ShowTopicWorksInWorkView deserializes and normalizes to true");

        var temp = Directory.CreateTempSubdirectory("wallarchivist-topic-toggle-");
        try
        {
            var store = new ClassificationStore(temp.FullName, "unused.json");
            var disabled = defaults with { ShowTopicWorksInWorkView = false };
            store.SaveDirectorySettings(disabled);
            var reloaded = store.ReadDirectorySettings();
            check(!reloaded.ShowTopicWorksInWorkView,
                "ShowTopicWorksInWorkView = false round-trips through ClassificationStore and NormalizeDirectorySettings");

            var backupStore = new LibraryBackupStore(temp.FullName);
            var backup = backupStore.Capture("""{"version":1,"works":[],"scenery":[],"items":{}}""");
            bool backupContainsFalse = backup.Files.TryGetValue("classification.directory.json", out var dirJson)
                && dirJson.TryGetProperty("showTopicWorksInWorkView", out var prop)
                && prop.ValueKind == JsonValueKind.False;
            check(backupContainsFalse,
                "LibraryBackupStore captures showTopicWorksInWorkView in classification.directory.json");

            store.SaveDirectorySettings(defaults with { ShowTopicWorksInWorkView = true });
            check(store.ReadDirectorySettings().ShowTopicWorksInWorkView,
                "Toggling ShowTopicWorksInWorkView back to true persists cleanly");

            backupStore.Restore(backup, """{"version":1,"works":[],"scenery":[],"items":{}}""", []);
            check(!store.ReadDirectorySettings().ShowTopicWorksInWorkView,
                "Restoring backup restores showTopicWorksInWorkView = false");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void RunViewFilterAndTagSearchIsolationChecks(Action<bool, string> check)
    {
        var rules = ClassificationRules.Parse("""
        {
          "version": 1,
          "works": [
            { "id": "azur-lane", "name": "碧蓝航线" },
            { "id": "arknights", "name": "明日方舟" },
            { "id": "genshin", "name": "原神" },
            { "id": "topic-anime-characters", "name": "题材 · 动漫人物" },
            { "id": "topic-landscape", "name": "题材 · 风景" },
            { "id": "topic-space-scifi", "name": "题材 · 科幻与太空" }
          ],
          "scenery": [
            { "id": "night", "name": "夜景" }
          ],
          "items": {
            "1": { "workIds": ["azur-lane", "topic-anime-characters"], "sceneryIds": ["night"] },
            "2": { "workIds": ["azur-lane", "topic-anime-characters"] },
            "3": { "workIds": ["arknights"] },
            "4": { "workIds": ["arknights"] },
            "5": { "workIds": ["topic-landscape"], "sceneryIds": ["night"] },
            "6": { "workIds": ["topic-landscape"] },
            "8": { "workIds": ["genshin", "topic-anime-characters"] },
            "9": { "workIds": ["topic-space-scifi"] }
          }
        }
        """);

        var inputs = new[]
        {
            new ClassificationInput("wp1", "1", "One", null, "Scene", [], [], "a", null),
            new ClassificationInput("wp2", "2", "Two", null, "Scene", [], [], "a", null),
            new ClassificationInput("wp3", "3", "Three", null, "Scene", [], [], "a", null),
            new ClassificationInput("wp4", "4", "Four", null, "Scene", [], [], "a", null),
            new ClassificationInput("wp5", "5", "Five", null, "Scene", [], [], "a", null),
            new ClassificationInput("wp6", "6", "Six", null, "Scene", [], [], "a", null),
            new ClassificationInput("wp7", "7", "Seven", null, "Scene", [], [], "a", null),
            new ClassificationInput("wp8", "8", "Eight", null, "Scene", [], [], "a", null),
            new ClassificationInput("wp9", "9", "Nine", null, "Scene", [], [], "a", null)
        };
        var wallpapers = inputs.Select(i => new WallpaperInfo { ProjectJsonPath = i.Key, WorkshopId = i.WorkshopId, Title = i.Title }).ToArray();
        var index = new ClassificationIndex(inputs, rules);
        var keys = inputs.Select(i => i.Key).ToArray();
        bool IsInFolder(WallpaperInfo wp, IReadOnlySet<FacetKey> folderKeys) =>
            wp.ProjectJsonPath is { } p && index.MatchesAnyOption(p, FacetKind.Work, folderKeys);

        var rawWorkOptions = index.Options(FacetKind.Work, keys, [], limit: int.MaxValue,
            coverPriority: (_, _) => 0);

        // Enabled: topic-* folders stay visible, stably ordered after specific IP folders.
        var shownOptions = ClassificationDirectorySettings.ApplyTopicWorkView(rawWorkOptions, FacetKind.Work, showTopicWorks: true);
        var shownContents = new ClassificationFolderContents(shownOptions);
        var shownDirect = shownContents.DirectWallpapers(wallpapers, includeUngrouped: true, IsInFolder).ToArray();
        var expectedSpecificOrder = rawWorkOptions.Where(o => o.Count > 1 && !ClassificationDirectorySettings.IsGenericTopicWork(o.Key))
            .Select(o => o.Key.Id).ToArray();
        var expectedTopicOrder = rawWorkOptions.Where(o => o.Count > 1 && ClassificationDirectorySettings.IsGenericTopicWork(o.Key))
            .Select(o => o.Key.Id).ToArray();
        check(shownContents.Folders.Length == 4
            && shownContents.Folders.Take(2).Select(f => f.Key.Id).SequenceEqual(expectedSpecificOrder)
            && shownContents.Folders.Skip(2).Select(f => f.Key.Id).SequenceEqual(expectedTopicOrder)
            && shownDirect.Select(d => d.Wallpaper.ProjectJsonPath).OrderBy(x => x).SequenceEqual(["wp7", "wp8", "wp9"])
            && shownDirect.Single(d => d.Wallpaper.ProjectJsonPath == "wp8").SingleCategories is [{ Key: { Kind: FacetKind.Work, Id: "genshin" } }]
            && shownDirect.Single(d => d.Wallpaper.ProjectJsonPath == "wp9").SingleCategories is [{ Key: { Kind: FacetKind.Work, Id: "topic-space-scifi" } }],
            $"When enabled, topic-* folders remain visible and stably follow all specific IP folders (folders={string.Join(",", shownContents.Folders.Select(f => f.Key.Id))}; direct={string.Join(",", shownDirect.Select(d => d.Wallpaper.ProjectJsonPath))})");

        // Disabled: topic-* folders & singletons vanish; pure topic-* wallpapers fall to direct singles;
        // dual-tagged wallpapers stay inside their specific IP folder (or keep only the specific IP singleton tag).
        var hiddenOptions = ClassificationDirectorySettings.ApplyTopicWorkView(rawWorkOptions, FacetKind.Work, showTopicWorks: false);
        var hiddenContents = new ClassificationFolderContents(hiddenOptions);
        var hiddenDirect = hiddenContents.DirectWallpapers(wallpapers, includeUngrouped: true, IsInFolder).ToArray();
        var directPaths = hiddenDirect.Select(d => d.Wallpaper.ProjectJsonPath!).OrderBy(x => x).ToArray();
        var wp8Entry = hiddenDirect.Single(d => d.Wallpaper.ProjectJsonPath == "wp8");
        var wp5Entry = hiddenDirect.Single(d => d.Wallpaper.ProjectJsonPath == "wp5");
        var wp9Entry = hiddenDirect.Single(d => d.Wallpaper.ProjectJsonPath == "wp9");
        check(hiddenContents.Folders.Select(f => f.Key.Id).OrderBy(x => x).SequenceEqual(["arknights", "azur-lane"])
            && directPaths.SequenceEqual(["wp5", "wp6", "wp7", "wp8", "wp9"])
            && wp8Entry.SingleCategories is [{ Key: { Kind: FacetKind.Work, Id: "genshin" } }]
            && wp5Entry.SingleCategories is null
            && wp9Entry.SingleCategories is null,
            "When disabled, topic-* folders hide, pure topic-* fall to singles, and specific IP memberships stay intact");

        // Other dimensions are untouched even when ShowTopicWorksInWorkView == false.
        var fakeSceneryOptions = new[]
        {
            new FacetOption(new(FacetKind.Scenery, "topic-like"), "题材风", 3, "wp1"),
            new FacetOption(new(FacetKind.Scenery, "night"), "夜景", 2, "wp1")
        };
        var untouchedScenery = ClassificationDirectorySettings.ApplyTopicWorkView(fakeSceneryOptions, FacetKind.Scenery, showTopicWorks: false);
        check(ReferenceEquals(untouchedScenery, fakeSceneryOptions),
            "ApplyTopicWorkView leaves non-Work dimensions completely untouched");

        // Search and tags remain completely untouched.
        check(index.Matches("wp5", [], TextKey.Normalize("题材 · 风景"))
            && index.Matches("wp6", [], TextKey.Normalize("题材 · 风景"))
            && index.GetTags("wp1").Any(t => t.Key == new FacetKey(FacetKind.Work, "topic-anime-characters"))
            && index.GetTags("wp1").Any(t => t.Key == new FacetKey(FacetKind.Work, "azur-lane")),
            "Search and tags for topic-* remain unaffected by view-layer filtering");
    }

    private sealed record SortSample(FacetKey? FolderKey, string Name, int Count, long Bytes, ulong Subs, int RandomRank);

    private static void RunSortBucketOrderingChecks(Action<bool, string> check)
    {
        SortSample[] samples =
        [
            new(new(FacetKind.Work, "topic-landscape"), "题材 · 风景", 500, 9_000, 999, 10),
            new(new(FacetKind.Work, "azur-lane"), "碧蓝航线", 12, 200, 50, 40),
            new(null, "单张壁纸 A", 1, 800, 800, 5),
            new(new(FacetKind.Work, "topic-animals-objects"), "题材 · 动物与物件", 300, 5_000, 700, 30),
            new(new(FacetKind.Work, "arknights"), "明日方舟", 4, 1_500, 120, 20),
            new(new(FacetKind.Work, "genshin"), "原神", 20, 400, 300, 50)
        ];

        // Empty rules: stable bucket partition keeps relative order inside each bucket.
        var stableEmpty = samples.OrderBy(s => ClassificationDirectorySettings.WorkFolderSortBucket(s.FolderKey)).ToArray();
        check(stableEmpty.Select(s => s.Name).SequenceEqual(
            ["碧蓝航线", "明日方舟", "原神", "题材 · 风景", "题材 · 动物与物件", "单张壁纸 A"]),
            "Empty sort rules stably partition specific works, topic-* works, and direct wallpapers");

        bool BucketsValid(SortSample[] ordered)
        {
            int prev = -1;
            foreach (var item in ordered)
            {
                int bucket = ClassificationDirectorySettings.WorkFolderSortBucket(item.FolderKey);
                if (bucket < prev) return false;
                prev = bucket;
            }
            return true;
        }

        SortSample[] SortBy(Func<IOrderedEnumerable<SortSample>, IOrderedEnumerable<SortSample>> secondary) =>
            secondary(samples.OrderBy(s => ClassificationDirectorySettings.WorkFolderSortBucket(s.FolderKey))).ToArray();

        var byNameAsc = SortBy(q => q.ThenBy(s => s.Name, ZhNameComparer));
        var byNameDesc = SortBy(q => q.ThenByDescending(s => s.Name, ZhNameComparer));
        var byCountDesc = SortBy(q => q.ThenByDescending(s => s.Count));
        var byCountAsc = SortBy(q => q.ThenBy(s => s.Count));
        var byBytesDesc = SortBy(q => q.ThenByDescending(s => s.Bytes));
        var bySubsDesc = SortBy(q => q.ThenByDescending(s => s.Subs));
        var byRandomAsc = SortBy(q => q.ThenBy(s => s.RandomRank));

        check(BucketsValid(byNameAsc) && BucketsValid(byNameDesc)
            && BucketsValid(byCountDesc) && BucketsValid(byCountAsc)
            && BucketsValid(byBytesDesc) && BucketsValid(bySubsDesc)
            && BucketsValid(byRandomAsc),
            "Specific IP folders stay before topic-* folders and direct wallpapers under every sort rule");

        check(byCountDesc.Select(s => s.Name).SequenceEqual(
            ["原神", "碧蓝航线", "明日方舟", "题材 · 风景", "题材 · 动物与物件", "单张壁纸 A"])
            && byBytesDesc.Select(s => s.Name).SequenceEqual(
            ["明日方舟", "原神", "碧蓝航线", "题材 · 风景", "题材 · 动物与物件", "单张壁纸 A"])
            && byNameAsc.Take(3).Select(s => s.Name).SequenceEqual(["碧蓝航线", "明日方舟", "原神"])
            && byNameAsc.Skip(3).Take(2).Select(s => s.Name).SequenceEqual(["题材 · 动物与物件", "题材 · 风景"]),
            "Internal ordering within specific IP and topic-* buckets respects the active sort rule");
    }

    private static void RunSourceAndLocalizationGuards(DirectoryInfo repoRoot, Action<bool, string> check)
    {
        string appDir = Path.Combine(repoRoot.FullName, "WallArchivist");
        string xamlPath = Path.Combine(appDir, "Views", "MainPage.xaml");
        string xaml = File.ReadAllText(xamlPath);
        int xamlLines = xaml.Split('\n').Length;
        check(xamlLines < 1000
            && xaml.Contains("x:Name=\"ClassificationShowTopicWorksAction\"", StringComparison.Ordinal)
            && xaml.Contains("Text=\"{StaticResource Text_ShowTopicWorksInWorkView}\"", StringComparison.Ordinal)
            && xaml.Contains("ToolTipService.ToolTip=\"{StaticResource Text_ShowTopicWorksInWorkViewTip}\"", StringComparison.Ordinal)
            && xaml.Contains("Click=\"ClassificationShowTopicWorks_Click\"", StringComparison.Ordinal),
            $"MainPage.xaml stays under 1,000 lines ({xamlLines}) and wires ToggleMenuFlyoutItem cleanly");

        string classCs = File.ReadAllText(Path.Combine(appDir, "Views", "MainPage.Classification.cs"));
        check(classCs.Contains("ClassificationDirectorySettings.ApplyTopicWorkView", StringComparison.Ordinal)
            && classCs.Contains("ClassificationShowTopicWorksAction.IsChecked = ViewModel.ShowTopicWorksInWorkView;", StringComparison.Ordinal)
            && classCs.Contains("TopicWorkDepth(_folderPath.Folders)", StringComparison.Ordinal)
            && classCs.Contains("GoToClassificationFolder(topicDepth);", StringComparison.Ordinal)
            && classCs.Contains("ClassificationDirectorySettings.IsGenericTopicWork(folder.Key)", StringComparison.Ordinal)
            && !classCs.Contains("new MenuFlyout(", StringComparison.Ordinal)
            && !classCs.Contains(".AsRandomAccessStream(", StringComparison.Ordinal),
            "MainPage.Classification.cs syncs toggle state, filters view layer, safely exits topic-* folders, and obeys guardrails");

        string sortCs = File.ReadAllText(Path.Combine(appDir, "Views", "MainPage.Sorting.cs"));
        check(sortCs.Split('\n').Length < 1000
            && sortCs.Contains("ClassificationDirectorySettings.WorkFolderSortBucket(entry.Folder?.Key)", StringComparison.Ordinal)
            && sortCs.Contains("if (rules.Count == 0 && !hasTopicWorkFolders) return entries;", StringComparison.Ordinal),
            "MainPage.Sorting.cs partitions topic-* folders stably after specific IP folders even with empty sort rules");

        byte[] uiBytes = File.ReadAllBytes(Path.Combine(appDir, "Assets", "UiText.json"));
        bool hasBom = uiBytes.Length >= 3 && uiBytes[0] == 0xEF && uiBytes[1] == 0xBB && uiBytes[2] == 0xBF;
        string uiText = Encoding.UTF8.GetString(uiBytes);
        bool bareLf = false;
        for (int i = 0; i < uiText.Length; i++)
        {
            if (uiText[i] == '\n' && (i == 0 || uiText[i - 1] != '\r')) { bareLf = true; break; }
        }
        using var doc = JsonDocument.Parse(uiText);
        var resources = doc.RootElement.GetProperty("Resources");
        var english = doc.RootElement.GetProperty("English");
        string zhLabel = resources.GetProperty("Text_ShowTopicWorksInWorkView").GetString() ?? "";
        string zhTip = resources.GetProperty("Text_ShowTopicWorksInWorkViewTip").GetString() ?? "";
        check(!hasBom && !bareLf
            && zhLabel == "在「按作品」中显示泛题材文件夹"
            && zhTip == "如「题材 · 风景」；关闭不影响搜索与标签"
            && zhTip.Length <= 30
            && english.GetProperty(zhLabel).GetString() == "Show generic topic folders in By Work"
            && english.GetProperty(zhTip).GetString() == "e.g. \"Topic · Scenery\". Search and tags are unaffected."
            && !string.IsNullOrWhiteSpace(english.GetProperty("显示设置保存失败。{0}").GetString()),
            "UiText.json stays pure CRLF UTF-8 no-BOM with exact paired ZH/EN copy and <=30-char tooltip");
    }

    private static DirectoryInfo? LocateRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WallArchivist", "Assets", "UiText.json")))
            dir = dir.Parent;
        return dir;
    }
}
