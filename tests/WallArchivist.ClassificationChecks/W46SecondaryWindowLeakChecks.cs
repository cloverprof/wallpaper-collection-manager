using System.Reflection;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class W46SecondaryWindowLeakChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckSharedHttpClientReuse(check);
        CheckPreviewCacheClearCancelsInFlightLoad(check);
        CheckSecondaryWindowReuseAndCleanupGuards(check);
        Console.WriteLine("W46/W48B secondary-window singleton reuse, HttpClient sharing & cleanup checks passed.");
    }

    private sealed class DummyPreviewResource : IDisposable
    {
        public int DisposedCount;
        public void Dispose() => Interlocked.Increment(ref DisposedCount);
    }

    private static void CheckPreviewCacheClearCancelsInFlightLoad(Action<bool, string> check)
    {
        using var cache = new WorkshopPreviewCache<DummyPreviewResource>();
        var loaderStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loaderObservedCancel = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var inflightTask = cache.GetOrLoadAsync(
            99001,
            async token =>
            {
                loaderStarted.TrySetResult(true);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), token);
                    return new WorkshopPreviewLoadResult<DummyPreviewResource>(new DummyPreviewResource(), 1024, false);
                }
                catch (OperationCanceledException)
                {
                    loaderObservedCancel.TrySetResult(true);
                    throw;
                }
            },
            CancellationToken.None);

        check(loaderStarted.Task.Wait(TimeSpan.FromSeconds(2)),
            "W48B PreviewCache: In-flight loader entered before Clear()");

        cache.Clear();

        check(loaderObservedCancel.Task.Wait(TimeSpan.FromSeconds(2)),
            "W48B PreviewCache: Clear() immediately cancels in-flight loader CancellationToken via resettable _cycleCts");
        var clearedResult = inflightTask.GetAwaiter().GetResult();
        check(clearedResult is null,
            "W48B PreviewCache: Cancelled in-flight GetOrLoadAsync resolves cleanly to null");

        // Verify cache remains usable for subsequent cycles after Clear()
        var fresh = new DummyPreviewResource();
        var afterClear = cache.GetOrLoadAsync(
            99002,
            token =>
            {
                check(!token.IsCancellationRequested, "W48B PreviewCache: Post-Clear() cycle token is fresh and uncancelled");
                return Task.FromResult<WorkshopPreviewLoadResult<DummyPreviewResource>?>(new(fresh, 1024, false));
            },
            CancellationToken.None).GetAwaiter().GetResult();
        check(ReferenceEquals(afterClear, fresh),
            "W48B PreviewCache: Subsequent GetOrLoadAsync after Clear() loads and caches normally");
    }

    private static void CheckSharedHttpClientReuse(Action<bool, string> check)
    {
        var primaryField = typeof(WorkshopPreviewStreamDownloader)
            .GetField("_primaryClient", BindingFlags.Instance | BindingFlags.NonPublic);
        var fallbackField = typeof(WorkshopPreviewStreamDownloader)
            .GetField("_fallbackClient", BindingFlags.Instance | BindingFlags.NonPublic);
        var ownsField = typeof(WorkshopPreviewStreamDownloader)
            .GetField("_ownsClients", BindingFlags.Instance | BindingFlags.NonPublic);

        check(primaryField is not null && fallbackField is not null && ownsField is not null,
            "W46 HttpClient: Located downloader client fields for singleton reuse verification");
        if (primaryField is null || fallbackField is null || ownsField is null) return;

        object? firstPrimary;
        object? firstFallback;
        bool firstOwns;
        using (var d1 = new WorkshopPreviewStreamDownloader())
        {
            firstPrimary = primaryField.GetValue(d1);
            firstFallback = fallbackField.GetValue(d1);
            firstOwns = (bool)ownsField.GetValue(d1)!;
        }

        object? secondPrimary;
        object? secondFallback;
        using (var d2 = new WorkshopPreviewStreamDownloader())
        {
            secondPrimary = primaryField.GetValue(d2);
            secondFallback = fallbackField.GetValue(d2);
        }

        check(!firstOwns
            && firstPrimary is not null
            && ReferenceEquals(firstPrimary, secondPrimary)
            && firstFallback is not null
            && ReferenceEquals(firstFallback, secondFallback),
            "W46 HttpClient: WorkshopPreviewStreamDownloader reuses shared static Lazy<HttpClient> instances across open/close cycles without disposing them");
    }

    private static void CheckSecondaryWindowReuseAndCleanupGuards(Action<bool, string> check)
    {
        string? repoRoot = FindRepoRoot();
        check(repoRoot is not null, "W46: Located repository root for secondary-window leak guards");
        if (repoRoot is null) return;

        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");
        string downloaderCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "WorkshopPreviewStreamDownloader.cs"));
        check(downloaderCs.Contains("static readonly Lazy<HttpClient> SharedProxyClient", StringComparison.Ordinal)
            && downloaderCs.Contains("static readonly Lazy<HttpClient> SharedDirectClient", StringComparison.Ordinal),
            "W46 Downloader: Declares process-wide static readonly Lazy<HttpClient> proxy & direct pools");

        string wsXamlCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.xaml.cs"));
        string wsCardsCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Cards.cs"));
        string wsCoverLoaderPath = Path.Combine(viewsDir, "WorkshopBrowserWindow.CoverLoader.cs");
        string wsCoverLoaderCs = File.Exists(wsCoverLoaderPath) ? File.ReadAllText(wsCoverLoaderPath) : "";
        string wsCardsCombined = wsCardsCs + "\n" + wsCoverLoaderCs;
        string wsCardModelsCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.CardModels.cs"));
        string wsQueueCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Queue.cs"));
        string wsNavCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Navigation.cs"));
        string wsDiagCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Diagnostics.cs"));
        string wsMainCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.WorkshopSubscribe.cs"));

        check(wsCardsCombined.Contains("decodedFrameBytes * 6L", StringComparison.Ordinal)
            && wsCardsCs.Contains("holder.DisposeHoverGifTimer();", StringComparison.Ordinal)
            && wsCardModelsCs.Contains("public void DisposeHoverGifTimer()", StringComparison.Ordinal)
            && wsQueueCs.Contains("_queuePollTimer.Tick -= OnQueuePollTimerTick;", StringComparison.Ordinal)
            && wsQueueCs.Contains("_refreshDebounceTimer.Tick -= OnRefreshDebounceTimerTick;", StringComparison.Ordinal)
            && wsNavCs.Contains("_searchDebounceTimer.Tick -= OnSearchDebounceTimerTick;", StringComparison.Ordinal)
            && wsDiagCs.Contains("_rateLimitTimer.Tick -= OnRateLimitTimerTick;", StringComparison.Ordinal),
            "W46 Workshop: Fixes GIF native memory budget and unsubscribes all 4 window timers + per-card HoverGifTimer");

        check(wsXamlCs.Contains("private void HideForReuse()", StringComparison.Ordinal)
            && wsXamlCs.Contains("internal void ForceClose()", StringComparison.Ordinal)
            && wsXamlCs.Contains("_rawPageItems.Clear();", StringComparison.Ordinal)
            && wsXamlCs.Contains("_selectedItems.Clear();", StringComparison.Ordinal)
            && wsXamlCs.Contains("_history.Clear();", StringComparison.Ordinal)
            && wsXamlCs.Contains("_cursorByPage.Clear();", StringComparison.Ordinal)
            && wsXamlCs.Contains("_detailTagButtons.Clear();", StringComparison.Ordinal)
            && wsQueueCs.Contains("entry.StaticThumbnail = null;", StringComparison.Ordinal)
            && wsMainCs.Contains("win.ForceClose();", StringComparison.Ordinal)
            && wsMainCs.Contains("existing.ShowAndRefresh(", StringComparison.Ordinal),
            "W46 Workshop: Uses HideForReuse singleton lifecycle, clears all collections/thumbnails, and ForceCloses on app shutdown");

        string statsCs = File.ReadAllText(Path.Combine(viewsDir, "UsageStatsWindow.cs"));
        string statsMainCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.StatsAndVault.cs"));
        check(statsCs.Contains("private void HideForReuse()", StringComparison.Ordinal)
            && statsCs.Contains("internal void ForceClose()", StringComparison.Ordinal)
            && statsCs.Contains("if (!_allowRealClose)", StringComparison.Ordinal)
            && statsMainCs.Contains("window.ForceClose();", StringComparison.Ordinal),
            "W46 UsageStats: Uses HideForReuse singleton lifecycle, detaches live-glass/caches on hide, and ForceCloses on shutdown");

        string deckCs = File.ReadAllText(Path.Combine(viewsDir, "RandomPickDeckWindow.xaml.cs"));
        string deckMainCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.RandomDeck.cs"));
        check(deckCs.Contains("private void HideForReuse()", StringComparison.Ordinal)
            && deckCs.Contains("internal void ForceClose()", StringComparison.Ordinal)
            && deckCs.Contains("if (!_allowRealClose)", StringComparison.Ordinal)
            && deckCs.Contains("Closed -= Window_Closed;", StringComparison.Ordinal)
            && deckMainCs.Contains("win.ForceClose();", StringComparison.Ordinal)
            && deckMainCs.Contains("existing.ShowAndRefresh(", StringComparison.Ordinal),
            "W46 RandomDeck: Uses HideForReuse singleton lifecycle, unsubscribes Window_Closed, and ForceCloses on shutdown");

        string biliCellCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.CandidateCell.cs"));
        string biliWinCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.xaml.cs"));
        string biliMainCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.BilibiliHarvest.cs"));
        string previewCacheCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "WorkshopPreviewCache.cs"));
        string authorResolverCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "WorkshopAuthorResolver.cs"));

        check(biliCellCs.Contains("MetaShadowHelper.Dispose();", StringComparison.Ordinal)
            && biliWinCs.Contains("card.Dispose();", StringComparison.Ordinal)
            && biliWinCs.Contains("private void HideForReuse()", StringComparison.Ordinal)
            && biliWinCs.Contains("internal void ForceClose()", StringComparison.Ordinal)
            && biliWinCs.Contains("ClearDecodedImagesForHide();", StringComparison.Ordinal)
            && biliMainCs.Contains("win.ForceClose();", StringComparison.Ordinal)
            && biliMainCs.Contains("existing.ShowAndRefresh();", StringComparison.Ordinal),
            "W46/W48B Bilibili: CandidateCardView disposes MetaShadowHelper and window uses HideForReuse + ForceClose");

        int clearHideIdx = wsCardsCs.IndexOf("private void ClearCardsForHide()", StringComparison.Ordinal);
        int disposeCardsIdx = wsCardsCs.IndexOf("private void DisposeCardsAndPreviewCache()", StringComparison.Ordinal);
        string clearHideBody = clearHideIdx >= 0 && disposeCardsIdx > clearHideIdx
            ? wsCardsCs[clearHideIdx..disposeCardsIdx]
            : "";
        check(previewCacheCs.Contains("private CancellationTokenSource _cycleCts", StringComparison.Ordinal)
            && authorResolverCs.Contains("public void CancelPending()", StringComparison.Ordinal)
            && wsXamlCs.Contains("_authorResolver?.CancelPending();", StringComparison.Ordinal)
            && wsXamlCs.Contains("Interlocked.Increment(ref _hideEpoch);", StringComparison.Ordinal)
            && wsCardsCombined.Contains("_motionMode == WorkshopPreviewMotionMode.All", StringComparison.Ordinal)
            && wsCardsCombined.Contains("LoadHoverGifOnDemandAsync", StringComparison.Ordinal)
            && clearHideBody.Length > 0
            && !clearHideBody.Contains("_cardFactory?.Clear()", StringComparison.Ordinal)
            && !clearHideBody.Contains("CardsRepeater.ItemsSource = null", StringComparison.Ordinal),
            "W48B Workshop: Preserves _cardFactory pool across HideForReuse, enforces HoverOnly static-first lazy GIFs, and cancels pending author/preview work");

        // W6 Soak Leak Guards: HdExport singleton reuse, bounded video decode cancellation,
        // MemoryTrimHelper blocking compaction + settle trim, and Bilibili/UsageStats/StudioV2/TagOrganizer hygiene.
        string hdExportWinCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperHdExportWindow.xaml.cs"));
        string hdExportUnpackCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperHdExportWindow.Unpack.cs"));
        string hdExportMainCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.HdExport.cs"));
        string hdExporterCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "WallpaperHdExporter.cs"));
        string memTrimCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "MemoryTrimHelper.cs"));
        string biliAuthCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.AuthAndScan.cs"));
        string configWinCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperConfigWindow.cs"));
        string configPanelCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperConfigPanel.cs"));
        string tagOrgCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.TagOrganizer.cs"));

        check(hdExportWinCs.Contains("internal void RebindWallpaper(", StringComparison.Ordinal)
            && hdExportWinCs.Contains("private void HideForReuse()", StringComparison.Ordinal)
            && hdExportWinCs.Contains("internal void ForceClose()", StringComparison.Ordinal)
            && hdExportWinCs.Contains("if (!_allowRealClose)", StringComparison.Ordinal)
            && hdExportWinCs.Contains("ClearUnpackResourcesForHide();", StringComparison.Ordinal)
            && hdExportUnpackCs.Contains("private void ClearUnpackResourcesForHide()", StringComparison.Ordinal)
            && hdExportMainCs.Contains("existing.RebindWallpaper(", StringComparison.Ordinal)
            && hdExportMainCs.Contains("win.ForceClose();", StringComparison.Ordinal)
            && hdExportMainCs.Contains("if (!window.IsHidden)", StringComparison.Ordinal),
            "v1.3 W6 HdExport: Uses singleton HideForReuse + RebindWallpaper + ForceClose with balanced MemoryTrimHelper");

        check(hdExporterCs.Contains("VideoDecodeGate", StringComparison.Ordinal)
            && hdExporterCs.Contains("\"-threads\"", StringComparison.Ordinal)
            && (hdExporterCs.Contains(".GetThumbnailAsync(at, w, h, VideoFramePrecision.NearestFrame)\r\n            .AsTask(ct)", StringComparison.Ordinal)
                || hdExporterCs.Contains(".GetThumbnailAsync(at, w, h, VideoFramePrecision.NearestFrame)\n            .AsTask(ct)", StringComparison.Ordinal)),
            "v1.3 W6 HdExporter: Serializes video decodes via VideoDecodeGate, bounds ffmpeg threads, and cancels WinRT MediaComposition calls");

        check(memTrimCs.Contains("blocking: true, compacting: compactLoh", StringComparison.Ordinal)
            && memTrimCs.Contains("await Task.Delay(3500, token)", StringComparison.Ordinal),
            "v1.3 W6 MemoryTrimHelper: Runs blocking Gen2/LOH compaction before SetProcessWorkingSetSizeEx plus cancelable settle trim");

        check(biliAuthCs.Contains("if (_isClosed || _isHidden) return;", StringComparison.Ordinal)
            && biliAuthCs.Contains("Interlocked.Increment(ref _qrRequestEpoch);", StringComparison.Ordinal)
            && statsCs.Contains("_trackedBitmapDetachers", StringComparison.Ordinal)
            && statsCs.Contains("_gifDecodeGate", StringComparison.Ordinal)
            && statsCs.Contains("if (prevLight != _isLight || prevHc != _lastHighContrast)", StringComparison.Ordinal)
            && configWinCs.Contains("MemoryTrimHelper.RegisterWindowOpened();", StringComparison.Ordinal)
            && configWinCs.Contains("MemoryTrimHelper.RegisterWindowClosed(compactLoh: true);", StringComparison.Ordinal)
            && configPanelCs.Contains("if (_disposed || _hidden) return;", StringComparison.Ordinal)
            && tagOrgCs.Contains("MemoryTrimHelper.ScheduleTrim(compactLoh: false, debounceMs: 2500, gentle: true);", StringComparison.Ordinal),
            "v1.3 W6 SoakHygiene: Stops hidden Bilibili QR polling, prevents UsageStats live-glass rebuild storm & detaches bitmaps, balances StudioV2 & TagOrganizer trim");

        int gifGateDisposeCount = statsCs.Split("_gifDecodeGate.Dispose()", StringSplitOptions.None).Length - 1;
        check(gifGateDisposeCount == 1
            && statsCs.Contains("ObjectDisposedException", StringComparison.Ordinal),
            "v1.3 W6 UsageStats: _gifDecodeGate is disposed only once in OnWindowClosed (never in HideForReuse or RenderActiveTab)");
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
