using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using Windows.Foundation;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    private const int WheelPoolSize = BilibiliComparisonLayout.V3WheelPoolSlotCount; // Fixed 9 pooled slots

    private sealed class WheelSlotView
    {
        public required Grid Root;
        public required ScaleTransform Scale;
        public required TranslateTransform Translate;
        public required Border CoverFrame;
        public required ImageSlot Cover;
        public required TextBlock Title;
        public required TextBlock SubStatus;
        public required TextBlock StateGlyph;
        public required FontIcon StateIcon;
        public int BoundItemIndex = int.MinValue;
        public string? BoundItemKey;
    }

    private readonly WheelSlotView[] _wheelSlots = new WheelSlotView[WheelPoolSize];
    private readonly RectangleGeometry _wheelClipGeometry = new();
    private double _wheelHeight = 420;
    private double _wheelPitch = 60;
    private double _wheelVisualIndex;
    private double _wheelAnimStartIndex;
    private double _wheelAnimTargetIndex;
    private long _wheelAnimStartTickMs;
    private int _wheelAnimDurationMs = 180;
    private bool _wheelAnimating;
    private bool _wheelRenderHooked;
    private double _touchpadWheelAccum;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _wheelSnapTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _wheelDecodeDebounceTimer;
    private int _selectedWheelIndex = -1;
    private BilibiliHarvestItem[] _currentBucketItems = [];

    private void InitializeWheel()
    {
        WheelSlotHost.Children.Clear();
        for (int i = 0; i < WheelPoolSize; i++)
        {
            var slot = CreateWheelSlotView(i);
            _wheelSlots[i] = slot;
            WheelSlotHost.Children.Add(slot.Root);
        }

        WheelRoot.PointerWheelChanged += OnWheelPointerWheelChanged;
        UpdateWheelSlotGeometry();
    }

    private WheelSlotView CreateWheelSlotView(int poolSlot)
    {
        var coverSlot = CreateImageSlot(cornerRadius: 6, showErrorOverlay: false);
        coverSlot.Frame.Width = _currentMetrics.WheelCoverWidth;
        coverSlot.Frame.Height = _currentMetrics.WheelCoverHeight;
        coverSlot.Frame.VerticalAlignment = VerticalAlignment.Center;
        coverSlot.Image.Stretch = Stretch.UniformToFill;

        var title = new TextBlock
        {
            FontSize = 13,
            LineHeight = 16,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            FontWeight = FontWeights.Normal,
            Foreground = _textPrimaryBrush,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };

        var subStatus = new TextBlock
        {
            FontSize = 11,
            LineHeight = 14,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            Foreground = _textSecondaryBrush,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Opacity = 0
        };

        var textStack = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center
        };
        textStack.Children.Add(title);
        textStack.Children.Add(subStatus);

        var stateGlyph = new TextBlock
        {
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 28,
            TextWrapping = TextWrapping.NoWrap,
            TextAlignment = TextAlignment.Center
        };
        var stateIcon = new FontIcon
        {
            FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        var stateHost = new Grid
        {
            MinWidth = 28,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        stateHost.Children.Add(stateGlyph);
        stateHost.Children.Add(stateIcon);

        var grid = new Grid
        {
            Padding = new Thickness(12, 2, 10, 2),
            ColumnSpacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = _transparentBrush,
            RenderTransformOrigin = new Point(0.5, 0.5),
            Visibility = Visibility.Collapsed,
            IsTabStop = false
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(coverSlot.Frame, 0);
        Grid.SetColumn(textStack, 1);
        Grid.SetColumn(stateHost, 2);
        grid.Children.Add(coverSlot.Frame);
        grid.Children.Add(textStack);
        grid.Children.Add(stateHost);

        var scale = new ScaleTransform { ScaleX = 1, ScaleY = 1 };
        var translate = new TranslateTransform { X = 0, Y = 0 };
        var group = new TransformGroup();
        group.Children.Add(scale);
        group.Children.Add(translate);
        grid.RenderTransform = group;

        var view = new WheelSlotView
        {
            Root = grid,
            Scale = scale,
            Translate = translate,
            CoverFrame = coverSlot.Frame,
            Cover = coverSlot,
            Title = title,
            SubStatus = subStatus,
            StateGlyph = stateGlyph,
            StateIcon = stateIcon
        };

        grid.Tapped += (_, e) =>
        {
            if (view.BoundItemIndex >= 0 && view.BoundItemIndex < _currentBucketItems.Length)
            {
                e.Handled = true;
                UiSoundService.Shared.Play(UiSoundCue.Tap);
                SelectWheelIndex(view.BoundItemIndex, animate: true);
            }
        };

        return view;
    }

    private void OnWheelRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isClosed) return;
        double h = e.NewSize.Height;
        double w = e.NewSize.Width;
        if (w <= 0 || h <= 0) return;
        _wheelClipGeometry.Rect = new Rect(0, 0, w, h);
        if (!ReferenceEquals(WheelRoot.Clip, _wheelClipGeometry))
            WheelRoot.Clip = _wheelClipGeometry;
        if (Math.Abs(h - _wheelHeight) >= 1.0)
        {
            _wheelHeight = h;
            UpdateWheelSlotGeometry();
        }
    }

    private void UpdateWheelSlotGeometry()
    {
        double available = _wheelHeight > 60 ? _wheelHeight : 420;
        _wheelPitch = Math.Max(66.0, available / BilibiliComparisonLayout.V3WheelVisibleSlotCount);
        WheelSelectionFrame.Height = Math.Max(62.0, Math.Round(_wheelPitch * 0.94));

        double coverW = _currentMetrics.WheelCoverWidth;
        double coverH = Math.Min(_currentMetrics.WheelCoverHeight, Math.Max(40, _wheelPitch - 16));
        double fontSize = _currentMetrics.AvailableWidth < 1400 ? 12.5 : (_currentMetrics.AvailableWidth >= 1850 ? 13.5 : 13);
        double lineH = Math.Ceiling(fontSize + 3.0);

        for (int i = 0; i < _wheelSlots.Length; i++)
        {
            var slot = _wheelSlots[i];
            if (slot is null) continue;
            slot.Root.Height = _wheelPitch;
            slot.CoverFrame.Width = coverW;
            slot.CoverFrame.Height = coverH;
            slot.Title.FontSize = fontSize;
            slot.Title.LineHeight = lineH;
        }

        RenderWheelFrame(allowHeavyDecode: false);
    }

    private void RefreshWheelTheme()
    {
        for (int i = 0; i < _wheelSlots.Length; i++)
        {
            var slot = _wheelSlots[i];
            if (slot is null) continue;
            slot.Title.Foreground = _textPrimaryBrush;
            slot.SubStatus.Foreground = _textSecondaryBrush;
            slot.Cover.Skeleton.Background = _skeletonBrush;
            if (slot.BoundItemIndex >= 0 && slot.BoundItemIndex < _currentBucketItems.Length)
                ApplyWheelStateGlyph(slot, _currentBucketItems[slot.BoundItemIndex]);
        }
    }

    private void OnWheelPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_currentBucketItems.Length <= 1) return;
        var props = e.GetCurrentPoint(WheelRoot).Properties;
        if (props.IsHorizontalMouseWheel) return;
        e.Handled = true;

        int delta = props.MouseWheelDelta;
        if (Math.Abs(delta) >= 120)
        {
            int steps = Math.Sign(-delta) * Math.Max(1, Math.Abs(delta) / 120);
            _touchpadWheelAccum = 0;
            MoveWheelTargetBy(steps);
            return;
        }

        // Precision touchpad: accumulate small deltas and snap after 80 ms idle.
        _touchpadWheelAccum += -delta / 120.0;
        double target = Math.Clamp(_wheelVisualIndex + _touchpadWheelAccum, 0, _currentBucketItems.Length - 1);
        _touchpadWheelAccum = 0;
        int nearest = (int)Math.Round(target);
        _wheelVisualIndex = target;
        if (nearest != _selectedWheelIndex)
            SetLogicalSelectionImmediate(nearest);
        RenderWheelFrame(allowHeavyDecode: false);

        if (_wheelSnapTimer is null)
        {
            _wheelSnapTimer = DispatcherQueue.CreateTimer();
            _wheelSnapTimer.IsRepeating = false;
            _wheelSnapTimer.Interval = TimeSpan.FromMilliseconds(80);
            _wheelSnapTimer.Tick += (_, _) =>
            {
                if (_isClosed || _currentBucketItems.Length == 0) return;
                int snapIdx = Math.Clamp((int)Math.Round(_wheelVisualIndex), 0, _currentBucketItems.Length - 1);
                SelectWheelIndex(snapIdx, animate: true);
            };
        }
        _wheelSnapTimer.Stop();
        _wheelSnapTimer.Start();
    }

    private void MoveWheelTargetBy(int stepDelta)
    {
        if (_currentBucketItems.Length == 0) return;
        int baseIdx = _selectedWheelIndex >= 0 ? _selectedWheelIndex : 0;
        int next = Math.Clamp(baseIdx + stepDelta, 0, _currentBucketItems.Length - 1);
        if (next == baseIdx && Math.Abs(_wheelVisualIndex - baseIdx) < 0.01) return;
        SelectWheelIndex(next, animate: true);
    }

    private void SelectWheelIndex(int index, bool animate)
    {
        if (_currentBucketItems.Length == 0)
        {
            _selectedWheelIndex = -1;
            _wheelVisualIndex = 0;
            StopWheelAnimation();
            RenderWheelFrame(allowHeavyDecode: false);
            return;
        }

        int clamped = Math.Clamp(index, 0, _currentBucketItems.Length - 1);
        bool itemChanged = clamped != _selectedWheelIndex;
        SetLogicalSelectionImmediate(clamped);

        bool allowAnim = animate && ThemeService.Active.Animations && !_isClosed;
        if (!allowAnim || Math.Abs(_wheelVisualIndex - clamped) < 0.005)
        {
            StopWheelAnimation();
            _wheelVisualIndex = clamped;
            RenderWheelFrame(allowHeavyDecode: true);
            ScheduleAdjacentPrefetch(clamped);
            return;
        }

        // Re-target smoothly from live visual index (never queue stale animations).
        double distance = Math.Abs(clamped - _wheelVisualIndex);
        _wheelAnimStartIndex = _wheelVisualIndex;
        _wheelAnimTargetIndex = clamped;
        _wheelAnimDurationMs = distance <= 1.1 ? 180 : Math.Min(260, (int)Math.Round(180 + (distance - 1) * 28));
        _wheelAnimStartTickMs = Environment.TickCount64;
        _wheelAnimating = true;

        if (!_wheelRenderHooked)
        {
            _wheelRenderHooked = true;
            CompositionTarget.Rendering += OnWheelCompositionTick;
        }
        if (itemChanged)
            ScheduleAdjacentPrefetch(clamped);
    }

    private void SetLogicalSelectionImmediate(int index)
    {
        _selectedWheelIndex = index;
        if (index >= 0 && index < _currentBucketItems.Length)
        {
            var item = _currentBucketItems[index];
            _lastKeyPerTab[_activeTab] = item.Key;
            UpdateRailJumpCounter();
            // Right workspace updates synchronously without waiting for wheel animation!
            BindWorkspaceForItem(item);
        }
    }

    private void OnWheelCompositionTick(object? sender, object e)
    {
        if (_isClosed || !_wheelAnimating)
        {
            StopWheelAnimation();
            return;
        }

        long elapsed = Environment.TickCount64 - _wheelAnimStartTickMs;
        double t = _wheelAnimDurationMs <= 0 ? 1.0 : Math.Clamp(elapsed / (double)_wheelAnimDurationMs, 0.0, 1.0);
        double eased = 1.0 - Math.Pow(1.0 - t, 3.0);
        _wheelVisualIndex = _wheelAnimStartIndex + (_wheelAnimTargetIndex - _wheelAnimStartIndex) * eased;
        RenderWheelFrame(allowHeavyDecode: t >= 1.0);

        if (t >= 1.0)
        {
            _wheelVisualIndex = _wheelAnimTargetIndex;
            StopWheelAnimation();
            ScheduleWheelDecodeDebounce();
        }
    }

    private void StopWheelAnimation()
    {
        _wheelAnimating = false;
        if (_wheelRenderHooked)
        {
            _wheelRenderHooked = false;
            CompositionTarget.Rendering -= OnWheelCompositionTick;
        }
    }

    private void ScheduleWheelDecodeDebounce()
    {
        if (_isClosed) return;
        if (_wheelDecodeDebounceTimer is null)
        {
            _wheelDecodeDebounceTimer = DispatcherQueue.CreateTimer();
            _wheelDecodeDebounceTimer.IsRepeating = false;
            _wheelDecodeDebounceTimer.Interval = TimeSpan.FromMilliseconds(80);
            _wheelDecodeDebounceTimer.Tick += (_, _) =>
            {
                if (!_isClosed) RenderWheelFrame(allowHeavyDecode: true);
            };
        }
        _wheelDecodeDebounceTimer.Stop();
        _wheelDecodeDebounceTimer.Start();
    }

    private void RefreshVisibleWheelStates()
    {
        for (int i = 0; i < WheelPoolSize; i++)
        {
            var slot = _wheelSlots[i];
            if (slot is null || slot.BoundItemIndex < 0 || slot.BoundItemIndex >= _currentBucketItems.Length)
                continue;
            var item = _currentBucketItems[slot.BoundItemIndex];
            ApplyWheelStateGlyph(slot, item);
            slot.SubStatus.Text = FormatWheelSubStatus(item);
        }
    }

    private void RenderWheelFrame(bool allowHeavyDecode)
    {
        int count = _currentBucketItems.Length;
        bool isHistory = _activeTab == BilibiliTabKey.History;
        WheelSelectionFrame.Visibility = !isHistory && count > 0 ? Visibility.Visible : Visibility.Collapsed;
        WheelEmptyText.Visibility = !isHistory && count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (isHistory || count == 0)
        {
            for (int s = 0; s < WheelPoolSize; s++)
            {
                var sl = _wheelSlots[s];
                if (sl is null) continue;
                sl.Root.Visibility = Visibility.Collapsed;
                sl.BoundItemIndex = int.MinValue;
                sl.BoundItemKey = null;
                sl.Cover.CancelPending();
            }
            if (!isHistory)
                WheelEmptyText.Text = string.IsNullOrWhiteSpace(_railSearchQuery)
                    ? UiText.Get("当前分类暂无视频")
                    : UiText.Get("没有匹配搜索条件的视频");
            return;
        }

        // Fixed 9-slot window centered around round(visualIndex), strictly non-looping.
        int centerIdx = (int)Math.Round(_wheelVisualIndex);
        int windowStart = centerIdx - (WheelPoolSize / 2);

        for (int slotIdx = 0; slotIdx < WheelPoolSize; slotIdx++)
        {
            var slot = _wheelSlots[slotIdx];
            if (slot is null) continue;
            int itemIdx = windowStart + slotIdx;
            if (itemIdx < 0 || itemIdx >= count)
            {
                slot.Root.Visibility = Visibility.Collapsed;
                slot.BoundItemIndex = int.MinValue;
                slot.BoundItemKey = null;
                slot.Cover.CancelPending();
                continue;
            }

            var item = _currentBucketItems[itemIdx];
            var xf = BilibiliComparisonLayout.ComputeV3WheelTransform(_wheelVisualIndex, itemIdx, _wheelPitch);
            slot.Root.Visibility = xf.Opacity <= 0.01 ? Visibility.Collapsed : Visibility.Visible;
            slot.Translate.X = xf.TranslateX;
            slot.Translate.Y = xf.TranslateY;
            slot.Scale.ScaleX = xf.Scale;
            slot.Scale.ScaleY = xf.Scale;
            slot.Root.Opacity = xf.Opacity;

            bool isCenter = Math.Abs(itemIdx - _wheelVisualIndex) < 0.45;
            slot.Title.MaxLines = isCenter ? 2 : 1;
            slot.Title.FontWeight = isCenter ? FontWeights.SemiBold : FontWeights.Normal;
            slot.SubStatus.Opacity = isCenter ? 1.0 : 0.0;

            bool rebound = slot.BoundItemIndex != itemIdx || !string.Equals(slot.BoundItemKey, item.Key, StringComparison.Ordinal);
            if (rebound)
            {
                slot.BoundItemIndex = itemIdx;
                slot.BoundItemKey = item.Key;
                slot.Title.Text = string.IsNullOrWhiteSpace(item.Video.Title) ? item.Key : item.Video.Title;
                slot.SubStatus.Text = FormatWheelSubStatus(item);
                ApplyWheelStateGlyph(slot, item);
            }

            // Cover binding: cache-only during active rapid scroll, full decode on settle/idle.
            if (item.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper)
            {
                slot.Cover.ClearAll();
                slot.CoverFrame.Visibility = Visibility.Collapsed;
            }
            else
            {
                if (slot.CoverFrame.Visibility != Visibility.Visible)
                    slot.CoverFrame.Visibility = Visibility.Visible;
                if (rebound || allowHeavyDecode)
                {
                    var target = new DecodeTarget(240, 135, PreviewPurpose.BiliList);
                    _coordinator.TryGetDisplayCoverBytes(item.Video.CoverUrl, target.PixelWidth, out var bytes);
                    BindImageSlot(
                        slot.Cover,
                        isBiliCover: true,
                        identity: item.Video.CoverUrl ?? item.Key,
                        updatedUnix: 0,
                        url: item.Video.CoverUrl,
                        cachedBytes: bytes,
                        target: target,
                        cacheOnly: !allowHeavyDecode && _wheelAnimating);
                }
            }
        }
    }

    private void ApplyWheelStateGlyph(WheelSlotView slot, BilibiliHarvestItem item)
    {
        bool highContrast = ThemeService.Active.IsHighContrast;
        if (!string.IsNullOrWhiteSpace(item.ErrorMessage) && item.Candidates.Count == 0)
        {
            slot.StateGlyph.Visibility = Visibility.Collapsed;
            slot.StateIcon.Visibility = Visibility.Visible;
            slot.StateIcon.Glyph = "\uE7BA";
            slot.StateIcon.Foreground = highContrast ? _textPrimaryBrush : _dotConflictBrush;
            AutomationProperties.SetName(slot.Root, $"{item.Video.Title}, {UiText.Get("查找失败")}");
            return;
        }

        if (item.Bucket == BilibiliHarvestBucket.AlreadyOwned)
        {
            slot.StateGlyph.Visibility = Visibility.Collapsed;
            slot.StateIcon.Visibility = Visibility.Visible;
            slot.StateIcon.Glyph = "\uE8F1";
            slot.StateIcon.Foreground = highContrast ? _textPrimaryBrush : _dotExactBrush;
            AutomationProperties.SetName(slot.Root, $"{item.Video.Title}, {UiText.Get("已在库中")}");
            return;
        }

        slot.StateIcon.Visibility = Visibility.Collapsed;
        slot.StateGlyph.Visibility = Visibility.Visible;

        if (item.Bucket == BilibiliHarvestBucket.SuspectedCompilation && item.CompilationEntries is { Count: > 0 } comp)
        {
            int picked = comp.Count(e => e.SelectedWorkshopId is > 0);
            slot.StateGlyph.Text = picked > 0 ? $"✓ {picked}/{comp.Count}" : "○";
            slot.StateGlyph.Foreground = picked > 0 ? (highContrast ? _textPrimaryBrush : _dotExactBrush) : _textSecondaryBrush;
            AutomationProperties.SetName(slot.Root, $"{item.Video.Title}, {UiText.Format($"共{comp.Count}张，已选{picked}张")}");
            return;
        }

        if (item.ShouldSubscribe && item.SelectedWorkshopIds.Count > 0)
        {
            slot.StateGlyph.Text = "✓";
            slot.StateGlyph.Foreground = highContrast ? _textPrimaryBrush : _dotExactBrush;
            AutomationProperties.SetName(slot.Root, $"{item.Video.Title}, {UiText.Get("✓ 已选")}");
        }
        else if (item.CleanupIntent == CleanupIntent.ExplicitRemoval && item.ShouldCleanup)
        {
            slot.StateGlyph.Text = "−";
            slot.StateGlyph.Foreground = highContrast ? _textPrimaryBrush : _dotPendingBrush;
            AutomationProperties.SetName(slot.Root, $"{item.Video.Title}, {UiText.Get("只移出视频")}");
        }
        else if (item.SelectionIntent == CandidateSelectionIntent.ManualNone && item.CleanupIntent == CleanupIntent.ExplicitKeep)
        {
            slot.StateGlyph.Text = "−";
            slot.StateGlyph.Foreground = _textSecondaryBrush;
            AutomationProperties.SetName(slot.Root, $"{item.Video.Title}, {UiText.Get("已跳过")}");
        }
        else
        {
            slot.StateGlyph.Text = "○";
            slot.StateGlyph.Foreground = _textSecondaryBrush;
            AutomationProperties.SetName(slot.Root, $"{item.Video.Title}, {UiText.Get("还没选")}");
        }
    }

    private static string FormatWheelSubStatus(BilibiliHarvestItem item)
    {
        if (item.Bucket == BilibiliHarvestBucket.AlreadyOwned)
            return UiText.Get("已在库中");
        if (item.Bucket == BilibiliHarvestBucket.SuspectedCompilation && item.CompilationEntries is { Count: > 0 } comp)
        {
            int picked = comp.Count(e => e.SelectedWorkshopId is > 0);
            return UiText.Format($"共{comp.Count}张，已选{picked}张");
        }
        if (item.ShouldSubscribe && item.SelectedWorkshopIds.Count > 0)
        {
            ulong selId = item.SelectedWorkshopIds[0];
            var cand = item.Candidates.FirstOrDefault(c => c.Item.Id == selId);
            string sz = cand is not null && cand.Item.FileSizeBytes > 0
                ? " · " + BilibiliCompareViewModel.FormatFileSize(cand.Item.FileSizeBytes)
                : "";
            return UiText.Get("✓ 已选") + sz;
        }
        if (item.CleanupIntent == CleanupIntent.ExplicitRemoval && item.ShouldCleanup)
            return UiText.Get("只移出视频");
        if (item.SelectionIntent == CandidateSelectionIntent.ManualNone && item.CleanupIntent == CleanupIntent.ExplicitKeep)
            return UiText.Get("已跳过");
        return UiText.Get("还没选");
    }

    private void DisposeWheel()
    {
        StopWheelAnimation();
        if (_wheelSnapTimer is not null)
        {
            _wheelSnapTimer.Stop();
            _wheelSnapTimer = null;
        }
        if (_wheelDecodeDebounceTimer is not null)
        {
            _wheelDecodeDebounceTimer.Stop();
            _wheelDecodeDebounceTimer = null;
        }
        WheelRoot.PointerWheelChanged -= OnWheelPointerWheelChanged;
        for (int i = 0; i < _wheelSlots.Length; i++)
            _wheelSlots[i]?.Cover.ClearAll();
    }
}
