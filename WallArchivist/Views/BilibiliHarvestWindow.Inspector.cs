using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Controls;
using WallArchivist.Services;
using Windows.System;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    private async Task InspectRowAsync(RowController ctrl, int position = -1)
    {
        if (ctrl.BoundItem is not { } item || _isDialogOpen || _isClosed) return;
        int index = position >= 0 && position < ctrl.Cells.Count ? ctrl.Cells[position].PoolIndex : GetActiveCandidateIndex(item);
        try
        {
            var plan = ctrl.Page?.Plan ?? BuildPlanForItem(item);
            await ShowComparisonInspectorAsync(item, plan, index);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!_isClosed) _options.ShowToast(UiText.Get("封面放大对比"), error.Message);
        }
    }

    private async Task ShowComparisonInspectorAsync(BilibiliHarvestItem item, BilibiliComparisonPlan plan, int indexInPool)
    {
        var pool = item.Candidates;
        var items = plan.Items;
        int count = items.Length;
        int active = count == 0 ? -1 : Math.Max(0, plan.FindDisplayRankByPoolIndex(indexInPool));
        int pinned = -1;
        double width = Math.Clamp(Root.ActualWidth - 128, 520, 1450);
        double height = Math.Min(width * 0.285, Math.Max(170, Root.ActualHeight - 390));
        var body = new StackPanel { Width = width, Spacing = 10 };
        var toolbar = Columns(12, 0, -1);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        var pin = ActionButton(UiText.Get("固定对照"));
        Place(toolbar, buttons, 0);
        Place(toolbar, pin, 1);
        if (count > 1) body.Children.Add(toolbar);

        var panes = Columns(10, 0, -1, 0);
        body.Children.Add(panes);
        var dialog = new ContentDialog
        {
            Title = UiText.Get("封面放大对比"),
            Content = body,
            MaxWidth = width + 72,
            RequestedTheme = Root.ActualTheme,
            CloseButtonText = UiText.Get("关闭")
        };
        dialog.Resources["ContentDialogMaxWidth"] = width + 72;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        var slots = new List<ImageSlot>();

        (StackPanel Panel, ImageSlot Image, TextBlock Title, TextBlock Detail) Pane(int column, string label)
        {
            var panel = new StackPanel { Spacing = 4 };
            var (frame, slot) = CreateCoverPairSlot(label, double.NaN, height, () => { });
            slot.Image.Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform;
            slots.Add(slot);
            var zoom = new ScrollViewer
            {
                Height = height,
                Content = frame,
                ZoomMode = ZoomMode.Enabled,
                MinZoomFactor = 1,
                MaxZoomFactor = 4,
                HorizontalScrollMode = ScrollMode.Enabled,
                VerticalScrollMode = ScrollMode.Enabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                VerticalScrollBarVisibility = ScrollBarVisibility.Hidden
            };
            zoom.SizeChanged += (_, e) =>
            {
                double targetWidth = e.NewSize.Width;
                if (targetWidth <= 0 || (!double.IsNaN(frame.Width) && Math.Abs(frame.Width - targetWidth) < 2.0))
                    return;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isClosed || lifetime.IsCancellationRequested) return;
                    if (double.IsNaN(frame.Width) || Math.Abs(frame.Width - targetWidth) >= 2.0)
                        frame.Width = targetWidth;
                });
            };
            frame.DoubleTapped += (_, e) =>
            {
                var point = e.GetPosition(frame);
                if (zoom.ZoomFactor > 1) zoom.ChangeView(0, 0, 1);
                else zoom.ChangeView(Math.Max(0, 2 * point.X - zoom.ActualWidth / 2),
                    Math.Max(0, 2 * point.Y - height / 2), 2);
                e.Handled = true;
            };
            ToolTipService.SetToolTip(frame, UiText.Get("双击放大或还原"));
            panel.Children.Add(zoom);
            var title = CreateSpecText(14, FontWeights.SemiBold);
            var detail = Caption();
            panel.Children.Add(title);
            panel.Children.Add(detail);
            Place(panes, panel, column);
            return (panel, slot, title, detail);
        }

        var source = Pane(0, UiText.Get("B站"));
        var reference = Pane(1, UiText.Get("已固定"));
        var current = Pane(2, UiText.Get("当前候选"));
        source.Title.Text = item.Video.Title;
        source.Detail.Text = item.Video.OwnerName;
        ToolTipService.SetToolTip(source.Title, source.Title.Text);
        _coordinator.TryGetDisplayCoverBytes(item.Video.CoverUrl, 1280, out var thumb);
        AttachImageToSlot(source.Image, item.Key, thumb, item.Video.CoverUrl, true,
            new DecodeTarget(1280, 1280, PreviewPurpose.InspectorTwoPane), lifetime.Token);

        void ShowCandidate((StackPanel Panel, ImageSlot Image, TextBlock Title, TextBlock Detail) pane, int index)
        {
            pane.Panel.Visibility = index < 0 ? Visibility.Collapsed : Visibility.Visible;
            if (index < 0)
            {
                pane.Image.CancelAndClear();
                return;
            }
            var pres = items[index];
            var candidate = pres.Candidate;
            var ws = candidate.Item;
            string tag = pres.IsEligible ? "" : " · " + pres.PrimaryExclusionText;
            pane.Title.Text = $"{index + 1}   {ws.Title}";
            pane.Detail.Text = $"{Specs(ws)}   ·   {BilibiliCompareViewModel.FormatFileSize(ws.FileSizeBytes)}   ·   {MatchLabel(candidate)}{tag}";
            ToolTipService.SetToolTip(pane.Title, pane.Title.Text);
            string updated = ws.UpdatedUnix > 0
                ? DateTimeOffset.FromUnixTimeSeconds(ws.UpdatedUnix).ToLocalTime().ToString("yyyy-MM-dd") : "—";
            string votes = BilibiliCompareViewModel.FormatVoteSummary(ws.VotesUp, ws.VotesDown, ws.HasVoteCounts).FullText;
            string traits = string.Join(" · ", TraitLabels(ws));
            ToolTipService.SetToolTip(pane.Detail, $"{pane.Detail.Text}\n{votes}   ·   {updated}\n{traits}".TrimEnd());
            _coordinator.TryGetCachedPreviewBytes(ws.Id, out var bytes);
            var target = BilibiliComparisonLayout.ResolveInspectorDecodeTarget(isThreePane: pinned >= 0);
            AttachImageToSlot(pane.Image, $"hd:{ws.Id}", bytes, ws.PreviewUrl, false, target, lifetime.Token);
        }

        int firstButton = -1;
        void Switch(int next)
        {
            if (next == pinned && pinned >= 0) pinned = active;
            active = next;
            panes.ColumnDefinitions[1].Width = pinned < 0 ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            if (count == 0) Grid.SetColumnSpan(source.Panel, 3);
            ShowCandidate(reference, pinned);
            ShowCandidate(current, active);
            pin.Content = pinned < 0 ? UiText.Get("固定对照") : UiText.Get("取消固定");
            if (active < 0) return;

            int start = Math.Clamp(active - 4, 0, Math.Max(0, count - 10));
            if (firstButton != start)
            {
                firstButton = start;
                buttons.Children.Clear();
                for (int i = start; i < Math.Min(start + 10, count); i++)
                {
                    int index = i;
                    var button = ActionButton((i + 1).ToString());
                    button.MinWidth = 36;
                    ToolTipService.SetToolTip(button, items[i].Candidate.Item.Title);
                    button.Click += (_, _) => Switch(index);
                    buttons.Children.Add(button);
                }
            }
            for (int i = 0; i < buttons.Children.Count; i++)
            {
                ((Button)buttons.Children[i]).Style = (Style)Application.Current.Resources[
                    i + start == active ? "AccentButtonStyle" : "DefaultButtonStyle"];
            }

            var pres = items[active];
            var decision = pres.Decision;
            dialog.PrimaryButtonText = decision.CanOverrideSoft
                ? UiText.Get("仍选此项并关闭")
                : UiText.Get("选择并关闭");
            dialog.IsPrimaryButtonEnabled = !decision.IsHardBlocked
                && BilibiliCompareViewModel.ResolveCardTemplate(item) is BilibiliCardTemplateKind.Comparison or BilibiliCardTemplateKind.Compilation;
        }

        pin.Click += (_, _) =>
        {
            if (pinned < 0)
            {
                pinned = active;
                Switch((active + 1) % count);
            }
            else
            {
                pinned = -1;
                Switch(active);
            }
        };
        dialog.PreviewKeyDown += (_, e) =>
        {
            int digit = e.Key == VirtualKey.Number0 ? 9 : (int)e.Key - (int)VirtualKey.Number1;
            if (digit >= 0 && digit < Math.Min(count, 10)) Switch(digit);
            else if (count > 1 && e.Key is VirtualKey.Left or VirtualKey.Right)
                Switch((active + count + (e.Key == VirtualKey.Left ? -1 : 1)) % count);
            else return;
            e.Handled = true;
        };

        try
        {
            Switch(active);
            if (await TryShowDialogAsync(dialog) == ContentDialogResult.Primary && active >= 0
                && ReferenceEquals(item.Candidates, pool))
            {
                var chosen = items[active];
                if (!chosen.Decision.IsHardBlocked && !item.SelectedWorkshopIds.Contains(chosen.WorkshopId))
                {
                    if (chosen.Decision.CanOverrideSoft)
                    {
                        if (_coordinator.TrySelectCandidateWithSoftOverride(item, chosen.WorkshopId, chosen.Decision.SoftReasons, out var undoItem)
                            && undoItem is not null)
                        {
                            PushSingleUndo(undoItem);
                        }
                    }
                    else
                    {
                        PushSingleUndo(BilibiliHarvestCoordinator.CaptureSingleItemSnapshot(item));
                        _coordinator.TryToggleCandidate(item, chosen.WorkshopId);
                    }
                    RememberActiveCandidate(item, chosen.PoolIndex);
                    foreach (var row in _realizedControllers)
                    {
                        if (ReferenceEquals(row.BoundItem, item))
                        {
                            if (row.Page is not null) MovePageFocus(row, active, focus: false);
                            UpdateSelection(row, item);
                        }
                    }
                    UpdateFooterSummary();
                    PersistCheckpointNowIfIdle();
                }
            }
        }
        finally
        {
            lifetime.Cancel();
            foreach (var slot in slots) slot.CancelAndClear();
        }
    }
}
