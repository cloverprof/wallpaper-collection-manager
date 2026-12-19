using System.IO;
using System.Text.Json;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class ThemeCropperChecks
{
    private const double Wide = 16d / 9, Rail = 187d / 860, Banner = 1180d / 214;

    public static void Run(Action<bool, string> check)
    {
        CheckFramingRectRoundTrip(check);
        CheckClampingAndAspectLock(check);
        CheckInteractiveGestures(check);
        CheckIndependentRailAndBannerPersistence(check);
        Console.WriteLine("Theme cropper checks passed.");
    }

    private static bool Near(double a, double b, double eps = 1e-9) => Math.Abs(a - b) <= eps;

    private static bool Inside(CropRect r) =>
        r.X >= -1e-9 && r.Y >= -1e-9 && r.Right <= 1 + 1e-9 && r.Bottom <= 1 + 1e-9 && r.Width > 0 && r.Height > 0;

    private static void CheckFramingRectRoundTrip(Action<bool, string> check)
    {
        var railCenter = ThemeCropMath.FromFraming(50, 50, 100, Wide, Rail);
        check(Near(railCenter.Height, 1) && Near(railCenter.Width, Rail / Wide) && Near(railCenter.CenterX, .5) && Near(railCenter.Y, 0),
            "Cover crop for a tall sidebar on a wide image spans full height and is centred at focus 50/50");

        var bannerTop = ThemeCropMath.FromFraming(50, 0, 100, Wide, Banner);
        check(Near(bannerTop.Width, 1) && Near(bannerTop.Height, Wide / Banner) && Near(bannerTop.Y, 0),
            "Cover crop for a wide banner spans full width and focus 0 pins it to the top edge");

        var zoomed = ThemeCropMath.FromFraming(100, 100, 250, Wide, Banner);
        check(Near(zoomed.Width, .4) && Near(zoomed.Right, 1) && Near(zoomed.Bottom, 1),
            "Zoom 250 shrinks the crop to 40% and focus 100 sits flush with the bottom-right edge");

        bool exact = true;
        foreach (double target in new[] { Rail, Banner, 1d })
        foreach (int zoom in new[] { 120, 137, 175, 250 })
        foreach (int fx in new[] { 0, 18, 50, 83, 100 })
        foreach (int fy in new[] { 0, 35, 50, 100 })
        {
            var rect = ThemeCropMath.FromFraming(fx, fy, zoom, Wide, target);
            exact &= ThemeCropMath.ToFraming(rect, Wide, target) == new CropFraming(fx, fy, zoom);
        }
        check(exact, "Framing → crop rect → framing round-trips losslessly for sidebar, banner and square targets");

        var noExcess = ThemeCropMath.FromFraming(40, 35, 100, Wide, Rail);
        check(ThemeCropMath.ToFraming(noExcess, Wide, Rail, fallbackX: 40, fallbackY: 35) == new CropFraming(40, 35, 100),
            "An axis without excess keeps its previous focus instead of drifting to 50");
    }

    private static void CheckClampingAndAspectLock(Action<bool, string> check)
    {
        var huge = ThemeCropMath.Constrain(new CropRect(-.4, .9, 5, 5), Wide, Banner);
        check(Inside(huge) && Near(huge.Width, 1) && Near(ThemeCropMath.PixelAspect(huge, Wide), Banner, 1e-6),
            "Oversized boxes clamp to the zoom-100 cover size inside the image and keep the banner aspect");

        var tiny = ThemeCropMath.Constrain(new CropRect(.98, .98, .001, .2), Wide, Rail);
        var (min, _) = ThemeCropMath.WidthRange(Wide, Rail);
        check(Inside(tiny) && Near(tiny.Width, min) && Near(ThemeCropMath.PixelAspect(tiny, Wide), Rail, 1e-6),
            "Tiny boxes grow to the zoom-250 minimum, stay inside the image and keep the sidebar aspect");

        var nan = ThemeCropMath.Constrain(new CropRect(double.NaN, double.PositiveInfinity, double.NaN, 0), Wide, Rail);
        check(Inside(nan) && Near(nan.CenterX, .5) && ThemeCropMath.ToFraming(nan, Wide, Rail).Zoom == 100,
            "Non-finite crop input falls back to a centred cover crop");

        var portrait = ThemeCropMath.FromFraming(50, 20, 100, 9d / 16, Banner);
        check(Inside(portrait) && Near(portrait.Width, 1) && Near(ThemeCropMath.PixelAspect(portrait, 9d / 16), Banner, 1e-6),
            "Portrait artwork still yields an aspect-locked banner crop inside the image");

        var moved = ThemeCropMath.Move(ThemeCropMath.FromFraming(50, 50, 200, Wide, Banner), 3, -3);
        check(Inside(moved) && Near(moved.Right, 1) && Near(moved.Y, 0), "Dragging past the edge stops flush with the image bounds");
    }

    private static void CheckInteractiveGestures(Action<bool, string> check)
    {
        var drawn = ThemeCropMath.Span(.2, .2, .55, .9, Wide, Banner);
        check(Inside(drawn) && Near(drawn.X, .2) && Near(drawn.Y, .2) && Near(ThemeCropMath.PixelAspect(drawn, Wide), Banner, 1e-6),
            "Drawing a new box from a press point anchors its top-left corner and locks the banner aspect");

        var backwards = ThemeCropMath.Span(.6, .9, .5, .1, Wide, Rail);
        check(Inside(backwards) && Near(backwards.Right, .6) && Near(backwards.Bottom, .9) &&
              Near(ThemeCropMath.PixelAspect(backwards, Wide), Rail, 1e-6),
            "Dragging up-left from the anchor flips the box so the anchor stays its bottom-right corner");

        var start = ThemeCropMath.FromFraming(50, 50, 200, Wide, Banner);
        var grown = ThemeCropMath.Span(start.X, start.Y, start.Right + .2, start.Bottom + .2, Wide, Banner);
        check(Inside(grown) && Near(grown.X, start.X) && Near(grown.Y, start.Y) && grown.Width > start.Width,
            "Corner resize keeps the opposite corner fixed while the box grows");

        var past = ThemeCropMath.Span(.7, .5, 5, 5, Wide, Rail);
        check(Inside(past) && Near(ThemeCropMath.PixelAspect(past, Wide), Rail, 1e-6),
            "Resizing far beyond the image clamps inside bounds without breaking the aspect lock");

        var click = ThemeCropMath.Span(.5, .5, .5, .5, Wide, Banner);
        var (min, _) = ThemeCropMath.WidthRange(Wide, Banner);
        check(Inside(click) && Near(click.Width, min), "A zero-length draw produces the minimum box instead of a degenerate one");

        var zoomIn = ThemeCropMath.ScaleAround(ThemeCropMath.FromFraming(50, 50, 100, Wide, Banner), .5, .25, .5, Wide, Banner);
        check(Inside(zoomIn) && ThemeCropMath.ToFraming(zoomIn, Wide, Banner).Zoom == 200 && zoomIn.CenterX < .5,
            "Wheel zoom about a pointer halves the box toward that pointer");
        var zoomOut = ThemeCropMath.ScaleAround(zoomIn, 9, .9, .9, Wide, Banner);
        check(Inside(zoomOut) && ThemeCropMath.ToFraming(zoomOut, Wide, Banner).Zoom == 100,
            "Zooming out clamps at the full cover crop");
    }

    private static void CheckIndependentRailAndBannerPersistence(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-cropper-");
        try
        {
            const string key = "workshop:3141592653";
            string path = Path.Combine(tempDir.FullName, WallpaperThemeOverrideStore.FileName);
            File.WriteAllText(path, "{\"" + key + "\":" +
                """{"focusX":12,"focusY":40,"zoom":150,"accent":"AA3355","updatedUtc":"2026-01-02T03:04:05+00:00"}""" + "}");
            var legacy = new WallpaperThemeOverrideStore(tempDir.FullName).Get(key);
            var auto = new ThemeFraming(50, 36, 100, 47, 33, 118);
            var applied = legacy?.ApplyTo(new AppearanceSettings(), auto);
            check(legacy is { RailX: null, RailY: null, RailZoom: null } &&
                  applied is { FocusX: 12, FocusY: 40, Zoom: 150, RailX: 47, RailY: 33, RailZoom: 118 },
                "Legacy Layer A JSON without sidebar fields keeps its banner crop and falls back to auto sidebar framing");

            var store = new WallpaperThemeOverrideStore(tempDir.FullName);
            var baseline = new AppearanceSettings() with { FocusX = 12, FocusY = 40, Zoom = 150, RailX = 47, RailY = 33, RailZoom = 118 };
            var railCrop = ThemeCropMath.ToFraming(ThemeCropMath.Span(.1, .05, .2, .95, Wide, Rail), Wide, Rail);
            var edited = baseline with { RailX = railCrop.FocusX, RailY = railCrop.FocusY, RailZoom = railCrop.Zoom };
            var captured = WallpaperThemeOverride.CaptureDiff(baseline, edited, legacy);
            store.Set(key, captured);
            var reread = new WallpaperThemeOverrideStore(tempDir.FullName).Get(key);
            check(reread is { FocusX: 12, FocusY: 40, Zoom: 150, Accent: "AA3355" } &&
                  reread.RailX == railCrop.FocusX && reread.RailY == railCrop.FocusY && reread.RailZoom == railCrop.Zoom,
                "Saving a sidebar crop persists alongside the untouched banner crop and survives a store reload");

            string json = File.ReadAllText(path);
            check(json.Contains("\"railZoom\"", StringComparison.Ordinal) && !json.Contains("\"shade\"", StringComparison.Ordinal),
                "Layer A JSON stays sparse: only edited framing and colors are written");

            var railOnlyAuto = reread!.WithoutFraming(banner: false, rail: true);
            check(railOnlyAuto is { RailX: null, RailY: null, RailZoom: null, FocusX: 12, Zoom: 150 },
                "Reset-to-auto for the sidebar drops only the sidebar crop");
            var framingOnly = new WallpaperThemeOverride { FocusX = 5, RailZoom = 140 };
            check(framingOnly.WithoutFraming(banner: true, rail: true) is null,
                "Resetting both crops of a framing-only override removes the record entirely");

            var prefs = JsonSerializer.Deserialize<AppearanceSettings>("""{"scene":"custom","focusX":20}""", ClassificationRules.JsonOptions)!;
            check(prefs is { FocusX: 20, RailX: 50, RailY: 50, RailZoom: 100, RailVisible: true },
                "Older appearance.json without sidebar framing reads with centred full-height sidebar defaults");
        }
        finally
        {
            try { tempDir.Delete(true); } catch (IOException) { }
        }
    }
}
