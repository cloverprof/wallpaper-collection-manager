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
    bool LiveGlassAttached = false)
{
    internal ArgbColor ComputeRootBackgroundColor(WindowFinish effectiveFinish) =>
        ComputeRootBackgroundColor(effectiveFinish, LiveGlassAttached);

    internal ArgbColor ComputeRootBackgroundColor(WindowFinish effectiveFinish, bool liveGlassAttached)
    {
        bool effectiveTranslucent = effectiveFinish != WindowFinish.Solid && Translucent;
        if (!effectiveTranslucent)
            return CanvasColor;

        int opacity;
        if (liveGlassAttached)
        {
            // Match MainPage's live wall_glass.dll wash so secondary windows share identical refraction clarity.
            opacity = (int)Math.Round(Math.Clamp(Surface, 0, 100) * 2.55);
            if (IsLight)
                opacity = Math.Max(112, opacity);
        }
        else
        {
            int body = effectiveFinish switch
            {
                WindowFinish.Blur => 75,
                WindowFinish.Glass => 58,
                _ => 92
            };
            opacity = body + (int)((248 - body) * Math.Clamp(Surface, 0, 100) / 100d);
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
            byte panelA = LerpByte(116, 208, t);
            byte cardA = LerpByte(102, 198, t);
            byte hoverA = (byte)Math.Min(232, cardA + 28);
            byte stripA = LerpByte(112, 200, t);
            byte pillA = LerpByte(128, 206, s);
            return new SecondaryGlassSurfacePalette(
                IsTranslucent: true,
                IsLight: true,
                Panel: new ArgbColor(panelA, 248, 250, 253),
                PanelSubtle: new ArgbColor(92, 236, 241, 248),
                Card: new ArgbColor(cardA, 252, 253, 255),
                CardHover: new ArgbColor(hoverA, 255, 255, 255),
                SpecStrip: new ArgbColor(stripA, 232, 238, 246),
                CoverFallback: new ArgbColor(192, 224, 230, 238),
                BadgeOverlay: new ArgbColor(176, 15, 23, 42),
                TextPrimary: new ArgbColor(255, 18, 24, 34),
                TextSecondary: new ArgbColor(240, 48, 60, 78),
                BorderHairline: new ArgbColor(44, 20, 27, 38),
                TabActiveBackground: new ArgbColor(32, 20, 27, 38),
                PillBackground: new ArgbColor(pillA, 240, 244, 250),
                PillBorder: new ArgbColor(90, 20, 30, 50));
        }

        byte darkPanelA = LerpByte(72, 168, t);
        byte darkCardA = LerpByte(48, 142, t);
        byte darkHoverA = (byte)Math.Min(184, darkCardA + 28);
        byte darkStripA = LerpByte(68, 160, t);
        byte darkPillA = LerpByte(108, 188, s);
        return new SecondaryGlassSurfacePalette(
            IsTranslucent: true,
            IsLight: false,
            Panel: new ArgbColor(darkPanelA, 18, 24, 34),
            PanelSubtle: new ArgbColor(28, 255, 255, 255),
            Card: new ArgbColor(darkCardA, 20, 27, 38),
            CardHover: new ArgbColor(darkHoverA, 32, 43, 58),
            SpecStrip: new ArgbColor(darkStripA, 28, 39, 54),
            CoverFallback: new ArgbColor(176, 22, 28, 36),
            BadgeOverlay: new ArgbColor(176, 0, 0, 0),
            TextPrimary: new ArgbColor(255, 245, 247, 251),
            TextSecondary: new ArgbColor(238, 214, 223, 236),
            BorderHairline: new ArgbColor(52, 255, 255, 255),
            TabActiveBackground: new ArgbColor(36, 255, 255, 255),
            PillBackground: new ArgbColor(darkPillA, 16, 20, 30),
            PillBorder: new ArgbColor(96, 255, 255, 255));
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
