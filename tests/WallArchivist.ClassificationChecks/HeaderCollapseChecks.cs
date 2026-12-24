using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class HeaderCollapseChecks
{
    public static void Run(Action<bool, string> check)
    {
        // 1. Thresholds & hysteresis band
        var controller = new HeaderCollapseController();
        const double delta = 220;
        const double longScrollable = 1800;

        var r1 = controller.Evaluate(0, longScrollable, delta, nowMs: 1000);
        check(!r1.IsCollapsed && !r1.Changed, "Header starts expanded at top");

        var r2 = controller.Evaluate(50, longScrollable, delta, nowMs: 1050);
        check(!r2.IsCollapsed && !r2.Changed, "Scroll below collapse threshold stays expanded");

        var r3 = controller.Evaluate(72, longScrollable, delta, nowMs: 1100);
        check(r3.IsCollapsed && r3.Changed && !r3.DeferredByLockout, "Crossing collapse threshold collapses header");

        // Post-collapse hysteresis: scrolling into the band (17..71) after lockout stays collapsed
        var r4 = controller.Evaluate(40, longScrollable - delta, delta, nowMs: 1500);
        check(r4.IsCollapsed && !r4.Changed, "Hysteresis band keeps header collapsed until near top");

        var r5 = controller.Evaluate(17, longScrollable - delta, delta, nowMs: 1600);
        check(r5.IsCollapsed && !r5.Changed, "Just above expand threshold remains collapsed");

        // Scroll back to top expands cleanly
        var r6 = controller.Evaluate(16, longScrollable - delta, delta, nowMs: 1700);
        check(!r6.IsCollapsed && r6.Changed, "Scrolling back to expand threshold expands header");

        // Expanded hysteresis: scrolling back into band (17..71) after lockout stays expanded
        var r7 = controller.Evaluate(71, longScrollable, delta, nowMs: 2100);
        check(!r7.IsCollapsed && !r7.Changed, "Hysteresis band keeps expanded header open below collapse threshold");

        // 2. Short-content anti-oscillation guarantee
        var shortCtrl = new HeaderCollapseController();
        double required = shortCtrl.RequiredScrollableHeightToCollapse(delta);
        check(required == delta + Math.Max(HeaderCollapseController.DefaultCollapseThreshold,
            HeaderCollapseController.DefaultExpandThreshold + HeaderCollapseController.DefaultMinPostCollapseScrollableMargin),
            "Required scrollable height includes header delta plus post-collapse safety margin");

        // Simulate short page whose scrollableHeight is less than required
        double shortScrollable = required - 1;
        for (int step = 0; step <= 10; step++)
        {
            double offset = shortScrollable * step / 10.0;
            var res = shortCtrl.Evaluate(offset, shortScrollable, delta, nowMs: 1000 + step * 300L);
            check(!res.IsCollapsed && !res.Changed, "Short scrollable content never collapses or oscillates");
        }

        // Simulate borderline sufficient page: collapsing shrinks scrollableHeight by delta,
        // and clamping offset to post-collapse max still must NOT bounce back to expanded.
        var borderCtrl = new HeaderCollapseController();
        var borderCollapse = borderCtrl.Evaluate(required, required, delta, nowMs: 1000);
        check(borderCollapse.IsCollapsed && borderCollapse.Changed, "Borderline sufficient page collapses at bottom");
        double postCollapseScrollable = required - delta;
        double clampedOffset = Math.Min(required, postCollapseScrollable);
        var afterShrink = borderCtrl.Evaluate(clampedOffset, postCollapseScrollable, delta, nowMs: 1500);
        check(afterShrink.IsCollapsed && !afterShrink.Changed, "Post-collapse ScrollableHeight shrink does not bounce back to expanded");

        // 3. Post-transition lockout & deferred re-check
        var lockCtrl = new HeaderCollapseController();
        var collapsedNow = lockCtrl.Evaluate(120, longScrollable, delta, nowMs: 5000);
        check(collapsedNow.IsCollapsed && collapsedNow.Changed, "Lockout test collapses cleanly");
        check(lockCtrl.LockoutRemainingMs(5100) == HeaderCollapseController.DefaultTransitionLockoutMs - 100,
            "Lockout remaining time is tracked accurately");

        // Synthetic layout bounce inside lockout window does not flip immediately, but marks deferred
        var duringLockout = lockCtrl.Evaluate(0, longScrollable - delta, delta, nowMs: 5100);
        check(duringLockout.IsCollapsed && !duringLockout.Changed && duringLockout.DeferredByLockout,
            "Transition during lockout is deferred rather than bouncing immediately");

        // Re-evaluation right after lockout catches genuine jump-to-top
        var afterLockout = lockCtrl.Evaluate(0, longScrollable - delta, delta, nowMs: 5250);
        check(!afterLockout.IsCollapsed && afterLockout.Changed && !afterLockout.DeferredByLockout,
            "Post-lockout re-evaluation cleanly expands when user jumped to top");

        // 4. Manual expand while scrolled down + relapse on further downward scroll
        var manualCtrl = new HeaderCollapseController();
        manualCtrl.Evaluate(600, longScrollable, delta, nowMs: 1000);
        check(manualCtrl.IsCollapsed, "Collapsed before manual expand");
        bool manualChanged = manualCtrl.ExpandManually(600, nowMs: 1500);
        check(manualChanged && !manualCtrl.IsCollapsed && manualCtrl.IsManuallyExpanded,
            "ExpandManually restores header in place while scrolled down");

        // Small downward scroll stays expanded
        var smallDown = manualCtrl.Evaluate(650, longScrollable, delta, nowMs: 2000);
        check(!smallDown.IsCollapsed && !smallDown.Changed, "Small scroll after manual expand keeps header open");

        // Upward scroll shifts anchor upward and stays expanded
        var scrollUp = manualCtrl.Evaluate(400, longScrollable, delta, nowMs: 2300);
        check(!scrollUp.IsCollapsed && !scrollUp.Changed, "Scrolling up after manual expand keeps header open");
        var downFromNewAnchor = manualCtrl.Evaluate(460, longScrollable, delta, nowMs: 2600);
        check(!downFromNewAnchor.IsCollapsed && !downFromNewAnchor.Changed, "Anchor tracks upward scroll before re-collapsing");

        // Resuming downward scroll past relapse delta re-collapses
        var relapse = manualCtrl.Evaluate(480, longScrollable, delta, nowMs: 2900);
        check(relapse.IsCollapsed && relapse.Changed && !manualCtrl.IsManuallyExpanded,
            "Resuming downward scroll past relapse delta re-collapses header");

        // 5. Blocked collapse (e.g. open flyout / active voice search)
        var blockedCtrl = new HeaderCollapseController();
        var blocked = blockedCtrl.Evaluate(300, longScrollable, delta, nowMs: 1000, blockCollapse: true);
        check(!blocked.IsCollapsed && !blocked.Changed, "Blocked interaction prevents collapsing");

        // 6. View-switch Reset clears collapsed, manual-expand, and lockout states immediately
        var resetCtrl = new HeaderCollapseController();
        resetCtrl.Evaluate(300, longScrollable, delta, nowMs: 1000);
        check(resetCtrl.IsCollapsed, "Collapsed before view switch");
        bool resetChanged = resetCtrl.Reset();
        check(resetChanged && !resetCtrl.IsCollapsed && !resetCtrl.IsManuallyExpanded && resetCtrl.LockoutRemainingMs(1010) == 0,
            "Reset clears collapsed state, manual pin, and lockout immediately");
        check(!resetCtrl.Reset(), "Second Reset returns false when already expanded");

        // 7. Defensive edge inputs (NaN / Infinity / negative / zero delta)
        var edgeCtrl = new HeaderCollapseController();
        var nanResult = edgeCtrl.Evaluate(double.NaN, double.PositiveInfinity, double.NaN, nowMs: 1000);
        check(!nanResult.IsCollapsed && !nanResult.Changed, "NaN and Infinity inputs are safely ignored");
        var zeroDelta = edgeCtrl.Evaluate(500, longScrollable, 0, nowMs: 1500);
        check(!zeroDelta.IsCollapsed && !zeroDelta.Changed, "Zero collapsible delta never triggers collapse");

        // Collapsing then shrinking content to zero overflow expands cleanly
        edgeCtrl.Evaluate(500, longScrollable, delta, nowMs: 2000);
        var shrunkToFit = edgeCtrl.Evaluate(50, 0, delta, nowMs: 2500);
        check(!shrunkToFit.IsCollapsed && shrunkToFit.Changed, "Zero scrollableHeight expands collapsed header");

        // 8. Lockout boundary, deferred collapse, and manual expand overriding lockout
        var boundaryCtrl = new HeaderCollapseController();
        boundaryCtrl.Evaluate(200, longScrollable, delta, nowMs: 1000);
        // User manually expands immediately during collapse lockout -> never blocked
        check(boundaryCtrl.ExpandManually(200, nowMs: 1050) && !boundaryCtrl.IsCollapsed && boundaryCtrl.IsManuallyExpanded,
            "ExpandManually overrides active collapse lockout immediately");
        // Scrolling down past relapse delta during expand lockout defers cleanly
        var deferredRelapse = boundaryCtrl.Evaluate(320, longScrollable, delta, nowMs: 1150);
        check(!deferredRelapse.IsCollapsed && !deferredRelapse.Changed && deferredRelapse.DeferredByLockout,
            "Relapse during expand lockout is marked deferred");
        // Exact lockout expiry timestamp (1050 + 220 = 1270) allows transition immediately
        check(boundaryCtrl.LockoutRemainingMs(1270) == 0, "Lockout expires cleanly at exact boundary");
        var exactExpiry = boundaryCtrl.Evaluate(320, longScrollable, delta, nowMs: 1270);
        check(exactExpiry.IsCollapsed && exactExpiry.Changed && !exactExpiry.DeferredByLockout,
            "Post-lockout evaluation at exact boundary collapses cleanly");

        // 9. Manual expand returning to top clears manual pin so next scroll down collapses at default threshold
        var returnTopCtrl = new HeaderCollapseController();
        returnTopCtrl.Evaluate(400, longScrollable, delta, nowMs: 1000);
        returnTopCtrl.ExpandManually(400, nowMs: 1300);
        var atTop = returnTopCtrl.Evaluate(10, longScrollable, delta, nowMs: 1600);
        check(!atTop.IsCollapsed && !atTop.Changed && !returnTopCtrl.IsManuallyExpanded,
            "Returning to top after manual expand clears manual pin");
        var normalCollapse = returnTopCtrl.Evaluate(72, longScrollable, delta, nowMs: 1700);
        check(normalCollapse.IsCollapsed && normalCollapse.Changed,
            "After manual pin clears at top, collapse resumes at normal threshold");

        // 10. Scroll hot-path short-circuit invariant: passing delta=0 when collapsed or below CollapseThreshold
        // must produce identical results to computing the full delta.
        var fullCtrl = new HeaderCollapseController();
        var fastCtrl = new HeaderCollapseController();
        (double Offset, double Scrollable, long Now)[] scrollTrace =
        [
            (0, longScrollable, 100),
            (40, longScrollable, 116),
            (71.5, longScrollable, 132),
            (80, longScrollable, 150),
            (250, longScrollable - delta, 200),
            (500, longScrollable - delta, 400),
            (30, longScrollable - delta, 450),
            (10, longScrollable - delta, 500),
            (60, longScrollable, 800),
            (90, longScrollable, 850)
        ];
        foreach (var (offset, scrollable, now) in scrollTrace)
        {
            var expected = fullCtrl.Evaluate(offset, scrollable, delta, now);
            double fastDelta = !fastCtrl.IsCollapsed && offset >= fastCtrl.CollapseThreshold ? delta : 0;
            var actual = fastCtrl.Evaluate(offset, scrollable, fastDelta, now);
            check(expected == actual && fullCtrl.IsCollapsed == fastCtrl.IsCollapsed,
                $"Scroll hot-path short-circuit matches full evaluation at offset={offset}, t={now}");
        }

        // 11. Constructor parameter validation (incl. NaN/Infinity)
        static bool ThrowsOutOfRange(Action action)
        {
            try { action(); return false; }
            catch (ArgumentOutOfRangeException) { return true; }
        }
        check(ThrowsOutOfRange(() => _ = new HeaderCollapseController(collapseThreshold: double.NaN)),
            "NaN collapse threshold is rejected");
        check(ThrowsOutOfRange(() => _ = new HeaderCollapseController(expandThreshold: double.PositiveInfinity)),
            "Infinite expand threshold is rejected");
        check(ThrowsOutOfRange(() => _ = new HeaderCollapseController(collapseThreshold: 16, expandThreshold: 16)),
            "Equal collapse and expand thresholds are rejected");
        check(ThrowsOutOfRange(() => _ = new HeaderCollapseController(manualExpandRelapseDelta: 0)),
            "Non-positive manual expand relapse delta is rejected");

        // 12. Collapsed sticky header surface tint & readability source guards
        string repoSrc = NativeImageStreamGuardChecks.FindProductionSourceRoot();
        string headerSrc = File.ReadAllText(Path.Combine(repoSrc, "Views", "MainPage.HeaderCollapse.cs"));
        string shellSrc = File.ReadAllText(Path.Combine(repoSrc, "Views", "MainPage.Shell.cs"));

        check(!headerSrc.Contains("SceneCollapsedDarkTopColor", StringComparison.Ordinal)
              && !headerSrc.Contains("SceneCollapsedDarkBottomColor", StringComparison.Ordinal)
              && !headerSrc.Contains("SceneCollapsedDarkGradientBrush", StringComparison.Ordinal)
              && !headerSrc.Contains("SceneCollapsedLightSurfaceColor", StringComparison.Ordinal)
              && !headerSrc.Contains("0xC0, 0x14, 0x18, 0x22", StringComparison.Ordinal)
              && !headerSrc.Contains("0x9C, 0x14, 0x18, 0x22", StringComparison.Ordinal)
              && !headerSrc.Contains("0xB8, 0xF4, 0xF6, 0xFA", StringComparison.Ordinal)
              && !headerSrc.Contains("(byte)245", StringComparison.Ordinal)
              && !headerSrc.Contains("(byte)235", StringComparison.Ordinal),
            "Collapsed header removes heavy hardcoded dark/light scrim slabs and opaque translucent overrides");

        check(!headerSrc.Contains("static readonly SolidColorBrush CollapsedTransparentSurfaceBrush", StringComparison.Ordinal)
              && headerSrc.Contains("private SolidColorBrush? _collapsedTransparentSurfaceBrush;", StringComparison.Ordinal)
              && headerSrc.Contains("_collapsedTransparentSurfaceBrush ??= new SolidColorBrush(Microsoft.UI.Colors.Transparent)", StringComparison.Ordinal)
              && headerSrc.Contains("ComputeCollapsedSceneScrimAlpha(", StringComparison.Ordinal)
              && headerSrc.Contains("CollapsedDarkExtremeSnowScrimAlpha = 0x59", StringComparison.Ordinal)
              && headerSrc.Contains("CollapsedLightExtremeDarkScrimAlpha = 0x66", StringComparison.Ordinal)
              && headerSrc.Contains("TextReadabilityMath.DarkModeBrightZoneMinLuma", StringComparison.Ordinal)
              && (headerSrc.Contains("themes.Translucent\n                ? (_collapsedTransparentSurfaceBrush", StringComparison.Ordinal)
                  || headerSrc.Contains("themes.Translucent\r\n                ? (_collapsedTransparentSurfaceBrush", StringComparison.Ordinal)),
            "Collapsed header stays transparent on normal scenes and translucent chrome via lazy instance brush, with restrained CanvasColor veil only on extreme opposite-polarity banners");

        check(headerSrc.Contains("private void SyncCollapsedSkyShade(bool collapsed)", StringComparison.Ordinal)
              && headerSrc.Contains("if (collapsed && themes.IsLightAdaptiveSurface())", StringComparison.Ordinal)
              && headerSrc.Contains("private static TextReadabilityDecision ResolveCollapsedHeaderShadowDecision(ThemeService themes)", StringComparison.Ordinal)
              && headerSrc.Contains("TightGlyphShadow: true", StringComparison.Ordinal),
            "Collapsed header disables SkyShade in Light Mode and uses tight glyph shadow policy for contrast");

        check(shellSrc.Contains("SyncCollapsedSkyShade(_headerCollapse.IsCollapsed)", StringComparison.Ordinal)
              && shellSrc.Contains("ResolveCollapsedHeaderShadowDecision(themes)", StringComparison.Ordinal)
              && shellSrc.Contains("_bannerShadowTargets ??= [LibraryHeading, LibraryCaption]", StringComparison.Ordinal)
              && shellSrc.Contains("_bannerCaptionShadowTargets ??= [LibraryCaption]", StringComparison.Ordinal)
              && shellSrc.Contains("secondaryOpacityScale: GlassSecondaryShadowScale", StringComparison.Ordinal)
              && !shellSrc.Contains("if (collapsed)\r\n        {\r\n            _bannerShadow?.Clear();", StringComparison.Ordinal)
              && !shellSrc.Contains("if (collapsed)\n        {\n            _bannerShadow?.Clear();", StringComparison.Ordinal),
            "MainPage.Shell.cs wires collapsed SkyShade sync, cached tight glyph shadow targets, and 0.8x caption shadow scale");

        check(!headerSrc.Contains(".AsRandomAccessStream(", StringComparison.Ordinal)
              && !headerSrc.Contains("new MenuFlyout(", StringComparison.Ordinal)
              && !shellSrc.Contains(".AsRandomAccessStream(", StringComparison.Ordinal)
              && !shellSrc.Contains("new MenuFlyout(", StringComparison.Ordinal),
            "Header collapse and shell files keep zero .AsRandomAccessStream( and zero bare new MenuFlyout(");

        Console.WriteLine("Header collapse checks passed.");
    }
}
