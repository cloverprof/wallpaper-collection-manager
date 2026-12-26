using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WallArchivist.Classification;
using WallArchivist.Services;
using Windows.System;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (args.Cancel) return;
        if (!_allowRealClose)
        {
            args.Cancel = true;
            HideForReuse();
            return;
        }
        _isClosed = true;
        Interlocked.Increment(ref _hideEpoch);
        Interlocked.Increment(ref _requestEpoch);
        StopRateLimitCountdown();
        CancelDebouncedSearch();
        CancelActiveSearch();
        CancelOnlineAliasLookup();
        CancelDetailLoad();
        _authorResolver?.CancelPending();
        StopAllHoverGifs();
        WindowMaterialHelper.ClearTitleBarSafely(this);
    }

    private void NavBackButton_Click(object sender, RoutedEventArgs e)
    {
        UiSoundService.Shared.Play(UiSoundCue.SoftBack);
        NavigateHistory(-1);
    }

    private void NavForwardButton_Click(object sender, RoutedEventArgs e)
    {
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        NavigateHistory(1);
    }

    private void SearchInput_GotFocus(object sender, RoutedEventArgs e)
    {
        if (!IsClosingOrHidden) SearchBoxContainer.BorderBrush = _accentBrush;
    }

    private void SearchInput_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!IsClosingOrHidden) SearchBoxContainer.BorderBrush = _pillBorderBrush;
    }

    private void SearchInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressUiEvents || IsClosingOrHidden) return;
        UpdateSmartPasteDetection(SearchInput.Text);
        OnSearchTextChangedForAliases(SearchInput.Text, resetMultiAlias: true);
        ScheduleDebouncedSearch();
    }

    private void SearchInput_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || IsClosingOrHidden) return;
        e.Handled = true;
        CancelDebouncedSearch();
        if (!TryHandleDirectPasteAction())
        {
            if (!string.Equals(_aliasResolvedForQuery, ParseSearchAndExcludedTerms(SearchInput.Text?.Trim() ?? "").Terms, StringComparison.Ordinal))
                OnSearchTextChangedForAliases(SearchInput.Text, resetMultiAlias: false);
            _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
        }
    }

    private void SearchSubmitButton_Click(object sender, RoutedEventArgs e)
    {
        CancelDebouncedSearch();
        if (!TryHandleDirectPasteAction())
        {
            if (!string.Equals(_aliasResolvedForQuery, ParseSearchAndExcludedTerms(SearchInput.Text?.Trim() ?? "").Terms, StringComparison.Ordinal))
                OnSearchTextChangedForAliases(SearchInput.Text, resetMultiAlias: false);
            _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
        }
    }

    private void UpdateSmartPasteDetection(string raw)
    {
        _lastDetectedPasteTarget = null;
        _lastDetectedPasteId = 0;
        _lastDetectedPasteIsCollection = false;

        if (string.IsNullOrWhiteSpace(raw))
        {
            PasteHintBanner.Visibility = Visibility.Collapsed;
            UpdateBreadcrumbRowVisibility();
            return;
        }

        var parsed = WorkshopSubscriptions.ParseWorkshopIds(raw);
        if (parsed.Ids.Length == 0)
        {
            PasteHintBanner.Visibility = Visibility.Collapsed;
            UpdateBreadcrumbRowVisibility();
            return;
        }

        bool looksCollection = raw.Contains("collection", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("section=collections", StringComparison.OrdinalIgnoreCase);

        if (parsed.Ids.Length == 1)
        {
            _lastDetectedPasteId = parsed.Ids[0];
            _lastDetectedPasteIsCollection = looksCollection;
            _lastDetectedPasteTarget = "single";
            string idText = _lastDetectedPasteId.ToString(CultureInfo.InvariantCulture);
            PasteHintText.Text = looksCollection
                ? UiText.Format($"检测到合集 ID {idText}")
                : UiText.Format($"检测到工坊 ID {idText}");
            PasteHintActionButton.Content = looksCollection
                ? UiText.Get("展开合集")
                : UiText.Get("查看详情");
        }
        else
        {
            _lastDetectedPasteTarget = "batch";
            int count = parsed.Ids.Length;
            PasteHintText.Text = UiText.Format($"检测到 {count} 个工坊 ID");
            PasteHintActionButton.Content = UiText.Get("转到批量链接");
        }
        PasteHintBanner.Visibility = Visibility.Visible;
        UpdateBreadcrumbRowVisibility();
    }

    private void PasteHintActionButton_Click(object sender, RoutedEventArgs e) =>
        _ = TryHandleDirectPasteAction();

    private bool TryHandleDirectPasteAction()
    {
        if (_lastDetectedPasteTarget == "batch")
        {
            BatchLinksInput.Text = SearchInput.Text;
            SwitchTab(WorkshopBrowserTab.BatchLinks);
            return true;
        }
        if (_lastDetectedPasteTarget == "single" && _lastDetectedPasteId != 0)
        {
            ulong targetId = _lastDetectedPasteId;
            if (_lastDetectedPasteIsCollection)
                OpenCollectionView(targetId, null);
            else
                _ = OpenDetailByIdAsync(targetId);
            return true;
        }
        return false;
    }

    private void SortCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || IsClosingOrHidden) return;
        if (SortCombo.SelectedItem is SortOption option)
        {
            _currentSort = option.Sort;
            _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
        }
    }

    private void HideInstalledToggle_Click(object sender, RoutedEventArgs e)
    {
        _hideLocallyInstalled = HideInstalledToggle.IsChecked == true;
        RefreshWorkshopPresetBar();
        RebuildVisibleItems();
    }

    private void PrivacyBlurToggle_Click(object sender, RoutedEventArgs e)
    {
        if (IsClosingOrHidden) return;
        _maskSensitive = PrivacyBlurToggle.IsChecked == true;
        var affected = _rawPageItems.Where(i => i.Item.Rating != WallpaperContentRating.Everyone)
            .Select(i => i.Id).ToHashSet();
        if (_maskSensitive) DetachPreviewElements(affected);
        foreach (var holder in _realizedCards)
        {
            if (!holder.Root.IsLoaded || holder.BoundItem is not { } item || !affected.Contains(item.Id)) continue;
            ApplyCardStateVisuals(holder, item);
            if (!_maskSensitive) StartCardPreview(holder, item);
        }
        if (_activeDetailItem is { } detail)
            ShowDetailMedia(detail);
        if (_maskSensitive) PurgePreviewEntries(affected);
    }

    private void OnSearchDebounceTimerTick(object? sender, object e)
    {
        CancelDebouncedSearch();
        if (!_isClosed && !_isHidden && _lastDetectedPasteTarget is null)
            _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: false);
    }

    private void ScheduleDebouncedSearch()
    {
        if (_searchDebounceTimer is null)
        {
            _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(SearchDebounceMs) };
            _searchDebounceTimer.Tick += OnSearchDebounceTimerTick;
        }
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private void CancelDebouncedSearch() => _searchDebounceTimer?.Stop();

    private void DisposeDebouncedSearch()
    {
        if (_searchDebounceTimer is null) return;
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Tick -= OnSearchDebounceTimerTick;
        _searchDebounceTimer = null;
    }

    private void PushAndExecuteInitialBrowse()
    {
        var initial = BuildCurrentQuery(page: 1);
        _ = ExecuteBrowseAsync(initial, pushHistory: true);
    }

    private WorkshopSearchQuery BuildCurrentQuery(uint page)
    {
        string raw = SearchInput.Text?.Trim() ?? "";
        var (searchTerms, excludedTerms) = ParseSearchAndExcludedTerms(raw);

        return new WorkshopSearchQuery
        {
            SearchText = searchTerms,
            ExcludedTerms = excludedTerms,
            RequiredTags = _includedTags.ToArray(),
            ExcludedTags = _excludedTags.ToArray(),
            WallpaperTypes = _selectedTypes.ToArray(),
            Resolution = BuildResolutionFilter(),
            RatingFilter = _ratingFilter,
            FileSize = BuildFileSizeFilter(),
            Sort = _currentSort,
            TrendDays = _selectedTrendDays,
            CreatedRange = BuildCreatedDateRange(),
            UpdatedRange = BuildUpdatedDateRange(),
            Mode = _currentMode,
            AuthorSteamId = _currentAuthorSteamId,
            CollectionId = _currentCollectionId,
            Page = Math.Max(1u, page),
            HideLocallyInstalled = _hideLocallyInstalled,
            IncludeChildren = _currentMode == WorkshopBrowseMode.CollectionChildren
        };
    }

    private static (string Terms, string[] Excluded) ParseSearchAndExcludedTerms(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return ("", []);
        // In a union each exclusion belongs to its own branch.
        if (SearchSyntax.Branches(raw, 2).Count > 1) return (raw, []);
        return WorkshopInputParser.ParseSearchTerms(raw);
    }

    private async Task ExecuteBrowseAsync(WorkshopSearchQuery query, bool pushHistory, double restoreScrollOffset = 0)
    {
        if (IsClosingOrHidden) return;
        int epoch = Interlocked.Increment(ref _requestEpoch);
        int hideEpoch = Volatile.Read(ref _hideEpoch);
        CancelActiveSearch();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        _searchCts = cts;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));

        // History and presets can narrow the rating independently of the rail.
        if (_activeDetailItem is { } open && !_ratingFilter.Allows(open.Item.Rating)) CloseDetailDrawer();
        if (_rawPageItems.Any(i => !_ratingFilter.Allows(i.Item.Rating)))
            SetRatingFilterImmediate(_ratingFilter);

        if (pushHistory)
            PushHistoryEntry(BuildBreadcrumbLabel(query), query);

        RenderBreadcrumbTrail();
        RenderContextHeader(null);
        RenderActiveFilterChips();
        RefreshWorkshopPresetBar();
        foreach (var (tag, chip) in _detailTagButtons) PaintTag(chip, tag);
        ResetCoverFailureTracking();
        ClearErrorEmptyState();
        ClearEmptyStateAliasRescue();
        RenderSmartAliasStrip();
        SetSearchBusy(true);
        EmptyOpenBrowserButton.Visibility = Visibility.Collapsed;

        try
        {
            // Clear cross-page selections ONLY when the user starts a genuinely new search term
            string normalizedSearch = (query.SearchText ?? "").Trim();
            if (!string.Equals(_lastSearchTextForSelection, normalizedSearch, StringComparison.Ordinal))
            {
                _lastSearchTextForSelection = normalizedSearch;
                if (_selectedItems.Count > 0)
                {
                    _selectedItems.Clear();
                    UpdateSelectionSummary();
                }
            }

            if (query.Mode == WorkshopBrowseMode.Items && normalizedSearch.Length > 0)
            {
                if (_aliasResolvedForQuery != normalizedSearch)
                    OnSearchTextChangedForAliases(SearchInput.Text);
                int aliasEpoch = _aliasRequestEpoch;
                await _pendingLocalLookup.WaitAsync(timeoutCts.Token);
                if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || cts.IsCancellationRequested || epoch != _requestEpoch || aliasEpoch != _aliasRequestEpoch) return;
            }

            string querySig = BuildQuerySignature(query);
            if (!string.Equals(_lastQuerySignature, querySig, StringComparison.Ordinal))
            {
                _lastQuerySignature = querySig;
                _submittedTerms = null;
                _aliasHistory.Clear();
                _cursorByPage.Clear();
            }

            if (query.NormalizedPage == 1) _submittedTerms = null;

            if (pushHistory && !string.IsNullOrWhiteSpace(query.SearchText))
                _presetsStore?.RecordRecentSearch(WorkshopSsrParser.BuildCombinedSearchText(query.SearchText, query.ExcludedTerms), query.Mode);

            var effectiveQuery = query;
            if (_hasSavedApiKey && query.Mode is WorkshopBrowseMode.Items or WorkshopBrowseMode.Collections)
            {
                string? apiKey = WorkshopApiKeyVault.LoadApiKey(LocalDataPaths.ProfileDirectory);
                if (string.IsNullOrWhiteSpace(apiKey))
                {
                    _hasSavedApiKey = false;
                    UpdateApiKeyStatusUi();
                }
                else
                {
                    string cursor = query.NormalizedPage > 1
                        && _cursorByPage.TryGetValue(query.NormalizedPage, out string? savedCursor)
                        ? savedCursor
                        : "*";
                    effectiveQuery = query with
                    {
                        Cursor = cursor,
                        ApiKeyOptions = new WorkshopApiKeyOptions(WorkshopApiKeyMode.UserProvidedOptional, apiKey)
                    };
                }
            }

            _lastMultiAliasPage = null;
            WorkshopBrowsePage page;
            if (effectiveQuery.Mode == WorkshopBrowseMode.Items
                && TryGetActiveMultiAliasTerms(effectiveQuery.SearchText, out var activeMultiTerms))
            {
                page = await ExecuteMultiAliasBrowseAsync(effectiveQuery, activeMultiTerms, timeoutCts.Token);
            }
            else
            {
                page = effectiveQuery.Mode switch
                {
                    WorkshopBrowseMode.Collections => await _options.Gateway.BrowseCollectionsAsync(effectiveQuery, timeoutCts.Token),
                    WorkshopBrowseMode.CollectionChildren when effectiveQuery.CollectionId != 0 =>
                        await _options.Gateway.GetCollectionChildrenAsync(effectiveQuery.CollectionId, effectiveQuery.NormalizedPage, effectiveQuery.RatingFilter, timeoutCts.Token),
                    WorkshopBrowseMode.AuthorPublished when effectiveQuery.AuthorSteamId != 0 =>
                        await _options.Gateway.GetAuthorPublishedAsync(effectiveQuery.AuthorSteamId, effectiveQuery, timeoutCts.Token),
                    _ => await _options.Gateway.BrowseAsync(effectiveQuery, timeoutCts.Token)
                };
            }

            if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || cts.IsCancellationRequested || epoch != _requestEpoch) return;

            if (!string.IsNullOrWhiteSpace(page.NextCursor))
                _cursorByPage[page.Page + 1u] = page.NextCursor;

            _currentPageData = page;
            _rawPageItems = page.Items.Where(i => _ratingFilter.Allows(i.Item.Rating)).ToList();
            RebuildVisibleItems();
            ApplyMultiAliasStatusSummary(_lastMultiAliasPage);
            if (query.Mode == WorkshopBrowseMode.CollectionChildren && _currentCollectionTitle is null)
                _ = ResolveCollectionNameAsync(query.CollectionId, epoch, cts.Token);

            if (restoreScrollOffset > 0)
            {
                try
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (!IsClosingOrHidden && Volatile.Read(ref _hideEpoch) == hideEpoch && Root.IsLoaded && epoch == _requestEpoch)
                        {
                            try { CardsScrollViewer.ChangeView(null, restoreScrollOffset, null, disableAnimation: true); }
                            catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
                        }
                    });
                }
                catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
            }
            else
            {
                CardsScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || IsClosingOrHidden || epoch != _requestEpoch) { }
        catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex) && (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch)) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!IsClosingOrHidden && Volatile.Read(ref _hideEpoch) == hideEpoch && epoch == _requestEpoch)
            {
                _currentPageData = null;
                _rawPageItems.Clear();
                _visibleItems.Clear();
                bool userCanceled = cts.IsCancellationRequested && !timeoutCts.IsCancellationRequested;
                var diag = WorkshopDiagnostics.Classify(ex, hasUserApiKey: _hasSavedApiKey, isUserCanceled: userCanceled);
                ClearEmptyStateAliasRescue();
                ShowErrorEmptyState(diag, () => ExecuteBrowseAsync(query, pushHistory: false));
                BackendBadgeText.Text = diag.CodeChipText;
                BackendBadgeBorder.Visibility = Visibility.Visible;
                ResultSummaryText.Text = "";
            }
        }
        finally
        {
            if (ReferenceEquals(_searchCts, cts))
            {
                _searchCts = null;
                try { cts.Dispose(); } catch (ObjectDisposedException) { }
            }
            if (epoch == _requestEpoch && !IsClosingOrHidden && Volatile.Read(ref _hideEpoch) == hideEpoch)
            {
                try { SetSearchBusy(false); }
                catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
            }
        }
    }

    private async Task RunWebOnlyRetryAsync()
    {
        if (IsClosingOrHidden || _options.RetryWebOnlyAsync is not { } webRetry) return;
        var query = BuildCurrentQuery(page: 1);
        int epoch = Interlocked.Increment(ref _requestEpoch);
        int hideEpoch = Volatile.Read(ref _hideEpoch);
        CancelActiveSearch();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        _searchCts = cts;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));

        ResetCoverFailureTracking();
        ClearErrorEmptyState();
        ClearEmptyStateAliasRescue();
        SetSearchBusy(true);
        try
        {
            var page = await webRetry(query, timeoutCts.Token);
            if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || cts.IsCancellationRequested || epoch != _requestEpoch) return;
            _currentPageData = page;
            _rawPageItems = page.Items.Where(i => _ratingFilter.Allows(i.Item.Rating)).ToList();
            RebuildVisibleItems();
            UpdateStatusAndPagination(page);
            CardsScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || IsClosingOrHidden || epoch != _requestEpoch) { }
        catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex) && (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch)) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!IsClosingOrHidden && Volatile.Read(ref _hideEpoch) == hideEpoch && epoch == _requestEpoch)
            {
                _currentPageData = null;
                _rawPageItems.Clear();
                _visibleItems.Clear();
                var diag = WorkshopDiagnostics.Classify(ex, hasUserApiKey: _hasSavedApiKey);
                ClearEmptyStateAliasRescue();
                ShowErrorEmptyState(diag, RunWebOnlyRetryAsync);
                BackendBadgeText.Text = diag.CodeChipText;
                BackendBadgeBorder.Visibility = Visibility.Visible;
                ResultSummaryText.Text = "";
            }
        }
        finally
        {
            if (ReferenceEquals(_searchCts, cts))
            {
                _searchCts = null;
                try { cts.Dispose(); } catch (ObjectDisposedException) { }
            }
            if (epoch == _requestEpoch && !IsClosingOrHidden && Volatile.Read(ref _hideEpoch) == hideEpoch)
            {
                try { SetSearchBusy(false); }
                catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
            }
        }
    }

    private void PushHistoryEntry(string label, WorkshopSearchQuery query)
    {
        if (_historyIndex >= 0 && _historyIndex < _history.Count)
        {
            var current = _history[_historyIndex];
            _history[_historyIndex] = current with { ScrollOffset = CardsScrollViewer.VerticalOffset };
            bool sameContext = current.Mode == query.Mode
                && current.Query.AuthorSteamId == query.AuthorSteamId
                && current.Query.CollectionId == query.CollectionId
                && string.Equals(current.Query.SearchText, query.SearchText, StringComparison.Ordinal);
            if (sameContext)
            {
                _history[_historyIndex] = new BreadcrumbEntry(query.Mode, label, query, 0, ContextName);
                UpdateNavButtons();
                return;
            }
        }
        if (_historyIndex < _history.Count - 1)
            _history.RemoveRange(_historyIndex + 1, _history.Count - _historyIndex - 1);

        _history.Add(new BreadcrumbEntry(query.Mode, label, query, 0, ContextName));
        if (_history.Count > 24)
            _history.RemoveAt(0);
        _historyIndex = _history.Count - 1;
        UpdateNavButtons();
    }

    private void NavigateHistory(int delta)
    {
        int next = _historyIndex + delta;
        if (next < 0 || next >= _history.Count) return;

        if (_historyIndex >= 0 && _historyIndex < _history.Count)
            _history[_historyIndex] = _history[_historyIndex] with { ScrollOffset = CardsScrollViewer.VerticalOffset };

        _historyIndex = next;
        var entry = _history[next];
        ApplyQueryStateToUi(entry.Query, preserveStricterRating: true);
        _currentAuthorName = entry.Mode == WorkshopBrowseMode.AuthorPublished ? entry.ContextName : null;
        _currentCollectionTitle = entry.Mode == WorkshopBrowseMode.CollectionChildren ? entry.ContextName : null;
        OnSearchTextChangedForAliases(SearchInput.Text, resetMultiAlias: true);
        UpdateNavButtons();
        _ = ExecuteBrowseAsync(BuildCurrentQuery(entry.Query.NormalizedPage), pushHistory: false, entry.ScrollOffset);
    }

    private void UpdateNavButtons()
    {
        NavBackButton.IsEnabled = _historyIndex > 0;
        NavForwardButton.IsEnabled = _historyIndex >= 0 && _historyIndex < _history.Count - 1;
    }

    private static readonly Regex UnsafeMetadata = new(
        @"[\\\p{Cc}\p{Cf}]|(?:^|\s)(?:/|[a-z]:)|://|[0-9]{16,}|[a-z0-9_-]{32,}|(?:token|key|secret|password)\s*[:=]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    private static string? DisplayName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 256 || UnsafeMetadata.IsMatch(raw)) return null;
        return raw.Trim();
    }

    private string? FriendlyAuthor(WorkshopBrowseItem item)
    {
        if (DisplayName(item.CreatorName) is { } direct) return direct;
        if (item.OwnerSteamId == 0) return null;
        if (DisplayName(_options.GetCachedAuthorName?.Invoke(item.OwnerSteamId)) is { } vmCached) return vmCached;
        if (SteamWorkshopCatalog.TryGetCachedAuthorName(item.OwnerSteamId, out string? catCached)
            && DisplayName(catCached) is { } cleanCat)
            return cleanCat;
        return null;
    }

    private string? ContextName => _currentMode switch
    {
        WorkshopBrowseMode.AuthorPublished => DisplayName(_currentAuthorName) ?? DisplayName(_options.GetCachedAuthorName?.Invoke(_currentAuthorSteamId)),
        WorkshopBrowseMode.CollectionChildren => DisplayName(_currentCollectionTitle),
        _ => null
    };

    private string BuildBreadcrumbLabel(WorkshopSearchQuery query) => query.Mode switch
    {
        WorkshopBrowseMode.AuthorPublished => ContextName is { } author
            ? UiText.Format($"作者：{author}") : UiText.Get("作者主页"),
        WorkshopBrowseMode.CollectionChildren => ContextName is { } title
            ? UiText.Format($"合集：{title}") : UiText.Get("合集"),
        WorkshopBrowseMode.Collections => UiText.Get("合集浏览"),
        _ => DisplayName(query.SearchText) ?? UiText.Get("工坊探索")
    };

    private void RenderContextHeader(WorkshopBrowsePage? page)
    {
        bool author = _currentMode == WorkshopBrowseMode.AuthorPublished;
        if (!author && _currentMode != WorkshopBrowseMode.CollectionChildren)
        {
            ContextHeader.Visibility = Visibility.Collapsed;
            return;
        }

        if (author && page is not null && ContextName is null)
            _currentAuthorName = DisplayName(page.Items.FirstOrDefault(i => i.OwnerSteamId == _currentAuthorSteamId)?.CreatorName);

        string kind = author ? UiText.Get("作者主页") : UiText.Get("合集");
        string? name = ContextName;
        ContextIcon.Glyph = author ? "\uE77B" : "\uE8B7";
        ContextTitle.Text = name ?? kind;
        ContextCaption.Text = page is null ? UiText.Get("创意工坊浏览")
            : (name is null ? "" : kind + "   ·   ") + UiText.Format($"共 {page.TotalMatching:N0} 项");
        ContextBack.IsEnabled = NavBackButton.IsEnabled;
        if (ContextHeader.Visibility != Visibility.Visible) SlideIn(ContextHeader, 0, -5);
        ContextHeader.Visibility = Visibility.Visible;

        if (name is not null && _historyIndex >= 0 && _history[_historyIndex] is { } entry
            && entry.Mode == _currentMode && entry.Query.CollectionId == _currentCollectionId
            && entry.Query.AuthorSteamId == _currentAuthorSteamId && entry.ContextName != name)
        {
            _history[_historyIndex] = entry with { ContextName = name, Label = BuildBreadcrumbLabel(entry.Query) };
            RenderBreadcrumbTrail();
        }
    }

    private async Task ResolveCollectionNameAsync(ulong id, int epoch, CancellationToken token)
    {
        try
        {
            var parent = await _options.Gateway.GetItemDetailAsync(id, false, false, false, token);
            if (IsClosingOrHidden || !Root.IsLoaded || token.IsCancellationRequested || epoch != _requestEpoch
                || _currentCollectionId != id || parent?.Id != id) return;
            _currentCollectionTitle = DisplayName(parent.Title);
            RenderContextHeader(_currentPageData);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Optional metadata. The child page remains usable with a generic heading.
        }
    }

    private void UpdateBreadcrumbRowVisibility()
    {
        bool showTrail = _currentMode is WorkshopBrowseMode.AuthorPublished or WorkshopBrowseMode.CollectionChildren;
        BreadcrumbTrailHost.Visibility = showTrail ? Visibility.Visible : Visibility.Collapsed;
        BreadcrumbRow.Visibility = showTrail || PasteHintBanner.Visibility == Visibility.Visible
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void RenderBreadcrumbTrail()
    {
        BreadcrumbTrailHost.Children.Clear();
        bool showTrail = _currentMode is WorkshopBrowseMode.AuthorPublished or WorkshopBrowseMode.CollectionChildren;
        if (!showTrail)
        {
            UpdateBreadcrumbRowVisibility();
            return;
        }

        // Always render exactly one root crumb followed by the active author/collection crumb (never duplicate roots).
        var rootBtn = new Button
        {
            Content = new TextBlock { Text = UiText.Get("工坊探索"), MaxWidth = 140, TextTrimming = TextTrimming.CharacterEllipsis },
            Height = 22,
            Padding = new Thickness(7, 0, 7, 0),
            CornerRadius = new CornerRadius(5),
            FontSize = 12,
            Background = _transparentBrush,
            Foreground = _textSecondaryBrush,
            BorderThickness = new Thickness(0)
        };
        rootBtn.Click += (_, _) =>
        {
            for (int i = _historyIndex - 1; i >= 0; i--)
            {
                if (_history[i].Mode is WorkshopBrowseMode.Items or WorkshopBrowseMode.Collections)
                {
                    NavigateHistory(i - _historyIndex);
                    return;
                }
            }
            _currentMode = WorkshopBrowseMode.Items;
            _currentAuthorSteamId = 0;
            _currentAuthorName = null;
            _currentCollectionId = 0;
            _currentCollectionTitle = null;
            _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
        };
        BreadcrumbTrailHost.Children.Add(rootBtn);
        BreadcrumbTrailHost.Children.Add(new TextBlock
        {
            Text = "›",
            FontSize = 12,
            Foreground = _textSecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        var childLabel = BuildBreadcrumbLabel(BuildCurrentQuery(page: 1));
        BreadcrumbTrailHost.Children.Add(new Border
        {
            Height = 22,
            Padding = new Thickness(7, 0, 7, 0),
            CornerRadius = new CornerRadius(5),
            Background = _tabActiveBgBrush,
            Child = new TextBlock
            {
                Text = childLabel,
                MaxWidth = 220,
                FontSize = 12,
                Foreground = _textPrimaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            }
        });
        UpdateBreadcrumbRowVisibility();
    }

    internal void OpenAuthorView(ulong authorSteamId, string? authorName)
    {
        if (authorSteamId == 0) return;
        if (_detailDrawerOpen) CloseDetailDrawer();
        _currentMode = WorkshopBrowseMode.AuthorPublished;
        _currentAuthorSteamId = authorSteamId;
        _currentAuthorName = DisplayName(authorName) ?? DisplayName(_options.GetCachedAuthorName?.Invoke(authorSteamId));
        _currentCollectionId = 0;
        _currentCollectionTitle = null;
        SwitchTab(WorkshopBrowserTab.Explore);
        _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
    }

    internal void OpenCollectionView(ulong collectionId, string? collectionTitle)
    {
        if (collectionId == 0) return;
        if (_detailDrawerOpen) CloseDetailDrawer();
        _currentMode = WorkshopBrowseMode.CollectionChildren;
        _currentCollectionId = collectionId;
        _currentCollectionTitle = DisplayName(collectionTitle);
        _currentAuthorSteamId = 0;
        _currentAuthorName = null;
        SwitchTab(WorkshopBrowserTab.Explore);
        _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
    }

    private void SetSearchBusy(bool busy)
    {
        _isSearching = busy;
        if (busy) EmptyStatePanel.Visibility = Visibility.Collapsed;
        SearchProgress.IsIndeterminate = busy;
        SearchProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        SearchBusyRing.IsActive = busy;
        SearchBusyRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CancelActiveSearch()
    {
        if (_searchCts is null) return;
        try { _searchCts.Cancel(); } catch (ObjectDisposedException) { }
        _searchCts.Dispose();
        _searchCts = null;
    }

    private void ShowEmptyState(string title, string subtitle, bool showBrowserFallback)
    {
        EmptyStateTitle.Text = title;
        EmptyStateSubtitle.Text = subtitle;
        EmptyStatePanel.Visibility = Visibility.Visible;
        CardsScrollViewer.Visibility = Visibility.Collapsed;
        EmptyOpenBrowserButton.Visibility = showBrowserFallback ? Visibility.Visible : Visibility.Collapsed;
        UpdateEmptyStateAliasRescue();
    }

    private void EmptyResetFiltersButton_Click(object sender, RoutedEventArgs e)
    {
        ResetAllFiltersSafe();
        OnSearchTextChangedForAliases(SearchInput.Text, resetMultiAlias: true);
        _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
    }

    private string BuildQuerySignature(WorkshopSearchQuery q) => string.Join("|",
        q.Mode,
        q.SearchText,
        _autoAliases,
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
        q.CollectionId);

    private string FormatFriendlyError(Exception ex) =>
        WorkshopDiagnostics.Classify(ex, hasUserApiKey: _hasSavedApiKey).FormatCompactLine();

    private void EmptyOpenBrowserButton_Click(object sender, RoutedEventArgs e)
    {
        string q = Uri.EscapeDataString(SearchInput.Text?.Trim() ?? "");
        string url = $"https://steamcommunity.com/workshop/browse/?appid=431960&searchtext={q}";
        _ = Launcher.LaunchUriAsync(new Uri(url));
    }
}
