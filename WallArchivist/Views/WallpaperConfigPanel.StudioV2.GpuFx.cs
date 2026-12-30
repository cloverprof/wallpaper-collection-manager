using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WallArchivist.Controls;
using WallArchivist.Services;

namespace WallArchivist.Views;

internal sealed partial class WallpaperConfigPanel
{
    private static readonly Dictionary<string, WallpaperFxProfile> BuiltInPresetProfiles = CreateBuiltInPresetProfileCache();

    private static Dictionary<string, WallpaperFxProfile> CreateBuiltInPresetProfileCache()
    {
        var map = new Dictionary<string, WallpaperFxProfile>(WallpaperFxPresets.All.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var preset in WallpaperFxPresets.All)
            map[preset.Id] = preset.CreateProfile();
        return map;
    }

    // Unified Desktop GPU Atmosphere & Optical FX Studio state
    private ColorTintPad2D? _colorTintPad;
    private NumericScrubPill? _tempPill;
    private NumericScrubPill? _tintPill;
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

    private void ResetGpuFxReferences()
    {
        _colorTintPad = null;
        _tempPill = null;
        _tintPill = null;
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

        _fxStatusBadgeText = new TextBlock
        {
            FontSize = 12,
            Foreground = _studioMutedFgBrush,
            IsTextSelectionEnabled = true
        };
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
        stack.Children.Add(BuildFxPresetGrid());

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
}
