using Microsoft.UI.Xaml;
using System;
using System.Runtime.InteropServices;

namespace WallArchivist.Services
{
    public interface ITrayIconService
    {
        void Initialize(Window window);
        void Show();
        void Hide();
        void RefreshIcon();
        void UpdateStatus(TrayIconStatus status);
        void Dispose();
    }

    public enum TrayIconStatus
    {
        Normal,
        Background,
        Notification
    }

    public class TrayIconService : ITrayIconService, IDisposable
    {
        private Window? _window;
        private IntPtr _windowHandle;
        private uint _taskbarCreatedMessage;
        private bool _visible;
        private bool _disposed;
        private NOTIFYICONDATA _notifyIconData;
        private IntPtr _originalWndProc;
        private WndProcDelegate? _wndProcDelegate;

        public void Initialize(Window window)
        {
            _window = window;
            _windowHandle = WinRT.Interop.WindowNative.GetWindowHandle(window);
            _taskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");
            InitializeNotifyIcon();
            SubclassWindow();
        }

        private void InitializeNotifyIcon()
        {
            _notifyIconData = new NOTIFYICONDATA
            {
                cbSize = (uint)Marshal.SizeOf(typeof(NOTIFYICONDATA)),
                hWnd = _windowHandle,
                uID = 1,
                uFlags = NIF_ICON | NIF_TIP | NIF_MESSAGE | NIF_SHOWTIP,
                uCallbackMessage = WM_TRAYICON,
                szTip = AppIdentity.Name + "\0"
            };
        }

        private void SubclassWindow()
        {
            _wndProcDelegate = new WndProcDelegate(WndProc);
            _originalWndProc = SetWindowLongPtr(_windowHandle, GWL_WNDPROC, Marshal.GetFunctionPointerForDelegate(_wndProcDelegate));
        }

        private IntPtr WndProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam)
        {
            if (uMsg == WM_TRAYICON)
            {
                HandleTrayIconMessage(lParam);
            }
            else if (uMsg == _taskbarCreatedMessage)
            {
                // Recreate tray icon when taskbar is restarted
                if (_visible)
                {
                    AddTrayIcon();
                }
            }

            return CallWindowProc(_originalWndProc, hWnd, uMsg, wParam, lParam);
        }

        private void HandleTrayIconMessage(IntPtr lParam)
        {
            uint message = (uint)lParam;
            switch (message)
            {
                case WM_LBUTTONUP:
                    _window?.DispatcherQueue.TryEnqueue(App.Current.ToggleMainWindowVisibility);
                    break;
                case WM_RBUTTONUP:
                    ShowContextMenu();
                    break;
            }
        }

        private void ShowContextMenu()
        {
            // Get cursor position
            POINT pt;
            GetCursorPos(out pt);

            // Create popup menu
            IntPtr hMenu = CreatePopupMenu();
            if (hMenu == IntPtr.Zero) return;

            const uint idOpenWindow = 1;
            const uint idToggleDock = 2;
            const uint idRandomWallpaper = 3;
            const uint idToggleFx = 4;
            const uint idAutoStart = 5;
            const uint idExit = 6;

            bool dockEnabled = App.Current.IsDockEnabled;
            bool fxPaused = App.Current.IsDesktopFxPaused;
            bool autoStartEnabled = StartupRegistration.IsEnabled();

            AppendMenu(hMenu, MF_STRING, idOpenWindow, UiText.Get("打开主窗口"));
            AppendMenu(hMenu, MF_STRING | (dockEnabled ? MF_CHECKED : 0), idToggleDock, UiText.Get("切换贴边停靠"));
            AppendMenu(hMenu, MF_SEPARATOR, 0, null);
            bool canStepBack = App.Current.CanStepBackWallpaperFromTray();
            bool publicModeActive = App.Current.IsPublicModeActiveFromTray();
            const uint idPrevWallpaper = 1007;
            const uint idTogglePublicMode = 1008;
            AppendMenu(hMenu, MF_STRING, idRandomWallpaper, UiText.Get("随机换一张壁纸"));
            AppendMenu(hMenu, MF_STRING | (canStepBack ? 0u : 0x00000001u), idPrevWallpaper, UiText.Get("回到上一张壁纸"));
            AppendMenu(hMenu, MF_STRING | (publicModeActive ? MF_CHECKED : 0), idTogglePublicMode, UiText.Get("公共场合模式（仅全年龄）"));
            AppendMenu(hMenu, MF_STRING, idToggleFx, fxPaused ? UiText.Get("恢复桌面滤镜") : UiText.Get("暂停桌面滤镜"));
            AppendMenu(hMenu, MF_SEPARATOR, 0, null);
            AppendMenu(hMenu, MF_STRING | (autoStartEnabled ? MF_CHECKED : 0), idAutoStart, UiText.Get("开机自动启动"));
            AppendMenu(hMenu, MF_SEPARATOR, 0, null);
            AppendMenu(hMenu, MF_STRING, idExit, UiText.Format($"退出 {AppIdentity.Name}"));

            // Set foreground window to ensure menu appears and dismisses properly when clicking outside
            SetForegroundWindow(_windowHandle);

            uint result = TrackPopupMenu(hMenu, TPM_RETURNCMD | TPM_NONOTIFY, pt.x, pt.y, 0, _windowHandle, IntPtr.Zero);
            PostMessage(_windowHandle, WM_NULL, IntPtr.Zero, IntPtr.Zero);

            DestroyMenu(hMenu);

            if (result == idOpenWindow)
            {
                _window?.DispatcherQueue.TryEnqueue(App.Current.OpenWindowedMode);
            }
            else if (result == idToggleDock)
            {
                _window?.DispatcherQueue.TryEnqueue(App.Current.ToggleDockMode);
            }
            else if (result == idRandomWallpaper)
            {
                _window?.DispatcherQueue.TryEnqueue(App.Current.PickRandomWallpaperFromTray);
            }
            else if (result == idPrevWallpaper)
            {
                _window?.DispatcherQueue.TryEnqueue(App.Current.StepBackWallpaperFromTray);
            }
            else if (result == idTogglePublicMode)
            {
                _window?.DispatcherQueue.TryEnqueue(App.Current.TogglePublicModeFromTray);
            }
            else if (result == idToggleFx)
            {
                _window?.DispatcherQueue.TryEnqueue(() => _ = App.Current.ToggleDesktopFxPaused());
            }
            else if (result == idAutoStart)
            {
                bool target = !autoStartEnabled;
                _window?.DispatcherQueue.TryEnqueue(() =>
                {
                    if (!StartupRegistration.TrySetEnabled(target, out string? error) && !string.IsNullOrWhiteSpace(error))
                        System.Diagnostics.Debug.WriteLine($"Tray startup toggle failed: {error}");
                });
            }
            else if (result == idExit)
            {
                ExitApplication();
            }
        }

        private void ExitApplication()
        {
            try
            {
                _window?.DispatcherQueue.TryEnqueue(() =>
                {
                    try
                    {
                        App.Current.RequestExit();
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        System.Diagnostics.Debug.WriteLine($"Error exiting application: {ex.Message}");
                    }
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Error in ExitApplication: {ex.Message}");
            }
        }

        private void AddTrayIcon() => PublishIcon(NIM_ADD);

        public void RefreshIcon()
        {
            if (_visible && !_disposed) PublishIcon(NIM_MODIFY);
        }

        private void PublishIcon(uint action)
        {
            // The notification area follows the system DPI, even if our window is on another display.
            // Reload after TaskbarCreated as Explorer may have changed icon size.
            IntPtr previous = _notifyIconData.hIcon;
            IntPtr current = GetAppIcon();
            if (current != IntPtr.Zero)
            {
                _notifyIconData.hIcon = current;
                if (previous != IntPtr.Zero && previous != current)
                    DestroyIcon(previous);
            }
            Shell_NotifyIcon(action, ref _notifyIconData);
        }

        private static IntPtr GetAppIcon()
        {
            try
            {
                if (System.IO.File.Exists(App.AppIconPath))
                {
                    const int SM_CXSMICON = 49;
                    int size = Math.Max(16, GetSystemMetricsForDpi(SM_CXSMICON, GetDpiForSystem()));
                    IntPtr icon = LoadImage(IntPtr.Zero, App.AppIconPath, IMAGE_ICON, size, size, LR_LOADFROMFILE);
                    if (icon != IntPtr.Zero) return icon;
                }
                if (Environment.ProcessPath is { } exePath)
                    return ExtractIcon(IntPtr.Zero, exePath, 0);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error loading icon: {ex.Message}");
            }
            return IntPtr.Zero;
        }

        public void Show()
        {
            if (!_visible)
            {
                AddTrayIcon();
                _visible = true;
            }
        }

        public void Hide()
        {
            if (_visible)
            {
                Shell_NotifyIcon(NIM_DELETE, ref _notifyIconData);
                _visible = false;
            }
        }

        public void UpdateStatus(TrayIconStatus status)
        {
            if (!_visible) return;

            // Update icon based on status
            switch (status)
            {
                case TrayIconStatus.Normal:
                    break;
                case TrayIconStatus.Background:
                    // TODO: Add background status icon
                    break;
                case TrayIconStatus.Notification:
                    // TODO: Add notification status icon
                    break;
            }

            Shell_NotifyIcon(NIM_MODIFY, ref _notifyIconData);
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                if (disposing)
                {
                    Hide();
                    RestoreWindowProc();
                }

                if (_notifyIconData.hIcon != IntPtr.Zero)
                {
                    DestroyIcon(_notifyIconData.hIcon);
                    _notifyIconData.hIcon = IntPtr.Zero;
                }

                _disposed = true;
            }
        }

        private void RestoreWindowProc()
        {
            if (_originalWndProc != IntPtr.Zero)
            {
                SetWindowLongPtr(_windowHandle, GWL_WNDPROC, _originalWndProc);
                _originalWndProc = IntPtr.Zero;
            }
        }

        ~TrayIconService()
        {
            Dispose(false);
        }

        // Windows API constants
        private const uint NIM_ADD = 0x00000000;
        private const uint NIM_MODIFY = 0x00000001;
        private const uint NIM_DELETE = 0x00000002;
        private const uint NIF_ICON = 0x00000002;
        private const uint NIF_TIP = 0x00000004;
        private const uint NIF_MESSAGE = 0x00000001;
        private const uint NIF_SHOWTIP = 0x00000080;
        private const uint WM_NULL = 0x0000;
        private const uint WM_TRAYICON = 0x8000;
        private const uint WM_LBUTTONUP = 0x0202;
        private const uint WM_RBUTTONUP = 0x0205;
        private const int GWL_WNDPROC = -4;
        private const uint MF_STRING = 0x00000000;
        private const uint MF_CHECKED = 0x00000008;
        private const uint MF_SEPARATOR = 0x00000800;
        private const uint TPM_RETURNCMD = 0x00000100;
        private const uint TPM_NONOTIFY = 0x00000080;
        private const uint IMAGE_ICON = 1;
        private const uint LR_LOADFROMFILE = 0x0010;

        // Delegate for window procedure
        private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

        // Windows API functions
        [DllImport("shell32.dll", CharSet = CharSet.Auto)]
        private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA pnid);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern uint RegisterWindowMessage(string lpString);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForSystem();

        [DllImport("user32.dll")]
        private static extern int GetSystemMetricsForDpi(int index, uint dpi);

        [DllImport("shell32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr ExtractIcon(IntPtr hInst, string lpszFile, uint nIconIndex);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr CallWindowProc(IntPtr lpPrevWndFunc, IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr CreatePopupMenu();

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool AppendMenu(IntPtr hMenu, uint uFlags, uint uIDNewItem, string? lpNewItem);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern uint TrackPopupMenu(IntPtr hMenu, uint uFlags, int x, int y, int nReserved, IntPtr hWnd, IntPtr prcRect);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool DestroyMenu(IntPtr hMenu);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr LoadImage(IntPtr hInstance, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        // Structures
        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int x;
            public int y;
        }

        // NOTIFYICONDATA structure
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct NOTIFYICONDATA
        {
            public uint cbSize;
            public IntPtr hWnd;
            public uint uID;
            public uint uFlags;
            public uint uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szTip;
            public uint dwState;
            public uint dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string szInfo;
            public uint uTimeoutOrVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
            public string szInfoTitle;
            public uint dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }
    }
}
