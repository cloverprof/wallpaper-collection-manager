namespace WallArchivist.Services;

internal sealed partial class WorkshopBrowseController
{
    /// <summary>
    /// Parses one-box input (URL/ID, collection URL, batch list, or keywords with <c>-word</c> exclusions).
    /// Immediately routes keywords/collection URLs or notifies listeners for single-item/batch actions.
    /// </summary>
    public async Task<WorkshopPasteAnalysis> SubmitSearchBoxAsync(string? rawInput, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        StopDebounceTimer();

        var analysis = WorkshopInputParser.Analyze(rawInput);
        lock (_gate)
            _lastPasteAnalysis = analysis;

        PasteRouted?.Invoke(analysis);

        switch (analysis.Kind)
        {
            case WorkshopPasteKind.Empty:
            case WorkshopPasteKind.KeywordSearch:
            {
                WorkshopSearchQuery next;
                lock (_gate)
                {
                    next = _currentQuery with
                    {
                        SearchText = analysis.Kind == WorkshopPasteKind.Empty ? "" : analysis.NormalizedSearchText,
                        ExcludedTerms = analysis.Kind == WorkshopPasteKind.Empty ? [] : analysis.ExcludedTerms,
                        Page = 1u,
                        Cursor = null,
                        RatingFilter = _activeRatingFilter
                    };
                }
                await ExecuteQueryAsync(next, pushBreadcrumb: false, forceRefresh: false, ct).ConfigureAwait(false);
                break;
            }
            case WorkshopPasteKind.CollectionUrl when analysis.CollectionId is { } colId && colId != 0:
            {
                await NavigateToCollectionAsync(colId, $"Collection {colId}", currentScrollOffsetHint: 0d, ct).ConfigureAwait(false);
                break;
            }
            default:
                RaiseStateChanged();
                break;
        }

        return analysis;
    }

    public Task NavigateToAuthorAsync(
        ulong authorSteamId,
        string? authorName = null,
        double currentScrollOffsetHint = 0d,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (authorSteamId == 0) return Task.CompletedTask;
        StopDebounceTimer();

        string label = !string.IsNullOrWhiteSpace(authorName) ? authorName.Trim() : $"Author {authorSteamId}";
        WorkshopSearchQuery authorQuery;
        lock (_gate)
        {
            UpdateCurrentScrollHintLocked(currentScrollOffsetHint);
            PushCurrentEntryLocked();
            _forwardStack.Clear();

            authorQuery = new WorkshopSearchQuery
            {
                Mode = WorkshopBrowseMode.AuthorPublished,
                AuthorSteamId = authorSteamId,
                Sort = WorkshopBrowseSort.MostRecent,
                RatingFilter = _activeRatingFilter,
                Page = 1u
            };
            _currentQuery = authorQuery;
            _currentEntry = new WorkshopBreadcrumbEntry(
                Mode: WorkshopBrowseMode.AuthorPublished,
                Label: label,
                Query: authorQuery,
                ScrollOffsetHint: 0d,
                AuthorSteamId: authorSteamId,
                AuthorName: authorName);
        }

        return RunQueryCoreAsync(authorQuery, forceRefresh: false, restoreScrollHint: 0d, isNavigationRestore: false, ct);
    }

    public Task NavigateToCollectionAsync(
        ulong collectionId,
        string? collectionTitle = null,
        double currentScrollOffsetHint = 0d,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (collectionId == 0) return Task.CompletedTask;
        StopDebounceTimer();

        string label = !string.IsNullOrWhiteSpace(collectionTitle) ? collectionTitle.Trim() : $"Collection {collectionId}";
        WorkshopSearchQuery colQuery;
        lock (_gate)
        {
            UpdateCurrentScrollHintLocked(currentScrollOffsetHint);
            PushCurrentEntryLocked();
            _forwardStack.Clear();

            colQuery = new WorkshopSearchQuery
            {
                Mode = WorkshopBrowseMode.CollectionChildren,
                CollectionId = collectionId,
                RatingFilter = _activeRatingFilter,
                Page = 1u
            };
            _currentQuery = colQuery;
            _currentEntry = new WorkshopBreadcrumbEntry(
                Mode: WorkshopBrowseMode.CollectionChildren,
                Label: label,
                Query: colQuery,
                ScrollOffsetHint: 0d,
                CollectionId: collectionId);
        }

        return RunQueryCoreAsync(colQuery, forceRefresh: false, restoreScrollHint: 0d, isNavigationRestore: false, ct);
    }

    public void UpdateCurrentScrollOffsetHint(double scrollOffsetHint)
    {
        lock (_gate)
            UpdateCurrentScrollHintLocked(scrollOffsetHint);
    }

    public Task GoBackAsync(double currentScrollOffsetHint = 0d, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        StopDebounceTimer();

        WorkshopBreadcrumbEntry target;
        WorkshopSearchQuery safeQuery;
        lock (_gate)
        {
            if (_backStack.Count == 0) return Task.CompletedTask;
            UpdateCurrentScrollHintLocked(currentScrollOffsetHint);
            _forwardStack.Add(_currentEntry);
            int lastIdx = _backStack.Count - 1;
            target = _backStack[lastIdx];
            _backStack.RemoveAt(lastIdx);

            safeQuery = target.Query with { RatingFilter = _activeRatingFilter };
            _currentEntry = target with { Query = safeQuery };
            _currentQuery = safeQuery;
        }

        return RunQueryCoreAsync(safeQuery, forceRefresh: false, target.ScrollOffsetHint, isNavigationRestore: true, ct);
    }

    public Task GoForwardAsync(double currentScrollOffsetHint = 0d, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        StopDebounceTimer();

        WorkshopBreadcrumbEntry target;
        WorkshopSearchQuery safeQuery;
        lock (_gate)
        {
            if (_forwardStack.Count == 0) return Task.CompletedTask;
            UpdateCurrentScrollHintLocked(currentScrollOffsetHint);
            _backStack.Add(_currentEntry);
            int lastIdx = _forwardStack.Count - 1;
            target = _forwardStack[lastIdx];
            _forwardStack.RemoveAt(lastIdx);

            safeQuery = target.Query with { RatingFilter = _activeRatingFilter };
            _currentEntry = target with { Query = safeQuery };
            _currentQuery = safeQuery;
        }

        return RunQueryCoreAsync(safeQuery, forceRefresh: false, target.ScrollOffsetHint, isNavigationRestore: true, ct);
    }

    public Task GoToBreadcrumbAsync(int index, double currentScrollOffsetHint = 0d, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        StopDebounceTimer();

        WorkshopBreadcrumbEntry target;
        WorkshopSearchQuery safeQuery;
        lock (_gate)
        {
            if (index < 0 || index >= _backStack.Count) return Task.CompletedTask;
            UpdateCurrentScrollHintLocked(currentScrollOffsetHint);
            _forwardStack.Clear();
            target = _backStack[index];
            _backStack.RemoveRange(index, _backStack.Count - index);

            safeQuery = target.Query with { RatingFilter = _activeRatingFilter };
            _currentEntry = target with { Query = safeQuery };
            _currentQuery = safeQuery;
        }

        return RunQueryCoreAsync(safeQuery, forceRefresh: false, target.ScrollOffsetHint, isNavigationRestore: true, ct);
    }

    public Task GoToPageAsync(uint page, CancellationToken ct = default)
    {
        WorkshopSearchQuery next;
        lock (_gate)
            next = _currentQuery with { Page = Math.Max(1u, page), Cursor = null, RatingFilter = _activeRatingFilter };

        return ExecuteQueryAsync(next, pushBreadcrumb: false, forceRefresh: false, ct);
    }

    /// <summary>
    /// Silently prefetches the next page into the 24-page LRU cache without disturbing active UI state.
    /// </summary>
    public async Task PrefetchNextPageAsync(CancellationToken ct = default)
    {
        if (_disposed) return;

        WorkshopSearchQuery nextQuery;
        lock (_gate)
        {
            if (_lastPageMeta is null || !_lastPageMeta.HasNextPage)
                return;
            if (_currentQuery.Mode == WorkshopBrowseMode.CollectionChildren && string.IsNullOrEmpty(_lastPageMeta.NextCursor))
                return;

            nextQuery = !string.IsNullOrEmpty(_lastPageMeta.NextCursor)
                ? _currentQuery with { Page = _lastPageMeta.Page + 1u, Cursor = _lastPageMeta.NextCursor, RatingFilter = _activeRatingFilter }
                : _currentQuery with { Page = _lastPageMeta.Page + 1u, Cursor = null, RatingFilter = _activeRatingFilter };
        }

        if (_pageCache.TryGet(nextQuery, out _))
            return;

        CancellationTokenSource linkedCts;
        lock (_gate)
        {
            CancelAndDispose(ref _prefetchCts);
            _prefetchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts = _prefetchCts;
        }

        try
        {
            var prefetched = await FetchPageFromGatewayAsync(nextQuery, linkedCts.Token).ConfigureAwait(false);
            lock (_gate)
            {
                if (!_disposed && !linkedCts.IsCancellationRequested && (nextQuery.RatingFilter & ~_activeRatingFilter) == 0)
                    _pageCache.Put(nextQuery, prefetched);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Workshop prefetch skipped: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_prefetchCts, linkedCts))
                    _prefetchCts = null;
            }
            try { linkedCts.Dispose(); }
            catch (ObjectDisposedException) { }
        }
    }
}
