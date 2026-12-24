using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using Windows.UI;
using static WallArchivist.Services.BilibiliCompareViewModel;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    private sealed class CandidateCell
    {
        public int PoolIndex = -1;
        public int DisplayRank = -1;
        public CandidatePresentation? Presentation;
        public bool IsHovered;
        public bool IsSelected;

        public required Border Frame;
        public required Border CoverBorder;
        public required ImageSlot Cover;
        public required Grid BodyGrid;
        public required Grid MetricGrid;
        public required Grid ExcludedSeparator;

        public required TextBlock CoverLabel;
        public required TextBlock CoverValue;
        public required TextBlock CoverUnit;
        public required Grid CoverBarTrack;
        public required Border CoverBarFill;

        public required TextBlock SubsLabel;
        public required TextBlock SubsValue;
        public required StackPanel VotesRow;
        public required TextBlock VotesLabel;
        public required TextBlock VotesValue;
        public required TextBlock VotesUnit;
        public required TextBlock SizeLabel;
        public required TextBlock SizeValue;
        public required TextBlock SizeUnit;

        public required HyperlinkButton Title;
        public required TextBlock TitleText;
        public required TextBlock MetaLine;
        public required Button Select;
        public required TextBlock Status;
        public CancellationTokenSource? Lookup;
        public Action? PendingDelayedFetch;

        public void CancelLookup()
        {
            var cts = Lookup;
            Lookup = null;
            if (cts is null) return;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        public void Clear()
        {
            Cover.CancelAndClear();
            CancelLookup();
            PendingDelayedFetch = null;
            ToolTipService.SetToolTip(MetaLine, null);
            ToolTipService.SetToolTip(CoverBarTrack, null);
            ToolTipService.SetToolTip(SubsValue, null);
            ToolTipService.SetToolTip(VotesRow, null);
            ToolTipService.SetToolTip(SizeValue, null);
            PoolIndex = -1;
            DisplayRank = -1;
            Presentation = null;
            IsHovered = false;
            IsSelected = false;
        }
    }

    private static void SetTabular(TextBlock tb) =>
        Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);

    private CandidateCell NewCell(RowController ctrl, int slotIndex, bool showExcludedSeparator)
    {
        var (link, title) = CreateSingleLineTitleLink(13.5, FontWeights.SemiBold);
        var select = ActionButton("");
        select.MinHeight = 30;
        select.Height = 30;

        var coverSlot = CreateCoverPairSlot("", double.NaN, double.NaN, () => _ = InspectRowAsync(ctrl, slotIndex)).Slot;
        coverSlot.Frame.HorizontalAlignment = HorizontalAlignment.Stretch;
        coverSlot.Frame.VerticalAlignment = VerticalAlignment.Stretch;
        coverSlot.Frame.Background = _transparentBrush;
        coverSlot.Frame.CornerRadius = new CornerRadius(6);
        coverSlot.Image.Stretch = Stretch.Uniform;
        if (coverSlot.Badge?.Parent is Border badgeBorder)
            badgeBorder.Visibility = Visibility.Collapsed;

        var coverBorder = new Border
        {
            Width = 184,
            Height = 184,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(2),
            BorderBrush = _transparentBrush,
            Background = _transparentBrush,
            Child = coverSlot.Frame
        };

        var coverLabel = Caption(UiText.Get("封面"), 11.5);
        var coverValue = CreateSpecText(14, FontWeights.SemiBold);
        var coverUnit = Caption("", 11.5);
        SetTabular(coverValue);
        var coverBarFill = new Border
        {
            CornerRadius = new CornerRadius(1.5),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            RenderTransform = new ScaleTransform { ScaleX = 0 }
        };
        var coverBarTrack = new Grid
        {
            Height = 3,
            CornerRadius = new CornerRadius(1.5),
            Background = _borderHairlineBrush,
            Margin = new Thickness(0, 2, 0, 0)
        };
        coverBarTrack.Children.Add(coverBarFill);

        var subsLabel = Caption(UiText.Get("订阅"), 11.5);
        var subsValue = CreateSpecText(14, FontWeights.SemiBold);
        SetTabular(subsValue);

        var votesLabel = Caption(UiText.Get("好评"), 11.5);
        var votesValue = CreateSpecText(14, FontWeights.SemiBold);
        var votesUnit = Caption("", 11.5);
        SetTabular(votesValue);
        var votesRow = new StackPanel { Spacing = 0 };
        var votesValLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0 };
        votesValLine.Children.Add(votesValue);
        votesValLine.Children.Add(votesUnit);
        votesRow.Children.Add(votesLabel);
        votesRow.Children.Add(votesValLine);

        var sizeLabel = Caption(UiText.Get("体积"), 11.5);
        var sizeValue = CreateSpecText(14, FontWeights.SemiBold);
        var sizeUnit = Caption("", 11.5);
        SetTabular(sizeValue);

        var coverValLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0 };
        coverValLine.Children.Add(coverValue);
        coverValLine.Children.Add(coverUnit);

        var sizeValLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0 };
        sizeValLine.Children.Add(sizeValue);
        sizeValLine.Children.Add(sizeUnit);

        var metricStack = new StackPanel
        {
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var coverGroup = new StackPanel { Spacing = 0 };
        coverGroup.Children.Add(coverLabel);
        coverGroup.Children.Add(coverValLine);
        coverGroup.Children.Add(coverBarTrack);
        metricStack.Children.Add(coverGroup);

        var subsGroup = new StackPanel { Spacing = 0 };
        subsGroup.Children.Add(subsLabel);
        subsGroup.Children.Add(subsValue);
        metricStack.Children.Add(subsGroup);

        metricStack.Children.Add(votesRow);

        var sizeGroup = new StackPanel { Spacing = 0 };
        sizeGroup.Children.Add(sizeLabel);
        sizeGroup.Children.Add(sizeValLine);
        metricStack.Children.Add(sizeGroup);

        var metricGrid = new Grid { Width = BilibiliComparisonLayout.MetricColumnWidth };
        metricGrid.Children.Add(metricStack);

        var bodyGrid = Columns(BilibiliComparisonLayout.CoverMetricGap, 184, BilibiliComparisonLayout.MetricColumnWidth);
        Place(bodyGrid, coverBorder, 0);
        Place(bodyGrid, metricGrid, 1);

        var metaLine = Caption("", 12);
        var status = CreateSpecText(12, FontWeights.SemiBold);
        status.HorizontalAlignment = HorizontalAlignment.Center;

        var actionHost = new Grid { MinHeight = 30 };
        actionHost.Children.Add(status);
        actionHost.Children.Add(select);

        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(bodyGrid);
        title.Height = 20;
        stack.Children.Add(title);
        stack.Children.Add(metaLine);
        stack.Children.Add(actionHost);

        var frame = new Border
        {
            IsTabStop = true,
            UseSystemFocusVisuals = true,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(2, 4, 2, 4),
            Background = _transparentBrush,
            BorderThickness = new Thickness(0),
            Child = stack
        };

        var sepLine = new Border
        {
            Width = 1,
            Background = _borderHairlineBrush,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,
            Margin = new Thickness(0, 2, 0, 4)
        };
        var sepTag = new Border
        {
            Background = _cardBrush,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(4, 0, 4, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(6, -18, 0, 0),
            Child = new TextBlock
            {
                Text = UiText.Get("未达标"),
                FontSize = 11.5,
                Foreground = _dotPendingBrush,
                TextWrapping = TextWrapping.NoWrap
            }
        };
        var sepHost = new Grid
        {
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,
            Margin = new Thickness(-8, 0, 0, 0),
            IsHitTestVisible = false
        };
        Canvas.SetZIndex(sepHost, 2);
        sepHost.Children.Add(sepLine);
        sepHost.Children.Add(sepTag);
        if (!showExcludedSeparator)
            sepHost.Visibility = Visibility.Collapsed;

        var cell = new CandidateCell
        {
            Frame = frame,
            CoverBorder = coverBorder,
            Cover = coverSlot,
            BodyGrid = bodyGrid,
            MetricGrid = metricGrid,
            ExcludedSeparator = sepHost,
            CoverLabel = coverLabel,
            CoverValue = coverValue,
            CoverUnit = coverUnit,
            CoverBarTrack = coverBarTrack,
            CoverBarFill = coverBarFill,
            SubsLabel = subsLabel,
            SubsValue = subsValue,
            VotesRow = votesRow,
            VotesLabel = votesLabel,
            VotesValue = votesValue,
            VotesUnit = votesUnit,
            SizeLabel = sizeLabel,
            SizeValue = sizeValue,
            SizeUnit = sizeUnit,
            Title = link,
            TitleText = title,
            MetaLine = metaLine,
            Select = select,
            Status = status
        };

        frame.PointerEntered += (_, _) =>
        {
            cell.IsHovered = true;
            UpdateCellSurfaceBrush(cell);
        };
        frame.PointerExited += (_, _) =>
        {
            cell.IsHovered = false;
            UpdateCellSurfaceBrush(cell);
        };
        select.Click += (_, _) =>
        {
            if (ctrl.BoundItem is { } item && cell.Presentation is { } pres)
                HandleCandidateAction(ctrl, item, pres);
        };
        frame.GotFocus += (_, _) =>
        {
            if (ctrl.BoundItem is { } item && cell.PoolIndex >= 0)
                RememberActiveCandidate(item, cell.PoolIndex);
        };

        ctrl.Cells.Add(cell);
        return cell;
    }

    private void UpdateCellSurfaceBrush(CandidateCell cell)
    {
        if (cell.IsSelected)
        {
            cell.Frame.Background = _selectedTintBrush;
            cell.CoverBorder.BorderBrush = _tabAccentLineBrush;
        }
        else if (cell.IsHovered)
        {
            cell.Frame.Background = _cardHoverBrush;
            cell.CoverBorder.BorderBrush = _transparentBrush;
        }
        else
        {
            cell.Frame.Background = _transparentBrush;
            cell.CoverBorder.BorderBrush = _transparentBrush;
        }
    }

    private void ApplyCellMetrics(
        CandidateCell cell,
        BilibiliHarvestItem item,
        CandidatePresentation pres,
        GroupMetricHighlights highlights,
        int minVisualPercent)
    {
        var ranked = pres.Candidate;
        var ws = ranked.Item;
        var origin = item.GetCandidateMatchOrigin(ranked);

        // 1. Cover metric (strictly 3 DIP bar: green eligible / amber below threshold / hidden direct ID or unverified)
        var coverDisplay = BilibiliCandidateDecision.FormatCoverMetric(ranked, minVisualPercent, origin);
        cell.CoverLabel.Text = coverDisplay.Label;
        cell.CoverLabel.Foreground = coverDisplay.BarState == CoverBarState.BelowThreshold
            ? _dotPendingBrush
            : _textSecondaryBrush;
        cell.CoverValue.Text = coverDisplay.ValueNumber;
        cell.CoverUnit.Text = coverDisplay.ValueUnit;
        cell.CoverUnit.Foreground = _textSecondaryBrush;

        bool bestVis = coverDisplay.BarState == CoverBarState.Eligible && highlights.IsBestVisual(ws.Id);
        cell.CoverValue.Foreground = coverDisplay.BarState switch
        {
            CoverBarState.BelowThreshold => _dotPendingBrush,
            CoverBarState.Unverified or CoverBarState.DirectId => _textSecondaryBrush,
            _ when bestVis => _tabAccentLineBrush,
            _ => _textPrimaryBrush
        };
        cell.CoverValue.FontWeight = coverDisplay.BarState is CoverBarState.Unverified or CoverBarState.DirectId
            ? FontWeights.Normal
            : FontWeights.SemiBold;

        cell.CoverBarTrack.Visibility = coverDisplay.ShowProgressBar ? Visibility.Visible : Visibility.Collapsed;
        if (coverDisplay.ShowProgressBar)
        {
            cell.CoverBarFill.Background = coverDisplay.BarState == CoverBarState.Eligible
                ? _dotExactBrush
                : _dotPendingBrush;
            ((ScaleTransform)cell.CoverBarFill.RenderTransform).ScaleX = Math.Clamp(coverDisplay.FillFraction, 0.0, 1.0);
        }
        ToolTipService.SetToolTip(cell.CoverBarTrack, coverDisplay.Tooltip);
        ToolTipService.SetToolTip(cell.CoverValue, bestVis
            ? coverDisplay.Tooltip + "\n" + UiText.Get("本组封面相似度最高")
            : coverDisplay.Tooltip);

        // 2. Subscriptions (no arrow symbols; accent SemiBold if best!)
        string subsText = FormatCompactCount(ws.Subscriptions, ws.HasSubscriptionCount);
        bool bestSubs = subsText != "—" && highlights.IsBestSubscriptions(ws.Id);
        cell.SubsValue.Text = subsText;
        cell.SubsValue.Foreground = bestSubs ? _tabAccentLineBrush : (subsText == "—" ? _textSecondaryBrush : _textPrimaryBrush);
        cell.SubsValue.FontWeight = bestSubs ? FontWeights.SemiBold : FontWeights.Normal;
        string subsTip = subsText == "—" ? UiText.Get("订阅数未知") : UiText.Format($"订阅数 {ws.Subscriptions:N0}");
        if (bestSubs) subsTip += "\n" + UiText.Get("本组订阅数最高");
        ToolTipService.SetToolTip(cell.SubsValue, subsTip);

        // 3. Approval votes (entire row hidden when whole group has no reliable votes!)
        var voteDisplay = GroupMetricHighlights.FormatMetricVote(
            ws.VotesUp, ws.VotesDown, ws.HasVoteCounts, highlights.HasAnyVotes);
        cell.VotesRow.Visibility = voteDisplay.ShowRow ? Visibility.Visible : Visibility.Collapsed;
        if (voteDisplay.ShowRow)
        {
            bool bestVotes = voteDisplay.IsRated && highlights.IsBestApproval(ws.Id);
            cell.VotesValue.Text = voteDisplay.Number;
            cell.VotesUnit.Text = voteDisplay.Unit;
            cell.VotesUnit.Foreground = _textSecondaryBrush;
            cell.VotesValue.Foreground = bestVotes ? _tabAccentLineBrush : (voteDisplay.IsRated ? _textPrimaryBrush : _textSecondaryBrush);
            cell.VotesValue.FontWeight = bestVotes ? FontWeights.SemiBold : FontWeights.Normal;
            string voteTip = bestVotes ? voteDisplay.Tooltip + "\n" + UiText.Get("本组好评率最高") : voteDisplay.Tooltip;
            ToolTipService.SetToolTip(cell.VotesRow, voteTip);
        }

        // 4. Cross-format unified file size (split tabular number + 11.5 secondary unit; NO quality claims!)
        var (sizeNum, sizeUnit) = GroupMetricHighlights.FormatSizeSplit(ws.FileSizeBytes);
        bool bestSize = sizeNum != "—" && highlights.IsBestSize(ws.Id);
        cell.SizeValue.Text = sizeNum;
        cell.SizeUnit.Text = sizeUnit;
        cell.SizeUnit.Foreground = _textSecondaryBrush;
        cell.SizeValue.Foreground = bestSize ? _tabAccentLineBrush : (sizeNum == "—" ? _textSecondaryBrush : _textPrimaryBrush);
        cell.SizeValue.FontWeight = bestSize ? FontWeights.SemiBold : FontWeights.Normal;
        ToolTipService.SetToolTip(cell.SizeValue, highlights.GetSizeTooltip(ws.Id, (ulong)Math.Max(0, ws.FileSizeBytes)));
    }

    private void ApplyCellActionState(CandidateCell cell, BilibiliHarvestItem item, CandidatePresentation pres)
    {
        var ws = pres.Candidate.Item;
        var decision = pres.Decision;
        bool selected = IsCandidateSelected(item, ws.Id);
        cell.IsSelected = selected;
        UpdateCellSurfaceBrush(cell);

        var button = cell.Select;
        var status = cell.Status;
        bool busy = _isScanning || _isExecuting;

        if (decision.IsHardBlocked)
        {
            button.Visibility = Visibility.Collapsed;
            status.Visibility = Visibility.Visible;
            status.Text = decision.PrimaryReasonText;
            bool isOwnedOrSub = decision.HardReasons.Any(r =>
                r is CandidateExclusionReasonKind.AlreadyOwned or CandidateExclusionReasonKind.AlreadySubscribed);
            status.Foreground = isOwnedOrSub ? _dotExactBrush : _dotConflictBrush;
            ToolTipService.SetToolTip(status, decision.PrimaryReasonText);
            return;
        }

        status.Visibility = Visibility.Collapsed;
        button.Visibility = Visibility.Visible;
        button.IsEnabled = !busy;

        var accentStyle = (Style)Application.Current.Resources["AccentButtonStyle"];
        var defaultStyle = (Style)Application.Current.Resources["DefaultButtonStyle"];

        if (selected)
        {
            button.Content = UiText.Get("✓ 已选");
            button.Style = accentStyle;
            ToolTipService.SetToolTip(button, null);
        }
        else if (decision.CanOverrideSoft)
        {
            button.Content = UiText.Get("仍选此项");
            button.Style = defaultStyle;
            ToolTipService.SetToolTip(button, decision.PrimaryReasonText);
        }
        else
        {
            button.Content = UiText.Get("选择");
            button.Style = defaultStyle;
            ToolTipService.SetToolTip(button, null);
        }

        AutomationProperties.SetName(button, $"{pres.DisplayRank + 1}. {ws.Title}, {Specs(ws)}, {cell.SizeValue.Text}{cell.SizeUnit.Text}, {button.Content}");
    }

    private void HandleCandidateAction(RowController ctrl, BilibiliHarvestItem item, CandidatePresentation pres)
    {
        if (_isClosed || _isScanning || _isExecuting) return;
        var ws = pres.Candidate.Item;
        if (pres.Decision.IsHardBlocked) return;

        bool alreadySelected = IsCandidateSelected(item, ws.Id);
        if (alreadySelected)
        {
            PushSingleUndo(BilibiliHarvestCoordinator.CaptureSingleItemSnapshot(item));
            if (!_coordinator.TryToggleCandidate(item, ws.Id)) return;
        }
        else if (pres.Decision.CanOverrideSoft)
        {
            // Opus #437 #5: Direct soft override with NO modal popup, immediately undoable via inline link or Ctrl+Z!
            if (!_coordinator.TrySelectCandidateWithSoftOverride(item, ws.Id, pres.Decision.SoftReasons, out var undoItem))
                return;
            if (undoItem is not null)
                PushSingleUndo(undoItem);
        }
        else
        {
            PushSingleUndo(BilibiliHarvestCoordinator.CaptureSingleItemSnapshot(item));
            if (!_coordinator.TryToggleCandidate(item, ws.Id)) return;
        }

        RememberActiveCandidate(item, pres.PoolIndex);
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        UpdateSelection(ctrl, item);
        UpdateFooterSummary();
        PersistCheckpointNowIfIdle();
    }

    private static string FormatCompactMeta(WorkshopRemoteItem ws, string author)
    {
        string type = LocalizeWallpaperType(BilibiliCandidateRanker.NormalizeWallpaperType(ws.WallpaperType, ws.Tags));
        string res = NormalizeResolution(ws.Resolution);
        string rating = FormatContentRating(ws.Rating);
        var parts = new List<string>(4);
        if (type != "—") parts.Add(type);
        if (res != "—") parts.Add(res);
        parts.Add(rating);
        if (!string.IsNullOrWhiteSpace(author) && author != "—")
            parts.Add(author.Trim());
        return string.Join(" · ", parts);
    }
}
