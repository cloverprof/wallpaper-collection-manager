using WallArchivist.Views;

internal static class DialogLayoutChecks
{
    internal static void Run(Action<bool, string> check)
    {
        // W12 at 125%: the fixed header, filters, gaps and footer used 308 DIPs.
        // Budget for two subtitle lines and space below the complete action row.
        double workshop = DialogLayout.WorkshopHeight(852 / 1.25);
        check(!DialogLayout.ScrollWorkshopForm(workshop, false) && workshop - 308 >= 160,
            "1498x852 leaves room for both screenshot actions and bottom clearance");
        check(DialogLayout.ScrollWorkshopForm(DialogLayout.WorkshopHeight(540), false)
            && DialogLayout.ScrollWorkshopForm(workshop, true),
            "Short and stacked workshop layouts scroll together instead of starving the results row");

        foreach (double root in new[] { 992 / 1.25, 1080 / 1.5, 1440 / 2.0 })
            check(DialogLayout.HelpHeight(root) >= 490 && DialogLayout.HelpHeight(root) + 170 <= root,
                $"All twelve shortcuts fit with final card padding and dialog chrome at {root} DIPs");
        check(DialogLayout.HelpHeight(480) is >= 200 and <= 300, "Short help viewports keep room for the close command");

        ReadOnlySpan<double> rows = [44, 61, 44, 46, 44];
        check(DialogLayout.TagListHeight([0, 0, 0, 0]) == 176
            && DialogLayout.TagListHeight(rows[..DialogLayout.TagRowLimit(sharingSpace: false)]) == 195
            && DialogLayout.TagListHeight(rows[..DialogLayout.TagRowLimit(sharingSpace: true)]) == 149
            && DialogLayout.TagListHeight([]) == 0,
            "Tag viewports end at whole rows before and after wrapping or expanding search");
    }
}
