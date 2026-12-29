using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;

namespace WallArchivist.Views;

/// <summary>
/// Per-instance 4-piece liquid-glass chrome helper (Palette + Rim + TopScrim + TextShadow)
/// built exclusively on existing <see cref="WindowMaterialHelper"/> APIs.
/// Holds zero static DependencyObjects so every dialog/view owns its own brushes cleanly.
/// </summary>
internal sealed class DialogGlassChrome
{
    private LinearGradientBrush? _glassRimBrush;
    private LinearGradientBrush? _topScrimBrush;
    private TextShadowHelper? _textShadowHelper;
    private Border? _topScrimBorder;

    internal Grid WrapDialogContent(
        ContentDialog dialog,
        UIElement content,
        IReadOnlyList<TextBlock>? shadowTargets = null,
        Border? extraRimTarget = null)
    {
        var host = new Grid();
        _topScrimBorder = new Border
        {
            Height = 36,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsHitTestVisible = false
        };
        host.Children.Add(_topScrimBorder);
        host.Children.Add(content);

        ApplyToContentDialog(dialog, host, shadowTargets, extraRimTarget);
        return host;
    }

    internal SecondaryGlassSurfacePalette ApplyToContentDialog(
        ContentDialog dialog,
        Grid? shadowHost = null,
        IReadOnlyList<TextBlock>? shadowTargets = null,
        Border? extraRimTarget = null)
    {
        var theme = ThemeService.Active;
        dialog.RequestedTheme = theme.Mode;

        var signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme);
        var palette = WindowMaterialHelper.ComputeSurfacePalette(signature);

        var rimBrush = WindowMaterialHelper.UpdateGlassRimBrush(
            ref _glassRimBrush,
            palette.IsTranslucent,
            palette.IsLight,
            ThemeService.Brush("BorderBrush"));
        dialog.BorderBrush = rimBrush;
        if (extraRimTarget is not null)
            extraRimTarget.BorderBrush = rimBrush;

        if (_topScrimBorder is not null)
        {
            _topScrimBorder.Background = WindowMaterialHelper.UpdateAdaptiveTextScrimBrush(
                ref _topScrimBrush,
                palette);
        }

        if (Application.Current?.Resources is { } res)
        {
            if (dialog.PrimaryButtonStyle is null
                && res.TryGetValue("GlassPrimaryButtonStyle", out object? pObj)
                && pObj is Style primaryStyle)
            {
                dialog.PrimaryButtonStyle = primaryStyle;
            }
            if (dialog.SecondaryButtonStyle is null
                && res.TryGetValue("GlassCompactButtonStyle", out object? sObj)
                && sObj is Style secondaryStyle)
            {
                dialog.SecondaryButtonStyle = secondaryStyle;
            }
            if (dialog.CloseButtonStyle is null
                && res.TryGetValue("GlassCompactButtonStyle", out object? cObj)
                && cObj is Style closeStyle)
            {
                dialog.CloseButtonStyle = closeStyle;
            }
        }

        if (shadowHost is not null && shadowTargets is { Count: > 0 })
        {
            var readability = WindowMaterialHelper.ComputeSecondaryReadability(theme, palette);
            WindowMaterialHelper.ApplyReadabilityTextShadows(
                ref _textShadowHelper,
                shadowHost,
                "DialogGlassTextShadowHost",
                readability,
                shadowTargets);
        }

        return palette;
    }

    internal void Clear()
    {
        _textShadowHelper?.Clear();
    }
}
