using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using static WallArchivist.Services.BilibiliCompareViewModel;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    private bool _isSpaceDrawerOpen;
    private int _drawerLastRemoveCount;
    private TextBlock _drawerTitle = null!;
    private TextBlock _drawerSubtotal = null!;
    private StackPanel _drawerListHost = null!;
    private ScrollViewer _drawerScroll = null!;
    private Grid _drawerUndoBar = null!;
    private readonly List<ImageSlot> _drawerThumbs = [];

    private void InitializeSpaceDrawer()
    {
        var layout = new Grid { RowSpacing = 10 };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _drawerTitle = new TextBlock { FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = _textPrimaryBrush, VerticalAlignment = VerticalAlignment.Center };
        var closeBtn = new Button
        {
            Content = new FontIcon { Glyph = "\uE711", FontSize = 11.5 },
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6)
        };
        closeBtn.Click += (_, _) => CloseSpaceDrawer();
        Grid.SetColumn(closeBtn, 1);
        header.Children.Add(_drawerTitle);
        header.Children.Add(closeBtn);
        Grid.SetRow(header, 0);
        layout.Children.Add(header);

        _drawerSubtotal = new TextBlock { FontSize = 12.5, Foreground = _textSecondaryBrush };
        Grid.SetRow(_drawerSubtotal, 1);
        layout.Children.Add(_drawerSubtotal);

        _drawerListHost = new StackPanel { Spacing = 6 };
        _drawerScroll = new ScrollViewer
        {
            Content = _drawerListHost,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetRow(_drawerScroll, 2);
        layout.Children.Add(_drawerScroll);

        _drawerUndoBar = new Grid { ColumnSpacing = 8, Visibility = Visibility.Collapsed };
        _drawerUndoBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _drawerUndoBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _drawerUndoBar.Children.Add(new TextBlock { Text = UiText.Get("已取消选择"), FontSize = 12.5, Foreground = _textSecondaryBrush, VerticalAlignment = VerticalAlignment.Center });
        var undoBtn = new Button { Content = UiText.Get("撤销"), Height = 28, CornerRadius = new CornerRadius(6) };
        undoBtn.Click += (_, _) =>
        {
            int count = Math.Max(1, _drawerLastRemoveCount);
            _drawerLastRemoveCount = 0;
            int undone = 0;
            for (int i = 0; i < count; i++)
            {
                if (_coordinator.UndoLastOperation().Succeeded)
                    undone++;
            }
            _drawerUndoBar.Visibility = Visibility.Collapsed;
            if (undone > 0)
            {
                UiSoundService.Shared.Play(UiSoundCue.SoftBack);
                RefreshAllViews(preserveSelection: true);
                PersistCheckpointNowIfIdle();
            }
        };
        Grid.SetColumn(undoBtn, 1);
        _drawerUndoBar.Children.Add(undoBtn);
        Grid.SetRow(_drawerUndoBar, 3);
        layout.Children.Add(_drawerUndoBar);

        SpaceDrawerPanel.Child = layout;
        UpdateSpaceDrawerBounds();
    }

    private void UpdateSpaceDrawerBounds()
    {
        double w = Math.Clamp(Math.Min(760, _currentMetrics.WorkspaceWidth + _currentMetrics.RailWidth), 360, 760);
        double maxH = Math.Clamp(_currentMetrics.BodyHeight * 0.65, 220, 560);
        SpaceDrawerPanel.Width = w;
        SpaceDrawerPanel.MaxHeight = maxH;
        _drawerScroll.MaxHeight = Math.Max(120, maxH - 120);
    }

    private void ToggleSpaceDrawer()
    {
        if (_isSpaceDrawerOpen) CloseSpaceDrawer();
        else OpenSpaceDrawer();
    }

    private void OpenSpaceDrawer()
    {
        CloseInspector();
        _isSpaceDrawerOpen = true;
        _drawerLastRemoveCount = 0;
        _drawerUndoBar.Visibility = Visibility.Collapsed;
        SpaceDrawerHost.Visibility = Visibility.Visible;
        UpdateSpaceDrawerBounds();
        RefreshSpaceDrawerItems();
        UpdateExecutionBar();
    }

    private void CloseSpaceDrawer()
    {
        if (!_isSpaceDrawerOpen) return;
        _isSpaceDrawerOpen = false;
        _drawerLastRemoveCount = 0;
        SpaceDrawerHost.Visibility = Visibility.Collapsed;
        ClearDrawerThumbs();
        UpdateExecutionBar();
    }

    private void SpaceDrawerBackdrop_Tapped(object sender, TappedRoutedEventArgs e) => CloseSpaceDrawer();

    private void ClearDrawerThumbs()
    {
        foreach (var t in _drawerThumbs) t.ClearAll();
        _drawerThumbs.Clear();
    }

    private void RefreshSpaceDrawerItems()
    {
        ClearDrawerThumbs();
        _drawerListHost.Children.Clear();
        var exec = _coordinator.GetExecutionSummary();
        var sp = exec.SpaceSummary;
        _drawerTitle.Text = $"{UiText.Get("待订阅的壁纸")}  ({exec.PendingSubscriptionCount})";
        _drawerSubtotal.Text = sp.HasUnknownSizes
            ? UiText.Format($"至少 {FormatFileSize(sp.KnownTotalBytes)}") + " · " + UiText.Format($"{sp.UnknownSizeCount}项大小未知") + " · " + UiText.Get("按体积从大到小")
            : UiText.Format($"共 {FormatFileSize(sp.KnownTotalBytes)}") + " · " + UiText.Get("按体积从大到小");

        if (sp.ItemsLargestFirst.Length == 0)
        {
            _drawerListHost.Children.Add(new TextBlock
            {
                Text = UiText.Get("没有待执行操作"),
                FontSize = 13,
                Foreground = _textSecondaryBrush,
                Margin = new Thickness(0, 16, 0, 16),
                HorizontalAlignment = HorizontalAlignment.Center
            });
            return;
        }

        var thumbTarget = new DecodeTarget(96, 60, PreviewPurpose.WorkshopList);
        foreach (var entry in sp.ItemsLargestFirst)
        {
            var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(6, 5, 6, 5) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var slot = CreateImageSlot(cornerRadius: 5);
            slot.Frame.Width = 64;
            slot.Frame.Height = 40;
            slot.Image.Stretch = Stretch.UniformToFill;
            _coordinator.TryGetCachedPreviewBytes(entry.WorkshopId, out var bytes);
            string url = WorkshopSubscriptions.BuildCardPreviewUrl(entry.PreviewUrl, 256);
            BindImageSlot(slot, false, entry.WorkshopId.ToString(), 0, string.IsNullOrEmpty(url) ? entry.PreviewUrl : url, bytes, thumbTarget);
            _drawerThumbs.Add(slot);

            var info = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock { Text = entry.Title, FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = _textPrimaryBrush, TextTrimming = TextTrimming.CharacterEllipsis });
            string typeLabel = LocalizeWallpaperType(entry.NormalizedType);
            string srcNote = entry.SourceCount > 1 ? $" · ×{entry.SourceCount}" : "";
            info.Children.Add(new TextBlock { Text = $"{typeLabel} · {NormalizeResolution(entry.Resolution)}{srcNote}", FontSize = 11.5, Foreground = _textSecondaryBrush });

            var szText = new TextBlock
            {
                Text = entry.IsSizeKnown ? FormatFileSize(entry.FileSizeBytes) : UiText.Get("未知"),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = entry.IsSizeKnown ? _textPrimaryBrush : _dotPendingBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
            Typography.SetNumeralAlignment(szText, FontNumeralAlignment.Tabular);

            var locBtn = new Button { Content = UiText.Get("定位"), Height = 28, Padding = new Thickness(10, 0, 10, 0), CornerRadius = new CornerRadius(6), FontSize = 12 };
            var captured = entry;
            locBtn.Click += (_, _) => LocateFromDrawer(locBtn, captured);

            var rmBtn = new Button
            {
                Content = new FontIcon { Glyph = "\uE711", FontSize = 11 },
                Width = 28,
                Height = 28,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(6)
            };
            ToolTipService.SetToolTip(rmBtn, UiText.Get("取消这项订阅计划"));
            rmBtn.Click += (_, _) => RemoveFromDrawer(captured);

            Grid.SetColumn(info, 1); Grid.SetColumn(szText, 2); Grid.SetColumn(locBtn, 3); Grid.SetColumn(rmBtn, 4);
            row.Children.Add(slot.Frame); row.Children.Add(info); row.Children.Add(szText); row.Children.Add(locBtn); row.Children.Add(rmBtn);

            _drawerListHost.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(8),
                Background = _cardBrush,
                BorderBrush = _borderHairlineBrush,
                BorderThickness = new Thickness(1),
                Child = row
            });
        }
    }

    private void LocateFromDrawer(FrameworkElement anchor, PendingSubscriptionEntry entry)
    {
        if (entry.Sources.Length == 0) return;
        if (entry.Sources.Length == 1)
        {
            JumpToSource(entry.Sources[0], entry.WorkshopId);
            return;
        }
        var menu = UiFlyouts.CreateMenu();
        foreach (var src in entry.Sources)
        {
            var mi = new MenuFlyoutItem { Text = src.VideoTitle };
            var captured = src;
            mi.Click += (_, _) => JumpToSource(captured, entry.WorkshopId);
            menu.Items.Add(mi);
        }
        menu.ShowAt(anchor);
    }

    private void JumpToSource(PendingSubscriptionSource source, ulong workshopId)
    {
        CloseSpaceDrawer();
        _railSearchQuery = "";
        RailSearchBox.Text = "";
        _activeTab = source.Tab;
        _userSwitchedTab = true;
        UpdateBucketVisuals();
        RebuildCurrentBucketList(preserveSelection: false);
        int idx = Array.FindIndex(_currentBucketItems, i => string.Equals(i.Key, source.ItemKey, StringComparison.Ordinal));
        if (idx >= 0)
            SelectWheelIndex(idx, animate: true);
        TriggerCardHighlightPulse(workshopId);
    }

    private void RemoveFromDrawer(PendingSubscriptionEntry entry)
    {
        // Deselect from every linked source while strictly preserving CleanupIntent!
        int removed = 0;
        foreach (var src in entry.Sources)
        {
            var res = src.EntryId is { Length: > 0 }
                ? _coordinator.SelectCompilationVersion(src.ItemKey, src.EntryId, null)
                : _coordinator.DeselectCandidate(src.ItemKey, entry.WorkshopId);
            if (res.Succeeded) removed++;
        }
        if (removed == 0) return;
        _drawerLastRemoveCount = removed;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _drawerUndoBar.Visibility = Visibility.Visible;
        RefreshVisibleWheelStates();
        if (CurrentItem is { } cur) BindWorkspaceForItem(cur);
        UpdateExecutionBar();
        RefreshSpaceDrawerItems();
        PersistCheckpointNowIfIdle();
    }
}
