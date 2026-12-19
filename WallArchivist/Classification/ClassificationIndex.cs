namespace WallArchivist.Classification;

public enum FacetKind
{
    Work, Character, Author, Type, Scenery, WorkshopTag, Preference, TitleKeyword, Custom,
    ColorTone, Brightness, Complexity, Mood, StyleScale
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
    internal uint LatestCreationTime { get; init; }
    internal uint LatestUpdateTime { get; init; }
    internal ulong MaxSubscribers { get; init; }
    internal ulong MaxFavorites { get; init; }
    internal double BestScore { get; init; }
    internal int ApprovedCount { get; init; }
    public string CountLabel => Services.UiText.Format($"{Count:N0} 张壁纸");
    public override string ToString() => $"{Name}（{Count}）";
}

public sealed record ClassificationInput(
    string Key, string? WorkshopId, string Title, string? Alias, string? Type,
    IReadOnlyList<string> WorkshopTags, IReadOnlyList<string> Preferences, string? AuthorId, string? AuthorName);

public sealed class ClassificationIndex
{
    private sealed record Entry(string Title, string Alias, Dictionary<FacetKey, ClassificationTag> AutomaticTags,
        Dictionary<FacetKey, ClassificationTag> Tags, string[] SearchTerms);
    private sealed record Matcher(string[] Terms, bool WholeWords)
    {
        public string? Match(string title, string alias, IReadOnlySet<string>? allowed = null) =>
            Terms.FirstOrDefault(term => (allowed is null || allowed.Contains(term)) &&
                (TextKey.ContainsTerm(title, term, WholeWords) || TextKey.ContainsTerm(alias, term, WholeWords)));
        public static Matcher Create(string name, string[]? aliases, bool wholeWords = false) => new(
            (aliases ?? []).Append(name).Select(TextKey.Normalize).Distinct(StringComparer.Ordinal)
            .OrderByDescending(term => term.Length).ToArray(), wholeWords);
    }

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<FacetKey, ClassificationTag> _namedTags = [];
    private static readonly FacetKey UnconfirmedWork = new(FacetKind.Work, "");
    public IReadOnlyList<string> FrequentKeywords { get; }

    public ClassificationIndex(IEnumerable<ClassificationInput> inputs, ClassificationRules rules)
        : this(inputs, rules, visualStyles: null) { }

    internal ClassificationIndex(
        IEnumerable<ClassificationInput> inputs,
        ClassificationRules rules,
        IReadOnlyDictionary<string, Services.VisualStyleEntry>? visualStyles)
    {
        var works = (rules.Works ?? []).Select(work => (
            Rule: work, Match: Matcher.Create(work.Name, work.Aliases),
            Characters: (work.Characters ?? []).Select(character => (
                Rule: character, Match: Matcher.Create(character.Name, character.Aliases,
                    character.MatchWholeWords))).ToArray())).ToArray();
        var unambiguousRoleTerms = works.SelectMany(work => work.Characters.Where(character => character.Rule.MatchTitle != false)
                .SelectMany(character => character.Match.Terms)
                .Distinct(StringComparer.Ordinal))
            .GroupBy(term => term, StringComparer.Ordinal)
            .Where(owners => owners.Count() == 1).Select(owners => owners.Key).ToHashSet(StringComparer.Ordinal);
        var scenery = (rules.Scenery ?? []).Select(rule => (Rule: rule, Match: Matcher.Create(rule.Name, rule.Aliases))).ToArray();
        var items = rules.Items ?? new Dictionary<string, ItemLabels>();

        foreach (var work in works)
        {
            var key = new FacetKey(FacetKind.Work, work.Rule.Id);
            _namedTags.TryAdd(key, new(key, work.Rule.Name, "", work.Match.Terms));
            foreach (var character in work.Characters)
            {
                var characterKey = new FacetKey(FacetKind.Character, $"{work.Rule.Id}/{character.Rule.Id}");
                _namedTags.TryAdd(characterKey, new(characterKey, $"{work.Rule.Name} › {character.Rule.Name}",
                    "", character.Match.Terms, character.Rule.Name));
            }
        }
        foreach (var scene in scenery)
        {
            var key = new FacetKey(FacetKind.Scenery, scene.Rule.Id);
            _namedTags.TryAdd(key, new(key, scene.Rule.Name, "", scene.Match.Terms));
        }

        foreach (var input in inputs)
        {
            var title = TextKey.Normalize(input.Title);
            var alias = TextKey.Normalize(input.Alias);
            var tags = new Dictionary<FacetKey, ClassificationTag>();
            var imported = input.WorkshopId is { } id ? items.GetValueOrDefault(id) : null;
            bool matchTitle = imported?.ReplaceTitleWorksAndCharacters != true;
            string importedEvidence = imported?.Vision is { } vision
                ? string.IsNullOrWhiteSpace(vision.Clue) ? vision.Source : $"{vision.Source} · {vision.Clue}"
                : "导入指定";

            void Add(FacetKind kind, string key, string label, string evidence, string[]? synonyms = null,
                string? nameInWork = null)
            {
                var facet = new FacetKey(kind, key);
                tags.TryAdd(facet, new ClassificationTag(facet, label, evidence, synonyms, nameInWork));
            }

            foreach (var work in works)
            {
                var explicitWork = imported?.WorkIds?.Contains(work.Rule.Id, StringComparer.Ordinal) == true;
                var workHit = matchTitle ? work.Match.Match(title, alias) : null;
                var characterHits = work.Characters
                    .Select(character => (character.Rule, character.Match,
                        Hit: matchTitle && character.Rule.MatchTitle != false ? character.Match.Match(title, alias) : null,
                        Imported: imported?.Characters?.FirstOrDefault(item => item.WorkId == work.Rule.Id
                            && item.CharacterId == character.Rule.Id)))
                    .Where(character => character.Imported is not null || character.Hit is not null).ToArray();
                var titleRole = characterHits.FirstOrDefault(character => !character.Rule.RequiresWork &&
                    character.Hit is not null && (unambiguousRoleTerms.Contains(character.Hit) ||
                        character.Match.Match(title, alias, unambiguousRoleTerms) is not null));
                var importedRole = characterHits.FirstOrDefault(character => character.Imported is not null);
                if (!explicitWork && workHit is null && titleRole.Rule is null && importedRole.Rule is null) continue;

                string workEvidence = workHit is not null ? $"名称匹配：{workHit}"
                    : explicitWork ? imported?.WorkEvidence?.GetValueOrDefault(work.Rule.Id) ?? importedEvidence
                    : titleRole.Rule is not null ? $"由角色匹配：{titleRole.Rule.Name}"
                    : $"由角色匹配：{importedRole.Rule!.Name} · {importedRole.Imported?.Evidence ?? importedEvidence}";
                Add(FacetKind.Work, work.Rule.Id, work.Rule.Name, workEvidence, work.Match.Terms);
                foreach (var character in characterHits)
                    Add(FacetKind.Character, $"{work.Rule.Id}/{character.Rule.Id}",
                        $"{work.Rule.Name} › {character.Rule.Name}",
                        character.Hit is not null ? $"名称匹配：{character.Hit}"
                            : character.Imported?.Evidence ?? importedEvidence, character.Match.Terms, character.Rule.Name);
            }

            foreach (var rule in scenery)
            {
                var explicitScene = imported?.SceneryIds?.Contains(rule.Rule.Id, StringComparer.Ordinal) == true;
                var hit = rule.Match.Match(title, alias);
                if (explicitScene || hit is not null)
                    Add(FacetKind.Scenery, rule.Rule.Id, rule.Rule.Name,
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
            foreach (var tag in input.WorkshopTags.Where(tag => !string.IsNullOrWhiteSpace(tag)))
                Add(FacetKind.WorkshopTag, TextKey.Normalize(tag), tag, "工坊标签");
            foreach (var preference in input.Preferences)
                Add(FacetKind.Preference, TextKey.Normalize(preference), preference, "已有标记");
            foreach (var tag in imported?.CustomTags ?? [])
                Add(FacetKind.Custom, TextKey.Normalize(tag), tag, importedEvidence);

            if (visualStyles is { Count: > 0 }
                && Services.VisualStyleIndex.KeyOf(input.WorkshopId, input.Key) is { } visualKey
                && visualStyles.TryGetValue(visualKey, out var visual))
            {
                AddVisualStyleTags(visual, Add);
            }

            _entries[input.Key] = new Entry(title, alias, tags, tags, SearchTerms(title, alias, tags.Values));
        }

        FrequentKeywords = TitleKeywords.Collect(_entries.Values.Select(entry => entry.Title));
    }

    public IEnumerable<ClassificationTag> GetTags(string key) =>
        _entries.TryGetValue(key, out var entry) ? entry.Tags.Values : [];

    internal IEnumerable<ClassificationTag> GetAutomaticTags(string key) =>
        _entries.TryGetValue(key, out var entry) ? entry.AutomaticTags.Values : [];

    internal IEnumerable<ClassificationTag> EditableTags() => _entries.Values.SelectMany(entry => entry.Tags.Values)
        .Concat(_namedTags.Values).Concat(_entries.Values.SelectMany(entry => entry.AutomaticTags.Values))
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

    internal void RestoreHistory(string path, FacetKey[] matches)
    {
        if (!_entries.TryGetValue(path, out var entry)) return;
        var tags = entry.AutomaticTags;
        var keys = tags.Keys.ToHashSet();
        AddHistoryKeys(keys, matches);
        if (keys.Count == tags.Count) return;
        foreach (var k in keys)
            if (!tags.ContainsKey(k) && _namedTags.TryGetValue(k, out var tag))
                tags[k] = tag with { Evidence = Services.UiText.Get("历史分类") };
        ApplyTagOverrides(path, null);
    }

    internal ClassificationTag[] ResolveHistoryTags(IEnumerable<FacetKey> keys, WallpaperTagOverrides? edits)
    {
        var tags = keys.Where(_namedTags.ContainsKey).ToDictionary(k => k, k => _namedTags[k]);
        return WithOverrides(tags, edits).Values.Where(t =>
            t.Key.Kind is FacetKind.Work or FacetKind.Character or FacetKind.Scenery).ToArray();
    }

    internal void ApplyTagOverrides(string path, WallpaperTagOverrides? edits)
    {
        if (!_entries.TryGetValue(path, out var entry)) return;
        var tags = WithOverrides(entry.AutomaticTags, edits);
        _entries[path] = entry with { Tags = tags, SearchTerms = SearchTerms(entry.Title, entry.Alias, tags.Values) };
    }

    private Dictionary<FacetKey, ClassificationTag> WithOverrides(
        Dictionary<FacetKey, ClassificationTag> tags, WallpaperTagOverrides? edits)
    {
        if (edits is not null)
        {
            tags = new Dictionary<FacetKey, ClassificationTag>(tags);
            foreach (var key in edits.Removed) tags.Remove(key);
            foreach (var tag in edits.Added)
                tags[tag.Key] = _namedTags.GetValueOrDefault(tag.Key, tag) with { Evidence = "手动添加" };
            foreach (var key in tags.Keys.Where(key => WallpaperTagOverrides.ParentWork(key) is { } work
                && !tags.ContainsKey(work)).ToArray())
                tags.Remove(key);
        }
        return tags;
    }

    private static string[] SearchTerms(string title, string alias, IEnumerable<ClassificationTag> tags)
    {
        var terms = new HashSet<string>(StringComparer.Ordinal) { title, alias };
        foreach (var tag in tags)
        {
            terms.Add(TextKey.Normalize(tag.Name));
            if (tag.SearchAliases is not null) terms.UnionWith(tag.SearchAliases);
            if (tag.Key.Kind is FacetKind.Author or FacetKind.Type) terms.Add(TextKey.Normalize(tag.Key.Id));
        }
        terms.Remove("");
        return terms.ToArray();
    }

    public bool Matches(string key, IReadOnlyList<FacetKey> selected, string normalizedSearch = "")
    {
        if (!_entries.TryGetValue(key, out var entry)) return selected.Count == 0;
        return selected.All(filter => Matches(entry, filter))
            && (normalizedSearch.Length == 0 || entry.SearchTerms.Any(term =>
                term.Contains(normalizedSearch, StringComparison.Ordinal)));
    }

    internal bool MatchesAnyOption(string key, FacetKind kind, IReadOnlySet<FacetKey> options)
    {
        if (!_entries.TryGetValue(key, out var entry)) return false;
        if (kind == FacetKind.TitleKeyword) return options.Any(option => Matches(entry, option));
        return entry.Tags.Keys.Any(options.Contains)
            || kind == FacetKind.Work && options.Contains(UnconfirmedWork) && Matches(entry, UnconfirmedWork);
    }

    internal bool IsMissingCharacter(string key, FacetKey? work)
    {
        if (!_entries.TryGetValue(key, out var entry)) return false;
        if (work is { } selected)
            return entry.Tags.ContainsKey(selected)
                && !entry.Tags.Keys.Any(tag => WallpaperTagOverrides.ParentWork(tag) == selected);
        return entry.Tags.Keys.Any(tag => tag.Kind == FacetKind.Work)
            && entry.Tags.Keys.All(tag => tag.Kind != FacetKind.Character);
    }

    public IReadOnlyList<FacetOption> Options(
        FacetKind kind, IEnumerable<string> candidateKeys, IReadOnlyList<FacetKey> selected, string query = "", int limit = 40,
        Func<FacetKey, string, int>? coverPriority = null, Func<string, uint>? subscriptionTimeFor = null,
        Func<string, long>? diskSizeFor = null, Func<string, WallpaperSortMetrics>? metricsFor = null)
    {
        string normalizedQuery = TextKey.Normalize(query);
        var choices = new Dictionary<FacetKey,
            (string Name, int Count, string CoverWallpaperKey, int CoverPriority,
             uint LatestSubscriptionTime, long TotalBytes,
             uint LatestCreationTime, uint LatestUpdateTime,
             ulong MaxSubscribers, ulong MaxFavorites, double BestScore, int ApprovedCount)>();
        var selectedSet = selected.ToHashSet();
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
            foreach (var tag in entry.Tags.Values)
            {
                if (tag.Key.Kind != kind) continue;
                if (workPrefix is not null && !tag.Key.Id.StartsWith(workPrefix, StringComparison.Ordinal)) continue;
                if (normalizedQuery.Length > 0 &&
                    !TextKey.Normalize(tag.Name).Contains(normalizedQuery, StringComparison.Ordinal) &&
                    !tag.Key.Id.Contains(normalizedQuery, StringComparison.Ordinal) &&
                    tag.SearchAliases?.Any(term => term.Contains(normalizedQuery, StringComparison.Ordinal)) != true)
                    continue;
                Count(tag.Key, workPrefix is not null ? tag.NameInWork ?? tag.Name : tag.Name, key, metrics);
            }
            // A missing work is filterable without assigning it a guessed name.
            if (kind == FacetKind.Work && "作品待确认".Contains(normalizedQuery, StringComparison.Ordinal)
                && entry.Tags.Keys.All(tag => tag.Kind != kind))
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
                    m.SubscriptionTime, m.DiskBytes, m.CreationTime, m.UpdateTime,
                    m.Subscribers, m.Favorites, m.Score, m.IsApproved ? 1 : 0);
            else
            {
                previous.Count++;
                previous.LatestSubscriptionTime = Math.Max(previous.LatestSubscriptionTime, m.SubscriptionTime);
                previous.TotalBytes += m.DiskBytes;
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
            return entry.Tags.Keys.All(tag => tag.Kind != FacetKind.Work);
        return entry.Tags.ContainsKey(filter);
    }

    private static void AddVisualStyleTags(
        Services.VisualStyleEntry visual,
        Action<FacetKind, string, string, string, string[]?, string?> add)
    {
        const string pixelEvidence = "像素视觉分析";
        const string semanticEvidence = "离线视觉氛围";

        foreach (string id in visual.ColorTones)
            if (Services.VisualStyleTaxonomy.TryGet(FacetKind.ColorTone, id, out var def))
                add(FacetKind.ColorTone, def.Id, Services.UiText.Get(def.Name), pixelEvidence, def.SearchAliases, null);

        if (Services.VisualStyleTaxonomy.TryGet(FacetKind.Brightness, visual.Brightness, out var brightDef))
            add(FacetKind.Brightness, brightDef.Id, Services.UiText.Get(brightDef.Name), pixelEvidence, brightDef.SearchAliases, null);

        if (Services.VisualStyleTaxonomy.TryGet(FacetKind.Complexity, visual.Complexity, out var compDef))
            add(FacetKind.Complexity, compDef.Id, Services.UiText.Get(compDef.Name), pixelEvidence, compDef.SearchAliases, null);

        foreach (string id in visual.Moods)
            if (Services.VisualStyleTaxonomy.TryGet(FacetKind.Mood, id, out var def))
                add(FacetKind.Mood, def.Id, Services.UiText.Get(def.Name), semanticEvidence, def.SearchAliases, null);

        foreach (string id in visual.StyleScales)
            if (Services.VisualStyleTaxonomy.TryGet(FacetKind.StyleScale, id, out var def))
                add(FacetKind.StyleScale, def.Id, Services.UiText.Get(def.Name), semanticEvidence, def.SearchAliases, null);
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
