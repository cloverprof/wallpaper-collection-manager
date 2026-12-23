using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace WallArchivist.Services
{
    internal sealed record ExecutableIconBitmap(int Width, int Height, byte[] BgraPremultipliedPixels);

    internal static class ExecutableIconExtractor
    {
        public const int DefaultIconSize = 48;
        private const int MaxIconDimension = 256;
        private const uint BiRgb = 0;
        private const uint DibRgbColors = 0;
        private const uint ShgfiIcon = 0x000000100;
        private const uint ShgfiLargeIcon = 0x000000000;

        private static readonly string[] WallpaperEngineExeNames =
        [
            "wallpaper64.exe",
            "wallpaper32.exe",
            "launcher.exe"
        ];

        public static IReadOnlyList<string> GetWallpaperEngineIconCandidates(string? resolvedExecutablePath)
        {
            if (string.IsNullOrWhiteSpace(resolvedExecutablePath))
                return [];

            var candidates = new List<string>(WallpaperEngineExeNames.Length + 1);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void TryAdd(string? path)
            {
                if (string.IsNullOrWhiteSpace(path)) return;
                try
                {
                    string fullPath = Path.GetFullPath(path);
                    if (File.Exists(fullPath) && seen.Add(fullPath))
                        candidates.Add(fullPath);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    Debug.WriteLine($"Ignoring invalid WE icon candidate path: {ex.Message}");
                }
            }

            try
            {
                string? directory = Path.GetDirectoryName(resolvedExecutablePath);
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    foreach (string exeName in WallpaperEngineExeNames)
                        TryAdd(Path.Combine(directory, exeName));
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                Debug.WriteLine($"Ignoring invalid WE directory path: {ex.Message}");
            }

            TryAdd(resolvedExecutablePath);
            return candidates;
        }

        public static ExecutableIconBitmap? TryExtractWallpaperEngineIcon(
            string? resolvedExecutablePath,
            int targetSize = DefaultIconSize)
        {
            foreach (string candidate in GetWallpaperEngineIconCandidates(resolvedExecutablePath))
            {
                if (TryExtractIcon(candidate, targetSize) is { } bitmap)
                    return bitmap;
            }
            return null;
        }

        public static ExecutableIconBitmap? TryExtractIcon(
            string? executablePath,
            int targetSize = DefaultIconSize)
        {
            if (string.IsNullOrWhiteSpace(executablePath) || targetSize is < 1 or > MaxIconDimension)
                return null;

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(executablePath);
                if (!File.Exists(fullPath))
                    return null;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }

            try
            {
                if (TryExtractWithPrivateExtractIcons(fullPath, targetSize) is { } extracted)
                    return extracted;

                if (IsExecutableFile(fullPath))
                    return TryExtractWithShellInfo(fullPath);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Debug.WriteLine($"Failed to extract icon from '{fullPath}': {ex.Message}");
            }

            return null;
        }

        internal static bool HasVisiblePixels(ReadOnlySpan<byte> bgraPixels)
        {
            for (int i = 3; i < bgraPixels.Length; i += 4)
            {
                if (bgraPixels[i] != 0)
                    return true;
            }
            return false;
        }

        internal static bool NormalizeToPremultipliedBgra(byte[] bgraPixels, byte[]? andMaskBgra = null)
        {
            if (bgraPixels.Length == 0 || (bgraPixels.Length & 3) != 0)
                return false;

            if (HasVisiblePixels(bgraPixels))
            {
                for (int i = 0; i < bgraPixels.Length; i += 4)
                {
                    byte a = bgraPixels[i + 3];
                    if (a == 0)
                    {
                        bgraPixels[i] = 0;
                        bgraPixels[i + 1] = 0;
                        bgraPixels[i + 2] = 0;
                    }
                    else if (a < 255)
                    {
                        bgraPixels[i] = PremultiplyChannel(bgraPixels[i], a);
                        bgraPixels[i + 1] = PremultiplyChannel(bgraPixels[i + 1], a);
                        bgraPixels[i + 2] = PremultiplyChannel(bgraPixels[i + 2], a);
                    }
                }
                return true;
            }

            if (andMaskBgra is null || andMaskBgra.Length != bgraPixels.Length)
                return false;

            bool anyVisible = false;
            for (int i = 0; i < bgraPixels.Length; i += 4)
            {
                bool isOpaque = andMaskBgra[i] == 0 && andMaskBgra[i + 1] == 0 && andMaskBgra[i + 2] == 0;
                if (isOpaque)
                {
                    bgraPixels[i + 3] = 255;
                    anyVisible = true;
                }
                else
                {
                    bgraPixels[i] = 0;
                    bgraPixels[i + 1] = 0;
                    bgraPixels[i + 2] = 0;
                    bgraPixels[i + 3] = 0;
                }
            }
            return anyVisible;
        }

        private static byte PremultiplyChannel(byte channel, byte alpha) =>
            (byte)((channel * alpha + 127) / 255);

        private static bool IsExecutableFile(string fullPath)
        {
            if (!string.Equals(Path.GetExtension(fullPath), ".exe", StringComparison.OrdinalIgnoreCase))
                return false;

            try
            {
                using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length < 2)
                    return false;
                return stream.ReadByte() == 'M' && stream.ReadByte() == 'Z';
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        private static ExecutableIconBitmap? TryExtractWithPrivateExtractIcons(string fullPath, int targetSize)
        {
            var icons = new IntPtr[1];
            var iconIds = new uint[1];
            uint count = PrivateExtractIconsW(fullPath, 0, targetSize, targetSize, icons, iconIds, 1, 0);
            IntPtr hIcon = icons[0];
            if (count == 0 || count == uint.MaxValue || hIcon == IntPtr.Zero)
                return null;

            try
            {
                return ExtractBitmapFromIcon(hIcon);
            }
            finally
            {
                DestroyIcon(hIcon);
            }
        }

        private static ExecutableIconBitmap? TryExtractWithShellInfo(string fullPath)
        {
            var info = new SHFILEINFO();
            IntPtr result = SHGetFileInfoW(
                fullPath,
                0,
                ref info,
                (uint)Marshal.SizeOf<SHFILEINFO>(),
                ShgfiIcon | ShgfiLargeIcon);
            if (result == IntPtr.Zero || info.hIcon == IntPtr.Zero)
                return null;

            try
            {
                return ExtractBitmapFromIcon(info.hIcon);
            }
            finally
            {
                DestroyIcon(info.hIcon);
            }
        }

        private static ExecutableIconBitmap? ExtractBitmapFromIcon(IntPtr hIcon)
        {
            ICONINFO iconInfo = default;
            IntPtr hdc = IntPtr.Zero;
            try
            {
                if (!GetIconInfo(hIcon, out iconInfo) || iconInfo.hbmColor == IntPtr.Zero)
                    return null;

                if (GetObjectW(iconInfo.hbmColor, Marshal.SizeOf<BITMAP>(), out BITMAP colorBitmap) == 0)
                    return null;

                int width = colorBitmap.bmWidth;
                int height = colorBitmap.bmHeight;
                if (width is <= 0 or > MaxIconDimension || height is <= 0 or > MaxIconDimension)
                    return null;

                hdc = GetDC(IntPtr.Zero);
                if (hdc == IntPtr.Zero)
                    return null;

                var bmi = CreateTopDownBgraBitmapInfo(width, height);
                var pixels = new byte[width * height * 4];
                if (GetDIBits(hdc, iconInfo.hbmColor, 0, (uint)height, pixels, ref bmi, DibRgbColors) != height)
                    return null;

                byte[]? andMask = null;
                if (!HasVisiblePixels(pixels) && iconInfo.hbmMask != IntPtr.Zero
                    && GetObjectW(iconInfo.hbmMask, Marshal.SizeOf<BITMAP>(), out BITMAP maskBitmap) != 0
                    && maskBitmap.bmWidth == width && maskBitmap.bmHeight == height)
                {
                    var maskBmi = CreateTopDownBgraBitmapInfo(width, height);
                    var maskBuffer = new byte[width * height * 4];
                    if (GetDIBits(hdc, iconInfo.hbmMask, 0, (uint)height, maskBuffer, ref maskBmi, DibRgbColors) == height)
                        andMask = maskBuffer;
                }

                if (!NormalizeToPremultipliedBgra(pixels, andMask))
                    return null;

                return new ExecutableIconBitmap(width, height, pixels);
            }
            finally
            {
                if (hdc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, hdc);
                if (iconInfo.hbmColor != IntPtr.Zero) DeleteObject(iconInfo.hbmColor);
                if (iconInfo.hbmMask != IntPtr.Zero) DeleteObject(iconInfo.hbmMask);
            }
        }

        private static BITMAPINFO CreateTopDownBgraBitmapInfo(int width, int height) => new()
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BiRgb
            }
        };

        [StructLayout(LayoutKind.Sequential)]
        private struct ICONINFO
        {
            [MarshalAs(UnmanagedType.Bool)]
            public bool fIcon;
            public int xHotspot;
            public int yHotspot;
            public IntPtr hbmMask;
            public IntPtr hbmColor;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAP
        {
            public int bmType;
            public int bmWidth;
            public int bmHeight;
            public int bmWidthBytes;
            public ushort bmPlanes;
            public ushort bmBitsPixel;
            public IntPtr bmBits;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFO
        {
            public BITMAPINFOHEADER bmiHeader;
            public uint bmiColors;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEINFO
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
            public string szTypeName;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint PrivateExtractIconsW(
            string szFileName,
            int nIconIndex,
            int cxIcon,
            int cyIcon,
            IntPtr[] phicon,
            uint[] piconid,
            uint nIcons,
            uint flags);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr SHGetFileInfoW(
            string pszPath,
            uint dwFileAttributes,
            ref SHFILEINFO psfi,
            uint cbFileInfo,
            uint uFlags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);

        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        private static extern int GetObjectW(IntPtr hgdiobj, int cbBuffer, out BITMAP lpvObject);

        [DllImport("gdi32.dll")]
        private static extern int GetDIBits(
            IntPtr hdc,
            IntPtr hbmp,
            uint uStartScan,
            uint cScanLines,
            byte[] lpvBits,
            ref BITMAPINFO lpbi,
            uint uUsage);
    }
}
