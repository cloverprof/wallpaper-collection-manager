using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using WallArchivist.Classification;
using WallArchivist.Services;

internal static class GallerySortingChecks
{
    public static void Run(Action<bool, string> check)
    {
        // 1. All 11 GallerySortField enum values survive Normalize and deduplicate cleanly.
        var allFields = Enum.GetValues<GallerySortField>();
        check(allFields.Length == 11, "GallerySortField has all 11 supported sort dimensions");
        var normalized = GallerySortRule.Normalize([
            new(GallerySortField.WorkshopSubscribers, true),
            new(GallerySortField.ApprovedTrophy, true),
            new(GallerySortField.WorkshopSubscribers, false),
            new(GallerySortField.CreationTime, true),
            new(GallerySortField.UpdateTime, true),
            new(GallerySortField.WorkshopFavorites, true),
            new(GallerySortField.WorkshopScore, true),
            new(GallerySortField.Random, false),
            new((GallerySortField)999, true)
        ]);
        check(normalized.Length == 7
            && normalized[0] == new GallerySortRule(GallerySortField.WorkshopSubscribers, true)
            && normalized.Any(r => r.Field == GallerySortField.ApprovedTrophy)
            && normalized.Any(r => r.Field == GallerySortField.Random),
            "GallerySortRule.Normalize preserves valid 11-dimension fields, deduplicates, and drops invalid values");

        // 2. ClassificationIndex.Options aggregates all folder sort metrics accurately.
        const string rulesJson = """
        {
          "version": 1,
          "works": [
            { "id": "alpha", "name": "Alpha" },
            { "id": "beta", "name": "Beta" }
          ]
        }
        """;
        var rules = ClassificationRules.Parse(rulesJson);
        var inputs = new[]
        {
            new ClassificationInput("a1", "1001", "Alpha One", null, "Scene", [], [], null, null),
            new ClassificationInput("a2", "1002", "Alpha Two", null, "Scene", [], [], null, null),
            new ClassificationInput("b1", "2001", "Beta One", null, "Video", [], [], null, null)
        };
        var metricsMap = new Dictionary<string, WallpaperSortMetrics>(StringComparer.OrdinalIgnoreCase)
        {
            ["a1"] = new(SubscriptionTime: 1000, DiskBytes: 50_000_000, CreationTime: 500, UpdateTime: 800,
                Subscribers: 12_000, Favorites: 3_000, Score: 0.92, IsApproved: true),
            ["a2"] = new(SubscriptionTime: 2000, DiskBytes: 75_000_000, CreationTime: 650, UpdateTime: 950,
                Subscribers: 45_000, Favorites: 2_500, Score: 0.97, IsApproved: true),
            ["b1"] = new(SubscriptionTime: 1500, DiskBytes: 20_000_000, CreationTime: 700, UpdateTime: 720,
                Subscribers: 8_000, Favorites: 9_000, Score: 0.85, IsApproved: false)
        };
        var index = new ClassificationIndex(inputs, rules);
        var options = index.Options(FacetKind.Work, inputs.Select(i => i.Key), [],
            metricsFor: key => metricsMap[key]);
        var alpha = options.Single(o => o.Key.Id == "alpha");
        var beta = options.Single(o => o.Key.Id == "beta");
        check(alpha.LatestSubscriptionTime == 2000
            && alpha.TotalBytes == 125_000_000
            && alpha.LatestCreationTime == 650
            && alpha.LatestUpdateTime == 950
            && alpha.MaxSubscribers == 45_000
            && alpha.MaxFavorites == 3_000
            && Math.Abs(alpha.BestScore - 0.97) < 0.0001
            && alpha.ApprovedCount == 2
            && beta.MaxFavorites == 9_000
            && beta.ApprovedCount == 0,
            "ClassificationIndex.Options aggregates dates, subscribers, favorites, best score, and approved trophy counts per folder");

        // 3. WorkshopSubscribedStats cache round-trip and computed properties.
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-sort-checks-");
        try
        {
            var sampleStats = new Dictionary<ulong, WorkshopSubscribedStats>
            {
                [1339064732UL] = new(
                    SubscribedUnix: 1_710_000_000,
                    CreatedUnix: 1_520_000_000,
                    UpdatedUnix: 1_700_000_000,
                    Subscribers: 152_400,
                    LifetimeSubscribers: 210_000,
                    Favorites: 48_900,
                    VotesUp: 4_850,
                    VotesDown: 150,
                    Score: 0.961f,
                    AcceptedForUse: true),
                [2780710296UL] = new(
                    SubscribedUnix: 1_720_000_000,
                    CreatedUnix: 1_650_000_000,
                    UpdatedUnix: 1_690_000_000,
                    Subscribers: 8_200,
                    LifetimeSubscribers: 9_100,
                    Favorites: 1_200,
                    VotesUp: 0,
                    VotesDown: 0,
                    Score: 0.88f,
                    AcceptedForUse: false)
            };
            WorkshopSubscriptions.SaveStatsCache(tempDir.FullName, sampleStats);
            var reloaded = WorkshopSubscriptions.ReadStatsCache(tempDir.FullName);
            check(reloaded.Count == 2
                && reloaded[1339064732UL].Subscribers == 152_400
                && reloaded[1339064732UL].Favorites == 48_900
                && reloaded[1339064732UL].CreatedUnix == 1_520_000_000
                && reloaded[1339064732UL].UpdatedUnix == 1_700_000_000
                && reloaded[1339064732UL].AcceptedForUse
                && reloaded[1339064732UL].ApprovalPercent == 97
                && reloaded[2780710296UL].ApprovalPercent == 88
                && Math.Abs(reloaded[2780710296UL].EffectiveScore - 0.88) < 0.001,
                "WorkshopSubscriptions stats cache round-trips and computes approval percentage cleanly");

            // 4. WallpaperEngineService reads "approved": true and backfills legacy null IsApproved cache entries.
            var workshopDir = tempDir.CreateSubdirectory("workshop");
            var approvedItemDir = workshopDir.CreateSubdirectory("1339064732");
            var regularItemDir = workshopDir.CreateSubdirectory("999000111");
            string approvedProject = Path.Combine(approvedItemDir.FullName, "project.json");
            string regularProject = Path.Combine(regularItemDir.FullName, "project.json");
            File.WriteAllText(approvedProject, """{"title":"Approved Scene","approved":true,"type":"Scene","tags":["Approved"]}""");
            File.WriteAllText(regularProject, """{"title":"Regular Scene","type":"Scene","tags":["Anime"]}""");

            var cache = WallpaperScanCache.Load(tempDir.FullName);
            var approvedFi = new FileInfo(approvedProject);
            var regularFi = new FileInfo(regularProject);
            // Seed legacy cache entries with IsApproved = null to test automatic 1-time backfill.
            cache.Set(approvedProject, new CachedWallpaperScan(
                approvedFi.LastWriteTimeUtc.Ticks, approvedFi.Length,
                Directory.GetLastWriteTimeUtc(approvedItemDir.FullName).Ticks, 1024,
                "Approved Scene", null, null, "Scene", null, 0, ["Anime"], IsApproved: null));
            cache.Set(regularProject, new CachedWallpaperScan(
                regularFi.LastWriteTimeUtc.Ticks, regularFi.Length,
                Directory.GetLastWriteTimeUtc(regularItemDir.FullName).Ticks, 1024,
                "Regular Scene", null, null, "Scene", null, 0, ["Anime"], IsApproved: null));

            var scanner = new WallpaperEngineService(new SteamLibraryService());
            var scanned = scanner.ScanWallpapers(workshopDir.FullName, scanCache: cache);
            var approvedInfo = scanned.Single(w => w.WorkshopId == "1339064732");
            var regularInfo = scanned.Single(w => w.WorkshopId == "999000111");
            cache.SaveIfDirty();
            var reloadedCache = WallpaperScanCache.Load(tempDir.FullName);
            check(approvedInfo.IsApproved
                && !regularInfo.IsApproved
                && approvedInfo.LocalCreatedUnix > 0
                && approvedInfo.LocalModifiedUnix > 0
                && reloadedCache.TryGet(approvedProject, out var cachedApproved) && cachedApproved.IsApproved == true
                && reloadedCache.TryGet(regularProject, out var cachedRegular) && cachedRegular.IsApproved == false,
                "WallpaperEngineService reads approved:true, populates local timestamps, and backfills legacy null IsApproved cache entries");
        }
        finally
        {
            if (tempDir.Exists) tempDir.Delete(recursive: true);
        }
    }
}
