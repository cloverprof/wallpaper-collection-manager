namespace WallArchivist.Views;

internal static class DialogLayout
{
    // XamlRoot sizes are already in DIPs. Allow for the command row, content padding
    // and outer clearance. Workshop renders its own title inside the content.
    internal static double WorkshopHeight(double rootHeight) => Math.Clamp(rootHeight - 172, 160, 616);
    internal static double HelpHeight(double rootHeight) => Math.Clamp(rootHeight - 208, 120, 560);

    // A wrapped header or a short window needs one scroll surface for the entire form.
    internal static bool ScrollWorkshopForm(double height, bool stackedFilters) =>
        stackedFilters || height < 480;

    internal const double TagRowHeight = 44;
    internal static int TagRowLimit(bool sharingSpace) => sharingSpace ? 3 : 4;

    internal static double TagListHeight(ReadOnlySpan<double> heights)
    {
        double total = 0;
        foreach (double height in heights)
            total += Math.Max(TagRowHeight, height);
        return total;
    }
}
