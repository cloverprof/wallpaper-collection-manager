using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WallArchivist.Services;
using Windows.Foundation;

namespace WallArchivist.Controls;

/// <summary>
/// Responsive 2-column bento panel for consecutive ToggleTileCard controls (§2.2).
/// Uses 2 columns when width >= 320 DIP, else 1. Skips Collapsed children for live reflow.
/// </summary>
internal sealed class ToggleTileGrid : Panel
{
    private const double Gap = ToggleTileGridLayout.DefaultGap;
    private ToggleTileGridLayout.ItemSpec[] _specsBuffer = [];
    private ToggleTileGridLayout.Placement[] _placementsBuffer = [];

    protected override Size MeasureOverride(Size availableSize)
    {
        int count = Children.Count;
        if (count == 0) return new Size(0, 0);

        EnsureBuffers(count);
        double width = double.IsFinite(availableSize.Width) && availableSize.Width > 0 ? availableSize.Width : 340.0;
        int columns = ToggleTileGridLayout.ResolveColumnCount(width);
        double colWidth = ToggleTileGridLayout.ComputeColumnWidth(width, columns, Gap);

        for (int i = 0; i < count; i++)
        {
            var child = Children[i];
            if (child.Visibility == Visibility.Collapsed)
            {
                _specsBuffer[i] = default;
                continue;
            }

            bool span2 = child is ToggleTileCard { SpanTwoColumns: true };
            double childMaxW = (columns == 1 || span2) ? width : colWidth;
            child.Measure(new Size(childMaxW, double.PositiveInfinity));
            _specsBuffer[i] = new ToggleTileGridLayout.ItemSpec(true, span2, child.DesiredSize.Height);
        }

        double totalHeight = ToggleTileGridLayout.Arrange(
            _specsBuffer.AsSpan(0, count),
            width,
            _placementsBuffer.AsSpan(0, count),
            out int visibleCount,
            Gap);

        return visibleCount == 0 ? new Size(0, 0) : new Size(width, totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        int count = Children.Count;
        if (count == 0) return finalSize;

        EnsureBuffers(count);
        double width = Math.Max(0.0, finalSize.Width);
        int columns = ToggleTileGridLayout.ResolveColumnCount(width);
        double colWidth = ToggleTileGridLayout.ComputeColumnWidth(width, columns, Gap);

        for (int i = 0; i < count; i++)
        {
            var child = Children[i];
            if (child.Visibility == Visibility.Collapsed)
            {
                _specsBuffer[i] = default;
                continue;
            }

            bool span2 = child is ToggleTileCard { SpanTwoColumns: true };
            double desiredH = child.DesiredSize.Height;
            if (desiredH <= 0)
            {
                double childMaxW = (columns == 1 || span2) ? width : colWidth;
                child.Measure(new Size(childMaxW, double.PositiveInfinity));
                desiredH = child.DesiredSize.Height;
            }
            _specsBuffer[i] = new ToggleTileGridLayout.ItemSpec(true, span2, desiredH);
        }

        double totalHeight = ToggleTileGridLayout.Arrange(
            _specsBuffer.AsSpan(0, count),
            width,
            _placementsBuffer.AsSpan(0, count),
            out _,
            Gap);

        for (int i = 0; i < count; i++)
        {
            var p = _placementsBuffer[i];
            if (p.IsPlaced)
                Children[i].Arrange(new Rect(p.X, p.Y, p.Width, p.Height));
        }

        return new Size(width, Math.Max(totalHeight, 0.0));
    }

    public bool SyncVisibilityFromChildren()
    {
        bool anyVisible = false;
        for (int i = 0; i < Children.Count; i++)
        {
            if (Children[i].Visibility == Visibility.Visible)
            {
                anyVisible = true;
                break;
            }
        }
        Visibility = anyVisible ? Visibility.Visible : Visibility.Collapsed;
        return anyVisible;
    }

    private void EnsureBuffers(int count)
    {
        if (_specsBuffer.Length < count)
        {
            _specsBuffer = new ToggleTileGridLayout.ItemSpec[count];
            _placementsBuffer = new ToggleTileGridLayout.Placement[count];
        }
    }
}
