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
