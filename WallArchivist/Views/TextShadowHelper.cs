using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Hosting;
using WallArchivist.Services;
using Windows.Foundation;
using Windows.UI;

namespace WallArchivist.Views;

/// <summary>
/// Manages subtle, hardware-accelerated Composition <see cref="DropShadow"/> visuals positioned
/// strictly behind <see cref="TextBlock"/> glyphs via a behind-sibling host element.
/// Guarantees zero GPU visual or alpha-mask leaks on disable, High Contrast, LowMemory, or Unload.
/// </summary>
internal sealed class TextShadowHelper : IDisposable
{
    private readonly FrameworkElement _host;
    private readonly ScrollViewer? _scrollViewer;
    private readonly List<ShadowEntry> _entries = [];
    private ContainerVisual? _root;
    private ContainerVisual? _fixedRoot;
    private ContainerVisual? _scrollClipRoot;
    private ContainerVisual? _scrollContentRoot;
    private InsetClip? _scrollClip;
    private TextReadabilityDecision _decision;
    private bool _tightSingleLayerFallback;
    private bool _active;
    private bool _scrollHooked;
    private bool _scrollContentHooked;
    private FrameworkElement? _scrollContentElement;
    private bool _hostSizeHooked;
    private bool _hostUnloadedHooked;
    private bool _resyncQueued;
    private bool _layoutUpdatedHooked;
    private bool _pendingResyncRefreshMask;
    private bool _disposed;
    private readonly List<(UIElement Element, long Token)> _ancestorVisibilityHooks = [];
    private readonly List<FrameworkElement> _ancestorSizeHooks = [];

    private sealed class ShadowEntry
    {
        public required TextBlock Target { get; init; }
        public required bool InScrollViewer { get; init; }
        public required ContainerVisual Root { get; init; }
        public float OpacityScale { get; set; } = 1f;
        public List<(SpriteVisual Visual, DropShadow Shadow)> Layers { get; } = new(5);
        public CompositionBrush? Mask { get; set; }
        public long VisibilityToken { get; set; }
        public long TextToken { get; set; }
        public long FontSizeToken { get; set; }
        public long FontWeightToken { get; set; }
        public long LineHeightToken { get; set; }
        public long MaxLinesToken { get; set; }
        public long TextWrappingToken { get; set; }
        public bool EventsHooked { get; set; }
        public SizeChangedEventHandler? SizeHandler { get; set; }
        public RoutedEventHandler? LoadedHandler { get; set; }
    }

    internal TextShadowHelper(FrameworkElement host, ScrollViewer? scrollViewer = null)
    {
        _host = host;
        _scrollViewer = scrollViewer;
    }

    /// <summary>
    /// Creates or retrieves a non-hit-testable shadow host inserted strictly behind the target
    /// children inside a <see cref="Grid"/> without altering layout sizing.
    /// </summary>
    internal static Canvas EnsureBehindHost(Grid parent, string name, int insertIndex = 0, Thickness? margin = null)
    {
        int safeIndex = Math.Clamp(insertIndex, 0, parent.Children.Count);
        foreach (var child in parent.Children)
        {
            if (child is Canvas existing && existing.Name == name)
                return existing;
        }

        var host = new Canvas
        {
            Name = name,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Margin = margin ?? new Thickness(0)
        };
        int rowSpan = Math.Max(1, parent.RowDefinitions.Count);
        int colSpan = Math.Max(1, parent.ColumnDefinitions.Count);
        Grid.SetRow(host, 0);
        Grid.SetColumn(host, 0);
        Grid.SetRowSpan(host, rowSpan);
        Grid.SetColumnSpan(host, colSpan);
        parent.Children.Insert(safeIndex, host);
        return host;
    }

    internal void Apply(
        TextReadabilityDecision decision,
        IReadOnlyList<TextBlock> targets,
        IReadOnlyList<TextBlock>? scrolledTargets = null,
        bool singleLayerFallback = false,
        IReadOnlySet<TextBlock>? secondaryTargets = null,
        float secondaryOpacityScale = 1f)
    {
        if (_disposed) return;

        bool shouldActivate = decision.UseShadow
            && decision.ShadowOpacity > 0.001f
            && decision.ShadowBlurRadius > 0.1f
            && _host.XamlRoot is not null
            && (targets.Count > 0 || scrolledTargets is { Count: > 0 });

        if (!shouldActivate)
        {
            Clear();
            return;
        }

        _decision = decision;
        _tightSingleLayerFallback = singleLayerFallback;

        if (!_active || !MatchesTargets(targets, scrolledTargets))
        {
            Clear();
            Build(targets, scrolledTargets, secondaryTargets, secondaryOpacityScale);
            return;
        }

        // Fast path: reuse existing GPU visuals and only update layer count, color/blur/opacity, and geometry.
        var shadowColor = ToOpaqueColor(decision.ShadowColor);
        foreach (var entry in _entries)
        {
            entry.OpacityScale = ResolveOpacityScale(entry.Target, secondaryTargets, secondaryOpacityScale);
            ConfigureEntryShadows(entry, shadowColor);
            SyncEntry(entry, refreshMask: false);
        }
        UpdateScrollClip();
    }

    private static float ResolveOpacityScale(
        TextBlock target,
        IReadOnlySet<TextBlock>? secondaryTargets,
        float secondaryOpacityScale) =>
        secondaryTargets is not null && secondaryTargets.Contains(target)
            ? Math.Clamp(secondaryOpacityScale, 0f, 1f)
            : 1f;

    private bool MatchesTargets(IReadOnlyList<TextBlock> fixedTargets, IReadOnlyList<TextBlock>? scrolledTargets)
    {
        int expectedCount = fixedTargets.Count + (scrolledTargets?.Count ?? 0);
        if (_entries.Count != expectedCount) return false;

        int idx = 0;
        for (int i = 0; i < fixedTargets.Count; i++, idx++)
        {
            if (_entries[idx].InScrollViewer || !ReferenceEquals(_entries[idx].Target, fixedTargets[i]))
                return false;
        }
        if (scrolledTargets is not null)
        {
            for (int i = 0; i < scrolledTargets.Count; i++, idx++)
            {
                if (!_entries[idx].InScrollViewer || !ReferenceEquals(_entries[idx].Target, scrolledTargets[i]))
                    return false;
            }
        }
        return true;
    }

    private void Build(
        IReadOnlyList<TextBlock> fixedTargets,
        IReadOnlyList<TextBlock>? scrolledTargets,
        IReadOnlySet<TextBlock>? secondaryTargets,
        float secondaryOpacityScale)
    {
        try
        {
            var hostVisual = ElementCompositionPreview.GetElementVisual(_host);
            var compositor = hostVisual.Compositor;
            _root = compositor.CreateContainerVisual();
            _fixedRoot = compositor.CreateContainerVisual();
            _root.Children.InsertAtTop(_fixedRoot);

            if (scrolledTargets is { Count: > 0 } && _scrollViewer is not null)
            {
                _scrollClipRoot = compositor.CreateContainerVisual();
                _scrollContentRoot = compositor.CreateContainerVisual();
                _scrollClip = compositor.CreateInsetClip();
                _scrollClipRoot.Clip = _scrollClip;
                _scrollClipRoot.Children.InsertAtTop(_scrollContentRoot);
                _root.Children.InsertAtTop(_scrollClipRoot);

                if (!_scrollHooked)
                {
                    _scrollViewer.ViewChanged += ScrollViewer_ViewChanged;
                    _scrollViewer.SizeChanged += ScrollViewer_SizeChanged;
                    _scrollHooked = true;
                }

                if (!_scrollContentHooked && _scrollViewer.Content is FrameworkElement contentElement)
                {
                    _scrollContentElement = contentElement;
                    _scrollContentElement.SizeChanged += ScrollContent_SizeChanged;
                    _scrollContentHooked = true;
                }
            }

            if (!_hostSizeHooked)
            {
                _host.SizeChanged += Host_SizeChanged;
                _hostSizeHooked = true;
            }

            if (!_hostUnloadedHooked)
            {
                _host.Unloaded += Host_Unloaded;
                _hostUnloadedHooked = true;
            }

            var shadowColor = ToOpaqueColor(_decision.ShadowColor);
            foreach (var tb in fixedTargets)
                AddEntry(compositor, _fixedRoot, tb, inScrollViewer: false, shadowColor,
                    ResolveOpacityScale(tb, secondaryTargets, secondaryOpacityScale));

            if (scrolledTargets is not null && _scrollContentRoot is not null)
            {
                foreach (var tb in scrolledTargets)
                    AddEntry(compositor, _scrollContentRoot, tb, inScrollViewer: true, shadowColor,
                        ResolveOpacityScale(tb, secondaryTargets, secondaryOpacityScale));
            }

            HookAncestorLayoutObservers();

            ElementCompositionPreview.SetElementChildVisual(_host, _root);
            _active = true;
            UpdateHostSize();
            UpdateScrollClip();
            foreach (var entry in _entries)
                SyncEntry(entry, refreshMask: true);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine($"TextShadowHelper build skipped: {ex.Message}");
            Clear();
        }
    }

    private void AddEntry(Compositor compositor, ContainerVisual parent, TextBlock target, bool inScrollViewer, Color shadowColor, float opacityScale)
    {
        var entryRoot = compositor.CreateContainerVisual();
        entryRoot.IsVisible = false;

        var entry = new ShadowEntry
        {
            Target = target,
            InScrollViewer = inScrollViewer,
            Root = entryRoot,
            OpacityScale = opacityScale
        };

        ConfigureEntryShadows(entry, shadowColor);

        entry.SizeHandler = (_, _) => SyncEntry(entry, refreshMask: true);
        entry.LoadedHandler = (_, _) => SyncEntry(entry, refreshMask: true);
        target.SizeChanged += entry.SizeHandler;
        target.Loaded += entry.LoadedHandler;
        DependencyPropertyChangedCallback contentChanged = (_, _) => OnTargetContentChanged(entry);
        entry.VisibilityToken = target.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => SyncEntry(entry, refreshMask: false));
        entry.TextToken = target.RegisterPropertyChangedCallback(TextBlock.TextProperty, contentChanged);
        entry.FontSizeToken = target.RegisterPropertyChangedCallback(TextBlock.FontSizeProperty, contentChanged);
        entry.FontWeightToken = target.RegisterPropertyChangedCallback(TextBlock.FontWeightProperty, contentChanged);
        entry.LineHeightToken = target.RegisterPropertyChangedCallback(TextBlock.LineHeightProperty, contentChanged);
        entry.MaxLinesToken = target.RegisterPropertyChangedCallback(TextBlock.MaxLinesProperty, contentChanged);
        entry.TextWrappingToken = target.RegisterPropertyChangedCallback(TextBlock.TextWrappingProperty, contentChanged);
        entry.EventsHooked = true;

        parent.Children.InsertAtTop(entryRoot);
        _entries.Add(entry);
    }

    private void ConfigureEntryShadows(ShadowEntry entry, Color shadowColor)
    {
        bool useTightMultiLayer = _decision.TightGlyphShadow && !_tightSingleLayerFallback;
        int desiredLayers = useTightMultiLayer ? 5 : 1;
        var compositor = entry.Root.Compositor;

        while (entry.Layers.Count < desiredLayers)
        {
            var shadow = compositor.CreateDropShadow();
            if (entry.Mask is not null) shadow.Mask = entry.Mask;
            var visual = compositor.CreateSpriteVisual();
            visual.Shadow = shadow;
            entry.Root.Children.InsertAtTop(visual);
            entry.Layers.Add((visual, shadow));
        }

        while (entry.Layers.Count > desiredLayers)
        {
            int last = entry.Layers.Count - 1;
            var (visual, shadow) = entry.Layers[last];
            entry.Layers.RemoveAt(last);
            shadow.Mask = null;
            visual.Shadow = null;
            entry.Root.Children.Remove(visual);
            visual.Dispose();
            shadow.Dispose();
        }

        float scaledOpacity = Math.Clamp(_decision.ShadowOpacity * entry.OpacityScale, 0f, 1f);
        if (useTightMultiLayer)
        {
            // Bottom-most layer (index 0) is the subtle gravity drop; top 4 layers (1..4) hug glyph edges.
            var dropShadow = entry.Layers[0].Shadow;
            dropShadow.Color = shadowColor;
            dropShadow.BlurRadius = FolderChromeReadabilityMath.TightShadowDropBlurRadius;
            dropShadow.Offset = new Vector3(0f, FolderChromeReadabilityMath.TightShadowDropOffsetY, 0f);
            dropShadow.Opacity = Math.Clamp(scaledOpacity * FolderChromeReadabilityMath.TightShadowDropLayerScale, 0f, 1f);

            float tightAlpha = Math.Clamp(scaledOpacity * FolderChromeReadabilityMath.TightShadowLayerScale, 0f, 1f);
            var offsets = FolderChromeReadabilityMath.TightShadowOffsets;
            for (int i = 0; i < 4; i++)
            {
                var sh = entry.Layers[i + 1].Shadow;
                sh.Color = shadowColor;
                sh.BlurRadius = FolderChromeReadabilityMath.TightShadowBlurRadius;
                sh.Offset = new Vector3(offsets[i].X, offsets[i].Y, 0f);
                sh.Opacity = tightAlpha;
            }
            return;
        }

        var single = entry.Layers[0].Shadow;
        single.Color = shadowColor;
        single.BlurRadius = _decision.ShadowBlurRadius;
        single.Opacity = scaledOpacity;
        single.Offset = new Vector3(0f, _decision.ShadowOffsetY, 0f);
    }

    private void SyncEntry(ShadowEntry entry, bool refreshMask)
    {
        if (_disposed || !_active) return;

        var target = entry.Target;
        // WinUI 3 TextBlock.GetAlphaMask() spans RenderSize (the arranged box), NOT ActualWidth (tight text width).
        double width = target.RenderSize.Width > 0.5 ? target.RenderSize.Width : target.ActualWidth;
        double height = target.RenderSize.Height > 0.5 ? target.RenderSize.Height : target.ActualHeight;
        // Do not gate on target.IsLoaded: WinUI 3 can leave IsLoaded stale/false while visibly rendered
        // after layout/mode switches. Check live XamlRoot, Visibility, arranged size, and non-empty Text instead.
        if (target.XamlRoot is null
            || target.Visibility != Visibility.Visible
            || width <= 0.5
            || height <= 0.5
            || string.IsNullOrEmpty(target.Text))
        {
            entry.Root.IsVisible = false;
            return;
        }

        // Guard against collapsed/hidden ancestor chains (e.g. CollapsedSurface, hidden panels).
        if (!IsVisuallyAncestorVisible(target))
        {
            entry.Root.IsVisible = false;
            return;
        }

        try
        {
            UIElement coordRoot = entry.InScrollViewer && _scrollViewer?.Content is UIElement content
                ? content
                : _host;

            var origin = target.TransformToVisual(coordRoot).TransformPoint(new Point(0, 0));
            if (!double.IsFinite(origin.X) || !double.IsFinite(origin.Y))
            {
                entry.Root.IsVisible = false;
                return;
            }

            if (refreshMask || entry.Mask is null)
            {
                // TextBlock owns and caches its GetAlphaMask() CompositionBrush; never Dispose() it.
                var nextMask = target.GetAlphaMask();
                if (!ReferenceEquals(entry.Mask, nextMask))
                {
                    for (int i = 0; i < entry.Layers.Count; i++)
                        entry.Layers[i].Shadow.Mask = nextMask;
                    entry.Mask = nextMask;
                }
            }

            var size = new Vector2((float)width, (float)height);
            entry.Root.Offset = new Vector3((float)origin.X, (float)origin.Y, 0f);
            entry.Root.Size = size;
            for (int i = 0; i < entry.Layers.Count; i++)
                entry.Layers[i].Visual.Size = size;
            entry.Root.IsVisible = true;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        {
            entry.Root.IsVisible = false;
        }
    }

    private bool IsVisuallyAncestorVisible(DependencyObject node)
    {
        DependencyObject? current = node;
        while (current is not null)
        {
            if (current is UIElement el && el.Visibility != Visibility.Visible)
                return false;
            if (ReferenceEquals(current, _host.Parent))
                break;
            current = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(current);
        }
        return true;
    }

    private void Host_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_active || _disposed) return;
        ResyncAllEntries();
    }

    private void Host_Unloaded(object sender, RoutedEventArgs e)
    {
        if (_disposed) return;
        Clear();
    }

    private void ScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_active || _disposed) return;
        ScheduleLayoutResync();
    }

    private void ScrollContent_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_active || _disposed) return;
        ScheduleLayoutResync();
    }

    private void Ancestor_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_active || _disposed) return;
        ScheduleLayoutResync();
    }

    private void HookAncestorLayoutObservers()
    {
        var seenVisibility = new HashSet<DependencyObject>();
        var seenSize = new HashSet<FrameworkElement>();
        DependencyPropertyChangedCallback? ancestorVisibilityChanged = null;
        foreach (var entry in _entries)
        {
            DependencyObject? current = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(entry.Target);
            while (current is not null)
            {
                if (current is UIElement ui && seenVisibility.Add(ui))
                {
                    ancestorVisibilityChanged ??= (_, _) => ScheduleLayoutResync();
                    long token = ui.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, ancestorVisibilityChanged);
                    _ancestorVisibilityHooks.Add((ui, token));
                }

                if (current is FrameworkElement fe
                    && !ReferenceEquals(fe, _host)
                    && !ReferenceEquals(fe, _scrollViewer)
                    && !ReferenceEquals(fe, _scrollContentElement)
                    && seenSize.Add(fe))
                {
                    fe.SizeChanged += Ancestor_SizeChanged;
                    _ancestorSizeHooks.Add(fe);
                }

                if (ReferenceEquals(current, _host.Parent))
                    break;
                current = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(current);
            }
        }
    }

    private void OnTargetContentChanged(ShadowEntry entry)
    {
        if (string.IsNullOrEmpty(entry.Target.Text))
            entry.Root.IsVisible = false;
        ScheduleLayoutResync(refreshMask: true);
    }

    private void ScheduleLayoutResync(bool refreshMask = false)
    {
        if (!_active || _disposed) return;
        _pendingResyncRefreshMask |= refreshMask;
        if (_resyncQueued) return;
        _resyncQueued = true;

        if (!_layoutUpdatedHooked)
        {
            _host.LayoutUpdated += Host_LayoutUpdated;
            _layoutUpdatedHooked = true;
        }

        var dq = _host.DispatcherQueue;
        if (dq is not null && dq.TryEnqueue(FlushScheduledResync))
            return;

        FlushScheduledResync();
    }

    private void Host_LayoutUpdated(object? sender, object e) => FlushScheduledResync();

    private void FlushScheduledResync()
    {
        if (_layoutUpdatedHooked)
        {
            _host.LayoutUpdated -= Host_LayoutUpdated;
            _layoutUpdatedHooked = false;
        }
        if (!_resyncQueued) return;
        bool refreshMask = _pendingResyncRefreshMask;
        _resyncQueued = false;
        _pendingResyncRefreshMask = false;
        if (!_active || _disposed) return;
        ResyncAllEntries(refreshMask);
    }

    private void ResyncAllEntries(bool refreshMask = false)
    {
        UpdateHostSize();
        foreach (var entry in _entries)
            SyncEntry(entry, refreshMask);
        UpdateScrollClip();
    }

    private void ScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!_active || _disposed || _scrollContentRoot is null || _scrollViewer is null) return;
        _scrollContentRoot.Offset = new Vector3(0f, -(float)_scrollViewer.VerticalOffset, 0f);
    }

    private void UpdateHostSize()
    {
        if (_root is null) return;
        float w = (float)Math.Max(0, _host.ActualWidth);
        float h = (float)Math.Max(0, _host.ActualHeight);
        _root.Size = new Vector2(w, h);
        if (_fixedRoot is not null) _fixedRoot.Size = new Vector2(w, h);
    }

    private void UpdateScrollClip()
    {
        if (_scrollClipRoot is null || _scrollClip is null || _scrollContentRoot is null || _scrollViewer is null)
            return;

        if (_scrollViewer.XamlRoot is null || _scrollViewer.ActualWidth <= 0 || _scrollViewer.ActualHeight <= 0)
            return;

        try
        {
            var topLeft = _scrollViewer.TransformToVisual(_host).TransformPoint(new Point(0, 0));
            float svW = (float)_scrollViewer.ActualWidth;
            float svH = (float)_scrollViewer.ActualHeight;
            _scrollClipRoot.Offset = new Vector3((float)topLeft.X, (float)topLeft.Y, 0f);
            _scrollClipRoot.Size = new Vector2(svW, svH);
            _scrollClip.LeftInset = 0f;
            _scrollClip.TopInset = 0f;
            _scrollClip.RightInset = 0f;
            _scrollClip.BottomInset = 0f;
            _scrollContentRoot.Offset = new Vector3(0f, -(float)_scrollViewer.VerticalOffset, 0f);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        {
            // Ignore transient transform failures during teardown or pre-layout.
        }
    }

    internal void Clear()
    {
        _active = false;
        _resyncQueued = false;
        _pendingResyncRefreshMask = false;
        if (_layoutUpdatedHooked)
        {
            _host.LayoutUpdated -= Host_LayoutUpdated;
            _layoutUpdatedHooked = false;
        }

        if (_scrollHooked && _scrollViewer is not null)
        {
            _scrollViewer.ViewChanged -= ScrollViewer_ViewChanged;
            _scrollViewer.SizeChanged -= ScrollViewer_SizeChanged;
            _scrollHooked = false;
        }

        if (_scrollContentHooked && _scrollContentElement is not null)
        {
            _scrollContentElement.SizeChanged -= ScrollContent_SizeChanged;
            _scrollContentElement = null;
            _scrollContentHooked = false;
        }

        if (_hostSizeHooked)
        {
            _host.SizeChanged -= Host_SizeChanged;
            _hostSizeHooked = false;
        }

        if (_hostUnloadedHooked)
        {
            _host.Unloaded -= Host_Unloaded;
            _hostUnloadedHooked = false;
        }

        foreach (var (element, token) in _ancestorVisibilityHooks)
            element.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, token);
        _ancestorVisibilityHooks.Clear();

        foreach (var fe in _ancestorSizeHooks)
            fe.SizeChanged -= Ancestor_SizeChanged;
        _ancestorSizeHooks.Clear();

        foreach (var entry in _entries)
        {
            if (entry.EventsHooked)
            {
                if (entry.SizeHandler is not null) entry.Target.SizeChanged -= entry.SizeHandler;
                if (entry.LoadedHandler is not null) entry.Target.Loaded -= entry.LoadedHandler;
                entry.Target.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, entry.VisibilityToken);
                entry.Target.UnregisterPropertyChangedCallback(TextBlock.TextProperty, entry.TextToken);
                entry.Target.UnregisterPropertyChangedCallback(TextBlock.FontSizeProperty, entry.FontSizeToken);
                entry.Target.UnregisterPropertyChangedCallback(TextBlock.FontWeightProperty, entry.FontWeightToken);
                entry.Target.UnregisterPropertyChangedCallback(TextBlock.LineHeightProperty, entry.LineHeightToken);
                entry.Target.UnregisterPropertyChangedCallback(TextBlock.MaxLinesProperty, entry.MaxLinesToken);
                entry.Target.UnregisterPropertyChangedCallback(TextBlock.TextWrappingProperty, entry.TextWrappingToken);
                entry.EventsHooked = false;
            }
            for (int i = entry.Layers.Count - 1; i >= 0; i--)
            {
                var (visual, shadow) = entry.Layers[i];
                shadow.Mask = null;
                visual.Shadow = null;
                entry.Root.Children.Remove(visual);
                visual.Dispose();
                shadow.Dispose();
            }
            entry.Layers.Clear();
            entry.Mask = null;
            entry.Root.Dispose();
        }
        _entries.Clear();

        _fixedRoot?.Children.RemoveAll();
        _scrollContentRoot?.Children.RemoveAll();
        _scrollClipRoot?.Children.RemoveAll();
        _root?.Children.RemoveAll();

        try { ElementCompositionPreview.SetElementChildVisual(_host, null); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }

        if (_scrollClipRoot is not null) _scrollClipRoot.Clip = null;
        _scrollClip?.Dispose();
        _scrollClip = null;
        _scrollContentRoot?.Dispose();
        _scrollContentRoot = null;
        _scrollClipRoot?.Dispose();
        _scrollClipRoot = null;
        _fixedRoot?.Dispose();
        _fixedRoot = null;
        _root?.Dispose();
        _root = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Clear();
    }

    private static Color ToOpaqueColor(ArgbColor color) => Color.FromArgb(255, color.R, color.G, color.B);
}
