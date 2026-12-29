using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Controls;
using WallArchivist.Services;
using static WallArchivist.Services.BilibiliCompareViewModel;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    private sealed class CandidateCardView
    {
        public required Border Frame;
        public required Border CoverHost;
        public required ImageSlot Cover;
        public required HyperlinkButton TitleLink;
        public required TextBlock TitleText;
        public required TextBlock SpecText;
        public required TextBlock AuthorText;
        public required TextBlock RatingTokenText;
        public required Grid MetricRow;
        public required ColumnDefinition SubsMetricColumn;
        public required TextBlock CoverMetric;
        public required Run CoverPrefixRun;
        public required Run CoverValueRun;
        public required CardMetricSlot SubsSlot;
        public required CardMetricSlot SizeSlot;
        public required TextBlock FilterHint;
        public required Button ActionButton;
        public required TextBlock HardStatus;
        public required TextShadowHelper MetaShadowHelper;
        public required TextBlock[] ShadowTargets;

        public BilibiliHarvestItem? BoundItem;
        public CandidatePresentation? Presentation;
        public int DisplayIndex = -1;
        public bool IsSelected;
        public bool IsHovered;
        public bool IsPulsing;
        public CancellationTokenSource? AuthorCts;

        public void CancelAuthor()
        {
            var cts = AuthorCts;
            AuthorCts = null;
            if (cts is null) return;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        public void Clear()
        {
            CancelAuthor();
            MetaShadowHelper.Clear();
            Cover.ClearAll();
            BoundItem = null;
            Presentation = null;
            DisplayIndex = -1;
            IsSelected = false;
            IsHovered = false;
            IsPulsing = false;
        }

        public void Dispose()
        {
            Clear();
            MetaShadowHelper.Dispose();
        }
    }

    private CandidateCardView CreateCandidateCardView()
    {
        var cover = CreateImageSlot(cornerRadius: 8, preferredStretch: Stretch.UniformToFill);

        var coverHost = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = _transparentBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = cover.Frame
        };

        var titleText = new TextBlock
        {
            FontSize = 13,
            LineHeight = 18,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimaryBrush,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var titleLink = new HyperlinkButton
        {
            Content = titleText,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left
        };

        // Line 1 (identity): 场景 4K left · {Author} right (MaxWidth ≈ 45%) · trailing inline non-G rating ink token (no box)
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
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        var ratingTokenText = new TextBlock
        {
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        var identityRow = new Grid { ColumnSpacing = 6 };
        identityRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        identityRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        identityRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(specText, 0);
        Grid.SetColumn(authorText, 1);
        Grid.SetColumn(ratingTokenText, 2);
        identityRow.Children.Add(specText);
        identityRow.Children.Add(authorText);
        identityRow.Children.Add(ratingTokenText);

        // Line 2 (metrics): Standard 3 slots (封面 92% | 3.6万 订阅 | 21.0 MB), Compact 2 slots (封面 92% | 21.0 MB), NO 3px bars
        var coverPrefixRun = new Run();
        var coverValueRun = new Run();
        var coverMetric = new TextBlock
        {
            FontSize = 12,
            LineHeight = 17,
            MinHeight = 17,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(coverMetric, FontNumeralAlignment.Tabular);
        coverMetric.Inlines.Add(coverPrefixRun);
        coverMetric.Inlines.Add(coverValueRun);

        var subsSlot = new CardMetricSlot(TextAlignment.Center, fontSize: 12, lineHeight: 17);
        var sizeSlot = new CardMetricSlot(TextAlignment.Right, fontSize: 12, lineHeight: 17);

        var subsCol = new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) };
        var metricRow = new Grid { ColumnSpacing = 6 };
        metricRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metricRow.ColumnDefinitions.Add(subsCol);
        metricRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(coverMetric, 0);
        Grid.SetColumn(subsSlot.TextBlock, 1);
        Grid.SetColumn(sizeSlot.TextBlock, 2);
        metricRow.Children.Add(coverMetric);
        metricRow.Children.Add(subsSlot.TextBlock);
        metricRow.Children.Add(sizeSlot.TextBlock);

        var filterHint = new TextBlock
        {
            FontSize = 12,
            Foreground = _dotPendingBrush,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Visibility = Visibility.Collapsed
        };

        var actionBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var hardStatus = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        var actionHost = new Grid { MinHeight = 32 };
        actionHost.Children.Add(hardStatus);
        actionHost.Children.Add(actionBtn);

        var metaContent = new StackPanel
        {
            Spacing = 4,
            Children = { titleLink, identityRow, metricRow, filterHint }
        };
        var metaGrid = new Grid { Children = { metaContent } };
        var metaShadowHost = TextShadowHelper.EnsureBehindHost(metaGrid, "CandidateMetaShadowHost", insertIndex: 0);
        var metaShadowHelper = new TextShadowHelper(metaShadowHost);
        TextBlock[] shadowTargets = [titleText, coverMetric, subsSlot.TextBlock, sizeSlot.TextBlock];

        var metaPlate = new Border
        {
            Background = _metaScrimBrush,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 4, 6, 4),
            VerticalAlignment = VerticalAlignment.Stretch,
            Child = metaGrid
        };

        // 3-row Grid (Auto / * / Auto) keeps actionHost bottom-aligned across sibling cards even when titles wrap to 2 lines.
        actionHost.VerticalAlignment = VerticalAlignment.Bottom;
        var cardGrid = new Grid { RowSpacing = 6 };
        cardGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        cardGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        cardGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(coverHost, 0);
        Grid.SetRow(metaPlate, 1);
        Grid.SetRow(actionHost, 2);
        cardGrid.Children.Add(coverHost);
        cardGrid.Children.Add(metaPlate);
        cardGrid.Children.Add(actionHost);

        // Fixed 2 DIP border prevents any layout jump on hover/select/pulse (Astra Section 4.3).
        var frame = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8),
            BorderThickness = new Thickness(2),
            Background = _cardBrush,
            BorderBrush = _borderHairlineBrush,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsTabStop = true,
            UseSystemFocusVisuals = true,
            Child = cardGrid
        };

        var view = new CandidateCardView
        {
            Frame = frame,
            CoverHost = coverHost,
            Cover = cover,
            TitleLink = titleLink,
            TitleText = titleText,
            SpecText = specText,
            AuthorText = authorText,
            RatingTokenText = ratingTokenText,
            MetricRow = metricRow,
            SubsMetricColumn = subsCol,
            CoverMetric = coverMetric,
            CoverPrefixRun = coverPrefixRun,
            CoverValueRun = coverValueRun,
            SubsSlot = subsSlot,
            SizeSlot = sizeSlot,
            FilterHint = filterHint,
            ActionButton = actionBtn,
            HardStatus = hardStatus,
            MetaShadowHelper = metaShadowHelper,
            ShadowTargets = shadowTargets
        };

        coverHost.Tapped += (_, e) =>
        {
            if (IsEventFromRetryButton(e.OriginalSource))
                return;
            e.Handled = true;
            if (view.BoundItem is { } item && view.DisplayIndex >= 0)
            {
                _focusedCandidateIndex = view.DisplayIndex;
                OpenInspectorForCurrent(item, view.DisplayIndex);
            }
        };
        frame.PointerEntered += (_, _) =>
        {
            view.IsHovered = true;
            _hoveredCandidateIndex = view.DisplayIndex;
            UpdateCardSurface(view);
        };
        frame.PointerExited += (_, _) =>
        {
            view.IsHovered = false;
            if (_hoveredCandidateIndex == view.DisplayIndex) _hoveredCandidateIndex = -1;
            UpdateCardSurface(view);
        };
        frame.GotFocus += (_, _) =>
        {
            if (view.DisplayIndex >= 0) _focusedCandidateIndex = view.DisplayIndex;
        };
        actionBtn.Click += (_, _) =>
        {
            if (view.BoundItem is { } item && view.Presentation is { } pres)
                HandleCardActionClick(item, pres);
        };
        return view;
    }

    private void BindCandidateCard(
        CandidateCardView card,
        BilibiliHarvestItem item,
        CandidatePresentation pres,
        GroupMetricHighlights highlights,
        int minVisualPercent,
        bool compact,
        double squareSideDip,
        DecodeTarget decodeTarget,
        int displayIndex)
    {
        var ranked = pres.Candidate;
        var ws = ranked.Item;
        card.BoundItem = item;
        card.Presentation = pres;
        card.DisplayIndex = displayIndex;

        // Strictly 1:1 square vertical Workshop cover filled edge-to-edge (UniformToFill, zero sidebars).
        double squareSide = Math.Max(120, Math.Floor(squareSideDip));
        card.Frame.CornerRadius = new CornerRadius(compact ? 8 : 10);
        card.Frame.Padding = new Thickness(compact ? 6 : 8);
        card.CoverHost.Width = squareSide;
        card.CoverHost.Height = squareSide;
        card.Cover.PreferredStretch = Stretch.UniformToFill;
        card.Cover.Image.Stretch = Stretch.UniformToFill;
        card.Cover.Skeleton.Background = _skeletonBrush;

        int requestSide = Math.Clamp(decodeTarget.PixelWidth, 256, 1024);
        string url = WorkshopSubscriptions.BuildCardPreviewUrl(ws.PreviewUrl, requestSide);
        _coordinator.TryGetCardPreview(ws.Id, out var bytes);
        if (bytes is null) _coordinator.TryGetCachedPreviewBytes(ws.Id, out bytes);
        BindImageSlot(
            card.Cover,
            isBiliCover: false,
            identity: ws.Id.ToString(),
            updatedUnix: ws.UpdatedUnix,
            url: string.IsNullOrEmpty(url) ? ws.PreviewUrl : url,
            cachedBytes: bytes,
            target: decodeTarget,
            cacheWorkshopId: ws.Id,
            priorityOverride: displayIndex < 4 ? ImageFetchPriority.P1 : ImageFetchPriority.P2,
            originalFallbackUrl: ws.PreviewUrl);

        card.TitleText.Text = string.IsNullOrWhiteSpace(ws.Title) ? $"#{ws.Id}" : ws.Title;
        card.TitleText.FontSize = 13;
        card.TitleText.LineHeight = 18;
        card.TitleText.Foreground = _textPrimaryBrush;
        BindExternalOpenButton(card.TitleLink, $"https://steamcommunity.com/sharedfiles/filedetails/?id={ws.Id}");

        // Line 1 (identity): same clean grammar in both Standard & Compact (no space-padded flat string).
        string specText = FormatIdentitySpec(ws.WallpaperType, ws.Resolution, ws.Tags);
        string author = ws.CreatorName ?? _options.Gateway.GetCachedAuthorName(ws.OwnerSteamId) ?? "";
        card.SpecText.Text = specText;
        card.SpecText.Foreground = _textSecondaryBrush;
        card.AuthorText.Text = author;
        card.AuthorText.Foreground = _textSecondaryBrush;
        card.AuthorText.MaxWidth = Math.Max(60, Math.Floor(squareSide * 0.45));
        ToolTipService.SetToolTip(card.AuthorText, string.IsNullOrWhiteSpace(author) ? null : author);
        CardMetricSlot.ApplyRatingToken(
            card.RatingTokenText,
            MetricFormat.WorkshopRatingToken(ws.Rating),
            _glassControlBrushes.RatingAdultInk,
            _glassControlBrushes.RatingMatureInk);

        if (ws.OwnerSteamId != 0 && string.IsNullOrWhiteSpace(ws.CreatorName))
        {
            card.CancelAuthor();
            var cts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
            card.AuthorCts = cts;
            _ = ResolveCardAuthorAsync(card, ws, cts);
        }

        // Line 2 (metrics): Standard = 3 slots (封面 92% | 3.6万 订阅 | 21.0 MB); Compact = 2 slots (封面 92% | 21.0 MB)
        card.MetricRow.Visibility = Visibility.Visible;
        var origin = item.GetCandidateMatchOrigin(ranked);
        var coverMetric = BilibiliCandidateDecision.FormatCoverMetric(ranked, minVisualPercent, origin);
        bool isTrustedDirect = coverMetric.BarState == CoverBarState.DirectId;
        bool bestVis = isTrustedDirect || (coverMetric.BarState == CoverBarState.Eligible && highlights.IsBestVisual(ws.Id));

        if (isTrustedDirect)
        {
            card.CoverPrefixRun.Text = "";
            card.CoverValueRun.Text = UiText.Get("工坊直链");
            card.CoverValueRun.Foreground = _glassControlBrushes.MetricBestInk;
            card.CoverValueRun.FontWeight = FontWeights.SemiBold;
        }
        else if (coverMetric.BarState == CoverBarState.Unverified)
        {
            card.CoverPrefixRun.Text = UiText.Get("还没比较封面");
            card.CoverPrefixRun.Foreground = _textSecondaryBrush;
            card.CoverValueRun.Text = "";
        }
        else
        {
            card.CoverPrefixRun.Text = UiText.Get("封面") + " ";
            card.CoverPrefixRun.Foreground = _textSecondaryBrush;
            card.CoverValueRun.Text = $"{coverMetric.ValueNumber}{coverMetric.ValueUnit}";
            card.CoverValueRun.Foreground = coverMetric.BarState == CoverBarState.BelowThreshold
                ? _dotPendingBrush
                : (bestVis ? _glassControlBrushes.MetricBestInk : _textPrimaryBrush);
            card.CoverValueRun.FontWeight = bestVis ? FontWeights.SemiBold : FontWeights.Normal;
        }
        ToolTipService.SetToolTip(
            card.CoverMetric,
            coverMetric.BarState == CoverBarState.Unverified
                ? UiText.Get("扫描时预览图下载超时或解码失败，未能完成封面比对")
                : coverMetric.Tooltip);

        var subsParts = MetricFormat.Subs(ws.Subscriptions, ws.HasSubscriptionCount);
        var approvalParts = MetricFormat.Approval(ws.VotesUp, ws.VotesDown, ws.HasVoteCounts);
        var sizeParts = MetricFormat.Size(ws.FileSizeBytes);

        if (compact)
        {
            card.SubsMetricColumn.Width = new GridLength(0);
            card.SubsSlot.TextBlock.Visibility = Visibility.Collapsed;
        }
        else
        {
            card.SubsMetricColumn.Width = new GridLength(1, GridUnitType.Star);
            card.SubsSlot.TextBlock.Visibility = Visibility.Visible;
            bool bestSubs = subsParts.HasValue && highlights.IsBestSubscriptions(ws.Id);
            string subsTip = bestSubs ? UiText.Get("本组订阅最多") : subsParts.Tooltip;
            if (!string.IsNullOrWhiteSpace(approvalParts.Tooltip))
                subsTip = string.IsNullOrWhiteSpace(subsTip) ? approvalParts.Tooltip : $"{subsTip} · {approvalParts.Tooltip}";
            card.SubsSlot.Apply(
                subsParts,
                _textPrimaryBrush,
                _textSecondaryBrush,
                _glassControlBrushes.MetricBestInk,
                isBest: bestSubs,
                showUnit: true,
                tooltipOverride: subsTip);
        }

        bool bestSize = sizeParts.HasValue && highlights.IsBestSize(ws.Id);
        string sizeTip = FormatCandidateSizeTooltip(highlights, ws.Id, ws.FileSizeBytes);
        card.SizeSlot.Apply(
            sizeParts,
            _textPrimaryBrush,
            _textSecondaryBrush,
            _glassControlBrushes.MetricBestInk,
            isBest: bestSize,
            showUnit: true,
            tooltipOverride: sizeTip);

        if (compact)
        {
            string tip = string.Join(" · ", new[]
            {
                author,
                subsParts.FullText,
                approvalParts.Tooltip
            }.Where(s => !string.IsNullOrWhiteSpace(s)));
            ToolTipService.SetToolTip(card.Frame, string.IsNullOrWhiteSpace(tip) ? null : tip);
        }
        else
        {
            ToolTipService.SetToolTip(card.Frame, null);
        }

        // Honest filter note strictly when excluded (never block manual soft override).
        bool showHint = !pres.IsEligible && !pres.Decision.IsHardBlocked;
        card.FilterHint.Visibility = showHint ? Visibility.Visible : Visibility.Collapsed;
        if (showHint)
            card.FilterHint.Text = LocalizeFilterReason(pres.Decision);

        bool selected = IsCandidateSelected(item, ws.Id);
        card.IsSelected = selected;
        card.IsPulsing = _pulseWorkshopId == ws.Id;
        UpdateCardSurface(card);
        ApplyCandidateCardMetaShadow(card);

        if (pres.Decision.IsHardBlocked)
        {
            card.ActionButton.Visibility = Visibility.Collapsed;
            card.HardStatus.Visibility = Visibility.Visible;
            card.HardStatus.Text = pres.Decision.HardReasons.Any(r =>
                r is CandidateExclusionReasonKind.AlreadyOwned or CandidateExclusionReasonKind.AlreadySubscribed)
                ? UiText.Get("已在库中")
                : pres.Decision.PrimaryReasonText;
            card.HardStatus.Foreground = pres.Decision.HardReasons.Any(r =>
                r is CandidateExclusionReasonKind.AlreadyOwned or CandidateExclusionReasonKind.AlreadySubscribed)
                ? _dotExactBrush
                : _dotConflictBrush;
        }
        else
        {
            card.HardStatus.Visibility = Visibility.Collapsed;
            card.ActionButton.Visibility = Visibility.Visible;
            card.ActionButton.IsEnabled = !_isScanning && !_isExecuting;
            var primaryStyle = (Style)Application.Current.Resources["GlassPrimaryButtonStyle"];
            var compactStyle = (Style)Application.Current.Resources["GlassCompactButtonStyle"];
            if (selected)
            {
                card.ActionButton.Content = UiText.Get("✓ 已选");
                card.ActionButton.Style = primaryStyle;
            }
            else if (pres.Decision.CanOverrideSoft)
            {
                card.ActionButton.Content = UiText.Get("仍然选择");
                card.ActionButton.Style = compactStyle;
            }
            else
            {
                card.ActionButton.Content = UiText.Get("选择");
                card.ActionButton.Style = compactStyle;
            }
            AutomationProperties.SetName(card.ActionButton, $"{card.TitleText.Text}, {sizeParts.FullText}, {card.ActionButton.Content}");
        }
    }

    private static string FormatCandidateSizeTooltip(GroupMetricHighlights highlights, ulong workshopId, long fileSizeBytes)
    {
        if (fileSizeBytes <= 0)
            return "";
        ulong bytes = (ulong)fileSizeBytes;
        string sizeStr = MetricFormat.Size(bytes).FullText;
        if (!highlights.IsBestSize(workshopId) || highlights.SizeMode == SizeHighlightMode.None || highlights.MaxSizeBytes <= highlights.MinSizeBytes)
            return sizeStr;
        string diffStr = MetricFormat.Size(highlights.MaxSizeBytes - highlights.MinSizeBytes).FullText;
        return highlights.SizeMode == SizeHighlightMode.PreferLargerSmallGap
            ? UiText.Format($"体积接近，按偏好选较大版本（多占 {diffStr}）")
            : UiText.Format($"本组最小，节省 {diffStr}");
    }

    private async Task ResolveCardAuthorAsync(
        CandidateCardView card,
        WorkshopRemoteItem ws,
        CancellationTokenSource cts)
    {
        using var _ = cts;
        try
        {
            string? author = await _authors.ResolveAsync(ws, cts.Token);
            if (_isClosed || cts.Token.IsCancellationRequested || string.IsNullOrWhiteSpace(author)) return;
            if (!ReferenceEquals(card.Presentation?.Candidate.Item, ws)) return;
            card.AuthorText.Text = author;
            ToolTipService.SetToolTip(card.AuthorText, author);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { }
        finally
        {
            if (ReferenceEquals(card.AuthorCts, cts)) card.AuthorCts = null;
        }
    }

    private static string LocalizeFilterReason(CandidateDecision decision)
    {
        if (decision.SoftReasons.Contains(CandidateExclusionReasonKind.BelowMinVisual))
            return UiText.Get("相似度低于筛选值");
        return string.IsNullOrWhiteSpace(decision.PrimaryReasonText)
            ? UiText.Get("不符合筛选条件")
            : decision.PrimaryReasonText;
    }

    private static readonly TextReadabilityDecision CandidateMetaGlyphShadow = new(
        UseDarkInk: false,
        UseShadow: true,
        ShadowColor: new ArgbColor(255, 0, 0, 0),
        ShadowBlurRadius: 2f,
        ShadowOpacity: 0.65f,
        ShadowOffsetY: 1f,
        TightGlyphShadow: false);

    private void ApplyCandidateCardMetaShadow(CandidateCardView card)
    {
        if (_candidateMetaShadowsActive)
            card.MetaShadowHelper.Apply(CandidateMetaGlyphShadow, card.ShadowTargets, singleLayerFallback: true);
        else
            card.MetaShadowHelper.Clear();
    }

    private void UpdateCardSurface(CandidateCardView card)
    {
        // Keep BorderThickness fixed at 2 DIP to avoid any content shift on hover/select/pulse.
        if (card.IsSelected || card.IsPulsing)
        {
            card.Frame.Background = _selectedTintBrush;
            card.Frame.BorderBrush = _tabAccentLineBrush;
        }
        else if (card.IsHovered)
        {
            card.Frame.Background = _cardHoverBrush;
            card.Frame.BorderBrush = _borderHairlineBrush;
        }
        else
        {
            card.Frame.Background = _cardBrush;
            card.Frame.BorderBrush = _borderHairlineBrush;
        }
    }

    private void ApplyCardPulseVisual(CandidateCardView card, bool pulsing)
    {
        card.IsPulsing = pulsing;
        UpdateCardSurface(card);
    }

    private void HandleCardActionClick(BilibiliHarvestItem item, CandidatePresentation pres)
    {
        if (_isClosed || _isScanning || _isExecuting || pres.Decision.IsHardBlocked) return;
        ulong wsId = pres.WorkshopId;
        bool alreadySelected = IsCandidateSelected(item, wsId);

        WorkbenchMutationResult res = alreadySelected
            ? _coordinator.DeselectCandidate(item.Key, wsId)
            : _coordinator.SelectCandidate(
                item.Key,
                wsId,
                pres.Decision.CanOverrideSoft ? WorkbenchSelectionMode.SoftOverride : WorkbenchSelectionMode.Normal);

        if (!res.Succeeded) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        AfterItemMutated(item);
    }
}
