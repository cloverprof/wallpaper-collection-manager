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
    private void RenderScreenshotGroups()
    {
        if (!_isScreenshotMode || _dialogClosed) return;

        try { _screenshotRenderCts.Cancel(); }
        catch (ObjectDisposedException) { }
        _screenshotRenderCts.Dispose();
        _screenshotRenderCts = new CancellationTokenSource();

        if (!_ocrProbed)
            UpdateOcrBanner(ScreenshotOcrService.ProbeOcrAvailability());

        _screenshotGroupsHost.Children.Clear();
        _screenshotRowControls.Clear();
        _screenshotCardBorders.Clear();
        var cards = _screenshotCoordinator?.Cards;
        if (cards is null || cards.Count == 0)
        {
            _unmatchedAlertBanner.Visibility = Visibility.Collapsed;
            _emptyHint.Visibility = Visibility.Collapsed;
            _screenshotGroupsHost.Children.Add(BuildScreenshotEmptyDropZone());
            SetScreenshotBusy(_isBusy);
            return;
        }

        _emptyHint.Visibility = Visibility.Collapsed;
        var summary = _screenshotCoordinator!.BuildSummary();
        UpdateUnmatchedAlertBanner();
        var cardBrush = _cardBrush;
        var borderBrush = _cardBorderBrush ?? _borderHairlineBrush;
        var secBrush = _secondaryBrush;
        var badgeBgBrush = _badgeBgBrush;
        var badgeFgBrush = _badgeFgBrush;
        var badgeRadius = ResolveBadgeCornerRadius();
        var previewStretch = FillPreviewStretch();
        bool narrow = (XamlRoot?.Size.Width ?? 960) < 700;

        foreach (var card in cards)
        {
            _screenshotGroupsHost.Children.Add(BuildScreenshotGroupRow(
                card, summary, cardBrush, borderBrush, secBrush, badgeBgBrush, badgeFgBrush, badgeRadius, previewStretch, narrow));
        }
        SetScreenshotBusy(_isBusy);
    }

    private Border BuildScreenshotEmptyDropZone()
    {
        var cardBrush = _cardBrush;
        var borderBrush = _cardBorderBrush ?? _borderHairlineBrush;
        var accentBrush = Application.Current.Resources.TryGetValue("PrimaryBrush", out var p) ? p as Brush : null;
        var secBrush = _secondaryBrush;

        var heading = new Grid { ColumnSpacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        heading.Children.Add(new FontIcon
        {
            Glyph = "\uE722",
            FontSize = 20,
            Foreground = accentBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        var title = new TextBlock
        {
            Text = UiText.Get("按 Ctrl+V 粘贴截图，或拖拽图片到此处"),
            FontSize = 15,
            LineHeight = 22,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(title, 1);
        heading.Children.Add(title);
        var subtitle = new TextBlock
        {
            Text = UiText.Get("支持 PNG / JPG / WebP / BMP，先本地拆卡识别标题，核对后再批量比对工坊封面。"),
            FontSize = 12,
            LineHeight = 18,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = secBrush
        };

        var pasteCta = new Button
        {
            Height = 32,
            Padding = new Thickness(14, 0, 14, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(6),
            Content = MakeScreenshotButtonContent("\uE77F", UiText.Get("粘贴剪贴板截图"), semiBold: true),
            IsEnabled = !_isBusy
        };
        ApplyButtonStyle(pasteCta, "GlassPrimaryButtonStyle");
        pasteCta.Click += async (_, _) => await PasteScreenshotFromClipboardAsync(invokedFromShortcut: false);
        _screenshotRowControls.Add((pasteCta, true));

        var pickCta = new Button
        {
            Height = 32,
            Padding = new Thickness(14, 0, 14, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(6),
            Content = MakeScreenshotButtonContent("\uE8B9", UiText.Get("选择本地图片…")),
            IsEnabled = !_isBusy
        };
        ApplyGlassToolbarButtonStyle(pickCta);
        pickCta.Click += async (_, _) => await PickScreenshotFilesAsync();
        _screenshotRowControls.Add((pickCta, true));

        var actions = new StackPanel
        {
            Orientation = XamlRoot.Size.Width < 480 ? Orientation.Vertical : Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 0),
            Children = { pasteCta, pickCta }
        };

        var dropZone = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Background = cardBrush,
            Padding = new Thickness(20, 16, 20, 16),
            Margin = new Thickness(0, 4, 0, 4),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MaxWidth = 560,
            AllowDrop = true,
            Child = new StackPanel
            {
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children = { heading, subtitle, actions }
            }
        };
        if (borderBrush is not null) dropZone.BorderBrush = borderBrush;
        _screenshotCardBorders.Add(dropZone);

        dropZone.DragOver += (_, args) =>
        {
            if (_isBusy || _dialogClosed) return;
            if (args.DataView.Contains(StandardDataFormats.StorageItems))
            {
                args.AcceptedOperation = DataPackageOperation.Copy;
                if (accentBrush is not null) dropZone.BorderBrush = accentBrush;
            }
        };
        dropZone.DragLeave += (_, _) =>
        {
            dropZone.BorderBrush = _cardBorderBrush ?? _borderHairlineBrush;
        };
        dropZone.Drop += async (_, args) =>
        {
            dropZone.BorderBrush = _cardBorderBrush ?? _borderHairlineBrush;
            if (_isBusy || _screenshotInputBusy || _dialogClosed) return;
            if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;
            try
            {
                var items = await args.DataView.GetStorageItemsAsync();
                if (_dialogClosed) return;
                var imageFiles = items.OfType<StorageFile>()
                    .Where(f => SupportedImageExtensions.Contains(Path.GetExtension(f.Name)))
                    .ToArray();
                if (imageFiles.Length > 0)
                    await LoadImageFilesAsync(imageFiles);
                else
                    ShowStatus(UiText.Get("未检测到支持的图片文件（PNG / JPG / WebP / BMP / GIF）。"));
            }
            catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or IOException)
            {
                if (!_dialogClosed) ShowStatus(UiText.Format($"读取拖拽图片失败。{ex.Message}"));
            }
        };
        return dropZone;
    }

    private UIElement BuildScreenshotGroupRow(
        ScreenshotSourceCard card,
        ScreenshotSelectionSummary summary,
        Brush cardBrush,
        Brush? borderBrush,
        Brush secBrush,
        Brush badgeBgBrush,
        Brush badgeFgBrush,
        CornerRadius badgeRadius,
        Stretch previewStretch,
        bool narrow)
    {
        var rowGrid = new Grid { ColumnSpacing = 12, RowSpacing = 8 };
        if (narrow)
        {
            rowGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            rowGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }
        else
        {
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(252) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        // LEFT: Original screenshot card (cover + raw OCR + editable search term + actions)
        var leftPanel = new StackPanel { Spacing = 6 };
        var badgeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        badgeRow.Children.Add(MakeOverlayPill($"#{card.BatchNumber}-{card.CardIndexInBatch}", badgeBgBrush, badgeFgBrush, badgeRadius));

        if (card.IsSkipped)
        {
            badgeRow.Children.Add(MakeOverlayPill(UiText.Get("已跳过"), badgeBgBrush, badgeFgBrush, badgeRadius));
        }
        else if (card.Analysis.Suitability == ScreenshotCardSuitability.ExactWorkshopId)
        {
            badgeRow.Children.Add(MakeOverlayPill(UiText.Get("工坊 ID"), badgeBgBrush, badgeFgBrush, badgeRadius));
        }
        else if (card.Analysis.Suitability == ScreenshotCardSuitability.ReviewShowcaseOrCollection)
        {
            badgeRow.Children.Add(MakeOverlayPill(UiText.Get("疑似合集/展示"), badgeBgBrush, badgeFgBrush, badgeRadius));
        }
        else if (card.Analysis.Suitability == ScreenshotCardSuitability.TruncatedOrIncomplete)
        {
            badgeRow.Children.Add(MakeOverlayPill(UiText.Get("底部残缺"), badgeBgBrush, badgeFgBrush, badgeRadius));
        }
        else if (card.Analysis.Suitability == ScreenshotCardSuitability.ImageOnlyNoTitle)
        {
            badgeRow.Children.Add(MakeOverlayPill(UiText.Get("仅封面无标题"), badgeBgBrush, badgeFgBrush, badgeRadius));
        }

        foreach (string spec in card.Analysis.ExtractedSpecs.Take(3))
            badgeRow.Children.Add(MakeOverlayPill(spec, badgeBgBrush, badgeFgBrush, badgeRadius));
        leftPanel.Children.Add(badgeRow);

        var coverImg = new Image
        {
            Height = 148,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (_sourceCoverBitmaps.TryGetValue(card.Key, out var srcBmp))
            coverImg.Source = srcBmp;

        var coverBtn = new Button
        {
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Background = cardBrush,
            CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Height = 148,
            Content = coverImg
        };
        ToolTipService.SetToolTip(coverBtn, UiText.Get("点击放大查看原截图封面。"));
        coverBtn.Click += (_, _) => ShowZoomComparisonFlyout(coverBtn, card, candidate: null);
        leftPanel.Children.Add(coverBtn);

        if (!string.IsNullOrWhiteSpace(card.Analysis.NormalizedText))
        {
            string rawDisplay = card.Analysis.NormalizedText;
            var rawBlock = new TextBlock
            {
                Text = UiText.Format($"原文：{rawDisplay}"),
                FontSize = 12,
                LineHeight = 18,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsTextSelectionEnabled = true
            };
            rawBlock.Foreground = secBrush;
            ToolTipService.SetToolTip(rawBlock, rawDisplay);
            leftPanel.Children.Add(rawBlock);
        }

        var queryBox = new TextBox
        {
            Text = card.EditableQuery,
            PlaceholderText = UiText.Get("搜索词或工坊 ID（修改后回车重搜）…"),
            Height = 32,
            MinHeight = 30,
            Padding = new Thickness(8, 0, 8, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12,
            VerticalContentAlignment = VerticalAlignment.Center,
            IsEnabled = !card.IsSkipped
        };
        if (Application.Current?.Resources.TryGetValue("GlassCompactTextBoxStyle", out var queryBoxStyleObj) == true
            && queryBoxStyleObj is Style queryBoxStyle)
        {
            queryBox.Style = queryBoxStyle;
        }
        queryBox.TextChanged += (_, _) =>
        {
            _screenshotCoordinator?.UpdateEditableQuery(card, queryBox.Text);
        };
        queryBox.KeyDown += async (_, args) =>
        {
            if (args.Key == VirtualKey.Enter && !_isBusy)
            {
                args.Handled = true;
                await RetrySingleScreenshotCardAsync(card);
            }
        };
        leftPanel.Children.Add(queryBox);

        var compactBtnStyle = Application.Current?.Resources.TryGetValue("GlassCompactButtonStyle", out var cStyleObj) == true
            ? cStyleObj as Style
            : null;
        var leftActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        var retryBtn = new Button
        {
            Content = UiText.Get("重搜"),
            Height = 32,
            MinWidth = 0,
            Padding = new Thickness(10, 0, 10, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = 12,
            CornerRadius = new CornerRadius(6),
            IsEnabled = !_isBusy && !card.IsSkipped
        };
        if (compactBtnStyle is not null) retryBtn.Style = compactBtnStyle;
        retryBtn.Click += async (_, _) => await RetrySingleScreenshotCardAsync(card);
        _screenshotRowControls.Add((retryBtn, !card.IsSkipped));
        leftActions.Children.Add(retryBtn);

        var skipBtn = new Button
        {
            Content = card.IsSkipped ? UiText.Get("恢复") : UiText.Get("跳过"),
            Height = 32,
            MinWidth = 0,
            Padding = new Thickness(10, 0, 10, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = 12,
            CornerRadius = new CornerRadius(6),
            IsEnabled = !_isBusy
        };
        if (compactBtnStyle is not null) skipBtn.Style = compactBtnStyle;
        skipBtn.Click += (_, _) =>
        {
            card.IsSkipped = !card.IsSkipped;
            if (card.IsSkipped) card.SelectedCandidateId = null;
            RenderScreenshotGroups();
            UpdateSelectionSummary();
        };
        _screenshotRowControls.Add((skipBtn, true));
        leftActions.Children.Add(skipBtn);

        if (card.CoverProfile is not null && (card.Analysis.Suitability == ScreenshotCardSuitability.ImageOnlyNoTitle || card.Candidates.Count == 0))
        {
            var localBtn = new Button
            {
                Content = UiText.Get("比对本地库"),
                Height = 32,
                MinWidth = 0,
                Padding = new Thickness(10, 0, 10, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                FontSize = 12,
                Style = compactBtnStyle,
                CornerRadius = new CornerRadius(6),
                IsEnabled = !_isBusy
            };
            ToolTipService.SetToolTip(localBtn, UiText.Get("与本地已入库壁纸预览图比对（不会上传图片，也不能以图反搜整个工坊）。"));
            localBtn.Click += async (_, _) => await MatchCardAgainstLocalLibraryAsync(card);
            _screenshotRowControls.Add((localBtn, true));
            leftActions.Children.Add(localBtn);
        }

        var delBtn = new Button
        {
            Content = UiText.Get("移除"),
            Height = 32,
            MinWidth = 0,
            Padding = new Thickness(10, 0, 10, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = 12,
            CornerRadius = new CornerRadius(6),
            IsEnabled = !_isBusy
        };
        if (compactBtnStyle is not null) delBtn.Style = compactBtnStyle;
        delBtn.Click += (_, _) =>
        {
            _screenshotCoordinator?.RemoveCard(card.Key);
            RemoveSourceCoverBitmap(card.Key);
            _localMatchResults.Remove(card.Key);
            RenderScreenshotGroups();
            UpdateSelectionSummary();
        };
        _screenshotRowControls.Add((delBtn, true));
        leftActions.Children.Add(delBtn);
        leftPanel.Children.Add(leftActions);

        // RIGHT: Candidate results for THIS source card
        var rightPanel = new StackPanel { Spacing = 6 };
        if (card.IsSkipped)
        {
            var skippedText = new TextBlock { Text = UiText.Get("已跳过此卡片，批量搜索和订阅均会忽略。"), FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap };
            skippedText.Foreground = secBrush;
            rightPanel.Children.Add(skippedText);
        }
        else if (card.SearchState == ScreenshotCardSearchState.Searching)
        {
            var searchingText = new TextBlock { Text = UiText.Get("正在搜索工坊并比对封面…"), FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap };
            searchingText.Foreground = secBrush;
            rightPanel.Children.Add(searchingText);
        }
        else if (card.SearchState == ScreenshotCardSearchState.Failed)
        {
            string err = card.ErrorMessage ?? UiText.Get("搜索失败");
            var errText = new TextBlock
            {
                Text = UiText.Format($"该行搜索失败：{err}"),
                FontSize = 12,
                LineHeight = 18,
                Foreground = ThemeService.Brush("ErrorBrush"),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
            rightPanel.Children.Add(errText);
        }
        else if (card.SearchState == ScreenshotCardSearchState.Pending)
        {
            var pendingText = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(card.ReviewNote)
                    ? UiText.Get("待搜索：请先核对左侧原封面与搜索词，再点击上方“批量搜索”或左侧“重搜”。")
                    : card.ReviewNote,
                FontSize = 12,
                LineHeight = 18,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
            pendingText.Foreground = secBrush;
            rightPanel.Children.Add(pendingText);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(card.ReviewNote))
            {
                var noteText = new TextBlock
                {
                    Text = card.ReviewNote,
                    FontSize = 12,
                    LineHeight = 18,
                    Foreground = _reviewNoteFgBrush,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                };
                rightPanel.Children.Add(noteText);
            }

            if (card.Candidates.Count == 0)
            {
                var noResText = new TextBlock
                {
                    Text = UiText.Get("未找到匹配候选，请修改左侧搜索词后点击“重搜”。"),
                    FontSize = 12,
                    LineHeight = 18,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                };
                noResText.Foreground = secBrush;
                rightPanel.Children.Add(noResText);
            }
            else
            {
                foreach (var cand in card.Candidates)
                {
                    rightPanel.Children.Add(BuildScreenshotCandidateRow(
                        card, cand, summary, cardBrush, borderBrush, secBrush, badgeBgBrush, badgeFgBrush, badgeRadius, previewStretch));
                }
            }
        }

        // Local library preview match results (for image-only or unmatched cards)
        if (_localMatchResults.TryGetValue(card.Key, out var localHits) && localHits.Count > 0)
        {
            var localHeader = new TextBlock
            {
                Text = UiText.Get("本地已入库相似预览："),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 4, 0, 0)
            };
            rightPanel.Children.Add(localHeader);
            foreach (var (wp, score) in localHits)
            {
                int pct = Math.Clamp((int)MathF.Round(score * 100f), 0, 100);
                var hitRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                string wpTitle = string.IsNullOrWhiteSpace(wp.Title) ? (wp.WorkshopId ?? "") : wp.Title;
                var hitText = new TextBlock
                {
                    Text = UiText.Format($"{wpTitle}（本地已入库 · 封面 {pct}%）"),
                    FontSize = 12,
                    IsTextSelectionEnabled = true,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(hitText, FontNumeralAlignment.Tabular);
                hitRow.Children.Add(hitText);
                if (wp.ProjectJsonPath is { Length: > 0 } pPath)
                {
                    var openDir = new Button
                    {
                        Content = UiText.Get("本地目录"),
                        Height = 32,
                        Padding = new Thickness(12, 0, 12, 0),
                        VerticalContentAlignment = VerticalAlignment.Center,
                        FontSize = 12,
                        CornerRadius = new CornerRadius(6)
                    };
                    if (compactBtnStyle is not null) openDir.Style = compactBtnStyle;
                    openDir.Click += (_, _) => WallpaperItem.OpenWallpaperLocation(pPath);
                    hitRow.Children.Add(openDir);
                }
                rightPanel.Children.Add(hitRow);
            }
        }

        rowGrid.Children.Add(leftPanel);
        if (narrow) Grid.SetRow(rightPanel, 1);
        else Grid.SetColumn(rightPanel, 1);
        rowGrid.Children.Add(rightPanel);

        var outerBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10),
            Opacity = card.IsSkipped ? 0.62 : 1.0,
            Background = cardBrush,
            Child = rowGrid
        };
        if (borderBrush is not null) outerBorder.BorderBrush = borderBrush;
        _screenshotCardBorders.Add(outerBorder);
        return outerBorder;
    }

    private void SyncScreenshotCardBorders()
    {
        var brush = _cardBorderBrush ?? _borderHairlineBrush;
        foreach (var border in _screenshotCardBorders)
            border.BorderBrush = brush;
    }

    private UIElement BuildScreenshotCandidateRow(
        ScreenshotSourceCard sourceCard,
        RankedCandidateResult cand,
        ScreenshotSelectionSummary summary,
        Brush cardBrush,
        Brush? borderBrush,
        Brush secBrush,
        Brush badgeBgBrush,
        Brush badgeFgBrush,
        CornerRadius badgeRadius,
        Stretch previewStretch)
    {
        var item = cand.Item;
        bool isSelected = sourceCard.SelectedCandidateId == item.Id;
        var installedWp = _viewModel.FindInstalledWallpaperByWorkshopId(item.Id);
        _latestStatuses.TryGetValue(item.Id, out var live);

        bool locallyInstalled = installedWp is not null;
        bool steamInstalled = live?.IsInstalled == true || item.IsInstalledOnSteam;
        bool downloading = live?.IsDownloading == true;
        bool pending = live?.IsDownloadPending == true;
        bool subscribed = live?.IsSubscribed == true || item.IsSubscribedOnSteam || _trackedDownloads.Contains(item.Id);
        bool alreadyOwned = locallyInstalled || steamInstalled || subscribed;

        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(128) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var activeFilter = BuildActiveCandidateFilter();
        bool overSize = activeFilter.IsOverSizeLimit(item);
        bool typeExcluded = activeFilter.IsTypeExcluded(item);
        bool blockedByFilter = overSize || typeExcluded;

        bool canSelectCandidate = !alreadyOwned && !blockedByFilter;
        var selectCheck = new CheckBox
        {
            MinWidth = 0,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            IsChecked = isSelected,
            IsEnabled = canSelectCandidate && !_isBusy
        };
        _screenshotRowControls.Add((selectCheck, canSelectCandidate));
        ToolTipService.SetToolTip(selectCheck, alreadyOwned
            ? UiText.Get("该壁纸已入库或已订阅，批量下载会自动跳过。")
            : overSize
                ? UiText.Get("该壁纸超过当前体积上限，已自动跳过（可调大体积上限后再勾选）。")
                : typeExcluded
                    ? UiText.Get("该壁纸类型不在当前勾选的筛选类型中。")
                    : UiText.Get("每个原卡最多勾选一个候选项；再次点击可取消选择。"));
        selectCheck.Click += (_, _) =>
        {
            if (_screenshotCoordinator is null) return;
            _screenshotCoordinator.SelectCandidate(sourceCard, selectCheck.IsChecked == true ? item.Id : null);
            RenderScreenshotGroups();
            UpdateSelectionSummary();
        };

        var thumbImg = new Image
        {
            Width = 128,
            Height = 90,
            Stretch = Stretch.Uniform
        };
        if (TryGetCachedBitmap(item.Id, out var cachedBmp))
        {
            AttachCachedBitmap(item.Id, thumbImg, cachedBmp);
        }
        else
        {
            byte[]? preloaded = _screenshotCoordinator is not null &&
                _screenshotCoordinator.TryGetCachedPreviewBytes(item.Id, out var cachedBytes) && cachedBytes is { Length: > 0 }
                ? cachedBytes : null;
            _ = LoadWorkshopPreviewAsync(item, thumbImg, decodeHeight: 180, preloaded, _screenshotRenderCts.Token);
        }

        var thumbBtn = new Button
        {
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Width = 128,
            Height = 90,
            CornerRadius = new CornerRadius(6),
            Background = cardBrush,
            Content = thumbImg
        };
        ToolTipService.SetToolTip(thumbBtn, UiText.Get("点击并排放大对照原截图封面与工坊预览。"));
        thumbBtn.Click += (_, _) => ShowZoomComparisonFlyout(thumbBtn, sourceCard, cand);

        // Info stack (show full title, size, type, resolution, approval, subscriptions, author & ID upfront)
        var infoStack = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        var titleBlock = new TextBlock
        {
            Text = item.Title,
            FontSize = 12,
            LineHeight = 18,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 2,
            IsTextSelectionEnabled = true
        };
        string detailTip = BuildItemDetailTooltip(item, locallyInstalled, subscribed, live);
        ToolTipService.SetToolTip(titleBlock, detailTip);
        infoStack.Children.Add(titleBlock);

        string authorName = _viewModel.CachedWorkshopAuthorName(item.OwnerSteamId)
            ?? (item.OwnerSteamId != 0 ? item.OwnerSteamId.ToString(CultureInfo.InvariantCulture) : "-");
        var metaParts = new List<string>();
        string typeName = LocalizedTypeName(item.WallpaperType);
        if (typeName.Length > 0) metaParts.Add(typeName);
        if (item.FileSizeBytes > 0) metaParts.Add(WallpaperDiskSize.FormatCompact(item.FileSizeBytes));
        if (!string.IsNullOrEmpty(item.Resolution)) metaParts.Add(item.Resolution);
        string ratingShort = RatingLabels.WorkshopBadge(item.Rating);
        if (ratingShort.Length > 0) metaParts.Add(ratingShort);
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
        metaParts.Add(UiText.Format($"作者：{authorName}"));
        metaParts.Add($"ID {item.Id}");

        var metaBlock = new TextBlock
        {
            Text = string.Join(" · ", metaParts),
            FontSize = 12,
            LineHeight = 18,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true
        };
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(metaBlock, FontNumeralAlignment.Tabular);
        metaBlock.Foreground = secBrush;
        infoStack.Children.Add(metaBlock);

        var pillRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        // Status pill (unified CoverBadge token)
        if (locallyInstalled || (steamInstalled && !downloading && !pending))
            pillRow.Children.Add(MakeOverlayPill(UiText.Get("已入库"), badgeBgBrush, badgeFgBrush, badgeRadius));
        else if (downloading)
            pillRow.Children.Add(MakeOverlayPill(UiText.Get("正在下载"), badgeBgBrush, badgeFgBrush, badgeRadius));
        else if (pending || subscribed)
            pillRow.Children.Add(MakeOverlayPill(pending ? UiText.Get("等待下载") : UiText.Get("已订阅"), badgeBgBrush, badgeFgBrush, badgeRadius));
        else
            pillRow.Children.Add(MakeOverlayPill(UiText.Get("未订阅"), badgeBgBrush, badgeFgBrush, badgeRadius));

        if (overSize)
        {
            string sz = WallpaperDiskSize.FormatCompact(item.FileSizeBytes);
            pillRow.Children.Add(MakeOverlayPill(UiText.Format($"超体积上限 ({sz})"), badgeBgBrush, badgeFgBrush, badgeRadius));
        }
        if (typeExcluded)
            pillRow.Children.Add(MakeOverlayPill(UiText.Get("类型不符"), badgeBgBrush, badgeFgBrush, badgeRadius));
        if (_animatedPreviewIds.Contains(item.Id))
            pillRow.Children.Add(MakeOverlayPill("GIF", badgeBgBrush, badgeFgBrush, badgeRadius));

        pillRow.Children.Add(MakeOverlayPill(cand.EvidenceSummary, badgeBgBrush, badgeFgBrush, badgeRadius));

        if (isSelected && summary.SelectionRefCounts.TryGetValue(item.Id, out int refCount) && refCount > 1)
        {
            pillRow.Children.Add(MakeOverlayPill(UiText.Format($"共 {refCount:N0} 处来源 · 底部计 1 张"), badgeBgBrush, badgeFgBrush, badgeRadius));
        }
        infoStack.Children.Add(pillRow);

        // Right actions (Zoom compare + Open Workshop page)
        var actionCol = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        var zoomBtn = new Button
        {
            Content = UiText.Get("放大对照"),
            Height = 32,
            Padding = new Thickness(12, 0, 12, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = 12,
            CornerRadius = new CornerRadius(6)
        };
        ApplyButtonStyle(zoomBtn, "GlassCompactButtonStyle");
        zoomBtn.Click += (_, _) => ShowZoomComparisonFlyout(zoomBtn, sourceCard, cand);
        actionCol.Children.Add(zoomBtn);

        var pageLink = new HyperlinkButton
        {
            Content = UiText.Get("工坊页"),
            Padding = new Thickness(4, 1, 4, 1),
            FontSize = 12,
            NavigateUri = new Uri($"https://steamcommunity.com/sharedfiles/filedetails/?id={item.Id}")
        };
        actionCol.Children.Add(pageLink);

        grid.Children.Add(selectCheck);
        Grid.SetColumn(thumbBtn, 1);
        grid.Children.Add(thumbBtn);
        Grid.SetColumn(infoStack, 2);
        grid.Children.Add(infoStack);
        Grid.SetColumn(actionCol, 3);
        grid.Children.Add(actionCol);

        var candBorder = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(isSelected ? 2 : 1),
            Padding = new Thickness(6),
            Child = grid
        };
        if (isSelected && Application.Current.Resources.TryGetValue("PrimaryBrush", out var acc) && acc is Brush accBrush)
        {
            candBorder.BorderBrush = accBrush;
        }
        else if (borderBrush is not null)
        {
            candBorder.BorderBrush = borderBrush;
            _screenshotCardBorders.Add(candBorder);
        }

        return candBorder;
    }
}
