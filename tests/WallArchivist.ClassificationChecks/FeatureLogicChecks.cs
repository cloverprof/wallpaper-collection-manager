using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class FeatureLogicChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckSavedViewSpecialFolders(check);
        CheckLocalCategoryEditGuard(check);
        CheckFavoritesBatchAndCaseInsensitive(check);
        CheckSmartSearchQuery(check);
        CheckUndoManager(check);
        CheckFilteredShuffleBag(check);
        CheckLibraryHealthScanner(check);
        CheckClassificationDiffPreview(check);
        CheckSimilarIgnoreAndClassify(check);
        CheckSavedViewUpgradeRoundTrip(check);
        CheckReviewQueueBatchCompleteAndSetAllFolders(check);
        CheckSearchSyntaxTokenToggle(check);
        Console.WriteLine("Feature logic checks passed.");
    }

    private static void CheckSavedViewSpecialFolders(Action<bool, string> check)
    {
        var unknownWork = new SavedGalleryFolder(new FacetKey(FacetKind.Work, ""), "作品待确认");
        var unknownAuthor = new SavedGalleryFolder(new FacetKey(FacetKind.Author, ""), "作者未知");
        var unknownType = new SavedGalleryFolder(new FacetKey(FacetKind.Type, ""), "类型未知");
        var badScenery = new SavedGalleryFolder(new FacetKey(FacetKind.Scenery, ""), "无效");
        var view = new SavedGalleryView("Unclassified", [unknownWork, unknownAuthor, unknownType, badScenery],
            new() { [0] = FacetKind.Work }, 0, false, "", "", true, false, []);
        var normalized = SavedGalleryView.Normalize([view]);
        check(normalized.Length == 1 && normalized[0].Folders.Length == 3
            && normalized[0].Folders[0].Key == unknownWork.Key
            && normalized[0].Folders[1].Key == unknownAuthor.Key
            && normalized[0].Folders[2].Key == unknownType.Key,
            "SavedGalleryView preserves known special empty-ID folders and trims invalid empty ones");
    }

    private static void CheckLocalCategoryEditGuard(Action<bool, string> check)
    {
        check(ClassificationRules.CanEditCategory(new FacetKey(FacetKind.Work, "waves")),
            "Standard work category remains editable");
        check(!ClassificationRules.CanEditCategory(new FacetKey(FacetKind.Work, "local:custom-work")),
            "Local manual-only work category is not treated as rule-editable");
        check(!ClassificationRules.CanEditCategory(new FacetKey(FacetKind.Character, "waves/local:oc")),
            "Local manual-only character category is not treated as rule-editable");
        check(!ClassificationRules.CanEditCategory(new FacetKey(FacetKind.Scenery, "local:neon")),
            "Local manual-only scenery category is not treated as rule-editable");
    }

    private static void CheckFavoritesBatchAndCaseInsensitive(Action<bool, string> check)
    {
        string? originalProfile = Environment.GetEnvironmentVariable(LocalDataPaths.ProfileVariable);
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-feat-fav-");
        try
        {
            Environment.SetEnvironmentVariable(LocalDataPaths.ProfileVariable, tempDir.FullName);
            var service = new FavoritesService();
            string pathA = Path.Combine(tempDir.FullName, "WpA", "project.json");
            string pathAUpper = pathA.ToUpperInvariant();
            string pathB = Path.Combine(tempDir.FullName, "WpB", "project.json");

            service.AddGroup("Anime");
            service.AddGroupToWallpapers([pathA, pathB], "Anime");
            service.SetR18Batch([pathAUpper, pathB], true);

            var meta = service.GetAllMetadataMap();
            check(meta.Count == 2, "Case-insensitive metadata keys avoid duplicate entries across casing differences");
            check(service.GetGroups(pathAUpper)?.Contains("Anime") == true
                && service.GetGroups(pathB)?.Contains("Anime") == true,
                "Batch AddGroupToWallpapers applies to all target wallpapers in one write");
            check(service.IsR18(pathA) && service.IsR18(pathB),
                "Batch SetR18Batch sets R18 across casing-variant paths");

            service.RemoveGroupFromWallpapers([pathA, pathB], "Anime");
            check(service.GetGroups(pathA) is null && service.GetGroups(pathB) is null,
                "Batch RemoveGroupFromWallpapers removes group cleanly");
        }
        finally
        {
            Environment.SetEnvironmentVariable(LocalDataPaths.ProfileVariable, originalProfile);
            try { tempDir.Delete(recursive: true); } catch { }
        }
    }

    private static void CheckSmartSearchQuery(Action<bool, string> check)
    {
        var rules = ClassificationRules.Parse("""
        {
          "version": 1,
          "works": [
            { "id": "waves", "name": "鸣潮", "aliases": ["Wuthering Waves"], "characters": [
              { "id": "shore", "name": "守岸人", "aliases": ["Shorekeeper"] }
            ] },
            { "id": "genshin", "name": "原神", "characters": [
              { "id": "raiden", "name": "雷电将军", "aliases": ["Raiden Shogun"] }
            ] }
          ],
          "scenery": [
            { "id": "night", "name": "夜景", "aliases": ["Night"] }
          ]
        }
        """);

        var w1 = new WallpaperInfo
        {
            ProjectJsonPath = "p1", WorkshopId = "3644280276", Title = "鸣潮 守岸人 夜景 4K",
            WallpaperType = "video", ProjectRating = WallpaperContentRating.Everyone,
            Groups = ["桌面主力"]
        };
        var w2 = new WallpaperInfo
        {
            ProjectJsonPath = "p2", WorkshopId = "1234567890", Title = "原神 Raiden Shogun",
            WallpaperType = "scene", ProjectRating = WallpaperContentRating.Mature, IsR18 = true
        };
        var w3 = new WallpaperInfo
        {
            ProjectJsonPath = "p3", WorkshopId = "999888777", Title = "Abstract Waves",
            WallpaperType = "web", ProjectRating = WallpaperContentRating.Everyone
        };

        var inputs = new[]
        {
            new ClassificationInput("p1", "3644280276", w1.Title!, null, "video", ["Anime"], [], "a1", "Alice"),
            new ClassificationInput("p2", "1234567890", w2.Title!, null, "scene", ["Anime"], [], "a2", "Bob"),
            new ClassificationInput("p3", "999888777", w3.Title!, null, "web", ["Abstract"], [], "a3", "Carol")
        };
        var index = new ClassificationIndex(inputs, rules);

        WallpaperSearchContext Ctx(WallpaperInfo wp, bool manual = false, bool weFav = false, bool approved = false, long bytes = 0) =>
            new(wp, index, wp.Groups?.Select(g => "手动分组：" + g).ToArray() ?? [], TextKey.Normalize, manual, weFav, approved, bytes);

        var c1 = Ctx(w1, manual: true, weFav: true, approved: true, bytes: 150L * 1024 * 1024);
        var c2 = Ctx(w2, manual: false, weFav: false, approved: false, bytes: 40L * 1024 * 1024);
        var c3 = Ctx(w3, manual: false, weFav: false, approved: false, bytes: 10L * 1024 * 1024);

        // Multi-word AND across different tags/fields
        var qMulti = WallpaperSearchQuery.Parse("鸣潮 守岸人 夜景");
        check(qMulti.Matches(c1) && !qMulti.Matches(c2) && !qMulti.Matches(c3),
            "Multi-word AND search matches across separate work/character/scenery tags");

        // Negation & shorthand exclusions
        var qNeg = WallpaperSearchQuery.Parse("-r18 -web");
        check(qNeg.Matches(c1) && !qNeg.Matches(c2) && !qNeg.Matches(c3),
            "Negated shorthands -r18 and -web exclude matching items");

        // Chinese & English structured field prefixes
        var qTypeWork = WallpaperSearchQuery.Parse("类型:视频 作品:鸣潮 分组:桌面主力");
        check(qTypeWork.Matches(c1) && !qTypeWork.Matches(c2),
            "Chinese structured prefixes (类型/作品/分组) match accurately");

        var qCharEng = WallpaperSearchQuery.Parse("char:\"Raiden Shogun\" rating:r18 type:scene");
        check(qCharEng.Matches(c2) && !qCharEng.Matches(c1),
            "Quoted English structured query (char/rating/type) matches accurately");

        // Workshop URL & ID direct paste
        var qUrl = WallpaperSearchQuery.Parse("https://steamcommunity.com/sharedfiles/filedetails/?id=3644280276");
        check(qUrl.Matches(c1) && !qUrl.Matches(c2),
            "Pasting Steam Workshop URL matches exact Workshop ID");

        // State & disk size qualifiers
        var qState = WallpaperSearchQuery.Parse("is:fav is:manual is:approved size:>100m");
        check(qState.Matches(c1) && !qState.Matches(c2),
            "State (fav/manual/approved) and size:>100m qualifiers match accurately");

        var qUnclassified = WallpaperSearchQuery.Parse("状态:未分类 size:<20m");
        check(qUnclassified.Matches(c3) && !qUnclassified.Matches(c1) && !qUnclassified.Matches(c2),
            "Unclassified state and size:<20m match accurately");
    }

    private static void CheckUndoManager(Action<bool, string> check)
    {
        var undo = new LibraryUndoManager();
        check(!undo.CanUndo && undo.Count == 0 && undo.PeekDescription is null,
            "Fresh undo manager starts empty");

        int state = 0;
        for (int i = 1; i <= LibraryUndoManager.MaxEntries + 5; i++)
        {
            int prev = i - 1;
            int step = i;
            state = step;
            undo.Push($"Step {step}", () => state = prev);
        }
        check(undo.Count == LibraryUndoManager.MaxEntries && undo.PeekDescription == $"Step {LibraryUndoManager.MaxEntries + 5}",
            "Undo manager caps entries at MaxEntries and keeps the newest actions");

        check(undo.TryUndo(out string desc1) && desc1 == $"Step {LibraryUndoManager.MaxEntries + 5}" && state == LibraryUndoManager.MaxEntries + 4,
            "TryUndo pops LIFO and invokes rollback callback");

        undo.Clear();
        check(!undo.CanUndo && !undo.TryUndo(out _), "Clear empties undo stack cleanly");
    }

    private static void CheckFilteredShuffleBag(Action<bool, string> check)
    {
        var bag = new FilteredShuffleBag();
        var items = new[]
        {
            new WallpaperInfo { ProjectJsonPath = @"C:\fake\1\project.json", Title = "One" },
            new WallpaperInfo { ProjectJsonPath = @"C:\fake\2\project.json", Title = "Two" },
            new WallpaperInfo { ProjectJsonPath = @"C:\fake\3\project.json", Title = "Three" }
        };

        var seenFirstRound = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? prev = null;
        for (int i = 0; i < 3; i++)
        {
            var picked = bag.PickNext(items, nextIndex: _ => 0, requireExistingFile: false);
            check(picked is not null && seenFirstRound.Add(picked.ProjectJsonPath!),
                "Shuffle bag visits every candidate once before repeating");
            prev = picked!.ProjectJsonPath;
        }
        // Next pick triggers rollover and must not immediately repeat prev
        var rollover = bag.PickNext(items, nextIndex: _ => 0, requireExistingFile: false);
        check(rollover is not null && !string.Equals(rollover.ProjectJsonPath, prev, StringComparison.OrdinalIgnoreCase),
            "Shuffle bag rollover avoids immediate back-to-back repeat");

        check(bag.PickNext([], requireExistingFile: false) is null,
            "Shuffle bag returns null for empty scope");
    }

    private static void CheckLibraryHealthScanner(Action<bool, string> check)
    {
        var tempRoot = Directory.CreateTempSubdirectory("wallarchivist-health-");
        try
        {
            var wsRoot = tempRoot.CreateSubdirectory("workshop");
            var profileDir = tempRoot.CreateSubdirectory("profile");

            // 1. Valid wallpaper with preview and payload
            var wpGoodDir = wsRoot.CreateSubdirectory("1001");
            string wpGoodProj = Path.Combine(wpGoodDir.FullName, "project.json");
            string wpGoodPrev = Path.Combine(wpGoodDir.FullName, "preview.jpg");
            File.WriteAllText(wpGoodProj, """{"title":"Good","type":"video","preview":"preview.jpg"}""");
            File.WriteAllBytes(wpGoodPrev, new byte[4096]);

            // 2. Valid wallpaper with missing preview
            var wpNoPrevDir = wsRoot.CreateSubdirectory("1002");
            string wpNoPrevProj = Path.Combine(wpNoPrevDir.FullName, "project.json");
            File.WriteAllText(wpNoPrevProj, """{"title":"NoPreview","type":"scene"}""");

            // 3. Corrupt workshop folders (missing project.json, broken JSON)
            var wpMissingDir = wsRoot.CreateSubdirectory("1003");
            var wpBrokenDir = wsRoot.CreateSubdirectory("1004");
            File.WriteAllText(Path.Combine(wpBrokenDir.FullName, "project.json"), "{broken json");

            var loaded = new[]
            {
                new WallpaperInfo { WorkshopId = "1001", Title = "Good", WallpaperType = "video", ProjectJsonPath = wpGoodProj, PreviewPath = wpGoodPrev },
                new WallpaperInfo { WorkshopId = "1002", Title = "NoPreview", WallpaperType = "scene", ProjectJsonPath = wpNoPrevProj, PreviewPath = Path.Combine(wpNoPrevDir.FullName, "gone.jpg") }
            };

            // Seed orphaned manual override + metadata + favorite
            var manualOverrides = new Dictionary<string, WallpaperTagOverrides>(StringComparer.OrdinalIgnoreCase)
            {
                ["workshop:1001"] = new([new ClassificationTag(new FacetKey(FacetKind.Custom, "ok"), "ok", "")], []),
                ["workshop:9999"] = new([new ClassificationTag(new FacetKey(FacetKind.Custom, "stale"), "stale", "")], [])
            };
            File.WriteAllText(Path.Combine(profileDir.FullName, "classification.manual.json"),
                System.Text.Json.JsonSerializer.Serialize(manualOverrides, ClassificationRules.JsonOptions));
            var fav = new FavoritesService(profileDir.FullName);
            fav.AddFavorite(wpGoodProj);
            fav.AddFavorite("workshop:8888");
            fav.SetAlias("workshop:7777", "Stale Alias");

            var report = LibraryHealthScanner.Scan(
                loaded, [wsRoot.FullName], profileDir.FullName, manualOverrides,
                new Dictionary<string, long>(), null);

            check(report.TotalWallpapers == 2 && report.WorkshopRootCount == 1,
                "Health scanner counts loaded wallpapers and workshop roots");
            check(report.CorruptProjects.Length == 2
                && report.CorruptProjects.Any(c => c.WorkshopId == "1003")
                && report.CorruptProjects.Any(c => c.WorkshopId == "1004"),
                "Health scanner detects missing and corrupt project.json directories");
            check(report.MissingPreviews.Length == 1 && report.MissingPreviews[0].WorkshopId == "1002",
                "Health scanner detects missing preview files");
            check(report.OrphanedRecords.Length == 3,
                "Health scanner detects orphaned manual override, metadata, and favorite records");
            check(report.LargestWallpapers.Length >= 1 && report.LargestWallpapers[0].WorkshopId == "1001",
                "Health scanner ranks largest wallpapers accurately");

            // Safe opt-in cleanup must ONLY clean profile JSON and leave all workshop directories intact
            int cleaned = LibraryHealthScanner.CleanupOrphanRecords(profileDir.FullName, report.OrphanedRecords);
            check(cleaned == 3
                && Directory.Exists(wpMissingDir.FullName)
                && Directory.Exists(wpBrokenDir.FullName)
                && File.Exists(Path.Combine(profileDir.FullName, "classification.manual.json.previous"))
                && fav.GetFavorites().Contains(wpGoodProj),
                "Safe orphan cleanup removes only orphaned JSON records with backup and never deletes wallpaper folders");
        }
        finally
        {
            try { tempRoot.Delete(recursive: true); } catch { }
        }
    }

    private static void CheckClassificationDiffPreview(Action<bool, string> check)
    {
        var before = ClassificationRules.Parse("""
        {
          "version": 1,
          "works": [
            { "id": "waves", "name": "鸣潮", "characters": [{ "id": "shore", "name": "守岸人" }] }
          ],
          "scenery": []
        }
        """);
        var after = ClassificationRules.Parse("""
        {
          "version": 1,
          "works": [
            { "id": "waves", "name": "鸣潮", "characters": [{ "id": "shore", "name": "守岸人" }] },
            { "id": "genshin", "name": "原神", "characters": [{ "id": "hutao", "name": "胡桃" }] }
          ],
          "scenery": [{ "id": "night", "name": "夜景" }]
        }
        """);
        var inputs = new[]
        {
            new ClassificationInput("k1", "1", "鸣潮 守岸人", null, "video", [], [], null, null),
            new ClassificationInput("k2", "2", "原神 胡桃 夜景", null, "scene", [], [], null, null)
        };

        var diffAdd = ClassificationDiffPreview.ComputeImpact(inputs, before, after);
        check(diffAdd.AddedWorks.SequenceEqual(["原神"])
            && diffAdd.AddedCharacters == 1
            && diffAdd.AddedScenery.SequenceEqual(["夜景"])
            && diffAdd.GainedCount == 1 && diffAdd.LostCount == 0
            && diffAdd.Samples.Length == 1 && diffAdd.Samples[0].Title == "原神 胡桃 夜景",
            "Diff preview reports added works/characters/scenery and local library gained tags");

        var diffReplaceLoss = ClassificationDiffPreview.ComputeImpact(inputs, after, before);
        check(diffReplaceLoss.LostCount == 1 && diffReplaceLoss.GainedCount == 0,
            "Diff preview flags local wallpapers losing tags under destructive replace");
    }

    private static void CheckSimilarIgnoreAndClassify(Action<bool, string> check)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"wallarch-sim-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string k1 = SimilarIgnoreStore.MakePairKey("B", "a");
            string k2 = SimilarIgnoreStore.MakePairKey("a", "b");
            check(k1 == "a||b" && k1 == k2, "SimilarIgnoreStore canonicalizes pair keys symmetrically");

            SimilarIgnoreStore.Save(tempDir, [k1, "invalid", k2]);
            var loaded = SimilarIgnoreStore.Load(tempDir);
            check(loaded.Count == 1 && loaded.Contains("a||b"), "SimilarIgnoreStore saves and loads normalized pairs");

            static byte[] MakePattern(bool horizontal)
            {
                byte[] bgra = new byte[32 * 32 * 4];
                for (int y = 0; y < 32; y++)
                    for (int x = 0; x < 32; x++)
                    {
                        int i = (y * 32 + x) * 4;
                        byte v = (byte)(horizontal ? x * 8 : (31 - y) * 8);
                        bgra[i] = horizontal ? v : (byte)40;
                        bgra[i + 1] = horizontal ? (byte)60 : v;
                        bgra[i + 2] = horizontal ? (byte)(255 - v) : (byte)200;
                        bgra[i + 3] = 255;
                    }
                return bgra;
            }

            var sigA = SimilarWallpaperMatcher.CreateSignature(MakePattern(true), 32, 32, 16d / 9d);
            var sigB = SimilarWallpaperMatcher.CreateSignature(MakePattern(false), 32, 32, 16d / 9d);
            check(sigA is not null && sigB is not null
                && SimilarWallpaperMatcher.ClassifyMatch(sigA, sigA) == SimilarMatchKind.FullFrame
                && SimilarWallpaperMatcher.ClassifyMatch(sigA, sigB) == SimilarMatchKind.None,
                "SimilarWallpaperMatcher classifies identical signatures as FullFrame and orthogonal patterns as None");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void CheckSavedViewUpgradeRoundTrip(Action<bool, string> check)
    {
        var raw = new SavedGalleryView("  Pinned Video  ", [], new(), 0, false, "type:video", "", true, true, [],
            WallpaperRatingFilter.Everyone | WallpaperRatingFilter.Questionable, UnclassifiedOnly: true, Pinned: true);
        var normalized = SavedGalleryView.Normalize([raw]);
        check(normalized.Length == 1
            && normalized[0].Name == "Pinned Video"
            && normalized[0].UnclassifiedOnly
            && normalized[0].Pinned
            && normalized[0].GetAgeRatings() == (WallpaperRatingFilter.Everyone | WallpaperRatingFilter.Questionable),
            "SavedGalleryView preserves Pinned, UnclassifiedOnly, and AgeRatings flags through normalization");
    }

    private static void CheckReviewQueueBatchCompleteAndSetAllFolders(Action<bool, string> check)
    {
        var q = ClassificationReviewQueue.Baseline(["1"])
            .Observe(["1", "2", "3", "4"], id => (id, []), DateTimeOffset.UtcNow);
        var completed = q.Complete(["2", "3"]);
        check(q.Pending.Count == 3
            && completed.Pending.Count == 1
            && completed.Pending.ContainsKey("4"),
            "ClassificationReviewQueue.Complete removes multiple pending reviews in one batch");

        string tempDir = Path.Combine(Path.GetTempPath(), $"wallarch-sets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new WallpaperSetStore(tempDir);
            store.Load();
            Guid rootId = store.CreateFolder(null, "Root");
            store.CreateFolder(rootId, "Child");
            check(store.AllFolders.Count == 2, "WallpaperSetStore.AllFolders tracks created folders");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void CheckSearchSyntaxTokenToggle(Action<bool, string> check)
    {
        check(WallpaperSearchQuery.ToggleSyntaxToken("", "type:video") == "type:video"
            && WallpaperSearchQuery.ToggleSyntaxToken("type:video", "type:video") == ""
            && WallpaperSearchQuery.ToggleSyntaxToken("原神 type:video", "type:video") == "原神"
            && WallpaperSearchQuery.ToggleSyntaxToken("原神", "-r18") == "原神 -r18"
            && WallpaperSearchQuery.ToggleSyntaxToken("原神", "work:") == "原神 work:"
            && WallpaperSearchQuery.ToggleSyntaxToken("原神 work:", "work:") == "原神 work:",
            "WallpaperSearchQuery.ToggleSyntaxToken inserts, removes, and preserves tokens accurately");
    }
}
