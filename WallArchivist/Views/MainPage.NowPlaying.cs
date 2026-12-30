using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Classification;
using WallArchivist.Services;
using Windows.UI;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private static readonly FontFamily NowPlayingMonoFont = new("Cascadia Mono, Consolas, Microsoft YaHei UI");

    private IWallpaperService? _nowPlayingWallpaperService;
    private WallpaperUsageTracker? _nowPlayingUsageTracker;
    private bool _nowPlayingHooked;
    private bool _nowPlayingWindowHooked;
    private int _nowPlayingPreferredMonitorIndex = 0;
    private NowPlayingMonitorEntry[] _nowPlayingEntries = [];
    private NowPlayingSnapshot _nowPlayingSnapshot = NowPlayingSnapshot.Empty;
    private DesktopFileStamp _nowPlayingConfigStamp;
    private string? _nowPlayingCachedConfigPath;
    private string? _nowPlayingDisplayedThumbPath;
    private CancellationTokenSource? _nowPlayingThumbCts;
    private int _nowPlayingThumbGen;
    private DispatcherTimer? _nowPlayingCopyTimer;
    private DispatcherTimer? _locateHighlightTimer;
    private string? _locateHighlightedProjectPath;
    private SolidColorBrush? _nowPlayingPrimaryBrush;
    private SolidColorBrush? _nowPlayingSecondaryBrush;
    private SolidColorBrush? _nowPlayingBorderBrush;
    private SolidColorBrush? _nowPlayingThumbBgBrush;
    private TextShadowHelper? _nowPlayingShadow;
    private TextBlock[]? _nowPlayingShadowTargets;
    private HashSet<TextBlock>? _nowPlayingSecondaryShadowTargets;
    private Flyout? _nowPlayingInspectFlyout;
    private (string ProjectPath, WallpaperRatingFilter AgeRatings, bool GeneralSceneryOnly, bool ShowTopicWorks, int LibraryCount, ClassificationIndex? Index, ClassificationLocatePlan Plan)? _nowPlayingLocatePlanCache;

    // NowPlayingBar child controls (seamless de-capsuled Left Sidebar section built in code to keep MainPage.xaml lean < 1000 lines)
    private Grid NowPlayingContentGrid = null!;
    private Button NowPlayingThumbButton = null!;
    private FontIcon NowPlayingThumbGlyph = null!;
    private Image NowPlayingThumbImage = null!;
    private TextBlock NowPlayingStatusLabel = null!;
    private TextBlock NowPlayingTitleText = null!;
    private TextBlock NowPlayingWorkshopIdText = null!;
    private TextBlock NowPlayingPathHintText = null!;
    private DropDownButton NowPlayingMonitorButton = null!;
    private TextBlock NowPlayingMonitorLabel = null!;
    private MenuFlyout NowPlayingMonitorFlyout = null!;
    private Button NowPlayingCopyButton = null!;
    private FontIcon NowPlayingCopyIcon = null!;
    private TextBlock NowPlayingCopyLabel = null!;
    private Button NowPlayingLocateButton = null!;
    private TextBlock NowPlayingLocateLabel = null!;
    private Button NowPlayingInspectButton = null!;

    private void BuildNowPlayingBarUi()
    {
        if (NowPlayingThumbButton is not null) return;

        var ghostBtnStyle = Application.Current.Resources.TryGetValue("GlassGhostButtonStyle", out object? gObj) ? gObj as Style : null;
        var ghostDropStyle = Application.Current.Resources.TryGetValue("GlassGhostDropDownStyle", out object? gdObj) ? gdObj as Style : null;
        var primaryBrush = ThemeService.Brush("TextPrimaryBrush");
        var secondaryBrush = ThemeService.Brush("TextSecondaryBrush");

        // Row 0: Compact eyebrow label + optional multi-monitor switcher (aligned with RailSection 12 DIP left edge)
        NowPlayingStatusLabel = new TextBlock
        {
            FontSize = 12,
            LineHeight = 16,
            FontWeight = FontWeights.SemiBold,
            CharacterSpacing = 40,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = secondaryBrush,
            Text = UiText.Get("当前播放")
        };

        NowPlayingMonitorLabel = new TextBlock
        {
            FontSize = 11,
            LineHeight = 14,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(NowPlayingMonitorLabel, FontNumeralAlignment.Tabular);
        NowPlayingMonitorFlyout = UiFlyouts.CreateMenu();
        NowPlayingMonitorFlyout.Placement = FlyoutPlacementMode.RightEdgeAlignedBottom;
        NowPlayingMonitorButton = new DropDownButton
        {
            Height = 30,
            MinHeight = 30,
            Padding = new Thickness(6, 0, 6, 0),
            CornerRadius = new CornerRadius(6),
            Visibility = Visibility.Collapsed,
            Content = NowPlayingMonitorLabel,
            Flyout = NowPlayingMonitorFlyout
        };
        if (ghostDropStyle is not null) NowPlayingMonitorButton.Style = ghostDropStyle;
        AutomationProperties.SetName(NowPlayingMonitorButton, UiText.Get("切换显示器"));

        var headerRow = new Grid { ColumnSpacing = 4, Margin = new Thickness(8, 0, 4, 0) };
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.Children.Add(NowPlayingStatusLabel);
        Grid.SetColumn(NowPlayingMonitorButton, 1);
        headerRow.Children.Add(NowPlayingMonitorButton);

        // Row 1: Compact 32x32 thumbnail + title & tabular monospace Workshop ID
        NowPlayingThumbGlyph = new FontIcon
        {
            Glyph = "\uE91B",
            FontSize = 14,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = secondaryBrush
        };
        NowPlayingThumbImage = new Image
        {
            Stretch = Stretch.UniformToFill,
            Visibility = Visibility.Collapsed
        };
        NowPlayingThumbButton = new Button
        {
            Width = 32,
            Height = 32,
            MinWidth = 32,
            MinHeight = 32,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Content = new Grid
            {
                Width = 30,
                Height = 30,
                Children = { NowPlayingThumbGlyph, NowPlayingThumbImage }
            }
        };
        NowPlayingThumbButton.Click += NowPlayingInspect_Click;
        AutomationProperties.SetName(NowPlayingThumbButton, UiText.Get("查看当前壁纸详情"));
        ToolTipService.SetToolTip(NowPlayingThumbButton, UiText.Get("点击查看完整壁纸名、工坊号、分类路径与复制选项"));

        NowPlayingTitleText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            LineHeight = 16,
            MaxLines = 1,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true,
            Foreground = primaryBrush
        };

        NowPlayingWorkshopIdText = new TextBlock
        {
            FontSize = 11,
            LineHeight = 14,
            FontFamily = NowPlayingMonoFont,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true,
            Foreground = secondaryBrush,
            Visibility = Visibility.Collapsed
        };
        Typography.SetNumeralAlignment(NowPlayingWorkshopIdText, FontNumeralAlignment.Tabular);

        var titleStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 1,
            Children = { NowPlayingTitleText, NowPlayingWorkshopIdText }
        };

        var heroRow = new Grid { ColumnSpacing = 8, Margin = new Thickness(8, 0, 4, 0) };
        heroRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heroRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        heroRow.Children.Add(NowPlayingThumbButton);
        Grid.SetColumn(titleStack, 1);
        heroRow.Children.Add(titleStack);

        // Row 2: Optional single-line classification / series tag
        NowPlayingPathHintText = new TextBlock
        {
            FontSize = 11,
            LineHeight = 15,
            Margin = new Thickness(8, 0, 4, 0),
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true,
            Foreground = secondaryBrush,
            Visibility = Visibility.Collapsed
        };

        // Row 3: Sleek compact action row (Copy | Locate | Inspect) with >= 30 DIP hit targets
        NowPlayingCopyIcon = new FontIcon
        {
            Glyph = "\uE8C8",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        int actionFontSize = UiText.IsEnglish ? 11 : 12;
        int actionLineHeight = UiText.IsEnglish ? 15 : 16;
        NowPlayingCopyLabel = new TextBlock
        {
            FontSize = actionFontSize,
            LineHeight = actionLineHeight,
            VerticalAlignment = VerticalAlignment.Center,
            Text = UiText.Get("复制")
        };
        NowPlayingCopyButton = new Button
        {
            Height = 30,
            MinHeight = 30,
            MinWidth = 0,
            Padding = new Thickness(4, 0, 4, 0),
            CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children = { NowPlayingCopyIcon, NowPlayingCopyLabel }
            }
        };
        if (ghostBtnStyle is not null) NowPlayingCopyButton.Style = ghostBtnStyle;
        NowPlayingCopyButton.Click += NowPlayingCopy_Click;
        NowPlayingCopyButton.ContextRequested += NowPlayingCopy_ContextRequested;
        AutomationProperties.SetName(NowPlayingCopyButton, UiText.Get("复制壁纸名 + 工坊号"));
        ToolTipService.SetToolTip(NowPlayingCopyButton, UiText.Get("一键复制「壁纸名 + 工坊号」分享给好友（右键可单选复制）"));

        NowPlayingLocateLabel = new TextBlock
        {
            FontSize = actionFontSize,
            LineHeight = actionLineHeight,
            VerticalAlignment = VerticalAlignment.Center,
            Text = UiText.Get("定位")
        };
        NowPlayingLocateButton = new Button
        {
            Height = 30,
            MinHeight = 30,
            MinWidth = 0,
            Padding = new Thickness(4, 0, 4, 0),
            CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new FontIcon { Glyph = "\uE8B7", FontSize = 12, VerticalAlignment = VerticalAlignment.Center },
                    NowPlayingLocateLabel
                }
            }
        };
        if (ghostBtnStyle is not null) NowPlayingLocateButton.Style = ghostBtnStyle;
        NowPlayingLocateButton.Click += NowPlayingLocate_Click;
        AutomationProperties.SetName(NowPlayingLocateButton, UiText.Get("定位到分类"));
        ToolTipService.SetToolTip(NowPlayingLocateButton, UiText.Get("一键跳转到当前壁纸所在的常规分类目录并高亮定位"));

        NowPlayingInspectButton = new Button
        {
            Width = 30,
            Height = 30,
            MinWidth = 30,
            MinHeight = 30,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            Content = new FontIcon { Glyph = "\uE946", FontSize = 12 }
        };
        if (ghostBtnStyle is not null) NowPlayingInspectButton.Style = ghostBtnStyle;
        NowPlayingInspectButton.Click += NowPlayingInspect_Click;
        AutomationProperties.SetName(NowPlayingInspectButton, UiText.Get("查看当前壁纸详情"));
        ToolTipService.SetToolTip(NowPlayingInspectButton, UiText.Get("点击查看完整壁纸名、工坊号、分类路径与复制选项"));

        var actionsRow = new Grid { ColumnSpacing = 4, Margin = new Thickness(2, 1, 2, 0) };
        actionsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actionsRow.Children.Add(NowPlayingCopyButton);
        Grid.SetColumn(NowPlayingLocateButton, 1);
        actionsRow.Children.Add(NowPlayingLocateButton);
        Grid.SetColumn(NowPlayingInspectButton, 2);
        actionsRow.Children.Add(NowPlayingInspectButton);

        NowPlayingContentGrid = new Grid();
        NowPlayingContentGrid.Children.Add(new StackPanel
        {
            Spacing = 3,
            Children = { headerRow, heroRow, NowPlayingPathHintText, actionsRow }
        });
        NowPlayingBar.Child = NowPlayingContentGrid;
        _nowPlayingShadowTargets =
        [
            NowPlayingStatusLabel,
            NowPlayingTitleText,
            NowPlayingWorkshopIdText,
            NowPlayingPathHintText,
            NowPlayingCopyLabel,
            NowPlayingLocateLabel,
            NowPlayingMonitorLabel
        ];
        _nowPlayingSecondaryShadowTargets =
        [
            NowPlayingStatusLabel,
            NowPlayingWorkshopIdText,
            NowPlayingPathHintText
        ];
    }

    private void InitializeNowPlayingHooks()
    {
        if (_nowPlayingHooked) return;
        _nowPlayingHooked = true;
        BuildNowPlayingBarUi();

        _nowPlayingWallpaperService = App.Current.Services.GetService(typeof(IWallpaperService)) as IWallpaperService;
        _nowPlayingUsageTracker = App.Current.Services.GetService(typeof(WallpaperUsageTracker)) as WallpaperUsageTracker;

        if (_nowPlayingWallpaperService is not null)
            _nowPlayingWallpaperService.WallpaperSwitchedOnMonitor += OnNowPlayingWallpaperSwitchedOnMonitor;
        if (_nowPlayingUsageTracker is not null)
            _nowPlayingUsageTracker.Changed += OnNowPlayingUsageTrackerChanged;

        if (!_nowPlayingWindowHooked && App.Current.MainWindow is { } win)
        {
            win.Activated += OnNowPlayingWindowActivated;
            _nowPlayingWindowHooked = true;
        }

        UpdateNowPlayingIdleDisplay();
    }

    private void ReleaseNowPlayingHooks()
    {
        _nowPlayingHooked = false;
        if (_nowPlayingWallpaperService is not null)
        {
            _nowPlayingWallpaperService.WallpaperSwitchedOnMonitor -= OnNowPlayingWallpaperSwitchedOnMonitor;
            _nowPlayingWallpaperService = null;
        }
        if (_nowPlayingUsageTracker is not null)
        {
            _nowPlayingUsageTracker.Changed -= OnNowPlayingUsageTrackerChanged;
            _nowPlayingUsageTracker = null;
        }
        if (_nowPlayingWindowHooked)
        {
            try { App.Current.MainWindow.Activated -= OnNowPlayingWindowActivated; }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
            _nowPlayingWindowHooked = false;
        }

        CancelNowPlayingThumbLoad();
        StopNowPlayingCopyTimer();
        StopLocateHighlightTimer(clearVisuals: false);
        _nowPlayingShadow?.Dispose();
        _nowPlayingShadow = null;
        _locateHighlightedProjectPath = null;
        _nowPlayingDisplayedThumbPath = null;
        _nowPlayingLocatePlanCache = null;
        try { NowPlayingThumbImage.Source = null; }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
        try { _nowPlayingInspectFlyout?.Hide(); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
        _nowPlayingInspectFlyout = null;
    }

    private void OnNowPlayingWallpaperSwitchedOnMonitor(string projectJsonPath, int monitorIndex)
    {
        if (!CanTouchUi) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!CanTouchUi) return;
            _nowPlayingEntries = NowPlayingStateResolver.ApplyLiveSwitch(_nowPlayingEntries, projectJsonPath, monitorIndex);
            if (monitorIndex >= 0)
                _nowPlayingPreferredMonitorIndex = monitorIndex;
            RefreshNowPlayingUi();
        });
    }

    private void OnNowPlayingUsageTrackerChanged(object? sender, EventArgs e)
    {
        if (!CanTouchUi) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!CanTouchUi) return;
            if (!ThemeService.Active.Current.FollowWallpaper)
                _ = RefreshNowPlayingFromConfigIfNeededAsync(force: false);
            RefreshNowPlayingUi();
        });
    }

    private void OnNowPlayingWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (!CanTouchUi || args.WindowActivationState == WindowActivationState.Deactivated) return;
        // When FollowWallpaper is enabled, MainPage.DesktopTheme already monitors config.json and pushes updates.
        if (ThemeService.Active.Current.FollowWallpaper) return;
        _ = RefreshNowPlayingFromConfigIfNeededAsync(force: false);
    }

    /// <summary>
    /// Called directly by MainPage.DesktopTheme whenever config.json is read — zero duplicate disk I/O.
    /// </summary>
    internal void NotifyNowPlayingDesktopSignature(string? signature, string? hintedProjectPath = null)
    {
        if (!CanTouchUi) return;
        var parsed = NowPlayingStateResolver.ParseMonitorSignature(signature);
        if (parsed.Length > 0)
        {
            _nowPlayingEntries = parsed;
        }
        else if (!string.IsNullOrWhiteSpace(hintedProjectPath))
        {
            _nowPlayingEntries = NowPlayingStateResolver.ApplyLiveSwitch(_nowPlayingEntries, hintedProjectPath, -1);
        }
        RefreshNowPlayingUi();
    }

    private async Task RefreshNowPlayingFromConfigIfNeededAsync(bool force)
    {
        if (!CanTouchUi) return;
        try
        {
            string? configPath = _nowPlayingCachedConfigPath;
            if (configPath is null)
            {
                configPath = await Task.Run(() => _nowPlayingWallpaperService?.GetWallpaperEngineConfigPath());
                if (!CanTouchUi) return;
                _nowPlayingCachedConfigPath = configPath ?? "";
            }
            if (string.IsNullOrWhiteSpace(configPath))
            {
                if (force) RefreshNowPlayingUi();
                return;
            }

            var stamp = DesktopWallpaperResolver.ReadFileStamp(configPath);
            if (!stamp.Exists)
            {
                if (force) RefreshNowPlayingUi();
                return;
            }
            if (!force && stamp.WriteTicks == _nowPlayingConfigStamp.WriteTicks && stamp.Length == _nowPlayingConfigStamp.Length)
                return;

            _nowPlayingConfigStamp = stamp;
            string? signature = await Task.Run(() => WallpaperEnginePlaylists.TryReadDesktopSignatureFast(configPath));
            if (!CanTouchUi) return;
            var parsed = NowPlayingStateResolver.ParseMonitorSignature(signature);
            if (parsed.Length > 0)
                _nowPlayingEntries = parsed;
            RefreshNowPlayingUi();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"RefreshNowPlayingFromConfigIfNeededAsync skipped: {ex.Message}");
        }
    }

    internal void RefreshNowPlayingUi()
    {
        if (!CanTouchUi || ViewModel is null) return;

        var library = ViewModel.GetWallpapersSnapshot();
        string? usageKey = null;
        string? usageTitle = null;
        if (_nowPlayingUsageTracker is { } tracker)
        {
            var status = tracker.GetStatus();
            usageKey = status.ActiveWallpaperKey;
            if (usageKey is not null)
                usageTitle = ResolveWallpaperDisplayTitle(usageKey);
        }

        _nowPlayingSnapshot = NowPlayingStateResolver.ResolveSnapshot(
            _nowPlayingEntries,
            library,
            usageKey,
            usageTitle,
            _nowPlayingPreferredMonitorIndex,
            isAllowedByRatingFilter: IsWallpaperAllowedByCurrentRatingFilter);

        ApplyNowPlayingSnapshotToBar();
    }

    private bool IsWallpaperAllowedByCurrentRatingFilter(WallpaperInfo wallpaper) =>
        ClassificationHierarchyLocator.IsAllowedByActiveRatingFilter(
            wallpaper,
            ViewModel.AgeRatings,
            ViewModel.GeneralSceneryOnly,
            hasSceneryTag: wp => ViewModel.ClassificationTags(wp).Any(t => t.Key.Kind == FacetKind.Scenery));

    private void ApplyNowPlayingSnapshotToBar()
    {
        if (!_nowPlayingSnapshot.HasActiveWallpaper || _nowPlayingSnapshot.ActiveItem is not { } item)
        {
            UpdateNowPlayingIdleDisplay();
            return;
        }

        bool hidden = item.IsHiddenByRatingFilter;
        string statusPrefix = _nowPlayingSnapshot.IsMultiMonitor
            ? UiText.Format($"屏幕 {item.MonitorIndex + 1}")
            : UiText.Get("当前播放");
        NowPlayingStatusLabel.Text = hidden
            ? $"{statusPrefix} · {UiText.Get("已按分级隐藏")}"
            : statusPrefix;

        NowPlayingTitleText.Text = item.DisplayTitle;
        ToolTipService.SetToolTip(NowPlayingTitleText, item.DisplayTitle);

        // Workshop ID / local badge + classification path hint
        NowPlayingWorkshopIdText.Visibility = Visibility.Visible;
        if (item.WorkshopId is { Length: > 0 } wid)
        {
            NowPlayingWorkshopIdText.Text = $"ID {wid}";
            ToolTipService.SetToolTip(NowPlayingWorkshopIdText, UiText.IsEnglish ? $"Workshop ID: {wid}" : $"工坊号: {wid}");
        }
        else
        {
            NowPlayingWorkshopIdText.Text = UiText.Get("本地壁纸");
            ToolTipService.SetToolTip(NowPlayingWorkshopIdText, null);
        }

        string? pathHint = null;
        if (item.Wallpaper is { } wp && !hidden)
        {
            var plan = ResolveNowPlayingLocatePlan(wp, allowCache: true);
            if (!string.IsNullOrWhiteSpace(plan.DisplayPath))
                pathHint = plan.DisplayPath;
        }
        NowPlayingPathHintText.Text = pathHint ?? "";
        ToolTipService.SetToolTip(NowPlayingPathHintText, pathHint);
        NowPlayingPathHintText.Visibility = !string.IsNullOrEmpty(pathHint)
            ? Visibility.Visible
            : Visibility.Collapsed;

        // Multi-monitor switcher
        if (_nowPlayingSnapshot.IsMultiMonitor)
        {
            NowPlayingMonitorButton.Visibility = Visibility.Visible;
            NowPlayingMonitorLabel.Text = UiText.Format($"屏 {item.MonitorIndex + 1}");
            PopulateNowPlayingMonitorMenu();
        }
        else
        {
            NowPlayingMonitorButton.Visibility = Visibility.Collapsed;
        }

        // Action button states
        NowPlayingCopyButton.IsEnabled = true;
        if (_nowPlayingCopyTimer is null)
        {
            NowPlayingCopyIcon.Glyph = "\uE8C8";
            NowPlayingCopyLabel.Text = UiText.Get("复制");
        }
        ToolTipService.SetToolTip(NowPlayingCopyButton, item.WorkshopId is not null
            ? UiText.Get("一键复制「壁纸名 + 工坊号」分享给好友（右键可单选复制）")
            : UiText.Get("复制当前壁纸名称"));

        NowPlayingLocateButton.IsEnabled = item.IsInLibrary;
        ToolTipService.SetToolTip(NowPlayingLocateButton, item.IsInLibrary
            ? (hidden
                ? UiText.Get("此壁纸受当前年龄分级筛选隐藏，点击查看定位选项")
                : UiText.Get("一键跳转到当前壁纸所在的常规分类目录并高亮定位"))
            : UiText.Get("当前壁纸不在本地壁纸库中，无法定位分类目录"));

        NowPlayingInspectButton.IsEnabled = true;
        NowPlayingThumbButton.IsEnabled = true;

        // Thumbnail (mask cleanly if hidden by SFW / Public Mode rating filter!)
        if (hidden)
        {
            CancelNowPlayingThumbLoad();
            _nowPlayingDisplayedThumbPath = null;
            NowPlayingThumbImage.Source = null;
            NowPlayingThumbImage.Visibility = Visibility.Collapsed;
            NowPlayingThumbGlyph.Glyph = "\uE72E";
            NowPlayingThumbGlyph.Visibility = Visibility.Visible;
        }
        else if (!string.IsNullOrWhiteSpace(item.PreviewPath))
        {
            LoadNowPlayingThumb(item.PreviewPath);
        }
        else
        {
            CancelNowPlayingThumbLoad();
            _nowPlayingDisplayedThumbPath = null;
            NowPlayingThumbImage.Source = null;
            NowPlayingThumbImage.Visibility = Visibility.Collapsed;
            NowPlayingThumbGlyph.Glyph = "\uE91B";
            NowPlayingThumbGlyph.Visibility = Visibility.Visible;
        }
    }

    private void UpdateNowPlayingIdleDisplay()
    {
        CancelNowPlayingThumbLoad();
        _nowPlayingDisplayedThumbPath = null;
        NowPlayingThumbImage.Source = null;
        NowPlayingThumbImage.Visibility = Visibility.Collapsed;
        NowPlayingThumbGlyph.Glyph = "\uE91B";
        NowPlayingThumbGlyph.Visibility = Visibility.Visible;
        NowPlayingStatusLabel.Text = UiText.Get("当前播放");
        NowPlayingTitleText.Text = UiText.Get("未检测到正在播放的壁纸");
        ToolTipService.SetToolTip(NowPlayingTitleText, UiText.Get("启动 Wallpaper Engine 或在库中切换一张壁纸后将自动显示"));
        NowPlayingWorkshopIdText.Visibility = Visibility.Collapsed;
        NowPlayingPathHintText.Visibility = Visibility.Collapsed;
        NowPlayingMonitorButton.Visibility = Visibility.Collapsed;
        NowPlayingCopyButton.IsEnabled = false;
        NowPlayingLocateButton.IsEnabled = false;
        NowPlayingInspectButton.IsEnabled = false;
        NowPlayingThumbButton.IsEnabled = false;
    }

    private void PopulateNowPlayingMonitorMenu()
    {
        NowPlayingMonitorFlyout.Items.Clear();
        for (int i = 0; i < _nowPlayingSnapshot.Monitors.Count; i++)
        {
            var m = _nowPlayingSnapshot.Monitors[i];
            int idx = m.MonitorIndex;
            var item = new ToggleMenuFlyoutItem
            {
                Text = UiText.Format($"显示器 {idx + 1} · {m.DisplayTitle}"),
                IsChecked = i == _nowPlayingSnapshot.ActiveMonitorIndex
            };
            item.Click += (_, _) =>
            {
                _nowPlayingPreferredMonitorIndex = idx;
                RefreshNowPlayingUi();
            };
            NowPlayingMonitorFlyout.Items.Add(item);
        }
    }

    private void LoadNowPlayingThumb(string previewPath)
    {
        if (string.Equals(_nowPlayingDisplayedThumbPath, previewPath, StringComparison.OrdinalIgnoreCase)
            && NowPlayingThumbImage.Source is not null)
        {
            NowPlayingThumbImage.Visibility = Visibility.Visible;
            NowPlayingThumbGlyph.Visibility = Visibility.Collapsed;
            return;
        }

        var cache = App.Current.Services.GetService(typeof(IImageCacheService)) as IImageCacheService;
        if (cache is null) return;

        if (cache.GetThumbnail(previewPath) is { } cached)
        {
            CancelNowPlayingThumbLoad();
            _nowPlayingDisplayedThumbPath = previewPath;
            NowPlayingThumbImage.Source = cached;
            NowPlayingThumbImage.Visibility = Visibility.Visible;
            NowPlayingThumbGlyph.Visibility = Visibility.Collapsed;
            return;
        }

        CancelNowPlayingThumbLoad();
        int gen = ++_nowPlayingThumbGen;
        var cts = new CancellationTokenSource();
        _nowPlayingThumbCts = cts;
        _ = LoadNowPlayingThumbAsync(cache, previewPath, gen, cts);
    }

    private async Task LoadNowPlayingThumbAsync(IImageCacheService cache, string previewPath, int gen, CancellationTokenSource cts)
    {
        try
        {
            var source = await cache.GetThumbnailAsync(previewPath, cts.Token);
            if (!CanTouchUi || gen != _nowPlayingThumbGen || cts.IsCancellationRequested)
                return;
            if (source is not null)
            {
                _nowPlayingDisplayedThumbPath = previewPath;
                NowPlayingThumbImage.Source = source;
                NowPlayingThumbImage.Visibility = Visibility.Visible;
                NowPlayingThumbGlyph.Visibility = Visibility.Collapsed;
            }
            else
            {
                NowPlayingThumbImage.Visibility = Visibility.Collapsed;
                NowPlayingThumbGlyph.Glyph = "\uE91B";
                NowPlayingThumbGlyph.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"NowPlaying thumb load skipped: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_nowPlayingThumbCts, cts))
                _nowPlayingThumbCts = null;
            try { cts.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    private void CancelNowPlayingThumbLoad()
    {
        _nowPlayingThumbGen++;
        if (_nowPlayingThumbCts is { } cts)
        {
            _nowPlayingThumbCts = null;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            try { cts.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    private void ApplyNowPlayingTheme(ThemeService theme)
    {
        if (NowPlayingBar is null || NowPlayingThumbButton is null) return;
        bool hc = theme.IsHighContrast;

        // De-capsuled left-rail section: never draw an outer capsule/box border around NowPlayingBar.
        NowPlayingBar.Background = null;
        NowPlayingBar.BorderBrush = null;
        NowPlayingBar.BorderThickness = new Thickness(0);

        var signature = WindowMaterialHelper.CaptureSecondaryThemeSignature(theme, App.Current.MainWindow);
        if (theme.Glass.Attached)
            signature = signature with { Material = signature.Material with { LiveGlassAttached = true, LiveGlassRequested = true } };
        var palette = WindowMaterialHelper.ComputeSurfacePalette(signature);

        if (hc)
        {
            var hcPrimary = ThemeService.Brush("TextPrimaryBrush");
            var hcSecondary = ThemeService.Brush("TextSecondaryBrush");
            NowPlayingTitleText.Foreground = hcPrimary;
            NowPlayingStatusLabel.Foreground = hcSecondary;
            NowPlayingWorkshopIdText.Foreground = hcSecondary;
            NowPlayingPathHintText.Foreground = hcSecondary;
            NowPlayingThumbGlyph.Foreground = hcSecondary;
            NowPlayingCopyButton.Foreground = hcPrimary;
            NowPlayingLocateButton.Foreground = hcPrimary;
            NowPlayingInspectButton.Foreground = hcPrimary;
            NowPlayingMonitorButton.Foreground = hcPrimary;
            NowPlayingThumbButton.Background = ThemeService.Brush("SurfaceBrush");
            NowPlayingThumbButton.BorderBrush = hcPrimary;
            _nowPlayingShadow?.Clear();
            return;
        }

        _nowPlayingPrimaryBrush ??= new SolidColorBrush();
        _nowPlayingSecondaryBrush ??= new SolidColorBrush();
        _nowPlayingBorderBrush ??= new SolidColorBrush();
        _nowPlayingThumbBgBrush ??= new SolidColorBrush();

        var decision = theme.RailReadability;
        bool themeLight = theme.Mode == ElementTheme.Light;
        bool shouldOverridePrimaryInk = theme.ShowScene && !theme.SuppressFollowArtwork
            && theme.Current.Personal && decision.UseDarkInk != themeLight;

        var primaryColor = shouldOverridePrimaryInk
            ? ToWinColor(decision.UseDarkInk ? TextReadabilityMath.DarkInkHeading : TextReadabilityMath.LightInkHeading)
            : WindowMaterialHelper.ToWinUiColor(palette.TextPrimary);
        var secondaryColor = shouldOverridePrimaryInk
            ? ToWinColor(decision.UseDarkInk ? TextReadabilityMath.DarkInkCaption : TextReadabilityMath.LightInkCaption)
            : WindowMaterialHelper.ToWinUiColor(palette.TextSecondary);

        WindowMaterialHelper.SetBrushColor(_nowPlayingPrimaryBrush, primaryColor);
        WindowMaterialHelper.SetBrushColor(_nowPlayingSecondaryBrush, secondaryColor);
        WindowMaterialHelper.SetBrushColor(_nowPlayingBorderBrush, WindowMaterialHelper.ToWinUiColor(palette.BorderHairline));
        WindowMaterialHelper.SetBrushColor(_nowPlayingThumbBgBrush, WindowMaterialHelper.ToWinUiColor(palette.Card));

        NowPlayingTitleText.Foreground = _nowPlayingPrimaryBrush;
        NowPlayingStatusLabel.Foreground = _nowPlayingSecondaryBrush;
        NowPlayingWorkshopIdText.Foreground = _nowPlayingSecondaryBrush;
        NowPlayingPathHintText.Foreground = _nowPlayingSecondaryBrush;
        NowPlayingThumbGlyph.Foreground = _nowPlayingSecondaryBrush;
        NowPlayingCopyButton.Foreground = _nowPlayingPrimaryBrush;
        NowPlayingLocateButton.Foreground = _nowPlayingPrimaryBrush;
        NowPlayingInspectButton.Foreground = _nowPlayingPrimaryBrush;
        NowPlayingMonitorButton.Foreground = _nowPlayingPrimaryBrush;

        NowPlayingThumbButton.Background = _nowPlayingThumbBgBrush;
        NowPlayingThumbButton.BorderBrush = _nowPlayingBorderBrush;

        ApplyNowPlayingReadability(theme);
    }

    private void ApplyNowPlayingReadability(ThemeService theme)
    {
        if (NowPlayingContentGrid is null || _nowPlayingShadowTargets is null) return;
        var decision = theme.RailReadability;
        bool allowShadow = !theme.IsHighContrast && !theme.Current.LowMemory
            && (theme.ShowScene || theme.Translucent || theme.RailTranslucent)
            && decision.UseShadow
            && NowPlayingContentGrid.XamlRoot is not null;

        if (!allowShadow)
        {
            _nowPlayingShadow?.Clear();
            return;
        }

        if (_nowPlayingShadow is null)
        {
            var host = TextShadowHelper.EnsureBehindHost(NowPlayingContentGrid, "NowPlayingTextShadowHost", insertIndex: 0);
            _nowPlayingShadow = new TextShadowHelper(host);
        }
        _nowPlayingShadow.Apply(
            decision,
            _nowPlayingShadowTargets,
            secondaryTargets: _nowPlayingSecondaryShadowTargets,
            secondaryOpacityScale: GlassSecondaryShadowScale);
    }

    private void NowPlayingCopy_Click(object sender, RoutedEventArgs e) =>
        CopyNowPlaying(WallpaperCopyKind.TitleAndWorkshopId);

    private void NowPlayingCopy_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (_nowPlayingSnapshot.ActiveItem is not { } item) return;
        var menu = UiFlyouts.CreateMenu();
        var copyShare = new MenuFlyoutItem
        {
            Text = item.WorkshopId is not null ? UiText.Get("复制壁纸名 + 工坊号") : UiText.Get("复制壁纸名"),
            Icon = new FontIcon { Glyph = "\uE8C8" }
        };
        copyShare.Click += (_, _) => CopyNowPlaying(WallpaperCopyKind.TitleAndWorkshopId);
        menu.Items.Add(copyShare);

        if (item.WorkshopId is not null)
        {
            var copyTitle = new MenuFlyoutItem { Text = UiText.Get("仅复制壁纸名") };
            copyTitle.Click += (_, _) => CopyNowPlaying(WallpaperCopyKind.TitleOnly);
            menu.Items.Add(copyTitle);

            var copyId = new MenuFlyoutItem { Text = UiText.Format($"仅复制工坊号 ({item.WorkshopId})") };
            copyId.Click += (_, _) => CopyNowPlaying(WallpaperCopyKind.WorkshopIdOnly);
            menu.Items.Add(copyId);
        }

        if (args.TryGetPosition(NowPlayingCopyButton, out var pt))
            menu.ShowAt(NowPlayingCopyButton, pt);
        else
            menu.ShowAt(NowPlayingCopyButton);
        args.Handled = true;
    }

    private void CopyNowPlaying(WallpaperCopyKind kind)
    {
        if (_nowPlayingSnapshot.ActiveItem is not { } item) return;
        bool ok = item.Wallpaper is { } wp
            ? WallpaperClipboardHelper.TryCopyWallpaper(wp, kind, out string? copied)
            : WallpaperClipboardHelper.TryCopyWallpaper(item.DisplayTitle, item.WorkshopId, kind, out copied, item.RawFilePath);
        if (!ok || copied is null) return;

        UiSoundService.Shared.Play(UiSoundCue.Tap);
        NowPlayingCopyIcon.Glyph = "\uE73E";
        NowPlayingCopyLabel.Text = UiText.Get("已复制");

        StopNowPlayingCopyTimer();
        _nowPlayingCopyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
        _nowPlayingCopyTimer.Tick += OnNowPlayingCopyTimerTick;
        _nowPlayingCopyTimer.Start();
    }

    private void StopNowPlayingCopyTimer()
    {
        if (_nowPlayingCopyTimer is { } timer)
        {
            timer.Stop();
            timer.Tick -= OnNowPlayingCopyTimerTick;
            _nowPlayingCopyTimer = null;
        }
    }

    private void OnNowPlayingCopyTimerTick(object? sender, object e)
    {
        StopNowPlayingCopyTimer();
        if (!CanTouchUi) return;
        NowPlayingCopyIcon.Glyph = "\uE8C8";
        NowPlayingCopyLabel.Text = UiText.Get("复制");
    }

    private void NowPlayingInspect_Click(object sender, RoutedEventArgs e)
    {
        if (_nowPlayingSnapshot.ActiveItem is not { } item) return;
        ShowNowPlayingInspectFlyout(item, sender as FrameworkElement ?? NowPlayingInspectButton);
    }

    private void ShowNowPlayingInspectFlyout(NowPlayingItem item, FrameworkElement anchor)
    {
        var ghostStyle = Application.Current.Resources.TryGetValue("GlassGhostButtonStyle", out object? gObj) ? gObj as Style : null;
        var primaryText = ThemeService.Brush("TextPrimaryBrush");
        var secondaryText = ThemeService.Brush("TextSecondaryBrush");
        var borderBrush = ThemeService.Brush("BorderBrush");

        var root = new StackPanel { Width = 320, Spacing = 10 };

        // Header row
        var headerRow = new Grid { ColumnSpacing = 8 };
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.Children.Add(new TextBlock
        {
            Text = _nowPlayingSnapshot.IsMultiMonitor
                ? UiText.Format($"当前播放壁纸 · 显示器 {item.MonitorIndex + 1}")
                : UiText.Get("当前播放壁纸"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = secondaryText,
            VerticalAlignment = VerticalAlignment.Center
        });
        root.Children.Add(headerRow);

        // Preview + selectable full Title
        var heroGrid = new Grid { ColumnSpacing = 10 };
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var thumbFrame = new Border
        {
            Width = 56,
            Height = 56,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = borderBrush,
            Background = _nowPlayingThumbBgBrush ?? ThemeService.Brush("SurfaceBrush")
        };
        if (item.IsHiddenByRatingFilter || NowPlayingThumbImage.Source is null)
        {
            thumbFrame.Child = new FontIcon
            {
                Glyph = item.IsHiddenByRatingFilter ? "\uE72E" : "\uE91B",
                FontSize = 20,
                Foreground = secondaryText,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }
        else
        {
            thumbFrame.Child = new Image
            {
                Source = NowPlayingThumbImage.Source,
                Stretch = Stretch.UniformToFill
            };
        }
        heroGrid.Children.Add(thumbFrame);

        var titleText = new TextBlock
        {
            Text = item.DisplayTitle,
            FontSize = 14,
            LineHeight = 20,
            FontWeight = FontWeights.SemiBold,
            Foreground = primaryText,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(titleText, 1);
        heroGrid.Children.Add(titleText);
        root.Children.Add(heroGrid);

        // Metadata rows (all selectable)
        var metaPanel = new StackPanel { Spacing = 5 };
        void AddDetailRow(string label, string value, bool mono = false)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = secondaryText });
            var val = new TextBlock
            {
                Text = value,
                FontSize = 12,
                LineHeight = 18,
                Foreground = primaryText,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
            if (mono)
            {
                val.FontFamily = NowPlayingMonoFont;
                Typography.SetNumeralAlignment(val, FontNumeralAlignment.Tabular);
            }
            Grid.SetColumn(val, 1);
            row.Children.Add(val);
            metaPanel.Children.Add(row);
        }

        AddDetailRow(
            UiText.Get("工坊号"),
            item.WorkshopId ?? UiText.Get("本地壁纸（无工坊号）"),
            mono: item.WorkshopId is not null);

        if (!string.IsNullOrWhiteSpace(item.Wallpaper?.ProjectAuthor))
            AddDetailRow(UiText.Get("作者"), item.Wallpaper!.ProjectAuthor!);

        string folderPathDisplay = item.Wallpaper is { } matchedWp
            ? ResolveNowPlayingLocatePlan(matchedWp, allowCache: true).DisplayPath
            : UiText.Get("不在当前壁纸库中");
        AddDetailRow(UiText.Get("分类路径"), folderPathDisplay);

        if (item.IsHiddenByRatingFilter)
            AddDetailRow(UiText.Get("分级状态"), UiText.Get("受当前年龄分级或全年龄筛选隐藏"));

        root.Children.Add(metaPanel);

        // Feedback line
        var copyFeedback = new TextBlock
        {
            FontSize = 12,
            Foreground = ThemeService.Brush("PrimaryBrush"),
            Visibility = Visibility.Collapsed
        };

        void RunFlyoutCopy(WallpaperCopyKind kind)
        {
            bool ok = item.Wallpaper is { } wp
                ? WallpaperClipboardHelper.TryCopyWallpaper(wp, kind, out string? text)
                : WallpaperClipboardHelper.TryCopyWallpaper(item.DisplayTitle, item.WorkshopId, kind, out text, item.RawFilePath);
            if (!ok || text is null) return;
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            copyFeedback.Text = UiText.Format($"已复制：{text}");
            copyFeedback.Visibility = Visibility.Visible;
        }

        var compactStyle = Application.Current.Resources.TryGetValue("GlassCompactButtonStyle", out object? cObj) ? cObj as Style : null;
        // Copy buttons
        var copyShareBtn = new Button
        {
            Height = 32,
            MinHeight = 32,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new FontIcon { Glyph = "\uE8C8", FontSize = 13 },
                    new TextBlock
                    {
                        Text = item.WorkshopId is not null ? UiText.Get("复制壁纸名 + 工坊号") : UiText.Get("复制壁纸名"),
                        FontSize = 12,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                }
            }
        };
        if ((compactStyle ?? ghostStyle) is { } copyShareStyle) copyShareBtn.Style = copyShareStyle;
        copyShareBtn.Click += (_, _) => RunFlyoutCopy(WallpaperCopyKind.TitleAndWorkshopId);
        root.Children.Add(copyShareBtn);

        if (item.WorkshopId is not null)
        {
            var subCopyRow = new Grid { ColumnSpacing = 6 };
            subCopyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            subCopyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var copyTitleBtn = new Button
            {
                Height = 32,
                MinHeight = 32,
                Padding = new Thickness(12, 0, 12, 0),
                CornerRadius = new CornerRadius(6),
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Content = UiText.Get("仅复制壁纸名")
            };
            if ((compactStyle ?? ghostStyle) is { } copyTitleStyle) copyTitleBtn.Style = copyTitleStyle;
            copyTitleBtn.Click += (_, _) => RunFlyoutCopy(WallpaperCopyKind.TitleOnly);

            var copyIdBtn = new Button
            {
                Height = 32,
                MinHeight = 32,
                Padding = new Thickness(12, 0, 12, 0),
                CornerRadius = new CornerRadius(6),
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Content = UiText.Get("仅复制工坊号")
            };
            if ((compactStyle ?? ghostStyle) is { } copyIdStyle) copyIdBtn.Style = copyIdStyle;
            copyIdBtn.Click += (_, _) => RunFlyoutCopy(WallpaperCopyKind.WorkshopIdOnly);

            Grid.SetColumn(copyTitleBtn, 0);
            Grid.SetColumn(copyIdBtn, 1);
            subCopyRow.Children.Add(copyTitleBtn);
            subCopyRow.Children.Add(copyIdBtn);
            root.Children.Add(subCopyRow);
        }

        root.Children.Add(copyFeedback);

        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.RightEdgeAlignedBottom,
            Content = root
        };
        UiFlyouts.Decorate(flyout);

        // Locate button
        var locateBtn = new Button
        {
            Height = 32,
            MinHeight = 32,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = item.IsInLibrary,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new FontIcon { Glyph = "\uE8B7", FontSize = 13 },
                    new TextBlock { Text = UiText.Get("定位到分类目录"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center }
                }
            }
        };
        if (Application.Current.Resources.TryGetValue("GlassPrimaryButtonStyle", out object? pObj) && pObj is Style pStyle)
            locateBtn.Style = pStyle;
        locateBtn.Click += (_, _) =>
        {
            flyout.Hide();
            if (item.Wallpaper is { } wp)
                LocateWallpaperInClassificationFolder(wp);
        };
        root.Children.Add(locateBtn);

        _nowPlayingInspectFlyout?.Hide();
        _nowPlayingInspectFlyout = flyout;
        flyout.Closed += (_, _) =>
        {
            if (ReferenceEquals(_nowPlayingInspectFlyout, flyout))
                _nowPlayingInspectFlyout = null;
        };
        flyout.ShowAt(anchor);
    }

    private void NowPlayingLocate_Click(object sender, RoutedEventArgs e)
    {
        if (_nowPlayingSnapshot.ActiveItem is not { Wallpaper: { } wp })
        {
            ShowToastNotification(UiText.Get("无法定位分类"), UiText.Get("当前壁纸不在本地壁纸库中。"));
            return;
        }
        LocateWallpaperInClassificationFolder(wp);
    }

    internal void LocateWallpaperInClassificationFolder(WallpaperInfo wallpaper)
    {
        if (!CanTouchUi || wallpaper is null) return;

        // Respect SFW / Public Mode / age rating filter cleanly: never silently unmask hidden content!
        if (!IsWallpaperAllowedByCurrentRatingFilter(wallpaper))
        {
            UiSoundService.Shared.Play(UiSoundCue.SoftBack);
            ShowToastNotification(
                UiText.Get("当前壁纸已被分级筛选隐藏"),
                UiText.Get("当前开启了年龄分级或全年龄风景筛选，点击下方按钮可放宽筛选并定位。"),
                UiText.Get("放宽筛选并定位"),
                () => DispatcherQueue.TryEnqueue(() =>
                {
                    if (!CanTouchUi || !IsLoaded) return;
                    if (ViewModel.GeneralSceneryOnly)
                        SetGeneralSceneryOnly(false);
                    var relaxed = ClassificationHierarchyLocator.RelaxRatingFilterFor(ViewModel.AgeRatings, wallpaper.EffectiveArchiveRating);
                    if (ViewModel.AgeRatings != relaxed)
                    {
                        ViewModel.AgeRatings = relaxed;
                        RefreshAgeRatingFilters();
                    }
                    NavigateToWallpaperClassificationFolder(wallpaper);
                }));
            return;
        }

        NavigateToWallpaperClassificationFolder(wallpaper);
    }

    private ClassificationLocatePlan ResolveNowPlayingLocatePlan(WallpaperInfo wallpaper, bool allowCache = false)
    {
        string projectPath = wallpaper.ProjectJsonPath ?? "";
        var ageRatings = ViewModel.AgeRatings;
        bool generalScenery = ViewModel.GeneralSceneryOnly;
        bool showTopics = ViewModel.ShowTopicWorksInWorkView;
        int libraryCount = ViewModel.LibraryCount;
        var index = ViewModel.CurrentClassificationIndex;

        if (allowCache
            && _nowPlayingLocatePlanCache is { } cached
            && string.Equals(cached.ProjectPath, projectPath, StringComparison.OrdinalIgnoreCase)
            && cached.AgeRatings == ageRatings
            && cached.GeneralSceneryOnly == generalScenery
            && cached.ShowTopicWorks == showTopics
            && cached.LibraryCount == libraryCount
            && ReferenceEquals(cached.Index, index))
        {
            return cached.Plan;
        }

        var visibleScope = ViewModel.GetWallpapersSnapshot()
            .Where(wp => !string.IsNullOrWhiteSpace(wp.ProjectJsonPath) && IsWallpaperAllowedByCurrentRatingFilter(wp))
            .ToArray();

        var plan = ClassificationHierarchyLocator.ResolveStandardHierarchy(
            wallpaper,
            visibleScope,
            getOptions: (kind, path, scope) => ViewModel.ClassificationFolderOptions(kind, "", scope, folderPath: path),
            isInFolder: (wp, kind, keys) => ViewModel.IsInClassificationFolder(wp, kind, keys),
            showTopicWorks: showTopics,
            rootLabel: UiText.Get("壁纸库"));

        _nowPlayingLocatePlanCache = (projectPath, ageRatings, generalScenery, showTopics, libraryCount, index, plan);
        return plan;
    }

    private void NavigateToWallpaperClassificationFolder(WallpaperInfo wallpaper)
    {
        if (!CanTouchUi || !IsLoaded || wallpaper is null) return;
        try
        {
            WindowMaterialHelper.BringToFront(App.Current.MainWindow);
            CloseQuickLookImmediate();
            if (WallpaperSetsToggle.IsChecked == true)
                SetWallpaperSetsOpen(false);
            if (_showingPendingReviews)
                SetPendingReviewsVisible(false);
            if (_isBatchMode)
                SetBatchMode(false);
            if (_tagOrganizer.IsActive)
                ExitTagOrganizer(refreshIfPending: true);

            // GeneralSceneryOnly hides ClassificationPanel and ignores folder filters.
            // If locating an allowed Safe+Scenery wallpaper from Scenery Mode, exit Scenery Mode cleanly
            // while locking AgeRatings to Everyone so SFW privacy is strictly preserved.
            if (ViewModel.GeneralSceneryOnly)
            {
                if (ViewModel.AgeRatings != WallpaperRatingFilter.Everyone)
                {
                    _ratingsBeforePublicMode = ViewModel.AgeRatings;
                    ViewModel.AgeRatings = WallpaperRatingFilter.Everyone;
                }
                SetGeneralSceneryOnly(false);
            }

            // Clear conflicting search / view filters cleanly (preserving user's rating filter)
            ClearAllSearchState(updateUi: false);
            ViewModel.SelectedCategory = "All";
            ViewModel.MissingCharacterOnly = false;
            ViewModel.UnclassifiedOnly = false;
            ViewModel.ThemeCachedOnly = false;
            ViewModel.SetWorkshopFavoriteFilter(null);
            MissingCharacterToggle.IsChecked = false;
            UnclassifiedOnlyToggle.IsChecked = false;
            ThemeCachedOnlyToggle.IsChecked = false;
            WorkshopFavoritesToggle.IsChecked = false;

            // Ensure standard classification folder view is open
            ClassificationToggle.IsChecked = true;
            AllWallpapersTab.IsChecked = false;
            ClassificationPanel.Visibility = Visibility.Visible;
            var themes = ThemeService.Active;
            RefreshFolderChromeWash(themes);
            ApplyFolderChromeReadability(themes);

            var plan = ResolveNowPlayingLocatePlan(wallpaper, allowCache: false);

            // Reset in-memory _folderPath groupings to standard hierarchy (clears any stale Depth-2+ custom
            // grouping such as ColorTone without overwriting user's saved ClassificationDirectorySettings).
            _folderPath.GoTo(0);
            _folderPath.ResetGroupingsForStandardHierarchy(plan.Depth0Grouping, plan.Depth1Grouping);
            if (plan.TargetFolders.Length > 0)
            {
                var savedTargets = plan.TargetFolders
                    .Select(f => new SavedGalleryFolder(f.Key, f.Name))
                    .ToArray();
                _folderPath.RestoreFolders(savedTargets);
            }

            _showFolderWallpapers = false;
            ApplyClassificationFolder();
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            RefreshNowPlayingUi();

            // Trigger brief highlight + scroll into view after layout pass
            StartLocateHighlight(wallpaper);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"NavigateToWallpaperClassificationFolder failed: {ex.Message}");
        }
    }

    internal bool IsLocateHighlighted(WallpaperGalleryEntry? entry) =>
        _locateHighlightedProjectPath is { Length: > 0 } target
        && entry?.Folder is null
        && entry?.Wallpaper?.ProjectJsonPath is { Length: > 0 } path
        && string.Equals(path, target, StringComparison.OrdinalIgnoreCase);

    private void StartLocateHighlight(WallpaperInfo wallpaper)
    {
        StopLocateHighlightTimer(clearVisuals: true);
        _locateHighlightedProjectPath = wallpaper.ProjectJsonPath;

        DispatcherQueue.TryEnqueue(() =>
        {
            if (!CanTouchUi || !IsLoaded) return;
            var match = WallpaperList.Items.OfType<WallpaperGalleryEntry>()
                .FirstOrDefault(e => e.Folder is null && e.Wallpaper is not null && e.Wallpaper.Equals(wallpaper));
            if (match is not null)
            {
                try { WallpaperList.ScrollIntoView(match, ScrollIntoViewAlignment.Leading); }
                catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException) { }
            }
            SyncRealizedLocateHighlights();

            // Re-sync one tick later in case ScrollIntoView realized the target container asynchronously
            DispatcherQueue.TryEnqueue(() =>
            {
                if (CanTouchUi && IsLoaded && _locateHighlightedProjectPath is not null)
                    SyncRealizedLocateHighlights();
            });
        });

        _locateHighlightTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2400) };
        _locateHighlightTimer.Tick += OnLocateHighlightTimerTick;
        _locateHighlightTimer.Start();
    }

    private void OnLocateHighlightTimerTick(object? sender, object e) =>
        StopLocateHighlightTimer(clearVisuals: true);

    private void StopLocateHighlightTimer(bool clearVisuals)
    {
        if (_locateHighlightTimer is { } timer)
        {
            timer.Stop();
            timer.Tick -= OnLocateHighlightTimerTick;
            _locateHighlightTimer = null;
        }
        if (clearVisuals)
        {
            _locateHighlightedProjectPath = null;
            SyncRealizedLocateHighlights();
        }
    }

    private void SyncRealizedLocateHighlights()
    {
        if (WallpaperList?.ItemsPanelRoot is not { } panel) return;
        foreach (var child in panel.Children)
        {
            if (child is GridViewItem { Content: WallpaperGalleryEntry entry, ContentTemplateRoot: WallpaperItem card })
                card.SetLocateHighlighted(IsLocateHighlighted(entry));
        }
    }
}
