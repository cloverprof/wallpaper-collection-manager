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
/// Captures every appearance input that affects a secondary window's DWM backdrop and root glaze.
/// </summary>
internal readonly record struct WindowMaterialSignature(
    bool IsLight,
    WindowFinish Finish,
    bool Translucent,
    ArgbColor CanvasColor,
    int Surface,
    int Frost,
    int Tint)
{
    internal ArgbColor ComputeRootBackgroundColor(WindowFinish effectiveFinish)
    {
        bool effectiveTranslucent = effectiveFinish != WindowFinish.Solid && Translucent;
        if (!effectiveTranslucent)
            return CanvasColor;

        int body = effectiveFinish switch
        {
            WindowFinish.Blur => 75,
            WindowFinish.Glass => 58,
            _ => 92
        };
        int opacity = body + (int)((248 - body) * Math.Clamp(Surface, 0, 100) / 100d);
        if (IsLight)
            opacity = Math.Max(134, opacity);
        return new ArgbColor((byte)Math.Clamp(opacity, 0, 255), CanvasColor.R, CanvasColor.G, CanvasColor.B);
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
