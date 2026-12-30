namespace WallArchivist.Classification;

public enum FacetKind
{
    Work, Character, Author, Type, Scenery, WorkshopTag, Preference, TitleKeyword, Custom,
    ColorTone, Brightness, Complexity,
    /// <summary>Legacy deprecated dimension kept solely so StyleScale stays at numeric value 13 and old JSON deserializes cleanly.</summary>
    Mood,
    StyleScale,
    Rating,
    ObjectElement
}
public readonly record struct FacetKey(FacetKind Kind, string Id);
public sealed record ClassificationTag(FacetKey Key, string Name, string Evidence,
    IReadOnlyList<string>? SearchAliases = null, string? NameInWork = null);
public readonly record struct WallpaperSortMetrics(
    uint SubscriptionTime,
    long DiskBytes,
    uint CreationTime,
    uint UpdateTime,
    ulong Subscribers,
    ulong Favorites,
    double Score,
    bool IsApproved);

public sealed record FacetOption(FacetKey Key, string Name, int Count, string? CoverWallpaperKey = null)
{
    internal uint LatestSubscriptionTime { get; init; }
    internal long TotalBytes { get; init; }
    internal int KnownSizeCount { get; init; }
    internal uint LatestCreationTime { get; init; }
    internal uint LatestUpdateTime { get; init; }
    internal ulong MaxSubscribers { get; init; }
    internal ulong MaxFavorites { get; init; }
    internal double BestScore { get; init; }
    internal int ApprovedCount { get; init; }
    public string CountLabel => Services.UiText.Format($"{Count:N0} 张壁纸");
    public string ShortCountLabel => Services.UiText.Format($"{Count:N0} 张");
    public override string ToString() => $"{Name}（{Count}）";
}

public sealed record ClassificationInput(
    string Key, string? WorkshopId, string Title, string? Alias, string? Type,
    IReadOnlyList<string> WorkshopTags, IReadOnlyList<string> Preferences, string? AuthorId, string? AuthorName,
    Services.ArchiveRating EffectiveRating = Services.ArchiveRating.Unknown, string? RatingEvidence = null);

public sealed class ClassificationIndex
{
    private readonly record struct TagSearchMeta(string NormalizedName, bool HasCompactPunct);

    private sealed class TagBundle(ClassificationTag[] tags, TagSearchMeta[] meta)
    {
        public ClassificationTag[] Tags { get; } = tags;
        public TagSearchMeta[] Meta { get; } = meta;
    }

    private sealed class Entry(string? workshopId, string rawTitle, string? rawAlias, string title, string alias, ClassificationTag[] automaticTags, TagBundle activeTags)
    {
        public string? WorkshopId { get; } = workshopId;
        public string RawTitle { get; } = rawTitle;
        public string? RawAlias { get; } = rawAlias;
        public string Title { get; } = title;
        public string Alias { get; } = alias;
        public ClassificationTag[] AutomaticTags { get; set; } = automaticTags;
        public TagBundle ActiveTags { get; set; } = activeTags;
        public ClassificationTag[] Tags => ActiveTags.Tags;
    }
    private sealed record Matcher(string[] Terms, bool WholeWords)
    {
        public string? Match(string title, string alias, IReadOnlySet<string>? allowed = null) =>
            Terms.FirstOrDefault(term => (allowed is null || allowed.Contains(term)) &&
                (TextKey.ContainsTerm(title, term, WholeWords) || TextKey.ContainsTerm(alias, term, WholeWords)));

        public void CollectSpans(int ownerIndex, string text, List<(int Owner, int Start, int End, string Term)> output,
            List<(int Start, int End)> scratch)
        {
            if (text.Length == 0) return;
            for (int i = 0; i < Terms.Length; i++)
            {
                string term = Terms[i];
                scratch.Clear();
                TextKey.CollectSpans(text, term, WholeWords, scratch);
                for (int j = 0; j < scratch.Count; j++)
                    output.Add((ownerIndex, scratch[j].Start, scratch[j].End, term));
            }
        }

        public static Matcher Create(string name, string[]? aliases, bool wholeWords = false) => new(
            (aliases ?? []).Append(name).Select(TextKey.Normalize).Distinct(StringComparer.Ordinal)
            .OrderByDescending(term => term.Length).ToArray(), wholeWords);
    }

    private static bool IsSpanStrictlyContained(int owner, int start, int end,
        List<(int Owner, int Start, int End, string Term)> allSpans)
    {
        int len = end - start;
        for (int i = 0; i < allSpans.Count; i++)
        {
            var other = allSpans[i];
            if (other.Owner == owner) continue;
            if (other.Start <= start && end <= other.End && (other.End - other.Start) > len)
                return true;
        }
        return false;
    }

    private static string? LongestUncontainedTerm(int owner,
        List<(int Owner, int Start, int End, string Term)> titleSpans,
        List<(int Owner, int Start, int End, string Term)> aliasSpans)
    {
        string? best = null;
        for (int i = 0; i < titleSpans.Count; i++)
        {
            var span = titleSpans[i];
            if (span.Owner != owner) continue;
            if (best is not null && span.Term.Length <= best.Length) continue;
            if (!IsSpanStrictlyContained(owner, span.Start, span.End, titleSpans))
                best = span.Term;
        }
        for (int i = 0; i < aliasSpans.Count; i++)
        {
            var span = aliasSpans[i];
            if (span.Owner != owner) continue;
            if (best is not null && span.Term.Length <= best.Length) continue;
            if (!IsSpanStrictlyContained(owner, span.Start, span.End, aliasSpans))
                best = span.Term;
        }
        return best;
    }

    private static string? FirstUncontainedAllowedTerm(int owner, IReadOnlySet<string> allowed,
        List<(int Owner, int Start, int End, string Term)> titleSpans,
        List<(int Owner, int Start, int End, string Term)> aliasSpans)
    {
        for (int i = 0; i < titleSpans.Count; i++)
        {
            var span = titleSpans[i];
            if (span.Owner == owner && allowed.Contains(span.Term)
                && !IsSpanStrictlyContained(owner, span.Start, span.End, titleSpans))
                return span.Term;
        }
        for (int i = 0; i < aliasSpans.Count; i++)
        {
            var span = aliasSpans[i];
            if (span.Owner == owner && allowed.Contains(span.Term)
                && !IsSpanStrictlyContained(owner, span.Start, span.End, aliasSpans))
                return span.Term;
        }
        return null;
    }

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<FacetKey, ClassificationTag> _namedTags = [];
    private readonly Dictionary<string, TagSearchMeta> _tagNameMeta = new(StringComparer.Ordinal);
    private readonly Services.CommunityObjectPack? _communityObjects;
    private static readonly FacetKey UnconfirmedWork = new(FacetKind.Work, "");
    public IReadOnlyList<string> FrequentKeywords { get; }

    private TagSearchMeta ResolveTagSearchMeta(string name)
    {
        if (name.Length == 0) return new("", false);
        if (_tagNameMeta.TryGetValue(name, out var cached)) return cached;
        var meta = new TagSearchMeta(TextKey.Normalize(name), TextKey.HasCompactPunctuation(name));
        _tagNameMeta[name] = meta;
        return meta;
    }

    private TagBundle BuildTagBundle(ClassificationTag[] tags)
    {
        var meta = new TagSearchMeta[tags.Length];
        for (int i = 0; i < tags.Length; i++)
            meta[i] = ResolveTagSearchMeta(tags[i].Name);
        return new TagBundle(tags, meta);
    }

    public ClassificationIndex(IEnumerable<ClassificationInput> inputs, ClassificationRules rules)
        : this(inputs, rules, visualStyles: null, visualObjects: null, communityObjects: null) { }

    internal ClassificationIndex(
        IEnumerable<ClassificationInput> inputs,
        ClassificationRules rules,
        IReadOnlyDictionary<string, Services.VisualStyleEntry>? visualStyles,
        IReadOnlyDictionary<string, Services.VisualObjectEntry>? visualObjects = null,
        Services.CommunityObjectPack? communityObjects = null)
    {
        _communityObjects = communityObjects;
        var works = (rules.Works ?? []).Select(work => (
            Rule: work,
            Key: new FacetKey(FacetKind.Work, work.Id),
            Match: Matcher.Create(work.Name, work.Aliases),
            Characters: (work.Characters ?? []).Select(character => (
                Rule: character,
                Key: new FacetKey(FacetKind.Character, $"{work.Id}/{character.Id}"),
                DisplayName: $"{work.Name} › {character.Name}",
                Match: Matcher.Create(character.Name, character.Aliases,
                    character.MatchWholeWords))).ToArray())).ToArray();
        var unambiguousRoleTerms = works.SelectMany(work => work.Characters.Where(character => character.Rule.MatchTitle != false)
                .SelectMany(character => character.Match.Terms)
                .Distinct(StringComparer.Ordinal))
            .GroupBy(term => term, StringComparer.Ordinal)
            .Where(owners => owners.Count() == 1).Select(owners => owners.Key).ToHashSet(StringComparer.Ordinal);
        var scenery = (rules.Scenery ?? []).Select(rule => (
            Rule: rule,
            Key: new FacetKey(FacetKind.Scenery, rule.Id),
            Match: Matcher.Create(rule.Name, rule.Aliases))).ToArray();
        var items = rules.Items ?? new Dictionary<string, ItemLabels>();

        foreach (var work in works)
        {
            _namedTags.TryAdd(work.Key, new(work.Key, work.Rule.Name, "", work.Match.Terms));
            foreach (var character in work.Characters)
            {
                _namedTags.TryAdd(character.Key, new(character.Key, character.DisplayName,
                    "", character.Match.Terms, character.Rule.Name));
            }
        }
        foreach (var scene in scenery)
        {
            _namedTags.TryAdd(scene.Key, new(scene.Key, scene.Rule.Name, "", scene.Match.Terms));
        }
        foreach (var obj in Services.ObjectElementTaxonomy.Objects)
        {
            var objKey = new FacetKey(FacetKind.ObjectElement, obj.Id);
            _namedTags.TryAdd(objKey, new(objKey, Services.UiText.Get(obj.Name), "", obj.SearchAliases));
        }

        // Intern identical ClassificationTag instances across wallpapers (e.g. shared Type, WorkshopTag,
        // Author, VisualStyle, and repeated Work/Character/Scenery matches) to cut retained heap objects.
        var tagPool = new Dictionary<(FacetKey Key, string Name, string Evidence, string? NameInWork), ClassificationTag>();
        var tagBuf = new List<ClassificationTag>(16);
        var seenKeys = new HashSet<FacetKey>();
        var spanScratch = new List<(int Start, int End)>(4);
        var workTitleSpans = new List<(int Owner, int Start, int End, string Term)>(8);
        var workAliasSpans = new List<(int Owner, int Start, int End, string Term)>(8);
        var charTitleSpans = new List<(int Owner, int Start, int End, string Term)>(8);
        var charAliasSpans = new List<(int Owner, int Start, int End, string Term)>(8);
        var charHitBuf = new List<(CharacterRule Rule, FacetKey Key, string DisplayName, Matcher Match,
            string? Hit, CharacterReference? Imported)>(8);

        foreach (var input in inputs)
        {
            var title = TextKey.Normalize(input.Title);
            var alias = TextKey.Normalize(input.Alias);
            tagBuf.Clear();
            seenKeys.Clear();
            var imported = input.WorkshopId is { } id ? items.GetValueOrDefault(id) : null;
            bool matchTitle = imported?.ReplaceTitleWorksAndCharacters != true;
            string importedEvidence = imported?.Vision is { } vision
                ? string.IsNullOrWhiteSpace(vision.Clue) ? vision.Source : $"{vision.Source} · {vision.Clue}"
                : "导入指定";

            void AddFacet(FacetKey facet, string label, string evidence, string[]? synonyms = null,
                string? nameInWork = null)
            {
                if (!seenKeys.Add(facet)) return;
                var poolKey = (facet, label, evidence, nameInWork);
                if (!tagPool.TryGetValue(poolKey, out var tag) || !ReferenceEquals(tag.SearchAliases, synonyms))
                {
                    tag = new ClassificationTag(facet, label, evidence, synonyms, nameInWork);
                    tagPool.TryAdd(poolKey, tag);
                }
                tagBuf.Add(tag);
            }

            void Add(FacetKind kind, string key, string label, string evidence, string[]? synonyms = null,
                string? nameInWork = null) =>
                AddFacet(new FacetKey(kind, key), label, evidence, synonyms, nameInWork);

            workTitleSpans.Clear();
            workAliasSpans.Clear();
            if (matchTitle)
            {
                for (int wi = 0; wi < works.Length; wi++)
                {
                    works[wi].Match.CollectSpans(wi, title, workTitleSpans, spanScratch);
                    works[wi].Match.CollectSpans(wi, alias, workAliasSpans, spanScratch);
                }
            }

            for (int wi = 0; wi < works.Length; wi++)
            {
                var work = works[wi];
                var explicitWork = imported?.WorkIds?.Contains(work.Rule.Id, StringComparer.Ordinal) == true;
                var workHit = matchTitle ? LongestUncontainedTerm(wi, workTitleSpans, workAliasSpans) : null;

                charTitleSpans.Clear();
                charAliasSpans.Clear();
                if (matchTitle)
                {
                    for (int ci = 0; ci < work.Characters.Length; ci++)
                    {
                        var character = work.Characters[ci];
                        if (character.Rule.MatchTitle == false) continue;
                        character.Match.CollectSpans(ci, title, charTitleSpans, spanScratch);
                        character.Match.CollectSpans(ci, alias, charAliasSpans, spanScratch);
                    }
                }

                charHitBuf.Clear();
                (CharacterRule? Rule, string? Hit) titleRole = default;
                CharacterRule? importedRoleRule = null;
                CharacterReference? importedRoleRef = null;
                for (int ci = 0; ci < work.Characters.Length; ci++)
                {
                    var character = work.Characters[ci];
                    var hit = matchTitle && character.Rule.MatchTitle != false
                        ? LongestUncontainedTerm(ci, charTitleSpans, charAliasSpans) : null;
                    var importedChar = imported?.Characters?.FirstOrDefault(item => item.WorkId == work.Rule.Id
                        && item.CharacterId == character.Rule.Id);
                    if (importedChar is null && hit is null) continue;
                    charHitBuf.Add((character.Rule, character.Key, character.DisplayName, character.Match, hit, importedChar));
                    if (titleRole.Rule is null && !character.Rule.RequiresWork && hit is not null
                        && (unambiguousRoleTerms.Contains(hit)
                            || FirstUncontainedAllowedTerm(ci, unambiguousRoleTerms, charTitleSpans, charAliasSpans) is not null))
                        titleRole = (character.Rule, hit);
                    if (importedRoleRule is null && importedChar is not null)
                    {
                        importedRoleRule = character.Rule;
                        importedRoleRef = importedChar;
                    }
                }

                if (!explicitWork && workHit is null && titleRole.Rule is null && importedRoleRule is null) continue;

                string workEvidence = workHit is not null ? $"名称匹配：{workHit}"
                    : explicitWork ? imported?.WorkEvidence?.GetValueOrDefault(work.Rule.Id) ?? importedEvidence
                    : titleRole.Rule is not null ? $"由角色匹配：{titleRole.Rule.Name}"
                    : $"由角色匹配：{importedRoleRule!.Name} · {importedRoleRef?.Evidence ?? importedEvidence}";
                AddFacet(work.Key, work.Rule.Name, workEvidence, work.Match.Terms);
                for (int hi = 0; hi < charHitBuf.Count; hi++)
                {
                    var character = charHitBuf[hi];
                    AddFacet(character.Key, character.DisplayName,
                        character.Hit is not null ? $"名称匹配：{character.Hit}"
                            : character.Imported?.Evidence ?? importedEvidence, character.Match.Terms, character.Rule.Name);
                }
            }

            foreach (var rule in scenery)
            {
                var explicitScene = imported?.SceneryIds?.Contains(rule.Rule.Id, StringComparer.Ordinal) == true;
                var hit = rule.Match.Match(title, alias);
                if (explicitScene || hit is not null)
                    AddFacet(rule.Key, rule.Rule.Name,
                        hit is not null ? $"名称匹配：{hit}" : importedEvidence, rule.Match.Terms);
            }

            string authorName = string.IsNullOrWhiteSpace(input.AuthorName)
                ? input.AuthorId is null ? "作者未知" : $"Steam {input.AuthorId}"
                : input.AuthorName.Trim();
            string authorKey = input.AuthorId ?? (string.IsNullOrWhiteSpace(input.AuthorName)
                ? "" : "name:" + TextKey.Normalize(input.AuthorName));
            Add(FacetKind.Author, authorKey, authorName, authorKey.Length == 0 ? "缺少作者资料" : "工坊作者");
            string type = TextKey.Normalize(input.Type);
            Add(FacetKind.Type, type, TypeName(type), "壁纸项目");
            Add(FacetKind.Rating,
                Services.WallpaperContentRatings.ToStableId(input.EffectiveRating),
                Services.RatingLabels.Name(input.EffectiveRating),
                string.IsNullOrWhiteSpace(input.RatingEvidence) ? "有效分级" : input.RatingEvidence);
            foreach (var tag in input.WorkshopTags)
                if (!string.IsNullOrWhiteSpace(tag))
                    Add(FacetKind.WorkshopTag, TextKey.Normalize(tag), tag, "工坊标签");
            foreach (var preference in input.Preferences)
                Add(FacetKind.Preference, TextKey.Normalize(preference), preference, "已有标记");
            if (imported?.CustomTags is { } customTags)
                foreach (var tag in customTags)
                    Add(FacetKind.Custom, TextKey.Normalize(tag), tag, importedEvidence);

            if (visualStyles is { Count: > 0 }
                && Services.VisualStyleIndex.KeyOf(input.WorkshopId, input.Key) is { } visualKey
                && visualStyles.TryGetValue(visualKey, out var visual))
            {
                AddVisualStyleTags(visual, Add);
            }

            if (visualObjects is { Count: > 0 } || communityObjects is { Count: > 0 })
            {
                string? objKey = visualObjects is { Count: > 0 }
                    ? Services.VisualStyleIndex.KeyOf(input.WorkshopId, input.Key)
                    : null;
                var resolvedObj = Services.CommunityObjectPack.ResolveEffective(
                    input.WorkshopId, objKey, visualObjects, communityObjects, out bool objFromCommunity);
                if (resolvedObj is not null)
                    AddVisualObjectTags(resolvedObj, objFromCommunity, Add);
            }

            var tagArray = tagBuf.ToArray();
            _entries[input.Key] = new Entry(input.WorkshopId, input.Title, input.Alias, title, alias, tagArray, BuildTagBundle(tagArray));
        }

        FrequentKeywords = TitleKeywords.Collect(_entries.Values.Select(entry => entry.Title));
    }

    internal bool HasSameRawTitleAndAlias(string key, string? rawTitle, string? rawAlias) =>
        _entries.TryGetValue(key, out var entry)
        && ReferenceEquals(entry.RawTitle, rawTitle)
        && ReferenceEquals(entry.RawAlias, rawAlias);

    internal bool MatchesText(string key, string term, bool word) =>
        _entries.TryGetValue(key, out var entry) && MatchesSearchPreNormalized(entry, term, word);

    internal bool HasWork(string key) =>
        _entries.TryGetValue(key, out var entry) && HasKind(entry.Tags, FacetKind.Work);

    public IEnumerable<ClassificationTag> GetTags(string key) =>
        _entries.TryGetValue(key, out var entry) ? entry.Tags : [];

    internal ReadOnlySpan<ClassificationTag> SearchTags(string key) =>
        _entries.TryGetValue(key, out var entry) ? entry.Tags : [];

    internal IEnumerable<ClassificationTag> GetAutomaticTags(string key) =>
        _entries.TryGetValue(key, out var entry) ? entry.AutomaticTags : [];

    internal void UpdateRatingTag(string key, Services.ArchiveRating rating, string? evidence = null)
    {
        if (!_entries.TryGetValue(key, out var entry)) return;
        var nextTag = new ClassificationTag(
            new FacetKey(FacetKind.Rating, Services.WallpaperContentRatings.ToStableId(rating)),
            Services.RatingLabels.Name(rating),
            string.IsNullOrWhiteSpace(evidence) ? "有效分级" : evidence);

        entry.AutomaticTags = ReplaceRatingTag(entry.AutomaticTags, nextTag);
        var updatedTags = ReplaceRatingTag(entry.Tags, nextTag);
        if (!ReferenceEquals(updatedTags, entry.Tags))
            entry.ActiveTags = BuildTagBundle(updatedTags);
        _namedTags[nextTag.Key] = nextTag;

        static ClassificationTag[] ReplaceRatingTag(ClassificationTag[] tags, ClassificationTag replacement)
        {
            for (int i = 0; i < tags.Length; i++)
            {
                if (tags[i].Key.Kind == FacetKind.Rating)
                {
                    if (tags[i].Key == replacement.Key && tags[i].Name == replacement.Name && tags[i].Evidence == replacement.Evidence)
                        return tags;
                    var copy = (ClassificationTag[])tags.Clone();
                    copy[i] = replacement;
                    return copy;
                }
            }
            var expanded = new ClassificationTag[tags.Length + 1];
            Array.Copy(tags, expanded, tags.Length);
            expanded[^1] = replacement;
            return expanded;
        }
    }

    internal void RefreshRatingLabels()
    {
        static Services.ArchiveRating ParseStableId(string id) => id switch
        {
            "safe" => Services.ArchiveRating.Safe,
            "mild" => Services.ArchiveRating.Mild,
            "nsfw" => Services.ArchiveRating.Nsfw,
            "adult" => Services.ArchiveRating.Adult,
            _ => Services.ArchiveRating.Unknown
        };

        static ClassificationTag[] Relabel(ClassificationTag[] tags)
        {
            ClassificationTag[]? copy = null;
            for (int i = 0; i < tags.Length; i++)
            {
                if (tags[i].Key.Kind != FacetKind.Rating) continue;
                string nextName = Services.RatingLabels.Name(ParseStableId(tags[i].Key.Id));
                if (string.Equals(tags[i].Name, nextName, StringComparison.Ordinal)) continue;
                copy ??= (ClassificationTag[])tags.Clone();
                copy[i] = tags[i] with { Name = nextName };
            }
            return copy ?? tags;
        }

        foreach (var entry in _entries.Values)
        {
            entry.AutomaticTags = Relabel(entry.AutomaticTags);
            var updated = Relabel(entry.Tags);
            if (!ReferenceEquals(updated, entry.Tags))
                entry.ActiveTags = BuildTagBundle(updated);
        }

        foreach (var key in _namedTags.Keys.ToArray())
        {
            if (key.Kind != FacetKind.Rating) continue;
            string nextName = Services.RatingLabels.Name(ParseStableId(key.Id));
            var existing = _namedTags[key];
            if (!string.Equals(existing.Name, nextName, StringComparison.Ordinal))
                _namedTags[key] = existing with { Name = nextName };
        }
    }

    internal void UpdateVisualStyleTags(string key, Services.VisualStyleEntry? visual)
    {
        if (!_entries.TryGetValue(key, out var entry)) return;
        var replacements = new List<ClassificationTag>(6);
        if (visual is not null)
        {
            AddVisualStyleTags(visual, (kind, id, name, evidence, aliases, nameInWork) =>
            {
                var facetKey = new FacetKey(kind, id);
                var tag = new ClassificationTag(facetKey, name, evidence, aliases, nameInWork);
                replacements.Add(tag);
                _namedTags[facetKey] = tag;
            });
        }

        entry.AutomaticTags = ReplaceVisualTags(entry.AutomaticTags, replacements);
        entry.ActiveTags = BuildTagBundle(ReplaceVisualTags(entry.Tags, replacements));

        static ClassificationTag[] ReplaceVisualTags(ClassificationTag[] tags, List<ClassificationTag> visualTags)
        {
            int nonVisualCount = 0;
            for (int i = 0; i < tags.Length; i++)
                if (!Services.VisualStyleTaxonomy.IsVisualFacet(tags[i].Key.Kind)) nonVisualCount++;
            var merged = new ClassificationTag[nonVisualCount + visualTags.Count];
            int idx = 0;
            for (int i = 0; i < tags.Length; i++)
                if (!Services.VisualStyleTaxonomy.IsVisualFacet(tags[i].Key.Kind)) merged[idx++] = tags[i];
            for (int i = 0; i < visualTags.Count; i++)
                merged[idx++] = visualTags[i];
            return merged;
        }
    }

    internal void UpdateVisualObjectTags(string key, Services.VisualObjectEntry? visualObj, WallpaperTagOverrides? edits = null)
    {
        if (!_entries.TryGetValue(key, out var entry)) return;
        Services.VisualObjectEntry? effectiveObj;
        bool fromCommunity = false;
        if (visualObj is { Locked: true })
        {
            effectiveObj = visualObj;
        }
        else if (_communityObjects is { Count: > 0 }
            && _communityObjects.TryGetEntry(entry.WorkshopId, out var communityObj))
        {
            effectiveObj = communityObj;
            fromCommunity = true;
        }
        else
        {
            effectiveObj = visualObj;
        }

        var replacements = new List<ClassificationTag>(5);
        if (effectiveObj is not null)
        {
            AddVisualObjectTags(effectiveObj, fromCommunity, (kind, id, name, evidence, aliases, nameInWork) =>
            {
                var facetKey = new FacetKey(kind, id);
                var tag = new ClassificationTag(facetKey, name, evidence, aliases, nameInWork);
                replacements.Add(tag);
                _namedTags[facetKey] = tag;
            });
        }

        int nonObjCount = 0;
        var auto = entry.AutomaticTags;
        for (int i = 0; i < auto.Length; i++)
            if (auto[i].Key.Kind != FacetKind.ObjectElement) nonObjCount++;
        var mergedAuto = new ClassificationTag[nonObjCount + replacements.Count];
        int idx = 0;
        for (int i = 0; i < auto.Length; i++)
            if (auto[i].Key.Kind != FacetKind.ObjectElement) mergedAuto[idx++] = auto[i];
        for (int i = 0; i < replacements.Count; i++)
            mergedAuto[idx++] = replacements[i];

        entry.AutomaticTags = mergedAuto;
        entry.ActiveTags = BuildTagBundle(WithOverrides(mergedAuto, edits));
    }

    internal IEnumerable<ClassificationTag> EditableTags() => _entries.Values.SelectMany(entry => entry.Tags)
        .Concat(_namedTags.Values).Concat(_entries.Values.SelectMany(entry => entry.AutomaticTags))
        .Where(tag => WallpaperTagOverrides.CanEdit(tag.Key)).DistinctBy(tag => tag.Key);

    // Live matches take precedence. Fill only missing dimensions, and never attach a
    // remembered character to a different work with the same name.
    internal static void AddHistoryKeys(HashSet<FacetKey> active, IEnumerable<FacetKey> saved)
    {
        var works = active.Where(k => k.Kind == FacetKind.Work).ToHashSet();
        bool hasScenery = active.Any(k => k.Kind == FacetKind.Scenery);
        var withRoles = active.Where(k => k.Kind == FacetKind.Character)
            .Select(WallpaperTagOverrides.ParentWork).ToHashSet();
        foreach (var key in saved)
        {
            if (key.Kind == FacetKind.Work && works.Count == 0) active.Add(key);
            if (key.Kind == FacetKind.Scenery && !hasScenery) active.Add(key);
            if (WallpaperTagOverrides.ParentWork(key) is { } parent &&
                (works.Count == 0 || works.Contains(parent)) && !withRoles.Contains(parent))
            {
                active.Add(parent);
                active.Add(key);
            }
        }
    }

    private static bool ContainsKey(ClassificationTag[] tags, FacetKey key)
    {
        for (int i = 0; i < tags.Length; i++)
            if (tags[i].Key == key) return true;
        return false;
    }

    private static bool HasKind(ClassificationTag[] tags, FacetKind kind)
    {
        for (int i = 0; i < tags.Length; i++)
            if (tags[i].Key.Kind == kind) return true;
        return false;
    }

    internal void RestoreHistory(string path, FacetKey[] matches)
    {
        if (!_entries.TryGetValue(path, out var entry)) return;
        var existing = entry.AutomaticTags;
        var keys = new HashSet<FacetKey>(existing.Length);
        for (int i = 0; i < existing.Length; i++) keys.Add(existing[i].Key);
        int before = keys.Count;
        AddHistoryKeys(keys, matches);
        if (keys.Count == before) return;
        List<ClassificationTag>? added = null;
        string historyEvidence = Services.UiText.Get("历史分类");
        foreach (var k in keys)
        {
            if (!ContainsKey(existing, k) && _namedTags.TryGetValue(k, out var tag))
                (added ??= new List<ClassificationTag>(4)).Add(tag with { Evidence = historyEvidence });
        }
        if (added is not null)
        {
            var merged = new ClassificationTag[existing.Length + added.Count];
            Array.Copy(existing, merged, existing.Length);
            added.CopyTo(merged, existing.Length);
            entry.AutomaticTags = merged;
        }
        ApplyTagOverrides(path, null);
    }

    internal ClassificationTag[] ResolveHistoryTags(IEnumerable<FacetKey> keys, WallpaperTagOverrides? edits)
    {
        var tags = keys.Where(_namedTags.ContainsKey).Distinct().Select(k => _namedTags[k]).ToArray();
        return WithOverrides(tags, edits).Where(t =>
            t.Key.Kind is FacetKind.Work or FacetKind.Character or FacetKind.Scenery).ToArray();
    }

    internal void ApplyTagOverrides(string path, WallpaperTagOverrides? edits)
    {
        if (!_entries.TryGetValue(path, out var entry)) return;
        entry.ActiveTags = BuildTagBundle(WithOverrides(entry.AutomaticTags, edits));
    }

    private ClassificationTag[] WithOverrides(
        ClassificationTag[] tags, WallpaperTagOverrides? edits)
    {
        if (edits is null) return tags;
        var map = new Dictionary<FacetKey, ClassificationTag>(tags.Length + edits.Added.Length);
        for (int i = 0; i < tags.Length; i++) map[tags[i].Key] = tags[i];
        foreach (var key in edits.Removed) map.Remove(key);
        foreach (var tag in edits.Added)
            map[tag.Key] = _namedTags.GetValueOrDefault(tag.Key, tag) with { Evidence = "手动添加" };
        foreach (var key in map.Keys.Where(key => WallpaperTagOverrides.ParentWork(key) is { } work
            && !map.ContainsKey(work)).ToArray())
            map.Remove(key);
        return map.Values.ToArray();
    }

    private static bool MatchesSearchPreNormalized(Entry entry, string normalizedSearch, bool word = false)
    {
        if (normalizedSearch.Length == 0) return true;
        if (entry.Title.Length > 0 && TextKey.ContainsPreNormalized(entry.Title, normalizedSearch, word)) return true;
        if (entry.Alias.Length > 0 && TextKey.ContainsPreNormalized(entry.Alias, normalizedSearch, word)) return true;
        var bundle = entry.ActiveTags;
        var tags = bundle.Tags;
        var meta = bundle.Meta;
        for (int i = 0; i < tags.Length; i++)
        {
            var tag = tags[i];
            var tagMeta = meta[i];
            if (tagMeta.NormalizedName.Length > 0 && TextKey.ContainsPreNormalized(tagMeta.NormalizedName, normalizedSearch, word))
                return true;
            if (!word && tagMeta.HasCompactPunct && TextKey.ContainsNormalized(tag.Name, normalizedSearch, word: false))
                return true;
            if (tag.SearchAliases is { Count: > 0 } aliases)
            {
                for (int j = 0; j < aliases.Count; j++)
                    if (aliases[j].Length > 0 && TextKey.ContainsPreNormalized(aliases[j], normalizedSearch, word))
                        return true;
            }
            if (tag.Key.Kind is FacetKind.Author or FacetKind.Type && tag.Key.Id.Length > 0
                && TextKey.ContainsPreNormalized(tag.Key.Id, normalizedSearch, word))
                return true;
        }
        return false;
    }

    private static bool MatchesSearch(Entry entry, string normalizedSearch, bool word = false)
    {
        if (normalizedSearch.Length == 0) return true;
        if (entry.Title.Length > 0 && TextKey.ContainsNormalized(entry.Title, normalizedSearch, word)) return true;
        if (entry.Alias.Length > 0 && TextKey.ContainsNormalized(entry.Alias, normalizedSearch, word)) return true;
        var tags = entry.Tags;
        for (int i = 0; i < tags.Length; i++)
        {
            var tag = tags[i];
            if (tag.Name.Length > 0 && TextKey.ContainsNormalized(tag.Name, normalizedSearch, word))
                return true;
            if (tag.SearchAliases is { Count: > 0 } aliases)
            {
                for (int j = 0; j < aliases.Count; j++)
                    if (aliases[j].Length > 0 && TextKey.ContainsNormalized(aliases[j], normalizedSearch, word))
                        return true;
            }
            if (tag.Key.Kind is FacetKind.Author or FacetKind.Type && tag.Key.Id.Length > 0
                && TextKey.ContainsNormalized(tag.Key.Id, normalizedSearch, word))
                return true;
        }
        return false;
    }

    public bool Matches(string key, IReadOnlyList<FacetKey> selected, string normalizedSearch = "")
    {
        if (!_entries.TryGetValue(key, out var entry)) return selected.Count == 0;
        for (int i = 0; i < selected.Count; i++)
            if (!Matches(entry, selected[i])) return false;
        return MatchesSearch(entry, normalizedSearch);
    }

    private static readonly FacetKey WeMatureRatingFacet = new(FacetKind.Rating, "adult");
    private static readonly FacetKey NsfwRatingFacet = new(FacetKind.Rating, "nsfw");

    private static FacetKey ResolveDisplayFacetKey(FacetKey key) =>
        Services.RatingLabels.IsWeNative && key == NsfwRatingFacet ? WeMatureRatingFacet : key;

    internal bool MatchesAnyOption(string key, FacetKind kind, IReadOnlySet<FacetKey> options)
    {
        if (!_entries.TryGetValue(key, out var entry)) return false;
        if (kind == FacetKind.TitleKeyword) return options.Any(option => Matches(entry, option));
        var tags = entry.Tags;
        for (int i = 0; i < tags.Length; i++)
            if (options.Contains(ResolveDisplayFacetKey(tags[i].Key))) return true;
        return kind == FacetKind.Work && options.Contains(UnconfirmedWork) && Matches(entry, UnconfirmedWork);
    }

    internal bool IsMissingCharacter(string key, FacetKey? work)
    {
        if (!_entries.TryGetValue(key, out var entry)) return false;
        var tags = entry.Tags;
        if (work is { } selected)
        {
            if (!ContainsKey(tags, selected)) return false;
            for (int i = 0; i < tags.Length; i++)
                if (WallpaperTagOverrides.ParentWork(tags[i].Key) == selected) return false;
            return true;
        }
        return HasKind(tags, FacetKind.Work) && !HasKind(tags, FacetKind.Character);
    }

    public IReadOnlyList<FacetOption> Options(
        FacetKind kind, IEnumerable<string> candidateKeys, IReadOnlyList<FacetKey> selected, string query = "", int limit = 40,
        Func<FacetKey, string, int>? coverPriority = null, Func<string, uint>? subscriptionTimeFor = null,
        Func<string, long>? diskSizeFor = null, Func<string, WallpaperSortMetrics>? metricsFor = null)
    {
        string normalizedQuery = TextKey.Normalize(query);
        var choices = new Dictionary<FacetKey,
            (string Name, int Count, string CoverWallpaperKey, int CoverPriority,
             uint LatestSubscriptionTime, long TotalBytes, int KnownSizeCount,
             uint LatestCreationTime, uint LatestUpdateTime,
             ulong MaxSubscribers, ulong MaxFavorites, double BestScore, int ApprovedCount)>();
        var selectedSet = selected.Select(ResolveDisplayFacetKey).ToHashSet();
        var work = kind == FacetKind.Character ? selected.LastOrDefault(filter => filter.Kind == FacetKind.Work) : default;
        string? workPrefix = string.IsNullOrEmpty(work.Id) ? null : work.Id + "/";
        foreach (var key in candidateKeys.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!_entries.TryGetValue(key, out var entry)) continue;
            var metrics = metricsFor is not null
                ? metricsFor(key)
                : new WallpaperSortMetrics(
                    subscriptionTimeFor?.Invoke(key) ?? 0,
                    diskSizeFor?.Invoke(key) ?? 0,
                    0, 0, 0, 0, 0, false);
            if (kind == FacetKind.TitleKeyword)
            {
                // Show the literal query when typed so a keyword can be used even if it occurs only once.
                var keywords = normalizedQuery.Length == 0 ? FrequentKeywords : new[] { normalizedQuery };
                foreach (var term in keywords)
                    if (Matches(entry, new FacetKey(kind, term))) Count(new FacetKey(kind, term), term, key, metrics);
                continue;
            }
            var entryTags = entry.Tags;
            for (int ti = 0; ti < entryTags.Length; ti++)
            {
                var tag = entryTags[ti];
                if (tag.Key.Kind != kind) continue;
                if (workPrefix is not null && !tag.Key.Id.StartsWith(workPrefix, StringComparison.Ordinal)) continue;
                if (normalizedQuery.Length > 0 &&
                    !TextKey.Normalize(tag.Name).Contains(normalizedQuery, StringComparison.Ordinal) &&
                    !tag.Key.Id.Contains(normalizedQuery, StringComparison.Ordinal) &&
                    tag.SearchAliases?.Any(term => term.Contains(normalizedQuery, StringComparison.Ordinal)) != true)
                    continue;
                var displayKey = ResolveDisplayFacetKey(tag.Key);
                Count(displayKey, workPrefix is not null ? tag.NameInWork ?? tag.Name : tag.Name, key, metrics);
            }
            // A missing work is filterable without assigning it a guessed name.
            if (kind == FacetKind.Work && "作品待确认".Contains(normalizedQuery, StringComparison.Ordinal)
                && !HasKind(entryTags, kind))
                Count(UnconfirmedWork, "作品待确认", key, metrics);
        }

        var ranked = choices.OrderByDescending(pair =>
                normalizedQuery.Length > 0 && TextKey.Normalize(pair.Value.Name).Contains(normalizedQuery, StringComparison.Ordinal))
            .ThenByDescending(pair => pair.Value.Count).ThenBy(pair => pair.Value.Name, StringComparer.CurrentCulture);
        var duplicateAuthors = kind == FacetKind.Author
            ? choices.Values.GroupBy(value => value.Name, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        return ranked.Take(limit).Select(pair => new FacetOption(pair.Key,
            duplicateAuthors?.Contains(pair.Value.Name) == true && pair.Key.Id.Length >= 5
                ? $"{pair.Value.Name} · {pair.Key.Id[^5..]}" : pair.Value.Name,
            pair.Value.Count, pair.Value.CoverWallpaperKey)
            {
                LatestSubscriptionTime = pair.Value.LatestSubscriptionTime,
                TotalBytes = pair.Value.TotalBytes,
                KnownSizeCount = pair.Value.KnownSizeCount,
                LatestCreationTime = pair.Value.LatestCreationTime,
                LatestUpdateTime = pair.Value.LatestUpdateTime,
                MaxSubscribers = pair.Value.MaxSubscribers,
                MaxFavorites = pair.Value.MaxFavorites,
                BestScore = pair.Value.BestScore,
                ApprovedCount = pair.Value.ApprovedCount
            }).ToArray();

        void Count(FacetKey key, string name, string wallpaperKey, WallpaperSortMetrics m)
        {
            if (selectedSet.Contains(key)) return;
            int priority = coverPriority?.Invoke(key, wallpaperKey) ?? 0;
            if (!choices.TryGetValue(key, out var previous))
                choices[key] = (name, 1, wallpaperKey, priority,
                    m.SubscriptionTime, m.DiskBytes, m.DiskBytes > 0 ? 1 : 0, m.CreationTime, m.UpdateTime,
                    m.Subscribers, m.Favorites, m.Score, m.IsApproved ? 1 : 0);
            else
            {
                previous.Count++;
                previous.LatestSubscriptionTime = Math.Max(previous.LatestSubscriptionTime, m.SubscriptionTime);
                previous.TotalBytes += m.DiskBytes;
                if (m.DiskBytes > 0) previous.KnownSizeCount++;
                previous.LatestCreationTime = Math.Max(previous.LatestCreationTime, m.CreationTime);
                previous.LatestUpdateTime = Math.Max(previous.LatestUpdateTime, m.UpdateTime);
                previous.MaxSubscribers = Math.Max(previous.MaxSubscribers, m.Subscribers);
                previous.MaxFavorites = Math.Max(previous.MaxFavorites, m.Favorites);
                previous.BestScore = Math.Max(previous.BestScore, m.Score);
                if (m.IsApproved) previous.ApprovedCount++;
                if (priority < previous.CoverPriority)
                {
                    previous.CoverWallpaperKey = wallpaperKey;
                    previous.CoverPriority = priority;
                }
                choices[key] = previous;
            }
        }
    }

    private static bool Matches(Entry entry, FacetKey filter)
    {
        if (filter.Kind == FacetKind.TitleKeyword)
            return TextKey.ContainsTerm(entry.Title, filter.Id) || TextKey.ContainsTerm(entry.Alias, filter.Id);
        if (filter == UnconfirmedWork)
            return !HasKind(entry.Tags, FacetKind.Work);
        if (Services.RatingLabels.IsWeNative && filter == WeMatureRatingFacet)
            return ContainsKey(entry.Tags, WeMatureRatingFacet) || ContainsKey(entry.Tags, NsfwRatingFacet);
        return ContainsKey(entry.Tags, filter);
    }

    private static void AddVisualStyleTags(
        Services.VisualStyleEntry visual,
        Action<FacetKind, string, string, string, string[]?, string?> add)
    {
        const string pixelEvidence = "像素视觉分析";
        const string semanticEvidence = "离线画风分析";

        if (visual.ColorTones.Length == 0)
        {
            if (Services.VisualStyleTaxonomy.TryGet(FacetKind.ColorTone, Services.VisualStyleTaxonomy.UnclassifiedId, out var fallbackTone))
                add(FacetKind.ColorTone, fallbackTone.Id, Services.UiText.Get(fallbackTone.Name), pixelEvidence, fallbackTone.SearchAliases, null);
        }
        else
        {
            foreach (string id in visual.ColorTones)
                if (Services.VisualStyleTaxonomy.TryGet(FacetKind.ColorTone, id, out var def))
                    add(FacetKind.ColorTone, def.Id, Services.UiText.Get(def.Name), pixelEvidence, def.SearchAliases, null);
        }

        if (Services.VisualStyleTaxonomy.TryGet(FacetKind.Brightness, visual.Brightness, out var brightDef))
            add(FacetKind.Brightness, brightDef.Id, Services.UiText.Get(brightDef.Name), pixelEvidence, brightDef.SearchAliases, null);

        if (Services.VisualStyleTaxonomy.TryGet(FacetKind.Complexity, visual.Complexity, out var compDef))
            add(FacetKind.Complexity, compDef.Id, Services.UiText.Get(compDef.Name), pixelEvidence, compDef.SearchAliases, null);

        if (visual.StyleScales.Length == 0)
        {
            if (Services.VisualStyleTaxonomy.TryGet(FacetKind.StyleScale, Services.VisualStyleTaxonomy.UnclassifiedId, out var fallbackStyle))
                add(FacetKind.StyleScale, fallbackStyle.Id, Services.UiText.Get(fallbackStyle.Name), semanticEvidence, fallbackStyle.SearchAliases, null);
        }
        else
        {
            foreach (string id in visual.StyleScales)
                if (Services.VisualStyleTaxonomy.TryGet(FacetKind.StyleScale, id, out var def))
                    add(FacetKind.StyleScale, def.Id, Services.UiText.Get(def.Name), semanticEvidence, def.SearchAliases, null);
        }
    }

    private static void AddVisualObjectTags(
        Services.VisualObjectEntry visualObj,
        bool fromCommunity,
        Action<FacetKind, string, string, string, string[]?, string?> add)
    {
        string objectEvidence = fromCommunity ? Services.UiText.Get("社区分类库") : "本地视觉物体识别";
        for (int i = 0; i < visualObj.ObjectIds.Length; i++)
        {
            if (Services.ObjectElementTaxonomy.TryGet(visualObj.ObjectIds[i], out var def))
                add(FacetKind.ObjectElement, def.Id, Services.UiText.Get(def.Name), objectEvidence, def.SearchAliases, null);
        }
    }

    private static string TypeName(string type) => type switch
    {
        "scene" => "场景",
        "video" => "视频",
        "web" => "网页",
        "application" => "应用",
        "preset" => "预设",
        "image" => "图片",
        "" => "类型未知",
        _ => type
    };
}
