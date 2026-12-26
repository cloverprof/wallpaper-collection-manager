using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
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
        public required TextBlock MetaText;
        public required Grid MetricRow;
        public required TextBlock CoverMetric;
        public required TextBlock SubsMetric;
        public required TextBlock SizeMetric;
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
            FontSize = 15,
            LineHeight = 20,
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

        var metaText = new TextBlock
        {
            FontSize = 12.5,
            Foreground = _textSecondaryBrush,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var coverMetric = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.NoWrap };
        var subsMetric = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.NoWrap, HorizontalAlignment = HorizontalAlignment.Center };
        var sizeMetric = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.NoWrap, HorizontalAlignment = HorizontalAlignment.Right };
        Typography.SetNumeralAlignment(coverMetric, FontNumeralAlignment.Tabular);
        Typography.SetNumeralAlignment(subsMetric, FontNumeralAlignment.Tabular);
        Typography.SetNumeralAlignment(sizeMetric, FontNumeralAlignment.Tabular);

        var metricRow = new Grid { ColumnSpacing = 6 };
        metricRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metricRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metricRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(coverMetric, 0);
        Grid.SetColumn(subsMetric, 1);
        Grid.SetColumn(sizeMetric, 2);
        metricRow.Children.Add(coverMetric);
        metricRow.Children.Add(subsMetric);
        metricRow.Children.Add(sizeMetric);

        var filterHint = new TextBlock
        {
            FontSize = 11.5,
            Foreground = _dotPendingBrush,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Visibility = Visibility.Collapsed
        };

        var actionBtn = new Button
        {
            Height = 36,
            CornerRadius = new CornerRadius(6),
            FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var hardStatus = new TextBlock
        {
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        var actionHost = new Grid { MinHeight = 36 };
        actionHost.Children.Add(hardStatus);
        actionHost.Children.Add(actionBtn);

        var metaContent = new StackPanel
        {
            Spacing = 4,
            Children = { titleLink, metaText, metricRow, filterHint }
        };
        var metaGrid = new Grid { Children = { metaContent } };
        var metaShadowHost = TextShadowHelper.EnsureBehindHost(metaGrid, "CandidateMetaShadowHost", insertIndex: 0);
        var metaShadowHelper = new TextShadowHelper(metaShadowHost);
        TextBlock[] shadowTargets = [titleText, coverMetric, subsMetric, sizeMetric];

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
            MetaText = metaText,
            MetricRow = metricRow,
            CoverMetric = coverMetric,
            SubsMetric = subsMetric,
            SizeMetric = sizeMetric,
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
        card.TitleText.FontSize = compact ? 13 : 15;
        card.TitleText.LineHeight = compact ? 18 : 20;
        card.TitleText.Foreground = _textPrimaryBrush;
        BindExternalOpenButton(card.TitleLink, $"https://steamcommunity.com/sharedfiles/filedetails/?id={ws.Id}");

        string typeText = LocalizeWallpaperType(BilibiliCandidateRanker.NormalizeWallpaperType(ws.WallpaperType, ws.Tags));
        string resText = NormalizeResolution(ws.Resolution);
        string author = ws.CreatorName ?? _options.Gateway.GetCachedAuthorName(ws.OwnerSteamId) ?? "";
        string sizeStr = ws.FileSizeBytes > 0 ? FormatFileSize(ws.FileSizeBytes) : "—";
        string subsStr = FormatCompactCount(ws.Subscriptions, ws.HasSubscriptionCount);
        var origin = item.GetCandidateMatchOrigin(ranked);
        var coverMetric = BilibiliCandidateDecision.FormatCoverMetric(ranked, minVisualPercent, origin);
        string coverShort = coverMetric.BarState is CoverBarState.DirectId
            ? UiText.Get("工坊直链")
            : coverMetric.BarState is CoverBarState.Unverified
                ? UiText.Get("还没比较封面")
                : $"{UiText.Get("封面")} {coverMetric.ValueNumber}{coverMetric.ValueUnit}";

        card.MetaText.FontSize = compact ? 12 : 12.5;
        card.CoverMetric.FontSize = compact ? 12 : 13;
        card.SubsMetric.FontSize = compact ? 12 : 13;
        card.SizeMetric.FontSize = compact ? 12 : 13;

        if (compact)
        {
            card.MetaText.Visibility = Visibility.Visible;
            card.MetaText.Text = $"{typeText} · {sizeStr}   {coverShort}";
            card.MetaText.Foreground = _textSecondaryBrush;
            card.MetricRow.Visibility = Visibility.Collapsed;
            var vote = FormatVoteSummary(ws.VotesUp, ws.VotesDown, ws.HasVoteCounts);
            string unverifiedTip = coverMetric.BarState == CoverBarState.Unverified
                ? UiText.Get("扫描时预览图下载超时或解码失败，未能完成封面比对")
                : "";
            string tip = string.Join(" · ", new[] { unverifiedTip, author, resText, subsStr, vote.IsRated ? vote.FullText : "" }.Where(s => s.Length > 0 && s != "—"));
            ToolTipService.SetToolTip(card.Frame, string.IsNullOrWhiteSpace(tip) ? null : tip);
        }
        else
        {
            var metaParts = new List<string>(3);
            if (typeText != "—") metaParts.Add(typeText);
            if (resText != "—") metaParts.Add(resText);
            if (!string.IsNullOrWhiteSpace(author)) metaParts.Add(author);
            card.MetaText.Visibility = Visibility.Visible;
            card.MetaText.Text = string.Join(" · ", metaParts);
            card.MetaText.Foreground = _textSecondaryBrush;
            card.MetricRow.Visibility = Visibility.Visible;

            bool isTrustedDirect = coverMetric.BarState == CoverBarState.DirectId;
            bool bestVis = isTrustedDirect || (coverMetric.BarState == CoverBarState.Eligible && highlights.IsBestVisual(ws.Id));
            card.CoverMetric.Text = coverShort;
            card.CoverMetric.FontWeight = bestVis ? FontWeights.SemiBold : FontWeights.Normal;
            card.CoverMetric.Foreground = coverMetric.BarState == CoverBarState.BelowThreshold
                ? _dotPendingBrush
                : (bestVis ? _metricSimBrush : _textPrimaryBrush);
            ToolTipService.SetToolTip(
                card.CoverMetric,
                coverMetric.BarState == CoverBarState.Unverified
                    ? UiText.Get("扫描时预览图下载超时或解码失败，未能完成封面比对")
                    : coverMetric.Tooltip);

            bool bestSubs = subsStr != "—" && highlights.IsBestSubscriptions(ws.Id);
            card.SubsMetric.Text = subsStr == "—" ? "—" : $"{subsStr} {UiText.Get("订阅")}";
            card.SubsMetric.FontWeight = bestSubs ? FontWeights.SemiBold : FontWeights.Normal;
            card.SubsMetric.Foreground = bestSubs ? _metricSubsBrush : _textSecondaryBrush;
            ToolTipService.SetToolTip(card.SubsMetric, bestSubs ? UiText.Get("本组订阅最多") : null);

            bool bestSize = sizeStr != "—" && highlights.IsBestSize(ws.Id);
            card.SizeMetric.Text = sizeStr;
            card.SizeMetric.FontWeight = bestSize ? FontWeights.SemiBold : FontWeights.Normal;
            card.SizeMetric.Foreground = bestSize ? _metricSizeBrush : _textSecondaryBrush;
            ToolTipService.SetToolTip(card.SizeMetric, highlights.GetSizeTooltip(ws.Id, ws.FileSizeBytes > 0 ? (ulong)ws.FileSizeBytes : 0));
            ToolTipService.SetToolTip(card.Frame, null);

            if (ws.OwnerSteamId != 0 && string.IsNullOrWhiteSpace(ws.CreatorName))
            {
                card.CancelAuthor();
                var cts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
                card.AuthorCts = cts;
                _ = ResolveCardAuthorAsync(card, ws, typeText, resText, cts);
            }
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
            card.ActionButton.Height = compact ? 32 : 36;
            var accentStyle = (Style)Application.Current.Resources["AccentButtonStyle"];
            var defaultStyle = (Style)Application.Current.Resources["DefaultButtonStyle"];
            if (selected)
            {
                card.ActionButton.Content = UiText.Get("✓ 已选");
                card.ActionButton.Style = accentStyle;
            }
            else if (pres.Decision.CanOverrideSoft)
            {
                card.ActionButton.Content = UiText.Get("仍然选择");
                card.ActionButton.Style = defaultStyle;
            }
            else
            {
                card.ActionButton.Content = UiText.Get("选择");
                card.ActionButton.Style = defaultStyle;
            }
            AutomationProperties.SetName(card.ActionButton, $"{card.TitleText.Text}, {sizeStr}, {card.ActionButton.Content}");
        }
    }

    private async Task ResolveCardAuthorAsync(
        CandidateCardView card,
        WorkshopRemoteItem ws,
        string typeText,
        string resText,
        CancellationTokenSource cts)
    {
        using var _ = cts;
        try
        {
            string? author = await _authors.ResolveAsync(ws, cts.Token);
            if (_isClosed || cts.Token.IsCancellationRequested || string.IsNullOrWhiteSpace(author)) return;
            if (!ReferenceEquals(card.Presentation?.Candidate.Item, ws)) return;
            var parts = new List<string>(3);
            if (typeText != "—") parts.Add(typeText);
            if (resText != "—") parts.Add(resText);
            parts.Add(author);
            card.MetaText.Text = string.Join(" · ", parts);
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
