using System.Numerics;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using WallArchivist.Services;
using Windows.System;
using static WallArchivist.Services.BilibiliCompareViewModel;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    // Rank is for display only. Order maps every interaction back to the original pool.
    private sealed class CandidatePage
    {
        public int[] Order = [];
        public int Slots, Start, Wheel;
        public long LastWheel;
        public bool Excluded;
        public CandidateEvaluation? Evaluation;
        public required Grid Cards, Pager, Empty;
        public Button? Compare;
        public required Button Previous, Next, Reset, Reveal, Hide;
        public required TextBlock Range, Reason;
        public required FontIcon Lock;

        public void Clear()
        {
            Order = [];
            Evaluation = null;
            Wheel = Start = 0;
            LastWheel = 0;
            Excluded = false;
        }
    }

    private CandidatePage CreatePage(RowController ctrl, Grid cards, Grid host, int column, int span)
    {
        var pager = Columns(4, -1, 0, -1);
        Button Arrow(string glyph, string label, int delta)
        {
            var b = ActionButton("");
            b.Content = new FontIcon { Glyph = glyph, FontSize = 13 };
            b.Width = 34;
            AutomationProperties.SetName(b, label);
            b.Click += (_, _) => TurnPage(ctrl, delta);
            return b;
        }

        var previous = Arrow("\uE76B", UiText.Get("上一页"), -1);
        var next = Arrow("\uE76C", UiText.Get("下一页"), 1);
        var range = CreateSpecText(14, FontWeights.SemiBold);
        range.HorizontalAlignment = HorizontalAlignment.Center;
        Place(pager, previous, 0);
        Place(pager, range, 1);
        Place(pager, next, 2);
        var empty = new Grid { Background = _cardBrush };
        var message = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var heading = CreateSpecText(15, FontWeights.SemiBold);
        heading.Text = UiText.Get("没有符合条件的候选");
        heading.HorizontalAlignment = HorizontalAlignment.Center;
        var reason = Caption("", 13);
        reason.HorizontalAlignment = HorizontalAlignment.Center;
        var buttons = Columns(8, -1, -1);
        buttons.HorizontalAlignment = HorizontalAlignment.Center;
        var reveal = ActionButton("");
        var adjust = ActionButton(UiText.Get("调整筛选"));
        adjust.Click += (_, _) => OpenFilter();
        Place(buttons, reveal, 0);
        Place(buttons, adjust, 1);
        message.Children.Add(heading);
        message.Children.Add(reason);
        message.Children.Add(buttons);
        empty.Children.Add(message);
        Grid.SetColumnSpan(empty, span);
        Place(host, empty, column);
        var hide = ActionButton(UiText.Get("收起被筛选项"));
        void ShowExcluded(bool show)
        {
            if (ctrl.BoundItem is not { } item) return;
            if (show) _showExcluded.Add(item.Key);
            else _showExcluded.Remove(item.Key);
            BindComparison(ctrl, item);
            UpdateSelection(ctrl, item);
        }
        reveal.Click += (_, _) => ShowExcluded(true);
        hide.Click += (_, _) => ShowExcluded(false);
        var reset = ActionButton(UiText.Get("恢复自动"));
        reset.Padding = new Thickness(4, 0, 4, 0);
        reset.Click += (_, _) =>
        {
            if (ctrl.BoundItem is not { } item || _isScanning || _isExecuting) return;
            _undoSnapshot = null;
            _coordinator.ResetItemToAuto(item);
            _activeCandidateIndex.TryRemove(item.Key, out _);
            BindComparison(ctrl, item, CandidateBindMode.CacheOnly);
            UpdateSelection(ctrl, item);
            UpdateFooterSummary();
            PersistCheckpointNowIfIdle();
        };
        return ctrl.Page = new CandidatePage
        {
            Cards = cards, Pager = pager, Previous = previous, Next = next, Range = range, Reset = reset,
            Lock = new FontIcon { Glyph = "\uE72E", FontSize = 12 }, Empty = empty, Reason = reason,
            Reveal = reveal, Hide = hide, Slots = 1
        };
    }

    private Grid SelectionSummary(RowController ctrl, CandidatePage page)
    {
        var line = Columns(4, -1, 0, -1);
        line.Height = 30;
        ctrl.Summary = Caption("", 12.5);
        Place(line, page.Lock, 0);
        Place(line, ctrl.Summary, 1);
        Place(line, page.Reset, 2);
        return line;
    }

    private void PreparePage(RowController ctrl, BilibiliHarvestItem item)
    {
        var page = ctrl.Page!;
        var evaluation = page.Evaluation = IsRanked(item) ? _coordinator.EvaluateItem(item) : null;
        bool empty = evaluation is { Eligible.Length: 0 };
        page.Excluded = empty && _showExcluded.Contains(item.Key);
        if (empty)
        {
            var excluded = evaluation!.Excluded;
            page.Reason.Text = excluded.GroupBy(c => c.PrimaryReason).MaxBy(g => g.Count())?.First().SummaryText ?? "";
            page.Reveal.Content = UiText.Format($"查看被筛选的 {excluded.Length} 项");
        }
        page.Empty.Visibility = empty && !page.Excluded ? Visibility.Visible : Visibility.Collapsed;
        page.Hide.Visibility = page.Excluded ? Visibility.Visible : Visibility.Collapsed;
        if (page.Compare is { } compare)
        {
            compare.Visibility = page.Excluded ? Visibility.Collapsed : Visibility.Visible;
            compare.IsEnabled = !empty;
        }
        page.Cards.Visibility = page.Empty.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (evaluation is null) page.Order = Enumerable.Range(0, item.Candidates.Count).ToArray();
        else
        {
            IEnumerable<RankedCandidateResult> ranked = page.Excluded
                ? evaluation.Excluded.Select(e => e.Candidate)
                : evaluation.Eligible.Take(Preferences.DisplayLimit);
            page.Order = ranked.Select(c => PoolIndex(item, c.Item.Id)).Where(i => i >= 0).ToArray();
        }
    }

    private void UpdatePageRange(CandidatePage page, BilibiliHarvestItem item)
    {
        int rank = Array.IndexOf(page.Order, GetActiveCandidateIndex(item));
        page.Start = Math.Max(0, rank) / page.Slots * page.Slots;
        if (rank < 0 && page.Order.Length > 0) _activeCandidateIndex[item.Key] = page.Order[0];
        int total = page.Order.Length;
        page.Pager.Visibility = total > page.Slots ? Visibility.Visible : Visibility.Collapsed;
        page.Range.Text = FormatCandidatePageRange(page.Start, page.Slots, total);
        page.Previous.IsEnabled = page.Start > 0;
        page.Next.IsEnabled = page.Start + page.Slots < total;
    }

    private static int PoolIndex(BilibiliHarvestItem item, ulong id)
    {
        for (int i = 0; i < item.Candidates.Count; i++)
            if (item.Candidates[i].Item.Id == id) return i;
        return -1;
    }

    private void OnCandidateWheel(RowController ctrl, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(null).Properties;
        bool horizontal = point.IsHorizontalMouseWheel;
        bool shiftDown = e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift);
        if (!horizontal && !shiftDown) return;
        if (ctrl.Page is not { } page || page.Order.Length <= page.Slots) return;
        e.Handled = true;
        int delta = horizontal ? point.MouseWheelDelta : -point.MouseWheelDelta;
        long now = Environment.TickCount64;
        if (now - page.LastWheel > 250 || Math.Sign(page.Wheel) != Math.Sign(delta)) page.Wheel = 0;
        page.LastWheel = now;
        page.Wheel += delta;
        if (Math.Abs(page.Wheel) < 120) return;
        TurnPage(ctrl, Math.Sign(page.Wheel));
        page.Wheel = 0;
    }

    private void TurnPage(RowController ctrl, int direction)
    {
        if (ctrl.Page is { } page) MovePageFocus(ctrl, page.Start + direction * page.Slots, focus: false);
    }

    private void MovePageFocus(RowController ctrl, int rank, bool focus = true)
    {
        if (ctrl.BoundItem is not { } item || ctrl.Page is not { } page || rank < 0 || rank >= page.Order.Length) return;
        int old = page.Start;
        _activeCandidateIndex[item.Key] = page.Order[rank];
        if (rank < old || rank >= old + page.Slots)
        {
            BindPageCells(ctrl, item, CandidateBindMode.AllowVisibleFetch);
            UpdateSelection(ctrl, item);
            if (ThemeService.Active.Animations) AnimatePage(page.Cards, rank > old);
        }
        if (focus && rank >= page.Start && rank - page.Start < page.Slots) FocusCandidate(ctrl, rank - page.Start);
    }

    private static void AnimatePage(Grid cards, bool forward)
    {
        var visual = ElementCompositionPreview.GetElementVisual(cards);
        ElementCompositionPreview.SetIsTranslationEnabled(cards, true);
        var slide = visual.Compositor.CreateVector3KeyFrameAnimation();
        slide.Duration = TimeSpan.FromMilliseconds(150);
        slide.InsertKeyFrame(0, new Vector3(forward ? 16 : -16, 0, 0));
        slide.InsertKeyFrame(1, Vector3.Zero);
        var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
        fade.Duration = slide.Duration;
        fade.InsertKeyFrame(0, 0.64f);
        fade.InsertKeyFrame(1, 1);
        visual.StartAnimation("Translation", slide);
        visual.StartAnimation("Opacity", fade);
    }
}
