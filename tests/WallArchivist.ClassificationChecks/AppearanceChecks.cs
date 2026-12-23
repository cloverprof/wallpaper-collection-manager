using WallArchivist.Classification;
using WallArchivist.Services;

internal static class AppearanceChecks
{
    public static void Run(string directory, Action<bool, string> check)
    {
        var defaults = AppearanceSettings.Read(directory);
        check(SceneTheme.All.Select(t => t.Id).Distinct().Count() == 9 &&
              SceneTheme.All.All(t => new[] { t.Night, t.Day, t.NightAccent, t.DayAccent }.All(c => AppearanceSettings.Hex(c) == c)),
              "Nine scenes have valid light and dark palettes");
        check(!defaults.RotateMature && !defaults.RotateUnknown && defaults.CanRotate, "Sensitive cover options default off");
        var settings = defaults with { Scene = "gilt", Accent = "#faf033", Background = "#181511",
            Mode = ThemePreference.Dark, RotateUnknown = true, RotateMature = true, Texture = 42, IntervalSeconds = 20 };
        settings.Save(directory);
        check(AppearanceSettings.Read(directory) == settings.Normalize() && settings.Normalize().Accent == "FAF033",
              "Colors, texture and cover preferences round trip inside just this profile");
        check(!defaults.RealtimeGlass
              && defaults.Finish == (AppearanceSettings.IsGlassModuleAvailable() ? WindowFinish.Glass : WindowFinish.Acrylic),
              "Desktop capture is opt-in and fresh installs start with curated translucent glass/acrylic");
        check(defaults.FollowWallpaper && settings.FollowWallpaper, "Desktop image following defaults on without screen capture");
        (settings with { FollowWallpaper = false }).Save(directory);
        check(!AppearanceSettings.Read(directory).FollowWallpaper, "A manual theme can opt out of desktop following");
        File.WriteAllText(Path.Combine(directory, AppearanceSettings.FileName), """{"scene":"camp"}""");
        check(AppearanceSettings.Read(directory) is { FollowWallpaper: true, Scene: "camp" },
            "Previous profiles keep their chosen theme and opt into subsequent desktop switches");
        var glass = settings with { Finish = WindowFinish.Glass, RealtimeGlass = true, Frost = 17, Surface = 85,
            Refraction = 62, Saturation = 55, Tint = 34, RailX = 18, RailY = 73, RailZoom = 164, FreezeBehind = false };
        glass.Save(directory);
        check(AppearanceSettings.Read(directory) == glass.Normalize() && glass is { Zoom: 100, FocusX: 50, FocusY: 50 },
            "The rail has its own crop and all five glass settings persist");
        var bounded = (glass with { Finish = (WindowFinish)42, Frost = -1, Surface = 222, Tint = 230, Refraction = -2,
            Saturation = 104, RailX = 770, RailY = -10, RailZoom = 555, Icon = new IconCrop("../file") }).Normalize();
        check(bounded is { Finish: WindowFinish.Solid, Frost: 0, Surface: 100, Tint: 100, Refraction: 0, Saturation: 100,
            RailX: 100, RailY: 0, RailZoom: 250, Icon: null }, "Materials and icon paths are validated");
        var icon = new IconCrop(Guid.NewGuid().ToString("N"), 141, 999, -999);
        (glass with { Icon = icon }).Save(directory);
        check(AppearanceSettings.Read(directory).Icon is null, "Missing icon files use the default");
        foreach (string ext in new[] { ".ico", ".png" }) File.WriteAllText(icon.PathIn(directory, ext), "test");
        check(AppearanceSettings.Read(directory).Icon is { Zoom: 141, X: 205, Y: -205 },
            "The icon stays within the imported image");
        foreach (string ext in new[] { ".ico", ".png" }) File.Delete(icon.PathIn(directory, ext));
        var low = settings with { LowMemory = true };
        check(!low.CanRotate && low.RotateCovers && low.DecodeHeight < defaults.DecodeHeight && low.CacheCapacity < defaults.CacheCapacity,
              "Low memory suppresses rotation without destroying user preferences and limits decode and cache size");
        File.WriteAllText(Path.Combine(directory, AppearanceSettings.FileName), "{invalid");
        check(AppearanceSettings.Read(directory) == defaults, "Malformed appearance falls back to defaults");
        File.Delete(Path.Combine(directory, AppearanceSettings.FileName));
        var bad = new AppearanceSettings { Accent = "XYZ", Mode = (ThemePreference)12, Background = "red", Texture = 888, IntervalSeconds = -1, Scene = "void" }.Normalize();
        check(bad is { Accent: null, Background: null, Mode: ThemePreference.FollowSystem, Texture: 100, IntervalSeconds: 5 }
              && bad.Theme == defaults.Theme, "Invalid colors, mode and out of range settings are handled");
        var custom = defaults with { Scene = SceneTheme.CustomId, ArtworkId = Guid.NewGuid().ToString("N"),
            ArtworkTint = "#307FA8", FocusX = -20, FocusY = 200, Zoom = 290, Pattern = 3, Shade = -2 };
        check(custom.Normalize() is { Personal: true, FocusX: 0, FocusY: 100, Zoom: 250, Shade: 0, Ink: "city", ArtworkTint: "307FA8" },
              "Personal theme limits the crop, validates the palette and preserves its chosen texture");
        check(!(custom with { ArtworkId = "../elsewhere" }).Normalize().Personal, "Only local managed snapshots can be used");
        custom.Save(directory);
        check(!AppearanceSettings.Read(directory).Personal, "Missing personal art falls back to the default theme");
        string art = AppearanceSettings.ArtworkPath(directory, custom.ArtworkId!);
        File.WriteAllText(art, "preview");
        check(AppearanceSettings.Read(directory) == custom.Normalize(), "Personal theme restores from an independent profile");
        File.Delete(art);
        File.Delete(Path.Combine(directory, AppearanceSettings.FileName));
        var key = new FacetKey(FacetKind.Work, "sample");
        var g = new WallpaperInfo { PreviewPath = "g.jpg", ProjectRating = WallpaperContentRating.Everyone };
        var pg = new WallpaperInfo { PreviewPath = "pg.jpg", ProjectRating = WallpaperContentRating.Questionable };
        var mature = new WallpaperInfo { PreviewPath = "m.jpg", IsR18 = true };
        var unknown = new WallpaperInfo { PreviewPath = "u.jpg" };
        var broken = new WallpaperInfo { ProjectRating = WallpaperContentRating.Everyone };
        IReadOnlyList<WallpaperInfo> Candidates(AppearanceSettings config)
        {
            var group = new FolderCoverRotation(config);
            foreach (var item in new[] { g, pg, mature, unknown, broken })
                group.Include(key, item, ClassificationFolderCover.PriorityOf(item));
            group.Include(key, g, -1);
            return group.For(key) ?? [];
        }
        check(Candidates(defaults).SequenceEqual([g, pg]), "Rotation ignores missing previews, pinned, mature and unknown covers");
        check(Candidates(defaults with { RotateMature = true }).SequenceEqual([g, pg, mature]), "Mature and unknown are independently opt-in");
        check(Candidates(defaults with { RotateUnknown = true }).SequenceEqual([g, pg, unknown]), "Allowing unknown does not enable manually flagged mature images");
        check(Candidates(settings).SequenceEqual([g, pg, mature, unknown]), "Both explicit opt-ins apply together");
        check(Candidates(low).Count == 0 && Candidates(settings with { RotateCovers = false }).Count == 0, "Disabled rotation builds no slideshow");

        RunVisualAnalysisAndSyncChecks(directory, check);
    }

    private static void RunVisualAnalysisAndSyncChecks(string directory, Action<bool, string> check)
    {
        // 1. Anime portrait with large peach skin area + cobalt blue accent + slate night sky:
        //    skin-tone de-bias must prevent muddy beige from winning over slate-blue/cobalt.
        const int w = 128, h = 72;
        var anime = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                byte r = 34, g = 45, b = 68; // deep slate-blue night backdrop
                if (x is >= 40 and <= 88 && y is >= 14 and <= 54)
                {
                    // Peach skin zone (H ~25°, S ~0.40, L ~0.76)
                    r = 228; g = 188; b = 160;
                }
                if (x is >= 42 and <= 58 && y is >= 14 and <= 30)
                {
                    // Cobalt-blue flower ornament (vivid jewel accent)
                    r = 64; g = 104; b = 224;
                }
                anime[i] = b; anime[i + 1] = g; anime[i + 2] = r; anime[i + 3] = 255;
            }
        }
        var animeResult = ThemeVisualAnalyzer.Analyze(anime, w, h, 16d / 9);
        var (animeTintH, _, _) = ThemeVisualAnalyzer.RgbToHsl(ThemeVisualAnalyzer.ParseRgb(animeResult.Palette.TintHex));
        var (darkCanvas, darkAccent) = ThemeVisualAnalyzer.SynthesizeColors(animeResult.Palette, day: false);
        var (darkCH, darkCS, darkCL) = ThemeVisualAnalyzer.RgbToHsl(darkCanvas);
        var (darkAH, darkAS, darkAL) = ThemeVisualAnalyzer.RgbToHsl(darkAccent);
        check(!animeResult.Palette.IsNeutral && animeTintH is >= 190 and <= 265,
            $"Skin-tone de-bias lets blue atmosphere win over peach skin (H={animeTintH:F1}, tint={animeResult.Palette.TintHex})");
        check(darkCL is >= 0.08 and <= 0.13 && darkCS <= 0.42 && darkAL is >= 0.70 and <= 0.82 && darkAS >= 0.60,
            $"Synthesized dark theme stays clean and luminous (canvas={darkCanvas.ToHex()} L={darkCL:F2}, accent={darkAccent.ToHex()} S={darkAS:F2} L={darkAL:F2}, H={darkCH:F0}/{darkAH:F0})");
        check(animeResult.Framing is { Zoom: 100, RailZoom: 100, FocusY: >= 14 and <= 52, RailY: >= 14 and <= 48 },
            $"Smart framing locks onto upper-middle subject without stale zoom (banner={animeResult.Framing.FocusX},{animeResult.Framing.FocusY} rail={animeResult.Framing.RailX},{animeResult.Framing.RailY})");

        // 2. Monochrome / silver-gray wallpaper stays cleanly neutral instead of amplifying noise.
        var mono = new byte[w * h * 4];
        for (int i = 0; i < mono.Length; i += 4)
        {
            byte v = (byte)(60 + ((i / 4) % 120));
            mono[i] = v; mono[i + 1] = v; mono[i + 2] = v; mono[i + 3] = 255;
        }
        var monoResult = ThemeVisualAnalyzer.Analyze(mono, w, h, 16d / 9);
        var (monoDarkCanvas, monoDarkAccent) = ThemeVisualAnalyzer.SynthesizeColors(monoResult.Palette, day: false);
        check(monoResult.Palette.IsNeutral && monoDarkCanvas.ToHex() == "13171E" && monoDarkAccent.ToHex() == "C6D4E6",
            "Monochrome wallpaper synthesizes crisp neutral slate palette");

        // 3. Multi-monitor ultrawide (32:9, 2 monitors) locks framing onto the primary monitor (left half).
        var dual = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                bool leftSubject = x is >= 20 and <= 40 && y is >= 12 and <= 36 && ((x + y) % 2 == 0);
                bool rightSubject = x is >= 90 and <= 118 && y is >= 35 and <= 65 && ((x + y) % 2 == 0);
                byte r = leftSubject ? (byte)230 : rightSubject ? (byte)255 : (byte)20;
                byte g = leftSubject ? (byte)110 : rightSubject ? (byte)200 : (byte)24;
                byte b = leftSubject ? (byte)160 : rightSubject ? (byte)60 : (byte)36;
                dual[i] = b; dual[i + 1] = g; dual[i + 2] = r; dual[i + 3] = 255;
            }
        }
        var dualResult = ThemeVisualAnalyzer.Analyze(dual, w, h, 32d / 9, monitorCount: 2);
        check(dualResult.Framing.FocusX <= 46 && dualResult.Framing.RailX <= 46,
            $"Multi-monitor ultrawide analysis locks primary monitor half (FocusX={dualResult.Framing.FocusX}, RailX={dualResult.Framing.RailX})");

        // 4. Letterbox bars are trimmed and scheme color parsing handles WE 0..1 RGB strings.
        check(ThemeVisualAnalyzer.ParseSchemeColorHex("0.20000 0.21176 0.28235") == "333648",
            "WE schemecolor normalized float triple converts accurately to hex");
        check(ThemeVisualAnalyzer.ParseSchemeColorHex("invalid") is null,
            "Invalid schemecolor safely returns null");

        // 5. DesktopWallpaperResolver resolves scene, image, video, wildcard override stamps, and rejects path traversal.
        string syncRoot = Path.Combine(directory, "desktop-sync-test");
        Directory.CreateDirectory(syncRoot);
        try
        {
            string sceneDir = Path.Combine(syncRoot, "scene1");
            Directory.CreateDirectory(sceneDir);
            File.WriteAllText(Path.Combine(sceneDir, "scene.pkg"), "pkg");
            File.WriteAllText(Path.Combine(sceneDir, "preview.jpg"), "jpg");
            File.WriteAllText(Path.Combine(sceneDir, "project.json"),
                """{"type":"Scene","file":"scene.json","preview":"preview.jpg","general":{"properties":{"schemecolor":{"value":"0.2 0.4 0.8"}}}}""");
            var sceneSrc = DesktopWallpaperResolver.ResolveActiveSource(Path.Combine(sceneDir, "scene.pkg"));
            check(sceneSrc is { WallpaperType: "scene", DirectImagePath: null, VideoPath: null, SchemeColorHex: "3366CC" }
                  && string.Equals(sceneSrc.PreviewPath, Path.Combine(sceneDir, "preview.jpg"), StringComparison.OrdinalIgnoreCase),
                "Scene wallpaper resolves local preview and schemecolor immediately");

            string imgDir = Path.Combine(syncRoot, "img1");
            Directory.CreateDirectory(imgDir);
            File.WriteAllText(Path.Combine(imgDir, "bg.png"), "png");
            File.WriteAllText(Path.Combine(imgDir, "project.json"),
                """{"type":"Image","file":"bg.png","preview":"../escape.jpg"}""");
            var imgSrc = DesktopWallpaperResolver.ResolveActiveSource(Path.Combine(imgDir, "project.json"));
            check(imgSrc is { WallpaperType: "image", PreviewPath: null }
                  && string.Equals(imgSrc.DirectImagePath, Path.Combine(imgDir, "bg.png"), StringComparison.OrdinalIgnoreCase),
                "Image wallpaper resolves direct full-res image and blocks preview path traversal");

            string themesDir = Path.Combine(syncRoot, "Themes");
            Directory.CreateDirectory(themesDir);
            string baseOverride = Path.Combine(themesDir, "WallpaperEngineOverride.jpg");
            string randOverride = Path.Combine(themesDir, "WallpaperEngineOverride_randomABC123.jpg");
            File.WriteAllText(baseOverride, "old-frame");
            File.SetLastWriteTimeUtc(baseOverride, new DateTime(2026, 12, 18, 8, 0, 0, DateTimeKind.Utc));
            File.WriteAllText(randOverride, "newer-random-frame");
            File.SetLastWriteTimeUtc(randOverride, new DateTime(2026, 12, 18, 8, 5, 0, DateTimeKind.Utc));
            var latest = DesktopWallpaperResolver.ReadLatestOverrideStamp(themesDir, baseOverride);
            check(latest.Exists && string.Equals(latest.Path, randOverride, StringComparison.OrdinalIgnoreCase),
                "Override stamp reader detects newer WallpaperEngineOverride_random*.jpg files");
        }
        finally
        {
            Directory.Delete(syncRoot, recursive: true);
        }

        // 6. ArtworkAccent round-trips cleanly and stays optional for older appearance.json profiles.
        var withAccent = new AppearanceSettings
        {
            Scene = SceneTheme.CustomId,
            ArtworkId = Guid.NewGuid().ToString("N"),
            ArtworkTint = "#334466",
            ArtworkAccent = "#5588ff"
        }.Normalize();
        check(withAccent.ArtworkAccent == "5588FF", "ArtworkAccent normalizes to uppercase 6-char hex");

        RunCardLayoutAndPersistenceChecks(directory, check);
    }

    private static void RunCardLayoutAndPersistenceChecks(string directory, Action<bool, string> check)
    {
        // Backward compatibility: legacy appearance.json omitting card fields defaults to 1:1 full cover + Overlay + 2 lines.
        File.WriteAllText(Path.Combine(directory, AppearanceSettings.FileName), """{"scene":"city"}""");
        var legacy = AppearanceSettings.Read(directory);
        check(legacy is
        {
            CardAspectRatio: CardAspectRatio.Square,
            CardInfoLayout: CardInfoLayout.Overlay,
            CardDensity: CardDensity.Standard,
            CardTitleLines: 2,
            CardShowTypeBadge: true,
            CardShowSizeBadge: true,
            CardShowRatingBadge: true,
            FillPreviews: true
        }, "Legacy appearance.json defaults to 1:1 Square cover, Overlay layout, Standard density, 2 title lines, and badges on");

        // Fresh install defaults also use 1:1 Square full covers.
        var fresh = AppearanceSettings.CreateFreshInstallDefault(glassModuleAvailable: false);
        check(fresh is
        {
            CardAspectRatio: CardAspectRatio.Square,
            CardInfoLayout: CardInfoLayout.Overlay,
            CardDensity: CardDensity.Standard,
            CardTitleLines: 2
        }, "Fresh install defaults use 1:1 Square covers and 2-line Overlay layout");

        // Full round-trip serialization of every card customization field.
        var customCard = fresh with
        {
            CardAspectRatio = CardAspectRatio.FourThree,
            CardInfoLayout = CardInfoLayout.Footer,
            CardDensity = CardDensity.Large,
            CardTitleLines = 1,
            FillPreviews = false,
            CardShowTypeBadge = false,
            CardShowSizeBadge = true,
            CardShowRatingBadge = false
        };
        customCard.Save(directory);
        var loaded = AppearanceSettings.Read(directory);
        check(loaded == customCard.Normalize(), "All custom card fields round-trip cleanly through appearance.json");

        // Enum & title line validation / clamping.
        var clamped = (customCard with
        {
            CardAspectRatio = (CardAspectRatio)99,
            CardInfoLayout = (CardInfoLayout)88,
            CardDensity = (CardDensity)77,
            CardTitleLines = 5
        }).Normalize();
        check(clamped is
        {
            CardAspectRatio: CardAspectRatio.Square,
            CardInfoLayout: CardInfoLayout.Overlay,
            CardDensity: CardDensity.Standard,
            CardTitleLines: 2
        }, "Invalid card enums fall back cleanly and CardTitleLines clamps to 1..2");

        var oneLine = (customCard with { CardTitleLines = 0 }).Normalize();
        check(oneLine.CardTitleLines == 1, "CardTitleLines lower bound clamps to 1");

        // Pure layout math invariants: 1:1 artwork slot is truly square (ArtWidth == ArtHeight).
        var squareMetrics = CardLayoutSpec.ComputeGridMetrics(
            viewportWidth: 1200,
            leftPadding: 14,
            rightPadding: 8,
            scrollbarWidth: 12,
            fresh,
            rasterizationScale: 1.25);
        check(squareMetrics.Columns >= 4
              && squareMetrics.ArtWidth == squareMetrics.ArtHeight
              && squareMetrics.FooterHeight == 0
              && Math.Abs(squareMetrics.ItemHeight - (squareMetrics.ArtHeight + CardLayoutSpec.TopPeekReserve + CardLayoutSpec.ItemGutter)) < 0.001,
            $"1:1 Overlay grid metrics preserve exact square art box (cols={squareMetrics.Columns}, art={squareMetrics.ArtWidth}x{squareMetrics.ArtHeight})");

        var footer2Metrics = CardLayoutSpec.ComputeGridMetrics(
            1200, 14, 8, 12,
            fresh with { CardInfoLayout = CardInfoLayout.Footer, CardTitleLines = 2 },
            rasterizationScale: 1.0);
        var footer1Metrics = CardLayoutSpec.ComputeGridMetrics(
            1200, 14, 8, 12,
            fresh with { CardInfoLayout = CardInfoLayout.Footer, CardTitleLines = 1 },
            rasterizationScale: 1.0);
        check(footer2Metrics.FooterHeight > footer1Metrics.FooterHeight
              && CardLayoutSpec.MetadataBarHeight(CardInfoLayout.Footer, 1, CardDensity.Compact) >= 47
              && CardLayoutSpec.MetadataBarHeight(CardInfoLayout.Footer, 2, CardDensity.Compact) >= 63
              && CardLayoutSpec.MetadataBarHeight(CardInfoLayout.Footer, 1, CardDensity.Standard) >= 51
              && CardLayoutSpec.MetadataBarHeight(CardInfoLayout.Footer, 2, CardDensity.Standard) >= 69,
            "Footer layout reserves non-clipping metadata height including 1 DIP top divider");

        var wideMetrics = CardLayoutSpec.ComputeGridMetrics(
            1200, 14, 8, 12,
            fresh with { CardAspectRatio = CardAspectRatio.Widescreen },
            rasterizationScale: 1.0);
        check(wideMetrics.ArtHeight < squareMetrics.ArtHeight
              && Math.Abs(wideMetrics.ArtHeight - Math.Floor(wideMetrics.ArtWidth * (9.0 / 16.0))) < 0.001,
            "Widescreen 16:9 option produces true 16:9 art ratio");

        var lowMemMetrics = CardLayoutSpec.ComputeGridMetrics(
            1200, 14, 8, 12,
            fresh with { CardDensity = CardDensity.Large, LowMemory = true },
            rasterizationScale: 1.5);
        check(lowMemMetrics.DecodeHeight <= CardLayoutSpec.LowMemoryDecodeCap
              && CardLayoutSpec.EstimateStaticBytes(squareMetrics.DecodeHeight, CardAspectRatio.Square)
                 < CardLayoutSpec.EstimateStaticBytes(squareMetrics.DecodeHeight, CardAspectRatio.Widescreen),
            "Low memory caps decode target <= 160px and 1:1 memory estimate is smaller than 16:9");

        check(CardLayoutSpec.ShowsFolderTopPeek(isFolder: true, CardInfoLayout.Overlay)
              && CardLayoutSpec.ShowsFolderTopPeek(isFolder: true, CardInfoLayout.Minimal)
              && !CardLayoutSpec.ShowsFolderTopPeek(isFolder: true, CardInfoLayout.Footer)
              && !CardLayoutSpec.ShowsFolderTopPeek(isFolder: false, CardInfoLayout.Overlay),
            "Folder top-peek indicator shows only for folders in Overlay/Minimal layouts");

        // Folder typography hierarchy: unmistakably larger than regular wallpapers, zero clipping in Overlay & Footer.
        foreach (var density in new[] { CardDensity.Compact, CardDensity.Standard, CardDensity.Large })
        {
            double wallTitle = CardLayoutSpec.TitleFontSize(density);
            double folderTitle = CardLayoutSpec.FolderTitleFontSize(density);
            double folderLh = CardLayoutSpec.FolderTitleLineHeight(density);
            double folderMeta = CardLayoutSpec.FolderMetaFontSize(density);
            check(folderTitle >= wallTitle + 5.0
                  && folderLh >= folderTitle * 1.30
                  && folderMeta >= 12.0
                  && folderMeta < folderTitle,
                $"Folder typography scale ({density}) stays bold, clear, and non-clipping ({folderTitle}/{folderLh}, meta {folderMeta} vs wallpaper {wallTitle})");

            foreach (var lines in new[] { 1, 2 })
            {
                double wallFooter = CardLayoutSpec.MetadataBarHeight(CardInfoLayout.Footer, lines, density, hasFolders: false);
                double folderFooter = CardLayoutSpec.MetadataBarHeight(CardInfoLayout.Footer, lines, density, hasFolders: true);
                var (fTop, fBot) = CardLayoutSpec.FolderFooterPadding(density);
                double minFolderFooter = 1.0 + fTop + fBot + (lines * folderLh) + CardLayoutSpec.FolderMetaSpacing(density) + CardLayoutSpec.FolderMetaRowMinHeight(density);
                check(folderFooter > wallFooter && folderFooter >= minFolderFooter,
                    $"Folder footer ({density}, {lines}L) reserves non-clipping height ({folderFooter} >= {minFolderFooter}, wall {wallFooter})");
            }

            foreach (var aspect in new[] { CardAspectRatio.Square, CardAspectRatio.FourThree, CardAspectRatio.Widescreen })
            {
                var metrics = CardLayoutSpec.ComputeGridMetrics(
                    1200, 14, 8, 12,
                    fresh with { CardDensity = density, CardAspectRatio = aspect, CardInfoLayout = CardInfoLayout.Overlay, CardTitleLines = 2 },
                    rasterizationScale: 1.0,
                    hasFolders: true);
                double overlayMin = CardLayoutSpec.OverlayMetaMinHeight(2, density, isFolder: true, aspect);
                check(overlayMin <= metrics.ArtHeight,
                    $"Folder overlay 2L scrim ({density}, {aspect}) fits inside art frame ({overlayMin} <= {metrics.ArtHeight})");
            }
        }

        check(CardLayoutSpec.MetadataBarHeight(CardInfoLayout.Footer, 1, CardDensity.Compact, hasFolders: false) == 48.0
              && CardLayoutSpec.MetadataBarHeight(CardInfoLayout.Footer, 2, CardDensity.Compact, hasFolders: false) == 64.0
              && CardLayoutSpec.MetadataBarHeight(CardInfoLayout.Footer, 1, CardDensity.Standard, hasFolders: false) == 52.0
              && CardLayoutSpec.MetadataBarHeight(CardInfoLayout.Footer, 2, CardDensity.Standard, hasFolders: false) == 70.0
              && CardLayoutSpec.MetadataBarHeight(CardInfoLayout.Footer, 1, CardDensity.Large, hasFolders: false) == 52.0
              && CardLayoutSpec.MetadataBarHeight(CardInfoLayout.Footer, 2, CardDensity.Large, hasFolders: false) == 70.0,
            "Wallpaper-only Footer bar heights remain completely unchanged");

        check(!string.IsNullOrEmpty(CardLayoutSpec.FormatWallpaperTypeLabel("scene"))
              && !string.IsNullOrEmpty(CardLayoutSpec.FormatWallpaperTypeLabel("video"))
              && string.IsNullOrEmpty(CardLayoutSpec.FormatWallpaperTypeLabel("unknown_type")),
            "Wallpaper type labels resolve known WE types cleanly and skip unknown types");

        File.Delete(Path.Combine(directory, AppearanceSettings.FileName));
    }
}
