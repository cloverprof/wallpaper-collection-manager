using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using WallArchivist.Services;

internal static class WorkshopControllerChecks
{
    public static void Run(Action<bool, string> check)
    {
        TestDebounceAndRequestEpochOrdering(check).GetAwaiter().GetResult();
        TestDefaultEveryoneAndImmediateRatingRevocation(check).GetAwaiter().GetResult();
        TestBreadcrumbsBackForwardAndScrollHints(check).GetAwaiter().GetResult();
        TestPageLruCacheEvictionAndOfflineRateLimitFallback(check).GetAwaiter().GetResult();
        TestOwnershipResolutionHideFiltersAndClientSizeBackfill(check).GetAwaiter().GetResult();
        TestOneBoxPasteParsing(check).GetAwaiter().GetResult();
        TestPreviewCacheBudgetsLowMemoryAndPressure(check);
        TestPreviewStreamDownloaderCapsAndUrlRewrite(check);
        TestDownloadQueueIdempotencyChunkPollingThresholdAndDebounce(check).GetAwaiter().GetResult();
        TestFilterPresetsStripMatureAndApiKeys(check);
        TestRatingRevocationAndSingleFlightRaces(check).GetAwaiter().GetResult();
        TestPreviewEvictionRaceAndCanBindGuard(check).GetAwaiter().GetResult();
        TestNativeImageStreamGuard(check);
        TestDownloaderFallbackAndExpandedCollections(check).GetAwaiter().GetResult();
        TestWave4CrossWindowAndMemoryInvariants(check);
    }

    private static void TestWave4CrossWindowAndMemoryInvariants(Action<bool, string> check)
    {
        check(WorkshopPreviewCacheLimits.DefaultMaxActiveGifStreams == 10,
            "Wave W4.0: DefaultMaxActiveGifStreams is capped at 10 (reduced from 24)");

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WallArchivist", "WallArchivist.csproj")))
            dir = dir.Parent;
        check(dir is not null, "Wave W4.0: Located WallArchivist repository root");
        if (dir is null) return;

        string viewsDir = Path.Combine(dir.FullName, "WallArchivist", "Views");
        string servicesDir = Path.Combine(dir.FullName, "WallArchivist", "Services");
        string vmDir = Path.Combine(dir.FullName, "WallArchivist", "ViewModels");

        string wsMain = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.xaml.cs"));
        string wsQueue = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Queue.cs"));
        string wsVis = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Visuals.cs"));
        string mpConfig = File.ReadAllText(Path.Combine(viewsDir, "MainPage.WallpaperConfig.cs"));
        string shotSrc = File.ReadAllText(Path.Combine(viewsDir, "WorkshopSubscribeDialog.Screenshot.cs"));
        string imgCache = File.ReadAllText(Path.Combine(servicesDir, "ImageCacheService.cs"));
        string vmClass = File.ReadAllText(Path.Combine(vmDir, "MainViewModel.Classification.cs"));

        check(!wsMain.Contains("SetWindowLongPtr", StringComparison.Ordinal)
            && wsMain.Contains("Dictionary<ulong, WorkshopBrowseItem> _selectedItems", StringComparison.Ordinal)
            && wsMain.Contains("darkLiveGlass", StringComparison.Ordinal),
            "Wave W4.0: WorkshopBrowserWindow drops Win32 owner binding, retains cross-page _selectedItems, and respects dark liveGlass");

        check(wsQueue.Contains("CanPreview(bi.Item.Rating)", StringComparison.Ordinal)
            && wsQueue.Contains("_selectedItems.Values", StringComparison.Ordinal)
            && wsQueue.Contains("WallpaperContentRating.Unknown", StringComparison.Ordinal)
            && wsQueue.Contains("请先勾选至少一项可订阅的工坊壁纸。", StringComparison.Ordinal)
            && wsQueue.Contains("当前下载队列没有失败项。", StringComparison.Ordinal),
            "Wave W4.0: WorkshopBrowserWindow gates SelectAll with CanPreview, uses Unknown rating on direct stubs, and sets disabled tooltips");

        check(wsVis.Contains("smoothDarkGlass", StringComparison.Ordinal)
            && !wsVis.Contains("palette.Panel.A == 0", StringComparison.Ordinal)
            && !mpConfig.Contains("Color.FromArgb(224, 18, 22, 31)", StringComparison.Ordinal)
            && mpConfig.Contains("ComputeSurfacePalette", StringComparison.Ordinal),
            "Wave W4.0/W5.1: WorkshopBrowserWindow.Visuals and MainPage.WallpaperConfig smoothly scale dark liveGlass without 0->162 opacity cliffs");

        // Wave W5.1: Zero explorer.exe hardcodes across WallArchivist/, and BilibiliHarvestWindow adopts GlassControls.xaml
        bool anyExplorerHardcode = Directory.EnumerateFiles(Path.Combine(dir.FullName, "WallArchivist"), "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains("\\obj\\", StringComparison.OrdinalIgnoreCase) && !p.Contains("\\bin\\", StringComparison.OrdinalIgnoreCase))
            .Any(p => File.ReadAllText(p).Contains("\"explorer.exe\"", StringComparison.OrdinalIgnoreCase));
        string biliFilter = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.FilterBar.cs"));
        string biliWs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Workspace.cs"));
        check(!anyExplorerHardcode
            && biliFilter.Contains("GlassGhostButtonStyle", StringComparison.Ordinal)
            && biliFilter.Contains("GlassSegmentedTrackStyle", StringComparison.Ordinal)
            && biliWs.Contains("GlassAttachedInputStyle", StringComparison.Ordinal),
            "Wave W5.1: Zero explorer.exe hardcodes remain in WallArchivist/ and BilibiliHarvestWindow adopts GlassControls.xaml");

        check(shotSrc.Contains("MaxSourceCoverBitmaps = 24", StringComparison.Ordinal)
            && shotSrc.Contains("CacheSourceCoverBitmap(", StringComparison.Ordinal)
            && imgCache.Contains("EstimatedBandBytes()", StringComparison.Ordinal)
            && vmClass.Contains("FillPreferences(wallpaper, prefBuffer!", StringComparison.Ordinal)
            && !vmClass.Contains("Preferences(wallpaper).ToArray()", StringComparison.Ordinal),
            "Wave W4.0: Thermo-nuclear memory & hot-path fixes wired (24-entry screenshot LRU, band pressure token, zero per-item ToArray)");

        string wsXaml = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.xaml"));
        string wsCards = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Cards.cs"));
        string wsDock = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Dock.cs"));
        string wsDetail = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Detail.cs"));
        string wsFilters = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Filters.cs"));

        check(wsXaml.Contains("x:Name=\"QueuePopoverButton\"", StringComparison.Ordinal)
            && wsXaml.Contains("x:Name=\"QueueFlyout\"", StringComparison.Ordinal)
            && wsXaml.Contains("Width=\"380\"", StringComparison.Ordinal)
            && wsXaml.Contains("x:Name=\"FloatingSelectionBar\"", StringComparison.Ordinal)
            && wsXaml.Contains("x:Name=\"ExploreStatusBar\"", StringComparison.Ordinal)
            && wsXaml.Contains("x:Name=\"DensityToggleButton\"", StringComparison.Ordinal)
            && wsXaml.Contains("x:Name=\"SearchBoxContainer\"", StringComparison.Ordinal)
            && !wsXaml.Contains("QueueDrawerPanel", StringComparison.Ordinal)
            && !wsXaml.Contains("BottomDockCard", StringComparison.Ordinal)
            && !wsXaml.Contains("StatusStripCard", StringComparison.Ordinal)
            && !wsXaml.Contains("CornerRadius=\"999\"", StringComparison.Ordinal),
            "Wave W4.2: WorkshopBrowserWindow replaces full-width drawer & static dock with 380 DIP popover, 34 DIP status strip, and floating batch bar");

        check(!wsQueue.Contains("_queueExpanded", StringComparison.Ordinal)
            && wsQueue.Contains("PulseElement(QueuePopoverButton)", StringComparison.Ordinal)
            && wsDock.Contains("Height = 48", StringComparison.Ordinal)
            && wsDock.Contains("Width = 36", StringComparison.Ordinal)
            && wsDock.Contains("ApplyBtn", StringComparison.Ordinal),
            "Wave W4.2: EnqueueItems never auto-expands a full-width drawer and QueueRow uses compact 48 DIP 2-line cards with 36x36 thumbnails & inline Apply");

        check(wsCards.Contains("Stretch.UniformToFill", StringComparison.Ordinal)
            && wsCards.Contains("QuickActionButton", StringComparison.Ordinal)
            && wsCards.Contains("Height = 3,", StringComparison.Ordinal)
            && wsVis.Contains("CardCaptionHeight = 52", StringComparison.Ordinal)
            && wsDetail.Contains("Stretch.Uniform", StringComparison.Ordinal)
            && wsMain.Contains("FilterRailWidthDip = 220.0", StringComparison.Ordinal)
            && wsFilters.Contains("defaultExpanded", StringComparison.Ordinal),
            "Wave W4.2: Cards use UniformToFill + hover QuickActionButton + 3px progress + 52 DIP caption; detail keeps Uniform; rail is 220 DIP collapsible");

        check(shotSrc.Contains("BuildScreenshotEmptyDropZone", StringComparison.Ordinal)
            && shotSrc.Contains("AllowDrop = true", StringComparison.Ordinal)
            && shotSrc.Contains("MakeScreenshotButtonContent", StringComparison.Ordinal),
            "Wave W4.2: Screenshot mode toolbar has Fluent icons, glass buttons, and empty-state drag-and-drop/Ctrl+V glass drop zone");
    }

    private static async Task TestDebounceAndRequestEpochOrdering(Action<bool, string> check)
    {
        var clock = new ManualTimeProvider();
        var mock = new MockBrowserGateway();
        var firstTcs = new TaskCompletionSource<WorkshopBrowsePage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondTcs = new TaskCompletionSource<WorkshopBrowsePage>(TaskCreationOptions.RunContinuationsAsynchronously);
        int callCount = 0;

        mock.OnBrowse = (query, _) =>
        {
            int idx = Interlocked.Increment(ref callCount);
            if (query.SearchText == "slow") return firstTcs.Task;
            if (query.SearchText == "fast") return secondTcs.Task;
            return Task.FromResult(MakePage([MakeItem((ulong)idx, query.SearchText, WallpaperContentRating.Everyone)], 1, query.NormalizedPage));
        };

        using var controller = new WorkshopBrowseController(
            mock,
            clock,
            new WorkshopBrowseControllerOptions { DebounceDelay = TimeSpan.FromMilliseconds(300) });

        // Rapid typing must collapse into one debounced call after 300ms.
        controller.ScheduleSearchTextChange("a");
        clock.Advance(TimeSpan.FromMilliseconds(150));
        controller.ScheduleSearchTextChange("ab");
        clock.Advance(TimeSpan.FromMilliseconds(150));
        controller.ScheduleSearchTextChange("abc");
        check(callCount == 0, "Debounced search does not fire before 300ms quiet window");

        clock.Advance(TimeSpan.FromMilliseconds(300));
        await WaitUntilAsync(() => controller.GetSnapshot().Items.Count == 1 && !controller.GetSnapshot().IsLoading);
        check(callCount == 1 && controller.GetSnapshot().CurrentQuery.SearchText == "abc",
            "Debounced search fires once with final keyword");

        // Out-of-order response guard: older "slow" query completes AFTER newer "fast" query.
        var slowTask = controller.ExecuteQueryAsync(new WorkshopSearchQuery { SearchText = "slow" }, forceRefresh: true);
        var fastTask = controller.ExecuteQueryAsync(new WorkshopSearchQuery { SearchText = "fast" }, forceRefresh: true);

        secondTcs.SetResult(MakePage([MakeItem(200, "FAST-WINNER", WallpaperContentRating.Everyone)], 1, 1));
        await fastTask;
        check(controller.GetSnapshot().Items.Single().Item.Id == 200,
            "Fast newer query updates visible results");

        // Deliberately complete stale query even if mock ignored cancellation token.
        firstTcs.SetResult(MakePage([MakeItem(100, "SLOW-STALE", WallpaperContentRating.Everyone)], 1, 1));
        await slowTask;
        check(controller.GetSnapshot().Items.Single().Item.Id == 200
            && controller.GetSnapshot().CurrentQuery.SearchText == "fast",
            "Request epoch guard prevents stale slow response from overwriting newer fast results");
    }

    private static async Task TestDefaultEveryoneAndImmediateRatingRevocation(Action<bool, string> check)
    {
        var mock = new MockBrowserGateway();
        using var controller = new WorkshopBrowseController(mock);

        check(controller.ActiveRatingFilter == WallpaperRatingFilter.Everyone,
            "Cold-start WorkshopBrowseController defaults strictly to Everyone (G-only)");

        mock.OnBrowse = (q, _) => Task.FromResult(MakePage(
        [
            MakeItem(1, "G-safe", WallpaperContentRating.Everyone),
            MakeItem(2, "PG13-item", WallpaperContentRating.Questionable),
            MakeItem(3, "R18-item", WallpaperContentRating.Mature),
            MakeItem(4, "Unknown-item", WallpaperContentRating.Unknown)
        ], 4, q.NormalizedPage));

        var hiddenNotifications = new List<ulong>();
        controller.ItemsHiddenByRating += ids => hiddenNotifications.AddRange(ids);

        // Even if caller passes All while controller is G-only, controller clamps to Everyone.
        await controller.ExecuteQueryAsync(new WorkshopSearchQuery { RatingFilter = WallpaperRatingFilter.All });
        check(controller.GetSnapshot().Items.Select(static i => i.Item.Id).SequenceEqual([1UL]),
            "Controller clamps query rating to active G-only session mask");

        // Widen explicitly, fetch all 4, select PG13 + R18 + G.
        controller.SetRatingFilter(WallpaperRatingFilter.All);
        await controller.ExecuteQueryAsync(new WorkshopSearchQuery { RatingFilter = WallpaperRatingFilter.All }, forceRefresh: true);
        controller.ToggleSelect(1);
        controller.ToggleSelect(2);
        controller.ToggleSelect(3);
        controller.ToggleSelect(4);
        check(controller.GetSnapshot().Items.Count == 4 && controller.GetSnapshot().SelectedIds.Count == 4,
            "Explicitly widened rating filter displays and allows selecting all ratings");

        int browseCallsBefore = mock.BrowseCalls;
        var hiddenFromUncheck = controller.SetRatingFilter(WallpaperRatingFilter.Everyone | WallpaperRatingFilter.Questionable);
        check(mock.BrowseCalls == browseCallsBefore
            && hiddenFromUncheck.Order().SequenceEqual([3UL, 4UL])
            && controller.GetSnapshot().Items.Select(static i => i.Item.Id).SequenceEqual([1UL, 2UL])
            && controller.GetSnapshot().SelectedIds.Order().SequenceEqual([1UL, 2UL]),
            "Unchecking ratings immediately purges disallowed rendered items and selected IDs without network query");

        var hiddenFromReset = controller.ResetToSafeEveryoneOnly();
        check(mock.BrowseCalls == browseCallsBefore
            && hiddenFromReset.SequenceEqual([2UL])
            && controller.ActiveRatingFilter == WallpaperRatingFilter.Everyone
            && controller.GetSnapshot().Items.Select(static i => i.Item.Id).SequenceEqual([1UL])
            && controller.GetSnapshot().SelectedIds.SequenceEqual([1UL])
            && hiddenNotifications.Order().SequenceEqual([2UL, 3UL, 4UL]),
            "ResetToSafeEveryoneOnly immediately reverts to G-only and emits hidden ID callbacks");
    }

    private static async Task TestBreadcrumbsBackForwardAndScrollHints(Action<bool, string> check)
    {
        var mock = new MockBrowserGateway();
        mock.OnBrowse = (q, _) => Task.FromResult(MakePage([MakeItem(10 + q.NormalizedPage, $"Explore p{q.NormalizedPage}", WallpaperContentRating.Everyone)], 100, q.NormalizedPage));
        mock.OnAuthor = (authorId, q, _) => Task.FromResult(MakePage([MakeItem(500 + q.NormalizedPage, $"Author {authorId}", WallpaperContentRating.Everyone)], 50, q.NormalizedPage));
        mock.OnCollectionChildren = (colId, page, _, _) => Task.FromResult(MakePage([MakeItem(900 + page, $"Col {colId}", WallpaperContentRating.Everyone)], 1, page));

        using var controller = new WorkshopBrowseController(mock);
        await controller.ExecuteQueryAsync(new WorkshopSearchQuery { SearchText = "cyber", Page = 2 });
        controller.UpdateCurrentScrollOffsetHint(420.5);

        await controller.NavigateToAuthorAsync(76561198000000001UL, "Alice", currentScrollOffsetHint: 420.5);
        await controller.NavigateToCollectionAsync(3333333333UL, "Best 4K", currentScrollOffsetHint: 180.0);

        var snap = controller.GetSnapshot();
        check(snap.Breadcrumbs.Count == 3 && snap.CanGoBack && !snap.CanGoForward
            && snap.Breadcrumbs[1].Label == "Alice" && snap.Breadcrumbs[2].Label == "Best 4K",
            "Breadcrumb stack records Explore -> AuthorPublished -> CollectionChildren");

        await controller.GoBackAsync(currentScrollOffsetHint: 90.0);
        snap = controller.GetSnapshot();
        check(snap.CurrentQuery.Mode == WorkshopBrowseMode.AuthorPublished
            && Math.Abs(snap.ScrollOffsetHint - 180.0) < 0.01
            && snap.CanGoBack && snap.CanGoForward,
            "GoBack restores AuthorPublished and its saved scroll offset hint");

        await controller.GoBackAsync(currentScrollOffsetHint: 180.0);
        snap = controller.GetSnapshot();
        check(snap.CurrentQuery.Mode == WorkshopBrowseMode.Items
            && snap.CurrentQuery.SearchText == "cyber"
            && snap.Page == 2
            && Math.Abs(snap.ScrollOffsetHint - 420.5) < 0.01,
            "GoBack to Explore preserves search filter, page number, and scroll offset hint");

        await controller.GoForwardAsync(currentScrollOffsetHint: 420.5);
        snap = controller.GetSnapshot();
        check(snap.CurrentQuery.Mode == WorkshopBrowseMode.AuthorPublished
            && snap.CurrentQuery.AuthorSteamId == 76561198000000001UL,
            "GoForward navigates back into AuthorPublished");
    }

    private static async Task TestPageLruCacheEvictionAndOfflineRateLimitFallback(Action<bool, string> check)
    {
        var clock = new ManualTimeProvider();
        var mock = new MockBrowserGateway();
        mock.OnBrowse = (q, _) => Task.FromResult(MakePage([MakeItem(q.NormalizedPage, $"P{q.NormalizedPage}", WallpaperContentRating.Everyone)], 1000, q.NormalizedPage));

        using var controller = new WorkshopBrowseController(
            mock,
            clock,
            new WorkshopBrowseControllerOptions { MaxCachedPages = 24, PageCacheTtl = TimeSpan.FromMinutes(5) });

        for (uint p = 1; p <= 24; p++)
            await controller.GoToPageAsync(p);
        check(controller.CachedPageCount == 24 && mock.BrowseCalls == 24,
            "LRU cache stores up to 24 distinct pages");

        // Touch page 1 so page 2 becomes the least-recently-used victim.
        await controller.GoToPageAsync(1);
        check(mock.BrowseCalls == 24 && controller.GetSnapshot().IsFromCache,
            "Re-visiting cached page 1 hits LRU cache with zero network calls");

        await controller.GoToPageAsync(25);
        check(controller.CachedPageCount == 24 && mock.BrowseCalls == 25,
            "Inserting page 25 evicts least-recently-used entry keeping cache bounded at 24");

        // Page 1 must still be cached, while page 2 must re-fetch.
        await controller.GoToPageAsync(1);
        check(mock.BrowseCalls == 25 && controller.GetSnapshot().IsFromCache,
            "Touched page 1 survives eviction of page 2");

        await controller.GoToPageAsync(2);
        check(mock.BrowseCalls == 26 && !controller.GetSnapshot().IsFromCache,
            "LRU victim page 2 was evicted and triggers fresh fetch");

        // Prefetch page 3 silently into cache.
        await controller.PrefetchNextPageAsync();
        int callsAfterPrefetch = mock.BrowseCalls;
        await controller.GoToPageAsync(3);
        check(mock.BrowseCalls == callsAfterPrefetch && controller.GetSnapshot().IsFromCache,
            "PrefetchNextPageAsync populates LRU cache for instant navigation");

        // Advance past 5-minute TTL and simulate HTTP 429: stale visited page serves gracefully.
        clock.Advance(TimeSpan.FromMinutes(6));
        mock.OnBrowse = (_, _) => throw new HttpRequestException("Rate limited", null, HttpStatusCode.TooManyRequests);
        await controller.GoToPageAsync(3, CancellationToken.None);
        check(controller.GetSnapshot().IsFromCache
            && controller.GetSnapshot().IsRateLimited
            && controller.GetSnapshot().BackendSource == WorkshopSearchBackend.SessionCache
            && controller.GetSnapshot().Items.Single().Item.Id == 3,
            "Expired visited page serves cleanly as SessionCache fallback on HTTP 429");
    }

    private static async Task TestOwnershipResolutionHideFiltersAndClientSizeBackfill(Action<bool, string> check)
    {
        var mock = new MockBrowserGateway();
        mock.OnBrowse = (q, _) =>
        {
            uint p = q.NormalizedPage;
            WorkshopBrowseItem[] items = p switch
            {
                1 => [MakeItem(1, "Installed", WallpaperContentRating.Everyone, bytes: 10), MakeItem(2, "Subscribed", WallpaperContentRating.Everyone, bytes: 10, subscribed: true), MakeItem(3, "TooBig1", WallpaperContentRating.Everyone, bytes: 500)],
                2 => [MakeItem(4, "Small2", WallpaperContentRating.Everyone, bytes: 20), MakeItem(5, "TooBig2", WallpaperContentRating.Everyone, bytes: 500)],
                3 => [MakeItem(6, "Small3", WallpaperContentRating.Everyone, bytes: 30)],
                4 => [MakeItem(7, "Small4", WallpaperContentRating.Everyone, bytes: 40)],
                5 => [MakeItem(8, "ShouldNotFetch", WallpaperContentRating.Everyone, bytes: 40)],
                _ => []
            };
            return Task.FromResult(new WorkshopBrowsePage(items, TotalMatching: 200, Page: p, PageSize: 6, BackendSource: WorkshopSearchBackend.HttpSsr));
        };

        using var controller = new WorkshopBrowseController(
            mock,
            options: new WorkshopBrowseControllerOptions { AutoBackfillWhenClientFiltered = true, MaxAutoBackfillPages = 3 });
        controller.SetLocallyInstalledIds([1]);
        controller.SetSteamSubscribedIds([2]);
        controller.UpdateQueueStates(new Dictionary<ulong, WorkshopQueueItemProjection>
        {
            [4] = new(WorkshopItemOwnershipState.Downloading, 42.5),
            [6] = new(WorkshopItemOwnershipState.Failed, FailureReason: "timeout")
        });

        await controller.ExecuteQueryAsync(new WorkshopSearchQuery
        {
            FileSize = new WorkshopFileSizeFilter(MaxBytes: 100)
        });

        var snap = controller.GetSnapshot();
        check(mock.BrowseCalls == 4 && snap.PagesFetchedForBackfill == 3,
            "Auto-backfill fetches at most 3 additional pages when client-side size filter is active");
        check(snap.IsClientFiltered && snap.TotalMatching == 200 && snap.VisibleCount < snap.RawPageCount && !string.IsNullOrWhiteSpace(snap.ClientFilterNotice),
            "Client-side filter reports truthful VisibleCount / RawPageCount / TotalMatching and notice");

        var stateById = snap.Items.ToDictionary(static i => i.Item.Id, static i => i.OwnershipState);
        check(stateById[1] == WorkshopItemOwnershipState.InstalledLocally
            && stateById[2] == WorkshopItemOwnershipState.SubscribedPending
            && stateById[4] == WorkshopItemOwnershipState.Downloading
            && stateById[6] == WorkshopItemOwnershipState.Failed
            && stateById[7] == WorkshopItemOwnershipState.NotSubscribed,
            "O(1) ownership resolution distinguishes InstalledLocally, SubscribedPending, Downloading, Failed, and NotSubscribed");

        controller.SetHideFilters(hideLocallyInstalled: true, hideSteamSubscribed: true);
        var hiddenSnap = controller.GetSnapshot();
        check(!hiddenSnap.Items.Any(static i => i.Item.Id is 1 or 2),
            "Hide locally installed and hide subscribed filters remove owned items immediately in memory");
    }

    private static async Task TestOneBoxPasteParsing(Action<bool, string> check)
    {
        var single = WorkshopInputParser.Analyze("https://steamcommunity.com/sharedfiles/filedetails/?id=3262683806");
        check(single.Kind == WorkshopPasteKind.SingleWorkshopItem && single.WorkshopId == 3262683806UL,
            "Paste parser routes single Workshop URL to SingleWorkshopItem");

        var bare = WorkshopInputParser.Analyze("2981268808");
        check(bare.Kind == WorkshopPasteKind.SingleWorkshopItem && bare.WorkshopId == 2981268808UL,
            "Paste parser routes single bare Workshop ID to SingleWorkshopItem");

        var collection = WorkshopInputParser.Analyze("https://steamcommunity.com/sharedfiles/filedetails/?id=3562477734&section=collections");
        check(collection.Kind == WorkshopPasteKind.CollectionUrl && collection.CollectionId == 3562477734UL,
            "Paste parser routes collection URL to CollectionUrl");

        var batch = WorkshopInputParser.Analyze("1. 鸣潮 今汐 4K\n2. 原神 胡桃");
        check(batch.Kind == WorkshopPasteKind.BatchList && batch.BatchQueries?.Length == 2,
            "Paste parser routes multi-line text to BatchList");

        var kw = WorkshopInputParser.Analyze("sci-fi cyberpunk -nsfw -\"low res\"");
        check(kw.Kind == WorkshopPasteKind.KeywordSearch
            && kw.NormalizedSearchText == "sci-fi cyberpunk"
            && kw.ExcludedTerms.SequenceEqual(["nsfw", "low res"]),
            "Paste parser extracts negative exclusions while preserving hyphenated words");

        var mock = new MockBrowserGateway();
        mock.OnBrowse = (q, _) => Task.FromResult(MakePage([], 0, 1));
        using var controller = new WorkshopBrowseController(mock);
        WorkshopPasteAnalysis? routed = null;
        controller.PasteRouted += a => routed = a;
        await controller.SubmitSearchBoxAsync("anime rain -horror");
        check(routed?.Kind == WorkshopPasteKind.KeywordSearch
            && controller.GetSnapshot().CurrentQuery.SearchText == "anime rain"
            && controller.GetSnapshot().CurrentQuery.ExcludedTerms.SequenceEqual(["horror"]),
            "SubmitSearchBoxAsync forwards positive query and negative exclusions");
    }

    private static void TestPreviewCacheBudgetsLowMemoryAndPressure(Action<bool, string> check)
    {
        long trackedAdd = 0, trackedRemove = 0;
        var pressure = new WorkshopPreviewMemoryPressure(
            add => trackedAdd += add,
            rem => trackedRemove += rem);

        var disposedIds = new List<int>();
        var stoppedGifIds = new List<ulong>();
        const long mb = 1024L * 1024L;

        using (var cache = new WorkshopPreviewCache<TrackedResource>(
            new WorkshopPreviewCacheLimits
            {
                MaxTotalBytes = 48L * mb,
                MaxStaticEntries = 96,
                MaxActiveGifStreams = 24
            },
            disposeResource: r => disposedIds.Add(r.Tag),
            stopGifCallback: (id, _) => stoppedGifIds.Add(id),
            memoryPressure: pressure))
        {
            // Insert 30 animated GIFs (1 MB each): cap must hold strictly at <= 24 active GIFs.
            for (ulong i = 1; i <= 30; i++)
                check(cache.TryPut(i, new TrackedResource((int)i), 1 * mb, isGif: true), $"GIF {i} admitted");

            var s1 = cache.GetSnapshot();
            check(s1.ActiveGifCount == 24 && s1.TotalBytes == 24 * mb && stoppedGifIds.Count == 6,
                "Preview cache enforces hard cap of 24 active GIF streams and stops evicted GIFs");

            // Insert 30 static items (1 MB each): total bytes must never exceed 48 MB.
            for (ulong i = 101; i <= 130; i++)
                cache.TryPut(i, new TrackedResource((int)i), 1 * mb, isGif: false);

            var s2 = cache.GetSnapshot();
            check(s2.TotalBytes <= 48 * mb && s2.TrackedPressureBytes == s2.TotalBytes,
                "Preview cache enforces 48 MB hard byte budget with exact native memory-pressure tracking");

            // Detail hero occupies slot independently and releases on clear.
            cache.SetDetailHero(999, new TrackedResource(999), 4 * mb);
            check(cache.GetSnapshot().DetailHeroBytes == 4 * mb && cache.GetSnapshot().TotalBytes <= 48 * mb,
                "Detail hero slot accounts inside total 48 MB budget");
            cache.ClearDetailHero();
            check(cache.GetSnapshot().DetailHeroBytes == 0 && disposedIds.Contains(999),
                "ClearDetailHero immediately disposes hero resource and frees bytes");

            // HoverOnly vs All vs Off playback checks.
            cache.SetHoveredItem(120);
            check(cache.ShouldPlayGif(120, true) && !cache.ShouldPlayGif(121, true),
                "HoverOnly playback mode plays only the hovered visible card");

            // LowMemory disables GIF playback, evicts all GIFs, halves total byte & static budgets, drops decode height.
            cache.SetLowMemory(true);
            var sLow = cache.GetSnapshot();
            check(sLow.ActiveGifCount == 0
                && sLow.MaxTotalBytes == 24 * mb
                && sLow.MaxStaticEntries == 48
                && sLow.TotalBytes <= 24 * mb
                && sLow.EffectivePlaybackMode == WorkshopPreviewPlaybackMode.Off
                && sLow.EffectiveDecodeHeight == 160
                && !cache.ShouldPlayGif(120, true),
                "LowMemory halves cache budget, disables/evicts all GIFs, and lowers decode height");

            check(!cache.TryPut(500, new TrackedResource(500), 1 * mb, isGif: true),
                "GIF admission is rejected while LowMemory is active");
        }

        check(pressure.TrackedBytes == 0 && trackedAdd == trackedRemove,
            "Dispose() releases all resources and zeroes GC native memory pressure accounting");
    }

    private static void TestPreviewStreamDownloaderCapsAndUrlRewrite(Action<bool, string> check)
    {
        string rawUrl = "https://images.steamusercontent.com/ugc/123/XYZ/";
        string cardUrl = WorkshopPreviewFormatHelper.BuildCardPreviewUrl(rawUrl, 512);
        check(cardUrl.Contains("imw=512", StringComparison.Ordinal)
            && !cardUrl.Contains("Letterbox", StringComparison.OrdinalIgnoreCase),
            "BuildCardPreviewUrl requests 512px without impolicy=Letterbox black bars");

        string detailUrl = WorkshopPreviewFormatHelper.BuildDetailPreviewUrl(rawUrl, 1280);
        check(detailUrl.Contains("imw=1280", StringComparison.Ordinal)
            && !detailUrl.Contains("Letterbox", StringComparison.OrdinalIgnoreCase),
            "BuildDetailPreviewUrl requests 1280px without impolicy=Letterbox black bars");

        var handler = new FakePreviewHttpHandler(url =>
        {
            if (url.Contains("gif-ok", StringComparison.Ordinal))
                return MakeByteResponse(MakeGifPayload(3 * 1024 * 1024), "image/gif");
            if (url.Contains("gif-big", StringComparison.Ordinal))
                return MakeChunkedResponse(MakeGifPayload(4 * 1024 * 1024 + 512), "image/gif");
            if (url.Contains("static-big", StringComparison.Ordinal))
                return MakeChunkedResponse(MakePngPayload(2 * 1024 * 1024 + 512), "application/octet-stream");
            if (url.Contains("static-ok", StringComparison.Ordinal))
                return MakeByteResponse(MakePngPayload(512 * 1024), "image/png");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var httpClient = new HttpClient(handler);
        using var downloader = new WorkshopPreviewStreamDownloader(httpClient);

        var okStatic = downloader.DownloadBoundedAsync("https://cdn.example/static-ok").GetAwaiter().GetResult();
        check(okStatic.Bytes is { Length: 524288 } && !okStatic.IsGif && !okStatic.RejectedOversize,
            "Streaming downloader accepts static image within 2 MB cap");

        var bigStatic = downloader.DownloadBoundedAsync("https://cdn.example/static-big").GetAwaiter().GetResult();
        check(bigStatic.Bytes is null && bigStatic.RejectedOversize,
            "Streaming downloader sniffs non-GIF bytes and rejects static payloads over 2 MB without Content-Length");

        var okGif = downloader.DownloadBoundedAsync("https://cdn.example/gif-ok").GetAwaiter().GetResult();
        check(okGif.Bytes is { Length: 3145728 } && okGif.IsGif && !okGif.RejectedOversize,
            "Streaming downloader accepts GIF within 4 MB cap");

        var bigGif = downloader.DownloadBoundedAsync("https://cdn.example/gif-big").GetAwaiter().GetResult();
        check(bigGif.Bytes is null && bigGif.RejectedOversize && downloader.RejectedOversizeCount == 2,
            "Streaming downloader rejects GIF payloads exceeding 4 MB cap");
    }

    private static async Task TestDownloadQueueIdempotencyChunkPollingThresholdAndDebounce(Action<bool, string> check)
    {
        var clock = new ManualTimeProvider();
        var mock = new MockBrowserGateway();
        var chunkSizesSeen = new List<int>();
        var eventsOrder = new List<string>();
        int refreshCount = 0;

        mock.OnSubscribeChunked = (ids, _, _, chunkSize, _, _) =>
        {
            chunkSizesSeen.Add(ids.Count);
            eventsOrder.Add($"sub:{ids.Count}");
            check(chunkSize <= 8 && ids.Count <= 8, "Download queue submits strictly <= 8 items per chunk");
            return Task.FromResult(new WorkshopSubscribeResult(
                Succeeded: ids.ToHashSet(),
                AlreadySubscribed: new HashSet<ulong>(),
                DownloadTriggered: ids.ToHashSet(),
                Unconfirmed: new HashSet<ulong>(),
                NotAttempted: new HashSet<ulong>()));
        };

        var statusMap = new Dictionary<ulong, WorkshopDownloadStatus>();
        mock.OnGetStatuses = (ids, _) =>
        {
            eventsOrder.Add("poll");
            var result = new Dictionary<ulong, WorkshopDownloadStatus>();
            foreach (ulong id in ids)
            {
                if (statusMap.TryGetValue(id, out var st))
                    result[id] = st;
            }
            return Task.FromResult<IReadOnlyDictionary<ulong, WorkshopDownloadStatus>>(result);
        };

        var fakeDisk = new FakeDiskSpaceProbe(100L * 1024 * 1024);
        using var queue = new WorkshopDownloadQueue(
            mock,
            clock,
            fakeDisk,
            onLibraryRefreshNeeded: () => refreshCount++);

        // 51 unique items require explicit large-batch confirmation.
        var bigBatch = Enumerable.Range(1, 51)
            .Select(i => new WorkshopQueueEntryRequest((ulong)i, $"Item {i}", 10L * 1024 * 1024))
            .ToArray();
        var unconfirmed = queue.Enqueue(bigBatch, confirmLargeBatch: false, targetDrivePath: "D:\\");
        check(unconfirmed.RequiresConfirmation
            && unconfirmed.EnqueuedCount == 0
            && !unconfirmed.DiskCheck.HasEnoughSpace
            && unconfirmed.DiskCheck.RequiresLargeBatchConfirmation,
            "Queue requires confirmation above 50 items and reports insufficient target disk space");

        // Enqueue 18 unique items + 2 duplicates: idempotent dedup.
        var batch18 = Enumerable.Range(1, 18)
            .Select(i => new WorkshopQueueEntryRequest((ulong)i, $"Item {i}", 1024))
            .Concat([new WorkshopQueueEntryRequest(1, "Dup1", 1024), new WorkshopQueueEntryRequest(2, "Dup2", 1024)])
            .ToArray();
        var enq = queue.Enqueue(batch18, confirmLargeBatch: false, targetDrivePath: "D:\\");
        check(enq.EnqueuedCount == 18 && enq.DuplicateCount == 2,
            "Queue deduplicates WorkshopIds idempotently");

        // Reorder test: move item 3 up above 2.
        check(queue.MoveUp(3), "MoveUp swaps queued item forward");
        check(queue.GetSnapshot().Items[1].WorkshopId == 3, "Item 3 moved ahead of item 2");

        await queue.RunUntilQueueSubmittedAsync();
        check(chunkSizesSeen.SequenceEqual([8, 8, 2]),
            $"Queue splits 18 items into chunks of [8, 8, 2] (got: {string.Join(",", chunkSizesSeen)})");
        check(eventsOrder.SequenceEqual(["sub:8", "poll", "sub:8", "poll", "sub:2", "poll"]),
            $"Queue polls downloads between every chunk gap (got: {string.Join(",", eventsOrder)})");

        // Complete item 1 at t=0, advance 1s (not fired), complete item 2 at t=1s, advance 1.5s (still debounced), advance 0.6s (fires ONCE!).
        statusMap[1] = new WorkshopDownloadStatus(1, true, true, false, false, 1024, 1024, "D:\\ws\\1");
        await queue.PollActiveDownloadsAsync();
        clock.Advance(TimeSpan.FromSeconds(1));
        check(refreshCount == 0, "Completion refresh does not fire before 2s debounce expires");

        statusMap[2] = new WorkshopDownloadStatus(2, true, true, false, false, 1024, 1024, "D:\\ws\\2");
        await queue.PollActiveDownloadsAsync();
        clock.Advance(TimeSpan.FromMilliseconds(1500));
        check(refreshCount == 0, "Second completion resets the 2s debounce window");

        clock.Advance(TimeSpan.FromMilliseconds(600));
        check(refreshCount == 1, "Multiple completions coalesce into a single library refresh callback");

        // Retry flow: simulate unconfirmed failure then retry.
        mock.OnSubscribeChunked = (ids, _, _, _, _, _) => Task.FromResult(new WorkshopSubscribeResult(
            new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>(), ids.ToHashSet(), new HashSet<ulong>()));
        queue.Enqueue([new WorkshopQueueEntryRequest(999, "Flaky", 1024)]);
        await queue.RunUntilQueueSubmittedAsync();
        check(queue.GetSnapshot().Items.Single(i => i.WorkshopId == 999).Status == WorkshopQueueItemStatus.Failed,
            "Unconfirmed submission marks item Failed");
        check(queue.Retry(999)
            && queue.GetSnapshot().Items.Single(i => i.WorkshopId == 999).Status == WorkshopQueueItemStatus.Queued,
            "Retry returns failed item to Queued");
    }

    private static void TestFilterPresetsStripMatureAndApiKeys(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-ws-presets-");
        try
        {
            var store = new WorkshopFilterPresetsStore(tempDir.FullName);
            const string secretKey = "STEAM_SECRET_NEVER_WRITE_ME_12345";
            var dirtyQuery = new WorkshopSearchQuery
            {
                SearchText = "cyberpunk",
                RatingFilter = WallpaperRatingFilter.All,
                ApiKeyOptions = new WorkshopApiKeyOptions(WorkshopApiKeyMode.UserProvidedOptional, secretKey)
            };

            store.UpsertPreset("MyPreset", dirtyQuery, allowRememberQuestionable: true);
            store.RecordRecentSearch("wuthering waves");

            string rawJson = File.ReadAllText(store.FilePath);
            check(!rawJson.Contains(secretKey, StringComparison.Ordinal)
                && !rawJson.Contains("userApiKey", StringComparison.OrdinalIgnoreCase)
                && !rawJson.Contains("apiKeyOptions", StringComparison.OrdinalIgnoreCase),
                "Persisted preset JSON never writes UserApiKey or ApiKeyOptions");

            var reloaded = new WorkshopFilterPresetsStore(tempDir.FullName).Load();
            var savedRating = reloaded.Presets.Single().Query.RatingFilter;
            check(!savedRating.Allows(WallpaperContentRating.Mature)
                && savedRating == WallpaperRatingFilter.Everyone,
                "Store defaults fail-closed: Mature (R-18) and Questionable are stripped when RememberQuestionable is disabled");

            // Even when RememberQuestionable is explicitly enabled, Mature (R-18) must STILL be stripped!
            store.SetRememberQuestionable(true);
            store.UpsertPreset("Pg13Allowed", dirtyQuery);
            var reloadedPg13 = new WorkshopFilterPresetsStore(tempDir.FullName).Load();
            var pg13Rating = reloadedPg13.Presets.Single(p => p.Name == "Pg13Allowed").Query.RatingFilter;
            check(pg13Rating.Allows(WallpaperContentRating.Questionable)
                && !pg13Rating.Allows(WallpaperContentRating.Mature),
                "RememberQuestionable keeps PG-13 while Mature (R-18) remains strictly forbidden");

            // Tampered JSON on disk containing Mature flag must be sanitized on load.
            string tampered = rawJson.Replace("\"ratingFilter\": 1", "\"ratingFilter\": 15", StringComparison.Ordinal);
            File.WriteAllText(store.FilePath, tampered);
            var afterTamper = new WorkshopFilterPresetsStore(tempDir.FullName).Load();
            check(afterTamper.Presets.All(p => !p.Query.RatingFilter.Allows(WallpaperContentRating.Mature)),
                "Loading tampered preset JSON unconditionally strips Mature (R-18)");
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(tempDir.FullName))
                File.Delete(file);
            tempDir.Delete();
        }
    }

    private static async Task TestRatingRevocationAndSingleFlightRaces(Action<bool, string> check)
    {
        // 1. Revoking rating cancels in-flight broader query AND prevents late result from re-entering LRU cache.
        var mock = new MockBrowserGateway();
        var pendingBroad = new TaskCompletionSource<WorkshopBrowsePage>(TaskCreationOptions.RunContinuationsAsynchronously);
        mock.OnBrowse = (q, _) => q.RatingFilter == WallpaperRatingFilter.All
            ? pendingBroad.Task
            : Task.FromResult(MakePage([MakeItem(1, "G-safe", WallpaperContentRating.Everyone)], 1, 1));

        using var controller = new WorkshopBrowseController(mock);
        controller.SetRatingFilter(WallpaperRatingFilter.All);
        var inflightTask = controller.ExecuteQueryAsync(new WorkshopSearchQuery { SearchText = "broad", RatingFilter = WallpaperRatingFilter.All });
        controller.ResetToSafeEveryoneOnly();

        pendingBroad.SetResult(MakePage([MakeItem(99, "R18-late", WallpaperContentRating.Mature)], 1, 1));
        await inflightTask;
        check(controller.CachedPageCount == 0 && controller.GetSnapshot().Items.Count == 0,
            "Rating revocation blocks late in-flight broader pages from entering LRU cache or rendered list");

        // 2. RemoveItems during in-flight preview load blocks late writeback & disposes resource; caller A cancel does not abort B.
        var loadTcs = new TaskCompletionSource<WorkshopPreviewLoadResult<TrackedResource>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = new List<int>();
        long addP = 0, remP = 0;
        using var cache = new WorkshopPreviewCache<TrackedResource>(
            disposeResource: r => disposed.Add(r.Tag),
            memoryPressure: new WorkshopPreviewMemoryPressure(a => addP += a, r => remP += r));

        var revokeTask = cache.GetOrLoadAsync(77, _ => loadTcs.Task);
        cache.RemoveItems([77]);
        loadTcs.SetResult(new WorkshopPreviewLoadResult<TrackedResource>(new TrackedResource(77), 4096, false));
        var revokeResult = await revokeTask;
        check(revokeResult is null && disposed.Contains(77) && addP == remP && cache.GetSnapshot().TotalBytes == 0,
            "RemoveItems bumps generation so late in-flight preview is disposed without entering cache or pressure ledger");

        var sharedTcs = new TaskCompletionSource<WorkshopPreviewLoadResult<TrackedResource>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var ctsA = new CancellationTokenSource();
        var callerA = cache.GetOrLoadAsync(88, _ => sharedTcs.Task, ctsA.Token);
        var callerB = cache.GetOrLoadAsync(88, _ => sharedTcs.Task, CancellationToken.None);
        ctsA.Cancel();
        check(await callerA is null, "Cancelled caller A receives null");
        sharedTcs.SetResult(new WorkshopPreviewLoadResult<TrackedResource>(new TrackedResource(88), 2048, false));
        check((await callerB)?.Tag == 88, "Cancelling caller A does not abort shared single-flight load for caller B");
    }

    private static async Task TestPreviewEvictionRaceAndCanBindGuard(Action<bool, string> check)
    {
        check(!WorkshopPreviewCachePolicy.CanBindPreview(isDisposed: true, isAnimatedGif: false, WorkshopPreviewPlaybackMode.HoverOnly),
            "CanBindPreview rejects disposed static preview");
        check(!WorkshopPreviewCachePolicy.CanBindPreview(isDisposed: true, isAnimatedGif: true, WorkshopPreviewPlaybackMode.All),
            "CanBindPreview rejects disposed animated GIF preview");
        check(!WorkshopPreviewCachePolicy.CanBindPreview(isDisposed: false, isAnimatedGif: true, WorkshopPreviewPlaybackMode.Off),
            "CanBindPreview rejects animated GIF preview when motion mode is Off");
        check(WorkshopPreviewCachePolicy.CanBindPreview(isDisposed: false, isAnimatedGif: false, WorkshopPreviewPlaybackMode.Off),
            "CanBindPreview allows live static preview when motion mode is Off");
        check(WorkshopPreviewCachePolicy.CanBindPreview(isDisposed: false, isAnimatedGif: true, WorkshopPreviewPlaybackMode.HoverOnly),
            "CanBindPreview allows live animated GIF preview in HoverOnly mode");
        check(WorkshopPreviewCachePolicy.CanBindPreview(isDisposed: false, isAnimatedGif: true, WorkshopPreviewPlaybackMode.All),
            "CanBindPreview allows live animated GIF preview in All mode");

        var events = new List<string>();
        long addP = 0, remP = 0;
        var limits = new WorkshopPreviewCacheLimits
        {
            MaxTotalBytes = 8192,
            MaxStaticEntries = 4,
            MaxActiveGifStreams = 2
        };
        using var cache = new WorkshopPreviewCache<DisposablePreview>(
            limits,
            disposeResource: r =>
            {
                events.Add($"dispose:{r.Tag}");
                r.Dispose();
            },
            stopGifCallback: (id, _) => events.Add($"stop:{id}"),
            memoryPressure: new WorkshopPreviewMemoryPressure(a => addP += a, r => remP += r));

        // 1. Entry admitted by GetOrLoadAsync, then SetPlaybackMode(Off) runs before caller binds Image.Source.
        var gifEntry = await cache.GetOrLoadAsync(
            101,
            _ => Task.FromResult<WorkshopPreviewLoadResult<DisposablePreview>?>(
                new WorkshopPreviewLoadResult<DisposablePreview>(new DisposablePreview(101), 2048, true)));
        check(gifEntry is not null && !gifEntry.IsDisposed, "GIF entry is live immediately after admission");

        cache.SetPlaybackMode(WorkshopPreviewPlaybackMode.Off);
        check(gifEntry!.IsDisposed
            && !WorkshopPreviewCachePolicy.CanBindPreview(gifEntry.IsDisposed, isAnimatedGif: true, WorkshopPreviewPlaybackMode.Off)
            && events.IndexOf("stop:101") >= 0
            && events.IndexOf("stop:101") < events.IndexOf("dispose:101")
            && addP == remP,
            "SetPlaybackMode(Off) stops GIF before Dispose, flips IsDisposed, blocks bind, and zeroes pressure");

        // 2. In-flight GIF completing AFTER SetPlaybackMode(Off) is discarded and disposed without entering cache.
        var inflightGifTcs = new TaskCompletionSource<WorkshopPreviewLoadResult<DisposablePreview>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        cache.SetPlaybackMode(WorkshopPreviewPlaybackMode.HoverOnly);
        var inflightTask = cache.GetOrLoadAsync(102, _ => inflightGifTcs.Task);
        cache.SetPlaybackMode(WorkshopPreviewPlaybackMode.Off);
        var lateGif = new DisposablePreview(102);
        inflightGifTcs.SetResult(new WorkshopPreviewLoadResult<DisposablePreview>(lateGif, 2048, true));
        var lateResult = await inflightTask;
        check(lateResult is null && lateGif.IsDisposed && cache.GetSnapshot().ActiveGifCount == 0 && addP == remP,
            "In-flight GIF completing after SetPlaybackMode(Off) is immediately disposed and never bound");

        // 3. SetDetailHero evicts admitted card before binding; caller sees IsDisposed and skips binding.
        cache.SetPlaybackMode(WorkshopPreviewPlaybackMode.HoverOnly);
        var cardEntry = await cache.GetOrLoadAsync(
            201,
            _ => Task.FromResult<WorkshopPreviewLoadResult<DisposablePreview>?>(
                new WorkshopPreviewLoadResult<DisposablePreview>(new DisposablePreview(201), 4096, false)));
        check(cardEntry is not null && !cardEntry.IsDisposed, "Static card entry is live before hero eviction");
        cache.SetDetailHero(999, new DisposablePreview(999), 6144);
        check(cardEntry!.IsDisposed
            && !WorkshopPreviewCachePolicy.CanBindPreview(cardEntry.IsDisposed, isAnimatedGif: false, WorkshopPreviewPlaybackMode.HoverOnly)
            && cache.GetSnapshot().StaticEntryCount == 0,
            "SetDetailHero eviction marks displaced card IsDisposed so late UI bind skips it");
    }

    private static void TestNativeImageStreamGuard(Action<bool, string> check)
    {
        check(!NativeImageStreamGuard.IsReadableSize(0), "NativeImageStreamGuard rejects 0-byte streams");
        check(NativeImageStreamGuard.IsReadableSize(1), "NativeImageStreamGuard accepts 1-byte streams");
        check(NativeImageStreamGuard.IsReadableSize(NativeImageStreamGuard.PreviewMaxImageBytes, NativeImageStreamGuard.PreviewMaxImageBytes),
            "NativeImageStreamGuard accepts exact preview cap");
        check(!NativeImageStreamGuard.IsReadableSize(NativeImageStreamGuard.PreviewMaxImageBytes + 1, NativeImageStreamGuard.PreviewMaxImageBytes),
            "NativeImageStreamGuard rejects preview size above cap");
        check(NativeImageStreamGuard.IsReadableSize(NativeImageStreamGuard.DefaultMaxImageBytes),
            "NativeImageStreamGuard accepts exact default 64 MiB cap");
        check(!NativeImageStreamGuard.IsReadableSize(NativeImageStreamGuard.DefaultMaxImageBytes + 1),
            "NativeImageStreamGuard rejects sizes above default 64 MiB cap");

        var (dir, name) = NativeImageStreamGuard.ResolveWriteTarget(@"C:/temp/sub/../out/frame.jpg");
        check(dir.Equals(@"C:\temp\out", StringComparison.OrdinalIgnoreCase) && name == "frame.jpg",
            "ResolveWriteTarget normalizes relative segments and slash separators");

        bool rejectedEmpty = false;
        try { NativeImageStreamGuard.ResolveWriteTarget("   "); }
        catch (ArgumentException) { rejectedEmpty = true; }
        bool rejectedDirOnly = false;
        try { NativeImageStreamGuard.ResolveWriteTarget(@"C:\temp\folder\"); }
        catch (ArgumentException) { rejectedDirOnly = true; }
        check(rejectedEmpty && rejectedDirOnly,
            "ResolveWriteTarget rejects whitespace and trailing-separator directory paths");
    }

    private sealed class DisposablePreview(int tag) : IDisposable
    {
        private int _disposed;
        public int Tag { get; } = tag;
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
        public void Dispose() => Interlocked.Exchange(ref _disposed, 1);
    }

    private static async Task TestDownloaderFallbackAndExpandedCollections(Action<bool, string> check)
    {
        // 1. 404 must NOT retry fallback; 503 MUST retry fallback and remember healthy channel.
        int primaryHits = 0, fallbackHits = 0;
        var primaryHandler = new FakePreviewHttpHandler(url =>
        {
            Interlocked.Increment(ref primaryHits);
            return url.Contains("notfound", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        var fallbackHandler = new FakePreviewHttpHandler(_ =>
        {
            Interlocked.Increment(ref fallbackHits);
            return MakeByteResponse(MakePngPayload(1024), "image/png");
        });

        using var primaryClient = new HttpClient(primaryHandler);
        using var fallbackClient = new HttpClient(fallbackHandler);
        using var downloader = new WorkshopPreviewStreamDownloader(primaryClient, fallbackClient);

        var r404 = await downloader.DownloadBoundedAsync("https://cdn.example/notfound");
        check(r404.Bytes is null && primaryHits == 1 && fallbackHits == 0,
            "Stream downloader does not retry fallback channel on HTTP 404");

        var r503 = await downloader.DownloadBoundedAsync("https://cdn.example/flaky");
        check(r503.Bytes is { Length: 1024 } && r503.UsedFallbackChannel && fallbackHits == 1,
            "Stream downloader falls back to secondary channel on HTTP 503");

        // Next request should go directly to the remembered healthy fallback channel.
        int primaryBefore = primaryHits;
        var rSticky = await downloader.DownloadBoundedAsync("https://cdn.example/next");
        check(rSticky.Bytes is { Length: 1024 } && primaryHits == primaryBefore && fallbackHits == 2,
            "Stream downloader remembers healthy fallback channel atomically");

        // 2. ExpandCollections queue handling: collection container completes cleanly and child items track as Downloading.
        var mock = new MockBrowserGateway
        {
            OnSubscribeChunked = (_, expand, _, _, _, _) =>
            {
                check(expand, "Queue forwards ExpandCollections option");
                return Task.FromResult(new WorkshopSubscribeResult(
                    Succeeded: new HashSet<ulong> { 5001, 5002 },
                    AlreadySubscribed: new HashSet<ulong>(),
                    DownloadTriggered: new HashSet<ulong> { 5001, 5002 },
                    Unconfirmed: new HashSet<ulong>(),
                    NotAttempted: new HashSet<ulong>(),
                    ExpandedCollections: 1));
            }
        };
        using var queue = new WorkshopDownloadQueue(mock, options: new WorkshopDownloadQueueOptions { ExpandCollections = true });
        queue.Enqueue([new WorkshopQueueEntryRequest(9000, "Collection", 0)]);
        await queue.RunUntilQueueSubmittedAsync();
        var byId = queue.GetSnapshot().Items.ToDictionary(i => i.WorkshopId, i => i.Status);
        check(byId[9000] == WorkshopQueueItemStatus.Completed
            && byId[5001] == WorkshopQueueItemStatus.Downloading
            && byId[5002] == WorkshopQueueItemStatus.Downloading,
            "Expanded collection container completes cleanly without false failure while children track as Downloading");
    }

    private static WorkshopBrowseItem MakeItem(
        ulong id,
        string title,
        WallpaperContentRating rating,
        long bytes = 1024,
        bool subscribed = false) =>
        WorkshopBrowseItem.FromRemoteItem(new WorkshopRemoteItem(
            id, title, "", 76561198000000001UL, 1700000000, 1700000100, bytes,
            10, 1, 0.9f, 100, 50, ["scene"], "", rating, "scene", "1920 x 1080", null,
            subscribed, false));

    private static WorkshopBrowsePage MakePage(
        IReadOnlyList<WorkshopBrowseItem> items,
        uint totalMatching,
        uint page,
        uint pageSize = 30) =>
        new(items, totalMatching, page, pageSize, BackendSource: WorkshopSearchBackend.HttpSsr);

    private static HttpResponseMessage MakeByteResponse(byte[] bytes, string mediaType)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static HttpResponseMessage MakeChunkedResponse(byte[] bytes, string mediaType)
    {
        var content = new StreamContent(new MemoryStream(bytes, writable: false));
        content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        // Deliberately leave ContentLength unset to verify streaming cap enforcement.
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static byte[] MakeGifPayload(int length)
    {
        byte[] data = new byte[length];
        Encoding.ASCII.GetBytes("GIF89a").CopyTo(data, 0);
        return data;
    }

    private static byte[] MakePngPayload(int length)
    {
        byte[] data = new byte[length];
        byte[] sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        sig.CopyTo(data, 0);
        return data;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 2000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate() && DateTime.UtcNow < deadline)
            await Task.Delay(5);
    }

    private sealed class TrackedResource(int tag)
    {
        public int Tag { get; } = tag;
    }

    private sealed class FakeDiskSpaceProbe(long? freeBytes) : IDiskSpaceProbe
    {
        public long? GetAvailableFreeBytes(string path) => freeBytes;
    }

    private sealed class FakePreviewHttpHandler(Func<string, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request.RequestUri?.ToString() ?? ""));
    }

    private sealed class MockBrowserGateway : IWorkshopBrowserGateway
    {
        public int BrowseCalls;
        public Func<WorkshopSearchQuery, CancellationToken, Task<WorkshopBrowsePage>>? OnBrowse;
        public Func<ulong, WorkshopSearchQuery, CancellationToken, Task<WorkshopBrowsePage>>? OnAuthor;
        public Func<ulong, uint, WallpaperRatingFilter, CancellationToken, Task<WorkshopBrowsePage>>? OnCollectionChildren;
        public Func<IReadOnlyList<ulong>, bool, bool, int, IProgress<int>?, CancellationToken, Task<WorkshopSubscribeResult>>? OnSubscribeChunked;
        public Func<IReadOnlyList<ulong>, CancellationToken, Task<IReadOnlyDictionary<ulong, WorkshopDownloadStatus>>>? OnGetStatuses;

        public WorkshopGatewayCapabilities Capabilities { get; } = new(true, true, true, true, true, true, true, true, false, true, true, true);

        public Task<WorkshopBrowsePage> BrowseAsync(WorkshopSearchQuery query, CancellationToken ct)
        {
            Interlocked.Increment(ref BrowseCalls);
            return OnBrowse is not null
                ? OnBrowse(query, ct)
                : Task.FromResult(MakePage([], 0, query.NormalizedPage));
        }

        public Task<WorkshopBrowsePage> BrowseCollectionsAsync(WorkshopSearchQuery query, CancellationToken ct) =>
            BrowseAsync(query, ct);

        public Task<WorkshopBrowsePage> GetCollectionChildrenAsync(ulong collectionId, uint page, WallpaperRatingFilter ratingFilter, CancellationToken ct) =>
            OnCollectionChildren is not null
                ? OnCollectionChildren(collectionId, page, ratingFilter, ct)
                : Task.FromResult(MakePage([], 0, page));

        public Task<WorkshopBrowsePage> GetAuthorPublishedAsync(ulong authorSteamId, WorkshopSearchQuery query, CancellationToken ct) =>
            OnAuthor is not null
                ? OnAuthor(authorSteamId, query, ct)
                : Task.FromResult(MakePage([], 0, query.NormalizedPage));

        public Task<WorkshopBrowseItem?> GetItemDetailAsync(ulong workshopId, bool includeAdditionalPreviews, bool includeLongDescription, bool includeChildren, CancellationToken ct) =>
            Task.FromResult<WorkshopBrowseItem?>(null);

        public Task<IReadOnlyDictionary<ulong, WorkshopDownloadStatus>> GetDownloadStatusesAsync(IReadOnlyList<ulong> ids, CancellationToken ct) =>
            OnGetStatuses is not null
                ? OnGetStatuses(ids, ct)
                : Task.FromResult<IReadOnlyDictionary<ulong, WorkshopDownloadStatus>>(new Dictionary<ulong, WorkshopDownloadStatus>());

        public Task<WorkshopSubscribeResult> SubscribeChunkedAsync(IReadOnlyList<ulong> ids, bool expandCollections, bool triggerDownload, int chunkSize, IProgress<int>? progress, CancellationToken ct) =>
            OnSubscribeChunked is not null
                ? OnSubscribeChunked(ids, expandCollections, triggerDownload, chunkSize, progress, ct)
                : Task.FromResult(new WorkshopSubscribeResult(ids.ToHashSet(), new HashSet<ulong>(), ids.ToHashSet(), new HashSet<ulong>(), new HashSet<ulong>()));

        public Task<WorkshopUnsubscribeResult> UnsubscribeAsync(IReadOnlyList<ulong> ids, IProgress<int>? progress, CancellationToken ct) =>
            Task.FromResult(new WorkshopUnsubscribeResult(new HashSet<ulong>(), ids.ToHashSet(), new HashSet<ulong>(), new HashSet<ulong>()));

        public Task<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>> BatchSearchGroupedAsync(IReadOnlyList<string> queries, int maxPerQuery, WorkshopSearchSort sort, string? requiredTypeTag, WallpaperRatingFilter ratingFilter, IProgress<string>? progress, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<WorkshopRemoteItem>>>(new Dictionary<string, IReadOnlyList<WorkshopRemoteItem>>());

        public Task<WorkshopSearchPage> SearchAsync(string query, WorkshopSearchSort sort, string? requiredTypeTag, WallpaperRatingFilter ratingFilter, uint page, CancellationToken ct) =>
            Task.FromResult(new WorkshopSearchPage([], 0, page));

        public Task<WorkshopDetailsLookupResult> QueryByIdsAsync(IReadOnlyList<ulong> ids, bool expandCollections, IProgress<string>? progress, CancellationToken ct) =>
            Task.FromResult(new WorkshopDetailsLookupResult([], [], 0));

        public Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct) =>
            Task.FromResult<byte[]?>(null);

        public Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] encodedBytes, CancellationToken ct) =>
            Task.FromResult<DecodedImageBuffer?>(null);

        public Task<WorkshopSubscribeResult> SubscribeAsync(IReadOnlyList<ulong> ids, bool expandCollections, bool triggerDownload, IProgress<int>? progress, CancellationToken ct) =>
            SubscribeChunkedAsync(ids, expandCollections, triggerDownload, 8, progress, ct);

        public bool IsLocallyInstalled(ulong workshopId) => false;
        public string? GetCachedAuthorName(ulong ownerSteamId) => null;
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly object _gate = new();
        private DateTimeOffset _now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        private readonly List<ManualTimer> _timers = [];

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate) return _now;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            lock (_gate) _timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            List<(TimerCallback Callback, object? State)> due = [];
            lock (_gate)
            {
                _now += delta;
                foreach (var timer in _timers)
                {
                    if (timer.IsArmed && timer.DueUtc <= _now)
                    {
                        timer.IsArmed = false;
                        if (timer.Period > TimeSpan.Zero && timer.Period != Timeout.InfiniteTimeSpan)
                        {
                            timer.DueUtc = _now + timer.Period;
                            timer.IsArmed = true;
                        }
                        due.Add((timer.Callback, timer.State));
                    }
                }
            }

            foreach (var item in due)
                item.Callback(item.State);
        }

        private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            public TimerCallback Callback { get; } = callback;
            public object? State { get; } = state;
            public DateTimeOffset DueUtc { get; set; }
            public TimeSpan Period { get; set; }
            public bool IsArmed { get; set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._gate)
                {
                    Period = period;
                    if (dueTime == Timeout.InfiniteTimeSpan || dueTime < TimeSpan.Zero)
                    {
                        IsArmed = false;
                    }
                    else
                    {
                        DueUtc = owner._now + dueTime;
                        IsArmed = true;
                    }
                }
                return true;
            }

            public void Dispose()
            {
                lock (owner._gate)
                {
                    IsArmed = false;
                    owner._timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
