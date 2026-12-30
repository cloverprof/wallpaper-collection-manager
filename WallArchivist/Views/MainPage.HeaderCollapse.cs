using System.Globalization;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Classification;
using WallArchivist.Services;
using Windows.UI;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    [Flags]
    private enum HeaderFocusRegion
    {
        None = 0,
        CategoryBar = 1,
        Context = 2,
        Filter = 4
    }

    /// <summary>What the collapsed active-context pill opens when clicked.</summary>
    private enum CompactContextTarget
    {
        Search,
        FolderSearch,
        Filters,
        Sort
    }

    // Collapsed sticky header (Opus §2b): hero image cross-fades to Opacity=0 (140ms CubicEase out)
    // and TopTitleScrim paints an eased top-down gradient (alpha .58 -> 0 on dark surface=0) spanning
    // header height + 20px overhang over the scroll viewport top — zero opaque slab, zero 1px divider.
    internal const double CompactHeaderScrimOverhangPx = 20.0;
    internal const int CompactHeroFadeDurationMs = 140;
    internal const double CompactHeaderTitleFontSize = 14.0;
    internal const double CompactHeaderCaptionFontSize = 12.0;
    internal const byte CompactDarkTopTitleScrimPeakAlpha = 148; // 0.58 * 255
    internal const byte CompactLightTopTitleScrimPeakAlpha = 158; // 0.62 * 255

    private static readonly Color SceneCollapsedDarkHairlineColor = Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF);
    private static readonly Color SceneCollapsedDarkCaptionColor = Color.FromArgb(0xD6, 0xE3, 0xE7, 0xEE);
    private static readonly Color SceneCollapsedLightHairlineColor = Color.FromArgb(0x1F, 0x00, 0x00, 0x00);
    private static readonly Color SceneCollapsedLightForegroundColor = Color.FromArgb(0xFF, 0x14, 0x18, 0x1F);
    private static readonly Color SceneCollapsedLightCaptionColor = Color.FromArgb(0xCC, 0x3A, 0x43, 0x52);
    private const byte CompactAccentFillAlpha = 36; // ~14 %

    internal static byte ComputeCollapsedTopTitleScrimPeakAlpha(bool useLightBar, bool isHighContrast)
    {
        if (isHighContrast) return 0;
        return useLightBar ? CompactLightTopTitleScrimPeakAlpha : CompactDarkTopTitleScrimPeakAlpha;
    }

    private readonly HeaderCollapseController _headerCollapse = new();
    private ScrollViewer? _attachedWallpaperScrollViewer;
    private DispatcherTimer? _headerCollapseLockoutTimer;
    private double _lastExpandedCategoryBarHeight = 48;
    private double _lastExpandedContextChromeHeight = 48;
    private double _lastExpandedFilterChromeHeight = 32;
    private double _lastExpandedFirstRunBannerHeight = 46;
    private double _lastObservedScrollOffset;
    private double _lastObservedScrollableHeight;
    private bool _headerCollapseWired;
    private bool _ageRatingFlyoutOpen;
    private bool _toolbarOverflowFlyoutOpen;
    private bool _classificationKindFlyoutOpen;
    private int _openHeaderFlyouts;
    private bool _headerReconcileQueued;

    private FontFamily? _functionalHeaderFont;
    private FontFamily? _heroHeadingFont, _heroCaptionFont;
    private Brush? _heroHeadingBrush, _heroCaptionBrush;
    private SolidColorBrush? _sceneHairlineBrush, _sceneForegroundBrush, _sceneCaptionBrush;
    private LinearGradientBrush? _collapsedTopTitleScrimBrush;
    private SolidColorBrush? _lightSceneBgBrush, _lightSceneBorderBrush, _lightSceneFgBrush;
    private SolidColorBrush? _lightSceneHoverBgBrush, _lightScenePressedBgBrush, _lightSceneHoverBorderBrush, _lightScenePressedBorderBrush, _lightSceneHoverFgBrush;
    private Brush? _collapsedSurfaceBrush, _collapsedHairlineBrush, _collapsedForegroundBrush, _collapsedCaptionBrush;
    private SolidColorBrush? _compactAccentFillBrush;
    private Style? _sceneButtonStyle, _compactHeaderButtonStyle;
    private CompactContextTarget _compactContextTarget;
    private CompositionEasingFunction? _headerMotionEasing;
    private CompositionEasingFunction? _heroFadeEasing;
    private bool _headerMotionTouched;
    private bool _wasHeaderCollapsed;

    private FontFamily FunctionalHeaderFont =>
        _functionalHeaderFont ??= new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI");

    private void InitializeHeaderCollapse()
    {
        if (_headerCollapseWired) return;
        _headerCollapseWired = true;
        MastheadLeadingActions.SizeChanged += MastheadLeadingActions_SizeChanged;
        // LostFocus bubbles, so container-level hooks also catch focus hopping TextBox -> sibling button -> out.
        CategoryBar.LostFocus += HeaderChrome_LostFocus;
        LibraryContextChrome.LostFocus += HeaderChrome_LostFocus;
        LibraryFilterChrome.LostFocus += HeaderChrome_LostFocus;
        AgeRatingFlyout.Opened += AgeRatingFlyout_Opened;
        AgeRatingFlyout.Closed += AgeRatingFlyout_Closed;
        ToolbarOverflowFlyout.Opened += ToolbarOverflowFlyout_Opened;
        ToolbarOverflowFlyout.Closed += ToolbarOverflowFlyout_Closed;
        CardViewFlyout.Opened += PersistentHeaderFlyout_Opened;
        CardViewFlyout.Closed += PersistentHeaderFlyout_Closed;
    }

    private void ReleaseHeaderCollapse()
    {
        if (_headerCollapseLockoutTimer is not null)
        {
            _headerCollapseLockoutTimer.Stop();
            _headerCollapseLockoutTimer.Tick -= HeaderCollapseLockoutTimer_Tick;
            _headerCollapseLockoutTimer = null;
        }
        AttachWallpaperScrollViewer(null);
        if (_wallpaperSetsView is not null)
        {
            _wallpaperSetsView.ScrollOffsetChanged -= WallpaperSetsView_ScrollOffsetChanged;
            _wallpaperSetsView.ScrollResetRequested -= WallpaperSetsView_ScrollResetRequested;
        }
        _headerMotionEasing?.Dispose();
        _headerMotionEasing = null;
        _heroFadeEasing?.Dispose();
        _heroFadeEasing = null;
        _openHeaderFlyouts = 0;
        _ageRatingFlyoutOpen = false;
        _toolbarOverflowFlyoutOpen = false;
        _classificationKindFlyoutOpen = false;
        _headerReconcileQueued = false;
        ReleaseTextReadability();
        if (!_headerCollapseWired) return;
        _headerCollapseWired = false;
        MastheadLeadingActions.SizeChanged -= MastheadLeadingActions_SizeChanged;
        CategoryBar.LostFocus -= HeaderChrome_LostFocus;
        LibraryContextChrome.LostFocus -= HeaderChrome_LostFocus;
        LibraryFilterChrome.LostFocus -= HeaderChrome_LostFocus;
        AgeRatingFlyout.Opened -= AgeRatingFlyout_Opened;
        AgeRatingFlyout.Closed -= AgeRatingFlyout_Closed;
        ToolbarOverflowFlyout.Opened -= ToolbarOverflowFlyout_Opened;
        ToolbarOverflowFlyout.Closed -= ToolbarOverflowFlyout_Closed;
        CardViewFlyout.Opened -= PersistentHeaderFlyout_Opened;
        CardViewFlyout.Closed -= PersistentHeaderFlyout_Closed;
    }

    private void AttachWallpaperScrollViewer(ScrollViewer? scrollViewer)
    {
        if (ReferenceEquals(_attachedWallpaperScrollViewer, scrollViewer)) return;
        if (_attachedWallpaperScrollViewer is not null)
            _attachedWallpaperScrollViewer.ViewChanged -= WallpaperScrollViewer_ViewChanged;
        _attachedWallpaperScrollViewer = scrollViewer;
        if (_attachedWallpaperScrollViewer is not null)
            _attachedWallpaperScrollViewer.ViewChanged += WallpaperScrollViewer_ViewChanged;
    }

    private void MastheadLeadingActions_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.PreviousSize.Width == e.NewSize.Width) return;
        UpdateCaptionLayout();
    }

    private void AgeRatingFlyout_Opened(object? sender, object e) => _ageRatingFlyoutOpen = true;

    private void AgeRatingFlyout_Closed(object? sender, object e)
    {
        _ageRatingFlyoutOpen = false;
        ReconcileCollapsedChromeAfterInteraction();
    }

    private void ToolbarOverflowFlyout_Opened(object? sender, object e) => _toolbarOverflowFlyoutOpen = true;

    private void ToolbarOverflowFlyout_Closed(object? sender, object e)
    {
        _toolbarOverflowFlyoutOpen = false;
        ReconcileCollapsedChromeAfterInteraction();
    }

    private void ClassificationKindFlyout_Opened(object? sender, object e) => _classificationKindFlyoutOpen = true;

    private void ClassificationKindFlyout_Closed(object? sender, object e)
    {
        _classificationKindFlyoutOpen = false;
        ReconcileCollapsedChromeAfterInteraction();
    }

    /// <summary>
    /// Guards dynamically created flyouts anchored to header controls (e.g. the sort editor) so a
    /// scroll-driven collapse can never hide their anchor while they are open.
    /// </summary>
    private void TrackHeaderAnchoredFlyout(FlyoutBase flyout)
    {
        flyout.Opened += HeaderAnchoredFlyout_Opened;
        flyout.Closed += HeaderAnchoredFlyout_Closed;
    }

    private void HeaderAnchoredFlyout_Opened(object? sender, object e) => _openHeaderFlyouts++;

    private void PersistentHeaderFlyout_Opened(object? sender, object e) => _openHeaderFlyouts++;

    private void PersistentHeaderFlyout_Closed(object? sender, object e)
    {
        _openHeaderFlyouts = Math.Max(0, _openHeaderFlyouts - 1);
        ReconcileCollapsedChromeAfterInteraction();
    }

    private void HeaderAnchoredFlyout_Closed(object? sender, object e)
    {
        if (sender is FlyoutBase flyout)
        {
            flyout.Opened -= HeaderAnchoredFlyout_Opened;
            flyout.Closed -= HeaderAnchoredFlyout_Closed;
        }
        _openHeaderFlyouts = Math.Max(0, _openHeaderFlyouts - 1);
        ReconcileCollapsedChromeAfterInteraction();
    }

    private void HeaderChrome_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_headerCollapse.IsCollapsed || _headerReconcileQueued) return;
        // Defer one tick so focus moving to an adjacent button or flyout inside the same bar completes first.
        _headerReconcileQueued = DispatcherQueue.TryEnqueue(ReconcileCollapsedChromeAfterInteraction);
    }

    /// <summary>Single visual-tree walk that reports which collapsible header region holds focus.</summary>
    private HeaderFocusRegion GetHeaderFocusRegion()
    {
        if (XamlRoot is not { } root) return HeaderFocusRegion.None;
        if (Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root) is not DependencyObject focused)
            return HeaderFocusRegion.None;
        for (DependencyObject? current = focused; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, CategoryBar)) return HeaderFocusRegion.CategoryBar;
            if (ReferenceEquals(current, LibraryContextChrome)) return HeaderFocusRegion.Context;
            if (ReferenceEquals(current, LibraryFilterChrome)) return HeaderFocusRegion.Filter;
            // Gallery focus is the common case while scrolling; stop before walking to the root.
            if (ReferenceEquals(current, WallpaperList) || ReferenceEquals(current, Workspace)) break;
        }
        return HeaderFocusRegion.None;
    }

    private bool KeepCategoryBarVisibleWhileCollapsed(HeaderFocusRegion region) =>
        (region & HeaderFocusRegion.CategoryBar) != 0 || _isListening || _ageRatingFlyoutOpen || _toolbarOverflowFlyoutOpen || _openHeaderFlyouts > 0;

    private bool KeepContextChromeVisibleWhileCollapsed(HeaderFocusRegion region) =>
        (region & HeaderFocusRegion.Context) != 0 || _classificationKindFlyoutOpen;

    private static bool KeepFilterChromeVisibleWhileCollapsed(HeaderFocusRegion region) =>
        (region & HeaderFocusRegion.Filter) != 0;

    private bool HasBlockingHeaderInteraction() =>
        _isListening || _ageRatingFlyoutOpen || _toolbarOverflowFlyoutOpen || _openHeaderFlyouts > 0 || _classificationKindFlyoutOpen
        || _editingAppearance || _editingSceneryShortcut || _mainTourController?.IsActive == true;

    private void ReconcileCollapsedChromeAfterInteraction()
    {
        _headerReconcileQueued = false;
        if (!_headerCollapse.IsCollapsed || ViewModel is null) return;
        var region = GetHeaderFocusRegion();
        bool wantCategoryHidden = WallpaperSetsToggle.IsChecked == true || !KeepCategoryBarVisibleWhileCollapsed(region);
        bool wantContextHidden = !KeepContextChromeVisibleWhileCollapsed(region);
        bool wantFilterHidden = !KeepFilterChromeVisibleWhileCollapsed(region);
        bool categoryWillHide = CategoryBar.Visibility == Visibility.Visible && wantCategoryHidden;
        bool contextWillHide = LibraryContextChrome.Visibility == Visibility.Visible && wantContextHidden;
        bool filterWillHide = LibraryFilterChrome.Visibility == Visibility.Visible && wantFilterHidden;
        if (!categoryWillHide && !contextWillHide && !filterWillHide) return;

        // Avoid folding a previously held-open bar if doing so would eliminate remaining scroll overflow.
        double extraDelta = (categoryWillHide ? _lastExpandedCategoryBarHeight : 0)
            + (contextWillHide ? _lastExpandedContextChromeHeight : 0)
            + (filterWillHide && ActiveFilterStrip.Visibility == Visibility.Visible ? _lastExpandedFilterChromeHeight : 0);
        if (_attachedWallpaperScrollViewer is { } sv
            && sv.ScrollableHeight < extraDelta + HeaderCollapseController.DefaultExpandThreshold + 32)
        {
            ResetHeaderCollapse(refreshLayout: true);
            return;
        }
        UpdateToolbarLayout(headerTransitionOnly: true);
    }

    private void CacheExpandedHeaderHeights()
    {
        if (_headerCollapse.IsCollapsed) return;
        if (CategoryBar.Visibility == Visibility.Visible && CategoryBar.ActualHeight > 0)
            _lastExpandedCategoryBarHeight = CategoryBar.ActualHeight;
        if (LibraryContextChrome.Visibility == Visibility.Visible && LibraryContextChrome.ActualHeight > 0)
            _lastExpandedContextChromeHeight = LibraryContextChrome.ActualHeight;
        if (LibraryFilterChrome.Visibility == Visibility.Visible && ActiveFilterStrip.Visibility == Visibility.Visible && LibraryFilterChrome.ActualHeight > 0)
            _lastExpandedFilterChromeHeight = LibraryFilterChrome.ActualHeight;
        if (_firstRunBannerActive && FirstRunWelcomeBanner.Visibility == Visibility.Visible && FirstRunWelcomeBanner.ActualHeight > 0)
            _lastExpandedFirstRunBannerHeight = FirstRunWelcomeBanner.ActualHeight + 10;
    }

    private double EstimateCollapsibleHeaderDelta()
    {
        double width = Workspace.ActualWidth;
        bool dock = App.Current.IsDockMode;
        bool small = dock || width is > 0 and < 530;
        var themes = ThemeService.Active;
        var prefs = themes.Current;
        bool scene = themes.ShowScene;
        double expandedMasthead = ComputeExpandedMastheadHeight(width, small, scene, prefs);
        double collapsedMasthead = ComputeCollapsedMastheadHeight(small);
        double delta = Math.Max(0, expandedMasthead - collapsedMasthead);

        bool sets = WallpaperSetsToggle.IsChecked == true;
        if (sets) return delta;

        var region = GetHeaderFocusRegion();
        if (!KeepCategoryBarVisibleWhileCollapsed(region))
            delta += CategoryBar.Visibility == Visibility.Visible && CategoryBar.ActualHeight > 0
                ? CategoryBar.ActualHeight : _lastExpandedCategoryBarHeight;

        bool hasContextPanel = ClassificationPanel.Visibility == Visibility.Visible
            || PendingReviewPanel.Visibility == Visibility.Visible
            || SceneryModePanel.Visibility == Visibility.Visible;
        if (hasContextPanel && !KeepContextChromeVisibleWhileCollapsed(region))
            delta += LibraryContextChrome.Visibility == Visibility.Visible && LibraryContextChrome.ActualHeight > 0
                ? LibraryContextChrome.ActualHeight : _lastExpandedContextChromeHeight;

        if (ActiveFilterStrip.Visibility == Visibility.Visible && !KeepFilterChromeVisibleWhileCollapsed(region))
            delta += LibraryFilterChrome.Visibility == Visibility.Visible && LibraryFilterChrome.ActualHeight > 0
                ? LibraryFilterChrome.ActualHeight : _lastExpandedFilterChromeHeight;

        if (_firstRunBannerActive && FirstRunWelcomeBanner.Visibility == Visibility.Visible)
            delta += FirstRunWelcomeBanner.ActualHeight > 0
                ? FirstRunWelcomeBanner.ActualHeight + 10 : _lastExpandedFirstRunBannerHeight;

        return delta;
    }

    private static double ComputeExpandedMastheadHeight(double width, bool small, bool scene, AppearanceSettings prefs) =>
        !scene || prefs.CompactHeader ? (small ? 62 : 78)
        : small ? 94 : Math.Clamp(width * .16, 112, 196);

    private static double ComputeCollapsedMastheadHeight(bool small) => small ? 42 : 48;

    // ---- Collapsed presentation: surface, typography, button chrome ------------------------------

    private Brush UpdateCollapsedTopTitleScrimBrush(bool useLightBar, bool isHighContrast)
    {
        if (isHighContrast)
            return ThemeService.Brush("BackgroundBrush");

        byte peak = ComputeCollapsedTopTitleScrimPeakAlpha(useLightBar, isHighContrast);
        byte mid = (byte)Math.Round(peak * 0.74);
        byte tail = (byte)Math.Round(peak * 0.30);
        Color tint = useLightBar
            ? Color.FromArgb(0xFF, 0xF6, 0xF8, 0xFB)
            : Color.FromArgb(0xFF, 0x0B, 0x0E, 0x14);
        return UpdateGlaze(
            ref _collapsedTopTitleScrimBrush,
            tint,
            diagonal: false,
            (0.00, peak),
            (0.50, mid),
            (0.78, tail),
            (1.00, 0));
    }

    /// <summary>Resolves collapsed-bar brushes once per theme change (never on the scroll path).</summary>
    private void RefreshCollapsedChromeBrushes()
    {
        var themes = ThemeService.Active;
        bool useLightBar = themes.IsLightAdaptiveSurface();
        bool useTopTitleScrim = !themes.IsHighContrast && (themes.ShowScene || themes.Translucent);
        _collapsedSurfaceBrush = useTopTitleScrim
            ? UpdateCollapsedTopTitleScrimBrush(useLightBar, themes.IsHighContrast)
            : ThemeService.Brush("BackgroundBrush");

        if (themes.ShowScene)
        {
            _sceneHairlineBrush ??= new SolidColorBrush();
            _sceneForegroundBrush ??= new SolidColorBrush();
            _sceneCaptionBrush ??= new SolidColorBrush();
            _sceneHairlineBrush.Color = useLightBar ? SceneCollapsedLightHairlineColor : SceneCollapsedDarkHairlineColor;
            _sceneForegroundBrush.Color = useLightBar ? SceneCollapsedLightForegroundColor : Microsoft.UI.Colors.White;
            _sceneCaptionBrush.Color = useLightBar ? SceneCollapsedLightCaptionColor : SceneCollapsedDarkCaptionColor;
            _collapsedHairlineBrush = _sceneHairlineBrush;
            _collapsedForegroundBrush = _sceneForegroundBrush;
            _collapsedCaptionBrush = _sceneCaptionBrush;
        }
        else
        {
            _collapsedHairlineBrush = ThemeService.Brush("BorderBrush");
            _collapsedForegroundBrush = ThemeService.Brush("TextPrimaryBrush");
            _collapsedCaptionBrush = ThemeService.Brush("TextSecondaryBrush");
        }
        var accent = themes.AccentColor;
        _compactAccentFillBrush ??= new SolidColorBrush();
        _compactAccentFillBrush.Color = Color.FromArgb(CompactAccentFillAlpha, accent.R, accent.G, accent.B);
    }

    private void SyncCollapsedSkyShade(bool collapsed)
    {
        if (SkyShade is null) return;
        var themes = ThemeService.Active;
        if (!themes.ShowScene || themes.SuppressFollowArtwork)
        {
            SkyShade.Opacity = 0d;
            return;
        }
        // Collapsed Light Mode bars lock dark charcoal ink (#14181F); never leave a dark SkyShade beneath it.
        if (collapsed && themes.IsLightAdaptiveSurface())
        {
            SkyShade.Opacity = 0d;
            return;
        }
        var titleDecision = themes.BannerTitleReadability;
        SkyShade.Opacity = titleDecision.UseDarkInk ? 0d : (titleDecision.UseShadow ? 0.55 : 1d);
    }

    private static TextReadabilityDecision ResolveCollapsedHeaderShadowDecision(ThemeService themes)
    {
        var prefs = themes.Current;
        if (themes.IsHighContrast || prefs.LowMemory || prefs.TextReadability == TextReadabilityMode.Off)
            return new TextReadabilityDecision(themes.IsLightAdaptiveSurface(), false, TextReadabilityMath.DarkShadowColor, 0f, 0f);

        if (!themes.ShowScene || themes.SuppressFollowArtwork)
            return themes.BannerTitleReadability;

        bool useLightBar = themes.IsLightAdaptiveSurface();
        var titleStats = themes.CurrentReadabilityStats.BannerTitle;
        if (!useLightBar)
        {
            float opacity = FolderChromeReadabilityMath.ComputeShadowOpacity(titleStats.MeanLuma, titleStats.LumaStdDev);
            if (themes.Translucent && prefs.Surface < 55)
                opacity = Math.Max(opacity, 0.44f);
            if (prefs.TextReadability == TextReadabilityMode.AlwaysShadow)
                opacity = Math.Max(opacity, TextReadabilityMath.AlwaysShadowDarkOpacity);
            return new TextReadabilityDecision(
                UseDarkInk: false,
                UseShadow: true,
                ShadowColor: TextReadabilityMath.DarkShadowColor,
                ShadowBlurRadius: FolderChromeReadabilityMath.TightShadowBlurRadius,
                ShadowOpacity: opacity,
                ShadowOffsetY: FolderChromeReadabilityMath.TightShadowDropOffsetY,
                TightGlyphShadow: true);
        }

        bool needsLightHalo = prefs.TextReadability == TextReadabilityMode.AlwaysShadow
            || titleStats.MeanLuma < 0.72
            || titleStats.LumaStdDev >= FolderChromeReadabilityMath.TightShadowBusyMinStdDev;
        if (!needsLightHalo)
            return new TextReadabilityDecision(true, false, TextReadabilityMath.LightShadowColor, 0f, 0f);

        float lightOpacity = prefs.TextReadability == TextReadabilityMode.AlwaysShadow
            ? TextReadabilityMath.AlwaysShadowLightOpacity
            : 0.54f;
        return new TextReadabilityDecision(
            UseDarkInk: true,
            UseShadow: true,
            ShadowColor: TextReadabilityMath.LightShadowColor,
            ShadowBlurRadius: FolderChromeReadabilityMath.TightShadowBlurRadius,
            ShadowOpacity: lightOpacity,
            ShadowOffsetY: FolderChromeReadabilityMath.TightShadowDropOffsetY,
            TightGlyphShadow: true);
    }

    private void SyncCompactHeroOpacity(bool collapsed, bool animate)
    {
        if (Sky is null) return;
        float target = collapsed ? 0f : 1f;
        var visual = ElementCompositionPreview.GetElementVisual(Sky);
        if (!animate || !ThemeService.Active.Animations)
        {
            visual.StopAnimation("Opacity");
            visual.Opacity = target;
            return;
        }

        _headerMotionTouched = true;
        var compositor = visual.Compositor;
        // 140ms CubicEase out: hero image smoothly dissolves out on compact transition and returns on expand.
        var easing = _heroFadeEasing ??= compositor.CreateCubicBezierEasingFunction(new Vector2(0.33f, 1.0f), new Vector2(0.68f, 1.0f));
        using var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(1f, target, easing);
        fade.Duration = TimeSpan.FromMilliseconds(CompactHeroFadeDurationMs);
        visual.StopAnimation("Opacity");
        visual.StartAnimation("Opacity", fade);
    }

    private void ApplyCollapsedSurface(bool collapsed, double height)
    {
        bool transitionChanged = collapsed != _wasHeaderCollapsed;
        _wasHeaderCollapsed = collapsed;
        SyncCompactHeroOpacity(collapsed, animate: transitionChanged);

        if (!collapsed)
        {
            CollapsedSurface.Visibility = Visibility.Collapsed;
            SyncCollapsedSkyShade(collapsed: false);
            return;
        }
        if (_collapsedSurfaceBrush is null) RefreshCollapsedChromeBrushes();
        var themes = ThemeService.Active;
        bool useOverhang = !themes.IsHighContrast && (themes.ShowScene || themes.Translucent);
        CollapsedSurface.Height = height + (useOverhang ? CompactHeaderScrimOverhangPx : 0.0);
        CollapsedSurface.Background = _collapsedSurfaceBrush;
        CollapsedSurface.BorderThickness = new Thickness(0);
        CollapsedSurface.BorderBrush = null;
        CollapsedSurface.Visibility = Visibility.Visible;
        SyncCollapsedSkyShade(collapsed: true);
    }

    /// <summary>Collapsed bars use the functional UI font; the expanded hero keeps the theme's fonts.</summary>
    private void ApplyHeaderTypography(bool collapsed)
    {
        if (collapsed)
        {
            if (_collapsedForegroundBrush is null) RefreshCollapsedChromeBrushes();
            LibraryHeading.FontFamily = FunctionalHeaderFont;
            LibraryHeading.FontSize = CompactHeaderTitleFontSize;
            LibraryHeading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            LibraryHeading.LineHeight = 20;
            LibraryCaption.FontFamily = FunctionalHeaderFont;
            LibraryCaption.FontSize = CompactHeaderCaptionFontSize;
            Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(LibraryCaption, FontNumeralAlignment.Tabular);
            LibraryHeading.Foreground = _collapsedForegroundBrush;
            LibraryCaption.Foreground = _collapsedCaptionBrush;
            ApplyBannerTextShadow(collapsed: true);
            return;
        }
        if (_heroHeadingFont is not null) LibraryHeading.FontFamily = _heroHeadingFont;
        if (_heroCaptionFont is not null) LibraryCaption.FontFamily = _heroCaptionFont;
        LibraryHeading.LineHeight = 34;
        if (_heroHeadingBrush is not null) LibraryHeading.Foreground = _heroHeadingBrush;
        if (_heroCaptionBrush is not null) LibraryCaption.Foreground = _heroCaptionBrush;
        ApplyBannerTextShadow(collapsed: false);
    }

    /// <summary>
    /// Expanded header buttons keep the dark glass SceneButton over artwork; collapsed bars switch to
    /// quiet ghost buttons whose foreground follows the collapsed surface (dark scene or theme solid).
    /// </summary>
    private void ApplyHeaderButtonChrome(bool collapsed, bool small)
    {
        _sceneButtonStyle ??= (Style)Resources["SceneButton"];
        _compactHeaderButtonStyle ??= (Style)Application.Current.Resources["CompactHeaderButton"];
        if (collapsed && _collapsedForegroundBrush is null) RefreshCollapsedChromeBrushes();
        ApplySwitchableHeaderButton(MenuButton, collapsed, small);
        ApplySwitchableHeaderButton(AppearanceButton, collapsed, small);
        ApplySwitchableHeaderButton(WindowModeButton, collapsed, small);
        ApplySwitchableHeaderButton(CloseSidebarButton, collapsed, small);
        if (!collapsed) return;
        ApplyCompactOnlyHeaderButton(CompactBackButton, 32);
        ApplyCompactOnlyHeaderButton(CompactExpandButton, 32);
        ApplyCompactOnlyHeaderButton(CompactSearchButton, 32);
        CompactActionsDivider.Background = _collapsedHairlineBrush;
    }

    private void ApplySwitchableHeaderButton(Button button, bool collapsed, bool small)
    {
        var themes = ThemeService.Active;
        bool lightNoScene = !collapsed && !themes.ShowScene && themes.Mode == ElementTheme.Light;
        var style = (collapsed || lightNoScene) ? _compactHeaderButtonStyle : _sceneButtonStyle;
        if (!ReferenceEquals(button.Style, style)) button.Style = style;
        if (collapsed)
        {
            ClearLightScenePillOverrides(button);
            button.Foreground = _collapsedForegroundBrush;
            button.Height = 32;
            button.MinWidth = 32;
            return;
        }
        if (lightNoScene)
        {
            ClearLightScenePillOverrides(button);
            button.Foreground = ThemeService.Brush("TextPrimaryBrush");
            button.Height = 32;
            button.MinWidth = 32;
            return;
        }
        bool useLightScene = themes.IsLightAdaptiveSurface() && !themes.IsHighContrast;
        if (useLightScene)
        {
            _lightSceneBgBrush ??= new SolidColorBrush(Color.FromArgb(0xE0, 0xF7, 0xF9, 0xFC));
            _lightSceneBorderBrush ??= new SolidColorBrush(Color.FromArgb(0x2E, 0x0F, 0x17, 0x2A));
            _lightSceneFgBrush ??= new SolidColorBrush(SceneCollapsedLightForegroundColor);
            _lightSceneHoverBgBrush ??= new SolidColorBrush(Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF));
            _lightScenePressedBgBrush ??= new SolidColorBrush(Color.FromArgb(0xD4, 0xEB, 0xF0, 0xF7));
            _lightSceneHoverBorderBrush ??= new SolidColorBrush(Color.FromArgb(0x42, 0x0F, 0x17, 0x2A));
            _lightScenePressedBorderBrush ??= new SolidColorBrush(Color.FromArgb(0x52, 0x0F, 0x17, 0x2A));
            _lightSceneHoverFgBrush ??= new SolidColorBrush(Color.FromArgb(0xFF, 0x0B, 0x0E, 0x14));
            button.Background = _lightSceneBgBrush;
            button.BorderBrush = _lightSceneBorderBrush;
            button.Foreground = _lightSceneFgBrush;
            button.Resources["ButtonBackgroundPointerOver"] = _lightSceneHoverBgBrush;
            button.Resources["ButtonBackgroundPressed"] = _lightScenePressedBgBrush;
            button.Resources["ButtonBorderBrushPointerOver"] = _lightSceneHoverBorderBrush;
            button.Resources["ButtonBorderBrushPressed"] = _lightScenePressedBorderBrush;
            button.Resources["ButtonForegroundPointerOver"] = _lightSceneHoverFgBrush;
            button.Resources["ButtonForegroundPressed"] = _lightSceneHoverFgBrush;
        }
        else
        {
            ClearLightScenePillOverrides(button);
        }
        button.ClearValue(FrameworkElement.HeightProperty);
        button.ClearValue(FrameworkElement.MinWidthProperty);
    }

    private static void ClearLightScenePillOverrides(Button button)
    {
        button.ClearValue(Control.BackgroundProperty);
        button.ClearValue(Control.BorderBrushProperty);
        button.ClearValue(Control.ForegroundProperty);
        button.Resources.Remove("ButtonBackgroundPointerOver");
        button.Resources.Remove("ButtonBackgroundPressed");
        button.Resources.Remove("ButtonBorderBrushPointerOver");
        button.Resources.Remove("ButtonBorderBrushPressed");
        button.Resources.Remove("ButtonForegroundPointerOver");
        button.Resources.Remove("ButtonForegroundPressed");
    }

    private void ApplyCompactOnlyHeaderButton(Button button, double height)
    {
        button.Foreground = _collapsedForegroundBrush;
        button.Height = height;
        button.MinWidth = height;
    }

    // ---- Active-context pill & compact back --------------------------------------------------------

    /// <summary>
    /// Keeps the collapsed bar answering "where am I / what am I viewing / how do I refine it":
    /// one actionable pill summarising search, folder search, filter count or custom sort.
    /// Counts come from business state, never from the chip panel.
    /// </summary>
    private void UpdateCompactHeaderContext()
    {
        if (CompactBackButton.Visibility == Visibility.Visible)
        {
            CompactBackButton.IsEnabled = ClassificationUp.IsEnabled;
            string back = UiText.Get("返回上一级 · Alt+↑");
            string path = _folderPath.Depth >= 2 ? string.Join(" › ", _folderPath.Folders.Select(folder => folder.Name)) : "";
            ToolTipService.SetToolTip(CompactBackButton, path.Length > 0 ? back + "\n" + path : back);
            AutomationProperties.SetName(CompactBackButton, path.Length > 0 ? back + " · " + path : back);
        }
        if (CompactSearchButton.Visibility != Visibility.Visible || ViewModel is null) return;

        double width = Workspace.ActualWidth;
        bool small = App.Current.IsDockMode || width is > 0 and < 530;
        bool scenery = ViewModel.GeneralSceneryOnly;
        string search = ViewModel.SearchText?.Trim() ?? "";
        string folderQuery = IsShowingClassificationFolders && !_showingPendingReviews && !scenery
            ? ClassificationFolderSearch.Text?.Trim() ?? "" : "";
        int filters = scenery ? 0
            : (ViewModel.AgeRatings != WallpaperRatingFilter.All ? 1 : 0)
            + (ViewModel.MissingCharacterOnly ? 1 : 0)
            + (ViewModel.UnclassifiedOnly ? 1 : 0)
            + (ViewModel.WorkshopFavoriteFilter is not null ? 1 : 0)
            + (ViewModel.ThemeCachedOnly ? 1 : 0);
        var sortRules = ViewModel.GallerySortRules;
        string sortText = sortRules.Count > 0 ? FormatSortSummary(sortRules) : "";

        string glyph = "\uE721";
        string text = "";
        string extraSearch = "";
        string filterCount = filters > 0 ? filters.ToString(CultureInfo.CurrentCulture) : "";
        if (search.Length > 0 || folderQuery.Length > 0)
        {
            _compactContextTarget = search.Length > 0 ? CompactContextTarget.Search : CompactContextTarget.FolderSearch;
            text = search.Length > 0 ? search : UiText.Format($"本层 · {folderQuery}");
            if (search.Length > 0 && folderQuery.Length > 0) extraSearch = "+1";
        }
        else if (filters > 0)
        {
            _compactContextTarget = CompactContextTarget.Filters;
            glyph = "\uE71C";
            text = UiText.Get("筛选");
        }
        else if (sortText.Length > 0)
        {
            _compactContextTarget = CompactContextTarget.Sort;
            glyph = "\uE8CB";
            text = sortText;
        }
        else
        {
            _compactContextTarget = CompactContextTarget.Search;
        }

        bool active = search.Length > 0 || folderQuery.Length > 0 || filters > 0 || sortText.Length > 0;
        bool showText = !small && text.Length > 0;
        bool searchLed = _compactContextTarget is CompactContextTarget.Search or CompactContextTarget.FolderSearch;
        // With a visible query, filters read as "· N"; icon-only (narrow) pills keep just the numbers.
        string count = searchLed
            ? JoinNonEmpty(extraSearch, filterCount.Length > 0 ? (showText ? "· " + filterCount : filterCount) : "")
            : filterCount;

        CompactContextIcon.Glyph = glyph;
        CompactContextText.Text = showText ? text : "";
        CompactContextText.Visibility = showText ? Visibility.Visible : Visibility.Collapsed;
        CompactContextCount.Text = count;
        CompactContextCount.Visibility = count.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        CompactSearchButton.MaxWidth = width >= 760 ? 184 : width >= 640 ? 152 : 120;
        CompactSearchButton.Padding = showText || count.Length > 0 ? new Thickness(10, 0, 10, 0) : new Thickness(0);
        if (active)
        {
            if (_compactAccentFillBrush is null) RefreshCollapsedChromeBrushes();
            CompactSearchButton.Background = _compactAccentFillBrush;
        }
        else
        {
            CompactSearchButton.ClearValue(Control.BackgroundProperty);
        }

        string description;
        if (!active)
        {
            description = UiText.Get("搜索壁纸 · Ctrl+F / Ctrl+K");
            ToolTipService.SetToolTip(CompactSearchButton, description);
            AutomationProperties.SetName(CompactSearchButton, description);
            return;
        }
        var parts = new List<string>(4);
        if (search.Length > 0) parts.Add(UiText.Format($"搜索：{search}"));
        if (folderQuery.Length > 0) parts.Add(UiText.Format($"本层搜索：{folderQuery}"));
        if (filters > 0) parts.Add(UiText.Format($"筛选 {filters} 项"));
        if (sortText.Length > 0) parts.Add(UiText.Format($"排序：{sortText}"));
        ToolTipService.SetToolTip(CompactSearchButton, string.Join("\n", parts));
        AutomationProperties.SetName(CompactSearchButton, string.Join(" · ", parts));
    }

    private static string JoinNonEmpty(string first, string second) =>
        first.Length == 0 ? second : second.Length == 0 ? first : first + " " + second;

    // ---- Scroll handling (anti-jitter state machine lives in HeaderCollapseController) -----------

    private void WallpaperScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (sender is not ScrollViewer sv || ViewModel is null || ViewModel.IsLoading) return;
        if (WallpaperSetsHost.Visibility == Visibility.Visible) return;
        HandleActiveScrollChanged(sv.VerticalOffset, sv.ScrollableHeight);
    }

    private void WallpaperSetsView_ScrollOffsetChanged(double verticalOffset, double scrollableHeight)
    {
        if (ViewModel is null || WallpaperSetsHost.Visibility != Visibility.Visible) return;
        HandleActiveScrollChanged(verticalOffset, scrollableHeight);
    }

    private void WallpaperSetsView_ScrollResetRequested()
    {
        if (WallpaperSetsHost.Visibility == Visibility.Visible)
            ResetHeaderCollapse(refreshLayout: true);
    }

    private void HandleActiveScrollChanged(double verticalOffset, double scrollableHeight)
    {
        _lastObservedScrollOffset = verticalOffset;
        _lastObservedScrollableHeight = scrollableHeight;
        long now = Environment.TickCount64;

        // Avoid VisualTree focus walks and ~15 WinRT property reads on every ViewChanged tick
        // when the controller cannot collapse (already collapsed or still below collapse threshold).
        bool canCollapseNow = !_headerCollapse.IsCollapsed && verticalOffset >= _headerCollapse.CollapseThreshold;
        bool blockCollapse = canCollapseNow && HasBlockingHeaderInteraction();
        double collapsibleDelta = canCollapseNow && !blockCollapse ? EstimateCollapsibleHeaderDelta() : 0;

        var result = _headerCollapse.Evaluate(
            verticalOffset,
            scrollableHeight,
            collapsibleDelta,
            now,
            blockCollapse);

        if (result.Changed)
        {
            StopHeaderCollapseLockoutTimer();
            ApplyHeaderCollapseTransition(result.IsCollapsed);
            return;
        }

        if (result.DeferredByLockout)
            ScheduleHeaderCollapseLockoutRecheck(_headerCollapse.LockoutRemainingMs(now));
    }

    private void ScheduleHeaderCollapseLockoutRecheck(long remainingMs)
    {
        if (_headerCollapseLockoutTimer is null)
        {
            _headerCollapseLockoutTimer = new DispatcherTimer();
            _headerCollapseLockoutTimer.Tick += HeaderCollapseLockoutTimer_Tick;
        }
        _headerCollapseLockoutTimer.Stop();
        _headerCollapseLockoutTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(16, remainingMs + 12));
        _headerCollapseLockoutTimer.Start();
    }

    private void StopHeaderCollapseLockoutTimer()
    {
        if (_headerCollapseLockoutTimer is null) return;
        _headerCollapseLockoutTimer.Stop();
    }

    private void HeaderCollapseLockoutTimer_Tick(object? sender, object e)
    {
        StopHeaderCollapseLockoutTimer();
        if (ViewModel is null || ViewModel.IsLoading) return;
        if (WallpaperSetsHost.Visibility == Visibility.Visible)
        {
            HandleActiveScrollChanged(_lastObservedScrollOffset, _lastObservedScrollableHeight);
        }
        else if (_attachedWallpaperScrollViewer is { } sv)
        {
            HandleActiveScrollChanged(sv.VerticalOffset, sv.ScrollableHeight);
        }
    }

    /// <summary>
    /// Ensures native window caption buttons match whichever theme-mode surface sits directly beneath
    /// them (the docked right-hand Studio sidebar or the collapsed sticky header bar), preventing
    /// white-on-light invisible caption glyphs when a dark scene banner is active in Light Mode.
    /// </summary>
    private void SyncTitleBarCaptionForActiveSurface()
    {
        var themes = ThemeService.Active;
        bool sidebarDocked = WallpaperConfigSidebarHost?.Visibility == Visibility.Visible;
        bool collapsedScene = _headerCollapse.IsCollapsed && themes.ShowScene;
        if (!sidebarDocked && !collapsedScene)
            return;
        try
        {
            if (!Microsoft.UI.Windowing.AppWindowTitleBar.IsCustomizationSupported()
                || App.Current.IsDockMode
                || App.Current.MainWindow.AppWindow.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter)
                return;
            var mainWindow = App.Current.MainWindow;
            if (!mainWindow.ExtendsContentIntoTitleBar)
                return;

            var title = mainWindow.AppWindow.TitleBar;
            bool useLightSurface = themes.IsLightAdaptiveSurface();
            var fg = themes.IsHighContrast
                ? ThemeService.Brush("TextPrimaryBrush").Color
                : useLightSurface ? SceneCollapsedLightForegroundColor : Microsoft.UI.Colors.White;
            title.BackgroundColor = title.ButtonBackgroundColor = title.InactiveBackgroundColor = title.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
            title.ForegroundColor = title.ButtonForegroundColor = title.ButtonHoverForegroundColor = title.ButtonPressedForegroundColor = fg;
            title.InactiveForegroundColor = title.ButtonInactiveForegroundColor = Color.FromArgb(196, fg.R, fg.G, fg.B);
            title.ButtonHoverBackgroundColor = useLightSurface ? Color.FromArgb(28, 0, 0, 0) : Color.FromArgb(40, fg.R, fg.G, fg.B);
            title.ButtonPressedBackgroundColor = useLightSurface ? Color.FromArgb(48, 0, 0, 0) : Color.FromArgb(66, fg.R, fg.G, fg.B);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ObjectDisposedException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine($"SyncTitleBarCaptionForActiveSurface skipped: {ex.Message}");
        }
    }

    private void ApplyHeaderCollapseTransition(bool collapsed)
    {
        // Single-shot layout swap; Masthead.Height is never frame-animated and the ScrollViewer is never
        // ChangeView()-compensated, so inertia, lockout and short-content guards stay authoritative.
        ThemeService.Active.SetHeaderCollapsed(collapsed);
        SyncTitleBarCaptionForActiveSurface();
        UpdateToolbarLayout(headerTransitionOnly: true);
        if (!collapsed && ClassificationPanel.Visibility == Visibility.Visible)
        {
            double folderWidth = ClassificationToolbar.ActualWidth > 0 ? ClassificationToolbar.ActualWidth : Workspace.ActualWidth;
            if (folderWidth > 0) UpdateFolderLayout(folderWidth);
        }
        PlayHeaderCollapseMicroMotion(collapsed);
    }

    // ---- Motion -------------------------------------------------------------------------------------

    private void PlayHeaderCollapseMicroMotion(bool collapsed)
    {
        if (!ThemeService.Active.Animations) return;
        _headerMotionTouched = true;
        if (collapsed)
        {
            AnimateHeaderElement(MastheadTitleGrid, fromOffsetY: 3f, fromOpacity: 0.90f, durationMs: 125);
            if (CollapsedSurface.Visibility == Visibility.Visible)
                AnimateHeaderElement(CollapsedSurface, 0f, 0.82f, 130, translate: false);
            if (CompactBackButton.Visibility == Visibility.Visible)
                AnimateHeaderElement(CompactBackButton, 0f, 0.65f, 110, translate: false);
            if (CompactSearchButton.Visibility == Visibility.Visible)
                AnimateHeaderElement(CompactSearchButton, 0f, 0.65f, 110, translate: false);
            AnimateHeaderElement(CompactExpandButton, 0f, 0.65f, 110, translate: false);
            return;
        }
        AnimateHeaderElement(MastheadTitleGrid, fromOffsetY: -3f, fromOpacity: 0.90f, durationMs: 150);
        if (CategoryBar.Visibility == Visibility.Visible)
            AnimateHeaderElement(CategoryBar, -5f, 0.75f, 155);
        if (FirstRunWelcomeBanner.Visibility == Visibility.Visible)
            AnimateHeaderElement(FirstRunWelcomeBanner, -4f, 0.80f, 160);
        if (LibraryContextChrome.Visibility == Visibility.Visible)
            AnimateHeaderElement(LibraryContextChrome, -4f, 0.80f, 165);
        if (LibraryFilterChrome.Visibility == Visibility.Visible && ActiveFilterStrip.Visibility == Visibility.Visible)
            AnimateHeaderElement(LibraryFilterChrome, -3f, 0.85f, 165);
    }

    private void AnimateHeaderElement(UIElement target, float fromOffsetY, float fromOpacity, int durationMs, bool translate = true)
    {
        var visual = ElementCompositionPreview.GetElementVisual(target);
        var compositor = visual.Compositor;
        var easing = _headerMotionEasing ??= compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0f), new Vector2(0f, 1f));
        var duration = TimeSpan.FromMilliseconds(durationMs);

        var opacity = compositor.CreateScalarKeyFrameAnimation();
        opacity.InsertKeyFrame(0f, fromOpacity);
        opacity.InsertKeyFrame(1f, 1f, easing);
        opacity.Duration = duration;
        visual.StartAnimation("Opacity", opacity);

        if (!translate) return;
        ElementCompositionPreview.SetIsTranslationEnabled(target, true);
        var offset = compositor.CreateScalarKeyFrameAnimation();
        offset.InsertKeyFrame(0f, fromOffsetY);
        offset.InsertKeyFrame(1f, 0f, easing);
        offset.Duration = duration;
        visual.StartAnimation("Translation.Y", offset);
    }

    /// <summary>
    /// Stops any in-flight header motion and snaps visuals to their final state, e.g. when low-resource
    /// mode, high contrast or system "animation effects off" flips mid-transition.
    /// </summary>
    private void StopHeaderMotion()
    {
        if (!_headerMotionTouched) return;
        _headerMotionTouched = false;
        ResetHeaderVisual(MastheadTitleGrid, translated: true);
        ResetHeaderVisual(CategoryBar, translated: true);
        ResetHeaderVisual(FirstRunWelcomeBanner, translated: true);
        ResetHeaderVisual(LibraryContextChrome, translated: true);
        ResetHeaderVisual(LibraryFilterChrome, translated: true);
        ResetHeaderVisual(CollapsedSurface, translated: false);
        ResetHeaderVisual(CompactBackButton, translated: false);
        ResetHeaderVisual(CompactSearchButton, translated: false);
        ResetHeaderVisual(CompactExpandButton, translated: false);
        if (Sky is not null)
        {
            var skyVisual = ElementCompositionPreview.GetElementVisual(Sky);
            skyVisual.StopAnimation("Opacity");
            skyVisual.Opacity = _headerCollapse.IsCollapsed ? 0f : 1f;
        }
    }

    private static void ResetHeaderVisual(UIElement target, bool translated)
    {
        var visual = ElementCompositionPreview.GetElementVisual(target);
        visual.StopAnimation("Opacity");
        visual.Opacity = 1f;
        if (!translated) return;
        ElementCompositionPreview.SetIsTranslationEnabled(target, true);
        visual.StopAnimation("Translation.Y");
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
    }

    // ---- Manual expand / reset / clicks ------------------------------------------------------------

    private void ExpandHeaderManually()
    {
        StopHeaderCollapseLockoutTimer();
        double currentOffset = WallpaperSetsHost.Visibility == Visibility.Visible
            ? _lastObservedScrollOffset
            : _attachedWallpaperScrollViewer?.VerticalOffset ?? 0;
        if (_headerCollapse.ExpandManually(currentOffset, Environment.TickCount64))
            ApplyHeaderCollapseTransition(collapsed: false);
    }

    private void ResetHeaderCollapse(bool refreshLayout = true)
    {
        StopHeaderCollapseLockoutTimer();
        _lastObservedScrollOffset = 0;
        _lastObservedScrollableHeight = 0;
        if (_headerCollapse.Reset())
        {
            ThemeService.Active.SetHeaderCollapsed(false);
            if (refreshLayout)
                UpdateToolbarLayout();
        }
    }

    private void CompactExpandButton_Click(object sender, RoutedEventArgs e) => ExpandHeaderManually();

    private void CompactSearchButton_Click(object sender, RoutedEventArgs e)
    {
        var target = _compactContextTarget;
        ExpandHeaderManually();
        switch (target)
        {
            case CompactContextTarget.FolderSearch:
                FocusAfterHeaderExpand(ClassificationFolderSearch, FocusState.Programmatic);
                break;
            case CompactContextTarget.Filters:
                // Keyboard focus draws the focus rect so the eye lands on the filter entry.
                FocusAfterHeaderExpand(AgeRatingButton, FocusState.Keyboard);
                break;
            case CompactContextTarget.Sort:
                // Low priority lets the freshly shown CategoryBar complete layout before anchoring the flyout.
                DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
                {
                    if (!CanTouchUi) return;
                    if (CategoryBar.Visibility == Visibility.Visible && GallerySortButton.Visibility == Visibility.Visible)
                        GallerySortButton_Click(GallerySortButton, new RoutedEventArgs());
                });
                break;
            default:
                FocusAfterHeaderExpand(SearchBox, FocusState.Programmatic);
                break;
        }
    }

    private void FocusAfterHeaderExpand(Control control, FocusState state)
    {
        if (TryFocus()) return;
        DispatcherQueue.TryEnqueue(() => { if (CanTouchUi) TryFocus(); });

        bool TryFocus()
        {
            if (!control.Focus(state)) return false;
            if (control is TextBox box) box.SelectAll();
            return true;
        }
    }
}
