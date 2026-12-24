using WallArchivist.Classification;
using WallArchivist.Services;

internal static class CharacterGroupingChecks
{
    public static void Run(Action<bool, string> check)
    {
        TestYorkFamilyAndLegacySeedRedirect(check);
        TestTokiMergeAndLegacyEnglishLocalization(check);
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

    private static void TestTokiMergeAndLegacyEnglishLocalization(Action<bool, string> check)
    {
        var community = ClassificationRules.Parse("""
        {
          "version": 1,
          "works": [
            {
              "id": "blue-archive",
              "name": "蔚蓝档案",
              "aliases": ["碧蓝档案", "Blue Archive"],
              "characters": [
                { "id": "toki", "name": "飞鸟马时", "aliases": ["Asuma Toki", "飛鳥馬トキ", "Toki"], "requiresWork": true },
                { "id": "vision-akane", "name": "室笠茜", "aliases": ["Akane", "室笠朱音", "朱音", "Murokasa Akane", "室笠アカネ"], "requiresWork": true }
              ]
            },
            {
              "id": "arknights",
              "name": "明日方舟",
              "aliases": ["Arknights"],
              "characters": [
                { "id": "vision-schwarz", "name": "黑", "aliases": ["Schwarz"], "requiresWork": true, "matchTitle": false }
              ]
            },
            {
              "id": "azur-lane",
              "name": "碧蓝航线",
              "aliases": ["Azur Lane"],
              "characters": [
                { "id": "ai-532f011ec89f", "name": "海豚号", "aliases": ["Dolphin"], "matchTitle": false },
                { "id": "anchorage", "name": "安克雷奇", "aliases": ["Anchorage"], "requiresWork": true }
              ]
            },
            {
              "id": "brown-dust-2",
              "name": "棕色尘埃 2",
              "aliases": ["棕色尘埃2", "BrownDust2"],
              "characters": [
                { "id": "ai-152fc4dddced", "name": "奥利维耶", "aliases": ["Olivier", "奥利维尔"], "matchTitle": false }
              ]
            },
            {
              "id": "nikke",
              "name": "胜利女神：妮姬",
              "aliases": ["Nikke"],
              "characters": [
                { "id": "ai-618d663af0f1", "name": "蔷花", "aliases": ["Rose"], "matchTitle": false },
                { "id": "ai-ef7f91a0a1a9", "name": "谢芙蒂", "aliases": ["Shifty"], "matchTitle": false },
                { "id": "ai-f1a6a1554aa8", "name": "普莉卡", "aliases": ["Prika"], "matchTitle": false }
              ]
            }
          ]
        }
        """);

        // Simulate existing user Library/classification.rules.json carrying unmodified v0.5.0 English entries,
        // plus one user-added custom alias on Olivier and one manually renamed Prika entry.
        var legacyPersonal = ClassificationRules.Parse("""
        {
          "version": 1,
          "works": [
            {
              "id": "blue-archive",
              "name": "蔚蓝档案",
              "characters": [
                { "id": "vision-toki", "name": "Toki", "aliases": ["toki"], "requiresWork": true },
                { "id": "vision-akane", "name": "Akane", "aliases": ["akane"], "requiresWork": true }
              ]
            },
            {
              "id": "arknights",
              "name": "明日方舟",
              "characters": [
                { "id": "vision-schwarz", "name": "Schwarz", "aliases": ["schwarz"], "requiresWork": true }
              ]
            },
            {
              "id": "azur-lane",
              "name": "碧蓝航线",
              "characters": [
                { "id": "ai-532f011ec89f", "name": "Dolphin", "matchTitle": false }
              ]
            },
            {
              "id": "brown-dust-2",
              "name": "棕色尘埃 2",
              "characters": [
                { "id": "ai-152fc4dddced", "name": "Olivier", "aliases": ["我的备注别名"], "matchTitle": false }
              ]
            },
            {
              "id": "nikke",
              "name": "胜利女神：妮姬",
              "characters": [
                { "id": "ai-618d663af0f1", "name": "Rose", "matchTitle": false },
                { "id": "ai-ef7f91a0a1a9", "name": "Shifty", "matchTitle": false },
                { "id": "ai-f1a6a1554aa8", "name": "自定义普莉卡", "matchTitle": false }
              ]
            }
          ],
          "items": {
            "3710012108": {
              "characters": [
                { "workId": "blue-archive", "characterId": "vision-akane" },
                { "workId": "blue-archive", "characterId": "vision-toki", "evidence": "女仆双人" }
              ]
            },
            "3528587066": {
              "characters": [{ "workId": "brown-dust-2", "characterId": "ai-152fc4dddced", "evidence": "堕落之翼" }]
            }
          }
        }
        """);

        var combined = CommunityClassification.Combine(community, legacyPersonal, new CommunityLocalState { Enabled = true });
        var baChars = combined.Works!.Single(w => w.Id == "blue-archive").Characters!;
        var arkSchwarz = combined.Works!.Single(w => w.Id == "arknights").Characters!.Single(c => c.Id == "vision-schwarz");
        var bd2Olivier = combined.Works!.Single(w => w.Id == "brown-dust-2").Characters!.Single(c => c.Id == "ai-152fc4dddced");
        var nikkePrika = combined.Works!.Single(w => w.Id == "nikke").Characters!.Single(c => c.Id == "ai-f1a6a1554aa8");

        check(baChars.All(c => c.Id != "vision-toki")
            && baChars.Single(c => c.Id == "toki") is { Name: "飞鸟马时" } tokiChar
            && (tokiChar.Aliases ?? []).Contains("Toki", StringComparer.OrdinalIgnoreCase)
            && baChars.Single(c => c.Id == "vision-akane") is { Name: "室笠茜" } akaneChar
            && (akaneChar.Aliases ?? []).Contains("Akane", StringComparer.OrdinalIgnoreCase)
            && (akaneChar.Aliases ?? []).Contains("室笠朱音", StringComparer.Ordinal),
            "Legacy 'vision-toki' merges into 'toki' ('飞鸟马时') and 'vision-akane' localizes to '室笠茜' with searchable aliases");
        check(arkSchwarz.Name == "黑" && arkSchwarz.MatchTitle == false
            && (arkSchwarz.Aliases ?? []).Contains("Schwarz", StringComparer.OrdinalIgnoreCase),
            "Legacy 'Schwarz' localizes to '黑' and inherits MatchTitle=false safety guard");
        check(bd2Olivier.Name == "奥利维耶"
            && (bd2Olivier.Aliases ?? []).Contains("Olivier", StringComparer.OrdinalIgnoreCase)
            && (bd2Olivier.Aliases ?? []).Contains("奥利维尔", StringComparer.Ordinal)
            && (bd2Olivier.Aliases ?? []).Contains("我的备注别名", StringComparer.Ordinal),
            "Legacy English rename keeps English/alternate aliases and preserves user-added custom aliases");
        check(nikkePrika.Name == "自定义普莉卡",
            "Legacy English rename leaves user-renamed characters untouched");

        var inputs = new[]
        {
            new ClassificationInput("ba1", "3710012108", "碧蓝档案", null, "scene", ["Anime"], [], null, null),
            new ClassificationInput("bd1", "3528587066", "棕色尘埃2", null, "video", ["Anime"], [], null, null),
            new ClassificationInput("ak1", "9001", "明日方舟 黑发少女", null, "video", ["Anime"], [], null, null),
            new ClassificationInput("az1", "3824308897", "碧蓝航线 Azur 安克雷奇 · 海豚、海洋、游泳课 可交互", null, "web", ["Anime"], [], null, null),
            new ClassificationInput("nk1", "3599973797", "Nikke Maiden Ice Rose", null, "web", ["Anime"], [], null, null),
            new ClassificationInput("nk2", "2984110406", "【ShiftyloR】Lucky(Nikke)", null, "video", ["Anime"], [], null, null)
        };
        var index = new ClassificationIndex(inputs, combined);
        var allKeys = inputs.Select(i => i.Key).ToArray();
        var baWork = new FacetKey(FacetKind.Work, "blue-archive");
        var bd2Work = new FacetKey(FacetKind.Work, "brown-dust-2");

        check(index.GetTags("ba1").Any(t => t.Key.Id == "blue-archive/toki" && t.Evidence == "女仆双人")
            && index.GetTags("ba1").Any(t => t.Key.Id == "blue-archive/vision-akane")
            && index.Options(FacetKind.Character, allKeys, [baWork], "Toki", limit: 10).Any(o => o.Key.Id == "blue-archive/toki")
            && index.Options(FacetKind.Character, allKeys, [baWork], "朱音", limit: 10).Any(o => o.Key.Id == "blue-archive/vision-akane")
            && index.Options(FacetKind.Character, allKeys, [bd2Work], "Olivier", limit: 10).Any(o => o.Key.Id == "brown-dust-2/ai-152fc4dddced" && o.Name == "奥利维耶"),
            "Merged/localized entries preserve item evidence and stay searchable by English and alternate Chinese names");
        check(!index.Matches("ak1", [new FacetKey(FacetKind.Character, "arknights/vision-schwarz")])
            && index.Matches("az1", [new FacetKey(FacetKind.Character, "azur-lane/anchorage")])
            && !index.Matches("az1", [new FacetKey(FacetKind.Character, "azur-lane/ai-532f011ec89f")])
            && !index.Matches("nk1", [new FacetKey(FacetKind.Character, "nikke/ai-618d663af0f1")])
            && !index.Matches("nk2", [new FacetKey(FacetKind.Character, "nikke/ai-ef7f91a0a1a9")]),
            "MatchTitle=false guards prevent false matches on 黑发/海豚/Ice Rose/ShiftyloR");

        // User-defined redirect must override legacy rename/redirect.
        var userRedirect = new CommunityLocalState
        {
            Enabled = true,
            CategoryRedirects = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Character:blue-archive/vision-toki"] = "blue-archive/vision-akane"
            }
        };
        var combinedRedirected = CommunityClassification.Combine(community, legacyPersonal, userRedirect);
        check(combinedRedirected.Items!["3710012108"].Characters!.All(c => c.CharacterId != "toki"),
            "User-configured CategoryRedirects take precedence over legacy seed redirects");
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

        var baChars = rules.Works!.Single(w => w.Id == "blue-archive").Characters!;
        check(baChars.All(c => c.Id != "vision-toki")
            && baChars.Single(c => c.Id == "toki") is { Name: "飞鸟马时" } bundledToki
            && (bundledToki.Aliases ?? []).Contains("Toki", StringComparer.OrdinalIgnoreCase)
            && rules.Items!["3710012108"].Characters!.Any(c => c.WorkId == "blue-archive" && c.CharacterId == "toki")
            && rules.Items!["3710012108"].Characters!.Any(c => c.WorkId == "blue-archive" && c.CharacterId == "vision-akane"),
            "Bundled ClassificationRules.json merges 'vision-toki' into 'blue-archive/toki' and remaps item 3710012108");

        var expectedLocalized = new (string WorkId, string CharId, string Name, string Alias)[]
        {
            ("arknights", "vision-schwarz", "黑", "Schwarz"),
            ("azur-lane", "vision-aegir", "埃吉尔", "Aegir"),
            ("azur-lane", "vision-laffey", "拉菲", "Laffey"),
            ("azur-lane", "vision-takao", "高雄", "Takao"),
            ("azur-lane", "vision-manjuu", "蛮啾", "Manjuu"),
            ("azur-lane", "ai-532f011ec89f", "海豚号", "Dolphin"),
            ("blue-archive", "vision-akane", "室笠茜", "Akane"),
            ("brown-dust-2", "ai-0d517047196c", "杰妮丝", "Zenith"),
            ("brown-dust-2", "ai-152fc4dddced", "奥利维耶", "Olivier"),
            ("brown-dust-2", "ai-249c47aa90f2", "达丽安", "Darian"),
            ("brown-dust-2", "ai-c309191c26ca", "尤里", "Yuri"),
            ("nikke", "ai-36d8324d1b77", "露姬", "Rouge"),
            ("nikke", "ai-51997f8a8db2", "吉尔提", "Guilty"),
            ("nikke", "ai-618d663af0f1", "蔷花", "Rose"),
            ("nikke", "ai-886ba5adc67d", "特蕾娜", "Trina"),
            ("nikke", "ai-9898304ae816", "布丽德", "Brid"),
            ("nikke", "ai-a4c745facd3a", "索拉", "Sora"),
            ("nikke", "ai-ad313e758ba5", "梅登", "Maiden"),
            ("nikke", "ai-c203c6bcb339", "诺亚尔", "Noir"),
            ("nikke", "ai-ef7f91a0a1a9", "谢芙蒂", "Shifty"),
            ("nikke", "ai-f1a6a1554aa8", "普莉卡", "Prika"),
            ("nikke", "ai-f4c44266a2df", "薇尔维特", "Velvet")
        };
        var worksById = rules.Works!.ToDictionary(w => w.Id, StringComparer.Ordinal);
        bool allLocalized = expectedLocalized.All(e =>
            worksById[e.WorkId].Characters!.FirstOrDefault(c => c.Id == e.CharId) is { } ch
            && ch.Name == e.Name
            && (ch.Aliases ?? []).Contains(e.Alias, StringComparer.OrdinalIgnoreCase));
        check(allLocalized,
            "Bundled ClassificationRules.json localizes all 22 English character names while keeping English aliases");

        string communityPackPath = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(rulesPath)!)!)!, "community", "community-classification.json");
        if (File.Exists(communityPackPath))
        {
            byte[] packBytes = File.ReadAllBytes(communityPackPath);
            byte[] assetBytes = File.ReadAllBytes(rulesPath);
            check(packBytes.AsSpan().SequenceEqual(assetBytes),
                "WallArchivist/Assets/ClassificationRules.json is byte-identical to community/community-classification.json");
        }
    }
}
