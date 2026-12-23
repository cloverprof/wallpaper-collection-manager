using System.Numerics;
using Microsoft.UI.Composition;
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
    private static readonly SolidColorBrush OverlayTitleBrush = new(Color.FromArgb(248, 246, 249, 253));
    private static readonly SolidColorBrush OverlayMetaBrush = new(Color.FromArgb(218, 210, 220, 236));
    private static readonly SolidColorBrush OverlayFolderIconBrush = new(Color.FromArgb(236, 166, 206, 255));
    private static readonly SolidColorBrush OverlayChipBrush = new(Color.FromArgb(92, 10, 15, 24));
    private static readonly SolidColorBrush OverlayChipTextBrush = new(Color.FromArgb(232, 232, 238, 248));
    private static readonly SolidColorBrush FooterChipDarkBrush = new(Color.FromArgb(32, 255, 255, 255));
    private static readonly SolidColorBrush FooterChipLightBrush = new(Color.FromArgb(18, 0, 0, 0));
    private static readonly SolidColorBrush FolderPeekDarkBrush = new(Color.FromArgb(72, 255, 255, 255));
    private static readonly SolidColorBrush FolderPeekDarkBorderBrush = new(Color.FromArgb(108, 255, 255, 255));
    private static readonly SolidColorBrush FolderPeekLightBrush = new(Color.FromArgb(42, 16, 24, 38));
    private static readonly SolidColorBrush FolderPeekLightBorderBrush = new(Color.FromArgb(72, 16, 24, 38));
    private static readonly SolidColorBrush R18PillBackgroundBrush = new(Color.FromArgb(204, 128, 26, 36));
    private static readonly SolidColorBrush R18PillBorderBrush = new(Color.FromArgb(74, 255, 255, 255));
    private static readonly SolidColorBrush TransparentBrush = new(Microsoft.UI.Colors.Transparent);
    private static readonly Thickness FooterDividerThickness = new(0, 1, 0, 0);
    private static readonly Thickness ZeroThickness = new(0);
    private static readonly Thickness OverlayMetaPadding = new(9, 28, 9, 8);
    private static readonly Thickness OverlayMetaCompactPadding = new(8, 24, 8, 7);
    private static readonly Thickness FooterMetaPadding = new(9, 6, 9, 7);
    private static readonly Thickness FooterMetaCompactPadding = new(8, 5, 8, 6);

    private CardInfoLayout _currentInfoLayout = CardInfoLayout.Overlay;
    private bool _showRatingBadge = true;
    private bool _focused;

    private static LinearGradientBrush CreateOverlayScrimBrush()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1)
        };
        // Gentle transparent lead-in keeps faces clear while anchoring WCAG AAA contrast behind bright covers.
        brush.GradientStops.Add(new GradientStop { Offset = 0.00, Color = Color.FromArgb(0, 7, 11, 18) });
        brush.GradientStops.Add(new GradientStop { Offset = 0.24, Color = Color.FromArgb(62, 7, 11, 18) });
        brush.GradientStops.Add(new GradientStop { Offset = 0.56, Color = Color.FromArgb(168, 7, 11, 18) });
        brush.GradientStops.Add(new GradientStop { Offset = 0.84, Color = Color.FromArgb(224, 7, 11, 18) });
        brush.GradientStops.Add(new GradientStop { Offset = 1.00, Color = Color.FromArgb(242, 7, 11, 18) });
        return brush;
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
        var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f));
        var anim = compositor.CreateScalarKeyFrameAnimation();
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

        // Subtle stacked-sheet lip marks folders even in Overlay/Minimal without cluttering artwork.
        if (CardLayoutSpec.ShowsFolderTopPeek(isFolder, prefs.CardInfoLayout))
        {
            FolderPeek.Background = isLight ? FolderPeekLightBrush : FolderPeekDarkBrush;
            FolderPeek.BorderBrush = isLight ? FolderPeekLightBorderBrush : FolderPeekDarkBorderBrush;
            FolderPeek.Visibility = Visibility.Visible;
        }
        else
        {
            FolderPeek.Visibility = Visibility.Collapsed;
        }

        var stretch = prefs.FillPreviews ? Stretch.UniformToFill : Stretch.Uniform;
        PreviewImage.Stretch = stretch;
        StandbyImage.Stretch = stretch;

        // Title lines and crisp type scale.
        int maxLines = CardLayoutSpec.ResolveTitleMaxLines(prefs.CardTitleLines);
        double titleFont = CardLayoutSpec.TitleFontSize(prefs.CardDensity);
        double titleLineHeight = CardLayoutSpec.TitleLineHeight(prefs.CardDensity);
        double metaFont = CardLayoutSpec.MetaFontSize(prefs.CardDensity);

        TitleText.FontSize = titleFont;
        TitleText.LineHeight = titleLineHeight;
        TitleText.MaxLines = maxLines;
        TitleText.TextWrapping = maxLines > 1 ? TextWrapping.Wrap : TextWrapping.NoWrap;
        FolderCountText.FontSize = metaFont;
        FolderIcon.FontSize = metaFont;
        TypeBadgeText.FontSize = Math.Max(10.0, metaFont - 0.5);
        SizeBadgeText.FontSize = Math.Max(10.0, metaFont - 0.5);

        // Reposition the single MetaHost between Overlay/Minimal (Row 0 bottom) and Footer (Row 1).
        if (isOverlay)
        {
            Grid.SetRow(MetaHost, 0);
            MetaHost.VerticalAlignment = VerticalAlignment.Bottom;
            MetaHost.Height = double.NaN;
            MetaHost.Padding = isCompact ? OverlayMetaCompactPadding : OverlayMetaPadding;
            MetaHost.CornerRadius = new CornerRadius(0, 0, innerRadius, innerRadius);
            MetaHost.Background = OverlayScrimBrush;
            MetaHost.BorderBrush = TransparentBrush;
            MetaHost.BorderThickness = ZeroThickness;

            TitleText.Foreground = OverlayTitleBrush;
            FolderCountText.Foreground = OverlayMetaBrush;
            FolderIcon.Foreground = OverlayFolderIconBrush;
            TypeBadge.Background = OverlayChipBrush;
            TypeBadgeText.Foreground = OverlayChipTextBrush;
            SizeBadge.Background = OverlayChipBrush;
            SizeBadgeText.Foreground = OverlayChipTextBrush;
            MetaStack.VerticalAlignment = VerticalAlignment.Bottom;
        }
        else
        {
            double footerHeight = CardLayoutSpec.MetadataBarHeight(prefs.CardInfoLayout, maxLines, prefs.CardDensity);
            Grid.SetRow(MetaHost, 1);
            MetaHost.VerticalAlignment = VerticalAlignment.Stretch;
            MetaHost.Height = footerHeight;
            MetaHost.Padding = isCompact ? FooterMetaCompactPadding : FooterMetaPadding;
            MetaHost.CornerRadius = new CornerRadius(0, 0, innerRadius, innerRadius);
            MetaHost.Background = ThemeService.Brush("SurfaceBrush");
            MetaHost.BorderBrush = ThemeService.Brush("BorderBrush");
            MetaHost.BorderThickness = FooterDividerThickness;

            var secondaryBrush = ThemeService.Brush("TextSecondaryBrush");
            var chipBrush = isLight ? FooterChipLightBrush : FooterChipDarkBrush;
            TitleText.Foreground = ThemeService.Brush("WallpaperTitleBrush");
            FolderCountText.Foreground = secondaryBrush;
            FolderIcon.Foreground = ThemeService.Brush("PrimaryBrush");
            TypeBadge.Background = chipBrush;
            TypeBadgeText.Foreground = secondaryBrush;
            SizeBadge.Background = chipBrush;
            SizeBadgeText.Foreground = secondaryBrush;
            MetaStack.VerticalAlignment = VerticalAlignment.Center;
        }

        // Restrained R18 badge styling (top-left only when enabled & mature).
        R18Badge.Background = R18PillBackgroundBrush;
        R18Badge.BorderBrush = R18PillBorderBrush;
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
