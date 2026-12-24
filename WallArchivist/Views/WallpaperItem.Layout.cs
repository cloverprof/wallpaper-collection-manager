using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Services;
using Windows.Foundation;
using Windows.UI;

namespace WallArchivist.Views;

public sealed partial class WallpaperItem
{
    // Shared immutable-style brushes reused across all 2,000+ virtualized cards (0 per-card allocations, 0 Acrylic/DropShadow).
    private static readonly SolidColorBrush FrostedLightTintBrush = new(ToWinUiColor(CardLayoutSpec.FrostedLightTint));
    private static readonly SolidColorBrush FrostedLightTitleBrush = new(ToWinUiColor(CardLayoutSpec.FrostedLightTitle));
    private static readonly SolidColorBrush FrostedLightMetaBrush = new(ToWinUiColor(CardLayoutSpec.FrostedLightMeta));
    private static readonly SolidColorBrush FrostedLightSolidBrush = new(ToWinUiColor(CardLayoutSpec.FrostedLightSolidFallback));

    private static readonly SolidColorBrush FrostedDarkTintBrush = new(ToWinUiColor(CardLayoutSpec.FrostedDarkTint));
    private static readonly SolidColorBrush FrostedDarkTitleBrush = new(ToWinUiColor(CardLayoutSpec.FrostedDarkTitle));
    private static readonly SolidColorBrush FrostedDarkMetaBrush = new(ToWinUiColor(CardLayoutSpec.FrostedDarkMeta));
    private static readonly SolidColorBrush FrostedDarkSolidBrush = new(ToWinUiColor(CardLayoutSpec.FrostedDarkSolidFallback));

    private static readonly SolidColorBrush CleanTitleBrush = new(ToWinUiColor(CardLayoutSpec.CleanOverlayTitle));
    private static readonly SolidColorBrush CleanMetaBrush = new(ToWinUiColor(CardLayoutSpec.CleanOverlayMeta));

    private static readonly SolidColorBrush FooterDarkInkMetaBrush = new(ToWinUiColor(CardLayoutSpec.FooterDarkInkMeta));
    private static readonly SolidColorBrush FooterLightInkMetaBrush = new(ToWinUiColor(CardLayoutSpec.FooterLightInkMeta));

    private static readonly Color GlyphShadowBlackColor = ToWinUiColor(CardLayoutSpec.GlyphShadowColor);
    private static readonly Color GlyphShadowWhiteColor = ToWinUiColor(CardLayoutSpec.GlyphShadowLightHaloColor);

    private static readonly SolidColorBrush FrostedTopHighlightBrush = new(ToWinUiColor(CardLayoutSpec.FrostedTopHighlight));
    private static readonly SolidColorBrush HoverBorderDarkBrush = new(ToWinUiColor(CardLayoutSpec.HoverBorderDark));
    private static readonly SolidColorBrush HoverBorderLightBrush = new(ToWinUiColor(CardLayoutSpec.HoverBorderLight));

    private static readonly SolidColorBrush FooterHoverDarkBrush = new(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush FooterHoverLightBrush = new(Color.FromArgb(0x0F, 0x00, 0x00, 0x00));
    private static readonly SolidColorBrush AdaptiveDarkInkTitleBrush = new(ToWinUiColor(TextReadabilityMath.DarkInkHeading));
    private static readonly SolidColorBrush AdaptiveLightInkTitleBrush = new(ToWinUiColor(TextReadabilityMath.LightInkHeading));

    private static readonly SolidColorBrush FolderPeekDarkBrush = new(Color.FromArgb(72, 255, 255, 255));
    private static readonly SolidColorBrush FolderPeekLightBrush = new(Color.FromArgb(42, 16, 24, 38));
    private static readonly SolidColorBrush TransparentBrush = new(Microsoft.UI.Colors.Transparent);

    private static readonly Thickness TopHighlightThickness = new(0, 1, 0, 0);
    private static readonly Thickness OneThickness = new(1);
    private static readonly Thickness SelectedBorderThickness = new(2);
    private static readonly Thickness ZeroThickness = new(0);

    private static readonly Thickness OverlaySingleCompactPadding = CreateSingleOverlayPadding(CardDensity.Compact, 8);
    private static readonly Thickness OverlaySinglePadding = CreateSingleOverlayPadding(CardDensity.Standard, 9);
    private static readonly Thickness OverlaySingleLargePadding = CreateSingleOverlayPadding(CardDensity.Large, 10);
    private static readonly Thickness OverlayFolderCompactPadding = CreateOverlayFolderPadding(CardDensity.Compact, 8);
    private static readonly Thickness OverlayFolderPadding = CreateOverlayFolderPadding(CardDensity.Standard, 9);
    private static readonly Thickness OverlayFolderLargePadding = CreateOverlayFolderPadding(CardDensity.Large, 10);

    private static readonly Thickness FooterSingleCompactPadding = CreateSingleFooterPadding(CardDensity.Compact, 6);
    private static readonly Thickness FooterSinglePadding = CreateSingleFooterPadding(CardDensity.Standard, 7);
    private static readonly Thickness FooterSingleLargePadding = CreateSingleFooterPadding(CardDensity.Large, 8);
    private static readonly Thickness FooterFolderCompactPadding = CreateFooterFolderPadding(CardDensity.Compact, 6);
    private static readonly Thickness FooterFolderPadding = CreateFooterFolderPadding(CardDensity.Standard, 7);
    private static readonly Thickness FooterFolderLargePadding = CreateFooterFolderPadding(CardDensity.Large, 8);

    private static readonly Thickness CleanOverlayCompactMargin = new(6);
    private static readonly Thickness CleanOverlayStandardMargin = new(8);
    private static readonly Thickness CleanOverlayLargeMargin = new(10);
    private static readonly Thickness CleanOverlayPadding = new(10, 5, 12, 6);
    private static readonly CornerRadius ZeroCornerRadius = new(0);

    private CardInfoLayout _currentInfoLayout = CardInfoLayout.Footer;
    private bool _galleryHasFolders;
    private bool _showTypeBadge = true;
    private bool _showSizeBadge = true;
    private bool _showRatingBadge = true;
    private bool _focused;
    private bool _selected;
    private bool _bandHooksWired;
    private byte? _coverBottomLuma;
    private string? _displayedBandPath;
    private int _lumaGeneration;
    private CancellationTokenSource? _lumaCts;
    private GlyphShadowSlot? _titleShadow;
    private GlyphShadowSlot? _metaLeftShadow;
    private GlyphShadowSlot? _metaRightShadow;

    private static Color ToWinUiColor(ArgbColor c) => Color.FromArgb(c.A, c.R, c.G, c.B);

    /// <summary>
    /// Reusable per-card GPU Composition DropShadow + TextBlock.GetAlphaMask() slot attached strictly
    /// behind a single TextBlock. Supports TaskbarTextOutline-aligned 2-layer tight halo + +1px drop
    /// and a 1-layer LowMemory / Overlay fallback, reused in place across ItemsRepeater recycles and
    /// released immediately on Unloaded or when switching away from shadow layouts.
    /// </summary>
    private sealed class GlyphShadowSlot : IDisposable
    {
        private readonly FrameworkElement _host;
        private readonly TextBlock _target;
        private ContainerVisual? _root;
        private SpriteVisual? _tightVisual;
        private DropShadow? _tightShadow;
        private SpriteVisual? _dropVisual;
        private DropShadow? _dropShadow;
        private CompositionBrush? _mask;
        private bool _attached;
        private long _visibilityToken;
        private long _textToken;
        private long _fontSizeToken;
        private long _fontWeightToken;

        internal GlyphShadowSlot(FrameworkElement host, TextBlock target)
        {
            _host = host;
            _target = target;
        }

        internal void Apply(Color color, float tightOpacity, float dropOpacity, bool dualLayer)
        {
            if (_host.XamlRoot is null) return;
            try
            {
                if (!_attached)
                {
                    var compositor = ElementCompositionPreview.GetElementVisual(_host).Compositor;
                    _root = compositor.CreateContainerVisual();
                    _tightShadow = compositor.CreateDropShadow();
                    _tightVisual = compositor.CreateSpriteVisual();
                    _tightVisual.Shadow = _tightShadow;
                    _root.Children.InsertAtTop(_tightVisual);

                    ElementCompositionPreview.SetElementChildVisual(_host, _root);
                    _host.Visibility = Visibility.Visible;

                    _target.SizeChanged += Target_SizeChanged;
                    _visibilityToken = _target.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, Target_LayoutChanged);
                    _textToken = _target.RegisterPropertyChangedCallback(TextBlock.TextProperty, Target_ContentChanged);
                    _fontSizeToken = _target.RegisterPropertyChangedCallback(TextBlock.FontSizeProperty, Target_ContentChanged);
                    _fontWeightToken = _target.RegisterPropertyChangedCallback(TextBlock.FontWeightProperty, Target_ContentChanged);
                    _attached = true;
                }

                if (_root is null || _tightShadow is null || _tightVisual is null) return;

                if (dualLayer && _dropShadow is null)
                {
                    var compositor = _root.Compositor;
                    _dropShadow = compositor.CreateDropShadow();
                    _dropVisual = compositor.CreateSpriteVisual();
                    _dropVisual.Shadow = _dropShadow;
                    if (_mask is not null) _dropShadow.Mask = _mask;
                    _root.Children.InsertAtBottom(_dropVisual);
                }
                else if (!dualLayer && _dropShadow is not null)
                {
                    ReleaseDropLayer();
                }

                _tightShadow.Color = color;
                _tightShadow.Opacity = tightOpacity;
                if (dualLayer)
                {
                    _tightShadow.BlurRadius = CardLayoutSpec.GlyphShadowTightBlurRadius;
                    _tightShadow.Offset = Vector3.Zero;
                    if (_dropShadow is not null)
                    {
                        _dropShadow.Color = color;
                        _dropShadow.BlurRadius = CardLayoutSpec.GlyphShadowDropBlurRadius;
                        _dropShadow.Offset = new Vector3(0f, CardLayoutSpec.GlyphShadowDropOffsetY, 0f);
                        _dropShadow.Opacity = dropOpacity;
                    }
                }
                else
                {
                    _tightShadow.BlurRadius = CardLayoutSpec.GlyphShadowLowMemBlurRadius;
                    _tightShadow.Offset = new Vector3(0f, CardLayoutSpec.GlyphShadowLowMemOffsetY, 0f);
                }

                Sync(refreshMask: _mask is null);
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ObjectDisposedException)
            {
                Dispose();
            }
        }

        private void Target_SizeChanged(object sender, SizeChangedEventArgs e) => Sync(refreshMask: true);

        private void Target_LayoutChanged(DependencyObject sender, DependencyProperty dp) => Sync(refreshMask: false);

        private void Target_ContentChanged(DependencyObject sender, DependencyProperty dp) => Sync(refreshMask: true);

        private void Sync(bool refreshMask)
        {
            if (!_attached || _root is null || _tightVisual is null || _tightShadow is null) return;

            if (!_target.IsLoaded
                || _target.XamlRoot is null
                || _target.Visibility != Visibility.Visible
                || _target.ActualWidth <= 0.5
                || _target.ActualHeight <= 0.5
                || string.IsNullOrEmpty(_target.Text))
            {
                _root.IsVisible = false;
                return;
            }

            try
            {
                var size = new Vector2((float)_target.ActualWidth, (float)_target.ActualHeight);
                _root.Size = size;
                _tightVisual.Size = size;
                if (_dropVisual is not null) _dropVisual.Size = size;

                if (refreshMask || _mask is null)
                {
                    var nextMask = _target.GetAlphaMask();
                    _tightShadow.Mask = nextMask;
                    if (_dropShadow is not null) _dropShadow.Mask = nextMask;
                    _mask?.Dispose();
                    _mask = nextMask;
                }

                _root.IsVisible = true;
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ObjectDisposedException)
            {
                _root.IsVisible = false;
            }
        }

        private void ReleaseDropLayer()
        {
            if (_dropShadow is not null) _dropShadow.Mask = null;
            if (_dropVisual is not null)
            {
                _dropVisual.Shadow = null;
                _root?.Children.Remove(_dropVisual);
                _dropVisual.Dispose();
                _dropVisual = null;
            }
            _dropShadow?.Dispose();
            _dropShadow = null;
        }

        public void Dispose()
        {
            if (_attached)
            {
                _target.SizeChanged -= Target_SizeChanged;
                _target.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, _visibilityToken);
                _target.UnregisterPropertyChangedCallback(TextBlock.TextProperty, _textToken);
                _target.UnregisterPropertyChangedCallback(TextBlock.FontSizeProperty, _fontSizeToken);
                _target.UnregisterPropertyChangedCallback(TextBlock.FontWeightProperty, _fontWeightToken);
                _attached = false;
            }

            if (_tightShadow is not null) _tightShadow.Mask = null;
            ReleaseDropLayer();
            _mask?.Dispose();
            _mask = null;

            if (_tightVisual is not null)
            {
                _tightVisual.Shadow = null;
                _root?.Children.Remove(_tightVisual);
                _tightVisual.Dispose();
                _tightVisual = null;
            }
            _tightShadow?.Dispose();
            _tightShadow = null;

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
        bool dualLayer)
    {
        if (!CanMutateVisuals || tightOpacity <= 0.001f || target.Visibility != Visibility.Visible)
        {
            slot?.Dispose();
            slot = null;
            return;
        }
        slot ??= new GlyphShadowSlot(host, target);
        slot.Apply(color, tightOpacity, dropOpacity, dualLayer);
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

    private static Thickness CreateSingleOverlayPadding(CardDensity density, double horizontal)
    {
        var (top, bottom) = CardLayoutSpec.SingleOverlayPadding(density);
        return new Thickness(horizontal, top, horizontal, bottom);
    }

    private static Thickness CreateOverlayFolderPadding(CardDensity density, double horizontal)
    {
        var (top, bottom) = CardLayoutSpec.FolderOverlayPadding(density);
        return new Thickness(horizontal, top, horizontal, bottom);
    }

    private static Thickness CreateSingleFooterPadding(CardDensity density, double horizontal)
    {
        var (top, bottom) = CardLayoutSpec.SingleFooterPadding(density);
        return new Thickness(horizontal, top, horizontal, bottom);
    }

    private static Thickness CreateFooterFolderPadding(CardDensity density, double horizontal)
    {
        var (top, bottom) = CardLayoutSpec.FolderFooterPadding(density);
        return new Thickness(horizontal, top, horizontal, bottom);
    }

    private void WireBandClipHooks()
    {
        if (_bandHooksWired) return;
        _bandHooksWired = true;
        Art.SizeChanged += BandLayout_SizeChanged;
        MetaHost.SizeChanged += BandLayout_SizeChanged;
    }

    private void BandLayout_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateBandClip();

    private void UpdateBandClip()
    {
        if (!CardLayoutSpec.UsesFrostedBand(_currentInfoLayout) || BandImage.Visibility != Visibility.Visible)
            return;

        double artW = Art.ActualWidth;
        double artH = Art.ActualHeight;
        if (artW <= 0 || artH <= 0) return;

        double bandH = MetaHost.ActualHeight > 0 ? MetaHost.ActualHeight : MetaHost.MinHeight;
        if (bandH <= 0) return;
        bandH = Math.Min(artH, bandH);
        double top = Math.Max(0, artH - bandH);
        BandClip.Rect = new Rect(0, top, artW, bandH);
    }

    private void ClearFrostedBand()
    {
        _lumaGeneration++;
        if (_lumaCts is { } cts)
        {
            _lumaCts = null;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            try { cts.Dispose(); } catch (ObjectDisposedException) { }
        }
        _displayedBandPath = null;
        _coverBottomLuma = null;
        BandImage.Source = null;
        BandImage.Visibility = Visibility.Collapsed;
        try
        {
            var bandVisual = ElementCompositionPreview.GetElementVisual(BandImage);
            bandVisual.StopAnimation("Opacity");
            bandVisual.Opacity = 0f;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ObjectDisposedException) { }
    }

    private void UpdateCoverBandAndLuma(AppearanceSettings prefs, string? path, WallpaperGalleryEntry? boundEntry)
    {
        if (!CardLayoutSpec.UsesOverlayInfo(prefs.CardInfoLayout)
            || string.IsNullOrWhiteSpace(path)
            || _imageCache is null
            || _imageCache.IsPaused)
        {
            ClearFrostedBand();
            return;
        }

        bool samePath = string.Equals(_displayedBandPath, path, StringComparison.OrdinalIgnoreCase);
        _displayedBandPath = path;
        bool useFrostedBand = CardLayoutSpec.UsesFrostedBand(prefs.CardInfoLayout);

        if (useFrostedBand && !prefs.LowMemory)
        {
            if (!samePath || BandImage.Source is null)
            {
                var band = _imageCache.GetFrostedBandThumbnail(path);
                BandImage.Source = band;
                BandImage.Visibility = band is not null ? Visibility.Visible : Visibility.Collapsed;
                UpdateBandClip();
            }
            if (BandImage.Visibility == Visibility.Visible)
                SetVisualOpacity(
                    BandImage,
                    CardLayoutSpec.RevealsInfoOnlyOnHover(prefs.CardInfoLayout) && !(_hovered || _focused) ? 0f : 1f,
                    active: false,
                    animate: false);
        }
        else
        {
            BandImage.Source = null;
            BandImage.Visibility = Visibility.Collapsed;
        }

        var cachedLuma = _imageCache.TryGetBottomLuma(path);
        if (cachedLuma is { } luma)
        {
            _coverBottomLuma = luma;
            ApplyOverlaySurfaceBrushes(prefs);
            return;
        }

        if (!samePath)
        {
            _coverBottomLuma = null;
            ApplyOverlaySurfaceBrushes(prefs);
        }

        int gen = ++_lumaGeneration;
        if (_lumaCts is { } oldCts)
        {
            _lumaCts = null;
            try { oldCts.Cancel(); } catch (ObjectDisposedException) { }
            try { oldCts.Dispose(); } catch (ObjectDisposedException) { }
        }
        var cts = new CancellationTokenSource();
        _lumaCts = cts;
        _ = SampleCoverBottomLumaAsync(path, gen, boundEntry, cts);
    }

    private async Task SampleCoverBottomLumaAsync(string path, int generation, WallpaperGalleryEntry? boundEntry, CancellationTokenSource cts)
    {
        try
        {
            if (_imageCache is null) return;
            byte? sampled = await _imageCache.SampleBottomLumaAsync(path, cts.Token);
            if (!CanMutateVisuals || sampled is not { } luma || generation != _lumaGeneration
                || cts.IsCancellationRequested || !ReferenceEquals(Entry, boundEntry)
                || !string.Equals(_displayedBandPath, path, StringComparison.OrdinalIgnoreCase))
                return;

            _coverBottomLuma = luma;
            if (CardLayoutSpec.UsesOverlayInfo(_currentInfoLayout))
                ApplyOverlaySurfaceBrushes(ThemeService.Active.Current);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_lumaCts, cts)) _lumaCts = null;
            try { cts.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    private void ApplyOverlaySurfaceBrushes(AppearanceSettings prefs)
    {
        if (CardLayoutSpec.IsCleanOverlay(_currentInfoLayout))
        {
            ApplyCleanOverlayBrushes(prefs);
            return;
        }

        // Theme-uniform Overlay / Minimal frosted band: follows app Light/Dark mode globally, never per-card luma flipping.
        bool isLightTheme = ThemeService.Active.Mode == ElementTheme.Light;
        bool useSolid = prefs.LowMemory || BandImage.Source is null;

        MetaHost.Background = useSolid
            ? (isLightTheme ? FrostedLightSolidBrush : FrostedDarkSolidBrush)
            : (isLightTheme ? FrostedLightTintBrush : FrostedDarkTintBrush);
        MetaHost.BorderBrush = FrostedTopHighlightBrush;
        MetaHost.BorderThickness = TopHighlightThickness;

        var titleBrush = isLightTheme ? FrostedLightTitleBrush : FrostedDarkTitleBrush;
        var metaBrush = isLightTheme ? FrostedLightMetaBrush : FrostedDarkMetaBrush;
        TitleText.Foreground = titleBrush;
        MetaLeftText.Foreground = metaBrush;
        MetaRightText.Foreground = metaBrush;

        bool revealHidden = CardLayoutSpec.RevealsInfoOnlyOnHover(_currentInfoLayout) && !(_hovered || _focused);
        if (useSolid || revealHidden)
        {
            ClearGlyphShadows();
            return;
        }

        Color shadowColor = isLightTheme ? GlyphShadowWhiteColor : GlyphShadowBlackColor;
        float shadowOpacity = CardLayoutSpec.ResolveOverlayGlyphShadowOpacity(_coverBottomLuma, isLightTheme);
        ApplyGlyphShadowSlot(ref _titleShadow, TitleShadowHost, TitleText, shadowColor, shadowOpacity, 0f, dualLayer: false);
        ApplyGlyphShadowSlot(ref _metaLeftShadow, MetaLeftShadowHost, MetaLeftText, shadowColor, shadowOpacity, 0f, dualLayer: false);
        ApplyGlyphShadowSlot(ref _metaRightShadow, MetaRightShadowHost, MetaRightText, shadowColor, shadowOpacity, 0f, dualLayer: false);
    }

    private void ApplyCleanOverlayBrushes(AppearanceSettings prefs)
    {
        // Zero feathered scrim box, zero black text: unified white ink + TaskbarTextOutline-aligned tight glyph shadow.
        MetaHost.Background = TransparentBrush;
        MetaHost.BorderBrush = TransparentBrush;
        MetaHost.BorderThickness = ZeroThickness;
        TitleText.Foreground = CleanTitleBrush;
        MetaLeftText.Foreground = CleanMetaBrush;
        MetaRightText.Foreground = CleanMetaBrush;

        float tight = CardLayoutSpec.ResolveGlyphShadowOpacity(_coverBottomLuma);
        bool dualLayer = !prefs.LowMemory;
        float drop = dualLayer ? CardLayoutSpec.ResolveGlyphShadowDropOpacity(tight) : 0f;
        ApplyGlyphShadowSlot(ref _titleShadow, TitleShadowHost, TitleText, GlyphShadowBlackColor, tight, drop, dualLayer);
        ApplyGlyphShadowSlot(ref _metaLeftShadow, MetaLeftShadowHost, MetaLeftText, GlyphShadowBlackColor, tight, drop, dualLayer);
        _metaRightShadow?.Dispose();
        _metaRightShadow = null;
    }

    internal void SetGalleryHasFolders(bool hasFolders)
    {
        if (_galleryHasFolders == hasFolders) return;
        _galleryHasFolders = hasFolders;
        if (!CardLayoutSpec.UsesOverlayInfo(_currentInfoLayout) && Entry is not null)
            ApplyCardLayoutAndBadges(ThemeService.Active.Current);
    }

    internal void SetFocused(bool focused)
    {
        if (_focused == focused) return;
        _focused = focused;
        SyncHoverAndFocusVisuals();
    }

    internal void SetSelected(bool selected)
    {
        if (_selected == selected) return;
        _selected = selected;
        SyncHoverAndFocusVisuals();
    }

    private void SyncHoverAndFocusVisuals()
    {
        var themes = ThemeService.Active;
        bool isLightSurface = themes.IsLightAdaptiveSurface();
        bool isOverlay = CardLayoutSpec.UsesOverlayInfo(_currentInfoLayout);
        bool active = _hovered || _focused;
        var neutralHoverBrush = isLightSurface ? HoverBorderLightBrush : HoverBorderDarkBrush;

        if (isOverlay)
        {
            Tile.Background = ThemeService.Brush("SurfaceBrush");
            if (_selected)
            {
                Tile.BorderBrush = ThemeService.Brush("PrimaryBrush");
                Tile.BorderThickness = SelectedBorderThickness;
            }
            else
            {
                Tile.BorderBrush = active ? neutralHoverBrush : ThemeService.Brush("BorderBrush");
                Tile.BorderThickness = OneThickness;
            }
            Art.BorderThickness = ZeroThickness;
        }
        else
        {
            // Footer ("题注"): cover Art owns the 1px hairline frame; hover fills the whole card subtly; 2px accent is reserved for selection.
            Tile.Background = active
                ? (isLightSurface ? FooterHoverLightBrush : FooterHoverDarkBrush)
                : TransparentBrush;
            if (_selected)
            {
                Tile.BorderBrush = ThemeService.Brush("PrimaryBrush");
                Tile.BorderThickness = SelectedBorderThickness;
            }
            else
            {
                Tile.BorderBrush = TransparentBrush;
                Tile.BorderThickness = ZeroThickness;
            }
            Art.BorderBrush = active ? neutralHoverBrush : ThemeService.Brush("BorderBrush");
            Art.BorderThickness = OneThickness;
        }

        UpdateMetaHostOpacity(active, animate: IsLoaded && themes.Animations);
    }

    private void UpdateMetaHostOpacity(bool active, bool animate)
    {
        bool revealOnHover = CardLayoutSpec.RevealsInfoOnlyOnHover(_currentInfoLayout);
        float target = revealOnHover && !active ? 0f : 1f;
        SetVisualOpacity(MetaHost, target, active, animate);
        if (CardLayoutSpec.UsesFrostedBand(_currentInfoLayout) && BandImage.Visibility == Visibility.Visible)
            SetVisualOpacity(BandImage, target, active, animate);
        if (revealOnHover)
        {
            if (active) ApplyOverlaySurfaceBrushes(ThemeService.Active.Current);
            else ClearGlyphShadows();
        }
    }

    private static void SetVisualOpacity(UIElement element, float target, bool active, bool animate)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        if (!animate)
        {
            visual.StopAnimation("Opacity");
            visual.Opacity = target;
            return;
        }

        var compositor = visual.Compositor;
        using var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f));
        using var anim = compositor.CreateScalarKeyFrameAnimation();
        anim.InsertKeyFrame(1f, target, easing);
        anim.Duration = TimeSpan.FromMilliseconds(active ? 150 : 190);
        visual.StopAnimation("Opacity");
        visual.StartAnimation("Opacity", anim);
    }

    private void ApplyCardLayoutAndBadges(AppearanceSettings prefs)
    {
        WireBandClipHooks();
        var themes = ThemeService.Active;
        var entry = Entry;
        bool isFolder = entry?.Folder is not null;
        bool isOverlay = CardLayoutSpec.UsesOverlayInfo(prefs.CardInfoLayout);
        bool isCleanOverlay = CardLayoutSpec.IsCleanOverlay(prefs.CardInfoLayout);
        bool isLightSurface = themes.IsLightAdaptiveSurface();
        bool themeLight = themes.Mode == ElementTheme.Light;
        int radius = CardLayoutSpec.ComputeTileRadius(prefs.Theme.Radius);
        int innerRadius = Math.Max(4, radius - 1);

        _currentInfoLayout = prefs.CardInfoLayout;
        _showTypeBadge = prefs.CardShowTypeBadge;
        _showSizeBadge = prefs.CardShowSizeBadge;
        _showRatingBadge = prefs.CardShowRatingBadge;

        Tile.CornerRadius = new CornerRadius(radius);
        Art.CornerRadius = new CornerRadius(innerRadius);

        // Subtle stacked-sheet lip marks folders across all modes (FolderIcon has been removed).
        if (CardLayoutSpec.ShowsFolderTopPeek(isFolder, prefs.CardInfoLayout))
        {
            FolderPeek.Background = isLightSurface ? FolderPeekLightBrush : FolderPeekDarkBrush;
            FolderPeek.Visibility = Visibility.Visible;
        }
        else
        {
            FolderPeek.Visibility = Visibility.Collapsed;
        }

        var stretch = prefs.FillPreviews ? Stretch.UniformToFill : Stretch.Uniform;
        PreviewImage.Stretch = stretch;
        StandbyImage.Stretch = stretch;
        BandImage.Stretch = stretch;

        // Crisp typographic scale (folders stay Bold & larger for quick directory scanning).
        int maxLines = CardLayoutSpec.ResolveTitleMaxLines(prefs.CardTitleLines);
        double titleFont = isFolder
            ? CardLayoutSpec.FolderTitleFontSize(prefs.CardDensity)
            : CardLayoutSpec.TitleFontSize(prefs.CardDensity);
        double titleLineHeight = isFolder
            ? CardLayoutSpec.FolderTitleLineHeight(prefs.CardDensity)
            : CardLayoutSpec.TitleLineHeight(prefs.CardDensity);
        double metaFont = isFolder
            ? CardLayoutSpec.FolderMetaFontSize(prefs.CardDensity)
            : CardLayoutSpec.MetaFontSize(prefs.CardDensity);

        TitleText.FontSize = titleFont;
        TitleText.FontWeight = isFolder ? FontWeights.Bold : FontWeights.SemiBold;
        TitleText.LineHeight = titleLineHeight;
        TitleText.MaxLines = maxLines;
        TitleText.TextWrapping = maxLines > 1 ? TextWrapping.Wrap : TextWrapping.NoWrap;
        MetaStack.Spacing = isFolder ? CardLayoutSpec.FolderMetaSpacing(prefs.CardDensity) : CardLayoutSpec.SingleMetaSpacing(prefs.CardDensity);
        MetaRow.MinHeight = isFolder ? CardLayoutSpec.FolderMetaRowMinHeight(prefs.CardDensity) : CardLayoutSpec.SingleMetaRowMinHeight(prefs.CardDensity);
        MetaLeftText.FontSize = metaFont;
        MetaLeftText.FontWeight = isOverlay ? FontWeights.Medium : FontWeights.Normal;
        MetaRightText.FontSize = metaFont;
        MetaRightText.FontWeight = isOverlay ? FontWeights.Medium : FontWeights.Normal;

        if (isCleanOverlay)
        {
            Grid.SetRow(MetaHost, 0);
            MetaHost.HorizontalAlignment = HorizontalAlignment.Left;
            MetaHost.VerticalAlignment = VerticalAlignment.Bottom;
            MetaHost.Height = double.NaN;
            MetaHost.MinHeight = 0;
            MetaHost.Margin = prefs.CardDensity switch
            {
                CardDensity.Compact => CleanOverlayCompactMargin,
                CardDensity.Large => CleanOverlayLargeMargin,
                _ => CleanOverlayStandardMargin
            };
            MetaHost.Padding = CleanOverlayPadding;
            MetaHost.CornerRadius = ZeroCornerRadius;
            MetaStack.VerticalAlignment = VerticalAlignment.Bottom;

            UpdateCoverBandAndLuma(prefs, Cover?.PreviewPath, entry);
            ApplyCleanOverlayBrushes(prefs);
        }
        else if (isOverlay)
        {
            var pad = isFolder
                ? (prefs.CardDensity switch
                {
                    CardDensity.Compact => OverlayFolderCompactPadding,
                    CardDensity.Large => OverlayFolderLargePadding,
                    _ => OverlayFolderPadding
                })
                : (prefs.CardDensity switch
                {
                    CardDensity.Compact => OverlaySingleCompactPadding,
                    CardDensity.Large => OverlaySingleLargePadding,
                    _ => OverlaySinglePadding
                });
            Grid.SetRow(MetaHost, 0);
            MetaHost.HorizontalAlignment = HorizontalAlignment.Stretch;
            MetaHost.VerticalAlignment = VerticalAlignment.Bottom;
            MetaHost.Margin = ZeroThickness;
            MetaHost.Height = double.NaN;
            // Anchor MinHeight to 1 line so single-line cards hug text and 2-line titles grow cleanly.
            MetaHost.MinHeight = CardLayoutSpec.OverlayMetaMinHeight(1, prefs.CardDensity, isFolder, prefs.CardAspectRatio);
            MetaHost.Padding = pad;
            MetaHost.CornerRadius = new CornerRadius(0, 0, innerRadius, innerRadius);
            MetaStack.VerticalAlignment = VerticalAlignment.Bottom;

            UpdateCoverBandAndLuma(prefs, Cover?.PreviewPath, entry);
            ApplyOverlaySurfaceBrushes(prefs);
        }
        else
        {
            ClearFrostedBand();
            ClearGlyphShadows();
            bool useFolderFooter = isFolder || _galleryHasFolders;
            double footerHeight = CardLayoutSpec.MetadataBarHeight(
                prefs.CardInfoLayout, maxLines, prefs.CardDensity, hasFolders: useFolderFooter);
            Grid.SetRow(MetaHost, 1);
            MetaHost.HorizontalAlignment = HorizontalAlignment.Stretch;
            MetaHost.VerticalAlignment = VerticalAlignment.Stretch;
            MetaHost.Margin = ZeroThickness;
            MetaHost.MinHeight = 0;
            MetaHost.Height = footerHeight;
            MetaHost.Padding = isFolder
                ? (prefs.CardDensity switch
                {
                    CardDensity.Compact => FooterFolderCompactPadding,
                    CardDensity.Large => FooterFolderLargePadding,
                    _ => FooterFolderPadding
                })
                : (prefs.CardDensity switch
                {
                    CardDensity.Compact => FooterSingleCompactPadding,
                    CardDensity.Large => FooterSingleLargePadding,
                    _ => FooterSinglePadding
                });
            MetaHost.CornerRadius = ZeroCornerRadius;
            MetaHost.Background = TransparentBrush;
            MetaHost.BorderBrush = TransparentBrush;
            MetaHost.BorderThickness = ZeroThickness;
            MetaStack.VerticalAlignment = VerticalAlignment.Top;

            // Adaptive ink on glass: secondary text always uses adaptive ink x 0.72.
            Brush titleBrush = isLightSurface != themeLight
                ? (isLightSurface ? AdaptiveDarkInkTitleBrush : AdaptiveLightInkTitleBrush)
                : ThemeService.Brush("WallpaperTitleBrush");
            Brush metaBrush = isLightSurface ? FooterDarkInkMetaBrush : FooterLightInkMetaBrush;
            TitleText.Foreground = titleBrush;
            MetaLeftText.Foreground = metaBrush;
            MetaRightText.Foreground = metaBrush;
        }

        UpdateMetadataRow(Cover);
        SyncHoverAndFocusVisuals();
        if (CardLayoutSpec.UsesOverlayInfo(_currentInfoLayout))
            ApplyOverlaySurfaceBrushes(prefs);
        if (CardLayoutSpec.UsesFrostedBand(_currentInfoLayout)) UpdateBandClip();
    }

    private void UpdateMetadataRow(WallpaperInfo? cover)
    {
        var entry = Entry;
        bool isClean = CardLayoutSpec.IsCleanOverlay(_currentInfoLayout);
        if (entry?.Folder is { } folder)
        {
            if (isClean)
            {
                string inline = CardLayoutSpec.FormatFolderMetaInline(folder.ShortCountLabel, _showSizeBadge, entry.DiskSizeLabel, entry.SortBadge);
                MetaLeftText.Text = inline;
                MetaRightText.Text = "";
                MetaLeftText.Visibility = inline.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                MetaRightText.Visibility = Visibility.Collapsed;
                MetaRow.Visibility = inline.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                return;
            }

            string left = folder.ShortCountLabel;
            string right = CardLayoutSpec.FormatFolderMetaRight(_showSizeBadge, entry.DiskSizeLabel, entry.SortBadge);
            MetaLeftText.Text = left;
            MetaRightText.Text = right;
            MetaLeftText.Visibility = left.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            MetaRightText.Visibility = right.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            MetaRow.Visibility = left.Length > 0 || right.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        string typeLabel = CardLayoutSpec.FormatWallpaperTypeLabel(entry?.Wallpaper?.WallpaperType);
        if (isClean)
        {
            string inline = CardLayoutSpec.FormatSingleMetaInline(
                _showTypeBadge,
                typeLabel,
                _showSizeBadge,
                entry?.DiskSizeLabel,
                _showRatingBadge,
                cover?.EffectiveRating ?? WallpaperContentRating.Unknown,
                entry?.SortBadge);
            MetaLeftText.Text = inline;
            MetaRightText.Text = "";
            MetaLeftText.Visibility = inline.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            MetaRightText.Visibility = Visibility.Collapsed;
            MetaRow.Visibility = inline.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        string singleLeft = CardLayoutSpec.FormatSingleMetaLeft(
            _showTypeBadge,
            typeLabel,
            _showSizeBadge,
            entry?.DiskSizeLabel,
            _showRatingBadge,
            cover?.EffectiveRating ?? WallpaperContentRating.Unknown);
        string singleRight = CardLayoutSpec.FormatSingleMetaRight(_showSizeBadge, entry?.SortBadge);

        MetaLeftText.Text = singleLeft;
        MetaRightText.Text = singleRight;
        MetaLeftText.Visibility = singleLeft.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        MetaRightText.Visibility = singleRight.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        MetaRow.Visibility = singleLeft.Length > 0 || singleRight.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateRatingBadge(WallpaperInfo? info) => UpdateMetadataRow(info);
}
