using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;

namespace WallArchivist.Controls;

/// <summary>
/// Reusable comparative card metric slot built on a single <see cref="TextBlock"/> with
/// pre-allocated <see cref="Run"/>s (Number in Primary/Best ink + Unit in Secondary ink)
/// and Tabular numerals. Zero static DependencyObjects and zero per-update Run allocations.
/// </summary>
internal sealed class CardMetricSlot
{
    public TextBlock TextBlock { get; }
    public Run NumberRun { get; }
    public Run UnitRun { get; }

    public CardMetricSlot(
        TextAlignment textAlignment = TextAlignment.Left,
        double fontSize = 12,
        double lineHeight = 17)
    {
        NumberRun = new Run();
        UnitRun = new Run();
        TextBlock = new TextBlock
        {
            FontSize = fontSize,
            LineHeight = lineHeight,
            MinHeight = lineHeight,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            TextAlignment = textAlignment,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(TextBlock, FontNumeralAlignment.Tabular);
        TextBlock.Inlines.Add(NumberRun);
        TextBlock.Inlines.Add(UnitRun);
    }

    /// <summary>
    /// Updates the slot in-place from <paramref name="parts"/>.
    /// Empty parts keep the TextBlock visible (preserving Grid column alignment) with empty Runs.
    /// </summary>
    public void Apply(
        MetricParts parts,
        Brush primaryBrush,
        Brush secondaryBrush,
        Brush? bestBrush = null,
        bool isBest = false,
        bool showUnit = true,
        string? tooltipOverride = null)
    {
        if (parts.HasValue)
        {
            NumberRun.Text = parts.Number;
            NumberRun.Foreground = isBest && bestBrush is not null ? bestBrush : primaryBrush;
            NumberRun.FontWeight = isBest ? FontWeights.SemiBold : FontWeights.Normal;

            UnitRun.Text = showUnit ? parts.UnitRunText : "";
            UnitRun.Foreground = secondaryBrush;
            UnitRun.FontWeight = FontWeights.Normal;
        }
        else
        {
            NumberRun.Text = "";
            UnitRun.Text = "";
        }

        string? tip = tooltipOverride ?? parts.Tooltip;
        ToolTipService.SetToolTip(TextBlock, string.IsNullOrWhiteSpace(tip) ? null : tip);
    }

    /// <summary>
    /// Applies a non-G inline rating ink token (no box, 12px SemiBold) directly to a target <see cref="TextBlock"/>.
    /// Hides the element completely when <see cref="RatingTokenParts.Tone"/> is <see cref="RatingInkTone.None"/>.
    /// </summary>
    public static void ApplyRatingToken(
        TextBlock target,
        RatingTokenParts token,
        Brush adultBrush,
        Brush matureBrush)
    {
        if (!token.HasValue)
        {
            target.Text = "";
            target.Visibility = Visibility.Collapsed;
            return;
        }

        target.Text = token.Label;
        target.FontSize = 12;
        target.LineHeight = 17;
        target.FontWeight = FontWeights.SemiBold;
        target.Foreground = token.Tone == RatingInkTone.Adult ? adultBrush : matureBrush;
        target.Visibility = Visibility.Visible;
    }
}
