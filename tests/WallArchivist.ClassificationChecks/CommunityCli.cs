using System.Text;
using System.Text.Json;
using WallArchivist.Classification;

internal static class CommunityCli
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static bool TryHandle(string[] args, out int exitCode)
    {
        exitCode = 0;
        if (args.Length == 0) return false;

        switch (args[0])
        {
            case "--sanitize-submission":
                exitCode = RunSanitizeSubmission(args);
                return true;
            case "--validate-submission":
                exitCode = RunValidateSubmission(args);
                return true;
            case "--build-community":
                exitCode = RunBuildCommunity(args);
                return true;
            case "--validate-community":
                exitCode = RunValidateCommunity(args);
                return true;
            case "--encode-code":
                exitCode = RunEncodeCode(args);
                return true;
            case "--decode-code":
                exitCode = RunDecodeCode(args);
                return true;
            default:
                return false;
        }
    }

    private static int RunSanitizeSubmission(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("Usage: --sanitize-submission <input.json> <output.json> [--baseline <rules.json>] [--merge-base <rules.json>] [--contributor <name>] [--note <text>]");
            return 2;
        }

        string inputPath = args[1];
        string outputPath = args[2];
        string? baselinePath = GetOption(args, "--baseline");
        string? mergeBasePath = GetOption(args, "--merge-base");
        string? contributor = GetOption(args, "--contributor");
        string? note = GetOption(args, "--note");

        ClassificationRules? baseline = baselinePath is not null && File.Exists(baselinePath)
            ? ClassificationRules.Parse(File.ReadAllText(baselinePath, Encoding.UTF8))
            : null;

        string rawInput = File.ReadAllText(inputPath, Encoding.UTF8);
        if (mergeBasePath is not null && File.Exists(mergeBasePath))
        {
            var baseRules = ClassificationRules.Parse(File.ReadAllText(mergeBasePath, Encoding.UTF8));
            rawInput = baseRules.MergeWithPatch(rawInput).Rules.ToJson();
        }

        bool excludeAdult = args.Any(a => string.Equals(a, "--exclude-adult", StringComparison.OrdinalIgnoreCase));
        var result = CommunityClassification.SanitizeAndValidate(rawInput, baseline, excludeExplicitAdultWorks: excludeAdult);
        PrintSanitizeSummary(inputPath, result);
        if (result.HasErrors) return 1;

        var envelope = new CommunitySubmissionEnvelope(
            CommunitySubmissionEnvelope.CurrentFormat,
            DateTimeOffset.UtcNow,
            contributor ?? result.Contributor,
            note ?? result.Note,
            result.Rules);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        File.WriteAllText(outputPath, CommunityClassification.SerializeCanonical(envelope), Utf8NoBom);
        Console.WriteLine($"Wrote sanitized submission to {outputPath}");
        return 0;
    }

    private static int RunValidateSubmission(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: --validate-submission <input.json> [--community <community-dir>] [--write-clean <out.json>]");
            return 2;
        }

        string inputPath = args[1];
        string? communityDir = GetOption(args, "--community");
        string? writeClean = GetOption(args, "--write-clean");

        ClassificationRules? baseline = null;
        if (communityDir is not null)
        {
            string packPath = Path.Combine(communityDir, "community-classification.json");
            if (File.Exists(packPath))
                baseline = ClassificationRules.Parse(File.ReadAllText(packPath, Encoding.UTF8));
        }

        string raw = File.ReadAllText(inputPath, Encoding.UTF8);
        bool excludeAdult = args.Any(a => string.Equals(a, "--exclude-adult", StringComparison.OrdinalIgnoreCase));
        var result = CommunityClassification.SanitizeAndValidate(raw, baseline, excludeExplicitAdultWorks: excludeAdult);
        PrintSanitizeSummary(inputPath, result);
        if (result.HasErrors) return 1;

        if (!string.IsNullOrWhiteSpace(writeClean))
        {
            var envelope = new CommunitySubmissionEnvelope(
                CommunitySubmissionEnvelope.CurrentFormat,
                DateTimeOffset.UtcNow,
                result.Contributor,
                result.Note,
                result.Rules);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(writeClean))!);
            File.WriteAllText(writeClean, CommunityClassification.SerializeCanonical(envelope), Utf8NoBom);
            Console.WriteLine($"Wrote cleaned submission to {writeClean}");
        }
        return 0;
    }

    private static int RunBuildCommunity(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: --build-community <community-dir> [--version <YYYY.MM.DD.N>] [--revision <int>]");
            return 2;
        }

        string communityDir = args[1];
        string? version = GetOption(args, "--version");
        string? revText = GetOption(args, "--revision");
        int? revision = int.TryParse(revText, out int r) && r > 0 ? r : null;

        string manifestPath = Path.Combine(communityDir, "manifest.json");
        if (revision is null)
        {
            try
            {
                var prev = JsonSerializer.Deserialize<CommunityPackManifest>(
                    File.ReadAllText(manifestPath, Encoding.UTF8), ClassificationRules.JsonOptions);
                if (prev is null || prev.Revision is <= 0 or int.MaxValue)
                    throw new InvalidDataException("Expected a positive revision that can be incremented.");
                revision = prev.Revision + 1;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                revision = 1;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Failed to read existing manifest.json at '{manifestPath}': {ex.Message}");
                return 1;
            }
        }

        var report = CommunityClassification.BuildCommunityPack(communityDir, version, revision);
        PrintDiagnostics(report.Diagnostics);
        if (report.HasErrors)
        {
            Console.Error.WriteLine("Community pack build FAILED due to validation errors.");
            return 1;
        }

        Directory.CreateDirectory(communityDir);
        string packPath = Path.Combine(communityDir, report.Manifest.PackFile);
        File.WriteAllText(packPath, report.PackJson, Utf8NoBom);
        File.WriteAllText(manifestPath, CommunityClassification.SerializeCanonical(report.Manifest), Utf8NoBom);

        Console.WriteLine($"Built community pack v{report.Manifest.Version} (rev {report.Manifest.Revision}) from {report.SubmissionFiles} submission(s).");
        Console.WriteLine($"Catalog: {report.Manifest.WorkCount} works, {report.Manifest.CharacterCount} characters, {report.Manifest.SceneryCount} scenery, {report.Manifest.ItemCount} items; conflicts: {report.ConflictItems}.");
        Console.WriteLine($"SHA-256: {report.Manifest.Sha256}");
        return 0;
    }

    private static int RunValidateCommunity(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: --validate-community <community-dir>");
            return 2;
        }

        string communityDir = args[1];
        var report = CommunityClassification.BuildCommunityPack(communityDir);
        PrintDiagnostics(report.Diagnostics);
        if (report.HasErrors)
        {
            Console.Error.WriteLine("Community validation FAILED.");
            return 1;
        }

        string manifestPath = Path.Combine(communityDir, "manifest.json");
        string packPath = Path.Combine(communityDir, "community-classification.json");
        if (File.Exists(manifestPath) || File.Exists(packPath))
        {
            if (!File.Exists(manifestPath) || !File.Exists(packPath))
            {
                Console.Error.WriteLine("[ERROR] ERR_MANIFEST_PAIR_INCOMPLETE: Both community/manifest.json and community/community-classification.json must exist together.");
                return 1;
            }

            var manifest = JsonSerializer.Deserialize<CommunityPackManifest>(
                File.ReadAllText(manifestPath, Encoding.UTF8), ClassificationRules.JsonOptions);
            if (manifest is null || !string.Equals(manifest.Format, CommunityPackManifest.CurrentFormat, StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine("[ERROR] ERR_INVALID_MANIFEST: community/manifest.json is invalid.");
                return 1;
            }

            string diskPack = File.ReadAllText(packPath, Encoding.UTF8).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            _ = ClassificationRules.Parse(diskPack);
            string actualSha = CommunityClassification.ComputeSha256(diskPack);
            if (!string.Equals(actualSha, manifest.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine($"[ERROR] ERR_MANIFEST_SHA_MISMATCH: manifest.json SHA-256 ({manifest.Sha256}) != actual file SHA-256 ({actualSha}). Run --build-community to regenerate.");
                return 1;
            }

            if (!string.Equals(actualSha, report.Manifest.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"[INFO] INFO_PENDING_REBUILD: Submissions contain pending updates (simulated: {report.Manifest.WorkCount} works / {report.Manifest.ItemCount} items vs published: {manifest.WorkCount} works / {manifest.ItemCount} items). Maintainer will run --build-community on merge.");
            }
        }

        Console.WriteLine($"Community validation PASSED: {report.SubmissionFiles} submission(s), {report.Manifest.WorkCount} works, {report.Manifest.CharacterCount} characters, {report.Manifest.SceneryCount} scenery, {report.Manifest.ItemCount} items, {report.ConflictItems} conflict(s).");
        return 0;
    }

    private static int RunEncodeCode(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: --encode-code <input.json> [--full] [--community <community-dir>] [--out <code.txt>]");
            return 2;
        }

        string inputPath = args[1];
        bool full = args.Any(a => string.Equals(a, "--full", StringComparison.OrdinalIgnoreCase));
        string? communityDir = GetOption(args, "--community");
        string? outPath = GetOption(args, "--out");

        ClassificationRules? baseline = null;
        if (!full && communityDir is not null)
        {
            string packPath = Path.Combine(communityDir, "community-classification.json");
            if (File.Exists(packPath))
                baseline = ClassificationRules.Parse(File.ReadAllText(packPath, Encoding.UTF8));
        }

        string raw = CommunityClassification.ReadCommunityFileText(inputPath);
        var sanitized = CommunityClassification.SanitizeAndValidate(raw, baseline, excludeExplicitAdultWorks: false);
        PrintSanitizeSummary(inputPath, sanitized);
        if (sanitized.HasErrors) return 1;

        string code = CommunityClassification.EncodeCompactCode(sanitized.Rules, isDelta: !full);
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
            File.WriteAllText(outPath, code, Utf8NoBom);
            Console.WriteLine($"Wrote compact code ({code.Length} chars) to {outPath}");
        }
        else
        {
            Console.WriteLine($"Compact code length: {code.Length} chars");
            Console.WriteLine(code);
        }
        return 0;
    }

    private static int RunDecodeCode(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: --decode-code <code-or-file> [--out <decoded.json>]");
            return 2;
        }

        string arg = args[1];
        string raw = File.Exists(arg) ? File.ReadAllText(arg, Encoding.UTF8) : arg;
        if (!CommunityClassification.TryExtractCompactCode(raw, out string decodedJson, out bool isDelta))
        {
            Console.Error.WriteLine("[ERROR] ERR_INVALID_COMPACT_CODE: No valid WALLARCHIVIST-DELTA:v1: or WALLARCHIVIST-PACK:v1: code found.");
            return 1;
        }

        var parsed = ClassificationRules.Parse(decodedJson);
        var stats = CommunityClassification.CountStats(parsed);
        Console.WriteLine($"Decoded {(isDelta ? "DELTA" : "PACK")} code: {stats.Works} works, {stats.Characters} characters, {stats.Scenery} scenery, {stats.Items} items.");
        string? outPath = GetOption(args, "--out");
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
            File.WriteAllText(outPath, CommunityClassification.SerializeCanonical(parsed), Utf8NoBom);
            Console.WriteLine($"Wrote decoded JSON to {outPath}");
        }
        return 0;
    }

    private static void PrintSanitizeSummary(string path, CommunitySanitizeResult result)
    {
        PrintDiagnostics(result.Diagnostics);
        var stats = CommunityClassification.CountStats(result.Rules);
        Console.WriteLine($"Submission '{Path.GetFileName(path)}' (format: {result.DetectedFormat}): {stats.Works} works, {stats.Characters} characters, {stats.Scenery} scenery, {stats.Items} items.");
        Console.WriteLine($"Sanitized: strippedCustomTags={result.StrippedCustomTagItems}, strippedEvidence={result.StrippedEvidenceCount}, droppedEmpty={result.DroppedEmptyItems}, filteredPoisonAliases={result.FilteredPoisonAliases}, filteredExplicitWorks={result.FilteredExplicitAdultWorks}, autoGuardedShortChars={result.AutoGuardedShortAliases}.");
    }

    private static void PrintDiagnostics(CommunityDiagnostic[] diagnostics)
    {
        foreach (var d in diagnostics)
        {
            string tag = d.Severity.ToUpperInvariant();
            if (string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase))
                Console.Error.WriteLine($"[{tag}] {d.Code}: {d.Message}");
            else
                Console.WriteLine($"[{tag}] {d.Code}: {d.Message}");
        }
    }

    private static string? GetOption(string[] args, string name)
    {
        for (int i = 1; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }
}
