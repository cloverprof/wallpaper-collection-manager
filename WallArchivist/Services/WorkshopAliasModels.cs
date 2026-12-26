namespace WallArchivist.Services;

/// <summary>
/// Provenance of a resolved alias or work-to-character suggestion.
/// </summary>
internal enum WorkshopAliasSource
{
    LocalRules,
    OfflinePack,
    Bangumi,
    AniList,
    Merged
}

/// <summary>
/// Coarse script classification used to ensure cross-script diversity (CN / EN / JP)
/// when picking bounded multi-alias search terms.
/// </summary>
internal enum WorkshopAliasScript
{
    Other,
    Han,
    Kana,
    Latin
}

/// <summary>
/// Single normalized alias candidate ready for chip display or multi-alias query expansion.
/// </summary>
internal sealed record WorkshopAliasTerm(
    string DisplayText,
    string NormalizedKey,
    WorkshopAliasSource Source,
    WorkshopAliasScript Script);

/// <summary>
/// Compact character summary surfaced under Work -> Character quick-pick suggestions.
/// </summary>
internal sealed record WorkshopWorkCharacterSummary(
    string CharacterId,
    string DisplayName,
    string[] Aliases,
    int Popularity,
    WorkshopAliasSource Source);

/// <summary>
/// Compact work/franchise summary matched by a Workshop search query.
/// </summary>
internal sealed record WorkshopWorkSummary(
    string WorkId,
    string DisplayName,
    string[] Aliases,
    int Popularity,
    WorkshopAliasSource Source);

/// <summary>
/// Immutable result of resolving a Workshop search query against local rules, the offline alias pack,
/// and/or optional live Bangumi / AniList providers.
/// </summary>
internal sealed record WorkshopAliasResolution(
    string RawQuery,
    string NormalizedQuery,
    bool IsExactMatch,
    bool IsWorkMatch,
    WorkshopAliasSource Source,
    IReadOnlyList<WorkshopAliasTerm> Aliases,
    IReadOnlyList<string> MultiSearchTerms,
    WorkshopWorkSummary? MatchedWork,
    IReadOnlyList<WorkshopWorkCharacterSummary> RelatedCharacters)
{
    public IReadOnlyList<string> ExplicitTerms { get; init; } = [];
    public bool IsCompound { get; init; }
    public string? CompoundLookup { get; init; }
    public bool HasCompoundVariants { get; init; }
    public bool HasScriptVariants => IsCompound ? HasCompoundVariants
        : Aliases.Any(a => a.Script != WorkshopAliasIndex.ClassifyScript(RawQuery));
    public bool NeedsOnlineEnrichment => IsCompound ? CompoundLookup is not null
        : !IsExactMatch || !Covers(WorkshopAliasScript.Han) || !Covers(WorkshopAliasScript.Latin)
            || !Covers(WorkshopAliasScript.Kana);

    private bool Covers(WorkshopAliasScript script) =>
        WorkshopAliasIndex.ClassifyScript(RawQuery) == script || Aliases.Any(a => a.Script == script);

    public IReadOnlyList<string> SearchTerms(bool automatic) =>
        automatic && (HasScriptVariants || ExplicitTerms.Count > 0) ? MultiSearchTerms : ExplicitTerms;

    public bool HasSuggestions => Aliases.Count > 0 || RelatedCharacters.Count > 0;

    public bool CanMultiAliasSearch => MultiSearchTerms.Count >= 2;

    public static WorkshopAliasResolution Empty(string? rawQuery, WorkshopAliasSource source = WorkshopAliasSource.LocalRules) =>
        new(
            RawQuery: (rawQuery ?? "").Trim(),
            NormalizedQuery: "",
            IsExactMatch: false,
            IsWorkMatch: false,
            Source: source,
            Aliases: [],
            MultiSearchTerms: string.IsNullOrWhiteSpace(rawQuery) ? [] : [rawQuery.Trim()],
            MatchedWork: null,
            RelatedCharacters: []);
}
