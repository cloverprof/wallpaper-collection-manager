using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using WallArchivist.Services;

internal static class SimilarWallpaperChecks
{
    private sealed record EvalImage(string Id, double Aspect, string BgraBase64);
    private sealed record EvalPair(string Category, string A, string B, bool ExpectedSimilar);
    private sealed record EvalDataset(EvalImage[] Images, EvalPair[] Pairs);
    // Test-only legacy baseline (9x9 dHash + global RGB) isolated from production SimilarWallpaperMatcher (s2-024).
    private sealed record LegacySignature(ulong Across, ulong Down, double Aspect, int Red, int Green, int Blue);

    public static void Run(Action<bool, string> check)
    {
        // Build rich synthetic 64x36 (16:9) structured anime-like scene with distinct color blocks + edges
        const int W = 64, H = 36;
        byte[] sceneA = RenderSyntheticScene(W, H, seed: 1);
        byte[] sceneB = RenderSyntheticScene(W, H, seed: 2); // Same palette family, completely different composition

        var sigA = Sign(sceneA, W, H, 16.0 / 9.0);
        var sigB = Sign(sceneB, W, H, 16.0 / 9.0);
        check(sigA is not null && sigB is not null, "Synthetic structured scenes produce valid visual signatures");

        // 1. Exact reuse
        check(SimilarWallpaperMatcher.IsSimilar(sigA!, sigA!), "Identical scene matches");

        // 2. Brightness (+40) & contrast shift (legacy global RGB <= 72 fails at +40*3=120!)
        byte[] brightA = AdjustBrightnessContrast(sceneA, W, H, add: 42f, scale: 1.08f);
        var sigBright = Sign(brightA, W, H, 16.0 / 9.0);
        check(sigBright is not null && SimilarWallpaperMatcher.IsSimilar(sigA!, sigBright),
            "Brightness/contrast shift (+42 luma) still matches");
        var legacyA = CreateLegacySignature(ResizeBilinear(sceneA, W, H, SimilarWallpaperMatcher.SampleSize, SimilarWallpaperMatcher.SampleSize),
            SimilarWallpaperMatcher.SampleSize, SimilarWallpaperMatcher.SampleSize, 16.0 / 9.0);
        var legacyBright = CreateLegacySignature(ResizeBilinear(brightA, W, H, SimilarWallpaperMatcher.SampleSize, SimilarWallpaperMatcher.SampleSize),
            SimilarWallpaperMatcher.SampleSize, SimilarWallpaperMatcher.SampleSize, 16.0 / 9.0);
        check(legacyA is not null && legacyBright is not null && IsLegacySimilar(legacyA, legacyA) && !IsLegacySimilar(legacyA, legacyBright),
            "Test-only legacy A/B baseline matches identical scene and misses +42 brightness shift");

        // 3. 80% center zoom crop
        byte[] zoomA = CropBgra(sceneA, W, H, 0.10f, 0.10f, 0.80f, 0.80f, out int zW, out int zH);
        var sigZoom = Sign(zoomA, zW, zH, zW / (double)zH);
        check(sigZoom is not null && SimilarWallpaperMatcher.IsSimilar(sigA!, sigZoom),
            "80% center zoom crop matches original");

        // 4. 85% shifted pan crop (top-left)
        byte[] panA = CropBgra(sceneA, W, H, 0.0f, 0.0f, 0.85f, 0.85f, out int pW, out int pH);
        var sigPan = Sign(panA, pW, pH, pW / (double)pH);
        check(sigPan is not null && SimilarWallpaperMatcher.IsSimilar(sigA!, sigPan),
            "85% pan crop matches original");

        // 5. 4:3 aspect crop from 16:9 (1.333x aspect diff > legacy 1.25 limit!)
        byte[] crop43 = CropBgra(sceneA, W, H, 0.125f, 0.0f, 0.75f, 1.0f, out int c43W, out int c43H);
        var sig43 = Sign(crop43, c43W, c43H, c43W / (double)c43H);
        check(sig43 is not null && SimilarWallpaperMatcher.IsSimilar(sigA!, sig43),
            "4:3 center crop from 16:9 matches original");

        // 6. Letterboxed 16:9 (black bars top & bottom) matches unletterboxed 21:9 content
        byte[] letterboxed = AddLetterbox(sceneA, W, H, barRows: 6);
        var sigLetterbox = Sign(letterboxed, W, H + 12, W / (double)(H + 12));
        check(sigLetterbox is not null && SimilarWallpaperMatcher.IsSimilar(sigA!, sigLetterbox),
            "Letterboxed frame with black bars matches clean full-bleed original");

        // 7. Hard negative: same palette different composition must NOT match
        check(!SimilarWallpaperMatcher.IsSimilar(sigA!, sigB!),
            "Different composition with similar palette is rejected (no false positive)");

        // 8. Hard negative: horizontally mirrored / palette-swapped character must NOT match
        byte[] swappedA = SwapRedBlue(sceneA, W, H);
        var sigSwapped = Sign(swappedA, W, H, 16.0 / 9.0);
        check(sigSwapped is not null && !SimilarWallpaperMatcher.IsSimilar(sigA!, sigSwapped),
            "Same silhouette with drastically different character colors is rejected");

        // 9. Solid uniform frame rejected
        byte[] blank = new byte[SimilarWallpaperMatcher.SampleSize * SimilarWallpaperMatcher.SampleSize * 4];
        for (int i = 0; i < blank.Length; i += 4) { blank[i] = 20; blank[i + 1] = 20; blank[i + 2] = 20; blank[i + 3] = 255; }
        check(SimilarWallpaperMatcher.CreateSignature(blank, SimilarWallpaperMatcher.SampleSize, SimilarWallpaperMatcher.SampleSize, 16.0 / 9.0) is null,
            "Flat low-contrast frame returns null signature");

        RunCompareModelChecks(check);

        Console.WriteLine("Similar wallpaper matcher & compare model checks passed (15 suites).");
    }

    private static void RunCompareModelChecks(Action<bool, string> check)
    {
        // 10. Distinct sizes, resolution, type, rating, modified date, and category highlight diffs & min/max badges
        var members = new[]
        {
            new SimilarMemberSnapshot(
                Key: "w:101", WorkshopId: 101, DisplayName: "Scene HD",
                WallpaperType: "scene", Rating: ArchiveRating.Safe,
                PreviewWidth: 1920, PreviewHeight: 1080, DiskBytes: 240L * 1024 * 1024,
                LocalModifiedUnix: 1735000000, CategorySummary: "鸣潮 / 守岸人",
                References: [], IsFavorite: true, IsApproved: true,
                ProjectJsonPath: @"C:\ws\101\project.json", PreviewPath: @"C:\ws\101\preview.jpg"),
            new SimilarMemberSnapshot(
                Key: "w:102", WorkshopId: 102, DisplayName: "Video Low",
                WallpaperType: "video", Rating: ArchiveRating.Mild,
                PreviewWidth: 1280, PreviewHeight: 720, DiskBytes: 40L * 1024 * 1024,
                LocalModifiedUnix: 1700000000, CategorySummary: "鸣潮",
                References: ["播放列表：日常"], IsFavorite: false, IsApproved: false,
                ProjectJsonPath: @"C:\ws\102\project.json", PreviewPath: @"C:\ws\102\preview.jpg"),
            new SimilarMemberSnapshot(
                Key: "local:abc", WorkshopId: 0, DisplayName: "Local Copy",
                WallpaperType: "scene", Rating: ArchiveRating.Safe,
                PreviewWidth: 1280, PreviewHeight: 720, DiskBytes: 120L * 1024 * 1024,
                LocalModifiedUnix: 1720000000, CategorySummary: "鸣潮 / 守岸人",
                References: ["壁纸集：夜景"], IsFavorite: false, IsApproved: false,
                ProjectJsonPath: @"C:\local\abc\project.json", PreviewPath: @"C:\local\abc\preview.jpg")
        };

        var comparison = SimilarWallpaperCompareModel.Analyze(members);
        check(comparison.Diffs.SizeDiff && comparison.Diffs.TypeDiff && comparison.Diffs.RatingDiff
            && comparison.Diffs.ResolutionDiff && comparison.Diffs.ModifiedDiff && comparison.Diffs.CategoryDiff,
            "Compare model detects all differing parameters across group members");
        check(comparison.Members[0].IsLargestSize && !comparison.Members[0].IsSmallestSize
            && comparison.Members[1].IsSmallestSize && !comparison.Members[1].IsLargestSize
            && !comparison.Members[2].IsLargestSize && !comparison.Members[2].IsSmallestSize,
            "Compare model marks largest and smallest disk size accurately");
        check(comparison.Members[0].IsHighestResolution && !comparison.Members[0].IsLowestResolution
            && comparison.Members[1].IsLowestResolution && comparison.Members[2].IsLowestResolution
            && comparison.Members[0].IsNewestModified && comparison.Members[1].IsOldestModified,
            "Compare model marks resolution and modified timestamp extremes accurately");

        // 11. Equal sizes / single known size must NOT falsely badge both min and max
        var tiedMembers = new[]
        {
            members[0] with { DiskBytes = 50_000, PreviewWidth = 1920, PreviewHeight = 1080, WallpaperType = "scene", Rating = ArchiveRating.Safe, LocalModifiedUnix = 1700000000, CategorySummary = "A" },
            members[1] with { DiskBytes = 50_000, PreviewWidth = 1920, PreviewHeight = 1080, WallpaperType = "scene", Rating = ArchiveRating.Safe, LocalModifiedUnix = 1700000000, CategorySummary = "A" }
        };
        var tied = SimilarWallpaperCompareModel.Analyze(tiedMembers);
        check(!tied.Diffs.Any && !tied.Members[0].IsLargestSize && !tied.Members[0].IsSmallestSize
            && !tied.Members[0].IsHighestResolution && !tied.Members[0].IsNewestModified,
            "Identical group members emit zero diff highlights and zero min/max badges");

        var oneKnown = new[]
        {
            members[0] with { DiskBytes = 50_000 },
            members[1] with { DiskBytes = 0 }
        };
        var oneKnownComp = SimilarWallpaperCompareModel.Analyze(oneKnown);
        check(oneKnownComp.Diffs.SizeDiff && !oneKnownComp.Members[0].IsLargestSize && !oneKnownComp.Members[0].IsSmallestSize,
            "Single known size flags diff without false min/max badge");

        // 12. Keep-only plan excludes kept item, skips local non-workshop items, collects references & freed bytes
        var keepPlan = SimilarWallpaperCompareModel.BuildKeepOnlyPlan(members, keepIndex: 0);
        check(keepPlan.CanExecute
            && keepPlan.ToUnsubscribe.Length == 1
            && keepPlan.ToUnsubscribe[0].WorkshopId == 102
            && keepPlan.SkippedLocalCount == 1
            && keepPlan.EstimatedBytesFreed == 40L * 1024 * 1024
            && keepPlan.ReferencedWarnings.SequenceEqual(["播放列表：日常"]),
            "Keep-only plan targets only other Workshop items and skips local copies");

        // 13. Keep-only plan deduplicates duplicate Workshop IDs and never targets kept item's own Workshop ID
        var dupIdMembers = new[]
        {
            members[0] with { Key = "a", WorkshopId = 900, ProjectJsonPath = @"C:\a\project.json" },
            members[1] with { Key = "b", WorkshopId = 900, ProjectJsonPath = @"C:\b\project.json" },
            members[1] with { Key = "c", WorkshopId = 901, DiskBytes = 10_000, ProjectJsonPath = @"C:\c\project.json" },
            members[1] with { Key = "d", WorkshopId = 901, DiskBytes = 10_000, ProjectJsonPath = @"C:\d\project.json" }
        };
        var dupPlan = SimilarWallpaperCompareModel.BuildKeepOnlyPlan(dupIdMembers, keepIndex: 0);
        check(dupPlan.ToUnsubscribe.Length == 1
            && dupPlan.ToUnsubscribe[0].WorkshopId == 901
            && dupPlan.EstimatedBytesFreed == 10_000,
            "Keep-only plan deduplicates Workshop IDs and never unsubscribes the kept ID");

        var localOnlyMembers = new[]
        {
            members[0] with { WorkshopId = 101 },
            members[2] with { WorkshopId = 0 }
        };
        var noUnsubPlan = SimilarWallpaperCompareModel.BuildKeepOnlyPlan(localOnlyMembers, keepIndex: 0);
        check(!noUnsubPlan.CanExecute && noUnsubPlan.SkippedLocalCount == 1,
            "Keep-only plan disables execution when all other items are local non-workshop wallpapers");

        // 14. Group pruning removes across all groups, drops groups < 2, and clamps current index
        var groups = new List<SimilarGroupState<SimilarMemberSnapshot>>
        {
            new([members[0], members[1]], SimilarGroupMatchSummary.FullFrame),
            new([members[0], members[1], members[2]], SimilarGroupMatchSummary.Mixed)
        };
        var prune = SimilarWallpaperCompareModel.PruneRemoved(
            groups,
            m => m.ProjectJsonPath,
            m => m.WorkshopId,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\ws\102\project.json" },
            new HashSet<ulong> { 102 },
            currentIndex: 1);
        check(prune.RemovedMembers == 2 && prune.RemovedGroups == 1 && groups.Count == 1 && prune.NextIndex == 0
            && groups[0].Members.Count == 2,
            "Pruning removes unsubscribed IDs across all groups, drops singletons, and clamps index");

        // 15. Formatters and responsive columns
        check(SimilarWallpaperCompareModel.FormatResolutionAndAspect(1920, 1080) == "1920×1080 (16:9)"
            && SimilarWallpaperCompareModel.FormatResolutionAndAspect(2560, 1080) == "2560×1080 (21:9)"
            && SimilarWallpaperCompareModel.FormatResolutionAndAspect(0, 1080) == ""
            && SimilarWallpaperCompareModel.FormatRatingShort(WallpaperContentRating.Everyone) == ""
            && SimilarWallpaperCompareModel.FormatRatingShort(WallpaperContentRating.Questionable) == "PG-13"
            && SimilarWallpaperCompareModel.FormatRatingShort(WallpaperContentRating.Mature) == "R-18"
            && SimilarWallpaperCompareModel.FormatArchiveRating(ArchiveRating.Safe) == "全年龄"
            && SimilarWallpaperCompareModel.FormatArchiveRating(ArchiveRating.Mild) == "轻度"
            && SimilarWallpaperCompareModel.FormatArchiveRating(ArchiveRating.Nsfw) == "大尺度"
            && SimilarWallpaperCompareModel.FormatArchiveRating(ArchiveRating.Adult) == "R-18"
            && SimilarWallpaperCompareModel.FormatArchiveRating(ArchiveRating.Unknown) == ""
            && SimilarWallpaperCompareModel.BuildCategorySummary(["鸣潮", "All", "守岸人"], ["夜景", "鸣潮"], "Favorites") == "鸣潮 / 守岸人 / 夜景"
            && SimilarWallpaperCompareModel.ComputeColumnCount(2, 1100) == 2
            && SimilarWallpaperCompareModel.ComputeColumnCount(3, 1150) == 3
            && SimilarWallpaperCompareModel.ComputeColumnCount(3, 900) == 2
            && SimilarWallpaperCompareModel.ComputeColumnCount(3, 600) == 1,
            "Formatters, category summary, and adaptive column counts behave accurately");

        // 16. 4-tier ArchiveRating distinguishes Nsfw (大尺度) vs Adult (R-18)
        var nsfwVsAdult = new[]
        {
            tiedMembers[0] with { Rating = ArchiveRating.Nsfw },
            tiedMembers[1] with { Rating = ArchiveRating.Adult }
        };
        check(SimilarWallpaperCompareModel.Analyze(nsfwVsAdult).Diffs.RatingDiff,
            "Similar wallpaper compare distinguishes 4-tier ArchiveRating Nsfw vs Adult");

        // 17. Secondary window lifecycle, contrast, and 4-tier wording hygiene checks
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string viewsDir = Path.Combine(repoRoot, "WallArchivist", "Views");
        string cfgWin = File.ReadAllText(Path.Combine(viewsDir, "WallpaperConfigWindow.cs"));
        check(cfgWin.Contains("Closed += OnWindowClosed;", StringComparison.Ordinal)
            && cfgWin.Contains("private void CleanupOnClose()", StringComparison.Ordinal)
            && cfgWin.Contains("AppWindow.Changed -= AppWindow_Changed;", StringComparison.Ordinal)
            && cfgWin.Contains("AppWindow.Closing -= AppWindow_Closing;", StringComparison.Ordinal)
            && cfgWin.Contains("drag.PointerCaptureLost -= Drag_PointerCaptureLost;", StringComparison.Ordinal)
            && !cfgWin.Contains("WmNcLButtonDown", StringComparison.Ordinal)
            && !cfgWin.Contains("_hoverTimer", StringComparison.Ordinal)
            && cfgWin.Contains("SetForegroundWindow", StringComparison.Ordinal)
            && cfgWin.Contains("SetBorderAndTitleBar(false, false)", StringComparison.Ordinal),
            "WallpaperConfigWindow uses manual drag, explicit collapse bar, safe foreground raise, and full event cleanup");

        string biliTheme = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Theme.cs"));
        string biliNav = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Navigation.cs"));
        string namingPreview = File.ReadAllText(Path.Combine(viewsDir, "WallpaperNamingDialog.Preview.cs"));
        string toastWin = File.ReadAllText(Path.Combine(viewsDir, "ToastNotificationWindow.xaml.cs"));
        string hdExportXaml = File.ReadAllText(Path.Combine(viewsDir, "WallpaperHdExportWindow.xaml"));
        string setsXaml = File.ReadAllText(Path.Combine(viewsDir, "WallpaperSetsView.xaml"));
        check(biliTheme.Contains("WindowMaterialHelper.SetBrushColor(_textSecondaryBrush, palette.TextSecondary);", StringComparison.Ordinal)
            && !biliNav.Contains("Opacity = active ? 1.0 : 0.78;", StringComparison.Ordinal)
            && (namingPreview.Contains("WindowMaterialHelper.ToWinUiColor(palette.TextSecondary)", StringComparison.Ordinal)
                || (namingPreview.Contains("GlassControlBrushes", StringComparison.Ordinal)
                    && namingPreview.Contains("_glassBrushes.Update(", StringComparison.Ordinal)))
            && toastWin.Contains("theme.IsHighContrast ? palette.TextPrimary : palette.TextSecondary", StringComparison.Ordinal)
            && !hdExportXaml.Contains("TextTrimming=\"CharacterEllipsis\" Opacity=\"0.82\"", StringComparison.Ordinal)
            && !setsXaml.Contains("FontSize=\"10.5\" Opacity=\"0.6\"", StringComparison.Ordinal),
            "Secondary windows use palette.TextSecondary without stacked opacity double-dimming");

        string wsFilters = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Filters.cs"));
        string wsRating = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Rating.cs"));
        string wsMain = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.xaml.cs"));
        string wsSub = string.Concat(Directory.GetFiles(viewsDir, "WorkshopBrowserWindow.Screenshot*.cs").OrderBy(p => p).Select(File.ReadAllText));
        string simWin = File.ReadAllText(Path.Combine(viewsDir, "SimilarWallpapersWindow.xaml.cs"));
        string simCards = File.ReadAllText(Path.Combine(viewsDir, "SimilarWallpapersWindow.Cards.cs"));
        string statsWin = File.ReadAllText(Path.Combine(viewsDir, "UsageStatsWindow.cs"));
        string settingsCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.Settings.cs"));
        string appearanceCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.Appearance.cs"));
        string cropperCs = File.ReadAllText(Path.Combine(viewsDir, "ThemeCropperDialog.xaml.cs"));
        string facetCat = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "WorkshopFacetCatalog.cs"));
        check(!wsFilters.Contains("仅显示大众级（G）壁纸", StringComparison.Ordinal)
            && !wsMain.Contains("默认仅显示 G 级，按 Ctrl+Shift+G 秒回安全模式。", StringComparison.Ordinal)
            && wsRating.Contains("非大众级封面", StringComparison.Ordinal)
            && !wsMain.Contains("遮罩非 G", StringComparison.Ordinal)
            && simWin.Contains("Rating: wallpaper.EffectiveArchiveRating", StringComparison.Ordinal)
            && simCards.Contains("FormatArchiveRating(snapshot.Rating)", StringComparison.Ordinal)
            && simCards.Contains("if (ratingText.Length == 0) ratingText = UiText.Get(\"未分级\");", StringComparison.Ordinal)
            && !wsSub.Contains("大众级（G）", StringComparison.Ordinal)
            && !wsSub.Contains("家长指导级（PG-13）", StringComparison.Ordinal)
            && !wsSub.Contains("ColorHelper.FromArgb(0xB8,", StringComparison.Ordinal)
            && !settingsCs.Contains("Color.FromArgb(184,", StringComparison.Ordinal)
            && facetCat.Contains("\"大众级（G）\"", StringComparison.Ordinal)
            && facetCat.Contains("\"家长指导级（PG-13）\"", StringComparison.Ordinal)
            && facetCat.Contains("\"限制级/成人级（R-18）\"", StringComparison.Ordinal)
            && appearanceCs.Contains("RatingLabels.FormatRotateMatureLabel()", StringComparison.Ordinal),
            "Secondary windows align with 4-tier ArchiveRating, contrast tokens, and current wording");

        check(cfgWin.Contains("FlushOpacitySave();", StringComparison.Ordinal)
            && cfgWin.Contains("_opacitySaveTimer.Tick -= OpacitySaveTimer_Tick;", StringComparison.Ordinal)
            && cropperCs.Contains("_tourChrome.Root.LayoutUpdated += TourChromeRoot_LayoutUpdated;", StringComparison.Ordinal)
            && cropperCs.Contains("_tourChrome.Root.LayoutUpdated -= TourChromeRoot_LayoutUpdated;", StringComparison.Ordinal)
            && wsMain.Contains("if (theme.IsHighContrast)", StringComparison.Ordinal)
            && simWin.Contains("if (theme.IsHighContrast)", StringComparison.Ordinal)
            && statsWin.Contains("if (themes.IsHighContrast)", StringComparison.Ordinal),
            "A16/A20: Opacity flush, ThemeCropper LayoutUpdated unsubscribe, and high-contrast fallbacks are wired");
    }

    public static void EvalOfflineDataset(string jsonPath)
    {
        var dataset = JsonSerializer.Deserialize<EvalDataset>(
            File.ReadAllText(jsonPath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Invalid eval dataset");

        var legacySigs = new Dictionary<string, LegacySignature?>(StringComparer.Ordinal);
        var tunedSigs = new Dictionary<string, WallpaperVisualSignature?>(StringComparer.Ordinal);

        foreach (var img in dataset.Images)
        {
            byte[] bgra = Convert.FromBase64String(img.BgraBase64);
            int s = SimilarWallpaperMatcher.SampleSize;
            legacySigs[img.Id] = CreateLegacySignature(bgra, s, s, img.Aspect);
            tunedSigs[img.Id] = SimilarWallpaperMatcher.CreateSignature(bgra, s, s, img.Aspect);
        }

        var swLegacy = Stopwatch.StartNew();
        var legacyStats = Evaluate(dataset.Pairs, (a, b) =>
            legacySigs.TryGetValue(a, out var sa) && sa is not null
            && legacySigs.TryGetValue(b, out var sb) && sb is not null
            && IsLegacySimilar(sa, sb));
        swLegacy.Stop();

        var swTuned = Stopwatch.StartNew();
        var tunedStats = Evaluate(dataset.Pairs, (a, b) =>
            tunedSigs.TryGetValue(a, out var sa) && sa is not null
            && tunedSigs.TryGetValue(b, out var sb) && sb is not null
            && SimilarWallpaperMatcher.IsSimilar(sa, sb));
        swTuned.Stop();

        var summary = new
        {
            Images = dataset.Images.Length,
            Pairs = dataset.Pairs.Length,
            LegacyMs = Math.Round(swLegacy.Elapsed.TotalMilliseconds, 2),
            TunedMs = Math.Round(swTuned.Elapsed.TotalMilliseconds, 2),
            Legacy = legacyStats,
            Tuned = tunedStats
        };
        Console.WriteLine(JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static object Evaluate(EvalPair[] pairs, Func<string, string, bool> predict)
    {
        int tp = 0, fn = 0, fp = 0, tn = 0;
        var byCat = new Dictionary<string, int[]>(StringComparer.Ordinal); // [tp, fn, fp, tn]
        var fpExamples = new List<string>();
        foreach (var p in pairs)
        {
            bool pred = predict(p.A, p.B);
            if (!byCat.TryGetValue(p.Category, out var c)) byCat[p.Category] = c = new int[4];
            if (p.ExpectedSimilar)
            {
                if (pred) { tp++; c[0]++; } else { fn++; c[1]++; }
            }
            else
            {
                if (pred)
                {
                    fp++; c[2]++;
                    if (fpExamples.Count < 8) fpExamples.Add($"{p.Category}:{p.A}<->{p.B}");
                }
                else { tn++; c[3]++; }
            }
        }
        double recall = (tp + fn) > 0 ? tp / (double)(tp + fn) : 0;
        double fpr = (fp + tn) > 0 ? fp / (double)(fp + tn) : 0;
        double precision = (tp + fp) > 0 ? tp / (double)(tp + fp) : 1.0;
        double f1 = (precision + recall) > 0 ? 2 * precision * recall / (precision + recall) : 0;
        var cats = byCat.OrderBy(k => k.Key).ToDictionary(
            k => k.Key,
            k => new
            {
                TP = k.Value[0],
                FN = k.Value[1],
                FP = k.Value[2],
                TN = k.Value[3],
                RatePct = (k.Value[0] + k.Value[1]) > 0
                    ? Math.Round(k.Value[0] * 100.0 / (k.Value[0] + k.Value[1]), 1)
                    : Math.Round(k.Value[2] * 100.0 / Math.Max(1, k.Value[2] + k.Value[3]), 2)
            });
        return new
        {
            TP = tp, FN = fn, FP = fp, TN = tn,
            RecallPct = Math.Round(recall * 100.0, 2),
            FprPct = Math.Round(fpr * 100.0, 2),
            PrecisionPct = Math.Round(precision * 100.0, 2),
            F1Pct = Math.Round(f1 * 100.0, 2),
            Categories = cats,
            FpExamples = fpExamples
        };
    }

    private static WallpaperVisualSignature? Sign(byte[] src, int w, int h, double aspect)
    {
        byte[] scaled = ResizeBilinear(src, w, h, SimilarWallpaperMatcher.SampleSize, SimilarWallpaperMatcher.SampleSize);
        return SimilarWallpaperMatcher.CreateSignature(scaled, SimilarWallpaperMatcher.SampleSize, SimilarWallpaperMatcher.SampleSize, aspect);
    }

    private static byte[] RenderSyntheticScene(int w, int h, int seed)
    {
        var buf = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            float ny = y / (float)(h - 1);
            for (int x = 0; x < w; x++)
            {
                float nx = x / (float)(w - 1);
                float r, g, b;
                if (seed == 1)
                {
                    // Sky gradient + bright left moon + diagonal dark silhouette + warm bottom-right accent
                    r = 40 + 70 * ny;
                    g = 55 + 50 * ny;
                    b = 110 + 75 * (1f - ny);
                    float dx = nx - 0.30f, dy = ny - 0.32f;
                    if (dx * dx + dy * dy < 0.045f) { r = 235; g = 210; b = 155; }
                    if (nx > 0.45f && ny > 0.25f && nx < 0.76f) { r = 180; g = 45; b = 75; }
                    if (ny > 0.72f && nx < 0.55f) { r = 25; g = 35; b = 50; }
                    if (ny > 0.55f && nx > 0.68f) { r = 215; g = 140; b = 60; }
                }
                else
                {
                    // Same general palette colors rearranged into a different composition/character layout
                    r = 45 + 65 * (1f - nx);
                    g = 50 + 55 * nx;
                    b = 105 + 70 * ny;
                    float dx = nx - 0.72f, dy = ny - 0.68f;
                    if (dx * dx + dy * dy < 0.05f) { r = 235; g = 210; b = 155; }
                    if (nx > 0.14f && nx < 0.42f && ny > 0.18f && ny < 0.85f) { r = 180; g = 45; b = 75; }
                    if (ny < 0.30f && nx > 0.50f) { r = 25; g = 35; b = 50; }
                    if (ny < 0.45f && nx < 0.22f) { r = 215; g = 140; b = 60; }
                }
                int i = (y * w + x) * 4;
                buf[i] = (byte)Math.Clamp((int)b, 0, 255);
                buf[i + 1] = (byte)Math.Clamp((int)g, 0, 255);
                buf[i + 2] = (byte)Math.Clamp((int)r, 0, 255);
                buf[i + 3] = 255;
            }
        }
        return buf;
    }

    private static byte[] AdjustBrightnessContrast(byte[] src, int w, int h, float add, float scale)
    {
        var dst = new byte[src.Length];
        for (int i = 0; i < w * h * 4; i += 4)
        {
            for (int c = 0; c < 3; c++)
                dst[i + c] = (byte)Math.Clamp((int)MathF.Round((src[i + c] - 128f) * scale + 128f + add), 0, 255);
            dst[i + 3] = src[i + 3];
        }
        return dst;
    }

    private static byte[] SwapRedBlue(byte[] src, int w, int h)
    {
        var dst = new byte[src.Length];
        for (int i = 0; i < w * h * 4; i += 4)
        {
            dst[i] = src[i + 2];
            dst[i + 1] = src[i + 1];
            dst[i + 2] = src[i];
            dst[i + 3] = src[i + 3];
        }
        return dst;
    }

    private static byte[] CropBgra(byte[] src, int w, int h, float rx, float ry, float rw, float rh, out int cw, out int ch)
    {
        int x0 = (int)MathF.Round(rx * w);
        int y0 = (int)MathF.Round(ry * h);
        cw = Math.Max(4, (int)MathF.Round(rw * w));
        ch = Math.Max(4, (int)MathF.Round(rh * h));
        var dst = new byte[cw * ch * 4];
        for (int y = 0; y < ch; y++)
            for (int x = 0; x < cw; x++)
            {
                int sx = Math.Min(x0 + x, w - 1);
                int sy = Math.Min(y0 + y, h - 1);
                Buffer.BlockCopy(src, (sy * w + sx) * 4, dst, (y * cw + x) * 4, 4);
            }
        return dst;
    }

    private static byte[] AddLetterbox(byte[] src, int w, int h, int barRows)
    {
        int totalH = h + 2 * barRows;
        var dst = new byte[w * totalH * 4];
        for (int i = 3; i < dst.Length; i += 4) dst[i] = 255;
        Buffer.BlockCopy(src, 0, dst, barRows * w * 4, src.Length);
        return dst;
    }

    private static LegacySignature? CreateLegacySignature(byte[] bgraPixels, int width, int height, double aspect)
    {
        if (width <= 0 || height <= 0 || bgraPixels.Length != width * height * 4) return null;
        const int g = 9;
        const int samples = g * g;
        Span<int> luminance = stackalloc int[samples];
        int red = 0, green = 0, blue = 0, visible = 0;
        int darkest = 255, lightest = 0;
        for (int y = 0; y < g; y++)
        {
            for (int x = 0; x < g; x++)
            {
                SampleBilinearBgra(bgraPixels, width, height, (x + 0.5f) / g, (y + 0.5f) / g,
                    out float rF, out float gF, out float bF, out float aF);
                int alpha = (int)MathF.Round(aF);
                int r = (int)MathF.Round(rF * alpha / 255f);
                int gr = (int)MathF.Round(gF * alpha / 255f);
                int b = (int)MathF.Round(bF * alpha / 255f);
                int light = (r * 3 + gr * 6 + b) / 10;
                int idx = y * g + x;
                luminance[idx] = light;
                darkest = Math.Min(darkest, light);
                lightest = Math.Max(lightest, light);
                red += r;
                green += gr;
                blue += b;
                if (alpha > 32) visible++;
            }
        }
        if (lightest - darkest < 17 || visible < samples / 4) return null;

        ulong across = 0, down = 0;
        for (int y = 0; y < g - 1; y++)
            for (int x = 0; x < g - 1; x++)
            {
                int index = y * g + x;
                int light = luminance[index];
                across = (across << 1) | (light > luminance[index + 1] ? 1UL : 0UL);
                down = (down << 1) | (light > luminance[index + g] ? 1UL : 0UL);
            }
        return new(across, down, aspect, red / samples, green / samples, blue / samples);
    }

    private static bool IsLegacySimilar(LegacySignature left, LegacySignature right) =>
        Math.Max(left.Aspect, right.Aspect) <= Math.Min(left.Aspect, right.Aspect) * 1.25
        && Math.Abs(left.Red - right.Red) + Math.Abs(left.Green - right.Green) + Math.Abs(left.Blue - right.Blue) <= 72
        && BitOperations.PopCount(left.Across ^ right.Across) + BitOperations.PopCount(left.Down ^ right.Down) <= 13;

    private static void SampleBilinearBgra(byte[] bgra, int w, int h, float u, float v,
        out float r, out float g, out float b, out float a)
    {
        float fx = Math.Clamp(u * w - 0.5f, 0f, w - 1.0001f);
        float fy = Math.Clamp(v * h - 0.5f, 0f, h - 1.0001f);
        int x0 = (int)fx, y0 = (int)fy;
        int x1 = Math.Min(x0 + 1, w - 1), y1 = Math.Min(y0 + 1, h - 1);
        float tx = fx - x0, ty = fy - y0;
        float w00 = (1f - tx) * (1f - ty);
        float w10 = tx * (1f - ty);
        float w01 = (1f - tx) * ty;
        float w11 = tx * ty;
        int i00 = (y0 * w + x0) * 4;
        int i10 = (y0 * w + x1) * 4;
        int i01 = (y1 * w + x0) * 4;
        int i11 = (y1 * w + x1) * 4;
        b = bgra[i00] * w00 + bgra[i10] * w10 + bgra[i01] * w01 + bgra[i11] * w11;
        g = bgra[i00 + 1] * w00 + bgra[i10 + 1] * w10 + bgra[i01 + 1] * w01 + bgra[i11 + 1] * w11;
        r = bgra[i00 + 2] * w00 + bgra[i10 + 2] * w10 + bgra[i01 + 2] * w01 + bgra[i11 + 2] * w11;
        a = bgra[i00 + 3] * w00 + bgra[i10 + 3] * w10 + bgra[i01 + 3] * w01 + bgra[i11 + 3] * w11;
    }

    private static byte[] ResizeBilinear(byte[] src, int sw, int sh, int dw, int dh)
    {
        var dst = new byte[dw * dh * 4];
        for (int y = 0; y < dh; y++)
        {
            float fy = Math.Clamp((y + 0.5f) / dh * sh - 0.5f, 0f, sh - 1.0001f);
            int y0 = (int)fy, y1 = Math.Min(y0 + 1, sh - 1);
            float ty = fy - y0;
            for (int x = 0; x < dw; x++)
            {
                float fx = Math.Clamp((x + 0.5f) / dw * sw - 0.5f, 0f, sw - 1.0001f);
                int x0 = (int)fx, x1 = Math.Min(x0 + 1, sw - 1);
                float tx = fx - x0;
                int di = (y * dw + x) * 4;
                for (int c = 0; c < 4; c++)
                {
                    float top = src[(y0 * sw + x0) * 4 + c] * (1f - tx) + src[(y0 * sw + x1) * 4 + c] * tx;
                    float bot = src[(y1 * sw + x0) * 4 + c] * (1f - tx) + src[(y1 * sw + x1) * 4 + c] * tx;
                    dst[di + c] = (byte)Math.Clamp((int)MathF.Round(top * (1f - ty) + bot * ty), 0, 255);
                }
            }
        }
        return dst;
    }
}
