using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WallArchivist.Services;
using Windows.System;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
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

    private void SearchInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressUiEvents || _isClosed) return;
        UpdateSmartPasteDetection(SearchInput.Text);
        ScheduleDebouncedSearch();
    }

    private void SearchInput_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || _isClosed) return;
        e.Handled = true;
        CancelDebouncedSearch();
        if (!TryHandleDirectPasteAction())
            _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
    }

    private void SearchSubmitButton_Click(object sender, RoutedEventArgs e)
    {
        CancelDebouncedSearch();
        if (!TryHandleDirectPasteAction())
            _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
    }

    private void UpdateSmartPasteDetection(string raw)
    {
        _lastDetectedPasteTarget = null;
        _lastDetectedPasteId = 0;
        _lastDetectedPasteIsCollection = false;

        if (string.IsNullOrWhiteSpace(raw))
        {
            PasteHintBanner.Visibility = Visibility.Collapsed;
            return;
        }

        var parsed = WorkshopSubscriptions.ParseWorkshopIds(raw);
        if (parsed.Ids.Length == 0)
        {
            PasteHintBanner.Visibility = Visibility.Collapsed;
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
                OpenCollectionView(targetId, UiText.Format($"合集 #{targetId}"));
            else
                _ = OpenDetailByIdAsync(targetId);
            return true;
        }
        return false;
    }

    private void SortCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || _isClosed) return;
        if (SortCombo.SelectedItem is SortOption option)
        {
            _currentSort = option.Sort;
            _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
        }
    }

    private void PreviewMotionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || _isClosed) return;
        if (PreviewMotionCombo.SelectedItem is MotionOption option)
        {
            _motionMode = option.Mode;
            ApplyMotionModeToRealizedCards();
        }
    }

    private void HideInstalledToggle_Click(object sender, RoutedEventArgs e)
    {
        _hideLocallyInstalled = HideInstalledToggle.IsChecked == true;
        RebuildVisibleItems();
    }

    private void PrivacyBlurToggle_Click(object sender, RoutedEventArgs e)
    {
        _privacyBlurUnknown = PrivacyBlurToggle.IsChecked == true;
        RefreshRealizedCardStates();
    }

    private void ScheduleDebouncedSearch()
    {
        if (_searchDebounceTimer is null)
        {
            _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(SearchDebounceMs) };
            _searchDebounceTimer.Tick += (_, _) =>
            {
                CancelDebouncedSearch();
                if (!_isClosed && _lastDetectedPasteTarget is null)
                    _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: false);
            };
        }
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private void CancelDebouncedSearch() => _searchDebounceTimer?.Stop();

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
        var keep = new List<string>();
        var exclude = new List<string>();
        foreach (string token in raw.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Length > 1 && token[0] == '-' && token[1] != '-')
                exclude.Add(token[1..]);
            else
                keep.Add(token);
        }
        return (string.Join(" ", keep), exclude.ToArray());
    }

    private async Task ExecuteBrowseAsync(WorkshopSearchQuery query, bool pushHistory, double restoreScrollOffset = 0)
    {
        if (_isClosed) return;
        int epoch = Interlocked.Increment(ref _requestEpoch);
        CancelActiveSearch();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        _searchCts = cts;

        if (pushHistory)
            PushHistoryEntry(BuildBreadcrumbLabel(query), query);

        RenderBreadcrumbTrail();
        RenderActiveFilterChips();
        SetSearchBusy(true);
        EmptyOpenBrowserButton.Visibility = Visibility.Collapsed;

        try
        {
            WorkshopBrowsePage page = query.Mode switch
            {
                WorkshopBrowseMode.Collections => await _options.Gateway.BrowseCollectionsAsync(query, cts.Token),
                WorkshopBrowseMode.CollectionChildren when query.CollectionId != 0 =>
                    await _options.Gateway.GetCollectionChildrenAsync(query.CollectionId, query.NormalizedPage, query.RatingFilter, cts.Token),
                WorkshopBrowseMode.AuthorPublished when query.AuthorSteamId != 0 =>
                    await _options.Gateway.GetAuthorPublishedAsync(query.AuthorSteamId, query, cts.Token),
                _ => await _options.Gateway.BrowseAsync(query, cts.Token)
            };

            if (_isClosed || cts.IsCancellationRequested || epoch != _requestEpoch) return;

            _currentPageData = page;
            _rawPageItems = page.Items.Where(i => _ratingFilter.Allows(i.Item.Rating)).ToList();
            RebuildVisibleItems();
            UpdateStatusAndPagination(page);

            if (restoreScrollOffset > 0)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_isClosed) CardsScrollViewer.ChangeView(null, restoreScrollOffset, null, disableAnimation: true);
                });
            }
            else
            {
                CardsScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || _isClosed || epoch != _requestEpoch) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed && epoch == _requestEpoch)
            {
                _rawPageItems.Clear();
                _visibleItems.Clear();
                ShowEmptyState(
                    UiText.Get("加载工坊内容失败"),
                    ex.Message,
                    showBrowserFallback: true);
                BackendBadgeText.Text = UiText.Get("离线 / 异常");
                ResultSummaryText.Text = "";
            }
        }
        finally
        {
            if (epoch == _requestEpoch && !_isClosed)
                SetSearchBusy(false);
        }
    }

    private void PushHistoryEntry(string label, WorkshopSearchQuery query)
    {
        if (_historyIndex >= 0 && _historyIndex < _history.Count)
        {
            var current = _history[_historyIndex];
            _history[_historyIndex] = current with { ScrollOffset = CardsScrollViewer.VerticalOffset };
        }
        if (_historyIndex < _history.Count - 1)
            _history.RemoveRange(_historyIndex + 1, _history.Count - _historyIndex - 1);

        _history.Add(new BreadcrumbEntry(query.Mode, label, query, 0));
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
        UpdateNavButtons();
        _ = ExecuteBrowseAsync(BuildCurrentQuery(entry.Query.NormalizedPage), pushHistory: false, entry.ScrollOffset);
    }

    private void UpdateNavButtons()
    {
        NavBackButton.IsEnabled = _historyIndex > 0;
        NavForwardButton.IsEnabled = _historyIndex >= 0 && _historyIndex < _history.Count - 1;
    }

    private string BuildBreadcrumbLabel(WorkshopSearchQuery query) => query.Mode switch
    {
        WorkshopBrowseMode.AuthorPublished => !string.IsNullOrWhiteSpace(_currentAuthorName)
            ? UiText.Format($"作者：{_currentAuthorName}")
            : UiText.Format($"作者 {query.AuthorSteamId}"),
        WorkshopBrowseMode.CollectionChildren => !string.IsNullOrWhiteSpace(_currentCollectionTitle)
            ? UiText.Format($"合集：{_currentCollectionTitle}")
            : UiText.Format($"合集 {query.CollectionId}"),
        WorkshopBrowseMode.Collections => UiText.Get("合集浏览"),
        _ => string.IsNullOrWhiteSpace(query.SearchText)
            ? UiText.Get("工坊探索")
            : query.SearchText
    };

    private void RenderBreadcrumbTrail()
    {
        BreadcrumbTrailHost.Children.Clear();
        int start = Math.Max(0, _historyIndex - 3);
        int end = Math.Max(0, _historyIndex);
        for (int i = start; i <= end && i < _history.Count; i++)
        {
            if (i > start)
            {
                BreadcrumbTrailHost.Children.Add(new TextBlock
                {
                    Text = "›",
                    FontSize = 12,
                    Foreground = _textSecondaryBrush,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            int idx = i;
            bool isCurrent = i == _historyIndex;
            var btn = new Button
            {
                Content = _history[i].Label,
                Height = 22,
                Padding = new Thickness(7, 0, 7, 0),
                CornerRadius = new CornerRadius(5),
                FontSize = 11.5,
                Background = isCurrent ? _tabActiveBgBrush : _transparentBrush,
                Foreground = isCurrent ? _textPrimaryBrush : _textSecondaryBrush,
                BorderThickness = new Thickness(0)
            };
            btn.Click += (_, _) =>
            {
                int delta = idx - _historyIndex;
                if (delta != 0) NavigateHistory(delta);
            };
            BreadcrumbTrailHost.Children.Add(btn);
        }
    }

    internal void OpenAuthorView(ulong authorSteamId, string? authorName)
    {
        if (authorSteamId == 0) return;
        _currentMode = WorkshopBrowseMode.AuthorPublished;
        _currentAuthorSteamId = authorSteamId;
        _currentAuthorName = string.IsNullOrWhiteSpace(authorName) ? _options.GetCachedAuthorName?.Invoke(authorSteamId) : authorName;
        _currentCollectionId = 0;
        _currentCollectionTitle = null;
        SwitchTab(WorkshopBrowserTab.Explore);
        _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
    }

    internal void OpenCollectionView(ulong collectionId, string? collectionTitle)
    {
        if (collectionId == 0) return;
        _currentMode = WorkshopBrowseMode.CollectionChildren;
        _currentCollectionId = collectionId;
        _currentCollectionTitle = collectionTitle;
        _currentAuthorSteamId = 0;
        _currentAuthorName = null;
        SwitchTab(WorkshopBrowserTab.Explore);
        _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
    }

    private void SetSearchBusy(bool busy)
    {
        _isSearching = busy;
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
    }

    private void EmptyResetFiltersButton_Click(object sender, RoutedEventArgs e)
    {
        ResetAllFiltersSafe();
        _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
    }

    private void EmptyOpenBrowserButton_Click(object sender, RoutedEventArgs e)
    {
        string q = Uri.EscapeDataString(SearchInput.Text?.Trim() ?? "");
        string url = $"https://steamcommunity.com/workshop/browse/?appid=431960&searchtext={q}";
        _ = Launcher.LaunchUriAsync(new Uri(url));
    }
}
