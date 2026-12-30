using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Classification;
using WallArchivist.Services;
using WallArchivist.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;
using WinRT.Interop;

namespace WallArchivist.Views;

internal sealed partial class WorkshopSubscribeDialog
{
    private async Task RunBatchScreenshotSearchAsync()
    {
        if (_isBusy || _screenshotCoordinator is null) return;
        var targets = _screenshotCoordinator.Cards.Where(c => !c.IsSkipped).ToArray();
        if (targets.Length == 0)
        {
            ShowStatus(UiText.Get("没有可搜索的卡片（全部已跳过或列表为空）。"));
            return;
        }

        _activeOpCts?.Cancel();
        _activeOpCts?.Dispose();
        var localCts = new CancellationTokenSource();
        _activeOpCts = localCts;
        var ct = localCts.Token;

        var filter = BuildActiveCandidateFilter();
        _screenshotCoordinator.SetFilter(filter);
        var sort = (_sortBox.SelectedItem as SortChoice)?.Sort ?? WorkshopSearchSort.Relevance;
        string? typeTag = filter.SingleRequiredTypeTag;

        try
        {
            int count = targets.Length;
            SetBusy(true, UiText.Format($"正在为 {count:N0} 张卡片搜索工坊并比对封面…"));
            var progress = new Progress<string>(msg => { if (!_dialogClosed) ShowStatus(msg); });

            await _screenshotCoordinator.SearchCardsAsync(
                targets,
                sort,
                typeTag,
                _ratingFilter,
                maxCandidatesPerCard: 4,
                progress,
                onCardUpdated: _ => DispatcherQueue.TryEnqueue(ScheduleScreenshotRedraw),
                ct);

            if (_dialogClosed || ct.IsCancellationRequested) return;
            _screenshotRedrawTimer?.Stop();
            _screenshotRedrawPending = false;
            RenderScreenshotGroups();
            UpdateSelectionSummary();

            var summary = _screenshotCoordinator.BuildSummary();
            int highCount = targets.Count(c => c.TopConfidence == ScreenshotMatchConfidence.High);
            int revCount = summary.NeedsReviewCount;
            ShowStatus(UiText.Format($"批量搜索与封面比对完成：高可信 {highCount:N0} 项，待确认 {revCount:N0} 项。核对无误后再点“订阅并下载所选”。"));
        }
        catch (OperationCanceledException)
        {
            if (!_dialogClosed)
            {
                RenderScreenshotGroups();
                UpdateSelectionSummary();
            }
        }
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

    private async Task RetrySingleScreenshotCardAsync(ScreenshotSourceCard card)
    {
        if (_isBusy || _dialogClosed || _screenshotCoordinator is null) return;
        _activeOpCts?.Cancel();
        _activeOpCts?.Dispose();
        var localCts = new CancellationTokenSource();
        _activeOpCts = localCts;
        var ct = localCts.Token;

        var filter = BuildActiveCandidateFilter();
        _screenshotCoordinator.SetFilter(filter);
        var sort = (_sortBox.SelectedItem as SortChoice)?.Sort ?? WorkshopSearchSort.Relevance;
        string? typeTag = filter.SingleRequiredTypeTag;

        try
        {
            card.IsSkipped = false;
            string term = card.EditableQuery;
            SetBusy(true, string.IsNullOrWhiteSpace(term)
                ? UiText.Get("正在重搜当前卡片…")
                : UiText.Format($"正在重搜「{term}」并比对封面…"));
            await _screenshotCoordinator.SearchSingleCardAsync(card, sort, typeTag, _ratingFilter, maxCandidatesPerCard: 5, ct);
            if (_dialogClosed || ct.IsCancellationRequested) return;
            RenderScreenshotGroups();
            UpdateSelectionSummary();

            int found = card.Candidates.Count;
            ShowStatus(found > 0
                ? UiText.Format($"重搜完成：返回 {found:N0} 个候选并已按封面排序。")
                : UiText.Get("工坊未返回匹配结果，可尝试缩短关键词后再试。"));
        }
        catch (OperationCanceledException)
        {
            if (!_dialogClosed)
            {
                RenderScreenshotGroups();
                UpdateSelectionSummary();
            }
        }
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

    private async Task MatchCardAgainstLocalLibraryAsync(ScreenshotSourceCard card)
    {
        if (_isBusy || _dialogClosed || _screenshotCoordinator is null) return;
        if (card.CoverProfile is null)
        {
            ShowStatus(UiText.Get("该卡片缺少有效封面，无法与本地壁纸库预览比对。"));
            return;
        }

        _activeOpCts?.Cancel();
        _activeOpCts?.Dispose();
        var localCts = new CancellationTokenSource();
        _activeOpCts = localCts;
        var ct = localCts.Token;

        try
        {
            SetBusy(true, UiText.Get("正在与本地已入库壁纸预览进行视觉比对（不联网、不反搜工坊）…"));
            var allLocal = _viewModel.AllWallpapersSnapshot;
            var matches = await _screenshotCoordinator.MatchAgainstLocalLibraryAsync(
                card,
                allLocal,
                (path, token) => ScreenshotOcrService.DecodeImageFileAsync(path, token),
                maxMatches: 4,
                ct);
            if (_dialogClosed || ct.IsCancellationRequested) return;
            _localMatchResults[card.Key] = matches;
            RenderScreenshotGroups();
            int hitCount = matches.Count;
            ShowStatus(hitCount > 0
                ? UiText.Format($"本地壁纸库中找到 {hitCount:N0} 张相似预览图（仅比对本地已入库壁纸，不代表全工坊以图搜图）。")
                : UiText.Get("本地壁纸库中未找到相似预览图，可在左侧输入关键词搜索 Steam 工坊。"));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_dialogClosed)
                ShowStatus(UiText.Format($"本地预览比对失败。{ex.Message}"));
        }
        finally
        {
            if (ReferenceEquals(_activeOpCts, localCts))
                SetBusy(false);
        }
    }

    private void SelectAllHighConfidenceScreenshot()
    {
        if (_screenshotCoordinator is null) return;
        int count = _screenshotCoordinator.SelectAllHighConfidence();
        RenderScreenshotGroups();
        UpdateSelectionSummary();
        ShowStatus(count > 0
            ? UiText.Format($"已勾选 {count:N0} 个高可信来源的首选壁纸（已自动跳过已入库、已订阅与待确认项）。")
            : UiText.Get("当前没有可自动勾选的未订阅高可信项，请人工核对候选项。"));
    }

    private void ClearScreenshotSelections()
    {
        _screenshotCoordinator?.ClearSelections();
        RenderScreenshotGroups();
        UpdateSelectionSummary();
    }

    private async Task SubscribeScreenshotSelectedAsync()
    {
        if (_isBusy || _dialogClosed || _screenshotCoordinator is null) return;
        var summary = _screenshotCoordinator.BuildSummary();
        if (summary.WillSubscribeIds.Length == 0)
        {
            ShowStatus(UiText.Get("当前没有需要新增订阅的壁纸。"));
            return;
        }

        _activeOpCts?.Cancel();
        _activeOpCts?.Dispose();
        var localCts = new CancellationTokenSource();
        _activeOpCts = localCts;
        var ct = localCts.Token;

        try
        {
            int count = summary.WillSubscribeIds.Length;
            SetBusy(true, UiText.Format($"正在提交 {count:N0} 张去重后的工坊订阅并触发下载…"));
            await ExecuteSubscribeIdsAsync(summary.WillSubscribeIds, expandCollections: false, singleAutoApply: false, ct);
            if (_dialogClosed || ct.IsCancellationRequested) return;
            RefreshScreenshotCandidateStates();
            UpdateSelectionSummary();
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

    private void RefreshScreenshotCandidateStates()
    {
        if (!_isScreenshotMode) return;
        RenderScreenshotGroups();
        UpdateSelectionSummary();
    }

    private void UpdateScreenshotSelectionSummary()
    {
        if (_screenshotCoordinator is null || _screenshotCoordinator.Cards.Count == 0)
        {
            _selectionSummaryText.Text = UiText.Get("尚未导入截图");
            _subscribeSelectedButton.Content = UiText.Get("订阅并下载所选");
            _subscribeSelectedButton.IsEnabled = false;
            return;
        }

        var s = _screenshotCoordinator.BuildSummary();
        int selGroups = s.SelectedGroups;
        int unique = s.UniqueSelectedCount;
        int owned = s.AlreadyInstalledOrSubscribedCount;
        int review = s.NeedsReviewCount;
        int willNew = s.WillSubscribeCount;

        string baseSummary = selGroups != unique
            ? UiText.Format($"已选 {selGroups:N0} 来源（去重 {unique:N0} 张） · 已入库/订阅 {owned:N0} · 待确认 {review:N0} · 将新增 {willNew:N0}")
            : UiText.Format($"已选 {unique:N0} · 已入库/订阅 {owned:N0} · 待确认 {review:N0} · 将新增 {willNew:N0}");

        if (s.EstimatedDownloadBytes > 0 && willNew > 0)
        {
            string sizeStr = WallpaperDiskSize.FormatCompact(s.EstimatedDownloadBytes);
            _selectionSummaryText.Text = $"{baseSummary} · {sizeStr}";
        }
        else
        {
            _selectionSummaryText.Text = baseSummary;
        }

        _subscribeSelectedButton.Content = willNew > 0
            ? UiText.Format($"订阅并下载所选（{willNew:N0}）")
            : UiText.Get("订阅并下载所选");
        _subscribeSelectedButton.IsEnabled = !_isBusy && willNew > 0;
    }

    private void ShowZoomComparisonFlyout(FrameworkElement anchor, ScreenshotSourceCard sourceCard, RankedCandidateResult? candidate)
    {
        var flyout = UiFlyouts.Decorate(new Flyout());
        var cardBrush = _cardBrush;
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
            IsTextSelectionEnabled = true
        };
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(leftHeader, FontNumeralAlignment.Tabular);
        leftCol.Children.Add(leftHeader);
        var srcImg = new Image { Width = 340, Height = 192, Stretch = Stretch.Uniform };
        if (_sourceCoverBitmaps.TryGetValue(sourceCard.Key, out var srcBmp))
            srcImg.Source = srcBmp;
        leftCol.Children.Add(new Border
        {
            Background = cardBrush,
            CornerRadius = new CornerRadius(6),
            Child = srcImg
        });
        leftCol.Children.Add(new TextBlock
        {
            Text = sourceCard.Analysis.NormalizedText,
            FontSize = 12,
            LineHeight = 18,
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
                IsTextSelectionEnabled = true
            };
            Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(rightHeader, FontNumeralAlignment.Tabular);
            rightCol.Children.Add(rightHeader);
            var candImg = new Image { Width = 340, Height = 192, Stretch = Stretch.Uniform };
            if (TryGetCachedBitmap(candidate.Item.Id, out var cBmp))
                AttachCachedBitmap(candidate.Item.Id, candImg, cBmp);
            else
            {
                byte[]? preloaded = _screenshotCoordinator is not null &&
                    _screenshotCoordinator.TryGetCachedPreviewBytes(candidate.Item.Id, out var cachedBytes) && cachedBytes is { Length: > 0 }
                    ? cachedBytes : null;
                _ = LoadWorkshopPreviewAsync(candidate.Item, candImg, decodeHeight: 320, preloaded, _screenshotRenderCts.Token);
            }
            rightCol.Children.Add(new Border
            {
                Background = cardBrush,
                CornerRadius = new CornerRadius(6),
                Child = candImg
            });
            string candType = LocalizedTypeName(candidate.Item.WallpaperType);
            string candSize = candidate.Item.FileSizeBytes > 0
                ? WallpaperDiskSize.FormatCompact(candidate.Item.FileSizeBytes)
                : UiText.Get("大小未知");
            string candRes = string.IsNullOrEmpty(candidate.Item.Resolution) ? "" : $" · {candidate.Item.Resolution}";
            string gifTag = _animatedPreviewIds.Contains(candidate.Item.Id) ? " · GIF" : "";
            var rightDetail = new TextBlock
            {
                Text = $"{candidate.Item.Title}\n{candType} · {candSize}{candRes}{gifTag} · {candidate.EvidenceSummary}",
                FontSize = 12,
                LineHeight = 18,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
            Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(rightDetail, FontNumeralAlignment.Tabular);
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
            item => _screenshotCoordinator.IsInstalledOrSubscribed(item));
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
            item => _screenshotCoordinator.IsInstalledOrSubscribed(item));
        if (unmatched.Count == 0)
        {
            ShowStatus(UiText.Get("当前没有未匹配或失败的卡片。"));
            return;
        }

        try
        {
            string text = ScreenshotUnmatchedCollageExporter.BuildUnmatchedReportText(unmatched);
            var pkg = new DataPackage();
            pkg.SetText(text);
            Clipboard.SetContent(pkg);
            int cnt = unmatched.Count;
            ShowStatus(UiText.Format($"已复制 {cnt:N0} 张未匹配卡片的文字清单与 AI 提示词到剪贴板。"));
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            ShowStatus(UiText.Format($"复制失败。{ex.Message}"));
        }
    }

    private async Task CopyUnmatchedCollageToClipboardAsync()
    {
        if (_screenshotCoordinator is null) return;
        var unmatched = ScreenshotUnmatchedCollageExporter.SelectUnmatchedCards(
            _screenshotCoordinator.Cards,
            item => _screenshotCoordinator.IsInstalledOrSubscribed(item));
        var collage = ScreenshotUnmatchedCollageExporter.BuildCollage(unmatched);
        if (collage is null)
        {
            ShowStatus(UiText.Get("当前没有可拼图的未匹配卡片。"));
            return;
        }

        try
        {
            byte[] png = await ScreenshotOcrService.EncodeBgraToPngBytesAsync(collage.BgraPixels, collage.Width, collage.Height);
            string tempFile = Path.Combine(Path.GetTempPath(), $"wallarchivist-unmatched-{DateTime.Now:yyyyMMdd-HHmmss}.png");
            await File.WriteAllBytesAsync(tempFile, png);
            var storageFile = await StorageFile.GetFileFromPathAsync(tempFile);
            var pkg = new DataPackage();
            pkg.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromFile(storageFile));
            pkg.SetText(collage.ReportText);
            Clipboard.SetContent(pkg);
            int cnt = collage.TileCount;
            ShowStatus(UiText.Format($"已将 {cnt:N0} 张未匹配壁纸拼成带编号大图并复制到剪贴板，可直接 Ctrl+V 发给 AI。"));
        }
        catch (Exception ex) when (ex is IOException or COMException or InvalidOperationException)
        {
            ShowStatus(UiText.Format($"复制未匹配拼图失败。{ex.Message}"));
        }
    }

    private async Task SaveUnmatchedCollageAndReportAsync()
    {
        if (_screenshotCoordinator is null) return;
        var unmatched = ScreenshotUnmatchedCollageExporter.SelectUnmatchedCards(
            _screenshotCoordinator.Cards,
            item => _screenshotCoordinator.IsInstalledOrSubscribed(item));
        var collage = ScreenshotUnmatchedCollageExporter.BuildCollage(unmatched);
        if (collage is null)
        {
            ShowStatus(UiText.Get("当前没有可导出的未匹配卡片。"));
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
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_ownerWindow));
            var file = await picker.PickSaveFileAsync();
            if (file is null) return;

            byte[] png = await ScreenshotOcrService.EncodeBgraToPngBytesAsync(collage.BgraPixels, collage.Width, collage.Height);
            await File.WriteAllBytesAsync(file.Path, png);

            string reportPath = Path.ChangeExtension(file.Path, ".txt");
            await File.WriteAllTextAsync(reportPath, collage.ReportText, new System.Text.UTF8Encoding(false));

            int cnt = collage.TileCount;
            string savedName = file.Name;
            ShowStatus(UiText.Format($"已保存 {cnt:N0} 张未匹配拼图（{savedName}）与同名文字清单，可直接发给 AI 识图。"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException)
        {
            ShowStatus(UiText.Format($"保存未匹配拼图失败。{ex.Message}"));
        }
    }
}
