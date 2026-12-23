namespace WallArchivist.Services;

/// <summary>
/// Immutable snapshot of all properties applied to a DesktopAcrylicController.
/// Comparing against the last applied snapshot eliminates redundant WinRT COM mutations
/// that otherwise trigger DWM acrylic surface re-composition flashes.
/// </summary>
internal readonly record struct BackdropPaintState(
    ArgbColor FallbackColor,
    ArgbColor TintColor,
    float TintOpacity,
    float LuminosityOpacity)
{
    internal static readonly ArgbColor White = new(255, 255, 255, 255);
    internal static readonly ArgbColor Black = new(255, 0, 0, 0);

    internal static BackdropPaintState Compute(
        WindowFinish finish,
        int frostPercent,
        int tintPercent,
        ArgbColor baseColor,
        bool light)
    {
        float frost = Math.Clamp(frostPercent, 0, 100) / 100f;
        float tint = Math.Clamp(tintPercent, 0, 100) / 100f;
        bool clear = finish == WindowFinish.Blur;
        bool glass = finish == WindowFinish.Glass;
        var tintColor = clear ? (light ? White : Black) : baseColor;
        // Windows chooses the actual kernel. Adjust the wash and luminosity of the frosting.
        float tintOpacity = clear ? tint * .18f : glass ? tint * .46f : .19f + tint * .67f;
        float luminosityOpacity = clear ? .04f + frost * .48f : glass ? .08f + frost * .72f : .31f + frost * .65f;
        return new BackdropPaintState(baseColor, tintColor, tintOpacity, luminosityOpacity);
    }
}

/// <summary>
/// Monotonic, readability-guarded optical parameters derived from the user's main-window
/// AppearanceSettings for text-heavy secondary windows. Preserves slider binding while
/// preventing extreme refraction waves, neon saturation, or zero-dimming washouts behind text.
/// </summary>
internal readonly record struct SecondaryGlassLook(
    int Frost,
    int Tint,
    int Refraction,
    int Saturation)
{
    internal static SecondaryGlassLook Compute(int frost, int tint, int refraction, int saturation, bool isLight)
    {
        int clampedFrost = Math.Clamp(frost, 0, 100);
        int clampedTint = Math.Clamp(tint, 0, 100);
        int clampedRefraction = Math.Clamp(refraction, 0, 100);
        int clampedSaturation = Math.Clamp(saturation, 0, 100);

        int safeFrost = Math.Clamp(36 + (int)Math.Round(clampedFrost * 0.64), 36, 100);
        int safeTint = isLight
            ? Math.Clamp(38 + (int)Math.Round(clampedTint * 0.62), 38, 100)
            : Math.Clamp(28 + (int)Math.Round(clampedTint * 0.72), 28, 100);
        int safeRefraction = (int)Math.Round(clampedRefraction * 0.45);
        int safeSaturation = (int)Math.Round(clampedSaturation * 0.60);

        return new SecondaryGlassLook(safeFrost, safeTint, safeRefraction, safeSaturation);
    }

    internal static SecondaryGlassLook Compute(AppearanceSettings settings, bool isLight) =>
        Compute(settings.Frost, settings.Tint, settings.Refraction, settings.Saturation, isLight);
}

/// <summary>
/// Captures every appearance input that affects a secondary window's DWM backdrop,
/// live DComp glass attachment state, and root glaze.
/// </summary>
internal readonly record struct WindowMaterialSignature(
    bool IsLight,
    WindowFinish Finish,
    bool Translucent,
    ArgbColor CanvasColor,
    int Surface,
    int Frost,
    int Tint,
    bool LiveGlassAttached = false,
    double? BackdropLuma = null,
    int Refraction = 69,
    int Saturation = 62)
{
    private static double GentleCurve(double t) => 0.55 * t + 0.45 * t * t;

    private static int LerpInt(int from, int to, double t) =>
        Math.Clamp((int)Math.Round(from + (to - from) * Math.Clamp(t, 0d, 1d)), 0, 255);

    internal ArgbColor ComputeRootBackgroundColor(WindowFinish effectiveFinish) =>
        ComputeRootBackgroundColor(effectiveFinish, LiveGlassAttached);

    internal ArgbColor ComputeRootBackgroundColor(WindowFinish effectiveFinish, bool liveGlassAttached)
    {
        bool effectiveTranslucent = effectiveFinish != WindowFinish.Solid && Translucent;
        if (!effectiveTranslucent)
            return CanvasColor;

        double s = Math.Clamp(Surface, 0, 100) / 100d;
        double curved = GentleCurve(s);
        int opacity;
        if (liveGlassAttached)
        {
            if (IsLight)
            {
                int lightFloor = BackdropLuma is { } ll && double.IsFinite(ll)
                    ? LerpInt(168, 138, (Math.Clamp(ll, 0d, 1d) - 0.30) / 0.40)
                    : 148;
                opacity = LerpInt(lightFloor, 244, curved);
            }
            else
            {
                // Keep a readable dark glaze floor even when the user sets MainWindow Surface=0,
                // scaling higher when sampled wallpaper behind the app is bright.
                int darkFloor = BackdropLuma is { } dl && double.IsFinite(dl)
                    ? LerpInt(96, 138, (Math.Clamp(dl, 0d, 1d) - 0.30) / 0.40)
                    : 112;
                opacity = LerpInt(darkFloor, 240, curved);
            }
        }
        else
        {
            int body = effectiveFinish switch
            {
                WindowFinish.Blur => 75,
                WindowFinish.Glass => 58,
                _ => 92
            };
            opacity = body + (int)((248 - body) * s);
            if (IsLight)
                opacity = Math.Max(134, opacity);
        }
        return new ArgbColor((byte)Math.Clamp(opacity, 0, 255), CanvasColor.R, CanvasColor.G, CanvasColor.B);
    }
}

/// <summary>
/// Unified translucent surface palette for all standalone secondary windows
/// (BilibiliHarvestWindow, RandomPickDeckWindow, ThemeCropperDialog, UsageStatsWindow,
/// WallpaperConfigWindow, WallpaperHdExportWindow, and future WorkshopBrowserWindow).
/// Responds to Surface, Frost, Light/Dark mode, and Solid/Low-Memory fallback.
/// </summary>
internal readonly record struct SecondaryGlassSurfacePalette(
    bool IsTranslucent,
    bool IsLight,
    ArgbColor Panel,
    ArgbColor PanelSubtle,
    ArgbColor Card,
    ArgbColor CardHover,
    ArgbColor SpecStrip,
    ArgbColor CoverFallback,
    ArgbColor BadgeOverlay,
    ArgbColor TextPrimary,
    ArgbColor TextSecondary,
    ArgbColor BorderHairline,
    ArgbColor TabActiveBackground,
    ArgbColor PillBackground,
    ArgbColor PillBorder)
{
    private static byte LerpByte(int from, int to, double t) =>
        (byte)Math.Clamp((int)Math.Round(from + (to - from) * Math.Clamp(t, 0d, 1d)), 0, 255);

    internal static SecondaryGlassSurfacePalette Compute(SecondaryThemeSignature signature)
    {
        var mat = signature.Material;
        bool translucent = mat.Translucent && mat.Finish != WindowFinish.Solid;
        if (!translucent)
        {
            var sideOpaque = new ArgbColor(255, signature.SideColor.R, signature.SideColor.G, signature.SideColor.B);
            var surfaceOpaque = new ArgbColor(255, signature.SurfaceColor.R, signature.SurfaceColor.G, signature.SurfaceColor.B);
            var canvasOpaque = new ArgbColor(255, mat.CanvasColor.R, mat.CanvasColor.G, mat.CanvasColor.B);
            return new SecondaryGlassSurfacePalette(
                IsTranslucent: false,
                IsLight: mat.IsLight,
                Panel: surfaceOpaque,
                PanelSubtle: sideOpaque,
                Card: surfaceOpaque,
                CardHover: signature.SelectionColor,
                SpecStrip: sideOpaque,
                CoverFallback: sideOpaque,
                BadgeOverlay: new ArgbColor(196, 0, 0, 0),
                TextPrimary: signature.TextPrimaryColor,
                TextSecondary: signature.TextSecondaryColor,
                BorderHairline: signature.BorderColor,
                TabActiveBackground: signature.SelectionColor,
                PillBackground: canvasOpaque,
                PillBorder: signature.BorderColor);
        }

        double s = Math.Clamp(mat.Surface, 0, 100) / 100d;
        double f = Math.Clamp(mat.Frost, 0, 100) / 100d;
        double t = 0.55 * s + 0.45 * f;

        if (mat.IsLight)
        {
            int lightBoost = mat.BackdropLuma is { } ll && double.IsFinite(ll)
                ? (int)Math.Round(Math.Clamp((0.55 - ll) / 0.40, 0d, 1d) * 20d)
                : (mat.LiveGlassAttached ? 6 : 0);
            byte panelA = (byte)Math.Min(224, LerpByte(132, 214, t) + lightBoost);
            byte cardA = (byte)Math.Min(214, LerpByte(116, 204, t) + lightBoost);
            byte hoverA = (byte)Math.Min(234, cardA + 24);
            byte stripA = (byte)Math.Min(218, LerpByte(126, 208, t) + lightBoost);
            byte pillA = LerpByte(148, 218, s);
            byte subtleA = LerpByte(96, 134, t);
            return new SecondaryGlassSurfacePalette(
                IsTranslucent: true,
                IsLight: true,
                Panel: new ArgbColor(panelA, 248, 250, 253),
                PanelSubtle: new ArgbColor(subtleA, 236, 241, 248),
                Card: new ArgbColor(cardA, 252, 253, 255),
                CardHover: new ArgbColor(hoverA, 255, 255, 255),
                SpecStrip: new ArgbColor(stripA, 232, 238, 246),
                CoverFallback: new ArgbColor(196, 224, 230, 238),
                BadgeOverlay: new ArgbColor(186, 15, 23, 42),
                TextPrimary: new ArgbColor(255, 18, 24, 34),
                TextSecondary: new ArgbColor(242, 42, 54, 72),
                BorderHairline: new ArgbColor(56, 20, 27, 38),
                TabActiveBackground: new ArgbColor(40, 20, 27, 38),
                PillBackground: new ArgbColor(pillA, 240, 244, 250),
                PillBorder: new ArgbColor(100, 20, 30, 50));
        }

        // Dynamic readability boost: keep text crisp over bright desktop/wallpaper scenes
        // even when MainWindow Surface=0, while preserving genuine glass translucency.
        int darkBoost = mat.BackdropLuma is { } dl && double.IsFinite(dl)
            ? (int)Math.Round(Math.Clamp((dl - 0.45) / 0.40, 0d, 1d) * 26d)
            : (mat.LiveGlassAttached ? 8 : 0);
        byte darkPanelA = (byte)Math.Min(216, LerpByte(92, 186, t) + darkBoost);
        byte darkCardA = (byte)Math.Min(204, LerpByte(74, 168, t) + darkBoost);
        byte darkHoverA = (byte)Math.Min(226, darkCardA + 28);
        byte darkStripA = (byte)Math.Min(210, LerpByte(86, 178, t) + darkBoost);
        byte darkPillA = LerpByte(132, 212, s);
        byte darkSubtleA = LerpByte(40, 68, t);
        return new SecondaryGlassSurfacePalette(
            IsTranslucent: true,
            IsLight: false,
            Panel: new ArgbColor(darkPanelA, 18, 24, 34),
            PanelSubtle: new ArgbColor(darkSubtleA, 255, 255, 255),
            Card: new ArgbColor(darkCardA, 20, 27, 38),
            CardHover: new ArgbColor(darkHoverA, 32, 43, 58),
            SpecStrip: new ArgbColor(darkStripA, 28, 39, 54),
            CoverFallback: new ArgbColor(184, 22, 28, 36),
            BadgeOverlay: new ArgbColor(186, 0, 0, 0),
            TextPrimary: new ArgbColor(255, 245, 247, 251),
            TextSecondary: new ArgbColor(242, 218, 227, 240),
            BorderHairline: new ArgbColor(62, 255, 255, 255),
            TabActiveBackground: new ArgbColor(54, 255, 255, 255),
            PillBackground: new ArgbColor(darkPillA, 16, 20, 30),
            PillBorder: new ArgbColor(108, 255, 255, 255));
    }
}

/// <summary>
/// Captures both the window material signature and resolved secondary-window palette colors so
/// spurious ThemeChanged notifications (e.g. MainWindow's DesktopGlass capture-state polling)
/// become zero-allocation no-ops instead of rebuilding brushes and repaints.
/// </summary>
internal readonly record struct SecondaryThemeSignature(
    WindowMaterialSignature Material,
    ArgbColor PrimaryColor,
    ArgbColor SurfaceColor,
    ArgbColor SideColor,
    ArgbColor TextPrimaryColor,
    ArgbColor TextSecondaryColor,
    ArgbColor BorderColor,
    ArgbColor SelectionColor);

internal enum RowListSyncKind
{
    NoOp,
    AppendTail,
    RemoveAt,
    ReplaceAll
}

internal readonly record struct RowListSyncPlan(RowListSyncKind Kind, int Index);

/// <summary>
/// Computes the minimal structural update needed to reconcile an observable row list
/// against a target sequence without needlessly clearing realized virtualized rows.
/// </summary>
internal static class RowListSyncPlanner
{
    internal static RowListSyncPlan Plan<TKey>(
        IReadOnlyList<TKey> current,
        IReadOnlyList<TKey> target,
        IEqualityComparer<TKey>? comparer = null)
    {
        comparer ??= EqualityComparer<TKey>.Default;
        int curCount = current.Count;
        int tgtCount = target.Count;

        if (curCount == tgtCount)
        {
            for (int i = 0; i < curCount; i++)
            {
                if (!comparer.Equals(current[i], target[i]))
                    return new RowListSyncPlan(RowListSyncKind.ReplaceAll, 0);
            }
            return new RowListSyncPlan(RowListSyncKind.NoOp, 0);
        }

        if (curCount < tgtCount)
        {
            for (int i = 0; i < curCount; i++)
            {
                if (!comparer.Equals(current[i], target[i]))
                    return new RowListSyncPlan(RowListSyncKind.ReplaceAll, 0);
            }
            return new RowListSyncPlan(RowListSyncKind.AppendTail, curCount);
        }

        if (curCount == tgtCount + 1)
        {
            int mismatch = -1;
            int ti = 0;
            for (int ci = 0; ci < curCount; ci++)
            {
                if (ti < tgtCount && comparer.Equals(current[ci], target[ti]))
                {
                    ti++;
                }
                else if (mismatch < 0)
                {
                    mismatch = ci;
                }
                else
                {
                    return new RowListSyncPlan(RowListSyncKind.ReplaceAll, 0);
                }
            }
            if (mismatch >= 0 && ti == tgtCount)
                return new RowListSyncPlan(RowListSyncKind.RemoveAt, mismatch);
        }

        return new RowListSyncPlan(RowListSyncKind.ReplaceAll, 0);
    }
}
