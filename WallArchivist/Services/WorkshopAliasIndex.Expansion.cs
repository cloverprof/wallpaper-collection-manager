using WallArchivist.Classification;

namespace WallArchivist.Services;

internal sealed partial class WorkshopAliasIndex
{
    private readonly record struct Part(string Text, WorkshopAliasResolution? Entity, bool Quoted);

    internal WorkshopAliasResolution ExpandQuery(string raw, ClassificationRules? rules,
        int? maxTerms = null, int maxAliases = DefaultMaxAliases,
        int maxCharacters = DefaultMaxRelatedCharacters, WorkshopAliasResolution? online = null)
    {
        var branches = SearchSyntax.Branches(raw, MaxSearchTerms);
        int cap = Math.Clamp(maxTerms ?? (branches.Count == 1 ? DefaultMaxMultiSearchTerms : MaxSearchTerms),
            1, MaxSearchTerms);
        if (branches.Count == 0) return WorkshopAliasResolution.Empty(raw);

        WorkshopAliasResolution Enrich(WorkshopAliasResolution local) =>
            online is not null && local.RawQuery.Equals(online.RawQuery, StringComparison.OrdinalIgnoreCase)
                ? MergeResolutions(local, online, cap, maxAliases, maxCharacters)
                : local;

        // Keep work drill-down and prefix suggestions for standalone searches only.
        if (branches.Count == 1 && !SearchSyntax.HasQuotes(raw) && !branches[0].Any(SearchSyntax.IsNegative))
        {
            var whole = Enrich(ResolveEntity(raw, rules, cap, maxAliases, maxCharacters,
                allowPrefix: branches[0].Length == 1, includeWork: true));
            if (whole.IsExactMatch || branches[0].Length == 1) return whole;
        }

        var terms = new List<string>(cap);
        var variants = new List<string[]>(branches.Count);
        string? lookup = null;
        bool matched = false;
        bool diverse = false;
        foreach (string[] branch in branches.Take(cap))
        {
            // Reserve slots for explicit alternatives before filling any automatic variants.
            string original = string.Join(' ', branch);
            Add(original);
            var parts = new List<Part>(branch.Length);
            for (int i = 0; i < branch.Length;)
            {
                string token = branch[i];
                bool quoted = token.StartsWith('"');
                if (!SearchSyntax.IsNegative(token))
                {
                    int length = quoted ? 1 : SpanLength(branch, i);
                    for (; length > 0; length--)
                    {
                        string candidate = length == 1 ? token.Trim('"') : string.Join(" ", branch, i, length);
                        var entity = Enrich(ResolveEntity(candidate, rules, maxAliases: maxAliases,
                            allowToken: !quoted && length == 1));
                        if (!entity.HasSuggestions) continue;
                        matched = true;
                        diverse |= entity.HasScriptVariants;
                        if (entity.NeedsOnlineEnrichment) lookup ??= candidate;
                        parts.Add(new(string.Join(" ", branch, i, length), entity, quoted));
                        break;
                    }
                    if (length > 0)
                    {
                        i += length;
                        continue;
                    }
                    if (quoted) lookup ??= token.Trim('"');
                }
                parts.Add(new(token, null, false));
                i++;
            }
            variants.Add(Rewrite(parts));
        }

        for (int slot = 0; slot < 3 && terms.Count < cap; slot++)
            foreach (var options in variants)
                if (slot < options.Length) Add(options[slot]);

        var aliases = terms.Skip(1).Take(maxAliases).Select(text =>
            new WorkshopAliasTerm(text, TextKey.Normalize(text), WorkshopAliasSource.Merged, ClassifyScript(text))).ToArray();
        return new WorkshopAliasResolution(raw, TextKey.Normalize(raw), matched, false,
            WorkshopAliasSource.Merged, aliases, terms, null, [])
        {
            ExplicitTerms = branches.Count > 1 ? branches.Take(cap).Select(b => string.Join(' ', b)).ToArray() : [],
            IsCompound = true,
            CompoundLookup = lookup,
            HasCompoundVariants = diverse
        };

        void Add(string text)
        {
            if (terms.Count < cap && !terms.Contains(text, StringComparer.OrdinalIgnoreCase))
                terms.Add(text);
        }
    }

    internal static int SpanLength(string[] branch, int start)
    {
        int length = 1;
        while (length < 3 && start + length < branch.Length
            && !SearchSyntax.IsNegative(branch[start + length]) && !branch[start + length].Contains('"'))
            length++;
        return length;
    }

    private static readonly WorkshopAliasScript[] RewriteScripts =
    [
        WorkshopAliasScript.Latin,
        WorkshopAliasScript.Han,
        WorkshopAliasScript.Kana
    ];

    // Align all entity spans to the same target script. Never take a Cartesian product.
    private static string[] Rewrite(List<Part> parts)
    {
        List<string> result = new(RewriteScripts.Length);
        var words = new string[parts.Count];
        for (int s = 0; s < RewriteScripts.Length; s++)
        {
            var script = RewriteScripts[s];
            bool changed = false;
            for (int i = 0; i < words.Length; i++)
            {
                var part = parts[i];
                words[i] = part.Text;
                if (part.Entity is not { } entity) continue;

                var originalScript = ClassifyScript(part.Text);
                if (originalScript == script) continue;

                WorkshopAliasTerm? alias = FindFirstByScript(entity.Aliases, script);
                // Prefer the written Japanese name to an all-hiragana reading for Han names.
                if (script == WorkshopAliasScript.Kana && originalScript == WorkshopAliasScript.Han
                    && (alias is null || IsAllHiragana(alias.DisplayText)))
                {
                    alias = FindFirstByNormalizedKey(entity.Aliases, entity.NormalizedQuery);
                }
                if (alias is null) continue;
                words[i] = part.Quoted ? $"\"{alias.DisplayText}\"" : alias.DisplayText;
                changed = true;
            }
            if (changed) result.Add(string.Join(' ', words));
        }
        return result.ToArray();
    }

    private static WorkshopAliasTerm? FindFirstByScript(IReadOnlyList<WorkshopAliasTerm> aliases, WorkshopAliasScript script)
    {
        for (int i = 0; i < aliases.Count; i++)
        {
            if (aliases[i].Script == script)
                return aliases[i];
        }
        return null;
    }

    private static WorkshopAliasTerm? FindFirstByNormalizedKey(IReadOnlyList<WorkshopAliasTerm> aliases, string normalizedKey)
    {
        for (int i = 0; i < aliases.Count; i++)
        {
            if (string.Equals(aliases[i].NormalizedKey, normalizedKey, StringComparison.Ordinal))
                return aliases[i];
        }
        return null;
    }

    private static bool IsAllHiragana(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch < 'ぁ' || ch > 'ゖ')
                return false;
        }
        return true;
    }
}
