using System.Text;
using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class SlopWaveS1BugRegressionChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckVaultAutoBackupFlushesBeforeFingerprint(check);
        CheckFavoritesSetCategoryCaseInsensitiveAndWriteFaultGuard(check);
        CheckSwitchHistoryPublicSafeNotBypassedBySceneryPredicate(check);
        CheckThemePresetAndFxMergeRecoverFromCorruptLocalJson(check);
        CheckImageCacheShutdownGuardNoPostShutdownLeak(check);
        CheckBilibiliComparisonPlanRespectsCanSelectDirectlyWhenEvalNull(check);
        CheckWorkshopPersistedSearchQueryEqualsRequiredTagGroups(check);
        CheckScreenshotCoordinatorDisposeClearsCards(check);
        Console.WriteLine("SLOP Wave S1 P0/P1 bug regression checks passed.");
    }

    private static void CheckVaultAutoBackupFlushesBeforeFingerprint(Action<bool, string> check)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"wa-s1-vault-{Guid.NewGuid():N}");
        string profileDir = Path.Combine(tempRoot, "profile");
        string backupDir = Path.Combine(tempRoot, "backups");
        Directory.CreateDirectory(profileDir);
        try
        {
            // Seed meaningful personal data so anti-clobber guard passes.
            var favs = new FavoritesService(profileDir);
            favs.AddFavorite(@"C:\Wallpapers\1001\project.json");

            using var sessionStore = new SessionStateStore(profileDir, debounceMs: 10_000);
            sessionStore.SaveImmediate(new SessionState { SearchText = "initial" });

            var clock = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);
            using var vault = new PersonalDataVaultService(
                profileDir,
                backupDir,
                utcNow: () => clock,
                minAutoBackupIntervalSeconds: 0,
                sessionStateStore: sessionStore);

            var first = vault.RunAutoBackup(enabled: true, force: false, ignoreInterval: true);
            check(first.Performed, "S1 s1-002: Initial RunAutoBackup creates first snapshot");

            // Mutate SessionStateStore with a long debounce (unflushed in memory!).
            sessionStore.UpdateWindowState(
                SessionWindowMode.Windowed,
                new SessionWindowBounds(120, 80, 1280, 760),
                isMaximized: false,
                immediate: false);

            clock = clock.AddMinutes(5);
            var second = vault.RunAutoBackup(enabled: true, force: false, ignoreInterval: true);
            check(second.Performed,
                "S1 s1-002: RunAutoBackup flushes live stores before computing fingerprint so unflushed session changes trigger a fresh backup");

            // Calling again with no further changes must be skipped as unchanged.
            clock = clock.AddMinutes(5);
            var third = vault.RunAutoBackup(enabled: true, force: false, ignoreInterval: true);
            check(!third.Performed && string.Equals(third.SkipReason, "No changes since last snapshot.", StringComparison.Ordinal),
                "S1 s1-002: Subsequent RunAutoBackup with no new changes skips cleanly with updated fingerprint");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void CheckFavoritesSetCategoryCaseInsensitiveAndWriteFaultGuard(Action<bool, string> check)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"wa-s1-favs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var svc = new FavoritesService(tempDir);
            svc.SetCategory(@"C:\Wallpapers\Demo\project.json", "Anime");
            svc.SetCategory(@"c:\wallpapers\demo\PROJECT.JSON", "Scenery");

            string rawJson = File.ReadAllText(Path.Combine(tempDir, "categories.json"));
            var rawDict = JsonSerializer.Deserialize<Dictionary<string, string>>(rawJson)!;
            check(rawDict.Count == 1
                && string.Equals(svc.GetCategory(@"C:\Wallpapers\Demo\project.json"), "Scenery", StringComparison.Ordinal),
                $"S1 s1-005: FavoritesService.SetCategory merges Windows paths case-insensitively without duplicate keys (count={rawDict.Count})");

            var emptySnap = svc.SetDisplayNames(new Dictionary<string, (string? Previous, string? Name)>());
            check(emptySnap is not null, "S1 s1-004: SetDisplayNames empty early-return reads safely under _metadataLock");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void CheckSwitchHistoryPublicSafeNotBypassedBySceneryPredicate(Action<bool, string> check)
    {
        var safeWp = new WallpaperInfo
        {
            ProjectJsonPath = @"C:\w\1\project.json",
            Title = "Safe Scenery",
            WorkshopRating = WallpaperContentRating.Everyone
        };
        var matureWp = new WallpaperInfo
        {
            ProjectJsonPath = @"C:\w\2\project.json",
            Title = "Mature Scenery",
            WorkshopRating = WallpaperContentRating.Mature
        };

        var filtered = WallpaperSwitchHistory.FilterAllowedWallpapers(
            [safeWp, matureWp],
            publicSafeOnly: true,
            sceneryPredicate: static _ => true);

        check(filtered.Length == 1 && ReferenceEquals(filtered[0], safeWp),
            $"S1 s1-008: FilterAllowedWallpapers enforces publicSafeOnly even when sceneryPredicate is provided (kept={filtered.Length})");
    }

    private static void CheckThemePresetAndFxMergeRecoverFromCorruptLocalJson(Action<bool, string> check)
    {
        byte[] corruptLocal = Encoding.UTF8.GetBytes("{corrupt local json");

        // ThemePresetStore.MergeJsonBytes (s2-028)
        string tempPresets = Path.Combine(Path.GetTempPath(), $"wa-s1-presets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempPresets);
        try
        {
            var store = new ThemePresetStore(tempPresets);
            store.Create("Imported Sunset", new AppearanceSettings());
            byte[] validImported = File.ReadAllBytes(Path.Combine(tempPresets, ThemePresetStore.FileName));

            byte[] mergedPresets = ThemePresetStore.MergeJsonBytes(corruptLocal, validImported);
            string mergedPresetsText = Encoding.UTF8.GetString(mergedPresets);
            check(mergedPresetsText.Contains("Imported Sunset", StringComparison.Ordinal),
                "S1 s2-028: ThemePresetStore.MergeJsonBytes recovers valid imported presets when local JSON is corrupt");
        }
        finally
        {
            try { Directory.Delete(tempPresets, recursive: true); } catch { }
        }

        // WallpaperFxStore.MergeJsonBytes (s2-029)
        string tempFx = Path.Combine(Path.GetTempPath(), $"wa-s1-fx-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempFx);
        try
        {
            var fxStore = new WallpaperFxStore(tempFx);
            var customFx = WallpaperFxProfile.CreateDefault();
            customFx.Enabled = true;
            customFx.Temperature = 25;
            fxStore.ApplyToKeys(["scene_12345"], customFx);
            byte[] validFxImported = File.ReadAllBytes(Path.Combine(tempFx, WallpaperFxStore.FileName));

            byte[] mergedFx = WallpaperFxStore.MergeJsonBytes(corruptLocal, validFxImported);
            string mergedFxText = Encoding.UTF8.GetString(mergedFx);
            check(mergedFxText.Contains("scene_12345", StringComparison.Ordinal),
                "S1 s2-029: WallpaperFxStore.MergeJsonBytes recovers valid imported FX profiles when local JSON is corrupt");
        }
        finally
        {
            try { Directory.Delete(tempFx, recursive: true); } catch { }
        }
    }

    private static void CheckImageCacheShutdownGuardNoPostShutdownLeak(Action<bool, string> check)
    {
        var guard = new ImageCacheShutdownGuard();
        using (var lease = guard.TryEnterDecode())
        {
            check(lease is not null && guard.CanStartDecode, "S1 s2-019: Active guard grants decode lease before shutdown");
            bool firstShutdown = guard.Shutdown();
            check(firstShutdown && guard.IsShutdown && !guard.CanStartDecode && lease!.Token.IsCancellationRequested,
                "S1 s2-019: Shutdown cancels active lease token and blocks new decodes");
        }

        int genAfterShutdown = guard.CurrentGeneration;
        int genAfterReset = guard.ResetGeneration();
        check(genAfterReset == genAfterShutdown && guard.TryEnterDecode() is null && !guard.Shutdown(),
            "S1 s2-019: ResetGeneration after Shutdown is a no-op and does not allocate a live CTS generation");
    }

    private static void CheckBilibiliComparisonPlanRespectsCanSelectDirectlyWhenEvalNull(Action<bool, string> check)
    {
        static WorkshopRemoteItem MakeItem(ulong id, string title, bool owned) => new(
            Id: id, Title: title, CleanDescription: "",
            OwnerSteamId: 0, CreatedUnix: 0, UpdatedUnix: 1_700_000_000, FileSizeBytes: 10_000_000,
            VotesUp: 50, VotesDown: 1, Score: 0.95f, Subscriptions: 500, Favorites: 100,
            Tags: ["Scene", "3840 x 2160"], PreviewUrl: $"https://images.steamusercontent.com/ugc/{id}/preview/",
            Rating: WallpaperContentRating.Everyone, WallpaperType: "Scene", Resolution: "3840 x 2160",
            SourceHint: null, IsInstalledOnSteam: owned, IsSubscribedOnSteam: owned);

        var okCand = new RankedCandidateResult(
            MakeItem(91001, "Starlight 4K", owned: false),
            0.90f, 0.85f, 0.90f, false, HasTitleConflict: false, true, ScreenshotMatchConfidence.High, "");
        var ownedCand = new RankedCandidateResult(
            MakeItem(91002, "Starlight Owned", owned: true),
            0.92f, 0.85f, 0.92f, false, HasTitleConflict: false, true, ScreenshotMatchConfidence.High, "");
        var conflictCand = new RankedCandidateResult(
            MakeItem(91003, "Wrong Title", owned: false),
            0.60f, 0.10f, 0.60f, false, HasTitleConflict: true, true, ScreenshotMatchConfidence.Review, "");

        var harvestItem = new BilibiliHarvestItem
        {
            Key = "BV1s1plan01",
            Video = new BilibiliVideoItem(
                9101, "BV1s1plan01", "Starlight 4K", "https://i0.hdslb.com/bfs/archive/s1.jpg",
                "", null, [], "", "UP", 1, 20, BilibiliSourceKind.WatchLater, "稍后再看", null),
            Bucket = BilibiliHarvestBucket.NeedsReview,
            Candidates = [okCand, ownedCand, conflictCand]
        };

        var plan = BilibiliComparisonPlan.Build(harvestItem, evaluation: null);
        var byId = plan.Items.ToDictionary(p => p.WorkshopId);

        check(byId[91001].IsEligible
            && !byId[91002].IsEligible
            && !byId[91003].IsEligible,
            $"S1 s3-001: BilibiliComparisonPlan with null evaluation honors decision.CanSelectDirectly (ok={byId[91001].IsEligible}, owned={byId[91002].IsEligible}, conflict={byId[91003].IsEligible})");
    }

    private static void CheckWorkshopPersistedSearchQueryEqualsRequiredTagGroups(Action<bool, string> check)
    {
        var q1 = new WorkshopPersistedSearchQuery
        {
            SearchText = "rain",
            RequiredTagGroups = [["Anime", "Game"], ["4K"]]
        };
        var qSameReordered = new WorkshopPersistedSearchQuery
        {
            SearchText = "rain",
            RequiredTagGroups = [["4k"], ["game", "ANIME"]]
        };
        var qDifferentGroup = new WorkshopPersistedSearchQuery
        {
            SearchText = "rain",
            RequiredTagGroups = [["Sci-Fi"], ["4K"]]
        };
        var qNoGroups = new WorkshopPersistedSearchQuery
        {
            SearchText = "rain",
            RequiredTagGroups = []
        };

        check(q1.EqualsValue(qSameReordered)
            && !q1.EqualsValue(qDifferentGroup)
            && !q1.EqualsValue(qNoGroups),
            "S1 s4-008: WorkshopPersistedSearchQuery.EqualsValue compares normalized RequiredTagGroups accurately");
    }

    private static void CheckScreenshotCoordinatorDisposeClearsCards(Action<bool, string> check)
    {
        var gateway = new NoopScreenshotGateway();
        var coord = new ScreenshotImportCoordinator(gateway);
        var card = new DetectedScreenshotCard(
            Index: 0,
            RowIndex: 0,
            ColumnIndex: 0,
            CoverRect: new PixelRect(0, 0, 16, 16),
            TitleRect: new PixelRect(0, 16, 200, 30),
            IsTruncated: false,
            IsSingleImageFallback: false);
        var analysis = ScreenshotTitleCleaner.Analyze("Test Wallpaper 4K", isTruncated: false);
        coord.AppendRecognizedBatch("test.png", [(card, new byte[16 * 16 * 4], analysis)]);
        check(coord.Cards.Count == 1, "S1 s4-025: ScreenshotImportCoordinator holds appended card before Dispose");

        coord.Dispose();
        coord.Dispose(); // idempotent
        check(coord.Cards.Count == 0, "S1 s4-025: ScreenshotImportCoordinator.Dispose clears cards/LOH buffers and is idempotent");
    }

    private sealed class NoopScreenshotGateway : IWorkshopSearchGateway
    {
        public Task<WorkshopSearchPage> SearchAsync(
            string query, WorkshopSearchSort sort, string? requiredTypeTag, WallpaperRatingFilter ratingFilter, uint page, CancellationToken ct) =>
            Task.FromResult(new WorkshopSearchPage([], 0, page));

        public Task<WorkshopDetailsLookupResult> QueryByIdsAsync(
            IReadOnlyList<ulong> ids, bool expandCollections, IProgress<string>? progress, CancellationToken ct) =>
            Task.FromResult(new WorkshopDetailsLookupResult([], ids.ToArray(), 0));

        public Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct) =>
            Task.FromResult<byte[]?>(null);

        public Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] encodedBytes, CancellationToken ct) =>
            Task.FromResult<DecodedImageBuffer?>(null);

        public Task<WorkshopSubscribeResult> SubscribeAsync(
            IReadOnlyList<ulong> ids, bool expandCollections, bool triggerDownload, IProgress<int>? progress, CancellationToken ct) =>
            Task.FromResult(new WorkshopSubscribeResult(new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>()));

        public bool IsLocallyInstalled(ulong workshopId) => false;
        public string? GetCachedAuthorName(ulong ownerSteamId) => null;
    }
}
