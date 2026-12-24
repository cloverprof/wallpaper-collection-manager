using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using WallArchivist.Services;
using Windows.System;

namespace WallArchivist.Views;

public sealed partial class WorkshopBrowserWindow
{
    private sealed record FilterSizeChoice(long? MinBytes, long? MaxBytes, string Label)
    {
        public override string ToString() => Label;
    }

    private WorkshopFilterPresetsStore? _presetsStore;
    private readonly HashSet<string> _selectedTypes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _includedTags = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _excludedTags = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _selectedResolutionTags = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _selectedAspects = new(StringComparer.OrdinalIgnoreCase);
    private bool _includeDynamicRes;
    private bool _includeMultiMonitor;
    private bool _includePortrait;
    private uint _selectedTrendDays;
    private int _selectedDateWindowDays;
    private long? _minSizeBytes;
    private long? _maxSizeBytes;
    private List<WorkshopBrowserPresetEntry> _savedPresets = [];

    private CheckBox? _railRatingEveryone;
    private CheckBox? _railRatingQuestionable;
    private CheckBox? _railRatingMature;
    private CheckBox? _railRatingUnknown;
    private readonly Dictionary<string, CheckBox> _typeChecks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Button> _tagButtons = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ToggleButton> _resChipButtons = new(StringComparer.OrdinalIgnoreCase);
    private ComboBox? _sizePresetCombo;
    private TextBox? _customMinMbBox;
    private TextBox? _customMaxMbBox;
    private ComboBox? _trendDaysCombo;
    private ComboBox? _dateWindowCombo;
    private DatePicker? _createdAfterPicker;
    private DatePicker? _createdBeforePicker;
    private StackPanel? _presetsListHost;
    private TextBox? _presetNameBox;
    private string? _primaryMonitorTag;

    private static readonly string[] QuickResolutionFacetTags =
    [
        "3840 x 2160",
        "2560 x 1440",
        "1920 x 1080",
        "Ultrawide Standard 2560 x 1080",
        "Dual Monitor",
        "Portrait",
        "Dynamic resolution"
    ];

    private void InitializeFiltersPanel()
    {
        DetectPrimaryMonitorTag();
        _presetsStore = _options.PresetsStore
            ?? (_options.LoadPresets is null && _options.SavePresets is null ? new WorkshopFilterPresetsStore() : null);

        if (_presetsStore is not null)
        {
            var doc = _presetsStore.Load();
            _savedPresets = doc.Presets
                .Select(p => new WorkshopBrowserPresetEntry(p.Id, p.Name, p.Query.ToSearchQuery(doc.RememberQuestionable)))
                .ToList();
        }
        else
        {
            _savedPresets = _options.LoadPresets?.Invoke()?.ToList() ?? [];
        }

        var host = FilterSectionsHost;
        host.Children.Clear();

        host.Children.Add(BuildRatingSection());
        host.Children.Add(BuildTypeSection());
        host.Children.Add(BuildResolutionSection());
        host.Children.Add(BuildFileSizeSection());
        host.Children.Add(BuildTimeWindowSection());
        host.Children.Add(BuildTriStateTagsSection(UiText.Get("题材标签"), WorkshopFacetCatalog.Genres));
        host.Children.Add(BuildTriStateTagsSection(UiText.Get("特性标签"), WorkshopFacetCatalog.Traits));
        host.Children.Add(BuildPresetsSection());
        RefreshSavedPresetsList();
    }

    private void DetectPrimaryMonitorTag()
    {
        try
        {
            var monitor = new MonitorService().GetPrimaryMonitor();
            int w = monitor.Bounds.Width;
            int h = monitor.Bounds.Height;
            if (w > 0 && h > 0)
            {
                var recommended = WorkshopFacetCatalog.RecommendResolutionTagsForMonitor(w, h, includeDynamic: false);
                _primaryMonitorTag = recommended.Length > 0 ? recommended[0] : $"{w} x {h}";
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _primaryMonitorTag = null;
        }
    }

    private Border BuildFilterSection(string title, UIElement body, string? badge = null)
    {
        var stack = new StackPanel { Spacing = 8 };
        var header = new Grid { ColumnSpacing = 6 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = _textPrimaryBrush
        });
        if (!string.IsNullOrEmpty(badge))
        {
            var badgeBorder = new Border
            {
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(5, 1, 5, 1),
                Background = _infoBlueBgBrush,
                Child = new TextBlock { Text = badge, FontSize = 10, Foreground = _infoBlueBrush }
            };
            Grid.SetColumn(badgeBorder, 1);
            header.Children.Add(badgeBorder);
        }
        stack.Children.Add(header);
        stack.Children.Add(body);
        return new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1), BorderBrush = _borderHairlineBrush,
            Padding = new Thickness(4, 6, 6, 12), Child = stack
        };
    }

    private Border BuildRatingSection()
    {
        var stack = new StackPanel { Spacing = 4 };
        _railRatingEveryone = MakeRatingCheck(UiText.Get("大众级（G）"), WallpaperRatingFilter.Everyone, true);
        _railRatingQuestionable = MakeRatingCheck(UiText.Get("家长指导级（PG-13）"), WallpaperRatingFilter.Questionable, false);
        _railRatingMature = MakeRatingCheck(UiText.Get("限制级（R-18）"), WallpaperRatingFilter.Mature, false);
        _railRatingUnknown = MakeRatingCheck(UiText.Get("未知分级"), WallpaperRatingFilter.Unknown, false);
        stack.Children.Add(_railRatingEveryone);
        stack.Children.Add(_railRatingQuestionable);
        stack.Children.Add(_railRatingMature);
        stack.Children.Add(_railRatingUnknown);
        stack.Children.Add(new TextBlock { Text = UiText.Get("默认继承主库年龄分级，取消勾选立刻移出视图。"), FontSize = 10.5, TextWrapping = TextWrapping.Wrap, Foreground = _textSecondaryBrush });
        return BuildFilterSection(UiText.Get("年龄分级"), stack);
    }

    private CheckBox MakeRatingCheck(string label, WallpaperRatingFilter flag, bool initial)
    {
        var cb = new CheckBox { Content = label, IsChecked = initial, MinWidth = 0, FontSize = 12 };
        cb.Checked += (_, _) => OnRatingCheckChanged(cb, flag, true);
        cb.Unchecked += (_, _) => OnRatingCheckChanged(cb, flag, false);
        return cb;
    }

    private Border BuildTypeSection()
    {
        var grid = new Grid { ColumnSpacing = 6, RowSpacing = 2 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var defs = WorkshopFacetCatalog.Types;
        for (int i = 0; i < defs.Count; i++)
        {
            int row = i / 2;
            while (grid.RowDefinitions.Count <= row)
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var def = defs[i];
            var cb = new CheckBox { Content = def.GetDisplayName(!UiText.IsEnglish), MinWidth = 0, FontSize = 12 };
            cb.Checked += (_, _) => OnTypeCheckChanged(def.Tag, true);
            cb.Unchecked += (_, _) => OnTypeCheckChanged(def.Tag, false);
            _typeChecks[def.Tag] = cb;
            Grid.SetRow(cb, row);
            Grid.SetColumn(cb, i % 2);
            grid.Children.Add(cb);
        }
        return BuildFilterSection(UiText.Get("壁纸类型"), grid);
    }

    private void OnTypeCheckChanged(string tag, bool isChecked)
    {
        if (_suppressUiEvents || _isClosed) return;
        if (isChecked) _selectedTypes.Add(tag);
        else _selectedTypes.Remove(tag);
        _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
    }

    private Border BuildResolutionSection()
    {
        var stack = new StackPanel { Spacing = 6 };
        if (!string.IsNullOrWhiteSpace(_primaryMonitorTag))
        {
            string primaryCompact = WorkshopFacetCatalog.GetCompactDisplayName(_primaryMonitorTag, !UiText.IsEnglish);
            string primaryFull = WorkshopFacetCatalog.GetDisplayName(_primaryMonitorTag, !UiText.IsEnglish);
            var matchBtn = new ToggleButton
            {
                Content = UiText.Format($"适配主屏（{primaryCompact}）"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                FontSize = 11.5,
                Height = 28,
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                BorderBrush = _borderHairlineBrush,
                Background = _panelSubtleBrush
            };
            ToolTipService.SetToolTip(matchBtn, UiText.Format($"适配主屏（{primaryFull}）"));
            matchBtn.Click += (_, _) =>
            {
                if (_suppressUiEvents) return;
                bool on = matchBtn.IsChecked == true;
                if (WorkshopFacetCatalog.TryGetByTag(_primaryMonitorTag, out var pOpt) && pOpt is not null)
                    ApplyResolutionFacetOption(pOpt, on);
                else
                    ToggleResTag(_primaryMonitorTag, on);
                _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
            };
            _resChipButtons[_primaryMonitorTag] = matchBtn;
            stack.Children.Add(matchBtn);
        }

        var wrap = new Grid { ColumnSpacing = 4, RowSpacing = 4 };
        wrap.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        wrap.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var items = QuickResolutionFacetTags
            .Select(tag => WorkshopFacetCatalog.TryGetByTag(tag, out var opt) ? opt : null)
            .OfType<WorkshopFacetOption>()
            .ToArray();
        for (int i = 0; i < items.Length; i++)
        {
            int row = i / 2;
            while (wrap.RowDefinitions.Count <= row)
                wrap.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var opt = items[i];
            var tb = new ToggleButton
            {
                Content = opt.GetCompactDisplayName(!UiText.IsEnglish),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                FontSize = 11,
                Height = 26,
                Padding = new Thickness(4, 0, 4, 0),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                BorderBrush = _borderHairlineBrush,
                Background = _panelSubtleBrush
            };
            ToolTipService.SetToolTip(tb, opt.GetDisplayName(!UiText.IsEnglish));
            tb.Click += (_, _) =>
            {
                if (_suppressUiEvents) return;
                ApplyResolutionFacetOption(opt, tb.IsChecked == true);
                _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
            };
            _resChipButtons[opt.Tag] = tb;
            Grid.SetRow(tb, row);
            Grid.SetColumn(tb, i % 2);
            wrap.Children.Add(tb);
        }
        stack.Children.Add(wrap);
        return BuildFilterSection(UiText.Get("分辨率与宽高比"), stack);
    }

    private void ApplyResolutionFacetOption(WorkshopFacetOption opt, bool on)
    {
        if (opt.IsDynamic) _includeDynamicRes = on;
        else if (opt.IsMultiMonitor) _includeMultiMonitor = on;
        else if (opt.IsPortrait) _includePortrait = on;
        else if (string.Equals(opt.AspectRatio, "21:9", StringComparison.OrdinalIgnoreCase))
            ToggleAspect("21:9", opt.Tag, on);
        else
            ToggleResTag(opt.Tag, on);
    }

    private void ToggleResTag(string tag, bool on)
    {
        if (on) _selectedResolutionTags.Add(tag);
        else _selectedResolutionTags.Remove(tag);
    }

    private void ToggleAspect(string aspect, string tag, bool on)
    {
        if (on)
        {
            _selectedAspects.Add(aspect);
            _selectedResolutionTags.Add(tag);
        }
        else
        {
            _selectedAspects.Remove(aspect);
            _selectedResolutionTags.Remove(tag);
        }
    }

    private Border BuildFileSizeSection()
    {
        var stack = new StackPanel { Spacing = 6 };
        _sizePresetCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FontSize = 12,
            ItemsSource = new FilterSizeChoice[]
            {
                new(null, null, UiText.Get("不限大小")),
                new(null, 50L * 1024 * 1024, "≤ 50 MB"),
                new(null, 100L * 1024 * 1024, "≤ 100 MB"),
                new(null, 200L * 1024 * 1024, "≤ 200 MB"),
                new(null, 500L * 1024 * 1024, "≤ 500 MB"),
                new(null, 1024L * 1024 * 1024, "≤ 1 GB")
            },
            SelectedIndex = 0
        };
        _sizePresetCombo.SelectionChanged += (_, _) =>
        {
            if (_suppressUiEvents) return;
            if (_sizePresetCombo.SelectedItem is FilterSizeChoice choice)
            {
                _minSizeBytes = choice.MinBytes;
                _maxSizeBytes = choice.MaxBytes;
                RebuildVisibleItems();
            }
        };
        stack.Children.Add(_sizePresetCombo);

        var rangeGrid = new Grid { ColumnSpacing = 4 };
        rangeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rangeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rangeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _customMinMbBox = new TextBox { PlaceholderText = UiText.Get("最小 MB"), FontSize = 11.5, Height = 28 };
        _customMaxMbBox = new TextBox { PlaceholderText = UiText.Get("最大 MB"), FontSize = 11.5, Height = 28 };
        _customMinMbBox.KeyDown += CustomSizeBox_KeyDown;
        _customMaxMbBox.KeyDown += CustomSizeBox_KeyDown;

        rangeGrid.Children.Add(_customMinMbBox);
        var sep = new TextBlock { Text = "–", VerticalAlignment = VerticalAlignment.Center, Foreground = _textSecondaryBrush };
        Grid.SetColumn(sep, 1);
        rangeGrid.Children.Add(sep);
        Grid.SetColumn(_customMaxMbBox, 2);
        rangeGrid.Children.Add(_customMaxMbBox);
        stack.Children.Add(rangeGrid);

        return BuildFilterSection(UiText.Get("文件大小"), stack, UiText.Get("本地筛选"));
    }

    private void CustomSizeBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        _minSizeBytes = ParseMbBox(_customMinMbBox?.Text);
        _maxSizeBytes = ParseMbBox(_customMaxMbBox?.Text);
        RebuildVisibleItems();
    }

    private static long? ParseMbBox(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double mb) && mb > 0)
            return (long)Math.Round(mb * 1024 * 1024);
        return null;
    }

    private Border BuildTimeWindowSection()
    {
        var stack = new StackPanel { Spacing = 6 };
        _trendDaysCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FontSize = 12,
            ItemsSource = new (uint Days, string Label)[]
            {
                (0, UiText.Get("默认趋势窗")),
                (1, UiText.Get("近 1 天")),
                (7, UiText.Get("近 7 天")),
                (30, UiText.Get("近 30 天")),
                (90, UiText.Get("近 90 天")),
                (365, UiText.Get("近 365 天"))
            }.Select(x => new KeyValuePair<uint, string>(x.Days, x.Label)).ToArray(),
            DisplayMemberPath = "Value",
            SelectedIndex = 0
        };
        _trendDaysCombo.SelectionChanged += (_, _) =>
        {
            if (_suppressUiEvents) return;
            if (_trendDaysCombo.SelectedItem is KeyValuePair<uint, string> pair)
            {
                _selectedTrendDays = pair.Key;
                _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
            }
        };
        stack.Children.Add(_trendDaysCombo);

        _dateWindowCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FontSize = 12,
            ItemsSource = new KeyValuePair<int, string>[]
            {
                new(0, UiText.Get("发布时间不限")),
                new(7, UiText.Get("近 7 天发布")),
                new(30, UiText.Get("近 30 天发布")),
                new(90, UiText.Get("近 90 天发布")),
                new(365, UiText.Get("近 1 年发布"))
            },
            DisplayMemberPath = "Value",
            SelectedIndex = 0
        };
        _dateWindowCombo.SelectionChanged += (_, _) =>
        {
            if (_suppressUiEvents) return;
            if (_dateWindowCombo.SelectedItem is KeyValuePair<int, string> pair)
            {
                _selectedDateWindowDays = pair.Key;
                _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
            }
        };
        stack.Children.Add(_dateWindowCombo);

        _createdAfterPicker = new DatePicker { Header = UiText.Get("起始日期"), FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Stretch };
        _createdBeforePicker = new DatePicker { Header = UiText.Get("截止日期"), FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Stretch };
        _createdAfterPicker.SelectedDate = null;
        _createdBeforePicker.SelectedDate = null;
        _createdAfterPicker.DateChanged += (_, _) =>
        {
            if (_suppressUiEvents) return;
            _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
        };
        _createdBeforePicker.DateChanged += (_, _) =>
        {
            if (_suppressUiEvents) return;
            _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
        };
        stack.Children.Add(_createdAfterPicker);
        stack.Children.Add(_createdBeforePicker);

        return BuildFilterSection(UiText.Get("时间窗"), stack);
    }

    private Border BuildTriStateTagsSection(string title, IReadOnlyList<WorkshopFacetOption> defs)
    {
        var stack = new StackPanel { Spacing = 5 };
        var hint = new TextBlock
        {
            Text = UiText.Get("单击包含 +，再次点击或右键排除 −"),
            FontSize = 10.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = _textSecondaryBrush
        };
        stack.Children.Add(hint);

        var grid = new Grid { ColumnSpacing = 4, RowSpacing = 4 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < defs.Count; i++)
        {
            int row = i / 2;
            while (grid.RowDefinitions.Count <= row)
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var def = defs[i];
            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                FontSize = 11,
                Height = 25,
                Padding = new Thickness(6, 0, 6, 0),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1)
            };
            PaintTag(btn, def.Tag);
            btn.Click += (_, _) => CycleTagState(def.Tag);
            btn.RightTapped += (_, args) =>
            {
                args.Handled = true;
                ToggleTagExclude(def.Tag);
            };
            _tagButtons[def.Tag] = btn;
            Grid.SetRow(btn, row);
            Grid.SetColumn(btn, i % 2);
            grid.Children.Add(btn);
        }
        stack.Children.Add(grid);
        return BuildFilterSection(title, stack);
    }

    private void CycleTagState(string tag)
    {
        if (_includedTags.Contains(tag))
        {
            _includedTags.Remove(tag);
            _excludedTags.Add(tag);
        }
        else if (_excludedTags.Contains(tag))
        {
            _excludedTags.Remove(tag);
        }
        else
        {
            _includedTags.Add(tag);
        }
        UpdateTagButtonVisual(tag);
        _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
    }

    private void ToggleTagExclude(string tag)
    {
        if (_excludedTags.Contains(tag))
            _excludedTags.Remove(tag);
        else
        {
            _includedTags.Remove(tag);
            _excludedTags.Add(tag);
        }
        UpdateTagButtonVisual(tag);
        _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
    }

    private void UpdateTagButtonVisual(string tag)
    {
        if (_tagButtons.TryGetValue(tag, out var rail)) PaintTag(rail, tag);
        if (_detailTagButtons.TryGetValue(tag, out var detail)) PaintTag(detail, tag);
    }

    private void PaintTag(Button btn, string tag)
    {
        string label = WorkshopFacetCatalog.GetDisplayName(tag, !UiText.IsEnglish);
        string text = _includedTags.Contains(tag) ? "+ " + label : _excludedTags.Contains(tag) ? "− " + label : label;
        if (btn.Content is TextBlock tb) tb.Text = text;
        else
        {
            btn.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            btn.Content = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, TextAlignment = TextAlignment.Center };
        }
        ToolTipService.SetToolTip(btn, text);
        if (_includedTags.Contains(tag))
        {
            btn.Background = _safeGreenBgBrush;
            btn.Foreground = _safeGreenBrush;
            btn.BorderBrush = _safeGreenBrush;
        }
        else if (_excludedTags.Contains(tag))
        {
            btn.Background = _dangerRedBgBrush;
            btn.Foreground = _dangerRedBrush;
            btn.BorderBrush = _dangerRedBrush;
        }
        else
        {
            btn.Background = _panelSubtleBrush;
            btn.Foreground = _textPrimaryBrush;
            btn.BorderBrush = _borderHairlineBrush;
        }
    }

    private Border BuildPresetsSection()
    {
        var stack = new StackPanel { Spacing = 6 };
        var row = new Grid { ColumnSpacing = 4 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _presetNameBox = new TextBox { PlaceholderText = UiText.Get("预设名称…"), FontSize = 11.5, Height = 28 };
        var saveBtn = new Button
        {
            Content = UiText.Get("保存"),
            Height = 28,
            Padding = new Thickness(9, 0, 9, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 11.5
        };
        saveBtn.Click += (_, _) => SaveCurrentPreset();
        row.Children.Add(_presetNameBox);
        Grid.SetColumn(saveBtn, 1);
        row.Children.Add(saveBtn);
        stack.Children.Add(row);

        _presetsListHost = new StackPanel { Spacing = 4 };
        stack.Children.Add(_presetsListHost);

        return BuildFilterSection(UiText.Get("已保存预设"), stack);
    }

    private void SaveCurrentPreset()
    {
        string name = _presetNameBox?.Text?.Trim() ?? "";
        if (name.Length == 0) return;

        // Hard safety invariant: never persist R-18 (Mature) or any UserApiKey into saved presets.
        var safeQuery = WorkshopFilterPresetsStore.SanitizeQueryForPersistence(BuildCurrentQuery(page: 1), allowRememberQuestionable: false);
        if (_presetsStore is not null)
        {
            var created = _presetsStore.UpsertPreset(name, safeQuery);
            SyncPresetsFromStore();
            if (_presetNameBox is not null) _presetNameBox.Text = "";
            RefreshSavedPresetsList();
            _options.ShowToast?.Invoke(UiText.Get("已保存筛选预设"), created.Name);
            return;
        }

        _savedPresets.Insert(0, new WorkshopBrowserPresetEntry(Guid.NewGuid().ToString("N")[..8], name, safeQuery));
        if (_savedPresets.Count > 12) _savedPresets.RemoveRange(12, _savedPresets.Count - 12);
        _options.SavePresets?.Invoke(_savedPresets);
        if (_presetNameBox is not null) _presetNameBox.Text = "";
        RefreshSavedPresetsList();
    }

    private void SyncPresetsFromStore()
    {
        if (_presetsStore is null) return;
        var doc = _presetsStore.GetSnapshot();
        _savedPresets = doc.Presets
            .Select(p => new WorkshopBrowserPresetEntry(p.Id, p.Name, p.Query.ToSearchQuery(doc.RememberQuestionable)))
            .ToList();
    }

    private void RefreshSavedPresetsList()
    {
        if (_presetsListHost is null) return;
        _presetsListHost.Children.Clear();
        if (_savedPresets.Count == 0)
        {
            _presetsListHost.Children.Add(new TextBlock
            {
                Text = UiText.Get("暂无已保存预设"),
                FontSize = 11,
                Foreground = _textSecondaryBrush
            });
            return;
        }
        foreach (var preset in _savedPresets)
        {
            var grid = new Grid { ColumnSpacing = 4 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var applyBtn = new Button
            {
                Content = preset.Name,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Height = 25,
                Padding = new Thickness(7, 0, 7, 0),
                CornerRadius = new CornerRadius(5),
                FontSize = 11.5,
                Background = _panelSubtleBrush,
                BorderThickness = new Thickness(0)
            };
            applyBtn.Click += (_, _) =>
            {
                ApplyQueryStateToUi(preset.Query with { RatingFilter = preset.Query.RatingFilter & ~WallpaperRatingFilter.Mature }, preserveStricterRating: false);
                _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true);
            };
            var delBtn = new Button
            {
                Content = "×",
                Width = 24,
                Height = 25,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(5),
                FontSize = 12,
                Background = _transparentBrush,
                BorderThickness = new Thickness(0)
            };
            delBtn.Click += (_, _) =>
            {
                if (_presetsStore is not null)
                    _presetsStore.DeletePreset(preset.Id);
                _savedPresets.Remove(preset);
                if (_presetsStore is null)
                    _options.SavePresets?.Invoke(_savedPresets);
                RefreshSavedPresetsList();
            };
            grid.Children.Add(applyBtn);
            Grid.SetColumn(delBtn, 1);
            grid.Children.Add(delBtn);
            _presetsListHost.Children.Add(grid);
        }
    }

    private WorkshopResolutionFilter? BuildResolutionFilter()
    {
        if (_selectedResolutionTags.Count == 0 && _selectedAspects.Count == 0
            && !_includeDynamicRes && !_includeMultiMonitor && !_includePortrait)
            return null;

        return new WorkshopResolutionFilter
        {
            Tags = _selectedResolutionTags.ToArray(),
            AspectRatios = _selectedAspects.ToArray(),
            IncludeDynamic = _includeDynamicRes,
            IncludeMultiMonitor = _includeMultiMonitor,
            IncludePortrait = _includePortrait
        };
    }

    private WorkshopFileSizeFilter? BuildFileSizeFilter()
    {
        if (_minSizeBytes is null && _maxSizeBytes is null) return null;
        return new WorkshopFileSizeFilter(_minSizeBytes, _maxSizeBytes);
    }

    private WorkshopDateRange? BuildCreatedDateRange()
    {
        DateTimeOffset? after = _createdAfterPicker?.SelectedDate;
        DateTimeOffset? before = _createdBeforePicker?.SelectedDate;
        if (after is null && before is null && _selectedDateWindowDays > 0)
            after = DateTimeOffset.UtcNow.AddDays(-_selectedDateWindowDays);
        if (after is null && before is null) return null;
        return new WorkshopDateRange(after, before);
    }

    private WorkshopDateRange? BuildUpdatedDateRange() => null;

    private void OnRatingCheckChanged(CheckBox source, WallpaperRatingFilter flag, bool isChecked)
    {
        if (_suppressUiEvents || _isClosed) return;
        var next = isChecked ? (_ratingFilter | flag) : (_ratingFilter & ~flag);
        if (next == WallpaperRatingFilter.None)
            next = WallpaperRatingFilter.Everyone;
        SetRatingFilterImmediate(next);
    }

    internal void ResetToSafeEveryoneOnly()
    {
        _maskSensitive = true;
        PrivacyBlurToggle.IsChecked = true;
        SetRatingFilterImmediate(WallpaperRatingFilter.Everyone);
        _options.ShowToast?.Invoke(UiText.Get("已切回安全模式"), UiText.Get("仅显示大众级（G）壁纸，已清除其他分级结果。"));
    }

    private void ResetSafeGButton_Click(object sender, RoutedEventArgs e)
    {
        RatingSafetyFlyout.Hide();
        ResetToSafeEveryoneOnly();
    }

    private void SetRatingFilterImmediate(WallpaperRatingFilter next)
    {
        if (next == WallpaperRatingFilter.None)
            next = WallpaperRatingFilter.Everyone;

        bool widened = (next & ~_ratingFilter) != 0;
        _ratingFilter = next;
        SyncRatingCheckboxes();
        UpdateRatingSafetyPill();

        // Hard anti-NSFW-leak rule: immediately detach live images, remove items/selection/detail,
        // rebuild visible list, and ONLY THEN dispose underlying GIF streams (prevents 0xc000027b).
        var removedIds = _rawPageItems.Where(item => !_ratingFilter.Allows(item.Item.Rating)).Select(item => item.Id).ToArray();
        if (removedIds.Length > 0)
            DetachPreviewElements(removedIds);
        _rawPageItems.RemoveAll(item => !_ratingFilter.Allows(item.Item.Rating));
        _selectedIds.RemoveWhere(id => _rawPageItems.FirstOrDefault(i => i.Id == id) is null);
        if (_activeDetailItem is not null && !_ratingFilter.Allows(_activeDetailItem.Item.Rating))
            CloseDetailDrawer();

        RebuildVisibleItems();
        if (removedIds.Length > 0)
            PurgePreviewEntries(removedIds);
        UpdateSelectionSummary();

        if (widened)
            _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: false);
    }

    private void SyncRatingCheckboxes()
    {
        _suppressUiEvents = true;
        try
        {
            bool g = (_ratingFilter & WallpaperRatingFilter.Everyone) != 0;
            bool pg = (_ratingFilter & WallpaperRatingFilter.Questionable) != 0;
            bool r18 = (_ratingFilter & WallpaperRatingFilter.Mature) != 0;
            bool unk = (_ratingFilter & WallpaperRatingFilter.Unknown) != 0;

            FlyoutRatingEveryone.IsChecked = g;
            FlyoutRatingQuestionable.IsChecked = pg;
            FlyoutRatingMature.IsChecked = r18;
            FlyoutRatingUnknown.IsChecked = unk;
            if (_railRatingEveryone is not null) _railRatingEveryone.IsChecked = g;
            if (_railRatingQuestionable is not null) _railRatingQuestionable.IsChecked = pg;
            if (_railRatingMature is not null) _railRatingMature.IsChecked = r18;
            if (_railRatingUnknown is not null) _railRatingUnknown.IsChecked = unk;
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void UpdateRatingSafetyPill()
    {
        bool hasG = (_ratingFilter & WallpaperRatingFilter.Everyone) != 0;
        bool hasPg = (_ratingFilter & WallpaperRatingFilter.Questionable) != 0;
        bool hasR18 = (_ratingFilter & WallpaperRatingFilter.Mature) != 0;
        bool hasUnk = (_ratingFilter & WallpaperRatingFilter.Unknown) != 0;

        RatingSafetyLabel.Text = (hasG && hasPg && hasR18 && hasUnk) ? UiText.Get("全分级")
            : hasR18 ? UiText.Get("含 R-18")
            : hasPg ? UiText.Get("含 PG-13")
            : hasUnk ? UiText.Get("含未知")
            : UiText.Get("仅 G");
        RatingSafetyPillButton.Background = _pillBgBrush;
        RatingSafetyPillButton.Foreground = _textPrimaryBrush;
        RatingSafetyPillButton.BorderBrush = _pillBorderBrush;
    }

    private void RenderActiveFilterChips()
    {
        ActiveChipsHost.Children.Clear();
        void AddChip(string text, Action onRemove)
        {
            var btn = new Button
            {
                Style = (Style)Root.Resources["WsChipButtonStyle"],
                Background = _panelSubtleBrush,
                BorderBrush = _borderHairlineBrush,
                Foreground = _textPrimaryBrush,
                Content = $"{text}  ×"
            };
            btn.Click += (_, _) => onRemove();
            ActiveChipsHost.Children.Add(btn);
        }

        foreach (string type in _selectedTypes.ToArray())
            AddChip(LocalizedTypeName(type), () => { _selectedTypes.Remove(type); if (_typeChecks.TryGetValue(type, out var cb)) { _suppressUiEvents = true; cb.IsChecked = false; _suppressUiEvents = false; } _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true); });
        foreach (string tag in _includedTags.ToArray())
            AddChip($"+ {WorkshopFacetCatalog.GetDisplayName(tag, !UiText.IsEnglish)}", () => { _includedTags.Remove(tag); UpdateTagButtonVisual(tag); _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true); });
        foreach (string tag in _excludedTags.ToArray())
            AddChip($"− {WorkshopFacetCatalog.GetDisplayName(tag, !UiText.IsEnglish)}", () => { _excludedTags.Remove(tag); UpdateTagButtonVisual(tag); _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true); });
        foreach (string res in _selectedResolutionTags.ToArray())
            AddChip(WorkshopFacetCatalog.GetDisplayName(res, !UiText.IsEnglish), () => { _selectedResolutionTags.Remove(res); if (_resChipButtons.TryGetValue(res, out var tb)) { _suppressUiEvents = true; tb.IsChecked = false; _suppressUiEvents = false; } _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true); });
        if (_maxSizeBytes is > 0)
            AddChip($"≤ {Math.Round(_maxSizeBytes.Value / (1024.0 * 1024.0))} MB", () => { _maxSizeBytes = null; if (_sizePresetCombo is not null) { _suppressUiEvents = true; _sizePresetCombo.SelectedIndex = 0; _suppressUiEvents = false; } RebuildVisibleItems(); });
        if (_selectedDateWindowDays > 0)
            AddChip(UiText.Format($"近 {_selectedDateWindowDays} 天发布"), () => { _selectedDateWindowDays = 0; if (_dateWindowCombo is not null) { _suppressUiEvents = true; _dateWindowCombo.SelectedIndex = 0; _suppressUiEvents = false; } _ = ExecuteBrowseAsync(BuildCurrentQuery(page: 1), pushHistory: true); });

        ActiveChipsScroll.Visibility = ActiveChipsHost.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyQueryStateToUi(WorkshopSearchQuery q, bool preserveStricterRating)
    {
        _suppressUiEvents = true;
        try
        {
            _currentAuthorName = q.AuthorSteamId == _currentAuthorSteamId ? _currentAuthorName : null;
            _currentCollectionTitle = q.CollectionId == _currentCollectionId ? _currentCollectionTitle : null;
            _currentMode = q.Mode;
            _currentAuthorSteamId = q.AuthorSteamId;
            _currentCollectionId = q.CollectionId;
            _currentSort = q.Sort;
            if (SortCombo.ItemsSource is SortOption[] sortOpts)
            {
                int idx = Array.FindIndex(sortOpts, o => o.Sort == q.Sort);
                if (idx >= 0) SortCombo.SelectedIndex = idx;
            }
            _selectedTrendDays = q.TrendDays;
            if (_trendDaysCombo?.ItemsSource is KeyValuePair<uint, string>[] trendOpts)
            {
                int idx = Array.FindIndex(trendOpts, o => o.Key == q.TrendDays);
                _trendDaysCombo.SelectedIndex = idx >= 0 ? idx : 0;
            }
            _selectedDateWindowDays = 0;
            if (_dateWindowCombo is not null) _dateWindowCombo.SelectedIndex = 0;
            if (_createdAfterPicker is not null) _createdAfterPicker.SelectedDate = q.CreatedRange?.AfterUtc;
            if (_createdBeforePicker is not null) _createdBeforePicker.SelectedDate = q.CreatedRange?.BeforeUtc;

            _selectedResolutionTags.Clear();
            _selectedAspects.Clear();
            _includeDynamicRes = q.Resolution?.IncludeDynamic == true;
            _includeMultiMonitor = q.Resolution?.IncludeMultiMonitor == true;
            _includePortrait = q.Resolution?.IncludePortrait == true;
            if (q.Resolution is { } res)
            {
                foreach (string t in res.Tags) _selectedResolutionTags.Add(t);
                foreach (string a in res.AspectRatios) _selectedAspects.Add(a);
            }
            foreach (var (key, tb) in _resChipButtons)
            {
                if (WorkshopFacetCatalog.TryGetByTag(key, out var fOpt) && fOpt is not null)
                {
                    tb.IsChecked = fOpt.IsDynamic ? _includeDynamicRes
                        : fOpt.IsMultiMonitor ? _includeMultiMonitor
                        : fOpt.IsPortrait ? _includePortrait
                        : _selectedResolutionTags.Contains(key);
                }
                else
                {
                    tb.IsChecked = _selectedResolutionTags.Contains(key);
                }
            }

            _minSizeBytes = q.FileSize?.MinBytes;
            _maxSizeBytes = q.FileSize?.MaxBytes;
            if (_sizePresetCombo?.ItemsSource is FilterSizeChoice[] sizeOpts)
            {
                int idx = Array.FindIndex(sizeOpts, o => o.MinBytes == _minSizeBytes && o.MaxBytes == _maxSizeBytes);
                _sizePresetCombo.SelectedIndex = idx >= 0 ? idx : 0;
            }
            if (_customMinMbBox is not null)
                _customMinMbBox.Text = _minSizeBytes is > 0 ? Math.Round(_minSizeBytes.Value / (1024.0 * 1024.0)).ToString(CultureInfo.InvariantCulture) : "";
            if (_customMaxMbBox is not null)
                _customMaxMbBox.Text = _maxSizeBytes is > 0 ? Math.Round(_maxSizeBytes.Value / (1024.0 * 1024.0)).ToString(CultureInfo.InvariantCulture) : "";

            _hideLocallyInstalled = q.HideLocallyInstalled;
            HideInstalledToggle.IsChecked = _hideLocallyInstalled;
            SearchInput.Text = q.SearchText;
            _selectedTypes.Clear();
            foreach (string t in q.WallpaperTypes) _selectedTypes.Add(t);
            foreach (var (tag, cb) in _typeChecks) cb.IsChecked = _selectedTypes.Contains(tag);

            _includedTags.Clear();
            foreach (string t in q.RequiredTags) _includedTags.Add(t);
            _excludedTags.Clear();
            foreach (string t in q.ExcludedTags) _excludedTags.Add(t);
            foreach (string tag in _tagButtons.Keys) UpdateTagButtonVisual(tag);

            var nextRating = preserveStricterRating ? (_ratingFilter & q.RatingFilter) : q.RatingFilter;
            _ratingFilter = nextRating == WallpaperRatingFilter.None ? WallpaperRatingFilter.Everyone : nextRating;
            SyncRatingCheckboxes();
            UpdateRatingSafetyPill();
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void ResetAllFiltersSafe()
    {
        _suppressUiEvents = true;
        try
        {
            _currentMode = WorkshopBrowseMode.Items;
            _currentAuthorSteamId = 0;
            _currentAuthorName = null;
            _currentCollectionId = 0;
            _currentCollectionTitle = null;
            _selectedTypes.Clear();
            foreach (var cb in _typeChecks.Values) cb.IsChecked = false;
            _includedTags.Clear();
            _excludedTags.Clear();
            foreach (string tag in _tagButtons.Keys) UpdateTagButtonVisual(tag);
            _selectedResolutionTags.Clear();
            _selectedAspects.Clear();
            _includeDynamicRes = false;
            _includeMultiMonitor = false;
            _includePortrait = false;
            foreach (var tb in _resChipButtons.Values) tb.IsChecked = false;
            _minSizeBytes = null;
            _maxSizeBytes = null;
            if (_sizePresetCombo is not null) _sizePresetCombo.SelectedIndex = 0;
            if (_customMinMbBox is not null) _customMinMbBox.Text = "";
            if (_customMaxMbBox is not null) _customMaxMbBox.Text = "";
            _selectedTrendDays = 0;
            if (_trendDaysCombo is not null) _trendDaysCombo.SelectedIndex = 0;
            _selectedDateWindowDays = 0;
            if (_dateWindowCombo is not null) _dateWindowCombo.SelectedIndex = 0;
            if (_createdAfterPicker is not null) _createdAfterPicker.SelectedDate = null;
            if (_createdBeforePicker is not null) _createdBeforePicker.SelectedDate = null;
            _hideLocallyInstalled = false;
            HideInstalledToggle.IsChecked = false;
            _ratingFilter = WallpaperRatingFilter.Everyone;
            SyncRatingCheckboxes();
            UpdateRatingSafetyPill();
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }
}
