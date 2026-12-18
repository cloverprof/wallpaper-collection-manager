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
                case WM_LBUTTONDBLCLK:
                    _window?.DispatcherQueue.TryEnqueue(App.Current.OpenWindowedMode);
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

            // Add menu items
            const uint idSettings = 1;
            const uint idAbout = 2;
            const uint idExit = 3;
            const uint idWindow = 4;
            const uint idDock = 5;
            const uint idCloseDock = 6;

            AppendMenu(hMenu, MF_STRING, idWindow, UiText.Get("打开窗口"));
            bool dockEnabled = App.Current.IsDockEnabled;
            AppendMenu(hMenu, MF_STRING, idDock, dockEnabled ? UiText.Get("显示侧栏") : UiText.Get("开启侧栏"));
            AppendMenu(hMenu, MF_STRING | (dockEnabled ? 0 : MF_GRAYED), idCloseDock, UiText.Get("关闭侧栏"));
            AppendMenu(hMenu, MF_SEPARATOR, 0, null);
            AppendMenu(hMenu, MF_STRING, idSettings, UiText.Get("打开配置目录"));
            AppendMenu(hMenu, MF_STRING, idAbout, UiText.Get("关于"));
            AppendMenu(hMenu, MF_SEPARATOR, 0, null);
            AppendMenu(hMenu, MF_STRING, idExit, UiText.Get("退出"));

            // Set foreground window to ensure menu appears
            SetForegroundWindow(_windowHandle);

            // Show menu
            uint result = TrackPopupMenu(hMenu, TPM_RETURNCMD | TPM_NONOTIFY, pt.x, pt.y, 0, _windowHandle, IntPtr.Zero);

            // Process menu result
            System.Diagnostics.Debug.WriteLine($"Menu result: {result}");
            if (result == idWindow)
                _window?.DispatcherQueue.TryEnqueue(App.Current.OpenWindowedMode);
            else if (result == idDock)
                _window?.DispatcherQueue.TryEnqueue(App.Current.OpenDockMode);
            else if (result == idCloseDock)
                _window?.DispatcherQueue.TryEnqueue(App.Current.CloseDockMode);
            else if (result == idSettings)
            {
                ShowSettings();
            }
            else if (result == idAbout)
            {
                ShowAbout();
            }
            else if (result == idExit)
            {
                ExitApplication();
            }

            // Destroy menu
            DestroyMenu(hMenu);
        }

        private void ShowSettings()
        {
            try
            {
                System.Diagnostics.Debug.WriteLine("ShowSettings called");
                if (_window == null)
                {
                    System.Diagnostics.Debug.WriteLine("Window is null");
                    return;
                }

                // 在 UI 线程执行
                bool enqueued = _window.DispatcherQueue.TryEnqueue(() =>
                {
                    try
                    {
                        System.IO.Directory.CreateDirectory(LocalDataPaths.ProfileDirectory);
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = LocalDataPaths.ProfileDirectory, UseShellExecute = true
                        });
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Error showing settings dialog: {ex.Message}");
                    }
                });

                System.Diagnostics.Debug.WriteLine($"DispatcherQueue.TryEnqueue returned: {enqueued}");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error in ShowSettings: {ex.Message}");
            }
        }

        private void ShowAbout()
        {
            try
            {
                System.Diagnostics.Debug.WriteLine("ShowAbout called");
                if (_window == null)
                {
                    System.Diagnostics.Debug.WriteLine("Window is null");
                    return;
                }

                // 在 UI 线程执行
                bool enqueued = _window.DispatcherQueue.TryEnqueue(() =>
                {
                    try
                    {
                        // 使用简单的 Win32 MessageBox 作为临时解决方案
                        MessageBox(_windowHandle, UiText.Format($"{AppIdentity.Name} {AppIdentity.Version}\nWallpaper Engine 壁纸管理器\n\n基于 WallpaperDock（© 2026 SpacervalLam，MIT）"),
                            UiText.Format($"关于 {AppIdentity.Name}"), MB_OK | MB_ICONINFORMATION);
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Error showing about dialog: {ex.Message}");
                    }
                });

                System.Diagnostics.Debug.WriteLine($"DispatcherQueue.TryEnqueue returned: {enqueued}");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error in ShowAbout: {ex.Message}");
            }
        }

        private void ExitApplication()
        {
            try
            {
                if (_window != null)
                {
                    // Ensure we're on the UI thread
                    _window.DispatcherQueue.TryEnqueue(() =>
                    {
                        try
                        {
                            var app = App.Current as App;
                            app?.Cleanup();
                            Application.Current.Exit();
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Debug.WriteLine($"Error exiting application: {ex.Message}");
                        }
                    });
                }
            }
            catch (Exception ex)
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
                    if (_notifyIconData.hIcon != IntPtr.Zero)
                    {
                        DestroyIcon(_notifyIconData.hIcon);
                    }
                    RestoreWindowProc();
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
        private const uint WM_TRAYICON = 0x8000;
        private const uint WM_LBUTTONUP = 0x0202;
        private const uint WM_LBUTTONDBLCLK = 0x0203;
        private const uint WM_RBUTTONUP = 0x0205;
        private const int GWL_WNDPROC = -4;
        private const uint MF_STRING = 0x00000000;
        private const uint MF_GRAYED = 0x00000001;
        private const uint MF_SEPARATOR = 0x00000800;
        private const uint TPM_RETURNCMD = 0x00000100;
        private const uint TPM_NONOTIFY = 0x00000080;
        private const uint IMAGE_ICON = 1;
        private const uint LR_LOADFROMFILE = 0x0010;
        private const uint MB_OK = 0x00000000;
        private const uint MB_ICONINFORMATION = 0x00000040;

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
        private static extern int MessageBox(IntPtr hWnd, string lpText, string lpCaption, uint uType);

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
