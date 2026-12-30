using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Controls;
using WallArchivist.Services;
using WallArchivist.ViewModels;
using Windows.Foundation;
using Windows.UI;

namespace WallArchivist.Views;

public sealed partial class WallpaperItem
{
    /// <summary>
    /// Per-UI-thread palette of card chrome, frosted band, footer, hover, folder-peek, and
    /// TagOrganizer accent brushes. Owned by <see cref="CleanOverlayBrushHost"/> (1 instance per
    /// <see cref="DispatcherQueue"/>) so 2,000+ virtualized cards share zero static DependencyObjects
    /// and perform zero per-card or per-frame brush allocations.
    /// </summary>
    private sealed class WallpaperItemBrushPalette
    {
        public SolidColorBrush FrostedLightTintBrush { get; } = new(ToWinUiColor(CardLayoutSpec.FrostedLightTint));
        public SolidColorBrush FrostedLightTitleBrush { get; } = new(ToWinUiColor(CardLayoutSpec.FrostedLightTitle));
        public SolidColorBrush FrostedLightMetaBrush { get; } = new(ToWinUiColor(CardLayoutSpec.FrostedLightMeta));
        public SolidColorBrush FrostedLightSolidBrush { get; } = new(ToWinUiColor(CardLayoutSpec.FrostedLightSolidFallback));

        public SolidColorBrush FrostedDarkTintBrush { get; } = new(ToWinUiColor(CardLayoutSpec.FrostedDarkTint));
        public SolidColorBrush FrostedDarkTitleBrush { get; } = new(ToWinUiColor(CardLayoutSpec.FrostedDarkTitle));
        public SolidColorBrush FrostedDarkMetaBrush { get; } = new(ToWinUiColor(CardLayoutSpec.FrostedDarkMeta));
        public SolidColorBrush FrostedDarkSolidBrush { get; } = new(ToWinUiColor(CardLayoutSpec.FrostedDarkSolidFallback));

        public SolidColorBrush FooterDarkInkMetaBrush { get; } = new(ToWinUiColor(CardLayoutSpec.FooterDarkInkMeta));
        public SolidColorBrush FooterLightInkMetaBrush { get; } = new(ToWinUiColor(CardLayoutSpec.FooterLightInkMeta));

        public SolidColorBrush FrostedTopHighlightBrush { get; } = new(ToWinUiColor(CardLayoutSpec.FrostedTopHighlight));
        public SolidColorBrush HoverBorderDarkBrush { get; } = new(ToWinUiColor(CardLayoutSpec.HoverBorderDark));
        public SolidColorBrush HoverBorderLightBrush { get; } = new(ToWinUiColor(CardLayoutSpec.HoverBorderLight));

        public SolidColorBrush FooterHoverDarkBrush { get; } = new(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
        public SolidColorBrush FooterHoverLightBrush { get; } = new(Color.FromArgb(0x0F, 0x00, 0x00, 0x00));
        public SolidColorBrush AdaptiveDarkInkTitleBrush { get; } = new(ToWinUiColor(TextReadabilityMath.DarkInkHeading));
        public SolidColorBrush AdaptiveLightInkTitleBrush { get; } = new(ToWinUiColor(TextReadabilityMath.LightInkHeading));

        public SolidColorBrush FolderPeekDarkBrush { get; } = new(Color.FromArgb(72, 255, 255, 255));
        public SolidColorBrush FolderPeekLightBrush { get; } = new(Color.FromArgb(42, 16, 24, 38));
        public SolidColorBrush TransparentBrush { get; } = new(Microsoft.UI.Colors.Transparent);

        public SolidColorBrush OrganizerDarkBgAccentBrush { get; } = new();
        public SolidColorBrush OrganizerLightBgAccentBrush { get; } = new();

        private bool _hasOrganizerAccent;
        private Color _lastOrganizerSourceAccent;

        public SolidColorBrush ResolveOrganizerAccentBrush(Color accent, bool isLightBackground)
        {
            if (!_hasOrganizerAccent || _lastOrganizerSourceAccent != accent)
            {
                _hasOrganizerAccent = true;
                _lastOrganizerSourceAccent = accent;
                var rgb = new RgbColor(accent.R, accent.G, accent.B);
                var darkRgb = TagOrganizerState.ComputeReadableAccent(rgb, isLightSurface: false);
                var lightRgb = TagOrganizerState.ComputeReadableAccent(rgb, isLightSurface: true);
                WindowMaterialHelper.SetBrushColor(OrganizerDarkBgAccentBrush, Color.FromArgb(255, darkRgb.R, darkRgb.G, darkRgb.B));
                WindowMaterialHelper.SetBrushColor(OrganizerLightBgAccentBrush, Color.FromArgb(255, lightRgb.R, lightRgb.G, lightRgb.B));
            }
            return isLightBackground ? OrganizerLightBgAccentBrush : OrganizerDarkBgAccentBrush;
        }

        public void ResetOrganizerAccent()
        {
            _hasOrganizerAccent = false;
            _lastOrganizerSourceAccent = default;
        }
    }

    /// <summary>
    /// Per-UI-thread cached brush set for CleanOverlay scrims, rating ink tokens, card palette brushes,
    /// and UI-thread hand cursor: exactly 2 shared LinearGradientBrush instances (standard .64 peak and
    /// bright .74 peak), zero per-card brush allocations, and zero static DependencyObjects in C#.
    /// </summary>
    private sealed class CleanOverlayBrushHost
    {
        public LinearGradientBrush CleanStandardCoverScrimBrush { get; }
        public LinearGradientBrush CleanBrightCoverScrimBrush { get; }
        public SolidColorBrush TitleBrush { get; }
        public SolidColorBrush MetaBrush { get; }
        public SolidColorBrush RatingAdultDarkBrush { get; }
        public SolidColorBrush RatingMatureDarkBrush { get; }
        public SolidColorBrush RatingAdultLightBrush { get; }
        public SolidColorBrush RatingMatureLightBrush { get; }
        public WallpaperItemBrushPalette Card { get; }
        private Microsoft.UI.Input.InputCursor? _handCursor;

        public CleanOverlayBrushHost()
        {
            CleanStandardCoverScrimBrush = BuildEasedScrimBrush(CardLayoutSpec.CleanOverlayScrimAlphas);
            CleanBrightCoverScrimBrush = BuildEasedScrimBrush(CardLayoutSpec.CleanOverlayBrightScrimAlphas);
            TitleBrush = new SolidColorBrush(ToWinUiColor(CardLayoutSpec.CleanOverlayTitle));
            MetaBrush = new SolidColorBrush(ToWinUiColor(CardLayoutSpec.CleanOverlayMeta));
            RatingAdultDarkBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0x8A, 0x80));
            RatingMatureDarkBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0xC8, 0x70));
            RatingAdultLightBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0xB3, 0x1B, 0x1B));
            RatingMatureLightBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x8F, 0x4F, 0x00));
            Card = new WallpaperItemBrushPalette();
        }

        public Microsoft.UI.Input.InputCursor GetHandCursor() =>
            _handCursor ??= Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.Hand);

        private static LinearGradientBrush BuildEasedScrimBrush(double[] alphas)
        {
            var tint = CardLayoutSpec.CleanOverlayScrimTint;
            var brush = new LinearGradientBrush
            {
                StartPoint = new Point(0.5, 0),
                EndPoint = new Point(0.5, 1)
            };
            int last = Math.Max(1, alphas.Length - 1);
            for (int i = 0; i < alphas.Length; i++)
            {
                byte a = (byte)Math.Clamp((int)Math.Round(alphas[i] * 255.0), 0, 255);
                brush.GradientStops.Add(new GradientStop
                {
                    Offset = i / (double)last,
                    Color = Color.FromArgb(a, tint.R, tint.G, tint.B)
                });
            }
            return brush;
        }
    }

    private static readonly ConditionalWeakTable<DispatcherQueue, CleanOverlayBrushHost> CleanBrushHosts = new();
    private CleanOverlayBrushHost? _cleanBrushHost;
    private bool _cleanBrushHostIsFallback;

    private CleanOverlayBrushHost GetCleanBrushHost()
    {
        if (_cleanBrushHost is not null)
        {
            if (_cleanBrushHostIsFallback && DispatcherQueue is { } liveDq)
            {
                _cleanBrushHost = CleanBrushHosts.GetValue(liveDq, static _ => new CleanOverlayBrushHost());
                _cleanBrushHostIsFallback = false;
            }
            return _cleanBrushHost;
        }

        var dq = DispatcherQueue;
        if (dq is not null)
        {
            _cleanBrushHost = CleanBrushHosts.GetValue(dq, static _ => new CleanOverlayBrushHost());
            _cleanBrushHostIsFallback = false;
        }
        else
        {
            _cleanBrushHost = new CleanOverlayBrushHost();
            _cleanBrushHostIsFallback = true;
        }
        return _cleanBrushHost;
    }

    private static readonly Color GlyphShadowBlackColor = ToWinUiColor(CardLayoutSpec.GlyphShadowColor);
    private static readonly Color GlyphShadowWhiteColor = ToWinUiColor(CardLayoutSpec.GlyphShadowLightHaloColor);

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

    private static readonly Thickness CleanOverlayCompactPadding = new(10, 18, 10, 8);
    private static readonly Thickness CleanOverlayStandardPadding = new(12, 20, 12, 10);
    private static readonly Thickness CleanOverlayLargePadding = new(14, 22, 14, 12);
    private static readonly CornerRadius ZeroCornerRadius = new(0);

    private readonly record struct CardLayoutStamp(
        CardInfoLayout InfoLayout,
        CardDensity Density,
        CardAspectRatio AspectRatio,
        int TitleLines,
        bool FillPreviews,
        int TileRadius,
        bool IsFolder,
        bool GalleryHasFolders,
        bool HasOrganizerDisplay);

    private CardLayoutStamp? _lastCardLayoutStamp;
    private CardInfoLayout _currentInfoLayout = CardInfoLayout.Footer;
    private bool _galleryHasFolders;
    private bool _showTypeBadge = true;
    private bool _showSizeBadge = true;
    private bool _showRatingBadge = true;
    private bool _focused;
    private bool _selected;
    private bool _locateHighlighted;
    private bool _bandHooksWired;
    private bool _handCursorActive;
    private TagOrganizerCardDisplay? _organizerDisplay;
    private byte? _coverBottomLuma;
    private string? _displayedBandPath;
    private int _lumaGeneration;
    private CancellationTokenSource? _lumaCts;
    private bool _rightShowsRatingToken;
    private MainViewModel? _cachedViewModel;
    private Run? _metaLeftPrefixRun;
    private Run? _metaLeftSizeRun;
    private Run? _metaLeftRatingSepRun;
    private Run? _metaLeftRatingRun;

    private static Color ToWinUiColor(ArgbColor c) => Color.FromArgb(c.A, c.R, c.G, c.B);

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
        Typography.SetNumeralAlignment(MetaLeftText, FontNumeralAlignment.Tabular);
        Typography.SetNumeralAlignment(MetaRightText, FontNumeralAlignment.Tabular);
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

    private void UpdateCoverBandAndLuma(AppearanceSettings prefs, string? path, WallpaperGalleryEntry? boundEntry, bool applyBrushes = true)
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
            if (applyBrushes) ApplyOverlaySurfaceBrushes(prefs);
            return;
        }

        if (!samePath)
        {
            _coverBottomLuma = null;
            if (applyBrushes) ApplyOverlaySurfaceBrushes(prefs);
        }
        else if (_lumaCts is not null)
        {
            // Avoid canceling and restarting an identical in-flight bottom-luma sample when
            // ApplyCardLayoutAndBadges and RefreshPreview run back-to-back during card bind.
            if (applyBrushes) ApplyOverlaySurfaceBrushes(prefs);
            return;
        }
        else if (applyBrushes)
        {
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
        var palette = GetCleanBrushHost().Card;
        CleanScrimHost.Visibility = Visibility.Collapsed;
        CleanScrim.Background = null;
        bool isLightTheme = ThemeService.Active.Mode == ElementTheme.Light;
        bool useSolid = prefs.LowMemory || BandImage.Source is null;

        MetaHost.Background = useSolid
            ? (isLightTheme ? palette.FrostedLightSolidBrush : palette.FrostedDarkSolidBrush)
            : (isLightTheme ? palette.FrostedLightTintBrush : palette.FrostedDarkTintBrush);
        MetaHost.BorderBrush = palette.FrostedTopHighlightBrush;
        MetaHost.BorderThickness = TopHighlightThickness;

        var titleBrush = isLightTheme ? palette.FrostedLightTitleBrush : palette.FrostedDarkTitleBrush;
        var metaBrush = isLightTheme ? palette.FrostedLightMetaBrush : palette.FrostedDarkMetaBrush;
        TitleText.Foreground = titleBrush;
        ApplyOrganizerOrDefaultMetaForeground(metaBrush, isLightBackground: isLightTheme);

        bool revealHidden = _organizerDisplay is null && CardLayoutSpec.RevealsInfoOnlyOnHover(_currentInfoLayout) && !(_hovered || _focused);
        if (useSolid || revealHidden)
        {
            ClearGlyphShadows();
            return;
        }

        Color shadowColor = isLightTheme ? GlyphShadowWhiteColor : GlyphShadowBlackColor;
        float shadowOpacity = CardLayoutSpec.ResolveOverlayGlyphShadowOpacity(_coverBottomLuma, isLightTheme);
        ApplyGlyphShadowSlot(ref _titleShadow, TitleShadowHost, TitleText, shadowColor, shadowOpacity, 0f, GlyphShadowMode.SingleOverlay);
        ApplyGlyphShadowSlot(ref _metaLeftShadow, MetaLeftShadowHost, MetaLeftText, shadowColor, shadowOpacity, 0f, GlyphShadowMode.SingleOverlay);
        ApplyGlyphShadowSlot(ref _metaRightShadow, MetaRightShadowHost, MetaRightText, shadowColor, shadowOpacity, 0f, GlyphShadowMode.SingleOverlay);
    }

    private Brush ResolveCleanOverlayScrimBrush(CleanOverlayBrushHost host)
    {
        // Eased 8-stop cool-neutral #0B0E14 scrim over bottom 45%; adaptive .74 peak when bottom-30% mean luma > 0.62
        // (shadow boost threshold still lives in CardLayoutSpec.BrightCoverShadowBoostThreshold).
        return CardLayoutSpec.UsesBrightCoverScrim(_coverBottomLuma)
            ? host.CleanBrightCoverScrimBrush
            : host.CleanStandardCoverScrimBrush;
    }

    private void ApplyCleanOverlayBrushes(AppearanceSettings prefs)
    {
        var host = GetCleanBrushHost();
        var palette = host.Card;
        CleanScrimHost.Visibility = Visibility.Visible;
        CleanScrim.Background = ResolveCleanOverlayScrimBrush(host);
        MetaHost.Background = palette.TransparentBrush;
        MetaHost.BorderBrush = palette.TransparentBrush;
        MetaHost.BorderThickness = ZeroThickness;
        TitleText.Foreground = host.TitleBrush;
        ApplyOrganizerOrDefaultMetaForeground(host.MetaBrush, isLightBackground: false);

        var (titleTight, metaTight) = CardLayoutSpec.ResolveCleanOverlayShadowOpacities(_coverBottomLuma);
        var mode = prefs.LowMemory ? GlyphShadowMode.DualMicroOffset : GlyphShadowMode.QuadDilatedDrop;
        float titleDrop = mode == GlyphShadowMode.QuadDilatedDrop ? CardLayoutSpec.ResolveGlyphShadowDropOpacity(titleTight) : 0f;
        float metaDrop = mode == GlyphShadowMode.QuadDilatedDrop ? CardLayoutSpec.ResolveGlyphShadowDropOpacity(metaTight) : 0f;
        ApplyGlyphShadowSlot(ref _titleShadow, TitleShadowHost, TitleText, GlyphShadowBlackColor, titleTight, titleDrop, mode);
        ApplyGlyphShadowSlot(ref _metaLeftShadow, MetaLeftShadowHost, MetaLeftText, GlyphShadowBlackColor, metaTight, metaDrop, mode);
        ApplyGlyphShadowSlot(ref _metaRightShadow, MetaRightShadowHost, MetaRightText, GlyphShadowBlackColor, metaTight, metaDrop, mode);
    }

    private SolidColorBrush GetOrganizerAccentBrush(bool isLightBackground) =>
        GetCleanBrushHost().Card.ResolveOrganizerAccentBrush(ThemeService.Active.AccentColor, isLightBackground);

    private void ApplyOrganizerOrDefaultMetaForeground(Brush defaultBrush, bool isLightBackground)
    {
        if (_organizerDisplay is { } org)
        {
            bool useAccent = org.IsPendingRemoval || org.IsBrushHovered || org.IsModified;
            MetaLeftText.Foreground = useAccent ? GetOrganizerAccentBrush(isLightBackground) : defaultBrush;
            MetaLeftText.Opacity = !useAccent && org.IsEmpty ? 0.88 : 1.0;
            MetaRightText.Foreground = defaultBrush;
        }
        else
        {
            MetaLeftText.Foreground = defaultBrush;
            MetaLeftText.Opacity = 1.0;
            if (!_rightShowsRatingToken)
                MetaRightText.Foreground = defaultBrush;
        }
    }

    private void SyncOrganizerFooterGlyphShadow(AppearanceSettings prefs)
    {
        if (!prefs.LowMemory && ThemeService.Active.Mode == ElementTheme.Dark)
        {
            float shadowOpacity = CardLayoutSpec.ResolveOverlayGlyphShadowOpacity((byte)46, isLightTheme: false);
            ApplyGlyphShadowSlot(ref _metaLeftShadow, MetaLeftShadowHost, MetaLeftText, GlyphShadowBlackColor, shadowOpacity, 0f, GlyphShadowMode.SingleOverlay);
        }
        else
        {
            ClearGlyphShadows();
        }
    }

    internal void SetOrganizerDisplay(TagOrganizerCardDisplay? display)
    {
        if (Equals(_organizerDisplay, display)) return;
        _organizerDisplay = display;
        if (Entry is null)
        {
            Art.Opacity = 1.0;
            MetaLeftText.Opacity = 1.0;
            SetHandCursor(false);
            return;
        }

        Art.Opacity = display is { IsPendingRemoval: true } ? 0.55 : 1.0;
        SetHandCursor(display is { IsBrushHovered: true });
        MetaLeftText.FontWeight = display is not null || CardLayoutSpec.UsesOverlayInfo(_currentInfoLayout)
            ? FontWeights.Medium
            : FontWeights.Normal;
        UpdateMetadataRow(Cover);
        SyncHoverAndFocusVisuals(applyOverlayBrushes: false);
        if (CardLayoutSpec.UsesOverlayInfo(_currentInfoLayout))
        {
            ApplyOverlaySurfaceBrushes(ThemeService.Active.Current);
        }
        else
        {
            var palette = GetCleanBrushHost().Card;
            bool isLightSurface = ThemeService.Active.IsLightAdaptiveSurface();
            Brush metaBrush = isLightSurface ? palette.FooterDarkInkMetaBrush : palette.FooterLightInkMetaBrush;
            ApplyOrganizerOrDefaultMetaForeground(metaBrush, isLightBackground: isLightSurface);
            if (display is not null)
                SyncOrganizerFooterGlyphShadow(ThemeService.Active.Current);
            else
                ClearGlyphShadows();
        }
    }

    internal void SetHandCursor(bool hand)
    {
        if (_handCursorActive == hand) return;
        _handCursorActive = hand;
        ProtectedCursor = hand ? GetCleanBrushHost().GetHandCursor() : null;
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

    internal void SetLocateHighlighted(bool highlighted)
    {
        if (_locateHighlighted == highlighted) return;
        _locateHighlighted = highlighted;
        SyncHoverAndFocusVisuals();
    }

    private void SyncHoverAndFocusVisuals(bool applyOverlayBrushes = true)
    {
        var themes = ThemeService.Active;
        var palette = GetCleanBrushHost().Card;
        bool isLightSurface = themes.IsLightAdaptiveSurface();
        bool isOverlay = CardLayoutSpec.UsesOverlayInfo(_currentInfoLayout);
        bool active = _hovered || _focused || _locateHighlighted;
        var neutralHoverBrush = isLightSurface ? palette.HoverBorderLightBrush : palette.HoverBorderDarkBrush;

        bool brushHover = _organizerDisplay is { IsBrushHovered: true };
        bool emphasized = _selected || _locateHighlighted;
        if (isOverlay)
        {
            Tile.Background = ThemeService.Brush("SurfaceBrush");
            if (emphasized)
            {
                Tile.BorderBrush = ThemeService.Brush("PrimaryBrush");
                Tile.BorderThickness = SelectedBorderThickness;
            }
            else if (brushHover)
            {
                Tile.BorderBrush = ThemeService.Brush("PrimaryBrush");
                Tile.BorderThickness = OneThickness;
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
            // Footer ("题注"): cover Art owns the 1px hairline frame; hover fills the whole card subtly; 2px accent is reserved for selection or locate highlight.
            Tile.Background = active
                ? (isLightSurface ? palette.FooterHoverLightBrush : palette.FooterHoverDarkBrush)
                : palette.TransparentBrush;
            if (emphasized)
            {
                Tile.BorderBrush = ThemeService.Brush("PrimaryBrush");
                Tile.BorderThickness = SelectedBorderThickness;
            }
            else
            {
                Tile.BorderBrush = palette.TransparentBrush;
                Tile.BorderThickness = ZeroThickness;
            }
            Art.BorderBrush = brushHover || _locateHighlighted
                ? ThemeService.Brush("PrimaryBrush")
                : (active ? neutralHoverBrush : ThemeService.Brush("BorderBrush"));
            Art.BorderThickness = OneThickness;
        }

        UpdateMetaHostOpacity(active, animate: IsLoaded && themes.Animations, applyOverlayBrushes);
    }

    private void UpdateMetaHostOpacity(bool active, bool animate, bool applyOverlayBrushes = true)
    {
        bool revealOnHover = _organizerDisplay is null && CardLayoutSpec.RevealsInfoOnlyOnHover(_currentInfoLayout);
        float target = revealOnHover && !active ? 0f : 1f;
        SetVisualOpacity(MetaHost, target, active, animate);
        if (CardLayoutSpec.UsesFrostedBand(_currentInfoLayout) && BandImage.Visibility == Visibility.Visible)
            SetVisualOpacity(BandImage, target, active, animate);
        if (revealOnHover)
        {
            if (active)
            {
                if (applyOverlayBrushes) ApplyOverlaySurfaceBrushes(ThemeService.Active.Current);
            }
            else
            {
                ClearGlyphShadows();
            }
        }
    }

    private static readonly ConditionalWeakTable<Compositor, CompositionEasingFunction> HoverOpacityEasings = new();

    private static CompositionEasingFunction GetHoverOpacityEasing(Compositor compositor) =>
        HoverOpacityEasings.GetValue(compositor, static c =>
            c.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f)));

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
        var easing = GetHoverOpacityEasing(compositor);
        using var anim = compositor.CreateScalarKeyFrameAnimation();
        anim.InsertKeyFrame(1f, target, easing);
        anim.Duration = TimeSpan.FromMilliseconds(active ? 150 : 190);
        visual.StopAnimation("Opacity");
        visual.StartAnimation("Opacity", anim);
    }

    private void ApplyCardLayoutAndBadges(AppearanceSettings prefs, bool deferCoverBandToPreview = false)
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

        var layoutStamp = new CardLayoutStamp(
            prefs.CardInfoLayout,
            prefs.CardDensity,
            prefs.CardAspectRatio,
            prefs.CardTitleLines,
            prefs.FillPreviews,
            radius,
            isFolder,
            _galleryHasFolders,
            _organizerDisplay is not null);
        bool layoutGeometryChanged = _lastCardLayoutStamp != layoutStamp;

        // Subtle stacked-sheet lip marks folders across all modes (FolderIcon has been removed).
        var palette = GetCleanBrushHost().Card;
        if (CardLayoutSpec.ShowsFolderTopPeek(isFolder, prefs.CardInfoLayout))
        {
            FolderPeek.Background = isLightSurface ? palette.FolderPeekLightBrush : palette.FolderPeekDarkBrush;
            FolderPeek.Visibility = Visibility.Visible;
        }
        else
        {
            FolderPeek.Visibility = Visibility.Collapsed;
        }

        if (layoutGeometryChanged)
        {
            Tile.CornerRadius = new CornerRadius(radius);
            Art.CornerRadius = new CornerRadius(innerRadius);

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
            MetaLeftText.FontWeight = isOverlay || _organizerDisplay is not null ? FontWeights.Medium : FontWeights.Normal;
            MetaRightText.FontSize = metaFont;
            MetaRightText.FontWeight = isOverlay ? FontWeights.Medium : FontWeights.Normal;
        }

        Art.Opacity = _organizerDisplay is { IsPendingRemoval: true } ? 0.55 : 1.0;

        if (isCleanOverlay)
        {
            if (layoutGeometryChanged)
            {
                Grid.SetRow(MetaHost, 0);
                MetaHost.HorizontalAlignment = HorizontalAlignment.Stretch;
                MetaHost.VerticalAlignment = VerticalAlignment.Bottom;
                MetaHost.Height = double.NaN;
                MetaHost.MinHeight = 0;
                MetaHost.Margin = ZeroThickness;
                MetaHost.Padding = prefs.CardDensity switch
                {
                    CardDensity.Compact => CleanOverlayCompactPadding,
                    CardDensity.Large => CleanOverlayLargePadding,
                    _ => CleanOverlayStandardPadding
                };
                MetaHost.CornerRadius = new CornerRadius(0, 0, innerRadius, innerRadius);
                CleanScrim.CornerRadius = new CornerRadius(0, 0, innerRadius, innerRadius);
                MetaStack.VerticalAlignment = VerticalAlignment.Bottom;
            }

            if (!deferCoverBandToPreview)
                UpdateCoverBandAndLuma(prefs, Cover?.PreviewPath, entry, applyBrushes: false);
        }
        else if (isOverlay)
        {
            CleanScrimHost.Visibility = Visibility.Collapsed;
            CleanScrim.Background = null;
            if (layoutGeometryChanged)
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
            }

            if (!deferCoverBandToPreview)
                UpdateCoverBandAndLuma(prefs, Cover?.PreviewPath, entry, applyBrushes: false);
        }
        else
        {
            CleanScrimHost.Visibility = Visibility.Collapsed;
            CleanScrim.Background = null;
            ClearFrostedBand();
            ClearGlyphShadows();
            if (layoutGeometryChanged)
            {
                int maxLines = CardLayoutSpec.ResolveTitleMaxLines(prefs.CardTitleLines);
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
                MetaHost.Background = palette.TransparentBrush;
                MetaHost.BorderBrush = palette.TransparentBrush;
                MetaHost.BorderThickness = ZeroThickness;
                MetaStack.VerticalAlignment = VerticalAlignment.Top;
            }

            // Adaptive ink on glass: secondary text always uses adaptive ink x 0.72.
            Brush titleBrush = isLightSurface != themeLight
                ? (isLightSurface ? palette.AdaptiveDarkInkTitleBrush : palette.AdaptiveLightInkTitleBrush)
                : ThemeService.Brush("WallpaperTitleBrush");
            Brush metaBrush = isLightSurface ? palette.FooterDarkInkMetaBrush : palette.FooterLightInkMetaBrush;
            TitleText.Foreground = titleBrush;
            ApplyOrganizerOrDefaultMetaForeground(metaBrush, isLightBackground: isLightSurface);
            if (_organizerDisplay is not null)
                SyncOrganizerFooterGlyphShadow(prefs);
        }

        _lastCardLayoutStamp = layoutStamp;

        UpdateMetadataRow(Cover);
        UpdatePinBadge();
        SyncHoverAndFocusVisuals(applyOverlayBrushes: false);
        if (!deferCoverBandToPreview && CardLayoutSpec.UsesOverlayInfo(_currentInfoLayout))
            ApplyOverlaySurfaceBrushes(prefs);
        if (CardLayoutSpec.UsesFrostedBand(_currentInfoLayout)) UpdateBandClip();
    }

    private void UpdatePinBadge()
    {
        PinHost.Visibility = Entry?.IsPinned == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private (Brush Adult, Brush Mature) ResolveRatingInkBrushes()
    {
        var themes = ThemeService.Active;
        if (themes.IsHighContrast)
            return (ThemeService.Brush("RatingAdultInkBrush"), ThemeService.Brush("RatingMatureInkBrush"));

        var host = GetCleanBrushHost();
        bool isLightBackground = !CardLayoutSpec.IsCleanOverlay(_currentInfoLayout)
            && (CardLayoutSpec.UsesOverlayInfo(_currentInfoLayout)
                ? themes.Mode == ElementTheme.Light
                : themes.IsLightAdaptiveSurface());
        return isLightBackground
            ? (host.RatingAdultLightBrush, host.RatingMatureLightBrush)
            : (host.RatingAdultDarkBrush, host.RatingMatureDarkBrush);
    }

    private bool IsSortedByDiskSize()
    {
        _cachedViewModel ??= App.Current.Services.GetService(typeof(MainViewModel)) as MainViewModel;
        return _cachedViewModel?.IsSortedByDiskSize == true;
    }

    private Brush ResolveDefaultMetaBrush()
    {
        var host = GetCleanBrushHost();
        if (CardLayoutSpec.IsCleanOverlay(_currentInfoLayout))
            return host.MetaBrush;
        var palette = host.Card;
        if (CardLayoutSpec.UsesOverlayInfo(_currentInfoLayout))
            return ThemeService.Active.Mode == ElementTheme.Light ? palette.FrostedLightMetaBrush : palette.FrostedDarkMetaBrush;
        return ThemeService.Active.IsLightAdaptiveSurface() ? palette.FooterDarkInkMetaBrush : palette.FooterLightInkMetaBrush;
    }

    private void ResetMetaRightToDefaultInk(Windows.UI.Text.FontWeight? weightOverride = null)
    {
        _rightShowsRatingToken = false;
        MetaRightText.Foreground = ResolveDefaultMetaBrush();
        MetaRightText.FontWeight = weightOverride ?? (CardLayoutSpec.UsesOverlayInfo(_currentInfoLayout) ? FontWeights.Medium : FontWeights.Normal);
    }

    private void UpdateMetadataRow(WallpaperInfo? cover)
    {
        var entry = Entry;
        if (_organizerDisplay is { } org)
        {
            ResetMetaRightToDefaultInk();
            string orgText = org.IsPendingRemoval
                ? TagOrganizerState.FormatPendingRemovalMeta(org.PendingRemovalLabel ?? "", org.PendingRemovalWasRemoved)
                : (org.IsBrushHovered && !string.IsNullOrEmpty(org.BrushHoverLabel)
                    ? TagOrganizerState.FormatBrushHoverMeta(org.BrushHoverLabel)
                    : org.DimensionText);
            MetaLeftText.Text = orgText;
            MetaRightText.Text = "";
            MetaLeftText.Visibility = Visibility.Visible;
            MetaRightText.Visibility = Visibility.Collapsed;
            MetaRow.Visibility = Visibility.Visible;
            InvalidateGlyphShadowContent();
            return;
        }
        bool isClean = CardLayoutSpec.IsCleanOverlay(_currentInfoLayout);
        if (entry?.Folder is { } folder)
        {
            ResetMetaRightToDefaultInk();
            if (isClean)
            {
                string inline = CardLayoutSpec.FormatFolderMetaInline(folder.ShortCountLabel, _showSizeBadge, entry.DiskSizeLabel, entry.SortBadge);
                MetaLeftText.Text = inline;
                MetaRightText.Text = "";
                MetaLeftText.Visibility = inline.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                MetaRightText.Visibility = Visibility.Collapsed;
                MetaRow.Visibility = inline.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                InvalidateGlyphShadowContent();
                return;
            }

            string left = folder.ShortCountLabel;
            string right = CardLayoutSpec.FormatFolderMetaRight(_showSizeBadge, entry.DiskSizeLabel, entry.SortBadge);
            MetaLeftText.Text = left;
            MetaRightText.Text = right;
            MetaLeftText.Visibility = left.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            MetaRightText.Visibility = right.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            MetaRow.Visibility = left.Length > 0 || right.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            InvalidateGlyphShadowContent();
            return;
        }

        string typeLabel = CardLayoutSpec.FormatWallpaperTypeLabel(entry?.Wallpaper?.WallpaperType);
        var slots = CardLayoutSpec.ResolveSingleCardMetaSlots(
            _showTypeBadge,
            typeLabel,
            _showSizeBadge,
            entry?.DiskSizeLabel,
            _showRatingBadge,
            cover?.EffectiveArchiveRating ?? ArchiveRating.Unknown,
            entry?.SortBadge,
            IsSortedByDiskSize());

        var (adultBrush, matureBrush) = ResolveRatingInkBrushes();
        ApplySingleCardLeftMeta(slots, adultBrush, matureBrush);
        ApplySingleCardRightMeta(slots, adultBrush, matureBrush);
        MetaRow.Visibility = slots.HasLeft || slots.HasRight ? Visibility.Visible : Visibility.Collapsed;
        InvalidateGlyphShadowContent();
    }

    private void ApplySingleCardLeftMeta(
        CardLayoutSpec.SingleCardMetaSlots slots,
        Brush adultBrush,
        Brush matureBrush)
    {
        if (!slots.HasLeft)
        {
            MetaLeftText.Text = "";
            MetaLeftText.Visibility = Visibility.Collapsed;
            return;
        }

        if (!slots.BoldSize && !slots.TrailingLeftRating.HasValue)
        {
            MetaLeftText.Text = slots.TypeToken.Length > 0 && slots.SizeToken.Length > 0
                ? $"{slots.TypeToken} · {slots.SizeToken}"
                : (slots.TypeToken.Length > 0 ? slots.TypeToken : slots.SizeToken);
            MetaLeftText.Visibility = Visibility.Visible;
            return;
        }

        _metaLeftPrefixRun ??= new Run();
        _metaLeftSizeRun ??= new Run();
        _metaLeftRatingSepRun ??= new Run();
        _metaLeftRatingRun ??= new Run();

        if (MetaLeftText.Inlines.Count != 4 || !ReferenceEquals(MetaLeftText.Inlines[0], _metaLeftPrefixRun))
        {
            MetaLeftText.Inlines.Clear();
            MetaLeftText.Inlines.Add(_metaLeftPrefixRun);
            MetaLeftText.Inlines.Add(_metaLeftSizeRun);
            MetaLeftText.Inlines.Add(_metaLeftRatingSepRun);
            MetaLeftText.Inlines.Add(_metaLeftRatingRun);
        }

        _metaLeftPrefixRun.Text = slots.TypeToken.Length > 0
            ? (slots.SizeToken.Length > 0 ? $"{slots.TypeToken} · " : slots.TypeToken)
            : "";
        _metaLeftSizeRun.Text = slots.SizeToken;
        _metaLeftSizeRun.FontWeight = slots.BoldSize ? FontWeights.SemiBold : MetaLeftText.FontWeight;

        if (slots.TrailingLeftRating.HasValue)
        {
            bool hasBefore = slots.TypeToken.Length > 0 || slots.SizeToken.Length > 0;
            _metaLeftRatingSepRun.Text = hasBefore ? " · " : "";
            _metaLeftRatingRun.Text = slots.TrailingLeftRating.Label;
            _metaLeftRatingRun.FontWeight = FontWeights.SemiBold;
            _metaLeftRatingRun.Foreground = slots.TrailingLeftRating.Tone == RatingInkTone.Adult ? adultBrush : matureBrush;
        }
        else
        {
            _metaLeftRatingSepRun.Text = "";
            _metaLeftRatingRun.Text = "";
        }

        MetaLeftText.Visibility = Visibility.Visible;
    }

    private void ApplySingleCardRightMeta(
        CardLayoutSpec.SingleCardMetaSlots slots,
        Brush adultBrush,
        Brush matureBrush)
    {
        if (slots.RightRating.HasValue)
        {
            _rightShowsRatingToken = true;
            CardMetricSlot.ApplyRatingToken(MetaRightText, slots.RightRating, adultBrush, matureBrush);
            return;
        }

        if (slots.RightSortBadge.Length > 0)
        {
            ResetMetaRightToDefaultInk(FontWeights.SemiBold);
            MetaRightText.Text = slots.RightSortBadge;
            MetaRightText.Visibility = Visibility.Visible;
            return;
        }

        ResetMetaRightToDefaultInk();
        MetaRightText.Text = "";
        MetaRightText.Visibility = Visibility.Collapsed;
    }

    internal void RefreshRatingBadge() => UpdateRatingBadge(Cover ?? Entry?.Wallpaper);

    private void UpdateRatingBadge(WallpaperInfo? info)
    {
        UpdateMetadataRow(info);
        if (CanMutateVisuals && CardLayoutSpec.UsesOverlayInfo(_currentInfoLayout))
            ApplyOverlaySurfaceBrushes(ThemeService.Active.Current);
    }
}
