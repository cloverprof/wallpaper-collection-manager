using System.Buffers.Binary;
using System.IO;
using System.Text;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class H1ThemeMosaicAndSidebarChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckScenePkgExtractionForMyGoStyleLayout(check);
        CheckStaleOverridePolicyAndRestartPersistence(check);
        CheckPoisonedDuplicateCacheSelfHealing(check);
        CheckSidebarNowPlayingDeCapsulingGuardrails(check);
        Console.WriteLine("H1 theme mosaic/restart & sidebar NowPlaying de-capsuling checks passed.");
    }

    private static void CheckScenePkgExtractionForMyGoStyleLayout(Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wallarchivist-h1-scenepkg-");
        try
        {
            string wsDir = Path.Combine(temp.FullName, "3142904219");
            Directory.CreateDirectory(wsDir);
            string projectPath = Path.Combine(wsDir, "project.json");
            File.WriteAllText(projectPath, """
            {
              "file": "scene.json",
              "preview": "preview.gif",
              "title": "BanG Dream! It's MyGO!!!!!",
              "type": "scene",
              "workshopid": "3142904219"
            }
            """);
            // Tiny low-res preview.gif stub (the mosaic fallback we must NOT get stuck on)
            File.WriteAllBytes(Path.Combine(wsDir, "preview.gif"), [0x47, 0x49, 0x46, 0x38, 0x39, 0x61]);

            string sceneJson = """
            {
              "general": { "orthogonalprojection": { "width": 640, "height": 360 } },
              "objects": [
                { "name": "Background", "image": "models/115293810_p0.json", "size": "640.0 360.0" },
                { "name": "MyGO", "image": "models/logo.json", "size": "320.0 180.0" },
                { "name": "PostFX", "image": "models/util/fullscreenlayer.json" }
              ]
            }
            """;
            string bgModelJson = """{ "material": "materials/115293810_p0.json" }""";
            string bgMaterialJson = """{ "passes": [{ "textures": ["115293810_p0", "masks/blur_mask"] }] }""";
            string logoModelJson = """{ "material": "materials/logo.json" }""";
            string logoMaterialJson = """{ "passes": [{ "textures": ["logo"] }] }""";

            byte[] bgTex = BuildRawTexRgba8888(640, 360, gradientSeed: 40);
            byte[] maskTex = BuildRawTexR8(640, 360);
            byte[] particleTex = BuildRawTexRgba8888(128, 128, gradientSeed: 200);
            byte[] logoTex = BuildRawTexRgba8888(320, 180, gradientSeed: 120);

            string pkgPath = Path.Combine(wsDir, "scene.pkg");
            WritePkg(pkgPath, [
                ("scene.json", Encoding.UTF8.GetBytes(sceneJson)),
                ("models/115293810_p0.json", Encoding.UTF8.GetBytes(bgModelJson)),
                ("materials/115293810_p0.json", Encoding.UTF8.GetBytes(bgMaterialJson)),
                ("models/logo.json", Encoding.UTF8.GetBytes(logoModelJson)),
                ("materials/logo.json", Encoding.UTF8.GetBytes(logoMaterialJson)),
                ("materials/masks/blur_mask.tex", maskTex),
                ("materials/workshop/2914579837/particle/star.tex", particleTex),
                ("materials/logo.tex", logoTex),
                ("materials/115293810_p0.tex", bgTex)
            ]);

            var source = DesktopWallpaperResolver.ResolveActiveSource(pkgPath);
            check(source is not null
                  && source.WallpaperType == "scene"
                  && string.Equals(source.ScenePackagePath, pkgPath, StringComparison.OrdinalIgnoreCase),
                "H1 ScenePkg: DesktopWallpaperResolver detects scene.pkg alongside preview.gif");

            var extracted = ScenePkgArtworkExtractor.TryExtractPrimaryArtwork(source?.ScenePackagePath, maxEdge: 1920);
            check(extracted is { Width: 640, Height: 360 }
                  && extracted.Pixels.Length == 640 * 360 * 4
                  && extracted.Pixels[3] == 255,
                "H1 ScenePkg: extracts crisp 640x360 primary background texture via scene.json instead of masks/particles/logos/mosaic preview");

            // Fallback without scene.json: still selects largest non-mask/non-particle texture.
            string fallbackPkg = Path.Combine(wsDir, "fallback.pkg");
            WritePkg(fallbackPkg, [
                ("materials/masks/pulse_mask.tex", maskTex),
                ("materials/workshop/999/particle/sparkle.tex", particleTex),
                ("materials/artwork_main.tex", bgTex)
            ]);
            var fallbackFrame = ScenePkgArtworkExtractor.TryExtractPrimaryArtwork(fallbackPkg, maxEdge: 1920);
            check(fallbackFrame is { Width: 640, Height: 360 },
                "H1 ScenePkg: fallback heuristic without scene.json still extracts primary background texture");
        }
        finally
        {
            try { temp.Delete(recursive: true); } catch { }
        }
    }

    private static void CheckStaleOverridePolicyAndRestartPersistence(Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wallarchivist-h1-policy-");
        try
        {
            long tOld = new DateTime(2026, 12, 29, 4, 55, 3, DateTimeKind.Utc).Ticks;
            long tConfigNewer = new DateTime(2026, 12, 29, 14, 14, 45, DateTimeKind.Utc).Ticks;
            long tFreshOverride = new DateTime(2026, 12, 29, 14, 14, 47, DateTimeKind.Utc).Ticks;

            var staleOverride = new DesktopFileStamp(@"C:\Themes\WallpaperEngineOverride.jpg", tOld, 2_615_636);
            var freshOverride = new DesktopFileStamp(@"C:\Themes\WallpaperEngineOverride.jpg", tFreshOverride, 2_890_112);
            var configStamp = new DesktopFileStamp(@"D:\Steam\config.json", tConfigNewer, 70_829);

            // 1. Live switch to scene wallpaper while override hasn't changed -> MUST NOT use stale override.
            check(!DesktopFollowSourcePolicy.ShouldUseOverrideImage(
                    resolvedType: "scene", hasDirectImage: false, hasVideo: false, hasScenePackage: true,
                    selectionChanged: true, hintedSwitch: false, overrideChanged: false, forceDesktop: false,
                    latestOverride: staleOverride, configStamp: configStamp, knownStaleOverride: default),
                "H1 Policy: live switch to scene wallpaper rejects untouched WallpaperEngineOverride.jpg");

            // 2. Restart after wallpaper switch while override still equals previous wallpaper's stamp -> MUST NOT use stale override.
            check(!DesktopFollowSourcePolicy.ShouldUseOverrideImage(
                    resolvedType: "scene", hasDirectImage: false, hasVideo: false, hasScenePackage: true,
                    selectionChanged: true, hintedSwitch: false, overrideChanged: true, forceDesktop: true,
                    latestOverride: staleOverride, configStamp: configStamp, knownStaleOverride: staleOverride),
                "H1 Policy: cold-start forced sync rejects known stale override from previous wallpaper");

            // 3a. Path A: Cold start without prior snapshot (_seenOverride=default, _forceDesktop=true) where
            //     override predates config.json by hours -> MUST reject stale override even if overrideChanged=true OR false.
            check(!DesktopFollowSourcePolicy.ShouldUseOverrideImage(
                    resolvedType: "scene", hasDirectImage: false, hasVideo: false, hasScenePackage: true,
                    selectionChanged: false, hintedSwitch: false, overrideChanged: false, forceDesktop: true,
                    latestOverride: staleOverride, configStamp: configStamp, knownStaleOverride: default)
                  && !DesktopFollowSourcePolicy.ShouldUseOverrideImage(
                    resolvedType: "scene", hasDirectImage: false, hasVideo: false, hasScenePackage: true,
                    selectionChanged: true, hintedSwitch: false, overrideChanged: true, forceDesktop: true,
                    latestOverride: staleOverride, configStamp: configStamp, knownStaleOverride: default),
                "H1 Policy (Path A): cold-start without snapshot rejects override older than config.json when scene.pkg is available");

            // 3b. Path B: >=2 switches while closed (closed on A with T1 -> switched to B with T2 -> switched to C/scene.pkg
            //     with config T3 >> T2+15s while override stayed at T2). T2 != T1 sets overrideChanged=true, yet MUST reject T2!
            long tSwitchB = new DateTime(2026, 12, 29, 10, 0, 0, DateTimeKind.Utc).Ticks;
            var overrideFromB = new DesktopFileStamp(@"C:\Themes\WallpaperEngineOverride.jpg", tSwitchB, 2_700_000);
            check(!DesktopFollowSourcePolicy.ShouldUseOverrideImage(
                    resolvedType: "scene", hasDirectImage: false, hasVideo: false, hasScenePackage: true,
                    selectionChanged: true, hintedSwitch: false, overrideChanged: true, forceDesktop: true,
                    latestOverride: overrideFromB, configStamp: configStamp, knownStaleOverride: staleOverride),
                "H1 Policy (Path B): multi-switch while closed rejects intermediate wallpaper override older than config.json");

            // 4. Genuinely fresh override written after switch (WriteTicks >= configStamp) -> accepted!
            check(DesktopFollowSourcePolicy.ShouldUseOverrideImage(
                    resolvedType: "scene", hasDirectImage: false, hasVideo: false, hasScenePackage: true,
                    selectionChanged: false, hintedSwitch: false, overrideChanged: true, forceDesktop: false,
                    latestOverride: freshOverride, configStamp: configStamp, knownStaleOverride: staleOverride),
                "H1 Policy: genuinely newer WallpaperEngineOverride.jpg is accepted to upgrade scene composite");

            // 4b. Source guard: DesktopTheme.cs does not treat cold-start _seenOverride=default as overrideChanged
            //     and preserves preferCache when scene override predates config.json.
            var repoRoot = CheckTestHelpers.FindRepoDirectory("WallArchivist", "Views", "MainPage.DesktopTheme.cs");
            check(repoRoot is not null, "H1 Policy: locate MainPage.DesktopTheme.cs");
            if (repoRoot is not null)
            {
                string desktopThemeCs = File.ReadAllText(Path.Combine(repoRoot.FullName, "WallArchivist", "Views", "MainPage.DesktopTheme.cs"));
                check(desktopThemeCs.Contains("!(!_seenOverride.Exists && _forceDesktop)", StringComparison.Ordinal)
                      && desktopThemeCs.Contains("DesktopFollowSourcePolicy.IsOverrideOlderThanConfig(latestOverride, configStamp)", StringComparison.Ordinal)
                      && desktopThemeCs.Contains("bool preferCache = !overrideChanged || overrideOlderThanSceneConfig", StringComparison.Ordinal),
                    "H1 Policy: MainPage.DesktopTheme guards cold-start overrideChanged and preserves Layer B preferCache for stale scene overrides");
            }

            // 5. Image and video wallpapers never use override when direct media exists.
            check(!DesktopFollowSourcePolicy.ShouldUseOverrideImage(
                    resolvedType: "image", hasDirectImage: true, hasVideo: false, hasScenePackage: false,
                    selectionChanged: false, hintedSwitch: false, overrideChanged: true, forceDesktop: true,
                    latestOverride: freshOverride, configStamp: configStamp, knownStaleOverride: default)
                  && !DesktopFollowSourcePolicy.ShouldUseOverrideImage(
                    resolvedType: "video", hasDirectImage: false, hasVideo: true, hasScenePackage: false,
                    selectionChanged: false, hintedSwitch: false, overrideChanged: true, forceDesktop: true,
                    latestOverride: freshOverride, configStamp: configStamp, knownStaleOverride: default),
                "H1 Policy: image and video wallpapers prefer direct media over WallpaperEngineOverride.jpg");

            // 6. StartupThemeFollowResolver preserves StaleOverride across restart when wallpaper switched while closed.
            var persistedFollow = new AppearanceSettings { FollowWallpaper = true }.Normalize();
            string cachedPath = Path.Combine(temp.FullName, "mygo-scene.jpg");
            File.WriteAllBytes(cachedPath, [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10]);
            var cachedStamp = DesktopWallpaperResolver.ReadFileStamp(cachedPath);

            const string sigOld = "Monitor0=d:/steam/steamapps/workshop/content/431960/3855050396/scene.pkg";
            const string sigMyGo = "Monitor0=d:/steam/steamapps/workshop/content/431960/3142904219/scene.pkg";

            var oldSnapshot = new FollowedWallpaperSnapshot
            {
                WallpaperKey = "workshop:3855050396",
                SelectionSignature = sigOld,
                OverridePath = staleOverride.Path,
                OverrideWriteTicks = staleOverride.WriteTicks,
                OverrideLength = staleOverride.Length,
                ImagePath = cachedPath,
                ImageWriteTicks = cachedStamp.WriteTicks,
                ImageLength = cachedStamp.Length,
                ImageIsOverride = false,
                WallpaperType = "scene",
                PaletteTintHex = "425E70",
                PaletteAccentHex = "5194CD"
            };

            var switchedDecision = StartupThemeFollowResolver.Resolve(
                persistedFollow, default, oldSnapshot, staleOverride, sigMyGo);
            check(switchedDecision.Kind == StartupFollowKind.PendingSuppressArtwork
                  && switchedDecision.StaleOverride.WriteTicks == staleOverride.WriteTicks
                  && switchedDecision.StaleOverride.Length == staleOverride.Length,
                "H1 StartupFollow: switching wallpaper while closed propagates previous StaleOverride so restart never reverts to old override");

            // 7. Once MyGO scene.pkg snapshot is persisted, restart hydrates immediately on frame 1 even with stale override on disk.
            var myGoSnapshot = oldSnapshot with
            {
                WallpaperKey = "workshop:3142904219",
                SelectionSignature = sigMyGo,
                ImageIsOverride = false,
                IsProvisionalPreview = false
            };
            var restartHit = StartupThemeFollowResolver.Resolve(
                persistedFollow, default, myGoSnapshot, staleOverride, sigMyGo);
            check(restartHit.Kind == StartupFollowKind.UseSnapshot
                  && !restartHit.NeedsOverrideUpgrade
                  && string.Equals(restartHit.ImagePath, cachedPath, StringComparison.OrdinalIgnoreCase),
                "H1 StartupFollow: persisted scene.pkg snapshot hydrates MyGO theme immediately on restart even when override file stays stale");

            // 8. Provisional preview snapshot for a web wallpaper preserves across restart when override hasn't moved,
            //    and upgrades immediately when override moves.
            const string sigWeb = "Monitor0=d:/steam/steamapps/workshop/content/431960/999999/index.html";
            var provisionalWeb = myGoSnapshot with
            {
                WallpaperKey = "workshop:999999",
                SelectionSignature = sigWeb,
                WallpaperType = "web",
                IsProvisionalPreview = true
            };
            var webKeep = StartupThemeFollowResolver.Resolve(persistedFollow, default, provisionalWeb, staleOverride, sigWeb);
            var webUpgrade = StartupThemeFollowResolver.Resolve(persistedFollow, default, provisionalWeb, freshOverride, sigWeb);
            check(webKeep.Kind == StartupFollowKind.UseSnapshot && webKeep.NeedsOverrideUpgrade
                  && webUpgrade.Kind == StartupFollowKind.PendingSuppressArtwork
                  && webUpgrade.StaleOverride.WriteTicks == staleOverride.WriteTicks,
                "H1 StartupFollow: provisional web snapshot persists across restart while override is stale and upgrades when override changes");

            // 9. Provisional scene snapshot triggers immediate scene.pkg upgrade while carrying StaleOverride.
            var provisionalScene = myGoSnapshot with { IsProvisionalPreview = true };
            var sceneUpgrade = StartupThemeFollowResolver.Resolve(persistedFollow, default, provisionalScene, staleOverride, sigMyGo);
            check(sceneUpgrade.Kind == StartupFollowKind.PendingSuppressArtwork
                  && sceneUpgrade.StaleOverride.WriteTicks == staleOverride.WriteTicks,
                "H1 StartupFollow: provisional scene snapshot upgrades immediately via scene.pkg without applying stale override");
        }
        finally
        {
            try { temp.Delete(recursive: true); } catch { }
        }
    }

    private static void CheckPoisonedDuplicateCacheSelfHealing(Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wallarchivist-h1-cacheheal-");
        try
        {
            var overrides = new WallpaperThemeOverrideStore(temp.FullName);
            overrides.Set("workshop:3142904219", new WallpaperThemeOverride { FocusX = 64, FocusY = 12, Zoom = 115 });

            byte[] staleOverrideJpeg = new byte[12_345];
            staleOverrideJpeg[0] = 0xFF; staleOverrideJpeg[1] = 0xD8; staleOverrideJpeg[2] = 0xFF;
            for (int i = 3; i < staleOverrideJpeg.Length; i++) staleOverrideJpeg[i] = (byte)((i * 31) & 0xFF);

            byte[] cleanUniqueJpeg = new byte[14_000];
            cleanUniqueJpeg[0] = 0xFF; cleanUniqueJpeg[1] = 0xD8; cleanUniqueJpeg[2] = 0xFF;
            for (int i = 3; i < cleanUniqueJpeg.Length; i++) cleanUniqueJpeg[i] = (byte)((i * 17 + 9) & 0xFF);

            var palette = new ThemePalette("435E70", "5194CD");
            using (var writer = new WallpaperThemeCacheStore(temp.FullName, overrides.Contains))
            {
                writer.PutImageBytes("workshop:2937697225", "scene", staleOverrideJpeg, 2560, 1440, 16d / 9, palette, ThemeFraming.Default, 250);
                writer.PutImageBytes("workshop:3314217636", "scene", staleOverrideJpeg, 2560, 1440, 16d / 9, palette, ThemeFraming.Default, 250);
                writer.PutImageBytes("workshop:3142904219", "scene", staleOverrideJpeg, 2560, 1440, 16d / 9, palette, ThemeFraming.Default, 250);
                writer.PutImageBytes("workshop:3855050396", "scene", cleanUniqueJpeg, 2560, 1440, 16d / 9, palette, ThemeFraming.Default, 250);
            }

            // Reopening store must automatically detect & purge the 3 identical poisoned scene JPEGs while preserving
            // the clean unique entry AND keeping Layer A manual overrides untouched.
            using var healed = new WallpaperThemeCacheStore(temp.FullName, overrides.Contains);
            check(!healed.Contains("workshop:2937697225")
                  && !healed.Contains("workshop:3314217636")
                  && !healed.Contains("workshop:3142904219")
                  && healed.Contains("workshop:3855050396")
                  && healed.Count == 1,
                "H1 CacheSelfHeal: purges duplicate stale-override scene cache entries while preserving unique entries");

            string[] remainingJpgs = Directory.GetFiles(healed.CacheDirectory, "*.jpg");
            check(remainingJpgs.Length == 1,
                $"H1 CacheSelfHeal: deletes poisoned duplicate .jpg files from disk (remaining={remainingJpgs.Length})");

            var reloadedOverrides = new WallpaperThemeOverrideStore(temp.FullName);
            check(reloadedOverrides.Get("workshop:3142904219") is { FocusX: 64, FocusY: 12, Zoom: 115 },
                "H1 CacheSelfHeal: never touches Layer A manual overrides when healing Layer B cache");
        }
        finally
        {
            try { temp.Delete(recursive: true); } catch { }
        }
    }

    private static void CheckSidebarNowPlayingDeCapsulingGuardrails(Action<bool, string> check)
    {
        var repoRoot = CheckTestHelpers.FindRepoDirectory("WallArchivist", "Views", "MainPage.xaml");
        check(repoRoot is not null, "H1 Sidebar: locate repository root");
        if (repoRoot is null) return;

        string viewsDir = Path.Combine(repoRoot.FullName, "WallArchivist", "Views");
        string mainXaml = File.ReadAllText(Path.Combine(viewsDir, "MainPage.xaml"));
        string nowPlayingCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.NowPlaying.cs"));
        string mainShellCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.Shell.cs"));

        int nowPlayingIdx = mainXaml.IndexOf("x:Name=\"NowPlayingBar\"", StringComparison.Ordinal);
        int openWeIdx = mainXaml.IndexOf("x:Name=\"OpenWallpaperEngineButton\"", StringComparison.Ordinal);
        string betweenBlock = nowPlayingIdx >= 0 && openWeIdx > nowPlayingIdx
            ? mainXaml[nowPlayingIdx..openWeIdx]
            : "";

        check(nowPlayingIdx >= 0 && openWeIdx > nowPlayingIdx
              && !betweenBlock.Contains("CornerRadius=\"10\"", StringComparison.Ordinal)
              && !betweenBlock.Contains("BorderThickness=\"1\"", StringComparison.Ordinal)
              && !betweenBlock.Contains("Height=\"1\"", StringComparison.Ordinal)
              && betweenBlock.Contains("BorderThickness=\"0\"", StringComparison.Ordinal),
            "H1 Sidebar: NowPlayingBar stripped of outer rounded box/border and 1px horizontal divider in MainPage.xaml");

        check(nowPlayingCs.Contains("NowPlayingBar.Background = null;", StringComparison.Ordinal)
              && nowPlayingCs.Contains("NowPlayingBar.BorderBrush = null;", StringComparison.Ordinal)
              && nowPlayingCs.Contains("ComputeSurfacePalette(signature)", StringComparison.Ordinal)
              && nowPlayingCs.Contains("TextShadowHelper.EnsureBehindHost(NowPlayingContentGrid", StringComparison.Ordinal)
              && nowPlayingCs.Contains("_nowPlayingShadow?.Dispose();", StringComparison.Ordinal)
              && nowPlayingCs.Contains("Height = 30,", StringComparison.Ordinal)
              && nowPlayingCs.Contains("MinHeight = 30,", StringComparison.Ordinal)
              && nowPlayingCs.Contains("FontNumeralAlignment.Tabular", StringComparison.Ordinal)
              && mainShellCs.Contains("ApplyNowPlayingTheme(themes);", StringComparison.Ordinal),
            "H1 Sidebar: NowPlayingBar preserves ComputeSurfacePalette + TextShadow readability, >=30 DIP hit targets, Tabular numerals, and shadow disposal");
    }

    private static byte[] BuildRawTexRgba8888(int width, int height, byte gradientSeed)
    {
        byte[] payload = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                payload[i] = (byte)((gradientSeed + (x * 180 / Math.Max(1, width))) & 0xFF);       // R
                payload[i + 1] = (byte)((20 + (y * 200 / Math.Max(1, height))) & 0xFF);             // G
                payload[i + 2] = (byte)((220 - (x * 120 / Math.Max(1, width))) & 0xFF);             // B
                payload[i + 3] = 255;                                                                // A
            }
        }
        return BuildTexContainer(format: 0, width, height, payload);
    }

    private static byte[] BuildRawTexR8(int width, int height)
    {
        byte[] payload = new byte[width * height];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i & 0xFF);
        return BuildTexContainer(format: 9, width, height, payload);
    }

    private static byte[] BuildTexContainer(int format, int width, int height, byte[] payload)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write(Encoding.ASCII.GetBytes("TEXV0005\0"));
        bw.Write(Encoding.ASCII.GetBytes("TEXI0001\0"));
        bw.Write(format);
        bw.Write(0u);     // flags
        bw.Write(width);  // texWidth
        bw.Write(height); // texHeight
        bw.Write(width);  // imgWidth
        bw.Write(height); // imgHeight
        bw.Write(0u);     // unk
        bw.Write(Encoding.ASCII.GetBytes("TEXB0003\0"));
        bw.Write(1);      // imageCount
        bw.Write(-1);     // freeImageFormat = Raw
        bw.Write(1);      // mipmapCount
        bw.Write(width);
        bw.Write(height);
        bw.Write(0);      // lz4 = false
        bw.Write(payload.Length);
        bw.Write(payload.Length);
        bw.Write(payload);
        bw.Flush();
        return ms.ToArray();
    }

    private static void WritePkg(string outputPath, (string EntryPath, byte[] Data)[] entries)
    {
        using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: true);
        byte[] magic = Encoding.ASCII.GetBytes("PKGV0019");
        bw.Write(magic.Length);
        bw.Write(magic);
        bw.Write(entries.Length);

        int relOffset = 0;
        foreach (var (path, data) in entries)
        {
            byte[] pathBytes = Encoding.UTF8.GetBytes(path);
            bw.Write(pathBytes.Length);
            bw.Write(pathBytes);
            bw.Write(relOffset);
            bw.Write(data.Length);
            relOffset += data.Length;
        }
        foreach (var (_, data) in entries)
            bw.Write(data);
        bw.Flush();
    }
}
