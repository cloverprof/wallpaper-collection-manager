using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Services;
using Windows.System;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    private ImageSlot _wsSourceCover = null!;
    private Border _wsSourceCoverFrame = null!;
    private TextBlock _wsSourceTitle = null!;
    private TextBlock _wsSourceCreator = null!;
    private HyperlinkButton _wsOpenVideoBtn = null!;
    private StackPanel _wsCloudRow = null!;
    private TextBlock _wsStatusNote = null!;
    private Border _wsDupAlertStrip = null!;
    private FontIcon _wsDupAlertIcon = null!;
    private TextBlock _wsDupAlertText = null!;
    private Button _wsDupAlertActionBtn = null!;
    private Button _wsDupAlertJumpBtn = null!;
    private string? _wsDupAlertPeerKey;
    private CheckBox _wsCleanupCheck = null!;
    private Button _wsSkipButton = null!;
    private Button _wsMoreButton = null!;
    private TextBox _wsSearchBox = null!;
    private Button _wsSearchBtn = null!;

    private void InitializeWorkspace()
    {
        SourceInfoGrid.Children.Clear();
        SourceInfoGrid.ColumnDefinitions.Clear();
        SourceInfoGrid.RowDefinitions.Clear();
        SourceInfoGrid.ColumnSpacing = 16;
        SourceInfoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        SourceInfoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _wsSourceCover = CreateImageSlot(cornerRadius: 8, preferredStretch: Stretch.UniformToFill);
        _wsSourceCoverFrame = _wsSourceCover.Frame;
        _wsSourceCoverFrame.Width = 224;
        _wsSourceCoverFrame.Height = 126;
        _wsSourceCoverFrame.VerticalAlignment = VerticalAlignment.Center;
        _wsSourceCoverFrame.Tapped += (_, e) =>
        {
            if (IsEventFromRetryButton(e.OriginalSource))
                return;
            e.Handled = true;
            if (CurrentItem is { } cur) OpenInspectorForCurrent(cur);
        };
        ToolTipService.SetToolTip(_wsSourceCoverFrame, UiText.Get("按空格放大对比"));
        Grid.SetColumn(_wsSourceCoverFrame, 0);
        SourceInfoGrid.Children.Add(_wsSourceCoverFrame);

        var right = new Grid { RowSpacing = 4, VerticalAlignment = VerticalAlignment.Center };
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var titleRow = new Grid { ColumnSpacing = 10 };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _wsSourceTitle = new TextBlock
        {
            FontSize = 18,
            LineHeight = 24,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimaryBrush,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true
        };
        _wsOpenVideoBtn = new HyperlinkButton
        {
            Content = UiText.Get("打开视频") + " ↗",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimaryBrush,
            Padding = new Thickness(4, 2, 4, 2),
            VerticalAlignment = VerticalAlignment.Top
        };
        Grid.SetColumn(_wsOpenVideoBtn, 1);
        titleRow.Children.Add(_wsSourceTitle);
        titleRow.Children.Add(_wsOpenVideoBtn);
        Grid.SetRow(titleRow, 0);
        right.Children.Add(titleRow);

        _wsSourceCreator = new TextBlock
        {
            FontSize = 14,
            Foreground = _textSecondaryBrush,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true
        };
        Grid.SetRow(_wsSourceCreator, 1);
        right.Children.Add(_wsSourceCreator);

        _wsCloudRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Visibility = Visibility.Collapsed };
        Grid.SetRow(_wsCloudRow, 2);
        right.Children.Add(_wsCloudRow);

        _wsStatusNote = new TextBlock
        {
            FontSize = 13,
            Foreground = _textSecondaryBrush,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true,
            Visibility = Visibility.Collapsed
        };
        Grid.SetRow(_wsStatusNote, 3);
        right.Children.Add(_wsStatusNote);

        _wsDupAlertIcon = new FontIcon
        {
            Glyph = "\uE7BA",
            FontSize = 14,
            Foreground = _dotPendingBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        _wsDupAlertText = new TextBlock
        {
            FontSize = 13,
            LineHeight = 19,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimaryBrush,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true,
            VerticalAlignment = VerticalAlignment.Center
        };
        _wsDupAlertActionBtn = new Button
        {
            Content = UiText.Get("设为只移出"),
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Foreground = _dotPendingBrush,
            Background = _transparentBrush,
            BorderBrush = _dotPendingBrush,
            BorderThickness = new Thickness(1)
        };
        ToolTipService.SetToolTip(_wsDupAlertActionBtn, UiText.Get("取消本视频的订阅并标为只移出，避免重复下载。"));
        _wsDupAlertActionBtn.Click += (_, _) => OnDuplicateAlertSetCleanupOnlyClicked();
        _wsDupAlertJumpBtn = CreateGlassGhostButton(UiText.Get("跳到同款视频"), padH: 12);
        _wsDupAlertJumpBtn.FontSize = 12;
        ToolTipService.SetToolTip(_wsDupAlertJumpBtn, UiText.Get("切换到另一条同款壁纸视频查看其当前选择。"));
        _wsDupAlertJumpBtn.Click += (_, _) => OnDuplicateAlertJumpToPeerClicked();
        var dupGrid = new Grid { ColumnSpacing = 8 };
        dupGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        dupGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        dupGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        dupGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_wsDupAlertIcon, 0);
        Grid.SetColumn(_wsDupAlertText, 1);
        Grid.SetColumn(_wsDupAlertActionBtn, 2);
        Grid.SetColumn(_wsDupAlertJumpBtn, 3);
        dupGrid.Children.Add(_wsDupAlertIcon);
        dupGrid.Children.Add(_wsDupAlertText);
        dupGrid.Children.Add(_wsDupAlertActionBtn);
        dupGrid.Children.Add(_wsDupAlertJumpBtn);
        _wsDupAlertStrip = new Border
        {
            Background = _dupAlertTintBrush,
            BorderBrush = _dotPendingBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(0, 2, 0, 2),
            Visibility = Visibility.Collapsed,
            Child = dupGrid
        };
        Grid.SetRow(_wsDupAlertStrip, 4);
        right.Children.Add(_wsDupAlertStrip);

        var actionRow = new Grid { ColumnSpacing = 10, Margin = new Thickness(0, 4, 0, 0) };
        actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _wsCleanupCheck = new CheckBox
        {
            MinWidth = 0,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center
        };
        _wsCleanupCheck.Click += (_, _) => OnWorkspaceCleanupToggled();

        _wsSkipButton = CreateGlassGhostButton(UiText.Get("跳过并保留视频"), padH: 12);
        ToolTipService.SetToolTip(_wsSkipButton, UiText.Get("取消订阅并保留在当前视频列表，不会移出或自动跳下一条。"));
        _wsSkipButton.Click += (_, _) => OnWorkspaceSkipClicked();

        var moreMenu = UiFlyouts.CreateMenu();
        moreMenu.Opening += (_, _) =>
        {
            if (CurrentItem is { } cur) PopulateWorkspaceMoreMenu(cur, moreMenu);
        };
        moreMenu.Closed += (_, _) => moreMenu.Items.Clear();
        _wsMoreButton = CreateGlassGhostButton(padH: 0);
        _wsMoreButton.Content = new FontIcon { Glyph = "\uE712", FontSize = 14 };
        _wsMoreButton.Width = 30;
        _wsMoreButton.Flyout = moreMenu;
        ToolTipService.SetToolTip(_wsMoreButton, UiText.Get("更多操作"));
        AutomationProperties.SetName(_wsMoreButton, UiText.Get("更多操作"));

        Grid.SetColumn(_wsSkipButton, 1);
        Grid.SetColumn(_wsMoreButton, 2);
        actionRow.Children.Add(_wsCleanupCheck);
        actionRow.Children.Add(_wsSkipButton);
        actionRow.Children.Add(_wsMoreButton);
        Grid.SetRow(actionRow, 5);
        right.Children.Add(actionRow);

        Grid.SetColumn(right, 1);
        SourceInfoGrid.Children.Add(right);

        // Fixed dedicated inline manual search row in WorkspaceContentGrid (never reparented).
        WorkspaceSearchHost.Children.Clear();
        WorkspaceSearchHost.ColumnDefinitions.Clear();
        WorkspaceSearchHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        WorkspaceSearchHost.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _wsSearchBox = new TextBox
        {
            FontSize = 13,
            Padding = new Thickness(10, 0, 8, 0),
            PlaceholderText = UiText.Get("输入壁纸名称或工坊ID")
        };
        if (Application.Current.Resources.TryGetValue("GlassEmbeddedTextBoxStyle", out object? tbStyleObj) && tbStyleObj is Style tbStyle)
            _wsSearchBox.Style = tbStyle;
        _wsSearchBox.Height = 30;
        var wsSearchFrame = new Border { Child = _wsSearchBox };
        if (Application.Current.Resources.TryGetValue("GlassAttachedInputStyle", out object? attStyleObj) && attStyleObj is Style attStyle)
            wsSearchFrame.Style = attStyle;
        wsSearchFrame.Height = 32;
        _wsSearchBtn = new Button
        {
            Content = UiText.Get("查找更多"),
            Height = 32,
            Padding = new Thickness(14, 0, 14, 0),
            CornerRadius = new CornerRadius(8),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        if (Application.Current.Resources.TryGetValue("GlassPrimaryButtonStyle", out object? primaryBtnStyleObj) && primaryBtnStyleObj is Style primaryBtnStyle)
            _wsSearchBtn.Style = primaryBtnStyle;
        ToolTipService.SetToolTip(_wsSearchBtn, UiText.Get("使用上方关键词或工坊 ID 搜索并合并候选。"));
        _wsSearchBtn.Click += (_, _) => _ = RunWorkspaceManualSearchAsync();
        _wsSearchBox.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                _ = RunWorkspaceManualSearchAsync();
            }
        };
        Grid.SetColumn(_wsSearchBtn, 1);
        WorkspaceSearchHost.Children.Add(wsSearchFrame);
        WorkspaceSearchHost.Children.Add(_wsSearchBtn);
    }

    private void UpdateSourceHeaderMetrics(BilibiliV3WindowMetrics metrics)
    {
        if (_wsSourceCoverFrame is null) return;
        var sz = BilibiliComparisonLayout.ResolveV3TopBiliCoverSize(metrics.AvailableWidth);
        _wsSourceCoverFrame.Width = sz.Width;
        _wsSourceCoverFrame.Height = sz.Height;
        SourceInfoGrid.MinHeight = Math.Max(sz.Height, metrics.SourceInfoHeight - 16);
    }

    private void BindWorkspaceForItem(BilibiliHarvestItem item)
    {
        SourceInfoGrid.Visibility = Visibility.Visible;
        WorkspaceToolbarHost.Visibility = Visibility.Visible;
        var snap = _coordinator.GetWorkspaceSnapshot(item.Key);
        if (snap is null)
        {
            RenderEmptyWorkspace();
            return;
        }

        _wsSourceTitle.Foreground = _textPrimaryBrush;
        _wsSourceCreator.Foreground = _textSecondaryBrush;
        _wsStatusNote.Foreground = _textSecondaryBrush;
        _wsOpenVideoBtn.Foreground = _textPrimaryBrush;
        _wsSourceTitle.Text = string.IsNullOrWhiteSpace(snap.Video.Title) ? snap.ItemKey : snap.Video.Title;
        string creator = string.IsNullOrWhiteSpace(snap.Video.OwnerName) ? snap.Video.SourceName : $"{snap.Video.OwnerName} · {snap.Video.SourceName}";
        _wsSourceCreator.Text = creator;
        BindExternalOpenButton(_wsOpenVideoBtn, snap.Video.VideoUrl);

        if (snap.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper)
        {
            _wsSourceCover.ClearAll();
            _wsSourceCoverFrame.Visibility = Visibility.Collapsed;
        }
        else
        {
            _wsSourceCoverFrame.Visibility = Visibility.Visible;
            double scale = Root.XamlRoot?.RasterizationScale ?? 1.0;
            var target = BilibiliComparisonLayout.ResolveBiliListDecodeTarget(_wsSourceCoverFrame.Width > 0 ? _wsSourceCoverFrame.Width : 200, scale);
            _coordinator.TryGetExactDisplayCoverBytes(snap.Video.CoverUrl, target.PixelWidth, out var bytes);
            BindImageSlot(_wsSourceCover, true, snap.Video.CoverUrl ?? snap.ItemKey, 0, snap.Video.CoverUrl, bytes, target, priorityOverride: ImageFetchPriority.P0);
        }

        // Cloud links row (domain only — never dump giant raw URLs across the workspace!)
        RenderWorkspaceCloudLinks(snap);

        bool isIgnored = snap.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper;
        WorkspaceToolbarHost.Visibility = isIgnored ? Visibility.Collapsed : Visibility.Visible;
        if (isIgnored)
            WorkspaceSearchHost.Visibility = Visibility.Collapsed;

        // Status note (manual pick filtered out / cloud explanation / non-wallpaper note)
        if (snap.IsManualPickFilteredOut)
        {
            _wsStatusNote.Visibility = Visibility.Visible;
            _wsStatusNote.Text = UiText.Get("之前选的版本已被筛掉");
            _wsStatusNote.Foreground = _dotPendingBrush;
        }
        else if (isIgnored)
        {
            _wsStatusNote.Visibility = Visibility.Visible;
            _wsStatusNote.Text = UiText.Get("非壁纸视频，不加载封面，不参与订阅或移出。");
            _wsStatusNote.Foreground = _textSecondaryBrush;
        }
        else if (snap.Bucket == BilibiliHarvestBucket.SuspectedFakeCloudOnly)
        {
            _wsStatusNote.Visibility = Visibility.Visible;
            _wsStatusNote.Text = UiText.Get("视频里有网盘链接，暂时没找到对应的工坊作品。");
            _wsStatusNote.Foreground = _textSecondaryBrush;
        }
        else if (snap.Bucket == BilibiliHarvestBucket.AlreadyOwned)
        {
            _wsStatusNote.Visibility = Visibility.Visible;
            _wsStatusNote.Text = UiText.Get("已在库中");
            _wsStatusNote.Foreground = _dotExactBrush;
        }
        else
        {
            _wsStatusNote.Visibility = Visibility.Collapsed;
        }

        // Prominent duplicate-wallpaper alert strip (amber bordered translucent strip + 1-click actions).
        UpdateWorkspaceDuplicateAlertStrip(item, snap, isIgnored);

        UpdateWorkspaceCleanupControls(snap);
        UpdateWorkspaceToolbarForItem(item, snap);
        _wsSearchBox.Text = item.CleanedTitle.CleanedQuery;

        if (snap.Bucket == BilibiliHarvestBucket.SuspectedCompilation || snap.CompilationEntries.Length > 0)
            RenderCompilationWorkspace(item, snap);
        else
            RenderCandidateGrid(item, snap);

        if (!_suppressAutoScoreSchedule && !_isScanning && !_isExecuting && !_isBatchLookupRunning && BilibiliHarvestCoordinator.HasUncomparedNonDirectCandidate(item))
            ScheduleLoadedCoverAutoScore(item);
    }

    private void UpdateWorkspaceCleanupControls(WorkbenchWorkspaceSnapshot snap)
    {
        bool showClean = snap.CanCleanOnBilibili && snap.Bucket != BilibiliHarvestBucket.IgnoredNonWallpaper;
        _wsCleanupCheck.Visibility = showClean ? Visibility.Visible : Visibility.Collapsed;
        _wsCleanupCheck.IsChecked = snap.CleanedInSession || snap.ShouldCleanup;
        _wsCleanupCheck.IsEnabled = !snap.CleanedInSession && !_isScanning && !_isExecuting;

        bool isWatchLater = snap.Video.SourceKind == BilibiliSourceKind.WatchLater;
        string targetName = isWatchLater ? UiText.Get("稍后再看") : UiText.Get("收藏夹");
        _wsCleanupCheck.Content = snap.CleanupLabelMode switch
        {
            V3CleanupLabelMode.RemoveAfterSingleSubscription =>
                isWatchLater ? UiText.Get("订阅成功后从稍后再看移出") : UiText.Format($"订阅成功后从{targetName}移出"),
            V3CleanupLabelMode.SelectedKeepAfterSubscription =>
                isWatchLater ? UiText.Get("订阅成功后从稍后再看移出") : UiText.Format($"订阅成功后从{targetName}移出"),
            V3CleanupLabelMode.RemoveAfterAllCompilationSubscriptions =>
                UiText.Get("所选壁纸全部订阅成功后移出"),
            _ => isWatchLater ? UiText.Get("从稍后再看移出") : UiText.Get("移出收藏夹")
        };

        _wsSkipButton.Visibility = snap.Bucket == BilibiliHarvestBucket.IgnoredNonWallpaper ? Visibility.Collapsed : Visibility.Visible;
        _wsSkipButton.IsEnabled = !_isScanning && !_isExecuting;
        _wsSkipButton.Content = snap.IsSkipped ? UiText.Get("已跳过") : UiText.Get("跳过并保留视频");
    }

    private void RenderWorkspaceCloudLinks(WorkbenchWorkspaceSnapshot snap)
    {
        _wsCloudRow.Children.Clear();
        if (snap.CloudLinks.Length == 0)
        {
            _wsCloudRow.Visibility = Visibility.Collapsed;
            return;
        }
        _wsCloudRow.Visibility = Visibility.Visible;
        foreach (string rawUrl in snap.CloudLinks.Distinct(StringComparer.OrdinalIgnoreCase).Take(2))
        {
            string domain = TryBuildHttpUri(rawUrl, out var uri) && uri is not null ? uri.Host : TruncateUrl(rawUrl);
            var openBtn = new HyperlinkButton
            {
                Content = domain + " ↗",
                FontSize = 13,
                Padding = new Thickness(2, 0, 2, 0),
                NavigateUri = uri,
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTipService.SetToolTip(openBtn, rawUrl);

            var copyBtn = new Button
            {
                Content = UiText.Get("复制链接"),
                Height = 30,
                Padding = new Thickness(10, 0, 10, 0),
                FontSize = 12,
                CornerRadius = new CornerRadius(6),
                VerticalAlignment = VerticalAlignment.Center
            };
            string urlCopy = rawUrl;
            copyBtn.Click += (_, _) =>
            {
                CopyTextToClipboard(urlCopy);
                UiSoundService.Shared.Play(UiSoundCue.Tap);
                _options.ShowToast(UiText.Get("已复制链接"), domain);
            };
            _wsCloudRow.Children.Add(openBtn);
            _wsCloudRow.Children.Add(copyBtn);
        }
    }

    private void RenderEmptyWorkspace()
    {
        ReleaseActiveCards();
        ReleaseCompilationSlots();
        _currentWorkspacePlan = null;
        _currentWorkspacePlanItemKey = null;
        _wsSourceCover?.ClearAll();
        SourceInfoGrid.Visibility = Visibility.Collapsed;
        WorkspaceToolbarHost.Visibility = Visibility.Collapsed;
        WorkspaceSearchHost.Visibility = Visibility.Collapsed;
        CandidateGridHost.Children.Clear();
        CandidateGridHost.RowDefinitions.Clear();
        CandidateGridHost.ColumnDefinitions.Clear();
        var empty = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(_railSearchQuery)
                ? UiText.Get("当前分类暂无视频")
                : UiText.Get("没有匹配搜索条件的视频"),
            FontSize = 14,
            Foreground = _textSecondaryBrush,
            Margin = new Thickness(0, 48, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        CandidateGridHost.Children.Add(empty);
    }

    private void RenderHistoryWorkspace()
    {
        ReleaseActiveCards();
        ReleaseCompilationSlots();
        _currentWorkspacePlan = null;
        _currentWorkspacePlanItemKey = null;
        _wsSourceCover?.ClearAll();
        SourceInfoGrid.Visibility = Visibility.Collapsed;
        WorkspaceToolbarHost.Visibility = Visibility.Collapsed;
        WorkspaceSearchHost.Visibility = Visibility.Collapsed;
        CandidateGridHost.Children.Clear();
        CandidateGridHost.RowDefinitions.Clear();
        CandidateGridHost.ColumnDefinitions.Clear();

        var entries = _coordinator.HistoryStore.LoadEntries();
        _cachedHistoryCount = entries.Count;
        var stack = new StackPanel { Spacing = 6, Padding = new Thickness(0, 4, 0, 12) };

        var header = new Grid { Margin = new Thickness(4, 0, 4, 6) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new TextBlock
        {
            Text = UiText.Get("操作记录") + $"  ({entries.Count})",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        if (entries.Count > 0)
        {
            var clearBtn = new Button
            {
                Content = UiText.Get("清空历史"),
                Height = 30,
                Padding = new Thickness(12, 0, 12, 0),
                CornerRadius = new CornerRadius(6),
                VerticalContentAlignment = VerticalAlignment.Center
            };
            clearBtn.Click += (_, _) => _ = ConfirmAndClearHistoryAsync();
            Grid.SetColumn(clearBtn, 1);
            header.Children.Add(clearBtn);
        }
        stack.Children.Add(header);

        if (entries.Count == 0)
        {
            stack.Children.Add(new TextBlock
            {
                Text = UiText.Get("暂无移出历史"),
                FontSize = 14,
                Foreground = _textSecondaryBrush,
                Margin = new Thickness(4, 24, 0, 0)
            });
            CandidateGridHost.Children.Add(stack);
            return;
        }

        foreach (var entry in entries)
        {
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(108) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var time = new TextBlock
            {
                Text = entry.TimestampUtc.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.CurrentCulture),
                FontSize = 12,
                Foreground = _textSecondaryBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
            Typography.SetNumeralAlignment(time, FontNumeralAlignment.Tabular);

            var title = new HyperlinkButton
            {
                Content = new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(entry.Title) ? entry.Bvid : entry.Title,
                    FontSize = 14,
                    Foreground = _textPrimaryBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis
                },
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left
            };
            BindExternalOpenButton(title, entry.VideoUrl);

            var src = new TextBlock { Text = entry.SourceName, FontSize = 13, Foreground = _textSecondaryBrush, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            var ids = new TextBlock
            {
                Text = entry.SubscribedWorkshopIds.Length == 0 ? "—" : entry.SubscribedWorkshopIds.Length == 1
                    ? entry.SubscribedWorkshopIds[0].ToString(CultureInfo.InvariantCulture)
                    : $"×{entry.SubscribedWorkshopIds.Length}",
                FontSize = 12,
                Foreground = _textSecondaryBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
            var open = new HyperlinkButton { Content = "↗", Padding = new Thickness(4, 0, 4, 0) };
            BindExternalOpenButton(open, entry.VideoUrl);

            Grid.SetColumn(title, 1);
            Grid.SetColumn(src, 2);
            Grid.SetColumn(ids, 3);
            Grid.SetColumn(open, 4);
            row.Children.Add(time);
            row.Children.Add(title);
            row.Children.Add(src);
            row.Children.Add(ids);
            row.Children.Add(open);

            stack.Children.Add(new Border
            {
                Background = _cardBrush,
                BorderBrush = _borderHairlineBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 8, 12, 8),
                Child = row
            });
        }
        CandidateGridHost.Children.Add(stack);
    }

    private void OnWorkspaceCleanupToggled()
    {
        if (_isScanning || _isExecuting || CurrentItem is not { } item) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        var res = _coordinator.SetCleanupChecked(item.Key, _wsCleanupCheck.IsChecked == true);
        if (!res.Succeeded) return;
        AfterItemMutated(item);
    }

    private void OnWorkspaceSkipClicked()
    {
        if (_isScanning || _isExecuting || CurrentItem is not { } item) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        var res = _coordinator.SkipVideo(item.Key);
        if (!res.Succeeded) return;
        AfterItemMutated(item);
    }

    private void AfterItemMutated(BilibiliHarvestItem item)
    {
        RefreshVisibleWheelStates();
        if (ReferenceEquals(CurrentItem, item))
            BindWorkspaceForItem(item);
        UpdateExecutionBar();
        if (_isSpaceDrawerOpen) RefreshSpaceDrawerItems();
        PersistCheckpointNowIfIdle();
    }

    private static void BindExternalOpenButton(HyperlinkButton btn, string? url)
    {
        if (TryBuildHttpUri(url, out var uri))
        {
            btn.IsEnabled = true;
            btn.NavigateUri = uri;
            ToolTipService.SetToolTip(btn, url);
        }
        else
        {
            btn.IsEnabled = false;
            btn.NavigateUri = null;
            ToolTipService.SetToolTip(btn, null);
        }
    }

    private static bool TryBuildHttpUri(string? url, out Uri? uri)
    {
        uri = null;
        return !string.IsNullOrWhiteSpace(url)
            && Uri.TryCreate(url, UriKind.Absolute, out uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    private static async Task LaunchUrlSafeAsync(string? url)
    {
        if (!TryBuildHttpUri(url, out var uri) || uri is null) return;
        try { await Launcher.LaunchUriAsync(uri); }
        catch (Exception) { }
    }

    private void UpdateWorkspaceDuplicateAlertStrip(BilibiliHarvestItem item, WorkbenchWorkspaceSnapshot snap, bool isIgnored)
    {
        if (isIgnored || snap.Bucket == BilibiliHarvestBucket.SuspectedCompilation)
        {
            _wsDupAlertStrip.Visibility = Visibility.Collapsed;
            _wsDupAlertPeerKey = null;
            return;
        }

        var selectedPeer = _coordinator.GetSelectedDuplicatePeer(item.Key);
        var peers = selectedPeer is null ? _coordinator.GetDuplicateWallpaperPeers(item.Key) : [];

        if (selectedPeer is null && peers.Length == 0)
        {
            _wsDupAlertStrip.Visibility = Visibility.Collapsed;
            _wsDupAlertPeerKey = null;
            return;
        }

        _wsDupAlertStrip.Visibility = Visibility.Visible;
        _wsDupAlertStrip.Background = _dupAlertTintBrush;
        _wsDupAlertStrip.BorderBrush = _dotPendingBrush;
        _wsDupAlertIcon.Foreground = _dotPendingBrush;
        _wsDupAlertActionBtn.IsEnabled = !_isScanning && !_isExecuting;
        _wsDupAlertJumpBtn.IsEnabled = !_isScanning && !_isExecuting;
        _wsDupAlertJumpBtn.Visibility = Visibility.Visible;

        if (selectedPeer is { HasDifferentWorkshopId: true })
        {
            string peerTitle = FormatDuplicatePeerLabel(selectedPeer.Peer);
            _wsDupAlertPeerKey = selectedPeer.Peer.Key;
            _wsDupAlertIcon.Glyph = "\uE7BA";
            _wsDupAlertText.Text = UiText.Format($"重复壁纸提醒：另一同款视频已选不同版本（{peerTitle}），可能重复下载");
            _wsDupAlertText.Foreground = _dotPendingBrush;
            _wsDupAlertActionBtn.Visibility = snap.CanCleanOnBilibili && !snap.CleanedInSession
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        else if (selectedPeer is not null)
        {
            string peerTitle = FormatDuplicatePeerLabel(selectedPeer.Peer);
            _wsDupAlertPeerKey = selectedPeer.Peer.Key;
            _wsDupAlertIcon.Glyph = "\uE946";
            _wsDupAlertText.Text = UiText.Format($"同款壁纸已在另一视频选定（{peerTitle}），可只移出本视频");
            _wsDupAlertText.Foreground = _textPrimaryBrush;
            bool alreadyCleanupOnly = !snap.ShouldSubscribe
                && snap.ShouldCleanup
                && snap.CleanupIntent == CleanupIntent.ExplicitRemoval;
            _wsDupAlertActionBtn.Visibility = snap.CanCleanOnBilibili && !snap.CleanedInSession && !alreadyCleanupOnly
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        else
        {
            var peer = peers[0];
            string peerTitle = FormatDuplicatePeerLabel(peer);
            _wsDupAlertPeerKey = peer.Key;
            _wsDupAlertIcon.Glyph = "\uE7BA";
            _wsDupAlertText.Text = UiText.Format($"检测到同款壁纸视频（{peerTitle}），只需在一个视频中订阅");
            _wsDupAlertText.Foreground = _textPrimaryBrush;
            _wsDupAlertActionBtn.Visibility = Visibility.Collapsed;
        }
    }

    private void OnDuplicateAlertSetCleanupOnlyClicked()
    {
        if (_isClosed || _isScanning || _isExecuting || CurrentItem is not { } item)
            return;
        var res = _coordinator.SetDuplicatePeerCleanupOnly(item.Key);
        if (!res.Succeeded) return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        AfterItemMutated(item);
    }

    private void OnDuplicateAlertJumpToPeerClicked()
    {
        if (_isClosed || string.IsNullOrWhiteSpace(_wsDupAlertPeerKey))
            return;
        var peer = _coordinator.FindItemByKey(_wsDupAlertPeerKey);
        if (peer is null)
            return;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        ClearRailSearchWithoutRebuild();
        _activeTab = BilibiliHarvestSpaceStats.MapBucketToTab(peer.Bucket);
        _userSwitchedTab = true;
        UpdateBucketVisuals();
        RebuildCurrentBucketList(preserveSelection: false);
        int idx = Array.FindIndex(_currentBucketItems, i => string.Equals(i.Key, peer.Key, StringComparison.Ordinal));
        if (idx >= 0)
            SelectWheelIndex(idx, animate: true, debounceWorkspace: false);
    }

    private static string TruncateUrl(string url) => url.Length <= 42 ? url : url[..39] + "…";

    private static string FormatDuplicatePeerLabel(BilibiliHarvestItem peer)
    {
        string raw = string.IsNullOrWhiteSpace(peer.Video.Title) ? peer.Key : peer.Video.Title.Trim();
        return raw.Length <= 28 ? raw : raw[..25] + "…";
    }
}
