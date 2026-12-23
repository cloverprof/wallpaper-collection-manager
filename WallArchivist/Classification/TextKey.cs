using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace WallArchivist.Classification;

internal static partial class TextKey
{
    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string normalized;
        try { normalized = text.Normalize(NormalizationForm.FormKC).ToLowerInvariant(); }
        catch (ArgumentException) { normalized = text.ToLowerInvariant(); }
        if (OperatingSystem.IsWindows() && Han().IsMatch(normalized))
        {
            var buffer = new char[normalized.Length];
            int length = LCMapStringEx("zh-CN", 0x02000000, normalized, normalized.Length,
                buffer, buffer.Length, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (length > 0) normalized = new string(buffer, 0, length);
        }
        return Separators().Replace(normalized, " ").Trim();
    }

    // Latin words need boundaries. Han and kana names often touch other words in titles.
    public static bool ContainsTerm(string text, string term, bool wholeWords = false)
    {
        if (term.Length == 0) return false;
        for (int start = 0; start <= text.Length - term.Length;)
        {
            int at = text.IndexOf(term, start, StringComparison.Ordinal);
            if (at < 0) return false;
            int end = at + term.Length;
            if (HasBoundaries(text, at, end, term, wholeWords))
                return true;
            start = at + 1;
        }
        return false;
    }

    public static void CollectSpans(string text, string term, bool wholeWords, List<(int Start, int End)> output)
    {
        if (term.Length == 0) return;
        for (int start = 0; start <= text.Length - term.Length;)
        {
            int at = text.IndexOf(term, start, StringComparison.Ordinal);
            if (at < 0) return;
            int end = at + term.Length;
            if (HasBoundaries(text, at, end, term, wholeWords))
                output.Add((at, end));
            start = at + 1;
        }
    }

    private static bool HasBoundaries(string text, int at, int end, string term, bool wholeWords) =>
        (!IsWord(term[0], wholeWords) || at == 0 || !IsWord(text[at - 1], wholeWords))
        && (!IsWord(term[^1], wholeWords) || end == text.Length || !IsWord(text[end], wholeWords));

    private static bool IsWord(char value, bool wholeWords) =>
        wholeWords ? char.IsLetterOrDigit(value) : char.IsAsciiLetterOrDigit(value);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int LCMapStringEx(string locale, uint flags, string source, int sourceLength,
        [Out] char[] destination, int destinationLength, IntPtr version, IntPtr reserved, IntPtr handle);

    [GeneratedRegex("[\u3400-\u9fff]")]
    private static partial Regex Han();

    [GeneratedRegex(@"[^\p{L}\p{M}\p{N}]+")]
    private static partial Regex Separators();
}
