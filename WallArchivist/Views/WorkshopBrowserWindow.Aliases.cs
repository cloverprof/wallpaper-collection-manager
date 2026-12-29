using System.IO;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;
using WallArchivist.Classification;
using WallArchivist.Services;
using WallArchivist.ViewModels;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
    private const int LocalAliasDebounceMs = 120;
    private const int OnlineAliasDebounceMs = 450;
    private const int MaxRenderedAliasChips = 8;
    private const int MaxInlineWorkCharacters = 6;
    private const int MaxOverflowWorkCharacters = 24;
    private const int MaxEmptyRescueChips = 5;

    private readonly record struct AliasStripRenderKey(
        WorkshopAliasResolution? Resolution,
        bool IsOnlineLoading,
        bool OnlineAttempted,
        bool AutoAliases,
        bool EnableOnline,
        IReadOnlyList<string>? SubmittedTerms,
        WorkshopBrowserTab Tab,
        WorkshopBrowseMode Mode,
        string ResolvedQuery,
        int TermLimit);

    private static string OnlineAliasPreferencePath =>
        System.IO.Path.Combine(LocalDataPaths.ProfileDirectory, "workshop-online-alias.txt");

    // Strictly lazy handles: 0 bytes / 0 ms at cold app startup and Workshop open before searching.
    private WorkshopOnlineAliasClient? _onlineAliasClient;
    private WorkshopMultiAliasSearchCoordinator? _multiAliasCoordinator;

    private bool _enableOnlineAliasExpansion = true;
    private static string AutoAliasPreferencePath =>
        System.IO.Path.Combine(LocalDataPaths.ProfileDirectory, "workshop-auto-alias.txt");

    private bool _autoAliases = true;
    private Task _pendingLocalLookup = Task.CompletedTask;
    private readonly WorkshopAliasPageHistory _aliasHistory = new();
    private IReadOnlyList<string>? _submittedTerms;
    private bool _isOnlineAliasLoading;
    private bool _onlineAttemptedForCurrentQuery;
    private string _aliasResolvedForQuery = "";
    private string _pendingOnlineAliasQuery = "";
    private int _pendingOnlineAliasEpoch;
    private int _aliasRequestEpoch;
    private WorkshopAliasResolution? _currentAliasResolution;
    private WorkshopMultiAliasPage? _lastMultiAliasPage;
    private CancellationTokenSource? _onlineAliasCts;
    private DispatcherTimer? _onlineAliasDebounceTimer;
    private DispatcherTimer? _localAliasDebounceTimer;
    private string? _pendingLocalAliasText;
    private AliasStripRenderKey? _lastAliasStripRenderKey;
    private WorkshopWorkCharacterSummary[]? _pendingOverflowCharacters;
    private bool _overflowFlyoutPopulated;

    private void InitializeSmartAliasExpansion()
    {
        _enableOnlineAliasExpansion = LoadAliasPreference(OnlineAliasPreferencePath);
        _autoAliases = LoadAliasPreference(AutoAliasPreferencePath);
        WorkCharactersOverflowFlyout.Opening += OnWorkCharactersOverflowFlyoutOpening;
        _suppressUiEvents = true;
        try
        {
            SettingsOnlineAliasCheck.IsChecked = _enableOnlineAliasExpansion;
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void ApplyAliasLocalizedText()
    {
        SettingsOnlineAliasCheck.Content = UiText.Get("在线别名与角色联想 (Bangumi / AniList)");
        SettingsOnlineAliasNote.Text = UiText.Get("优先使用本地词典。缺少中、英、日文名称时，可从 Bangumi 或 AniList 补充。");
        AutomationProperties.SetName(SettingsOnlineAliasCheck, UiText.Get("在线别名与角色联想 (Bangumi / AniList)"));
        OnlineAliasStatusText.Text = UiText.Get("正在联网查别名…");
        OnlineAliasLookupButton.Content = UiText.Get("在线查别名");
        ToolTipService.SetToolTip(OnlineAliasLookupButton, UiText.Get("通过 Bangumi / AniList 查询跨语种别名与角色"));
        AutomationProperties.SetName(OnlineAliasLookupButton, UiText.Get("在线查别名"));
        ToolTipService.SetToolTip(WorkCharactersOverflowButton, UiText.Get("查看更多角色"));
        AutomationProperties.SetName(WorkCharactersOverflowButton, UiText.Get("查看更多角色"));
        EmptyAliasRescueHeading.Text = UiText.Get("试试以下别名或作品角色：");
    }

    private void ApplyAliasThemeResources()
    {
        SmartAliasStrip.Background = _panelSubtleBrush;
        SmartAliasStrip.BorderBrush = _borderHairlineBrush;
        AliasPreviewText.Foreground = _textSecondaryBrush;
        WorkCharactersIcon.Foreground = _textSecondaryBrush;
        WorkCharactersLabel.Foreground = _textSecondaryBrush;
        OnlineAliasStatusText.Foreground = _textSecondaryBrush;
        OnlineAliasBusyRing.Foreground = _accentBrush;
        OnlineAliasLookupButton.Background = _panelSubtleBrush;
        OnlineAliasLookupButton.BorderBrush = _borderHairlineBrush;
        OnlineAliasLookupButton.Foreground = _textPrimaryBrush;
        WorkCharactersOverflowButton.Background = _panelSubtleBrush;
        WorkCharactersOverflowButton.BorderBrush = _borderHairlineBrush;
        WorkCharactersOverflowButton.Foreground = _accentBrush;
        EmptyAliasRescueCard.Background = _panelSubtleBrush;
        EmptyAliasRescueCard.BorderBrush = _borderHairlineBrush;
        EmptyAliasRescueHeading.Foreground = _textSecondaryBrush;
        UiFlyouts.RefreshTheme(WorkCharactersOverflowFlyout);
    }

    private void SettingsOnlineAliasCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || _isClosed) return;
        _enableOnlineAliasExpansion = SettingsOnlineAliasCheck.IsChecked == true;
        SaveAliasPreference(OnlineAliasPreferencePath, _enableOnlineAliasExpansion);

        if (!_enableOnlineAliasExpansion)
        {
            CancelOnlineAliasLookup();
            _isOnlineAliasLoading = false;
            RenderSmartAliasStrip();
        }
        else if (!string.IsNullOrWhiteSpace(_aliasResolvedForQuery))
        {
            RenderSmartAliasStrip();
            if (_currentAliasResolution is { NeedsOnlineEnrichment: true })
                ScheduleOnlineAliasLookup(_aliasResolvedForQuery, _aliasRequestEpoch);
        }
    }

    private static bool LoadAliasPreference(string path)
    {
        try
        {
            if (!File.Exists(path)) return true;
            string raw = File.ReadAllText(path).Trim();
            return !string.Equals(raw, "0", StringComparison.Ordinal)
                && !string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static void SaveAliasPreference(string path, bool enabled)
    {
        try
        {
            ClassificationStore.WriteAtomic(path, enabled ? "1" : "0");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"WorkshopBrowserWindow online alias preference save skipped: {ex.Message}");
        }
    }

    private ClassificationRules? ResolveLocalClassificationRules()
    {
        if (_options.GetClassificationRules is { } provider)
            return provider();
        try
        {
            return (App.Current.Services.GetService(typeof(MainViewModel)) as MainViewModel)?.CurrentClassificationRules;
        }
        catch (Exception ex) when (ex is InvalidOperationException)
        {
            return null;
        }
    }

    private static WorkshopAliasIndex GetOrCreateAliasIndex() => WorkshopAliasIndex.Shared;

    private WorkshopOnlineAliasClient GetOrCreateOnlineAliasClient() =>
        _onlineAliasClient ??= new WorkshopOnlineAliasClient();

    private WorkshopMultiAliasSearchCoordinator GetOrCreateMultiAliasCoordinator() =>
        _multiAliasCoordinator ??= new WorkshopMultiAliasSearchCoordinator(_options.Gateway);

    private void ScheduleDebouncedAliasResolution(string? rawText)
    {
        if (IsClosingOrHidden) return;
        _pendingLocalAliasText = rawText;
        if (string.IsNullOrWhiteSpace(rawText))
        {
            CancelLocalAliasDebounce();
            OnSearchTextChangedForAliases(rawText, resetMultiAlias: true);
            return;
        }
        if (_localAliasDebounceTimer is null)
        {
            _localAliasDebounceTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(LocalAliasDebounceMs)
            };
            _localAliasDebounceTimer.Tick += OnLocalAliasDebounceTick;
        }
        _localAliasDebounceTimer.Stop();
        _localAliasDebounceTimer.Start();
    }

    private void OnLocalAliasDebounceTick(object? sender, object e)
    {
        _localAliasDebounceTimer?.Stop();
        if (IsClosingOrHidden) return;
        OnSearchTextChangedForAliases(_pendingLocalAliasText, resetMultiAlias: true);
    }

    private void CancelLocalAliasDebounce() => _localAliasDebounceTimer?.Stop();

    private void OnSearchTextChangedForAliases(string? rawText, bool resetMultiAlias = true)
    {
        if (_isClosed) return;
        CancelLocalAliasDebounce();

        if (resetMultiAlias)
        {
            _submittedTerms = null;
            _aliasHistory.Clear();
            _lastMultiAliasPage = null;
        }

        _pendingLocalLookup = Task.CompletedTask;
        string trimmedRaw = (rawText ?? "").Trim();
        var (searchTerms, _) = ParseSearchAndExcludedTerms(trimmedRaw);
        int epoch = Interlocked.Increment(ref _aliasRequestEpoch);
        CancelOnlineAliasLookup();
        _isOnlineAliasLoading = false;
        _onlineAttemptedForCurrentQuery = false;

        if (searchTerms.Length == 0
            || _currentMode is WorkshopBrowseMode.Collections or WorkshopBrowseMode.CollectionChildren
            || (MayContainWorkshopIdOrUrl(trimmedRaw) && WorkshopSubscriptions.ParseWorkshopIds(trimmedRaw).Ids.Length > 0)
            || (searchTerms.Length == 1 && char.IsAscii(searchTerms[0])))
        {
            _aliasResolvedForQuery = "";
            _pendingOnlineAliasQuery = "";
            _pendingOnlineAliasEpoch = 0;
            _currentAliasResolution = null;
            RenderSmartAliasStrip();
            ClearEmptyStateAliasRescue();
            return;
        }

        _aliasResolvedForQuery = searchTerms;
        var localRules = ResolveLocalClassificationRules();
        // Always resolve alias index off the UI thread (even when offline pack is warm)
        // so typing and multi-word queries never stall the UI dispatcher.
        int hideEpoch = Volatile.Read(ref _hideEpoch);
        _currentAliasResolution = null;
        _pendingLocalLookup = ResolveLocalAliasOffThreadAsync(searchTerms, localRules, epoch, hideEpoch);
    }

    private async Task ResolveLocalAliasOffThreadAsync(
        string searchTerms,
        ClassificationRules? localRules,
        int epoch,
        int hideEpoch)
    {
        try
        {
            var resolved = await Task.Run(() => GetOrCreateAliasIndex().Resolve(searchTerms, localRules));
            if (_isClosed || _isHidden || _hideEpoch != hideEpoch || epoch != _aliasRequestEpoch) return;
            ApplyLocalAliasResolution(searchTerms, resolved, epoch);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"WorkshopBrowserWindow local alias resolve skipped: {ex.Message}");
        }
    }

    private void ApplyLocalAliasResolution(string searchTerms, WorkshopAliasResolution resolution, int epoch)
    {
        _currentAliasResolution = resolution;
        RenderSmartAliasStrip();
        if (EmptyStatePanel.Visibility == Visibility.Visible && _lastEmptyDiagnostic is null)
            UpdateEmptyStateAliasRescue();

        // Trigger async Bangumi / AniList enrichment after debounce only on local miss or sparse local aliases.
        bool shouldFetchOnline = _enableOnlineAliasExpansion
            && searchTerms.Length >= 2
            && resolution.NeedsOnlineEnrichment;

        if (shouldFetchOnline)
            ScheduleOnlineAliasLookup(searchTerms, epoch);
    }

    private void ScheduleOnlineAliasLookup(string query, int epoch)
    {
        CancelOnlineAliasLookup();
        if (!_enableOnlineAliasExpansion || _isClosed || _isHidden || query.Length < 2)
            return;

        if (_onlineAliasDebounceTimer is null)
        {
            _onlineAliasDebounceTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(OnlineAliasDebounceMs)
            };
            _onlineAliasDebounceTimer.Tick += OnOnlineAliasDebounceTick;
        }
        _pendingOnlineAliasQuery = query;
        _pendingOnlineAliasEpoch = epoch;
        _onlineAliasDebounceTimer.Stop();
        _onlineAliasDebounceTimer.Start();
    }

    private void OnOnlineAliasDebounceTick(object? sender, object e)
    {
        _onlineAliasDebounceTimer?.Stop();
        if (_isClosed || _isHidden || !_enableOnlineAliasExpansion) return;

        string query = _pendingOnlineAliasQuery;
        int epoch = _pendingOnlineAliasEpoch;
        if (string.IsNullOrEmpty(query)
            || epoch != _aliasRequestEpoch
            || !string.Equals(_aliasResolvedForQuery, query, StringComparison.Ordinal))
        {
            return;
        }

        _ = ExecuteOnlineAliasLookupAsync(query, epoch);
    }

    private void OnlineAliasLookupButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed || _isHidden || string.IsNullOrWhiteSpace(_aliasResolvedForQuery)) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _ = ExecuteOnlineAliasLookupAsync(_aliasResolvedForQuery, _aliasRequestEpoch);
    }

    private async Task ExecuteOnlineAliasLookupAsync(string query, int epoch)
    {
        if (_isClosed || _isHidden || string.IsNullOrWhiteSpace(query)) return;
        CancelOnlineAliasLookup();

        int hideEpoch = Volatile.Read(ref _hideEpoch);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        _onlineAliasCts = cts;
        _onlineAttemptedForCurrentQuery = true;
        _isOnlineAliasLoading = true;
        RenderSmartAliasStrip();

        try
        {
            string target = _currentAliasResolution?.CompoundLookup ?? query;
            var online = await GetOrCreateOnlineAliasClient().LookupAsync(target, cts.Token).ConfigureAwait(false);
            if (_isClosed || _isHidden || cts.IsCancellationRequested
                || Volatile.Read(ref _hideEpoch) != hideEpoch
                || epoch != _aliasRequestEpoch)
            {
                return;
            }

            try
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (IsClosingOrHidden
                        || Volatile.Read(ref _hideEpoch) != hideEpoch
                        || epoch != _aliasRequestEpoch
                        || !string.Equals(_aliasResolvedForQuery, query, StringComparison.Ordinal))
                    {
                        return;
                    }

                    try
                    {
                        _isOnlineAliasLoading = false;
                        if (online.HasSuggestions)
                        {
                            var baseline = _currentAliasResolution ?? WorkshopAliasResolution.Empty(query);
                            _currentAliasResolution = baseline.IsCompound
                                ? GetOrCreateAliasIndex().ExpandQuery(query, ResolveLocalClassificationRules(), online: online)
                                : WorkshopAliasIndex.MergeResolutions(baseline, online);
                        }

                        RenderSmartAliasStrip();
                        if (EmptyStatePanel.Visibility == Visibility.Visible && _lastEmptyDiagnostic is null)
                            UpdateEmptyStateAliasRescue();
                    }
                    catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
                });
            }
            catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"WorkshopBrowserWindow online alias lookup skipped: {ex.Message}");
            try
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || epoch != _aliasRequestEpoch) return;
                    _isOnlineAliasLoading = false;
                    try { RenderSmartAliasStrip(); }
                    catch (Exception uiEx) when (IsRoClosedOrWindowDestroyed(uiEx)) { }
                });
            }
            catch (Exception uiEx) when (IsRoClosedOrWindowDestroyed(uiEx)) { }
        }
        finally
        {
            try
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (ReferenceEquals(_onlineAliasCts, cts))
                    {
                        _onlineAliasCts = null;
                        try { cts.Dispose(); } catch (ObjectDisposedException) { }
                    }
                });
            }
            catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex))
            {
                try { cts.Dispose(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private void CancelOnlineAliasLookup()
    {
        _onlineAliasDebounceTimer?.Stop();
        if (_onlineAliasCts is null) return;
        try { _onlineAliasCts.Cancel(); } catch (ObjectDisposedException) { }
        _onlineAliasCts.Dispose();
        _onlineAliasCts = null;
    }

    private void RenderSmartAliasStrip()
    {
        int limit = WorkshopSubscriptions.IsHttpRateLimited ? 1
            : WorkshopSubscriptions.IsHttpBrowseCircuitOpen ? 2 : WorkshopAliasIndex.MaxSearchTerms;
        var renderKey = new AliasStripRenderKey(
            _currentAliasResolution,
            _isOnlineAliasLoading,
            _onlineAttemptedForCurrentQuery,
            _autoAliases,
            _enableOnlineAliasExpansion,
            _submittedTerms,
            _activeTab,
            _currentMode,
            _aliasResolvedForQuery,
            limit);
        if (_lastAliasStripRenderKey == renderKey)
            return;
        _lastAliasStripRenderKey = renderKey;

        ClearAliasChipVisualTrees();

        if (IsClosingOrHidden
            || _activeTab != WorkshopBrowserTab.Explore
            || _currentMode is WorkshopBrowseMode.Collections or WorkshopBrowseMode.CollectionChildren)
        {
            SmartAliasStrip.Visibility = Visibility.Collapsed;
            UpdateWorkScopeToggleVisibility();
            return;
        }

        var res = _currentAliasResolution;
        bool hasAliases = res is { Aliases.Count: > 0 };
        bool hasChars = res is { RelatedCharacters.Count: > 0 };
        bool showOnlineManualButton = _enableOnlineAliasExpansion
            && !_isOnlineAliasLoading
            && !_onlineAttemptedForCurrentQuery
            && res is { HasSuggestions: true }
            && res.NeedsOnlineEnrichment
            && _aliasResolvedForQuery.Length >= 2;

        if (!hasAliases && !hasChars && !_isOnlineAliasLoading)
        {
            SmartAliasStrip.Visibility = Visibility.Collapsed;
            return;
        }

        // Row A: Multi-Alias Toggle + cross-script alias chips + online indicator.
        bool showAliasRow = hasAliases || _isOnlineAliasLoading || showOnlineManualButton;
        AliasPreviewText.Visibility = Visibility.Collapsed;
        AliasRowGrid.Visibility = showAliasRow ? Visibility.Visible : Visibility.Collapsed;

        if (showAliasRow)
        {
            bool canMulti = res is { CanMultiAliasSearch: true, HasScriptVariants: true };
            var preview = _submittedTerms ?? res?.SearchTerms(_autoAliases) ?? [];
            AliasPreviewText.Visibility = preview.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            AliasPreviewText.Text = string.Join(" · ", preview.Take(limit));
            MultiAliasToggleButton.Visibility = canMulti ? Visibility.Visible : Visibility.Collapsed;
            if (canMulti && res is not null)
            {
                _suppressUiEvents = true;
                try { MultiAliasToggleButton.IsChecked = _autoAliases; }
                finally { _suppressUiEvents = false; }

                MultiAliasToggleLabel.Text = UiText.Get("自动并搜别名");
                string termList = string.Join(" · ", res.MultiSearchTerms);
                ToolTipService.SetToolTip(MultiAliasToggleButton, UiText.Format($"并行搜索并去重：{termList}"));
                AutomationProperties.SetName(MultiAliasToggleButton, MultiAliasToggleLabel.Text);
            }

            if (hasAliases && res is not null)
            {
                HashSet<string>? activeMultiSet = preview.Count > 1 && limit > 1
                    ? new HashSet<string>(preview.Take(limit), StringComparer.OrdinalIgnoreCase)
                    : null;

                int count = Math.Min(res.Aliases.Count, MaxRenderedAliasChips);
                for (int i = 0; i < count; i++)
                {
                    var term = res.Aliases[i];
                    bool inActiveMulti = activeMultiSet is not null && activeMultiSet.Contains(term.DisplayText);
                    AliasChipsHost.Children.Add(BuildAliasChipButton(term.DisplayText, inActiveMulti));
                }
            }

            OnlineAliasBusyRing.IsActive = _isOnlineAliasLoading;
            OnlineAliasBusyRing.Visibility = _isOnlineAliasLoading ? Visibility.Visible : Visibility.Collapsed;
            OnlineAliasStatusText.Visibility = _isOnlineAliasLoading ? Visibility.Visible : Visibility.Collapsed;
            OnlineAliasLookupButton.Visibility = showOnlineManualButton ? Visibility.Visible : Visibility.Collapsed;
        }

        // Row B: Work -> Character quick-pick pills + lazy overflow flyout (> 6 characters).
        WorkCharactersRowGrid.Visibility = hasChars ? Visibility.Visible : Visibility.Collapsed;
        if (hasChars && res is not null)
        {
            WorkCharactersLabel.Text = res.MatchedWork is { DisplayName.Length: > 0 } work
                ? UiText.Format($"《{work.DisplayName}》角色")
                : UiText.Get("作品→角色");

            int totalChars = Math.Min(res.RelatedCharacters.Count, MaxOverflowWorkCharacters);
            int inlineCount = Math.Min(totalChars, MaxInlineWorkCharacters);
            for (int i = 0; i < inlineCount; i++)
            {
                var ch = res.RelatedCharacters[i];
                WorkCharacterChipsHost.Children.Add(BuildWorkCharacterChipButton(ch, closeOverflowFlyout: false));
            }

            if (totalChars > MaxInlineWorkCharacters)
            {
                int overflowCount = totalChars - MaxInlineWorkCharacters;
                WorkCharactersOverflowButton.Content = $"+{overflowCount}";
                WorkCharactersOverflowButton.Visibility = Visibility.Visible;
                var overflow = new WorkshopWorkCharacterSummary[overflowCount];
                for (int i = 0; i < overflowCount; i++)
                    overflow[i] = res.RelatedCharacters[MaxInlineWorkCharacters + i];
                _pendingOverflowCharacters = overflow;
                _overflowFlyoutPopulated = false;
            }
            else
            {
                WorkCharactersOverflowButton.Visibility = Visibility.Collapsed;
                _pendingOverflowCharacters = null;
                _overflowFlyoutPopulated = false;
            }
        }

        SmartAliasStrip.Visibility = Visibility.Visible;
        UpdateWorkScopeToggleVisibility();
    }

    private void OnWorkCharactersOverflowFlyoutOpening(object? sender, object e)
    {
        if (IsClosingOrHidden || _overflowFlyoutPopulated || _pendingOverflowCharacters is not { Length: > 0 } list)
            return;
        _overflowFlyoutPopulated = true;
        for (int i = 0; i < list.Length; i++)
            WorkCharactersOverflowHost.Children.Add(BuildWorkCharacterOverflowRow(list[i]));
    }

    private Button BuildAliasChipButton(string aliasText, bool isIncludedInMultiSearch)
    {
        UIElement content;
        if (isIncludedInMultiSearch)
        {
            var dot = new Ellipse
            {
                Width = 5,
                Height = 5,
                Fill = _accentBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
            var text = new TextBlock
            {
                Text = aliasText,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = _accentBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
            content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { dot, text }
            };
        }
        else
        {
            content = new TextBlock
            {
                Text = aliasText,
                FontSize = 12,
                Foreground = _textPrimaryBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        var btn = new Button
        {
            Style = (Style)Root.Resources["WsChipButtonStyle"],
            Background = isIncludedInMultiSearch ? _tabActiveBgBrush : _panelSubtleBrush,
            BorderBrush = isIncludedInMultiSearch ? _accentBrush : _borderHairlineBrush,
            Foreground = isIncludedInMultiSearch ? _accentBrush : _textPrimaryBrush,
            Content = content,
            Tag = aliasText
        };
        ToolTipService.SetToolTip(btn, UiText.Format($"点击按此别名搜索：{aliasText}"));
        AutomationProperties.SetName(btn, aliasText);
        btn.Click += OnAliasChipButtonClick;
        return btn;
    }

    private Button BuildWorkCharacterChipButton(WorkshopWorkCharacterSummary character, bool closeOverflowFlyout)
    {
        var btn = new Button
        {
            Style = (Style)Root.Resources["WsChipButtonStyle"],
            Background = _panelSubtleBrush,
            BorderBrush = _borderHairlineBrush,
            Foreground = _textPrimaryBrush,
            Content = character.DisplayName,
            Tag = character
        };
        string baseTip = UiText.Format($"点击搜索角色：{character.DisplayName}");
        string tip = character.Aliases.Length > 0
            ? $"{baseTip} ({string.Join(" / ", character.Aliases.Take(3))})"
            : baseTip;
        ToolTipService.SetToolTip(btn, tip);
        AutomationProperties.SetName(btn, character.DisplayName);
        btn.Click += closeOverflowFlyout ? OnWorkCharacterOverflowButtonClick : OnWorkCharacterChipButtonClick;
        return btn;
    }

    private Button BuildWorkCharacterOverflowRow(WorkshopWorkCharacterSummary character)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var nameText = new TextBlock
        {
            Text = character.DisplayName,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(nameText);

        if (character.Aliases.Length > 0)
        {
            var aliasHint = new TextBlock
            {
                Text = string.Join(" · ", character.Aliases.Take(2)),
                FontSize = 11,
                Foreground = _textSecondaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(aliasHint, 1);
            row.Children.Add(aliasHint);
        }

        var btn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Height = 30,
            Padding = new Thickness(9, 0, 9, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Background = _panelSubtleBrush,
            BorderBrush = _borderHairlineBrush,
            Content = row,
            Tag = character
        };
        ToolTipService.SetToolTip(btn, UiText.Get("点击切换到此角色并展开其多语种别名"));
        AutomationProperties.SetName(btn, character.DisplayName);
        btn.Click += OnWorkCharacterOverflowButtonClick;
        return btn;
    }

    private void OnAliasChipButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string aliasText })
            OnAliasChipClicked(aliasText);
    }

    private void OnWorkCharacterChipButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: WorkshopWorkCharacterSummary character })
            OnWorkCharacterChipClicked(character);
    }

    private void OnWorkCharacterOverflowButtonClick(object sender, RoutedEventArgs e)
    {
        WorkCharactersOverflowFlyout.Hide();
        if (sender is Button { Tag: WorkshopWorkCharacterSummary character })
            OnWorkCharacterChipClicked(character);
    }

    private void MultiAliasToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || _isClosed) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        bool nextState = MultiAliasToggleButton.IsChecked == true;
        if (nextState && _currentAliasResolution is not { CanMultiAliasSearch: true })
        {
            _suppressUiEvents = true;
            try { MultiAliasToggleButton.IsChecked = false; }
            finally { _suppressUiEvents = false; }
            return;
        }

        _autoAliases = nextState;
        SaveAliasPreference(AutoAliasPreferencePath, nextState);
        _submittedTerms = null;
        RenderSmartAliasStrip();
        CancelDebouncedSearch();
        _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: false);
    }

    private void OnAliasChipClicked(string aliasTerm)
    {
        if (_isClosed || string.IsNullOrWhiteSpace(aliasTerm)) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        ApplySearchTermFromAliasUi(aliasTerm);
    }

    private void OnWorkCharacterChipClicked(WorkshopWorkCharacterSummary character)
    {
        if (_isClosed || string.IsNullOrWhiteSpace(character.DisplayName)) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        ApplySearchTermFromAliasUi(character.DisplayName);
    }

    private void ApplySearchTermFromAliasUi(string newSearchTerm)
    {
        CancelDebouncedSearch();
        var (_, excludedTerms) = ParseSearchAndExcludedTerms(SearchInput.Text?.Trim() ?? "");
        string combined = WorkshopSsrParser.BuildCombinedSearchText(newSearchTerm, excludedTerms);

        _suppressUiEvents = true;
        try
        {
            SearchInput.Text = combined;
        }
        finally
        {
            _suppressUiEvents = false;
        }

        UpdateSmartPasteDetection(combined);
        OnSearchTextChangedForAliases(combined, resetMultiAlias: true);
        _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
    }

    private bool TryGetActiveMultiAliasTerms(string? querySearchText, out IReadOnlyList<string> terms)
    {
        terms = [];
        if (_currentMode is WorkshopBrowseMode.Collections or WorkshopBrowseMode.CollectionChildren
            || _currentAliasResolution is not { } res
            || !string.Equals(res.RawQuery, querySearchText?.Trim(), StringComparison.OrdinalIgnoreCase))
            return false;

        terms = _submittedTerms ??= res.SearchTerms(_autoAliases);
        return terms.Count >= 2;
    }

    private Task<WorkshopMultiAliasPage?> ExecuteMultiAliasBrowseAsync(
        WorkshopSearchQuery effectiveQuery,
        IReadOnlyList<string> aliasTerms,
        CancellationToken ct)
    {
        int epoch = _aliasRequestEpoch;
        return WorkshopBrowseSessionHelper.ExecuteMultiAliasPageAsync(
            GetOrCreateMultiAliasCoordinator(),
            _aliasHistory,
            effectiveQuery,
            aliasTerms,
            isStale: () => epoch != _aliasRequestEpoch,
            ct);
    }

    private void ApplyMultiAliasStatusSummary(WorkshopMultiAliasPage? multiPage)
    {
        if (multiPage is null) return;

        int executedCount = multiPage.ExecutedTerms.Count;
        int dedupedVisible = _visibleItems.Count;
        ResultSummaryText.Text = UiText.Format($"多别名并搜 ({executedCount} 词) · 去重后 {dedupedVisible} 项");
        string executedJoined = string.Join(" · ", multiPage.ExecutedTerms);
        ToolTipService.SetToolTip(
            ResultSummaryText,
            UiText.Format($"并行搜索并去重：{executedJoined}"));

        if (multiPage.WasDowngradedForRateLimit)
        {
            DowngradeNoticeBadge.Visibility = Visibility.Visible;
            DowngradeNoticeText.Text = UiText.Get("已降级");
            ToolTipService.SetToolTip(DowngradeNoticeBadge, UiText.Get("已降级为单词搜索（触发速率限制）"));
        }
        else if (multiPage.FailedTerms.Count > 0)
        {
            int okCount = Math.Max(0, multiPage.ExecutedTerms.Count - multiPage.FailedTerms.Count);
            DowngradeNoticeBadge.Visibility = Visibility.Visible;
            DowngradeNoticeText.Text = UiText.Get("已降级");
            ToolTipService.SetToolTip(DowngradeNoticeBadge, UiText.Format($"部分别名查询失败（已合并 {okCount}/{executedCount} 词）"));
        }
        else if (multiPage.WasDowngradedForNativeCircuit)
        {
            DowngradeNoticeBadge.Visibility = Visibility.Visible;
            DowngradeNoticeText.Text = UiText.Get("已降级");
            ToolTipService.SetToolTip(DowngradeNoticeBadge, UiText.Get("本地接口回退：已限制为 2 词顺序查询"));
        }
    }

    private void UpdateEmptyStateAliasRescue()
    {
        ClearEmptyStateAliasRescue();
        if (_isClosed
            || _lastEmptyDiagnostic is not null
            || _currentMode is WorkshopBrowseMode.Collections or WorkshopBrowseMode.CollectionChildren
            || _currentAliasResolution is not { HasSuggestions: true } res)
        {
            return;
        }

        bool showMultiCta = res.CanMultiAliasSearch && res.HasScriptVariants && !_autoAliases;
        if (showMultiCta)
        {
            string previewTerms = string.Join(" · ", res.MultiSearchTerms.Skip(1).Take(2));
            EmptyAliasMultiSearchButton.Content = UiText.Format($"多别名并搜（{previewTerms}）");
            EmptyAliasMultiSearchButton.Visibility = Visibility.Visible;
        }
        else
        {
            EmptyAliasMultiSearchButton.Visibility = Visibility.Collapsed;
        }

        // Surface clickable alias & Work -> Character chips right inside EmptyStatePanel for 1-click recovery.
        int added = 0;
        int aliasLimit = res.RelatedCharacters.Count > 0 ? 3 : MaxEmptyRescueChips;
        for (int i = 0; i < res.Aliases.Count && added < aliasLimit; i++)
        {
            EmptyAliasRescueChipsHost.Children.Add(BuildAliasChipButton(res.Aliases[i].DisplayText, isIncludedInMultiSearch: false));
            added++;
        }
        for (int i = 0; i < res.RelatedCharacters.Count && added < MaxEmptyRescueChips; i++)
        {
            EmptyAliasRescueChipsHost.Children.Add(BuildWorkCharacterChipButton(res.RelatedCharacters[i], closeOverflowFlyout: false));
            added++;
        }

        if (showMultiCta || added > 0)
            EmptyAliasRescueCard.Visibility = Visibility.Visible;
    }

    private void EmptyAliasMultiSearchButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed || _currentAliasResolution is not { CanMultiAliasSearch: true }) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _autoAliases = true;
        SaveAliasPreference(AutoAliasPreferencePath, true);
        _submittedTerms = null;
        RenderSmartAliasStrip();
        CancelDebouncedSearch();
        _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: false);
    }

    private void ClearEmptyStateAliasRescue()
    {
        DetachChipButtons(EmptyAliasRescueChipsHost);
        EmptyAliasRescueChipsHost.Children.Clear();
        EmptyAliasMultiSearchButton.Visibility = Visibility.Collapsed;
        EmptyAliasRescueCard.Visibility = Visibility.Collapsed;
    }

    private void ClearAliasChipVisualTrees()
    {
        DetachChipButtons(AliasChipsHost);
        DetachChipButtons(WorkCharacterChipsHost);
        DetachChipButtons(WorkCharactersOverflowHost);
        AliasChipsHost.Children.Clear();
        WorkCharacterChipsHost.Children.Clear();
        WorkCharactersOverflowHost.Children.Clear();
        _pendingOverflowCharacters = null;
        _overflowFlyoutPopulated = false;
    }

    private void DetachChipButtons(Panel host)
    {
        for (int i = 0; i < host.Children.Count; i++)
        {
            if (host.Children[i] is Button btn)
            {
                btn.Click -= OnAliasChipButtonClick;
                btn.Click -= OnWorkCharacterChipButtonClick;
                btn.Click -= OnWorkCharacterOverflowButtonClick;
                btn.Tag = null;
            }
        }
    }

    private void CleanupAliasesForHide()
    {
        Interlocked.Increment(ref _aliasRequestEpoch);
        CancelLocalAliasDebounce();
        CancelOnlineAliasLookup();
        _isOnlineAliasLoading = false;
        _onlineAttemptedForCurrentQuery = false;
        _submittedTerms = null;
        _aliasHistory.Clear();
        _currentAliasResolution = null;
        _lastMultiAliasPage = null;
        _lastAliasStripRenderKey = null;
        _pendingLocalAliasText = null;
        _aliasResolvedForQuery = "";
        _pendingOnlineAliasQuery = "";
        _pendingOnlineAliasEpoch = 0;
        TryHideFlyout(WorkCharactersOverflowFlyout);
        ClearAliasChipVisualTrees();
        ClearEmptyStateAliasRescue();
        SmartAliasStrip.Visibility = Visibility.Collapsed;

        _onlineAliasClient?.ClearCache();
        // Release compiled offline alias pack during hidden idle to keep G2-REUSE idle WS lean;
        // ResolveLocalAliasOffThreadAsync reloads it lazily off-thread on the next search.
        if (WorkshopAliasIndex.IsSharedCreated)
            WorkshopAliasIndex.Shared.TrimMemory(releaseOfflinePack: true);
    }

    private void DisposeAliasesOnClose()
    {
        CleanupAliasesForHide();
        WorkCharactersOverflowFlyout.Opening -= OnWorkCharactersOverflowFlyoutOpening;
        if (_localAliasDebounceTimer is not null)
        {
            _localAliasDebounceTimer.Stop();
            _localAliasDebounceTimer.Tick -= OnLocalAliasDebounceTick;
            _localAliasDebounceTimer = null;
        }
        if (_onlineAliasDebounceTimer is not null)
        {
            _onlineAliasDebounceTimer.Stop();
            _onlineAliasDebounceTimer.Tick -= OnOnlineAliasDebounceTick;
            _onlineAliasDebounceTimer = null;
        }
        _onlineAliasClient?.Dispose();
        _onlineAliasClient = null;
        _multiAliasCoordinator = null;
        if (WorkshopAliasIndex.IsSharedCreated)
            WorkshopAliasIndex.Shared.TrimMemory(releaseOfflinePack: true);
    }
}
