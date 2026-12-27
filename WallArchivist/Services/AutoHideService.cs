using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using System;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Graphics;

namespace WallArchivist.Services
{
    public interface IAutoHideService
    {
        bool IsRunning { get; }
        void Initialize(Window window, Action<bool> setPreviewsPaused);
        void Start();
        void Stop();
    }

    public class AutoHideService : IAutoHideService
    {
        private static readonly TimeSpan CheckInterval = TimeSpan.FromMilliseconds(90);
        private const int HideDelayMs = 550;
        private const int ManualRevealMs = 3000;
        private const int EdgeDwellMs = 120;
        private const int EdgeWidthDips = 8;
        private const int BackgroundFullscreenCheckMs = 360;
        private const uint NearestMonitor = 2;
        private const int MdtEffectiveDpi = 0;
        private const double DefaultDockWidthDips = 360.0;
        private const int WindowStyle = -16;
        private const int CaptionStyle = 0x00C00000;

        private Window? _window;
        private nint _hwnd;
        private nint _monitor;
        private double _dockWidthDips = DefaultDockWidthDips;
        private int _dockWidth;
        private int _edgeWidth;
        private uint _lastDpi;
        private long _hideAfter;
        private long _nextFullscreenCheck;
        private long? _edgeHoverStarted;
        private Action<bool>? _setPreviewsPaused;
        private bool _previewsPaused;
        private DispatcherTimer? _timer;

        public bool IsRunning => _timer is not null;

        public void Initialize(Window window, Action<bool> setPreviewsPaused)
        {
            _window = window;
            _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            _monitor = MonitorFromWindow(_hwnd, NearestMonitor);
            uint initialDpi = QueryMonitorDpi();
            int initialPixels = window.AppWindow.Size.Width;
            _dockWidthDips = initialPixels > 0
                ? WindowPlacementMath.PixelsToDips(initialPixels, initialDpi)
                : DefaultDockWidthDips;
            _lastDpi = 0;
            RefreshDpiEdgeWidth();
            _hideAfter = Environment.TickCount64 + ManualRevealMs;
            _nextFullscreenCheck = 0;
            _edgeHoverStarted = null;
            _setPreviewsPaused = setPreviewsPaused;
            _previewsPaused = false;
        }

        public void Start()
        {
            if (_window is null || _timer is not null) return;
            _timer = new DispatcherTimer { Interval = CheckInterval };
            _timer.Tick += CheckPointer;
            _timer.Start();
        }

        public void Stop()
        {
            if (_timer is null) return;
            _timer.Stop();
            _timer.Tick -= CheckPointer;
            _timer = null;
        }

        private void CheckPointer(object? sender, object args)
        {
            if (_window is not { } window || !GetCursorPos(out var pointer) || !TryGetMonitor(out var monitor))
                return;

            uint previousDpi = _lastDpi;
            RefreshDpiEdgeWidth();
            bool dpiChanged = previousDpi != 0 && previousDpi != _lastDpi;
            var work = monitor.WorkArea;
            int width = Math.Min(_dockWidth, work.Right - work.Left);
            var dock = new Bounds { Left = work.Right - width, Top = work.Top, Right = work.Right, Bottom = work.Bottom };
            bool atEdge = pointer.X >= monitor.Screen.Right - _edgeWidth && pointer.X < monitor.Screen.Right
                && pointer.Y >= work.Top && pointer.Y < work.Bottom;
            long now = Environment.TickCount64;
            var appWindow = window.AppWindow;
            bool visible = IsWindowVisible(_hwnd) && !IsIconic(_hwnd);
            if (dpiChanged && visible && dock.Bottom > dock.Top)
                appWindow.MoveAndResize(new RectInt32(dock.Left, dock.Top, width, dock.Bottom - dock.Top));

            if (visible || atEdge || now >= _nextFullscreenCheck)
            {
                _nextFullscreenCheck = now + BackgroundFullscreenCheckMs;
                if (FullscreenIsInFront(monitor.Screen))
                {
                    if (visible) appWindow.Hide();
                    if (!_previewsPaused)
                    {
                        _previewsPaused = true;
                        _setPreviewsPaused?.Invoke(true);
                    }
                    _edgeHoverStarted = null;
                    return;
                }
            }

            if (visible)
            {
                if (atEdge || dock.Contains(pointer))
                {
                    _hideAfter = now + HideDelayMs;
                }
                else if (now >= _hideAfter && !(window.Content?.XamlRoot is { } root
                    && VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Count > 0))
                {
                    appWindow.Hide();
                    if (ThemeService.Active.Current.LowMemory && !_previewsPaused)
                    {
                        _previewsPaused = true;
                        _setPreviewsPaused?.Invoke(true);
                    }
                }
                _edgeHoverStarted = null;
                return;
            }

            if (!atEdge)
            {
                _edgeHoverStarted = null;
                return;
            }

            _edgeHoverStarted ??= now;
            if (now - _edgeHoverStarted.Value < EdgeDwellMs) return;

            // Use the anchored monitor's desktop coordinates so hiding never moves the dock onto another display.
            if (appWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
                presenter.Restore(false);
            appWindow.MoveAndResize(new RectInt32(dock.Left, dock.Top, width, dock.Bottom - dock.Top));
            if (_previewsPaused)
            {
                _previewsPaused = false;
                _setPreviewsPaused?.Invoke(false);
            }
            appWindow.Show(false);
            appWindow.MoveInZOrderAtTop();
            _edgeHoverStarted = null;
            _hideAfter = now + HideDelayMs;
        }

        private uint QueryMonitorDpi()
        {
            if (_monitor != 0)
            {
                try
                {
                    if (GetDpiForMonitor(_monitor, MdtEffectiveDpi, out uint dpiX, out _) == 0 && dpiX > 0)
                        return dpiX;
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
            }
            uint dpi = _hwnd != 0 ? GetDpiForWindow(_hwnd) : WindowPlacementMath.StandardDpi;
            return dpi > 0 ? dpi : WindowPlacementMath.StandardDpi;
        }

        private void RefreshDpiEdgeWidth()
        {
            uint dpi = QueryMonitorDpi();
            if (dpi == _lastDpi && _edgeWidth > 0 && _dockWidth > 0) return;
            _lastDpi = dpi;
            _edgeWidth = WindowPlacementMath.ScaleEdgeWidth(EdgeWidthDips, dpi);
            _dockWidth = WindowPlacementMath.ScaleDockWidth(_dockWidthDips, dpi, int.MaxValue);
        }

        private bool TryGetMonitor(out MonitorInfo monitor)
        {
            monitor = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfoW(_monitor, ref monitor)) return true;
            _monitor = MonitorFromWindow(_hwnd, NearestMonitor);
            _lastDpi = 0;
            RefreshDpiEdgeWidth();
            return GetMonitorInfoW(_monitor, ref monitor);
        }

        private bool FullscreenIsInFront(Bounds screen)
        {
            nint foreground = GetForegroundWindow();
            if (foreground == 0 || foreground == _hwnd || foreground == GetShellWindow()
                || !GetWindowRect(foreground, out var frame) || !frame.Covers(screen))
                return false;

            if ((GetWindowLongW(foreground, WindowStyle) & CaptionStyle) == CaptionStyle
                && !ClientCoversScreen(foreground, screen))
                return false;

            // Explorer may put a full-screen desktop host in the foreground when showing the desktop.
            var className = new StringBuilder(32);
            GetClassNameW(foreground, className, className.Capacity);
            return className.ToString() is not ("Progman" or "WorkerW");
        }

        private static bool ClientCoversScreen(nint window, Bounds screen)
        {
            if (!GetClientRect(window, out var client)) return false;
            var origin = new Point();
            if (!ClientToScreen(window, ref origin)) return false;
            var clientBounds = new Bounds
            {
                Left = origin.X,
                Top = origin.Y,
                Right = origin.X + client.Right,
                Bottom = origin.Y + client.Bottom
            };
            return clientBounds.Covers(screen);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Point
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Bounds
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;

            public readonly bool Contains(Point point) =>
                point.X >= Left && point.X < Right && point.Y >= Top && point.Y < Bottom;

            public readonly bool Covers(Bounds other) =>
                Left <= other.Left + 2 && Top <= other.Top + 2 && Right >= other.Right - 2 && Bottom >= other.Bottom - 2;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorInfo
        {
            public uint Size;
            public Bounds Screen;
            public Bounds WorkArea;
            public uint Flags;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetCursorPos(out Point point);

        [DllImport("user32.dll")]
        private static extern nint MonitorFromWindow(nint window, uint flags);

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(nint window);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(nint monitor, int dpiType, out uint dpiX, out uint dpiY);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(nint window);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsIconic(nint window);

        [DllImport("user32.dll")]
        private static extern nint GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern nint GetShellWindow();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(nint window, out Bounds bounds);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern int GetWindowLongW(nint window, int index);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetClientRect(nint window, out Bounds bounds);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ClientToScreen(nint window, ref Point point);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int GetClassNameW(nint window, StringBuilder className, int capacity);
    }
}
