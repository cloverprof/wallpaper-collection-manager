using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Controls;
using WallArchivist.Services;
using Windows.UI.Text;
using static WallArchivist.Services.BilibiliCompareViewModel;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    private readonly List<ImageSlot> _activeCompilationSlots = [];
    private readonly List<(Border Frame, CompilationEntry Entry, ulong? WorkshopId, bool IsSelected)> _activeCompilationCards = [];
    private CancellationTokenSource? _compilationAuthorCts;

    private void ReleaseCompilationSlots()
    {
        var authorCts = _compilationAuthorCts;
        _compilationAuthorCts = null;
        if (authorCts is not null)
        {
            try { authorCts.Cancel(); } catch (ObjectDisposedException) { }
            authorCts.Dispose();
        }
        foreach (var slot in _activeCompilationSlots)
            ReleaseImageSlot(slot);
        _activeCompilationSlots.Clear();
        _activeCompilationCards.Clear();
    }

    private void RenderCompilationWorkspace(BilibiliHarvestItem item, WorkbenchWorkspaceSnapshot snap)
    {
        ReleaseActiveCards();
        ReleaseCompilationSlots();
        _currentWorkspacePlan = null;
        _currentWorkspacePlanItemKey = null;
        CandidateGridHost.Children.Clear();
        CandidateGridHost.RowDefinitions.Clear();
        CandidateGridHost.ColumnDefinitions.Clear();
        _focusedCandidateIndex = -1;
        _hoveredCandidateIndex = -1;

        var entries = snap.CompilationEntries;
        if (entries.Length == 0)
        {
            WorkspaceSearchHost.Visibility = Visibility.Visible;
            var stack = new StackPanel { Spacing = 10 };
            bool hasNoListedItems = (item.ParsedCompilationItems is null || item.ParsedCompilationItems.Length == 0)
                && item.DirectIds.AllIds.Length == 0;
            string emptyMsg = item.NeedsCompilationResolution
                ? UiText.Get("等待后台搜索合集条目…")
                : hasNoListedItems
                    ? (snap.CloudLinks.Length > 0
                        ? UiText.Get("视频简介和置顶评论未列出壁纸清单（仅含网盘链接），可在上方搜索同主题壁纸")
                        : UiText.Get("视频简介和置顶评论未列出壁纸清单，可在上方手动搜索"))
                    : UiText.Get("没找到对应的工坊作品");
            stack.Children.Add(new TextBlock
            {
                Text = emptyMsg,
                FontSize = 14,
                Foreground = _textSecondaryBrush,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 20, 0, 0)
            });
            CandidateGridHost.Children.Add(stack);
            return;
        }
        WorkspaceSearchHost.Visibility = Visibility.Collapsed;

        double availW = ResolveCandidateViewportWidth();
        var gridPlan = BilibiliComparisonLayout.ComputeV3GridPlan(availW, Math.Max(1, entries.Length), _userPrefersCompact);
        _lastGridPlan = gridPlan;
        _currentGridIsCompact = gridPlan.IsCompact;
        _currentGridColumns = Math.Max(1, gridPlan.Columns);
        UpdateDensityToggleVisuals();

        int cols = Math.Max(1, gridPlan.Columns);
        int rows = (int)Math.Ceiling(entries.Length / (double)cols);
        double gap = gridPlan.Gap;
        double squareSide = gridPlan.SquareSide > 0
            ? gridPlan.SquareSide
            : Math.Max(140, gridPlan.CardWidth - (gridPlan.IsCompact ? 16 : 20));

        // Compute group-best metric highlights across all active candidates in this compilation.
        var activeCandidates = new List<RankedCandidateResult>(entries.Length);
        for (int i = 0; i < entries.Length; i++)
        {
            var e = entries[i];
            var act = e.SelectedWorkshopId is { } selId
                ? e.Candidates.FirstOrDefault(c => c.Item.Id == selId)
                : e.Candidates.FirstOrDefault();
            if (act is not null)
                activeCandidates.Add(act);
        }
        var compHighlights = MetricComparisonGroup.ComputeFromCandidates(activeCandidates, SizeComparisonPolicy.PreferSmaller);
        _compilationAuthorCts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        var authorCt = _compilationAuthorCts.Token;

        var grid = new Grid { ColumnSpacing = gap, RowSpacing = gap };
        for (int c = 0; c < cols; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int r = 0; r < rows; r++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        double scale = Root.XamlRoot?.RasterizationScale ?? 1.0;
        var wsTarget = BilibiliComparisonLayout.ResolveWorkshopListDecodeTarget(squareSide, scale);

        for (int i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            var cardEl = BuildCompilationEntryCard(item, entry, compHighlights, squareSide, gridPlan.IsCompact, wsTarget, authorCt);
            Grid.SetRow(cardEl, i / cols);
            Grid.SetColumn(cardEl, i % cols);
            grid.Children.Add(cardEl);
        }

        CandidateGridHost.Children.Add(grid);
        UpdateFailedImageRetryButton();
    }

    private Border BuildCompilationEntryCard(
        BilibiliHarvestItem item,
        CompilationEntry entry,
        MetricComparisonGroup compHighlights,
        double squareSideDip,
        bool compact,
        DecodeTarget decodeTarget,
        CancellationToken authorCt)
    {
        var active = entry.SelectedWorkshopId is { } selId
            ? entry.Candidates.FirstOrDefault(c => c.Item.Id == selId)
            : entry.Candidates.FirstOrDefault();
        bool isSelected = entry.SelectedWorkshopId is > 0;
        bool isPulsing = _pulseWorkshopId != 0 && entry.SelectedWorkshopId == _pulseWorkshopId;

        double squareSide = Math.Max(120, Math.Floor(squareSideDip));
        var cover = CreateImageSlot(cornerRadius: 8, showErrorOverlay: active is not null, preferredStretch: Stretch.UniformToFill);
        _activeCompilationSlots.Add(cover);
        cover.Frame.Width = squareSide;
        cover.Frame.Height = squareSide;
        cover.Frame.HorizontalAlignment = HorizontalAlignment.Center;
        if (active is not null)
        {
            var ws = active.Item;
            int requestSide = Math.Clamp(decodeTarget.PixelWidth, 256, 1024);
            string url = WorkshopSubscriptions.BuildCardPreviewUrl(ws.PreviewUrl, requestSide);
            _coordinator.TryGetCardPreview(ws.Id, out var bytes);
            if (bytes is null) _coordinator.TryGetCachedPreviewBytes(ws.Id, out bytes);
            BindImageSlot(cover, false, ws.Id.ToString(), ws.UpdatedUnix, string.IsNullOrEmpty(url) ? ws.PreviewUrl : url, bytes, decodeTarget, cacheWorkshopId: ws.Id, priorityOverride: ImageFetchPriority.P1, originalFallbackUrl: ws.PreviewUrl);
        }
        else
        {
            cover.ClearAll();
            // Do not leave an eternal skeleton when no candidate exists for this compilation slot.
            cover.Skeleton.Visibility = Visibility.Collapsed;
            var emptyBadge = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Spacing = 6,
                Padding = new Thickness(12)
            };
            emptyBadge.Children.Add(new FontIcon { Glyph = "\uE721", FontSize = 22, Foreground = _textSecondaryBrush, HorizontalAlignment = HorizontalAlignment.Center });
            emptyBadge.Children.Add(new TextBlock
            {
                Text = entry.LookupState == AlternativeLookupState.LookingUp
                    ? UiText.Get("正在查找…")
                    : UiText.Get("没找到对应的工坊作品"),
                FontSize = 12,
                Foreground = _textSecondaryBrush,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center
            });
            cover.Frame.Background = _panelSubtleBrush;
            if (cover.Frame.Child is Grid g)
                g.Children.Add(emptyBadge);
        }

        var title = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(active?.Item.Title) ? entry.RawTitle : active!.Item.Title,
            FontSize = 13,
            LineHeight = 18,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimaryBrush,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        if (active is not null)
            ToolTipService.SetToolTip(title, $"{entry.RawTitle}\n{active.Item.Title}");

        // Line 1 (identity): "场景 4K" left · "{Author}" right (MaxWidth ≈ 45%) · trailing inline non-G rating ink token (no box)
        var identityRow = new Grid { ColumnSpacing = 6 };
        identityRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        identityRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        identityRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var specText = new TextBlock
        {
            FontSize = 12,
            LineHeight = 17,
            Foreground = _textSecondaryBrush,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        var authorText = new TextBlock
        {
            FontSize = 12,
            LineHeight = 17,
            Foreground = _textSecondaryBrush,
            MaxWidth = Math.Max(64, Math.Floor(squareSide * 0.45)),
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        var ratingText = new TextBlock
        {
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };

        Grid.SetColumn(specText, 0);
        Grid.SetColumn(authorText, 1);
        Grid.SetColumn(ratingText, 2);
        identityRow.Children.Add(specText);
        identityRow.Children.Add(authorText);
        identityRow.Children.Add(ratingText);

        // Line 2 (metrics): Fixed 3-slot Tabular Grid (1* : 1* : Auto) = Subs | Approval | Size (no 3px bars)
        var metricRow = new Grid { ColumnSpacing = 6 };
        metricRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metricRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metricRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var subsSlot = new CardMetricSlot(TextAlignment.Left, fontSize: 12, lineHeight: 17);
        var approvalSlot = new CardMetricSlot(TextAlignment.Center, fontSize: 12, lineHeight: 17);
        var sizeSlot = new CardMetricSlot(TextAlignment.Right, fontSize: 12, lineHeight: 17);
        Grid.SetColumn(subsSlot.TextBlock, 0);
        Grid.SetColumn(approvalSlot.TextBlock, 1);
        Grid.SetColumn(sizeSlot.TextBlock, 2);
        metricRow.Children.Add(subsSlot.TextBlock);
        metricRow.Children.Add(approvalSlot.TextBlock);
        metricRow.Children.Add(sizeSlot.TextBlock);

        if (active is not null)
        {
            var ws = active.Item;
            string wsKey = ws.Id.ToString(CultureInfo.InvariantCulture);
            specText.Text = FormatIdentitySpec(ws.WallpaperType, ws.Resolution, ws.Tags);

            string author = ws.CreatorName ?? _options.Gateway.GetCachedAuthorName(ws.OwnerSteamId) ?? "";
            authorText.Text = author;
            if (!string.IsNullOrEmpty(author))
                ToolTipService.SetToolTip(authorText, author);
            else if (ws.OwnerSteamId != 0)
                _ = ResolveCompilationAuthorAsync(authorText, ws, authorCt);

            CardMetricSlot.ApplyRatingToken(
                ratingText,
                MetricFormat.WorkshopRatingToken(ws.Rating),
                _glassControlBrushes.RatingAdultInk,
                _glassControlBrushes.RatingMatureInk);

            var subsParts = MetricFormat.Subs(ws.Subscriptions, ws.HasSubscriptionCount);
            bool bestSubs = subsParts.HasValue && compHighlights.IsBestSubscriptions(wsKey);
            subsSlot.Apply(
                subsParts,
                _textPrimaryBrush,
                _textSecondaryBrush,
                _glassControlBrushes.MetricBestInk,
                isBest: bestSubs,
                showUnit: true,
                tooltipOverride: compHighlights.GetSubscriptionTooltip(wsKey, ws.Subscriptions, ws.HasSubscriptionCount));

            var approvalParts = MetricFormat.Approval(ws.VotesUp, ws.VotesDown, ws.HasVoteCounts);
            bool bestApproval = approvalParts.HasValue && compHighlights.IsBestApproval(wsKey);
            approvalSlot.Apply(
                approvalParts,
                _textPrimaryBrush,
                _textSecondaryBrush,
                _glassControlBrushes.MetricBestInk,
                isBest: bestApproval,
                showUnit: true,
                tooltipOverride: compHighlights.GetApprovalTooltip(wsKey, ws.VotesUp, ws.VotesDown, ws.HasVoteCounts));

            var sizeParts = MetricFormat.Size(ws.FileSizeBytes);
            bool bestSize = sizeParts.HasValue && compHighlights.IsBestSize(wsKey);
            sizeSlot.Apply(
                sizeParts,
                _textPrimaryBrush,
                _textSecondaryBrush,
                _glassControlBrushes.MetricBestInk,
                isBest: bestSize,
                showUnit: true,
                tooltipOverride: compHighlights.GetSizeTooltip(wsKey, ws.FileSizeBytes > 0 ? (ulong)ws.FileSizeBytes : 0));
        }
        else
        {
            specText.Text = entry.LookupState == AlternativeLookupState.LookingUp
                ? UiText.Get("正在查找…")
                : entry.LookupState == AlternativeLookupState.Empty
                    ? UiText.Get("没找到对应的工坊作品")
                    : UiText.Get("还没选");
        }

        bool isOwned = active is not null && (item.AlreadyOwnedWorkshopIds.Contains(active.Item.Id) || _coordinator.IsOwned(active.Item));
        int altCount = entry.Candidates.Count;
        string altLinkLabel = FormatAlternativeVersionsLink(altCount, isOwned);

        FrameworkElement? leftActionControl = null;
        if (!isOwned && entry.LookupState == AlternativeLookupState.LookingUp)
        {
            leftActionControl = new TextBlock
            {
                Text = UiText.Get("正在查找…"),
                FontSize = 12,
                LineHeight = 17,
                Foreground = _textSecondaryBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
        }
        else if (!string.IsNullOrEmpty(altLinkLabel))
        {
            var altLinkText = new TextBlock
            {
                Text = altLinkLabel,
                FontSize = 12,
                LineHeight = 17,
                Foreground = _textSecondaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
                VerticalAlignment = VerticalAlignment.Center
            };
            var altLinkBtn = new Button
            {
                Content = altLinkText,
                MinHeight = 32,
                Height = 32,
                MinWidth = 0,
                Padding = new Thickness(2, 0, 4, 0),
                Background = _transparentBrush,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(4),
                HorizontalAlignment = HorizontalAlignment.Left,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                IsEnabled = !_isScanning && !_isExecuting
            };
            altLinkBtn.PointerEntered += (_, _) => altLinkText.TextDecorations = TextDecorations.Underline;
            altLinkBtn.PointerExited += (_, _) => altLinkText.TextDecorations = TextDecorations.None;
            altLinkBtn.Click += (_, _) => OpenCompilationVersionFlyout(altLinkBtn, item, entry);
            leftActionControl = altLinkBtn;
        }

        FrameworkElement rightActionControl;
        if (isOwned)
        {
            rightActionControl = new TextBlock
            {
                Text = UiText.Get("已在库中"),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = _dotExactBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 4, 0)
            };
        }
        else
        {
            var pickBtn = new Button
            {
                Content = isSelected ? UiText.Get("✓ 已选") : UiText.Get("选择"),
                Style = (Style)Application.Current.Resources[isSelected ? "GlassPrimaryButtonStyle" : "GlassCompactButtonStyle"],
                IsEnabled = active is not null && !_isScanning && !_isExecuting
            };
            pickBtn.Click += (_, _) =>
            {
                if (active is null) return;
                var res = _coordinator.SelectCompilationVersion(item.Key, entry.EntryId, isSelected ? null : active.Item.Id);
                if (!res.Succeeded)
                {
                    if (res.Reason == WorkbenchActionReason.AlreadyOwned)
                    {
                        _options.ShowToast(UiText.Get("已在库中"), active.Item.Title);
                        BindWorkspaceForItem(item);
                    }
                    return;
                }
                UiSoundService.Shared.Play(UiSoundCue.Tap);
                AfterItemMutated(item);
            };
            rightActionControl = pickBtn;
        }

        cover.Frame.Tapped += (_, e) =>
        {
            if (IsEventFromRetryButton(e.OriginalSource))
                return;
            if (active is null) return;
            e.Handled = true;
            OpenInspectorForCompilationEntry(item, entry, active);
        };

        var bottomRow = new Grid { ColumnSpacing = 6, MinHeight = 32, VerticalAlignment = VerticalAlignment.Bottom };
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (leftActionControl is not null)
        {
            Grid.SetColumn(leftActionControl, 0);
            bottomRow.Children.Add(leftActionControl);
        }
        Grid.SetColumn(rightActionControl, 1);
        bottomRow.Children.Add(rightActionControl);

        var metaStack = new StackPanel { Spacing = 4 };
        metaStack.Children.Add(title);
        metaStack.Children.Add(identityRow);
        metaStack.Children.Add(metricRow);

        var cardGrid = new Grid { RowSpacing = 6 };
        cardGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        cardGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        cardGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(cover.Frame, 0);
        Grid.SetRow(metaStack, 1);
        Grid.SetRow(bottomRow, 2);
        cardGrid.Children.Add(cover.Frame);
        cardGrid.Children.Add(metaStack);
        cardGrid.Children.Add(bottomRow);

        // Fixed 2 DIP border matches normal CandidateCardView with zero layout shift.
        var cardBorder = new Border
        {
            CornerRadius = new CornerRadius(compact ? 8 : 10),
            Padding = new Thickness(compact ? 6 : 8),
            Background = isSelected || isPulsing ? _selectedTintBrush : _cardBrush,
            BorderBrush = isSelected || isPulsing ? _tabAccentLineBrush : _borderHairlineBrush,
            BorderThickness = new Thickness(2),
            VerticalAlignment = VerticalAlignment.Stretch,
            Child = cardGrid
        };
        _activeCompilationCards.Add((cardBorder, entry, active?.Item.Id, isSelected));
        return cardBorder;
    }

    private async Task ResolveCompilationAuthorAsync(TextBlock target, WorkshopRemoteItem ws, CancellationToken ct)
    {
        try
        {
            string? author = await _authors.ResolveAsync(ws, ct);
            if (_isClosed || ct.IsCancellationRequested || string.IsNullOrWhiteSpace(author)) return;
            target.Text = author;
            ToolTipService.SetToolTip(target, author);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { }
    }

    private void OpenCompilationVersionFlyout(FrameworkElement target, BilibiliHarvestItem item, CompilationEntry entry)
    {
        if (_isClosed) return;
        var flyout = UiFlyouts.Decorate(new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft });
        var host = new StackPanel { Width = 420, Spacing = 8, Padding = new Thickness(4) };

        host.Children.Add(new TextBlock
        {
            Text = $"{entry.RawTitle} · {UiText.Get("选择版本")}",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var liveEntry = entry;
        bool dirty = false;
        bool flyoutClosed = false;
        var listHost = new StackPanel { Spacing = 4 };
        var listScroll = new ScrollViewer
        {
            Content = listHost,
            MaxHeight = 360,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        host.Children.Add(listScroll);

        void PopulateVersions(CompilationEntry currentEntry)
        {
            listHost.Children.Clear();
            if (currentEntry.Candidates.Count == 0)
            {
                listHost.Children.Add(new TextBlock
                {
                    Text = currentEntry.LookupState == AlternativeLookupState.LookingUp
                        ? UiText.Get("正在查找…")
                        : UiText.Get("没找到其他版本"),
                    FontSize = 13,
                    Foreground = _textSecondaryBrush
                });
                return;
            }

            var flyoutHighlights = MetricComparisonGroup.ComputeFromCandidates(
                currentEntry.Candidates,
                SizeComparisonPolicy.PreferSmaller);

            foreach (var cand in currentEntry.Candidates)
            {
                var ws = cand.Item;
                string wsKey = ws.Id.ToString(CultureInfo.InvariantCulture);
                bool active = currentEntry.SelectedWorkshopId == ws.Id;
                bool candOwned = item.AlreadyOwnedWorkshopIds.Contains(ws.Id) || _coordinator.IsOwned(ws);
                string spec = FormatIdentitySpec(ws.WallpaperType, ws.Resolution, ws.Tags);
                string author = ws.CreatorName ?? _options.Gateway.GetCachedAuthorName(ws.OwnerSteamId) ?? "";

                var row = new Grid { ColumnSpacing = 8, RowSpacing = 3 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                var tCheck = new TextBlock
                {
                    Text = active ? "✓" : (candOwned ? "●" : ""),
                    Foreground = _dotExactBrush,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetRowSpan(tCheck, 2);
                row.Children.Add(tCheck);

                // Row 1: Title + inline non-G rating ink token + 已在库中
                var headerRow = new Grid { ColumnSpacing = 6 };
                headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var tTitle = new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(ws.Title) ? $"#{ws.Id}" : ws.Title,
                    FontSize = 13,
                    LineHeight = 18,
                    FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = _textPrimaryBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxLines = 1,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var tRating = new TextBlock { TextWrapping = TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center };
                CardMetricSlot.ApplyRatingToken(
                    tRating,
                    MetricFormat.WorkshopRatingToken(ws.Rating),
                    _glassControlBrushes.RatingAdultInk,
                    _glassControlBrushes.RatingMatureInk);

                Grid.SetColumn(tTitle, 0);
                Grid.SetColumn(tRating, 1);
                headerRow.Children.Add(tTitle);
                headerRow.Children.Add(tRating);

                if (candOwned)
                {
                    var tOwned = new TextBlock
                    {
                        Text = UiText.Get("已在库中"),
                        FontSize = 12,
                        LineHeight = 17,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = _dotExactBrush,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Grid.SetColumn(tOwned, 2);
                    headerRow.Children.Add(tOwned);
                }
                Grid.SetColumn(headerRow, 1);
                Grid.SetRow(headerRow, 0);
                row.Children.Add(headerRow);

                // Row 2: 4 fixed cols — 场景 4K | 3.6万 订阅 | 94% | 21.0 MB (NO dots; author in tooltip)
                var metricRow = new Grid { ColumnSpacing = 8 };
                metricRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
                metricRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                metricRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
                metricRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });

                var tSpec = new TextBlock
                {
                    Text = spec,
                    FontSize = 12,
                    LineHeight = 17,
                    Foreground = _textSecondaryBrush,
                    TextWrapping = TextWrapping.NoWrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var fSubs = new CardMetricSlot(TextAlignment.Left, fontSize: 12, lineHeight: 17);
                var fApproval = new CardMetricSlot(TextAlignment.Right, fontSize: 12, lineHeight: 17);
                var fSize = new CardMetricSlot(TextAlignment.Right, fontSize: 12, lineHeight: 17);

                var subsParts = MetricFormat.Subs(ws.Subscriptions, ws.HasSubscriptionCount);
                fSubs.Apply(
                    subsParts,
                    _textPrimaryBrush,
                    _textSecondaryBrush,
                    _glassControlBrushes.MetricBestInk,
                    isBest: subsParts.HasValue && flyoutHighlights.IsBestSubscriptions(wsKey),
                    showUnit: true,
                    tooltipOverride: flyoutHighlights.GetSubscriptionTooltip(wsKey, ws.Subscriptions, ws.HasSubscriptionCount));

                var approvalParts = MetricFormat.Approval(ws.VotesUp, ws.VotesDown, ws.HasVoteCounts);
                fApproval.Apply(
                    approvalParts,
                    _textPrimaryBrush,
                    _textSecondaryBrush,
                    _glassControlBrushes.MetricBestInk,
                    isBest: approvalParts.HasValue && flyoutHighlights.IsBestApproval(wsKey),
                    showUnit: false,
                    tooltipOverride: flyoutHighlights.GetApprovalTooltip(wsKey, ws.VotesUp, ws.VotesDown, ws.HasVoteCounts));

                var sizeParts = MetricFormat.Size(ws.FileSizeBytes);
                fSize.Apply(
                    sizeParts,
                    _textPrimaryBrush,
                    _textSecondaryBrush,
                    _glassControlBrushes.MetricBestInk,
                    isBest: sizeParts.HasValue && flyoutHighlights.IsBestSize(wsKey),
                    showUnit: true,
                    tooltipOverride: flyoutHighlights.GetSizeTooltip(wsKey, ws.FileSizeBytes > 0 ? (ulong)ws.FileSizeBytes : 0));

                Grid.SetColumn(tSpec, 0);
                Grid.SetColumn(fSubs.TextBlock, 1);
                Grid.SetColumn(fApproval.TextBlock, 2);
                Grid.SetColumn(fSize.TextBlock, 3);
                metricRow.Children.Add(tSpec);
                metricRow.Children.Add(fSubs.TextBlock);
                metricRow.Children.Add(fApproval.TextBlock);
                metricRow.Children.Add(fSize.TextBlock);
                Grid.SetColumn(metricRow, 1);
                Grid.SetRow(metricRow, 1);
                row.Children.Add(metricRow);

                var tipLines = new List<string>(3);
                if (!string.IsNullOrWhiteSpace(ws.Title)) tipLines.Add(ws.Title);
                if (!string.IsNullOrWhiteSpace(author)) tipLines.Add(author);
                if (!string.IsNullOrWhiteSpace(approvalParts.Tooltip)) tipLines.Add(approvalParts.Tooltip);
                if (candOwned) tipLines.Add(UiText.Get("已在库中"));
                string rowTip = string.Join("\n", tipLines);

                if (candOwned)
                {
                    var ownedRow = new Border
                    {
                        Child = row,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        Padding = new Thickness(8, 6, 8, 6),
                        CornerRadius = new CornerRadius(6),
                        Background = active ? _selectedTintBrush : _transparentBrush,
                        BorderThickness = new Thickness(active ? 1 : 0),
                        BorderBrush = _tabAccentLineBrush
                    };
                    if (!string.IsNullOrWhiteSpace(rowTip))
                        ToolTipService.SetToolTip(ownedRow, rowTip);
                    listHost.Children.Add(ownedRow);
                }
                else
                {
                    var btn = new Button
                    {
                        Content = row,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        Padding = new Thickness(8, 6, 8, 6),
                        CornerRadius = new CornerRadius(6),
                        Background = active ? _selectedTintBrush : _transparentBrush,
                        BorderThickness = new Thickness(active ? 1 : 0),
                        BorderBrush = _tabAccentLineBrush
                    };
                    if (!string.IsNullOrWhiteSpace(rowTip))
                        ToolTipService.SetToolTip(btn, rowTip);
                    ulong chosenId = ws.Id;
                    btn.Click += (_, _) =>
                    {
                        var resMut = _coordinator.SelectCompilationVersion(item.Key, currentEntry.EntryId, chosenId);
                        if (resMut.Succeeded)
                        {
                            dirty = false;
                            UiSoundService.Shared.Play(UiSoundCue.Tap);
                            flyout.Hide();
                            AfterItemMutated(item);
                        }
                        else if (resMut.Reason == WorkbenchActionReason.AlreadyOwned)
                        {
                            _options.ShowToast(UiText.Get("已在库中"), ws.Title);
                        }
                    };
                    listHost.Children.Add(btn);
                }
            }
        }

        PopulateVersions(entry);

        var compactBtnStyle = (Style)Application.Current.Resources["GlassCompactButtonStyle"];
        var footer = new Grid { ColumnSpacing = 8 };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var lookupBtn = new Button
        {
            Content = UiText.Get("查找更多"),
            Style = compactBtnStyle,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = !_isScanning && !_isExecuting
        };
        var compareBtn = new Button
        {
            Content = UiText.Get("对比封面"),
            Style = compactBtnStyle,
            IsEnabled = entry.Candidates.Count > 0
        };
        compareBtn.Click += (_, _) =>
        {
            var latest = liveEntry;
            flyout.Hide();
            var cur = latest.Candidates.FirstOrDefault(c => c.Item.Id == latest.SelectedWorkshopId) ?? latest.Candidates.FirstOrDefault();
            if (cur is not null) OpenInspectorForCompilationEntry(item, latest, cur);
        };
        lookupBtn.Click += async (_, _) =>
        {
            lookupBtn.IsEnabled = false;
            lookupBtn.Content = UiText.Get("正在查找…");
            try
            {
                var res = await _coordinator.LookupAlternativesAsync(item.Key, liveEntry.EntryId, _windowCts.Token);
                if (_isClosed) return;
                liveEntry = _coordinator.EnsureCompilationEntries(item).FirstOrDefault(e => e.EntryId == liveEntry.EntryId) ?? liveEntry;
                if (!flyoutClosed)
                {
                    PopulateVersions(liveEntry);
                    compareBtn.IsEnabled = liveEntry.Candidates.Count > 0;
                    lookupBtn.Content = res.State == AlternativeLookupState.Empty ? UiText.Get("没找到其他版本") : UiText.Get("查找更多");
                    dirty = true;
                }
                else if (ReferenceEquals(CurrentItem, item))
                {
                    BindWorkspaceForItem(item);
                }
                RefreshVisibleWheelStates();
                UpdateExecutionBar();
                PersistCheckpointNowIfIdle();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!_isClosed) _options.ShowToast(UiText.Get("查找失败"), ex.Message);
            }
            finally
            {
                if (!_isClosed && !flyoutClosed) lookupBtn.IsEnabled = !_isScanning && !_isExecuting;
            }
        };

        flyout.Closed += (_, _) =>
        {
            flyoutClosed = true;
            if (dirty && !_isClosed && ReferenceEquals(CurrentItem, item))
                BindWorkspaceForItem(item);
        };

        Grid.SetColumn(compareBtn, 1);
        footer.Children.Add(lookupBtn);
        footer.Children.Add(compareBtn);
        host.Children.Add(footer);

        flyout.Content = host;
        flyout.ShowAt(target);
    }

    private void SelectAllCompilationEntries(BilibiliHarvestItem item)
    {
        var entries = _coordinator.EnsureCompilationEntries(item);
        foreach (var entry in entries)
        {
            if (entry.SelectedWorkshopId is > 0) continue;
            var best = entry.Candidates.FirstOrDefault();
            if (best is not null)
                _coordinator.SelectCompilationVersion(item.Key, entry.EntryId, best.Item.Id);
        }
        AfterItemMutated(item);
    }

    private void DeselectAllCompilationEntries(BilibiliHarvestItem item)
    {
        var entries = _coordinator.EnsureCompilationEntries(item);
        foreach (var entry in entries)
        {
            if (entry.SelectedWorkshopId is > 0)
                _coordinator.SelectCompilationVersion(item.Key, entry.EntryId, null);
        }
        AfterItemMutated(item);
    }

    private async Task LookupAllCompilationAlternativesAsync(BilibiliHarvestItem item)
    {
        if (_isScanning || _isExecuting) return;
        var entries = _coordinator.EnsureCompilationEntries(item);
        foreach (var entry in entries)
        {
            if (_isClosed) return;
            if (entry.LookupState == AlternativeLookupState.Loaded) continue;
            try
            {
                await _coordinator.LookupAlternativesAsync(item.Key, entry.EntryId, _windowCts.Token);
                if (!_isClosed) AfterItemMutated(item);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception) { }
        }
    }
}
