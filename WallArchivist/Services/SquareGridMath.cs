using System;

namespace WallArchivist.Services;

/// <summary>
/// Pure deterministic range and extent math for <c>FixedSquareGridLayout</c> (§1.1).
/// Zero WinUI dependencies so it is unit-tested directly by <c>WallArchivist.ClassificationChecks</c>.
/// </summary>
internal static class SquareGridMath
{
    /// <summary>
    /// Computes the contiguous item index range <c>[first, last]</c> intersecting the realization viewport.
    /// Guarantees <c>first % columns == 0</c>, <c>0 &lt;= first &lt;= last &lt; itemCount</c> when non-empty,
    /// or returns <c>false</c> with <c>first = -1, last = -1</c> when nothing intersects.
    /// </summary>
    public static bool ComputeRange(
        double viewportTop,
        double viewportHeight,
        double rowStride,
        int columns,
        int itemCount,
        out int first,
        out int last)
    {
        if (itemCount <= 0 || columns <= 0 || !double.IsFinite(rowStride) || rowStride <= 0)
        {
            first = -1;
            last = -1;
            return false;
        }

        double safeTop = double.IsFinite(viewportTop) ? viewportTop : 0.0;
        double safeHeight = double.IsFinite(viewportHeight) && viewportHeight > 0 ? viewportHeight : 0.0;
        double viewportBottom = safeTop + safeHeight;

        int totalRows = (itemCount + columns - 1) / columns;
        int firstRow = safeTop <= 0.0 ? 0 : (int)Math.Floor(safeTop / rowStride);
        int lastRow = viewportBottom <= 0.0 ? 0 : (int)Math.Floor(viewportBottom / rowStride);

        if (firstRow >= totalRows || lastRow < 0)
        {
            first = -1;
            last = -1;
            return false;
        }

        firstRow = Math.Clamp(firstRow, 0, totalRows - 1);
        lastRow = Math.Clamp(lastRow, firstRow, totalRows - 1);

        first = firstRow * columns;
        last = Math.Min(itemCount - 1, ((lastRow + 1) * columns) - 1);
        return first <= last;
    }

    public static double ComputeExtentHeight(int itemCount, int columns, double itemHeight, double gap)
    {
        if (itemCount <= 0 || columns <= 0 || !double.IsFinite(itemHeight) || itemHeight <= 0)
            return 0.0;
        double safeGap = double.IsFinite(gap) && gap > 0 ? gap : 0.0;
        int rows = (itemCount + columns - 1) / columns;
        return (rows * itemHeight) + ((rows - 1) * safeGap);
    }
}

/// <summary>
/// Pure deterministic realization window state machine used by <c>FixedSquareGridLayout</c>.
/// Tracks the currently realized contiguous range <c>[First, First + Realized.Count - 1]</c>,
/// explicitly recycles exiting elements BEFORE acquiring entering indices (so element pools refill
/// before allocation), and keeps zero steady-state allocations across repeated measure passes.
/// </summary>
internal sealed class SquareGridRealizationWindow<TElement> where TElement : class
{
    private List<TElement> _realized = [];
    private List<TElement> _next = [];

    public int First { get; private set; } = -1;
    public IReadOnlyList<TElement> Realized => _realized;

    public void Reconcile<TState>(
        bool hasRange,
        int first,
        int last,
        TState state,
        Func<TState, int, TElement> getOrCreate,
        Action<TState, TElement> recycle,
        Action<TState, TElement> measure)
    {
        if (!hasRange || first < 0 || last < first)
        {
            RecycleAll(state, recycle);
            return;
        }

        int oldFirst = First;
        int oldCount = _realized.Count;
        if (oldFirst >= 0 && oldCount > 0)
        {
            for (int k = 0; k < oldCount; k++)
            {
                int idx = oldFirst + k;
                if (idx < first || idx > last)
                    recycle(state, _realized[k]);
            }
        }

        int needed = last - first + 1;
        _next.Clear();
        if (_next.Capacity < needed)
            _next.Capacity = needed;

        for (int i = first; i <= last; i++)
        {
            var elem = getOrCreate(state, i);
            measure(state, elem);
            _next.Add(elem);
        }

        (_realized, _next) = (_next, _realized);
        _next.Clear();
        First = first;
    }

    public void RecycleAll<TState>(TState state, Action<TState, TElement> recycle)
    {
        for (int i = 0; i < _realized.Count; i++)
            recycle(state, _realized[i]);
        _realized.Clear();
        _next.Clear();
        First = -1;
    }

    public void Reset()
    {
        _realized.Clear();
        _next.Clear();
        First = -1;
    }
}
