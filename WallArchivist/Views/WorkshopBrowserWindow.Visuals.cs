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
    private static readonly SolidColorBrush CoverBadgeBgBrush = new(Windows.UI.Color.FromArgb(0xB3, 0x0A, 0x0F, 0x18));
    private static readonly SolidColorBrush CoverBadgeTextBrush = new(Windows.UI.Color.FromArgb(0xFF, 0xF2, 0xF6, 0xFC));
    private static readonly SolidColorBrush InstalledCheckBrush = new(Windows.UI.Color.FromArgb(0xFF, 0x6C, 0xCB, 0x5F));
    private static readonly Thickness CardZeroThickness = new(0);
    private static readonly Thickness CardOneThickness = new(1);
    private static readonly Thickness CardTwoThickness = new(2);

    private readonly SolidColorBrush _raisedBrush = new();
    private readonly SolidColorBrush _veilBrush = new();
    private readonly SolidColorBrush _captionPlate = new();
    private bool _isLightPalette;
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

    private void UpdateOptics(SecondaryGlassSurfacePalette palette)
    {
        _isLightPalette = palette.IsLight;
        bool darkPureGlass = !palette.IsLight && palette.IsTranslucent && palette.Panel.A == 0;
        WindowMaterialHelper.SetBrushColor(_raisedBrush, Surface(palette.Panel, 162, 218, darkPureGlass));
        WindowMaterialHelper.SetBrushColor(_veilBrush, palette.BadgeOverlay with { A = 110 });
        WindowMaterialHelper.SetBrushColor(_captionPlate, darkPureGlass ? palette.PillBackground : palette.PillBackground with { A = 210 });
        _frost.GradientStops[0].Color = WindowMaterialHelper.ToWinUiColor(palette.PillBorder with { A = 54 });
        _frost.GradientStops[1].Color = WindowMaterialHelper.ToWinUiColor(palette.SpecStrip with { A = 94 });
        _frost.GradientStops[2].Color = WindowMaterialHelper.ToWinUiColor(palette.CardHover with { A = 146 });
    }

    private static void NameAction(FrameworkElement control, string label)
    {
        AutomationProperties.SetName(control, label);
        ToolTipService.SetToolTip(control, label);
    }

    private void StatusGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isClosed) return;
        bool wrap = e.NewSize.Width < (UiText.IsEnglish ? 720 : 626);
        Grid.SetColumnSpan(StatusSummary, wrap ? 2 : 1);
        Grid.SetColumn(StatusOptions, wrap ? 0 : 1);
        Grid.SetColumnSpan(StatusOptions, wrap ? 2 : 1);
        Grid.SetRow(StatusOptions, wrap ? 1 : 0);
        StatusGrid.RowSpacing = wrap ? 7 : 0;
    }

    private void UpdateDockLayout(double width)
    {
        bool wideEnough = width == 0 || (_selectedItems.Count > 0 ? width >= 1100 : width >= 860);
        DiskSpaceText.Visibility = wideEnough ? Visibility.Visible : Visibility.Collapsed;
        QueueDrawerPanel.MaxHeight = Math.Clamp(Root.ActualHeight * 0.24, 104, 220);
    }

    // Size to the actual repeater viewport for crisp 1:1 square covers (4-5 cards across at 1180-1380 DIP).
    private const double TargetCardWidth = 196;
    private const double CardCaptionHeight = 66;
    private void CardsRepeater_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double width = e.NewSize.Width;
        if (_isClosed || width < 1 || Math.Abs(width - e.PreviousSize.Width) < 0.5) return;
        double gap = CardsGridLayout.MinColumnSpacing;
        int columns = Math.Max(1, (int)((width + gap) / (TargetCardWidth + gap)));
        double cellWidth = (width + gap) / columns - gap;
        CardsGridLayout.MaximumRowsOrColumns = columns;
        CardsGridLayout.MinItemHeight = Math.Round(cellWidth - 2) + CardCaptionHeight + 2;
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
