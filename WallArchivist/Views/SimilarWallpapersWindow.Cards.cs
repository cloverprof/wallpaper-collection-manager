using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class SimilarWallpapersWindow
{
    private CardVisualRefs BuildComparisonCard(
        WallpaperInfo wallpaper,
        SimilarMemberSnapshot snapshot,
        SimilarMemberMetrics metrics,
        SimilarGroupDiffFlags diffs,
        int memberIndex,
        Brush chromeRim,
        int renderGeneration)
    {
        var actionControls = new List<Control>();

        // Crisp 1:1 uncropped square cover well (zero black scrim, zero cropping)
        var placeholderIcon = new FontIcon
        {
            Glyph = "\uE91B",
            FontSize = 36,
            Foreground = _textSecondaryBrush,
            Opacity = 0.55,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var coverImage = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        coverImage.ImageOpened += (_, _) =>
        {
            if (!_isClosed && renderGeneration == _renderGeneration)
                placeholderIcon.Visibility = Visibility.Collapsed;
        };
        coverImage.ImageFailed += (_, _) =>
        {
            if (!_isClosed && renderGeneration == _renderGeneration)
                placeholderIcon.Visibility = Visibility.Visible;
        };
        LoadCoverImage(coverImage, placeholderIcon, snapshot.PreviewPath);

        var coverWell = new Border
        {
            Background = _coverWellBrush,
            BorderBrush = _borderHairlineBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            CornerRadius = new CornerRadius(9, 9, 0, 0),
            Clip = null,
            Child = new Grid
            {
                Children = { placeholderIcon, coverImage }
            }
        };

        // Title + subtle status icons
        var titleText = new TextBlock
        {
            Text = snapshot.DisplayName,
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimaryBrush,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 2
        };
        ToolTipService.SetToolTip(titleText, snapshot.DisplayName);

        var titleRow = new Grid { ColumnSpacing = 6 };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleRow.Children.Add(titleText);

        if (snapshot.IsFavorite || snapshot.IsApproved)
        {
            var statusIcons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
            if (snapshot.IsApproved)
                statusIcons.Children.Add(new FontIcon { Glyph = "\uE734", FontSize = 12, Foreground = _accentBrush });
            if (snapshot.IsFavorite)
                statusIcons.Children.Add(new FontIcon { Glyph = "\uE735", FontSize = 12, Foreground = _warnBrush });
            Grid.SetColumn(statusIcons, 1);
            titleRow.Children.Add(statusIcons);
        }

        // Structured spec comparison table with diff highlights
        var specsPanel = new StackPanel { Spacing = 4 };
        string sizeText = snapshot.DiskBytes > 0
            ? WallpaperDiskSize.FormatCompact(snapshot.DiskBytes)
            : UiText.Get("大小未知");
        var sizeBadges = new List<(string Text, Brush Fg, Brush Bg)>();
        if (metrics.IsLargestSize)
            sizeBadges.Add((UiText.Get("最大"), _goodBrush, _goodBgBrush));
        else if (metrics.IsSmallestSize)
            sizeBadges.Add((UiText.Get("最小"), _warnBrush, _warnBgBrush));
        specsPanel.Children.Add(CreateSpecRow(UiText.Get("大小"), sizeText, diffs.SizeDiff, sizeBadges));

        string typeText = WallpaperTypeLabel(snapshot.WallpaperType);
        if (typeText.Length == 0) typeText = UiText.Get("未知");
        specsPanel.Children.Add(CreateSpecRow(UiText.Get("类型"), typeText, diffs.TypeDiff, []));

        string resText = SimilarWallpaperCompareModel.FormatResolutionAndAspect(snapshot.PreviewWidth, snapshot.PreviewHeight);
        if (resText.Length == 0) resText = UiText.Get("未知");
        var resBadges = new List<(string Text, Brush Fg, Brush Bg)>();
        if (metrics.IsHighestResolution)
            resBadges.Add((UiText.Get("更高"), _goodBrush, _goodBgBrush));
        else if (metrics.IsLowestResolution)
            resBadges.Add((UiText.Get("较低"), _warnBrush, _warnBgBrush));
        specsPanel.Children.Add(CreateSpecRow(UiText.Get("预览"), resText, diffs.ResolutionDiff, resBadges));

        string ratingText = SimilarWallpaperCompareModel.FormatRatingShort(snapshot.Rating);
        if (ratingText.Length == 0) ratingText = UiText.Get("未知");
        specsPanel.Children.Add(CreateSpecRow(UiText.Get("分级"), ratingText, diffs.RatingDiff, []));

        string workshopIdText = snapshot.WorkshopId != 0
            ? snapshot.WorkshopId.ToString()
            : UiText.Get("本地壁纸");
        specsPanel.Children.Add(CreateSpecRow(UiText.Get("工坊 ID"), workshopIdText, isDiff: false, [], isSelectable: snapshot.WorkshopId != 0));

        string modText = SimilarWallpaperCompareModel.FormatModifiedDate(snapshot.LocalModifiedUnix);
        if (modText.Length == 0) modText = UiText.Get("未知");
        var modBadges = new List<(string Text, Brush Fg, Brush Bg)>();
        if (metrics.IsNewestModified)
            modBadges.Add((UiText.Get("较新"), _accentBrush, _pillBgBrush));
        specsPanel.Children.Add(CreateSpecRow(UiText.Get("修改时间"), modText, diffs.ModifiedDiff, modBadges));

        string categoryText = snapshot.CategorySummary.Length > 0 ? snapshot.CategorySummary : UiText.Get("未分类");
        specsPanel.Children.Add(CreateSpecRow(UiText.Get("归属"), categoryText, diffs.CategoryDiff, []));

        // Optional playlist/set reference note
        UIElement? refElement = null;
        if (snapshot.References.Length > 0)
        {
            string summary = string.Join("、", snapshot.References.Take(3)) + (snapshot.References.Length > 3 ? "…" : "");
            var refText = new TextBlock
            {
                Text = UiText.Format($"已引用：{summary}"),
                FontSize = 12,
                Foreground = _accentBrush,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            ToolTipService.SetToolTip(refText, string.Join("\n", snapshot.References));
            refElement = refText;
        }

        // Primary high-value dedup button: "仅保留此张，退订其余"
        var keepOnlyButton = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Height = 34,
            CornerRadius = new CornerRadius(6),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            IsEnabled = metrics.OtherUnsubscribableCount > 0 && !_isBusy
        };
        if (metrics.OtherUnsubscribableCount > 0)
        {
            string saved = metrics.EstimatedBytesSavedIfKeepThis > 0
                ? $"（{UiText.Format($"可释放 {WallpaperDiskSize.FormatCompact(metrics.EstimatedBytesSavedIfKeepThis)}")}）"
                : "";
            keepOnlyButton.Content = UiText.Format($"仅保留此张，退订其余 {metrics.OtherUnsubscribableCount:N0} 张");
            keepOnlyButton.Background = _accentBrush;
            keepOnlyButton.Foreground = _accentInkBrush;
            keepOnlyButton.BorderThickness = new Thickness(0);
            ToolTipService.SetToolTip(keepOnlyButton, UiText.Format($"保留当前壁纸并退订本组其他 {metrics.OtherUnsubscribableCount:N0} 个工坊项") + saved);
            keepOnlyButton.Click += async (_, _) => await KeepOnlyMemberAsync(memberIndex);
        }
        else
        {
            keepOnlyButton.Content = UiText.Get("其余项无工坊订阅可退订");
            keepOnlyButton.Background = _panelSubtleBrush;
            keepOnlyButton.BorderBrush = _borderHairlineBrush;
            keepOnlyButton.BorderThickness = new Thickness(1);
            keepOnlyButton.Foreground = _textSecondaryBrush;
        }
        if (metrics.OtherUnsubscribableCount > 0)
            actionControls.Add(keepOnlyButton);

        // Secondary row: apply / open folder / workshop / single unsubscribe
        var secondaryRow = new Grid { ColumnSpacing = 6 };
        secondaryRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        secondaryRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (snapshot.ProjectJsonPath is { Length: > 0 } projectPath)
        {
            Control applyControl = CreateApplyControl(projectPath);
            Grid.SetColumn(applyControl, 0);
            secondaryRow.Children.Add(applyControl);
            actionControls.Add(applyControl);

            var openDir = CreateNeutralButton(UiText.Get("本地目录"));
            openDir.Click += (_, _) => _options.OpenWallpaperLocation?.Invoke(projectPath);
            Grid.SetColumn(openDir, 1);
            secondaryRow.Children.Add(openDir);
            actionControls.Add(openDir);
        }

        var linksRow = new Grid { ColumnSpacing = 8 };
        linksRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        linksRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (snapshot.WorkshopId != 0)
        {
            var workshopLink = new HyperlinkButton
            {
                Content = UiText.Get("工坊页面"),
                Padding = new Thickness(2, 2, 2, 2),
                FontSize = 12,
                Foreground = _accentBrush,
                NavigateUri = new Uri($"https://steamcommunity.com/sharedfiles/filedetails/?id={snapshot.WorkshopId}")
            };
            ToolTipService.SetToolTip(workshopLink, UiText.Get("在浏览器里打开这张壁纸的 Steam 工坊页。"));
            linksRow.Children.Add(workshopLink);

            var unsubButton = CreateNeutralButton(UiText.Get("取消订阅…"));
            unsubButton.Foreground = _dangerBrush;
            ToolTipService.SetToolTip(unsubButton, UiText.Get("仅从当前 Steam 账号退订这一张壁纸。"));
            unsubButton.Click += async (_, _) => await UnsubscribeSingleMemberAsync(wallpaper);
            Grid.SetColumn(unsubButton, 1);
            linksRow.Children.Add(unsubButton);
            actionControls.Add(unsubButton);
        }

        var infoStack = new StackPanel { Spacing = 8, Padding = new Thickness(12, 10, 12, 12) };
        infoStack.Children.Add(titleRow);
        infoStack.Children.Add(specsPanel);
        if (refElement is not null) infoStack.Children.Add(refElement);
        infoStack.Children.Add(keepOnlyButton);
        if (secondaryRow.Children.Count > 0) infoStack.Children.Add(secondaryRow);
        if (linksRow.Children.Count > 0) infoStack.Children.Add(linksRow);

        var cardStack = new StackPanel { Spacing = 0 };
        cardStack.Children.Add(coverWell);
        cardStack.Children.Add(infoStack);

        var card = new Border
        {
            Background = _cardBrush,
            BorderBrush = chromeRim,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Child = cardStack
        };

        var refs = new CardVisualRefs
        {
            Card = card,
            CoverWell = coverWell,
            CoverImage = coverImage,
            ActionControls = actionControls
        };
        card.Tag = refs;
        card.PointerEntered += Card_PointerEntered;
        card.PointerExited += Card_PointerExited;
        return refs;
    }

    private Border CreateSpecRow(
        string label,
        string value,
        bool isDiff,
        IReadOnlyList<(string Text, Brush Fg, Brush Bg)> badges,
        bool isSelectable = false)
    {
        var labelText = new TextBlock
        {
            Text = label,
            FontSize = 12,
            Foreground = _textSecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        };

        var valueText = new TextBlock
        {
            Text = value,
            FontSize = 12.5,
            FontWeight = isDiff ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = _textPrimaryBrush,
            IsTextSelectionEnabled = isSelectable,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(valueText, value);

        var valueHost = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        valueHost.Children.Add(valueText);
        foreach (var (text, fg, bg) in badges)
        {
            valueHost.Children.Add(new Border
            {
                Background = bg,
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 1, 6, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = text,
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = fg
                }
            });
        }

        var rowGrid = new Grid { ColumnSpacing = 8 };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.Children.Add(labelText);
        Grid.SetColumn(valueHost, 1);
        rowGrid.Children.Add(valueHost);

        return new Border
        {
            Background = isDiff ? _specDiffBrush : _transparentBrush,
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(7, 3, 7, 3),
            Child = rowGrid
        };
    }

    private Control CreateApplyControl(string projectPath)
    {
        var monitors = _options.Monitors;
        if (monitors.Count > 1)
        {
            var split = new SplitButton
            {
                Content = UiText.Get("设为壁纸"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Height = 32,
                Padding = new Thickness(10, 0, 8, 0),
                CornerRadius = new CornerRadius(6),
                FontSize = 12.5,
                Background = _panelSubtleBrush,
                BorderBrush = _borderHairlineBrush,
                BorderThickness = new Thickness(1),
                Foreground = _textPrimaryBrush
            };
            split.Click += (_, _) => _options.SwitchWallpaper?.Invoke(projectPath, -1);
            var menu = new MenuFlyout();
            var allItem = new MenuFlyoutItem { Text = UiText.Get("应用到所有显示器") };
            allItem.Click += (_, _) => _options.SwitchWallpaper?.Invoke(projectPath, -1);
            menu.Items.Add(allItem);
            menu.Items.Add(new MenuFlyoutSeparator());
            for (int m = 0; m < monitors.Count; m++)
            {
                int idx = monitors[m].Index;
                var item = new MenuFlyoutItem { Text = UiText.Format($"应用到显示器 {m + 1}") };
                item.Click += (_, _) => _options.SwitchWallpaper?.Invoke(projectPath, idx);
                menu.Items.Add(item);
            }
            split.Flyout = menu;
            return split;
        }

        var btn = CreateNeutralButton(UiText.Get("设为壁纸"));
        btn.Click += (_, _) => _options.SwitchWallpaper?.Invoke(projectPath, -1);
        return btn;
    }

    private Button CreateNeutralButton(string text) => new()
    {
        Content = text,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        Height = 32,
        Padding = new Thickness(10, 0, 10, 0),
        CornerRadius = new CornerRadius(6),
        FontSize = 12.5,
        Background = _panelSubtleBrush,
        BorderBrush = _borderHairlineBrush,
        BorderThickness = new Thickness(1),
        Foreground = _textPrimaryBrush
    };

    private static void LoadCoverImage(Image target, FontIcon placeholder, string? previewPath)
    {
        if (string.IsNullOrWhiteSpace(previewPath))
        {
            placeholder.Visibility = Visibility.Visible;
            return;
        }
        try
        {
            string fullPath = Path.GetFullPath(previewPath);
            if (!File.Exists(fullPath))
            {
                placeholder.Visibility = Visibility.Visible;
                return;
            }
            var bmp = new BitmapImage
            {
                AutoPlay = false,
                DecodePixelWidth = CoverDecodeWidthPx,
                DecodePixelType = DecodePixelType.Physical,
                UriSource = new Uri(fullPath)
            };
            target.Source = bmp;
        }
        catch (Exception ex) when (ex is UriFormatException or IOException or UnauthorizedAccessException or ArgumentException or COMException)
        {
            placeholder.Visibility = Visibility.Visible;
        }
    }

    private void Card_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (_isClosed || sender is not Border { Tag: CardVisualRefs refs }) return;
        refs.Hovered = true;
        refs.Card.Background = _cardHoverBrush;
        refs.Card.BorderBrush = _pillBorderBrush;
    }

    private void Card_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_isClosed || sender is not Border { Tag: CardVisualRefs refs }) return;
        refs.Hovered = false;
        refs.Card.Background = _cardBrush;
        refs.Card.BorderBrush = _glassRimBrush is not null && _lastThemeSignature?.Material.Translucent == true
            && _lastThemeSignature.Value.Material.Finish != WindowFinish.Solid
            ? (Brush)_glassRimBrush
            : _borderHairlineBrush;
    }

    private double GetCardViewportWidth()
    {
        double raw = CardsScrollViewer.ActualWidth > 0 ? CardsScrollViewer.ActualWidth : Root.ActualWidth;
        return Math.Max(320, raw - 36);
    }

    private void UpdateCardLayoutForWidth(double availableWidth)
    {
        if (_isClosed || _groups.Count == 0 || _activeCards.Count == 0)
        {
            UpdateCardCoverDimensions();
            return;
        }
        double effective = Math.Max(320, availableWidth - 36);
        int targetCols = SimilarWallpaperCompareModel.ComputeColumnCount(_groups[_currentIndex].Members.Count, effective);
        if (targetCols != _lastColumnCount)
        {
            RenderCurrentGroup();
            return;
        }
        UpdateCardCoverDimensions();
    }

    private void UpdateCardCoverDimensions()
    {
        if (_isClosed || _activeCards.Count == 0 || _lastColumnCount <= 0) return;
        double effective = Math.Min(GetCardViewportWidth(), ComparisonsGrid.MaxWidth);
        double gap = ComparisonsGrid.ColumnSpacing;
        double cardWidth = (effective - gap * (_lastColumnCount - 1)) / _lastColumnCount;
        double targetHeight = Math.Clamp(Math.Round(cardWidth), 160, 520);
        foreach (var card in _activeCards)
        {
            if (double.IsNaN(card.CoverWell.Height) || Math.Abs(card.CoverWell.Height - targetHeight) >= 1.0)
                card.CoverWell.Height = targetHeight;
        }
    }
}
