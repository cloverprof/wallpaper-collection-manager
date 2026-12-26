using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using WallArchivist.Services;
using Windows.System;
using Windows.UI.Core;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    private readonly List<CandidateCardView> _cardPool = [];
    private readonly List<CandidateCardView> _activeCards = [];
    private BilibiliComparisonPlan? _currentWorkspacePlan;
    private string? _currentWorkspacePlanItemKey;
    private bool _foldedCandidatesExpanded;
    private string? _foldedExpandedForItemKey;
    private bool? _userPrefersCompact;
    private bool _currentGridIsCompact;
    private int _currentGridColumns = 4;
    private int _focusedCandidateIndex = -1;
    private int _hoveredCandidateIndex = -1;
    private ulong _pulseWorkshopId;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _pulseTimer;
    private BilibiliV3GridPlan _lastGridPlan;
    private Grid? _activeCandidateGrid;

    private void DetachActiveCandidateGridHandlers()
    {
        if (_activeCandidateGrid is not { } grid) return;
        _activeCandidateGrid = null;
        grid.PointerWheelChanged -= OnCandidateGridWheel;
        grid.KeyDown -= OnCandidateGridKeyDown;
    }

    private void OnCandidateViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isClosed) return;
        ScheduleLayoutSync();
    }

    private void ArrangeCandidateGrid(bool force)
    {
        if (_activeTab == BilibiliTabKey.History || CurrentItem is not { } item) return;
        double width = ResolveCandidateViewportWidth();
        if (width <= 0) return;

        bool isComp = item.Bucket == BilibiliHarvestBucket.SuspectedCompilation
            || (item.CompilationEntries is { Count: > 0 });
        int count = isComp ? (item.CompilationEntries?.Count ?? item.Candidates.Count) : item.Candidates.Count;
        var plan = BilibiliComparisonLayout.ComputeV3GridPlan(width, count, _userPrefersCompact);
        if (!force && plan == _lastGridPlan) return;
        _lastGridPlan = plan;
        _currentGridIsCompact = plan.IsCompact;
        _currentGridColumns = Math.Max(1, plan.Columns);
        UpdateDensityToggleVisuals();

        var snap = _coordinator.GetWorkspaceSnapshot(item.Key);
        if (snap is null) return;
        if (isComp) RenderCompilationWorkspace(item, snap);
        else RenderCandidateGrid(item, snap);
    }

    private double ResolveCandidateViewportWidth()
    {
        double vw = CandidateScrollViewer.ViewportWidth;
        if (vw > 40) return Math.Max(120, vw - CandidateScrollViewer.Padding.Left - CandidateScrollViewer.Padding.Right);
        return Math.Max(120, _currentMetrics.WorkspaceWidth - 40);
    }

    private void RenderCandidateGrid(BilibiliHarvestItem item, WorkbenchWorkspaceSnapshot snap)
    {
        DetachActiveCandidateGridHandlers();
        ReleaseActiveCards();
        ReleaseCompilationSlots();
        CandidateGridHost.Children.Clear();
        CandidateGridHost.RowDefinitions.Clear();
        CandidateGridHost.ColumnDefinitions.Clear();
        _focusedCandidateIndex = -1;
        _hoveredCandidateIndex = -1;

        var eval = snap.Evaluation;
        var plan = _currentWorkspacePlan = BilibiliComparisonPlan.Build(item, eval);
        _currentWorkspacePlanItemKey = item.Key;
        if (!string.Equals(_foldedExpandedForItemKey, item.Key, StringComparison.Ordinal))
        {
            _foldedCandidatesExpanded = false;
            _foldedExpandedForItemKey = item.Key;
        }
        int count = plan.Items.Length;

        var outer = new StackPanel { Spacing = 10 };
        bool showSearchRow = snap.Bucket is BilibiliHarvestBucket.Unmatched
            or BilibiliHarvestBucket.SuspectedFakeCloudOnly
            || (count == 0 && snap.Bucket != BilibiliHarvestBucket.IgnoredNonWallpaper);
        WorkspaceSearchHost.Visibility = showSearchRow ? Visibility.Visible : Visibility.Collapsed;

        if (count == 0)
        {
            if (snap.Bucket != BilibiliHarvestBucket.IgnoredNonWallpaper)
            {
                outer.Children.Add(new TextBlock
                {
                    Text = UiText.Get("没找到对应的工坊作品"),
                    FontSize = 14,
                    Foreground = _textSecondaryBrush,
                    Margin = new Thickness(4, 24, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Center
                });
            }
            CandidateGridHost.Children.Add(outer);
            UpdateFailedImageRetryButton();
            return;
        }

        // Primary candidates render immediately; folded candidates stay collapsed with ZERO eager image requests!
        var visibleList = _foldedCandidatesExpanded
            ? plan.Items
            : plan.PrimaryItems;
        int visibleCount = visibleList.Length;

        int minVisual = Preferences.GetPolicyForBucket(item.Bucket).MinVisualPercent;
        if (plan.EligibleCount == 0 && visibleCount > 0 && minVisual > 0)
        {
            float? bestVisual = plan.Items
                .Select(p => p.Candidate.VisualScore)
                .Where(v => v.HasValue)
                .OrderByDescending(v => v!.Value)
                .FirstOrDefault();
            if (bestVisual.HasValue)
            {
                string pctStr = BilibiliCandidateRanker.FormatVisualPercentForGate(bestVisual.Value, minVisual);
                outer.Children.Add(new TextBlock
                {
                    Text = UiText.Format($"最高封面相似度 {pctStr}，当前筛选要求 {minVisual}%。"),
                    FontSize = 13,
                    Foreground = _dotPendingBrush,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(2, 0, 2, 2)
                });
            }
        }

        double availWidth = ResolveCandidateViewportWidth();
        var gridPlan = BilibiliComparisonLayout.ComputeV3GridPlan(availWidth, Math.Max(1, visibleCount), _userPrefersCompact);
        _lastGridPlan = gridPlan;
        _currentGridIsCompact = gridPlan.IsCompact;
        _currentGridColumns = Math.Max(1, gridPlan.Columns);
        UpdateDensityToggleVisuals();

        var grid = new Grid
        {
            ColumnSpacing = gridPlan.Gap,
            RowSpacing = gridPlan.Gap,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        for (int c = 0; c < gridPlan.Columns; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int r = 0; r < gridPlan.Rows; r++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        double scale = Root.XamlRoot?.RasterizationScale ?? 1.0;
        double squareSide = gridPlan.SquareSide > 0 ? gridPlan.SquareSide : Math.Max(160, gridPlan.CardWidth - (gridPlan.IsCompact ? 16 : 20));
        var wsTarget = BilibiliComparisonLayout.ResolveWorkshopListDecodeTarget(squareSide, scale);

        for (int i = 0; i < visibleCount; i++)
        {
            var pres = visibleList[i];
            var card = RentCardView();
            BindCandidateCard(card, item, pres, plan.Highlights, minVisual, gridPlan.IsCompact, squareSide, wsTarget, pres.DisplayRank);
            Grid.SetRow(card.Frame, i / gridPlan.Columns);
            Grid.SetColumn(card.Frame, i % gridPlan.Columns);
            grid.Children.Add(card.Frame);
            _activeCards.Add(card);

            if (_pulseWorkshopId != 0 && pres.WorkshopId == _pulseWorkshopId)
                ApplyCardPulseVisual(card, true);
        }

        outer.Children.Add(grid);

        if (plan.FoldedItems.Length > 0)
        {
            int foldedCount = plan.FoldedItems.Length;
            var toggleBtn = new Button
            {
                Content = _foldedCandidatesExpanded
                    ? UiText.Get("收起其他搜索结果")
                    : UiText.Format($"查看其他搜索结果 ({foldedCount})"),
                Height = 32,
                Padding = new Thickness(12, 0, 12, 0),
                CornerRadius = new CornerRadius(6),
                FontSize = 13,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            toggleBtn.Click += (_, _) =>
            {
                _foldedCandidatesExpanded = !_foldedCandidatesExpanded;
                _foldedExpandedForItemKey = item.Key;
                RenderCandidateGrid(item, snap);
            };
            outer.Children.Add(toggleBtn);
        }

        CandidateGridHost.Children.Add(outer);
        _activeCandidateGrid = grid;
        grid.PointerWheelChanged += OnCandidateGridWheel;
        grid.KeyDown += OnCandidateGridKeyDown;
        UpdateFailedImageRetryButton();
    }

    private void OnCandidateGridWheel(object sender, PointerRoutedEventArgs e)
    {
        bool ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(CoreVirtualKeyStates.Down);
        if (!ctrl) return;
        int delta = e.GetCurrentPoint(CandidateGridHost).Properties.MouseWheelDelta;
        if (delta == 0) return;
        e.Handled = true;
        SetCompactMode(delta < 0);
    }

    private void OnCandidateGridKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_activeCards.Count == 0) return;
        int cur = _focusedCandidateIndex >= 0 ? _focusedCandidateIndex : 0;
        int next = e.Key switch
        {
            VirtualKey.Right => Math.Min(_activeCards.Count - 1, cur + 1),
            VirtualKey.Left => Math.Max(0, cur - 1),
            VirtualKey.Down => Math.Min(_activeCards.Count - 1, cur + _currentGridColumns),
            VirtualKey.Up => Math.Max(0, cur - _currentGridColumns),
            _ => -1
        };
        if (next < 0) return;
        e.Handled = true;
        _focusedCandidateIndex = next;
        _activeCards[next].Frame.Focus(FocusState.Keyboard);
    }

    private void SetCompactMode(bool? compact)
    {
        _userPrefersCompact = compact;
        ArrangeCandidateGrid(force: true);
    }

    private void TriggerCardHighlightPulse(ulong workshopId)
    {
        _pulseWorkshopId = workshopId;
        foreach (var card in _activeCards)
        {
            if (card.Presentation?.WorkshopId == workshopId)
            {
                card.Frame.StartBringIntoView();
                ApplyCardPulseVisual(card, true);
            }
        }
        foreach (var comp in _activeCompilationCards)
        {
            if (comp.WorkshopId == workshopId)
            {
                comp.Frame.StartBringIntoView();
                comp.Frame.Background = _selectedTintBrush;
                comp.Frame.BorderBrush = _tabAccentLineBrush;
            }
        }
        if (_pulseTimer is null)
        {
            _pulseTimer = DispatcherQueue.CreateTimer();
            _pulseTimer.IsRepeating = false;
            _pulseTimer.Interval = TimeSpan.FromMilliseconds(600);
            _pulseTimer.Tick += OnPulseTimerTick;
        }
        _pulseTimer.Stop();
        _pulseTimer.Start();
    }

    private void OnPulseTimerTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (_isClosed) return;
        _pulseWorkshopId = 0;
        foreach (var card in _activeCards)
            ApplyCardPulseVisual(card, false);
        foreach (var comp in _activeCompilationCards)
        {
            comp.Frame.Background = comp.IsSelected ? _selectedTintBrush : _cardBrush;
            comp.Frame.BorderBrush = comp.IsSelected ? _tabAccentLineBrush : _borderHairlineBrush;
        }
    }

    private void StopPulseTimerForHide()
    {
        _pulseTimer?.Stop();
        _pulseWorkshopId = 0;
    }

    private void DisposePulseTimer()
    {
        if (_pulseTimer is null) return;
        _pulseTimer.Stop();
        _pulseTimer.Tick -= OnPulseTimerTick;
        _pulseTimer = null;
    }

    private void ReleaseActiveCards()
    {
        foreach (var card in _activeCards)
        {
            if (card.Frame.Parent is Panel parent)
                parent.Children.Remove(card.Frame);
            card.Clear();
            if (_cardPool.Count < 48)
            {
                _cardPool.Add(card);
            }
            else
            {
                card.Dispose();
                ReleaseImageSlot(card.Cover);
            }
        }
        _activeCards.Clear();
    }

    private CandidateCardView RentCardView()
    {
        if (_cardPool.Count > 0)
        {
            int last = _cardPool.Count - 1;
            var view = _cardPool[last];
            _cardPool.RemoveAt(last);
            return view;
        }
        return CreateCandidateCardView();
    }

    private int ResolveInspectorCandidateIndex(BilibiliHarvestItem item)
    {
        var plan = _currentWorkspacePlan is { } cached && string.Equals(_currentWorkspacePlanItemKey, item.Key, StringComparison.Ordinal)
            ? cached
            : BilibiliComparisonPlan.Build(item, _coordinator.EvaluateItem(item));
        if (plan.TotalCount == 0) return -1;
        if (_focusedCandidateIndex >= 0 && _focusedCandidateIndex < plan.TotalCount)
            return _focusedCandidateIndex;
        if (_hoveredCandidateIndex >= 0 && _hoveredCandidateIndex < plan.TotalCount)
            return _hoveredCandidateIndex;
        if (item.SelectedWorkshopIds.Count > 0)
        {
            int selRank = plan.FindDisplayRank(item.SelectedWorkshopIds[0]);
            if (selRank >= 0) return selRank;
        }
        return 0;
    }
}
