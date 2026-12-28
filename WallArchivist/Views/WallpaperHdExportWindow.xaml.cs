using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using WallArchivist.Classification;
using WallArchivist.Controls;
using WallArchivist.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using WinRT.Interop;

namespace WallArchivist.Views;

internal sealed partial class WallpaperHdExportWindow : Window
{
    private const int PreviewMaxEdge = 1600;
    private const int FilmstripStartDelayMs = 280;

    private WallpaperInfo _wallpaper;
    private string? _wallpaperEnginePath;
    private WallpaperExportSource? _source;
    private readonly object _ctsGate = new();
    private bool _windowCtsDisposed;
    private readonly CancellationTokenSource _windowCts = new();
    private CancellationTokenSource? _sessionCts;
    private readonly List<Image> _filmstripImages = [];
    private readonly List<Border> _filmstripBorders = [];
    private readonly List<double> _filmstripTimes = [];

    private CancellationTokenSource? _captureCts;
    private CancellationTokenSource? _filmstripCts;
    private WebView2? _activeWebView;
    private bool _webViewInitializing;
    private InMemoryRandomAccessStream? _lastClipboardStream;
    private bool _isCopyingClipboard;
    private InteractiveTourController? _tourController;
    private TourEntryChrome? _tourChrome;

    private ExportResolutionPreset _preset = ExportResolutionPreset.Original;
    private ExportImageFormat _format = ExportImageFormat.Png;
    private double _videoTimestampSeconds;
    private double _videoDurationSeconds;
    private double _introDelaySeconds = 3.0;
    private int _nativeWidth;
    private int _nativeHeight;
    private bool _isUnpackTab;
    private bool _isClosed;
    private bool _isHidden;
    private bool _allowRealClose;
    private bool _isBusy;
    private int _sessionEpoch;
    private int _tabWheelAccum;

    internal bool IsHidden => _isHidden;
    internal bool IsClosed => _isClosed;

    private readonly WallpaperHdExportPreferencesStore _exportPrefsStore = new();
    private WallpaperHdExportPreferences _exportPrefs = new();
    private bool _hasSavedExportPrefs;
    private BgraFrame? _previewBgra;
    private byte[]? _previewPngBytes;
    private string? _lastOutputFolder;

    // Shared backdrop/surface brushes & Studio V2 controls updated in-place on ThemeChanged
    private readonly SolidColorBrush _transparentBrush = new(Colors.Transparent);
    private readonly GlassControlBrushes _glassBrushes = new();
    private SystemBackdrop? _backdrop;
    private SecondaryThemeSignature? _lastThemeSignature;
    private SecondaryGlassSurfacePalette _currentPalette;
    private TextShadowHelper? _textShadowHelper;
    private LinearGradientBrush? _glassRimBrush;
    private LinearGradientBrush? _topScrimBrush;
    private LinearGradientBrush? _bottomScrimBrush;
    private SolidColorBrush? _cardBrush;
    private SolidColorBrush? _cardBorderBrush;
    private SolidColorBrush? _subtleBrush;
    private readonly SolidColorBrush _pkgAvailDarkBrush = new(Color.FromArgb(0xFF, 0xE2, 0xE8, 0xF0));
    private readonly SolidColorBrush _previewEmptyHintDarkBrush = new(Color.FromArgb(0xFF, 0xA9, 0xDE, 0xFF));
    private readonly SolidColorBrush _filmstripOverlayBgBrush = new(Color.FromArgb(140, 0, 0, 0));
    private readonly SolidColorBrush _filmstripTextFgBrush = new(Colors.White);
    private readonly SolidColorBrush _filmstripSlotBgBrush = new(Color.FromArgb(30, 0, 0, 0));
    private bool? _isUnpackToolbarTwoRows;
    private bool? _isExportActionBarCompact;
    private bool _canCaptureEmptyPreview;

    // Reusable Studio V2 graphical controls
    private NumericScrubPill _customWidthPill = null!;
    private NumericScrubPill _customHeightPill = null!;
    private SegmentedIconStrip _formatStrip = null!;
    private StudioScrubberBar _videoTimestampScrubber = null!;
    private NumericScrubPill _delaySecondsPill = null!;
    private SegmentedIconStrip _delayPresetStrip = null!;
    private SegmentedIconStrip _unpackFilterStrip = null!;

    public WallpaperHdExportWindow(WallpaperInfo wallpaper, string? wallpaperEnginePath = null)
    {
        _wallpaper = wallpaper;
        _wallpaperEnginePath = wallpaperEnginePath;
        _sessionCts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        InspectSourceForCurrentWallpaper();

        InitializeComponent();
        Typography.SetNumeralAlignment(Root, FontNumeralAlignment.Tabular);
        BuildReusableControls();
        ConfigureWindowChrome();
        InitializeSpotlightTour();
        ApplyLocalizedText();
        ApplyWindowMaterialAndTheme();
        InitializeControlsFromSource();

        ThemeService.Active.ThemeChanged += OnThemeChanged;
        Root.Loaded += Root_Loaded;
        Root.SizeChanged += Root_SizeChanged;
        Root.PreviewKeyDown += Root_PreviewKeyDown;
        TabSegmentTrack.PointerWheelChanged += TabSegmentTrack_PointerWheelChanged;
        AppWindow.Closing += OnAppWindowClosing;
        Closed += Window_Closed;

        _ = InitializePreviewAsync();
    }

    private void BuildReusableControls()
    {
        // 1. Custom dimensions: 2-column NumericScrubPill pair
        CustomDimensionsHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        CustomDimensionsHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _customWidthPill = new NumericScrubPill(
            UiText.Get("宽"),
            WallpaperHdExporter.MinCustomDimension,
            WallpaperHdExporter.MaxCustomDimension,
            step: 16,
            reset: 2560,
            format: v => $"{Math.Round(v):0} px",
            _glassBrushes);
        _customWidthPill.Edited += (_, _) => OnCustomDimensionPillEdited();
        Grid.SetColumn(_customWidthPill, 0);
        CustomDimensionsHost.Children.Add(_customWidthPill);

        _customHeightPill = new NumericScrubPill(
            UiText.Get("高"),
            WallpaperHdExporter.MinCustomDimension,
            WallpaperHdExporter.MaxCustomDimension,
            step: 16,
            reset: 1440,
            format: v => $"{Math.Round(v):0} px",
            _glassBrushes);
        _customHeightPill.Edited += (_, _) => OnCustomDimensionPillEdited();
        Grid.SetColumn(_customHeightPill, 1);
        CustomDimensionsHost.Children.Add(_customHeightPill);

        // 2. Output format: 3-option SegmentedIconStrip
        _formatStrip = new SegmentedIconStrip(
            [
                new SegmentedOption(UiText.Get("PNG 无损")),
                new SegmentedOption("JPG 95%"),
                new SegmentedOption("WebP")
            ],
            initialIndex: 0,
            _glassBrushes,
            UiText.Get("输出格式"));
        _formatStrip.SelectionChanged += idx =>
        {
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            _format = idx switch
            {
                1 => ExportImageFormat.Jpeg,
                2 => ExportImageFormat.Webp,
                _ => ExportImageFormat.Png
            };
        };
        FormatStripHost.Children.Add(_formatStrip);

        // 3. Video timestamp: StudioScrubberBar (replaces Slider + TextBox)
        _videoTimestampScrubber = new StudioScrubberBar(
            UiText.Get("截取时间"),
            min: 0,
            max: 60,
            step: 0.1,
            reset: 0,
            format: v => $"{v:0.0}s",
            ramp: StudioRamp.Fill,
            brushes: _glassBrushes);
        _videoTimestampScrubber.Edited += (val, isCommit) =>
        {
            double max = _videoDurationSeconds > 0 ? _videoDurationSeconds : 86400;
            _videoTimestampSeconds = Math.Clamp(val, 0, max);
            UpdateFilmstripHighlight();
            if (isCommit)
                _ = CapturePreviewAsync();
        };
        VideoTimestampScrubberHost.Children.Add(_videoTimestampScrubber);

        // 4. Intro delay: NumericScrubPill + 4-option SegmentedIconStrip
        _delaySecondsPill = new NumericScrubPill(
            UiText.Get("延迟"),
            min: 0,
            max: WallpaperHdExporter.MaxIntroDelaySeconds,
            step: 0.5,
            reset: 3.0,
            format: v => $"{v:0.#}s",
            _glassBrushes);
        _delaySecondsPill.Edited += (val, _) =>
        {
            _introDelaySeconds = Math.Clamp(val, 0, WallpaperHdExporter.MaxIntroDelaySeconds);
            SyncDelayPresetStripFromValue();
        };
        DelayPillHost.Children.Add(_delaySecondsPill);

        _delayPresetStrip = new SegmentedIconStrip(
            [
                new SegmentedOption("0s"),
                new SegmentedOption("3s"),
                new SegmentedOption("5s"),
                new SegmentedOption(UiText.Get("自定义"))
            ],
            initialIndex: 1,
            _glassBrushes,
            UiText.Get("延迟秒数"));
        _delayPresetStrip.SelectionChanged += idx =>
        {
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            _introDelaySeconds = idx switch
            {
                0 => 0.0,
                1 => 3.0,
                2 => 5.0,
                _ => IsStandardDelayPreset(_introDelaySeconds) ? 10.0 : _introDelaySeconds
            };
            _delaySecondsPill.Value = _introDelaySeconds;
        };
        DelayStripHost.Children.Add(_delayPresetStrip);

        // 5. Unpack asset filter: 4-option SegmentedIconStrip
        _unpackFilterStrip = new SegmentedIconStrip(
            [
                new SegmentedOption(UiText.Get("全部")),
                new SegmentedOption(UiText.Get("贴图与图片"), ToolTip: UiText.Get("筛选贴图与图片资源（TEX、PNG、JPG、WebP 等）")),
                new SegmentedOption(UiText.Get("音频")),
                new SegmentedOption(UiText.Get("内嵌视频"), ToolTip: UiText.Get("筛选资源包内嵌视频文件"))
            ],
            initialIndex: 0,
            _glassBrushes,
            UiText.Get("素材筛选"));
        _unpackFilterStrip.SelectionChanged += idx =>
        {
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            _unpackFilter = idx switch
            {
                1 => "Visual",
                2 => "Audio",
                3 => "Video",
                _ => "All"
            };
            ApplyUnpackFilter();
        };
        UnpackFilterStripHost.Children.Add(_unpackFilterStrip);
    }

    private static bool IsStandardDelayPreset(double seconds) =>
        Math.Abs(seconds - 0.0) < 0.05
        || Math.Abs(seconds - 3.0) < 0.05
        || Math.Abs(seconds - 5.0) < 0.05;

    private void SyncDelayPresetStripFromValue()
    {
        int idx = Math.Abs(_introDelaySeconds - 0.0) < 0.05 ? 0
            : Math.Abs(_introDelaySeconds - 3.0) < 0.05 ? 1
            : Math.Abs(_introDelaySeconds - 5.0) < 0.05 ? 2
            : 3;
        _delayPresetStrip.SelectedIndex = idx;
    }

    private void OnCustomDimensionPillEdited()
    {
        _preset = ExportResolutionPreset.Custom;
        UpdateToggleStyles();
        UpdateOutputSizeReadout();
    }

    private void InspectSourceForCurrentWallpaper()
    {
        _nativeWidth = 0;
        _nativeHeight = 0;
        _videoTimestampSeconds = 0;
        _videoDurationSeconds = 0;
        try
        {
            _source = WallpaperHdExporter.InspectWallpaperSource(_wallpaper);
            _nativeWidth = _source.NativeWidth ?? 0;
            _nativeHeight = _source.NativeHeight ?? 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _source = null;
        }
    }

    internal void RebindWallpaper(WallpaperInfo wallpaper, string? wallpaperEnginePath = null)
    {
        if (_isClosed) return;
        bool wasHidden = _isHidden;

        ResetSessionResources(forHide: false);
        _wallpaper = wallpaper;
        _wallpaperEnginePath = wallpaperEnginePath;
        InspectSourceForCurrentWallpaper();

        CancellationTokenSource? oldSession;
        lock (_ctsGate)
        {
            _isHidden = false;
            _sessionEpoch++;
            oldSession = _sessionCts;
            _sessionCts = !_windowCtsDisposed
                ? CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token)
                : null;
        }
        DisposeCtsSafely(oldSession);

        if (wasHidden)
            MemoryTrimHelper.RegisterWindowOpened();

        HeaderWallpaperTitle.Text = _wallpaper.Title;
        ExportStatusText.Text = string.Empty;
        ApplyWindowMaterialAndTheme();
        InitializeControlsFromSource();

        if (wasHidden)
            AppWindow.Show();
        WindowMaterialHelper.BringToFront(this);

        _ = InitializePreviewAsync();
    }

    private void HideForReuse()
    {
        if (_isClosed || _isHidden) return;

        CancellationTokenSource? oldSession;
        lock (_ctsGate)
        {
            if (_isClosed || _isHidden) return;
            _isHidden = true;
            _sessionEpoch++;
            oldSession = _sessionCts;
            _sessionCts = null;
        }

        PersistExportPreferences();
        ResetSessionResources(forHide: true);
        _textShadowHelper?.Clear();
        _videoTimestampScrubber.Cancel();
        _customWidthPill.Cancel();
        _customHeightPill.Cancel();
        _delaySecondsPill.Cancel();
        _tabWheelAccum = 0;
        DisposeCtsSafely(oldSession);

        WindowMaterialHelper.SuspendForHide(this);
        _lastThemeSignature = null;
        try { AppWindow.Hide(); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
        MemoryTrimHelper.RegisterWindowClosed(compactLoh: true);
    }

    private void ResetSessionResources(bool forHide)
    {
        CancelCapture();
        CancelFilmstrip();
        CancelThumbnailLoads();
        DisposeActiveWebView(force: true);

        try { _lastClipboardStream?.Dispose(); } catch { }
        _lastClipboardStream = null;
        _isCopyingClipboard = false;

        SetBusy(false);
        PreviewImage.Source = null;
        _previewBgra = null;
        _previewPngBytes = null;
        foreach (var border in _filmstripBorders)
            border.Tapped -= FilmstripBorder_Tapped;
        foreach (var img in _filmstripImages) img.Source = null;
        _filmstripImages.Clear();
        _filmstripBorders.Clear();
        _filmstripTimes.Clear();
        FilmstripPanel.Children.Clear();
        ClearUnpackResourcesForHide();
        if (forHide)
            ExportStatusText.Text = string.Empty;
    }

    internal void ForceClose()
    {
        _allowRealClose = true;
        if (_isClosed) return;
        try { Close(); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
    }

    private void InitializeSpotlightTour()
    {
        string profileDir = LocalDataPaths.ProfileDirectory;
        _tourController = new InteractiveTourController(
            Root,
            tourId: "hd-export",
            profileDirectory: profileDir,
            options: new InteractiveTourOptions(CaptionTopClearance: 44.0));

        _tourChrome = TourChromeHelper.CreateEntry(
            tourId: "hd-export",
            profileDirectory: profileDir,
            startTourAction: StartHdExportTour,
            interactionDismissScope: Root,
            compact: false);

        TourChromeHost.Child = _tourChrome.Root;
    }

    private void Root_Loaded(object sender, RoutedEventArgs e)
    {
        if (_isClosed || _isHidden) return;
        if (!ThemeService.Active.IsHighContrast)
            (_isUnpackTab ? UnpackTabButton : ExportTabButton).Focus(FocusState.Pointer);
        UpdateTourChromeRightMargin();
        _tourChrome?.UpdateCompactMode(Root.ActualWidth < 860);
        _tourChrome?.ScheduleFirstVisitHintIfUnseen();
        RefreshReadabilityTextShadows();
    }

    private void Root_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isClosed || _isHidden) return;
        UpdateTourChromeRightMargin();
        _tourChrome?.UpdateCompactMode(e.NewSize.Width < 860);
    }

    private void TabSegmentTrack_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_isClosed || _isHidden || _tourController?.IsActive == true) return;
        int delta = e.GetCurrentPoint(TabSegmentTrack).Properties.MouseWheelDelta;
        int current = _isUnpackTab ? 1 : 0;
        int next = StudioWorkspaceSelector.StepTabByWheel(ref _tabWheelAccum, delta, current, 2);
        if (next != current)
        {
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            SwitchTab(toUnpack: next == 1);
        }
        e.Handled = true;
    }

    private void Root_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_isClosed || _isHidden) return;
        if (_tourController?.IsActive == true) return;
        if (e.Key == Windows.System.VirtualKey.F1)
        {
            e.Handled = true;
            _ = ShortcutHelpDialog.ShowAsync(Root.XamlRoot, "高清导出与素材解包",
            [
                ("Ctrl + Tab", "循环切换标签页"),
                ("Enter", "在时间戳框内立即跳转到指定帧"),
                ("Esc", "取消正在进行的捕获，或关闭窗口"),
                ("F1", "打开本快捷键一览")
            ]);
            return;
        }
        bool ctrl = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & CoreVirtualKeyStates.Down) != 0;
        bool alt = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu) & CoreVirtualKeyStates.Down) != 0;
        if (alt && !ctrl && (e.Key is VirtualKey.Number1 or VirtualKey.NumberPad1 or VirtualKey.Number2 or VirtualKey.NumberPad2))
        {
            if (Root.XamlRoot is { } xr && VisualTreeHelper.GetOpenPopupsForXamlRoot(xr).Count > 0) return;
            bool targetUnpack = e.Key is VirtualKey.Number2 or VirtualKey.NumberPad2;
            e.Handled = true;
            if (_isUnpackTab != targetUnpack)
            {
                UiSoundService.Shared.Play(UiSoundCue.Tap);
                SwitchTab(toUnpack: targetUnpack);
            }
            return;
        }
        if (ctrl && !alt && e.Key == VirtualKey.Tab)
        {
            if (Root.XamlRoot is { } xr && VisualTreeHelper.GetOpenPopupsForXamlRoot(xr).Count > 0) return;
            e.Handled = true;
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            SwitchTab(toUnpack: !_isUnpackTab);
            return;
        }
        if (e.Key != Windows.System.VirtualKey.Escape) return;
        if (Root.XamlRoot is { } xamlRoot)
        {
            if (VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot).Count > 0) return;
            if (FocusManager.GetFocusedElement(xamlRoot) is TextBox or PasswordBox or RichEditBox) return;
        }

        e.Handled = true;
        if (_isBusy)
        {
            UiSoundService.Shared.Play(UiSoundCue.SoftBack);
            CancelCapture();
            DisposeActiveWebView();
        }
        else
        {
            HideForReuse();
        }
    }

    private void UpdateTourChromeRightMargin()
    {
        try
        {
            double scale = Root.XamlRoot?.RasterizationScale ?? 1.0;
            if (scale <= 0) scale = 1.0;
            int insetPx = AppWindow.TitleBar.RightInset;
            double rightDip = insetPx > 0 ? Math.Ceiling(insetPx / scale) + 8.0 : 148.0;
            TourChromeHost.Margin = new Thickness(0, 0, Math.Max(rightDip, 140.0), 0);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            TourChromeHost.Margin = new Thickness(0, 0, 148.0, 0);
        }
    }

    private void StartHdExportTour()
    {
        if (_isClosed || _tourController is null) return;
        bool unpackMode = _isUnpackTab;
        var steps = new List<InteractiveTourStep>
        {
            new(
                Id: "mode-tabs",
                Title: UiText.Get("切换导出与解包"),
                Body: UiText.Get("在「导出图像」与「素材解包」间切换，按需截帧或提取原素材。"),
                ResolveTarget: () => TabSegmentTrack,
                PreferredPlacement: TourPlacementSide.Bottom,
                SpotlightPadding: TourSpotlightMath.DenseToolbarSpotlightPadding),
            unpackMode
                ? new(
                    Id: "unpack-filter",
                    Title: UiText.Get("筛选并勾选素材"),
                    Body: UiText.Get("按贴图、音频或视频筛选资源包内容，或一键全选高分辨率贴图。"),
                    ResolveTarget: () => UnpackToolbarCard,
                    PreferredPlacement: TourPlacementSide.Bottom)
                : new(
                    Id: "export-settings",
                    Title: UiText.Get("选择导出参数"),
                    Body: UiText.Get("设置目标分辨率、输出格式，以及视频时间轴或渲染延迟。"),
                    ResolveTarget: () => ControlsCard,
                    PreferredPlacement: TourPlacementSide.Right),
            unpackMode
                ? new(
                    Id: "unpack-action",
                    Title: UiText.Get("导出所选素材"),
                    Body: UiText.Get("开启 TEX 自动转 PNG，一键将勾选的素材无损导出到指定目录。"),
                    ResolveTarget: () => UnpackActionBar,
                    PreferredPlacement: TourPlacementSide.Top)
                : new(
                    Id: "export-action",
                    Title: UiText.Get("预览、复制与保存"),
                    Body: UiText.Get("点击「预览截取」刷新画面，满意后可复制到剪贴板或导出保存。"),
                    ResolveTarget: () => ExportActionBar,
                    PreferredPlacement: TourPlacementSide.Top)
        };

        _tourController.Start(steps);
    }

    private void ConfigureWindowChrome()
    {
        Title = UiText.Get("导出图像与素材");

        var owner = App.Current.MainWindow;
        var ownerHwnd = WindowNative.GetWindowHandle(owner);
        var hwnd = WindowNative.GetWindowHandle(this);

        var presenter = OverlappedPresenter.Create();
        presenter.IsMinimizable = true;
        presenter.IsMaximizable = true;
        presenter.IsResizable = true;
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = true;

        WindowMaterialHelper.ApplySharedIcon(this, App.AppIconPath);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarArea);
        _ = SetWindowLongPtr(hwnd, -8, ownerHwnd);

        WindowMaterialHelper.PositionSecondaryWindow(
            this, owner,
            preferredWidthDip: 1060, preferredHeightDip: 700,
            minWidthDip: 780, minHeightDip: 560);
    }

    private void OnLiveGlassChanged()
    {
        if (_isClosed || _isHidden) return;
        ApplyWindowMaterialAndTheme();
    }

    private void ApplyWindowMaterialAndTheme()
    {
        var theme = ThemeService.Active;
        var signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme, this);
        if (_lastThemeSignature == signature)
            return;

        WindowMaterialHelper.Sync(this, Root, ref _backdrop, OnLiveGlassChanged);
        signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme, this);
        _lastThemeSignature = signature;
        var palette = WindowMaterialHelper.ComputeSurfacePalette(signature);
        _currentPalette = palette;
        bool darkTranslucent = !palette.IsLight && palette.IsTranslucent && !theme.IsHighContrast;

        var accent = theme.AccentColor;
        if (accent.A == 0) accent = ThemeService.Brush("PrimaryBrush").Color;
        if (accent.A == 0) accent = ThemeService.Brush("TextPrimaryBrush").Color;

        _glassBrushes.Update(
            palette,
            accent,
            theme.IsHighContrast,
            ThemeService.Brush("BackgroundBrush").Color,
            ThemeService.Brush("TextPrimaryBrush").Color,
            ThemeService.Brush("PrimaryBrush").Color);

        var cardColor = WindowMaterialHelper.ToWinUiColor(palette.Card);
        var subtleColor = WindowMaterialHelper.ToWinUiColor(palette.PanelSubtle);
        var borderColor = WindowMaterialHelper.ToWinUiColor(palette.BorderHairline);

        if (_cardBrush is null) _cardBrush = new SolidColorBrush(cardColor);
        else WindowMaterialHelper.SetBrushColor(_cardBrush, cardColor);
        if (_subtleBrush is null) _subtleBrush = new SolidColorBrush(subtleColor);
        else WindowMaterialHelper.SetBrushColor(_subtleBrush, subtleColor);
        if (_cardBorderBrush is null) _cardBorderBrush = new SolidColorBrush(borderColor);
        else WindowMaterialHelper.SetBrushColor(_cardBorderBrush, borderColor);

        var chromeRim = WindowMaterialHelper.UpdateGlassRimBrush(
            ref _glassRimBrush,
            palette.IsTranslucent && !theme.IsHighContrast,
            palette.IsLight,
            _cardBorderBrush);

        bool useScrim = palette.IsTranslucent && !theme.IsHighContrast;
        TitleBarScrim.Background = useScrim
            ? WindowMaterialHelper.UpdateAdaptiveTextScrimBrush(ref _topScrimBrush, palette, bottomToTop: false) ?? _transparentBrush
            : _transparentBrush;
        BottomEdgeScrim.Background = useScrim
            ? WindowMaterialHelper.UpdateAdaptiveTextScrimBrush(ref _bottomScrimBrush, palette, bottomToTop: true) ?? _transparentBrush
            : _transparentBrush;

        Border[] cards =
        [
            ControlsCard, PreviewStageCard, ExportActionBar,
            UnpackToolbarCard, UnpackListCard, UnpackActionBar
        ];
        foreach (var card in cards)
        {
            card.Background = _cardBrush;
            card.BorderBrush = chromeRim;
        }

        Border[] segTracks = [TabSegmentTrack, ResSegmentTrack];
        foreach (var track in segTracks)
        {
            track.Background = _glassBrushes.Card;
            track.BorderBrush = _glassBrushes.Border;
        }
        TypeBadgeBorder.Background = _glassBrushes.CardOn;
        TypeBadgeBorder.BorderBrush = _glassBrushes.BorderOn;

        Brush secondaryFg = _glassBrushes.TextSecondary;
        Brush primaryFg = _glassBrushes.TextPrimary;
        WindowTitleText.Foreground = primaryFg;
        ResolutionHeadingText.Foreground = primaryFg;
        FormatHeadingText.Foreground = primaryFg;
        DelayHeadingText.Foreground = primaryFg;
        PkgAvailabilityText.Foreground = darkTranslucent
            ? _pkgAvailDarkBrush
            : secondaryFg;
        HeaderWallpaperTitle.Foreground = secondaryFg;
        SourceResBadgeText.Foreground = secondaryFg;
        OutputSizeReadout.Foreground = secondaryFg;
        RenderNoteText.Foreground = secondaryFg;
        ExportStatusText.Foreground = secondaryFg;
        VideoDurationText.Foreground = secondaryFg;
        PreviewMetaText.Foreground = secondaryFg;
        UnpackPackageSummaryText.Foreground = secondaryFg;
        UnpackSelectionSummaryText.Foreground = secondaryFg;
        UnpackProgressText.Foreground = secondaryFg;
        UnpackEmptyText.Foreground = secondaryFg;
        PreviewEmptyText.Foreground = primaryFg;
        PreviewEmptyHintText.Foreground = darkTranslucent
            ? _previewEmptyHintDarkBrush
            : _glassBrushes.Accent;
        PreviewEmptyPlate.Background = _subtleBrush;
        PreviewEmptyPlate.BorderBrush = chromeRim;
        SourceResBadgeBorder.Background = _subtleBrush;
        SourceResBadgeBorder.BorderBrush = _cardBorderBrush;
        UpscaleBadgeBorder.Background = _glassBrushes.CardOn;
        UpscaleBadgeBorder.BorderBrush = _glassBrushes.BorderOn;
        PreviewMetaPill.Background = _cardBrush;
        PreviewMetaPill.BorderBrush = _cardBorderBrush;

        Button[] secondaryActionButtons =
        [
            PreviewCaptureButton, CopyClipboardButton, CancelCaptureButton,
            SelectHighResButton, SelectVisibleButton, ClearSelectionButton, OpenOutputFolderButton
        ];
        foreach (var btn in secondaryActionButtons)
        {
            if (palette.IsTranslucent && !theme.IsHighContrast)
            {
                btn.Background = _glassBrushes.Card;
                btn.BorderBrush = _glassBrushes.Border;
                btn.Foreground = _glassBrushes.TextPrimary;
            }
            else
            {
                btn.ClearValue(Control.BackgroundProperty);
                btn.ClearValue(Control.BorderBrushProperty);
                btn.ClearValue(Control.ForegroundProperty);
            }
        }

        var titleFg = WindowMaterialHelper.ToWinUiColor(palette.TextPrimary);
        WindowMaterialHelper.ApplyTitleBarColors(this, titleFg);
        _tourChrome?.UpdateTheme(titleFg, ThemeService.Brush("PrimaryBrush"));
        UpdateToggleStyles();
        UpdateUnpackFilterStyles();
        RefreshReadabilityTextShadows(theme);
    }

    private void RefreshReadabilityTextShadows(ThemeService? theme = null)
    {
        if (_isClosed || _isHidden || Root.XamlRoot is null) return;
        theme ??= ThemeService.Active;
        var readability = WindowMaterialHelper.ComputeSecondaryReadability(theme, _currentPalette);
        WindowMaterialHelper.ApplyReadabilityTextShadows(
            ref _textShadowHelper,
            Root,
            "HdExportTextShadowHost",
            readability,
            [
                WindowTitleText, HeaderWallpaperTitle,
                ResolutionHeadingText, FormatHeadingText, DelayHeadingText,
                ExportStatusText, UnpackPackageSummaryText, UnpackSelectionSummaryText
            ],
            insertIndex: 0);
        if (Root.Children.OfType<Canvas>().FirstOrDefault(c => c.Name == "HdExportTextShadowHost") is { } host)
            Grid.SetRowSpan(host, 2);
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (_isClosed || _isHidden) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosed || _isHidden) return;
            ApplyWindowMaterialAndTheme();
        });
    }

    private void ApplyLocalizedText()
    {
        WindowTitleText.Text = UiText.Get("导出图像与素材");
        HeaderWallpaperTitle.Text = _wallpaper.Title;
        string exportTabName = UiText.Get("导出图像");
        string unpackTabName = UiText.Get("素材解包");
        ExportTabLabel.Text = exportTabName;
        UnpackTabLabel.Text = unpackTabName;
        ToolTipService.SetToolTip(ExportTabButton, UiText.Format($"{exportTabName}  Alt+{1}"));
        ToolTipService.SetToolTip(UnpackTabButton, UiText.Format($"{unpackTabName}  Alt+{2}"));
        ToolTipService.SetToolTip(ExportTabLabel, UiText.Get("将当前壁纸画面导出为静态 PNG / JPEG / WebP 图片。"));
        ToolTipService.SetToolTip(UnpackTabLabel, UiText.Get("解包原始工程中的贴图、音频和视频素材文件。"));

        ResolutionHeadingText.Text = UiText.Get("输出分辨率");
        ResOriginalButton.Content = UiText.Get("原画");
        ResCustomButton.Content = UiText.Get("自定义");

        FormatHeadingText.Text = UiText.Get("输出格式");
        DelayHeadingText.Text = UiText.Get("延迟秒数");
        CancelCaptureButton.Content = UiText.Get("取消");

        PreviewCaptureLabel.Text = UiText.Get("预览截取");
        CopyClipboardLabel.Text = UiText.Get("复制到剪贴板");
        ToolTipService.SetToolTip(CopyClipboardButton, CopyClipboardLabel.Text);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(CopyClipboardButton, CopyClipboardLabel.Text);
        SaveExportLabel.Text = UiText.Get("导出保存…");
        PreviewEmptyHintText.Text = UiText.Get("截取预览");
        ToolTipService.SetToolTip(PreviewEmptyCaptureButton, UiText.Get("点击截取实时预览画面"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(PreviewEmptyCaptureButton, UiText.Get("预览截取"));
        UpscaleBadgeText.Text = UiText.Get("大于原画");

        SelectHighResButton.Content = UiText.Get("全选高分辨率");
        SelectVisibleButton.Content = UiText.Get("全选当前");
        ClearSelectionButton.Content = UiText.Get("清空");
        ConvertTexCheckBox.Content = UiText.Get("TEX 转为 PNG");
        OpenOutputFolderLabel.Text = UiText.Get("打开输出文件夹");
        ExtractSelectedLabel.Text = UiText.Get("导出所选素材…");
    }

    private void InitializeControlsFromSource()
    {
        var kind = _source?.Kind ?? ExportWallpaperKind.Unknown;
        TypeBadgeText.Text = kind switch
        {
            ExportWallpaperKind.Image => UiText.Get("图片"),
            ExportWallpaperKind.Video => UiText.Get("视频"),
            ExportWallpaperKind.Scene => UiText.Get("场景"),
            ExportWallpaperKind.Web => UiText.Get("网页"),
            _ => UiText.Get("其他")
        };

        bool hasPkg = !string.IsNullOrEmpty(_source?.ScenePkgPath);
        PkgAvailabilityText.Text = hasPkg
            ? Path.GetFileName(_source!.ScenePkgPath!)
            : UiText.Get("无 PKG 资源包");

        VideoControlsPanel.Visibility = kind == ExportWallpaperKind.Video ? Visibility.Visible : Visibility.Collapsed;
        DelayControlsPanel.Visibility = kind is ExportWallpaperKind.Scene or ExportWallpaperKind.Web
            ? Visibility.Visible
            : Visibility.Collapsed;

        RenderNoteText.Text = kind switch
        {
            ExportWallpaperKind.Scene => UiText.Get("将在独立预览窗口中渲染，不更改当前桌面壁纸。"),
            ExportWallpaperKind.Web => UiText.Get("使用内置网页视图按所选分辨率离线渲染，完成后自动释放。"),
            _ => string.Empty
        };

        _exportPrefs = _exportPrefsStore.Load();
        _hasSavedExportPrefs = File.Exists(_exportPrefsStore.FilePath);
        _format = _exportPrefs.ImageFormat;
        _unpackFilter = _exportPrefs.UnpackFilter;
        ConvertTexCheckBox.IsChecked = _exportPrefs.ConvertTexToPng;
        _lastOutputFolder = _exportPrefs.LastUnpackDirectory;

        if (_hasSavedExportPrefs)
        {
            _preset = _exportPrefs.ResolutionPreset;
            _introDelaySeconds = 3.0;
        }
        else if (kind is ExportWallpaperKind.Scene or ExportWallpaperKind.Web)
        {
            _preset = ExportResolutionPreset.Qhd1440p;
            _introDelaySeconds = 3.0;
        }
        else
        {
            _preset = ExportResolutionPreset.Original;
        }

        _delaySecondsPill.Value = _introDelaySeconds;
        SyncDelayPresetStripFromValue();
        _videoTimestampScrubber.Maximum = 60;
        _videoTimestampScrubber.Value = 0;
        _customWidthPill.Value = _hasSavedExportPrefs
            ? _exportPrefs.CustomWidth
            : (_nativeWidth > 0 ? _nativeWidth : 2560);
        _customHeightPill.Value = _hasSavedExportPrefs
            ? _exportPrefs.CustomHeight
            : (_nativeHeight > 0 ? _nativeHeight : 1440);
        _formatStrip.SelectedIndex = _format switch
        {
            ExportImageFormat.Jpeg => 1,
            ExportImageFormat.Webp => 2,
            _ => 0
        };
        UpdateUnpackFilterStyles();

        UpdateSourceResolutionBadge();
        UpdateOutputSizeReadout();
        UpdateToggleStyles();
        SwitchTab(toUnpack: false);
    }

    private void UpdateSourceResolutionBadge()
    {
        if (_nativeWidth > 0 && _nativeHeight > 0)
            SourceResBadgeText.Text = UiText.Format($"原画 {_nativeWidth} × {_nativeHeight}");
        else if (_source?.Kind is ExportWallpaperKind.Scene or ExportWallpaperKind.Web)
            SourceResBadgeText.Text = UiText.Get("实时渲染");
        else
            SourceResBadgeText.Text = UiText.Get("待探测");
    }

    private (int CustomW, int CustomH) ParseCustomDimensions()
    {
        int w = (int)Math.Round(_customWidthPill.Value);
        int h = (int)Math.Round(_customHeightPill.Value);
        return (Math.Clamp(w, 0, WallpaperHdExporter.MaxCustomDimension),
                Math.Clamp(h, 0, WallpaperHdExporter.MaxCustomDimension));
    }

    private (int Width, int Height) GetTargetDimensions()
    {
        var (cw, ch) = ParseCustomDimensions();
        var kind = _source?.Kind ?? ExportWallpaperKind.Unknown;
        if (kind is ExportWallpaperKind.Scene or ExportWallpaperKind.Web)
            return WallpaperHdExporter.ComputeRenderViewportDimensions(_preset, cw, ch, 2560, 1440);
        bool allowUpscale = _preset == ExportResolutionPreset.Custom && (cw > _nativeWidth || ch > _nativeHeight);
        return WallpaperHdExporter.ComputeOutputDimensions(_nativeWidth, _nativeHeight, _preset, cw, ch, allowUpscale);
    }

    private void UpdateOutputSizeReadout()
    {
        var (outW, outH) = GetTargetDimensions();
        OutputSizeReadout.Text = outW > 0 && outH > 0 ? $"{outW} × {outH}" : "—";
        bool isUpscale = _nativeWidth > 0 && _nativeHeight > 0
            && (outW > _nativeWidth || outH > _nativeHeight)
            && _source?.Kind is ExportWallpaperKind.Image or ExportWallpaperKind.Video;
        UpscaleBadgeBorder.Visibility = isUpscale ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateToggleStyles()
    {
        void StylePill(ToggleButton btn, bool active)
        {
            btn.IsChecked = active;
            btn.Background = active ? _glassBrushes.CardOn : _transparentBrush;
            btn.BorderBrush = active ? _glassBrushes.BorderHover : _transparentBrush;
            btn.Foreground = active ? _glassBrushes.TextPrimary : _glassBrushes.TextSecondary;
        }

        ExportTabButton.IsChecked = !_isUnpackTab;
        ExportTabButton.Background = !_isUnpackTab ? _glassBrushes.CardOn : _transparentBrush;
        ExportTabButton.BorderBrush = !_isUnpackTab ? _glassBrushes.BorderHover : _transparentBrush;
        ExportTabButton.Foreground = !_isUnpackTab ? _glassBrushes.TextPrimary : _glassBrushes.TextSecondary;

        UnpackTabButton.IsChecked = _isUnpackTab;
        UnpackTabButton.Background = _isUnpackTab ? _glassBrushes.CardOn : _transparentBrush;
        UnpackTabButton.BorderBrush = _isUnpackTab ? _glassBrushes.BorderHover : _transparentBrush;
        UnpackTabButton.Foreground = _isUnpackTab ? _glassBrushes.TextPrimary : _glassBrushes.TextSecondary;

        StylePill(ResOriginalButton, _preset == ExportResolutionPreset.Original);
        StylePill(Res1080Button, _preset == ExportResolutionPreset.Fhd1080p);
        StylePill(Res1440Button, _preset == ExportResolutionPreset.Qhd1440p);
        StylePill(Res4kButton, _preset == ExportResolutionPreset.Uhd4k);
        StylePill(ResCustomButton, _preset == ExportResolutionPreset.Custom);
    }

    private void ExportTabButton_Click(object sender, RoutedEventArgs e)
    {
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        SwitchTab(toUnpack: false);
    }

    private void UnpackTabButton_Click(object sender, RoutedEventArgs e)
    {
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        SwitchTab(toUnpack: true);
    }

    private void SwitchTab(bool toUnpack)
    {
        if (toUnpack)
        {
            CancelCapture();
            DisposeActiveWebView();
        }
        else
        {
            CancelThumbnailLoads();
        }

        _isUnpackTab = toUnpack;
        ExportTabView.Visibility = toUnpack ? Visibility.Collapsed : Visibility.Visible;
        UnpackTabView.Visibility = toUnpack ? Visibility.Visible : Visibility.Collapsed;
        UpdateToggleStyles();

        if (toUnpack)
        {
            if (UnpackToolbarCard.ActualWidth > 0)
                UpdateUnpackToolbarLayout(UnpackToolbarCard.ActualWidth);
            _ = EnsurePackageInspectedAsync();
        }
    }

    private void UnpackToolbarCard_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isClosed || e.NewSize.Width <= 0) return;
        UpdateUnpackToolbarLayout(e.NewSize.Width);
    }

    private void UpdateUnpackToolbarLayout(double availableWidth)
    {
        bool twoRows = availableWidth < 900;
        if (_isUnpackToolbarTwoRows == twoRows) return;
        _isUnpackToolbarTwoRows = twoRows;

        if (twoRows)
        {
            UnpackToolbarGrid.RowSpacing = 8;
            Grid.SetRow(UnpackFilterStripHost, 0);
            Grid.SetColumn(UnpackFilterStripHost, 0);
            Grid.SetColumnSpan(UnpackFilterStripHost, 3);

            Grid.SetRow(UnpackPackageSummaryText, 1);
            Grid.SetColumn(UnpackPackageSummaryText, 0);
            Grid.SetColumnSpan(UnpackPackageSummaryText, 2);
            UnpackPackageSummaryText.Margin = new Thickness(2, 0, 8, 0);

            Grid.SetRow(UnpackSelectPanel, 1);
            Grid.SetColumn(UnpackSelectPanel, 2);
            Grid.SetColumnSpan(UnpackSelectPanel, 1);
        }
        else
        {
            UnpackToolbarGrid.RowSpacing = 0;
            Grid.SetRow(UnpackFilterStripHost, 0);
            Grid.SetColumn(UnpackFilterStripHost, 0);
            Grid.SetColumnSpan(UnpackFilterStripHost, 1);

            Grid.SetRow(UnpackPackageSummaryText, 0);
            Grid.SetColumn(UnpackPackageSummaryText, 1);
            Grid.SetColumnSpan(UnpackPackageSummaryText, 1);
            UnpackPackageSummaryText.Margin = new Thickness(8, 0, 0, 0);

            Grid.SetRow(UnpackSelectPanel, 0);
            Grid.SetColumn(UnpackSelectPanel, 2);
            Grid.SetColumnSpan(UnpackSelectPanel, 1);
        }
    }

    private void ResolutionPresetButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: string tag } || !Enum.TryParse<ExportResolutionPreset>(tag, out var preset))
            return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _preset = preset;
        UpdateToggleStyles();
        UpdateOutputSizeReadout();
    }

    private async Task InitializePreviewAsync()
    {
        if (_source is null || _source.Kind == ExportWallpaperKind.Unknown)
        {
            SetPreviewEmpty(UiText.Get("未找到可导出的壁纸源文件。"));
            return;
        }

        try
        {
            switch (_source.Kind)
            {
                case ExportWallpaperKind.Image when _source.PrimaryFilePath is { Length: > 0 } imgPath:
                    await LoadImagePreviewAsync(imgPath);
                    break;
                case ExportWallpaperKind.Video when _source.PrimaryFilePath is { Length: > 0 } vidPath:
                    await InitializeVideoAsync(vidPath);
                    break;
                case ExportWallpaperKind.Scene:
                case ExportWallpaperKind.Web:
                    SetPreviewEmpty(UiText.Get("可直接导出"), canCapture: true);
                    break;
                default:
                    SetPreviewEmpty(UiText.Get("未找到可导出的壁纸源文件。"), canCapture: false);
                    break;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed && !_isHidden)
                ExportStatusText.Text = ex.Message;
        }
    }

    private async Task LoadImagePreviewAsync(string imagePath)
    {
        int epoch = _sessionEpoch;
        try
        {
            if (!TryGetWindowToken(out var ct)) return;
            var frame = await Task.Run(() =>
            {
                var info = new FileInfo(imagePath);
                if (!info.Exists || !NativeImageStreamGuard.IsReadableSize((ulong)info.Length))
                    return null;
                byte[] bytes = File.ReadAllBytes(imagePath);
                return WicImageCodec.TryDecodeImageBytesToBgra(bytes, bytes.Length, maxEdgeOrNull: PreviewMaxEdge, out var decoded)
                    ? decoded
                    : null;
            }, ct);

            if (_isClosed || _isHidden || epoch != _sessionEpoch || ct.IsCancellationRequested || frame is null) return;
            if (_nativeWidth <= 0 || _nativeHeight <= 0)
            {
                _nativeWidth = frame.Width;
                _nativeHeight = frame.Height;
                UpdateSourceResolutionBadge();
                UpdateOutputSizeReadout();
            }

            SetPreviewFrame(new BgraFrame(frame.Width, frame.Height, frame.Pixels), pngBytes: null,
                displayW: _nativeWidth > 0 ? _nativeWidth : frame.Width,
                displayH: _nativeHeight > 0 ? _nativeHeight : frame.Height);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) when (_isClosed) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"HdExport image preview skipped: {ex.Message}");
        }
    }

    private async Task InitializeVideoAsync(string videoPath)
    {
        int epoch = _sessionEpoch;
        if (!TryGetWindowToken(out var windowCt)) return;
        SetBusy(true, UiText.Get("正在读取视频信息…"));
        try
        {
            var probe = await WallpaperHdExporter.ProbeVideoAsync(videoPath, windowCt);
            if (_isClosed || _isHidden || epoch != _sessionEpoch || windowCt.IsCancellationRequested) return;

            _nativeWidth = probe.Width;
            _nativeHeight = probe.Height;
            _videoDurationSeconds = Math.Max(0, probe.DurationSeconds);

            _videoTimestampScrubber.Maximum = _videoDurationSeconds > 0 ? _videoDurationSeconds : 60;
            _videoTimestampScrubber.Value = _videoTimestampSeconds;
            VideoDurationText.Text = _videoDurationSeconds > 0
                ? UiText.Format($"时长 {_videoDurationSeconds:0.0} 秒")
                : string.Empty;

            UpdateSourceResolutionBadge();
            UpdateOutputSizeReadout();

            await CapturePreviewAsync(allowWhenBusy: true);
            if (_isHidden || epoch != _sessionEpoch) return;
            if (_isClosed || windowCt.IsCancellationRequested) return;
            _ = BuildVideoFilmstripAsync(videoPath, _videoDurationSeconds);
        }
        finally
        {
            if (!_isClosed && !_isHidden && epoch == _sessionEpoch)
                SetBusy(false);
        }
    }

    private async void FilmstripBorder_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (_isClosed || _isHidden || sender is not Border { Tag: double capturedTime }) return;
        try
        {
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            _videoTimestampSeconds = capturedTime;
            if (_videoDurationSeconds > 0)
                _videoTimestampScrubber.Value = Math.Clamp(capturedTime, 0, _videoDurationSeconds);
            else
                _videoTimestampScrubber.Value = capturedTime;
            UpdateFilmstripHighlight();
            await CapturePreviewAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed && !_isHidden)
                ExportStatusText.Text = ex.Message;
        }
    }

    private async Task BuildVideoFilmstripAsync(string videoPath, double duration)
    {
        int epoch = _sessionEpoch;
        if (_isClosed || _isHidden || !TryResetChildCts(ref _filmstripCts, out var ct)) return;
        try
        {
            await Task.Delay(FilmstripStartDelayMs, ct);
            if (ct.IsCancellationRequested || _isClosed || _isHidden || epoch != _sessionEpoch) return;

            foreach (var b in _filmstripBorders)
                b.Tapped -= FilmstripBorder_Tapped;
            FilmstripPanel.Children.Clear();
            _filmstripImages.Clear();
            _filmstripBorders.Clear();
            _filmstripTimes.Clear();

            var candidates = WallpaperHdExporter.ComputeCandidateTimestamps(duration);
            foreach (double t in candidates)
            {
                if (ct.IsCancellationRequested || _isClosed || _isHidden || epoch != _sessionEpoch) return;
                var img = new Image { Width = 84, Height = 48, Stretch = Stretch.Uniform };
                var timestampLabel = new TextBlock
                {
                    Text = $"{t:0.#}s",
                    FontSize = 12,
                    Foreground = _filmstripTextFgBrush
                };
                Typography.SetNumeralAlignment(timestampLabel, FontNumeralAlignment.Tabular);
                var overlay = new Border
                {
                    Background = _filmstripOverlayBgBrush,
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(3, 0, 3, 0),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, 3, 3),
                    Child = timestampLabel
                };

                var grid = new Grid { Width = 84, Height = 48 };
                grid.Children.Add(img);
                grid.Children.Add(overlay);

                var border = new Border
                {
                    CornerRadius = new CornerRadius(6),
                    BorderThickness = new Thickness(2),
                    BorderBrush = _cardBorderBrush ?? ThemeService.Brush("BorderBrush"),
                    Background = _filmstripSlotBgBrush,
                    Child = grid,
                    Tag = t
                };
                border.Tapped += FilmstripBorder_Tapped;

                _filmstripImages.Add(img);
                _filmstripBorders.Add(border);
                _filmstripTimes.Add(t);
                FilmstripPanel.Children.Add(border);
            }

            UpdateFilmstripHighlight();

            await WallpaperHdExporter.ExtractVideoFilmstripAsync(
                videoPath,
                candidates,
                maxEdge: 200,
                onFrame: (index, frame) =>
                {
                    if (ct.IsCancellationRequested || _isClosed || _isHidden || epoch != _sessionEpoch) return;
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (ct.IsCancellationRequested || _isClosed || _isHidden || epoch != _sessionEpoch) return;
                        if (index < _filmstripImages.Count)
                        {
                            try { _filmstripImages[index].Source = CreateWriteableBitmap(frame); }
                            catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
                        }
                    });
                },
                cancellationToken: ct);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) when (_isClosed || _isHidden || ct.IsCancellationRequested) { }
        catch (COMException) when (_isClosed || _isHidden) { }
    }

    private void UpdateFilmstripHighlight()
    {
        var primary = ThemeService.Brush("PrimaryBrush");
        var normal = _cardBorderBrush ?? ThemeService.Brush("BorderBrush");
        for (int i = 0; i < _filmstripBorders.Count; i++)
        {
            bool match = Math.Abs(_filmstripTimes[i] - _videoTimestampSeconds) < 0.25;
            _filmstripBorders[i].BorderBrush = match ? primary : normal;
        }
    }

    private async void PreviewCaptureButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        try
        {
            await CapturePreviewAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed)
            {
                SetBusy(false);
                ExportStatusText.Text = UiText.Format($"预览捕获失败：{ex.Message}");
            }
        }
    }

    private async void PreviewEmptyCaptureButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_canCaptureEmptyPreview || _isBusy || _isClosed) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        try
        {
            await CapturePreviewAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed)
            {
                SetBusy(false);
                ExportStatusText.Text = UiText.Format($"预览捕获失败：{ex.Message}");
            }
        }
    }

    private void ExportActionBar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isClosed || e.NewSize.Width <= 0) return;
        bool compact = e.NewSize.Width < 460;
        if (_isExportActionBarCompact == compact) return;
        _isExportActionBarCompact = compact;

        CopyClipboardLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        CopyClipboardButton.Padding = compact ? new Thickness(10, 0, 10, 0) : new Thickness(14, 0, 14, 0);
        PreviewCaptureButton.Padding = compact ? new Thickness(10, 0, 10, 0) : new Thickness(14, 0, 14, 0);
        SaveExportButton.Padding = compact ? new Thickness(12, 0, 12, 0) : new Thickness(16, 0, 16, 0);
    }

    private async Task<bool> CapturePreviewAsync(bool allowWhenBusy = false)
    {
        if (_source is null || (!allowWhenBusy && _isBusy) || _isClosed || _isHidden) return false;
        int epoch = _sessionEpoch;
        if (!TryResetChildCts(ref _captureCts, out var ct)) return false;

        ExportStatusText.Text = string.Empty;
        try
        {
            switch (_source.Kind)
            {
                case ExportWallpaperKind.Image when _source.PrimaryFilePath is { Length: > 0 } imgPath:
                    await LoadImagePreviewAsync(imgPath);
                    return !_isClosed && !_isHidden && epoch == _sessionEpoch && _previewBgra is not null;

                case ExportWallpaperKind.Video when _source.PrimaryFilePath is { Length: > 0 } vidPath:
                {
                    SetBusy(true, UiText.Get("正在截取视频帧…"));
                    var frame = await WallpaperHdExporter.ExtractVideoFrameAsync(
                        vidPath, _videoTimestampSeconds, maxEdgeOrNull: PreviewMaxEdge, ct);
                    if (_isClosed || _isHidden || epoch != _sessionEpoch || ct.IsCancellationRequested) return false;
                    if (_nativeWidth <= 0 || _nativeHeight <= 0)
                    {
                        _nativeWidth = frame.Width;
                        _nativeHeight = frame.Height;
                    }
                    UpdateSourceResolutionBadge();
                    UpdateOutputSizeReadout();
                    SetPreviewFrame(frame, pngBytes: null,
                        displayW: _nativeWidth > 0 ? _nativeWidth : frame.Width,
                        displayH: _nativeHeight > 0 ? _nativeHeight : frame.Height);
                    return true;
                }

                case ExportWallpaperKind.Scene:
                {
                    var (targetW, targetH) = GetTargetDimensions();
                    SetBusy(true, UiText.Get("正在准备场景预览…"), indeterminate: false);
                    var progress = new Progress<SceneRenderProgress>(p =>
                    {
                        if (_isClosed || _isHidden || epoch != _sessionEpoch) return;
                        double total = Math.Max(0.1, p.TotalDelaySeconds);
                        double pct = Math.Clamp((total - p.RemainingSeconds) / total * 100.0, 0, 100);
                        ExportProgressBar.IsIndeterminate = p.RemainingSeconds <= 0 && p.TotalDelaySeconds <= 0;
                        ExportProgressBar.Value = pct;
                        ExportProgressText.Text = p.RemainingSeconds > 0
                            ? UiText.Format($"等待场景加载… 剩余 {p.RemainingSeconds:0.0} 秒")
                            : UiText.Get("正在截取场景画面…");
                    });

                    var frame = await WallpaperHdExporter.RenderSceneCompositeAsync(
                        _wallpaper, targetW, targetH, _introDelaySeconds, _wallpaperEnginePath, progress, ct);
                    if (_isClosed || _isHidden || epoch != _sessionEpoch) return false;
                    SetPreviewFrame(frame, pngBytes: null, frame.Width, frame.Height);
                    return true;
                }

                case ExportWallpaperKind.Web:
                {
                    string? uri = _source.WebEntryUri ?? WallpaperHdExporter.ResolveWebEntryUri(_wallpaper);
                    if (string.IsNullOrWhiteSpace(uri))
                    {
                        ExportStatusText.Text = UiText.Get("未找到网页入口文件。");
                        return false;
                    }
                    var (targetW, targetH) = GetTargetDimensions();
                    SetBusy(true, UiText.Get("正在渲染网页画面…"), indeterminate: false);
                    byte[] pngBytes = await RenderWebPreviewPngAsync(uri, targetW, targetH, _introDelaySeconds, ct);
                    if (_isClosed || _isHidden || epoch != _sessionEpoch) return false;
                    bool decoded = WicImageCodec.TryDecodeImageBytesToBgra(pngBytes, maxEdgeOrNull: null, out var frame);
                    if (!decoded)
                    {
                        ExportStatusText.Text = UiText.Get("网页截图解码失败。");
                        return false;
                    }
                    SetPreviewFrame(new BgraFrame(frame.Width, frame.Height, frame.Pixels), pngBytes, frame.Width, frame.Height);
                    return true;
                }

                default:
                    ExportStatusText.Text = UiText.Get("当前壁纸类型不支持画面导出。");
                    return false;
            }
        }
        catch (OperationCanceledException)
        {
            if (!_isClosed && !_isHidden && epoch == _sessionEpoch)
                ExportStatusText.Text = UiText.Get("已取消截取。");
            return false;
        }
        catch (ObjectDisposedException) when (_isClosed || _isHidden || ct.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed && !_isHidden && epoch == _sessionEpoch)
                ExportStatusText.Text = ex.Message;
            return false;
        }
        finally
        {
            if (!_isClosed && !_isHidden && epoch == _sessionEpoch && !allowWhenBusy)
                SetBusy(false);
        }
    }

    private async Task<byte[]> RenderWebPreviewPngAsync(
        string entryUri, int targetWidth, int targetHeight, double delaySeconds, CancellationToken ct)
    {
        int w = Math.Clamp(targetWidth, WallpaperHdExporter.MinCustomDimension, 3840);
        int h = Math.Clamp(targetHeight, WallpaperHdExporter.MinCustomDimension, 2160);

        string udf = Path.Combine(Path.GetTempPath(), "WallArchivist", "WebExportProfile");
        Directory.CreateDirectory(udf);

        var env = await CoreWebView2Environment.CreateWithOptionsAsync(
            browserExecutableFolder: null, userDataFolder: udf, options: null);
        ct.ThrowIfCancellationRequested();

        var webView = new WebView2
        {
            Width = w,
            Height = h,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };
        Canvas.SetLeft(webView, 0);
        Canvas.SetTop(webView, 0);

        _activeWebView = webView;
        _webViewInitializing = true;
        OffscreenWebHostCanvas.Children.Add(webView);

        try
        {
            var navTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var failedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            try
            {
                await webView.EnsureCoreWebView2Async(env);
            }
            finally
            {
                _webViewInitializing = false;
            }
            ct.ThrowIfCancellationRequested();

            var core = webView.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.IsMuted = true;

            core.NavigationCompleted += (_, args) =>
            {
                if (!args.IsSuccess && args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                    navTcs.TrySetResult(false);
                else
                    navTcs.TrySetResult(true);
            };
            core.ProcessFailed += (_, _) => failedTcs.TrySetException(new InvalidOperationException(UiText.Get("网页渲染进程异常退出。")));

            core.Navigate(entryUri);

            using var navTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            navTimeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
            using var navReg = navTimeoutCts.Token.Register(() => navTcs.TrySetCanceled(navTimeoutCts.Token));
            await Task.WhenAny(navTcs.Task, failedTcs.Task);
            if (failedTcs.Task.IsFaulted) await failedTcs.Task;
            ct.ThrowIfCancellationRequested();
            if (navTcs.Task.IsCanceled)
                throw new TimeoutException(UiText.Get("网页加载超时（30 秒），请重试或检查网页壁纸脚本。"));

            double remaining = Math.Clamp(delaySeconds, 0, WallpaperHdExporter.MaxIntroDelaySeconds);
            double total = Math.Max(0.1, remaining);
            while (remaining > 0)
            {
                ct.ThrowIfCancellationRequested();
                ExportProgressBar.Value = Math.Clamp((total - remaining) / total * 100.0, 0, 100);
                ExportProgressText.Text = UiText.Format($"等待网页动画… 剩余 {remaining:0.0} 秒");
                double step = Math.Min(0.2, remaining);
                await Task.Delay(TimeSpan.FromSeconds(step), ct);
                remaining -= step;
            }

            ExportProgressBar.IsIndeterminate = true;
            ExportProgressText.Text = UiText.Get("正在截取网页画面…");

            using var stream = new InMemoryRandomAccessStream();
            await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
            ct.ThrowIfCancellationRequested();

            stream.Seek(0);
            byte[] png = new byte[stream.Size];
            using var reader = new DataReader(stream);
            await reader.LoadAsync((uint)png.Length);
            reader.ReadBytes(png);
            return png;
        }
        finally
        {
            _webViewInitializing = false;
            DisposeActiveWebView(force: true);
        }
    }

    private void DisposeActiveWebView(bool force = false)
    {
        // Avoid racing EnsureCoreWebView2Async while it is still initializing unless window is closing or RenderWebPreviewPngAsync finally runs.
        if (_webViewInitializing && !force) return;
        if (_activeWebView is not { } wv) return;
        _activeWebView = null;
        try { OffscreenWebHostCanvas.Children.Remove(wv); } catch { }
        try { wv.Close(); } catch { }
    }

    private async void SaveExportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_source is null || _isBusy || _isCopyingClipboard || _isClosed) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);

        var (outW, outH) = GetTargetDimensions();
        string safeTitle = SanitizeFileName(_wallpaper.Title);
        string suggested = $"{safeTitle}_{outW}x{outH}";

        SetBusy(true, UiText.Get("正在导出图像…"));
        StorageFile? file;
        try
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.PicturesLibrary,
                SuggestedFileName = suggested,
                SettingsIdentifier = "WallArchivist.HdExport.Image"
            };
            if (_format == ExportImageFormat.Png)
                picker.FileTypeChoices.Add("PNG", [".png"]);
            else if (_format == ExportImageFormat.Jpeg)
                picker.FileTypeChoices.Add("JPEG", [".jpg"]);
            else
                picker.FileTypeChoices.Add("WebP", [".webp"]);
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

            file = await picker.PickSaveFileAsync();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            if (!_isClosed)
            {
                ExportStatusText.Text = ex.Message;
                SetBusy(false);
            }
            return;
        }

        if (file is null || _isClosed)
        {
            if (!_isClosed) SetBusy(false);
            return;
        }

        ExportStatusText.Text = string.Empty;
        if (!TryGetWindowToken(out var windowCt))
        {
            if (!_isClosed) SetBusy(false);
            return;
        }
        try
        {
            var (cw, ch) = ParseCustomDimensions();
            bool allowUpscale = _preset == ExportResolutionPreset.Custom && (cw > _nativeWidth || ch > _nativeHeight);
            bool needFreshRender = _source.Kind is ExportWallpaperKind.Scene or ExportWallpaperKind.Web
                && (_previewBgra is null || _previewBgra.Width < outW || _previewBgra.Height < outH);
            ExportResult result;

            if (_source.Kind == ExportWallpaperKind.Image && _source.PrimaryFilePath is { Length: > 0 } imgPath)
            {
                result = await WallpaperHdExporter.ExportImageWallpaperAsync(
                    imgPath, _preset, cw, ch, _format, file.Path, windowCt, allowUpscale);
            }
            else if (_source.Kind == ExportWallpaperKind.Video && _source.PrimaryFilePath is { Length: > 0 } vidPath)
            {
                result = await WallpaperHdExporter.ExportVideoFrameAsync(
                    vidPath, _videoTimestampSeconds, _preset, cw, ch, _format, file.Path, windowCt, allowUpscale);
            }
            else if (!needFreshRender && _previewPngBytes is { Length: > 0 } cachedPng)
            {
                result = await WallpaperHdExporter.SavePngOrConvertAsync(
                    cachedPng, outW, outH, _format, file.Path, windowCt);
            }
            else if (!needFreshRender && _previewBgra is { } cachedBgra)
            {
                result = await WallpaperHdExporter.SaveBgraAsImageAsync(
                    cachedBgra.Pixels, cachedBgra.Width, cachedBgra.Height,
                    outW, outH, _format, file.Path, windowCt);
            }
            else
            {
                bool ok = await CapturePreviewAsync(allowWhenBusy: true);
                if (!ok || _isClosed) return;
                SetBusy(true, UiText.Get("正在导出图像…"));
                if (_previewPngBytes is { Length: > 0 } png)
                    result = await WallpaperHdExporter.SavePngOrConvertAsync(png, outW, outH, _format, file.Path, windowCt);
                else if (_previewBgra is { } bgra)
                    result = await WallpaperHdExporter.SaveBgraAsImageAsync(bgra.Pixels, bgra.Width, bgra.Height, outW, outH, _format, file.Path, windowCt);
                else
                    return;
            }

            _exportPrefs = _exportPrefs with { LastExportDirectory = Path.GetDirectoryName(result.OutputPath) };
            PersistExportPreferences();
            UiSoundService.Shared.Play(UiSoundCue.Confirm);
            string sizeStr = FormatFileSize(result.FileSizeBytes);
            string summary = result.UsedWebpFallback
                ? UiText.Format($"系统缺少 WebP 编码器，已保存为 PNG：{Path.GetFileName(result.OutputPath)}（{result.Width} × {result.Height}，{sizeStr}）")
                : UiText.Format($"已保存：{Path.GetFileName(result.OutputPath)}（{result.Width} × {result.Height}，{sizeStr}）");
            ExportStatusText.Text = summary + Environment.NewLine + result.OutputPath;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_isClosed)
                ExportStatusText.Text = ex.Message;
        }
        finally
        {
            if (!_isClosed)
                SetBusy(false);
        }
    }

    private async void CopyClipboardButton_Click(object sender, RoutedEventArgs e)
    {
        if ((_previewBgra is null && _previewPngBytes is null) || _isBusy || _isCopyingClipboard || _isClosed) return;
        if (!TryGetWindowToken(out var windowCt)) return;
        _isCopyingClipboard = true;
        CopyClipboardButton.IsEnabled = false;
        InMemoryRandomAccessStream? ras = null;
        try
        {
            var (outW, outH) = GetTargetDimensions();
            ras = new InMemoryRandomAccessStream();
            if (_source?.Kind == ExportWallpaperKind.Image && _source.PrimaryFilePath is { Length: > 0 } imgPath)
            {
                var (cw, ch) = ParseCustomDimensions();
                bool allowUpscale = _preset == ExportResolutionPreset.Custom && (cw > _nativeWidth || ch > _nativeHeight);
                await EncodeImageFileToPngStreamAsync(imgPath, _preset, cw, ch, allowUpscale, ras, windowCt);
            }
            else if (_source?.Kind == ExportWallpaperKind.Video && _source.PrimaryFilePath is { Length: > 0 } vidPath
                && (_previewBgra is null || outW > _previewBgra.Width || outH > _previewBgra.Height))
            {
                var fullFrame = await WallpaperHdExporter.ExtractVideoFrameAsync(vidPath, _videoTimestampSeconds, maxEdgeOrNull: null, windowCt);
                if (_isClosed || _isHidden) return;
                await EncodeBgraToPngStreamAsync(fullFrame.Pixels, fullFrame.Width, fullFrame.Height, outW, outH, ras, windowCt);
            }
            else if (_previewPngBytes is { Length: > 0 } cached
                && (_previewBgra is null || (_previewBgra.Width == outW && _previewBgra.Height == outH)))
            {
                await ras.WriteAsync(cached.AsBuffer());
            }
            else
            {
                var frame = _previewBgra!;
                await EncodeBgraToPngStreamAsync(frame.Pixels, frame.Width, frame.Height, outW, outH, ras, windowCt);
            }

            if (_isClosed) return;
            ras.Seek(0);

            var pkg = new DataPackage();
            pkg.SetBitmap(RandomAccessStreamReference.CreateFromStream(ras));
            Clipboard.SetContent(pkg);
            Clipboard.Flush();

            // Retain only the latest clipboard stream and dispose the previous multi-MB stream cleanly (CA2000).
            var previous = _lastClipboardStream;
            _lastClipboardStream = ras;
            ras = null;
            previous?.Dispose();

            UiSoundService.Shared.Play(UiSoundCue.Confirm);
            ExportStatusText.Text = UiText.Get("已复制到剪贴板。");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_isClosed)
                ExportStatusText.Text = ex.Message;
        }
        finally
        {
            ras?.Dispose();
            _isCopyingClipboard = false;
            if (!_isClosed)
                CopyClipboardButton.IsEnabled = !_isBusy && (_previewBgra is not null || _previewPngBytes is not null);
        }
    }

    private static async Task EncodeImageFileToPngStreamAsync(
        string imagePath,
        ExportResolutionPreset preset,
        int customW,
        int customH,
        bool allowUpscale,
        InMemoryRandomAccessStream output,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string fullSrc = Path.GetFullPath(imagePath);
        using var inputStream = await ThemeArtwork.OpenNativeReadStreamAsync(fullSrc, ct);
        ct.ThrowIfCancellationRequested();
        var decoder = await BitmapDecoder.CreateAsync(inputStream);
        ct.ThrowIfCancellationRequested();
        var frame = await decoder.GetFrameAsync(0);
        ct.ThrowIfCancellationRequested();
        int srcW = (int)frame.OrientedPixelWidth;
        int srcH = (int)frame.OrientedPixelHeight;
        if (srcW <= 0 || srcH <= 0)
            throw new InvalidDataException($"Could not decode image wallpaper '{fullSrc}'.");

        var (outW, outH) = WallpaperHdExporter.ComputeOutputDimensions(srcW, srcH, preset, customW, customH, allowUpscale);
        bool swapped = frame.OrientedPixelWidth != frame.PixelWidth;
        uint scaledW = (uint)(swapped ? outH : outW);
        uint scaledH = (uint)(swapped ? outW : outH);

        var pixelData = await frame.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Straight,
            new BitmapTransform
            {
                ScaledWidth = scaledW,
                ScaledHeight = scaledH,
                InterpolationMode = BitmapInterpolationMode.Fant
            },
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.ColorManageToSRgb);

        ct.ThrowIfCancellationRequested();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, (uint)outW, (uint)outH, 96, 96, pixelData.DetachPixelData());
        await encoder.FlushAsync();
        ct.ThrowIfCancellationRequested();
    }

    private static async Task EncodeBgraToPngStreamAsync(
        byte[] bgraPixels,
        int srcWidth,
        int srcHeight,
        int targetWidth,
        int targetHeight,
        InMemoryRandomAccessStream output,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        int outW = targetWidth > 0 ? targetWidth : srcWidth;
        int outH = targetHeight > 0 ? targetHeight : srcHeight;
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        ct.ThrowIfCancellationRequested();
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, (uint)srcWidth, (uint)srcHeight, 96, 96, bgraPixels);
        if (outW != srcWidth || outH != srcHeight)
        {
            encoder.BitmapTransform.ScaledWidth = (uint)outW;
            encoder.BitmapTransform.ScaledHeight = (uint)outH;
            encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Fant;
        }
        await encoder.FlushAsync();
        ct.ThrowIfCancellationRequested();
    }

    private void CancelCaptureButton_Click(object sender, RoutedEventArgs e)
    {
        UiSoundService.Shared.Play(UiSoundCue.SoftBack);
        CancelCapture();
        DisposeActiveWebView();
    }

    private void SetPreviewFrame(BgraFrame frame, byte[]? pngBytes, int displayW, int displayH)
    {
        _previewBgra = frame;
        _previewPngBytes = pngBytes;
        PreviewImage.Source = CreateWriteableBitmap(frame);
        PreviewEmptyCaptureButton.Visibility = Visibility.Collapsed;
        PreviewMetaPill.Visibility = Visibility.Visible;
        PreviewMetaText.Text = $"{displayW} × {displayH}";
        CopyClipboardButton.IsEnabled = true;
    }

    private void SetPreviewEmpty(string message, bool canCapture = false)
    {
        PreviewImage.Source = null;
        _previewBgra = null;
        _previewPngBytes = null;
        _canCaptureEmptyPreview = canCapture;
        PreviewEmptyText.Text = message;
        PreviewEmptyHintText.Visibility = canCapture ? Visibility.Visible : Visibility.Collapsed;
        PreviewEmptyCaptureButton.IsEnabled = canCapture && !_isBusy;
        PreviewEmptyCaptureButton.Visibility = Visibility.Visible;
        PreviewMetaPill.Visibility = Visibility.Collapsed;
        CopyClipboardButton.IsEnabled = false;
    }

    private void SetBusy(bool busy, string? text = null, bool indeterminate = true)
    {
        _isBusy = busy;
        ExportProgressPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ExportProgressBar.IsIndeterminate = indeterminate;
        if (text is not null) ExportProgressText.Text = text;
        PreviewCaptureButton.IsEnabled = !busy;
        PreviewEmptyCaptureButton.IsEnabled = !busy && _canCaptureEmptyPreview;
        SaveExportButton.IsEnabled = !busy;
        CopyClipboardButton.IsEnabled = !busy && (_previewBgra is not null || _previewPngBytes is not null);
    }

    private static WriteableBitmap CreateWriteableBitmap(BgraFrame frame)
    {
        var wb = new WriteableBitmap(frame.Width, frame.Height);
        using var stream = wb.PixelBuffer.AsStream();
        stream.Write(frame.Pixels, 0, frame.Width * frame.Height * 4);
        wb.Invalidate();
        return wb;
    }

    private bool TryGetWindowToken(out CancellationToken token)
    {
        lock (_ctsGate)
        {
            if (_isClosed || _isHidden || _windowCtsDisposed || _sessionCts is null)
            {
                token = new CancellationToken(canceled: true);
                return false;
            }
            token = _sessionCts.Token;
            return true;
        }
    }

    private bool TryResetChildCts(ref CancellationTokenSource? slot, out CancellationToken token)
    {
        CancellationTokenSource? old;
        lock (_ctsGate)
        {
            old = slot;
            slot = null;
            if (_isClosed || _isHidden || _windowCtsDisposed || _sessionCts is null)
            {
                token = new CancellationToken(canceled: true);
            }
            else
            {
                var next = CancellationTokenSource.CreateLinkedTokenSource(_sessionCts.Token);
                slot = next;
                token = next.Token;
            }
        }
        DisposeCtsSafely(old);
        return !token.IsCancellationRequested;
    }

    private bool TryGetOrCreateChildToken(ref CancellationTokenSource? slot, out CancellationToken token)
    {
        lock (_ctsGate)
        {
            if (_isClosed || _isHidden || _windowCtsDisposed || _sessionCts is null)
            {
                token = new CancellationToken(canceled: true);
                return false;
            }
            slot ??= CancellationTokenSource.CreateLinkedTokenSource(_sessionCts.Token);
            token = slot.Token;
            return true;
        }
    }

    private void CancelAndDisposeCts(ref CancellationTokenSource? slot)
    {
        CancellationTokenSource? old;
        lock (_ctsGate)
        {
            old = slot;
            slot = null;
        }
        DisposeCtsSafely(old);
    }

    private static void DisposeCtsSafely(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        try { cts.Dispose(); }
        catch (ObjectDisposedException) { }
    }

    private void CancelCapture() => CancelAndDisposeCts(ref _captureCts);

    private void CancelFilmstrip() => CancelAndDisposeCts(ref _filmstripCts);

    private void PersistExportPreferences()
    {
        var (cw, ch) = ParseCustomDimensions();
        var next = (_exportPrefs with
        {
            ImageFormat = _format,
            ResolutionPreset = _preset,
            CustomWidth = cw > 0 ? cw : _exportPrefs.CustomWidth,
            CustomHeight = ch > 0 ? ch : _exportPrefs.CustomHeight,
            ConvertTexToPng = ConvertTexCheckBox.IsChecked == true,
            UnpackFilter = _unpackFilter,
            LastUnpackDirectory = string.IsNullOrWhiteSpace(_lastOutputFolder) ? _exportPrefs.LastUnpackDirectory : _lastOutputFolder
        }).Normalize();
        if (next == _exportPrefs && _hasSavedExportPrefs)
            return;
        _exportPrefs = next;
        _hasSavedExportPrefs = true;
        _exportPrefsStore.Save(next);
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (args.Cancel) return;
        if (!_allowRealClose)
        {
            args.Cancel = true;
            HideForReuse();
            return;
        }
        lock (_ctsGate)
        {
            _isClosed = true;
            _sessionEpoch++;
        }
        CancelCapture();
        CancelFilmstrip();
        CancelThumbnailLoads();
        WindowMaterialHelper.ClearTitleBarSafely(this);
    }

    private void Window_Closed(object sender, WindowEventArgs args)
    {
        CancellationTokenSource? windowCtsToDispose = null;
        CancellationTokenSource? sessionCtsToDispose = null;
        lock (_ctsGate)
        {
            _isClosed = true;
            sessionCtsToDispose = _sessionCts;
            _sessionCts = null;
            if (!_windowCtsDisposed)
            {
                _windowCtsDisposed = true;
                windowCtsToDispose = _windowCts;
            }
        }
        Closed -= Window_Closed;
        AppWindow.Closing -= OnAppWindowClosing;
        PersistExportPreferences();
        ThemeService.Active.ThemeChanged -= OnThemeChanged;
        Root.Loaded -= Root_Loaded;
        Root.SizeChanged -= Root_SizeChanged;
        Root.PreviewKeyDown -= Root_PreviewKeyDown;
        TabSegmentTrack.PointerWheelChanged -= TabSegmentTrack_PointerWheelChanged;

        _tourController?.Dispose();
        _tourController = null;
        _tourChrome?.Dispose();
        _tourChrome = null;
        _textShadowHelper?.Dispose();
        _textShadowHelper = null;

        CancelCapture();
        CancelFilmstrip();
        CancelThumbnailLoads();
        DisposeActiveWebView(force: true);

        try { _lastClipboardStream?.Dispose(); } catch { }
        _lastClipboardStream = null;

        DisposeCtsSafely(sessionCtsToDispose);
        DisposeCtsSafely(windowCtsToDispose);

        PreviewImage.Source = null;
        foreach (var border in _filmstripBorders)
            border.Tapped -= FilmstripBorder_Tapped;
        foreach (var img in _filmstripImages) img.Source = null;
        _filmstripImages.Clear();
        _filmstripBorders.Clear();
        _filmstripTimes.Clear();
        FilmstripPanel.Children.Clear();
        _previewBgra = null;
        _previewPngBytes = null;
        WindowMaterialHelper.Detach(this, ref _backdrop);
        ClearUnpackResources();
    }

    private static string FormatFileSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):0.0} MB",
        _ => $"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} GB"
    };

    private static string SanitizeFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "wallpaper";
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Trim().Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray();
        string result = new string(chars).Trim().Trim('.');
        return string.IsNullOrWhiteSpace(result) ? "wallpaper" : (result.Length > 64 ? result[..64] : result);
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);
}
