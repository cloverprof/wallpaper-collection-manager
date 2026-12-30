using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using WallArchivist.Controls;
using WallArchivist.Services;
using Windows.Graphics.Imaging;
using Windows.System;

namespace WallArchivist.Views;

internal sealed partial class WallpaperConfigPanel
{
    private MonitorFramingCanvas? _framingCanvas;
    private FrameworkElement? _framingStudioRoot;
    private Expander? _rawAlignmentExpander;
    private TextBlock? _framingMonitorBadgeText;
    private TextBlock? _framingWallpaperBadgeText;
    private TextBlock? _framingReadoutText;
    private NumericScrubPill? _framingXPill;
    private NumericScrubPill? _framingYPill;
    private NumericScrubPill? _framingZoomPill;
    private ToggleButton? _framingStepToggle;
    private ToggleButton? _framingFlipToggle;
    private bool _framingMicroStep;
    private DetectedFace? _cachedFace;
    private string? _cachedFaceImagePath;
    private MonitorGeometry _activeMonitorGeom = MonitorGeometry.Default16x10;
    private double _activeWallpaperAspect = 16.0 / 9.0;
    private WallpaperAspectInfo _activeAspectInfo = WallpaperAspectInfo.Unknown;

    private void ResetFramingStudioReferences()
    {
        if (_framingCanvas is not null)
        {
            _framingCanvas.FramingChanged -= OnCanvasFramingChanged;
            _framingCanvas.Dispose();
            _framingCanvas = null;
        }
        _framingStudioRoot = null;
        _rawAlignmentExpander = null;
        _framingMonitorBadgeText = null;
        _framingWallpaperBadgeText = null;
        _framingReadoutText = null;
        _framingXPill = null;
        _framingYPill = null;
        _framingZoomPill = null;
        _framingStepToggle = null;
        _framingFlipToggle = null;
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
            VerticalAlignment = VerticalAlignment.Center,
            IsTextSelectionEnabled = true
        };
        Typography.SetNumeralAlignment(_framingMonitorBadgeText, FontNumeralAlignment.Tabular);
        infoRow.Children.Add(_framingMonitorBadgeText);

        _framingWallpaperBadgeText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = _studioMutedFgBrush,
            VerticalAlignment = VerticalAlignment.Center,
            IsTextSelectionEnabled = true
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
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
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
}
