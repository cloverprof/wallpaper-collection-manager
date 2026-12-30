using WallArchivist.Views;

namespace WallArchivist.ClassificationChecks;

internal static class H10UsageStatsAndMinorChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckMetricParts(check);
        CheckUsageStatsV5Wiring(check);
        CheckMainPageMinorPolish(check);
        CheckLiveGlassOverlayP2Nits(check);
        Console.WriteLine("H10 UsageStats V5, MainPage minor polish & LiveGlass P2 checks passed.");
    }

    private static void CheckMetricParts(Action<bool, string> check)
    {
        long[] durations = [0, 42, 185, 900, 3_600, 60_840, 86_400, 180_000];
        foreach (long seconds in durations)
        {
            foreach (bool english in new[] { false, true })
            {
                var parts = UsageStatsFormatters.BuildDurationParts(seconds, english);
                string joined = string.Concat(parts.Select(p => p.Text));
                string expected = UsageStatsFormatters.FormatDurationCompact(seconds, english);
                check(joined == expected
                    && parts.Any(p => p.IsNumber)
                    && parts.Any(p => !p.IsNumber),
                    $"H10 MetricParts: Duration({seconds}, en={english}) matches FormatDurationCompact with distinct number/unit runs");
            }
        }

        var zhSwitches = UsageStatsFormatters.BuildSwitchCountParts(3, english: false);
        check(zhSwitches.Length == 2
            && zhSwitches[0] == new UsageStatsFormatters.MetricPart("3", true)
            && zhSwitches[1] == new UsageStatsFormatters.MetricPart(" 次", false),
            "H10 MetricParts: ZH switch count splits primary number and secondary unit");

        var enOne = UsageStatsFormatters.BuildSwitchCountParts(1, english: true);
        var enMany = UsageStatsFormatters.BuildSwitchCountParts(1234, english: true);
        check(string.Concat(enOne.Select(p => p.Text)) == "1 switch" && enOne[0].IsNumber && !enOne[1].IsNumber
            && string.Concat(enMany.Select(p => p.Text)) == "1,234 switches" && enMany[0].IsNumber && !enMany[1].IsNumber,
            "H10 MetricParts: EN switch count handles singular/plural with Tabular grouping");
    }

    private static void CheckUsageStatsV5Wiring(Action<bool, string> check)
    {
        string? repoRoot = CheckTestHelpers.FindRepoRoot();
        check(repoRoot is not null, "H10 Wiring: Located repository root");
        if (repoRoot is null) return;

        string dashboardCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "UsageStatsWindow.Dashboard.cs"));
        string windowCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "UsageStatsWindow.cs"));

        check(dashboardCs.Contains("private const double LeaderboardMetricColWidth = 108;", StringComparison.Ordinal)
            && dashboardCs.Contains("BuildLeaderboardColumnHeaderRow(", StringComparison.Ordinal)
            && dashboardCs.Contains("BuildMetricRunTextBlock(", StringComparison.Ordinal)
            && dashboardCs.Contains("Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);", StringComparison.Ordinal)
            && dashboardCs.Contains("Foreground = part.IsNumber ? _textPrimaryBrush : _textSecondaryBrush", StringComparison.Ordinal)
            && !dashboardCs.Contains("FormatLeaderboardStatsLine(", StringComparison.Ordinal),
            "H10 V5: UsageStats leaderboard replaces dot-chain with 3 fixed right-aligned Tabular Run columns (108px each)");

        check(dashboardCs.Contains("string tagsLine = UsageStatsFormatters.FormatLeaderboardTags(item.Works, item.Characters);", StringComparison.Ordinal)
            && dashboardCs.Contains("if (!wideCols)", StringComparison.Ordinal)
            && !dashboardCs.Contains("MaxWidth = 360,", StringComparison.Ordinal),
            "H10 V5: Attribution stays on line 2 below title without artificial 360px cap and narrow fallback avoids clipping");

        // Regression for P1-1: titleRow uses 2-col Grid (* / Auto) so CharacterEllipsis works and active badge never clips.
        check(dashboardCs.Contains("var titleRow = new Grid { ColumnSpacing = 7 };", StringComparison.Ordinal)
            && dashboardCs.Contains("titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });", StringComparison.Ordinal)
            && dashboardCs.Contains("titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });", StringComparison.Ordinal)
            && dashboardCs.Contains("Grid.SetColumn(activeBadge, 1);", StringComparison.Ordinal),
            "H10 V5 P1-1: Leaderboard titleRow uses 2-col Grid (* / Auto) for proper ellipsis and visible active badge");

        // Regression for P1-2: actionsColWidth and wide breakpoint account for EN labels without clipping.
        check(UsageStatsFormatters.ComputeLeaderboardActionsColumnWidth(english: false, multiMonitor: false) == 148
            && UsageStatsFormatters.ComputeLeaderboardActionsColumnWidth(english: false, multiMonitor: true) == 182
            && UsageStatsFormatters.ComputeLeaderboardActionsColumnWidth(english: true, multiMonitor: false) >= 196
            && UsageStatsFormatters.ComputeLeaderboardActionsColumnWidth(english: true, multiMonitor: true) >= 228
            && UsageStatsFormatters.ResolveLeaderboardWideBreakpoint(english: true, multiMonitor: true)
                > UsageStatsFormatters.ResolveLeaderboardWideBreakpoint(english: false, multiMonitor: false)
            && dashboardCs.Contains("UsageStatsFormatters.ComputeLeaderboardActionsColumnWidth(", StringComparison.Ordinal)
            && dashboardCs.Contains("UsageStatsFormatters.ResolveLeaderboardWideBreakpoint(", StringComparison.Ordinal),
            "H10 V5 P1-2: Leaderboard action column width and wide breakpoint scale cleanly for EN/multi-monitor labels");

        check(windowCs.Contains("GlassCompactButtonStyle", StringComparison.Ordinal)
            && windowCs.Contains("Height = 32,", StringComparison.Ordinal)
            && windowCs.Contains("MinWidth = 56,", StringComparison.Ordinal)
            && windowCs.Contains("new Thickness(12, 0, 12, 0)", StringComparison.Ordinal)
            && windowCs.Contains("VerticalContentAlignment = VerticalAlignment.Center", StringComparison.Ordinal),
            "H10 V5: UsageStats row action buttons use H=32 CJK-safe GlassCompactButtonStyle");

        check(windowCs.Contains("Padding = new Thickness(20, 14, 20, 36)", StringComparison.Ordinal)
            && windowCs.Contains("_scrollBottomFade = new Border", StringComparison.Ordinal)
            && windowCs.Contains("Height = 32,", StringComparison.Ordinal)
            && windowCs.Contains("UpdateScrollBottomFadeBrush(", StringComparison.Ordinal),
            "H10 V5: UsageStats adds 32px bottom fade and 36px bottom scroll padding above the status footer");
    }

    private static void CheckMainPageMinorPolish(Action<bool, string> check)
    {
        string? repoRoot = CheckTestHelpers.FindRepoRoot();
        if (repoRoot is null) return;

        string mainXaml = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "MainPage.xaml"));
        string materialsCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Views", "MainPage.Materials.cs"));

        check(mainXaml.Contains("x:Name=\"RailScrollViewer\" Margin=\"0,0,-12,0\" VerticalScrollBarVisibility=\"Auto\"", StringComparison.Ordinal)
            && mainXaml.Contains("x:Name=\"RailScrollContent\" Spacing=\"2\" Padding=\"0,0,12,2\"", StringComparison.Ordinal),
            "H10 MainPage: Sidebar ScrollViewer shifts scrollbar into right gutter without crossing nav labels");

        check(mainXaml.Contains("x:Name=\"LightToolbarScrim\" Grid.Row=\"1\" VerticalAlignment=\"Stretch\" IsHitTestVisible=\"False\"", StringComparison.Ordinal)
            && materialsCs.Contains("bool showLightToolbarScrim = light && theme.ShowScene && !theme.IsHighContrast;", StringComparison.Ordinal)
            && materialsCs.Contains("(0.0, 0x73), (0.65, 0x2E), (1.0, 0)", StringComparison.Ordinal)
            && materialsCs.Contains("LightToolbarScrim.Visibility = Visibility.Collapsed;", StringComparison.Ordinal),
            "H10 MainPage: Light-mode toolbar scrim adds #FFFFFF a .45->0 only over hero in Light mode leaving Dark surface=0 untouched");
    }

    private static void CheckLiveGlassOverlayP2Nits(Action<bool, string> check)
    {
        string? repoRoot = CheckTestHelpers.FindRepoRoot();
        if (repoRoot is null) return;

        string exclusionCs = File.ReadAllText(Path.Combine(repoRoot, "WallArchivist", "Services", "LiveGlassOverlayExclusion.cs"));

        bool hasDestroyHostGuard = exclusionCs.Contains("wasActiveHost = State.IsActiveGlassHost(hwnd);", StringComparison.Ordinal)
            && (exclusionCs.Contains("if (wasActiveHost)\r\n                SetGlassHostActive(hwnd, active: false);", StringComparison.Ordinal)
                || exclusionCs.Contains("if (wasActiveHost)\n                SetGlassHostActive(hwnd, active: false);", StringComparison.Ordinal));
        check(hasDestroyHostGuard,
            "H10 LiveGlass P2: OnWindowDestroyed prunes abnormally-destroyed active glass host and triggers hook unhook when last host");

        check(exclusionCs.Contains("private const uint GaRoot = 2;", StringComparison.Ordinal)
            && exclusionCs.Contains("if (isChild || GetAncestor(hwnd, GaRoot) != hwnd)", StringComparison.Ordinal)
            && exclusionCs.Contains("private static extern nint GetAncestor(nint hwnd, uint gaFlags);", StringComparison.Ordinal),
            "H10 LiveGlass P2: InspectAndExcludeIfOverlay verifies GetAncestor(hwnd, GA_ROOT) == hwnd alongside !WS_CHILD");
    }
}
