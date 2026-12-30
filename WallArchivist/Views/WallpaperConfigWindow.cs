using System;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Controls;
using WallArchivist.Services;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;
using WinRT.Interop;

namespace WallArchivist.Views;

internal sealed class WallpaperConfigWindow : Window
{
    private const int DwmCloak = 13;
    private const int DwmCloaked = 14;
    private const int DwmWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;
    private nint _cloakedMain;
    private bool _peeking;
    private const int VkLButton = 0x01;
    private const int SwRestore = 9;
    private const int SwpNoSize = 0x0001;
    private const int SwpNoMove = 0x0002;
    private const int SwpShowWindow = 0x0040;
    private static readonly nint HwndTop = 0;
    private static readonly nint HwndTopMost = -1;
    private const int CollapsedBarWidthDip = 220;
    private const int CollapsedBarHeightDip = 48;
    private const int DragThresholdPx = 4;

    private readonly WallpaperConfigStore _store;
    private readonly nint _hwnd;
    private readonly OverlappedPresenter _presenter;
    private readonly Grid _root;
    private readonly Border _expandedFrame;
    private readonly Border _expandedTopScrim;
    private readonly Border _panelHost;
    private readonly Border _collapsedBar;
    private readonly TextBlock _collapsedTitleText;
    private readonly Button _expandButton;
    private readonly SolidColorBrush _barForegroundBrush = new(Colors.White);
    private readonly LinearGradientBrush _expandedRimBrush = CreateExpandedRimBrush();
    private readonly SolidColorBrush _barBackgroundBrush = new(Color.FromArgb(148, 16, 20, 30));
    private readonly SolidColorBrush _barBorderBrush = new(Color.FromArgb(90, 255, 255, 255));
    private LinearGradientBrush? _collapsedRimBrush;
    private LinearGradientBrush? _topScrimBrush;
    private TextShadowHelper? _textShadowHelper;
    private bool _shadowsSynced;
    private DispatcherTimer? _opacitySaveTimer;
    private SystemBackdrop? _backdrop;
    private SecondaryThemeSignature? _lastThemeSignature;

    private WallpaperConfigPanel? _attachedPanel;
    private double _opacity = 1.0;
    private bool _alwaysOnTop = true;
    private bool _isCollapsed;
    private bool _isClosingForShutdown;
    private bool _isCleanedUp;
    private bool _isVisibleForTrim;
    private bool _suppressBoundsSave;
    private bool _isDragging;
    private bool _dragMoved;
    private bool _suppressNextDoubleTap;
    private uint _dragPointerId;
    private POINT _dragStartCursor;
    private PointInt32 _dragStartWindowPos;
    private UIElement? _dragCaptureElement;
    private RectInt32 _expandedBounds;

    public event Action? HiddenByUser;

    public WallpaperConfigWindow(WallpaperConfigStore store)
    {
        _store = store;
        Title = UiText.Get("WallArchivist · 壁纸配置");

        _hwnd = WindowNative.GetWindowHandle(this);
        _presenter = OverlappedPresenter.Create();
        _presenter.IsMinimizable = false;
        _presenter.IsMaximizable = false;
        _presenter.IsResizable = true;
        _presenter.IsAlwaysOnTop = true;
        _presenter.SetBorderAndTitleBar(true, false);
        AppWindow.SetPresenter(_presenter);
        AppWindow.IsShownInSwitchers = true;

        WindowMaterialHelper.ApplySharedIcon(this, App.AppIconPath);


        _panelHost = new Border();
        _expandedTopScrim = new Border
        {
            Height = 40,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(9, 9, 0, 0),
            IsHitTestVisible = false
        };
        var expandedHost = new Grid();
        expandedHost.Children.Add(_expandedTopScrim);
        expandedHost.Children.Add(_panelHost);
        _expandedFrame = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            BorderBrush = _expandedRimBrush,
            Background = new SolidColorBrush(Colors.Transparent),
            Child = expandedHost
        };

        // Compact rounded-rectangle title bar shown when manually collapsed (not a pill).
        var barGrid = new Grid { ColumnSpacing = 8, Padding = new Thickness(12, 8, 8, 8) };
        barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var barIcon = new FontIcon
        {
            Glyph = "\uE9E9",
            FontSize = 14,
            Foreground = _barForegroundBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        barGrid.Children.Add(barIcon);

        _collapsedTitleText = new TextBlock
        {
            Text = UiText.Get("壁纸配置"),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = _barForegroundBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(_collapsedTitleText, FontNumeralAlignment.Tabular);
        Grid.SetColumn(_collapsedTitleText, 1);
        barGrid.Children.Add(_collapsedTitleText);

        _expandButton = new Button
        {
            Width = 30,
            Height = 30,
            MinWidth = 30,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            Foreground = _barForegroundBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Content = new FontIcon { Glyph = "\uE740", FontSize = 12 }
        };
        if (Application.Current?.Resources.TryGetValue("GlassGhostButtonStyle", out var ghostObj) == true && ghostObj is Style ghostStyle)
            _expandButton.Style = ghostStyle;
        ToolTipService.SetToolTip(_expandButton, UiText.Get("展开配置窗口"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_expandButton, UiText.Get("展开配置窗口"));
        _expandButton.Click += ExpandButton_Click;
        Grid.SetColumn(_expandButton, 2);
        barGrid.Children.Add(_expandButton);

        _collapsedBar = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = _barBorderBrush,
            Background = _barBackgroundBrush,
            Visibility = Visibility.Collapsed,
            Child = barGrid
        };
        _collapsedBar.PointerPressed += CollapsedBar_PointerPressed;
        _collapsedBar.PointerMoved += Drag_PointerMoved;
        _collapsedBar.PointerReleased += Drag_PointerReleased;
        _collapsedBar.PointerCaptureLost += Drag_PointerCaptureLost;
        _collapsedBar.PointerCanceled += Drag_PointerCanceled;
        _collapsedBar.DoubleTapped += CollapsedBar_DoubleTapped;

        _root = new Grid();
        _root.Loaded += OnRootLoaded;
        _root.KeyDown += OnRootKeyDown;
        Activated += OnWindowActivated;
        _root.Children.Add(_expandedFrame);
        _root.Children.Add(_collapsedBar);
        Content = _root;

        var prefs = _store.GetPreferences();
        _opacity = prefs.SurfaceOpacity;
        if (prefs.Opacity != _opacity)
        {
            prefs.Opacity = _opacity;
            _store.SavePreferences(prefs);
        }
        _alwaysOnTop = prefs.AlwaysOnTop;
        _presenter.IsAlwaysOnTop = _alwaysOnTop;
        RestoreInitialBounds(prefs);

        ApplyThemeSurface();
        ThemeService.Active.ThemeChanged += OnThemeChanged;

        AppWindow.Changed += AppWindow_Changed;
        AppWindow.Closing += AppWindow_Closing;
        Closed += OnWindowClosed;
    }

    public bool HasAttachedPanel(WallpaperConfigPanel panel) => ReferenceEquals(_attachedPanel, panel);

    public void AttachPanel(WallpaperConfigPanel panel)
    {
        if (ReferenceEquals(_attachedPanel, panel)) return;
        DetachPanel();

        _attachedPanel = panel;
        _panelHost.Child = panel;
        var drag = panel.DragRegionElement;
        drag.PointerPressed += DragRegion_PointerPressed;
        drag.PointerMoved += Drag_PointerMoved;
        drag.PointerReleased += Drag_PointerReleased;
        drag.PointerCaptureLost += Drag_PointerCaptureLost;
        drag.PointerCanceled += Drag_PointerCanceled;
        panel.CollapseRequested += CollapseToBar;
        panel.WallpaperLoaded += Panel_WallpaperLoaded;
        panel.PeekChanged += SetPeek;
        UpdateCollapsedTitle(panel.CurrentTitle);
    }

    public void DetachPanel()
    {
        if (_attachedPanel is null) return;
        EndDrag(null);
        var drag = _attachedPanel.DragRegionElement;
        drag.PointerPressed -= DragRegion_PointerPressed;
        drag.PointerMoved -= Drag_PointerMoved;
        drag.PointerReleased -= Drag_PointerReleased;
        drag.PointerCaptureLost -= Drag_PointerCaptureLost;
        drag.PointerCanceled -= Drag_PointerCanceled;
        _attachedPanel.CollapseRequested -= CollapseToBar;
        _attachedPanel.EndPeek();
        _attachedPanel.PeekChanged -= SetPeek;
        _attachedPanel.WallpaperLoaded -= Panel_WallpaperLoaded;
        _panelHost.Child = null;
        _attachedPanel = null;
    }

    public void ShowAndFocus()
    {
        if (!_isVisibleForTrim)
        {
            _isVisibleForTrim = true;
            MemoryTrimHelper.RegisterWindowOpened();
        }
        ExpandIfCollapsed(showAfter: false);
        if (_expandedBounds.Width >= 260 && _expandedBounds.Height >= 260)
        {
            var clamped = ClampToWorkArea(_expandedBounds);
            if (clamped.X != _expandedBounds.X || clamped.Y != _expandedBounds.Y
                || clamped.Width != _expandedBounds.Width || clamped.Height != _expandedBounds.Height)
            {
                _expandedBounds = clamped;
                _suppressBoundsSave = true;
                try { AppWindow.MoveAndResize(_expandedBounds); }
                finally { _suppressBoundsSave = false; }
            }
        }
        _presenter.IsAlwaysOnTop = _alwaysOnTop;
        if (IsIconic(_hwnd))
            _ = ShowWindow(_hwnd, SwRestore);
        AppWindow.Show();
        _lastThemeSignature = null;
        ApplyThemeSurface();
        _attachedPanel?.OnHostWindowShown();
        nint insertAfter = _alwaysOnTop ? HwndTopMost : HwndTop;
        _ = SetWindowPos(_hwnd, insertAfter, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpShowWindow);
        _ = SetForegroundWindow(_hwnd);
        Activate();
    }

    public void HideWindow()
    {
        EndDrag(null);
        SetPeek(null);
        ExpandIfCollapsed(showAfter: false);
        SaveBoundsToStore();
        _attachedPanel?.OnHostWindowHidden();
        _shadowsSynced = false;
        _textShadowHelper?.Clear();
        WindowMaterialHelper.SuspendForHide(this);
        _lastThemeSignature = null;
        AppWindow.Hide();
        if (_isVisibleForTrim)
        {
            _isVisibleForTrim = false;
            MemoryTrimHelper.RegisterWindowClosed(compactLoh: true);
        }
    }

    public void SetOpacity(double opacity)
    {
        if (!double.IsFinite(opacity)) return;
        _opacity = Math.Clamp(opacity, 0.0, 1.0);
        // Debounce disk write while dragging opacity slider so transparency stays 60fps
        if (_opacitySaveTimer is null)
        {
            _opacitySaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            _opacitySaveTimer.Tick += OpacitySaveTimer_Tick;
        }
        _opacitySaveTimer.Stop();
        _opacitySaveTimer.Start();
    }

    private void OpacitySaveTimer_Tick(object? sender, object e) => FlushOpacitySave();

    private void FlushOpacitySave()
    {
        if (_opacitySaveTimer is null) return;
        bool pending = _opacitySaveTimer.IsEnabled;
        _opacitySaveTimer.Stop();
        if (!pending) return;
        var prefs = _store.GetPreferences();
        prefs.Opacity = _opacity;
        _store.SavePreferences(prefs);
    }

    public void SetAlwaysOnTop(bool enabled)
    {
        _alwaysOnTop = enabled;
        _presenter.IsAlwaysOnTop = enabled;
        var prefs = _store.GetPreferences();
        prefs.AlwaysOnTop = enabled;
        _store.SavePreferences(prefs);
    }

    public void Shutdown()
    {
        _isClosingForShutdown = true;
        CleanupOnClose();
        try { Close(); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args) => CleanupOnClose();

    private void CleanupOnClose()
    {
        if (_isCleanedUp) return;
        _isCleanedUp = true;
        EndDrag(null);
        if (_opacitySaveTimer is not null)
        {
            FlushOpacitySave();
            _opacitySaveTimer.Tick -= OpacitySaveTimer_Tick;
            _opacitySaveTimer = null;
        }
        _expandButton.Click -= ExpandButton_Click;
        _root.Loaded -= OnRootLoaded;
        _root.KeyDown -= OnRootKeyDown;
        Activated -= OnWindowActivated;
        HiddenByUser = null;
        _collapsedBar.PointerPressed -= CollapsedBar_PointerPressed;
        _collapsedBar.PointerMoved -= Drag_PointerMoved;
        _collapsedBar.PointerReleased -= Drag_PointerReleased;
        _collapsedBar.PointerCaptureLost -= Drag_PointerCaptureLost;
        _collapsedBar.PointerCanceled -= Drag_PointerCanceled;
        _collapsedBar.DoubleTapped -= CollapsedBar_DoubleTapped;
        ThemeService.Active.ThemeChanged -= OnThemeChanged;
        AppWindow.Changed -= AppWindow_Changed;
        AppWindow.Closing -= AppWindow_Closing;
        Closed -= OnWindowClosed;
        DetachPanel();
        SetPeek(null);
        _shadowsSynced = false;
        _textShadowHelper?.Dispose();
        _textShadowHelper = null;
        WindowMaterialHelper.Detach(this, ref _backdrop);
        _lastThemeSignature = null;
        if (_isVisibleForTrim)
        {
            _isVisibleForTrim = false;
            MemoryTrimHelper.RegisterWindowClosed(compactLoh: true);
        }
    }

    private void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_isCleanedUp) return;
        if (e.Key == Windows.System.VirtualKey.F1)
        {
            e.Handled = true;
            _ = ShortcutHelpDialog.ShowAsync(_root.XamlRoot, "壁纸配置",
            [
                (UiText.Get("拖动滑块"), "实时调节壁纸滤镜、色彩与氛围"),
                (UiText.Get("Shift + 拖动"), "开启 0.1% 精细构图微调"),
                ("Esc", "结束原图对比预览"),
                ("F1", "打开本快捷键一览")
            ]);
            return;
        }
        if (_peeking && e.Key == Windows.System.VirtualKey.Escape)
        {
            _attachedPanel?.EndPeek();
            e.Handled = true;
        }
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs e)
    {
        if (_isCleanedUp) return;
        if (e.WindowActivationState == WindowActivationState.Deactivated)
        {
            EndDrag(null);
            if (_peeking) _attachedPanel?.EndPeek();
        }
    }

    private void Panel_WallpaperLoaded(string title, string _) => UpdateCollapsedTitle(title);

    private void UpdateCollapsedTitle(string title)
    {
        _collapsedTitleText.Text = string.IsNullOrWhiteSpace(title) ? UiText.Get("壁纸配置") : title;
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (_isCleanedUp) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isCleanedUp) return;
            if (!IsWindowVisible(_hwnd))
            {
                _lastThemeSignature = null;
                return;
            }
            ApplyThemeSurface();
        });
    }

    private void OnLiveGlassChanged()
    {
        if (_isCleanedUp || !IsWindowVisible(_hwnd)) return;
        _lastThemeSignature = null;
        ApplyThemeSurface();
    }

    private void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        if (_isCleanedUp) return;
        ApplyThemeSurface();
    }

    private void ApplyThemeSurface()
    {
        var theme = ThemeService.Active;
        var signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme, this);
        bool needsShadowSync = _root.XamlRoot is not null && !_shadowsSynced;
        if (_lastThemeSignature == signature && !needsShadowSync)
            return;

        WindowMaterialHelper.Sync(this, _root, ref _backdrop, OnLiveGlassChanged);
        signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme, this);
        _lastThemeSignature = signature;
        var palette = WindowMaterialHelper.ComputeSurfacePalette(signature);
        var (rimTop, rimMid, rimBottom) = GlassControlTokens.ComputeSpecularRimStops(palette, theme.IsHighContrast);
        SetGradientStopColor(_expandedRimBrush.GradientStops[0], WindowMaterialHelper.ToWinUiColor(rimTop));
        SetGradientStopColor(_expandedRimBrush.GradientStops[1], WindowMaterialHelper.ToWinUiColor(rimMid));
        SetGradientStopColor(_expandedRimBrush.GradientStops[2], WindowMaterialHelper.ToWinUiColor(rimBottom));
        WindowMaterialHelper.SetBrushColor(_barBackgroundBrush, palette.PillBackground);
        WindowMaterialHelper.SetBrushColor(_barBorderBrush, palette.PillBorder);
        WindowMaterialHelper.SetBrushColor(_barForegroundBrush, palette.TextPrimary);
        _collapsedBar.BorderBrush = WindowMaterialHelper.UpdateGlassRimBrush(
            ref _collapsedRimBrush,
            palette.IsTranslucent,
            palette.IsLight,
            _barBorderBrush);
        _expandedTopScrim.Background = WindowMaterialHelper.UpdateAdaptiveTextScrimBrush(
            ref _topScrimBrush,
            palette);
        if (_root.XamlRoot is not null)
        {
            var readability = WindowMaterialHelper.ComputeSecondaryReadability(theme, palette);
            WindowMaterialHelper.ApplyReadabilityTextShadows(
                ref _textShadowHelper,
                _root,
                "WallpaperConfigTextShadowHost",
                readability,
                [_collapsedTitleText]);
            _shadowsSynced = true;
        }
        WindowMaterialHelper.ApplyTitleBarColors(this, WindowMaterialHelper.ToWinUiColor(palette.TextPrimary));
        _attachedPanel?.NotifyHostMaterialChanged();
    }

    private static LinearGradientBrush CreateExpandedRimBrush()
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        brush.GradientStops.Add(new GradientStop { Offset = 0.0, Color = Color.FromArgb(99, 255, 255, 255) });
        brush.GradientStops.Add(new GradientStop { Offset = 0.5, Color = Color.FromArgb(62, 255, 255, 255) });
        brush.GradientStops.Add(new GradientStop { Offset = 1.0, Color = Color.FromArgb(34, 255, 255, 255) });
        return brush;
    }

    private static void SetGradientStopColor(GradientStop stop, Color color)
    {
        if (stop.Color != color)
            stop.Color = color;
    }

    private void RestoreInitialBounds(WallpaperConfigWindowPreferences prefs)
    {
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        var work = area.WorkArea;
        double scale = WindowScale();
        int maxW = Math.Max(200, work.Width - 32);
        int maxH = Math.Max(200, work.Height - 32);
        int minW = Math.Min((int)Math.Round(360 * scale), maxW);
        int minH = Math.Min((int)Math.Round(480 * scale), maxH);
        int width = Math.Clamp((int)Math.Round(prefs.WindowWidth * scale), minW, maxW);
        int height = Math.Clamp((int)Math.Round(prefs.WindowHeight * scale), minH, maxH);

        int x = prefs.WindowX != int.MinValue
            ? prefs.WindowX
            : work.X + work.Width - width - (int)Math.Round(24 * scale);
        int y = prefs.WindowY != int.MinValue
            ? prefs.WindowY
            : work.Y + (work.Height - height) / 2;

        _expandedBounds = ClampToWorkArea(new RectInt32(x, y, width, height));
        _suppressBoundsSave = true;
        try { AppWindow.MoveAndResize(_expandedBounds); }
        finally { _suppressBoundsSave = false; }
    }

    private void DragRegion_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not UIElement source) return;
        if (!e.GetCurrentPoint(_root).Properties.IsLeftButtonPressed) return;
        if (IsInteractiveControl(e.OriginalSource as DependencyObject)) return;
        StartDrag(source, e);
    }

    private void CollapsedBar_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(_root).Properties.IsLeftButtonPressed) return;
        if (IsInteractiveControl(e.OriginalSource as DependencyObject)) return;
        StartDrag(_collapsedBar, e);
    }

    private void CollapsedBar_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (IsInteractiveControl(e.OriginalSource as DependencyObject)) return;
        if (_suppressNextDoubleTap)
        {
            _suppressNextDoubleTap = false;
            return;
        }
        ExpandIfCollapsed();
        e.Handled = true;
    }

    private void ExpandButton_Click(object sender, RoutedEventArgs e) => ExpandIfCollapsed();

    private void StartDrag(UIElement source, PointerRoutedEventArgs e)
    {
        EndDrag(null);
        if (!GetCursorPos(out var cursor)) return;
        _isDragging = true;
        _dragMoved = false;
        _suppressNextDoubleTap = false;
        _dragPointerId = e.Pointer.PointerId;
        _dragStartCursor = cursor;
        _dragStartWindowPos = AppWindow.Position;
        _dragCaptureElement = source;
        source.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void Drag_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging || e.Pointer.PointerId != _dragPointerId) return;
        if ((GetAsyncKeyState(VkLButton) & 0x8000) == 0)
        {
            EndDrag(e.Pointer);
            return;
        }
        if (!GetCursorPos(out var cursor)) return;
        int dx = cursor.X - _dragStartCursor.X;
        int dy = cursor.Y - _dragStartCursor.Y;
        if (!_dragMoved && Math.Abs(dx) + Math.Abs(dy) < DragThresholdPx) return;
        _dragMoved = true;
        _suppressNextDoubleTap = true;
        AppWindow.Move(new PointInt32(_dragStartWindowPos.X + dx, _dragStartWindowPos.Y + dy));
        e.Handled = true;
    }

    private void Drag_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging || e.Pointer.PointerId != _dragPointerId) return;
        EndDrag(e.Pointer);
        e.Handled = true;
    }

    private void Drag_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_isDragging && e.Pointer.PointerId == _dragPointerId)
            EndDrag(null);
    }

    private void Drag_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_isDragging && e.Pointer.PointerId == _dragPointerId)
            EndDrag(e.Pointer);
    }

    private void EndDrag(Pointer? pointer)
    {
        var captured = _dragCaptureElement;
        _isDragging = false;
        _dragMoved = false;
        _dragCaptureElement = null;
        if (captured is not null && pointer is not null)
        {
            try { captured.ReleasePointerCapture(pointer); }
            catch (Exception ex) when (ex is InvalidOperationException or COMException) { }
        }
        else if (captured is not null)
        {
            try { captured.ReleasePointerCaptures(); }
            catch (Exception ex) when (ex is InvalidOperationException or COMException) { }
        }
    }

    private static bool IsInteractiveControl(DependencyObject? source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is ButtonBase or TextBox or StudioScrubberBar or ToggleTileCard or NumericScrubPill or SegmentedIconStrip or ColorTintPad2D or ComboBox or ToggleSwitch or RangeBase or Thumb)
                return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private void CollapseToBar()
    {
        if (_isCollapsed) return;
        EndDrag(null);
        SetPeek(null);
        _isCollapsed = true;
        _suppressNextDoubleTap = false;

        var pos = AppWindow.Position;
        var size = AppWindow.Size;
        if (size.Width >= 260 && size.Height >= 260)
            _expandedBounds = new RectInt32(pos.X, pos.Y, size.Width, size.Height);

        double scale = WindowScale();
        int barW = (int)Math.Round(CollapsedBarWidthDip * scale);
        int barH = (int)Math.Round(CollapsedBarHeightDip * scale);

        var area = DisplayArea.GetFromRect(_expandedBounds, DisplayAreaFallback.Nearest);
        var work = area.WorkArea;
        bool anchorRight = (_expandedBounds.X + _expandedBounds.Width / 2) >= (work.X + work.Width / 2);

        int barX = anchorRight ? _expandedBounds.X + _expandedBounds.Width - barW : _expandedBounds.X;
        int barY = _expandedBounds.Y;
        var barBounds = ClampToWorkArea(new RectInt32(barX, barY, barW, barH));

        _attachedPanel?.SetFloatingCollapsed(true);
        _expandedFrame.Visibility = Visibility.Collapsed;
        _collapsedBar.Visibility = Visibility.Visible;

        _suppressBoundsSave = true;
        try
        {
            _presenter.IsResizable = false;
            _presenter.SetBorderAndTitleBar(false, false);
            int roundPref = DwmwcpRound;
            _ = DwmSetWindowAttribute(_hwnd, DwmWindowCornerPreference, ref roundPref, sizeof(int));
            AppWindow.MoveAndResize(barBounds);
            // Compensate any residual non-client frame height/width so the full 220x48 DIP bar never clips text.
            if (GetWindowRect(_hwnd, out var wr) && GetClientRect(_hwnd, out var cr))
            {
                int extraW = Math.Max(0, (wr.Right - wr.Left) - cr.Right);
                int extraH = Math.Max(0, (wr.Bottom - wr.Top) - cr.Bottom);
                if (extraW > 0 || extraH > 0)
                    AppWindow.MoveAndResize(ClampToWorkArea(new RectInt32(barBounds.X, barBounds.Y, barW + extraW, barH + extraH)));
            }
        }
        finally { _suppressBoundsSave = false; }
    }

    private void ExpandIfCollapsed(bool showAfter = true)
    {
        if (!_isCollapsed) return;
        EndDrag(null);
        _isCollapsed = false;
        _suppressNextDoubleTap = false;

        // If user dragged the collapsed bar, anchor the expanded window to the bar's new corner.
        var barPos = AppWindow.Position;
        var barSize = AppWindow.Size;
        var area = DisplayArea.GetFromRect(new RectInt32(barPos.X, barPos.Y, barSize.Width, barSize.Height), DisplayAreaFallback.Nearest);
        var work = area.WorkArea;
        bool anchorRight = (barPos.X + barSize.Width / 2) >= (work.X + work.Width / 2);

        int newX = anchorRight ? barPos.X + barSize.Width - _expandedBounds.Width : barPos.X;
        int newY = barPos.Y;
        _expandedBounds = ClampToWorkArea(new RectInt32(newX, newY, _expandedBounds.Width, _expandedBounds.Height));

        _collapsedBar.Visibility = Visibility.Collapsed;
        _expandedFrame.Visibility = Visibility.Visible;
        _attachedPanel?.SetFloatingCollapsed(false);

        _suppressBoundsSave = true;
        try
        {
            _presenter.SetBorderAndTitleBar(true, false);
            _presenter.IsResizable = true;
            AppWindow.MoveAndResize(_expandedBounds);
        }
        finally { _suppressBoundsSave = false; }

        if (showAfter) AppWindow.Show();
    }

    private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_suppressBoundsSave || _isCollapsed) return;
        if (!args.DidPositionChange && !args.DidSizeChange) return;
        if (_peeking) _attachedPanel?.EndPeek();
        var pos = sender.Position;
        var size = sender.Size;
        if (size.Width >= 260 && size.Height >= 260)
            _expandedBounds = new RectInt32(pos.X, pos.Y, size.Width, size.Height);
    }

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_isClosingForShutdown) return;
        args.Cancel = true;
        HideWindow();
        HiddenByUser?.Invoke();
    }

    private void SaveBoundsToStore()
    {
        double scale = WindowScale();
        if (_expandedBounds.Width < 260 || _expandedBounds.Height < 260) return;
        var prefs = _store.GetPreferences();
        prefs.Opacity = _opacity;
        prefs.WindowX = _expandedBounds.X;
        prefs.WindowY = _expandedBounds.Y;
        prefs.WindowWidth = (int)Math.Round(_expandedBounds.Width / scale);
        prefs.WindowHeight = (int)Math.Round(_expandedBounds.Height / scale);
        _store.SavePreferences(prefs);
    }

    private RectInt32 ClampToWorkArea(RectInt32 rect)
    {
        var area = DisplayArea.GetFromRect(rect, DisplayAreaFallback.Nearest);
        var work = area.WorkArea;
        int w = Math.Min(rect.Width, work.Width);
        int h = Math.Min(rect.Height, work.Height);
        int x = Math.Clamp(rect.X, work.X, work.X + Math.Max(0, work.Width - w));
        int y = Math.Clamp(rect.Y, work.Y, work.Y + Math.Max(0, work.Height - h));
        return new RectInt32(x, y, w, h);
    }

    // Clip the HWND, not the visual tree. Pointer capture, scroll offset and the bar's
    // coordinate system survive the transition. Only this app's library is cloaked.
    private void SetPeek(FrameworkElement? target)
    {
        if (target is null)
        {
            if (_cloakedMain != 0)
            {
                int off = 0;
                DwmSetWindowAttribute(_cloakedMain, DwmCloak, ref off, sizeof(int));
                _cloakedMain = 0;
            }
            if (_peeking) SetWindowRgn(_hwnd, 0, true);
            _peeking = false;
            return;
        }
        if (_peeking || _isCollapsed || target.XamlRoot is null || target.ActualWidth < 1 || target.ActualHeight < 1
            || !GetWindowRect(_hwnd, out var window)) return;
        POINT origin = default;
        if (!ClientToScreen(_hwnd, ref origin)) return;
        var bounds = target.TransformToVisual(_root).TransformBounds(
            new Windows.Foundation.Rect(0, 0, target.ActualWidth, target.ActualHeight));
        double scale = target.XamlRoot.RasterizationScale;
        if (!double.IsFinite(bounds.X + bounds.Y + bounds.Width + bounds.Height + scale)) return;
        int x = origin.X - window.Left + (int)Math.Round(bounds.X * scale);
        int y = origin.Y - window.Top + (int)Math.Round(bounds.Y * scale);
        int pad = (int)Math.Round(5 * scale);
        int radius = (int)Math.Round(22 * scale);
        nint region = CreateRoundRectRgn(x - pad, y - pad,
            x + (int)Math.Ceiling(bounds.Width * scale) + pad,
            y + (int)Math.Ceiling(bounds.Height * scale) + pad, radius, radius);
        if (region == 0) return;
        if (SetWindowRgn(_hwnd, region, true) == 0)
        {
            DeleteObject(region); // Windows takes ownership only on success.
            return;
        }
        _peeking = true;
        nint main = WindowNative.GetWindowHandle(App.Current.MainWindow);
        int on = 1;
        if (main != 0 && IsWindowVisible(main) && !IsIconic(main)
            && DwmGetWindowAttribute(main, DwmCloaked, out int existing, sizeof(int)) == 0 && existing == 0
            && DwmSetWindowAttribute(main, DwmCloak, ref on, sizeof(int)) == 0)
            _cloakedMain = main;
    }

    private double WindowScale()
    {
        uint dpi = GetDpiForWindow(_hwnd);
        return dpi > 0 ? dpi / 96.0 : 1.0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(nint hwnd, ref POINT point);
    [DllImport("gdi32.dll")]
    private static extern nint CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint handle);
    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(nint hwnd, nint region, bool redraw);
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hWnd);
}
