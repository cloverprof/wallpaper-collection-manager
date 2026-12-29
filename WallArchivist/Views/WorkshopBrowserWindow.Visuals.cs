using System.Numerics;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
    private static readonly SolidColorBrush HoverBorderDarkBrush = new(WindowMaterialHelper.ToWinUiColor(CardLayoutSpec.HoverBorderDark));
    private static readonly SolidColorBrush HoverBorderLightBrush = new(WindowMaterialHelper.ToWinUiColor(CardLayoutSpec.HoverBorderLight));
    private readonly SolidColorBrush CoverBadgeBgBrush = new(Windows.UI.Color.FromArgb(0xB3, 0x0A, 0x0F, 0x18));
    private readonly SolidColorBrush CoverBadgeTextBrush = new(Windows.UI.Color.FromArgb(0xFF, 0xF2, 0xF6, 0xFC));
    private readonly SolidColorBrush QuickActionBgBrush = new(Windows.UI.Color.FromArgb(0xCC, 0x0B, 0x10, 0x1A));
    private readonly SolidColorBrush QuickActionBorderBrush = new(Windows.UI.Color.FromArgb(0x4D, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush InstalledCheckBrush = new(Windows.UI.Color.FromArgb(0xFF, 0x6C, 0xCB, 0x5F));
    private static readonly Thickness CardZeroThickness = new(0);
    private static readonly Thickness CardOneThickness = new(1);
    private static readonly Thickness CardTwoThickness = new(2);

    private readonly SolidColorBrush _raisedBrush = new();
    private readonly SolidColorBrush _veilBrush = new();
    private readonly SolidColorBrush _captionPlate = new();
    private readonly SolidColorBrush _badgeFgBrush = new();
    private readonly LinearGradientBrush _captionScrimBrush = new()
    {
        StartPoint = new(0.5, 0),
        EndPoint = new(0.5, 1),
        GradientStops =
        {
            new GradientStop { Offset = 0, Color = Windows.UI.Color.FromArgb(0x8A, 0x08, 0x0D, 0x16) },
            new GradientStop { Offset = 1, Color = Windows.UI.Color.FromArgb(0xB8, 0x08, 0x0D, 0x16) }
        }
    };
    private bool _isLightPalette;
    private bool _isCompactDensity;
    private readonly LinearGradientBrush _frost = new()
    {
        StartPoint = new(0, 0),
        EndPoint = new(1, 0.85),
        GradientStops =
        {
            new GradientStop { Offset = 0 },
            new GradientStop { Offset = 0.48 },
            new GradientStop { Offset = 1 }
        }
    };

    private static ArgbColor Surface(ArgbColor color, byte floor, byte ceiling, bool respectTransparentDark = false) =>
        respectTransparentDark ? color : color with { A = Math.Clamp(color.A, floor, ceiling) };

    private void UpdateOptics(SecondaryGlassSurfacePalette palette, bool darkLiveGlass)
    {
        _isLightPalette = palette.IsLight;
        bool smoothDarkGlass = darkLiveGlass && !palette.IsLight && palette.IsTranslucent;
        WindowMaterialHelper.SetBrushColor(_raisedBrush, Surface(palette.Panel, 162, 224, smoothDarkGlass));
        WindowMaterialHelper.SetBrushColor(_veilBrush, palette.BadgeOverlay with { A = 110 });
        WindowMaterialHelper.SetBrushColor(_captionPlate, smoothDarkGlass ? palette.PillBackground : palette.PillBackground with { A = 210 });
        var primaryActionFg = ThemeService.Brush("PrimaryActionForegroundBrush")?.Color;
        var badgeFg = primaryActionFg is { } c
            ? new ArgbColor(c.A, c.R, c.G, c.B)
            : (palette.IsLight ? new ArgbColor(255, 255, 255, 255) : new ArgbColor(255, 17, 24, 32));
        WindowMaterialHelper.SetBrushColor(_badgeFgBrush, badgeFg);
        _frost.GradientStops[0].Color = WindowMaterialHelper.ToWinUiColor(palette.PillBorder with { A = 54 });
        _frost.GradientStops[1].Color = WindowMaterialHelper.ToWinUiColor(palette.SpecStrip with { A = 94 });
        _frost.GradientStops[2].Color = WindowMaterialHelper.ToWinUiColor(palette.CardHover with { A = 146 });

        if (ThemeService.Active.IsHighContrast)
        {
            var hcBg = ThemeService.Brush("BackgroundBrush").Color;
            var hcFg = ThemeService.Brush("TextPrimaryBrush").Color;
            CoverBadgeBgBrush.Color = hcBg;
            CoverBadgeTextBrush.Color = hcFg;
            QuickActionBgBrush.Color = hcBg;
            QuickActionBorderBrush.Color = hcFg;
        }
        else
        {
            CoverBadgeBgBrush.Color = Windows.UI.Color.FromArgb(0xB3, 0x0A, 0x0F, 0x18);
            CoverBadgeTextBrush.Color = Windows.UI.Color.FromArgb(0xFF, 0xF2, 0xF6, 0xFC);
            QuickActionBgBrush.Color = Windows.UI.Color.FromArgb(0xCC, 0x0B, 0x10, 0x1A);
            QuickActionBorderBrush.Color = Windows.UI.Color.FromArgb(0x4D, 0xFF, 0xFF, 0xFF);
        }

        if (!palette.IsTranslucent)
        {
            _captionScrimBrush.GradientStops[0].Color = Windows.UI.Color.FromArgb(0, 0, 0, 0);
            _captionScrimBrush.GradientStops[1].Color = Windows.UI.Color.FromArgb(0, 0, 0, 0);
        }
        else if (palette.IsLight)
        {
            _captionScrimBrush.GradientStops[0].Color = Windows.UI.Color.FromArgb(0x96, 0xF8, 0xFA, 0xFC);
            _captionScrimBrush.GradientStops[1].Color = Windows.UI.Color.FromArgb(0xC4, 0xF8, 0xFA, 0xFC);
        }
        else
        {
            _captionScrimBrush.GradientStops[0].Color = Windows.UI.Color.FromArgb(0x8A, 0x08, 0x0D, 0x16);
            _captionScrimBrush.GradientStops[1].Color = Windows.UI.Color.FromArgb(0xB8, 0x08, 0x0D, 0x16);
        }
    }

    private static void NameAction(FrameworkElement control, string label)
    {
        AutomationProperties.SetName(control, label);
        ToolTipService.SetToolTip(control, label);
    }

    // Comfortable: ~204 DIP (4-5 cols); Compact: ~160 DIP (5-6 cols). Slim 52 DIP caption keeps >=78% viewport for covers.
    private const double ComfortableCardWidth = 204;
    private const double CompactCardWidth = 160;
    private const double CardCaptionHeight = 52;

    private void CardsRepeater_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double width = e.NewSize.Width;
        if (IsClosingOrHidden || width < 1 || Math.Abs(width - e.PreviousSize.Width) < 0.5) return;
        ScheduleLayoutSync();
    }

    private void UpdateCardGridLayout(double width)
    {
        if (IsClosingOrHidden || width < 1) return;
        double targetWidth = _isCompactDensity ? CompactCardWidth : ComfortableCardWidth;
        double gap = _isCompactDensity ? 8 : 10;
        int columns = Math.Max(1, (int)((width + gap) / (targetWidth + gap)));
        double cellWidth = (width + gap) / columns - gap;
        double itemWidth = Math.Max(120, Math.Floor(cellWidth));
        double itemHeight = Math.Round(cellWidth - 2) + CardCaptionHeight + 2;

        _cardsLayout.SetGeometry(columns, itemWidth, itemHeight, gap);
        UpdateCreatorShelvesGeometry(columns, itemWidth, itemHeight, gap);
    }

    private double ResolveGalleryAvailableWidth()
    {
        if (_currentMode == WorkshopBrowseMode.MultiAuthor && _creatorViewMode == WorkshopCreatorViewMode.Folders)
        {
            if (CreatorShelvesScroll.ActualWidth >= 1)
                return Math.Max(1, CreatorShelvesScroll.ActualWidth - 6);
        }
        if (CardsRepeater.ActualWidth >= 1)
            return CardsRepeater.ActualWidth;
        if (CardsScrollViewer.ActualWidth >= 1)
            return Math.Max(1, CardsScrollViewer.ActualWidth - 6);
        if (CreatorShelvesScroll.ActualWidth >= 1)
            return Math.Max(1, CreatorShelvesScroll.ActualWidth - 6);
        if (CenterWorkspaceHost.ActualWidth >= 1)
            return Math.Max(1, CenterWorkspaceHost.ActualWidth - 6);
        return 0;
    }

    private void DensityToggleButton_Click(object sender, RoutedEventArgs e)
    {
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _isCompactDensity = !_isCompactDensity;
        UpdateDensityToggleVisual();
        double w = ResolveGalleryAvailableWidth();
        if (w >= 1)
            UpdateCardGridLayout(w);
    }

    private void UpdateDensityToggleVisual()
    {
        DensityToggleIcon.Glyph = _isCompactDensity ? "\uF0E2" : "\uE80A";
        string tip = _isCompactDensity
            ? UiText.Get("当前：紧凑密度（点击切换舒适）")
            : UiText.Get("当前：舒适密度（点击切换紧凑）");
        NameAction(DensityToggleButton, tip);
    }

    private static void SlideIn(FrameworkElement element, float x, float y)
    {
        if (!ThemeService.Active.Animations) return;
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        using var slide = visual.Compositor.CreateVector3KeyFrameAnimation();
        slide.Duration = TimeSpan.FromMilliseconds(175);
        slide.InsertKeyFrame(0, new Vector3(x, y, 0));
        slide.InsertKeyFrame(1, Vector3.Zero);
        visual.StartAnimation("Translation", slide);
    }

    private static void PulseElement(FrameworkElement element)
    {
        if (!ThemeService.Active.Animations || !element.IsLoaded) return;
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.CenterPoint = new Vector3((float)(element.ActualWidth * 0.5), (float)(element.ActualHeight * 0.5), 0);
        using var anim = visual.Compositor.CreateVector3KeyFrameAnimation();
        anim.Duration = TimeSpan.FromMilliseconds(260);
        anim.InsertKeyFrame(0f, Vector3.One);
        anim.InsertKeyFrame(0.42f, new Vector3(1.16f, 1.16f, 1f));
        anim.InsertKeyFrame(1f, Vector3.One);
        visual.StartAnimation("Scale", anim);
    }

    private void PaintCard(CardHolder holder)
    {
        bool selected = _selectedItems.ContainsKey(holder.BoundItem?.Id ?? 0);
        holder.Root.Background = holder.Hovered ? _cardHoverBrush : _cardBrush;
        holder.Root.BorderBrush = selected
            ? _accentBrush
            : holder.Hovered
                ? (_isLightPalette ? HoverBorderLightBrush : HoverBorderDarkBrush)
                : _borderHairlineBrush;
        // Compensate 1px <-> 2px border delta with Padding so total card geometry never shifts.
        holder.Root.BorderThickness = selected ? CardTwoThickness : CardOneThickness;
        holder.Root.Padding = selected ? CardZeroThickness : CardOneThickness;
        holder.SelectPlate.Background = selected ? _captionPlate : _raisedBrush;
        holder.SelectPlate.BorderBrush = selected ? _accentBrush : _pillBorderBrush;
        holder.SelectPlate.Opacity = (selected || holder.Hovered || _selectedItems.Count > 0) ? 1 : 0;

        bool showQuick = holder.QuickActionAvailable && (holder.Hovered || holder.QuickActionAlwaysVisible);
        holder.QuickActionButton.Opacity = showQuick ? 1 : 0;
        holder.QuickActionButton.IsHitTestVisible = showQuick;
    }

    private void SetCardHover(CardHolder holder, bool hover)
    {
        if (_isClosed || !holder.Root.IsLoaded || holder.Hovered == hover) return;
        holder.Hovered = hover;
        PaintCard(holder);
    }

    private static void ResetCardHover(CardHolder holder) => holder.Hovered = false;

    private bool CanPreview(WallpaperContentRating rating) =>
        _ratingFilter.Allows(rating) && (!_maskSensitive || rating == WallpaperContentRating.Everyone);

    // No image behind the frost. The only light passing through comes from the window material.
    private Border CreatePrivacyFrost() => new()
    {
        Background = _frost,
        IsHitTestVisible = false,
        Child = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Background = _pillBgBrush,
            BorderBrush = _pillBorderBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 5, 10, 5),
            CornerRadius = new CornerRadius(6),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 7,
                Children =
                {
                    new FontIcon { Glyph = "\uE72E", FontSize = 13, Foreground = _textPrimaryBrush },
                    new TextBlock
                    {
                        Text = UiText.Get("预览已隐藏"), FontSize = 12, FontWeight = FontWeights.SemiBold,
                        Foreground = _textPrimaryBrush
                    }
                }
            }
        }
    };
}
