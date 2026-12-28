using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using WallArchivist.ClassificationChecks;
using WallArchivist.Services;

internal static class WorkshopControllerChecks
{
    public static void Run(Action<bool, string> check)
    {
        TestRequestEpochHideCancellationAndMultiAliasPagination(check).GetAwaiter().GetResult();
        TestDefaultEveryoneImmediateRatingRevocationAndClientFilters(check);
        TestBreadcrumbsBackForwardScrollAndStricterRatingRestore(check);
        TestOneBoxPasteParsing(check);
        TestPreviewCacheBudgetsLowMemoryAndPressure(check);
        TestPreviewStreamDownloaderCapsAndUrlRewrite(check);
        TestLiveDownloadQueueDedupBatchingPollingRetryAndDiskBudget(check).GetAwaiter().GetResult();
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

        var dir = CheckTestHelpers.FindRepoDirectory("WallArchivist", "WallArchivist.csproj");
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

    private static async Task TestRequestEpochHideCancellationAndMultiAliasPagination(Action<bool, string> check)
    {
        var mock = new MockBrowserGateway();
        var slowTcs = new TaskCompletionSource<WorkshopBrowsePage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastTcs = new TaskCompletionSource<WorkshopBrowsePage>(TaskCreationOptions.RunContinuationsAsynchronously);

        mock.OnBrowse = (query, _) =>
        {
            if (query.SearchText == "slow") return slowTcs.Task;
            if (query.SearchText == "fast") return fastTcs.Task;
            return Task.FromResult(MakePage([MakeItem(1, query.SearchText, WallpaperContentRating.Everyone)], 1, query.NormalizedPage));
        };

        int requestEpoch = 0;
        int hideEpoch = 0;
        var aliasHistory = new WorkshopAliasPageHistory();
        var cursorByPage = new Dictionary<uint, string>();
        WorkshopMultiAliasSearchCoordinator? coordinator = null;
        WorkshopMultiAliasSearchCoordinator GetCoord() =>
            coordinator ??= new WorkshopMultiAliasSearchCoordinator(mock, () => false, () => false);

        // 1. Out-of-order response guard: older "slow" query completes AFTER newer "fast" query.
        int slowEpoch = Interlocked.Increment(ref requestEpoch);
        int slowHide = Volatile.Read(ref hideEpoch);
        var slowTask = WorkshopBrowseSessionHelper.ExecuteBrowsePageAsync(
            mock,
            new WorkshopSearchQuery { SearchText = "slow" },
            activeMultiAliasTerms: null,
            GetCoord,
            aliasHistory,
            cursorByPage,
            isStale: () => Volatile.Read(ref hideEpoch) != slowHide || slowEpoch != Volatile.Read(ref requestEpoch),
            getActiveRatingFilter: () => WallpaperRatingFilter.Everyone,
            hasUserApiKey: false,
            CancellationToken.None,
            CancellationToken.None);

        int fastEpoch = Interlocked.Increment(ref requestEpoch);
        int fastHide = Volatile.Read(ref hideEpoch);
        var fastTask = WorkshopBrowseSessionHelper.ExecuteBrowsePageAsync(
            mock,
            new WorkshopSearchQuery { SearchText = "fast" },
            activeMultiAliasTerms: null,
            GetCoord,
            aliasHistory,
            cursorByPage,
            isStale: () => Volatile.Read(ref hideEpoch) != fastHide || fastEpoch != Volatile.Read(ref requestEpoch),
            getActiveRatingFilter: () => WallpaperRatingFilter.Everyone,
            hasUserApiKey: false,
            CancellationToken.None,
            CancellationToken.None);

        fastTcs.SetResult(MakePage([MakeItem(200, "FAST-WINNER", WallpaperContentRating.Everyone)], 1, 1));
        var fastOutcome = await fastTask;
        check(!fastOutcome.IsStale && fastOutcome.RatingFilteredItems?.Single().Id == 200,
            "Fast newer query updates visible results");

        // Deliberately complete stale query even if gateway ignored cancellation token.
        slowTcs.SetResult(MakePage([MakeItem(100, "SLOW-STALE", WallpaperContentRating.Everyone)], 1, 1));
        var slowOutcome = await slowTask;
        check(slowOutcome.IsStale && slowOutcome.Page is null && slowOutcome.RatingFilteredItems is null,
            "Request epoch guard rejects stale slow response after newer fast query");

        // 2. Hide-for-reuse cancellation: bumping hideEpoch + canceling token suppresses late result.
        var hideTcs = new TaskCompletionSource<WorkshopBrowsePage>(TaskCreationOptions.RunContinuationsAsynchronously);
        mock.OnBrowse = (_, _) => hideTcs.Task;
        using var hideCts = new CancellationTokenSource();
        int hiddenReqEpoch = Interlocked.Increment(ref requestEpoch);
        int hiddenHideEpoch = Volatile.Read(ref hideEpoch);
        var hiddenTask = WorkshopBrowseSessionHelper.ExecuteBrowsePageAsync(
            mock,
            new WorkshopSearchQuery { SearchText = "hidden" },
            activeMultiAliasTerms: null,
            GetCoord,
            aliasHistory,
            cursorByPage,
            isStale: () => Volatile.Read(ref hideEpoch) != hiddenHideEpoch || hiddenReqEpoch != Volatile.Read(ref requestEpoch),
            getActiveRatingFilter: () => WallpaperRatingFilter.Everyone,
            hasUserApiKey: false,
            hideCts.Token,
            hideCts.Token);

        Interlocked.Increment(ref hideEpoch);
        Interlocked.Increment(ref requestEpoch);
        hideCts.Cancel();
        hideTcs.SetResult(MakePage([MakeItem(300, "LATE-AFTER-HIDE", WallpaperContentRating.Everyone)], 1, 1));
        var hiddenOutcome = await hiddenTask;
        check(hiddenOutcome.IsStale && hiddenOutcome.Page is null && hiddenOutcome.Diagnostic is null,
            "HideForReuse epoch bump + cancellation discards late in-flight browse response");

        // 3. Multi-alias pagination + cursor forwarding + signature API-key redaction.
        var seenCursorsByTerm = new Dictionary<string, List<string?>>(StringComparer.OrdinalIgnoreCase);
        mock.OnBrowse = (q, _) =>
        {
            lock (seenCursorsByTerm)
            {
                if (!seenCursorsByTerm.TryGetValue(q.SearchText, out var list))
                    seenCursorsByTerm[q.SearchText] = list = [];
                list.Add(q.Cursor);
            }
            ulong idBase = q.SearchText == "Frieren" ? 1000UL : 2000UL;
            return Task.FromResult(new WorkshopBrowsePage(
                [MakeItem(idBase + q.NormalizedPage, $"{q.SearchText} p{q.NormalizedPage}", WallpaperContentRating.Everyone)],
                TotalMatching: 60,
                Page: q.NormalizedPage,
                PageSize: 30,
                NextCursor: $"cur-{q.SearchText}-p{q.NormalizedPage + 1}",
                BackendSource: WorkshopSearchBackend.UserWebApi));
        };

        string[] aliases = ["芙莉莲", "Frieren"];
        int mEpoch1 = Interlocked.Increment(ref requestEpoch);
        int mHide1 = Volatile.Read(ref hideEpoch);
        var p1Query = new WorkshopSearchQuery { SearchText = "芙莉莲", Page = 1 };
        var m1 = await WorkshopBrowseSessionHelper.ExecuteBrowsePageAsync(
            mock,
            p1Query,
            aliases,
            GetCoord,
            aliasHistory,
            cursorByPage,
            isStale: () => Volatile.Read(ref hideEpoch) != mHide1 || mEpoch1 != Volatile.Read(ref requestEpoch),
            getActiveRatingFilter: () => WallpaperRatingFilter.Everyone,
            hasUserApiKey: true,
            CancellationToken.None,
            CancellationToken.None);

        check(!m1.IsStale && m1.MultiAliasPage is not null && m1.RatingFilteredItems?.Count == 2,
            "Multi-alias page 1 merges distinct items across parallel alias queries");

        int mEpoch2 = Interlocked.Increment(ref requestEpoch);
        var p2Query = WorkshopBrowseSessionHelper.ApplySavedApiKeyCursor(
            new WorkshopSearchQuery { SearchText = "芙莉莲", Page = 2 },
            "SECRET_API_KEY_DO_NOT_LEAK",
            cursorByPage);
        var m2 = await WorkshopBrowseSessionHelper.ExecuteBrowsePageAsync(
            mock,
            p2Query,
            aliases,
            GetCoord,
            aliasHistory,
            cursorByPage,
            isStale: () => Volatile.Read(ref hideEpoch) != mHide1 || mEpoch2 != Volatile.Read(ref requestEpoch),
            getActiveRatingFilter: () => WallpaperRatingFilter.Everyone,
            hasUserApiKey: true,
            CancellationToken.None,
            CancellationToken.None);

        check(!m2.IsStale
            && m2.RatingFilteredItems?.Count == 2
            && seenCursorsByTerm["Frieren"].Count == 2
            && seenCursorsByTerm["Frieren"][1] == "cur-Frieren-p2"
            && seenCursorsByTerm["芙莉莲"][1] == "cur-芙莉莲-p2",
            "Multi-alias page 2 forwards per-alias NextCursor from WorkshopAliasPageHistory");

        string sig = WorkshopBrowseSessionHelper.BuildQuerySignature(p2Query, autoAliases: true);
        string sigChanged = WorkshopBrowseSessionHelper.BuildQuerySignature(p2Query with { SearchText = "Fern" }, autoAliases: true);
        check(!sig.Contains("SECRET_API_KEY_DO_NOT_LEAK", StringComparison.Ordinal) && sig != sigChanged,
            "BuildQuerySignature distinguishes queries and never embeds UserApiKey");

        // 3b. Stale alias-epoch mid-flight (typing in SearchInput during 280ms debounce while requestEpoch/CTS unchanged):
        //     ExecuteMultiAliasPageAsync returns null and ExecuteBrowsePageAsync MUST report IsStale=true (never wipe grid to empty).
        var staleAliasTcs = new TaskCompletionSource<WorkshopBrowsePage>(TaskCreationOptions.RunContinuationsAsynchronously);
        mock.OnBrowse = (_, _) => staleAliasTcs.Task;
        int aliasEpoch = 1;
        var staleHistory = new WorkshopAliasPageHistory();
        var staleCoord = new WorkshopMultiAliasSearchCoordinator(mock, () => false, () => false);
        int capturedAliasEpoch = aliasEpoch;
        var staleMultiTask = WorkshopBrowseSessionHelper.ExecuteBrowsePageAsync(
            mock,
            new WorkshopSearchQuery { SearchText = "芙莉莲", Page = 1 },
            aliases,
            () => staleCoord,
            staleHistory,
            cursorByPage,
            isStale: () => false, // simulates unchanged _requestEpoch & uncanceled _searchCts during debounce window
            getActiveRatingFilter: () => WallpaperRatingFilter.Everyone,
            hasUserApiKey: false,
            CancellationToken.None,
            CancellationToken.None,
            executeMultiAliasAsync: (q, terms, token) => WorkshopBrowseSessionHelper.ExecuteMultiAliasPageAsync(
                staleCoord, staleHistory, q, terms, isStale: () => capturedAliasEpoch != aliasEpoch, token));

        // User types a new character -> _aliasRequestEpoch increments before debounce fires
        aliasEpoch++;
        staleAliasTcs.SetResult(new WorkshopBrowsePage(
            [MakeItem(777, "STALE-MULTI", WallpaperContentRating.Everyone)],
            TotalMatching: 1,
            Page: 1,
            PageSize: 30,
            NextCursor: "stale-cur-p2",
            BackendSource: WorkshopSearchBackend.HttpSsr));
        var staleMultiOutcome = await staleMultiTask;
        check(staleMultiOutcome.IsStale
            && staleMultiOutcome.Page is null
            && staleMultiOutcome.MultiAliasPage is null
            && staleMultiOutcome.RatingFilteredItems is null
            && staleHistory.CursorsFor(2) is null,
            "Stale alias-epoch completion via executeMultiAliasAsync returns IsStale=true without wiping results or mutating aliasHistory");

        // 4. AuthorPublished & CollectionChildren mode dispatch through ExecuteBrowsePageAsync.
        mock.OnAuthor = (authorId, q, _) => Task.FromResult(MakePage([MakeItem(500 + q.NormalizedPage, $"Author {authorId}", WallpaperContentRating.Everyone)], 10, q.NormalizedPage));
        mock.OnCollectionChildren = (colId, page, _, _) => Task.FromResult(MakePage([MakeItem(900 + page, $"Col {colId}", WallpaperContentRating.Everyone)], 10, page));
        var authorOutcome = await WorkshopBrowseSessionHelper.ExecuteBrowsePageAsync(
            mock,
            new WorkshopSearchQuery { Mode = WorkshopBrowseMode.AuthorPublished, AuthorSteamId = 76561198000000001UL, Page = 2 },
            null, GetCoord, aliasHistory, cursorByPage, () => false, () => WallpaperRatingFilter.Everyone, false, CancellationToken.None, CancellationToken.None);
        var colOutcome = await WorkshopBrowseSessionHelper.ExecuteBrowsePageAsync(
            mock,
            new WorkshopSearchQuery { Mode = WorkshopBrowseMode.CollectionChildren, CollectionId = 3333333333UL, Page = 1 },
            null, GetCoord, aliasHistory, cursorByPage, () => false, () => WallpaperRatingFilter.Everyone, false, CancellationToken.None, CancellationToken.None);
        check(!authorOutcome.IsStale && authorOutcome.RatingFilteredItems?.Single().Id == 502
            && !colOutcome.IsStale && colOutcome.RatingFilteredItems?.Single().Id == 901,
            "ExecuteBrowsePageAsync routes AuthorPublished and CollectionChildren modes cleanly");
    }

    private static void TestDefaultEveryoneImmediateRatingRevocationAndClientFilters(Action<bool, string> check)
    {
        check(WorkshopBrowseSessionHelper.NormalizeRatingFilter(WallpaperRatingFilter.None) == WallpaperRatingFilter.Everyone,
            "Cold-start live session normalizes None rating strictly to Everyone (G-only)");

        var rawItems = new List<WorkshopBrowseItem>
        {
            MakeItem(1, "G-safe", WallpaperContentRating.Everyone, bytes: 10),
            MakeItem(2, "PG13-item", WallpaperContentRating.Questionable, bytes: 20),
            MakeItem(3, "R18-item", WallpaperContentRating.Mature, bytes: 30),
            MakeItem(4, "Unknown-item", WallpaperContentRating.Unknown, bytes: 40)
        };
        var selected = rawItems.ToDictionary(static i => i.Id);
        var activeDetail = rawItems[2]; // R18 detail open

        // Uncheck R18 + Unknown: immediate in-memory purge, zero network query (Widened == false), closes R18 detail.
        var rev1 = WorkshopBrowseSessionHelper.ApplyRatingRevocation(
            WallpaperRatingFilter.All,
            WallpaperRatingFilter.Everyone | WallpaperRatingFilter.Questionable,
            rawItems,
            selected,
            activeDetail);
        check(!rev1.Widened
            && rev1.EffectiveFilter == (WallpaperRatingFilter.Everyone | WallpaperRatingFilter.Questionable)
            && rev1.RemovedIds.Order().SequenceEqual([3UL, 4UL])
            && rev1.ShouldCloseDetail
            && rawItems.Select(static i => i.Id).SequenceEqual([1UL, 2UL])
            && selected.Keys.Order().SequenceEqual([1UL, 2UL]),
            "Unchecking ratings immediately purges disallowed items, selections, and closes disallowed detail without widening");

        // Reset to Everyone-only: purges PG-13 without closing G-safe detail.
        var rev2 = WorkshopBrowseSessionHelper.ApplyRatingRevocation(
            rev1.EffectiveFilter,
            WallpaperRatingFilter.Everyone,
            rawItems,
            selected,
            rawItems[0]);
        check(!rev2.Widened
            && rev2.RemovedIds.SequenceEqual([2UL])
            && !rev2.ShouldCloseDetail
            && rawItems.Select(static i => i.Id).SequenceEqual([1UL])
            && selected.Keys.SequenceEqual([1UL]),
            "Reset to Everyone-only purges remaining Questionable item while keeping Everyone detail open");

        // Widening back flags Widened == true so live window re-queries.
        var widen = WorkshopBrowseSessionHelper.ApplyRatingRevocation(
            WallpaperRatingFilter.Everyone,
            WallpaperRatingFilter.All,
            rawItems,
            selected,
            rawItems[0]);
        check(widen.Widened && widen.RemovedIds.Length == 0,
            "Widening rating filter flags Widened=true to trigger network refresh");

        // Client-side visible filtering: rating + hideLocallyInstalled + file size cap.
        var localSet = new HashSet<ulong> { 10 };
        var filterInput = new List<WorkshopBrowseItem>
        {
            MakeItem(10, "LocalInstalled", WallpaperContentRating.Everyone, bytes: 50),
            MakeItem(11, "SteamInstalled", WallpaperContentRating.Everyone, bytes: 50),
            MakeItem(12, "TooBig", WallpaperContentRating.Everyone, bytes: 500),
            MakeItem(13, "Eligible", WallpaperContentRating.Everyone, bytes: 80),
            MakeItem(14, "MatureHidden", WallpaperContentRating.Mature, bytes: 80)
        };
        filterInput[1] = WorkshopBrowseItem.FromRemoteItem(filterInput[1].Item with { IsInstalledOnSteam = true });

        var visible = WorkshopBrowseSessionHelper.FilterVisibleItems(
            filterInput,
            WallpaperRatingFilter.Everyone,
            hideLocallyInstalled: true,
            isLocallyInstalled: id => localSet.Contains(id),
            sizeFilter: new WorkshopFileSizeFilter(MaxBytes: 100));
        check(visible.Select(static i => i.Id).SequenceEqual([13UL]),
            "FilterVisibleItems enforces active rating, HideLocallyInstalled (local + Steam), and file size cap");
    }

    private static void TestBreadcrumbsBackForwardScrollAndStricterRatingRestore(Action<bool, string> check)
    {
        var history = new WorkshopBrowseHistoryStack();
        var exploreQuery = new WorkshopSearchQuery
        {
            SearchText = "cyber",
            Page = 2,
            RatingFilter = WallpaperRatingFilter.All
        };
        var authorQuery = new WorkshopSearchQuery
        {
            Mode = WorkshopBrowseMode.AuthorPublished,
            AuthorSteamId = 76561198000000001UL,
            RatingFilter = WallpaperRatingFilter.Everyone | WallpaperRatingFilter.Questionable
        };
        var collectionQuery = new WorkshopSearchQuery
        {
            Mode = WorkshopBrowseMode.CollectionChildren,
            CollectionId = 3333333333UL,
            RatingFilter = WallpaperRatingFilter.Everyone
        };

        history.Push("cyber", exploreQuery, null, currentScrollOffset: 0);
        history.Push("作者：Alice", authorQuery, "Alice", currentScrollOffset: 420.5);
        history.Push("合集：Best 4K", collectionQuery, "Best 4K", currentScrollOffset: 180.0);

        check(history.Count == 3 && history.CanGoBack && !history.CanGoForward
            && history.Entries[1].ContextName == "Alice" && history.Entries[2].ContextName == "Best 4K"
            && history.FindPreviousRootIndex() == 0,
            "History stack records Explore -> AuthorPublished -> CollectionChildren and locates previous root");

        check(history.TryNavigate(-1, currentScrollOffset: 90.0, out var back1)
            && back1.Mode == WorkshopBrowseMode.AuthorPublished
            && Math.Abs(back1.ScrollOffset - 180.0) < 0.01
            && history.CanGoBack && history.CanGoForward,
            "Back navigation restores AuthorPublished and its saved scroll offset");

        check(history.TryNavigate(-1, currentScrollOffset: 180.0, out var back2)
            && back2.Mode == WorkshopBrowseMode.Items
            && back2.Query.SearchText == "cyber"
            && back2.Query.Page == 2
            && Math.Abs(back2.ScrollOffset - 420.5) < 0.01,
            "Back navigation to Explore preserves search text, page number, and scroll offset");

        // Restoring an All-rated history entry while current session was narrowed to Everyone must stay Everyone!
        var clamped = WorkshopBrowseSessionHelper.ClampRestoredRating(
            current: WallpaperRatingFilter.Everyone,
            restored: back2.Query.RatingFilter,
            preserveStricterRating: true);
        check(clamped == WallpaperRatingFilter.Everyone,
            "History restore with preserveStricterRating never widens a narrowed Everyone-only session");

        check(history.TryNavigate(1, currentScrollOffset: 420.5, out var fwd)
            && fwd.Mode == WorkshopBrowseMode.AuthorPublished
            && fwd.Query.AuthorSteamId == 76561198000000001UL,
            "Forward navigation returns to AuthorPublished");

        // Same-context update replaces in-place; pushing past 24 caps cleanly at MaxEntries.
        history.Push("作者：Alice", authorQuery with { Page = 3 }, "Alice", currentScrollOffset: 50.0);
        check(history.Current?.Query.Page == 3 && history.Count == 3,
            "Same-context Push updates current entry in place without duplicating crumbs");

        for (int i = 0; i < 30; i++)
            history.Push($"q{i}", new WorkshopSearchQuery { SearchText = $"q{i}" }, null, 0);
        check(history.Count == WorkshopBrowseHistoryStack.MaxEntries && history.Current?.Query.SearchText == "q29",
            "History stack enforces 24-entry bound cleanly");
    }

    private static void TestOneBoxPasteParsing(Action<bool, string> check)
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

        var (terms, excluded) = WorkshopBrowseSessionHelper.ParseSearchAndExcludedTerms("anime rain -horror");
        var (unionTerms, unionExcluded) = WorkshopBrowseSessionHelper.ParseSearchAndExcludedTerms("frieren -4k | fern -nsfw");
        check(terms == "anime rain"
            && excluded.SequenceEqual(["horror"])
            && unionTerms == "frieren -4k | fern -nsfw"
            && unionExcluded.Length == 0,
            "Live ParseSearchAndExcludedTerms delegates exclusions to WorkshopInputParser while preserving union branches");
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

    private static async Task TestLiveDownloadQueueDedupBatchingPollingRetryAndDiskBudget(Action<bool, string> check)
    {
        var now = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        var entries = new List<WorkshopQueueEntry>();
        var index = new Dictionary<ulong, WorkshopQueueEntry>();
        static WorkshopQueueEntry CreateEntry(ulong id, string title, long bytes) =>
            new() { Id = id, Title = title, EstimatedBytes = bytes };

        // 1. Disk budget check reports count, total bytes, unknown sizes, and insufficient free space.
        var bigSelection = Enumerable.Range(1, 12)
            .Select(i => MakeItem((ulong)i, $"Item {i}", WallpaperContentRating.Everyone, bytes: 10L * 1024 * 1024))
            .Append(MakeItem(99, "UnknownSize", WallpaperContentRating.Everyone, bytes: 0))
            .ToArray();
        var budget = WorkshopBrowserQueueLogic.ComputeDiskBudget(
            bigSelection, WallpaperRatingFilter.Everyone, freeBytes: 100L * 1024 * 1024);
        check(budget.SelectedCount == 13
            && budget.TotalBytes == 120L * 1024 * 1024
            && budget.HasUnknownSize
            && budget.ExceedsFreeSpace
            && budget.UsageRatio > 1.0,
            "Live queue ComputeDiskBudget reports total bytes, unknown sizes, and low-space warning accurately");

        // 2. Idempotent dedup + ignore ID 0.
        var batch18 = Enumerable.Range(1, 18)
            .Select(i => MakeItem((ulong)i, $"Item {i}", WallpaperContentRating.Everyone, bytes: 1024))
            .Concat([
                MakeItem(0, "ZeroId", WallpaperContentRating.Everyone, bytes: 1024),
                MakeItem(1, "Dup1", WallpaperContentRating.Everyone, bytes: 1024),
                MakeItem(2, "Dup2", WallpaperContentRating.Everyone, bytes: 1024)
            ])
            .ToArray();
        int added = WorkshopBrowserQueueLogic.Enqueue(entries, index, batch18, CreateEntry, out string? firstTitle);
        check(added == 18 && entries.Count == 18 && index.Count == 18 && firstTitle == "Item 1",
            "Live queue deduplicates WorkshopIds idempotently and skips ID 0");

        // 3. MoveUp reorders queued item forward.
        check(WorkshopBrowserQueueLogic.MoveUp(entries, index[3]) && entries[1].Id == 3,
            "Live queue MoveUp swaps queued item ahead of predecessor");

        // 4. Chunked submission splits 18 items strictly into chunks <= 8: [8, 8, 2].
        var mock = new MockBrowserGateway();
        var chunkSizesSeen = new List<int>();
        mock.OnSubscribeChunked = (ids, expand, trigger, chunkSize, _, _) =>
        {
            chunkSizesSeen.Add(ids.Count);
            check(expand && trigger && chunkSize <= 8 && ids.Count <= 8,
                "Live queue submits strictly <= 8 items per chunk with expandCollections & triggerDownload");
            return Task.FromResult(new WorkshopSubscribeResult(
                Succeeded: ids.ToHashSet(),
                AlreadySubscribed: new HashSet<ulong>(),
                DownloadTriggered: ids.ToHashSet(),
                Unconfirmed: new HashSet<ulong>(),
                NotAttempted: new HashSet<ulong>()));
        };

        while (true)
        {
            var batch = WorkshopBrowserQueueLogic.TakeNextSubmissionBatch(
                entries, LiveWorkshopBrowserGateway.DefaultSubscribeChunkSize, now);
            if (batch.Length == 0) break;
            var res = await mock.SubscribeChunkedAsync(
                batch, expandCollections: true, triggerDownload: true,
                chunkSize: LiveWorkshopBrowserGateway.DefaultSubscribeChunkSize, progress: null, CancellationToken.None);
            bool hasActive = WorkshopBrowserQueueLogic.ApplySubscribeResult(
                entries, index, batch.ToHashSet(), res, now, CreateEntry);
            check(hasActive, "Live queue marks submitted batch Pending for active download polling");
        }
        check(chunkSizesSeen.SequenceEqual([8, 8, 2]),
            $"Live queue splits 18 items into chunks of [8, 8, 2] (got: {string.Join(",", chunkSizesSeen)})");
        check(!WorkshopBrowserQueueLogic.ShouldClearEntriesOnHide(entries),
            "Live queue retains active downloading/pending entries across HideForReuse");

        // 5. Polling transitions: Pending -> Downloading (with progress & stall guard) -> Installed (AnyCompleted=true).
        var pollIds = WorkshopBrowserQueueLogic.GetTrackablePollIds(entries);
        check(pollIds.Length == 18, "GetTrackablePollIds tracks all 18 Pending entries");

        IReadOnlyDictionary<ulong, WorkshopDownloadStatus> statusSource = new Dictionary<ulong, WorkshopDownloadStatus>
        {
            [1] = new(1, true, false, true, false, 512, 1024, null),
            [2] = new(2, true, false, false, true, 0, 0, null)
        };
        mock.OnGetStatuses = (_, _) => Task.FromResult(statusSource);
        var downloadingStatuses = await mock.GetDownloadStatusesAsync(pollIds, CancellationToken.None);
        var poll1 = WorkshopBrowserQueueLogic.ApplyPollStatuses(entries, downloadingStatuses, now.AddSeconds(10));
        check(!poll1.AnyCompleted && poll1.StalledCount == 0
            && index[1].State == WorkshopQueueEntryState.Downloading
            && Math.Abs(index[1].ProgressPercent - 50.0) < 0.01
            && index[2].State == WorkshopQueueEntryState.Pending,
            "Poll updates Downloading progress percent and Pending state");

        // Advance 50s with no progress on Pending item 2 -> stalled; advance 65s on Downloading item 1 -> stalled.
        var pollStalled = WorkshopBrowserQueueLogic.ApplyPollStatuses(entries, downloadingStatuses, now.AddSeconds(75));
        check(pollStalled.StalledCount == 2
            && index[1].IsStalled && index[1].ErrorCode == WorkshopErrorCodes.SteamDownloadStalled
            && index[2].IsStalled,
            "Poll flags Pending (>=45s) and stalled Downloading (>=60s) entries with WA-STM-STALL");

        // Byte progress clears stall immediately; Installed flips AnyCompleted=true to trigger library refresh debounce.
        var completeStatuses = new Dictionary<ulong, WorkshopDownloadStatus>
        {
            [1] = new(1, true, true, false, false, 1024, 1024, "D:\\ws\\1"),
            [2] = new(2, true, false, true, false, 256, 1024, null)
        };
        var pollDone = WorkshopBrowserQueueLogic.ApplyPollStatuses(entries, completeStatuses, now.AddSeconds(76));
        check(pollDone.AnyCompleted && pollDone.StalledCount == 0
            && index[1].State == WorkshopQueueEntryState.Installed
            && !index[2].IsStalled && index[2].State == WorkshopQueueEntryState.Downloading,
            "Poll clears stall on byte progress and signals AnyCompleted when item finishes installing");

        // 6. Poll failure policy: transient errors stop after 3 consecutive failures; fatal stops immediately.
        int failures = 0;
        var transientDiag = WorkshopDiagnostics.Classify(new TimeoutException("poll timeout"));
        check(!WorkshopBrowserQueueLogic.ApplyPollFailure(entries, transientDiag, ref failures)
            && !WorkshopBrowserQueueLogic.ApplyPollFailure(entries, transientDiag, ref failures)
            && WorkshopBrowserQueueLogic.ApplyPollFailure(entries, transientDiag, ref failures)
            && failures == 3 && index[2].IsStalled,
            "ApplyPollFailure stops polling on 3rd consecutive transient failure");

        int fatalFailures = 0;
        var fatalDiag = WorkshopDiagnostics.SteamNotRunning();
        check(WorkshopBrowserQueueLogic.ApplyPollFailure(entries, fatalDiag, ref fatalFailures) && fatalFailures == 1,
            "ApplyPollFailure stops immediately on fatal SteamNotRunning error");

        // 7. Unconfirmed submission marks Failed; RetrySingle & RetryFailedAndStalled restore Queued; ClearInstalled removes done.
        WorkshopBrowserQueueLogic.Enqueue(entries, index, [MakeItem(999, "Flaky", WallpaperContentRating.Everyone, 1024)], CreateEntry, out _);
        var flakyBatch = WorkshopBrowserQueueLogic.TakeNextSubmissionBatch(entries, 8, now);
        WorkshopBrowserQueueLogic.ApplySubscribeResult(
            entries,
            index,
            flakyBatch.ToHashSet(),
            new WorkshopSubscribeResult(new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong>(), new HashSet<ulong> { 999UL }, new HashSet<ulong>()),
            now,
            CreateEntry);
        check(index[999].State == WorkshopQueueEntryState.Failed && index[999].ErrorCode == WorkshopErrorCodes.SteamInitFailed,
            "Unconfirmed submission marks live queue entry Failed with WA-STM-002");

        check(WorkshopBrowserQueueLogic.RetrySingle(index[999], now.AddSeconds(80))
            && index[999].State == WorkshopQueueEntryState.Queued
            && index[999].ErrorCode is null,
            "RetrySingle returns Failed entry to Queued with cleared error");

        int cleared = WorkshopBrowserQueueLogic.ClearInstalled(entries, index);
        check(cleared == 1 && !index.ContainsKey(1),
            "ClearInstalled removes completed entries from both list and lookup index");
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
        // 1. Revoking rating mid-flight filters out disallowed Mature items even if a broader page returns late.
        var mock = new MockBrowserGateway();
        var pendingBroad = new TaskCompletionSource<WorkshopBrowsePage>(TaskCreationOptions.RunContinuationsAsynchronously);
        mock.OnBrowse = (q, _) => q.RatingFilter == WallpaperRatingFilter.All
            ? pendingBroad.Task
            : Task.FromResult(MakePage([MakeItem(1, "G-safe", WallpaperContentRating.Everyone)], 1, 1));

        var activeRating = WallpaperRatingFilter.All;
        var aliasHistory = new WorkshopAliasPageHistory();
        var cursors = new Dictionary<uint, string>();
        var inflightTask = WorkshopBrowseSessionHelper.ExecuteBrowsePageAsync(
            mock,
            new WorkshopSearchQuery { SearchText = "broad", RatingFilter = WallpaperRatingFilter.All },
            activeMultiAliasTerms: null,
            () => new WorkshopMultiAliasSearchCoordinator(mock),
            aliasHistory,
            cursors,
            isStale: () => false,
            getActiveRatingFilter: () => activeRating,
            hasUserApiKey: false,
            CancellationToken.None,
            CancellationToken.None);

        activeRating = WallpaperRatingFilter.Everyone;
        pendingBroad.SetResult(MakePage([MakeItem(99, "R18-late", WallpaperContentRating.Mature)], 1, 1));
        var outcome = await inflightTask;
        check(!outcome.IsStale && outcome.RatingFilteredItems is { Count: 0 },
            "Rating revocation mid-flight blocks late broader Mature items from entering visible results");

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

        // 2. ExpandCollections live queue handling: collection container completes cleanly and child items track as Pending -> Downloading.
        var mock = new MockBrowserGateway
        {
            OnSubscribeChunked = (_, expand, _, _, _, _) =>
            {
                check(expand, "Live queue forwards expandCollections=true");
                return Task.FromResult(new WorkshopSubscribeResult(
                    Succeeded: new HashSet<ulong> { 5001, 5002 },
                    AlreadySubscribed: new HashSet<ulong>(),
                    DownloadTriggered: new HashSet<ulong> { 5001, 5002 },
                    Unconfirmed: new HashSet<ulong>(),
                    NotAttempted: new HashSet<ulong>(),
                    ExpandedCollections: 1));
            }
        };
        var entries = new List<WorkshopQueueEntry>();
        var idIndex = new Dictionary<ulong, WorkshopQueueEntry>();
        static WorkshopQueueEntry MakeQueueEntry(ulong id, string title, long bytes) =>
            new() { Id = id, Title = title, EstimatedBytes = bytes };

        var now = DateTimeOffset.UtcNow;
        WorkshopBrowserQueueLogic.Enqueue(entries, idIndex, [MakeItem(9000, "Collection", WallpaperContentRating.Everyone, 0)], MakeQueueEntry, out _);
        var batch = WorkshopBrowserQueueLogic.TakeNextSubmissionBatch(entries, 8, now);
        var subRes = await mock.SubscribeChunkedAsync(batch, expandCollections: true, triggerDownload: true, chunkSize: 8, progress: null, CancellationToken.None);
        bool hasActive = WorkshopBrowserQueueLogic.ApplySubscribeResult(entries, idIndex, batch.ToHashSet(), subRes, now, MakeQueueEntry);
        check(hasActive
            && idIndex[9000].State == WorkshopQueueEntryState.Installed
            && idIndex[5001].State == WorkshopQueueEntryState.Pending
            && idIndex[5002].State == WorkshopQueueEntryState.Pending,
            "Expanded collection container completes cleanly without false failure while children track as Pending for polling");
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

    private sealed class TrackedResource(int tag)
    {
        public int Tag { get; } = tag;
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
}
