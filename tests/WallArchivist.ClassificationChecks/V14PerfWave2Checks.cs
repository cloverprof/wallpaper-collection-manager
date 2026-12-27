using System.Collections.ObjectModel;
using System.Collections.Specialized;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class V14PerfWave2Checks
{
    public static void Run(Action<bool, string> check)
    {
        CheckGallerySyncOptimalLisMoves(check);
        CheckDesktopGlassWatchPolicyAndMaterialGuards(check);
        CheckSearchCapabilityFlagsAndParity(check);
        CheckSearchHotPathZeroAllocation(check);
        CheckImageCachePathHelperAndScrollGuards(check);
        Console.WriteLine("V14 perf wave 2 checks passed.");
    }

    private sealed record SyncEntry(string Id, string Title, int Version);

    private static void CheckGallerySyncOptimalLisMoves(Action<bool, string> check)
    {
        const int n = 200;
        static List<SyncEntry> MakeBase(int count) =>
            Enumerable.Range(0, count).Select(i => new SyncEntry($"w{i:D3}", $"Title {i}", 1)).ToList();

        // 1. Single-item move from index 0 -> tail (N-1): MUST emit exactly 1 Move (fixes #25 nit where greedy emitted N-1).
        {
            var initial = MakeBase(n);
            var col = new ObservableCollection<SyncEntry>(initial);
            var stamps = initial.Select(e => (e.Title, e.Version)).ToList();
            var actions = new List<NotifyCollectionChangedAction>();
            col.CollectionChanged += (_, e) => actions.Add(e.Action);

            var next = initial.Skip(1).Append(initial[0]).ToList();
            var res = GalleryCollectionSync.Sync(col, stamps, next, e => e.Id, e => (e.Title, e.Version));

            check(!res.RequiresReset
                && res.Moved <= 1 && res.Moved == 1
                && res.Removed == 0 && res.Inserted == 0 && res.Replaced == 0
                && actions.Count == 1 && actions[0] == NotifyCollectionChangedAction.Move
                && col.Select(e => e.Id).SequenceEqual(next.Select(e => e.Id))
                && stamps.SequenceEqual(next.Select(e => (e.Title, e.Version))),
                $"V14W2 GallerySync: Move index 0 -> tail (N={n}) emits exactly 1 Move (got {res.Moved} moves, {actions.Count} events)");
        }

        // 2. Single-item move from tail (N-1) -> index 0: MUST emit exactly 1 Move.
        {
            var initial = MakeBase(n);
            var col = new ObservableCollection<SyncEntry>(initial);
            var stamps = initial.Select(e => (e.Title, e.Version)).ToList();
            var actions = new List<NotifyCollectionChangedAction>();
            col.CollectionChanged += (_, e) => actions.Add(e.Action);

            var next = new List<SyncEntry>(n) { initial[^1] };
            next.AddRange(initial.Take(n - 1));
            var res = GalleryCollectionSync.Sync(col, stamps, next, e => e.Id, e => (e.Title, e.Version));

            check(!res.RequiresReset
                && res.Moved <= 1 && res.Moved == 1
                && res.Removed == 0 && res.Inserted == 0 && res.Replaced == 0
                && actions.Count == 1 && actions[0] == NotifyCollectionChangedAction.Move
                && col.Select(e => e.Id).SequenceEqual(next.Select(e => e.Id))
                && stamps.SequenceEqual(next.Select(e => (e.Title, e.Version))),
                $"V14W2 GallerySync: Move tail -> index 0 (N={n}) emits exactly 1 Move (got {res.Moved} moves, {actions.Count} events)");
        }

        // 3. Move index 0 -> tail WITH stamp mutation -> 1 Move + 1 Replace, zero Reset.
        {
            var initial = MakeBase(n);
            var col = new ObservableCollection<SyncEntry>(initial);
            var stamps = initial.Select(e => (e.Title, e.Version)).ToList();
            var actions = new List<NotifyCollectionChangedAction>();
            col.CollectionChanged += (_, e) => actions.Add(e.Action);

            var mutatedHead = initial[0] with { Title = "Moved Tail", Version = 2 };
            var next = initial.Skip(1).Append(mutatedHead).ToList();
            var res = GalleryCollectionSync.Sync(col, stamps, next, e => e.Id, e => (e.Title, e.Version));

            check(!res.RequiresReset
                && res.Moved == 1 && res.Replaced == 1 && res.Removed == 0 && res.Inserted == 0
                && !actions.Contains(NotifyCollectionChangedAction.Reset)
                && col[^1] == mutatedHead
                && stamps[^1] == ("Moved Tail", 2),
                "V14W2 GallerySync: Move index 0 -> tail with stamp change emits 1 Move + 1 Replace");
        }

        // 4. Deterministic 20-seed randomized fuzz (removes + inserts + moves + stamp edits):
        //    verifies exact order, exact stamps, and Move count strictly <= keptCount - LIS!
        bool fuzzAllPassed = true;
        string fuzzFailure = "";
        for (int seed = 1; seed <= 20; seed++)
        {
            var rng = new Random(seed * 7919);
            var initial = MakeBase(60);
            var col = new ObservableCollection<SyncEntry>(initial);
            var stamps = initial.Select(e => (e.Title, e.Version)).ToList();

            var next = new List<SyncEntry>(initial);
            // Remove 4 items
            for (int r = 0; r < 4; r++)
                next.RemoveAt(rng.Next(next.Count));
            // Relocate 8 items (including head/tail extremes)
            for (int m = 0; m < 8; m++)
            {
                int from = m == 0 ? 0 : m == 1 ? next.Count - 1 : rng.Next(next.Count);
                int to = m == 0 ? next.Count - 1 : m == 1 ? 0 : rng.Next(next.Count);
                var picked = next[from];
                next.RemoveAt(from);
                next.Insert(to, picked);
            }
            // Insert 4 new items
            for (int ins = 0; ins < 4; ins++)
                next.Insert(rng.Next(next.Count + 1), new SyncEntry($"new-{seed}-{ins}", $"New {ins}", 3));
            // Mutate 5 stamps
            for (int u = 0; u < 5; u++)
            {
                int idx = rng.Next(next.Count);
                next[idx] = next[idx] with { Version = next[idx].Version + 10 };
            }

            var nextIndexById = next.Select((e, i) => (e.Id, i)).ToDictionary(x => x.Id, x => x.i, StringComparer.OrdinalIgnoreCase);
            var keptPositions = initial
                .Where(e => nextIndexById.ContainsKey(e.Id))
                .Select(e => nextIndexById[e.Id])
                .ToList();
            int optimalMoves = keptPositions.Count - ReferenceLisLength(keptPositions);

            var res = GalleryCollectionSync.Sync(col, stamps, next, e => e.Id, e => (e.Title, e.Version));
            bool ok = !res.RequiresReset
                && res.Moved <= optimalMoves
                && col.SequenceEqual(next)
                && stamps.SequenceEqual(next.Select(e => (e.Title, e.Version)));
            if (!ok)
            {
                fuzzAllPassed = false;
                fuzzFailure = $"seed={seed} reset={res.RequiresReset} moved={res.Moved} optimal={optimalMoves}";
                break;
            }
        }
        check(fuzzAllPassed, $"V14W2 GallerySync: 20-seed randomized diff-sync fuzz stays optimal and exact ({(fuzzAllPassed ? "all 20 OK" : fuzzFailure)})");
    }

    private static int ReferenceLisLength(List<int> values)
    {
        var tails = new List<int>();
        foreach (int v in values)
        {
            int idx = tails.BinarySearch(v);
            if (idx < 0) idx = ~idx;
            if (idx == tails.Count) tails.Add(v);
            else tails[idx] = v;
        }
        return tails.Count;
    }

    private static void CheckDesktopGlassWatchPolicyAndMaterialGuards(Action<bool, string> check)
    {
        check(DesktopGlassWatchPolicy.ComputeIntervalMs(status: 0, isForeground: true) == 400
            && DesktopGlassWatchPolicy.ComputeIntervalMs(status: 0, isForeground: false) == 1600
            && DesktopGlassWatchPolicy.ComputeIntervalMs(status: 1, isForeground: true) == 2400
            && DesktopGlassWatchPolicy.ComputeIntervalMs(status: 2, isForeground: true) == 2400
            && DesktopGlassWatchPolicy.ComputeIntervalMs(status: 1, isForeground: false) == 4800,
            "V14W2 GlassPolicy: Foreground/background watch intervals stay responsive and back off in background");

        string? repoRoot = CheckTestHelpers.FindRepoRoot();
        if (repoRoot is null) return;

        string desktopGlassCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "DesktopGlass.cs"));
        string materialHelperCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "WindowMaterialHelper.cs"));
        string materialsCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "MainPage.Materials.cs"));
        string themeServiceCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "ThemeService.cs"));

        check(desktopGlassCs.Contains("SetWatchInterval(", StringComparison.Ordinal)
            && desktopGlassCs.Contains("if (_watch.Interval != desired)", StringComparison.Ordinal)
            && desktopGlassCs.Contains("DesktopGlassWatchPolicy.ComputeIntervalMs", StringComparison.Ordinal),
            "V14W2 Guard: DesktopGlass deduplicates DispatcherTimer.Interval writes and uses DesktopGlassWatchPolicy");

        check(materialHelperCs.Contains("if (ActiveLiveGlassSecondaryWindows.Contains(hwnd)) return true;", StringComparison.Ordinal)
            && materialHelperCs.Contains("SetGradientStopColor(", StringComparison.Ordinal)
            && materialHelperCs.Contains("cache.Hwnd = 0;", StringComparison.Ordinal),
            "V14W2 Guard: WindowMaterialHelper skips redundant IsWindow P/Invokes and unchanged GradientStop writes");

        check(materialsCs.Contains("_lastRimSize", StringComparison.Ordinal)
            && materialsCs.Contains("_lastRimBend", StringComparison.Ordinal)
            && materialsCs.Contains("_lastBannerSize", StringComparison.Ordinal)
            && materialsCs.Contains("if (stop.Color != nextColor)", StringComparison.Ordinal),
            "V14W2 Guard: MainPage.Materials caches LayoutRims/LayoutBanner geometry and guards glaze GradientStop writes");

        check(themeServiceCs.Contains("_lastCaptionState", StringComparison.Ordinal)
            && themeServiceCs.Contains("if (brush.Color != color)", StringComparison.Ordinal),
            "V14W2 Guard: ThemeService deduplicates global SolidColorBrush and AppWindowTitleBar caption writes");
    }

    private static void CheckSearchCapabilityFlagsAndParity(Action<bool, string> check)
    {
        var rules = ClassificationRules.Parse("""
        {
          "version": 1,
          "works": [
            { "id": "waves", "name": "鸣潮", "aliases": ["Wuthering Waves", "WuWa"], "characters": [
              { "id": "phrolova", "name": "弗洛洛", "aliases": ["Phrolova", "フローヴァ"] }
            ] },
            { "id": "rezero", "name": "Re:Zero", "aliases": ["从零开始"], "characters": [
              { "id": "rem", "name": "雷姆", "aliases": ["Rem"] }
            ] },
            { "id": "ba", "name": "蔚蓝档案", "aliases": ["Blue Archive", "BA"] }
          ],
          "scenery": [
            { "id": "rain", "name": "雨景", "aliases": ["Rain", "雨夜"] }
          ]
        }
        """);

        // 1. Capability flags accurately gate per-wallpaper MainViewModel lookups.
        var qPlain = WallpaperSearchQuery.Parse("鸣潮", rules, expandAliases: false);
        check(qPlain.UsesPreferences && !qPlain.UsesManualOverride && !qPlain.UsesApproved && !qPlain.UsesDiskSize && !qPlain.UsesWorkshopFavorite,
            "V14W2 SearchFlags: Plain text query enables only UsesPreferences and skips override/approved/size/fav");

        var qWork = WallpaperSearchQuery.Parse("work:鸣潮", rules, expandAliases: false);
        check(!qWork.UsesPreferences && !qWork.UsesManualOverride && !qWork.UsesApproved && !qWork.UsesDiskSize && !qWork.UsesWorkshopFavorite,
            "V14W2 SearchFlags: Facet-only query skips FillPreferences and all unused metadata lookups");

        var qSize = WallpaperSearchQuery.Parse("size:>50mb", rules, expandAliases: false);
        check(!qSize.UsesPreferences && qSize.UsesDiskSize && !qSize.UsesApproved && !qSize.UsesManualOverride,
            "V14W2 SearchFlags: size:>50mb enables UsesDiskSize only");

        var qStates = WallpaperSearchQuery.Parse("is:manual is:approved is:fav is:cached tone:blue", rules, expandAliases: false);
        check(!qStates.UsesPreferences && qStates.UsesManualOverride && qStates.UsesApproved
            && qStates.UsesWorkshopFavorite && qStates.NeedsThemeState && qStates.UsesVisualStyle,
            "V14W2 SearchFlags: State/visual clauses accurately light up their exact capability flags");

        // 2. Indexed pre-normalized search parity across Traditional Han, Kana, Fullwidth, Compact Punctuation, and post-index mutation.
        var wps = new[]
        {
            new WallpaperInfo { ProjectJsonPath = "p1", WorkshopId = "101", Title = "鳴潮 · 雷電將軍", WallpaperType = "scene" },
            new WallpaperInfo { ProjectJsonPath = "p2", WorkshopId = "102", Title = "Re:Zero Rem 4K", WallpaperType = "video" },
            new WallpaperInfo { ProjectJsonPath = "p3", WorkshopId = "103", Title = "Ｆｒｉｅｒｅｎ フリーレン", Alias = "葬送的芙莉莲", WallpaperType = "scene" },
            new WallpaperInfo { ProjectJsonPath = "p4", WorkshopId = "104", Title = "ＢＡ 4K", WallpaperType = "scene" },
            new WallpaperInfo { ProjectJsonPath = "p5", WorkshopId = "105", Title = "Background Rain", WallpaperType = "video" }
        };
        var inputs = wps.Select(w => new ClassificationInput(w.ProjectJsonPath!, w.WorkshopId, w.Title ?? "", w.Alias, w.WallpaperType, [], [], "a1", "Author")).ToArray();
        var index = new ClassificationIndex(inputs, rules);

        bool Matches(WallpaperInfo wp, string q, bool expand = false)
        {
            var query = WallpaperSearchQuery.Parse(q, rules, expandAliases: expand);
            var ctx = new WallpaperSearchContext(wp, index, Array.Empty<string>(), static s => s, false, false, false, 0);
            return query.Matches(ctx);
        }

        check(Matches(wps[0], "鸣潮") && Matches(wps[0], "雷电将军") && Matches(wps[0], "wuwa") && !Matches(wps[0], "原神"),
            "V14W2 SearchParity: Pre-normalized index matches Traditional Han titles & work aliases accurately");
        check(Matches(wps[1], "rezero") && Matches(wps[1], "Re:Zero") && Matches(wps[1], "雷姆"),
            "V14W2 SearchParity: Compact punctuation query (rezero -> Re:Zero) preserves full recall");
        check(Matches(wps[2], "frieren") && Matches(wps[2], "ふりーれん") && Matches(wps[2], "葬送的芙莉莲"),
            "V14W2 SearchParity: Fullwidth Latin, Katakana/Hiragana, and Alias match accurately");
        check(Matches(wps[3], "蔚蓝档案", expand: true) && !Matches(wps[4], "蔚蓝档案", expand: true),
            "V14W2 SearchParity: Short acronym BA respects word boundaries on indexed entries");

        // Post-index in-place Alias edit still matches via ReferenceEquals fallback!
        wps[4].Alias = "临时自定义别名";
        check(Matches(wps[4], "临时自定义别名"),
            "V14W2 SearchParity: Post-index Alias mutation falls back safely without stale miss");
    }

    private static void CheckSearchHotPathZeroAllocation(Action<bool, string> check)
    {
        const int librarySize = 2000;
        var rules = ClassificationRules.Parse("""
        {
          "version": 1,
          "works": [
            { "id": "waves", "name": "鸣潮", "aliases": ["Wuthering Waves", "WuWa"], "characters": [
              { "id": "phrolova", "name": "弗洛洛", "aliases": ["Phrolova"] }
            ] },
            { "id": "genshin", "name": "原神", "aliases": ["Genshin Impact"], "characters": [
              { "id": "hutao", "name": "胡桃", "aliases": ["Hu Tao"] }
            ] }
          ],
          "scenery": [
            { "id": "night", "name": "夜景", "aliases": ["Night Sky"] }
          ]
        }
        """);

        var wallpapers = new WallpaperInfo[librarySize];
        var inputs = new ClassificationInput[librarySize];
        for (int i = 0; i < librarySize; i++)
        {
            string title = (i % 50) switch
            {
                0 => $"鸣潮 弗洛洛 夜景 壁纸 {i}",
                1 => $"原神 胡桃 4K 动态壁纸 {i}",
                2 => $"Frieren 4K Wallpaper {i}",
                _ => $"精选风景动态壁纸 星空雨夜 {i}"
            };
            string path = $@"D:\SteamLibrary\steamapps\workshop\content\431960\{100000 + i}\project.json";
            wallpapers[i] = new WallpaperInfo
            {
                ProjectJsonPath = path,
                WorkshopId = (100000 + i).ToString(),
                Title = title,
                WallpaperType = i % 2 == 0 ? "scene" : "video"
            };
            inputs[i] = new ClassificationInput(path, wallpapers[i].WorkshopId, title, null, wallpapers[i].WallpaperType,
                ["Anime", "4K"], [], $"author-{i % 25}", $"作者{i % 25}");
        }

        var index = new ClassificationIndex(inputs, rules);
        var hanQuery = WallpaperSearchQuery.Parse("鸣潮", rules, expandAliases: false);
        var asciiQuery = WallpaperSearchQuery.Parse("frieren", rules, expandAliases: false);
        IReadOnlyList<string> emptyPrefs = Array.Empty<string>();
        Func<string, string> prefKey = static s => s;

        int RunScan(WallpaperSearchQuery q)
        {
            int hits = 0;
            for (int i = 0; i < wallpapers.Length; i++)
            {
                var ctx = new WallpaperSearchContext(wallpapers[i], index, emptyPrefs, prefKey, false, false, false, 0);
                if (q.Matches(ctx)) hits++;
            }
            return hits;
        }

        // Warm up JIT & caches
        int warmHan = RunScan(hanQuery);
        int warmAscii = RunScan(asciiQuery);

        long beforeHan = GC.GetAllocatedBytesForCurrentThread();
        int hanHits = RunScan(hanQuery);
        long hanAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeHan;

        long beforeAscii = GC.GetAllocatedBytesForCurrentThread();
        int asciiHits = RunScan(asciiQuery);
        long asciiAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeAscii;

        check(warmHan == 40 && hanHits == 40 && hanAlloc == 0,
            $"V14W2 SearchPerf: 2,000-item Han query (鸣潮) matched {hanHits}/40 with {hanAlloc} B allocated");
        check(warmAscii == 40 && asciiHits == 40 && asciiAlloc == 0,
            $"V14W2 SearchPerf: 2,000-item ASCII query (frieren) matched {asciiHits}/40 with {asciiAlloc} B allocated");
    }

    private static void CheckImageCachePathHelperAndScrollGuards(Action<bool, string> check)
    {
        // 1. Canonical Windows path returns exact reference with 0 B allocated.
        const string canonical = @"D:\SteamLibrary\steamapps\workshop\content\431960\3012345678\preview.jpg";
        _ = ImageCachePathHelper.NormalizeFast(canonical);
        _ = ImageCachePathHelper.IsGifPath(canonical);

        long before = GC.GetAllocatedBytesForCurrentThread();
        string resolved = canonical;
        bool isGif = false;
        for (int i = 0; i < 1000; i++)
        {
            resolved = ImageCachePathHelper.NormalizeFast(canonical);
            isGif |= ImageCachePathHelper.IsGifPath(canonical);
        }
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;

        check(ReferenceEquals(resolved, canonical) && !isGif && alloc == 0,
            $"V14W2 ImagePath: Canonical path NormalizeFast + IsGifPath returns same ref with {alloc} B allocated");

        check(ImageCachePathHelper.IsGifPath(@"D:\wp\preview.gif")
            && ImageCachePathHelper.IsGifPath(@"D:\wp\PREVIEW.GIF")
            && !ImageCachePathHelper.IsGifPath(@"D:\wp\preview.jpg")
            && !ImageCachePathHelper.IsGifPath(@"D:\wp\preview.gifx")
            && !ImageCachePathHelper.IsGifPath("gif"),
            "V14W2 ImagePath: IsGifPath matches .gif case-insensitively without allocating");

        // Non-canonical inputs must fall back to Path.GetFullPath identically.
        foreach (string tricky in new[]
        {
            @"D:/SteamLibrary/workshop/preview.jpg",
            @"D:\SteamLibrary\workshop\..\preview.jpg",
            @"D:\SteamLibrary\workshop\.\preview.jpg",
            @"D:\SteamLibrary\\workshop\preview.jpg",
            @"D:\SteamLibrary\workshop\preview.jpg ",
            @"relative\preview.jpg"
        })
        {
            check(!ImageCachePathHelper.IsCanonicalWindowsDriveFilePath(tricky)
                && ImageCachePathHelper.NormalizeFast(tricky) == Path.GetFullPath(tricky),
                $"V14W2 ImagePath: Non-canonical path falls back accurately to Path.GetFullPath ({tricky})");
        }

        string? repoRoot = CheckTestHelpers.FindRepoRoot();
        if (repoRoot is null) return;

        string imageCacheCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "ImageCacheService.cs"));
        int gifIdx = imageCacheCs.IndexOf("if (IsGifPath(fullPath)) return null;", StringComparison.Ordinal);
        int existsIdx = imageCacheCs.IndexOf("if (!FileExistsCached(fullPath)) return null;", StringComparison.Ordinal);
        check(gifIdx > 0 && existsIdx > gifIdx
            && imageCacheCs.Contains("_knownFileExists.Clear();", StringComparison.Ordinal)
            && imageCacheCs.Contains("ImageCachePathHelper.NormalizeFast(", StringComparison.Ordinal),
            "V14W2 Guard: ImageCacheService checks IsGifPath before FileExistsCached and caches path existence cleanly");

        string itemCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "WallpaperItem.xaml.cs"));
        string itemLayoutCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "WallpaperItem.Layout.cs"));
        check(itemCs.Contains("if (!_hovered && !_focused) return;", StringComparison.Ordinal)
            && itemCs.Contains("ImageCachePathHelper.IsGifPath(", StringComparison.Ordinal)
            && itemLayoutCs.Contains("private CardLayoutStamp? _lastCardLayoutStamp;", StringComparison.Ordinal)
            && itemLayoutCs.Contains("else if (_lumaCts is not null)", StringComparison.Ordinal),
            "V14W2 Guard: WallpaperItem skips redundant ClearHover/layout-DP writes and preserves in-flight luma CTS");
    }
}
