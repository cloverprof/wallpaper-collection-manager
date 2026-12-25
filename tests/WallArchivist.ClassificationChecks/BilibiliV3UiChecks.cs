using System.IO;
using System.Text.Json;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class BilibiliV3UiChecks
{
    public static void Run(Action<bool, string> check)
    {
        RunWheelMathChecks(check);
        RunFullWidthAndGridChecks(check);
        RunStaticRedlineAndArchitectureChecks(check);
        RunLocalizationChecks(check);
    }

    private static void RunWheelMathChecks(Action<bool, string> check)
    {
        var center = BilibiliComparisonLayout.ComputeV3WheelTransform(5.0, 5, 60.0);
        check(Math.Abs(center.TranslateX) < 0.001
            && Math.Abs(center.TranslateY) < 0.001
            && Math.Abs(center.Scale - 1.0) < 0.001
            && Math.Abs(center.Opacity - 1.0) < 0.001,
            "V3 wheel center slot sits at dx=0, dy=0, scale=1.0, opacity=1.0");

        var d1 = BilibiliComparisonLayout.ComputeV3WheelTransform(5.0, 6, 60.0);
        var d2 = BilibiliComparisonLayout.ComputeV3WheelTransform(5.0, 7, 60.0);
        var d3 = BilibiliComparisonLayout.ComputeV3WheelTransform(5.0, 8, 60.0);
        var d4 = BilibiliComparisonLayout.ComputeV3WheelTransform(5.0, 9, 60.0);

        check(d1.TranslateX < 0 && d2.TranslateX < d1.TranslateX && d3.TranslateX < d2.TranslateX
            && Math.Abs(d3.TranslateX - (-18.0)) < 0.01
            && d1.Scale < 1.0 && d2.Scale < d1.Scale && d3.Scale < d2.Scale
            && Math.Abs(d3.Scale - 0.92) < 0.01
            && d1.Opacity < 1.0 && d2.Opacity < d1.Opacity && d3.Opacity < d2.Opacity
            && Math.Abs(d3.Opacity - 0.72) < 0.01
            && d4.Opacity == 0.0,
            "V3 wheel curve arcs smoothly to dx=-18, scale=0.92, opacity=0.72 at ±3 and fades buffer slot ±4 to opacity 0");

        var neg1 = BilibiliComparisonLayout.ComputeV3WheelTransform(5.0, 4, 60.0);
        check(Math.Abs(neg1.TranslateX - d1.TranslateX) < 0.001
            && Math.Abs(neg1.TranslateY + d1.TranslateY) < 0.001
            && Math.Abs(neg1.Scale - d1.Scale) < 0.001
            && Math.Abs(neg1.Opacity - d1.Opacity) < 0.001,
            "V3 wheel transform is symmetric around center with mirrored TranslateY");

        check(BilibiliComparisonLayout.V3WheelPoolSlotCount == 9
            && BilibiliComparisonLayout.V3WheelVisibleSlotCount == 7,
            "V3 wheel reserves exactly 9 pooled slots (7 visible + 2 buffer)");
    }

    private static void RunFullWidthAndGridChecks(Action<bool, string> check)
    {
        var m1280 = BilibiliComparisonLayout.ComputeV3WindowMetrics(1280, 800);
        var m1600 = BilibiliComparisonLayout.ComputeV3WindowMetrics(1600, 900);
        var m1920 = BilibiliComparisonLayout.ComputeV3WindowMetrics(1920, 1080);
        var m2560 = BilibiliComparisonLayout.ComputeV3WindowMetrics(2560, 1440);
        var m3840 = BilibiliComparisonLayout.ComputeV3WindowMetrics(3840, 2160);

        check(m1280.RailWidth == 320 && Math.Abs(m1280.WorkspaceWidth - 912) < 0.1
            && Math.Abs(m1600.RailWidth - 368) < 0.1 && Math.Abs(m1600.WorkspaceWidth - 1184) < 0.1
            && m1920.RailWidth >= 440 && m1920.WorkspaceWidth >= 1425
            && m2560.RailWidth == 480 && m2560.WorkspaceWidth > 2000
            && m3840.RailWidth == 480 && m3840.WorkspaceWidth > 3300,
            "V3 layout scales rail within [320,480] and fills 100% of remaining width with zero 1552/1680 cap");

        var g6Large = BilibiliComparisonLayout.ComputeV3GridPlan(1136, 6);
        var g10Default = BilibiliComparisonLayout.ComputeV3GridPlan(1136, 10);
        var g10ManualCompact = BilibiliComparisonLayout.ComputeV3GridPlan(1136, 10, userPrefersCompact: true);
        check(!g6Large.IsCompact && g6Large.Columns == 3 && g6Large.Rows == 2
            && !g10Default.IsCompact && g10Default.Columns == 3 && g10Default.RequiresVerticalScroll
            && g10ManualCompact.IsCompact && g10ManualCompact.Columns == 5 && g10ManualCompact.Rows == 2,
            "V3 grid stays Large 1:1 by default (never auto-compacts 10 cards) and honors manual Compact toggle");
    }

    private static void RunStaticRedlineAndArchitectureChecks(Action<bool, string> check)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WallArchivist", "Views", "BilibiliHarvestWindow.xaml")))
            dir = dir.Parent;
        check(dir is not null, "Locate repo root for V3 static UI checks");
        if (dir is null) return;

        string viewsDir = Path.Combine(dir.FullName, "WallArchivist", "Views");
        check(!File.Exists(Path.Combine(viewsDir, "BilibiliHarvestWindow.Paging.cs"))
            && !File.Exists(Path.Combine(viewsDir, "BilibiliHarvestWindow.Cards.cs"))
            && !File.Exists(Path.Combine(viewsDir, "BilibiliHarvestWindow.Comparison.cs")),
            "Legacy Paging.cs, Cards.cs, and Comparison.cs are cleanly retired");

        var files = Directory.EnumerateFiles(viewsDir, "BilibiliHarvestWindow*").OrderBy(f => f).ToArray();
        check(files.Length >= 15, $"V3 window splits cleanly across focused partial files (count={files.Length})");

        foreach (string file in files)
        {
            string name = Path.GetFileName(file);
            string text = File.ReadAllText(file);
            int lineCount = File.ReadAllLines(file).Length;
            check(lineCount < 1000, $"V3 file stays strictly under 1,000 lines: {name} ({lineCount} lines)");
            check(!text.Contains(".AsRandomAccessStream(", StringComparison.Ordinal),
                $"Zero .AsRandomAccessStream( in {name}");
            check(!text.Contains("new MenuFlyout(", StringComparison.Ordinal),
                $"Zero bare new MenuFlyout( in {name}");
            check(!text.Contains("CreateSourceOnlyRow", StringComparison.Ordinal),
                $"Zero legacy CreateSourceOnlyRow in {name}");
            check(!text.Contains("144, 81", StringComparison.Ordinal),
                $"Zero legacy 144x81 thumbnail in {name}");
            check(!text.Contains("UiText.Get(\"暂无封面\")", StringComparison.Ordinal),
                $"Zero '暂无封面' placeholder flash in {name}");
        }

        string themeSrc = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Theme.cs"));
        string winSrc = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.xaml.cs"));
        check(themeSrc.Contains("WindowMaterialHelper.Sync(", StringComparison.Ordinal)
            && themeSrc.Contains("WindowMaterialHelper.ApplyTitleBarColors(", StringComparison.Ordinal)
            && winSrc.Contains("WindowMaterialHelper.Detach(", StringComparison.Ordinal)
            && winSrc.Contains("Closed += Window_Closed;", StringComparison.Ordinal),
            "V3 window retains WindowMaterialHelper Sync/Detach/ApplyTitleBarColors lifecycle");

        string mainBiliSrc = File.ReadAllText(Path.Combine(viewsDir, "MainPage.BilibiliHarvest.cs"));
        check(!winSrc.Contains("SetWindowLongPtr", StringComparison.Ordinal)
            && winSrc.Contains("SHGetPropertyStoreForWindow", StringComparison.Ordinal)
            && winSrc.Contains("\"WallArchivist.BilibiliHarvest\"", StringComparison.Ordinal)
            && winSrc.Contains("AppWindow.IsShownInSwitchers = true;", StringComparison.Ordinal)
            && winSrc.Contains("presenter.Maximize();", StringComparison.Ordinal)
            && mainBiliSrc.Contains("_autoMinimizedMainForBilibili", StringComparison.Ordinal)
            && mainBiliSrc.Contains("mainPresenter.Minimize();", StringComparison.Ordinal)
            && mainBiliSrc.Contains("mainPresenter.Restore();", StringComparison.Ordinal),
            "V3 window runs as an independent maximized taskbar window and auto-minimizes/restores MainWindow");

        string cacheSrc = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.ImageCache.cs"));
        check(cacheSrc.Contains("96L * 1024 * 1024", StringComparison.Ordinal)
            && cacheSrc.Contains("24L * 1024 * 1024", StringComparison.Ordinal)
            && cacheSrc.Contains("_singleFlightDecodes", StringComparison.Ordinal),
            "V3 ImageCache enforces 96 MiB / 24 MiB LowMemory budgets and single-flight decoding");

        string restoreSrc = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Restore.cs"));
        check(restoreSrc.Contains("ShowRescorePromptBanner", StringComparison.Ordinal)
            && restoreSrc.Contains("VisualCalibrationRevision", StringComparison.Ordinal)
            && restoreSrc.Contains("RescoreCoversAsync(progress, ct, onlyOutdated)", StringComparison.Ordinal),
            "V3 Restore.cs shows explicit one-time rescore banner without auto-fetching and stamps calibration revision");

        string drawerSrc = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.SpaceDrawer.cs"));
        string inspSrc = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Inspector.cs"));
        string compUiSrc = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Compilation.cs"));
        string execSrc = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.ExecutionBar.cs"));
        string gridSrc = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.CandidateGrid.cs"));
        string wsSrc = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Workspace.cs"));
        string xamlSrc = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.xaml"));
        string wheelSrc = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Wheel.cs"));
        string bindSrc = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.ImageBinding.cs"));
        string filterSrc = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.FilterBar.cs"));
        check(drawerSrc.Contains("GetExecutionSummary()", StringComparison.Ordinal)
            && drawerSrc.Contains("ItemsLargestFirst", StringComparison.Ordinal)
            && drawerSrc.Contains("TriggerCardHighlightPulse", StringComparison.Ordinal)
            && drawerSrc.Contains("RemovePendingSubscriptionAcrossSources", StringComparison.Ordinal)
            && drawerSrc.Contains("_drawerLastUndoOperationId", StringComparison.Ordinal)
            && drawerSrc.Contains("CloseInspector();", StringComparison.Ordinal)
            && inspSrc.Contains("LeftRailBorder.Visibility = Visibility.Collapsed", StringComparison.Ordinal)
            && inspSrc.Contains("WorkspaceBorder.Visibility = Visibility.Collapsed", StringComparison.Ordinal)
            && compUiSrc.Contains("var liveEntry = entry;", StringComparison.Ordinal)
            && compUiSrc.Contains("flyout.Closed += (_, _) =>", StringComparison.Ordinal)
            && drawerSrc.Contains("GetPendingRemovals()", StringComparison.Ordinal)
            && drawerSrc.Contains("订阅失败的视频会保留在原列表", StringComparison.Ordinal)
            && !drawerSrc.Contains("订阅失败的视频会保留在稍后再看", StringComparison.Ordinal)
            && !execSrc.Contains("订阅失败的视频会保留在稍后再看", StringComparison.Ordinal),
            "V3 SpaceDrawer/Inspector/Compilation/ExecutionBar satisfy anti-bleed, mutual exclusion, live-entry, deferred-rebind, compound undo, and source-agnostic copy contracts");

        // Round 1 P0/P1/P2 regressions: zero _wsSearchHost reparenting, collapsed cover/toolbar for IgnoredNonWallpaper,
        // wheel ShowErrorOverlay=false, zero Task.Delay(12) polling, reused RectangleGeometry, clean teardown, and V3 copy.
        check(xamlSrc.Contains("x:Name=\"WorkspaceSearchHost\"", StringComparison.Ordinal)
            && !gridSrc.Contains("_wsSearchHost", StringComparison.Ordinal)
            && !compUiSrc.Contains("_wsSearchHost", StringComparison.Ordinal)
            && !gridSrc.Contains("prev.Children.Remove(", StringComparison.Ordinal)
            && !compUiSrc.Contains("prev.Children.Remove(", StringComparison.Ordinal)
            && wsSrc.Contains("WorkspaceToolbarHost.Visibility = isIgnored ? Visibility.Collapsed : Visibility.Visible;", StringComparison.Ordinal)
            && wheelSrc.Contains("slot.CoverFrame.Visibility = Visibility.Collapsed;", StringComparison.Ordinal)
            && wheelSrc.Contains("showErrorOverlay: false", StringComparison.Ordinal)
            && wheelSrc.Contains("_wheelClipGeometry.Rect =", StringComparison.Ordinal)
            && bindSrc.Contains("public bool ShowErrorOverlay", StringComparison.Ordinal)
            && !cacheSrc.Contains("Task.Delay(12)", StringComparison.Ordinal)
            && cacheSrc.Contains("_decodeGate.Dispose()", StringComparison.Ordinal)
            && cacheSrc.Contains("_steamDiskCache?.Dispose()", StringComparison.Ordinal)
            && winSrc.Contains("DisposePulseTimer();", StringComparison.Ordinal)
            && winSrc.Contains("ClearDrawerThumbs();", StringComparison.Ordinal)
            && winSrc.Contains("_wsSourceCover?.ClearAll();", StringComparison.Ordinal)
            && filterSrc.Contains("可订阅与需要确认共用规则", StringComparison.Ordinal)
            && filterSrc.Contains("total == 0 ? UiText.Get(\"全选\")", StringComparison.Ordinal),
            "Round 1 regressions fixed: zero _wsSearchHost reparenting, IgnoredNonWallpaper folds cover/toolbar, wheel suppresses error overlay, zero decode polling, full teardown, and V3 copy");

        check(!System.Text.RegularExpressions.Regex.IsMatch(wheelSrc, @"\bWidth\s*=\s*(?:24|28)\b")
            && !System.Text.RegularExpressions.Regex.IsMatch(wheelSrc, @"\bStateGlyph\.Width\s*=")
            && !System.Text.RegularExpressions.Regex.IsMatch(wheelSrc, @"var\s+stateHost\s*=\s*new\s+Grid\s*\{[^}]*\bWidth\s*=")
            && wheelSrc.Contains("MinWidth = 28", StringComparison.Ordinal)
            && wheelSrc.Contains("TextWrapping = TextWrapping.NoWrap", StringComparison.Ordinal),
            "V3 Wheel stateHost/stateGlyph auto-size without hardcoded narrow Width so compilation counts like '✓ 1/8' never clip");
    }

    private static void RunLocalizationChecks(Action<bool, string> check)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WallArchivist", "Assets", "UiText.json")))
            dir = dir.Parent;
        if (dir is null) return;

        string jsonPath = Path.Combine(dir.FullName, "WallArchivist", "Assets", "UiText.json");
        byte[] bytes = File.ReadAllBytes(jsonPath);
        bool noBom = !(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        bool pureCrlf = true;
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] == (byte)'\n' && (i == 0 || bytes[i - 1] != (byte)'\r'))
            {
                pureCrlf = false;
                break;
            }
        }
        check(noBom && pureCrlf, $"UiText.json preserves UTF-8 no-BOM and pure CRLF (noBom={noBom}, pureCrlf={pureCrlf})");

        using var doc = JsonDocument.Parse(bytes);
        var en = doc.RootElement.GetProperty("English");
        string[] requiredKeys =
        [
            "可订阅", "已在库中", "需要确认", "仅网盘链接", "壁纸合集", "没找到壁纸", "其他视频", "操作记录",
            "全选本组", "全不选", "批量查找", "搜索本组视频", "推荐顺序", "查找更多", "大图", "紧凑",
            "对比封面", "按空格放大对比", "按空格返回", "查看并执行", "待订阅的壁纸", "按体积从大到小",
            "定位", "取消这项订阅计划", "上次使用了旧版封面识别", "用新版算法重算封面",
            "跳过并保留视频", "订阅成功后从稍后再看移出", "所选壁纸全部订阅成功后移出",
            "找其他版本", "选择版本", "没找到其他版本",
            "对比封面 [Space]", "可订阅与需要确认共用规则", "订阅失败的视频会保留在原列表"
        ];
        var missing = requiredKeys.Where(k => !en.TryGetProperty(k, out var val) || string.IsNullOrWhiteSpace(val.GetString())).ToArray();
        check(missing.Length == 0, $"UiText.json contains all V3 Section 08 EN/ZH pairs (missing: {string.Join(", ", missing)})");
    }
}
