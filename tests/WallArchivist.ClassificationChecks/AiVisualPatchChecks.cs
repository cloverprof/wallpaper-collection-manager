using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class AiVisualPatchChecks
{
    internal static void Run(Action<bool, string> check)
    {
        CheckValidationAndNormalization(check);
        CheckPartialLockSurvivesAllRescans(check);
        CheckUnlockSemanticsAndFullUnlock(check);
        CheckUnscannedWallpaperOverrideThenBackfill(check);
        CheckLegacyRoundTripOmitsDefaultLock(check);
        CheckMergePatchWithVisualsAndCommunitySanitize(check);
        CheckStandardCustomTagsSearchAndSmartSet(check);
    }

    private static void CheckValidationAndNormalization(Action<bool, string> check)
    {
        // Valid full visual override with duplicates (deduplicated cleanly)
        const string validJson = """
        {
          "version": 1,
          "items": {
            "123456": {
              "visual": {
                "styleScales": ["anime-fresh", "urban-city", "anime-fresh"],
                "colorTones": ["blue", "blue"],
                "brightness": "dark",
                "complexity": "moderate",
                "lock": true
              }
            }
          }
        }
        """;
        var parsed = ClassificationRules.Parse(validJson);
        var (merged, summary) = CommunityClassification.MergePatchIntoPersonal(
            new ClassificationRules(1, [], [], null), null, validJson);
        check(parsed.Items?["123456"].Visual is not null
            && summary.VisualOverrides == 1
            && summary.UpsertedItems == 0
            && summary.HasChanges
            && merged.Items?["123456"].Visual?.StyleScales?.SequenceEqual(["anime-fresh", "urban-city"]) == true
            && merged.Items?["123456"].Visual?.ColorTones?.SequenceEqual(["blue"]) == true,
            "Valid visual-only patch parses, counts VisualOverrides accurately, marks HasChanges, and deduplicates IDs");

        // Explicit unclassified and empty array are valid
        const string edgeValidJson = """
        {
          "version": 1,
          "items": {
            "123457": {
              "visual": {
                "styleScales": ["unclassified"],
                "colorTones": []
              }
            }
          }
        }
        """;
        var (_, edgeSummary) = CommunityClassification.MergePatchIntoPersonal(
            new ClassificationRules(1, [], [], null), null, edgeValidJson);
        check(edgeSummary.VisualOverrides == 1 && edgeSummary.HasChanges,
            "Visual patch accepts explicit 'unclassified' and empty array clear values");

        // Invalid IDs / typos / wrong casing / blanks must fail loudly
        string[] invalidPayloads =
        [
            """{"version":1,"items":{"1":{"visual":{"styleScales":["not-a-style"]}}}}""",
            """{"version":1,"items":{"1":{"visual":{"styleScales":["Anime-Fresh"]}}}}""",
            """{"version":1,"items":{"1":{"visual":{"styleScales":[""]}}}}""",
            """{"version":1,"items":{"1":{"visual":{"colorTones":["cobalt"]}}}}""",
            """{"version":1,"items":{"1":{"visual":{"colorTones":["Blue"]}}}}""",
            """{"version":1,"items":{"1":{"visual":{"brightness":"super-bright"}}}}""",
            """{"version":1,"items":{"1":{"visual":{"brightness":" "}}}}""",
            """{"version":1,"items":{"1":{"visual":{"complexity":"extreme"}}}}"""
        ];
        foreach (string bad in invalidPayloads)
        {
            bool parseRejected = ThrowsInvalidData(() => ClassificationRules.Parse(bad));
            bool mergeRejected = ThrowsInvalidData(() => CommunityClassification.MergePatchIntoPersonal(
                new ClassificationRules(1, [], [], null), null, bad));
            check(parseRejected && mergeRejected, $"Invalid visual taxonomy payload rejected by Parse & Merge: {bad}");
        }
    }

    private static void CheckPartialLockSurvivesAllRescans(Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wallarchivist-visual-lock-");
        try
        {
            string img = Path.Combine(temp.FullName, "cover.bin");
            File.WriteAllBytes(img, [1, 2, 3, 4]);
            var stamp = DesktopWallpaperResolver.ReadFileStamp(img);

            var index = new VisualStyleIndex(temp.FullName);
            index.UpsertBatch([
                new("workshop:3001", new VisualStyleEntry
                {
                    ColorTones = ["red"],
                    Brightness = "bright",
                    Complexity = "minimal",
                    StyleScales = ["urban-city"],
                    PreviewWriteTicks = stamp.WriteTicks,
                    PreviewLength = stamp.Length,
                    AnalyzerVersion = VisualStyleIndex.CurrentAnalyzerVersion,
                    HasSemantic = true
                })
            ]);

            // Omit "lock" -> defaults to lock: true ONLY for provided subfield (styleScales)
            int changed = index.ApplyVisualOverrides([
                new("workshop:3001", new ItemVisualPatch(StyleScales: ["anime-fresh", "high-fantasy"]))
            ]);
            check(changed == 1
                && index.TryGet("workshop:3001", out var afterOverride)
                && afterOverride.LockedFields == VisualStyleFieldLock.StyleScales
                && afterOverride.StyleScales.SequenceEqual(["anime-fresh", "high-fantasy"])
                && afterOverride.ColorTones.SequenceEqual(["red"])
                && afterOverride.Brightness == "bright"
                && afterOverride.Complexity == "minimal",
                "Partial visual patch locks only styleScales by default and leaves pixel fields untouched");

            // Simulate forced rescan, preview file change, and AnalyzerVersion bump via UpsertBatch
            index.UpsertBatch([
                new("workshop:3001", new VisualStyleEntry
                {
                    ColorTones = ["blue"],
                    Brightness = "dark",
                    Complexity = "intricate",
                    StyleScales = ["photorealistic"],
                    PreviewWriteTicks = stamp.WriteTicks + 500,
                    PreviewLength = stamp.Length + 12,
                    AnalyzerVersion = VisualStyleIndex.CurrentAnalyzerVersion + 1,
                    HasSemantic = true
                })
            ]);
            check(index.TryGet("workshop:3001", out var afterRescan)
                && afterRescan.StyleScales.SequenceEqual(["anime-fresh", "high-fantasy"])
                && afterRescan.LockedFields == VisualStyleFieldLock.StyleScales
                && afterRescan.ColorTones.SequenceEqual(["blue"])
                && afterRescan.Brightness == "dark"
                && afterRescan.Complexity == "intricate"
                && afterRescan.PreviewWriteTicks == stamp.WriteTicks + 500
                && afterRescan.PreviewLength == stamp.Length + 12
                && afterRescan.AnalyzerVersion == VisualStyleIndex.CurrentAnalyzerVersion + 1,
                "Rescan / AnalyzerVersion bump preserves locked styleScales while refreshing unlocked fields and stamps");

            // Also verify real VisualVibeScanner forceRescan=true path preserves locked fields
            string noModels = Path.Combine(temp.FullName, "no-models");
            using var encoder = new LocalVisualClassifier(noModels, TimeSpan.FromMilliseconds(50));
            var pixelClassifier = new VisualVibeClassifier(encoder, noModels);
            var report = VisualVibeScanner.ScanAsync(
                [new VisualVibeCandidate("workshop:3001", img)],
                index,
                pixelClassifier,
                (_, _) => Task.FromResult<(int, int, byte[])?>((64, 64, MakeSolid(64, 64, 24, 192, 92))),
                forceRescan: true).GetAwaiter().GetResult();
            check(report.ScannedCount == 1
                && index.TryGet("workshop:3001", out var afterForced)
                && afterForced.StyleScales.SequenceEqual(["anime-fresh", "high-fantasy"])
                && afterForced.ColorTones.SequenceEqual(["green"])
                && afterForced.HasSemantic,
                "VisualVibeScanner forceRescan preserves locked styleScales and HasSemantic while updating pixel tone");

            // Verify lock flags survive disk reload
            var reloaded = new VisualStyleIndex(temp.FullName);
            check(reloaded.TryGet("workshop:3001", out var fromDisk)
                && fromDisk.LockedFields == VisualStyleFieldLock.StyleScales
                && fromDisk.StyleScales.SequenceEqual(["anime-fresh", "high-fantasy"]),
                "LockedFields and overridden visual values persist atomically across VisualStyleIndex reload");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void CheckUnlockSemanticsAndFullUnlock(Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wallarchivist-visual-unlock-");
        try
        {
            var index = new VisualStyleIndex(temp.FullName);
            index.ApplyVisualOverrides([
                new("workshop:4001", new ItemVisualPatch(
                    StyleScales: ["chinese-ink"],
                    ColorTones: ["ivory"],
                    Brightness: "bright",
                    Complexity: "minimal"))
            ]);
            check(index.TryGet("workshop:4001", out var locked) && locked.LockedFields == VisualStyleFieldLock.All,
                "Providing all four visual fields without lock sets LockedFields.All");

            // Unlock only styleScales -> clears StyleScales lock, resets AnalyzerVersion=0 for next scan, keeps other 3 locks
            index.ApplyVisualOverrides([
                new("workshop:4001", new ItemVisualPatch(StyleScales: ["chinese-ink"], Lock: false))
            ]);
            check(index.TryGet("workshop:4001", out var partialUnlocked)
                && !partialUnlocked.IsLocked(VisualStyleFieldLock.StyleScales)
                && partialUnlocked.IsLocked(VisualStyleFieldLock.ColorTones)
                && partialUnlocked.IsLocked(VisualStyleFieldLock.Brightness)
                && partialUnlocked.IsLocked(VisualStyleFieldLock.Complexity)
                && partialUnlocked.AnalyzerVersion == 0,
                "lock:false with subfield unlocks only that field and marks entry ready for incremental rescan");

            index.UpsertBatch([
                new("workshop:4001", new VisualStyleEntry
                {
                    ColorTones = ["red"],
                    Brightness = "dark",
                    Complexity = "intricate",
                    StyleScales = ["dark-gothic"],
                    PreviewWriteTicks = 10,
                    PreviewLength = 20,
                    AnalyzerVersion = VisualStyleIndex.CurrentAnalyzerVersion,
                    HasSemantic = true
                })
            ]);
            check(index.TryGet("workshop:4001", out var afterPartialScan)
                && afterPartialScan.StyleScales.SequenceEqual(["dark-gothic"])
                && afterPartialScan.ColorTones.SequenceEqual(["ivory"])
                && afterPartialScan.Brightness == "bright"
                && afterPartialScan.Complexity == "minimal",
                "Rescan updates unlocked styleScales while keeping still-locked colorTones/brightness/complexity");

            // {"lock": false} with no subfields unlocks all fields
            index.ApplyVisualOverrides([
                new("workshop:4001", new ItemVisualPatch(Lock: false))
            ]);
            check(index.TryGet("workshop:4001", out var allUnlocked)
                && allUnlocked.LockedFields == VisualStyleFieldLock.None
                && allUnlocked.AnalyzerVersion == 0,
                "lock:false with no subfields unlocks all four visual fields");

            index.UpsertBatch([
                new("workshop:4001", new VisualStyleEntry
                {
                    ColorTones = ["purple"],
                    Brightness = "balanced",
                    Complexity = "moderate",
                    StyleScales = ["scifi-mecha"],
                    PreviewWriteTicks = 30,
                    PreviewLength = 40,
                    AnalyzerVersion = VisualStyleIndex.CurrentAnalyzerVersion,
                    HasSemantic = true
                })
            ]);
            check(index.TryGet("workshop:4001", out var fullyUpdated)
                && fullyUpdated.ColorTones.SequenceEqual(["purple"])
                && fullyUpdated.Brightness == "balanced"
                && fullyUpdated.Complexity == "moderate"
                && fullyUpdated.StyleScales.SequenceEqual(["scifi-mecha"]),
                "After full unlock, next rescan freely overwrites every visual dimension");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void CheckUnscannedWallpaperOverrideThenBackfill(Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wallarchivist-visual-unscanned-");
        try
        {
            string img = Path.Combine(temp.FullName, "unscanned.bin");
            File.WriteAllBytes(img, [9, 8, 7, 6]);
            var stamp = DesktopWallpaperResolver.ReadFileStamp(img);

            var index = new VisualStyleIndex(temp.FullName);
            int applied = index.ApplyVisualOverrides([
                new("workshop:5001", new ItemVisualPatch(StyleScales: ["anime-fresh"]))
            ]);
            check(applied == 1
                && index.TryGet("workshop:5001", out var preScan)
                && preScan.StyleScales.SequenceEqual(["anime-fresh"])
                && preScan.LockedFields == VisualStyleFieldLock.StyleScales
                && preScan.HasSemantic
                && !index.IsUpToDate("workshop:5001", stamp.WriteTicks, stamp.Length, requireSemantic: true),
                "Override on unscanned wallpaper creates locked entry immediately and stays pending for pixel backfill");

            // Immediately visible in ClassificationIndex across all 4 visual facets
            var rules = new ClassificationRules(1, [], [], null);
            var inputs = new[] { new ClassificationInput("p5001", "5001", "No Title", null, "scene", [], [], "a", "A") };
            var classIndex = new ClassificationIndex(inputs, rules, index.Snapshot());
            check(classIndex.Matches("p5001", [new FacetKey(FacetKind.StyleScale, "anime-fresh")])
                && classIndex.Options(FacetKind.ColorTone, ["p5001"], []).Any(o => o.Key.Id == VisualStyleTaxonomy.UnclassifiedId)
                && classIndex.Options(FacetKind.Brightness, ["p5001"], []).Any(o => o.Key.Id == "balanced")
                && classIndex.Options(FacetKind.Complexity, ["p5001"], []).Any(o => o.Key.Id == "moderate"),
                "Unscanned overridden wallpaper appears immediately in StyleScale, ColorTone, Brightness, and Complexity facets");

            // Subsequent small-model scan fills pixel fields without touching locked styleScales
            string noModels = Path.Combine(temp.FullName, "no-models");
            using var encoder = new LocalVisualClassifier(noModels, TimeSpan.FromMilliseconds(50));
            var pixelClassifier = new VisualVibeClassifier(encoder, noModels);
            var report = VisualVibeScanner.ScanAsync(
                [new VisualVibeCandidate("workshop:5001", img)],
                index,
                pixelClassifier,
                (_, _) => Task.FromResult<(int, int, byte[])?>((64, 64, MakeSolid(64, 64, 16, 40, 128)))).GetAwaiter().GetResult();
            check(report.ScannedCount == 1
                && index.TryGet("workshop:5001", out var backfilled)
                && backfilled.StyleScales.SequenceEqual(["anime-fresh"])
                && backfilled.ColorTones.SequenceEqual(["blue"])
                && backfilled.Brightness == "dark"
                && index.IsUpToDate("workshop:5001", stamp.WriteTicks, stamp.Length, requireSemantic: true),
                "Incremental scan backfills unlocked pixel stats for pre-locked unscanned wallpaper and marks it up-to-date");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void CheckLegacyRoundTripOmitsDefaultLock(Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wallarchivist-visual-legacy-lock-");
        try
        {
            string filePath = Path.Combine(temp.FullName, VisualStyleIndex.FileName);
            File.WriteAllText(filePath, """
            {
              "version": 2,
              "entries": {
                "workshop:6001": {
                  "colorTones": ["cyan"],
                  "brightness": "bright",
                  "complexity": "minimal",
                  "styleScales": ["nature-ecology"],
                  "previewWriteTicks": 123,
                  "previewLength": 456,
                  "analyzerVersion": 2,
                  "hasSemantic": true
                }
              }
            }
            """);
            var index = new VisualStyleIndex(temp.FullName);
            check(index.Count == 1
                && index.TryGet("workshop:6001", out var entry)
                && entry.LockedFields == VisualStyleFieldLock.None,
                "Legacy v2 visual-style-index.json without lockedFields loads losslessly with LockedFields.None");

            index.Save();
            string savedJson = File.ReadAllText(filePath);
            check(!savedJson.Contains("lockedFields", StringComparison.OrdinalIgnoreCase),
                "Default LockedFields.None is omitted from persisted JSON for backward compatibility");

            index.ApplyVisualOverrides([new("workshop:6001", new ItemVisualPatch(ColorTones: ["blue"]))]);
            string lockedJson = File.ReadAllText(filePath);
            check(lockedJson.Contains("\"lockedFields\":1", StringComparison.Ordinal),
                "LockedFields bitmask serializes cleanly when non-zero");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void CheckMergePatchWithVisualsAndCommunitySanitize(Action<bool, string> check)
    {
        var personal = new ClassificationRules(1, [], [], null);
        const string mixedPatch = """
        {
          "version": 1,
          "works": [{ "id": "sample-ip", "name": "示例IP" }],
          "items": {
            "7001": {
              "workIds": ["sample-ip"],
              "customTags": ["左侧留白", "全年龄"],
              "visual": { "styleScales": ["anime-fresh"] }
            },
            "7002": {
              "visual": { "colorTones": ["purple"], "brightness": "dark" }
            }
          }
        }
        """;

        var (cleanedPersonal, summary, visuals) = CommunityClassification.MergePatchWithVisuals(personal, null, mixedPatch);
        check(summary.AddedWorks == 1
            && summary.UpsertedItems == 1
            && summary.VisualOverrides == 2
            && visuals.Length == 2
            && cleanedPersonal.Items?.Count == 1
            && cleanedPersonal.Items.ContainsKey("7001")
            && cleanedPersonal.Items["7001"].Visual is null
            && !cleanedPersonal.Items.ContainsKey("7002")
            && !cleanedPersonal.ToJson().Contains("\"visual\"", StringComparison.OrdinalIgnoreCase),
            "MergePatchWithVisuals separates visual overrides from personal rules and drops visual-only empty item shells");

        // Community sanitization must strip both customTags and visual without errors
        var sanitized = CommunityClassification.SanitizeAndValidate(mixedPatch);
        check(!sanitized.HasErrors
            && sanitized.StrippedCustomTagItems == 1
            && sanitized.StrippedEvidenceCount >= 2
            && sanitized.DroppedEmptyItems == 1
            && sanitized.Rules.Items?.Count == 1
            && sanitized.Rules.Items["7001"].CustomTags is null
            && sanitized.Rules.Items["7001"].Visual is null
            && !sanitized.Rules.ToJson().Contains("\"visual\"", StringComparison.OrdinalIgnoreCase),
            "Community sanitize strips personal customTags and visual overrides cleanly without errors");

        // Also ensure community validation passes even with visual patch stripped
        string rawSanitizedJson = sanitized.Rules.ToJson();
        using var doc = JsonDocument.Parse(rawSanitizedJson);
        check(!doc.RootElement.GetProperty("items").GetProperty("7001").TryGetProperty("visual", out _),
            "Sanitized community JSON never leaks personal visual overrides");

        // Symmetry: ExtractAndStripVisualOverrides keeps rating-only items, and ExtractAndStripRatingOverrides keeps visual-only items.
        const string ratingAndVisualPatch = """
        {
          "version": 1,
          "items": {
            "7101": {
              "rating": "mild",
              "ratingBasis": "cover",
              "visual": { "styleScales": ["anime-fresh"] }
            },
            "7102": {
              "rating": "nsfw",
              "ratingBasis": "full"
            }
          }
        }
        """;
        var parsedMixed = ClassificationRules.Parse(ratingAndVisualPatch);
        var (afterVisualStrip, strippedVisuals) = parsedMixed.ExtractAndStripVisualOverrides();
        check(strippedVisuals.Length == 1
            && afterVisualStrip.Items is { Count: 2 }
            && afterVisualStrip.Items["7101"].Visual is null
            && afterVisualStrip.Items["7101"].HasRatingOverride
            && afterVisualStrip.Items["7102"].HasRatingOverride,
            "ExtractAndStripVisualOverrides preserves rating-only items and rating fields symmetrically");
        var (afterRatingStrip, strippedRatings) = afterVisualStrip.ExtractAndStripRatingOverrides();
        check(strippedRatings.Length == 2 && (afterRatingStrip.Items is null || afterRatingStrip.Items.Count == 0),
            "ExtractAndStripRatingOverrides strips preserved ratings leaving no empty shells");

        // MergePatchWithOverrides handles visual + rating together with a single parse of rawText.
        var (mergedCleaned, mergedSummary, mergedVisuals, mergedRatings) =
            CommunityClassification.MergePatchWithOverrides(personal, null, ratingAndVisualPatch);
        check(mergedSummary.VisualOverrides == 1
            && mergedSummary.RatingOverrides == 2
            && mergedVisuals.Length == 1
            && mergedRatings.Length == 2
            && (mergedCleaned.Items is null || mergedCleaned.Items.Count == 0),
            "MergePatchWithOverrides extracts both visual and rating overrides in one parse pass");
    }

    private static void CheckStandardCustomTagsSearchAndSmartSet(Action<bool, string> check)
    {
        const string patch = """
        {
          "version": 1,
          "items": {
            "8001": {
              "customTags": ["左侧留白", "全年龄", "雨天", "校服", "水面反射"]
            },
            "8002": {
              "customTags": ["居中满屏", "工作场所不宜", "R-18", "泳装", "夜景霓虹"]
            }
          }
        }
        """;
        var rules = ClassificationRules.Parse(patch);
        var inputs = new[]
        {
            new ClassificationInput("p8001", "8001", "Rainy Campus", null, "scene", [], [], "a", "A"),
            new ClassificationInput("p8002", "8002", "Warning Poster", null, "image", [], [], "b", "B")
        };
        var index = new ClassificationIndex(inputs, rules);

        WallpaperSearchContext Ctx(string path, string wid, string title) => new(
            new WallpaperInfo { ProjectJsonPath = path, WorkshopId = wid, Title = title },
            index, [], TextKey.Normalize, false, false, false, 0);

        var c1 = Ctx("p8001", "8001", "Rainy Campus");
        var c2 = Ctx("p8002", "8002", "Warning Poster");

        check(WallpaperSearchQuery.Parse("tag:左侧留白 tag:全年龄 tag:雨天 tag:校服 tag:水面反射").Matches(c1)
            && !WallpaperSearchQuery.Parse("tag:左侧留白").Matches(c2)
            && WallpaperSearchQuery.Parse("tag:工作场所不宜 -tag:全年龄").Matches(c2)
            && !WallpaperSearchQuery.Parse("tag:工作场所不宜").Matches(c1),
            "Standard 4-group objective customTags match accurately via tag: queries and negation");

        var smartQuery = SmartSetQuery.Normalize(new SmartSetQuery(
            Folders: [],
            Groupings: [],
            CommittedTokens: ["tag:左侧留白", "tag:全年龄", "-tag:工作场所不宜", "-tag:R-18"],
            FolderSearch: "",
            ClassificationOpen: false,
            ShowWallpapers: true,
            AgeRatings: WallpaperRatingFilter.Everyone,
            MissingCharacterOnly: false,
            UnclassifiedOnly: false,
            ThemeCachedOnly: false,
            WorkshopFavoriteFilter: false,
            WorkshopFavoriteIds: null,
            SortRules: null));
        var parsedSmart = WallpaperSearchQuery.Parse(smartQuery.ToSearchQuery());
        check(parsedSmart.Matches(c1) && !parsedSmart.Matches(c2),
            "SmartSetQuery preserves standard customTags chips and filters accurately");
    }

    private static bool ThrowsInvalidData(Action action)
    {
        try { action(); return false; }
        catch (InvalidDataException) { return true; }
    }

    private static byte[] MakeSolid(int w, int h, byte r, byte g, byte b)
    {
        byte[] bgra = new byte[w * h * 4];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = b; bgra[i + 1] = g; bgra[i + 2] = r; bgra[i + 3] = 255;
        }
        return bgra;
    }
}
