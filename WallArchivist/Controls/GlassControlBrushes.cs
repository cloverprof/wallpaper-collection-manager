using Microsoft.UI;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using WallArchivist.Views;
using Windows.UI;

namespace WallArchivist.Controls;

/// <summary>
/// Per-host owned brush set shared by all Studio V2 graphical controls (§2.0).
/// Never static (WinUI 3 DependencyObject thread/tree ownership). Mutated in-place
/// from PaintSurface so N tiles require 0 ThemeService subscriptions.
/// </summary>
internal sealed class GlassControlBrushes
{
    public SolidColorBrush Card { get; } = new();
    public SolidColorBrush CardHover { get; } = new();
    public SolidColorBrush CardPressed { get; } = new();
    public SolidColorBrush CardOn { get; } = new();
    public SolidColorBrush CardOnHover { get; } = new();
    public SolidColorBrush Border { get; } = new();
    public SolidColorBrush BorderHover { get; } = new();
    public SolidColorBrush BorderOn { get; } = new();
    public SolidColorBrush Accent { get; } = new();
    public SolidColorBrush AccentFill { get; } = new();
    public SolidColorBrush AccentFillPressed { get; } = new();
    public SolidColorBrush TextPrimary { get; } = new();
    public SolidColorBrush TextSecondary { get; } = new();
    public SolidColorBrush Track { get; } = new();
    public SolidColorBrush Knob { get; } = new();
    public SolidColorBrush KnobBorder { get; } = new();
    public SolidColorBrush Tick { get; } = new();
    public SolidColorBrush RatingAdultInk { get; } = new();
    public SolidColorBrush RatingMatureInk { get; } = new();
    public SolidColorBrush MetricBestInk { get; } = new();
    public SolidColorBrush Transparent { get; } = new(Colors.Transparent);

    public bool IsLight { get; private set; }
    public bool IsHighContrast { get; private set; }
    public bool IsTranslucent { get; private set; }

    public void Update(
        SecondaryGlassSurfacePalette palette,
        Color accent,
        bool isHighContrast = false,
        Color? hcBg = null,
        Color? hcFg = null,
        Color? hcAccent = null)
    {
        IsLight = palette.IsLight;
        IsHighContrast = isHighContrast;
        IsTranslucent = palette.IsTranslucent;

        var tokens = GlassControlTokens.Compute(
            palette,
            WindowMaterialHelper.ToArgb(accent),
            isHighContrast,
            hcBg is { } bg ? WindowMaterialHelper.ToArgb(bg) : null,
            hcFg is { } fg ? WindowMaterialHelper.ToArgb(fg) : null,
            hcAccent is { } ac ? WindowMaterialHelper.ToArgb(ac) : null);

        WindowMaterialHelper.SetBrushColor(Card, tokens.Card);
        WindowMaterialHelper.SetBrushColor(CardHover, tokens.CardHover);
        WindowMaterialHelper.SetBrushColor(CardPressed, tokens.CardPressed);
        WindowMaterialHelper.SetBrushColor(CardOn, tokens.CardOn);
        WindowMaterialHelper.SetBrushColor(CardOnHover, tokens.CardOnHover);
        WindowMaterialHelper.SetBrushColor(Border, tokens.Border);
        WindowMaterialHelper.SetBrushColor(BorderHover, tokens.BorderHover);
        WindowMaterialHelper.SetBrushColor(BorderOn, tokens.BorderOn);
        WindowMaterialHelper.SetBrushColor(Accent, tokens.Accent);
        WindowMaterialHelper.SetBrushColor(AccentFill, tokens.AccentFill);
        WindowMaterialHelper.SetBrushColor(AccentFillPressed, tokens.AccentFillPressed);
        WindowMaterialHelper.SetBrushColor(TextPrimary, tokens.TextPrimary);
        WindowMaterialHelper.SetBrushColor(TextSecondary, tokens.TextSecondary);
        WindowMaterialHelper.SetBrushColor(Track, tokens.Track);
        WindowMaterialHelper.SetBrushColor(Knob, tokens.Knob);
        WindowMaterialHelper.SetBrushColor(KnobBorder, tokens.KnobBorder);
        WindowMaterialHelper.SetBrushColor(Tick, tokens.Tick);
        WindowMaterialHelper.SetBrushColor(RatingAdultInk, tokens.RatingAdultInk);
        WindowMaterialHelper.SetBrushColor(RatingMatureInk, tokens.RatingMatureInk);
        WindowMaterialHelper.SetBrushColor(MetricBestInk, tokens.MetricBestInk);
    }
}
