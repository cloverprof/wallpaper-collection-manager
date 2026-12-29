using System.Text;
using System.Xml.Linq;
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

    public static XDocument LoadXaml(string path) => XDocument.Load(path);

    public static XElement? FindXamlByName(XDocument doc, string xName) =>
        doc.Descendants().FirstOrDefault(el =>
            string.Equals(XamlAttr(el, "Name"), xName, StringComparison.Ordinal));

    public static XElement? FindXamlByKey(XDocument doc, string xKey) =>
        doc.Descendants().FirstOrDefault(el =>
            string.Equals(XamlAttr(el, "Key"), xKey, StringComparison.Ordinal));

    public static string? XamlAttr(XElement element, string localName) =>
        element.Attributes().FirstOrDefault(a =>
            string.Equals(a.Name.LocalName, localName, StringComparison.Ordinal))?.Value;

    public static string StripLineComments(string source)
    {
        var sb = new StringBuilder(source.Length);
        using var reader = new StringReader(source);
        while (reader.ReadLine() is { } line)
        {
            if (!line.TrimStart().StartsWith("//", StringComparison.Ordinal))
                sb.AppendLine(line);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Extracts the brace-balanced body of a C# method matching <paramref name="signatureMarker"/>
    /// regardless of declaration order, line endings, or indentation.
    /// </summary>
    public static string ExtractMethodBody(string source, string signatureMarker)
    {
        int start = source.IndexOf(signatureMarker, StringComparison.Ordinal);
        if (start < 0) return "";
        int openBrace = source.IndexOf('{', start);
        if (openBrace < 0) return "";

        int depth = 0;
        bool inString = false;
        bool inChar = false;
        bool inLineComment = false;
        bool inBlockComment = false;

        for (int i = openBrace; i < source.Length; i++)
        {
            char c = source[i];
            char next = i + 1 < source.Length ? source[i + 1] : '\0';

            if (inLineComment)
            {
                if (c == '\n') inLineComment = false;
                continue;
            }
            if (inBlockComment)
            {
                if (c == '*' && next == '/') { inBlockComment = false; i++; }
                continue;
            }
            if (inString)
            {
                if (c == '\\') { i++; continue; }
                if (c == '"') inString = false;
                continue;
            }
            if (inChar)
            {
                if (c == '\\') { i++; continue; }
                if (c == '\'') inChar = false;
                continue;
            }

            if (c == '/' && next == '/') { inLineComment = true; i++; continue; }
            if (c == '/' && next == '*') { inBlockComment = true; i++; continue; }
            if (c == '"') { inString = true; continue; }
            if (c == '\'') { inChar = true; continue; }

            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                    return source.Substring(openBrace, i - openBrace + 1);
            }
        }
        return "";
    }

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
