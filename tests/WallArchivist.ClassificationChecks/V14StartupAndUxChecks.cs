using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class V14StartupAndUxChecks
{
    private sealed record ReferenceUiTextCatalog(Dictionary<string, string> Resources, Dictionary<string, string> English);

    public static void Run(Action<bool, string> check)
    {
        CheckUiTextStreamingParserAndLazyEnglish(check);
        CheckDeferredStartupStoresBehavioralParity(check);
        CheckNonBlockingUsageTrackerSystemHooks(check);
        CheckWorkshopVisibleItemsIncrementalSync(check);
        CheckStartupAndSecondaryWindowHotPathGuards(check);
        Console.WriteLine("V14 startup & UX checks passed.");
    }

    private static void CheckUiTextStreamingParserAndLazyEnglish(Action<bool, string> check)
    {
        // 1. In default Chinese mode, XamlResources() & Get() must NEVER trigger loading the 4,600+ English dictionary.
        if (!UiText.IsEnglish)
        {
            var xamlEntries = UiText.XamlResources().ToList();
            check(xamlEntries.Count > 100 && !UiText.IsEnglishCatalogLoaded,
                $"V14Startup UiText: Chinese mode loads {xamlEntries.Count} XAML resources without deserializing English catalog (loaded={UiText.IsEnglishCatalogLoaded})");
            _ = UiText.Get("设置");
            check(!UiText.IsEnglishCatalogLoaded,
                "V14Startup UiText: UiText.Get in Chinese mode keeps English catalog unloaded");
        }

        // 2. Verify streaming Utf8JsonReader produces 100% identical dictionaries to JsonSerializer.Deserialize on embedded UiText.json.
        using var stream = typeof(UiText).Assembly.GetManifestResourceStream("WallArchivist.UiText.json");
        check(stream is not null, "V14Startup UiText: Embedded UiText.json resource is accessible");
        if (stream is null) return;

        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        byte[] rawBytes = ms.ToArray();

        var reference = JsonSerializer.Deserialize<ReferenceUiTextCatalog>(rawBytes);
        check(reference is not null && reference.Resources.Count > 100 && reference.English.Count > 4000,
            "V14Startup UiText: Reference catalog deserializes both Resources and English sections");
        if (reference is null) return;

        var parsedResources = UiText.ParseSectionFromUtf8(rawBytes, "Resources");
        var parsedEnglish = UiText.ParseSectionFromUtf8(rawBytes, "English");

        bool resourcesEqual = parsedResources.Count == reference.Resources.Count
            && reference.Resources.All(kv => parsedResources.TryGetValue(kv.Key, out var v) && string.Equals(v, kv.Value, StringComparison.Ordinal));
        bool englishEqual = parsedEnglish.Count == reference.English.Count
            && reference.English.All(kv => parsedEnglish.TryGetValue(kv.Key, out var v) && string.Equals(v, kv.Value, StringComparison.Ordinal));

        check(resourcesEqual,
            $"V14Startup UiText: Utf8JsonReader Resources matches JsonSerializer exactly ({parsedResources.Count}/{reference.Resources.Count})");
        check(englishEqual,
            $"V14Startup UiText: Utf8JsonReader English matches JsonSerializer exactly ({parsedEnglish.Count}/{reference.English.Count})");

        // 3. Verify UTF-8 BOM handling works cleanly.
        byte[] withBom = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("""{"Resources":{"A":"甲"},"English":{"甲":"Alpha"}}""")];
        var bomRes = UiText.ParseSectionFromUtf8(withBom, "Resources");
        var bomEng = UiText.ParseSectionFromUtf8(withBom, "English");
        check(bomRes.GetValueOrDefault("A") == "甲" && bomEng.GetValueOrDefault("甲") == "Alpha",
            "V14Startup UiText: Utf8JsonReader strips UTF-8 BOM cleanly");
    }

    private static void CheckDeferredStartupStoresBehavioralParity(Action<bool, string> check)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"wa_v14_startup_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            // Seed persisted state for OverrideStore, ThemeCacheStore, and VisualStyleIndex.
            string sampleImg = Path.Combine(tempRoot, "sample.jpg");
            File.WriteAllBytes(sampleImg, [0xFF, 0xD8, 0xFF, 0xD9]);

            var seedOverride = new WallpaperThemeOverrideStore(tempRoot);
            seedOverride.Set("workshop:12345", new WallpaperThemeOverride { Mode = ThemePreference.Dark, Accent = "33AAFF" });

            using (var seedCache = new WallpaperThemeCacheStore(tempRoot, seedOverride.Contains))
            {
                _ = seedCache.PutImageMetadata(
                    "workshop:12345",
                    sampleImg,
                    1920,
                    1080,
                    16d / 9,
                    new ThemePalette("33AAFF", null, IsNeutral: false),
                    ThemeFraming.Default,
                    "Sample");
            }

            var seedVisual = new VisualStyleIndex(tempRoot);
            seedVisual.UpsertBatch([
                new KeyValuePair<string, VisualStyleEntry>(
                    "workshop:12345",
                    new VisualStyleEntry
                    {
                        AnalyzerVersion = VisualStyleIndex.CurrentAnalyzerVersion,
                        PreviewWriteTicks = 100,
                        PreviewLength = 4,
                        ColorTones = ["blue"],
                        Brightness = "dark",
                        Complexity = "clean",
                        StyleScales = ["anime"]
                    })
            ], save: true);

            // 1. WallpaperThemeOverrideStore(deferLoad: true) must NOT read disk in ctor, then load seamlessly on first access.
            var deferredOverride = new WallpaperThemeOverrideStore(tempRoot, deferLoad: true);
            check(!deferredOverride.IsLoaded,
                "V14Startup OverrideStore: deferLoad=true skips synchronous disk read in constructor");
            var loadedOverride = deferredOverride.Get("workshop:12345");
            check(deferredOverride.IsLoaded && loadedOverride?.Accent == "33AAFF" && deferredOverride.Count == 1,
                "V14Startup OverrideStore: lazy load restores persisted overrides on first read");

            // 2. WallpaperThemeCacheStore(deferLoad: true) skips disk read in ctor and preserves disk on idle Dispose().
            using (var untouchedCache = new WallpaperThemeCacheStore(tempRoot, deferredOverride.Contains, deferLoad: true))
            {
                check(!untouchedCache.IsLoaded,
                    "V14Startup ThemeCacheStore: deferLoad=true skips synchronous LoadAndReconcile in constructor");
            }

            using (var deferredCache = new WallpaperThemeCacheStore(tempRoot, deferredOverride.Contains, deferLoad: true))
            {
                check(!deferredCache.IsLoaded,
                    "V14Startup ThemeCacheStore: fresh deferred instance starts unloaded");
                deferredCache.EnsureLoaded();
                check(deferredCache.IsLoaded
                    && deferredCache.Count == 1
                    && deferredCache.TryGetValid("workshop:12345", null, null, out var entry, out _)
                    && entry.DisplayTitle == "Sample",
                    "V14Startup ThemeCacheStore: EnsureLoaded restores persisted cache entries intact");
            }

            // 3. VisualStyleIndex(deferLoad: true) skips disk read in ctor and supports concurrent EnsureLoaded + reads.
            var deferredVisual = new VisualStyleIndex(tempRoot, deferLoad: true);
            check(!deferredVisual.IsLoaded,
                "V14Startup VisualStyleIndex: deferLoad=true skips synchronous disk read in constructor");
            var parallelTasks = Enumerable.Range(0, 4)
                .Select(_ => Task.Run(() =>
                {
                    deferredVisual.EnsureLoaded();
                    return deferredVisual.Snapshot().Count;
                }))
                .ToArray();
            Task.WaitAll(parallelTasks);
            check(deferredVisual.IsLoaded
                && parallelTasks.All(t => t.Result == 1)
                && deferredVisual.TryGet("workshop:12345", out var vEntry)
                && vEntry.Brightness == "dark",
                "V14Startup VisualStyleIndex: concurrent EnsureLoaded restores persisted entries cleanly");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void CheckNonBlockingUsageTrackerSystemHooks(Action<bool, string> check)
    {
        if (!OperatingSystem.IsWindows()) return;

        string tempRoot = Path.Combine(Path.GetTempPath(), $"wa_v14_usage_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            // 1. Non-blocking startup ctor returns fast and hooks still register asynchronously.
            var sw = Stopwatch.StartNew();
            using (var tracker = new WallpaperUsageTracker(
                tempRoot,
                enableSystemHooks: true,
                enableBackgroundTimer: false,
                waitForSystemHooksReady: false))
            {
                sw.Stop();
                check(sw.ElapsedMilliseconds < 500,
                    $"V14Startup UsageTracker: waitForSystemHooksReady=false returns without blocking ({sw.ElapsedMilliseconds} ms)");

                var deadline = Stopwatch.StartNew();
                bool registered = false;
                while (deadline.ElapsedMilliseconds < 2500)
                {
                    if (tracker.GetStatus().SystemHooksRegistered)
                    {
                        registered = true;
                        break;
                    }
                    Thread.Sleep(15);
                }
                check(registered,
                    "V14Startup UsageTracker: async Win32 session/power hooks complete registration on background thread");
            }

            // 2. Rapid create + immediate Dispose (race before HWND creation) must never throw or deadlock.
            for (int i = 0; i < 12; i++)
            {
                using var rapid = new WallpaperUsageTracker(
                    tempRoot,
                    enableSystemHooks: true,
                    enableBackgroundTimer: false,
                    waitForSystemHooksReady: false);
            }
            check(true, "V14Startup UsageTracker: 12 rapid non-blocking create/dispose cycles completed cleanly");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private sealed record FakeWorkshopCard(ulong Id, string Title, bool Installed, long SizeBytes);

    private static void CheckWorkshopVisibleItemsIncrementalSync(Action<bool, string> check)
    {
        var page = Enumerable.Range(1, 30)
            .Select(i => new FakeWorkshopCard((ulong)(1000 + i), $"Item {i}", Installed: i % 4 == 0, SizeBytes: i * 1024L * 1024L))
            .ToList();

        var visible = new ObservableCollection<FakeWorkshopCard>(page);
        var stamps = page.Select(c => (c.Id, c.Title, c.Installed, c.SizeBytes)).ToList();
        var events = new List<NotifyCollectionChangedAction>();
        visible.CollectionChanged += (_, e) => events.Add(e.Action);

        // Toggle HideInstalled ON: removes 7 installed items without Reset, preserving all 23 surviving cards.
        var hiddenInstalled = page.Where(c => !c.Installed).ToList();
        var resHide = GalleryCollectionSync.Sync(
            visible,
            stamps,
            hiddenInstalled,
            static c => c.Id.ToString(CultureInfo.InvariantCulture),
            static c => (c.Id, c.Title, c.Installed, c.SizeBytes));

        check(!resHide.RequiresReset
            && resHide.Removed == 7 && resHide.Inserted == 0 && resHide.Moved == 0 && resHide.Replaced == 0
            && !events.Contains(NotifyCollectionChangedAction.Reset)
            && visible.Select(c => c.Id).SequenceEqual(hiddenInstalled.Select(c => c.Id)),
            "V14Startup WorkshopSync: HideInstalled ON removes only installed cards with 0 Reset events");

        // Toggle HideInstalled OFF: re-inserts 7 items in-place without Reset.
        events.Clear();
        var resShow = GalleryCollectionSync.Sync(
            visible,
            stamps,
            page,
            static c => c.Id.ToString(CultureInfo.InvariantCulture),
            static c => (c.Id, c.Title, c.Installed, c.SizeBytes));

        check(!resShow.RequiresReset
            && resShow.Inserted == 7 && resShow.Removed == 0 && resShow.Moved == 0 && resShow.Replaced == 0
            && !events.Contains(NotifyCollectionChangedAction.Reset)
            && visible.Select(c => c.Id).SequenceEqual(page.Select(c => c.Id)),
            "V14Startup WorkshopSync: HideInstalled OFF re-inserts only hidden cards with 0 Reset events");
    }

    private static void CheckStartupAndSecondaryWindowHotPathGuards(Action<bool, string> check)
    {
        string repoRoot = CheckTestHelpers.RequireRepoRoot();
        string appSrc = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "App.xaml.cs"));
        string themeSrc = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "ThemeService.cs"));
        string wsCardsSrc = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "WorkshopBrowserWindow.Cards.cs"));
        string wsQueueSrc = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "WorkshopBrowserWindow.Queue.cs"));
        string biliWheelSrc = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "BilibiliHarvestWindow.Wheel.cs"));

        int onLaunchedIdx = appSrc.IndexOf("protected override async void OnLaunched", StringComparison.Ordinal);
        int trayBranchIdx = appSrc.IndexOf("if (trayStart)", onLaunchedIdx > 0 ? onLaunchedIdx : 0, StringComparison.Ordinal);
        int activateIdx = appSrc.IndexOf("window.Activate();", onLaunchedIdx > 0 ? onLaunchedIdx : 0, StringComparison.Ordinal);
        int deferredHookIdx = appSrc.IndexOf("InitializeUsageAndVaultHooks();", activateIdx > 0 ? activateIdx : 0, StringComparison.Ordinal);
        string preBranchOnLaunched = (onLaunchedIdx > 0 && trayBranchIdx > onLaunchedIdx)
            ? appSrc[onLaunchedIdx..trayBranchIdx]
            : "";

        check(onLaunchedIdx > 0 && activateIdx > onLaunchedIdx && deferredHookIdx > activateIdx
            && !preBranchOnLaunched.Contains("InitializeUsageAndVaultHooks();", StringComparison.Ordinal)
            && appSrc.Contains("bool followWallpaper = ThemeService.Active.Persisted.FollowWallpaper;", StringComparison.Ordinal),
            "V14Startup Guard: App.OnLaunched defers usage/vault/FX hooks past Activate() and gates PrepareStartupFollow stores on FollowWallpaper");

        check(themeSrc.Contains("if (IsPackagedProcess())", StringComparison.Ordinal),
            "V14Startup Guard: ThemeService avoids unpackaged HighContrastChanged first-chance COMException");

        check(wsCardsSrc.Contains("GalleryCollectionSync.Sync(", StringComparison.Ordinal)
            && !wsCardsSrc.Contains("var metaParts = new List<string>(2);", StringComparison.Ordinal),
            "V14Startup Guard: WorkshopBrowserWindow uses GalleryCollectionSync in RebuildVisibleItems and avoids per-card List allocation");

        check(wsQueueSrc.Contains("_diskSpaceProbeEpoch", StringComparison.Ordinal)
            && wsQueueSrc.Contains("new DriveInfo(root)", StringComparison.Ordinal),
            "V14Startup Guard: WorkshopBrowserWindow offloads DriveInfo probe off the UI thread");

        check(biliWheelSrc.Contains("_wheelSlotByIndex.Clear();", StringComparison.Ordinal)
            && !biliWheelSrc.Contains("new HashSet<int>(neededCount)", StringComparison.Ordinal)
            && !biliWheelSrc.Contains("new Dictionary<int, WheelSlotView>(neededCount)", StringComparison.Ordinal)
            && biliWheelSrc.Contains("if (slot.LastIsSelected != isSelected)", StringComparison.Ordinal),
            "V14Startup Guard: BilibiliHarvestWindow RenderWheelFrame reuses scratch buffers and dirty-checks TextBlock layout writes");
    }
}
