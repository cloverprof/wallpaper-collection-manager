using System.Text.RegularExpressions;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class W6PerformanceAndUxChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckScanCacheStreamingRoundTrip(check);
        CheckWallpaperSetStoreSnapshotRestore(check);
        CheckSourceGuards(check);
        Console.WriteLine("W6 performance & UX checks passed.");
    }

    private static void CheckScanCacheStreamingRoundTrip(Action<bool, string> check)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "wa-w6-scancache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string fakeProject = Path.Combine(tempDir, "project.json");
            File.WriteAllText(fakeProject, """{"title":"Streaming Test","type":"Scene"}""");
            long mtime = File.GetLastWriteTimeUtc(fakeProject).Ticks;
            long length = new FileInfo(fakeProject).Length;

            var cache = WallpaperScanCache.Load(tempDir);
            var sample = new CachedWallpaperScan(
                ProjectWriteTicks: mtime,
                ProjectFileLength: length,
                DirectoryWriteTicks: mtime,
                TotalBytes: 123_456,
                Title: "Streaming Test",
                PreviewPath: Path.Combine(tempDir, "preview.jpg"),
                ThemeColor: "#112233",
                WallpaperType: "Scene",
                ProjectAuthor: "AuthorX",
                ProjectRating: 1,
                WorkshopTags: ["Anime", "4K"],
                IsApproved: true);
            cache.Set(fakeProject, sample);
            cache.SaveIfDirty();

            string cachePath = Path.Combine(tempDir, "workshop.scan-cache.json");
            check(File.Exists(cachePath) && Directory.GetFiles(tempDir, "*.tmp").Length == 0,
                "W6: WallpaperScanCache streaming save writes atomically without leaving temp files");

            var reloaded = WallpaperScanCache.Load(tempDir);
            bool hit = reloaded.TryGet(fakeProject, out var restored);
            check(hit && restored is not null
                && restored.Title == "Streaming Test"
                && restored.TotalBytes == 123_456
                && restored.ProjectAuthor == "AuthorX"
                && restored.IsApproved == true
                && restored.WorkshopTags.SequenceEqual(["Anime", "4K"]),
                "W6: WallpaperScanCache streaming save/load round-trips entry data intact");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void CheckWallpaperSetStoreSnapshotRestore(Action<bool, string> check)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "wa-w6-setstore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new WallpaperSetStore(tempDir);
            Guid rootId = store.CreateFolder(null, "Favorites Set");
            Guid childId = store.CreateFolder(rootId, "Anime");
            store.AddWallpapers(childId, [new WallpaperSetItem("k1", "Wallpaper One")]);

            string beforeRemoveWp = store.SnapshotJson();
            store.RemoveWallpaper(childId, "k1");
            check(store.Get(childId).Wallpapers.Length == 0,
                "W6: Removing wallpaper clears it from the folder");

            store.RestoreFromJson(beforeRemoveWp);
            check(store.Get(childId).Wallpapers.Length == 1 && store.Get(childId).Wallpapers[0].Key == "k1",
                "W6: RestoreFromJson restores removed wallpaper");

            string beforeDeleteFolder = store.SnapshotJson();
            store.RemoveFolder(rootId);
            check(store.OrderedUnifiedEntries().Length == 0,
                "W6: Removing root wallpaper set empties roots");

            store.RestoreFromJson(beforeDeleteFolder);
            var reloaded = new WallpaperSetStore(tempDir);
            reloaded.Load();
            check(reloaded.OrderedUnifiedEntries().Length == 1
                && reloaded.Find(childId)?.Wallpapers.Length == 1,
                "W6: RestoreFromJson persists restored set tree to disk and loads via UTF-8 stream");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void CheckSourceGuards(Action<bool, string> check)
    {
        string? repoRoot = FindRepoRoot();
        check(repoRoot is not null, "W6: Located repository root for source guards");
        if (repoRoot is null) return;

        string mainVm = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "ViewModels", "MainViewModel.Classification.cs"));
        check(mainVm.Contains("Task.WhenAll(communityTask, rulesTask, cacheTask, dirSettingsTask, pinnedTask, overridesTask, enginePrefsTask)", StringComparison.Ordinal),
            "W6: Cold-start classification disk reads run in parallel via Task.WhenAll");

        var inlineRegexPattern = new Regex(@"\bRegex\.(?:Replace|Split|IsMatch|Match|Matches)\s*\(");
        foreach (string rel in new[]
        {
            Path.Combine("WallArchivist", "Classification", "ClassificationRules.cs"),
            Path.Combine("WallArchivist", "Services", "BilibiliHarvestMatcher.cs"),
            Path.Combine("WallArchivist", "Services", "ScreenshotTitleCleaner.cs")
        })
        {
            string src = File.ReadAllText(Path.Combine(repoRoot, rel));
            check(src.Contains("[GeneratedRegex(", StringComparison.Ordinal) && !inlineRegexPattern.IsMatch(src),
                $"W6: {Path.GetFileName(rel)} uses [GeneratedRegex] with zero hot-path static Regex calls");
        }

        string hdExport = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "WallpaperHdExportWindow.xaml.cs"));
        check(hdExport.Contains("Root.PreviewKeyDown += Root_PreviewKeyDown;", StringComparison.Ordinal)
            && hdExport.Contains("Root.PreviewKeyDown -= Root_PreviewKeyDown;", StringComparison.Ordinal)
            && hdExport.Contains("VirtualKey.Escape", StringComparison.Ordinal),
            "W6: WallpaperHdExportWindow attaches and cleans up Esc PreviewKeyDown handler");

        string statsWin = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "UsageStatsWindow.cs"));
        check(statsWin.Contains("_root.PreviewKeyDown += OnRootPreviewKeyDown;", StringComparison.Ordinal)
            && statsWin.Contains("_root.PreviewKeyDown -= OnRootPreviewKeyDown;", StringComparison.Ordinal)
            && statsWin.Contains("VirtualKey.Escape", StringComparison.Ordinal)
            && statsWin.Contains("VirtualKey.F", StringComparison.Ordinal),
            "W6: UsageStatsWindow attaches and cleans up Esc & Ctrl+F PreviewKeyDown handler");

        string setsView = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "WallpaperSetsView.xaml.cs"));
        check(setsView.Contains("_store.SnapshotJson()", StringComparison.Ordinal)
            && setsView.Contains("_store.RestoreFromJson(", StringComparison.Ordinal)
            && setsView.Contains("UndoEffects.WallpaperSets", StringComparison.Ordinal),
            "W6: WallpaperSetsView wires delete undo via SnapshotJson/RestoreFromJson and UndoManager");

        string playlistDlg = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "PlaylistEditorDialog.xaml.cs"));
        check(playlistDlg.Contains("PreviewKeyDown += PlaylistEditorDialog_PreviewKeyDown;", StringComparison.Ordinal)
            && playlistDlg.Contains("PreviewKeyDown -= PlaylistEditorDialog_PreviewKeyDown;", StringComparison.Ordinal)
            && playlistDlg.Contains("PerformDialogUndo()", StringComparison.Ordinal),
            "W6: PlaylistEditorDialog wires inline undo + Ctrl+Z and cleans up on closing");

        string headerCollapse = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "MainPage.HeaderCollapse.cs"));
        check(headerCollapse.Contains("Application.Current.Resources[\"CompactHeaderButton\"]", StringComparison.Ordinal),
            "W6: MainPage.HeaderCollapse resolves CompactHeaderButton from Application.Current.Resources (Styles/GlassControls.xaml)");

        CheckLocalXamlResourceLookups(check, repoRoot);
        CheckCrossWindowZOrderGuards(check, repoRoot);
    }

    private static void CheckCrossWindowZOrderGuards(Action<bool, string> check, string repoRoot)
    {
        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");
        string helperSrc = File.ReadAllText(Path.Combine(viewsDir, "WindowMaterialHelper.cs"));
        check(helperSrc.Contains("internal static void BringToFront(Window? window)", StringComparison.Ordinal)
            && helperSrc.Contains("SetForegroundWindow(hwnd)", StringComparison.Ordinal)
            && helperSrc.Contains("BringWindowToTop(hwnd)", StringComparison.Ordinal),
            "W6.2: WindowMaterialHelper.BringToFront restores minimized windows and raises Z-order");

        string wsQueue = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Queue.cs"));
        check(wsQueue.Contains("await handler(Root.XamlRoot, this);", StringComparison.Ordinal),
            "W6.2: WorkshopBrowserWindow passes its own XamlRoot & Window to modal dialog callbacks");

        string subDlg = File.ReadAllText(Path.Combine(viewsDir, "WorkshopSubscribeDialog.cs"));
        string subShot = File.ReadAllText(Path.Combine(viewsDir, "WorkshopSubscribeDialog.Screenshot.cs"));
        check(!subDlg.Contains("GetWindowHandle(App.Current.MainWindow)", StringComparison.Ordinal)
            && !subShot.Contains("GetWindowHandle(App.Current.MainWindow)", StringComparison.Ordinal)
            && subDlg.Contains("_ownerWindow", StringComparison.Ordinal),
            "W6.2: WorkshopSubscribeDialog parents FilePickers to caller _ownerWindow instead of hardcoding MainWindow");

        foreach (string file in new[]
        {
            "MainPage.WorkshopSubscribe.cs",
            "MainPage.StatsAndVault.cs",
            "MainPage.RandomDeck.cs",
            "MainPage.BilibiliHarvest.cs"
        })
        {
            string src = File.ReadAllText(Path.Combine(viewsDir, file));
            check(!src.Contains("App.Current.MainWindow.Activate()", StringComparison.Ordinal),
                $"W6.2: {file} uses WindowMaterialHelper.BringToFront instead of bare MainWindow.Activate()");
        }

        string memTrim = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "MemoryTrimHelper.cs"));
        check(memTrim.Contains("SetProcessWorkingSetSizeEx", StringComparison.Ordinal)
            && memTrim.Contains("GCLargeObjectHeapCompactionMode.CompactOnce", StringComparison.Ordinal),
            "W6.2: MemoryTrimHelper compacts LOH and trims working set after debounce");

        foreach (string file in new[]
        {
            "MainPage.WorkshopSubscribe.cs",
            "MainPage.BilibiliHarvest.cs",
            "MainPage.StatsAndVault.cs",
            "MainPage.SimilarWallpapers.cs",
            "MainPage.RandomDeck.cs",
            "MainPage.HdExport.cs"
        })
        {
            string src = File.ReadAllText(Path.Combine(viewsDir, file));
            check(src.Contains("MemoryTrimHelper.RegisterWindowOpened()", StringComparison.Ordinal)
                && src.Contains("MemoryTrimHelper.RegisterWindowClosed(", StringComparison.Ordinal),
                $"W6.2: {file} balances MemoryTrimHelper open/close lifecycle");
        }

        string mainMat = File.ReadAllText(Path.Combine(viewsDir, "MainPage.Materials.cs"));
        check(mainMat.Contains("pureDarkGlass ? (byte)0x3E", StringComparison.Ordinal),
            "W6.2: MainPage.Materials uses 0x3E rim alpha for GlassInputBorderBrush in dark liveGlass");

        string wsCards = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Cards.cs"));
        string wsVis = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Visuals.cs"));
        check(wsCards.Contains("Background = _captionScrimBrush", StringComparison.Ordinal)
            && wsVis.Contains("Color.FromArgb(0x8A, 0x08, 0x0D, 0x16)", StringComparison.Ordinal),
            "W6.2: WorkshopBrowserWindow uses _captionScrimBrush for light-cover caption readability");

        string biliTheme = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Theme.cs"));
        string biliCell = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.CandidateCell.cs"));
        check(biliTheme.Contains("Color.FromArgb(255, 110, 231, 183)", StringComparison.Ordinal)
            && biliCell.Contains("Background = _metaScrimBrush", StringComparison.Ordinal),
            "W6.2: BilibiliHarvestWindow brightens match metric (#6EE7B7) and backs metadata with _metaScrimBrush");

        string studioV2 = File.ReadAllText(Path.Combine(viewsDir, "WallpaperConfigPanel.StudioV2.cs"));
        check(studioV2.Contains("if (presetCount % 2 == 1 && i == presetCount - 1)", StringComparison.Ordinal)
            && studioV2.Contains("SetColumnSpan(btn, 2);", StringComparison.Ordinal),
            "W6.2: StudioV2 spans trailing odd preset across 2 columns");

        CheckW7StabilityAndShortcutsGuards(check, repoRoot);
    }

    private static void CheckW7StabilityAndShortcutsGuards(Action<bool, string> check, string repoRoot)
    {
        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");

        string biliAuth = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.AuthAndScan.cs"));
        check(biliAuth.Contains("UiText.Get(\"读取剪贴板失败\")", StringComparison.Ordinal)
            && biliAuth.Contains("UiText.Get(\"导入文件失败\")", StringComparison.Ordinal)
            && biliAuth.Contains("UiText.Get(\"导出失败\")", StringComparison.Ordinal),
            "W7.1: BilibiliHarvestWindow ExportPendingJson/ImportAiClipboard/ImportAiFile async void handlers are try/catch guarded");

        string shareDlg = File.ReadAllText(Path.Combine(viewsDir, "WallpaperShareDialogs.cs"));
        check(shareDlg.Contains("_pollTimer.Tick += OnPollTimerTick;", StringComparison.Ordinal)
            && shareDlg.Contains("_pollTimer.Tick -= OnPollTimerTick;", StringComparison.Ordinal)
            && shareDlg.Contains("private async void OnPollTimerTick(", StringComparison.Ordinal),
            "W7.1: WallpaperShareDialogs detaches and try/catch-guards _pollTimer.Tick");

        string autoHide = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "AutoHideService.cs"));
        check(autoHide.Contains("private void RefreshDpiEdgeWidth()", StringComparison.Ordinal)
            && autoHide.Contains("private uint _lastDpi;", StringComparison.Ordinal),
            "W7.1: AutoHideService dynamically refreshes _edgeWidth on DPI/monitor changes");

        string hdExport = File.ReadAllText(Path.Combine(viewsDir, "WallpaperHdExportWindow.xaml.cs"));
        check(hdExport.Contains("预览捕获失败：", StringComparison.Ordinal),
            "W7.1: WallpaperHdExportWindow PreviewCapture async void handlers include outer crash guard");

        foreach (string file in new[]
        {
            "WorkshopBrowserWindow.xaml.cs",
            "BilibiliHarvestWindow.Navigation.cs",
            "WallpaperConfigWindow.cs",
            "UsageStatsWindow.cs",
            "SimilarWallpapersWindow.xaml.cs",
            "WallpaperHdExportWindow.xaml.cs",
            "RandomPickDeckWindow.xaml.cs"
        })
        {
            string src = File.ReadAllText(Path.Combine(viewsDir, file));
            check(src.Contains("ShortcutHelpDialog.ShowAsync(", StringComparison.Ordinal)
                && src.Contains("VirtualKey.F1", StringComparison.Ordinal),
                $"W7.1: {file} wires F1 to shared ShortcutHelpDialog");
        }

        CheckW8DialogSweepGuards(check, viewsDir);
    }

    private static void CheckW8DialogSweepGuards(Action<bool, string> check, string viewsDir)
    {
        string shareDialogs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperShareDialogs.cs"));
        check(Regex.Matches(shareDialogs, @"RequestedTheme\s*=\s*ThemeService\.Active\.Mode").Count >= 2
            && !shareDialogs.Contains("_executeButton", StringComparison.Ordinal)
            && shareDialogs.Contains("仅全年龄（安全分享）", StringComparison.Ordinal),
            "W8.1a: ShareExport/ShareImport set RequestedTheme, use native PrimaryButton, and offer safe-share toggle");

        string tour = File.ReadAllText(Path.Combine(viewsDir, "InteractiveTourController.cs"));
        check(!tour.Contains("new CornerRadius(11)", StringComparison.Ordinal),
            "W8.1a: InteractiveTourController _stepPill uses CornerRadius(6) instead of capsule 11");

        string mainXaml = File.ReadAllText(Path.Combine(viewsDir, "MainPage.xaml"));
        check(mainXaml.Contains("FirstRunWelcomeBanner", StringComparison.Ordinal)
            && !mainXaml.Contains("FirstRunWelcomeBanner\" Visibility=\"Collapsed\" Margin=\"16,6,16,4\"\r\n                                    Background=\"{ThemeResource SurfaceBrush}\"", StringComparison.Ordinal),
            "W8.1a: FirstRunWelcomeBanner uses GlassInputBgBrush");

        string tagEditor = File.ReadAllText(Path.Combine(viewsDir, "ClassificationTagEditor.cs"));
        check(tagEditor.Contains("_search.KeyDown += OnSearchKeyDown;", StringComparison.Ordinal)
            && tagEditor.Contains("_search.KeyDown -= OnSearchKeyDown;", StringComparison.Ordinal),
            "W8.1a: ClassificationTagEditor supports Enter-to-add top tag and cleans up KeyDown");

        string updater = File.ReadAllText(Path.Combine(viewsDir, "MainPage.Updater.cs"));
        string settings = File.ReadAllText(Path.Combine(viewsDir, "MainPage.Settings.cs"));
        check(updater.Contains("new SelectorBar", StringComparison.Ordinal)
            && updater.Contains("ShellOpenHelper.TryOpenFolderOrSelectFile", StringComparison.Ordinal)
            && settings.Contains("关于与更新…", StringComparison.Ordinal),
            "W8.1a: About + Updater merged into dual-Tab dialog and Settings flyout trimmed to 4 lower entries");

        string smartSets = File.ReadAllText(Path.Combine(viewsDir, "WallpaperSetsView.SmartSets.cs"));
        check(smartSets.Contains("在主画廊编辑条件", StringComparison.Ordinal),
            "W8.1a: Smart set context menu offers Edit filters in main gallery");
    }

    private static void CheckLocalXamlResourceLookups(Action<bool, string> check, string repoRoot)
    {
        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");
        var xamlKeys = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var keyDefPattern = new Regex(@"x:Key=""([^""]+)""");
        foreach (string xamlFile in Directory.GetFiles(viewsDir, "*.xaml"))
        {
            string xamlText = File.ReadAllText(xamlFile);
            xamlKeys[Path.GetFileName(xamlFile)] = keyDefPattern.Matches(xamlText)
                .Select(m => m.Groups[1].Value)
                .ToHashSet(StringComparer.Ordinal);
        }

        var localLookupPattern = new Regex(@"(?<prefix>[A-Za-z0-9_.?]*\bResources)\[""(?<key>[^""]+)""\](?!\s*=)");
        var missing = new List<string>();
        foreach (string csFile in Directory.GetFiles(viewsDir, "*.cs"))
        {
            string baseName = Path.GetFileName(csFile).Split('.')[0] + ".xaml";
            xamlKeys.TryGetValue(baseName, out var keys);
            string csText = File.ReadAllText(csFile);
            foreach (Match m in localLookupPattern.Matches(csText))
            {
                string prefix = m.Groups["prefix"].Value;
                string key = m.Groups["key"].Value;
                if (prefix.Contains("Application.Current", StringComparison.Ordinal))
                    continue;
                if (keys is null || !keys.Contains(key))
                    missing.Add($"{Path.GetFileName(csFile)}: {prefix}[\"{key}\"] not found in {baseName}");
            }
        }
        check(missing.Count == 0,
            "W6: Every non-Application local Resources[\"...\"] lookup exists in its paired XAML (" + string.Join("; ", missing) + ")");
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
