using System;
using System.Collections.Generic;

namespace WallArchivist.Services;

/// <summary>
/// Pure-.NET budget-capped query planner for multi-author Steam Workshop searches (§3.4).
/// Enforces hard caps: &lt;=5 authors, ServerText budget &lt;=6 sub-queries (DOP 2),
/// LibraryScan budget &lt;=8 requests per action (DOP 1 on native Steam), and coerces trend sorts.
/// </summary>
internal static class WorkshopCreatorQueryPlanner
{
    public const int MaxAuthors = WorkshopCreatorInputParser.MaxCreatorScope;
    public const int ServerTextRequestBudget = 6;
    public const int ServerTextMaxDop = 2;
    public const int LibraryScanRequestBudget = 8;
    public const int LibraryScanTargetMatches = 12;
    public const int LibraryScanMaxAutoPagesPerAuthor = 4;
    public const int MaxWorkScopeCharacters = 12;

    public static bool IsTrendSort(WorkshopBrowseSort sort) => sort is
        WorkshopBrowseSort.TrendingDay
        or WorkshopBrowseSort.TrendingWeek
        or WorkshopBrowseSort.TrendingMonth
        or WorkshopBrowseSort.TrendingYear;

    public static WorkshopBrowseSort CoerceSortForCreatorScope(WorkshopBrowseSort sort, out bool coerced)
    {
        if (IsTrendSort(sort))
        {
            coerced = true;
            return WorkshopBrowseSort.MostRecent;
        }
        coerced = false;
        return sort;
    }

    /// <summary>
    /// Builds the work-scope client OR term set: work aliases union top-12 character names and aliases.
    /// </summary>
    public static string[] BuildWorkScopeTerms(WorkshopAliasResolution? resolution, string? fallbackKeyword = null)
    {
        var terms = new List<string>(40);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? raw)
        {
            string s = (raw ?? "").Trim();
            if (s.Length > 0 && seen.Add(s))
                terms.Add(s);
        }

        if (resolution is not null)
        {
            Add(resolution.RawQuery);
            if (resolution.MatchedWork is { } work)
            {
                Add(work.DisplayName);
                for (int i = 0; i < work.Aliases.Length; i++) Add(work.Aliases[i]);
            }
            for (int i = 0; i < resolution.Aliases.Count; i++)
                Add(resolution.Aliases[i].DisplayText);

            int charLimit = Math.Min(resolution.RelatedCharacters.Count, MaxWorkScopeCharacters);
            for (int i = 0; i < charLimit; i++)
            {
                var ch = resolution.RelatedCharacters[i];
                Add(ch.DisplayName);
                for (int j = 0; j < ch.Aliases.Length; j++) Add(ch.Aliases[j]);
            }
        }
        else
        {
            Add(fallbackKeyword);
        }

        return terms.ToArray();
    }

    public static WorkshopCreatorFetchPlan BuildPlan(
        IReadOnlyList<WorkshopCreatorRef> authors,
        WorkshopSearchQuery baseQuery,
        IReadOnlyList<string>? multiAliasTerms,
        bool useMultiAlias,
        bool workScope,
        IReadOnlyList<string>? workScopeTerms,
        bool nativeOnly,
        IReadOnlyDictionary<ulong, uint>? knownAuthorMaxPages = null)
    {
        ArgumentNullException.ThrowIfNull(authors);
        ArgumentNullException.ThrowIfNull(baseQuery);

        var cappedAuthors = new List<WorkshopCreatorRef>(Math.Min(authors.Count, MaxAuthors));
        var seenAuthors = new HashSet<ulong>();
        for (int i = 0; i < authors.Count && cappedAuthors.Count < MaxAuthors; i++)
        {
            var a = authors[i];
            if (a.SteamId64 != 0 && seenAuthors.Add(a.SteamId64))
                cappedAuthors.Add(a);
        }

        var effectiveSort = CoerceSortForCreatorScope(baseQuery.Sort, out bool trendCoerced);
        uint targetPage = baseQuery.NormalizedPage;
        string trimmedKeyword = (baseQuery.SearchText ?? "").Trim();

        // Build candidate search terms T
        var candidateTerms = new List<string>(4);
        var seenTerms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!workScope)
        {
            if (useMultiAlias && multiAliasTerms is { Count: > 0 })
            {
                for (int i = 0; i < multiAliasTerms.Count; i++)
                {
                    string t = (multiAliasTerms[i] ?? "").Trim();
                    if (t.Length > 0 && seenTerms.Add(t))
                        candidateTerms.Add(t);
                }
            }
            if (candidateTerms.Count == 0 && trimmedKeyword.Length > 0)
                candidateTerms.Add(trimmedKeyword);
        }

        // Strategy decision (§3.4)
        if (nativeOnly || workScope)
        {
            var clientTerms = workScope
                ? NormalizeDistinct(workScopeTerms, trimmedKeyword)
                : (candidateTerms.Count > 0 ? candidateTerms.ToArray() : []);

            int dop = nativeOnly ? 1 : ServerTextMaxDop;
            return new WorkshopCreatorFetchPlan(
                Strategy: WorkshopCreatorFetchStrategy.LibraryScan,
                EffectiveSort: nativeOnly ? WorkshopBrowseSort.MostRecent : effectiveSort,
                TrendSortCoerced: trendCoerced,
                MaxDegreeOfParallelism: dop,
                RequestBudget: LibraryScanRequestBudget,
                Authors: cappedAuthors,
                EffectiveServerTerms: [],
                DroppedAliasTerms: [],
                ClientMatchTerms: clientTerms,
                SubQueries: [],
                IsNativeOnly: nativeOnly,
                IsWorkScope: workScope);
        }

        // ServerText strategy: cap A * max(1, |T|) <= 6
        int authorCount = Math.Max(1, cappedAuthors.Count);
        var effectiveTerms = new List<string>(candidateTerms.Count);
        var droppedTerms = new List<string>();

        if (candidateTerms.Count == 0)
        {
            // No search text: 1 unfiltered query per author
            effectiveTerms.Add("");
        }
        else
        {
            int maxTermsPerAuthor = Math.Max(1, ServerTextRequestBudget / authorCount);
            if (candidateTerms.Count <= maxTermsPerAuthor)
            {
                effectiveTerms.AddRange(candidateTerms);
            }
            else
            {
                for (int i = 0; i < candidateTerms.Count; i++)
                {
                    if (i < maxTermsPerAuthor) effectiveTerms.Add(candidateTerms[i]);
                    else droppedTerms.Add(candidateTerms[i]);
                }
            }
        }

        var subQueries = new List<WorkshopCreatorSubQuery>(cappedAuthors.Count * effectiveTerms.Count);
        for (int a = 0; a < cappedAuthors.Count; a++)
        {
            var author = cappedAuthors[a];
            if (knownAuthorMaxPages is not null
                && knownAuthorMaxPages.TryGetValue(author.SteamId64, out uint maxKnownPages)
                && targetPage > maxKnownPages)
            {
                // Skip exhausted authors without issuing a network request (§3.4).
                continue;
            }

            for (int t = 0; t < effectiveTerms.Count; t++)
            {
                subQueries.Add(new WorkshopCreatorSubQuery(
                    AuthorSteamId: author.SteamId64,
                    AuthorName: author.SafeDisplayName,
                    SearchTerm: effectiveTerms[t],
                    TermIndex: t,
                    Page: targetPage));
            }
        }

        // Expose only non-empty terms in EffectiveServerTerms
        string[] nonEmptyServerTerms = effectiveTerms.Count == 1 && effectiveTerms[0].Length == 0
            ? []
            : effectiveTerms.ToArray();

        return new WorkshopCreatorFetchPlan(
            Strategy: WorkshopCreatorFetchStrategy.ServerText,
            EffectiveSort: effectiveSort,
            TrendSortCoerced: trendCoerced,
            MaxDegreeOfParallelism: ServerTextMaxDop,
            RequestBudget: ServerTextRequestBudget,
            Authors: cappedAuthors,
            EffectiveServerTerms: nonEmptyServerTerms,
            DroppedAliasTerms: droppedTerms,
            ClientMatchTerms: [],
            SubQueries: subQueries,
            IsNativeOnly: false,
            IsWorkScope: false);
    }

    private static string[] NormalizeDistinct(IReadOnlyList<string>? terms, string fallbackKeyword)
    {
        var list = new List<string>(terms?.Count ?? 1);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (terms is not null)
        {
            for (int i = 0; i < terms.Count; i++)
            {
                string s = (terms[i] ?? "").Trim();
                if (s.Length > 0 && seen.Add(s))
                    list.Add(s);
            }
        }
        if (list.Count == 0 && fallbackKeyword.Length > 0)
            list.Add(fallbackKeyword);
        return list.ToArray();
    }
}
