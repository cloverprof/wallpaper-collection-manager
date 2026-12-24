using System;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using Windows.Graphics;
using Windows.UI;
using WinRT.Interop;

namespace WallArchivist.Views;

internal sealed class WallpaperConfigWindow : Window
{
    private const int DwmCloak = 13;
    private const int DwmCloaked = 14;
    private nint _cloakedMain;
    private bool _peeking;
    private const uint WmNcLButtonDown = 0x00A1;
    private const nint HtCaption = 2;
    private const int VkLButton = 0x01;
    private const int CollapseDelayMs = 850;
    private const int ExpandDwellMs = 110;
    private const int PillWidthDip = 164;
    private const int PillHeightDip = 38;

    private readonly WallpaperConfigStore _store;
    private readonly nint _hwnd;
    private readonly OverlappedPresenter _presenter;
    private readonly Grid _root;
    private readonly Border _expandedFrame;
    private readonly Border _panelHost;
    private readonly Border _collapsedPill;
    private readonly TextBlock _pillTitleText;
    private readonly SolidColorBrush _pillForegroundBrush = new(Colors.White);
    private readonly SolidColorBrush _expandedBorderBrush = new(Color.FromArgb(62, 255, 255, 255));
    private readonly SolidColorBrush _pillBackgroundBrush = new(Color.FromArgb(148, 16, 20, 30));
    private readonly SolidColorBrush _pillBorderBrush = new(Color.FromArgb(90, 255, 255, 255));
    private readonly DispatcherTimer _hoverTimer;
    private DispatcherTimer? _opacitySaveTimer;
    private SystemBackdrop? _backdrop;
    private SecondaryThemeSignature? _lastThemeSignature;

    private WallpaperConfigPanel? _attachedPanel;
    private double _opacity = 1.0;
    private bool _autoCollapse = false;
    private bool _alwaysOnTop = true;
    private bool _isCollapsed;
    private bool _isClosingForShutdown;
    private bool _isCleanedUp;
    private bool _suppressBoundsSave;
    private RectInt32 _expandedBounds;
    private long _outsideSince;
    private long _insidePillSince;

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

        try { AppWindow.SetIcon(App.AppIconPath); }
        catch (Exception ex) when (ex is System.IO.IOException or ArgumentException or COMException) { }


        _panelHost = new Border();
        _expandedFrame = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            BorderBrush = _expandedBorderBrush,
            Background = new SolidColorBrush(Colors.Transparent),
            Child = _panelHost
        };

        // Sleek translucent mini-pill shown when mouse leaves window
        var pillStack = new Grid { ColumnSpacing = 7, Padding = new Thickness(10, 0, 10, 0) };
        pillStack.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pillStack.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pillStack.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var pillIcon = new FontIcon
        {
            Glyph = "\uE9E9",
            FontSize = 13,
            Foreground = _pillForegroundBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        pillStack.Children.Add(pillIcon);

        _pillTitleText = new TextBlock
        {
            Text = UiText.Get("壁纸配置"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = _pillForegroundBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(_pillTitleText, 1);
        pillStack.Children.Add(_pillTitleText);

        var expandGlyph = new FontIcon
        {
            Glyph = "\uE740",
            FontSize = 12,
            Foreground = _pillForegroundBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(expandGlyph, 2);
        pillStack.Children.Add(expandGlyph);

        _collapsedPill = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = _pillBorderBrush,
            Background = _pillBackgroundBrush,
            Visibility = Visibility.Collapsed,
            Child = pillStack
        };
        _collapsedPill.PointerPressed += Pill_PointerPressed;
        _collapsedPill.Tapped += (_, _) => ExpandIfCollapsed();

        _root = new Grid();
        _root.KeyDown += (_, e) =>
        {
            if (_peeking && e.Key == Windows.System.VirtualKey.Escape)
            {
                _attachedPanel?.EndPeek();
                e.Handled = true;
            }
        };
        Activated += (_, e) =>
        {
            if (_peeking && e.WindowActivationState == WindowActivationState.Deactivated)
                _attachedPanel?.EndPeek();
        };
        _root.Children.Add(_expandedFrame);
        _root.Children.Add(_collapsedPill);
        Content = _root;

        var prefs = _store.GetPreferences();
        _opacity = prefs.SurfaceOpacity;
        if (prefs.Opacity != _opacity)
        {
            prefs.Opacity = _opacity;
            _store.SavePreferences(prefs);
        }
        _autoCollapse = prefs.AutoCollapse;
        _alwaysOnTop = prefs.AlwaysOnTop;
        _presenter.IsAlwaysOnTop = _alwaysOnTop;
        RestoreInitialBounds(prefs);

        ApplyThemeSurface();
        ThemeService.Active.ThemeChanged += OnThemeChanged;

        AppWindow.Changed += AppWindow_Changed;
        AppWindow.Closing += AppWindow_Closing;
        Closed += OnWindowClosed;

        _hoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        _hoverTimer.Tick += HoverTimer_Tick;
    }

    public bool HasAttachedPanel(WallpaperConfigPanel panel) => ReferenceEquals(_attachedPanel, panel);

    public void AttachPanel(WallpaperConfigPanel panel)
    {
        if (ReferenceEquals(_attachedPanel, panel)) return;
        DetachPanel();

        _attachedPanel = panel;
        _panelHost.Child = panel;
        panel.DragRegionElement.PointerPressed += DragRegion_PointerPressed;
        panel.WallpaperLoaded += Panel_WallpaperLoaded;
        panel.PeekChanged += SetPeek;
        UpdatePillTitle(panel.CurrentTitle);
    }

    public void DetachPanel()
    {
        if (_attachedPanel is null) return;
        _attachedPanel.DragRegionElement.PointerPressed -= DragRegion_PointerPressed;
        _attachedPanel.EndPeek();
        _attachedPanel.PeekChanged -= SetPeek;
        _attachedPanel.WallpaperLoaded -= Panel_WallpaperLoaded;
        _panelHost.Child = null;
        _attachedPanel = null;
    }

    public void ShowAndFocus()
    {
        ApplyThemeSurface();
        _attachedPanel?.OnHostWindowShown();
        ExpandIfCollapsed();
        AppWindow.Show();
        Activate();
        _outsideSince = 0;
        _insidePillSince = 0;
        if (!_hoverTimer.IsEnabled) _hoverTimer.Start();
    }

    public void HideWindow()
    {
        _hoverTimer.Stop();
        SetPeek(null);
        ExpandIfCollapsed(showAfter: false);
        SaveBoundsToStore();
        _attachedPanel?.OnHostWindowHidden();
        WindowMaterialHelper.Detach(this, ref _backdrop);
        _lastThemeSignature = null;
        AppWindow.Hide();
    }

    public void SetOpacity(double opacity)
    {
        if (!double.IsFinite(opacity)) return;
        _opacity = Math.Clamp(opacity, .94, 1.0);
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

    public void SetAutoCollapse(bool enabled)
    {
        _autoCollapse = enabled;
        if (!enabled) ExpandIfCollapsed();
        var prefs = _store.GetPreferences();
        prefs.AutoCollapse = enabled;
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
        _hoverTimer.Stop();
        _hoverTimer.Tick -= HoverTimer_Tick;
        if (_opacitySaveTimer is not null)
        {
            FlushOpacitySave();
            _opacitySaveTimer.Tick -= OpacitySaveTimer_Tick;
            _opacitySaveTimer = null;
        }
        ThemeService.Active.ThemeChanged -= OnThemeChanged;
        AppWindow.Changed -= AppWindow_Changed;
        AppWindow.Closing -= AppWindow_Closing;
        Closed -= OnWindowClosed;
        DetachPanel();
        SetPeek(null);
        WindowMaterialHelper.Detach(this, ref _backdrop);
        _lastThemeSignature = null;
    }

    private void Panel_WallpaperLoaded(string title, string _) => UpdatePillTitle(title);

    private void UpdatePillTitle(string title)
    {
        _pillTitleText.Text = string.IsNullOrWhiteSpace(title) ? UiText.Get("壁纸配置") : title;
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (!IsWindowVisible(_hwnd))
        {
            _lastThemeSignature = null;
            return;
        }
        ApplyThemeSurface();
    }

    private void OnLiveGlassChanged()
    {
        if (!IsWindowVisible(_hwnd)) return;
        ApplyThemeSurface();
    }

    private void ApplyThemeSurface()
    {
        var theme = ThemeService.Active;
        var signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme, this);
        if (_lastThemeSignature == signature)
            return;

        WindowMaterialHelper.Sync(this, _root, ref _backdrop, OnLiveGlassChanged);
        signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme, this);
        _lastThemeSignature = signature;
        var palette = WindowMaterialHelper.ComputeSurfacePalette(signature);
        WindowMaterialHelper.SetBrushColor(_expandedBorderBrush, palette.BorderHairline);
        WindowMaterialHelper.SetBrushColor(_pillBackgroundBrush, palette.PillBackground);
        WindowMaterialHelper.SetBrushColor(_pillBorderBrush, palette.PillBorder);
        WindowMaterialHelper.SetBrushColor(_pillForegroundBrush, palette.TextPrimary);
        WindowMaterialHelper.ApplyTitleBarColors(this, WindowMaterialHelper.ToWinUiColor(palette.TextPrimary));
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
        if (!e.GetCurrentPoint(_root).Properties.IsLeftButtonPressed) return;
        if (IsInteractiveControl(e.OriginalSource as DependencyObject)) return;
        BeginNativeDrag();
    }

    private void Pill_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(_root).Properties.IsLeftButtonPressed) return;
        BeginNativeDrag();
    }

    private void BeginNativeDrag()
    {
        ReleaseCapture();
        _ = SendMessage(_hwnd, WmNcLButtonDown, HtCaption, 0);
    }

    private static bool IsInteractiveControl(DependencyObject? source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is ButtonBase or TextBox or StudioScrubberBar or ComboBox or ToggleSwitch)
                return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private void HoverTimer_Tick(object? sender, object e)
    {
        if (!IsWindowVisible(_hwnd) || IsIconic(_hwnd)) return;
        if (_peeking) return;
        if (!_autoCollapse)
        {
            if (_isCollapsed) ExpandIfCollapsed();
            return;
        }
        if (!GetCursorPos(out var cursor) || !GetWindowRect(_hwnd, out var rect)) return;

        bool leftMouseDown = (GetAsyncKeyState(VkLButton) & 0x8000) != 0;
        if (leftMouseDown)
        {
            _outsideSince = 0;
            return;
        }

        // Keep expanded while any flyout / color picker / combo / dialog popup or interactive tour is open
        if (_attachedPanel?.IsTourActive == true
            || (_root.XamlRoot is { } root && VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Count > 0))
        {
            _outsideSince = 0;
            return;
        }

        const int margin = 12;
        bool cursorInside = cursor.X >= rect.Left - margin && cursor.X <= rect.Right + margin
            && cursor.Y >= rect.Top - margin && cursor.Y <= rect.Bottom + margin;
        long now = Environment.TickCount64;

        if (!_isCollapsed)
        {
            if (cursorInside)
            {
                _outsideSince = 0;
                return;
            }
            if (_outsideSince == 0)
            {
                _outsideSince = now;
                return;
            }
            if (now - _outsideSince >= CollapseDelayMs)
            {
                CollapseToPill();
            }
        }
        else
        {
            bool strictlyInsidePill = cursor.X >= rect.Left && cursor.X <= rect.Right
                && cursor.Y >= rect.Top && cursor.Y <= rect.Bottom;
            if (!strictlyInsidePill)
            {
                _insidePillSince = 0;
                return;
            }
            if (_insidePillSince == 0)
            {
                _insidePillSince = now;
                return;
            }
            if (now - _insidePillSince >= ExpandDwellMs)
            {
                ExpandIfCollapsed();
            }
        }
    }

    private void CollapseToPill()
    {
        if (_isCollapsed) return;
        _isCollapsed = true;
        _insidePillSince = 0;
        _outsideSince = 0;

        var pos = AppWindow.Position;
        var size = AppWindow.Size;
        if (size.Width >= 260 && size.Height >= 260)
            _expandedBounds = new RectInt32(pos.X, pos.Y, size.Width, size.Height);

        double scale = WindowScale();
        int pillW = (int)Math.Round(PillWidthDip * scale);
        int pillH = (int)Math.Round(PillHeightDip * scale);

        var area = DisplayArea.GetFromRect(_expandedBounds, DisplayAreaFallback.Nearest);
        var work = area.WorkArea;
        bool anchorRight = (_expandedBounds.X + _expandedBounds.Width / 2) >= (work.X + work.Width / 2);

        int pillX = anchorRight ? _expandedBounds.X + _expandedBounds.Width - pillW : _expandedBounds.X;
        int pillY = _expandedBounds.Y;
        var pillBounds = ClampToWorkArea(new RectInt32(pillX, pillY, pillW, pillH));

        _attachedPanel?.SetFloatingCollapsed(true);
        _expandedFrame.Visibility = Visibility.Collapsed;
        _collapsedPill.Visibility = Visibility.Visible;

        _suppressBoundsSave = true;
        try
        {
            _presenter.IsResizable = false;
            AppWindow.MoveAndResize(pillBounds);
        }
        finally { _suppressBoundsSave = false; }

    }

    private void ExpandIfCollapsed(bool showAfter = true)
    {
        if (!_isCollapsed) return;
        _isCollapsed = false;
        _outsideSince = 0;
        _insidePillSince = 0;

        // If user dragged the pill while collapsed, anchor expanded window to the pill's new position
        var pillPos = AppWindow.Position;
        var pillSize = AppWindow.Size;
        var area = DisplayArea.GetFromRect(new RectInt32(pillPos.X, pillPos.Y, pillSize.Width, pillSize.Height), DisplayAreaFallback.Nearest);
        var work = area.WorkArea;
        bool anchorRight = (pillPos.X + pillSize.Width / 2) >= (work.X + work.Width / 2);

        int newX = anchorRight ? pillPos.X + pillSize.Width - _expandedBounds.Width : pillPos.X;
        int newY = pillPos.Y;
        _expandedBounds = ClampToWorkArea(new RectInt32(newX, newY, _expandedBounds.Width, _expandedBounds.Height));

        _collapsedPill.Visibility = Visibility.Collapsed;
        _expandedFrame.Visibility = Visibility.Visible;
        _attachedPanel?.SetFloatingCollapsed(false);

        _suppressBoundsSave = true;
        try
        {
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
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern nint SendMessage(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hWnd);
}
