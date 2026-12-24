using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using static WallArchivist.Services.BilibiliCompareViewModel;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    private readonly WorkshopAuthorResolver _authors;
    private readonly BilibiliVoteHydrationBudget _voteBudget = new();
    private DispatcherQueueTimer? _excludedPreviewTimer;
    private DispatcherQueueTimer? _voteScrollTimer;
    private CancellationTokenSource? _voteHydrationCts;

    private static Grid Columns(double spacing, params double[] widths)
    {
        var grid = new Grid { ColumnSpacing = spacing };
        foreach (double width in widths)
            grid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = width < 0 ? GridLength.Auto : width == 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(width)
            });
        return grid;
    }

    private static void Place(Grid grid, FrameworkElement child, int column, int row = 0)
    {
        Grid.SetColumn(child, column);
        Grid.SetRow(child, row);
        grid.Children.Add(child);
    }

    private TextBlock Caption(string text = "", double size = 12)
    {
        var block = CreateSpecText(size, FontWeights.Normal);
        block.Foreground = _textSecondaryBrush;
        block.Text = text;
        return block;
    }

    private static Button ActionButton(string label) => new()
    {
        Content = label,
        FontSize = 12.5,
        MinHeight = 28,
        Padding = new Thickness(9, 2, 9, 2),
        HorizontalAlignment = HorizontalAlignment.Stretch,
        CornerRadius = new CornerRadius(6)
    };

    private RowController ComparisonShell(string template, Grid content)
    {
        var ctrl = new RowController
        {
            TemplateId = template,
            RootBorder = CreateCardBorder(0, new Thickness(12, 8, 12, 8)),
            ExpansionHost = new StackPanel { Visibility = Visibility.Collapsed }
        };
        var body = new StackPanel { Spacing = 6 };
        body.Children.Add(content);
        body.Children.Add(ctrl.ExpansionHost);
        ctrl.RootBorder.Child = body;
        ctrl.RootBorder.EffectiveViewportChanged += (_, e) =>
        {
            var viewport = e.EffectiveViewport;
            bool visible = viewport.Height > 0 && viewport.Y < ctrl.RootBorder.ActualHeight && viewport.Bottom > 0;
            if (visible == ctrl.InViewport) return;
            ctrl.InViewport = visible;
            if (visible)
            {
                UpdateAuthorRequests(ctrl);
                ScheduleViewportVoteHydration();
            }
            else
            {
                foreach (var cell in ctrl.Cells)
                {
                    cell.CancelLookup();
                    cell.Cover.CancelAndClear();
                }
            }
        };
        AttachRowKeyboardShortcuts(ctrl);
        return ctrl;
    }

    private HyperlinkButton SourceLink(RowController ctrl, bool prominent)
    {
        (ctrl.BiliTitleBtn, ctrl.BiliTitleText) = CreateSingleLineTitleLink(prominent ? 14.5 : 13,
            prominent ? FontWeights.SemiBold : FontWeights.Normal);
        if (!prominent) ctrl.BiliTitleText.Foreground = _textSecondaryBrush;
        return ctrl.BiliTitleBtn;
    }

    private Border SourceCover(RowController ctrl)
    {
        ctrl.BiliCover = CreateCoverPairSlot("", 336, 189, () => _ = InspectRowAsync(ctrl)).Slot;
        ctrl.BiliCover.Frame.CornerRadius = new CornerRadius(8);
        ctrl.BiliCover.Frame.Background = _transparentBrush;
        ctrl.BiliCover.Image.Stretch = Stretch.Uniform;
        if (ctrl.BiliCover.Badge?.Parent is Border badgeBorder)
            badgeBorder.Visibility = Visibility.Collapsed;
        return ctrl.BiliCover.Frame;
    }

    private Button MoreActions(RowController ctrl)
    {
        var flyout = UiFlyouts.CreateMenu();
        flyout.Opening += (_, _) => PopulateCardMoreMenu(ctrl, flyout);
        flyout.Closed += (_, _) => flyout.Items.Clear();
        var button = new Button
        {
            Content = new FontIcon { Glyph = "\uE712", FontSize = 14 },
            Width = 28,
            Height = 26,
            Padding = new Thickness(0),
            Background = _transparentBrush,
            BorderThickness = new Thickness(0),
            Flyout = flyout
        };
        ToolTipService.SetToolTip(button, UiText.Get("更多操作"));
        AutomationProperties.SetName(button, UiText.Get("更多操作"));
        return button;
    }

    private CheckBox Cleanup(RowController ctrl)
    {
        ctrl.CleanupCheck = new CheckBox
        {
            MinWidth = 0,
            FontSize = 12,
            Padding = new Thickness(5, 2, 0, 0),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        ctrl.CleanupCheck.Click += (_, _) => OnCleanupCheckClicked(ctrl);
        return ctrl.CleanupCheck;
    }

    private TextBlock RemovalWarning(RowController ctrl)
    {
        var text = CreateSpecText(12, FontWeights.SemiBold);
        text.Text = UiText.Get("⚠ 仅移出");
        text.Foreground = _dotPendingBrush;
        text.Visibility = Visibility.Collapsed;
        return ctrl.Warning = text;
    }

    private static void ResizeSingle(RowController ctrl, ComparisonRowLayout layout)
    {
        if (ctrl.BiliCover is { } bili)
        {
            bili.Frame.Width = layout.SourceWidth;
            bili.Frame.Height = layout.SourceHeight;
        }
        if (ctrl.Cells.Count > 0)
        {
            var cell = ctrl.Cells[0];
            cell.CoverBorder.Width = layout.SquareSide;
            cell.CoverBorder.Height = layout.SquareSide;
        }
    }

    private RowController CreateSingleRow() => CreateMatrix();

    private RowController CreateMatrix()
    {
        var body = Columns(BilibiliComparisonLayout.SourceToCandidatesGap, 336, 0);
        var ctrl = ComparisonShell("Matrix", body);

        // Left: Crisp exact 16:9 Bilibili cover + external title, status/undo, cleanup, overflow menu
        var sourceStack = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Top };
        var sourceCover = SourceCover(ctrl);
        sourceStack.Children.Add(sourceCover);

        var biliTitle = SourceLink(ctrl, true);
        ctrl.BiliTitleText!.TextWrapping = TextWrapping.NoWrap;
        ctrl.BiliTitleText.MaxLines = 1;
        sourceStack.Children.Add(biliTitle);

        var sourceMetaRow = Columns(6, 0, -1);
        sourceMetaRow.Children.Add(Cleanup(ctrl));
        Place(sourceMetaRow, MoreActions(ctrl), 1);

        // Right: Header (eligible count · cross-page selected jump · inline pager · enlarge compare) + up to 4 candidate columns
        var rightStack = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Top };
        var header = Columns(8, -1, -1, 0, -1, -1);
        header.Height = 26;

        // Interleaved 4 cell columns (0, 2, 4, 6) + 3 gap columns (1, 3, 5) with ColumnSpacing=0
        // so hidden columns contribute strictly 0 DIP width and 0 DIP phantom spacing.
        var candidates = new Grid { ColumnSpacing = 0 };
        for (int i = 0; i < 4; i++)
        {
            if (i > 0)
                candidates.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(BilibiliComparisonLayout.CandidateGap) });
            candidates.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        var cellWrappers = new Grid[4];
        for (int i = 0; i < 4; i++)
        {
            var cell = NewCell(ctrl, i, showExcludedSeparator: i > 0);
            var wrapper = new Grid();
            if (i > 0) wrapper.Children.Add(cell.ExcludedSeparator);
            wrapper.Children.Add(cell.Frame);
            cellWrappers[i] = wrapper;
            Place(candidates, wrapper, i * 2);
        }

        var page = CreatePage(ctrl, candidates);
        Place(header, page.EligibilityLabel, 0);
        Place(header, page.JumpSelected, 1);
        Place(header, page.Pager, 3);
        Place(header, page.Compare, 4);

        sourceStack.Children.Add(SelectionSummary(ctrl, page));
        sourceStack.Children.Add(sourceMetaRow);
        Place(body, sourceStack, 0);

        rightStack.Children.Add(header);
        rightStack.Children.Add(candidates);
        Place(body, rightStack, 1);

        ctrl.RootBorder.PointerWheelChanged += (_, e) => OnCandidateWheel(ctrl, e);

        double lastWidth = 0;
        int lastCount = -1;
        int lastSlots = -1;
        int lastDecodeSide = -1;
        bool hasArranged = false;
        void Arrange(double width, bool rebindOnChange)
        {
            if (width <= 0) return;
            int count = ctrl.Page is { Order.Length: > 0 } p ? p.Order.Length : (ctrl.BoundItem?.Candidates.Count ?? 3);
            var layout = BilibiliComparisonLayout.ComputeRowLayout(Root.ActualWidth, width, count);
            if (hasArranged && Math.Abs(width - lastWidth) < 2.0 && count == lastCount && layout.VisibleSlots == lastSlots)
                return;

            double scale = Root.XamlRoot?.RasterizationScale ?? 1.0;
            int decodeSide = BilibiliComparisonLayout.ResolveWorkshopListDecodeSide(layout.SquareSide, scale);
            bool slotsChanged = !hasArranged || layout.VisibleSlots != lastSlots;
            bool decodeChanged = !hasArranged || decodeSide != lastDecodeSide;

            hasArranged = true;
            lastWidth = width;
            lastCount = count;
            lastSlots = layout.VisibleSlots;
            lastDecodeSide = decodeSide;
            ctrl.LastLayout = layout;

            var sourceColWidth = new GridLength(layout.SourceWidth);
            if (body.ColumnDefinitions[0].Width != sourceColWidth)
                body.ColumnDefinitions[0].Width = sourceColWidth;
            double sourceGap = layout.SourceWidth > 0 ? BilibiliComparisonLayout.SourceToCandidatesGap : 0.0;
            if (body.ColumnSpacing != sourceGap)
                body.ColumnSpacing = sourceGap;
            if (ctrl.BiliCover is { } bili)
            {
                if (bili.Frame.Width != layout.SourceWidth) bili.Frame.Width = layout.SourceWidth;
                if (bili.Frame.Height != layout.SourceHeight) bili.Frame.Height = layout.SourceHeight;
            }
            var sourceVis = layout.SourceWidth > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (sourceStack.Visibility != sourceVis)
                sourceStack.Visibility = sourceVis;

            for (int i = 0; i < ctrl.Cells.Count; i++)
            {
                var cell = ctrl.Cells[i];
                bool showCol = i < layout.VisibleSlots;
                var cellColWidth = showCol ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
                if (candidates.ColumnDefinitions[i * 2].Width != cellColWidth)
                    candidates.ColumnDefinitions[i * 2].Width = cellColWidth;
                if (i > 0)
                {
                    var gapColWidth = showCol ? new GridLength(BilibiliComparisonLayout.CandidateGap) : new GridLength(0);
                    if (candidates.ColumnDefinitions[i * 2 - 1].Width != gapColWidth)
                        candidates.ColumnDefinitions[i * 2 - 1].Width = gapColWidth;
                }
                var wrapVis = showCol ? Visibility.Visible : Visibility.Collapsed;
                if (cellWrappers[i].Visibility != wrapVis)
                    cellWrappers[i].Visibility = wrapVis;

                if (cell.CoverBorder.Width != layout.SquareSide) cell.CoverBorder.Width = layout.SquareSide;
                if (cell.CoverBorder.Height != layout.SquareSide) cell.CoverBorder.Height = layout.SquareSide;
                var coverColWidth = new GridLength(layout.SquareSide);
                if (cell.BodyGrid.ColumnDefinitions[0].Width != coverColWidth)
                    cell.BodyGrid.ColumnDefinitions[0].Width = coverColWidth;
                var metricColWidth = new GridLength(layout.MetricWidth);
                if (cell.BodyGrid.ColumnDefinitions[1].Width != metricColWidth)
                    cell.BodyGrid.ColumnDefinitions[1].Width = metricColWidth;
                if (cell.MetricGrid.Width != layout.MetricWidth)
                    cell.MetricGrid.Width = layout.MetricWidth;
            }

            page.Slots = layout.VisibleSlots;
            if (rebindOnChange && (slotsChanged || decodeChanged) && ctrl.BoundItem is { } item)
            {
                BindPageCells(ctrl, item, CandidateBindMode.AllowVisibleFetch);
                UpdateSelection(ctrl, item);
            }
        }

        // Driven strictly from outer viewport resize (CardsScrollViewer/Root) coalesced via DispatcherQueue;
        // never subscribe to body.SizeChanged so child layout cannot re-enter and pump its own width.
        ctrl.ArrangeAction = rebindOnChange => Arrange(ResolveComparisonBodyWidth(), rebindOnChange);
        Arrange(ResolveComparisonBodyWidth(), rebindOnChange: false);
        return ctrl;
    }

    private double ResolveComparisonBodyWidth()
    {
        double rootWidth = Root.ActualWidth;
        double maxRow = BilibiliComparisonLayout.ResolveRowMaxWidth(rootWidth);
        double hostWidth = CardsScrollViewer.ViewportWidth > 0
            ? Math.Min(maxRow, Math.Max(0, CardsScrollViewer.ViewportWidth - CardsScrollViewer.Padding.Left - CardsScrollViewer.Padding.Right))
            : CardsRepeater.ActualWidth;
        if (hostWidth <= 0 && rootWidth > 0)
            hostWidth = Math.Min(maxRow, Math.Max(0, rootWidth - 44));
        if (hostWidth <= 0)
            return 0;
        return Math.Max(0, hostWidth - 26);
    }

    // Child rows participate in the same StackLayout as their parent.
    private sealed record CompilationGroup(BilibiliHarvestItem Item, int Start);

    private IEnumerable<object> ExpandedRows(BilibiliHarvestItem item)
    {
        yield return item;
        if (!_expandedCompilations.Contains(item.Key) || ResolveCardTemplate(item) != BilibiliCardTemplateKind.Compilation)
            yield break;
        int count = item.Candidates.Count > 0 ? item.Candidates.Count : item.ParsedCompilationItems.Length;
        for (int i = 0; i < count; i += 3) yield return new CompilationGroup(item, i);
    }

    private void SyncGroups(BilibiliHarvestItem item)
    {
        int parent = _activeRows.IndexOf(item);
        if (parent < 0) return;
        int pos = parent + 1;
        while (pos < _activeRows.Count && _activeRows[pos] is CompilationGroup g && ReferenceEquals(g.Item, item))
            _activeRows.RemoveAt(pos);
        foreach (object group in ExpandedRows(item).Skip(1)) _activeRows.Insert(pos++, group);
    }

    private RowController CreateSummaryRow()
    {
        var row = Columns(12, -1, 0, 200);
        var ctrl = ComparisonShell("Compilation", row);
        var bili = SourceCover(ctrl);
        bili.Width = 192;
        bili.Height = 108;
        Place(row, bili, 0);
        var info = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(SourceLink(ctrl, true));
        info.Children.Add(ctrl.Summary = Caption());
        info.Children.Add(RemovalWarning(ctrl));
        Place(row, info, 1);
        var actions = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        var header = Columns(4, 0, -1);
        ctrl.ExpandToggleBtn = ActionButton("");
        ctrl.ExpandToggleBtn.Click += (_, _) => OnCompilationActionClicked(ctrl);
        Place(header, ctrl.ExpandToggleBtn, 0);
        Place(header, MoreActions(ctrl), 1);
        actions.Children.Add(header);
        actions.Children.Add(Cleanup(ctrl));
        Place(row, actions, 2);
        return ctrl;
    }

    private void OnCompilationActionClicked(RowController ctrl)
    {
        var item = ctrl.BoundItem;
        if (item is null) return;
        if (item.NeedsCompilationResolution)
        {
            PrioritizeCompilationItem(item);
            return;
        }
        ToggleCompilationExpansion(ctrl);
    }

    private RowController CreateGroupRow()
    {
        var grid = Columns(BilibiliComparisonLayout.CandidateGap, 0, 0, 0);
        var ctrl = ComparisonShell("Group", grid);
        for (int i = 0; i < 3; i++)
        {
            var cell = NewCell(ctrl, i, showExcludedSeparator: false);
            Place(grid, cell.Frame, i);
        }
        return ctrl;
    }

    private static string[] TraitLabels(WorkshopRemoteItem item)
    {
        var flags = ResolveFunctionalTraits(item.Tags);
        var labels = new List<string>();
        if (flags.HasFlag(WorkshopTrait.Customizable)) labels.Add(UiText.Get("可自定义"));
        if (flags.HasFlag(WorkshopTrait.AudioResponsive)) labels.Add(UiText.Get("音频响应"));
        if (flags.HasFlag(WorkshopTrait.Approved)) labels.Add(UiText.Get("工坊精选"));
        if (flags.HasFlag(WorkshopTrait.MediaIntegration)) labels.Add(UiText.Get("媒体集成"));
        if (flags.HasFlag(WorkshopTrait.Hdr)) labels.Add("HDR");
        if (flags.HasFlag(WorkshopTrait.PuppetWarp)) labels.Add(UiText.Get("操控变形"));
        if (flags.HasFlag(WorkshopTrait.CorsairICue)) labels.Add("Corsair iCUE");
        if (flags.HasFlag(WorkshopTrait.RazerChroma)) labels.Add("Razer Chroma");
        return labels.ToArray();
    }

    private static string MatchLabel(RankedCandidateResult ranked)
    {
        var basis = ResolveMatchBasis(ranked);
        if (basis.Kind is BilibiliMatchBasisKind.Pending && ranked.IsCreatorMatched)
            return UiText.Get("作者吻合");
        return basis.Percent is int percent ? UiText.Format($"封面 {percent}%") : UiText.Get(basis.LabelKey);
    }

    private static string Specs(WorkshopRemoteItem ws) =>
        $"{LocalizeWallpaperType(ws.WallpaperType)} · {NormalizeResolution(ws.Resolution)} · {FormatContentRating(ws.Rating)}";

    private void BindComparison(RowController ctrl, BilibiliHarvestItem item,
        CandidateBindMode mode = CandidateBindMode.AllowVisibleFetch)
    {
        if (ctrl.Page is not null)
        {
            PreparePage(ctrl, item);
            ctrl.ArrangeAction?.Invoke(false);
        }
        BindPageCells(ctrl, item, mode);
    }

    private void BindPageCells(RowController ctrl, BilibiliHarvestItem item, CandidateBindMode mode)
    {
        var page = ctrl.Page;
        if (page is not null) UpdatePageRange(page, item);

        int minVisual = Preferences.GetPolicyForBucket(item.Bucket).MinVisualPercent;
        var plan = page?.Plan ?? BuildPlanForItem(item);
        int start = page?.Start ?? ctrl.Group?.Start ?? 0;
        int slots = page?.Slots ?? ctrl.Cells.Count;
        double scale = Root.XamlRoot?.RasterizationScale ?? 1.0;
        var wsTarget = BilibiliComparisonLayout.ResolveWorkshopListDecodeTarget(
            ctrl.LastLayout?.SquareSide ?? 184.0, scale);

        for (int i = 0; i < ctrl.Cells.Count; i++)
        {
            var cell = ctrl.Cells[i];
            int rank = start + i;
            if (i >= slots || rank >= plan.Items.Length)
            {
                cell.Clear();
                cell.Frame.Visibility = Visibility.Collapsed;
                cell.ExcludedSeparator.Visibility = Visibility.Collapsed;
                continue;
            }

            var pres = plan.Items[rank];
            cell.PoolIndex = pres.PoolIndex;
            cell.DisplayRank = pres.DisplayRank;
            cell.Presentation = pres;
            cell.Frame.Visibility = Visibility.Visible;

            // Thin vertical separator + "未达标" label strictly between eligible & excluded groups (Opus #437 #3)
            bool showBoundary = i > 0 && plan.FirstExcludedIndex > 0 && rank == plan.FirstExcludedIndex;
            cell.ExcludedSeparator.Visibility = showBoundary ? Visibility.Visible : Visibility.Collapsed;

            // Excluded cover stays Opacity=1.0 (never dimmed/grayed out!)
            cell.Cover.Frame.Opacity = 1.0;
            cell.CoverBorder.Opacity = 1.0;

            var ws = pres.Candidate.Item;
            BindLinkButton(cell.Title, cell.TitleText, string.IsNullOrWhiteSpace(ws.Title) ? $"#{ws.Id}" : ws.Title,
                $"https://steamcommunity.com/sharedfiles/filedetails/?id={ws.Id}");
            ApplyCellMetrics(cell, item, pres, plan.Highlights, minVisual);

            string? author = ws.CreatorName;
            if (string.IsNullOrWhiteSpace(author) && ws.OwnerSteamId != 0)
                author = _options.Gateway.GetCachedAuthorName(ws.OwnerSteamId);
            cell.MetaLine.Text = FormatCompactMeta(ws, author ?? "");
            var traits = TraitLabels(ws);
            string metaTip = traits.Length > 0 ? cell.MetaLine.Text + "\n" + string.Join(" · ", traits) : cell.MetaLine.Text;
            ToolTipService.SetToolTip(cell.MetaLine, metaTip);

            var priority = BilibiliPreviewScheduler.ClassifyPriority(ctrl.InViewport, pres.IsEligible, plan.EligibleCount);
            if (ctrl.InViewport)
            {
                if (priority == PreviewPriority.VisibleEligible || mode == CandidateBindMode.CacheOnly)
                    BindPreview(cell, item, ws, wsTarget, mode);
                else
                    ScheduleDelayedExcludedPreview(ctrl, cell, item, ws, wsTarget);
            }
            else
            {
                cell.Cover.CancelAndClear();
            }

            cell.CancelLookup();
        }

        ctrl.DeferredFetch = mode == CandidateBindMode.CacheOnly;
        if (!ctrl.DeferredFetch)
            UpdateAuthorRequests(ctrl);
    }

    private BilibiliComparisonPlan BuildPlanForItem(BilibiliHarvestItem item)
    {
        var eval = IsRanked(item) ? _coordinator.EvaluateItem(item) : null;
        return BilibiliComparisonPlan.Build(item, eval);
    }

    private void BindPreview(CandidateCell cell, BilibiliHarvestItem item, WorkshopRemoteItem ws, DecodeTarget target, CandidateBindMode mode)
    {
        bool cardCached = _coordinator.TryGetCardPreview(ws.Id, out var bytes);
        if (!cardCached && mode == CandidateBindMode.CacheOnly)
            _coordinator.TryGetCachedPreviewBytes(ws.Id, out bytes);
        string url = WorkshopSubscriptions.BuildCardPreviewUrl(ws.PreviewUrl, 512);
        string key = $"{item.Key}:{ws.Id}:{ws.UpdatedUnix}";
        if (!cardCached && mode == CandidateBindMode.CacheOnly && cell.Cover.BoundKey?.StartsWith(key + ":", StringComparison.Ordinal) == true)
            return;
        if (!cardCached && mode == CandidateBindMode.CacheOnly) key += ":draft";
        AttachImageToSlot(cell.Cover, key, bytes,
            string.IsNullOrEmpty(url) ? ws.PreviewUrl : url, false, target, cacheWorkshopId: ws.Id, mode: mode);
    }

    private void ScheduleDelayedExcludedPreview(RowController ctrl, CandidateCell cell, BilibiliHarvestItem item, WorkshopRemoteItem ws, DecodeTarget target)
    {
        // Fast path: paint immediately if bytes are already in LRU!
        if (_coordinator.TryGetCardPreview(ws.Id, out _) || _coordinator.TryGetCachedPreviewBytes(ws.Id, out _))
        {
            BindPreview(cell, item, ws, target, CandidateBindMode.CacheOnly);
        }

        cell.PendingDelayedFetch = () =>
        {
            if (_isClosed || !ctrl.InViewport || cell.PoolIndex < 0 || !ReferenceEquals(ctrl.BoundItem, item))
                return;
            BindPreview(cell, item, ws, target, CandidateBindMode.AllowVisibleFetch);
        };
        EnsureExcludedDelayTimer();
        _excludedPreviewTimer!.Stop();
        _excludedPreviewTimer.Start();
    }

    private void EnsureExcludedDelayTimer()
    {
        if (_excludedPreviewTimer is not null) return;
        _excludedPreviewTimer = DispatcherQueue.CreateTimer();
        _excludedPreviewTimer.IsRepeating = false;
        _excludedPreviewTimer.Interval = TimeSpan.FromMilliseconds(BilibiliPreviewScheduler.ExcludedDelayMs);
        _excludedPreviewTimer.Tick += (_, _) =>
        {
            if (_isClosed) return;
            foreach (var row in _realizedControllers)
            {
                if (!row.InViewport) continue;
                foreach (var cell in row.Cells)
                {
                    if (cell.PendingDelayedFetch is { } act)
                    {
                        cell.PendingDelayedFetch = null;
                        act();
                    }
                }
            }
        };
    }

    private void TriggerImmediateViewportFetch()
    {
        if (_isClosed) return;
        foreach (var row in _realizedControllers)
        {
            if (row.InViewport)
                UpdateAuthorRequests(row);
        }
        ScheduleViewportVoteHydration();
    }

    private void ScheduleViewportVoteHydration()
    {
        if (_isClosed || _voteBudget.IsSteamUnavailable || _voteBudget.RemainingBudget <= 0) return;
        if (_voteScrollTimer is null)
        {
            _voteScrollTimer = DispatcherQueue.CreateTimer();
            _voteScrollTimer.IsRepeating = false;
            _voteScrollTimer.Interval = TimeSpan.FromMilliseconds(BilibiliPreviewScheduler.ScrollVoteDebounceMs);
            _voteScrollTimer.Tick += (_, _) => _ = RunViewportVoteHydrationAsync();
        }
        _voteScrollTimer.Stop();
        _voteScrollTimer.Start();
    }

    private async Task RunViewportVoteHydrationAsync()
    {
        if (_isClosed || _isScanning || _isExecuting || _voteBudget.IsSteamUnavailable) return;

        var missing = new List<ulong>();
        foreach (var ctrl in _realizedControllers)
        {
            if (!ctrl.InViewport || ctrl.BoundItem is not { } item) continue;
            foreach (var cell in ctrl.Cells)
            {
                if (cell.Presentation is not { } pres) continue;
                var ws = pres.Candidate.Item;
                if (ws.Id != 0 && ws.HasVoteCounts != true)
                    missing.Add(ws.Id);
            }
        }

        ulong[] batch = _voteBudget.DequeueBatch(missing);
        if (batch.Length == 0) return;

        _voteHydrationCts?.Cancel();
        _voteHydrationCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        _voteHydrationCts = cts;
        try
        {
            var (hydratedCount, steamUnavailable) = await _coordinator.HydrateSpecificVoteCountsAsync(
                batch,
                onItemUpdated: updated => DispatcherQueue.TryEnqueue(() => RefreshItemMetricsOnly(updated)),
                cts.Token);
            if (steamUnavailable)
                _voteBudget.MarkSteamUnavailable();
            _ = hydratedCount;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _voteBudget.MarkSteamUnavailable();
            System.Diagnostics.Debug.WriteLine($"Viewport vote hydration aborted: {ex.GetType().Name}");
        }
    }

    private void RefreshItemMetricsOnly(BilibiliHarvestItem item)
    {
        if (_isClosed) return;
        int minVisual = Preferences.GetPolicyForBucket(item.Bucket).MinVisualPercent;
        foreach (var ctrl in _realizedControllers)
        {
            if (!ReferenceEquals(ctrl.BoundItem, item)) continue;
            var highlights = GroupMetricHighlights.Compute(item.Candidates);
            foreach (var cell in ctrl.Cells)
            {
                if (cell.PoolIndex < 0 || cell.PoolIndex >= item.Candidates.Count || cell.Presentation is null) continue;
                var refreshed = cell.Presentation with { Candidate = item.Candidates[cell.PoolIndex] };
                cell.Presentation = refreshed;
                ApplyCellMetrics(cell, item, refreshed, highlights, minVisual);
            }
        }
    }

    private void UpdateAuthorRequests(RowController ctrl)
    {
        if (_isClosed || ctrl.BoundItem is not { } item) return;
        ctrl.DeferredFetch = false;
        double scale = Root.XamlRoot?.RasterizationScale ?? 1.0;
        var wsTarget = BilibiliComparisonLayout.ResolveWorkshopListDecodeTarget(
            ctrl.LastLayout?.SquareSide ?? 184.0, scale);
        var plan = ctrl.Page?.Plan;

        foreach (var cell in ctrl.Cells)
        {
            if (!ctrl.InViewport)
            {
                cell.CancelLookup();
                continue;
            }
            if (cell.PoolIndex < 0 || cell.PoolIndex >= item.Candidates.Count) continue;
            var ws = item.Candidates[cell.PoolIndex].Item;
            var priority = cell.Presentation is { } pres && plan is not null
                ? BilibiliPreviewScheduler.ClassifyPriority(true, pres.IsEligible, plan.EligibleCount)
                : PreviewPriority.VisibleEligible;

            if (cell.Cover.BoundKey is null || cell.Cover.BoundKey.Contains(":draft:", StringComparison.Ordinal))
            {
                if (priority == PreviewPriority.VisibleEligible)
                    BindPreview(cell, item, ws, wsTarget, CandidateBindMode.AllowVisibleFetch);
                else
                    ScheduleDelayedExcludedPreview(ctrl, cell, item, ws, wsTarget);
            }

            if (cell.Lookup is null && ws.OwnerSteamId != 0 && string.IsNullOrWhiteSpace(ws.CreatorName))
            {
                var lookup = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
                cell.Lookup = lookup;
                _ = FillAuthorAsync(cell, ws, lookup);
            }
        }
    }

    private async Task FillAuthorAsync(CandidateCell cell, WorkshopRemoteItem ws, CancellationTokenSource lookup)
    {
        using var _ = lookup;
        var token = lookup.Token;
        try
        {
            string? author = await _authors.ResolveAsync(ws, token);
            if (token.IsCancellationRequested || _isClosed || string.IsNullOrWhiteSpace(author)) return;
            if (!ReferenceEquals(cell.Presentation?.Candidate.Item, ws)) return;
            cell.MetaLine.Text = FormatCompactMeta(ws, author);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(error.GetType().Name);
        }
        finally
        {
            if (ReferenceEquals(cell.Lookup, lookup))
                cell.Lookup = null;
        }
    }

    private void UpdateSelection(RowController ctrl, BilibiliHarvestItem item)
    {
        if (ctrl.CleanupCheck is { } check)
        {
            check.Visibility = item.CanCleanOnBilibili ? Visibility.Visible : Visibility.Collapsed;
            check.IsChecked = item.CleanedInSession || item.ShouldCleanup;
            check.IsEnabled = !item.CleanedInSession && !_isScanning && !_isExecuting;
        }
        if (ctrl.Warning is { } warning)
            warning.Visibility = item.ShouldCleanup && !item.ShouldSubscribe && !item.CleanedInSession
                ? Visibility.Visible : Visibility.Collapsed;

        if (ctrl.ExpandToggleBtn is { } expand)
        {
            UpdateCompilationSummaryRow(ctrl, item, expand);
            return;
        }

        if (ctrl.Page is { } page && ctrl.Summary is { } summary)
        {
            UpdatePageSelectedJump(page, item);
            bool locked = IsRanked(item) && item.SelectionIntent != CandidateSelectionIntent.Auto;
            bool hasOverride = item.ShouldSubscribe && item.SelectedWorkshopIds.Count == 1
                && item.ManualSoftOverrides.TryGetValue(item.SelectedWorkshopIds[0], out var ov) && ov.Length > 0;
            page.Lock.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
            page.Reset.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
            page.Reset.Content = hasOverride ? UiText.Get("撤销") : UiText.Get("恢复自动");
            page.Reset.IsEnabled = !_isScanning && !_isExecuting;

            if (item.SubscribedInSession && item.ShouldSubscribe)
            {
                summary.Text = UiText.Get("✓ 已订阅");
            }
            else if (hasOverride && item.ManualSoftOverrides.TryGetValue(item.SelectedWorkshopIds[0], out var reasons))
            {
                summary.Text = BilibiliCandidateDecision.FormatOverrideStatusText(reasons);
            }
            else
            {
                int rank = page.Plan is { } p && item.SelectedWorkshopIds.Count == 1
                    ? p.FindDisplayRank(item.SelectedWorkshopIds[0])
                    : -1;
                summary.Text = FormatSelectionStatusLabel(item, rank >= 0 ? rank + 1 : null);
            }
            ToolTipService.SetToolTip(summary, summary.Text);

            if (ctrl.CleanupCheck is { } cleanup && !item.CleanedInSession)
            {
                string label = UiText.Get(GetCleanupLabelKey(item.Video.SourceKind));
                cleanup.Content = item.CleanupIntent switch
                {
                    CleanupIntent.AfterSuccessfulSubscription => UiText.Get("订阅成功后移出"),
                    CleanupIntent.ExplicitRemoval => UiText.Get("仅移出"),
                    _ => label
                };
                ToolTipService.SetToolTip(cleanup, label);
            }
        }

        foreach (var cell in ctrl.Cells)
        {
            if (cell.Presentation is { } pres)
                ApplyCellActionState(cell, item, pres);
        }
    }

    private void UpdateCompilationSummaryRow(RowController ctrl, BilibiliHarvestItem item, Button expand)
    {
        var defaultBtnStyle = (Style)Application.Current.Resources["DefaultButtonStyle"];
        var accentBtnStyle = (Style)Application.Current.Resources["AccentButtonStyle"];
        int parsedCount = item.ParsedCompilationItems.Length;
        int candCount = item.Candidates.Count;
        string previewSuffix = parsedCount > 0 ? "   " + string.Join(" · ", item.ParsedCompilationItems.Take(3)) : "";
        string fullTooltip = parsedCount > 0 ? string.Join("\n", item.ParsedCompilationItems) : "";

        if (item.NeedsCompilationResolution)
        {
            var resolveState = _compilationQueue.GetState(item.Key, item);
            bool prioritizedNext = _compilationQueue.IsPrioritizedNext(item.Key);
            expand.Visibility = Visibility.Visible;

            if (resolveState == CompilationResolveState.Resolving)
            {
                ctrl.Summary!.Text = UiText.Format($"正在搜索 {parsedCount} 张壁纸…") + previewSuffix;
                expand.Content = UiText.Get("正在搜索…");
                expand.IsEnabled = false;
                expand.Style = defaultBtnStyle;
            }
            else if (resolveState == CompilationResolveState.Queued && prioritizedNext)
            {
                ctrl.Summary!.Text = UiText.Format($"已置顶，即将优先搜索 {parsedCount} 张壁纸…") + previewSuffix;
                expand.Content = UiText.Get("已置顶优先");
                expand.IsEnabled = false;
                expand.Style = defaultBtnStyle;
            }
            else
            {
                ctrl.Summary!.Text = UiText.Format($"等待后台搜索 {parsedCount} 张壁纸…") + previewSuffix;
                expand.Content = resolveState == CompilationResolveState.Queued
                    ? UiText.Get("优先搜索")
                    : UiText.Get("立即搜索");
                expand.IsEnabled = !_isScanning && !_isExecuting;
                expand.Style = expand.IsEnabled ? accentBtnStyle : defaultBtnStyle;
            }
        }
        else if (candCount > 0)
        {
            expand.Visibility = Visibility.Visible;
            expand.IsEnabled = true;
            expand.Style = defaultBtnStyle;
            expand.Content = _expandedCompilations.Contains(item.Key)
                ? UiText.Get("收起")
                : UiText.Format($"展开 {candCount} 张壁纸");
            ctrl.Summary!.Text = UiText.Format($"合集 · {candCount} 张壁纸 · 已选 {item.SelectedWorkshopIds.Count} 项") + previewSuffix;
        }
        else
        {
            ctrl.Summary!.Text = UiText.Get("未在工坊找到匹配条目") + previewSuffix;
            expand.Visibility = parsedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            expand.IsEnabled = parsedCount > 0;
            expand.Style = defaultBtnStyle;
            expand.Content = _expandedCompilations.Contains(item.Key)
                ? UiText.Get("收起")
                : UiText.Get("查看清单");
        }

        ToolTipService.SetToolTip(ctrl.Summary!, string.IsNullOrEmpty(fullTooltip) ? ctrl.Summary!.Text : fullTooltip);
    }

    private void RememberActiveCandidate(BilibiliHarvestItem item, int poolIndex)
    {
        if (poolIndex < 0 || poolIndex >= item.Candidates.Count) return;
        _activeCandidateIndex[item.Key] = poolIndex;
        item.ActiveWorkshopId = item.Candidates[poolIndex].Item.Id;
    }

    private void FocusCandidate(RowController ctrl, int position)
    {
        if (ctrl.BoundItem is not { } item || position < 0 || position >= ctrl.Cells.Count) return;
        var cell = ctrl.Cells[position];
        if (cell.PoolIndex < 0 || cell.Frame.Visibility != Visibility.Visible) return;
        RememberActiveCandidate(item, cell.PoolIndex);
        cell.Frame.Focus(FocusState.Keyboard);
    }

    private void ToggleSelection(BilibiliHarvestItem item, int poolIndex)
    {
        if (poolIndex < 0 || poolIndex >= item.Candidates.Count || _isClosed) return;
        var ws = item.Candidates[poolIndex].Item;
        foreach (var ctrl in _realizedControllers)
        {
            if (!ReferenceEquals(ctrl.BoundItem, item)) continue;
            var pres = ctrl.Page?.Plan?.Items.FirstOrDefault(p => p.WorkshopId == ws.Id)
                ?? BuildPlanForItem(item).Items.FirstOrDefault(p => p.WorkshopId == ws.Id);
            if (pres is not null)
                HandleCandidateAction(ctrl, item, pres);
            return;
        }
        PushSingleUndo(BilibiliHarvestCoordinator.CaptureSingleItemSnapshot(item));
        if (_coordinator.TryToggleCandidate(item, ws.Id))
        {
            UpdateFooterSummary();
            PersistCheckpointNowIfIdle();
        }
    }
}
