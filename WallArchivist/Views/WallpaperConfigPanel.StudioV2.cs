using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Controls;
using WallArchivist.Services;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;

namespace WallArchivist.Views;

internal sealed partial class WallpaperConfigPanel
{
    // Cached static JSON options and preset profiles to avoid repeated allocations on 60fps slider/color drags
    private static readonly FontFamily StudioMonoFont = new("Cascadia Mono, Consolas, Microsoft YaHei UI");

    private static readonly System.Text.Json.JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly System.Text.Json.JsonSerializerOptions IndentedJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly Dictionary<string, WallpaperFxProfile> BuiltInPresetProfiles = CreateBuiltInPresetProfileCache();

    private static Dictionary<string, WallpaperFxProfile> CreateBuiltInPresetProfileCache()
    {
        var map = new Dictionary<string, WallpaperFxProfile>(WallpaperFxPresets.All.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var preset in WallpaperFxPresets.All)
            map[preset.Id] = preset.CreateProfile();
        return map;
    }

    private static readonly LutToneCategory?[] LutCategoryOrder =
    [
        null,
        LutToneCategory.Warm,
        LutToneCategory.Cool,
        LutToneCategory.Film,
        LutToneCategory.Cyber,
        LutToneCategory.Retro,
        LutToneCategory.Dark,
        LutToneCategory.HighContrast,
        LutToneCategory.Fresh
    ];

    private MonitorFramingCanvas? _framingCanvas;
    private FrameworkElement? _framingStudioRoot;
    private FrameworkElement? _colorStudioRoot;
    private Expander? _rawAlignmentExpander;
    private TextBlock? _framingMonitorBadgeText;
    private TextBlock? _framingWallpaperBadgeText;
    private TextBlock? _framingReadoutText;
    private NumericScrubPill? _framingXPill;
    private NumericScrubPill? _framingYPill;
    private NumericScrubPill? _framingZoomPill;
    private ToggleButton? _framingStepToggle;
    private ToggleButton? _framingFlipToggle;
    private ColorTintPad2D? _colorTintPad;
    private NumericScrubPill? _tempPill;
    private NumericScrubPill? _tintPill;
    private bool _framingMicroStep;
    private DetectedFace? _cachedFace;
    private string? _cachedFaceImagePath;
    private MonitorGeometry _activeMonitorGeom = MonitorGeometry.Default16x10;
    private double _activeWallpaperAspect = 16.0 / 9.0;
    private WallpaperAspectInfo _activeAspectInfo = WallpaperAspectInfo.Unknown;

    // Color & LUT studio state
    private double _shadowMood;
    private int _baseBrightness = 50;
    private int _baseContrast = 50;
    private StudioScrubberBar? _shadowMoodSlider;
    private TextBlock? _shadowMoodValueText;
    private DeckChipWrapPanel? _recipeChipsHost;
    private TextBlock? _recipeEmptyText;
    private Border? _activeLutSwatch;
    private TextBlock? _activeLutTitle;
    private TextBlock? _activeLutDesc;
    private TextBlock? _activeLutTagsHost;
    private ToggleButton? _lutBrowserToggle;
    private Border? _lutBrowserDrawer;
    private TextBox? _lutSearchBox;
    private StackPanel? _lutListHost;
    private LutToneCategory? _selectedLutCategory;
    private readonly Dictionary<LutToneCategory, ToggleButton> _lutCategoryChips = new();
    private ToggleButton? _lutAllCategoryChip;
    private string _activeLutId = "";
    private bool _suppressShadowMoodSync;

    // Unified Desktop GPU Atmosphere & Optical FX Studio state
    private WallpaperFxCoordinator? _fxCoordinator;
    private WallpaperFxProfile _fxProfile = WallpaperFxProfile.CreateDefault();
    private bool _suppressFxEvents;
    private DispatcherTimer? _fxCommitTimer;
    private string? _fxPendingCommitKey;
    private int _fxPendingCommitMonitor;
    private Border? _fxPausedNoticeBanner;
    private ToggleSwitch? _fxMasterToggle;
    private Border? _fxStatusBadge;
    private TextBlock? _fxStatusBadgeText;
    private Button? _fxResetAllBtn;
    private readonly Dictionary<string, Button> _fxPresetButtons = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Border> _fxPresetDots = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Action<WallpaperFxProfile>> _fxRefreshers = [];
    private TextBlock? _fxToneHeaderText;
    private TextBlock? _fxFilmHeaderText;
    private TextBlock? _fxAtmosHeaderText;
    private Expander? _fxToneExpander;
    private Expander? _fxFilmExpander;
    private Expander? _fxAtmosExpander;
    private FrameworkElement? _fxVignetteSubGroup;
    private FrameworkElement? _fxGrainSubGroup;
    private FrameworkElement? _fxScanlineSubGroup;
    private FrameworkElement? _fxStaticFogSubGroup;
    private FrameworkElement? _fxDynamicFogSubGroup;
    private FrameworkElement? _fxDustSubGroup;

    // Theme-aware instance-owned brushes for Studio V2 surfaces
    private readonly SolidColorBrush _studioCardBgBrush = new();
    private readonly SolidColorBrush _studioCardBorderBrush = new();
    private readonly SolidColorBrush _studioChipBgBrush = new();
    private readonly SolidColorBrush _studioTagBgBrush = new();
    private readonly SolidColorBrush _studioMutedFgBrush = new();
    private readonly SolidColorBrush _studioAccentTintBrush = new();
    private readonly SolidColorBrush _studioAccentBorderBrush = new();
    private readonly SolidColorBrush _studioSegmentTrackBgBrush = new();
    private readonly SolidColorBrush _studioSegmentBorderBrush = new();
    private readonly SolidColorBrush _studioSegmentActiveBgBrush = new();
    private readonly SolidColorBrush _studioPresetBgBrush = new();
    private readonly SolidColorBrush _studioGhostHoverBrush = new();
    private readonly SolidColorBrush _studioGhostPressedBrush = new();
    private readonly SolidColorBrush _studioHairlineBrush = new();

    private void ApplyStudioV2ThemeBrushes()
    {
        PaintSurface(applyPanelBackground: _isFloatingMode);
        var theme = ThemeService.Active;
        bool light = theme.Mode == ElementTheme.Light;
        var accent = ResolveAccentColor(theme);

        AlertInfoBrush.Color = Color.FromArgb(light ? (byte)34 : (byte)42, accent.R, accent.G, accent.B);
        _thumbImage.Stretch = Stretch.Uniform;

        if (theme.IsHighContrast)
        {
            var hcBg = ThemeService.Brush("BackgroundBrush").Color;
            var hcFg = ThemeService.Brush("TextPrimaryBrush").Color;
            var hcAccent = ThemeService.Brush("PrimaryBrush").Color;
            FooterBorderBrush.Color = hcFg;
            DividerBrush.Color = hcFg;
            SwatchBorderBrush.Color = hcFg;

            _studioCardBgBrush.Color = hcBg;
            _studioCardBorderBrush.Color = hcFg;
            _studioChipBgBrush.Color = hcBg;
            _studioTagBgBrush.Color = hcBg;
            _studioMutedFgBrush.Color = hcFg;
            _studioAccentTintBrush.Color = Color.FromArgb(72, hcAccent.R, hcAccent.G, hcAccent.B);
            _studioAccentBorderBrush.Color = hcAccent;

            _studioSegmentTrackBgBrush.Color = hcBg;
            _studioSegmentBorderBrush.Color = hcFg;
            _studioSegmentActiveBgBrush.Color = Color.FromArgb(72, hcAccent.R, hcAccent.G, hcAccent.B);
            _studioPresetBgBrush.Color = hcBg;
            _studioGhostHoverBrush.Color = Color.FromArgb(48, hcAccent.R, hcAccent.G, hcAccent.B);
            _studioGhostPressedBrush.Color = Color.FromArgb(80, hcAccent.R, hcAccent.G, hcAccent.B);
            _studioHairlineBrush.Color = hcFg;
        }
        else
        {
            FooterBorderBrush.Color = light ? Color.FromArgb(36, 15, 23, 42) : Color.FromArgb(34, 255, 255, 255);
            DividerBrush.Color = light ? Color.FromArgb(36, 15, 23, 42) : Color.FromArgb(36, 255, 255, 255);
            SwatchBorderBrush.Color = light ? Color.FromArgb(90, 15, 23, 42) : Color.FromArgb(120, 255, 255, 255);

            _studioCardBgBrush.Color = _glassBrushes.Card.Color;
            _studioCardBorderBrush.Color = _glassBrushes.Border.Color;
            _studioChipBgBrush.Color = _glassBrushes.Card.Color;
            _studioTagBgBrush.Color = _glassBrushes.Card.Color;
            _studioMutedFgBrush.Color = _glassBrushes.TextSecondary.Color;
            _studioAccentTintBrush.Color = _glassBrushes.CardOn.Color;
            _studioAccentBorderBrush.Color = _glassBrushes.BorderHover.Color;

            _studioSegmentTrackBgBrush.Color = _glassBrushes.Card.Color;
            _studioSegmentBorderBrush.Color = _glassBrushes.Border.Color;
            _studioSegmentActiveBgBrush.Color = _glassBrushes.CardOn.Color;
            _studioPresetBgBrush.Color = _glassBrushes.Card.Color;
            _studioGhostHoverBrush.Color = _glassBrushes.CardHover.Color;
            _studioGhostPressedBrush.Color = _glassBrushes.CardPressed.Color;
            _studioHairlineBrush.Color = WindowMaterialHelper.ToWinUiColor(_panelPalette.BorderHairline);
        }

        SyncWorkspaceTabTheme();
        _framingCanvas?.ApplyThemeBrushes();
        _tourChrome?.UpdateTheme(ThemeService.Brush("TextPrimaryBrush").Color, ThemeService.Brush("PrimaryBrush"));
    }

    private void ResetStudioV2References()
    {
        if (_framingCanvas is not null)
        {
            _framingCanvas.FramingChanged -= OnCanvasFramingChanged;
            _framingCanvas.Dispose();
            _framingCanvas = null;
        }
        _fxTourTarget = _recipeShelf = null;
        _framingStudioRoot = null;
        _colorStudioRoot = null;
        _rawAlignmentExpander = null;
        _framingMonitorBadgeText = null;
        _framingWallpaperBadgeText = null;
        _framingReadoutText = null;
        _framingXPill = null;
        _framingYPill = null;
        _framingZoomPill = null;
        _framingStepToggle = null;
        _framingFlipToggle = null;
        _colorTintPad = null;
        _tempPill = null;
        _tintPill = null;
        _shadowMoodSlider = null;
        _shadowMoodValueText = null;
        _recipeChipsHost = null;
        _recipeEmptyText = null;
        _activeLutSwatch = null;
        _activeLutTitle = null;
        _activeLutDesc = null;
        _activeLutTagsHost = null;
        _lutBrowserToggle = null;
        _lutBrowserDrawer = null;
        _lutSearchBox = null;
        _lutListHost = null;
        _lutCategoryChips.Clear();
        _lutAllCategoryChip = null;

        _fxPausedNoticeBanner = null;
        _fxMasterToggle = null;
        _fxStatusBadge = null;
        _fxStatusBadgeText = null;
        _fxResetAllBtn = null;
        _fxPresetButtons.Clear();
        _fxPresetDots.Clear();
        _fxRefreshers.Clear();
        _fxToneHeaderText = null;
        _fxFilmHeaderText = null;
        _fxAtmosHeaderText = null;
        _fxToneExpander = null;
        _fxFilmExpander = null;
        _fxAtmosExpander = null;
        _fxVignetteSubGroup = null;
        _fxGrainSubGroup = null;
        _fxScanlineSubGroup = null;
        _fxStaticFogSubGroup = null;
        _fxDynamicFogSubGroup = null;
        _fxDustSubGroup = null;
    }

    private void PrepareStudioV2StateForLoadedWallpaper(WallpaperInfo wallpaper, WallpaperConfigDocument doc, int effectiveMonitor)
    {
        _activeMonitorGeom = WallpaperFramingMath.GetMonitorGeometry(effectiveMonitor);
        _activeAspectInfo = WallpaperAspectClassifier.Shared.Classify(wallpaper);
        _activeWallpaperAspect = _activeAspectInfo.AspectRatio > 0.05
            ? _activeAspectInfo.AspectRatio
            : _activeMonitorGeom.AspectRatio;

        string? previewPath = wallpaper.PreviewPath ?? doc.PreviewPath;
        if (!string.Equals(_cachedFaceImagePath, previewPath, StringComparison.OrdinalIgnoreCase))
        {
            _cachedFace = null;
            _cachedFaceImagePath = previewPath;
        }

        _baseBrightness = ReadIntValue(_values, "wec_brs", 50);
        _baseContrast = ReadIntValue(_values, "wec_con", 50);
        _shadowMood = 0.0;
        _activeLutId = ReadStringValue(_values, "wcc_v", "");
        _fxProfile = _fxCoordinator?.GetSavedProfile(doc.WallpaperFileKey) ?? WallpaperFxProfile.CreateDefault();
    }

    private void NotifyStudioV2PropertyEdited(string key, JsonNode? newValue)
    {
        if (key.StartsWith("alignment", StringComparison.OrdinalIgnoreCase))
        {
            SyncFramingStudioFromValues();
            return;
        }

        if (string.Equals(key, "wcc_v", StringComparison.OrdinalIgnoreCase))
        {
            _activeLutId = ReadStringValue(_values, "wcc_v", "");
            UpdateActiveLutCard();
            PopulateLutList();
            return;
        }

        if (!_suppressShadowMoodSync && string.Equals(key, "wec_brs", StringComparison.OrdinalIgnoreCase))
        {
            _baseBrightness = ReadIntValue(_values, "wec_brs", 50);
            ResetShadowMoodSliderQuietly();
        }
        else if (!_suppressShadowMoodSync && string.Equals(key, "wec_con", StringComparison.OrdinalIgnoreCase))
        {
            _baseContrast = ReadIntValue(_values, "wec_con", 50);
            ResetShadowMoodSliderQuietly();
        }
    }

    private void SyncStudioV2AfterFullRefresh()
    {
        _baseBrightness = ReadIntValue(_values, "wec_brs", 50);
        _baseContrast = ReadIntValue(_values, "wec_con", 50);
        _activeLutId = ReadStringValue(_values, "wcc_v", "");
        ResetShadowMoodSliderQuietly();
        SyncFramingStudioFromValues();
        UpdateActiveLutCard();
        PopulateLutList();
        RefreshRecipeChips();
        SyncFxStudioControlsFromProfile();
    }

    // =========================================================================
    // 1. REAL-MONITOR FRAMING STUDIO
    // =========================================================================

    private FrameworkElement BuildFramingStudioWidget()
    {
        var root = new StackPanel { Spacing = 8, Margin = new Thickness(0, 0, 0, 6) };

        // Compact aspect header row
        var infoRow = new Grid { ColumnSpacing = 6 };
        infoRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        infoRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _framingMonitorBadgeText = new TextBlock
        {
            FontSize = 12,
            LineHeight = 18,
            Foreground = _studioMutedFgBrush,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(_framingMonitorBadgeText, FontNumeralAlignment.Tabular);
        infoRow.Children.Add(_framingMonitorBadgeText);

        _framingWallpaperBadgeText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = _studioMutedFgBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(_framingWallpaperBadgeText, FontNumeralAlignment.Tabular);
        var wpBadge = new Border
        {
            Background = _studioTagBgBrush,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            Child = _framingWallpaperBadgeText
        };
        SetColumn(wpBadge, 1);
        infoRow.Children.Add(wpBadge);
        root.Children.Add(infoRow);

        // Interactive true-aspect monitor canvas
        _framingCanvas = new MonitorFramingCanvas();
        _framingCanvas.FramingChanged += OnCanvasFramingChanged;
        root.Children.Add(_framingCanvas);

        // §2.4: Compact [X] [Y] [缩放] numeric scrub pill triplet directly under MonitorFramingCanvas
        WallpaperFramingState EnsureFreeFramingState()
        {
            var cur = WallpaperFramingState.FromPropertyMap(_values);
            if (cur.Alignment != WallpaperAlignmentMode.Free)
            {
                var layout = WallpaperFramingMath.ComputeLayout(_activeMonitorGeom, _activeWallpaperAspect, cur);
                cur = WallpaperFramingMath.FromImageRect(_activeMonitorGeom, _activeWallpaperAspect, layout.ImageRect, cur.FlipHorizontal);
            }
            return cur;
        }

        _framingXPill = new NumericScrubPill(UiText.Get("X"), 0, 100, 0.5, 50, v => $"{v:0.#}%", _glassBrushes, UiText.Get("水平"));
        _framingYPill = new NumericScrubPill(UiText.Get("Y"), 0, 100, 0.5, 50, v => $"{v:0.#}%", _glassBrushes, UiText.Get("垂直"));
        _framingZoomPill = new NumericScrubPill(UiText.Get("缩放"), WallpaperFramingMath.MinZoom, WallpaperFramingMath.MaxZoom, 0.5, 100, v => $"{v:0.#}%", _glassBrushes, UiText.Get("缩放"));
        WireScrubSource(_framingXPill, fx: false);
        WireScrubSource(_framingYPill, fx: false);
        WireScrubSource(_framingZoomPill, fx: false);

        _framingXPill.Edited += (v, immediate) =>
        {
            if (_suppressEvents) return;
            var next = (EnsureFreeFramingState() with { Alignment = WallpaperAlignmentMode.Free, AlignmentX = Math.Round(v, 1) }).Clamped();
            ApplyFramingStateToPanel(next, immediate);
        };
        _framingYPill.Edited += (v, immediate) =>
        {
            if (_suppressEvents) return;
            var next = (EnsureFreeFramingState() with { Alignment = WallpaperAlignmentMode.Free, AlignmentY = Math.Round(v, 1) }).Clamped();
            ApplyFramingStateToPanel(next, immediate);
        };
        _framingZoomPill.Edited += (v, immediate) =>
        {
            if (_suppressEvents) return;
            var next = (EnsureFreeFramingState() with { Alignment = WallpaperAlignmentMode.Free, AlignmentZoom = Math.Round(v, 1) }).Clamped();
            ApplyFramingStateToPanel(next, immediate);
        };

        var framingPillRow = new Grid { ColumnSpacing = 8 };
        for (int c = 0; c < 3; c++)
            framingPillRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        SetColumn(_framingXPill, 0); framingPillRow.Children.Add(_framingXPill);
        SetColumn(_framingYPill, 1); framingPillRow.Children.Add(_framingYPill);
        SetColumn(_framingZoomPill, 2); framingPillRow.Children.Add(_framingZoomPill);
        root.Children.Add(framingPillRow);

        // 5 One-Click Smart Fit Buttons: 3 equal columns on row 1, 2 equal (50%/50%) columns on row 2
        var smartFitHost = new StackPanel { Spacing = 4 };
        var smartFitRow1 = new Grid { ColumnSpacing = 4 };
        for (int c = 0; c < 3; c++)
            smartFitRow1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var smartFitRow2 = new Grid { ColumnSpacing = 4 };
        for (int c = 0; c < 2; c++)
            smartFitRow2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var fillBtn = MakeSmartFitButton("\uE740", UiText.Get("满屏居中"), SmartFitMode.FillCenter);
        var topBtn = MakeSmartFitButton("\uE74A", UiText.Get("贴顶"), SmartFitMode.FillTop);
        var bottomBtn = MakeSmartFitButton("\uE74B", UiText.Get("贴底"), SmartFitMode.FillBottom);
        var taskbarBtn = MakeSmartFitButton("\uE75B", UiText.Get("避任务栏"), SmartFitMode.AvoidTaskbar);
        var faceBtn = MakeSmartFitButton("\uE77B", UiText.Get("人脸居中"), SmartFitMode.FaceCenter);

        ToolTipService.SetToolTip(fillBtn, UiText.Get("自动计算最小无黑边缩放并居中"));
        ToolTipService.SetToolTip(topBtn, UiText.Get("顶边对齐屏幕顶部，防止切头"));
        ToolTipService.SetToolTip(bottomBtn, UiText.Get("底边对齐屏幕底部，保留底部前景"));
        ToolTipService.SetToolTip(taskbarBtn, UiText.Get("避开真实任务栏区域，内容不被遮挡"));
        ToolTipService.SetToolTip(faceBtn, UiText.Get("使用本地 ONNX 模型识别人脸并置于视觉黄金区域"));

        SetColumn(fillBtn, 0); smartFitRow1.Children.Add(fillBtn);
        SetColumn(topBtn, 1); smartFitRow1.Children.Add(topBtn);
        SetColumn(bottomBtn, 2); smartFitRow1.Children.Add(bottomBtn);
        SetColumn(taskbarBtn, 0); smartFitRow2.Children.Add(taskbarBtn);
        SetColumn(faceBtn, 1); smartFitRow2.Children.Add(faceBtn);
        smartFitHost.Children.Add(smartFitRow1);
        smartFitHost.Children.Add(smartFitRow2);
        root.Children.Add(smartFitHost);

        // Smooth Zoom slider + flip toggle
        var zoomCard = new Border
        {
            Background = _studioCardBgBrush,
            BorderBrush = _studioCardBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 6, 8, 6)
        };
        var zoomStack = new StackPanel { Spacing = 4 };
        var zoomHeader = new Grid { ColumnSpacing = 6 };
        zoomHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        zoomHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _framingReadoutText = new TextBlock
        {
            FontSize = 12,
            LineHeight = 18,
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap
        };
        Typography.SetNumeralAlignment(_framingReadoutText, FontNumeralAlignment.Tabular);
        zoomHeader.Children.Add(_framingReadoutText);

        _framingFlipToggle = new ToggleButton
        {
            Style = TryGetAppStyle("GlassPillToggleStyle"),
            Height = 26,
            Padding = new Thickness(8, 0, 8, 0),
            FontSize = 12,
            CornerRadius = new CornerRadius(6),
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = UiText.Get("镜像")
        };
        ToolTipService.SetToolTip(_framingFlipToggle, UiText.Get("水平翻转壁纸画面"));
        _framingFlipToggle.Click += (_, _) =>
        {
            if (_suppressEvents) return;
            var st = WallpaperFramingState.FromPropertyMap(_values) with { FlipHorizontal = _framingFlipToggle.IsChecked == true };
            ApplyFramingStateToPanel(st, immediate: true);
        };
        SetColumn(_framingFlipToggle, 1);
        zoomHeader.Children.Add(_framingFlipToggle);
        zoomStack.Children.Add(zoomHeader);

        // Compact Nudge Pad row (±0.5% / ±0.1%)
        var nudgeRow = new Grid { ColumnSpacing = 4 };
        nudgeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        nudgeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        nudgeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        nudgeRow.Children.Add(new TextBlock
        {
            Text = UiText.Get("微调"),
            FontSize = 12,
            Foreground = _glassBrushes.TextSecondary,
            VerticalAlignment = VerticalAlignment.Center
        });

        var dpad = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 3,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        dpad.Children.Add(MakeNudgeButton("\uE76B", UiText.Get("向左微调"), -1, 0));
        dpad.Children.Add(MakeNudgeButton("\uE70E", UiText.Get("向上微调"), 0, -1));
        dpad.Children.Add(MakeCenterResetButton());
        dpad.Children.Add(MakeNudgeButton("\uE70D", UiText.Get("向下微调"), 0, 1));
        dpad.Children.Add(MakeNudgeButton("\uE76C", UiText.Get("向右微调"), 1, 0));
        SetColumn(dpad, 1);
        nudgeRow.Children.Add(dpad);

        _framingStepToggle = new ToggleButton
        {
            Style = TryGetAppStyle("GlassPillToggleStyle"),
            Height = 26,
            MinWidth = 48,
            Padding = new Thickness(6, 0, 6, 0),
            FontSize = 12,
            CornerRadius = new CornerRadius(6),
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = "0.5%",
            IsChecked = _framingMicroStep
        };
        ToolTipService.SetToolTip(_framingStepToggle, UiText.Get("切换微调步进：0.5% / 0.1%（按住 Shift 临时使用 0.1%）"));
        _framingStepToggle.Click += (_, _) =>
        {
            _framingMicroStep = _framingStepToggle.IsChecked == true;
            _framingStepToggle.Content = _framingMicroStep ? "0.1%" : "0.5%";
        };
        SetColumn(_framingStepToggle, 2);
        nudgeRow.Children.Add(_framingStepToggle);

        zoomStack.Children.Add(nudgeRow);
        zoomCard.Child = zoomStack;
        root.Children.Add(zoomCard);

        // Subtle divider before raw WE controls
        root.Children.Add(new Border
        {
            Height = 1,
            Background = DividerBrush,
            Margin = new Thickness(0, 2, 0, 0)
        });

        SyncFramingStudioFromValues();
        return root;
    }

    private Button MakeSmartFitButton(string glyph, string label, SmartFitMode mode)
    {
        var row = new Grid { ColumnSpacing = 4, HorizontalAlignment = HorizontalAlignment.Center };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var icon = new FontIcon { Glyph = glyph, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        var text = new TextBlock
        {
            Text = label,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        SetColumn(text, 1);
        row.Children.Add(icon);
        row.Children.Add(text);

        var btn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 30,
            Padding = new Thickness(5, 3, 5, 3),
            CornerRadius = new CornerRadius(6),
            Background = _studioPresetBgBrush,
            BorderBrush = _studioCardBorderBrush,
            BorderThickness = new Thickness(1),
            Content = row
        };
        btn.Click += async (_, _) => await SafeRunAsync(() => RunSmartFitAsync(mode));
        return btn;
    }

    private Button MakeNudgeButton(string glyph, string tooltip, int dirX, int dirY)
    {
        var btn = new Button
        {
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(5),
            Background = TransparentBrush,
            BorderBrush = _studioCardBorderBrush,
            BorderThickness = new Thickness(1),
            Content = new FontIcon { Glyph = glyph, FontSize = 10 }
        };
        ToolTipService.SetToolTip(btn, tooltip);
        btn.Click += (_, _) =>
        {
            bool shiftDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            bool micro = _framingMicroStep || shiftDown;
            var cur = WallpaperFramingState.FromPropertyMap(_values);
            var next = WallpaperFramingMath.NudgeFine(cur, dirX, dirY, microStep: micro);
            ApplyFramingStateToPanel(next, immediate: true);
        };
        return btn;
    }

    private Button MakeCenterResetButton()
    {
        var btn = new Button
        {
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(5),
            Background = TransparentBrush,
            BorderBrush = _studioCardBorderBrush,
            BorderThickness = new Thickness(1),
            Content = new FontIcon { Glyph = "\uE81D", FontSize = 10 }
        };
        ToolTipService.SetToolTip(btn, UiText.Get("居中并填充屏幕"));
        btn.Click += async (_, _) => await SafeRunAsync(() => RunSmartFitAsync(SmartFitMode.FillCenter));
        return btn;
    }

    private async Task RunSmartFitAsync(SmartFitMode mode)
    {
        if (_document is null || _disposed) return;
        bool flip = WallpaperFramingState.FromPropertyMap(_values).FlipHorizontal;

        if (mode == SmartFitMode.FaceCenter)
        {
            string expectedKey = _document.WallpaperFileKey;
            var face = await EnsureDetectedFaceAsync();
            if (_disposed || _document is null || !string.Equals(_document.WallpaperFileKey, expectedKey, StringComparison.OrdinalIgnoreCase))
                return;
            if (face is { } detected)
            {
                var fit = WallpaperFramingMath.ComputeSmartFit(
                    SmartFitMode.FaceCenter, _activeMonitorGeom, _activeWallpaperAspect, [detected], flipHorizontal: flip);
                _framingCanvas?.SetDetectedFace(detected);
                ApplyFramingStateToPanel(fit.State, immediate: true);
                SetStatus(UiText.Format($"已根据人脸位置居中 (X {fit.State.AlignmentX:0.0}% / Y {fit.State.AlignmentY:0.0}% / 缩放 {fit.State.AlignmentZoom:0.0}%)"));
            }
            else
            {
                var fallback = WallpaperFramingMath.ComputeSmartFit(
                    SmartFitMode.FillCenter, _activeMonitorGeom, _activeWallpaperAspect, flipHorizontal: flip);
                ApplyFramingStateToPanel(fallback.State, immediate: true);
                SetStatus(LocalFaceDetector.Shared.HasAnyModel
                    ? UiText.Get("未检测到清晰人脸，已回退为满屏居中")
                    : UiText.Get("本地人脸检测模型未安装，已回退为满屏居中"));
            }
            return;
        }

        var result = WallpaperFramingMath.ComputeSmartFit(
            mode, _activeMonitorGeom, _activeWallpaperAspect, flipHorizontal: flip);
        ApplyFramingStateToPanel(result.State, immediate: true);

        string label = mode switch
        {
            SmartFitMode.FillCenter => UiText.Get("满屏居中"),
            SmartFitMode.FillTop => UiText.Get("贴顶"),
            SmartFitMode.FillBottom => UiText.Get("贴底"),
            SmartFitMode.AvoidTaskbar => UiText.Get("避任务栏"),
            _ => UiText.Get("已适配")
        };
        string suffix = result.ClampedByMaxZoom ? UiText.Get("（已达 WE 最大缩放限制）") : "";
        SetStatus(UiText.Format($"已应用“{label}” (缩放 {result.State.AlignmentZoom:0.0}%){suffix}"));
    }

    private async Task<DetectedFace?> EnsureDetectedFaceAsync()
    {
        if (_wallpaper is null || _document is null) return null;
        string? previewPath = _wallpaper.PreviewPath ?? _document.PreviewPath;
        if (string.IsNullOrWhiteSpace(previewPath) || !File.Exists(previewPath)) return null;
        if (string.Equals(_cachedFaceImagePath, previewPath, StringComparison.OrdinalIgnoreCase) && _cachedFace is not null)
            return _cachedFace;

        if (!LocalFaceDetector.Shared.HasAnyModel) return null;

        SetStatus(UiText.Get("正在识别画面人脸位置…"));
        try
        {
            var detected = await Task.Run(async () =>
            {
                using var ras = await ThemeArtwork.OpenNativeReadStreamAsync(previewPath).ConfigureAwait(false);
                if (!NativeImageStreamGuard.IsReadableSize(ras.Size, NativeImageStreamGuard.PreviewMaxImageBytes)) return (DetectedFace?)null;
                var decoder = await BitmapDecoder.CreateAsync(ras).AsTask().ConfigureAwait(false);
                uint ow = decoder.OrientedPixelWidth;
                uint oh = decoder.OrientedPixelHeight;
                if (ow == 0 || oh == 0) return (DetectedFace?)null;

                const double MaxDim = 640.0;
                double scale = Math.Min(1.0, MaxDim / Math.Max(ow, oh));
                uint sw = Math.Max(16u, (uint)Math.Round(decoder.PixelWidth * scale));
                uint sh = Math.Max(16u, (uint)Math.Round(decoder.PixelHeight * scale));

                var pixels = await decoder.GetPixelDataAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Straight,
                    new BitmapTransform { ScaledWidth = sw, ScaledHeight = sh, InterpolationMode = BitmapInterpolationMode.Linear },
                    ExifOrientationMode.RespectExifOrientation,
                    ColorManagementMode.ColorManageToSRgb);
                int outW = ow != decoder.PixelWidth ? (int)sh : (int)sw;
                int outH = ow != decoder.PixelWidth ? (int)sw : (int)sh;
                var bgra = pixels.DetachPixelData();
                var faces = LocalFaceDetector.Shared.DetectFaces(bgra, outW, outH);
                return WallpaperFramingMath.SelectPrimaryFace(faces);
            });
            _cachedFaceImagePath = previewPath;
            _cachedFace = detected;
            return detected;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or ArgumentException)
        {
            return null;
        }
    }

    private void OnCanvasFramingChanged(WallpaperFramingState state, bool immediate) =>
        ApplyFramingStateToPanel(state, immediate, skipCanvasUpdate: !immediate);

    private void ApplyFramingStateToPanel(WallpaperFramingState state, bool immediate, bool skipCanvasUpdate = false)
    {
        if (_document is null || _disposed) return;
        var delta = state.ToPropertyMap();
        bool changedAny = false;
        foreach (var (key, node) in delta)
        {
            _values[key] = node?.DeepClone();
            lock (_pendingDelta) { _pendingDelta[key] = node?.DeepClone(); }
            changedAny = true;
        }

        _suppressEvents = true;
        try
        {
            foreach (string key in delta.Keys)
            {
                if (_bindingByKey.TryGetValue(key, out var binding))
                    binding.RefreshControl(_values[key]);
            }
            UpdateFramingReadoutAndSlider(state);
        }
        finally { _suppressEvents = false; }

        if (!skipCanvasUpdate && _framingCanvas is not null)
        {
            _framingCanvas.UpdateState(
                _activeMonitorGeom, _activeWallpaperAspect, state,
                _hidden ? null : _wallpaper?.PreviewPath ?? _document.PreviewPath,
                _cachedFace, updatePreviewIfNull: true);
        }

        ApplyFilterAndConditions(fullPass: false);

        if (!changedAny) return;
        if (immediate)
        {
            _debounceTimer?.Stop();
            _ = SafeRunAsync(FlushPendingDeltaAsync);
        }
        else
        {
            ScheduleDebouncedFlush();
        }
    }

    private void SyncFramingStudioFromValues()
    {
        if (_framingCanvas is null || _document is null) return;
        var state = WallpaperFramingState.FromPropertyMap(_values);

        if (_framingMonitorBadgeText is not null)
        {
            string tbLabel = FormatTaskbarEdgeShort(_activeMonitorGeom.TaskbarEdge);
            _framingMonitorBadgeText.Text = string.IsNullOrEmpty(tbLabel)
                ? $"{FormatAspectShort(_activeMonitorGeom.AspectRatio)} · {_activeMonitorGeom.MonitorWidth}×{_activeMonitorGeom.MonitorHeight}"
                : $"{FormatAspectShort(_activeMonitorGeom.AspectRatio)} · {_activeMonitorGeom.MonitorWidth}×{_activeMonitorGeom.MonitorHeight} · {tbLabel}";
            ToolTipService.SetToolTip(_framingMonitorBadgeText, _framingMonitorBadgeText.Text);
        }
        if (_framingWallpaperBadgeText is not null)
        {
            if (_activeAspectInfo.HasDimensions)
            {
                string aspect = FormatAspectShort(_activeWallpaperAspect);
                bool isPreview = _activeAspectInfo.Source == AspectProbeSource.PreviewImageHeader;
                _framingWallpaperBadgeText.Text = isPreview
                    ? UiText.Format($"预览 {aspect} ({_activeAspectInfo.Width}×{_activeAspectInfo.Height})")
                    : $"{aspect} ({_activeAspectInfo.Width}×{_activeAspectInfo.Height})";
                ToolTipService.SetToolTip(_framingWallpaperBadgeText, isPreview
                    ? UiText.Format($"预览图尺寸：{_activeAspectInfo.Width}×{_activeAspectInfo.Height}（非壁纸原生渲染分辨率）")
                    : UiText.Format($"壁纸媒体尺寸：{_activeAspectInfo.Width}×{_activeAspectInfo.Height}"));
            }
            else
            {
                _framingWallpaperBadgeText.Text = FormatAspectShort(_activeWallpaperAspect);
                ToolTipService.SetToolTip(_framingWallpaperBadgeText, _framingWallpaperBadgeText.Text);
            }
        }

        _suppressEvents = true;
        try { UpdateFramingReadoutAndSlider(state); }
        finally { _suppressEvents = false; }

        _framingCanvas.UpdateState(
            _activeMonitorGeom, _activeWallpaperAspect, state,
            _hidden ? null : _wallpaper?.PreviewPath ?? _document.PreviewPath,
            _cachedFace, updatePreviewIfNull: true);
    }

    private void UpdateFramingReadoutAndSlider(WallpaperFramingState state)
    {
        if (_framingXPill is not null)
            _framingXPill.Value = Math.Clamp(state.AlignmentX, 0, 100);
        if (_framingYPill is not null)
            _framingYPill.Value = Math.Clamp(state.AlignmentY, 0, 100);
        if (_framingZoomPill is not null)
            _framingZoomPill.Value = Math.Clamp(state.AlignmentZoom, WallpaperFramingMath.MinZoom, WallpaperFramingMath.MaxZoom);
        if (_framingFlipToggle is not null)
            _framingFlipToggle.IsChecked = state.FlipHorizontal;
        if (_framingReadoutText is not null)
        {
            _framingReadoutText.Text = state.Alignment switch
            {
                WallpaperAlignmentMode.Cover or WallpaperAlignmentMode.Fit
                    => UiText.Format($"位置 {state.AlignmentPosition:0.0}% · 缩放 {state.AlignmentZoom:0.0}%"),
                WallpaperAlignmentMode.Stretch
                    => UiText.Get("拉伸填充"),
                WallpaperAlignmentMode.Center
                    => UiText.Format($"X {state.AlignmentX:0.0}% · Y {state.AlignmentY:0.0}%"),
                _ => UiText.Format($"X {state.AlignmentX:0.0}% · Y {state.AlignmentY:0.0}% · {state.AlignmentZoom:0.0}%")
            };
        }
    }

    private static string FormatAspectShort(double aspect)
    {
        if (Math.Abs(aspect - 16.0 / 9.0) < 0.06) return "16:9";
        if (Math.Abs(aspect - 16.0 / 10.0) < 0.06) return "16:10";
        if (Math.Abs(aspect - 21.0 / 9.0) < 0.14) return "21:9";
        if (Math.Abs(aspect - 32.0 / 9.0) < 0.20) return "32:9";
        if (Math.Abs(aspect - 4.0 / 3.0) < 0.06) return "4:3";
        if (Math.Abs(aspect - 1.0) < 0.06) return "1:1";
        if (Math.Abs(aspect - 9.0 / 16.0) < 0.06) return "9:16";
        return aspect.ToString("0.00", CultureInfo.InvariantCulture) + ":1";
    }

    private static string FormatTaskbarEdgeShort(TaskbarEdge edge) => edge switch
    {
        TaskbarEdge.Bottom => UiText.Get("底任务栏"),
        TaskbarEdge.Top => UiText.Get("顶任务栏"),
        TaskbarEdge.Left => UiText.Get("左任务栏"),
        TaskbarEdge.Right => UiText.Get("右任务栏"),
        _ => ""
    };

    // =========================================================================
    // 2. READABLE 25-LUT PICKER & CUSTOM COLOR FILTER STUDIO
    // =========================================================================

    private FrameworkElement BuildRecipeShelf()
    {
        var root = new StackPanel { Spacing = 7 };
        _recipeShelf = root;
        // A. Custom Filter Recipes strip (unified WE Color/LUT + Desktop GPU FX recipes)
        var recipeHeader = new Grid { ColumnSpacing = 6 };
        recipeHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        recipeHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        recipeHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var recipeTitle = new TextBlock
        {
            Text = UiText.Get("自定义滤镜"),
            FontSize = 13,
            LineHeight = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = _glassBrushes.TextPrimary,
            VerticalAlignment = VerticalAlignment.Center
        };
        RegisterScrolledShadowTarget(recipeTitle);
        recipeHeader.Children.Add(recipeTitle);

        var importRecipeBtn = new Button
        {
            Content = UiText.Get("导入"),
            Height = 26,
            Padding = new Thickness(8, 0, 8, 0),
            FontSize = 12,
            CornerRadius = new CornerRadius(5)
        };
        importRecipeBtn.Click += async (_, _) => await SafeRunAsync(OpenImportFilterRecipeDialogAsync);
        SetColumn(importRecipeBtn, 1);
        recipeHeader.Children.Add(importRecipeBtn);

        root.Children.Add(recipeHeader);

        _recipeChipsHost = new DeckChipWrapPanel
        {
            HorizontalSpacing = 5,
            VerticalSpacing = 5
        };
        root.Children.Add(_recipeChipsHost);

        _recipeEmptyText = new TextBlock
        {
            Text = UiText.Get("暂无自定义滤镜，调整调色或桌面氛围特效后可一键保存复用。"),
            FontSize = 12,
            Foreground = _studioMutedFgBrush,
            TextWrapping = TextWrapping.Wrap
        };
        root.Children.Add(_recipeEmptyText);

        RefreshRecipeChips();
        return root;
    }

    private FrameworkElement BuildColorFilterStudioWidget()
    {
        var moodStack = new StackPanel { Spacing = 4 };
        var moodTop = new Grid { ColumnSpacing = 6 };
        moodTop.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        moodTop.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var lightHeader = new TextBlock
        {
            Text = UiText.Get("光影"),
            FontSize = 15,
            LineHeight = 20,
            FontWeight = FontWeights.SemiBold,
            Foreground = _glassBrushes.TextPrimary
        };
        RegisterScrolledShadowTarget(lightHeader);
        moodTop.Children.Add(lightHeader);

        _shadowMoodValueText = new TextBlock
        {
            Text = UiText.Get("均衡"),
            FontSize = 12,
            Foreground = _studioMutedFgBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(_shadowMoodValueText, FontNumeralAlignment.Tabular);
        SetColumn(_shadowMoodValueText, 1);
        moodTop.Children.Add(_shadowMoodValueText);
        moodStack.Children.Add(moodTop);

        _shadowMoodSlider = MakeScrubber(UiText.Get("暗部氛围"), -100, 100, 2, 0,
            x => $"{x:+0;-0;0}%", StudioRamp.Light);
        _shadowMoodSlider.Edited += (x, immediate) =>
        {
            if (_suppressEvents || _suppressShadowMoodSync) return;
            _shadowMood = x / 100;
            ApplyShadowMoodCurve(immediate);
        };
        moodStack.Children.Add(_shadowMoodSlider);

        return moodStack;
    }

    private void ResetShadowMoodSliderQuietly()
    {
        _shadowMood = 0.0;
        if (_shadowMoodSlider is null) return;
        _suppressShadowMoodSync = true;
        try { _shadowMoodSlider.Value = 0; }
        finally { _suppressShadowMoodSync = false; }
        UpdateShadowMoodLabel();
    }

    private void UpdateShadowMoodLabel()
    {
        if (_shadowMoodValueText is null) return;
        int pct = (int)Math.Round(_shadowMood * 100);
        _shadowMoodValueText.Text = pct == 0
            ? UiText.Get("均衡")
            : pct < 0
                ? UiText.Format($"深邃 {pct}%")
                : UiText.Format($"通透 +{pct}%");
    }

    private void ApplyShadowMoodCurve(bool immediate)
    {
        if (_document is null || _disposed) return;
        UpdateShadowMoodLabel();

        var recipe = new WallpaperFilterRecipe
        {
            Brightness = _baseBrightness,
            Contrast = _baseContrast,
            Saturation = ReadIntValue(_values, "wec_sa", 50),
            HueShift = ReadIntValue(_values, "wec_hue", 50),
            ShadowMood = _shadowMood,
            BaseLutId = ReadStringValue(_values, "wcc_v", ""),
            LutStrength = ReadIntValue(_values, "wcc_amt", 100)
        };
        var eff = WallpaperColorFilters.ResolveEffectiveWeColorParams(recipe);
        var updates = new (string Key, JsonNode Node)[]
        {
            ("wec_e", JsonValue.Create(eff.ShowColorOptions)),
            ("wec_brs", JsonValue.Create(eff.Brightness)),
            ("wec_con", JsonValue.Create(eff.Contrast))
        };

        _suppressShadowMoodSync = true;
        _suppressEvents = true;
        try
        {
            foreach (var (key, node) in updates)
            {
                _values[key] = node.DeepClone();
                lock (_pendingDelta) { _pendingDelta[key] = node.DeepClone(); }
                if (_bindingByKey.TryGetValue(key, out var binding))
                    binding.RefreshControl(node);
            }
        }
        finally
        {
            _suppressEvents = false;
            _suppressShadowMoodSync = false;
        }

        ApplyFilterAndConditions(fullPass: false);
        if (immediate)
        {
            _debounceTimer?.Stop();
            _ = SafeRunAsync(FlushPendingDeltaAsync);
        }
        else
        {
            ScheduleDebouncedFlush();
        }
    }

    private PropertyBinding CreateRichLutPickerControl(WallpaperPropertyDefinition def, JsonNode? initial)
    {
        _activeLutId = ReadString(initial, ReadString(def.DefaultValue, ""));
        var (root, resetBtn) = CreateStackedHeader(def);

        // Selected LUT summary card
        var cardGrid = new Grid { ColumnSpacing = 8 };
        cardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        cardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _activeLutSwatch = new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = new CornerRadius(11),
            BorderThickness = new Thickness(1),
            BorderBrush = SwatchBorderBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        cardGrid.Children.Add(_activeLutSwatch);

        var summaryText = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        var titleAndTags = new StackPanel { Spacing = 4 };
        _activeLutTitle = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        _activeLutTagsHost = new TextBlock
        {
            FontSize = 12,
            Foreground = _studioMutedFgBrush,
            TextWrapping = TextWrapping.Wrap
        };
        titleAndTags.Children.Add(_activeLutTitle);
        titleAndTags.Children.Add(_activeLutTagsHost);
        summaryText.Children.Add(titleAndTags);

        _activeLutDesc = new TextBlock
        {
            FontSize = 12,
            Foreground = _studioMutedFgBrush,
            TextWrapping = TextWrapping.Wrap
        };
        summaryText.Children.Add(_activeLutDesc);
        SetColumn(summaryText, 1);
        cardGrid.Children.Add(summaryText);

        _lutBrowserToggle = new ToggleButton
        {
            Style = TryGetAppStyle("GlassPillToggleStyle"),
            Height = 28,
            Padding = new Thickness(8, 0, 8, 0),
            FontSize = 12,
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = UiText.Get("浏览 25 款")
        };
        SetColumn(_lutBrowserToggle, 2);
        cardGrid.Children.Add(_lutBrowserToggle);

        var summaryCard = new Border
        {
            Background = _studioCardBgBrush,
            BorderBrush = _studioCardBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 7, 8, 7),
            Child = cardGrid
        };
        root.Children.Add(summaryCard);

        // Expandable visual LUT browser drawer
        var drawerStack = new StackPanel { Spacing = 6 };
        _lutSearchBox = new TextBox
        {
            Style = TryGetAppStyle("GlassCompactTextBoxStyle"),
            PlaceholderText = UiText.Get("搜索滤镜名称、氛围或标签…"),
            Height = 30,
            MinHeight = 28,
            FontSize = 12,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 0, 8, 0),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        _lutSearchBox.TextChanged += (_, _) => PopulateLutList();
        drawerStack.Children.Add(_lutSearchBox);

        var chipsRow = new DeckChipWrapPanel { HorizontalSpacing = 4, VerticalSpacing = 4 };
        _lutCategoryChips.Clear();
        var lutChipStyle = TryGetAppStyle("GlassPillToggleStyle");
        foreach (var cat in LutCategoryOrder)
        {
            string label = cat is { } c ? WallpaperColorFilters.GetCategoryLabel(c) : UiText.Get("全部");
            var chip = new ToggleButton
            {
                Style = lutChipStyle,
                Content = label,
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                FontSize = 12,
                CornerRadius = new CornerRadius(6),
                IsChecked = cat == _selectedLutCategory
            };
            var captured = cat;
            chip.Click += (_, _) =>
            {
                _selectedLutCategory = captured;
                UpdateLutCategoryChipStates();
                PopulateLutList();
            };
            if (cat is { } keyCat) _lutCategoryChips[keyCat] = chip;
            else _lutAllCategoryChip = chip;
            chipsRow.Children.Add(chip);
        }
        drawerStack.Children.Add(chipsRow);

        _lutListHost = new StackPanel { Spacing = 4 };
        drawerStack.Children.Add(new ScrollViewer
        {
            MaxHeight = 230,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _lutListHost
        });

        _lutBrowserDrawer = new Border
        {
            Background = _studioCardBgBrush,
            BorderBrush = _studioCardBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7),
            Visibility = Visibility.Collapsed,
            Child = drawerStack
        };
        _lutBrowserToggle.Click += (_, _) =>
        {
            bool open = _lutBrowserToggle.IsChecked == true;
            _lutBrowserDrawer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            _lutBrowserToggle.Content = open ? UiText.Get("收起") : UiText.Get("浏览 25 款");
            if (open) PopulateLutList();
        };
        root.Children.Add(_lutBrowserDrawer);

        UpdateActiveLutCard();
        UpdateResetButtonVisibility(resetBtn, def, initial);

        void Refresh(JsonNode? node)
        {
            _activeLutId = ReadString(node, ReadString(def.DefaultValue, ""));
            UpdateActiveLutCard();
            if (_lutBrowserDrawer.Visibility == Visibility.Visible) PopulateLutList();
            UpdateResetButtonVisibility(resetBtn, def, node);
        }

        return new PropertyBinding(def, root, Refresh, resetBtn);
    }

    private void UpdateLutCategoryChipStates()
    {
        if (_lutAllCategoryChip is not null)
            _lutAllCategoryChip.IsChecked = _selectedLutCategory is null;
        foreach (var (cat, chip) in _lutCategoryChips)
            chip.IsChecked = _selectedLutCategory == cat;
    }

    private void UpdateActiveLutCard()
    {
        if (_activeLutTitle is null || _activeLutDesc is null || _activeLutSwatch is null || _activeLutTagsHost is null)
            return;

        var desc = WallpaperColorFilters.FindById(_activeLutId) ?? WallpaperColorFilters.AllDescriptors[0];
        _activeLutSwatch.Background = MoodSwatch(desc.AccentHex);
        _activeLutTitle.Text = desc.GetDisplayName();
        _activeLutDesc.Text = desc.GetDescription();

        var activeTags = desc.GetTags();
        _activeLutTagsHost.Text = string.Join(" · ", activeTags);
        _activeLutTagsHost.Visibility = activeTags.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PopulateLutList()
    {
        if (_lutListHost is null || _lutBrowserDrawer?.Visibility != Visibility.Visible) return;
        _lutListHost.Children.Clear();

        string query = _lutSearchBox?.Text ?? "";
        var matches = WallpaperColorFilters.Search(query, _selectedLutCategory, includeNone: true);
        if (matches.Count == 0)
        {
            _lutListHost.Children.Add(new TextBlock
            {
                Text = UiText.Get("没有匹配的滤镜，试试其他关键词或分类。"),
                FontSize = 12,
                Foreground = _glassBrushes.TextSecondary,
                Margin = new Thickness(4, 8, 4, 8)
            });
            return;
        }

        foreach (var desc in matches)
        {
            bool isSelected = string.Equals(desc.Id, _activeLutId, StringComparison.OrdinalIgnoreCase);
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            row.Children.Add(new Border
            {
                Width = 14,
                Height = 14,
                CornerRadius = new CornerRadius(7),
                Background = new SolidColorBrush(ParseHexColor(desc.AccentHex)),
                BorderBrush = SwatchBorderBrush,
                BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 0, 0)
            });

            var textCol = new StackPanel { Spacing = 2 };
            var head = new StackPanel { Spacing = 4 };
            head.Children.Add(new TextBlock
            {
                Text = desc.GetDisplayName(), TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
                FontWeight = isSelected ? FontWeights.Bold : FontWeights.SemiBold
            });
            var cardTags = desc.GetTags();
            if (cardTags.Count > 0)
            {
                head.Children.Add(new TextBlock
                {
                    Text = string.Join(" · ", cardTags),
                    FontSize = 12,
                    Foreground = _studioMutedFgBrush,
                    TextWrapping = TextWrapping.Wrap
                });
            }
            textCol.Children.Add(head);
            textCol.Children.Add(new TextBlock
            {
                Text = desc.GetDescription(),
                FontSize = 12,
                Foreground = _glassBrushes.TextSecondary,
                TextWrapping = TextWrapping.Wrap
            });
            SetColumn(textCol, 1);
            row.Children.Add(textCol);

            var itemBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(7, 6, 7, 6),
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(1),
                Background = isSelected ? _studioAccentTintBrush : TransparentBrush,
                BorderBrush = isSelected ? _studioAccentBorderBrush : _studioCardBorderBrush,
                Content = row
            };
            var captured = desc;
            itemBtn.Click += (_, _) => SelectLutFilter(captured.Id);
            _lutListHost.Children.Add(itemBtn);
        }
    }

    private void SelectLutFilter(string lutId)
    {
        if (_document is null) return;
        _activeLutId = lutId;
        if (_bindingByKey.TryGetValue("wcc_v", out var binding))
        {
            var node = JsonValue.Create(lutId);
            _values["wcc_v"] = node.DeepClone();
            lock (_pendingDelta) { _pendingDelta["wcc_v"] = node.DeepClone(); }
            UpdateActiveLutCard();
            PopulateLutList();
            UpdateResetButtonVisibility(binding.ResetButton!, binding.Definition, node);
            ApplyFilterAndConditions(fullPass: false);
            _debounceTimer?.Stop();
            _ = SafeRunAsync(FlushPendingDeltaAsync);
        }
    }

    private void RefreshRecipeChips()
    {
        if (_recipeChipsHost is null || _recipeEmptyText is null) return;
        _recipeChipsHost.Children.Clear();

        var recipes = _store.ListFilterRecipes();
        var fxRecipes = _fxCoordinator?.Store.ListCustomRecipes() ?? [];
        var fxById = new Dictionary<string, CustomFxRecipe>(StringComparer.OrdinalIgnoreCase);
        var fxByName = new Dictionary<string, CustomFxRecipe>(StringComparer.OrdinalIgnoreCase);
        foreach (var fr in fxRecipes)
        {
            if (!string.IsNullOrWhiteSpace(fr.Id)) fxById[fr.Id] = fr;
            if (!string.IsNullOrWhiteSpace(fr.Name)) fxByName[fr.Name] = fr;
        }

        _recipeEmptyText.Visibility = recipes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var recipe in recipes)
        {
            bool hasFx = (fxById.TryGetValue(recipe.Id, out var matchedFx) || fxByName.TryGetValue(recipe.Name, out matchedFx))
                && matchedFx.FxProfile.IsActive;
            var lutDesc = WallpaperColorFilters.FindById(recipe.BaseLutId) ?? WallpaperColorFilters.AllDescriptors[0];
            var chipContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            chipContent.Children.Add(new Border
            {
                Width = 20, Height = 16, CornerRadius = new CornerRadius(3),
                Background = MoodSwatch(lutDesc.AccentHex),
                VerticalAlignment = VerticalAlignment.Center
            });
            chipContent.Children.Add(new TextBlock
            {
                Text = recipe.Name,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            });
            if (hasFx)
            {
                chipContent.Children.Add(new FontIcon
                {
                    Glyph = "\uE734",
                    FontSize = 10,
                    Opacity = 0.82,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }

            var menu = UiFlyouts.CreateMenu();
            var captured = recipe;
            var renameItem = new MenuFlyoutItem { Text = UiText.Get("重命名"), Icon = new FontIcon { Glyph = "\uE8AC" } };
            renameItem.Click += async (_, _) => await SafeRunAsync(() => RenameFilterRecipeDialogAsync(captured));
            menu.Items.Add(renameItem);

            var shareItem = new MenuFlyoutItem { Text = UiText.Get("导出分享字符串…"), Icon = new FontIcon { Glyph = "\uE72D" } };
            shareItem.Click += async (_, _) => await SafeRunAsync(() => ExportFilterRecipeDialogAsync(captured));
            menu.Items.Add(shareItem);

            menu.Items.Add(new MenuFlyoutSeparator());
            var deleteItem = new MenuFlyoutItem { Text = UiText.Get("删除"), Icon = new FontIcon { Glyph = "\uE74D" } };
            deleteItem.Click += (_, _) =>
            {
                bool deletedWe = _store.DeleteFilterRecipe(captured.Id);
                _fxCoordinator?.Store.DeleteCustomRecipe(captured.Id);
                _fxCoordinator?.Store.DeleteCustomRecipe(captured.Name);
                if (deletedWe)
                {
                    RefreshRecipeChips();
                    SetStatus(UiText.Format($"已删除自定义滤镜“{captured.Name}”"));
                }
            };
            menu.Items.Add(deleteItem);

            var chipBtn = new Button
            {
                Height = 28,
                Padding = new Thickness(9, 0, 9, 0),
                CornerRadius = new CornerRadius(5),
                Background = _studioChipBgBrush,
                BorderBrush = _studioCardBorderBrush,
                BorderThickness = new Thickness(1),
                Content = chipContent,
                ContextFlyout = menu
            };
            ToolTipService.SetToolTip(chipBtn, hasFx
                ? UiText.Format($"左键应用“{recipe.Name}”（含桌面 GPU 氛围特效）· 右键重命名 / 导出 / 删除")
                : UiText.Format($"左键应用“{recipe.Name}” · 右键重命名 / 导出 / 删除"));
            chipBtn.Click += async (_, _) => await SafeRunAsync(() => ApplyFilterRecipeAsync(captured));
            _recipeChipsHost.Children.Add(chipBtn);
        }
    }

    private async Task ApplyFilterRecipeAsync(WallpaperFilterRecipe recipe)
    {
        if (_document is null || _disposed) return;
        _baseBrightness = recipe.Brightness;
        _baseContrast = recipe.Contrast;
        _shadowMood = recipe.ShadowMood;
        _activeLutId = recipe.BaseLutId;

        var delta = _store.ApplyFilterRecipeToConfig(recipe, _values);
        _suppressShadowMoodSync = true;
        _suppressEvents = true;
        try
        {
            if (_shadowMoodSlider is not null) _shadowMoodSlider.Value = Math.Round(_shadowMood * 100);
            UpdateShadowMoodLabel();
            foreach (var (key, node) in delta)
            {
                if (_bindingByKey.TryGetValue(key, out var binding))
                    binding.RefreshControl(node);
            }
            UpdateActiveLutCard();
            PopulateLutList();
        }
        finally
        {
            _suppressEvents = false;
            _suppressShadowMoodSync = false;
        }

        // Restore paired Desktop GPU Atmosphere FX profile (or reset cleanly if recipe has no GPU FX)
        var pairedFx = FindPairedFxRecipe(recipe.Id, recipe.Name);
        _fxProfile = pairedFx is not null ? pairedFx.FxProfile.CloneNormalized() : WallpaperFxProfile.CreateDefault();
        SyncFxStudioControlsFromProfile();
        CommitFxProfileImmediately();

        ApplyFilterAndConditions(fullPass: true);
        _store.RememberValues(
            _document.WallpaperFileKey,
            EffectiveMonitorIndex(),
            ClonePropertyMap(_values),
            ClonePropertyMap(_defaultValues),
            _wallpaperService.GetWallpaperEngineConfigPath());
        if (_isLoadedWallpaperActiveOnTarget)
            await ApplyWallpaperToTargetMonitorAsync(forceSwitch: false);
        if (!_disposed)
        {
            SetStatus(_isLoadedWallpaperActiveOnTarget
                ? UiText.Format($"已应用自定义滤镜“{recipe.Name}”")
                : UiText.Format($"已保存自定义滤镜“{recipe.Name}”（未切换桌面）"));
        }
    }

    private async Task OpenSaveFilterRecipeDialogAsync()
    {
        var capturedDoc = _document;
        if (capturedDoc is null || XamlRoot is null) return;
        var nameBox = new TextBox
        {
            PlaceholderText = UiText.Get("例如：夜间护眼冷调 / 日落胶片"),
            MinWidth = 280
        };
        var dialog = new ContentDialog
        {
            Title = UiText.Get("保存为自定义滤镜"),
            Content = nameBox,
            PrimaryButtonText = UiText.Get("保存"),
            CloseButtonText = UiText.Get("取消"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (await TryShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
        if (_disposed || !ReferenceEquals(_document, capturedDoc)) return;

        string name = nameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            SetStatus(UiText.Get("请输入滤镜名称。"));
            return;
        }

        try
        {
            // Respect wec_e: when WE color options are OFF, save neutral 50s instead of hidden stale slider values
            bool colorEnabled = ReadBool(_values.GetValueOrDefault("wec_e"), false);
            var recipe = new WallpaperFilterRecipe
            {
                Name = name,
                Brightness = colorEnabled ? _baseBrightness : 50,
                Contrast = colorEnabled ? _baseContrast : 50,
                Saturation = colorEnabled ? ReadIntValue(_values, "wec_sa", 50) : 50,
                HueShift = colorEnabled ? ReadIntValue(_values, "wec_hue", 50) : 50,
                ShadowMood = colorEnabled ? _shadowMood : 0.0,
                BaseLutId = ReadStringValue(_values, "wcc_v", ""),
                LutStrength = ReadIntValue(_values, "wcc_amt", 100)
            };
            var saved = _store.SaveFilterRecipe(recipe);

            if (_fxCoordinator is not null)
            {
                _fxCoordinator.Store.SaveCustomRecipe(new CustomFxRecipe
                {
                    Id = saved.Id,
                    Name = saved.Name,
                    FxProfile = _fxProfile.CloneNormalized(),
                    WeProperties = WallpaperColorFilters.ToWePropertyDelta(saved)
                });
            }

            RefreshRecipeChips();
            SetStatus(_fxProfile.IsActive
                ? UiText.Format($"已保存自定义滤镜“{name}”（含桌面 GPU 氛围特效）")
                : UiText.Format($"已保存自定义滤镜“{name}”"));
        }
        catch (InvalidOperationException ex) { SetStatus(ex.Message); }
    }

    private async Task RenameFilterRecipeDialogAsync(WallpaperFilterRecipe recipe)
    {
        if (XamlRoot is null) return;
        var nameBox = new TextBox { Text = recipe.Name, MinWidth = 260 };
        var dialog = new ContentDialog
        {
            Title = UiText.Get("重命名自定义滤镜"),
            Content = nameBox,
            PrimaryButtonText = UiText.Get("保存"),
            CloseButtonText = UiText.Get("取消"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (await TryShowDialogAsync(dialog) != ContentDialogResult.Primary || _disposed) return;
        string newName = nameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(newName)) return;

        try
        {
            string oldName = recipe.Name;
            var updated = recipe.CloneNormalized();
            updated.Name = newName;
            var saved = _store.SaveFilterRecipe(updated);

            if (_fxCoordinator is not null)
            {
                var paired = FindPairedFxRecipe(saved.Id, oldName);
                if (paired is not null)
                {
                    paired.Id = saved.Id;
                    paired.Name = saved.Name;
                    _fxCoordinator.Store.SaveCustomRecipe(paired);
                }
            }

            RefreshRecipeChips();
            SetStatus(UiText.Format($"已重命名为“{newName}”"));
        }
        catch (InvalidOperationException ex)
        {
            SetStatus(ex.Message);
        }
    }

    private async Task ExportFilterRecipeDialogAsync(WallpaperFilterRecipe recipe)
    {
        if (XamlRoot is null) return;
        string json = BuildUnifiedRecipeShareJson(recipe, indented: true);
        string b64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(BuildUnifiedRecipeShareJson(recipe, indented: false)));

        var editor = new TextBox
        {
            Text = b64,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            IsReadOnly = true,
            Height = 140,
            MinWidth = 340,
            FontFamily = StudioMonoFont,
            FontSize = 12
        };
        var feedback = new TextBlock { FontSize = 12, Opacity = 0.85, Visibility = Visibility.Collapsed };
        var compactBtnStyle = Application.Current.Resources.TryGetValue("GlassCompactButtonStyle", out var cObj) ? cObj as Style : null;
        var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var copyB64 = new Button
        {
            Content = UiText.Get("复制 Base64"),
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            FontSize = 12
        };
        if (compactBtnStyle is not null) copyB64.Style = compactBtnStyle;
        copyB64.Click += (_, _) =>
        {
            editor.Text = b64;
            bool copied = CopyToClipboard(b64);
            feedback.Text = copied ? UiText.Get("已复制 Base64 分享字符串") : UiText.Get("剪贴板正忙，请稍后重试");
            feedback.Visibility = Visibility.Visible;
        };
        var copyJson = new Button
        {
            Content = UiText.Get("复制 JSON"),
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            FontSize = 12
        };
        if (compactBtnStyle is not null) copyJson.Style = compactBtnStyle;
        copyJson.Click += (_, _) =>
        {
            editor.Text = json;
            bool copied = CopyToClipboard(json);
            feedback.Text = copied ? UiText.Get("已复制 JSON 到剪贴板") : UiText.Get("剪贴板正忙，请稍后重试");
            feedback.Visibility = Visibility.Visible;
        };
        btns.Children.Add(copyB64);
        btns.Children.Add(copyJson);

        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(btns);
        stack.Children.Add(editor);
        stack.Children.Add(feedback);

        var dialog = new ContentDialog
        {
            Title = UiText.Format($"导出滤镜：{recipe.Name}"),
            Content = stack,
            CloseButtonText = UiText.Get("关闭"),
            XamlRoot = XamlRoot
        };
        await TryShowDialogAsync(dialog);
    }

    private async Task OpenImportFilterRecipeDialogAsync()
    {
        if (XamlRoot is null) return;
        var inputBox = new TextBox
        {
            PlaceholderText = UiText.Get("粘贴自定义滤镜的 Base64 或 JSON 分享字符串…"),
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 140,
            MinWidth = 340,
            FontFamily = StudioMonoFont,
            FontSize = 12
        };
        var dialog = new ContentDialog
        {
            Title = UiText.Get("导入自定义滤镜"),
            Content = inputBox,
            PrimaryButtonText = UiText.Get("导入并应用"),
            CloseButtonText = UiText.Get("取消"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (await TryShowDialogAsync(dialog) != ContentDialogResult.Primary || _disposed) return;

        try
        {
            var recipe = WallpaperColorFilters.ParseRecipeSharePayload(inputBox.Text);
            if (string.IsNullOrWhiteSpace(recipe.Name))
                recipe.Name = UiText.Format($"导入滤镜 {DateTime.Now:HHmm}");
            var saved = _store.SaveFilterRecipe(recipe);

            if (_fxCoordinator is not null && TryExtractSharedFxProfile(inputBox.Text) is { } importedFx)
            {
                _fxCoordinator.Store.SaveCustomRecipe(new CustomFxRecipe
                {
                    Id = saved.Id,
                    Name = saved.Name,
                    FxProfile = importedFx.CloneNormalized(),
                    WeProperties = WallpaperColorFilters.ToWePropertyDelta(saved)
                });
            }

            RefreshRecipeChips();
            await ApplyFilterRecipeAsync(saved);
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException) { SetStatus(ex.Message); }
    }

    // =========================================================================
    // 3. UNIFIED DESKTOP GPU ATMOSPHERE & OPTICAL FX STUDIO
    // =========================================================================

    private FrameworkElement BuildDesktopGpuFxStudioCard()
    {
        var stack = new StackPanel { Spacing = 8 };

        // Header row: Title + live power/state badge + reset + master switch
        var header = new Grid { ColumnSpacing = 6 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleCol = new StackPanel { Spacing = 3 };
        var titleRow = new StackPanel { Spacing = 4 };
        var fxTitle = new TextBlock
        {
            Text = UiText.Get("桌面 GPU 氛围滤镜"),
            FontSize = 15,
            LineHeight = 20,
            TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeights.SemiBold,
            Foreground = _glassBrushes.TextPrimary,
            VerticalAlignment = VerticalAlignment.Center
        };
        RegisterScrolledShadowTarget(fxTitle);
        titleRow.Children.Add(fxTitle);

        _fxStatusBadgeText = new TextBlock { FontSize = 12, Foreground = _studioMutedFgBrush };
        _fxStatusBadge = new Border
        {
            Padding = new Thickness(0),
            Background = TransparentBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Child = _fxStatusBadgeText
        };
        _fxStatusBadge.HorizontalAlignment = HorizontalAlignment.Left;
        titleRow.Children.Add(_fxStatusBadge);
        titleCol.Children.Add(titleRow);

        ToolTipService.SetToolTip(titleCol, UiText.Get("叠在桌面画面之上，可与壁纸调色和 LUT 同时使用。"));
        _fxTourTarget = header;
        header.Children.Add(titleCol);

        _fxResetAllBtn = new Button
        {
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(5),
            Background = TransparentBrush,
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Top,
            Content = new FontIcon { Glyph = "\uE7A7", FontSize = 12 }
        };
        ToolTipService.SetToolTip(_fxResetAllBtn, UiText.Get("关闭并重置全部桌面 GPU 氛围特效"));
        _fxResetAllBtn.Click += (_, _) =>
        {
            ResetFxProfileToDefault(commitImmediately: true);
            SetStatus(UiText.Get("已重置桌面 GPU 氛围特效"));
        };
        SetColumn(_fxResetAllBtn, 1);
        header.Children.Add(_fxResetAllBtn);

        _fxMasterToggle = new ToggleSwitch
        {
            OnContent = "",
            OffContent = "",
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Top,
            IsOn = _fxProfile.Enabled
        };
        ToolTipService.SetToolTip(_fxMasterToggle, UiText.Get("开启或暂停当前壁纸的桌面 GPU 氛围滤镜"));
        _fxMasterToggle.Toggled += (_, _) =>
        {
            if (_suppressFxEvents) return;
            _fxProfile.Enabled = _fxMasterToggle.IsOn;
            OnFxProfileEdited(immediate: true, autoEnable: false);
        };
        SetColumn(_fxMasterToggle, 2);
        header.Children.Add(_fxMasterToggle);
        stack.Children.Add(header);

        // Calm inline notice when global Desktop GPU FX is paused from the tray menu
        var pausedRow = new Grid { ColumnSpacing = 8 };
        pausedRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pausedRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        pausedRow.Children.Add(new TextBlock
        {
            Text = UiText.Get("桌面滤镜已从托盘暂停，当前调整会保存但暂不会显示在桌面上。"),
            FontSize = 12,
            LineHeight = 18,
            Foreground = _glassBrushes.TextSecondary,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        });

        var resumeFxBtn = new Button
        {
            Content = UiText.Get("恢复桌面滤镜"),
            FontSize = 12,
            Padding = new Thickness(10, 4, 10, 4),
            CornerRadius = new CornerRadius(5),
            VerticalAlignment = VerticalAlignment.Center
        };
        resumeFxBtn.Click += (_, _) =>
        {
            if (App.Current.IsDesktopFxPaused)
                _ = App.Current.ToggleDesktopFxPaused();
            UpdateFxPausedNotice();
            if (_document is not null && _fxProfile.IsActive && !_isLoadedWallpaperActiveOnTarget)
                PublishFxLivePreview(_fxProfile);
            SetStatus(UiText.Get("已恢复桌面 GPU 氛围滤镜"));
        };
        SetColumn(resumeFxBtn, 1);
        pausedRow.Children.Add(resumeFxBtn);

        _fxPausedNoticeBanner = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = _studioCardBorderBrush,
            Background = AlertInfoBrush,
            Padding = new Thickness(8, 6, 8, 6),
            Visibility = App.Current.IsDesktopFxPaused ? Visibility.Visible : Visibility.Collapsed,
            Child = pausedRow
        };
        stack.Children.Add(_fxPausedNoticeBanner);

        // Curated Built-in Presets (6 one-click presets in a responsive 2x3 grid)
        var presetSection = new StackPanel { Spacing = 5 };
        ToolTipService.SetToolTip(presetSection, UiText.Get("精选氛围预设（一键同步配色与特效）"));
        var presetGrid = new Grid { ColumnSpacing = 5, RowSpacing = 5 };
        presetGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        presetGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _fxPresetButtons.Clear();
        _fxPresetDots.Clear();
        int presetCount = WallpaperFxPresets.All.Count;
        int rowCount = (presetCount + 1) / 2;
        for (int r = 0; r < rowCount; r++)
            presetGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (int i = 0; i < presetCount; i++)
        {
            var preset = WallpaperFxPresets.All[i];
            var card = new Grid { ColumnSpacing = 8 };
            card.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            card.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            card.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            card.Children.Add(new Border
            {
                Width = 4, Height = 24, CornerRadius = new CornerRadius(2),
                Background = MoodSwatch(preset.AccentHex),
                VerticalAlignment = VerticalAlignment.Center
            });
            var label = new TextBlock
            {
                Text = preset.GetDisplayName(), FontSize = 13,
                FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            };
            SetColumn(label, 1);
            card.Children.Add(label);

            var activeDot = new Border
            {
                Width = 6,
                Height = 6,
                CornerRadius = new CornerRadius(3),
                Background = ThemeService.Brush("PrimaryBrush"),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 0, 0),
                Visibility = Visibility.Collapsed
            };
            SetColumn(activeDot, 2);
            card.Children.Add(activeDot);

            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                MinHeight = 36,
                Padding = new Thickness(8, 6, 8, 6),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Background = _studioPresetBgBrush,
                BorderBrush = _studioCardBorderBrush,
                Content = card
            };
            ToolTipService.SetToolTip(btn, preset.GetDescription());
            var captured = preset;
            btn.Click += async (_, _) => await SafeRunAsync(() => ApplyBuiltInFxPresetAsync(captured));

            SetRow(btn, i / 2);
            SetColumn(btn, i % 2);
            if (presetCount % 2 == 1 && i == presetCount - 1)
                SetColumnSpan(btn, 2);
            presetGrid.Children.Add(btn);
            _fxPresetButtons[preset.Id] = btn;
            _fxPresetDots[preset.Id] = activeDot;
        }
        presetSection.Children.Add(presetGrid);
        stack.Children.Add(presetSection);

        // Group 1: Color & Tone (ColorTintPad2D Temp×Tint + BlackPoint, NightDim, Vignette)
        var tonePanel = new StackPanel { Spacing = 8 };

        // §2.6: Flagship 2-D Temperature × Tint pad + paired [色温] [色调] NumericScrubPills
        _colorTintPad = new ColorTintPad2D(_glassBrushes);
        _colorTintPad.SyncTheme(_panelPalette, ThemeService.Active.IsHighContrast);
        WireScrubSource(_colorTintPad, fx: true);

        _tempPill = new NumericScrubPill(
            UiText.Get("色温"), -100, 100, 1, 0,
            v => v > 0 ? $"+{v:0}" : $"{v:0}",
            _glassBrushes,
            UiText.Get("左拉偏冷月光蓝，右拉偏暖琥珀光；适合统一桌面冷暖氛围。"));
        _tintPill = new NumericScrubPill(
            UiText.Get("色调"), -100, 100, 1, 0,
            v => v > 0 ? $"+{v:0}" : $"{v:0}",
            _glassBrushes,
            UiText.Get("左拉偏青绿，右拉偏玫红；用于校正偏色或打造空气感粉调。"));
        WireScrubSource(_tempPill, fx: true);
        WireScrubSource(_tintPill, fx: true);

        _colorTintPad.Edited += (temp, tint, isCommit) =>
        {
            if (_suppressFxEvents) return;
            _fxProfile.Temperature = Math.Round(temp, 2);
            _fxProfile.Tint = Math.Round(tint, 2);
            if (_tempPill is not null) _tempPill.Value = _fxProfile.Temperature;
            if (_tintPill is not null) _tintPill.Value = _fxProfile.Tint;
            OnFxProfileEdited(immediate: isCommit, autoEnable: !(isCommit && _fxProfile.Temperature == 0 && _fxProfile.Tint == 0));
        };
        _tempPill.Edited += (v, isCommit) =>
        {
            if (_suppressFxEvents) return;
            _fxProfile.Temperature = Math.Round(v, 2);
            _colorTintPad?.SetValues(_fxProfile.Temperature, _fxProfile.Tint);
            OnFxProfileEdited(immediate: isCommit, autoEnable: !(isCommit && _fxProfile.Temperature == 0));
        };
        _tintPill.Edited += (v, isCommit) =>
        {
            if (_suppressFxEvents) return;
            _fxProfile.Tint = Math.Round(v, 2);
            _colorTintPad?.SetValues(_fxProfile.Temperature, _fxProfile.Tint);
            OnFxProfileEdited(immediate: isCommit, autoEnable: !(isCommit && _fxProfile.Tint == 0));
        };
        _fxRefreshers.Add(p =>
        {
            _colorTintPad?.SetValues(p.Temperature, p.Tint);
            if (_tempPill is not null) _tempPill.Value = p.Temperature;
            if (_tintPill is not null) _tintPill.Value = p.Tint;
        });

        tonePanel.Children.Add(_colorTintPad);
        var tempTintPills = new Grid { ColumnSpacing = 8 };
        tempTintPills.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tempTintPills.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        SetColumn(_tempPill, 0); tempTintPills.Children.Add(_tempPill);
        SetColumn(_tintPill, 1); tempTintPills.Children.Add(_tintPill);
        tonePanel.Children.Add(tempTintPills);

        tonePanel.Children.Add(CreateFxSliderControl(
            UiText.Get("黑点（哑光 / 压黑）"),
            UiText.Get("左拉压深暗部增强质感，右拉抬高黑点呈现胶片哑光褪色。"),
            -50, 100, 1, 0,
            p => p.BlackPoint, (p, v) => p.BlackPoint = v,
            v => v > 0 ? $"+{v:0}" : $"{v:0}", StudioRamp.Fill));
        tonePanel.Children.Add(CreateFxSliderControl(
            UiText.Get("护眼压暗"),
            UiText.Get("柔和降低桌面亮度减少刺眼感，适合深夜使用且零动画耗电。"),
            0, 80, 1, 0,
            p => p.NightDim, (p, v) => p.NightDim = v,
            v => $"{v:0}%", StudioRamp.Dim));
        tonePanel.Children.Add(CreateFxSliderControl(
            UiText.Get("光学暗角"),
            UiText.Get("压暗屏幕四角聚焦画面中心，并提升边缘桌面图标可读性。"),
            0, 100, 1, 0,
            p => p.VignetteStrength, (p, v) => p.VignetteStrength = v,
            v => $"{v:0}%"));

        var vignetteSub = CreateFxSubGroupContainer();
        vignetteSub.Children.Add(CreateFxSliderControl(
            UiText.Get("暗角范围"),
            UiText.Get("左拉暗角向内收紧更浓郁，右拉仅轻柔压暗最外圈边缘。"),
            20, 95, 1, WallpaperFxProfile.DefaultVignetteRadius,
            p => p.VignetteRadius, (p, v) => p.VignetteRadius = v,
            v => $"{v:0}%"));
        _fxVignetteSubGroup = vignetteSub;
        tonePanel.Children.Add(vignetteSub);

        (_fxToneExpander, _fxToneHeaderText) = CreateFxGroupExpander(
            UiText.Get("色温、色调与光影"),
            tonePanel,
            isExpanded: true);
        RegisterScrolledShadowTarget(_fxToneHeaderText);
        stack.Children.Add(_fxToneExpander);

        // Group 2: Film & Texture (胶片颗粒、复古扫描线)
        var filmPanel = new StackPanel { Spacing = 8 };
        filmPanel.Children.Add(CreateFxSliderControl(
            UiText.Get("胶片颗粒"),
            UiText.Get("叠加 35mm 胶片质感颗粒，缓解暗部色带并增添电影氛围。"),
            0, 100, 1, 0,
            p => p.GrainStrength, (p, v) => p.GrainStrength = v,
            v => $"{v:0}%"));

        var grainSub = CreateFxSubGroupContainer();
        grainSub.Children.Add(CreateFxSliderControl(
            UiText.Get("颗粒粗细"),
            UiText.Get("左拉颗粒更细腻胶片感，右拉颗粒更粗犷复古。"),
            50, 250, 5, WallpaperFxProfile.DefaultGrainScale,
            p => p.GrainScale, (p, v) => p.GrainScale = v,
            v => $"{v:0}%"));
        grainSub.Children.Add(CreateFxBoolControl(
            UiText.Get("动态电影颗粒"),
            UiText.Get("开启后以 24fps 电影快门微动；关闭则静止零 GPU 常驻消耗。"),
            p => p.GrainAnimated, (p, b) => p.GrainAnimated = b));
        _fxGrainSubGroup = grainSub;
        filmPanel.Children.Add(grainSub);

        filmPanel.Children.Add(CreateFxSliderControl(
            UiText.Get("复古扫描线"),
            UiText.Get("模拟老式 CRT 显像管或终端扫线；支持横向、竖向、网格、自定义色与动态闪烁。"),
            0, 100, 1, 0,
            p => p.ScanlineStrength, (p, v) => p.ScanlineStrength = v,
            v => $"{v:0}%"));

        var scanlineSub = CreateFxSubGroupContainer();
        scanlineSub.Children.Add(CreateFxScanlineOrientationControl(
            UiText.Get("扫描线方向"),
            UiText.Get("切换横向 CRT 扫线、竖向栅格或 Amadeus 风格双向网格。")));
        scanlineSub.Children.Add(CreateFxPillRow(
            CreateFxNumericPill(
                UiText.Get("间距"),
                UiText.Get("左拉线条更密集细腻，右拉间距更宽更具复古显示器感。"),
                1, 4, 0.5, WallpaperFxProfile.DefaultScanlineDensity,
                p => p.ScanlineDensity, (p, v) => p.ScanlineDensity = v,
                v => $"{v:0.#}px"),
            CreateFxNumericPill(
                UiText.Get("闪烁"),
                UiText.Get("0% 为静止零耗电；调高后出现 Amadeus 风格随机信号闪烁与干扰亮带，全屏自动暂停。"),
                0, 100, 1, WallpaperFxProfile.DefaultScanlineFlicker,
                p => p.ScanlineFlicker, (p, v) => p.ScanlineFlicker = v,
                v => $"{v:0}%"),
            CreateFxNumericPill(
                UiText.Get("速度"),
                UiText.Get("调整随机干扰闪烁与亮带刷新的节奏。"),
                20, 250, 5, WallpaperFxProfile.DefaultScanlineFlickerSpeed,
                p => p.ScanlineFlickerSpeed, (p, v) => p.ScanlineFlickerSpeed = v,
                v => $"{v:0}%")));
        scanlineSub.Children.Add(CreateFxColorControl(
            UiText.Get("扫描线颜色"),
            UiText.Get("默认经典暗色；选用青绿、琥珀或冰蓝等颜色可呈现终端发光扫线。"),
            WallpaperFxProfile.DefaultScanlineColorHex,
            p => p.ScanlineColorHex, (p, hex) => p.ScanlineColorHex = hex,
            ["#000000", "#38E8B5", "#F2A83B", "#5AA8FF", "#FF4D6D", "#E8F0FF"]));
        _fxScanlineSubGroup = scanlineSub;
        filmPanel.Children.Add(scanlineSub);

        (_fxFilmExpander, _fxFilmHeaderText) = CreateFxGroupExpander(
            UiText.Get("胶片颗粒与复古扫描线"),
            filmPanel,
            isExpanded: _fxProfile.GrainStrength > 0.01 || _fxProfile.ScanlineStrength > 0.01);
        RegisterScrolledShadowTarget(_fxFilmHeaderText);
        stack.Children.Add(_fxFilmExpander);

        // Group 3: Atmosphere, Static Fog, Dynamic Drift Fog & Dust Motes
        var atmosPanel = new StackPanel { Spacing = 8 };
        atmosPanel.Children.Add(CreateFxSliderControl(
            UiText.Get("静态薄雾"),
            UiText.Get("叠加静止空气薄雾且零动画耗电，可柔化壁纸边缘或任务栏区域。"),
            0, 100, 1, 0,
            p => p.StaticFogDensity, (p, v) => p.StaticFogDensity = v,
            v => $"{v:0}%"));

        var staticFogSub = CreateFxSubGroupContainer();
        staticFogSub.Children.Add(CreateFxFogPlacementControl(
            UiText.Get("静态雾位置"),
            UiText.Get("选择薄雾锚定在底部、顶部、四周边缘或全屏均匀漫射。")));
        staticFogSub.Children.Add(CreateFxSliderControl(
            UiText.Get("静态雾高度"),
            UiText.Get("左拉薄雾更低更贴边，右拉向画面中央延伸更远。"),
            15, 100, 1, WallpaperFxProfile.DefaultStaticFogHeight,
            p => p.StaticFogHeight, (p, v) => p.StaticFogHeight = v,
            v => $"{v:0}%"));
        staticFogSub.Children.Add(CreateFxColorControl(
            UiText.Get("静态雾颜色"),
            UiText.Get("选择薄雾颜色，冷蓝显清冷，暖白显晨光柔焦。"),
            WallpaperFxProfile.DefaultStaticFogColorHex,
            p => p.StaticFogColorHex, (p, hex) => p.StaticFogColorHex = hex,
            ["#D8E4F2", "#FFF3E0", "#C7D2FE", "#E2F8F0", "#1E293B"]));
        _fxStaticFogSubGroup = staticFogSub;
        atmosPanel.Children.Add(staticFogSub);

        atmosPanel.Children.Add(CreateFxSliderControl(
            UiText.Get("动态流动雾"),
            UiText.Get("GPU 体积流动雾气，给静态或动态壁纸增添呼吸感。"),
            0, 100, 1, 0,
            p => p.DynamicFogDensity, (p, v) => p.DynamicFogDensity = v,
            v => $"{v:0}%"));

        var dynFogSub = CreateFxSubGroupContainer();
        dynFogSub.Children.Add(CreateFxPillRow(
            CreateFxNumericPill(
                UiText.Get("速度"),
                UiText.Get("左拉缓慢轻飘如晨雾，右拉加快流动营造云海或风雨感。"),
                10, 200, 5, WallpaperFxProfile.DefaultDynamicFogSpeed,
                p => p.DynamicFogSpeed, (p, v) => p.DynamicFogSpeed = v,
                v => $"{v:0}%"),
            CreateFxNumericPill(
                UiText.Get("尺度"),
                UiText.Get("左拉雾团细碎轻盈，右拉雾团宽大绵密。"),
                40, 200, 5, WallpaperFxProfile.DefaultDynamicFogScale,
                p => p.DynamicFogScale, (p, v) => p.DynamicFogScale = v,
                v => $"{v:0}%")));
        dynFogSub.Children.Add(CreateFxPillRow(
            CreateFxNumericPill(
                UiText.Get("高度"),
                UiText.Get("左拉贴近底部缓缓漂移，右拉覆盖更高画面区域。"),
                20, 100, 1, WallpaperFxProfile.DefaultDynamicFogHeight,
                p => p.DynamicFogHeight, (p, v) => p.DynamicFogHeight = v,
                v => $"{v:0}%"),
            CreateFxNumericPill(
                UiText.Get("角度"),
                UiText.Get("调整雾气飘动的风向角度，0° 水平向右，正负改变斜向。"),
                -180, 180, 1, WallpaperFxProfile.DefaultDynamicFogAngleDeg,
                p => p.DynamicFogAngleDeg, (p, v) => p.DynamicFogAngleDeg = v,
                v => $"{v:0}°",
                postSnapTransform: ScrubMath.ApplyAngleSoftSnap)));
        dynFogSub.Children.Add(CreateFxColorControl(
            UiText.Get("流动雾颜色"),
            UiText.Get("自定义流动雾气色调，适配夜景蓝雾、晨曦暖雾或奇幻氛围。"),
            WallpaperFxProfile.DefaultDynamicFogColorHex,
            p => p.DynamicFogColorHex, (p, hex) => p.DynamicFogColorHex = hex,
            ["#DCE8F8", "#FFE8CC", "#C4B5FD", "#BAE6FD", "#FBCFE8"]));
        _fxDynamicFogSubGroup = dynFogSub;
        atmosPanel.Children.Add(dynFogSub);

        atmosPanel.Children.Add(CreateFxSliderControl(
            UiText.Get("微尘光斑"),
            UiText.Get("在桌面叠加缓慢漂浮的柔和光斑微尘，营造阳光丁达尔氛围。"),
            0, 100, 1, 0,
            p => p.DustDensity, (p, v) => p.DustDensity = v,
            v => $"{v:0}%"));

        var dustSub = CreateFxSubGroupContainer();
        dustSub.Children.Add(CreateFxPillRow(
            CreateFxNumericPill(
                UiText.Get("速度"),
                UiText.Get("左拉如静止悬浮的细尘，右拉飘浮更轻快灵动。"),
                10, 200, 5, WallpaperFxProfile.DefaultDustSpeed,
                p => p.DustSpeed, (p, v) => p.DustSpeed = v,
                v => $"{v:0}%"),
            CreateFxNumericPill(
                UiText.Get("大小"),
                UiText.Get("左拉细小星点微尘，右拉柔和梦幻散景光斑。"),
                50, 200, 5, WallpaperFxProfile.DefaultDustSize,
                p => p.DustSize, (p, v) => p.DustSize = v,
                v => $"{v:0}%")));
        dustSub.Children.Add(CreateFxColorControl(
            UiText.Get("微尘颜色"),
            UiText.Get("暖金白像午后阳光尘埃，淡青蓝更适合夜空萤火氛围。"),
            WallpaperFxProfile.DefaultDustColorHex,
            p => p.DustColorHex, (p, hex) => p.DustColorHex = hex,
            ["#FFF4DC", "#BAE6FD", "#FDE68A", "#FBCFE8", "#BBF7D0"]));
        _fxDustSubGroup = dustSub;
        atmosPanel.Children.Add(dustSub);

        (_fxAtmosExpander, _fxAtmosHeaderText) = CreateFxGroupExpander(
            UiText.Get("静态雾、流动雾与微尘"),
            atmosPanel,
            isExpanded: _fxProfile.StaticFogDensity > 0.01 || _fxProfile.DynamicFogDensity > 0.01 || _fxProfile.DustDensity > 0.01);
        RegisterScrolledShadowTarget(_fxAtmosHeaderText);
        stack.Children.Add(_fxAtmosExpander);


        SyncFxStudioControlsFromProfile();
        return stack;
    }

    private (Expander Expander, TextBlock HeaderText) CreateFxGroupExpander(string title, FrameworkElement content, bool isExpanded)
    {
        var headerText = new TextBlock
        {
            Text = title,
            FontSize = 14, TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeights.SemiBold
        };
        var exp = new Expander
        {
            Header = headerText,
            IsExpanded = isExpanded,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(2, 8, 2, 4),
            CornerRadius = new CornerRadius(6),
            Background = TransparentBrush,
            BorderBrush = TransparentBrush,
            BorderThickness = new Thickness(0),
            Content = content
        };
        exp.Resources["ExpanderHeaderBackground"] = TransparentBrush;
        exp.Resources["ExpanderHeaderBackgroundPointerOver"] = _studioGhostHoverBrush;
        exp.Resources["ExpanderHeaderBackgroundPressed"] = _studioGhostPressedBrush;
        exp.Resources["ExpanderHeaderBorderBrush"] = _studioHairlineBrush;
        exp.Resources["ExpanderHeaderBorderBrushPointerOver"] = _studioHairlineBrush;
        exp.Resources["ExpanderHeaderBorderBrushPressed"] = _studioHairlineBrush;
        exp.Resources["ExpanderHeaderBorderThickness"] = new Thickness(0, 0, 0, 1);
        exp.Resources["ExpanderContentBackground"] = TransparentBrush;
        exp.Resources["ExpanderContentBorderBrush"] = TransparentBrush;
        exp.Resources["ExpanderContentBorderThickness"] = new Thickness(0);
        exp.Resources["ExpanderMinHeight"] = 34.0;
        exp.Resources["ExpanderHeaderPadding"] = new Thickness(4, 4, 4, 4);
        return (exp, headerText);
    }

    private StackPanel CreateFxSubGroupContainer() => new()
    {
        Spacing = 6,
        Margin = new Thickness(8, 0, 0, 2),
        Padding = new Thickness(8, 6, 0, 2),
        BorderThickness = new Thickness(2, 0, 0, 0),
        BorderBrush = _studioAccentBorderBrush,
        Visibility = Visibility.Collapsed
    };

    private FrameworkElement CreateFxSliderControl(
        string label,
        string hint,
        double min,
        double max,
        double step,
        double defaultValue,
        Func<WallpaperFxProfile, double> getter,
        Action<WallpaperFxProfile, double> setter,
        Func<double, string> formatter, StudioRamp ramp = StudioRamp.Fill)
    {
        var slider = MakeScrubber(label, min, max, step, defaultValue, formatter, ramp, hint, fx: true);
        slider.Edited += (x, reset) =>
        {
            if (_suppressFxEvents) return;
            double value = Math.Round(x, 2);
            setter(_fxProfile, value);
            OnFxProfileEdited(immediate: reset, autoEnable: !reset);
        };
        _fxRefreshers.Add(profile => slider.Value = getter(profile));
        return slider;
    }

    private NumericScrubPill CreateFxNumericPill(
        string label,
        string hint,
        double min,
        double max,
        double step,
        double defaultValue,
        Func<WallpaperFxProfile, double> getter,
        Action<WallpaperFxProfile, double> setter,
        Func<double, string> formatter,
        Func<double, bool, double>? postSnapTransform = null)
    {
        var pill = new NumericScrubPill(label, min, max, step, defaultValue, formatter, _glassBrushes, hint, postSnapTransform);
        WireScrubSource(pill, fx: true);
        pill.Edited += (x, isCommit) =>
        {
            if (_suppressFxEvents) return;
            double value = Math.Round(x, 2);
            setter(_fxProfile, value);
            OnFxProfileEdited(immediate: isCommit, autoEnable: !isCommit);
        };
        _fxRefreshers.Add(profile => pill.Value = getter(profile));
        return pill;
    }

    private static Grid CreateFxPillRow(params NumericScrubPill[] pills)
    {
        var row = new Grid { ColumnSpacing = 8 };
        for (int i = 0; i < pills.Length; i++)
        {
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            SetColumn(pills[i], i);
            row.Children.Add(pills[i]);
        }
        return row;
    }

    private FrameworkElement CreateFxBoolControl(
        string label,
        string hint,
        Func<WallpaperFxProfile, bool> getter,
        Action<WallpaperFxProfile, bool> setter)
    {
        var tile = new ToggleTileCard(label, defaultValue: false, initialValue: getter(_fxProfile), _glassBrushes);
        ToolTipService.SetToolTip(tile, hint);
        tile.Toggled += isOn =>
        {
            if (_suppressFxEvents) return;
            setter(_fxProfile, isOn);
            OnFxProfileEdited(immediate: true, autoEnable: true);
        };
        _fxRefreshers.Add(p => tile.IsOn = getter(p));
        return tile;
    }

    private FrameworkElement CreateFxScanlineOrientationControl(string label, string hint)
    {
        var root = new StackPanel { Spacing = 4 };
        ToolTipService.SetToolTip(root, hint);

        root.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = _glassBrushes.TextSecondary
        });

        ScanlineOrientation[] modes = [ScanlineOrientation.Horizontal, ScanlineOrientation.Vertical, ScanlineOrientation.Grid];
        SegmentedOption[] options =
        [
            new(UiText.Get("横向")),
            new(UiText.Get("竖向")),
            new(UiText.Get("网格"))
        ];

        int initial = Array.IndexOf(modes, _fxProfile.ScanlineOrientation);
        var strip = new SegmentedIconStrip(options, initial >= 0 ? initial : 0, _glassBrushes, label);
        strip.SelectionChanged += idx =>
        {
            if (_suppressFxEvents || idx < 0 || idx >= modes.Length) return;
            _fxProfile.ScanlineOrientation = modes[idx];
            OnFxProfileEdited(immediate: true, autoEnable: true);
        };
        root.Children.Add(strip);
        _fxRefreshers.Add(p =>
        {
            int idx = Array.IndexOf(modes, p.ScanlineOrientation);
            strip.SelectedIndex = idx >= 0 ? idx : 0;
        });
        return root;
    }

    private FrameworkElement CreateFxFogPlacementControl(string label, string hint)
    {
        var root = new StackPanel { Spacing = 4 };
        ToolTipService.SetToolTip(root, hint);

        root.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = _glassBrushes.TextSecondary
        });

        FogPlacement[] modes = [FogPlacement.Bottom, FogPlacement.Top, FogPlacement.Edges, FogPlacement.Full];
        SegmentedOption[] options =
        [
            new(UiText.Get("底部"), ToolTip: UiText.Get("底部（衬托任务栏）")),
            new(UiText.Get("顶部"), ToolTip: UiText.Get("顶部（空气感天光）")),
            new(UiText.Get("四周"), ToolTip: UiText.Get("四周边缘柔焦")),
            new(UiText.Get("全屏"), ToolTip: UiText.Get("全屏均匀漫射"))
        ];

        int initial = Array.IndexOf(modes, _fxProfile.StaticFogPlacement);
        var strip = new SegmentedIconStrip(options, initial >= 0 ? initial : 0, _glassBrushes, label);
        strip.SelectionChanged += idx =>
        {
            if (_suppressFxEvents || idx < 0 || idx >= modes.Length) return;
            _fxProfile.StaticFogPlacement = modes[idx];
            OnFxProfileEdited(immediate: true, autoEnable: true);
        };
        root.Children.Add(strip);
        _fxRefreshers.Add(p =>
        {
            int idx = Array.IndexOf(modes, p.StaticFogPlacement);
            strip.SelectedIndex = idx >= 0 ? idx : 0;
        });
        return root;
    }

    private FrameworkElement CreateFxColorControl(
        string label,
        string hint,
        string defaultHex,
        Func<WallpaperFxProfile, string> getter,
        Action<WallpaperFxProfile, string> setter,
        IReadOnlyList<string> quickSwatches)
    {
        var root = new StackPanel { Spacing = 3 };
        ToolTipService.SetToolTip(root, hint);

        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        row.Children.Add(new TextBlock
        {
            Text = label, TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });

        Color currentColor = ParseHexColor(getter(_fxProfile));
        var swatchBrush = new SolidColorBrush(currentColor);
        var swatchRect = new Border
        {
            Width = 22,
            Height = 16,
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            BorderBrush = SwatchBorderBrush,
            Background = swatchBrush
        };
        var hexLabel = new TextBlock
        {
            Text = WallpaperColorMath.ToHex(currentColor.R, currentColor.G, currentColor.B),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        var swatchContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        swatchContent.Children.Add(swatchRect);
        swatchContent.Children.Add(hexLabel);

        ColorPicker? lazyPicker = null;
        var flyout = UiFlyouts.Decorate(new Flyout());
        void ApplyPickedColor(Color c, bool immediate)
        {
            currentColor = c;
            string hex = WallpaperColorMath.ToHex(c.R, c.G, c.B);
            swatchBrush.Color = c;
            hexLabel.Text = hex;
            setter(_fxProfile, hex);
            OnFxProfileEdited(immediate: immediate, autoEnable: true);
        }

        flyout.Opening += (_, _) =>
        {
            if (lazyPicker is null)
            {
                var flyoutStack = new StackPanel { Spacing = 8 };
                var quickRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                foreach (string swHex in quickSwatches)
                {
                    Color swColor = ParseHexColor(swHex);
                    var swBtn = new Button
                    {
                        Width = 26,
                        Height = 26,
                        Padding = new Thickness(0),
                        CornerRadius = new CornerRadius(13),
                        BorderThickness = new Thickness(1),
                        BorderBrush = SwatchBorderBrush,
                        Background = new SolidColorBrush(swColor)
                    };
                    ToolTipService.SetToolTip(swBtn, swHex);
                    swBtn.Click += (_, _) =>
                    {
                        _suppressFxEvents = true;
                        try { if (lazyPicker is not null) lazyPicker.Color = swColor; }
                        finally { _suppressFxEvents = false; }
                        ApplyPickedColor(swColor, immediate: true);
                    };
                    quickRow.Children.Add(swBtn);
                }
                flyoutStack.Children.Add(quickRow);

                lazyPicker = new ColorPicker
                {
                    Color = currentColor,
                    IsAlphaEnabled = false,
                    IsColorSpectrumVisible = true,
                    IsColorSliderVisible = true,
                    IsColorChannelTextInputVisible = false,
                    IsHexInputVisible = true,
                    IsMoreButtonVisible = false
                };
                lazyPicker.ColorChanged += (_, e) =>
                {
                    if (_suppressFxEvents) return;
                    ApplyPickedColor(e.NewColor, immediate: false);
                };
                flyoutStack.Children.Add(lazyPicker);
                flyout.Content = flyoutStack;
            }
            else
            {
                _suppressFxEvents = true;
                try { lazyPicker.Color = currentColor; }
                finally { _suppressFxEvents = false; }
            }
        };

        var colorBtn = new Button
        {
            Height = 28,
            Padding = new Thickness(6, 0, 8, 0),
            CornerRadius = new CornerRadius(6),
            Content = swatchContent,
            Flyout = flyout
        };
        SetColumn(colorBtn, 1);
        row.Children.Add(colorBtn);
        root.Children.Add(row);

        root.Children.Add(new TextBlock
        {
            Text = hint,
            FontSize = 12,
            Foreground = _studioMutedFgBrush,
            TextWrapping = TextWrapping.Wrap
        });

        _fxRefreshers.Add(p =>
        {
            string hex = string.IsNullOrWhiteSpace(getter(p)) ? defaultHex : getter(p);
            currentColor = ParseHexColor(hex);
            swatchBrush.Color = currentColor;
            hexLabel.Text = WallpaperColorMath.ToHex(currentColor.R, currentColor.G, currentColor.B);
            if (lazyPicker is not null) lazyPicker.Color = currentColor;
        });

        return root;
    }

    private async Task ApplyBuiltInFxPresetAsync(WallpaperFxPreset preset)
    {
        if (_document is null || _disposed) return;

        _fxProfile = preset.CreateProfile();
        SyncFxStudioControlsFromProfile();
        PublishFxLivePreview(_fxProfile);
        CommitFxProfileImmediately();

        // Auto-expand whichever FX group the preset activates so users can immediately see & tweak its sliders
        if (_fxFilmExpander is not null && (_fxProfile.GrainStrength > 0.01 || _fxProfile.ScanlineStrength > 0.01))
            _fxFilmExpander.IsExpanded = true;
        if (_fxAtmosExpander is not null && (_fxProfile.StaticFogDensity > 0.01 || _fxProfile.DynamicFogDensity > 0.01 || _fxProfile.DustDensity > 0.01))
            _fxAtmosExpander.IsExpanded = true;

        // Seamlessly apply paired WE native color/LUT suggestion when the wallpaper exposes WE color controls
        if (preset.WeNativeSuggestion is { } we && _bindingByKey.ContainsKey("wec_e"))
        {
            int brs = we.Brightness ?? 50;
            int con = we.Contrast ?? 50;
            int sa = we.Saturation ?? 50;
            int hue = we.HueShift ?? 50;
            bool enableColor = brs != 50 || con != 50 || sa != 50 || hue != 50;
            string lutId = we.BaseLutId ?? "";
            int lutAmt = string.IsNullOrEmpty(lutId) ? 100 : (we.LutStrength ?? 100);

            var recipe = new WallpaperFilterRecipe
            {
                Name = preset.GetDisplayName(),
                Brightness = brs,
                Contrast = con,
                Saturation = sa,
                HueShift = hue,
                ShadowMood = 0,
                BaseLutId = lutId,
                LutStrength = lutAmt
            };

            _baseBrightness = brs;
            _baseContrast = con;
            _shadowMood = 0;
            _activeLutId = lutId;

            var delta = WallpaperColorFilters.ApplyToConfig(recipe, _values);
            _values["wec_e"] = JsonValue.Create(enableColor);
            delta["wec_e"] = JsonValue.Create(enableColor);

            _suppressShadowMoodSync = true;
            _suppressEvents = true;
            try
            {
                ResetShadowMoodSliderQuietly();
                foreach (var (key, node) in delta)
                {
                    if (_bindingByKey.TryGetValue(key, out var binding))
                        binding.RefreshControl(node);
                }
                UpdateActiveLutCard();
                PopulateLutList();
            }
            finally
            {
                _suppressEvents = false;
                _suppressShadowMoodSync = false;
            }

            ApplyFilterAndConditions(fullPass: true);
            _store.RememberValues(
                _document.WallpaperFileKey,
                EffectiveMonitorIndex(),
                ClonePropertyMap(_values),
                ClonePropertyMap(_defaultValues),
                _wallpaperService.GetWallpaperEngineConfigPath());
            if (_isLoadedWallpaperActiveOnTarget)
                await ApplyWallpaperToTargetMonitorAsync(forceSwitch: false);
        }

        if (!_disposed)
        {
            SetStatus(_isLoadedWallpaperActiveOnTarget
                ? UiText.Format($"已应用氛围预设“{preset.GetDisplayName()}”")
                : UiText.Format($"已保存氛围预设“{preset.GetDisplayName()}”（未切换桌面）"));
        }
    }

    private void OnFxProfileEdited(bool immediate, bool autoEnable)
    {
        if (_document is null || _disposed) return;

        if (autoEnable && _fxProfile.HasAnyEffect && !_fxProfile.Enabled)
            _fxProfile.Enabled = true;

        // SetLivePreview normalizes its own copy. Defer layout-changing subgroup updates
        // until release to keep the active strip at the same screen coordinates.
        if (_dragSource is null || immediate) UpdateFxChromeState();
        PublishFxLivePreview(_fxProfile);

        if (immediate)
        {
            CommitFxProfileImmediately();
        }
        else
        {
            ScheduleDebouncedFxCommit();
        }
    }

    private void PublishFxLivePreview(WallpaperFxProfile profile)
    {
        if (_fxCoordinator is null || _hidden || _disposed) return;
        int cliMon = SelectedCliMonitorIndex();
        if (cliMon < 0)
        {
            int count = Math.Max(1, _monitorService.GetMonitorCount());
            for (int m = 0; m < count; m++)
                _fxCoordinator.SetLivePreview(m, profile);
        }
        else
        {
            _fxCoordinator.SetLivePreview(cliMon, profile);
        }
    }

    private void ScheduleDebouncedFxCommit()
    {
        if (_document is null) return;
        _fxPendingCommitKey = _document.WallpaperFileKey;
        _fxPendingCommitMonitor = EffectiveMonitorIndex();

        if (_fxCommitTimer is null)
        {
            _fxCommitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
            _fxCommitTimer.Tick += OnFxCommitTimerTick;
        }
        _fxCommitTimer.Stop();
        _fxCommitTimer.Start();
    }

    private void OnFxCommitTimerTick(object? sender, object e)
    {
        _fxCommitTimer?.Stop();
        FlushPendingFxCommit();
    }

    private void DisposeFxCommitTimer()
    {
        if (_fxCommitTimer is null) return;
        _fxCommitTimer.Stop();
        _fxCommitTimer.Tick -= OnFxCommitTimerTick;
        _fxCommitTimer = null;
    }

    private void FlushPendingFxCommit()
    {
        if (_fxCoordinator is null || string.IsNullOrWhiteSpace(_fxPendingCommitKey))
            return;
        string key = _fxPendingCommitKey;
        int mon = _fxPendingCommitMonitor;
        _fxPendingCommitKey = null;

        bool clearPreview = _isLoadedWallpaperActiveOnTarget;
        _fxCoordinator.SaveAndApply(key, mon, _fxProfile.CloneNormalized(), clearLivePreview: clearPreview);
        if (clearPreview && SelectedCliMonitorIndex() < 0)
            _fxCoordinator.ClearAllLivePreviews();
    }

    private void CommitFxProfileImmediately(bool forceClearLivePreview = false)
    {
        _fxCommitTimer?.Stop();
        _fxPendingCommitKey = null;
        if (_fxCoordinator is null || _document is null) return;

        bool clearPreview = forceClearLivePreview || _isLoadedWallpaperActiveOnTarget;
        _fxCoordinator.SaveAndApply(_document.WallpaperFileKey, EffectiveMonitorIndex(), _fxProfile.CloneNormalized(), clearLivePreview: clearPreview);
        if (clearPreview && (forceClearLivePreview || SelectedCliMonitorIndex() < 0))
            _fxCoordinator.ClearAllLivePreviews();
    }

    private void ResetFxProfileToDefault(bool commitImmediately)
    {
        _fxProfile = WallpaperFxProfile.CreateDefault();
        SyncFxStudioControlsFromProfile();
        if (commitImmediately)
            CommitFxProfileImmediately(forceClearLivePreview: true);
        else
            PublishFxLivePreview(_fxProfile);
    }

    private void CleanupFxOnDisposeOrSwitch(bool clearLivePreview)
    {
        _fxCommitTimer?.Stop();
        if (!string.IsNullOrWhiteSpace(_fxPendingCommitKey))
            FlushPendingFxCommit();
        if (clearLivePreview)
            _fxCoordinator?.ClearAllLivePreviews();
    }

    private void SyncFxStudioControlsFromProfile()
    {
        _suppressFxEvents = true;
        try
        {
            if (_fxMasterToggle is not null)
                _fxMasterToggle.IsOn = _fxProfile.Enabled;
            foreach (var refresh in _fxRefreshers)
                refresh(_fxProfile);
        }
        finally { _suppressFxEvents = false; }

        UpdateFxChromeState();
    }

    private void UpdateFxPausedNotice()
    {
        if (_fxPausedNoticeBanner is null) return;
        _fxPausedNoticeBanner.Visibility = App.Current.IsDesktopFxPaused
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdateFxChromeState()
    {
        UpdateFxPausedNotice();
        if (_fxMasterToggle is not null && _fxMasterToggle.IsOn != _fxProfile.Enabled)
        {
            _suppressFxEvents = true;
            try { _fxMasterToggle.IsOn = _fxProfile.Enabled; }
            finally { _suppressFxEvents = false; }
        }

        if (_fxStatusBadge is not null && _fxStatusBadgeText is not null)
        {
            _fxStatusBadge.Background = TransparentBrush;
            _fxStatusBadgeText.Foreground = _studioMutedFgBrush;
            if (_fxProfile.IsActive)
            {
                _fxStatusBadgeText.Text = _fxProfile.HasAnimation
                    ? UiText.Get("已开启")
                    : UiText.Get("静止零耗电");
            }
            else if (_fxProfile.HasAnyEffect)
            {
                _fxStatusBadgeText.Text = UiText.Get("已暂停");
            }
            else
            {
                _fxStatusBadgeText.Text = UiText.Get("未启用");
            }
        }

        if (_fxResetAllBtn is not null)
            _fxResetAllBtn.Visibility = _fxProfile.HasAnyEffect || _fxProfile.Enabled ? Visibility.Visible : Visibility.Collapsed;

        // Progressive disclosure of sub-parameters when primary effect intensity > 0
        if (_fxVignetteSubGroup is not null)
            _fxVignetteSubGroup.Visibility = _fxProfile.VignetteStrength > 0.01 ? Visibility.Visible : Visibility.Collapsed;
        if (_fxGrainSubGroup is not null)
            _fxGrainSubGroup.Visibility = _fxProfile.GrainStrength > 0.01 ? Visibility.Visible : Visibility.Collapsed;
        if (_fxScanlineSubGroup is not null)
            _fxScanlineSubGroup.Visibility = _fxProfile.ScanlineStrength > 0.01 ? Visibility.Visible : Visibility.Collapsed;
        if (_fxStaticFogSubGroup is not null)
            _fxStaticFogSubGroup.Visibility = _fxProfile.StaticFogDensity > 0.01 ? Visibility.Visible : Visibility.Collapsed;
        if (_fxDynamicFogSubGroup is not null)
            _fxDynamicFogSubGroup.Visibility = _fxProfile.DynamicFogDensity > 0.01 ? Visibility.Visible : Visibility.Collapsed;
        if (_fxDustSubGroup is not null)
            _fxDustSubGroup.Visibility = _fxProfile.DustDensity > 0.01 ? Visibility.Visible : Visibility.Collapsed;

        // Update group headers with active count badges
        int toneCount = (Math.Abs(_fxProfile.Temperature) > 0.01 ? 1 : 0)
            + (Math.Abs(_fxProfile.Tint) > 0.01 ? 1 : 0)
            + (Math.Abs(_fxProfile.BlackPoint) > 0.01 ? 1 : 0)
            + (_fxProfile.NightDim > 0.01 ? 1 : 0)
            + (_fxProfile.VignetteStrength > 0.01 ? 1 : 0);
        int filmCount = (_fxProfile.GrainStrength > 0.01 ? 1 : 0)
            + (_fxProfile.ScanlineStrength > 0.01 ? 1 : 0);
        int atmosCount = (_fxProfile.StaticFogDensity > 0.01 ? 1 : 0)
            + (_fxProfile.DynamicFogDensity > 0.01 ? 1 : 0)
            + (_fxProfile.DustDensity > 0.01 ? 1 : 0);

        if (_fxToneHeaderText is not null)
            _fxToneHeaderText.Text = toneCount > 0 ? UiText.Format($"色温、色调与光影 ({toneCount})") : UiText.Get("色温、色调与光影");
        if (_fxFilmHeaderText is not null)
            _fxFilmHeaderText.Text = filmCount > 0 ? UiText.Format($"胶片颗粒与复古扫描线 ({filmCount})") : UiText.Get("胶片颗粒与复古扫描线");
        if (_fxAtmosHeaderText is not null)
            _fxAtmosHeaderText.Text = atmosCount > 0 ? UiText.Format($"静态雾、流动雾与微尘 ({atmosCount})") : UiText.Get("静态雾、流动雾与微尘");

        // Highlight matching curated preset chip (zero allocations via static profile cache)
        foreach (var preset in WallpaperFxPresets.All)
        {
            if (!_fxPresetButtons.TryGetValue(preset.Id, out var btn)) continue;
            bool match = _fxProfile.IsActive
                && BuiltInPresetProfiles.TryGetValue(preset.Id, out var presetProfile)
                && _fxProfile.Equals(presetProfile);
            btn.Background = match ? _studioAccentTintBrush : _studioPresetBgBrush;
            btn.BorderBrush = match ? _studioAccentBorderBrush : _studioCardBorderBrush;
            if (_fxPresetDots.TryGetValue(preset.Id, out var dot))
                dot.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdateWorkspaceActiveDots();
    }

    private CustomFxRecipe? FindPairedFxRecipe(string id, string name)
    {
        if (_fxCoordinator is null) return null;
        var list = _fxCoordinator.Store.ListCustomRecipes();
        return list.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private string BuildUnifiedRecipeShareJson(WallpaperFilterRecipe recipe, bool indented)
    {
        string baseJson = WallpaperColorFilters.ExportRecipeJson(recipe);
        var paired = FindPairedFxRecipe(recipe.Id, recipe.Name);
        if (paired is null || !paired.FxProfile.IsActive)
        {
            if (indented) return baseJson;
            return JsonNode.Parse(baseJson)?.ToJsonString(CompactJsonOptions) ?? baseJson;
        }

        if (JsonNode.Parse(baseJson) is JsonObject obj)
        {
            obj["fxProfile"] = System.Text.Json.JsonSerializer.SerializeToNode(
                paired.FxProfile.CloneNormalized(),
                AppStoresJsonContext.FxStore.WallpaperFxProfile);
            return obj.ToJsonString(indented ? IndentedJsonOptions : CompactJsonOptions);
        }
        return baseJson;
    }

    private static WallpaperFxProfile? TryExtractSharedFxProfile(string rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput)) return null;
        string trimmed = rawInput.Trim();
        string jsonText = trimmed;
        if (!trimmed.StartsWith('{'))
        {
            try { jsonText = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(trimmed)).Trim(); }
            catch (FormatException) { return null; }
        }
        try
        {
            if (JsonNode.Parse(jsonText) is JsonObject obj && obj["fxProfile"] is JsonObject fxObj)
            {
                return System.Text.Json.JsonSerializer.Deserialize(
                    fxObj.ToJsonString(),
                    AppStoresJsonContext.FxStore.WallpaperFxProfile)?.CloneNormalized();
            }
        }
        catch (System.Text.Json.JsonException) { }
        return null;
    }

    private static int ReadIntValue(IReadOnlyDictionary<string, JsonNode?> values, string key, int fallback)
    {
        if (!values.TryGetValue(key, out var node)) return fallback;
        return Math.Clamp((int)Math.Round(ReadDouble(node, fallback)), 0, 100);
    }

    private static string ReadStringValue(IReadOnlyDictionary<string, JsonNode?> values, string key, string fallback) =>
        values.TryGetValue(key, out var node) ? ReadString(node, fallback) : fallback;

    private static Color ParseHexColor(string hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return Color.FromArgb(255, 148, 163, 184);
        string h = hex.TrimStart('#');
        if (h.Length == 6
            && byte.TryParse(h[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r)
            && byte.TryParse(h[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g)
            && byte.TryParse(h[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
        {
            return Color.FromArgb(255, r, g, b);
        }
        return Color.FromArgb(255, 148, 163, 184);
    }
}
