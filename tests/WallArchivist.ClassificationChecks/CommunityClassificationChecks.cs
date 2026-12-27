using System.Text;
using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

internal static class CommunityClassificationChecks
{
    public static void Run(Action<bool, string> check)
    {
        TestThreeLayerOverlayAndV2Correction(check);
        TestMergePatchSnapshottingAndCategoryRedirects(check);
        TestTolerantSanitizerAndDiagnostics(check);
        TestMultiSubmissionBuildAndConflictResolution(check);
        TestCommunityStorePersistenceAndReset(check);
        TestCompactCodesGzipAndDeltaMerge(check);
        TestOnboardingNeverRepeats(check);
    }

    private static void TestThreeLayerOverlayAndV2Correction(Action<bool, string> check)
    {
        var communityV1 = ClassificationRules.Parse("""
        {
          "version": 1,
          "works": [
            { "id": "waves", "name": "鸣潮", "aliases": ["WuWa"], "characters": [
              { "id": "jinhsi", "name": "今汐", "aliases": ["Jinhsi"] },
              { "id": "shore", "name": "守岸人", "aliases": ["Shorekeeper"] }
            ]},
            { "id": "genshin", "name": "原神", "aliases": ["Genshin"], "characters": [
              { "id": "furina", "name": "芙宁娜", "aliases": ["Furina"] }
            ]}
          ],
          "scenery": [
            { "id": "rain", "name": "雨景", "aliases": ["Rain"] },
            { "id": "snow", "name": "雪景", "aliases": ["Snow"] }
          ],
          "items": {
            "100": { "workIds": ["genshin"], "characters": [{ "workId": "genshin", "characterId": "furina" }], "sceneryIds": ["rain"] },
            "101": { "workIds": ["genshin"], "sceneryIds": ["rain"] },
            "102": { "workIds": ["waves"], "characters": [{ "workId": "waves", "characterId": "jinhsi" }], "sceneryIds": ["snow"] }
          }
        }
        """);

        // Personal rules:
        // - Item 100: untouched (not in personal) -> inherits community
        // - Item 101: user explicitly classified as waves/shore -> must NOT be overwritten by community
        // - Item 102: user ONLY added CustomTags -> inherits community Work/Character/Scenery while keeping CustomTags
        var personal = ClassificationRules.Parse("""
        {
          "version": 1,
          "works": [
            { "id": "waves", "name": "鸣潮", "characters": [
              { "id": "shore", "name": "守岸人" }
            ]}
          ],
          "scenery": [],
          "items": {
            "101": { "workIds": ["waves"], "characters": [{ "workId": "waves", "characterId": "shore" }], "customTags": ["自用最爱"] },
            "102": { "customTags": ["低亮度"] }
          }
        }
        """);

        var combinedV1 = CommunityClassification.Combine(communityV1, personal, new CommunityLocalState { Enabled = true });
        var inputs = new[]
        {
            new ClassificationInput("p100", "100", "Untitled 100", null, "Scene", [], [], null, null),
            new ClassificationInput("p101", "101", "Untitled 101", null, "Scene", [], [], null, null),
            new ClassificationInput("p102", "102", "Untitled 102", null, "Scene", [], [], null, null),
            new ClassificationInput("p103", "103", "WuWa Jinhsi 4K", null, "Scene", [], [], null, null)
        };
        var idx1 = new ClassificationIndex(inputs, combinedV1);

        var genshin = new FacetKey(FacetKind.Work, "genshin");
        var furina = new FacetKey(FacetKind.Character, "genshin/furina");
        var waves = new FacetKey(FacetKind.Work, "waves");
        var jinhsi = new FacetKey(FacetKind.Character, "waves/jinhsi");
        var shore = new FacetKey(FacetKind.Character, "waves/shore");
        var rain = new FacetKey(FacetKind.Scenery, "rain");
        var snow = new FacetKey(FacetKind.Scenery, "snow");
        var favCustom = new FacetKey(FacetKind.Custom, "自用最爱");
        var dimCustom = new FacetKey(FacetKind.Custom, "低亮度");

        check(idx1.Matches("p100", [genshin, furina, rain])
            && idx1.GetTags("p100").Single(t => t.Key == genshin).Evidence == "社区分类库",
            "Untouched item inherits community v1 tags with community provenance");
        check(idx1.Matches("p101", [waves, shore, rain, favCustom]) && !idx1.Matches("p101", [genshin]),
            "Personal work/character overrides community while inheriting unset scenery and keeping custom tags");
        check(idx1.Matches("p102", [waves, jinhsi, snow, dimCustom])
            && idx1.GetTags("p102").Single(t => t.Key == waves).Evidence == "社区分类库",
            "Personal custom-only item inherits community objective classification without losing custom tags");
        check(idx1.Matches("p103", [waves, jinhsi]),
            "Community dictionary aliases classify titles even when user has personal rules");

        // Community v2 fixes item 100 from genshin/furina/rain -> waves/jinhsi/snow (no ghost tags!)
        var communityV2 = ClassificationRules.Parse("""
        {
          "version": 1,
          "works": [
            { "id": "waves", "name": "鸣潮", "aliases": ["WuWa"], "characters": [
              { "id": "jinhsi", "name": "今汐", "aliases": ["Jinhsi"] },
              { "id": "shore", "name": "守岸人", "aliases": ["Shorekeeper"] }
            ]},
            { "id": "genshin", "name": "原神", "aliases": ["Genshin"], "characters": [
              { "id": "furina", "name": "芙宁娜", "aliases": ["Furina"] }
            ]}
          ],
          "scenery": [
            { "id": "rain", "name": "雨景", "aliases": ["Rain"] },
            { "id": "snow", "name": "雪景", "aliases": ["Snow"] }
          ],
          "items": {
            "100": { "workIds": ["waves"], "characters": [{ "workId": "waves", "characterId": "jinhsi" }], "sceneryIds": ["snow"] },
            "101": { "workIds": ["genshin"], "sceneryIds": ["snow"] }
          }
        }
        """);

        var combinedV2 = CommunityClassification.Combine(communityV2, personal, new CommunityLocalState { Enabled = true });
        var idx2 = new ClassificationIndex(inputs, combinedV2);

        // Apply manual tag override on p100 removing snow
        idx2.ApplyTagOverrides("p100", new WallpaperTagOverrides([], [snow]));
        check(idx2.Matches("p100", [waves, jinhsi]) && !idx2.Matches("p100", [genshin]) && !idx2.Matches("p100", [furina])
            && !idx2.Matches("p100", [rain]) && !idx2.Matches("p100", [snow]),
            "Community v2 full replacement cleans old v1 ghost tags while preserving manual override removals");
        check(idx2.Matches("p101", [waves, shore, favCustom]) && !idx2.Matches("p101", [genshin]),
            "Community v2 update never overwrites personal classification on item 101");

        // Disabling community catalog cleanly reverts to personal-only rules
        var disabled = CommunityClassification.Combine(communityV2, personal, new CommunityLocalState { Enabled = false });
        var idxOff = new ClassificationIndex(inputs, disabled);
        check(!idxOff.Matches("p100", [waves]) && idxOff.Matches("p101", [waves, shore, favCustom]),
            "Disabling community catalog cleanly falls back to personal rules only");
    }

    private static void TestMergePatchSnapshottingAndCategoryRedirects(Action<bool, string> check)
    {
        var community = ClassificationRules.Parse("""
        {
          "version": 1,
          "works": [
            { "id": "arknights", "name": "明日方舟", "aliases": ["Arknights"], "characters": [
              { "id": "amiya", "name": "阿米娅", "aliases": ["Amiya"] }
            ]},
            { "id": "old-work", "name": "旧作品名", "aliases": ["OldWork"], "characters": [
              { "id": "hero", "name": "主角" }
            ]}
          ],
          "scenery": [
            { "id": "night", "name": "夜景", "aliases": ["Night"] }
          ],
          "items": {
            "200": { "workIds": ["old-work"], "characters": [{ "workId": "old-work", "characterId": "hero" }] }
          }
        }
        """);

        var emptyPersonal = new ClassificationRules(1, [], [], null);
        // AI patch references community-only work/character/scenery without re-declaring them
        const string aiPatch = """
        {
          "items": {
            "900": {
              "workIds": ["arknights"],
              "characters": [{ "workId": "arknights", "characterId": "amiya" }],
              "sceneryIds": ["night"]
            }
          }
        }
        """;

        var (mergedPersonal, summary) = CommunityClassification.MergePatchIntoPersonal(emptyPersonal, community, aiPatch);
        check(summary.UpsertedItems == 1
            && (mergedPersonal.Works?.Length ?? 0) == 1
            && mergedPersonal.Works![0].Id == "arknights"
            && (mergedPersonal.Scenery?.Length ?? 0) == 1
            && mergedPersonal.Items is { Count: 1 } && mergedPersonal.Items.ContainsKey("900")
            && !mergedPersonal.Items.ContainsKey("200"),
            "MergePatchIntoPersonal snapshots only referenced community definitions and keeps personal rules lean");
        // Must pass standalone validation even with zero community layer
        _ = ClassificationRules.Parse(mergedPersonal.ToJson());

        // Category merge redirect persists across community updates
        var oldKey = new FacetKey(FacetKind.Work, "old-work");
        var dstKey = new FacetKey(FacetKind.Work, "arknights");
        var seededPersonal = CommunityClassification.EnsureDefinitionsInPersonal(mergedPersonal, community, [oldKey, dstKey]);
        var afterMerge = seededPersonal.MergeCategory(oldKey, dstKey, keepSourceNameAsAlias: true);
        var stateWithRedirect = new CommunityLocalState { Enabled = true }.WithRedirect(oldKey, dstKey);
        var effectiveAfterUpdate = CommunityClassification.Combine(community, afterMerge, stateWithRedirect);
        check((effectiveAfterUpdate.Works ?? []).All(w => w.Id != "old-work")
            && effectiveAfterUpdate.Items!["200"].WorkIds!.Contains("arknights"),
            "Category merge redirect prevents merged community work from resurrecting on community updates");
    }

    private static void TestTolerantSanitizerAndDiagnostics(Action<bool, string> check)
    {
        var baseline = ClassificationRules.Parse("""
        {
          "version": 1,
          "works": [
            { "id": "wuthering-waves", "name": "鸣潮", "aliases": ["WuWa"], "characters": [
              { "id": "jinhsi", "name": "今汐", "aliases": ["Jinhsi"] }
            ]}
          ],
          "scenery": [{ "id": "rain", "name": "雨景" }]
        }
        """);

        // 1. Markdown-fenced delta with customTags, vision, empty custom-only item, poison alias, short char alias, explicit rj work
        const string messyInput = """
        Here is the AI result:
        ```json
        {
          "works": [
            { "id": "wuthering-waves", "name": "鸣潮", "aliases": ["4K", "Live2D", "鸣潮游戏"], "characters": [
              { "id": "rin", "name": "凛音", "aliases": ["Rin"] }
            ]},
            { "id": "rj01234567", "name": "地雷系榨精套餐" }
          ],
          "items": {
            "workshop:11111": {
              "workIds": ["wuthering-waves"],
              "characters": [{ "workId": "wuthering-waves", "characterId": "rin", "evidence": "seen in frame" }],
              "sceneryIds": ["rain"],
              "customTags": ["我的最爱", "上班用"],
              "vision": { "source": "local", "clue": "test" }
            },
            "22222": { "customTags": ["仅私人标签"] },
            "33333": { "workIds": ["rj01234567"] }
          }
        }
        ```
        """;

        var defaultKept = CommunityClassification.SanitizeAndValidate(messyInput, baseline);
        check(!defaultKept.HasErrors && defaultKept.FilteredExplicitAdultWorks == 0
            && (defaultKept.Rules.Works ?? []).Any(w => w.Id == "rj01234567")
            && defaultKept.Rules.Items is { Count: 2 },
            "Default community sanitization keeps all age ratings and works unless exclusion is opted in");

        var sanitized = CommunityClassification.SanitizeAndValidate(messyInput, baseline, excludeExplicitAdultWorks: true);
        check(!sanitized.HasErrors, "Messy markdown-fenced submission sanitizes without errors");
        check(sanitized.FilteredPoisonAliases >= 2, "Poison aliases like 4K/Live2D are stripped");
        check(sanitized.FilteredExplicitAdultWorks == 1 && (sanitized.Rules.Works ?? []).All(w => w.Id != "rj01234567"),
            "Explicit DLsite adult work is filtered out");
        check(sanitized.StrippedCustomTagItems == 2 && sanitized.DroppedEmptyItems == 2,
            "CustomTags are stripped and empty/blocked items are dropped");
        check(sanitized.Rules.Items is { Count: 1 } && sanitized.Rules.Items.ContainsKey("11111")
            && sanitized.Rules.Items["11111"].CustomTags is null && sanitized.Rules.Items["11111"].Vision is null,
            "Remaining item has clean Workshop ID and zero private fields");
        var rinChar = sanitized.Rules.Works!.Single(w => w.Id == "wuthering-waves").Characters!.Single(c => c.Id == "rin");
        check(rinChar.MatchWholeWords && sanitized.AutoGuardedShortAliases == 1,
            "2-3 letter Latin character alias automatically enables matchWholeWords");

        // 2. Rejects AI compact input file with actionable error code
        const string aiInputWrongFile = """
        { "version": 1, "format": "wallarchivist-ai-compact-v1", "ruleCatalog": {}, "entries": [] }
        """;
        var wrongResult = CommunityClassification.SanitizeAndValidate(aiInputWrongFile, baseline);
        check(wrongResult.HasErrors && wrongResult.Diagnostics.Any(d => d.Code == "ERR_INPUT_NOT_RESULT"),
            "AI compact input file is rejected with ERR_INPUT_NOT_RESULT");

        // 3. Tolerates WallpaperSharePack fallback and extracts only objective tags
        const string sharePackInput = """
        {
          "format": "wallarchivist-share-pack-v1",
          "version": 1,
          "title": "My Pack",
          "createdAt": "2026-12-12T00:00:00Z",
          "items": [
            {
              "workshopId": "55555",
              "title": "Secret Personal Title",
              "customDisplayName": "My Custom Name",
              "rating": "Everyone",
              "sizeBytes": 12345,
              "workIds": ["wuthering-waves"],
              "sceneryIds": ["rain"],
              "customTags": ["私人标签"]
            }
          ],
          "rules": {
            "version": 1,
            "works": [{ "id": "wuthering-waves", "name": "鸣潮" }],
            "scenery": [{ "id": "rain", "name": "雨景" }]
          }
        }
        """;
        var fromShare = CommunityClassification.SanitizeAndValidate(sharePackInput, baseline);
        check(!fromShare.HasErrors && fromShare.DetectedFormat == "share-pack"
            && fromShare.Rules.Items is { Count: 1 } && fromShare.Rules.Items["55555"].CustomTags is null
            && fromShare.Diagnostics.Any(d => d.Code == "INFO_EXTRACTED_FROM_SHARE_PACK"),
            "Wallpaper share pack is safely downgraded into an objective community submission");
    }

    private static void TestMultiSubmissionBuildAndConflictResolution(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-community-build-");
        try
        {
            string subDir = Path.Combine(tempDir.FullName, "submissions");
            Directory.CreateDirectory(subDir);

            // Submission 1: topic placeholder on 700, genshin on 701, arknights on 702
            File.WriteAllText(Path.Combine(subDir, "2026-12-10-a.json"), """
            {
              "version": 1,
              "works": [
                { "id": "topic-anime-characters", "name": "题材 · 动漫人物" },
                { "id": "genshin", "name": "原神" },
                { "id": "arknights", "name": "明日方舟" }
              ],
              "scenery": [{ "id": "rain", "name": "雨景" }],
              "items": {
                "700": { "workIds": ["topic-anime-characters"] },
                "701": { "workIds": ["genshin"] },
                "702": { "workIds": ["arknights"] }
              }
            }
            """, new UTF8Encoding(false));

            // Submission 2: specific IP (arknights) on 700 (beats topic-*), arknights on 701 (conflict!)
            File.WriteAllText(Path.Combine(subDir, "2026-12-11-b.json"), """
            {
              "version": 1,
              "works": [
                { "id": "arknights", "name": "明日方舟" },
                { "id": "genshin", "name": "原神" }
              ],
              "items": {
                "700": { "workIds": ["arknights"] },
                "701": { "workIds": ["arknights"] }
              }
            }
            """, new UTF8Encoding(false));

            // Submission 3: arknights on 701 -> arknights wins 2-to-1 majority over genshin!
            File.WriteAllText(Path.Combine(subDir, "2026-12-12-c.json"), """
            {
              "version": 1,
              "works": [{ "id": "arknights", "name": "明日方舟" }],
              "items": {
                "701": { "workIds": ["arknights"] }
              }
            }
            """, new UTF8Encoding(false));

            // Maintainer override forces 702 to genshin without conflict warning
            File.WriteAllText(Path.Combine(tempDir.FullName, "overrides.json"), """
            {
              "version": 1,
              "works": [{ "id": "genshin", "name": "原神" }],
              "items": {
                "702": { "workIds": ["genshin"] }
              }
            }
            """, new UTF8Encoding(false));

            var report = CommunityClassification.BuildCommunityPack(tempDir.FullName, "2026.12.12.9", 9);
            check(!report.HasErrors && report.SubmissionFiles == 3, "Multi-submission community build succeeds");
            check(report.Pack.Items!["700"].WorkIds!.SequenceEqual(["arknights"]),
                "Specific IP work beats generic topic-* placeholder without losing accuracy");
            check(report.Pack.Items!["701"].WorkIds!.SequenceEqual(["arknights"])
                && report.ConflictItems == 1
                && report.Diagnostics.Any(d => d.Code == "WARN_ITEM_CONFLICT" && d.Message.Contains("701")),
                "Competing real IP votes resolve by majority and emit WARN_ITEM_CONFLICT");
            check(report.Pack.Items!["702"].WorkIds!.SequenceEqual(["genshin"]),
                "Maintainer overrides.json takes authoritative precedence");
            check(CommunityClassification.ComputeSha256(report.PackJson) == report.Manifest.Sha256
                && report.Manifest.ItemCount == 3 && report.Manifest.Version == "2026.12.12.9",
                "Manifest SHA-256 and counts match serialized community pack");

            string manifest = Path.Combine(tempDir.FullName, "manifest.json");
            string pack = Path.Combine(tempDir.FullName, report.Manifest.PackFile);
            File.WriteAllText(pack, "previous pack");
            string[] invalidManifests = ["{", "null", "{}", """{"revision":0}""", """{"revision":-1}""", """{"revision":2147483647}"""];
            var (stdout, stderr) = (Console.Out, Console.Error);
            using var output = new StringWriter();
            try
            {
                Console.SetOut(output);
                Console.SetError(output);
                foreach (string invalid in invalidManifests)
                {
                    File.WriteAllText(manifest, invalid);
                    check(CommunityCli.TryHandle(["--build-community", tempDir.FullName], out int code)
                        && code == 1 && File.ReadAllText(manifest) == invalid && File.ReadAllText(pack) == "previous pack",
                        $"Community build refuses to overwrite an invalid or exhausted revision ({invalid})");
                }

                File.WriteAllText(manifest, CommunityClassification.SerializeCanonical(report.Manifest));
                check(CommunityCli.TryHandle(["--build-community", tempDir.FullName], out int success)
                    && success == 0
                    && JsonSerializer.Deserialize<CommunityPackManifest>(File.ReadAllText(manifest), ClassificationRules.JsonOptions)?.Revision == 10,
                    $"Community build advances revision 9 to 10. {output}");
            }
            finally
            {
                Console.SetOut(stdout);
                Console.SetError(stderr);
            }
        }
        finally
        {
            if (tempDir.Exists) tempDir.Delete(recursive: true);
        }
    }

    private static void TestCommunityStorePersistenceAndReset(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-community-store-");
        try
        {
            string bundledPath = Path.Combine(tempDir.FullName, "bundled.json");
            File.WriteAllText(bundledPath, """{"version":1,"works":[{"id":"base","name":"内置"}],"scenery":[]}""", new UTF8Encoding(false));
            var store = new ClassificationStore(tempDir.FullName, bundledPath);

            var initial = store.ReadCommunityLayer();
            check(initial.State.Enabled && !initial.HasDownloadedPack && initial.Rules.Works!.Single().Id == "base",
                "Community store falls back to bundled baseline before any online download");

            string downloadedJson = """{"version":1,"works":[{"id":"remote","name":"在线"}],"scenery":[]}""";
            string savedSha = store.SaveCommunityPack(downloadedJson, new CommunityLocalState
            {
                Enabled = true,
                InstalledVersion = "2026.12.12.2",
                InstalledRevision = 2,
                Source = "online"
            });
            var loaded = store.ReadCommunityLayer();
            check(loaded.HasDownloadedPack && loaded.Sha256 == savedSha
                && loaded.Rules.Works!.Single().Id == "remote" && loaded.State.InstalledVersion == "2026.12.12.2",
                "Community store persists downloaded pack and metadata atomically");

            bool rejectedEmpty = false;
            try { store.SaveCommunityPack("""{"version":1,"works":[],"scenery":[]}""", loaded.State); }
            catch (InvalidDataException) { rejectedEmpty = true; }
            check(rejectedEmpty && store.ReadCommunityLayer().Sha256 == savedSha,
                "An empty import cannot replace a previously downloaded catalog");

            store.SaveCommunityState(loaded.State with { Enabled = false });
            var disabled = store.ReadCommunityLayer();
            var inactive = CommunityClassification.Combine(disabled.Rules, null, disabled.State);
            check(!disabled.State.Enabled && inactive.Works is not { Length: > 0 },
                "Disabled community data stays out of the effective index");
            var merged = CommunityClassification.MergeDeltaIntoCommunity(disabled.Rules, initial.Rules);
            check(disabled.HasDownloadedPack && disabled.Sha256 == savedSha &&
                merged.Works!.Select(work => work.Id).ToHashSet().SetEquals(["remote", "base"]),
                "A delta imported while disabled preserves the downloaded community baseline");

            store.ResetCommunityToBundled();
            var reset = store.ReadCommunityLayer();
            check(!reset.HasDownloadedPack && reset.Rules.Works!.Single().Id == "base",
                "Resetting community catalog restores bundled baseline cleanly");

            string canonical = CommunityClassification.SerializeCanonical(initial.Rules);
            File.WriteAllText(bundledPath, canonical.Replace("\n", "\r\n"), new UTF8Encoding(true));
            check(store.ReadCommunityLayer().Sha256 == CommunityClassification.ComputeSha256(canonical),
                "Windows checkout line endings do not trigger a false community update");
        }
        finally
        {
            if (tempDir.Exists) tempDir.Delete(recursive: true);
        }
    }

    private static void TestCompactCodesGzipAndDeltaMerge(Action<bool, string> check)
    {
        var baseCommunity = ClassificationRules.Parse("""
        {
          "version": 1,
          "works": [{ "id": "genshin", "name": "原神", "aliases": ["Genshin"] }],
          "scenery": [{ "id": "rain", "name": "雨景" }],
          "items": {
            "1001": { "workIds": ["genshin"], "sceneryIds": ["rain"] }
          }
        }
        """);

        var weeklyDelta = ClassificationRules.Parse("""
        {
          "version": 1,
          "works": [
            { "id": "waves", "name": "鸣潮", "aliases": ["WuWa"], "characters": [
              { "id": "jinhsi", "name": "今汐", "aliases": ["Jinhsi"] }
            ]}
          ],
          "scenery": [],
          "items": {
            "2002": { "workIds": ["waves"], "characters": [{ "workId": "waves", "characterId": "jinhsi" }] }
          }
        }
        """);

        string deltaCode = CommunityClassification.EncodeCompactCode(weeklyDelta, isDelta: true);
        string fullCode = CommunityClassification.EncodeCompactCode(weeklyDelta, isDelta: false);
        string submission = CommunityClassification.SerializeCanonical(new CommunitySubmissionEnvelope(
            CommunitySubmissionEnvelope.CurrentFormat, DateTimeOffset.UtcNow, null, null, weeklyDelta));
        check(CommunityClassification.InspectImport(submission, baseCommunity).Merge
            && CommunityClassification.InspectImport(deltaCode, baseCommunity).Merge
            && CommunityClassification.InspectImport("""{"items":{"333":{"workIds":["genshin"]}}}""", baseCommunity).Merge
            && !CommunityClassification.InspectImport(fullCode, baseCommunity).Merge
            && !CommunityClassification.InspectImport(weeklyDelta.ToJson(), baseCommunity).Merge,
            "Contributions, deltas and partial references merge while full packs replace");
        string noisyComment = $"本周刚整理的鸣潮壁纸，整条复制进软件导入就行：{deltaCode} 拿走不谢！";

        check(CommunityClassification.TryExtractCompactCode(noisyComment, out string decodedJson, out bool isDelta)
            && isDelta && decodedJson.Contains("2002"),
            "Compact delta code extracts cleanly from noisy comment text");

        var sanitizedFromComment = CommunityClassification.SanitizeAndValidate(noisyComment, baselineCatalog: baseCommunity);
        check(!sanitizedFromComment.HasErrors
            && sanitizedFromComment.Diagnostics.Any(d => d.Code == "INFO_DECODED_COMPACT_CODE"),
            "Sanitizer decodes embedded compact comment code automatically");

        var mergedCommunity = CommunityClassification.MergeDeltaIntoCommunity(baseCommunity, sanitizedFromComment.Rules);
        check(mergedCommunity.Items is { Count: 2 }
            && mergedCommunity.Items.ContainsKey("1001")
            && mergedCommunity.Items.ContainsKey("2002")
            && (mergedCommunity.Works?.Length ?? 0) == 2,
            "Merging incremental comment code into community layer preserves existing items");

        // Submitting a full library against existing community baseline skips identical items and keeps only new/improved ones
        const string mixedWithUnchanged = """
        {
          "version": 1,
          "works": [
            { "id": "genshin", "name": "原神" },
            { "id": "waves", "name": "鸣潮", "characters": [{ "id": "jinhsi", "name": "今汐" }] }
          ],
          "scenery": [{ "id": "rain", "name": "雨景" }],
          "items": {
            "1001": { "workIds": ["genshin"], "sceneryIds": ["rain"] },
            "2002": { "workIds": ["waves"], "characters": [{ "workId": "waves", "characterId": "jinhsi" }], "sceneryIds": ["rain"] },
            "3003": { "workIds": ["genshin"] }
          }
        }
        """;
        var diffed = CommunityClassification.SanitizeAndValidate(mixedWithUnchanged, baselineCatalog: mergedCommunity);
        check(!diffed.HasErrors && diffed.SkippedUnchangedItems == 1
            && diffed.Rules.Items is { Count: 2 }
            && !diffed.Rules.Items.ContainsKey("1001")
            && diffed.Rules.Items.ContainsKey("2002")
            && diffed.Rules.Items.ContainsKey("3003")
            && diffed.Diagnostics.Any(d => d.Code == "INFO_SKIPPED_UNCHANGED_ITEMS"),
            "Sanitizer deduplicates items identical to community baseline while preserving modified and new items");

        check(CommunityClassification.TryExtractDirectUrl("最新社区包直链：https://cdn.jsdelivr.net/gh/a/b/community-classification.json。", out string url)
            && url == "https://cdn.jsdelivr.net/gh/a/b/community-classification.json",
            "Direct HTTPS JSON URL extracts cleanly from comment text");

        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-gz-");
        try
        {
            string gzPath = Path.Combine(tempDir.FullName, "pack.json.gz");
            byte[] rawBytes = Encoding.UTF8.GetBytes(baseCommunity.ToJson());
            using (var fs = File.Create(gzPath))
            using (var gz = new System.IO.Compression.GZipStream(fs, System.IO.Compression.CompressionLevel.Optimal))
                gz.Write(rawBytes, 0, rawBytes.Length);

            string loadedFromGz = CommunityClassification.ReadCommunityFileText(gzPath);
            check(ClassificationRules.Parse(loadedFromGz).Items!.ContainsKey("1001"),
                "Offline .json.gz community pack decompresses and parses cleanly");
        }
        finally
        {
            if (tempDir.Exists) tempDir.Delete(recursive: true);
        }
    }

    private static void TestOnboardingNeverRepeats(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-onboarding-");
        try
        {
            check(!OnboardingState.HasSeen(tempDir.FullName), "Fresh profile has not seen onboarding yet");
            check(OnboardingState.TryClaimFirstRun(tempDir.FullName), "First launch claims onboarding once");
            check(OnboardingState.HasSeen(tempDir.FullName), "Onboarding marker is persisted immediately");
            check(!OnboardingState.TryClaimFirstRun(tempDir.FullName), "Second launch never auto-triggers onboarding again");
        }
        finally
        {
            if (tempDir.Exists) tempDir.Delete(recursive: true);
        }
    }
}
