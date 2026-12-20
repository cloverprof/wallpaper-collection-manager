using Microsoft.UI.Text;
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
        public int Index;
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
        var flyout = new MenuFlyout();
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
        var (link, title) = CreateSingleLineTitleLink(number == 0 ? 14 : 13, FontWeights.SemiBold);
        var select = ActionButton("");
        var cell = new CandidateCell
        {
            Title = link, TitleText = title, Select = select,
            Status = CreateSpecText(12.5, FontWeights.SemiBold),
            Cover = CreateCoverPairSlot(number == 0 ? UiText.Get("工坊") : $"{number}", 160, 90,
                () => _ = InspectRowAsync(ctrl, number - 1)).Slot,
            Author = Caption("", 12.5), Subs = CreateSpecText(12, FontWeights.SemiBold),
            Votes = CreateSpecText(12, FontWeights.SemiBold), Basis = CreateSpecText(12, FontWeights.SemiBold),
            Specs = Caption(), Size = Caption(), Trait = CreateSpecText(12, FontWeights.SemiBold),
            Frame = new Border { IsTabStop = true, UseSystemFocusVisuals = true, BorderThickness = new Thickness(1.5), CornerRadius = new CornerRadius(8),
                Padding = new Thickness(5), Background = _panelSubtleBrush }
        };
        select.Click += (_, _) =>
        {
            if (ctrl.BoundItem is { } item) ToggleSelection(item, cell.Index);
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
        Metric("\uE8E1", cell.Votes, single ? 2 : 1);
        grid.MinHeight = 20;
        return grid;
    }

    private static void ResizeSingle(RowController ctrl, BilibiliCoverSize size)
    {
        void Resize(ImageSlot slot)
        {
            slot.Frame.Width = size.Width;
            slot.Frame.Height = size.Height;
        }
        Resize(ctrl.BiliCover!);
        if (ctrl.Cells.Count > 0) Resize(ctrl.Cells[0].Cover);
    }

    private RowController CreateSingleRow()
    {
        var row = Columns(12, -1, 0, 200);
        var ctrl = ComparisonShell("Single", row);
        var cell = NewCell(ctrl, 0);
        var pair = Columns(6, -1, -1);
        Place(pair, SourceCover(ctrl), 0);
        Place(pair, cell.Cover.Frame, 1);
        Place(row, pair, 0);

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var source = Columns(6, 0, -1);
        Place(source, SourceLink(ctrl, false), 0);
        Place(source, RemovalWarning(ctrl), 1);
        info.Children.Add(source);
        info.Children.Add(cell.Title);
        info.Children.Add(Metrics(cell, true));
        var strip = Columns(12, -1, -1, 0);
        Place(strip, cell.Specs, 0);
        Place(strip, cell.Size, 1);
        Place(strip, cell.Trait, 2);
        info.Children.Add(new Border { Background = _specStripBrush, CornerRadius = new CornerRadius(5),
            Padding = new Thickness(8, 3, 8, 3), MinHeight = 26, Margin = new Thickness(0, 3, 0, 0), Child = strip });
        Place(row, info, 1);

        var actions = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var header = Columns(4, 0, -1);
        Place(header, cell.Basis, 0);
        Place(header, MoreActions(ctrl), 1);
        actions.Children.Add(header);
        actions.Children.Add(SelectionControl(cell));
        actions.Children.Add(Cleanup(ctrl));
        Place(row, actions, 2);
        return ctrl;
    }

    private void AddCandidate(RowController ctrl, Grid parent, int number)
    {
        var cell = NewCell(ctrl, number);
        var stack = new StackPanel { Spacing = 2 };
        cell.Cover.Frame.Width = double.NaN;
        stack.Children.Add(cell.Cover.Frame);
        stack.Children.Add(cell.Title);
        stack.Children.Add(cell.Author);
        stack.Children.Add(Metrics(cell, false));
        stack.Children.Add(cell.Specs);
        var line = Columns(4, -1, 0);
        cell.Trait.HorizontalAlignment = HorizontalAlignment.Right;
        Place(line, cell.Size, 0);
        Place(line, cell.Trait, 1);
        stack.Children.Add(line);
        cell.Basis.Margin = new Thickness(0, 2, 0, 3);
        stack.Children.Add(cell.Basis);
        stack.Children.Add(SelectionControl(cell));
        cell.Frame.Child = stack;
        Place(parent, cell.Frame, number - 1);
    }

    private RowController CreateMatrix(string template, int count)
    {

        var body = Columns(8, 208, 0);
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var ctrl = ComparisonShell(template, body);
        var source = Columns(0, 0, -1, -1);
        for (int i = 0; i < 5; i++) source.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        source.VerticalAlignment = VerticalAlignment.Top;
        var cover = SourceCover(ctrl);
        var title = SourceLink(ctrl, true);
        ctrl.BiliTitleText!.TextWrapping = TextWrapping.Wrap;
        ctrl.BiliTitleText.MaxLines = 2;
        var detail = Columns(6, 0, -1);
        ctrl.Summary = Caption();
        Place(detail, ctrl.Summary, 0);
        Place(detail, RemovalWarning(ctrl), 1);
        var controls = Columns(5, 0, -1);
        var compare = ActionButton(UiText.Get("放大比较"));
        compare.Click += (_, _) => _ = InspectRowAsync(ctrl);
        Place(controls, compare, 0);
        Place(controls, MoreActions(ctrl), 1);
        var cleanup = Cleanup(ctrl);
        Place(source, cover, 0);
        Place(source, title, 0, 1);
        Place(source, detail, 0, 2);
        Place(source, controls, 0, 3);
        Place(source, cleanup, 0, 4);
        Place(body, source, 0);

        var candidates = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        Place(body, candidates, 1);
        for (int i = 1; i <= count; i++) AddCandidate(ctrl, candidates, i);

        (bool Top, int Columns, int CoverHeight) last = default;
        double lastWidth = 0;
        bool hasArranged = false;
        void Arrange(double width)
        {
            if (width <= 0 || (hasArranged && Math.Abs(width - lastWidth) < 2.0))
                return;
            lastWidth = width;
            hasArranged = true;
            var layout = ComparisonLayout(width, count);
            if (layout == last) return;
            var (top, columns, height) = layout;
            if (columns != last.Columns)
            {
                candidates.ColumnDefinitions.Clear();
                candidates.RowDefinitions.Clear();
                for (int i = 0; i < columns; i++) candidates.ColumnDefinitions.Add(new ColumnDefinition());
                for (int i = 0; i < count; i++)
                {
                    if (i % columns == 0) candidates.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    Grid.SetColumn(ctrl.Cells[i].Frame, i % columns);
                    Grid.SetRow(ctrl.Cells[i].Frame, i / columns);
                }
            }
            Grid.SetColumnSpan(source, top ? 2 : 1);
            Grid.SetColumn(candidates, top ? 0 : 1);
            Grid.SetColumnSpan(candidates, top ? 2 : 1);
            Grid.SetRow(candidates, top ? 1 : 0);
            source.Margin = top ? new Thickness(4, 0, 4, 7) : new Thickness(4, 6, 4, 0);
            source.ColumnSpacing = top ? 10 : 0;
            source.RowSpacing = top ? 0 : 7;
            source.ColumnDefinitions[0].Width = top ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
            source.ColumnDefinitions[1].Width = top ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
            controls.Width = top ? 200 : double.NaN;
            cover.Width = top ? 96 : 200;
            cover.Height = top ? 54 : height;
            Grid.SetRowSpan(cover, top ? 2 : 1);
            Grid.SetColumn(title, top ? 1 : 0);
            Grid.SetRow(title, top ? 0 : 1);
            Grid.SetColumn(detail, top ? 1 : 0);
            Grid.SetRow(detail, top ? 1 : 2);
            Grid.SetColumn(controls, top ? 2 : 0);
            Grid.SetRow(controls, top ? 0 : 3);
            Grid.SetColumn(cleanup, top ? 2 : 0);
            Grid.SetRow(cleanup, top ? 1 : 4);
            foreach (var cell in ctrl.Cells) cell.Cover.Frame.Height = height;
            last = layout;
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

    private void BindComparison(RowController ctrl, BilibiliHarvestItem item)
    {
        for (int i = 0; i < ctrl.Cells.Count; i++)
        {
            var cell = ctrl.Cells[i];
            int index = (ctrl.Group?.Start ?? 0) + i;
            cell.Index = index;
            var stack = cell.Frame.Child as StackPanel;
            if (index >= item.Candidates.Count)
            {
                cell.Clear();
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
            if (ctrl.Group is not null) cell.Cover.Badge!.Text = (index + 1).ToString();
            var ranked = item.Candidates[index];
            var ws = ranked.Item;
            BindLinkButton(cell.Title, cell.TitleText, string.IsNullOrWhiteSpace(ws.Title) ? $"#{ws.Id}" : ws.Title,
                $"https://steamcommunity.com/sharedfiles/filedetails/?id={ws.Id}");
            cell.Subs.Text = FormatCompactCount(ws.Subscriptions, ws.HasSubscriptionCount);
            ToolTipService.SetToolTip(cell.Subs, cell.Subs.Text == "—" ? UiText.Get("订阅数未知") :
                UiText.Format($"订阅数 {ws.Subscriptions:N0}"));
            var votes = FormatVoteSummary(ws.VotesUp, ws.VotesDown, ws.HasVoteCounts);
            cell.Votes.Text = votes.CompactText;
            ToolTipService.SetToolTip(cell.Votes, votes.FullText);
            cell.Specs.Text = Specs(ws);
            ToolTipService.SetToolTip(cell.Specs, cell.Specs.Text);
            cell.Size.Text = FormatFileSize(ws.FileSizeBytes).Replace(".0 ", " ");
            var traits = TraitLabels(ws);
            cell.Trait.Text = traits.FirstOrDefault() ?? "";
            cell.Trait.Foreground = ws.IsCustomizable ? _dotExactBrush : _textSecondaryBrush;
            ToolTipService.SetToolTip(cell.Trait, traits.Length > 0 ? string.Join(" · ", traits) : null);
            cell.Basis.Text = "●  " + MatchLabel(ranked);
            cell.Basis.Foreground = ranked.HasTitleConflict ? _dotConflictBrush :
                ranked.IsExactIdMatch || ranked.IsCreatorMatched ? _dotExactBrush : _dotPendingBrush;
            _coordinator.TryGetCachedPreviewBytes(ws.Id, out var bytes);
            string url = WorkshopSubscriptions.BuildResizedPreviewUrl(ws.PreviewUrl, 448, 252);
            AttachImageToSlot(cell.Cover, $"{item.Key}:{ws.Id}:{ws.UpdatedUnix}", bytes,
                string.IsNullOrEmpty(url) ? ws.PreviewUrl : url, false, ctrl.Cells.Count == 1 ? 320 : 448, cacheWorkshopId: ws.Id);
            cell.CancelLookup();
            cell.Author.Text = string.IsNullOrWhiteSpace(ws.CreatorName) ? "—" : ws.CreatorName.Trim();
            ToolTipService.SetToolTip(cell.Author, cell.Author.Text);
        }
        UpdateAuthorRequests(ctrl);
    }

    private void UpdateAuthorRequests(RowController ctrl)
    {
        if (_isClosed || ctrl.BoundItem is not { } item) return;
        foreach (var cell in ctrl.Cells)
        {
            if (!ctrl.InViewport)
            {
                cell.CancelLookup();
                continue;
            }
            if (cell.Lookup is not null || cell.Index < 0 || cell.Index >= item.Candidates.Count) continue;
            var ws = item.Candidates[cell.Index].Item;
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
        else if (ctrl.Summary is { } summary)
        {
            int selected = FindSingleSelectedCandidateIndex(item);
            summary.Text = selected < 0 ? UiText.Format($"{item.Candidates.Count} 个候选") : UiText.Format($"已选第 {selected + 1} 项");
        }
        foreach (var cell in ctrl.Cells)
        {
            if (cell.Index < 0 || cell.Index >= item.Candidates.Count) continue;
            var ws = item.Candidates[cell.Index].Item;
            var availability = Availability(item, ws);
            bool selected = IsCandidateSelected(item, ws.Id);
            var button = cell.Select;
            bool owned = availability is CandidateAvailability.Owned or CandidateAvailability.Subscribed;
            cell.Status.Visibility = owned ? Visibility.Visible : Visibility.Collapsed;
            button.Visibility = owned ? Visibility.Collapsed : Visibility.Visible;
            if (owned)
                cell.Status.Text = availability == CandidateAvailability.Owned ? UiText.Get("✓ 已拥有") : UiText.Get("✓ 已订阅");
            button.Content = availability switch
            {
                CandidateAvailability.FilteredOut => UiText.Get("不符合筛选条件"),
                _ when selected => UiText.Get("✓ 已选订阅"),
                _ => ctrl.Cells.Count == 1 ? UiText.Get("订阅壁纸") : UiText.Get("选择订阅")
            };
            button.IsEnabled = availability == CandidateAvailability.Available;
            button.Style = (Style)Application.Current.Resources[selected && button.IsEnabled ? "AccentButtonStyle" : "DefaultButtonStyle"];
            cell.Frame.BorderBrush = selected ? _tabAccentLineBrush : _transparentBrush;
            AutomationProperties.SetName(button, $"{cell.Index + 1}. {ws.Title}, {cell.Specs.Text}, {cell.Size.Text}, {button.Content}");
        }
    }

    private void ToggleSelection(BilibiliHarvestItem item, int index)
    {
        if (index < 0 || index >= item.Candidates.Count || _isClosed) return;
        var ws = item.Candidates[index].Item;
        if (Availability(item, ws) != CandidateAvailability.Available || !_coordinator.TryToggleCandidate(item, ws.Id)) return;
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
