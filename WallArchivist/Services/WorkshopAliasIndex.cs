using System.Collections.Frozen;
using System.IO;
using System.Text.RegularExpressions;
using WallArchivist.Classification;

namespace WallArchivist.Services;

/// <summary>
/// Zero-cold-start, lazily loaded offline multilingual alias and Work &lt;-&gt; Character index.
/// Merges live <see cref="ClassificationRules"/> (Layer 1A) on top of the compact gzipped offline
/// dictionary <c>Assets/WorkshopAliasPack.json.gz</c> (Layer 1B) using streaming <see cref="Utf8JsonReader"/>
/// parsing and flat <see cref="FrozenDictionary{TKey,TValue}"/> posting lists with zero LOH churn on lookups.
/// </summary>
internal sealed partial class WorkshopAliasIndex
{
    internal const string DefaultAssetRelativePath = "Assets\\WorkshopAliasPack.json.gz";
    internal const int DefaultMaxMultiSearchTerms = 3;
    internal const int DefaultMaxAliases = 12;
    internal const int DefaultMaxRelatedCharacters = 24;
    private const int LocalRulePopularityBoost = 1_000_000;
    private const int StreamReadBufferBytes = 16 * 1024;
    private const int MaxStreamBufferBytes = 64 * 1024; // Strictly below 85,000 B LOH threshold.
    private const int MaxPrefixScanMatches = 3;

    private static readonly Lazy<WorkshopAliasIndex> SharedInstance =
        new(() => new WorkshopAliasIndex(), LazyThreadSafetyMode.ExecutionAndPublication);

    public static WorkshopAliasIndex Shared => SharedInstance.Value;

    public static bool IsSharedCreated => SharedInstance.IsValueCreated;

    private static readonly HashSet<string> WhitelistedShortLatinTerms = new(StringComparer.Ordinal)
    {
        "2b", "9s", "a2", "cc", "c2", "k2", "m4", "bb", "ki", "em"
    };

    private static readonly string[] NoisyTokenSubstrings =
    [
        "r18", "r-18", "nsfw", "hentai", "cosplay", "parody",
        "wallpaper", "4k", "8k", "动态壁纸", "壁纸"
    ];

    private sealed record WorkEntry(
        string Id,
        string Name,
        string[] Aliases,
        int Popularity,
        int[] CharacterIndices);

    private sealed record CharEntry(
        string Id,
        string WorkId,
        string Name,
        string[] Aliases,
        int Popularity);

    private sealed class CompiledLayer
    {
        public static readonly CompiledLayer Empty = new(
            [],
            [],
            FrozenDictionary<string, int[]>.Empty,
            FrozenDictionary<string, int[]>.Empty,
            FrozenDictionary<string, int>.Empty);

        public WorkEntry[] Works { get; }
        public CharEntry[] Characters { get; }
        public FrozenDictionary<string, int[]> WorkKeyToIndices { get; }
        public FrozenDictionary<string, int[]> CharKeyToIndices { get; }
        public FrozenDictionary<string, int> WorkIdToIndex { get; }

        public CompiledLayer(
            WorkEntry[] works,
            CharEntry[] characters,
            FrozenDictionary<string, int[]> workKeyToIndices,
            FrozenDictionary<string, int[]> charKeyToIndices,
            FrozenDictionary<string, int> workIdToIndex)
        {
            Works = works;
            Characters = characters;
            WorkKeyToIndices = workKeyToIndices;
            CharKeyToIndices = charKeyToIndices;
            WorkIdToIndex = workIdToIndex;
        }
    }

    private readonly string _packPath;
    private readonly Func<ClassificationRules?>? _localRulesProvider;
    private readonly Func<Stream?>? _customPackStreamFactory;
    private readonly object _packGate = new();
    private readonly object _localGate = new();

    private CompiledLayer? _offlinePack;
    private bool _offlinePackAttempted;
    private ClassificationRules? _cachedLocalRulesRef;
    private CompiledLayer _localOverlay = CompiledLayer.Empty;

    public WorkshopAliasIndex(
        string? packFilePath = null,
        Func<ClassificationRules?>? localRulesProvider = null,
        Func<Stream?>? customPackStreamFactory = null)
    {
        _packPath = string.IsNullOrWhiteSpace(packFilePath)
            ? ResolveDefaultPackPath()
            : packFilePath;
        _localRulesProvider = localRulesProvider;
        _customPackStreamFactory = customPackStreamFactory;
    }

    /// <summary>
    /// True only after the offline gzipped pack has actually been loaded on demand.
    /// </summary>
    public bool IsOfflinePackLoaded => Volatile.Read(ref _offlinePack) is not null;

    public int OfflineWorkCount => Volatile.Read(ref _offlinePack)?.Works.Length ?? 0;

    public int OfflineCharacterCount => Volatile.Read(ref _offlinePack)?.Characters.Length ?? 0;

    /// <summary>
    /// Releases transient memory. When <paramref name="releaseOfflinePack"/> is true (e.g. low-memory mode
    /// or prolonged idle), evicts the compiled offline pack so it reloads lazily on the next search.
    /// </summary>
    public void TrimMemory(bool releaseOfflinePack = false)
    {
        if (releaseOfflinePack)
        {
            lock (_packGate)
            {
                _offlinePack = null;
                _offlinePackAttempted = false;
            }
        }
    }

    /// <summary>
    /// Resolves a user Workshop search query into multilingual aliases, script-diverse multi-search terms,
    /// and (when matching a Work) popularity-ordered character suggestions.
    /// </summary>
    public WorkshopAliasResolution Resolve(
        string? rawQuery,
        ClassificationRules? localRules = null,
        int maxMultiSearchTerms = DefaultMaxMultiSearchTerms,
        int maxAliases = DefaultMaxAliases,
        int maxRelatedCharacters = DefaultMaxRelatedCharacters)
    {
        string trimmed = (rawQuery ?? "").Trim();
        if (trimmed.Length == 0)
            return WorkshopAliasResolution.Empty(trimmed);

        // Skip pasted Workshop IDs / URLs immediately.
        if (WorkshopSubscriptions.ParseWorkshopIds(trimmed).Ids.Length > 0)
            return WorkshopAliasResolution.Empty(trimmed);

        string normalized = TextKey.Normalize(trimmed);
        if (normalized.Length == 0)
            return WorkshopAliasResolution.Empty(trimmed);

        // Skip single ASCII character queries (too broad/noisy).
        if (normalized.Length == 1 && char.IsAscii(normalized[0]))
            return WorkshopAliasResolution.Empty(trimmed);

        var localLayer = EnsureLocalLayer(localRules ?? _localRulesProvider?.Invoke());
        var offlineLayer = EnsureOfflinePackLoaded();

        // 1. Exact O(1) lookup across local overlay (Layer 1A) and offline pack (Layer 1B).
        bool exactLocalWork = localLayer.WorkKeyToIndices.TryGetValue(normalized, out int[]? localWorkHits);
        bool exactOfflineWork = offlineLayer.WorkKeyToIndices.TryGetValue(normalized, out int[]? offlineWorkHits);
        bool exactLocalChar = localLayer.CharKeyToIndices.TryGetValue(normalized, out int[]? localCharHits);
        bool exactOfflineChar = offlineLayer.CharKeyToIndices.TryGetValue(normalized, out int[]? offlineCharHits);

        bool isExact = exactLocalWork || exactOfflineWork || exactLocalChar || exactOfflineChar;

        // 2. Bounded prefix fallback only when exact lookup misses and query has enough signal.
        if (!isExact && CanPrefixFallback(normalized))
        {
            localWorkHits = FindPrefixMatches(localLayer.WorkKeyToIndices, normalized, MaxPrefixScanMatches);
            offlineWorkHits = FindPrefixMatches(offlineLayer.WorkKeyToIndices, normalized, MaxPrefixScanMatches);
            localCharHits = FindPrefixMatches(localLayer.CharKeyToIndices, normalized, MaxPrefixScanMatches);
            offlineCharHits = FindPrefixMatches(offlineLayer.CharKeyToIndices, normalized, MaxPrefixScanMatches);
        }

        bool hasWorkMatch = (localWorkHits is { Length: > 0 }) || (offlineWorkHits is { Length: > 0 });
        bool hasCharMatch = (localCharHits is { Length: > 0 }) || (offlineCharHits is { Length: > 0 });

        if (!hasWorkMatch && !hasCharMatch)
        {
            return new WorkshopAliasResolution(
                RawQuery: trimmed,
                NormalizedQuery: normalized,
                IsExactMatch: false,
                IsWorkMatch: false,
                Source: WorkshopAliasSource.LocalRules,
                Aliases: [],
                MultiSearchTerms: [trimmed],
                MatchedWork: null,
                RelatedCharacters: []);
        }

        // Determine primary entity type:
        // If both work and character match (e.g., "芙莉莲" matches both character Frieren and anime Frieren),
        // prioritize Work if it is an exact local/offline work match with characters, while ALSO collecting
        // character aliases so both cross-script aliases AND Work -> Character pills appear!
        var aliasTerms = new List<WorkshopAliasTerm>(maxAliases);
        var seenAliasKeys = new HashSet<string>(StringComparer.Ordinal) { normalized };
        var sourceMask = 0;

        WorkEntry? bestLocalWork = SelectBestWork(localLayer, localWorkHits);
        WorkEntry? bestOfflineWork = SelectBestWork(offlineLayer, offlineWorkHits);
        CharEntry? bestLocalChar = SelectBestChar(localLayer, localCharHits);
        CharEntry? bestOfflineChar = SelectBestChar(offlineLayer, offlineCharHits);

        // Cross-link local work <-> offline work so local curated rules get offline JP/EN aliases & characters too!
        if (bestLocalWork is not null && bestOfflineWork is null)
            bestOfflineWork = FindCounterpartWork(bestLocalWork, offlineLayer);
        else if (bestOfflineWork is not null && bestLocalWork is null)
            bestLocalWork = FindCounterpartWork(bestOfflineWork, localLayer);

        // Cross-link local char <-> offline char so local nicknames & offline JP/EN aliases unify!
        if (bestLocalChar is not null && bestOfflineChar is null)
            bestOfflineChar = FindCounterpartChar(bestLocalChar, offlineLayer);
        else if (bestOfflineChar is not null && bestLocalChar is null)
            bestLocalChar = FindCounterpartChar(bestOfflineChar, localLayer);

        bool treatAsWorkMatch = hasWorkMatch
            && (!hasCharMatch
                || (exactLocalWork || exactOfflineWork) && !(exactLocalChar && !exactLocalWork));

        if (hasCharMatch && !treatAsWorkMatch)
        {
            if (bestLocalChar is not null)
            {
                sourceMask |= 1;
                AppendAliases(aliasTerms, seenAliasKeys, bestLocalChar.Name, bestLocalChar.Aliases, WorkshopAliasSource.LocalRules, maxAliases);
            }
            if (bestOfflineChar is not null)
            {
                sourceMask |= 2;
                AppendAliases(aliasTerms, seenAliasKeys, bestOfflineChar.Name, bestOfflineChar.Aliases, WorkshopAliasSource.OfflinePack, maxAliases);
            }
        }
        else
        {
            if (bestLocalWork is not null)
            {
                sourceMask |= 1;
                AppendAliases(aliasTerms, seenAliasKeys, bestLocalWork.Name, bestLocalWork.Aliases, WorkshopAliasSource.LocalRules, maxAliases);
            }
            if (bestOfflineWork is not null)
            {
                sourceMask |= 2;
                AppendAliases(aliasTerms, seenAliasKeys, bestOfflineWork.Name, bestOfflineWork.Aliases, WorkshopAliasSource.OfflinePack, maxAliases);
            }
            // If a character also matched (e.g. protagonist sharing title name), append any extra character aliases.
            if (bestLocalChar is not null)
            {
                sourceMask |= 1;
                AppendAliases(aliasTerms, seenAliasKeys, bestLocalChar.Name, bestLocalChar.Aliases, WorkshopAliasSource.LocalRules, maxAliases);
            }
            if (bestOfflineChar is not null)
            {
                sourceMask |= 2;
                AppendAliases(aliasTerms, seenAliasKeys, bestOfflineChar.Name, bestOfflineChar.Aliases, WorkshopAliasSource.OfflinePack, maxAliases);
            }
        }

        // Resolve matched work (either direct work match or inferred parent work of a character)
        WorkshopWorkSummary? matchedWork = null;
        IReadOnlyList<WorkshopWorkCharacterSummary> relatedChars = [];

        if (bestLocalWork is not null || bestOfflineWork is not null)
        {
            matchedWork = BuildWorkSummary(bestLocalWork, bestOfflineWork);
            if (treatAsWorkMatch)
            {
                relatedChars = CollectMergedWorkCharacters(
                    localLayer, bestLocalWork,
                    offlineLayer, bestOfflineWork,
                    Math.Clamp(maxRelatedCharacters, 0, 64));
            }
        }
        else if (bestLocalChar is not null && !string.IsNullOrEmpty(bestLocalChar.WorkId)
            && localLayer.WorkIdToIndex.TryGetValue(bestLocalChar.WorkId, out int inferredLocalIdx))
        {
            var w = localLayer.Works[inferredLocalIdx];
            matchedWork = BuildWorkSummary(w, FindCounterpartWork(w, offlineLayer));
        }
        else if (bestOfflineChar is not null && !string.IsNullOrEmpty(bestOfflineChar.WorkId)
            && offlineLayer.WorkIdToIndex.TryGetValue(bestOfflineChar.WorkId, out int inferredOffIdx))
        {
            var w = offlineLayer.Works[inferredOffIdx];
            matchedWork = BuildWorkSummary(FindCounterpartWork(w, localLayer), w);
        }

        var resolvedSource = sourceMask switch
        {
            1 => WorkshopAliasSource.LocalRules,
            2 => WorkshopAliasSource.OfflinePack,
            3 => WorkshopAliasSource.Merged,
            _ => WorkshopAliasSource.LocalRules
        };

        string[] multiTerms = SelectMultiSearchTerms(
            trimmed,
            aliasTerms.Select(static a => a.DisplayText),
            maxMultiSearchTerms);

        return new WorkshopAliasResolution(
            RawQuery: trimmed,
            NormalizedQuery: normalized,
            IsExactMatch: isExact,
            IsWorkMatch: treatAsWorkMatch,
            Source: resolvedSource,
            Aliases: aliasTerms,
            MultiSearchTerms: multiTerms,
            MatchedWork: matchedWork,
            RelatedCharacters: relatedChars);
    }

    /// <summary>
    /// Merges an asynchronous online resolution (Bangumi / AniList) on top of a local resolution,
    /// preserving local curated priority while adding newly discovered cross-script aliases and characters.
    /// </summary>
    public static WorkshopAliasResolution MergeResolutions(
        WorkshopAliasResolution local,
        WorkshopAliasResolution? online,
        int maxMultiSearchTerms = DefaultMaxMultiSearchTerms,
        int maxAliases = DefaultMaxAliases,
        int maxRelatedCharacters = DefaultMaxRelatedCharacters)
    {
        ArgumentNullException.ThrowIfNull(local);
        if (online is null || !online.HasSuggestions)
            return local;
        if (!local.HasSuggestions)
            return online;

        var mergedAliases = new List<WorkshopAliasTerm>(Math.Min(maxAliases, local.Aliases.Count + online.Aliases.Count));
        var seenAliasKeys = new HashSet<string>(StringComparer.Ordinal);
        if (local.NormalizedQuery.Length > 0)
            seenAliasKeys.Add(local.NormalizedQuery);

        foreach (var a in local.Aliases)
        {
            if (mergedAliases.Count >= maxAliases) break;
            if (seenAliasKeys.Add(a.NormalizedKey))
                mergedAliases.Add(a);
        }
        foreach (var a in online.Aliases)
        {
            if (mergedAliases.Count >= maxAliases) break;
            if (seenAliasKeys.Add(a.NormalizedKey))
                mergedAliases.Add(a);
        }

        var mergedChars = new List<WorkshopWorkCharacterSummary>(Math.Min(maxRelatedCharacters, local.RelatedCharacters.Count + online.RelatedCharacters.Count));
        var seenCharKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var c in local.RelatedCharacters)
        {
            if (mergedChars.Count >= maxRelatedCharacters) break;
            string k = TextKey.Normalize(c.DisplayName);
            if (k.Length > 0 && seenCharKeys.Add(k))
                mergedChars.Add(c);
        }
        foreach (var c in online.RelatedCharacters)
        {
            if (mergedChars.Count >= maxRelatedCharacters) break;
            string k = TextKey.Normalize(c.DisplayName);
            if (k.Length > 0 && seenCharKeys.Add(k))
                mergedChars.Add(c);
        }

        var multiTerms = SelectMultiSearchTerms(
            local.RawQuery,
            mergedAliases.Select(static a => a.DisplayText),
            maxMultiSearchTerms);

        return new WorkshopAliasResolution(
            RawQuery: local.RawQuery,
            NormalizedQuery: local.NormalizedQuery.Length > 0 ? local.NormalizedQuery : online.NormalizedQuery,
            IsExactMatch: local.IsExactMatch || online.IsExactMatch,
            IsWorkMatch: local.IsWorkMatch || (mergedChars.Count > 0 && online.IsWorkMatch),
            Source: WorkshopAliasSource.Merged,
            Aliases: mergedAliases,
            MultiSearchTerms: multiTerms,
            MatchedWork: local.MatchedWork ?? online.MatchedWork,
            RelatedCharacters: mergedChars);
    }

    /// <summary>
    /// Selects up to <paramref name="maxTerms"/> script-diverse, deduplicated search terms
    /// for parallel Steam Workshop multi-alias search (Slot 0 = trimmed user query).
    /// </summary>
    public static string[] SelectMultiSearchTerms(
        string? rawQuery,
        IEnumerable<string>? candidateAliases,
        int maxTerms = DefaultMaxMultiSearchTerms)
    {
        string trimmed = (rawQuery ?? "").Trim();
        int cap = Math.Clamp(maxTerms, 1, WorkshopMultiAliasSearchCoordinator.MaxParallelAliases);
        if (trimmed.Length == 0)
            return [];

        string queryKey = TextKey.Normalize(trimmed);
        var selected = new List<string>(cap) { trimmed };
        if (cap == 1 || candidateAliases is null)
            return selected.ToArray();

        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        if (queryKey.Length > 0)
            seenKeys.Add(queryKey);

        var queryScript = ClassifyScript(trimmed);

        // Bucket cleaned candidates by script so we maximize cross-script reach (CN + EN + JP).
        var latin = new List<string>(4);
        var han = new List<string>(4);
        var kana = new List<string>(4);
        var other = new List<string>(2);

        foreach (string raw in candidateAliases)
        {
            string? cleaned = CleanSearchAlias(raw);
            if (cleaned is null) continue;
            string key = TextKey.Normalize(cleaned);
            if (key.Length == 0 || !seenKeys.Add(key)) continue;

            switch (ClassifyScript(cleaned))
            {
                case WorkshopAliasScript.Latin: latin.Add(cleaned); break;
                case WorkshopAliasScript.Han: han.Add(cleaned); break;
                case WorkshopAliasScript.Kana: kana.Add(cleaned); break;
                default: other.Add(cleaned); break;
            }
        }

        // Preferred cross-script order depending on what script the user typed.
        List<string>[] priorityOrder = queryScript switch
        {
            WorkshopAliasScript.Han => [latin, kana, han, other],
            WorkshopAliasScript.Latin => [han, kana, latin, other],
            WorkshopAliasScript.Kana => [han, latin, kana, other],
            _ => [latin, han, kana, other]
        };

        // Pass 1: take at most 1 best candidate from each distinct script bucket first.
        foreach (var bucket in priorityOrder)
        {
            if (selected.Count >= cap) break;
            if (bucket.Count > 0)
            {
                selected.Add(bucket[0]);
                bucket.RemoveAt(0);
            }
        }

        // Pass 2: if slots remain, fill from remaining candidates in priority order.
        foreach (var bucket in priorityOrder)
        {
            while (selected.Count < cap && bucket.Count > 0)
            {
                selected.Add(bucket[0]);
                bucket.RemoveAt(0);
            }
        }

        return selected.ToArray();
    }

    internal static WorkshopAliasScript ClassifyScript(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return WorkshopAliasScript.Other;
        bool hasHan = false;
        bool hasKana = false;
        bool hasLatin = false;

        foreach (char ch in text)
        {
            if ((ch >= '\u3040' && ch <= '\u30ff') || (ch >= '\uff66' && ch <= '\uff9f'))
                hasKana = true;
            else if (ch >= '\u3400' && ch <= '\u9fff')
                hasHan = true;
            else if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z'))
                hasLatin = true;
        }

        // Kana distinguishes Japanese strings from Chinese strings even when Kanji is also present.
        if (hasKana) return WorkshopAliasScript.Kana;
        if (hasHan) return WorkshopAliasScript.Han;
        if (hasLatin) return WorkshopAliasScript.Latin;
        return WorkshopAliasScript.Other;
    }

    /// <summary>
    /// Cleans Danbooru underscores and trailing disambiguation parens, and filters dirty/too-generic tokens.
    /// </summary>
    internal static string? CleanSearchAlias(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();
        if (s.Length == 0 || s.Length > 72) return null;
        if (s[0] == '/' || s[0] == ':' || s[0] == '(') return null;

        // Strip trailing parenthetical disambiguator e.g. "Frieren (Sousou no Frieren)" -> "Frieren"
        s = TrailingParenRegex().Replace(s, "").Trim();
        if (s.Length == 0) return null;

        // Clean Danbooru underscore slugs for Latin terms e.g. "raiden_shogun" -> "raiden shogun"
        if (s.Contains('_') && ClassifyScript(s) == WorkshopAliasScript.Latin)
            s = s.Replace('_', ' ');

        s = MultiWhitespaceRegex().Replace(s, " ").Trim();
        if (s.Length == 0) return null;

        string lower = s.ToLowerInvariant();
        foreach (string noisy in NoisyTokenSubstrings)
        {
            if (lower.Contains(noisy, StringComparison.Ordinal))
                return null;
        }

        string norm = TextKey.Normalize(s);
        if (norm.Length == 0) return null;

        var script = ClassifyScript(s);
        if (script == WorkshopAliasScript.Latin || script == WorkshopAliasScript.Other)
        {
            if (norm.Length <= 2 && !WhitelistedShortLatinTerms.Contains(norm))
                return null;
            if (AllDigitsRegex().IsMatch(norm))
                return null;
        }
        else
        {
            if (norm.Length < 2)
                return null;
        }

        return s;
    }

    private static bool CanPrefixFallback(string normalized)
    {
        if (normalized.Length >= 3) return true;
        if (normalized.Length >= 2)
        {
            var script = ClassifyScript(normalized);
            return script is WorkshopAliasScript.Han or WorkshopAliasScript.Kana;
        }
        return false;
    }

    private static int[]? FindPrefixMatches(FrozenDictionary<string, int[]> map, string prefix, int limit)
    {
        if (map.Count == 0) return null;
        List<int>? matches = null;
        HashSet<int>? seen = null;

        foreach (string key in map.Keys)
        {
            if (key.Length > prefix.Length && key.StartsWith(prefix, StringComparison.Ordinal))
            {
                if (map.TryGetValue(key, out int[]? indices))
                {
                    matches ??= new List<int>(limit * 2);
                    seen ??= new HashSet<int>();
                    for (int i = 0; i < indices.Length; i++)
                    {
                        if (seen.Add(indices[i]))
                        {
                            matches.Add(indices[i]);
                            if (matches.Count >= limit * 2)
                                return matches.ToArray();
                        }
                    }
                }
            }
        }

        return matches?.ToArray();
    }

    private static WorkEntry? SelectBestWork(CompiledLayer layer, int[]? indices)
    {
        if (indices is null || indices.Length == 0) return null;
        WorkEntry? best = null;
        for (int i = 0; i < indices.Length; i++)
        {
            int idx = indices[i];
            if ((uint)idx >= (uint)layer.Works.Length) continue;
            var cand = layer.Works[idx];
            if (best is null || cand.Popularity > best.Popularity)
                best = cand;
        }
        return best;
    }

    private static CharEntry? SelectBestChar(CompiledLayer layer, int[]? indices)
    {
        if (indices is null || indices.Length == 0) return null;
        CharEntry? best = null;
        for (int i = 0; i < indices.Length; i++)
        {
            int idx = indices[i];
            if ((uint)idx >= (uint)layer.Characters.Length) continue;
            var cand = layer.Characters[idx];
            if (best is null || cand.Popularity > best.Popularity)
                best = cand;
        }
        return best;
    }

    private static WorkEntry? FindCounterpartWork(WorkEntry source, CompiledLayer target)
    {
        if (target.Works.Length == 0) return null;
        string nameKey = TextKey.Normalize(source.Name);
        if (nameKey.Length > 0 && target.WorkKeyToIndices.TryGetValue(nameKey, out int[]? hits))
            return SelectBestWork(target, hits);

        for (int i = 0; i < source.Aliases.Length; i++)
        {
            string key = TextKey.Normalize(source.Aliases[i]);
            if (key.Length > 0 && target.WorkKeyToIndices.TryGetValue(key, out int[]? aliasHits))
                return SelectBestWork(target, aliasHits);
        }
        return null;
    }

    private static CharEntry? FindCounterpartChar(CharEntry source, CompiledLayer target)
    {
        if (target.Characters.Length == 0) return null;
        string nameKey = TextKey.Normalize(source.Name);
        if (nameKey.Length > 0 && target.CharKeyToIndices.TryGetValue(nameKey, out int[]? hits))
            return SelectBestChar(target, hits);

        for (int i = 0; i < source.Aliases.Length; i++)
        {
            string key = TextKey.Normalize(source.Aliases[i]);
            if (key.Length > 0 && target.CharKeyToIndices.TryGetValue(key, out int[]? aliasHits))
                return SelectBestChar(target, aliasHits);
        }
        return null;
    }

    private static void AppendAliases(
        List<WorkshopAliasTerm> target,
        HashSet<string> seenKeys,
        string primaryName,
        string[] aliases,
        WorkshopAliasSource source,
        int maxAliases)
    {
        TryAddAlias(target, seenKeys, primaryName, source, maxAliases);
        for (int i = 0; i < aliases.Length && target.Count < maxAliases; i++)
            TryAddAlias(target, seenKeys, aliases[i], source, maxAliases);
    }

    private static void TryAddAlias(
        List<WorkshopAliasTerm> target,
        HashSet<string> seenKeys,
        string? raw,
        WorkshopAliasSource source,
        int maxAliases)
    {
        if (target.Count >= maxAliases) return;
        string? cleaned = CleanSearchAlias(raw);
        if (cleaned is null) return;
        string key = TextKey.Normalize(cleaned);
        if (key.Length == 0 || !seenKeys.Add(key)) return;
        target.Add(new WorkshopAliasTerm(cleaned, key, source, ClassifyScript(cleaned)));
    }

    private static WorkshopWorkSummary BuildWorkSummary(WorkEntry? localWork, WorkEntry? offlineWork)
    {
        string id = localWork?.Id ?? offlineWork!.Id;
        string displayName = localWork?.Name ?? offlineWork!.Name;
        int popularity = Math.Max(localWork?.Popularity ?? 0, offlineWork?.Popularity ?? 0);
        var source = (localWork, offlineWork) switch
        {
            (not null, not null) => WorkshopAliasSource.Merged,
            (not null, null) => WorkshopAliasSource.LocalRules,
            _ => WorkshopAliasSource.OfflinePack
        };

        var seen = new HashSet<string>(StringComparer.Ordinal);
        string displayKey = TextKey.Normalize(displayName);
        if (displayKey.Length > 0) seen.Add(displayKey);

        var aliases = new List<string>(8);
        void AddAll(string? name, string[]? list)
        {
            if (!string.IsNullOrWhiteSpace(name))
            {
                string? c = CleanSearchAlias(name);
                if (c is not null && seen.Add(TextKey.Normalize(c)) && aliases.Count < 8)
                    aliases.Add(c);
            }
            if (list is null) return;
            foreach (string a in list)
            {
                if (aliases.Count >= 8) break;
                string? c = CleanSearchAlias(a);
                if (c is not null && seen.Add(TextKey.Normalize(c)))
                    aliases.Add(c);
            }
        }

        AddAll(localWork?.Name, localWork?.Aliases);
        AddAll(offlineWork?.Name, offlineWork?.Aliases);

        return new WorkshopWorkSummary(id, displayName, aliases.ToArray(), popularity, source);
    }

    private static IReadOnlyList<WorkshopWorkCharacterSummary> CollectMergedWorkCharacters(
        CompiledLayer localLayer,
        WorkEntry? localWork,
        CompiledLayer offlineLayer,
        WorkEntry? offlineWork,
        int limit)
    {
        if (limit <= 0) return [];

        // Zero-overhead fast path: pure offline pack work already has CharacterIndices pre-sorted
        // by popularity descending and aliases pre-cleaned at build time.
        if (localWork is null && offlineWork is not null)
        {
            int count = Math.Min(limit, offlineWork.CharacterIndices.Length);
            if (count == 0) return [];
            var fast = new WorkshopWorkCharacterSummary[count];
            int written = 0;
            for (int i = 0; i < offlineWork.CharacterIndices.Length && written < count; i++)
            {
                int ci = offlineWork.CharacterIndices[i];
                if ((uint)ci >= (uint)offlineLayer.Characters.Length) continue;
                var ch = offlineLayer.Characters[ci];
                fast[written++] = new WorkshopWorkCharacterSummary(
                    CharacterId: ch.Id,
                    DisplayName: ch.Name,
                    Aliases: ch.Aliases,
                    Popularity: ch.Popularity,
                    Source: WorkshopAliasSource.OfflinePack);
            }
            return written == count ? fast : fast[..written];
        }

        int initialCap = Math.Min(limit * 2, 64);
        var byKey = new Dictionary<string, WorkshopWorkCharacterSummary>(initialCap, StringComparer.Ordinal);
        var order = new List<string>(initialCap);

        void MergeChar(CharEntry ch, WorkshopAliasSource source, bool preCleanedAliases)
        {
            string key = TextKey.Normalize(ch.Name);
            if (key.Length == 0) return;

            if (byKey.TryGetValue(key, out var existing))
            {
                byKey[key] = EnrichCharacterSummary(existing, ch, source, key, preCleanedAliases);
                return;
            }

            // Match incoming character aliases against already-merged local characters (e.g. "芙莉莲" vs "Frieren").
            for (int i = 0; i < ch.Aliases.Length; i++)
            {
                string ak = TextKey.Normalize(ch.Aliases[i]);
                if (ak.Length > 0 && byKey.TryGetValue(ak, out var matchedByAlias))
                {
                    byKey[ak] = EnrichCharacterSummary(matchedByAlias, ch, source, ak, preCleanedAliases);
                    return;
                }
            }

            string[] finalAliases;
            if (preCleanedAliases)
            {
                finalAliases = ch.Aliases;
            }
            else
            {
                var cleanAliases = new List<string>(ch.Aliases.Length);
                var seenA = new HashSet<string>(StringComparer.Ordinal) { key };
                foreach (string a in ch.Aliases)
                {
                    string? cleaned = CleanSearchAlias(a);
                    if (cleaned is null) continue;
                    string ak = TextKey.Normalize(cleaned);
                    if (ak.Length > 0 && seenA.Add(ak) && cleanAliases.Count < 8)
                        cleanAliases.Add(cleaned);
                }
                finalAliases = cleanAliases.ToArray();
            }

            byKey[key] = new WorkshopWorkCharacterSummary(
                CharacterId: ch.Id,
                DisplayName: ch.Name,
                Aliases: finalAliases,
                Popularity: ch.Popularity,
                Source: source);
            order.Add(key);
        }

        if (localWork is not null)
        {
            int localCap = Math.Min(localWork.CharacterIndices.Length, limit * 2);
            for (int i = 0; i < localCap; i++)
            {
                int ci = localWork.CharacterIndices[i];
                if ((uint)ci < (uint)localLayer.Characters.Length)
                    MergeChar(localLayer.Characters[ci], WorkshopAliasSource.LocalRules, preCleanedAliases: false);
            }
        }

        if (offlineWork is not null)
        {
            // Offline pack indices are pre-sorted by popularity descending; scan only enough to fill
            // remaining slots plus overlap checks with local characters.
            int scanBudget = Math.Min(offlineWork.CharacterIndices.Length, limit + order.Count + 8);
            for (int i = 0; i < scanBudget; i++)
            {
                int ci = offlineWork.CharacterIndices[i];
                if ((uint)ci < (uint)offlineLayer.Characters.Length)
                    MergeChar(offlineLayer.Characters[ci], WorkshopAliasSource.OfflinePack, preCleanedAliases: true);
            }
        }

        return order
            .Select(k => byKey[k])
            .OrderByDescending(static c => c.Popularity)
            .ThenBy(static c => c.DisplayName, StringComparer.Ordinal)
            .Take(limit)
            .ToArray();
    }

    private static WorkshopWorkCharacterSummary EnrichCharacterSummary(
        WorkshopWorkCharacterSummary existing,
        CharEntry incoming,
        WorkshopAliasSource incomingSource,
        string existingKey,
        bool preCleanedAliases)
    {
        var aliasSet = new HashSet<string>(StringComparer.Ordinal) { existingKey };
        var merged = new List<string>(Math.Min(8, existing.Aliases.Length + incoming.Aliases.Length + 1));
        foreach (string a in existing.Aliases)
        {
            string ak = TextKey.Normalize(a);
            if (ak.Length > 0 && aliasSet.Add(ak) && merged.Count < 8)
                merged.Add(a);
        }

        string? incomingName = preCleanedAliases ? incoming.Name : CleanSearchAlias(incoming.Name);
        if (incomingName is not null)
        {
            string nk = TextKey.Normalize(incomingName);
            if (nk.Length > 0 && aliasSet.Add(nk) && merged.Count < 8)
                merged.Add(incomingName);
        }

        foreach (string a in incoming.Aliases)
        {
            if (merged.Count >= 8) break;
            string? cleaned = preCleanedAliases ? a : CleanSearchAlias(a);
            if (cleaned is null) continue;
            string ak = TextKey.Normalize(cleaned);
            if (ak.Length > 0 && aliasSet.Add(ak))
                merged.Add(cleaned);
        }

        return existing with
        {
            Aliases = merged.ToArray(),
            Popularity = Math.Max(existing.Popularity, incoming.Popularity),
            Source = existing.Source == incomingSource ? incomingSource : WorkshopAliasSource.Merged
        };
    }

    [GeneratedRegex(@"\s*[（(][^()（）]{1,48}[)）]\s*$")]
    private static partial Regex TrailingParenRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiWhitespaceRegex();

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex AllDigitsRegex();
}
