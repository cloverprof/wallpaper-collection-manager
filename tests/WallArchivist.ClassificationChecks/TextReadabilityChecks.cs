using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class TextReadabilityChecks
{
    public static void Run(Action<bool, string> check)
    {
        // 1. Defaults
        var defaults = new AppearanceSettings();
        check(defaults.TextReadability == TextReadabilityMode.Auto,
            "TextReadability defaults to Auto");

        // 2. Zone 1: Dark & calm -> white ink, zero shadow
        var darkCalm = TextReadabilityMath.Evaluate(TextReadabilityMode.Auto, new RegionVisualStats(0.15, 0.08));
        check(!darkCalm.UseDarkInk && !darkCalm.UseShadow,
            "Zone 1 (dark & calm) uses white ink with zero shadow");

        var boundaryDark = TextReadabilityMath.Evaluate(TextReadabilityMode.Auto, new RegionVisualStats(0.419, 0.219));
        check(!boundaryDark.UseDarkInk && !boundaryDark.UseShadow,
            "Zone 1 upper boundary (luma=0.419, std=0.219) stays white ink with zero shadow");

        // 3. Zone 2: Uniform bright / white -> dark charcoal ink, zero shadow
        var brightCalm = TextReadabilityMath.Evaluate(TextReadabilityMode.Auto, new RegionVisualStats(0.95, 0.02));
        check(brightCalm.UseDarkInk && !brightCalm.UseShadow,
            "Zone 2 (uniform white) switches to dark charcoal ink with zero shadow");

        var boundaryBright = TextReadabilityMath.Evaluate(TextReadabilityMode.Auto, new RegionVisualStats(0.621, 0.219));
        check(boundaryBright.UseDarkInk && !boundaryBright.UseShadow,
            "Zone 2 lower boundary (luma=0.621, std=0.219) uses dark ink with zero shadow");

        // 4. Zone 3: Mid-gray dead zone (0.42..0.62) -> higher-contrast ink + subtle GPU soft shadow
        var midGrayLow = TextReadabilityMath.Evaluate(TextReadabilityMode.Auto, new RegionVisualStats(0.45, 0.05));
        check(!midGrayLow.UseDarkInk && midGrayLow.UseShadow
              && midGrayLow.ShadowColor == TextReadabilityMath.DarkShadowColor
              && midGrayLow.ShadowBlurRadius == 5f && midGrayLow.ShadowOpacity == 0.52f,
            "Zone 3 (mid-gray 0.45) keeps white ink with subtle dark soft shadow");

        var midGrayHigh = TextReadabilityMath.Evaluate(TextReadabilityMode.Auto, new RegionVisualStats(0.58, 0.05));
        check(midGrayHigh.UseDarkInk && midGrayHigh.UseShadow
              && midGrayHigh.ShadowColor == TextReadabilityMath.LightShadowColor
              && midGrayHigh.ShadowBlurRadius == 5f && midGrayHigh.ShadowOpacity == 0.52f,
            "Zone 3 (mid-gray 0.58) flips to dark ink with subtle light soft shadow");

        // 5. Zone 3: High local variance / busy art -> shadow even when mean luma is dark or bright
        var busyDark = TextReadabilityMath.Evaluate(TextReadabilityMode.Auto, new RegionVisualStats(0.25, 0.30));
        check(!busyDark.UseDarkInk && busyDark.UseShadow && busyDark.ShadowColor == TextReadabilityMath.DarkShadowColor,
            "Zone 3 (busy dark art, stddev >= 0.22) enables dark soft shadow");

        var busyBright = TextReadabilityMath.Evaluate(TextReadabilityMode.Auto, new RegionVisualStats(0.78, 0.28));
        check(busyBright.UseDarkInk && busyBright.UseShadow && busyBright.ShadowColor == TextReadabilityMath.LightShadowColor,
            "Zone 3 (busy bright art, stddev >= 0.22) enables light soft shadow");

        // 6. Zone 3: Low-opacity translucent glass -> shadow even on calm dark or calm bright surface
        var glassDark = TextReadabilityMath.Evaluate(TextReadabilityMode.Auto, new RegionVisualStats(0.10, 0.02), isLowOpacityTranslucent: true);
        check(!glassDark.UseDarkInk && glassDark.UseShadow,
            "Zone 3 (low-opacity translucent dark glass) enables soft shadow for uncertain desktop backdrop");

        var glassBright = TextReadabilityMath.Evaluate(TextReadabilityMode.Auto, new RegionVisualStats(0.95, 0.02), isLowOpacityTranslucent: true);
        check(glassBright.UseDarkInk && glassBright.UseShadow,
            "Zone 3 (low-opacity translucent bright glass) enables soft shadow for uncertain desktop backdrop");

        var preferWhite = TextReadabilityMath.Evaluate(TextReadabilityMode.Auto, new RegionVisualStats(0.60, 0.05), preferWhiteOnDarkGlass: true);
        check(!preferWhite.UseDarkInk && preferWhite.UseShadow,
            "preferWhiteOnDarkGlass keeps white ink with dark shadow above 0.56");

        var preferWhiteNearWhite = TextReadabilityMath.Evaluate(TextReadabilityMode.Auto, new RegionVisualStats(0.95, 0.02), preferWhiteOnDarkGlass: true);
        check(!preferWhiteNearWhite.UseDarkInk && preferWhiteNearWhite.UseShadow
              && preferWhiteNearWhite.ShadowColor == TextReadabilityMath.DarkShadowColor,
            "preferWhiteOnDarkGlass never flips Zone 2 to dark ink even on near-white art");

        // 6b. Task 25 regressions: Dark Mode translucent sidebar & warm peach banner vs pure white snow
        var darkGlassPeachPrefs = defaults with { Finish = WindowFinish.Glass, Surface = 38 };
        var darkGlassRail = RailTransparencyMath.Compute(true, WindowFinish.Glass, darkGlassPeachPrefs);
        double darkPeachMidScrim = RailTransparencyMath.ScrimProfile(light: false, RailTransparencyMath.ArtworkLuma("E8B8A8"),
            darkGlassRail.IsTranslucent, darkGlassRail.ScrimScale)[2].Alpha;
        var darkGlassPeachRail = TextReadabilityMath.EvaluateRail(
            TextReadabilityMode.Auto,
            new RegionVisualStats(0.65, 0.10),
            hasPersonalArt: true,
            darkGlassRail,
            panePerceptualLuma: 0.12,
            midScrimAlpha: darkPeachMidScrim,
            darkMode: true);
        check(darkGlassRail.IsTranslucent && Math.Abs(darkGlassRail.ArtOpacity - 0.4328f) < 0.01f
              && !darkGlassPeachRail.UseDarkInk && darkGlassPeachRail.UseShadow
              && darkGlassPeachRail.ShadowColor == TextReadabilityMath.DarkShadowColor,
            "Dark Mode + translucent glass + peach wallpaper (luma=0.65, artOpacity~0.43) keeps white ink with soft dark shadow");

        var darkGlassWhiteHighSurface = RailTransparencyMath.Compute(true, WindowFinish.Glass, defaults with { Finish = WindowFinish.Glass, Surface = 85 });
        var darkGlassWhiteRail = TextReadabilityMath.EvaluateRail(
            TextReadabilityMode.Auto,
            new RegionVisualStats(0.92, 0.04),
            hasPersonalArt: true,
            darkGlassWhiteHighSurface,
            panePerceptualLuma: 0.14,
            midScrimAlpha: 0.50,
            darkMode: true);
        check(!darkGlassWhiteRail.UseDarkInk && darkGlassWhiteRail.UseShadow
              && darkGlassWhiteRail.ShadowColor == TextReadabilityMath.DarkShadowColor,
            "Dark Mode + translucent glass + pure white wallpaper NEVER flips sidebar text to black ink");

        var darkGlassCalmDarkRail = TextReadabilityMath.EvaluateRail(
            TextReadabilityMode.Auto,
            new RegionVisualStats(0.15, 0.06),
            hasPersonalArt: true,
            darkGlassWhiteHighSurface,
            panePerceptualLuma: 0.12,
            midScrimAlpha: 0.40,
            darkMode: true);
        check(!darkGlassCalmDarkRail.UseDarkInk && !darkGlassCalmDarkRail.UseShadow,
            "Dark Mode + high-opacity glass + dark calm wallpaper stays white ink with zero shadow");

        var darkBannerPeach = TextReadabilityMath.Evaluate(
            TextReadabilityMode.Auto,
            new RegionVisualStats(0.65, 0.10),
            darkMode: true);
        check(!darkBannerPeach.UseDarkInk && darkBannerPeach.UseShadow
              && darkBannerPeach.ShadowColor == TextReadabilityMath.DarkShadowColor,
            "Dark Mode + top banner warm peach (luma=0.65) stays crisp white ink with soft dark shadow");

        var darkBannerPastel = TextReadabilityMath.Evaluate(
            TextReadabilityMode.Auto,
            new RegionVisualStats(0.76, 0.10),
            darkMode: true);
        check(!darkBannerPastel.UseDarkInk && darkBannerPastel.UseShadow
              && darkBannerPastel.ShadowColor == TextReadabilityMath.DarkShadowColor,
            "Dark Mode + top banner pastel (luma=0.76 < 0.78) stays crisp white ink with soft dark shadow");

        var darkBannerSnow = TextReadabilityMath.Evaluate(
            TextReadabilityMode.Auto,
            new RegionVisualStats(0.86, 0.08),
            darkMode: true);
        check(!darkBannerSnow.UseDarkInk && darkBannerSnow.UseShadow
              && darkBannerSnow.ShadowColor == TextReadabilityMath.DarkShadowColor,
            "Dark Mode + pure white snow NEVER flips to black ink (stays white ink with soft dark shadow)");

        var darkBannerBusySnow = TextReadabilityMath.Evaluate(
            TextReadabilityMode.Auto,
            new RegionVisualStats(0.86, 0.25),
            darkMode: true);
        check(!darkBannerBusySnow.UseDarkInk && darkBannerBusySnow.UseShadow
              && darkBannerBusySnow.ShadowColor == TextReadabilityMath.DarkShadowColor,
            "Dark Mode + busy white snow (stddev=0.25 >= 0.18) keeps white ink with soft dark shadow");

        var darkSolidSnowRail = TextReadabilityMath.EvaluateRail(
            TextReadabilityMode.Auto,
            new RegionVisualStats(0.86, 0.08),
            hasPersonalArt: true,
            RailTransparencyMath.Compute(false, WindowFinish.Solid, defaults),
            panePerceptualLuma: 0.14,
            midScrimAlpha: 0.50,
            darkMode: true);
        check(!darkSolidSnowRail.UseDarkInk && darkSolidSnowRail.UseShadow
              && darkSolidSnowRail.ShadowColor == TextReadabilityMath.DarkShadowColor,
            "Dark Mode + solid opaque sidebar + pure white snow stays white ink with soft dark shadow");

        var lightSolidDarkRail = TextReadabilityMath.EvaluateRail(
            TextReadabilityMode.Auto,
            new RegionVisualStats(0.10, 0.05),
            hasPersonalArt: true,
            RailTransparencyMath.Compute(false, WindowFinish.Solid, defaults),
            panePerceptualLuma: 0.92,
            midScrimAlpha: 0.30,
            darkMode: false);
        check(lightSolidDarkRail.UseDarkInk,
            "Light Mode + solid sidebar + dark wallpaper NEVER flips sidebar text to white ink");

        var lightBannerPeach = TextReadabilityMath.Evaluate(
            TextReadabilityMode.Auto,
            new RegionVisualStats(0.65, 0.10),
            defaultUseDarkInk: true,
            darkMode: false);
        check(lightBannerPeach.UseDarkInk && !lightBannerPeach.UseShadow,
            "Light Mode + bright peach wallpaper (luma=0.65) keeps natural dark ink");

        var lightGlassBrightRail = TextReadabilityMath.EvaluateRail(
            TextReadabilityMode.Auto,
            new RegionVisualStats(0.72, 0.08),
            hasPersonalArt: true,
            darkGlassRail,
            panePerceptualLuma: 0.92,
            midScrimAlpha: 0.30,
            darkMode: false);
        check(lightGlassBrightRail.UseDarkInk,
            "Light Mode + translucent glass + bright wallpaper keeps natural dark ink");

        // 7. AlwaysShadow mode
        var alwaysDark = TextReadabilityMath.Evaluate(TextReadabilityMode.AlwaysShadow, new RegionVisualStats(0.10, 0.02));
        check(!alwaysDark.UseDarkInk && alwaysDark.UseShadow
              && alwaysDark.ShadowColor == TextReadabilityMath.DarkShadowColor
              && alwaysDark.ShadowBlurRadius == 5f,
            "AlwaysShadow on dark calm background applies #99000000 shadow behind white text");

        var alwaysBright = TextReadabilityMath.Evaluate(TextReadabilityMode.AlwaysShadow, new RegionVisualStats(0.92, 0.02));
        check(alwaysBright.UseDarkInk && alwaysBright.UseShadow
              && alwaysBright.ShadowColor == TextReadabilityMath.LightShadowColor
              && alwaysBright.ShadowBlurRadius == 5f,
            "AlwaysShadow on bright calm background applies #A6FFFFFF shadow behind dark text");

        // 8. Off mode
        var offDarkDefault = TextReadabilityMath.Evaluate(TextReadabilityMode.Off, new RegionVisualStats(0.95, 0.40), defaultUseDarkInk: false);
        check(!offDarkDefault.UseDarkInk && !offDarkDefault.UseShadow,
            "Off mode suppresses shadow and keeps scene default white ink");

        var offLightDefault = TextReadabilityMath.Evaluate(TextReadabilityMode.Off, new RegionVisualStats(0.10, 0.40), defaultUseDarkInk: true);
        check(offLightDefault.UseDarkInk && !offLightDefault.UseShadow,
            "Off mode suppresses shadow and keeps light-theme dark ink");

        // 9. HighContrast & LowMemory fallbacks (never create shadows)
        var hcAlways = TextReadabilityMath.Evaluate(TextReadabilityMode.AlwaysShadow, new RegionVisualStats(0.50, 0.40),
            defaultUseDarkInk: true, highContrast: true);
        check(hcAlways.UseDarkInk && !hcAlways.UseShadow,
            "HighContrast disables shadows even in AlwaysShadow mode and keeps system ink");

        var lowMemAlways = TextReadabilityMath.Evaluate(TextReadabilityMode.AlwaysShadow, new RegionVisualStats(0.92, 0.02),
            lowMemory: true);
        check(lowMemAlways.UseDarkInk && !lowMemAlways.UseShadow,
            "LowMemory disables shadows in AlwaysShadow mode while keeping high-contrast ink");

        var lowMemZone3 = TextReadabilityMath.Evaluate(TextReadabilityMode.Auto, new RegionVisualStats(0.50, 0.35),
            isLowOpacityTranslucent: true, lowMemory: true);
        check(!lowMemZone3.UseShadow,
            "LowMemory disables shadows in Auto Zone 3");

        // 10. Perceptual luma & overlay compositing math
        check(Math.Abs(TextReadabilityMath.PerceptualLuma(128, 128, 128) - 0.502) < 0.01,
            "PerceptualLuma maps mid-gray #808080 near 0.50");
        var composited = TextReadabilityMath.CompositeOver(new RegionVisualStats(0.80, 0.40), 0.0, 0.5);
        check(Math.Abs(composited.MeanLuma - 0.40) < 0.001 && Math.Abs(composited.LumaStdDev - 0.20) < 0.001,
            "CompositeOver scales mean and stddev linearly under dark shade");

        var lowGlassRail = RailTransparencyMath.Compute(true, WindowFinish.Glass, defaults with { Surface = 0 });
        var highGlassRail = RailTransparencyMath.Compute(true, WindowFinish.Glass, defaults with { Surface = 85 });
        check(TextReadabilityMath.IsRailLowOpacityTranslucent(lowGlassRail, 0.12)
              && !TextReadabilityMath.IsRailLowOpacityTranslucent(highGlassRail, 0.55),
            "IsRailLowOpacityTranslucent flags airy glass and clears near-opaque rails");
        check(TextReadabilityMath.IsBannerLowOpacityTranslucent(true, true, WindowFinish.Glass, 10)
              && !TextReadabilityMath.IsBannerLowOpacityTranslucent(true, true, WindowFinish.Glass, 60)
              && !TextReadabilityMath.IsBannerLowOpacityTranslucent(true, false, WindowFinish.Solid, 0),
            "IsBannerLowOpacityTranslucent responds to transparency finish and surface");

        // 11. Regional pixel sampling (ThemeVisualAnalyzer)
        const int w = 96, h = 54;
        var whiteImg = SolidBgra(w, h, 250, 250, 250);
        var whiteStats = ThemeVisualAnalyzer.AnalyzeReadability(whiteImg, w, h, 16d / 9, 50, 50, 100, 50, 50, 100);
        var whiteDecision = TextReadabilityMath.Evaluate(TextReadabilityMode.Auto, whiteStats.BannerTitle);
        check(whiteStats.BannerTitle.MeanLuma > 0.95 && whiteStats.BannerTitle.LumaStdDev < 0.01
              && whiteDecision.UseDarkInk && !whiteDecision.UseShadow,
            "Uniform white wallpaper samples as Zone 2 (dark ink, zero shadow)");

        var midImg = SolidBgra(w, h, 128, 128, 128);
        var midStats = ThemeVisualAnalyzer.AnalyzeReadability(midImg, w, h, 16d / 9, 50, 50, 100, 50, 50, 100);
        var midDecision = TextReadabilityMath.Evaluate(TextReadabilityMode.Auto, midStats.BannerTitle);
        check(Math.Abs(midStats.BannerTitle.MeanLuma - 0.502) < 0.01 && midDecision.UseShadow,
            "Uniform mid-gray wallpaper samples as Zone 3 (soft shadow)");

        var busyImg = CheckerBgra(w, h, 20, 235);
        var busyStats = ThemeVisualAnalyzer.AnalyzeReadability(busyImg, w, h, 16d / 9, 50, 50, 100, 50, 50, 100);
        check(busyStats.BannerTitle.LumaStdDev > 0.35
              && TextReadabilityMath.Evaluate(TextReadabilityMode.Auto, busyStats.BannerTitle).UseShadow,
            "High-contrast busy checkerboard wallpaper triggers Zone 3 soft shadow");

        // Wave B5 P1-9 regression: inline 96px BGRA video readability sample differentiates bright vs busy frames cleanly.
        var brightVideoSample = SolidBgra(96, 54, 244, 244, 244);
        var brightVideoStats = ThemeVisualAnalyzer.AnalyzeReadability(brightVideoSample, 96, 54, 16d / 9, 50, 50, 100, 50, 50, 100);
        var brightVideoBanner = TextReadabilityMath.Evaluate(TextReadabilityMode.Auto, brightVideoStats.BannerTitle, darkMode: true);
        check(brightVideoStats.BannerTitle.MeanLuma > 0.90 && brightVideoStats.BannerTitle.LumaStdDev < 0.02
              && !brightVideoBanner.UseDarkInk && brightVideoBanner.UseShadow,
            "Inline 96px bright video sample in Dark Mode stays white ink with soft dark shadow");

        // Split image: dark left half (title zone), pure white right half (caption button zone)
        var splitImg = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                byte v = x < w / 2 ? (byte)20 : (byte)250;
                int i = (y * w + x) * 4;
                splitImg[i] = v; splitImg[i + 1] = v; splitImg[i + 2] = v; splitImg[i + 3] = 255;
            }
        var splitStats = ThemeVisualAnalyzer.AnalyzeReadability(splitImg, w, h, 16d / 9, 50, 50, 100, 10, 50, 100);
        var splitLeftRail = ThemeVisualAnalyzer.AnalyzeReadability(splitImg, w, h, 16d / 9, 50, 50, 100, 90, 50, 100);
        check(!TextReadabilityMath.Evaluate(TextReadabilityMode.Auto, splitStats.BannerTitle).UseDarkInk
              && TextReadabilityMath.Evaluate(TextReadabilityMode.Auto, splitStats.BannerCaption).UseDarkInk
              && !TextReadabilityMath.Evaluate(TextReadabilityMode.Auto, splitStats.Rail).UseDarkInk
              && TextReadabilityMath.Evaluate(TextReadabilityMode.Auto, splitLeftRail.Rail).UseDarkInk,
            "Split wallpaper picks independent ink for title, caption buttons, and shifted RailX crop");

        // 4-row atlas test (row 0 dark, row 1 white, row 2 mid-gray, row 3 dark)
        const int aw = 64, ah = 64;
        var atlas = new byte[aw * ah * 4];
        for (int y = 0; y < ah; y++)
        {
            int row = y / 16;
            byte v = row switch { 1 => 245, 2 => 128, _ => 24 };
            for (int x = 0; x < aw; x++)
            {
                int i = (y * aw + x) * 4;
                atlas[i] = v; atlas[i + 1] = v; atlas[i + 2] = v; atlas[i + 3] = 255;
            }
        }
        var row0 = ThemeVisualAnalyzer.AnalyzeAtlasRow(atlas, aw, ah, row: 0, rows: 4);
        var row1 = ThemeVisualAnalyzer.AnalyzeAtlasRow(atlas, aw, ah, row: 1, rows: 4);
        var row2 = ThemeVisualAnalyzer.AnalyzeAtlasRow(atlas, aw, ah, row: 2, rows: 4);
        check(row0.BannerTitle.MeanLuma < 0.20 && row1.BannerTitle.MeanLuma > 0.90
              && Math.Abs(row2.BannerTitle.MeanLuma - 0.50) < 0.02,
            "AnalyzeAtlasRow isolates individual built-in theme strip rows accurately");

        // 12. appearance.json round-trip & backward compatibility
        string dir = Path.Combine(Path.GetTempPath(), "wallarchivist-readability-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Combine(dir, AppearanceSettings.FileName);
            File.WriteAllText(file, """{"scene":"city","finish":0}""");
            check(AppearanceSettings.Read(dir).TextReadability == TextReadabilityMode.Auto,
                "Legacy appearance.json without textReadability defaults to Auto");

            foreach (var mode in new[] { TextReadabilityMode.Auto, TextReadabilityMode.AlwaysShadow, TextReadabilityMode.Off })
            {
                var saved = defaults with { TextReadability = mode };
                saved.Save(dir);
                check(AppearanceSettings.Read(dir).TextReadability == mode,
                    $"appearance.json round-trips TextReadability={mode}");
            }

            File.WriteAllText(file, """{"scene":"city","textReadability":99}""");
            check(AppearanceSettings.Read(dir).TextReadability == TextReadabilityMode.Auto,
                "Invalid TextReadability enum value normalizes safely to Auto");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }

        RunOklchAndFolderChromeChecks(check);
        RunGlassSecondaryInkChecks(check);
    }

    private static void RunOklchAndFolderChromeChecks(Action<bool, string> check)
    {
        // 13. Björn Ottosson Oklab/OKLCH round-trip precision across neutrals, primaries, and screenshot colors
        RgbColor[] samples =
        [
            new(0, 0, 0),
            new(255, 255, 255),
            new(128, 128, 128),
            new(255, 0, 0),
            new(0, 255, 0),
            new(0, 0, 255),
            new(0xA0, 0xA8, 0xCD),
            new(0x86, 0xAD, 0xE6),
            new(0xE1, 0xE9, 0xF5),
            new(0xBA, 0xB2, 0xAC)
        ];
        int maxChannelErr = 0;
        foreach (var src in samples)
        {
            var oklch = OklchColorMath.RgbToOklch(src);
            var round = OklchColorMath.OklchToRgb(oklch);
            maxChannelErr = Math.Max(maxChannelErr, Math.Abs(src.R - round.R));
            maxChannelErr = Math.Max(maxChannelErr, Math.Abs(src.G - round.G));
            maxChannelErr = Math.Max(maxChannelErr, Math.Abs(src.B - round.B));
        }
        check(maxChannelErr <= 1, $"OKLCH round-trip stays within <=1 byte across sRGB samples (maxErr={maxChannelErr})");

        var bgSampleOklch = OklchColorMath.RgbToOklch(0xA0, 0xA8, 0xCD);
        var accentSampleOklch = OklchColorMath.RgbToOklch(0x86, 0xAD, 0xE6);
        check(Math.Abs(bgSampleOklch.L - 0.738) < 0.01 && Math.Abs(accentSampleOklch.L - 0.741) < 0.01,
            "OKLCH reproduces #A0A8CD (~0.738) and #86ADE6 (~0.741) lightness collision");

        // Hue-preserving gamut clamping for out-of-gamut high-chroma target
        var clamped = OklchColorMath.OklchToRgb(0.88, 0.35, 257.8);
        var clampedBack = OklchColorMath.RgbToOklch(clamped);
        double clampedHueDelta = CircularHueDelta(clampedBack.H, 257.8);
        check(clampedBack.L is > 0.85 and < 0.91 && clampedHueDelta < 3.0,
            $"OKLCH gamut clamp preserves lightness and hue (L={clampedBack.L:F3}, dH={clampedHueDelta:F2})");

        // 14. 4th sampling region: FolderChrome isolates the band directly below the banner crop
        const int fw = 96, fh = 54;
        var bandImg = new byte[fw * fh * 4];
        for (int y = 0; y < fh; y++)
        {
            byte r = y >= 37 ? (byte)0xA0 : (byte)20;
            byte g = y >= 37 ? (byte)0xA8 : (byte)24;
            byte b = y >= 37 ? (byte)0xCD : (byte)34;
            for (int x = 0; x < fw; x++)
            {
                int i = (y * fw + x) * 4;
                bandImg[i] = b; bandImg[i + 1] = g; bandImg[i + 2] = r; bandImg[i + 3] = 255;
            }
        }
        var bandStats = ThemeVisualAnalyzer.AnalyzeReadability(bandImg, fw, fh, 16d / 9, 50, 50, 100, 50, 50, 100);
        check(bandStats.BannerTitle.MeanLuma < 0.20 && bandStats.FolderChrome.MeanLuma >= 0.64,
            $"FolderChrome samples strip below banner crop independently (banner={bandStats.BannerTitle.MeanLuma:F3}, folder={bandStats.FolderChrome.MeanLuma:F3})");

        // 15. FolderChrome ambient scrim threshold & vertical feathering stops
        double darkScrim = FolderChromeReadabilityMath.ComputeScrimAlpha(0.25, isLightSurface: false);
        double belowThresh = FolderChromeReadabilityMath.ComputeScrimAlpha(0.549, isLightSurface: false);
        double atThresh = FolderChromeReadabilityMath.ComputeScrimAlpha(0.55, isLightSurface: false);
        double blueGlassScrim = FolderChromeReadabilityMath.ComputeScrimAlpha(TextReadabilityMath.PerceptualLuma(0xA0, 0xA8, 0xCD), isLightSurface: false);
        double maxScrim = FolderChromeReadabilityMath.ComputeScrimAlpha(1.0, isLightSurface: false);
        double lightScrim = FolderChromeReadabilityMath.ComputeScrimAlpha(0.95, isLightSurface: true);
        double hcScrim = FolderChromeReadabilityMath.ComputeScrimAlpha(0.95, isLightSurface: false, highContrast: true);
        check(darkScrim == 0.0 && belowThresh == 0.0,
            "FolderChrome scrim stays completely invisible (alpha=0) below luma 0.55");
        check(Math.Abs(atThresh - 0.045) < 0.001 && blueGlassScrim is > 0.14 and < 0.17 && Math.Abs(maxScrim - 0.32) < 0.0001,
            $"FolderChrome scrim ramps smoothly and clamps at 0.32 (at0.55={atThresh:F3}, blue={blueGlassScrim:F3}, max={maxScrim:F3})");
        check(lightScrim == 0.0 && hcScrim == 0.0,
            "FolderChrome dark scrim is skipped on light adaptive polarity and HighContrast");

        var featherStops = FolderChromeReadabilityMath.ComputeScrimStops(blueGlassScrim);
        check(featherStops.Length == 4
              && featherStops[0] == (0.0, 0.0)
              && Math.Abs(featherStops[1].Offset - 0.25) < 1e-9 && Math.Abs(featherStops[1].Alpha - blueGlassScrim) < 1e-9
              && Math.Abs(featherStops[2].Offset - 0.75) < 1e-9 && Math.Abs(featherStops[2].Alpha - blueGlassScrim) < 1e-9
              && featherStops[3] == (1.0, 0.0),
            "FolderChrome vertical feather stops follow 0->0, 0.25->a, 0.75->a, 1->0");

        var seamBg = new RgbColor(0x14, 0x1D, 0x2E);
        var seamTop = FolderChromeReadabilityMath.CompositeWashColor(seamBg, 112, 0.0);
        var seamBottom = FolderChromeReadabilityMath.CompositeWashColor(seamBg, 0, 0.0);
        check(seamTop.A == 112 && seamTop.R == seamBg.R && seamTop.G == seamBg.G && seamTop.B == seamBg.B && seamBottom.A == 0,
            "CompositeWashColor preserves Horizon join edge at offset 0 and fades cleanly to alpha 0 at offset 1");

        // 16. Same-hue bright blue wallpaper (#A0A8CD) accent lift, hover/pressed, secondary count & shadow
        var baseAccent = new RgbColor(0x86, 0xAD, 0xE6);
        var brightBlueStats = bandStats.FolderChrome;
        var darkPolarityBright = FolderChromeReadabilityMath.Evaluate(baseAccent, brightBlueStats, isLightSurface: false);
        var outAccent = OklchColorMath.RgbToOklch(darkPolarityBright.AccentColor);
        var outHover = OklchColorMath.RgbToOklch(darkPolarityBright.AccentHoverColor);
        var outPressed = OklchColorMath.RgbToOklch(darkPolarityBright.AccentPressedColor);
        var outSec = OklchColorMath.RgbToOklch(darkPolarityBright.SecondaryCountColor);
        double dL = outAccent.L - bgSampleOklch.L;
        double dH = CircularHueDelta(outAccent.H, accentSampleOklch.H);
        check(Math.Abs(brightBlueStats.MeanOklabL - bgSampleOklch.L) < 0.002,
            $"FolderChrome carries exact Oklab L (got={brightBlueStats.MeanOklabL:F3}, expected={bgSampleOklch.L:F3})");
        check(darkPolarityBright.OverrideColors
              && dL >= 0.178
              && outAccent.L is >= 0.855 and <= 0.935
              && outAccent.C <= 0.082
              && dH < 4.0,
            $"Bright-blue same-hue accent lifts dL~0.18 into [0.86,0.93] with C<=0.08 and locked hue (rgb=#{darkPolarityBright.AccentColor.ToHex()}, dL={dL:F3}, L={outAccent.L:F3}, C={outAccent.C:F3}, dH={dH:F2})");
        check(Math.Abs(outHover.L - 0.96) < 0.01 && Math.Abs(outPressed.L - 0.82) < 0.01,
            $"Hyperlink hover/pressed stay hue-locked at L~0.96 / L~0.82 (hover={outHover.L:F3}, pressed={outPressed.L:F3})");
        check(Math.Abs(outSec.L - 0.93) < 0.01 && outSec.C <= 0.018,
            $"Secondary count shifts to soft L~0.93 with subtle theme tint (L={outSec.L:F3}, C={outSec.C:F3})");
        check(darkPolarityBright.ShadowDecision.UseShadow
              && darkPolarityBright.ShadowDecision.TightGlyphShadow
              && darkPolarityBright.ShadowDecision.ShadowBlurRadius == FolderChromeReadabilityMath.TightShadowBlurRadius
              && darkPolarityBright.ShadowDecision.ShadowOffsetY == FolderChromeReadabilityMath.TightShadowDropOffsetY
              && darkPolarityBright.ShadowDecision.ShadowOpacity > 0.50f,
            $"FolderChrome tight glyph shadow scales smoothly on bright blue glass (opacity={darkPolarityBright.ShadowDecision.ShadowOpacity:F3})");

        // Continuous shadow curve: zero cliff at luma 0.55; mid-gray glass (0.45..0.54) gets crisp tight shadow.
        var darkWall = FolderChromeReadabilityMath.Evaluate(baseAccent, RegionVisualStats.DarkCalm, isLightSurface: false);
        var midGray45 = FolderChromeReadabilityMath.Evaluate(baseAccent, new RegionVisualStats(0.45, 0.05), isLightSurface: false);
        var midGray549 = FolderChromeReadabilityMath.Evaluate(baseAccent, new RegionVisualStats(0.549, 0.05), isLightSurface: false);
        var midGray550 = FolderChromeReadabilityMath.Evaluate(baseAccent, new RegionVisualStats(0.550, 0.05), isLightSurface: false);
        var busyMid = FolderChromeReadabilityMath.Evaluate(baseAccent, new RegionVisualStats(0.45, 0.25), isLightSurface: false);
        check(darkWall.ScrimAlpha == 0.0
              && darkWall.ShadowDecision.UseShadow && darkWall.ShadowDecision.TightGlyphShadow
              && Math.Abs(OklchColorMath.RgbToOklch(darkWall.AccentColor).L - 0.86) < 0.01,
            $"Dark wallpaper keeps FolderChrome scrim=0, soft tight shadow={darkWall.ShadowDecision.ShadowOpacity:F3}, and accent at L~0.86");
        check(midGray45.ShadowDecision.UseShadow && midGray45.ShadowDecision.TightGlyphShadow
              && midGray45.ShadowDecision.ShadowOpacity > darkWall.ShadowDecision.ShadowOpacity
              && midGray549.ShadowDecision.ShadowOpacity > midGray45.ShadowDecision.ShadowOpacity
              && Math.Abs(midGray550.ShadowDecision.ShadowOpacity - midGray549.ShadowDecision.ShadowOpacity) < 0.005f
              && darkPolarityBright.ShadowDecision.ShadowOpacity > midGray550.ShadowDecision.ShadowOpacity
              && busyMid.ShadowDecision.ShadowOpacity >= FolderChromeReadabilityMath.TightShadowBusyFloor,
            $"FolderChrome tight shadow ramps continuously with zero 0.55 cliff (dark={darkWall.ShadowDecision.ShadowOpacity:F3}, 0.45={midGray45.ShadowDecision.ShadowOpacity:F3}, 0.549={midGray549.ShadowDecision.ShadowOpacity:F3}, 0.550={midGray550.ShadowDecision.ShadowOpacity:F3}, bright={darkPolarityBright.ShadowDecision.ShadowOpacity:F3}, busy={busyMid.ShadowDecision.ShadowOpacity:F3})");

        // Source guards: TextShadowHelper drops stale IsLoaded gates and supports tight multi-layer mode without disposing borrowed masks.
        string repoSrc = NativeImageStreamGuardChecks.FindProductionSourceRoot();
        string textShadowSrc = File.ReadAllText(Path.Combine(repoSrc, "Views", "TextShadowHelper.cs"));
        string shellSrc = File.ReadAllText(Path.Combine(repoSrc, "Views", "MainPage.Shell.cs"));
        string textShadowCodeOnly = CheckTestHelpers.StripLineComments(textShadowSrc);
        check(!textShadowCodeOnly.Contains("target.IsLoaded", StringComparison.Ordinal)
              && !textShadowCodeOnly.Contains("_scrollViewer.IsLoaded", StringComparison.Ordinal)
              && textShadowSrc.Contains("TightGlyphShadow", StringComparison.Ordinal)
              && textShadowSrc.Contains("singleLayerFallback", StringComparison.Ordinal)
              && FolderChromeReadabilityMath.TightShadowOffsets.Length == 4
              && shellSrc.Contains("_folderNoticeShadow", StringComparison.Ordinal)
              && shellSrc.Contains("ClassificationNoticeUndoLabel", StringComparison.Ordinal),
            "TextShadowHelper drops stale IsLoaded gates, supports 4-way tight+drop mode with single-layer fallback, and wires FolderChrome notice undo shadow");

        // LowMemory and TextReadabilityMode.Off suppress FolderChrome shadow
        var lowMemFolder = FolderChromeReadabilityMath.Evaluate(baseAccent, brightBlueStats, isLightSurface: false, lowMemory: true);
        var offFolder = FolderChromeReadabilityMath.Evaluate(baseAccent, brightBlueStats, isLightSurface: false, mode: TextReadabilityMode.Off);
        check(!lowMemFolder.ShadowDecision.UseShadow && !offFolder.ShadowDecision.UseShadow,
            "LowMemory and TextReadabilityMode.Off suppress FolderChrome soft shadow");

        // 17. Mirror light-surface polarity (IsLightAdaptiveSurface == true)
        var lightMirror = FolderChromeReadabilityMath.Evaluate(baseAccent, new RegionVisualStats(0.92, 0.04), isLightSurface: true);
        var lightAccent = OklchColorMath.RgbToOklch(lightMirror.AccentColor);
        var lightSec = OklchColorMath.RgbToOklch(lightMirror.SecondaryCountColor);
        check(lightMirror.ScrimAlpha == 0.0 && !lightMirror.ShadowDecision.UseShadow
              && lightAccent.L is >= 0.375 and <= 0.505
              && lightAccent.C <= 0.082
              && Math.Abs(lightSec.L - 0.40) < 0.015,
            $"Light polarity mirrors accent to [0.38,0.50] and secondary count to L~0.40 (accentL={lightAccent.L:F3}, secL={lightSec.L:F3})");

        // HighContrast disables FolderChrome color override, scrim, and shadow
        var hcFolder = FolderChromeReadabilityMath.Evaluate(baseAccent, brightBlueStats, isLightSurface: false, highContrast: true);
        check(!hcFolder.OverrideColors && hcFolder.ScrimAlpha == 0.0 && !hcFolder.ShadowDecision.UseShadow,
            "HighContrast bypasses FolderChrome overrides, scrim, and shadow");
    }

    private static void RunGlassSecondaryInkChecks(Action<bool, string> check)
    {
        // 1. Validate the four-quadrant polarity-locked glass secondary ink tokens & contrast math.
        RgbColor darkBg = new(0x10, 0x19, 0x2B);
        RgbColor darkAltBg = new(0x1E, 0x24, 0x30);
        RgbColor lightBg = new(0xF2, 0xF4, 0xF8);
        RgbColor whiteBg = new(0xFF, 0xFF, 0xFF);

        RgbColor darkInk = new(0xEE, 0xF2, 0xFA);
        RgbColor lightInk = new(0x14, 0x18, 0x1F);
        var darkInkOklch = OklchColorMath.RgbToOklch(darkInk);
        check(darkInkOklch.L >= 0.93 && darkInkOklch.C <= 0.015,
            $"Glass dark-mode ink #EEF2FA satisfies OKLCH L>=0.93 and C<=0.015 (L={darkInkOklch.L:F3}, C={darkInkOklch.C:F3})");

        double captionDarkContrast = ContrastRatio(Composite(darkInk, 0xC7 / 255d, darkBg), darkBg);
        double captionDarkAltContrast = ContrastRatio(Composite(darkInk, 0xC7 / 255d, darkAltBg), darkAltBg);
        double iconDarkContrast = ContrastRatio(Composite(darkInk, 0xD9 / 255d, darkBg), darkBg);
        double captionLightContrast = ContrastRatio(Composite(lightInk, 0xB3 / 255d, lightBg), lightBg);
        double captionWhiteContrast = ContrastRatio(Composite(lightInk, 0xB3 / 255d, whiteBg), whiteBg);
        double iconLightContrast = ContrastRatio(Composite(lightInk, 0xBF / 255d, lightBg), lightBg);
        check(captionDarkContrast >= 7.0 && captionDarkAltContrast >= 6.5 && iconDarkContrast >= 9.0
              && captionLightContrast >= 5.5 && captionWhiteContrast >= 6.0 && iconLightContrast >= 6.5,
            $"GlassCaptionInk/GlassIconInk achieve crisp WCAG contrast across dark & light surfaces (cd={captionDarkContrast:F2}, cd2={captionDarkAltContrast:F2}, id={iconDarkContrast:F2}, cl={captionLightContrast:F2}, cw={captionWhiteContrast:F2}, il={iconLightContrast:F2})");

        // 2. Semantic XAML DOM & behavioral guards (attribute-order/formatting independent).
        string repoSrc = NativeImageStreamGuardChecks.FindProductionSourceRoot();
        var mainXamlDoc = CheckTestHelpers.LoadXaml(Path.Combine(repoSrc, "Views", "MainPage.xaml"));
        string shell = File.ReadAllText(Path.Combine(repoSrc, "Views", "MainPage.Shell.cs"));
        string railHints = File.ReadAllText(Path.Combine(repoSrc, "Views", "MainPage.RailHints.cs"));
        string wpConfig = File.ReadAllText(Path.Combine(repoSrc, "Views", "MainPage.WallpaperConfig.cs"));
        string savedViews = File.ReadAllText(Path.Combine(repoSrc, "Views", "MainPage.SavedViews.cs"));
        string shadowSrc = CheckTestHelpers.StripLineComments(File.ReadAllText(Path.Combine(repoSrc, "Views", "TextShadowHelper.cs")));
        string glyphShadowSrc = CheckTestHelpers.StripLineComments(File.ReadAllText(Path.Combine(repoSrc, "Views", "WallpaperItem.GlyphShadow.cs")));

        // Verify four-quadrant polarity-locked glass ink tokens & 0.8x secondary shadow scale exist semantically.
        check(shell.Contains("GlassCaptionInkDark", StringComparison.Ordinal)
              && shell.Contains("GlassCaptionInkLight", StringComparison.Ordinal)
              && shell.Contains("GlassIconInkDark", StringComparison.Ordinal)
              && shell.Contains("GlassIconInkLight", StringComparison.Ordinal)
              && shell.Contains("GlassSecondaryShadowScale", StringComparison.Ordinal),
            "MainPage.Shell.cs defines four-quadrant GlassCaptionInk/GlassIconInk tokens and GlassSecondaryShadowScale");

        var trailingStyle = CheckTestHelpers.FindXamlByKey(mainXamlDoc, "RailTrailingIcon");
        var railSectionStyle = CheckTestHelpers.FindXamlByKey(mainXamlDoc, "RailSection");
        bool hasCharSpacing = railSectionStyle is not null && railSectionStyle.Elements()
            .Any(e => e.Name.LocalName == "Setter"
                      && CheckTestHelpers.XamlAttr(e, "Property") == "CharacterSpacing"
                      && int.TryParse(CheckTestHelpers.XamlAttr(e, "Value"), out int cs) && cs > 0);
        bool anyLegacyDimOpacity = mainXamlDoc.Descendants()
            .Any(el => CheckTestHelpers.XamlAttr(el, "Opacity") is "0.72" or "0.55");
        check(trailingStyle is not null && CheckTestHelpers.XamlAttr(trailingStyle, "TargetType") == "TextBlock"
              && hasCharSpacing
              && !anyLegacyDimOpacity
              && !railHints.Contains("0.72", StringComparison.Ordinal)
              && !savedViews.Contains("Opacity = 0.55", StringComparison.Ordinal),
            "RailSection sets positive CharacterSpacing, RailTrailingIcon targets TextBlock, and secondary opacity double-dimming is removed");

        string[] trailingIcons =
        [
            "SubscribeWorkshopTrailingIcon",
            "BilibiliHarvestTrailingIcon",
            "GalleryNamingTrailingIcon",
            "ClassificationDataTrailingIcon",
            "SchedulePlayTrailingIcon",
            "WallpaperConfigTrailingIcon",
            "OpenWallpaperEngineTrailingIcon",
            "SettingsTrailingIcon"
        ];
        foreach (string name in trailingIcons)
        {
            var el = CheckTestHelpers.FindXamlByName(mainXamlDoc, name);
            bool ok = el is not null
                      && el.Name.LocalName == "TextBlock"
                      && double.TryParse(CheckTestHelpers.XamlAttr(el, "FontSize"), System.Globalization.CultureInfo.InvariantCulture, out double fs)
                      && fs >= 11;
            check(ok, $"Trailing icon {name} is a shadow-eligible TextBlock with FontSize>=11");
        }

        var chevronEl = CheckTestHelpers.FindXamlByName(mainXamlDoc, "RailBottomFadeChevron");
        bool chevronOk = chevronEl is not null
                         && chevronEl.Name.LocalName == "TextBlock"
                         && double.TryParse(CheckTestHelpers.XamlAttr(chevronEl, "FontSize"), System.Globalization.CultureInfo.InvariantCulture, out double chevronSize)
                         && chevronSize >= 11
                         && CheckTestHelpers.XamlAttr(chevronEl, "Opacity") is null;
        check(chevronOk && shell.Contains("RailBottomFadeChevron", StringComparison.Ordinal),
            "RailBottomFadeChevron is a TextBlock with FontSize>=11, no secondary opacity, and wired to glass caption ink + shadow");

        check(!wpConfig.Contains("WallpaperConfigTrailingIcon.Glyph", StringComparison.Ordinal)
              && !wpConfig.Contains("WallpaperConfigTrailingIcon.Foreground = ThemeService.Brush(\"TextSecondaryBrush\")", StringComparison.Ordinal)
              && wpConfig.Contains("WallpaperConfigTrailingIcon.Text =", StringComparison.Ordinal)
              && wpConfig.Contains("UpdateTrailingIconForeground(WallpaperConfigTrailingIcon", StringComparison.Ordinal),
            "MainPage.WallpaperConfig.cs updates TextBlock trailing icon and preserves glass icon ink");

        string applyRailBody = CheckTestHelpers.ExtractMethodBody(shell, "void ApplyRailReadability(");
        check(applyRailBody.Contains("_railSecondaryShadowTargets", StringComparison.Ordinal)
              && applyRailBody.Contains("GlassSecondaryShadowScale", StringComparison.Ordinal)
              && shell.Contains("PendingReviewInstructions", StringComparison.Ordinal)
              && shell.Contains("PendingReviewFeedback", StringComparison.Ordinal),
            "ApplyRailReadability applies glass secondary inks and scaled shadows, and wires bare-glass PendingReview captions");

        // Critical invariant (s6-007): borrowed TextBlock.GetAlphaMask() brushes MUST NEVER be disposed.
        bool disposesAlphaMask =
            shadowSrc.Contains("GetAlphaMask().Dispose", StringComparison.Ordinal)
            || System.Text.RegularExpressions.Regex.IsMatch(shadowSrc, @"\b(?:_?mask|Mask)\??\.Dispose\(")
            || glyphShadowSrc.Contains("GetAlphaMask().Dispose", StringComparison.Ordinal)
            || System.Text.RegularExpressions.Regex.IsMatch(glyphShadowSrc, @"\b(?:_?mask|Mask)\??\.Dispose\(");
        check(shadowSrc.Contains("secondaryOpacityScale", StringComparison.Ordinal)
              && shadowSrc.Contains("target.RenderSize.Width", StringComparison.Ordinal)
              && !disposesAlphaMask,
            "TextShadowHelper & WallpaperItem.GlyphShadow support RenderSize alignment and never dispose borrowed GetAlphaMask()");

        // s5-051 white-cover contrast guard: PinHost keeps CoverBadgeBackground (#B30A0F18) for >7:1 AAA contrast on pure white
        // covers (including LowMemory), eliminating redundant GPU PinShadowHost allocations.
        double pinOnWhiteContrast = ContrastRatio(
            new RgbColor(0xFF, 0xFF, 0xFF),
            Composite(new RgbColor(0x0A, 0x0F, 0x18), 0xB3 / 255d, whiteBg));
        var wpItemXaml = CheckTestHelpers.LoadXaml(Path.Combine(repoSrc, "Views", "WallpaperItem.xaml"));
        var pinHostEl = CheckTestHelpers.FindXamlByName(wpItemXaml, "PinHost");
        var pinShadowEl = CheckTestHelpers.FindXamlByName(wpItemXaml, "PinShadowHost");
        check(pinOnWhiteContrast >= 7.0
              && pinHostEl is not null
              && (CheckTestHelpers.XamlAttr(pinHostEl, "Background")?.Contains("CoverBadgeBackground", StringComparison.Ordinal) == true)
              && pinShadowEl is null,
            $"s5-051 PinHost: CoverBadgeBackground achieves {pinOnWhiteContrast:F2}:1 (>=7.0 AAA) over pure white covers with zero redundant GPU PinShadowHost");
    }

    private static RgbColor Composite(RgbColor fg, double alpha, RgbColor bg)
    {
        double inv = 1d - alpha;
        return new RgbColor(
            (byte)Math.Round(fg.R * alpha + bg.R * inv),
            (byte)Math.Round(fg.G * alpha + bg.G * inv),
            (byte)Math.Round(fg.B * alpha + bg.B * inv));
    }

    private static double ContrastRatio(RgbColor a, RgbColor b)
    {
        static double Channel(byte v)
        {
            double s = v / 255d;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        static double Lum(RgbColor c) => 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        double l1 = Lum(a), l2 = Lum(b);
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }

    private static double CircularHueDelta(double a, double b)
    {
        double d = Math.Abs(a - b) % 360.0;
        return d > 180.0 ? 360.0 - d : d;
    }

    private static byte[] SolidBgra(int w, int h, byte r, byte g, byte b)
    {
        var buf = new byte[w * h * 4];
        for (int i = 0; i < buf.Length; i += 4)
        {
            buf[i] = b; buf[i + 1] = g; buf[i + 2] = r; buf[i + 3] = 255;
        }
        return buf;
    }

    private static byte[] CheckerBgra(int w, int h, byte dark, byte light)
    {
        var buf = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                byte v = ((x + y) & 1) == 0 ? dark : light;
                int i = (y * w + x) * 4;
                buf[i] = v; buf[i + 1] = v; buf[i + 2] = v; buf[i + 3] = 255;
            }
        return buf;
    }
}
