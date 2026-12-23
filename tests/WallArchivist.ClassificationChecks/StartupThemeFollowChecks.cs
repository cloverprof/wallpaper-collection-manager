using System.IO;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class StartupThemeFollowChecks
{
    public static void Run(Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wallarchivist-startup-follow-");
        try
        {
            string oldSavedId = Guid.NewGuid().ToString("N");
            string oldSavedPath = AppearanceSettings.ArtworkPath(temp.FullName, oldSavedId);
            File.WriteAllBytes(oldSavedPath, [1, 2, 3, 4]);

            string currentImgPath = Path.Combine(temp.FullName, "current-wall.jpg");
            File.WriteAllBytes(currentImgPath, [10, 20, 30, 40, 50]);
            var currentImgStamp = DesktopWallpaperResolver.ReadFileStamp(currentImgPath);

            string overridePath = Path.Combine(temp.FullName, "WallpaperEngineOverride.jpg");
            File.WriteAllBytes(overridePath, [9, 8, 7, 6, 5, 4]);
            var overrideStamp = DesktopWallpaperResolver.ReadFileStamp(overridePath);

            string staleOverridePath = Path.Combine(temp.FullName, "WallpaperEngineOverride_old.jpg");
            File.WriteAllBytes(staleOverridePath, [1, 1, 1]);
            File.SetLastWriteTimeUtc(staleOverridePath, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
            var staleOverrideStamp = DesktopWallpaperResolver.ReadFileStamp(staleOverridePath);

            string cachedJpgPath = Path.Combine(temp.FullName, "cached-scene.jpg");
            File.WriteAllBytes(cachedJpgPath, [0xFF, 0xD8, 0x01, 0x02, 0x03, 0x04]);

            const string sigA = "Monitor0=D:/ws/1001/project.json";
            const string sigB = "Monitor0=D:/ws/2002/project.json";

            // Stale saved appearance.json pointing to the old silver-blue armor PNG while FollowWallpaper is true.
            var stalePersistedWithFollow = new AppearanceSettings
            {
                Scene = SceneTheme.CustomId,
                ArtworkId = oldSavedId,
                ArtworkTint = "4A6FA5",
                FollowWallpaper = true
            }.Normalize();

            // 1. FollowWallpaper == false -> Disabled (zero regression for static themes).
            var disabledDecision = StartupThemeFollowResolver.Resolve(
                stalePersistedWithFollow with { FollowWallpaper = false },
                default,
                snapshot: null,
                overrideStamp,
                sigA);
            check(disabledDecision.Kind == StartupFollowKind.Disabled && !disabledDecision.SuppressArtwork,
                "FollowWallpaper=false resolves Disabled and renders static theme immediately");

            // 2. FollowWallpaper == true with NO snapshot and NO anchor -> MUST suppress stale art (never flash oldSavedPath).
            var coldNoSnapshot = StartupThemeFollowResolver.Resolve(
                stalePersistedWithFollow,
                default,
                snapshot: null,
                overrideStamp,
                sigA);
            check(coldNoSnapshot.Kind == StartupFollowKind.PendingSuppressArtwork
                  && coldNoSnapshot.SuppressArtwork
                  && coldNoSnapshot.ImagePath is null,
                "FollowWallpaper=true without snapshot or anchor suppresses stale artwork instead of flashing old preset/image");

            // 3. Fresh install (default city preset, FollowWallpaper=true) -> MUST suppress default Tokyo preset flash.
            var freshInstall = AppearanceSettings.CreateFreshInstallDefault(glassModuleAvailable: false);
            var freshDecision = StartupThemeFollowResolver.Resolve(
                freshInstall,
                default,
                snapshot: null,
                overrideStamp,
                sigA);
            check(freshDecision.Kind == StartupFollowKind.PendingSuppressArtwork
                  && freshDecision.SuppressArtwork
                  && freshDecision.ImagePath is null,
                "Fresh install with FollowWallpaper=true suppresses default preset banner/rail flash");

            // 4. Explicit manual anchor matching current desktop state (and no newer snapshot) -> honors manual theme.
            var matchingAnchor = new ManualThemeAnchor(overrideStamp.WriteTicks, sigA);
            var manualMatch = StartupThemeFollowResolver.Resolve(
                stalePersistedWithFollow,
                matchingAnchor,
                snapshot: null,
                overrideStamp,
                sigA);
            check(manualMatch.Kind == StartupFollowKind.UseManualPersisted && !manualMatch.SuppressArtwork,
                "Matching manual anchor keeps user's manual theme until desktop wallpaper switches");

            // 5. Stale manual anchor (desktop wallpaper switched while closed) -> suppresses stale art.
            var staleAnchor = new ManualThemeAnchor(staleOverrideStamp.WriteTicks, sigA);
            var anchorMismatch = StartupThemeFollowResolver.Resolve(
                stalePersistedWithFollow,
                staleAnchor,
                snapshot: null,
                overrideStamp,
                sigB);
            check(anchorMismatch.Kind == StartupFollowKind.PendingSuppressArtwork
                  && anchorMismatch.SuppressArtwork
                  && anchorMismatch.ImagePath is null,
                "Mismatched manual anchor suppresses stale theme when desktop wallpaper changed");

            // 6. Snapshot matching current static image wallpaper -> instant frame-1 hit with exact ImagePath & palette.
            var snapshotImg = new FollowedWallpaperSnapshot
            {
                WallpaperKey = "workshop:1001",
                SelectionSignature = sigA,
                OverrideWriteTicks = overrideStamp.WriteTicks,
                OverrideLength = overrideStamp.Length,
                ImagePath = currentImgPath,
                ImageWriteTicks = currentImgStamp.WriteTicks,
                ImageLength = currentImgStamp.Length,
                ImageIsOverride = false,
                WallpaperType = "image",
                PaletteTintHex = "2B4C7E",
                PaletteAccentHex = "8FC1FF",
                FocusX = 42,
                FocusY = 28,
                Zoom = 115,
                RailX = 64,
                RailY = 30,
                RailZoom = 110,
                Aspect = 16d / 9,
                SourceWidth = 2560,
                SourceHeight = 1440
            };
            var hitDecision = StartupThemeFollowResolver.Resolve(
                stalePersistedWithFollow,
                default,
                snapshotImg,
                overrideStamp,
                sigA);
            check(hitDecision.Kind == StartupFollowKind.UseSnapshot
                  && !hitDecision.SuppressArtwork
                  && string.Equals(hitDecision.ImagePath, currentImgPath, StringComparison.OrdinalIgnoreCase)
                  && !string.Equals(hitDecision.ImagePath, oldSavedPath, StringComparison.OrdinalIgnoreCase)
                  && hitDecision.Palette is { TintHex: "2B4C7E", AccentHex: "8FC1FF" }
                  && hitDecision.Framing is { FocusX: 42, FocusY: 28, Zoom: 115, RailX: 64, RailY: 30, RailZoom: 110 },
                "Matching snapshot hydrates exact current wallpaper on frame 1 without touching stale appearance.json image");

            // 7. Static/cached snapshot stays a hit even when WE lazily touches its override JPEG.
            var lazyOverrideHit = StartupThemeFollowResolver.Resolve(
                stalePersistedWithFollow,
                default,
                snapshotImg,
                staleOverrideStamp,
                sigA);
            check(lazyOverrideHit.Kind == StartupFollowKind.UseSnapshot
                  && string.Equals(lazyOverrideHit.ImagePath, currentImgPath, StringComparison.OrdinalIgnoreCase),
                "Non-override image snapshot ignores unrelated override timestamp churn");

            // 8. Override-backed scene snapshot invalidates when WE writes a newer override file.
            var snapshotOverride = snapshotImg with
            {
                ImagePath = overridePath,
                ImageWriteTicks = overrideStamp.WriteTicks,
                ImageLength = overrideStamp.Length,
                ImageIsOverride = true,
                WallpaperType = "scene"
            };
            var overrideMoved = StartupThemeFollowResolver.Resolve(
                stalePersistedWithFollow,
                default,
                snapshotOverride,
                staleOverrideStamp,
                sigA);
            check(overrideMoved.Kind == StartupFollowKind.PendingSuppressArtwork && overrideMoved.SuppressArtwork,
                "Override-backed snapshot suppresses stale frame when override stamp changes");

            // 9. Wallpaper switched while app was closed (sigA -> sigB) -> MUST suppress old snapshot (never flash sigA).
            var switchedWhileClosed = StartupThemeFollowResolver.Resolve(
                stalePersistedWithFollow,
                default,
                snapshotImg,
                overrideStamp,
                sigB);
            check(switchedWhileClosed.Kind == StartupFollowKind.PendingSuppressArtwork
                  && switchedWhileClosed.SuppressArtwork
                  && switchedWhileClosed.ImagePath is null,
                "Wallpaper changed while closed suppresses old snapshot and never outputs previous or preset artwork");

            // 10. Snapshot's ImagePath deleted, but Layer B cache fallback exists -> recovers seamlessly on frame 1.
            var missingPathSnapshot = snapshotImg with { ImagePath = Path.Combine(temp.FullName, "deleted.jpg"), WallpaperType = "scene" };
            var cachedFallback = StartupThemeFollowResolver.Resolve(
                stalePersistedWithFollow,
                default,
                missingPathSnapshot,
                overrideStamp,
                sigA,
                tryResolveCached: (key, _) => key == "workshop:1001"
                    ? new CachedThemeFallback(cachedJpgPath, new ThemePalette("113355", "77CCFF"), ThemeFraming.Default, 16d / 9, 2560, 1440)
                    : null);
            check(cachedFallback.Kind == StartupFollowKind.UseSnapshot
                  && string.Equals(cachedFallback.ImagePath, cachedJpgPath, StringComparison.OrdinalIgnoreCase)
                  && cachedFallback.Palette?.TintHex == "113355",
                "Snapshot with missing image path recovers cleanly from valid Layer B theme cache");

            // 11. Video snapshot with changed Layer A VideoFramePercent -> suppresses stale frame.
            var videoSnapshot = snapshotImg with { WallpaperType = "video", VideoFramePercent = 15 };
            var changedVideoPct = StartupThemeFollowResolver.Resolve(
                stalePersistedWithFollow,
                default,
                videoSnapshot,
                overrideStamp,
                sigA,
                manualOverride: new WallpaperThemeOverride { VideoFramePercent = 55 });
            check(changedVideoPct.Kind == StartupFollowKind.PendingSuppressArtwork && changedVideoPct.SuppressArtwork,
                "Video snapshot suppresses stale frame when pinned VideoFramePercent changed");

            // 12. LowMemory mode applies snapshot palette immediately with ImagePath = null.
            var lowMemHit = StartupThemeFollowResolver.Resolve(
                stalePersistedWithFollow with { LowMemory = true },
                default,
                missingPathSnapshot,
                overrideStamp,
                sigA);
            check(lowMemHit.Kind == StartupFollowKind.UseSnapshot
                  && lowMemHit.ImagePath is null
                  && lowMemHit.Palette?.TintHex == "2B4C7E",
                "LowMemory mode applies matching snapshot palette immediately without requiring an image file");

            // 13. FollowedWallpaperSnapshotStore persistence, UpdateCachedImagePath, corrupt tolerance, and delete.
            FollowedWallpaperSnapshotStore.Save(temp.FullName, snapshotOverride);
            var reloaded = FollowedWallpaperSnapshotStore.Read(temp.FullName);
            check(reloaded is { WallpaperKey: "workshop:1001", ImageIsOverride: true, FocusX: 42 },
                "FollowedWallpaperSnapshotStore round-trips snapshot cleanly");

            FollowedWallpaperSnapshotStore.UpdateCachedImagePath(temp.FullName, "workshop:9999", cachedJpgPath, 1920, 1080, 16d / 9);
            check(FollowedWallpaperSnapshotStore.Read(temp.FullName)?.ImageIsOverride == true,
                "UpdateCachedImagePath ignores updates for a different wallpaper key");

            FollowedWallpaperSnapshotStore.UpdateCachedImagePath(temp.FullName, "workshop:1001", cachedJpgPath, 1920, 1080, 16d / 9);
            var upgraded = FollowedWallpaperSnapshotStore.Read(temp.FullName);
            check(upgraded is { ImageIsOverride: false, SourceWidth: 1920, SourceHeight: 1080 }
                  && string.Equals(upgraded.ImagePath, cachedJpgPath, StringComparison.OrdinalIgnoreCase),
                "UpdateCachedImagePath upgrades active snapshot to Layer B cached JPEG");

            File.WriteAllText(FollowedWallpaperSnapshotStore.PathIn(temp.FullName), "{corrupt-json");
            check(FollowedWallpaperSnapshotStore.Read(temp.FullName) is null,
                "FollowedWallpaperSnapshotStore returns null safely on corrupt JSON");

            FollowedWallpaperSnapshotStore.Delete(temp.FullName);
            check(!File.Exists(FollowedWallpaperSnapshotStore.PathIn(temp.FullName)),
                "FollowedWallpaperSnapshotStore.Delete removes snapshot cleanly");

            // 14. ManualThemeAnchor parse/format round-trip including legacy ticks-only format.
            var parsedFull = ManualThemeAnchor.Parse(new ManualThemeAnchor(123456789, sigA).Format());
            var parsedLegacy = ManualThemeAnchor.Parse("987654321");
            check(parsedFull == new ManualThemeAnchor(123456789, sigA)
                  && parsedLegacy == new ManualThemeAnchor(987654321, null),
                "ManualThemeAnchor parses both full and legacy ticks-only formats");
        }
        finally
        {
            try { temp.Delete(recursive: true); } catch { }
        }

        Console.WriteLine("Startup theme follow checks passed.");
    }
}
