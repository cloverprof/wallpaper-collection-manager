using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class W9HardeningAndTestsChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckShellOpenHelper(check);
        CheckMemoryTrimHelper(check);
        CheckBilibiliSessionStoreAtomicAndRecovery(check);
        CheckW9SourceGuards(check);
        Console.WriteLine("W9 hardening & unit coverage checks passed.");
    }

    private static void CheckShellOpenHelper(Action<bool, string> check)
    {
        check(!ShellOpenHelper.TryOpenFolderOrSelectFile(null, out var errNull) && errNull is null,
            "W9.1: ShellOpenHelper returns false safely on null path");
        check(!ShellOpenHelper.TryOpenFolderOrSelectFile("   ", out var errBlank) && errBlank is null,
            "W9.1: ShellOpenHelper returns false safely on blank path");

        string missingSpecial = Path.Combine(
            Path.GetTempPath(),
            "wa-nonexistent-dir & \"quotes\" " + Guid.NewGuid().ToString("N"),
            "missing file.png");
        check(!ShellOpenHelper.TryOpenFolderOrSelectFile(missingSpecial, out _),
            "W9.1: ShellOpenHelper returns false safely on nonexistent path with spaces/quotes/ampersands");
    }

    private static void CheckMemoryTrimHelper(Action<bool, string> check)
    {
        MemoryTrimHelper.RegisterWindowOpened();
        MemoryTrimHelper.RegisterWindowOpened();
        check(MemoryTrimHelper.ActiveHeavyWindowCount >= 2,
            "W9.1: MemoryTrimHelper tracks multiple open heavy secondary windows");

        MemoryTrimHelper.RegisterWindowClosed(compactLoh: false);
        check(MemoryTrimHelper.ActiveHeavyWindowCount >= 1,
            "W9.1: MemoryTrimHelper keeps count positive while another window remains open");

        int cleanupCalls = 0;
        using var done = new ManualResetEventSlim(false);
        MemoryTrimHelper.RegisterWindowClosed(compactLoh: false);
        MemoryTrimHelper.RegisterWindowClosed(compactLoh: false); // extra close must clamp to 0
        check(MemoryTrimHelper.ActiveHeavyWindowCount == 0,
            "W9.1: MemoryTrimHelper clamps window count cleanly at 0 without underflow");

        MemoryTrimHelper.ScheduleTrim(compactLoh: false, preTrimCleanup: () =>
        {
            Interlocked.Increment(ref cleanupCalls);
            done.Set();
        }, debounceMs: 25);

        check(done.Wait(TimeSpan.FromSeconds(5)) && Volatile.Read(ref cleanupCalls) == 1,
            "W9.1: MemoryTrimHelper executes debounced preTrimCleanup safely");
    }

    private static void CheckBilibiliSessionStoreAtomicAndRecovery(Action<bool, string> check)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "wa-w9-bili-session-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new BilibiliSessionStore(tempDir);
            check(!store.HasSavedSession && store.Load() is null,
                "W9.1: BilibiliSessionStore starts empty cleanly");

            var session = new BilibiliSessionData("sess_token_123", "jct_456", "987654", DateTimeOffset.UtcNow);
            store.Save(session);

            check(store.HasSavedSession && Directory.GetFiles(tempDir, "*.tmp").Length == 0,
                "W9.1: BilibiliSessionStore.Save writes DPAPI session atomically with zero .tmp residue");

            var loaded = store.Load();
            check(loaded is not null
                && loaded.SessData == "sess_token_123"
                && loaded.BiliJct == "jct_456"
                && loaded.DedeUserId == "987654",
                "W9.1: BilibiliSessionStore.Load decrypts and round-trips DPAPI session");

            // Corrupt payload must recover gracefully as null
            File.WriteAllBytes(store.SessionFilePath, [1, 2, 3, 4, 5, 6, 7, 8]);
            check(store.Load() is null,
                "W9.1: BilibiliSessionStore.Load returns null safely on corrupted DPAPI bytes");

            // Stale unique .tmp files are cleaned up on Delete()
            string staleTmp = $"{store.SessionFilePath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllBytes(staleTmp, [0xAA, 0xBB]);
            store.Delete();
            check(!store.HasSavedSession && Directory.GetFiles(tempDir, "*.tmp").Length == 0,
                "W9.1: BilibiliSessionStore.Delete removes session and stale unique .tmp files");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void CheckW9SourceGuards(Action<bool, string> check)
    {
        string? repoRoot = FindRepoRoot();
        check(repoRoot is not null, "W9.1: Located repo root for W9 source guards");
        if (repoRoot is null) return;

        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");
        string servicesDir = Path.Combine(repoRoot, "WallArchivist", "Services");

        string studioV2 = File.ReadAllText(Path.Combine(viewsDir, "WallpaperConfigPanel.StudioV2.cs"));
        check(studioV2.Contains("if (theme.IsHighContrast)", StringComparison.Ordinal),
            "W9.1: StudioV2 handles Windows HighContrast cleanly");

        string wsVisuals = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Visuals.cs"));
        check(wsVisuals.Contains("if (ThemeService.Active.IsHighContrast)", StringComparison.Ordinal)
            && !wsVisuals.Contains("private static readonly SolidColorBrush CoverBadgeBgBrush", StringComparison.Ordinal),
            "W9.1: WorkshopBrowserWindow cover badge brushes react to HighContrast");

        string deck = File.ReadAllText(Path.Combine(viewsDir, "RandomPickDeckWindow.xaml.cs"));
        check(deck.Contains("if (theme.IsHighContrast)", StringComparison.Ordinal)
            && deck.Contains("_pillR18Bg.Color =", StringComparison.Ordinal),
            "W9.1: RandomPickDeckWindow badge brushes react to HighContrast");

        string hdExport = File.ReadAllText(Path.Combine(viewsDir, "WallpaperHdExportWindow.xaml.cs"));
        check(hdExport.Contains("_pkgAvailDarkBrush", StringComparison.Ordinal)
            && hdExport.Contains("_previewEmptyHintDarkBrush", StringComparison.Ordinal)
            && hdExport.Contains("PreviewEmptyPlate.Background = _subtleBrush;", StringComparison.Ordinal),
            "W9.1/W13.2: WallpaperHdExportWindow reuses cached dark brushes and _subtleBrush on empty plate");

        string biliApi = File.ReadAllText(Path.Combine(servicesDir, "BilibiliApiClient.cs"));
        check(biliApi.Contains("tempPath = $\"{SessionFilePath}.{Guid.NewGuid():N}.tmp\";", StringComparison.Ordinal),
            "W9.1: BilibiliApiClient uses unique temp filename with cleanup on save failure");

        string backupStore = File.ReadAllText(Path.Combine(servicesDir, "LibraryBackupStore.cs"));
        check(backupStore.Contains("if (temp is not null)", StringComparison.Ordinal),
            "W9.1: LibraryBackupStore cleans up temp PNG on failure in finally");

        string times = File.ReadAllText(Path.Combine(servicesDir, "WorkshopSubscriptions.Times.cs"));
        check(!times.Contains("CancellationToken.None", StringComparison.Ordinal)
            && times.Contains("ReadSubscriptionTimes(CancellationToken cancellation = default)", StringComparison.Ordinal)
            && times.Contains("ReadSubscribedStats(CancellationToken cancellation = default)", StringComparison.Ordinal),
            "W9.1: WorkshopSubscriptions.Times threads caller CancellationToken through Steam paging");

        // W10.1 guards
        string wpLayout = File.ReadAllText(Path.Combine(viewsDir, "WallpaperItem.Layout.cs"));
        check(wpLayout.Contains("CleanBrightCoverScrimBrush", StringComparison.Ordinal)
            && wpLayout.Contains("_coverBottomLuma is >= 200", StringComparison.Ordinal),
            "W10.1: WallpaperItem applies luminance-gated CleanBrightCoverScrimBrush only when _coverBottomLuma >= 200");

        check(!File.Exists(Path.Combine(viewsDir, "EnginePlaylistEditorDialog.xaml"))
            && !File.Exists(Path.Combine(viewsDir, "EnginePlaylistEditorDialog.xaml.cs")),
            "W10.1: Orphaned EnginePlaylistEditorDialog files are removed");

        string glassStyles = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Styles", "GlassControls.xaml"));
        check(!glassStyles.Contains("ToolbarCornerRadius", StringComparison.Ordinal),
            "W10.1: Unused ToolbarCornerRadius key removed from GlassControls.xaml");

        string vaultSvc = File.ReadAllText(Path.Combine(servicesDir, "PersonalDataVaultService.cs"));
        check(!vaultSvc.Contains("?? \"1.0.0\"", StringComparison.Ordinal)
            && !vaultSvc.Contains("return \"1.0.0\";", StringComparison.Ordinal),
            "W10.1: PersonalDataVaultService fallback version updated from stale 1.0.0");

        string appRoot = Path.Combine(repoRoot, "WallArchivist");
        var bannedHits = new List<string>();
        foreach (string ext in new[] { "*.cs", "*.xaml", "*.json" })
        {
            foreach (string path in Directory.EnumerateFiles(appRoot, ext, SearchOption.AllDirectories))
            {
                if (path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                    || path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (File.ReadAllText(path).Contains("非工坊", StringComparison.Ordinal))
                    bannedHits.Add(Path.GetRelativePath(repoRoot, path));
            }
        }
        check(bannedHits.Count == 0,
            "W10.1: Zero remaining banned term '非工坊' across WallArchivist/ (" + string.Join(", ", bannedHits) + ")");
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
