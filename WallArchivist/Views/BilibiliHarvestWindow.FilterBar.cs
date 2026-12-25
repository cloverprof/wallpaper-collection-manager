using System.IO;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using WallArchivist.Services;
using static WallArchivist.Services.BilibiliCompareViewModel;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    private static readonly BilibiliHarvestBucket[] RankedBuckets =
        [BilibiliHarvestBucket.HighConfidence, BilibiliHarvestBucket.NeedsReview];
    private readonly BilibiliCandidatePreferencesStore _preferenceStore = new();

    private Grid _stdToolbar = null!;
    private TextBlock _tbResultCount = null!;
    private Button _tbSortBtn = null!;
    private Button _tbFilterBtn = null!;
    private Button _tbFindMoreBtn = null!;
    private Button _tbRescoreItemBtn = null!;
    private Button _tbRetryFailedBtn = null!;
    private Button _tbLargeBtn = null!;
    private Border _tbLargeLine = null!;
    private Button _tbCompactBtn = null!;
    private Border _tbCompactLine = null!;
    private Button _tbCompareBtn = null!;

    private Grid _compToolbar = null!;
    private TextBlock _compSummaryText = null!;
    private Button _compSelectAllBtn = null!;
    private Button _compDeselectAllBtn = null!;
    private Button _compLookupAltsBtn = null!;

    private BilibiliHarvestBucket CurrentBucket => MapTabToBucket(_activeTab) ?? BilibiliHarvestBucket.HighConfidence;
    private BilibiliCandidatePreferences Preferences => _coordinator.ActivePreferences;
    private BilibiliCandidatePolicy CurrentPolicy => Preferences.GetPolicyForBucket(CurrentBucket);

    private static bool IsRanked(BilibiliHarvestItem item) =>
        item.Bucket is BilibiliHarvestBucket.HighConfidence or BilibiliHarvestBucket.NeedsReview;

    private static string[] SortLabels() =>
        [UiText.Get("推荐顺序"), UiText.Get("订阅最多"), UiText.Get("好评最高"),
         UiText.Get("体积最小"), UiText.Get("体积最大"), UiText.Get("封面最像")];

    private void InitializeCandidateToolbar()
    {
        EnsureCandidatePreferencesLoaded();
        WorkspaceToolbarHost.Children.Clear();

        // Standard single-video candidate toolbar (44 DIP)
        _stdToolbar = new Grid { ColumnSpacing = 8, VerticalAlignment = VerticalAlignment.Center };
        _stdToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _stdToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _stdToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _stdToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _stdToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _stdToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _stdToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _stdToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _stdToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _tbResultCount = new TextBlock
        {
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        };
        Typography.SetNumeralAlignment(_tbResultCount, FontNumeralAlignment.Tabular);

        _tbSortBtn = new Button { Height = 30, Padding = new Thickness(10, 0, 10, 0), CornerRadius = new CornerRadius(6), FontSize = 12.5, VerticalContentAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(_tbSortBtn, UiText.Get("调整当前视频候选壁纸的排序方式。"));
        var sortMenu = UiFlyouts.CreateMenu();
        sortMenu.Opening += (_, _) =>
        {
            sortMenu.Items.Clear();
            int cur = (int)CurrentPolicy.Sort;
            foreach (var (idx, label) in SortLabels().Index())
            {
                var mi = new MenuFlyoutItem { Text = label };
                if (idx == cur) mi.Icon = new SymbolIcon(Symbol.Accept);
                mi.Click += (_, _) =>
                    CommitPreferences(Preferences.WithUpdatedPolicy(CurrentBucket, CurrentPolicy with { Sort = (CandidateSortMode)idx }));
                sortMenu.Items.Add(mi);
            }
        };
        _tbSortBtn.Flyout = sortMenu;

        _tbFilterBtn = new Button { Height = 30, Padding = new Thickness(10, 0, 10, 0), CornerRadius = new CornerRadius(6), FontSize = 12.5, VerticalContentAlignment = VerticalAlignment.Center, Content = UiText.Get("筛选") };
        ToolTipService.SetToolTip(_tbFilterBtn, UiText.Get("按相似度、分辨率、体积、订阅数和类型筛选候选。"));
        _tbFilterBtn.Click += (_, _) => OpenFilter();

        _tbFindMoreBtn = new Button { Height = 30, Padding = new Thickness(10, 0, 10, 0), CornerRadius = new CornerRadius(6), FontSize = 12.5, VerticalContentAlignment = VerticalAlignment.Center, Content = UiText.Get("查找更多") };
        ToolTipService.SetToolTip(_tbFindMoreBtn, UiText.Get("仅针对当前视频重新搜索并合并更多工坊候选。"));
        _tbFindMoreBtn.Click += (_, _) => _ = RunFindMoreForCurrentItemAsync();

        _tbRescoreItemBtn = new Button
        {
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12.5,
            VerticalContentAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Content = UiText.Get("重比封面")
        };
        ToolTipService.SetToolTip(_tbRescoreItemBtn, UiText.Get("仅重新下载并比对当前视频的候选封面。"));
        _tbRescoreItemBtn.Click += (_, _) => _ = RunRescoreSingleItemAsync();

        _tbRetryFailedBtn = new Button
        {
            Height = 30,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12.5,
            VerticalContentAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Content = UiText.Get("重试失败图片")
        };
        ToolTipService.SetToolTip(_tbRetryFailedBtn, UiText.Get("重新加载本页加载失败的封面预览。"));
        _tbRetryFailedBtn.Click += (_, _) => RetryAllFailedImagesOnPage();

        (_tbLargeBtn, _tbLargeLine) = CreateDensityToggle(UiText.Get("大图"), () => SetCompactMode(false));
        (_tbCompactBtn, _tbCompactLine) = CreateDensityToggle(UiText.Get("紧凑"), () => SetCompactMode(true));
        var densityGroup = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        densityGroup.Children.Add(_tbLargeBtn);
        densityGroup.Children.Add(_tbCompactBtn);

        _tbCompareBtn = new Button
        {
            Height = 30,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12.5,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = UiText.Get("对比封面 [Space]")
        };
        _tbCompareBtn.Click += (_, _) =>
        {
            if (CurrentItem is { } cur) OpenInspectorForCurrent(cur);
        };
        ToolTipService.SetToolTip(_tbCompareBtn, UiText.Get("按空格放大对比"));

        Grid.SetColumn(_tbResultCount, 0);
        Grid.SetColumn(_tbSortBtn, 1);
        Grid.SetColumn(_tbFilterBtn, 2);
        Grid.SetColumn(_tbFindMoreBtn, 3);
        Grid.SetColumn(_tbRescoreItemBtn, 4);
        Grid.SetColumn(_tbRetryFailedBtn, 5);
        Grid.SetColumn(densityGroup, 7);
        Grid.SetColumn(_tbCompareBtn, 8);
        _stdToolbar.Children.Add(_tbResultCount);
        _stdToolbar.Children.Add(_tbSortBtn);
        _stdToolbar.Children.Add(_tbFilterBtn);
        _stdToolbar.Children.Add(_tbFindMoreBtn);
        _stdToolbar.Children.Add(_tbRescoreItemBtn);
        _stdToolbar.Children.Add(_tbRetryFailedBtn);
        _stdToolbar.Children.Add(densityGroup);
        _stdToolbar.Children.Add(_tbCompareBtn);

        // Compilation toolbar (44 DIP)
        _compToolbar = new Grid { ColumnSpacing = 8, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        _compToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _compToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _compToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _compToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _compSummaryText = new TextBlock { FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = _textPrimaryBrush, VerticalAlignment = VerticalAlignment.Center };
        _compSelectAllBtn = new Button { Height = 30, Padding = new Thickness(12, 0, 12, 0), CornerRadius = new CornerRadius(6), FontSize = 12.5, VerticalContentAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(_compSelectAllBtn, UiText.Get("为当前合集中尚未选定的条目自动选择推荐版本。"));
        _compSelectAllBtn.Click += (_, _) => { if (CurrentItem is { } c) _ = SelectAllCompilationEntriesAsync(c); };
        _compDeselectAllBtn = new Button { Height = 30, Padding = new Thickness(12, 0, 12, 0), CornerRadius = new CornerRadius(6), FontSize = 12.5, VerticalContentAlignment = VerticalAlignment.Center, Content = UiText.Get("全不选") };
        ToolTipService.SetToolTip(_compDeselectAllBtn, UiText.Get("清空当前合集内所有已选版本。"));
        _compDeselectAllBtn.Click += (_, _) => { if (CurrentItem is { } c) DeselectAllCompilationEntries(c); };
        _compLookupAltsBtn = new Button { Height = 30, Padding = new Thickness(12, 0, 12, 0), CornerRadius = new CornerRadius(6), FontSize = 12.5, VerticalContentAlignment = VerticalAlignment.Center, Content = UiText.Get("找其他版本") };
        ToolTipService.SetToolTip(_compLookupAltsBtn, UiText.Get("为当前合集各条目批量查找更多工坊备选版本。"));
        _compLookupAltsBtn.Click += (_, _) => { if (CurrentItem is { } c) _ = LookupAllCompilationAlternativesAsync(c); };
        Grid.SetColumn(_compSelectAllBtn, 1);
        Grid.SetColumn(_compDeselectAllBtn, 2);
        Grid.SetColumn(_compLookupAltsBtn, 3);
        _compToolbar.Children.Add(_compSummaryText);
        _compToolbar.Children.Add(_compSelectAllBtn);
        _compToolbar.Children.Add(_compDeselectAllBtn);
        _compToolbar.Children.Add(_compLookupAltsBtn);

        WorkspaceToolbarHost.Children.Add(_stdToolbar);
        WorkspaceToolbarHost.Children.Add(_compToolbar);
        UpdateDensityToggleVisuals();
    }

    private (Button Button, Border Line) CreateDensityToggle(string label, Action onClick)
    {
        var line = new Border { Height = 2, VerticalAlignment = VerticalAlignment.Bottom, CornerRadius = new CornerRadius(1), Visibility = Visibility.Collapsed };
        var text = new TextBlock { Text = label, FontSize = 12.5, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 3) };
        var g = new Grid();
        g.Children.Add(text);
        g.Children.Add(line);
        var btn = new Button
        {
            Content = g,
            Height = 30,
            MinWidth = 44,
            Padding = new Thickness(8, 0, 8, 0),
            Background = _transparentBrush,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        btn.Click += (_, _) => onClick();
        return (btn, line);
    }

    private void RefreshToolbarVisuals()
    {
        if (_tbResultCount is null) return;
        _tbResultCount.Foreground = _textPrimaryBrush;
        _compSummaryText.Foreground = _textPrimaryBrush;
        UpdateDensityToggleVisuals();
    }

    private void UpdateDensityToggleVisuals()
    {
        if (_tbLargeLine is null || _tbCompactLine is null) return;
        _tbLargeLine.Background = _tabAccentLineBrush;
        _tbCompactLine.Background = _tabAccentLineBrush;
        _tbLargeLine.Visibility = !_currentGridIsCompact ? Visibility.Visible : Visibility.Collapsed;
        _tbCompactLine.Visibility = _currentGridIsCompact ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateWorkspaceToolbarForItem(BilibiliHarvestItem item, WorkbenchWorkspaceSnapshot snap)
    {
        bool isComp = snap.Bucket == BilibiliHarvestBucket.SuspectedCompilation || snap.CompilationEntries.Length > 0;
        _stdToolbar.Visibility = isComp ? Visibility.Collapsed : Visibility.Visible;
        _compToolbar.Visibility = isComp ? Visibility.Visible : Visibility.Collapsed;

        bool interactive = !_isScanning && !_isExecuting;
        if (isComp)
        {
            int total = snap.CompilationEntries.Length;
            int picked = snap.CompilationEntries.Count(e => e.SelectedWorkshopId is > 0);
            _compSummaryText.Text = UiText.Format($"共{total}张，已选{picked}张");
            _compSelectAllBtn.Content = total == 0 ? UiText.Get("全选") : UiText.Format($"全选{total}张");
            _compSelectAllBtn.IsEnabled = interactive && total > 0;
            _compDeselectAllBtn.IsEnabled = interactive && picked > 0;
            _compLookupAltsBtn.IsEnabled = interactive && total > 0;
            return;
        }

        _tbResultCount.Text = UiText.Format($"工坊结果 {snap.Candidates.Length}");
        var policy = CurrentPolicy;
        _tbSortBtn.Content = SortLabels()[(int)policy.Sort] + " ▾";
        int filterCount = CountActiveFilters(policy, CurrentBucket);
        _tbFilterBtn.Content = filterCount > 0 ? UiText.Format($"筛选 {filterCount}") : UiText.Get("筛选");
        _tbSortBtn.IsEnabled = interactive;
        _tbFilterBtn.IsEnabled = interactive;
        _tbFindMoreBtn.IsEnabled = interactive && snap.Bucket != BilibiliHarvestBucket.IgnoredNonWallpaper;
        bool hasUncompared = snap.Bucket is not (BilibiliHarvestBucket.IgnoredNonWallpaper or BilibiliHarvestBucket.SuspectedCompilation)
            && snap.Candidates.Any(c => !c.VisualScore.HasValue);
        _tbRescoreItemBtn.Visibility = hasUncompared ? Visibility.Visible : Visibility.Collapsed;
        _tbRescoreItemBtn.IsEnabled = interactive && !_isRescoring && hasUncompared;
        _tbCompareBtn.IsEnabled = snap.Candidates.Length > 0 && snap.Bucket != BilibiliHarvestBucket.IgnoredNonWallpaper;
    }

    private async Task RunRescoreSingleItemAsync()
    {
        if (_isClosed || _isScanning || _isExecuting || _isRescoring || CurrentItem is not { } item)
            return;

        _isRescoring = true;
        _rescoreCts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        var ct = _rescoreCts.Token;
        _tbRescoreItemBtn.IsEnabled = false;
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        try
        {
            bool ok = await _coordinator.RescoreSingleItemAsync(item, ct);
            if (_isClosed) return;
            _isRescoring = false;
            ScheduleBackgroundCheckpointFlush(isComplete: _scanCompletedCleanly);
            RefreshAllViews(preserveSelection: true);
            if (ok)
            {
                UiSoundService.Shared.Play(UiSoundCue.Confirm);
                _options.ShowToast(UiText.Get("重算完成"), item.Video.Title);
            }
            else
            {
                _options.ShowToast(UiText.Get("封面重算失败"), UiText.Get("未能重新比对封面，请检查网络后重试"));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_isClosed) _options.ShowToast(UiText.Get("封面重算失败"), ex.Message);
        }
        finally
        {
            _isRescoring = false;
            _rescoreCts?.Dispose();
            _rescoreCts = null;
            if (!_isClosed && CurrentItem is { } cur)
                _tbRescoreItemBtn.IsEnabled = !_isScanning && !_isExecuting && !_isRescoring
                    && cur.Candidates.Any(c => !c.VisualScore.HasValue);
        }
    }

    private static int CountActiveFilters(BilibiliCandidatePolicy policy, BilibiliHarvestBucket bucket)
    {
        int n = 0;
        if (policy.MinVisualPercent != BilibiliCandidatePolicy.GetDefaultMinVisualPercent(bucket)) n++;
        if (policy.HasActiveTypeRestriction) n++;
        if (policy.MinResolutionHeight is > 0) n++;
        if (policy.HasAnySizeRule) n++;
        if (policy.MinSubscribers is > 0) n++;
        return n;
    }

    private void ApplyRowPolicy(BilibiliHarvestItem item)
    {
        if (IsRanked(item)) _coordinator.ApplyActivePolicy(item);
    }

    private void CommitPreferences(BilibiliCandidatePreferences next)
    {
        if (_isClosed || _isScanning || _isExecuting) return;
        _coordinator.SetCandidatePreferences(next);
        try { _preferenceStore.Save(next); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _options.ShowToast(UiText.Get("候选偏好未保存"), ex.Message);
        }
        foreach (var bucket in RankedBuckets)
        {
            foreach (var item in _coordinator.Items)
                if (item.Bucket == bucket) ApplyRowPolicy(item);
        }
        RefreshAllViews(preserveSelection: true);
        PersistCheckpointNowIfIdle();
    }

    private void OpenFilter()
    {
        if (_isClosed || _isScanning || _isExecuting) return;
        var bucket = CurrentBucket;
        var draft = CurrentPolicy;
        var rows = _coordinator.Items.Where(item => item.Bucket == bucket).ToArray();
        var panel = new StackPanel { Spacing = 8, Padding = new Thickness(0, 0, 8, 0) };
        var flyout = UiFlyouts.Decorate(new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft });
        var layout = new Grid { Width = 360, MaxHeight = Math.Clamp(Root.ActualHeight - 180, 280, 720), RowSpacing = 8 };
        layout.RowDefinitions.Add(new RowDefinition());
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.Children.Add(new ScrollViewer { Content = panel, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        flyout.Content = layout;

        var presetBar = CreateCandidatePresetBar();
        panel.Children.Add(presetBar);
        flyout.Closed += (_, _) =>
        {
            presetBar.PresetSelected -= OnBilibiliPresetSelected;
            presetBar.SaveRequested -= OnBilibiliPresetSave;
            presetBar.SaveAsRequested -= OnBilibiliPresetSaveAs;
            presetBar.RenameRequested -= OnBilibiliPresetRename;
            presetBar.OverwriteRequested -= OnBilibiliPresetOverwrite;
            presetBar.DeleteRequested -= OnBilibiliPresetDelete;
            if (ReferenceEquals(_candidatePresetBar, presetBar))
                _candidatePresetBar = null;
        };

        var linked = new CheckBox { Content = UiText.Get("可订阅与需要确认共用规则"), IsChecked = Preferences.LinkTabs };
        panel.Children.Add(linked);

        var visRow = new Grid();
        visRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        visRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        visRow.Children.Add(new TextBlock { Text = UiText.Get("最低封面相似度"), FontSize = 13, Foreground = _textSecondaryBrush });
        var pctText = new TextBlock { FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = _textPrimaryBrush };
        Grid.SetColumn(pctText, 1);
        visRow.Children.Add(pctText);
        panel.Children.Add(visRow);

        var threshold = new Slider { Minimum = 0, Maximum = 95, StepFrequency = 1, Value = draft.MinVisualPercent };
        panel.Children.Add(threshold);

        var subsRow = new Grid { ColumnSpacing = 8 };
        subsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        subsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        subsRow.Children.Add(new TextBlock { Text = UiText.Get("最低订阅数"), FontSize = 13, Foreground = _textSecondaryBrush, VerticalAlignment = VerticalAlignment.Center });
        ulong[] choices = [0, 100, 500, 1000, 5000];
        var minimum = new ComboBox { Width = 120, ItemsSource = new[] { UiText.Get("不限"), "100", "500", "1,000", "5,000" } };
        int idx = Array.IndexOf(choices, draft.MinSubscribers ?? 0);
        minimum.SelectedIndex = idx >= 0 ? idx : 0;
        Grid.SetColumn(minimum, 1);
        subsRow.Children.Add(minimum);
        panel.Children.Add(subsRow);

        var types = BilibiliCandidatePolicy.AllWallpaperTypes;
        var typeGrid = new Grid { ColumnSpacing = 12, RowSpacing = 4 };
        typeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        typeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        typeGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        typeGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var boxes = types.Select(t => new CheckBox { Content = t == "application" ? UiText.Get("应用 (App)") : LocalizeWallpaperType(t), MinWidth = 0, IsChecked = draft.IsTypeAllowed(t) }).ToArray();
        for (int i = 0; i < boxes.Length; i++)
        {
            Grid.SetRow(boxes[i], i / 2);
            Grid.SetColumn(boxes[i], i % 2);
            typeGrid.Children.Add(boxes[i]);
        }
        panel.Children.Add(typeGrid);

        var res4k = new CheckBox { Content = UiText.Get("仅限 4K 及以上"), IsChecked = draft.MinResolutionHeight.HasValue };
        panel.Children.Add(res4k);

        var cleanup = new ToggleSwitch { OnContent = UiText.Get("订阅联动移出"), OffContent = UiText.Get("订阅联动移出"), IsOn = Preferences.AutoCleanupOnSelect };
        panel.Children.Add(cleanup);

        var footer = new Grid { ColumnSpacing = 8 };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var preview = new TextBlock { FontSize = 12, Foreground = _textSecondaryBrush, VerticalAlignment = VerticalAlignment.Center };
        var reset = new Button { Content = UiText.Get("清除筛选"), CornerRadius = new CornerRadius(6) };
        var apply = new Button { Content = UiText.Get("应用"), CornerRadius = new CornerRadius(6), Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        Grid.SetColumn(reset, 1); Grid.SetColumn(apply, 2);
        footer.Children.Add(preview); footer.Children.Add(reset); footer.Children.Add(apply);
        Grid.SetRow(footer, 1);
        layout.Children.Add(footer);

        void Read()
        {
            ulong subs = minimum.SelectedIndex is >= 0 and < 5 ? choices[minimum.SelectedIndex] : 0;
            draft = (draft with
            {
                MinVisualPercent = (int)threshold.Value,
                MinSubscribers = subs,
                AllowedTypes = types.Where((_, i) => boxes[i].IsChecked == true).ToArray(),
                MinResolutionHeight = res4k.IsChecked == true ? 2160 : null
            }).Normalize();
            pctText.Text = $"{draft.MinVisualPercent}%";
            int matched = rows.Count(r => _coordinator.EvaluateItem(r, draft).Eligible.Length > 0);
            preview.Text = $"{matched} / {rows.Length}";
        }

        Read();
        threshold.ValueChanged += (_, _) => Read();
        minimum.SelectionChanged += (_, _) => Read();
        res4k.Click += (_, _) => Read();
        foreach (var b in boxes) b.Click += (_, _) => Read();
        reset.Click += (_, _) =>
        {
            // Reset all filter rules INCLUDING hidden size rules, while NEVER modifying user's AutoCleanupOnSelect toggle!
            var def = BilibiliCandidatePolicy.CreateDefault(bucket);
            draft = def with { Sort = draft.Sort };
            threshold.Value = def.MinVisualPercent;
            minimum.SelectedIndex = 0;
            res4k.IsChecked = false;
            for (int i = 0; i < types.Length; i++) boxes[i].IsChecked = true;
            Read();
        };
        apply.Click += (_, _) =>
        {
            Read();
            var next = Preferences with { LinkTabs = linked.IsChecked == true, AutoCleanupOnSelect = cleanup.IsOn };
            flyout.Hide();
            CommitPreferences(next.WithUpdatedPolicy(bucket, draft));
        };
        flyout.ShowAt(_tbFilterBtn);
    }
}
