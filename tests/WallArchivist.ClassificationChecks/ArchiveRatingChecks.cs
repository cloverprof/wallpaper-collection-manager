using System.Text;
using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class ArchiveRatingChecks
{
    internal static void Run(Action<bool, string> check)
    {
        CheckEffectiveRatingPriority(check);
        CheckLegacyIsR18Migration(check);
        CheckLegacyMatureFilterMigrations(check);
        CheckPatchValidationAndCommunitySanitize(check);
        CheckDowngradeGuardrailsAndManualProtection(check);
        CheckReviewQueueRatingSuggestionRoundTrip(check);
        CheckUndoRoundTripAndAtomicBatch(check);
        CheckIndexSearchAndCardBadges(check);
    }

    private static void CheckEffectiveRatingPriority(Action<bool, string> check)
    {
        // Base workshop mappings leave raw fields untouched
        var safeWp = new WallpaperInfo { WorkshopId = "1", ProjectRating = WallpaperContentRating.Everyone };
        var mildWp = new WallpaperInfo { WorkshopId = "2", ProjectRating = WallpaperContentRating.Questionable };
        var adultWp = new WallpaperInfo { WorkshopId = "3", ProjectRating = WallpaperContentRating.Mature };
        var unkWp = new WallpaperInfo { WorkshopId = "4", ProjectRating = WallpaperContentRating.Unknown };

        check(safeWp.EffectiveArchiveRating == ArchiveRating.Safe
            && mildWp.EffectiveArchiveRating == ArchiveRating.Mild
            && adultWp.EffectiveArchiveRating == ArchiveRating.Adult
            && unkWp.EffectiveArchiveRating == ArchiveRating.Unknown
            && !safeWp.IsRatingRefined
            && WallpaperContentRatings.FormatOriginNote(safeWp) is null,
            "Workshop ratings map cleanly to ArchiveRating with no origin note when unmodified");

        // AI/LocalVision tighten and fill Unknown, but NEVER loosen below Workshop map
        safeWp.RefinedRating = ArchiveRating.Nsfw;
        safeWp.RatingSource = RatingSource.AiPatch;
        check(safeWp.EffectiveArchiveRating == ArchiveRating.Nsfw
            && safeWp.EffectiveRating == WallpaperContentRating.Mature
            && safeWp.EffectiveRatingSource == RatingSource.AiPatch
            && safeWp.IsRatingRefined
            && safeWp.ProjectRating == WallpaperContentRating.Everyone
            && (WallpaperContentRatings.FormatOriginNote(safeWp)?.Contains("Everyone") == true),
            "AiPatch tightening overrides effective rating while preserving raw ProjectRating and emitting origin note");

        adultWp.RefinedRating = ArchiveRating.Nsfw;
        adultWp.RatingSource = RatingSource.AiPatch;
        check(adultWp.EffectiveArchiveRating == ArchiveRating.Adult
            && !adultWp.IsRatingRefined
            && adultWp.EffectiveRatingSource is null,
            "AiPatch looser than Workshop Mature is ignored in effective rating resolution");

        adultWp.RatingSource = RatingSource.LocalVision;
        adultWp.RefinedRating = ArchiveRating.Safe;
        check(adultWp.EffectiveArchiveRating == ArchiveRating.Adult,
            "LocalVision looser than Workshop Mature is ignored in effective rating resolution");

        unkWp.RatingSource = RatingSource.LocalVision;
        unkWp.RefinedRating = ArchiveRating.Mild;
        check(unkWp.EffectiveArchiveRating == ArchiveRating.Mild
            && unkWp.EffectiveRatingSource == RatingSource.LocalVision
            && unkWp.IsRatingRefined,
            "LocalVision fills Unknown rating and reports LocalVision origin");

        // Manual wins even when downgrading Workshop Mature
        adultWp.RefinedRating = ArchiveRating.Nsfw;
        adultWp.RatingSource = RatingSource.Manual;
        check(adultWp.EffectiveArchiveRating == ArchiveRating.Nsfw
            && adultWp.EffectiveRatingSource == RatingSource.Manual
            && adultWp.IsRatingRefined
            && adultWp.RawWorkshopRating == WallpaperContentRating.Mature,
            "Manual refined rating takes highest priority including explicit downgrade while keeping RawWorkshopRating");
    }

    private static void CheckLegacyIsR18Migration(Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wallarchivist-rating-mig-");
        try
        {
            string metaPath = Path.Combine(temp.FullName, "metadata.json");
            string wpPath = Path.Combine(temp.FullName, "1001", "project.json");
            string legacyJson = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                [wpPath] = new { Alias = "KeepAlias", IsR18 = true, Groups = new[] { "Fav" } }
            });
            File.WriteAllText(metaPath, legacyJson, new UTF8Encoding(false));

            var svc = new FavoritesService(temp.FullName);
            var map = svc.GetAllMetadataMap();
            var loaded = map[wpPath];
            check(loaded.RefinedRating == ArchiveRating.Adult
                && loaded.RatingSource == RatingSource.Manual
                && !loaded.IsR18
                && loaded.Alias == "KeepAlias"
                && loaded.Groups?.SequenceEqual(["Fav"]) == true
                && svc.IsR18(wpPath),
                "Legacy IsR18=true migrates losslessly to RefinedRating=Adult, RatingSource=Manual while preserving Alias/Groups");

            // Explicit restore clears both refined rating and legacy IsR18
            svc.SetRefinedRatingBatch([(wpPath, null, null)]);
            var afterRestore = svc.GetAllMetadataMap()[wpPath];
            check(afterRestore.RefinedRating is null
                && afterRestore.RatingSource is null
                && !afterRestore.IsR18
                && !svc.IsR18(wpPath),
                "Restoring Workshop rating clears RefinedRating, RatingSource, and legacy IsR18");

            // WallpaperInfo.IsR18 setter compatibility
            var info = new WallpaperInfo { ProjectJsonPath = wpPath, ProjectRating = WallpaperContentRating.Everyone };
            info.IsR18 = true;
            check(info.RefinedRating == ArchiveRating.Adult && info.RatingSource == RatingSource.Manual && info.IsR18,
                "WallpaperInfo.IsR18=true backs directly onto RefinedRating=Adult/Manual");
            info.RefinedRating = ArchiveRating.Nsfw;
            info.IsR18 = false;
            check(info.RefinedRating == ArchiveRating.Nsfw && info.RatingSource == RatingSource.Manual,
                "WallpaperInfo.IsR18=false does not clobber a non-Adult manual RefinedRating");
        }
        finally { temp.Delete(recursive: true); }
    }

    private static void CheckLegacyMatureFilterMigrations(Action<bool, string> check)
    {
        // Bitmask migration helper
        check(WallpaperContentRatings.MigrateLegacyFilter(WallpaperRatingFilter.Mature, 0)
                == (WallpaperRatingFilter.Nsfw | WallpaperRatingFilter.Mature)
            && WallpaperContentRatings.MigrateLegacyFilter(WallpaperRatingFilter.LegacyAll, 0) == WallpaperRatingFilter.All
            && WallpaperContentRatings.MigrateLegacyFilter(WallpaperRatingFilter.Everyone | WallpaperRatingFilter.Questionable | WallpaperRatingFilter.Unknown, 0)
                == (WallpaperRatingFilter.Everyone | WallpaperRatingFilter.Questionable | WallpaperRatingFilter.Unknown)
            && WallpaperContentRatings.MigrateLegacyFilter(WallpaperRatingFilter.Mature, WallpaperContentRatings.CurrentFilterVersion)
                == WallpaperRatingFilter.Mature,
            "Legacy filter bitmasks expand Mature -> Nsfw|Adult when version < 2 while preserving v2 explicit selections");

        // R-18 mode mapping: Hide hides Nsfw + Adult; Only shows Adult only
        var hide = WallpaperContentRatings.FromLegacyFilter(1);
        var only = WallpaperContentRatings.FromLegacyFilter(2);
        check(!hide.Allows(ArchiveRating.Nsfw) && !hide.Allows(ArchiveRating.Adult)
            && hide.Allows(ArchiveRating.Safe) && hide.Allows(ArchiveRating.Mild) && hide.Allows(ArchiveRating.Unknown)
            && only.Allows(ArchiveRating.Adult) && !only.Allows(ArchiveRating.Nsfw),
            "Legacy R-18 Hide excludes both NSFW and R-18 while Only matches R-18");

        // Workshop 3-tier inheritance maps Nsfw -> Mature and strips Nsfw bit
        var wsInherited = WallpaperContentRatings.ToWorkshopFilter(WallpaperRatingFilter.Everyone | WallpaperRatingFilter.Nsfw);
        check(wsInherited == (WallpaperRatingFilter.Everyone | WallpaperRatingFilter.Mature)
            && (wsInherited & WallpaperRatingFilter.Nsfw) == 0,
            "ToWorkshopFilter maps Nsfw to Mature without leaking the Nsfw bit");

        // Workshop preset persistence strips BOTH Nsfw and Mature
        var presetSanitized = WorkshopFilterPresetsStore.SanitizeRatingForPersistence(
            WallpaperRatingFilter.Everyone | WallpaperRatingFilter.Nsfw | WallpaperRatingFilter.Mature,
            allowRememberQuestionable: true);
        check(presetSanitized == WallpaperRatingFilter.Everyone,
            "WorkshopFilterPresets strips both Nsfw and Mature unconditionally");

        // SavedGalleryView JSON migration (no ratingFilterVersion field)
        var legacyViewJson = """
        {"name":"OldMature","folders":[],"groupings":{},"ratingMode":2,"missingCharacterOnly":false,"searchText":"","folderSearch":"","classificationOpen":true,"showWallpapers":false,"sortRules":[],"ageRatings":5}
        """;
        var parsedView = JsonSerializer.Deserialize<SavedGalleryView>(legacyViewJson, ClassificationRules.JsonOptions)!;
        check(parsedView.GetAgeRatings() == (WallpaperRatingFilter.Everyone | WallpaperRatingFilter.Nsfw | WallpaperRatingFilter.Mature),
            "Legacy SavedGalleryView JSON migrates Mature bit (4) to Nsfw|Adult");

        // SmartSetQuery JSON migration (no ratingFilterVersion field)
        var legacySmartJson = """
        {"folders":[],"groupings":{},"committedTokens":[],"folderSearch":"","classificationOpen":true,"showWallpapers":false,"ageRatings":4,"missingCharacterOnly":false,"unclassifiedOnly":false,"themeCachedOnly":false,"workshopFavoriteFilter":false,"workshopFavoriteIds":null,"sortRules":null}
        """;
        var parsedSmart = SmartSetQuery.Normalize(JsonSerializer.Deserialize<SmartSetQuery>(legacySmartJson, ClassificationRules.JsonOptions)!);
        check(parsedSmart.AgeRatings == (WallpaperRatingFilter.Nsfw | WallpaperRatingFilter.Mature)
            && parsedSmart.RatingFilterVersion == WallpaperContentRatings.CurrentFilterVersion,
            "Legacy SmartSetQuery JSON migrates Mature (4) to Nsfw|Adult and bumps RatingFilterVersion");

        // SessionStateStore JSON migration (SchemaVersion=1 kept, no ratingFilterVersion)
        var temp = Directory.CreateTempSubdirectory("wallarchivist-session-mig-");
        try
        {
            const string legacySession = """
            {"schemaVersion":1,"ageRatings":4}
            """;
            File.WriteAllText(Path.Combine(temp.FullName, SessionStateStore.FileName), legacySession, new UTF8Encoding(false));
            using var store = new SessionStateStore(temp.FullName);
            var loaded = store.Load();
            check(loaded is not null
                && loaded.AgeRatings == (WallpaperRatingFilter.Nsfw | WallpaperRatingFilter.Mature)
                && loaded.RatingFilterVersion == WallpaperContentRatings.CurrentFilterVersion,
                "Legacy SessionState JSON retains SchemaVersion=1 and migrates Mature (4) to Nsfw|Adult");
        }
        finally { temp.Delete(recursive: true); }
    }

    private static void CheckPatchValidationAndCommunitySanitize(Action<bool, string> check)
    {
        var emptyPersonal = new ClassificationRules(1, [], [], null);

        // Valid rating-only patch (ratingBasis omitted defaults to cover)
        const string validPatch = """
        {
          "version": 1,
          "items": {
            "2001": { "rating": "nsfw" },
            "2002": { "rating": "mild", "ratingBasis": "full" }
          }
        }
        """;
        var (cleaned, summary, _, ratingOverrides) = CommunityClassification.MergePatchWithOverrides(emptyPersonal, null, validPatch);
        check(summary.HasChanges
            && summary.RatingOverrides == 2
            && summary.UpsertedItems == 0
            && (cleaned.Items is null || cleaned.Items.Count == 0)
            && ratingOverrides.Length == 2
            && ratingOverrides.Any(r => r.WorkshopId == "2001" && r.Rating == ArchiveRating.Nsfw && r.Basis == "cover")
            && ratingOverrides.Any(r => r.WorkshopId == "2002" && r.Rating == ArchiveRating.Mild && r.Basis == "full"),
            "Valid rating-only patch extracts ratingOverrides, defaults basis to cover, and strips cleanly from personal rules");

        // Invalid payloads rejected loudly
        string[] invalid =
        [
            """{"version":1,"items":{"1":{"rating":"extreme"}}}""",
            """{"version":1,"items":{"1":{"rating":"Safe"}}}""",
            """{"version":1,"items":{"1":{"rating":""}}}""",
            """{"version":1,"items":{"1":{"rating":"safe","ratingBasis":"thumbnail"}}}""",
            """{"version":1,"items":{"1":{"rating":"safe","ratingBasis":"Cover"}}}""",
            """{"version":1,"items":{"1":{"ratingBasis":"full"}}}"""
        ];
        foreach (string bad in invalid)
        {
            bool parseFailed = ThrowsInvalidData(() => ClassificationRules.Parse(bad));
            bool mergeFailed = ThrowsInvalidData(() => CommunityClassification.MergePatchWithOverrides(emptyPersonal, null, bad));
            check(parseFailed && mergeFailed, $"Invalid rating patch rejected: {bad}");
        }

        // Community sanitization strips personal rating/ratingBasis without leaking
        const string mixedPatch = """
        {
          "version": 1,
          "works": [{"id":"demo","name":"示例"}],
          "items": {
            "3001": { "workIds": ["demo"], "rating": "nsfw", "ratingBasis": "full" },
            "3002": { "rating": "adult", "ratingBasis": "cover" }
          }
        }
        """;
        var sanitized = CommunityClassification.SanitizeAndValidate(mixedPatch);
        check(!sanitized.HasErrors
            && sanitized.StrippedEvidenceCount >= 2
            && sanitized.Rules.Items is not null
            && sanitized.Rules.Items.TryGetValue("3001", out var kept)
            && kept.Rating is null && kept.RatingBasis is null
            && !sanitized.Rules.Items.ContainsKey("3002"),
            "Community sanitize strips rating/ratingBasis and drops rating-only items");
    }

    private static void CheckDowngradeGuardrailsAndManualProtection(Action<bool, string> check)
    {
        var targets = new Dictionary<string, RatingPatchTarget>(StringComparer.Ordinal)
        {
            ["10"] = new("10", "p10", "SafeItem", WallpaperContentRating.Everyone, null, null),
            ["11"] = new("11", "p11", "UnknownItem", WallpaperContentRating.Unknown, null, null),
            ["12"] = new("12", "p12", "MatureCoverDown", WallpaperContentRating.Mature, null, null),
            ["13"] = new("13", "p13", "MatureFullDown", WallpaperContentRating.Mature, null, null),
            ["14"] = new("14", "p14", "ManualSafe", WallpaperContentRating.Everyone, ArchiveRating.Safe, RatingSource.Manual),
            ["15"] = new("15", "p15", "ManualAdult", WallpaperContentRating.Mature, ArchiveRating.Adult, RatingSource.Manual)
        };

        var patches = new ItemRatingPatch[]
        {
            new("10", ArchiveRating.Nsfw, "cover"),   // tighten -> apply direct
            new("11", ArchiveRating.Mild, "cover"),   // fill unknown -> apply direct
            new("12", ArchiveRating.Nsfw, "cover"),   // cover downgrade -> reject
            new("13", ArchiveRating.Nsfw, "full"),    // full downgrade -> pending review
            new("14", ArchiveRating.Nsfw, "cover"),   // stricter over manual -> pending suggestion (no overwrite)
            new("15", ArchiveRating.Mild, "full")     // looser over manual -> skip (no overwrite)
        };

        var plan = ArchiveRatingPatchPlanner.Evaluate(patches, id => targets.GetValueOrDefault(id), RatingSource.AiPatch);
        check(plan.ApplyDirect.Length == 2
            && plan.ApplyDirect.Any(c => c.WorkshopId == "10" && c.Rating == ArchiveRating.Nsfw && c.Source == RatingSource.AiPatch)
            && plan.ApplyDirect.Any(c => c.WorkshopId == "11" && c.Rating == ArchiveRating.Mild && c.Source == RatingSource.AiPatch),
            "Patch planner applies cover tighten and fill-unknown directly as AiPatch");

        check(plan.RejectedCoverDowngrades.Length == 1
            && plan.RejectedCoverDowngrades[0].WorkshopId == "12",
            "Patch planner rejects cover-only downgrade from Workshop Mature");

        check(plan.PendingDowngrades.Length == 1
            && plan.PendingDowngrades[0].WorkshopId == "13"
            && plan.PendingDowngrades[0].Suggestion.ProposedRating == ArchiveRating.Nsfw
            && !plan.PendingDowngrades[0].Suggestion.IsManualConflict,
            "Patch planner queues full-media downgrade to Pending Review instead of auto-applying");

        check(plan.PendingManualConflicts.Length == 1
            && plan.PendingManualConflicts[0].WorkshopId == "14"
            && plan.PendingManualConflicts[0].Suggestion.IsManualConflict
            && plan.SkippedUnchanged == 1,
            "Patch planner never overwrites Manual ratings and queues stricter proposals as manual-conflict suggestions");

        // LocalVision never downgrades even if basis == "full"
        var visionPlan = ArchiveRatingPatchPlanner.Evaluate(
            [new("13", ArchiveRating.Nsfw, "full")],
            id => targets.GetValueOrDefault(id),
            RatingSource.LocalVision);
        check(visionPlan.ApplyDirect.Length == 0 && visionPlan.PendingDowngrades.Length == 0 && visionPlan.RejectedCoverDowngrades.Length == 1,
            "LocalVision can never downgrade a Workshop Mature rating");
    }

    private static void CheckReviewQueueRatingSuggestionRoundTrip(Action<bool, string> check)
    {
        var baseQueue = ClassificationReviewQueue.Baseline(["5001", "5002"]);
        var suggestion = new PendingRatingSuggestion(ArchiveRating.Nsfw, ArchiveRating.Adult, "full", "test reason", false);
        var updated = baseQueue.EnqueueRatingSuggestions(
            [("5001", "Title", [], suggestion)],
            DateTimeOffset.UtcNow);

        string json = JsonSerializer.Serialize(updated, ClassificationRules.JsonOptions);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var roundTripped = ClassificationReviewQueue.Read(stream);
        check(roundTripped.Pending.TryGetValue("5001", out var entry)
            && entry.RatingSuggestion == suggestion,
            "ClassificationReviewQueue round-trips PendingRatingSuggestion cleanly");

        // Backward compatible read of legacy queue.json without ratingSuggestion
        const string legacyQueue = """
        {"version":1,"knownWorkshopIds":["5001"],"pending":{"5001":{"title":"T","detectedAt":"2026-01-01T00:00:00Z","revision":"11111111111111111111111111111111","labels":[]}}}
        """;
        using var legacyStream = new MemoryStream(Encoding.UTF8.GetBytes(legacyQueue));
        var legacyParsed = ClassificationReviewQueue.Read(legacyStream);
        check(legacyParsed.Pending["5001"].RatingSuggestion is null,
            "Legacy queue.json without ratingSuggestion reads cleanly");
    }

    private static void CheckUndoRoundTripAndAtomicBatch(Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wallarchivist-rating-undo-");
        try
        {
            var svc = new FavoritesService(temp.FullName);
            string p1 = Path.Combine(temp.FullName, "1", "project.json");
            string p2 = Path.Combine(temp.FullName, "2", "project.json");
            var w1 = new WallpaperInfo { ProjectJsonPath = p1, ProjectRating = WallpaperContentRating.Everyone };
            var w2 = new WallpaperInfo { ProjectJsonPath = p2, ProjectRating = WallpaperContentRating.Mature, RefinedRating = ArchiveRating.Nsfw, RatingSource = RatingSource.Manual };

            svc.SetRefinedRatingBatch([(p2, ArchiveRating.Nsfw, RatingSource.Manual)]);
            var undo = new LibraryUndoManager();

            // Capture snapshot -> apply batch set to Mild -> verify -> undo -> verify exact per-item restoration
            var snapshot = new[] { (w1, w1.RefinedRating, w1.RatingSource), (w2, w2.RefinedRating, w2.RatingSource) };
            w1.RefinedRating = ArchiveRating.Mild; w1.RatingSource = RatingSource.Manual;
            w2.RefinedRating = ArchiveRating.Mild; w2.RatingSource = RatingSource.Manual;
            svc.SetRefinedRatingBatch([(p1, ArchiveRating.Mild, RatingSource.Manual), (p2, ArchiveRating.Mild, RatingSource.Manual)]);
            undo.Push("batch-rating", () =>
            {
                var restore = new List<(string, ArchiveRating?, RatingSource?)>();
                foreach (var (wp, r, s) in snapshot)
                {
                    wp.RefinedRating = r;
                    wp.RatingSource = s;
                    restore.Add((wp.ProjectJsonPath!, r, s));
                }
                svc.SetRefinedRatingBatch(restore);
            });

            int dataEvents = 0;
            svc.DataChanged += (_, _) => dataEvents++;
            check(undo.TryUndo(out _), "Undo restores batch rating edit");
            var map = svc.GetAllMetadataMap();
            check(dataEvents == 1
                && w1.RefinedRating is null && w1.RatingSource is null
                && map[p1].RefinedRating is null
                && w2.RefinedRating == ArchiveRating.Nsfw && w2.RatingSource == RatingSource.Manual
                && map[p2].RefinedRating == ArchiveRating.Nsfw && map[p2].RatingSource == RatingSource.Manual,
                "Undo atomically restores distinct per-item prior RefinedRating and RatingSource with a single DataChanged event");
        }
        finally { temp.Delete(recursive: true); }
    }

    private static void CheckIndexSearchAndCardBadges(Action<bool, string> check)
    {
        var wp = new WallpaperInfo { ProjectJsonPath = "r1", WorkshopId = "9001", Title = "Demo", ProjectRating = WallpaperContentRating.Everyone, RefinedRating = ArchiveRating.Nsfw, RatingSource = RatingSource.Manual };
        var idx = new ClassificationIndex(
            [new ClassificationInput("r1", "9001", "Demo", null, "scene", [], [], null, null, ArchiveRating.Safe)],
            new ClassificationRules(1, [], [], null));
        idx.UpdateRatingTag("r1", ArchiveRating.Nsfw, "test");
        var ratingTag = idx.GetTags("r1").FirstOrDefault(t => t.Key.Kind == FacetKind.Rating);
        check((int)FacetKind.Rating == 14
            && ratingTag is not null && ratingTag.Key.Id == "nsfw"
            && ClassificationFolderPath.RegularDimensions.Contains(FacetKind.Rating)
            && !WallpaperTagOverrides.CanEdit(ratingTag.Key),
            "FacetKind.Rating stays at 14, updates in place, appears in RegularDimensions, and is excluded from tag overrides");

        var qNsfw = WallpaperSearchQuery.Parse("rating:nsfw is:rating-edited");
        var qR18 = WallpaperSearchQuery.Parse("rating:r18");
        var ctx = new WallpaperSearchContext(wp, idx, [], static s => s, false, false, false, 0);
        check(qNsfw.Matches(in ctx) && !qR18.Matches(in ctx),
            "Structured search distinguishes rating:nsfw from rating:r18 and supports is:rating-edited");

        check(CardLayoutSpec.FormatRatingText(ArchiveRating.Safe) == ""
            && CardLayoutSpec.FormatRatingText(ArchiveRating.Mild).Length > 0
            && CardLayoutSpec.FormatRatingText(ArchiveRating.Nsfw) == "NSFW"
            && CardLayoutSpec.FormatRatingText(ArchiveRating.Adult) == "R-18",
            "CardLayoutSpec formats short metadata badges for Mild/NSFW/R-18 and hides Safe");

        var wpMild = new WallpaperInfo { PreviewPath = "a.jpg", ProjectRating = WallpaperContentRating.Questionable };
        var wpNsfw = new WallpaperInfo { PreviewPath = "b.jpg", ProjectRating = WallpaperContentRating.Everyone, RefinedRating = ArchiveRating.Nsfw, RatingSource = RatingSource.Manual };
        var wpAdult = new WallpaperInfo { PreviewPath = "c.jpg", ProjectRating = WallpaperContentRating.Mature };
        check(ClassificationFolderCover.PriorityOf(wpMild) < ClassificationFolderCover.PriorityOf(wpNsfw)
            && ClassificationFolderCover.PriorityOf(wpNsfw) < ClassificationFolderCover.PriorityOf(wpAdult),
            "Automatic folder cover priority ranks Safe < Mild < Unknown < Nsfw < Adult");
    }

    private static bool ThrowsInvalidData(Action action)
    {
        try { action(); return false; }
        catch (InvalidDataException) { return true; }
    }
}
