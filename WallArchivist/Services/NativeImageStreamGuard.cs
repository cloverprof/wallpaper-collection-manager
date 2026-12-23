using System.IO;

namespace WallArchivist.Services;

/// <summary>
/// Pure-.NET path and size guards shared by native WinRT <c>IRandomAccessStream</c> helpers
/// so background WIC decode/encode sites never fall back to <c>FileStream.AsRandomAccessStream()</c>.
/// </summary>
internal static class NativeImageStreamGuard
{
    internal const ulong DefaultMaxImageBytes = 64UL * 1024 * 1024;
    internal const ulong PreviewMaxImageBytes = 32UL * 1024 * 1024;

    internal static bool IsReadableSize(ulong size, ulong maxBytes = DefaultMaxImageBytes) =>
        size > 0 && size <= maxBytes;

    internal static (string DirectoryPath, string FileName) ResolveWriteTarget(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Output path cannot be empty.", nameof(path));

        string resolved = Path.GetFullPath(path);
        string? directory = Path.GetDirectoryName(resolved);
        string fileName = Path.GetFileName(resolved);
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(fileName))
            throw new ArgumentException("Output path must include a directory and file name.", nameof(path));

        return (directory, fileName);
    }
}
