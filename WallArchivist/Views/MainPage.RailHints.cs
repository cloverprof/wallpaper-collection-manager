using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using WallArchivist.Services;
using Windows.Foundation;
using Windows.UI.ViewManagement;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private readonly RailHintStateMachine _railHintState = new();
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _railHintTimer;
    private readonly Dictionary<string, (FrameworkElement Element, Func<(string Title, string Description)> Resolve, TextBlock? TrailingIcon)> _railHintTargets = new(StringComparer.Ordinal);
    private readonly HashSet<TextBlock> _activeTrailingIcons = [];
    private readonly List<Action> _railHintDetachActions = [];
    private readonly List<Action> _pinnedHintDetachActions = [];
    private readonly List<string> _pinnedHintIds = [];
    private bool _railHintsInitialized;
    private bool _railPaneAnimating;
    private bool _railFlyoutOpen;
    private bool _windowActive = true;
    private int _pinnedHintCounter;
    private Storyboard? _railHintFadeIn;
    private PointerEventHandler? _railHintPressedHandler;

    private void InitializeRailHints()
    {
        if (_railHintsInitialized || RailHintCard is null || RailRoot is null) return;
        _railHintsInitialized = true;

        _railHintTimer = DispatcherQueue.CreateTimer();
        _railHintTimer.IsRepeating = false;
        _railHintTimer.Tick += RailHintTimer_Tick;

        _railHintPressedHandler = (_, _) => DismissRailHintImmediate();

        RegisterStaticRailHint("icon", EditIconButton,
            () => (UiText.Get("更换应用图标"), UiText.Get("从本地图片选择新的应用图标。")));
        RegisterStaticRailHint("folders", ClassificationToggle,
            () => (UiText.Get("分类目录"), UiText.Get("按作品、角色、作者或色调浏览。")));
        RegisterStaticRailHint("all", AllWallpapersTab,
            () => (UiText.Get("全部壁纸"), UiText.Get("平铺浏览当前筛选范围内的壁纸。")));
        RegisterStaticRailHint("sets", WallpaperSetsToggle,
            () => (UiText.Get("壁纸集"), WallpaperSetsToggle.IsChecked == true
                ? UiText.Get("关闭壁纸集，返回壁纸库。")
                : UiText.Get("统一管理手动壁纸集与智能筛选集。")));
        RegisterStaticRailHint("subscribe", SubscribeWorkshopButton,
            () => (UiText.Get("搜索与订阅"), UiText.Get("搜索工坊、粘贴链接或从截图找壁纸。")),
            SubscribeWorkshopTrailingIcon);
        RegisterStaticRailHint("bilibili", BilibiliHarvestButton,
            () => (UiText.Get("B 站收藏导入"), UiText.Get("在新窗口中匹配收藏视频里的壁纸。")),
            BilibiliHarvestTrailingIcon);
        RegisterStaticRailHint("checkWorkshop", CheckWorkshopButton,
            () => (UiText.Get("检查新订阅"), UiText.Get("检查 Steam 已下载的新壁纸。")));
        RegisterStaticRailHint("pendingReview", PendingReviewButton, ResolvePendingReviewHint);
        RegisterStaticRailHint("tagOrganizer", TagOrganizerToggle,
            () => (UiText.Get("标签整理"), UiText.Get("进入多选赋标或画笔快速整理模式。")));
        RegisterStaticRailHint("batchRename", GalleryNamingButton,
            () => (UiText.Get("批量改名"), UiText.Get("预览显示名和前缀，再决定是否应用。")),
            GalleryNamingTrailingIcon);
        RegisterStaticRailHint("rulesData", ClassificationDataButton,
            () => (UiText.Get("规则与数据"), UiText.Get("分类规则、色调扫描、库检查与使用统计。")),
            ClassificationDataTrailingIcon);
        RegisterStaticRailHint("playlists", SchedulePlayButton, ResolvePlaylistsHint,
            SchedulePlayTrailingIcon);
        RegisterStaticRailHint("playbackStatus", PlaybackStatusText, ResolvePlaybackStatusHint);
        RegisterStaticRailHint("wallpaperConfig", WallpaperConfigButton, ResolveWallpaperConfigHint,
            WallpaperConfigTrailingIcon);
        RegisterStaticRailHint("engine", OpenWallpaperEngineButton,
            () => ("Wallpaper Engine", UiText.Get("打开或切换到 Wallpaper Engine。")),
            OpenWallpaperEngineTrailingIcon);
        RegisterStaticRailHint("settings", SettingsButton,
            () => (UiText.Get("设置"), UiText.Get("外观、语言、备份迁移、指南与更新。")),
            SettingsTrailingIcon);

        if (RailScrollViewer is not null)
            RailScrollViewer.ViewChanged += RailScrollViewer_ViewChanged;

        Shell.PaneOpening += Shell_PaneOpening;
        Shell.PaneOpened += Shell_PaneOpened;
        Shell.PaneClosing += Shell_PaneClosing;
        Shell.PaneClosed += Shell_PaneClosed;

        if (ClassificationDataButton.Flyout is { } dataFlyout)
        {
            dataFlyout.Opening += RailFlyout_Opening;
            dataFlyout.Closed += RailFlyout_Closed;
        }

        App.Current.MainWindow.Activated += MainWindow_ActivatedForRailHints;
        ThemeService.Active.ThemeChanged += RailHints_ThemeChanged;
        ApplyTrailingIconVisuals();
    }

    private void ReleaseRailHints()
    {
        if (!_railHintsInitialized) return;
        _railHintsInitialized = false;

        DismissRailHintImmediate();
        if (_railHintTimer is not null)
        {
            _railHintTimer.Stop();
            _railHintTimer.Tick -= RailHintTimer_Tick;
            _railHintTimer = null;
        }

        _railHintFadeIn?.Stop();
        _railHintFadeIn = null;

        DetachPinnedRailHints();
        foreach (var detach in _railHintDetachActions)
            detach();
        _railHintDetachActions.Clear();
        _railHintTargets.Clear();
        _activeTrailingIcons.Clear();

        if (RailScrollViewer is not null)
            RailScrollViewer.ViewChanged -= RailScrollViewer_ViewChanged;

        Shell.PaneOpening -= Shell_PaneOpening;
        Shell.PaneOpened -= Shell_PaneOpened;
        Shell.PaneClosing -= Shell_PaneClosing;
        Shell.PaneClosed -= Shell_PaneClosed;

        if (ClassificationDataButton.Flyout is { } dataFlyout)
        {
            dataFlyout.Opening -= RailFlyout_Opening;
            dataFlyout.Closed -= RailFlyout_Closed;
        }

        App.Current.MainWindow.Activated -= MainWindow_ActivatedForRailHints;
        ThemeService.Active.ThemeChanged -= RailHints_ThemeChanged;
        _railHintPressedHandler = null;
    }

    private void RegisterStaticRailHint(
        string id,
        FrameworkElement element,
        Func<(string Title, string Description)> resolver,
        TextBlock? trailingIcon = null)
    {
        AttachRailHintTarget(id, element, resolver, trailingIcon, _railHintDetachActions);
        var (_, desc) = resolver();
        AutomationProperties.SetHelpText(element, desc);
    }

    private void RegisterPinnedRailHint(Button button, string title, string description)
    {
        if (!_railHintsInitialized) return;
        string id = $"pinned:{++_pinnedHintCounter}";
        _pinnedHintIds.Add(id);
        AutomationProperties.SetHelpText(button, description);
        AttachRailHintTarget(id, button, () => (title, description), null, _pinnedHintDetachActions);
    }

    private void DetachPinnedRailHints()
    {
        foreach (var id in _pinnedHintIds)
        {
            if (_railHintState.CandidateId == id || _railHintState.ShownForId == id)
                DismissRailHintImmediate();
            _railHintTargets.Remove(id);
        }
        _pinnedHintIds.Clear();

        foreach (var detach in _pinnedHintDetachActions)
            detach();
        _pinnedHintDetachActions.Clear();
    }

    private void AttachRailHintTarget(
        string id,
        FrameworkElement element,
        Func<(string Title, string Description)> resolver,
        TextBlock? trailingIcon,
        List<Action> detachList)
    {
        _railHintTargets[id] = (element, resolver, trailingIcon);

        void OnEntered(object sender, PointerRoutedEventArgs e)
        {
            if (e.Pointer.PointerDeviceType is not (PointerDeviceType.Mouse or PointerDeviceType.Pen))
                return;
            if (e.Pointer.IsInContact) return;
            SetTrailingIconActive(trailingIcon, active: true);
            RequestRailHintEnter(id);
        }

        void OnExited(object sender, PointerRoutedEventArgs e)
        {
            SetTrailingIconActive(trailingIcon, active: false);
            RequestRailHintExit(id);
        }

        void OnCanceledOrLost(object sender, PointerRoutedEventArgs e)
        {
            SetTrailingIconActive(trailingIcon, active: false);
            RequestRailHintExit(id);
        }

        void OnGotFocus(object sender, RoutedEventArgs e)
        {
            if (element is Control { FocusState: FocusState.Keyboard })
            {
                SetTrailingIconActive(trailingIcon, active: true);
                RequestRailHintEnter(id);
            }
        }

        void OnLostFocus(object sender, RoutedEventArgs e)
        {
            SetTrailingIconActive(trailingIcon, active: false);
            RequestRailHintExit(id);
        }

        void OnClick(object sender, RoutedEventArgs e) => DismissRailHintImmediate();
        void OnTapped(object sender, TappedRoutedEventArgs e) => DismissRailHintImmediate();

        element.PointerEntered += OnEntered;
        element.PointerExited += OnExited;
        element.PointerCanceled += OnCanceledOrLost;
        element.PointerCaptureLost += OnCanceledOrLost;
        element.GotFocus += OnGotFocus;
        element.LostFocus += OnLostFocus;
        if (_railHintPressedHandler is not null)
            element.AddHandler(UIElement.PointerPressedEvent, _railHintPressedHandler, handledEventsToo: true);
        if (element is ButtonBase btn)
            btn.Click += OnClick;
        else
            element.Tapped += OnTapped;

        detachList.Add(() =>
        {
            element.PointerEntered -= OnEntered;
            element.PointerExited -= OnExited;
            element.PointerCanceled -= OnCanceledOrLost;
            element.PointerCaptureLost -= OnCanceledOrLost;
            element.GotFocus -= OnGotFocus;
            element.LostFocus -= OnLostFocus;
            if (_railHintPressedHandler is not null)
                element.RemoveHandler(UIElement.PointerPressedEvent, _railHintPressedHandler);
            if (element is ButtonBase b)
                b.Click -= OnClick;
            else
                element.Tapped -= OnTapped;
        });
    }

    private void SetTrailingIconActive(TextBlock? icon, bool active)
    {
        if (icon is null) return;
        if (active) _activeTrailingIcons.Add(icon);
        else _activeTrailingIcons.Remove(icon);
        UpdateTrailingIconForeground(icon, ThemeService.Active);
    }

    private void ApplyTrailingIconVisuals()
    {
        var themes = ThemeService.Active;
        foreach (var entry in _railHintTargets.Values)
        {
            if (entry.TrailingIcon is { } icon)
                UpdateTrailingIconForeground(icon, themes);
        }
    }

    private void RequestRailHintEnter(string id)
    {
        if (!_railHintsInitialized || !CanShowRailHintsNow()) return;
        ApplyRailHintTransition(_railHintState.OnPointerEnter(id, Environment.TickCount64));
    }

    private void RequestRailHintExit(string id)
    {
        if (!_railHintsInitialized) return;
        ApplyRailHintTransition(_railHintState.OnPointerExit(id, Environment.TickCount64));
    }

    internal void DismissRailHintImmediate()
    {
        if (!_railHintsInitialized) return;
        _railHintTimer?.Stop();
        ApplyRailHintTransition(_railHintState.OnDismissImmediate());
    }

    private void RailHintTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (!_railHintsInitialized) return;
        if (!CanShowRailHintsNow())
        {
            DismissRailHintImmediate();
            return;
        }
        ApplyRailHintTransition(_railHintState.OnTick(Environment.TickCount64));
    }

    private void ApplyRailHintTransition(RailHintTransition transition)
    {
        switch (transition.Command)
        {
            case RailHintCommandKind.Schedule:
                if (_railHintTimer is not null && transition.DelayMs > 0)
                {
                    _railHintTimer.Stop();
                    _railHintTimer.Interval = TimeSpan.FromMilliseconds(transition.DelayMs);
                    _railHintTimer.Start();
                }
                break;

            case RailHintCommandKind.Show:
                if (transition.TargetId is not null)
                    ShowRailHintCard(transition.TargetId, transition.IsWarmSwap);
                break;

            case RailHintCommandKind.Hide:
                _railHintTimer?.Stop();
                _railHintFadeIn?.Stop();
                if (RailHintCard is not null)
                {
                    RailHintCard.Visibility = Visibility.Collapsed;
                    RailHintCard.Opacity = 1;
                }
                break;
        }
    }

    private bool CanShowRailHintsNow()
    {
        if (!_windowActive || _railFlyoutOpen || _railPaneAnimating || !IsLoaded)
            return false;
        if (Shell.DisplayMode == SplitViewDisplayMode.Overlay && !Shell.IsPaneOpen)
            return false;
        if (XamlRoot is { } root && VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(p => p.Child is not ToolTip))
            return false;
        return true;
    }

    private void ShowRailHintCard(string targetId, bool isWarmSwap)
    {
        if (!CanShowRailHintsNow() || !_railHintTargets.TryGetValue(targetId, out var entry))
        {
            DismissRailHintImmediate();
            return;
        }

        var target = entry.Element;
        if (target.Visibility != Visibility.Visible || target.ActualHeight <= 0 || target.ActualWidth <= 0)
        {
            DismissRailHintImmediate();
            return;
        }

        var (title, description) = entry.Resolve();
        if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(description))
        {
            DismissRailHintImmediate();
            return;
        }

        double hostWidth = MainGrid.ActualWidth;
        double hostHeight = MainGrid.ActualHeight;
        if (hostWidth <= 0 || hostHeight <= 0)
            return;

        double preferredMax = UiText.IsEnglish ? 328 : 296;
        Rect rowBounds;
        Rect paneBounds;
        try
        {
            rowBounds = target.TransformToVisual(MainGrid)
                .TransformBounds(new Rect(0, 0, target.ActualWidth, target.ActualHeight));
            paneBounds = RailRoot.TransformToVisual(MainGrid)
                .TransformBounds(new Rect(0, 0, RailRoot.ActualWidth, RailRoot.ActualHeight));
        }
        catch (ArgumentException)
        {
            DismissRailHintImmediate();
            return;
        }

        double avail = hostWidth - (paneBounds.Right + RailHintStateMachine.RailGapDip) - RailHintStateMachine.ViewportMarginDip;
        if (avail < RailHintStateMachine.MinAvailableWidthDip)
        {
            DismissRailHintImmediate();
            return;
        }

        RailHintCard.MaxWidth = Math.Min(preferredMax, avail);
        RailHintTitle.Text = title;
        RailHintDescription.Text = description;
        RailHintDescription.Visibility = string.IsNullOrWhiteSpace(description) ? Visibility.Collapsed : Visibility.Visible;

        RailHintCard.Visibility = Visibility.Visible;
        RailHintCard.Measure(new Size(RailHintCard.MaxWidth, Math.Max(0, hostHeight - RailHintStateMachine.ViewportMarginDip * 2)));
        var desired = RailHintCard.DesiredSize;

        var placement = RailHintStateMachine.ComputePlacement(
            paneBounds.Right,
            rowBounds.Top,
            rowBounds.Height,
            desired.Width,
            desired.Height,
            hostWidth,
            hostHeight,
            preferredMax);

        if (!placement.Visible)
        {
            RailHintCard.Visibility = Visibility.Collapsed;
            return;
        }

        RailHintTransform.X = placement.X;
        RailHintTransform.Y = placement.Y;

        _railHintFadeIn?.Stop();
        if (!isWarmSwap && ThemeService.Active.Animations)
        {
            RailHintCard.Opacity = 0;
            var anim = new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = TimeSpan.FromMilliseconds(70)
            };
            Storyboard.SetTarget(anim, RailHintCard);
            Storyboard.SetTargetProperty(anim, "Opacity");
            var sb = new Storyboard();
            sb.Children.Add(anim);
            _railHintFadeIn = sb;
            sb.Begin();
        }
        else
        {
            RailHintCard.Opacity = 1;
        }
    }

    private (string Title, string Description) ResolvePendingReviewHint()
    {
        string title = UiText.Get("待确认标签");
        if (_showingPendingReviews)
            return (title, UiText.Get("关闭待确认列表，返回之前的视图。"));
        int count = ViewModel.PendingReviewCount;
        return count > 0
            ? (title, UiText.Format($"有 {count:N0} 张壁纸等待确认标签。"))
            : (title, UiText.Get("查看并确认新壁纸的分类建议。"));
    }

    private (string Title, string Description) ResolvePlaylistsHint()
    {
        string title = UiText.Get("播放列表");
        if (ViewModel.IsPlaying && !string.IsNullOrEmpty(ViewModel.CurrentPlayingPlaylist))
        {
            string desc = ViewModel.SelectedMonitorIndex >= 0
                ? UiText.Format($"正在播放“{ViewModel.CurrentPlayingPlaylist}” · 显示器 {ViewModel.SelectedMonitorIndex + 1}")
                : UiText.Format($"正在播放“{ViewModel.CurrentPlayingPlaylist}”");
            return (title, desc);
        }
        return (title, UiText.Get("编辑播放列表，设置定时轮播。"));
    }

    private (string Title, string Description) ResolvePlaybackStatusHint()
    {
        if (ViewModel.IsPlaying && !string.IsNullOrEmpty(ViewModel.CurrentPlayingPlaylist))
            return (PlaybackStatusText.Text, UiText.Get("切到下一张或停止轮播。"));
        return (UiText.Get("播放状态"), UiText.Get("切到下一张或停止轮播。"));
    }

    private (string Title, string Description) ResolveWallpaperConfigHint()
    {
        string title = UiText.Get("壁纸配置");
        if (_wallpaperConfigOpen)
            return (title, UiText.Get("返回已打开的配置面板。"));
        bool floating = ConfigStore.GetPreferences().DisplayMode == WallpaperConfigDisplayMode.Floating;
        return floating
            ? (title, UiText.Get("在独立窗口中调整当前壁纸的参数。"))
            : (title, UiText.Get("在右侧调整当前壁纸的参数。"));
    }

    private void RailScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e) =>
        DismissRailHintImmediate();

    private void Shell_PaneOpening(SplitView sender, object args)
    {
        _railPaneAnimating = true;
        DismissRailHintImmediate();
    }

    private void Shell_PaneOpened(SplitView sender, object args) => _railPaneAnimating = false;

    private void Shell_PaneClosing(SplitView sender, SplitViewPaneClosingEventArgs args)
    {
        _railPaneAnimating = true;
        DismissRailHintImmediate();
    }

    private void Shell_PaneClosed(SplitView sender, object args) => _railPaneAnimating = false;

    private void RailFlyout_Opening(object? sender, object e)
    {
        _railFlyoutOpen = true;
        DismissRailHintImmediate();
    }

    private void RailFlyout_Closed(object? sender, object e)
    {
        _railFlyoutOpen = false;
        DismissRailHintImmediate();
    }

    private void MainWindow_ActivatedForRailHints(object sender, WindowActivatedEventArgs args)
    {
        _windowActive = args.WindowActivationState != WindowActivationState.Deactivated;
        if (!_windowActive)
            DismissRailHintImmediate();
    }

    private void RailHints_ThemeChanged(object? sender, EventArgs args) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (CanTouchUi) ApplyTrailingIconVisuals();
        });
}
