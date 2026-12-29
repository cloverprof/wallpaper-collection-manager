using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using WallArchivist.Services;
using Windows.UI;

namespace WallArchivist.Views;

public sealed partial class WallpaperItem
{
    private GlyphShadowSlot? _titleShadow;
    private GlyphShadowSlot? _metaLeftShadow;
    private GlyphShadowSlot? _metaRightShadow;

    private enum GlyphShadowMode : byte
    {
        SingleOverlay = 0,   // 1-layer subtle shadow for frosted Overlay / Minimal
        DualMicroOffset = 1, // 2-layer diagonal micro-offset fallback for CleanOverlay LowMemory
        QuadDilatedDrop = 2  // 4-way cardinal 1px dilation approximation + 1 soft drop for CleanOverlay
    }

    /// <summary>
    /// Reusable per-card GPU Composition DropShadow + TextBlock.GetAlphaMask() slot attached strictly
    /// behind a single TextBlock. Shares ONE alpha mask across all shadow layers (zero extra CPU bitmaps)
    /// and is reused in place across ItemsRepeater recycles and released immediately on Unloaded or Footer.
    /// </summary>
    private sealed class GlyphShadowSlot : IDisposable
    {
        private readonly FrameworkElement _host;
        private readonly TextBlock _target;
        private readonly List<(SpriteVisual Visual, DropShadow Shadow)> _layers = new(5);
        private ContainerVisual? _root;
        private CompositionBrush? _mask;
        private bool _attached;
        private bool _postLayoutSyncQueued;
        private bool _layoutUpdatedHooked;
        private bool _pendingRefreshMask;
        private bool _hasApplied;
        private Color _lastColor;
        private float _lastTightOpacity;
        private float _lastDropOpacity;
        private GlyphShadowMode _lastMode;
        private long _visibilityToken;
        private long _textToken;
        private long _fontSizeToken;
        private long _fontWeightToken;
        private long _lineHeightToken;
        private long _maxLinesToken;
        private long _textWrappingToken;
        private long _textTrimmingToken;

        internal GlyphShadowSlot(FrameworkElement host, TextBlock target)
        {
            _host = host;
            _target = target;
        }

        internal void Apply(Color color, float tightOpacity, float dropOpacity, GlyphShadowMode mode)
        {
            if (_host.XamlRoot is null) return;
            try
            {
                bool justAttached = false;
                if (!_attached)
                {
                    var compositor = ElementCompositionPreview.GetElementVisual(_host).Compositor;
                    _root = compositor.CreateContainerVisual();
                    ElementCompositionPreview.SetElementChildVisual(_host, _root);
                    _host.Visibility = Visibility.Visible;

                    _target.SizeChanged += Target_SizeChanged;
                    _visibilityToken = _target.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, Target_LayoutChanged);
                    _textToken = _target.RegisterPropertyChangedCallback(TextBlock.TextProperty, Target_ContentChanged);
                    _fontSizeToken = _target.RegisterPropertyChangedCallback(TextBlock.FontSizeProperty, Target_ContentChanged);
                    _fontWeightToken = _target.RegisterPropertyChangedCallback(TextBlock.FontWeightProperty, Target_ContentChanged);
                    _lineHeightToken = _target.RegisterPropertyChangedCallback(TextBlock.LineHeightProperty, Target_ContentChanged);
                    _maxLinesToken = _target.RegisterPropertyChangedCallback(TextBlock.MaxLinesProperty, Target_ContentChanged);
                    _textWrappingToken = _target.RegisterPropertyChangedCallback(TextBlock.TextWrappingProperty, Target_ContentChanged);
                    _textTrimmingToken = _target.RegisterPropertyChangedCallback(TextBlock.TextTrimmingProperty, Target_ContentChanged);
                    _attached = true;
                    justAttached = true;
                }

                if (_root is null) return;

                bool paramsChanged = !_hasApplied
                    || _lastMode != mode
                    || _lastColor != color
                    || Math.Abs(_lastTightOpacity - tightOpacity) > 0.0005f
                    || Math.Abs(_lastDropOpacity - dropOpacity) > 0.0005f;

                if (paramsChanged)
                {
                    int desiredLayers = mode switch
                    {
                        GlyphShadowMode.QuadDilatedDrop => 5,
                        GlyphShadowMode.DualMicroOffset => 2,
                        _ => 1
                    };
                    EnsureLayerCount(desiredLayers);

                    if (mode == GlyphShadowMode.QuadDilatedDrop)
                    {
                        // Bottom-most layer (index 0) is the soft gravity drop; top 4 layers (1..4) form the 1px dilation ring.
                        var dropShadow = _layers[0].Shadow;
                        dropShadow.Color = color;
                        dropShadow.BlurRadius = CardLayoutSpec.GlyphShadowDropBlurRadius;
                        dropShadow.Offset = new Vector3(0f, CardLayoutSpec.GlyphShadowDropOffsetY, 0f);
                        dropShadow.Opacity = Math.Clamp(dropOpacity * CardLayoutSpec.GlyphShadowDropLayerScale, 0f, 1f);

                        float layerAlpha = Math.Clamp(tightOpacity * CardLayoutSpec.GlyphShadowTightLayerScale, 0f, 1f);
                        var offsets = CardLayoutSpec.GlyphShadowTightOffsets;
                        for (int i = 0; i < 4; i++)
                        {
                            var sh = _layers[i + 1].Shadow;
                            sh.Color = color;
                            sh.BlurRadius = CardLayoutSpec.GlyphShadowTightBlurRadius;
                            sh.Offset = new Vector3(offsets[i].X, offsets[i].Y, 0f);
                            sh.Opacity = layerAlpha;
                        }
                    }
                    else if (mode == GlyphShadowMode.DualMicroOffset)
                    {
                        float layerAlpha = Math.Clamp(tightOpacity * CardLayoutSpec.GlyphShadowLowMemLayerScale, 0f, 1f);
                        var offsets = CardLayoutSpec.GlyphShadowLowMemOffsets;
                        for (int i = 0; i < 2; i++)
                        {
                            var sh = _layers[i].Shadow;
                            sh.Color = color;
                            sh.BlurRadius = CardLayoutSpec.GlyphShadowLowMemBlurRadius;
                            sh.Offset = new Vector3(offsets[i].X, offsets[i].Y, 0f);
                            sh.Opacity = layerAlpha;
                        }
                    }
                    else
                    {
                        var sh = _layers[0].Shadow;
                        sh.Color = color;
                        sh.BlurRadius = CardLayoutSpec.GlyphShadowOverlayBlurRadius;
                        sh.Offset = new Vector3(0f, CardLayoutSpec.GlyphShadowOverlayOffsetY, 0f);
                        sh.Opacity = Math.Clamp(tightOpacity, 0f, 1f);
                    }

                    _lastColor = color;
                    _lastTightOpacity = tightOpacity;
                    _lastDropOpacity = dropOpacity;
                    _lastMode = mode;
                    _hasApplied = true;
                }

                bool needMask = _mask is null;
                Sync(refreshMask: needMask);
                if (justAttached || needMask)
                    SchedulePostLayoutSync(refreshMask: true);
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ObjectDisposedException)
            {
                Dispose();
            }
        }

        private void EnsureLayerCount(int desired)
        {
            if (_root is null) return;
            var compositor = _root.Compositor;
            while (_layers.Count < desired)
            {
                var shadow = compositor.CreateDropShadow();
                if (_mask is not null) shadow.Mask = _mask;
                var visual = compositor.CreateSpriteVisual();
                visual.Shadow = shadow;
                _root.Children.InsertAtTop(visual);
                _layers.Add((visual, shadow));
            }
            while (_layers.Count > desired)
            {
                int last = _layers.Count - 1;
                var (visual, shadow) = _layers[last];
                _layers.RemoveAt(last);
                shadow.Mask = null;
                visual.Shadow = null;
                _root.Children.Remove(visual);
                visual.Dispose();
                shadow.Dispose();
            }
        }

        private void ApplyMaskToLayers(CompositionBrush? mask)
        {
            for (int i = 0; i < _layers.Count; i++)
                _layers[i].Shadow.Mask = mask;
        }

        private void Target_SizeChanged(object sender, SizeChangedEventArgs e) => Sync(refreshMask: true);

        private void Target_LayoutChanged(DependencyObject sender, DependencyProperty dp)
        {
            Sync(refreshMask: false);
            SchedulePostLayoutSync(refreshMask: false);
        }

        private void Target_ContentChanged(DependencyObject sender, DependencyProperty dp)
        {
            if (string.IsNullOrEmpty(_target.Text) && _root is not null)
                _root.IsVisible = false;
            // Defer geometry and GetAlphaMask() refresh until after Measure/Arrange completes;
            // synchronous property callbacks observe the previous text's RenderSize/ActualWidth.
            SchedulePostLayoutSync(refreshMask: true);
        }

        private void SchedulePostLayoutSync(bool refreshMask)
        {
            if (!_attached) return;
            _pendingRefreshMask |= refreshMask;
            if (_postLayoutSyncQueued) return;
            _postLayoutSyncQueued = true;

            if (!_layoutUpdatedHooked)
            {
                _target.LayoutUpdated += Target_LayoutUpdated;
                _layoutUpdatedHooked = true;
            }

            var dq = _target.DispatcherQueue;
            if (dq is not null && dq.TryEnqueue(FlushPostLayoutSync))
                return;

            FlushPostLayoutSync();
        }

        private void Target_LayoutUpdated(object? sender, object e) => FlushPostLayoutSync();

        private void FlushPostLayoutSync()
        {
            if (_layoutUpdatedHooked)
            {
                _target.LayoutUpdated -= Target_LayoutUpdated;
                _layoutUpdatedHooked = false;
            }
            if (!_postLayoutSyncQueued) return;
            bool refreshMask = _pendingRefreshMask;
            _postLayoutSyncQueued = false;
            _pendingRefreshMask = false;
            Sync(refreshMask);
        }

        internal void InvalidateContent()
        {
            if (!_attached) return;
            if (!HasVisibleText() && _root is not null)
                _root.IsVisible = false;
            SchedulePostLayoutSync(refreshMask: true);
        }

        private bool HasVisibleText()
        {
            if (!string.IsNullOrEmpty(_target.Text)) return true;
            for (int i = 0; i < _target.Inlines.Count; i++)
            {
                if (_target.Inlines[i] is Microsoft.UI.Xaml.Documents.Run run && !string.IsNullOrEmpty(run.Text))
                    return true;
            }
            return false;
        }

        private void Sync(bool refreshMask)
        {
            if (!_attached || _root is null || _layers.Count == 0) return;

            // WinUI 3 TextBlock.GetAlphaMask() spans RenderSize (the arranged box), NOT ActualWidth
            // (tight text width). Using ActualWidth squishes the mask horizontally whenever the parent
            // slot is wider than the text (e.g. "雀星" over "3 张 · 9M", or "场景 · 4M" under a wide title).
            double width = _target.RenderSize.Width > 0.5 ? _target.RenderSize.Width : _target.ActualWidth;
            double height = _target.RenderSize.Height > 0.5 ? _target.RenderSize.Height : _target.ActualHeight;

            // Do not gate on _target.IsLoaded: WinUI 3 can leave TextBlock.IsLoaded stale/false while visibly rendered
            // after layout/mode switches. Check live XamlRoot, Visibility, arranged size, and non-empty Text instead.
            if (_host.XamlRoot is null
                || _target.XamlRoot is null
                || _target.Visibility != Visibility.Visible
                || width <= 0.5
                || height <= 0.5
                || !HasVisibleText())
            {
                _root.IsVisible = false;
                return;
            }

            try
            {
                var size = new Vector2((float)width, (float)height);
                _root.Size = size;
                for (int i = 0; i < _layers.Count; i++)
                    _layers[i].Visual.Size = size;

                if (refreshMask || _mask is null)
                {
                    // TextBlock owns and caches the CompositionBrush returned by GetAlphaMask(); never call Dispose() on it
                    // or future GetAlphaMask() calls return the permanently closed brush (ObjectDisposedException -> invisible shadow).
                    var nextMask = _target.GetAlphaMask();
                    if (!ReferenceEquals(_mask, nextMask))
                    {
                        ApplyMaskToLayers(nextMask);
                        _mask = nextMask;
                    }
                }

                _root.IsVisible = true;
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ObjectDisposedException)
            {
                _root.IsVisible = false;
            }
        }

        public void Dispose()
        {
            if (_layoutUpdatedHooked)
            {
                _target.LayoutUpdated -= Target_LayoutUpdated;
                _layoutUpdatedHooked = false;
            }
            _postLayoutSyncQueued = false;
            _pendingRefreshMask = false;
            _hasApplied = false;

            if (_attached)
            {
                _target.SizeChanged -= Target_SizeChanged;
                _target.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, _visibilityToken);
                _target.UnregisterPropertyChangedCallback(TextBlock.TextProperty, _textToken);
                _target.UnregisterPropertyChangedCallback(TextBlock.FontSizeProperty, _fontSizeToken);
                _target.UnregisterPropertyChangedCallback(TextBlock.FontWeightProperty, _fontWeightToken);
                _target.UnregisterPropertyChangedCallback(TextBlock.LineHeightProperty, _lineHeightToken);
                _target.UnregisterPropertyChangedCallback(TextBlock.MaxLinesProperty, _maxLinesToken);
                _target.UnregisterPropertyChangedCallback(TextBlock.TextWrappingProperty, _textWrappingToken);
                _target.UnregisterPropertyChangedCallback(TextBlock.TextTrimmingProperty, _textTrimmingToken);
                _attached = false;
            }

            // Detach and drop our managed reference only; do NOT Dispose() _mask because TextBlock owns its cached alpha mask.
            ApplyMaskToLayers(null);
            _mask = null;

            for (int i = _layers.Count - 1; i >= 0; i--)
            {
                var (visual, shadow) = _layers[i];
                visual.Shadow = null;
                _root?.Children.Remove(visual);
                visual.Dispose();
                shadow.Dispose();
            }
            _layers.Clear();

            try { ElementCompositionPreview.SetElementChildVisual(_host, null); }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ObjectDisposedException) { }
            _host.Visibility = Visibility.Collapsed;

            _root?.Dispose();
            _root = null;
        }
    }

    private void ApplyGlyphShadowSlot(
        ref GlyphShadowSlot? slot,
        Canvas host,
        TextBlock target,
        Color color,
        float tightOpacity,
        float dropOpacity,
        GlyphShadowMode mode)
    {
        if (!CanMutateVisuals || tightOpacity <= 0.001f || target.Visibility != Visibility.Visible)
        {
            slot?.Dispose();
            slot = null;
            return;
        }
        slot ??= new GlyphShadowSlot(host, target);
        slot.Apply(color, tightOpacity, dropOpacity, mode);
    }

    internal void InvalidateGlyphShadowContent()
    {
        _titleShadow?.InvalidateContent();
        _metaLeftShadow?.InvalidateContent();
        _metaRightShadow?.InvalidateContent();
    }

    internal void ClearGlyphShadows()
    {
        _titleShadow?.Dispose();
        _titleShadow = null;
        _metaLeftShadow?.Dispose();
        _metaLeftShadow = null;
        _metaRightShadow?.Dispose();
        _metaRightShadow = null;
    }

    private void SyncGlyphShadowsAfterLoad()
    {
        if (!CanMutateVisuals) return;
        if (CardLayoutSpec.UsesOverlayInfo(_currentInfoLayout))
            ApplyOverlaySurfaceBrushes(ThemeService.Active.Current);
    }
}
