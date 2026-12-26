using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class CheckTestHelpers
{
    public static string? FindRepoRoot() => FindRepoDirectory("WallArchivist", "WallArchivist.csproj")?.FullName;

    public static DirectoryInfo? FindRepoDirectory(params string[] marker)
    {
        string relative = Path.Combine(marker);
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, relative)))
                return dir;
            dir = dir.Parent;
        }
        return null;
    }

    public static string RequireRepoRoot() =>
        FindRepoRoot() ?? throw new DirectoryNotFoundException("Could not locate WallArchivist repository root.");

    public static bool ThrowsInvalidData(Action action)
    {
        try { action(); return false; }
        catch (InvalidDataException) { return true; }
    }

    public static byte[] MakeSolid(int w, int h, byte r, byte g, byte b)
    {
        byte[] bgra = new byte[w * h * 4];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = b; bgra[i + 1] = g; bgra[i + 2] = r; bgra[i + 3] = 255;
        }
        return bgra;
    }

    public static byte[] EncodeBmp24(byte[] bgra, int w, int h)
    {
        int rowStride = ((w * 3 + 3) / 4) * 4;
        int pixelBytes = rowStride * h;
        var bmp = new byte[54 + pixelBytes];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BitConverter.TryWriteBytes(bmp.AsSpan(2, 4), bmp.Length);
        BitConverter.TryWriteBytes(bmp.AsSpan(10, 4), 54);
        BitConverter.TryWriteBytes(bmp.AsSpan(14, 4), 40);
        BitConverter.TryWriteBytes(bmp.AsSpan(18, 4), w);
        BitConverter.TryWriteBytes(bmp.AsSpan(22, 4), h);
        BitConverter.TryWriteBytes(bmp.AsSpan(26, 2), (ushort)1);
        BitConverter.TryWriteBytes(bmp.AsSpan(28, 2), (ushort)24);
        BitConverter.TryWriteBytes(bmp.AsSpan(34, 4), pixelBytes);
        for (int y = 0; y < h; y++)
        {
            int srcY = h - 1 - y;
            int dstRow = 54 + y * rowStride;
            for (int x = 0; x < w; x++)
            {
                int so = (srcY * w + x) * 4;
                int doff = dstRow + x * 3;
                bmp[doff] = bgra[so];
                bmp[doff + 1] = bgra[so + 1];
                bmp[doff + 2] = bgra[so + 2];
            }
        }
        return bmp;
    }
}
