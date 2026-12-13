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
        check(!defaults.RealtimeGlass && defaults.Finish == WindowFinish.Solid, "Desktop capture is opt-in");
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
    }
}
