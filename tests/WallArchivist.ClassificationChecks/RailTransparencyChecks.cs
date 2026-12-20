using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class RailTransparencyChecks
{
    public static void Run(string tempDirectory, Action<bool, string> check)
    {
        var defaults = new AppearanceSettings();
        check(defaults is { RailFollowWindowMaterial: true, RailTranslucent: true, RailSurface: 35, RailArtworkOpacity: 45 },
            "Sidebar transparency defaults follow the main window with sane custom presets");

        // 1. Follow-window translucent mode must be genuinely translucent (NOT ~96% opaque like before).
        double midLuma = RailTransparencyMath.ArtworkLuma("#667788");
        foreach (var finish in new[] { WindowFinish.Glass, WindowFinish.Blur, WindowFinish.Acrylic, WindowFinish.Mica })
        {
            var r = RailTransparencyMath.Compute(backdropAvailable: true, finish, defaults);
            var scrim = RailTransparencyMath.ScrimProfile(light: false, midLuma, r.IsTranslucent, r.ScrimScale);
            double midScrim = scrim[2].Alpha; // offset 0.42 (mid-rail)
            double combined = r.CombinedOpacity(midScrim);
            check(r.IsTranslucent && combined < 0.78,
                $"Follow-window {finish} at default Surface={defaults.Surface} stays genuinely translucent (combined={combined:P1}, pane={r.PaneMidOpacity:P1}, art={r.ArtOpacity:P1}, scrim={midScrim:P1})");
        }

        // 2. Even with worst-case contrast clash (bright art in dark mode, dark art in light mode),
        //    Glass & Acrylic remain clearly translucent at default Surface=38.
        var glassDefault = RailTransparencyMath.Compute(true, WindowFinish.Glass, defaults);
        double brightDarkScrim = RailTransparencyMath.ScrimProfile(light: false, 0.90, true, glassDefault.ScrimScale)[2].Alpha;
        double darkLightScrim = RailTransparencyMath.ScrimProfile(light: true, 0.05, true, glassDefault.ScrimScale)[2].Alpha;
        check(glassDefault.CombinedOpacity(brightDarkScrim) < 0.78 && glassDefault.CombinedOpacity(darkLightScrim) < 0.78,
            $"Glass follow mode stays translucent under high-contrast artwork (dark={glassDefault.CombinedOpacity(brightDarkScrim):P1}, light={glassDefault.CombinedOpacity(darkLightScrim):P1})");

        // 3. Lowering Surface monotonically reduces pane, artwork, and scrim opacity.
        var s0 = RailTransparencyMath.Compute(true, WindowFinish.Glass, defaults with { Surface = 0 });
        var s38 = RailTransparencyMath.Compute(true, WindowFinish.Glass, defaults with { Surface = 38 });
        var s70 = RailTransparencyMath.Compute(true, WindowFinish.Glass, defaults with { Surface = 70 });
        var s100 = RailTransparencyMath.Compute(true, WindowFinish.Glass, defaults with { Surface = 100 });
        check(s0.PaneAlphaMid < s38.PaneAlphaMid && s38.PaneAlphaMid < s70.PaneAlphaMid && s70.PaneAlphaMid < s100.PaneAlphaMid
              && s0.ArtOpacity < s38.ArtOpacity && s38.ArtOpacity < s70.ArtOpacity && s70.ArtOpacity < s100.ArtOpacity
              && s0.ScrimScale < s38.ScrimScale && s38.ScrimScale < s70.ScrimScale && s70.ScrimScale < s100.ScrimScale,
            "Follow-window Glass pane, artwork, and scrim opacities scale monotonically with Surface");
        double s0MidScrim = RailTransparencyMath.ScrimProfile(false, 0.35, true, s0.ScrimScale)[2].Alpha;
        check(s0.CombinedOpacity(s0MidScrim) < 0.45 && s100.CombinedOpacity(RailTransparencyMath.ScrimProfile(false, 0.35, true, s100.ScrimScale)[2].Alpha) > 0.94,
            $"Surface=0 is crystal-clear glass ({s0.CombinedOpacity(s0MidScrim):P1}) while Surface=100 approaches solid");

        // 4. Solid / opaque / unavailable backdrop stays strictly opaque in follow mode.
        var solidFollow = RailTransparencyMath.Compute(true, WindowFinish.Solid, defaults);
        var unavailableFollow = RailTransparencyMath.Compute(false, WindowFinish.Glass, defaults);
        check(!solidFollow.IsTranslucent && solidFollow.PaneAlphaMid == 255 && solidFollow.ArtOpacity == 1f
              && !unavailableFollow.IsTranslucent && unavailableFollow.PaneAlphaMid == 255 && unavailableFollow.ArtOpacity == 1f,
            "Follow mode stays strictly opaque on Solid finish or when backdrop is unavailable");

        // 5. Custom mode respects RailTranslucent, RailSurface (0..100), and RailArtworkOpacity (0..100).
        var customOpaque = RailTransparencyMath.Compute(true, WindowFinish.Glass,
            defaults with { RailFollowWindowMaterial = false, RailTranslucent = false, RailSurface = 10, RailArtworkOpacity = 25 });
        check(!customOpaque.IsTranslucent && customOpaque.PaneAlphaMid == 255 && Math.Abs(customOpaque.ArtOpacity - 0.25f) < 0.001f,
            "Custom mode with RailTranslucent=false renders opaque pane while still respecting RailArtworkOpacity");

        var pureGlass = RailTransparencyMath.Compute(true, WindowFinish.Solid,
            defaults with { RailFollowWindowMaterial = false, RailTranslucent = true, RailSurface = 0, RailArtworkOpacity = 0 });
        check(pureGlass.IsTranslucent && pureGlass.PaneAlphaTop == 0 && pureGlass.PaneAlphaMid == 0 && pureGlass.PaneAlphaBottom == 0
              && pureGlass.ArtOpacity == 0f && pureGlass.ScrimScale == 0d && pureGlass.StripAlphas.All(a => a == 0),
            "Custom mode at (RailSurface=0, RailArtworkOpacity=0) yields pure transparent glass with hidden artwork");

        var customDefault = RailTransparencyMath.Compute(true, WindowFinish.Solid,
            defaults with { RailFollowWindowMaterial = false, RailTranslucent = true, RailSurface = 35, RailArtworkOpacity = 45 });
        double customScrim = RailTransparencyMath.ScrimProfile(false, 0.35, true, customDefault.ScrimScale)[2].Alpha;
        check(customDefault.IsTranslucent && customDefault.PaneAlphaMid == 89 && Math.Abs(customDefault.ArtOpacity - 0.45f) < 0.001f
              && customDefault.CombinedOpacity(customScrim) < 0.72,
            $"Custom mode default (35/45) works even on Solid window finish (combined={customDefault.CombinedOpacity(customScrim):P1})");

        var customSolidArt = RailTransparencyMath.Compute(true, WindowFinish.Glass,
            defaults with { RailFollowWindowMaterial = false, RailTranslucent = true, RailSurface = 100, RailArtworkOpacity = 100 });
        check(customSolidArt.PaneAlphaMid == 255 && customSolidArt.ArtOpacity == 1f && customSolidArt.ScrimScale == 1d,
            "Custom mode at (100, 100) reaches full opaque backdrop and vivid artwork");

        // 6. Custom mode clamps out-of-range values and respects unavailable backdrop (low memory / high contrast).
        var customUnavailable = RailTransparencyMath.Compute(false, WindowFinish.Glass,
            defaults with { RailFollowWindowMaterial = false, RailTranslucent = true, RailSurface = 20, RailArtworkOpacity = 50 });
        check(!customUnavailable.IsTranslucent && customUnavailable.PaneAlphaMid == 255,
            "Custom transparency safely falls back to opaque when system backdrop is unavailable");

        // 7. JSON round-trip, clamping, and backward-compatibility with legacy appearance.json.
        string dir = Path.Combine(tempDirectory, "rail-transparency-json");
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Combine(dir, AppearanceSettings.FileName);
            File.WriteAllText(file, """{"scene":"city","finish":3,"surface":40}""");
            var legacy = AppearanceSettings.Read(dir);
            check(legacy is { RailFollowWindowMaterial: true, RailTranslucent: true, RailSurface: 35, RailArtworkOpacity: 45, Surface: 40 },
                "Legacy appearance.json missing rail fields defaults safely to Follow Window");

            var custom = defaults with
            {
                RailFollowWindowMaterial = false,
                RailTranslucent = false,
                RailSurface = 18,
                RailArtworkOpacity = 72
            };
            custom.Save(dir);
            var reloaded = AppearanceSettings.Read(dir);
            check(reloaded == custom.Normalize(),
                "Custom sidebar transparency settings round-trip cleanly through appearance.json");

            var clamped = (custom with { RailSurface = -20, RailArtworkOpacity = 180 }).Normalize();
            check(clamped is { RailSurface: 0, RailArtworkOpacity: 100 },
                "RailSurface and RailArtworkOpacity clamp cleanly to [0, 100]");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }

        // 8. Wave B6: Flagship fresh-install preset vs existing-file preservation & CloseBehavior transitions.
        RunFreshInstallAndCloseBehaviorChecks(tempDirectory, check);
    }

    private static void RunFreshInstallAndCloseBehaviorChecks(string tempDirectory, Action<bool, string> check)
    {
        var freshGlass = AppearanceSettings.CreateFreshInstallDefault(glassModuleAvailable: true);
        check(freshGlass is
              {
                  Mode: ThemePreference.Dark,
                  Finish: WindowFinish.Glass,
                  Surface: 38,
                  Frost: 31,
                  Tint: 45,
                  Refraction: 69,
                  FollowWallpaper: true,
                  RailFollowWindowMaterial: true,
                  TextReadability: TextReadabilityMode.Auto,
                  CanRotate: true,
                  AutoCheckUpdates: true,
                  CloseBehavior: CloseBehavior.AskOnce,
                  UiSoundsEnabled: false,
                  RealtimeGlass: false
              },
            "CreateFreshInstallDefault(glassAvailable: true) uses flagship Dark Glass preset with safe defaults");

        var freshAcrylic = AppearanceSettings.CreateFreshInstallDefault(glassModuleAvailable: false);
        check(freshAcrylic is
              {
                  Mode: ThemePreference.Dark,
                  Finish: WindowFinish.Acrylic,
                  Surface: 38,
                  Frost: 31,
                  Tint: 45,
                  Refraction: 69,
                  FollowWallpaper: true,
                  RailFollowWindowMaterial: true,
                  TextReadability: TextReadabilityMode.Auto,
                  CanRotate: true,
                  AutoCheckUpdates: true,
                  CloseBehavior: CloseBehavior.AskOnce,
                  UiSoundsEnabled: false,
                  RealtimeGlass: false
              },
            "CreateFreshInstallDefault(glassAvailable: false) gracefully falls back to Dark Acrylic with identical tuning");

        string freshDir = Path.Combine(tempDirectory, "fresh-install-preset-" + Guid.NewGuid().ToString("N"));
        string existingDir = Path.Combine(tempDirectory, "existing-profile-preserve-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(freshDir);
        Directory.CreateDirectory(existingDir);
        try
        {
            // Missing appearance.json -> returns fresh-install default WITHOUT creating/modifying disk file
            var readFresh = AppearanceSettings.Read(freshDir);
            check(readFresh == AppearanceSettings.CreateFreshInstallDefault()
                  && !File.Exists(Path.Combine(freshDir, AppearanceSettings.FileName)),
                "Read() on missing appearance.json returns fresh-install preset without writing to disk");

            // Existing user appearance.json -> NEVER altered or overwritten by Read()
            string existingFile = Path.Combine(existingDir, AppearanceSettings.FileName);
            string originalJson = """{"scene":"camp","finish":0,"surface":64,"followWallpaper":false,"mode":1,"background":"181511"}""";
            File.WriteAllText(existingFile, originalJson);
            var readExisting = AppearanceSettings.Read(existingDir);
            check(readExisting is
                  {
                      Scene: "camp",
                      Finish: WindowFinish.Solid,
                      Surface: 64,
                      FollowWallpaper: false,
                      Mode: ThemePreference.Light,
                      Background: "181511",
                      CloseBehavior: CloseBehavior.AskOnce
                  }
                  && File.ReadAllText(existingFile) == originalJson,
                "Read() preserves existing user appearance.json (including Mode) untouched and defaults legacy CloseBehavior to AskOnce");

            // Legacy appearance.json without explicit mode stays FollowSystem without overwriting file
            string legacyJson = """{"scene":"camp","finish":0,"surface":64,"followWallpaper":false}""";
            File.WriteAllText(existingFile, legacyJson);
            var readLegacy = AppearanceSettings.Read(existingDir);
            check(readLegacy.Mode == ThemePreference.FollowSystem && File.ReadAllText(existingFile) == legacyJson,
                "Legacy appearance.json without mode field stays FollowSystem untouched");

            // PersistThemeMode updates Mode cleanly across Dark / Light / FollowSystem, clears Background, and preserves other fields
            File.WriteAllText(existingFile, originalJson);
            var afterDark = AppearanceSettings.PersistThemeMode(existingDir, ThemePreference.Dark);
            var reloadDark = AppearanceSettings.Read(existingDir);
            check(afterDark.Mode == ThemePreference.Dark
                  && reloadDark is
                  {
                      Scene: "camp",
                      Finish: WindowFinish.Solid,
                      Surface: 64,
                      FollowWallpaper: false,
                      Mode: ThemePreference.Dark,
                      Background: null
                  },
                "PersistThemeMode(Dark) persists immediately, clears manual Background, and preserves other fields");

            var afterSystem = AppearanceSettings.PersistThemeMode(existingDir, ThemePreference.FollowSystem);
            var reloadSystem = AppearanceSettings.Read(existingDir);
            check(afterSystem.Mode == ThemePreference.FollowSystem && reloadSystem.Mode == ThemePreference.FollowSystem,
                "PersistThemeMode(FollowSystem) round-trips cleanly");

            var afterLight = AppearanceSettings.PersistThemeMode(existingDir, ThemePreference.Light);
            var reloadLight = AppearanceSettings.Read(existingDir);
            check(afterLight.Mode == ThemePreference.Light && reloadLight.Mode == ThemePreference.Light,
                "PersistThemeMode(Light) round-trips cleanly");

            var afterInvalidMode = AppearanceSettings.PersistThemeMode(existingDir, (ThemePreference)77);
            check(afterInvalidMode.Mode == ThemePreference.Dark,
                "PersistThemeMode() falls back safely to Dark for out-of-range ThemePreference");

            // Restore legacy file for CloseBehavior assertions
            File.WriteAllText(existingFile, legacyJson);

            // CloseBehavior state transitions persist immediately and preserve all other settings
            var afterTray = AppearanceSettings.PersistCloseBehavior(existingDir, CloseBehavior.MinimizeToTray);
            var reloadTray = AppearanceSettings.Read(existingDir);
            check(afterTray.CloseBehavior == CloseBehavior.MinimizeToTray
                  && reloadTray is
                  {
                      Scene: "camp",
                      Finish: WindowFinish.Solid,
                      Surface: 64,
                      FollowWallpaper: false,
                      CloseBehavior: CloseBehavior.MinimizeToTray
                  },
                "PersistCloseBehavior(MinimizeToTray) saves immediately without altering existing appearance fields");

            var afterExit = AppearanceSettings.PersistCloseBehavior(existingDir, CloseBehavior.Exit);
            var reloadExit = AppearanceSettings.Read(existingDir);
            check(afterExit.CloseBehavior == CloseBehavior.Exit
                  && reloadExit.CloseBehavior == CloseBehavior.Exit
                  && reloadExit.Scene == "camp",
                "PersistCloseBehavior(Exit) transitions cleanly from MinimizeToTray to Exit");

            // Invalid enum value normalizes safely to AskOnce
            var invalidBehavior = (reloadExit with { CloseBehavior = (CloseBehavior)99 }).Normalize();
            check(invalidBehavior.CloseBehavior == CloseBehavior.AskOnce,
                "Out-of-range CloseBehavior normalizes safely to AskOnce");
        }
        finally
        {
            Directory.Delete(freshDir, recursive: true);
            Directory.Delete(existingDir, recursive: true);
        }
    }
}
