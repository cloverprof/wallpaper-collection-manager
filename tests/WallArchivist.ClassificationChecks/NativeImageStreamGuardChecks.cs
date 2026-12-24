using System.Text;
using System.Text.RegularExpressions;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static partial class NativeImageStreamGuardChecks
{
    public static void Run(Action<bool, string> check)
    {
        // Pure guard behavior checks.
        check(!NativeImageStreamGuard.IsReadableSize(0),
            "NativeImageStreamGuard rejects zero-byte images");
        check(NativeImageStreamGuard.IsReadableSize(NativeImageStreamGuard.DefaultMaxImageBytes),
            "NativeImageStreamGuard accepts images up to DefaultMaxImageBytes");
        check(!NativeImageStreamGuard.IsReadableSize(NativeImageStreamGuard.DefaultMaxImageBytes + 1),
            "NativeImageStreamGuard rejects images exceeding DefaultMaxImageBytes");
        check(NativeImageStreamGuard.IsReadableSize(1024, 2048)
            && !NativeImageStreamGuard.IsReadableSize(2049, 2048),
            "NativeImageStreamGuard enforces custom max byte limits");

        // Self-test comment/string stripper so the static guard cannot silently miss real calls.
        const string sample = """
            // fs.AsRandomAccessStream();
            /// <see cref="Stream.AsRandomAccessStream()"/>
            /* ms.AsRandomAccessStream();
               still comment */
            const string s = "AsRandomAccessStream() in literal";
            const string url = "https://example.com"; var hit = stream.AsRandomAccessStream ();
            """;
        var sampleHits = FindCalls(sample);
        check(sampleHits.Length == 1 && sampleHits[0] == 6,
            "Static AsRandomAccessStream scanner ignores comments/strings and catches spaced calls");

        const string rawSample = """"
            string r = """
                AsRandomAccessStream() in raw string
            """;
            // safe comment
            """";
        check(FindCalls(rawSample).Length == 0,
            "Static AsRandomAccessStream scanner ignores raw string literals");

        string appDir = FindProductionSourceRoot();
        var violations = new List<string>();
        int scannedFiles = 0;
        foreach (string file in Directory.EnumerateFiles(appDir, "*.cs", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(appDir, file);
            string[] segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (segments.Any(static s => s.Equals("bin", StringComparison.OrdinalIgnoreCase)
                || s.Equals("obj", StringComparison.OrdinalIgnoreCase)))
                continue;

            scannedFiles++;
            string source = File.ReadAllText(file);
            int[] lines = FindCalls(source);
            foreach (int line in lines)
                violations.Add($"{relative.Replace('\\', '/')}:{line}");
        }

        check(scannedFiles > 0, "Static AsRandomAccessStream guard scanned WallArchivist production .cs files");
        check(violations.Count == 0,
            violations.Count == 0
                ? $"Zero AsRandomAccessStream() calls across {scannedFiles} production .cs files"
                : "Forbidden AsRandomAccessStream() calls found: " + string.Join(", ", violations));
    }

    internal static string FindProductionSourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "WallArchivist");
            if (File.Exists(Path.Combine(candidate, "WallArchivist.csproj")))
                return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException(
            $"Could not locate WallArchivist/WallArchivist.csproj above '{AppContext.BaseDirectory}'.");
    }

    internal static int[] FindCalls(string source)
    {
        string codeOnly = StripCommentsAndStrings(source);
        var matches = CallPattern().Matches(codeOnly);
        if (matches.Count == 0)
            return [];

        var lines = new int[matches.Count];
        for (int i = 0; i < matches.Count; i++)
        {
            int pos = matches[i].Index;
            int line = 1;
            for (int j = 0; j < pos; j++)
            {
                if (codeOnly[j] == '\n')
                    line++;
            }
            lines[i] = line;
        }
        return lines;
    }

    // Preserves newline positions while blanking comments and string/char literals.
    internal static string StripCommentsAndStrings(string source)
    {
        var sb = new StringBuilder(source.Length);
        int i = 0;
        int n = source.Length;
        while (i < n)
        {
            char c = source[i];
            char next = i + 1 < n ? source[i + 1] : '\0';

            if (c == '/' && next == '/')
            {
                i += 2;
                while (i < n && source[i] != '\n') i++;
                continue;
            }

            if (c == '/' && next == '*')
            {
                i += 2;
                while (i + 1 < n && !(source[i] == '*' && source[i + 1] == '/'))
                {
                    if (source[i] == '\n') sb.Append('\n');
                    i++;
                }
                i = Math.Min(n, i + 2);
                continue;
            }

            // Raw string literal (""" ... """) with optional leading $ interpolation markers.
            if (c == '"' && next == '"' && i + 2 < n && source[i + 2] == '"')
            {
                int quoteCount = 0;
                while (i < n && source[i] == '"') { quoteCount++; i++; }
                while (i < n)
                {
                    if (source[i] == '"')
                    {
                        int closing = 0;
                        while (i + closing < n && source[i + closing] == '"') closing++;
                        if (closing >= quoteCount)
                        {
                            i += closing;
                            break;
                        }
                        i += closing;
                        continue;
                    }
                    if (source[i] == '\n') sb.Append('\n');
                    i++;
                }
                continue;
            }

            // Verbatim string literal (@"..." or $@"..." or @$"...")
            if ((c == '@' && next == '"')
                || (c == '@' && next == '$' && i + 2 < n && source[i + 2] == '"')
                || (c == '$' && next == '@' && i + 2 < n && source[i + 2] == '"'))
            {
                i += c == '@' && next == '"' ? 2 : 3;
                while (i < n)
                {
                    if (source[i] == '"')
                    {
                        if (i + 1 < n && source[i + 1] == '"') { i += 2; continue; }
                        i++;
                        break;
                    }
                    if (source[i] == '\n') sb.Append('\n');
                    i++;
                }
                continue;
            }

            // Normal string literal
            if (c == '"')
            {
                i++;
                while (i < n)
                {
                    if (source[i] == '\\') { i += 2; continue; }
                    if (source[i] == '"') { i++; break; }
                    if (source[i] == '\n') sb.Append('\n');
                    i++;
                }
                continue;
            }

            // Char literal
            if (c == '\'')
            {
                i++;
                while (i < n)
                {
                    if (source[i] == '\\') { i += 2; continue; }
                    if (source[i] == '\'') { i++; break; }
                    if (source[i] == '\n') sb.Append('\n');
                    i++;
                }
                continue;
            }

            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }

    [GeneratedRegex(@"\bAsRandomAccessStream\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex CallPattern();
}
