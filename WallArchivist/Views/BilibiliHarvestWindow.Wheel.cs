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
    private const int MinWheelPoolSize = BilibiliComparisonLayout.V3WheelPoolSlotCount;
    private const int MaxWheelPoolSize = 24;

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
        public bool HasDuplicateCue;
        public bool? LastIsSelected;
        public Visibility LastVisibility = Visibility.Visible;
        public double LastSubStatusOpacity = double.NaN;
    }

    private readonly List<WheelSlotView> _wheelSlots = new(MinWheelPoolSize);
    private readonly Dictionary<int, WheelSlotView> _wheelSlotByIndex = new(MaxWheelPoolSize);
    private readonly List<WheelSlotView> _wheelFreeSlots = new(MaxWheelPoolSize);
    private readonly RectangleGeometry _wheelClipGeometry = new();
    private readonly TranslateTransform _wheelSelectionTranslate = new();
    private double _wheelHeight = 420;
    private double _wheelPitch = 72;
    private double _wheelVisualIndex;
    private double _wheelAnimStartIndex;
    private double _wheelAnimTargetIndex;
    private long _wheelAnimStartTickMs;
    private int _wheelAnimDurationMs = 180;
    private bool _wheelAnimating;
    private bool _wheelTouchpadScrolling;
    private bool _wheelRenderHooked;
    private double _touchpadWheelAccum;
    private DispatcherQueueTimer? _wheelSnapTimer;
    private DispatcherQueueTimer? _wheelDecodeDebounceTimer;
    private DispatcherQueueTimer? _workspaceSyncDebounceTimer;
    private int _selectedWheelIndex = -1;
    private int _pendingWorkspaceBindIndex = -1;
    private BilibiliHarvestItem[] _currentBucketItems = [];

    private void InitializeWheel()
    {
        WheelSlotHost.Children.Clear();
        _wheelSlots.Clear();
        WheelSelectionFrame.RenderTransform = _wheelSelectionTranslate;
        EnsureWheelPoolCapacity(MinWheelPoolSize);

        WheelRoot.PointerWheelChanged += OnWheelPointerWheelChanged;
        UpdateWheelSlotGeometry();
    }

    private void EnsureWheelPoolCapacity(int required)
    {
        int target = Math.Clamp(required, MinWheelPoolSize, MaxWheelPoolSize);
        while (_wheelSlots.Count < target)
        {
            var slot = CreateWheelSlotView();
            _wheelSlots.Add(slot);
            WheelSlotHost.Children.Add(slot.Root);
        }
    }

    private WheelSlotView CreateWheelSlotView()
    {
        var coverSlot = CreateImageSlot(cornerRadius: 6, showErrorOverlay: false, preferredStretch: Stretch.UniformToFill);
        coverSlot.Frame.Width = _currentMetrics.WheelCoverWidth;
        coverSlot.Frame.Height = _currentMetrics.WheelCoverHeight;
        coverSlot.Frame.VerticalAlignment = VerticalAlignment.Center;

        var title = new TextBlock
        {
            FontSize = 13,
            LineHeight = 18,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            FontWeight = FontWeights.Normal,
            Foreground = _textPrimaryBrush,
            TextWrapping = TextWrapping.NoWrap,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };

        var subStatus = new TextBlock
        {
            FontSize = 11,
            LineHeight = 16,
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
            FontSize = 14,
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

        // Top-aligned slot positioned by bounded window TranslateY (zero top empty void!).
        var grid = new Grid
        {
            Padding = new Thickness(12, 2, 10, 2),
            ColumnSpacing = 10,
            VerticalAlignment = VerticalAlignment.Top,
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
                // Direct mouse click responds immediately without debounce delay.
                SelectWheelIndex(view.BoundItemIndex, animate: true, debounceWorkspace: false);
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
        double desiredPitch = _currentMetrics.AvailableWidth < 1440.0
            ? 66.0
            : (_currentMetrics.AvailableWidth < 1880.0 ? 74.0 : 82.0);
        _wheelPitch = Math.Clamp(desiredPitch, BilibiliComparisonLayout.V3WheelMinPitch, BilibiliComparisonLayout.V3WheelMaxPitch);
        WheelSelectionFrame.Height = Math.Max(58.0, Math.Round(_wheelPitch * 0.92));

        int visibleRows = Math.Max(1, (int)Math.Floor(available / _wheelPitch));
        EnsureWheelPoolCapacity(visibleRows + 2);

        double coverW = _currentMetrics.WheelCoverWidth;
        double coverH = Math.Min(_currentMetrics.WheelCoverHeight, Math.Max(40, _wheelPitch - 12));
        double fontSize = _currentMetrics.AvailableWidth < 1400 ? 12 : (_currentMetrics.AvailableWidth >= 1850 ? 14 : 13);
        double lineH = Math.Ceiling(fontSize + 3.0);

        for (int i = 0; i < _wheelSlots.Count; i++)
        {
            var slot = _wheelSlots[i];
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
        for (int i = 0; i < _wheelSlots.Count; i++)
        {
            var slot = _wheelSlots[i];
            slot.Title.Foreground = _textPrimaryBrush;
            slot.SubStatus.Foreground = _textSecondaryBrush;
            slot.Cover.Skeleton.Background = _skeletonBrush;
            if (slot.BoundItemIndex >= 0 && slot.BoundItemIndex < _currentBucketItems.Length)
            {
                var item = _currentBucketItems[slot.BoundItemIndex];
                ApplyWheelStateGlyph(slot, item);
                ApplyWheelSubStatus(slot, item);
            }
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
            _wheelTouchpadScrolling = false;
            MoveWheelTargetBy(steps, debounceWorkspace: true);
            return;
        }

        // Precision touchpad: accumulate smooth deltas, keep cache-only decoding during gesture,
        // and debounce right-workspace rebuild + snap after 80 ms idle.
        _wheelTouchpadScrolling = true;
        _touchpadWheelAccum += -delta / 120.0;
        double target = Math.Clamp(_wheelVisualIndex + _touchpadWheelAccum, 0, _currentBucketItems.Length - 1);
        _touchpadWheelAccum = 0;
        int nearest = (int)Math.Round(target);
        _wheelVisualIndex = target;
        if (nearest != _selectedWheelIndex)
            SetLogicalSelection(nearest, debounceWorkspace: true);
        RenderWheelFrame(allowHeavyDecode: false);

        if (_wheelSnapTimer is null)
        {
            _wheelSnapTimer = DispatcherQueue.CreateTimer();
            _wheelSnapTimer.IsRepeating = false;
            _wheelSnapTimer.Interval = TimeSpan.FromMilliseconds(80);
            _wheelSnapTimer.Tick += OnWheelSnapTimerTick;
        }
        _wheelSnapTimer.Stop();
        _wheelSnapTimer.Start();
    }

    private void OnWheelSnapTimerTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        _wheelTouchpadScrolling = false;
        if (_isClosed || _isHidden || _currentBucketItems.Length == 0) return;
        int snapIdx = Math.Clamp((int)Math.Round(_wheelVisualIndex), 0, _currentBucketItems.Length - 1);
        SelectWheelIndex(snapIdx, animate: true, debounceWorkspace: true);
    }

    private void MoveWheelTargetBy(int stepDelta, bool debounceWorkspace = true)
    {
        if (_currentBucketItems.Length == 0) return;
        int baseIdx = _selectedWheelIndex >= 0 ? _selectedWheelIndex : 0;
        int next = Math.Clamp(baseIdx + stepDelta, 0, _currentBucketItems.Length - 1);
        if (next == baseIdx && Math.Abs(_wheelVisualIndex - baseIdx) < 0.01) return;
        SelectWheelIndex(next, animate: true, debounceWorkspace: debounceWorkspace);
    }

    private void SelectWheelIndex(int index, bool animate, bool debounceWorkspace = false)
    {
        if (_currentBucketItems.Length == 0)
        {
            _selectedWheelIndex = -1;
            _pendingWorkspaceBindIndex = -1;
            _wheelVisualIndex = 0;
            StopWheelAnimation();
            RenderWheelFrame(allowHeavyDecode: false);
            return;
        }

        int clamped = Math.Clamp(index, 0, _currentBucketItems.Length - 1);
        bool itemChanged = clamped != _selectedWheelIndex;
        SetLogicalSelection(clamped, debounceWorkspace: debounceWorkspace);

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
        _wheelAnimDurationMs = distance <= 1.1 ? 160 : Math.Min(240, (int)Math.Round(160 + (distance - 1) * 24));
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

    private void SetLogicalSelection(int index, bool debounceWorkspace)
    {
        _selectedWheelIndex = index;
        if (index < 0 || index >= _currentBucketItems.Length)
            return;

        var item = _currentBucketItems[index];
        _lastKeyPerTab[_activeTab] = item.Key;
        UpdateRailJumpCounter();

        if (!debounceWorkspace)
        {
            _workspaceSyncDebounceTimer?.Stop();
            _pendingWorkspaceBindIndex = -1;
            BindWorkspaceForItem(item);
            return;
        }

        // 80ms debounce during rapid wheel/keyboard scrolling prevents rebuilding all candidate cards per tick.
        _pendingWorkspaceBindIndex = index;
        if (_workspaceSyncDebounceTimer is null)
        {
            _workspaceSyncDebounceTimer = DispatcherQueue.CreateTimer();
            _workspaceSyncDebounceTimer.IsRepeating = false;
            _workspaceSyncDebounceTimer.Interval = TimeSpan.FromMilliseconds(80);
            _workspaceSyncDebounceTimer.Tick += OnWorkspaceSyncDebounceTick;
        }
        _workspaceSyncDebounceTimer.Stop();
        _workspaceSyncDebounceTimer.Start();
    }

    private void OnWorkspaceSyncDebounceTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (_isClosed || _isHidden) return;
        int target = _pendingWorkspaceBindIndex;
        _pendingWorkspaceBindIndex = -1;
        if (target >= 0 && target < _currentBucketItems.Length && target == _selectedWheelIndex)
            BindWorkspaceForItem(_currentBucketItems[target]);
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
        RenderWheelFrame(allowHeavyDecode: t >= 1.0 && !_wheelTouchpadScrolling);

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
            _wheelDecodeDebounceTimer.Tick += OnWheelDecodeDebounceTick;
        }
        _wheelDecodeDebounceTimer.Stop();
        _wheelDecodeDebounceTimer.Start();
    }

    private void OnWheelDecodeDebounceTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (!_isClosed && !_isHidden && !_wheelTouchpadScrolling)
            RenderWheelFrame(allowHeavyDecode: true);
    }

    private void RefreshVisibleWheelStates()
    {
        for (int i = 0; i < _wheelSlots.Count; i++)
        {
            var slot = _wheelSlots[i];
            if (slot.BoundItemIndex < 0 || slot.BoundItemIndex >= _currentBucketItems.Length)
                continue;
            var item = _currentBucketItems[slot.BoundItemIndex];
            ApplyWheelStateGlyph(slot, item);
            ApplyWheelSubStatus(slot, item);
            bool isSelected = Math.Abs(slot.BoundItemIndex - _wheelVisualIndex) < 0.45;
            double nextSubOpacity = (isSelected || slot.HasDuplicateCue) ? 1.0 : 0.0;
            if (slot.LastSubStatusOpacity != nextSubOpacity)
            {
                slot.SubStatus.Opacity = nextSubOpacity;
                slot.LastSubStatusOpacity = nextSubOpacity;
            }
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
            for (int s = 0; s < _wheelSlots.Count; s++)
            {
                var sl = _wheelSlots[s];
                if (sl.LastVisibility != Visibility.Collapsed)
                {
                    sl.Root.Visibility = Visibility.Collapsed;
                    sl.LastVisibility = Visibility.Collapsed;
                }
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

        double viewportH = _wheelHeight > 60 ? _wheelHeight : 420;
        var window = BilibiliComparisonLayout.ComputeV3BoundedWheelWindow(
            _wheelVisualIndex, count, viewportH, _wheelPitch);
        EnsureWheelPoolCapacity(window.VisibleRows + 2);

        // Position selection frame cleanly over the active row (flush to top on item #1, flush to bottom at end).
        double frameOffset = Math.Max(0.0, (window.SlotPitch - WheelSelectionFrame.Height) / 2.0);
        _wheelSelectionTranslate.Y = window.SelectionTopY + frameOffset;

        int firstItem = Math.Max(0, (int)Math.Floor(window.StartIndex) - 1);
        int lastItem = Math.Min(count - 1, (int)Math.Ceiling(window.StartIndex) + window.VisibleRows);
        int neededCount = Math.Max(0, lastItem - firstItem + 1);
        EnsureWheelPoolCapacity(neededCount);

        // Recycle slots by item.Key using reusable scratch collections (0 per-frame heap allocations).
        _wheelSlotByIndex.Clear();
        _wheelFreeSlots.Clear();
        for (int s = 0; s < _wheelSlots.Count; s++)
        {
            var sl = _wheelSlots[s];
            int boundIdx = sl.BoundItemIndex;
            if (boundIdx >= firstItem
                && boundIdx <= lastItem
                && boundIdx < count
                && string.Equals(sl.BoundItemKey, _currentBucketItems[boundIdx].Key, StringComparison.Ordinal)
                && !_wheelSlotByIndex.ContainsKey(boundIdx))
            {
                _wheelSlotByIndex[boundIdx] = sl;
            }
            else
            {
                _wheelFreeSlots.Add(sl);
            }
        }

        bool isScrolling = _wheelAnimating || _wheelTouchpadScrolling;
        int freeCursor = 0;

        for (int itemIdx = firstItem; itemIdx <= lastItem; itemIdx++)
        {
            if (!_wheelSlotByIndex.TryGetValue(itemIdx, out var slot))
            {
                if (freeCursor >= _wheelFreeSlots.Count) break;
                slot = _wheelFreeSlots[freeCursor++];
            }

            var item = _currentBucketItems[itemIdx];
            var xf = BilibiliComparisonLayout.ComputeV3BoundedWheelTransform(
                window, _wheelVisualIndex, itemIdx, viewportH);
            var nextVis = xf.Opacity <= 0.01 ? Visibility.Collapsed : Visibility.Visible;
            if (slot.LastVisibility != nextVis)
            {
                slot.Root.Visibility = nextVis;
                slot.LastVisibility = nextVis;
            }
            slot.Translate.X = xf.TranslateX;
            slot.Translate.Y = xf.TranslateY;
            slot.Scale.ScaleX = xf.Scale;
            slot.Scale.ScaleY = xf.Scale;
            slot.Root.Opacity = xf.Opacity;

            bool isSelected = Math.Abs(itemIdx - _wheelVisualIndex) < 0.45;
            if (slot.LastIsSelected != isSelected)
            {
                slot.LastIsSelected = isSelected;
                slot.Title.MaxLines = 1;
                slot.Title.FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal;
            }

            bool rebound = slot.BoundItemIndex != itemIdx || !string.Equals(slot.BoundItemKey, item.Key, StringComparison.Ordinal);
            if (rebound)
            {
                slot.BoundItemIndex = itemIdx;
                slot.BoundItemKey = item.Key;
                string titleText = string.IsNullOrWhiteSpace(item.Video.Title) ? item.Key : item.Video.Title;
                slot.Title.Text = titleText;
                ToolTipService.SetToolTip(slot.Title, titleText);
                ApplyWheelSubStatus(slot, item);
                ApplyWheelStateGlyph(slot, item);
            }
            double nextSubOpacity = (isSelected || slot.HasDuplicateCue) ? 1.0 : 0.0;
            if (slot.LastSubStatusOpacity != nextSubOpacity)
            {
                slot.SubStatus.Opacity = nextSubOpacity;
                slot.LastSubStatusOpacity = nextSubOpacity;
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
                    var target = new DecodeTarget(320, 180, PreviewPurpose.BiliList);
                    bool scrollingCacheOnly = !allowHeavyDecode && isScrolling;
                    byte[]? bytes = null;
                    if (!scrollingCacheOnly)
                        _coordinator.TryGetDisplayCoverBytes(item.Video.CoverUrl, target.PixelWidth, out bytes);
                    BindImageSlot(
                        slot.Cover,
                        isBiliCover: true,
                        identity: item.Video.CoverUrl ?? item.Key,
                        updatedUnix: 0,
                        url: item.Video.CoverUrl,
                        cachedBytes: bytes,
                        target: target,
                        cacheOnly: scrollingCacheOnly,
                        priorityOverride: ImageFetchPriority.P1);
                }
            }
        }

        // Hide any remaining unused pooled slots.
        for (int f = freeCursor; f < _wheelFreeSlots.Count; f++)
        {
            var sl = _wheelFreeSlots[f];
            if (sl.LastVisibility != Visibility.Collapsed)
            {
                sl.Root.Visibility = Visibility.Collapsed;
                sl.LastVisibility = Visibility.Collapsed;
            }
            sl.BoundItemIndex = int.MinValue;
            sl.BoundItemKey = null;
            sl.Cover.CancelPending();
        }
        _wheelSlotByIndex.Clear();
        _wheelFreeSlots.Clear();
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
            AutomationProperties.SetName(slot.Root, $"{item.Video.Title}, {BilibiliCompareViewModel.FormatCompilationSelectionSummary(comp.Count, picked)}");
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

    private void ApplyWheelSubStatus(WheelSlotView slot, BilibiliHarvestItem item)
    {
        string baseStatus = FormatWheelSubStatus(item);
        if (item.Bucket is BilibiliHarvestBucket.IgnoredNonWallpaper or BilibiliHarvestBucket.SuspectedCompilation)
        {
            slot.HasDuplicateCue = false;
            slot.SubStatus.Text = baseStatus;
            slot.SubStatus.Foreground = _textSecondaryBrush;
            slot.SubStatus.FontWeight = FontWeights.Normal;
            return;
        }

        var selectedPeer = _coordinator.GetSelectedDuplicatePeer(item.Key);
        if (selectedPeer is { HasDifferentWorkshopId: true })
        {
            slot.HasDuplicateCue = true;
            slot.SubStatus.Text = UiText.Get("重复版本") + " · " + baseStatus;
            slot.SubStatus.Foreground = _dotPendingBrush;
            slot.SubStatus.FontWeight = FontWeights.SemiBold;
            return;
        }

        if (selectedPeer is not null || _coordinator.GetDuplicateWallpaperPeers(item.Key).Length > 0)
        {
            slot.HasDuplicateCue = true;
            slot.SubStatus.Text = UiText.Get("同款重复") + " · " + baseStatus;
            slot.SubStatus.Foreground = _dotPendingBrush;
            slot.SubStatus.FontWeight = FontWeights.Normal;
            return;
        }

        slot.HasDuplicateCue = false;
        slot.SubStatus.Text = baseStatus;
        slot.SubStatus.Foreground = _textSecondaryBrush;
        slot.SubStatus.FontWeight = FontWeights.Normal;
    }

    private static string FormatWheelSubStatus(BilibiliHarvestItem item)
    {
        if (item.Bucket == BilibiliHarvestBucket.AlreadyOwned)
            return UiText.Get("已在库中");
        if (item.Bucket == BilibiliHarvestBucket.SuspectedCompilation && item.CompilationEntries is { Count: > 0 } comp)
        {
            int picked = comp.Count(e => e.SelectedWorkshopId is > 0);
            return BilibiliCompareViewModel.FormatCompilationSelectionSummary(comp.Count, picked);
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

    private void StopWheelTimersForHide()
    {
        StopWheelAnimation();
        _wheelTouchpadScrolling = false;
        _wheelSnapTimer?.Stop();
        _wheelDecodeDebounceTimer?.Stop();
        _workspaceSyncDebounceTimer?.Stop();
        _pendingWorkspaceBindIndex = -1;
    }

    private void ClearWheelSlotImagesForHide()
    {
        for (int i = 0; i < _wheelSlots.Count; i++)
        {
            var slot = _wheelSlots[i];
            slot.BoundItemIndex = int.MinValue;
            slot.BoundItemKey = null;
            slot.Cover.ClearAll();
        }
    }

    private void DisposeWheel()
    {
        StopWheelTimersForHide();
        if (_wheelSnapTimer is not null)
        {
            _wheelSnapTimer.Stop();
            _wheelSnapTimer.Tick -= OnWheelSnapTimerTick;
            _wheelSnapTimer = null;
        }
        if (_wheelDecodeDebounceTimer is not null)
        {
            _wheelDecodeDebounceTimer.Stop();
            _wheelDecodeDebounceTimer.Tick -= OnWheelDecodeDebounceTick;
            _wheelDecodeDebounceTimer = null;
        }
        if (_workspaceSyncDebounceTimer is not null)
        {
            _workspaceSyncDebounceTimer.Stop();
            _workspaceSyncDebounceTimer.Tick -= OnWorkspaceSyncDebounceTick;
            _workspaceSyncDebounceTimer = null;
        }
        WheelRoot.PointerWheelChanged -= OnWheelPointerWheelChanged;
        for (int i = 0; i < _wheelSlots.Count; i++)
            ReleaseImageSlot(_wheelSlots[i].Cover);
        _wheelSlots.Clear();
    }
}
