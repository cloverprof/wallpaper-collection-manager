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
    // Continuous unified candidate presentation order (eligible first, excluded right behind — NEVER hidden or DisplayLimit-capped).
    private sealed class CandidatePage
    {
        public int[] Order = [];
        public int Slots = 3, Start, Wheel;
        public long LastWheel;
        public BilibiliComparisonPlan? Plan;
        public required Grid Cards, Pager;
        public required Button Previous, Next, Reset, Compare, JumpSelected;
        public required TextBlock Range, EligibilityLabel;
        public required FontIcon Lock;

        public void Clear()
        {
            Order = [];
            Plan = null;
            Wheel = Start = 0;
            LastWheel = 0;
        }
    }

    private CandidatePage CreatePage(RowController ctrl, Grid cards)
    {
        var pager = Columns(3, -1, -1, -1);
        Button Arrow(string glyph, string label, int delta)
        {
            var b = new Button
            {
                Content = new FontIcon { Glyph = glyph, FontSize = 11 },
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(5),
                Background = _transparentBrush,
                BorderThickness = new Thickness(0)
            };
            AutomationProperties.SetName(b, label);
            b.Click += (_, _) => TurnPage(ctrl, delta);
            return b;
        }

        var previous = Arrow("\uE76B", UiText.Get("上一页"), -1);
        var next = Arrow("\uE76C", UiText.Get("下一页"), 1);
        var range = CreateSpecText(12, FontWeights.SemiBold);
        range.Foreground = _textSecondaryBrush;
        range.VerticalAlignment = VerticalAlignment.Center;
        SetTabular(range);
        Place(pager, previous, 0);
        Place(pager, range, 1);
        Place(pager, next, 2);

        var eligibilityLabel = Caption("", 12);
        eligibilityLabel.VerticalAlignment = VerticalAlignment.Center;

        var jumpSelected = new Button
        {
            Height = 22,
            Padding = new Thickness(7, 0, 7, 0),
            CornerRadius = new CornerRadius(11),
            FontSize = 11.5,
            Background = _selectedTintBrush,
            BorderThickness = new Thickness(0),
            Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center
        };
        jumpSelected.Click += (_, _) =>
        {
            if (ctrl.BoundItem is not { } item || ctrl.Page?.Plan is not { } plan || item.SelectedWorkshopIds.Count != 1)
                return;
            int rank = plan.FindDisplayRank(item.SelectedWorkshopIds[0]);
            if (rank >= 0) MovePageFocus(ctrl, rank, focus: true);
        };

        var compare = new Button
        {
            Content = UiText.Get("放大比较"),
            Height = 24,
            Padding = new Thickness(8, 0, 8, 0),
            FontSize = 12,
            CornerRadius = new CornerRadius(5),
            VerticalAlignment = VerticalAlignment.Center
        };
        compare.Click += (_, _) => _ = InspectRowAsync(ctrl);

        var reset = new Button
        {
            Content = UiText.Get("恢复自动"),
            Height = 22,
            Padding = new Thickness(6, 0, 6, 0),
            FontSize = 11.5,
            CornerRadius = new CornerRadius(5),
            Background = _transparentBrush,
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
        };
        reset.Click += (_, _) =>
        {
            if (ctrl.BoundItem is not { } item || _isScanning || _isExecuting) return;
            if (_lastSingleUndo is { } single && single.ItemKey == item.Key)
            {
                ExecuteUndo();
                return;
            }
            _undoSnapshot = null;
            _coordinator.ResetItemToAuto(item);
            _activeCandidateIndex.TryRemove(item.Key, out _);
            BindComparison(ctrl, item, CandidateBindMode.CacheOnly);
            UpdateSelection(ctrl, item);
            UpdateFooterSummary();
            TriggerImmediateViewportFetch();
            PersistCheckpointNowIfIdle();
        };

        return ctrl.Page = new CandidatePage
        {
            Cards = cards,
            Pager = pager,
            Previous = previous,
            Next = next,
            Range = range,
            Reset = reset,
            Compare = compare,
            JumpSelected = jumpSelected,
            EligibilityLabel = eligibilityLabel,
            Lock = new FontIcon { Glyph = "\uE72E", FontSize = 11, Foreground = _textSecondaryBrush }
        };
    }

    private Grid SelectionSummary(RowController ctrl, CandidatePage page)
    {
        var line = Columns(4, -1, 0, -1);
        line.Height = 22;
        ctrl.Summary = Caption("", 12);
        Place(line, page.Lock, 0);
        Place(line, ctrl.Summary, 1);
        Place(line, page.Reset, 2);
        return line;
    }

    private void PreparePage(RowController ctrl, BilibiliHarvestItem item)
    {
        var page = ctrl.Page!;
        var evaluation = IsRanked(item) ? _coordinator.EvaluateItem(item) : null;
        var plan = page.Plan = BilibiliComparisonPlan.Build(item, evaluation);
        page.Order = plan.Items.Select(p => p.PoolIndex).ToArray();

        if (plan.TotalCount == 0)
        {
            page.EligibilityLabel.Text = UiText.Get("暂无候选");
            page.Compare.IsEnabled = false;
        }
        else if (evaluation is null)
        {
            page.EligibilityLabel.Text = UiText.Format($"共 {plan.TotalCount} 项");
            page.Compare.IsEnabled = true;
        }
        else if (plan.ExcludedCount == 0)
        {
            page.EligibilityLabel.Text = UiText.Format($"{plan.EligibleCount} 项达标");
            page.Compare.IsEnabled = true;
        }
        else if (plan.EligibleCount == 0)
        {
            page.EligibilityLabel.Text = UiText.Format($"0 项达标 · {plan.ExcludedCount} 项未达标");
            page.Compare.IsEnabled = true;
        }
        else
        {
            page.EligibilityLabel.Text = UiText.Format($"{plan.EligibleCount} 项达标 · {plan.ExcludedCount} 项未达标");
            page.Compare.IsEnabled = true;
        }
    }

    private void UpdatePageRange(CandidatePage page, BilibiliHarvestItem item)
    {
        int activePoolIdx = GetActiveCandidateIndex(item);
        int rank = Array.IndexOf(page.Order, activePoolIdx);
        page.Start = Math.Max(0, rank) / Math.Max(1, page.Slots) * Math.Max(1, page.Slots);
        if (rank < 0 && page.Order.Length > 0)
            _activeCandidateIndex[item.Key] = page.Order[0];

        int total = page.Order.Length;
        page.Pager.Visibility = total > page.Slots ? Visibility.Visible : Visibility.Collapsed;
        page.Range.Text = FormatCandidatePageRange(page.Start, page.Slots, total);
        page.Previous.IsEnabled = page.Start > 0;
        page.Next.IsEnabled = page.Start + page.Slots < total;
        if (page.Plan is { } plan && plan.EligibleCount > 0 && plan.ExcludedCount > 0 && plan.FirstExcludedIndex >= 0)
        {
            bool allOnPageExcluded = page.Start >= plan.FirstExcludedIndex;
            page.EligibilityLabel.Text = allOnPageExcluded
                ? UiText.Format($"{plan.EligibleCount} 项达标 · {plan.ExcludedCount} 项未达标") + " · " + UiText.Get("未达标")
                : UiText.Format($"{plan.EligibleCount} 项达标 · {plan.ExcludedCount} 项未达标");
        }
        UpdatePageSelectedJump(page, item);
    }

    private static void UpdatePageSelectedJump(CandidatePage page, BilibiliHarvestItem item)
    {
        if (page.Plan is null || !item.ShouldSubscribe || item.SelectedWorkshopIds.Count != 1)
        {
            page.JumpSelected.Visibility = Visibility.Collapsed;
            return;
        }
        int selRank = page.Plan.FindDisplayRank(item.SelectedWorkshopIds[0]);
        bool offPage = selRank >= 0 && (selRank < page.Start || selRank >= page.Start + page.Slots);
        page.JumpSelected.Visibility = offPage ? Visibility.Visible : Visibility.Collapsed;
        if (offPage)
            page.JumpSelected.Content = UiText.Format($"已选第 {selRank + 1} 项");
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
        if (ctrl.Page is { } page)
            MovePageFocus(ctrl, page.Start + direction * page.Slots, focus: false);
    }

    private void MovePageFocus(RowController ctrl, int rank, bool focus = true)
    {
        if (ctrl.BoundItem is not { } item || ctrl.Page is not { } page || rank < 0 || rank >= page.Order.Length)
            return;
        int old = page.Start;
        RememberActiveCandidate(item, page.Order[rank]);
        if (rank < old || rank >= old + page.Slots)
        {
            BindPageCells(ctrl, item, CandidateBindMode.AllowVisibleFetch);
            UpdateSelection(ctrl, item);
            if (ThemeService.Active.Animations) AnimatePage(page.Cards, rank > old);
        }
        if (focus && rank >= page.Start && rank - page.Start < page.Slots)
            FocusCandidate(ctrl, rank - page.Start);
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
