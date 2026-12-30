using WallArchivist.Classification;

namespace WallArchivist.Services;

internal sealed record WorkshopBrowseBreadcrumb(
    WorkshopBrowseMode Mode,
    string Label,
    WorkshopSearchQuery Query,
    double ScrollOffset,
    string? ContextName);

internal readonly record struct WorkshopRatingRevocationResult(
    WallpaperRatingFilter EffectiveFilter,
    bool Widened,
    ulong[] RemovedIds,
    bool ShouldCloseDetail);

internal readonly record struct WorkshopBrowseExecutionOutcome(
    bool IsStale,
    WorkshopBrowsePage? Page,
    WorkshopMultiAliasPage? MultiAliasPage,
    List<WorkshopBrowseItem>? RatingFilteredItems,
    WorkshopDiagnostic? Diagnostic);

internal readonly record struct WorkshopVisibleFilterResult(
    List<WorkshopBrowseItem> Visible,
    int HiddenInstalledCount,
    int HiddenOtherCount);

/// <summary>
/// Bounded back/forward navigation stack used live by <c>WorkshopBrowserWindow</c>.
/// Preserves scroll offsets, deduplicates in-place updates for the same browse context,
/// and enforces stricter-rating clamping on history restore.
/// </summary>
internal sealed class WorkshopBrowseHistoryStack
{
    public const int MaxEntries = 24;

    private readonly List<WorkshopBrowseBreadcrumb> _entries = [];
    private int _index = -1;

    public int Count => _entries.Count;
    public int CurrentIndex => _index;
    public bool CanGoBack => _index > 0;
    public bool CanGoForward => _index >= 0 && _index < _entries.Count - 1;
    public WorkshopBrowseBreadcrumb? Current => _index >= 0 && _index < _entries.Count ? _entries[_index] : null;
    public IReadOnlyList<WorkshopBrowseBreadcrumb> Entries => _entries;

    public void Push(string label, WorkshopSearchQuery query, string? contextName, double currentScrollOffset)
    {
        if (_index >= 0 && _index < _entries.Count)
        {
            var current = _entries[_index];
            _entries[_index] = current with { ScrollOffset = currentScrollOffset };
            bool sameContext = current.Mode == query.Mode
                && current.Query.AuthorSteamId == query.AuthorSteamId
                && AuthorIdsEqual(current.Query.AuthorSteamIds, query.AuthorSteamIds)
                && current.Query.CollectionId == query.CollectionId
                && string.Equals(current.Query.SearchText, query.SearchText, StringComparison.Ordinal);
            if (sameContext)
            {
                _entries[_index] = new WorkshopBrowseBreadcrumb(query.Mode, label, query, 0, contextName);
                return;
            }
        }

        if (_index < _entries.Count - 1)
            _entries.RemoveRange(_index + 1, _entries.Count - _index - 1);

        _entries.Add(new WorkshopBrowseBreadcrumb(query.Mode, label, query, 0, contextName));
        if (_entries.Count > MaxEntries)
            _entries.RemoveAt(0);
        _index = _entries.Count - 1;
    }

    public bool TryNavigate(int delta, double currentScrollOffset, out WorkshopBrowseBreadcrumb entry)
    {
        int next = _index + delta;
        if (next < 0 || next >= _entries.Count)
        {
            entry = default!;
            return false;
        }

        if (_index >= 0 && _index < _entries.Count)
            _entries[_index] = _entries[_index] with { ScrollOffset = currentScrollOffset };

        _index = next;
        entry = _entries[next];
        return true;
    }

    public bool UpdateCurrentContextName(
        WorkshopBrowseMode mode,
        ulong collectionId,
        ulong authorSteamId,
        string contextName,
        string updatedLabel)
    {
        if (_index < 0 || _index >= _entries.Count) return false;
        var entry = _entries[_index];
        if (entry.Mode != mode
            || entry.Query.CollectionId != collectionId
            || entry.Query.AuthorSteamId != authorSteamId
            || string.Equals(entry.ContextName, contextName, StringComparison.Ordinal))
        {
            return false;
        }

        _entries[_index] = entry with { ContextName = contextName, Label = updatedLabel };
        return true;
    }

    private static bool AuthorIdsEqual(IReadOnlyList<ulong>? a, IReadOnlyList<ulong>? b)
    {
        int lenA = a?.Count ?? 0;
        int lenB = b?.Count ?? 0;
        if (lenA != lenB) return false;
        for (int i = 0; i < lenA; i++)
        {
            if (a![i] != b![i]) return false;
        }
        return true;
    }

    public int? FindPreviousRootIndex()
    {
        for (int i = _index - 1; i >= 0; i--)
        {
            if (_entries[i].Mode is WorkshopBrowseMode.Items or WorkshopBrowseMode.Collections)
                return i;
        }
        return null;
    }

    public void Clear()
    {
        _entries.Clear();
        _index = -1;
    }
}

/// <summary>
/// Pure-.NET browse session helpers used live by <c>WorkshopBrowserWindow</c>:
/// query parsing, signature &amp; cursor reset, epoch/hide stale-request fencing,
/// multi-alias pagination dispatch, immediate rating revocation, and client-side filtering.
/// </summary>
internal static class WorkshopBrowseSessionHelper
{
    public static (string Terms, string[] Excluded) ParseSearchAndExcludedTerms(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return ("", []);
        // In a union each exclusion belongs to its own branch.
        if (SearchSyntax.Branches(raw, 2).Count > 1) return (raw, []);
        return WorkshopInputParser.ParseSearchTerms(raw);
    }

    public static WallpaperRatingFilter NormalizeRatingFilter(WallpaperRatingFilter filter) =>
        filter == WallpaperRatingFilter.None ? WallpaperRatingFilter.Everyone : filter;

    public static WallpaperRatingFilter ClampRestoredRating(
        WallpaperRatingFilter current,
        WallpaperRatingFilter restored,
        bool preserveStricterRating)
    {
        var next = preserveStricterRating ? (current & restored) : restored;
        return NormalizeRatingFilter(next);
    }

    public static WorkshopRatingRevocationResult ApplyRatingRevocation(
        WallpaperRatingFilter current,
        WallpaperRatingFilter requested,
        List<WorkshopBrowseItem> rawPageItems,
        Dictionary<ulong, WorkshopBrowseItem> selectedItems,
        WorkshopBrowseItem? activeDetailItem)
    {
        var effective = NormalizeRatingFilter(requested);
        bool widened = (effective & ~current) != 0;

        List<ulong>? removed = null;
        for (int i = 0; i < rawPageItems.Count; i++)
        {
            if (!effective.Allows(rawPageItems[i].Item.Rating))
                (removed ??= []).Add(rawPageItems[i].Id);
        }

        if (removed is not null)
            rawPageItems.RemoveAll(item => !effective.Allows(item.Item.Rating));

        List<ulong>? disallowedSelected = null;
        foreach (var kv in selectedItems)
        {
            if (!effective.Allows(kv.Value.Item.Rating))
                (disallowedSelected ??= []).Add(kv.Key);
        }
        if (disallowedSelected is not null)
        {
            foreach (ulong id in disallowedSelected)
                selectedItems.Remove(id);
        }

        bool shouldCloseDetail = activeDetailItem is not null && !effective.Allows(activeDetailItem.Item.Rating);
        return new WorkshopRatingRevocationResult(
            effective,
            widened,
            removed is null ? [] : removed.ToArray(),
            shouldCloseDetail);
    }

    public static List<WorkshopBrowseItem> FilterVisibleItems(
        IReadOnlyList<WorkshopBrowseItem> rawPageItems,
        WallpaperRatingFilter ratingFilter,
        bool hideLocallyInstalled,
        Func<ulong, bool>? isLocallyInstalled,
        WorkshopFileSizeFilter? sizeFilter) =>
        FilterVisibleItemsWithCounts(rawPageItems, ratingFilter, hideLocallyInstalled, isLocallyInstalled, sizeFilter).Visible;

    public static WorkshopVisibleFilterResult FilterVisibleItemsWithCounts(
        IReadOnlyList<WorkshopBrowseItem> rawPageItems,
        WallpaperRatingFilter ratingFilter,
        bool hideLocallyInstalled,
        Func<ulong, bool>? isLocallyInstalled,
        WorkshopFileSizeFilter? sizeFilter)
    {
        var filtered = new List<WorkshopBrowseItem>(rawPageItems.Count);
        int hiddenInstalled = 0;
        int hiddenOther = 0;
        foreach (var browseItem in rawPageItems)
        {
            if (!ratingFilter.Allows(browseItem.Item.Rating))
            {
                hiddenOther++;
                continue;
            }
            if (hideLocallyInstalled
                && (isLocallyInstalled?.Invoke(browseItem.Id) == true || browseItem.Item.IsInstalledOnSteam))
            {
                hiddenInstalled++;
                continue;
            }
            if (sizeFilter is { IsRestricted: true }
                && browseItem.Item.FileSizeBytes > 0
                && !sizeFilter.Matches(browseItem.Item.FileSizeBytes))
            {
                hiddenOther++;
                continue;
            }
            filtered.Add(browseItem);
        }
        return new WorkshopVisibleFilterResult(filtered, hiddenInstalled, hiddenOther);
    }

    public static string FormatResultSummary(
        int visible,
        int unfilteredCount,
        uint totalMatching,
        int hiddenInstalled,
        int hiddenOther,
        string backendLabel,
        uint channelMax,
        bool hasLocalFilter)
    {
        if (hiddenInstalled > 0 && hiddenOther > 0)
            return UiText.Format($"本页 {visible} 项（已隐藏 {hiddenInstalled} 项库中已有，另过滤 {hiddenOther} 项）· 每页最多 {channelMax} 项 · 共 {totalMatching:N0}");
        if (hiddenInstalled > 0)
            return UiText.Format($"本页 {visible} 项（已隐藏 {hiddenInstalled} 项库中已有）· 每页最多 {channelMax} 项 · 共 {totalMatching:N0}");
        if (hasLocalFilter)
            return UiText.Format($"显示 {visible} / 本页 {unfilteredCount} · 每页最多 {channelMax} 项 · 共 {totalMatching:N0}");
        return UiText.Format($"共 {totalMatching:N0} 项 · {backendLabel} 每页最多 {channelMax} 项");
    }

    public static string FormatResultSummaryTooltip(
        string backendLabel,
        uint channelMax,
        int hiddenInstalled,
        int hiddenOther)
    {
        if (hiddenInstalled > 0 && hiddenOther > 0)
            return UiText.Format($"{backendLabel} · 当前通道每页最多拉取 {channelMax} 项 · 已隐藏 {hiddenInstalled} 项库中已有，另过滤 {hiddenOther} 项");
        if (hiddenInstalled > 0)
            return UiText.Format($"{backendLabel} · 当前通道每页最多拉取 {channelMax} 项 · 已隐藏 {hiddenInstalled} 项库中已有");
        if (hiddenOther > 0)
            return UiText.Format($"{backendLabel} · 当前通道每页最多拉取 {channelMax} 项 · 已过滤 {hiddenOther} 项");
        return UiText.Format($"{backendLabel} · 当前通道每页最多拉取 {channelMax} 项");
    }

    public static string FormatPageEndSummary(
        uint page,
        string totalPagesDisplay,
        int visible,
        int hiddenInstalled,
        int hiddenOther,
        string? backendLabel,
        uint channelMax)
    {
        if (!string.IsNullOrWhiteSpace(backendLabel) && channelMax > 0)
        {
            if (hiddenInstalled > 0 && hiddenOther > 0)
                return UiText.Format($"第 {page} / {totalPagesDisplay} 页 · 本页 {visible} 项（已隐藏 {hiddenInstalled} 项库中已有，另过滤 {hiddenOther} 项）· {backendLabel} 每页最多 {channelMax} 项");
            if (hiddenInstalled > 0)
                return UiText.Format($"第 {page} / {totalPagesDisplay} 页 · 本页 {visible} 项（已隐藏 {hiddenInstalled} 项库中已有）· {backendLabel} 每页最多 {channelMax} 项");
            if (hiddenOther > 0)
                return UiText.Format($"第 {page} / {totalPagesDisplay} 页 · 本页 {visible} 项（已过滤 {hiddenOther} 项）· {backendLabel} 每页最多 {channelMax} 项");
            return UiText.Format($"第 {page} / {totalPagesDisplay} 页 · 本页 {visible} 项 · {backendLabel} 每页最多 {channelMax} 项");
        }

        if (hiddenInstalled > 0)
            return UiText.Format($"第 {page} / {totalPagesDisplay} 页 · 本页 {visible} 项（已隐藏 {hiddenInstalled} 项库中已有）");
        return UiText.Format($"第 {page} / {totalPagesDisplay} 页 · 本页 {visible} 项");
    }

    public static string BuildQuerySignature(WorkshopSearchQuery q, bool autoAliases) => string.Join("|",
        q.Mode,
        q.SearchText,
        autoAliases,
        string.Join(",", q.ExcludedTerms),
        string.Join(",", q.RequiredTags),
        string.Join(",", q.ExcludedTags),
        string.Join(",", q.WallpaperTypes),
        string.Join(",", q.Resolution?.Tags ?? []),
        q.RatingFilter,
        q.Sort,
        q.FileSize,
        q.HideLocallyInstalled,
        q.TrendDays,
        q.CreatedRange?.AfterUtc?.ToUnixTimeSeconds() ?? 0,
        q.CreatedRange?.BeforeUtc?.ToUnixTimeSeconds() ?? 0,
        q.AuthorSteamId,
        string.Join(",", q.AuthorSteamIds ?? []),
        q.CollectionId);

    public static WorkshopSearchQuery ApplySavedApiKeyCursor(
        WorkshopSearchQuery query,
        string apiKey,
        IReadOnlyDictionary<uint, string> cursorByPage)
    {
        string cursor = query.NormalizedPage > 1
            && cursorByPage.TryGetValue(query.NormalizedPage, out string? savedCursor)
            ? savedCursor
            : "*";
        return query with
        {
            Cursor = cursor,
            ApiKeyOptions = new WorkshopApiKeyOptions(WorkshopApiKeyMode.UserProvidedOptional, apiKey)
        };
    }

    public static async Task<WorkshopMultiAliasPage?> ExecuteMultiAliasPageAsync(
        WorkshopMultiAliasSearchCoordinator coordinator,
        WorkshopAliasPageHistory aliasHistory,
        WorkshopSearchQuery effectiveQuery,
        IReadOnlyList<string> aliasTerms,
        Func<bool> isStale,
        CancellationToken ct)
    {
        var pageCursors = aliasHistory.CursorsFor(effectiveQuery.NormalizedPage);
        var rawMulti = await coordinator
            .SearchAsync(effectiveQuery, aliasTerms, pageCursors, ct);

        ct.ThrowIfCancellationRequested();
        if (isStale()) return null;
        return aliasHistory.Accept(rawMulti);
    }

    public static async Task<WorkshopBrowseExecutionOutcome> ExecuteBrowsePageAsync(
        IWorkshopBrowserGateway gateway,
        WorkshopSearchQuery effectiveQuery,
        IReadOnlyList<string>? activeMultiAliasTerms,
        Func<WorkshopMultiAliasSearchCoordinator> getMultiAliasCoordinator,
        WorkshopAliasPageHistory aliasHistory,
        Dictionary<uint, string> cursorByPage,
        Func<bool> isStale,
        Func<WallpaperRatingFilter> getActiveRatingFilter,
        bool hasUserApiKey,
        CancellationToken requestToken,
        CancellationToken timeoutToken,
        Func<WorkshopSearchQuery, IReadOnlyList<string>, CancellationToken, Task<WorkshopMultiAliasPage?>>? executeMultiAliasAsync = null)
    {
        try
        {
            WorkshopBrowsePage page;
            WorkshopMultiAliasPage? multiAliasPage = null;

            if (effectiveQuery.Mode == WorkshopBrowseMode.Items && activeMultiAliasTerms is { Count: >= 2 })
            {
                multiAliasPage = executeMultiAliasAsync is not null
                    ? await executeMultiAliasAsync(effectiveQuery, activeMultiAliasTerms, timeoutToken)
                    : await ExecuteMultiAliasPageAsync(
                        getMultiAliasCoordinator(),
                        aliasHistory,
                        effectiveQuery,
                        activeMultiAliasTerms,
                        isStale,
                        timeoutToken);

                if (multiAliasPage is null)
                    return new WorkshopBrowseExecutionOutcome(true, null, null, null, null);
                page = multiAliasPage.Page;
            }
            else
            {
                page = effectiveQuery.Mode switch
                {
                    WorkshopBrowseMode.Collections => await gateway.BrowseCollectionsAsync(effectiveQuery, timeoutToken),
                    WorkshopBrowseMode.CollectionChildren when effectiveQuery.CollectionId != 0 =>
                        await gateway.GetCollectionChildrenAsync(effectiveQuery.CollectionId, effectiveQuery.NormalizedPage, effectiveQuery.RatingFilter, timeoutToken),
                    WorkshopBrowseMode.AuthorPublished when effectiveQuery.AuthorSteamId != 0 =>
                        await gateway.GetAuthorPublishedAsync(effectiveQuery.AuthorSteamId, effectiveQuery, timeoutToken),
                    _ => await gateway.BrowseAsync(effectiveQuery, timeoutToken)
                };
            }

            if (isStale() || requestToken.IsCancellationRequested)
                return new WorkshopBrowseExecutionOutcome(true, null, null, null, null);

            if (!string.IsNullOrWhiteSpace(page.NextCursor))
                cursorByPage[page.Page + 1u] = page.NextCursor;

            var activeRating = getActiveRatingFilter();
            var filteredItems = page.Items.Where(i => activeRating.Allows(i.Item.Rating)).ToList();
            return new WorkshopBrowseExecutionOutcome(false, page, multiAliasPage, filteredItems, null);
        }
        catch (OperationCanceledException) when (requestToken.IsCancellationRequested || isStale())
        {
            return new WorkshopBrowseExecutionOutcome(true, null, null, null, null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (isStale())
                return new WorkshopBrowseExecutionOutcome(true, null, null, null, null);

            bool userCanceled = requestToken.IsCancellationRequested && !timeoutToken.IsCancellationRequested;
            var diag = WorkshopDiagnostics.Classify(ex, hasUserApiKey: hasUserApiKey, isUserCanceled: userCanceled);
            return new WorkshopBrowseExecutionOutcome(false, null, null, null, diag);
        }
    }
}

internal readonly record struct WorkshopDetailApprovalDisplay(
    string Text,
    bool IsInsufficient,
    string Tooltip);

/// <summary>
/// Pure-.NET formatting and URL normalization helpers for the Workshop detail drawer.
/// Enforces the locked VoteCount &gt;= 10 honesty gate (Iron Law #9) and resize-param-agnostic preview URL matching.
/// </summary>
internal static class WorkshopDetailFormatting
{
    public static WorkshopDetailApprovalDisplay FormatApproval(
        uint votesUp,
        uint votesDown,
        bool? hasVoteCounts = null,
        bool? englishOverride = null)
    {
        var parts = MetricFormat.Approval(votesUp, votesDown, hasVoteCounts, englishOverride);
        if (!parts.HasValue)
        {
            bool en = englishOverride ?? UiText.IsEnglish;
            string insufficient = en ? "Not enough votes" : "评价不足";
            return new WorkshopDetailApprovalDisplay(insufficient, IsInsufficient: true, parts.Tooltip);
        }

        return new WorkshopDetailApprovalDisplay(parts.Tooltip, IsInsufficient: false, parts.Tooltip);
    }

    public static bool AreSamePreviewAsset(string? urlA, string? urlB)
    {
        if (string.IsNullOrWhiteSpace(urlA) || string.IsNullOrWhiteSpace(urlB))
            return false;

        string normA = NormalizePreviewAssetKey(urlA);
        string normB = NormalizePreviewAssetKey(urlB);
        return normA.Length > 0 && string.Equals(normA, normB, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePreviewAssetKey(string url)
    {
        string trimmed = url.Trim();
        int qIdx = trimmed.IndexOf('?');
        if (qIdx < 0) return trimmed;

        string baseUrl = trimmed[..qIdx];
        string query = trimmed[(qIdx + 1)..];
        if (query.Length == 0) return baseUrl;

        string[] parts = query.Split('&', StringSplitOptions.RemoveEmptyEntries);
        List<string>? kept = null;
        foreach (string part in parts)
        {
            int eq = part.IndexOf('=');
            string key = eq >= 0 ? part[..eq] : part;
            if (key.Equals("imw", StringComparison.OrdinalIgnoreCase)
                || key.Equals("imh", StringComparison.OrdinalIgnoreCase)
                || key.Equals("ima", StringComparison.OrdinalIgnoreCase)
                || key.Equals("impolicy", StringComparison.OrdinalIgnoreCase)
                || key.Equals("imcolor", StringComparison.OrdinalIgnoreCase)
                || key.Equals("letterbox", StringComparison.OrdinalIgnoreCase)
                || key.Equals("imcompositing", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            (kept ??= new List<string>(parts.Length)).Add(part);
        }

        return kept is { Count: > 0 } ? $"{baseUrl}?{string.Join('&', kept)}" : baseUrl;
    }
}
