using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using WallArchivist.Classification;
using WallArchivist.Services;
using Windows.Foundation;

namespace WallArchivist.Views;

/// <summary>
/// Minimal dependency-free horizontal wrapping panel for pool builder pill chips.
/// </summary>
internal sealed partial class DeckChipWrapPanel : Panel
{
    public double HorizontalSpacing { get; set; } = 6;
    public double VerticalSpacing { get; set; } = 6;

    protected override Size MeasureOverride(Size availableSize)
    {
        double maxWidth = double.IsInfinity(availableSize.Width) ? double.MaxValue : availableSize.Width;
        double lineWidth = 0;
        double lineHeight = 0;
        double totalWidth = 0;
        double totalHeight = 0;

        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            child.Measure(new Size(maxWidth, double.PositiveInfinity));
            var desired = child.DesiredSize;

            if (lineWidth > 0 && lineWidth + HorizontalSpacing + desired.Width > maxWidth)
            {
                totalWidth = Math.Max(totalWidth, lineWidth);
                totalHeight += lineHeight + VerticalSpacing;
                lineWidth = desired.Width;
                lineHeight = desired.Height;
            }
            else
            {
                if (lineWidth > 0) lineWidth += HorizontalSpacing;
                lineWidth += desired.Width;
                lineHeight = Math.Max(lineHeight, desired.Height);
            }
        }

        totalWidth = Math.Max(totalWidth, lineWidth);
        totalHeight += lineHeight;
        return new Size(totalWidth, totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double maxWidth = finalSize.Width > 0 ? finalSize.Width : double.MaxValue;
        double x = 0;
        double y = 0;
        double lineHeight = 0;

        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            var desired = child.DesiredSize;

            if (x > 0 && x + desired.Width > maxWidth)
            {
                x = 0;
                y += lineHeight + VerticalSpacing;
                lineHeight = 0;
            }

            child.Arrange(new Rect(x, y, desired.Width, desired.Height));
            x += desired.Width + HorizontalSpacing;
            lineHeight = Math.Max(lineHeight, desired.Height);
        }

        return finalSize;
    }
}

public sealed partial class RandomPickDeckWindow
{
    private enum PoolBuilderTab
    {
        Works = 0,
        Characters = 1,
        SetsAndGroups = 2,
        ToneAndBrightness = 3,
        MoodAndStyle = 4
    }

    private readonly RandomPickDeckPoolFilter _poolFilter = new();
    private DeckPoolCatalog? _poolCatalog;
    private IReadOnlyDictionary<string, HashSet<string>>? _setMembersById;
    private PoolBuilderTab _activePoolTab = PoolBuilderTab.Works;
    private bool _isPoolDrawerOpen;
    private string _poolSearchText = "";
    private TextBox? _poolSearchBox;
    private Grid? _poolTabRow;
    private bool? _poolSearchOwnRow;
    private StackPanel? _poolContentHost;
    private TextBlock? _poolMatchCountText;
    private Button? _poolClearButton;
    private ToggleButton? _poolModeCurrentBtn;
    private ToggleButton? _poolModeLibraryBtn;
    private ToggleButton? _poolModeCustomBtn;
    private ToggleButton? _poolMatchModeToggle;
    private readonly ToggleButton?[] _poolTabButtons = new ToggleButton?[5];

    private void InitializePoolBuilderState()
    {
        _poolFilter.BaseMode = _options.IsFiltered
            ? DeckPoolBaseMode.CurrentMainFilter
            : DeckPoolBaseMode.EntireLibrary;
        RebuildPoolCatalog();
    }

    private void RebuildPoolCatalog()
    {
        var library = _options.GetEntireLibrary();
        var index = _options.GetClassificationIndex();
        var visualStyles = _options.GetVisualStyles();
        var sets = _options.GetWallpaperSets();

        if (sets is { Count: > 0 })
        {
            var map = new Dictionary<string, HashSet<string>>(sets.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (id, _, members) in sets)
                map[id] = members;
            _setMembersById = map;
        }
        else
        {
            _setMembersById = null;
        }

        _poolCatalog = RandomPickDeckPoolFilter.BuildCatalog(library, index, visualStyles, sets);
    }

    private List<WallpaperInfo> ResolveActivePool()
    {
        var mainPool = _mainFilterPool;
        if (_poolFilter.BaseMode == DeckPoolBaseMode.CurrentMainFilter)
            return RandomPickDeckService.DeduplicatePool(mainPool);

        return _poolFilter.Evaluate(
            mainPool,
            _options.GetEntireLibrary(),
            _options.GetClassificationIndex(),
            _options.GetVisualStyles(),
            _setMembersById);
    }

    private void ScopeDrawerButton_Click(object sender, RoutedEventArgs e)
    {
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        SetPoolDrawerOpen(!_isPoolDrawerOpen);
    }

    private void SetPoolDrawerOpen(bool open)
    {
        _isPoolDrawerOpen = open;
        ScopeDrawerButton.IsChecked = open;
        ScopeDrawerChevron.Glyph = open ? "\uE70E" : "\uE70D";
        PoolDrawerHost.Visibility = open ? Visibility.Visible : Visibility.Collapsed;

        if (open)
        {
            if (PoolDrawerHost.Child is null)
                PoolDrawerHost.Child = BuildPoolDrawerVisual();
            RefreshPoolDrawerContent();
            if (PoolDrawerHost.ActualWidth > 0)
                UpdatePoolDrawerLayout(PoolDrawerHost.ActualWidth);
        }
        UpdateScopeButtonVisual();
    }

    private void PoolDrawerHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isClosed || e.NewSize.Width <= 0) return;
        UpdatePoolDrawerLayout(e.NewSize.Width);
    }

    private void UpdatePoolDrawerLayout(double availableWidth)
    {
        if (_poolTabRow is null || _poolSearchBox is null) return;
        bool ownRow = availableWidth < 860;
        if (_poolSearchOwnRow == ownRow) return;
        _poolSearchOwnRow = ownRow;

        if (ownRow)
        {
            _poolTabRow.RowSpacing = 6;
            Grid.SetRow(_poolSearchBox, 1);
            Grid.SetColumn(_poolSearchBox, 0);
            Grid.SetColumnSpan(_poolSearchBox, 2);
            _poolSearchBox.Width = double.NaN;
            _poolSearchBox.MinWidth = 220;
            _poolSearchBox.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
        else
        {
            _poolTabRow.RowSpacing = 0;
            Grid.SetRow(_poolSearchBox, 0);
            Grid.SetColumn(_poolSearchBox, 1);
            Grid.SetColumnSpan(_poolSearchBox, 1);
            _poolSearchBox.Width = 220;
            _poolSearchBox.MinWidth = 220;
            _poolSearchBox.HorizontalAlignment = HorizontalAlignment.Right;
        }
    }

    private static string GetPoolTabLabel(PoolBuilderTab tab) => tab switch
    {
        PoolBuilderTab.Works => UiText.Get("作品 / 游戏"),
        PoolBuilderTab.Characters => UiText.IsEnglish ? "Characters" : "角色",
        PoolBuilderTab.SetsAndGroups => UiText.Get("壁纸集 / 分组"),
        PoolBuilderTab.ToneAndBrightness => UiText.Get("色调与明暗"),
        _ => UiText.Get("氛围与场景风格")
    };

    private void UpdateScopeButtonVisual()
    {
        bool customActive = _poolFilter.BaseMode == DeckPoolBaseMode.CustomPool && _poolFilter.HasAnyCustomSelection;
        bool highlight = _isPoolDrawerOpen || customActive;
        ScopeDrawerButton.Background = highlight ? ThemeService.Brush("SelectionBrush") : _transparentBrush;
        ScopeDrawerButton.BorderBrush = ThemeService.Brush(highlight ? "PrimaryBrush" : "BorderBrush");
        ScopeDrawerButton.Foreground = ThemeService.Brush(highlight ? "PrimaryBrush" : "TextPrimaryBrush");
        ScopeDrawerButtonLabel.Text = customActive
            ? UiText.Format($"范围 ({_poolFilter.TotalSelectedCount})")
            : UiText.Get("抽取范围");
        ToolTipService.SetToolTip(ScopeDrawerButton, UiText.Get("展开自定义筛选范围（作品、角色、壁纸集、色调、氛围与风格）。"));
        AutomationProperties.SetName(ScopeDrawerButton, ScopeDrawerButtonLabel.Text);
    }

    private StackPanel BuildPoolDrawerVisual()
    {
        var root = new StackPanel { Spacing = 8 };

        // Row 1: Base mode pills + match logic + live match count + clear/collapse
        var headerRow = new Grid { ColumnSpacing = 8 };
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var modeHost = new Border
        {
            Padding = new Thickness(2),
            CornerRadius = new CornerRadius(8),
            Background = _cardSubtleBrush,
            BorderBrush = ThemeService.Brush("BorderBrush"),
            BorderThickness = new Thickness(1)
        };
        var modeStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        _poolModeCurrentBtn = MakeCompactToggle(UiText.Get("当前筛选"), () => SwitchPoolBaseMode(DeckPoolBaseMode.CurrentMainFilter));
        _poolModeLibraryBtn = MakeCompactToggle(UiText.Get("全部壁纸"), () => SwitchPoolBaseMode(DeckPoolBaseMode.EntireLibrary));
        _poolModeCustomBtn = MakeCompactToggle(UiText.Get("自定义范围"), () => SwitchPoolBaseMode(DeckPoolBaseMode.CustomPool));
        modeStack.Children.Add(_poolModeCurrentBtn);
        modeStack.Children.Add(_poolModeLibraryBtn);
        modeStack.Children.Add(_poolModeCustomBtn);
        modeHost.Child = modeStack;
        headerRow.Children.Add(modeHost);

        _poolMatchModeToggle = MakeCompactToggle(UiText.Get("跨维度同时满足"), () =>
        {
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            _poolFilter.UnionAllDimensions = !_poolFilter.UnionAllDimensions;
            ApplyPoolSelectionChange();
        });
        _poolMatchModeToggle.BorderThickness = new Thickness(1);
        ToolTipService.SetToolTip(_poolMatchModeToggle,
            UiText.Get("默认：同一维度内多选为「或」，不同维度间为「且」（例如 鸣潮/战双 且 忧郁静谧）。开启后任意维度命中即可。"));
        Grid.SetColumn(_poolMatchModeToggle, 1);
        headerRow.Children.Add(_poolMatchModeToggle);

        var countBadge = new Border
        {
            Padding = new Thickness(9, 4, 9, 4),
            CornerRadius = new CornerRadius(10),
            Background = ThemeService.Brush("SelectionBrush"),
            BorderBrush = ThemeService.Brush("BorderBrush"),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center
        };
        _poolMatchCountText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemeService.Brush("PrimaryBrush")
        };
        countBadge.Child = _poolMatchCountText;
        Grid.SetColumn(countBadge, 3);
        headerRow.Children.Add(countBadge);

        _poolClearButton = new Button
        {
            Height = 30,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(8),
            FontSize = 12,
            Content = UiText.Get("清空已选")
        };
        _poolClearButton.Click += (_, _) =>
        {
            UiSoundService.Shared.Play(UiSoundCue.SoftBack);
            _poolFilter.ClearSelections();
            ApplyPoolSelectionChange();
        };
        Grid.SetColumn(_poolClearButton, 4);
        headerRow.Children.Add(_poolClearButton);

        var collapseBtn = new Button
        {
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(7),
            Background = _transparentBrush,
            Content = new FontIcon { Glyph = "\uE70E", FontSize = 11, Foreground = ThemeService.Brush("TextSecondaryBrush") }
        };
        ToolTipService.SetToolTip(collapseBtn, UiText.Get("收起范围面板"));
        AutomationProperties.SetName(collapseBtn, UiText.Get("收起范围面板"));
        collapseBtn.Click += (_, _) => SetPoolDrawerOpen(false);
        Grid.SetColumn(collapseBtn, 5);
        headerRow.Children.Add(collapseBtn);

        root.Children.Add(headerRow);

        // Row 2: Dimension Tabs (wrapping via DeckChipWrapPanel) + Responsive Search Box
        _poolTabRow = new Grid { ColumnSpacing = 8, RowSpacing = 0 };
        _poolTabRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _poolTabRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _poolTabRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _poolTabRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var tabsPanel = new DeckChipWrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6 };
        PoolBuilderTab[] tabs =
        [
            PoolBuilderTab.Works,
            PoolBuilderTab.Characters,
            PoolBuilderTab.SetsAndGroups,
            PoolBuilderTab.ToneAndBrightness,
            PoolBuilderTab.MoodAndStyle
        ];
        foreach (var tab in tabs)
        {
            var captured = tab;
            var btn = MakeCompactToggle(GetPoolTabLabel(tab), () =>
            {
                if (_activePoolTab == captured) return;
                UiSoundService.Shared.Play(UiSoundCue.Tap);
                _activePoolTab = captured;
                RefreshPoolDrawerContent();
            });
            btn.BorderThickness = new Thickness(1);
            _poolTabButtons[(int)tab] = btn;
            tabsPanel.Children.Add(btn);
        }
        Grid.SetRow(tabsPanel, 0);
        Grid.SetColumn(tabsPanel, 0);
        _poolTabRow.Children.Add(tabsPanel);

        _poolSearchBox = new TextBox
        {
            Width = 220,
            MinWidth = 220,
            Height = 30,
            Padding = new Thickness(8, 4, 8, 4),
            FontSize = 12,
            CornerRadius = new CornerRadius(8),
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Right,
            PlaceholderText = UiText.Get("搜索抽取范围…")
        };
        _poolSearchBox.TextChanged += (_, _) =>
        {
            _poolSearchText = (_poolSearchBox.Text ?? "").Trim();
            RefreshPoolDrawerChips();
        };
        Grid.SetRow(_poolSearchBox, 0);
        Grid.SetColumn(_poolSearchBox, 1);
        _poolTabRow.Children.Add(_poolSearchBox);
        _poolSearchOwnRow = null;
        root.Children.Add(_poolTabRow);

        // Row 3: Scrollable Chip Host
        _poolContentHost = new StackPanel { Spacing = 8 };
        var scroller = new ScrollViewer
        {
            MaxHeight = 152,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(0, 2, 4, 2),
            Content = _poolContentHost
        };
        root.Children.Add(scroller);

        return root;
    }

    private ToggleButton MakeCompactToggle(string label, Action onClick)
    {
        var btn = new ToggleButton
        {
            Height = 30,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(8),
            FontSize = 12,
            BorderThickness = new Thickness(0),
            Background = _transparentBrush,
            Content = label
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void SwitchPoolBaseMode(DeckPoolBaseMode mode)
    {
        if (_poolFilter.BaseMode == mode)
        {
            RefreshPoolDrawerHeader();
            return;
        }
        UiSoundService.Shared.Play(UiSoundCue.Tap);
        _poolFilter.BaseMode = mode;
        ApplyPoolSelectionChange();
    }

    private void ApplyPoolSelectionChange()
    {
        _appliedFeedbackText = "";
        var nextPool = ResolveActivePool();
        _currentPool = nextPool;
        _poolRevision++;
        _isFiltered = _poolFilter.BaseMode == DeckPoolBaseMode.CurrentMainFilter
            ? _mainIsFiltered
            : _poolFilter.BaseMode == DeckPoolBaseMode.CustomPool && _poolFilter.HasAnyCustomSelection;

        UpdateScopeBadge();
        UpdateScopeButtonVisual();
        RefreshPoolDrawerHeader();
        RefreshPoolDrawerChips();

        if (_currentPool.Count == 0)
        {
            _options.DeckService.PruneSlotsOutsidePool(_currentPool);
            _options.PkSession.Clear();
            ShowEmptyState();
            return;
        }

        EmptyStatePanel.Visibility = Visibility.Collapsed;
        DeckScrollViewer.Visibility = _isPkMode ? Visibility.Collapsed : Visibility.Visible;
        PkArenaPanel.Visibility = _isPkMode ? Visibility.Visible : Visibility.Collapsed;

        if (_isPkMode)
        {
            _options.PkSession.Start(_currentPool, _unplayedFirst);
            _pkPoolRevision = _poolRevision;
            RenderPk();
        }
        else
        {
            int prunedPins = _options.DeckService.PruneSlotsOutsidePool(_currentPool);
            _options.DeckService.RerollUnpinned(_currentPool, _batchSize, _unplayedFirst);
            _deckPoolRevision = _poolRevision;
            _deckRenderedBatchSize = _batchSize;
            if (prunedPins > 0)
                _appliedFeedbackText = UiText.Format($"已移出 {prunedPins} 张不在新范围内的锁定壁纸");
            RenderDeck();
        }
    }

    private void RefreshPoolDrawerContent()
    {
        if (!_isPoolDrawerOpen || _poolContentHost is null) return;
        RefreshPoolDrawerHeader();
        RefreshPoolDrawerChips();
    }

    private void RefreshPoolDrawerHeader()
    {
        var selection = ThemeService.Brush("SelectionBrush");
        var primary = ThemeService.Brush("PrimaryBrush");
        var border = ThemeService.Brush("BorderBrush");
        var textPrimary = ThemeService.Brush("TextPrimaryBrush");
        var textSecondary = ThemeService.Brush("TextSecondaryBrush");

        void PaintMode(ToggleButton? btn, bool active)
        {
            if (btn is null) return;
            btn.IsChecked = active;
            btn.Background = active ? selection : _transparentBrush;
            btn.Foreground = active ? primary : textSecondary;
        }

        PaintMode(_poolModeCurrentBtn, _poolFilter.BaseMode == DeckPoolBaseMode.CurrentMainFilter);
        PaintMode(_poolModeLibraryBtn, _poolFilter.BaseMode == DeckPoolBaseMode.EntireLibrary);
        PaintMode(_poolModeCustomBtn, _poolFilter.BaseMode == DeckPoolBaseMode.CustomPool);

        if (_poolMatchModeToggle is not null)
        {
            bool showMatchMode = _poolFilter.BaseMode == DeckPoolBaseMode.CustomPool;
            _poolMatchModeToggle.Visibility = showMatchMode ? Visibility.Visible : Visibility.Collapsed;
            _poolMatchModeToggle.IsChecked = _poolFilter.UnionAllDimensions;
            _poolMatchModeToggle.Content = _poolFilter.UnionAllDimensions
                ? UiText.Get("任一维度命中即可")
                : UiText.Get("跨维度同时满足");
            _poolMatchModeToggle.Background = _poolFilter.UnionAllDimensions ? selection : _transparentBrush;
            _poolMatchModeToggle.BorderBrush = _poolFilter.UnionAllDimensions ? primary : border;
            _poolMatchModeToggle.Foreground = _poolFilter.UnionAllDimensions ? primary : textPrimary;
        }

        if (_poolMatchCountText is not null)
        {
            _poolMatchCountText.Text = UiText.Format($"命中 {_currentPool.Count:N0} 张壁纸");
        }

        if (_poolClearButton is not null)
            _poolClearButton.IsEnabled = _poolFilter.HasAnyCustomSelection;

        // Tab badges
        (PoolBuilderTab Tab, string Label, int Count)[] meta =
        [
            (PoolBuilderTab.Works, GetPoolTabLabel(PoolBuilderTab.Works), _poolFilter.SelectedWorks.Count),
            (PoolBuilderTab.Characters, GetPoolTabLabel(PoolBuilderTab.Characters), _poolFilter.SelectedCharacters.Count),
            (PoolBuilderTab.SetsAndGroups, GetPoolTabLabel(PoolBuilderTab.SetsAndGroups), _poolFilter.SetsAndGroupsSelectedCount),
            (PoolBuilderTab.ToneAndBrightness, GetPoolTabLabel(PoolBuilderTab.ToneAndBrightness), _poolFilter.SelectedTones.Count + _poolFilter.SelectedBrightness.Count + _poolFilter.SelectedComplexity.Count),
            (PoolBuilderTab.MoodAndStyle, GetPoolTabLabel(PoolBuilderTab.MoodAndStyle), _poolFilter.SelectedMoods.Count + _poolFilter.SelectedStyles.Count)
        ];
        foreach (var (tab, label, count) in meta)
        {
            if (_poolTabButtons[(int)tab] is not { } btn) continue;
            bool active = _activePoolTab == tab;
            btn.IsChecked = active;
            btn.Content = count > 0 ? $"{label} ({count})" : label;
            btn.Background = active ? selection : _transparentBrush;
            btn.BorderBrush = active ? primary : border;
            btn.Foreground = active ? primary : textPrimary;
        }

        if (_poolSearchBox is not null)
        {
            _poolSearchBox.Visibility = _activePoolTab is PoolBuilderTab.Works or PoolBuilderTab.Characters or PoolBuilderTab.SetsAndGroups
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    private void RefreshPoolDrawerChips()
    {
        if (!_isPoolDrawerOpen || _poolContentHost is null) return;
        _poolContentHost.Children.Clear();

        var catalog = _poolCatalog;
        if (catalog is null) return;

        switch (_activePoolTab)
        {
            case PoolBuilderTab.Works:
                AddChipSection(GetPoolTabLabel(PoolBuilderTab.Works), catalog.Works, _poolFilter.SelectedWorks, _poolSearchText,
                    UiText.Get("未找到匹配的作品。"));
                break;
            case PoolBuilderTab.Characters:
                AddChipSection(GetPoolTabLabel(PoolBuilderTab.Characters), catalog.Characters, _poolFilter.SelectedCharacters, _poolSearchText,
                    UiText.Get("未找到匹配的角色。"));
                break;
            case PoolBuilderTab.SetsAndGroups:
                if (catalog.Sets.Count == 0 && catalog.Groups.Count == 0)
                {
                    AddHintLine(UiText.Get("暂未创建壁纸集或自定义分组。"));
                }
                else
                {
                    if (catalog.Sets.Count > 0)
                        AddChipSection(UiText.Get("壁纸集"), catalog.Sets, _poolFilter.SelectedSets, _poolSearchText, UiText.Get("未找到匹配的壁纸集。"));
                    if (catalog.Groups.Count > 0)
                        AddChipSection(UiText.Get("自定义分组"), catalog.Groups, _poolFilter.SelectedGroups, _poolSearchText, UiText.Get("未找到匹配的分组。"));
                }
                break;
            case PoolBuilderTab.ToneAndBrightness:
                if (!catalog.HasVisualStyleData)
                    AddVisualUnscannedHint();
                AddChipSection(UiText.Get("色调"), catalog.Tones, _poolFilter.SelectedTones, "", null, showZeroCounts: true);
                AddChipSection(UiText.Get("明暗"), catalog.Brightness, _poolFilter.SelectedBrightness, "", null, showZeroCounts: true);
                AddChipSection(UiText.Get("画面繁简"), catalog.Complexity, _poolFilter.SelectedComplexity, "", null, showZeroCounts: true);
                break;
            case PoolBuilderTab.MoodAndStyle:
                if (!catalog.HasVisualStyleData)
                    AddVisualUnscannedHint();
                AddChipSection(UiText.Get("情绪氛围"), catalog.Moods, _poolFilter.SelectedMoods, "", null, showZeroCounts: true);
                AddChipSection(UiText.Get("场景与画风"), catalog.Styles, _poolFilter.SelectedStyles, "", null, showZeroCounts: true);
                break;
        }
    }

    private void AddVisualUnscannedHint()
    {
        var bar = new Border
        {
            Padding = new Thickness(10, 6, 10, 6),
            CornerRadius = new CornerRadius(8),
            Background = ThemeService.Brush("SelectionBrush"),
            BorderBrush = ThemeService.Brush("BorderBrush"),
            BorderThickness = new Thickness(1),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    new FontIcon { Glyph = "\uE946", FontSize = 12.5, Foreground = ThemeService.Brush("PrimaryBrush") },
                    new TextBlock
                    {
                        Text = UiText.Get("尚未建立视觉色调与氛围索引：请先在主界面「规则与数据 → 扫描色调与氛围…」执行一次扫描。"),
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = ThemeService.Brush("TextPrimaryBrush")
                    }
                }
            }
        };
        _poolContentHost!.Children.Add(bar);
    }

    private void AddHintLine(string text)
    {
        _poolContentHost!.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 12,
            Foreground = ThemeService.Brush("TextSecondaryBrush"),
            Margin = new Thickness(2, 4, 2, 4)
        });
    }

    private void AddChipSection(
        string heading,
        IReadOnlyList<DeckPoolFacetItem> items,
        HashSet<string> selectedSet,
        string filterText,
        string? emptyMessage,
        bool showZeroCounts = false)
    {
        var filtered = string.IsNullOrEmpty(filterText)
            ? items
            : items.Where(item =>
                item.Label.Contains(filterText, StringComparison.OrdinalIgnoreCase)
                || item.Id.Contains(filterText, StringComparison.OrdinalIgnoreCase)).ToArray();

        var section = new StackPanel { Spacing = 6 };
        section.Children.Add(new TextBlock
        {
            Text = heading,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemeService.Brush("TextSecondaryBrush")
        });

        if (filtered.Count == 0)
        {
            if (!string.IsNullOrEmpty(emptyMessage))
            {
                section.Children.Add(new TextBlock
                {
                    Text = emptyMessage,
                    FontSize = 12,
                    Foreground = ThemeService.Brush("TextSecondaryBrush")
                });
            }
            _poolContentHost!.Children.Add(section);
            return;
        }

        // Cap visible unfiltered items in huge libraries to keep UI snappy while keeping selected items visible.
        const int maxUnfilteredChips = 120;
        IEnumerable<DeckPoolFacetItem> display = filtered;
        int hiddenCount = 0;
        if (string.IsNullOrEmpty(filterText) && filtered.Count > maxUnfilteredChips)
        {
            var selectedFirst = filtered.Where(x => selectedSet.Contains(x.Id));
            var unselected = filtered.Where(x => !selectedSet.Contains(x.Id)).Take(maxUnfilteredChips);
            var combined = selectedFirst.Concat(unselected).ToArray();
            hiddenCount = filtered.Count - combined.Length;
            display = combined;
        }

        var wrap = new DeckChipWrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6 };
        var selectionBrush = ThemeService.Brush("SelectionBrush");
        var primaryBrush = ThemeService.Brush("PrimaryBrush");
        var borderBrush = ThemeService.Brush("BorderBrush");
        var textPrimary = ThemeService.Brush("TextPrimaryBrush");
        var textSecondary = ThemeService.Brush("TextSecondaryBrush");

        foreach (var item in display)
        {
            if (!showZeroCounts && item.Count == 0 && !selectedSet.Contains(item.Id)) continue;
            bool isSelected = selectedSet.Contains(item.Id);
            string capturedId = item.Id;

            var chip = new ToggleButton
            {
                Padding = new Thickness(10, 5, 10, 5),
                CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(1),
                IsChecked = isSelected,
                Background = isSelected ? selectionBrush : _transparentBrush,
                BorderBrush = isSelected ? primaryBrush : borderBrush,
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = item.Label,
                            FontSize = 12,
                            FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
                            Foreground = isSelected ? primaryBrush : textPrimary
                        },
                        new TextBlock
                        {
                            Text = item.Count.ToString("N0"),
                            FontSize = 11.5,
                            Foreground = isSelected ? primaryBrush : textSecondary
                        }
                    }
                }
            };
            chip.Click += (_, _) =>
            {
                UiSoundService.Shared.Play(UiSoundCue.Tap);
                _poolFilter.BaseMode = DeckPoolBaseMode.CustomPool;
                RandomPickDeckPoolFilter.ToggleSetValue(selectedSet, capturedId);
                ApplyPoolSelectionChange();
            };
            wrap.Children.Add(chip);
        }

        section.Children.Add(wrap);
        if (hiddenCount > 0)
        {
            section.Children.Add(new TextBlock
            {
                Text = UiText.Format($"另有 {hiddenCount:N0} 项未展开，请使用右上角搜索框快速查找。"),
                FontSize = 12,
                Foreground = textSecondary
            });
        }

        _poolContentHost!.Children.Add(section);
    }
}
