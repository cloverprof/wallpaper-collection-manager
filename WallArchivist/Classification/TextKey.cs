using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace WallArchivist.Classification;

internal static partial class TextKey
{
    private const uint LcmapSimplifiedChinese = 0x02000000;
    private const int StackSimplifyLimit = 256;

    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string normalized;
        try { normalized = text.Normalize(NormalizationForm.FormKC).ToLowerInvariant(); }
        catch (ArgumentException) { normalized = text.ToLowerInvariant(); }
        if (OperatingSystem.IsWindows() && ContainsHan(normalized))
        {
            var buffer = new char[normalized.Length];
            int length = LCMapStringEx("zh-CN", LcmapSimplifiedChinese,
                ref MemoryMarshal.GetReference(normalized.AsSpan()), normalized.Length,
                ref buffer[0], buffer.Length, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (length > 0) normalized = new string(buffer, 0, length);
        }
        normalized = FoldKanaAndFullwidth(normalized);
        return Separators().Replace(normalized, " ").Trim();
    }

    public static string CompactKey(string normalized) => normalized.Replace(" ", "");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static char FoldChar(char ch)
    {
        if (ch is >= '\uFF01' and <= '\uFF5E')
            ch = (char)(ch - 0xFEE0);
        else if (ch == '\u3000')
            ch = ' ';
        else if (ch is >= '\u30A1' and <= '\u30F6')
            ch = (char)(ch - 0x60);
        return ch is >= 'A' and <= 'Z' ? (char)(ch | 0x20) : char.ToLowerInvariant(ch);
    }

    private static string FoldKanaAndFullwidth(string text)
    {
        bool needsFold = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is (>= '\u30A1' and <= '\u30F6') or (>= '\uFF01' and <= '\uFF5E') or '\u3000')
            {
                needsFold = true;
                break;
            }
        }
        if (!needsFold) return text;
        return string.Create(text.Length, text, static (dst, src) =>
        {
            for (int i = 0; i < src.Length; i++)
                dst[i] = FoldChar(src[i]);
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ContainsHan(ReadOnlySpan<char> span)
    {
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] is >= '\u3400' and <= '\u9FFF')
                return true;
        }
        return false;
    }

    // Fast zero-P/Invoke match for already-normalized ClassificationIndex fields and normalized terms.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ContainsPreNormalized(string normalizedSource, string normalizedTerm, bool word = false)
    {
        if (normalizedSource.Length == 0 || normalizedTerm.Length == 0) return false;
        return word
            ? ContainsTerm(normalizedSource, normalizedTerm, wholeWords: false, StringComparison.Ordinal)
            : normalizedSource.Contains(normalizedTerm, StringComparison.Ordinal);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool HasCompactPunctuation(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (!char.IsLetterOrDigit(c) && !char.IsWhiteSpace(c))
                return true;
        }
        return false;
    }

    // Search already-normalized index fields first. For display strings fold fullwidth,
    // kana, Traditional Han (stackalloc zero-heap on <=256 chars), and inline punctuation
    // in place so local title matching never allocates per wallpaper on the hot path.
    public static bool ContainsNormalized(string? text, string term, bool word = false) =>
        ContainsNormalized(text, term, word, skipOrdinalFastCheck: false);

    internal static bool ContainsNormalized(string? text, string term, bool word, bool skipOrdinalFastCheck)
    {
        if (string.IsNullOrEmpty(text) || term.Length == 0) return false;
        if (!word && !skipOrdinalFastCheck && text.Contains(term, StringComparison.OrdinalIgnoreCase)) return true;

        ReadOnlySpan<char> source = text.AsSpan();
        ReadOnlySpan<char> needle = term.AsSpan();

        if (OperatingSystem.IsWindows() && ContainsHan(source) && ContainsHan(needle))
        {
            if (source.Length <= StackSimplifyLimit)
            {
                Span<char> simp = stackalloc char[source.Length];
                int len = LCMapStringEx("zh-CN", LcmapSimplifiedChinese,
                    ref MemoryMarshal.GetReference(source), source.Length,
                    ref MemoryMarshal.GetReference(simp), simp.Length,
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                return ContainsNormalizedCore(len > 0 ? simp[..len] : source, needle, word);
            }

            char[] rented = ArrayPool<char>.Shared.Rent(source.Length);
            try
            {
                int len = LCMapStringEx("zh-CN", LcmapSimplifiedChinese,
                    ref MemoryMarshal.GetReference(source), source.Length,
                    ref rented[0], source.Length,
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                return ContainsNormalizedCore(len > 0 ? rented.AsSpan(0, len) : source, needle, word);
            }
            finally
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }

        return ContainsNormalizedCore(source, needle, word);
    }

    private static bool ContainsNormalizedCore(ReadOnlySpan<char> source, ReadOnlySpan<char> term, bool word)
    {
        char first = FoldChar(term[0]);
        char last = FoldChar(term[^1]);
        bool needLeftBoundary = word && IsWord(first, wholeWords: false);
        bool needRightBoundary = word && IsWord(last, wholeWords: false);

        for (int start = 0; start < source.Length; start++)
        {
            if (FoldChar(source[start]) != first) continue;
            if (needLeftBoundary && start > 0 && IsWord(FoldChar(source[start - 1]), wholeWords: false))
                continue;

            int i = start + 1;
            int j = 1;
            while (i < source.Length && j < term.Length)
            {
                char tj = FoldChar(term[j]);
                char si = FoldChar(source[i]);
                if (tj == ' ')
                {
                    if (char.IsLetterOrDigit(si)) break;
                    while (i < source.Length && !char.IsLetterOrDigit(FoldChar(source[i]))) i++;
                    j++;
                }
                else if (si == tj)
                {
                    i++;
                    j++;
                }
                else if (!word && !char.IsLetterOrDigit(si) && !char.IsWhiteSpace(si))
                {
                    while (i < source.Length)
                    {
                        char skip = FoldChar(source[i]);
                        if (char.IsLetterOrDigit(skip) || char.IsWhiteSpace(skip)) break;
                        i++;
                    }
                }
                else
                {
                    break;
                }
            }

            if (j == term.Length
                && (!needRightBoundary || i == source.Length || !IsWord(FoldChar(source[i]), wholeWords: false)))
            {
                return true;
            }
        }

        return false;
    }

    // Latin words need boundaries. Han and kana names often touch other words in titles.
    public static bool ContainsTerm(string text, string term, bool wholeWords = false,
        StringComparison comparison = StringComparison.Ordinal)
    {
        if (term.Length == 0) return false;
        for (int start = 0; start <= text.Length - term.Length;)
        {
            int at = text.IndexOf(term, start, comparison);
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
    private static extern int LCMapStringEx(string locale, uint flags, ref char source, int sourceLength,
        ref char destination, int destinationLength, IntPtr version, IntPtr reserved, IntPtr handle);

    [GeneratedRegex(@"[^\p{L}\p{M}\p{N}]+")]
    private static partial Regex Separators();
}
