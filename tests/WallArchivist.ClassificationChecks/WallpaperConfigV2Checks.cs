using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class WallpaperConfigV2Checks
{
    public static void Run(Action<bool, string> check)
    {
        var tempRoot = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "WallArchivist-WpConfigV2-" + Guid.NewGuid().ToString("N")[..8]));
        try
        {
            CheckMonitorGeometryAndHeadlessFallback(check);
            CheckSmartFitModes16x10And16x9(check);
            CheckSmartFitTaskbarAllEdgesAndFaceCenter(check);
            CheckMagneticSnapAndFineNudges(check);
            CheckFramingEdgeCaseRegressions(check);
            CheckAll25LutDescriptors(check);
            CheckFilterRecipesShadowMoodAndCrud(tempRoot, check);
            CheckHeaderProbingAndAspectBucketing(tempRoot, check);
            CheckModularScopedBatchEngine(tempRoot, check);
        }
        finally
        {
            try { tempRoot.Delete(recursive: true); } catch { }
        }
    }

    private static void CheckMonitorGeometryAndHeadlessFallback(Action<bool, string> check)
    {
        var m16x10 = MonitorGeometry.Create(2560, 1600, taskbarBottomPx: 48, dpi: 144);
        check(Math.Abs(m16x10.AspectRatio - 1.6) < 1e-6, "16:10 monitor aspect ratio is 1.6");
        check(Math.Abs(m16x10.DpiScale - 1.5) < 1e-6, "144 DPI maps cleanly to 1.5x scale");
        check(m16x10.TaskbarEdge == TaskbarEdge.Bottom
            && Math.Abs(m16x10.TaskbarBottomFraction - 0.03) < 1e-6
            && Math.Abs(m16x10.WorkBottomFraction - 0.97) < 1e-6
            && Math.Abs(m16x10.WorkCenterYFraction - 0.485) < 1e-6,
            "2560x1600 with 48px bottom taskbar reports exact 3% inset and 48.5% work center");

        var leftBar = MonitorGeometry.Create(2560, 1600, taskbarLeftPx: 64);
        check(leftBar.TaskbarEdge == TaskbarEdge.Left
            && Math.Abs(leftBar.WorkLeftFraction - 0.025) < 1e-6,
            "Left-docked taskbar edge and fraction detected accurately");

        var topBar = MonitorGeometry.Create(1920, 1080, taskbarTopPx: 40);
        check(topBar.TaskbarEdge == TaskbarEdge.Top
            && Math.Abs(topBar.WorkTopFraction - (40.0 / 1080.0)) < 1e-6,
            "Top-docked taskbar edge and fraction detected accurately");

        var rightBar = MonitorGeometry.Create(3440, 1440, taskbarRightPx: 86);
        check(rightBar.TaskbarEdge == TaskbarEdge.Right
            && Math.Abs(rightBar.WorkRightFraction - (1.0 - 86.0 / 3440.0)) < 1e-6,
            "Right-docked taskbar edge and fraction detected accurately");

        var allMonitors = WallpaperFramingMath.GetAllMonitorGeometries();
        check(allMonitors.Count >= 1 && allMonitors[0].MonitorWidth > 0 && allMonitors[0].MonitorHeight > 0,
            "GetAllMonitorGeometries returns at least one valid monitor or headless fallback");
    }

    private static void CheckSmartFitModes16x10And16x9(Action<bool, string> check)
    {
        const double aspect16x9 = 16.0 / 9.0;
        const double aspect16x10 = 16.0 / 10.0;
        var mon16x10 = MonitorGeometry.Create(2560, 1600, taskbarBottomPx: 48, dpi: 144);
        var mon16x9 = MonitorGeometry.Create(1920, 1080, taskbarBottomPx: 40, dpi: 96);

        // 1. FillCenter: 16:10 monitor + 16:9 wallpaper => exact cover zoom 111.2%, centered (50, 50), zero black gaps.
        var fillCenter = WallpaperFramingMath.ComputeSmartFit(SmartFitMode.FillCenter, mon16x10, aspect16x9);
        check(fillCenter.State.Alignment == WallpaperAlignmentMode.Free
            && Math.Abs(fillCenter.State.AlignmentX - 50.0) < 1e-6
            && Math.Abs(fillCenter.State.AlignmentY - 50.0) < 1e-6
            && Math.Abs(fillCenter.State.AlignmentZoom - 111.2) < 1e-6
            && !fillCenter.Layout.HasMonitorBlackGaps,
            "FillCenter on 16:10 + 16:9 computes 111.2% zoom centered with zero black gaps");

        // 2. FillTop: 16:10 + 16:9 zoomed (120%) and 16:9 monitor + 16:10 taller wallpaper both lock top edge to 0.0.
        var fillTop16x10 = WallpaperFramingMath.ComputeSmartFit(SmartFitMode.FillTop, mon16x10, aspect16x9, preferredZoom: 120.0);
        check(fillTop16x10.State.Alignment == WallpaperAlignmentMode.Free
            && Math.Abs(fillTop16x10.Layout.ImageRect.Top) < 0.002
            && !fillTop16x10.Layout.HasMonitorBlackGaps,
            "FillTop locks wallpaper top edge to monitor top with zero black gaps");

        var fillTopTaller = WallpaperFramingMath.ComputeSmartFit(SmartFitMode.FillTop, mon16x9, aspect16x10);
        check(fillTopTaller.State.AlignmentY > 55.0
            && Math.Abs(fillTopTaller.Layout.ImageRect.Top) < 0.002
            && !fillTopTaller.Layout.HasMonitorBlackGaps,
            "FillTop on taller 16:10 wallpaper over 16:9 monitor shifts down to prevent head clipping");

        // 3. FillBottom: locks bottom edge to 1.0 with zero black gaps.
        var fillBottom16x10 = WallpaperFramingMath.ComputeSmartFit(SmartFitMode.FillBottom, mon16x10, aspect16x9, preferredZoom: 120.0);
        check(fillBottom16x10.State.Alignment == WallpaperAlignmentMode.Free
            && Math.Abs(fillBottom16x10.Layout.ImageRect.Bottom - 1.0) < 0.002
            && !fillBottom16x10.Layout.HasMonitorBlackGaps,
            "FillBottom locks wallpaper bottom edge to monitor bottom with zero black gaps");

        var fillBottomTaller = WallpaperFramingMath.ComputeSmartFit(SmartFitMode.FillBottom, mon16x9, aspect16x10);
        check(fillBottomTaller.State.AlignmentY < 45.0
            && Math.Abs(fillBottomTaller.Layout.ImageRect.Bottom - 1.0) < 0.002
            && !fillBottomTaller.Layout.HasMonitorBlackGaps,
            "FillBottom on taller 16:10 wallpaper over 16:9 monitor locks bottom cleanly");

        // 4. AvoidTaskbar: solves 16:10 (2560x1600, 48px taskbar) + 16:9 => AlignmentY = 48.5%, zoom = 107.8%, bottom right on 0.97!
        var avoidBar = WallpaperFramingMath.ComputeSmartFit(SmartFitMode.AvoidTaskbar, mon16x10, aspect16x9);
        check(avoidBar.State.Alignment == WallpaperAlignmentMode.Free
            && Math.Abs(avoidBar.State.AlignmentX - 50.0) < 1e-6
            && Math.Abs(avoidBar.State.AlignmentY - 48.5) < 0.11
            && Math.Abs(avoidBar.State.AlignmentZoom - 107.8) < 0.11
            && !avoidBar.Layout.HasWorkAreaBlackGaps
            && Math.Abs(avoidBar.Layout.ImageRect.Bottom - mon16x10.WorkBottomFraction) < 0.002,
            "AvoidTaskbar on 16:10 (48px taskbar) + 16:9 sets AlignmentY=48.5% with bottom sitting right above taskbar");

        // AvoidTaskbar with translucent taskbar cover mode: no black gap even behind taskbar.
        var avoidTranslucent = WallpaperFramingMath.ComputeSmartFit(
            SmartFitMode.AvoidTaskbar, mon16x10, aspect16x9, coverBehindTaskbar: true);
        check(!avoidTranslucent.Layout.HasMonitorBlackGaps
            && Math.Abs(avoidTranslucent.State.AlignmentY - 48.5) < 0.11,
            "AvoidTaskbar(coverBehindTaskbar:true) keeps 48.5% center with zero black bar behind translucent taskbar");

        // Extreme portrait 9:16 wallpaper on 16:9 monitor gracefully uses Cover when cover zoom > 200%.
        var extremeCover = WallpaperFramingMath.ComputeSmartFit(SmartFitMode.FillCenter, mon16x9, 9.0 / 16.0);
        check(extremeCover.State.Alignment == WallpaperAlignmentMode.Cover
            && extremeCover.ClampedByMaxZoom
            && !extremeCover.Layout.HasMonitorBlackGaps,
            "Portrait 9:16 on 16:9 falls back cleanly to WE Cover mode with zero black gaps");
    }

    private static void CheckSmartFitTaskbarAllEdgesAndFaceCenter(Action<bool, string> check)
    {
        const double aspect16x9 = 16.0 / 9.0;
        var mon16x10 = MonitorGeometry.Create(2560, 1600, taskbarBottomPx: 48, dpi: 144);

        // Top, Left, Right taskbar edge offsets
        var topMon = MonitorGeometry.Create(2560, 1600, taskbarTopPx: 48);
        var avoidTop = WallpaperFramingMath.ComputeAvoidTaskbar(topMon, aspect16x9);
        check(!avoidTop.Layout.HasWorkAreaBlackGaps
            && Math.Abs(avoidTop.Layout.ImageRect.Top - topMon.WorkTopFraction) < 0.002,
            "AvoidTaskbar handles top-docked taskbar cleanly");

        var leftMon = MonitorGeometry.Create(2560, 1600, taskbarLeftPx: 64);
        var avoidLeft = WallpaperFramingMath.ComputeAvoidTaskbar(leftMon, aspect16x9);
        check(!avoidLeft.Layout.HasWorkAreaBlackGaps
            && Math.Abs(avoidLeft.Layout.ImageRect.Left - leftMon.WorkLeftFraction) < 0.002,
            "AvoidTaskbar handles left-docked taskbar cleanly");

        var rightMon = MonitorGeometry.Create(2560, 1600, taskbarRightPx: 64);
        var avoidRight = WallpaperFramingMath.ComputeAvoidTaskbar(rightMon, aspect16x9);
        check(!avoidRight.Layout.HasWorkAreaBlackGaps
            && Math.Abs(avoidRight.Layout.ImageRect.Right - rightMon.WorkRightFraction) < 0.002,
            "AvoidTaskbar handles right-docked taskbar cleanly");

        // 5. FaceCenter with hero face + secondary small face
        var heroFace = new DetectedFace(CenterX: 0.70f, CenterY: 0.34f, Width: 0.14f, Height: 0.18f, Confidence: 0.93f, EyeY: 0.31f, IsAnime: true);
        var tinyFace = new DetectedFace(CenterX: 0.15f, CenterY: 0.70f, Width: 0.04f, Height: 0.05f, Confidence: 0.60f, EyeY: null, IsAnime: true);

        var picked = WallpaperFramingMath.SelectPrimaryFace([tinyFace, heroFace]);
        check(picked is { } p && Math.Abs(p.CenterX - heroFace.CenterX) < 1e-5,
            "SelectPrimaryFace chooses highest-prominence hero face");

        var centeredLayout = WallpaperFramingMath.ComputeSmartFit(SmartFitMode.FillCenter, mon16x10, aspect16x9).Layout;
        var faceFit = WallpaperFramingMath.ComputeSmartFit(SmartFitMode.FaceCenter, mon16x10, aspect16x9, [tinyFace, heroFace]);

        double targetX = mon16x10.WorkCenterXFraction;
        double targetY = mon16x10.WorkTopFraction + mon16x10.WorkHeightFraction * 0.38;
        double baseFaceX = centeredLayout.ImageRect.Left + heroFace.CenterX * centeredLayout.ImageRect.Width;
        double fitFaceX = faceFit.Layout.ImageRect.Left + heroFace.CenterX * faceFit.Layout.ImageRect.Width;
        double fitFaceY = faceFit.Layout.ImageRect.Top + heroFace.ResolvedEyeY * faceFit.Layout.ImageRect.Height;

        check(faceFit.UsedFace
            && !faceFit.Layout.HasMonitorBlackGaps
            && Math.Abs(fitFaceX - targetX) < Math.Abs(baseFaceX - targetX)
            && fitFaceY > 0.12 && fitFaceY < 0.60,
            "FaceCenter moves hero face closer to visual upper-center safe zone with zero black edges");

        // FaceCenter without faces falls back cleanly to FillCenter
        var noFaceFit = WallpaperFramingMath.ComputeSmartFit(SmartFitMode.FaceCenter, mon16x10, aspect16x9, []);
        check(!noFaceFit.UsedFace && !noFaceFit.Layout.HasMonitorBlackGaps,
            "FaceCenter falls back to FillCenter with zero black gaps when no face is detected");
    }

    private static void CheckMagneticSnapAndFineNudges(Action<bool, string> check)
    {
        const double aspect16x9 = 16.0 / 9.0;
        var mon16x10 = MonitorGeometry.Create(2560, 1600, taskbarBottomPx: 48);

        // Snap to horizontal + vertical center within 1.5% threshold
        var nearCenter = new WallpaperFramingState(WallpaperAlignmentMode.Free, 50, 49.3, 50.8, 120.0);
        var centerSnap = WallpaperFramingMath.ApplyMagneticSnap(mon16x10, aspect16x9, nearCenter);
        check(centerSnap.HasSnap
            && centerSnap.Guides.HasFlag(FramingSnapGuides.VerticalCenter)
            && centerSnap.Guides.HasFlag(FramingSnapGuides.HorizontalCenter)
            && Math.Abs(centerSnap.State.AlignmentX - 50.0) < 1e-6
            && Math.Abs(centerSnap.State.AlignmentY - 50.0) < 1e-6
            && centerSnap.SnapLineX is { } lx && Math.Abs(lx - 0.5) < 1e-6
            && centerSnap.SnapLineY is { } ly && Math.Abs(ly - 0.5) < 1e-6,
            "Magnetic snap locks to horizontal & vertical centerlines and emits snap guide lines");

        // Snap bottom edge to taskbar top edge (0.97) both when zoomed-in (120%) and when exact work-area fit (107.8%)
        var zoomedNearTaskbar = new WallpaperFramingState(WallpaperAlignmentMode.Free, 50, 50.0, 43.6, 120.0);
        var zoomedTbSnap = WallpaperFramingMath.ApplyMagneticSnap(mon16x10, aspect16x9, zoomedNearTaskbar);
        check(zoomedTbSnap.Guides.HasFlag(FramingSnapGuides.TaskbarTopEdge)
            && Math.Abs(zoomedTbSnap.State.AlignmentY - 43.0) < 0.11
            && zoomedTbSnap.SnapLineY is { } ztby && Math.Abs(ztby - mon16x10.WorkBottomFraction) < 1e-6,
            "Magnetic snap locks zoomed wallpaper bottom edge to taskbar top edge");

        var nearTaskbar = new WallpaperFramingState(WallpaperAlignmentMode.Free, 50, 50.0, 49.1, 107.8);
        var tbSnap = WallpaperFramingMath.ApplyMagneticSnap(mon16x10, aspect16x9, nearTaskbar);
        check(tbSnap.Guides.HasFlag(FramingSnapGuides.TaskbarTopEdge)
            && tbSnap.Guides.HasFlag(FramingSnapGuides.TopEdge)
            && Math.Abs(tbSnap.State.AlignmentY - 48.5) < 0.11
            && tbSnap.SnapLineY is { } tby && Math.Abs(tby - mon16x10.WorkBottomFraction) < 1e-6,
            "Magnetic snap locks work-area-fit wallpaper simultaneously to top edge and taskbar top edge");

        // Snap top edge to monitor top edge (0.0)
        // At zoom=120%, hn=1.08, half=0.54 => CenterY=0.54 means Top=0.0. Try 53.3 (Top=-0.007, within 1.5%).
        var nearTop = new WallpaperFramingState(WallpaperAlignmentMode.Free, 50, 42.0, 53.3, 120.0);
        var topSnap = WallpaperFramingMath.ApplyMagneticSnap(mon16x10, aspect16x9, nearTop);
        check(topSnap.Guides.HasFlag(FramingSnapGuides.TopEdge)
            && Math.Abs(topSnap.State.AlignmentY - 54.0) < 0.11,
            "Magnetic snap locks top edge to monitor top with TopEdge guide");

        // Far from all snap targets (Left=-0.25, Right=0.95, CenterX=0.35; Top=0.08, Bottom=1.16, CenterY=0.62) => no snap
        var farAway = new WallpaperFramingState(WallpaperAlignmentMode.Free, 50, 35.0, 62.0, 120.0);
        var noSnap = WallpaperFramingMath.ApplyMagneticSnap(mon16x10, aspect16x9, farAway);
        check(!noSnap.HasSnap && noSnap.Guides == FramingSnapGuides.None,
            "Magnetic snap does not trigger outside threshold");

        // Fine nudges +/-0.5% and +/-0.1% with clamping
        var start = new WallpaperFramingState(WallpaperAlignmentMode.Free, 50, 50.0, 48.5, 111.2);
        var nHalf = WallpaperFramingMath.NudgeFine(start, dirX: 1, dirY: -1, microStep: false);
        var nMicro = WallpaperFramingMath.NudgeFine(start, dirX: -1, dirY: 1, microStep: true);
        check(Math.Abs(nHalf.AlignmentX - 50.5) < 1e-6 && Math.Abs(nHalf.AlignmentY - 48.0) < 1e-6,
            "Standard fine nudge shifts exact +/-0.5%");
        check(Math.Abs(nMicro.AlignmentX - 49.9) < 1e-6 && Math.Abs(nMicro.AlignmentY - 48.6) < 1e-6,
            "Micro fine nudge shifts exact +/-0.1%");

        var clampedLow = WallpaperFramingMath.NudgePosition(new WallpaperFramingState(WallpaperAlignmentMode.Free, 50, 0.1, 0.2, 10.2), -5.0, -5.0);
        var clampedZoom = WallpaperFramingMath.NudgeZoom(clampedLow, -50.0);
        check(clampedLow.AlignmentX == 0.0 && clampedLow.AlignmentY == 0.0 && clampedZoom.AlignmentZoom == 10.0,
            "Fine nudges and zoom clamp cleanly to WE bounds");

        // Property map round-trip + interactive canvas drag
        var dragged = WallpaperFramingMath.FromCanvasDrag(mon16x10, aspect16x9, start, -0.025, 0.015);
        var propMap = dragged.ToPropertyMap();
        var roundTripped = WallpaperFramingState.FromPropertyMap(propMap);
        check(roundTripped.Alignment == WallpaperAlignmentMode.Free
            && Math.Abs(roundTripped.AlignmentX - 47.5) < 1e-6
            && Math.Abs(roundTripped.AlignmentY - 50.0) < 1e-6
            && Math.Abs(roundTripped.AlignmentZoom - 111.2) < 1e-6,
            "Canvas drag and WE property-map serialization round-trip accurately");
    }

    private static void CheckFramingEdgeCaseRegressions(Action<bool, string> check)
    {
        // P0/P2: NaN/Infinity sanitization in Clamped() and SmartFit preferredZoom
        var badState = new WallpaperFramingState(
            WallpaperAlignmentMode.Free,
            double.NaN,
            double.PositiveInfinity,
            double.NegativeInfinity,
            double.NaN);
        var cleanState = badState.Clamped();
        check(double.IsFinite(cleanState.AlignmentPosition)
            && double.IsFinite(cleanState.AlignmentX)
            && double.IsFinite(cleanState.AlignmentY)
            && double.IsFinite(cleanState.AlignmentZoom),
            "WallpaperFramingState.Clamped sanitizes NaN/Infinity into finite values");

        var mon16x9 = MonitorGeometry.Create(1920, 1080, taskbarBottomPx: 40, dpi: 96);
        var nanSmartFit = WallpaperFramingMath.ComputeFillCenter(mon16x9, 16.0 / 10.0, preferredZoom: double.NaN);
        check(double.IsFinite(nanSmartFit.State.AlignmentZoom) && !nanSmartFit.Layout.HasMonitorBlackGaps,
            "ComputeSmartFit ignores NaN preferredZoom cleanly");

        // P1/P2: AvoidTaskbar portrait fallback to Cover (>200% required zoom) + 21:9 fractional taskbar no-gap rounding
        var portraitAvoid = WallpaperFramingMath.ComputeAvoidTaskbar(mon16x9, 9.0 / 16.0);
        check(portraitAvoid.State.Alignment == WallpaperAlignmentMode.Cover
            && portraitAvoid.ClampedByMaxZoom
            && !portraitAvoid.Layout.HasWorkAreaBlackGaps,
            "ComputeAvoidTaskbar falls back cleanly to Cover mode for portrait 9:16 over 16:9 with zero gaps");

        var ultrawideAvoid = WallpaperFramingMath.ComputeAvoidTaskbar(mon16x9, 21.0 / 9.0);
        check(!ultrawideAvoid.Layout.HasWorkAreaBlackGaps,
            "ComputeAvoidTaskbar on 21:9 over 16:9 (40px taskbar) leaves zero work-area rounding gaps");

        // P1/P2: Geometry-aware NudgeZoom from Cover converts via FromImageRect first (no jump to 100% with black bars)
        var mon16x10 = MonitorGeometry.Create(2560, 1600, taskbarBottomPx: 48, dpi: 144);
        var coverStart = new WallpaperFramingState(WallpaperAlignmentMode.Cover, 50.0, 50.0, 50.0, 100.0);
        var zoomedFromCover = WallpaperFramingMath.NudgeZoom(mon16x10, 16.0 / 9.0, coverStart, +2.0);
        var zoomedLayout = WallpaperFramingMath.ComputeLayout(mon16x10, 16.0 / 9.0, zoomedFromCover);
        check(zoomedFromCover.Alignment == WallpaperAlignmentMode.Free
            && zoomedFromCover.AlignmentZoom > 112.0
            && !zoomedLayout.HasMonitorBlackGaps,
            "Geometry-aware NudgeZoom from Cover preserves visual scale without jumping to 100% black bars");
    }

    private static void CheckAll25LutDescriptors(Action<bool, string> check)
    {
        var all = WallpaperColorFilters.AllDescriptors;
        var luts = WallpaperColorFilters.GetLutDescriptors();

        check(all.Count == 26 && luts.Count == 25, "LUT metadata catalog contains None + all 25 WE LUTs");

        bool allMatched = true;
        foreach (var schemaLut in WallpaperConfigSchema.LutFilters)
        {
            var desc = WallpaperColorFilters.FindById(schemaLut.Id);
            if (desc is null
                || !string.Equals(desc.ChineseName, schemaLut.ChineseName, StringComparison.Ordinal)
                || !string.Equals(desc.EnglishName, schemaLut.EnglishName, StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(desc.ChineseDescription)
                || string.IsNullOrWhiteSpace(desc.EnglishDescription)
                || desc.Categories.Count == 0
                || desc.ChineseTags.Count == 0
                || desc.EnglishTags.Count == 0
                || !WallpaperColorMath.TryParseHex(desc.AccentHex, out _))
            {
                allMatched = false;
                break;
            }
        }
        check(allMatched, "All 25/25 LUT descriptors match WallpaperConfigSchema IDs with bilingual descriptions, tags, and valid accent hex");

        var cyber = WallpaperColorFilters.FilterByCategory(LutToneCategory.Cyber, includeNone: false);
        check(cyber.Any(d => d.Id == "tower") && cyber.Any(d => d.Id == "aliens_2"),
            "Category filter finds cyber LUTs accurately");

        check(WallpaperColorFilters.Search("月光").Any(d => d.Id == "lutx32_bluenavy")
            && WallpaperColorFilters.Search("handheld").Any(d => d.Id == "gamebob_2"),
            "Bilingual LUT search matches Chinese and English descriptions/names");
    }

    private static void CheckFilterRecipesShadowMoodAndCrud(DirectoryInfo tempRoot, Action<bool, string> check)
    {
        // Deterministic ShadowMood curve monotonicity & identity at 0
        var baseRecipe = new WallpaperFilterRecipe
        {
            Name = "深夜赛博",
            Brightness = 52,
            Contrast = 54,
            Saturation = 62,
            HueShift = 48,
            ShadowMood = 0.0,
            BaseLutId = "lutx32_adventure",
            LutStrength = 85
        };

        var pZero = WallpaperColorFilters.ResolveEffectiveWeColorParams(baseRecipe);
        check(pZero.Brightness == 52 && pZero.Contrast == 54 && pZero.ShowColorOptions
            && pZero.BaseLutId == "lutx32_adventure" && pZero.LutStrength == 85,
            "ShadowMood=0 preserves exact Brightness/Contrast and enables WE color options");

        double[] moods = [-1.0, -0.5, 0.0, 0.5, 1.0];
        var curve = moods.Select(m =>
        {
            var r = baseRecipe.CloneNormalized();
            r.ShadowMood = m;
            return WallpaperColorFilters.ResolveEffectiveWeColorParams(r);
        }).ToArray();

        bool monotonic = true;
        for (int i = 1; i < curve.Length; i++)
        {
            if (curve[i].Brightness <= curve[i - 1].Brightness || curve[i].Contrast >= curve[i - 1].Contrast)
                monotonic = false;
        }
        check(monotonic && curve[0].Brightness == 38 && curve[0].Contrast == 64
            && curve[^1].Brightness == 66 && curve[^1].Contrast == 44,
            "ShadowMood deterministic curve maps monotonically to WE Brightness & Contrast");

        // JSON and Base64 share round-trip
        baseRecipe.ShadowMood = -0.65;
        string json = WallpaperColorFilters.ExportRecipeJson(baseRecipe);
        var fromJson = WallpaperColorFilters.ParseRecipeSharePayload(json);
        check(fromJson.Name == "深夜赛博" && fromJson.Brightness == 52 && fromJson.Contrast == 54
            && fromJson.Saturation == 62 && fromJson.HueShift == 48
            && Math.Abs(fromJson.ShadowMood - (-0.65)) < 1e-6
            && fromJson.BaseLutId == "lutx32_adventure" && fromJson.LutStrength == 85,
            "Filter recipe JSON export/import round-trips all fields");

        string b64 = WallpaperColorFilters.ExportRecipeBase64(baseRecipe);
        var fromB64 = WallpaperColorFilters.ParseRecipeSharePayload(b64);
        check(fromB64.Name == baseRecipe.Name && Math.Abs(fromB64.ShadowMood - (-0.65)) < 1e-6
            && fromB64.BaseLutId == "lutx32_adventure",
            "Filter recipe Base64 export/import round-trips accurately");

        bool threwInvalid = false;
        try { WallpaperColorFilters.ParseRecipeSharePayload("{\"unrelated\": 123}"); }
        catch (FormatException) { threwInvalid = true; }
        check(threwInvalid, "ParseRecipeSharePayload rejects unrelated JSON payloads");

        // Backward-compatible persistence + CRUD in WallpaperConfigStore
        var profileDir = tempRoot.CreateSubdirectory("recipe-profile");
        File.WriteAllText(Path.Combine(profileDir.FullName, "wallpaper-config.json"),
            """{"Version":1,"Preferences":{"Opacity":0.8},"PresetsByWallpaper":{},"CachedValues":{}}""");

        var store = new WallpaperConfigStore(profileDir.FullName);
        check(store.ListFilterRecipes().Count == 0, "Legacy wallpaper-config.json loads cleanly with empty filter recipes");

        var saved = store.SaveFilterRecipe(baseRecipe);
        var reloadedStore = new WallpaperConfigStore(profileDir.FullName);
        var list = reloadedStore.ListFilterRecipes();
        check(list.Count == 1 && list[0].Id == saved.Id && list[0].Name == "深夜赛博",
            "SaveFilterRecipe persists atomically and reloads across store instances");

        // Upsert by same name updates existing entry rather than duplicating
        saved.Saturation = 74;
        reloadedStore.SaveFilterRecipe(saved);
        check(reloadedStore.ListFilterRecipes().Count == 1 && reloadedStore.ListFilterRecipes()[0].Saturation == 74,
            "SaveFilterRecipe upserts cleanly by Id/Name");

        // ApplyToConfig touches only the 7 color/LUT keys
        var wpValues = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase)
        {
            ["volume"] = JsonValue.Create(25),
            ["alignment"] = JsonValue.Create(4),
            ["custom_speed"] = JsonValue.Create(1.5)
        };
        var delta = reloadedStore.ApplyFilterRecipeToConfig(saved, wpValues);
        check(delta.Count == 7
            && wpValues["volume"]?.GetValue<int>() == 25
            && wpValues["alignment"]?.GetValue<int>() == 4
            && wpValues["wcc_v"]?.GetValue<string>() == "lutx32_adventure"
            && wpValues["wec_sa"]?.GetValue<int>() == 74,
            "ApplyFilterRecipeToConfig mutates only WE color/LUT properties and preserves other settings");

        // Rename collision: renaming recipe B to existing recipe A's name must reject without clobbering A
        var recipeA = reloadedStore.SaveFilterRecipe(new WallpaperFilterRecipe { Name = "WarmLook", Brightness = 55 });
        var recipeB = reloadedStore.SaveFilterRecipe(new WallpaperFilterRecipe { Name = "CoolLook", Brightness = 45 });
        var renameAttempt = recipeB.CloneNormalized();
        renameAttempt.Name = "WarmLook";
        bool renameRejected = false;
        try { reloadedStore.SaveFilterRecipe(renameAttempt); }
        catch (InvalidOperationException) { renameRejected = true; }
        var afterCollision = reloadedStore.ListFilterRecipes();
        check(renameRejected
            && afterCollision.Any(r => r.Id == recipeA.Id && r.Name == "WarmLook" && r.Brightness == 55)
            && afterCollision.Any(r => r.Id == recipeB.Id && r.Name == "CoolLook" && r.Brightness == 45),
            "SaveFilterRecipe rejects renaming recipe B onto existing recipe A without clobbering either");
        reloadedStore.DeleteFilterRecipe(recipeA.Id);
        reloadedStore.DeleteFilterRecipe(recipeB.Id);

        check(reloadedStore.DeleteFilterRecipe(saved.Id) && reloadedStore.ListFilterRecipes().Count == 0,
            "DeleteFilterRecipe removes recipe and persists");
    }

    private static void CheckHeaderProbingAndAspectBucketing(DirectoryInfo tempRoot, Action<bool, string> check)
    {
        var probeDir = tempRoot.CreateSubdirectory("probes");

        string pngPath = Path.Combine(probeDir.FullName, "p16x9.png");
        WriteMinimalPngHeader(pngPath, 1920, 1080);

        string jpgPath = Path.Combine(probeDir.FullName, "p16x10.jpg");
        WriteMinimalJpegHeader(jpgPath, 2560, 1600);

        string gifPath = Path.Combine(probeDir.FullName, "p21x9.gif");
        WriteMinimalGifHeader(gifPath, 3440, 1440);

        string bmpPath = Path.Combine(probeDir.FullName, "p4x3.bmp");
        WriteMinimalBmpHeader(bmpPath, 1024, 768);

        string webpPath = Path.Combine(probeDir.FullName, "p9x16.webp");
        WriteMinimalWebpVp8lHeader(webpPath, 1080, 1920);

        string mp4Path = Path.Combine(probeDir.FullName, "v21x9.mp4");
        WriteMinimalMp4Header(mp4Path, 2560, 1080);

        check(WallpaperAspectClassifier.TryProbeImageDimensions(pngPath, out int pw, out int ph)
            && pw == 1920 && ph == 1080 && WallpaperAspectClassifier.ClassifyRatio(pw, ph) == WallpaperAspectBucket.Standard16x9,
            "PNG header probe extracts 1920x1080 -> Standard16x9");

        check(WallpaperAspectClassifier.TryProbeImageDimensions(jpgPath, out int jw, out int jh)
            && jw == 2560 && jh == 1600 && WallpaperAspectClassifier.ClassifyRatio(jw, jh) == WallpaperAspectBucket.Tall16x10,
            "JPEG SOF header probe extracts 2560x1600 -> Tall16x10");

        check(WallpaperAspectClassifier.TryProbeImageDimensions(gifPath, out int gw, out int gh)
            && gw == 3440 && gh == 1440 && WallpaperAspectClassifier.ClassifyRatio(gw, gh) == WallpaperAspectBucket.Ultrawide21x9,
            "GIF header probe extracts 3440x1440 -> Ultrawide21x9");

        check(WallpaperAspectClassifier.TryProbeImageDimensions(bmpPath, out int bw, out int bh)
            && bw == 1024 && bh == 768 && WallpaperAspectClassifier.ClassifyRatio(bw, bh) == WallpaperAspectBucket.Classic4x3OrSquare,
            "BMP header probe extracts 1024x768 -> Classic4x3OrSquare");

        check(WallpaperAspectClassifier.TryProbeImageDimensions(webpPath, out int ww, out int wh)
            && ww == 1080 && wh == 1920 && WallpaperAspectClassifier.ClassifyRatio(ww, wh) == WallpaperAspectBucket.Portrait,
            "WEBP VP8L header probe extracts 1080x1920 -> Portrait");

        check(WallpaperAspectClassifier.TryProbeMp4Dimensions(mp4Path, out int vw, out int vh)
            && vw == 2560 && vh == 1080 && WallpaperAspectClassifier.ClassifyRatio(vw, vh) == WallpaperAspectBucket.Ultrawide21x9,
            "MP4 tkhd box probe extracts 2560x1080 -> Ultrawide21x9 without frame decoding");

        // Square Workshop preview + explicit 4K tag resolves to Standard16x9 instead of Square
        string sqPng = Path.Combine(probeDir.FullName, "sq.png");
        WriteMinimalPngHeader(sqPng, 512, 512);
        var classifier = new WallpaperAspectClassifier();
        var sqWithTag = new WallpaperInfo { PreviewPath = sqPng, WorkshopTags = ["Anime", "3840 x 2160"] };
        var sqClassified = classifier.Classify(sqWithTag);
        check(sqClassified.Bucket == WallpaperAspectBucket.Standard16x9
            && sqClassified.Source == AspectProbeSource.WorkshopTagResolution,
            "Square Steam thumbnail falls back cleanly to explicit Workshop resolution tag");
    }

    private static void CheckModularScopedBatchEngine(DirectoryInfo tempRoot, Action<bool, string> check)
    {
        var libDir = tempRoot.CreateSubdirectory("batch-lib");
        var profileDir = tempRoot.CreateSubdirectory("batch-profile");
        var weDir = tempRoot.CreateSubdirectory("batch-we");

        WallpaperInfo MakeWp(string id, int w, int h, string type = "scene")
        {
            var dir = libDir.CreateSubdirectory(id);
            string preview = Path.Combine(dir.FullName, "preview.png");
            WriteMinimalPngHeader(preview, w, h);
            if (type == "scene") File.WriteAllText(Path.Combine(dir.FullName, "scene.pkg"), "pkg");
            string proj = Path.Combine(dir.FullName, "project.json");
            File.WriteAllText(proj, $$"""{"title":"WP {{id}}","type":"{{type}}","preview":"preview.png"}""");
            return new WallpaperInfo { Title = $"WP {id}", ProjectJsonPath = proj, PreviewPath = preview, WorkshopId = id };
        }

        var wp16x9A = MakeWp("4001", 1920, 1080);
        var wp16x9B = MakeWp("4002", 2560, 1440);
        var wp16x10 = MakeWp("4003", 2560, 1600);
        var wp21x9 = MakeWp("4004", 3440, 1440);
        var wpMissing = new WallpaperInfo { Title = "Missing", ProjectJsonPath = Path.Combine(libDir.FullName, "nope", "project.json") };

        WallpaperInfo[] all = [wp16x9A, wp16x9B, wp16x10, wp21x9, wpMissing];
        WallpaperInfo[] filtered = [wp16x9A, wp16x10];
        WallpaperInfo[] selected = [wp16x9B];

        var sourceValues = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase)
        {
            ["volume"] = JsonValue.Create(12),
            ["rate"] = JsonValue.Create(90),
            ["alignment"] = JsonValue.Create(4),
            ["alignmentx"] = JsonValue.Create(50.0),
            ["alignmenty"] = JsonValue.Create(48.5),
            ["alignmentz"] = JsonValue.Create(107.8),
            ["wec_e"] = JsonValue.Create(true),
            ["wec_brs"] = JsonValue.Create(46),
            ["wec_con"] = JsonValue.Create(58),
            ["wec_sa"] = JsonValue.Create(60),
            ["wec_hue"] = JsonValue.Create(50),
            ["wcc_v"] = JsonValue.Create("lutx32_bluenavy"),
            ["wcc_amt"] = JsonValue.Create(75),
            ["cameraparallax"] = JsonValue.Create(false),
            ["custom_particle_speed"] = JsonValue.Create(2.5)
        };

        // Module mask extraction must never include unselected modules or custom keys
        var colorOnly = WallpaperConfigStore.ExtractModuleProperties(sourceValues, WallpaperConfigModuleMask.ColorAndFilter);
        check(colorOnly.Count == 7 && colorOnly.ContainsKey("wcc_v")
            && !colorOnly.ContainsKey("volume") && !colorOnly.ContainsKey("alignmentz") && !colorOnly.ContainsKey("custom_particle_speed"),
            "ExtractModuleProperties(ColorAndFilter) isolates only the 7 color/LUT keys");

        var classifier = new WallpaperAspectClassifier();

        // Dry-run scope previews
        var previewFiltered = WallpaperConfigStore.BuildBatchDryRunPreview(new WallpaperBatchRequest
        {
            Scope = WallpaperBatchTargetScope.CurrentFilteredList,
            ModuleMask = WallpaperConfigModuleMask.ColorAndFilter,
            SourceProperties = sourceValues,
            FilteredWallpapers = filtered,
            MonitorCount = 2
        }, classifier);
        check(previewFiltered.TargetWallpaperCount == 2
            && previewFiltered.TotalPropertyWriteCount == 2 * 7 * 2,
            "CurrentFilteredList dry-run computes exact wallpaper & property write counts");

        var previewSelection = WallpaperConfigStore.BuildBatchDryRunPreview(new WallpaperBatchRequest
        {
            Scope = WallpaperBatchTargetScope.CurrentSelection,
            ModuleMask = WallpaperConfigModuleMask.AlignmentAndZoom,
            SourceProperties = sourceValues,
            SelectedWallpapers = selected,
            SpecificMonitorIndex = 0
        }, classifier);
        check(previewSelection.TargetWallpaperCount == 1
            && previewSelection.EffectivePropertiesToWrite.ContainsKey("alignmenty")
            && !previewSelection.EffectivePropertiesToWrite.ContainsKey("wcc_v"),
            "CurrentSelection dry-run targets only selected wallpapers with AlignmentAndZoom mask");

        var previewAspect = WallpaperConfigStore.BuildBatchDryRunPreview(new WallpaperBatchRequest
        {
            Scope = WallpaperBatchTargetScope.AspectRatioBucket,
            TargetAspectBucket = WallpaperAspectBucket.Standard16x9,
            ModuleMask = WallpaperConfigModuleMask.AlignmentAndZoom,
            SourceProperties = sourceValues,
            AllLibraryWallpapers = all
        }, classifier);
        check(previewAspect.TargetWallpaperCount == 2
            && previewAspect.SkippedMissingFiles == 1
            && previewAspect.SkippedNonMatchingAspect == 2,
            "AspectRatioBucket dry-run filters exactly 2 16:9 wallpapers and reports skipped counts");

        var previewAll = WallpaperConfigStore.BuildBatchDryRunPreview(new WallpaperBatchRequest
        {
            Scope = WallpaperBatchTargetScope.EntireLibrary,
            ModuleMask = WallpaperConfigModuleMask.AllGeneral,
            SourceProperties = sourceValues,
            AllLibraryWallpapers = all
        }, classifier);
        check(previewAll.TargetWallpaperCount == 4 && previewAll.SkippedMissingFiles == 1,
            "EntireLibrary dry-run targets all 4 existing wallpapers and skips missing file");

        // Isolated WE config.json modular batch write + backup + preservation of untouched properties
        string user = Environment.UserName;
        string keyA = WallpaperConfigSchema.NormalizeFileKey(Path.Combine(libDir.FullName, "4001", "scene.pkg"));
        string keyB = WallpaperConfigSchema.NormalizeFileKey(Path.Combine(libDir.FullName, "4002", "scene.pkg"));
        string key16x10 = WallpaperConfigSchema.NormalizeFileKey(Path.Combine(libDir.FullName, "4003", "scene.pkg"));

        string cfgPath = Path.Combine(weDir.FullName, "config.json");
        var initialCfg = new JsonObject
        {
            [user] = new JsonObject
            {
                ["wproperties"] = new JsonObject
                {
                    [keyA] = new JsonObject
                    {
                        ["Monitor0"] = new JsonObject
                        {
                            ["volume"] = 88,
                            ["alignment"] = 0,
                            ["custom_particle_speed"] = 9.9
                        }
                    },
                    [key16x10] = new JsonObject
                    {
                        ["Monitor0"] = new JsonObject
                        {
                            ["volume"] = 77,
                            ["wcc_v"] = "desert_4"
                        }
                    }
                }
            }
        };
        File.WriteAllText(cfgPath, initialCfg.ToJsonString());

        var store = new WallpaperConfigStore(profileDir.FullName);
        var applyResult = store.ApplyBatchToConfigFileAsync(cfgPath, new WallpaperBatchRequest
        {
            Scope = WallpaperBatchTargetScope.AspectRatioBucket,
            TargetAspectBucket = WallpaperAspectBucket.Standard16x9,
            ModuleMask = WallpaperConfigModuleMask.ColorAndFilter,
            SourceProperties = sourceValues,
            AllLibraryWallpapers = all,
            SpecificMonitorIndex = 0
        }, classifier).GetAwaiter().GetResult();

        check(applyResult.UpdatedWallpapers == 2
            && applyResult.UpdatedMonitorEntries == 2
            && !applyResult.Cancelled
            && applyResult.BackupPath is not null && File.Exists(applyResult.BackupPath),
            "ApplyBatchToConfigFileAsync writes 2 scoped 16:9 wallpapers and creates atomic backup");

        var afterRoot = (JsonObject)JsonNode.Parse(File.ReadAllText(cfgPath))!;
        var afterWprops = (JsonObject)afterRoot[user]!["wproperties"]!;
        var monA = (JsonObject)afterWprops[keyA]!["Monitor0"]!;
        var monB = (JsonObject)afterWprops[keyB]!["Monitor0"]!;
        var mon16x10 = (JsonObject)afterWprops[key16x10]!["Monitor0"]!;

        check(monA["wcc_v"]?.GetValue<string>() == "lutx32_bluenavy"
            && monA["wec_brs"]?.GetValue<int>() == 46
            && monA["volume"]?.GetValue<int>() == 88
            && monA["alignment"]?.GetValue<int>() == 0
            && Math.Abs((monA["custom_particle_speed"]?.GetValue<double>() ?? 0) - 9.9) < 1e-6,
            "Modular batch apply mutates ONLY ColorAndFilter keys and preserves volume, alignment, and custom properties");

        check(monB["wcc_v"]?.GetValue<string>() == "lutx32_bluenavy"
            && mon16x10["wcc_v"]?.GetValue<string>() == "desert_4",
            "Aspect-scoped batch apply updates 16:9 peer while leaving 16:10 wallpaper completely untouched");

        // Cancellation test: pre-cancelled token throws OperationCanceledException without touching config
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        bool cancelledCleanly = false;
        try
        {
            store.ApplyBatchToConfigFileAsync(cfgPath, new WallpaperBatchRequest
            {
                Scope = WallpaperBatchTargetScope.EntireLibrary,
                ModuleMask = WallpaperConfigModuleMask.PlaybackAndAudio,
                SourceProperties = sourceValues,
                AllLibraryWallpapers = all
            }, classifier, cts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) { cancelledCleanly = true; }
        check(cancelledCleanly, "Batch apply honors CancellationToken cleanly");
    }

    // ----------------- Minimal Binary Header Writers for Zero-Decode Probing Tests -----------------

    private static void WriteMinimalPngHeader(string path, int width, int height)
    {
        byte[] data = new byte[24];
        byte[] sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        sig.CopyTo(data, 0);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8, 4), 13);
        Encoding.ASCII.GetBytes("IHDR").CopyTo(data, 12);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(16, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(20, 4), (uint)height);
        File.WriteAllBytes(path, data);
    }

    private static void WriteMinimalJpegHeader(string path, int width, int height)
    {
        // SOI (FF D8) + APP0 dummy (FF E0, len=4, 2 zero bytes) + SOF0 (FF C0, len=11, prec=8, H, W, ...)
        byte[] data = new byte[19];
        data[0] = 0xFF; data[1] = 0xD8;
        data[2] = 0xFF; data[3] = 0xE0; data[4] = 0x00; data[5] = 0x04;
        data[8] = 0xFF; data[9] = 0xC0; data[10] = 0x00; data[11] = 0x0B; data[12] = 0x08;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(13, 2), (ushort)height);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(15, 2), (ushort)width);
        data[17] = 0xFF; data[18] = 0xD9;
        File.WriteAllBytes(path, data);
    }

    private static void WriteMinimalGifHeader(string path, int width, int height)
    {
        byte[] data = new byte[10];
        Encoding.ASCII.GetBytes("GIF89a").CopyTo(data, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(8, 2), (ushort)height);
        File.WriteAllBytes(path, data);
    }

    private static void WriteMinimalBmpHeader(string path, int width, int height)
    {
        byte[] data = new byte[26];
        data[0] = (byte)'B'; data[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(18, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(22, 4), -height); // Top-down negative height
        File.WriteAllBytes(path, data);
    }

    private static void WriteMinimalWebpVp8lHeader(string path, int width, int height)
    {
        byte[] data = new byte[30];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(data, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), 22);
        Encoding.ASCII.GetBytes("WEBPVP8L").CopyTo(data, 8);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16, 4), 10);
        data[20] = 0x2F;
        uint bits = ((uint)(width - 1) & 0x3FFF) | (((uint)(height - 1) & 0x3FFF) << 14);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(21, 4), bits);
        File.WriteAllBytes(path, data);
    }

    private static void WriteMinimalMp4Header(string path, int width, int height)
    {
        // Minimal valid ISO BMFF tree: [ftyp(16)] + [moov -> [trak -> [tkhd(92)]]]
        byte[] tkhd = new byte[92];
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(0, 4), (uint)tkhd.Length);
        Encoding.ASCII.GetBytes("tkhd").CopyTo(tkhd, 4);
        tkhd[8] = 0; // version 0
        // version 0: payload starts at 8, dims at payload+76 = offset 84 (16.16 fixed point)
        BinaryPrimitives.WriteUInt16BigEndian(tkhd.AsSpan(84, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16BigEndian(tkhd.AsSpan(88, 2), (ushort)height);

        byte[] trak = new byte[8 + tkhd.Length];
        BinaryPrimitives.WriteUInt32BigEndian(trak.AsSpan(0, 4), (uint)trak.Length);
        Encoding.ASCII.GetBytes("trak").CopyTo(trak, 4);
        tkhd.CopyTo(trak, 8);

        byte[] moov = new byte[8 + trak.Length];
        BinaryPrimitives.WriteUInt32BigEndian(moov.AsSpan(0, 4), (uint)moov.Length);
        Encoding.ASCII.GetBytes("moov").CopyTo(moov, 4);
        trak.CopyTo(moov, 8);

        byte[] ftyp = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(ftyp.AsSpan(0, 4), 16);
        Encoding.ASCII.GetBytes("ftypisom").CopyTo(ftyp, 4);

        byte[] full = new byte[ftyp.Length + moov.Length];
        ftyp.CopyTo(full, 0);
        moov.CopyTo(full, ftyp.Length);
        File.WriteAllBytes(path, full);
    }
}
