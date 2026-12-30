using WallArchivist.Classification;
using WallArchivist.ClassificationChecks;
using WallArchivist.Services;

internal static class AppearanceChecks
{
    public static void Run(string directory, Action<bool, string> check)
    {
        var defaults = AppearanceSettings.Read(directory);
        check(SceneTheme.All.Select(t => t.Id).Distinct().Count() == 5 &&
              SceneTheme.All.All(t => t.Atlas != "Seasons" && new[] { t.Night, t.Day, t.NightAccent, t.DayAccent }.All(c => AppearanceSettings.Hex(c) == c)),
              "Five built-in scenes have valid light and dark palettes without Seasons.png");
        check(new[] { "winter", "noel", "sakura", "gothic" }.All(oldId => SceneTheme.Find(oldId).Id == SceneTheme.DefaultId),
              "All four removed themes fall back smoothly to city");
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
        // Backward compatibility: legacy appearance.json omitting card fields defaults to 1:1 full cover + Footer ("题注") + 2 lines.
        File.WriteAllText(Path.Combine(directory, AppearanceSettings.FileName), """{"scene":"city"}""");
        var legacy = AppearanceSettings.Read(directory);
        check(legacy is
        {
            CardAspectRatio: CardAspectRatio.Square,
            CardInfoLayout: CardInfoLayout.Footer,
            CardLayoutUserSet: false,
            CardDensity: CardDensity.Standard,
            CardTitleLines: 2,
            CardShowTypeBadge: true,
            CardShowSizeBadge: true,
            CardShowRatingBadge: true,
            FillPreviews: true
        }, "Legacy appearance.json defaults to 1:1 Square cover, Footer (Caption) layout, Standard density, 2 title lines, and badges on");

        // CardLayoutUserSet migration matrix:
        // - Old default "Overlay" without CardLayoutUserSet migrates to Footer.
        File.WriteAllText(Path.Combine(directory, AppearanceSettings.FileName), """{"scene":"city","cardInfoLayout":"Overlay"}""");
        var legacyOverlay = AppearanceSettings.Read(directory);
        check(legacyOverlay is { CardInfoLayout: CardInfoLayout.Footer, CardLayoutUserSet: false },
            "Legacy Overlay without CardLayoutUserSet migrates automatically to Footer (Caption)");

        // - Explicit legacy "Minimal" (never a default) is preserved even without CardLayoutUserSet.
        File.WriteAllText(Path.Combine(directory, AppearanceSettings.FileName), """{"scene":"city","cardInfoLayout":"Minimal"}""");
        var legacyMinimal = AppearanceSettings.Read(directory);
        check(legacyMinimal.CardInfoLayout == CardInfoLayout.Minimal,
            "Legacy Minimal choice is preserved during migration");

        // - Explicit user-chosen "Overlay" with CardLayoutUserSet=true is never overwritten.
        File.WriteAllText(Path.Combine(directory, AppearanceSettings.FileName), """{"scene":"city","cardInfoLayout":"Overlay","cardLayoutUserSet":true}""");
        var explicitOverlay = AppearanceSettings.Read(directory);
        check(explicitOverlay is { CardInfoLayout: CardInfoLayout.Overlay, CardLayoutUserSet: true },
            "Explicit Overlay with CardLayoutUserSet=true is preserved");

        // Fresh install defaults also use 1:1 Square full covers + Footer ("题注").
        var fresh = AppearanceSettings.CreateFreshInstallDefault(glassModuleAvailable: false);
        check(fresh is
        {
            CardAspectRatio: CardAspectRatio.Square,
            CardInfoLayout: CardInfoLayout.Footer,
            CardLayoutUserSet: false,
            CardDensity: CardDensity.Standard,
            CardTitleLines: 2
        }, "Fresh install defaults use 1:1 Square covers and 2-line Footer (Caption) layout");

        // Full round-trip serialization of every card customization field.
        var customCard = fresh with
        {
            CardAspectRatio = CardAspectRatio.FourThree,
            CardInfoLayout = CardInfoLayout.Overlay,
            CardLayoutUserSet = true,
            CardDensity = CardDensity.Large,
            CardTitleLines = 1,
            FillPreviews = false,
            CardShowTypeBadge = false,
            CardShowSizeBadge = true,
            CardShowRatingBadge = false
        };
        customCard.Save(directory);
        var loaded = AppearanceSettings.Read(directory);
        check(loaded == customCard.Normalize(), "All custom card fields including CardLayoutUserSet round-trip cleanly through appearance.json");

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
            CardInfoLayout: CardInfoLayout.Footer,
            CardDensity: CardDensity.Standard,
            CardTitleLines: 2
        }, "Invalid card enums fall back cleanly to Footer and CardTitleLines clamps to 1..2");

        var oneLine = (customCard with { CardTitleLines = 0 }).Normalize();
        check(oneLine.CardTitleLines == 1, "CardTitleLines lower bound clamps to 1");

        // Equal horizontal & vertical tile gaps (14 DIP == 14 DIP).
        check(Math.Abs((CardLayoutSpec.VerticalMarginGutter + CardLayoutSpec.TopPeekReserve) - CardLayoutSpec.ItemGutter) < 0.001,
            $"Grid horizontal and vertical tile spacing are equal ({CardLayoutSpec.ItemGutter} == {CardLayoutSpec.VerticalMarginGutter}+{CardLayoutSpec.TopPeekReserve})");

        // Pure layout math invariants: 1:1 artwork slot is truly square (ArtWidth == ArtHeight).
        var squareMetrics = CardLayoutSpec.ComputeGridMetrics(
            viewportWidth: 1200,
            leftPadding: 14,
            rightPadding: 8,
            scrollbarWidth: 12,
            fresh with { CardInfoLayout = CardInfoLayout.Overlay },
            rasterizationScale: 1.25);
        check(squareMetrics.Columns >= 4
              && squareMetrics.ArtWidth == squareMetrics.ArtHeight
              && squareMetrics.FooterHeight == 0
              && Math.Abs(squareMetrics.ItemHeight - (squareMetrics.ArtHeight + CardLayoutSpec.TopPeekReserve + CardLayoutSpec.VerticalMarginGutter)) < 0.001,
            $"1:1 Overlay grid metrics preserve exact square art box and equal gap (cols={squareMetrics.Columns}, art={squareMetrics.ArtWidth}x{squareMetrics.ArtHeight})");

        // Exact borderless Footer ("题注") and snug Frosted Overlay ("磨砂叠加") heights with integer typography (13/14/15, 18/19/21).
        check(CardLayoutSpec.MetadataBarHeight(CardInfoLayout.Footer, 2, CardDensity.Standard, hasFolders: false) == 69.0
              && CardLayoutSpec.MetadataBarHeight(CardInfoLayout.Footer, 1, CardDensity.Standard, hasFolders: false) == 50.0
              && CardLayoutSpec.MetadataBarHeight(CardInfoLayout.Footer, 1, CardDensity.Standard, hasFolders: true) == 59.0
              && CardLayoutSpec.OverlayMetaMinHeight(1, CardDensity.Standard, isFolder: false) == 53.0
              && CardLayoutSpec.OverlayMetaMinHeight(1, CardDensity.Standard, isFolder: true) == 61.0
              && CardLayoutSpec.MetadataBarHeight(CardInfoLayout.CleanOverlay, 2, CardDensity.Standard, hasFolders: false) == 0.0,
            "Caption (Footer), Frosted Overlay, and CleanOverlay heights match spec (single 69/50/53, folder 59/61, clean 0)");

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

        // Folder top-peek shows in ALL layouts because FolderIcon is removed.
        check(CardLayoutSpec.ShowsFolderTopPeek(isFolder: true, CardInfoLayout.Overlay)
              && CardLayoutSpec.ShowsFolderTopPeek(isFolder: true, CardInfoLayout.Minimal)
              && CardLayoutSpec.ShowsFolderTopPeek(isFolder: true, CardInfoLayout.Footer)
              && !CardLayoutSpec.ShowsFolderTopPeek(isFolder: false, CardInfoLayout.Footer)
              && !CardLayoutSpec.ShowsFolderTopPeek(isFolder: false, CardInfoLayout.Overlay),
            "Folder top-peek indicator shows for folders across Footer/Overlay/Minimal and never for single wallpapers");

        // Typography scale checks: integer Cuvii steps — single title 13/14/15 (18/19/21 line height), meta 11/12/13, folder meta 13/14/15.
        check(CardLayoutSpec.TitleFontSize(CardDensity.Compact) == 13.0
              && CardLayoutSpec.TitleFontSize(CardDensity.Standard) == 14.0
              && CardLayoutSpec.TitleFontSize(CardDensity.Large) == 15.0
              && CardLayoutSpec.TitleLineHeight(CardDensity.Compact) == 18.0
              && CardLayoutSpec.TitleLineHeight(CardDensity.Standard) == 19.0
              && CardLayoutSpec.TitleLineHeight(CardDensity.Large) == 21.0
              && CardLayoutSpec.MetaFontSize(CardDensity.Compact) == 11.0
              && CardLayoutSpec.MetaFontSize(CardDensity.Standard) == 12.0
              && CardLayoutSpec.MetaFontSize(CardDensity.Large) == 13.0
              && CardLayoutSpec.FolderMetaFontSize(CardDensity.Compact) == 13.0
              && CardLayoutSpec.FolderMetaFontSize(CardDensity.Standard) == 14.0
              && CardLayoutSpec.FolderMetaFontSize(CardDensity.Large) == 15.0,
            "Title/meta font scales match integer 13/14/15 (18/19/21), 11/12/13 (single), and 13/14/15 (folder)");

        // CleanOverlay enum preservation, 7-bit μ + 1-bit busy flag packing, 32x32 bottom-left sampling,
        // unified white text, and TaskbarTextOutline-aligned monotonic glyph shadow modulation.
        check((int)CardInfoLayout.CleanOverlay == 3
              && (fresh with { CardInfoLayout = CardInfoLayout.CleanOverlay }).Normalize().CardInfoLayout == CardInfoLayout.CleanOverlay
              && CardLayoutSpec.UsesOverlayInfo(CardInfoLayout.CleanOverlay)
              && !CardLayoutSpec.UsesFrostedBand(CardInfoLayout.CleanOverlay)
              && CardLayoutSpec.IsCleanOverlay(CardInfoLayout.CleanOverlay)
              && CardLayoutSpec.ShowsFolderTopPeek(isFolder: true, CardInfoLayout.CleanOverlay)
              && CardLayoutSpec.CleanOverlayTitle == new ArgbColor(0xFF, 0xF6, 0xF8, 0xFB)
              && CardLayoutSpec.CleanOverlayMeta == new ArgbColor(0xFF, 0xE3, 0xE7, 0xEE),
            "CleanOverlay=3 preserves enum order, bypasses frosted band clone, and locks Opus §2a #F6F8FB / solid #E3E7EE text");

        var (uDark, uDarkBusy) = CardLayoutSpec.UnpackRegionLuma(CardLayoutSpec.PackRegionLuma(0.45, 0.05));
        var (uGray, uGrayBusy) = CardLayoutSpec.UnpackRegionLuma(CardLayoutSpec.PackRegionLuma(0.54, 0.05));
        var (uLight, uLightBusy) = CardLayoutSpec.UnpackRegionLuma(CardLayoutSpec.PackRegionLuma(0.62, 0.17));
        var (_, uExactBusy) = CardLayoutSpec.UnpackRegionLuma(CardLayoutSpec.PackRegionLuma(0.20, 0.18));
        bool calmMonotonic = true;
        bool busyMonotonic = true;
        float prevCalm = -1f;
        float prevBusy = -1f;
        for (int q = 0; q <= 127; q++)
        {
            byte calmPacked = (byte)(q << 1);
            byte busyPackedSample = (byte)((q << 1) | 1);
            float calmOpacity = CardLayoutSpec.ResolveGlyphShadowOpacity(calmPacked);
            float busyOpacity = CardLayoutSpec.ResolveGlyphShadowOpacity(busyPackedSample);
            if (calmOpacity < prevCalm || busyOpacity < calmOpacity) calmMonotonic = false;
            if (busyOpacity < prevBusy) busyMonotonic = false;
            prevCalm = calmOpacity;
            prevBusy = busyOpacity;
        }
        check(uDark <= 0.45 && !uDarkBusy
              && uGray > 0.45 && uGray < 0.62 && !uGrayBusy
              && uLight >= 0.62 && !uLightBusy
              && uExactBusy
              && calmMonotonic && busyMonotonic
              && Math.Abs(CardLayoutSpec.ResolveGlyphShadowOpacity(0) - CardLayoutSpec.GlyphShadowMinOpacity) < 0.001f
              && Math.Abs(CardLayoutSpec.ResolveGlyphShadowOpacity(127 << 1) - 0.78f) < 0.001f
              && CardLayoutSpec.ResolveGlyphShadowOpacity(null) == CardLayoutSpec.GlyphShadowDefaultOpacity
              && Math.Abs(CardLayoutSpec.ResolveGlyphShadowDropOpacity(0.78f) - (0.78f * (220f / 256f))) < 0.001f,
            "CleanOverlay glyph shadow opacity matches TaskbarTextOutline (0.78 max, 220/256 drop) and scales monotonically with luma");

        // Verify 32x32 sampling strictly inspects rows 22..31, cols 0..23 (ignores pure white outside landing zone).
        byte[] sample32 = new byte[32 * 32 * 4];
        for (int y = 0; y < 32; y++)
        {
            for (int x = 0; x < 32; x++)
            {
                int i = (y * 32 + x) * 4;
                bool insideLanding = y >= 22 && x < 24;
                byte v = insideLanding ? (byte)20 : (byte)255;
                sample32[i] = sample32[i + 1] = sample32[i + 2] = v;
                sample32[i + 3] = 255;
            }
        }
        byte? darkZonePacked = CardLayoutSpec.ComputeBottomLeftRegionStats(sample32, 32, 32);
        check(darkZonePacked is not null
              && CardLayoutSpec.UnpackRegionLuma(darkZonePacked.Value).MeanLuma < 0.15
              && !CardLayoutSpec.IsLightCoverBottomPacked(darkZonePacked.Value),
            "32x32 landing-zone sampler inspects only rows 22..31 x cols 0..23");

        // Flip bottom-left half black / half white -> high σ (>= 0.18) forces busy bit and raises shadow floor.
        for (int y = 22; y < 32; y++)
        {
            for (int x = 0; x < 24; x++)
            {
                int i = (y * 32 + x) * 4;
                byte v = x < 12 ? (byte)0 : (byte)255;
                sample32[i] = sample32[i + 1] = sample32[i + 2] = v;
            }
        }
        byte? busyPacked = CardLayoutSpec.ComputeBottomLeftRegionStats(sample32, 32, 32);
        check(busyPacked is not null
              && CardLayoutSpec.UnpackRegionLuma(busyPacked.Value).IsBusy
              && CardLayoutSpec.ResolveGlyphShadowOpacity(busyPacked) >= CardLayoutSpec.GlyphShadowBusyFloor,
            "Busy high-variance landing zone sets low bit and enforces glyph shadow floor");

        // Theme-uniform Overlay shadow scaling (Dark mode rises with luma; Light mode rises as cover darkens).
        check(CardLayoutSpec.FrostedDecodeWidth == 48
              && CardLayoutSpec.FrostedDarkTint.A <= 0x38
              && CardLayoutSpec.FrostedLightTint.A <= 0x56
              && CardLayoutSpec.FrostedDarkTitle == new ArgbColor(0xFF, 0xFF, 0xFF, 0xFF)
              && CardLayoutSpec.FrostedDarkMeta.A >= 220
              && CardLayoutSpec.FrostedLightMeta.A >= 220
              && CardLayoutSpec.ResolveOverlayGlyphShadowOpacity(127 << 1, isLightTheme: false)
                 > CardLayoutSpec.ResolveOverlayGlyphShadowOpacity(0, isLightTheme: false)
              && CardLayoutSpec.ResolveOverlayGlyphShadowOpacity(0, isLightTheme: true)
                 > CardLayoutSpec.ResolveOverlayGlyphShadowOpacity(127 << 1, isLightTheme: true),
            "Overlay uses sheer frosted band (48px decode, light tint) with theme-uniform polarity and monotonic subtle glyph shadow");

        // Folder typography hierarchy: unmistakably larger than regular wallpapers, zero clipping in Overlay & Footer.
        foreach (var density in new[] { CardDensity.Compact, CardDensity.Standard, CardDensity.Large })
        {
            double wallTitle = CardLayoutSpec.TitleFontSize(density);
            double folderTitle = CardLayoutSpec.FolderTitleFontSize(density);
            double folderLh = CardLayoutSpec.FolderTitleLineHeight(density);
            double folderMeta = CardLayoutSpec.FolderMetaFontSize(density);
            check(folderTitle >= wallTitle + 4.5
                  && folderLh >= folderTitle * 1.30
                  && folderMeta >= 12.5
                  && folderMeta < folderTitle,
                $"Folder typography scale ({density}) stays bold, clear, and non-clipping ({folderTitle}/{folderLh}, meta {folderMeta} vs wallpaper {wallTitle})");

            foreach (var lines in new[] { 1, 2 })
            {
                double wallFooter = CardLayoutSpec.MetadataBarHeight(CardInfoLayout.Footer, lines, density, hasFolders: false);
                double folderFooter = CardLayoutSpec.MetadataBarHeight(CardInfoLayout.Footer, lines, density, hasFolders: true);
                var (fTop, fBot) = CardLayoutSpec.FolderFooterPadding(density);
                double minFolderFooter = fTop + fBot + (lines * folderLh) + CardLayoutSpec.FolderMetaSpacing(density) + CardLayoutSpec.FolderMetaRowMinHeight(density);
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
                    $"Folder overlay 2L band ({density}, {aspect}) fits inside art frame ({overlayMin} <= {metrics.ArtHeight})");
            }
        }

        // Bottom-strip perceptual luma sampling & 0.55 frosted threshold + solid fallback tokens.
        byte[] topWhiteBottomBlack = new byte[4 * 6 * 4];
        byte[] topBlackBottomWhite = new byte[4 * 6 * 4];
        byte[] allTransparent = new byte[4 * 4 * 4];
        for (int y = 0; y < 6; y++)
        {
            for (int x = 0; x < 4; x++)
            {
                int i = (y * 4 + x) * 4;
                byte aVal = y < 3 ? (byte)255 : (byte)0;
                byte bVal = y < 3 ? (byte)0 : (byte)255;
                topWhiteBottomBlack[i] = topWhiteBottomBlack[i + 1] = topWhiteBottomBlack[i + 2] = aVal;
                topWhiteBottomBlack[i + 3] = 255;
                topBlackBottomWhite[i] = topBlackBottomWhite[i + 1] = topBlackBottomWhite[i + 2] = bVal;
                topBlackBottomWhite[i + 3] = 255;
            }
        }
        var darkBottom = CardLayoutSpec.ComputeBottomStripLuma(topWhiteBottomBlack, 4, 6, sampleRows: 3);
        var lightBottom = CardLayoutSpec.ComputeBottomStripLuma(topBlackBottomWhite, 4, 6, sampleRows: 3);
        check(darkBottom == 0 && !CardLayoutSpec.IsLightCoverBottom(darkBottom.Value)
              && lightBottom == 255 && CardLayoutSpec.IsLightCoverBottom(lightBottom.Value)
              && CardLayoutSpec.ComputeBottomStripLuma(allTransparent, 4, 4, 3) is null
              && CardLayoutSpec.ComputeBottomStripLuma([], 0, 0, 3) is null
              && !CardLayoutSpec.IsLightCoverBottom(140)
              && CardLayoutSpec.IsLightCoverBottom(141),
            "Bottom-strip luma samples only bottom rows, handles empty/transparent input, and flips at >= 0.55");

        check(CardLayoutSpec.FrostedLightTint == new ArgbColor(0x52, 0xFF, 0xFF, 0xFF)
              && CardLayoutSpec.FrostedDarkTint == new ArgbColor(0x33, 0x08, 0x0C, 0x14)
              && CardLayoutSpec.FrostedLightSolidFallback == new ArgbColor(0xA6, 0xF4, 0xF6, 0xFA)
              && CardLayoutSpec.FrostedDarkSolidFallback == new ArgbColor(0x9E, 0x14, 0x19, 0x22)
              && CardLayoutSpec.FrostedTopHighlight == new ArgbColor(0x33, 0xFF, 0xFF, 0xFF),
            "Frosted overlay sheer glass tints, highlight hairline, and low-memory solid fallback tokens match spec");

        // ShortCountLabel vs CountLabel & KnownSizeCount tracking in ClassificationIndex.
        var optionSample = new FacetOption(new FacetKey(FacetKind.Work, "demo"), "Demo", 12);
        check(optionSample.ShortCountLabel == "12 张" && optionSample.CountLabel == "12 张壁纸",
            "FacetOption ShortCountLabel uses compact count while CountLabel remains full for accessibility");

        var indexRules = new ClassificationRules(1, [new WorkRule("w1", "DemoWork", null, null)], null, null);
        var idx = new ClassificationIndex(
            [
                new ClassificationInput("a.json", "1", "DemoWork A", null, "scene", [], [], null, null),
                new ClassificationInput("b.json", "2", "DemoWork B", null, "video", [], [], null, null)
            ],
            indexRules);
        var opts = idx.Options(
            FacetKind.Work,
            ["a.json", "b.json"],
            [],
            metricsFor: k => new WallpaperSortMetrics(0, k == "a.json" ? 1_073_741_824L : 0L, 0, 0, 0, 0, 0, false));
        check(opts.Count == 1 && opts[0].TotalBytes == 1_073_741_824L && opts[0].KnownSizeCount == 1,
            "ClassificationIndex aggregates TotalBytes and KnownSizeCount independently of sort order");

        // Three-toggle metadata composition matrix (Type / Size / Rating) + sort badge slot routing.
        var r18Slots = CardLayoutSpec.ResolveSingleCardMetaSlots(true, "视频", true, "1.2G", true, ArchiveRating.Adult, null, sortedByDiskSize: false);
        var mildSlots = CardLayoutSpec.ResolveSingleCardMetaSlots(true, "场景", true, "836M", true, ArchiveRating.Mild, null, sortedByDiskSize: true);
        var nsfwSlots = CardLayoutSpec.ResolveSingleCardMetaSlots(true, "场景", true, "836M", true, ArchiveRating.Nsfw, null, sortedByDiskSize: false);
        var gSlots = CardLayoutSpec.ResolveSingleCardMetaSlots(true, "场景", true, "836M", true, ArchiveRating.Safe, null, sortedByDiskSize: false);
        var sizeOnlySlots = CardLayoutSpec.ResolveSingleCardMetaSlots(false, "视频", true, "1.2G", false, ArchiveRating.Adult, null, sortedByDiskSize: false);
        var ratingOnlySlots = CardLayoutSpec.ResolveSingleCardMetaSlots(false, "视频", false, "1.2G", true, ArchiveRating.Adult, null, sortedByDiskSize: false);
        var emptySlots = CardLayoutSpec.ResolveSingleCardMetaSlots(false, "视频", false, "1.2G", false, ArchiveRating.Adult, null, sortedByDiskSize: false);
        var sortBadgeSlots = CardLayoutSpec.ResolveSingleCardMetaSlots(true, "视频", true, "1.2 GB", true, ArchiveRating.Adult, "12万 订", sortedByDiskSize: false);
        var sortHiddenSlots = CardLayoutSpec.ResolveSingleCardMetaSlots(true, "视频", false, "1.2 GB", true, ArchiveRating.Adult, "12万 订", sortedByDiskSize: false);

        check(r18Slots.TypeToken == "视频" && r18Slots.SizeToken == "1.2G" && !r18Slots.BoldSize && r18Slots.RightRating.Label == "R-18" && !r18Slots.TrailingLeftRating.HasValue
              && mildSlots.TypeToken == "场景" && mildSlots.SizeToken == "836M" && mildSlots.BoldSize && mildSlots.RightRating.Label == "轻度"
              && nsfwSlots.RightRating.Label == "大尺度"
              && !gSlots.RightRating.HasValue && !gSlots.TrailingLeftRating.HasValue
              && sizeOnlySlots.TypeToken == "" && sizeOnlySlots.SizeToken == "1.2G" && !sizeOnlySlots.HasRight
              && !ratingOnlySlots.HasLeft && ratingOnlySlots.RightRating.Label == "R-18"
              && !emptySlots.HasLeft && !emptySlots.HasRight
              && sortBadgeSlots.RightSortBadge == "12万 订" && sortBadgeSlots.TrailingLeftRating.Label == "R-18" && !sortBadgeSlots.RightRating.HasValue
              && sortHiddenSlots.RightSortBadge == "" && sortHiddenSlots.RightRating.Label == "R-18" && !sortHiddenSlots.TrailingLeftRating.HasValue
              && CardLayoutSpec.FormatFolderMetaInline("12 张", true, "1.2G", "最高 12万") == "12 张 · 1.2G · 最高 12万"
              && CardLayoutSpec.FormatFolderMetaInline("12 张", false, "1.2G", "最高 12万") == "12 张"
              && CardLayoutSpec.FormatFolderMetaRight(true, "1.2G", "最高 12万") == "1.2G · 最高 12万"
              && CardLayoutSpec.FormatFolderMetaRight(false, "1.2G", "最高 12万") == "",
            "All three card metadata toggles compose single-card slots and folder text rows cleanly without pills");

        // Verify zero #070B12 scrim, zero 64x32 feathered scrim brush, zero R18Badge pill, zero FolderIcon,
        // and confirm reusable behind-text Composition DropShadow + GetAlphaMask() with Unloaded cleanup.
        string? repoRoot = CheckTestHelpers.FindRepoRoot();
        if (repoRoot is not null)
        {
            string itemXaml = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "WallpaperItem.xaml"));
            string itemCode = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "WallpaperItem.xaml.cs"));
            string itemLayoutOnly = string.Join("\n", File.ReadAllLines(Path.Combine(repoRoot, "WallArchivist", "Views", "WallpaperItem.Layout.cs"))
                .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));
            string itemGlyphShadowOnly = string.Join("\n", File.ReadAllLines(Path.Combine(repoRoot, "WallArchivist", "Views", "WallpaperItem.GlyphShadow.cs"))
                .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));
            string itemLayoutCode = itemLayoutOnly + "\n" + itemGlyphShadowOnly;
            string itemXamlNorm = itemXaml.Replace("\r\n", "\n", StringComparison.Ordinal);
            check(!itemXaml.Contains("R18Badge", StringComparison.Ordinal)
                  && !itemXaml.Contains("FolderIcon", StringComparison.Ordinal)
                  && itemXaml.Contains("BandImage", StringComparison.Ordinal)
                  && itemXaml.Contains("TitleShadowHost\" HorizontalAlignment=\"Stretch\" VerticalAlignment=\"Stretch\"", StringComparison.Ordinal)
                  && itemXaml.Contains("MetaLeftShadowHost\" HorizontalAlignment=\"Stretch\" VerticalAlignment=\"Stretch\"", StringComparison.Ordinal)
                  && itemXaml.Contains("MetaRightShadowHost\" HorizontalAlignment=\"Stretch\" VerticalAlignment=\"Stretch\"", StringComparison.Ordinal)
                  && !itemXaml.Contains("NumeralAlignment=\"Tabular\"", StringComparison.Ordinal)
                  && !itemLayoutCode.Contains("s_cleanOverlayScrimBrush", StringComparison.Ordinal)
                  && !itemLayoutCode.Contains("BuildCleanOverlayScrimBgra", StringComparison.Ordinal)
                  && itemLayoutCode.Contains("DropShadow", StringComparison.Ordinal)
                  && itemLayoutCode.Contains("GetAlphaMask", StringComparison.Ordinal)
                  && itemLayoutCode.Contains("QuadDilatedDrop", StringComparison.Ordinal)
                  && itemLayoutCode.Contains("DualMicroOffset", StringComparison.Ordinal)
                  && !itemLayoutCode.Contains("_mask?.Dispose", StringComparison.Ordinal)
                  && !itemLayoutCode.Contains("_target.IsLoaded", StringComparison.Ordinal)
                  && !itemGlyphShadowOnly.Contains("private GlyphShadowMode _mode;", StringComparison.Ordinal)
                  && itemGlyphShadowOnly.Contains("dq is not null && dq.TryEnqueue(FlushPostLayoutSync)", StringComparison.Ordinal)
                  && itemLayoutCode.Contains("ClearGlyphShadows", StringComparison.Ordinal)
                  && itemLayoutCode.Contains("ThemeService.Active.Mode == ElementTheme.Light", StringComparison.Ordinal)
                  && itemLayoutCode.Contains("_target.RenderSize.Width", StringComparison.Ordinal)
                  && itemLayoutCode.Contains("LayoutUpdated += Target_LayoutUpdated", StringComparison.Ordinal)
                  && itemLayoutCode.Contains("LineHeightProperty", StringComparison.Ordinal)
                  && itemLayoutCode.Contains("MaxLinesProperty", StringComparison.Ordinal)
                  && itemLayoutCode.Contains("TextWrappingProperty", StringComparison.Ordinal)
                  && itemLayoutCode.Contains("TextTrimmingProperty", StringComparison.Ordinal)
                  && itemLayoutCode.Contains("ApplyOverlaySurfaceBrushes(ThemeService.Active.Current)", StringComparison.Ordinal)
                  && itemLayoutOnly.Contains("applyBrushes: false", StringComparison.Ordinal)
                  && itemLayoutOnly.Contains("applyOverlayBrushes: false", StringComparison.Ordinal)
                  && itemXamlNorm.Contains("x:Name=\"TitleText\" FontSize=\"14\" FontWeight=\"SemiBold\"\n                                   HorizontalAlignment=\"Left\"", StringComparison.Ordinal)
                  && itemXamlNorm.Contains("x:Name=\"MetaLeftText\" FontSize=\"12\" FontWeight=\"Normal\"\n                                       HorizontalAlignment=\"Left\"", StringComparison.Ordinal)
                  && itemCode.Contains("ClearGlyphShadows", StringComparison.Ordinal)
                  && !itemLayoutCode.Contains("TextSecondaryBrush", StringComparison.Ordinal)
                  && !itemLayoutCode.Contains("070B12", StringComparison.OrdinalIgnoreCase)
                  && !itemLayoutCode.Contains("7, 11, 18", StringComparison.Ordinal),
                "Card XAML/layout (split Layout + GlyphShadow) uses RenderSize-aligned 4-way dilated DropShadow+GetAlphaMask, checks TryEnqueue return value, deduplicates overlay brush calls, drops unused _mode, and has zero legacy scrim/R18Badge/FolderIcon/#070B12");

            string textShadowCode = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "TextShadowHelper.cs"));
            float tightBlur = CardLayoutSpec.GlyphShadowTightBlurRadius;
            float dropBlur = CardLayoutSpec.GlyphShadowDropBlurRadius;
            check(!textShadowCode.Contains("entry.Mask?.Dispose", StringComparison.Ordinal)
                  && textShadowCode.Contains("!ReferenceEquals(entry.Mask, nextMask)", StringComparison.Ordinal)
                  && textShadowCode.Contains("target.RenderSize.Width", StringComparison.Ordinal)
                  && textShadowCode.Contains("LayoutUpdated += Host_LayoutUpdated", StringComparison.Ordinal)
                  && textShadowCode.Contains("FontWeightProperty", StringComparison.Ordinal)
                  && CardLayoutSpec.GlyphShadowTightOffsets.Length == 4
                  && CardLayoutSpec.GlyphShadowLowMemOffsets.Length == 2
                  && tightBlur >= 1.5f && tightBlur <= 2.5f
                  && dropBlur >= 4.0f && dropBlur <= 6.5f,
                "TextShadowHelper never disposes borrowed GetAlphaMask() brushes, uses RenderSize + post-layout LayoutUpdated sync, and CleanOverlay uses 4-way tight dilation + soft drop (2-layer LowMemory fallback)");
        }

        check(!string.IsNullOrEmpty(CardLayoutSpec.FormatWallpaperTypeLabel("scene"))
              && !string.IsNullOrEmpty(CardLayoutSpec.FormatWallpaperTypeLabel("video"))
              && string.IsNullOrEmpty(CardLayoutSpec.FormatWallpaperTypeLabel("unknown_type")),
            "Wallpaper type labels resolve known WE types cleanly and skip unknown types");

        RunCoverRotationConfigChecks(directory, check);
        File.Delete(Path.Combine(directory, AppearanceSettings.FileName));
    }

    private static void RunCoverRotationConfigChecks(string directory, Action<bool, string> check)
    {
        // Backward compatibility: legacy appearance.json omitting rotation pattern/transition defaults to Random + 300ms.
        File.WriteAllText(Path.Combine(directory, AppearanceSettings.FileName), """{"scene":"city","intervalSeconds":12}""");
        var legacy = AppearanceSettings.Read(directory);
        check(legacy is { CoverRotationPattern: CoverRotationPattern.Random, CoverTransitionMs: 300, IntervalSeconds: 12 },
            "Legacy appearance.json defaults CoverRotationPattern to Random and CoverTransitionMs to 300ms");

        // All 6 patterns and transition presets round-trip through appearance.json.
        foreach (var pattern in Enum.GetValues<CoverRotationPattern>())
        {
            int transition = CoverRotationScheduler.TransitionDurationPresetsMs[(int)pattern % CoverRotationScheduler.TransitionDurationPresetsMs.Length];
            var saved = legacy with { CoverRotationPattern = pattern, CoverTransitionMs = transition, IntervalSeconds = 20 };
            saved.Save(directory);
            var loaded = AppearanceSettings.Read(directory);
            check(loaded.CoverRotationPattern == pattern && loaded.CoverTransitionMs == transition && loaded.IntervalSeconds == 20,
                $"Rotation pattern {pattern} and transition {transition}ms round-trip cleanly");
        }

        // Clamping and invalid enum fallback.
        var lowClamp = (legacy with { CoverTransitionMs = -50, CoverRotationPattern = (CoverRotationPattern)99 }).Normalize();
        var edgeLow = (legacy with { CoverTransitionMs = 199 }).Normalize();
        var highClamp = (legacy with { CoverTransitionMs = 2001 }).Normalize();
        var exactHigh = (legacy with { CoverTransitionMs = 2000 }).Normalize();
        var customMid = (legacy with { CoverTransitionMs = 800 }).Normalize();
        check(lowClamp is { CoverTransitionMs: 200, CoverRotationPattern: CoverRotationPattern.Random }
              && edgeLow.CoverTransitionMs == 200
              && highClamp.CoverTransitionMs == 2000
              && exactHigh.CoverTransitionMs == 2000
              && customMid.CoverTransitionMs == 800,
            "CoverTransitionMs clamps to 200..2000 and invalid CoverRotationPattern falls back to Random");

        // Deliberate isolation from ThemePresetStore: preset snapshot neither stores nor overwrites rotation preferences.
        var presetSnapshot = ThemePresetSettings.FromAppearance(legacy with
        {
            Scene = "gilt",
            CoverRotationPattern = CoverRotationPattern.DiagonalWave,
            CoverTransitionMs = 1500,
            IntervalSeconds = 60,
            RotateCovers = false
        });
        string presetJson = System.Text.Json.JsonSerializer.Serialize(presetSnapshot, ClassificationRules.JsonOptions);
        check(!presetJson.Contains("coverRotationPattern", StringComparison.OrdinalIgnoreCase)
              && !presetJson.Contains("coverTransitionMs", StringComparison.OrdinalIgnoreCase),
            "ThemePresetSettings deliberately excludes CoverRotationPattern and CoverTransitionMs");

        var currentPrefs = legacy with
        {
            Scene = "city",
            CoverRotationPattern = CoverRotationPattern.Checkerboard,
            CoverTransitionMs = 1000,
            IntervalSeconds = 8,
            RotateCovers = true
        };
        var applied = presetSnapshot.ApplyTo(currentPrefs);
        check(applied.Scene == "gilt"
              && applied.CoverRotationPattern == CoverRotationPattern.Checkerboard
              && applied.CoverTransitionMs == 1000
              && applied.IntervalSeconds == 8
              && applied.RotateCovers,
            "Applying a theme preset preserves user's local rotation pattern, transition duration, interval, and toggle");

        // Source-level regression guards for timer wiring, transition plumbing, preview cleanup, and guardrails.
        string? repoRoot = CheckTestHelpers.FindRepoRoot();
        if (repoRoot is not null)
        {
            string coversCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "MainPage.Covers.cs"));
            string itemCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "WallpaperItem.xaml.cs"));
            string appearanceCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "MainPage.Appearance.cs"));
            check(coversCs.Contains("ThemeService.Active.ThemeChanged += Covers_ThemeChanged", StringComparison.Ordinal)
                  && coversCs.Contains("ThemeService.Active.ThemeChanged -= Covers_ThemeChanged", StringComparison.Ordinal)
                  && coversCs.Contains("CardLayoutSpec.ComputeGridMetrics(", StringComparison.Ordinal)
                  && coversCs.Contains("CoverRotationScheduler.ComputeCycleDelays(", StringComparison.Ordinal)
                  && coversCs.Contains("UpdateCoverTimer()", StringComparison.Ordinal)
                  && itemCs.Contains("CoverTransitionMs", StringComparison.Ordinal)
                  && !itemCs.Contains("TimeSpan.FromMilliseconds(CoverCrossfadeStateMachine.CrossfadeDurationMs)", StringComparison.Ordinal)
                  && appearanceCs.Contains("_rotationPreviewTimer", StringComparison.Ordinal)
                  && appearanceCs.Contains("timer.Tick -= RotationPreviewTimer_Tick", StringComparison.Ordinal),
                "Covers timer reacts live to ThemeChanged, uses cached grid columns, passes CoverTransitionMs, and releases preview timer");
        }
    }
}
