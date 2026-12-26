using System.Reflection;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class W46SecondaryWindowLeakChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckSharedHttpClientReuse(check);
        CheckSecondaryWindowReuseAndCleanupGuards(check);
        Console.WriteLine("W46 secondary-window singleton reuse, HttpClient sharing & cleanup checks passed.");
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
        string wsCardModelsCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.CardModels.cs"));
        string wsQueueCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Queue.cs"));
        string wsNavCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Navigation.cs"));
        string wsDiagCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Diagnostics.cs"));
        string wsMainCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.WorkshopSubscribe.cs"));

        check(wsCardsCs.Contains("decodedFrameBytes * 6L", StringComparison.Ordinal)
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
        check(biliCellCs.Contains("MetaShadowHelper.Dispose();", StringComparison.Ordinal)
            && biliWinCs.Contains("card.Dispose();", StringComparison.Ordinal),
            "W46 Bilibili: CandidateCardView disposes MetaShadowHelper cleanly on window teardown");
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
