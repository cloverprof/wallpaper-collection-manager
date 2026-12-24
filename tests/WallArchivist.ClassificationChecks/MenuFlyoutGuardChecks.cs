using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace WallArchivist.ClassificationChecks;

internal static partial class MenuFlyoutGuardChecks
{
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    public static void Run(Action<bool, string> check)
    {
        const string sample = """
            // var a = new MenuFlyout();
            /* new MenuFlyout { Placement = default }; */
            const string s = "new MenuFlyout()";
            var item = new MenuFlyoutItem();
            var sep = new MenuFlyoutSeparator();
            var sub = new MenuFlyoutSubItem();
            var hit1 = new MenuFlyout();
            var hit2 = new Microsoft.UI.Xaml.Controls.MenuFlyout { };
            """;
        var sampleHits = FindRawMenuFlyoutNews(sample);
        check(sampleHits.Length == 2 && sampleHits[0] == 7 && sampleHits[1] == 8,
            "Static MenuFlyout guard ignores comments/strings/items and catches bare/qualified instantiations");

        const string rawSample = """"
            string r = """
                new MenuFlyout() in raw string
            """;
            // safe comment
            """";
        check(FindRawMenuFlyoutNews(rawSample).Length == 0,
            "Static MenuFlyout guard ignores raw string literals");

        string appDir = NativeImageStreamGuardChecks.FindProductionSourceRoot();
        var csViolations = new List<string>();
        var allCodeWithoutComments = new List<string>();
        int scannedCs = 0;

        foreach (string file in Directory.EnumerateFiles(appDir, "*.cs", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(appDir, file).Replace('\\', '/');
            string[] segments = relative.Split('/');
            if (segments.Any(static s => s.Equals("bin", StringComparison.OrdinalIgnoreCase)
                || s.Equals("obj", StringComparison.OrdinalIgnoreCase)))
                continue;

            scannedCs++;
            string source = File.ReadAllText(file);
            allCodeWithoutComments.Add(NativeImageStreamGuardChecks.StripCommentsAndStrings(source));

            if (relative.Equals("Services/UiFlyouts.cs", StringComparison.OrdinalIgnoreCase))
                continue;

            foreach (int line in FindRawMenuFlyoutNews(source))
                csViolations.Add($"{relative}:{line}");
        }

        check(scannedCs > 0, "Static MenuFlyout guard scanned WallArchivist production .cs files");
        check(csViolations.Count == 0,
            csViolations.Count == 0
                ? $"Zero bare new MenuFlyout() calls outside UiFlyouts.cs across {scannedCs} production .cs files"
                : "Bare new MenuFlyout() calls found outside UiFlyouts.cs: " + string.Join(", ", csViolations));

        string combinedCode = string.Join('\n', allCodeWithoutComments);
        var xamlViolations = new List<string>();
        int scannedXaml = 0;
        int xamlMenus = 0;

        foreach (string file in Directory.EnumerateFiles(appDir, "*.xaml", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(appDir, file).Replace('\\', '/');
            string[] segments = relative.Split('/');
            if (segments.Any(static s => s.Equals("bin", StringComparison.OrdinalIgnoreCase)
                || s.Equals("obj", StringComparison.OrdinalIgnoreCase)))
                continue;

            scannedXaml++;
            var doc = XDocument.Load(file, LoadOptions.SetLineInfo);
            foreach (var menuEl in doc.Descendants().Where(static el => el.Name.LocalName == "MenuFlyout"))
            {
                xamlMenus++;
                int line = ((IXmlLineInfo)menuEl).HasLineInfo() ? ((IXmlLineInfo)menuEl).LineNumber : 0;
                string? flyoutName = menuEl.Attribute(XamlNs + "Name")?.Value;
                if (!string.IsNullOrEmpty(flyoutName))
                {
                    var directDecorate = new Regex($@"UiFlyouts\.Decorate\s*\(\s*{Regex.Escape(flyoutName)}\s*\)",
                        RegexOptions.CultureInvariant);
                    if (!directDecorate.IsMatch(combinedCode))
                        xamlViolations.Add($"{relative}:{line} ({flyoutName})");
                    continue;
                }

                // Inline unnamed <MenuFlyout> under a property element such as <Button.Flyout> or <*.ContextFlyout>.
                var propEl = menuEl.Parent;
                var ownerEl = propEl?.Parent;
                string? ownerName = ownerEl?.Attribute(XamlNs + "Name")?.Value;
                string? propName = propEl?.Name.LocalName.Split('.') is [_, var member] ? member : null;
                if (string.IsNullOrEmpty(ownerName) || string.IsNullOrEmpty(propName))
                {
                    xamlViolations.Add($"{relative}:{line} (unnamed MenuFlyout with no named owner)");
                    continue;
                }

                if (!IsPropertyDecorated(combinedCode, ownerName, propName))
                    xamlViolations.Add($"{relative}:{line} (owner {ownerName}.{propName})");
            }
        }

        check(scannedXaml > 0, "Static MenuFlyout guard scanned WallArchivist production .xaml files");
        check(xamlViolations.Count == 0,
            xamlViolations.Count == 0
                ? $"All {xamlMenus} XAML <MenuFlyout> definitions are decorated via UiFlyouts.Decorate()"
                : "Undecorated XAML <MenuFlyout> definitions found: " + string.Join(", ", xamlViolations));
    }

    private static bool IsPropertyDecorated(string code, string ownerName, string propName)
    {
        string memberExpr = $@"{Regex.Escape(ownerName)}\.{Regex.Escape(propName)}";
        if (Regex.IsMatch(code, $@"UiFlyouts\.Decorate\s*\(\s*{memberExpr}\s*\)", RegexOptions.CultureInvariant))
            return true;

        var aliasPattern = new Regex($@"{memberExpr}\s+is\s+\{{\s*\}}\s+(?<var>[A-Za-z_][A-Za-z0-9_]*)",
            RegexOptions.CultureInvariant);
        foreach (Match match in aliasPattern.Matches(code))
        {
            string varName = match.Groups["var"].Value;
            if (Regex.IsMatch(code, $@"UiFlyouts\.Decorate\s*\(\s*{Regex.Escape(varName)}\s*\)",
                RegexOptions.CultureInvariant))
                return true;
        }
        return false;
    }

    internal static int[] FindRawMenuFlyoutNews(string source)
    {
        string codeOnly = NativeImageStreamGuardChecks.StripCommentsAndStrings(source);
        var matches = NewMenuFlyoutPattern().Matches(codeOnly);
        if (matches.Count == 0)
            return [];

        var lines = new int[matches.Count];
        for (int i = 0; i < matches.Count; i++)
            lines[i] = CountLines(codeOnly, matches[i].Index);
        return lines;
    }

    private static int CountLines(string text, int index)
    {
        int line = 1;
        for (int j = 0; j < index; j++)
        {
            if (text[j] == '\n')
                line++;
        }
        return line;
    }

    [GeneratedRegex(@"\bnew\s+(?:global::)?(?:[A-Za-z_][A-Za-z0-9_]*\.)*MenuFlyout\b(?!Item|Separator|SubItem)", RegexOptions.CultureInvariant)]
    private static partial Regex NewMenuFlyoutPattern();
}
