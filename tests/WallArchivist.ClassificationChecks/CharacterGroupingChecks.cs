using WallArchivist.Classification;
using WallArchivist.Services;

internal static class CharacterGroupingChecks
{
    public static void Run(Action<bool, string> check)
    {
        TestYorkFamilyAndLegacySeedRedirect(check);
        TestLongestMatchSpanSuppression(check);
        TestNoiseSuffixDeduplicationOnPatchMerge(check);
        TestRedundantWorkTitleSuppression(check);
        TestBundledCatalogIntegrity(check);
    }

    private static void TestYorkFamilyAndLegacySeedRedirect(Action<bool, string> check)
    {
        var community = ClassificationRules.Parse("""
        {
          "version": 1,
          "works": [
            {
              "id": "azur-lane",
              "name": "碧蓝航线",
              "aliases": ["碧藍航線", "Azur Lane", "アズールレーン"],
              "characters": [
                { "id": "york", "name": "约克", "aliases": ["York"], "requiresWork": true, "matchWholeWords": true },
                { "id": "yorktown-ii", "name": "约克城II", "aliases": ["约克城 II", "Yorktown II"], "requiresWork": true },
                { "id": "duke-of-york", "name": "约克公爵", "aliases": ["Duke of York", "デューク・オブ・ヨーク"] }
              ]
            }
          ],
          "items": {
            "3807703279": { "characters": [{ "workId": "azur-lane", "characterId": "york" }] },
            "3807711369": { "characters": [{ "workId": "azur-lane", "characterId": "york" }] },
            "3806062857": { "workIds": ["azur-lane"] },
            "3563756949": { "characters": [{ "workId": "azur-lane", "characterId": "yorktown-ii" }] },
            "3630408529": { "characters": [{ "workId": "azur-lane", "characterId": "yorktown-ii" }] },
            "3785053191": { "workIds": ["azur-lane"] },
            "3563765680": { "characters": [{ "workId": "azur-lane", "characterId": "duke-of-york" }] }
          }
        }
        """);

        // Simulate existing user library that still carries the unmodified v0.5.0 seed entry ai-9c5d0b58796a ("约克DE").
        var legacyPersonal = ClassificationRules.Parse("""
        {
          "version": 1,
          "works": [
            {
              "id": "azur-lane",
              "name": "碧蓝航线",
              "characters": [
                { "id": "ai-9c5d0b58796a", "name": "约克DE", "matchTitle": false },
                { "id": "duke-of-york", "name": "约克公爵", "aliases": ["Duke of York"], "matchTitle": false }
              ]
            }
          ],
          "items": {
            "3807703279": { "characters": [{ "workId": "azur-lane", "characterId": "ai-9c5d0b58796a", "evidence": "幻夜绮舞" }] },
            "3807711369": { "characters": [{ "workId": "azur-lane", "characterId": "ai-9c5d0b58796a", "evidence": "幻夜绮舞" }] },
            "3563765680": { "characters": [{ "workId": "azur-lane", "characterId": "duke-of-york" }] }
          }
        }
        """);

        var combined = CommunityClassification.Combine(community, legacyPersonal, new CommunityLocalState { Enabled = true });
        var inputs = new[]
        {
            new ClassificationInput("p1", "3807703279", "碧蓝航线Azur Laneアズールレーン", null, "video", ["Anime"], [], null, null),
            new ClassificationInput("p2", "3807711369", "碧蓝航线Azur Laneアズールレーン", null, "video", ["Anime"], [], null, null),
            new ClassificationInput("p3", "3806062857", "约克 · 幻夜绮舞", null, "Web", ["Anime"], [], null, null),
            new ClassificationInput("p4", "3563756949", "碧蓝航线Azur Laneアズールレーン", null, "video", ["Anime"], [], null, null),
            new ClassificationInput("p5", "3630408529", "碧蓝航线Azur Laneアズールレーン", null, "video", ["Anime"], [], null, null),
            new ClassificationInput("p6", "3785053191", "约克城II · 交错的温柔时光", null, "web", ["Anime"], [], null, null),
            new ClassificationInput("p7", "3563765680", "碧蓝航线Azur Laneアズールレーン", null, "video", ["Anime"], [], null, null)
        };
        var index = new ClassificationIndex(inputs, combined);
        var azur = new FacetKey(FacetKind.Work, "azur-lane");
        var allKeys = inputs.Select(i => i.Key).ToArray();
        var options = index.Options(FacetKind.Character, allKeys, [azur], "约克", limit: 20);
        var contents = new ClassificationFolderContents(options);

        check(options.Count == 3
            && options.All(o => o.Name != "约克DE")
            && options.Single(o => o.Key.Id == "azur-lane/york") is { Name: "约克", Count: 3 }
            && options.Single(o => o.Key.Id == "azur-lane/yorktown-ii") is { Name: "约克城II", Count: 3 }
            && options.Single(o => o.Key.Id == "azur-lane/duke-of-york") is { Name: "约克公爵", Count: 1 },
            "Legacy '约克DE' and '约克 · 幻夜绮舞' unify into '约克' (3) without merging '约克城II' (3) or '约克公爵' (1)");
        check(contents.Folders.Select(f => (f.Name, f.Count)).OrderBy(x => x.Name).SequenceEqual([("约克", 3), ("约克城II", 3)])
            && contents.Singles.Count == 1 && contents.Singles.ContainsKey("p7"),
            "York folder view shows exactly two folders (约克, 约克城II) and one loose card (约克公爵)");
        check(combined.Works!.Single(w => w.Id == "azur-lane").Characters!.Single(c => c.Id == "york").Aliases?.Contains("约克DE") != true
            && index.GetTags("p1").Single(t => t.Key.Id == "azur-lane/york").Evidence == "幻夜绮舞",
            "Legacy seed redirect preserves item evidence and never pollutes york aliases with '约克DE'");

        // A user who manually renamed ai-9c5d0b58796a must NOT be silently redirected.
        var userRenamed = legacyPersonal with
        {
            Works =
            [
                legacyPersonal.Works![0] with
                {
                    Characters = [new CharacterRule("ai-9c5d0b58796a", "自定义角色名", null, MatchTitle: false)]
                }
            ]
        };
        var combinedRenamed = CommunityClassification.Combine(community, userRenamed, new CommunityLocalState { Enabled = true });
        check(combinedRenamed.Works!.Single(w => w.Id == "azur-lane").Characters!.Any(c => c.Id == "ai-9c5d0b58796a" && c.Name == "自定义角色名"),
            "Legacy seed redirect leaves user-renamed characters untouched");
    }

    private static void TestLongestMatchSpanSuppression(Action<bool, string> check)
    {
        var rules = ClassificationRules.Parse("""
        {
          "version": 1,
          "works": [
            {
              "id": "arknights",
              "name": "明日方舟",
              "aliases": ["Arknights"],
              "characters": [{ "id": "amiya", "name": "阿米娅", "aliases": ["Amiya"] }]
            },
            {
              "id": "arknights-endfield",
              "name": "明日方舟：终末地",
              "aliases": ["明日方舟终末地", "Arknights Endfield", "Arknights:Endfield"],
              "characters": [{ "id": "perlica", "name": "佩丽卡", "aliases": ["Perlica"] }]
            },
            {
              "id": "azur-lane",
              "name": "碧蓝航线",
              "characters": [
                { "id": "york", "name": "约克", "requiresWork": true, "matchWholeWords": false },
                { "id": "yorktown-ii", "name": "约克城II", "requiresWork": true },
                { "id": "duke-of-york", "name": "约克公爵", "requiresWork": true }
              ]
            },
            {
              "id": "nikke",
              "name": "胜利女神：妮姬",
              "characters": [
                { "id": "mary", "name": "玛丽", "requiresWork": true },
                { "id": "marian", "name": "玛丽安", "requiresWork": true }
              ]
            }
          ],
          "items": {
            "200": { "characters": [{ "workId": "arknights", "characterId": "amiya" }, { "workId": "arknights-endfield", "characterId": "perlica" }] }
          }
        }
        """);

        var index = new ClassificationIndex(
        [
            new("k1", "101", "明日方舟：终末地-基石全员", null, "video", [], [], null, null),
            new("k2", "102", "Perlica - Arknights Endfield", null, "video", [], [], null, null),
            new("k3", "200", "ARKNIGHTS ENDFIELD AMIYA & PERLICA", null, "video", [], [], null, null),
            new("k4", "103", "碧蓝航线 约克城II · 交错的温柔时光", null, "web", [], [], null, null),
            new("k5", "104", "碧蓝航线 约克公爵 · 渊智的指路人", null, "video", [], [], null, null),
            new("k6", "105", "碧蓝航线 约克 · 幻夜绮舞", null, "web", [], [], null, null),
            new("k7", "106", "胜利女神：妮姬 玛丽安", null, "video", [], [], null, null)
        ], rules);

        var arknights = new FacetKey(FacetKind.Work, "arknights");
        var endfield = new FacetKey(FacetKind.Work, "arknights-endfield");
        var york = new FacetKey(FacetKind.Character, "azur-lane/york");
        var yorktownII = new FacetKey(FacetKind.Character, "azur-lane/yorktown-ii");
        var dukeOfYork = new FacetKey(FacetKind.Character, "azur-lane/duke-of-york");
        var mary = new FacetKey(FacetKind.Character, "nikke/mary");
        var marian = new FacetKey(FacetKind.Character, "nikke/marian");

        check(index.Matches("k1", [endfield]) && !index.Matches("k1", [arknights])
            && index.Matches("k2", [endfield]) && !index.Matches("k2", [arknights]),
            "Longer work name '明日方舟：终末地' / 'Arknights Endfield' suppresses substring '明日方舟' / 'Arknights'");
        check(index.Matches("k3", [arknights, endfield]),
            "Crossover item with explicit character retains both works even when one work title contains the other");
        check(index.Matches("k4", [yorktownII]) && !index.Matches("k4", [york])
            && index.Matches("k5", [dukeOfYork]) && !index.Matches("k5", [york])
            && index.Matches("k6", [york]) && !index.Matches("k6", [yorktownII]) && !index.Matches("k6", [dukeOfYork]),
            "Longest-match span suppression separates 约克, 约克城II, and 约克公爵 even without MatchWholeWords");
        check(index.Matches("k7", [marian]) && !index.Matches("k7", [mary]),
            "Longer character name '玛丽安' suppresses prefix '玛丽'");
    }

    private static void TestNoiseSuffixDeduplicationOnPatchMerge(Action<bool, string> check)
    {
        var baseRules = ClassificationRules.Parse("""
        {
          "version": 1,
          "works": [
            {
              "id": "azur-lane",
              "name": "碧蓝航线",
              "characters": [
                { "id": "york", "name": "约克", "aliases": ["York"], "requiresWork": true, "matchWholeWords": true },
                { "id": "yorktown-ii", "name": "约克城II" }
              ]
            },
            {
              "id": "dragon-traveler",
              "name": "龙魂旅人",
              "characters": [
                { "id": "azure-dragon", "name": "四圣·青龙" }
              ]
            },
            {
              "id": "cream-vtuber",
              "name": "库莉姆 Cream",
              "characters": [
                { "id": "cream", "name": "库莉姆Cream" }
              ]
            }
          ]
        }
        """);

        const string patch = """
        {
          "works": [
            {
              "id": "azur-lane",
              "name": "碧蓝航线",
              "characters": [
                { "id": "ai-9c5d0b58796a", "name": "约克DE", "matchTitle": false },
                { "id": "york-4k", "name": "约克 4K" },
                { "id": "york-l2d", "name": "约克 Live2D" },
                { "id": "york-ver2", "name": "约克 Ver2" },
                { "id": "yorktown-meta", "name": "约克城II" }
              ]
            },
            {
              "id": "dragon-traveler",
              "name": "龙魂旅人",
              "characters": [
                { "id": "black-tortoise", "name": "四圣·玄武" }
              ]
            }
          ],
          "items": {
            "10": { "characters": [{ "workId": "azur-lane", "characterId": "ai-9c5d0b58796a" }] },
            "11": { "characters": [{ "workId": "azur-lane", "characterId": "york-4k" }] },
            "12": { "characters": [{ "workId": "azur-lane", "characterId": "york-l2d" }] }
          }
        }
        """;

        var (merged, _) = baseRules.MergeWithPatch(patch);
        var azurChars = merged.Works!.Single(w => w.Id == "azur-lane").Characters!;
        var york = azurChars.Single(c => c.Id == "york");
        var dtChars = merged.Works!.Single(w => w.Id == "dragon-traveler").Characters!;

        check(azurChars.Length == 2
            && merged.Items!["10"].Characters!.Single().CharacterId == "york"
            && merged.Items!["11"].Characters!.Single().CharacterId == "york"
            && merged.Items!["12"].Characters!.Single().CharacterId == "york",
            "Trailing noise suffixes (DE/4K/Live2D/Ver2) on CJK character names merge into existing primary name");
        check((york.Aliases ?? []).All(a => a is not ("约克DE" or "约克 4K" or "约克 Live2D" or "约克 Ver2")),
            "Noise-suffix matches do not pollute target character aliases");
        check(dtChars.Length == 2 && dtChars.Any(c => c.Name == "四圣·青龙") && dtChars.Any(c => c.Name == "四圣·玄武"),
            "Shared title prefix separated by '·' (四圣·青龙 vs 四圣·玄武) is never merged");
        check(!ClassificationRules.TryStripTrailingNoiseSuffix("约克城II", out _)
            && !ClassificationRules.TryStripTrailingNoiseSuffix("库莉姆Cream", out _)
            && !ClassificationRules.TryStripTrailingNoiseSuffix("A2", out _),
            "Roman numerals (II), English name suffixes (Cream), and short ASCII names (A2) are never stripped");
    }

    private static void TestRedundantWorkTitleSuppression(Action<bool, string> check)
    {
        var defaults = WallpaperDisplayPrefixSettings.Default;
        var azurWork = new ClassificationTag(new(FacetKind.Work, "azur-lane"), "碧蓝航线", "",
            ["碧蓝航线", "碧藍航線", "Azur Lane", "AzurLane", "アズールレーン"]);
        var dukeOfYork = new ClassificationTag(new(FacetKind.Character, "azur-lane/duke-of-york"),
            "碧蓝航线 › 约克公爵", "", ["约克公爵", "Duke of York"], NameInWork: "约克公爵");
        var bd2Work = new ClassificationTag(new(FacetKind.Work, "brown-dust-2"), "棕色尘埃 2", "",
            ["棕色尘埃2", "BrownDust2", "ブラウンダスト2"]);
        var wilhelmina = new ClassificationTag(new(FacetKind.Character, "brown-dust-2/wilhelmina"),
            "棕色尘埃 2 › 威廉明娜", "", ["威廉明娜"], NameInWork: "威廉明娜");
        var hunterWork = new ClassificationTag(new(FacetKind.Work, "nte"), "异环", "", ["异环", "nte"]);
        var mint = new ClassificationTag(new(FacetKind.Character, "nte/mint"), "异环 › 薄荷", "", ["薄荷"], NameInWork: "薄荷");

        var boilerplate = new WallpaperInfo { ProjectJsonPath = "b.json", Title = "碧蓝航线Azur Laneアズールレーン" };
        var boilerplate4k = new WallpaperInfo { ProjectJsonPath = "b4k.json", Title = "4k 碧蓝航线Azur Laneアズールレーン" };
        var bd2Boilerplate = new WallpaperInfo { ProjectJsonPath = "bd2.json", Title = "棕色尘埃2BrownDust2ブラウンダスト2" };
        var realTitle = new WallpaperInfo { ProjectJsonPath = "real.json", Title = "补档 4k 碧蓝航线Azur Laneアズールレーン" };
        var numbered = new WallpaperInfo { ProjectJsonPath = "num.json", Title = "碧蓝航线-1" };
        var skinTitle = new WallpaperInfo { ProjectJsonPath = "skin.json", Title = "幻夜绮舞" };
        var hunterTitle = new WallpaperInfo { ProjectJsonPath = "h.json", Title = "Hunter" };
        var sequelTitle = new WallpaperInfo { ProjectJsonPath = "sq.json", Title = "AzurLane2" };

        check(defaults.FormatDisplayTitle(boilerplate, [azurWork, dukeOfYork], WallpaperDisplayContext.WorkSingle, [azurWork.Key]) == "约克公爵"
            && defaults.FormatDisplayTitle(boilerplate4k, [azurWork, dukeOfYork], WallpaperDisplayContext.WorkSingle, [azurWork.Key]) == "约克公爵"
            && defaults.FormatDisplayTitle(boilerplate, [azurWork, dukeOfYork], WallpaperDisplayContext.RootSingle, []) == "碧蓝航线 · 约克公爵"
            && defaults.FormatDisplayTitle(bd2Boilerplate, [bd2Work, wilhelmina], WallpaperDisplayContext.WorkSingle, [bd2Work.Key]) == "威廉明娜",
            "Redundant multilingual work-name boilerplate titles collapse to the clean prefix label");
        check((defaults with { Format = WallpaperPrefixFormat.FullwidthBrackets })
                .FormatDisplayTitle(boilerplate, [azurWork, dukeOfYork], WallpaperDisplayContext.WorkSingle, [azurWork.Key]) == "【约克公爵】"
            && (defaults with { Format = WallpaperPrefixFormat.AsciiBrackets })
                .FormatDisplayTitle(boilerplate, [azurWork, dukeOfYork], WallpaperDisplayContext.WorkSingle, [azurWork.Key]) == "[约克公爵]",
            "Bracket prefix formats omit redundant separator when boilerplate title is dropped");
        check(defaults.FormatDisplayTitle(realTitle, [azurWork, dukeOfYork], WallpaperDisplayContext.WorkSingle, [azurWork.Key])
                == "约克公爵 · 补档 4k 碧蓝航线Azur Laneアズールレーン"
            && defaults.FormatDisplayTitle(numbered, [azurWork, dukeOfYork], WallpaperDisplayContext.WorkSingle, [azurWork.Key])
                == "约克公爵 · 碧蓝航线-1"
            && defaults.FormatDisplayTitle(skinTitle, [azurWork, dukeOfYork], WallpaperDisplayContext.WorkSingle, [azurWork.Key])
                == "约克公爵 · 幻夜绮舞"
            && defaults.FormatDisplayTitle(boilerplate, [azurWork], WallpaperDisplayContext.WorkSingle, [azurWork.Key])
                == "碧蓝航线Azur Laneアズールレーン"
            && defaults.FormatDisplayTitle(hunterTitle, [hunterWork, mint], WallpaperDisplayContext.WorkSingle, [hunterWork.Key])
                == "薄荷 · Hunter"
            && defaults.FormatDisplayTitle(sequelTitle, [azurWork, dukeOfYork], WallpaperDisplayContext.WorkSingle, [azurWork.Key])
                == "约克公爵 · AzurLane2",
            "Non-redundant titles, numbered entries, prefix-free cards, and ASCII substrings/sequels stay preserved");
    }

    private static void TestBundledCatalogIntegrity(Action<bool, string> check)
    {
        string? dir = AppContext.BaseDirectory;
        string? rulesPath = null;
        while (dir is not null)
        {
            string candidate = Path.Combine(dir, "WallArchivist", "Assets", "ClassificationRules.json");
            if (File.Exists(candidate))
            {
                rulesPath = candidate;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        if (rulesPath is null) return;

        var rules = ClassificationRules.Parse(File.ReadAllText(rulesPath));
        var azurChars = rules.Works!.Single(w => w.Id == "azur-lane").Characters!;
        check(azurChars.All(c => c.Id != "ai-9c5d0b58796a" && c.Name != "约克DE")
            && azurChars.Any(c => c.Id == "york" && c.Name == "约克")
            && azurChars.Any(c => c.Id == "yorktown-ii" && c.Name == "约克城II")
            && azurChars.Any(c => c.Id == "duke-of-york" && c.Name == "约克公爵" && c.MatchTitle != false)
            && rules.Items!["3807703279"].Characters!.Single().CharacterId == "york"
            && rules.Items!["3807711369"].Characters!.Single().CharacterId == "york",
            "Bundled ClassificationRules.json removes '约克DE' and maps both bunny-skin videos to 'azur-lane/york'");
    }
}
