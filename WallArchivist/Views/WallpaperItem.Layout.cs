using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using Windows.Foundation;
using Windows.UI;

namespace WallArchivist.Views;

public sealed partial class WallpaperItem
{
    // Shared immutable-style brushes reused across all 2,000+ virtualized cards (0 per-card allocations, 0 backdrop blur).
    private static readonly LinearGradientBrush OverlayScrimBrush = CreateOverlayScrimBrush();
    private static readonly LinearGradientBrush OverlayFolderScrimBrush = CreateOverlayFolderScrimBrush();
    private static readonly SolidColorBrush OverlayTitleBrush = new(Color.FromArgb(248, 246, 249, 253));
    private static readonly SolidColorBrush OverlayMetaBrush = new(Color.FromArgb(218, 210, 220, 236));
    private static readonly SolidColorBrush OverlayFolderMetaBrush = new(Color.FromArgb(234, 224, 234, 248));
    private static readonly SolidColorBrush OverlayFolderIconBrush = new(Color.FromArgb(242, 174, 212, 255));
    private static readonly SolidColorBrush FolderPeekDarkBrush = new(Color.FromArgb(72, 255, 255, 255));
    private static readonly SolidColorBrush FolderPeekLightBrush = new(Color.FromArgb(42, 16, 24, 38));
    private static readonly SolidColorBrush R18PillBackgroundBrush = new(Color.FromArgb(184, 10, 15, 24));
    private static readonly SolidColorBrush TransparentBrush = new(Microsoft.UI.Colors.Transparent);
    private static readonly Thickness FooterDividerThickness = new(0, 1, 0, 0);
    private static readonly Thickness ZeroThickness = new(0);
    private static readonly Thickness OverlayMetaPadding = new(9, 28, 9, 8);
    private static readonly Thickness OverlayMetaCompactPadding = new(8, 24, 8, 7);
    private static readonly Thickness OverlayFolderMetaCompactPadding = CreateOverlayFolderPadding(CardDensity.Compact, 8, CardAspectRatio.Square);
    private static readonly Thickness OverlayFolderMetaPadding = CreateOverlayFolderPadding(CardDensity.Standard, 9, CardAspectRatio.Square);
    private static readonly Thickness OverlayFolderMetaLargePadding = CreateOverlayFolderPadding(CardDensity.Large, 9, CardAspectRatio.Square);
    private static readonly Thickness OverlayFolderMetaWideCompactPadding = CreateOverlayFolderPadding(CardDensity.Compact, 8, CardAspectRatio.Widescreen);
    private static readonly Thickness OverlayFolderMetaWidePadding = CreateOverlayFolderPadding(CardDensity.Standard, 9, CardAspectRatio.Widescreen);
    private static readonly Thickness OverlayFolderMetaWideLargePadding = CreateOverlayFolderPadding(CardDensity.Large, 9, CardAspectRatio.Widescreen);
    private static readonly Thickness FooterMetaPadding = new(9, 6, 9, 7);
    private static readonly Thickness FooterMetaCompactPadding = new(8, 5, 8, 6);
    private static readonly Thickness FooterFolderMetaCompactPadding = CreateFooterFolderPadding(CardDensity.Compact, 8);
    private static readonly Thickness FooterFolderMetaPadding = CreateFooterFolderPadding(CardDensity.Standard, 9);
    private static readonly Thickness FooterFolderMetaLargePadding = CreateFooterFolderPadding(CardDensity.Large, 9);

    private CardInfoLayout _currentInfoLayout = CardInfoLayout.Overlay;
    private bool _galleryHasFolders;
    private bool _showRatingBadge = true;
    private bool _focused;

    private static Thickness CreateOverlayFolderPadding(CardDensity density, double horizontal, CardAspectRatio aspect)
    {
        var (top, bottom) = CardLayoutSpec.FolderOverlayPadding(density, aspect);
        return new Thickness(horizontal, top, horizontal, bottom);
    }

    private static Thickness CreateFooterFolderPadding(CardDensity density, double horizontal)
    {
        var (top, bottom) = CardLayoutSpec.FolderFooterPadding(density);
        return new Thickness(horizontal, top, horizontal, bottom);
    }

    private static LinearGradientBrush CreateOverlayScrimBrush()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1)
        };
        // Balanced 4-stop curve anchors crisp first-line readability without creating a heavy black bottom block.
        brush.GradientStops.Add(new GradientStop { Offset = 0.00, Color = Color.FromArgb(0, 7, 11, 18) });
        brush.GradientStops.Add(new GradientStop { Offset = 0.30, Color = Color.FromArgb(120, 7, 11, 18) });
        brush.GradientStops.Add(new GradientStop { Offset = 0.55, Color = Color.FromArgb(178, 7, 11, 18) });
        brush.GradientStops.Add(new GradientStop { Offset = 1.00, Color = Color.FromArgb(208, 7, 11, 18) });
        return brush;
    }

    private static LinearGradientBrush CreateOverlayFolderScrimBrush()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1)
        };
        // Earlier 0.22 anchor guarantees strong contrast even on the top line of bold folder titles over bright art.
        brush.GradientStops.Add(new GradientStop { Offset = 0.00, Color = Color.FromArgb(0, 7, 11, 18) });
        brush.GradientStops.Add(new GradientStop { Offset = 0.22, Color = Color.FromArgb(144, 7, 11, 18) });
        brush.GradientStops.Add(new GradientStop { Offset = 0.52, Color = Color.FromArgb(198, 7, 11, 18) });
        brush.GradientStops.Add(new GradientStop { Offset = 1.00, Color = Color.FromArgb(224, 7, 11, 18) });
        return brush;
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

    private void SyncHoverAndFocusVisuals()
    {
        bool active = _hovered || _focused;
        Tile.BorderBrush = ThemeService.Brush(active ? "PrimaryBrush" : "BorderBrush");
        UpdateMetaHostOpacity(active, animate: IsLoaded && ThemeService.Active.Animations);
    }

    private void UpdateMetaHostOpacity(bool active, bool animate)
    {
        float target = CardLayoutSpec.RevealsInfoOnlyOnHover(_currentInfoLayout) && !active ? 0f : 1f;
        var visual = ElementCompositionPreview.GetElementVisual(MetaHost);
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
        var entry = Entry;
        bool isFolder = entry?.Folder is not null;
        bool isCompact = prefs.CardDensity == CardDensity.Compact;
        bool isOverlay = CardLayoutSpec.UsesOverlayInfo(prefs.CardInfoLayout);
        bool isLight = ThemeService.Active.Mode == ElementTheme.Light;
        int radius = CardLayoutSpec.ComputeTileRadius(prefs.Theme.Radius);
        int innerRadius = Math.Max(4, radius - 1);

        _currentInfoLayout = prefs.CardInfoLayout;
        _showRatingBadge = prefs.CardShowRatingBadge;

        Tile.CornerRadius = new CornerRadius(radius);
        Art.CornerRadius = isOverlay
            ? new CornerRadius(innerRadius)
            : new CornerRadius(innerRadius, innerRadius, 0, 0);

        // Subtle borderless stacked-sheet lip marks folders even in Overlay/Minimal without cluttering artwork.
        if (CardLayoutSpec.ShowsFolderTopPeek(isFolder, prefs.CardInfoLayout))
        {
            FolderPeek.Background = isLight ? FolderPeekLightBrush : FolderPeekDarkBrush;
            FolderPeek.Visibility = Visibility.Visible;
        }
        else
        {
            FolderPeek.Visibility = Visibility.Collapsed;
        }

        var stretch = prefs.FillPreviews ? Stretch.UniformToFill : Stretch.Uniform;
        PreviewImage.Stretch = stretch;
        StandbyImage.Stretch = stretch;

        // Title lines and crisp type scale (folders use a stronger, more scannable typographic hierarchy).
        int maxLines = CardLayoutSpec.ResolveTitleMaxLines(prefs.CardTitleLines);
        double titleFont = isFolder
            ? CardLayoutSpec.FolderTitleFontSize(prefs.CardDensity)
            : CardLayoutSpec.TitleFontSize(prefs.CardDensity);
        double titleLineHeight = isFolder
            ? CardLayoutSpec.FolderTitleLineHeight(prefs.CardDensity)
            : CardLayoutSpec.TitleLineHeight(prefs.CardDensity);
        double metaFont = CardLayoutSpec.MetaFontSize(prefs.CardDensity);
        double folderMetaFont = CardLayoutSpec.FolderMetaFontSize(prefs.CardDensity);

        TitleText.FontSize = titleFont;
        TitleText.FontWeight = isFolder ? FontWeights.Bold : FontWeights.SemiBold;
        TitleText.LineHeight = titleLineHeight;
        TitleText.MaxLines = maxLines;
        TitleText.TextWrapping = maxLines > 1 ? TextWrapping.Wrap : TextWrapping.NoWrap;
        MetaStack.Spacing = isFolder ? CardLayoutSpec.FolderMetaSpacing(prefs.CardDensity) : 3.0;
        MetaRow.MinHeight = isFolder ? CardLayoutSpec.FolderMetaRowMinHeight(prefs.CardDensity) : 16.0;
        FolderCountText.FontSize = folderMetaFont;
        FolderIcon.FontSize = folderMetaFont;
        TypeBadgeText.FontSize = Math.Max(10.0, metaFont - 0.5);
        SizeBadgeText.FontSize = Math.Max(10.0, metaFont - 0.5);

        // Reposition the single MetaHost between Overlay/Minimal (Row 0 bottom) and Footer (Row 1).
        if (isOverlay)
        {
            var pad = isFolder
                ? ((prefs.CardDensity, prefs.CardAspectRatio) switch
                {
                    (CardDensity.Compact, CardAspectRatio.Widescreen) => OverlayFolderMetaWideCompactPadding,
                    (CardDensity.Standard, CardAspectRatio.Widescreen) => OverlayFolderMetaWidePadding,
                    (CardDensity.Large, CardAspectRatio.Widescreen) => OverlayFolderMetaWideLargePadding,
                    (CardDensity.Compact, _) => OverlayFolderMetaCompactPadding,
                    (CardDensity.Large, _) => OverlayFolderMetaLargePadding,
                    _ => OverlayFolderMetaPadding
                })
                : (isCompact ? OverlayMetaCompactPadding : OverlayMetaPadding);
            Grid.SetRow(MetaHost, 0);
            MetaHost.VerticalAlignment = VerticalAlignment.Bottom;
            MetaHost.Height = double.NaN;
            // Fixed band height locks every card's scrim horizon onto one clean row datum.
            MetaHost.MinHeight = CardLayoutSpec.OverlayMetaMinHeight(maxLines, prefs.CardDensity, isFolder, prefs.CardAspectRatio);
            MetaHost.Padding = pad;
            MetaHost.CornerRadius = new CornerRadius(0, 0, innerRadius, innerRadius);
            MetaHost.Background = isFolder ? OverlayFolderScrimBrush : OverlayScrimBrush;
            MetaHost.BorderBrush = TransparentBrush;
            MetaHost.BorderThickness = ZeroThickness;

            TitleText.Foreground = OverlayTitleBrush;
            FolderCountText.Foreground = isFolder ? OverlayFolderMetaBrush : OverlayMetaBrush;
            FolderIcon.Foreground = OverlayFolderIconBrush;
            TypeBadge.Background = TransparentBrush;
            TypeBadgeText.Foreground = OverlayMetaBrush;
            SizeBadge.Background = TransparentBrush;
            SizeBadgeText.Foreground = OverlayMetaBrush;
            MetaStack.VerticalAlignment = VerticalAlignment.Bottom;
        }
        else
        {
            bool useFolderFooter = isFolder || _galleryHasFolders;
            double footerHeight = CardLayoutSpec.MetadataBarHeight(
                prefs.CardInfoLayout, maxLines, prefs.CardDensity, hasFolders: useFolderFooter);
            Grid.SetRow(MetaHost, 1);
            MetaHost.VerticalAlignment = VerticalAlignment.Stretch;
            MetaHost.MinHeight = 0;
            MetaHost.Height = footerHeight;
            MetaHost.Padding = isFolder
                ? (prefs.CardDensity switch
                {
                    CardDensity.Compact => FooterFolderMetaCompactPadding,
                    CardDensity.Large => FooterFolderMetaLargePadding,
                    _ => FooterFolderMetaPadding
                })
                : (isCompact ? FooterMetaCompactPadding : FooterMetaPadding);
            MetaHost.CornerRadius = new CornerRadius(0, 0, innerRadius, innerRadius);
            MetaHost.Background = ThemeService.Brush("SurfaceBrush");
            MetaHost.BorderBrush = ThemeService.Brush("BorderBrush");
            MetaHost.BorderThickness = FooterDividerThickness;

            var secondaryBrush = ThemeService.Brush("TextSecondaryBrush");
            TitleText.Foreground = ThemeService.Brush("WallpaperTitleBrush");
            FolderCountText.Foreground = secondaryBrush;
            FolderIcon.Foreground = ThemeService.Brush("PrimaryBrush");
            TypeBadge.Background = TransparentBrush;
            TypeBadgeText.Foreground = secondaryBrush;
            SizeBadge.Background = TransparentBrush;
            SizeBadgeText.Foreground = secondaryBrush;
            MetaStack.VerticalAlignment = VerticalAlignment.Center;
        }

        // Neutral R18 micro-badge (top-left only when enabled & mature).
        R18Badge.Background = R18PillBackgroundBrush;
        R18Badge.BorderBrush = TransparentBrush;
        R18Badge.BorderThickness = ZeroThickness;
        UpdateRatingBadge(Cover);

        // Quiet bottom-row metadata (zero collisions with baked-in "4K HDR" top-corner art).
        string typeLabel = isFolder ? "" : CardLayoutSpec.FormatWallpaperTypeLabel(entry?.Wallpaper?.WallpaperType);
        bool showType = CardLayoutSpec.IsBadgeVisible(prefs.CardShowTypeBadge, typeLabel);
        TypeBadgeText.Text = typeLabel;
        TypeBadge.Visibility = showType ? Visibility.Visible : Visibility.Collapsed;

        bool showSize = CardLayoutSpec.IsBadgeVisible(prefs.CardShowSizeBadge, entry?.SizeBadge);
        SizeBadgeText.Text = entry?.SizeBadge ?? "";
        SizeBadge.Visibility = showSize ? Visibility.Visible : Visibility.Collapsed;

        bool showFolderInfo = isFolder && !string.IsNullOrWhiteSpace(entry?.Folder?.CountLabel);
        FolderIcon.Visibility = FolderCountText.Visibility = showFolderInfo ? Visibility.Visible : Visibility.Collapsed;

        MetaRow.Visibility = showFolderInfo || showType || showSize ? Visibility.Visible : Visibility.Collapsed;

        // Avoid sticking Minimal cards open or leaving stale hover borders after recycle.
        bool active = _hovered || _focused;
        Tile.BorderBrush = ThemeService.Brush(active ? "PrimaryBrush" : "BorderBrush");
        UpdateMetaHostOpacity(active, animate: false);
    }

    private void UpdateRatingBadge(WallpaperInfo? info)
    {
        bool show = _showRatingBadge && info?.EffectiveRating == WallpaperContentRating.Mature;
        R18Badge.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }
}
