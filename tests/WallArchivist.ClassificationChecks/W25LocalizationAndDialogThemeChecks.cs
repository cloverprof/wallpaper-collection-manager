using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WallArchivist.ClassificationChecks;

internal static class W25LocalizationAndDialogThemeChecks
{
    private static readonly Regex GetLiteralRegex = new(@"UiText\.Get\(\s*""((?:\\.|[^""\\\r\n])*)""\s*\)", RegexOptions.Compiled);
    private static readonly Regex FormatLiteralRegex = new(@"UiText\.Format\(\s*\$""((?:\\.|[^""\\\r\n])*)""\s*\)", RegexOptions.Compiled);
    private static readonly Regex HoleRegex = new(@"\{([^{}]+)\}", RegexOptions.Compiled);
    private static readonly Regex PlaceholderRegex = new(@"\{(\d+)(?::([^}]+))?\}", RegexOptions.Compiled);
    private static readonly Regex ChineseCharRegex = new(@"[\u4e00-\u9fff]", RegexOptions.Compiled);
    private static readonly Regex NewContentDialogRegex = new(@"\bnew\s+ContentDialog\b", RegexOptions.Compiled);

    public static void Run(Action<bool, string> check)
    {
        string? repoRoot = FindRepoRoot();
        check(repoRoot is not null, "W25: Located repository root for localization & ContentDialog theme guards");
        if (repoRoot is null) return;

        CheckUiTextCoverageAndPlaceholders(repoRoot, check);
        CheckContentDialogRequestedThemes(repoRoot, check);
        Console.WriteLine("W25 localization & ContentDialog RequestedTheme checks passed.");
    }

    private static void CheckUiTextCoverageAndPlaceholders(string repoRoot, Action<bool, string> check)
    {
        string appDir = Path.Combine(repoRoot, "WallArchivist");
        string jsonPath = Path.Combine(appDir, "Assets", "UiText.json");

        byte[] rawBytes = File.ReadAllBytes(jsonPath);
        bool hasUtf8Bom = rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF;
        string rawText = Encoding.UTF8.GetString(rawBytes);
        int loneLfCount = CountLoneLf(rawText);
        check(!hasUtf8Bom && loneLfCount == 0,
            $"W25 i18n: UiText.json is UTF-8 without BOM and pure CRLF (hasBom={hasUtf8Bom}, loneLf={loneLfCount})");

        using var doc = JsonDocument.Parse(rawText);
        var english = doc.RootElement.GetProperty("English").EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.GetString() ?? "", StringComparer.Ordinal);

        const string backupFooterKey = "备份目录：{0} · 上次：{1:yyyy-MM-dd HH:mm}";
        check(english.TryGetValue(backupFooterKey, out string? backupFooterEn)
            && string.Equals(backupFooterEn, "Backup folder: {0} · Last: {1:yyyy-MM-dd HH:mm}", StringComparison.Ordinal),
            "W25 i18n: UsageStatsWindow vault backup footer key has exact EN translation");

        var placeholderMismatches = new List<string>();
        foreach (var (zh, en) in english)
        {
            var zhPlaceholders = ExtractPlaceholderSignature(zh);
            var enPlaceholders = ExtractPlaceholderSignature(en);
            if (!zhPlaceholders.SequenceEqual(enPlaceholders, StringComparer.Ordinal))
                placeholderMismatches.Add($"{zh} => {en}");
        }
        check(placeholderMismatches.Count == 0,
            $"W25 i18n: All UiText.json English entries match placeholder indices/specifiers (mismatches={placeholderMismatches.Count}: {string.Join(" | ", placeholderMismatches.Take(3))})");

        var missingCalls = new List<string>();
        var callPlaceholderMismatches = new List<string>();

        foreach (string csFile in Directory.EnumerateFiles(appDir, "*.cs", SearchOption.AllDirectories))
        {
            if (csFile.Contains("\\bin\\", StringComparison.OrdinalIgnoreCase)
                || csFile.Contains("\\obj\\", StringComparison.OrdinalIgnoreCase))
                continue;

            string code = File.ReadAllText(csFile);
            string fileName = Path.GetFileName(csFile);

            foreach (Match m in GetLiteralRegex.Matches(code))
            {
                string key = Regex.Unescape(m.Groups[1].Value);
                if (!ChineseCharRegex.IsMatch(key)) continue;
                if (!english.TryGetValue(key, out string? translated) || string.IsNullOrWhiteSpace(translated))
                    missingCalls.Add($"Get:{fileName} => {key}");
            }

            foreach (Match m in FormatLiteralRegex.Matches(code))
            {
                string rawTemplate = m.Groups[1].Value;
                if (!ChineseCharRegex.IsMatch(rawTemplate)) continue;

                int argIndex = 0;
                string normalized = HoleRegex.Replace(rawTemplate, hole =>
                {
                    string inner = hole.Groups[1].Value;
                    int colon = FindTopLevelFormatColon(inner);
                    string formatSpec = colon >= 0 ? inner[colon..] : "";
                    return $"{{{argIndex++}{formatSpec}}}";
                });
                string key = Regex.Unescape(normalized);
                if (!english.TryGetValue(key, out string? translated) || string.IsNullOrWhiteSpace(translated))
                {
                    missingCalls.Add($"Format:{fileName} => {key}");
                    continue;
                }

                int expectedSlots = PlaceholderRegex.Matches(key).Count;
                int translatedSlots = PlaceholderRegex.Matches(translated).Count;
                if (expectedSlots != translatedSlots)
                    callPlaceholderMismatches.Add($"{fileName}: {key} ({expectedSlots}) => {translated} ({translatedSlots})");
            }
        }

        check(missingCalls.Count == 0,
            $"W25 i18n: Zero missing EN keys across UiText.Get/UiText.Format Chinese literals (missing={missingCalls.Count}: {string.Join(" | ", missingCalls.Take(5))})");
        check(callPlaceholderMismatches.Count == 0,
            $"W25 i18n: UiText.Format placeholder counts match EN translations (mismatches={callPlaceholderMismatches.Count}: {string.Join(" | ", callPlaceholderMismatches.Take(3))})");
    }

    private static void CheckContentDialogRequestedThemes(string repoRoot, Action<bool, string> check)
    {
        var targets = new (string RelativePath, int MinExpectedDialogs)[]
        {
            (Path.Combine("WallArchivist", "Views", "ShortcutHelpDialog.cs"), 1),
            (Path.Combine("WallArchivist", "Views", "MainPage.Shortcuts.cs"), 1),
            (Path.Combine("WallArchivist", "Views", "SimilarWallpapersWindow.xaml.cs"), 3)
        };

        foreach (var (relativePath, minExpected) in targets)
        {
            string fullPath = Path.Combine(repoRoot, relativePath);
            string code = File.ReadAllText(fullPath);
            var matches = NewContentDialogRegex.Matches(code);
            check(matches.Count >= minExpected,
                $"W25 DialogTheme: {Path.GetFileName(relativePath)} contains expected ContentDialog constructions ({matches.Count} >= {minExpected})");

            var unthemedLines = new List<int>();
            foreach (Match m in matches)
            {
                string block = ExtractInitializerBlock(code, m.Index + m.Length);
                if (!Regex.IsMatch(block, @"\bRequestedTheme\s*="))
                {
                    int line = 1 + code[..m.Index].Count(ch => ch == '\n');
                    unthemedLines.Add(line);
                }
            }

            check(unthemedLines.Count == 0,
                $"W25 DialogTheme: Every new ContentDialog in {Path.GetFileName(relativePath)} sets RequestedTheme (missing lines: {string.Join(", ", unthemedLines)})");
        }
    }

    private static string ExtractInitializerBlock(string code, int startIndex)
    {
        int braceStart = code.IndexOf('{', startIndex);
        if (braceStart < 0) return "";
        int depth = 0;
        bool inString = false;
        for (int i = braceStart; i < code.Length; i++)
        {
            char c = code[i];
            if (c == '"' && (i == 0 || code[i - 1] != '\\'))
                inString = !inString;
            if (inString) continue;
            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                    return code[braceStart..(i + 1)];
            }
        }
        return "";
    }

    private static int FindTopLevelFormatColon(string expression)
    {
        int depth = 0;
        for (int i = 0; i < expression.Length; i++)
        {
            char c = expression[i];
            if (c is '(' or '[') depth++;
            else if (c is ')' or ']') depth--;
            else if (c == ':' && depth == 0) return i;
        }
        return -1;
    }

    private static string[] ExtractPlaceholderSignature(string template)
    {
        var matches = PlaceholderRegex.Matches(template);
        var list = new string[matches.Count];
        for (int i = 0; i < matches.Count; i++)
            list[i] = matches[i].Value;
        Array.Sort(list, StringComparer.Ordinal);
        return list;
    }

    private static int CountLoneLf(string text)
    {
        int count = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n' && (i == 0 || text[i - 1] != '\r'))
                count++;
        }
        return count;
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "WallArchivist", "WallArchivist.csproj")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }
}
