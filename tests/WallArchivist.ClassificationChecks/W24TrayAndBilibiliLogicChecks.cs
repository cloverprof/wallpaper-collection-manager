using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class W24TrayAndBilibiliLogicChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckDuplicatePeerBoundaryRules(check);
        CheckBatchDedupeAndExplicitKeepProtection(check);
        CheckLegacyCleanupIntentAndBucketGuards(check);
        CheckSingleItemSelectionPreservation(check);
        CheckTrayPublicModeSourceGuards(check);
        Console.WriteLine("W24 tray Public Mode & Bilibili pure-logic checks passed.");
    }

    private static WorkshopRemoteItem MakeWs(ulong id, bool isOwned = false) =>
        new(
            Id: id, Title: $"WS-{id}", CleanDescription: "",
            OwnerSteamId: 0, CreatedUnix: 0, UpdatedUnix: 1_700_000_000, FileSizeBytes: 25_000_000,
            VotesUp: 90, VotesDown: 5, Score: 0.9f, Subscriptions: 1200, Favorites: 300,
            Tags: ["Scene", "1920 x 1080"], PreviewUrl: $"https://images.steamusercontent.com/ugc/{id}/preview/",
            Rating: WallpaperContentRating.Everyone, WallpaperType: "Scene", Resolution: "1920 x 1080",
            SourceHint: null, IsInstalledOnSteam: isOwned, IsSubscribedOnSteam: false);

    private static RankedCandidateResult MakeRanked(ulong id, float visual, bool isOwned = false) =>
        new(
            Item: MakeWs(id, isOwned),
            CombinedScore: visual,
            TitleScore: 0.8f,
            VisualScore: visual,
            IsExactIdMatch: false,
            HasTitleConflict: false,
            PassedSimilarMatcher: true,
            Confidence: ScreenshotMatchConfidence.High,
            EvidenceSummary: "test");

    private static BilibiliHarvestItem MakeItem(
        string bvid,
        long aid,
        BilibiliHarvestBucket bucket,
        params (ulong Id, float VisualScore, bool IsOwned)[] candidates)
    {
        var list = candidates.Select(c => MakeRanked(c.Id, c.VisualScore, c.IsOwned)).ToArray();
        return new BilibiliHarvestItem
        {
            Key = bvid,
            Video = new BilibiliVideoItem(
                aid, bvid, $"Video {bvid}", $"https://i0.hdslb.com/bfs/archive/{bvid}.jpg",
                "", null, [], "", "UP", 1, 15, BilibiliSourceKind.WatchLater, "稍后再看", null),
            Bucket = bucket,
            Candidates = list,
            ActiveWorkshopId = list.Length > 0 ? list[0].Item.Id : 0UL
        };
    }

    private static BilibiliHarvestCheckpoint MakeCheckpoint(BilibiliHarvestItem[] items) =>
        new(BilibiliHarvestCheckpointStore.CurrentVersion, 10001, BilibiliCheckpointMode.BuiltIn, DateTimeOffset.UtcNow, true,
            items.Length, items.Length, new BilibiliCheckpointSources(true, [], []),
            new BilibiliCheckpointFilterState(null, null, 0, false),
            BilibiliTabKey.HighConfidence, [],
            items.Select(i => BilibiliHarvestCheckpointStore.ToSnapshot(i, 0)).ToArray(),
            VisualScorerVersion: BilibiliCoverMatcher.MatcherVersion,
            VisualCalibrationRevision: BilibiliCoverMatcher.CalibrationRevision);

    private static void CheckDuplicatePeerBoundaryRules(Action<bool, string> check)
    {
        // Rule 1: Identical Top-1 Workshop ID with VisualScore >= 0.85 on both -> duplicate peers
        var a1 = MakeItem("BV1dupA", 1, BilibiliHarvestBucket.HighConfidence, (1001, 0.85f, false));
        var b1 = MakeItem("BV1dupB", 2, BilibiliHarvestBucket.HighConfidence, (1001, 0.91f, false));
        check(BilibiliHarvestCoordinator.AreDuplicateWallpaperPeers(a1, b1),
            "W24 Bili: Identical Top-1 Workshop ID at VisualScore >= 0.85 matches as duplicate peers");

        // Below 0.85 with only 1 shared ID -> NOT duplicate peers
        var bLow = MakeItem("BV1dupLow", 3, BilibiliHarvestBucket.NeedsReview, (1001, 0.84f, false));
        check(!BilibiliHarvestCoordinator.AreDuplicateWallpaperPeers(a1, bLow),
            "W24 Bili: Single shared Top-1 below 0.85 threshold does NOT false-positive as duplicate peer");

        // Rule 2: Different Top-1, but >= 2 shared IDs within top-6 at VisualScore >= 0.80 -> duplicate peers
        var c1 = MakeItem("BV1shA", 4, BilibiliHarvestBucket.NeedsReview,
            (2001, 0.90f, false), (2002, 0.82f, false), (2003, 0.80f, false));
        var c2 = MakeItem("BV1shB", 5, BilibiliHarvestBucket.NeedsReview,
            (2099, 0.90f, false), (2003, 0.81f, false), (2002, 0.80f, false));
        check(BilibiliHarvestCoordinator.AreDuplicateWallpaperPeers(c1, c2),
            "W24 Bili: >=2 shared IDs in top-6 at VisualScore >= 0.80 match as duplicate peers");

        // 7th candidate (index 6, outside top-6 window) must NOT satisfy 2-shared-ID rule
        var cOut = MakeItem("BV1shOut", 6, BilibiliHarvestBucket.NeedsReview,
            (3001, 0.90f, false), (3002, 0.70f, false), (3003, 0.70f, false),
            (3004, 0.70f, false), (3005, 0.70f, false), (2002, 0.82f, false), (2003, 0.85f, false));
        check(!BilibiliHarvestCoordinator.AreDuplicateWallpaperPeers(c1, cOut),
            "W24 Bili: Candidate outside top-6 window does not trigger duplicate peer match");

        // Compilation, IgnoredNonWallpaper, and self are never eligible as duplicate peers
        var comp = MakeItem("BV1comp", 7, BilibiliHarvestBucket.SuspectedCompilation, (1001, 0.95f, false));
        var ign = MakeItem("BV1ign", 8, BilibiliHarvestBucket.IgnoredNonWallpaper, (1001, 0.95f, false));
        check(!BilibiliHarvestCoordinator.AreDuplicateWallpaperPeers(a1, comp)
            && !BilibiliHarvestCoordinator.AreDuplicateWallpaperPeers(a1, ign)
            && !BilibiliHarvestCoordinator.AreDuplicateWallpaperPeers(a1, a1),
            "W24 Bili: Compilations, ignored videos, and self are never paired as duplicate peers");
    }

    private static void CheckBatchDedupeAndExplicitKeepProtection(Action<bool, string> check)
    {
        var peer1 = MakeItem("BV1p1", 11, BilibiliHarvestBucket.HighConfidence, (5001, 0.92f, false));
        var peer2 = MakeItem("BV1p2", 12, BilibiliHarvestBucket.HighConfidence, (5001, 0.90f, false));
        var peerKeep = MakeItem("BV1pKeep", 13, BilibiliHarvestBucket.HighConfidence, (5001, 0.89f, false));
        peerKeep.CleanupIntent = CleanupIntent.ExplicitKeep;
        peerKeep.CleanupUserTouched = true;

        using var coord = new BilibiliHarvestCoordinator(new MockBilibiliClient(), new MockWorkshopGateway());
        coord.RestoreFromCheckpoint(MakeCheckpoint([peer1, peer2, peerKeep]));
        coord.SetCandidatePreferences(BilibiliCandidatePreferences.Default with { AutoCleanupOnSelect = true });

        var batchRes = coord.BatchSelectFirstInBucket(
            BilibiliHarvestBucket.HighConfidence,
            BilibiliCandidatePolicy.DefaultHighConfidence,
            autoCleanupOnSelect: true);

        var i1 = coord.FindItemByKey("BV1p1")!;
        var i2 = coord.FindItemByKey("BV1p2")!;
        var iKeep = coord.FindItemByKey("BV1pKeep")!;

        check(batchRes.SelectedVideoCount == 1
            && i1.ShouldSubscribe && i1.SelectedWorkshopIds.SequenceEqual([5001UL])
            && !i2.ShouldSubscribe && i2.ShouldCleanup && i2.CleanupIntent == CleanupIntent.ExplicitRemoval
            && !iKeep.ShouldSubscribe && !iKeep.ShouldCleanup && iKeep.CleanupIntent == CleanupIntent.ExplicitKeep,
            "W24 Bili: BatchSelectFirst subscribes only 1 duplicate peer, marks duplicate for removal, and protects ExplicitKeep");

        // SetDuplicatePeerCleanupOnly clears subscription and sets ExplicitRemoval cleanly
        var setDup = coord.SetDuplicatePeerCleanupOnly("BV1p1");
        check(setDup.Succeeded
            && !i1.ShouldSubscribe
            && i1.ShouldCleanup
            && i1.CleanupIntent == CleanupIntent.ExplicitRemoval,
            "W24 Bili: SetDuplicatePeerCleanupOnly clears subscription and sets ExplicitRemoval");
    }

    private static void CheckLegacyCleanupIntentAndBucketGuards(Action<bool, string> check)
    {
        var subItem = MakeItem("BV1legSub", 21, BilibiliHarvestBucket.HighConfidence, (6001, 0.91f, false));
        subItem.ShouldSubscribe = true;
        subItem.SelectedWorkshopIds.Add(6001UL);
        subItem.ShouldCleanup = true;
        subItem.CleanupIntent = CleanupIntent.None;
        BilibiliHarvestCoordinator.NormalizeLegacyCleanupIntent(subItem);
        check(subItem.CleanupIntent == CleanupIntent.AfterSuccessfulSubscription,
            "W24 Bili: NormalizeLegacyCleanupIntent maps subscribing cleanup to AfterSuccessfulSubscription");

        var ownedItem = MakeItem("BV1legOwn", 22, BilibiliHarvestBucket.AlreadyOwned, (6002, 0.93f, true));
        ownedItem.ShouldCleanup = true;
        ownedItem.CleanupIntent = CleanupIntent.None;
        BilibiliHarvestCoordinator.NormalizeLegacyCleanupIntent(ownedItem);
        check(ownedItem.CleanupIntent == CleanupIntent.ExplicitRemoval,
            "W24 Bili: NormalizeLegacyCleanupIntent maps non-subscribing cleanup to ExplicitRemoval");

        var ignoredItem = MakeItem("BV1legIgn", 23, BilibiliHarvestBucket.IgnoredNonWallpaper);
        using var coord = new BilibiliHarvestCoordinator(new MockBilibiliClient(), new MockWorkshopGateway());
        coord.RestoreFromCheckpoint(MakeCheckpoint([ignoredItem]));
        var ignRes = coord.SetDuplicatePeerCleanupOnly("BV1legIgn");
        check(!ignRes.Succeeded && ignRes.Reason == WorkbenchActionReason.IgnoredVideo
            && !coord.FindItemByKey("BV1legIgn")!.ShouldCleanup,
            "W24 Bili: IgnoredNonWallpaper refuses cleanup mutation");
    }

    private static void CheckSingleItemSelectionPreservation(Action<bool, string> check)
    {
        var manualPicked = MakeItem("BV1man", 31, BilibiliHarvestBucket.NeedsReview, (7001, 0.82f, false), (7002, 0.78f, false));
        var otherUnscored = MakeItem("BV1other", 32, BilibiliHarvestBucket.Unmatched);

        using var coord = new BilibiliHarvestCoordinator(new MockBilibiliClient(), new MockWorkshopGateway());
        coord.RestoreFromCheckpoint(MakeCheckpoint([manualPicked, otherUnscored]));

        // Manually pick 7002 on BV1man, then deselect Unmatched tab -> BV1man's selection stays untouched
        var pick = coord.SelectCandidate("BV1man", 7002UL, WorkbenchSelectionMode.Normal);
        var clearOther = coord.DeselectAll(new WorkbenchScope(BilibiliTabKey.Unmatched));
        var kept = coord.FindItemByKey("BV1man")!;
        check(pick.Succeeded
            && clearOther.SelectedVideoCount == 0
            && kept.ShouldSubscribe
            && kept.SelectedWorkshopIds.SequenceEqual([7002UL])
            && coord.Items.Count == 2,
            "W24 Bili: Bucket-scoped operations preserve unrelated item manual selection and batch count");
    }

    private static void CheckTrayPublicModeSourceGuards(Action<bool, string> check)
    {
        string? repoRoot = FindRepoRoot();
        check(repoRoot is not null, "W24: Located repo root for tray Public Mode guards");
        if (repoRoot is null) return;

        string trayCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "TrayIconService.cs"));
        check(trayCs.Contains("const uint idTogglePublicMode = 1008;", StringComparison.Ordinal)
            && trayCs.Contains("App.Current.IsPublicModeActiveFromTray()", StringComparison.Ordinal)
            && trayCs.Contains("UiText.Get(\"公共场合模式（仅全年龄）\")", StringComparison.Ordinal)
            && trayCs.Contains("App.Current.TogglePublicModeFromTray", StringComparison.Ordinal),
            "W24 Tray: TrayIconService wires checkable Public Mode toggle with MF_CHECKED");

        string appCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "App.xaml.cs"));
        check(appCs.Contains("internal bool IsPublicModeActiveFromTray()", StringComparison.Ordinal)
            && appCs.Contains("internal void TogglePublicModeFromTray()", StringComparison.Ordinal)
            && appCs.Contains("page.TogglePublicMode(showToast: true);", StringComparison.Ordinal),
            "W24 Tray: App.xaml.cs routes tray Public Mode toggle through unified MainPage.TogglePublicMode");

        string ratingsCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "MainPage.RatingFilters.cs"));
        check(ratingsCs.Contains("internal bool IsPublicModeActive =>", StringComparison.Ordinal),
            "W24 Tray: MainPage.RatingFilters exposes IsPublicModeActive");
    }

    private sealed class MockBilibiliClient : IBilibiliApiClient
    {
        public bool IsLoggedIn => true;
        public bool HasSavedSession => true;
        public bool IsReplyRateLimited => false;
        public Task<BilibiliQrGenerateResult> GenerateQrCodeAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<BilibiliQrPollResult> PollQrCodeAsync(string qrcodeKey, CancellationToken ct) => throw new NotImplementedException();
        public Task<BilibiliAccountInfo> GetAccountInfoAsync(CancellationToken ct) => Task.FromResult(new BilibiliAccountInfo(10001, "Test", "", true));
        public Task<IReadOnlyList<BilibiliVideoItem>> GetWatchLaterAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<BilibiliVideoItem>>([]);
        public Task<IReadOnlyList<BilibiliFavoriteFolder>> GetFavoriteFoldersAsync(long mid, CancellationToken ct) => Task.FromResult<IReadOnlyList<BilibiliFavoriteFolder>>([]);
        public Task<BilibiliFavoritePage> GetFavoriteFolderItemsAsync(long mediaId, int page, int pageSize, CancellationToken ct) => Task.FromResult(new BilibiliFavoritePage([], false, 0, 0));
        public Task<BilibiliVideoDetail?> GetVideoDetailAsync(string bvid, CancellationToken ct) => Task.FromResult<BilibiliVideoDetail?>(null);
        public Task<string?> GetPinnedCommentTextAsync(long aid, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<string?> GetPinnedCommentTextAsync(long aid, long ownerMid, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<byte[]?> DownloadCoverBytesAsync(string coverUrl, CancellationToken ct) => Task.FromResult<byte[]?>(null);
        public Task<BilibiliCleanupResult> RemoveFromWatchLaterAsync(long aid, CancellationToken ct) => Task.FromResult(new BilibiliCleanupResult(true, 0, "ok"));
        public Task<BilibiliCleanupResult> RemoveFromFavoriteFolderAsync(long aid, long mediaId, CancellationToken ct) => Task.FromResult(new BilibiliCleanupResult(true, 0, "ok"));
        public void Logout() { }
    }

    private sealed class MockWorkshopGateway : IWorkshopSearchGateway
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
            Task.FromResult(new WorkshopSubscribeResult(new HashSet<ulong>(ids), new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>()));

        public bool IsLocallyInstalled(ulong workshopId) => false;
        public string? GetCachedAuthorName(ulong ownerSteamId) => null;
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "WallArchivist", "WallArchivist.csproj")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }
}
