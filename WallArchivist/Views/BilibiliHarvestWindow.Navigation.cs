using System.Globalization;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using Windows.System;
using Windows.UI.Core;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    private static readonly BilibiliTabKey[] BucketOrder =
    [
        BilibiliTabKey.HighConfidence,
        BilibiliTabKey.AlreadyOwned,
        BilibiliTabKey.NeedsReview,
        BilibiliTabKey.SuspectedFakeCloudOnly,
        BilibiliTabKey.SuspectedCompilation,
        BilibiliTabKey.Unmatched,
        BilibiliTabKey.IgnoredNonWallpaper,
        BilibiliTabKey.History
    ];

    private sealed class BucketNavButton
    {
        public required Button Button;
        public required Border AccentBar;
        public required TextBlock Label;
        public required TextBlock Count;
    }

    private readonly Dictionary<BilibiliTabKey, BucketNavButton> _bucketButtons = new();
    private readonly Dictionary<BilibiliTabKey, string> _lastKeyPerTab = new();
    private string _railSearchQuery = "";
    private bool _compactBucketLabels;

    private void InitializeNavigation()
    {
        BucketGrid.Children.Clear();
        _bucketButtons.Clear();

        for (int i = 0; i < BucketOrder.Length; i++)
        {
            var tab = BucketOrder[i];
            int row = i / 2;
            int col = i % 2;

            var accentBar = new Border
            {
                Width = 3,
                CornerRadius = new CornerRadius(1.5),
                Margin = new Thickness(0, 6, 0, 6),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Stretch,
                Visibility = Visibility.Collapsed
            };
            var label = new TextBlock
            {
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var count = new TextBlock
            {
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.NoWrap,
                Text = "0"
            };
            Typography.SetNumeralAlignment(count, FontNumeralAlignment.Tabular);

            var inner = new Grid { ColumnSpacing = 4, Padding = new Thickness(9, 0, 8, 0) };
            inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            inner.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(label, 0);
            Grid.SetColumn(count, 1);
            inner.Children.Add(label);
            inner.Children.Add(count);

            var host = new Grid();
            host.Children.Add(accentBar);
            host.Children.Add(inner);

            var btn = new Button
            {
                Content = host,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(0),
                Background = _transparentBrush
            };
            btn.Click += (_, _) => SwitchBucket(tab);
            Grid.SetRow(btn, row);
            Grid.SetColumn(btn, col);
            BucketGrid.Children.Add(btn);

            _bucketButtons[tab] = new BucketNavButton
            {
                Button = btn,
                AccentBar = accentBar,
                Label = label,
                Count = count
            };
        }

        RailSearchBox.TextChanged += (_, _) =>
        {
            if (_isClosed) return;
            _railSearchQuery = RailSearchBox.Text?.Trim() ?? "";
            UpdateBatchButtonLabels();
            RebuildCurrentBucketList(preserveSelection: false);
        };
    }

    private void SwitchBucket(BilibiliTabKey tab)
    {
        if (_activeTab == tab) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        CloseInspector();
        _activeTab = tab;
        _userSwitchedTab = true;
        UpdateBucketVisuals();
        UpdateBatchButtonLabels();
        RebuildCurrentBucketList(preserveSelection: true);
        PersistCheckpointNowIfIdle();
    }

    private void UpdateBucketLabelDensity(bool compact)
    {
        if (_compactBucketLabels == compact) return;
        _compactBucketLabels = compact;
        UpdateBucketLabels();
    }

    private void UpdateBucketLabels()
    {
        foreach (var (tab, nav) in _bucketButtons)
        {
            var (label, tooltip) = GetBucketLabelAndTooltip(tab, _compactBucketLabels);
            nav.Label.Text = label;
            ToolTipService.SetToolTip(nav.Button, tooltip);
            AutomationProperties.SetName(nav.Button, $"{label} {nav.Count.Text}");
        }
    }

    private static (string Label, string Tooltip) GetBucketLabelAndTooltip(BilibiliTabKey tab, bool compact) => tab switch
    {
        BilibiliTabKey.HighConfidence => (
            UiText.Get("可订阅"),
            UiText.Get("已按工坊 ID 或封面高置信度匹配，默认勾选订阅并在成功后移出。")),
        BilibiliTabKey.AlreadyOwned => (
            UiText.Get(compact ? "已有" : "已在库中"),
            UiText.Get("本地库或 Steam 已存在对应壁纸，默认不移出，可按需勾选。")),
        BilibiliTabKey.NeedsReview => (
            UiText.Get("需要确认"),
            UiText.Get("匹配分数中等或标题有差异，请核对候选后再决定。")),
        BilibiliTabKey.SuspectedFakeCloudOnly => (
            UiText.Get(compact ? "仅网盘" : "仅网盘链接"),
            UiText.Get("视频里有网盘链接，暂时没找到对应的工坊作品。")),
        BilibiliTabKey.SuspectedCompilation => (
            UiText.Get(compact ? "合集" : "壁纸合集"),
            UiText.Get("包含多个壁纸，可逐张查找并切换不同版本。")),
        BilibiliTabKey.Unmatched => (
            UiText.Get(compact ? "没找到" : "没找到壁纸"),
            UiText.Get("未找到匹配壁纸，可输入关键词重搜或导出给 AI。")),
        BilibiliTabKey.IgnoredNonWallpaper => (
            UiText.Get("其他视频"),
            UiText.Get("非壁纸视频，不加载封面，不参与订阅或移出。")),
        _ => (
            UiText.Get(compact ? "历史" : "操作记录"),
            UiText.Get("已从稍后再看或收藏夹移出的视频记录，可随时点击找回。"))
    };

    private void UpdateBucketVisuals()
    {
        foreach (var (tab, nav) in _bucketButtons)
        {
            bool active = tab == _activeTab;
            nav.Button.Background = active ? _tabActiveBgBrush : _transparentBrush;
            nav.AccentBar.Background = _tabAccentLineBrush;
            nav.AccentBar.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            nav.Label.Foreground = active ? _textPrimaryBrush : _textSecondaryBrush;
            nav.Label.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            nav.Count.Foreground = active ? _textPrimaryBrush : _textSecondaryBrush;
            nav.Count.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void UpdateBucketCounts(BilibiliHarvestAnalysisSummary summary)
    {
        var counts = BilibiliTabCounts.FromSummary(summary, _cachedHistoryCount);
        foreach (var (tab, nav) in _bucketButtons)
        {
            int c = counts.Get(tab);
            nav.Count.Text = c.ToString("N0", CultureInfo.InvariantCulture);
            AutomationProperties.SetName(nav.Button, $"{nav.Label.Text} {c}");
        }
    }

    private void RebuildCurrentBucketList(bool preserveSelection)
    {
        bool isHistory = _activeTab == BilibiliTabKey.History;
        RailSearchBox.IsEnabled = !isHistory;
        RailJumpButton.IsEnabled = !isHistory && _currentBucketItems.Length > 0;
        RailBatchBar.Visibility = isHistory ? Visibility.Collapsed : Visibility.Visible;

        if (isHistory)
        {
            _currentBucketItems = [];
            _selectedWheelIndex = -1;
            _wheelVisualIndex = 0;
            StopWheelAnimation();
            RenderWheelFrame(allowHeavyDecode: false);
            RailJumpButton.Content = $"{_cachedHistoryCount}";
            RenderHistoryWorkspace();
            return;
        }

        var scope = new WorkbenchScope(_activeTab, _railSearchQuery);
        _currentBucketItems = _coordinator.GetFilteredItems(scope);

        if (_currentBucketItems.Length == 0)
        {
            _selectedWheelIndex = -1;
            _wheelVisualIndex = 0;
            StopWheelAnimation();
            RenderWheelFrame(allowHeavyDecode: false);
            UpdateRailJumpCounter();
            RenderEmptyWorkspace();
            return;
        }

        int targetIdx = 0;
        if (preserveSelection && _lastKeyPerTab.TryGetValue(_activeTab, out string? lastKey))
        {
            int found = Array.FindIndex(_currentBucketItems, i => string.Equals(i.Key, lastKey, StringComparison.Ordinal));
            if (found >= 0) targetIdx = found;
        }
        else if (_selectedWheelIndex >= 0 && _selectedWheelIndex < _currentBucketItems.Length && preserveSelection)
        {
            targetIdx = _selectedWheelIndex;
        }

        _wheelVisualIndex = targetIdx;
        SelectWheelIndex(targetIdx, animate: false);
        UpdateBatchButtonLabels();
    }

    private void UpdateRailJumpCounter()
    {
        if (_activeTab == BilibiliTabKey.History)
        {
            RailJumpButton.Content = _cachedHistoryCount.ToString(CultureInfo.InvariantCulture);
            RailJumpButton.IsEnabled = false;
            return;
        }
        int total = _currentBucketItems.Length;
        int cur = total == 0 ? 0 : Math.Clamp(_selectedWheelIndex + 1, 1, total);
        RailJumpButton.Content = $"{cur} / {total}";
        RailJumpButton.IsEnabled = total > 1;
    }

    private void RailJumpButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentBucketItems.Length <= 1) return;
        var flyout = UiFlyouts.Decorate(new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
        var box = new NumberBox
        {
            Width = 140,
            Minimum = 1,
            Maximum = _currentBucketItems.Length,
            Value = Math.Clamp(_selectedWheelIndex + 1, 1, _currentBucketItems.Length),
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            PlaceholderText = $"1–{_currentBucketItems.Length}"
        };
        var go = new Button
        {
            Content = UiText.Get("定位"),
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            Height = 32,
            CornerRadius = new CornerRadius(6)
        };
        void Submit()
        {
            if (double.IsFinite(box.Value))
                SelectWheelIndex((int)Math.Round(box.Value) - 1, animate: true);
            flyout.Hide();
        }
        go.Click += (_, _) => Submit();
        box.KeyDown += (_, ke) => { if (ke.Key == VirtualKey.Enter) { ke.Handled = true; Submit(); } };

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Padding = new Thickness(4) };
        row.Children.Add(box);
        row.Children.Add(go);
        flyout.Content = row;
        flyout.ShowAt(RailJumpButton);
    }

    private void UpdateBatchButtonLabels()
    {
        if (_activeTab == BilibiliTabKey.History) return;
        bool filtered = !string.IsNullOrWhiteSpace(_railSearchQuery);
        int count = _currentBucketItems.Length;
        BatchSelectGroupButton.Content = filtered
            ? UiText.Format($"全选这{count}条")
            : UiText.Get("全选本组");
        BatchDeselectGroupButton.Content = UiText.Get("全不选");
        BatchLookupGroupButton.Content = UiText.Get("批量查找");

        bool interactive = !_isScanning && !_isExecuting && !_isBatchLookupRunning && count > 0
            && _activeTab != BilibiliTabKey.IgnoredNonWallpaper;
        BatchSelectGroupButton.IsEnabled = interactive;
        BatchDeselectGroupButton.IsEnabled = interactive;
        BatchLookupGroupButton.IsEnabled = interactive;
    }

    private void JumpToNextUnhandled()
    {
        if (_currentBucketItems.Length == 0 || _activeTab == BilibiliTabKey.History) return;
        int start = Math.Max(0, _selectedWheelIndex);
        for (int offset = 1; offset <= _currentBucketItems.Length; offset++)
        {
            int idx = (start + offset) % _currentBucketItems.Length;
            var item = _currentBucketItems[idx];
            bool unhandled = !item.ShouldSubscribe
                && !(item.CleanupIntent == CleanupIntent.ExplicitRemoval && item.ShouldCleanup)
                && !(item.SelectionIntent == CandidateSelectionIntent.ManualNone && item.CleanupIntent == CleanupIntent.ExplicitKeep)
                && item.Bucket != BilibiliHarvestBucket.AlreadyOwned;
            if (unhandled)
            {
                SelectWheelIndex(idx, animate: true);
                return;
            }
        }
    }

    private void Root_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_isClosed || _isDialogOpen) return;
        var (isTextInput, isInteractiveChild) = InspectKeyOrigin(e.OriginalSource, Root);
        bool ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(CoreVirtualKeyStates.Down);

        if (ctrlDown && e.Key == VirtualKey.Z && !isTextInput && !_isSpaceDrawerOpen)
        {
            if (ExecuteUndo()) e.Handled = true;
            return;
        }
        if (ctrlDown && e.Key == VirtualKey.F && _activeTab != BilibiliTabKey.History)
        {
            RailSearchBox.Focus(FocusState.Programmatic);
            RailSearchBox.SelectAll();
            e.Handled = true;
            return;
        }

        if (_isInspectorOpen)
        {
            HandleInspectorKeyDown(e);
            return;
        }

        if (e.Key == VirtualKey.Escape)
        {
            if (_isSpaceDrawerOpen)
            {
                CloseSpaceDrawer();
                e.Handled = true;
                return;
            }
            if (IsFocusInsideCandidateGrid(e.OriginalSource))
            {
                WheelRoot.Focus(FocusState.Keyboard);
                e.Handled = true;
                return;
            }
        }

        if (isTextInput || _isSpaceDrawerOpen) return;

        if (e.Key == VirtualKey.Space)
        {
            if (isInteractiveChild) return;
            if (_activeTab != BilibiliTabKey.History && CurrentItem is { } cur)
            {
                e.Handled = true;
                OpenInspectorForCurrent(cur);
            }
            return;
        }

        if (IsFocusInsideCandidateGrid(e.OriginalSource) && e.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down)
            return;

        switch (e.Key)
        {
            case VirtualKey.Up:
                MoveWheelTargetBy(-1);
                e.Handled = true;
                break;
            case VirtualKey.Down:
                MoveWheelTargetBy(1);
                e.Handled = true;
                break;
            case VirtualKey.Home:
                if (_currentBucketItems.Length > 0) { SelectWheelIndex(0, animate: true); e.Handled = true; }
                break;
            case VirtualKey.End:
                if (_currentBucketItems.Length > 0) { SelectWheelIndex(_currentBucketItems.Length - 1, animate: true); e.Handled = true; }
                break;
            case VirtualKey.PageUp:
                MoveWheelTargetBy(-5);
                e.Handled = true;
                break;
            case VirtualKey.PageDown:
                MoveWheelTargetBy(5);
                e.Handled = true;
                break;
            case VirtualKey.N:
                JumpToNextUnhandled();
                e.Handled = true;
                break;
        }
    }

    private bool IsFocusInsideCandidateGrid(object? originalSource)
    {
        DependencyObject? cur = originalSource as DependencyObject;
        while (cur is not null)
        {
            if (ReferenceEquals(cur, CandidateGridHost)) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private static (bool IsTextInput, bool IsInteractiveChild) InspectKeyOrigin(object? originalSource, DependencyObject stopAt)
    {
        bool interactive = false;
        DependencyObject? cur = originalSource as DependencyObject;
        while (cur is not null && !ReferenceEquals(cur, stopAt))
        {
            if (cur is TextBox or ComboBox or PasswordBox or AutoSuggestBox or NumberBox)
                return (true, true);
            if (cur is ButtonBase)
                interactive = true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return (false, interactive);
    }

    private BilibiliHarvestItem? CurrentItem =>
        _selectedWheelIndex >= 0 && _selectedWheelIndex < _currentBucketItems.Length
            ? _currentBucketItems[_selectedWheelIndex]
            : null;
}
