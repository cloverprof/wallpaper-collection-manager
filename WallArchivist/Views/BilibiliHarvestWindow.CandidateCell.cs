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
            Cover.ClearAll();
            BoundItem = null;
            Presentation = null;
            DisplayIndex = -1;
            IsSelected = false;
            IsHovered = false;
            IsPulsing = false;
        }
    }

    private CandidateCardView CreateCandidateCardView()
    {
        var cover = CreateImageSlot(cornerRadius: 8);
        cover.Image.Stretch = Stretch.Uniform;

        var coverHost = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = _transparentBrush,
            Child = cover.Frame
        };

        var titleText = new TextBlock
        {
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimaryBrush,
            TextWrapping = TextWrapping.NoWrap,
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
            FontSize = 13,
            Foreground = _textSecondaryBrush,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var coverMetric = new TextBlock { FontSize = 12.5, TextWrapping = TextWrapping.NoWrap };
        var subsMetric = new TextBlock { FontSize = 12.5, TextWrapping = TextWrapping.NoWrap, HorizontalAlignment = HorizontalAlignment.Center };
        var sizeMetric = new TextBlock { FontSize = 12.5, TextWrapping = TextWrapping.NoWrap, HorizontalAlignment = HorizontalAlignment.Right };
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
            Height = 34,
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
        var actionHost = new Grid { MinHeight = 34 };
        actionHost.Children.Add(hardStatus);
        actionHost.Children.Add(actionBtn);

        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(coverHost);
        stack.Children.Add(titleLink);
        stack.Children.Add(metaText);
        stack.Children.Add(metricRow);
        stack.Children.Add(filterHint);
        stack.Children.Add(actionHost);

        var frame = new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(8),
            BorderThickness = new Thickness(1.5),
            Background = _cardBrush,
            BorderBrush = _borderHairlineBrush,
            IsTabStop = true,
            UseSystemFocusVisuals = true,
            Child = stack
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
            HardStatus = hardStatus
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
        double cardWidthDip,
        DecodeTarget decodeTarget,
        int displayIndex)
    {
        var ranked = pres.Candidate;
        var ws = ranked.Item;
        card.BoundItem = item;
        card.Presentation = pres;
        card.DisplayIndex = displayIndex;

        double previewWidth = Math.Max(140, cardWidthDip - 16);
        double previewHeight = Math.Min(Math.Round(previewWidth * 0.5625), compact ? 136 : 204);
        card.CoverHost.Height = previewHeight;
        card.Cover.Skeleton.Background = _skeletonBrush;

        string url = WorkshopSubscriptions.BuildCardPreviewUrl(ws.PreviewUrl, 512);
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
            ? UiText.Get("工坊 ID")
            : coverMetric.BarState is CoverBarState.Unverified
                ? UiText.Get("还没比较封面")
                : $"{UiText.Get("封面")} {coverMetric.ValueNumber}{coverMetric.ValueUnit}";

        if (compact)
        {
            card.MetaText.Visibility = Visibility.Visible;
            card.MetaText.Text = $"{typeText} · {sizeStr}   {coverShort}";
            card.MetaText.Foreground = _textSecondaryBrush;
            card.MetricRow.Visibility = Visibility.Collapsed;
            var vote = FormatVoteSummary(ws.VotesUp, ws.VotesDown, ws.HasVoteCounts);
            string tip = string.Join(" · ", new[] { author, resText, subsStr, vote.IsRated ? vote.FullText : "" }.Where(s => s.Length > 0 && s != "—"));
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

            bool bestVis = coverMetric.BarState == CoverBarState.Eligible && highlights.IsBestVisual(ws.Id);
            card.CoverMetric.Text = coverShort;
            card.CoverMetric.Foreground = coverMetric.BarState == CoverBarState.BelowThreshold
                ? _dotPendingBrush
                : (bestVis ? _tabAccentLineBrush : _textPrimaryBrush);
            ToolTipService.SetToolTip(card.CoverMetric, coverMetric.Tooltip);

            bool bestSubs = subsStr != "—" && highlights.IsBestSubscriptions(ws.Id);
            card.SubsMetric.Text = subsStr == "—" ? "—" : $"{subsStr} {UiText.Get("订阅")}";
            card.SubsMetric.Foreground = bestSubs ? _tabAccentLineBrush : _textSecondaryBrush;

            bool bestSize = sizeStr != "—" && highlights.IsBestSize(ws.Id);
            card.SizeMetric.Text = sizeStr;
            card.SizeMetric.Foreground = bestSize ? _tabAccentLineBrush : _textSecondaryBrush;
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
            card.ActionButton.Height = compact ? 30 : 34;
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

    private void UpdateCardSurface(CandidateCardView card)
    {
        if (card.IsSelected || card.IsPulsing)
        {
            card.Frame.Background = _selectedTintBrush;
            card.Frame.BorderBrush = _tabAccentLineBrush;
            card.Frame.BorderThickness = new Thickness(card.IsPulsing ? 2.5 : 1.5);
        }
        else if (card.IsHovered)
        {
            card.Frame.Background = _cardHoverBrush;
            card.Frame.BorderBrush = _borderHairlineBrush;
            card.Frame.BorderThickness = new Thickness(1);
        }
        else
        {
            card.Frame.Background = _cardBrush;
            card.Frame.BorderBrush = _borderHairlineBrush;
            card.Frame.BorderThickness = new Thickness(1);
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
