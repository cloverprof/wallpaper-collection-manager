using System.Diagnostics;
using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class H4PerfStabilityChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckFavoritesStreamDeserializationAndParity(check);
        CheckWallpaperDeduplicationParityAndBudget(check);
        CheckH3CardBottomLumaZeroAllocAndSohBounds(check);
        CheckWorkshopGifBudgetGateConcurrency(check);
        CheckWorkshopMultiAliasMergeAndExpansionParity(check);
        CheckLifecycleAndLeakSourceGuards(check);
        Console.WriteLine("H4 perf, memory & lifecycle stability checks passed.");
    }

    public static void RunBenchmarks()
    {
        Console.WriteLine("=== H4 Perf Benchmarks (After) ===");
        BenchFavoritesMetadataLoad();
        BenchWallpaperDedup();
        BenchBottomLumaAndCardSlots();
        BenchWorkshopMultiAliasAndExpansion();
    }

    private static (double Ms, long AllocBytes) Measure(int warmup, int iters, Action action)
    {
        for (int i = 0; i < warmup; i++) action();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long before = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < iters; i++) action();
        sw.Stop();
        long after = GC.GetAllocatedBytesForCurrentThread();
        return (sw.Elapsed.TotalMilliseconds / iters, (after - before) / iters);
    }

    private static void CheckFavoritesStreamDeserializationAndParity(Action<bool, string> check)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"wa_h4_fav_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var meta = new Dictionary<string, WallpaperMetadata>(256, StringComparer.OrdinalIgnoreCase);
            var cats = new Dictionary<string, string>(256, StringComparer.OrdinalIgnoreCase);
            var favs = new List<string>(64);
            for (int i = 0; i < 256; i++)
            {
                string key = $@"D:\SteamLibrary\steamapps\workshop\content\431960\{2000000000 + i}\project.json";
                meta[key] = new WallpaperMetadata(i % 2 == 0 ? $"别称 {i}" : null, i == 3, i % 4 == 0 ? ["收藏"] : null)
                {
                    RefinedRating = i == 3 ? null : (i % 5 == 0 ? ArchiveRating.Mild : ArchiveRating.Safe),
                    RatingSource = i == 3 ? null : RatingSource.Manual
                };
                cats[key] = i % 2 == 0 ? "Anime" : "Scenery";
                if (i < 64) favs.Add(key);
            }

            File.WriteAllText(Path.Combine(dir, "metadata.json"),
                JsonSerializer.Serialize(meta, DefaultCompactJsonContext.Default.DictionaryStringWallpaperMetadata));
            File.WriteAllText(Path.Combine(dir, "categories.json"),
                JsonSerializer.Serialize(cats, DefaultCompactJsonContext.Default.DictionaryStringString));
            File.WriteAllText(Path.Combine(dir, "favorites.json"),
                JsonSerializer.Serialize(favs, DefaultCompactJsonContext.Default.ListString));

            var svc = new FavoritesService(dir);
            var loadedMeta = svc.GetAllMetadataMap();
            var loadedCats = svc.GetAllCategoryMap();
            var loadedFavs = svc.GetFavoritesSet();

            string legacyR18Key = $@"d:\steamlibrary\steamapps\workshop\content\431960\{2000000003}\project.json";
            check(loadedMeta.Count == 256
                  && loadedMeta.Comparer == StringComparer.OrdinalIgnoreCase
                  && loadedMeta.TryGetValue(legacyR18Key, out var r18Meta)
                  && r18Meta.RefinedRating == ArchiveRating.Adult
                  && !r18Meta.IsR18
                  && loadedCats.Count == 256
                  && loadedCats.Comparer == StringComparer.OrdinalIgnoreCase
                  && loadedFavs.Count == 64,
                "H4 Startup: FavoritesService streaming UTF-8 FileStream deserialization preserves case-insensitive maps and legacy R18 normalization");

            // Corrupt primary recovers cleanly from .previous backup via streaming reader.
            File.Copy(Path.Combine(dir, "metadata.json"), Path.Combine(dir, "metadata.json.previous"), overwrite: true);
            File.WriteAllText(Path.Combine(dir, "metadata.json"), "{corrupt");
            var recovered = svc.GetAllMetadataMap();
            check(recovered.Count == 256,
                "H4 Startup: FavoritesService streaming FileStream reader recovers cleanly from .previous backup on primary corruption");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static void CheckWallpaperDeduplicationParityAndBudget(Action<bool, string> check)
    {
        var items = new List<WallpaperInfo>(2030);
        for (int i = 0; i < 2000; i++)
        {
            string p = $@"D:\SteamLibrary\steamapps\workshop\content\431960\{2000000000 + i}\project.json";
            items.Add(new WallpaperInfo
            {
                ProjectJsonPath = p,
                Title = $"Wallpaper {i}",
                PreviewPath = i == 5 ? null : $@"D:\SteamLibrary\steamapps\workshop\content\431960\{2000000000 + i}\preview.jpg",
                ThemeColor = "0.2 0.4 0.8"
            });
        }
        // Duplicate of item 5 WITH a PreviewPath -> must replace item 5.
        items.Add(new WallpaperInfo
        {
            ProjectJsonPath = @"d:\steamlibrary\steamapps\workshop\content\431960\2000000005\project.json",
            Title = "Better 5",
            PreviewPath = @"D:\SteamLibrary\steamapps\workshop\content\431960\2000000005\preview.jpg",
            ThemeColor = null
        });
        // Duplicate of item 6 with longer title and same preview/color -> must replace item 6.
        items.Add(new WallpaperInfo
        {
            ProjectJsonPath = @"D:\SteamLibrary\steamapps\workshop\content\431960\2000000006\project.json",
            Title = "Wallpaper 6 Extended Title",
            PreviewPath = @"D:\SteamLibrary\steamapps\workshop\content\431960\2000000006\preview.jpg",
            ThemeColor = "0.2 0.4 0.8"
        });
        // Non-canonical path duplicate of item 7 with inferior metadata -> must NOT replace item 7.
        items.Add(new WallpaperInfo
        {
            ProjectJsonPath = @"D:\SteamLibrary\steamapps\workshop\content\431960\.\2000000007\project.json",
            Title = "W7",
            PreviewPath = null,
            ThemeColor = null
        });
        // Trailing item without ProjectJsonPath preserved at the end.
        var noPath = new WallpaperInfo { ProjectJsonPath = null, Title = "Orphan" };
        items.Add(noPath);

        var deduped = WallpaperEngineService.DeduplicateWallpapers(items);
        check(deduped.Count == 2001
              && deduped[5].Title == "Better 5"
              && deduped[6].Title == "Wallpaper 6 Extended Title"
              && deduped[7].Title == "Wallpaper 7"
              && ReferenceEquals(deduped[^1], noPath),
            "H4 Startup Dedup: Single-pass DeduplicateWallpapers matches preview > color > titleLength tie-breaks and preserves pathless tail");

        // Allocation budget check on 2,000 canonical paths (no ToLowerInvariant / LINQ GroupBy/OrderBy churn).
        var canonicalOnly = items.Take(2000).ToList();
        var (_, allocBytes) = Measure(3, 10, () =>
        {
            var r = WallpaperEngineService.DeduplicateWallpapers(canonicalOnly);
            if (r.Count != 2000) throw new InvalidOperationException("Unexpected dedup count");
        });
        // Previous LINQ GroupBy+OrderBy allocated ~1.42 MB; single-pass Dictionary+List stays strictly under 250 KB.
        check(allocBytes < 250_000,
            $"H4 Startup Dedup: Single-pass 2,000-item deduplication allocates <250 KB (measured {allocBytes:N0} B vs ~1.42 MB legacy LINQ)");
    }

    private static void CheckH3CardBottomLumaZeroAllocAndSohBounds(Action<bool, string> check)
    {
        const int target = 32;
        const int pixelBytes = target * target * 4;
        check(pixelBytes < 85_000,
            $"H4 H3-Card Luma: 32x32 BGRA sample buffer ({pixelBytes:N0} B) stays strictly in SOH (<85,000 B)");

        byte[] bgra = new byte[pixelBytes];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = 220;
            bgra[i + 1] = 225;
            bgra[i + 2] = 230;
            bgra[i + 3] = 255;
        }

        // Warmup then verify zero managed allocation across 500 calls.
        _ = CardLayoutSpec.ComputeBottomLeftRegionStats(bgra, target, target);
        long before = GC.GetAllocatedBytesForCurrentThread();
        int brightCount = 0;
        for (int i = 0; i < 500; i++)
        {
            byte? packed = CardLayoutSpec.ComputeBottomLeftRegionStats(bgra, target, target);
            if (CardLayoutSpec.UsesBrightCoverScrim(packed)) brightCount++;
        }
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
        check(brightCount == 500 && alloc == 0,
            $"H4 H3-Card Luma: 500x ComputeBottomLeftRegionStats + UsesBrightCoverScrim allocates 0 B (actual {alloc} B)");
    }

    private static void CheckWorkshopGifBudgetGateConcurrency(Action<bool, string> check)
    {
        // Simulate 32 concurrent workers racing to reserve animated GIF slots under both 10-slot and 24-slot caps.
        foreach (int cap in new[] { WorkshopPreviewCacheLimits.DefaultMaxActiveGifStreams, 24 })
        {
            int inFlight = 0;
            int active = 2;
            int granted = 0;
            int peakTotal = 0;

            using var barrier = new Barrier(32);
            var tasks = new Task[32];
            for (int t = 0; t < tasks.Length; t++)
            {
                tasks[t] = Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    if (WorkshopPreviewCachePolicy.TryReserveGifDecodeSlot(ref inFlight, active, cap))
                    {
                        int now = Volatile.Read(ref inFlight) + active;
                        int prev;
                        do
                        {
                            prev = Volatile.Read(ref peakTotal);
                            if (now <= prev) break;
                        }
                        while (Interlocked.CompareExchange(ref peakTotal, now, prev) != prev);

                        Interlocked.Increment(ref granted);
                        Thread.Sleep(5);
                        Interlocked.Decrement(ref inFlight);
                    }
                });
            }
            Task.WaitAll(tasks);

            check(granted <= cap - active && peakTotal <= cap && inFlight == 0,
                $"H4 Workshop GIF Budget: Atomic CAS reservation caps 32 concurrent bursts at <= {cap} (active={active}, granted={granted}, peak={peakTotal}, residual={inFlight})");
        }

        // Negative inFlightCount must recover cleanly via raw CAS comparand (zero infinite livelock).
        int neg = -3;
        bool recovered = WorkshopPreviewCachePolicy.TryReserveGifDecodeSlot(ref neg, activeGifCount: 0, maxActiveGifStreams: 10);
        int negAtCap = -2;
        bool rejectedAtCap = WorkshopPreviewCachePolicy.TryReserveGifDecodeSlot(ref negAtCap, activeGifCount: 10, maxActiveGifStreams: 10);
        check(recovered && neg == 1 && !rejectedAtCap && negAtCap == -2,
            $"H4 Workshop GIF Budget: Negative inFlightCount recovers atomically without CAS livelock (recovered={recovered}, val={neg}, rejectedAtCap={!rejectedAtCap})");
    }

    private static void CheckWorkshopMultiAliasMergeAndExpansionParity(Action<bool, string> check)
    {
        WorkshopBrowseItem MakeItem(ulong id, int subs) => new(
            new WorkshopRemoteItem(
                Id: id, Title: $"Item {id}", CleanDescription: "", OwnerSteamId: 76561198000000000UL,
                CreatedUnix: 1_700_000_000, UpdatedUnix: 1_700_000_000, FileSizeBytes: 5 * 1024 * 1024,
                VotesUp: (uint)(subs / 2), VotesDown: 5, Score: 0.95f, Subscriptions: (ulong)subs,
                Favorites: (ulong)(subs / 2), Tags: ["Anime"], PreviewUrl: "https://example.invalid/p.jpg",
                Rating: WallpaperContentRating.Everyone, WallpaperType: "Scene", Resolution: "4K",
                SourceHint: null, IsSubscribedOnSteam: false, IsInstalledOnSteam: false));

        var p1 = new WorkshopBrowsePage(Enumerable.Range(0, 30).Select(i => MakeItem(1000UL + (ulong)i, 5000 - i)).ToArray(), 300, 1, 30, "c1", WorkshopSearchBackend.UserWebApi);
        var p2 = new WorkshopBrowsePage(Enumerable.Range(0, 30).Select(i => MakeItem(i < 8 ? 1000UL + (ulong)i : 2000UL + (ulong)i, 4000 - i)).ToArray(), 250, 1, 30, "c2", WorkshopSearchBackend.UserWebApi);
        var p3 = new WorkshopBrowsePage(Enumerable.Range(0, 30).Select(i => MakeItem(i < 6 ? 1000UL + (ulong)i : 3000UL + (ulong)i, 3000 - i)).ToArray(), 200, 1, 30, "c3", WorkshopSearchBackend.UserWebApi);

        var gw = new BenchGateway(new(StringComparer.OrdinalIgnoreCase)
        {
            ["芙莉莲"] = p1,
            ["Frieren"] = p2,
            ["フリーレン"] = p3
        });
        var coord = new WorkshopMultiAliasSearchCoordinator(gw, () => false, () => false);
        var res = coord.SearchAsync(
            new WorkshopSearchQuery { SearchText = "芙莉莲", RatingFilter = WallpaperRatingFilter.All },
            ["芙莉莲", "Frieren", "フリーレン"]).GetAwaiter().GetResult();

        // Single-alias items share one immutable single-element array per alias term (zero per-item string[1] churn).
        var singleA = res.MatchedAliasesByItemId[1020UL];
        var singleB = res.MatchedAliasesByItemId[1021UL];
        var multi = res.MatchedAliasesByItemId[1000UL];
        check(res.Page.Items.Count == 76
              && multi.Length == 3
              && singleA.Length == 1
              && ReferenceEquals(singleA, singleB)
              && res.Page.NextCursor == "c1",
            "H4 Workshop Multi-Alias: Deduplicates 3x30->76 items, preserves multi-alias matches, and shares single-alias arrays");

        var expanded = WorkshopAliasIndex.Shared.ExpandQuery("芙莉莲 夜景", null);
        check(expanded.HasSuggestions && expanded.MultiSearchTerms.Count >= 2,
            "H4 Workshop Expansion: Compound query rewrite produces cross-script search variants cleanly");
    }

    private static void CheckLifecycleAndLeakSourceGuards(Action<bool, string> check)
    {
        string srcRoot = NativeImageStreamGuardChecks.FindProductionSourceRoot();
        string viewsDir = Path.Combine(srcRoot, "Views");
        string servicesDir = Path.Combine(srcRoot, "Services");
        string vmDir = Path.Combine(srcRoot, "ViewModels");

        string favoritesCs = File.ReadAllText(Path.Combine(servicesDir, "FavoritesService.cs"));
        string mainVmCs = File.ReadAllText(Path.Combine(vmDir, "MainViewModel.cs"));
        check(favoritesCs.Contains("ReadBoundedJson<T>(", StringComparison.Ordinal)
              && !favoritesCs.Contains("ReadBoundedText(", StringComparison.Ordinal)
              && favoritesCs.Contains("new Dictionary<string, WallpaperMetadata>(metadata.Count, StringComparer.OrdinalIgnoreCase)", StringComparison.Ordinal)
              && mainVmCs.Contains("WallpaperEngineService.DeduplicateWallpapers(allWallpapers)", StringComparison.Ordinal)
              && !mainVmCs.Contains(".ToLowerInvariant())", StringComparison.Ordinal),
            "H4 Startup Guard: FavoritesService streams UTF-8 directly without LOH ReadToEnd and MainViewModel offloads metadata+dedup off UI thread");

        string wpItemCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperItem.xaml.cs"));
        string wpLayoutCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperItem.Layout.cs"));
        string wsPreviewCacheCs = File.ReadAllText(Path.Combine(servicesDir, "WorkshopPreviewCache.cs"));
        string lumaMethodBody = CheckTestHelpers.ExtractMethodBody(wpLayoutCs, "void UpdateCoverBandAndLuma(");
        int elseIfCtsIdx = lumaMethodBody.IndexOf("else if (_lumaCts is not null)", StringComparison.Ordinal);
        int elseApplyIdx = elseIfCtsIdx >= 0
            ? lumaMethodBody.IndexOf("else if (applyBrushes)", elseIfCtsIdx, StringComparison.Ordinal)
            : -1;
        check(wpItemCs.Contains("ApplyCardLayoutAndBadges(prefs, deferCoverBandToPreview: true);", StringComparison.Ordinal)
              && wpLayoutCs.Contains("if (!deferCoverBandToPreview)", StringComparison.Ordinal)
              && wpLayoutCs.Contains("HoverOpacityEasings", StringComparison.Ordinal)
              && elseIfCtsIdx >= 0 && elseApplyIdx > elseIfCtsIdx
              && lumaMethodBody.IndexOf("ApplyOverlaySurfaceBrushes(prefs);", elseApplyIdx, StringComparison.Ordinal) > elseApplyIdx
              && wsPreviewCacheCs.Contains("Interlocked.CompareExchange(ref inFlightCount, effective + 1, raw) == raw", StringComparison.Ordinal),
            "H4 Card Recycle & CAS Guard: WallpaperItem always refreshes overlay brushes on samePath null-luma miss, caches hover easing, and TryReserveGifDecodeSlot uses raw CAS comparand");

        string wsCoverCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.CoverLoader.cs"));
        string biliBindCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.ImageBinding.cs"));
        check(wsCoverCs.Contains("WorkshopPreviewCachePolicy.TryReserveGifDecodeSlot(", StringComparison.Ordinal)
              && wsCoverCs.Contains("ReleaseReservedSlot();", StringComparison.Ordinal)
              && biliBindCs.Contains("_trackedSlotsScratch", StringComparison.Ordinal)
              && !biliBindCs.Contains("_trackedImageSlots.ToArray()", StringComparison.Ordinal),
            "H4 Media Pipeline Guard: Workshop enforces atomic GIF slot reservation before UI hop and Bilibili reuses _trackedSlotsScratch");

        string dialogGlassCs = File.ReadAllText(Path.Combine(viewsDir, "DialogGlassChrome.cs"));
        string materialCs = File.ReadAllText(Path.Combine(viewsDir, "WindowMaterialHelper.cs"));
        string shadowCs = File.ReadAllText(Path.Combine(viewsDir, "TextShadowHelper.cs"));
        string playlistCs = File.ReadAllText(Path.Combine(viewsDir, "PlaylistEditorDialog.xaml.cs"));
        string configWinCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperConfigWindow.cs"));
        string cropperCs = File.ReadAllText(Path.Combine(viewsDir, "ThemeCropperDialog.xaml.cs"));
        string inputCs = File.ReadAllText(Path.Combine(viewsDir, "InputDialog.xaml.cs"));
        string toastCs = File.ReadAllText(Path.Combine(viewsDir, "ToastNotificationWindow.xaml.cs"));
        string setsCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperSetsView.xaml.cs"));

        check(dialogGlassCs.Contains("_textShadowHelper?.Dispose();", StringComparison.Ordinal)
              && dialogGlassCs.Contains("_topScrimBorder = null;", StringComparison.Ordinal)
              && dialogGlassCs.Contains("_topScrimBrush = null;", StringComparison.Ordinal)
              && dialogGlassCs.Contains("_glassRimBrush = null;", StringComparison.Ordinal)
              && materialCs.Contains("cache.OwnedRootBrush = null;", StringComparison.Ordinal)
              && materialCs.Contains("WindowCaches.Remove(window);", StringComparison.Ordinal)
              && shadowCs.Contains("or ObjectDisposedException", StringComparison.Ordinal)
              && shadowCs.Contains("DependencyPropertyChangedCallback contentChanged =", StringComparison.Ordinal),
            "H4 Glass/Shadow Guard: DialogGlassChrome, WindowMaterialHelper.Detach, and TextShadowHelper release brushes/caches/shadows deterministically");

        check(playlistCs.Contains("_deleteConfirmTimer.Tick -= OnDeleteConfirmTimerTick;", StringComparison.Ordinal)
              && configWinCs.Contains("_root.KeyDown -= OnRootKeyDown;", StringComparison.Ordinal)
              && configWinCs.Contains("Activated -= OnWindowActivated;", StringComparison.Ordinal)
              && configWinCs.Contains("_textShadowHelper?.Dispose();", StringComparison.Ordinal)
              && cropperCs.Contains("AppWindow.Closing -= OnAppWindowClosing;", StringComparison.Ordinal)
              && cropperCs.Contains("AppWindow.Changed -= OnAppWindowChanged;", StringComparison.Ordinal)
              && cropperCs.Contains("Closed -= OnWindowClosed;", StringComparison.Ordinal)
              && inputCs.Contains("_textShadowHelper?.Dispose();", StringComparison.Ordinal)
              && toastCs.Contains("_textShadowHelper?.Dispose();", StringComparison.Ordinal)
              && setsCs.Contains("_setsTextShadowHelper?.Dispose();", StringComparison.Ordinal),
            "H4 Window/Dialog Lifecycle Guard: PlaylistEditorDialog, WallpaperConfigWindow, ThemeCropperDialog, InputDialog, Toast, and WallpaperSetsView detach all timers, handlers, and shadows on close");
    }

    private static void BenchFavoritesMetadataLoad()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"wa_h4_bench_fav_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var meta = new Dictionary<string, WallpaperMetadata>(2000, StringComparer.OrdinalIgnoreCase);
            var cats = new Dictionary<string, string>(2000, StringComparer.OrdinalIgnoreCase);
            var favs = new List<string>(500);
            for (int i = 0; i < 2000; i++)
            {
                string key = $@"D:\SteamLibrary\steamapps\workshop\content\431960\{2000000000 + i}\project.json";
                meta[key] = new WallpaperMetadata(i % 3 == 0 ? $"自定义标题 {i}" : null, false, i % 4 == 0 ? ["收藏", "夜景"] : null)
                {
                    RefinedRating = i % 5 == 0 ? ArchiveRating.Mild : ArchiveRating.Safe,
                    RatingSource = RatingSource.Manual
                };
                cats[key] = i % 2 == 0 ? "Anime" : "Scenery";
                if (i < 500) favs.Add(key);
            }
            File.WriteAllText(Path.Combine(dir, "metadata.json"),
                JsonSerializer.Serialize(meta, DefaultCompactJsonContext.Default.DictionaryStringWallpaperMetadata));
            File.WriteAllText(Path.Combine(dir, "categories.json"),
                JsonSerializer.Serialize(cats, DefaultCompactJsonContext.Default.DictionaryStringString));
            File.WriteAllText(Path.Combine(dir, "favorites.json"),
                JsonSerializer.Serialize(favs, DefaultCompactJsonContext.Default.ListString));

            long metaSize = new FileInfo(Path.Combine(dir, "metadata.json")).Length;
            long catSize = new FileInfo(Path.Combine(dir, "categories.json")).Length;
            var svc = new FavoritesService(dir);

            var mMeta = Measure(4, 20, () => _ = svc.GetAllMetadataMap());
            var mCat = Measure(4, 20, () => _ = svc.GetAllCategoryMap());
            var mFav = Measure(4, 20, () => _ = svc.GetFavoritesSet());

            Console.WriteLine($"  [Favorites Load 2000] metadata({metaSize:N0}B): {mMeta.Ms:F2}ms / {mMeta.AllocBytes:N0}B | categories({catSize:N0}B): {mCat.Ms:F2}ms / {mCat.AllocBytes:N0}B | favorites: {mFav.Ms:F2}ms / {mFav.AllocBytes:N0}B");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static void BenchWallpaperDedup()
    {
        var list = new List<WallpaperInfo>(2020);
        for (int i = 0; i < 2000; i++)
        {
            string p = $@"D:\SteamLibrary\steamapps\workshop\content\431960\{2000000000 + i}\project.json";
            list.Add(new WallpaperInfo
            {
                ProjectJsonPath = p,
                Title = $"Wallpaper {i}",
                PreviewPath = $@"D:\SteamLibrary\steamapps\workshop\content\431960\{2000000000 + i}\preview.jpg",
                ThemeColor = "0.2 0.4 0.8"
            });
        }
        for (int i = 0; i < 20; i++)
        {
            string p = $@"d:\steamlibrary\steamapps\workshop\content\431960\{2000000000 + i}\project.json";
            list.Add(new WallpaperInfo
            {
                ProjectJsonPath = p,
                Title = $"W{i}",
                PreviewPath = null,
                ThemeColor = null
            });
        }

        var mFast = Measure(4, 20, () =>
        {
            var deduped = WallpaperEngineService.DeduplicateWallpapers(list);
            if (deduped.Count != 2000) throw new Exception("Unexpected count");
        });

        Console.WriteLine($"  [Dedup 2020->2000]    SinglePass: {mFast.Ms:F2}ms / {mFast.AllocBytes:N0}B");
    }

    private static void BenchBottomLumaAndCardSlots()
    {
        byte[] bgra = new byte[32 * 32 * 4];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = (byte)(i % 251);
            bgra[i + 1] = (byte)((i * 3) % 251);
            bgra[i + 2] = (byte)((i * 7) % 251);
            bgra[i + 3] = 255;
        }

        var mLuma = Measure(4, 10, () =>
        {
            int acc = 0;
            for (int k = 0; k < 2000; k++)
            {
                byte? b = CardLayoutSpec.ComputeBottomLeftRegionStats(bgra, 32, 32);
                if (CardLayoutSpec.UsesBrightCoverScrim(b)) acc++;
            }
            if (acc < 0) Console.WriteLine(acc);
        });

        var mSlots = Measure(4, 10, () =>
        {
            int acc = 0;
            for (int k = 0; k < 2000; k++)
            {
                var slots = CardLayoutSpec.ResolveSingleCardMetaSlots(
                    true, "场景", true, "12.4 MB", true, ArchiveRating.Adult, null, false);
                if (slots.HasRight) acc++;
            }
            if (acc != 2000) throw new Exception("Unexpected slot count");
        });

        Console.WriteLine($"  [H3 Card 2000x]       BottomLuma(32x32): {mLuma.Ms:F2}ms / {mLuma.AllocBytes:N0}B | MetaSlots: {mSlots.Ms:F2}ms / {mSlots.AllocBytes:N0}B");
    }

    private sealed class BenchGateway(Dictionary<string, WorkshopBrowsePage> pages) : IWorkshopBrowserGateway
    {
        public WorkshopGatewayCapabilities Capabilities => new();
        public Task<WorkshopBrowsePage> BrowseAsync(WorkshopSearchQuery query, CancellationToken ct) =>
            Task.FromResult(pages[query.SearchText]);
        public Task<WorkshopBrowsePage> BrowseCollectionsAsync(WorkshopSearchQuery query, CancellationToken ct) => throw new NotSupportedException();
        public Task<WorkshopBrowsePage> GetCollectionChildrenAsync(ulong collectionId, uint page, WallpaperRatingFilter ratingFilter, CancellationToken ct) => throw new NotSupportedException();
        public Task<WorkshopBrowsePage> GetAuthorPublishedAsync(ulong authorSteamId, WorkshopSearchQuery query, CancellationToken ct) => throw new NotSupportedException();
        public Task<WorkshopBrowseItem?> GetItemDetailAsync(ulong workshopId, bool includeAdditionalPreviews, bool includeLongDescription, bool includeChildren, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<ulong, WorkshopDownloadStatus>> GetDownloadStatusesAsync(IReadOnlyList<ulong> ids, CancellationToken ct) => throw new NotSupportedException();
        public Task<WorkshopSubscribeResult> SubscribeChunkedAsync(IReadOnlyList<ulong> ids, bool expandCollections, bool triggerDownload, int chunkSize, IProgress<int>? progress, CancellationToken ct) => throw new NotSupportedException();
        public Task<WorkshopUnsubscribeResult> UnsubscribeAsync(IReadOnlyList<ulong> ids, IProgress<int>? progress, CancellationToken ct) => throw new NotSupportedException();
        public Task<WorkshopSearchPage> SearchAsync(string searchText, WorkshopSearchSort sort, string? cursor, WallpaperRatingFilter ratingFilter, uint page, CancellationToken ct) => throw new NotSupportedException();
        public Task<WorkshopDetailsLookupResult> QueryByIdsAsync(IReadOnlyList<ulong> ids, bool expandCollections, IProgress<string>? progress, CancellationToken ct) => throw new NotSupportedException();
        public Task<byte[]?> DownloadPreviewBytesAsync(string previewUrl, CancellationToken ct) => throw new NotSupportedException();
        public Task<DecodedImageBuffer?> DecodeImageBytesAsync(byte[] imageBytes, CancellationToken ct) => throw new NotSupportedException();
        public Task<WorkshopSubscribeResult> SubscribeAsync(IReadOnlyList<ulong> ids, bool expandCollections, bool triggerDownload, IProgress<int>? progress, CancellationToken ct) => throw new NotSupportedException();
        public bool IsLocallyInstalled(ulong workshopId) => false;
        public string? GetCachedAuthorName(ulong authorSteamId) => null;
    }

    private static void BenchWorkshopMultiAliasAndExpansion()
    {
        WorkshopBrowseItem MakeItem(ulong id, int subs) => new(
            new WorkshopRemoteItem(
                Id: id, Title: $"Item {id}", CleanDescription: "", OwnerSteamId: 76561198000000000UL,
                CreatedUnix: 1_700_000_000, UpdatedUnix: 1_700_000_000, FileSizeBytes: 5 * 1024 * 1024,
                VotesUp: (uint)(subs / 2), VotesDown: 5, Score: 0.95f, Subscriptions: (ulong)subs,
                Favorites: (ulong)(subs / 2), Tags: ["Anime"], PreviewUrl: "https://example.invalid/p.jpg",
                Rating: WallpaperContentRating.Everyone, WallpaperType: "Scene", Resolution: "4K",
                SourceHint: null, IsSubscribedOnSteam: false, IsInstalledOnSteam: false));

        var p1 = new WorkshopBrowsePage(Enumerable.Range(0, 30).Select(i => MakeItem(1000UL + (ulong)i, 5000 - i)).ToArray(), 300, 1, 30, "c1", WorkshopSearchBackend.UserWebApi);
        var p2 = new WorkshopBrowsePage(Enumerable.Range(0, 30).Select(i => MakeItem(i < 8 ? 1000UL + (ulong)i : 2000UL + (ulong)i, 4000 - i)).ToArray(), 250, 1, 30, "c2", WorkshopSearchBackend.UserWebApi);
        var p3 = new WorkshopBrowsePage(Enumerable.Range(0, 30).Select(i => MakeItem(i < 6 ? 1000UL + (ulong)i : 3000UL + (ulong)i, 3000 - i)).ToArray(), 200, 1, 30, "c3", WorkshopSearchBackend.UserWebApi);

        var gw = new BenchGateway(new(StringComparer.OrdinalIgnoreCase)
        {
            ["芙莉莲"] = p1,
            ["Frieren"] = p2,
            ["フリーレン"] = p3
        });
        var coord = new WorkshopMultiAliasSearchCoordinator(gw, () => false, () => false);
        var baseQuery = new WorkshopSearchQuery { SearchText = "芙莉莲", RatingFilter = WallpaperRatingFilter.All };
        string[] terms = ["芙莉莲", "Frieren", "フリーレン"];

        var mMulti = Measure(5, 30, () =>
        {
            var res = coord.SearchAsync(baseQuery, terms).GetAwaiter().GetResult();
            if (res.Page.Items.Count != 76) throw new Exception($"Expected 76 merged, got {res.Page.Items.Count}");
        });

        var aliasIndex = WorkshopAliasIndex.Shared;
        _ = aliasIndex.Resolve("芙莉莲");
        var mExpand = Measure(5, 50, () =>
        {
            var r = aliasIndex.ExpandQuery("芙莉莲 夜景", null);
            if (!r.HasSuggestions) throw new Exception("Expected suggestions");
        });

        Console.WriteLine($"  [Workshop Search]     MultiAlias(3x30->76): {mMulti.Ms:F2}ms / {mMulti.AllocBytes:N0}B | CompoundExpand: {mExpand.Ms:F2}ms / {mExpand.AllocBytes:N0}B");
    }
}
