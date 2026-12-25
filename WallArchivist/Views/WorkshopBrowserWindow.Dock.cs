using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Classification;
using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
    private readonly HashSet<QueueRow> _queueRows = [];

    /// <summary>
    /// Compact 48 DIP 2-line queue item card designed for the 380 DIP Edge-style download popover:
    /// [36×36 thumbnail] [Title + Size / State + 3px ProgressBar] [Hover icons or inline "Apply" button]
    /// </summary>
    private sealed class QueueRow
    {
        public readonly Grid Root = new()
        {
            Height = 48,
            CornerRadius = new CornerRadius(7),
            ColumnSpacing = 8,
            Margin = new Thickness(0, 2, 0, 2),
            Padding = new Thickness(6, 5, 6, 5),
            BorderThickness = new Thickness(1)
        };
        public readonly Border ThumbBox = new()
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(5),
            VerticalAlignment = VerticalAlignment.Center
        };
        public readonly FontIcon ThumbFallback = new()
        {
            Glyph = "\uEB9F",
            FontSize = 14,
            Opacity = 0.65,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        public readonly Image ThumbImage = new()
        {
            Stretch = Stretch.UniformToFill
        };
        public readonly TextBlock Title = new()
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        public readonly TextBlock Size = new()
        {
            FontSize = 11,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        public readonly TextBlock State = new()
        {
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        public readonly ProgressBar Bar = new()
        {
            Maximum = 100,
            Height = 3,
            MinHeight = 3,
            CornerRadius = new CornerRadius(1.5),
            VerticalAlignment = VerticalAlignment.Center
        };
        public readonly StackPanel HoverActions = new()
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center
        };
        public readonly Button ApplyBtn = new()
        {
            Height = 24,
            MinHeight = 24,
            MinWidth = 0,
            Padding = new Thickness(8, 0, 8, 0),
            CornerRadius = new CornerRadius(5),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Visibility = Visibility.Collapsed
        };
        public readonly Button Action = new();
        public readonly Button Remove = new();

        public QueueEntry? Entry;
        public QueueItemState? LastState;
        public bool LastStalled;
        public string? LastErrorCode;
        public int LastPercent = -1;
        public ulong LastTotal;
        public bool LastHasLocalPath;
        public bool Hovered;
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
            row.ThumbImage.Source = row.Entry.StaticThumbnail;
            row.ThumbFallback.Visibility = row.Entry.StaticThumbnail is null ? Visibility.Visible : Visibility.Collapsed;
            row.LastState = null;
            row.Hovered = false;
            owner._queueRows.Add(row);
            owner.UpdateQueueRow(row);
            return row.Root;
        }

        public void RecycleElement(ElementFactoryRecycleArgs args)
        {
            if (args.Element is not Grid { Tag: QueueRow row }) return;
            owner._queueRows.Remove(row);
            row.Bar.IsIndeterminate = false;
            row.ThumbImage.Source = null;
            row.Entry = null;
            row.Hovered = false;
            if (!owner._isClosed && _spares.Count < 10) _spares.Push(row);
        }
    }

    private QueueRow CreateQueueRow()
    {
        var row = new QueueRow();
        row.Root.Tag = row;
        row.Root.Background = _panelSubtleBrush;
        row.Root.BorderBrush = _borderHairlineBrush;
        row.ThumbBox.Background = _coverFallbackBrush;
        row.ThumbFallback.Foreground = _textSecondaryBrush;
        row.ThumbBox.Child = new Grid { Children = { row.ThumbFallback, row.ThumbImage } };
        row.Title.Foreground = _textPrimaryBrush;
        row.Size.Foreground = _textSecondaryBrush;
        row.Bar.Background = _borderHairlineBrush;
        Typography.SetNumeralAlignment(row.Size, FontNumeralAlignment.Tabular);

        var microStyle = (Style)Root.Resources["WsMicroIconButtonStyle"];
        row.Action.Style = row.Remove.Style = microStyle;
        row.Action.Foreground = _textPrimaryBrush;
        row.Remove.Foreground = _textSecondaryBrush;
        row.Remove.Content = new FontIcon { Glyph = "\uE711", FontSize = 10 };
        NameAction(row.Remove, UiText.Get("移除"));

        row.ApplyBtn.Content = UiText.Get("设为壁纸");
        row.ApplyBtn.Background = _tabActiveBgBrush;
        row.ApplyBtn.Foreground = _accentBrush;
        row.ApplyBtn.BorderThickness = new Thickness(1);
        row.ApplyBtn.BorderBrush = _accentBrush;
        NameAction(row.ApplyBtn, UiText.Get("设为壁纸"));

        // Line 1: Title + Size
        var line1 = new Grid { ColumnSpacing = 6 };
        line1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line1.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line1.Children.Add(row.Title);
        Grid.SetColumn(row.Size, 1);
        line1.Children.Add(row.Size);

        // Line 2: State + 3px ProgressBar
        var line2 = new Grid { ColumnSpacing = 6 };
        line2.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line2.Children.Add(row.State);
        Grid.SetColumn(row.Bar, 1);
        line2.Children.Add(row.Bar);

        var centerStack = new StackPanel
        {
            Spacing = 3,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { line1, line2 }
        };

        row.HoverActions.Children.Add(row.ApplyBtn);
        row.HoverActions.Children.Add(row.Action);
        row.HoverActions.Children.Add(row.Remove);

        row.Root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Root.Children.Add(row.ThumbBox);
        Grid.SetColumn(centerStack, 1);
        row.Root.Children.Add(centerStack);
        Grid.SetColumn(row.HoverActions, 2);
        row.Root.Children.Add(row.HoverActions);

        row.Root.Loaded += (_, _) =>
        {
            if (!_isClosed) UpdateQueueRow(row);
        };
        row.Root.PointerEntered += (_, _) =>
        {
            row.Hovered = true;
            row.Root.Background = _cardHoverBrush;
            UpdateQueueRowActionVisibility(row);
        };
        row.Root.PointerExited += (_, _) =>
        {
            row.Hovered = false;
            row.Root.Background = _panelSubtleBrush;
            UpdateQueueRowActionVisibility(row);
        };
        row.ApplyBtn.Click += (_, _) =>
        {
            if (_isClosed || row.Entry is not { } entry) return;
            if (_options.ResolveLocalProjectPath?.Invoke(entry.Id) is { Length: > 0 } path)
                _options.SwitchWallpaper?.Invoke(path);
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
            {
                _queueEntries.Move(index, index - 1);
            }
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

    private void UpdateQueueRowActionVisibility(QueueRow row)
    {
        if (row.Entry is not { } entry) return;
        bool failedOrStalled = entry.State == QueueItemState.Failed || entry.IsStalled;
        bool canMoveUp = entry.State == QueueItemState.Queued && _queueEntries.Count > 0 && _queueEntries[0] != entry;
        bool installed = entry.State == QueueItemState.Installed;
        bool canApply = installed && _options.ResolveLocalProjectPath?.Invoke(entry.Id) is { Length: > 0 };

        row.ApplyBtn.Visibility = canApply ? Visibility.Visible : Visibility.Collapsed;
        row.Action.Visibility = (failedOrStalled || (row.Hovered && canMoveUp)) ? Visibility.Visible : Visibility.Collapsed;
        row.Action.IsEnabled = failedOrStalled || canMoveUp;
        row.Remove.Visibility = (row.Hovered || failedOrStalled || installed) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateQueueRow(QueueRow row)
    {
        if (row.Entry is not { } entry) return;
        int pct = (int)Math.Round(entry.ProgressPercent);
        bool failed = entry.State == QueueItemState.Failed;
        bool stalled = entry.IsStalled && !failed;
        bool hasLocalPath = entry.State == QueueItemState.Installed
            && _options.ResolveLocalProjectPath?.Invoke(entry.Id) is { Length: > 0 };

        if (entry.StaticThumbnail is null && TryGetStaticCardThumbnail(entry.Id) is { } lateThumb)
        {
            entry.StaticThumbnail = lateThumb;
            row.ThumbImage.Source = lateThumb;
            row.ThumbFallback.Visibility = Visibility.Collapsed;
        }

        string? rowErrorKey = entry.ErrorCode;
        UpdateQueueRowActionVisibility(row);

        if (row.LastState == entry.State && row.LastStalled == stalled && row.LastErrorCode == rowErrorKey
            && row.LastPercent == pct && row.LastTotal == entry.BytesTotal && row.LastHasLocalPath == hasLocalPath)
            return;

        if (row.LastState != entry.State || row.LastStalled != stalled || row.LastErrorCode != rowErrorKey)
        {
            var tint = stalled
                ? _warnAmberBrush
                : entry.State switch
                {
                    QueueItemState.Queued => _textSecondaryBrush,
                    QueueItemState.Subscribing => _accentBrush,
                    QueueItemState.Downloading => _infoBlueBrush,
                    QueueItemState.Pending => _warnAmberBrush,
                    QueueItemState.Installed => _safeGreenBrush,
                    _ => _dangerRedBrush
                };
            row.State.Foreground = row.Bar.Foreground = tint;
            row.Action.Content = new FontIcon { Glyph = (failed || stalled) ? "\uE72C" : "\uE74A", FontSize = 11 };
            NameAction(row.Action, (failed || stalled) ? UiText.Get("重试") : UiText.Get("上移"));
            ToolTipService.SetToolTip(row.State, entry.ErrorText ?? "");
            ToolTipService.SetToolTip(row.Title, entry.Title);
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

        bool showBar = entry.State is QueueItemState.Subscribing or QueueItemState.Downloading or QueueItemState.Pending;
        row.Bar.Visibility = showBar ? Visibility.Visible : Visibility.Collapsed;
        row.Bar.IsIndeterminate = !stalled && (entry.State == QueueItemState.Subscribing
            || (entry.State == QueueItemState.Downloading && entry.BytesTotal == 0));
        row.Bar.Value = entry.State == QueueItemState.Installed ? 100 : entry.ProgressPercent;

        row.LastState = entry.State;
        row.LastStalled = stalled;
        row.LastErrorCode = rowErrorKey;
        row.LastPercent = pct;
        row.LastTotal = entry.BytesTotal;
        row.LastHasLocalPath = hasLocalPath;
    }
}
