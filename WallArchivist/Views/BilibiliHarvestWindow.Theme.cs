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
    private Border[]? _onboardingSkeletonCards;
    private LinearGradientBrush? _glassRimBrush;
    private LinearGradientBrush? _topScrimBrush;
    private TextShadowHelper? _chromeTextShadowHelper;
    private readonly GlassControlBrushes _glassControlBrushes = new();
    private readonly AcrylicBrush _floatingPillAcrylicBrush = new()
    {
        TintLuminosityOpacity = 0.72,
        TintOpacity = 0.65
    };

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
        // Light mode lifts frosted-white overlay fog to >=244 and translucent overlays hide BodyGrid
        // underneath so category chips never bleed through without forcing dark opaque black slabs.
        // Header/footer scrims and chrome text shadows preserve readability across translucent themes.
        byte overlayAlpha = highContrast || !palette.IsTranslucent
            ? (byte)255
            : light
                ? (byte)Math.Max((int)palette.Panel.A, 244)
                : palette.Panel.A;
        byte inspectorAlpha = highContrast || !palette.IsTranslucent
            ? (byte)255
            : light
                ? (byte)Math.Max((int)palette.Panel.A, 232)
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

        _floatingPillAcrylicBrush.TintColor = light
            ? Color.FromArgb(255, 244, 247, 252)
            : Color.FromArgb(255, 18, 24, 34);
        _floatingPillAcrylicBrush.FallbackColor = light
            ? Color.FromArgb(238, 244, 247, 252)
            : Color.FromArgb(232, 18, 24, 34);
        _floatingPillAcrylicBrush.TintOpacity = light ? 0.78 : 0.65;
        FloatingExecutionPill.Background = highContrast ? _panelBrush : _floatingPillAcrylicBrush;

        var chromeBorder = highContrast
            ? _borderHairlineBrush
            : WindowMaterialHelper.UpdateGlassRimBrush(ref _glassRimBrush, palette.IsTranslucent, light, _borderHairlineBrush);

        TopPanelCard.BorderBrush = chromeBorder;
        LeftRailBorder.BorderBrush = chromeBorder;
        WorkspaceBorder.BorderBrush = chromeBorder;
        InspectorOverlay.BorderBrush = chromeBorder;
        FloatingExecutionPill.BorderBrush = chromeBorder;
        SpaceDrawerPanel.BorderBrush = chromeBorder;
        TopTitleScrim.Background = WindowMaterialHelper.UpdateAdaptiveTextScrimBrush(ref _topScrimBrush, palette);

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
                OnboardingSkeletonCaption,
                RailEmptySelectionText,
                FooterCountText,
                FooterBreakdownText,
                FooterSizeText
            ]);
        if (Root.Children.OfType<Canvas>().FirstOrDefault(c => c.Name == "BilibiliChromeTextShadowHost") is { } shadowHost)
            Grid.SetRowSpan(shadowHost, 2);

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
            RefreshQrButton.Foreground = _textSecondaryBrush;
            RefreshQrIcon.Foreground = _textSecondaryBrush;
            RefreshQrLabel.Foreground = _textSecondaryBrush;
            OnboardingSkeletonCaption.Foreground = _textSecondaryBrush;
            InitializeOnboardingSkeletonBrushes();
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
            RailExecutionDock.BorderBrush = _borderHairlineBrush;
            RailEmptySelectionText.Foreground = _textSecondaryBrush;
            RailJumpButton.Foreground = _textSecondaryBrush;
            FooterCountText.Foreground = _textPrimaryBrush;
            FooterBreakdownText.Foreground = _textSecondaryBrush;
            FooterSizeText.Foreground = _textPrimaryBrush;
            FooterChevronIcon.Foreground = _textSecondaryBrush;
            FloatingPillCountText.Foreground = _textPrimaryBrush;
            FloatingPillSizeText.Foreground = _textSecondaryBrush;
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

    private bool IsTranslucentOverlayBackdrop()
    {
        if (_lastThemeSignature is not { } sig) return false;
        return sig.Material.Translucent && sig.Material.Finish != WindowFinish.Solid;
    }

    /// <summary>
    /// Coordinates BodyGrid visibility when floating overlays are open over translucent glass
    /// (both Dark low-surface live glass and Light frosted/live glass) so underlying rail chips
    /// never bleed through drawer controls without forcing opaque dark slabs.
    /// </summary>
    private void UpdateOverlayBodyVisibility()
    {
        if (_isClosed) return;
        bool hideBodyForOverlay = (IsDarkLowSurfaceLiveGlass() || IsTranslucentOverlayBackdrop())
            && (_sourcePanelExpanded || _isSpaceDrawerOpen);
        BodyGrid.Opacity = hideBodyForOverlay ? 0.0 : 1.0;
        BodyGrid.IsHitTestVisible = !hideBodyForOverlay;
    }

    private void RefreshTopBarButtonContrast()
    {
        if (_lastThemeSignature is { } sig)
            ApplyTopBarButtonContrast(sig.Material.IsLight, ThemeService.Active.IsHighContrast);
    }

    private void ApplyTopBarButtonContrast(bool light, bool highContrast)
    {
        bool compactRescanIsPrimary = Application.Current.Resources.TryGetValue("GlassPrimaryButtonStyle", out var primaryStyleObj)
            && ReferenceEquals(CompactRescanButton.Style, primaryStyleObj);

        if (light && !highContrast && !compactRescanIsPrimary)
        {
            CompactRescanButton.Background = _cardHoverBrush;
            CompactRescanButton.Foreground = _textPrimaryBrush;
            CompactRescanButton.BorderBrush = _borderHairlineBrush;
            CompactRescanButton.BorderThickness = new Microsoft.UI.Xaml.Thickness(1);
            CompactRescanLabel.Foreground = _textPrimaryBrush;
        }
        else
        {
            CompactRescanButton.ClearValue(Microsoft.UI.Xaml.Controls.Control.BackgroundProperty);
            CompactRescanButton.ClearValue(Microsoft.UI.Xaml.Controls.Control.ForegroundProperty);
            CompactRescanButton.ClearValue(Microsoft.UI.Xaml.Controls.Control.BorderBrushProperty);
            CompactRescanButton.ClearValue(Microsoft.UI.Xaml.Controls.Control.BorderThicknessProperty);
            CompactRescanLabel.ClearValue(Microsoft.UI.Xaml.Controls.TextBlock.ForegroundProperty);
        }

        if (_tourChrome is null)
            return;

        // Keep '?' a clean bare/ghost glyph button in BOTH Dark and Light modes (zero Light-mode boxed tile mismatch).
        _tourChrome.HelpButton.Background = _transparentBrush;
        _tourChrome.HelpButton.BorderBrush = _transparentBrush;
        _tourChrome.HelpButton.BorderThickness = new Microsoft.UI.Xaml.Thickness(0);
    }

    private Border[] GetOnboardingSkeletonCards() => _onboardingSkeletonCards ??=
    [
        OnboardingSkeletonCard0,
        OnboardingSkeletonCard1,
        OnboardingSkeletonCard2,
        OnboardingSkeletonCard3,
        OnboardingSkeletonCard4,
        OnboardingSkeletonCard5
    ];

    private void InitializeOnboardingSkeletonBrushes()
    {
        var cards = GetOnboardingSkeletonCards();
        for (int i = 0; i < cards.Length; i++)
        {
            var card = cards[i];
            card.Background = _cardBrush;
            card.BorderBrush = _borderHairlineBrush;
            var content = new Grid();
            content.Children.Add(new Border
            {
                Background = _skeletonBrush,
                CornerRadius = new Microsoft.UI.Xaml.CornerRadius(9),
                Opacity = 0.55
            });
            content.Children.Add(new Border
            {
                Background = _skeletonBrush,
                Height = 8,
                Width = 92,
                CornerRadius = new Microsoft.UI.Xaml.CornerRadius(4),
                HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left,
                VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Bottom,
                Margin = new Microsoft.UI.Xaml.Thickness(10, 0, 10, 10)
            });
            card.Child = content;
        }
    }
}
