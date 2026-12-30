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
    private async Task PollActiveDownloadsAsync()
    {
        if (_dialogClosed || _pollingDownloads)
        {
            if (_dialogClosed) _downloadPollTimer.Stop();
            return;
        }
        var pending = _trackedDownloads.Where(id => !_completedDownloads.Contains(id)).ToArray();
        if (pending.Length == 0)
        {
            _downloadPollTimer.Stop();
            return;
        }

        CancellationToken pollCt;
        try
        {
            pollCt = _dialogLifetimeCts.Token;
        }
        catch (ObjectDisposedException)
        {
            _downloadPollTimer.Stop();
            return;
        }
        if (pollCt.IsCancellationRequested)
        {
            _downloadPollTimer.Stop();
            return;
        }

        _pollingDownloads = true;
        try
        {
            var statuses = await WorkshopSubscriptions.GetDownloadStatusesAsync(_engineExecutable, pending, pollCt);
            _consecutiveDownloadPollFailures = 0;
            if (_dialogClosed || pollCt.IsCancellationRequested)
            {
                _downloadPollTimer.Stop();
                return;
            }
            var newlyFinished = new List<ulong>();
            ulong activeBytesDown = 0;
            ulong activeBytesTotal = 0;

            foreach (var (id, st) in statuses)
            {
                _latestStatuses[id] = st;
                if (st.IsInstalled && !st.IsDownloading && !st.IsDownloadPending)
                {
                    if (_completedDownloads.Add(id))
                        newlyFinished.Add(id);
                }
                else if (st.IsDownloading && st.BytesTotal > 0)
                {
                    activeBytesDown += st.BytesDownloaded;
                    activeBytesTotal += st.BytesTotal;
                }
                RefreshSingleCardState(id);
            }
            if (_isScreenshotMode)
                RefreshScreenshotCandidateStates();

            if (newlyFinished.Count > 0 || activeBytesDown > _downloadLastBytesDown)
            {
                _downloadLastBytesDown = activeBytesDown;
                _downloadLastProgressUtc = DateTimeOffset.UtcNow;
            }

            if (newlyFinished.Count > 0)
            {
                _hasUnrefreshedDownloads = true;
                if (!_dialogClosed && _autoRefreshCheck.IsChecked == true && !_viewModel.IsLoading)
                {
                    try
                    {
                        _viewModel.UnmarkRemovedWorkshopIds(newlyFinished);
                        await _viewModel.CheckNewSubscriptionsAsync();
                        LibraryRefreshed = true;
                        _hasUnrefreshedDownloads = false;
                        if (_dialogClosed)
                        {
                            _downloadPollTimer.Stop();
                            return;
                        }
                        _onLibraryUpdated();
                        foreach (ulong id in newlyFinished) RefreshSingleCardState(id);

                        if (_autoApplyTargetId != 0 && newlyFinished.Contains(_autoApplyTargetId))
                        {
                            var wp = _viewModel.FindInstalledWallpaperByWorkshopId(_autoApplyTargetId);
                            _autoApplyTargetId = 0;
                            if (wp?.ProjectJsonPath is { Length: > 0 } projectPath)
                                _wallpaperService?.SwitchWallpaper(projectPath);
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Auto-refresh after download failed: {ex.Message}");
                    }
                }
            }

            if (_dialogClosed)
            {
                _downloadPollTimer.Stop();
                return;
            }

            int doneCount = _completedDownloads.Count;
            int allCount = _trackedDownloads.Count;
            if (doneCount >= allCount)
            {
                _downloadPollTimer.Stop();
                ShowStatus(_autoRefreshCheck.IsChecked == true
                    ? UiText.Format($"全部 {allCount:N0} 项已由 Steam 下载完成，并已刷新入库。")
                    : UiText.Format($"全部 {allCount:N0} 项已由 Steam 下载完成。"));
            }
            else if (activeBytesTotal > 0)
            {
                string downText = WallpaperDiskSize.FormatCompact((long)Math.Min(activeBytesDown, long.MaxValue));
                string totalText = WallpaperDiskSize.FormatCompact((long)Math.Min(activeBytesTotal, long.MaxValue));
                ShowStatus(UiText.Format($"Steam 正在下载：已完成 {doneCount:N0} / {allCount:N0} 项（当前 {downText} / {totalText}）"));
            }
            else if ((DateTimeOffset.UtcNow - _downloadLastProgressUtc) >= TimeSpan.FromSeconds(45))
            {
                var stalledDiag = WorkshopDiagnostics.SteamDownloadStalled(allCount - doneCount);
                ShowStatus(stalledDiag.FormatCompactLine());
            }
            else
            {
                ShowStatus(UiText.Format($"Steam 正在队列下载：已完成 {doneCount:N0} / {allCount:N0} 项…"));
            }
        }
        catch (OperationCanceledException)
        {
            _downloadPollTimer.Stop();
        }
        catch (Exception ex)
        {
            _consecutiveDownloadPollFailures++;
            var diag = WorkshopDiagnostics.Classify(ex);
            bool fatal = diag.Code is WorkshopErrorCodes.SteamNotRunning
                or WorkshopErrorCodes.SteamNotLoggedIn
                or WorkshopErrorCodes.WeNotInstalled
                or WorkshopErrorCodes.DiskFull;
            if (fatal || _consecutiveDownloadPollFailures >= 3)
            {
                _downloadPollTimer.Stop();
                if (!_dialogClosed)
                    ShowStatus(diag.FormatCompactLine());
            }
            System.Diagnostics.Debug.WriteLine($"Download poll error ({diag.Code}): {ex.Message}");
        }
        finally
        {
            _pollingDownloads = false;
        }
    }

    private void UpdatePaginationControls()
    {
        if (!_isSearchPagination || _totalMatching == 0)
        {
            _paginationRow.Visibility = Visibility.Collapsed;
            return;
        }
        _paginationRow.Visibility = Visibility.Visible;
        uint pageNum = _currentPage;
        uint total = _totalMatching;
        _pageInfoText.Text = UiText.Format($"第 {pageNum:N0} 页 · 共 {total:N0} 条匹配");
        _prevPageButton.IsEnabled = !_isBusy && _currentPage > 1;
        _nextPageButton.IsEnabled = !_isBusy && HasNextSearchPage;
    }

    private void RenderEmptyState(string text)
    {
        _cardsGrid.Children.Clear();
        _cardsGrid.RowDefinitions.Clear();
        _cardsGrid.ColumnDefinitions.Clear();
        _cardBindings.Clear();
        _emptyHint.Text = text;
        _emptyHint.Visibility = Visibility.Visible;
    }

    private void RenderCards()
    {
        try { _previewCts.Cancel(); }
        catch (ObjectDisposedException ex) { System.Diagnostics.Debug.WriteLine($"Workshop render preview CTS already disposed: {ex.Message}"); }
        _previewCts.Dispose();
        _previewCts = new CancellationTokenSource();

        _cardsGrid.Children.Clear();
        _cardsGrid.RowDefinitions.Clear();
        _cardsGrid.ColumnDefinitions.Clear();
        _cardBindings.Clear();

        bool hideInstalled = _hideInstalledCheck.IsChecked == true;
        var visible = _currentItems
            .Where(item => !hideInstalled || !IsLocallyInstalled(item))
            .ToArray();

        if (visible.Length == 0)
        {
            RenderEmptyState(_currentItems.Count > 0
                ? UiText.Get("当前结果中的壁纸都已在你的本地壁纸库中。")
                : UiText.Get("暂无可展示的候选壁纸。"));
            UpdateSelectionSummary();
            return;
        }

        _emptyHint.Visibility = Visibility.Collapsed;
        double rootWidth = XamlRoot?.Size.Width ?? 900;
        int columns = rootWidth >= 880 ? 3 : rootWidth >= 540 ? 2 : 1;
        for (int c = 0; c < columns; c++)
            _cardsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var cardBrush = _cardBrush;
        var borderBrush = _cardBorderBrush ?? _borderHairlineBrush;
        var secBrush = _secondaryBrush;
        var badgeBgBrush = _badgeBgBrush;
        var badgeFgBrush = _badgeFgBrush;
        var badgeRadius = ResolveBadgeCornerRadius();
        var previewStretch = FillPreviewStretch();

        for (int i = 0; i < visible.Length; i++)
        {
            if (i % columns == 0)
                _cardsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var item = visible[i];
            var binding = CreateCard(item, cardBrush, borderBrush, secBrush, badgeBgBrush, badgeFgBrush, badgeRadius, previewStretch);
            _cardBindings[item.Id] = binding;
            Grid.SetColumn(binding.Root, i % columns);
            Grid.SetRow(binding.Root, i / columns);
            _cardsGrid.Children.Add(binding.Root);

            _ = LoadWorkshopPreviewAsync(item, binding.Cover, decodeHeight: 180, preloadedBytes: null, _previewCts.Token);
        }

        UpdateSelectionSummary();
    }

    private CardBinding CreateCard(
        WorkshopRemoteItem item,
        Brush cardBrush,
        Brush? borderBrush,
        Brush secBrush,
        Brush badgeBgBrush,
        Brush badgeFgBrush,
        CornerRadius badgeRadius,
        Stretch previewStretch)
    {
        var coverImage = new Image
        {
            Height = 152,
            Stretch = previewStretch,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (TryGetCachedBitmap(item.Id, out var cachedImg))
            AttachCachedBitmap(item.Id, coverImage, cachedImg);

        var coverBox = new Grid
        {
            Height = 152,
            CornerRadius = new CornerRadius(6),
            Background = cardBrush
        };
        coverBox.Children.Add(coverImage);

        var statusBadgeText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = badgeFgBrush
        };
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(statusBadgeText, FontNumeralAlignment.Tabular);
        var statusBadge = new Border
        {
            Background = badgeBgBrush,
            CornerRadius = badgeRadius,
            Padding = new Thickness(6, 2, 6, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(6)
        };
        statusBadge.Child = statusBadgeText;
        coverBox.Children.Add(statusBadge);

        // Top-right overlay: Size + Age Rating (unified CoverBadge token)
        var rightOverlay = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(6)
        };
        var activeFilter = BuildActiveCandidateFilter();
        bool overSize = activeFilter.IsOverSizeLimit(item);
        bool typeExcluded = activeFilter.IsTypeExcluded(item);
        if (item.FileSizeBytes > 0)
        {
            string sizeLabel = overSize
                ? UiText.Format($"{WallpaperDiskSize.FormatCompact(item.FileSizeBytes)} 超限")
                : WallpaperDiskSize.FormatCompact(item.FileSizeBytes);
            rightOverlay.Children.Add(MakeOverlayPill(sizeLabel, badgeBgBrush, badgeFgBrush, badgeRadius));
        }
        if (typeExcluded)
        {
            rightOverlay.Children.Add(MakeOverlayPill(UiText.Get("类型不符"), badgeBgBrush, badgeFgBrush, badgeRadius));
        }
        if (_animatedPreviewIds.Contains(item.Id))
        {
            rightOverlay.Children.Add(MakeOverlayPill("GIF", badgeBgBrush, badgeFgBrush, badgeRadius));
        }
        string ratingShort = RatingLabels.WorkshopBadge(item.Rating);
        if (ratingShort.Length > 0)
        {
            rightOverlay.Children.Add(MakeOverlayPill(ratingShort, badgeBgBrush, badgeFgBrush, badgeRadius));
        }
        coverBox.Children.Add(rightOverlay);

        var selectBox = new CheckBox
        {
            MinWidth = 0,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Top,
            IsChecked = _selectedIds.Contains(item.Id)
        };
        ToolTipService.SetToolTip(selectBox, UiText.Get("勾选此壁纸加入批量订阅队列。"));
        selectBox.Checked += (_, _) =>
        {
            if (_suppressSelectionEvents) return;
            _selectedIds.Add(item.Id);
            UpdateSelectionSummary();
        };
        selectBox.Unchecked += (_, _) =>
        {
            if (_suppressSelectionEvents) return;
            _selectedIds.Remove(item.Id);
            UpdateSelectionSummary();
        };

        var titleBlock = new TextBlock
        {
            Text = item.Title,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            LineHeight = 19,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true
        };

        var headerGrid = new Grid { ColumnSpacing = 4 };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.Children.Add(selectBox);
        Grid.SetColumn(titleBlock, 1);
        headerGrid.Children.Add(titleBlock);

        var metaParts = new List<string>();
        string typeName = LocalizedTypeName(item.WallpaperType);
        if (typeName.Length > 0) metaParts.Add(typeName);
        if (!string.IsNullOrEmpty(item.Resolution)) metaParts.Add(item.Resolution);
        if (item.ApprovalPercent > 0)
        {
            int pct = item.ApprovalPercent;
            metaParts.Add(UiText.Format($"{pct}% 好评"));
        }
        if (item.Subscriptions > 0)
        {
            string subStr = FormatCompactCount(item.Subscriptions);
            metaParts.Add(UiText.Format($"{subStr} 订阅"));
        }
        var metaText = new TextBlock
        {
            Text = string.Join(" · ", metaParts),
            FontSize = 12,
            Foreground = secBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true
        };
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(metaText, FontNumeralAlignment.Tabular);

        var actionRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

        var cardPanel = new StackPanel { Spacing = 6 };
        cardPanel.Children.Add(coverBox);
        cardPanel.Children.Add(headerGrid);
        if (metaParts.Count > 0) cardPanel.Children.Add(metaText);
        if (!string.IsNullOrWhiteSpace(item.SourceHint))
        {
            string hintVal = item.SourceHint;
            var sourceBlock = new TextBlock
            {
                Text = _isLinksMode ? UiText.Format($"来自合集：{hintVal}") : UiText.Format($"匹配词：{hintVal}"),
                FontSize = 12,
                Foreground = secBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsTextSelectionEnabled = true
            };
            cardPanel.Children.Add(sourceBlock);
        }
        cardPanel.Children.Add(actionRow);

        var cardBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8),
            Background = cardBrush,
            Child = cardPanel
        };
        if (borderBrush is not null) cardBorder.BorderBrush = borderBrush;

        var binding = new CardBinding
        {
            Item = item,
            Root = cardBorder,
            Cover = coverImage,
            StatusBadge = statusBadge,
            StatusBadgeText = statusBadgeText,
            SelectBox = selectBox,
            ActionRow = actionRow,
            TitleBlock = titleBlock
        };
        ApplyCardStatusAndActions(binding);
        return binding;
    }

    private void RefreshSingleCardState(ulong id)
    {
        if (_cardBindings.TryGetValue(id, out var binding))
            ApplyCardStatusAndActions(binding);
    }

    private void ApplyCardStatusAndActions(CardBinding binding)
    {
        var item = binding.Item;
        var installedWp = _viewModel.FindInstalledWallpaperByWorkshopId(item.Id);
        _latestStatuses.TryGetValue(item.Id, out var live);

        bool locallyInstalled = installedWp is not null;
        bool steamInstalled = live?.IsInstalled == true || item.IsInstalledOnSteam;
        bool downloading = live?.IsDownloading == true;
        bool pending = live?.IsDownloadPending == true;
        bool subscribed = live?.IsSubscribed == true || item.IsSubscribedOnSteam || _trackedDownloads.Contains(item.Id);

        if (locallyInstalled || (steamInstalled && !downloading && !pending))
        {
            binding.StatusBadgeText.Text = UiText.Get("已入库");
            binding.StatusBadge.Visibility = Visibility.Visible;
        }
        else if (downloading)
        {
            if (live!.BytesTotal > 0)
            {
                int pct = Math.Clamp((int)Math.Round(live.BytesDownloaded * 100.0 / live.BytesTotal), 0, 100);
                binding.StatusBadgeText.Text = UiText.Format($"下载中 {pct}%");
            }
            else
            {
                binding.StatusBadgeText.Text = UiText.Get("正在下载");
            }
            binding.StatusBadge.Visibility = Visibility.Visible;
        }
        else if (pending || subscribed)
        {
            binding.StatusBadgeText.Text = pending ? UiText.Get("等待下载") : UiText.Get("已订阅");
            binding.StatusBadge.Visibility = Visibility.Visible;
        }
        else
        {
            binding.StatusBadge.Visibility = Visibility.Collapsed;
        }

        var cardFilter = BuildActiveCandidateFilter();
        bool blockedByFilter = !cardFilter.Allows(item);
        _suppressSelectionEvents = true;
        binding.SelectBox.IsChecked = _selectedIds.Contains(item.Id);
        binding.SelectBox.IsEnabled = !locallyInstalled && !subscribed && !blockedByFilter;
        _suppressSelectionEvents = false;

        binding.ActionRow.Children.Clear();
        if (installedWp?.ProjectJsonPath is { Length: > 0 } projectPath)
        {
            binding.DownloadButton = null;
            binding.CanDownload = false;
            var applyBtn = new Button { Content = UiText.Get("设为壁纸"), Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, FontSize = 12, CornerRadius = new CornerRadius(6) };
            ApplyButtonStyle(applyBtn, "GlassCompactButtonStyle");
            ToolTipService.SetToolTip(applyBtn, UiText.Get("立即将这张已下载的壁纸设为桌面壁纸。"));
            applyBtn.Click += (_, _) => _wallpaperService?.SwitchWallpaper(projectPath);
            binding.ActionRow.Children.Add(applyBtn);

            var dirBtn = new Button { Content = UiText.Get("本地目录"), Height = 32, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, FontSize = 12, CornerRadius = new CornerRadius(6) };
            ApplyButtonStyle(dirBtn, "GlassCompactButtonStyle");
            ToolTipService.SetToolTip(dirBtn, UiText.Get("在文件资源管理器中定位这张壁纸的本地文件夹。"));
            dirBtn.Click += (_, _) => WallpaperItem.OpenWallpaperLocation(projectPath);
            binding.ActionRow.Children.Add(dirBtn);
        }
        else
        {
            var dlBtn = new Button
            {
                Content = subscribed ? UiText.Get("已提交下载") : UiText.Get("立即下载"),
                Height = 32,
                Padding = new Thickness(12, 0, 12, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                FontSize = 12,
                CornerRadius = new CornerRadius(6),
                IsEnabled = !subscribed && !_isBusy
            };
            ApplyButtonStyle(dlBtn, subscribed ? "GlassCompactButtonStyle" : "GlassPrimaryButtonStyle");
            binding.DownloadButton = dlBtn;
            binding.CanDownload = !subscribed;
            ToolTipService.SetToolTip(dlBtn, subscribed
                ? UiText.Get("已向 Steam 提交订阅并排队下载，请等待下载完成。")
                : UiText.Get("订阅这张壁纸并立即触发 Steam 高优先级下载。"));
            dlBtn.Click += async (_, _) => await SubscribeSingleCardAsync(item);
            binding.ActionRow.Children.Add(dlBtn);
        }

        var pageLink = new HyperlinkButton
        {
            Content = UiText.Get("工坊页"),
            Padding = new Thickness(4, 2, 4, 2),
            FontSize = 12,
            NavigateUri = new Uri($"https://steamcommunity.com/sharedfiles/filedetails/?id={item.Id}")
        };
        ToolTipService.SetToolTip(pageLink, UiText.Get("在浏览器中打开这张壁纸的 Steam 创意工坊页面。"));
        binding.ActionRow.Children.Add(pageLink);

        // Rich hover detail tooltip on the card & cover/title
        string detailTooltip = BuildItemDetailTooltip(item, locallyInstalled, subscribed, live);
        ToolTipService.SetToolTip(binding.Root, detailTooltip);
        ToolTipService.SetToolTip(binding.TitleBlock, detailTooltip);
    }

    private string BuildItemDetailTooltip(WorkshopRemoteItem item, bool locallyInstalled, bool subscribed, WorkshopDownloadStatus? live)
    {
        var lines = new List<string> { item.Title };
        string idText = item.Id.ToString(CultureInfo.InvariantCulture);
        lines.Add(UiText.Format($"工坊 ID：{idText}"));

        string stateText;
        if (locallyInstalled) stateText = UiText.Get("已下载并在本地壁纸库中");
        else if (live?.IsDownloading == true && live.BytesTotal > 0)
        {
            string d = WallpaperDiskSize.FormatCompact((long)Math.Min(live.BytesDownloaded, long.MaxValue));
            string t = WallpaperDiskSize.FormatCompact((long)Math.Min(live.BytesTotal, long.MaxValue));
            stateText = UiText.Format($"Steam 正在下载（{d} / {t}）");
        }
        else if (live?.IsDownloadPending == true) stateText = UiText.Get("已订阅，等待 Steam 开始下载");
        else if (subscribed) stateText = UiText.Get("已订阅");
        else stateText = UiText.Get("未订阅");
        lines.Add(UiText.Format($"当前状态：{stateText}"));

        var specParts = new List<string>();
        string typeName = LocalizedTypeName(item.WallpaperType);
        if (typeName.Length > 0) specParts.Add(typeName);
        if (!string.IsNullOrEmpty(item.Resolution)) specParts.Add(item.Resolution);
        specParts.Add(RatingLabels.WorkshopName(item.Rating));
        string sizeStr = item.FileSizeBytes > 0 ? WallpaperDiskSize.FormatCompact(item.FileSizeBytes) : UiText.Get("大小未知");
        specParts.Add(sizeStr);
        lines.Add(string.Join(" · ", specParts));

        ulong subs = item.Subscriptions;
        ulong favs = item.Favorites;
        uint up = item.VotesUp;
        uint down = item.VotesDown;
        int pct = item.ApprovalPercent;
        lines.Add(UiText.Format($"热度：{subs:N0} 订阅 · {favs:N0} 收藏 · {pct}% 好评（+{up:N0} / -{down:N0}）"));

        if (item.OwnerSteamId != 0)
        {
            string? authorName = _viewModel.CachedWorkshopAuthorName(item.OwnerSteamId);
            string ownerText = string.IsNullOrWhiteSpace(authorName)
                ? item.OwnerSteamId.ToString(CultureInfo.InvariantCulture)
                : $"{authorName} ({item.OwnerSteamId})";
            lines.Add(UiText.Format($"工坊作者：{ownerText}"));
        }

        if (item.CreatedUnix > 0)
        {
            string created = DateTimeOffset.FromUnixTimeSeconds(item.CreatedUnix).ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (item.UpdatedUnix > item.CreatedUnix)
            {
                string updated = DateTimeOffset.FromUnixTimeSeconds(item.UpdatedUnix).ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                lines.Add(UiText.Format($"发布：{created} · 更新：{updated}"));
            }
            else
            {
                lines.Add(UiText.Format($"发布日期：{created}"));
            }
        }

        if (item.Tags.Length > 0)
        {
            string joinedTags = string.Join(", ", item.Tags.Take(10));
            lines.Add(UiText.Format($"标签：{joinedTags}"));
        }

        if (!string.IsNullOrWhiteSpace(item.CleanDescription))
        {
            lines.Add("");
            lines.Add(item.CleanDescription);
        }
        return string.Join("\n", lines);
    }

    private void SelectAllUnsubscribed()
    {
        var filter = BuildActiveCandidateFilter();
        _selectedIds.Clear();
        foreach (var item in _currentItems)
        {
            if (!IsLocallyInstalled(item) && !item.IsSubscribedOnSteam && !_trackedDownloads.Contains(item.Id) && filter.Allows(item))
                _selectedIds.Add(item.Id);
        }
        foreach (var binding in _cardBindings.Values) ApplyCardStatusAndActions(binding);
        UpdateSelectionSummary();
    }

    private WorkshopCandidateFilter BuildActiveCandidateFilter()
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_typeVideoCheck.IsChecked == true) allowed.Add("video");
        if (_typeSceneCheck.IsChecked == true) allowed.Add("scene");
        if (_typeWebCheck.IsChecked == true) allowed.Add("web");
        if (_typeAppCheck.IsChecked == true) allowed.Add("application");
        // If user unchecked all 4 or checked all 4, treat as unrestricted (or keep non-empty subset)
        IReadOnlySet<string>? types = allowed.Count is 0 or 4 ? null : allowed;
        long? maxBytes = (_maxSizeBox.SelectedItem as SizeCapChoice)?.MaxBytes;
        return new WorkshopCandidateFilter(types, maxBytes);
    }

    private void ClearSelection()
    {
        _selectedIds.Clear();
        foreach (var binding in _cardBindings.Values) ApplyCardStatusAndActions(binding);
        UpdateSelectionSummary();
    }

    private void UpdateSelectionSummary()
    {
        if (_isScreenshotMode)
        {
            UpdateScreenshotSelectionSummary();
            return;
        }
        int count = _selectedIds.Count;
        long totalBytes = _currentItems.Where(i => _selectedIds.Contains(i.Id)).Sum(i => Math.Max(0L, i.FileSizeBytes));
        if (count == 0)
        {
            _selectionSummaryText.Text = UiText.Get("未勾选候选壁纸");
            _subscribeSelectedButton.Content = UiText.Get("订阅并下载所选");
            _subscribeSelectedButton.IsEnabled = false;
        }
        else
        {
            if (totalBytes > 0)
            {
                string sizeStr = WallpaperDiskSize.FormatCompact(totalBytes);
                _selectionSummaryText.Text = UiText.Format($"已选 {count:N0} 项 · 预计下载 {sizeStr}");
            }
            else
            {
                _selectionSummaryText.Text = UiText.Format($"已选 {count:N0} 项");
            }
            _subscribeSelectedButton.Content = UiText.Format($"订阅并下载所选（{count:N0}）");
            _subscribeSelectedButton.IsEnabled = !_isBusy;
        }
    }

    private bool IsLocallyInstalled(WorkshopRemoteItem item) =>
        _viewModel.FindInstalledWallpaperByWorkshopId(item.Id) is not null;

    private static Windows.UI.Color ResolveCoverBadgeBackground()
    {
        if (Application.Current?.Resources.TryGetValue("CoverBadgeBackground", out var res) == true)
        {
            if (res is SolidColorBrush brush) return brush.Color;
            if (res is Windows.UI.Color color) return color;
        }
        return ColorHelper.FromArgb(0xB3, 0x0A, 0x0F, 0x18);
    }

    private static Windows.UI.Color ResolveCoverBadgeForeground()
    {
        if (Application.Current?.Resources.TryGetValue("CoverBadgeForeground", out var res) == true)
        {
            if (res is SolidColorBrush brush) return brush.Color;
            if (res is Windows.UI.Color color) return color;
        }
        return ColorHelper.FromArgb(0xFF, 0xF2, 0xF6, 0xFC);
    }

    private static CornerRadius ResolveBadgeCornerRadius()
    {
        if (Application.Current?.Resources.TryGetValue("BadgeCornerRadius", out var res) == true)
        {
            if (res is CornerRadius cr) return cr;
            if (res is double d) return new CornerRadius(d);
        }
        return new CornerRadius(4);
    }

    private static Stretch FillPreviewStretch() => Stretch.Uniform;

    private static Border MakeOverlayPill(string text, Brush background, Brush foreground, CornerRadius cornerRadius)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = foreground
        };
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(label, FontNumeralAlignment.Tabular);
        return new Border
        {
            Background = background,
            CornerRadius = cornerRadius,
            Padding = new Thickness(6, 2, 6, 2),
            Child = label
        };
    }

    private static string LocalizedTypeName(string? type) => (type ?? "").ToLowerInvariant() switch
    {
        "scene" => UiText.Get("场景"),
        "video" => UiText.Get("视频"),
        "web" => UiText.Get("网页"),
        "application" => UiText.Get("应用程序"),
        "preset" => UiText.Get("预设"),
        _ => ""
    };

    private static string FormatCompactCount(ulong value)
    {
        if (UiText.IsEnglish)
        {
            if (value >= 1_000_000) return $"{value / 1_000_000.0:0.#}M";
            if (value >= 1_000) return $"{value / 1_000.0:0.#}K";
            return value.ToString("N0", CultureInfo.InvariantCulture);
        }
        if (value >= 10_000) return $"{value / 10_000.0:0.#}万";
        return value.ToString("N0", CultureInfo.InvariantCulture);
    }

    private static string FormatSteamError(Exception error) =>
        WorkshopDiagnostics.Classify(error).FormatCompactLine();
}
