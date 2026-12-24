using System.IO;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using WallArchivist.Services;
using static WallArchivist.Services.BilibiliCompareViewModel;

namespace WallArchivist.Views;

public sealed partial class BilibiliHarvestWindow
{
    private static readonly BilibiliHarvestBucket[] RankedBuckets =
        [BilibiliHarvestBucket.HighConfidence, BilibiliHarvestBucket.NeedsReview];
    private readonly BilibiliCandidatePreferencesStore _preferenceStore = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _qualifying = new(StringComparer.Ordinal);
    private Grid _candidateBar = null!;
    private Button _sort = null!, _filter = null!, _undo = null!;
    private TextBlock _qualifyingCount = null!;
    private BucketSelectionUndoSnapshot? _undoSnapshot;
    private BucketSelectionItemSnapshot? _lastSingleUndo;
    private BilibiliHarvestBucket CurrentBucket => MapTabToBucket(_activeTab)!.Value;
    private BilibiliCandidatePreferences Preferences => _coordinator.ActivePreferences;
    private BilibiliCandidatePolicy CurrentPolicy => Preferences.GetPolicyForBucket(CurrentBucket);

    private static bool IsRanked(BilibiliHarvestItem item) =>
        item.Bucket is BilibiliHarvestBucket.HighConfidence or BilibiliHarvestBucket.NeedsReview;

    private void ApplyRowPolicy(BilibiliHarvestItem item)
    {
        if (IsRanked(item)) _qualifying[item.Key] = _coordinator.ApplyActivePolicy(item);
    }

    private void ResetCandidateState()
    {
        _qualifying.Clear();
        _undoSnapshot = null;
        _lastSingleUndo = null;
    }

    private void PushSingleUndo(BucketSelectionItemSnapshot snapshot)
    {
        _undoSnapshot = null;
        _lastSingleUndo = snapshot;
        UpdateCandidateBar();
    }

    private bool ExecuteUndo()
    {
        if (_isClosed || _isScanning || _isExecuting) return false;
        if (_lastSingleUndo is { } single)
        {
            _lastSingleUndo = null;
            if (!_coordinator.RestoreSingleItemSnapshot(single)) return false;
            var item = _coordinator.FindItemByKey(single.ItemKey);
            if (item is not null)
            {
                foreach (var ctrl in _realizedControllers)
                {
                    if (!ReferenceEquals(ctrl.BoundItem, item)) continue;
                    BindComparison(ctrl, item, CandidateBindMode.CacheOnly);
                    UpdateSelection(ctrl, item);
                }
            }
            UpdateFooterSummary();
            UpdateCandidateBar();
            TriggerImmediateViewportFetch();
            PersistCheckpointNowIfIdle();
            return true;
        }
        if (_undoSnapshot is { } batch)
        {
            _undoSnapshot = null;
            _coordinator.RestoreBucketSelectionSnapshot(batch);
            FinishBatch(null);
            return true;
        }
        return false;
    }

    private static string[] SortLabels() =>
        [UiText.Get("综合推荐"), UiText.Get("订阅最高"), UiText.Get("好评优先"),
         UiText.Get("体积最小"), UiText.Get("体积最大"), UiText.Get("封面最像")];

    private void InitializeCandidateBar(Grid host)
    {
        EnsureCandidatePreferencesLoaded();
        // Single 38 DIP comparison toolbar (Row 2): merged PresetBar + Sort + Filter N + qualifying count + Undo.
        // "批量选择 ▾" lives strictly in the bottom footer next to "确认执行" (Opus #437 #4).
        _candidateBar = Columns(8, -1, -1, -1, 0, -1);
        _candidateBar.Height = 38;
        _candidateBar.Visibility = Visibility.Collapsed;
        host.Children.Add(_candidateBar);

        var presetBar = CreateCandidatePresetBar();
        presetBar.VerticalAlignment = VerticalAlignment.Center;
        Place(_candidateBar, presetBar, 0);

        Button Add(int column, string label)
        {
            var button = ActionButton(label);
            button.Height = 28;
            button.VerticalAlignment = VerticalAlignment.Center;
            Place(_candidateBar, button, column);
            return button;
        }

        _sort = Add(1, UiText.Get("综合推荐") + " ▾");
        var sortMenu = UiFlyouts.CreateMenu();
        sortMenu.Opening += (_, _) =>
        {
            sortMenu.Items.Clear();
            int current = (int)CurrentPolicy.Sort;
            foreach (var (index, name) in SortLabels().Index())
            {
                var option = new MenuFlyoutItem { Text = name };
                if (index == current) option.Icon = new SymbolIcon(Symbol.Accept);
                option.Click += (_, _) =>
                    CommitPreferences(Preferences.WithUpdatedPolicy(CurrentBucket, CurrentPolicy with { Sort = (CandidateSortMode)index }));
                sortMenu.Items.Add(option);
            }
        };
        _sort.Flyout = sortMenu;
        ToolTipService.SetToolTip(_sort, UiText.Get("排序"));

        _filter = Add(2, UiText.Get("筛选"));
        _filter.Click += (_, _) => OpenFilter();

        _qualifyingCount = Caption("", 12.5);
        _qualifyingCount.Margin = new Thickness(6, 0, 0, 0);
        _qualifyingCount.VerticalAlignment = VerticalAlignment.Center;
        Place(_candidateBar, _qualifyingCount, 3);

        _undo = Add(4, UiText.Get("撤销"));
        _undo.Visibility = Visibility.Collapsed;
        _undo.Click += (_, _) => ExecuteUndo();
    }

    private static (int Count, string Summary) DescribeActiveFilters(BilibiliCandidatePolicy policy, BilibiliHarvestBucket bucket)
    {
        var parts = new List<string>(5);
        int defaultMin = BilibiliCandidatePolicy.GetDefaultMinVisualPercent(bucket);
        if (policy.MinVisualPercent != defaultMin)
            parts.Add(UiText.Format($"封面 ≥ {policy.MinVisualPercent}%"));
        if (policy.HasActiveTypeRestriction)
            parts.Add(UiText.Get("限制类型"));
        if (policy.MinResolutionHeight is { } h and > 0)
            parts.Add(UiText.Format($"分辨率 ≥ {BilibiliCandidateRanker.FormatHeightLabel(h)}"));
        if (policy.HasAnySizeRule)
            parts.Add(UiText.Get("限制体积"));
        if (policy.MinSubscribers is { } subs and > 0)
        {
            string subsLabel = FormatCompactCount(subs, hasCount: true);
            parts.Add(UiText.Format($"订阅 ≥ {subsLabel}"));
        }
        if (policy.TypePreference != CandidateTypePreference.Balanced)
            parts.Add(policy.TypePreference switch
            {
                CandidateTypePreference.Scene => UiText.Get("优先场景"),
                CandidateTypePreference.Video => UiText.Get("优先视频"),
                CandidateTypePreference.Web => UiText.Get("优先网页"),
                _ => ""
            });
        return (parts.Count, string.Join(" · ", parts.Where(p => p.Length > 0)));
    }

    private void UpdateCandidateBar()
    {
        if (_candidateBar is null || _isClosed) return;
        bool visible = TabBarBorder.Visibility == Visibility.Visible
            && _activeTab is BilibiliTabKey.HighConfidence or BilibiliTabKey.NeedsReview;
        _candidateBar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) return;

        RefreshBilibiliPresetBar();
        var policy = CurrentPolicy;
        _sort.Content = SortLabels()[(int)policy.Sort] + " ▾";

        var (filterCount, filterSummary) = DescribeActiveFilters(policy, CurrentBucket);
        _filter.Content = filterCount > 0 ? UiText.Format($"筛选 {filterCount}") : UiText.Get("筛选");
        _filter.Style = (Style)Application.Current.Resources[filterCount > 0 ? "AccentButtonStyle" : "DefaultButtonStyle"];
        ToolTipService.SetToolTip(_filter, filterCount > 0 ? filterSummary : UiText.Get("设置封面、类型、分辨率与体积筛选条件"));

        bool hasUndo = _lastSingleUndo is not null || _undoSnapshot?.Bucket == CurrentBucket;
        _undo.Visibility = hasUndo ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(_undo, UiText.Get("撤销上一步操作 (Ctrl+Z)"));

        int passed = 0, total = 0;
        var bucket = CurrentBucket;
        foreach (var item in _coordinator.Items)
        {
            if (item.Bucket != bucket) continue;
            total++;
            if (!_qualifying.TryGetValue(item.Key, out bool ok))
                _qualifying[item.Key] = ok = _coordinator.EvaluateItem(item).Eligible.Length > 0;
            if (ok) passed++;
        }
        _qualifyingCount.Text = UiText.Format($"{passed}/{total} 条有达标候选");

        bool enabled = !_isScanning && !_isExecuting;
        _sort.IsEnabled = enabled;
        _filter.IsEnabled = enabled;
        _undo.IsEnabled = enabled;
    }

    private void FinishBatch(BucketSelectionUndoSnapshot? snapshot)
    {
        _lastSingleUndo = null;
        _undoSnapshot = snapshot;
        var bucket = CurrentBucket;
        foreach (var item in _coordinator.Items)
            if (item.Bucket == bucket) _activeCandidateIndex.TryRemove(item.Key, out _);
        RefreshRankedCards();
    }

    private void CommitPreferences(BilibiliCandidatePreferences next)
    {
        if (_isClosed || _isScanning || _isExecuting) return;
        var previous = Preferences;
        _coordinator.SetCandidatePreferences(next);
        try { _preferenceStore.Save(next); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _options.ShowToast(UiText.Get("候选偏好未保存"), ex.Message);
        }
        ResetCandidateState();
        foreach (var bucket in RankedBuckets)
        {
            var policy = next.GetPolicyForBucket(bucket);
            if (previous.AutoCleanupOnSelect == next.AutoCleanupOnSelect &&
                previous.GetPolicyForBucket(bucket).EqualsValue(policy)) continue;
            foreach (var item in _coordinator.Items)
            {
                if (item.Bucket != bucket) continue;
                ApplyRowPolicy(item);
                _activeCandidateIndex.TryRemove(item.Key, out _);
            }
        }
        RefreshRankedCards();
    }

    private void RefreshRankedCards()
    {
        foreach (var ctrl in _realizedControllers)
        {
            if (ctrl.BoundItem is not { } item || !IsRanked(item)) continue;
            BindComparison(ctrl, item, CandidateBindMode.CacheOnly);
            UpdateSelection(ctrl, item);
        }
        UpdateFooterSummary();
        // Astra 1.2: Immediately schedule viewport cover hydration after filter/sort changes without requiring scroll!
        TriggerImmediateViewportFetch();
        PersistCheckpointNowIfIdle();
    }

    private void OpenFilter()
    {
        if (_isClosed || _isScanning || _isExecuting
            || _activeTab is not (BilibiliTabKey.HighConfidence or BilibiliTabKey.NeedsReview))
            return;
        var bucket = CurrentBucket;
        var draft = CurrentPolicy;
        var rows = _coordinator.Items.Where(item => item.Bucket == bucket).ToArray();
        var panel = new StackPanel { Spacing = 6, Padding = new Thickness(0, 0, 12, 0) };
        var flyout = UiFlyouts.Decorate(new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft });
        var layout = new Grid { Width = 356, MaxHeight = Math.Clamp(Root.ActualHeight - 180, 280, 740), RowSpacing = 8 };
        layout.RowDefinitions.Add(new RowDefinition());
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.Children.Add(new ScrollViewer { Content = panel, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        flyout.Content = layout;

        Grid Line(params double[] widths)
        {
            var grid = Columns(6, widths);
            panel.Children.Add(grid);
            return grid;
        }

        var heading = Line(0, -1);
        var title = CreateSpecText(15, FontWeights.SemiBold);
        title.Text = bucket == BilibiliHarvestBucket.NeedsReview ? UiText.Get("待确认") : UiText.Get("已匹配");
        Place(heading, title, 0);
        var presetLabel = Caption("", 12.5);
        Place(heading, presetLabel, 1);
        var linked = new CheckBox { Content = UiText.Get("已匹配与待确认共用规则"), IsChecked = Preferences.LinkTabs };
        panel.Children.Add(linked);

        string[] names = [UiText.Get("均衡默认"), UiText.Get("优先高质量场景"), UiText.Get("高画质 4K 视频"), UiText.Get("轻量省盘"), UiText.Get("自定义")];
        var visual = Line(0, -1);
        Place(visual, Caption(UiText.Get("最低封面相似度"), 13), 0);
        var percent = CreateSpecText(14, FontWeights.SemiBold);
        Place(visual, percent, 1);
        var threshold = new Slider { Minimum = 0, Maximum = 95, StepFrequency = 1, Height = 32 };
        panel.Children.Add(threshold);
        panel.Children.Add(Caption(UiText.Get("明确给出的工坊 ID 不受封面门槛限制。")));

        var subs = Line(0, -1, -1);
        Place(subs, Caption(UiText.Get("最低订阅数"), 13), 0);
        ulong[] choices = [0, 100, 500, 1000, 5000];
        var minimum = new ComboBox { Width = 110, ItemsSource = new[] { UiText.Get("不限"), "100", "500", "1,000", "5,000", UiText.Get("自定义") } };
        Place(subs, minimum, 1);
        var custom = new NumberBox { Minimum = 0, Maximum = uint.MaxValue, Width = 94 };
        AutomationProperties.SetName(custom, UiText.Get("最低订阅数"));
        Place(subs, custom, 2);

        var types = BilibiliCandidatePolicy.AllWallpaperTypes;
        var allowed = Line(-1, -1, -1, -1);
        var boxes = types.Select(t => new CheckBox { Content = t == "application" ? UiText.Get("应用 (App)") : LocalizeWallpaperType(t), MinWidth = 0, FontSize = 13, Padding = new Thickness(5, 0, 0, 0) }).ToArray();
        var sizes = Columns(6, 0, 0, 0);
        sizes.RowSpacing = 4;
        for (int i = 0; i < 5; i++) sizes.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var expand = new Expander { Header = UiText.Get("分类型体积限制"), Content = sizes, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(8) };
        panel.Children.Add(expand);
        string[] headers = [UiText.Get("最小 MB"), UiText.Get("最大 MB")];
        var ranges = new NumberBox[4, 2];
        for (int column = 0; column < 2; column++) Place(sizes, Caption(headers[column]), column + 1);
        for (int i = 0; i < types.Length; i++)
        {
            Place(allowed, boxes[i], i);
            string type = LocalizeWallpaperType(types[i]);
            Place(sizes, Caption(type), 0, i + 1);
            for (int j = 0; j < 2; j++)
            {
                var field = new NumberBox { Minimum = 0, Maximum = 1_000_000, PlaceholderText = UiText.Get("不限"), MinWidth = 0 };
                AutomationProperties.SetName(field, type + " " + headers[j]);
                ranges[i, j] = field;
                Place(sizes, field, j + 1, i + 1);
            }
        }
        var resolution = new CheckBox { Content = UiText.Get("仅限 4K 及以上") };
        panel.Children.Add(resolution);
        // DisplayLimit removed per Astra 3.7: full candidate pool is always browseable!
        var cleanup = new ToggleSwitch { OnContent = UiText.Get("订阅联动移出"), OffContent = UiText.Get("订阅联动移出"), IsOn = Preferences.AutoCleanupOnSelect };
        panel.Children.Add(cleanup);
        panel.Children.Add(Caption(UiText.Get("选定订阅自动勾移出，手动改过移出则不干预。")));

        var footer = Columns(6, 0, -1, -1);
        Place(layout, footer, 0, 1);
        var preview = CreateSpecText(12.5, FontWeights.SemiBold);
        var reset = ActionButton(UiText.Get("恢复默认"));
        var apply = ActionButton(UiText.Get("应用"));
        apply.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        Place(footer, preview, 0);
        Place(footer, reset, 1);
        Place(footer, apply, 2);

        const double mb = 1024 * 1024;
        bool loading = false;
        var timer = DispatcherQueue.CreateTimer();
        timer.IsRepeating = false;
        timer.Interval = TimeSpan.FromMilliseconds(120);
        timer.Tick += (_, _) =>
        {
            if (_isClosed) { timer.Stop(); return; }
            int count = rows.Count(item => _coordinator.EvaluateItem(item, draft).Eligible.Length > 0);
            preview.Text = UiText.Format($"{count}/{rows.Length} 条有达标候选");
        };
        flyout.Closed += (_, _) => timer.Stop();

        void Read()
        {
            if (loading) return;
            long? Bytes(double value) => value > 0 ? (long)Math.Round(value * mb) : null;
            var rules = new Dictionary<string, CandidateSizeRule>();
            for (int i = 0; i < types.Length; i++)
                rules[types[i]] = new(Bytes(ranges[i, 0].Value), Bytes(ranges[i, 1].Value));
            custom.Visibility = minimum.SelectedIndex == choices.Length ? Visibility.Visible : Visibility.Collapsed;
            ulong subscribers = minimum.SelectedIndex is >= 0 and < 5 ? choices[minimum.SelectedIndex]
                : custom.Value > 0 ? (ulong)custom.Value : 0;
            draft = (draft with
            {
                MinVisualPercent = (int)threshold.Value,
                MinSubscribers = subscribers,
                AllowedTypes = types.Where((_, i) => boxes[i].IsChecked == true).ToArray(),
                SizeRules = rules,
                MinResolutionHeight = resolution.IsChecked == true ? 2160 : null
            }).Normalize();
            percent.Text = $"{draft.MinVisualPercent}%";
            presetLabel.Text = names[(int)draft.DetectPreset(bucket)];
            timer.Stop();
            timer.Start();
        }

        void Load(BilibiliCandidatePolicy value)
        {
            loading = true;
            draft = value;
            threshold.Value = value.MinVisualPercent;
            int index = Array.IndexOf(choices, value.MinSubscribers ?? 0);
            minimum.SelectedIndex = index < 0 ? choices.Length : index;
            custom.Value = value.MinSubscribers ?? 0;
            resolution.IsChecked = value.MinResolutionHeight.HasValue;
            for (int i = 0; i < types.Length; i++)
            {
                boxes[i].IsChecked = value.IsTypeAllowed(types[i]);
                value.TryGetSizeRule(types[i], out var rule);
                ranges[i, 0].Value = rule.MinBytes / mb ?? double.NaN;
                ranges[i, 1].Value = rule.MaxBytes / mb ?? double.NaN;
            }
            loading = false;
            Read();
        }

        Load(draft);
        threshold.ValueChanged += (_, _) => Read();
        minimum.SelectionChanged += (_, _) => Read();
        custom.ValueChanged += (_, _) => Read();
        resolution.Click += (_, _) => Read();
        foreach (var box in boxes) box.Click += (_, _) => Read();
        foreach (var field in ranges) field.ValueChanged += (_, _) => Read();
        reset.Click += (_, _) =>
        {
            linked.IsChecked = false;
            cleanup.IsOn = true;
            Load(BilibiliCandidatePolicy.CreateDefault(bucket));
        };
        apply.Click += (_, _) =>
        {
            Read();
            var next = Preferences with
            {
                LinkTabs = linked.IsChecked == true,
                AutoCleanupOnSelect = cleanup.IsOn
            };
            flyout.Hide();
            CommitPreferences(next.WithUpdatedPolicy(bucket, draft));
        };
        flyout.ShowAt(_filter);
    }
}
