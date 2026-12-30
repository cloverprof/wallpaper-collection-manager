using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Classification;
using WallArchivist.Services;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using WinRT.Interop;

namespace WallArchivist.Views;

/// <summary>Everything the cropper needs; sizes are the live sidebar / banner sizes in DIPs.</summary>
internal sealed record ThemeCropRequest(
    ImageSource Image,
    double ImageAspect,
    int SourceWidth,
    int SourceHeight,
    Size RailSize,
    Size BannerSize,
    CropFraming Banner,
    CropFraming Rail,
    CropFraming AutoBanner,
    CropFraming AutoRail,
    bool StartWithRail,
    string? ArtworkTint,
    string? SourceLabel);

internal sealed record ThemeCropResult(CropFraming Banner, CropFraming Rail, bool BannerIsAuto, bool RailIsAuto);

/// <summary>Stage surface that can swap the pointer cursor (ProtectedCursor is only settable from a subclass).</summary>
public sealed partial class CropStageGrid : Grid
{
    private InputSystemCursorShape? _shape;

    internal void UseCursor(InputSystemCursorShape shape)
    {
        if (_shape == shape) return;
        _shape = shape;
        var previous = ProtectedCursor;
        ProtectedCursor = InputSystemCursor.Create(shape);
        previous?.Dispose();
    }

    internal void ReleaseCursor()
    {
        var previous = ProtectedCursor;
        ProtectedCursor = null;
        _shape = null;
        previous?.Dispose();
    }
}

/// <summary>
/// Large owned modal window showing the full, uncropped artwork with an aspect-locked crop box for the
/// sidebar and the top banner. Move by dragging inside, resize from the four corner grips, or drag
/// outside the box to draw a new one. The surrounding miniature sidebar and banner preview the exact
/// result (with the real readability scrim and sample labels) before anything is saved.
/// </summary>
public sealed partial class ThemeCropperDialog : Window
{
    private const int RailIndex = 0, BannerIndex = 1;
    private const double GripRadius = 16, DrawThreshold = 5;

    private enum Gesture { None, Move, Resize, Draw }
    private enum Corner { TopLeft, TopRight, BottomLeft, BottomRight }

    private readonly TaskCompletionSource<ThemeCropResult?> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ThemeCropRequest _request;
    private readonly CropRect[] _rects = new CropRect[2];
    private readonly CropRect[] _autoRects = new CropRect[2];
    private readonly CropFraming[] _original = new CropFraming[2];
    private readonly CropFraming[] _auto = new CropFraming[2];
    private readonly CropFraming[] _fallback = new CropFraming[2];
    private readonly bool[] _touched = new bool[2];
    private readonly bool[] _isAuto = new bool[2];
    private int _target;
    private Rect _image;
    private Gesture _gesture;
    private uint? _pointer;
    private CropRect _startRect;
    private Point _startNorm, _pressPoint;
    private (double X, double Y) _anchor, _grab;
    private bool _drawArmed;
    private nint _owner;
    private bool _finished;
    private bool _chromeReady;
    private SystemBackdrop? _backdrop;
    private SecondaryThemeSignature? _lastThemeSignature;
    private TextShadowHelper? _textShadowHelper;
    private LinearGradientBrush? _glassRimBrush;
    private LinearGradientBrush? _topScrimBrush;
    private LinearGradientBrush? _bottomScrimBrush;
    private readonly SolidColorBrush _subtleCardBrush = new(Color.FromArgb(28, 255, 255, 255));
    private readonly SolidColorBrush _borderHairlineBrush = new(Color.FromArgb(62, 255, 255, 255));
    private readonly SolidColorBrush _mockPaneBrush = new(Color.FromArgb(160, 18, 24, 34));
    private readonly SolidColorBrush _textPrimaryBrush = new(Colors.White);
    private readonly SolidColorBrush _textSecondaryBrush = new(Color.FromArgb(242, 218, 227, 240));
    private readonly SolidColorBrush _helperTextBrush = new(Color.FromArgb(248, 236, 242, 252));
    private readonly SolidColorBrush _transparentBrush = new(Colors.Transparent);
    private InteractiveTourController? _tourController;
    private TourEntryChrome? _tourChrome;
    private RectInt32[] _lastPassthroughRects = [];

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnableWindow(nint hwnd, [MarshalAs(UnmanagedType.Bool)] bool enable);

    internal ThemeCropperDialog(ThemeCropRequest request)
    {
        _request = request;
        InitializeComponent();
        var themes = ThemeService.Active;
        themes.ThemeChanged += OnThemeChanged;
        Title = UiText.Get("调整主题取景");
        TitleText.Text = Title;
        SourceText.Text = request.SourceLabel ?? "";
        if (!string.IsNullOrWhiteSpace(SourceText.Text))
            ToolTipService.SetToolTip(SourceText, SourceText.Text);
        RailTargetText.Text = RailCaption.Text = UiText.Get("侧栏背景");
        BannerTargetText.Text = UiText.Get("顶栏横幅");
        HintText.Text = UiText.Get("拖动框内移动 · 拖动四角缩放 · 在框外拖出新选区 · 滚轮缩放");
        PreviewHint.Text = UiText.Get("左侧侧栏与上方横幅按应用中的真实比例实时预览，点击可切换目标。");
        ResetText.Text = UiText.Get("恢复自动取景");
        ApplyText.Text = UiText.Get("应用并保存");
        BannerHeading.Text = UiText.Get("壁纸库");
        BannerCaption.Text = UiText.Get("示例文字 · 预览可读性");
        StageCaption.Text = request.SourceWidth > 0
            ? UiText.Format($"完整原图 · {request.SourceWidth} × {request.SourceHeight}")
            : UiText.Get("完整原图");
        ToolTipService.SetToolTip(ResetButton, UiText.Get("将当前目标恢复为自动取景"));
        AutomationPropertiesHelper(ApplyButton, ApplyText.Text);
        AutomationPropertiesHelper(ResetButton, ResetText.Text);
        AutomationPropertiesHelper(Stage, HintText.Text);

        FullImage.Source = RailImage.Source = BannerImage.Source = request.Image;
        PaintMocks(themes);

        _original[RailIndex] = request.Rail;
        _original[BannerIndex] = request.Banner;
        _auto[RailIndex] = request.AutoRail;
        _auto[BannerIndex] = request.AutoBanner;
        for (int t = 0; t < 2; t++)
        {
            _fallback[t] = _original[t];
            _rects[t] = ThemeCropMath.FromFraming(_original[t], ImageAspect, Aspect(t));
            _autoRects[t] = ThemeCropMath.FromFraming(_auto[t], ImageAspect, Aspect(t));
            _isAuto[t] = _original[t] == _auto[t];
        }

        Thirds.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(140) };
        RailTarget.Click += (_, _) => SelectTarget(RailIndex);
        BannerTarget.Click += (_, _) => SelectTarget(BannerIndex);
        RailFrame.Tapped += (_, _) => SelectTarget(RailIndex);
        BannerFrame.Tapped += (_, _) => SelectTarget(BannerIndex);
        Stage.SizeChanged += (_, _) => LayoutStage();
        Stage.PointerPressed += Stage_PointerPressed;
        Stage.PointerMoved += Stage_PointerMoved;
        Stage.PointerReleased += Stage_PointerReleased;
        Stage.PointerCaptureLost += (_, _) => EndGesture();
        Stage.PointerWheelChanged += Stage_PointerWheelChanged;
        Stage.KeyDown += Stage_KeyDown;
        Root.KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Escape) return;
            if (_tourController?.IsActive == true) return;
            e.Handled = true;
            Finish(null);
        };
        ResetButton.Click += (_, _) => ResetTarget();
        CancelButton.Click += (_, _) => Finish(null);
        ApplyButton.Click += (_, _) => Finish(BuildResult());

        _tourController = new InteractiveTourController(
            Root,
            tourId: "theme-cropper",
            profileDirectory: LocalDataPaths.ProfileDirectory,
            options: new InteractiveTourOptions(CaptionTopClearance: 44.0));
        _tourChrome = TourChromeHelper.CreateEntry(
            tourId: "theme-cropper",
            profileDirectory: LocalDataPaths.ProfileDirectory,
            startTourAction: StartCropperTour,
            interactionDismissScope: Root,
            compact: false);
        TourEntryHost.Child = _tourChrome.Root;
        TitleBarArea.SizeChanged += OnTitleBarChromeSizeChanged;
        TourEntryHost.SizeChanged += OnTitleBarChromeSizeChanged;
        _tourChrome.Root.LayoutUpdated += TourChromeRoot_LayoutUpdated;

        Root.Loaded += OnRootLoaded;
        AppWindow.Changed += OnAppWindowChanged;
        AppWindow.Closing += OnAppWindowClosing;
        Closed += OnWindowClosed;
        SelectTarget(request.StartWithRail ? RailIndex : BannerIndex);
    }

    private void OnTitleBarChromeSizeChanged(object sender, SizeChangedEventArgs e) => UpdateTitleBarPassthrough();

    private void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        if (_finished) return;
        Stage.Focus(FocusState.Programmatic);
        UpdateTitleBarPassthrough();
        _tourChrome?.ScheduleFirstVisitHintIfUnseen();
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_finished) return;
        if (args.DidSizeChange || args.DidPositionChange)
            UpdateTitleBarPassthrough();
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (args.Cancel) return;
        // Ensure X-button close marks finished and re-enables owner BEFORE HWND destruction
        // so MainWindow retains z-order and queued ThemeChanged callbacks never touch a closed window.
        _finished = true;
        _result.TrySetResult(null);
        WindowMaterialHelper.ClearTitleBarSafely(this);
        RestoreOwner();
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _finished = true;
        Closed -= OnWindowClosed;
        AppWindow.Closing -= OnAppWindowClosing;
        AppWindow.Changed -= OnAppWindowChanged;
        Root.Loaded -= OnRootLoaded;
        TitleBarArea.SizeChanged -= OnTitleBarChromeSizeChanged;
        TourEntryHost.SizeChanged -= OnTitleBarChromeSizeChanged;
        ThemeService.Active.ThemeChanged -= OnThemeChanged;
        _tourController?.Dispose();
        _tourController = null;
        if (_tourChrome is not null)
        {
            _tourChrome.Root.LayoutUpdated -= TourChromeRoot_LayoutUpdated;
            _tourChrome.Dispose();
            _tourChrome = null;
        }
        _result.TrySetResult(null);
        RestoreOwner();
        try { _textShadowHelper?.Dispose(); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
        _textShadowHelper = null;
        Stage.ReleaseCursor();
        FullImage.Source = RailImage.Source = BannerImage.Source = null;
        WindowMaterialHelper.Detach(this, ref _backdrop);
    }

    private void TourChromeRoot_LayoutUpdated(object? sender, object e) => UpdateTitleBarPassthrough();

    private static void AutomationPropertiesHelper(UIElement element, string name) =>
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(element, name);

    private double ImageAspect => double.IsFinite(_request.ImageAspect) && _request.ImageAspect > 0
        ? Math.Clamp(_request.ImageAspect, .01, 100) : 16d / 9;

    private static Size Valid(Size size, Size fallback) =>
        size.Width >= 1 && size.Height >= 1 && double.IsFinite(size.Width) && double.IsFinite(size.Height) ? size : fallback;

    private Size RailSize => Valid(_request.RailSize, new Size(UiText.IsEnglish ? 221 : 187, 820));
    private Size BannerSize => Valid(_request.BannerSize, new Size(1100, 190));
    private double Aspect(int target) => target == RailIndex ? RailSize.Width / RailSize.Height : BannerSize.Width / BannerSize.Height;

    internal Task<ThemeCropResult?> ShowAsync()
    {
        var owner = App.Current.MainWindow;
        _owner = WindowNative.GetWindowHandle(owner);
        var presenter = OverlappedPresenter.Create();
        presenter.IsMinimizable = false;
        presenter.IsMaximizable = true;
        presenter.IsResizable = true;
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = false;
        WindowMaterialHelper.ApplySharedIcon(this, App.AppIconPath);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarArea);
        // Owned by the main window so it stays above it; the owner is disabled while the cropper is open.
        _ = SetWindowLongPtr(WindowNative.GetWindowHandle(this), -8, _owner);
        WindowMaterialHelper.PositionSecondaryWindow(
            this, owner,
            preferredWidthDip: 1280, preferredHeightDip: 820,
            minWidthDip: 960, minHeightDip: 640);
        // Attach SystemBackdrop only AFTER presenter, titlebar, owner HWND, and placement are finalized.
        _chromeReady = true;
        ApplyWindowMaterial(ThemeService.Active);
        EnableWindow(_owner, false);
        try
        {
            Activate();
        }
        catch
        {
            RestoreOwner();
            throw;
        }
        return _result.Task;
    }

    private void RestoreOwner()
    {
        if (_owner == 0) return;
        EnableWindow(_owner, true);
        _owner = 0;
    }

    private void Finish(ThemeCropResult? result)
    {
        if (_finished) return;
        _finished = true;
        _result.TrySetResult(result);
        // Re-enable before closing so Windows hands activation back to the main window.
        RestoreOwner();
        Close();
    }

    private CropFraming CurrentFraming(int target) =>
        _isAuto[target] ? _auto[target]
        : !_touched[target] ? _original[target]
        : ThemeCropMath.ToFraming(_rects[target], ImageAspect, Aspect(target), _fallback[target].FocusX, _fallback[target].FocusY);

    private ThemeCropResult BuildResult() =>
        new(CurrentFraming(BannerIndex), CurrentFraming(RailIndex), _isAuto[BannerIndex], _isAuto[RailIndex]);

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (_finished || !_chromeReady) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_finished || !_chromeReady) return;
            var themes = ThemeService.Active;
            if (!ApplyWindowMaterial(themes)) return;
            PaintMocks(themes);
        });
    }

    private void OnLiveGlassChanged()
    {
        if (_finished || !_chromeReady) return;
        var themes = ThemeService.Active;
        if (!ApplyWindowMaterial(themes)) return;
        PaintMocks(themes);
    }

    private bool ApplyWindowMaterial(ThemeService themes)
    {
        var signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(themes, this);
        if (_lastThemeSignature == signature)
            return false;

        WindowMaterialHelper.Sync(this, Root, ref _backdrop, OnLiveGlassChanged);
        signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(themes, this);
        _lastThemeSignature = signature;
        var palette = WindowMaterialHelper.ComputeSurfacePalette(signature);
        WindowMaterialHelper.SetBrushColor(_subtleCardBrush, palette.PanelSubtle);
        WindowMaterialHelper.SetBrushColor(_borderHairlineBrush, palette.BorderHairline);
        WindowMaterialHelper.SetBrushColor(_textPrimaryBrush, palette.TextPrimary);
        WindowMaterialHelper.SetBrushColor(_textSecondaryBrush, palette.TextSecondary);
        var helperColor = themes.IsHighContrast
            ? palette.TextPrimary
            : palette.IsTranslucent
                ? (palette.IsLight ? new ArgbColor(250, 28, 38, 52) : new ArgbColor(246, 235, 241, 250))
                : palette.TextSecondary;
        WindowMaterialHelper.SetBrushColor(_helperTextBrush, helperColor);

        var chromeRim = themes.IsHighContrast
            ? _borderHairlineBrush
            : WindowMaterialHelper.UpdateGlassRimBrush(ref _glassRimBrush, palette.IsTranslucent, palette.IsLight, _borderHairlineBrush);
        TitleBarScrim.Background = WindowMaterialHelper.UpdateAdaptiveTextScrimBrush(ref _topScrimBrush, palette);
        FooterScrim.Background = WindowMaterialHelper.UpdateAdaptiveTextScrimBrush(ref _bottomScrimBrush, palette, bottomToTop: true);

        TargetSwitchCard.Background = _subtleCardBrush;
        TargetSwitchCard.BorderBrush = chromeRim;
        AutoChip.Background = _subtleCardBrush;
        AutoChip.BorderBrush = chromeRim;
        Stage.BorderBrush = chromeRim;
        TitleText.Foreground = _textPrimaryBrush;
        SourceText.Foreground = _helperTextBrush;
        HintText.Foreground = _helperTextBrush;
        RailCaption.Foreground = _helperTextBrush;
        PreviewTitle.Foreground = _textPrimaryBrush;
        PreviewHint.Foreground = _helperTextBrush;
        AutoChipText.Foreground = _textPrimaryBrush;
        StageCaption.Foreground = _helperTextBrush;
        Readout.Foreground = _textPrimaryBrush;

        SyncTargetSegmentVisuals();
        var scrimPeak = ResolveCoverBadgeColor();
        BannerScrimStop0.Color = scrimPeak;
        BannerScrimStop1.Color = Windows.UI.Color.FromArgb((byte)Math.Round(scrimPeak.A * 0.27), scrimPeak.R, scrimPeak.G, scrimPeak.B);
        BannerScrimStop2.Color = Windows.UI.Color.FromArgb(0, scrimPeak.R, scrimPeak.G, scrimPeak.B);

        var readability = WindowMaterialHelper.ComputeSecondaryReadability(themes, palette);
        WindowMaterialHelper.ApplyReadabilityTextShadows(
            ref _textShadowHelper,
            Root,
            "CropperTextShadowHost",
            readability,
            [TitleText, SourceText, HintText, RailCaption, PreviewTitle, PreviewHint, StageCaption, Readout]);
        if (Root.Children.OfType<Canvas>().FirstOrDefault(c => c.Name == "CropperTextShadowHost") is { } shadowHost)
            Grid.SetRowSpan(shadowHost, 4);

        WindowMaterialHelper.ApplyTitleBarColors(this, WindowMaterialHelper.ToWinUiColor(palette.TextPrimary));
        _tourChrome?.UpdateTheme(WindowMaterialHelper.ToWinUiColor(palette.TextPrimary), ThemeService.Brush("PrimaryBrush"));
        return true;
    }

    private static Windows.UI.Color ResolveCoverBadgeColor()
    {
        if (Application.Current?.Resources.TryGetValue("CoverBadgeBackground", out var res) == true)
        {
            if (res is SolidColorBrush brush) return brush.Color;
            if (res is Windows.UI.Color color) return color;
        }
        return Windows.UI.Color.FromArgb(0xB3, 0x0A, 0x0F, 0x18);
    }

    private void StartCropperTour()
    {
        if (_finished || _tourController is null) return;
        IReadOnlyList<InteractiveTourStep> steps =
        [
            new(
                Id: "target",
                Title: UiText.Get("切换裁剪区域"),
                Body: UiText.Get("在侧栏背景与顶栏横幅之间切换，分别调整两处取景。"),
                ResolveTarget: () => TargetSwitchCard,
                PreferredPlacement: TourPlacementSide.Bottom,
                BaseCornerRadius: 11),
            new(
                Id: "stage",
                Title: UiText.Get("拖拽与滚轮缩放取景"),
                Body: UiText.Get("拖动框内平移，拖动四角或滚动滚轮缩放，框外拖拽可重绘选区。"),
                ResolveTarget: () => Stage,
                PreferredPlacement: TourPlacementSide.Left,
                BaseCornerRadius: 14),
            new(
                Id: "apply",
                Title: UiText.Get("确认保存当前取景"),
                Body: UiText.Get("预览满意后点击应用，将当前取景保存到主题外观。"),
                ResolveTarget: () => ApplyButton,
                PreferredPlacement: TourPlacementSide.Top,
                BaseCornerRadius: 8)
        ];
        _tourController.Start(steps);
    }

    private void UpdateTitleBarPassthrough()
    {
        if (_finished || !_chromeReady || Root.XamlRoot is null || _tourChrome is null)
            return;
        try
        {
            var rects = TourChromeHelper.ComputePassthroughRects(
                Root,
                Root.XamlRoot.RasterizationScale,
                _tourChrome.Root);
            if (RectArraysEqual(rects, _lastPassthroughRects))
                return;
            _lastPassthroughRects = rects;
            var nonClient = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            nonClient.SetRegionRects(NonClientRegionKind.Passthrough, rects);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            // Ignore transient titlebar updates during close/teardown
        }
    }

    private static bool RectArraysEqual(RectInt32[] a, RectInt32[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i].X != b[i].X || a[i].Y != b[i].Y || a[i].Width != b[i].Width || a[i].Height != b[i].Height)
                return false;
        }
        return true;
    }

    private void PaintMocks(ThemeService themes)
    {
        var rail = RailSize;
        var banner = BannerSize;
        var sig = WindowMaterialHelper.CaptureSecondaryThemeSignature(themes, this);
        var palette = WindowMaterialHelper.ComputeSurfacePalette(sig);
        var side = ThemeService.Brush("SideBrush").Color;
        byte paneAlpha = themes.IsHighContrast || !palette.IsTranslucent ? (byte)255 : palette.Panel.A;
        WindowMaterialHelper.SetBrushColor(_mockPaneBrush, Color.FromArgb(paneAlpha, side.R, side.G, side.B));
        RailMock.Width = rail.Width;
        RailMock.Height = rail.Height;
        RailMock.Background = _mockPaneBrush;
        RailMock.Clip = new RectangleGeometry { Rect = new Rect(0, 0, rail.Width, rail.Height) };
        BannerMock.Width = banner.Width;
        BannerMock.Height = banner.Height;
        BannerMock.Background = _mockPaneBrush;
        BannerMock.Clip = new RectangleGeometry { Rect = new Rect(0, 0, banner.Width, banner.Height) };

        bool light = themes.Mode == ElementTheme.Light;
        var tint = themes.CanvasColor;
        RailImage.Opacity = RailBackdrop.ArtOpacity(themes.Translucent);
        var scrim = new LinearGradientBrush { StartPoint = new Point(.5, 0), EndPoint = new Point(.5, 1) };
        foreach (var (offset, alpha) in RailBackdrop.ScrimProfile(light, RailBackdrop.ArtworkLuma(_request.ArtworkTint), themes.Translucent))
            scrim.GradientStops.Add(new GradientStop
            {
                Offset = offset,
                Color = Color.FromArgb((byte)Math.Round(alpha * 255), tint.R, tint.G, tint.B)
            });
        RailScrim.Background = scrim;
    }

    private void SelectTarget(int target)
    {
        _target = target;
        RailTarget.IsChecked = target == RailIndex;
        BannerTarget.IsChecked = target == BannerIndex;
        SyncTargetSegmentVisuals();
        var active = ThemeService.Brush("PrimaryBrush");
        var idle = ThemeService.Brush("BorderBrush");
        RailFrame.BorderBrush = target == RailIndex ? active : idle;
        BannerFrame.BorderBrush = target == BannerIndex ? active : idle;
        PreviewTitle.Text = UiText.Get("实时预览") + " · " + (target == RailIndex ? RailTargetText.Text : BannerTargetText.Text);
        RenderCrop();
    }

    private void SyncTargetSegmentVisuals()
    {
        var selection = ThemeService.Brush("SelectionBrush");
        var primary = ThemeService.Brush("PrimaryBrush");
        bool rail = _target == RailIndex;
        RailTarget.Background = rail ? selection : _transparentBrush;
        RailTarget.BorderBrush = rail ? primary : _transparentBrush;
        RailTarget.Foreground = rail ? _textPrimaryBrush : _helperTextBrush;
        RailTarget.FontWeight = rail ? FontWeights.SemiBold : FontWeights.Normal;
        BannerTarget.Background = !rail ? selection : _transparentBrush;
        BannerTarget.BorderBrush = !rail ? primary : _transparentBrush;
        BannerTarget.Foreground = !rail ? _textPrimaryBrush : _helperTextBrush;
        BannerTarget.FontWeight = !rail ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private void LayoutStage()
    {
        double w = Stage.ActualWidth, h = Stage.ActualHeight;
        if (w < 4 || h < 4) return;
        double pad = Math.Clamp(Math.Min(w, h) * .05, 16, 36);
        double iw = Math.Max(1, Math.Min(w - 2 * pad, (h - 2 * pad) * ImageAspect));
        double ih = iw / ImageAspect;
        _image = new Rect((w - iw) / 2, (h - ih) / 2, iw, ih);
        Surface.Width = w;
        Surface.Height = h;
        FullImage.Width = iw;
        FullImage.Height = ih;
        Canvas.SetLeft(FullImage, _image.X);
        Canvas.SetTop(FullImage, _image.Y);
        DimOuter.Rect = _image;
        RenderCrop();
    }

    private Rect ToStage(CropRect r) => new(_image.X + r.X * _image.Width, _image.Y + r.Y * _image.Height,
        r.Width * _image.Width, r.Height * _image.Height);

    private Point ToNorm(Point p) => _image.Width < 1 || _image.Height < 1 ? new Point(.5, .5)
        : new Point((p.X - _image.X) / _image.Width, (p.Y - _image.Y) / _image.Height);

    private void RenderCrop(bool updateBothMocks = true)
    {
        var r = _rects[_target];
        if (_image.Width >= 1)
        {
            var box = ToStage(r);
            Canvas.SetLeft(CropBox, box.X);
            Canvas.SetTop(CropBox, box.Y);
            CropBox.Width = box.Width;
            CropBox.Height = box.Height;
            DimInner.Rect = box;
            SizeBadgeText.Text = _request.SourceWidth > 0 && _request.SourceHeight > 0
                ? $"{Math.Round(r.Width * _request.SourceWidth):0} × {Math.Round(r.Height * _request.SourceHeight):0}"
                : $"{r.Width * 100:0}% × {r.Height * 100:0}%";
            SizeBadge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var badge = SizeBadge.DesiredSize;
            double x = Math.Clamp(box.X + (box.Width - badge.Width) / 2, 4, Math.Max(4, Surface.Width - badge.Width - 4));
            double y = box.Bottom + 8 + badge.Height <= Surface.Height - 4 ? box.Bottom + 8 : Math.Max(4, box.Bottom - badge.Height - 8);
            Canvas.SetLeft(SizeBadge, x);
            Canvas.SetTop(SizeBadge, y);
        }
        var framing = CurrentFraming(_target);
        Readout.Text = UiText.Format($"缩放 {framing.Zoom}% · 水平 {framing.FocusX}% · 垂直 {framing.FocusY}%");
        AutoChipText.Text = _isAuto[_target] ? UiText.Get("自动取景") : UiText.Get("手动取景");
        AutoChipGlyph.Glyph = _isAuto[_target] ? "\uE945" : "\uE7A8";
        ResetButton.IsEnabled = !_isAuto[_target];
        if (updateBothMocks || _target == RailIndex) Place(RailImage, _rects[RailIndex], RailSize);
        if (updateBothMocks || _target == BannerIndex) Place(BannerImage, _rects[BannerIndex], BannerSize);
    }

    // The mock surface shows exactly the crop: the full image scaled so the crop fills the surface.
    private static void Place(Image image, CropRect crop, Size surface)
    {
        double width = surface.Width / Math.Max(crop.Width, 1e-4), height = surface.Height / Math.Max(crop.Height, 1e-4);
        image.Width = width;
        image.Height = height;
        Canvas.SetLeft(image, -crop.X * width);
        Canvas.SetTop(image, -crop.Y * height);
    }

    private void Apply(CropRect next)
    {
        _rects[_target] = next;
        _touched[_target] = true;
        _isAuto[_target] = false;
        RenderCrop(updateBothMocks: false);
    }

    private void ResetTarget()
    {
        _rects[_target] = _autoRects[_target];
        _touched[_target] = true;
        _isAuto[_target] = true;
        _fallback[_target] = _auto[_target];
        RenderCrop(updateBothMocks: false);
        Stage.Focus(FocusState.Programmatic);
    }

    private (Gesture Gesture, Corner Corner) HitTest(Point p)
    {
        if (_image.Width < 1) return (Gesture.None, Corner.TopLeft);
        var box = ToStage(_rects[_target]);
        double best = double.MaxValue;
        Corner hit = Corner.TopLeft;
        CheckCorner(Corner.TopLeft, box.Left, box.Top, p, ref best, ref hit);
        CheckCorner(Corner.TopRight, box.Right, box.Top, p, ref best, ref hit);
        CheckCorner(Corner.BottomLeft, box.Left, box.Bottom, p, ref best, ref hit);
        CheckCorner(Corner.BottomRight, box.Right, box.Bottom, p, ref best, ref hit);
        if (best < double.MaxValue) return (Gesture.Resize, hit);
        return box.Contains(p) ? (Gesture.Move, Corner.TopLeft) : (Gesture.Draw, Corner.TopLeft);
    }

    private static void CheckCorner(Corner corner, double x, double y, Point p, ref double best, ref Corner hit)
    {
        double dx = Math.Abs(p.X - x), dy = Math.Abs(p.Y - y);
        if (dx > GripRadius || dy > GripRadius || dx + dy >= best) return;
        best = dx + dy;
        hit = corner;
    }

    private static InputSystemCursorShape CursorFor(Gesture gesture, Corner corner) => gesture switch
    {
        Gesture.Move => InputSystemCursorShape.SizeAll,
        Gesture.Resize => corner is Corner.TopLeft or Corner.BottomRight
            ? InputSystemCursorShape.SizeNorthwestSoutheast : InputSystemCursorShape.SizeNortheastSouthwest,
        Gesture.Draw => InputSystemCursorShape.Cross,
        _ => InputSystemCursorShape.Arrow
    };

    private static ((double X, double Y) Anchor, (double X, double Y) Grab) Corners(CropRect r, Corner corner) => corner switch
    {
        Corner.TopLeft => ((r.Right, r.Bottom), (r.X, r.Y)),
        Corner.TopRight => ((r.X, r.Bottom), (r.Right, r.Y)),
        Corner.BottomLeft => ((r.Right, r.Y), (r.X, r.Bottom)),
        _ => ((r.X, r.Y), (r.Right, r.Bottom))
    };

    private void Stage_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(Surface);
        if (_pointer.HasValue || !point.Properties.IsLeftButtonPressed || _image.Width < 1) return;
        Stage.Focus(FocusState.Pointer);
        if (!Stage.CapturePointer(e.Pointer)) return;
        _pointer = e.Pointer.PointerId;
        _pressPoint = point.Position;
        _startNorm = ToNorm(point.Position);
        _startRect = _rects[_target];
        var (gesture, corner) = HitTest(point.Position);
        _gesture = gesture;
        if (gesture == Gesture.Resize) (_anchor, _grab) = Corners(_startRect, corner);
        else if (gesture == Gesture.Draw)
        {
            _anchor = (Math.Clamp(_startNorm.X, 0, 1), Math.Clamp(_startNorm.Y, 0, 1));
            _drawArmed = false;
        }
        if (gesture is Gesture.Move or Gesture.Resize) Thirds.Opacity = 1;
        Stage.UseCursor(CursorFor(gesture, corner));
        e.Handled = true;
    }

    private void Stage_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(Surface).Position;
        if (_pointer != e.Pointer.PointerId)
        {
            if (!_pointer.HasValue)
            {
                var (hover, corner) = HitTest(p);
                Stage.UseCursor(CursorFor(hover, corner));
            }
            return;
        }
        var n = ToNorm(p);
        double dx = n.X - _startNorm.X, dy = n.Y - _startNorm.Y;
        double aspect = Aspect(_target);
        switch (_gesture)
        {
            case Gesture.Move:
                Apply(ThemeCropMath.Move(_startRect, dx, dy));
                break;
            case Gesture.Resize:
                Apply(ThemeCropMath.Span(_anchor.X, _anchor.Y, _grab.X + dx, _grab.Y + dy, ImageAspect, aspect));
                break;
            case Gesture.Draw:
                if (!_drawArmed)
                {
                    if (Math.Abs(p.X - _pressPoint.X) + Math.Abs(p.Y - _pressPoint.Y) < DrawThreshold) return;
                    _drawArmed = true;
                    Thirds.Opacity = 1;
                }
                Apply(ThemeCropMath.Span(_anchor.X, _anchor.Y, n.X, n.Y, ImageAspect, aspect));
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void Stage_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_pointer != e.Pointer.PointerId) return;
        // A plain click outside the box re-centres the current box on that spot.
        if (_gesture == Gesture.Draw && !_drawArmed)
        {
            var r = _rects[_target];
            Apply(ThemeCropMath.Move(r, _anchor.X - r.CenterX, _anchor.Y - r.CenterY));
        }
        Stage.ReleasePointerCapture(e.Pointer);
        EndGesture();
        e.Handled = true;
    }

    private void EndGesture()
    {
        _pointer = null;
        _gesture = Gesture.None;
        _drawArmed = false;
        Thirds.Opacity = 0;
    }

    private void Stage_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(Surface);
        int delta = point.Properties.MouseWheelDelta;
        if (delta == 0 || _image.Width < 1) return;
        var r = _rects[_target];
        var n = ToNorm(point.Position);
        Apply(ThemeCropMath.ScaleAround(r, Math.Pow(1.1, -delta / 120d),
            Math.Clamp(n.X, r.X, r.Right), Math.Clamp(n.Y, r.Y, r.Bottom), ImageAspect, Aspect(_target)));
        e.Handled = true;
    }

    private void Stage_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        double step = shift ? .05 : .01;
        var r = _rects[_target];
        double aspect = Aspect(_target);
        switch (e.Key)
        {
            case VirtualKey.Left: Apply(ThemeCropMath.Move(r, -step, 0)); break;
            case VirtualKey.Right: Apply(ThemeCropMath.Move(r, step, 0)); break;
            case VirtualKey.Up: Apply(ThemeCropMath.Move(r, 0, -step)); break;
            case VirtualKey.Down: Apply(ThemeCropMath.Move(r, 0, step)); break;
            case VirtualKey.Add or (VirtualKey)187:
                Apply(ThemeCropMath.ScaleAround(r, shift ? .85 : .95, r.CenterX, r.CenterY, ImageAspect, aspect)); break;
            case VirtualKey.Subtract or (VirtualKey)189:
                Apply(ThemeCropMath.ScaleAround(r, shift ? 1.18 : 1.05, r.CenterX, r.CenterY, ImageAspect, aspect)); break;
            case VirtualKey.Enter: Finish(BuildResult()); break;
            default: return;
        }
        e.Handled = true;
    }
}
