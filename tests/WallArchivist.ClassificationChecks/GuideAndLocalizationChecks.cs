using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class GuideAndLocalizationChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckEnglishTranslations(check);
        CheckGuideExamples(check);
    }

    private static void CheckGuideExamples(Action<bool, string> check)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "docs", "AI-Classification.md")))
            root = root.Parent;
        check(root is not null, "Locate shipped guide examples");
        foreach (var file in new[] { "AI-Classification.md", "library-classification.md" })
        {
            string guide = File.ReadAllText(Path.Combine(root!.FullName, "docs", file));
            var blocks = Regex.Matches(guide, @"(?ms)^```json\s*\r?\n(.+?)^```");
            check(blocks.Count > 0, $"Guide includes a JSON example: {file}");
            foreach (Match block in blocks)
            {
                var example = block.Groups[1].Value;
                using var doc = JsonDocument.Parse(example);
                if (doc.RootElement.TryGetProperty("analyzedItems", out var analyzedItems)
                    && doc.RootElement.TryGetProperty("version", out var verEl)
                    && verEl.GetInt32() == BilibiliHarvestCheckpointStore.CurrentVersion)
                {
                    check(analyzedItems.ValueKind == JsonValueKind.Array && analyzedItems.GetArrayLength() >= 2,
                        $"Guide checkpoint protocol JSON parses cleanly: {file}");
                    continue;
                }
                var expected = ClassificationRules.Parse(example);
                var personal = new ClassificationRules(1, [], [], []);
                var (merged, summary) = CommunityClassification.MergePatchIntoPersonal(personal, null, example);
                check(summary.HasChanges && merged.Items?.Count == expected.Items?.Count
                    && merged.Works?.Length == expected.Works?.Length && merged.Scenery?.Length == expected.Scenery?.Length,
                    $"Guide JSON imports as a personal patch: {file}");
            }
        }
    }

    private static void CheckEnglishTranslations(Action<bool, string> check)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WallArchivist", "Assets", "UiText.json")))
            dir = dir.Parent;
        check(dir is not null, "Locate repository root for UiText.json localization check");

        string appDir = Path.Combine(dir!.FullName, "WallArchivist");
        string jsonPath = Path.Combine(appDir, "Assets", "UiText.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
        var english = doc.RootElement.GetProperty("English").EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.GetString() ?? "", StringComparer.Ordinal);
        var missing = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var resource in doc.RootElement.GetProperty("Resources").EnumerateObject())
        {
            string value = resource.Value.GetString() ?? "";
            if (!english.TryGetValue(value, out var translated) || string.IsNullOrWhiteSpace(translated))
                missing.Add($"Resource:{resource.Name} => {value}");
        }

        var getPattern = new Regex(@"UiText\.Get\(\s*""((?:\\.|[^""\\])*)""\s*\)");
        var fmtPattern = new Regex(@"UiText\.Format\(\s*\$""((?:\\.|[^""\\])*)""\s*\)");
        var holePattern = new Regex(@"\{([^{}:]+)(:[^{}]+)?\}");

        foreach (string csFile in Directory.EnumerateFiles(appDir, "*.cs", SearchOption.AllDirectories))
        {
            if (csFile.Contains("\\bin\\", StringComparison.OrdinalIgnoreCase)
                || csFile.Contains("\\obj\\", StringComparison.OrdinalIgnoreCase))
                continue;
            string code = File.ReadAllText(csFile);
            foreach (Match match in getPattern.Matches(code))
            {
                string key = Regex.Unescape(match.Groups[1].Value);
                if (!english.TryGetValue(key, out var translated) || string.IsNullOrWhiteSpace(translated))
                    missing.Add($"Get:{Path.GetFileName(csFile)} => {key}");
            }
            foreach (Match match in fmtPattern.Matches(code))
            {
                int idx = 0;
                string template = holePattern.Replace(match.Groups[1].Value, hole => $"{{{idx++}{hole.Groups[2].Value}}}");
                string key = Regex.Unescape(template);
                if (!english.TryGetValue(key, out var translated) || string.IsNullOrWhiteSpace(translated))
                    missing.Add($"Format:{Path.GetFileName(csFile)} => {key}");
            }
        }

        check(missing.Count == 0, $"All UI strings have English translations in UiText.json (missing: {string.Join(" | ", missing.Take(5))})");

        var xamlAndCs = Directory.EnumerateFiles(appDir, "*.*", SearchOption.AllDirectories)
            .Where(f => (f.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                && !f.Contains("\\bin\\", StringComparison.OrdinalIgnoreCase)
                && !f.Contains("\\obj\\", StringComparison.OrdinalIgnoreCase))
            .Select(File.ReadAllText)
            .ToArray();
        var orphanResources = doc.RootElement.GetProperty("Resources").EnumerateObject()
            .Select(r => r.Name)
            .Where(name => !xamlAndCs.Any(text => text.Contains(name, StringComparison.Ordinal)))
            .ToArray();
        check(orphanResources.Length == 0,
            $"No orphan Resource keys in UiText.json (found: {string.Join(", ", orphanResources.Take(5))})");
    }
}
