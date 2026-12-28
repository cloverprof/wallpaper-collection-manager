using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class V14NowPlayingAndCopyChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckCopyFormatting(check);
        CheckNowPlayingResolution(check);
        CheckClassificationHierarchyLocator(check);
        CheckUiGuardrailsAndHitTesting(check);
        CheckBackdropAndThemeFlipSafety(check);
        Console.WriteLine("V14 now playing & copy UX checks passed.");
    }

    private static void CheckCopyFormatting(Action<bool, string> check)
    {
        var wsWallpaper = new WallpaperInfo
        {
            Title = "鸣潮 · 弗洛洛",
            WorkshopId = "3388636604",
            ProjectJsonPath = @"D:\SteamLibrary\steamapps\workshop\content\431960\3388636604\project.json"
        };

        check(WallpaperCopyFormatter.FormatCopyText(wsWallpaper, WallpaperCopyKind.TitleAndWorkshopId, isEnglish: false)
            == "鸣潮 · 弗洛洛 (工坊号: 3388636604)",
            "V14 Copy: ZH Title + Workshop ID format");

        check(WallpaperCopyFormatter.FormatCopyText(wsWallpaper, WallpaperCopyKind.TitleAndWorkshopId, isEnglish: true)
            == "鸣潮 · 弗洛洛 (Workshop ID: 3388636604)",
            "V14 Copy: EN Title + Workshop ID format");

        check(WallpaperCopyFormatter.FormatCopyText(wsWallpaper, WallpaperCopyKind.TitleOnly, isEnglish: false)
            == "鸣潮 · 弗洛洛",
            "V14 Copy: TitleOnly returns clean title");

        check(WallpaperCopyFormatter.FormatCopyText(wsWallpaper, WallpaperCopyKind.WorkshopIdOnly, isEnglish: false)
            == "3388636604",
            "V14 Copy: WorkshopIdOnly returns numeric Workshop ID");

        var pathOnlyWorkshop = new WallpaperInfo
        {
            Title = "Path Extracted",
            WorkshopId = null,
            ProjectJsonPath = @"E:\Steam\steamapps\workshop\content\431960\987654321\project.json"
        };
        check(WallpaperCopyFormatter.ExtractNumericWorkshopId(pathOnlyWorkshop) == "987654321"
            && WallpaperCopyFormatter.FormatCopyText(pathOnlyWorkshop, WallpaperCopyKind.TitleAndWorkshopId, isEnglish: true)
                == "Path Extracted (Workshop ID: 987654321)",
            "V14 Copy: extracts Workshop ID from canonical workshop path when property is null");

        var localWallpaper = new WallpaperInfo
        {
            Title = "  My Custom Local Scene  ",
            WorkshopId = null,
            ProjectJsonPath = @"D:\MyWallpapers\custom_scene\project.json"
        };
        check(WallpaperCopyFormatter.ExtractNumericWorkshopId(localWallpaper) is null
            && WallpaperCopyFormatter.FormatCopyText(localWallpaper, WallpaperCopyKind.TitleAndWorkshopId, isEnglish: false) == "My Custom Local Scene"
            && WallpaperCopyFormatter.FormatCopyText(localWallpaper, WallpaperCopyKind.TitleAndWorkshopId, isEnglish: true) == "My Custom Local Scene"
            && WallpaperCopyFormatter.FormatCopyText(localWallpaper, WallpaperCopyKind.WorkshopIdOnly, isEnglish: false) is null,
            "V14 Copy: local non-Workshop wallpaper falls back gracefully to title-only and returns null ID");
    }

    private static void CheckNowPlayingResolution(Action<bool, string> check)
    {
        var wpSafe = new WallpaperInfo
        {
            Title = "Phrolova Rain",
            WorkshopId = "3388636604",
            PreviewPath = @"D:\Steam\steamapps\workshop\content\431960\3388636604\preview.jpg",
            ProjectJsonPath = @"D:\Steam\steamapps\workshop\content\431960\3388636604\project.json",
            ProjectRating = WallpaperContentRating.Everyone
        };
        var wpAdult = new WallpaperInfo
        {
            Title = "Mature Scene",
            WorkshopId = "1122334455",
            PreviewPath = @"D:\Steam\steamapps\workshop\content\431960\1122334455\preview.jpg",
            ProjectJsonPath = @"D:\Steam\steamapps\workshop\content\431960\1122334455\project.json",
            ProjectRating = WallpaperContentRating.Mature
        };
        var wpLocal = new WallpaperInfo
        {
            Title = "Local Artwork",
            WorkshopId = null,
            PreviewPath = @"C:\LocalWallpapers\art01\preview.png",
            ProjectJsonPath = @"C:\LocalWallpapers\art01\project.json",
            ProjectRating = WallpaperContentRating.Everyone
        };
        WallpaperInfo[] library = [wpSafe, wpAdult, wpLocal];

        // 1. Empty / WE not running
        var empty = NowPlayingStateResolver.ResolveSnapshot([], library, null, null, 0);
        check(!empty.HasActiveWallpaper && empty.ActiveItem is null && !empty.IsMultiMonitor,
            "V14 NowPlaying: empty state handled cleanly when WE not running");

        // 2. Multi-monitor signature parsing & numeric sort (Monitor0, Monitor1, Monitor10)
        string sig = "Monitor10=C:/LocalWallpapers/art01/scene.pkg\nMonitor1=E:/MovedSteam/steamapps/workshop/content/431960/1122334455/scene.pkg\nMonitor0=E:/MovedSteam/steamapps/workshop/content/431960/3388636604/scene.pkg";
        var parsed = NowPlayingStateResolver.ParseMonitorSignature(sig);
        check(parsed.Length == 3 && parsed[0].MonitorIndex == 0 && parsed[1].MonitorIndex == 1 && parsed[2].MonitorIndex == 10,
            "V14 NowPlaying: multi-monitor signature parses and sorts numerically");

        // 3. Cross-drive Workshop ID matching + SFW filter masking
        var snapMonitor1 = NowPlayingStateResolver.ResolveSnapshot(
            parsed,
            library,
            fallbackUsageKey: null,
            fallbackUsageTitle: null,
            preferredMonitorIndex: 1,
            isAllowedByRatingFilter: wp => ClassificationHierarchyLocator.IsAllowedByActiveRatingFilter(wp, WallpaperRatingFilter.Everyone, generalSceneryOnly: false));

        check(snapMonitor1.HasActiveWallpaper && snapMonitor1.IsMultiMonitor && snapMonitor1.ActiveMonitorIndex == 1
            && ReferenceEquals(snapMonitor1.ActiveItem!.Wallpaper, wpAdult)
            && snapMonitor1.ActiveItem.IsInLibrary
            && snapMonitor1.ActiveItem.IsHiddenByRatingFilter
            && snapMonitor1.ActiveItem.WorkshopId == "1122334455"
            && !snapMonitor1.Monitors[0].IsHiddenByRatingFilter
            && ReferenceEquals(snapMonitor1.Monitors[0].Wallpaper, wpSafe)
            && snapMonitor1.Monitors[2].IsLocalWallpaper
            && snapMonitor1.Monitors[2].WorkshopId is null,
            "V14 NowPlaying: multi-monitor cross-drive match, SFW filter flag, and local wallpaper flags");

        // 4. Live switch updates only target monitor or all monitors (-1)
        var afterSingleSwitch = NowPlayingStateResolver.ApplyLiveSwitch(parsed, wpLocal.ProjectJsonPath!, monitorIndex: 0);
        check(afterSingleSwitch.Length == 3
            && afterSingleSwitch[0].RawFilePath == wpLocal.ProjectJsonPath
            && afterSingleSwitch[1].RawFilePath == parsed[1].RawFilePath,
            "V14 NowPlaying: ApplyLiveSwitch on specific monitor preserves other monitors");

        var afterAllSwitch = NowPlayingStateResolver.ApplyLiveSwitch(parsed, wpSafe.ProjectJsonPath!, monitorIndex: -1);
        check(afterAllSwitch.Length == 3 && afterAllSwitch.All(e => e.RawFilePath == wpSafe.ProjectJsonPath),
            "V14 NowPlaying: ApplyLiveSwitch(-1) updates all known monitors");

        // 5. Fallback to UsageTracker active key when config.json entries are absent
        var fromUsage = NowPlayingStateResolver.ResolveSnapshot([], library, "workshop:3388636604", "Cached Title", 0);
        check(fromUsage.HasActiveWallpaper && ReferenceEquals(fromUsage.ActiveItem!.Wallpaper, wpSafe),
            "V14 NowPlaying: falls back cleanly to UsageTracker active key");

        // 6. Unknown external wallpaper not in library
        var externalEntries = NowPlayingStateResolver.ParseMonitorSignature("Monitor0=C:/External/UnknownWallpaper/video.mp4");
        var externalSnap = NowPlayingStateResolver.ResolveSnapshot(externalEntries, library, null, null, 0);
        check(externalSnap.HasActiveWallpaper && !externalSnap.ActiveItem!.IsInLibrary
            && externalSnap.ActiveItem.IsLocalWallpaper
            && externalSnap.ActiveItem.DisplayTitle == "UnknownWallpaper",
            "V14 NowPlaying: external non-library wallpaper resolves gracefully with IsInLibrary=false");
    }

    private static void CheckClassificationHierarchyLocator(Action<bool, string> check)
    {
        const string rulesJson = """
        {
          "version": 1,
          "works": [
            { "id": "waves", "name": "鸣潮", "characters": [
              { "id": "phrolova", "name": "弗洛洛" },
              { "id": "shore", "name": "守岸人" }
            ] },
            { "id": "single-char-work", "name": "单角色作品", "characters": [
              { "id": "only", "name": "唯一角色" }
            ] },
            { "id": "topic-anime", "name": "二次元综合", "aliases": ["AnimeMix"] },
            { "id": "singleton-work", "name": "独苗作品" }
          ],
          "scenery": [
            { "id": "rain", "name": "雨景", "aliases": ["Rain"] }
          ]
        }
        """;
        var rules = ClassificationRules.Parse(rulesJson);

        static WallpaperInfo MakeWp(string id, string title, WallpaperContentRating rating = WallpaperContentRating.Everyone) => new()
        {
            Title = title,
            WorkshopId = id,
            ProjectJsonPath = $@"D:\Steam\steamapps\workshop\content\431960\{id}\project.json",
            ProjectRating = rating
        };

        var w1 = MakeWp("1001", "鸣潮 弗洛洛 01 AnimeMix");
        var w2 = MakeWp("1002", "鸣潮 弗洛洛 02 AnimeMix");
        var w3 = MakeWp("1003", "鸣潮 守岸人 01");
        var w4 = MakeWp("1004", "单角色作品 唯一角色 01");
        var w5 = MakeWp("1005", "单角色作品 唯一角色 02");
        var w6 = MakeWp("1006", "独苗作品 01");
        var w7 = MakeWp("1007", "Untitled Rain 01");
        var w8 = MakeWp("1008", "Untitled Rain 02");
        var w9 = MakeWp("1009", "Untitled Plain 03", WallpaperContentRating.Mature);

        WallpaperInfo[] library = [w1, w2, w3, w4, w5, w6, w7, w8, w9];
        var inputs = library.Select(w => new ClassificationInput(
            w.ProjectJsonPath!, w.WorkshopId, w.Title!, null, "Scene", [], [], null, null, w.EffectiveArchiveRating)).ToArray();
        var index = new ClassificationIndex(inputs, rules);

        IReadOnlyList<FacetOption> GetOptions(FacetKind kind, IReadOnlyList<FacetKey> path, IReadOnlyList<WallpaperInfo> scope) =>
            index.Options(kind, scope.Select(w => w.ProjectJsonPath!), path, limit: int.MaxValue);

        bool IsInFolder(WallpaperInfo wp, FacetKind kind, IReadOnlySet<FacetKey> keys) =>
            wp.ProjectJsonPath is { } p && index.MatchesAnyOption(p, kind, keys);

        // 1. Multi-item Work + multi-item Character (and also tagged with topic-anime -> real Work wins!)
        var planW1 = ClassificationHierarchyLocator.ResolveStandardHierarchy(w1, library, GetOptions, IsInFolder, showTopicWorks: true, "壁纸库");
        check(planW1.TargetFolders.Length == 2
            && planW1.TargetFolders[0].Key == new FacetKey(FacetKind.Work, "waves")
            && planW1.TargetFolders[1].Key == new FacetKey(FacetKind.Character, "waves/phrolova")
            && planW1.DisplayPath == "鸣潮 › 弗洛洛",
            "V14 Locate: resolves Work -> Character hierarchy and prioritizes real Work over topic-*");

        // 2. Multi-item Work + singleton Character (only 1 Shorekeeper wallpaper -> lives directly in Work folder)
        var planW3 = ClassificationHierarchyLocator.ResolveStandardHierarchy(w3, library, GetOptions, IsInFolder, showTopicWorks: true, "壁纸库");
        check(planW3.TargetFolders.Length == 1
            && planW3.TargetFolders[0].Key == new FacetKey(FacetKind.Work, "waves")
            && planW3.DisplayPath == "鸣潮",
            "V14 Locate: stops at Work folder when character is a singleton");

        // 3. Flattened Character (all wallpapers in single-char-work have same character -> flattened into Work)
        var planW4 = ClassificationHierarchyLocator.ResolveStandardHierarchy(w4, library, GetOptions, IsInFolder, showTopicWorks: true, "壁纸库");
        check(planW4.TargetFolders.Length == 1
            && planW4.TargetFolders[0].Key == new FacetKey(FacetKind.Work, "single-char-work"),
            "V14 Locate: stops at Work folder when child Character folder is flattened");

        // 4. Singleton Work (count == 1 -> displayed directly at Root)
        var planW6 = ClassificationHierarchyLocator.ResolveStandardHierarchy(w6, library, GetOptions, IsInFolder, showTopicWorks: true, "壁纸库");
        check(planW6.TargetFolders.Length == 0 && planW6.IsDirectAtTarget && planW6.DisplayPath == "壁纸库",
            "V14 Locate: singleton Work resolves directly to root library");

        // 5. Unclassified + multi-item Scenery -> Unclassified -> Scenery
        var planW7 = ClassificationHierarchyLocator.ResolveStandardHierarchy(w7, library, GetOptions, IsInFolder, showTopicWorks: true, "壁纸库");
        check(planW7.TargetFolders.Length == 2
            && planW7.TargetFolders[0].Key == new FacetKey(FacetKind.Work, "")
            && planW7.TargetFolders[1].Key == new FacetKey(FacetKind.Scenery, "rain")
            && planW7.Depth1Grouping == FacetKind.Scenery,
            "V14 Locate: unclassified wallpaper with multi-item Scenery resolves to Unclassified -> Scenery");

        // 6. Unclassified without Scenery -> Unclassified folder
        var planW9 = ClassificationHierarchyLocator.ResolveStandardHierarchy(w9, library, GetOptions, IsInFolder, showTopicWorks: true, "壁纸库");
        check(planW9.TargetFolders.Length == 1
            && planW9.TargetFolders[0].Key == new FacetKey(FacetKind.Work, ""),
            "V14 Locate: unclassified wallpaper without Scenery resolves to Unclassified folder");

        // 7. Rating filter & relaxation
        check(!ClassificationHierarchyLocator.IsAllowedByActiveRatingFilter(w9, WallpaperRatingFilter.Everyone, generalSceneryOnly: false),
            "V14 Locate: Adult wallpaper blocked under Everyone/Public Mode");
        var relaxed = ClassificationHierarchyLocator.RelaxRatingFilterFor(WallpaperRatingFilter.Everyone, w9.EffectiveArchiveRating);
        check(relaxed == (WallpaperRatingFilter.Everyone | WallpaperRatingFilter.Mature)
            && ClassificationHierarchyLocator.IsAllowedByActiveRatingFilter(w9, relaxed, generalSceneryOnly: false),
            "V14 Locate: RelaxRatingFilterFor adds only the required rating flag");

        // 8. ResetGroupingsForStandardHierarchy clears stale Depth-2 custom grouping (e.g. ColorTone)
        var folderPath = new ClassificationFolderPath();
        folderPath.RestoreGroupings(new Dictionary<int, FacetKind>
        {
            [0] = FacetKind.Author,
            [1] = FacetKind.Type,
            [2] = FacetKind.ColorTone
        });
        folderPath.GoTo(0);
        folderPath.ResetGroupingsForStandardHierarchy(planW1.Depth0Grouping, planW1.Depth1Grouping);
        folderPath.RestoreFolders(planW1.TargetFolders.Select(f => new SavedGalleryFolder(f.Key, f.Name)));
        check(folderPath.Depth == 2 && folderPath.Grouping is null
            && folderPath.Groupings.TryGetValue(0, out var g0) && g0 == FacetKind.Work
            && folderPath.Groupings.TryGetValue(1, out var g1) && g1 == FacetKind.Character
            && !folderPath.Groupings.ContainsKey(2),
            "V14 Locate: ResetGroupingsForStandardHierarchy clears stale Depth-2 custom grouping so leaf wallpaper is directly visible");
    }

    private static void CheckUiGuardrailsAndHitTesting(Action<bool, string> check)
    {
        var repoRoot = CheckTestHelpers.FindRepoDirectory("WallArchivist", "Views", "MainPage.xaml");
        check(repoRoot is not null, "V14 Guardrails: locate repository root");
        if (repoRoot is null) return;

        string viewsDir = Path.Combine(repoRoot.FullName, "WallArchivist", "Views");

        // 1. WallpaperItem.xaml MUST NOT enable IsTextSelectionEnabled (preserves card click/double-click/drag hit-testing)
        string cardXaml = File.ReadAllText(Path.Combine(viewsDir, "WallpaperItem.xaml"));
        check(!cardXaml.Contains("IsTextSelectionEnabled", StringComparison.Ordinal),
            "V14 Guardrails: WallpaperItem.xaml keeps card hit-testing intact (no IsTextSelectionEnabled)");

        // 2. MainPage.NowPlaying.cs: zero polling loops, proper cleanup, owned brushes, dark liveGlass parity
        string nowPlayingCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.NowPlaying.cs"));
        check(nowPlayingCs.Contains("WallpaperSwitchedOnMonitor +=", StringComparison.Ordinal)
            && nowPlayingCs.Contains("WallpaperSwitchedOnMonitor -=", StringComparison.Ordinal)
            && nowPlayingCs.Contains("NotifyNowPlayingDesktopSignature", StringComparison.Ordinal)
            && nowPlayingCs.Contains("StopNowPlayingCopyTimer()", StringComparison.Ordinal)
            && nowPlayingCs.Contains("StopLocateHighlightTimer", StringComparison.Ordinal)
            && nowPlayingCs.Contains("ResetGroupingsForStandardHierarchy", StringComparison.Ordinal)
            && nowPlayingCs.Contains("if (ViewModel.GeneralSceneryOnly)", StringComparison.Ordinal)
            && nowPlayingCs.Contains("_nowPlayingLocatePlanCache", StringComparison.Ordinal)
            && nowPlayingCs.Contains("theme.Glass.Attached", StringComparison.Ordinal)
            && !nowPlayingCs.Contains("Color.FromArgb(23", StringComparison.Ordinal)
            && !nowPlayingCs.Contains("new System.Threading.Timer", StringComparison.Ordinal),
            "V14 Guardrails: NowPlaying reuses live signals without polling timers, resets Depth-2 grouping & GeneralSceneryOnly cleanly, memoizes locate plan, and respects dark liveGlass");

        // 3. Key display/detail views enable IsTextSelectionEnabled
        string mainXaml = File.ReadAllText(Path.Combine(viewsDir, "MainPage.xaml"));
        string quickLookCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.QuickLook.cs"));
        string workshopDetailCs = File.ReadAllText(Path.Combine(viewsDir, "WorkshopBrowserWindow.Detail.cs"));
        string bilibiliWsCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.Workspace.cs"));
        string usageDashCs = File.ReadAllText(Path.Combine(viewsDir, "UsageStatsWindow.Dashboard.cs"));

        string mainShellCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.Shell.cs"));
        int paneIdx = mainXaml.IndexOf("<SplitView.Pane>", StringComparison.Ordinal);
        int paneEndIdx = mainXaml.IndexOf("</SplitView.Pane>", StringComparison.Ordinal);
        int nowPlayingIdx = mainXaml.IndexOf("x:Name=\"NowPlayingBar\"", StringComparison.Ordinal);

        check(paneIdx >= 0 && paneEndIdx > paneIdx && nowPlayingIdx > paneIdx && nowPlayingIdx < paneEndIdx
            && !mainXaml.Contains("x:Name=\"NowPlayingBar\" Grid.Row=\"3\"", StringComparison.Ordinal)
            && mainShellCs.Contains("ReferenceEquals(node, NowPlayingBar)", StringComparison.Ordinal)
            && nowPlayingCs.Contains("FlyoutPlacementMode.RightEdgeAlignedBottom", StringComparison.Ordinal)
            && nowPlayingCs.Contains("NowPlayingTitleText", StringComparison.Ordinal)
            && nowPlayingCs.Contains("IsTextSelectionEnabled = true", StringComparison.Ordinal)
            && mainXaml.Contains("IsTextSelectionEnabled=\"True\"", StringComparison.Ordinal)
            && quickLookCs.Contains("IsTextSelectionEnabled = true", StringComparison.Ordinal)
            && quickLookCs.Contains("CopyFromQuickLook", StringComparison.Ordinal)
            && workshopDetailCs.Contains("IsTextSelectionEnabled = true", StringComparison.Ordinal)
            && bilibiliWsCs.Contains("IsTextSelectionEnabled = true", StringComparison.Ordinal)
            && usageDashCs.Contains("IsTextSelectionEnabled = true", StringComparison.Ordinal),
            "V14 Guardrails: NowPlaying card lives in Left Sidebar pane (excluded from rail ink overrides, right-aligned flyout) and text selection/copy actions are wired across views");
    }

    private static void CheckBackdropAndThemeFlipSafety(Action<bool, string> check)
    {
        var repoRoot = CheckTestHelpers.FindRepoDirectory("WallArchivist", "Services", "DesktopGlass.cs");
        check(repoRoot is not null, "V14 BackdropSafety: locate repository root");
        if (repoRoot is null) return;

        string servicesDir = Path.Combine(repoRoot.FullName, "WallArchivist", "Services");
        string viewsDir = Path.Combine(repoRoot.FullName, "WallArchivist", "Views");

        // 1. GlassUnderlay overrides OnDefaultSystemBackdropConfigurationChanged as a safe no-op (never calling base)
        //    to prevent WinAppSDK 1.8 E_INVALIDARG ("target") crashes on live Dark <-> Light theme flips.
        string desktopGlassCs = File.ReadAllText(Path.Combine(servicesDir, "DesktopGlass.cs"));
        int underlayStart = desktopGlassCs.IndexOf("internal sealed class GlassUnderlay : SystemBackdrop", StringComparison.Ordinal);
        int underlayEnd = desktopGlassCs.IndexOf("internal sealed class DesktopGlass", StringComparison.Ordinal);
        string underlayBody = underlayStart >= 0 && underlayEnd > underlayStart ? desktopGlassCs[underlayStart..underlayEnd] : "";
        check(underlayBody.Contains("protected override void OnDefaultSystemBackdropConfigurationChanged(", StringComparison.Ordinal)
            && !underlayBody.Contains("base.OnDefaultSystemBackdropConfigurationChanged(", StringComparison.Ordinal)
            && underlayBody.Contains("if (target is null || root is null) return;", StringComparison.Ordinal)
            && underlayBody.Contains("ArgumentException or COMException", StringComparison.Ordinal),
            "V14 BackdropSafety: GlassUnderlay safely overrides OnDefaultSystemBackdropConfigurationChanged without calling base and guards null/ArgumentException");

        // 2. FrostedBackdrop tracks connected target and guards ArgumentException/COMException on configuration changes & disconnect.
        string frostedCs = File.ReadAllText(Path.Combine(servicesDir, "FrostedBackdrop.cs"));
        check(frostedCs.Contains("_connectedTarget", StringComparison.Ordinal)
            && frostedCs.Contains("!ReferenceEquals(target, _connectedTarget)", StringComparison.Ordinal)
            && frostedCs.Contains("catch (Exception ex) when (ex is ArgumentException or COMException or InvalidOperationException or ObjectDisposedException)", StringComparison.Ordinal),
            "V14 BackdropSafety: FrostedBackdrop verifies connected target identity and guards ArgumentException/COMException");

        // 3. Settings flyout checks IsOpen before RefreshTheme, and UiFlyouts guards UpdateLiveFlyoutPresenter.
        string settingsCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.Settings.cs"));
        string flyoutsCs = File.ReadAllText(Path.Combine(servicesDir, "UiFlyouts.cs"));
        check(settingsCs.Contains("if (flyout.IsOpen)", StringComparison.Ordinal)
            && flyoutsCs.Contains("catch (Exception ex) when (ex is ArgumentException or COMException or InvalidOperationException or ObjectDisposedException)", StringComparison.Ordinal),
            "V14 BackdropSafety: Settings flyout & UiFlyouts guard live theme refresh on open/closing flyout presenters");

        // 4. ThemeService.Brush checks ThemeDictionaries BEFORE top-level TryGetValue so Light ContentDialogBackground resolves correctly (P2-1).
        string themeServiceCs = File.ReadAllText(Path.Combine(servicesDir, "ThemeService.cs"));
        int brushIdx = themeServiceCs.IndexOf("internal static SolidColorBrush Brush(string key)", StringComparison.Ordinal);
        int themeDictIdx = themeServiceCs.IndexOf("resources.ThemeDictionaries.TryGetValue(themeKey", brushIdx, StringComparison.Ordinal);
        int directIdx = themeServiceCs.IndexOf("resources.TryGetValue(key, out var direct)", brushIdx, StringComparison.Ordinal);
        check(brushIdx >= 0 && themeDictIdx > brushIdx && directIdx > themeDictIdx,
            "V14 Polish: ThemeService.Brush checks active ThemeDictionaries before top-level TryGetValue (fixes Light AppearanceEditor scroll fade polarity)");

        // 5. P2-2 & P2-3 guards: uniform window-material Saturation scrubber + clean quotes in BilibiliHarvest empty state.
        string materialsCs = File.ReadAllText(Path.Combine(viewsDir, "MainPage.Materials.cs"));
        string biliXamlCs = File.ReadAllText(Path.Combine(viewsDir, "BilibiliHarvestWindow.xaml.cs"));
        check(!materialsCs.Contains("StudioRamp.Saturation", StringComparison.Ordinal)
            && !biliXamlCs.Contains("「JSON 导入」", StringComparison.Ordinal),
            "V14 Polish: Window-material Saturation slider uses uniform fill ramp and BilibiliHarvest empty state uses standard quotes");
    }
}
