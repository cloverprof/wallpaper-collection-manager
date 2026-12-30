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
        public readonly SquareGridRealizationWindow<UIElement> Window = new();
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
            state.Window.RecycleAll(context, static (ctx, elem) => ctx.RecycleElement(elem));
            context.LayoutState = null;
        }
    }

    protected override void OnItemsChangedCore(
        VirtualizingLayoutContext context,
        object source,
        NotifyCollectionChangedEventArgs args)
    {
        // With ElementRealizationOptions.None, ItemsRepeater's ViewManager already clears/recycles
        // removed or reset containers and shifts surviving indices before calling OnItemsChangedCore.
        // Clearing our local index window avoids double-recycling and prevents stale-index mismatch.
        if (context.LayoutState is GridState state)
            state.Window.Reset();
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
            state.Window.RecycleAll(context, static (ctx, elem) => ctx.RecycleElement(elem));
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

        // CRITICAL: Never pass ElementRealizationOptions.ForceCreate | SuppressAutoRecycle here!
        // ForceCreate bypasses ItemsRepeater's ViewManager lookup for already-realized elements and
        // instantiates a brand-new card subtree on EVERY MeasureOverride pass (infinite UI hang +
        // +43 MB/s leaked XAML trees + 0 covers painted). ElementRealizationOptions.None reuses
        // realized elements in O(1) and keeps WinUI auto-recycle active as a leak-proof safety net.
        var childConstraint = new Size(_itemWidth, _itemHeight);
        state.Window.Reconcile(
            hasRange,
            first,
            last,
            (Context: context, Constraint: childConstraint),
            static (s, index) => s.Context.GetOrCreateElementAt(index, ElementRealizationOptions.None),
            static (s, elem) => s.Context.RecycleElement(elem),
            static (s, elem) => elem.Measure(s.Constraint));

        double extentHeight = SquareGridMath.ComputeExtentHeight(itemCount, _columns, _itemHeight, _gap);
        return new Size(totalWidth, extentHeight);
    }

    protected override Size ArrangeOverride(VirtualizingLayoutContext context, Size finalSize)
    {
        if (context.LayoutState is GridState state && state.Window.First >= 0 && state.Window.Realized.Count > 0)
        {
            double colStride = _itemWidth + _gap;
            double rowStride = _itemHeight + _gap;
            int first = state.Window.First;
            var realized = state.Window.Realized;
            for (int k = 0; k < realized.Count; k++)
            {
                int index = first + k;
                int col = index % _columns;
                int row = index / _columns;
                realized[k].Arrange(new Rect(col * colStride, row * rowStride, _itemWidth, _itemHeight));
            }
        }

        return finalSize;
    }
}
