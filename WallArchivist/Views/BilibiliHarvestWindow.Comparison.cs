using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using static WallArchivist.Services.BilibiliCompareViewModel;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    private readonly WorkshopAuthorResolver _authors;

    private sealed class CandidateCell
    {
        public int Index = -1;
        public int Rank;
        public string? Exclusion;
        public required TextBlock Resolution, Rating;
        public readonly Border Meter = new() { CornerRadius = new CornerRadius(3), RenderTransform = new ScaleTransform() };
        public required ImageSlot Cover;
        public required HyperlinkButton Title;
        public required TextBlock TitleText, Author, Subs, Votes, Specs, Size, Trait, Basis;
        public required Button Select;
        public required TextBlock Status;
        public required Border Frame;
        public CancellationTokenSource? Lookup;

        public void CancelLookup()
        {
            Lookup?.Cancel();
            Lookup?.Dispose();
            Lookup = null;
        }

        public void Clear()
        {
            Cover.CancelAndClear();
            CancelLookup();
            ToolTipService.SetToolTip(Author, null);
            Index = -1;
        }
    }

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
        Content = label, FontSize = 12.5, MinHeight = 30, Padding = new Thickness(8, 3, 8, 3),
        HorizontalAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(6)
    };

    private RowController ComparisonShell(string template, Grid content)
    {
        var ctrl = new RowController
        {
            TemplateId = template, RootBorder = CreateCardBorder(0, new Thickness(11, 8, 11, 8)),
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
            UpdateAuthorRequests(ctrl);
        };
        AttachRowKeyboardShortcuts(ctrl);
        return ctrl;
    }

    private HyperlinkButton SourceLink(RowController ctrl, bool prominent)
    {
        (ctrl.BiliTitleBtn, ctrl.BiliTitleText) = CreateSingleLineTitleLink(prominent ? 14 : 12.5,
            prominent ? FontWeights.SemiBold : FontWeights.Normal);
        if (!prominent) ctrl.BiliTitleText.Foreground = _textSecondaryBrush;
        return ctrl.BiliTitleBtn;
    }

    private Border SourceCover(RowController ctrl)
    {
        ctrl.BiliCover = CreateCoverPairSlot(UiText.Get("B站"), 160, 90, () => _ = InspectRowAsync(ctrl)).Slot;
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
            Width = 30, Height = 26, Padding = new Thickness(0), Background = _transparentBrush,
            BorderThickness = new Thickness(0), Flyout = flyout
        };
        ToolTipService.SetToolTip(button, UiText.Get("更多操作"));
        AutomationProperties.SetName(button, UiText.Get("更多操作"));
        return button;
    }

    private CheckBox Cleanup(RowController ctrl)
    {
        ctrl.CleanupCheck = new CheckBox
        {
            MinWidth = 0, FontSize = 12.5, Padding = new Thickness(6, 4, 0, 0),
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

    private CandidateCell NewCell(RowController ctrl, int number)
    {
        var (link, title) = CreateSingleLineTitleLink(14, FontWeights.SemiBold);
        var select = ActionButton("");
        var cell = new CandidateCell
        {
            Title = link, TitleText = title, Select = select,
            Status = CreateSpecText(12.5, FontWeights.SemiBold),
            Cover = CreateCoverPairSlot(number == 0 ? UiText.Get("工坊") : $"{number}", 160, 108,
                () => _ = InspectRowAsync(ctrl, number - 1)).Slot,
            Author = Caption("", 12.5), Subs = CreateSpecText(17, FontWeights.SemiBold),
            Votes = CreateSpecText(12.5, FontWeights.SemiBold), Basis = CreateSpecText(13, FontWeights.SemiBold),
            Specs = CreateSpecText(12.5, FontWeights.SemiBold), Size = CreateSpecText(16, FontWeights.SemiBold),
            Resolution = CreateSpecText(12.5, FontWeights.SemiBold), Rating = CreateSpecText(12.5, FontWeights.SemiBold), Trait = CreateSpecText(12, FontWeights.SemiBold),
            Frame = new Border { IsTabStop = true, UseSystemFocusVisuals = true, BorderThickness = new Thickness(1.5), CornerRadius = new CornerRadius(8),
                Padding = new Thickness(5), Background = _panelSubtleBrush }
        };
        Typography.SetNumeralAlignment(cell.Subs, Microsoft.UI.Xaml.FontNumeralAlignment.Tabular);
        Typography.SetNumeralAlignment(cell.Size, Microsoft.UI.Xaml.FontNumeralAlignment.Tabular);
        select.Click += (_, _) =>
        {
            if (ctrl.BoundItem is { } item && cell.Exclusion is null) ToggleSelection(item, cell.Index);
        };
        cell.Frame.GotFocus += (_, _) =>
        {
            if (ctrl.BoundItem is { } item && cell.Index >= 0) _activeCandidateIndex[item.Key] = cell.Index;
        };
        ctrl.Cells.Add(cell);
        return cell;
    }

    private Grid SelectionControl(CandidateCell cell)
    {
        var control = new Grid { MinHeight = 30 };
        cell.Status.Foreground = _dotExactBrush;
        cell.Status.HorizontalAlignment = HorizontalAlignment.Center;
        control.Children.Add(cell.Status);
        control.Children.Add(cell.Select);
        return control;
    }

    private Grid Metrics(CandidateCell cell, bool single)
    {
        var grid = single ? Columns(12, 0, -1, -1) : Columns(3, 0, -1);
        if (single) Place(grid, cell.Author, 0);
        void Metric(string glyph, TextBlock value, int column)
        {
            var pair = Columns(4, -1, 0);
            Place(pair, new FontIcon { Glyph = glyph, FontSize = 12, Foreground = _textSecondaryBrush }, 0);
            Place(pair, value, 1);
            Place(grid, pair, column);
        }
        Metric("\uE716", cell.Subs, single ? 1 : 0);
        if (single) Metric("\uE8E1", cell.Votes, 2);
        else Place(grid, cell.Size, 1);
        grid.MinHeight = 20;
        return grid;
    }

    private static void ResizeSingle(RowController ctrl, BilibiliCoverSize size)
    {
        if (ctrl.BiliCover is { } bili)
        {
            bili.Frame.Width = size.Width;
            bili.Frame.Height = size.Height;
        }
        // Give Workshop candidates full natural width and generous height for uncropped Uniform display.
        if (ctrl.Cells.Count > 0)
        {
            var candidateFrame = ctrl.Cells[0].Cover.Frame;
            candidateFrame.Width = size.Width;
            candidateFrame.Height = Math.Max(size.Height, 108);
        }
    }

    private RowController CreateSingleRow()
    {
        var row = Columns(10, -1, 0, 190);
        row.MinHeight = 128;
        var ctrl = ComparisonShell("Single", row);
        var cell = NewCell(ctrl, 0);
        Place(row, SourceCover(ctrl), 0);
        var cards = Columns(10, -1, 0);
        Place(row, cards, 1);
        Place(cards, cell.Cover.Frame, 0);
        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(SourceLink(ctrl, false));
        info.Children.Add(cell.Title);
        info.Children.Add(Metrics(cell, true));
        var strip = Columns(6, -1, -1, 0);
        Place(strip, Badges(cell), 0);
        Place(strip, cell.Size, 1);
        Place(strip, cell.Trait, 2);
        info.Children.Add(strip);
        Place(cards, info, 1);
        var page = CreatePage(ctrl, cards, row, 1, 1);
        var actions = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        var header = Columns(4, 0, -1);
        Place(header, cell.Basis, 0);
        Place(header, MoreActions(ctrl), 1);
        actions.Children.Add(header);
        var choice = new Grid { Height = 32 };
        choice.Children.Add(SelectionControl(cell));
        choice.Children.Add(page.Hide);
        actions.Children.Add(choice);
        actions.Children.Add(SelectionSummary(ctrl, page));
        actions.Children.Add(Cleanup(ctrl));
        Place(row, actions, 2);
        return ctrl;
    }

    private Grid Badges(CandidateCell cell)
    {
        var grid = Columns(4, -1, -1, -1);
        int column = 0;
        foreach (var text in new[] { cell.Specs, cell.Resolution, cell.Rating })
        {
            var badge = new Border { Child = text, Background = _tabActiveBgBrush, CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            Place(grid, badge, column++);
        }
        return grid;
    }

    private void AddCandidate(RowController ctrl, Grid parent, int number)
    {
        var cell = NewCell(ctrl, number);
        var stack = new StackPanel { Spacing = 4 };
        cell.Cover.Frame.Width = double.NaN;
        cell.Cover.Frame.Height = 184;
        cell.Cover.Frame.HorizontalAlignment = HorizontalAlignment.Stretch;
        stack.Children.Add(cell.Cover.Frame);
        cell.Title.Height = 23;
        stack.Children.Add(cell.Title);
        var credits = Columns(5, 0, -1, -1);
        Place(credits, cell.Author, 0);
        Place(credits, new FontIcon { Glyph = "\uE8E1", FontSize = 13, Foreground = _textSecondaryBrush }, 1);
        Place(credits, cell.Votes, 2);
        stack.Children.Add(credits);
        stack.Children.Add(Metrics(cell, false));
        var badges = Columns(5, -1, 0);
        Place(badges, Badges(cell), 0);
        cell.Trait.HorizontalAlignment = HorizontalAlignment.Right;
        Place(badges, cell.Trait, 1);
        stack.Children.Add(badges);
        var match = Columns(8, -1, 0);
        Place(match, cell.Basis, 0);
        var track = new Grid { Background = _borderHairlineBrush, Height = 5, CornerRadius = new CornerRadius(3) };
        track.Children.Add(cell.Meter);
        Place(match, track, 1);
        stack.Children.Add(match);
        stack.Children.Add(SelectionControl(cell));
        cell.Frame.Child = stack;
        Place(parent, cell.Frame, number - 1);
    }

    private RowController CreateMatrix()
    {
        const double sourceColWidth = 232;
        const double sourceColGap = sourceColWidth + 10;
        var body = Columns(10, sourceColWidth, 0);
        var ctrl = ComparisonShell("Matrix", body);
        var source = new Grid { Margin = new Thickness(2, 7, 2, 7), RowSpacing = 4 };
        foreach (int height in new[] { 0, 46, 32, 32, 32, 32 })
            source.RowDefinitions.Add(new RowDefinition { Height = height == 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(height) });
        var cover = SourceCover(ctrl);
        cover.Width = double.NaN;
        cover.Height = double.NaN;
        cover.HorizontalAlignment = HorizontalAlignment.Stretch;
        cover.VerticalAlignment = VerticalAlignment.Stretch;
        var title = SourceLink(ctrl, true);
        ctrl.BiliTitleText!.TextWrapping = TextWrapping.Wrap;
        ctrl.BiliTitleText.MaxLines = 2;
        var controls = Columns(5, 0, -1);
        var compare = ActionButton(UiText.Get("放大比较"));
        compare.Click += (_, _) => _ = InspectRowAsync(ctrl);
        Place(controls, compare, 0);
        Place(controls, MoreActions(ctrl), 1);
        Place(source, cover, 0);
        Place(source, title, 0, 1);
        Place(source, controls, 0, 4);
        Place(source, Cleanup(ctrl), 0, 5);
        Place(body, source, 0);

        var candidates = Columns(8, 0, 0, 0);
        Place(body, candidates, 1);
        for (int i = 1; i <= 3; i++) AddCandidate(ctrl, candidates, i);
        var page = CreatePage(ctrl, candidates, body, 1, 1);
        Place(source, SelectionSummary(ctrl, page), 0, 2);
        Place(source, page.Pager, 0, 3);
        Place(controls, page.Hide, 0);
        page.Compare = compare;
        ctrl.RootBorder.PointerWheelChanged += (_, e) => OnCandidateWheel(ctrl, e);

        double lastWidth = 0;
        bool hasArranged = false;
        void Arrange(double width)
        {
            int slots = Root.ActualWidth > 0 ? (Root.ActualWidth >= 1080 ? 3 : 2)
                : ResolveResponsiveCandidateSlots(width - sourceColGap);
            if (width <= 0 || (hasArranged && slots == page.Slots && Math.Abs(width - lastWidth) < 2.0)) return;
            lastWidth = width;
            hasArranged = true;
            double colWidth = ((width - sourceColGap - (slots - 1) * 8) / slots) - 14;
            // Stretch covers across the full candidate card width with generous height for both 16:9 and 1:1.
            double coverHeight = Math.Clamp(Math.Round(colWidth), 156, 260);
            foreach (var cell in ctrl.Cells)
            {
                cell.Cover.Frame.Width = double.NaN;
                cell.Cover.Frame.HorizontalAlignment = HorizontalAlignment.Stretch;
                cell.Cover.Frame.Height = coverHeight;
            }
            body.Height = coverHeight + 196;
            if (slots == page.Slots) return;
            page.Slots = slots;
            candidates.ColumnDefinitions[2].Width = slots == 3 ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            if (ctrl.BoundItem is { } item)
            {
                BindPageCells(ctrl, item, CandidateBindMode.AllowVisibleFetch);
                UpdateSelection(ctrl, item);
            }
        }
        Arrange(ResolveComparisonBodyWidth());
        body.SizeChanged += (_, e) => Arrange(e.NewSize.Width);
        return ctrl;
    }

    private double ResolveComparisonBodyWidth()
    {
        // Prefer CardsScrollViewer.ViewportWidth (subtracting exact ScrollViewer padding & clamped to MaxWidth)
        // so pass-1 measured width matches body.ActualWidth before ItemsRepeater has finalized its first arrange.
        double hostWidth = CardsScrollViewer.ViewportWidth > 0
            ? Math.Min(
                CardsRepeater.MaxWidth,
                Math.Max(0, CardsScrollViewer.ViewportWidth - CardsScrollViewer.Padding.Left - CardsScrollViewer.Padding.Right))
            : CardsRepeater.ActualWidth;
        if (hostWidth <= 0 && Root.ActualWidth > 0)
            hostWidth = Math.Min(CardsRepeater.MaxWidth, Math.Max(0, Root.ActualWidth - 36));
        // RootBorder has BorderThickness(1) + Padding(11, 8, 11, 8) = 24 DIP horizontal inset.
        return Math.Max(820, hostWidth - 24);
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
        Place(row, SourceCover(ctrl), 0);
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
        var grid = Columns(8, 0, 0, 0);
        var ctrl = ComparisonShell("Group", grid);
        for (int i = 1; i <= 3; i++) AddCandidate(ctrl, grid, i);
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
            return UiText.Get("作者匹配");
        return basis.Percent is int percent ? UiText.Format($"封面 {percent}%") : UiText.Get(basis.LabelKey);
    }

    private static string Specs(WorkshopRemoteItem ws) =>
        $"{LocalizeWallpaperType(ws.WallpaperType)}   {NormalizeResolution(ws.Resolution)}   {FormatContentRating(ws.Rating)}";

    private void BindComparison(RowController ctrl, BilibiliHarvestItem item,
        CandidateBindMode mode = CandidateBindMode.AllowVisibleFetch)
    {
        if (ctrl.Page is not null) PreparePage(ctrl, item);
        BindPageCells(ctrl, item, mode);
    }

    private void BindPageCells(RowController ctrl, BilibiliHarvestItem item, CandidateBindMode mode)
    {
        var page = ctrl.Page;
        if (page is not null) UpdatePageRange(page, item);
        int minVisual = Preferences.GetPolicyForBucket(item.Bucket).MinVisualPercent;
        var groupEvaluation = ctrl.Group is not null && IsRanked(item) ? _coordinator.EvaluateItem(item) : null;
        for (int i = 0; i < ctrl.Cells.Count; i++)
        {
            var cell = ctrl.Cells[i];
            int rank = (page?.Start ?? ctrl.Group?.Start ?? 0) + i;
            int index = page is null ? rank : i < page.Slots && rank < page.Order.Length ? page.Order[rank] : int.MaxValue;
            cell.Rank = rank;
            cell.Exclusion = null;
            cell.Index = index;
            var stack = cell.Frame.Child as StackPanel;
            if (index >= item.Candidates.Count)
            {
                cell.Clear();
                if (ctrl.TemplateId == "Single")
                {
                    cell.Select.Visibility = cell.Status.Visibility = Visibility.Collapsed;
                    cell.Basis.Text = "";
                }
                cell.Frame.Visibility = Visibility.Collapsed;
                if (index < item.ParsedCompilationItems.Length && stack is not null)
                {
                    cell.Frame.Visibility = Visibility.Visible;
                    foreach (var child in stack.Children) child.Visibility = Visibility.Collapsed;
                    cell.Title.Visibility = cell.Author.Visibility = Visibility.Visible;
                    BindLinkButton(cell.Title, cell.TitleText, item.ParsedCompilationItems[index], item.Video.VideoUrl);
                    cell.Author.Text = UiText.Get("未找到匹配壁纸");
                }
                continue;
            }
            cell.Frame.Visibility = Visibility.Visible;
            if (stack is not null)
                foreach (var child in stack.Children) child.Visibility = Visibility.Visible;

            var ranked = item.Candidates[index];
            var ws = ranked.Item;
            if (page?.Excluded == true)
                cell.Exclusion = page.Evaluation!.Excluded[rank].SummaryText;
            else if (groupEvaluation is not null)
                cell.Exclusion = groupEvaluation.Excluded.FirstOrDefault(e => e.Candidate.Item.Id == ws.Id)?.SummaryText;
            bool first = rank == 0 && page?.Evaluation?.RecommendedId == ws.Id;
            cell.Cover.Badge!.Text = first ? "1   " + UiText.Get("首选") : (rank + 1).ToString();
            string why = first ? FormatRankReasonsTooltip(page!.Evaluation) : "";
            ToolTipService.SetToolTip(cell.Cover.Frame, why.Length > 0 ? why : UiText.Get("点击并排放大对比封面"));
            cell.Cover.Frame.Opacity = cell.Exclusion is null ? 1 : 0.48;
            BindLinkButton(cell.Title, cell.TitleText, string.IsNullOrWhiteSpace(ws.Title) ? $"#{ws.Id}" : ws.Title,
                $"https://steamcommunity.com/sharedfiles/filedetails/?id={ws.Id}");
            cell.Subs.Text = FormatCompactCount(ws.Subscriptions, ws.HasSubscriptionCount);
            ToolTipService.SetToolTip(cell.Subs, cell.Subs.Text == "—" ? UiText.Get("订阅数未知") :
                UiText.Format($"订阅数 {ws.Subscriptions:N0}"));
            var votes = FormatVoteSummary(ws.VotesUp, ws.VotesDown, ws.HasVoteCounts);
            cell.Votes.Text = votes.CompactText;
            ToolTipService.SetToolTip(cell.Votes, votes.FullText);
            var type = BilibiliCandidateRanker.NormalizeWallpaperType(ws.WallpaperType, ws.Tags);
            cell.Specs.Text = LocalizeWallpaperType(type);
            cell.Specs.Foreground = type switch { "scene" => _dotExactBrush, "video" => _tabAccentLineBrush,
                "web" => _dotPendingBrush, _ => _textPrimaryBrush };
            cell.Resolution.Text = NormalizeResolution(ws.Resolution);
            cell.Resolution.Foreground = cell.Resolution.Text is "4K" or "8K" ? _dotExactBrush : _textPrimaryBrush;
            cell.Rating.Text = FormatContentRating(ws.Rating);
            cell.Rating.Foreground = cell.Rating.Text == "R-18" ? _dotConflictBrush : _textSecondaryBrush;
            ToolTipService.SetToolTip(cell.Specs, cell.Specs.Text);
            cell.Size.Text = FormatFileSize(ws.FileSizeBytes).Replace(".0 ", " ");
            var traits = TraitLabels(ws);
            cell.Trait.Text = traits.FirstOrDefault() ?? "";
            cell.Trait.Foreground = ws.IsCustomizable ? _dotExactBrush : _textSecondaryBrush;
            ToolTipService.SetToolTip(cell.Trait, traits.Length > 0 ? string.Join(" · ", traits) : null);
            cell.Basis.Text = ResolveMatchBasis(ranked).Kind == BilibiliMatchBasisKind.VisualScore
                ? UiText.Format($"封面 {FormatVisualScoreNearThreshold(ranked.VisualScore, minVisual)}") : MatchLabel(ranked);
            cell.Basis.Foreground = ranked.HasTitleConflict ? _dotConflictBrush :
                ranked.IsExactIdMatch || ranked.IsCreatorMatched ? _dotExactBrush : _dotPendingBrush;
            if (ranked.VisualScore >= .85f && !ranked.HasTitleConflict) cell.Basis.Foreground = _dotExactBrush;
            cell.Meter.Background = cell.Basis.Foreground;
            ((ScaleTransform)cell.Meter.RenderTransform).ScaleX = ranked.IsExactIdMatch ? 1 : Math.Clamp(ranked.VisualScore ?? 0, 0, 1);
            if (ctrl.InViewport) BindPreview(cell, item, ws, mode);
            else cell.Cover.CancelAndClear();
            cell.CancelLookup();
            string? author = ws.CreatorName;
            if (string.IsNullOrWhiteSpace(author) && ws.OwnerSteamId != 0)
                author = _options.Gateway.GetCachedAuthorName(ws.OwnerSteamId);
            cell.Author.Text = string.IsNullOrWhiteSpace(author) ? "—" : author.Trim();
            ToolTipService.SetToolTip(cell.Author, cell.Author.Text);
        }
        ctrl.DeferredFetch = mode == CandidateBindMode.CacheOnly;
        if (!ctrl.DeferredFetch) UpdateAuthorRequests(ctrl);
    }

    private void BindPreview(CandidateCell cell, BilibiliHarvestItem item, WorkshopRemoteItem ws, CandidateBindMode mode)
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
            string.IsNullOrEmpty(url) ? ws.PreviewUrl : url, false, 512, cacheWorkshopId: ws.Id, mode: mode);
    }

    private void UpdateAuthorRequests(RowController ctrl)
    {
        if (_isClosed || ctrl.BoundItem is not { } item) return;
        ctrl.DeferredFetch = false;
        foreach (var cell in ctrl.Cells)
        {
            if (!ctrl.InViewport)
            {
                cell.CancelLookup();
                continue;
            }
            if (cell.Lookup is not null || cell.Index < 0 || cell.Index >= item.Candidates.Count) continue;
            var ws = item.Candidates[cell.Index].Item;
            if (cell.Cover.BoundKey is null || cell.Cover.BoundKey.Contains(":draft:", StringComparison.Ordinal))
                BindPreview(cell, item, ws, CandidateBindMode.AllowVisibleFetch);
            if (cell.Author.Text == "—" && ws.OwnerSteamId != 0 && string.IsNullOrWhiteSpace(ws.CreatorName))
            {
                var lookup = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
                cell.Lookup = lookup;
                _ = FillAuthorAsync(cell, ws, lookup);
            }
        }
    }

    private async Task FillAuthorAsync(CandidateCell cell, WorkshopRemoteItem ws, CancellationTokenSource lookup)
    {
        var token = lookup.Token;
        try
        {
            string? author = await _authors.ResolveAsync(ws, token);
            if (token.IsCancellationRequested || _isClosed || string.IsNullOrWhiteSpace(author)) return;
            cell.Author.Text = author;
            ToolTipService.SetToolTip(cell.Author, author);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(error.GetType().Name);
        }
        finally
        {
            if (ReferenceEquals(cell.Lookup, lookup))
            {
                cell.Lookup = null;
                lookup.Dispose();
            }
        }
    }

    private CandidateAvailability Availability(BilibiliHarvestItem item, WorkshopRemoteItem ws)
    {
        if (_coordinator.IsSubscribedInSession(ws.Id) || ws.IsSubscribedOnSteam && !ws.IsInstalledOnSteam)
            return CandidateAvailability.Subscribed;
        if (ws.IsInstalledOnSteam || item.AlreadyOwnedWorkshopIds.Contains(ws.Id) || _options.IsOwnedLocally(ws.Id))
            return CandidateAvailability.Owned;
        if (!_coordinator.ActiveFilter.Allows(ws)) return CandidateAvailability.FilteredOut;
        return _isScanning || _isExecuting ? CandidateAvailability.Busy : CandidateAvailability.Available;
    }

    private void UpdateSelection(RowController ctrl, BilibiliHarvestItem item)
    {
        if (ctrl.CleanupCheck is { } check)
        {
            check.Visibility = item.CanCleanOnBilibili ? Visibility.Visible : Visibility.Collapsed;
            check.Content = item.CleanedInSession ? UiText.Get("已移出") : UiText.Get(GetCleanupLabelKey(item.Video.SourceKind));
            check.IsChecked = item.CleanedInSession || item.ShouldCleanup;
            check.IsEnabled = !item.CleanedInSession && !_isScanning && !_isExecuting;
        }
        if (ctrl.Warning is { } warning)
            warning.Visibility = item.ShouldCleanup && !item.ShouldSubscribe && !item.CleanedInSession
                ? Visibility.Visible : Visibility.Collapsed;
        if (ctrl.ExpandToggleBtn is { } expand)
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
        else if (ctrl.Page is { } page && ctrl.Summary is { } summary)
        {
            bool locked = IsRanked(item) && item.SelectionIntent != CandidateSelectionIntent.Auto;
            page.Lock.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
            page.Reset.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
            page.Reset.IsEnabled = !_isScanning && !_isExecuting;
            int rank = page.Evaluation is { } evaluation && item.SelectedWorkshopIds.Count == 1
                ? Array.FindIndex(evaluation.Eligible, c => c.Item.Id == item.SelectedWorkshopIds[0])
                : Array.IndexOf(page.Order, FindSingleSelectedCandidateIndex(item));
            summary.Text = item.SubscribedInSession && item.ShouldSubscribe
                ? UiText.Get("✓ 已订阅") : FormatSelectionStatusLabel(item, rank >= 0 ? rank + 1 : null);
            ToolTipService.SetToolTip(summary, rank >= 0 && page.Evaluation is { } ev && rank < ev.Eligible.Length
                ? summary.Text + "\n" + ev.Eligible[rank].Item.Title : summary.Text);
            if (ctrl.CleanupCheck is { } cleanup && !item.CleanedInSession)
            {
                string label = UiText.Get(GetCleanupLabelKey(item.Video.SourceKind));
                cleanup.Content = item.CleanupIntent switch
                {
                    CleanupIntent.AfterSuccessfulSubscription => UiText.Get("订阅成功后移出"),
                    CleanupIntent.ExplicitRemoval => UiText.Get("独立移出"),
                    _ => label
                };
                ToolTipService.SetToolTip(cleanup, label);
            }
        }
        foreach (var cell in ctrl.Cells)
        {
            if (cell.Index < 0 || cell.Index >= item.Candidates.Count) continue;
            var ws = item.Candidates[cell.Index].Item;
            var availability = Availability(item, ws);
            if (cell.Exclusion is not null) availability = CandidateAvailability.FilteredOut;
            bool selected = IsCandidateSelected(item, ws.Id);
            var button = cell.Select;
            bool owned = availability is CandidateAvailability.Owned or CandidateAvailability.Subscribed;
            bool status = owned || cell.Exclusion is not null;
            cell.Status.Foreground = cell.Exclusion is null ? _dotExactBrush : _dotConflictBrush;
            if (cell.Exclusion is { } reason)
            {
                cell.Status.Text = reason;
                ToolTipService.SetToolTip(cell.Status, reason);
                if (ctrl.Page is { Slots: 1 })
                {
                    cell.Basis.Text = reason;
                    cell.Basis.Foreground = _dotConflictBrush;
                }
            }
            cell.Status.Visibility = status && ctrl.Page is not { Slots: 1, Excluded: true } ? Visibility.Visible : Visibility.Collapsed;
            button.Visibility = status ? Visibility.Collapsed : Visibility.Visible;
            if (owned)
            {
                ToolTipService.SetToolTip(cell.Status, null);
                cell.Status.Text = availability == CandidateAvailability.Owned ? UiText.Get("✓ 已拥有") : UiText.Get("✓ 已订阅");
            }
            button.Content = availability switch
            {
                CandidateAvailability.FilteredOut => UiText.Get("不符合筛选条件"),
                _ when selected => UiText.Get("✓ 已选订阅"),
                _ => ctrl.Cells.Count == 1 ? UiText.Get("订阅壁纸") : UiText.Get("选择订阅")
            };
            button.IsEnabled = availability == CandidateAvailability.Available;
            button.Style = (Style)Application.Current.Resources[selected && button.IsEnabled ? "AccentButtonStyle" : "DefaultButtonStyle"];
            cell.Frame.BorderBrush = selected ? _tabAccentLineBrush : _transparentBrush;
            AutomationProperties.SetName(button, $"{cell.Rank + 1}. {ws.Title}, {Specs(ws)}, {cell.Size.Text}, {button.Content}");
        }
    }

    private void ToggleSelection(BilibiliHarvestItem item, int index)
    {
        if (index < 0 || index >= item.Candidates.Count || _isClosed) return;
        var ws = item.Candidates[index].Item;
        if (IsRanked(item) && !_coordinator.EvaluateItem(item).Eligible.Any(c => c.Item.Id == ws.Id)) return;
        if (Availability(item, ws) != CandidateAvailability.Available || !_coordinator.TryToggleCandidate(item, ws.Id)) return;
        _undoSnapshot = null;
        _activeCandidateIndex[item.Key] = index;
        foreach (var ctrl in _realizedControllers)
            if (ctrl.BoundItem == item) UpdateSelection(ctrl, item);
        UpdateFooterSummary();
        PersistCheckpointNowIfIdle();
    }

    private void FocusCandidate(RowController ctrl, int position)
    {
        var cell = ctrl.Cells[position];
        if (cell.Index < 0 || ctrl.BoundItem is not { } item) return;
        _activeCandidateIndex[item.Key] = cell.Index;
        if (ctrl.Cells.Count == 1) ctrl.RootBorder.Focus(FocusState.Keyboard);
        else cell.Frame.Focus(FocusState.Keyboard);
    }
}
