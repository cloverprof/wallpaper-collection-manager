using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace WallArchivist.Services;

/// <summary>
/// Opens local wallpaper/export folders through the user's configured default Shell file manager
/// (e.g. Rusty Files, Files, Directory Opus, or Windows Explorer) without hardcoding explorer.exe.
/// </summary>
internal static class ShellOpenHelper
{
    internal static bool TryOpenFolderOrSelectFile(string? path, out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(path)) return false;

        try
        {
            string? directory = Directory.Exists(path)
                ? path
                : Path.GetDirectoryName(path);

            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                return false;

            Process.Start(new ProcessStartInfo
            {
                FileName = directory,
                UseShellExecute = true
            });
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            errorMessage = ex.Message;
            Debug.WriteLine($"ShellOpenHelper failed ({path}): {ex.Message}");
            return false;
        }
    }

    internal static bool TryOpenUrl(string? url, out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true
            });
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            errorMessage = ex.Message;
            Debug.WriteLine($"ShellOpenHelper.TryOpenUrl failed ({uri.AbsoluteUri}): {ex.Message}");
            return false;
        }
    }
}
