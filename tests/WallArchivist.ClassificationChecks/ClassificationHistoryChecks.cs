using WallArchivist.Classification;
using WallArchivist.Services;

internal static class ClassificationHistoryChecks
{
    public static void Run(Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wallarchivist-history-");
        try
        {
            var rules = ClassificationRules.Parse("""
                {"version":1,"works":[{"id":"aurora","name":"Test Aurora","aliases":["SkyAlias"],
                    "characters":[{"id":"ember","name":"Test Ember","requiresWork":true}]},
                    {"id":"other","name":"Another Series"}],
                 "scenery":[{"id":"lake","name":"Moon Lake"}],
                 "items":{"101":{"workIds":["aurora"],"characters":[{"workId":"aurora","characterId":"ember","evidence":"private clue"}],
                                "customTags":["private custom"],"vision":{"source":"private source"}},
                          "103":{"sceneryIds":["lake"]},"104":{"customTags":["private custom"]},
                          "105":{"workIds":["other"]}}}
                """);
            var store = new ClassificationStore(temp.FullName, Path.Combine(temp.FullName, "defaults.json"));
            store.SaveRules(rules);
            var community = ClassificationRules.Parse("""
                {"version":1,"works":[{"id":"public","name":"Community Only"}],"items":{"106":{"workIds":["public"]}}}
                """);
            var effective = CommunityClassification.Combine(community, rules);
            var empty = new Dictionary<string, WallpaperTagOverrides>();
            static WallpaperInfo Row(string id, string title, WallpaperContentRating rating = WallpaperContentRating.Everyone) =>
                new() { ProjectJsonPath = $"old-private-folder/{id}/project.json", Title = title, WorkshopId = id, ProjectRating = rating };
            ClassificationIndex Build(params WallpaperInfo[] all) => new(all.Select(w =>
                new ClassificationInput(w.ProjectJsonPath!, w.WorkshopId, w.Title!, null, null, [], [], null, null)), effective);
            var assigned = Row("101", "private title");
            var title = Row("102", "SkyAlias Test Ember Moon Lake");
            var adult = Row("103", "private adult");
            var again = Row("106", "Community Only");
            var installed = new[] { assigned, title, adult, again };
            var index = Build(installed);
            var live = ClassificationHistory.Refresh(temp.FullName, rules, effective, index, installed);
            check(!live.StorageError && live.Missing(rules, index, empty, ["101","102","103","106"], false)
                .Select(i => i.Id).SequenceEqual(["105"]), "Old personal rules are eligible before the first scan, only when absent");
            adult.IsR18 = true;
            live.UpdateRating(temp.FullName, adult);
            var filename = Path.Combine(temp.FullName, ClassificationHistory.FileName);
            string stored = File.ReadAllText(filename);
            check(!stored.Contains("private") && !stored.Contains("SkyAlias") && !stored.Contains("106"),
                "History has no paths, titles, private tags, evidence or community-only assignments");

            // Steam deletes the files externally while the program is closed. Restart with an empty library.
            var personal = store.ReadRules().Rules;
            var offline = Build();
            var archive = ClassificationHistory.Refresh(temp.FullName, personal, effective, offline, []);
            var past = archive.Missing(personal, offline, empty, [], false);
            check(past.Select(p => p.Id).ToHashSet().SetEquals(["101","102","103","105"]),
                "Only personal assignments or dictionary matches enter removed history");
            var allowed = archive.Missing(personal, offline, empty, [], true);
            check(allowed.Select(p => p.Id).ToHashSet().SetEquals(["101","102"]),
                "Strict historical export excludes local R-18 and unknown ratings even after restart");
            var export = CommunityClassification.ExportContributionFromLibrary([], false, effective, offline, community, history: past);
            check(!export.Report.HasErrors && export.Report.Rules.Items?.Count == 4 &&
                export.Report.Rules.Items["102"].Characters?.Single().CharacterId == "ember" &&
                export.Report.Rules.Items["102"].SceneryIds?.Single() == "lake" && !export.Json.Contains("private"),
                "Removed records go through the normal submission sanitizer");
            var baseline = CommunityClassification.ExportContributionFromLibrary([], false, effective, offline, rules, history: past);
            check(baseline.Report.Rules.Items?.ContainsKey("101") != true, "Identical community assignment is not contributed twice");
            var without = CommunityClassification.ExportContributionFromLibrary([], false, effective, offline, community);
            check(without.Report.Rules.Items is not {Count: > 0}, "History opt-out does not leak removed assignments");
            var manual = new Dictionary<string, WallpaperTagOverrides>
            {
                ["workshop:101"] = new([], [new(FacetKind.Character, "aurora/ember")])
            };
            var corrected = archive.Missing(personal, offline, manual, [], false).Single(p => p.Id == "101");
            check(corrected.ReplaceTitle && corrected.Tags.All(t => t.Key.Kind != FacetKind.Character),
                "Manual removals still win when the wallpaper is absent");

            var changed = new WallpaperInfo { ProjectJsonPath = "other-drive/new/project.json", Title = "Untitled", WorkshopId = "102" };
            var fresh = Build(changed, assigned);
            var restored = ClassificationHistory.Refresh(temp.FullName, personal, effective, fresh, [changed, assigned]);
            var tags = fresh.GetTags(changed.ProjectJsonPath).Select(t => t.Key).ToHashSet();
            check(tags.Contains(new(FacetKind.Work, "aurora")) && tags.Contains(new(FacetKind.Character, "aurora/ember"))
                && tags.Contains(new(FacetKind.Scenery, "lake")) && fresh.Matches(changed.ProjectJsonPath, [], "ember")
                && fresh.GetTags(assigned.ProjectJsonPath!).Any(t => t.Key.Kind == FacetKind.Custom),
                "Redownloading a renamed wallpaper restores aliases, searchable tags and personal item assignments");
            check(restored.Missing(personal, fresh, empty, ["101","102"], false).All(x => x.Id != "101" && x.Id != "102"),
                "Downloads no longer count as removed");
            var changedWork = Row("102", "Another Series");
            var revised = Build(changedWork);
            ClassificationHistory.Refresh(temp.FullName, personal, effective, revised, [changedWork]);
            check(!revised.GetTags(changedWork.ProjectJsonPath!).Any(t => t.Key.Id.StartsWith("aurora", StringComparison.Ordinal)),
                "Current work identification outranks obsolete title matches");

            File.WriteAllText(filename, "{broken");
            var fallback = ClassificationHistory.Refresh(temp.FullName, personal, effective, offline, []);
            check(fallback.StorageError && File.ReadAllText(filename) == "{broken"
                && fallback.Missing(personal, offline, empty, [], false).Any(x => x.Id == "101"),
                "Unreadable history is preserved and explicit assignments still work");
        }
        finally { temp.Delete(recursive: true); }
    }
}
