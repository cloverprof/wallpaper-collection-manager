using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static partial class WorkshopAliasChecks
{
    private static void CheckSearchV2(Action<bool, string> check)
    {
        var index = WorkshopAliasIndex.Shared;
        var rules = ClassificationRules.Parse(File.ReadAllText("WallArchivist/Assets/ClassificationRules.json"));
        foreach (var overlay in new ClassificationRules?[] { null, rules })
        {
            void Expect(string input, params string[] expected)
            {
                var result = index.Resolve(input, overlay);
                var terms = result.MultiSearchTerms;
                check(terms.Count <= 4 && expected.All(terms.Contains),
                    $"Expansion for {input}: [{string.Join(" | ", terms)}]");
            }
            Expect("芙莉莲 星空", "芙莉莲 星空", "Frieren 星空", "フリーレン 星空");
            Expect("原神 雷电将军", "Genshin Impact Raiden Shogun", "原神 雷電将軍");
            Expect("Frieren 4K", "フリーレン 4K");
            Expect("鸣潮 守岸人", "Wuthering Waves Shorekeeper", "鳴潮 ショアキーパー");
            Expect("芙莉莲 | 菲伦", "芙莉莲", "菲伦");
            Expect("芙宁娜 OR Furina", "芙宁娜", "Furina", "フリーナ");
            Expect("\"Hatsune Miku\" 4K -nsfw", "\"初音未来\" 4K -nsfw", "\"初音ミク\" 4K -nsfw");
            Expect("原神 -\"night sky\" | 菲伦 -4k", "原神 -\"night sky\"", "菲伦 -4k");
            Expect("初音 night", "Hatsune Miku night");
        }

        foreach (var (query, expected) in new (string, string)[]
        {
            ("rezero", "Re:Zero"), ("fategrandorder", "Fate/Grand Order"), ("kon", "轻音少女"),
            ("miku", "初音未来"), ("初音", "初音ミク"), ("reimu", "博麗霊夢"), ("marisa", "霧雨魔理沙"),
            ("ba", "蔚蓝档案"), ("fgo", "Fate/Grand Order"), ("hsr", "星穹铁道"), ("zzz", "绝区零"),
            ("崩铁", "Honkai: Star Rail"), ("フリーレン", "芙莉莲"), ("赛博朋克", "Cyberpunk 2077"),
            ("Yuanshen", "原神"), ("蕾姆", "レム"), ("Saber", "阿尔托莉雅"), ("bocchi", "孤独摇滚")
        })
        {
            var result = index.Resolve(query);
            check(result.IsExactMatch && result.Aliases.Any(a => a.DisplayText == expected), $"{query} -> {expected}");
        }

        check(index.Resolve("a | b OR c,d").MultiSearchTerms.Count == 4, "All four explicit terms fit");
        var union = index.Resolve("a|b|c|d|e", maxMultiSearchTerms: 12);
        check(union.SearchTerms(true).SequenceEqual(["a", "b", "c", "d"])
            && union.SearchTerms(false).SequenceEqual(["a", "b", "c", "d"]), "Explicit union wins slots even with auto off");
        check(index.Resolve("初音").SearchTerms(false).Count == 0
            && index.Resolve("初音").SearchTerms(true).Count >= 2, "Automatic expansion is optional");
        check(!index.Resolve("初音未来").NeedsOnlineEnrichment, "Full script coverage skips online lookup");

        var rows = Enumerable.Range(1, 15).Select(n => new
        {
            id = $"series{n}", n = $"Series {n}", a = new[] { $"第{n}部" }, p = n
        });
        foreach (var order in new[] { rows, rows.Reverse() })
        {
            string pack = JsonSerializer.Serialize(new
            {
                v = 1, w = order, c = new[] { new { n = "博丽灵梦", a = new[] { "Hakurei Reimu", "Reimu Hakurei" }, p = 1 } }
            });
            var custom = new WorkshopAliasIndex(customPackStreamFactory: () => BuildCompressedPackStream(pack));
            check(custom.Resolve("seri").MatchedWork?.WorkId == "series15", "Prefix ranks the entire interval by popularity");
            var sparse = custom.Resolve("博丽灵梦");
            check(sparse.Aliases.Count == 2 && sparse.NeedsOnlineEnrichment, "Two Latin aliases still lack kana");
            check(custom.Resolve("Reimu").Aliases.Any(a => a.DisplayText == "博丽灵梦"), "Surname/given-name token index");
        }

        var gateway = new MockBrowserGateway((q, _) => Task.FromResult(new WorkshopBrowsePage(
            [MakeItem(101, "Shared"), MakeItem(200 + q.Page, "Unique")], 96, q.Page, 30,
            BackendSource: WorkshopSearchBackend.HttpSsr)));
        var coordinator = new WorkshopMultiAliasSearchCoordinator(gateway, () => false, () => false);
        var history = new WorkshopAliasPageHistory();
        WorkshopMultiAliasPage Fetch(uint page) => history.Accept(coordinator.SearchAsync(
            new WorkshopSearchQuery { Page = page }, ["原神", "Genshin"]).GetAwaiter().GetResult());
        var first = Fetch(1);
        var second = Fetch(2);
        check(first.Page.Items.Count == 2 && second.Page.Items.Single().Id == 202
            && !second.MatchedAliasesByItemId.ContainsKey(101), "SSR page 2 omits page 1 IDs and metadata");
        check(Fetch(2).Page.Items.Single().Id == 202 && Fetch(1).Page.Items.Count == 2, "Retry and backtrack replace pages");
        history.Clear();
        check(Fetch(2).Page.Items.Count == 2, "New query resets seen IDs");
        CheckLocalVariants(check, rules);
    }

    private static void CheckLocalVariants(Action<bool, string> check, ClassificationRules rules)
    {
        var item = new WallpaperInfo { Title = "Hatsune Miku 4K", ProjectJsonPath = "untagged", WallpaperType = "scene" };
        var empty = new ClassificationIndex([], rules);
        var ctx = new WallpaperSearchContext(item, empty, ["Group A"], static s => s, false, false, false, 4096);
        bool Match(string q) => WallpaperSearchQuery.Parse(q, rules).Matches(ctx);
        check(Match("初音") && Match("初音未来") && Match("初音ミク") && !Match("初音 -4k")
            && !Match("芙宁娜") && !Match("char:初音"), "Unclassified title recall, exclusions and field confinement");
        check(Match("芙宁娜 | 初音 type:scene") && !Match("芙宁娜 OR 初音 type:video")
            && Match("state:unclassified size:>1kb"), "Branch-scoped AND, state and size");
        item.Title = "Raiden Shogun Genshin";
        check(Match("原神 雷电将军") && !Match("原神 -雷电将军"), "Dual-entity English title in either order");
        item.Title = "Bocchi the Rock";
        check(Match("bocchi") && Match("孤独摇滚"), "Work title recall");
        item.Title = "Furina";
        check(Match("芙宁娜 | Furina") && Match("フリーナ") && !Match("原神 芙宁娜"), "Union and unmet AND");
        item.Title = "初音ミク";
        check(Match("Hatsune Miku") && Match("\"Hatsune Miku\""), "Longest English entity to JP");
        item.Title = "Background";
        check(!Match("ba") && !Match("蔚蓝档案"), "Short acronyms do not match inside unrelated words");
        item.Title = "BA 4K";
        check(Match("蔚蓝档案"), "Short acronyms match word boundaries");
        item.Title = "night blue sky";
        check(!Match("\"night sky\"") && !Match("\"night | sky\""), "Literal phrase boundaries");
        var chips = new SearchChipState();
        chips.CommitText("芙宁娜 OR 初音");
        check(chips.EffectiveQuery == "芙宁娜 OR 初音", "Committing an OR does not discard the operator");

        var query = WallpaperSearchQuery.Parse("原神 雷电将军 | 初音 -4k type:scene", rules);
        item.Title = "Hatsune Miku";
        for (int i = 0; i < 64; i++) query.Matches(ctx);
        long before = GC.GetAllocatedBytesForCurrentThread();
        int hits = 0;
        for (int i = 0; i < 1000; i++) if (query.Matches(ctx)) hits++;
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        check(hits == 1000 && bytes == 0, $"Local hot filter allocations: {bytes} B");
        Console.WriteLine($"  [Search v2] Local filter: {hits} hits, {bytes} B allocated");
    }
}
