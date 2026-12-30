using System.Globalization;
using System.IO;
using System.Text.Json;
using WallArchivist.Classification;

namespace WallArchivist.Services;

internal sealed record CommunityObjectPackDocument
{
    public string Format { get; set; } = CommunityObjectPack.CurrentFormat;
    public int Version { get; set; } = CommunityObjectPack.CurrentVersion;
    public Dictionary<string, string[]> Items { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Read-only privacy-clean companion pack (<c>Assets/CommunityObjectPack.json</c>) storing numeric Workshop ID
/// to canonical 14-class <see cref="FacetKind.ObjectElement"/> mappings derived from the verified gold corpus.
/// Keeps <c>community-classification.json</c> strictly v1 backward-compatible while enforcing the full precedence chain:
/// Manual Override &gt; Local VisualObjectIndex (Locked) &gt; CommunityObjectPack &gt; Offline TinyCLIP-ViT-8M.
/// </summary>
internal sealed class CommunityObjectPack
{
    internal const string CurrentFormat = "wallarchivist-community-objects-v1";
    internal const int CurrentVersion = 1;
    internal const string AssetFileName = "CommunityObjectPack.json";
    internal const string CommunitySourceLabel = "community-gold-pack";
    private const int MaxPackBytes = 8 * 1024 * 1024;

    private static readonly Lazy<CommunityObjectPack> SharedLazy = new(LoadDefaultPack);

    private readonly Dictionary<string, VisualObjectEntry> _entries;

    internal static CommunityObjectPack Empty { get; } = new(new Dictionary<string, VisualObjectEntry>(StringComparer.Ordinal));
    internal static CommunityObjectPack Shared => SharedLazy.Value;

    private CommunityObjectPack(Dictionary<string, VisualObjectEntry> entries)
    {
        _entries = entries;
    }

    internal int Count => _entries.Count;

    internal IReadOnlyDictionary<string, VisualObjectEntry> Entries => _entries;

    internal bool Contains(string? workshopIdOrIdentityKey) =>
        TryNormalizeWorkshopId(workshopIdOrIdentityKey, out string wid) && _entries.ContainsKey(wid);

    internal bool TryGetEntry(string? workshopIdOrIdentityKey, out VisualObjectEntry entry)
    {
        if (TryNormalizeWorkshopId(workshopIdOrIdentityKey, out string wid))
            return _entries.TryGetValue(wid, out entry!);
        entry = default!;
        return false;
    }

    internal bool TryGetObjectIds(string? workshopIdOrIdentityKey, out string[] objectIds)
    {
        if (TryGetEntry(workshopIdOrIdentityKey, out var entry))
        {
            objectIds = entry.ObjectIds;
            return true;
        }
        objectIds = [];
        return false;
    }

    /// <summary>
    /// Resolves the effective automatic <see cref="VisualObjectEntry"/> for a wallpaper before
    /// <see cref="WallpaperTagOverrides"/> (Manual Override) is applied on top:
    /// Local VisualObjectIndex (Locked) &gt; CommunityObjectPack &gt; Local VisualObjectIndex (unlocked TinyCLIP-ViT-8M).
    /// </summary>
    internal static VisualObjectEntry? ResolveEffective(
        string? workshopId,
        string? identityKey,
        IReadOnlyDictionary<string, VisualObjectEntry>? localVisualObjects,
        CommunityObjectPack? communityObjects,
        out bool fromCommunityPack)
    {
        fromCommunityPack = false;
        VisualObjectEntry? localEntry = null;
        if (localVisualObjects is { Count: > 0 })
        {
            string? lookupKey = !string.IsNullOrWhiteSpace(identityKey)
                ? identityKey
                : VisualStyleIndex.KeyOf(workshopId, null);
            if (!string.IsNullOrWhiteSpace(lookupKey))
                localVisualObjects.TryGetValue(lookupKey, out localEntry);
        }

        if (localEntry is { Locked: true })
            return localEntry;

        if (communityObjects is { Count: > 0 }
            && communityObjects.TryGetEntry(!string.IsNullOrWhiteSpace(workshopId) ? workshopId : identityKey, out var communityEntry))
        {
            fromCommunityPack = true;
            return communityEntry;
        }

        return localEntry;
    }

    internal static bool TryNormalizeWorkshopId(string? raw, out string numericId)
    {
        numericId = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        ReadOnlySpan<char> span = raw.AsSpan().Trim();
        const string prefix = "workshop:";
        if (span.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            span = span[prefix.Length..].Trim();
        if (span.Length == 0 || span.Length > 20) return false;
        if (!ulong.TryParse(span, NumberStyles.None, CultureInfo.InvariantCulture, out ulong parsed) || parsed == 0)
            return false;
        numericId = parsed.ToString(CultureInfo.InvariantCulture);
        return true;
    }

    internal static CommunityObjectPack Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("Community object pack JSON is empty.");
        var doc = JsonSerializer.Deserialize(json, VisualStyleJsonContext.Default.CommunityObjectPackDocument)
            ?? throw new InvalidDataException("Community object pack deserialized to null.");
        return FromDocument(doc, strict: true);
    }

    internal static CommunityObjectPack LoadFromFile(string path, bool strict = false)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return strict ? throw new FileNotFoundException("Community object pack not found.", path) : Empty;

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length <= 0 || stream.Length > MaxPackBytes)
                return strict ? throw new InvalidDataException($"Community object pack size out of range: {stream.Length}") : Empty;

            var doc = JsonSerializer.Deserialize(stream, VisualStyleJsonContext.Default.CommunityObjectPackDocument);
            if (doc is null)
                return strict ? throw new InvalidDataException("Community object pack deserialized to null.") : Empty;
            return FromDocument(doc, strict);
        }
        catch (Exception ex) when (!strict && ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            System.Diagnostics.Debug.WriteLine($"CommunityObjectPack load skipped ({path}): {ex.Message}");
            return Empty;
        }
    }

    private static CommunityObjectPack FromDocument(CommunityObjectPackDocument doc, bool strict)
    {
        if (!string.Equals(doc.Format, CurrentFormat, StringComparison.OrdinalIgnoreCase)
            || doc.Version != CurrentVersion)
        {
            if (strict)
                throw new InvalidDataException($"Unsupported community object pack format/version: {doc.Format} v{doc.Version}");
            return Empty;
        }

        if (doc.Items is null || doc.Items.Count == 0)
            return Empty;

        var entries = new Dictionary<string, VisualObjectEntry>(doc.Items.Count, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (rawId, rawObjects) in doc.Items)
        {
            if (!TryNormalizeWorkshopId(rawId, out string wid))
            {
                if (strict) throw new InvalidDataException($"Invalid Workshop ID in community object pack: {rawId}");
                continue;
            }
            if (rawObjects is null || rawObjects.Length == 0) continue;

            seen.Clear();
            var canonical = new List<string>(rawObjects.Length);
            for (int i = 0; i < rawObjects.Length; i++)
            {
                string candidate = rawObjects[i];
                if (ObjectElementTaxonomy.TryGet(candidate, out var def))
                {
                    if (seen.Add(def.Id))
                        canonical.Add(def.Id);
                }
                else if (strict)
                {
                    throw new InvalidDataException($"Unknown ObjectElement ID '{candidate}' for workshop {wid}.");
                }
            }

            if (canonical.Count == 0) continue;
            entries[wid] = new VisualObjectEntry
            {
                ObjectIds = canonical.ToArray(),
                PreviewWriteTicks = 0,
                PreviewLength = 0,
                AnalyzerVersion = VisualObjectIndex.CurrentAnalyzerVersion,
                Locked = false,
                Source = CommunitySourceLabel
            };
        }

        return new CommunityObjectPack(entries);
    }

    internal static string ResolveDefaultAssetPath()
    {
        string direct = Path.Combine(AppContext.BaseDirectory, "Assets", AssetFileName);
        if (File.Exists(direct)) return direct;

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int depth = 0; depth < 6 && dir is not null; depth++, dir = dir.Parent)
        {
            string repoCandidate = Path.Combine(dir.FullName, "WallArchivist", "Assets", AssetFileName);
            if (File.Exists(repoCandidate)) return repoCandidate;
        }
        return direct;
    }

    private static CommunityObjectPack LoadDefaultPack() =>
        LoadFromFile(ResolveDefaultAssetPath(), strict: false);
}
