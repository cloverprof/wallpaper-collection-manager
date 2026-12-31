using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Classification;
using WallArchivist.Services;
using WallArchivist.ViewModels;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace WallArchivist.Views;

internal sealed partial class WorkshopSubscribeDialog
{
    private void WireEvents()
    {
        _searchTabButton.Click += (_, _) => SwitchMode(DialogMode.Search);
        _linksTabButton.Click += (_, _) => SwitchMode(DialogMode.Links);
        _screenshotTabButton.Click += (_, _) => SwitchMode(DialogMode.Screenshot);

        _batchNamesCheck.Checked += (_, _) => UpdateSearchBoxMode();
        _batchNamesCheck.Unchecked += (_, _) => UpdateSearchBoxMode();
        _searchInput.KeyDown += async (_, args) =>
        {
            if (args.Key == VirtualKey.Enter && _batchNamesCheck.IsChecked != true && !_isBusy)
            {
                args.Handled = true;
                await RunNameSearchAsync(page: 1, autoSubscribeFirst: false);
            }
        };
        _searchButton.Click += async (_, _) => await RunNameSearchAsync(page: 1, autoSubscribeFirst: false);
        _autoFirstButton.Click += async (_, _) => await RunNameSearchAsync(page: 1, autoSubscribeFirst: true);
        _hideInstalledCheck.Checked += (_, _) => RenderCards();
        _hideInstalledCheck.Unchecked += (_, _) => RenderCards();

        void SyncRatings()
        {
            var next = WallpaperRatingFilter.None;
            if (_ratingEveryone.IsChecked == true) next |= WallpaperRatingFilter.Everyone;
            if (_ratingQuestionable.IsChecked == true) next |= WallpaperRatingFilter.Questionable;
            if (_ratingMature.IsChecked == true) next |= WallpaperRatingFilter.Mature;
            if (_ratingUnknown.IsChecked == true) next |= WallpaperRatingFilter.Unknown;
            if (next == WallpaperRatingFilter.None)
            {
                next = WallpaperRatingFilter.Everyone;
                _ratingEveryone.IsChecked = true;
            }
            _ratingFilter = next;
        }
        _ratingEveryone.Checked += (_, _) => SyncRatings();
        _ratingEveryone.Unchecked += (_, _) => SyncRatings();
        _ratingQuestionable.Checked += (_, _) => SyncRatings();
        _ratingQuestionable.Unchecked += (_, _) => SyncRatings();
        _ratingMature.Checked += (_, _) => SyncRatings();
        _ratingMature.Unchecked += (_, _) => SyncRatings();
        _ratingUnknown.Checked += (_, _) => SyncRatings();
        _ratingUnknown.Unchecked += (_, _) => SyncRatings();

        void SyncBatchFilter()
        {
            var filter = BuildActiveCandidateFilter();
            _screenshotCoordinator?.SetFilter(filter);
            if (!_isScreenshotMode)
            {
                _selectedIds.RemoveWhere(id =>
                {
                    var found = _currentItems.FirstOrDefault(i => i.Id == id);
                    return found is not null && !filter.Allows(found);
                });
                RenderCards();
            }
            else
            {
                RenderScreenshotGroups();
            }
            UpdateSelectionSummary();
        }
        _typeVideoCheck.Checked += (_, _) => SyncBatchFilter();
        _typeVideoCheck.Unchecked += (_, _) => SyncBatchFilter();
        _typeSceneCheck.Checked += (_, _) => SyncBatchFilter();
        _typeSceneCheck.Unchecked += (_, _) => SyncBatchFilter();
        _typeWebCheck.Checked += (_, _) => SyncBatchFilter();
        _typeWebCheck.Unchecked += (_, _) => SyncBatchFilter();
        _typeAppCheck.Checked += (_, _) => SyncBatchFilter();
        _typeAppCheck.Unchecked += (_, _) => SyncBatchFilter();
        _maxSizeBox.SelectionChanged += (_, _) => SyncBatchFilter();
        _autoPlayGifCheck.Checked += (_, _) => RefreshGifPlayback();
        _autoPlayGifCheck.Unchecked += (_, _) => RefreshGifPlayback();

        _linksInput.TextChanged += (_, _) => UpdateLinksSummary();
        _pasteClipboardButton.Click += async (_, _) => await PasteLinksFromClipboardAsync();
        _importFileButton.Click += async (_, _) => await ImportLinksFromFileAsync();
        _openSharePackButton.Click += (_, _) => { RequestedSharePackImport = true; Hide(); };
        _clearLinksButton.Click += (_, _) => { _linksInput.Text = ""; UpdateLinksSummary(); };
        _parseLinksButton.Click += async (_, _) => await ParseAndPreviewLinksAsync();
        _directSubscribeButton.Click += async (_, _) => await DirectSubscribeLinksAsync();

        _prevPageButton.Click += async (_, _) =>
        {
            if (_currentPage > 1 && !_isBusy) await RunNameSearchAsync(page: _currentPage - 1, autoSubscribeFirst: false, overrideQuery: _lastSearchText);
        };
        _nextPageButton.Click += async (_, _) =>
        {
            if (!_isBusy) await RunNameSearchAsync(page: _currentPage + 1, autoSubscribeFirst: false, overrideQuery: _lastSearchText);
        };

        _selectAllUnsubButton.Click += (_, _) =>
        {
            if (_isScreenshotMode) SelectAllHighConfidenceScreenshot();
            else SelectAllUnsubscribed();
        };
        _clearSelectionButton.Click += (_, _) =>
        {
            if (_isScreenshotMode) ClearScreenshotSelections();
            else ClearSelection();
        };
        _subscribeSelectedButton.Click += async (_, _) =>
        {
            if (_isScreenshotMode) await SubscribeScreenshotSelectedAsync();
            else await SubscribeSelectedAsync();
        };

        _downloadPollTimer.Tick += OnDownloadPollTimerTick;
        Opened += (_, _) =>
        {
            if (!_tourThemeSubscribed && !_dialogClosed)
            {
                _tourThemeSubscribed = true;
                ThemeService.Active.ThemeChanged += OnTourThemeChanged;
            }
            _tourChrome?.ScheduleFirstVisitHintIfUnseen();
            if (_isScreenshotMode && (_autoPasteOnOpen || _initialImageFiles is { Count: > 0 }))
                _ = RunInitialScreenshotInputAsync();
        };
        Closed += (_, _) => CleanupOnClose();
    }

    private async void OnDownloadPollTimerTick(object? sender, object e) =>
        await PollActiveDownloadsAsync();

    private async Task RunInitialScreenshotInputAsync()
    {
        try
        {
            if (_dialogClosed) return;
            if (_initialImageFiles is { Count: > 0 } files)
                await LoadImageFilesAsync(files);
            else if (_autoPasteOnOpen)
                await PasteScreenshotFromClipboardAsync(invokedFromShortcut: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Initial screenshot input failed: {ex.Message}");
        }
    }

    private void OnTourThemeChanged(object? sender, EventArgs e)
    {
        if (_dialogClosed) return;
        if (DispatcherQueue is { HasThreadAccess: false } queue)
        {
            queue.TryEnqueue(() => OnTourThemeChanged(sender, e));
            return;
        }
        SyncDialogGlassTheme();
        _tourChrome?.UpdateTheme(ThemeService.Brush("TextPrimaryBrush").Color, ThemeService.Brush("PrimaryBrush"));
    }

    private void StartWorkshopTour()
    {
        if (_dialogClosed || _tourController is null || _dialogRootGrid is null) return;
        InteractiveTourStep[] steps =
        [
            new(
                Id: "mode-tabs",
                Title: UiText.Get("切换订阅方式"),
                Body: UiText.Get("支持按名称搜索工坊、批量粘贴链接或合集，以及粘贴截图识图找壁纸。"),
                ResolveTarget: () => _modeTabsHost,
                PreferredPlacement: TourPlacementSide.Bottom,
                SpotlightPadding: TourSpotlightMath.DenseToolbarSpotlightPadding),
            new(
                Id: "active-input",
                Title: UiText.Get("搜索或粘贴来源"),
                Body: UiText.Get("输入壁纸关键词、粘贴工坊链接，或按 Ctrl+V 粘贴截图开始匹配。"),
                ResolveTarget: () => _mode switch
                {
                    DialogMode.Links => _linksInput,
                    DialogMode.Screenshot => _screenshotToolbarHost ?? _pasteScreenshotButton,
                    _ => _searchInput
                },
                PreferredPlacement: TourPlacementSide.Bottom,
                SpotlightPadding: 6),
            new(
                Id: "filters-subscribe",
                Title: UiText.Get("筛选并批量订阅"),
                Body: UiText.Get("可按类型、体积和分级筛选候选，核对封面后一键订阅并由 Steam 自动下载。"),
                ResolveTarget: () => _subscribeSelectedButton,
                PreferredPlacement: TourPlacementSide.Top,
                SpotlightPadding: 6)
        ];

        _tourController.Start(steps);
    }

    internal void CleanupOnClose()
    {
        if (_dialogClosed) return;
        _dialogClosed = true;
        _cardRimBrush = null;
        _glassChrome.Clear();
        if (_tourThemeSubscribed)
        {
            _tourThemeSubscribed = false;
            ThemeService.Active.ThemeChanged -= OnTourThemeChanged;
        }
        _tourController?.Dispose();
        _tourController = null;
        _tourChrome?.Dispose();
        _tourChrome = null;
        _downloadPollTimer.Stop();
        _downloadPollTimer.Tick -= OnDownloadPollTimerTick;
        try { _activeOpCts?.Cancel(); }
        catch (ObjectDisposedException ex) { System.Diagnostics.Debug.WriteLine($"Workshop op CTS already disposed: {ex.Message}"); }
        try { _previewCts.Cancel(); }
        catch (ObjectDisposedException ex) { System.Diagnostics.Debug.WriteLine($"Workshop preview CTS already disposed: {ex.Message}"); }
        try { _dialogLifetimeCts.Cancel(); }
        catch (ObjectDisposedException) { }
        CleanupScreenshotOnClose();
        _activeOpCts?.Dispose();
        _activeOpCts = null;
        _previewCts.Dispose();
        _dialogLifetimeCts.Dispose();
        DetachAllBoundPreviewImages();
        _cardsGrid.Children.Clear();
        _screenshotGroupsHost.Children.Clear();
        ClearPreviewCache();
        DisposePreviewGate();
        _cardBindings.Clear();
        DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            _ = Task.Run(() => App.ReclaimMemory(compactLoh: true, trimWorkingSet: false)));
    }

    private void SwitchMode(DialogMode nextMode)
    {
        if (_mode == nextMode) return;
        _mode = nextMode;
        UpdateModeVisuals();
    }

    private void UpdateModeVisuals()
    {
        _searchPanel.Visibility = _mode == DialogMode.Search ? Visibility.Visible : Visibility.Collapsed;
        _linksPanel.Visibility = _mode == DialogMode.Links ? Visibility.Visible : Visibility.Collapsed;
        _screenshotPanel.Visibility = _mode == DialogMode.Screenshot ? Visibility.Visible : Visibility.Collapsed;
        _sharedRatingRow.Visibility = _mode == DialogMode.Links ? Visibility.Collapsed : Visibility.Visible;

        _cardsGrid.Visibility = _mode == DialogMode.Screenshot ? Visibility.Collapsed : Visibility.Visible;
        _screenshotGroupsHost.Visibility = _mode == DialogMode.Screenshot ? Visibility.Visible : Visibility.Collapsed;
        _paginationRow.Visibility = _mode == DialogMode.Search && _isSearchPagination && _totalMatching > 0
            ? Visibility.Visible : Visibility.Collapsed;
        _autoApplySingleCheck.Visibility = _mode == DialogMode.Screenshot ? Visibility.Collapsed : Visibility.Visible;

        _selectAllUnsubButton.Content = _mode == DialogMode.Screenshot
            ? UiText.Get("全选高可信项")
            : UiText.Get("全选未订阅");
        ToolTipService.SetToolTip(_selectAllUnsubButton, _mode == DialogMode.Screenshot
            ? UiText.Get("为每个高可信匹配的来源自动勾选首项（跳过已入库、已订阅与待确认项）。")
            : UiText.Get("勾选当前列表中尚未订阅的壁纸。"));

        ApplyTabStyle(_searchTabButton, _mode == DialogMode.Search);
        ApplyTabStyle(_linksTabButton, _mode == DialogMode.Links);
        ApplyTabStyle(_screenshotTabButton, _mode == DialogMode.Screenshot);

        if (_mode == DialogMode.Screenshot)
            RenderScreenshotGroups();
        else
            RenderCards();
        UpdateSelectionSummary();
    }

    private static void ApplyTabStyle(Button button, bool active)
    {
        button.ClearValue(BackgroundProperty);
        button.ClearValue(ForegroundProperty);
        ApplyButtonStyle(button, active ? "GlassPrimaryButtonStyle" : "GlassCompactButtonStyle");
    }

    private void UpdateSearchBoxMode()
    {
        bool batch = _batchNamesCheck.IsChecked == true;
        _searchInput.AcceptsReturn = batch;
        _searchInput.TextWrapping = batch ? TextWrapping.Wrap : TextWrapping.NoWrap;
        _searchInput.Height = batch ? 84 : double.NaN;
        _searchInput.PlaceholderText = batch
            ? UiText.Get("每行输入一个壁纸名称（最多 50 行），支持“搜索比对”展开候选或“自动订阅首项”批量下载…")
            : UiText.Get("输入壁纸名称、作品或角色关键词，回车开始搜索…");
    }

    private void UpdateLinksSummary()
    {
        var parsed = WorkshopSubscriptions.ParseWorkshopIds(_linksInput.Text);
        if (parsed.Ids.Length == 0)
        {
            _linksCountText.Text = UiText.Get("尚未检测到工坊 ID");
            _parseLinksButton.IsEnabled = false;
            _directSubscribeButton.IsEnabled = false;
            return;
        }
        int installedCount = parsed.Ids.Count(id => _viewModel.FindInstalledWallpaperByWorkshopId(id) is not null);
        int totalCount = parsed.Ids.Length;
        _linksCountText.Text = installedCount > 0
            ? UiText.Format($"已识别 {totalCount:N0} 个工坊 ID（本地已入库 {installedCount:N0} 个）")
            : UiText.Format($"已识别 {totalCount:N0} 个工坊 ID");
        _parseLinksButton.IsEnabled = !_isBusy;
        _directSubscribeButton.IsEnabled = !_isBusy;
    }

    private void SetBusy(bool busy, string? message = null)
    {
        _isBusy = busy;
        if (_dialogClosed) return;
        _busyRing.IsActive = busy;
        _busyRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (message is not null) ShowStatus(message);

        _searchButton.IsEnabled = !busy;
        _autoFirstButton.IsEnabled = !busy;
        _pasteClipboardButton.IsEnabled = !busy;
        _importFileButton.IsEnabled = !busy;
        _openSharePackButton.IsEnabled = !busy;
        _clearLinksButton.IsEnabled = !busy;
        _prevPageButton.IsEnabled = !busy && _isSearchPagination && _currentPage > 1;
        _nextPageButton.IsEnabled = !busy && HasNextSearchPage;
        foreach (var binding in _cardBindings.Values)
        {
            if (binding.DownloadButton is not null)
                binding.DownloadButton.IsEnabled = binding.CanDownload && !busy;
        }
        SetScreenshotBusy(busy);
        UpdateLinksSummary();
        UpdateSelectionSummary();
    }

    private void ShowStatus(string message)
    {
        _statusText.Text = message;
        _statusRow.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task PasteLinksFromClipboardAsync()
    {
        try
        {
            var data = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
            if (!data.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text))
            {
                ShowStatus(UiText.Get("剪贴板中没有文本内容。"));
                return;
            }
            string clip = await data.GetTextAsync();
            if (string.IsNullOrWhiteSpace(clip)) return;
            _linksInput.Text = string.IsNullOrWhiteSpace(_linksInput.Text)
                ? clip.Trim()
                : _linksInput.Text.TrimEnd() + "\n" + clip.Trim();
            UpdateLinksSummary();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            ShowStatus(UiText.Format($"无法读取剪贴板。{ex.Message}"));
        }
    }

    private async Task ImportLinksFromFileAsync()
    {
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".txt");
            picker.FileTypeFilter.Add(".md");
            picker.FileTypeFilter.Add(".csv");
            picker.FileTypeFilter.Add(".json");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_ownerWindow));
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;
            string content = await File.ReadAllTextAsync(file.Path);
            _linksInput.Text = string.IsNullOrWhiteSpace(_linksInput.Text)
                ? content.Trim()
                : _linksInput.Text.TrimEnd() + "\n" + content.Trim();
            UpdateLinksSummary();
            ShowStatus(UiText.Format($"已从文件读取链接：{file.Name}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException)
        {
            ShowStatus(UiText.Format($"读取文件失败。{ex.Message}"));
        }
    }

    private async Task RunNameSearchAsync(uint page, bool autoSubscribeFirst, string? overrideQuery = null)
    {
        if (_isBusy || _dialogClosed) return;
        var sort = (_sortBox.SelectedItem as SortChoice)?.Sort ?? WorkshopSearchSort.Relevance;
        var filter = BuildActiveCandidateFilter();
        string? typeTag = (_typeBox.SelectedItem as TypeChoice)?.Tag ?? filter.SingleRequiredTypeTag;
        bool batchMode = overrideQuery is null && _batchNamesCheck.IsChecked == true;

        _activeOpCts?.Cancel();
        _activeOpCts?.Dispose();
        var localCts = new CancellationTokenSource();
        _activeOpCts = localCts;
        var ct = localCts.Token;

        try
        {
            if (batchMode)
            {
                string[] queries = WorkshopSubscriptions.ParseBatchSearchQueries(_searchInput.Text);
                if (queries.Length == 0)
                {
                    ShowStatus(UiText.Get("请至少输入一行壁纸名称。"));
                    return;
                }
                if (autoSubscribeFirst)
                {
                    int perQuery = filter.HasRestrictions ? 4 : 1;
                    int queryCount = queries.Length;
                    SetBusy(true, UiText.Format($"正在批量搜索 {queryCount:N0} 个壁纸名称…"));
                    var progress = new Progress<string>(msg => { if (!_dialogClosed) ShowStatus(msg); });

                    if (filter.HasRestrictions)
                    {
                        var grouped = await WorkshopSubscriptions.BatchSearchGroupedAsync(
                            _engineExecutable, queries, perQuery, sort, typeTag, _ratingFilter, progress, ct);
                        if (_dialogClosed || ct.IsCancellationRequested) return;
                        var batchPick = WorkshopCandidateSelection.SelectCompliantFirstPerQuery(
                            grouped, queries, filter,
                            id => _viewModel.FindInstalledWallpaperByWorkshopId(id) is not null,
                            out var chosenItems);

                        _isSearchPagination = false;
                        _paginationRow.Visibility = Visibility.Collapsed;
                        _currentItems = chosenItems;
                        _selectedIds.Clear();
                        RenderCards();

                        if (batchPick.EligibleIds.Length == 0)
                        {
                            ShowStatus(batchPick.FilteredOutCount > 0
                                ? UiText.Format($"批量搜索找到候选，但有 {batchPick.FilteredOutCount:N0} 项被类型或体积上限筛选跳过。")
                                : batchPick.AlreadyOwnedCount > 0
                                    ? UiText.Get("批量搜索匹配到的壁纸均已入库或已订阅。")
                                    : UiText.Get("未找到符合条件的匹配壁纸。"));
                            return;
                        }
                        await ExecuteSubscribeIdsAsync(batchPick.EligibleIds, expandCollections: false, singleAutoApply: batchPick.EligibleIds.Length == 1, ct);
                        if (!_dialogClosed && batchPick.FilteredOutCount > 0)
                        {
                            int skipped = batchPick.FilteredOutCount;
                            ShowStatus($"{_statusText.Text} " + UiText.Format($"另有 {skipped:N0} 项因类型或体积超限被跳过。"));
                        }
                    }
                    else
                    {
                        var found = await WorkshopSubscriptions.BatchSearchByNamesAsync(
                            _engineExecutable, queries, candidatesPerQuery: 1, sort, typeTag, _ratingFilter, progress, ct);
                        if (_dialogClosed || ct.IsCancellationRequested) return;

                        _isSearchPagination = false;
                        _paginationRow.Visibility = Visibility.Collapsed;
                        _currentItems = found.ToList();
                        _selectedIds.Clear();
                        RenderCards();

                        var batchPick = WorkshopCandidateSelection.SelectCompliantBatch(
                            _currentItems, filter,
                            id => _viewModel.FindInstalledWallpaperByWorkshopId(id) is not null);
                        if (batchPick.EligibleIds.Length == 0)
                        {
                            ShowStatus(batchPick.AlreadyOwnedCount > 0
                                ? UiText.Get("批量搜索匹配到的壁纸均已入库或已订阅。")
                                : UiText.Get("未找到符合条件的匹配壁纸。"));
                            return;
                        }
                        await ExecuteSubscribeIdsAsync(batchPick.EligibleIds, expandCollections: false, singleAutoApply: batchPick.EligibleIds.Length == 1, ct);
                    }
                }
                else
                {
                    int perQuery = 4;
                    int queryCount = queries.Length;
                    SetBusy(true, UiText.Format($"正在批量搜索 {queryCount:N0} 个壁纸名称…"));
                    var progress = new Progress<string>(msg => { if (!_dialogClosed) ShowStatus(msg); });
                    var found = await WorkshopSubscriptions.BatchSearchByNamesAsync(
                        _engineExecutable, queries, perQuery, sort, typeTag, _ratingFilter, progress, ct);
                    if (_dialogClosed || ct.IsCancellationRequested) return;

                    _isSearchPagination = false;
                    _paginationRow.Visibility = Visibility.Collapsed;
                    _currentItems = found.ToList();
                    _selectedIds.Clear();
                    var filterBatch = BuildActiveCandidateFilter();
                    foreach (var item in _currentItems)
                    {
                        if (!IsLocallyInstalled(item) && filterBatch.Allows(item)) _selectedIds.Add(item.Id);
                    }
                    RenderCards();
                    int foundCount = _currentItems.Count;
                    ShowStatus(UiText.Format($"批量搜索完成：共找到 {foundCount:N0} 个候选壁纸，可核对封面后订阅。"));
                }
            }
            else
            {
                string queryText = (overrideQuery ?? _searchInput.Text ?? "").Trim();
                _lastSearchText = queryText;
                SetBusy(true, string.IsNullOrEmpty(queryText)
                    ? UiText.Get("正在获取 Steam 创意工坊近期热门壁纸…")
                    : UiText.Format($"正在搜索「{queryText}」…"));

                var result = await WorkshopSubscriptions.SearchWorkshopAsync(
                    _engineExecutable, queryText, sort, typeTag, _ratingFilter, page, ct);
                if (_dialogClosed || ct.IsCancellationRequested) return;

                _currentPage = result.Page;
                _totalMatching = result.TotalMatching;
                if (result.Page == 1)
                    _searchPageSize = (result.Items.Count > 0 && result.Items.Count < 50 && (uint)result.Items.Count < result.TotalMatching)
                        ? (uint)result.Items.Count
                        : 50u;
                _isSearchPagination = true;
                _currentItems = result.Items.ToList();
                _selectedIds.Clear();
                UpdatePaginationControls();
                RenderCards();

                if (autoSubscribeFirst)
                {
                    var pick = WorkshopCandidateSelection.SelectFirstCompliant(
                        _currentItems, filter,
                        id => _viewModel.FindInstalledWallpaperByWorkshopId(id) is not null);
                    if (pick.Selected is not { } chosen)
                    {
                        if (pick.FilteredOutCount > 0)
                        {
                            int skipped = pick.FilteredOutCount;
                            ShowStatus(UiText.Format($"当前结果均被类型或体积上限筛选排除（共 {skipped:N0} 项）。"));
                        }
                        else if (pick.AlreadyOwnedCount > 0)
                        {
                            ShowStatus(UiText.Get("当前结果中的壁纸均已入库或已订阅。"));
                        }
                        else
                        {
                            ShowStatus(UiText.Get("未找到匹配的壁纸，请尝试更换关键词或放宽分级筛选。"));
                        }
                        return;
                    }
                    await ExecuteSubscribeIdsAsync([chosen.Id], expandCollections: false, singleAutoApply: true, ct);
                }
                else
                {
                    int shown = _currentItems.Count;
                    uint total = _totalMatching;
                    ShowStatus(shown == 0
                        ? UiText.Get("未找到匹配的壁纸，请尝试更换关键词或放宽分级筛选。")
                        : UiText.Format($"本页返回 {shown:N0} 张（工坊共匹配 {total:N0} 条），悬停卡片可看完整详情。"));
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_dialogClosed)
                ShowStatus(FormatSteamError(ex));
        }
        finally
        {
            if (ReferenceEquals(_activeOpCts, localCts))
                SetBusy(false);
        }
    }

    private async Task ParseAndPreviewLinksAsync()
    {
        if (_isBusy || _dialogClosed) return;
        var parsed = WorkshopSubscriptions.ParseWorkshopIds(_linksInput.Text);
        if (parsed.Ids.Length == 0)
        {
            ShowStatus(UiText.Get("未检测到有效的 Steam 工坊链接或 ID。"));
            return;
        }

        _activeOpCts?.Cancel();
        _activeOpCts?.Dispose();
        var localCts = new CancellationTokenSource();
        _activeOpCts = localCts;
        var ct = localCts.Token;

        try
        {
            int count = parsed.Ids.Length;
            SetBusy(true, UiText.Format($"正在从 Steam 解析 {count:N0} 个链接的封面与详情（合集会自动展开）…"));
            var progress = new Progress<string>(msg => { if (!_dialogClosed) ShowStatus(msg); });
            var lookup = await WorkshopSubscriptions.QueryItemsByIdsAsync(_engineExecutable, parsed.Ids, expandCollections: true, progress, ct);
            if (_dialogClosed || ct.IsCancellationRequested) return;

            _isSearchPagination = false;
            _paginationRow.Visibility = Visibility.Collapsed;
            _currentItems = lookup.Items.ToList();
            _selectedIds.Clear();
            var linkFilter = BuildActiveCandidateFilter();
            foreach (var item in _currentItems)
            {
                if (!item.IsSubscribedOnSteam && !IsLocallyInstalled(item) && linkFilter.Allows(item))
                    _selectedIds.Add(item.Id);
            }
            RenderCards();

            int validCount = _currentItems.Count;
            int colCount = lookup.ExpandedCollections;
            int badCount = lookup.UnavailableIds.Length;
            if (colCount > 0 && badCount > 0)
                ShowStatus(UiText.Format($"已解析 {validCount:N0} 张壁纸（含 {colCount:N0} 个展开合集），另有 {badCount:N0} 个无效或非 Wallpaper Engine 条目。"));
            else if (colCount > 0)
                ShowStatus(UiText.Format($"已解析 {validCount:N0} 张壁纸（已自动展开 {colCount:N0} 个工坊合集），勾选后点击订阅即可。"));
            else if (badCount > 0)
                ShowStatus(UiText.Format($"已解析 {validCount:N0} 张壁纸，另有 {badCount:N0} 个无效或已下架条目。"));
            else
                ShowStatus(UiText.Format($"已解析 {validCount:N0} 张壁纸，未订阅项已默认勾选，核对后即可下载。"));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_dialogClosed)
                ShowStatus(FormatSteamError(ex));
        }
        finally
        {
            if (ReferenceEquals(_activeOpCts, localCts))
                SetBusy(false);
        }
    }

    private async Task DirectSubscribeLinksAsync()
    {
        if (_isBusy || _dialogClosed) return;
        var parsed = WorkshopSubscriptions.ParseWorkshopIds(_linksInput.Text);
        if (parsed.Ids.Length == 0)
        {
            ShowStatus(UiText.Get("未检测到有效的 Steam 工坊链接或 ID。"));
            return;
        }

        _activeOpCts?.Cancel();
        _activeOpCts?.Dispose();
        var localCts = new CancellationTokenSource();
        _activeOpCts = localCts;
        var ct = localCts.Token;

        try
        {
            var filter = BuildActiveCandidateFilter();
            if (filter.HasRestrictions)
            {
                SetBusy(true, UiText.Get("正在展开合集并按类型与体积上限校验候选…"));
                var progress = new Progress<string>(msg => { if (!_dialogClosed) ShowStatus(msg); });
                var lookup = await WorkshopSubscriptions.QueryItemsByIdsAsync(
                    _engineExecutable, parsed.Ids, expandCollections: true, progress, ct);
                if (_dialogClosed || ct.IsCancellationRequested) return;

                _isSearchPagination = false;
                _paginationRow.Visibility = Visibility.Collapsed;
                _currentItems = lookup.Items.ToList();
                _selectedIds.Clear();
                RenderCards();

                var selection = WorkshopCandidateSelection.SelectCompliantBatch(
                    lookup.Items, filter,
                    id => _viewModel.FindInstalledWallpaperByWorkshopId(id) is not null);
                if (selection.EligibleIds.Length == 0)
                {
                    if (selection.FilteredOutCount > 0)
                    {
                        int skipped = selection.FilteredOutCount;
                        ShowStatus(UiText.Format($"已解析链接，但全部 {skipped:N0} 项未订阅壁纸均被类型或体积上限筛选跳过。"));
                    }
                    else
                    {
                        ShowStatus(UiText.Get("所有解析出的壁纸均已入库或已订阅，无需重复下载。"));
                    }
                    return;
                }

                await ExecuteSubscribeIdsAsync(selection.EligibleIds, expandCollections: false, singleAutoApply: selection.EligibleIds.Length == 1, ct);
                if (!_dialogClosed && selection.FilteredOutCount > 0)
                {
                    int skipped = selection.FilteredOutCount;
                    ShowStatus($"{_statusText.Text} " + UiText.Format($"另有 {skipped:N0} 项因类型或体积超限被跳过。"));
                }
            }
            else
            {
                SetBusy(true, UiText.Get("正在展开合集并向 Steam 批量提交订阅…"));
                await ExecuteSubscribeIdsAsync(parsed.Ids, expandCollections: true, singleAutoApply: parsed.Ids.Length == 1, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_dialogClosed)
                ShowStatus(FormatSteamError(ex));
        }
        finally
        {
            if (ReferenceEquals(_activeOpCts, localCts))
                SetBusy(false);
        }
    }

    private async Task SubscribeSelectedAsync()
    {
        if (_isBusy || _dialogClosed || _selectedIds.Count == 0) return;
        var targets = _selectedIds.ToArray();

        _activeOpCts?.Cancel();
        _activeOpCts?.Dispose();
        var localCts = new CancellationTokenSource();
        _activeOpCts = localCts;
        var ct = localCts.Token;

        try
        {
            SetBusy(true, UiText.Format($"正在订阅 {targets.Length:N0} 张壁纸…"));
            await ExecuteSubscribeIdsAsync(targets, expandCollections: false, singleAutoApply: targets.Length == 1, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_dialogClosed)
                ShowStatus(FormatSteamError(ex));
        }
        finally
        {
            if (ReferenceEquals(_activeOpCts, localCts))
                SetBusy(false);
        }
    }

    private async Task SubscribeSingleCardAsync(WorkshopRemoteItem item)
    {
        if (_isBusy || _dialogClosed) return;
        _activeOpCts?.Cancel();
        _activeOpCts?.Dispose();
        var localCts = new CancellationTokenSource();
        _activeOpCts = localCts;
        var ct = localCts.Token;

        try
        {
            string title = item.Title;
            SetBusy(true, UiText.Format($"正在订阅「{title}」…"));
            await ExecuteSubscribeIdsAsync([item.Id], expandCollections: false, singleAutoApply: true, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_dialogClosed)
                ShowStatus(FormatSteamError(ex));
        }
        finally
        {
            if (ReferenceEquals(_activeOpCts, localCts))
                SetBusy(false);
        }
    }

    private async Task ExecuteSubscribeIdsAsync(ulong[] ids, bool expandCollections, bool singleAutoApply, CancellationToken ct)
    {
        int totalCount = ids.Length;
        var progress = new Progress<int>(done =>
        {
            if (!_dialogClosed)
                ShowStatus(UiText.Format($"正在提交 Steam 订阅：已处理 {done:N0} / {totalCount:N0} 项…"));
        });

        var result = await WorkshopSubscriptions.SubscribeAsync(
            _engineExecutable, ids, expandCollections, triggerDownload: true, progress, ct);

        var activeIds = result.Succeeded.Concat(result.DownloadTriggered).Distinct().ToArray();
        if (activeIds.Length > 0)
        {
            _viewModel.UnmarkRemovedWorkshopIds(activeIds);
            foreach (ulong id in activeIds)
            {
                _trackedDownloads.Add(id);
                _selectedIds.Remove(id);
            }
            if (!_dialogClosed && singleAutoApply && _autoApplySingleCheck.IsChecked == true && activeIds.Length == 1)
                _autoApplyTargetId = activeIds[0];
        }

        if (_dialogClosed || ct.IsCancellationRequested)
        {
            if (activeIds.Length > 0) _hasUnrefreshedDownloads = true;
            return;
        }

        // Update cards immediately
        foreach (ulong id in result.Succeeded.Concat(result.AlreadySubscribed))
        {
            _selectedIds.Remove(id);
            RefreshSingleCardState(id);
        }
        if (_isScreenshotMode)
            RefreshScreenshotCandidateStates();
        UpdateSelectionSummary();

        var summaryParts = new List<string>();
        if (result.Succeeded.Count > 0)
        {
            int ok = result.Succeeded.Count;
            summaryParts.Add(UiText.Format($"Steam 已确认新订阅 {ok:N0} 项"));
        }
        if (result.AlreadySubscribed.Count > 0)
        {
            int exist = result.AlreadySubscribed.Count;
            summaryParts.Add(UiText.Format($"{exist:N0} 项原本已订阅"));
        }
        if (result.DownloadTriggered.Count > 0)
        {
            int dl = result.DownloadTriggered.Count;
            summaryParts.Add(UiText.Format($"已触发 {dl:N0} 项高优先级下载"));
        }
        if (result.ExpandedCollections > 0)
        {
            int col = result.ExpandedCollections;
            summaryParts.Add(UiText.Format($"已展开 {col:N0} 个合集"));
        }
        if (result.Unconfirmed.Count > 0)
        {
            int fail = result.Unconfirmed.Count;
            summaryParts.Add(UiText.Format($"{fail:N0} 项未收到 Steam 确认"));
        }

        string summaryMsg = summaryParts.Count > 0
            ? string.Join("，", summaryParts) + "。"
            : UiText.Get("未提交任何新的订阅请求。");
        ShowStatus(summaryMsg);

        if (!_dialogClosed && !ct.IsCancellationRequested && _trackedDownloads.Count > _completedDownloads.Count && !_downloadPollTimer.IsEnabled)
        {
            _consecutiveDownloadPollFailures = 0;
            _downloadLastBytesDown = 0;
            _downloadLastProgressUtc = DateTimeOffset.UtcNow;
            _downloadPollTimer.Start();
            await PollActiveDownloadsAsync();
        }
    }
}
