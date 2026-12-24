using System.Numerics;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
    private readonly HashSet<QueueRow> _queueRows = [];
    private int _dockTransition;

    private async void AnimateQueueDrawer()
    {
        if (_isClosed) return;
        int transition = ++_dockTransition;
        QueueDrawerPanel.IsHitTestVisible = _queueExpanded;
        if (_queueExpanded)
        {
            QueueDrawerPanel.Visibility = Visibility.Visible;
            SlideIn(QueueDrawerPanel, 0, 12);
            return;
        }
        if (ThemeService.Active.Animations)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(QueueDrawerPanel, true);
            var visual = ElementCompositionPreview.GetElementVisual(QueueDrawerPanel);
            using var slide = visual.Compositor.CreateVector3KeyFrameAnimation();
            slide.Duration = TimeSpan.FromMilliseconds(110);
            slide.InsertKeyFrame(1, new Vector3(0, 9, 0));
            visual.StartAnimation("Translation", slide);
            await Task.Delay(slide.Duration);
            if (_isClosed || transition != _dockTransition || !Root.IsLoaded) return;
            visual.StopAnimation("Translation");
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
        }
        if (_isClosed) return;
        QueueDrawerPanel.Visibility = Visibility.Collapsed;
    }

    private sealed class QueueRow
    {
        public readonly Grid Root = new()
        {
            CornerRadius = new CornerRadius(6), ColumnSpacing = 10, Margin = new Thickness(0, 2, 10, 2),
            Padding = new Thickness(12, 4, 5, 4), BorderThickness = new Thickness(1)
        };
        public readonly FontIcon Signal = new() { FontSize = 14 };
        public readonly TextBlock Title = new() { FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis };
        public readonly TextBlock Size = new() { FontSize = 12, TextAlignment = TextAlignment.Right };
        public readonly ProgressBar Bar = new() { Maximum = 100 };
        public readonly TextBlock State = new() { FontSize = 12, FontWeight = FontWeights.SemiBold };
        public readonly Button Action = new();
        public readonly Button Remove = new();
        public QueueEntry? Entry;
        public QueueItemState? LastState;
        public bool LastStalled;
        public string? LastErrorCode;
        public int LastPercent = -1;
        public ulong LastTotal;

        public void Add(FrameworkElement control, GridLength width)
        {
            Grid.SetColumn(control, Root.ColumnDefinitions.Count);
            Root.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
            control.VerticalAlignment = VerticalAlignment.Center;
            Root.Children.Add(control);
        }
    }

    // The repeater owns realization. Polls touch only mounted rows and leave focus and scroll position intact.
    private sealed class QueueRowFactory(WorkshopBrowserWindow owner) : IElementFactory
    {
        private readonly Stack<QueueRow> _spares = new();

        public UIElement GetElement(ElementFactoryGetArgs args)
        {
            var row = _spares.TryPop(out var spare) ? spare : owner.CreateQueueRow();
            row.Entry = (QueueEntry)args.Data;
            row.Title.Text = row.Entry.Title;
            row.LastState = null;
            owner._queueRows.Add(row);
            owner.UpdateQueueRow(row);
            return row.Root;
        }

        public void RecycleElement(ElementFactoryRecycleArgs args)
        {
            if (args.Element is not Grid { Tag: QueueRow row }) return;
            owner._queueRows.Remove(row);
            row.Bar.IsIndeterminate = false;
            row.Entry = null;
            if (!owner._isClosed && _spares.Count < 10) _spares.Push(row);
        }
    }

    private QueueRow CreateQueueRow()
    {
        var row = new QueueRow();
        row.Root.Tag = row;
        row.Root.Background = _panelSubtleBrush;
        row.Root.BorderBrush = _borderHairlineBrush;
        row.Title.Foreground = _textPrimaryBrush;
        row.Size.Foreground = _textSecondaryBrush;
        row.Bar.Background = _borderHairlineBrush;
        row.Action.Style = row.Remove.Style = (Style)Root.Resources["WsCompactIconButtonStyle"];
        row.Remove.Content = new FontIcon { Glyph = "\uE711", FontSize = 11 };
        NameAction(row.Remove, UiText.Get("移除"));
        row.Add(row.Signal, GridLength.Auto);
        row.Add(row.Title, new GridLength(3, GridUnitType.Star));
        row.Add(row.Size, new GridLength(80));
        row.Add(row.Bar, new GridLength(1, GridUnitType.Star));
        row.Add(row.State, new GridLength(122));
        row.Add(row.Action, GridLength.Auto);
        row.Add(row.Remove, GridLength.Auto);
        row.Root.Loaded += (_, _) =>
        {
            if (!_isClosed) UpdateQueueRow(row);
        };
        row.Action.Click += (_, _) =>
        {
            if (_isClosed || row.Entry is not { } entry) return;
            if (entry.State == QueueItemState.Failed || entry.IsStalled)
            {
                entry.State = QueueItemState.Queued;
                entry.IsStalled = false;
                entry.ErrorCode = null;
                entry.ErrorText = null;
                entry.LastProgressUtc = DateTimeOffset.UtcNow;
                _ = ProcessPendingQueueAsync();
            }
            else if (entry.State == QueueItemState.Queued && _queueEntries.IndexOf(entry) is int index && index > 0)
                _queueEntries.Move(index, index - 1);
            RenderQueueList();
        };
        row.Remove.Click += (_, _) =>
        {
            if (_isClosed || row.Entry is not { } entry) return;
            _queueIdIndex.Remove(entry.Id);
            _queueEntries.Remove(entry);
            RenderQueueList();
            RefreshRealizedCardStates();
        };
        return row;
    }

    private void UpdateQueueRow(QueueRow row)
    {
        if (row.Entry is not { } entry) return;
        int pct = (int)Math.Round(entry.ProgressPercent);
        bool failed = entry.State == QueueItemState.Failed;
        bool stalled = entry.IsStalled && !failed;
        row.Action.IsEnabled = failed || stalled || (entry.State == QueueItemState.Queued && _queueEntries.Count > 0 && _queueEntries[0] != entry);
        string? rowErrorKey = entry.ErrorCode;
        if (row.LastState == entry.State && row.LastStalled == stalled && row.LastErrorCode == rowErrorKey
            && row.LastPercent == pct && row.LastTotal == entry.BytesTotal)
            return;

        if (row.LastState != entry.State || row.LastStalled != stalled || row.LastErrorCode != rowErrorKey)
        {
            var (glyph, tint) = stalled
                ? ("\uE7BA", _warnAmberBrush)
                : entry.State switch
                {
                    QueueItemState.Queued => ("\uE823", _textSecondaryBrush),
                    QueueItemState.Subscribing => ("\uE898", _accentBrush),
                    QueueItemState.Downloading => ("\uE896", _infoBlueBrush),
                    QueueItemState.Pending => ("\uE823", _warnAmberBrush),
                    QueueItemState.Installed => ("\uE73E", _safeGreenBrush),
                    _ => ("\uE783", _dangerRedBrush)
                };
            row.Signal.Glyph = glyph;
            row.Signal.Foreground = row.State.Foreground = row.Bar.Foreground = tint;
            row.Action.Content = new FontIcon { Glyph = (failed || stalled) ? "\uE72C" : "\uE74A", FontSize = 12 };
            NameAction(row.Action, (failed || stalled) ? UiText.Get("重试") : UiText.Get("上移"));
            ToolTipService.SetToolTip(row.State, entry.ErrorText ?? "");
        }

        row.State.Text = stalled
            ? (rowErrorKey is { Length: > 0 } sc ? UiText.Format($"等待 · {sc}") : UiText.Get("等待响应"))
            : entry.State switch
            {
                QueueItemState.Queued => UiText.Get("排队中"),
                QueueItemState.Subscribing => UiText.Get("提交订阅"),
                QueueItemState.Downloading => entry.BytesTotal > 0 ? UiText.Format($"下载中 {pct}%") : UiText.Get("正在下载"),
                QueueItemState.Pending => UiText.Get("等待下载"),
                QueueItemState.Installed => UiText.Get("已入库"),
                _ => rowErrorKey is { Length: > 0 } fc ? UiText.Format($"失败 · {fc}") : UiText.Get("失败")
            };
        long bytes = entry.BytesTotal is > 0 and <= long.MaxValue ? (long)entry.BytesTotal : entry.EstimatedBytes;
        row.Size.Text = bytes > 0 ? WallpaperDiskSize.FormatCompact(bytes) : "—";
        row.Bar.IsIndeterminate = !stalled && (entry.State == QueueItemState.Subscribing
            || (entry.State == QueueItemState.Downloading && entry.BytesTotal == 0));
        row.Bar.Value = entry.State == QueueItemState.Installed ? 100 : entry.ProgressPercent;
        row.LastState = entry.State;
        row.LastStalled = stalled;
        row.LastErrorCode = rowErrorKey;
        row.LastPercent = pct;
        row.LastTotal = entry.BytesTotal;
    }
}
