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
        WindowMaterialHelper.ApplyWindowAppUserModelId(WinRT.Interop.WindowNative.GetWindowHandle(this), null);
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
        string raw = SearchInput.Text ?? "";
        if (raw.StartsWith('@'))
        {
            string prefill = raw.Length > 1 ? raw[1..].TrimStart() : "";
            _suppressUiEvents = true;
            try { SearchInput.Text = ""; }
            finally { _suppressUiEvents = false; }
            CancelDebouncedSearch();
            OpenCreatorPicker(prefill);
            return;
        }
        UpdateSmartPasteDetection(raw);
        ScheduleDebouncedAliasResolution(raw);
        ScheduleDebouncedSearch();
    }

    private void SearchInput_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || IsClosingOrHidden) return;
        e.Handled = true;
        CancelDebouncedSearch();
        CancelLocalAliasDebounce();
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
        CancelLocalAliasDebounce();
        if (!TryHandleDirectPasteAction())
        {
            if (!string.Equals(_aliasResolvedForQuery, ParseSearchAndExcludedTerms(SearchInput.Text?.Trim() ?? "").Terms, StringComparison.Ordinal))
                OnSearchTextChangedForAliases(SearchInput.Text, resetMultiAlias: false);
            _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
        }
    }

    private static bool MayContainWorkshopIdOrUrl(string raw)
    {
        for (int i = 0; i < raw.Length; i++)
        {
            if (char.IsAsciiDigit(raw[i]))
                return true;
        }
        return raw.Contains("steam", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("workshop:", StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateSmartPasteDetection(string raw)
    {
        _lastDetectedPasteTarget = null;
        _lastDetectedPasteId = 0;
        _lastDetectedPasteIsCollection = false;
        _lastDetectedProfilePaste = null;
        PasteHintSecondaryActionButton.Visibility = Visibility.Collapsed;

        if (string.IsNullOrWhiteSpace(raw) || !MayContainWorkshopIdOrUrl(raw))
        {
            if (PasteHintBanner.Visibility != Visibility.Collapsed)
            {
                PasteHintBanner.Visibility = Visibility.Collapsed;
                UpdateBreadcrumbRowVisibility();
            }
            return;
        }

        if (WorkshopCreatorInputParser.TryDetectProfileUrl(raw, out var profilePaste))
        {
            _lastDetectedProfilePaste = profilePaste;
            _lastDetectedPasteTarget = "profile";
            PasteHintText.Text = UiText.Get("识别到 Steam 作者主页");
            PasteHintActionButton.Content = UiText.Get("加入作者筛选");
            PasteHintSecondaryActionButton.Content = UiText.Get("进入作者页");
            PasteHintSecondaryActionButton.Visibility = Visibility.Visible;
            PasteHintBanner.Visibility = Visibility.Visible;
            UpdateBreadcrumbRowVisibility();
            return;
        }

        var parsed = WorkshopSubscriptions.ParseWorkshopIds(raw);
        if (parsed.Ids.Length == 0)
        {
            if (PasteHintBanner.Visibility != Visibility.Collapsed)
            {
                PasteHintBanner.Visibility = Visibility.Collapsed;
                UpdateBreadcrumbRowVisibility();
            }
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

    private void PasteHintSecondaryActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastDetectedProfilePaste is { } prof)
            _ = HandleProfilePasteAsync(prof, addToScopeOnly: false);
    }

    private async Task HandleProfilePasteAsync(WorkshopCreatorInput prof, bool addToScopeOnly)
    {
        ulong id = prof.SteamId64;
        string? name = null;
        if (id == 0 && !string.IsNullOrWhiteSpace(prof.Vanity))
        {
            var resolved = await SteamWorkshopCatalog.ResolveVanityAsync(prof.Vanity, _windowCts.Token);
            if (IsClosingOrHidden) return;
            id = resolved.SteamId64;
            name = resolved.Persona ?? prof.Vanity;
        }
        if (id == 0)
        {
            _options.ShowToast?.Invoke(UiText.Get("按作者搜索"), UiText.Get("未找到"));
            return;
        }
        _suppressUiEvents = true;
        try { SearchInput.Text = ""; }
        finally { _suppressUiEvents = false; }
        PasteHintBanner.Visibility = Visibility.Collapsed;
        UpdateBreadcrumbRowVisibility();
        if (addToScopeOnly)
            AddScopedCreator(id, name, executeImmediately: true);
        else
            OpenAuthorView(id, name);
    }

    private bool TryHandleDirectPasteAction()
    {
        if (_lastDetectedPasteTarget == "profile" && _lastDetectedProfilePaste is { } prof)
        {
            _ = HandleProfilePasteAsync(prof, addToScopeOnly: true);
            return true;
        }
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
            bool inCreator = _scopedCreators.Count > 0 || _currentMode is WorkshopBrowseMode.AuthorPublished or WorkshopBrowseMode.MultiAuthor;
            if (inCreator && WorkshopCreatorQueryPlanner.IsTrendSort(option.Sort))
            {
                _currentSort = WorkshopBrowseSort.MostRecent;
                SelectSortOptionInCombo(_currentSort);
                _options.ShowToast?.Invoke(UiText.Get("排序方式"), UiText.Get("作者作品不支持趋势排序"));
            }
            else
            {
                _currentSort = option.Sort;
            }
            _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
        }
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

        ulong[] authorIds = _scopedCreators.Count > 0
            ? _scopedCreators.Select(static c => c.SteamId64).ToArray()
            : [];
        var effectiveMode = _currentMode;
        ulong singleAuthorId = _currentAuthorSteamId;

        if (effectiveMode is not WorkshopBrowseMode.CollectionChildren and not WorkshopBrowseMode.Collections)
        {
            if (effectiveMode == WorkshopBrowseMode.AuthorPublished && singleAuthorId != 0)
            {
                // Preserve explicit single-author drill-in or OpenAuthorView(Y) target even if scope holds another author.
            }
            else if (authorIds.Length >= 2)
            {
                effectiveMode = WorkshopBrowseMode.MultiAuthor;
                singleAuthorId = 0;
            }
            else if (authorIds.Length == 1)
            {
                effectiveMode = WorkshopBrowseMode.AuthorPublished;
                singleAuthorId = authorIds[0];
            }
        }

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
            UpdatedRange = null,
            Mode = effectiveMode,
            AuthorSteamId = singleAuthorId,
            AuthorSteamIds = effectiveMode == WorkshopBrowseMode.MultiAuthor ? authorIds : (singleAuthorId != 0 ? [singleAuthorId] : []),
            CollectionId = _currentCollectionId,
            Page = Math.Max(1u, page),
            HideLocallyInstalled = _hideLocallyInstalled,
            IncludeChildren = effectiveMode == WorkshopBrowseMode.CollectionChildren
        };
    }

    private static (string Terms, string[] Excluded) ParseSearchAndExcludedTerms(string raw) =>
        WorkshopBrowseSessionHelper.ParseSearchAndExcludedTerms(raw);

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

            if (query.Mode is WorkshopBrowseMode.Items or WorkshopBrowseMode.AuthorPublished or WorkshopBrowseMode.MultiAuthor
                && normalizedSearch.Length > 0)
            {
                if (_aliasResolvedForQuery != normalizedSearch)
                    OnSearchTextChangedForAliases(SearchInput.Text);
                int aliasEpoch = _aliasRequestEpoch;
                await _pendingLocalLookup.WaitAsync(timeoutCts.Token);
                if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || cts.IsCancellationRequested || epoch != _requestEpoch || aliasEpoch != _aliasRequestEpoch) return;
            }

            if (query.Mode == WorkshopBrowseMode.MultiAuthor && _scopedCreators.Count >= 2)
            {
                await ExecuteMultiCreatorBrowseAsync(query, epoch, hideEpoch, cts.Token, timeoutCts.Token, restoreScrollOffset);
                return;
            }

            CreatorShelvesScroll.Visibility = Visibility.Collapsed;
            AliasTrimmedBadge.Visibility = Visibility.Collapsed;

            string querySig = BuildQuerySignature(query);
            if (!string.Equals(_lastQuerySignature, querySig, StringComparison.Ordinal))
            {
                _lastQuerySignature = querySig;
                _submittedTerms = null;
                _aliasHistory.Clear();
                _cursorByPage.Clear();
            }

            if (query.NormalizedPage == 1) _submittedTerms = null;

            if (pushHistory && !string.IsNullOrWhiteSpace(query.SearchText) && _presetsStore is { } presetsStore)
            {
                string combined = WorkshopSsrParser.BuildCombinedSearchText(query.SearchText, query.ExcludedTerms);
                var mode = query.Mode;
                // Offload recent-search JSON persistence off the UI thread (zero synchronous disk write on search).
                _ = Task.Run(() =>
                {
                    try { presetsStore.RecordRecentSearch(combined, mode); }
                    catch (Exception ex) when (ex is not OutOfMemoryException) { }
                });
            }

            var effectiveQuery = query;
            if (_hasSavedApiKey && query.Mode is WorkshopBrowseMode.Items or WorkshopBrowseMode.Collections)
            {
                string? apiKey;
                if (_apiKeyLoaded)
                {
                    apiKey = _cachedApiKey;
                }
                else
                {
                    string profileDir = LocalDataPaths.ProfileDirectory;
                    apiKey = await Task.Run(() => WorkshopApiKeyVault.LoadApiKey(profileDir), timeoutCts.Token);
                    if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || cts.IsCancellationRequested || epoch != _requestEpoch) return;
                    _cachedApiKey = apiKey;
                    _apiKeyLoaded = true;
                }

                if (string.IsNullOrWhiteSpace(apiKey))
                {
                    _hasSavedApiKey = false;
                    UpdateApiKeyStatusUi();
                }
                else
                {
                    effectiveQuery = WorkshopBrowseSessionHelper.ApplySavedApiKeyCursor(query, apiKey, _cursorByPage);
                }
            }

            _lastMultiAliasPage = null;
            IReadOnlyList<string>? activeMultiTerms = null;
            if (effectiveQuery.Mode == WorkshopBrowseMode.Items
                && TryGetActiveMultiAliasTerms(effectiveQuery.SearchText, out var resolvedMulti))
            {
                activeMultiTerms = resolvedMulti;
            }

            bool IsRequestStale() =>
                IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || cts.IsCancellationRequested || epoch != _requestEpoch;

            var outcome = await WorkshopBrowseSessionHelper.ExecuteBrowsePageAsync(
                _options.Gateway,
                effectiveQuery,
                activeMultiTerms,
                GetOrCreateMultiAliasCoordinator,
                _aliasHistory,
                _cursorByPage,
                IsRequestStale,
                () => _ratingFilter,
                _hasSavedApiKey,
                cts.Token,
                timeoutCts.Token,
                executeMultiAliasAsync: (q, terms, token) => ExecuteMultiAliasBrowseAsync(q, terms, token));

            if (outcome.IsStale || IsRequestStale()) return;

            if (outcome.Diagnostic is { } diag)
            {
                _currentPageData = null;
                _rawPageItems.Clear();
                ClearVisibleItems();
                ClearEmptyStateAliasRescue();
                ShowErrorEmptyState(diag, () => ExecuteBrowseAsync(query, pushHistory: false));
                BackendBadgeText.Text = diag.CodeChipText;
                BackendBadgeBorder.Visibility = Visibility.Visible;
                ResultSummaryText.Text = "";
                return;
            }

            _currentPageData = outcome.Page;
            _lastMultiAliasPage = outcome.MultiAliasPage;
            _rawPageItems = outcome.RatingFilteredItems ?? [];
            // §1.1: Scroll to 0 BEFORE RebuildVisibleItems(forceReset: true) so scroll anchoring never pins stale cards.
            if (restoreScrollOffset <= 0)
                CardsScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
            RebuildVisibleItems(forceReset: true);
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
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || IsClosingOrHidden || epoch != _requestEpoch) { }
        catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex) && (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch)) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!IsClosingOrHidden && Volatile.Read(ref _hideEpoch) == hideEpoch && epoch == _requestEpoch)
            {
                _currentPageData = null;
                _rawPageItems.Clear();
                ClearVisibleItems();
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
            CardsScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
            RebuildVisibleItems(forceReset: true);
            UpdateStatusAndPagination(page);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || IsClosingOrHidden || epoch != _requestEpoch) { }
        catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex) && (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch)) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!IsClosingOrHidden && Volatile.Read(ref _hideEpoch) == hideEpoch && epoch == _requestEpoch)
            {
                _currentPageData = null;
                _rawPageItems.Clear();
                ClearVisibleItems();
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
        double offset = (_currentMode == WorkshopBrowseMode.MultiAuthor && _creatorViewMode == WorkshopCreatorViewMode.Folders)
            ? CreatorShelvesScroll.VerticalOffset
            : CardsScrollViewer.VerticalOffset;
        _history.Push(label, query, ContextName, offset);
        UpdateNavButtons();
    }

    private void NavigateHistory(int delta)
    {
        double offset = (_currentMode == WorkshopBrowseMode.MultiAuthor && _creatorViewMode == WorkshopCreatorViewMode.Folders)
            ? CreatorShelvesScroll.VerticalOffset
            : CardsScrollViewer.VerticalOffset;
        if (!_history.TryNavigate(delta, offset, out var entry)) return;

        ApplyQueryStateToUi(entry.Query, preserveStricterRating: true);
        _currentAuthorName = entry.Mode == WorkshopBrowseMode.AuthorPublished ? entry.ContextName : null;
        _currentCollectionTitle = entry.Mode == WorkshopBrowseMode.CollectionChildren ? entry.ContextName : null;
        OnSearchTextChangedForAliases(SearchInput.Text, resetMultiAlias: true);
        UpdateNavButtons();
        _ = ExecuteBrowseAsync(BuildCurrentQuery(entry.Query.NormalizedPage), pushHistory: false, entry.ScrollOffset);
    }

    private void UpdateNavButtons()
    {
        NavBackButton.IsEnabled = _history.CanGoBack;
        NavForwardButton.IsEnabled = _history.CanGoForward;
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
        WorkshopBrowseMode.MultiAuthor => UiText.Format($"多作者（{Math.Max(_scopedCreators.Count, query.AuthorSteamIds.Count)}）"),
        WorkshopBrowseMode.AuthorPublished => ContextName is { } author
            ? UiText.Format($"作者：{author}") : UiText.Get("作者主页"),
        WorkshopBrowseMode.CollectionChildren => ContextName is { } title
            ? UiText.Format($"合集：{title}") : UiText.Get("合集"),
        WorkshopBrowseMode.Collections => UiText.Get("合集浏览"),
        _ => DisplayName(query.SearchText) ?? UiText.Get("工坊探索")
    };

    private void RenderContextHeader(WorkshopBrowsePage? page)
    {
        bool multi = _currentMode == WorkshopBrowseMode.MultiAuthor && _scopedCreators.Count >= 2;
        bool author = _currentMode == WorkshopBrowseMode.AuthorPublished;
        if (!multi && !author && _currentMode != WorkshopBrowseMode.CollectionChildren)
        {
            ContextHeader.Visibility = Visibility.Collapsed;
            ContextCompareCreatorsButton.Visibility = Visibility.Collapsed;
            return;
        }

        if (multi)
        {
            ContextIcon.Glyph = "\uE716";
            ContextTitle.Text = string.Join("、", _scopedCreators.Select(static c => c.SafeDisplayName));
            ContextCaption.Text = page is null
                ? UiText.Format($"多作者（{_scopedCreators.Count}）")
                : UiText.Format($"{_scopedCreators.Count} 位作者 · 共 {page.TotalMatching} 件");
            ContextCompareCreatorsButton.Visibility = Visibility.Collapsed;
            ContextBack.IsEnabled = NavBackButton.IsEnabled;
            if (ContextHeader.Visibility != Visibility.Visible) SlideIn(ContextHeader, 0, -5);
            ContextHeader.Visibility = Visibility.Visible;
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
        ContextCompareCreatorsButton.Visibility = author && _currentAuthorSteamId != 0 ? Visibility.Visible : Visibility.Collapsed;
        ContextBack.IsEnabled = NavBackButton.IsEnabled;
        if (ContextHeader.Visibility != Visibility.Visible) SlideIn(ContextHeader, 0, -5);
        ContextHeader.Visibility = Visibility.Visible;

        if (name is not null && _history.Current is { } currentEntry
            && _history.UpdateCurrentContextName(_currentMode, _currentCollectionId, _currentAuthorSteamId, name, BuildBreadcrumbLabel(currentEntry.Query)))
        {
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
        bool showTrail = _currentMode is WorkshopBrowseMode.AuthorPublished or WorkshopBrowseMode.CollectionChildren or WorkshopBrowseMode.MultiAuthor;
        BreadcrumbTrailHost.Visibility = showTrail ? Visibility.Visible : Visibility.Collapsed;
        BreadcrumbRow.Visibility = showTrail || PasteHintBanner.Visibility == Visibility.Visible
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private string? _lastBreadcrumbSignature;

    private void RenderBreadcrumbTrail()
    {
        bool showTrail = _currentMode is WorkshopBrowseMode.AuthorPublished or WorkshopBrowseMode.CollectionChildren or WorkshopBrowseMode.MultiAuthor;
        if (!showTrail)
        {
            if (_lastBreadcrumbSignature is not null || BreadcrumbTrailHost.Children.Count > 0)
            {
                _lastBreadcrumbSignature = null;
                BreadcrumbTrailHost.Children.Clear();
            }
            UpdateBreadcrumbRowVisibility();
            return;
        }

        var childLabel = BuildBreadcrumbLabel(BuildCurrentQuery(page: 1));
        bool drilledFromMulti = _currentMode == WorkshopBrowseMode.AuthorPublished && _scopedCreators.Count >= 2;
        string sig = $"{(int)_currentMode}|{_currentAuthorSteamId}|{_currentCollectionId}|{drilledFromMulti}|{_scopedCreators.Count}|{childLabel}";
        if (string.Equals(_lastBreadcrumbSignature, sig, StringComparison.Ordinal) && BreadcrumbTrailHost.Children.Count > 0)
        {
            UpdateBreadcrumbRowVisibility();
            return;
        }
        _lastBreadcrumbSignature = sig;
        BreadcrumbTrailHost.Children.Clear();

        var rootBtn = new Button
        {
            Content = new TextBlock { Text = UiText.Get("工坊探索"), MaxWidth = 140, TextTrimming = TextTrimming.CharacterEllipsis },
            Height = 30,
            MinHeight = 30,
            Padding = new Thickness(8, 0, 8, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(6),
            FontSize = 12,
            Background = _transparentBrush,
            Foreground = _textSecondaryBrush,
            BorderThickness = new Thickness(0)
        };
        rootBtn.Click += (_, _) => ClearCreatorScope(executeImmediately: true);
        BreadcrumbTrailHost.Children.Add(rootBtn);
        BreadcrumbTrailHost.Children.Add(new TextBlock
        {
            Text = "›",
            FontSize = 12,
            Foreground = _textSecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        });

        if (drilledFromMulti)
        {
            var multiBtn = new Button
            {
                Content = new TextBlock
                {
                    Text = UiText.Format($"多作者（{_scopedCreators.Count}）"),
                    MaxWidth = 140,
                    TextTrimming = TextTrimming.CharacterEllipsis
                },
                Height = 30,
                MinHeight = 30,
                Padding = new Thickness(8, 0, 8, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                CornerRadius = new CornerRadius(6),
                FontSize = 12,
                Background = _transparentBrush,
                Foreground = _textSecondaryBrush,
                BorderThickness = new Thickness(0)
            };
            multiBtn.Click += (_, _) =>
            {
                _currentMode = WorkshopBrowseMode.MultiAuthor;
                _currentAuthorSteamId = 0;
                _currentAuthorName = null;
                _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
            };
            BreadcrumbTrailHost.Children.Add(multiBtn);
            BreadcrumbTrailHost.Children.Add(new TextBlock
            {
                Text = "›",
                FontSize = 12,
                Foreground = _textSecondaryBrush,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        BreadcrumbTrailHost.Children.Add(new Border
        {
            Height = 30,
            Padding = new Thickness(8, 0, 8, 0),
            CornerRadius = new CornerRadius(6),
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
        string? resolvedName = DisplayName(authorName) ?? DisplayName(_options.GetCachedAuthorName?.Invoke(authorSteamId));
        _currentMode = WorkshopBrowseMode.AuthorPublished;
        _currentAuthorSteamId = authorSteamId;
        _currentAuthorName = resolvedName;
        _currentCollectionId = 0;
        _currentCollectionTitle = null;

        // If the creator scope currently holds a single different author X, replace X with Y so the token matches the page.
        if (_scopedCreators.Count == 1 && _scopedCreators[0].SteamId64 != authorSteamId)
        {
            _scopedCreators[0] = new WorkshopCreatorRef(authorSteamId, ResolveBestCreatorName(authorSteamId, resolvedName), WorkshopCreatorSource.Resolved);
            _knownAuthorMaxPages.Clear();
            _knownAuthorTotals.Clear();
            RefreshCreatorScopeSurfaces();
        }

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

    private string BuildQuerySignature(WorkshopSearchQuery q) =>
        WorkshopBrowseSessionHelper.BuildQuerySignature(q, _autoAliases);

    private string FormatFriendlyError(Exception ex) =>
        WorkshopDiagnostics.Classify(ex, hasUserApiKey: _hasSavedApiKey).FormatCompactLine();

    private void EmptyOpenBrowserButton_Click(object sender, RoutedEventArgs e)
    {
        string q = Uri.EscapeDataString(SearchInput.Text?.Trim() ?? "");
        string url = $"https://steamcommunity.com/workshop/browse/?appid=431960&searchtext={q}";
        _ = Launcher.LaunchUriAsync(new Uri(url));
    }
}
