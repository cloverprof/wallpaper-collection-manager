using System.IO;
using System.Text.Json;

namespace WallArchivist.Classification;

internal static class SimilarIgnoreStore
{
    internal const string FileName = "similar.ignored.json";
    private const long MaxFileBytes = 4L * 1024 * 1024;
    private const int MaxStoredPairs = 50_000;

    internal sealed record IgnorePayload(int Version, string[] Pairs);

    public static string MakePairKey(string leftRef, string rightRef)
    {
        string a = (leftRef ?? "").Trim().ToLowerInvariant();
        string b = (rightRef ?? "").Trim().ToLowerInvariant();
        if (a.Length == 0 || b.Length == 0) return "";
        return string.CompareOrdinal(a, b) <= 0 ? $"{a}||{b}" : $"{b}||{a}";
    }

    public static HashSet<string> Load(string profileDirectory)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string path = Path.Combine(profileDirectory, FileName);
        if (!File.Exists(path)) return result;

        try
        {
            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > MaxFileBytes) return result;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var payload = JsonSerializer.Deserialize(fs, DefaultCompactJsonContext.CaseInsensitive.IgnorePayload);
            if (payload?.Pairs is null) return result;
            foreach (string raw in payload.Pairs)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                int sep = raw.IndexOf("||", StringComparison.Ordinal);
                if (sep <= 0 || sep + 2 >= raw.Length) continue;
                string canonical = MakePairKey(raw[..sep], raw[(sep + 2)..]);
                if (canonical.Length > 0) result.Add(canonical);
                if (result.Count >= MaxStoredPairs) break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            System.Diagnostics.Debug.WriteLine($"Failed reading similar ignore store: {ex.Message}");
        }
        return result;
    }

    public static void Save(string profileDirectory, IEnumerable<string> pairs)
    {
        Directory.CreateDirectory(profileDirectory);
        string path = Path.Combine(profileDirectory, FileName);
        var normalized = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in pairs)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            int sep = raw.IndexOf("||", StringComparison.Ordinal);
            if (sep <= 0 || sep + 2 >= raw.Length) continue;
            string canonical = MakePairKey(raw[..sep], raw[(sep + 2)..]);
            if (canonical.Length > 0) normalized.Add(canonical);
            if (normalized.Count >= MaxStoredPairs) break;
        }
        var payload = new IgnorePayload(1, normalized.ToArray());
        string json = JsonSerializer.Serialize(payload, DefaultCompactJsonContext.Indented.IgnorePayload);
        ClassificationStore.WriteAtomic(path, json);
    }

    public static int AddGroupPairs(string profileDirectory, IReadOnlyList<string> memberRefs)
    {
        var existing = Load(profileDirectory);
        var refs = memberRefs
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(24)
            .ToArray();
        for (int i = 0; i < refs.Length; i++)
        {
            for (int j = i + 1; j < refs.Length; j++)
            {
                string key = MakePairKey(refs[i], refs[j]);
                if (key.Length > 0) existing.Add(key);
            }
        }
        Save(profileDirectory, existing);
        return existing.Count;
    }

    public static void Clear(string profileDirectory) => Save(profileDirectory, []);
}
