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
    private int _drawerActiveTab; // 0 = pending subscriptions, 1 = pending removals
    private long _drawerLastUndoOperationId;
    private TextBlock _drawerTitle = null!;
    private Button _drawerSubTabBtn = null!;
    private Border _drawerSubTabLine = null!;
    private TextBlock _drawerSubTabText = null!;
    private Button _drawerRemTabBtn = null!;
    private Border _drawerRemTabLine = null!;
    private TextBlock _drawerRemTabText = null!;
    private TextBlock _drawerSubtotal = null!;
    private StackPanel _drawerListHost = null!;
    private ScrollViewer _drawerScroll = null!;
    private Grid _drawerUndoBar = null!;
    private TextBlock _drawerUndoText = null!;
    private TextBlock _drawerFooterSummary = null!;
    private Button _drawerCancelBtn = null!;
    private Button _drawerExecuteBtn = null!;
    private readonly List<ImageSlot> _drawerThumbs = [];

    private void InitializeSpaceDrawer()
    {
        var layout = new Grid { RowSpacing = 10 };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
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
            Background = _transparentBrush,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(6)
        };
        closeBtn.Click += (_, _) => CloseSpaceDrawer();
        Grid.SetColumn(closeBtn, 1);
        header.Children.Add(_drawerTitle);
        header.Children.Add(closeBtn);
        Grid.SetRow(header, 0);
        layout.Children.Add(header);

        // 2-tab header (underline accent, zero pills)
        var tabRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        (_drawerSubTabBtn, _drawerSubTabLine, _drawerSubTabText) = CreateDrawerTabButton(() => SwitchDrawerTab(0));
        (_drawerRemTabBtn, _drawerRemTabLine, _drawerRemTabText) = CreateDrawerTabButton(() => SwitchDrawerTab(1));
        tabRow.Children.Add(_drawerSubTabBtn);
        tabRow.Children.Add(_drawerRemTabBtn);
        Grid.SetRow(tabRow, 1);
        layout.Children.Add(tabRow);

        _drawerSubtotal = new TextBlock { FontSize = 12.5, Foreground = _textSecondaryBrush };
        Grid.SetRow(_drawerSubtotal, 2);
        layout.Children.Add(_drawerSubtotal);

        _drawerListHost = new StackPanel { Spacing = 6 };
        _drawerScroll = new ScrollViewer
        {
            Content = _drawerListHost,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetRow(_drawerScroll, 3);
        layout.Children.Add(_drawerScroll);

        _drawerUndoBar = new Grid { ColumnSpacing = 8, Visibility = Visibility.Collapsed };
        _drawerUndoBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _drawerUndoBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _drawerUndoText = new TextBlock { Text = UiText.Get("已取消选择"), FontSize = 12.5, Foreground = _textSecondaryBrush, VerticalAlignment = VerticalAlignment.Center };
        _drawerUndoBar.Children.Add(_drawerUndoText);
        var undoBtn = new Button
        {
            Content = UiText.Get("撤销"),
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        undoBtn.Click += (_, _) =>
        {
            long opId = _drawerLastUndoOperationId;
            _drawerLastUndoOperationId = 0;
            var res = opId > 0 ? _coordinator.UndoOperationById(opId) : _coordinator.UndoLastOperation();
            _drawerUndoBar.Visibility = Visibility.Collapsed;
            if (res.Succeeded)
            {
                UiSoundService.Shared.Play(UiSoundCue.SoftBack);
                RefreshAllViews(preserveSelection: true);
                PersistCheckpointNowIfIdle();
            }
        };
        Grid.SetColumn(undoBtn, 1);
        _drawerUndoBar.Children.Add(undoBtn);
        Grid.SetRow(_drawerUndoBar, 4);
        layout.Children.Add(_drawerUndoBar);

        // Unified footer with live breakdown + primary Execute button + Back button
        var footer = new Grid { ColumnSpacing = 10, Padding = new Thickness(0, 6, 0, 0), BorderBrush = _borderHairlineBrush, BorderThickness = new Thickness(0, 1, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _drawerFooterSummary = new TextBlock
        {
            FontSize = 12,
            Foreground = _textSecondaryBrush,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        _drawerCancelBtn = new Button
        {
            Content = UiText.Get("返回检查"),
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12.5,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        _drawerCancelBtn.Click += (_, _) => CloseSpaceDrawer();
        _drawerExecuteBtn = new Button
        {
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12.5,
            VerticalContentAlignment = VerticalAlignment.Center,
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        _drawerExecuteBtn.Click += (_, _) => _ = ExecuteFromReviewDrawerAsync();
        Grid.SetColumn(_drawerCancelBtn, 1);
        Grid.SetColumn(_drawerExecuteBtn, 2);
        footer.Children.Add(_drawerFooterSummary);
        footer.Children.Add(_drawerCancelBtn);
        footer.Children.Add(_drawerExecuteBtn);
        Grid.SetRow(footer, 5);
        layout.Children.Add(footer);

        SpaceDrawerPanel.Child = layout;
        UpdateSpaceDrawerBounds();
    }

    private (Button Button, Border Line, TextBlock Text) CreateDrawerTabButton(Action onClick)
    {
        var line = new Border { Height = 2, VerticalAlignment = VerticalAlignment.Bottom, CornerRadius = new CornerRadius(1), Visibility = Visibility.Collapsed };
        var text = new TextBlock { FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 4) };
        var g = new Grid();
        g.Children.Add(text);
        g.Children.Add(line);
        var btn = new Button
        {
            Content = g,
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            Background = _transparentBrush,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        btn.Click += (_, _) => onClick();
        return (btn, line, text);
    }

    private void SwitchDrawerTab(int tabIndex)
    {
        if (_drawerActiveTab == tabIndex) return;
        _drawerActiveTab = tabIndex;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        RefreshSpaceDrawerItems();
    }

    private void UpdateSpaceDrawerBounds()
    {
        double availW = _currentMetrics.AvailableWidth > 0 ? _currentMetrics.AvailableWidth - 32 : 720;
        double w = Math.Clamp(Math.Min(720, availW), 380, 720);
        if (availW >= 540) w = Math.Clamp(w, 540, 720);
        double maxH = Math.Clamp(_currentMetrics.BodyHeight * 0.72, 280, 620);
        SpaceDrawerPanel.Width = w;
        SpaceDrawerPanel.MaxHeight = maxH;
        _drawerScroll.MaxHeight = Math.Max(140, maxH - 196);
    }

    private void ToggleSpaceDrawer()
    {
        if (_isSpaceDrawerOpen) CloseSpaceDrawer();
        else OpenSpaceDrawer(initialTab: 0);
    }

    private void OpenSpaceDrawer(int initialTab = 0)
    {
        CloseInspector();
        if (_sourcePanelExpanded)
        {
            _sourcePanelExpanded = false;
            UpdateSourcePanelVisibility();
        }
        _drawerActiveTab = initialTab;
        _isSpaceDrawerOpen = true;
        _drawerLastUndoOperationId = 0;
        _drawerUndoBar.Visibility = Visibility.Collapsed;
        SpaceDrawerHost.Visibility = Visibility.Visible;
        UpdateSpaceDrawerBounds();
        RefreshSpaceDrawerItems();
        UpdateOverlayBodyVisibility();
        UpdateExecutionBar();
    }

    private void CloseSpaceDrawer()
    {
        if (!_isSpaceDrawerOpen) return;
        _isSpaceDrawerOpen = false;
        _drawerLastUndoOperationId = 0;
        SpaceDrawerHost.Visibility = Visibility.Collapsed;
        ClearDrawerThumbs();
        UpdateOverlayBodyVisibility();
        UpdateExecutionBar();
    }

    private void SpaceDrawerBackdrop_Tapped(object sender, TappedRoutedEventArgs e) => CloseSpaceDrawer();

    private void ClearDrawerThumbs()
    {
        foreach (var t in _drawerThumbs) ReleaseImageSlot(t);
        _drawerThumbs.Clear();
    }

    private void RefreshSpaceDrawerItems()
    {
        ClearDrawerThumbs();
        _drawerListHost.Children.Clear();
        var exec = _coordinator.GetExecutionSummary();
        var sp = exec.SpaceSummary;
        var removals = _coordinator.GetPendingRemovals();

        _drawerTitle.Text = UiText.Get("查看并执行");
        _drawerSubTabText.Text = UiText.Format($"待订阅壁纸 ({exec.PendingSubscriptionCount})");
        _drawerRemTabText.Text = UiText.Format($"待移出视频 ({removals.Length})");
        _drawerSubTabText.Foreground = _drawerActiveTab == 0 ? _textPrimaryBrush : _textSecondaryBrush;
        _drawerSubTabText.FontWeight = _drawerActiveTab == 0 ? FontWeights.SemiBold : FontWeights.Normal;
        _drawerSubTabLine.Background = _tabAccentLineBrush;
        _drawerSubTabLine.Visibility = _drawerActiveTab == 0 ? Visibility.Visible : Visibility.Collapsed;
        _drawerRemTabText.Foreground = _drawerActiveTab == 1 ? _textPrimaryBrush : _textSecondaryBrush;
        _drawerRemTabText.FontWeight = _drawerActiveTab == 1 ? FontWeights.SemiBold : FontWeights.Normal;
        _drawerRemTabLine.Background = _tabAccentLineBrush;
        _drawerRemTabLine.Visibility = _drawerActiveTab == 1 ? Visibility.Visible : Visibility.Collapsed;

        // Footer summary + primary action label
        string sizeLine = sp.HasUnknownSizes
            ? UiText.Format($"至少 {FormatFileSize(sp.KnownTotalBytes)}") + " · " + UiText.Format($"{sp.UnknownSizeCount}项大小未知")
            : FormatFileSize(sp.KnownTotalBytes);
        var summaryParts = new List<string>(3)
        {
            UiText.Format($"待订阅 {exec.PendingSubscriptionCount} 项") + $" ({sizeLine})",
            UiText.Format($"待移出 {exec.PendingRemovalVideoCount} 条"),
            UiText.Format($"保留 {exec.KeptVideoCount} 条")
        };
        _drawerFooterSummary.Text = string.Join(" · ", summaryParts);
        _drawerExecuteBtn.Content = exec.PendingSubscriptionCount > 0 && exec.PendingRemovalVideoCount > 0
            ? UiText.Get("开始订阅并移出")
            : exec.PendingSubscriptionCount > 0
                ? UiText.Get("开始订阅")
                : UiText.Format($"移出{exec.PendingRemovalVideoCount}条视频");
        _drawerExecuteBtn.IsEnabled = exec.CanExecute && !_isScanning && !_isExecuting;

        if (_drawerActiveTab == 0)
            RenderPendingSubscriptionsTab(sp);
        else
            RenderPendingRemovalsTab(removals);
    }

    private void RenderPendingSubscriptionsTab(BilibiliSpaceSummary sp)
    {
        _drawerSubtotal.Text = sp.HasUnknownSizes
            ? UiText.Format($"至少 {FormatFileSize(sp.KnownTotalBytes)}") + " · " + UiText.Format($"{sp.UnknownSizeCount}项大小未知") + " · " + UiText.Get("按体积从大到小")
            : UiText.Format($"共 {FormatFileSize(sp.KnownTotalBytes)}") + " · " + UiText.Get("按体积从大到小");

        if (sp.ItemsLargestFirst.Length == 0)
        {
            _drawerListHost.Children.Add(new TextBlock
            {
                Text = UiText.Get("没有待订阅壁纸"),
                FontSize = 13,
                Foreground = _textSecondaryBrush,
                Margin = new Thickness(0, 16, 0, 16),
                HorizontalAlignment = HorizontalAlignment.Center
            });
            return;
        }

        var thumbTarget = new DecodeTarget(128, 128, PreviewPurpose.WorkshopList);
        foreach (var entry in sp.ItemsLargestFirst)
        {
            var row = new Grid { ColumnSpacing = 10, MinHeight = 76, Padding = new Thickness(8, 8, 8, 8) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var slot = CreateImageSlot(cornerRadius: 6, showErrorOverlay: false, preferredStretch: Stretch.UniformToFill);
            slot.Frame.Width = 60;
            slot.Frame.Height = 60;
            slot.Frame.VerticalAlignment = VerticalAlignment.Center;
            _coordinator.TryGetCachedPreviewBytes(entry.WorkshopId, out var bytes);
            string url = WorkshopSubscriptions.BuildCardPreviewUrl(entry.PreviewUrl, 256);
            BindImageSlot(slot, false, entry.WorkshopId.ToString(), (ulong)Math.Max(0, entry.UpdatedUnix), string.IsNullOrEmpty(url) ? entry.PreviewUrl : url, bytes, thumbTarget, cacheWorkshopId: entry.WorkshopId, priorityOverride: ImageFetchPriority.P2, originalFallbackUrl: entry.PreviewUrl);
            _drawerThumbs.Add(slot);

            var info = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock { Text = entry.Title, FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = _textPrimaryBrush, TextTrimming = TextTrimming.CharacterEllipsis });
            string typeLabel = LocalizeWallpaperType(entry.NormalizedType);
            string srcNote = entry.SourceCount > 1
                ? $" · ×{entry.SourceCount}"
                : (entry.Sources.Length == 1 ? $" · {entry.Sources[0].VideoTitle}" : "");
            info.Children.Add(new TextBlock { Text = $"{typeLabel} · {NormalizeResolution(entry.Resolution)}{srcNote}", FontSize = 11.5, Foreground = _textSecondaryBrush, TextTrimming = TextTrimming.CharacterEllipsis });

            var szText = new TextBlock
            {
                Text = entry.IsSizeKnown ? FormatFileSize(entry.FileSizeBytes) : UiText.Get("未知"),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = entry.IsSizeKnown ? _textPrimaryBrush : _dotPendingBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
            Typography.SetNumeralAlignment(szText, FontNumeralAlignment.Tabular);

            var locBtn = new Button { Content = UiText.Get("定位"), Height = 30, Padding = new Thickness(12, 0, 12, 0), CornerRadius = new CornerRadius(6), FontSize = 12, VerticalContentAlignment = VerticalAlignment.Center };
            var captured = entry;
            locBtn.Click += (_, _) => LocateFromDrawer(locBtn, captured);

            var rmBtn = new Button
            {
                Content = new FontIcon { Glyph = "\uE711", FontSize = 11 },
                Width = 30,
                Height = 30,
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

    private void RenderPendingRemovalsTab(PendingRemovalEntry[] removals)
    {
        _drawerSubtotal.Text = UiText.Get("订阅失败的视频会保留在原列表");
        if (removals.Length == 0)
        {
            _drawerListHost.Children.Add(new TextBlock
            {
                Text = UiText.Get("没有待移出视频"),
                FontSize = 13,
                Foreground = _textSecondaryBrush,
                Margin = new Thickness(0, 16, 0, 16),
                HorizontalAlignment = HorizontalAlignment.Center
            });
            return;
        }

        var biliTarget = new DecodeTarget(320, 180, PreviewPurpose.BiliList);
        foreach (var entry in removals)
        {
            var row = new Grid { ColumnSpacing = 10, MinHeight = 72, Padding = new Thickness(8, 8, 8, 8) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var slot = CreateImageSlot(cornerRadius: 6, showErrorOverlay: false, preferredStretch: Stretch.UniformToFill);
            slot.Frame.Width = 96;
            slot.Frame.Height = 54;
            slot.Frame.VerticalAlignment = VerticalAlignment.Center;
            _coordinator.TryGetDisplayCoverBytes(entry.CoverUrl, biliTarget.PixelWidth, out var bytes);
            BindImageSlot(slot, isBiliCover: true, identity: entry.CoverUrl ?? entry.ItemKey, updatedUnix: 0, url: entry.CoverUrl, cachedBytes: bytes, target: biliTarget, priorityOverride: ImageFetchPriority.P2);
            _drawerThumbs.Add(slot);

            var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock { Text = entry.Title, FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = _textPrimaryBrush, TextTrimming = TextTrimming.CharacterEllipsis });
            string tabLabel = LocalizeTabLabel(entry.Tab);
            info.Children.Add(new TextBlock
            {
                Text = $"{tabLabel} · {entry.ReasonText}",
                FontSize = 11.5,
                Foreground = entry.IsAfterSubscribe ? _textSecondaryBrush : _dotPendingBrush,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            var captured = entry;
            var locBtn = new Button
            {
                Content = UiText.Get("定位"),
                Height = 30,
                Padding = new Thickness(12, 0, 12, 0),
                CornerRadius = new CornerRadius(6),
                FontSize = 12,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            locBtn.Click += (_, _) => JumpToRemovalSource(captured);

            var keepBtn = new Button
            {
                Content = UiText.Get("改为保留"),
                Height = 30,
                Padding = new Thickness(12, 0, 12, 0),
                CornerRadius = new CornerRadius(6),
                FontSize = 12,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            keepBtn.Click += (_, _) => KeepFromRemovalDrawer(captured);

            Grid.SetColumn(info, 1); Grid.SetColumn(locBtn, 2); Grid.SetColumn(keepBtn, 3);
            row.Children.Add(slot.Frame); row.Children.Add(info); row.Children.Add(locBtn); row.Children.Add(keepBtn);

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

    private static string LocalizeTabLabel(BilibiliTabKey tab) => tab switch
    {
        BilibiliTabKey.HighConfidence => UiText.Get("可订阅"),
        BilibiliTabKey.AlreadyOwned => UiText.Get("已在库中"),
        BilibiliTabKey.NeedsReview => UiText.Get("需要确认"),
        BilibiliTabKey.SuspectedFakeCloudOnly => UiText.Get("仅网盘链接"),
        BilibiliTabKey.SuspectedCompilation => UiText.Get("壁纸合集"),
        BilibiliTabKey.Unmatched => UiText.Get("没找到壁纸"),
        BilibiliTabKey.IgnoredNonWallpaper => UiText.Get("其他视频"),
        _ => UiText.Get("操作记录")
    };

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
        ClearRailSearchWithoutRebuild();
        _activeTab = source.Tab;
        _userSwitchedTab = true;
        UpdateBucketVisuals();
        RebuildCurrentBucketList(preserveSelection: false);
        int idx = Array.FindIndex(_currentBucketItems, i => string.Equals(i.Key, source.ItemKey, StringComparison.Ordinal));
        if (idx >= 0)
            SelectWheelIndex(idx, animate: true);
        TriggerCardHighlightPulse(workshopId);
    }

    private void JumpToRemovalSource(PendingRemovalEntry entry)
    {
        CloseSpaceDrawer();
        ClearRailSearchWithoutRebuild();
        _activeTab = entry.Tab;
        _userSwitchedTab = true;
        UpdateBucketVisuals();
        RebuildCurrentBucketList(preserveSelection: false);
        int idx = Array.FindIndex(_currentBucketItems, i => string.Equals(i.Key, entry.ItemKey, StringComparison.Ordinal));
        if (idx >= 0)
            SelectWheelIndex(idx, animate: true, debounceWorkspace: false);
    }

    private void RemoveFromDrawer(PendingSubscriptionEntry entry)
    {
        // Single compound undo record removes from every linked source while strictly preserving CleanupIntent!
        var res = _coordinator.RemovePendingSubscriptionAcrossSources(entry.WorkshopId, entry.Sources);
        if (!res.Succeeded) return;
        _drawerLastUndoOperationId = res.UndoOperationId;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _drawerUndoText.Text = UiText.Get("已取消选择");
        _drawerUndoBar.Visibility = Visibility.Visible;
        RefreshVisibleWheelStates();
        if (CurrentItem is { } cur) BindWorkspaceForItem(cur);
        UpdateExecutionBar();
        RefreshSpaceDrawerItems();
        PersistCheckpointNowIfIdle();
    }

    private void KeepFromRemovalDrawer(PendingRemovalEntry entry)
    {
        var res = _coordinator.SetCleanupChecked(entry.ItemKey, false);
        if (!res.Succeeded) return;
        _drawerLastUndoOperationId = 0;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _drawerUndoText.Text = UiText.Get("已改为保留");
        _drawerUndoBar.Visibility = Visibility.Visible;
        RefreshVisibleWheelStates();
        if (CurrentItem is { } cur) BindWorkspaceForItem(cur);
        UpdateExecutionBar();
        RefreshSpaceDrawerItems();
        PersistCheckpointNowIfIdle();
    }

    private async Task ExecuteFromReviewDrawerAsync()
    {
        if (_isClosed || _isScanning || _isExecuting) return;
        var planSnapshot = _coordinator.CaptureExecutionPlanSnapshot();
        if (!planSnapshot.Summary.CanExecute)
        {
            _options.ShowToast(UiText.Get("没有待执行操作"), UiText.Get("请至少勾选一项要订阅的壁纸或要清理的视频。"));
            return;
        }
        CloseSpaceDrawer();
        await RunConfirmedExecutionAsync(planSnapshot);
    }
}
