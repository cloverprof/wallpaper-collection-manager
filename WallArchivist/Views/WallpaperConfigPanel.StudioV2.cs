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
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;

namespace WallArchivist.Views;

internal sealed partial class WallpaperConfigPanel
{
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
    private TextBlock? _framingMonitorBadgeText;
    private TextBlock? _framingWallpaperBadgeText;
    private TextBlock? _framingReadoutText;
    private Slider? _framingZoomSlider;
    private ToggleButton? _framingStepToggle;
    private ToggleButton? _framingFlipToggle;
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
    private Slider? _shadowMoodSlider;
    private TextBlock? _shadowMoodValueText;
    private StackPanel? _recipeChipsHost;
    private TextBlock? _recipeEmptyText;
    private Border? _activeLutSwatch;
    private TextBlock? _activeLutTitle;
    private TextBlock? _activeLutDesc;
    private StackPanel? _activeLutTagsHost;
    private ToggleButton? _lutBrowserToggle;
    private Border? _lutBrowserDrawer;
    private TextBox? _lutSearchBox;
    private StackPanel? _lutListHost;
    private LutToneCategory? _selectedLutCategory;
    private readonly Dictionary<LutToneCategory, ToggleButton> _lutCategoryChips = new();
    private ToggleButton? _lutAllCategoryChip;
    private string _activeLutId = "";
    private bool _suppressShadowMoodSync;

    // Theme-aware instance-owned brushes for Studio V2 surfaces
    private readonly SolidColorBrush _studioCardBgBrush = new();
    private readonly SolidColorBrush _studioCardBorderBrush = new();
    private readonly SolidColorBrush _studioChipBgBrush = new();
    private readonly SolidColorBrush _studioTagBgBrush = new();
    private readonly SolidColorBrush _studioMutedFgBrush = new();
    private readonly SolidColorBrush _studioAccentTintBrush = new();
    private readonly SolidColorBrush _studioAccentBorderBrush = new();

    private void ApplyStudioV2ThemeBrushes()
    {
        var theme = ThemeService.Active;
        bool light = theme.Mode == ElementTheme.Light;
        var accent = theme.AccentColor;
        if (accent.A == 0) accent = Color.FromArgb(255, 59, 130, 246);

        FooterBorderBrush.Color = light ? Color.FromArgb(36, 15, 23, 42) : Color.FromArgb(40, 255, 255, 255);
        SectionBgBrush.Color = light ? Color.FromArgb(140, 255, 255, 255) : Color.FromArgb(42, 255, 255, 255);
        SectionBorderBrush.Color = light ? Color.FromArgb(38, 15, 23, 42) : Color.FromArgb(30, 255, 255, 255);
        DividerBrush.Color = light ? Color.FromArgb(40, 15, 23, 42) : Color.FromArgb(45, 255, 255, 255);
        SwatchBorderBrush.Color = light ? Color.FromArgb(90, 15, 23, 42) : Color.FromArgb(120, 255, 255, 255);
        LiveBgBrush.Color = light ? Color.FromArgb(42, 22, 163, 74) : Color.FromArgb(64, 46, 204, 113);
        LiveFgBrush.Color = light ? Color.FromArgb(255, 21, 128, 61) : Color.FromArgb(255, 134, 239, 172);
        PendingBgBrush.Color = light ? Color.FromArgb(42, 202, 138, 4) : Color.FromArgb(55, 250, 204, 21);
        PendingFgBrush.Color = light ? Color.FromArgb(255, 161, 98, 7) : Color.FromArgb(255, 253, 224, 71);

        _studioCardBgBrush.Color = light ? Color.FromArgb(115, 241, 245, 249) : Color.FromArgb(44, 255, 255, 255);
        _studioCardBorderBrush.Color = light ? Color.FromArgb(42, 15, 23, 42) : Color.FromArgb(34, 255, 255, 255);
        _studioChipBgBrush.Color = light ? Color.FromArgb(95, 226, 232, 240) : Color.FromArgb(34, 255, 255, 255);
        _studioTagBgBrush.Color = light ? Color.FromArgb(140, 226, 232, 240) : Color.FromArgb(46, 255, 255, 255);
        _studioMutedFgBrush.Color = light ? Color.FromArgb(220, 41, 55, 75) : Color.FromArgb(225, 226, 232, 240);
        _studioAccentTintBrush.Color = Color.FromArgb(light ? (byte)34 : (byte)48, accent.R, accent.G, accent.B);
        _studioAccentBorderBrush.Color = Color.FromArgb(light ? (byte)130 : (byte)145, accent.R, accent.G, accent.B);

        _framingCanvas?.ApplyThemeBrushes();
    }

    private void ResetStudioV2References()
    {
        if (_framingCanvas is not null)
        {
            _framingCanvas.FramingChanged -= OnCanvasFramingChanged;
            _framingCanvas.Dispose();
            _framingCanvas = null;
        }
        _framingMonitorBadgeText = null;
        _framingWallpaperBadgeText = null;
        _framingReadoutText = null;
        _framingZoomSlider = null;
        _framingStepToggle = null;
        _framingFlipToggle = null;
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
        SyncFramingStudioFromValues();
        UpdateActiveLutCard();
        PopulateLutList();
        RefreshRecipeChips();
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
            Opacity = 0.88,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        infoRow.Children.Add(_framingMonitorBadgeText);

        _framingWallpaperBadgeText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = _studioMutedFgBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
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
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        zoomHeader.Children.Add(_framingReadoutText);

        _framingFlipToggle = new ToggleButton
        {
            Height = 26,
            Padding = new Thickness(7, 0, 7, 0),
            FontSize = 12,
            CornerRadius = new CornerRadius(4),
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

        _framingZoomSlider = new Slider
        {
            Minimum = WallpaperFramingMath.MinZoom,
            Maximum = WallpaperFramingMath.MaxZoom,
            StepFrequency = 0.1,
            IsThumbToolTipEnabled = false,
            Margin = new Thickness(0, -2, 0, -2)
        };
        _framingZoomSlider.ValueChanged += (_, e) =>
        {
            if (_suppressEvents) return;
            var cur = WallpaperFramingState.FromPropertyMap(_values);
            var next = (cur with
            {
                Alignment = WallpaperAlignmentMode.Free,
                AlignmentZoom = Math.Round(e.NewValue, 1)
            }).Clamped();
            ApplyFramingStateToPanel(next, immediate: false);
        };
        zoomStack.Children.Add(_framingZoomSlider);

        // Compact Nudge Pad row (±0.5% / ±0.1%)
        var nudgeRow = new Grid { ColumnSpacing = 4 };
        nudgeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        nudgeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        nudgeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        nudgeRow.Children.Add(new TextBlock
        {
            Text = UiText.Get("微调"),
            FontSize = 12,
            Opacity = 0.85,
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
            Height = 26,
            MinWidth = 48,
            Padding = new Thickness(6, 0, 6, 0),
            FontSize = 12,
            CornerRadius = new CornerRadius(5),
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
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        SetColumn(text, 1);
        row.Children.Add(icon);
        row.Children.Add(text);

        var btn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Height = 30,
            Padding = new Thickness(6, 0, 6, 0),
            CornerRadius = new CornerRadius(6),
            Content = row
        };
        btn.Click += async (_, _) => await RunSmartFitAsync(mode);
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
            Content = new FontIcon { Glyph = "\uE81D", FontSize = 10 }
        };
        ToolTipService.SetToolTip(btn, UiText.Get("居中并填充屏幕"));
        btn.Click += async (_, _) => await RunSmartFitAsync(SmartFitMode.FillCenter);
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
                using var stream = new FileStream(previewPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length == 0 || stream.Length > 32 * 1024 * 1024) return (DetectedFace?)null;
                using var ras = stream.AsRandomAccessStream();
                var decoder = await BitmapDecoder.CreateAsync(ras);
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
                _wallpaper?.PreviewPath ?? _document.PreviewPath,
                _cachedFace, updatePreviewIfNull: true);
        }

        ApplyFilterAndConditions(fullPass: false);

        if (!changedAny) return;
        if (immediate)
        {
            _debounceTimer?.Stop();
            _ = FlushPendingDeltaAsync();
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
            _framingWallpaperBadgeText.Text = _activeAspectInfo.HasDimensions
                ? $"{FormatAspectShort(_activeWallpaperAspect)} ({_activeAspectInfo.Width}×{_activeAspectInfo.Height})"
                : FormatAspectShort(_activeWallpaperAspect);
        }

        _suppressEvents = true;
        try { UpdateFramingReadoutAndSlider(state); }
        finally { _suppressEvents = false; }

        _framingCanvas.UpdateState(
            _activeMonitorGeom, _activeWallpaperAspect, state,
            _wallpaper?.PreviewPath ?? _document.PreviewPath,
            _cachedFace, updatePreviewIfNull: true);
    }

    private void UpdateFramingReadoutAndSlider(WallpaperFramingState state)
    {
        if (_framingZoomSlider is not null)
            _framingZoomSlider.Value = Math.Clamp(state.AlignmentZoom, WallpaperFramingMath.MinZoom, WallpaperFramingMath.MaxZoom);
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

    private FrameworkElement BuildColorFilterStudioWidget()
    {
        var root = new StackPanel { Spacing = 8, Margin = new Thickness(0, 0, 0, 6) };

        // A. Custom Filter Recipes strip
        var recipeHeader = new Grid { ColumnSpacing = 6 };
        recipeHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        recipeHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        recipeHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        recipeHeader.Children.Add(new TextBlock
        {
            Text = UiText.Get("自定义滤镜"),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });

        var importRecipeBtn = new Button
        {
            Content = UiText.Get("导入"),
            Height = 26,
            Padding = new Thickness(8, 0, 8, 0),
            FontSize = 12,
            CornerRadius = new CornerRadius(5)
        };
        importRecipeBtn.Click += async (_, _) => await OpenImportFilterRecipeDialogAsync();
        SetColumn(importRecipeBtn, 1);
        recipeHeader.Children.Add(importRecipeBtn);

        var saveRecipeBtn = new Button
        {
            Content = UiText.Get("保存为自定义滤镜…"),
            Height = 26,
            Padding = new Thickness(8, 0, 8, 0),
            FontSize = 12,
            CornerRadius = new CornerRadius(5)
        };
        saveRecipeBtn.Click += async (_, _) => await OpenSaveFilterRecipeDialogAsync();
        SetColumn(saveRecipeBtn, 2);
        recipeHeader.Children.Add(saveRecipeBtn);
        root.Children.Add(recipeHeader);

        _recipeChipsHost = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5
        };
        var recipeScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollMode = ScrollMode.Auto,
            VerticalScrollMode = ScrollMode.Disabled,
            Content = _recipeChipsHost
        };
        root.Children.Add(recipeScroll);

        _recipeEmptyText = new TextBlock
        {
            Text = UiText.Get("暂无自定义滤镜，调整参数后可保存以便复用。"),
            FontSize = 12,
            Opacity = 0.80,
            TextWrapping = TextWrapping.Wrap
        };
        root.Children.Add(_recipeEmptyText);

        // B. Shadow Mood slider card (deterministic Brightness + Contrast mood curve)
        var moodCard = new Border
        {
            Background = _studioCardBgBrush,
            BorderBrush = _studioCardBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 6, 8, 4)
        };
        var moodStack = new StackPanel { Spacing = 2 };
        var moodTop = new Grid { ColumnSpacing = 6 };
        moodTop.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        moodTop.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        moodTop.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        moodTop.Children.Add(new TextBlock
        {
            Text = UiText.Get("暗部氛围"),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });

        var moodResetBtn = new Button
        {
            Width = 20,
            Height = 20,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Background = TransparentBrush,
            BorderThickness = new Thickness(0),
            Content = new FontIcon { Glyph = "\uE7A7", FontSize = 10 }
        };
        ToolTipService.SetToolTip(moodResetBtn, UiText.Get("重置暗部氛围为 0%"));
        moodResetBtn.Click += (_, _) =>
        {
            if (_shadowMoodSlider is not null) _shadowMoodSlider.Value = 0;
        };
        SetColumn(moodResetBtn, 1);
        moodTop.Children.Add(moodResetBtn);

        _shadowMoodValueText = new TextBlock
        {
            Text = UiText.Get("均衡"),
            FontSize = 12,
            Opacity = 0.88,
            VerticalAlignment = VerticalAlignment.Center
        };
        SetColumn(_shadowMoodValueText, 2);
        moodTop.Children.Add(_shadowMoodValueText);
        moodStack.Children.Add(moodTop);

        _shadowMoodSlider = new Slider
        {
            Minimum = -100,
            Maximum = 100,
            StepFrequency = 2,
            Value = 0,
            IsThumbToolTipEnabled = false,
            Margin = new Thickness(0, -4, 0, -2)
        };
        _shadowMoodSlider.ValueChanged += (_, e) =>
        {
            if (_suppressEvents || _suppressShadowMoodSync) return;
            _shadowMood = Math.Clamp(e.NewValue / 100.0, -1.0, 1.0);
            ApplyShadowMoodCurve(immediate: false);
        };
        moodStack.Children.Add(_shadowMoodSlider);

        var moodLegend = new Grid();
        moodLegend.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        moodLegend.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        moodLegend.Children.Add(new TextBlock { Text = UiText.Get("深邃压暗"), FontSize = 12, Opacity = 0.88 });
        var airyText = new TextBlock { Text = UiText.Get("通透提亮"), FontSize = 12, Opacity = 0.88 };
        SetColumn(airyText, 1);
        moodLegend.Children.Add(airyText);
        moodStack.Children.Add(moodLegend);

        moodCard.Child = moodStack;
        root.Children.Add(moodCard);

        RefreshRecipeChips();
        return root;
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
            _ = FlushPendingDeltaAsync();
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

        var summaryText = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var titleAndTags = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        _activeLutTitle = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        _activeLutTagsHost = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 3,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleAndTags.Children.Add(_activeLutTitle);
        titleAndTags.Children.Add(_activeLutTagsHost);
        summaryText.Children.Add(titleAndTags);

        _activeLutDesc = new TextBlock
        {
            FontSize = 12,
            Opacity = 0.85,
            TextWrapping = TextWrapping.Wrap
        };
        summaryText.Children.Add(_activeLutDesc);
        SetColumn(summaryText, 1);
        cardGrid.Children.Add(summaryText);

        _lutBrowserToggle = new ToggleButton
        {
            Height = 28,
            Padding = new Thickness(8, 0, 8, 0),
            FontSize = 12,
            CornerRadius = new CornerRadius(5),
            VerticalAlignment = VerticalAlignment.Center,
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
            PlaceholderText = UiText.Get("搜索滤镜名称、氛围或标签…"),
            Height = 30,
            FontSize = 12,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 3, 8, 3)
        };
        _lutSearchBox.TextChanged += (_, _) => PopulateLutList();
        drawerStack.Children.Add(_lutSearchBox);

        var chipsRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        _lutCategoryChips.Clear();
        foreach (var cat in LutCategoryOrder)
        {
            string label = cat is { } c ? WallpaperColorFilters.GetCategoryLabel(c) : UiText.Get("全部");
            var chip = new ToggleButton
            {
                Content = label,
                Height = 26,
                Padding = new Thickness(8, 0, 8, 0),
                FontSize = 12,
                CornerRadius = new CornerRadius(12),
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
        drawerStack.Children.Add(new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollMode = ScrollMode.Auto,
            VerticalScrollMode = ScrollMode.Disabled,
            Content = chipsRow
        });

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
        _activeLutSwatch.Background = new SolidColorBrush(ParseHexColor(desc.AccentHex));
        _activeLutTitle.Text = desc.GetDisplayName();
        _activeLutDesc.Text = desc.GetDescription();

        _activeLutTagsHost.Children.Clear();
        foreach (string tag in desc.GetTags())
        {
            _activeLutTagsHost.Children.Add(new Border
            {
                Background = _studioTagBgBrush,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 1),
                Child = new TextBlock { Text = tag, FontSize = 11.5, Opacity = 0.90 }
            });
        }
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
                Opacity = 0.82,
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
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            head.Children.Add(new TextBlock
            {
                Text = desc.GetDisplayName(),
                FontSize = 12,
                FontWeight = isSelected ? FontWeights.Bold : FontWeights.SemiBold
            });
            foreach (string tag in desc.GetTags())
            {
                head.Children.Add(new Border
                {
                    Background = _studioTagBgBrush,
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(5, 1, 5, 1),
                    Child = new TextBlock { Text = tag, FontSize = 11.5, Opacity = 0.90 }
                });
            }
            textCol.Children.Add(head);
            textCol.Children.Add(new TextBlock
            {
                Text = desc.GetDescription(),
                FontSize = 12,
                Opacity = 0.85,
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
            _ = FlushPendingDeltaAsync();
        }
    }

    private void RefreshRecipeChips()
    {
        if (_recipeChipsHost is null || _recipeEmptyText is null) return;
        _recipeChipsHost.Children.Clear();

        var recipes = _store.ListFilterRecipes();
        _recipeEmptyText.Visibility = recipes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var recipe in recipes)
        {
            var lutDesc = WallpaperColorFilters.FindById(recipe.BaseLutId) ?? WallpaperColorFilters.AllDescriptors[0];
            var chipContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            chipContent.Children.Add(new Border
            {
                Width = 8,
                Height = 8,
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(ParseHexColor(lutDesc.AccentHex)),
                VerticalAlignment = VerticalAlignment.Center
            });
            chipContent.Children.Add(new TextBlock
            {
                Text = recipe.Name,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            });

            var menu = new MenuFlyout();
            var captured = recipe;
            var renameItem = new MenuFlyoutItem { Text = UiText.Get("重命名"), Icon = new FontIcon { Glyph = "\uE8AC" } };
            renameItem.Click += async (_, _) => await RenameFilterRecipeDialogAsync(captured);
            menu.Items.Add(renameItem);

            var shareItem = new MenuFlyoutItem { Text = UiText.Get("导出分享字符串…"), Icon = new FontIcon { Glyph = "\uE72D" } };
            shareItem.Click += async (_, _) => await ExportFilterRecipeDialogAsync(captured);
            menu.Items.Add(shareItem);

            menu.Items.Add(new MenuFlyoutSeparator());
            var deleteItem = new MenuFlyoutItem { Text = UiText.Get("删除"), Icon = new FontIcon { Glyph = "\uE74D" } };
            deleteItem.Click += (_, _) =>
            {
                if (_store.DeleteFilterRecipe(captured.Id))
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
                CornerRadius = new CornerRadius(14),
                Background = _studioChipBgBrush,
                BorderBrush = _studioCardBorderBrush,
                BorderThickness = new Thickness(1),
                Content = chipContent,
                ContextFlyout = menu
            };
            ToolTipService.SetToolTip(chipBtn, UiText.Format($"左键应用“{recipe.Name}” · 右键重命名 / 导出 / 删除"));
            chipBtn.Click += async (_, _) => await ApplyFilterRecipeAsync(captured);
            _recipeChipsHost.Children.Add(chipBtn);
        }
    }

    private async Task ApplyFilterRecipeAsync(WallpaperFilterRecipe recipe)
    {
        if (_document is null) return;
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

        ApplyFilterAndConditions(fullPass: true);
        _store.RememberValues(_document.WallpaperFileKey, EffectiveMonitorIndex(), _values, _defaultValues);
        await ApplyWallpaperToTargetMonitorAsync(forceSwitch: !_isLoadedWallpaperActiveOnTarget);
        SetStatus(UiText.Format($"已应用自定义滤镜“{recipe.Name}”"));
    }

    private async Task OpenSaveFilterRecipeDialogAsync()
    {
        if (_document is null || XamlRoot is null) return;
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
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        string name = nameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            SetStatus(UiText.Get("请输入滤镜名称。"));
            return;
        }

        try
        {
            var recipe = new WallpaperFilterRecipe
            {
                Name = name,
                Brightness = _baseBrightness,
                Contrast = _baseContrast,
                Saturation = ReadIntValue(_values, "wec_sa", 50),
                HueShift = ReadIntValue(_values, "wec_hue", 50),
                ShadowMood = _shadowMood,
                BaseLutId = ReadStringValue(_values, "wcc_v", ""),
                LutStrength = ReadIntValue(_values, "wcc_amt", 100)
            };
            _store.SaveFilterRecipe(recipe);
            RefreshRecipeChips();
            SetStatus(UiText.Format($"已保存自定义滤镜“{name}”"));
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
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        string newName = nameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(newName)) return;

        var updated = recipe.CloneNormalized();
        updated.Name = newName;
        _store.SaveFilterRecipe(updated);
        RefreshRecipeChips();
        SetStatus(UiText.Format($"已重命名为“{newName}”"));
    }

    private async Task ExportFilterRecipeDialogAsync(WallpaperFilterRecipe recipe)
    {
        if (XamlRoot is null) return;
        string json = WallpaperColorFilters.ExportRecipeJson(recipe);
        string b64 = WallpaperColorFilters.ExportRecipeBase64(recipe);

        var editor = new TextBox
        {
            Text = b64,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            IsReadOnly = true,
            Height = 140,
            MinWidth = 340,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12
        };
        var feedback = new TextBlock { FontSize = 12, Opacity = 0.85, Visibility = Visibility.Collapsed };
        var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var copyB64 = new Button { Content = UiText.Get("复制 Base64"), Height = 28, FontSize = 12 };
        copyB64.Click += (_, _) =>
        {
            editor.Text = b64;
            CopyToClipboard(b64);
            feedback.Text = UiText.Get("已复制 Base64 分享字符串");
            feedback.Visibility = Visibility.Visible;
        };
        var copyJson = new Button { Content = UiText.Get("复制 JSON"), Height = 28, FontSize = 12 };
        copyJson.Click += (_, _) =>
        {
            editor.Text = json;
            CopyToClipboard(json);
            feedback.Text = UiText.Get("已复制 JSON 到剪贴板");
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
        await dialog.ShowAsync();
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
            FontFamily = new FontFamily("Consolas"),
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
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            var recipe = WallpaperColorFilters.ParseRecipeSharePayload(inputBox.Text);
            if (string.IsNullOrWhiteSpace(recipe.Name))
                recipe.Name = UiText.Format($"导入滤镜 {DateTime.Now:HHmm}");
            var saved = _store.SaveFilterRecipe(recipe);
            RefreshRecipeChips();
            await ApplyFilterRecipeAsync(saved);
        }
        catch (FormatException ex) { SetStatus(ex.Message); }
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
