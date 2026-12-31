using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Classification;
using WallArchivist.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using WinRT.Interop;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
    private async Task RunBatchScreenshotSearchAsync()
    {
        if (_screenshotBusy || IsClosingOrHidden || _screenshotCoordinator is null) return;
        var targets = _screenshotCoordinator.Cards.Where(c => !c.IsSkipped).ToArray();
        if (targets.Length == 0)
        {
            ShowScreenshotStatus(UiText.Get("没有可搜索的卡片（全部已跳过或列表为空）。"));
            return;
        }

        ReplaceScreenshotOpCts(out var localCts);
        var ct = localCts.Token;
        int hideEpoch = Volatile.Read(ref _hideEpoch);

        var filter = BuildScreenshotCandidateFilter();
        _screenshotCoordinator.SetFilter(filter);
        var sort = (_screenshotSortBox.SelectedItem as ScreenshotSortChoice)?.Sort ?? WorkshopSearchSort.Relevance;
        string? typeTag = filter.SingleRequiredTypeTag;

        try
        {
            int count = targets.Length;
            SetScreenshotBusy(true, UiText.Format($"正在为 {count:N0} 张卡片搜索工坊并比对封面…"));
            var progress = new Progress<string>(msg => { if (!IsClosingOrHidden) ShowScreenshotStatus(msg); });

            await _screenshotCoordinator.SearchCardsAsync(
                targets,
                sort,
                typeTag,
                _ratingFilter,
                maxCandidatesPerCard: 4,
                progress,
                onCardUpdated: _ => DispatcherQueue.TryEnqueue(ScheduleScreenshotRedraw),
                ct);

            if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested) return;
            _screenshotRedrawTimer?.Stop();
            _screenshotRedrawPending = false;
            RenderScreenshotGroups();
            UpdateScreenshotSelectionSummary();

            var summary = _screenshotCoordinator.BuildSummary();
            int highCount = targets.Count(c => c.TopConfidence == ScreenshotMatchConfidence.High);
            int revCount = summary.NeedsReviewCount;
            ShowScreenshotStatus(UiText.Format($"批量搜索与封面比对完成：高可信 {highCount:N0} 项，待确认 {revCount:N0} 项。核对无误后再点“订阅并下载所选”。"));
        }
        catch (OperationCanceledException)
        {
            if (!IsClosingOrHidden)
            {
                RenderScreenshotGroups();
                UpdateScreenshotSelectionSummary();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!IsClosingOrHidden)
                ShowScreenshotStatus(FormatFriendlyError(ex));
        }
        finally
        {
            if (ReferenceEquals(_screenshotOpCts, localCts))
                SetScreenshotBusy(false);
        }
    }

    private async Task RetrySingleScreenshotCardAsync(ScreenshotSourceCard card)
    {
        if (_screenshotBusy || IsClosingOrHidden || _screenshotCoordinator is null) return;
        ReplaceScreenshotOpCts(out var localCts);
        var ct = localCts.Token;
        int hideEpoch = Volatile.Read(ref _hideEpoch);

        var filter = BuildScreenshotCandidateFilter();
        _screenshotCoordinator.SetFilter(filter);
        var sort = (_screenshotSortBox.SelectedItem as ScreenshotSortChoice)?.Sort ?? WorkshopSearchSort.Relevance;
        string? typeTag = filter.SingleRequiredTypeTag;

        try
        {
            card.IsSkipped = false;
            string term = card.EditableQuery;
            SetScreenshotBusy(true, string.IsNullOrWhiteSpace(term)
                ? UiText.Get("正在重搜当前卡片…")
                : UiText.Format($"正在重搜「{term}」并比对封面…"));
            await _screenshotCoordinator.SearchSingleCardAsync(card, sort, typeTag, _ratingFilter, maxCandidatesPerCard: 5, ct);
            if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested) return;
            RenderScreenshotGroups();
            UpdateScreenshotSelectionSummary();

            int found = card.Candidates.Count;
            ShowScreenshotStatus(found > 0
                ? UiText.Format($"重搜完成：返回 {found:N0} 个候选并已按封面排序。")
                : UiText.Get("工坊未返回匹配结果，可尝试缩短关键词后再试。"));
        }
        catch (OperationCanceledException)
        {
            if (!IsClosingOrHidden)
            {
                RenderScreenshotGroups();
                UpdateScreenshotSelectionSummary();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!IsClosingOrHidden)
                ShowScreenshotStatus(FormatFriendlyError(ex));
        }
        finally
        {
            if (ReferenceEquals(_screenshotOpCts, localCts))
                SetScreenshotBusy(false);
        }
    }

    private async Task MatchCardAgainstLocalLibraryAsync(ScreenshotSourceCard card)
    {
        if (_screenshotBusy || IsClosingOrHidden || _screenshotCoordinator is null) return;
        if (card.CoverProfile is null)
        {
            ShowScreenshotStatus(UiText.Get("该卡片缺少有效封面，无法与本地壁纸库预览比对。"));
            return;
        }

        ReplaceScreenshotOpCts(out var localCts);
        var ct = localCts.Token;
        int hideEpoch = Volatile.Read(ref _hideEpoch);

        try
        {
            SetScreenshotBusy(true, UiText.Get("正在与本地已入库壁纸预览进行视觉比对（不联网、不反搜工坊）…"));
            var allLocal = _options.GetAllWallpapersSnapshot?.Invoke() ?? [];
            var matches = await _screenshotCoordinator.MatchAgainstLocalLibraryAsync(
                card,
                allLocal,
                (path, token) => ScreenshotOcrService.DecodeImageFileAsync(path, token),
                maxMatches: 4,
                ct);
            if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested) return;
            _localMatchResults[card.Key] = matches;
            RenderScreenshotGroups();
            int hitCount = matches.Count;
            ShowScreenshotStatus(hitCount > 0
                ? UiText.Format($"本地壁纸库中找到 {hitCount:N0} 张相似预览图（仅比对本地已入库壁纸，不代表全工坊以图搜图）。")
                : UiText.Get("本地壁纸库中未找到相似预览图，可在左侧输入关键词搜索 Steam 工坊。"));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!IsClosingOrHidden)
                ShowScreenshotStatus(UiText.Format($"本地预览比对失败。{ex.Message}"));
        }
        finally
        {
            if (ReferenceEquals(_screenshotOpCts, localCts))
                SetScreenshotBusy(false);
        }
    }

    private void SelectAllHighConfidenceScreenshot()
    {
        if (_screenshotCoordinator is null) return;
        int count = _screenshotCoordinator.SelectAllHighConfidence();
        // Enforce active rating safety filter after auto-selection.
        foreach (var card in _screenshotCoordinator.Cards)
        {
            if (card.SelectedCandidateId is { } id
                && card.Candidates.FirstOrDefault(c => c.Item.Id == id) is { } chosen
                && !CanPreview(chosen.Item.Rating))
            {
                card.SelectedCandidateId = null;
                count = Math.Max(0, count - 1);
            }
        }
        RenderScreenshotGroups();
        UpdateScreenshotSelectionSummary();
        ShowScreenshotStatus(count > 0
            ? UiText.Format($"已勾选 {count:N0} 个高可信来源的首选壁纸（已自动跳过已入库、已订阅与待确认项）。")
            : UiText.Get("当前没有可自动勾选的未订阅高可信项，请人工核对候选项。"));
    }

    private void ClearScreenshotSelections()
    {
        _screenshotCoordinator?.ClearSelections();
        RenderScreenshotGroups();
        UpdateScreenshotSelectionSummary();
    }

    private void SubscribeScreenshotSelected()
    {
        if (_screenshotBusy || IsClosingOrHidden || _screenshotCoordinator is null) return;
        var summary = _screenshotCoordinator.BuildSummary();
        var toEnqueue = new List<WorkshopBrowseItem>();
        var seen = new HashSet<ulong>();
        foreach (ulong id in summary.WillSubscribeIds)
        {
            if (!seen.Add(id)) continue;
            if (_options.IsLocallyInstalled?.Invoke(id) == true || IsItemQueuedOrSubscribed(id))
                continue;

            WorkshopRemoteItem? remote = null;
            foreach (var card in _screenshotCoordinator.Cards)
            {
                var found = card.Candidates.FirstOrDefault(c => c.Item.Id == id);
                if (found is not null)
                {
                    remote = found.Item;
                    break;
                }
            }
            if (remote is null || !CanPreview(remote.Rating)) continue;
            toEnqueue.Add(new WorkshopBrowseItem(remote));
        }

        if (toEnqueue.Count == 0)
        {
            ShowScreenshotStatus(UiText.Get("当前没有需要新增订阅的壁纸。"));
            return;
        }

        EnqueueItems(toEnqueue, startImmediately: true);
        RefreshScreenshotCandidateStates();
        ShowScreenshotStatus(UiText.Format($"已将 {toEnqueue.Count:N0} 张去重后的壁纸加入下载队列，可在右上角队列气泡查看进度。"));
    }

    private void RefreshScreenshotCandidateStates()
    {
        if (!_screenshotInitialized || IsClosingOrHidden) return;
        if (_activeTab == WorkshopBrowserTab.Screenshot)
        {
            RenderScreenshotGroups();
            UpdateScreenshotSelectionSummary();
        }
    }

    private void UpdateScreenshotSelectionSummary()
    {
        if (!_screenshotInitialized || IsClosingOrHidden) return;
        if (_screenshotCoordinator is null || _screenshotCoordinator.Cards.Count == 0)
        {
            _screenshotSelectionSummaryText.Text = UiText.Get("尚未导入截图");
            _screenshotSubscribeBtn.Content = UiText.Get("订阅并下载所选");
            _screenshotSubscribeBtn.IsEnabled = false;
            return;
        }

        var s = _screenshotCoordinator.BuildSummary();
        int selGroups = s.SelectedGroups;
        int unique = s.UniqueSelectedCount;
        int owned = s.AlreadyInstalledOrSubscribedCount;
        int review = s.NeedsReviewCount;
        int willNew = s.WillSubscribeIds.Count(id => _options.IsLocallyInstalled?.Invoke(id) != true && !IsItemQueuedOrSubscribed(id));

        string baseSummary = selGroups != unique
            ? UiText.Format($"已选 {selGroups:N0} 来源（去重 {unique:N0} 张） · 已入库/订阅 {owned:N0} · 待确认 {review:N0} · 将新增 {willNew:N0}")
            : UiText.Format($"已选 {unique:N0} · 已入库/订阅 {owned:N0} · 待确认 {review:N0} · 将新增 {willNew:N0}");

        if (s.EstimatedDownloadBytes > 0 && willNew > 0)
        {
            string sizeStr = WallpaperDiskSize.FormatCompact(s.EstimatedDownloadBytes);
            _screenshotSelectionSummaryText.Text = $"{baseSummary} · {sizeStr}";
        }
        else
        {
            _screenshotSelectionSummaryText.Text = baseSummary;
        }

        _screenshotSubscribeBtn.Content = willNew > 0
            ? UiText.Format($"订阅并下载所选（{willNew:N0}）")
            : UiText.Get("订阅并下载所选");
        _screenshotSubscribeBtn.IsEnabled = !_screenshotBusy && willNew > 0;
    }

    private void ShowZoomComparisonFlyout(FrameworkElement anchor, ScreenshotSourceCard sourceCard, RankedCandidateResult? candidate)
    {
        if (IsClosingOrHidden) return;
        TryHideFlyout(_activeScreenshotFlyout);

        var flyout = UiFlyouts.Decorate(new Flyout());
        _activeScreenshotFlyout = flyout;
        flyout.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeScreenshotFlyout, flyout))
                _activeScreenshotFlyout = null;
        };

        var root = new StackPanel { Spacing = 8, MaxWidth = 760 };
        var compareGrid = new Grid { ColumnSpacing = 12 };
        compareGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(340) });
        if (candidate is not null)
            compareGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(340) });

        var leftCol = new StackPanel { Spacing = 4 };
        var leftHeader = new TextBlock
        {
            Text = UiText.Format($"原截图封面（#{sourceCard.BatchNumber}-{sourceCard.CardIndexInBatch}）"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimaryBrush,
            IsTextSelectionEnabled = true
        };
        Typography.SetNumeralAlignment(leftHeader, FontNumeralAlignment.Tabular);
        leftCol.Children.Add(leftHeader);
        var srcImg = new Image { Width = 340, Height = 192, Stretch = Stretch.Uniform };
        if (_sourceCoverBitmaps.TryGetValue(sourceCard.Key, out var srcBmp))
            srcImg.Source = srcBmp;
        leftCol.Children.Add(new Border
        {
            Background = _cardBrush,
            CornerRadius = new CornerRadius(6),
            Child = srcImg
        });
        leftCol.Children.Add(new TextBlock
        {
            Text = sourceCard.Analysis.NormalizedText,
            FontSize = 12,
            LineHeight = 18,
            Foreground = _textSecondaryBrush,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        });
        compareGrid.Children.Add(leftCol);

        if (candidate is not null)
        {
            var rightCol = new StackPanel { Spacing = 4 };
            var rightHeader = new TextBlock
            {
                Text = UiText.Format($"工坊候选预览（ID {candidate.Item.Id}）"),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = _textPrimaryBrush,
                IsTextSelectionEnabled = true
            };
            Typography.SetNumeralAlignment(rightHeader, FontNumeralAlignment.Tabular);
            rightCol.Children.Add(rightHeader);
            var candImg = new Image { Width = 340, Height = 192, Stretch = Stretch.Uniform };
            if (CanPreview(candidate.Item.Rating))
                BindScreenshotCandidatePreview(candidate.Item, candImg, decodeHeight: 320);
            rightCol.Children.Add(new Border
            {
                Background = _cardBrush,
                CornerRadius = new CornerRadius(6),
                Child = candImg
            });
            string candType = LocalizedTypeName(candidate.Item.WallpaperType);
            string candSize = candidate.Item.FileSizeBytes > 0
                ? WallpaperDiskSize.FormatCompact(candidate.Item.FileSizeBytes)
                : UiText.Get("大小未知");
            string candRes = string.IsNullOrEmpty(candidate.Item.Resolution) ? "" : $" · {candidate.Item.Resolution}";
            string gifTag = _screenshotAnimatedPreviewIds.Contains(candidate.Item.Id) ? " · GIF" : "";
            var rightDetail = new TextBlock
            {
                Text = $"{candidate.Item.Title}\n{candType} · {candSize}{candRes}{gifTag} · {candidate.EvidenceSummary}",
                FontSize = 12,
                LineHeight = 18,
                Foreground = _textSecondaryBrush,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
            Typography.SetNumeralAlignment(rightDetail, FontNumeralAlignment.Tabular);
            rightCol.Children.Add(rightDetail);
            Grid.SetColumn(rightCol, 1);
            compareGrid.Children.Add(rightCol);
        }

        root.Children.Add(compareGrid);
        flyout.Content = root;
        flyout.ShowAt(anchor);
    }

    private void UpdateUnmatchedAlertBanner()
    {
        if (_screenshotCoordinator is null)
        {
            _unmatchedAlertBanner.Visibility = Visibility.Collapsed;
            return;
        }
        var unmatched = ScreenshotUnmatchedCollageExporter.SelectUnmatchedCards(
            _screenshotCoordinator.Cards,
            item => _screenshotCoordinator.IsInstalledOrSubscribed(item) || IsItemQueuedOrSubscribed(item.Id));
        if (unmatched.Count == 0)
        {
            _unmatchedAlertBanner.Visibility = Visibility.Collapsed;
            return;
        }

        int failed = unmatched.Count(c => c.SearchState == ScreenshotCardSearchState.Failed);
        int noHit = unmatched.Count(c => c.SearchState != ScreenshotCardSearchState.Failed && c.Candidates.Count == 0);
        int needReview = Math.Max(0, unmatched.Count - failed - noHit);
        int totalUnmatched = unmatched.Count;
        _unmatchedAlertText.Text = UiText.Format($"提示：有 {totalUnmatched:N0} 张卡片未能自动确认（无匹配 {noHit:N0} · 失败 {failed:N0} · 待核对 {needReview:N0}），可导出清单或拼一张大图直接发给你的 AI 辅助找词。");
        _unmatchedAlertBanner.Visibility = Visibility.Visible;
    }

    private void CopyUnmatchedReportTextToClipboard()
    {
        if (_screenshotCoordinator is null) return;
        var unmatched = ScreenshotUnmatchedCollageExporter.SelectUnmatchedCards(
            _screenshotCoordinator.Cards,
            item => _screenshotCoordinator.IsInstalledOrSubscribed(item) || IsItemQueuedOrSubscribed(item.Id));
        if (unmatched.Count == 0)
        {
            ShowScreenshotStatus(UiText.Get("当前没有未匹配或失败的卡片。"));
            return;
        }

        try
        {
            string text = ScreenshotUnmatchedCollageExporter.BuildUnmatchedReportText(unmatched);
            var pkg = new DataPackage();
            pkg.SetText(text);
            Clipboard.SetContent(pkg);
            int cnt = unmatched.Count;
            ShowScreenshotStatus(UiText.Format($"已复制 {cnt:N0} 张未匹配卡片的文字清单与 AI 提示词到剪贴板。"));
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            ShowScreenshotStatus(UiText.Format($"复制失败。{ex.Message}"));
        }
    }

    private async Task CopyUnmatchedCollageToClipboardAsync()
    {
        if (_screenshotCoordinator is null) return;
        var unmatched = ScreenshotUnmatchedCollageExporter.SelectUnmatchedCards(
            _screenshotCoordinator.Cards,
            item => _screenshotCoordinator.IsInstalledOrSubscribed(item) || IsItemQueuedOrSubscribed(item.Id));
        var collage = ScreenshotUnmatchedCollageExporter.BuildCollage(unmatched);
        if (collage is null)
        {
            ShowScreenshotStatus(UiText.Get("当前没有可拼图的未匹配卡片。"));
            return;
        }

        try
        {
            byte[] png = await ScreenshotOcrService.EncodeBgraToPngBytesAsync(collage.BgraPixels, collage.Width, collage.Height);
            string tempFile = Path.Combine(Path.GetTempPath(), $"wallarchivist-unmatched-{DateTime.Now:yyyyMMdd-HHmmss}.png");
            await File.WriteAllBytesAsync(tempFile, png);
            var storageFile = await StorageFile.GetFileFromPathAsync(tempFile);
            var pkg = new DataPackage();
            pkg.SetBitmap(RandomAccessStreamReference.CreateFromFile(storageFile));
            pkg.SetText(collage.ReportText);
            Clipboard.SetContent(pkg);
            int cnt = collage.TileCount;
            ShowScreenshotStatus(UiText.Format($"已将 {cnt:N0} 张未匹配壁纸拼成带编号大图并复制到剪贴板，可直接 Ctrl+V 发给 AI。"));
        }
        catch (Exception ex) when (ex is IOException or COMException or InvalidOperationException)
        {
            ShowScreenshotStatus(UiText.Format($"复制未匹配拼图失败。{ex.Message}"));
        }
    }

    private async Task SaveUnmatchedCollageAndReportAsync()
    {
        if (_screenshotCoordinator is null) return;
        var unmatched = ScreenshotUnmatchedCollageExporter.SelectUnmatchedCards(
            _screenshotCoordinator.Cards,
            item => _screenshotCoordinator.IsInstalledOrSubscribed(item) || IsItemQueuedOrSubscribed(item.Id));
        var collage = ScreenshotUnmatchedCollageExporter.BuildCollage(unmatched);
        if (collage is null)
        {
            ShowScreenshotStatus(UiText.Get("当前没有可导出的未匹配卡片。"));
            return;
        }

        try
        {
            string filePrefix = UiText.IsEnglish ? "WallArchivist-unmatched-collage" : "WallArchivist-未匹配壁纸拼图";
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.PicturesLibrary,
                SuggestedFileName = $"{filePrefix}-{DateTime.Now:yyyyMMdd-HHmm}"
            };
            picker.FileTypeChoices.Add("PNG Image", [".png"]);
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var file = await picker.PickSaveFileAsync();
            if (file is null) return;

            byte[] png = await ScreenshotOcrService.EncodeBgraToPngBytesAsync(collage.BgraPixels, collage.Width, collage.Height);
            await File.WriteAllBytesAsync(file.Path, png);

            string reportPath = Path.ChangeExtension(file.Path, ".txt");
            await File.WriteAllTextAsync(reportPath, collage.ReportText, new UTF8Encoding(false));

            int cnt = collage.TileCount;
            string savedName = file.Name;
            ShowScreenshotStatus(UiText.Format($"已保存 {cnt:N0} 张未匹配拼图（{savedName}）与同名文字清单，可直接发给 AI 识图。"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException)
        {
            ShowScreenshotStatus(UiText.Format($"保存未匹配拼图失败。{ex.Message}"));
        }
    }
}
