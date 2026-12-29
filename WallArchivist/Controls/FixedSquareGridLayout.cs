using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WallArchivist.Services;
using Windows.Foundation;

namespace WallArchivist.Controls;

/// <summary>
/// Deterministic virtualizing square-card grid layout replacing <see cref="UniformGridLayout"/> (§1.1).
/// Computes every item rect purely from <c>row = i / columns</c> and <c>col = i % columns</c>
/// with zero scroll anchors, zero cached line starts, and zero steady-state allocations.
/// </summary>
internal sealed class FixedSquareGridLayout : VirtualizingLayout
{
    private int _columns = 4;
    private double _itemWidth = 204.0;
    private double _itemHeight = 256.0;
    private double _gap = 10.0;

    private sealed class GridState
    {
        public int First = -1;
        public readonly List<UIElement> Realized = [];
    }

    public int Columns => _columns;
    public double ItemWidth => _itemWidth;
    public double ItemHeight => _itemHeight;
    public double Gap => _gap;

    /// <summary>
    /// Updates grid geometry atomically and triggers at most ONE <see cref="Layout.InvalidateMeasure"/>.
    /// </summary>
    public bool SetGeometry(int columns, double itemWidth, double itemHeight, double gap)
    {
        int safeCols = Math.Max(1, columns);
        double safeW = double.IsFinite(itemWidth) ? Math.Max(64.0, itemWidth) : _itemWidth;
        double safeH = double.IsFinite(itemHeight) ? Math.Max(64.0, itemHeight) : _itemHeight;
        double safeGap = double.IsFinite(gap) ? Math.Max(0.0, gap) : _gap;

        bool changed = _columns != safeCols
            || Math.Abs(_itemWidth - safeW) >= 0.5
            || Math.Abs(_itemHeight - safeH) >= 0.5
            || Math.Abs(_gap - safeGap) >= 0.5;

        if (!changed) return false;

        _columns = safeCols;
        _itemWidth = safeW;
        _itemHeight = safeH;
        _gap = safeGap;
        InvalidateMeasure();
        return true;
    }

    protected override void InitializeForContextCore(VirtualizingLayoutContext context)
    {
        context.LayoutState = new GridState();
    }

    protected override void UninitializeForContextCore(VirtualizingLayoutContext context)
    {
        if (context.LayoutState is GridState state)
        {
            RecycleAll(context, state);
            context.LayoutState = null;
        }
    }

    protected override void OnItemsChangedCore(
        VirtualizingLayoutContext context,
        object source,
        NotifyCollectionChangedEventArgs args)
    {
        if (context.LayoutState is GridState state)
            RecycleAll(context, state);
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(VirtualizingLayoutContext context, Size availableSize)
    {
        var state = context.LayoutState as GridState;
        if (state is null)
        {
            state = new GridState();
            context.LayoutState = state;
        }

        int itemCount = context.ItemCount;
        double stride = _itemHeight + _gap;
        double totalWidth = double.IsFinite(availableSize.Width) && availableSize.Width > 0
            ? availableSize.Width
            : (_columns * _itemWidth) + ((_columns - 1) * _gap);

        if (itemCount <= 0)
        {
            RecycleAll(context, state);
            return new Size(totalWidth, 0.0);
        }

        var rect = context.RealizationRect;
        bool hasRange = SquareGridMath.ComputeRange(
            rect.Y,
            rect.Height,
            stride,
            _columns,
            itemCount,
            out int first,
            out int last);

        if (state.First >= 0 && state.Realized.Count > 0)
        {
            if (!hasRange)
            {
                RecycleAll(context, state);
            }
            else
            {
                for (int k = 0; k < state.Realized.Count; k++)
                {
                    int idx = state.First + k;
                    if (idx < first || idx > last)
                        context.RecycleElement(state.Realized[k]);
                }
                state.Realized.Clear();
            }
        }

        if (hasRange)
        {
            state.First = first;
            int needed = last - first + 1;
            if (state.Realized.Capacity < needed)
                state.Realized.Capacity = needed;

            var childConstraint = new Size(_itemWidth, _itemHeight);
            for (int i = first; i <= last; i++)
            {
                var elem = context.GetOrCreateElementAt(
                    i,
                    ElementRealizationOptions.ForceCreate | ElementRealizationOptions.SuppressAutoRecycle);
                elem.Measure(childConstraint);
                state.Realized.Add(elem);
            }
        }
        else
        {
            state.First = -1;
        }

        double extentHeight = SquareGridMath.ComputeExtentHeight(itemCount, _columns, _itemHeight, _gap);
        return new Size(totalWidth, extentHeight);
    }

    protected override Size ArrangeOverride(VirtualizingLayoutContext context, Size finalSize)
    {
        if (context.LayoutState is GridState state && state.First >= 0 && state.Realized.Count > 0)
        {
            double colStride = _itemWidth + _gap;
            double rowStride = _itemHeight + _gap;
            for (int k = 0; k < state.Realized.Count; k++)
            {
                int index = state.First + k;
                int col = index % _columns;
                int row = index / _columns;
                state.Realized[k].Arrange(new Rect(col * colStride, row * rowStride, _itemWidth, _itemHeight));
            }
        }

        return finalSize;
    }

    private static void RecycleAll(VirtualizingLayoutContext context, GridState state)
    {
        for (int i = 0; i < state.Realized.Count; i++)
            context.RecycleElement(state.Realized[i]);
        state.Realized.Clear();
        state.First = -1;
    }
}
