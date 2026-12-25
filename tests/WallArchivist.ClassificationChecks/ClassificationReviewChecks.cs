using WallArchivist.Classification;
using WallArchivist.Services;

internal static class ClassificationReviewChecks
{
    public static void Run()
    {
        var profile = Directory.CreateTempSubdirectory("wallarchivist-review-");
        var store = new ClassificationStore(profile.FullName, Path.Combine(profile.FullName, "defaults.json"));
        string reviewPath = Path.Combine(profile.FullName, "Review", "queue.json");
        try
        {
            Assert(store.ReadReviewQueue() is null, "An existing profile can start without a review queue.");
            var baseline = ClassificationReviewQueue.Baseline(["10", "20"]);
            Assert(baseline.Pending.Count == 0, "Existing subscriptions form the baseline.");
            var detectedAt = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
            var work = new ReviewLabel(FacetKind.Work, "sample", "Sample", "Title match");
            (string, ReviewLabel[]) Propose(string id) => id switch
            {
                "30" => ("Matched", [work]),
                "40" => ("Unmatched", []),
                _ => throw new Exception("The baseline should not be proposed again.")
            };
            var observed = baseline.Observe(["10", "20", "30", "30", "40"], Propose, detectedAt);
            var matched = observed.Pending["30"];
            Assert(observed.Pending.Count == 2 && matched.Labels.SequenceEqual([work])
                && observed.Pending["40"].Labels.Length == 0, "A new ID is queued once, even with no suggested tags.");
            store.SaveReviewQueue(observed);
            var restored = store.ReadReviewQueue()!;
            Assert(restored.Pending["30"].Revision == matched.Revision && restored.Pending["30"].Labels.SequenceEqual([work])
                && ReferenceEquals(restored, restored.Observe(["10", "30", "40"], Propose, detectedAt.AddHours(1))),
                "A restart preserves proposals, and rescanning the same tags preserves their revisions.");

            var changed = restored.Observe(["30"], _ => ("Matched", [work with { Name = "Renamed" }]), detectedAt.AddHours(1));
            Assert(changed.Pending["30"].Revision != matched.Revision && changed.Pending["30"].DetectedAt == detectedAt,
                "An updated proposal invalidates an open review and retains its original detection time.");
            var completed = changed.Complete(["30"]);
            store.SaveReviewQueue(completed);
            var reopened = store.ReadReviewQueue()!;
            Assert(reopened.Pending.Keys.SequenceEqual(["40"])
                && ReferenceEquals(reopened, reopened.Observe(["30"], Propose, detectedAt.AddDays(1))),
                "A completed item stays reviewed when the same subscription returns.");

            CheckWorkshopScan(profile);
        }
        finally
        {
            File.Delete(reviewPath);
            File.Delete(reviewPath + ".previous");
            string reviewDirectory = Path.GetDirectoryName(reviewPath)!;
            if (Directory.Exists(reviewDirectory)) Directory.Delete(reviewDirectory);
            profile.Delete();
        }
    }

    private static void CheckWorkshopScan(DirectoryInfo profile)
    {
        var existing = profile.CreateSubdirectory("10");
        var added = profile.CreateSubdirectory("30");
        string existingProject = Path.Combine(existing.FullName, "project.json");
        string addedProject = Path.Combine(added.FullName, "project.json");
        try
        {
            var scanner = new WallpaperEngineService(new SteamLibraryService());
            File.WriteAllText(existingProject, """{"title":"Existing"}""");
            var loaded = scanner.ScanWallpapers(profile.FullName).Single();
            var byPath = new Dictionary<string, WallpaperInfo>(StringComparer.OrdinalIgnoreCase) { [existingProject] = loaded };
            File.WriteAllText(addedProject, """{"title":""");
            Assert(ReferenceEquals(scanner.ScanWallpapers(profile.FullName, byPath).Single(), loaded),
                "Checking reuses loaded projects and skips a partial download.");
            File.WriteAllText(addedProject, """{"title":"New subscription"}""");
            var next = scanner.ScanWallpapers(profile.FullName, byPath);
            Assert(next.Count == 2 && next.Any(wallpaper => wallpaper.WorkshopId == "30" && wallpaper.Title == "New subscription"),
                "A later check picks up the completed Workshop download.");
        }
        finally
        {
            File.Delete(addedProject);
            added.Delete();
            File.Delete(existingProject);
            existing.Delete();
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
