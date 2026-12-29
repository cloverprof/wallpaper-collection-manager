using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WallArchivist.Services;

namespace WallArchivist.Classification;

public sealed record CommunityPackManifest(
    string Format,
    string Version,
    int Revision,
    DateTimeOffset UpdatedAt,
    string PackFile,
    string Sha256,
    int WorkCount,
    int CharacterCount,
    int SceneryCount,
    int ItemCount,
    string MinAppVersion = "0.5.0")
{
    public const string CurrentFormat = "wallarchivist-community-manifest-v1";
}

public sealed record CommunitySubmissionEnvelope(
    string Format,
    DateTimeOffset CreatedAt,
    string? Contributor,
    string? Note,
    ClassificationRules Rules)
{
    public const string CurrentFormat = "wallarchivist-community-submission-v1";
}

public sealed record CommunityLocalState
{
    public bool Enabled { get; set; } = true;
    public string? InstalledVersion { get; set; }
    public int InstalledRevision { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public string? Sha256 { get; set; }
    public string Source { get; set; } = "bundled";
    public Dictionary<string, string>? CategoryRedirects { get; set; }

    public CommunityLocalState WithRedirect(FacetKey source, FacetKey target)
    {
        var map = CategoryRedirects is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(CategoryRedirects, StringComparer.Ordinal);
        string srcKey = RedirectKey(source);
        map[srcKey] = target.Id;
        foreach (string existingKey in map.Keys.ToArray())
        {
            if (existingKey.StartsWith(source.Kind + ":", StringComparison.Ordinal)
                && string.Equals(map[existingKey], source.Id, StringComparison.Ordinal))
                map[existingKey] = target.Id;
        }
        return this with { CategoryRedirects = map };
    }

    public static string RedirectKey(FacetKey key) => $"{key.Kind}:{key.Id}";
}

internal sealed record LoadedCommunityLayer(
    ClassificationRules Rules,
    CommunityLocalState State,
    string Sha256,
    bool HasDownloadedPack,
    string? Notice);

public sealed record CommunityDiagnostic(string Severity, string Code, string Message);

public sealed record CommunitySanitizeResult(
    ClassificationRules Rules,
    string DetectedFormat,
    string? Contributor,
    string? Note,
    int StrippedCustomTagItems,
    int DroppedEmptyItems,
    int StrippedEvidenceCount,
    int FilteredPoisonAliases,
    int FilteredExplicitAdultWorks,
    int AutoGuardedShortAliases,
    CommunityDiagnostic[] Diagnostics,
    int SkippedUnchangedItems = 0)
{
    public bool HasErrors => Diagnostics.Any(d => string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase));
    public int WarningCount => Diagnostics.Count(d => string.Equals(d.Severity, "warning", StringComparison.OrdinalIgnoreCase));
}

public sealed record CommunityBuildReport(
    CommunityPackManifest Manifest,
    ClassificationRules Pack,
    string PackJson,
    int SubmissionFiles,
    int ConflictItems,
    CommunityDiagnostic[] Diagnostics)
{
    public bool HasErrors => Diagnostics.Any(d => string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase));
}

internal sealed record CommunityUpdateCheckResult(
    bool Updated,
    CommunityPackManifest Manifest,
    string? PackJson,
    string EndpointUsed);

internal static class CommunityClassification
{
    public static readonly string[] DefaultManifestUrls =
    [
        "https://cdn.jsdelivr.net/gh/cloverprof/wallpaper-collection-manager@main/community/manifest.json",
        "https://raw.githubusercontent.com/cloverprof/wallpaper-collection-manager/main/community/manifest.json"
    ];

    public const string SubmissionEmail = "wallarchivist@163.com";

    public const string QuarkDriveShareUrl = "https://pan.quark.cn/s/12e0425b6c56";

    public const string CompactDeltaPrefix = "WALLARCHIVIST-DELTA:v1:";
    public const string CompactPackPrefix = "WALLARCHIVIST-PACK:v1:";

    public const string RepoCommunityDocUrl =
        "https://github.com/cloverprof/wallpaper-collection-manager/blob/main/docs/Community-Classification.md";

    public const string RepoCommunityIssueUrl =
        "https://github.com/cloverprof/wallpaper-collection-manager/issues/new?template=community-classification.yml";

    private const int MaxCompactBase64Chars = 12 * 1024 * 1024;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    private static readonly Regex CompactCodePattern = new(
        @"WALLARCHIVIST-(DELTA|PACK):v1:([A-Za-z0-9+/=]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, RegexTimeout);
    private static readonly Regex DirectJsonUrlPattern = new(
        @"https://[^\s""'<>]+?(?:\.json(?:\.gz)?)(?:\?[^\s""'<>]*)?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, RegexTimeout);

    private static readonly Regex ExplicitDlsiteIdPattern = new(@"\Arj\d{5,}\z", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ExplicitAdultTermPattern = new(
        @"(榨精|近親相|近亲相|性活|乱伦|肉便器|触手凌辱|催眠调教)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ShortAsciiTokenPattern = new(@"\A[a-z0-9]{2,3}\z", RegexOptions.Compiled);

    private static readonly (string WorkId, string LegacyCharId, string LegacyName, string TargetCharId)[]
        LegacySeedCharacterRedirects =
        [
            // v0.5.0 seed created duplicate ai-9c5d0b58796a ("约克DE") for HMS York's "幻夜绮舞" skin
            // alongside existing canonical azur-lane/york ("约克"). Only redirect unmodified legacy entries.
            ("azur-lane", "ai-9c5d0b58796a", "约克DE", "york"),
            // v0.5.0 seed also split blue-archive/vision-toki ("Toki") from canonical blue-archive/toki ("飞鸟马时").
            ("blue-archive", "vision-toki", "Toki", "toki")
        ];

    // Unmodified English seed character names localized to official Simplified Chinese (keeping English in Aliases).
    // Only applies in memory when the user's personal entry still holds the exact legacy English name.
    private static readonly (string WorkId, string CharId, string LegacyName)[]
        LegacySeedCharacterRenames =
        [
            ("arknights", "vision-schwarz", "Schwarz"),
            ("azur-lane", "vision-aegir", "Aegir"),
            ("azur-lane", "vision-laffey", "Laffey"),
            ("azur-lane", "vision-takao", "Takao"),
            ("azur-lane", "vision-manjuu", "Manjuu"),
            ("azur-lane", "ai-532f011ec89f", "Dolphin"),
            ("blue-archive", "vision-akane", "Akane"),
            ("brown-dust-2", "ai-0d517047196c", "Zenith"),
            ("brown-dust-2", "ai-152fc4dddced", "Olivier"),
            ("brown-dust-2", "ai-249c47aa90f2", "Darian"),
            ("brown-dust-2", "ai-c309191c26ca", "Yuri"),
            ("nikke", "ai-36d8324d1b77", "Rouge"),
            ("nikke", "ai-51997f8a8db2", "Guilty"),
            ("nikke", "ai-618d663af0f1", "Rose"),
            ("nikke", "ai-886ba5adc67d", "Trina"),
            ("nikke", "ai-9898304ae816", "Brid"),
            ("nikke", "ai-a4c745facd3a", "Sora"),
            ("nikke", "ai-ad313e758ba5", "Maiden"),
            ("nikke", "ai-c203c6bcb339", "Noir"),
            ("nikke", "ai-ef7f91a0a1a9", "Shifty"),
            ("nikke", "ai-f1a6a1554aa8", "Prika"),
            ("nikke", "ai-f4c44266a2df", "Velvet")
        ];

    public static string ComputeSha256(string utf8Text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeNewLines(utf8Text.TrimStart('\uFEFF')))));

    public static string SerializeCanonical(ClassificationRules rules) =>
        NormalizeNewLines(rules.ToJson());

    public static string SerializeCanonical(CommunityPackManifest manifest) =>
        NormalizeNewLines(JsonSerializer.Serialize(manifest, ClassificationJsonContext.WebIndented.CommunityPackManifest));

    public static string SerializeCanonical(CommunitySubmissionEnvelope envelope) =>
        NormalizeNewLines(JsonSerializer.Serialize(envelope, ClassificationJsonContext.WebIndented.CommunitySubmissionEnvelope));

    public static string SerializeCanonical<T>(T value)
    {
        if (ClassificationJsonContext.WebIndented.GetTypeInfo(typeof(T)) is System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
            return NormalizeNewLines(JsonSerializer.Serialize(value, typeInfo));
        return NormalizeNewLines(JsonSerializer.Serialize(value, ClassificationRules.JsonOptions));
    }

    private static string NormalizeNewLines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    public static (int Works, int Characters, int Scenery, int Items) CountStats(ClassificationRules? rules)
    {
        if (rules is null) return (0, 0, 0, 0);
        int works = rules.Works?.Length ?? 0;
        int chars = (rules.Works ?? []).Sum(w => w.Characters?.Length ?? 0);
        int scenery = rules.Scenery?.Length ?? 0;
        int items = rules.Items?.Count ?? 0;
        return (works, chars, scenery, items);
    }

    public static ClassificationRules Combine(
        ClassificationRules? community,
        ClassificationRules? personal,
        CommunityLocalState? state = null)
    {
        var effectivePersonal = personal ?? new ClassificationRules(ClassificationRules.CurrentVersion, [], [], null);
        if (state is { Enabled: false } || community is null)
            return effectivePersonal;

        var redirectedCommunity = ApplyCategoryRedirects(community, state?.CategoryRedirects);
        var normalizedPersonal = NormalizeLegacySeedPersonalEntries(redirectedCommunity, effectivePersonal, state?.CategoryRedirects);
        int ignoredPoison = 0;

        var worksById = new Dictionary<string, WorkRule>(StringComparer.Ordinal);
        foreach (var cw in redirectedCommunity.Works ?? [])
            worksById[cw.Id] = cw;

        foreach (var pw in normalizedPersonal.Works ?? [])
        {
            if (worksById.TryGetValue(pw.Id, out var cw))
            {
                var extraWorkAliases = ClassificationRules.FilterSafeAliases(cw.Aliases, ref ignoredPoison);
                if (!string.Equals(cw.Name, pw.Name, StringComparison.OrdinalIgnoreCase)
                    && !ClassificationRules.IsPoisonAlias(cw.Name))
                    extraWorkAliases.Add(cw.Name);
                var mergedAliases = ClassificationRules.MergeAliases(pw.Aliases, extraWorkAliases, pw.Name);

                var charsById = new Dictionary<string, CharacterRule>(StringComparer.Ordinal);
                foreach (var cc in cw.Characters ?? [])
                    charsById[cc.Id] = cc;

                foreach (var pc in pw.Characters ?? [])
                {
                    if (charsById.TryGetValue(pc.Id, out var cc))
                    {
                        var extraCharAliases = ClassificationRules.FilterSafeAliases(cc.Aliases, ref ignoredPoison);
                        if (!string.Equals(cc.Name, pc.Name, StringComparison.OrdinalIgnoreCase)
                            && !ClassificationRules.IsPoisonAlias(cc.Name))
                            extraCharAliases.Add(cc.Name);
                        charsById[pc.Id] = pc with
                        {
                            Aliases = ClassificationRules.MergeAliases(pc.Aliases, extraCharAliases, pc.Name),
                            RequiresWork = pc.RequiresWork || cc.RequiresWork,
                            MatchWholeWords = pc.MatchWholeWords || cc.MatchWholeWords,
                            MatchTitle = pc.MatchTitle ?? cc.MatchTitle
                        };
                    }
                    else
                    {
                        charsById[pc.Id] = pc;
                    }
                }

                worksById[pw.Id] = pw with
                {
                    Aliases = mergedAliases,
                    Characters = charsById.Count > 0 ? charsById.Values.ToArray() : null
                };
            }
            else
            {
                worksById[pw.Id] = pw;
            }
        }

        var sceneryById = new Dictionary<string, NameRule>(StringComparer.Ordinal);
        foreach (var cs in redirectedCommunity.Scenery ?? [])
            sceneryById[cs.Id] = cs;

        foreach (var ps in effectivePersonal.Scenery ?? [])
        {
            if (sceneryById.TryGetValue(ps.Id, out var cs))
            {
                var extra = new List<string>(cs.Aliases ?? []);
                if (!string.Equals(cs.Name, ps.Name, StringComparison.OrdinalIgnoreCase))
                    extra.Add(cs.Name);
                sceneryById[ps.Id] = ps with
                {
                    Aliases = ClassificationRules.MergeAliases(ps.Aliases, extra, ps.Name)
                };
            }
            else
            {
                sceneryById[ps.Id] = ps;
            }
        }

        var validCharsByWork = worksById.Values.ToDictionary(
            w => w.Id,
            w => (w.Characters ?? []).Select(c => c.Id).ToHashSet(StringComparer.Ordinal),
            StringComparer.Ordinal);

        string communityEvidenceLabel = UiText.Get("社区分类库");
        var communityEvidence = new VisualEvidence(communityEvidenceLabel, null);
        var items = new Dictionary<string, ItemLabels>(StringComparer.Ordinal);

        foreach (var (id, cItem) in redirectedCommunity.Items ?? [])
        {
            var sanitized = FilterItemToCatalog(cItem, worksById, validCharsByWork, sceneryById);
            if (sanitized is null) continue;
            items[id] = new ItemLabels(
                sanitized.WorkIds,
                sanitized.Characters,
                sanitized.SceneryIds,
                CustomTags: null,
                Vision: communityEvidence,
                WorkEvidence: null,
                ReplaceTitleWorksAndCharacters: sanitized.ReplaceTitleWorksAndCharacters == true ? true : null);
        }

        foreach (var (id, pItem) in normalizedPersonal.Items ?? [])
        {
            if (items.TryGetValue(id, out var cItem))
            {
                bool personalHasWorkOrChar = (pItem.WorkIds is { Length: > 0 })
                    || (pItem.Characters is { Length: > 0 })
                    || pItem.ReplaceTitleWorksAndCharacters == true;
                bool personalHasScenery = pItem.SceneryIds is { Length: > 0 };

                var workIds = personalHasWorkOrChar ? pItem.WorkIds : cItem.WorkIds;
                var characters = personalHasWorkOrChar ? pItem.Characters : cItem.Characters;
                var workEvidence = personalHasWorkOrChar ? pItem.WorkEvidence : null;
                bool? replaceTitle = personalHasWorkOrChar
                    ? pItem.ReplaceTitleWorksAndCharacters
                    : cItem.ReplaceTitleWorksAndCharacters;
                var sceneryIds = personalHasScenery ? pItem.SceneryIds : cItem.SceneryIds;
                var vision = !personalHasWorkOrChar && (workIds is { Length: > 0 } || characters is { Length: > 0 })
                    ? communityEvidence
                    : (!personalHasScenery && sceneryIds is { Length: > 0 } && pItem.Vision is null
                        ? communityEvidence
                        : pItem.Vision);

                items[id] = new ItemLabels(
                    workIds,
                    characters,
                    sceneryIds,
                    pItem.CustomTags,
                    vision,
                    workEvidence,
                    replaceTitle);
            }
            else
            {
                items[id] = pItem;
            }
        }

        return new ClassificationRules(
            ClassificationRules.CurrentVersion,
            worksById.Values.ToArray(),
            sceneryById.Values.ToArray(),
            items.Count > 0 ? items : null);
    }

    internal static (ClassificationRules PersonalRules, PatchMergeSummary Summary, KeyValuePair<string, ItemVisualPatch>[] VisualOverrides) MergePatchWithVisuals(
        ClassificationRules personal,
        ClassificationRules? community,
        string rawText)
    {
        var (cleaned, summary, visuals, _) = MergePatchWithOverrides(personal, community, rawText);
        return (cleaned, summary, visuals);
    }

    internal static (
        ClassificationRules PersonalRules,
        PatchMergeSummary Summary,
        KeyValuePair<string, ItemVisualPatch>[] VisualOverrides,
        ItemRatingPatch[] RatingOverrides) MergePatchWithOverrides(
        ClassificationRules personal,
        ClassificationRules? community,
        string rawText)
    {
        var rawPatch = ClassificationRules.ParsePatchPayload(ClassificationRules.ExtractJsonPayload(rawText));
        var (merged, summary) = MergePatchIntoPersonalParsed(personal, community, rawPatch);
        var (cleaned, _) = merged.ExtractAndStripVisualOverrides();
        (cleaned, _) = cleaned.ExtractAndStripRatingOverrides();

        if (summary.VisualOverrides == 0 && summary.RatingOverrides == 0)
            return (cleaned, summary, [], []);

        var visualByKey = summary.VisualOverrides > 0
            ? new Dictionary<string, ItemVisualPatch>(StringComparer.OrdinalIgnoreCase)
            : null;
        var ratingById = summary.RatingOverrides > 0
            ? new Dictionary<string, ItemRatingPatch>(StringComparer.Ordinal)
            : null;

        foreach (var (rawKey, rawLabels) in rawPatch.Items ?? [])
        {
            if (rawLabels is null) continue;
            string itemId = (rawKey ?? "").Trim();
            if (itemId.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase))
                itemId = itemId["workshop:".Length..].Trim();
            if (!ulong.TryParse(itemId, out ulong numericId) || numericId == 0) continue;
            string canonicalId = numericId.ToString();

            if (visualByKey is not null && rawLabels.Visual is { } rawVisual && (rawVisual.HasAnyDimension || rawVisual.Lock is not null))
            {
                string key = VisualStyleIndex.KeyOf(canonicalId, null)!;
                var normalized = rawVisual.Normalize();
                normalized.Validate(canonicalId);
                visualByKey[key] = visualByKey.TryGetValue(key, out var prev)
                    ? ClassificationRules.MergeVisualPatches(prev, normalized)!
                    : normalized;
            }

            if (ratingById is not null && rawLabels.Rating is not null)
            {
                rawLabels.ValidateRating(canonicalId);
                if (WallpaperContentRatings.TryParsePatchRating(rawLabels.Rating, out var rating)
                    && WallpaperContentRatings.TryParseRatingBasis(rawLabels.RatingBasis, out string basis))
                {
                    ratingById[canonicalId] = new ItemRatingPatch(canonicalId, rating, basis);
                }
            }
        }

        return (
            cleaned,
            summary,
            visualByKey?.ToArray() ?? [],
            ratingById?.Values.ToArray() ?? []);
    }

    public static (ClassificationRules PersonalRules, PatchMergeSummary Summary) MergePatchIntoPersonal(
        ClassificationRules personal,
        ClassificationRules? community,
        string rawText)
    {
        var patch = ClassificationRules.ParsePatchPayload(ClassificationRules.ExtractJsonPayload(rawText));
        return MergePatchIntoPersonalParsed(personal, community, patch);
    }

    internal static (ClassificationRules PersonalRules, PatchMergeSummary Summary) MergePatchIntoPersonalParsed(
        ClassificationRules personal,
        ClassificationRules? community,
        ClassificationRules patch)
    {
        if (community is null || ((community.Works is not { Length: > 0 }) && (community.Scenery is not { Length: > 0 })))
            return personal.MergeWithParsedPatch(patch);

        var communityCatalogOnly = community with { Items = null };
        var catalogBase = Combine(communityCatalogOnly, personal with { Items = null }) with { Items = personal.Items };
        var (fullMerged, summary) = catalogBase.MergeWithParsedPatch(patch);

        var keepWorks = new HashSet<string>(StringComparer.Ordinal);
        var keepChars = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var keepScenery = new HashSet<string>(StringComparer.Ordinal);

        static void MarkChar(Dictionary<string, HashSet<string>> map, string workId, string charId)
        {
            if (!map.TryGetValue(workId, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                map[workId] = set;
            }
            set.Add(charId);
        }

        foreach (var w in personal.Works ?? [])
        {
            keepWorks.Add(w.Id);
            foreach (var c in w.Characters ?? [])
                MarkChar(keepChars, w.Id, c.Id);
        }
        foreach (var s in personal.Scenery ?? [])
            keepScenery.Add(s.Id);

        foreach (var item in fullMerged.Items?.Values ?? Enumerable.Empty<ItemLabels>())
        {
            foreach (var wid in item.WorkIds ?? []) keepWorks.Add(wid);
            foreach (var ch in item.Characters ?? [])
            {
                keepWorks.Add(ch.WorkId);
                MarkChar(keepChars, ch.WorkId, ch.CharacterId);
            }
            foreach (var sid in item.SceneryIds ?? []) keepScenery.Add(sid);
        }

        var baseWorkById = (catalogBase.Works ?? []).ToDictionary(w => w.Id, StringComparer.Ordinal);
        foreach (var w in fullMerged.Works ?? [])
        {
            if (!baseWorkById.TryGetValue(w.Id, out var bw))
            {
                keepWorks.Add(w.Id);
                foreach (var c in w.Characters ?? []) MarkChar(keepChars, w.Id, c.Id);
                continue;
            }

            if (!string.Equals(w.Name, bw.Name, StringComparison.Ordinal)
                || !StringSetEqual(w.Aliases, bw.Aliases))
                keepWorks.Add(w.Id);

            var baseCharById = (bw.Characters ?? []).ToDictionary(c => c.Id, StringComparer.Ordinal);
            foreach (var c in w.Characters ?? [])
            {
                if (!baseCharById.TryGetValue(c.Id, out var bc)
                    || !string.Equals(c.Name, bc.Name, StringComparison.Ordinal)
                    || !StringSetEqual(c.Aliases, bc.Aliases)
                    || c.RequiresWork != bc.RequiresWork
                    || c.MatchWholeWords != bc.MatchWholeWords
                    || c.MatchTitle != bc.MatchTitle)
                {
                    keepWorks.Add(w.Id);
                    MarkChar(keepChars, w.Id, c.Id);
                }
            }
        }

        var baseSceneryById = (catalogBase.Scenery ?? []).ToDictionary(s => s.Id, StringComparer.Ordinal);
        foreach (var s in fullMerged.Scenery ?? [])
        {
            if (!baseSceneryById.TryGetValue(s.Id, out var bs)
                || !string.Equals(s.Name, bs.Name, StringComparison.Ordinal)
                || !StringSetEqual(s.Aliases, bs.Aliases))
                keepScenery.Add(s.Id);
        }

        var prunedWorks = new List<WorkRule>();
        foreach (var w in fullMerged.Works ?? [])
        {
            if (!keepWorks.Contains(w.Id)) continue;
            var keptCharSet = keepChars.GetValueOrDefault(w.Id);
            var keptChars = keptCharSet is null
                ? null
                : (w.Characters ?? []).Where(c => keptCharSet.Contains(c.Id)).ToArray();
            prunedWorks.Add(w with { Characters = keptChars is { Length: > 0 } ? keptChars : null });
        }

        var prunedScenery = (fullMerged.Scenery ?? []).Where(s => keepScenery.Contains(s.Id)).ToArray();
        var pruned = new ClassificationRules(
            ClassificationRules.CurrentVersion,
            prunedWorks.ToArray(),
            prunedScenery,
            fullMerged.Items is { Count: > 0 } ? fullMerged.Items : null);

        var validated = ClassificationRules.Parse(pruned.ToJson());
        return (validated, summary);
    }

    public static ClassificationRules EnsureDefinitionsInPersonal(
        ClassificationRules personal,
        ClassificationRules? community,
        IEnumerable<FacetKey> keys)
    {
        if (community is null) return personal;
        var works = (personal.Works ?? []).ToList();
        var workIndex = works.Select((w, i) => (w.Id, i)).ToDictionary(p => p.Id, p => p.i, StringComparer.Ordinal);
        var communityWorks = (community.Works ?? []).ToDictionary(w => w.Id, StringComparer.Ordinal);

        var scenery = (personal.Scenery ?? []).ToList();
        var sceneryIds = scenery.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var communityScenery = (community.Scenery ?? []).ToDictionary(s => s.Id, StringComparer.Ordinal);

        bool changed = false;
        foreach (var key in keys)
        {
            switch (key.Kind)
            {
                case FacetKind.Work:
                    if (!workIndex.ContainsKey(key.Id) && communityWorks.TryGetValue(key.Id, out var cw))
                    {
                        workIndex[cw.Id] = works.Count;
                        works.Add(cw);
                        changed = true;
                    }
                    break;
                case FacetKind.Character:
                {
                    int slash = key.Id.IndexOf('/');
                    if (slash <= 0 || slash >= key.Id.Length - 1) break;
                    string wid = key.Id[..slash];
                    string cid = key.Id[(slash + 1)..];
                    if (!workIndex.TryGetValue(wid, out int wi))
                    {
                        if (!communityWorks.TryGetValue(wid, out var parentCw)) break;
                        wi = works.Count;
                        workIndex[wid] = wi;
                        works.Add(parentCw);
                        changed = true;
                    }
                    else if ((works[wi].Characters ?? []).All(c => !string.Equals(c.Id, cid, StringComparison.Ordinal))
                        && communityWorks.TryGetValue(wid, out var parentCw)
                        && (parentCw.Characters ?? []).FirstOrDefault(c => string.Equals(c.Id, cid, StringComparison.Ordinal)) is { } cc)
                    {
                        works[wi] = works[wi] with { Characters = [..(works[wi].Characters ?? []), cc] };
                        changed = true;
                    }
                    break;
                }
                case FacetKind.Scenery:
                    if (!sceneryIds.Contains(key.Id) && communityScenery.TryGetValue(key.Id, out var cs))
                    {
                        sceneryIds.Add(cs.Id);
                        scenery.Add(cs);
                        changed = true;
                    }
                    break;
            }
        }

        if (!changed) return personal;
        return ClassificationRules.Parse((personal with
        {
            Works = works.ToArray(),
            Scenery = scenery.ToArray()
        }).ToJson());
    }

    public static CommunitySanitizeResult SanitizeAndValidate(
        string rawText,
        ClassificationRules? baselineCatalog = null,
        bool excludeExplicitAdultWorks = false)
    {
        var diagnostics = new List<CommunityDiagnostic>();
        var emptyRules = new ClassificationRules(ClassificationRules.CurrentVersion, [], [], null);

        string payload;
        bool decodedFromCompactCode = false;
        if (TryExtractCompactCode(rawText, out string compactJson, out bool compactIsDelta))
        {
            payload = compactJson;
            decodedFromCompactCode = true;
            diagnostics.Add(new("info", "INFO_DECODED_COMPACT_CODE",
                compactIsDelta
                    ? UiText.Get("已从评论区压缩短码（增量包）解压分类数据。")
                    : UiText.Get("已从评论区压缩短码（全量包）解压分类数据。")));
        }
        else
        {
            try
            {
                payload = ClassificationRules.ExtractJsonPayload(rawText);
            }
            catch (InvalidDataException ex)
            {
                diagnostics.Add(new("error", "ERR_EMPTY_OR_INVALID_JSON", ex.Message));
                return new(emptyRules, "unknown", null, null, 0, 0, 0, 0, 0, 0, diagnostics.ToArray());
            }
        }

        string detectedFormat = decodedFromCompactCode ? "compact-code" : "classification-rules";
        string? contributor = null;
        string? note = null;
        string rulesPayloadToMerge = payload;
        int strippedCustomTagItems = 0;
        int droppedEmptyItems = 0;
        int strippedEvidenceCount = 0;
        int filteredExplicitAdultWorks = 0;
        int autoGuardedShortAliases = 0;

        try
        {
            using var doc = JsonDocument.Parse(payload, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });

            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                diagnostics.Add(new("error", "ERR_ROOT_NOT_OBJECT", UiText.Get("提交内容根节点必须是 JSON 对象。")));
                return new(emptyRules, "unknown", null, null, 0, 0, 0, 0, 0, 0, diagnostics.ToArray());
            }

            var root = doc.RootElement;
            string? format = TryGetString(root, "format");

            if (string.Equals(format, "wallarchivist-ai-compact-v1", StringComparison.OrdinalIgnoreCase)
                || (HasProperty(root, "entries") && HasProperty(root, "ruleCatalog")
                    && !HasProperty(root, "works") && !HasProperty(root, "items")))
            {
                diagnostics.Add(new("error", "ERR_INPUT_NOT_RESULT",
                    UiText.Get("检测到这是导出给 AI 的待分类输入文件，不是分类结果包。请使用「导出社区分类贡献包」或提交 AI 返回的分类 JSON。")));
                return new(emptyRules, "ai-compact-input", null, null, 0, 0, 0, 0, 0, 0, diagnostics.ToArray());
            }

            if (string.Equals(format, WallpaperSharePack.CurrentFormat, StringComparison.OrdinalIgnoreCase))
            {
                detectedFormat = "share-pack";
                var sharePack = WallpaperSharePack.Parse(payload);
                note = sharePack.Note;
                var extractedItems = new Dictionary<string, ItemLabels>(StringComparer.Ordinal);
                foreach (var entry in sharePack.Items)
                {
                    if (entry.CustomTags is { Length: > 0 }) strippedCustomTagItems++;
                    bool hasObjective = (entry.WorkIds is { Length: > 0 })
                        || (entry.Characters is { Length: > 0 })
                        || (entry.SceneryIds is { Length: > 0 })
                        || entry.ReplaceTitleMatches == true;
                    if (!hasObjective)
                    {
                        droppedEmptyItems++;
                        continue;
                    }
                    extractedItems[entry.WorkshopId] = new ItemLabels(
                        entry.WorkIds,
                        entry.Characters,
                        entry.SceneryIds,
                        CustomTags: null,
                        Vision: null,
                        WorkEvidence: null,
                        ReplaceTitleWorksAndCharacters: entry.ReplaceTitleMatches == true ? true : null);
                }

                var extractedRules = new ClassificationRules(
                    ClassificationRules.CurrentVersion,
                    sharePack.Rules?.Works,
                    sharePack.Rules?.Scenery,
                    extractedItems.Count > 0 ? extractedItems : null);
                rulesPayloadToMerge = extractedRules.ToJson();
                diagnostics.Add(new("info", "INFO_EXTRACTED_FROM_SHARE_PACK",
                    UiText.Get("已自动从壁纸分享包提取客观分类标签，并剥离标题、显示名、私人标签与壁纸集结构。")));
            }
            else if (string.Equals(format, CommunitySubmissionEnvelope.CurrentFormat, StringComparison.OrdinalIgnoreCase))
            {
                detectedFormat = "community-submission";
                contributor = TryGetString(root, "contributor");
                note = TryGetString(root, "note");
                if (TryGetProperty(root, "rules", out var rulesElem) && rulesElem.ValueKind == JsonValueKind.Object)
                    rulesPayloadToMerge = rulesElem.GetRawText();
                else
                {
                    diagnostics.Add(new("error", "ERR_MISSING_RULES", UiText.Get("社区贡献包缺少 rules 对象。")));
                    return new(emptyRules, detectedFormat, contributor, note, 0, 0, 0, 0, 0, 0, diagnostics.ToArray());
                }
            }
            else
            {
                detectedFormat = HasProperty(root, "version") ? "classification-rules" : "ai-delta-patch";
                if (TryGetProperty(root, "rules", out var unwrapped) && unwrapped.ValueKind == JsonValueKind.Object
                    && !HasProperty(root, "works") && !HasProperty(root, "scenery") && !HasProperty(root, "items"))
                {
                    rulesPayloadToMerge = unwrapped.GetRawText();
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            diagnostics.Add(new("error", "ERR_JSON_SYNTAX", UiText.Format($"JSON 解析失败：{ex.Message}")));
            return new(emptyRules, detectedFormat, contributor, note, 0, 0, 0, 0, 0, 0, diagnostics.ToArray());
        }

        ClassificationRules baselineCatalogOnly = baselineCatalog is null
            ? emptyRules
            : baselineCatalog with { Items = null };

        ClassificationRules mergedWithBaseline;
        PatchMergeSummary mergeSummary;
        try
        {
            (mergedWithBaseline, mergeSummary) = baselineCatalogOnly.MergeWithPatch(rulesPayloadToMerge);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            diagnostics.Add(new("error", "ERR_VALIDATION", ex.Message));
            return new(emptyRules, detectedFormat, contributor, note, strippedCustomTagItems, droppedEmptyItems,
                strippedEvidenceCount, 0, 0, 0, diagnostics.ToArray());
        }

        int filteredPoisonAliases = mergeSummary.SkippedGenericAliases;
        if (filteredPoisonAliases > 0)
            diagnostics.Add(new("info", "INFO_FILTERED_POISON_ALIASES",
                UiText.Format($"已自动过滤 {filteredPoisonAliases:N0} 个泛词别名。")));

        // Identify explicit adult works to exclude if requested
        var blockedWorkIds = new HashSet<string>(StringComparer.Ordinal);
        if (excludeExplicitAdultWorks)
        {
            foreach (var work in mergedWithBaseline.Works ?? [])
            {
                if (IsExplicitAdultWork(work))
                {
                    blockedWorkIds.Add(work.Id);
                    filteredExplicitAdultWorks++;
                    diagnostics.Add(new("warning", "WARN_FILTERED_EXPLICIT_WORK",
                        UiText.Format($"已自动过滤成人级词条：{work.Id}")));
                }
            }
        }

        // Clean items: strip customTags, vision, workEvidence, character evidence, blocked works, and items identical to baselineCatalog
        var baselineItems = baselineCatalog?.Items;
        int skippedUnchangedItems = 0;
        var cleanedItems = new Dictionary<string, ItemLabels>(StringComparer.Ordinal);
        foreach (var (wid, rawItem) in mergedWithBaseline.Items ?? [])
        {
            if (rawItem.CustomTags is { Length: > 0 })
                strippedCustomTagItems++;
            if (rawItem.Vision is not null || rawItem.Visual is not null || rawItem.HasRatingOverride
                || rawItem.WorkEvidence is { Count: > 0 }
                || (rawItem.Characters ?? []).Any(c => !string.IsNullOrWhiteSpace(c.Evidence)))
                strippedEvidenceCount++;

            var workIds = (rawItem.WorkIds ?? [])
                .Where(id => !blockedWorkIds.Contains(id))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToArray();
            var characters = (rawItem.Characters ?? [])
                .Where(c => !blockedWorkIds.Contains(c.WorkId))
                .Select(c => new CharacterReference(c.WorkId, c.CharacterId, Evidence: null))
                .DistinctBy(c => (c.WorkId, c.CharacterId))
                .OrderBy(c => c.WorkId, StringComparer.Ordinal)
                .ThenBy(c => c.CharacterId, StringComparer.Ordinal)
                .ToArray();
            var sceneryIds = (rawItem.SceneryIds ?? [])
                .Distinct(StringComparer.Ordinal)
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToArray();
            bool replaceTitle = rawItem.ReplaceTitleWorksAndCharacters == true;

            if (workIds.Length == 0 && characters.Length == 0 && sceneryIds.Length == 0 && !replaceTitle)
            {
                droppedEmptyItems++;
                continue;
            }

            var candidate = new ItemLabels(
                workIds.Length > 0 ? workIds : null,
                characters.Length > 0 ? characters : null,
                sceneryIds.Length > 0 ? sceneryIds : null,
                CustomTags: null,
                Vision: null,
                WorkEvidence: null,
                ReplaceTitleWorksAndCharacters: replaceTitle ? true : null);

            if (baselineItems is not null
                && baselineItems.TryGetValue(wid, out var baselineItem)
                && ItemsObjectivelyEqual(candidate, baselineItem))
            {
                skippedUnchangedItems++;
                continue;
            }

            cleanedItems[wid] = candidate;
        }

        // Determine which works/characters/scenery to retain:
        // If baselineCatalog is null, keep all non-blocked works/scenery.
        // If baselineCatalog is provided, keep works/characters/scenery that are new, modified vs baseline, OR referenced by cleanedItems.
        var baseWorkById = (baselineCatalogOnly.Works ?? []).ToDictionary(w => w.Id, StringComparer.Ordinal);
        var baseSceneryById = (baselineCatalogOnly.Scenery ?? []).ToDictionary(s => s.Id, StringComparer.Ordinal);

        var referencedWorks = new HashSet<string>(StringComparer.Ordinal);
        var referencedChars = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var referencedScenery = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in cleanedItems.Values)
        {
            foreach (var wid in item.WorkIds ?? []) referencedWorks.Add(wid);
            foreach (var ch in item.Characters ?? [])
            {
                referencedWorks.Add(ch.WorkId);
                if (!referencedChars.TryGetValue(ch.WorkId, out var set))
                {
                    set = new HashSet<string>(StringComparer.Ordinal);
                    referencedChars[ch.WorkId] = set;
                }
                set.Add(ch.CharacterId);
            }
            foreach (var sid in item.SceneryIds ?? []) referencedScenery.Add(sid);
        }

        var finalWorks = new List<WorkRule>();
        foreach (var work in (mergedWithBaseline.Works ?? []).OrderBy(w => w.Id, StringComparer.Ordinal))
        {
            if (blockedWorkIds.Contains(work.Id)) continue;
            bool isNewWork = !baseWorkById.TryGetValue(work.Id, out var baseWork);
            bool workMetaChanged = isNewWork || !StringSetEqual(work.Aliases, baseWork!.Aliases);
            var baseChars = isNewWork
                ? new Dictionary<string, CharacterRule>(StringComparer.Ordinal)
                : (baseWork!.Characters ?? []).ToDictionary(c => c.Id, StringComparer.Ordinal);

            if (isNewWork && HasRiskyShortWorkTerm(work))
            {
                diagnostics.Add(new("warning", "WARN_SHORT_WORK_ALIAS",
                    UiText.Format($"新增作品 {work.Id}（{work.Name}）包含较短匹配词，请人工核对是否容易误伤普通标题。")));
            }

            var refCharSet = referencedChars.GetValueOrDefault(work.Id);
            var keptChars = new List<CharacterRule>();
            foreach (var ch in (work.Characters ?? []).OrderBy(c => c.Id, StringComparer.Ordinal))
            {
                bool isNewChar = !baseChars.TryGetValue(ch.Id, out var baseChar);
                bool charChanged = isNewChar
                    || !StringSetEqual(ch.Aliases, baseChar!.Aliases)
                    || ch.RequiresWork != baseChar.RequiresWork
                    || ch.MatchWholeWords != baseChar.MatchWholeWords
                    || ch.MatchTitle != baseChar.MatchTitle;
                bool isRefChar = refCharSet?.Contains(ch.Id) == true;

                if (baselineCatalog is not null && !charChanged && !isRefChar)
                    continue;

                var guardedChar = ch;
                if (isNewChar && NeedsShortAsciiWordGuard(ch))
                {
                    guardedChar = ch with { MatchWholeWords = true };
                    autoGuardedShortAliases++;
                    diagnostics.Add(new("warning", "WARN_SHORT_CHAR_ALIAS_GUARDED",
                        UiText.Format($"角色 {work.Id}/{ch.Id}（{ch.Name}）含 2-3 位短英文名，已自动开启全词匹配防误判。")));
                }
                keptChars.Add(guardedChar);
            }

            bool keepWork = baselineCatalog is null
                || workMetaChanged
                || keptChars.Count > 0
                || referencedWorks.Contains(work.Id);
            if (!keepWork) continue;

            var sortedAliases = work.Aliases is { Length: > 0 }
                ? work.Aliases.Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                : null;
            finalWorks.Add(work with
            {
                Aliases = sortedAliases,
                Characters = keptChars.Count > 0 ? keptChars.ToArray() : null
            });
        }

        var finalScenery = new List<NameRule>();
        foreach (var scene in (mergedWithBaseline.Scenery ?? []).OrderBy(s => s.Id, StringComparer.Ordinal))
        {
            bool isNewScene = !baseSceneryById.TryGetValue(scene.Id, out var baseScene);
            bool sceneChanged = isNewScene || !StringSetEqual(scene.Aliases, baseScene!.Aliases);
            if (baselineCatalog is not null && !sceneChanged && !referencedScenery.Contains(scene.Id))
                continue;
            finalScenery.Add(scene);
        }

        var orderedItems = cleanedItems.Count > 0
            ? cleanedItems
                .OrderBy(pair => ulong.TryParse(pair.Key, NumberStyles.None, CultureInfo.InvariantCulture, out ulong n) ? n : ulong.MaxValue)
                .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
            : null;

        var sanitizedRules = new ClassificationRules(
            ClassificationRules.CurrentVersion,
            finalWorks.ToArray(),
            finalScenery.ToArray(),
            orderedItems);

        try
        {
            sanitizedRules = ClassificationRules.Parse(sanitizedRules.ToJson());
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            diagnostics.Add(new("error", "ERR_FINAL_VALIDATION", ex.Message));
            return new(emptyRules, detectedFormat, contributor, note, strippedCustomTagItems, droppedEmptyItems,
                strippedEvidenceCount, filteredPoisonAliases, filteredExplicitAdultWorks, autoGuardedShortAliases,
                diagnostics.ToArray());
        }

        if (strippedCustomTagItems > 0 || strippedEvidenceCount > 0)
        {
            diagnostics.Add(new("info", "INFO_STRIPPED_PRIVATE_FIELDS",
                UiText.Format($"已自动剥离 {strippedCustomTagItems:N0} 条私人自定义标签与 {strippedEvidenceCount:N0} 条本地依据线索。")));
        }
        if (droppedEmptyItems > 0)
        {
            diagnostics.Add(new("info", "INFO_DROPPED_EMPTY_ITEMS",
                UiText.Format($"已跳过 {droppedEmptyItems:N0} 条缺少客观作品、角色或景色标签的空条目。")));
        }
        if (skippedUnchangedItems > 0)
        {
            diagnostics.Add(new("info", "INFO_SKIPPED_UNCHANGED_ITEMS",
                UiText.Format($"已自动跳过 {skippedUnchangedItems:N0} 条与当前社区库完全一致的壁纸，仅保留新增或修正项。")));
        }

        return new CommunitySanitizeResult(
            sanitizedRules,
            detectedFormat,
            contributor,
            note,
            strippedCustomTagItems,
            droppedEmptyItems,
            strippedEvidenceCount,
            filteredPoisonAliases,
            filteredExplicitAdultWorks,
            autoGuardedShortAliases,
            diagnostics.ToArray(),
            skippedUnchangedItems);
    }

    public static CommunityBuildReport BuildCommunityPack(
        string communityDirectory,
        string? versionOverride = null,
        int? revisionOverride = null)
    {
        var diagnostics = new List<CommunityDiagnostic>();
        string submissionsDir = Path.Combine(communityDirectory, "submissions");
        string overridesPath = Path.Combine(communityDirectory, "overrides.json");
        string manifestPath = Path.Combine(communityDirectory, "manifest.json");

        int existingRevision = 0;
        if (File.Exists(manifestPath))
        {
            try
            {
                using var manifestStream = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                var prev = JsonSerializer.Deserialize(manifestStream, ClassificationJsonContext.WebIndented.CommunityPackManifest);
                if (prev is not null) existingRevision = prev.Revision;
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                diagnostics.Add(new("warning", "WARN_PREVIOUS_MANIFEST_UNREADABLE",
                    $"Previous manifest could not be read: {ex.Message}"));
            }
        }

        string[] submissionFiles = Directory.Exists(submissionsDir)
            ? Directory.GetFiles(submissionsDir, "*.json", SearchOption.TopDirectoryOnly)
                .OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal)
                .ToArray()
            : [];

        if (submissionFiles.Length == 0)
            diagnostics.Add(new("warning", "WARN_NO_SUBMISSIONS", "No submission JSON files found under community/submissions/."));

        var mergedCatalog = new ClassificationRules(ClassificationRules.CurrentVersion, [], [], null);
        var perItemVotes = new Dictionary<string, List<(string Source, ItemLabels Labels)>>(StringComparer.Ordinal);
        int processedCount = 0;

        foreach (string file in submissionFiles)
        {
            string fileName = Path.GetFileName(file);
            CommunitySanitizeResult sanitized;
            using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            using (var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                sanitized = SanitizeAndValidate(sr.ReadToEnd(), baselineCatalog: mergedCatalog, excludeExplicitAdultWorks: false);

            foreach (var diag in sanitized.Diagnostics)
                diagnostics.Add(diag with { Message = $"[{fileName}] {diag.Message}" });

            if (sanitized.HasErrors)
                continue;

            processedCount++;
            var catalogDelta = sanitized.Rules with { Items = null };
            mergedCatalog = mergedCatalog.MergeWithPatch(catalogDelta.ToJson()).Rules with { Items = null };

            foreach (var (wid, labels) in sanitized.Rules.Items ?? [])
            {
                if (!perItemVotes.TryGetValue(wid, out var votes))
                {
                    votes = [];
                    perItemVotes[wid] = votes;
                }
                votes.Add((fileName, labels));
            }
        }

        // Apply optional maintainer authoritative overrides.json
        Dictionary<string, ItemLabels>? authoritativeItems = null;
        if (File.Exists(overridesPath))
        {
            CommunitySanitizeResult overrideResult;
            using (var fs = new FileStream(overridesPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            using (var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                overrideResult = SanitizeAndValidate(sr.ReadToEnd(), baselineCatalog: mergedCatalog, excludeExplicitAdultWorks: false);
            foreach (var diag in overrideResult.Diagnostics)
                diagnostics.Add(diag with { Message = $"[overrides.json] {diag.Message}" });

            if (!overrideResult.HasErrors)
            {
                mergedCatalog = mergedCatalog.MergeWithPatch((overrideResult.Rules with { Items = null }).ToJson()).Rules with { Items = null };
                authoritativeItems = overrideResult.Rules.Items;
            }
        }

        var validWorks = (mergedCatalog.Works ?? []).ToDictionary(w => w.Id, StringComparer.Ordinal);
        var validCharsByWork = validWorks.Values.ToDictionary(
            w => w.Id,
            w => (w.Characters ?? []).Select(c => c.Id).ToHashSet(StringComparer.Ordinal),
            StringComparer.Ordinal);
        var validScenery = (mergedCatalog.Scenery ?? []).ToDictionary(s => s.Id, StringComparer.Ordinal);

        var finalItems = new Dictionary<string, ItemLabels>(StringComparer.Ordinal);
        int conflictItems = 0;

        foreach (var wid in perItemVotes.Keys
            .Concat(authoritativeItems?.Keys ?? Enumerable.Empty<string>())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(k => ulong.TryParse(k, NumberStyles.None, CultureInfo.InvariantCulture, out ulong n) ? n : ulong.MaxValue)
            .ThenBy(k => k, StringComparer.Ordinal))
        {
            if (authoritativeItems is not null && authoritativeItems.TryGetValue(wid, out var overrideItem))
            {
                var cleanOverride = FilterItemToCatalog(overrideItem, validWorks, validCharsByWork, validScenery);
                if (cleanOverride is not null) finalItems[wid] = cleanOverride;
                continue;
            }

            var votes = perItemVotes[wid];
            if (votes.Count == 1)
            {
                var clean = FilterItemToCatalog(votes[0].Labels, validWorks, validCharsByWork, validScenery);
                if (clean is not null) finalItems[wid] = clean;
                continue;
            }

            var resolved = ResolveItemVotes(wid, votes, validWorks, validCharsByWork, validScenery, diagnostics, ref conflictItems);
            if (resolved is not null)
                finalItems[wid] = resolved;
        }

        var sortedWorks = (mergedCatalog.Works ?? [])
            .OrderBy(w => w.Id, StringComparer.Ordinal)
            .Select(w => w with
            {
                Characters = w.Characters is { Length: > 0 }
                    ? w.Characters.OrderBy(c => c.Id, StringComparer.Ordinal).ToArray()
                    : null
            })
            .ToArray();
        var sortedScenery = (mergedCatalog.Scenery ?? [])
            .OrderBy(s => s.Id, StringComparer.Ordinal)
            .ToArray();

        var finalPack = ClassificationRules.Parse(new ClassificationRules(
            ClassificationRules.CurrentVersion,
            sortedWorks,
            sortedScenery,
            finalItems.Count > 0 ? finalItems : null).ToJson());

        string packJson = SerializeCanonical(finalPack);
        string sha256 = ComputeSha256(packJson);
        var stats = CountStats(finalPack);

        int revision = revisionOverride ?? Math.Max(1, existingRevision == 0 ? 1 : existingRevision);
        string version = !string.IsNullOrWhiteSpace(versionOverride)
            ? versionOverride.Trim()
            : $"{DateTimeOffset.UtcNow:yyyy.MM.dd}.{revision}";

        var manifest = new CommunityPackManifest(
            CommunityPackManifest.CurrentFormat,
            version,
            revision,
            DateTimeOffset.UtcNow,
            "community-classification.json",
            sha256,
            stats.Works,
            stats.Characters,
            stats.Scenery,
            stats.Items);

        return new CommunityBuildReport(manifest, finalPack, packJson, processedCount, conflictItems, diagnostics.ToArray());
    }

    public static (string Json, CommunitySanitizeResult Report, int CandidateWallpaperCount) ExportContributionFromLibrary(
        IReadOnlyList<WallpaperInfo> scope,
        bool excludeMature,
        ClassificationRules effectiveRules,
        ClassificationIndex index,
        ClassificationRules? communityBaseline,
        string? contributor = null,
        string? note = null,
        IReadOnlyList<ClassificationHistory.Contribution>? history = null)
    {
        var allowedRatings = excludeMature
            ? WallpaperRatingFilter.Everyone | WallpaperRatingFilter.Questionable | WallpaperRatingFilter.Unknown
            : WallpaperRatingFilter.All;

        var validWallpapers = scope
            .Where(w => allowedRatings.Allows(w.EffectiveRating) && !string.IsNullOrEmpty(w.ProjectJsonPath))
            .Select(w => (Wallpaper: w, Id: WorkshopSubscriptions.IdOf(w)))
            .Where(pair => pair.Id != 0)
            .DistinctBy(pair => pair.Id)
            .ToArray();

        var baseWorksById = (effectiveRules.Works ?? []).ToDictionary(w => w.Id, StringComparer.Ordinal);
        var baseSceneryById = (effectiveRules.Scenery ?? []).ToDictionary(s => s.Id, StringComparer.Ordinal);
        var workMap = new Dictionary<string, WorkRule>(StringComparer.Ordinal);
        var charMapByWork = new Dictionary<string, Dictionary<string, CharacterRule>>(StringComparer.Ordinal);
        var sceneryMap = new Dictionary<string, NameRule>(StringComparer.Ordinal);
        var rawItems = new Dictionary<string, ItemLabels>(StringComparer.Ordinal);

        foreach (var (wp, numId) in validWallpapers)
        {
            string wid = numId.ToString(CultureInfo.InvariantCulture);
            var effective = index.GetTags(wp.ProjectJsonPath!).ToArray();
            var automatic = index.GetAutomaticTags(wp.ProjectJsonPath!).ToArray();
            var effectiveKeys = effective.Select(t => t.Key).ToHashSet();

            bool replaceTitle = automatic.Any(t =>
                t.Key.Kind is FacetKind.Work or FacetKind.Character
                && t.Key.Id.Length > 0
                && !effectiveKeys.Contains(t.Key));
            AddItem(wid, effective, replaceTitle || effectiveRules.Items?.GetValueOrDefault(wid)?.ReplaceTitleWorksAndCharacters == true);
        }

        int historyCount = 0;
        var present = history is { Count: > 0 } ? scope.Select(w => w.WorkshopId).OfType<string>().ToHashSet(StringComparer.Ordinal) : null;
        foreach (var past in history ?? [])
        {
            if (present?.Contains(past.Id) == true || rawItems.ContainsKey(past.Id)) continue;
            AddItem(past.Id, past.Tags, past.ReplaceTitle);
            historyCount++;
        }

        void AddItem(string wid, ClassificationTag[] effective, bool replaceTitle)
        {

            var itemWorkIds = new List<string>();
            var itemWorkSeen = new HashSet<string>(StringComparer.Ordinal);
            var itemChars = new List<CharacterReference>();
            var itemSceneryIds = new List<string>();

            foreach (var tag in effective)
            {
                if (tag.Key.Id.Length == 0) continue;
                switch (tag.Key.Kind)
                {
                    case FacetKind.Work:
                    {
                        string wId = tag.Key.Id;
                        EnsureWorkForExport(wId, tag.Name ?? wId, baseWorksById, workMap, charMapByWork);
                        if (itemWorkSeen.Add(wId)) itemWorkIds.Add(wId);
                        break;
                    }
                    case FacetKind.Character:
                    {
                        int slash = tag.Key.Id.IndexOf('/');
                        if (slash <= 0 || slash >= tag.Key.Id.Length - 1) break;
                        string wId = tag.Key.Id[..slash];
                        string cId = tag.Key.Id[(slash + 1)..];
                        string tagName = tag.Name ?? "";
                        string workFallback = tagName.Contains('›') ? tagName.Split('›')[0].Trim() : wId;
                        string charFallback = !string.IsNullOrWhiteSpace(tag.NameInWork)
                            ? tag.NameInWork.Trim()
                            : (tagName.Contains('›') ? tagName.Split('›')[^1].Trim() : tagName.Trim());
                        EnsureWorkForExport(wId, workFallback, baseWorksById, workMap, charMapByWork);
                        EnsureCharForExport(wId, cId, charFallback, baseWorksById, charMapByWork);
                        if (itemWorkSeen.Add(wId)) itemWorkIds.Add(wId);
                        itemChars.Add(new CharacterReference(wId, cId));
                        break;
                    }
                    case FacetKind.Scenery:
                    {
                        string sId = tag.Key.Id;
                        if (!sceneryMap.ContainsKey(sId))
                        {
                            sceneryMap[sId] = baseSceneryById.TryGetValue(sId, out var existing)
                                ? existing
                                : new NameRule(sId, string.IsNullOrWhiteSpace(tag.Name) ? sId : tag.Name.Trim(), null);
                        }
                        if (!itemSceneryIds.Contains(sId, StringComparer.Ordinal))
                            itemSceneryIds.Add(sId);
                        break;
                    }
                }
            }

            if (itemWorkIds.Count > 0 || itemChars.Count > 0 || itemSceneryIds.Count > 0 || replaceTitle)
            {
                rawItems[wid] = new ItemLabels(
                    itemWorkIds.Count > 0 ? itemWorkIds.ToArray() : null,
                    itemChars.Count > 0 ? itemChars.ToArray() : null,
                    itemSceneryIds.Count > 0 ? itemSceneryIds.ToArray() : null,
                    CustomTags: null,
                    Vision: null,
                    WorkEvidence: null,
                    ReplaceTitleWorksAndCharacters: replaceTitle ? true : null);
            }
        }

        // Also include personal catalog additions (new works/aliases/scenery) so keyword dictionary upgrades are contributed too!
        foreach (var w in effectiveRules.Works ?? [])
        {
            if (!workMap.ContainsKey(w.Id))
            {
                workMap[w.Id] = w with { Characters = null };
                charMapByWork[w.Id] = new Dictionary<string, CharacterRule>(StringComparer.Ordinal);
            }
            if (!charMapByWork.TryGetValue(w.Id, out var cmap))
            {
                cmap = new Dictionary<string, CharacterRule>(StringComparer.Ordinal);
                charMapByWork[w.Id] = cmap;
            }
            foreach (var c in w.Characters ?? [])
                cmap.TryAdd(c.Id, c);
        }
        foreach (var s in effectiveRules.Scenery ?? [])
            sceneryMap.TryAdd(s.Id, s);

        var assembledWorks = workMap.Values
            .Select(w => w with
            {
                Characters = charMapByWork.TryGetValue(w.Id, out var cmap) && cmap.Count > 0
                    ? cmap.Values.ToArray() : null
            })
            .ToArray();

        var rawDelta = new ClassificationRules(
            ClassificationRules.CurrentVersion,
            assembledWorks.Length > 0 ? assembledWorks : null,
            sceneryMap.Count > 0 ? sceneryMap.Values.ToArray() : null,
            rawItems.Count > 0 ? rawItems : null);

        var sanitized = SanitizeAndValidate(rawDelta.ToJson(), baselineCatalog: communityBaseline, excludeExplicitAdultWorks: excludeMature);
        var envelope = new CommunitySubmissionEnvelope(
            CommunitySubmissionEnvelope.CurrentFormat,
            DateTimeOffset.UtcNow,
            string.IsNullOrWhiteSpace(contributor) ? null : contributor.Trim(),
            string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            sanitized.Rules);
        string json = SerializeCanonical(envelope);
        return (json, sanitized, validWallpapers.Length + historyCount);
    }

    private static readonly HttpClient ProxyHttpClient = CreateSharedHttpClient(useProxy: true);
    private static readonly HttpClient DirectHttpClient = CreateSharedHttpClient(useProxy: false);

    private static HttpClient CreateSharedHttpClient(bool useProxy)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = useProxy,
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"WallArchivist/{AppIdentity.Version}");
        return client;
    }

    private static HttpClient SharedHttpClient(bool useProxy) => useProxy ? ProxyHttpClient : DirectHttpClient;

    private const int MaxManifestBytes = 256 * 1024;

    private static async Task<byte[]> ReadBoundedBytesAsync(HttpContent content, int maxBytes, string tooLargeMessage, CancellationToken ct)
    {
        if (content.Headers.ContentLength is { } len && len > maxBytes)
            throw new InvalidDataException(tooLargeMessage);

        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        byte[] buffer = new byte[16 * 1024];
        int total = 0;
        while (true)
        {
            int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException(tooLargeMessage);
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    internal static Uri ResolveSafePackUri(string manifestUrl, string packFile)
    {
        var baseUri = new Uri(manifestUrl, UriKind.Absolute);
        var packUri = new Uri(baseUri, packFile);
        if (!string.Equals(packUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(packUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(UiText.Get("社区清单格式不受支持。"));
        if (string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(packUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(UiText.Get("社区清单格式不受支持。"));
        return packUri;
    }

    public static async Task<CommunityPackManifest?> CheckManifestOnlyAsync(
        string? currentSha256,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? manifestUrls = null,
        string? currentVersion = null,
        DateTimeOffset? currentUpdatedAt = null)
    {
        var urls = manifestUrls is { Count: > 0 } ? manifestUrls : DefaultManifestUrls;
        foreach (bool useProxy in new[] { true, false })
        {
            var client = SharedHttpClient(useProxy);

            foreach (string manifestUrl in urls)
            {
                try
                {
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));
                    using var response = await client.GetAsync(manifestUrl, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
                    response.EnsureSuccessStatusCode();
                    byte[] manifestBytes = await ReadBoundedBytesAsync(
                        response.Content, MaxManifestBytes, UiText.Get("社区清单格式不受支持。"), timeoutCts.Token);
                    string manifestJson = Encoding.UTF8.GetString(manifestBytes).TrimStart('\uFEFF');
                    var manifest = JsonSerializer.Deserialize(manifestJson, ClassificationJsonContext.WebIndented.CommunityPackManifest);
                    if (manifest is null
                        || !string.Equals(manifest.Format, CommunityPackManifest.CurrentFormat, StringComparison.OrdinalIgnoreCase)
                        || string.IsNullOrWhiteSpace(manifest.Sha256)
                        || string.IsNullOrWhiteSpace(manifest.PackFile))
                        continue;

                    if (!CommunityVersionComparer.IsStrictlyNewer(manifest, currentSha256, currentVersion, currentUpdatedAt))
                        return null;

                    return manifest;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return null;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException or JsonException or UriFormatException)
                {
                    System.Diagnostics.Debug.WriteLine($"Community manifest check failed ({manifestUrl}): {ex.Message}");
                }
            }
        }
        return null;
    }

    public static async Task<CommunityUpdateCheckResult> CheckAndDownloadAsync(
        string? currentSha256,
        bool forceDirect,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? manifestUrls = null,
        string? currentVersion = null,
        DateTimeOffset? currentUpdatedAt = null)
    {
        var urls = manifestUrls is { Count: > 0 } ? manifestUrls : DefaultManifestUrls;
        Exception? lastError = null;
        bool[] proxyModes = forceDirect ? [false] : [true, false];

        foreach (bool useProxy in proxyModes)
        {
            var client = SharedHttpClient(useProxy);

            foreach (string manifestUrl in urls)
            {
                try
                {
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
                    using var response = await client.GetAsync(manifestUrl, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
                    response.EnsureSuccessStatusCode();
                    byte[] manifestBytes = await ReadBoundedBytesAsync(
                        response.Content, MaxManifestBytes, UiText.Get("社区清单格式不受支持。"), timeoutCts.Token);
                    string manifestJson = Encoding.UTF8.GetString(manifestBytes).TrimStart('\uFEFF');
                    var manifest = JsonSerializer.Deserialize(manifestJson, ClassificationJsonContext.WebIndented.CommunityPackManifest)
                        ?? throw new InvalidDataException(UiText.Get("社区清单文件为空。"));

                    if (!string.Equals(manifest.Format, CommunityPackManifest.CurrentFormat, StringComparison.OrdinalIgnoreCase)
                        || string.IsNullOrWhiteSpace(manifest.Sha256)
                        || string.IsNullOrWhiteSpace(manifest.PackFile))
                        throw new InvalidDataException(UiText.Get("社区清单格式不受支持。"));

                    if (!CommunityVersionComparer.IsStrictlyNewer(manifest, currentSha256, currentVersion, currentUpdatedAt))
                    {
                        return new CommunityUpdateCheckResult(false, manifest, null, manifestUrl);
                    }

                    Uri packUri = ResolveSafePackUri(manifestUrl, manifest.PackFile);
                    using var packResponse = await client.GetAsync(packUri, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
                    packResponse.EnsureSuccessStatusCode();
                    byte[] bytes = await ReadBoundedBytesAsync(
                        packResponse.Content, ClassificationStore.MaxRuleBytes, UiText.Get("社区分类包不得大于 8 MB。"), timeoutCts.Token);

                    string packJson = NormalizeNewLines(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'));
                    string actualSha = ComputeSha256(packJson);
                    if (!string.Equals(actualSha, manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException(UiText.Get("社区分类包 SHA-256 校验未通过，已放弃写入。"));

                    _ = ClassificationRules.Parse(packJson);
                    return new CommunityUpdateCheckResult(true, manifest, packJson, manifestUrl);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException or JsonException or UriFormatException)
                {
                    lastError = ex;
                }
            }
        }

        throw new InvalidOperationException(
            UiText.Format($"无法连接社区分类库更新源：{lastError?.Message ?? "网络异常"}"),
            lastError);
    }

    public static string EncodeCompactCode(ClassificationRules rules, bool isDelta = true)
    {
        byte[] rawBytes = JsonSerializer.SerializeToUtf8Bytes(rules, ClassificationJsonContext.WebCompact.ClassificationRules);
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(rawBytes, 0, rawBytes.Length);
        string b64 = Convert.ToBase64String(ms.ToArray());
        return (isDelta ? CompactDeltaPrefix : CompactPackPrefix) + b64;
    }

    public static bool TryExtractCompactCode(string? rawText, out string decodedJson, out bool isDelta)
    {
        decodedJson = "";
        isDelta = true;
        if (string.IsNullOrWhiteSpace(rawText)) return false;

        var match = CompactCodePattern.Match(rawText);
        if (!match.Success) return false;

        isDelta = string.Equals(match.Groups[1].Value, "DELTA", StringComparison.OrdinalIgnoreCase);
        string b64 = match.Groups[2].Value;
        if (b64.Length > MaxCompactBase64Chars) return false;
        try
        {
            byte[] compressed = Convert.FromBase64String(b64);
            decodedJson = DecompressGzipBounded(compressed);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or RegexMatchTimeoutException)
        {
            return false;
        }
    }

    public static bool TryExtractDirectUrl(string? rawText, out string url)
    {
        url = "";
        if (string.IsNullOrWhiteSpace(rawText)) return false;
        var match = DirectJsonUrlPattern.Match(rawText);
        if (!match.Success) return false;
        string candidate = match.Value.TrimEnd('.', ',', ';', ')', ']', '。', '，', '）');
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return false;
        url = uri.AbsoluteUri;
        return true;
    }

    public static string ReadCommunityFileText(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > ClassificationStore.MaxRuleBytes)
            throw new InvalidDataException(UiText.Get("社区分类包不得大于 8 MB。"));
        byte[] bytes = new byte[stream.Length];
        int offset = 0;
        while (offset < bytes.Length)
        {
            int read = stream.Read(bytes, offset, bytes.Length - offset);
            if (read == 0) break;
            offset += read;
        }
        if (bytes.Length >= 2 && bytes[0] == 0x1F && bytes[1] == 0x8B)
            return DecompressGzipBounded(bytes);
        return NormalizeNewLines(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'));
    }

    internal static (CommunitySanitizeResult Report, bool Merge) InspectImport(
        string raw, ClassificationRules currentCommunity)
    {
        bool compact = TryExtractCompactCode(raw, out _, out bool isDelta);
        bool merge = compact && isDelta;
        var report = SanitizeAndValidate(raw, merge ? currentCommunity : null);
        // Only a complete rules file or explicitly marked full code can replace the cache.
        if (!compact && report.DetectedFormat is "community-submission" or "ai-delta-patch" or "share-pack")
            merge = true;
        if (report.HasErrors && !compact)
        {
            var retry = SanitizeAndValidate(raw, currentCommunity);
            if (!retry.HasErrors)
            {
                report = retry;
                merge = true;
            }
        }
        if (report.HasErrors)
            throw new InvalidDataException(report.Diagnostics.First(d => d.Severity == "error").Message);
        RequireCatalogContent(report.Rules);
        return (report, merge);
    }

    internal static void RequireCatalogContent(ClassificationRules rules)
    {
        if (rules.Works is not { Length: > 0 } && rules.Scenery is not { Length: > 0 }
            && rules.Items is not { Count: > 0 })
            throw new InvalidDataException(UiText.Get("没有可导入的社区分类数据，已保留现有分类库。"));
    }

    public static ClassificationRules MergeDeltaIntoCommunity(ClassificationRules currentCommunity, ClassificationRules delta)
    {
        var (merged, _) = currentCommunity.MergeWithPatch(delta.ToJson());
        var clean = SanitizeAndValidate(merged.ToJson(), baselineCatalog: null, excludeExplicitAdultWorks: false);
        return clean.HasErrors ? merged : clean.Rules;
    }

    public static async Task<(string RawText, string SourceLabel)> DownloadCommunityPayloadFromUrlAsync(
        string url,
        bool forceDirect,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var targetUri)
            || (!string.Equals(targetUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(targetUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException(UiText.Get("社区清单格式不受支持。"));
        }

        Exception? lastError = null;
        bool[] proxyModes = forceDirect ? [false] : [true, false];
        foreach (bool useProxy in proxyModes)
        {
            var client = SharedHttpClient(useProxy);
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));
                using var resp = await client.GetAsync(targetUri, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
                resp.EnsureSuccessStatusCode();
                byte[] bytes = await ReadBoundedBytesAsync(
                    resp.Content, ClassificationStore.MaxRuleBytes, UiText.Get("社区分类包不得大于 8 MB。"), timeoutCts.Token);

                string text = (bytes.Length >= 2 && bytes[0] == 0x1F && bytes[1] == 0x8B)
                    ? DecompressGzipBounded(bytes)
                    : NormalizeNewLines(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'));

                // If the URL points to a manifest.json, follow its packFile and verify SHA-256!
                if (text.Contains(CommunityPackManifest.CurrentFormat, StringComparison.OrdinalIgnoreCase))
                {
                    var check = await CheckAndDownloadAsync(null, forceDirect: !useProxy, cancellationToken, [url]);
                    if (check.PackJson is not null)
                        return (check.PackJson, check.Manifest.Version);
                }

                return (text, new Uri(url).Host);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException or JsonException or UriFormatException)
            {
                lastError = ex;
            }
        }
        throw new InvalidOperationException(
            UiText.Format($"无法从剪贴板链接下载社区分类包：{lastError?.Message ?? "网络异常"}"),
            lastError);
    }

    private static string DecompressGzipBounded(byte[] compressed)
    {
        using var input = new MemoryStream(compressed);
        using var gz = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        byte[] buffer = new byte[16 * 1024];
        int total = 0;
        while (true)
        {
            int read = gz.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            total += read;
            if (total > ClassificationStore.MaxRuleBytes)
                throw new InvalidDataException(UiText.Get("解压后的社区分类包不得大于 8 MB。"));
            output.Write(buffer, 0, read);
        }
        return NormalizeNewLines(Encoding.UTF8.GetString(output.ToArray()).TrimStart('\uFEFF'));
    }

    private static ItemLabels? ResolveItemVotes(
        string workshopId,
        List<(string Source, ItemLabels Labels)> votes,
        Dictionary<string, WorkRule> validWorks,
        Dictionary<string, HashSet<string>> validCharsByWork,
        Dictionary<string, NameRule> validScenery,
        List<CommunityDiagnostic> diagnostics,
        ref int conflictItems)
    {
        var specificWorkSets = new List<(string Source, string[] Works)>();
        var topicWorkSets = new List<(string Source, string[] Works)>();
        foreach (var (src, labels) in votes)
        {
            var validIds = (labels.WorkIds ?? [])
                .Concat((labels.Characters ?? []).Select(c => c.WorkId))
                .Where(validWorks.ContainsKey)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToArray();
            if (validIds.Length == 0) continue;

            var specific = validIds.Where(id => !id.StartsWith("topic-", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (specific.Length > 0) specificWorkSets.Add((src, specific));
            else topicWorkSets.Add((src, validIds));
        }

        string[] winningWorks = [];
        var activePool = specificWorkSets.Count > 0 ? specificWorkSets : topicWorkSets;
        if (activePool.Count > 0)
        {
            var groups = activePool
                .Select((entry, idx) => (Key: string.Join("|", entry.Works), entry.Works, entry.Source, Index: idx))
                .GroupBy(x => x.Key, StringComparer.Ordinal)
                .OrderByDescending(g => g.Count())
                .ThenByDescending(g => g.Max(x => x.Index))
                .ToArray();

            winningWorks = groups[0].First().Works;
            if (groups.Length > 1 && specificWorkSets.Count > 0)
            {
                conflictItems++;
                string competing = string.Join(" vs ", groups.Select(g => $"{g.Key}({g.Count()})"));
                diagnostics.Add(new("warning", "WARN_ITEM_CONFLICT",
                    $"Workshop {workshopId} has competing work votes ({competing}); selected {groups[0].Key}."));
            }
        }

        var winWorkSet = winningWorks.ToHashSet(StringComparer.Ordinal);
        var winningChars = votes
            .SelectMany(v => v.Labels.Characters ?? [])
            .Where(c => (winWorkSet.Count == 0 || winWorkSet.Contains(c.WorkId))
                && validCharsByWork.TryGetValue(c.WorkId, out var cset) && cset.Contains(c.CharacterId))
            .Select(c => new CharacterReference(c.WorkId, c.CharacterId))
            .DistinctBy(c => (c.WorkId, c.CharacterId))
            .OrderBy(c => c.WorkId, StringComparer.Ordinal)
            .ThenBy(c => c.CharacterId, StringComparer.Ordinal)
            .ToArray();

        foreach (var ch in winningChars)
            winWorkSet.Add(ch.WorkId);

        var finalWorks = winWorkSet.OrderBy(id => id, StringComparer.Ordinal).ToArray();
        var finalScenery = votes
            .SelectMany(v => v.Labels.SceneryIds ?? [])
            .Where(validScenery.ContainsKey)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();
        bool replaceTitle = votes.Any(v => v.Labels.ReplaceTitleWorksAndCharacters == true);

        if (finalWorks.Length == 0 && winningChars.Length == 0 && finalScenery.Length == 0 && !replaceTitle)
            return null;

        return new ItemLabels(
            finalWorks.Length > 0 ? finalWorks : null,
            winningChars.Length > 0 ? winningChars : null,
            finalScenery.Length > 0 ? finalScenery : null,
            CustomTags: null,
            Vision: null,
            WorkEvidence: null,
            ReplaceTitleWorksAndCharacters: replaceTitle ? true : null);
    }

    private static ClassificationRules NormalizeLegacySeedPersonalEntries(
        ClassificationRules community,
        ClassificationRules personal,
        Dictionary<string, string>? userRedirects)
    {
        if (personal.Works is not { Length: > 0 }) return personal;

        var activeRedirects = new Dictionary<(string WorkId, string LegacyCharId), string>();
        var activeRenames = new Dictionary<(string WorkId, string CharId), string>();
        var communityWorks = (community.Works ?? []).ToDictionary(w => w.Id, StringComparer.Ordinal);
        var personalWorks = personal.Works.ToDictionary(w => w.Id, StringComparer.Ordinal);

        foreach (var (workId, legacyCharId, legacyName, targetCharId) in LegacySeedCharacterRedirects)
        {
            if (userRedirects?.ContainsKey($"Character:{workId}/{legacyCharId}") == true)
                continue;
            if (!communityWorks.TryGetValue(workId, out var cw)
                || (cw.Characters ?? []).All(c => !string.Equals(c.Id, targetCharId, StringComparison.Ordinal)))
                continue;
            if (!personalWorks.TryGetValue(workId, out var pw))
                continue;
            var legacyChar = (pw.Characters ?? []).FirstOrDefault(c => string.Equals(c.Id, legacyCharId, StringComparison.Ordinal));
            if (legacyChar is null || !string.Equals(legacyChar.Name.Trim(), legacyName, StringComparison.Ordinal))
                continue;
            activeRedirects[(workId, legacyCharId)] = targetCharId;
        }

        foreach (var (workId, charId, legacyName) in LegacySeedCharacterRenames)
        {
            if (userRedirects?.ContainsKey($"Character:{workId}/{charId}") == true)
                continue;
            if (!communityWorks.TryGetValue(workId, out var cw))
                continue;
            var canonicalChar = (cw.Characters ?? []).FirstOrDefault(c => string.Equals(c.Id, charId, StringComparison.Ordinal));
            if (canonicalChar is null || string.Equals(canonicalChar.Name.Trim(), legacyName, StringComparison.Ordinal))
                continue;
            if (!personalWorks.TryGetValue(workId, out var pw))
                continue;
            var legacyChar = (pw.Characters ?? []).FirstOrDefault(c => string.Equals(c.Id, charId, StringComparison.Ordinal));
            if (legacyChar is null || !string.Equals(legacyChar.Name.Trim(), legacyName, StringComparison.Ordinal))
                continue;
            activeRenames[(workId, charId)] = canonicalChar.Name;
        }

        if (activeRedirects.Count == 0 && activeRenames.Count == 0) return personal;

        var updatedWorks = personal.Works.Select(work =>
        {
            if (work.Characters is not { Length: > 0 }) return work;
            bool changed = false;
            var next = new List<CharacterRule>(work.Characters.Length);
            foreach (var c in work.Characters)
            {
                if (activeRedirects.ContainsKey((work.Id, c.Id)))
                {
                    changed = true;
                    continue;
                }
                if (activeRenames.TryGetValue((work.Id, c.Id), out var canonicalName))
                {
                    changed = true;
                    next.Add(c with { Name = canonicalName });
                }
                else
                {
                    next.Add(c);
                }
            }
            return changed
                ? work with { Characters = next.Count > 0 ? next.ToArray() : null }
                : work;
        }).ToArray();

        Dictionary<string, ItemLabels>? updatedItems = null;
        if (activeRedirects.Count > 0 && personal.Items is { Count: > 0 })
        {
            updatedItems = new Dictionary<string, ItemLabels>(personal.Items.Count, StringComparer.Ordinal);
            foreach (var (id, item) in personal.Items)
            {
                if (item.Characters is not { Length: > 0 } chars
                    || !chars.Any(c => activeRedirects.ContainsKey((c.WorkId, c.CharacterId))))
                {
                    updatedItems[id] = item;
                    continue;
                }
                var rewritten = chars
                    .Select(c => activeRedirects.TryGetValue((c.WorkId, c.CharacterId), out var target)
                        ? c with { CharacterId = target }
                        : c)
                    .GroupBy(c => (c.WorkId, c.CharacterId))
                    .Select(group => group.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.Evidence)) ?? group.First())
                    .ToArray();
                updatedItems[id] = item with { Characters = rewritten };
            }
        }

        return personal with { Works = updatedWorks, Items = updatedItems ?? personal.Items };
    }

    private static ClassificationRules ApplyCategoryRedirects(
        ClassificationRules rules,
        Dictionary<string, string>? redirects)
    {
        if (redirects is not { Count: > 0 }) return rules;

        string MapWork(string wid) =>
            redirects.TryGetValue($"Work:{wid}", out var dst) && !string.IsNullOrWhiteSpace(dst) ? dst : wid;
        string MapScenery(string sid) =>
            redirects.TryGetValue($"Scenery:{sid}", out var dst) && !string.IsNullOrWhiteSpace(dst) ? dst : sid;
        (string WorkId, string CharId) MapChar(string wid, string cid)
        {
            string mappedWork = MapWork(wid);
            if (redirects.TryGetValue($"Character:{wid}/{cid}", out var dst) && dst.Contains('/'))
            {
                int slash = dst.IndexOf('/');
                return (MapWork(dst[..slash]), dst[(slash + 1)..]);
            }
            if (redirects.TryGetValue($"Character:{mappedWork}/{cid}", out dst) && dst.Contains('/'))
            {
                int slash = dst.IndexOf('/');
                return (MapWork(dst[..slash]), dst[(slash + 1)..]);
            }
            return (mappedWork, cid);
        }

        int ignoredPoison = 0;
        var worksById = new Dictionary<string, WorkRule>(StringComparer.Ordinal);
        var charsByWork = new Dictionary<string, Dictionary<string, CharacterRule>>(StringComparer.Ordinal);

        foreach (var w in rules.Works ?? [])
        {
            string targetWid = MapWork(w.Id);
            if (!worksById.TryGetValue(targetWid, out var existing))
            {
                worksById[targetWid] = w with { Id = targetWid, Characters = null };
                charsByWork[targetWid] = new Dictionary<string, CharacterRule>(StringComparer.Ordinal);
            }
            else
            {
                var extra = ClassificationRules.FilterSafeAliases(w.Aliases, ref ignoredPoison);
                if (!string.Equals(w.Name, existing.Name, StringComparison.OrdinalIgnoreCase)
                    && !ClassificationRules.IsPoisonAlias(w.Name))
                    extra.Add(w.Name);
                worksById[targetWid] = existing with
                {
                    Aliases = ClassificationRules.MergeAliases(existing.Aliases, extra, existing.Name)
                };
            }

            foreach (var c in w.Characters ?? [])
            {
                var (cwId, ccId) = MapChar(w.Id, c.Id);
                if (!worksById.ContainsKey(cwId))
                {
                    worksById[cwId] = new WorkRule(cwId, cwId, null, null);
                    charsByWork[cwId] = new Dictionary<string, CharacterRule>(StringComparer.Ordinal);
                }
                var cmap = charsByWork[cwId];
                if (!cmap.TryGetValue(ccId, out var existingChar))
                {
                    cmap[ccId] = c with { Id = ccId };
                }
                else
                {
                    var extra = ClassificationRules.FilterSafeAliases(c.Aliases, ref ignoredPoison);
                    if (!string.Equals(c.Name, existingChar.Name, StringComparison.OrdinalIgnoreCase)
                        && !ClassificationRules.IsPoisonAlias(c.Name))
                        extra.Add(c.Name);
                    cmap[ccId] = existingChar with
                    {
                        Aliases = ClassificationRules.MergeAliases(existingChar.Aliases, extra, existingChar.Name),
                        RequiresWork = existingChar.RequiresWork || c.RequiresWork,
                        MatchWholeWords = existingChar.MatchWholeWords || c.MatchWholeWords,
                        MatchTitle = existingChar.MatchTitle ?? c.MatchTitle
                    };
                }
            }
        }

        var finalWorks = worksById.Values
            .Select(w => w with
            {
                Characters = charsByWork.TryGetValue(w.Id, out var cmap) && cmap.Count > 0
                    ? cmap.Values.ToArray() : null
            })
            .ToArray();

        var sceneryById = new Dictionary<string, NameRule>(StringComparer.Ordinal);
        foreach (var s in rules.Scenery ?? [])
        {
            string targetSid = MapScenery(s.Id);
            if (!sceneryById.TryGetValue(targetSid, out var existing))
            {
                sceneryById[targetSid] = s with { Id = targetSid };
            }
            else
            {
                var extra = new List<string>(s.Aliases ?? []);
                if (!string.Equals(s.Name, existing.Name, StringComparison.OrdinalIgnoreCase))
                    extra.Add(s.Name);
                sceneryById[targetSid] = existing with
                {
                    Aliases = ClassificationRules.MergeAliases(existing.Aliases, extra, existing.Name)
                };
            }
        }

        Dictionary<string, ItemLabels>? mappedItems = null;
        if (rules.Items is { Count: > 0 })
        {
            mappedItems = new Dictionary<string, ItemLabels>(StringComparer.Ordinal);
            foreach (var (wid, item) in rules.Items)
            {
                var mappedWorks = (item.WorkIds ?? []).Select(MapWork).Distinct(StringComparer.Ordinal).ToArray();
                var mappedChars = (item.Characters ?? [])
                    .Select(c =>
                    {
                        var (mw, mc) = MapChar(c.WorkId, c.CharacterId);
                        return new CharacterReference(mw, mc, c.Evidence);
                    })
                    .DistinctBy(c => (c.WorkId, c.CharacterId))
                    .ToArray();
                var mappedScenery = (item.SceneryIds ?? []).Select(MapScenery).Distinct(StringComparer.Ordinal).ToArray();
                mappedItems[wid] = item with
                {
                    WorkIds = mappedWorks.Length > 0 ? mappedWorks : null,
                    Characters = mappedChars.Length > 0 ? mappedChars : null,
                    SceneryIds = mappedScenery.Length > 0 ? mappedScenery : null
                };
            }
        }

        return new ClassificationRules(ClassificationRules.CurrentVersion, finalWorks, sceneryById.Values.ToArray(), mappedItems);
    }

    private static ItemLabels? FilterItemToCatalog(
        ItemLabels item,
        Dictionary<string, WorkRule> worksById,
        Dictionary<string, HashSet<string>> charsByWork,
        Dictionary<string, NameRule> sceneryById)
    {
        var workIds = (item.WorkIds ?? []).Where(worksById.ContainsKey).Distinct(StringComparer.Ordinal).ToArray();
        var chars = (item.Characters ?? [])
            .Where(c => charsByWork.TryGetValue(c.WorkId, out var cset) && cset.Contains(c.CharacterId))
            .DistinctBy(c => (c.WorkId, c.CharacterId))
            .ToArray();
        var sceneryIds = (item.SceneryIds ?? []).Where(sceneryById.ContainsKey).Distinct(StringComparer.Ordinal).ToArray();
        bool replaceTitle = item.ReplaceTitleWorksAndCharacters == true;

        if (workIds.Length == 0 && chars.Length == 0 && sceneryIds.Length == 0 && !replaceTitle)
            return null;

        return new ItemLabels(
            workIds.Length > 0 ? workIds : null,
            chars.Length > 0 ? chars : null,
            sceneryIds.Length > 0 ? sceneryIds : null,
            CustomTags: null,
            Vision: null,
            WorkEvidence: null,
            ReplaceTitleWorksAndCharacters: replaceTitle ? true : null);
    }

    private static bool IsExplicitAdultWork(WorkRule work)
    {
        if (ExplicitDlsiteIdPattern.IsMatch(work.Id)) return true;
        if (ExplicitAdultTermPattern.IsMatch(work.Name ?? "")) return true;
        return (work.Aliases ?? []).Any(a => ExplicitAdultTermPattern.IsMatch(a ?? ""));
    }

    private static bool NeedsShortAsciiWordGuard(CharacterRule ch)
    {
        if (ch.RequiresWork || ch.MatchWholeWords || ch.MatchTitle == false) return false;
        foreach (string term in (ch.Aliases ?? []).Prepend(ch.Name))
        {
            string norm = TextKey.Normalize(term);
            if (ShortAsciiTokenPattern.IsMatch(norm)) return true;
        }
        return false;
    }

    private static bool HasRiskyShortWorkTerm(WorkRule work)
    {
        if (work.Id.StartsWith("topic-", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (string term in (work.Aliases ?? []).Prepend(work.Name))
        {
            string norm = TextKey.Normalize(term);
            if (norm.Length == 1 || (norm.Length == 2 && norm.All(char.IsAsciiLetterOrDigit))) return true;
        }
        return false;
    }

    private static void EnsureWorkForExport(
        string wId,
        string fallbackName,
        Dictionary<string, WorkRule> baseWorksById,
        Dictionary<string, WorkRule> workMap,
        Dictionary<string, Dictionary<string, CharacterRule>> charMapByWork)
    {
        if (!workMap.ContainsKey(wId))
        {
            if (baseWorksById.TryGetValue(wId, out var existing))
                workMap[wId] = existing with { Characters = null };
            else
                workMap[wId] = new WorkRule(wId, string.IsNullOrWhiteSpace(fallbackName) ? wId : fallbackName.Trim(), null, null);
        }
        if (!charMapByWork.ContainsKey(wId))
            charMapByWork[wId] = new Dictionary<string, CharacterRule>(StringComparer.Ordinal);
    }

    private static void EnsureCharForExport(
        string wId,
        string cId,
        string fallbackName,
        Dictionary<string, WorkRule> baseWorksById,
        Dictionary<string, Dictionary<string, CharacterRule>> charMapByWork)
    {
        var cmap = charMapByWork[wId];
        if (cmap.ContainsKey(cId)) return;
        CharacterRule? existing = baseWorksById.TryGetValue(wId, out var w)
            ? (w.Characters ?? []).FirstOrDefault(c => string.Equals(c.Id, cId, StringComparison.Ordinal))
            : null;
        cmap[cId] = existing ?? new CharacterRule(cId, string.IsNullOrWhiteSpace(fallbackName) ? cId : fallbackName.Trim(), null);
    }

    private static bool ItemsObjectivelyEqual(ItemLabels left, ItemLabels right)
    {
        if ((left.ReplaceTitleWorksAndCharacters == true) != (right.ReplaceTitleWorksAndCharacters == true))
            return false;

        var lw = (left.WorkIds ?? []).ToHashSet(StringComparer.Ordinal);
        var rw = (right.WorkIds ?? []).ToHashSet(StringComparer.Ordinal);
        foreach (var ch in left.Characters ?? []) lw.Add(ch.WorkId);
        foreach (var ch in right.Characters ?? []) rw.Add(ch.WorkId);
        if (!lw.SetEquals(rw)) return false;

        var lc = (left.Characters ?? []).Select(c => (c.WorkId, c.CharacterId)).ToHashSet();
        var rc = (right.Characters ?? []).Select(c => (c.WorkId, c.CharacterId)).ToHashSet();
        if (!lc.SetEquals(rc)) return false;

        var ls = (left.SceneryIds ?? []).ToHashSet(StringComparer.Ordinal);
        var rs = (right.SceneryIds ?? []).ToHashSet(StringComparer.Ordinal);
        return ls.SetEquals(rs);
    }

    private static bool StringSetEqual(string[]? left, string[]? right)
    {
        var l = (left ?? []).Select(s => s.Trim()).Where(s => s.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var r = (right ?? []).Select(s => s.Trim()).Where(s => s.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return l.SetEquals(r);
    }

    private static bool HasProperty(JsonElement obj, string name) =>
        TryGetProperty(obj, name, out _);

    private static bool TryGetProperty(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string? TryGetString(JsonElement obj, string name) =>
        TryGetProperty(obj, name, out var val) && val.ValueKind == JsonValueKind.String ? val.GetString() : null;
}
