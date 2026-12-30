using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;

namespace WallArchivist.Views;

/// <summary>
/// Per-instance 4-piece liquid-glass chrome helper (Palette + Rim + TopScrim + TextShadow)
/// built exclusively on existing <see cref="WindowMaterialHelper"/> APIs.
/// Re-syncs text shadows automatically on host Loaded (once XamlRoot != null) and
/// holds zero static DependencyObjects so every dialog/view owns its own brushes cleanly.
/// </summary>
internal sealed class DialogGlassChrome
{
    private LinearGradientBrush? _glassRimBrush;
    private LinearGradientBrush? _topScrimBrush;
    private TextShadowHelper? _textShadowHelper;
    private Border? _topScrimBorder;
    private ContentDialog? _dialog;
    private Grid? _shadowHost;
    private Border? _extraRimTarget;
    private ScrollViewer? _scrollViewer;
    private IReadOnlyList<TextBlock>? _shadowTargets;
    private IReadOnlyList<TextBlock>? _scrolledTargets;
    private bool _loadedHooked;

    internal Grid WrapDialogContent(
        ContentDialog dialog,
        UIElement content,
        IReadOnlyList<TextBlock>? shadowTargets = null,
        Border? extraRimTarget = null,
        ScrollViewer? scrollViewer = null,
        IReadOnlyList<TextBlock>? scrolledTargets = null)
    {
        if (ReferenceEquals(dialog.Content, content))
            dialog.Content = null;

        var host = new Grid();
        var topScrim = new Border
        {
            Height = 36,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsHitTestVisible = false
        };
        host.Children.Add(topScrim);
        host.Children.Add(content);

        ApplyToContentDialog(
            dialog,
            host,
            shadowTargets,
            extraRimTarget,
            topScrimTarget: topScrim,
            scrollViewer: scrollViewer,
            scrolledTargets: scrolledTargets);
        return host;
    }

    internal SecondaryGlassSurfacePalette ApplyToContentDialog(
        ContentDialog dialog,
        Grid? shadowHost = null,
        IReadOnlyList<TextBlock>? shadowTargets = null,
        Border? extraRimTarget = null,
        Border? topScrimTarget = null,
        ScrollViewer? scrollViewer = null,
        IReadOnlyList<TextBlock>? scrolledTargets = null)
    {
        _dialog = dialog;
        if (topScrimTarget is not null)
            _topScrimBorder = topScrimTarget;
        _extraRimTarget = extraRimTarget;
        _shadowTargets = shadowTargets;
        _scrollViewer = scrollViewer;
        _scrolledTargets = scrolledTargets;

        if (!ReferenceEquals(_shadowHost, shadowHost))
        {
            DetachLoadedHook();
            _shadowHost = shadowHost;
        }
        if (_shadowHost is not null && !_loadedHooked)
        {
            _shadowHost.Loaded += ShadowHost_Loaded;
            _loadedHooked = true;
        }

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

        SyncShadows(theme, palette);
        return palette;
    }

    private void ShadowHost_Loaded(object sender, RoutedEventArgs e)
    {
        if (_dialog is null || _shadowHost is null || _shadowHost.XamlRoot is null)
            return;
        var theme = ThemeService.Active;
        var signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme);
        var palette = WindowMaterialHelper.ComputeSurfacePalette(signature);
        SyncShadows(theme, palette);
    }

    private void SyncShadows(ThemeService theme, SecondaryGlassSurfacePalette palette)
    {
        if (_shadowHost is null || _shadowHost.XamlRoot is null)
            return;
        bool hasFixed = _shadowTargets is { Count: > 0 };
        bool hasScrolled = _scrolledTargets is { Count: > 0 };
        if (!hasFixed && !hasScrolled)
            return;

        var readability = WindowMaterialHelper.ComputeSecondaryReadability(theme, palette);
        WindowMaterialHelper.ApplyReadabilityTextShadows(
            ref _textShadowHelper,
            _shadowHost,
            "DialogGlassTextShadowHost",
            readability,
            _shadowTargets ?? [],
            scrollViewer: _scrollViewer,
            scrolledTargets: _scrolledTargets);
    }

    private void DetachLoadedHook()
    {
        if (_loadedHooked && _shadowHost is not null)
            _shadowHost.Loaded -= ShadowHost_Loaded;
        _loadedHooked = false;
    }

    internal void Clear()
    {
        DetachLoadedHook();
        _textShadowHelper?.Dispose();
        _textShadowHelper = null;
        _topScrimBorder = null;
        _topScrimBrush = null;
        _glassRimBrush = null;
        _dialog = null;
        _shadowHost = null;
        _extraRimTarget = null;
        _scrollViewer = null;
        _shadowTargets = null;
        _scrolledTargets = null;
    }
}
