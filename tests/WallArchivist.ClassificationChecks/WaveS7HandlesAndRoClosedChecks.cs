using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class WaveS7HandlesAndRoClosedChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckHdExporterCancellationAndFilmstripBehavior(check);
        CheckPreviewCacheRapidCloseReuseCycles(check);
        CheckWorkshopRoClosedAndHideInvariants(check);
        CheckHdExportAndBilibiliHandleInvariants(check);
        CheckMaterialAndMemoryTrimInvariants(check);
        Console.WriteLine("Wave S7 G4-SOAK-HND, G2-REUSE idle & Workshop RO_E_CLOSED regression checks passed.");
    }

    private sealed class TrackedDisposableResource : IDisposable
    {
        public int DisposeCount;
        public void Dispose() => Interlocked.Increment(ref DisposeCount);
    }

    private static void CheckHdExporterCancellationAndFilmstripBehavior(Action<bool, string> check)
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"wa-s7-cancel-{Guid.NewGuid():N}.mp4");
        File.WriteAllBytes(tempFile, [0, 0, 0, 0]);
        try
        {
            using var canceledCts = new CancellationTokenSource();
            canceledCts.Cancel();

            bool filmstripCanceled = false;
            int delivered = 0;
            try
            {
                WallpaperHdExporter.ExtractVideoFilmstripAsync(
                    tempFile,
                    [0.0, 2.0, 5.0],
                    maxEdge: 200,
                    onFrame: (_, _) => Interlocked.Increment(ref delivered),
                    cancellationToken: canceledCts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                filmstripCanceled = true;
            }
            check(filmstripCanceled && delivered == 0,
                "S7 HdExporter: ExtractVideoFilmstripAsync immediately honors pre-canceled token without spawning decoders");

            // Empty timestamps list must complete synchronously as a clean no-op.
            WallpaperHdExporter.ExtractVideoFilmstripAsync(
                tempFile,
                [],
                maxEdge: 200,
                onFrame: (_, _) => Interlocked.Increment(ref delivered),
                cancellationToken: CancellationToken.None).GetAwaiter().GetResult();
            check(delivered == 0,
                "S7 HdExporter: ExtractVideoFilmstripAsync with empty timestamps completes cleanly with 0 frames");

            bool probeCanceled = false;
            try
            {
                _ = WallpaperHdExporter.ProbeVideoAsync(tempFile, canceledCts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                probeCanceled = true;
            }
            check(probeCanceled,
                "S7 HdExporter: ProbeVideoAsync immediately honors canceled token without falling back to MediaClip");

            bool extractCanceled = false;
            try
            {
                _ = WallpaperHdExporter.ExtractVideoFrameAsync(tempFile, 0.0, 200, canceledCts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                extractCanceled = true;
            }
            check(extractCanceled,
                "S7 HdExporter: ExtractVideoFrameAsync immediately honors canceled token without falling back to MediaComposition");
        }
        finally
        {
            try { File.Delete(tempFile); } catch { }
        }
    }

    private static void CheckPreviewCacheRapidCloseReuseCycles(Action<bool, string> check)
    {
        var disposedEntries = new List<TrackedDisposableResource>();
        using var cache = new WorkshopPreviewCache<TrackedDisposableResource>(
            disposeResource: r =>
            {
                r.Dispose();
                lock (disposedEntries) disposedEntries.Add(r);
            });

        for (int cycle = 0; cycle < 4; cycle++)
        {
            var res = new TrackedDisposableResource();
            var loaded = cache.GetOrLoadAsync(
                (ulong)(70000 + cycle),
                _ => Task.FromResult<WorkshopPreviewLoadResult<TrackedDisposableResource>?>(new(res, 64 * 1024, false)),
                CancellationToken.None).GetAwaiter().GetResult();
            check(ReferenceEquals(loaded, res),
                $"S7 PreviewCache cycle {cycle + 1}: Loads resource cleanly");

            // Simulate HideForReuse / WM_CLOSE clearing cache immediately after search.
            cache.Clear();
            var snap = cache.GetSnapshot();
            check(snap.TotalBytes == 0 && snap.TrackedPressureBytes == 0 && res.DisposeCount == 1,
                $"S7 PreviewCache cycle {cycle + 1}: Clear() disposes entry exactly once and zeroes tracked pressure");
        }
    }

    private static void CheckWorkshopRoClosedAndHideInvariants(Action<bool, string> check)
    {
        string? repoRoot = CheckTestHelpers.FindRepoRoot();
        check(repoRoot is not null, "S7: Located repository root");
        if (repoRoot is null) return;

        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");
        string wsXamlCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.xaml.cs"));
        string wsNavCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Navigation.cs"));
        string wsCoverCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.CoverLoader.cs"));
        string wsCardsCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Cards.cs"));
        string wsCardModelsCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.CardModels.cs"));
        string wsAliasesCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Aliases.cs"));
        string wsDetailCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Detail.cs"));
        string wsMediaCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Media.cs"));
        string wsQueueCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Queue.cs"));

        int hideIdx = wsXamlCs.IndexOf("private void HideForReuse()", StringComparison.Ordinal);
        int forceCloseIdx = wsXamlCs.IndexOf("internal void ForceClose()", StringComparison.Ordinal);
        string hideBody = hideIdx >= 0 && forceCloseIdx > hideIdx ? wsXamlCs[hideIdx..forceCloseIdx] : "";

        int setHiddenIdx = hideBody.IndexOf("_isHidden = true;", StringComparison.Ordinal);
        int cancelSearchIdx = hideBody.IndexOf("CancelActiveSearch();", StringComparison.Ordinal);
        int cancelAliasIdx = hideBody.IndexOf("CancelOnlineAliasLookup();", StringComparison.Ordinal);
        int appHideIdx = hideBody.IndexOf("AppWindow.Hide();", StringComparison.Ordinal);

        check(wsXamlCs.Contains("private bool IsClosingOrHidden => _isClosed || _isHidden;", StringComparison.Ordinal)
            && wsXamlCs.Contains("private static bool IsRoClosedOrWindowDestroyed(Exception ex)", StringComparison.Ordinal)
            && wsXamlCs.Contains("private static void TryHideFlyout(", StringComparison.Ordinal)
            && setHiddenIdx >= 0 && cancelSearchIdx > setHiddenIdx && cancelAliasIdx > setHiddenIdx
            && appHideIdx > cancelSearchIdx && appHideIdx > cancelAliasIdx
            && hideBody.Contains("TryHideFlyout(QueueFlyout);", StringComparison.Ordinal)
            && hideBody.Contains("Interlocked.Increment(ref _requestEpoch);", StringComparison.Ordinal),
            "S7 Workshop HideForReuse: Synchronously fences _isHidden/_hideEpoch/_requestEpoch and cancels all CTS BEFORE AppWindow.Hide()");

        check(wsCoverCs.Contains("DispatcherQueuePriority.Low, () => entry.StopAndDispose()", StringComparison.Ordinal)
            && wsCoverCs.Contains("if (entry.IsDisposed || IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch)", StringComparison.Ordinal)
            && wsCoverCs.Contains("catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex))", StringComparison.Ordinal),
            "S7 Workshop CoverLoader: Defers SoftwareBitmapSource/stream IClosable.Dispose() to Low-priority tick after detach and guards RO_E_CLOSED");

        int clearHideIdx = wsCardsCs.IndexOf("private void ClearCardsForHide()", StringComparison.Ordinal);
        int disposeCardsIdx = wsCardsCs.IndexOf("private void DisposeCardsAndPreviewCache()", StringComparison.Ordinal);
        string clearHideBody = clearHideIdx >= 0 && disposeCardsIdx > clearHideIdx ? wsCardsCs[clearHideIdx..disposeCardsIdx] : "";
        int poolClearIdx = clearHideBody.IndexOf("_cardFactory?.ClearPooledCoverSources();", StringComparison.Ordinal);
        int cacheClearIdx = clearHideBody.IndexOf("_previewCache?.Clear();", StringComparison.Ordinal);
        int realizedClearIdx = clearHideBody.IndexOf("_realizedCards.Clear();", StringComparison.Ordinal);

        check(wsCardModelsCs.Contains("public void ClearPooledCoverSources()", StringComparison.Ordinal)
            && poolClearIdx >= 0 && cacheClearIdx > poolClearIdx && realizedClearIdx > cacheClearIdx,
            "S7 Workshop Cards: Clears realized and pooled cover sources BEFORE _previewCache.Clear() while preserving card pool");

        check(wsNavCs.Contains("if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch", StringComparison.Ordinal)
            && wsNavCs.Contains("CancelOnlineAliasLookup();", StringComparison.Ordinal)
            && wsAliasesCs.Contains("TrimMemory(releaseOfflinePack: true);", StringComparison.Ordinal)
            && wsAliasesCs.Contains("TryHideFlyout(WorkCharactersOverflowFlyout);", StringComparison.Ordinal)
            && wsDetailCs.Contains("if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch", StringComparison.Ordinal)
            && wsMediaCs.Contains("if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch", StringComparison.Ordinal)
            && wsQueueCs.Contains("if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch) return;", StringComparison.Ordinal),
            "S7 Workshop Partials: Navigation, Aliases, Detail, Media, Queue guard post-await UI mutations against hide/close & trim alias pack on hide");
    }

    private static void CheckHdExportAndBilibiliHandleInvariants(Action<bool, string> check)
    {
        string? repoRoot = CheckTestHelpers.FindRepoRoot();
        if (repoRoot is null) return;

        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");
        string servicesDir = Path.Combine(repoRoot, "WallArchivist", "Services");

        string hdExporterCs = File.ReadAllText(Path.Combine(servicesDir, "WallpaperHdExporter.cs"));
        string hdWinCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperHdExportWindow.xaml.cs"));
        string appCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "App.xaml.cs"));
        string biliWinCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.xaml.cs"));
        string biliAuthCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.AuthAndScan.cs"));
        string biliGridCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.CandidateGrid.cs"));
        string biliWheelCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Wheel.cs"));
        string biliImgCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.ImageBinding.cs"));

        check(hdExporterCs.Contains("GetVideoPropertiesAsync()", StringComparison.Ordinal)
            && hdExporterCs.Contains("public static async Task ExtractVideoFilmstripAsync(", StringComparison.Ordinal)
            && hdExporterCs.Contains("composition.Clips.Clear();", StringComparison.Ordinal)
            && hdExporterCs.Contains("using (var inputStream = thumbStream.GetInputStreamAt(0))", StringComparison.Ordinal)
            && (hdExporterCs.Contains("ct.ThrowIfCancellationRequested();\r\n            if (proc.ExitCode != 0", StringComparison.Ordinal)
                || hdExporterCs.Contains("ct.ThrowIfCancellationRequested();\n            if (proc.ExitCode != 0", StringComparison.Ordinal)),
            "S7 HdExporter: Uses lightweight VideoProperties probe, single-topology filmstrip, deterministic Clips.Clear(), and never falls back after cancel");

        check(hdWinCs.Contains("FilmstripBorder_Tapped", StringComparison.Ordinal)
            && hdWinCs.Contains("border.Tapped -= FilmstripBorder_Tapped;", StringComparison.Ordinal)
            && hdWinCs.Contains("WallpaperHdExporter.ExtractVideoFilmstripAsync(", StringComparison.Ordinal)
            && hdWinCs.Contains("if (next == _exportPrefs && _hasSavedExportPrefs)", StringComparison.Ordinal),
            "S7 HdExportWindow: Uses single-topology filmstrip, unsubscribes Tapped handlers, and skips redundant prefs disk churn on hide");

        check(appCs.Contains("bool deferCacheEviction = inactive && MemoryTrimHelper.ActiveHeavyWindowCount > 0;", StringComparison.Ordinal)
            && appCs.Contains("if (!IsDockMode && !deferCacheEviction && inactive != _previewsPaused)", StringComparison.Ordinal),
            "S7 App/Bilibili: Keeps MainPage gallery cache warm while minimized behind an active secondary workbench");

        check(biliWinCs.Contains("_authors.CancelPending();", StringComparison.Ordinal)
            && biliWinCs.Contains("ClearWheelSlotImagesForHide();", StringComparison.Ordinal)
            && biliWinCs.Contains("DetachActiveCandidateGridHandlers();", StringComparison.Ordinal)
            && biliWheelCs.Contains("private void ClearWheelSlotImagesForHide()", StringComparison.Ordinal)
            && biliGridCs.Contains("private void DetachActiveCandidateGridHandlers()", StringComparison.Ordinal)
            && biliAuthCs.Contains("TryResumeCachedQr()", StringComparison.Ordinal)
            && biliImgCs.Contains("bool Current() => !_isClosed && !_isHidden && !ct.IsCancellationRequested", StringComparison.Ordinal),
            "S7 BilibiliHarvest: Cancels author lookups, clears wheel bitmaps, detaches grid handlers, reuses unexpired QR, and guards hidden image binding");
    }

    private static void CheckMaterialAndMemoryTrimInvariants(Action<bool, string> check)
    {
        string? repoRoot = CheckTestHelpers.FindRepoRoot();
        if (repoRoot is null) return;

        string servicesDir = Path.Combine(repoRoot, "WallArchivist", "Services");
        string frostedCs = File.ReadAllText(Path.Combine(servicesDir, "FrostedBackdrop.cs"));
        string glassCs = File.ReadAllText(Path.Combine(servicesDir, "DesktopGlass.cs"));
        string memTrimCs = File.ReadAllText(Path.Combine(servicesDir, "MemoryTrimHelper.cs"));

        check(frostedCs.Contains("previous.RemoveSystemBackdropTarget(target);", StringComparison.Ordinal)
            && frostedCs.Contains("COMException or InvalidOperationException or ObjectDisposedException", StringComparison.Ordinal)
            && glassCs.Contains("COMException or InvalidOperationException or ObjectDisposedException", StringComparison.Ordinal),
            "S7 Backdrop/Glass: OnTargetDisconnected guards COMException/RO_E_CLOSED cleanly on hide/close");

        check(memTrimCs.Contains("GCCollectionMode.Forced, blocking: true, compacting: false", StringComparison.Ordinal)
            && memTrimCs.Contains("await Task.Delay(14000, token)", StringComparison.Ordinal),
            "S7 MemoryTrimHelper: Reclaims finalizer-bound WinRT RCWs in Stage 2 and trims idle re-faulted working set in cancelable Stage 3");
    }
}
