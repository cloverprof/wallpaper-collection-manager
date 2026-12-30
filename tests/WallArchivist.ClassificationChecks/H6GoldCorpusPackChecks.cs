using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class H6GoldCorpusPackChecks
{
    private static readonly string[] ForbiddenPrivacyTokens =
    [
        "rich_tags",
        "wd_rating",
        "r18_meta",
        "r18_local",
        "rating_probs",
        "tags_general",
        "source_split",
        "helium_vision",
        "C:\\",
        "D:\\",
        "steamapps",
        "project.json",
        "preview.jpg"
    ];

    internal static void Run(Action<bool, string> check)
    {
        CheckPrivacyAndHygiene(check);
        CheckV1SchemaCompatibilityAndAssetParity(check);
        CheckBuildInstallerPackagingGate(check);
        CheckObjectPackValidationAndFallback(check);
        CheckSceneryAndManualOverridePrecedence(check);
        CheckObjectElementFourTierPrecedence(check);
        CheckRealGoldCorpusLookupHitsAndSearch(check);
    }

    private static void CheckPrivacyAndHygiene(Action<bool, string> check)
    {
        var root = CheckTestHelpers.FindRepoDirectory("WallArchivist", "Assets", "CommunityObjectPack.json");
        check(root is not null, "H6: Locate repo root for CommunityObjectPack.json");
        if (root is null) return;

        string subPath = Path.Combine(root.FullName, "community", "submissions", "2026-12-30-h6-gold-corpus-scenery.json");
        string commPath = Path.Combine(root.FullName, "community", "community-classification.json");
        string bundledRulesPath = Path.Combine(root.FullName, "WallArchivist", "Assets", "ClassificationRules.json");
        string objectPackPath = Path.Combine(root.FullName, "WallArchivist", "Assets", "CommunityObjectPack.json");

        check(File.Exists(subPath) && File.Exists(commPath) && File.Exists(bundledRulesPath) && File.Exists(objectPackPath),
            "H6: All H6 gold corpus community & bundled pack files exist");

        foreach (string path in new[] { subPath, objectPackPath })
        {
            string raw = File.ReadAllText(path);
            bool clean = ForbiddenPrivacyTokens.All(tok => !raw.Contains(tok, StringComparison.OrdinalIgnoreCase))
                && !raw.Contains("\"explicit\"", StringComparison.OrdinalIgnoreCase)
                && !raw.Contains("\"questionable\"", StringComparison.OrdinalIgnoreCase)
                && !raw.Contains("\"sensitive\"", StringComparison.OrdinalIgnoreCase)
                && !raw.Contains("\"rating\"", StringComparison.OrdinalIgnoreCase)
                && !raw.Contains("\"title\"", StringComparison.OrdinalIgnoreCase);
            check(clean, $"H6: {Path.GetFileName(path)} is 100% privacy-clean (0 titles/paths/rich_tags/NSFW flags)");
        }

        // Verify submission only contains sceneryIds (no workIds/characters/customTags/vision/rating)
        using var subDoc = JsonDocument.Parse(File.ReadAllText(subPath));
        var subItems = subDoc.RootElement.GetProperty("rules").GetProperty("items");
        int subCount = 0;
        bool sceneryOnly = true;
        foreach (var prop in subItems.EnumerateObject())
        {
            subCount++;
            if (!ulong.TryParse(prop.Name, out ulong wid) || wid == 0 || wid.ToString() != prop.Name)
            {
                sceneryOnly = false;
                break;
            }
            var fields = prop.Value.EnumerateObject().Select(p => p.Name).ToArray();
            if (fields.Length != 1 || fields[0] != "sceneryIds")
            {
                sceneryOnly = false;
                break;
            }
        }
        check(sceneryOnly && subCount == 1320,
            $"H6: Scenery submission contains strictly 1,320 numeric-ID scenery-only entries (got {subCount})");

        // Verify object pack strictly contains 1,720 numeric IDs -> canonical 14-class ObjectElement IDs
        var pack = CommunityObjectPack.LoadFromFile(objectPackPath, strict: true);
        var coveredClasses = pack.Entries.Values.SelectMany(e => e.ObjectIds).ToHashSet(StringComparer.Ordinal);
        check(pack.Count == 1720
            && coveredClasses.Count == 14
            && ObjectElementTaxonomy.Objects.All(o => coveredClasses.Contains(o.Id)),
            $"H6: CommunityObjectPack.json contains all 1,720 gold items across all 14 canonical ObjectElement classes (got {pack.Count} items, {coveredClasses.Count} classes)");
    }

    private static void CheckV1SchemaCompatibilityAndAssetParity(Action<bool, string> check)
    {
        var root = CheckTestHelpers.FindRepoDirectory("community", "manifest.json");
        check(root is not null, "H6: Locate repo root for community/manifest.json");
        if (root is null) return;

        string commPath = Path.Combine(root.FullName, "community", "community-classification.json");
        string bundledPath = Path.Combine(root.FullName, "WallArchivist", "Assets", "ClassificationRules.json");
        string manifestPath = Path.Combine(root.FullName, "community", "manifest.json");

        string commText = File.ReadAllText(commPath);
        string bundledText = File.ReadAllText(bundledPath);
        var commRules = ClassificationRules.Parse(commText);
        var bundledRules = ClassificationRules.Parse(bundledText);
        var manifest = JsonSerializer.Deserialize(File.ReadAllText(manifestPath), ClassificationJsonContext.WebIndented.CommunityPackManifest);

        string commSha = CommunityClassification.ComputeSha256(commText);
        string bundledSha = CommunityClassification.ComputeSha256(bundledText);

        check(commRules.Version == 1 && bundledRules.Version == 1
            && commSha == bundledSha
            && manifest is not null
            && manifest.Format == CommunityPackManifest.CurrentFormat
            && string.Equals(manifest.Sha256, commSha, StringComparison.OrdinalIgnoreCase)
            && manifest.SceneryCount >= 31
            && manifest.ItemCount == commRules.Items!.Count
            && manifest.ItemCount >= 2195
            && manifest.MinAppVersion == "0.5.0",
            $"H6: community-classification.json v1, Assets/ClassificationRules.json, and manifest.json match SHA-256 ({manifest?.ItemCount} items, {manifest?.SceneryCount} scenery)");

        int sceneryCoveredItems = commRules.Items!.Values.Count(i => i.SceneryIds is { Length: > 0 });
        check(sceneryCoveredItems >= 1574,
            $"H6: Built-in community pack enriches Scenery coverage to >= 1,574 items (got {sceneryCoveredItems})");
    }

    private static void CheckBuildInstallerPackagingGate(Action<bool, string> check)
    {
        var root = CheckTestHelpers.FindRepoDirectory("scripts", "build-installer.ps1");
        check(root is not null, "H6: Locate repo root for scripts/build-installer.ps1");
        if (root is null) return;

        string script = File.ReadAllText(Path.Combine(root.FullName, "scripts", "build-installer.ps1"));
        check(script.Contains(@"Assets\CommunityObjectPack.json", StringComparison.Ordinal)
            && script.Contains("ConvertFrom-Json", StringComparison.Ordinal)
            && script.Contains(CommunityObjectPack.CurrentFormat, StringComparison.Ordinal)
            && script.Contains("$publishedObjectPackHash -ne $repoObjectPackHash", StringComparison.Ordinal),
            "H6: scripts/build-installer.ps1 enforces CommunityObjectPack.json existence, non-empty JSON schema, and SHA-256 parity");
    }

    private static void CheckObjectPackValidationAndFallback(Action<bool, string> check)
    {
        bool rejectedBadFormat = false;
        try { _ = CommunityObjectPack.Parse("""{"format":"wrong","version":1,"items":{"100":["sky"]}}"""); }
        catch (InvalidDataException) { rejectedBadFormat = true; }

        bool rejectedBadObject = false;
        try { _ = CommunityObjectPack.Parse("""{"format":"wallarchivist-community-objects-v1","version":1,"items":{"100":["not-an-object"]}}"""); }
        catch (InvalidDataException) { rejectedBadObject = true; }

        bool rejectedBadWid = false;
        try { _ = CommunityObjectPack.Parse("""{"format":"wallarchivist-community-objects-v1","version":1,"items":{"local:abc":["sky"]}}"""); }
        catch (InvalidDataException) { rejectedBadWid = true; }

        check(rejectedBadFormat && rejectedBadObject && rejectedBadWid,
            "H6: CommunityObjectPack strict parser rejects invalid format, unknown object IDs, and non-numeric IDs");

        var missingFallback = CommunityObjectPack.LoadFromFile(Path.Combine(Path.GetTempPath(), "nonexistent-h6-pack.json"), strict: false);
        string canonicalId = "1165006091";
        bool normCanonical = CommunityObjectPack.TryNormalizeWorkshopId(canonicalId, out string outCanonical);
        bool normPrefixed = CommunityObjectPack.TryNormalizeWorkshopId(" workshop:00123 ", out string outPrefixed);
        check(missingFallback.Count == 0
            && CommunityObjectPack.Shared.Count == 1720
            && CommunityObjectPack.Shared.Contains("workshop:1165006091")
            && CommunityObjectPack.Shared.Contains("1165006091")
            && !CommunityObjectPack.Shared.Contains("local:C:/private/file")
            && normCanonical && ReferenceEquals(canonicalId, outCanonical)
            && normPrefixed && outPrefixed == "123",
            "H6: CommunityObjectPack.Shared loads all 1,720 items, avoids canonical ID allocation, normalizes workshop: prefix, and degrades gracefully on missing files");

        var tempPack = Directory.CreateTempSubdirectory("wa-h6-pack-malformed-");
        try
        {
            string badJsonPath = Path.Combine(tempPack.FullName, "malformed.json");
            File.WriteAllText(badJsonPath, "{not valid json");
            string emptyPath = Path.Combine(tempPack.FullName, "empty.json");
            File.WriteAllText(emptyPath, "");
            string badFormatPath = Path.Combine(tempPack.FullName, "bad-format.json");
            File.WriteAllText(badFormatPath, """{"format":"wrong","version":1,"items":{"100":["sky"]}}""");

            bool strictThrew = false;
            try { _ = CommunityObjectPack.LoadFromFile(badJsonPath, strict: true); }
            catch (JsonException) { strictThrew = true; }

            check(strictThrew
                && CommunityObjectPack.LoadFromFile(badJsonPath, strict: false).Count == 0
                && CommunityObjectPack.LoadFromFile(emptyPath, strict: false).Count == 0
                && CommunityObjectPack.LoadFromFile(badFormatPath, strict: false).Count == 0,
                "H6: CommunityObjectPack non-strict load degrades safely on malformed/empty/wrong-format JSON while strict mode throws");
        }
        finally
        {
            tempPack.Delete(recursive: true);
        }
    }

    private static void CheckSceneryAndManualOverridePrecedence(Action<bool, string> check)
    {
        var root = CheckTestHelpers.FindRepoDirectory("WallArchivist", "Assets", "ClassificationRules.json");
        check(root is not null, "H6: Locate repo root for precedence check");
        if (root is null) return;

        var community = ClassificationRules.Parse(File.ReadAllText(
            Path.Combine(root.FullName, "WallArchivist", "Assets", "ClassificationRules.json")));

        // Verify curated scenery preservation + additive H4 classes on real overlapping items
        var item2068 = community.Items!["2068800208"];
        var item2309 = community.Items!["2309074875"];
        var item2549 = community.Items!["2549370785"];
        check(item2068.SceneryIds is not null
            && item2068.SceneryIds.Contains("architecture") && item2068.SceneryIds.Contains("city")
            && item2068.SceneryIds.Contains("cyberpunk") && item2068.SceneryIds.Contains("night")
            && item2068.SceneryIds.Contains("city-skyline")
            && item2309.SceneryIds is not null
            && item2309.SceneryIds.Contains("architecture") && item2309.SceneryIds.Contains("city")
            && item2309.SceneryIds.Contains("city-skyline") && item2309.SceneryIds.Contains("rooftop")
            && item2549.SceneryIds is not null
            && item2549.SceneryIds.Contains("clouds") && item2549.SceneryIds.Contains("sunset")
            && item2549.SceneryIds.Contains("station-train"),
            "H6: Existing curated Scenery tags are 100% preserved while additive H4 classes (city-skyline, rooftop, station-train) are merged");

        // Personal user scenery overrides community scenery cleanly
        var personal = new ClassificationRules(
            1,
            [],
            [new NameRule("snow", "雪景", ["Snow"])],
            new Dictionary<string, ItemLabels>(StringComparer.Ordinal)
            {
                ["2068800208"] = new(null, null, ["snow"], null)
            });
        var combined = CommunityClassification.Combine(community, personal, new CommunityLocalState { Enabled = true });
        check(combined.Items!["2068800208"].SceneryIds!.SequenceEqual(["snow"]),
            "H6: Personal Scenery rules take precedence over Community Scenery pack");

        // Manual Override wins over community scenery (both removal and addition)
        var inputs = new[]
        {
            new ClassificationInput("p2309", "2309074875", "Untitled", null, "scene", [], [], "a", "A")
        };
        var idx = new ClassificationIndex(inputs, community);
        var manual = new WallpaperTagOverrides(
            Added: [new ClassificationTag(new FacetKey(FacetKind.Scenery, "rain"), "雨景", "手动添加")],
            Removed: [new FacetKey(FacetKind.Scenery, "rooftop")]);
        idx.ApplyTagOverrides("p2309", manual);
        check(idx.Matches("p2309", [new(FacetKind.Scenery, "rain"), new(FacetKind.Scenery, "city-skyline")])
            && !idx.Matches("p2309", [new(FacetKind.Scenery, "rooftop")]),
            "H6: Manual Override beats built-in Community Scenery pack for both additions and removals");
    }

    private static void CheckObjectElementFourTierPrecedence(Action<bool, string> check)
    {
        var pack = CommunityObjectPack.Parse("""
        {
          "format": "wallarchivist-community-objects-v1",
          "version": 1,
          "items": {
            "1001": ["building", "sky"],
            "1002": ["plant", "water"],
            "1003": ["mecha-weapon", "wings-halo"]
          }
        }
        """);

        // Local VisualObjectIndex entries:
        // - 1001: unlocked TinyCLIP prediction ["umbrella"] -> MUST lose to CommunityObjectPack ["building", "sky"]
        // - 1002: LOCKED local override ["vehicle-car"] -> MUST beat CommunityObjectPack ["plant", "water"]
        // - 1003: unlocked TinyCLIP ["clock"], plus Manual Override adds "instrument" & removes "wings-halo" -> Manual wins over Community!
        // - 9999: newly-subscribed wallpaper NOT in CommunityObjectPack -> unlocked TinyCLIP ["lantern-neon"] applies!
        var localObjects = new Dictionary<string, VisualObjectEntry>(StringComparer.OrdinalIgnoreCase)
        {
            ["workshop:1001"] = new() { ObjectIds = ["umbrella"], Locked = false, Source = "tinyclip-5crop" },
            ["workshop:1002"] = new() { ObjectIds = ["vehicle-car"], Locked = true, Source = "manual" },
            ["workshop:1003"] = new() { ObjectIds = ["clock"], Locked = false, Source = "tinyclip-5crop" },
            ["workshop:9999"] = new() { ObjectIds = ["lantern-neon"], Locked = false, Source = "tinyclip-5crop" }
        };

        var rules = new ClassificationRules(1, [], [], null);
        var inputs = new[]
        {
            new ClassificationInput("p1001", "1001", "Untitled 1001", null, "scene", [], [], "a", "A"),
            new ClassificationInput("p1002", "1002", "Untitled 1002", null, "scene", [], [], "a", "A"),
            new ClassificationInput("p1003", "1003", "Untitled 1003", null, "scene", [], [], "a", "A"),
            new ClassificationInput("p9999", "9999", "New Subscribed 9999", null, "scene", [], [], "a", "A")
        };

        var idx = new ClassificationIndex(inputs, rules, visualStyles: null, visualObjects: localObjects, communityObjects: pack);

        // Tier 3 > Tier 4 (CommunityObjectPack beats unlocked TinyCLIP)
        var tags1001 = idx.GetTags("p1001").Where(t => t.Key.Kind == FacetKind.ObjectElement).ToArray();
        check(tags1001.Select(t => t.Key.Id).OrderBy(x => x).SequenceEqual(["building", "sky"])
            && tags1001.All(t => t.Evidence == UiText.Get("社区分类库")),
            "H6: CommunityObjectPack (Tier 3) beats unlocked TinyCLIP-ViT-8M (Tier 4) with community provenance");

        // Tier 2 > Tier 3 (Locked Local VisualObjectIndex beats CommunityObjectPack)
        var tags1002 = idx.GetTags("p1002").Where(t => t.Key.Kind == FacetKind.ObjectElement).ToArray();
        check(tags1002.Select(t => t.Key.Id).SequenceEqual(["vehicle-car"]),
            "H6: Locked Local VisualObjectIndex (Tier 2) beats CommunityObjectPack (Tier 3)");

        // Tier 1 > Tier 3 > Tier 4 (Manual Override beats everything, even across dynamic UpdateVisualObjectTags)
        var manual1003 = new WallpaperTagOverrides(
            Added: [new ClassificationTag(new FacetKey(FacetKind.ObjectElement, "instrument"), "乐器", "手动添加")],
            Removed: [new FacetKey(FacetKind.ObjectElement, "wings-halo")]);
        idx.ApplyTagOverrides("p1003", manual1003);
        idx.UpdateVisualObjectTags("p1003", new VisualObjectEntry { ObjectIds = ["clock", "umbrella"], Locked = false, Source = "tinyclip-5crop" }, manual1003);
        var tags1003 = idx.GetTags("p1003").Where(t => t.Key.Kind == FacetKind.ObjectElement).ToArray();
        check(tags1003.Select(t => t.Key.Id).OrderBy(x => x).SequenceEqual(["instrument", "mecha-weapon"])
            && tags1003.Single(t => t.Key.Id == "instrument").Evidence == "手动添加",
            "H6: Manual Override (Tier 1) wins over CommunityObjectPack and unlocked TinyCLIP rescans");

        // Tier 4 fallback for newly-subscribed wallpapers not in gold corpus
        var tags9999 = idx.GetTags("p9999").Where(t => t.Key.Kind == FacetKind.ObjectElement).ToArray();
        check(tags9999.Select(t => t.Key.Id).SequenceEqual(["lantern-neon"])
            && tags9999[0].Evidence == "本地视觉物体识别",
            "H6: Offline TinyCLIP-ViT-8M (Tier 4) classifies future newly-subscribed wallpapers absent from gold pack");

        // Disabling community pack (communityObjects: null) falls back cleanly to local VisualObjectIndex
        var idxDisabled = new ClassificationIndex(inputs, rules, visualStyles: null, visualObjects: localObjects, communityObjects: null);
        check(idxDisabled.GetTags("p1001").Where(t => t.Key.Kind == FacetKind.ObjectElement).Select(t => t.Key.Id).SequenceEqual(["umbrella"]),
            "H6: Disabling CommunityObjectPack cleanly falls back to local VisualObjectIndex");

        // VisualObjectScanner skips items already covered by CommunityObjectPack in CountScanStatus & ScanWithWicAsync
        var temp = Directory.CreateTempSubdirectory("wa-h6-scanner-");
        try
        {
            string dummyPreview = Path.Combine(temp.FullName, "preview.jpg");
            File.WriteAllBytes(dummyPreview, [1, 2, 3, 4]);
            var objIndex = new VisualObjectIndex(temp.FullName);
            var candidates = new[]
            {
                new VisualVibeCandidate("workshop:1001", dummyPreview),
                new VisualVibeCandidate("workshop:9999", dummyPreview)
            };
            var status = VisualObjectScanner.CountScanStatus(candidates, objIndex, pack);
            check(status.TotalWithPreview == 2 && status.AlreadyIndexed == 1 && status.PendingCount == 1,
                "H6: VisualObjectScanner treats CommunityObjectPack-covered items as indexed and only queues uncovered wallpapers");

            string noModelsDir = Path.Combine(temp.FullName, "no-models");
            using var noEncoder = new LocalVisualClassifier(noModelsDir, TimeSpan.FromMilliseconds(100));
            var noClassifier = new LocalObjectClassifier(noEncoder, noModelsDir);

            var scanReport = VisualObjectScanner.ScanWithWicAsync(
                candidates, objIndex, noClassifier, forceRescan: false, communityObjects: pack)
                .GetAwaiter().GetResult();
            var forceReport = VisualObjectScanner.ScanWithWicAsync(
                candidates, objIndex, noClassifier, forceRescan: true, communityObjects: pack)
                .GetAwaiter().GetResult();
            check(scanReport.SkippedUpToDateCount == 1
                && scanReport.ScannedCount == 0
                && scanReport.SkippedUnreadableCount == 0
                && scanReport.IndexedTotalCount == 1
                && objIndex.Count == 0
                && forceReport.SkippedUpToDateCount == 0
                && forceReport.IndexedTotalCount == 1,
                "H6: ScanWithWicAsync skips gold-pack items unless forceRescan=true and keeps VisualObjectIndex local-only");

            // Adding a local entry overlapping a gold-pack key must NOT double-count IndexedTotalCount.
            objIndex.UpsertBatch([new KeyValuePair<string, VisualObjectEntry>("workshop:1001", new() { ObjectIds = ["sky"], Locked = true, Source = "manual" })], save: false);
            var overlapReport = VisualObjectScanner.ScanWithWicAsync(
                [new VisualVibeCandidate("workshop:1001", dummyPreview), new VisualVibeCandidate("workshop:1002", dummyPreview)],
                objIndex, noClassifier, forceRescan: false, communityObjects: pack)
                .GetAwaiter().GetResult();
            check(objIndex.Count == 1 && overlapReport.IndexedTotalCount == 2 && overlapReport.SkippedUpToDateCount == 2,
                "H6: ScanWithWicAsync reports unique union IndexedTotalCount without double-counting overlapping local/gold entries");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void CheckRealGoldCorpusLookupHitsAndSearch(Action<bool, string> check)
    {
        var root = CheckTestHelpers.FindRepoDirectory("WallArchivist", "Assets", "ClassificationRules.json");
        check(root is not null, "H6: Locate repo root for real lookup check");
        if (root is null) return;

        var rules = ClassificationRules.Parse(File.ReadAllText(
            Path.Combine(root.FullName, "WallArchivist", "Assets", "ClassificationRules.json")));
        var objPack = CommunityObjectPack.Shared;

        // Real items spanning both Helium-verified and local SwinV2+Camie-v2 splits
        var inputs = new[]
        {
            new ClassificationInput("p1165", "1165006091", "Untitled A", null, "scene", [], [], "a", "A"),
            new ClassificationInput("p1994", "1994794519", "Untitled B", null, "scene", [], [], "a", "A"),
            new ClassificationInput("p1833", "1833406796", "Untitled C", null, "scene", [], [], "a", "A"),
            new ClassificationInput("p2068", "2068800208", "Untitled D", null, "scene", [], [], "a", "A")
        };

        var idx = new ClassificationIndex(inputs, rules, visualStyles: null, visualObjects: null, communityObjects: objPack);

        check(idx.Matches("p1165", [new(FacetKind.Scenery, "desert-ruins"), new(FacetKind.Scenery, "forest"), new(FacetKind.ObjectElement, "animal-cat"), new(FacetKind.ObjectElement, "mecha-weapon")])
            && idx.Matches("p1994", [new(FacetKind.Scenery, "bedroom-room"), new(FacetKind.Scenery, "cyberpunk"), new(FacetKind.ObjectElement, "furniture-desk"), new(FacetKind.ObjectElement, "instrument")])
            && idx.Matches("p1833", [new(FacetKind.ObjectElement, "mecha-weapon")])
            && idx.Matches("p2068", [new(FacetKind.Scenery, "city-skyline"), new(FacetKind.ObjectElement, "building"), new(FacetKind.ObjectElement, "water")]),
            "H6: Real gold-corpus Workshop IDs resolve rich Scenery (31-class) and ObjectElement (14-class) tags out of the box");

        var wp1994 = new WallpaperInfo { ProjectJsonPath = "p1994", WorkshopId = "1994794519", Title = "Untitled B" };
        var ctx1994 = new WallpaperSearchContext(wp1994, idx, [], s => s, false, false, false, 0);
        check(WallpaperSearchQuery.Parse("scenery:卧室 obj:书桌").Matches(ctx1994)
            && WallpaperSearchQuery.Parse("景色:bedroom-room 物体:乐器").Matches(ctx1994)
            && !WallpaperSearchQuery.Parse("obj:clock").Matches(ctx1994),
            "H6: Bilingual scenery:/obj:/景色:/物体: queries match gold-corpus tags immediately without running TinyCLIP");
    }
}
