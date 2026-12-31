using System.Text;
using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class GlobalWeRatingsChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var originalMode = RatingLabels.Mode;
        try
        {
            RatingLabels.SetMode(RatingLabelMode.Local4Tier, notify: false);
            CheckW1ModeToggleAndSurfaceFormatters(check);
            CheckW2LosslessRoundTrip(check);
            CheckW3FilterGroupingAndSummary(check);
            CheckW4WorkshopAlwaysWeNative(check);
            CheckW5ModeChangedLifecycleAndHygiene(check);
            CheckSearchAliasesAndWeModeMatching(check);
            CheckAppearancePersistenceAndUiText(check);
        }
        finally
        {
            RatingLabels.SetMode(originalMode, notify: false);
        }
    }

    private static void CheckW1ModeToggleAndSurfaceFormatters(Action<bool, string> check)
    {
        RatingLabels.SetMode(RatingLabelMode.Local4Tier, notify: false);
        int fired = 0;
        void OnChanged() => fired++;
        RatingLabels.ModeChanged += OnChanged;
        try
        {
            // Setting same mode is a no-op
            RatingLabels.SetMode(RatingLabelMode.Local4Tier);
            check(fired == 0 && !RatingLabels.IsWeNative,
                "W1: Setting unchanged RatingLabelMode does not fire ModeChanged");

            // Local 4-tier names and badges
            check(RatingLabels.Name(ArchiveRating.Safe) == "全年龄"
                && RatingLabels.Name(ArchiveRating.Mild) == "轻度"
                && RatingLabels.Name(ArchiveRating.Nsfw) == "大尺度"
                && RatingLabels.Name(ArchiveRating.Adult) == "R-18"
                && RatingLabels.Name(ArchiveRating.Unknown) == "未分级"
                && RatingLabels.Badge(ArchiveRating.Safe) == ""
                && RatingLabels.Badge(ArchiveRating.Mild) == "轻度"
                && RatingLabels.Badge(ArchiveRating.Nsfw) == "大尺度"
                && RatingLabels.Badge(ArchiveRating.Adult) == "R-18"
                && RatingLabels.Badge(ArchiveRating.Unknown) == ""
                && CardLayoutSpec.FormatRatingText(ArchiveRating.Nsfw) == "大尺度"
                && SimilarWallpaperCompareModel.FormatArchiveRating(ArchiveRating.Nsfw) == "大尺度"
                && TagOrganizerTaxonomy.RatingValues().Length == 4,
                "W1: Local 4-tier names, badges, and organizer tiers match spec");

            // Switch to WE native mode -> fires once and updates all formatters immediately
            RatingLabels.SetMode(RatingLabelMode.WeNative);
            check(fired == 1 && RatingLabels.IsWeNative
                && RatingLabels.Name(ArchiveRating.Safe) == "大众级（G）"
                && RatingLabels.Name(ArchiveRating.Mild) == "家长指导级（PG-13）"
                && RatingLabels.Name(ArchiveRating.Nsfw) == "限制级/成人级（R-18）"
                && RatingLabels.Name(ArchiveRating.Adult) == "限制级/成人级（R-18）"
                && RatingLabels.Name(ArchiveRating.Unknown) == "未分级"
                && RatingLabels.Badge(ArchiveRating.Safe) == ""
                && RatingLabels.Badge(ArchiveRating.Mild) == "PG-13"
                && RatingLabels.Badge(ArchiveRating.Nsfw) == "R-18"
                && RatingLabels.Badge(ArchiveRating.Adult) == "R-18"
                && RatingLabels.Badge(ArchiveRating.Unknown) == ""
                && CardLayoutSpec.FormatRatingText(ArchiveRating.Mild) == "PG-13"
                && CardLayoutSpec.FormatRatingText(ArchiveRating.Nsfw) == "R-18"
                && SimilarWallpaperCompareModel.FormatArchiveRating(ArchiveRating.Safe) == "大众级（G）"
                && SimilarWallpaperCompareModel.FormatArchiveRating(ArchiveRating.Nsfw) == "限制级/成人级（R-18）"
                && TagOrganizerTaxonomy.RatingValues().Length == 3
                && RatingLabels.FormatRotateMatureLabel().Contains("限制级/成人级（R-18）", StringComparison.Ordinal),
                "W1: WE native mode switches all formatters, badges, organizer tiers, and rotation label live");

            // ClassificationIndex relabels rating facets in place and merges Nsfw+Adult into ONE R-18 facet in WE mode (P1 #7)
            var idx = new ClassificationIndex(
                [
                    new ClassificationInput("k1", "101", "NsfwDemo", null, "scene", [], [], null, null, ArchiveRating.Nsfw),
                    new ClassificationInput("k2", "102", "AdultDemo", null, "scene", [], [], null, null, ArchiveRating.Adult),
                    new ClassificationInput("k3", "103", "SafeDemo", null, "scene", [], [], null, null, ArchiveRating.Safe)
                ],
                new ClassificationRules(1, [], [], null));
            var weRatingOptions = idx.Options(FacetKind.Rating, ["k1", "k2", "k3"], []);
            var weR18Options = weRatingOptions.Where(o => o.Name == "限制级/成人级（R-18）").ToArray();
            var weR18Key = new FacetKey(FacetKind.Rating, "adult");
            check(idx.GetTags("k1").First(t => t.Key.Kind == FacetKind.Rating).Name == "限制级/成人级（R-18）"
                && weRatingOptions.Count == 2
                && weR18Options.Length == 1
                && weR18Options[0].Key == weR18Key
                && weR18Options[0].Count == 2
                && idx.Matches("k1", [weR18Key])
                && idx.Matches("k2", [weR18Key])
                && !idx.Matches("k3", [weR18Key])
                && idx.MatchesAnyOption("k1", FacetKind.Rating, new HashSet<FacetKey> { weR18Key }),
                "W1/P1-7: ClassificationIndex merges Nsfw+Adult into a single R-18 facet option and matches both in WE mode");

            RatingLabels.SetMode(RatingLabelMode.Local4Tier);
            idx.RefreshRatingLabels();
            var localRatingOptions = idx.Options(FacetKind.Rating, ["k1", "k2", "k3"], []);
            check(fired == 2
                && idx.GetTags("k1").First(t => t.Key.Kind == FacetKind.Rating).Name == "大尺度"
                && localRatingOptions.Count == 3
                && localRatingOptions.Any(o => o.Key.Id == "nsfw" && o.Name == "大尺度" && o.Count == 1)
                && localRatingOptions.Any(o => o.Key.Id == "adult" && o.Name == "R-18" && o.Count == 1)
                && !idx.Matches("k1", [weR18Key]),
                "W1/P1-7: Switching back to Local4Tier restores separate 大尺度 and R-18 facet options losslessly");
        }
        finally
        {
            RatingLabels.ModeChanged -= OnChanged;
        }
    }

    private static void CheckW2LosslessRoundTrip(Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wallarchivist-we-lossless-");
        try
        {
            var svc = new FavoritesService(temp.FullName);
            string p1 = Path.Combine(temp.FullName, "1", "project.json");
            string p2 = Path.Combine(temp.FullName, "2", "project.json");
            string p3 = Path.Combine(temp.FullName, "3", "project.json");
            string pSafe = Path.Combine(temp.FullName, "4", "project.json");

            // Tag 3 items as Nsfw (大尺度) in Local 4-tier mode
            RatingLabels.SetMode(RatingLabelMode.Local4Tier, notify: false);
            svc.SetRefinedRatingBatch([
                (p1, ArchiveRating.Nsfw, RatingSource.Manual),
                (p2, ArchiveRating.Nsfw, RatingSource.Manual),
                (p3, ArchiveRating.Nsfw, RatingSource.Manual)
            ]);

            // Toggle WE native ON and assign p1 (currently Nsfw) and pSafe (currently Safe) to WE R-18 tier
            RatingLabels.SetMode(RatingLabelMode.WeNative, notify: false);
            var weR18Tier = RatingLabels.AssignTiers.Single(t => t.AssignAs == ArchiveRating.Adult);
            var resolvedNsfw = RatingLabels.ResolveAssignment(ArchiveRating.Nsfw, weR18Tier);
            var resolvedAdult = RatingLabels.ResolveAssignment(ArchiveRating.Adult, weR18Tier);
            var resolvedSafe = RatingLabels.ResolveAssignment(ArchiveRating.Safe, weR18Tier);
            check(resolvedNsfw == ArchiveRating.Nsfw
                && resolvedAdult == ArchiveRating.Adult
                && resolvedSafe == ArchiveRating.Adult
                && RatingLabels.MatchesTier(ArchiveRating.Nsfw, weR18Tier)
                && RatingLabels.MatchesTier(ArchiveRating.Adult, weR18Tier),
                "W2: ResolveAssignment preserves underlying Nsfw when WE R-18 tier is chosen and upgrades Safe -> Adult");

            // Apply resolved assignments and toggle WE mode OFF
            svc.SetRefinedRatingBatch([
                (p1, resolvedNsfw, RatingSource.Manual),
                (pSafe, resolvedSafe, RatingSource.Manual)
            ]);
            RatingLabels.SetMode(RatingLabelMode.Local4Tier, notify: false);

            var reloaded = new FavoritesService(temp.FullName).GetAllMetadataMap();
            check(reloaded[p1].RefinedRating == ArchiveRating.Nsfw
                && reloaded[p2].RefinedRating == ArchiveRating.Nsfw
                && reloaded[p3].RefinedRating == ArchiveRating.Nsfw
                && reloaded[pSafe].RefinedRating == ArchiveRating.Adult,
                "W2: Round-trip ON -> assign R-18 -> OFF preserves all 3 Nsfw items losslessly on disk");

            // Classification History bytes stay unchanged for Nsfw vs Adult (both map to Mature in history)
            check(WallpaperContentRatings.ToStableId(ArchiveRating.Nsfw) == "nsfw"
                && WallpaperContentRatings.ToStableId(ArchiveRating.Adult) == "adult",
                "W2: Stable storage IDs remain byte-identical across mode switches");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void CheckW3FilterGroupingAndSummary(Action<bool, string> check)
    {
        RatingLabels.SetMode(RatingLabelMode.WeNative, notify: false);
        var weTiers = RatingLabels.Tiers;
        var weR18 = weTiers[2];
        check(weTiers.Count == 4
            && weTiers[0].Flags == WallpaperRatingFilter.Everyone
            && weTiers[1].Flags == WallpaperRatingFilter.Questionable
            && weR18.Flags == (WallpaperRatingFilter.Nsfw | WallpaperRatingFilter.Mature)
            && weTiers[3].Flags == WallpaperRatingFilter.Unknown
            && weR18.Flags.Allows(ArchiveRating.Nsfw)
            && weR18.Flags.Allows(ArchiveRating.Adult)
            && !weR18.Flags.Allows(ArchiveRating.Mild),
            "W3: WE mode exposes 4 filter tiers where R-18 toggles Nsfw|Mature and allows both");

        // P1-6: Partial Nsfw|Mature masks never hide active sensitive items behind an unchecked box or omitted summary
        var onlyNsfw = WallpaperRatingFilter.Everyone | WallpaperRatingFilter.Nsfw;
        var onlyMature = WallpaperRatingFilter.Everyone | WallpaperRatingFilter.Mature;
        var bothMature = WallpaperRatingFilter.Everyone | WallpaperRatingFilter.Nsfw | WallpaperRatingFilter.Mature;
        check(RatingLabels.NormalizeFilter(onlyNsfw) == bothMature
            && RatingLabels.NormalizeFilter(onlyMature) == bothMature
            && RatingLabels.NormalizeFilter(WallpaperRatingFilter.Everyone) == WallpaperRatingFilter.Everyone
            && ClassificationHierarchyLocator.RelaxRatingFilterFor(WallpaperRatingFilter.Everyone, ArchiveRating.Nsfw) == bothMature
            && RatingLabels.IsTierChecked(onlyNsfw, weR18)
            && RatingLabels.IsTierChecked(onlyMature, weR18)
            && RatingLabels.IsTierChecked(bothMature, weR18)
            && !RatingLabels.IsTierChecked(WallpaperRatingFilter.Everyone, weR18)
            && RatingLabels.FormatFilterSummary(onlyNsfw) == "大众级（G） / 限制级/成人级（R-18）"
            && RatingLabels.FormatFilterSummary(onlyMature) == "大众级（G） / 限制级/成人级（R-18）"
            && RatingLabels.FormatFilterSummary(bothMature) == "大众级（G） / 限制级/成人级（R-18）"
            && RatingLabels.FormatFilterSummary(WallpaperRatingFilter.None) == "未选",
            "W3/P1-6: WE mode normalizes partial Nsfw|Mature masks on relax/load and never leaves R-18 unchecked when items show");

        RatingLabels.SetMode(RatingLabelMode.Local4Tier, notify: false);
        var localTiers = RatingLabels.Tiers;
        check(localTiers.Count == 5
            && localTiers[2].Flags == WallpaperRatingFilter.Nsfw
            && localTiers[3].Flags == WallpaperRatingFilter.Mature
            && RatingLabels.NormalizeFilter(onlyNsfw) == onlyNsfw
            && ClassificationHierarchyLocator.RelaxRatingFilterFor(WallpaperRatingFilter.Everyone, ArchiveRating.Nsfw) == onlyNsfw
            && RatingLabels.FormatFilterSummary(onlyNsfw) == "全年龄 / 大尺度"
            && RatingLabels.FormatFilterSummary(onlyMature) == "全年龄 / R-18"
            && RatingLabels.FormatFilterSummary(bothMature) == "全年龄 / 大尺度 / R-18",
            "W3: Local 4-tier keeps Nsfw and Mature as separate filter tiers and summaries");
    }

    private static void CheckW4WorkshopAlwaysWeNative(Action<bool, string> check)
    {
        foreach (var mode in new[] { RatingLabelMode.Local4Tier, RatingLabelMode.WeNative })
        {
            RatingLabels.SetMode(mode, notify: false);
            check(RatingLabels.WorkshopName(WallpaperContentRating.Everyone) == "大众级（G）"
                && RatingLabels.WorkshopName(WallpaperContentRating.Questionable) == "家长指导级（PG-13）"
                && RatingLabels.WorkshopName(WallpaperContentRating.Mature) == "限制级/成人级（R-18）"
                && RatingLabels.WorkshopName(WallpaperContentRating.Unknown) == "未分级"
                && RatingLabels.WorkshopBadge(WallpaperContentRating.Everyone) == ""
                && RatingLabels.WorkshopBadge(WallpaperContentRating.Questionable) == "PG-13"
                && RatingLabels.WorkshopBadge(WallpaperContentRating.Mature) == "R-18"
                && RatingLabels.WorkshopBadge(WallpaperContentRating.Unknown) == ""
                && CardLayoutSpec.FormatRatingText(WallpaperContentRating.Questionable) == "PG-13"
                && CardLayoutSpec.FormatRatingText(WallpaperContentRating.Mature) == "R-18",
                $"W4: WorkshopName/WorkshopBadge always use WE native names in {mode} mode");
        }

        check(WorkshopFacetCatalog.GetDisplayName("Everyone", preferChinese: true) == "大众级（G）"
            && WorkshopFacetCatalog.GetDisplayName("Questionable", preferChinese: true) == "家长指导级（PG-13）"
            && WorkshopFacetCatalog.GetDisplayName("Mature", preferChinese: true) == "限制级/成人级（R-18）"
            && WorkshopFacetCatalog.GetDisplayName("Questionable", preferChinese: false) == "Questionable (PG-13)"
            && WorkshopFacetCatalog.ToCanonicalTag("家长指导级") == "Questionable"
            && WorkshopFacetCatalog.ToCanonicalTag("限制级") == "Mature"
            && WorkshopFacetCatalog.ToCanonicalTag("成人级") == "Mature",
            "W4: WorkshopFacetCatalog uses official WE native labels and recognizes WE aliases");
    }

    private static void CheckW5ModeChangedLifecycleAndHygiene(Action<bool, string> check)
    {
        int baseline = RatingLabels.ModeChangedSubscriberCount;
        for (int i = 0; i < 10; i++)
        {
            Action handler = () => { };
            RatingLabels.ModeChanged += handler;
            RatingLabels.ModeChanged -= handler;
        }
        check(RatingLabels.ModeChangedSubscriberCount == baseline,
            "W5: 10x subscribe/unsubscribe cycle leaves ModeChanged subscriber count at exact baseline");

        // Static hygiene verification: every window/view subscribing to RatingLabels.ModeChanged also unsubscribes
        var repoRoot = CheckTestHelpers.FindRepoDirectory("WallArchivist", "Assets", "UiText.json")!;
        string viewsDir = Path.Combine(repoRoot.FullName, "WallArchivist", "Views");
        foreach (string fileName in new[]
        {
            "MainPage.xaml.cs",
            "WallpaperSetsView.xaml.cs",
            "RandomPickDeckWindow.xaml.cs",
            "UsageStatsWindow.cs",
            "SimilarWallpapersWindow.xaml.cs"
        })
        {
            string src = File.ReadAllText(Path.Combine(viewsDir, fileName));
            check(src.Contains("RatingLabels.ModeChanged +=", StringComparison.Ordinal)
                && src.Contains("RatingLabels.ModeChanged -=", StringComparison.Ordinal),
                $"W5: {fileName} subscribes and unsubscribes RatingLabels.ModeChanged");
        }

        // Reusable windows must unsubscribe on BOTH HideForReuse and Close
        foreach (string reusable in new[] { "RandomPickDeckWindow.xaml.cs", "UsageStatsWindow.cs" })
        {
            string src = File.ReadAllText(Path.Combine(viewsDir, reusable));
            int hideIdx = src.IndexOf("private void HideForReuse()", StringComparison.Ordinal);
            int hideUnsub = hideIdx >= 0 ? src.IndexOf("RatingLabels.ModeChanged -=", hideIdx, StringComparison.Ordinal) : -1;
            check(hideIdx >= 0 && hideUnsub > hideIdx && hideUnsub - hideIdx < 300,
                $"W5: {reusable} unsubscribes RatingLabels.ModeChanged inside HideForReuse()");
        }

        // Deleted methods on WallpaperContentRatings stay deleted; WorkshopBrowserWindow.Screenshot has no mapping disclaimer;
        // P1-8: WallpaperShareDialogs.SetRunning keeps _rateR18 enabled for Nsfw-only packs in WE mode
        string ratingsCs = File.ReadAllText(Path.Combine(repoRoot.FullName, "WallArchivist", "Services", "WallpaperContentRatings.cs"));
        string subCs = string.Concat(Directory.GetFiles(viewsDir, "WorkshopBrowserWindow.Screenshot*.cs").OrderBy(p => p).Select(File.ReadAllText));
        string shareCs = File.ReadAllText(Path.Combine(viewsDir, "WallpaperShareDialogs.cs"));
        int setRunIdx = shareCs.IndexOf("private void SetRunning(", StringComparison.Ordinal);
        int setRunEnd = setRunIdx >= 0 ? shareCs.IndexOf("private void ShowStatus(", setRunIdx, StringComparison.Ordinal) : -1;
        string setRunSlice = setRunIdx >= 0 && setRunEnd > setRunIdx ? shareCs[setRunIdx..setRunEnd] : "";
        check(!ratingsCs.Contains("public static string DisplayName(", StringComparison.Ordinal)
            && !ratingsCs.Contains("public static string ShortBadge(", StringComparison.Ordinal)
            && !ratingsCs.Contains("public static string FormatCompactFilterSummary(", StringComparison.Ordinal)
            && !subCs.Contains("本地「大尺度」在远程搜索中按 R-18 映射", StringComparison.Ordinal)
            && setRunSlice.Contains("weNative ? r is ArchiveRating.Nsfw or ArchiveRating.Adult : r == ArchiveRating.Adult", StringComparison.Ordinal),
            "W5/P1-8: Old rating helpers removed, zero disclaimer, and ShareImport SetRunning enables _rateR18 for Nsfw in WE mode");
    }

    private static void CheckSearchAliasesAndWeModeMatching(Action<bool, string> check)
    {
        check(WallpaperContentRatings.ParseArchiveRatingAlias("大众级") == ArchiveRating.Safe
            && WallpaperContentRatings.ParseArchiveRatingAlias("g") == ArchiveRating.Safe
            && WallpaperContentRatings.ParseArchiveRatingAlias("家长指导级") == ArchiveRating.Mild
            && WallpaperContentRatings.ParseArchiveRatingAlias("pg-13") == ArchiveRating.Mild
            && WallpaperContentRatings.ParseArchiveRatingAlias("限制级") == ArchiveRating.Adult
            && WallpaperContentRatings.ParseArchiveRatingAlias("成人级") == ArchiveRating.Adult,
            "Search syntax: ParseArchiveRatingAlias accepts all WE native and local aliases");

        var wpSafe = new WallpaperInfo { Title = "Safe", ProjectRating = WallpaperContentRating.Everyone };
        var wpMild = new WallpaperInfo { Title = "Mild", ProjectRating = WallpaperContentRating.Questionable };
        var wpNsfw = new WallpaperInfo { Title = "Nsfw", ProjectRating = WallpaperContentRating.Everyone, RefinedRating = ArchiveRating.Nsfw, RatingSource = RatingSource.Manual };
        var wpAdult = new WallpaperInfo { Title = "Adult", ProjectRating = WallpaperContentRating.Mature };

        static bool Match(string q, WallpaperInfo wp) =>
            WallpaperSearchQuery.Parse(q).Matches(new WallpaperSearchContext(wp, null, [], static s => s, false, false, false, 0));

        // Local 4-tier mode: R-18 / 限制级 matches Adult only, not Nsfw
        RatingLabels.SetMode(RatingLabelMode.Local4Tier, notify: false);
        check(Match("rating:大众级", wpSafe) && !Match("rating:大众级", wpMild)
            && Match("rating:家长指导级", wpMild) && Match("rating:pg-13", wpMild)
            && Match("rating:限制级", wpAdult) && !Match("rating:限制级", wpNsfw)
            && Match("rating:成人级", wpAdult) && !Match("rating:成人级", wpNsfw)
            && Match("is:限制级", wpAdult) && !Match("is:限制级", wpNsfw)
            && !Match("-家长指导级", wpMild) && Match("-家长指导级", wpSafe),
            "Search syntax: Local 4-tier accepts WE aliases while separating Nsfw from Adult");

        // WE native mode: R-18 / 限制级 / 成人级 matches Nsfw | Adult
        RatingLabels.SetMode(RatingLabelMode.WeNative, notify: false);
        check(Match("rating:r-18", wpNsfw) && Match("rating:r-18", wpAdult) && !Match("rating:r-18", wpMild)
            && Match("rating:限制级", wpNsfw) && Match("rating:限制级", wpAdult)
            && Match("rating:成人级", wpNsfw) && Match("rating:成人级", wpAdult)
            && Match("is:r-18", wpNsfw) && Match("is:r-18", wpAdult)
            && Match("is:限制级", wpNsfw) && Match("is:成人级", wpNsfw)
            && !Match("-限制级", wpNsfw) && !Match("-限制级", wpAdult) && Match("-限制级", wpSafe)
            && Match("rating:nsfw", wpNsfw) && !Match("rating:nsfw", wpAdult),
            "Search syntax: In WE mode R-18/限制级/成人级 matches Nsfw|Adult while explicit rating:nsfw stays Nsfw");
    }

    private static void CheckAppearancePersistenceAndUiText(Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wallarchivist-we-prefs-");
        try
        {
            var fresh = AppearanceSettings.Read(temp.FullName);
            check(!fresh.UseWeNativeRatings, "AppearanceSettings.UseWeNativeRatings defaults to false");

            var savedOn = AppearanceSettings.PersistUseWeNativeRatings(temp.FullName, true);
            string json = File.ReadAllText(Path.Combine(temp.FullName, AppearanceSettings.FileName));
            var reloadedOn = AppearanceSettings.Read(temp.FullName);
            check(savedOn.UseWeNativeRatings && reloadedOn.UseWeNativeRatings
                && json.Contains("\"useWeNativeRatings\": true", StringComparison.Ordinal),
                "AppearanceSettings.UseWeNativeRatings round-trips via source-generated AppStoresJsonContext");

            var savedOff = AppearanceSettings.PersistUseWeNativeRatings(temp.FullName, false);
            var reloadedOff = AppearanceSettings.Read(temp.FullName);
            check(!savedOff.UseWeNativeRatings && !reloadedOff.UseWeNativeRatings,
                "AppearanceSettings.UseWeNativeRatings persists false cleanly");
        }
        finally
        {
            temp.Delete(recursive: true);
        }

        // Verify UiText.json formatting (UTF-8 no BOM, pure CRLF) and required EN/ZH pairs
        var repoRoot = CheckTestHelpers.FindRepoDirectory("WallArchivist", "Assets", "UiText.json")!;
        string jsonPath = Path.Combine(repoRoot.FullName, "WallArchivist", "Assets", "UiText.json");
        byte[] rawBytes = File.ReadAllBytes(jsonPath);
        bool hasBom = rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF;
        bool hasBareLf = false;
        for (int i = 0; i < rawBytes.Length; i++)
        {
            if (rawBytes[i] == (byte)'\n' && (i == 0 || rawBytes[i - 1] != (byte)'\r'))
            {
                hasBareLf = true;
                break;
            }
        }
        using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(rawBytes));
        var en = doc.RootElement.GetProperty("English");
        check(!hasBom && !hasBareLf
            && en.GetProperty("使用 Wallpaper Engine 年龄分级").GetString() == "Use Wallpaper Engine age ratings"
            && en.GetProperty("显示为 G / PG-13 / R-18，切回后「大尺度」标记仍在").GetString() == "Shows G / PG-13 / R-18; your NSFW tags are kept if you switch back"
            && en.GetProperty("大众级（G）").GetString() == "Everyone (G)"
            && en.GetProperty("家长指导级（PG-13）").GetString() == "Questionable (PG-13)"
            && en.GetProperty("限制级/成人级（R-18）").GetString() == "Mature (R-18)"
            && en.GetProperty("封面轮换允许敏感分级：{0}").GetString() == "Include sensitive covers: {0}",
            "UiText.json keeps UTF-8 no-BOM, pure CRLF, and exact paired EN/ZH entries for Global WE ratings");
    }
}
