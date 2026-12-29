using System;
using System.Collections.Generic;

namespace WallArchivist.Services;

[Flags]
internal enum WorkshopCreatorSource
{
    None = 0,
    Library = 1 << 0,
    Pinned = 1 << 1,
    Recent = 1 << 2,
    Session = 1 << 3,
    Discovered = 1 << 4,
    Resolved = 1 << 5
}

internal enum WorkshopCreatorInputKind
{
    SteamId64,
    ProfileUrl,
    VanityUrl,
    MaybeVanity,
    ItemOwnerLookup,
    FreeTextName
}

internal enum WorkshopCreatorViewMode
{
    Folders,
    Combined
}

internal enum WorkshopCreatorFetchStrategy
{
    ServerText,
    LibraryScan
}

internal enum WorkshopCreatorSliceState
{
    Ok,
    Empty,
    PrivateProfile,
    RateLimited,
    Failed
}

internal enum WorkshopProfileStatus
{
    Ok,
    NotFound,
    Private,
    Transient,
    RateLimited
}

internal sealed record WorkshopProfileResult(
    WorkshopProfileStatus Status,
    ulong SteamId64 = 0,
    string? Persona = null,
    string? PrivacyState = null,
    TimeSpan? RetryAfter = null);

internal sealed record WorkshopCreatorRef(
    ulong SteamId64,
    string DisplayName,
    WorkshopCreatorSource Sources = WorkshopCreatorSource.None,
    int LocalCount = 0,
    DateTimeOffset? LastSeenUtc = null)
{
    public string SafeDisplayName =>
        !string.IsNullOrWhiteSpace(DisplayName)
            ? DisplayName.Trim()
            : SteamId64.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

internal sealed record WorkshopCreatorInput(
    string RawToken,
    WorkshopCreatorInputKind Kind,
    ulong SteamId64 = 0,
    string? Vanity = null,
    ulong WorkshopItemId = 0);

internal sealed record WorkshopCreatorDiscoveredHit(
    ulong SteamId64,
    string DisplayName,
    int MatchCount,
    int Score,
    IReadOnlyList<ulong> SampleItemIds);

internal sealed record WorkshopCreatorSubQuery(
    ulong AuthorSteamId,
    string? AuthorName,
    string SearchTerm,
    int TermIndex,
    uint Page);

internal sealed record WorkshopCreatorFetchPlan(
    WorkshopCreatorFetchStrategy Strategy,
    WorkshopBrowseSort EffectiveSort,
    bool TrendSortCoerced,
    int MaxDegreeOfParallelism,
    int RequestBudget,
    IReadOnlyList<WorkshopCreatorRef> Authors,
    IReadOnlyList<string> EffectiveServerTerms,
    IReadOnlyList<string> DroppedAliasTerms,
    IReadOnlyList<string> ClientMatchTerms,
    IReadOnlyList<WorkshopCreatorSubQuery> SubQueries,
    bool IsNativeOnly,
    bool IsWorkScope)
{
    public bool AliasesWereTrimmed => DroppedAliasTerms.Count > 0;
}

internal sealed record WorkshopCreatorSlice(
    ulong AuthorId,
    string? Name,
    IReadOnlyList<WorkshopBrowseItem> Items,
    uint AuthorTotal,
    uint Scanned,
    bool HasMore,
    WorkshopCreatorSliceState State,
    TimeSpan? RetryAfter = null,
    WorkshopDiagnostic? Diagnostic = null,
    uint PagesScanned = 0,
    uint NextScanOffset = 0,
    uint LastPageSize = 0);

internal sealed record WorkshopMultiCreatorPage(
    WorkshopBrowsePage Combined,
    IReadOnlyList<WorkshopCreatorSlice> Slices,
    WorkshopCreatorFetchPlan Plan,
    bool TotalIsExact,
    int RequestsIssued)
{
    public bool HasRateLimitedSlice
    {
        get
        {
            for (int i = 0; i < Slices.Count; i++)
            {
                if (Slices[i].State == WorkshopCreatorSliceState.RateLimited)
                    return true;
            }
            return false;
        }
    }

    public bool HasMoreToScan
    {
        get
        {
            for (int i = 0; i < Slices.Count; i++)
            {
                if (Slices[i].HasMore)
                    return true;
            }
            return false;
        }
    }

    public uint TotalScanned
    {
        get
        {
            ulong sum = 0;
            for (int i = 0; i < Slices.Count; i++) sum += Slices[i].Scanned;
            return sum > uint.MaxValue ? uint.MaxValue : (uint)sum;
        }
    }

    public uint TotalAuthorCatalogCount
    {
        get
        {
            ulong sum = 0;
            for (int i = 0; i < Slices.Count; i++) sum += Slices[i].AuthorTotal;
            return sum > uint.MaxValue ? uint.MaxValue : (uint)sum;
        }
    }
}
