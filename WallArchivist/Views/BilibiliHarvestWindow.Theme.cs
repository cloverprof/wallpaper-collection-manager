using Microsoft.UI;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Controls;
using WallArchivist.Services;
using Windows.UI;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    private SystemBackdrop? _backdrop;
    private SecondaryThemeSignature? _lastThemeSignature;
    private bool _themeBindingsInitialized;
    private bool _candidateMetaShadowsActive;
    private LinearGradientBrush? _glassRimBrush;
    private LinearGradientBrush? _topScrimBrush;
    private LinearGradientBrush? _bottomScrimBrush;
    private TextShadowHelper? _chromeTextShadowHelper;
    private readonly GlassControlBrushes _glassControlBrushes = new();

    // Theme-resolved owned brushes mutated in-place (zero allocation / zero tree rebuild on theme switch).
    private readonly SolidColorBrush _transparentBrush = new(Colors.Transparent);
    private readonly SolidColorBrush _panelBrush = new(Color.FromArgb(105, 18, 24, 34));
    private readonly SolidColorBrush _panelSubtleBrush = new(Color.FromArgb(28, 255, 255, 255));
    private readonly SolidColorBrush _railBrush = new(Color.FromArgb(88, 18, 24, 34));
    private readonly SolidColorBrush _workspaceBrush = new(Color.FromArgb(72, 16, 22, 32));
    private readonly SolidColorBrush _cardBrush = new(Color.FromArgb(84, 22, 29, 41));
    private readonly SolidColorBrush _cardHoverBrush = new(Color.FromArgb(118, 34, 46, 63));
    private readonly SolidColorBrush _skeletonBrush = new(Color.FromArgb(52, 255, 255, 255));
    private readonly SolidColorBrush _selectedTintBrush = new(Color.FromArgb(0x1F, 96, 165, 250));
    private readonly SolidColorBrush _dupAlertTintBrush = new(Color.FromArgb(0x22, 255, 198, 107));
    private readonly SolidColorBrush _selectionFrameBgBrush = new(Color.FromArgb(0x28, 96, 165, 250));
    private readonly SolidColorBrush _drawerBrush = new(Color.FromArgb(105, 18, 24, 34));
    private readonly SolidColorBrush _sourceOverlayBrush = new(Color.FromArgb(105, 18, 24, 34));
    private readonly SolidColorBrush _backdropDimBrush = new(Colors.Transparent);
    private readonly SolidColorBrush _inspectorBgBrush = new(Color.FromArgb(105, 18, 24, 34));
    private readonly SolidColorBrush _textPrimaryBrush = new(Color.FromArgb(255, 245, 247, 251));
    private readonly SolidColorBrush _textSecondaryBrush = new(Color.FromArgb(238, 214, 223, 236));
    private readonly SolidColorBrush _borderHairlineBrush = new(Color.FromArgb(52, 255, 255, 255));
    private readonly SolidColorBrush _tabActiveBgBrush = new(Color.FromArgb(36, 255, 255, 255));
    private readonly SolidColorBrush _tabAccentLineBrush = new(Color.FromArgb(255, 96, 165, 250));
    private readonly SolidColorBrush _dotExactBrush = new(Color.FromArgb(255, 101, 215, 164));
    private readonly SolidColorBrush _dotPendingBrush = new(Color.FromArgb(255, 255, 198, 107));
    private readonly SolidColorBrush _dotConflictBrush = new(Color.FromArgb(255, 255, 137, 137));
    private readonly SolidColorBrush _metricSimBrush = new(Color.FromArgb(255, 110, 231, 183));
    private readonly LinearGradientBrush _metaScrimBrush = new()
    {
        StartPoint = new(0.5, 0),
        EndPoint = new(0.5, 1),
        GradientStops =
        {
            new GradientStop { Offset = 0, Color = Color.FromArgb(0x66, 0x08, 0x0D, 0x16) },
            new GradientStop { Offset = 1, Color = Color.FromArgb(0x8E, 0x08, 0x0D, 0x16) }
        }
    };
    private readonly SolidColorBrush _metricSubsBrush = new(Color.FromArgb(255, 141, 186, 255));
    private readonly SolidColorBrush _metricSizeBrush = new(Color.FromArgb(255, 196, 172, 255));
    private readonly SolidColorBrush _segSceneBrush = new(Color.FromArgb(255, 96, 165, 250));
    private readonly SolidColorBrush _segVideoBrush = new(Color.FromArgb(255, 136, 189, 255));
    private readonly SolidColorBrush _segWebBrush = new(Color.FromArgb(255, 178, 214, 255));
    private readonly SolidColorBrush _segOtherBrush = new(Color.FromArgb(255, 148, 163, 184));

    private void OnLiveGlassChanged()
    {
        if (_isClosed || _isHidden) return;
        ApplyThemeResources();
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (_isClosed || _isHidden) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosed || _isHidden) return;
            ApplyThemeResources();
        });
    }

    private void UpdateTitleBarCaptionColors() =>
        WindowMaterialHelper.ApplyTitleBarColors(this, _textPrimaryBrush.Color);

    private void ApplyThemeResources()
    {
        var theme = ThemeService.Active;
        var signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme, this);
        if (_lastThemeSignature == signature)
            return;

        WindowMaterialHelper.Sync(this, Root, ref _backdrop, OnLiveGlassChanged);
        signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme, this);
        _lastThemeSignature = signature;
        var palette = WindowMaterialHelper.ComputeSurfacePalette(signature);
        bool light = palette.IsLight;
        bool highContrast = theme.IsHighContrast;
        var accent = signature.PrimaryColor;

        // Reconfigure image cache budget dynamically when LowMemory flips.
        ApplyImageCacheBudget(theme.Current.LowMemory);

        bool darkLiveGlass = palette.IsTranslucent && !light && !highContrast && signature.Material.LiveGlassAttached;
        WindowMaterialHelper.SetBrushColor(_panelBrush, palette.Panel);
        WindowMaterialHelper.SetBrushColor(_panelSubtleBrush, palette.PanelSubtle);
        WindowMaterialHelper.SetBrushColor(_cardBrush, palette.Card);
        WindowMaterialHelper.SetBrushColor(_cardHoverBrush, palette.CardHover);
        WindowMaterialHelper.SetBrushColor(_textPrimaryBrush, palette.TextPrimary);
        WindowMaterialHelper.SetBrushColor(_textSecondaryBrush, palette.TextSecondary);
        WindowMaterialHelper.SetBrushColor(_borderHairlineBrush, palette.BorderHairline);
        WindowMaterialHelper.SetBrushColor(_tabActiveBgBrush, palette.TabActiveBackground);
        WindowMaterialHelper.SetBrushColor(_tabAccentLineBrush, accent);

        byte railAlpha = highContrast || !palette.IsTranslucent
            ? (byte)255
            : light
                ? (byte)132
                : darkLiveGlass
                    ? (byte)Math.Round(palette.Panel.A * 0.85)
                    : (byte)96;
        byte wsAlpha = highContrast || !palette.IsTranslucent
            ? (byte)255
            : light
                ? (byte)112
                : darkLiveGlass
                    ? (byte)Math.Round(palette.Card.A * 0.80)
                    : (byte)78;
        WindowMaterialHelper.SetBrushColor(_railBrush, Color.FromArgb(railAlpha, palette.Panel.R, palette.Panel.G, palette.Panel.B));
        WindowMaterialHelper.SetBrushColor(_workspaceBrush, Color.FromArgb(wsAlpha, palette.Card.R, palette.Card.G, palette.Card.B));
        WindowMaterialHelper.SetBrushColor(_skeletonBrush, light ? Color.FromArgb(30, 15, 23, 42) : Color.FromArgb(34, 255, 255, 255));
        byte selectedTintAlpha = highContrast
            ? (byte)0x28
            : light
                ? (byte)0x1E
                : darkLiveGlass
                    ? (byte)Math.Round(palette.Panel.A * 0.25)
                    : (byte)0x20;
        byte dupAlertTintAlpha = highContrast
            ? (byte)0x2A
            : light
                ? (byte)0x1E
                : darkLiveGlass
                    ? (byte)Math.Round(palette.Panel.A * 0.28)
                    : (byte)0x22;
        WindowMaterialHelper.SetBrushColor(_selectedTintBrush, Color.FromArgb(selectedTintAlpha, accent.R, accent.G, accent.B));
        WindowMaterialHelper.SetBrushColor(_dupAlertTintBrush, Color.FromArgb(dupAlertTintAlpha, light ? (byte)180 : (byte)255, light ? (byte)96 : (byte)198, light ? (byte)0 : (byte)107));
        WindowMaterialHelper.SetBrushColor(_selectionFrameBgBrush, Color.FromArgb(highContrast ? (byte)0x42 : (light ? (byte)0x24 : (byte)0x2A), accent.R, accent.G, accent.B));

        // Dark live-glass strictly respects Surface=0 (alpha=0) for Drawer/SourceOverlay/Inspector too;
        // overlays hide BodyGrid underneath so zero opaque black slabs are ever needed.
        // Header/footer scrims and chrome text shadows preserve readability across translucent themes.
        byte overlayAlpha = highContrast || !palette.IsTranslucent
            ? (byte)255
            : light
                ? (byte)Math.Max((int)palette.Panel.A, 208)
                : palette.Panel.A;
        byte inspectorAlpha = highContrast || !palette.IsTranslucent
            ? (byte)255
            : light
                ? (byte)Math.Max((int)palette.Panel.A, 204)
                : palette.Panel.A;
        WindowMaterialHelper.SetBrushColor(_drawerBrush, Color.FromArgb(overlayAlpha, palette.Panel.R, palette.Panel.G, palette.Panel.B));
        WindowMaterialHelper.SetBrushColor(_sourceOverlayBrush, Color.FromArgb(overlayAlpha, palette.Panel.R, palette.Panel.G, palette.Panel.B));
        WindowMaterialHelper.SetBrushColor(_inspectorBgBrush, Color.FromArgb(inspectorAlpha, palette.Panel.R, palette.Panel.G, palette.Panel.B));
        _glassControlBrushes.Update(
            palette,
            WindowMaterialHelper.ToWinUiColor(accent),
            highContrast,
            ThemeService.Brush("BackgroundBrush").Color,
            ThemeService.Brush("TextPrimaryBrush").Color,
            ThemeService.Brush("PrimaryBrush").Color);
        WindowMaterialHelper.SetBrushColor(_backdropDimBrush,
            darkLiveGlass
                ? Color.FromArgb((byte)Math.Round(palette.Panel.A * 0.35), 0, 0, 0)
                : (light ? Color.FromArgb(44, 15, 23, 42) : Color.FromArgb(88, 0, 0, 0)));

        WindowMaterialHelper.SetBrushColor(_dotExactBrush, light ? Color.FromArgb(255, 9, 105, 61) : Color.FromArgb(255, 101, 215, 164));
        WindowMaterialHelper.SetBrushColor(_dotPendingBrush, light ? Color.FromArgb(255, 139, 72, 0) : Color.FromArgb(255, 255, 198, 107));
        WindowMaterialHelper.SetBrushColor(_dotConflictBrush, light ? Color.FromArgb(255, 170, 31, 31) : Color.FromArgb(255, 255, 137, 137));
        WindowMaterialHelper.SetBrushColor(_metricSimBrush, light ? Color.FromArgb(255, 9, 105, 61) : Color.FromArgb(255, 110, 231, 183));
        _candidateMetaShadowsActive = !light && palette.IsTranslucent && !highContrast && !theme.Current.LowMemory;
        if (highContrast || !palette.IsTranslucent || light)
        {
            _metaScrimBrush.GradientStops[0].Color = Color.FromArgb(0, 0, 0, 0);
            _metaScrimBrush.GradientStops[1].Color = Color.FromArgb(0, 0, 0, 0);
        }
        else if (darkLiveGlass)
        {
            byte topAlpha = Math.Max((byte)0x4A, (byte)Math.Round(palette.Panel.A * 0.45));
            byte bottomAlpha = Math.Max((byte)0x70, (byte)Math.Round(palette.Panel.A * 0.65));
            _metaScrimBrush.GradientStops[0].Color = Color.FromArgb(topAlpha, 0x08, 0x0D, 0x16);
            _metaScrimBrush.GradientStops[1].Color = Color.FromArgb(bottomAlpha, 0x08, 0x0D, 0x16);
        }
        else
        {
            _metaScrimBrush.GradientStops[0].Color = Color.FromArgb(0x66, 0x08, 0x0D, 0x16);
            _metaScrimBrush.GradientStops[1].Color = Color.FromArgb(0x8E, 0x08, 0x0D, 0x16);
        }
        WindowMaterialHelper.SetBrushColor(_metricSubsBrush, light ? Color.FromArgb(255, 21, 85, 160) : Color.FromArgb(255, 141, 186, 255));
        WindowMaterialHelper.SetBrushColor(_metricSizeBrush, light ? Color.FromArgb(255, 104, 64, 168) : Color.FromArgb(255, 196, 172, 255));

        // 3 DIP type-share segments derived from active accent luminance steps.
        WindowMaterialHelper.SetBrushColor(_segSceneBrush, Color.FromArgb(255, accent.R, accent.G, accent.B));
        WindowMaterialHelper.SetBrushColor(_segVideoBrush, ShiftColor(accent, light ? 36 : -38));
        WindowMaterialHelper.SetBrushColor(_segWebBrush, ShiftColor(accent, light ? 78 : -78));
        WindowMaterialHelper.SetBrushColor(_segOtherBrush, light ? Color.FromArgb(255, 100, 116, 139) : Color.FromArgb(255, 148, 163, 184));

        var chromeBorder = highContrast
            ? _borderHairlineBrush
            : WindowMaterialHelper.UpdateGlassRimBrush(ref _glassRimBrush, palette.IsTranslucent, light, _borderHairlineBrush);

        TopPanelCard.BorderBrush = chromeBorder;
        LeftRailBorder.BorderBrush = chromeBorder;
        WorkspaceBorder.BorderBrush = chromeBorder;
        InspectorOverlay.BorderBrush = chromeBorder;
        FooterCard.BorderBrush = chromeBorder;
        SpaceDrawerPanel.BorderBrush = chromeBorder;
        TopTitleScrim.Background = WindowMaterialHelper.UpdateAdaptiveTextScrimBrush(ref _topScrimBrush, palette);
        FooterScrim.Background = WindowMaterialHelper.UpdateAdaptiveTextScrimBrush(ref _bottomScrimBrush, palette, bottomToTop: true);

        var readability = WindowMaterialHelper.ComputeSecondaryReadability(theme, palette);
        WindowMaterialHelper.ApplyReadabilityTextShadows(
            ref _chromeTextShadowHelper,
            Root,
            "BilibiliChromeTextShadowHost",
            readability,
            [
                WindowTitleText,
                SourceSummaryText,
                RestoreStatusText,
                ProgressStatusText,
                EmptyStateTitle,
                EmptyStateSubtitle,
                FooterCountText,
                FooterBreakdownText,
                FooterSizeText,
                FooterRemovalText
            ]);
        if (Root.Children.OfType<Canvas>().FirstOrDefault(c => c.Name == "BilibiliChromeTextShadowHost") is { } shadowHost)
            Grid.SetRowSpan(shadowHost, 3);

        if (!_themeBindingsInitialized)
        {
            _themeBindingsInitialized = true;
            WindowTitleText.Foreground = _textPrimaryBrush;
            SourceDrawerTitleText.Foreground = _textPrimaryBrush;
            TopPanelCard.Background = _sourceOverlayBrush;
            SourceDrawerBackdrop.Background = _backdropDimBrush;
            SourceFooterBar.BorderBrush = _borderHairlineBrush;
            LeftRailBorder.Background = _railBrush;
            WorkspaceBorder.Background = _workspaceBrush;
            FooterCard.Background = _panelBrush;
            SpaceDrawerBackdrop.Background = _backdropDimBrush;
            SpaceDrawerPanel.Background = _drawerBrush;
            InspectorOverlay.Background = _inspectorBgBrush;
            RestoreStatusText.Foreground = _textSecondaryBrush;
            ModeSwitchContainer.Background = _panelSubtleBrush;
            ModeSwitchContainer.BorderBrush = _borderHairlineBrush;
            QrLoginCard.Background = _panelSubtleBrush;
            QrLoginCard.BorderBrush = _borderHairlineBrush;
            AiStep1Card.Background = _panelSubtleBrush;
            AiStep1Card.BorderBrush = _borderHairlineBrush;
            AiStep2Card.Background = _panelSubtleBrush;
            AiStep2Card.BorderBrush = _borderHairlineBrush;
            AiStep3Card.Background = _panelSubtleBrush;
            AiStep3Card.BorderBrush = _borderHairlineBrush;
            SourceSummaryText.Foreground = _textPrimaryBrush;
            ToggleSourceChevron.Foreground = _textSecondaryBrush;
            ProgressStatusText.Foreground = _textSecondaryBrush;
            MaxScanLabel.Foreground = _textSecondaryBrush;
            QrLoginHeading.Foreground = _textPrimaryBrush;
            QrStatusText.Foreground = _textPrimaryBrush;
            QrPrivacyHint.Foreground = _textSecondaryBrush;
            AccountNicknameText.Foreground = _textPrimaryBrush;
            AccountUidText.Foreground = _textSecondaryBrush;
            SourceSelectionHint.Foreground = _textSecondaryBrush;
            AiStep1Title.Foreground = _textPrimaryBrush;
            AiStep1Desc.Foreground = _textSecondaryBrush;
            AiStep2Title.Foreground = _textPrimaryBrush;
            AiStep2Desc.Foreground = _textSecondaryBrush;
            AiStep3Title.Foreground = _textPrimaryBrush;
            AiStep3Desc.Foreground = _textSecondaryBrush;
            EmptyStateTitle.Foreground = _textPrimaryBrush;
            EmptyStateSubtitle.Foreground = _textSecondaryBrush;
            WheelEmptyText.Foreground = _textSecondaryBrush;
            WheelSelectionFrame.Background = _selectionFrameBgBrush;
            WheelSelectionFrame.BorderBrush = _tabAccentLineBrush;
            WheelSelectionAccentBar.Background = _tabAccentLineBrush;
            RailBatchBar.BorderBrush = _borderHairlineBrush;
            RailJumpButton.Foreground = _textSecondaryBrush;
            FooterCountText.Foreground = _textPrimaryBrush;
            FooterBreakdownText.Foreground = _textSecondaryBrush;
            FooterSizeText.Foreground = _textPrimaryBrush;
            FooterChevronIcon.Foreground = _textSecondaryBrush;
            FooterRemovalText.Foreground = _textSecondaryBrush;
            FooterSegmentTrack.Background = _skeletonBrush;
            FooterBarScene.Background = _segSceneBrush;
            FooterBarVideo.Background = _segVideoBrush;
            FooterBarWeb.Background = _segWebBrush;
            FooterBarOther.Background = _segOtherBrush;
            SourceStatusDot.Fill = _account is { IsLoggedIn: true } ? _dotExactBrush : _dotPendingBrush;
        }

        UpdateTitleBarCaptionColors();
        _tourChrome?.UpdateTheme(_textPrimaryBrush.Color, _tabAccentLineBrush);
        ApplyTopBarButtonContrast(light, highContrast);
        ApplyBilibiliPresetBarTheme();
        UpdateModeVisuals();
        UpdateBucketVisuals();
        RefreshWheelTheme();
        RefreshToolbarVisuals();
        UpdateOverlayBodyVisibility();
        for (int i = 0; i < _activeCards.Count; i++)
            ApplyCandidateCardMetaShadow(_activeCards[i]);
        if (_activeRestoredCheckpoint is not null)
            UpdateRestoreBannerVisuals(_activeRestoredCheckpoint);
    }

    private bool IsDarkLowSurfaceLiveGlass()
    {
        if (_lastThemeSignature is not { } sig) return false;
        return !sig.Material.IsLight
            && sig.Material.Translucent
            && sig.Material.Finish != WindowFinish.Solid
            && sig.Material.LiveGlassAttached
            && sig.Material.Surface < 25;
    }

    /// <summary>
    /// Coordinates BodyGrid visibility when overlays are open in dark low-surface liquid glass so
    /// floating overlays never bleed into underlying content without forcing opaque black slabs.
    /// </summary>
    private void UpdateOverlayBodyVisibility()
    {
        if (_isClosed) return;
        bool hideBodyForOverlay = IsDarkLowSurfaceLiveGlass() && (_sourcePanelExpanded || _isSpaceDrawerOpen);
        BodyGrid.Opacity = hideBodyForOverlay ? 0.0 : 1.0;
        BodyGrid.IsHitTestVisible = !hideBodyForOverlay;
    }

    private void ApplyTopBarButtonContrast(bool light, bool highContrast)
    {
        if (light && !highContrast)
        {
            CompactRescanButton.Background = _cardHoverBrush;
            CompactRescanButton.Foreground = _textPrimaryBrush;
            CompactRescanButton.BorderBrush = _borderHairlineBrush;
            CompactRescanButton.BorderThickness = new Microsoft.UI.Xaml.Thickness(1);
            CompactRescanLabel.Foreground = _textPrimaryBrush;
            if (_tourChrome is not null)
            {
                _tourChrome.HelpButton.Background = _cardHoverBrush;
                _tourChrome.HelpButton.BorderBrush = _borderHairlineBrush;
                _tourChrome.HelpButton.BorderThickness = new Microsoft.UI.Xaml.Thickness(1);
                if (_tourChrome.HelpButton.Content is Microsoft.UI.Xaml.Controls.Grid g
                    && g.Children.Count > 0
                    && g.Children[0] is Microsoft.UI.Xaml.Controls.FontIcon fi)
                {
                    fi.Opacity = 1.0;
                }
            }
            return;
        }

        CompactRescanButton.ClearValue(Microsoft.UI.Xaml.Controls.Control.BackgroundProperty);
        CompactRescanButton.ClearValue(Microsoft.UI.Xaml.Controls.Control.ForegroundProperty);
        CompactRescanButton.ClearValue(Microsoft.UI.Xaml.Controls.Control.BorderBrushProperty);
        CompactRescanButton.ClearValue(Microsoft.UI.Xaml.Controls.Control.BorderThicknessProperty);
        CompactRescanLabel.ClearValue(Microsoft.UI.Xaml.Controls.TextBlock.ForegroundProperty);
        if (_tourChrome is not null)
        {
            _tourChrome.HelpButton.Background = _transparentBrush;
            _tourChrome.HelpButton.BorderBrush = _transparentBrush;
            _tourChrome.HelpButton.BorderThickness = new Microsoft.UI.Xaml.Thickness(0);
        }
    }

    private static Color ShiftColor(ArgbColor c, int delta) => Color.FromArgb(
        255,
        (byte)Math.Clamp(c.R + delta, 0, 255),
        (byte)Math.Clamp(c.G + delta, 0, 255),
        (byte)Math.Clamp(c.B + delta, 0, 255));
}
