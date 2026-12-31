using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Classification;
using WallArchivist.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
    private void DetachScreenshotPreviewImages()
    {
        foreach (var img in _boundScreenshotPreviewImages)
        {
            try { img.Source = null; }
            catch (Exception ex) when (IsRoClosedOrWindowDestroyed(ex)) { }
        }
        _boundScreenshotPreviewImages.Clear();
    }

    private void RenderScreenshotGroups()
    {
        if (!_screenshotInitialized || IsClosingOrHidden) return;

        if (_screenshotRenderCts is { } oldCts)
        {
            try { oldCts.Cancel(); } catch (ObjectDisposedException) { }
            oldCts.Dispose();
        }
        _screenshotRenderCts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);

        if (!_ocrProbed)
            UpdateOcrBanner(ScreenshotOcrService.ProbeOcrAvailability());

        DetachScreenshotPreviewImages();
        _screenshotGroupsHost.Children.Clear();
        _screenshotRowControls.Clear();
        _screenshotCardBorders.Clear();

        var cards = _screenshotCoordinator?.Cards;
        if (cards is null || cards.Count == 0)
        {
            _unmatchedAlertBanner.Visibility = Visibility.Collapsed;
            _screenshotGroupsHost.Children.Add(BuildScreenshotEmptyDropZone());
            SetScreenshotBusy(_screenshotBusy);
            return;
        }

        var summary = _screenshotCoordinator!.BuildSummary();
        UpdateUnmatchedAlertBanner();
        var borderBrush = (Brush?)_glassRimBrush ?? _borderHairlineBrush;
        var badgeRadius = ResolveScreenshotBadgeCornerRadius();
        bool narrow = (Root.ActualWidth > 0 ? Root.ActualWidth : 1200) < 760;

        foreach (var card in cards)
        {
            _screenshotGroupsHost.Children.Add(BuildScreenshotGroupRow(
                card, summary, borderBrush, badgeRadius, narrow));
        }
        SetScreenshotBusy(_screenshotBusy);
    }

    private void SyncScreenshotThemeResources()
    {
        if (!_screenshotInitialized) return;
        var borderBrush = (Brush?)_glassRimBrush ?? _borderHairlineBrush;
        foreach (var border in _screenshotCardBorders)
            border.BorderBrush = borderBrush;
        if (_screenshotFooterBar is not null)
            _screenshotFooterBar.BorderBrush = borderBrush;
        if (_activeScreenshotFlyout is not null)
            UiFlyouts.RefreshTheme(_activeScreenshotFlyout);
    }

    private static CornerRadius ResolveScreenshotBadgeCornerRadius()
    {
        if (Application.Current?.Resources.TryGetValue("BadgeCornerRadius", out var obj) == true && obj is CornerRadius r)
            return r;
        return new CornerRadius(4);
    }

    private static Border MakeScreenshotPill(string text, Brush bg, Brush fg, CornerRadius radius) => new()
    {
        Background = bg,
        CornerRadius = radius,
        Padding = new Thickness(6, 2, 6, 2),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 11,
            LineHeight = 16,
            Foreground = fg,
            IsTextSelectionEnabled = true
        }
    };

    private Border BuildScreenshotEmptyDropZone()
    {
        var borderBrush = (Brush?)_glassRimBrush ?? _borderHairlineBrush;

        var heading = new Grid { ColumnSpacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        heading.Children.Add(new FontIcon
        {
            Glyph = "\uE722",
            FontSize = 20,
            Foreground = _accentBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        var title = new TextBlock
        {
            Text = UiText.Get("按 Ctrl+V 粘贴截图，或拖拽图片到此处"),
            FontSize = 15,
            LineHeight = 22,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimaryBrush,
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
            LineHeight = 22,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = _textSecondaryBrush
        };

        var pasteCta = new Button
        {
            Height = 32,
            Padding = new Thickness(14, 0, 14, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(6),
            Content = MakeScreenshotButtonContent("\uE77F", UiText.Get("粘贴剪贴板截图"), semiBold: true),
            IsEnabled = !_screenshotBusy
        };
        ApplyScreenshotButtonStyle(pasteCta, "GlassPrimaryButtonStyle");
        pasteCta.Click += async (_, _) => await PasteScreenshotFromClipboardAsync(invokedFromShortcut: false);
        _screenshotRowControls.Add((pasteCta, true));

        var pickCta = new Button
        {
            Height = 32,
            Padding = new Thickness(14, 0, 14, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(6),
            Content = MakeScreenshotButtonContent("\uE8B9", UiText.Get("选择本地图片…")),
            IsEnabled = !_screenshotBusy
        };
        ApplyGlassToolbarButtonStyle(pickCta);
        pickCta.Click += async (_, _) => await PickScreenshotFilesAsync();
        _screenshotRowControls.Add((pickCta, true));

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 0),
            Children = { pasteCta, pickCta }
        };

        var dropZone = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Background = _cardBrush,
            BorderBrush = borderBrush,
            Padding = new Thickness(24, 22, 24, 22),
            Margin = new Thickness(0, 24, 0, 4),
            HorizontalAlignment = HorizontalAlignment.Center,
            MaxWidth = 560,
            AllowDrop = true,
            Child = new StackPanel
            {
                Spacing = 10,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children = { heading, subtitle, actions }
            }
        };
        _screenshotCardBorders.Add(dropZone);
        AutomationProperties.SetAutomationId(dropZone, "WsScreenshotEmptyDropZone");

        dropZone.DragOver += (_, args) =>
        {
            if (_screenshotBusy || IsClosingOrHidden) return;
            if (args.DataView.Contains(StandardDataFormats.StorageItems))
            {
                args.AcceptedOperation = DataPackageOperation.Copy;
                dropZone.BorderBrush = _accentBrush;
            }
        };
        dropZone.DragLeave += (_, _) =>
        {
            dropZone.BorderBrush = (Brush?)_glassRimBrush ?? _borderHairlineBrush;
        };
        dropZone.Drop += async (_, args) =>
        {
            args.Handled = true;
            dropZone.BorderBrush = (Brush?)_glassRimBrush ?? _borderHairlineBrush;
            if (_screenshotBusy || _screenshotInputBusy || IsClosingOrHidden) return;
            if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;
            try
            {
                var items = await args.DataView.GetStorageItemsAsync();
                if (IsClosingOrHidden) return;
                var imageFiles = items.OfType<StorageFile>()
                    .Where(f => SupportedScreenshotImageExtensions.Contains(Path.GetExtension(f.Name)))
                    .ToArray();
                if (imageFiles.Length > 0)
                    await LoadScreenshotImageFilesAsync(imageFiles);
                else
                    ShowScreenshotStatus(UiText.Get("未检测到支持的图片文件（PNG / JPG / WebP / BMP / GIF）。"));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or IOException)
            {
                if (!IsClosingOrHidden)
                    ShowScreenshotStatus(UiText.Format($"读取拖拽图片失败。{ex.Message}"));
            }
        };
        return dropZone;
    }

    private UIElement BuildScreenshotGroupRow(
        ScreenshotSourceCard card,
        ScreenshotSelectionSummary summary,
        Brush borderBrush,
        CornerRadius badgeRadius,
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
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(304) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        // LEFT: Original screenshot card
        var leftPanel = new StackPanel { Spacing = 6 };
        var badgeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        badgeRow.Children.Add(MakeScreenshotPill($"#{card.BatchNumber}-{card.CardIndexInBatch}", CoverBadgeBgBrush, CoverBadgeTextBrush, badgeRadius));

        if (card.IsSkipped)
            badgeRow.Children.Add(MakeScreenshotPill(UiText.Get("已跳过"), CoverBadgeBgBrush, CoverBadgeTextBrush, badgeRadius));
        else if (card.Analysis.Suitability == ScreenshotCardSuitability.ExactWorkshopId)
            badgeRow.Children.Add(MakeScreenshotPill(UiText.Get("工坊 ID"), CoverBadgeBgBrush, CoverBadgeTextBrush, badgeRadius));
        else if (card.Analysis.Suitability == ScreenshotCardSuitability.ReviewShowcaseOrCollection)
            badgeRow.Children.Add(MakeScreenshotPill(UiText.Get("疑似合集/展示"), CoverBadgeBgBrush, CoverBadgeTextBrush, badgeRadius));
        else if (card.Analysis.Suitability == ScreenshotCardSuitability.TruncatedOrIncomplete)
            badgeRow.Children.Add(MakeScreenshotPill(UiText.Get("底部残缺"), CoverBadgeBgBrush, CoverBadgeTextBrush, badgeRadius));
        else if (card.Analysis.Suitability == ScreenshotCardSuitability.ImageOnlyNoTitle)
            badgeRow.Children.Add(MakeScreenshotPill(UiText.Get("仅封面无标题"), CoverBadgeBgBrush, CoverBadgeTextBrush, badgeRadius));

        foreach (string spec in card.Analysis.ExtractedSpecs.Take(3))
            badgeRow.Children.Add(MakeScreenshotPill(spec, CoverBadgeBgBrush, CoverBadgeTextBrush, badgeRadius));
        leftPanel.Children.Add(badgeRow);

        var coverImg = new Image
        {
            Height = 148,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (_sourceCoverBitmaps.TryGetValue(card.Key, out var srcBmp))
        {
            coverImg.Source = srcBmp;
            _boundScreenshotPreviewImages.Add(coverImg);
        }

        var coverBtn = new Button
        {
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Background = _cardBrush,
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
                Foreground = _textSecondaryBrush,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsTextSelectionEnabled = true
            };
            ToolTipService.SetToolTip(rawBlock, rawDisplay);
            leftPanel.Children.Add(rawBlock);
        }

        var queryBox = new TextBox
        {
            Text = card.EditableQuery,
            PlaceholderText = UiText.Get("搜索词或工坊 ID（修改后回车重搜）…"),
            Height = 32,
            MinHeight = 32,
            Padding = new Thickness(8, 0, 8, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12,
            VerticalContentAlignment = VerticalAlignment.Center,
            IsEnabled = !card.IsSkipped
        };
        string cardIdSuffix = $"{card.BatchNumber}_{card.CardIndexInBatch}";
        if (Application.Current?.Resources.TryGetValue("GlassCompactTextBoxStyle", out var queryBoxStyleObj) == true
            && queryBoxStyleObj is Style queryBoxStyle)
        {
            queryBox.Style = queryBoxStyle;
        }
        ToolTipService.SetToolTip(queryBox, queryBox.PlaceholderText);
        AutomationProperties.SetAutomationId(queryBox, $"WsScreenshotCardQuery_{cardIdSuffix}");
        queryBox.TextChanged += (_, _) => _screenshotCoordinator?.UpdateEditableQuery(card, queryBox.Text);
        queryBox.KeyDown += async (_, args) =>
        {
            if (args.Key == VirtualKey.Enter && !_screenshotBusy)
            {
                args.Handled = true;
                await RetrySingleScreenshotCardAsync(card);
            }
        };
        leftPanel.Children.Add(queryBox);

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
            IsEnabled = !_screenshotBusy && !card.IsSkipped
        };
        ApplyScreenshotButtonStyle(retryBtn, "GlassCompactButtonStyle");
        AutomationProperties.SetAutomationId(retryBtn, $"WsScreenshotCardRetry_{cardIdSuffix}");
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
            IsEnabled = !_screenshotBusy
        };
        ApplyScreenshotButtonStyle(skipBtn, "GlassCompactButtonStyle");
        AutomationProperties.SetAutomationId(skipBtn, $"WsScreenshotCardSkip_{cardIdSuffix}");
        skipBtn.Click += (_, _) =>
        {
            card.IsSkipped = !card.IsSkipped;
            if (card.IsSkipped) card.SelectedCandidateId = null;
            RenderScreenshotGroups();
            UpdateScreenshotSelectionSummary();
        };
        _screenshotRowControls.Add((skipBtn, true));
        leftActions.Children.Add(skipBtn);

        Button? localBtn = null;
        if (card.CoverProfile is not null && (card.Analysis.Suitability == ScreenshotCardSuitability.ImageOnlyNoTitle || card.Candidates.Count == 0))
        {
            localBtn = new Button
            {
                Content = UiText.Get("比对本地库"),
                Height = 32,
                MinWidth = 0,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(10, 0, 10, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                FontSize = 12,
                CornerRadius = new CornerRadius(6),
                IsEnabled = !_screenshotBusy
            };
            ApplyScreenshotButtonStyle(localBtn, "GlassCompactButtonStyle");
            AutomationProperties.SetAutomationId(localBtn, $"WsScreenshotCardMatchLocal_{cardIdSuffix}");
            ToolTipService.SetToolTip(localBtn, UiText.Get("与本地已入库壁纸预览图比对（不会上传图片，也不能以图反搜整个工坊）。"));
            localBtn.Click += async (_, _) => await MatchCardAgainstLocalLibraryAsync(card);
            _screenshotRowControls.Add((localBtn, true));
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
            IsEnabled = !_screenshotBusy
        };
        ApplyScreenshotButtonStyle(delBtn, "GlassCompactButtonStyle");
        AutomationProperties.SetAutomationId(delBtn, $"WsScreenshotCardRemove_{cardIdSuffix}");
        delBtn.Click += (_, _) =>
        {
            _screenshotCoordinator?.RemoveCard(card.Key);
            RemoveSourceCoverBitmap(card.Key);
            _localMatchResults.Remove(card.Key);
            RenderScreenshotGroups();
            UpdateScreenshotSelectionSummary();
        };
        _screenshotRowControls.Add((delBtn, true));
        leftActions.Children.Add(delBtn);
        leftPanel.Children.Add(leftActions);
        if (localBtn is not null)
            leftPanel.Children.Add(localBtn);

        // RIGHT: Candidate results
        var rightPanel = new StackPanel { Spacing = 6 };
        if (card.IsSkipped)
        {
            rightPanel.Children.Add(new TextBlock
            {
                Text = UiText.Get("已跳过此卡片，批量搜索和订阅均会忽略。"),
                FontSize = 12,
                LineHeight = 18,
                Foreground = _textSecondaryBrush,
                TextWrapping = TextWrapping.Wrap
            });
        }
        else if (card.SearchState == ScreenshotCardSearchState.Searching)
        {
            rightPanel.Children.Add(new TextBlock
            {
                Text = UiText.Get("正在搜索工坊并比对封面…"),
                FontSize = 12,
                LineHeight = 18,
                Foreground = _textSecondaryBrush,
                TextWrapping = TextWrapping.Wrap
            });
        }
        else if (card.SearchState == ScreenshotCardSearchState.Failed)
        {
            string err = card.ErrorMessage ?? UiText.Get("搜索失败");
            rightPanel.Children.Add(new TextBlock
            {
                Text = UiText.Format($"该行搜索失败：{err}"),
                FontSize = 12,
                LineHeight = 18,
                Foreground = _dangerRedBrush,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            });
        }
        else if (card.SearchState == ScreenshotCardSearchState.Pending)
        {
            rightPanel.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(card.ReviewNote)
                    ? UiText.Get("待搜索：请先核对左侧原封面与搜索词，再点击上方“批量搜索”或左侧“重搜”。")
                    : card.ReviewNote,
                FontSize = 12,
                LineHeight = 18,
                Foreground = _textSecondaryBrush,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            });
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(card.ReviewNote))
            {
                rightPanel.Children.Add(new TextBlock
                {
                    Text = card.ReviewNote,
                    FontSize = 12,
                    LineHeight = 18,
                    Foreground = _warnAmberBrush,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                });
            }

            if (card.Candidates.Count == 0)
            {
                rightPanel.Children.Add(new TextBlock
                {
                    Text = UiText.Get("未找到匹配候选，请修改左侧搜索词后点击“重搜”。"),
                    FontSize = 12,
                    LineHeight = 18,
                    Foreground = _textSecondaryBrush,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                });
            }
            else
            {
                foreach (var cand in card.Candidates)
                {
                    rightPanel.Children.Add(BuildScreenshotCandidateRow(card, cand, summary, borderBrush, badgeRadius));
                }
            }
        }

        if (_localMatchResults.TryGetValue(card.Key, out var localHits) && localHits.Count > 0)
        {
            rightPanel.Children.Add(new TextBlock
            {
                Text = UiText.Get("本地已入库相似预览："),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = _textPrimaryBrush,
                Margin = new Thickness(0, 4, 0, 0)
            });
            foreach (var (wp, score) in localHits)
            {
                int pct = Math.Clamp((int)MathF.Round(score * 100f), 0, 100);
                var hitRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                string wpTitle = string.IsNullOrWhiteSpace(wp.Title) ? (wp.WorkshopId ?? "") : wp.Title;
                var hitText = new TextBlock
                {
                    Text = UiText.Format($"{wpTitle}（本地已入库 · 封面 {pct}%）"),
                    FontSize = 12,
                    Foreground = _textPrimaryBrush,
                    IsTextSelectionEnabled = true,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Typography.SetNumeralAlignment(hitText, FontNumeralAlignment.Tabular);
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
                    ApplyScreenshotButtonStyle(openDir, "GlassCompactButtonStyle");
                    openDir.Click += (_, _) => _options.OpenWallpaperLocation?.Invoke(pPath);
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
            Background = _cardBrush,
            BorderBrush = borderBrush,
            Child = rowGrid
        };
        _screenshotCardBorders.Add(outerBorder);
        AutomationProperties.SetAutomationId(outerBorder, $"WsScreenshotCard_{cardIdSuffix}");
        return outerBorder;
    }

    private UIElement BuildScreenshotCandidateRow(
        ScreenshotSourceCard sourceCard,
        RankedCandidateResult cand,
        ScreenshotSelectionSummary summary,
        Brush borderBrush,
        CornerRadius badgeRadius)
    {
        var item = cand.Item;
        bool isSelected = sourceCard.SelectedCandidateId == item.Id;
        bool locallyInstalled = _options.IsLocallyInstalled?.Invoke(item.Id) == true;
        bool downloading = IsItemDownloading(item.Id, out _);
        bool queued = IsItemQueuedOrSubscribed(item.Id);
        bool steamInstalled = item.IsInstalledOnSteam;
        bool subscribed = item.IsSubscribedOnSteam || queued;
        bool alreadyOwned = locallyInstalled || steamInstalled || subscribed;

        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(128) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var activeFilter = BuildScreenshotCandidateFilter();
        bool overSize = activeFilter.IsOverSizeLimit(item);
        bool typeExcluded = activeFilter.IsTypeExcluded(item);
        bool ratingBlocked = !CanPreview(item.Rating);
        bool blockedByFilter = overSize || typeExcluded || ratingBlocked;

        bool canSelectCandidate = !alreadyOwned && !blockedByFilter;
        var selectCheck = new CheckBox
        {
            MinWidth = 0,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            IsChecked = isSelected && canSelectCandidate,
            IsEnabled = canSelectCandidate && !_screenshotBusy
        };
        _screenshotRowControls.Add((selectCheck, canSelectCandidate));
        ToolTipService.SetToolTip(selectCheck, alreadyOwned
            ? UiText.Get("该壁纸已入库或已订阅，批量下载会自动跳过。")
            : ratingBlocked
                ? UiText.Get("当前分级筛选已限制该分级，请先调整右上角分级设置。")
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
            UpdateScreenshotSelectionSummary();
        };

        var thumbImg = new Image
        {
            Width = 128,
            Height = 90,
            Stretch = Stretch.Uniform
        };
        _boundScreenshotPreviewImages.Add(thumbImg);
        if (!ratingBlocked)
            BindScreenshotCandidatePreview(item, thumbImg, decodeHeight: 180);

        var thumbBtn = new Button
        {
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Width = 128,
            Height = 90,
            CornerRadius = new CornerRadius(6),
            Background = _cardBrush,
            Content = thumbImg
        };
        ToolTipService.SetToolTip(thumbBtn, UiText.Get("点击并排放大对照原截图封面与工坊预览。"));
        thumbBtn.Click += (_, _) => ShowZoomComparisonFlyout(thumbBtn, sourceCard, cand);

        var infoStack = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        var titleBlock = new TextBlock
        {
            Text = item.Title,
            FontSize = 12,
            LineHeight = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimaryBrush,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 2,
            IsTextSelectionEnabled = true
        };
        infoStack.Children.Add(titleBlock);

        string authorName = _options.GetCachedAuthorName?.Invoke(item.OwnerSteamId)
            ?? (item.OwnerSteamId != 0 ? item.OwnerSteamId.ToString(CultureInfo.InvariantCulture) : "-");
        var metaParts = new List<string>();
        string typeName = LocalizedTypeName(item.WallpaperType);
        if (typeName.Length > 0) metaParts.Add(typeName);
        if (item.FileSizeBytes > 0) metaParts.Add(WallpaperDiskSize.FormatCompact(item.FileSizeBytes));
        if (!string.IsNullOrEmpty(item.Resolution)) metaParts.Add(item.Resolution);
        string ratingShort = RatingLabels.WorkshopBadge(item.Rating);
        if (ratingShort.Length > 0) metaParts.Add(ratingShort);
        if (item.ApprovalPercent > 0)
            metaParts.Add(UiText.Format($"{item.ApprovalPercent}% 好评"));
        if (item.Subscriptions > 0)
            metaParts.Add(UiText.Format($"{FormatScreenshotCompactCount(item.Subscriptions)} 订阅"));
        metaParts.Add(UiText.Format($"作者：{authorName}"));
        metaParts.Add($"ID {item.Id}");

        var metaBlock = new TextBlock
        {
            Text = string.Join(" · ", metaParts),
            FontSize = 12,
            LineHeight = 18,
            Foreground = _textSecondaryBrush,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true
        };
        Typography.SetNumeralAlignment(metaBlock, FontNumeralAlignment.Tabular);
        infoStack.Children.Add(metaBlock);

        var pillRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        if (locallyInstalled || (steamInstalled && !downloading))
            pillRow.Children.Add(MakeScreenshotPill(UiText.Get("已入库"), CoverBadgeBgBrush, CoverBadgeTextBrush, badgeRadius));
        else if (downloading)
            pillRow.Children.Add(MakeScreenshotPill(UiText.Get("正在下载"), CoverBadgeBgBrush, CoverBadgeTextBrush, badgeRadius));
        else if (subscribed)
            pillRow.Children.Add(MakeScreenshotPill(UiText.Get("已订阅"), CoverBadgeBgBrush, CoverBadgeTextBrush, badgeRadius));
        else
            pillRow.Children.Add(MakeScreenshotPill(UiText.Get("未订阅"), CoverBadgeBgBrush, CoverBadgeTextBrush, badgeRadius));

        if (overSize)
        {
            string sz = WallpaperDiskSize.FormatCompact(item.FileSizeBytes);
            pillRow.Children.Add(MakeScreenshotPill(UiText.Format($"超体积上限 ({sz})"), CoverBadgeBgBrush, CoverBadgeTextBrush, badgeRadius));
        }
        if (typeExcluded)
            pillRow.Children.Add(MakeScreenshotPill(UiText.Get("类型不符"), CoverBadgeBgBrush, CoverBadgeTextBrush, badgeRadius));
        if (_screenshotAnimatedPreviewIds.Contains(item.Id))
            pillRow.Children.Add(MakeScreenshotPill("GIF", CoverBadgeBgBrush, CoverBadgeTextBrush, badgeRadius));

        pillRow.Children.Add(MakeScreenshotPill(cand.EvidenceSummary, CoverBadgeBgBrush, CoverBadgeTextBrush, badgeRadius));

        if (isSelected && summary.SelectionRefCounts.TryGetValue(item.Id, out int refCount) && refCount > 1)
            pillRow.Children.Add(MakeScreenshotPill(UiText.Format($"共 {refCount:N0} 处来源 · 底部计 1 张"), CoverBadgeBgBrush, CoverBadgeTextBrush, badgeRadius));
        infoStack.Children.Add(pillRow);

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
        ApplyScreenshotButtonStyle(zoomBtn, "GlassCompactButtonStyle");
        zoomBtn.Click += (_, _) => ShowZoomComparisonFlyout(zoomBtn, sourceCard, cand);
        actionCol.Children.Add(zoomBtn);

        actionCol.Children.Add(new HyperlinkButton
        {
            Content = UiText.Get("工坊页"),
            Padding = new Thickness(4, 1, 4, 1),
            FontSize = 12,
            NavigateUri = new Uri($"https://steamcommunity.com/sharedfiles/filedetails/?id={item.Id}")
        });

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
            Background = _panelSubtleBrush,
            BorderBrush = isSelected ? _accentBrush : borderBrush,
            Child = grid
        };
        if (!isSelected)
            _screenshotCardBorders.Add(candBorder);

        return candBorder;
    }

    private void BindScreenshotCandidatePreview(WorkshopRemoteItem item, Image target, int decodeHeight)
    {
        if (_screenshotCandidateBitmaps.TryGetValue(item.Id, out var cached))
        {
            target.Source = cached;
            return;
        }
        var ct = _screenshotRenderCts?.Token ?? _windowCts.Token;
        byte[]? preloaded = _screenshotCoordinator is not null
            && _screenshotCoordinator.TryGetCachedPreviewBytes(item.Id, out var cachedBytes)
            && cachedBytes is { Length: > 0 }
            ? cachedBytes
            : null;
        _ = LoadScreenshotCandidatePreviewAsync(item, target, decodeHeight, preloaded, ct);
    }

    private async Task LoadScreenshotCandidatePreviewAsync(
        WorkshopRemoteItem item,
        Image target,
        int decodeHeight,
        byte[]? preloadedBytes,
        CancellationToken ct)
    {
        int hideEpoch = Volatile.Read(ref _hideEpoch);
        try
        {
            byte[]? bytes = preloadedBytes;
            if (bytes is null && !string.IsNullOrWhiteSpace(item.PreviewUrl) && _previewDownloader is not null)
            {
                var dl = await _previewDownloader.DownloadCardPreviewAsync(item.PreviewUrl, ct).ConfigureAwait(false);
                bytes = dl.Bytes;
            }
            if (bytes is null || bytes.Length == 0 || IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested)
                return;

            bool isGif = WorkshopPreviewFormatHelper.IsGifBytes(bytes);
            if (isGif)
            {
                var firstFrame = await ScreenshotOcrService.DecodeImageBytesAsync(bytes, ct).ConfigureAwait(false);
                if (firstFrame is null || firstFrame.BgraPixels.Length == 0 || ct.IsCancellationRequested) return;
                bytes = await ScreenshotOcrService.EncodeBgraToPngBytesAsync(firstFrame.BgraPixels, firstFrame.Width, firstFrame.Height).ConfigureAwait(false);
                if (bytes.Length == 0 || ct.IsCancellationRequested) return;
            }

            DispatcherQueue.TryEnqueue(async () =>
            {
                if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested)
                    return;
                try
                {
                    using var ras = await ThemeArtwork.ToNativeMemoryStreamAsync(bytes);
                    if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested)
                        return;
                    var bmp = new BitmapImage
                    {
                        DecodePixelHeight = decodeHeight,
                        DecodePixelType = DecodePixelType.Physical
                    };
                    await bmp.SetSourceAsync(ras);
                    if (IsClosingOrHidden || Volatile.Read(ref _hideEpoch) != hideEpoch || ct.IsCancellationRequested)
                        return;

                    if (isGif) _screenshotAnimatedPreviewIds.Add(item.Id);
                    if (_screenshotCandidateBitmaps.Count >= 64)
                        _screenshotCandidateBitmaps.Clear();
                    _screenshotCandidateBitmaps[item.Id] = bmp;
                    target.Source = bmp;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    System.Diagnostics.Debug.WriteLine($"Screenshot preview bind skipped ({item.Id}): {ex.GetType().Name}");
                }
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Screenshot preview download skipped ({item.Id}): {ex.GetType().Name}");
        }
    }

    private static string FormatScreenshotCompactCount(ulong count) => count switch
    {
        >= 1_000_000 => $"{count / 1_000_000.0:0.#}M",
        >= 1_000 => $"{count / 1_000.0:0.#}K",
        _ => count.ToString(CultureInfo.InvariantCulture)
    };
}
